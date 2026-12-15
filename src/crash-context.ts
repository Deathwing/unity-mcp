// crash-context — what happened to an editor that is gone or not answering:
// the newest Unity crash folder for the project, the log that actually holds
// the crash (with Unity 6.6+ project-relative logs that is
// <project>/Logs/Editor-prev.log once the editor has restarted, while the
// crash folder's own Editor.log is only the startup stub), a bounded crash
// summary, and the Unity Bug Reporter windows Unity opens after a crash.
// Disk and process data only: never talks to the editor, never touches the
// bug reporter.

import * as child_process from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import {
	parseCommandLineArgs,
	parseLogProject,
	parseLogRedirect,
	previousLogPath,
	projectLogPath,
	sameProject,
	summarizeCrashInFile,
	type CrashSummary,
	type ParsedEditorProcess,
} from "./editor-log.js";

/** Crashes older than this are history, not context. */
export const RECENT_CRASH_MS = 6 * 60 * 60 * 1000;
/** A crashed session's log is last written within seconds of the dump; allow for slow dumps and clock skew. */
const CRASH_LOG_MTIME_SLACK_MS = 30 * 60 * 1000;
const CRASH_LOG_SCAN_BYTES = 1024 * 1024;
const LOG_COPY_HEAD_BYTES = 64 * 1024;
const LOG_COPY_TAIL_BYTES = 8 * 1024;

// ─── Crash folders ───────────────────────────────────────────

export interface CrashFolder {
	path: string;
	timeMs: number;
	/** ISO time of the crash (from the folder name, which Unity writes in UTC). */
	time: string;
	dumpPath?: string;
	/** Unity's copy of the session log (named like the log: Editor.log, or the -logFile's name). */
	logCopyPath?: string;
}

/** `Crash_2026-10-08_171328876` → epoch ms (UTC), or null for other names. */
export function parseCrashFolderTime(name: string): number | null {
	const m = /^Crash_(\d{4})-(\d{2})-(\d{2})_(\d{2})(\d{2})(\d{2})(\d{3})$/.exec(name);
	if (!m) return null;
	const n = m.slice(1).map(Number);
	const t = Date.UTC(n[0], n[1] - 1, n[2], n[3], n[4], n[5], n[6]);
	return Number.isFinite(t) ? t : null;
}

/** Where Unity writes crash folders: %TEMP%\Unity\Editor\Crashes on Windows (none elsewhere yet). */
export function crashRoots(platform: NodeJS.Platform = process.platform, env: NodeJS.ProcessEnv = process.env, tmp: string = os.tmpdir()): string[] {
	if (platform !== "win32") return [];
	const roots = [path.join(tmp, "Unity", "Editor", "Crashes")];
	// An MCP host can run with an unusual TEMP; Unity uses the user's own.
	if (env.LOCALAPPDATA) roots.push(path.join(env.LOCALAPPDATA, "Temp", "Unity", "Editor", "Crashes"));
	const unique = new Map<string, string>();
	for (const root of roots) unique.set(path.resolve(root).toLowerCase(), root);
	return [...unique.values()];
}

/** Crash folders at or after `sinceMs`, newest first. An incomplete enumeration supplies no evidence. */
export function listCrashFolders(roots: readonly string[], sinceMs: number, limit = 8, scanBudget = 2048): CrashFolder[] {
	const found: CrashFolder[] = [];
	// Charge opens as well as entries, so many empty directories share the same bound.
	function namesIn(directory: string): string[] | null {
		if (--scanBudget < 0) return null;
		let handle: fs.Dir | undefined;
		const names: string[] = [];
		try {
			handle = fs.opendirSync(directory);
			for (let entry; (entry = handle.readSync()) !== null;) {
				if (--scanBudget < 0) return null;
				names.push(entry.name);
			}
		} catch { return null; }
		finally { handle?.closeSync(); }
		return names;
	}
	for (const root of roots) {
		const names = namesIn(root);
		if (scanBudget < 0) return [];
		if (names === null) continue;
		for (const name of names) {
			const timeMs = parseCrashFolderTime(name);
			if (timeMs === null || timeMs < sinceMs) continue;
			const dir = path.join(root, name);
			const files = namesIn(dir);
			if (scanBudget < 0) return [];
			if (files === null) continue;
			const dump = files.find((f) => f.toLowerCase() === "crash.dmp");
			const logs = files.filter((f) => /\.(log|txt)$/i.test(f));
			const logCopy = logs.find((f) => f.toLowerCase() === "editor.log") ?? logs[0];
			found.push({
				path: dir,
				timeMs,
				time: new Date(timeMs).toISOString(),
				...(dump && { dumpPath: path.join(dir, dump) }),
				...(logCopy && { logCopyPath: path.join(dir, logCopy) }),
			});
		}
	}
	return found.sort((a, b) => b.timeMs - a.timeMs).slice(0, limit);
}

function readHeadTail(file: string, headBytes: number, tailBytes: number): { head: string; tail: string } | null {
	let fd: number | undefined;
	try {
		fd = fs.openSync(file, "r");
		const size = fs.fstatSync(fd).size;
		const read = (start: number, end: number) => {
			const buf = Buffer.alloc(Math.max(0, end - start));
			const n = fs.readSync(fd!, buf, 0, buf.length, start);
			return buf.toString("utf8", 0, n);
		};
		return { head: read(0, Math.min(size, headBytes)), tail: read(Math.max(0, size - tailBytes), size) };
	} catch {
		return null;
	} finally {
		if (fd !== undefined) fs.closeSync(fd);
	}
}

/** MINIDUMP_MISC_INFO identifies the process independently of folder names and project logs. */
function readDumpProcess(file: string): { pid: number; startedAtSeconds?: number } | null {
	let fd: number | undefined;
	try {
		fd = fs.openSync(file, "r");
		const read = (offset: number, length: number) => {
			const bytes = Buffer.alloc(length);
			if (fs.readSync(fd!, bytes, 0, length, offset) !== length) throw new Error("short minidump header");
			return bytes;
		};
		const header = read(0, 32);
		if (header.readUInt32LE(0) !== 0x504d444d) return null;
		const streams = header.readUInt32LE(8);
		if (streams > 128) return null;
		const directory = read(header.readUInt32LE(12), streams * 12);
		for (let i = 0; i < directory.length; i += 12) {
			if (directory.readUInt32LE(i) !== 15) continue;
			const length = directory.readUInt32LE(i + 4);
			if (length < 12) return null;
			const misc = read(directory.readUInt32LE(i + 8), Math.min(16, length));
			const size = misc.readUInt32LE(0), flags = misc.readUInt32LE(4);
			if (size < 12 || !(flags & 1)) return null;
			return { pid: misc.readUInt32LE(8), ...(size >= 16 && misc.length >= 16 && (flags & 2) && { startedAtSeconds: misc.readUInt32LE(12) }) };
		}
	} catch { /* missing/incomplete dump: no attributable evidence */ }
	finally { if (fd !== undefined) fs.closeSync(fd); }
	return null;
}

export function matchedExitCrash(exit: { pid: number; detectedAt: number; disconnectedAt: number | null; process?: { processStartedAt?: string } },
	roots: readonly string[] = crashRoots()): { folder: string; dumpPath: string; time: string; matchedBy: string } | null {
	const started = exit.process?.processStartedAt ? Date.parse(exit.process.processStartedAt) : 0;
	const since = Math.max(started, exit.detectedAt - 120_000, (exit.disconnectedAt ?? exit.detectedAt) - 60_000);
	for (const folder of listCrashFolders(roots, since)) {
		if (!folder.dumpPath || folder.timeMs > exit.detectedAt + 60_000) continue;
		const proc = readDumpProcess(folder.dumpPath);
		if (proc?.pid !== exit.pid || (started && proc.startedAtSeconds !== undefined && Math.floor(started / 1000) !== proc.startedAtSeconds)) continue;
		return { folder: folder.path, dumpPath: folder.dumpPath, time: folder.time, matchedBy: "minidump_pid_and_exit_window" };
	}
	return null;
}

export interface CrashLogCopyInfo {
	project?: string;
	/** Set when the copy is a Unity 6.6+ startup stub (the real log lived in the project). */
	redirectTarget?: string;
}

/** Which project a crash folder's log copy belongs to and whether it is only a startup stub. */
export function readCrashLogCopy(copyPath: string): CrashLogCopyInfo {
	const text = readHeadTail(copyPath, LOG_COPY_HEAD_BYTES, LOG_COPY_TAIL_BYTES);
	if (!text) return {};
	const redirect = parseLogRedirect(text.tail);
	const project = parseLogProject(text.head) ?? redirect?.project;
	return { ...(project && { project }), ...(redirect && { redirectTarget: redirect.target }) };
}

// ─── Which log holds the crash ───────────────────────────────

export interface CrashLog {
	path: string;
	/** Why this is the crashed session's log. */
	why: string;
	modified: string;
	summary: CrashSummary;
}

/**
 * Among `candidates` (path + why), the log whose last crash report was
 * written around `crashTimeMs` (falls back to any candidate with a crash).
 */
export function locateCrashLog(candidates: ReadonlyArray<{ path: string; why: string }>, crashTimeMs: number, summarize = summarizeCrashInFile): CrashLog | null {
	let best: { log: CrashLog; distance: number } | null = null;
	const seen = new Set<string>();
	for (const candidate of candidates) {
		const key = path.resolve(candidate.path).toLowerCase();
		if (seen.has(key)) continue;
		seen.add(key);
		const read = summarize(candidate.path, CRASH_LOG_SCAN_BYTES);
		if (!read?.summary) continue;
		// A rename (Editor.log → Editor-prev.log on restart) keeps the mtime: the crash time.
		const distance = Math.abs(read.mtimeMs - crashTimeMs);
		const log = { path: candidate.path, why: candidate.why, modified: new Date(read.mtimeMs).toISOString(), summary: read.summary };
		if (!best || distance < best.distance) best = { log, distance };
	}
	if (!best) return null;
	return best.distance <= CRASH_LOG_MTIME_SLACK_MS ? best.log : { ...best.log, why: `${best.log.why} (its last write is not close to the crash time — it may be an older crash)` };
}

export interface CrashContext {
	time: string;
	ageMinutes: number;
	folder: string;
	dumpPath?: string;
	project?: string;
	/** Unity's copy of the session log in the crash folder. */
	logCopy?: { path: string; startupStubOnly: boolean };
	/** The log that holds the crash report — read this one. */
	log?: { path: string; why: string; modified: string };
	summary?: CrashSummary;
	note?: string;
}

/** Candidate logs for a crash, most specific first. */
function crashLogCandidates(copy: CrashLogCopyInfo, copyPath: string | undefined, project: string | undefined, defaultLogPath: string): Array<{ path: string; why: string }> {
	const out: Array<{ path: string; why: string }> = [];
	const target = copy.redirectTarget ?? (project ? projectLogPath(project) : undefined);
	if (target) {
		out.push({ path: previousLogPath(target), why: "the crashed session's project-relative log (Unity 6.6+), rotated to Editor-prev.log when the editor restarted" });
		out.push({ path: target, why: "the crashed session's project-relative log (Unity 6.6+); the editor has not restarted since" });
	}
	if (copyPath && !copy.redirectTarget) out.push({ path: copyPath, why: "Unity's copy of the session log in the crash folder" });
	out.push({ path: previousLogPath(defaultLogPath), why: "the per-user Editor-prev.log (the default log rotates on restart)" });
	out.push({ path: defaultLogPath, why: "the per-user Editor.log" });
	return out;
}

/**
 * The newest crash at or after `sinceMs` that belongs to `project` (any
 * project when unscoped), with the log that holds it and a short summary.
 */
export function findRecentCrash(input: {
	project?: string;
	sinceMs: number;
	defaultLogPath: string;
	roots?: readonly string[];
	now?: number;
}): CrashContext | null {
	const now = input.now ?? Date.now();
	for (const folder of listCrashFolders(input.roots ?? crashRoots(), input.sinceMs)) {
		const copy = folder.logCopyPath ? readCrashLogCopy(folder.logCopyPath) : {};
		// Crash folders are shared by every editor; only attribute what names this project.
		if (input.project && (!copy.project || !sameProject(copy.project, input.project))) continue;
		const project = copy.project ?? input.project;
		const log = locateCrashLog(crashLogCandidates(copy, folder.logCopyPath, project, input.defaultLogPath), folder.timeMs);
		return {
			time: folder.time,
			ageMinutes: Math.max(0, Math.round((now - folder.timeMs) / 60_000)),
			folder: folder.path,
			...(folder.dumpPath && { dumpPath: folder.dumpPath }),
			...(project && { project }),
			...(folder.logCopyPath && { logCopy: { path: folder.logCopyPath, startupStubOnly: Boolean(copy.redirectTarget) } }),
			...(log
				? { log: { path: log.path, why: log.why, modified: log.modified }, summary: log.summary }
				: { note: "No log with a crash report was found (the log may have been rotated twice since, or the editor was launched with a custom -logFile)." }),
		};
	}
	return null;
}

// ─── Unity Bug Reporter ──────────────────────────────────────

/** What the Windows host scan reports for one UnityBugReporter.exe process. */
export interface BugReporterProcessInfo {
	processId: number;
	parentProcessId?: number;
	commandLine?: string;
	/** Process start time, ISO (also part of the identity used by dismiss). */
	startTime?: string;
	title?: string;
	windowHandle?: string;
	/** UI Automation read of its window (bounded; absent or partial when unreadable). */
	window?: {
		reportType?: string | null;
		submitEnabled?: boolean | null;
		attachments?: Array<{ path: string; size?: string | null }>;
		details?: string | null;
		timedOut?: boolean;
		error?: string | null;
		elapsedMs?: number;
	} | null;
}

export interface BugReporterArgs {
	origin?: string;
	project?: string;
	editorLogPath?: string;
	editorLogOption?: string;
	attachments: string[];
	crashReportId?: string;
	crashFolder?: string;
	crashTimeMs?: number;
}

/**
 * Path rules for a path another process wrote: a Windows path (drive letter or
 * UNC) is read with path.win32 on every host, so a reporter command line parses
 * the same wherever this runs (CI on Linux included); the rest get the host's.
 */
function pathRules(p: string): typeof path.win32 {
	return process.platform === "win32" || /^(?:[a-zA-Z]:[\\/]|\\\\)/.test(p) ? path.win32 : path.posix;
}

/** Unity launches the reporter with `--origin EditorCrash --unity_project … --attach <file>…`. */
export function parseBugReporterCommandLine(commandLine: string): BugReporterArgs {
	const args = parseCommandLineArgs(commandLine);
	const out: BugReporterArgs = { attachments: [] };
	for (let i = 1; i < args.length; i += 1) {
		const flag = args[i].toLowerCase();
		const value = args[i + 1];
		if (!flag.startsWith("--") || value === undefined || value.startsWith("--")) continue;
		i += 1;
		const clean = value.replace(/\\\\/g, "\\");
		if (flag === "--attach") out.attachments.push(pathRules(clean).normalize(clean));
		else if (flag === "--origin") out.origin = value;
		else if (flag === "--unity_project") out.project = clean;
		else if (flag === "--editor_log_path") out.editorLogPath = pathRules(clean).normalize(clean);
		else if (flag === "--editor_log_option") out.editorLogOption = value;
		else if (flag === "--crash_report_id") out.crashReportId = value;
	}
	for (const file of out.attachments) {
		const rules = pathRules(file);
		const dir = rules.dirname(file);
		const time = parseCrashFolderTime(rules.basename(dir));
		if (time !== null) {
			out.crashFolder = dir;
			out.crashTimeMs = time;
			break;
		}
	}
	return out;
}

export const BUG_REPORTER_ADVICE =
	"Unity Bug Reporter is a separate app (UnityBugReporter.exe) that Unity opened after the editor crashed. It does NOT block the editor or the bridge. " +
	"Submitting it uploads the listed attachments to Unity — possibly including the whole project folder — so an agent must never submit it or fill it in; " +
	"tell the user it is open and leave the decision (review, submit or close) to them. Closing it without sending keeps the crash files on disk.";

export interface BugReporterEntry {
	id: string;
	kind: "bug_reporter";
	answerable: false;
	source: string;
	processId: number;
	startTime?: string;
	title?: string;
	origin?: string;
	project?: string;
	crash?: { folder?: string; time?: string; dumpPath?: string; crashReportId?: string };
	unityVersion?: string;
	reportType?: string;
	submitEnabled?: boolean;
	/** `size` is what the reporter showed when it opened; `changedSinceOpened` marks files rewritten since (e.g. logs rotated by an editor restart). */
	attachments: Array<{ path: string; size?: string; changedSinceOpened?: true }>;
	attachmentsSource: "window" | "command-line";
	includesProjectFolder: boolean;
	windowNote?: string;
	advice: string;
}

function detailField(details: string | null | undefined, label: string): string | undefined {
	if (!details) return undefined;
	const m = new RegExp(`^\\s*${label}:\\s*(.+?)\\s*$`, "mi").exec(details);
	return m ? m[1] : undefined;
}

export type FileStat = { mtimeMs: number; size: number } | null;

function statFile(file: string): FileStat {
	try {
		const st = fs.statSync(file);
		return st.isFile() ? { mtimeMs: st.mtimeMs, size: st.size } : null;
	} catch {
		return null;
	}
}

const SIZE_UNITS: Record<string, number> = { b: 0, bytes: 0, kb: 1, mb: 2, gb: 3, tb: 4 };

/** True when the reporter's size label ("14,7 MB", 1024-based, one decimal) cannot describe `bytes`. */
export function sizeLabelMismatch(label: string, bytes: number): boolean {
	const m = /^(\d+(?:[.,]\d+)?)\s*(B|bytes|KB|MB|GB|TB)$/i.exec(label.trim());
	if (!m) return false;
	const shown = Number(m[1].replace(",", "."));
	const actual = bytes / 1024 ** SIZE_UNITS[m[2].toLowerCase()];
	return Math.abs(actual - shown) > (SIZE_UNITS[m[2].toLowerCase()] === 0 ? 0 : 0.06);
}

/** The non-answerable unity_manage_dialog / unity_get_status entry for a bug reporter process. */
export function describeBugReporter(info: BugReporterProcessInfo, source = "win32-host", stat: (file: string) => FileStat = statFile): BugReporterEntry {
	const parsed = info.commandLine ? parseBugReporterCommandLine(info.commandLine) : { attachments: [] as string[] } as BugReporterArgs;
	const window = info.window ?? undefined;
	const fromWindow = (window?.attachments ?? []).filter((a) => typeof a?.path === "string" && a.path.length > 0);
	const startMs = info.startTime ? Date.parse(info.startTime) : Number.NaN;
	// The reporter lists files when it opens and reads them when it sends; an editor
	// restart in between rotates the logs, so the same path then holds another
	// session. A rename keeps the mtime, hence the size check as well.
	const changed = (p: string, label?: string | null) => {
		if (!Number.isFinite(startMs)) return {};
		const st = stat(p);
		if (!st) return {};
		const rewritten = st.mtimeMs > startMs + 60_000 || (label ? sizeLabelMismatch(label, st.size) : false);
		return rewritten ? { changedSinceOpened: true as const } : {};
	};
	const attachments = fromWindow.length > 0
		? fromWindow.map((a) => ({ path: a.path, ...(a.size && { size: a.size }), ...changed(a.path, a.size) }))
		: parsed.attachments.map((p) => ({ path: p, ...changed(p) }));
	const crashReportId = detailField(window?.details, "Crash report ID") ?? parsed.crashReportId;
	const unityVersion = detailField(window?.details, "Unity version");
	const project = parsed.project;
	const crash = {
		...(parsed.crashFolder && { folder: parsed.crashFolder }),
		...(parsed.crashTimeMs !== undefined && { time: new Date(parsed.crashTimeMs).toISOString() }),
		...(parsed.crashFolder && { dumpPath: pathRules(parsed.crashFolder).join(parsed.crashFolder, "crash.dmp") }),
		...(crashReportId && { crashReportId }),
	};
	const windowNote = !window
		? "Its window was not read (no window handle, or UI Automation unavailable): attachments come from its command line and the window may list more (the project folder, logs)."
		: window.timedOut
			? "Reading its window timed out: attachments come from its command line and the window may list more."
			: window.error
				? `Its window could not be read (${window.error}): attachments come from its command line.`
				: fromWindow.length === 0
					? "Its window listed no attachments (or they could not be read); attachments come from its command line."
					: undefined;
	return {
		id: `bug-reporter:${info.processId}:${Number.isFinite(startMs) ? startMs : 0}`,
		kind: "bug_reporter",
		answerable: false,
		source,
		processId: info.processId,
		...(info.startTime && { startTime: info.startTime }),
		...(info.title && { title: info.title }),
		...(parsed.origin && { origin: parsed.origin }),
		...(project && { project }),
		...(Object.keys(crash).length > 0 && { crash }),
		...(unityVersion && { unityVersion }),
		...(window?.reportType && { reportType: window.reportType }),
		...(typeof window?.submitEnabled === "boolean" && { submitEnabled: window.submitEnabled }),
		attachments,
		attachmentsSource: fromWindow.length > 0 ? "window" : "command-line",
		includesProjectFolder: Boolean(project && attachments.some((a) => sameProject(a.path, project))),
		...(windowNote && { windowNote }),
		advice: BUG_REPORTER_ADVICE,
	};
}

/** Cheap "is any Unity Bug Reporter running" check (no command lines, no window reads). */
export function bugReporterProcessIds(platform: NodeJS.Platform = process.platform): number[] {
	try {
		if (platform === "win32") {
			const out = child_process.execFileSync("tasklist", ["/FI", "IMAGENAME eq UnityBugReporter.exe", "/FO", "CSV", "/NH"], { stdio: ["ignore", "pipe", "ignore"], encoding: "utf8", windowsHide: true, timeout: 5_000 });
			return [...out.matchAll(/^"UnityBugReporter\.exe","(\d+)"/gim)].map((m) => Number(m[1]));
		}
		// macOS "Unity Bug Reporter.app", Linux Editor/BugReporter/…: process name only.
		const out = child_process.execFileSync("ps", ["-axww", "-o", "pid=", "-o", "args="], { stdio: ["ignore", "pipe", "ignore"], encoding: "utf8", timeout: 5_000 });
		return out.split("\n")
			.map((line) => /^\s*(\d+)\s+(.*)$/.exec(line))
			.filter((m): m is RegExpExecArray => m !== null && /[\\/]BugReporter[\\/]|Unity Bug Reporter|unity\.bugreporter/i.test(m[2]))
			.map((m) => Number(m[1]));
	} catch {
		return [];
	}
}

// ─── Disconnected-editor diagnosis (unity_get_status) ────────

export interface HostScanResult {
	dialogs: Array<{ id?: string; kind?: string; processId: number; title: string; message: string; buttons: Array<{ index: number; label: string; isDefault: boolean }>; answerable?: boolean; textComplete?: boolean; advice?: string; projectPath?: string }>;
	bugReporters: BugReporterEntry[];
}

export interface OutageDeps {
	platform: NodeJS.Platform;
	/** Running editors (workers/helpers already filtered or not — filtered here). */
	listEditors: () => Promise<ParsedEditorProcess[]>;
	/** Bounded Windows host scan for native dialogs (+ bug reporters). */
	scanHost: (args: { processId?: number; projectPath?: string; skipDialogs?: boolean; bugReporters: boolean }) => Promise<HostScanResult>;
	bugReporterPids: () => number[];
	findCrash: (project: string | undefined, sinceMs: number) => CrashContext | null;
	now: () => number;
}

export interface OutageReport {
	/** Live editor processes for the project (all editors when unscoped). */
	editorProcesses?: Array<{ pid: number; project: string | null }>;
	/** True when the editor list was read and no editor serves the scoped project. */
	projectEditorMissing?: boolean;
	startupDialogs?: HostScanResult["dialogs"];
	blockedByDialog?: JsonLike;
	bugReporters?: BugReporterEntry[];
	recentCrash?: CrashContext;
	scanError?: string;
	/** A status line that should replace the generic "still loading" text, if any. */
	status?: string;
}

type JsonLike = Record<string, unknown>;

/**
 * Why a scoped editor is not answering, from the host side only: native
 * startup dialogs blocking it (e.g. "Scene Backup Detected" after a crash),
 * a recent crash of its project, and a Unity Bug Reporter left open. Every
 * probe is bounded; failures degrade to "unknown", never to an exception.
 */
export async function diagnoseEditorOutage(
	input: { project?: string; unityRunning: boolean; lastEditorPid?: number | null; lastEditorExited?: boolean; sinceMs?: number },
	deps: OutageDeps,
): Promise<OutageReport> {
	const report: OutageReport = {};
	const project = input.project;
	let editors: ParsedEditorProcess[] = [];
	let nonEditors: ParsedEditorProcess[] = [];
	// The process listing returns [] on failure, so an empty list only means
	// "none" when the cheap Unity.exe check agrees. A listing that has only
	// Hub's helper or import workers did succeed: it means no editor.
	let listed = !input.unityRunning;
	try {
		if (input.unityRunning) {
			const raw = await deps.listEditors();
			editors = raw.filter((p) => !p.isWorker && !p.isHelper);
			nonEditors = raw.filter((p) => p.isWorker || p.isHelper);
			listed = raw.length > 0;
		}
	} catch {
		// unknown — say nothing about absence
	}
	const mine = project ? editors.filter((p) => p.projectPath !== undefined && sameProject(p.projectPath, project)) : editors;
	if (listed) {
		report.editorProcesses = mine.map((p) => ({ pid: p.pid, project: p.projectPath ?? null }));
		if (project && mine.length === 0) report.projectEditorMissing = true;
	}

	const sinceMs = input.sinceMs ?? deps.now() - RECENT_CRASH_MS;
	try {
		const crash = deps.findCrash(project, sinceMs);
		if (crash) report.recentCrash = crash;
	} catch {
		// no crash context
	}

	const reporterPids = deps.bugReporterPids();
	// Unscoped with several editors: their dialogs are not ours to report.
	const scanEditors = deps.platform === "win32" && mine.length > 0 && (project !== undefined || mine.length === 1);
	if (scanEditors || (deps.platform === "win32" && reporterPids.length > 0)) {
		try {
			// One process id narrows the scan; several fall back to the project.
			const target = mine.length === 1 ? { processId: mine[0].pid } : project ? { projectPath: project } : {};
			const scan = await deps.scanHost({ ...(scanEditors ? target : { skipDialogs: true }), bugReporters: reporterPids.length > 0 });
			if (scanEditors && scan.dialogs.length > 0) report.startupDialogs = scan.dialogs;
			const reporters = scan.bugReporters.filter((r) => !project || !r.project || sameProject(r.project, project));
			if (reporters.length > 0) report.bugReporters = reporters;
		} catch (err) {
			report.scanError = err instanceof Error ? err.message.split("\n")[0].slice(0, 300) : String(err);
		}
	} else if (reporterPids.length > 0) {
		report.bugReporters = reporterPids.map((pid) => describeBugReporter({ processId: pid }, "process-list"));
	}

	const dialog = report.startupDialogs?.[0];
	if (dialog) {
		const buttons = dialog.buttons.map((b) => b.label.replace(/&/g, ""));
		// Text read incompletely (a 200 ms WM_GETTEXT timed out) cannot be answered by
		// that id: send the agent to inspect it again instead of advertising it.
		const answerable = dialog.answerable !== false && dialog.textComplete !== false;
		report.blockedByDialog = {
			processId: dialog.processId,
			...(dialog.id && answerable && { dialogId: dialog.id }),
			...(dialog.kind && { kind: dialog.kind }),
			title: dialog.title,
			message: dialog.message.length > 400 ? `${dialog.message.slice(0, 400)}…` : dialog.message,
			buttons,
			answerable,
			...(dialog.textComplete !== undefined && { textComplete: dialog.textComplete }),
			...(dialog.advice && { advice: dialog.advice }),
			...(report.startupDialogs!.length > 1 && { more: report.startupDialogs!.length - 1 }),
			hint: answerable
				? `Answer with unity_manage_dialog {action:"answer", dialogId:"${dialog.id ?? "<from get>"}", button:"<label>"} (the id stays valid while the dialog is unchanged; a moved default button only matters for key:"default"), or inspect first with {action:"get", processId:${dialog.processId}} — or ask the user when the choice is theirs (e.g. which scene backup to keep).`
				: `Its text could not be read completely, so it cannot be answered yet: inspect it again with unity_manage_dialog {action:"get", processId:${dialog.processId}} and answer with the dialogId that returns.`,
		};
		report.status = `Unity (pid ${dialog.processId}) is running but BLOCKED by a native dialog "${dialog.title}" (buttons: ${buttons.join(", ")}) — it is not loading or importing, and the bridge cannot connect until the dialog is answered. See blockedByDialog.`;
	} else if (!project && listed && input.unityRunning && editors.length === 0 && nonEditors.length > 0) {
		const helpers = nonEditors.filter((p) => p.isHelper && !p.isWorker).map((p) => p.pid);
		const workers = nonEditors.filter((p) => p.isWorker).map((p) => p.pid);
		report.editorProcesses = [];
		report.status = `Unity is not running — only ${[helpers.length > 0 ? `Unity Hub's helper (pid ${helpers.join(", ")})` : "", workers.length > 0 ? `import worker(s) (pid ${workers.join(", ")})` : ""].filter(Boolean).join(" and ")}, which ${helpers.length + workers.length === 1 ? "is" : "are"} not an editor. Open the project with unity_open_project.`;
	} else if (report.projectEditorMissing || (!input.unityRunning && (report.recentCrash || input.lastEditorExited))) {
		const others = editors.length;
		const gone = report.recentCrash || input.lastEditorExited;
		report.status = (project ? `No Unity editor is running for ${project}${others > 0 ? ` (${others} editor(s) for other projects are)` : ""}.` : "Unity is not running.") +
			(report.recentCrash ? ` ${project ? "Its editor" : "An editor"} crashed at ${report.recentCrash.time} (${report.recentCrash.ageMinutes} min ago) — see recentCrash for the log that holds it and a summary.` : input.lastEditorExited ? " The editor this server was connected to has exited (crash or quit) — this is not a domain reload." : "") +
			(gone ? " Relaunch with unity_open_project." : ` Open it with unity_open_project${others > 0 ? ", or fix UNITY_PROJECT_PATH if this server should talk to one of the running editors" : ""}.`);
	} else if (input.lastEditorExited && mine.length > 0) {
		report.status = `The editor this server was connected to (pid ${input.lastEditorPid}) exited${report.recentCrash ? ` — it crashed at ${report.recentCrash.time}` : ""}; a new editor (pid ${mine.map((p) => p.pid).join(", ")}) is starting for this project and has not opened its bridge yet.`;
	}
	if (report.bugReporters && report.bugReporters.length > 0 && report.status) {
		report.status += ` A Unity Bug Reporter window is open (pid ${report.bugReporters.map((r) => r.processId).join(", ")}): it does not block anything — never submit it; leave it to the user.`;
	}
	return report;
}
