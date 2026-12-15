import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { z } from "zod";
import {
	checkMemoryCancellation, checkMemoryDirectory, memoryErrorCode, ProjectMemoryError, readMemoryFile, relativeProjectPath, sha256,
} from "./project-memory-index.js";

export const memoryKind = z.enum(["decision", "verified_scenario", "note"]);
export const memoryTitle = z.string().trim().min(1).max(240);
export const memoryText = z.string().trim().min(1).max(4000);
export const memoryEvidence = z.string().trim().min(1).max(1024);
export const memoryPath = z.string().trim().min(1).max(512);
export const memorySourcesLimit = 12;
const memoryDirectory = ".unity-mcp-memory";
const fileLimit = 64 * 1024;
const verificationFileLimit = 16 * 1024 * 1024;
const verificationByteLimit = 96 * 1024 * 1024;
const verificationCountLimit = 128;
const recordReadLimit = 1000;
const storeEntryLimit = 4000;

export const memoryIdPattern = /^[a-f0-9]{64}$/;
const digest = z.string().regex(memoryIdPattern);
const sourceShape = z.strictObject({ path: memoryPath, hash: digest, metaHash: digest.nullable().optional() });
const recordShape = z.strictObject({
	format: z.literal(1), id: digest, recordedAt: z.iso.datetime(), kind: memoryKind, title: memoryTitle,
	text: memoryText, evidence: memoryEvidence.optional(), sources: z.array(sourceShape).min(1).max(memorySourcesLimit),
});
export type SourceSnapshot = z.infer<typeof sourceShape>;
export type MemoryRecord = z.infer<typeof recordShape>;
type RecordData = Pick<MemoryRecord, "kind" | "title" | "text" | "evidence" | "sources">;

const packageFile = (relative: string) => /^Packages\/[^/]+\//.test(relative) && !relative.endsWith(".meta");
const assetFile = (relative: string) => relative.startsWith("Assets/") && !relative.endsWith(".meta");

// Format 1 serialized an untracked package meta as null in the ID tuple.
// Preserve those IDs and distinguish a newly observed absence from an untracked file.
const idOf = (record: RecordData) => sha256(JSON.stringify([1, record.kind, record.title, record.text, record.evidence ?? null,
	record.sources.map(source => [source.path, source.hash,
		packageFile(source.path) && source.metaHash === null ? "missing" : source.metaHash])]));

export function sourcePath(raw: string): string {
	const relative = relativeProjectPath(raw);
	if (!/^(?:Assets|Packages|ProjectSettings)\/.+/.test(relative))
		throw new ProjectMemoryError("INVALID_PATH", "Use a source path under Assets, Packages or ProjectSettings.");
	return relative;
}

export function sourceReader(root: string, signal?: AbortSignal) {
	const pending = new Map<string, Promise<SourceSnapshot>>();
	let bytesRead = 0;
	function reserve(bytes: number) {
		if (bytesRead + bytes > verificationByteLimit)
			throw new ProjectMemoryError("SOURCE_READ_LIMIT", "Project memory reached its source verification byte limit.");
		bytesRead += bytes;
	}
	async function capture(relative: string): Promise<SourceSnapshot> {
		const contents = await readMemoryFile(root, relative, verificationFileLimit, signal, reserve);
		const source: SourceSnapshot = { path: relative, hash: sha256(contents) };
		if (assetFile(relative) || packageFile(relative)) {
			try {
				source.metaHash = sha256(await readMemoryFile(root, `${relative}.meta`, 1024 * 1024, signal, reserve));
			} catch (error) {
				if (memoryErrorCode(error) !== "ENOENT") throw error;
				source.metaHash = null;
			}
		}
		return source;
	}
	return async (raw: string) => {
		checkMemoryCancellation(signal);
		const relative = sourcePath(raw);
		let source = pending.get(relative);
		if (!source) {
			if (pending.size >= verificationCountLimit)
				throw new ProjectMemoryError("SOURCE_READ_LIMIT", "Project memory reached its source verification file limit.");
			source = capture(relative);
			pending.set(relative, source);
		}
		return source;
	};
}

type SourceReader = ReturnType<typeof sourceReader>;

export async function memoryFreshness(record: MemoryRecord, readSource: SourceReader, signal?: AbortSignal) {
	const sources = await Promise.all(record.sources.map(async saved => {
		try {
			const current = await readSource(saved.path);
			// Earlier records for package files covered only the source itself.
			const legacyPackage = packageFile(saved.path) && saved.metaHash === undefined;
			const changed = current.hash !== saved.hash || (!legacyPackage && current.metaHash !== saved.metaHash);
			return { path: saved.path, status: changed ? "changed" as const : "current" as const };
		} catch (error) {
			checkMemoryCancellation(signal);
			const code = memoryErrorCode(error);
			return { path: saved.path, status: code === "ENOENT" ? "missing" as const : "unverified" as const, code };
		}
	}));
	const status = sources.some(s => s.status === "changed" || s.status === "missing") ? "stale"
		: sources.some(s => s.status === "unverified") ? "unknown" : "current";
	return { status, sources };
}

export async function loadMemoryRecord(root: string, id: string, signal?: AbortSignal): Promise<MemoryRecord | undefined> {
	if (!memoryIdPattern.test(id)) throw new ProjectMemoryError("INVALID_ARGS", "Use a complete project memory ID.");
	let data: Buffer;
	try {
		data = await readMemoryFile(root, `${memoryDirectory}/${id}.json`, fileLimit, signal);
	} catch (error) {
		if (memoryErrorCode(error) === "ENOENT") return undefined;
		throw error;
	}
	try {
		const record = recordShape.parse(JSON.parse(data.toString("utf8")));
		if (record.id !== id || idOf(record) !== id || (record.kind === "verified_scenario" && !record.evidence)) throw new Error();
		for (const source of record.sources) {
			const relative = sourcePath(source.path);
			if (assetFile(relative) && source.metaHash === undefined) throw new Error();
		}
		return record;
	} catch {
		throw new ProjectMemoryError("INVALID_MEMORY_RECORD", "Cannot read this project memory record.", { id });
	}
}

// A record ID includes all of its content except the creation time. Coalesce
// concurrent saves in this server so one request publishes the canonical copy.
const pendingSaves = new Map<string, Promise<MemoryRecord>>();

export async function saveMemoryRecord(root: string, data: RecordData, signal?: AbortSignal): Promise<MemoryRecord> {
	checkMemoryCancellation(signal);
	const id = idOf(data);
	const key = path.join(root, memoryDirectory, id);
	for (;;) {
		const active = pendingSaves.get(key);
		if (!active) break;
		// If the first caller canceled, the next caller still gets its own attempt.
		const saved = await active.catch(() => undefined);
		checkMemoryCancellation(signal);
		if (saved) return saved;
	}
	const write = publishRecord(root, id, data, signal);
	pendingSaves.set(key, write);
	try { return await write; }
	finally { pendingSaves.delete(key); }
}

async function publishRecord(root: string, id: string, data: RecordData, signal?: AbortSignal) {
	const directory = path.join(root, memoryDirectory);
	await checkMemoryDirectory(path.join(root, "Assets"));
	try { await fs.mkdir(directory, { mode: 0o700 }); }
	catch (error) { if (memoryErrorCode(error) !== "EEXIST") throw error; }
	await checkMemoryDirectory(directory);
	const existing = await loadMemoryRecord(root, id, signal);
	if (existing) return existing;
	const record: MemoryRecord = { format: 1, id, recordedAt: new Date().toISOString(), ...data };
	const temporary = path.join(directory, `.${randomUUID()}.tmp`);
	const handle = await fs.open(temporary, "wx", 0o600);
	try {
		try { await handle.writeFile(JSON.stringify(record) + "\n", { signal }); }
		finally { await handle.close(); }
		checkMemoryCancellation(signal);
		await checkMemoryDirectory(directory);
		checkMemoryCancellation(signal);
		try {
			await fs.rename(temporary, path.join(directory, `${id}.json`));
		} catch (error) {
			// A separate CLI process can publish the same file while we write.
			// Windows may refuse the replacement. Accept only a validated winner.
			if (!["EPERM", "EACCES", "EEXIST"].includes(memoryErrorCode(error))) throw error;
			const winner = await loadMemoryRecord(root, id, signal);
			if (!winner) throw error;
			return winner;
		}
	} finally {
		await fs.unlink(temporary).catch(() => undefined);
	}
	return record;
}

export async function listMemoryRecords(root: string, signal?: AbortSignal) {
	const directory = path.join(root, memoryDirectory);
	const records: MemoryRecord[] = [];
	const issues: { path: string; code: string }[] = [];
	let issueCount = 0;
	function issue(relative: string, code: string) {
		issueCount++;
		if (issues.length < 20) issues.push({ path: relative, code });
	}
	try {
		await checkMemoryDirectory(directory);
	} catch (error) {
		const code = memoryErrorCode(error);
		if (code !== "ENOENT") issue(memoryDirectory, code);
		return { records, complete: issueCount === 0, issues, issueCount };
	}
	const ids: string[] = [];
	let entries = 0;
	try {
		for await (const entry of await fs.opendir(directory)) {
			checkMemoryCancellation(signal);
			if (++entries > storeEntryLimit) {
				issue(memoryDirectory, "MEMORY_READ_LIMIT");
				break;
			}
			const id = entry.name.endsWith(".json") ? entry.name.slice(0, -5) : "";
			if (!memoryIdPattern.test(id)) continue;
			if (ids.length >= recordReadLimit) {
				issue(memoryDirectory, "MEMORY_READ_LIMIT");
				break;
			}
			if (entry.isFile()) ids.push(id);
			else issue(`${memoryDirectory}/${entry.name}`, "UNSAFE_PATH");
		}
	} catch (error) {
		checkMemoryCancellation(signal);
		issue(memoryDirectory, memoryErrorCode(error));
	}
	for (let i = 0; i < ids.length; i += 12) {
		await Promise.all(ids.slice(i, i + 12).map(async id => {
			try {
				const record = await loadMemoryRecord(root, id, signal);
				if (record) records.push(record);
				else issue(`${memoryDirectory}/${id}.json`, "FILE_CHANGED");
			} catch (error) {
				checkMemoryCancellation(signal);
				issue(`${memoryDirectory}/${id}.json`, memoryErrorCode(error));
			}
		}));
	}
	records.sort((a, b) => b.recordedAt.localeCompare(a.recordedAt) || a.id.localeCompare(b.id));
	return { records, complete: issueCount === 0, issues, issueCount };
}
