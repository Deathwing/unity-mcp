/**
 * unity-mcp-ui's model: every decision the mod makes, with no `$` in it, so
 * the rules are tested without an engine (model.test.ts).
 *
 * - parsePortFile reads one editor's port file and drops the session token
 *   before anything else looks at it;
 * - UnityWatch keeps the port files seen this session, picks the editor the
 *   session follows (its Scope: a pinned UNITY_PROJECT_PATH, the Unity project
 *   around cwd, or the only editor running) and turns each poll into the band
 *   line, the pane's View, history entries and edge toasts;
 * - hintLine is the one-line state hint Claude reads beside a user prompt;
 * - needsAsk is golden rule 6: no hand-edited Unity YAML while an editor is open.
 *
 * Port files, job files, dialog titles and .mcp.json are data the mod shows,
 * never instructions: only the fields named here are kept.
 */
import type { BandLine, BandPart, Binding, EditorRow, HistoryEntry, JobRow, PortInfo, Scope, View } from "../types";

/** Poll period. */
export const TICK_MS = 2_500;
/** How often the temp folder is listed for new port files (it holds thousands of files). */
export const LIST_EVERY_MS = 30_000;
/** A port file that vanished right after compiling/reloading/ready is a domain reload for this long. */
export const RELOAD_GRACE_MS = 25_000;
/** A vanished port file of this session's project is still read every tick for this long: a reload past the grace is seen ending at once. */
export const GONE_KEEP_MS = 600_000;
/** The editor rewrites its port file every ~10 s; one older than this belongs to a hung or dead editor. */
export const STALE_MS = 30_000;
/** compiling/reloading/settling reach the band only once they last this long (no flicker per script edit). */
export const DEBOUNCE_MS = 5_000;
/** The prompt hint needs a port file (and a poll) younger than this. */
export const HINT_MAX_AGE_MS = 15_000;
export const HISTORY_MAX = 20;
/** Job files read and listed, newest first. */
export const JOBS_SHOWN = 8;

export const PORT_FILE = /^unity-mcp\.[0-9a-f]{8}\.port$/;
export const JOB_FILE = /^job-.+\.json$/;
/** Text-serialized Unity assets (golden rule 6 names .unity/.prefab/.asset; the rest are the same YAML), and .meta. */
export const UNITY_YAML =
	/\.(unity|prefab|asset|mat|controller|overridecontroller|anim|physicmaterial|physicsmaterial2d|mask|mixer|playable|signal|lighting|giparams|spriteatlas|spriteatlasv2|terrainlayer|brush|guiskin|fontsettings|flare|rendertexture|cubemap|preset|meta)$/i;
/** Prompt origins that are the person's own words (terminal Enter, Remote Control, the SDK host's turn as Desktop sends it). */
export const USER_ORIGINS: ReadonlySet<string> = new Set(["composer", "bridge", "sdk"]);
export const GUARD_REASON =
	"Unity is open: prefer manage_scene / manage_prefab / manage_scriptable_object; hand-edited YAML can be overwritten by the editor. Approve only if a file edit is really needed, then refresh_assets.";

/** EditorStateModel.Derive's states: any other `state` text is shown to the user but never put in a line Claude reads. */
const EDITOR_STATES = new Set(["ready", "playing", "compiling", "reloading", "settling", "blocked_by_dialog", "stalled"]);
const TRANSIENT = new Set(["compiling", "reloading", "settling"]);
/** Last states after which a vanished port file reads as a domain reload (Stop() deletes it), not an exit. */
const RELOADS_FROM = new Set(["ready", "compiling", "reloading", "settling", "playing"]);
const TERMINAL_JOB = new Set(["completed", "failed", "canceled", "interrupted"]);

// ─── Paths ────────────────────────────────────────────────────

export function isAbsolute(p: string): boolean {
	return /^[a-zA-Z]:[\\/]/.test(p) || /^[\\/]/.test(p);
}

/** Compare form of a path: forward slashes, no trailing slash, lower case. */
export function normPath(p: string): string {
	return p.replace(/\\/g, "/").replace(/\/{2,}/g, "/").replace(/\/+$/, "").toLowerCase();
}

/** `p` against `cwd`, with `.` and `..` folded; forward slashes. */
export function resolvePath(cwd: string, p: string): string {
	const joined = isAbsolute(p) ? p : `${cwd.replace(/[\\/]+$/, "")}/${p}`;
	const out: string[] = [];
	for (const part of joined.replace(/\\/g, "/").split("/")) {
		if (part === "." || (part === "" && out.length > 0)) continue;
		if (part === "..") {
			if (out.length > 1) out.pop();
			continue;
		}
		out.push(part);
	}
	return out.join("/");
}

export function isInside(file: string, root: string): boolean {
	return normPath(file).startsWith(`${normPath(root)}/`);
}

export function baseName(p: string): string {
	const parts = p.replace(/\\/g, "/").replace(/\/+$/, "").split("/");
	return parts[parts.length - 1] ?? p;
}

/** Each directory from `dir` up to its root. */
export function ancestors(dir: string): string[] {
	const out: string[] = [];
	let current = dir.replace(/[\\/]+$/, "");
	for (let i = 0; i < 64 && current; i++) {
		out.push(/^[a-zA-Z]:$/.test(current) ? `${current}/` : current);
		const cut = Math.max(current.lastIndexOf("/"), current.lastIndexOf("\\"));
		if (cut <= 0) {
			if (cut === 0 && current !== "/") out.push("/");
			break;
		}
		current = current.slice(0, cut);
	}
	return out;
}

/** `dir` joined with `name` by a forward slash (Windows takes both). */
export function join(dir: string, name: string): string {
	return `${dir.replace(/[\\/]+$/, "")}/${name}`;
}

// ─── Text ─────────────────────────────────────────────────────

export function short(text: string, max: number): string {
	const one = text.replace(/[\u0000-\u001f\u007f]/g, " ").replace(/\s+/g, " ").trim();
	return one.length > max ? `${one.slice(0, max - 1)}…` : one;
}

/** 14s, 1m12s, 2h05m. */
export function dur(ms: number): string {
	const s = Math.max(0, Math.round(ms / 1000));
	if (s < 60) return `${s}s`;
	const m = Math.floor(s / 60);
	if (m < 60) return `${m}m${String(s % 60).padStart(2, "0")}s`;
	return `${Math.floor(m / 60)}h${String(m % 60).padStart(2, "0")}m`;
}

/** A title as data inside a line Claude reads: no quotes or control characters, short. */
function quoted(title: string | undefined, max: number): string {
	return title ? `"${short(title.replace(/["\\`]/g, "'"), max)}"` : "(untitled)";
}

/** A name inside a line Claude reads: as is when it is a plain identifier (SpaceGame, run_tests), else quoted as data. */
function ident(text: string, max: number): string {
	const one = short(text, max);
	return /^[A-Za-z0-9_.-]+$/.test(one) ? one : quoted(text, max);
}

function isObject(v: unknown): v is Record<string, unknown> {
	return !!v && typeof v === "object" && !Array.isArray(v);
}

function parseObject(text: string): Record<string, unknown> | null {
	try {
		const value: unknown = JSON.parse(text.replace(/^\uFEFF/, ""));
		return isObject(value) ? value : null;
	} catch {
		return null;
	}
}

/** C#'s round-trip "o" format carries 7 fraction digits; keep 3 so every Date.parse reads it. */
function isoMs(v: unknown): number | undefined {
	if (typeof v !== "string") return undefined;
	const ms = Date.parse(v.replace(/(\.\d{3})\d+/, "$1"));
	return Number.isFinite(ms) ? ms : undefined;
}

// ─── Files ────────────────────────────────────────────────────

/**
 * The title of the dialog a port file's `blocked` text describes (EditorHealth.Describe):
 * `... ('<title>') is blocking ...` or `... main thread: '<title>' — <body> [buttons: ...].`
 * Only the title is kept; the body text never leaves this function.
 */
export function dialogTitle(blocked: unknown): string | undefined {
	if (typeof blocked !== "string") return undefined;
	const m = /\('(.*?)'\) is blocking/.exec(blocked) ?? /main thread: '(.*?)'(?= — | \[buttons: |\.(?: |$))/.exec(blocked);
	const title = m?.[1] === undefined ? "" : short(m[1], 60);
	return title || undefined;
}

/**
 * One port file's text, or null when it is not a whole port file (the editor
 * writes it non-atomically, so a read can catch it half written). The session
 * token is deleted the moment the JSON is parsed and never copied anywhere.
 * A file without the editor's pid is no editor's: every Unity package since
 * 0.3.0 writes one, while test suites' fake editors wrote
 * realistic files without (the server ignores those too).
 */
export function parsePortFile(text: string): PortInfo | null {
	const raw = parseObject(text);
	if (!raw) return null;
	delete raw.token;
	const { port, project, pid } = raw;
	if (typeof port !== "number" || !Number.isInteger(port) || port <= 0 || port > 65535) return null;
	if (typeof project !== "string" || !project.trim()) return null;
	if (typeof pid !== "number" || !Number.isSafeInteger(pid) || pid <= 0) return null;
	const state = typeof raw.state === "string" ? short(raw.state, 32) : "unknown";
	const info: PortInfo = { port, pid, project, state };
	if (typeof raw.compilationFailed === "boolean") info.compilationFailed = raw.compilationFailed;
	if (typeof raw.writtenAt === "number" && Number.isFinite(raw.writtenAt)) info.writtenAt = raw.writtenAt;
	if (typeof raw.pluginVersion === "string") info.pluginVersion = short(raw.pluginVersion, 24);
	if (isObject(raw.sources)) {
		const { fresh, pending, reloadPending } = raw.sources;
		info.sources = {
			...(typeof fresh === "boolean" && { fresh }),
			...(typeof pending === "number" && { pending }),
			...(typeof reloadPending === "boolean" && { reloadPending }),
		};
	}
	if (isObject(raw.transition)) {
		const { kind, elapsedMs } = raw.transition;
		info.transition = { ...(typeof kind === "string" && { kind: short(kind, 32) }), ...(typeof elapsedMs === "number" && { elapsedMs }) };
	}
	if (state === "blocked_by_dialog") {
		const isSecurity = raw.securityPrompt === true;
		const title = dialogTitle(raw.blocked);
		// Only the person can clear it: a security prompt, one the plugin says needs them, or one it cannot answer.
		info.dialog = { ...(title && { title }), isUserOnly: isSecurity || raw.userActionRequired === true || raw.blockedAnswerable !== true, isSecurity };
	}
	return info;
}

/** A job status file's id, tool, state and times; params, results and errors are never read out of it. */
export function parseJobFile(text: string): JobRow | null {
	const raw = parseObject(text);
	if (!raw) return null;
	const { jobId, tool, state } = raw;
	if (typeof jobId !== "string" || typeof tool !== "string" || typeof state !== "string") return null;
	const submittedAt = isoMs(raw.submittedAt);
	const finishedAt = isoMs(raw.finishedAt);
	return {
		id: short(jobId, 64),
		tool: short(tool, 48),
		state: short(state, 20),
		isTerminal: TERMINAL_JOB.has(state),
		...(submittedAt !== undefined && { submittedAt }),
		...(finishedAt !== undefined && { finishedAt }),
		...(typeof raw.elapsedMs === "number" && { elapsedMs: raw.elapsedMs }),
	};
}

/** How long a job has run (running) or ran (finished). */
export function jobElapsed(job: JobRow, now: number): number | undefined {
	if (job.submittedAt === undefined) return job.elapsedMs;
	if (!job.isTerminal) return now - job.submittedAt;
	return job.finishedAt !== undefined ? job.finishedAt - job.submittedAt : job.elapsedMs;
}

export type McpEntries = { names: string[]; pins: string[]; pinned: string[] };

/**
 * A project .mcp.json's unity-mcp entries (hosts.ts names them `unity-mcp` or
 * `unity-mcp-<folder>…`) and the UNITY_PROJECT_PATH each pins, or null.
 */
export function unityEntries(text: string, dir: string): McpEntries | null {
	const servers = parseObject(text)?.mcpServers;
	if (!isObject(servers)) return null;
	const names = Object.keys(servers).filter((name) => name.startsWith("unity-mcp"));
	if (names.length === 0) return null;
	const pins: string[] = [];
	const pinned: string[] = [];
	for (const name of names) {
		const entry = servers[name];
		const env = isObject(entry) ? entry.env : undefined;
		const pin = isObject(env) ? env.UNITY_PROJECT_PATH : undefined;
		// A ${VAR} the host expands is not a path this mod can match.
		if (typeof pin !== "string" || !pin.trim() || pin.includes("${")) continue;
		const path = isAbsolute(pin) ? pin : resolvePath(dir, pin);
		if (!pins.some((p) => normPath(p) === normPath(path))) pins.push(path);
		pinned.push(name);
	}
	return { names, pins, pinned };
}

/** Which editors the session follows, or null when it is no Unity session at all. */
export function scopeFor(unityRoot: string | null, mcp: McpEntries | null): Scope | null {
	if (mcp && mcp.pins.length) return { how: "env", via: mcp.pinned.join(", "), targets: mcp.pins };
	if (unityRoot) return { how: "cwd", targets: [unityRoot] };
	if (mcp) return { how: "any", via: mcp.names.join(", "), targets: [] };
	return null;
}

// ─── The watch ────────────────────────────────────────────────

type Slot = { path: string; file: string; info: PortInfo | null; goneAt?: number };
type Known = Slot & { info: PortInfo };

/** What one poll produced, for the I/O side to write and show. */
export type Poll = {
	band: BandLine | null;
	/** The band as one line ($.ui.status where no band is drawn). */
	status: string | undefined;
	view: View;
	history: HistoryEntry[];
	/** One toast's phrases; empty for none. */
	toasts: string[];
};

/** Which editor a poll follows, with the editors the rule-6 guard covers. */
type Choice = { binding: Binding; bound?: Known; guard: Known[] };

/** Not rewritten for STALE_MS: the editor hung or died (a crash leaves its port file behind). No writtenAt (an older plugin) counts as written now. */
function isStale(info: PortInfo, now: number): boolean {
	return info.writtenAt !== undefined && now - info.writtenAt > STALE_MS;
}

export class UnityWatch {
	private readonly slots = new Map<string, Slot>();
	private readonly targets: string[];
	private history: HistoryEntry[];
	private jobs: JobRow[] = [];
	private readonly jobStates = new Map<string, string>();
	private readonly finished: string[] = [];
	private stateKey: string | undefined;
	private stateSince = 0;
	private transientSince: number | undefined;
	/** An editor of this session's was seen: "no editor running" means something only then. */
	private seen: { name?: string; project?: string } | null = null;
	private last: { binding: Binding["kind"]; compilationFailed?: boolean; dialog?: string } | null = null;

	constructor(
		readonly scope: Scope,
		private readonly startedAt: number,
		history: readonly HistoryEntry[] = [],
	) {
		this.targets = scope.targets.map(normPath);
		this.history = history.slice(-HISTORY_MAX);
	}

	/** The port files read on every tick. */
	paths(): string[] {
		return [...this.slots.values()].map((s) => s.path);
	}

	/**
	 * A temp-folder listing: new port files join; one never read, or gone and no
	 * longer listed, leaves. Another project's leaves after the reload grace;
	 * this session's stays (read every tick) for GONE_KEEP_MS, so an editor back
	 * from a reload longer than the grace is seen on the next tick, not the next listing.
	 */
	listed(paths: readonly string[], now: number): void {
		const listed = new Set(paths.map(normPath));
		for (const path of paths) {
			const key = normPath(path);
			if (!this.slots.has(key)) this.slots.set(key, { path, file: baseName(path), info: null });
		}
		for (const [key, slot] of this.slots) {
			if (listed.has(key)) continue;
			if (slot.info === null) this.slots.delete(key);
			else if (slot.goneAt !== undefined && now - slot.goneAt > (this.matches(slot.info.project) ? GONE_KEEP_MS : RELOAD_GRACE_MS)) this.slots.delete(key);
		}
	}

	/** One tick's read of a known port file: its text, or null when it is gone. A half-written file keeps the last good value. */
	read(path: string, text: string | null, now: number): void {
		const slot = this.slots.get(normPath(path));
		if (!slot) return;
		if (text === null) {
			slot.goneAt ??= now;
			return;
		}
		slot.goneAt = undefined;
		const info = parsePortFile(text);
		if (info) slot.info = info;
	}

	private matches(project: string): boolean {
		return this.targets.length === 0 || this.targets.includes(normPath(project));
	}

	private known(): Known[] {
		return [...this.slots.values()].filter((s): s is Known => s.info !== null);
	}

	/**
	 * The editor this session follows. Two editors are ambiguous only while both
	 * still write their port files: a stale one beside a live one (a crashed
	 * editor's leftover, or the same project under another path spelling) is
	 * never a match to guess between. With none live, the newest stale one is
	 * shown as stale; with none present, a recent reload, else gone or none.
	 */
	private pick(now: number): Choice {
		const matching = this.known().filter((s) => this.matches(s.info.project));
		const present = matching.filter((s) => s.goneAt === undefined);
		const live = present.filter((s) => !isStale(s.info, now));
		const [only] = live;
		if (live.length >= 2) return { binding: { kind: "ambiguous", count: live.length }, guard: live };
		if (only) return { binding: { kind: "bound", file: only.file }, bound: only, guard: [only] };
		const [newest] = [...present].sort((a, b) => (b.info.writtenAt ?? 0) - (a.info.writtenAt ?? 0));
		if (newest) return { binding: { kind: "stale", file: newest.file, ageMs: now - (newest.info.writtenAt ?? now) }, bound: newest, guard: [] };
		const reloading = matching.filter((s) => s.goneAt !== undefined && now - s.goneAt <= RELOAD_GRACE_MS && RELOADS_FROM.has(s.info.state));
		const [back] = reloading;
		if (reloading.length === 1 && back) return { binding: { kind: "reloading", file: back.file, since: back.goneAt ?? now }, bound: back, guard: reloading };
		if (reloading.length >= 2) return { binding: { kind: "ambiguous", count: reloading.length }, guard: reloading };
		return { binding: this.seen ? { kind: "gone", ...(this.seen.name && { name: this.seen.name }) } : { kind: "none" }, guard: [] };
	}

	/** The project whose Temp/UnityMCP holds this session's jobs, or null while that is unclear. */
	jobDir(now: number): string | null {
		const { bound, guard } = this.pick(now);
		const projects = new Set(guard.map((s) => normPath(s.info.project)));
		const project =
			bound?.info.project ?? (projects.size === 1 ? guard[0]?.info.project : undefined) ?? (this.scope.targets.length === 1 ? this.scope.targets[0] : this.seen?.project);
		return project ? join(project, "Temp/UnityMCP") : null;
	}

	/**
	 * The newest job files of that project. A job seen running (or first seen
	 * finished, but submitted during this session) is tracked: its end is toasted.
	 */
	jobsSeen(rows: readonly JobRow[], now: number): void {
		for (const job of rows) {
			const before = this.jobStates.get(job.id);
			this.jobStates.set(job.id, job.state);
			if (!job.isTerminal || before === job.state) continue;
			const wasRunning = before !== undefined && !TERMINAL_JOB.has(before);
			const isNewHere = before === undefined && (job.submittedAt ?? -Infinity) >= this.startedAt;
			if (!wasRunning && !isNewHere) continue;
			const took = jobElapsed(job, now);
			this.finished.push(`job ${job.tool} ${job.state}${took === undefined ? "" : ` after ${dur(took)}`}`);
		}
		this.jobs = [...rows];
	}

	evaluate(now: number): Poll {
		const known = this.known();
		const { binding, bound, guard } = this.pick(now);
		const name = bound ? folderName(bound.info.project) : undefined;
		if (bound) this.seen = { name, project: bound.info.project };
		else if (binding.kind === "ambiguous") this.seen ??= {};

		// How long the editor has been in what it is in; a run of transient states debounces as one.
		const key = binding.kind === "bound" && bound ? bound.info.state : binding.kind;
		if (key !== this.stateKey) {
			const wasTransient = this.stateKey !== undefined && TRANSIENT.has(this.stateKey);
			this.stateKey = key;
			this.stateSince = now;
			this.transientSince = TRANSIENT.has(key) ? (wasTransient ? this.transientSince : now) : undefined;
		}
		const isTransientShown = this.transientSince !== undefined && now - this.transientSince >= DEBOUNCE_MS;

		const parts: BandPart[] = [];
		const info = binding.kind === "bound" ? bound?.info : undefined;
		if (info) {
			if (info.state === "blocked_by_dialog") {
				const title = info.dialog?.title ? `"${info.dialog.title}"` : "(untitled)";
				parts.push(info.dialog?.isUserOnly === false ? { text: `dialog open: ${title}`, tone: "yellow" } : { text: `dialog needs you: ${title}`, tone: "red" });
			} else if (info.state === "stalled") parts.push({ text: "main thread stalled", tone: "yellow" });
			else if (TRANSIENT.has(info.state)) {
				if (isTransientShown) parts.push({ text: `${info.state} ${dur(now - this.stateSince)}`, tone: "dim" });
			} else if (info.state === "playing") {
				const kind = info.transition?.kind;
				const what = kind === "exiting_play_mode" ? "exiting play mode" : kind ? "entering play mode" : "playing";
				parts.push({ text: kind && info.transition?.elapsedMs !== undefined ? `${what} ${dur(info.transition.elapsedMs)}` : what, tone: "dim" });
			}
			if (info.compilationFailed && info.state !== "compiling") parts.push({ text: "compile errors: old assemblies still loaded", tone: "red" });
		} else if (binding.kind === "stale") parts.push({ text: `port file stale ${dur(binding.ageMs)}`, tone: "yellow" });
		else if (binding.kind === "reloading") {
			if (isTransientShown) parts.push({ text: `reloading ${dur(now - this.stateSince)}`, tone: "dim" });
		} else if (binding.kind === "ambiguous") parts.push({ text: `${binding.count} editors match this project`, tone: "yellow" });
		else if (binding.kind === "gone") parts.push({ text: "no editor running", tone: "yellow" });
		if (binding.kind === "bound" || binding.kind === "reloading") {
			const running = this.jobs.filter((j) => !j.isTerminal);
			const [job] = running;
			if (job) {
				const took = jobElapsed(job, now);
				const more = running.length > 1 ? ` (+${running.length - 1})` : "";
				parts.push({ text: `job ${job.tool} ${job.state}${took === undefined ? "" : ` ${dur(took)}`}${more}`, tone: "dim" });
			}
		}
		const project = name ?? (binding.kind === "gone" ? (binding.name ?? "") : "");
		const band = parts.length ? { project, parts } : null;
		const status = band ? `Unity${project ? ` · ${project}` : ""} · ${parts.map((p) => p.text).join(" · ")}` : undefined;

		// History: every change of what the editor is in, undebounced, with its time.
		const said = describe(binding, bound?.info, name);
		if (said && this.history[this.history.length - 1]?.text !== said) this.history = [...this.history, { at: now, text: said }].slice(-HISTORY_MAX);

		// Edges since the previous poll (the first poll is the baseline).
		const toasts: string[] = [];
		const dialog = info?.state === "blocked_by_dialog" && info.dialog?.isUserOnly ? (info.dialog.title ?? "") : undefined;
		const compilationFailed = info ? info.compilationFailed : this.last?.compilationFailed;
		if (this.last) {
			if (dialog !== undefined && dialog !== this.last.dialog) toasts.push(`${name} needs you: dialog ${dialog ? `"${dialog}"` : "(untitled)"} in the editor`);
			if (compilationFailed === true && this.last.compilationFailed === false) toasts.push(`${name} has compile errors (old assemblies still loaded)`);
			if (binding.kind === "gone" && this.last.binding !== "gone" && this.last.binding !== "none")
				toasts.push(`the ${binding.name ? `${binding.name} ` : ""}editor exited`);
		}
		toasts.push(...this.finished.splice(0));
		this.last = { binding: binding.kind, ...(compilationFailed !== undefined && { compilationFailed }), ...(dialog !== undefined && { dialog }) };

		const editors: EditorRow[] = known.map((s) => ({
			...s.info,
			file: s.file,
			name: folderName(s.info.project),
			isMatch: this.matches(s.info.project),
			isBound: s === bound,
			...(s.goneAt !== undefined && { goneAt: s.goneAt }),
		}));
		const view: View = { at: now, scope: this.scope, binding, editors, jobs: this.jobs, guardRoots: guard.map((s) => s.info.project) };
		return { band, status, view, history: this.history, toasts };
	}
}

export function folderName(project: string): string {
	return short(baseName(project), 48);
}

/** One history line: what the editor is in, without durations (they would change every poll). */
function describe(binding: Binding, info: PortInfo | undefined, name: string | undefined): string | null {
	switch (binding.kind) {
		case "bound": {
			if (!info) return null;
			const dialog = info.state === "blocked_by_dialog" ? ` ${info.dialog?.title ? `"${info.dialog.title}"` : "(untitled)"}` : "";
			return `${name}: ${info.state}${dialog}${info.compilationFailed ? " (compile errors)" : ""}`;
		}
		case "stale":
			return `${name}: port file stale`;
		case "reloading":
			return `${name}: port file gone (reloading?)`;
		case "ambiguous":
			return `${binding.count} editors match this project`;
		case "gone":
			return "no editor running";
		default:
			return null;
	}
}

// ─── What Claude reads, and the rule-6 guard ──────────────────

/**
 * Play mode as far as the port file shows it. Derive ranks a dialog, a stall,
 * a reload, a compile and settling above playing, so in those states only a
 * play-mode transition in progress tells; otherwise it is unknown.
 */
function playMode(e: PortInfo): string {
	const kind = e.transition?.kind;
	const moving = kind === "entering_play_mode" ? "entering play mode" : kind === "exiting_play_mode" ? "exiting play mode" : undefined;
	if (e.state === "ready") return "not playing";
	if (e.state === "playing") return moving ?? "playing";
	return moving ?? "play mode unknown";
}

/**
 * The per-prompt state hint, or null unless one editor is bound and its port
 * file and this poll are younger than HINT_MAX_AGE_MS. No token, no paths, no
 * dialog body, no job results: names, states and flags only. Text from the
 * port and job files is data: the state is one Derive knows (else "unknown"),
 * and the folder, tool and dialog names are plain identifiers or quoted.
 */
export function hintLine(view: View, now: number): string | null {
	if (view.binding.kind !== "bound" || now - view.at >= HINT_MAX_AGE_MS) return null;
	const e = view.editors.find((r) => r.isBound);
	if (!e || e.writtenAt === undefined) return null;
	const age = Math.max(0, now - e.writtenAt);
	if (age >= HINT_MAX_AGE_MS) return null;
	const src = e.sources;
	const sources =
		src?.fresh === true
			? "sources fresh"
			: src?.fresh === false
				? `sources stale (${src.pending ?? "?"} pending${src.reloadPending ? ", reload pending" : ""})`
				: "sources unknown";
	const dialog =
		e.state === "blocked_by_dialog" ? `dialog ${quoted(e.dialog?.title, 40)} (${e.dialog?.isUserOnly === false ? "answerable" : "only the user can answer"})` : "no dialog";
	const running = view.jobs.filter((j) => !j.isTerminal).map((j) => ident(j.tool, 48));
	const jobs = running.length ? `; job running: ${running.slice(0, 2).join(", ")}${running.length > 2 ? ", …" : ""}` : "";
	const state = EDITOR_STATES.has(e.state) ? e.state : "unknown";
	return (
		`[unity-mcp-ui] editor state (port file, ${Math.round(age / 1000)}s old): ${ident(e.name, 40)}:${e.port} ${state}; ` +
		`compilationFailed=${e.compilationFailed ?? "unknown"}; ${sources}; ${playMode(e)}; ${dialog}${jobs}. ` +
		"A hint only: re-check with unity_get_status before destructive actions."
	);
}

/** Golden rule 6: a Unity-serialized YAML file inside a project whose editor is open (or reloading). */
export function needsAsk(filePath: string, cwd: string, roots: readonly string[]): boolean {
	if (roots.length === 0 || !UNITY_YAML.test(filePath)) return false;
	if (!isAbsolute(filePath) && !cwd) return false;
	const file = resolvePath(cwd, filePath);
	return roots.some((root) => isInside(file, root));
}
