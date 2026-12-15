// player-bridge.ts — client for the PlayerBridge inside development Player
// builds (unity-plugin/Runtime/PlayerBridge.cs).
//
// Mirrors Unity's `unity command --runtime <player>` idea: a dev build exposes
// a loopback NDJSON API (logs, runtime status, UI / input / capture built-ins,
// project-defined commands). Discovery works like the editor bridge — each
// player PROCESS writes unity-mcp-player.{productHash}.{pid}.port (JSON:
// port/token/pid/playerId/product/company/…) into the user's temp dir, so two
// copies of one build are listed and addressed separately. Older plugins
// wrote one unity-mcp-player.{productHash}.port per product; those are still
// read (current players mirror that file for older servers; a record seen
// twice is merged by pid + port + token). Tokens never leave this module:
// they are not listed, returned or logged.
//
// A discovery file is only a CANDIDATE. A force-killed player never deletes
// its file, and Windows recycles pids quickly, so "the pid exists" proves
// nothing. verifyPlayers decides per record: live (it answered the
// handshake), unresponsive (connected, no welcome, process alive — paused or
// busy; kept), unreachable (refused, but its process is alive and not proven
// to be someone else; kept), or stale (proven dead: pid gone or reused, a
// newer player took its port, its heartbeat stopped, or the port answers with
// another token). Only proven-dead records are pruned, and only while the
// file still holds the same record (compare-and-delete).
//
// Connections are short-lived: one socket per call (hello → welcome →
// tool_call → response → close). Dev players restart constantly; a persistent
// connection buys nothing here: connect + handshake take about a millisecond
// on loopback. What an ordinary call must never pay is the OS process listing
// (PowerShell / ps, 0.5–0.9 s on Windows) that classifies a record whose
// handshake failed — once per call when a proven-stale record that keeps its
// file matched the selector. Such verdicts are remembered (staleVerdicts), so
// unity_player_command asks the OS only when a call fails or the selection is
// still ambiguous. Every answer carries `timing` (this side's scan / verify /
// connect / handshake / roundtrip, the player's queue / run / frames /
// serialize) so a slow layer shows by name.

import * as child_process from "node:child_process";
import { capturePrivatePlayerReply, PrivatePlayerResponseBudget, PrivatePlayerResponseTooLarge } from "./player-private-capture.js";
import * as fs from "node:fs";
import { createRequire } from "node:module";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import { portFileOwnership } from "./unity-bridge.js";

const serverVersion: string = createRequire(import.meta.url)("../package.json").version;

export interface PlayerPortInfo {
	port: number;
	token?: string;
	pid?: number;
	/** Launch label (-mcpPlayerId / UNITY_MCP_PLAYER_ID), else "player-<pid>". */
	playerId?: string;
	product?: string;
	company?: string;
	version?: string;
	platform?: string;
	unityVersion?: string;
	startedAt?: string;
	protocol?: number;
	/** Protocol 3+: when the OS started the player process (UTC). */
	processStartedAt?: string;
	/** Protocol 3+: the player's executable (diagnostics only — never used to act on a process). */
	executable?: string;
	/** The discovery file this record was read from. */
	file?: string;
	/** Every discovery file that carries this record (its per-process file and the legacy mirror). */
	files?: string[];
	/** Newest modification time of those files; protocol 3+ players touch theirs every 10 s. */
	mtimeMs?: number;
}

export interface PlayerCommandInfo {
	name: string;
	description?: string;
	builtin?: boolean;
	readOnly?: boolean;
}

export interface PlayerWelcome {
	product?: string;
	playerId?: string;
	pid?: number;
	packageVersion?: string;
	buildGuid?: string;
	applicationVersion?: string;
	protocol?: number;
	unityVersion?: string;
	platform?: string;
	commands?: PlayerCommandInfo[];
}

/** Built-ins of protocol-1 players, which do not flag them. */
const LEGACY_BUILTINS = new Set(["player_info", "player_logs"]);

const PER_PROCESS_FILE = /^unity-mcp-player\.[0-9a-f]{8}\.(\d+)\.port$/;
const LEGACY_FILE = /^unity-mcp-player\.[0-9a-f]{8}\.port$/;

/** A protocol-3 player touches its file every 10 s from a background thread; 60 s of silence means it is gone. */
const HEARTBEAT_MAX_AGE_MS = 60_000;
/** Slack between OS and player clocks when comparing process start times. */
const PROCESS_START_TOLERANCE_MS = 2_000;
const LIST_HANDSHAKE_TIMEOUT_MS = 5_000;

function pidAlive(pid?: number): boolean {
	if (!pid) return false;
	try {
		process.kill(pid, 0);
		return true;
	} catch (err) {
		// EPERM: the process exists but belongs to someone else.
		return (err as NodeJS.ErrnoException)?.code === "EPERM";
	}
}

function recordKey(r: Pick<PlayerPortInfo, "pid" | "port" | "token">): string {
	return `${r.pid ?? "?"}:${r.port}:${r.token ?? ""}`;
}

function sameRecord(a: Partial<PlayerPortInfo>, b: Partial<PlayerPortInfo>): boolean {
	return (a.token ?? "") === (b.token ?? "") && Number(a.port) === Number(b.port) &&
		(a.pid === undefined || b.pid === undefined || Number(a.pid) === Number(b.pid));
}

/**
 * Delete a discovery file only while it still holds `record`: a new player can
 * write the same name (a reused pid, the legacy per-product mirror) between
 * the read and the delete. True when the file is gone.
 */
function deleteIfUnchanged(file: string, record: Partial<PlayerPortInfo>): boolean {
	let current: unknown;
	try {
		current = JSON.parse(fs.readFileSync(file, "utf-8"));
	} catch (err) {
		return (err as NodeJS.ErrnoException)?.code === "ENOENT";
	}
	if (!current || typeof current !== "object" || !sameRecord(current as PlayerPortInfo, record)) return false;
	try {
		fs.unlinkSync(file);
		return true;
	} catch (err) {
		return (err as NodeJS.ErrnoException)?.code === "ENOENT"; // raced with another scanner
	}
}

function pruneRecordFiles(record: PlayerPortInfo): boolean {
	const files = record.files ?? (record.file ? [record.file] : []);
	if (files.length === 0) return false;
	let allGone = true;
	for (const f of files) if (!deleteIfUnchanged(f, record)) allGone = false;
	return allGone;
}

export interface ScanOptions {
	/** Directory to scan (default os.tmpdir()). */
	dir?: string;
	isAlive?: (pid: number) => boolean;
	/** Delete discovery files whose pid is dead (default true). */
	prune?: boolean;
	/** Explicit scoped discovery limits directory enumeration; never descends into children. */
	maxEntries?: number;
	/** Whose discovery files are read (default: this process's uid on macOS and Linux; none on Windows, where every file counts). */
	uid?: number;
}

/**
 * Scan %TEMP% for dev-player discovery files whose pid exists (per-process and legacy per-product).
 * On macOS and Linux a file another account owns, or one that is not a regular file, is skipped
 * unread and never pruned, as the editor's port files are (portFileOwnership): players write
 * theirs with mode 0600, and a file planted under a player's name is never adopted.
 */
export function scanPlayerPortFiles(options: ScanOptions = {}): PlayerPortInfo[] {
	const dir = options.dir ?? os.tmpdir();
	const isAlive = options.isAlive ?? pidAlive;
	const prune = options.prune ?? true;
	const uid = options.uid ?? (process.platform === "win32" ? undefined : process.getuid?.());
	// O_NONBLOCK: a FIFO swapped in after the lstat must not block the open.
	const openFlags = fs.constants.O_RDONLY | (fs.constants.O_NOFOLLOW ?? 0) | (process.platform === "win32" ? 0 : (fs.constants.O_NONBLOCK ?? 0));
	const results: PlayerPortInfo[] = [];
	const byKey = new Map<string, PlayerPortInfo>();
	let names: string[];
	try {
		if (options.maxEntries === undefined) names = fs.readdirSync(dir);
		else {
			names = [];
			const entries = fs.opendirSync(dir);
			try {
				for (let entry; (entry = entries.readSync()) !== null;) {
					if (names.length >= options.maxEntries) throw new PlayerDiscoveryError("Discovery directory exceeds the entry budget.");
					names.push(entry.name);
				}
			} finally { entries.closeSync(); }
		}
	} catch (err) {
		if (options.maxEntries !== undefined) throw new PlayerDiscoveryError("Discovery directory is unreadable or exceeds the entry budget.");
		return results; // tmpdir unreadable
	}
	let adverts = 0;
	for (const name of names) {
		const perProcess = PER_PROCESS_FILE.exec(name);
		if (!perProcess && !LEGACY_FILE.test(name)) continue;
		if (options.maxEntries !== undefined && ++adverts > 128) throw new PlayerDiscoveryError("Discovery directory exceeds the advert budget.");
		const full = path.join(dir, name);
		let info: PlayerPortInfo;
		let mtimeMs: number | undefined;
		try {
			const stat = fs.lstatSync(full);
			if (portFileOwnership(stat, uid).kind !== "own") continue; // another account's file, or a link / FIFO
			if (!stat.isFile() || stat.isSymbolicLink() || stat.size > 64 * 1024) continue;
			const fd = fs.openSync(full, openFlags);
			try {
				const opened = fs.fstatSync(fd);
				if (portFileOwnership(opened, uid).kind !== "own") continue;
				if (!opened.isFile() || opened.size > 64 * 1024 || opened.ino !== stat.ino || opened.dev !== stat.dev) continue;
				const bytes = Buffer.alloc(64 * 1024 + 1);
				const count = fs.readSync(fd, bytes, 0, bytes.length, 0);
				if (count > 64 * 1024) continue;
				info = JSON.parse(bytes.toString("utf-8", 0, count)) as PlayerPortInfo;
				mtimeMs = opened.mtimeMs;
			} finally { fs.closeSync(fd); }
		} catch {
			continue; // unreadable / malformed — never delete what we cannot read
		}
		if (!info || typeof info !== "object") continue;
		const pid = Number(info.pid ?? perProcess?.[1]);
		if (!Number.isInteger(pid) || pid <= 0) continue;
		// A player that quit uncleanly leaves its file behind — require a live pid, and drop the leftover.
		if (!isAlive(pid)) {
			if (prune) deleteIfUnchanged(full, info);
			continue;
		}
		const port = Number(info.port);
		if (!Number.isInteger(port) || port <= 0 || port >= 65536) continue;
		const key = recordKey({ pid, port, token: info.token });
		const seen = byKey.get(key);
		if (seen) {
			seen.files!.push(full);
			if (mtimeMs !== undefined) seen.mtimeMs = Math.max(seen.mtimeMs ?? 0, mtimeMs);
			continue;
		}
		const record: PlayerPortInfo = { ...info, pid, port, playerId: info.playerId || `player-${pid}`, file: full, files: [full], ...(mtimeMs !== undefined && { mtimeMs }) };
		byKey.set(key, record);
		results.push(record);
	}
	return results.sort((a, b) => (a.product ?? "").localeCompare(b.product ?? "") || (a.pid ?? 0) - (b.pid ?? 0));
}

/** Caller-selected private TEMP directories, scoped to this call; no recursive or persistent discovery. */
export class PlayerDiscoveryError extends Error {}

/** macOS names its temp folders through the root-owned links /var and /tmp: the directory behind them (/private/…) is the one checked and scanned. */
export function behindSystemLink(directory: string, platform: NodeJS.Platform = process.platform): string {
	return platform === "darwin" && /^\/(?:var|tmp)(?:\/|$)/.test(directory) ? `/private${directory}` : directory;
}

export function discoverPlayerPortFiles(directories?: unknown, options: Pick<ScanOptions, "prune" | "maxEntries"> = {}): PlayerPortInfo[] {
	if (directories === undefined) return scanPlayerPortFiles(options);
	if (!Array.isArray(directories) || directories.length < 1 || directories.length > 8)
		throw new PlayerDiscoveryError("discoveryDirectories must contain 1–8 explicit absolute directories.");
	// Validate every root before reading any advert (tokens remain internal to this module).
	const roots = new Set<string>();
	for (const directory of directories) {
		if (typeof directory !== "string" || directory.length > 4096 || directory.includes("\0") || !path.isAbsolute(directory))
			throw new PlayerDiscoveryError("Each discovery directory must be an explicit absolute path.");
		const resolved = behindSystemLink(path.resolve(directory));
		if (resolved === path.parse(resolved).root) throw new PlayerDiscoveryError("A filesystem root is not a scoped discovery directory.");
		try {
			for (let node = resolved;; node = path.dirname(node)) {
				const stat = fs.lstatSync(node);
				if (!stat.isDirectory() || stat.isSymbolicLink()) throw new Error("not an ordinary directory");
				if (node === path.dirname(node)) break;
			}
		} catch { throw new PlayerDiscoveryError("Discovery directories and their ancestors must exist without symlinks or junctions."); }
		roots.add(resolved);
	}
	const merged = new Map<string, PlayerPortInfo>();
	for (const dir of roots) {
		for (const record of scanPlayerPortFiles({ dir, maxEntries: 4096, prune: options.prune })) {
			const key = recordKey(record);
			const prior = merged.get(key);
			if (!prior) merged.set(key, record);
			else {
				prior.files = [...new Set([...(prior.files ?? []), ...(record.files ?? [])])];
				prior.mtimeMs = Math.max(prior.mtimeMs ?? 0, record.mtimeMs ?? 0);
			}
		}
	}
	return [...merged.values()];
}

function discoveryFailure(err: PlayerDiscoveryError): Record<string, unknown> {
	return { success: false, code: "INVALID_PLAYER_DISCOVERY_DIRECTORY", error: err.message, transmitted: false,
		discovery: { serverVersion, supportsExplicitDirectories: true, source: "rejected" } };
}

// ─── Process identity (is this pid still the player that wrote the file?) ───

export interface ProcessIdentity {
	/** When the OS started the process (epoch ms). */
	createdAtMs?: number;
	executable?: string;
}

function execFileText(file: string, args: string[], timeoutMs: number, env?: NodeJS.ProcessEnv): Promise<string> {
	return new Promise((resolve, reject) => {
		child_process.execFile(file, args, { encoding: "utf8", timeout: timeoutMs, windowsHide: true, maxBuffer: 4 * 1024 * 1024, ...(env && { env }) }, (err, stdout) => {
			// ps exits 1 when one of the pids does not exist; its output is still valid.
			if (err && !((err as { code?: unknown }).code === 1 && file === "ps")) reject(err);
			else resolve(stdout);
		});
	});
}

/**
 * Start time (and executable) of each pid, from the OS. A pid missing from the
 * map is not running; null means the OS could not be asked — then nothing may
 * be concluded. Windows uses CIM (CreationDate stays readable for elevated
 * processes, where Get-Process StartTime is access-denied).
 */
export async function queryProcessIdentities(pids: number[]): Promise<Map<number, ProcessIdentity> | null> {
	const wanted = [...new Set(pids.filter((p) => Number.isInteger(p) && p > 0))];
	const found = new Map<number, ProcessIdentity>();
	if (wanted.length === 0) return found;
	try {
		if (process.platform === "win32") {
			const filter = wanted.map((p) => `ProcessId=${p}`).join(" OR ");
			const script = "$ErrorActionPreference='Stop'; " +
				`$rows = @(Get-CimInstance Win32_Process -Filter '${filter}' | ForEach-Object { [pscustomobject]@{ pid = [int]$_.ProcessId; created = $(if ($_.CreationDate) { $_.CreationDate.ToUniversalTime().ToString('o') } else { $null }); exe = $_.ExecutablePath } }); ` +
				"ConvertTo-Json -Compress -InputObject $rows";
			const out = (await execFileText("powershell.exe", [
				"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
				"-EncodedCommand", Buffer.from(script, "utf16le").toString("base64"),
			], 10_000)).trim();
			if (out === "") return found;
			const parsed = JSON.parse(out) as unknown;
			for (const row of Array.isArray(parsed) ? parsed : [parsed]) {
				if (!row || typeof row !== "object") continue;
				const r = row as { pid?: unknown; created?: unknown; exe?: unknown };
				if (typeof r.pid !== "number") continue;
				const created = typeof r.created === "string" ? Date.parse(r.created) : Number.NaN;
				found.set(r.pid, { ...(Number.isFinite(created) && { createdAtMs: created }), ...(typeof r.exe === "string" && r.exe && { executable: r.exe }) });
			}
			return found;
		}
		// macOS ps answers nothing at all when one pid is above its limit (99999); no such process can run.
		const askable = process.platform === "darwin" ? wanted.filter((p) => p <= 99_999) : wanted;
		if (askable.length === 0) return found;
		// lstart is local time with 1 s resolution, e.g. "Mon Oct 27 10:00:00 2026".
		// Older procps treats everything after the first '=' as the heading of a single column.
		const out = await execFileText("ps", ["-o", "pid=", "-o", "lstart=", "-o", "comm=", "-p", askable.join(",")], 10_000, { ...process.env, LC_ALL: "C" });
		for (const line of out.split("\n")) {
			const m = /^\s*(\d+)\s+(\w{3}\s+\w{3}\s+\d+\s+[\d:]+\s+\d{4})\s*(.*)$/.exec(line);
			if (!m) continue;
			const created = Date.parse(m[2]);
			found.set(Number(m[1]), { ...(Number.isFinite(created) && { createdAtMs: created }), ...(m[3].trim() && { executable: m[3].trim() }) });
		}
		return found;
	} catch {
		return null;
	}
}

/**
 * Why `identity` proves the pid now belongs to another process, or null. A
 * pid can only be reused after the original process exited, which was after
 * its bridge started — so the proof is an OS start time later than the
 * record's startedAt (later than its processStartedAt when startedAt is
 * missing). An OS start time equal to the player's own processStartedAt is
 * that player, whatever startedAt says (a clock step between the two). A
 * processStartedAt that matches neither is not trusted on its own: a runtime
 * can report a default or time-zone-shifted value.
 */
export function provesPidReuse(record: PlayerPortInfo, identity: ProcessIdentity | undefined): string | null {
	const created = identity?.createdAtMs;
	if (created === undefined || !Number.isFinite(created)) return null;
	const owner = identity?.executable ? ` (${path.basename(identity.executable)})` : "";
	const at = new Date(created).toISOString();
	const processStarted = record.processStartedAt ? Date.parse(record.processStartedAt) : Number.NaN;
	if (Number.isFinite(processStarted) && Math.abs(created - processStarted) <= PROCESS_START_TOLERANCE_MS) return null;
	const bridgeStarted = record.startedAt ? Date.parse(record.startedAt) : Number.NaN;
	if (Number.isFinite(bridgeStarted)) {
		if (created <= bridgeStarted + PROCESS_START_TOLERANCE_MS) return null;
		return Number.isFinite(processStarted)
			? `pid ${record.pid} now belongs to a process started ${at}${owner}, not the player started ${record.processStartedAt}`
			: `pid ${record.pid} now belongs to a process started ${at}${owner}, after this player's bridge started (${record.startedAt})`;
	}
	return Number.isFinite(processStarted) && created > processStarted + PROCESS_START_TOLERANCE_MS
		? `pid ${record.pid} now belongs to a process started ${at}${owner}, not the player started ${record.processStartedAt}`
		: null;
}

// ─── Selection ───────────────────────────────────────────────

export interface PlayerSelector {
	product?: string;
	pid?: number;
	playerId?: string;
}

export interface PlayerCandidate {
	playerId: string | null;
	pid: number | null;
	port: number;
	product: string | null;
	/** Set when the candidate was verified (live | unresponsive | unreachable). */
	state?: PlayerState;
}

export type PlayerSelectionCode = "NO_PLAYERS" | "PLAYER_NOT_FOUND" | "AMBIGUOUS_PLAYER";

export class PlayerSelectionError extends Error {
	constructor(
		readonly code: PlayerSelectionCode,
		message: string,
		readonly candidates: PlayerCandidate[],
	) {
		super(message);
		this.name = "PlayerSelectionError";
	}
}

export function describeCandidate(p: PlayerPortInfo): PlayerCandidate {
	return { playerId: p.playerId ?? null, pid: p.pid ?? null, port: p.port, product: p.product ?? null };
}

function summarize(players: PlayerPortInfo[]): string {
	return players.map((p) => `${p.product ?? "?"} (pid ${p.pid ?? "?"}, playerId ${p.playerId ?? "?"}, port ${p.port})`).join("; ");
}

const NO_PLAYERS_MESSAGE =
	"No running development player with the UnityMCP PlayerBridge found. " +
	"Make a Development Build with the unity-mcp package (the bridge auto-starts in dev builds) and launch it.";

/** Records matching every given criterion; throws NO_PLAYERS / PLAYER_NOT_FOUND. `running` is what the error lists. */
function matchPlayers(players: PlayerPortInfo[], sel: PlayerSelector, running: PlayerPortInfo[] = players): { matches: PlayerPortInfo[]; criteria: string[] } {
	if (players.length === 0) throw new PlayerSelectionError("NO_PLAYERS", NO_PLAYERS_MESSAGE, []);
	let matches = players;
	const criteria: string[] = [];
	if (sel.pid !== undefined) {
		matches = matches.filter((p) => p.pid === sel.pid);
		criteria.push(`pid ${sel.pid}`);
	}
	if (sel.playerId) {
		const wanted = sel.playerId.toLowerCase();
		matches = matches.filter((p) => p.playerId?.toLowerCase() === wanted);
		criteria.push(`playerId "${sel.playerId}"`);
	}
	if (sel.product) {
		const wanted = sel.product.toLowerCase();
		matches = matches.filter((p) => p.product?.toLowerCase() === wanted);
		criteria.push(`product "${sel.product}"`);
	}
	if (matches.length === 0) {
		throw new PlayerSelectionError(
			"PLAYER_NOT_FOUND",
			`No running player matches ${criteria.join(" + ")}. Running: ${summarize(running) || "none"}`,
			running.map(describeCandidate),
		);
	}
	return { matches, criteria };
}

function ambiguous(matches: PlayerPortInfo[], criteria: string[], candidates: PlayerCandidate[] = matches.map(describeCandidate)): PlayerSelectionError {
	return new PlayerSelectionError(
		"AMBIGUOUS_PLAYER",
		`Multiple dev players ${criteria.length > 0 ? `match ${criteria.join(" + ")}` : "are running"} (${matches.length}) — pass pid or playerId (see unity_list_players). Candidates: ${summarize(matches)}`,
		candidates,
	);
}

/**
 * Select the target player. pid / playerId / product narrow the running
 * players together; exactly one must remain. Several matches are never
 * resolved silently (two copies of one build share their product name):
 * AMBIGUOUS_PLAYER lists the candidates. A plain string is a product (the
 * original signature).
 */
export function selectPlayer(players: PlayerPortInfo[], selector?: string | PlayerSelector): PlayerPortInfo {
	const sel: PlayerSelector = typeof selector === "string" ? { product: selector } : (selector ?? {});
	const { matches, criteria } = matchPlayers(players, sel);
	if (matches.length > 1) throw ambiguous(matches, criteria);
	return matches[0];
}

// ─── Protocol ────────────────────────────────────────────────

/** Where one callPlayer spent its time (ms): socket connect, hello → welcome, tool_call sent → answer parsed. */
export interface PlayerCallTiming {
	connectMs: number;
	handshakeMs: number;
	roundtripMs?: number;
}

interface PlayerCallResult {
	welcome: PlayerWelcome;
	result?: unknown;
	error?: string;
	/** Machine-readable code of a failed command (protocol 2+). */
	errorCode?: string;
	/** Further fields of a failed command's frame (exceptionType, hResult, ioError, stackTrace, exceptionChain, hint, …). */
	errorDetails?: Record<string, unknown>;
	timing?: PlayerCallTiming;
	/** The player's own `timing` of the command (queue, run, frames, serialize); absent from older builds. */
	playerTiming?: Record<string, number>;
}

/** Fields of an error frame other than the protocol's own (id, type, error, code, timing). */
export function errorFrameDetails(msg: Record<string, unknown>): Record<string, unknown> | undefined {
	const { id: _id, type: _type, error: _error, code: _code, timing: _timing, ...details } = msg;
	return Object.keys(details).length > 0 ? details : undefined;
}

const roundMs = (ms: number): number => Math.round(ms * 10) / 10;

/** A frame's `timing`, kept to a bounded set of finite numbers (it is passed on to the caller as is). */
export function playerTimingOf(raw: unknown): Record<string, number> | undefined {
	if (!raw || typeof raw !== "object" || Array.isArray(raw)) return undefined;
	const out: Record<string, number> = {};
	for (const [key, value] of Object.entries(raw as Record<string, unknown>).slice(0, 16)) {
		if (typeof value === "number" && Number.isFinite(value) && /^[A-Za-z]{1,32}$/.test(key)) out[key] = value;
	}
	return Object.keys(out).length > 0 ? out : undefined;
}

/** refused = nothing listens; closed = the listener hung up (before the welcome: it rejected the token). */
export type PlayerCallFailure = "refused" | "closed" | "timeout" | "error";

/**
 * A failed player call. commandSent tells whether the tool_call left this process: then its outcome is unknown.
 * timing: how far the call got (the phase it failed in runs until the failure).
 */
export class PlayerCallError extends Error {
	constructor(message: string, readonly kind: PlayerCallFailure, readonly commandSent: boolean, readonly timing?: PlayerCallTiming) {
		super(message);
		this.name = "PlayerCallError";
	}
}

/**
 * Open a connection, handshake, optionally invoke one command, and close.
 * Pass tool=null to just retrieve the welcome (command discovery). Failures
 * reject with a PlayerCallError (kind + whether the command was sent).
 * handshakeTimeoutMs bounds the wait for the welcome alone (default: all of
 * timeoutMs, which the handshake and the command share).
 */
export function callPlayer(
	info: PlayerPortInfo,
	tool: string | null,
	params: Record<string, unknown> = {},
	timeoutMs = 30_000,
	handshakeTimeoutMs = timeoutMs,
	privateBudget?: PrivatePlayerResponseBudget,
	signal?: AbortSignal,
): Promise<PlayerCallResult> {
	return new Promise((resolve, reject) => {
		const socket = new net.Socket();
		// Every frame goes out in one write and waits for its answer: Nagle would only delay it.
		socket.setNoDelay(true);
		let buffer = "";
		let welcome: PlayerWelcome | null = null;
		let sent = false;
		let settled = false;
		const startedAt = performance.now();
		let connectedAt = startedAt;
		let welcomedAt = startedAt;
		let sentAt = startedAt;
		const timing = (answeredAt?: number): PlayerCallTiming => ({
			connectMs: roundMs(connectedAt - startedAt),
			handshakeMs: roundMs(welcomedAt - connectedAt),
			...(answeredAt !== undefined && { roundtripMs: roundMs(answeredAt - sentAt) }),
		});

		const finish = (fn: () => void) => {
			if (settled) return;
			settled = true;
			clearTimeout(timer);
			signal?.removeEventListener("abort", onAbort);
			socket.destroy();
			fn();
		};
		let connected = false;
		// Up to a failure: the phase it happened in counts until now.
		const partial = (): PlayerCallTiming => {
			const now = performance.now();
			return {
				connectMs: roundMs((connected ? connectedAt : now) - startedAt),
				handshakeMs: connected ? roundMs((welcome ? welcomedAt : now) - connectedAt) : 0,
				...(sent && { roundtripMs: roundMs(now - sentAt) }),
			};
		};
		const fail = (kind: PlayerCallFailure, message: string) => finish(() => reject(new PlayerCallError(message, kind, sent, partial())));

		const handshakeLimitMs = Math.min(handshakeTimeoutMs, timeoutMs);
		const onTimeout = () => {
			fail("timeout", sent
				? `No result within ${timeoutMs}ms after the command was sent (port ${info.port}, pid ${info.pid ?? "?"}); it may still run or have run. ` +
					"The player may not be ticking (an unfocused window with Run In Background off is paused, a minimized one may throttle), or the command waits on frames that never come (raise timeoutMs for long holds)."
				: `The player bridge did not answer the handshake within ${handshakeLimitMs}ms (port ${info.port}, pid ${info.pid ?? "?"}); nothing was sent. ` +
					"The player is paused, hung or loading (players built before protocol 3 answer only while their main loop runs: an unfocused window with Run In Background off is paused).");
		};
		let timer = setTimeout(onTimeout, handshakeLimitMs);
		const onAbort = () => fail("error", sent ? "Player call canceled after dispatch; outcome unknown." : "Player call canceled before dispatch.");
		if (signal?.aborted) { onAbort(); return; }
		signal?.addEventListener("abort", onAbort, { once: true });

		socket.setEncoding("utf-8");
		socket.on("error", (err: NodeJS.ErrnoException) => {
			const code = err.code ?? "";
			if (!sent && welcome === null && code === "ECONNREFUSED") {
				fail("refused", `Could not reach the player bridge on port ${info.port}: ${err.message}. Nothing listens there — the player quit, or its bridge stopped.`);
			} else if (code === "ECONNRESET" || code === "EPIPE") {
				fail("closed", sent
					? `The player bridge connection dropped after the command was sent (port ${info.port}): ${err.message}. The outcome is unknown.`
					: `The player bridge on port ${info.port} dropped the handshake (${err.message}): the process listening there does not hold this record's token.`);
			} else {
				fail("error", `Player bridge connection failed on port ${info.port}: ${err.message}.`);
			}
		});
		socket.on("close", () => {
			fail("closed", sent
				? `The player bridge connection closed after the command was sent (port ${info.port}) — the player may have quit mid-command; the outcome is unknown.`
				: `The player bridge on port ${info.port} closed the connection before the welcome: the process listening there rejected this record's token (another player owns the port now).`);
		});

		socket.on("data", (data: string) => {
			if (settled) return;
			if (privateBudget && !privateBudget.consume(data)) {
				finish(() => reject(new PrivatePlayerResponseTooLarge(sent)));
				return;
			}
			buffer += data;
			let newlineIndex = buffer.indexOf("\n");
			while (newlineIndex >= 0) {
				const line = buffer.slice(0, newlineIndex).trim();
				buffer = buffer.slice(newlineIndex + 1);
				newlineIndex = buffer.indexOf("\n");
				if (!line) continue;

				let msg: Record<string, unknown>;
				try {
					msg = JSON.parse(line) as Record<string, unknown>;
				} catch {
					continue;
				}
				if (msg === null || typeof msg !== "object" || Array.isArray(msg)) continue;

				if (msg.type === "welcome") {
					welcomedAt = performance.now();
					welcome = {
						product: msg.product as string | undefined,
						playerId: msg.playerId as string | undefined,
						...(typeof msg.pid === "number" && { pid: msg.pid }),
						...(typeof msg.packageVersion === "string" && { packageVersion: msg.packageVersion }),
						...(typeof msg.buildGuid === "string" && { buildGuid: msg.buildGuid }),
						...(typeof msg.applicationVersion === "string" && { applicationVersion: msg.applicationVersion }),
						protocol: msg.protocol as number | undefined,
						unityVersion: msg.unityVersion as string | undefined,
						platform: msg.platform as string | undefined,
						commands: msg.commands as PlayerWelcome["commands"],
					};
					if (tool === null) {
						finish(() => resolve({ welcome: welcome!, timing: timing() }));
					} else {
						// timeoutMs lets the player abandon a command it could not start in time
						// instead of running it after the caller gave up.
						socket.write(JSON.stringify({ type: "tool_call", id: "1", tool, params, timeoutMs }) + "\n", "utf-8");
						sent = true;
						sentAt = performance.now();
						if (handshakeLimitMs < timeoutMs) {
							// The rest of timeoutMs is the command's.
							clearTimeout(timer);
							timer = setTimeout(onTimeout, Math.max(0, timeoutMs - (sentAt - startedAt)));
						}
					}
					continue;
				}

				if (msg.id === "1" && welcome) {
					const playerTiming = playerTimingOf(msg.timing);
					const answered = { welcome: welcome!, timing: timing(performance.now()), ...(playerTiming && { playerTiming }) };
					if (msg.error !== undefined) {
						const errorCode = typeof msg.code === "string" ? msg.code : undefined;
						const errorDetails = errorFrameDetails(msg);
						finish(() => resolve({ ...answered, error: String(msg.error), ...(errorCode && { errorCode }), ...(errorDetails && { errorDetails }) }));
					} else {
						finish(() => resolve({ ...answered, result: msg.result }));
					}
				}
			}
		});

		socket.connect(info.port, "127.0.0.1", () => {
			connectedAt = performance.now();
			connected = true;
			socket.write(JSON.stringify({ type: "hello", token: info.token ?? "" }) + "\n", "utf-8");
		});
	});
}

// ─── Verification ────────────────────────────────────────────

export type PlayerState = "live" | "unresponsive" | "unreachable" | "stale";
export type StaleReason = "port_taken_by_newer_player" | "pid_dead" | "pid_reused" | "heartbeat_lost" | "port_owned_by_other_process";

/** Reasons that prove the writer is gone, so its file may go. port_owned_by_other_process only proves its endpoint is. */
const PRUNABLE: ReadonlySet<string> = new Set<StaleReason>(["port_taken_by_newer_player", "pid_dead", "pid_reused", "heartbeat_lost"]);

export interface VerifiedPlayer {
	record: PlayerPortInfo;
	state: PlayerState;
	/** Why the record is not live: a StaleReason, handshake_timeout, endpoint_refused or connection_error. */
	reason?: string;
	detail?: string;
	welcome?: PlayerWelcome;
	/** When this call's handshake succeeded. */
	verifiedAt?: string;
	/** The last successful handshake seen by this server process, for a record that did not answer now. */
	lastVerifiedAt?: string;
	/** Stale only: its discovery files were deleted. */
	pruned?: boolean;
}

export interface VerifyOptions {
	isAlive?: (pid: number) => boolean;
	/** OS process identity lookup (tests inject one); default queryProcessIdentities. */
	identity?: (pids: number[]) => Promise<Map<number, ProcessIdentity> | null>;
	now?: () => number;
	/** Delete the files of proven-stale records (default true). */
	prune?: boolean;
	handshakeTimeoutMs?: number;
	heartbeatMaxAgeMs?: number;
	privateBudget?: PrivatePlayerResponseBudget;
}

/** Last successful handshake per record, for "when was this last seen alive" on records that stop answering. */
const lastVerified = new Map<string, string>();

/**
 * Stale verdicts of records whose files stay (port_owned_by_other_process, a
 * prune that failed), per record. unity_player_command drops such a record
 * without another handshake and OS process listing while the verdict holds:
 * until its file is touched again (its writer is alive after all) or for
 * STALE_VERDICT_TTL_MS. unity_list_players always verifies afresh.
 */
const staleVerdicts = new Map<string, { reason: string; detail?: string; mtimeMs: number; atMs: number }>();
const STALE_VERDICT_TTL_MS = 60_000;
const MAX_STALE_VERDICTS = 256;

/** Remember fresh stale verdicts (pruned records are gone already) and forget those of records that answered. */
function rememberVerdicts(entries: VerifiedPlayer[], nowMs: number): void {
	for (const v of entries) {
		const key = recordKey(v.record);
		// Re-inserted last, so a full map drops its oldest verdicts first.
		staleVerdicts.delete(key);
		if (v.state !== "stale" || v.pruned === true) continue;
		staleVerdicts.set(key, { reason: v.reason ?? "stale", ...(v.detail && { detail: v.detail }), mtimeMs: v.record.mtimeMs ?? 0, atMs: nowMs });
		if (staleVerdicts.size > MAX_STALE_VERDICTS) staleVerdicts.delete(staleVerdicts.keys().next().value!);
	}
}

/** The remembered stale verdict of `record`, or null when there is none or it no longer holds. */
function rememberedStale(record: PlayerPortInfo, nowMs: number): VerifiedPlayer | null {
	const key = recordKey(record);
	const v = staleVerdicts.get(key);
	if (!v) return null;
	if (nowMs - v.atMs > STALE_VERDICT_TTL_MS || (record.mtimeMs ?? 0) > v.mtimeMs) {
		staleVerdicts.delete(key);
		return null;
	}
	return { record, state: "stale", reason: v.reason, ...(v.detail && { detail: v.detail }) };
}

function recency(r: PlayerPortInfo): number {
	const started = r.startedAt ? Date.parse(r.startedAt) : Number.NaN;
	return Number.isFinite(started) ? started : (r.mtimeMs ?? 0);
}

/**
 * Split records into the newest per port and the ones it superseded. A port
 * has one listener, and a player binds it only after the previous owner let
 * go, so every older record on a port is stale by construction — and its
 * token must never be sent (it would reach the newer player as a bad
 * handshake).
 */
export function newestPerPort(records: PlayerPortInfo[]): { current: PlayerPortInfo[]; superseded: Map<PlayerPortInfo, PlayerPortInfo> } {
	const byPort = new Map<number, PlayerPortInfo[]>();
	for (const r of records) byPort.set(r.port, [...(byPort.get(r.port) ?? []), r]);
	const current: PlayerPortInfo[] = [];
	const superseded = new Map<PlayerPortInfo, PlayerPortInfo>();
	for (const group of byPort.values()) {
		group.sort((a, b) => recency(b) - recency(a) || (b.mtimeMs ?? 0) - (a.mtimeMs ?? 0) || (b.pid ?? 0) - (a.pid ?? 0));
		current.push(group[0]);
		for (const older of group.slice(1)) superseded.set(older, group[0]);
	}
	return { current, superseded };
}

function supersededEntry(record: PlayerPortInfo, newer: PlayerPortInfo): VerifiedPlayer {
	return {
		record,
		state: "stale",
		reason: "port_taken_by_newer_player",
		detail: `port ${record.port} was taken by a newer player (pid ${newer.pid ?? "?"}, started ${newer.startedAt ?? "?"})`,
	};
}

/** Classify records whose handshake failed (state/reason/detail are filled in place). */
async function settleFailures(entries: Array<{ v: VerifiedPlayer; error: PlayerCallError }>, options: VerifyOptions): Promise<void> {
	const isAlive = options.isAlive ?? pidAlive;
	const now = options.now?.() ?? Date.now();
	const maxAge = options.heartbeatMaxAgeMs ?? HEARTBEAT_MAX_AGE_MS;
	const undecided: Array<{ v: VerifiedPlayer; error: PlayerCallError }> = [];
	for (const e of entries) {
		const { v, error } = e;
		const r = v.record;
		if (r.pid !== undefined && !isAlive(r.pid)) {
			Object.assign(v, { state: "stale", reason: "pid_dead", detail: `pid ${r.pid} is no longer running` });
		} else if (error.kind !== "timeout" && (r.protocol ?? 0) >= 3 && r.mtimeMs !== undefined && now - r.mtimeMs > maxAge) {
			// Not for a timeout: a player frozen in a debugger stops its heartbeat and its handshake alike.
			Object.assign(v, {
				state: "stale",
				reason: "heartbeat_lost",
				detail: `its discovery file was last touched ${Math.round((now - r.mtimeMs) / 1000)} s ago; a running player touches it every 10 s`,
			});
		} else {
			undecided.push(e);
		}
	}
	if (undecided.length === 0) return;
	const pids = undecided.map((e) => e.v.record.pid).filter((p): p is number => p !== undefined);
	const identities = await (options.identity ?? queryProcessIdentities)(pids).catch(() => null);
	for (const { v, error } of undecided) {
		const reused = identities && v.record.pid !== undefined ? provesPidReuse(v.record, identities.get(v.record.pid)) : null;
		if (reused) {
			Object.assign(v, { state: "stale", reason: "pid_reused", detail: reused });
		} else if (error.kind === "timeout") {
			// Connected but no welcome while its process lives: a paused or busy player. Never stale.
			Object.assign(v, { state: "unresponsive", reason: "handshake_timeout", detail: error.message });
		} else if (error.kind === "closed") {
			Object.assign(v, { state: "stale", reason: "port_owned_by_other_process", detail: error.message });
		} else {
			// Refused while the pid is alive and not proven to be someone else: a
			// wedged or backlogged bridge looks exactly like this. Keep it.
			Object.assign(v, {
				state: "unreachable",
				reason: error.kind === "refused" ? "endpoint_refused" : "connection_error",
				detail: `${error.message}${identities ? "" : " (process identity unavailable, so the record is kept)"}`,
			});
		}
	}
}

function finishVerification(entries: VerifiedPlayer[], options: VerifyOptions): void {
	const prune = options.prune ?? true;
	for (const v of entries) {
		const key = recordKey(v.record);
		if (v.state === "live") {
			lastVerified.set(key, v.verifiedAt!);
			continue;
		}
		const last = lastVerified.get(key);
		if (last) v.lastVerifiedAt = last;
		if (v.state === "stale") {
			v.pruned = prune && PRUNABLE.has(v.reason ?? "") ? pruneRecordFiles(v.record) : false;
			if (v.pruned) lastVerified.delete(key);
		}
	}
}

function asCallError(err: unknown): PlayerCallError {
	return err instanceof PlayerCallError ? err : new PlayerCallError(err instanceof Error ? err.message : String(err), "error", false);
}

/**
 * Verify discovery records: handshake only the newest record per port (older
 * ones are stale without a connection), then classify every failure. Proven
 * stale records are pruned (compare-and-delete); unresponsive and unreachable
 * ones keep their files. Returned in input order.
 */
export async function verifyPlayers(records: PlayerPortInfo[], options: VerifyOptions = {}): Promise<VerifiedPlayer[]> {
	const { current, superseded } = newestPerPort(records);
	const timeout = options.handshakeTimeoutMs ?? LIST_HANDSHAKE_TIMEOUT_MS;
	const failures: Array<{ v: VerifiedPlayer; error: PlayerCallError }> = [];
	let privateFailure: PrivatePlayerResponseTooLarge | undefined;
	const probed = await Promise.all(current.map(async (record): Promise<VerifiedPlayer> => {
		try {
			const { welcome } = await callPlayer(record, null, {}, timeout, timeout, options.privateBudget);
			return { record, state: "live", welcome, verifiedAt: new Date(options.now?.() ?? Date.now()).toISOString() };
		} catch (err) {
			const v: VerifiedPlayer = { record, state: "unreachable" };
			if (err instanceof PrivatePlayerResponseTooLarge) {
				// Keep the capture slot until every outstanding discovery handshake has closed.
				privateFailure = err;
				return v;
			}
			failures.push({ v, error: asCallError(err) });
			return v;
		}
	}));
	if (privateFailure) throw privateFailure;
	await settleFailures(failures, options);
	const byRecord = new Map<PlayerPortInfo, VerifiedPlayer>(probed.map((v) => [v.record, v]));
	for (const [older, newer] of superseded) byRecord.set(older, supersededEntry(older, newer));
	const out = records.map((r) => byRecord.get(r)!);
	finishVerification(out, options);
	rememberVerdicts(out, options.now?.() ?? Date.now());
	return out;
}

// ─── Tool logic (unity_list_players / unity_player_command) ───

export interface PlayerToolOptions {
	signal?: AbortSignal;
	discoveryDirectories?: unknown;
	scan?: () => PlayerPortInfo[];
	/** Base directory for a relative player_capture outputPath (default UNITY_PROJECT_PATH, else cwd). */
	baseDir?: string;
	verify?: VerifyOptions;
}

function isBuiltin(c: PlayerCommandInfo): boolean {
	return c.builtin === true || (c.builtin === undefined && LEGACY_BUILTINS.has(c.name));
}

function staleView(v: VerifiedPlayer): Record<string, unknown> {
	const r = v.record;
	return {
		playerId: r.playerId ?? null,
		pid: r.pid ?? null,
		port: r.port,
		product: r.product ?? null,
		startedAt: r.startedAt ?? null,
		reason: v.reason,
		...(v.detail && { detail: v.detail }),
		...(v.lastVerifiedAt && { lastVerifiedAt: v.lastVerifiedAt }),
		pruned: v.pruned === true,
	};
}

/** List dev players: identity (playerId, pid, port, product), verification state and the commands each exposes. */
export async function listPlayers(options: PlayerToolOptions = {}): Promise<unknown> {
	let records: PlayerPortInfo[];
	try { records = (options.scan ?? (() => discoverPlayerPortFiles(options.discoveryDirectories)))(); }
	catch (err) { if (err instanceof PlayerDiscoveryError) return discoveryFailure(err); throw err; }
	const discovery = {
		serverVersion,
		supportsExplicitDirectories: true,
		source: options.discoveryDirectories === undefined ? "serverTemp" : "explicit",
		...(Array.isArray(options.discoveryDirectories) && { requestedDirectoryCount: options.discoveryDirectories.length }),
	};
	if (records.length === 0) {
		return {
			discovery,
			players: [],
			hint: "No running development player with the UnityMCP PlayerBridge found. Make a Development Build with the unity-mcp package installed and launch it — the bridge auto-starts in dev builds (loopback-only, never in release builds). If the player uses a private TEMP, pass its exact directory in discoveryDirectories on both list and command calls.",
		};
	}

	const verified = await verifyPlayers(records, options.verify);
	const results = verified.filter((v) => v.state !== "stale").map((v) => {
		const player = v.record;
		const base = {
			playerId: player.playerId ?? null,
			pid: player.pid ?? null,
			port: player.port,
			product: player.product ?? null,
			company: player.company ?? null,
			version: player.version ?? null,
			startedAt: player.startedAt ?? null,
			processStartedAt: player.processStartedAt ?? null,
		};
		if (v.state !== "live") {
			return { ...base, state: v.state, reason: v.reason, error: v.detail ?? "", ...(v.lastVerifiedAt && { lastVerifiedAt: v.lastVerifiedAt }) };
		}
		const welcome = v.welcome!;
		return {
			...base,
			state: v.state,
			verifiedAt: v.verifiedAt,
			product: welcome.product ?? base.product,
			playerId: welcome.playerId ?? base.playerId,
			platform: welcome.platform ?? player.platform ?? null,
			unityVersion: welcome.unityVersion ?? player.unityVersion ?? null,
			protocol: welcome.protocol ?? 1,
			commands: (welcome.commands ?? []).map((c) => ({ ...c, builtin: isBuiltin(c) })),
		};
	});
	const stale = verified.filter((v) => v.state === "stale");

	// Copies of one build expose the same commands: list them once.
	const firstWithCommands = new Map<string, string>();
	const listed = results.map((r) => {
		if (!("commands" in r)) return r;
		const signature = `${r.product}\u0000${JSON.stringify(r.commands)}`;
		const first = firstWithCommands.get(signature);
		if (first === undefined) {
			firstWithCommands.set(signature, String(r.playerId));
			return r;
		}
		const { commands: _commands, ...rest } = r;
		return { ...rest, commandsSameAs: first };
	});

	let hint: string | undefined;
	const pruned = stale.filter((v) => v.pruned).length;
	if (results.length === 0) {
		hint = `No running development player answered: ${stale.length} stale discovery record${stale.length === 1 ? "" : "s"} of players that quit or were replaced (see stalePlayers${pruned > 0 ? `; ${pruned} pruned` : ""}). Launch a Development Build to see it here.`;
	} else if (!results.some((r) => r.state === "live")) {
		hint = `No development player answered the handshake. ${results.length} record${results.length === 1 ? " has" : "s have"} a running process but no working bridge (unresponsive = connected without a welcome: paused, hung or loading; unreachable = connection refused). Commands to them will likely fail: check the game window, or relaunch it.`;
	} else {
		// Same population as AMBIGUOUS_PLAYER: every record that is not proven stale.
		const byProduct = new Map<string, string[]>();
		for (const r of results) byProduct.set(String(r.product), [...(byProduct.get(String(r.product)) ?? []), r.state]);
		const shared = [...byProduct.entries()].filter(([, states]) => states.length > 1).map(([p, states]) => `${p} ×${states.length}: ${states.join(", ")}`);
		if (shared.length > 0) hint = `Several players share a product (${shared.join("; ")}): pass pid or playerId to unity_player_command.`;
	}
	return {
		discovery,
		players: listed,
		...(stale.length > 0 && { stalePlayers: stale.map(staleView) }),
		...(hint && { hint }),
	};
}

export interface PlayerCommandArgs {
	resultPath?: unknown;
	discoveryDirectories?: unknown;
	command: string;
	params?: Record<string, unknown>;
	product?: string;
	pid?: number;
	playerId?: string;
	timeoutMs?: number;
}

function staleResult(stale: VerifiedPlayer[], others: PlayerPortInfo[], ident?: Record<string, unknown>): Record<string, unknown> {
	const first = stale[0];
	const who = `${first.record.product ?? "?"} (pid ${first.record.pid ?? "?"}, playerId ${first.record.playerId ?? "?"}, port ${first.record.port})`;
	return {
		success: false,
		code: "PLAYER_STALE",
		...ident,
		error: `${stale.length === 1 ? `The discovery record of ${who} is` : `All ${stale.length} matching discovery records are`} stale: ${first.detail ?? first.reason}. Nothing was sent. Run unity_list_players for the players that answer.`,
		retryable: false,
		stalePlayers: stale.map(staleView),
		candidates: others.map(describeCandidate),
	};
}

function identOf(player: PlayerPortInfo): Record<string, unknown> {
	return { playerId: player.playerId ?? null, pid: player.pid ?? null, port: player.port, product: player.product ?? null };
}

/** An unresponsive or unreachable target: nothing was sent, so a later retry is safe. */
function notAnswering(v: VerifiedPlayer, ident: Record<string, unknown>, tool: string, fallbackError: string): Record<string, unknown> {
	return {
		success: false,
		code: v.state === "unresponsive" ? "PLAYER_UNRESPONSIVE" : "PLAYER_UNREACHABLE",
		...ident,
		command: tool,
		error: v.detail ?? fallbackError,
		reason: v.reason,
		commandSent: false,
		retryable: true,
		...(v.lastVerifiedAt && { lastVerifiedAt: v.lastVerifiedAt }),
	};
}

/**
 * Built-in player commands newer than the first player bridge (protocol 3): an older development build answers
 * "Unknown player command" for them, which becomes PLAYER_FEATURE_MISSING with a rebuild hint.
 */
export const NEWER_BUILTINS: ReadonlySet<string> = new Set([
	"player_capture_burst", "player_ui_scroll", "player_ui_key", "player_ui_pointer", "player_input_actions",
	"player_inspect", "player_network", "player_network_status", "player_ugui_query", "player_ugui_click",
	"player_world", "player_ui_events", "player_physics_events", "player_capture_offscreen", "player_flight_recorder",
]);

/** A UI path whose last element is a UI Toolkit text input field (TextField, IntegerField, FloatField …). */
const TEXT_FIELD_PATH = /(?:^|[/:])(?:TextField|IntegerField|LongField|FloatField|DoubleField|UnsignedIntegerField|UnsignedLongField|Hash128Field)(?:#[^/]*|\[\d+\])?$/;

/**
 * player_input actions newer than player_input itself: an older development build answers INVALID_ARGS "Unknown
 * action" for them, which becomes PLAYER_FEATURE_MISSING with a rebuild hint.
 */
export const NEWER_INPUT_ACTIONS: ReadonlySet<string> = new Set(["keys_set", "gamepad"]);

/** The code of a player error frame that carries none (older builds, the player's own "unknown command" answer). */
export const PLAYER_COMMAND_FAILED = "PLAYER_COMMAND_FAILED";

/**
 * Default call timeout: a capture burst may run up to maxSeconds (default 10, max 30)
 * plus the time to encode and answer; the player cuts a burst short to fit the timeout.
 */
export function defaultPlayerTimeoutMs(tool: string, params: Record<string, unknown>): number {
	if (tool !== "player_capture_burst") return 30_000;
	const maxSeconds = typeof params.maxSeconds === "number" && params.maxSeconds > 0 ? Math.min(params.maxSeconds, 30) : 10;
	return Math.max(30_000, Math.round(maxSeconds * 1000) + 15_000);
}

/**
 * Where one unity_player_command spent its time on this side (ms): the discovery scan, verifying several
 * matching records (processLookupMs: the part spent asking the OS for process start times, a PowerShell / ps
 * spawn), and the call itself. The player's own timing comes with its answer.
 */
class CallClock {
	private readonly startedAt = performance.now();
	private scanMs = 0;
	private verifyMs = 0;
	private processLookupMs = 0;
	call?: PlayerCallTiming;
	player?: Record<string, number>;

	scan<T>(work: () => T): T {
		const t = performance.now();
		try {
			return work();
		} finally {
			this.scanMs += performance.now() - t;
		}
	}

	async verifying<T>(work: () => Promise<T>): Promise<T> {
		const t = performance.now();
		try {
			return await work();
		} finally {
			this.verifyMs += performance.now() - t;
		}
	}

	identity(lookup: (pids: number[]) => Promise<Map<number, ProcessIdentity> | null>): (pids: number[]) => Promise<Map<number, ProcessIdentity> | null> {
		return async (pids) => {
			const t = performance.now();
			try {
				return await lookup(pids);
			} finally {
				this.processLookupMs += performance.now() - t;
			}
		};
	}

	report(): Record<string, unknown> {
		const player = this.player;
		const own = player ? (player.queuedMs ?? 0) + (player.runMs ?? 0) + (player.serializeMs ?? 0) : 0;
		return {
			server: {
				scanMs: roundMs(this.scanMs),
				verifyMs: roundMs(this.verifyMs),
				processLookupMs: roundMs(this.processLookupMs),
				...this.call,
				// The roundtrip the player does not account for: socket, frame parsing, thread hops.
				...(player && this.call?.roundtripMs !== undefined && { transportMs: roundMs(Math.max(0, this.call.roundtripMs - own)) }),
				totalMs: roundMs(performance.now() - this.startedAt),
			},
			...(player && { player }),
		};
	}
}

/**
 * Invoke one command on the selected dev player. Failures come back as {success:false, code, error, …}; every
 * answer carries `timing` {server, player}.
 */
export async function runPlayerCommand(args: PlayerCommandArgs, options: PlayerToolOptions = {}): Promise<unknown> {
	const dispatch = async () => {
		const clock = new CallClock();
		const answer = await dispatchPlayerCommand(args, options, clock);
		return { ...answer, timing: clock.report() };
	};
	return args.resultPath === undefined ? dispatch() : capturePrivatePlayerReply(args.resultPath, dispatch);
}

async function dispatchPlayerCommand(args: PlayerCommandArgs, options: PlayerToolOptions, clock: CallClock): Promise<Record<string, unknown>> {
	const tool = args.command;
	const params: Record<string, unknown> = { ...(args.params ?? {}) };
	const timeoutMs = args.timeoutMs ?? defaultPlayerTimeoutMs(tool, params);
	const verify: VerifyOptions = {
		...options.verify, identity: clock.identity(options.verify?.identity ?? queryProcessIdentities),
		privateBudget: args.resultPath === undefined ? undefined : new PrivatePlayerResponseBudget(),
	};
	let records: PlayerPortInfo[];
	try { records = clock.scan(options.scan ?? (() => discoverPlayerPortFiles(args.discoveryDirectories !== undefined ? args.discoveryDirectories : options.discoveryDirectories))); }
	catch (err) { if (err instanceof PlayerDiscoveryError) return discoveryFailure(err); throw err; }
	const { current, superseded } = newestPerPort(records);

	let matches: PlayerPortInfo[];
	let criteria: string[];
	try {
		({ matches, criteria } = matchPlayers(records, { product: args.product, pid: args.pid, playerId: args.playerId }, current));
	} catch (err) {
		if (err instanceof PlayerSelectionError) return { success: false, code: err.code, error: err.message, candidates: err.candidates };
		throw err;
	}

	// Records superseded on their port are stale without a connection: their tokens are never sent.
	const stale = matches.filter((m) => superseded.has(m)).map((m) => supersededEntry(m, superseded.get(m)!));
	let targets = matches.filter((m) => !superseded.has(m));
	// The one copy left once remembered stale ones are dropped is not verified first, so its handshake gets the
	// verification's bound instead of all of timeoutMs: a frozen copy still fails as fast as it did when verified.
	let handshakeTimeoutMs = timeoutMs;
	if (targets.length > 1) {
		// Copies an earlier call or listing proved stale are dropped without another handshake or OS lookup.
		const nowMs = verify.now?.() ?? Date.now();
		const remembered = targets.map((t) => rememberedStale(t, nowMs)).filter((v): v is VerifiedPlayer => v !== null);
		stale.push(...remembered);
		targets = targets.filter((t) => !remembered.some((v) => v.record === t));
		if (targets.length === 1) handshakeTimeoutMs = verify.handshakeTimeoutMs ?? LIST_HANDSHAKE_TIMEOUT_MS;
	}
	if (targets.length > 1) {
		// Drop only PROVEN-stale copies; a merely unresponsive or unreachable one still makes the call ambiguous.
		const verified = await clock.verifying(() => verifyPlayers(targets, verify));
		stale.push(...verified.filter((v) => v.state === "stale"));
		const remaining = verified.filter((v) => v.state !== "stale");
		if (remaining.length > 1) {
			finishVerification(stale.filter((v) => v.pruned === undefined), verify);
			const err = ambiguous(remaining.map((v) => v.record), criteria, remaining.map((v) => ({ ...describeCandidate(v.record), state: v.state })));
			return { success: false, code: err.code, error: err.message, candidates: err.candidates };
		}
		// The one copy left was just shown not to answer: say so now instead of waiting timeoutMs on it again.
		if (remaining.length === 1 && remaining[0].state !== "live") {
			finishVerification(stale.filter((v) => v.pruned === undefined), verify);
			return { ...notAnswering(remaining[0], identOf(remaining[0].record), tool, ""), ...(stale.length > 0 && { stalePlayers: stale.map(staleView) }) };
		}
		targets = remaining.map((v) => v.record);
	}
	finishVerification(stale.filter((v) => v.pruned === undefined), verify);
	if (targets.length === 0) return staleResult(stale, current.filter((r) => !matches.includes(r)));
	const player = targets[0];

	// The player writes the files itself and only accepts absolute paths.
	const pathParam = tool === "player_capture" || tool === "player_capture_offscreen" ? "outputPath" : tool === "player_capture_burst" ? "outputDir" : null;
	const rawPath = pathParam ? params[pathParam] : undefined;
	if (pathParam && typeof rawPath === "string" && rawPath.trim() && !path.isAbsolute(rawPath)) {
		const base = options.baseDir ?? (process.env.UNITY_PROJECT_PATH?.trim() || process.cwd());
		params[pathParam] = path.resolve(base, rawPath);
	}

	const ident = identOf(player);
	let call: PlayerCallResult;
	try {
		call = await callPlayer(player, tool, params, timeoutMs, handshakeTimeoutMs, verify.privateBudget, options.signal);
	} catch (err) {
		if (!(err instanceof PlayerCallError)) throw err;
		clock.call = err.timing;
		if (options.signal?.aborted) return { success: false, code: "PLAYER_CALL_CANCELED", error: err.message, transmitted: err.commandSent, ...ident };
		if (err.commandSent) {
			return {
				success: false,
				code: "PLAYER_COMMAND_OUTCOME_UNKNOWN",
				...ident,
				command: tool,
				error: err.message,
				resultKnown: false,
				retryable: false,
				hint: "The command reached the player, so it may have run or may still be running. Check the game state (player_info, player_logs, player_ui_query) before sending it again; for player_input, player_input {action:\"status\"} lists a call still in progress in runningCalls (and what the session holds in held).",
			};
		}
		const v: VerifiedPlayer = { record: player, state: "unreachable" };
		await clock.verifying(() => settleFailures([{ v, error: err }], verify));
		finishVerification([v], verify);
		rememberVerdicts([v], verify.now?.() ?? Date.now());
		if (v.state === "stale") return staleResult([v], current.filter((r) => r !== player), ident);
		return { ...notAnswering(v, ident, tool, err.message), ...(stale.length > 0 && { stalePlayers: stale.map(staleView) }) };
	}
	lastVerified.set(recordKey(player), new Date().toISOString());
	staleVerdicts.delete(recordKey(player));
	clock.call = call.timing;
	clock.player = call.playerTiming;

	const { welcome, result, error, errorCode, errorDetails } = call;
	const answered = { ...ident, playerId: welcome.playerId ?? ident.playerId, product: welcome.product ?? ident.product };
	if (error !== undefined) {
		const missingCommand = !errorCode && NEWER_BUILTINS.has(tool) && error.startsWith("Unknown player command");
		const action = tool === "player_input" && typeof params.action === "string" ? params.action.trim().toLowerCase() : "";
		const missingAction = NEWER_INPUT_ACTIONS.has(action) && errorCode === "INVALID_ARGS" && error.startsWith("Unknown action");
		// An older player_ui_key ignores typeText: alone, it answers "Pass key …" without naming it.
		const missingTypeText = tool === "player_ui_key" && params.typeText !== undefined && errorCode === "INVALID_ARGS" && error.startsWith("Pass key") && !error.includes("typeText");
		const feature = missingCommand ? tool : missingAction ? `player_input ${action}` : missingTypeText ? "player_ui_key typeText" : null;
		const envelope: Record<string, unknown> = {
			success: false,
			...answered,
			command: tool,
			code: feature ? "PLAYER_FEATURE_MISSING" : errorCode || PLAYER_COMMAND_FAILED,
			error: missingCommand
				? `This development build predates '${tool}' (${error})`
				: missingAction
					? `This development build predates player_input action '${action}' (${error})`
					: missingTypeText
						? `This development build predates player_ui_key typeText (${error})`
						: error,
			...(feature && { hint: `Rebuild the development player with the current unity-mcp package (manage_build) to get ${feature}.` }),
		};
		// The player's diagnostics (exceptionType, stackTrace, exceptionChain, …) never replace the envelope's own fields.
		const details = Object.fromEntries(Object.entries(errorDetails ?? {}).filter(([key]) => !(key in envelope) && key !== "availableCommands"));
		return { ...envelope, ...details, availableCommands: (welcome.commands ?? []).map((c) => c.name) };
	}
	// Built-ins report expected failures as {error, code, hint, …} results.
	if (result && typeof result === "object" && !Array.isArray(result)) {
		const payload = result as Record<string, unknown>;
		if (payload.success === false || (typeof payload.error === "string" && payload.error.trim().length > 0)) {
			return { ...payload, ...answered, command: tool, success: false };
		}
	}
	// An older player_capture ignores `telemetry`: say so rather than return a capture that silently lacks it.
	if (tool === "player_capture" && params.telemetry !== undefined && result && typeof result === "object" && !Array.isArray(result)) {
		const r = result as Record<string, unknown>;
		if (!("telemetry" in r) && !("telemetryError" in r) && !("telemetryTruncated" in r)) {
			return {
				...answered,
				command: tool,
				result,
				warning: "This development build predates player_capture telemetry, so no telemetry was sampled. Rebuild the player with the current unity-mcp package.",
			};
		}
	}
	// An older player_ui_key (no sentTo) ignores typeText and sends keys to a text field instead of its text editor: say so.
	if (tool === "player_ui_key" && result && typeof result === "object" && !Array.isArray(result) && !("sentTo" in (result as Record<string, unknown>))) {
		const r = result as Record<string, unknown>;
		const addressed = r.target ?? r.focusedBefore;
		if (params.typeText !== undefined || (typeof addressed === "string" && TEXT_FIELD_PATH.test(addressed))) {
			return {
				...answered,
				command: tool,
				result,
				warning: params.typeText !== undefined
					? "This development build predates player_ui_key typeText and text-field key delivery: typeText was ignored; only the other keys / navigation in this call were sent. Rebuild the player with the current unity-mcp package."
					: "This development build predates text-field key delivery: its keys reach the text field itself, never its text editor, so they type nothing. Rebuild the player with the current unity-mcp package.",
			};
		}
	}
	return { ...answered, command: tool, result };
}
