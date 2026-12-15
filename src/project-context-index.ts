import { createHash } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import {
	checkMemoryCancellation, checkMemoryDirectory, fileInfo, memoryErrorCode, ProjectMemoryError,
	readFile, relativeProjectPath, sha256, signature, yamlKinds,
} from "./project-memory-index.js";

export type ContextKind = "script" | "document" | "asset" | "meta" | "source";
type SymbolLocation = { name: string; kind: string; line: number };
type Reference = { guid: string; line: number };
export interface ContextFile {
	path: string;
	kind: ContextKind;
	stamp: string;
	hash: string;
	modifiedAt: string;
	text: string;
	symbols: SymbolLocation[];
	references: Reference[];
	guid?: string;
	issue?: string;
}
const MiB = 1024 * 1024;
const sourceExtensions = new Set([".asmdef", ".asmref", ".shader", ".hlsl", ".cginc", ".compute", ".uxml", ".uss", ".tss"]);
const excluded = /^(?:\.|node_modules$|Library$|obj$|bin$|Temp$|Logs$|UserSettings$|PackageCache$|Builds?$)|~$/i;
const sensitiveName = /credential|secret|password|private[-_ ]?key|api[-_ ]?key|access[-_ ]?token|keystore|^\.?env(?:\.|$)/i;
export const sensitiveText = /-----BEGIN [\w ]*PRIVATE KEY-----|(?:password|passwd|secret|api[_-]?key|token|authorization)["']?\s*[:=]\s*["']?[\w+/.=-]{6}|(?:gh[pousr]_|github_pat_|sk-|AKIA)[a-z0-9_-]{16}|:\/\/[^\s/:@]{1,120}:[^\s/@]{1,120}@|\bbearer\s+[a-z0-9_.=/-]{12,}/i;

export function documentPath(raw: string) {
	const relative = relativeProjectPath(raw);
	if (/[\x00-\x1f]/.test(relative) || !/\.(?:md|mdx|rst|txt)$/i.test(relative) || relative.split("/").some(part => excluded.test(part) || sensitiveName.test(part)))
		throw new ProjectMemoryError("INVALID_DOCUMENT", "List individual non-sensitive Markdown, reStructuredText or text files in the project.");
	return relative;
}

function classify(file: string): ContextKind | undefined {
	const ext = path.extname(file).toLowerCase();
	if (ext === ".cs") return "script";
	if (ext === ".meta") return "meta";
	if (yamlKinds.has(ext)) return "asset";
	if (sourceExtensions.has(ext)) return "source";
}

// Lightweight declaration hints, never semantic compiler results. Blank comments
// and literals without moving line numbers or joining tokens across their edges.
function declarations(source: string, file: ContextFile) {
	const literals = new Set<string>();
	let line = 1, start = 0;
	const code = source.replace(/\/\/[^\n]*|\/\*[\s\S]*?(?:\*\/|$)|"""[\s\S]*?(?:"""|$)|@"(?:[^"]|"")*"|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'/g,
		(s: string, at: number) => {
			// A string literal is only a hint, even as the argument of a Unity API.
			const guid = /^@?"([a-f0-9]{32})"$/i.exec(s)?.[1].toLowerCase();
			if (guid && !/^0+$/.test(guid) && !literals.has(guid)) {
				if (literals.size < 2048) {
					literals.add(guid);
					for (; start < at; start++) if (source[start] === "\n") line++;
					file.references.push({ guid, line });
				} else file.issue = "REFERENCE_LIMIT";
			}
			return s.replace(/[^\n]/g, " ");
		});
	line = 0;
	for (const row of code.split("\n")) {
		line++;
		if (row.length > 4096) { file.issue = "LONG_LINE"; continue; }
		for (const match of row.matchAll(/\b(class|struct|interface|enum|record(?:\s+(?:class|struct))?|namespace)\s+(@?[\p{L}_][\p{L}\d_.]*)|(?:^|[;{}])\s*(?:\[[^\]]+\]\s*)*(?:(?:public|private|internal|protected|static|async|virtual|override|sealed|abstract|extern|partial|new|unsafe)\s+)*([\w.<>?,[\]]+)\s+(@?\w+)(?:<[^>]+>)?\s*\(/gu)) {
			if (["new", "return", "throw", "await", "yield", "else", "using"].includes(match[3])) continue;
			if (file.symbols.length >= 512) { file.issue = "SYMBOL_LIMIT"; return; }
			file.symbols.push({ name: (match[2] ?? match[4]).slice(0, 200), kind: match[1] ?? "method", line });
		}
	}
}

function parse(relative: string, kind: ContextKind, bytes: Buffer, stamp: string, modifiedAt: string): ContextFile {
	let text: string;
	try { text = new TextDecoder("utf8", { fatal: true }).decode(bytes); }
	catch { throw new ProjectMemoryError("BINARY_OR_ENCODING", "Expected UTF-8."); }
	if (/[\x00-\x08\x0e-\x1f]/.test(text)) throw new ProjectMemoryError("BINARY_OR_ENCODING", "Expected text.");
	if (sensitiveText.test(text)) throw new ProjectMemoryError("SENSITIVE_CONTENT", "Skipped possible secret.");
	const file: ContextFile = { path: relative, kind, stamp, modifiedAt, hash: sha256(bytes), text: "", symbols: [], references: [] };
	if (kind === "script") declarations(text, file);
	if (kind !== "asset" && kind !== "meta") file.text = text;
	if (kind === "asset" && !/^(?:%YAML\b|--- !u!)/.test(text)) return { ...file, issue: "UNSUPPORTED_SERIALIZATION" };
	if (kind === "meta") {
		const identity = /^guid:[ \t]*([a-f0-9]{32})[ \t]*\r?$/gim;
		const first = identity.exec(text);
		if (!first || /^0+$/.test(first[1]) || identity.test(text)) return { ...file, issue: "INVALID_META_GUID" };
		file.guid = Buffer.from(first[1], "hex").toString("hex");
	}
	if (kind !== "document" && kind !== "script") {
		const seen = new Set<string>();
		let line = 1, start = 0;
		for (const match of text.matchAll(/\b(?:guid|m_AssetGUID)[:=][ \t]*([a-f0-9]{32})\b/gi)) {
			// A sliced string could otherwise retain the entire serialized asset in V8.
			const guid = Buffer.from(match[1], "hex").toString("hex");
			if (guid === file.guid || /^0+$/.test(guid) || seen.has(guid)) continue;
			if (seen.size >= 2048) { file.issue = "REFERENCE_LIMIT"; break; }
			seen.add(guid);
			for (; start < match.index; start++) if (text[start] === "\n") line++;
			file.references.push({ guid, line });
		}
	}
	return file;
}

export async function scanContext(root: string, docs: string[], previous?: Map<string, ContextFile>, signal?: AbortSignal, force = false) {
	await checkMemoryDirectory(root);
	const files = new Map<string, ContextFile>();
	const present = new Set<string>();
	const issues: { path: string; code: string }[] = [];
	const deadline = Date.now() + 30_000;
	let entries = 0, bytesRead = 0, reused = 0, issueCount = 0, textSize = 0, locations = 0;
	function issue(path: string, code: string) {
		if (++issueCount <= 15) issues.push({ path, code });
	}
	function proceed() {
		checkMemoryCancellation(signal);
		return entries <= 100_000 && Date.now() < deadline;
	}
	async function inspect(relative: string, kind: ContextKind) {
		try {
			const filename = path.join(root, relative);
			const info = await fileInfo(filename, kind === "asset" ? 16 * MiB : 2 * MiB);
			const stamp = signature(info);
			let file = previous?.get(relative);
			if (!force && file?.stamp === stamp) reused++;
			else {
				if (bytesRead + Number(info.size) > 256 * MiB) return issue(relative, "BYTE_LIMIT");
				bytesRead += Number(info.size);
				file = parse(relative, kind, await readFile(filename, info, signal), stamp, info.mtime.toISOString());
			}
			const count = file.references.length + file.symbols.length;
			if (textSize + file.text.length > 32 * MiB || locations + count > 200_000) return issue(relative, "CACHE_LIMIT");
			textSize += file.text.length;
			locations += count;
			if (file.issue) issue(relative, file.issue);
			files.set(relative, file);
		} catch (error) {
			checkMemoryCancellation(signal);
			issue(relative, memoryErrorCode(error));
		}
	}
	// Explicit docs need the same ancestor checks as traversed directories.
	for (const doc of docs) {
		if (!proceed()) break;
		try {
			let folder = root;
			for (const part of doc.split("/").slice(0, -1)) await checkMemoryDirectory(folder = path.join(folder, part));
			await inspect(doc, "document");
		} catch (error) { checkMemoryCancellation(signal); issue(doc, memoryErrorCode(error)); }
	}
	const pending = ["Packages", "Assets"];
	while (pending.length && proceed()) {
		const directory = pending.pop()!;
		const absolute = path.join(root, directory);
		const candidates: [string, ContextKind][] = [];
		try {
			await checkMemoryDirectory(absolute);
			for await (const entry of await fs.opendir(absolute)) {
				entries++;
				if (!proceed()) break;
				const relative = directory + "/" + entry.name;
				if (excluded.test(entry.name)) continue;
				if (relative.length > 512 || /[\\:\x00-\x1f]/.test(entry.name) || entry.isSymbolicLink()) issue(relative.slice(0, 512), "UNSAFE_PATH");
				else if (sensitiveName.test(entry.name)) issue(directory, "SENSITIVE_NAME");
				else if (entry.isDirectory()) { present.add(relative); pending.push(relative); }
				else if (entry.isFile()) {
					present.add(relative);
					const kind = classify(relative);
					if (kind) candidates.push([relative, kind]);
				}
			}
		} catch (error) {
			checkMemoryCancellation(signal);
			if (directory !== "Packages" || memoryErrorCode(error) !== "ENOENT") issue(directory, memoryErrorCode(error));
		}
		for (let i = 0; i < candidates.length && proceed(); i += 6)
			await Promise.all(candidates.slice(i, i + 6).map(([name, kind]) => inspect(name, kind)));
	}
	if (!proceed()) issue("", entries > 100_000 ? "ENTRY_LIMIT" : "TIME_LIMIT");
	const fingerprint = createHash("sha256");
	const targets = new Map<string, string[]>();
	const metadataOnly = new Set<string>();
	const changes = { added: 0, modified: 0, removed: 0, unverified: 0 };
	const examples: { path: string; change: keyof typeof changes; before?: string; after?: string }[] = [];
	function change(path: string, change: keyof typeof changes, before?: string, after?: string) {
		changes[change]++;
		if (examples.length < 12) examples.push({ path, change, before, after });
	}
	for (const name of [...files.keys()].sort()) {
		const file = files.get(name)!;
		if (file.guid) {
			const asset = name.slice(0, -5);
			if (!present.has(asset)) metadataOnly.add(asset);
			const list = targets.get(file.guid) ?? [];
			list.push(asset);
			targets.set(file.guid, list);
		}
		fingerprint.update(JSON.stringify([name, file.hash, file.guid && present.has(name.slice(0, -5))]) + "\n");
		const before = previous?.get(name)?.hash;
		if (before !== file.hash) change(name, before ? "modified" : "added", before, file.hash);
	}
	if (previous) for (const [name, old] of previous)
		if (!files.has(name)) change(name, issueCount ? "unverified" : "removed", old.hash);
	return { files, targets, metadataOnly, summary: { scannedAt: new Date().toISOString(), fingerprint: fingerprint.digest("hex"), complete: !issueCount,
		issueCount, issues, indexed: files.size, reused, bytesRead, changes, examples } };
}
export type Snapshot = Awaited<ReturnType<typeof scanContext>>;
