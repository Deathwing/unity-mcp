import * as fs from "node:fs/promises";
import { constants } from "node:fs";
import { hostname } from "node:os";
import * as path from "node:path";
import { createHash, randomUUID } from "node:crypto";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { canonicalMemoryProject, checkMemoryDirectory, fileInfo, signature, readMemoryFile, relativeProjectPath, sha256, yamlKinds } from "./project-memory-index.js";

export const CHANGE_REVIEW_TOOL: Tool = {
	name: "unity_change_review",
	description: "Checkpoint saved project files, review changes, and preview or apply selective rollback with recovery copies. Unsaved Editor changes are outside the checkpoint.",
	inputSchema: { type: "object", required: ["action"], properties: {
		action: { type: "string", enum: ["start", "review", "preview", "rollback", "recover", "close"] },
		checkpoint: { type: "string" }, recovery: { type: "string", description: "Recovery directory name returned by a failed rollback." }, paths: { type: "array", items: { type: "string" }, description: "Start scope or exact rollback file selection. Changed asset/meta pairs travel together." },
		approve: { type: "string", description: "Rollback token from preview." }, offset: { type: "integer", description: "Review page offset." },
	} },
};

const roots = ["Assets", "Packages", "ProjectSettings"];
const input = z.strictObject({
	action: z.enum(["start","review","preview","rollback","recover","close"]), checkpoint: z.uuid().optional(), recovery: z.string().regex(/^rollback-[a-zA-Z0-9]{6}$/).optional(),
	paths: z.array(z.string().min(1).max(1024)).min(1).max(128).optional(),
	approve: z.string().regex(/^[a-f0-9]{64}$/).optional(), offset: z.int().nonnegative().optional(),
});
const scanLimit = 16 * 1024 ** 3;
type Entry = { hash: string; source: string };
type Snapshot = Map<string, Entry>;
type Session = { root: string; scope: string[]; files: Snapshot };


const missing = (e: unknown) => (e as NodeJS.ErrnoException).code === "ENOENT";

function safePath(value: string) {
	const name = relativeProjectPath(value);
	if (!roots.includes(name.split("/")[0]) || /[\x00-\x1f<>|"*?]/.test(name) ||
		name.split("/").some(part => part.toLowerCase() === ".git"))
		throw new Error("Use ordinary paths under Assets, Packages or ProjectSettings.");
	return name;
}

async function directory(root: string, parts: string[], create = false) {
	let dir = root;
	for (const part of parts) {
		dir = path.join(dir, part);
		if (create) {
			try { await fs.mkdir(dir); } catch (e) { if ((e as NodeJS.ErrnoException).code !== "EEXIST") throw e; }
		}
		await checkMemoryDirectory(dir);
	}
	return dir;
}

async function streamFile(root: string, name: string, target?: string, signal?: AbortSignal, reserve?: (size:number)=>void) {
	await directory(root,name.split("/").slice(0,-1));
	const source = path.join(root,name);
	const info = await fileInfo(source,scanLimit);
	reserve?.(Number(info.size));
	const opened = await fs.open(source,constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	try {
		const expected = signature(info);
		if (signature(await opened.stat({bigint:true})) !== expected) throw new Error("File changed before scan: " + name);
		const output = target ? await fs.open(target,"wx") : undefined;
		try {
			const hash = createHash("sha256");
			const buffer = Buffer.allocUnsafe(Math.min(512 * 1024, Number(info.size)));
			let offset = 0;
			while (offset < Number(info.size)) {
				signal?.throwIfAborted();
				const {bytesRead} = await opened.read(buffer,0,Math.min(buffer.length,Number(info.size)-offset),offset);
				if (!bytesRead) throw new Error("File shortened during scan: " + name);
				const chunk = buffer.subarray(0,bytesRead);
				hash.update(chunk);
				if (output) await output.writeFile(chunk);
				offset += bytesRead;
			}
			if (signature(await opened.stat({bigint:true})) !== expected || signature(await fs.lstat(source,{bigint:true})) !== expected)
				throw new Error("File changed during scan: " + name);
			return hash.digest("hex");
		} finally { await output?.close(); }
	} finally { await opened.close(); }
}

async function scan(root: string, scope: string[], signal?: AbortSignal, destination?:string): Promise<Snapshot> {
	const files: Snapshot = new Map();
	const visited = new Map<string,string>();
	let total = 0;
	async function visit(name: string) {
		signal?.throwIfAborted();
		const key = process.platform === "win32" ? name.toLowerCase() : name;
		const prior = visited.get(key);
		if (prior === name) return;
		if (prior) throw new Error("Ambiguous path casing: " + name);
		visited.set(key,name);
		if (visited.size > 20000) throw new Error("Checkpoint entry limit exceeded. Narrow paths.");
		const full = path.join(root, name);
		let stat;
		try {
			await directory(root, name.split("/").slice(0,-1));
			stat = await fs.lstat(full);
		} catch (e) { if (missing(e)) return; throw e; }
		if (stat.isDirectory()) {
			await checkMemoryDirectory(full);
			const dir = await fs.opendir(full);
			for await (const entry of dir) {
				if (entry.name.toLowerCase() !== ".git") await visit(safePath(name + "/" + entry.name));
			}
		} else {
			const copy = destination ? path.join(destination,String(files.size)) : undefined;
			const hash = await streamFile(root,name,copy,signal,size => {
				total += size;
				if (total > scanLimit) throw new Error("Checkpoint byte limit exceeded. Narrow paths.");
			});
			files.set(name, {hash,source:name});
		}
	}
	for (const name of [...scope]) await visit(name);
	return files;
}

function references(bytes?: Buffer) {
	if (!bytes) return [];
	if (bytes.length > 1024 * 1024 || bytes.includes(0)) return undefined;
	const values = new Set<string>();
	for (const match of bytes.toString("utf8").matchAll(/\{\s*fileID:\s*(-?\d+)(?:,\s*guid:\s*([0-9a-f]{32}))?[^{}\r\n]*\}/gi))
		values.add((match[2]?.toLowerCase() ?? "local") + ":" + match[1]);
	return [...values];
}

function changes(before: Snapshot, after: Snapshot) {
	return [...new Set([...before.keys(), ...after.keys()])].filter(name => before.get(name)?.hash !== after.get(name)?.hash).sort();
}

const digest = z.string().regex(/^[0-9a-f]{64}$/);
const journalSchema = z.strictObject({
	checkpoint:z.uuid(),
	entries:z.array(z.strictObject({name:z.string(), index:z.int().nonnegative(), before:digest.nullable(), current:digest.nullable()})).max(256),
});
type Journal = z.infer<typeof journalSchema>;
type Guard = () => Promise<void>;
const noGuard: Guard = async () => {};

async function identity(filename: string) {
	try {
		const stat = await fs.lstat(filename,{bigint:true});
		if (!stat.isFile() || stat.isSymbolicLink() || !stat.ino) throw new Error("Cannot identify ordinary file: " + filename);
		return stat.dev + "/" + stat.ino;
	} catch (error) { if (missing(error)) return null; throw error; }
}

// The link publishes a fully staged file without replacing an entry created by another writer.
async function publish(source: string, dest: string) {
	await fs.link(source,dest);
	await fs.unlink(source);
}

async function compensate(root: string, recovery: string, journal: Journal, guard: Guard) {
	const returned: string[] = [], conflicts: string[] = [];
	const rel = path.relative(root,recovery).split(path.sep).join("/");
	for (const e of [...journal.entries].reverse()) {
		try {
			const marker = "intent-" + e.index;
			let owner: string;
			try { owner = (await readMemoryFile(root,rel+"/"+marker,128)).toString(); }
			catch (error) { if (missing(error)) continue; throw error; }
			await guard();
			await directory(root,e.name.split("/").slice(0,-1));
			const dest = path.join(root,e.name), held = path.join(recovery,"moved-"+e.index);
			const undo = path.join(recovery,"undo-"+e.index), stage = path.join(recovery,"stage-"+e.index);
			const heldId = await identity(held);
			let actual = await identity(dest);
			// A crash can land between link and unlink in either direction.
			if (heldId && heldId === actual) { await fs.unlink(held); returned.push(e.name); continue; }
			if (actual && actual === owner && await identity(stage) === owner) await fs.unlink(stage);
			let undoId = await identity(undo);
			if (!undoId && actual && actual === owner) {
				if (await streamFile(root,e.name) !== e.before) throw new Error("User modified restored file");
				await guard();
				await directory(root,e.name.split("/").slice(0,-1));
				await fs.rename(dest,undo);
				undoId = await identity(undo);
				actual = await identity(dest);
			}
			if (undoId && (undoId !== owner || await streamFile(root,rel+"/undo-"+e.index) !== e.before)) {
				if (!actual) {
					await guard();
					await directory(root,e.name.split("/").slice(0,-1));
					await publish(undo,dest);
				}
				throw new Error("User modified displaced file");
			}
			if (heldId && !actual) {
				// A missing stage with no quarantined replacement means someone removed the installed file.
				if (e.before && !undoId && !await identity(stage)) throw new Error("Installed file removed externally");
				await guard();
				await directory(root,e.name.split("/").slice(0,-1));
				await publish(held,dest);
			} else if ((!actual && e.current !== null) || (actual && (heldId || e.current === null || await streamFile(root,e.name) !== e.current))) {
				throw new Error("Working path changed externally");
			}
			returned.push(e.name);
		} catch { conflicts.push(e.name); }
	}
	if (!conflicts.length) await fs.writeFile(path.join(recovery,"reverted"),"");
	return {returned,conflicts};
}

async function restore(root: string, checkpoint: string, names: string[], before: Snapshot, after: Snapshot, guards: string[], beforeWrite: (paths: readonly string[]) => Promise<void>, guard: Guard, signal?: AbortSignal) {
	const store = await directory(root, ["Library","McpChangeReview"], true);
	if ((await fs.readdir(store)).filter(name => name.startsWith("rollback-")).length >= 8) throw new Error("Archive completed recovery directories before another rollback.");
	signal?.throwIfAborted();
	const recovery = await fs.mkdtemp(path.join(store, "rollback-"));
	const entries = names.map((name, i) => ({ name, index:i, before:before.get(name)?.hash ?? null, current:after.get(name)?.hash ?? null }));
	const journal = {checkpoint,entries};
	try {
		await fs.writeFile(path.join(recovery,"manifest.json"), JSON.stringify(journal,null,2), {flag:"wx"});
		for (const e of entries) {
			for (const [prefix, files] of [["current",after],["checkpoint",before]] as const) {
				const file = files.get(e.name);
				if (file && await streamFile(root,file.source,path.join(recovery,prefix + "-" + e.index),signal) !== file.hash)
					throw new Error("Backup revision changed: " + e.name);
			}
			if (e.before) await fs.copyFile(path.join(recovery,"checkpoint-"+e.index),path.join(recovery,"stage-"+e.index),constants.COPYFILE_EXCL);
		}
		// Verify hard-link support before displacing any project files.
		const probe = path.join(recovery,"link-probe");
		await fs.link(path.join(recovery,"manifest.json"),probe);
		await fs.unlink(probe);
		await beforeWrite(names);
		for (const name of guards) {
			let actual: string | undefined;
			try { actual = await streamFile(root,name,undefined,signal); }
			catch (error) { if (!missing(error)) throw error; }
			if (actual !== after.get(name)?.hash) throw new Error("File changed during rollback: " + name);
		}
		for (const e of entries) {
			signal?.throwIfAborted();
			await guard();
			await directory(root,e.name.split("/").slice(0,-1), e.before !== null);
			const dest = path.join(root,e.name), stage = path.join(recovery,"stage-"+e.index);
			const owner = e.before ? await identity(stage) : "delete";
			if (!owner) throw new Error("Missing staged replacement.");
			await fs.writeFile(path.join(recovery,"intent-"+e.index),owner,{flag:"wx"});
			if (e.current !== null) {
				const held = path.join(recovery,"moved-" + e.index);
				await fs.rename(dest, held);
				const moved = path.relative(root,held).split(path.sep).join("/");
				if (await streamFile(root,moved) !== e.current) throw new Error("File changed during rollback: " + e.name);
			}
			if (e.before !== null) {
				if (e.current !== null) await guard();
				await directory(root,e.name.split("/").slice(0,-1));
				await publish(stage,dest);
			}
		}
		for (const name of guards) {
			const expected = names.includes(name) ? before.get(name)?.hash : after.get(name)?.hash;
			let actual: string | undefined;
			try { actual = await streamFile(root,name,undefined,signal); }
			catch (error) { if (!missing(error)) throw error; }
			if (actual !== expected) throw new Error("Verification failed: " + name);
		}
		await guard();
		await fs.writeFile(path.join(recovery,"committed"),"",{flag:"wx"});
		return {verified:true, completed:names, recovery};
	} catch (error) {
		const {returned,conflicts} = await compensate(root,recovery,journal,guard);
		throw new Error(String(error) + ". Recovery: " + recovery + ". Returned originals: " + JSON.stringify(returned) + ". Unresolved paths: " + JSON.stringify(conflicts));
	}
}

// Only an explicit recovery with an Editor guard may take over an orphaned
// local lock. A unique owner directory acts as a compare-and-remove token.
const machine = createHash("sha256").update(hostname()).digest("hex").slice(0,24);
async function reclaim(store: string) {
	const dir = await directory(store,["active"]);
	const entries = await fs.readdir(dir);
	if (entries.length !== 1) return false;
	const owner = /^([a-f0-9]{24})-([1-9]\d{0,9})-([a-f0-9-]{36})$/.exec(entries[0]);
	if (!owner || owner[1] !== machine || Number(owner[2]) > 0x7fffffff) return false;
	// Signal zero checks for a process without sending it a signal. Permission
	// failures and reused PIDs must leave the lock in place.
	try { process.kill(Number(owner[2]),0); return false; }
	catch (error) { if ((error as NodeJS.ErrnoException).code !== "ESRCH") return false; }
	const marker = await directory(dir,[entries[0]]);
	await fs.rmdir(marker);
	await fs.rmdir(dir);
	return true;
}

export async function runChangeReview(args: Record<string,unknown>, project: string, signal?: AbortSignal, beforeWrite?: (paths: readonly string[]) => Promise<void>, guard: Guard = noGuard) {
	const p = input.parse(args);
	if ((p.action === "start") === (p.checkpoint !== undefined) ||
		(p.action === "recover") !== (p.recovery !== undefined) ||
		(p.approve !== undefined && p.action !== "rollback") ||
		(p.paths !== undefined && (p.action === "close" || p.action === "review" || p.action === "recover")) ||
		(p.offset !== undefined && p.action !== "review"))
		throw new Error("Arguments do not match the selected change-review action.");
	const root = await canonicalMemoryProject(project);

	let lock: string | undefined;
	const owner = machine + "-" + process.pid + "-" + randomUUID();
	try {
		await directory(root,["Assets"]);
		const store = await directory(root,["Library","McpChangeReview"],true);
		const candidate = path.join(store,"active");
		try { await fs.mkdir(candidate); } catch (error) {
			if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error;
			if (p.action !== "recover" || !beforeWrite || !await reclaim(store))
				throw new Error("Another change review holds " + candidate + ". Inspect its owner before any manual recovery.");
			await fs.mkdir(candidate);
		}
		try { await fs.mkdir(path.join(candidate,owner)); }
		catch (error) { await fs.rmdir(candidate).catch(()=>{}); throw error; }
		lock = candidate;
		const paths = p.paths?.map(safePath);
		if (p.action === "start") {
			if ((await fs.readdir(store)).filter(name => name.startsWith("checkpoint-")).length >= 4) throw new Error("Close an existing checkpoint before starting another.");
			const scope = new Set(paths ?? roots);
			for (const name of [...scope]) {
				if (/^(Assets|Packages)\//.test(name)) scope.add(safePath(name.endsWith(".meta") ? name.slice(0,-5) : name + ".meta"));
			}
			const checkpoint = randomUUID();
			const destination = path.join(store,"checkpoint-" + checkpoint);
			await fs.mkdir(destination);
			let files: Snapshot;
			try {
				files = await scan(root,[...scope],signal,destination);
				const entries = Array.from(files,([name,file]) => ({name,hash:file.hash}));
				const data = JSON.stringify({root,scope:[...scope],entries});
				if (Buffer.byteLength(data) > 32*1024*1024) throw new Error("Checkpoint manifest limit exceeded. Narrow paths.");
				await fs.writeFile(path.join(destination,"manifest.json"), data,{flag:"wx"});
			} catch (error) {
				await checkMemoryDirectory(destination);
				for (const entry of await fs.readdir(destination)) {
					if (/^(?:\d+|manifest\.json)$/.test(entry)) await fs.unlink(path.join(destination,entry));
				}
				await fs.rmdir(destination);
				throw error;
			}
			return { checkpoint, scope:[...scope], fileCount:files.size, savedFilesOnly:true };
		}
		if (!p.checkpoint) throw new Error("A checkpoint ID is required.");
		const rel = "Library/McpChangeReview/checkpoint-" + p.checkpoint;
		const raw = await readMemoryFile(root, rel + "/manifest.json", 32 * 1024 * 1024,signal);
		const manifest = z.strictObject({root:z.string(),scope:z.array(z.string()).max(256),
			entries:z.array(z.strictObject({name:z.string(),hash:z.string().regex(/^[0-9a-f]{64}$/)})).max(20000)}).parse(JSON.parse(raw.toString("utf8")));
		if (manifest.root !== root) throw new Error("Checkpoint belongs to another project.");
		const session: Session = {root,scope:manifest.scope.map(safePath),files:new Map()};
		for (const [i,entry] of manifest.entries.entries()) {
			const name = safePath(entry.name);
			if (!session.scope.some(scope => name === scope || name.startsWith(scope + "/"))) throw new Error("File outside checkpoint scope.");
			session.files.set(name,{source:rel + "/" + i,hash:entry.hash});
		}
		if (p.action === "recover" && p.recovery) {
			if (!beforeWrite) throw new Error("Recovery requires an Editor dirty-state and reservation check.");
			const recovery = await directory(store,[p.recovery]);
			for (const terminal of ["committed","reverted"]) {
				if (await identity(path.join(recovery,terminal))) throw new Error("Transaction already " + terminal);
			}
			const rawJournal = await readMemoryFile(root,"Library/McpChangeReview/"+p.recovery+"/manifest.json",1024*1024,signal);
			const journal = journalSchema.parse(JSON.parse(rawJournal.toString()));
			if (journal.checkpoint !== p.checkpoint || journal.entries.some((e,i) => e.index !== i || safePath(e.name) !== e.name ||
				!session.scope.some(scope => e.name === scope || e.name.startsWith(scope+"/")) ||
				e.before !== (session.files.get(e.name)?.hash ?? null))) throw new Error("Recovery manifest does not match checkpoint.");
			await beforeWrite(journal.entries.map(e => e.name));
			const result = await compensate(root,recovery,journal,guard);
			return {recovered:!result.conflicts.length,...result,recovery};
		}
		if (p.action === "close") {
			for (let i=0; i<manifest.entries.length; i++) await fs.unlink(path.join(root,rel,String(i)));
			await fs.unlink(path.join(root,rel,"manifest.json"));
			await fs.rmdir(path.join(root,rel));
			return {closed:true};
		}
		const current = await scan(root,session.scope,signal);
		const changed = changes(session.files,current);
		if (p.action === "review") {
			const offset = p.offset ?? 0;
			const rows = [];
			for (const name of changed.slice(offset,offset+100)) {
				const before = session.files.get(name), after = current.get(name);
				const serialized = yamlKinds.has(path.extname(name).toLowerCase());
				const readRefs = async (entry?:Entry) => {
					if (!serialized) return undefined;
					if (!entry) return [];
					try {
						const bytes = await readMemoryFile(root,entry.source,1024*1024,signal);
						if (sha256(bytes) !== entry.hash) throw new Error("Reference source changed: " + name);
						return references(bytes);
					} catch (error) {
						if ((error as {code?:string}).code === "FILE_LIMIT") return undefined;
						throw error;
					}
				};
				const previous = await readRefs(before), next = await readRefs(after);
				const oldRefs = new Set(previous), newRefs = new Set(next);
				const added = [...newRefs].filter(ref => !oldRefs.has(ref)), removed = [...oldRefs].filter(ref => !newRefs.has(ref));
				rows.push({path:name, status:!before ? "added" : !after ? "removed" : "modified", before:before?.hash, after:after?.hash,
					...(previous && next && added.length + removed.length > 0 && {references:{added:added.slice(0,20),removed:removed.slice(0,20),addedCount:added.length,removedCount:removed.length}})});
			}
			return {changes:rows,total:changed.length,nextOffset:offset+rows.length < changed.length ? offset+rows.length : null,savedFilesOnly:true};
		}
		if (!paths?.length || paths.some(name => !changed.includes(name))) throw new Error("Select exact changed file paths from review.");
		const selected = new Set(paths);
		const guards = new Set(paths);
		for (const name of paths.filter(n => /^(Assets|Packages)\//.test(n))) {
			const peer = name.endsWith(".meta") ? name.slice(0,-5) : name + ".meta";
			guards.add(peer);
			if (changed.includes(peer)) selected.add(peer);
			if (name.endsWith(".meta") && !session.files.has(peer) && !current.has(peer))
				throw new Error("Folder or orphan metadata requires manual review: " + name);
		}
		const names = [...selected].sort();
		const states = [...guards].sort().map(n => [n,session.files.get(n)?.hash ?? null,current.get(n)?.hash ?? null]);
		const approve = sha256(JSON.stringify([p.checkpoint,states]));
		if (p.action === "preview") return {paths:names, states, approve};
		if (p.approve !== approve) throw new Error("Missing or stale approval. Preview the selected files again.");
		if (!beforeWrite) throw new Error("Rollback requires an Editor dirty-state and reservation check.");
		return await restore(root,p.checkpoint,names,session.files,current,[...guards],beforeWrite,guard,signal);
	} finally {
		if (lock) {
			await fs.rmdir(path.join(lock,owner));
			await fs.rmdir(lock);
		}
	}
}
