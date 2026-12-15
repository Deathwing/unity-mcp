// editor-log — reads the Unity Editor's log straight from disk, so it answers
// while the editor's main thread is frozen, during a domain reload, in Safe
// Mode and when the bridge is down. No Unity round trip, ever.
//
// Which file: an explicit `path`; else the `-logFile` of the editor process
// that serves the selected project (several editors can be open, each with
// its own log); else, for Unity 6.6+, the project-relative Logs/Editor.log
// that the per-user Editor.log's startup stub redirects to; else the per-user
// default Editor.log. `previous:true` reads the -prev sibling of that file,
// the log of the session before the last editor restart.
//
// Reading is bounded: tails and greps walk the file backwards in chunks and
// stop as soon as they have enough, so a 100 MB log costs a few hundred KB of
// I/O. The file is opened read-only with libuv's default share mode (Windows:
// read+write+delete sharing), so the editor keeps writing while we read.
//
// Cursors: every call returns `cursor`, an opaque string that encodes the byte
// offset just past the last complete line returned plus a fingerprint of the
// file (inode + hash of its first KB). `since {cursor}` returns only what was
// appended after it; when the editor restarted (Editor.log rotated to
// Editor-prev.log), the file was truncated or rewritten, the call says
// `reset:true` and reads the new file from its start.

import * as child_process from "node:child_process";
import { createHash } from "node:crypto";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import * as vm from "node:vm";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";

type JsonObject = Record<string, unknown>;

export type LogLevel = "exception" | "error" | "warning";

const LEVEL_RANK: Record<LogLevel, number> = { warning: 1, error: 2, exception: 3 };

export const EDITOR_LOG_ACTIONS = ["tail", "since", "grep", "section", "paths"] as const;
export type EditorLogAction = (typeof EDITOR_LOG_ACTIONS)[number];
export const EDITOR_LOG_SECTIONS = ["compile", "reload", "crash"] as const;
export type EditorLogSection = (typeof EDITOR_LOG_SECTIONS)[number];

const DEFAULT_LINES = 100;
const MAX_LINES = 5_000;
const DEFAULT_MAX_CHARS = 20_000;
const MIN_MAX_CHARS = 500;
const MAX_MAX_CHARS = 200_000;
const DEFAULT_MAX_MATCHES = 50;
const MAX_MATCHES = 500;
const MAX_CONTEXT = 20;
/** How far back a filtered tail / grep / section looks by default. */
const DEFAULT_SCAN_MB = 16;
const MAX_SCAN_MB = 256;
/** Raw bytes one `since` call consumes at most; `more:true` says there is more. */
const SINCE_READ_BYTES = 4 * 1024 * 1024;
const CHUNK_BYTES = 256 * 1024;
/** Lines longer than this are clipped in the output (grep matching sees up to MAX_MATCH_LINE_CHARS). */
const MAX_LINE_CHARS = 4_000;
const CURSOR_HEAD_BYTES = 1_024;
const PROCESS_CACHE_MS = 15_000;

// ─── Line classification ─────────────────────────────────────

/** An exception type name: `Exception`, `NullReferenceException`, `System.IO.IOException`. */
const EXCEPTION_TOKEN_RE = /\b(?:[A-Z]\w*\.)*(?:[A-Z]\w*)?Exception\b(?!\w)/g;
const UNHANDLED_RE = /\bUnhandled exception\b/;

/**
 * True when the line names an exception type — not merely a file or folder
 * whose name contains "Exception" (`Assets/Net/NetworkException.cs`,
 * `Plugins\MyException.dll`), which import and refresh lines are full of.
 */
function mentionsException(line: string): boolean {
	if (UNHANDLED_RE.test(line)) return true;
	for (const m of line.matchAll(EXCEPTION_TOKEN_RE)) {
		const start = m.index ?? 0;
		const before = start > 0 ? line[start - 1] : "";
		const after = line.slice(start + m[0].length);
		if (before === "/" || before === "\\") continue; // a path segment
		if (/^[/\\]/.test(after)) continue; // a folder
		if (/^\.[A-Za-z0-9]{1,10}\b/.test(after)) continue; // a file name with an extension
		return true;
	}
	return false;
}

const ERROR_RE = /\berror CS\d{4}\b|\berror\s*:|^\s*\[?error\]?\b|\bfatal\b|\bassertion failed\b|\bfailed\b|Crash!!!|\bcrash(?:ed)?\b|\babort(?:ed|ing)?\b|\bsegmentation fault\b|\bSIG(?:SEGV|ABRT|BUS|ILL|FPE)\b/i;
const WARNING_RE = /\bwarning CS\d{4}\b|\bwarning\s*:|^\s*\[?warning\]?\b|\[warn\]/i;

/** Heuristic severity of one Editor.log line (null = informational). */
export function classifyLogLine(line: string): LogLevel | null {
	if (mentionsException(line)) return "exception";
	if (ERROR_RE.test(line)) return "error";
	if (WARNING_RE.test(line)) return "warning";
	return null;
}

/** True when `line` passes a minimum-level filter ("exception" means exceptions only). */
export function lineMeetsLevel(line: string, level: LogLevel): boolean {
	const found = classifyLogLine(line);
	return found !== null && LEVEL_RANK[found] >= LEVEL_RANK[level];
}

const STACK_LINE_RES: RegExp[] = [
	/^\s+at\s+\S/, // .NET / Mono: "  at Foo.Bar () [0x00000] in <…>:0"
	/^at\s+[\w.<>`$+]+[.:][\w<>`$.]+\s*\(/, // unindented .NET frame
	/^[\w.<>`+$\-[\],|/]+:[\w.<>`$\-[\],|]+\s?\(.*\)(?:\s+\(at .+\))?\s*$/, // Unity: "UnityEngine.Debug:LogError (object)"
	/^[\w.<>`+$\-[\],|/]+\.[\w<>`$\-[\],|]+\s?\(.*\)\s*(?:\(at .+\)|\[0x[0-9a-fA-F]+\] in .+)\s*$/, // exception frame: "Player.Update () (at Assets/Player.cs:42)"
	/^\(wrapper [\w-]+\) /, // Mono wrapper frame
	/^\(Filename: .* Line: -?\d+\)\s*$/,
	/^Rethrow as \w/,
	/^\s*(?:#\d+\s+)?0x[0-9A-Fa-f]{6,}\s/, // native frame
	/^\s*\[\s*\d+\]\s+0x[0-9A-Fa-f]+/, // native frame, indexed
	/^--- End of (?:inner exception|stack trace from previous location)/,
];

/** True for a stack-frame line (managed, Unity-style or native) or a "(Filename: … Line: n)" trailer. */
export function isStackTraceLine(line: string): boolean {
	return STACK_LINE_RES.some((re) => re.test(line));
}

function isTrailerLine(line: string): boolean {
	return line.trim() === "" || isStackTraceLine(line);
}

function clipLine(text: string): string {
	return text.length > MAX_LINE_CHARS ? `${text.slice(0, MAX_LINE_CHARS)}…[+${text.length - MAX_LINE_CHARS} chars]` : text;
}

// ─── Raw line reading ────────────────────────────────────────

interface RawLine {
	text: string;
	/** Byte offset of the first byte of the line. */
	start: number;
	/** Byte offset just past the line's newline (or past its last byte when incomplete). */
	end: number;
	/** False for a trailing line the editor has not finished writing (no newline yet). */
	complete: boolean;
}

function decodeLine(buf: Buffer, from: number, to: number): string {
	let end = to;
	if (end > from && buf[end - 1] === 0x0d) end -= 1; // CRLF
	return buf.toString("utf8", from, end);
}

function readRange(fd: number, start: number, end: number): Buffer {
	const buf = Buffer.allocUnsafe(Math.max(0, end - start));
	let done = 0;
	while (done < buf.length) {
		const n = fs.readSync(fd, buf, done, buf.length - done, start + done);
		if (n === 0) break;
		done += n;
	}
	return done === buf.length ? buf : buf.subarray(0, done);
}

interface ScanStats {
	scanned: number;
}

/**
 * Yields the lines of [from, to) from the LAST to the first, reading
 * `chunkBytes` at a time. A trailing segment without a newline comes first,
 * marked incomplete. When `from` falls inside a line, that partial first line
 * is not yielded — it started before the window.
 */
function* linesBackward(fd: number, from: number, to: number, stats: ScanStats, chunkBytes = CHUNK_BYTES): Generator<RawLine> {
	const fromIsLineStart = from === 0 || readRange(fd, from - 1, from)[0] === 0x0a;
	let pos = to;
	let carry: Buffer = Buffer.alloc(0);
	let sawNewline = false;
	while (pos > from) {
		const readStart = Math.max(from, pos - chunkBytes);
		const chunk = readRange(fd, readStart, pos);
		stats.scanned += chunk.length;
		const buf = carry.length > 0 ? Buffer.concat([chunk, carry]) : chunk;
		let segEnd = buf.length;
		let nl = segEnd > 0 ? buf.lastIndexOf(0x0a, segEnd - 1) : -1;
		while (nl !== -1) {
			if (!sawNewline) {
				// Everything after the file's last newline: a line still being written.
				if (segEnd > nl + 1) {
					yield { text: decodeLine(buf, nl + 1, segEnd), start: readStart + nl + 1, end: readStart + segEnd, complete: false };
				}
				sawNewline = true;
			} else {
				yield { text: decodeLine(buf, nl + 1, segEnd), start: readStart + nl + 1, end: readStart + segEnd + 1, complete: true };
			}
			segEnd = nl;
			nl = nl > 0 ? buf.lastIndexOf(0x0a, nl - 1) : -1;
		}
		carry = buf.subarray(0, segEnd);
		pos = readStart;
	}
	if (!fromIsLineStart) return; // the window's first line started earlier
	if (!sawNewline) {
		if (carry.length > 0) yield { text: decodeLine(carry, 0, carry.length), start: from, end: from + carry.length, complete: false };
	} else if (to > from) {
		yield { text: decodeLine(carry, 0, carry.length), start: from, end: from + carry.length + 1, complete: true };
	}
}

/** Byte offset just past the last complete line (= size unless the editor is mid-line). */
function endOfLastCompleteLine(log: OpenLog): number {
	for (const line of linesBackward(log.fd, 0, log.size, { scanned: 0 })) return line.complete ? log.size : line.start;
	return log.size;
}

/** Complete lines of [from, to) in file order, plus the unterminated tail when it reaches EOF. */
function linesForward(fd: number, from: number, to: number, atEof: boolean): { lines: RawLine[]; partial: RawLine | null; consumedTo: number } {
	const buf = readRange(fd, from, to);
	const lines: RawLine[] = [];
	let start = 0;
	let nl = buf.indexOf(0x0a, start);
	while (nl !== -1) {
		lines.push({ text: decodeLine(buf, start, nl), start: from + start, end: from + nl + 1, complete: true });
		start = nl + 1;
		nl = buf.indexOf(0x0a, start);
	}
	let partial: RawLine | null = null;
	let consumedTo = from + start;
	if (start < buf.length) {
		const rest: RawLine = { text: decodeLine(buf, start, buf.length), start: from + start, end: from + buf.length, complete: false };
		if (atEof) {
			partial = rest;
		} else if (lines.length === 0) {
			// One line longer than the whole read budget: consume it clipped so
			// the cursor still moves forward.
			lines.push({ ...rest, complete: true });
			consumedTo = rest.end;
		}
	}
	return { lines, partial, consumedTo };
}

// ─── Entries (a message line plus its stack trace) ───────────

interface Entry {
	head: RawLine | null;
	trailer: RawLine[];
	start: number;
	end: number;
}

function groupEntries(lines: RawLine[]): Entry[] {
	const entries: Entry[] = [];
	let current: Entry | null = null;
	for (const line of lines) {
		if (isTrailerLine(line.text)) {
			if (!current) current = { head: null, trailer: [], start: line.start, end: line.end };
			current.trailer.push(line);
			current.end = line.end;
			continue;
		}
		if (current) entries.push(current);
		current = { head: line, trailer: [], start: line.start, end: line.end };
	}
	if (current) entries.push(current);
	return entries;
}

interface FilterOptions {
	level?: LogLevel;
	stripStackTraces: boolean;
}

function entryPasses(entry: Entry, filter: FilterOptions): boolean {
	if (!filter.level) return true;
	return entry.head !== null && lineMeetsLevel(entry.head.text, filter.level);
}

function renderEntry(entry: Entry, filter: FilterOptions): string[] {
	const out: string[] = [];
	if (entry.head) out.push(clipLine(entry.head.text));
	if (!filter.stripStackTraces) for (const line of entry.trailer) out.push(clipLine(line.text));
	return out;
}

// ─── Cursor ──────────────────────────────────────────────────

interface FileIdentity {
	pathKey: string;
	ino: string;
}

function pathKeyOf(logPath: string): string {
	const normalized = path.resolve(logPath);
	return createHash("sha1").update(process.platform === "win32" ? normalized.toLowerCase() : normalized).digest("hex").slice(0, 8);
}

function headHash(fd: number, length: number): string {
	return createHash("sha1").update(readRange(fd, 0, length)).digest("hex").slice(0, 12);
}

export function encodeCursor(id: FileIdentity, fd: number, offset: number): string {
	const headLen = Math.min(CURSOR_HEAD_BYTES, offset);
	return `v1.${id.pathKey}.${id.ino}.${headLen}.${headHash(fd, headLen)}.${offset}`;
}

export type CursorCheck =
	| { ok: true; offset: number }
	| { ok: false; reason: "rotated" | "truncated" | "rewritten" | "other_file" | "invalid"; detail: string };

/**
 * Validates a cursor against the open file. A bare number (or digit string)
 * is accepted as a plain byte offset and only checked for truncation.
 */
export function checkCursor(cursor: unknown, id: FileIdentity, fd: number, size: number): CursorCheck {
	if (typeof cursor === "number" || (typeof cursor === "string" && /^\d+$/.test(cursor.trim()))) {
		const offset = Number(cursor);
		if (!Number.isSafeInteger(offset) || offset < 0) return { ok: false, reason: "invalid", detail: "cursor must be a non-negative byte offset" };
		return offset > size
			? { ok: false, reason: "truncated", detail: `the log is ${size} bytes, shorter than the cursor offset ${offset}` }
			: { ok: true, offset };
	}
	if (typeof cursor !== "string") return { ok: false, reason: "invalid", detail: "cursor must be the string returned by a previous call" };
	const m = /^v1\.([0-9a-f]{8})\.([0-9a-z]+)\.(\d+)\.([0-9a-f]{12})\.(\d+)$/.exec(cursor.trim());
	if (!m) return { ok: false, reason: "invalid", detail: "unrecognised cursor format" };
	const [, pathKey, ino, headLenRaw, hash, offsetRaw] = m;
	const offset = Number(offsetRaw);
	const headLen = Number(headLenRaw);
	if (!Number.isSafeInteger(offset)) return { ok: false, reason: "invalid", detail: "cursor offset out of range" };
	// encodeCursor always hashes min(1024, offset) bytes. Anything else is
	// forged — and an unchecked length here would size the head read (2e9 → a
	// ~2 GB allocation).
	if (headLen !== Math.min(CURSOR_HEAD_BYTES, offset)) return { ok: false, reason: "invalid", detail: "cursor header length does not match its offset" };
	if (pathKey !== id.pathKey) return { ok: false, reason: "other_file", detail: "the cursor belongs to a different log file" };
	if (ino !== "0" && id.ino !== "0" && ino !== id.ino) {
		return { ok: false, reason: "rotated", detail: "the log file was replaced (editor restart: Editor.log rotated to Editor-prev.log)" };
	}
	if (offset > size) return { ok: false, reason: "truncated", detail: `the log is ${size} bytes, shorter than the cursor offset ${offset}` };
	if (headHash(fd, headLen) !== hash) return { ok: false, reason: "rewritten", detail: "the start of the log changed (rewritten in place)" };
	return { ok: true, offset };
}

// ─── Log file resolution ─────────────────────────────────────

export interface EditorProcessInfo {
	pid: number;
	/** argv when the OS gives it exactly (Linux /proc); otherwise parsed from commandLine. */
	args?: string[];
	commandLine?: string;
	/** Full image path (Windows CIM ExecutablePath), when readable. */
	executablePath?: string;
	/** Process start, epoch ms, when the OS reports it. */
	startTimeMs?: number;
}

export interface ParsedEditorProcess {
	pid: number;
	projectPath?: string;
	/** `-logFile` value as given ("-" = stdout, no file). */
	logFile?: string;
	/** Asset import workers are Unity.exe too, with their own Logs/AssetImportWorker*.log. */
	isWorker: boolean;
	/** Not an editor at all: Unity Hub ships a "unity.exe serve" helper under its resources folder. */
	isHelper: boolean;
	startTimeMs?: number;
}

const HUB_HELPER_IMAGE = /unity hub[\\/]resources[\\/]unity\.exe/i;

/** Splits a command line with Windows-style double-quote rules (backslash only escapes a quote). */
export function parseCommandLineArgs(commandLine: string): string[] {
	const args: string[] = [];
	let current = "";
	let inQuotes = false;
	let hasToken = false;
	for (let i = 0; i < commandLine.length; i += 1) {
		const ch = commandLine[i];
		if (ch === "\\" && commandLine[i + 1] === '"') {
			current += '"';
			hasToken = true;
			i += 1;
			continue;
		}
		if (ch === '"') {
			inQuotes = !inQuotes;
			hasToken = true;
			continue;
		}
		if (!inQuotes && /\s/.test(ch)) {
			if (hasToken) args.push(current);
			current = "";
			hasToken = false;
			continue;
		}
		current += ch;
		hasToken = true;
	}
	if (hasToken) args.push(current);
	return args;
}

/**
 * Value of a Unity command-line flag (case-insensitive). Unquoted paths with
 * spaces (macOS `ps` output) are re-joined up to the next "-flag" token; a
 * lone "-" (`-logFile -`, log to stdout) is returned as is.
 */
export function readFlagValue(args: string[], flag: string): string | undefined {
	const wanted = flag.toLowerCase();
	const index = args.findIndex((a) => a.toLowerCase() === wanted);
	if (index === -1 || index + 1 >= args.length) return undefined;
	const first = args[index + 1];
	if (first === "-") return "-";
	if (first.startsWith("-")) return undefined;
	const parts = [first];
	for (let i = index + 2; i < args.length && !args[i].startsWith("-"); i += 1) parts.push(args[i]);
	return parts.join(" ");
}

export function parseEditorProcess(info: EditorProcessInfo): ParsedEditorProcess {
	const args = info.args ?? parseCommandLineArgs(info.commandLine ?? "");
	const projectPath = readFlagValue(args, "-projectPath") ?? readFlagValue(args, "-createProject");
	const logFile = readFlagValue(args, "-logFile");
	const name = readFlagValue(args, "-name") ?? "";
	const isWorker = /AssetImportWorker/i.test(name) || args.some((a) => /AssetImportWorker/i.test(a));
	// Hub's helper is often listed unquoted ("C:/Program Files/Unity Hub/resources/unity.exe serve"),
	// which splits its path into several tokens: match the raw text and any "serve" token too. A
	// process with an empty command line (elevated / another user) stays an editor, project unknown.
	const isHelper = HUB_HELPER_IMAGE.test(info.executablePath ?? "") ||
		HUB_HELPER_IMAGE.test(info.commandLine ?? args.join(" ")) ||
		/unity hub[\\/]resources[\\/]/i.test(args[0] ?? "") ||
		(projectPath === undefined && args.some((a, i) => i > 0 && a.toLowerCase() === "serve"));
	return {
		pid: info.pid,
		...(projectPath !== undefined && { projectPath }),
		...(logFile !== undefined && { logFile }),
		isWorker,
		isHelper,
		...(info.startTimeMs !== undefined && { startTimeMs: info.startTimeMs }),
	};
}

/** The per-user default Editor.log for a platform. */
export function defaultEditorLogPath(
	platform: NodeJS.Platform = process.platform,
	env: NodeJS.ProcessEnv = process.env,
	home: string = os.homedir(),
): string {
	if (platform === "win32") {
		const localAppData = env.LOCALAPPDATA && env.LOCALAPPDATA.trim() !== "" ? env.LOCALAPPDATA : path.join(home, "AppData", "Local");
		return path.win32.join(localAppData, "Unity", "Editor", "Editor.log");
	}
	if (platform === "darwin") return path.posix.join(home, "Library", "Logs", "Unity", "Editor.log");
	return path.posix.join(home, ".config", "unity3d", "Editor.log");
}

/** Editor.log → Editor-prev.log (what Unity rotates the old log to on startup). */
export function previousLogPath(logPath: string): string {
	const ext = path.extname(logPath);
	return path.join(path.dirname(logPath), `${path.basename(logPath, ext)}-prev${ext}`);
}

/** Same project folder: the same path (case-insensitive on Windows and macOS), or one folder on disk reached through a junction, subst drive or 8.3 name. */
export function sameProject(a: string, b: string): boolean {
	const norm = (p: string) => path.resolve(p).replace(/[\\/]+$/, "");
	const samePath = (x: string, y: string) => process.platform === "win32" || process.platform === "darwin"
		? norm(x).toLowerCase() === norm(y).toLowerCase()
		: norm(x) === norm(y);
	if (samePath(a, b)) return true;
	try {
		return samePath(fs.realpathSync.native(a), fs.realpathSync.native(b));
	} catch {
		return false;
	}
}

// ─── Unity 6.6+ project-relative logs ────────────────────────
//
// Unity 6.6 starts every editor session in the per-user Editor.log, then
// writes "Logs moved to project-relative Editor.log file … See:" plus the
// target path and continues in <project>/Logs/Editor.log (rotated to
// Editor-prev.log on the next start, like the default log). The per-user file
// is shared by every editor, so its stub names whichever editor started LAST.

const REDIRECT_RE = /Logs moved to project-relative Editor\.log file/;

export interface LogRedirect {
	/** The project-relative log the stub points at. */
	target: string;
	/** The project that owns it (the target's grandparent when it lives in Logs/). */
	project?: string;
}

/** Remove Unity's -timestamps / UNITY_EXT_LOGGING prefix at the start of each line. */
export function stripExtendedLogPrefix(text: string): string {
	return text.replace(/^[^\S\r\n]*\d{4,}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z\|0x[0-9a-f]+\|/gim, "");
}

/** The redirect named by a startup stub (the last one in `text`), or null. */
export function parseLogRedirect(text: string): LogRedirect | null {
	const lines = stripExtendedLogPrefix(text).split(/\r?\n/);
	for (let i = lines.length - 1; i >= 0; i -= 1) {
		if (!REDIRECT_RE.test(lines[i])) continue;
		for (let j = i + 1; j < Math.min(lines.length, i + 4); j += 1) {
			const raw = lines[j].trim();
			if (raw === "") continue;
			// On exit Unity appends "Shut down." to the path line without a newline.
			const m = /^(.*\.log)(?:\s*Shut down\.?)?\s*$/i.exec(raw) ?? /^(.+?\.log)/i.exec(raw);
			if (!m) return null;
			const target = path.normalize(m[1]);
			const dir = path.dirname(target);
			return { target, ...(path.basename(dir).toLowerCase() === "logs" && { project: path.dirname(dir) }) };
		}
		return null;
	}
	return null;
}

/** The project a log's session opened, from its startup header ("-projectPath" / "Successfully changed project path to:"). */
export function parseLogProject(head: string): string | undefined {
	head = stripExtendedLogPrefix(head);
	const changed = /Successfully changed project path to:\s*(.+?)\s*$/m.exec(head);
	if (changed) return changed[1];
	const arg = /^-projectPath\r?\n(.+?)\s*$/im.exec(head);
	return arg ? arg[1] : undefined;
}

export interface LogProbe {
	exists: boolean;
	mtimeMs?: number;
	sizeBytes?: number;
	/** Set when the file is a Unity 6.6+ startup stub. */
	redirect?: LogRedirect | null;
	/** Project from the session header, when the file has one. */
	project?: string;
}

const PROBE_HEAD_BYTES = 32 * 1024;
const PROBE_TAIL_BYTES = 8 * 1024;

/** Cheap look at a log: stat, a redirect stub at its end, the project in its header. */
export function probeLogFile(logPath: string): LogProbe {
	let fd: number | undefined;
	try {
		fd = fs.openSync(logPath, fs.constants.O_RDONLY | (fs.constants.O_NONBLOCK ?? 0));
		const st = fs.fstatSync(fd);
		if (!st.isFile()) return { exists: false };
		const tail = readRange(fd, Math.max(0, st.size - PROBE_TAIL_BYTES), st.size).toString("utf8");
		const redirect = parseLogRedirect(tail);
		const project = redirect?.project ?? parseLogProject(readRange(fd, 0, Math.min(st.size, PROBE_HEAD_BYTES)).toString("utf8"));
		return { exists: true, mtimeMs: st.mtimeMs, sizeBytes: st.size, redirect, ...(project && { project }) };
	} catch {
		return { exists: false };
	} finally {
		if (fd !== undefined) fs.closeSync(fd);
	}
}

export interface EditorLogScope {
	projectPath?: string;
	pid?: number;
}

export interface ResolvedEditorLog {
	path: string;
	source: "argument" | "process-logFile" | "redirect" | "project-log" | "default";
	/** Why this file was chosen, in words. */
	resolution: string;
	/** The per-user Editor.log whose startup stub led here. */
	redirectedFrom?: string;
	pid?: number;
	project?: string;
	previous?: boolean;
	notes: string[];
	candidates: Array<{ pid: number; project: string | null; log: string }>;
}

function logPathFor(proc: ParsedEditorProcess, defaultPath: string): string {
	if (!proc.logFile || proc.logFile === "-") return defaultPath;
	return path.isAbsolute(proc.logFile) || !proc.projectPath ? path.resolve(proc.logFile) : path.resolve(proc.projectPath, proc.logFile);
}

export function projectLogPath(projectPath: string): string {
	return path.join(projectPath, "Logs", "Editor.log");
}

/**
 * The project-relative log to read instead of the per-user default, or null.
 * Follows the default log's stub when it names this project (or no project
 * is scoped); when the stub belongs to another editor, or the default is a
 * full log of another project, this project's own Logs/Editor.log wins.
 */
function followProjectLog(defaultPath: string, project: string | undefined, probe: (p: string) => LogProbe, notes: string[]): { path: string; source: "redirect" | "project-log"; resolution: string } | null {
	const def = probe(defaultPath);
	const own = project ? projectLogPath(project) : undefined;
	const ownProbe = own ? probe(own) : undefined;
	if (def.redirect) {
		const forUs = !project || !def.redirect.project || sameProject(def.redirect.project, project);
		if (forUs) {
			if (probe(def.redirect.target).exists) {
				return { path: def.redirect.target, source: "redirect", resolution: `the per-user Editor.log is a Unity 6.6+ startup stub ("Logs moved to project-relative Editor.log") that names this file${project ? "" : " (no project scoped: the stub names the editor that started last)"}` };
			}
			notes.push(`The per-user Editor.log redirects to ${def.redirect.target}, which does not exist (yet); showing the stub.`);
			return null;
		}
		if (own && ownProbe?.exists) {
			return { path: own, source: "project-log", resolution: `the per-user Editor.log is the startup stub of another editor (${def.redirect.project}); this project's Unity 6.6+ log is its own Logs/Editor.log` };
		}
		notes.push(`The per-user Editor.log is the startup stub of another editor (${def.redirect.project}) and ${own ?? "this project"} does not exist; showing the stub.`);
		return null;
	}
	if (!own || !ownProbe?.exists) return null;
	if (def.exists && def.project && !sameProject(def.project, project!)) {
		return { path: own, source: "project-log", resolution: `the per-user Editor.log belongs to another project (${def.project}); this project's Logs/Editor.log is its own log` };
	}
	if (!def.exists || (ownProbe.mtimeMs ?? 0) > (def.mtimeMs ?? 0)) {
		return { path: own, source: "project-log", resolution: `this project's Logs/Editor.log (Unity 6.6+ project-relative log) is newer than the per-user Editor.log${def.exists ? "" : ", which does not exist"}` };
	}
	return null;
}

/**
 * Picks the log for the selected editor among the running ones. Pure unless
 * `probe` is given; with it, Unity 6.6+ project-relative logs are followed.
 * Precedence: explicit path > the editor's -logFile > the project-relative
 * log the default's stub redirects to > the per-user default.
 */
export function chooseEditorLog(input: {
	processes: ParsedEditorProcess[];
	scope: EditorLogScope;
	defaultPath: string;
	explicitPath?: string;
	previous?: boolean;
	probe?: (p: string) => LogProbe;
}): ResolvedEditorLog {
	const editors = input.processes.filter((p) => !p.isWorker && !p.isHelper);
	const defaultIsStub = input.probe && !input.explicitPath && editors.length > 0 ? Boolean(input.probe(input.defaultPath).redirect) : false;
	const candidateLog = (p: ParsedEditorProcess) => {
		const log = logPathFor(p, input.defaultPath);
		if (log !== input.defaultPath || !defaultIsStub || !p.projectPath) return log;
		return input.probe!(projectLogPath(p.projectPath)).exists ? projectLogPath(p.projectPath) : log;
	};
	const candidates = editors.map((p) => ({ pid: p.pid, project: p.projectPath ?? null, log: candidateLog(p) }));
	const notes: string[] = [];
	const finish = (resolved: Omit<ResolvedEditorLog, "notes" | "candidates" | "previous">): ResolvedEditorLog => {
		if (!input.previous) return { ...resolved, notes, candidates };
		if (resolved.source === "process-logFile") notes.push("Unity only rotates the default and project-relative Editor.log; a -logFile log usually has no -prev sibling.");
		return { ...resolved, path: previousLogPath(resolved.path), previous: true, resolution: `${resolved.resolution}; previous:true reads its -prev sibling (the session before the last restart)`, notes, candidates };
	};

	if (input.explicitPath) return finish({ path: path.resolve(input.explicitPath), source: "argument", resolution: "the caller's path argument (always wins)" });

	let selected: ParsedEditorProcess | undefined;
	if (input.scope.pid !== undefined) selected = editors.find((p) => p.pid === input.scope.pid);
	if (!selected && input.scope.projectPath) {
		selected = editors.find((p) => p.projectPath !== undefined && sameProject(p.projectPath, input.scope.projectPath!));
	}
	if (!selected && editors.length === 1) selected = editors[0];
	if (!selected && editors.length > 1) {
		notes.push(`${editors.length} editors are running and none is selected (set UNITY_PROJECT_PATH or pass projectPath); showing the shared per-user log (or what its startup stub points to) — see candidates for each editor's log.`);
	}

	if (selected && selected.logFile && selected.logFile !== "-") {
		return finish({ path: logPathFor(selected, input.defaultPath), source: "process-logFile", resolution: `the -logFile argument of editor pid ${selected.pid}`, pid: selected.pid, ...(selected.projectPath && { project: selected.projectPath }) });
	}
	const project = selected?.projectPath ?? input.scope.projectPath;
	const ids = { ...(selected && { pid: selected.pid }), ...(project && { project }) };
	const projectLog = input.probe ? followProjectLog(input.defaultPath, project, input.probe, notes) : null;
	if (projectLog) return finish({ ...projectLog, redirectedFrom: input.defaultPath, ...ids });
	if (selected) {
		const sharing = editors.filter((p) => !p.logFile || p.logFile === "-").length;
		if (sharing > 1 && !defaultIsStub) notes.push(`${sharing} running editors have no -logFile and share the default Editor.log; lines may come from either.`);
		if (selected.logFile === "-") notes.push("The selected editor logs to stdout (-logFile -); showing the default Editor.log instead.");
	}
	return finish({
		path: input.defaultPath,
		source: "default",
		resolution: selected ? `the per-user default Editor.log (editor pid ${selected.pid} has no -logFile and no project-relative log)` : "the per-user default Editor.log (no running editor selected)",
		...(selected && { pid: selected.pid }),
		...(selected?.projectPath && { project: selected.projectPath }),
	});
}

function execFileText(file: string, args: string[], timeoutMs: number, env?: NodeJS.ProcessEnv): Promise<string> {
	return new Promise((resolve, reject) => {
		child_process.execFile(file, args, { encoding: "utf8", timeout: timeoutMs, windowsHide: true, maxBuffer: 8 * 1024 * 1024, ...(env && { env }) }, (err, stdout) => {
			if (err) reject(err);
			else resolve(stdout);
		});
	});
}

/** Running Unity editor processes with their command lines (empty on failure). */
export async function listUnityProcesses(): Promise<EditorProcessInfo[]> {
	try {
		if (process.platform === "win32") {
			const script = "Get-CimInstance Win32_Process -Filter \"Name='Unity.exe'\" | ForEach-Object { [pscustomobject]@{ProcessId=$_.ProcessId;CommandLine=$_.CommandLine;ExecutablePath=$_.ExecutablePath;Created=$(if($_.CreationDate){$_.CreationDate.ToUniversalTime().ToString('o')}else{$null})} } | ConvertTo-Json -Compress";
			const out = await execFileText("powershell.exe", [
				"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
				"-EncodedCommand", Buffer.from(script, "utf16le").toString("base64"),
			], 10_000);
			const trimmed = out.trim();
			if (trimmed === "") return [];
			const parsed = JSON.parse(trimmed) as unknown;
			const rows = Array.isArray(parsed) ? parsed : [parsed];
			return rows
				.filter((r): r is { ProcessId: number; CommandLine?: string | null; ExecutablePath?: string | null; Created?: string | null } => typeof r === "object" && r !== null && typeof (r as JsonObject).ProcessId === "number")
				.map((r) => {
					const started = typeof r.Created === "string" ? Date.parse(r.Created) : NaN;
					return {
						pid: r.ProcessId,
						commandLine: r.CommandLine ?? "",
						...(typeof r.ExecutablePath === "string" && r.ExecutablePath.length > 0 && { executablePath: r.ExecutablePath }),
						...(Number.isFinite(started) && { startTimeMs: started }),
					};
				});
		}
		if (process.platform === "linux") {
			const result: EditorProcessInfo[] = [];
			for (const entry of fs.readdirSync("/proc")) {
				if (!/^\d+$/.test(entry)) continue;
				try {
					if (fs.readFileSync(`/proc/${entry}/comm`, "utf8").trim() !== "Unity") continue;
					const args = fs.readFileSync(`/proc/${entry}/cmdline`, "utf8").split("\0").filter((a) => a.length > 0);
					result.push({ pid: Number(entry), args });
				} catch {
					// process exited or is not ours to read
				}
			}
			return result;
		}
		return parseMacUnityProcesses(await execFileText("ps", ["-axww", "-o", "pid=,lstart=,args="], 10_000, { ...process.env, LC_ALL: "C" }));
	} catch {
		return [];
	}
}

/**
 * The Unity editors in macOS `ps -o pid=,lstart=,args=` output (LC_ALL=C). lstart is the local start time to the
 * second, e.g. "Wed Dec  9 15:47:02 2026": the launch ledger and the initial-import check need it.
 */
export function parseMacUnityProcesses(out: string): EditorProcessInfo[] {
	return out
		.split("\n")
		.map((line) => /^\s*(\d+)\s+(\w{3}\s+\w{3}\s+\d+\s+[\d:]+\s+\d{4})\s+(.*)$/.exec(line))
		.filter((m): m is RegExpExecArray => m !== null && /\/Unity\.app\/Contents\/MacOS\/Unity(\s|$)/.test(m[3]))
		.map((m) => {
			const started = Date.parse(m[2]);
			return { pid: Number(m[1]), args: m[3].split(/\s+/), ...(Number.isFinite(started) && { startTimeMs: started }) };
		});
}

let processCache: { at: number; value: Promise<EditorProcessInfo[]> } | null = null;

/** listUnityProcesses with a short cache, so `since` polling does not spawn PowerShell every call. */
export function listUnityProcessesCached(now = Date.now()): Promise<EditorProcessInfo[]> {
	if (!processCache || now - processCache.at > PROCESS_CACHE_MS) {
		processCache = { at: now, value: listUnityProcesses() };
	}
	return processCache.value;
}

/** Drops the cached listing — after launching an editor, or when a cheaper check saw a process it lacks. */
export function invalidateProcessCache(): void {
	processCache = null;
}

// ─── Operations on one open log ──────────────────────────────

interface OpenLog {
	fd: number;
	size: number;
	mtimeMs: number;
	id: FileIdentity;
}

function openLog(logPath: string): OpenLog {
	const fd = fs.openSync(logPath, "r");
	try {
		const st = fs.fstatSync(fd, { bigint: true });
		return {
			fd,
			size: Number(st.size),
			mtimeMs: Number(st.mtimeMs),
			id: { pathKey: pathKeyOf(logPath), ino: st.ino.toString(36) },
		};
	} catch (err) {
		fs.closeSync(fd);
		throw err;
	}
}

function capFromStart(lines: string[], maxChars: number): { lines: string[]; truncated: boolean } {
	let total = lines.reduce((n, l) => n + l.length + 1, 0);
	let dropFrom = 0;
	while (total > maxChars && dropFrom < lines.length - 1) {
		total -= lines[dropFrom].length + 1;
		dropFrom += 1;
	}
	const kept = lines.slice(dropFrom);
	let clipped = false;
	if (kept.length === 1 && kept[0].length > maxChars) {
		kept[0] = `…${kept[0].slice(kept[0].length - maxChars + 1)}`;
		clipped = true;
	}
	return { lines: kept, truncated: dropFrom > 0 || clipped };
}

export interface TailOptions extends FilterOptions {
	lines: number;
	maxChars: number;
	scanBytes: number;
}

export interface TailResult {
	text: string;
	lineCount: number;
	/** Byte offset just past the last complete line (the cursor position). */
	endOffset: number;
	scannedBytes: number;
	reachedStart: boolean;
	truncated: boolean;
	matchedEntries?: number;
}

/** Last `lines` lines (with `level`: last `lines` matching entries) of an open log. */
function tailOpen(log: OpenLog, opts: TailOptions): TailResult {
	const stats: ScanStats = { scanned: 0 };
	let endOffset = log.size;
	let first = true;
	let reachedStart = true;
	const filtered = opts.level !== undefined;
	const collected: string[][] = []; // newest first; each item = one entry's (or one line's) output lines
	let count = 0;
	let traceBuf: RawLine[] = []; // trailer lines seen (backwards) since the last head line

	for (const line of linesBackward(log.fd, 0, log.size, stats)) {
		if (first) {
			if (!line.complete) endOffset = line.start;
			first = false;
		}
		if (count >= opts.lines || ((filtered || opts.stripStackTraces) && stats.scanned > opts.scanBytes)) {
			reachedStart = false;
			break;
		}
		if (!filtered) {
			if (opts.stripStackTraces && isTrailerLine(line.text)) continue;
			collected.push([clipLine(line.text)]);
			count += 1;
			continue;
		}
		if (isTrailerLine(line.text)) {
			traceBuf.unshift(line);
			continue;
		}
		const entry: Entry = { head: line, trailer: traceBuf, start: line.start, end: traceBuf.at(-1)?.end ?? line.end };
		traceBuf = [];
		if (entryPasses(entry, opts)) {
			collected.push(renderEntry(entry, opts));
			count += 1;
		}
	}
	const forward = collected.reverse().flat();
	const capped = capFromStart(forward, opts.maxChars);
	return {
		text: capped.lines.join("\n"),
		lineCount: capped.lines.length,
		endOffset,
		scannedBytes: stats.scanned,
		reachedStart,
		truncated: capped.truncated,
		...(filtered && { matchedEntries: count }),
	};
}

export interface SinceResult {
	text: string;
	lineCount: number;
	endOffset: number;
	more: boolean;
	partialLine?: string;
}

/** Complete lines appended after `offset`, filtered, capped at maxChars (cursor stops where output stopped). */
function sinceOpen(log: OpenLog, offset: number, opts: FilterOptions & { maxChars: number }): SinceResult {
	const to = Math.min(log.size, offset + SINCE_READ_BYTES);
	const atEof = to === log.size;
	const { lines, partial, consumedTo } = linesForward(log.fd, offset, to, atEof);
	const out: string[] = [];
	let chars = 0;
	let endOffset = consumedTo;
	let stoppedEarly = false;
	for (const entry of groupEntries(lines)) {
		if (!entryPasses(entry, opts)) continue;
		const rendered = renderEntry(entry, opts);
		const size = rendered.reduce((n, l) => n + l.length + 1, 0);
		if (chars + size > opts.maxChars && out.length > 0) {
			endOffset = entry.start;
			stoppedEarly = true;
			break;
		}
		if (size > opts.maxChars) {
			const joined = rendered.join("\n");
			out.push(`${joined.slice(0, opts.maxChars)}…[entry clipped]`);
			chars += opts.maxChars;
			continue;
		}
		out.push(...rendered);
		chars += size;
	}
	return {
		text: out.join("\n"),
		lineCount: out.length,
		endOffset,
		more: stoppedEarly || !atEof,
		...(partial && !stoppedEarly && { partialLine: clipLine(partial.text) }),
	};
}

export interface GrepMatch {
	offset: number;
	line: string;
	before?: string[];
	after?: string[];
}

export interface GrepOptions extends FilterOptions {
	regex: RegExp;
	context: number;
	maxMatches: number;
	maxChars: number;
	from: number;
	/** Test override of the regex time budget. */
	regexBudget?: RegexBudget;
}

// ─── Bounded regex matching ──────────────────────────────────

/** Matching sees at most this much of one line, so one huge line cannot dominate. */
const MAX_MATCH_LINE_CHARS = 64_000;
/** One batch of lines may run the client's regex this long before it is interrupted. */
export const GREP_BATCH_BUDGET_MS = 750;
/** All batches of one grep together. */
export const GREP_TOTAL_BUDGET_MS = 4_000;
const GREP_BATCH_LINES = 4_096;
const GREP_BATCH_CHARS = 512 * 1024;

export interface RegexBudget {
	batchMs: number;
	totalMs: number;
}

/**
 * The grep pattern comes from the client, and the server runs every session
 * on one event loop: a catastrophic pattern (`^(a+)+$`) would freeze all of
 * them. Matching therefore runs inside a vm context, whose `timeout` lets V8
 * interrupt even a backtracking regex, in batches (the caller yields between
 * them) under a per-batch and a total time budget. Returns null once the
 * budget is spent; the pattern travels as data, never as code.
 */
export function createBoundedLineMatcher(regex: RegExp, budget: RegexBudget = { batchMs: GREP_BATCH_BUDGET_MS, totalMs: GREP_TOTAL_BUDGET_MS }): (lines: string[]) => boolean[] | null {
	const context = vm.createContext({ __source: regex.source, __flags: regex.flags.replace(/[gy]/g, ""), __lines: null as string[] | null });
	vm.runInContext(
		"var __re = new RegExp(__source, __flags);" +
		"function __match(ls, cap) { var out = new Array(ls.length); for (var i = 0; i < ls.length; i++) { var s = ls[i]; out[i] = __re.test(s.length > cap ? s.slice(0, cap) : s); } return out; }",
		context,
	);
	const script = new vm.Script(`__match(__lines, ${MAX_MATCH_LINE_CHARS})`);
	let spent = 0;
	return (lines) => {
		const remaining = budget.totalMs - spent;
		if (remaining <= 0) return null;
		context.__lines = lines;
		const started = performance.now();
		try {
			const out = script.runInContext(context, { timeout: Math.max(1, Math.floor(Math.min(budget.batchMs, remaining))) }) as ArrayLike<boolean>;
			return Array.from(out, Boolean);
		} catch (err) {
			if ((err as NodeJS.ErrnoException).code === "ERR_SCRIPT_EXECUTION_TIMEOUT") return null;
			throw err;
		} finally {
			spent += performance.now() - started;
			context.__lines = null;
		}
	};
}

/** Newest-first backward grep with context; returned in file order. */
async function grepOpen(log: OpenLog, opts: GrepOptions): Promise<{ matches: GrepMatch[]; scannedBytes: number; reachedStart: boolean; truncated: boolean; endOffset: number; timedOut: boolean }> {
	const stats: ScanStats = { scanned: 0 };
	const matches: GrepMatch[] = []; // newest first
	const open: GrepMatch[] = []; // matches still collecting before-context
	const recent: string[] = []; // lines visited just before (= after in file order), newest visited last
	let chars = 0;
	let truncated = false;
	let reachedStart = true;
	let timedOut = false;
	let endOffset = log.size;
	let first = true;
	const matcher = createBoundedLineMatcher(opts.regex, opts.regexBudget);
	const lines = linesBackward(log.fd, opts.from, log.size, stats);
	let exhausted = false;
	scan: while (!exhausted) {
		const batch: RawLine[] = [];
		let batchChars = 0;
		while (batch.length < GREP_BATCH_LINES && batchChars < GREP_BATCH_CHARS) {
			const next = lines.next();
			if (next.done) {
				exhausted = true;
				break;
			}
			if (first) {
				if (!next.value.complete) endOffset = next.value.start;
				first = false;
			}
			if (opts.stripStackTraces && isTrailerLine(next.value.text)) continue;
			batch.push(next.value);
			batchChars += Math.min(next.value.text.length, MAX_MATCH_LINE_CHARS);
		}
		if (batch.length === 0) break;
		const hits = matcher(batch.map((l) => l.text));
		if (hits === null) {
			timedOut = true;
			reachedStart = false;
			break;
		}
		for (let b = 0; b < batch.length; b++) {
			if (step(batch[b], hits[b])) {
				reachedStart = false;
				break scan;
			}
		}
		// Let other sessions' requests run between batches.
		if (!exhausted) await new Promise<void>((resolve) => setImmediate(resolve));
	}
	for (const m of matches) if (m.before && m.before.length === 0) delete m.before;
	for (const m of matches) if (m.after && m.after.length === 0) delete m.after;
	return { matches: matches.reverse(), scannedBytes: stats.scanned, reachedStart: reachedStart && opts.from === 0, truncated, endOffset, timedOut };

	/** One line, newest first; true when the scan can stop. */
	function step(line: RawLine, regexHit: boolean): boolean {
		const text = clipLine(line.text);
		for (const m of open) m.before!.unshift(text);
		for (let i = open.length - 1; i >= 0; i -= 1) if (open[i].before!.length >= opts.context) open.splice(i, 1);

		const isMatch = regexHit && (!opts.level || lineMeetsLevel(line.text, opts.level));
		if (isMatch && matches.length < opts.maxMatches && !truncated) {
			const after = opts.context > 0 ? recent.slice(-opts.context).reverse() : [];
			// Before-context is not read yet; budget it at the after-context's size.
			const afterChars = after.reduce((n, l) => n + l.length + 1, 0);
			const size = text.length + 1 + afterChars * 2;
			if (chars + size > opts.maxChars && matches.length > 0) {
				truncated = true;
			} else {
				const match: GrepMatch = { offset: line.start, line: text };
				if (opts.context > 0) {
					match.after = after;
					match.before = [];
					open.push(match);
				}
				chars += size;
				matches.push(match);
			}
		}
		if (opts.context > 0) {
			recent.push(text);
			if (recent.length > opts.context) recent.shift();
		}
		return (matches.length >= opts.maxMatches || truncated) && open.length === 0;
	}
}

// ─── Sections ────────────────────────────────────────────────

const COMPILE_START_RE = /\[ScriptCompilation\] Requested script compilation|Starting: .*ScriptCompilationBuildProgram/;
const COMPILE_END_RE = /\*\*\* Tundra build (success|failed)(?: \(([\d.]+) seconds\))?/;
const RELOAD_BEGIN_RE = /Begin MonoManager ReloadAssembly/;
const RELOAD_REASON_RE = /^Reloading assemblies (?:after|for) .*/;
// "Completed reload" before Unity 2022.2; "Finished resetting the current domain" from 2022.3 on, and the only end line a player log has.
const RELOAD_COMPLETED_RE = /(?:Completed reload|Finished resetting the current domain), in\s+([\d.]+) seconds/;
const RELOAD_PROFILING_RE = /Domain Reload Profiling:\s*(\d+)\s*ms/;
const REFRESH_RE = /Asset Pipeline Refresh \(id=[^)]*\): Total: ([\d.]+) seconds(?: - Initiated by (.+))?/;
// A reload attempt that never began: its "Reloading assemblies …" line belongs to it, not to a later reload.
const RELOAD_REFUSED_RE = /Will not reload assemblies|^Reloading assemblies failed/;
// Unity's license check, written between a reload's reason and its begin line: a [Licensing::…] line and its indented details.
const LICENSING_LINE_RE = /^\[Licensing::\w+\]/;
const INDENTED_LINE_RE = /^[ \t]+\S/;
/** A reload's reason sits at most this many lines above its begin line, not counting license-check output. */
const RELOAD_REASON_WINDOW = 5;
/** How many lines the reason search reads at most, license-check output included. */
const RELOAD_REASON_LOOKBACK = 64;
const CRASH_RE = /Crash!!!|Native Crash Reporting|Received signal SIG[A-Z]+|Obtained \d+ stack frames|A crash has been intercepted|Unity Editor has crashed|abort\(\) has been called|Aborting batchmode due to|\bFatal Error\b|Unhandled Exception:/;
const SESSION_BANNER = "Unity Editor version";

function readTailText(log: OpenLog, scanBytes: number): { lines: string[]; startOffset: number } {
	const start = Math.max(0, log.size - scanBytes);
	const buf = readRange(log.fd, start, log.size);
	let text = buf.toString("utf8");
	if (start > 0) text = text.slice(text.indexOf("\n") + 1); // drop the partial first line
	return { lines: text.split("\n").map((l) => l.replace(/\r$/, "")), startOffset: start };
}

function lastIndex(lines: string[], re: RegExp, before = lines.length): number {
	for (let i = Math.min(before, lines.length) - 1; i >= 0; i -= 1) if (re.test(lines[i])) return i;
	return -1;
}

function blockText(lines: string[], opts: FilterOptions & { maxChars: number }): { text: string; truncated: boolean } {
	const kept = opts.stripStackTraces ? lines.filter((l) => !isTrailerLine(l)) : lines;
	const text = kept.map(clipLine).join("\n");
	return text.length > opts.maxChars ? { text: `${text.slice(0, opts.maxChars)}…`, truncated: true } : { text, truncated: false };
}

// ─── Section budget ──────────────────────────────────────────
//
// maxChars bounds a section's whole payload, measured as serialized JSON
// (Windows paths double their backslashes there), not only its `text`: a
// compile with 256 warnings used to return a 2.7k text plus 12k of lists.

/** Longest list entry a section returns; the full line is one grep away. */
const SECTION_ITEM_CHARS = 300;
const SECTION_MAX_ITEMS = 50;
/** How many of the newest reloads and refreshes the reload section lists (maxEvents), by default and at most. */
const DEFAULT_RELOAD_EVENTS = 5;
const MAX_RELOAD_EVENTS = SECTION_MAX_ITEMS;
/** The forced first error is never clipped below this (JSON chars): file(line,col) and the code must stay readable. */
const MIN_ERROR_JSON_CHARS = 120;

function jsonSize(value: unknown): number {
	return JSON.stringify(value)?.length ?? 0;
}

function clipItem(text: string, max = SECTION_ITEM_CHARS): string {
	return text.length > max ? `${text.slice(0, max)}…` : text;
}

/** Clipped items, in order, while they fit `budget` JSON chars; the first `atLeast` are kept regardless. */
function fitList(items: string[], budget: number, atLeast = 0): string[] {
	const kept: string[] = [];
	let used = 0;
	for (const item of items.slice(0, SECTION_MAX_ITEMS)) {
		const clipped = clipItem(item);
		const cost = jsonSize(clipped) + 1;
		if (used + cost > budget && kept.length >= atLeast) break;
		kept.push(clipped);
		used += cost;
	}
	return kept;
}

/** The longest prefix of `text` (marked "…" when cut) whose JSON encoding fits `budget` chars. */
function fitJsonText(text: string, budget: number): { text: string; truncated: boolean } {
	if (jsonSize(text) <= budget) return { text, truncated: false };
	let len = Math.min(text.length, Math.max(0, budget - 3));
	let cut = `${text.slice(0, len)}…`;
	while (len > 0 && jsonSize(cut) > budget) {
		len = Math.max(0, len - Math.max(1, jsonSize(cut) - budget));
		cut = `${text.slice(0, len)}…`;
	}
	return { text: len > 0 ? cut : "", truncated: true };
}

/** Adds `text` (and truncated:true when cut) to `result`, spending whatever maxChars it left. */
function withBudgetedText(result: JsonObject, body: { text: string; truncated: boolean }, maxChars: number): JsonObject {
	const room = (extra: JsonObject) => maxChars - jsonSize({ ...result, text: "", ...extra }) + 2;
	if (!body.truncated && jsonSize(body.text) <= room({})) return { ...result, text: body.text };
	const fitted = fitJsonText(body.text, Math.max(2, room({ truncated: true })));
	return { ...result, text: fitted.text, truncated: true };
}

const DIAGNOSTIC_LOCATION_RE = /^(.*\(\d+,\d+\)):\s*(?:error|warning)\s+(CS\d{4})\b/;

/** Compiler diagnostics of one kind, once per location + code: Unity prints each of them more than once. */
function uniqueDiagnostics(lines: string[], kind: "error" | "warning"): string[] {
	const re = kind === "error" ? /\berror CS\d{4}\b/ : /\bwarning CS\d{4}\b/;
	const seen = new Set<string>();
	const out: string[] = [];
	for (const raw of lines) {
		if (!re.test(raw)) continue;
		const line = raw.trim();
		const m = DIAGNOSTIC_LOCATION_RE.exec(line);
		const key = m ? `${m[1]}|${m[2]}` : line;
		if (seen.has(key)) continue;
		seen.add(key);
		out.push(line);
	}
	return out;
}

function countCodes(lines: string[]): Record<string, number> {
	const counts: Record<string, number> = {};
	for (const line of lines) {
		const code = /\b(?:error|warning) (CS\d{4})\b/.exec(line)?.[1] ?? "other";
		counts[code] = (counts[code] ?? 0) + 1;
	}
	return Object.fromEntries(Object.entries(counts).sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0])));
}

export function compileSection(lines: string[], opts: FilterOptions & { maxChars: number }): JsonObject {
	const start = lastIndex(lines, COMPILE_START_RE);
	if (start === -1) return { found: false, note: "No script compilation in the scanned part of the log." };
	let end = -1;
	let outcome: string | null = null;
	let seconds: number | null = null;
	for (let i = start; i < lines.length; i += 1) {
		const m = COMPILE_END_RE.exec(lines[i]);
		if (m) {
			end = i;
			outcome = m[1];
			seconds = m[2] ? Number(m[2]) : null;
			break;
		}
	}
	const block = lines.slice(start, end === -1 ? lines.length : end + 1);
	const errors = uniqueDiagnostics(block, "error");
	const warnings = uniqueDiagnostics(block, "warning");
	// level error/exception drops the warning list like it drops warning lines from the text; the counts stay.
	const listWarnings = !opts.level || opts.level === "warning";
	const head: JsonObject = {
		found: true,
		finished: end !== -1,
		...(outcome && { succeeded: outcome === "success" }),
		...(seconds !== null && { seconds }),
		errorCount: errors.length,
		warningCount: warnings.length,
		...(warnings.length > 0 && { warningCodes: countCodes(warnings) }),
		...(end === -1 && { note: "No end marker yet: the compile is still running, the editor is frozen in it, or the log stops here." }),
	};
	// Errors first (never zero of them when there are any), then warnings, then the log text.
	const shownErrors = fitList(errors, opts.maxChars - jsonSize(head), errors.length > 0 ? 1 : 0);
	const shownWarnings = listWarnings ? fitList(warnings, opts.maxChars - jsonSize({ ...head, errors: shownErrors })) : [];
	let withHint = true;
	const assemble = (): JsonObject => {
		const errorsOmitted = errors.length - shownErrors.length;
		const warningsOmitted = listWarnings ? warnings.length - shownWarnings.length : 0;
		return {
			...head,
			errors: shownErrors,
			...(errorsOmitted > 0 && { errorsOmitted }),
			...(listWarnings && { warnings: shownWarnings }),
			...(warningsOmitted > 0 && { warningsOmitted }),
			...((errorsOmitted > 0 || warningsOmitted > 0) && withHint && {
				hint: "maxChars bounds the whole section; raise it, or grep pattern:\"warning CS0618\" (any code) for the rest.",
			}),
		};
	};
	// The omitted counts and hint cost room too: give back list entries until the frame fits.
	const overBudget = () => jsonSize({ ...assemble(), text: "", truncated: true }) > opts.maxChars;
	while (overBudget() && shownWarnings.length > 0) shownWarnings.pop();
	while (overBudget() && shownErrors.length > 1) shownErrors.pop();
	// Small budgets: the hint goes, then the one error left is clipped to the room that remains
	// (never below a readable floor; only the counts plus that floor can still exceed a tiny maxChars).
	if (overBudget()) withHint = false;
	if (overBudget() && shownErrors.length === 1) {
		const room = opts.maxChars - jsonSize({ ...assemble(), errors: [""], text: "", truncated: true }) + 2;
		shownErrors[0] = fitJsonText(errors[0], Math.max(MIN_ERROR_JSON_CHARS, room)).text;
	}
	const body = blockText(block.filter((l) => !opts.level || lineMeetsLevel(l, opts.level)), opts);
	return withBudgetedText(assemble(), body, opts.maxChars);
}

/**
 * The "Reloading assemblies …" line of the reload that begins at `begin`: the nearest one, at most RELOAD_REASON_WINDOW
 * lines up. Unity's license check ([Licensing::…] lines and their indented details) can sit in between and does not count;
 * other output, indented or not, does. The search never crosses the previous reload's lines or an attempt that never began.
 */
function reloadReason(lines: string[], begin: number): string | undefined {
	let ordinary = 0;
	// Indented lines read since the last unindented one: a license line's details if one heads them, else ordinary output.
	let indented = 0;
	for (let i = begin - 1; i >= Math.max(0, begin - RELOAD_REASON_LOOKBACK); i -= 1) {
		const line = lines[i];
		if (INDENTED_LINE_RE.test(line)) {
			indented += 1;
			continue;
		}
		if (LICENSING_LINE_RE.test(line)) {
			indented = 0;
			continue;
		}
		ordinary += indented;
		indented = 0;
		if (RELOAD_REASON_RE.test(line)) return ordinary < RELOAD_REASON_WINDOW ? clipItem(line.trim()) : undefined;
		if (RELOAD_BEGIN_RE.test(line) || RELOAD_COMPLETED_RE.test(line) || RELOAD_PROFILING_RE.test(line) || RELOAD_REFUSED_RE.test(line)) return undefined;
		ordinary += 1;
		if (ordinary >= RELOAD_REASON_WINDOW) return undefined;
	}
	return undefined;
}

/** The reload that begins at `begin`; its lines run to `end`, the next begin or the end of the scanned log. */
function describeReload(lines: string[], begin: number, end: number): JsonObject {
	let completed: RegExpExecArray | null = null;
	let profiling: RegExpExecArray | null = null;
	// The profiling line is a reload's last line; without one (players, a reload still running) read on to the next begin.
	for (let i = begin + 1; i < end && !profiling; i += 1) {
		completed ??= RELOAD_COMPLETED_RE.exec(lines[i]);
		profiling = RELOAD_PROFILING_RE.exec(lines[i]);
	}
	const reason = reloadReason(lines, begin);
	return {
		...(reason && { reason }),
		...(completed && { completedSeconds: Number(completed[1]) }),
		...(profiling && { profilingMs: Number(profiling[1]) }),
		finished: Boolean(completed || profiling),
	};
}

export function reloadSection(lines: string[], maxEvents = DEFAULT_RELOAD_EVENTS, maxChars?: number): JsonObject {
	const cap = Number.isFinite(maxEvents) ? Math.max(0, Math.floor(maxEvents)) : DEFAULT_RELOAD_EVENTS;
	// One pass over the scan, so the counts cover every reload that began and every refresh, not only the listed ones.
	const begins: number[] = [];
	const refreshAt: number[] = [];
	for (let i = 0; i < lines.length; i += 1) {
		if (RELOAD_BEGIN_RE.test(lines[i])) begins.push(i);
		else if (REFRESH_RE.test(lines[i])) refreshAt.push(i);
	}
	const reloadCount = begins.length;
	const refreshCount = refreshAt.length;
	if (reloadCount === 0 && refreshCount === 0) {
		return { found: false, inProgress: false, note: "No domain reload or asset refresh in the scanned part of the log.", reloadCount, refreshCount };
	}
	// Newest first. A reload's lines run from its begin to the next begin (or the end of the scanned log), however many:
	// Burst and [InitializeOnLoad] output can put hundreds of lines before its end lines.
	const reloads: JsonObject[] = [];
	for (let k = reloadCount - 1; k >= 0 && reloads.length < cap; k -= 1) reloads.push(describeReload(lines, begins[k], begins[k + 1] ?? lines.length));
	const refreshes: JsonObject[] = refreshAt.slice(Math.max(0, refreshCount - cap)).reverse().map((i) => {
		const m = REFRESH_RE.exec(lines[i])!;
		return { totalSeconds: Number(m[1]), ...(m[2] && { initiatedBy: clipItem(m[2].trim()) }) };
	});
	const latest = reloads[0] ?? (reloadCount > 0 ? describeReload(lines, begins[reloadCount - 1], lines.length) : undefined);
	const inProgress = latest?.finished === false;
	let omitted = 0; // events dropped to fit maxChars
	let reloadsCut = 0; // of those, reloads
	let withHint = true;
	const result = (): JsonObject => {
		const reloadsOmitted = reloadCount - reloads.length;
		const refreshesOmitted = refreshCount - refreshes.length;
		return {
			found: true,
			inProgress,
			...(inProgress && { note: "The latest domain reload has no completion line yet: it is still running, or the editor is stuck in it." }),
			reloadCount,
			refreshCount,
			reloads,
			refreshes,
			...(reloadsOmitted > 0 && { reloadsOmitted }),
			...(refreshesOmitted > 0 && { refreshesOmitted }),
			...(omitted > 0 && { eventsOmitted: omitted }),
			// Refreshes run into the thousands in a long session: only left-out reloads earn a hint.
			...(reloadsOmitted > 0 && withHint && {
				hint: reloadsCut > 0 ? "Newest first; maxChars bounds the whole section: raise it to list more."
					: cap < MAX_RELOAD_EVENTS ? `Newest first; maxEvents (up to ${MAX_RELOAD_EVENTS}) lists more.`
					: "Newest first; grep pattern:\"Begin MonoManager ReloadAssembly\" finds older reloads.",
			}),
		};
	};
	// Within maxChars, drop the oldest events first (both lists are newest first); the latest of each stays.
	const overBudget = () => maxChars !== undefined && jsonSize(result()) > maxChars;
	while (overBudget() && (reloads.length > 1 || refreshes.length > 1)) {
		if (reloads.length >= refreshes.length && reloads.length > 1) {
			reloads.pop();
			reloadsCut += 1;
		} else {
			refreshes.pop();
		}
		omitted += 1;
	}
	// Small budgets: the hint goes; the counts stay.
	if (overBudget()) withHint = false;
	return result();
}

/** A crash report spans a few hundred lines (managed stack, module list, native stack) with several markers. */
const CRASH_CLUSTER_LINES = 600;
/** Module-load lines of Unity's crash report ("…dll (0x…), size: …, SymType: …") — noise for a reader. */
const CRASH_MODULE_LINE_RE = /\(result: -?\d+\), SymType: '/;

/** Markers only Unity's crash handler writes (CRASH_RE also has ordinary-log phrases such as "Fatal Error"). */
const CRASH_REPORT_RE = /Crash!!!|Native Crash Reporting|Received signal SIG[A-Z]+|Obtained \d+ stack frames|A crash has been intercepted|Unity Editor has crashed/;

/** Index of the first marker of the crash report that ends at `last` (report markers within CRASH_CLUSTER_LINES of each other). */
function crashClusterStart(lines: string[], last: number): number {
	let start = last;
	for (let i = last - 1; i >= Math.max(0, start - CRASH_CLUSTER_LINES); i -= 1) if (CRASH_REPORT_RE.test(lines[i])) start = i;
	return start;
}

export function crashSection(lines: string[], opts: FilterOptions & { maxChars: number }): JsonObject {
	const last = lastIndex(lines, CRASH_RE);
	if (last === -1) return { found: false };
	const at = crashClusterStart(lines, last);
	const banner = lastIndex(lines, new RegExp(SESSION_BANNER));
	const window = lines.slice(Math.max(0, at - 5), Math.min(lines.length, Math.max(at + 150, last + 20)));
	const block = window.filter((l) => !CRASH_MODULE_LINE_RE.test(l));
	const body = blockText(block, opts);
	const head: JsonObject = {
		found: true,
		marker: lines[at].trim().slice(0, 200),
		currentSession: banner === -1 || at > banner,
	};
	const extra: JsonObject = block.length < window.length ? { omittedModuleLines: window.length - block.length } : {};
	const crash = summarizeCrash(lines);
	// The summary is the distilled answer: it comes before the raw text within maxChars.
	const fitted = crash ? fitCrashSummary(crash, opts.maxChars - jsonSize({ ...head, ...extra, summary: {}, summaryTrimmed: true, text: "" })) : null;
	const result: JsonObject = {
		...head,
		...(fitted && { summary: fitted.summary as unknown as JsonObject }),
		...(fitted?.trimmed && { summaryTrimmed: true }),
		...extra,
	};
	return withBudgetedText(result, body, opts.maxChars);
}

/** Drops the least useful parts of a crash summary (oldest context, outermost frames) until it fits `budget` JSON chars. */
function fitCrashSummary(summary: CrashSummary, budget: number): { summary: CrashSummary; trimmed: boolean } {
	const s: CrashSummary = { ...summary, managedFrames: [...summary.managedFrames], nativeFrames: [...summary.nativeFrames], before: [...summary.before] };
	const over = () => jsonSize(s) > budget;
	const start = jsonSize(s);
	while (over() && s.before.length > 0) s.before.shift();
	while (over() && s.nativeFrames.length > 1) s.nativeFrames.pop();
	while (over() && s.managedFrames.length > 1) s.managedFrames.pop();
	if (over()) s.nativeFrames = [];
	if (over() && s.headline) s.headline = clipItem(s.headline, 120);
	if (over()) s.managedFrames = s.managedFrames.map((f) => clipItem(f, 120));
	return { summary: s, trimmed: jsonSize(s) < start };
}

export interface CrashSummary {
	/** First crash marker line ("Native Crash Reporting", "Crash!!!", "Received signal SIGSEGV", …). */
	marker: string;
	/** What Unity says went wrong ("Got a UNKNOWN while executing native code …"). */
	headline?: string;
	/** Top managed frames ("Managed Stacktrace:"), innermost first. */
	managedFrames: string[];
	/** Top native frames ("OUTPUTTING STACK TRACE"), innermost first, as "(Module) Function". */
	nativeFrames: string[];
	/** The last few ordinary log lines before the crash: what the editor was doing. */
	before: string[];
}

const CRASH_SEPARATOR_RE = /^\s*=+\s*$/;
const MANAGED_FRAME_RE = /^\s*at\s+(.+?)\s*(?:<0x[0-9a-f]+>)?\s*$/i;
const NATIVE_FRAME_RE = /^\s*(?:#\d+\s+)?0x[0-9A-Fa-f]+\s+(?:\((.+?)\)\s+)?(.+?)\s*$/;

/** A bounded summary of the LAST crash in `lines`, or null when there is none. */
export function summarizeCrash(lines: string[], maxFrames = 8): CrashSummary | null {
	const last = lastIndex(lines, CRASH_RE);
	if (last === -1) return null;
	const start = crashClusterStart(lines, last);
	const end = Math.min(lines.length, last + 120);
	const clip = (s: string) => (s.length > 240 ? `${s.slice(0, 240)}…` : s);
	let headline: string | undefined;
	let fallbackHeadline: string | undefined;
	const managedFrames: string[] = [];
	const nativeFrames: string[] = [];
	for (let i = start; i < end; i += 1) {
		const line = lines[i];
		if (headline === undefined && /Native Crash Reporting/.test(line)) {
			const text: string[] = [];
			for (let j = i + 1; j < Math.min(end, i + 12); j += 1) {
				if (CRASH_SEPARATOR_RE.test(lines[j]) || lines[j].trim() === "") { if (text.length > 0) break; continue; }
				text.push(lines[j].trim());
			}
			if (text.length > 0) headline = clip(text.join(" "));
		} else if (fallbackHeadline === undefined && /Received signal SIG[A-Z]+|Unhandled Exception:|\bFatal Error\b|abort\(\) has been called/.test(line)) {
			fallbackHeadline = clip(line.trim());
		} else if (/Managed Stacktrace:/.test(line) && managedFrames.length === 0) {
			for (let j = i + 1; j < end && managedFrames.length < maxFrames; j += 1) {
				if (CRASH_SEPARATOR_RE.test(lines[j])) { if (managedFrames.length > 0 || j > i + 2) break; continue; }
				const m = MANAGED_FRAME_RE.exec(lines[j]);
				if (!m) break;
				if (!/^<unknown>/.test(m[1])) managedFrames.push(clip(m[1]));
			}
		} else if (/OUTPUTTING STACK TRACE|Obtained \d+ stack frames/.test(line) && nativeFrames.length === 0) {
			for (let j = i + 1; j < Math.min(lines.length, i + 400) && nativeFrames.length < maxFrames; j += 1) {
				if (lines[j].trim() === "") { if (nativeFrames.length > 0) break; continue; }
				const m = NATIVE_FRAME_RE.exec(lines[j]);
				if (!m) break;
				nativeFrames.push(clip(m[1] ? `(${m[1]}) ${m[2]}` : m[2]));
			}
		}
	}
	const before: string[] = [];
	for (let i = start - 1; i >= Math.max(0, start - 200) && before.length < 5; i -= 1) {
		const line = lines[i];
		if (line.trim() === "" || isTrailerLine(line) || CRASH_SEPARATOR_RE.test(line)) continue;
		before.unshift(clip(line.trim()));
	}
	headline ??= fallbackHeadline;
	return { marker: clip(lines[start].trim()), ...(headline && { headline }), managedFrames, nativeFrames, before };
}

/**
 * Reads the end of a log file (bounded) and summarizes its last crash.
 * Used for crash recovery context, where the log is usually Editor-prev.log.
 */
export function summarizeCrashInFile(logPath: string, scanBytes = 1024 * 1024): { summary: CrashSummary | null; mtimeMs: number; sizeBytes: number } | null {
	let log: OpenLog | undefined;
	try {
		log = openLog(logPath);
		return { summary: summarizeCrash(readTailText(log, scanBytes).lines), mtimeMs: log.mtimeMs, sizeBytes: log.size };
	} catch {
		return null;
	} finally {
		if (log) fs.closeSync(log.fd);
	}
}

// ─── Tool entry point ────────────────────────────────────────

export interface EditorLogContext {
	/** The editor the bridge is scoped to (project and/or pid from its port file). */
	resolveScope: () => EditorLogScope;
	listProcesses?: () => Promise<EditorProcessInfo[]>;
	defaultLogPath?: string;
	/** Log-file probe used to follow Unity 6.6+ redirect stubs (tests inject one). */
	probe?: (p: string) => LogProbe;
	/** grep's regex time budget (tests shorten it). */
	regexBudget?: RegexBudget;
}

function intArg(args: JsonObject, key: string, fallback: number, min: number, max: number): number {
	const raw = args[key];
	if (raw === undefined || raw === null || raw === "") return fallback;
	const value = typeof raw === "number" ? raw : typeof raw === "string" ? Number(raw) : Number.NaN;
	if (!Number.isFinite(value)) throw new Error(`${key} must be a number`);
	return Math.min(max, Math.max(min, Math.floor(value)));
}

function boolArg(args: JsonObject, key: string): boolean {
	const v = args[key];
	return v === true || (typeof v === "string" && v.toLowerCase() === "true");
}

function enumArg<T extends string>(args: JsonObject, key: string, allowed: readonly T[]): T | undefined {
	const raw = args[key];
	if (raw === undefined || raw === null || raw === "") return undefined;
	const value = String(raw).trim().toLowerCase();
	const found = allowed.find((a) => a === value);
	if (!found) throw new Error(`${key} must be one of: ${allowed.join(", ")}`);
	return found;
}

function describeLog(resolved: ResolvedEditorLog, log: OpenLog | null): JsonObject {
	return {
		path: resolved.path,
		source: resolved.source,
		resolution: resolved.resolution,
		...(resolved.redirectedFrom && { redirectedFrom: resolved.redirectedFrom }),
		...(resolved.pid !== undefined && { pid: resolved.pid }),
		...(resolved.project && { project: resolved.project }),
		...(resolved.previous && { previous: true }),
		...(log && { sizeBytes: log.size, modified: new Date(log.mtimeMs).toISOString() }),
	};
}

/** unity_editor_log: everything happens here, on disk, without the editor. */
export async function runEditorLogTool(args: JsonObject, context: EditorLogContext): Promise<unknown> {
	const action = enumArg(args, "action", EDITOR_LOG_ACTIONS) ?? (args.cursor !== undefined ? "since" : "tail");
	const level = enumArg(args, "level", ["exception", "error", "warning"] as const);
	const stripStackTraces = boolArg(args, "stripStackTraces");
	const maxChars = intArg(args, "maxChars", DEFAULT_MAX_CHARS, MIN_MAX_CHARS, MAX_MAX_CHARS);
	const scanBytes = intArg(args, "scanMB", DEFAULT_SCAN_MB, 1, MAX_SCAN_MB) * 1024 * 1024;
	const explicitPath = typeof args.path === "string" && args.path.trim() !== "" ? args.path.trim() : undefined;
	const projectArg = typeof args.projectPath === "string" && args.projectPath.trim() !== "" ? args.projectPath.trim() : undefined;
	const previous = boolArg(args, "previous");
	const filter: FilterOptions = { level, stripStackTraces };
	const regexBudget = context.regexBudget;

	// Validate action-specific arguments before touching processes or files.
	let regex: RegExp | undefined;
	if (action === "grep") {
		const pattern = typeof args.pattern === "string" ? args.pattern : "";
		if (pattern === "") throw new Error("grep requires pattern (a regular expression, case-insensitive unless caseSensitive:true).");
		try {
			regex = new RegExp(pattern, boolArg(args, "caseSensitive") ? "" : "i");
		} catch (err) {
			throw new Error(`pattern is not a valid regular expression: ${err instanceof Error ? err.message : String(err)}`);
		}
	}
	const section = action === "section" ? enumArg(args, "section", EDITOR_LOG_SECTIONS) : undefined;
	if (action === "section" && !section) throw new Error(`section requires section: ${EDITOR_LOG_SECTIONS.join(" | ")}`);
	const maxEvents = section === "reload" ? intArg(args, "maxEvents", DEFAULT_RELOAD_EVENTS, 1, MAX_RELOAD_EVENTS) : DEFAULT_RELOAD_EVENTS;
	if (action === "since" && (args.cursor === undefined || args.cursor === null || args.cursor === "")) {
		throw new Error("since requires cursor (from any previous unity_editor_log call). Start with action:\"tail\".");
	}

	const scope: EditorLogScope = projectArg ? { projectPath: path.resolve(projectArg) } : context.resolveScope();
	const processes = explicitPath ? [] : (await (context.listProcesses ?? listUnityProcessesCached)()).map(parseEditorProcess);
	const defaultPath = context.defaultLogPath ?? defaultEditorLogPath();
	const probe = context.probe ?? probeLogFile;
	const choose = (wantPrevious: boolean) => chooseEditorLog({
		processes,
		scope,
		defaultPath,
		explicitPath,
		previous: wantPrevious,
		probe,
	});
	const resolved = choose(previous);
	const resolution = { resolvedPath: resolved.path, resolution: resolved.resolution };

	if (action === "paths") {
		const describe = (p: string) => {
			try {
				const st = fs.statSync(p);
				return { path: p, exists: true, sizeBytes: st.size, modified: st.mtime.toISOString() };
			} catch {
				return { path: p, exists: false };
			}
		};
		const current = previous ? choose(false).path : resolved.path;
		const def = probe(defaultPath);
		return {
			action,
			...resolution,
			log: describeLog(resolved, null),
			current: describe(current),
			previous: describe(previousLogPath(current)),
			perUserLog: {
				...describe(defaultPath),
				...(def.redirect && { startupStub: true, redirectsTo: def.redirect.target, ...(def.redirect.project && { redirectProject: def.redirect.project }) }),
			},
			candidates: resolved.candidates,
			...(resolved.notes.length > 0 && { notes: resolved.notes }),
		};
	}

	let log: OpenLog;
	try {
		log = openLog(resolved.path);
	} catch (err) {
		const code = (err as NodeJS.ErrnoException).code ?? "";
		return {
			action,
			exists: false,
			...resolution,
			log: describeLog(resolved, null),
			error: `${code === "ENOENT" ? "No log file at" : `Cannot read (${code || "error"})`} ${resolved.path}.`,
			hint: "Pass path:<log file> for an editor launched with a custom -logFile, previous:true for the session before the last restart, or action:\"paths\" to see the candidates.",
			candidates: resolved.candidates,
			...(resolved.notes.length > 0 && { notes: resolved.notes }),
		};
	}

	try {
		const base = (endOffset: number): JsonObject => ({
			action,
			...resolution,
			log: describeLog(resolved, log),
			cursor: encodeCursor(log.id, log.fd, endOffset),
			offset: endOffset,
			...(resolved.notes.length > 0 && { notes: resolved.notes }),
			...(resolved.candidates.length > 1 && { candidates: resolved.candidates }),
		});

		if (action === "tail") {
			const lines = intArg(args, "lines", DEFAULT_LINES, 1, MAX_LINES);
			const r = tailOpen(log, { ...filter, lines, maxChars, scanBytes });
			return {
				...base(r.endOffset),
				lineCount: r.lineCount,
				...(r.matchedEntries !== undefined && { matchedEntries: r.matchedEntries }),
				scannedBytes: r.scannedBytes,
				...(r.truncated && { truncated: true }),
				...(!r.reachedStart && level && r.matchedEntries! < lines && { note: `Stopped after scanning ${r.scannedBytes} bytes; raise scanMB to look further back.` }),
				text: r.text,
			};
		}

		if (action === "since") {
			const check = checkCursor(args.cursor, log.id, log.fd, log.size);
			const offset = check.ok ? check.offset : 0;
			const r = sinceOpen(log, offset, { ...filter, maxChars });
			return {
				...base(r.endOffset),
				...(!check.ok && {
					reset: true,
					resetReason: check.reason,
					resetDetail: `${check.detail}; reading the current file from its start (use action:"tail" for just the latest lines, previous:true for the old session).`,
				}),
				fromOffset: offset,
				lineCount: r.lineCount,
				more: r.more,
				text: r.text,
				...(r.partialLine !== undefined && { partialLine: r.partialLine }),
			};
		}

		if (action === "grep") {
			const context = intArg(args, "context", 0, 0, MAX_CONTEXT);
			const maxMatches = intArg(args, "maxMatches", DEFAULT_MAX_MATCHES, 1, MAX_MATCHES);
			let from = Math.max(0, log.size - scanBytes);
			let reset: CursorCheck | undefined;
			if (args.cursor !== undefined && args.cursor !== null && args.cursor !== "") {
				reset = checkCursor(args.cursor, log.id, log.fd, log.size);
				from = reset.ok ? reset.offset : from;
			}
			const r = await grepOpen(log, { ...filter, regex: regex!, context, maxMatches, maxChars, from, regexBudget: regexBudget });
			return {
				...base(r.endOffset),
				...(reset && !reset.ok && { reset: true, resetReason: reset.reason, resetDetail: reset.detail }),
				pattern: regex!.source,
				matchCount: r.matches.length,
				scannedBytes: r.scannedBytes,
				...(r.truncated && { truncated: true, note: "maxChars reached; the newest matches are kept." }),
				...(r.matches.length >= maxMatches && { note: `maxMatches (${maxMatches}) reached; the newest matches are kept.` }),
				...(r.timedOut && {
					timedOut: true,
					note: `Stopped: the pattern exceeded its time budget (${regexBudget?.batchMs ?? GREP_BATCH_BUDGET_MS} ms per batch, ${regexBudget?.totalMs ?? GREP_TOTAL_BUDGET_MS} ms total) — it likely backtracks catastrophically (nested quantifiers like (a+)+). Simplify it or lower scanMB. Matches found before the stop are kept.`,
				}),
				...(!r.reachedStart && r.matches.length < maxMatches && from > 0 && reset === undefined && { searchedFromOffset: from }),
				matches: r.matches,
			};
		}

		// section
		const tail = readTailText(log, scanBytes);
		const opts = { ...filter, maxChars };
		let result: JsonObject =
			section === "compile" ? compileSection(tail.lines, opts)
			: section === "reload" ? reloadSection(tail.lines, maxEvents, maxChars)
			: crashSection(tail.lines, opts);
		let fromPrevious = false;
		if (section === "crash" && result.found === false && !resolved.previous) {
			// A crash ends the session; after a restart its trace lives in Editor-prev.log.
			const prevPath = previousLogPath(resolved.path);
			try {
				const prev = openLog(prevPath);
				try {
					const prevResult = crashSection(readTailText(prev, scanBytes).lines, opts);
					if (prevResult.found === true) {
						result = { ...prevResult, currentSession: false, previousLogPath: prevPath };
						fromPrevious = true;
					}
				} finally {
					fs.closeSync(prev.fd);
				}
			} catch {
				// no previous log
			}
			if (!fromPrevious) result = { found: false, note: "No crash/abort marker in the current or previous log." };
		}
		return {
			...base(endOfLastCompleteLine(log)),
			section,
			...(fromPrevious && { fromPreviousLog: true }),
			scannedBytes: log.size - tail.startOffset,
			...result,
		};
	} finally {
		fs.closeSync(log.fd);
	}
}

export const EDITOR_LOG_TOOL: Tool = {
	name: "unity_editor_log",
	description:
		"Read the Unity Editor's log file (Editor.log) straight from disk: answers while the editor is frozen, mid domain reload, in Safe Mode or with the bridge down, because it never talks to Unity. Picks the log of the editor this server is scoped to (resolvedPath + resolution say which file and why; previous:true reads the session before the last restart). " +
		"Actions: tail (last `lines`), since (only what was appended after `cursor`; every call returns one), grep (regex `pattern`), section (compile errors/warnings, reload timings, or the last crash), paths. Filters: level, stripStackTraces; output is capped by maxChars. For console entries of a responsive editor prefer unity_read_console.",
	inputSchema: {
		type: "object",
		properties: {
			action: { type: "string", enum: [...EDITOR_LOG_ACTIONS], description: "tail (default; since when cursor is given) | since | grep | section | paths." },
			lines: { type: "number", description: `tail: how many lines (default ${DEFAULT_LINES}, max ${MAX_LINES}); with level, how many matching entries.` },
			cursor: { type: "string", description: "since/grep: the cursor returned by a previous call (a bare byte offset also works). since returns only newer lines; grep searches only after it." },
			pattern: { type: "string", description: "grep: JavaScript regular expression, case-insensitive unless caseSensitive:true. Matching is time-boxed: a pattern that backtracks catastrophically stops early with timedOut:true." },
			caseSensitive: { type: "boolean", description: "grep: match case (default false)." },
			context: { type: "number", description: `grep: lines of context before and after each match (default 0, max ${MAX_CONTEXT}).` },
			maxMatches: { type: "number", description: `grep: keep at most this many of the newest matches (default ${DEFAULT_MAX_MATCHES}, max ${MAX_MATCHES}).` },
			section: { type: "string", enum: [...EDITOR_LOG_SECTIONS], description: "section: compile | reload | crash." },
			maxEvents: { type: "number", description: `reload section: how many of the newest reloads and refreshes to list (default ${DEFAULT_RELOAD_EVENTS}, max ${MAX_RELOAD_EVENTS}).` },
			level: { type: "string", enum: ["error", "warning", "exception"], description: "Only lines/entries at least this severe (heuristic on the message line): exception = exceptions only, error = errors + exceptions, warning = everything above info." },
			stripStackTraces: { type: "boolean", description: "Drop stack-frame lines, '(Filename: … Line: n)' trailers and blank lines (default false)." },
			maxChars: { type: "number", description: `Output budget in characters (default ${DEFAULT_MAX_CHARS}, ${MIN_MAX_CHARS}–${MAX_MAX_CHARS}). tail keeps the newest lines; since stops early with more:true and a cursor; section lists count too (complete counts stay).` },
			scanMB: { type: "number", description: `How far back a filtered tail, grep or section looks (default ${DEFAULT_SCAN_MB} MB, max ${MAX_SCAN_MB}).` },
			previous: { type: "boolean", description: "Read the -prev sibling of the resolved log (Editor-prev.log, or <project>/Logs/Editor-prev.log on Unity 6.6+): the session before the last editor restart — where a crash trace ends up." },
			projectPath: { type: "string", description: "Pick the editor serving this project when several are running (default: the project this server is scoped to)." },
			path: { type: "string", description: "Read this log file instead (e.g. a batch-mode -logFile, or Logs/AssetImportWorker0.log)." },
		},
	},
	annotations: { readOnlyHint: true },
};

/** unity_editor_log's reference text: how the log is chosen and what each action returns. */
export const EDITOR_LOG_DETAILS =
	"Log choice: path argument > the editor's -logFile > the project-relative <project>/Logs/Editor.log that Unity 6.6+ redirects to (the per-user Editor.log is then only a startup stub) > the per-user default. resolvedPath + resolution say which file and why; previous:true = its Editor-prev.log, the session before the last restart. " +
	`Actions: tail (last \`lines\`; with level, last \`lines\` matching entries), since (only what was appended after \`cursor\`; every call returns a cursor; reset:true when the editor restarted or the log was truncated), grep (regex \`pattern\`, \`context\` lines, newest \`maxMatches\`), section (compile = last script compilation with its CS errors/warnings, once per location + code, warningCodes = count per code, level error drops the warning list; reload = the newest maxEvents (default ${DEFAULT_RELOAD_EVENTS}, max ${MAX_RELOAD_EVENTS}) domain reloads and asset refreshes, newest first, each reload with its "Reloading assemblies …" line (reason) and timings, inProgress (always a boolean) = whether the latest reload is still running, reloadCount/refreshCount = every reload that began (Begin MonoManager ReloadAssembly) and every refresh in the scanned part (scanMB; a reload Unity refused for compile errors never began and is not counted), reloadsOmitted/refreshesOmitted = how many are not listed (eventsOmitted: how many of those maxChars cut); crash = last crash report with a summary (headline, top managed/native frames, what ran before), falling back to Editor-prev.log), paths (which log files are in play, incl. the per-user stub). ` +
	"level: error|warning|exception (heuristic; error includes exceptions)." +
	` maxChars: output budget in characters (default ${DEFAULT_MAX_CHARS}, ${MIN_MAX_CHARS}–${MAX_MAX_CHARS}). tail keeps the newest lines; since stops early and returns more:true with a cursor to continue; section counts its lists and summary too, not only text (compile: errors first, then warnings, then text — at least one error is always kept, clipped to fit; errorCount/warningCount/warningCodes stay complete and errorsOmitted/warningsOmitted say what was left out; reload: the oldest listed reloads and refreshes go first, the newest of each stays).`;
