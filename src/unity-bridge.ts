/**
 * Unity TCP Bridge Client
 *
 * Manages a TCP connection to the Unity Editor bridge.
 * Uses newline-delimited JSON (NDJSON) framing.
 * Includes auto-reconnect with exponential backoff and heartbeat pings. While
 * a call waits (or a sent call waits to be re-sent), a re-advertised port file
 * is dialled at once instead of after the backoff: a domain reload deletes the
 * file and the new domain rewrites it.
 */

import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import { EventEmitter } from "node:events";
import {
	assertOutboundFrame,
	FrameLimitError,
	InboundFrameBuffer,
} from "./ndjson-framing.js";
import { hasActiveInitialImport } from "./editor-import.js";
import { presenceVerdict, type UnityPresence } from "./editor-presence.js";
import type { PortFileSources } from "./source-freshness.js";
import { EditorExitWatches, editorExitEvidence, readEditorSession, type EditorSessionEvidence } from "./editor-exit.js";
import { heldCallJobFields } from "./job-state.js";

const READINESS_DEADLINE_MS = 20_000;
const READINESS_RETRY_HINT = "Retry the readiness probe in 5 seconds, or poll unity_get_status until the scoped editor is ready.";

function isReadinessProbe(tool: unknown, params: unknown): boolean {
	if (!params || typeof params !== "object") return false;
	const args = params as Record<string, unknown>;
	if (isDetachRequest(args)) return false;
	return (tool === "evaluate_expression" && args.expression === "Application.dataPath") ||
		(tool === "manage_editor" && args.action === "get_state");
}

/** Bound OS process discovery (including a slow CIM relist) to the caller's remaining diagnostic budget. */
async function readinessObservation<T>(work: () => Promise<T>, deadline: number, signal?: AbortSignal, transmitted = false): Promise<T | null> {
	const remaining = deadline - Date.now();
	if (signal?.aborted) throw clientCanceledError(transmitted, false);
	if (remaining <= 0) return null;
	let timer: ReturnType<typeof setTimeout> | undefined;
	let onAbort: (() => void) | undefined;
	try {
		return await Promise.race([work(), new Promise<null>((resolve, reject) => {
			timer = setTimeout(() => resolve(null), remaining);
			onAbort = () => reject(clientCanceledError(transmitted, false));
			signal?.addEventListener("abort", onAbort, { once: true });
		})]);
	} finally {
		clearTimeout(timer);
		if (onAbort) signal?.removeEventListener("abort", onAbort);
	}
}

export class ReadinessUnavailableError extends Error {
	readonly hint = READINESS_RETRY_HINT;
	constructor(readonly code: string, message: string, readonly routedTo: RoutedTo, readonly transmitted: boolean) {
		super(message);
		this.name = "ReadinessUnavailableError";
	}
}

export const DEFAULT_MAX_OUTBOUND_FRAME_BYTES = 4 * 1024 * 1024;
export const DEFAULT_MAX_INBOUND_FRAME_BYTES = 64 * 1024 * 1024;
export const DEFAULT_REQUEST_DEADLINE_MS = 10 * 60 * 1000;
/** How long job_status / job_list wait for a reload to finish before the caller gets a host-side answer. */
export const DEFAULT_JOB_RECONNECT_GRACE_MS = 10_000;
/** How long a transmitted tool call waits for the socket to come back after a drop. */
export const DEFAULT_DISCONNECTED_BUDGET_MS = 120_000;
/** While someone waits, a re-advertised port file is dialled at most this often (the backoff can be 30 s). */
const ON_DEMAND_REDIAL_MS = 1_000;
const DEMAND_POLL_MS = 500;
/**
 * Unbound and not held: how often a request or connect attempt looks again for
 * a cwd / workspace-root Unity project (each look walks up to the drive root;
 * a folder on an unreachable share blocks on every stat).
 */
const IMPLICIT_SCOPE_RECHECK_MS = 5_000;
const JOB_LEDGER_MAX = 100;
const JOB_LEDGER_TTL_MS = 60 * 60 * 1000;
/** Read-only frames that are safe to re-send with the same id after a reconnect. */
const RESENDABLE_READ_FRAMES: ReadonlySet<string> = new Set(["job_status", "job_list"]);
/** Cancels of client-canceled calls that wait for the socket to come back (oldest dropped beyond this). */
const DEFERRED_CANCELS_MAX = 50;

/** A timer as a promise that resolves early when `signal` aborts; the caller checks signal.aborted. */
export function abortableDelay(ms: number, signal?: AbortSignal): Promise<void> {
	if (signal?.aborted) return Promise.resolve();
	return new Promise<void>((resolve) => {
		const done = () => {
			clearTimeout(timer);
			signal?.removeEventListener("abort", done);
			resolve();
		};
		const timer = setTimeout(done, ms);
		signal?.addEventListener("abort", done, { once: true });
	});
}

/** The probe for a local editor only makes sense when the bridge dials this machine. */
export function isLoopbackHost(host: string): boolean {
	const h = host.trim().toLowerCase().replace(/^\[|\]$/g, "");
	return h === "localhost" || h === "::1" || /^127\.\d+\.\d+\.\d+$/.test(h);
}

/**
 * Derive the port-file path for a given Unity project directory.
 * Uses the same 8-char MD5 hash of the project path as the C# side.
 * Falls back to the generic "unity-mcp.port" when no project path is known.
 */
export function portFilePath(projectPath?: string): string {
	if (projectPath) {
		const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
		return path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
	}
	return path.join(os.tmpdir(), "unity-mcp.port");
}

export interface ClientCapacity {
	/** Socket count sampled by the Editor at admission or port-file publication. */
	occupied?: number;
	limit: number;
	source: "default" | "project" | "environment" | "argument";
}

function readClientCapacity(value: unknown): ClientCapacity | undefined {
	if (!value || typeof value !== "object" || !("limit" in value) || !("source" in value)) return undefined;
	const { limit, source } = value;
	if (typeof limit !== "number" || !Number.isInteger(limit) || limit < 1 || limit > 64) return undefined;
	if (source !== "default" && source !== "project" && source !== "environment" && source !== "argument") return undefined;
	const occupied = "occupied" in value ? value.occupied : undefined;
	return { limit, source, ...(typeof occupied === "number" && Number.isInteger(occupied) && occupied >= 0 && occupied <= limit && { occupied }) };
}

export interface PortFileInfo {
	clientCapacity?: ClientCapacity;
	port: number;
	/** Session token for the handshake; generated fresh per editor session. */
	token?: string;
	/** The editor process. Discovery only uses files whose pid is alive (LivePortFile); one without a pid is never a candidate. */
	pid?: number;
	project?: string;
	/**
	 * Present when the plugin's watchdog detected a blocked editor main
	 * thread (modal dialog / hang) — human-readable description. Written
	 * from a background timer, so it stays fresh while the editor hangs.
	 */
	blocked?: string;
	/** Kind of the blocking dialog (e.g. "save_changes", "unity-modal"); only while a dialog blocks (absent on older plugins). */
	blockedKind?: string;
	/** Whether unity_manage_dialog can answer the blocking dialog (absent on older plugins). */
	blockedAnswerable?: boolean;
	/** Only the user can clear the blocking dialog (unanswerable, or a security prompt; absent on older plugins). */
	userActionRequired?: boolean;
	/** The blocking dialog is a security decision (Unity's package signature prompt) — never answer it. */
	securityPrompt?: boolean;
	/** Finer naming of a unity-modal window, e.g. "package_trust". */
	blockedCategory?: string;
	/** Why blockedCategory was given: "title" (its own title says so) or "import_in_flight" (inferred: a package import was running). */
	blockedCategoryBasis?: string;
	/** One-word editor state (plugin 0.8+): settling | ready | compiling | reloading | playing | blocked_by_dialog | stalled. */
	state?: string;
	/** Age of the state sample in ms (-1 when never sampled). */
	stateAgeMs?: number;
	/** Editor-reported "scripts still have compile errors" flag. */
	compilationFailed?: boolean;
	/** Whether every script source is in the loaded assemblies (plugin background sweep). */
	sources?: PortFileSources;
	pluginVersion?: string;
	/** Wire features the plugin understands; absent = pre-0.8 plugin. */
	capabilities?: string[];
	/** Corrective guidance from the plugin (e.g. interactive editor may block on a dialog). */
	info?: string;
	/**
	 * Known work holding the editor main thread (an executing MCP call or
	 * detached job, a build, compiling, a play-mode transition): busy, not
	 * stalled. Additive — `state` keeps its usual value.
	 */
	busyWith?: BusyWith;
	/** A play-mode transition in progress (domain reload, scene load, game Awake/Start). */
	transition?: { kind?: string; elapsedMs?: number };
	/** Play mode producing no frames while the editor keeps ticking: Unity paused its player loop (Unity package 1.0.0+). */
	playFrozen?: PlayFrozen;
	/** Epoch ms of this port-file write: the health fields are as fresh as this. */
	writtenAt?: number;
}

/** Play mode the editor keeps ticking through without a new frame, and why when the plugin can tell. */
export interface PlayFrozen {
	frozenMs?: number;
	frame?: number;
	editorActive?: boolean;
	runInBackground?: boolean;
	reason?: string;
}

/** The plugin's description of known work keeping the main thread busy. */
export interface BusyWith {
	evidence?: string;
	escalated?: boolean;
	blockedForMs?: number;
	summary?: string;
	activeWork?: Array<Record<string, unknown>>;
}

/** Editor states the plugin reports (mirrors EditorStates in the C# plugin). */
export const EDITOR_STATES = {
	settling: "settling",
	ready: "ready",
	compiling: "compiling",
	reloading: "reloading",
	playing: "playing",
	blockedByDialog: "blocked_by_dialog",
	stalled: "stalled",
} as const;

/**
 * EDITOR_BUSY busyReason for a call queued behind known work or executing
 * within its explicit budget. The call still runs, so poll
 * unity_job instead of re-sending it.
 */
export const BUSY_REASON_KNOWN_WORK = "busy";

export type PortFileSelection<T extends PortFileInfo = PortFileInfo> =
	| { kind: "none" }
	| { kind: "selected"; candidate: T }
	| { kind: "ambiguous"; candidates: T[]; wantedProject: string };

function normalizeProjectPath(projectPath: string): string {
	return path.resolve(projectPath).replace(/[\\/]+$/, "").toLowerCase();
}

/** Same project folder, ignoring case, separators and a trailing slash. */
export function sameProjectPath(a: string, b: string): boolean {
	return normalizeProjectPath(a) === normalizeProjectPath(b);
}

/** A shared verification caller must identify the same existing directory even on case-sensitive volumes. */
export function sameVerificationProject(a: string, b: string): boolean {
	try { return fs.realpathSync.native(a) === fs.realpathSync.native(b); }
	catch { return false; }
}

/** A folder Unity would open: Assets/ and ProjectSettings/. */
function isUnityProjectDir(dir: string): boolean {
	try {
		return fs.statSync(path.join(dir, "Assets")).isDirectory() && fs.statSync(path.join(dir, "ProjectSettings")).isDirectory();
	} catch {
		return false;
	}
}

/**
 * What a project folder is on this machine. Only "missing" (ENOENT / ENOTDIR)
 * and "not_unity_project" (there, but without Assets/ + ProjectSettings/) say
 * the folder is gone; "unverifiable" is any other stat error (EACCES, EPERM in
 * a sandbox, an unreachable network share's I/O error): nothing is concluded
 * from it. A drive letter that is not mounted (an unplugged or ejected drive,
 * a removed subst) stats as ENOENT on Windows, so it reads as "missing".
 */
export type ProjectFolderState = "unity_project" | "missing" | "not_unity_project" | "unverifiable";

export function projectFolderState(dir: string): ProjectFolderState {
	const kind = (p: string): "dir" | "missing" | "other" | "error" => {
		try {
			return fs.statSync(p).isDirectory() ? "dir" : "other";
		} catch (err) {
			const code = (err as NodeJS.ErrnoException).code;
			return code === "ENOENT" || code === "ENOTDIR" ? "missing" : "error";
		}
	};
	const root = kind(dir);
	if (root === "missing") return "missing";
	if (root === "error") return "unverifiable";
	if (root === "other") return "not_unity_project";
	const assets = kind(path.join(dir, "Assets"));
	const settings = kind(path.join(dir, "ProjectSettings"));
	if (assets === "error" || settings === "error") return "unverifiable";
	return assets === "dir" && settings === "dir" ? "unity_project" : "not_unity_project";
}

/**
 * The directory the MCP host started this server in: UNITY_MCP_LAUNCH_CWD,
 * which bin/launch.cjs sets (it runs the server from its own package folder,
 * where tsx reads its tsconfig), else process.cwd(). Codex starts a server in
 * the chat's project folder and offers no MCP roots, so this is all it says
 * about the workspace. Only src/server.ts calls this, and
 * only with the variable it took from its own environment under the launcher
 * (it removes it, so nothing it starts inherits it, and changes into this folder
 * once tsx has read its tsconfig, so relative paths resolve here); UnityBridge
 * itself and the CLI use process.cwd().
 */
export function hostWorkingDirectory(env: NodeJS.ProcessEnv = process.env, cwd: () => string = () => process.cwd()): string {
	const launched = env.UNITY_MCP_LAUNCH_CWD?.trim();
	if (launched && path.isAbsolute(launched)) {
		try {
			if (fs.statSync(launched).isDirectory()) return launched;
		} catch {
			// gone since launch: the process cwd is all that is left
		}
	}
	return cwd();
}

/** The Unity project (Assets/ + ProjectSettings/) that is `dir` or contains it, or null. */
export function findUnityProjectRoot(dir: string): string | null {
	let current = path.resolve(dir);
	for (;;) {
		if (isUnityProjectDir(current)) return current;
		const parent = path.dirname(current);
		if (parent === current) return null;
		current = parent;
	}
}

/** Why the bridge serves the project it does (unity_get_status projectScope.source). */
export type ProjectScopeSource = "explicit" | "cwd" | "workspace-root" | "first-editor";

/** A released first-editor binding that moved to another project's editor. */
export interface ProjectChange {
	from: string;
	to: string;
	/** ISO time of the adoption. */
	at: string;
	reason: string;
}

/** Advice after a first-editor binding was released: the bridge may move on, so "relaunch it" alone would mislead. */
function releasedBindingHint(project: string): string {
	return "The next editor this server connects to is adopted, even another project's: its first answer then carries projectChanged {from, to}, and unity_get_status shows projectScope. " +
		`To keep working on ${project}, set UNITY_PROJECT_PATH=${project} and restart the server, or relaunch it (unity_open_project) while no other project's editor runs.`;
}

export interface ProjectScope {
	project: string;
	source: ProjectScopeSource;
}

/**
 * Why a binding was dropped: its editor exited (a first-editor binding only),
 * or its folder is gone or no longer a Unity project (any implicit binding).
 */
export type ScopeReleaseReason = "editor_exited" | "project_missing" | "not_unity_project";

/** The last binding this server dropped (unity_get_status scopeReleased). */
export interface ScopeRelease {
	project: string;
	source: Exclude<ProjectScopeSource, "explicit">;
	reason: ScopeReleaseReason;
	/** ISO time. */
	at: string;
	detail: string;
	/** The binding that took its place (the cwd's or the workspace root's Unity project); absent while unbound. */
	replacedBy?: ProjectScope;
}

/**
 * Where a Unity call went (routedTo on every Unity tool answer): the editor's
 * project, port and pid; port and pid are null when no editor was connected.
 * project is null only while the server is bound to no project.
 */
export interface RoutedTo {
	project: string | null;
	port: number | null;
	pid: number | null;
	/** While unbound after a release: the project the binding was dropped from, and why. */
	released?: { project: string; reason: ScopeReleaseReason };
}

/**
 * A Unity tool answer with routedTo added: JSON objects only. Strings, arrays
 * and other non-object answers are returned unchanged. It goes FIRST, ahead of
 * a possibly long `result`, like the truncation report: a
 * reader that only sees the head of the answer still sees where it ran.
 */
export function withRoutedTo<T>(result: T, routedTo: RoutedTo): T {
	if (!result || typeof result !== "object" || Array.isArray(result)) return result;
	// The key is created first; the last assignment keeps its value ours.
	return Object.assign({ routedTo }, result as Record<string, unknown>, { routedTo }) as T;
}

/** Human wording for a scope source, used in messages. */
export function describeScopeSource(source: ProjectScopeSource): string {
	switch (source) {
		case "explicit": return "UNITY_PROJECT_PATH / --project";
		case "cwd": return "the server's working directory is that project";
		case "workspace-root": return "the host's workspace root is that project";
		case "first-editor": return "the first editor this server connected to";
	}
}

/**
 * Separator- and case-insensitive form used for containment checks. Unlike
 * normalizeProjectPath it never calls path.resolve, so a POSIX root and a
 * Windows project path compare the way they were written.
 */
function normalizeForContainment(p: string): string {
	return p.replace(/\\/g, "/").replace(/\/+$/, "").toLowerCase();
}

/**
 * True when `ancestor` is `descendant` or a parent directory of it. Matches on
 * a path-segment boundary only: D:\work\Alpha does not contain D:\work\AlphaBeta.
 */
function isAncestorOrEqualPath(ancestor: string, descendant: string): boolean {
	const a = normalizeForContainment(ancestor);
	const d = normalizeForContainment(descendant);
	if (a.length === 0 || d.length === 0) return false;
	return d === a || d.startsWith(`${a}/`);
}

/**
 * Among several live editors, the one whose project CONTAINS the directory the
 * agent is working in (cwd or an MCP workspace root). Returns the unique
 * deepest match, or undefined when nothing contains the workspace or two
 * candidates tie — a tie means we would be guessing, which the caller
 * reports as ambiguous instead.
 */
function selectByContainment<T extends PortFileInfo>(
	candidates: readonly T[],
	locations: readonly string[],
): T | undefined {
	let best: T | undefined;
	let bestDepth = -1;
	let tied = false;
	for (const candidate of candidates) {
		if (!candidate.project) continue;
		const contains = locations.some((location) => isAncestorOrEqualPath(candidate.project!, location));
		if (!contains) continue;
		const depth = normalizeForContainment(candidate.project).length;
		if (depth > bestDepth) {
			best = candidate;
			bestDepth = depth;
			tied = false;
		} else if (depth === bestDepth) {
			tied = true;
		}
	}
	return tied ? undefined : best;
}

/**
 * Pure candidate selection used after fresh port files have been discovered.
 *
 * Without an explicit project, several live editors are disambiguated by
 * CONTAINMENT: the editor whose project directory is an ancestor of (or
 * equal to) the current directory or one of the host's workspace roots wins —
 * a Unity project nested inside the repo the agent has open is that agent's
 * project. Never guesses: no containing project, or two that tie, is
 * reported as ambiguous so the caller can ask for UNITY_PROJECT_PATH.
 */
export function selectPortFileCandidate<T extends PortFileInfo>(
	candidates: readonly T[],
	projectPath: string | undefined,
	currentDirectory: string,
	workspaceRoots: readonly string[] = [],
): PortFileSelection<T> {
	if (candidates.length === 0) return { kind: "none" };
	// wantedProject is surfaced in user-facing messages, so keep the raw path
	// (path.resolve would mangle POSIX-style paths on Windows).
	const wantedRaw = projectPath ?? currentDirectory;
	// One folder reached through a junction, subst drive or 8.3 name is the same project.
	const isWanted = (project: string) => sameProjectFolder(project, wantedRaw);
	if (candidates.length === 1) {
		const sole = candidates[0];
		// Zero-config single-instance case — but an EXPLICIT project scope must
		// not silently attach to a different project's editor. (Legacy port
		// files without a project field get the benefit of the doubt.)
		if (!projectPath || !sole.project || isWanted(sole.project)) {
			return { kind: "selected", candidate: sole };
		}
		return { kind: "ambiguous", candidates: [sole], wantedProject: wantedRaw };
	}
	const match = candidates.find((candidate) => candidate.project && isWanted(candidate.project));
	if (match) return { kind: "selected", candidate: match };
	if (!projectPath) {
		const contained = selectByContainment(candidates, [currentDirectory, ...workspaceRoots]);
		if (contained) return { kind: "selected", candidate: contained };
	}
	return { kind: "ambiguous", candidates: [...candidates], wantedProject: wantedRaw };
}

/**
 * Converts an MCP root URI (`file:///D:/work/game`, `file:///home/me/game`,
 * `file://server/share/game`) to a native path, or null for non-file URIs.
 * Deliberately platform-independent so a Windows drive URI and a POSIX URI
 * both convert the same way wherever the server runs.
 */
export function rootUriToPath(uri: string): string | null {
	let url: URL;
	try {
		url = new URL(uri);
	} catch {
		return null;
	}
	if (url.protocol !== "file:") return null;
	let pathname: string;
	try {
		pathname = decodeURIComponent(url.pathname);
	} catch {
		return null;
	}
	const host = url.hostname;
	if (host && host !== "localhost") {
		// UNC share: file://server/share/dir → \\server\share\dir
		return `\\\\${host}${pathname.replace(/\//g, "\\")}`;
	}
	// Windows drive: the URL path is "/D:/work/game".
	if (/^\/[a-zA-Z]:(\/|$)/.test(pathname)) {
		const native = pathname.slice(1).replace(/\//g, "\\");
		return native.length === 2 ? `${native}\\` : native;
	}
	return pathname.length > 0 ? pathname : null;
}

/**
 * Parse a single port file's contents. Only the JSON format counts; the bare
 * port number written by Unity packages before 0.3.0 names no pid,
 * so it is not parsed at all (discovery ignores it).
 */
function parsePortFile(raw: string): PortFileInfo | undefined {
	const trimmed = raw.trim();
	if (!trimmed.startsWith("{")) return undefined;
	try {
		const info = JSON.parse(trimmed) as PortFileInfo;
		const n = Number(info.port);
		if (Number.isInteger(n) && n > 0 && n < 65536) {
			if (info.clientCapacity !== undefined) info.clientCapacity = readClientCapacity(info.clientCapacity);
			return { ...info, port: n };
		}
	} catch {
		// malformed JSON — treat as absent
	}
	return undefined;
}

/** True when the pid recorded in a port file still refers to a live process. */
function pidAlive(pid?: number): boolean {
	if (!pid) return false;
	try {
		process.kill(pid, 0);
		return true;
	} catch (err) {
		// ESRCH confirms absence. EPERM and other probe failures cannot prove exit.
		return (err as NodeJS.ErrnoException)?.code !== "ESRCH";
	}
}

/** A port file discovery accepts: it names its editor's pid, which was alive when read. */
export type LivePortFile = PortFileInfo & { pid: number };

/** What reading one port file found. */
type PortFileRead =
	| { kind: "live"; info: LivePortFile }
	/** A port file that names no pid: a pre-5.0.0 plugin or a synthetic (test) editor. Never a candidate. */
	| { kind: "no-pid" }
	/** On macOS and Linux: a port file another account owns. Skipped unread; `uid` is its owner. */
	| { kind: "foreign"; uid: number }
	/** On macOS and Linux: not a regular file (a link, a FIFO …). Skipped unread. */
	| { kind: "not-regular" }
	| { kind: "absent" };

/**
 * On macOS and Linux, a port file that another account owns, or that is not a
 * regular file (a link, a FIFO), is never this user's editor. The package
 * writes its port file with mode 0600, so another account's file cannot be
 * read anyway; it is skipped unread and reported as foreign, and a file
 * someone else planted under a project's name is never adopted. `uid` is this
 * process's uid; without one (Windows) every file counts as this user's.
 */
export function portFileOwnership(stats: { uid: number; isFile(): boolean }, uid: number | undefined): { kind: "own" } | { kind: "foreign"; uid: number } | { kind: "not-regular" } {
	if (uid === undefined) return { kind: "own" };
	if (!stats.isFile()) return { kind: "not-regular" };
	return stats.uid === uid ? { kind: "own" } : { kind: "foreign", uid: stats.uid };
}

/**
 * The text of a port file this user owns. Off Windows the owner is checked with
 * lstat before opening (another account's 0600 file cannot be opened, which is
 * not an access problem), and again with fstat on the descriptor the text is
 * read from: O_NOFOLLOW refuses a link and O_NONBLOCK a FIFO, so a file swapped
 * in after the first check is never read.
 */
function readOwnPortFile(fullPath: string): { text: string } | { kind: "foreign"; uid: number } | { kind: "not-regular" } {
	if (process.platform === "win32") return { text: fs.readFileSync(fullPath, "utf-8") };
	const uid = process.getuid?.();
	const before = portFileOwnership(fs.lstatSync(fullPath), uid);
	if (before.kind !== "own") return before;
	let fd: number;
	try {
		fd = fs.openSync(fullPath, fs.constants.O_RDONLY | fs.constants.O_NOFOLLOW | fs.constants.O_NONBLOCK);
	} catch (err) {
		if ((err as NodeJS.ErrnoException)?.code === "ELOOP") return { kind: "not-regular" };
		throw err;
	}
	try {
		const opened = portFileOwnership(fs.fstatSync(fd), uid);
		if (opened.kind !== "own") return opened;
		return { text: fs.readFileSync(fd, "utf-8") };
	} finally {
		fs.closeSync(fd);
	}
}

/**
 * Read one port file and return it only if it names a live editor process.
 *
 * Every Unity package since 0.3.0 writes its editor's pid, so a file
 * without one is not trusted however new it is: test suites and other
 * synthetic editors write realistic port files, and an unscoped server used to
 * adopt them as a live editor.
 *
 * Staleness matters even for the project-specific file: an editor that exits
 * without cleanup leaves the file behind, and its port is very likely to have
 * been taken over by ANOTHER editor (the plugin falls back to 52719+1, +2 …
 * when its preferred port is busy). Trusting a stale file therefore does not
 * just fail — it sends the dead session's token to a healthy editor, which
 * answers "handshake: token mismatch" and rejects the connection.
 */
function readPortFileEntry(fullPath: string, onAccessError?: (code: string) => void): PortFileRead {
	try {
		const read = readOwnPortFile(fullPath);
		if (!("text" in read)) return read;
		const info = parsePortFile(read.text);
		if (!info) return { kind: "absent" };
		const pid = info.pid;
		if (typeof pid !== "number" || !Number.isSafeInteger(pid) || pid <= 0) return { kind: "no-pid" };
		if (pidAlive(pid)) return { kind: "live", info: { ...info, pid } };
		// The recorded editor is DEAD. Delete the file: leaving it around
		// is worse than useless — its port may be reused by another live
		// editor, and a client trusting this file would then handshake
		// with the wrong token and hang/fail. (Crashed editors never run
		// their cleanup, so the bridge is the only place this can happen.)
		try {
			fs.unlinkSync(fullPath);
			console.error(`[unity-bridge] stale port file for dead pid ${pid} — deleted ${fullPath}`);
		} catch {
			// locked or already gone — just skip it
		}
		return { kind: "absent" };
	} catch (err) {
		const code = (err as NodeJS.ErrnoException)?.code;
		if (code && isAccessDeniedCode(code)) onAccessError?.(code);
		return { kind: "absent" };
	}
}

function readFreshPortFile(fullPath: string): LivePortFile | undefined {
	const read = readPortFileEntry(fullPath);
	return read.kind === "live" ? read.info : undefined;
}

/** Errno codes that mean "the file is there, we are not allowed to see it". */
function isAccessDeniedCode(code: string): boolean {
	return code === "EACCES" || code === "EPERM";
}

/** A port-file scan plus why it may have come back empty. */
export interface PortFileScan {
	candidates: LivePortFile[];
	/**
	 * Set when the temp dir or a port file exists but could not be read
	 * (EACCES/EPERM). That is a different failure from "no editor is up":
	 * typically a sandboxed shell running as another account, or owner-only
	 * ACLs on the temp dir — and no amount of waiting fixes it. The first of
	 * `accessErrors`.
	 */
	accessError?: { path: string; code: string };
	/** Every path that could not be read. On macOS and Linux, other accounts' port files are skipped unread and listed in `foreignOwned` instead. */
	accessErrors?: Array<{ path: string; code: string }>;
	/** On macOS and Linux: port files another account owns, skipped unread, with their owner's uid. */
	foreignOwned?: Array<{ path: string; uid: number }>;
	/** Port files skipped because they name no editor pid (a pre-5.0.0 plugin or a synthetic editor). */
	ignoredWithoutPid?: number;
}

/**
 * Scan %TEMP% for unity-mcp.*.port files, keeping those of live editors, and
 * report whether permissions (rather than absence) hid any of them.
 */
export function scanPortFilesDetailed(): PortFileScan {
	const results: LivePortFile[] = [];
	const accessErrors: Array<{ path: string; code: string }> = [];
	const foreignOwned: Array<{ path: string; uid: number }> = [];
	let ignoredWithoutPid = 0;
	const dir = os.tmpdir();
	try {
		for (const name of fs.readdirSync(dir)) {
			if (!/^unity-mcp(\.[0-9a-f]{8})?\.port$/.test(name)) continue;
			const fullPath = path.join(dir, name);
			const read = readPortFileEntry(fullPath, (code) => {
				accessErrors.push({ path: fullPath, code });
			});
			if (read.kind === "live") results.push(read.info);
			else if (read.kind === "no-pid") ignoredWithoutPid++;
			else if (read.kind === "foreign") foreignOwned.push({ path: fullPath, uid: read.uid });
		}
	} catch (err) {
		// tmpdir unreadable — nothing to scan. Only a permission failure is
		// worth reporting; a missing dir is just "no port files".
		const code = (err as NodeJS.ErrnoException)?.code;
		if (code && isAccessDeniedCode(code)) accessErrors.push({ path: dir, code });
	}
	const accessError = accessErrors[0];
	const unique = new Map<string, LivePortFile>();
	for (const candidate of results) {
		unique.set(`port:${candidate.port}`, candidate);
	}
	return {
		candidates: [...unique.values()],
		...(accessError && { accessError, accessErrors }),
		...(foreignOwned.length > 0 && { foreignOwned }),
		...(ignoredWithoutPid > 0 && { ignoredWithoutPid }),
	};
}

/** The port files of live editors (JSON with a pid whose process is alive). */
export function scanPortFiles(): LivePortFile[] {
	return scanPortFilesDetailed().candidates;
}

/** The live port file the editor of `projectPath` writes (unity-mcp.{hash}.port), if any. */
export function readProjectPortFile(projectPath: string): LivePortFile | undefined {
	return readFreshPortFile(portFilePath(projectPath));
}

/**
 * Read Unity's connection info from the shared temp file: JSON
 * ({port, token, pid, project, …}) whose pid is a live process. Files
 * without a pid (the bare port number of pre-5.0.0 plugins, synthetic
 * editors) are never candidates.
 *
 * Resolution order:
 * 1. The project-specific file (unity-mcp.{hash}.port) when a project path
 *    is known.
 * 2. Otherwise scan all unity-mcp.*.port files: if exactly one
 *    live instance is found, use it (zero-config single-instance case);
 *    with several, prefer the one whose recorded project matches
 *    `projectPath` (or the cwd). This avoids the silent empty-token
 *    handshake rejection that happened when UNITY_PROJECT_PATH was unset.
 *
 * The bridge passes its project affinity as `projectPath` once it has one
 * (UnityBridge.projectScope), so the single-instance rule only applies until
 * something identified the project. `accept` drops candidates the bridge
 * refused recently (a welcome that contradicted the port file).
 */
function readPortFile(
	projectPath?: string,
	workspaceRoots: readonly string[] = [],
	currentDirectory = process.cwd(),
	accept: (candidate: LivePortFile) => boolean = () => true,
): PortFileSelection<LivePortFile> {
	if (projectPath) {
		const direct = readFreshPortFile(portFilePath(projectPath));
		if (direct && accept(direct)) return { kind: "selected", candidate: direct };
	}

	return selectPortFileCandidate(scanPortFiles().filter(accept), projectPath, currentDirectory, workspaceRoots);
}

interface PendingRequest {
	resolve: (value: unknown) => void;
	reject: (reason: Error) => void;
	inactivityTimeout: ReturnType<typeof setTimeout>;
	deadlineTimeout: ReturnType<typeof setTimeout>;
	/** Epoch ms of the absolute deadline: a re-send never goes out past it. */
	deadlineAt: number;
	/** What the deadline timer does: settles the request with RequestDeadlineError. */
	onDeadline: () => void;
	/** Re-arms inactivity only; the absolute deadline is never extended. */
	resetInactivityTimeout: () => void;
	/**
	 * While the socket is down there is nobody to send a heartbeat, so the
	 * inactivity window is replaced by a budget for the reconnect itself.
	 */
	armDisconnectedBudget: () => void;
	/** The serialized request line, kept for re-send after a reconnect. */
	payload: string;
	/** Whether this request may be re-sent after a reconnect (idempotent via Unity's replay cache). */
	resendable: boolean;
	/** Original authenticated route for a one-shot, read-only readiness probe. */
	readinessRoute?: RoutedTo;
	/** Tool name for tool_call requests — lets cancel/list identify targets. */
	tool?: string;
	/** Epoch ms when the request was transmitted. */
	startedAt: number;
	/** elapsedMs from the most recent working heartbeat, if any. */
	lastElapsedMs?: number;
	/** Explicit run_command budget. Never extends the bridge deadline. */
	commandBudgetMs?: number;
	/** Progress payload from the most recent working heartbeat (plugin 0.9+), if any. */
	lastProgress?: WorkingProgress;
	/** Per-call observer for working heartbeats (drives MCP progress notifications). */
	onWorking?: (frame: WorkingFrame) => void;
	/** Unity answered a cancel for it with "canceled": dropped from its queue, so it never runs and is never re-sent. */
	canceledBeforeRun?: boolean;
}

/** Progress attached to a working heartbeat by the plugin (McpProgress). */
export interface WorkingProgress {
	title: string;
	info?: string;
	current?: number;
	total?: number;
	/** 0–1 */
	pct?: number;
	source?: string;
}

export interface WorkingFrame {
	id: string;
	elapsedMs?: number;
	progress?: WorkingProgress;
}

/** A tool call's params ask for detached execution (the plugin reads detach from the frame or the params). */
export function isDetachRequest(params: Record<string, unknown> | undefined): boolean {
	const detach = params?.detach;
	return detach === true || (typeof detach === "string" && detach.toLowerCase() === "true");
}

/** How long callTool keeps retrying while a modal dialog blocks the editor (covers the watchdog's auto-answer). */
export const DEFAULT_DIALOG_RETRY_MS = 10_000;

export interface UnityBridgeOptions {
	host?: string;
	port?: number;
	/**
	 * Absolute path to the Unity project root directory.
	 * When set, the bridge reads from the project-specific port file
	 * (unity-mcp.{hash}.port) so multiple Unity instances can run in parallel.
	 * Defaults to the UNITY_PROJECT_PATH environment variable.
	 */
	projectPath?: string;
	/**
	 * Directory used for implicit scoping (default process.cwd(); server.ts
	 * passes the host's directory the launcher handed over). When it is, or lies
	 * inside, a Unity project, that project is the bridge's scope even without
	 * projectPath.
	 */
	currentDirectory?: string;
	/**
	 * What a project folder is on this machine (default projectFolderState).
	 * Checked for a loopback host only (a remote editor's paths are not this
	 * machine's): an implicit binding whose folder is missing or no Unity
	 * project any more is dropped, and an unscoped server never adopts an
	 * editor whose project is. "unverifiable" (a permission error) changes nothing.
	 */
	projectFolder?: (project: string) => ProjectFolderState;
	/** Request timeout in ms (default: 30s) */
	requestTimeout?: number;
	/** Absolute request deadline in ms, including reconnects (default: 10 minutes). */
	requestDeadline?: number;
	/** Maximum outbound NDJSON frame size in UTF-8 bytes (default: 4 MiB). */
	maxOutboundFrameBytes?: number;
	/** Maximum inbound NDJSON frame size in UTF-8 bytes (default: 64 MiB). */
	maxInboundFrameBytes?: number;
	/** Heartbeat interval in ms (default: 10s) */
	heartbeatInterval?: number;
	/** Max reconnect delay in ms (default: 30s) */
	maxReconnectDelay?: number;
	/**
	 * How long send()/callTool will wait for the bridge to (re)connect before
	 * giving up, in ms (default: 20s). This lets calls transparently survive a
	 * Unity domain reload (the socket drops, Unity recompiles, then reconnects)
	 * instead of failing with "Not connected to Unity".
	 */
	reconnectGrace?: number;
	/** End a one-shot CLI invocation when its first handshake explicitly reports a full Editor. */
	failOnInitialClientLimit?: boolean;
	/** How long job_status / job_list wait for a reconnect (default 10 s, never more than reconnectGrace). */
	jobReconnectGrace?: number;
	/** How long a call already sent waits for the socket to come back after a drop (default 120 s). */
	disconnectedBudget?: number;
	/** Liveness check for the editor's pid (tests inject one; default: signal 0). */
	isProcessAlive?: (pid: number) => boolean;
	/**
	 * Host-side probe for running editors (editor-presence.ts). With it, a call
	 * made while no editor runs fails at once with EDITOR_NOT_RUNNING instead of
	 * waiting out the reconnect grace. Only used for a loopback host; callers
	 * leave it out when UNITY_MCP_PORT points at a specific (maybe remote) editor.
	 */
	editorPresence?: () => Promise<UnityPresence>;
}

/** A detached job this server submitted or saw, with its last known state. */
export interface JobLedgerEntry {
	jobId: string;
	tool: string | null;
	/** Epoch ms when this process first saw the job. */
	submittedAt: number;
	editorPid: number | null;
	/** Project of the editor that holds the job (jobs live in that editor's Temp/UnityMCP). */
	project: string | null;
	lastState: string | null;
	lastProgress?: unknown;
	/** Epoch ms of the last answer about it. */
	lastSeenAt: number;
}

/** What the bridge knows about why it is not connected. */
export interface BridgeOutage {
	connected: boolean;
	/** pid from the port file of the last connection (null: never connected, or a legacy file). */
	editorPid: number | null;
	/** Liveness of editorPid (null when unknown). */
	editorAlive: boolean | null;
	editorExit: EditorExitInfo | null;
	everConnected: boolean;
	/** Time since the last drop, while still down. */
	disconnectedForMs: number | null;
	/**
	 * The latest failed connect attempt, if any since the last connection.
	 * "identity": an editor's welcome named another project than the port file
	 * it was found through (a synthetic editor, or a reused port), so it was not used.
	 * "missing_project": an unscoped server's editor serves a project that is not
	 * a Unity project folder on this machine (deleted, or a synthetic editor's).
	 * "scope_released": the binding's folder is gone and nothing replaced it, so
	 * no editor is dialled until the scope is set again (PROJECT_SCOPE_RELEASED).
	 */
	lastFailure: { kind: "ambiguous" | "capacity" | "handshake" | "identity" | "missing_project" | "scope_released" | "refused" | "no_port_file"; message: string; at: number } | null;
	lastSocketFailure?: SocketFailure;
	lastSocketAttempt?: { port: number; pid: number | null; project: string | null; startedAt: number; helloSentAt: number | null; welcomeAt: number | null };
	retry?: { connecting: boolean; scheduledAt: number | null; pollingPortFile: boolean };
}

interface SocketFailure {
	kind: "capacity" | "handshake" | "refused";
	clientCapacity?: ClientCapacity;
	reservedSlot?: boolean;
	message: string;
	at: number;
	port: number;
	pid: number | null;
	project: string | null;
}

interface ConnectionDiagnostics {
	clientCapacity?: ClientCapacity;
	lastSocketAttempt?: BridgeOutage["lastSocketAttempt"];
	lastSocketFailure?: SocketFailure;
	connectionRetry: NonNullable<BridgeOutage["retry"]>;
}

/** The editor behind the live connection, as unity_get_status reports it (connectedEditor). */
export interface ConnectedEditor {
	/** The project it serves: named by its welcome, else by its port file (null: neither named one). */
	project: string | null;
	port: number;
	/** From the port file it was found through (null when dialled on the configured port without one). */
	pid: number | null;
	pluginVersion: string | null;
	unityVersion: string | null;
	/** Why this server serves that project (projectScope.source; null while no project is known). */
	scopeSource: ProjectScopeSource | null;
	/** "port-file": found through a live editor's port file; "default-port": dialled on the configured port without one. */
	discoveredVia: "port-file" | "default-port";
	/** The welcome named the project itself and it agreed with the port file and the scope (false: only the port file named it, or nothing did). */
	projectConfirmedByWelcome: boolean;
}

/**
 * An editor dropped at its welcome without being used: "identity" when the welcome
 * named another project than its port file, "ambiguous" when another project than the scope,
 * "missing_project" when (unscoped) its project is no Unity project folder on this machine.
 */
export interface RefusedEditor {
	kind: "ambiguous" | "identity" | "missing_project";
	message: string;
	/** Epoch ms. */
	at: number;
	/** The port it answered on (null if the refusal came before one was known). */
	port: number | null;
	/** The pid its port file names (null when it was dialled on the configured port without one). */
	pid: number | null;
}

/** How long an editor whose welcome contradicted its port file is skipped by discovery. */
const REFUSED_EDITOR_MS = 60_000;

/** sameProjectPath, or both name one folder on disk (a junction, subst drive or 8.3 name). */
export function sameProjectFolder(a: string, b: string): boolean {
	if (sameProjectPath(a, b)) return true;
	try {
		return sameProjectPath(fs.realpathSync.native(a), fs.realpathSync.native(b));
	} catch {
		return false;
	}
}

/**
 * An explicit project path as projectScope shows it: absolute (a relative one
 * read against this process's folder, the host's, as routing reads it) and,
 * for a folder here reached through no junction or symlink, spelled as on
 * disk (no 8.3 short name). Through a link it keeps the link's path; one
 * absolute on either platform (a remote editor's) is not re-rooted.
 */
export function resolvedProjectPath(project: string): string {
	const absolute = path.isAbsolute(project) || path.win32.isAbsolute(project) ? project : path.resolve(project);
	try {
		// fs.realpathSync resolves links but keeps short names; the native one expands those too.
		if (sameProjectPath(fs.realpathSync(absolute), absolute)) return fs.realpathSync.native(absolute);
	} catch {
		// No such folder here: as written, made absolute.
	}
	return absolute;
}

/** The editor process behind the last connection is gone: it crashed or quit (not a domain reload). */
export interface EditorExitInfo {
	process?: ReturnType<typeof editorExitEvidence>;
	pid: number;
	project: string | null;
	/** Epoch ms when the bridge noticed (on a failed reconnect). */
	detectedAt: number;
	/** Epoch ms of the disconnect that preceded it. */
	disconnectedAt: number | null;
}

/**
 * Thrown when a call could not be delivered because the bridge was not
 * connected in time, or lost its connection mid-request. Codes:
 * EDITOR_NOT_RUNNING (no editor for the project at all), EDITOR_STARTING (an
 * editor runs but its bridge never came up), RECONNECT_TIMEOUT (the editor
 * this server was connected to is alive: a long reload), EDITOR_EXITED,
 * AMBIGUOUS_EDITOR, NOT_CONNECTED (none of these could be told apart) and
 * CONNECTION_LOST (dropped mid-request: result unknown).
 */
export class BridgeDisconnectedError extends Error {
	readonly connectionDiagnostics?: ConnectionDiagnostics;
	/** Whether the caller can safely retry — true when the request was never transmitted. */
	readonly retriable: boolean;
	/** Stable code, e.g. AMBIGUOUS_EDITOR when several editors are live and none matches. */
	readonly code?: string;
	/** For AMBIGUOUS_EDITOR: the live editors the caller can scope to. */
	readonly candidates?: Array<{ project: string | null; port: number; pid: number | null; state: string | null }>;
	/** Next step when the code's generic advice would mislead (e.g. a first-editor binding that moves on). */
	readonly hint?: string;
	/** For PROJECT_SCOPE_RELEASED: the project whose binding was dropped, and why. */
	readonly released?: { project: string; reason: ScopeReleaseReason };
	/**
	 * Where the failed call had gone, when the binding moved on since (a call
	 * cut off by leaving that editor): its answer's routedTo, not the new scope.
	 */
	readonly routedTo?: RoutedTo;

	constructor(
		message: string,
		retriable: boolean,
		extra?: { code?: string; candidates?: BridgeDisconnectedError["candidates"]; hint?: string; released?: BridgeDisconnectedError["released"]; routedTo?: RoutedTo; connectionDiagnostics?: ConnectionDiagnostics },
	) {
		super(message);
		this.name = "BridgeDisconnectedError";
		this.retriable = retriable;
		if (extra?.code) this.code = extra.code;
		if (extra?.candidates) this.candidates = extra.candidates;
		if (extra?.hint) this.hint = extra.hint;
		if (extra?.released) this.released = extra.released;
		if (extra?.routedTo) this.routedTo = extra.routedTo;
		this.connectionDiagnostics = extra?.connectionDiagnostics;
	}
}

/**
 * A structured error frame from the Unity plugin (0.8+): the human `error`
 * text plus a stable `code`, whether re-sending the same call can succeed,
 * the `busyReason` for EDITOR_BUSY, and any extra data the plugin attached.
 */
export class UnityToolError extends Error {
	readonly code: string;
	readonly retryable: boolean;
	readonly busyReason?: string;
	readonly data: Record<string, unknown>;

	constructor(message: string, code: string, options: { retryable?: boolean; busyReason?: string; data?: Record<string, unknown> } = {}) {
		super(message);
		this.name = "UnityToolError";
		this.code = code;
		this.retryable = options.retryable === true;
		if (options.busyReason) this.busyReason = options.busyReason;
		this.data = options.data ?? {};
	}

	/** Plain-object form for rendering / JSON output. */
	toJSON(): Record<string, unknown> {
		return {
			error: this.message,
			code: this.code,
			retryable: this.retryable,
			...(this.busyReason !== undefined && { busyReason: this.busyReason }),
			...this.data,
		};
	}
}

/**
 * Builds the typed error for an error frame. A frame without a code (old
 * plugins, protocol-level answers) becomes TOOL_ERROR, so every error the
 * caller sees carries a stable code.
 */
export function errorFromFrame(msg: Record<string, unknown>): UnityToolError {
	const text = typeof msg.error === "string" ? msg.error : JSON.stringify(msg.error);
	const { error: _error, code, retryable, busyReason, id: _id, type: _type, ...data } = msg;
	return new UnityToolError(text, typeof code === "string" && code.length > 0 ? code : "TOOL_ERROR", {
		retryable: retryable === true,
		busyReason: typeof busyReason === "string" ? busyReason : undefined,
		data,
	});
}

// Older Editors promote the running command to a job when the main thread
// misses its heartbeat. The socket's working frames still identify this
// request. Keep the Editor warning separate from the job's running state.
function requestFailure(msg: Record<string, unknown>, pending: PendingRequest): UnityToolError {
	const budget = pending.commandBudgetMs;
	const progress = pending.lastElapsedMs;
	if (budget === undefined || progress === undefined || !Number.isSafeInteger(progress) || progress < 0) return errorFromFrame(msg);
	const elapsedMs = Math.max(Date.now() - pending.startedAt, progress);
	if (elapsedMs >= budget ||
		msg.code !== "EDITOR_BUSY" || msg.busyReason !== EDITOR_STATES.stalled || msg.retryable === true ||
		msg.state === EDITOR_STATES.blockedByDialog || msg.blockedKind !== undefined || msg.securityPrompt || msg.userActionRequired ||
		msg.executing !== true || msg.queued !== false || msg.terminal !== false ||
		msg.jobState !== "running" || msg.jobId !== msg.id) return errorFromFrame(msg);
	return errorFromFrame({
		...msg, busyReason: BUSY_REASON_KNOWN_WORK, heartbeatOverdue: true, elapsedMs, timeoutMs: budget,
		error: `run_command is still executing after ${elapsedMs} ms. Wait for job '${msg.jobId}' with unity_job. Do not re-send the command.`,
	});
}

/** How long callTool keeps retrying while the editor reports it is still settling after startup. */
export const DEFAULT_SETTLE_RETRY_MS = 120_000;

/** A terminal framing failure. Requests must not be replayed on a new connection. */
export class BridgeProtocolError extends Error {
	readonly retriable = false;
	readonly code = "PROTOCOL_ERROR";

	/** `transmitted:false` for a request refused before any byte was written (too large). */
	constructor(message: string, readonly transmitted?: boolean) {
		super(message);
		this.name = "BridgeProtocolError";
	}
}

export class RequestDeadlineError extends Error {
	readonly code = "DEADLINE_EXCEEDED";
	readonly retriable = false;

	/** `transmitted:false` when the deadline passed while still waiting to send. */
	constructor(readonly deadlineMs: number, readonly transmitted = true) {
		super(`Request exceeded absolute deadline of ${deadlineMs}ms${transmitted ? " — it was sent, so the result is unknown" : " before it could be sent"}`);
		this.name = "RequestDeadlineError";
	}
}

/**
 * A transport failure around one request that is not a disconnect: Unity went
 * silent (RESULT_UNKNOWN), the request could not be written (SEND_FAILED), or
 * the caller's AbortSignal fired (CANCELED: the MCP client canceled it).
 */
export class BridgeRequestError extends Error {
	readonly retriable: boolean;
	/** Whether the request reached the socket — false means Unity never saw it. */
	readonly transmitted: boolean;

	constructor(readonly code: string, message: string, options: { retriable: boolean; transmitted: boolean }) {
		super(message);
		this.name = "BridgeRequestError";
		this.retriable = options.retriable;
		this.transmitted = options.transmitted;
	}
}

/**
 * CANCELED for a request whose caller's AbortSignal fired (the MCP client sent
 * notifications/cancelled — Esc in Claude Code). `transmitted:false`: it never
 * ran (not sent, or refused by a settling editor before the retry). A
 * transmitted tool call also got unity_cancel's cancel.
 */
export function clientCanceledError(transmitted: boolean, toolCall: boolean): BridgeRequestError {
	return new BridgeRequestError(
		"CANCELED",
		!transmitted
			? "Canceled by the client before Unity accepted the request: it did not run, and nothing of it is pending."
			: toolCall
				? "Canceled by the client while Unity had the call: it was asked to cancel it (a queued call is dropped and never runs; a running one stops at its next cooperative check, otherwise it runs to completion). Check the state before sending it again."
				: "Canceled by the client after the request was sent; it only read state.",
		{ retriable: !transmitted, transmitted },
	);
}

/** True for the error a request settles with when its caller's AbortSignal fired. */
export function isClientCanceled(err: unknown): err is BridgeRequestError {
	return err instanceof BridgeRequestError && err.code === "CANCELED";
}

/** EDITOR_NOT_RUNNING text: says what is missing, that nothing was sent, and the next step. */
export function editorNotRunningMessage(projectPath: string | undefined, others: Array<{ pid: number; project: string | null }>): string {
	const where = projectPath ? ` for ${projectPath}` : "";
	const otherText = others.length > 0
		? ` Running ${others.length === 1 ? "editor serves" : "editors serve"} other projects: ${others.map((e) => `${e.project ?? "unknown project"} (pid ${e.pid})`).join(", ")}` +
			`${projectPath ? "; this server does not use other projects' editors" : ""}.`
		: "";
	const open = projectPath ? `unity_open_project {projectPath:${JSON.stringify(projectPath)}}` : "unity_open_project {projectPath}";
	return `Unity is not running${where} (no editor process, no unity-mcp port file) — this is not a domain reload.${otherText} ` +
		`Nothing was sent. Open it with ${open}; calls work once its bridge is up (if you just launched or restarted the editor, retry in a few seconds).`;
}

export class UnityBridge extends EventEmitter {
	private socket: net.Socket | null = null;
	private readonly reconnectSecret = crypto.randomBytes(32);
	private readonly inbound: InboundFrameBuffer;
	private pendingRequests = new Map<string, PendingRequest>();
	private nextId = 1;
	private reconnectDelay = 1000;
	private retryAt = 0;
	private socketAttempt: BridgeOutage["lastSocketAttempt"];
	private reconnectTimer: ReturnType<typeof setTimeout> | null = null;
	private heartbeatTimer: ReturnType<typeof setInterval> | null = null;
	private connected = false;
	private connecting = false;
	private destroyed = false;
	private terminalError: BridgeProtocolError | BridgeDisconnectedError | null = null;
	private failOnInitialClientLimit: boolean;
	private connectionGeneration = 0;
	private activePort: number | null = null;
	/** Hash of the tool set from the last welcome — lets Unity skip re-sending it. */
	private toolsHash: string | null = null;
	/** Tool metadata delivered eagerly in the welcome handshake. */
	private welcomeTools: unknown = null;
	/** True when the last welcome confirmed our cached tool set is current. */
	private toolsConfirmedCurrent = false;
	/** Unity editor version reported in the last welcome handshake. */
	private reportedUnityVersion: string | null = null;
	/** Project path the editor reported in the last welcome handshake. */
	private reportedProject: string | null = null;
	/** Editor state / plugin metadata from the last welcome (plugin 0.8+). */
	private reportedState: string | null = null;
	private reportedCapabilities: string[] = [];
	private reportedPluginVersion: string | null = null;
	private reportedClientCapacity?: ClientCapacity;
	private reportedInfo: string | null = null;
	private reportedDialog: Record<string, unknown> | null = null;
	/** Guards against a socket that connects but never completes the handshake. */
	private handshakeTimer: ReturnType<typeof setTimeout> | null = null;

	private readonly host: string;
	private readonly port: number;
	private readonly projectPath: string | undefined;
	/**
	 * projectPath as projectScope shows it (resolvedProjectPath; as written for a
	 * remote host). Resolved on first read and cached, not in the constructor:
	 * realpath on a path behind an unreachable share can stall for seconds.
	 */
	private shownProjectPathCache: string | undefined;
	/**
	 * Without an explicit projectPath: the project this process serves (its
	 * cwd's Unity project, else the host's workspace root's, else the first
	 * editor it connected to). It never follows whichever editor is live: a
	 * reload deletes the editor's port file, and another project's editor must
	 * not take its place. The only change is a workspace root replacing a
	 * first-editor guess (setWorkspaceRoots), because the roots arrive after
	 * initialize while the first connect may already have happened.
	 */
	private affinity: { project: string; source: Exclude<ProjectScopeSource, "explicit"> } | null = null;
	/** The one Unity project the host's workspace roots name (null for none or several). */
	private rootsProject: string | null = null;
	/** A binding released while nothing replaced it (its editor exited, its folder is gone), until the next editor is adopted. */
	private releasedBinding: string | null = null;
	/** Why releasedBinding was released, as projectChanged.reason words it once the next editor is adopted. */
	private releasedBindingReason: string | null = null;
	/** The last binding dropped (unity_get_status scopeReleased). */
	private lastScopeReleaseInfo: ScopeRelease | null = null;
	/**
	 * A binding dropped because its folder is gone, with nothing to replace it:
	 * until a cwd / workspace-root project binds again (or the server restarts
	 * with UNITY_PROJECT_PATH), no editor is dialled or adopted and Unity calls
	 * fail unsent with PROJECT_SCOPE_RELEASED — never routed to whichever
	 * other project's editor is live.
	 */
	private scopeHold: ScopeRelease | null = null;
	/**
	 * A cwd binding dropped (its folder gone) and replaced by the workspace
	 * root's project: once that folder is a Unity project again the cwd takes
	 * the binding back, as it would at start (the cwd outranks the roots).
	 */
	private releasedCwdProject: string | null = null;
	/** Epoch ms of the last unbound look for a cwd / workspace-root project (rebindImplicitScope). */
	private lastImplicitScopeCheckAt = 0;
	/** Whether project folders are checked on disk (a loopback host, or a test's projectFolder). */
	private readonly checksProjectFolders: boolean;
	private readonly projectFolder: (project: string) => ProjectFolderState;
	/** The adoption of another project's editor after that release; the next Unity answer carries it (projectChanged). */
	private pendingProjectChange: ProjectChange | null = null;
	private lastProjectChangeInfo: ProjectChange | null = null;
	private readonly currentDirectory: string;
	/** The project the editor behind the current (or last) connection serves, from its welcome or port file. */
	private connectedEditorProject: string | null = null;
	private dialledEditorProject: string | null = null;
	/** Whether the editor being dialled was found through a port file (false: the configured default port). */
	private dialledViaPortFile = false;
	/** The connected editor's welcome named its project (and it agreed with the port file and the scope). */
	private connectedProjectConfirmed = false;
	private connectedViaPortFile = false;
	private connectedUnityVersion: string | null = null;
	/** Editors (port:pid) whose welcome contradicted their port file or the scope, skipped until the epoch ms. */
	private readonly refusedEditors = new Map<string, number>();
	/** The last editor refused at its welcome, until a connection succeeds. */
	private lastRefusal: RefusedEditor | null = null;
	/** MCP workspace roots the host reported; used to scope editor selection by containment. */
	private workspaceRoots: string[] = [];
	private readonly requestTimeout: number;
	private readonly requestDeadline: number;
	private readonly maxOutboundFrameBytes: number;
	private readonly maxInboundFrameBytes: number;
	private readonly heartbeatInterval: number;
	private readonly maxReconnectDelay: number;
	private readonly reconnectGrace: number;
	/** "Waiting for the scoped project's port file" is logged once per wait. */
	private waitingForPortFileLogged = false;
	/** pid from the port file of the editor being dialled / connected (null for legacy files). */
	private dialledEditorPid: number | null = null;
	private dialledEditorToken: string | undefined;

	/** Internal identity for a local verification exchange; never include the secret in diagnostics. */
	verificationSession(role: "connected" | "at-capacity", project: string) {
		if (!isLoopbackHost(this.host) || !this.dialledEditorToken || !this.dialledEditorProject ||
			!sameVerificationProject(project, this.dialledEditorProject)) return;
		const file = readProjectPortFile(this.dialledEditorProject);
		if (!file?.project || !sameVerificationProject(project, file.project) || file.pid !== this.dialledEditorPid ||
			file.token !== this.dialledEditorToken || file.port !== this.socketAttempt?.port ||
			typeof file.writtenAt !== "number" || !Number.isSafeInteger(file.writtenAt) ||
			file.writtenAt > Date.now() || Date.now() - file.writtenAt > 30_000) return;
		if (role === "connected") {
			const editor = this.connectedEditor;
			if (!editor?.projectConfirmedByWelcome || editor.discoveredVia !== "port-file" ||
				editor.pid !== file.pid || !editor.project || !sameVerificationProject(project, editor.project) ||
				this.connectedEditorSession?.pid !== file.pid || !this.connectedEditorSession.startedAtMs) return;
		} else if (this.connected || this.connectedAtMs !== null || !this.projectPath ||
			!sameVerificationProject(project, this.projectPath) || this.outage.lastFailure?.kind !== "capacity") return;
		return { file, token: this.dialledEditorToken, project: file.project };
	}
	private connectedEditorPid: number | null = null;
	private connectedAtMs: number | null = null;
	private disconnectedAtMs: number | null = null;
	private editorExit: EditorExitInfo | null = null;
	private connectedEditorSession: EditorSessionEvidence | null = null;
	private readonly exitWatches = new EditorExitWatches();

	armExitWatch(pid: number, project: string) {
		const active = this.connectedEditor;
		if (!isLoopbackHost(this.host) || !active?.projectConfirmedByWelcome || !active.project ||
			active.discoveredVia !== "port-file" || active.pid !== pid || this.connectedEditorSession?.pid !== pid ||
			!sameProjectFolder(project, active.project) || !this.capabilities.includes("editor_quitting_event")) {
			throw new BridgeRequestError("EDITOR_WATCH_UNAVAILABLE",
				"Arm against the exact PID and project of a connected local Editor with the shutdown-observation package update.",
				{ retriable: false, transmitted: false });
		}
		return this.exitWatches.arm(pid, active.project, this.connectionGeneration);
	}

	waitExitWatch(id: string, waitMs: number, signal?: AbortSignal) {
		return this.exitWatches.wait(id, waitMs, this.isProcessAlive, signal);
	}
	private readonly isProcessAlive: (pid: number) => boolean;
	private readonly jobReconnectGrace: number;
	private readonly disconnectedBudget: number;
	private readonly editorPresence: (() => Promise<UnityPresence>) | undefined;
	/** Callers inside waitForConnection right now; they (and resendable pending calls) make a re-advertised port file worth dialling at once. */
	private connectWaiters = 0;
	private demandTimer: ReturnType<typeof setInterval> | null = null;
	private lastOnDemandDialAt = 0;
	private lastFailure: BridgeOutage["lastFailure"] = null;
	private lastSocketFailure?: SocketFailure;
	private lastConnectFailureLog: { message: string; at: number } | null = null;
	/** The latest presence verdict for this project (editorAbsentError / refineConnectError). */
	private lastPresence: { verdict: "absent" | "present" | "unknown"; at: number } | null = null;
	private readonly jobLedger = new Map<string, JobLedgerEntry>();
	/** Tool calls the client canceled while the socket was down: their cancel goes out on the next welcome. */
	private readonly deferredCancels = new Set<string>();

	constructor(options: UnityBridgeOptions = {}) {
		super();
		this.host = options.host ?? "127.0.0.1";
		this.port = options.port ?? 52719;
		// A blank UNITY_PROJECT_PATH is no scope (resolveOpenProjectPath reads it the
		// same way); kept as "" it would disable the implicit scope below.
		const explicit = (options.projectPath ?? process.env.UNITY_PROJECT_PATH)?.trim();
		this.projectPath = explicit ? explicit : undefined;
		// Never UNITY_MCP_LAUNCH_CWD here: server.ts passes it on explicitly (and only under the
		// launcher), so a process that merely inherited it is not bound to another folder.
		this.currentDirectory = options.currentDirectory ?? process.cwd();
		if (!this.projectPath) {
			const own = findUnityProjectRoot(this.currentDirectory);
			if (own) this.affinity = { project: own, source: "cwd" };
		}
		this.checksProjectFolders = options.projectFolder !== undefined || isLoopbackHost(this.host);
		this.projectFolder = options.projectFolder ?? projectFolderState;
		this.requestTimeout = options.requestTimeout ?? 30_000;
		this.requestDeadline = options.requestDeadline ?? DEFAULT_REQUEST_DEADLINE_MS;
		this.maxOutboundFrameBytes = options.maxOutboundFrameBytes ?? DEFAULT_MAX_OUTBOUND_FRAME_BYTES;
		this.maxInboundFrameBytes = options.maxInboundFrameBytes ?? DEFAULT_MAX_INBOUND_FRAME_BYTES;
		this.heartbeatInterval = options.heartbeatInterval ?? 10_000;
		this.maxReconnectDelay = options.maxReconnectDelay ?? 30_000;
		this.failOnInitialClientLimit = options.failOnInitialClientLimit ?? false;
		this.reconnectGrace = options.reconnectGrace ?? 20_000;
		this.jobReconnectGrace = Math.min(options.jobReconnectGrace ?? DEFAULT_JOB_RECONNECT_GRACE_MS, this.reconnectGrace);
		this.disconnectedBudget = options.disconnectedBudget ?? DEFAULT_DISCONNECTED_BUDGET_MS;
		this.isProcessAlive = options.isProcessAlive ?? pidAlive;
		this.editorPresence = options.editorPresence && isLoopbackHost(this.host) ? options.editorPresence : undefined;
		this.inbound = new InboundFrameBuffer(this.maxInboundFrameBytes);
	}

	get isConnected(): boolean {
		return this.connected;
	}

	/** pid of the editor behind the current (or last) connection, when its port file named one. */
	get editorProcessId(): number | null {
		return this.connectedEditorPid;
	}

	/** Changes whenever the underlying Editor connection is replaced or closed. */
	get editorConnectionGeneration(): number {
		return this.connectionGeneration;
	}

	/** Epoch ms of the last successful handshake / the last disconnect (null if none yet). */
	get lastConnectedAt(): number | null {
		return this.connectedAtMs;
	}

	get lastDisconnectedAt(): number | null {
		return this.disconnectedAtMs;
	}

	/**
	 * Set once a failed reconnect finds the last editor's process gone: it
	 * crashed or was closed. Cleared by the next successful connection. A
	 * domain reload keeps the process alive, so it never sets this.
	 */
	get lastEditorExit(): EditorExitInfo | null {
		return this.editorExit && { ...this.editorExit, process: editorExitEvidence(this.connectedEditorSession, this.editorExit.project) };
	}

	/** Why the bridge is down, for answers that must not pretend to know more (unity_job while reloading). */
	get outage(): BridgeOutage {
		const pid = this.connectedEditorPid;
		let alive: boolean | null = null;
		if (pid !== null) {
			try {
				alive = this.isProcessAlive(pid);
			} catch {
				alive = null;
			}
		}
		return {
			connected: this.connected,
			editorPid: pid,
			editorAlive: alive,
			editorExit: this.editorExit,
			everConnected: this.connectedAtMs !== null,
			disconnectedForMs: !this.connected && this.disconnectedAtMs !== null ? Date.now() - this.disconnectedAtMs : null,
			lastFailure: this.lastSocketFailure && this.lastFailure === this.lastSocketFailure
				? this.currentSocketFailure(this.selectEditor()) : this.lastFailure,
			...(this.lastSocketFailure && { lastSocketFailure: this.lastSocketFailure }),
			...(this.socketAttempt && { lastSocketAttempt: { ...this.socketAttempt } }),
			retry: this.retryState,
		};
	}

	/** The last known state of a detached job this process submitted or polled (null when unseen or older than an hour). */
	knownJob(jobId: string): JobLedgerEntry | null {
		this.pruneJobLedger();
		return this.jobLedger.get(jobId) ?? null;
	}

	/** Every job in the ledger, newest first. Per process: a fresh CLI process starts empty. */
	knownJobs(): JobLedgerEntry[] {
		this.pruneJobLedger();
		return [...this.jobLedger.values()].sort((a, b) => b.submittedAt - a.submittedAt);
	}

	private pruneJobLedger(now = Date.now()): void {
		for (const [id, entry] of this.jobLedger) {
			if (now - entry.lastSeenAt > JOB_LEDGER_TTL_MS) this.jobLedger.delete(id);
		}
		while (this.jobLedger.size > JOB_LEDGER_MAX) {
			const oldest = [...this.jobLedger.values()].sort((a, b) => a.lastSeenAt - b.lastSeenAt)[0];
			this.jobLedger.delete(oldest.jobId);
		}
	}

	/** Records any job descriptions in a detach ack, job_status answer or job_list answer. */
	private noteJobs(result: unknown, tool?: string): void {
		const rows = result && typeof result === "object" && Array.isArray((result as { jobs?: unknown }).jobs)
			? (result as { jobs: unknown[] }).jobs
			: [result];
		const now = Date.now();
		for (const row of rows) {
			if (!row || typeof row !== "object") continue;
			const r = row as Record<string, unknown>;
			if (typeof r.jobId !== "string" || r.jobId.length === 0) continue;
			const previous = this.jobLedger.get(r.jobId);
			this.jobLedger.set(r.jobId, {
				jobId: r.jobId,
				tool: typeof r.tool === "string" ? r.tool : tool ?? previous?.tool ?? null,
				submittedAt: previous?.submittedAt ?? now,
				editorPid: this.connectedEditorPid ?? previous?.editorPid ?? null,
				project: this.connectedEditorProject ?? previous?.project ?? this.scopeProject ?? null,
				lastState: typeof r.state === "string" ? r.state : previous?.lastState ?? null,
				...(r.progress !== undefined ? { lastProgress: r.progress } : previous?.lastProgress !== undefined ? { lastProgress: previous.lastProgress } : {}),
				lastSeenAt: now,
			});
		}
		this.pruneJobLedger(now);
	}

	/**
	 * Records a call Unity still holds as a job (an EDITOR_BUSY with a jobId,
	 * run_command's TIMEOUT with continuationJobId), from a thrown error's data
	 * or a returned result. A later wait then knows the job's editor project
	 * and pid, as for a detached submission.
	 */
	private noteHeldJob(data: unknown, tool: string): void {
		if (!data || typeof data !== "object" || Array.isArray(data)) return;
		const held = heldCallJobFields(data as Record<string, unknown>);
		if (held) this.noteJobs({ jobId: held.next.jobId, state: held.jobState }, tool);
	}

	/** The port the bridge is currently connected to, or null if not connected. */
	get connectedPort(): number | null {
		return this.activePort;
	}

	/** The EXPLICIT project scope (UNITY_PROJECT_PATH / --project), or undefined if not set. */
	get unityProjectPath(): string | undefined {
		return this.projectPath;
	}

	/**
	 * The project this bridge serves and why: the explicit scope, else the
	 * affinity (cwd / workspace-root Unity project, or the first editor it
	 * connected to). Null only while unscoped and nothing identified a project.
	 * Every (re)connect stays on this project. An explicit one is named as the
	 * folder it resolves to ("../proj" or an 8.3 name: the absolute long path).
	 */
	get projectScope(): ProjectScope | null {
		if (this.projectPath) {
			this.shownProjectPathCache ??= this.checksProjectFolders ? resolvedProjectPath(this.projectPath) : this.projectPath;
			return { project: this.shownProjectPathCache, source: "explicit" };
		}
		return this.affinity ? { ...this.affinity } : null;
	}

	/** projectScope's path, or undefined. */
	get scopeProject(): string | undefined {
		return this.projectPath ?? this.affinity?.project;
	}

	/** Project of the editor behind the current (or last) connection, or null. */
	get editorProject(): string | null {
		return this.connectedEditorProject;
	}

	/** The last editor refused at its welcome (since the last successful connection), or null. */
	get refusedEditor(): RefusedEditor | null {
		return this.lastRefusal ? { ...this.lastRefusal } : null;
	}

	/** The editor behind the live connection and how it was confirmed, or null while not connected. */
	get connectedEditor(): ConnectedEditor | null {
		if (!this.connected || this.activePort === null) return null;
		return {
			project: this.connectedEditorProject,
			port: this.activePort,
			pid: this.connectedEditorPid,
			pluginVersion: this.reportedPluginVersion,
			unityVersion: this.connectedUnityVersion,
			scopeSource: this.projectScope?.source ?? null,
			discoveredVia: this.connectedViaPortFile ? "port-file" : "default-port",
			projectConfirmedByWelcome: this.connectedProjectConfirmed,
		};
	}

	/** The last time a released first-editor binding moved to another project's editor (null if never). */
	get lastProjectChange(): ProjectChange | null {
		return this.lastProjectChangeInfo ? { ...this.lastProjectChangeInfo } : null;
	}

	/** The last binding this server dropped and why (null if none). */
	get scopeRelease(): ScopeRelease | null {
		return this.lastScopeReleaseInfo ? { ...this.lastScopeReleaseInfo } : null;
	}

	/**
	 * Where a Unity call goes right now: the connected editor, else the bound
	 * project with port and pid null. A call's answer is read before any other
	 * socket event, so taken when the answer arrives this is the editor that gave it.
	 */
	get routedTo(): RoutedTo {
		if (this.connected && this.activePort !== null) {
			return { project: this.connectedEditorProject ?? this.scopeProject ?? null, port: this.activePort, pid: this.connectedEditorPid };
		}
		const scope = this.scopeProject;
		const release = this.lastScopeReleaseInfo;
		return {
			project: scope ?? null,
			port: null,
			pid: null,
			...(!scope && release && !release.replacedBy && { released: { project: release.project, reason: release.reason } }),
		};
	}

	/**
	 * routedTo for a failed call: where it had gone when the binding moved on
	 * under it (the error carries that), else routedTo now.
	 */
	routedToOf(error: unknown): RoutedTo {
		return (error instanceof BridgeDisconnectedError || error instanceof ReadinessUnavailableError) && error.routedTo ? { ...error.routedTo } : this.routedTo;
	}

	/**
	 * Whether the bound project's folder is a Unity project on this machine:
	 * null when unbound, not checkable (a remote editor) or unverifiable (a
	 * permission error). An explicit scope is never dropped for it
	 * (unity_get_status reports it); an implicit one is (checkBoundProject).
	 */
	get boundProjectOnDisk(): boolean | null {
		const scope = this.scopeProject;
		if (!scope || !this.checksProjectFolders) return null;
		const state = this.projectFolder(scope);
		return state === "unverifiable" ? null : state === "unity_project";
	}

	/**
	 * The bound project's folder could not be checked (a stat error other than
	 * "not found": EACCES / EPERM in a sandbox, an I/O error). The binding is
	 * kept; unity_get_status says so. Null when bound to a checkable folder or unbound.
	 */
	get boundProjectUnverifiable(): string | null {
		const scope = this.scopeProject;
		if (!scope || !this.checksProjectFolders || this.projectFolder(scope) !== "unverifiable") return null;
		return scope;
	}

	/**
	 * While unbound after a binding's folder vanished (PROJECT_SCOPE_RELEASED):
	 * the release that holds Unity calls back. Null otherwise.
	 */
	get scopeReleasedHold(): ScopeRelease | null {
		return this.scopeHold && !this.scopeProject ? { ...this.scopeHold } : null;
	}

	/**
	 * An implicit binding (cwd, workspace root, first editor)
	 * whose folder is gone (deleted, moved: ENOENT / ENOTDIR) or no longer a
	 * Unity project is dropped, so no call is routed to it. A folder that only
	 * cannot be checked (EACCES, EPERM, I/O errors) keeps its binding. Its
	 * editor, if one is still connected, is left (calls in flight there fail as
	 * CONNECTION_LOST, result unknown). The cwd's or the workspace root's Unity
	 * project takes its place when there is one; else the server holds: no
	 * editor is dialled or adopted, and Unity calls fail unsent with
	 * PROJECT_SCOPE_RELEASED, until a cwd or workspace-root project binds again
	 * (checked here on every call while held: a cwd or root folder that comes
	 * back binds again; a first-editor project coming back does not, nothing
	 * names it) or the server restarts with UNITY_PROJECT_PATH. A cwd binding
	 * the workspace root replaced returns once its folder is back. Either way
	 * it is reported: projectChanged on the next answer, scopeReleased in
	 * unity_get_status, routedTo.released while unbound. An explicit scope is
	 * never dropped. Runs before every request (not the heartbeat's pings) and
	 * connect attempt (a few stat calls; unbound and not held, the cwd / root
	 * walk at most every IMPLICIT_SCOPE_RECHECK_MS); returns the release when
	 * one happened now.
	 */
	checkBoundProject(): ScopeRelease | null {
		if (this.projectPath || !this.checksProjectFolders) return null;
		const bound = this.affinity;
		if (!bound) {
			// Unbound: a cwd or workspace-root project that is (again) a Unity project
			// binds before any first-editor adoption, and ends a hold. Not held, nothing
			// was released: the walks up to the drive root are rate limited (a project
			// created since is picked up a few seconds later).
			const now = Date.now();
			if (this.scopeHold || now - this.lastImplicitScopeCheckAt >= IMPLICIT_SCOPE_RECHECK_MS) {
				this.lastImplicitScopeCheckAt = now;
				this.rebindImplicitScope();
			}
			return null;
		}
		const state = this.projectFolder(bound.project);
		if (state === "unity_project" || state === "unverifiable") {
			this.reclaimCwdBinding();
			return null;
		}
		const reason: ScopeReleaseReason = state === "missing" ? "project_missing" : "not_unity_project";
		const detail = state === "missing"
			? `${bound.project} no longer exists`
			: `${bound.project} is no longer a Unity project (no Assets/ + ProjectSettings/)`;
		this.affinity = null;
		// A root inside the gone project no longer names it.
		this.rootsProject = this.unityProjectOfRoots();
		const replacement = this.implicitScope();
		const release: ScopeRelease = {
			project: bound.project,
			source: bound.source,
			reason,
			at: new Date().toISOString(),
			detail: `${detail}, so this server's binding to it (${describeScopeSource(bound.source)}) was dropped; no call is routed there.`,
			...(replacement && { replacedBy: { ...replacement } }),
		};
		this.lastScopeReleaseInfo = release;
		this.leaveEditorOf(bound.project, `its project folder is gone (${detail})`);
		const why = `The project this server was bound to (${describeScopeSource(bound.source)}): ${detail}, so the binding was dropped.`;
		this.releasedCwdProject = bound.source === "cwd" && replacement?.source === "workspace-root" ? bound.project : null;
		if (replacement) {
			this.affinity = replacement;
			this.recordProjectChange(bound.project, replacement.project, `${why} Calls now go to ${replacement.project} (${describeScopeSource(replacement.source)}).`);
			this.log(`Released the binding to ${bound.project}: ${detail}. Bound to ${replacement.project} (${describeScopeSource(replacement.source)}) instead.`);
		} else {
			// Never "the next editor that connects": that could be any other project's,
			// and the call that noticed the release would already run there.
			this.releasedBinding = null;
			this.releasedBindingReason = null;
			this.scopeHold = release;
			this.lastFailure = { kind: "scope_released", message: release.detail, at: Date.now() };
			this.log(`Released the binding to ${bound.project}: ${detail}. No cwd or workspace root names a Unity project: Unity calls are refused (PROJECT_SCOPE_RELEASED) and no other project's editor is used until one does, or the server is restarted with UNITY_PROJECT_PATH.`);
		}
		return release;
	}

	/**
	 * Unbound: binds to the cwd's or the workspace roots' Unity project when
	 * there is one now (a folder that came back, a project created since). Ends
	 * a hold or a pending first-editor re-adoption, and reports the move from
	 * the released project as projectChanged.
	 */
	private rebindImplicitScope(): void {
		this.rootsProject = this.unityProjectOfRoots();
		const scope = this.implicitScope();
		if (!scope) return;
		this.affinity = scope;
		const wasHeld = this.scopeHold !== null;
		const reason = this.scopeHold
			? `The project this server was bound to was released (${this.scopeHold.detail})`
			: this.releasedBindingReason;
		this.resolveRelease(scope, reason);
		this.log(`Bound to ${scope.project} (${describeScopeSource(scope.source)})${wasHeld ? ": Unity calls are routed again" : ""}; reconnects stay on it.`);
	}

	/**
	 * A cwd / workspace-root binding took the place of a released one: the hold
	 * and any pending first-editor re-adoption end, the release names its
	 * replacement, and a move to another project is reported (projectChanged).
	 */
	private resolveRelease(scope: { project: string; source: Exclude<ProjectScopeSource, "explicit" | "first-editor"> }, reason: string | null): void {
		const released = this.scopeHold?.project ?? this.releasedBinding;
		// A root standing in for a held cwd binding gives the binding back once that folder returns.
		this.releasedCwdProject = scope.source === "workspace-root" && this.scopeHold?.source === "cwd" ? this.scopeHold.project : null;
		this.scopeHold = null;
		this.releasedBinding = null;
		this.releasedBindingReason = null;
		if (this.lastFailure?.kind === "scope_released") this.lastFailure = null;
		const last = this.lastScopeReleaseInfo;
		// The released project itself again (its folder came back): nothing replaced it, the release is over.
		if (last && !last.replacedBy) this.lastScopeReleaseInfo = sameProjectFolder(last.project, scope.project) ? null : { ...last, replacedBy: { ...scope } };
		if (released && !sameProjectFolder(released, scope.project)) {
			this.recordProjectChange(released, scope.project,
				`${reason ?? "The binding this server had was released."} Calls now go to ${scope.project} (${describeScopeSource(scope.source)}).`);
		}
	}

	/**
	 * Bound to the workspace root only because the cwd's project folder was
	 * gone: once it is a Unity project again (a remount, a rename undone) the
	 * cwd takes the binding back, as at start, and the move is reported. Its
	 * editor replaces the root's (calls in flight there fail as CONNECTION_LOST).
	 */
	private reclaimCwdBinding(): void {
		const cwdProject = this.releasedCwdProject;
		if (!cwdProject) return;
		const bound = this.affinity;
		if (bound?.source !== "workspace-root") {
			this.releasedCwdProject = null;
			return;
		}
		if (this.projectFolder(cwdProject) !== "unity_project") return;
		this.releasedCwdProject = null;
		this.affinity = { project: cwdProject, source: "cwd" };
		// With the cwd's project back, the roots may name two projects again (then none).
		this.rootsProject = this.unityProjectOfRoots();
		// The binding is back on the released project: its release no longer describes this server.
		if (this.lastScopeReleaseInfo && sameProjectFolder(this.lastScopeReleaseInfo.project, cwdProject)) this.lastScopeReleaseInfo = null;
		if (sameProjectFolder(bound.project, cwdProject)) return;
		this.recordProjectChange(bound.project, cwdProject,
			`${cwdProject} (the server's working directory) is a Unity project again, so the binding returns to it from ${bound.project} (the workspace root that stood in for it). Calls now go to that project's editor.`);
		this.leaveEditorOf(bound.project, `the binding returned to ${cwdProject} (the server's working directory is that project again)`);
		this.log(`Bound to ${cwdProject} again (the server's working directory is that Unity project again); the editor for ${bound.project} is no longer used.`);
	}

	/** The error a Unity call gets while a hold stands: nothing was sent (scopeReleasedHold). */
	private scopeReleasedError(hold: ScopeRelease): BridgeDisconnectedError {
		const candidates = scanPortFiles()
			.filter((file) => !this.isUnusablePortFile(file))
			.map((file) => ({ project: file.project ?? null, port: file.port, pid: file.pid ?? null, state: file.state ?? null }));
		return new BridgeDisconnectedError(
			`This server's project binding was dropped: ${hold.detail} Nothing names another project for it (no Unity project at its cwd or in the workspace roots), ` +
				"so this call was NOT sent: an unbound server does not pick another project's editor by itself.",
			true,
			{
				code: "PROJECT_SCOPE_RELEASED",
				released: { project: hold.project, reason: hold.reason },
				...(candidates.length > 0 && { candidates }),
				hint: "Nothing was sent. Point this server at the project you work on: set UNITY_PROJECT_PATH (CLI: --project) and restart it, or open the Unity project as the workspace " +
					// A first-editor binding was never named by the cwd or a root, so its folder coming back binds nothing.
					`(a cwd or workspace root inside it binds at once${hold.source === "first-editor" ? "" : `; so does ${hold.project} if it comes back`}). ` +
					"candidates lists the live editors; check routedTo before mutating anything.",
			},
		);
	}

	/** The cwd's Unity project, else the one Unity project the workspace roots name; null for none. */
	private implicitScope(): { project: string; source: Exclude<ProjectScopeSource, "explicit" | "first-editor"> } | null {
		const own = findUnityProjectRoot(this.currentDirectory);
		if (own) return { project: own, source: "cwd" };
		return this.rootsProject ? { project: this.rootsProject, source: "workspace-root" } : null;
	}

	/** The one Unity project the workspace roots are (or lie in), or null for none or several. */
	private unityProjectOfRoots(): string | null {
		const projects: string[] = [];
		for (const root of this.workspaceRoots) {
			const project = findUnityProjectRoot(root);
			if (project && !projects.some((p) => sameProjectFolder(p, project))) projects.push(project);
		}
		return projects.length === 1 ? projects[0] : null;
	}

	/** The binding moved to another project: the next Unity answer carries projectChanged, status keeps it. */
	private recordProjectChange(from: string, to: string, reason: string): void {
		const change: ProjectChange = { from, to, at: new Date().toISOString(), reason };
		this.pendingProjectChange = change;
		this.lastProjectChangeInfo = change;
	}

	/**
	 * Workspace roots (native paths) the MCP host has open. With no explicit
	 * project, a live editor whose project contains one of them is selected
	 * over its siblings — the next connection attempt picks this up. A root
	 * that is (inside) exactly one Unity project becomes the binding unless the
	 * cwd already made one: the host's workspace outranks the first editor this
	 * process happened to reach before the roots arrived (after initialize).
	 */
	setWorkspaceRoots(paths: readonly string[]): void {
		this.workspaceRoots = paths.filter((p) => typeof p === "string" && p.length > 0);
		if (this.projectPath) return;
		this.rootsProject = this.unityProjectOfRoots();
		if (!this.rootsProject) return;
		const rootProject = this.rootsProject;
		const previous = this.affinity;
		if (previous && previous.source !== "first-editor") {
			if (!sameProjectFolder(previous.project, rootProject)) {
				this.log(`The workspace root is ${rootProject}, but this server stays bound to ${previous.project} (${describeScopeSource(previous.source)}). Set UNITY_PROJECT_PATH to change projects.`);
			}
			return;
		}
		this.affinity = { project: rootProject, source: "workspace-root" };
		if (!previous) {
			// A root replacing a released binding: the release is resolved (a hold ends),
			// nothing waits to be adopted, and a move to another project is reported.
			const reason = this.scopeHold ? `The project this server was bound to was released (${this.scopeHold.detail})` : this.releasedBindingReason;
			this.resolveRelease({ project: rootProject, source: "workspace-root" }, reason);
			this.log(`Bound to ${rootProject} (the workspace root is that Unity project); reconnects stay on it.`);
		} else if (sameProjectFolder(previous.project, rootProject)) {
			this.log(`Bound to ${rootProject}: the workspace root confirms the first editor's project; reconnects stay on it.`);
		} else {
			this.log(`Re-bound from ${previous.project} (the first editor this server reached) to ${rootProject}: the host's workspace root is that Unity project. The editor for ${previous.project} is no longer used.`);
			this.recordProjectChange(previous.project, rootProject,
				`This server was bound to ${previous.project} only because that was the first editor it reached; the host's workspace root is the Unity project ${rootProject}, so calls now go to that project's editor.`);
			// Back on the project whose release made way for that first editor: nothing replaced it any more.
			if (this.lastScopeReleaseInfo && sameProjectFolder(this.lastScopeReleaseInfo.project, rootProject)) this.lastScopeReleaseInfo = null;
			this.leaveEditorOf(previous.project, `re-bound to ${rootProject} (the host's workspace root)`);
		}
	}

	/**
	 * The scope moved off `previous` (a first editor's project replaced by the
	 * workspace root, or a project whose folder is gone). Calls already sent to
	 * that editor fail rather than being re-sent to another project's editor, its
	 * live connection is dropped, and nothing about it (pid, presence) counts as
	 * "our editor" any more.
	 */
	private leaveEditorOf(previous: string, why: string): void {
		this.deferredCancels.clear();
		// Where those calls went, taken before the editor is forgotten: the scope may name another project already.
		const left: RoutedTo = {
			project: this.connectedEditorProject ?? previous,
			port: this.connected ? this.activePort : null,
			pid: this.connectedEditorPid,
		};
		for (const [id, pending] of this.pendingRequests) {
			clearTimeout(pending.inactivityTimeout);
			clearTimeout(pending.deadlineTimeout);
			this.pendingRequests.delete(id);
			pending.reject(pending.readinessRoute
				? new ReadinessUnavailableError("CONNECTION_LOST", `The bridge left ${previous} before its read-only readiness probe answered.`, pending.readinessRoute, true)
				: new BridgeDisconnectedError(
				`This server left the editor for ${previous} while this call was running there: ${why}. ` +
					"It is not re-sent to another project's editor; it may still have run there, so its result is unknown. Check the state before calling again.",
				false,
				{ code: "CONNECTION_LOST", routedTo: { ...left } },
			));
		}
		const socket = this.socket;
		if (socket && this.connected) this.handleDisconnect(socket, this.connectionGeneration, why);
		// A handshake still in flight to that editor is refused at its welcome (handleMessage).
		this.connectedEditorPid = null;
		this.connectedEditorSession = null;
		this.connectedEditorProject = null;
		this.connectedProjectConfirmed = false;
		this.connectedViaPortFile = false;
		this.connectedUnityVersion = null;
		this.reportedProject = null;
		this.connectedAtMs = null;
		this.disconnectedAtMs = null;
		this.editorExit = null;
		this.lastPresence = null;
	}

	/** A welcome from another project's editor than the binding: drop it before it counts as connected. */
	private refuseOtherProjectsEditor(editorProject: string): void {
		const scope = this.projectScope!;
		this.refuseEditor(
			`The editor on port ${this.activePort ?? "?"} serves ${editorProject}, but this server is bound to ${scope.project} ` +
				`(${describeScopeSource(scope.source)}) and never switches projects by itself; disconnected without using it.`,
			"ambiguous",
		);
	}

	/**
	 * A welcome naming another project than the port file the bridge dialled
	 * through: whatever answers on that port is not the editor that wrote the
	 * file (a synthetic editor, or a port taken over by another process). It
	 * is never adopted or bound, and discovery skips it for a while.
	 */
	private refuseMismatchedEditor(welcomeProject: string, portFileProject: string): void {
		this.refuseEditor(
			`The editor on port ${this.activePort ?? "?"} answered as ${welcomeProject}, but the port file it was found through names ${portFileProject}` +
				`${this.dialledEditorPid !== null ? ` (pid ${this.dialledEditorPid})` : ""}: it is not the editor that wrote that file. ` +
				`Disconnected without using it; that port file is skipped for ${REFUSED_EDITOR_MS / 1000} s.`,
			"identity",
		);
	}

	/** An unscoped server never adopts an editor whose project is no Unity project folder here. */
	private refuseMissingProjectEditor(project: string): void {
		this.refuseEditor(
			`The editor on port ${this.activePort ?? "?"}${this.dialledEditorPid !== null ? ` (pid ${this.dialledEditorPid})` : ""} serves ${project}, ` +
				"which is not a Unity project folder on this machine (deleted, or a synthetic editor's): not adopted, and no call is routed to it. " +
				`Disconnected without using it; it is skipped for ${REFUSED_EDITOR_MS / 1000} s.`,
			"missing_project",
		);
	}

	/**
	 * A port file an unscoped server never dials: its project is no Unity project
	 * folder here (one it cannot check, a permission error, still counts as one).
	 * Bound servers look for their own project's file only.
	 */
	private namesMissingProject(file: { project?: string }): boolean {
		return !this.projectPath && !this.affinity && this.checksProjectFolders &&
			typeof file.project === "string" && file.project.length > 0 && this.isGoneFolder(file.project);
	}

	/** The folder is missing, or there but no Unity project (never for an unverifiable one). */
	private isGoneFolder(project: string): boolean {
		const state = this.projectFolder(project);
		return state === "missing" || state === "not_unity_project";
	}

	/**
	 * A live port file this server never uses: its editor was refused at its
	 * welcome, or (unbound) its project is no Unity project folder here. Status
	 * and doctor must not report its state, dialog or project as this server's.
	 */
	isUnusablePortFile(file: { port: number; pid?: number | null; project?: string }): boolean {
		return this.isRefusedPortFile(file) || this.namesMissingProject(file);
	}

	/** A welcome that arrived while a hold stands (scopeReleasedHold): dropped unused, nothing dialled again. */
	private dropHeldHandshake(project: string | null): void {
		this.log(`Not adopting the editor on port ${this.activePort ?? "?"} (${project ?? "unknown project"}): this server's binding was dropped (${this.scopeHold?.detail ?? "folder gone"}) and nothing replaced it.`);
		this.lastFailure = { kind: "scope_released", message: this.scopeHold?.detail ?? "project binding released", at: Date.now() };
		const socket = this.socket;
		if (socket) {
			this.clearCurrentSocket(socket, this.connectionGeneration);
			socket.destroy();
		}
	}

	/** Drops the connection being handshaken without adopting it, and keeps looking. */
	private refuseEditor(message: string, kind: RefusedEditor["kind"]): void {
		const now = Date.now();
		this.lastRefusal = { kind, message, at: now, port: this.activePort, pid: this.dialledEditorPid };
		for (const [key, until] of this.refusedEditors) if (until <= now) this.refusedEditors.delete(key);
		if (this.activePort !== null) this.refusedEditors.set(`${this.activePort}:${this.dialledEditorPid ?? "none"}`, now + REFUSED_EDITOR_MS);
		this.logConnectFailure(message);
		this.lastFailure = { kind, message, at: Date.now() };
		const socket = this.socket;
		if (socket) {
			this.clearCurrentSocket(socket, this.connectionGeneration);
			socket.destroy();
		}
		this.scheduleReconnect();
	}

	/**
	 * True while this port file's editor stands refused: its welcome named another
	 * project than the file (or than the scope), and nothing has connected since.
	 * Discovery skips it for 60 s after each refusal and refuses it again if it
	 * answers the same way, so it never becomes this server's editor; status and
	 * doctor must not report its state, dialog or project as this server's.
	 */
	isRefusedPortFile(file: { port: number; pid?: number | null }): boolean {
		if (typeof file.pid !== "number") return false;
		const until = this.refusedEditors.get(`${file.port}:${file.pid}`);
		if (until !== undefined && Date.now() < until) return true;
		const last = this.lastRefusal;
		return last !== null && last.port === file.port && last.pid === file.pid;
	}

	/** True while a port file's editor is skipped after it was refused at its welcome. */
	private isRefused(candidate: LivePortFile): boolean {
		const key = `${candidate.port}:${candidate.pid}`;
		const until = this.refusedEditors.get(key);
		if (until === undefined) return false;
		if (Date.now() < until) return true;
		this.refusedEditors.delete(key);
		return false;
	}

	/**
	 * The host's workspace root names a Unity project other than the one this
	 * server is bound to (the cwd binding wins over roots), or null.
	 */
	get workspaceRootConflict(): { workspaceRootProject: string; boundProject: string; boundSource: ProjectScopeSource } | null {
		const scope = this.projectScope;
		if (!scope || !this.rootsProject || sameProjectFolder(scope.project, this.rootsProject)) return null;
		return { workspaceRootProject: this.rootsProject, boundProject: scope.project, boundSource: scope.source };
	}

	get workspaceRootPaths(): readonly string[] {
		return this.workspaceRoots;
	}

	/** Unity editor version from the last welcome handshake (e.g. "6000.4.1f1"), or null. */
	get unityVersion(): string | null {
		return this.reportedUnityVersion;
	}

	/** Project path the connected editor reported in its welcome, or null. */
	get projectFromWelcome(): string | null {
		return this.reportedProject;
	}

	/** Editor state at handshake time (plugin 0.8+), or null for older plugins. */
	get editorState(): string | null {
		return this.reportedState;
	}

	/** Wire features the connected plugin advertised (empty for pre-0.8 plugins). */
	get capabilities(): readonly string[] {
		return this.reportedCapabilities;
	}

	get clientCapacity(): ClientCapacity | undefined {
		if (this.connected) return this.reportedClientCapacity;
		if (this.scopeReleasedHold) return undefined;
		const selected = this.selectEditor();
		const refusal = this.currentSocketFailure(selected);
		if (refusal?.kind === "capacity" && refusal.clientCapacity) return refusal.clientCapacity;
		if (selected.kind !== "selected") return undefined;
		if (this.scopeProject && (!selected.candidate.project || !sameProjectFolder(this.scopeProject, selected.candidate.project))) return undefined;
		return selected.candidate.clientCapacity;
	}

	get pluginVersion(): string | null {
		return this.reportedPluginVersion;
	}

	/** Corrective guidance the plugin attached to its welcome, if any. */
	get editorInfo(): string | null {
		return this.reportedInfo;
	}

	/** The modal dialog that was blocking the editor at handshake time, if any. */
	get dialogAtHandshake(): Record<string, unknown> | null {
		return this.reportedDialog;
	}

	/**
	 * Consumes (one-shot) the tool metadata delivered eagerly in the welcome
	 * handshake. Returns null when Unity confirmed our cached set is still
	 * current (matching toolsHash) or the payload was already consumed —
	 * callers fall back to an explicit _get_tools_metadata request.
	 */
	takeEagerTools(): unknown {
		const tools = this.welcomeTools;
		this.welcomeTools = null;
		return tools;
	}

	/** True when the last welcome confirmed the cached tool set is unchanged. */
	get toolsUpToDate(): boolean {
		return this.toolsConfirmedCurrent;
	}

	/** Connect to Unity. Returns when the first connection succeeds. */
	async connect(): Promise<void> {
		if (this.terminalError) throw this.terminalError;
		if (this.destroyed) throw new Error("Bridge has been destroyed");
		if (this.connected) return;

		return new Promise<void>((resolve, reject) => {
			const onFirstConnect = () => {
				this.removeListener("error", onFirstError);
				resolve();
			};
			const onFirstError = (err: Error) => {
				this.removeListener("connected", onFirstConnect);
				reject(err);
			};
			this.once("connected", onFirstConnect);
			this.once("error", onFirstError);
			this.attemptConnect();
		});
	}

	/** Start connection (or reconnection) without awaiting. */
	connectInBackground(): void {
		if (
			this.destroyed ||
			this.terminalError ||
			this.connected ||
			this.connecting ||
			this.reconnectTimer
		) return;
		this.attemptConnect();
	}

	/**
	 * Resolve once the bridge is connected, or reject after `timeoutMs` (or
	 * with CANCELED, not transmitted, once `signal` aborts). Returns
	 * immediately if already connected. Ensures a reconnect is in flight so a
	 * dropped socket (e.g. during a Unity domain reload) recovers.
	 */
	waitForConnection(timeoutMs: number, signal?: AbortSignal, failOnCapacity = false): Promise<void> {
		if (this.connected) return Promise.resolve();
		if (this.terminalError) return Promise.reject(this.terminalError);
		if (this.destroyed) {
			return Promise.reject(new Error("Bridge has been destroyed"));
		}
		if (signal?.aborted) return Promise.reject(clientCanceledError(false, false));

		return new Promise<void>((resolve, reject) => {
			let settled = false;
			const settle = () => {
				if (settled) return false;
				settled = true;
				this.connectWaiters--;
				if (failOnCapacity) this.removeListener("capacity", onError);
				signal?.removeEventListener("abort", onAbort);
				return true;
			};
			const onAbort = () => {
				if (!settle()) return;
				clearTimeout(timer);
				this.removeListener("connected", onConnected);
				this.removeListener("error", onError);
				reject(clientCanceledError(false, false));
			};
			const onConnected = () => {
				if (!settle()) return;
				clearTimeout(timer);
				this.removeListener("error", onError);
				resolve();
			};
			const onError = (error: Error) => {
				if (!settle()) return;
				clearTimeout(timer);
				this.removeListener("connected", onConnected);
				this.removeListener("error", onError);
				reject(error);
			};
			const timer = setTimeout(() => {
				if (!settle()) return;
				this.removeListener("connected", onConnected);
				this.removeListener("error", onError);
				this.checkEditorExit();
				reject(this.editorExit ? this.editorExitedError() : this.connectTimeoutError(timeoutMs));
			}, timeoutMs);
			this.connectWaiters++;
			this.once("connected", onConnected);
			this.once("error", onError);
			// Only unsent calls and first-handshake diagnostics opt in. Passive
			// reconnects and requests already sent keep their normal grace period.
			if (failOnCapacity) this.once("capacity", onError);
			signal?.addEventListener("abort", onAbort, { once: true });
			// Register listeners before starting the connection attempt so even a
			// synchronous terminal failure cannot strand this waiter.
			this.connectInBackground();
			this.redialIfAdvertised();
			// Scoped, and the last attempt found only other projects' editors: look again now, so a waiter
			// gets AMBIGUOUS_EDITOR at once instead of after the backoff (a reload of our own editor still waits).
			if (!settled && this.scopeProject && this.lastFailure?.kind === "ambiguous") this.attemptConnect();
			this.ensureDemandPoll();
		});
	}

	/**
	 * Why a wait for the connection ran out. Only an editor this server was
	 * connected to, still alive, is a reload; anything else is not described
	 * as one (send() refines NOT_CONNECTED with the host-side presence probe).
	 */
	private currentSocketFailure(selection: PortFileSelection<LivePortFile>): SocketFailure | null {
		const failure = this.lastSocketFailure;
		if (!failure || this.lastFailure !== failure) return null;
		return this.matchesSelectedSocket(failure, selection) ? failure : null;
	}

	private matchesSelectedSocket(socket: Pick<SocketFailure, "pid" | "port" | "project">, selection: PortFileSelection<LivePortFile>): boolean {
		if (selection.kind !== "selected") {
			return selection.kind === "none" && !this.scopeProject && socket.pid === null && socket.port === this.port;
		}
		const { pid, port, project } = selection.candidate;
		return socket.pid === pid && socket.port === port &&
			(socket.project === (project ?? null) || !!socket.project && !!project && sameProjectFolder(socket.project, project));
	}

	private recordSocketFailure(kind: SocketFailure["kind"], message: string, port: number, admission?: Pick<SocketFailure, "clientCapacity" | "reservedSlot">): void {
		this.lastSocketFailure = { kind, message, port, pid: this.dialledEditorPid, project: this.dialledEditorProject, at: Date.now(), ...admission };
		this.lastFailure = this.lastSocketFailure;
	}

	private get retryState(): NonNullable<BridgeOutage["retry"]> {
		return { connecting: this.connecting, scheduledAt: this.reconnectTimer ? this.retryAt : null, pollingPortFile: this.demandTimer !== null };
	}

	private connectionDiagnostics(selected: PortFileSelection<LivePortFile>): ConnectionDiagnostics {
		const attempt = this.socketAttempt;
		// During reload the port file can disappear. Only include a historical attempt
		// then if it identifies the same bound project and previously connected PID.
		const lastKnownTarget = selected.kind === "none" && this.scopeProject && attempt?.project &&
			attempt.pid !== null && attempt.pid === this.connectedEditorPid && sameProjectFolder(attempt.project, this.scopeProject);
		const failure = this.currentSocketFailure(selected);
		return {
			...(attempt && (this.matchesSelectedSocket(attempt, selected) || lastKnownTarget) && { lastSocketAttempt: { ...attempt } }),
			...(failure && { lastSocketFailure: { ...failure } }),
			connectionRetry: this.retryState,
		};
	}

	private clientLimitError(message: string, selected = this.selectEditor()): BridgeDisconnectedError {
		const capacity = this.currentSocketFailure(selected)?.clientCapacity ??
			(selected.kind === "selected" ? selected.candidate.clientCapacity : undefined);
		return new BridgeDisconnectedError(message, true, {
			code: "EDITOR_CLIENT_LIMIT",
			connectionDiagnostics: { ...this.connectionDiagnostics(selected), ...(capacity && { clientCapacity: capacity }) },
			hint: "Retry after an idle client closes its own server, or use an already-authorized shared HTTP endpoint for this project.",
		});
	}

	private connectTimeoutError(timeoutMs: number): BridgeDisconnectedError {
		const pid = this.connectedEditorPid;
		const selected = this.selectEditor();
		const failure = this.currentSocketFailure(selected);
		if (failure?.kind === "capacity") {
			return this.clientLimitError(failure.message, selected);
		}
		const connectionDiagnostics = this.connectionDiagnostics(selected);
		const heartbeat = selected.kind === "selected" ? selected.candidate : null;
		// The plugin rewrites its file every ten seconds, even while the main thread is occupied.
		const state = heartbeat?.writtenAt && Date.now() - heartbeat.writtenAt < 30_000 ? heartbeat.state : null;
		const detail = failure?.kind === "handshake" || failure?.kind === "refused" ? ` Latest ${failure.kind} failure: ${failure.message}.` : "";
		if (state === EDITOR_STATES.compiling || state === EDITOR_STATES.reloading) {
			return new BridgeDisconnectedError(`The editor reports ${state}. Nothing was sent.${detail}`, true, {
				code: state === EDITOR_STATES.compiling ? "EDITOR_COMPILING" : "EDITOR_RELOADING",
				connectionDiagnostics,
				hint: "Retry once the Editor has finished compiling or reloading.",
			});
		}
		if (detail && failure) {
			return new BridgeDisconnectedError(`The Editor bridge is disconnected. Nothing was sent.${detail}`, true, {
				code: failure.kind === "handshake" ? "EDITOR_HANDSHAKE_FAILED" : "EDITOR_TRANSPORT_REFUSED",
				connectionDiagnostics,
			});
		}
		const awaited = this.scopeProject ? ` (waiting for the editor for ${this.scopeProject}; other projects' editors are not used)` : "";
		if (this.connectedAtMs !== null && pid !== null && this.pidAliveOrUnknown(pid)) {
			return new BridgeDisconnectedError(
				`Timed out waiting ${timeoutMs}ms for Unity (pid ${pid}) to reconnect${awaited}. The editor process is alive but this client's connection is unavailable. Nothing was sent.`,
				true,
				{ code: "RECONNECT_TIMEOUT", connectionDiagnostics },
			);
		}
		return new BridgeDisconnectedError(
			`Timed out waiting ${timeoutMs}ms for Unity to ${this.connectedAtMs !== null ? "reconnect" : "connect"}${awaited}. Nothing was sent. ` +
				"Is the Unity Editor running with the unity-mcp package, and finished loading? unity_get_status diagnoses.",
			true,
			{ code: "NOT_CONNECTED", connectionDiagnostics },
		);
	}

	private pidAliveOrUnknown(pid: number): boolean {
		try {
			return this.isProcessAlive(pid);
		} catch {
			return true;
		}
	}

	/** This project's editor is alive although it advertises no port file: the one we were connected to, or a recent presence probe saw it. */
	private ownEditorAliveHint(): boolean {
		const pid = this.connectedEditorPid;
		if (pid !== null && !this.editorExit && this.pidAliveOrUnknown(pid)) return true;
		return this.lastPresence !== null && this.lastPresence.verdict === "present" && Date.now() - this.lastPresence.at < 30_000;
	}

	/** Someone needs the connection: waiters, or calls already sent that will be re-sent. */
	private hasConnectDemand(): boolean {
		if (this.connectWaiters > 0) return true;
		for (const pending of this.pendingRequests.values()) if (pending.resendable) return true;
		return false;
	}

	/** Polls for a re-advertised port file while someone waits, instead of sitting out the backoff. */
	private ensureDemandPoll(): void {
		if (this.demandTimer || this.connected || this.destroyed || !this.hasConnectDemand()) return;
		this.demandTimer = setInterval(() => {
			if (this.connected || this.destroyed || this.terminalError || !this.hasConnectDemand()) {
				this.stopDemandPoll();
				return;
			}
			this.redialIfAdvertised();
		}, DEMAND_POLL_MS);
		this.demandTimer.unref?.();
	}

	private stopDemandPoll(): void {
		if (this.demandTimer) {
			clearInterval(this.demandTimer);
			this.demandTimer = null;
		}
	}

	/**
	 * Dial now, instead of after the (up to 30 s) backoff, when the editor
	 * advertises a port file again. A domain reload deletes the file and the
	 * new domain rewrites it, so this is the moment the editor is back. Rate
	 * limited, because a stale-but-alive file must not turn into a dial loop.
	 */
	private redialIfAdvertised(): void {
		if (this.destroyed || this.terminalError || this.connected || this.connecting || this.socket) return;
		if (!this.reconnectTimer) {
			this.connectInBackground();
			return;
		}
		const now = Date.now();
		if (now - this.lastOnDemandDialAt < ON_DEMAND_REDIAL_MS) return;
		let selection: PortFileSelection<LivePortFile>;
		try {
			selection = this.selectEditor();
		} catch {
			return;
		}
		if (selection.kind !== "selected") return;
		if (this.editorExit && selection.candidate.pid === this.editorExit.pid) return;
		this.lastOnDemandDialAt = now;
		clearTimeout(this.reconnectTimer);
		this.reconnectTimer = null;
		this.reconnectDelay = 1000;
		this.attemptConnect();
	}

	/**
	 * Port-file selection under this bridge's scope (explicit or affinity), so a reconnect never lands on another project.
	 * Scoped, an editor refused at its welcome whose port file names another project is never dialled, but with
	 * nothing of this project's it still makes the selection ambiguous, as it did before the refusal: AMBIGUOUS_EDITOR
	 * at once and no compile nudge, never "waiting for our port file" (a workspace root that arrived mid-handshake).
	 */
	private selectEditor(): PortFileSelection<LivePortFile> {
		const scope = this.scopeProject;
		const refusedOthers = new Map<string, LivePortFile>();
		const selection = readPortFile(scope, this.workspaceRoots, this.currentDirectory, (candidate) => {
			if (this.namesMissingProject(candidate)) return false;
			if (!this.isRefused(candidate)) return true;
			if (scope && candidate.project && !sameProjectFolder(candidate.project, scope)) refusedOthers.set(`${candidate.port}:${candidate.pid}`, candidate);
			return false;
		});
		return selection.kind === "none" && scope && refusedOthers.size > 0
			? { kind: "ambiguous", candidates: [...refusedOthers.values()], wantedProject: scope }
			: selection;
	}

	/**
	 * True when a fresh port file names an editor this bridge would dial now:
	 * its own project's, or the only live one while nothing is bound. Other
	 * projects' editors do not count, so waiting on them is pointless.
	 */
	hasSelectableEditor(): boolean {
		// Held after a release: no editor is dialled at all.
		if (this.scopeReleasedHold) return false;
		try {
			return this.selectEditor().kind === "selected";
		} catch {
			return false;
		}
	}

	private attemptConnect(): void {
		if (
			this.destroyed ||
			this.terminalError ||
			this.connected ||
			this.connecting ||
			this.socket
		) return;

		// A binding whose folder is gone is dropped before it is looked for again.
		this.checkBoundProject();
		const hold = this.scopeReleasedHold;
		if (hold) {
			// Nothing is dialled while held: any editor found now would be adopted as
			// "first editor", whichever project it serves. No reconnect is scheduled
			// and no reconnect_failed is emitted (that would nudge other editors);
			// the next call or status check looks again (checkBoundProject).
			this.connecting = false;
			this.lastFailure = { kind: "scope_released", message: hold.detail, at: Date.now() };
			if (this.listenerCount("error") > 0) this.emit("error", this.scopeReleasedError(hold));
			return;
		}
		// Prefer the connection info Unity advertises via the temp file
		// (handles port fallback and carries the session token).
		let selection = this.selectEditor();
		const scope = this.projectScope;
		// Scoped, with only OTHER projects' editors advertising: while this
		// project's own editor is known to be alive (a reload deletes its port
		// file) that is "wait for our file", not a scoping mistake to report.
		if (selection.kind === "ambiguous" && scope && this.ownEditorAliveHint()) selection = { kind: "none" };
		if (selection.kind === "ambiguous") {
			const projects = selection.candidates
				.map((candidate) => {
					const label = candidate.project ?? `port ${candidate.port} (unknown project)`;
					return candidate.state ? `${label} [${candidate.state}]` : label;
				})
				.join(", ");
			const message = scope && scope.source !== "explicit"
				? `${selection.candidates.length === 1 ? "A running Unity editor was found" : "Running Unity editors were found"} (${projects}), but this server is bound to ${scope.project} ` +
					`(${describeScopeSource(scope.source)}) and never switches projects by itself. Open that project in Unity (unity_open_project), ` +
					`or restart the server with UNITY_PROJECT_PATH (CLI: --project) set to the project you want.`
				: selection.candidates.length === 1
				? `A running Unity editor was found (${projects}), but it serves a different project than ${selection.wantedProject}. ` +
					`Fix UNITY_PROJECT_PATH or open that project in Unity.`
				: `Multiple fresh Unity instances were found and none ${scope ? "serves" : "contains"} ${selection.wantedProject}` +
					`${!scope && this.workspaceRoots.length > 0 ? ` or a workspace root (${this.workspaceRoots.join(", ")})` : ""}. ` +
					`Set UNITY_PROJECT_PATH to one of: ${projects}`;
			this.logConnectFailure(message);
			this.lastFailure = { kind: "ambiguous", message, at: Date.now() };
			this.connecting = false;
			this.emit("selection_ambiguous", message);
			this.emit("reconnect_failed", message);
			// Reject in-flight connect()/waitForConnection() waiters promptly with
			// the actionable message instead of letting them time out with a
			// misleading "is Unity running?" error. Retriable: the ambiguity can
			// resolve itself (an editor closes, a port file goes stale) and the
			// scheduled reconnect below keeps trying.
			if (this.listenerCount("error") > 0) {
				this.emit("error", new BridgeDisconnectedError(message, true, {
					code: "AMBIGUOUS_EDITOR",
					candidates: selection.candidates.map((c) => ({
						project: c.project ?? null,
						port: c.port,
						pid: c.pid ?? null,
						state: c.state ?? null,
					})),
				}));
			}
			this.scheduleReconnect();
			return;
		}
		if (selection.kind === "none" && scope) {
			// Scoped to a project whose editor has not (re)written its port file
			// yet — every domain reload, for instance. Dialing the default port
			// would knock on whichever editor holds it, with an empty token. Wait
			// for this project's file instead.
			const message = `No port file for ${scope.project} yet — waiting for that editor (the default port ${this.port} is not probed while a project scope is set; other projects' editors are never used).`;
			if (!this.waitingForPortFileLogged) {
				this.log(message);
				this.waitingForPortFileLogged = true;
			}
			if (this.lastFailure?.kind !== "identity") this.lastFailure = { kind: "no_port_file", message, at: Date.now() };
			this.connecting = false;
			this.emit("reconnect_failed", message);
			this.scheduleReconnect();
			return;
		}
		this.waitingForPortFileLogged = false;
		const portInfo = selection.kind === "selected" ? selection.candidate : undefined;
		const connectPort = portInfo?.port ?? this.port;
		this.dialledEditorToken = portInfo?.token;
		this.dialledEditorPid = typeof portInfo?.pid === "number" && portInfo.pid > 0 ? portInfo.pid : null;
		this.dialledEditorProject = typeof portInfo?.project === "string" && portInfo.project.length > 0 ? portInfo.project : null;
		this.dialledViaPortFile = portInfo !== undefined;

		const socket = new net.Socket();
		this.socketAttempt = { port: connectPort, pid: this.dialledEditorPid, project: this.dialledEditorProject,
			startedAt: Date.now(), helloSentAt: null, welcomeAt: null };
		const generation = ++this.connectionGeneration;
		this.socket = socket;
		this.connecting = true;
		socket.setEncoding("utf-8");
		socket.setKeepAlive(true, 5000);

		socket.on("connect", () => {
			if (!this.isCurrentSocket(socket, generation)) return;
			// Handshake first: Unity requires a "hello" with the session token
			// as the very first line and replies with a "welcome" that carries
			// the tool metadata (eager discovery). The connection only becomes
			// usable once that welcome arrives — see handleMessage.
			this.activePort = connectPort;
			this.inbound.reset();
			const hello =
				JSON.stringify({
					type: "hello",
					token: portInfo?.token ?? "",
					...(portInfo?.token && {
						reconnectKey: crypto.createHmac("sha256", this.reconnectSecret).update(portInfo.token).digest("hex"),
					}),
					// Let Unity skip re-sending the tool list if ours is current.
					toolsHash: this.toolsHash ?? "",
				}) + "\n";
			try {
				assertOutboundFrame(hello, this.maxOutboundFrameBytes);
			} catch (error) {
				if (error instanceof FrameLimitError) {
					this.failProtocol(error, socket, generation);
					return;
				}
				throw error;
			}
			socket.write(hello, "utf-8");
			if (this.socketAttempt) this.socketAttempt.helloSentAt = Date.now();

			// If no welcome arrives (old plugin, wrong token) drop and retry —
			// the port file is re-read on every attempt, so this self-heals
			// once Unity (re)writes it.
			this.handshakeTimer = setTimeout(() => {
				if (this.isCurrentSocket(socket, generation) && !this.connected) {
					this.handleDisconnect(socket, generation, "Handshake timed out after 10 seconds waiting for the Unity Editor welcome");
				}
			}, 10_000);
		});

		socket.on("data", (data: string) => {
			if (!this.isCurrentSocket(socket, generation)) return;
			try {
				this.processLines(this.inbound.append(data));
			} catch (error) {
				if (error instanceof FrameLimitError) {
					this.failProtocol(error, socket, generation);
					return;
				}
				throw error;
			}
		});

		socket.on("close", () => {
			this.handleDisconnect(socket, generation, "Socket closed");
		});

		socket.on("error", (err) => {
			if (!this.isCurrentSocket(socket, generation)) return;
			if (!this.connected) {
				// Connection failed — schedule reconnect. Emit an event so the
				// server can nudge Unity (wake its message loop, ask for a
				// recompile — never by touching its window).
				this.logConnectFailure(`Connection failed: ${err.message}`);
				// TCP was up (activePort set on connect): the handshake is what failed.
				this.recordSocketFailure(this.activePort !== null ? "handshake" : "refused", err.message, connectPort);
				this.clearCurrentSocket(socket, generation);
				this.emit("reconnect_failed", err.message);
				this.scheduleReconnect();
			} else {
				this.handleDisconnect(socket, generation, `Socket error: ${err.message}`);
			}
		});

		socket.connect(connectPort, this.host);
	}

	private isCurrentSocket(socket: net.Socket, generation: number): boolean {
		return this.socket === socket && this.connectionGeneration === generation;
	}

	private clearCurrentSocket(socket: net.Socket, generation: number): boolean {
		if (!this.isCurrentSocket(socket, generation)) return false;
		this.socket = null;
		this.connecting = false;
		this.activePort = null;
		if (this.handshakeTimer) {
			clearTimeout(this.handshakeTimer);
			this.handshakeTimer = null;
		}
		return true;
	}

	private handleDisconnect(socket: net.Socket, generation: number, reason: string, kind: "handshake" | "capacity" = "handshake",
		admission?: Pick<SocketFailure, "clientCapacity" | "reservedSlot">): void {
		if (!this.isCurrentSocket(socket, generation)) return;
		this.log(`Disconnected: ${reason}`);
		// TCP came up but no welcome: a token mismatch, an old plugin or a
		// handshake timeout — not something a reload explains.
		if (!this.connected && this.activePort !== null) this.recordSocketFailure(kind, reason, this.activePort, admission);
		if (this.connected) this.disconnectedAtMs = Date.now();
		this.connected = false;
		this.stopHeartbeat();
		this.clearCurrentSocket(socket, generation);
		socket.destroy();

		// In-flight requests: tool calls (and read-only job frames) stay pending
		// and are re-sent with the same requestId after reconnect — Unity's
		// replay cache makes a tool call idempotent (a completed-but-unsent
		// response is replayed, an unexecuted request runs normally). Other
		// requests (pings, cancels) are rejected. While the socket is down there
		// are no working heartbeats, so the inactivity window gives way to a
		// reconnect budget; the absolute deadline and editor-exit detection
		// remain the outer bounds.
		for (const [id, pending] of this.pendingRequests) {
			if (pending.canceledBeforeRun) {
				// A re-send would run the call Unity promised not to run (its "canceled" answer died with the socket).
				clearTimeout(pending.inactivityTimeout);
				clearTimeout(pending.deadlineTimeout);
				this.pendingRequests.delete(id);
				pending.reject(new UnityToolError(
					"Canceled by client request before execution — the tool did NOT run. The connection dropped before Unity's answer arrived; the call is not re-sent.",
					"CANCELED",
					{ data: { canceled: true, resultKnown: true } },
				));
			} else if (!pending.resendable) {
				clearTimeout(pending.inactivityTimeout);
				clearTimeout(pending.deadlineTimeout);
				this.pendingRequests.delete(id);
				pending.reject(pending.readinessRoute
					? new ReadinessUnavailableError("CONNECTION_LOST", `The editor disconnected before its read-only readiness probe answered: ${reason}.`, pending.readinessRoute, true)
					: new BridgeDisconnectedError(
						`Disconnected from Unity mid-request: ${reason}. The request was sent, so its result is unknown.`,
						false,
						{ code: "CONNECTION_LOST" },
					),
				);
			} else {
				pending.armDisconnectedBudget();
			}
		}

		if (kind === "capacity" && this.currentSocketFailure(this.selectEditor())?.kind === "capacity") {
			if (!this.failOnInitialClientLimit) {
				this.emit("capacity", this.clientLimitError(reason));
			} else {
				// The CLI can start dialing before its command begins waiting.
				// Remember the rejection for existing waiters and that later command.
				this.terminalError = this.clientLimitError(reason);
				this.emit("disconnected", reason);
				if (this.listenerCount("error") > 0) this.emit("error", this.terminalError);
				return;
			}
		}
		this.emit("disconnected", reason);
		this.scheduleReconnect();
		this.ensureDemandPoll();
	}

	/** Re-transmits requests that were in flight when the connection dropped. */
	private resendPendingRequests(): void {
		if (!this.socket || this.pendingRequests.size === 0) return;
		for (const [id, pending] of this.pendingRequests) {
			// The deadline passed while this process was busy and its timer has not
			// run yet (the welcome was read first): settle it now instead of putting
			// it back on the wire after its absolute deadline.
			if (Date.now() >= pending.deadlineAt) {
				pending.onDeadline();
				continue;
			}
			this.log(`Re-sending request ${id} after reconnect`);
			pending.resetInactivityTimeout();
			this.socket.write(pending.payload, "utf-8", (err) => {
				if (err) this.log(`Re-send of ${id} failed: ${err.message}`);
			});
		}
	}

	/** "Connection failed" repeats on every attempt; say it once per distinct message per 30 s. */
	private logConnectFailure(message: string): void {
		const now = Date.now();
		const last = this.lastConnectFailureLog;
		if (last && last.message === message && now - last.at < 30_000) return;
		this.lastConnectFailureLog = { message, at: now };
		this.log(message);
	}

	/**
	 * Called on every failed (re)connect: a domain reload keeps the editor
	 * process alive, a crash or quit does not. Telling them apart lets calls
	 * fail with "the editor exited" instead of "reconnecting (likely a reload)".
	 */
	private checkEditorExit(): void {
		const pid = this.connectedEditorPid;
		if (this.connected || this.editorExit || pid === null || this.destroyed) return;
		let alive = true;
		try {
			alive = this.isProcessAlive(pid);
		} catch {
			return;
		}
		if (alive) return;
		const project = this.connectedEditorProject ?? this.scopeProject ?? null;
		this.editorExit = { pid, project, detectedAt: Date.now(), disconnectedAt: this.disconnectedAtMs,
			process: editorExitEvidence(this.connectedEditorSession, project) };
		this.log(`Unity editor process ${pid} has exited (crashed or closed) — this is not a domain reload. Waiting for a new editor's port file.`);
		// A first-editor binding is only a guess about which project this server
		// serves. While that editor lives (reloads included) it holds; once its
		// process is gone, the next editor may be adopted, so a zero-config
		// server follows the user from one project to the next without a
		// restart. Explicit, cwd and workspace-root bindings never move. An
		// adoption of ANOTHER project is reported in the next Unity answer
		// (projectChanged), and the advice never says only "relaunch it": the
		// bridge may already serve another project by then.
		const released = this.affinity?.source === "first-editor" ? this.affinity.project : null;
		// Their editor is gone: a new one never heard of those calls.
		this.deferredCancels.clear();
		// Calls that were in flight can never complete: their editor is gone, and
		// replaying them on a NEW editor would run them twice or on a fresh state.
		for (const [id, pending] of this.pendingRequests) {
			clearTimeout(pending.inactivityTimeout);
			clearTimeout(pending.deadlineTimeout);
			this.pendingRequests.delete(id);
			pending.reject(new BridgeDisconnectedError(
				`The Unity editor (pid ${pid}) exited while this call was running — it crashed or was closed, so the result is unknown. ` +
					(released
						? `This server was bound to ${released} only because that was the first editor it reached, so it now adopts the next editor that connects, even another project's.`
						: "unity_get_status shows the crash log and any recovery dialog; relaunch with unity_open_project."),
				false,
				{ code: "EDITOR_EXITED", ...(released && { hint: releasedBindingHint(released) }) },
			));
		}
		if (released) {
			this.log(`Released the binding to ${released}: its editor exited. The next editor this server connects to is adopted.`);
			this.affinity = null;
			this.releasedBinding = released;
			this.releasedBindingReason = "The editor this server was bound to (only as the first editor it reached) exited.";
			this.lastScopeReleaseInfo = {
				project: released,
				source: "first-editor",
				reason: "editor_exited",
				at: new Date().toISOString(),
				detail: `The editor for ${released} (pid ${pid}) exited, and this server was bound to it only as the first editor it reached: the next editor that connects is adopted, even another project's.`,
			};
		}
		this.emit("editor_exited", this.editorExit);
	}

	/** The message for calls made after the editor exited. */
	private editorExitedError(): BridgeDisconnectedError {
		const exit = this.editorExit!;
		const released = !this.scopeProject ? this.releasedBinding : null;
		return new BridgeDisconnectedError(
			`The Unity editor this server was connected to (pid ${exit.pid}${exit.project ? `, ${exit.project}` : ""}) has exited — it crashed or was closed; this is not a domain reload. ` +
				(released
					? `This server was bound to ${released} only as the first editor it reached, so the next editor that connects is adopted, even another project's.`
					: "unity_get_status shows crash context and startup dialogs; relaunch with unity_open_project. Calls work again once the new editor's bridge is up" +
						(this.scopeProject ? ` (this server stays on ${this.scopeProject}; other projects' editors are not used).` : ".")),
			true,
			{ code: "EDITOR_EXITED", ...(released && { hint: releasedBindingHint(released) }) },
		);
	}

	/** The first Unity answer after a released binding moved to another project's editor carries projectChanged. */
	private markProjectChange<T>(result: T): T {
		const change = this.pendingProjectChange;
		if (!change || !result || typeof result !== "object" || Array.isArray(result)) return result;
		this.pendingProjectChange = null;
		// Ahead of a possibly long `result`, like routedTo.
		return { projectChanged: { ...change }, ...(result as Record<string, unknown>) } as T;
	}

	/** True when a fresh port file names an editor other than the one that exited. */
	private replacementEditorAvailable(): boolean {
		try {
			const selection = this.selectEditor();
			return selection.kind === "selected" && selection.candidate.pid !== this.editorExit?.pid;
		} catch {
			return false;
		}
	}

	private scheduleReconnect(): void {
		if (this.destroyed || this.terminalError || this.reconnectTimer) return;
		this.checkEditorExit();

		const delay = Math.min(this.reconnectDelay, this.maxReconnectDelay);
		this.retryAt = Date.now() + delay;
		this.reconnectTimer = setTimeout(() => {
			this.reconnectTimer = null;
			this.attemptConnect();
		}, delay);

		this.reconnectDelay = Math.min(
			delay * 2,
			this.maxReconnectDelay,
		);
	}

	private startHeartbeat(): void {
		this.stopHeartbeat();
		this.heartbeatTimer = setInterval(() => {
			if (this.connected) {
				// Don't wait-for-reconnect on pings; they're pure liveness checks.
				this.send({ type: "ping" }, undefined, false).catch(() => {
					/* heartbeat failure handled by disconnect */
				});
			}
		}, this.heartbeatInterval);
	}

	private stopHeartbeat(): void {
		if (this.heartbeatTimer) {
			clearInterval(this.heartbeatTimer);
			this.heartbeatTimer = null;
		}
	}

	private processLines(lines: string[]): void {
		for (const line of lines) {
			const trimmed = line.trim();
			if (!trimmed) continue;

			try {
				const msg = JSON.parse(trimmed);
				this.handleMessage(msg);
			} catch {
				this.log(`Invalid JSON from Unity: ${trimmed.substring(0, 200)}`);
			}
		}
	}

	private failProtocol(
		cause: FrameLimitError,
		socket?: net.Socket,
		generation?: number,
	): void {
		if (this.terminalError) return;
		if (
			socket &&
			generation !== undefined &&
			!this.isCurrentSocket(socket, generation)
		) return;
		const error = new BridgeProtocolError(`Unity bridge protocol failure: ${cause.message}`);
		this.log(error.message);
		this.terminalError = error;
		this.destroyed = true;
		this.connected = false;
		this.connecting = false;
		this.activePort = null;
		this.stopHeartbeat();
		if (this.reconnectTimer) clearTimeout(this.reconnectTimer);
		if (this.handshakeTimer) clearTimeout(this.handshakeTimer);
		this.reconnectTimer = null;
		this.handshakeTimer = null;
		for (const [, pending] of this.pendingRequests) {
			clearTimeout(pending.inactivityTimeout);
			clearTimeout(pending.deadlineTimeout);
			pending.reject(error);
		}
		this.pendingRequests.clear();
		const currentSocket = this.socket;
		this.socket = null;
		this.connectionGeneration++;
		currentSocket?.destroy();
		this.emit("protocol_error", error);
		if (this.listenerCount("error") > 0) this.emit("error", error);
	}

	private handleMessage(msg: Record<string, unknown>): void {
		if (msg.type === "editor_quitting") {
			if (this.connected && this.connectedEditorPid !== null && msg.pid === this.connectedEditorPid)
				this.exitWatches.quitting(this.connectedEditorPid, this.connectionGeneration);
			return;
		}
		if (!this.connected && this.socket && msg.type === "rejected" &&
			msg.code === "EDITOR_CLIENT_LIMIT" && typeof msg.error === "string") {
			const clientCapacity = readClientCapacity(msg.clientCapacity);
			this.handleDisconnect(this.socket, this.connectionGeneration, msg.error, "capacity", {
				...(clientCapacity && { clientCapacity }), ...(msg.reservedSlot === true && { reservedSlot: true }),
			});
			return;
		}
		// Handshake completion: Unity accepted our hello. The welcome carries
		// the tools hash and (unless our cached hash was current) the full
		// tool metadata, so no separate discovery round-trip is needed.
		if (msg.type === "welcome") {
			if (this.handshakeTimer) {
				clearTimeout(this.handshakeTimer);
				this.handshakeTimer = null;
			}
			const namedProject = typeof msg.project === "string" && msg.project.length > 0 ? msg.project : null;
			if (namedProject && this.dialledEditorProject && !sameProjectFolder(namedProject, this.dialledEditorProject)) {
				// The editor that wrote the port file and the one that answered
				// disagree about the project: a synthetic editor or a reused port.
				// Never adopted, bound or sent anything.
				this.refuseMismatchedEditor(namedProject, this.dialledEditorProject);
				return;
			}
			const welcomeProject = namedProject ?? this.dialledEditorProject;
			const scope = this.projectScope;
			if (scope && welcomeProject && !sameProjectFolder(welcomeProject, scope.project)) {
				// Dialled before the binding changed (a workspace root arriving
				// mid-handshake) or through a port file without a project:
				// another project's editor is never used, nor are calls re-sent to it.
				this.refuseOtherProjectsEditor(welcomeProject);
				return;
			}
			if (!scope && this.scopeHold) {
				// A handshake that was in flight when the binding's folder vanished: while
				// the hold stands no editor is adopted. Not marked refused — the same
				// editor is fine once a cwd / root binding names its project.
				this.dropHeldHandshake(welcomeProject);
				return;
			}
			if (!scope && welcomeProject && this.checksProjectFolders && this.isGoneFolder(welcomeProject)) {
				// A local editor always serves a folder on this machine: this one's
				// project is gone (deleted under it) or never existed (a synthetic
				// editor). It is never adopted, so no call is routed to it.
				this.refuseMissingProjectEditor(welcomeProject);
				return;
			}
			// toolsError: Unity's tool-metadata fetch failed. An absent tools
			// field then means "metadata unavailable", NOT "cache confirmed
			// current" — and Unity's toolsHash is unreliable, so keep the
			// previous hash rather than poisoning future hellos with "".
			const toolsError = msg.toolsError === true;
			if (!toolsError) {
				this.toolsHash = (msg.toolsHash as string) ?? null;
			} else if (typeof msg.toolsHash === "string" && msg.toolsHash.length > 0) {
				this.toolsHash = msg.toolsHash;
			}
			this.toolsConfirmedCurrent = !toolsError && msg.tools === undefined;
			if (typeof msg.unityVersion === "string" && msg.unityVersion.length > 0) {
				this.reportedUnityVersion = msg.unityVersion;
			}
			if (typeof msg.project === "string" && msg.project.length > 0) this.reportedProject = msg.project;
			this.reportedState = typeof msg.state === "string" ? msg.state : null;
			this.reportedCapabilities = Array.isArray(msg.capabilities)
				? msg.capabilities.filter((c): c is string => typeof c === "string")
				: [];
			this.reportedPluginVersion = typeof msg.pluginVersion === "string" ? msg.pluginVersion : null;
			this.reportedClientCapacity = readClientCapacity(msg.clientCapacity);
			this.reportedInfo = typeof msg.info === "string" ? msg.info : null;
			this.reportedDialog = msg.dialog && typeof msg.dialog === "object" ? (msg.dialog as Record<string, unknown>) : null;
			if (msg.tools !== undefined) this.welcomeTools = msg.tools;
			this.connecting = false;
			this.connected = true;
			this.failOnInitialClientLimit = false;
			this.reconnectDelay = 1000;
			this.connectedEditorPid = this.dialledEditorPid;
			this.connectedEditorSession = readEditorSession(msg.editorSession, this.connectedEditorPid);
			this.connectedEditorProject = welcomeProject;
			this.connectedProjectConfirmed = namedProject !== null;
			this.connectedViaPortFile = this.dialledViaPortFile;
			this.connectedUnityVersion = typeof msg.unityVersion === "string" && msg.unityVersion.length > 0 ? msg.unityVersion : null;
			if (!this.projectPath && !this.affinity && this.connectedEditorProject) {
				// First identification wins for the life of this process: a later
				// reconnect must find this project's editor, not whichever is live.
				this.affinity = { project: this.connectedEditorProject, source: "first-editor" };
				const released = this.releasedBinding;
				const releasedWhy = this.releasedBindingReason ?? "The binding this server had was released.";
				this.releasedBinding = null;
				this.releasedBindingReason = null;
				// The release this adoption follows names what took its place (scopeReleased.replacedBy).
				const last = this.lastScopeReleaseInfo;
				if (released && last && !last.replacedBy && sameProjectPath(last.project, released)) {
					// The released project's own editor again: nothing replaced it, the release is over.
					this.lastScopeReleaseInfo = sameProjectFolder(released, this.connectedEditorProject)
						? null
						: { ...last, replacedBy: { project: this.connectedEditorProject, source: "first-editor" } };
				}
				if (released && !sameProjectFolder(released, this.connectedEditorProject)) {
					this.recordProjectChange(released, this.connectedEditorProject,
						`${releasedWhy} The next editor that connected serves another project. Calls now go to that project.`);
					this.log(`Bound to ${this.connectedEditorProject} after the binding to ${released} was released: this server now serves ANOTHER project (the next answer carries projectChanged).`);
				} else {
					this.log(`Bound to ${this.connectedEditorProject} (the first editor this server connected to); reconnects stay on it.`);
				}
			}
			this.connectedAtMs = Date.now();
			if (this.socketAttempt) this.socketAttempt.welcomeAt = this.connectedAtMs;
			this.editorExit = null;
			this.lastFailure = null;
			this.lastSocketFailure = undefined;
			this.lastRefusal = null;
			this.lastConnectFailureLog = null;
			this.stopDemandPoll();
			this.startHeartbeat();
			this.resendPendingRequests();
			this.flushDeferredCancels();
			this.emit("connected");
			if (msg.tools !== undefined) this.emit("tools", this.welcomeTools);
			this.log(
				`Connected to Unity on port ${this.activePort} (${this.connectedEditorProject === null ? "unknown project" : `${this.connectedEditorProject}${this.connectedProjectConfirmed ? "" : " per its port file"}`}, ` +
					`pid ${this.connectedEditorPid ?? "?"}, Unity ${msg.unityVersion ?? "?"}, tools ${msg.tools !== undefined ? "received" : "cached"})`,
			);
			return;
		}

		const id = msg.id as string | undefined;
		if (id && this.pendingRequests.has(id)) {
			const pending = this.pendingRequests.get(id)!;

			// "working" heartbeat: Unity is still executing the request on its
			// main thread (e.g. a sync build or import). Re-arm the timeout and
			// keep waiting for the real response. Frames carry elapsedMs so
			// listeners can surface progress on long-running calls.
			if (msg.type === "working") {
				pending.resetInactivityTimeout();
				if (typeof msg.elapsedMs === "number") pending.lastElapsedMs = msg.elapsedMs;
				if (msg.progress && typeof msg.progress === "object") pending.lastProgress = msg.progress as WorkingProgress;
				this.emit("working", msg);
				if (pending.onWorking) {
					try {
						pending.onWorking({
							id,
							...(typeof msg.elapsedMs === "number" && { elapsedMs: msg.elapsedMs }),
							...(pending.lastProgress && { progress: pending.lastProgress }),
						});
					} catch {
						// an observer must never break the bridge
					}
				}
				return;
			}

			this.pendingRequests.delete(id);
			clearTimeout(pending.inactivityTimeout);
			clearTimeout(pending.deadlineTimeout);

			if (msg.error) {
				pending.reject(requestFailure(msg, pending));
			} else {
				pending.resolve(msg.result);
			}
		} else if (msg.type === "pong") {
			// Heartbeat response — nothing to do
		} else {
			// Broadcast unhandled messages
			this.emit("message", msg);
		}
	}

	/**
	 * Send a request and wait for the response.
	 *
	 * If the bridge is not connected (e.g. mid Unity domain reload), this waits
	 * up to `reconnectGrace` for the socket to come back before transmitting,
	 * so calls transparently survive a recompile instead of hard-failing.
	 *
	 * Set `waitForReconnect: false` for liveness pings that must not block, or a
	 * number of ms for a shorter wait than the grace (job frames).
	 *
	 * `signal` is the caller's cancellation (MCP notifications/cancelled). Once
	 * it aborts the request settles at once with CANCELED and is no longer
	 * pending, so it is never re-sent after a reconnect; a tool call Unity
	 * already has also gets the cancel unity_cancel sends (now, or once the
	 * socket is back).
	 */
	async send(
		message: Record<string, unknown>,
		timeout?: number,
		waitForReconnect: boolean | number = true,
		onWorking?: (frame: WorkingFrame) => void,
		signal?: AbortSignal,
	): Promise<unknown> {
		if (this.terminalError) throw this.terminalError;
		if (signal?.aborted) throw clientCanceledError(false, false);
		// Never route a request to a project whose folder is gone, nor, once such a binding
		// was dropped with nothing to replace it, to any other. The heartbeat's pings route
		// nothing: they skip the folder check (an unreachable share would stall every one).
		if (message.type !== "ping") this.checkBoundProject();
		const hold = this.scopeReleasedHold;
		if (hold) throw this.scopeReleasedError(hold);
		const requestStartedAt = Date.now();
		const readiness = message.detach !== true && isReadinessProbe(message.tool, message.params);
		const deadlineMs = readiness ? Math.min(this.requestDeadline, READINESS_DEADLINE_MS) : this.requestDeadline;
		const diagnosticDeadline = requestStartedAt + deadlineMs;
		// Leave time inside the absolute budget to identify the editor after a silent probe.
		const deadlineAt = diagnosticDeadline - (readiness ? Math.min(3000, Math.floor(deadlineMs / 4)) : 0);
		if (!this.connected || !this.socket) {
			const waitMs = waitForReconnect === true ? this.reconnectGrace : waitForReconnect === false ? 0 : Math.min(waitForReconnect, this.reconnectGrace);
			if (waitMs <= 0) {
				throw new BridgeDisconnectedError(
					"Not connected to Unity right now; nothing was sent. unity_get_status shows whether the editor is running, reloading or blocked.",
					true,
					{ code: "NOT_CONNECTED" },
				);
			}
			if (this.editorExit) {
				// Waiting out the reload grace for a dead editor only delays the
				// real answer; a replacement editor gets dialled right away instead
				// of after the (up to 30 s) backoff.
				if (!this.replacementEditorAvailable()) throw this.editorExitedError();
				if (this.reconnectTimer) {
					clearTimeout(this.reconnectTimer);
					this.reconnectTimer = null;
				}
				this.reconnectDelay = 1000;
			}
			// No editor at all is not a reload: say so now instead of after the grace.
			const absent = await this.editorAbsentError(readiness ? { deadline: deadlineAt, signal } : undefined);
			if (absent) throw absent;
			// Wait for an in-progress reconnect (e.g. domain reload) to finish.
			try {
				await this.waitForConnection(Math.max(0, Math.min(waitMs, deadlineAt - Date.now())), signal, true);
			} catch (err) {
				if (readiness) {
					// A port file may appear before the first welcome. Preserve unrelated routing/capacity errors.
					if (err instanceof BridgeDisconnectedError && ["NOT_CONNECTED", "EDITOR_HANDSHAKE_FAILED", "EDITOR_TRANSPORT_REFUSED", "EDITOR_RELOADING"].includes(err.code ?? "")) {
						const selected = this.selectEditor();
						const target = selected.kind === "selected" ? selected.candidate : null;
						if (target?.project && target.pid && this.scopeProject && sameProjectFolder(target.project, this.scopeProject)) {
							const route = { project: target.project, pid: target.pid, port: target.port };
							const importing = await this.importForRoute(route, diagnosticDeadline, signal, false);
							if (importing) throw new ReadinessUnavailableError("EDITOR_IMPORTING", `Unity is importing assets during the initial refresh for ${route.project} (pid ${route.pid}). The readiness probe was not sent.`, route, false);
							throw new ReadinessUnavailableError(err.code!, err.message, route, false);
						}
					}
					throw err;
				}
				throw await this.refineConnectError(err);
			}
			if (Date.now() >= deadlineAt) throw new RequestDeadlineError(deadlineMs, false);
			if (!this.connected || !this.socket) {
				throw new BridgeDisconnectedError(
					"Not connected to Unity right now; nothing was sent. unity_get_status shows whether the editor is running, reloading or blocked.",
					true,
					{ code: "NOT_CONNECTED" },
				);
			}
		}

		// Aborted while waiting above: still nothing sent.
		if (signal?.aborted) throw clientCanceledError(false, false);

		// Unique across bridge restarts so Unity's replay cache never collides
		// with ids from a previous server process.
		const id = `${process.pid.toString(36)}-${Date.now().toString(36)}-${this.nextId++}`;
		const payload = JSON.stringify({ ...message, id }) + "\n";
		// An oversized outbound request is caught before any byte hits the
		// wire, so the connection is still healthy: reject only this request
		// (non-retriable) instead of bricking the bridge.
		try {
			assertOutboundFrame(payload, this.maxOutboundFrameBytes);
		} catch (error) {
			if (error instanceof FrameLimitError) {
				throw new BridgeProtocolError(
					`Request too large to send: ${error.message}. ` +
						"Reduce the request payload (e.g. smaller arguments or chunked data).",
					false,
				);
			}
			throw error;
		}

		const type = String(message.type ?? "");
		const isToolCall = type === "tool_call";
		const readinessRoute = readiness ? this.routedTo : null;
		return new Promise<unknown>((resolveRequest, rejectRequest) => {
			// Every way out (answer, timeout, drop, exit, destroy) goes through these, so the abort listener never outlives the request.
			let detachAbort = () => {};
			const resolve = (value: unknown) => {
				detachAbort();
				resolveRequest(value);
			};
			const reject = (reason: Error) => {
				detachAbort();
				rejectRequest(reason);
			};
			const timeoutMs = timeout ?? this.requestTimeout;
			const clearPending = () => {
				this.pendingRequests.delete(id);
				clearTimeout(pending.inactivityTimeout);
				clearTimeout(pending.deadlineTimeout);
			};
			const diagnoseReadiness = (code: string) => {
				if (!readinessRoute) return false;
				// Remove first: a late reply, heartbeat or reconnect cannot revive the probe.
				clearPending();
				this.importForRoute(readinessRoute, diagnosticDeadline, signal, true).then(importing => {
					reject(new ReadinessUnavailableError(importing ? "EDITOR_IMPORTING" : code,
						importing ? `Unity is importing assets during the initial refresh for ${readinessRoute.project} (pid ${readinessRoute.pid}). The sent readiness probe did not answer.` :
							"The sent read-only readiness probe did not answer before its deadline.", readinessRoute, true));
				}, reject);
				return true;
			};
			const onInactivityTimeout = () => {
				if (diagnoseReadiness("RESULT_UNKNOWN")) return;
				clearPending();
				reject(new BridgeRequestError(
					"RESULT_UNKNOWN",
					`Unity sent nothing for ${timeoutMs}ms (no result and no working heartbeat) after this request was sent, so its result is unknown. ` +
						"Check the state it would have changed before sending it again.",
					{ retriable: false, transmitted: true },
				));
			};
			const onDisconnectedBudget = () => {
				clearPending();
				reject(isToolCall
					? new BridgeRequestError(
						"RESULT_UNKNOWN",
						`The Unity bridge dropped after this call was sent and did not come back within ${Math.round(this.disconnectedBudget / 1000)}s, so its result is unknown: it may still complete in Unity. ` +
							"Check the state before re-running it; for work that crosses a compile or domain reload use detach:true and unity_job.",
						{ retriable: false, transmitted: true },
					)
					: new BridgeDisconnectedError(
						`The Unity bridge dropped and did not come back within ${Math.round(this.jobReconnectGrace / 1000)}s. This request only reads state, so it is safe to send again.`,
						true,
						{ code: this.editorExit ? "EDITOR_EXITED" : "RECONNECT_TIMEOUT" },
					));
			};
			const onDeadline = () => {
				if (diagnoseReadiness("DEADLINE_EXCEEDED")) return;
				clearPending();
				reject(new RequestDeadlineError(deadlineMs));
			};
			const params = message.params as Record<string, unknown> | undefined;
			const budget = params?.timeoutMs;
			const pending: PendingRequest = {
				...(isToolCall && message.tool === "run_command" && message.detach !== true && params && !isDetachRequest(params) &&
					typeof budget === "number" && Number.isSafeInteger(budget) && budget > 0 && { commandBudgetMs: budget }),
				resolve,
				reject,
				inactivityTimeout: setTimeout(onInactivityTimeout, timeoutMs),
				deadlineTimeout: setTimeout(onDeadline, Math.max(0, deadlineAt - Date.now())),
				deadlineAt,
				onDeadline,
				resetInactivityTimeout: () => {
					clearTimeout(pending.inactivityTimeout);
					pending.inactivityTimeout = setTimeout(onInactivityTimeout, timeoutMs);
				},
				armDisconnectedBudget: () => {
					clearTimeout(pending.inactivityTimeout);
					pending.inactivityTimeout = setTimeout(onDisconnectedBudget, isToolCall ? this.disconnectedBudget : this.jobReconnectGrace);
				},
				payload,
				// Tool calls are cached/replayed by Unity, and job_status / job_list
				// only read; everything else (ping, cancel, …) is safe to fail.
				resendable: (isToolCall && !readiness) || RESENDABLE_READ_FRAMES.has(type),
				...(readinessRoute && { readinessRoute }),
				tool: isToolCall ? String(message.tool ?? "") : undefined,
				startedAt: Date.now(),
				...(onWorking && { onWorking }),
			};

			this.pendingRequests.set(id, pending);

			if (signal) {
				const onAbort = () => {
					if (this.pendingRequests.get(id) !== pending) return;
					// No longer pending: never re-sent after a reconnect, and a late answer or heartbeat is ignored.
					clearPending();
					reject(clientCanceledError(true, isToolCall));
					if (isToolCall) this.cancelAbandoned(id);
				};
				signal.addEventListener("abort", onAbort, { once: true });
				detachAbort = () => signal.removeEventListener("abort", onAbort);
			}

			this.socket!.write(payload, "utf-8", (err) => {
				// A resendable request stays pending: the drop that broke the write
				// re-sends it after the reconnect.
				if (err && !pending.resendable && this.pendingRequests.get(id) === pending) {
					clearPending();
					reject(new BridgeRequestError(
						"SEND_FAILED",
						`Could not write the request to Unity (${err.message}); it did not reach the editor. Retry it.`,
						{ retriable: true, transmitted: false },
					));
				}
			});
		});
	}

	/**
	 * EDITOR_NOT_RUNNING for a call made while no editor runs for the project:
	 * no port file and the host-side process list has no editor that could be
	 * it. Never while an editor this server was connected to is alive (a
	 * reload), never without the probe (remote host / explicit port), and an
	 * editor whose project is unknown counts as possibly this one.
	 */
	private async editorAbsentError(readiness?: { deadline: number; signal?: AbortSignal }): Promise<BridgeDisconnectedError | null> {
		if (!this.editorPresence) return null;
		const pid = this.connectedEditorPid;
		if (pid !== null && this.pidAliveOrUnknown(pid)) return null;
		try {
			// Scoped, other projects' port files do not make this project's editor present.
			const selection = this.selectEditor();
			if (selection.kind === "selected" || (selection.kind === "ambiguous" && !this.scopeProject)) return null;
		} catch {
			return null;
		}
		const project = this.scopeProject;
		const verdict = readiness ? await readinessObservation(() => this.probePresence(), readiness.deadline, readiness.signal) : await this.probePresence();
		if (!verdict || this.connected || this.scopeProject !== project) return null;
		if (readiness && project && this.connectedAtMs === null && verdict.verdict === "present" && verdict.candidates.length === 1) {
			const editor = verdict.candidates[0]!;
			if (editor.project) {
				const importing = hasActiveInitialImport(editor, verdict.others);
				return new BridgeDisconnectedError(
					importing ? `Unity is importing assets during the initial AssetDatabase refresh for ${project} (pid ${editor.pid}). Nothing was sent.` :
						`Unity is running for ${project} (pid ${editor.pid}) but its bridge has not connected. Nothing was sent.`,
					true, { code: importing ? "EDITOR_IMPORTING" : "EDITOR_STARTING", routedTo: { project, pid: editor.pid, port: null }, hint: READINESS_RETRY_HINT },
				);
			}
		}
		if (verdict.verdict !== "absent") return null;
		return new BridgeDisconnectedError(editorNotRunningMessage(this.scopeProject, verdict.others), true, { code: "EDITOR_NOT_RUNNING" });
	}

	private async importForRoute(route: RoutedTo, deadline: number, signal: AbortSignal | undefined, transmitted: boolean): Promise<boolean> {
		if (!this.editorPresence || !route.project || !route.pid) return false;
		const verdict = await readinessObservation(() => this.probePresence(), deadline, signal, transmitted);
		if (!verdict || verdict.verdict !== "present" || verdict.candidates.length !== 1) return false;
		const editor = verdict.candidates[0]!;
		return editor.pid === route.pid && !!editor.project && sameProjectFolder(editor.project, route.project) && hasActiveInitialImport(editor, verdict.others);
	}

	private async probePresence(): Promise<ReturnType<typeof presenceVerdict> | null> {
		if (!this.editorPresence) return null;
		try {
			const verdict = presenceVerdict(await this.editorPresence(), this.scopeProject);
			this.lastPresence = { verdict: verdict.verdict, at: Date.now() };
			return verdict;
		} catch {
			return null;
		}
	}

	/**
	 * A NOT_CONNECTED timeout of a server that never reached this editor: starting, or gone after all.
	 * An AMBIGUOUS_EDITOR of a call that waited while a binding arrived (a workspace root mid-handshake,
	 * that editor then refused): EDITOR_NOT_RUNNING when no editor of the bound project runs, as for a
	 * call made after the binding (editorAbsentError).
	 */
	private async refineConnectError(err: unknown): Promise<unknown> {
		if (err instanceof BridgeDisconnectedError && err.code === "AMBIGUOUS_EDITOR") return (await this.editorAbsentError()) ?? err;
		if (!(err instanceof BridgeDisconnectedError) || err.code !== "NOT_CONNECTED" || !this.editorPresence) return err;
		const verdict = await this.probePresence();
		if (!verdict) return err;
		if (verdict.verdict === "absent") {
			return new BridgeDisconnectedError(editorNotRunningMessage(this.scopeProject, verdict.others), true, { code: "EDITOR_NOT_RUNNING" });
		}
		if (verdict.verdict !== "present" || this.connectedAtMs !== null) return err;
		const pids = verdict.candidates.map((e) => e.pid).join(", ");
		return new BridgeDisconnectedError(
			`Unity${pids ? ` (pid ${pids})` : ""} is running${this.scopeProject ? ` for ${this.scopeProject}` : ""} but its unity-mcp bridge did not come up in time: it may still be loading or importing, in Safe Mode, ` +
				"blocked by a startup dialog, or the project lacks the unity-mcp package. Nothing was sent. unity_get_status diagnoses which.",
			true,
			{ code: "EDITOR_STARTING" },
		);
	}

	/**
	 * Convenience: call a Unity tool by name.
	 *
	 * A cold editor refuses main-thread tools with EDITOR_BUSY/settling while it
	 * is still importing (plugin 0.8+). That is a truthful, retryable answer, so
	 * readiness probes surface it at once. For other calls the bridge retries it here with backoff (up to `settleRetryMs`, default
	 * 2 minutes) instead of surfacing it — the agent just sees a slower call.
	 *
	 * `signal` cancels it (see send): a retry wait ends at once, nothing more is
	 * sent. A detached call is only canceled while its submission is
	 * unanswered — once the jobId is back the job is the caller's to cancel.
	 */
	async callTool(
		tool: string,
		params: Record<string, unknown> = {},
		options: { settleRetryMs?: number; dialogRetryMs?: number; onWorking?: (frame: WorkingFrame) => void; detach?: boolean; signal?: AbortSignal } = {},
	): Promise<unknown> {
		const settleWait = options.settleRetryMs ?? DEFAULT_SETTLE_RETRY_MS;
		// A modal dialog is often auto-answered by the plugin's watchdog within
		// a couple of seconds (e.g. "modified externally → Reload"); a short
		// retry window hides that from the agent. A dialog that stays needs the
		// agent (unity_manage_dialog), so the error surfaces after the window.
		const dialogWait = options.dialogRetryMs ?? DEFAULT_DIALOG_RETRY_MS;
		const started = Date.now();
		let delay = 1000;
		let logged = false;
		// The plugin also takes detach inside the params (agents put it there).
		const detached = options.detach === true || isDetachRequest(params);
		for (;;) {
			try {
				const result = await this.send(
					{ type: "tool_call", tool, params, ...(options.detach === true && { detach: true }) },
					undefined,
					true,
					options.onWorking,
					options.signal,
				);
				if (detached) this.noteJobs(result, tool);
				else this.noteHeldJob(result, tool);
				return this.markProjectChange(result);
			} catch (err) {
				const busy = err instanceof UnityToolError && err.code === "EDITOR_BUSY" && err.retryable;
				const settling = busy && err.busyReason === EDITOR_STATES.settling;
				const dialog = busy && err.busyReason === EDITOR_STATES.blockedByDialog;
				const readiness = !detached && settling && isReadinessProbe(tool, params);
				if (readiness) {
					err.data.retryAfterMs = 5000;
					err.data.hint = READINESS_RETRY_HINT;
				}
				const budget = readiness ? 0 : settling ? settleWait : dialog ? dialogWait : 0;
				if (!(settling || dialog) || Date.now() - started + delay > budget) {
					if (err instanceof UnityToolError && this.pendingProjectChange) {
						err.data.projectChanged = { ...this.pendingProjectChange };
						this.pendingProjectChange = null;
					}
					if (err instanceof UnityToolError) this.noteHeldJob(err.data, tool);
					throw err;
				}
				if (!logged) {
					this.log(settling
						? `Unity is still settling after startup — retrying ${tool} until the editor is ready (up to ${Math.round(settleWait / 1000)}s).`
						: `A modal dialog blocks the editor — retrying ${tool} for up to ${Math.round(dialogWait / 1000)}s in case the watchdog answers it.`);
					logged = true;
				}
				// Unity refused this attempt, so an abort here leaves nothing to cancel: the next send() reports it.
				await abortableDelay(delay, options.signal);
				delay = Math.min(delay * 2, 5000);
			}
		}
	}

	/** List available tools from Unity. */
	async listTools(): Promise<unknown> {
		return this.send({ type: "list_tools" });
	}

	/**
	 * Detached-job bookkeeping (plugin 0.10+); answered on the request thread,
	 * never queued behind the job. Status and list wait out a short reload
	 * (jobReconnectGrace) and are re-sent if the socket drops under them: a
	 * detached job survives the reload, so "not connected" is the wrong answer.
	 */
	async jobStatus(jobId: string, options: { signal?: AbortSignal; reconnectWaitMs?: number } = {}): Promise<unknown> {
		// reconnectWaitMs shortens the reload wait (unity_job wait near its timeout), never lengthens it.
		const waitMs = Math.min(options.reconnectWaitMs ?? this.jobReconnectGrace, this.jobReconnectWait());
		const result = await this.send({ type: "job_status", jobId }, undefined, Math.max(0, waitMs), undefined, options.signal);
		this.noteJobs(result);
		return result;
	}

	/** Waits like jobStatus but is never re-sent: a cancel lost in a drop must be reported, not replayed blindly. */
	async jobCancel(jobId: string): Promise<unknown> {
		const result = await this.send({ type: "job_cancel", jobId }, undefined, this.jobReconnectWait());
		this.noteJobs(result);
		return result;
	}

	async jobList(): Promise<unknown> {
		const result = await this.send({ type: "job_list" }, undefined, this.jobReconnectWait());
		this.noteJobs(result);
		return result;
	}

	/**
	 * How long a job query waits for the bridge: jobReconnectGrace, but none
	 * while the last attempt found what waiting does not fix (ambiguous editors,
	 * an editor refused at its welcome): the host-side answer (actionRequired)
	 * comes at once, so unity_job wait stops after its few-second dwell instead
	 * of one reconnect grace per poll.
	 */
	private jobReconnectWait(): number {
		const kind = this.lastFailure?.kind;
		if (!this.connected && (kind === "ambiguous" || kind === "identity" || kind === "missing_project")) return 0;
		return this.jobReconnectGrace;
	}

	/** Outstanding tool calls, oldest first — cancel targets. */
	listPendingToolCalls(): Array<{ id: string; tool: string; elapsedMs: number; lastHeartbeatElapsedMs?: number; progress?: WorkingProgress }> {
		const now = Date.now();
		return [...this.pendingRequests.entries()]
			.filter(([, p]) => p.tool !== undefined)
			.map(([id, p]) => ({
				id,
				tool: p.tool!,
				elapsedMs: now - p.startedAt,
				...(p.lastElapsedMs !== undefined && { lastHeartbeatElapsedMs: p.lastElapsedMs }),
				...(p.lastProgress && { progress: p.lastProgress }),
			}))
			.sort((a, b) => b.elapsedMs - a.elapsedMs);
	}

	/**
	 * Ask Unity to cancel an outstanding tool call. A request still queued for
	 * the main thread is dropped (`canceled`); one already executing gets a
	 * cooperative cancellation (`cancel_requested`) that tools with cooperative
	 * checks (wait_for, batch, execute_menu_item waits, cooperative run_command
	 * code, …) honour at their next check — a tool without one runs to
	 * completion (Unity's main thread cannot be aborted safely).
	 */
	async cancelRequest(targetId: string): Promise<unknown> {
		// Cancel must not wait behind a reconnect grace. With the socket down it
		// fails as NOT_CONNECTED (nothing sent): the target call is re-sent after
		// the reconnect and still runs, so cancel it again once connected.
		const result = await this.send({ type: "cancel", targetId }, undefined, false);
		// Unity dropped it from its queue: should the socket drop before its answer (a domain reload
		// discards the queue), a re-send would run it after all.
		const status = result && typeof result === "object" ? (result as Record<string, unknown>).status : undefined;
		const pending = this.pendingRequests.get(targetId);
		if (status === "canceled" && pending) pending.canceledBeforeRun = true;
		return result;
	}

	/**
	 * A tool call whose MCP request was canceled (it is no longer pending):
	 * the same cancel as unity_cancel. With the socket down — or dying under
	 * the cancel's own write (SEND_FAILED: the write callback fails before the
	 * drop is noticed) — it goes out on the next welcome instead: the call
	 * itself is never re-sent, but a reload may have turned it into a job that
	 * the new domain picks up.
	 */
	private cancelAbandoned(id: string): void {
		this.cancelRequest(id).then(
			(answer) => {
				const status = answer && typeof answer === "object" ? (answer as Record<string, unknown>).status : undefined;
				this.log(`Request ${id} was canceled by the client; Unity answered the cancel with ${String(status ?? "no status")}.`);
			},
			(err: unknown) => {
				if (this.destroyed || this.editorExit) return;
				const unsent = err instanceof BridgeDisconnectedError || (err instanceof BridgeRequestError && !err.transmitted);
				if (!unsent) {
					// Sent, but its answer was lost: Unity has the cancel or never will.
					this.log(`Request ${id} was canceled by the client; the cancel was sent but not answered (${err instanceof Error ? err.message : String(err)}).`);
					return;
				}
				this.deferredCancels.add(id);
				if (this.deferredCancels.size > DEFERRED_CANCELS_MAX) this.deferredCancels.delete(this.deferredCancels.values().next().value as string);
				this.log(`Request ${id} was canceled by the client while the bridge is down; the cancel is sent once it reconnects.`);
			},
		);
	}

	private flushDeferredCancels(): void {
		const ids = [...this.deferredCancels];
		this.deferredCancels.clear();
		for (const id of ids) this.cancelAbandoned(id);
	}

	destroy(): void {
		if (this.destroyed) return;
		const error = new Error("Bridge destroyed");
		this.destroyed = true;
		this.connecting = false;
		this.deferredCancels.clear();
		this.connectionGeneration++;
		this.stopHeartbeat();
		this.stopDemandPoll();
		if (this.reconnectTimer) {
			clearTimeout(this.reconnectTimer);
			this.reconnectTimer = null;
		}
		if (this.handshakeTimer) {
			clearTimeout(this.handshakeTimer);
			this.handshakeTimer = null;
		}
		for (const [, pending] of this.pendingRequests) {
			clearTimeout(pending.inactivityTimeout);
			clearTimeout(pending.deadlineTimeout);
			pending.reject(error);
		}
		this.pendingRequests.clear();
		this.socket?.destroy();
		this.socket = null;
		this.connected = false;
		this.activePort = null;
		if (this.listenerCount("error") > 0) this.emit("error", error);
	}

	private log(msg: string): void {
		process.stderr.write(`[unity-mcp] ${msg}\n`);
	}
}
