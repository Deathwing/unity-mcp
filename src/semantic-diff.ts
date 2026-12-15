import { execFile } from "node:child_process";
import { constants } from "node:fs";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { promisify } from "node:util";
import { fileURLToPath } from "node:url";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { diffImportSettings, diffUnity, parseUnity, type Change } from "./semantic-diff-yaml.js";

const execute = promisify(execFile);
const serverDirectory = fileURLToPath(new URL(".", import.meta.url));
const MAX_FILE = 2 * 1024 * 1024;
const MAX_META = 256 * 1024;
const MAX_READ = 32 * 1024 * 1024;
const MAX_LIST = 2 * 1024 * 1024;
const scopes = ["Assets", "Packages", "ProjectSettings"];
const serialized = /\.(unity|prefab|asset|mat|anim|controller|overridecontroller|playable|mask|preset|physicmaterial|physicsmaterial2d|mixer|rendertexture|spriteatlas|lighting|guiskin|fontsettings|terrainlayer)$/i;
export const revision = z.string().min(1).max(160).regex(/^[A-Za-z0-9_][A-Za-z0-9_/.^~-]*$/)
	.refine(v => !v.includes(".."), "Use a single commit, branch or tag.");
const schema = z.strictObject({
	base: revision.default("HEAD"), target: revision.default("WORKTREE"),
	paths: z.array(z.string().min(1).max(512)).min(1).max(32).optional(),
	maxFiles: z.int().min(1).max(32).default(12), maxChanges: z.int().min(1).max(300).default(80),
});
const json = z.toJSONSchema(schema);
export const SEMANTIC_DIFF_TOOL: Tool = {
	name: "unity_semantic_diff",
	description: "Compare Unity text assets and their metadata by object, component, property and prefab override. Defaults to HEAD versus WORKTREE, including untracked files. Supply paths to select project-relative files, or two Git revisions for an offline comparison.",
	annotations: { readOnlyHint: true },
	inputSchema: { type: "object", properties: json.properties as Record<string, object>, additionalProperties: false },
};

export function assetPath(raw: string) {
	const key = raw.replace(/\\/g, "/");
	const parts = key.split("/");
	if (key.length > 512 || parts.length < 2 || !scopes.includes(parts[0]) ||
		parts.some(part => !part || part === "." || part === ".." || /^\.git$/i.test(part) ||
			/[\x00-\x1f<>:"|?*]/.test(part) || /[ .]$/.test(part) ||
			/^(con|nul|prn|aux|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|$)/i.test(part))) {
		throw new Error("Provide literal files under Assets, Packages or ProjectSettings, without traversal or reserved path characters.");
	}
	if (!serialized.test(key) && !key.endsWith(".meta")) throw new Error("Select a serialized Unity asset or a .meta file.");
	const asset = key.endsWith(".meta") ? key.slice(0, -5) : key;
	if (!asset || asset.endsWith("/") || asset.endsWith("/..") || asset.endsWith("/.")) throw new Error("Invalid .meta asset path.");
	return asset;
}

type Git = (args: string[], maxBytes?: number) => Promise<Buffer>;
export function gitReader(project: string, signal: AbortSignal): Git {
	const env = { ...process.env, GIT_OPTIONAL_LOCKS: "0", GIT_TERMINAL_PROMPT: "0", GIT_NO_LAZY_FETCH: "1",
		GIT_ALLOW_PROTOCOL: "", GIT_NO_REPLACE_OBJECTS: "1", GIT_LITERAL_PATHSPECS: "1" };
	// The selected project determines the repository, even when the host was launched inside a Git hook.
	for (const name of ["GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES"])
		delete (env as NodeJS.ProcessEnv)[name];
	return async (args, maxBytes = MAX_LIST) => {
		signal.throwIfAborted();
		try {
			const { stdout } = await execute("git", ["-C", project, "-c", "core.fsmonitor=", "-c", "diff.autoRefreshIndex=false", ...args],
				{ cwd: serverDirectory, env, windowsHide: true, signal, encoding: "buffer", timeout: 10_000, maxBuffer: maxBytes });
			return stdout;
		} catch (error) {
			signal.throwIfAborted();
			if ((error as NodeJS.ErrnoException).code === "ERR_CHILD_PROCESS_STDIO_MAXBUFFER")
				throw new Error("Git output exceeded the discovery budget. Select individual files with paths.");
			const stderr = String((error as { stderr?: Buffer }).stderr ?? "").trim().slice(0, 360);
			throw new Error(`Could not read the selected Git project${stderr ? ": " + stderr : "."}`);
		}
	};
}

export async function commit(git: Git, rev: string) {
	const id = (await git(["rev-parse", "--verify", rev + "^{commit}"], 4096)).toString().trim();
	if (!/^(?:[a-f\d]{40}|[a-f\d]{64})$/.test(id)) throw new Error("Revision did not resolve to a single Git commit.");
	return id;
}
function pathsFrom(data: Buffer) {
	try { return new TextDecoder("utf-8", { fatal: true }).decode(data).split("\0").filter(Boolean); }
	catch { throw new Error("Git returned a non-UTF-8 name. Limit the comparison to individual UTF-8 paths."); }
}

async function discover(git: Git, base: string, target: string) {
	const options: string[] = [];
	if (target === "WORKTREE") {
		// Git can consult clean/process filters while checking a racy index entry. Inspect
		// config names only, and disable those drivers for this read-only subprocess.
		const keys = pathsFrom(await git(["config", "-z", "--name-only", "--list"]));
		const filters = new Set(keys.filter(k => /^filter\..+\.(clean|process|required)$/i.test(k)));
		for (const key of filters) options.push("-c", key + (key.endsWith(".required") ? "=false" : "="));
		if (options.join(" ").length > 4096) throw new Error("Too many configured Git filters. Select individual files with paths.");
	}
	const changed = pathsFrom(await git([...options, "diff", "--relative", "--name-only", "--no-ext-diff", "--no-textconv",
		"--no-renames", "--ignore-submodules=all", "-z", base, ...(target === "WORKTREE" ? [] : [target]), "--", ...scopes]));
	const names = target === "WORKTREE" ? changed.concat(pathsFrom(await git(["ls-files", "-z", "--others", "--exclude-standard", "--", ...scopes]))) : changed;
	const assets = names.filter(n => serialized.test(n) || n.endsWith(".meta"));
	if (assets.some(n => n.includes("\\"))) throw new Error("A Git filename contains a literal backslash. Select individual files with paths.");
	return [...new Set(assets.map(assetPath))].sort();
}

interface Entry { mode: string; id: string; size: number }
export async function treeEntries(git: Git, rev: string, paths: string[]) {
	const entries = new Map<string, Entry>();
	// Bounded batches fit Windows command line limits, including Unicode and quoting.
	for (let i = 0; i < paths.length; i += 12) {
		const rows = pathsFrom(await git(["ls-tree", "-lz", rev, "--", ...paths.slice(i, i + 12)]));
		for (const row of rows) {
			const m = /^(\d+) (?:blob|tree|commit) ([a-f\d]+) +(-|\d+)\t(.+)$/u.exec(row);
			if (!m) throw new Error("Unexpected Git tree record.");
			entries.set(m[4], { mode: m[1], id: m[2], size: Number(m[3]) });
		}
	}
	return entries;
}

type Reader = (file: string, limit: number) => Promise<Buffer | undefined>;
export function gitFiles(git: Git, entries: Map<string, Entry>, account: (size: number) => void): Reader {
	return async (file, limit) => {
		const entry = entries.get(file);
		if (!entry) return;
		if (!/^100(644|755)$/.test(entry.mode)) throw new Error("Git entry is a link, directory or submodule.");
		if (entry.size > limit) throw new Error(`Blob exceeds the ${limit}-byte file limit.`);
		account(entry.size);
		return git(["cat-file", "blob", entry.id], limit);
	};
}

function worktreeFiles(project: string, account: (size: number) => void): Reader {
	return async (file, limit) => {
		const listed = path.join(project, file);
		let handle: fs.FileHandle | undefined;
		try {
			const actual = await fs.realpath(listed);
			if (path.relative(listed, actual) !== "") throw new Error("Workspace path resolves through a link.");
			if (!(await fs.lstat(actual)).isFile()) throw new Error("Workspace entry is not a regular file.");
			handle = await fs.open(actual, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
			const stat = await handle.stat();
			if (!stat.isFile() || stat.size > limit) throw new Error(`Workspace file exceeds the ${limit}-byte limit or is not regular.`);
			account(stat.size);
			const data = Buffer.alloc(stat.size + 1);
			let used = 0;
			while (used < data.length) {
				const { bytesRead } = await handle.read(data, used, data.length - used, used);
				if (!bytesRead) break;
				used += bytesRead;
			}
			if (used !== stat.size) throw new Error("Workspace file changed size during the comparison.");
			return data.subarray(0, used);
		} catch (error) {
			if ((error as NodeJS.ErrnoException).code === "ENOENT") return;
			throw error;
		} finally { await handle?.close(); }
	};
}

export function decode(data: Buffer) {
	if (data.includes(0)) throw new Error("Binary serialization. Use Unity text serialization to inspect properties.");
	let text: string;
	try { text = new TextDecoder("utf-8", { fatal: true }).decode(data); }
	catch { throw new Error("Unsupported text encoding or binary serialization."); }
	if (text.startsWith("version https://git-lfs.github.com/spec/")) throw new Error("Git LFS pointer. The serialized blob is unavailable.");
	return text.replace(/\r\n/g, "\n");
}

export function guid(text?: string) {
	if (text === undefined) return;
	const matches = [...text.matchAll(/^guid:[ \t]*([0-9a-f]{32})[ \t]*$/gim)];
	if (matches.length !== 1) throw new Error("Metadata must contain one valid asset GUID.");
	return matches[0][1].toLowerCase();
}

interface Snapshot { path: string; asset?: string; metadata?: string; guid?: string; metadataError?: string; assetError?: string }
async function snapshot(file: string, side: string, read: Reader) {
	const result: Snapshot = { path: file };
	try {
		const raw = await read(file + ".meta", MAX_META);
		if (raw !== undefined) { result.metadata = decode(raw); result.guid = guid(result.metadata); }
	} catch (error) { result.metadataError = `${side} metadata: ${(error as Error).message}`; }
	if (serialized.test(file)) try {
		const raw = await read(file, MAX_FILE);
		if (raw !== undefined) result.asset = decode(raw);
	} catch (error) { result.assetError = `${side} asset: ${(error as Error).message}`; }
	return result;
}

function absent(side: Snapshot) { return !side.assetError && !side.metadataError && side.asset === undefined && side.metadata === undefined; }
interface Pair { before: Snapshot; after: Snapshot }
function matchMoves(pairs: Pair[]) {
	// Match only unambiguous disappearances and appearances. Two files that both
	// exist at the same time with the same GUID are not evidence of a move.
	const old = new Map<string, Pair | null>(), next = new Map<string, Pair | null>();
	for (const pair of pairs) {
		const a = pair.before.guid, b = pair.after.guid;
		if (a) old.set(a, old.has(a) ? null : pair);
		if (b) next.set(b, next.has(b) ? null : pair);
	}
	const consumed = new Set<Pair>();
	for (const [id, source] of old) {
		const dest = next.get(id);
		if (source && dest && source !== dest && absent(source.after) && absent(dest.before) &&
			!source.before.assetError && !dest.after.assetError) {
			dest.before = source.before;
			consumed.add(source);
		}
	}
	return pairs.filter(pair => !consumed.has(pair));
}

export async function runSemanticDiff(args: Record<string, unknown>, project: string, signal?: AbortSignal) {
	const input = schema.parse(args);
	if (input.base === "WORKTREE") throw new Error("Use WORKTREE as target and a Git revision as base.");
	if (!project) throw new Error("Select a Unity project under Git.");
	const root = await fs.realpath(project);
	const deadline = AbortSignal.timeout(60_000);
	const cancel = signal ? AbortSignal.any([signal, deadline]) : deadline;
	const git = gitReader(root, cancel);
	const base = await commit(git, input.base);
	const target = input.target === "WORKTREE" ? "WORKTREE" : await commit(git, input.target);
	const candidates = input.paths ? [...new Set(input.paths.map(assetPath))] : await discover(git, base, target);
	const selected = candidates.slice(0, input.maxFiles);
	const paths = selected.flatMap(file => serialized.test(file) ? [file, file + ".meta"] : [file + ".meta"]);
	let readBytes = 0, emitted = 0, totalChanges = 0, referenceRisks = 0;
	const account = (size: number) => {
		if (readBytes + size > MAX_READ) throw new Error("Comparison exceeds the 32 MiB read budget. Select fewer files.");
		readBytes += size;
	};
	const left = gitFiles(git, await treeEntries(git, base, paths), account);
	const right = target === "WORKTREE" ? worktreeFiles(root, account) : gitFiles(git, await treeEntries(git, target, paths), account);
	const pairs: Pair[] = [];
	for (const file of selected) {
		cancel.throwIfAborted();
		pairs.push({ before: await snapshot(file, "base", left), after: await snapshot(file, "target", right) });
	}
	const targetGuids = new Set(pairs.map(pair => pair.after.guid));
	const retiredGuids = new Set<string>();
	for (const { before, after } of pairs) {
		if (before.guid && !after.metadataError && !targetGuids.has(before.guid)) retiredGuids.add(before.guid);
	}
	const files = [];
	for (const { before, after } of matchMoves(pairs)) {
		const changes: Change[] = [];
		const diagnostics = [before.assetError, after.assetError, before.metadataError, after.metadataError]
			.filter((error): error is string => error !== undefined);
		const baseGuid = before.guid, targetGuid = after.guid;
		let changeCount = 0;
		const emit = (change: Change) => {
			changeCount++;
			totalChanges++;
			if (change.referenceRisk) referenceRisks++;
			if (emitted < input.maxChanges) { changes.push(change); emitted++; }
		};
		const moved = before.path !== after.path;
		if (moved) emit({ kind: "asset-moved", before: before.path, after: after.path });
		if (!before.metadataError && !after.metadataError) try {
			const a = before.metadata, b = after.metadata;
			if (baseGuid !== targetGuid) emit({ kind: "metadata", property: "guid",
				before: baseGuid ?? null, after: targetGuid ?? null,
				...(baseGuid && baseGuid !== targetGuid && { referenceRisk: "asset-guid-removed-or-changed" }) });
			if (a !== undefined && b !== undefined && a !== b) diffImportSettings(a, b, emit);
		} catch (error) { diagnostics.push("metadata: " + (error as Error).message); }
		if (!before.assetError && !after.assetError) try {
			const a = before.asset, b = after.asset;
			const baseDocs = a === undefined ? new Map() : parseUnity(a);
			const targetDocs = b === undefined ? new Map() : a === b ? baseDocs : parseUnity(b);
			if (a !== b || retiredGuids.size) diffUnity(baseDocs, targetDocs, emit, retiredGuids);
		} catch (error) { diagnostics.push("asset: " + (error as Error).message); }
		if (absent(before) && absent(after)) diagnostics.push("File and metadata are absent on both sides.");
		cancel.throwIfAborted();
		files.push({ path: after.path, ...(moved && { basePath: before.path }), baseGuid, targetGuid, changeCount, changes, diagnostics });
	}
	return { base, target, files, candidateFiles: candidates.length, omittedFiles: candidates.length - selected.length,
		totalChanges, omittedChanges: totalChanges - emitted, referenceRisks,
		complete: candidates.length === selected.length && totalChanges === emitted && files.every(f => !f.diagnostics.length) };
}
