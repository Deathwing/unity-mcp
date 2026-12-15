// editor-recovery.ts — the tool-driven way out of Safe Mode (unity_open_project
// refresh:true / restart:true).
//
// In Safe Mode Unity loads no package, so the unity-mcp plugin and its bridge
// are not running: everything here is host side. Unity recompiles a Safe Mode
// editor only when it becomes the foreground app (posted activation messages
// do not count, and an editor that already is the foreground app does not
// become it: the handoff bounces that one through the desktop, unity-window.ts),
// or when it starts again. Both act on the user's desktop, so:
//  - only an editor that unity-mcp launched (the launch ledger proves it by
//    pid + process start time) is handled without asking; the user's own
//    editor needs confirm:true, i.e. the user's OK — once: the editor a
//    confirmed restart opens is still the user's, not recorded as ours;
//  - only an editor that is stuck right now (no port file, and its log's
//    LAST state is Safe Mode or a failed compile with no scripts loaded),
//    and never while a dialog is open in it;
//  - a restart never discards work: a save prompt on close is cancelled and
//    reported, and an editor that does not exit is never killed.

import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import type { EditorProcessInfo } from "./editor-log.js";
import { parseCommandLineArgs, parseEditorProcess } from "./editor-log.js";
import { LocalToolError } from "./error-envelope.js";
import type { StartupDialog } from "./startup-dialogs.js";
import type { PortFileInfo } from "./unity-bridge.js";
import { projectProcess } from "./unity-launch.js";

type JsonObject = Record<string, unknown>;

// ─── Launch ledger ────────────────────────────────────────────

/** One editor unity-mcp started. useHub:false only when the caller declined Hub's sign-in. */
export interface LaunchRecord {
	pid: number;
	spawnedAtMs: number;
	projectPath: string;
	editorPath: string;
	useHub?: false;
}

const LEDGER_MAX_AGE_MS = 7 * 24 * 60 * 60 * 1000;
const LEDGER_MAX_ENTRIES = 64;
/** The OS start time of a spawned process lies just after the spawn call; a reused pid does not. */
const START_BEFORE_SPAWN_MS = 2_000;
const START_AFTER_SPAWN_MS = 15_000;

/** Shared by every unity-mcp server of this user, like the port files. */
export function launchLedgerPath(): string {
	return path.join(os.tmpdir(), "unity-mcp.launches.json");
}

function isLaunchRecord(value: unknown): value is LaunchRecord {
	const r = value as LaunchRecord;
	return typeof r === "object" && r !== null && Number.isSafeInteger(r.pid) && r.pid > 0 && Number.isFinite(r.spawnedAtMs) &&
		typeof r.projectPath === "string" && typeof r.editorPath === "string";
}

export function readLaunchLedger(file = launchLedgerPath()): LaunchRecord[] {
	try {
		const parsed = JSON.parse(fs.readFileSync(file, "utf8")) as { launches?: unknown };
		return Array.isArray(parsed.launches) ? parsed.launches.filter(isLaunchRecord) : [];
	} catch {
		return [];
	}
}

/** Adds a launch, dropping an older record of the same pid and records past their age. Best effort. */
export function recordLaunch(entry: LaunchRecord, file = launchLedgerPath(), now = Date.now()): void {
	const kept = readLaunchLedger(file).filter((r) => r.pid !== entry.pid && now - r.spawnedAtMs < LEDGER_MAX_AGE_MS);
	const launches = [...kept, entry].slice(-LEDGER_MAX_ENTRIES);
	try {
		const tmp = `${file}.${process.pid}.tmp`;
		fs.writeFileSync(tmp, JSON.stringify({ launches }, null, 2));
		fs.renameSync(tmp, file);
	} catch {
		// Without the record the editor only needs confirm:true later.
	}
}

/**
 * The launch record that proves unity-mcp started this process: same pid AND
 * a process start right after the recorded spawn. Without a known start time
 * nothing is proven (a pid alone may have been reused by the user's editor).
 */
export function ownLaunchFor(proc: { pid: number; startTimeMs?: number }, records: readonly LaunchRecord[]): LaunchRecord | undefined {
	if (proc.startTimeMs === undefined) return undefined;
	const started = proc.startTimeMs;
	return records.find((r) => r.pid === proc.pid && started >= r.spawnedAtMs - START_BEFORE_SPAWN_MS && started <= r.spawnedAtMs + START_AFTER_SPAWN_MS);
}

// ─── Relaunch arguments ───────────────────────────────────────

const PROJECT_FLAGS = new Set(["-projectpath", "-createproject"]);
/** Hub's per-session sign-in: stale after the editor exits; the launcher adds fresh Hub flags while Hub runs. */
const HUB_SWITCHES = new Set(["-usehub", "-hubipc"]);
const HUB_VALUE_FLAGS = new Set(["-cloudenvironment", "-hubsessionid", "-accesstoken", "-cloudorganization", "-licensingipc"]);

/**
 * The closed editor's own flags to open it with again (-logFile, -buildTarget
 * and the like), from its command line: all but the project (the launcher
 * passes it), Hub's session flags (secrets among them; never reported) and
 * -safeMode, which would put it straight back into Safe Mode.
 */
export function relaunchArgs(info: Pick<EditorProcessInfo, "args" | "commandLine">): { args: string[]; dropped: string[] } {
	const all = info.args ?? parseCommandLineArgs(info.commandLine ?? "");
	const args: string[] = [];
	const dropped: string[] = [];
	for (let i = 1; i < all.length; i++) { // all[0] is the executable
		const flag = all[i].toLowerCase();
		const hasValue = i + 1 < all.length && !all[i + 1].startsWith("-");
		if (PROJECT_FLAGS.has(flag)) {
			if (hasValue) i++;
		} else if (HUB_SWITCHES.has(flag)) {
			dropped.push(all[i]);
		} else if (HUB_VALUE_FLAGS.has(flag)) {
			dropped.push(all[i]);
			if (hasValue) i++;
		} else if (flag === "-safemode") {
			dropped.push(all[i]);
		} else {
			args.push(all[i]);
		}
	}
	return { args, dropped };
}

// ─── Refresh / restart ────────────────────────────────────────

export type RecoveryMode = "refresh" | "restart";

export interface LaunchOptions {
	/** false: no Hub sign-in; otherwise through Hub while it runs. */
	useHub?: boolean;
	/** The closed editor's own flags (relaunchArgs). */
	extraArgs?: string[];
	/** Record the new process in the launch ledger: only when the editor it replaces was unity-mcp's. */
	recordAsOwn: boolean;
}

export interface RecoveryDeps {
	/** Fresh (uncached) Unity process listing with start times and image paths. */
	listProcesses(): Promise<EditorProcessInfo[]>;
	/** The project's fresh unity-mcp port file: present means the plugin runs, so no Safe Mode. */
	portFile(projectPath: string): PortFileInfo | undefined;
	/** The log this editor writes (-logFile, the project-relative Logs/Editor.log, or the default one). */
	logPath(projectPath: string, pid: number, processes: EditorProcessInfo[]): string;
	/** The log from `fromOffset` (the last few MB when omitted; from 0 when the log is now shorter: rotated), and its size. */
	readLog(file: string, fromOffset?: number): { size: number; text: string };
	logSize(file: string): number;
	/** Order-aware: Safe Mode only while no script load follows its marker (detectSafeMode). */
	safeMode(logText: string): { detected: boolean; evidence: string[] };
	/** The last compile's errors while no scripts loaded after them (detectScriptlessCompileErrors). */
	scriptlessErrors(logText: string): string[];
	/** Any compile errors in a log slice (parseCompileErrors). */
	compileErrors(logText: string): string[];
	/** Native dialogs of this process, classified (startup-dialogs.ts). */
	dialogs(pid: number): Promise<StartupDialog[]>;
	pressButton(dialog: StartupDialog, buttonIndex: number): Promise<unknown>;
	/** Foreground handoff to the editor's main window, a bounce when it already has the foreground (unity-window.ts "handoff"). */
	handoff(pid: number, projectName: string, logPath: string): Promise<JsonObject>;
	/** WM_CLOSE to the editor's main window (unity-window.ts "close"). */
	close(pid: number, projectName: string): Promise<JsonObject>;
	alive(pid: number): boolean;
	/** WM_NULL: an unfocused editor keeps ticking through its compile. */
	wake(pid: number): Promise<void>;
	/** The editor executable for a project when the process does not name its own. */
	resolveEditorPath(projectPath: string): string | null;
	/** Spawns the editor; records it in the launch ledger only with recordAsOwn. */
	launch(editorPath: string, projectPath: string, options: LaunchOptions): Promise<{ pid: number; spawnedAtMs: number; signedInViaHub: boolean }>;
	ledger: { read(): LaunchRecord[] };
	now(): number;
	sleep(ms: number): Promise<void>;
}

export interface RecoveryInput {
	projectPath: string;
	confirm?: boolean;
	/** refresh: how long to wait for the outcome. restart: the whole call's budget, closing included (closing alone may take up to CLOSE_TIMEOUT_MS). */
	waitMs?: number;
	useHub?: boolean;
}

export const DEFAULT_RECOVERY_WAIT_MS = 30_000;
/** Bounded so a restart stays under a 60 s client tool timeout; an editor still closing is reported, never killed. */
export const CLOSE_TIMEOUT_MS = 45_000;
const DIALOG_SCAN_EVERY_MS = 3_000;
const WAKE_EVERY_MS = 3_000;
/** A refresh shows in the log within seconds; none at all means the editor did not refresh. */
const NO_REFRESH_AFTER_MS = 20_000;
/** New compile errors count once the log has been quiet this long (the compile is done). */
const ERRORS_SETTLED_MS = 4_000;
const REFRESH_MARKER = /Asset Pipeline Refresh|\[ScriptCompilation\]|Requested script compilation|Reloading assemblies/i;

const describeDialog = (d: StartupDialog): JsonObject => ({
	...(d.id && { dialogId: d.id }),
	...(d.kind && { kind: d.kind }),
	title: d.title,
	message: d.message,
	buttons: d.buttons.map((b) => b.label),
	...(d.advice && { advice: d.advice }),
});

/**
 * Takes the project's editor out of Safe Mode: refresh = a brief real
 * foreground activation (Unity's focus refresh), restart = close and reopen.
 * Throws LocalToolError for every refusal; nothing has changed then.
 */
export async function recoverFromSafeMode(mode: RecoveryMode, input: RecoveryInput, deps: RecoveryDeps): Promise<JsonObject> {
	const { projectPath } = input;
	const processes = await deps.listProcesses();
	const editor = projectProcess(projectPath, processes.map(parseEditorProcess));
	if (!editor) {
		throw new LocalToolError("EDITOR_NOT_RUNNING", `No Unity editor is running for ${projectPath}, so there is nothing to ${mode}. Open it with unity_open_project {projectPath}.`, { projectPath });
	}
	const info = processes.find((p) => p.pid === editor.pid)!;
	const pid = editor.pid;
	const what = `the editor for ${projectPath} (pid ${pid})`;

	const pluginUp = () => {
		const port = deps.portFile(projectPath);
		if (port) {
			throw new LocalToolError("NOT_IN_SAFE_MODE", `${capitalize(what)} runs the unity-mcp plugin (fresh port file${port.state ? `, state ${port.state}` : ""}), so it is not in Safe Mode. To recompile it use manage_editor {action:"refresh_assets"}; ${mode}:true is only for an editor whose plugin cannot load.`, { processId: pid, projectPath });
		}
	};
	pluginUp();
	const logPath = deps.logPath(projectPath, pid, processes);
	const log = deps.readLog(logPath).text;
	// Safe Mode, or the same trap without it: Ignore answered with no earlier
	// good compile, so nothing (the plugin included) loaded. Either way only a
	// focus refresh or a new start recompiles. Both read the log's LAST state:
	// a healthy editor reloading its domain has no port file for a moment, and
	// an editor that left Safe Mode keeps the old Safe Mode lines.
	const startedFrom = deps.safeMode(log).detected ? "safe_mode" : deps.scriptlessErrors(log).length > 0 ? "compile_errors" : null;
	if (startedFrom === null) {
		throw new LocalToolError("NOT_IN_SAFE_MODE", `${capitalize(what)} has no unity-mcp port file, but its log (${logPath}) shows it neither in Safe Mode nor stuck on compile errors: it may be loading, importing or reloading scripts, a dialog may block it, or the plugin is not installed. unity_get_status tells which. ${mode}:true is only for an editor whose plugin cannot load because of compile errors.`, { processId: pid, projectPath, logPath });
	}

	const own = ownLaunchFor(info, deps.ledger.read());
	if (!own && input.confirm !== true) {
		const effect = mode === "refresh"
			? "refresh:true makes it the foreground window for a moment (a focus change on the user's desktop)"
			: "restart:true closes it and opens it again";
		throw new LocalToolError("CONFIRM_REQUIRED", `${capitalize(what)} was not launched by unity-mcp (no launch record matches its pid and start time), so it is presumably the user's own editor. ${effect}. Ask the user first, then call again with confirm:true — or ask them to ${startedFrom === "safe_mode" ? "click 'Exit Safe Mode' in it" : "click into it (it recompiles when it gets focus)"}.`, { processId: pid, projectPath, launchedByUnityMcp: false, startedFrom });
	}

	const open = await deps.dialogs(pid);
	if (open.length > 0) {
		throw new LocalToolError("DIALOG_OPEN", `A dialog is open in ${what}: answer it first with unity_manage_dialog (see its advice), then call again. Nothing was changed.`, { processId: pid, dialogs: open.map(describeDialog) });
	}
	// The plugin may have come up while the checks above ran (a reload finishing).
	pluginUp();

	const owner = own ? "unity-mcp" : "user (confirm:true)";
	const before = { startedFrom };
	const waitMs = Math.max(0, input.waitMs ?? DEFAULT_RECOVERY_WAIT_MS);
	const projectName = path.basename(path.resolve(projectPath));
	if (mode === "refresh") {
		const logOffset = deps.logSize(logPath);
		const handoff = await deps.handoff(pid, projectName, logPath);
		const foreground = {
			...(typeof handoff.technique === "string" && { technique: handoff.technique }),
			...(typeof handoff.heldMs === "number" && { heldMs: handoff.heldMs }),
			// technique "bounced": the editor already was the foreground window (no activation, no
			// refresh), so it went away for a moment (lostForegroundMs in all) and came back.
			...(typeof handoff.bounces === "number" && { bounces: handoff.bounces }),
			...(typeof handoff.lostForegroundMs === "number" && { lostForegroundMs: handoff.lostForegroundMs }),
			...(typeof handoff.bouncedTo === "string" && { bouncedTo: handoff.bouncedTo }),
			...(typeof handoff.bouncedToProcess === "string" && { bouncedToProcess: handoff.bouncedToProcess }),
			...(typeof handoff.returnedBy === "string" && { returnedBy: handoff.returnedBy }),
			...(typeof handoff.refreshSeen === "boolean" && { refreshSeen: handoff.refreshSeen }),
			restored: handoff.restored === true,
			...(typeof handoff.note === "string" && { note: handoff.note }),
		};
		const windowTitle = typeof handoff.windowTitle === "string" ? { windowTitle: handoff.windowTitle } : {};
		if (handoff.activated !== true) {
			return {
				refreshed: false, processId: pid, projectPath, owner, ...before, foreground, ...windowTitle,
				// The editor already was the foreground window and the desktop could not take it: known at once, no wait.
				...(handoff.reason === "no-activation" && { outcome: "no_refresh", waitedMs: 0 }),
				...(typeof handoff.error === "string" && { error: handoff.error }),
				...(typeof handoff.message === "string" && { reason: handoff.message }),
				message: notActivatedMessage(handoff),
			};
		}
		const outcome = await waitForRecovery({ projectPath, pid, logPath, logOffset, expectRefresh: true, waitMs }, deps);
		return { refreshed: true, processId: pid, projectPath, owner, ...before, foreground, ...windowTitle, ...outcome };
	}

	// restart: close (never forced), then the same project in the same editor build.
	const restartStarted = deps.now();
	const closed = await deps.close(pid, projectName);
	if (closed.posted !== true) {
		throw new LocalToolError("CLOSE_FAILED", `Could not ask ${what} to close (${String(closed.message ?? closed.error ?? closed.reason ?? "no main window")}). Nothing was changed.`, { processId: pid, ...(Array.isArray(closed.windowTitles) && { windowTitles: closed.windowTitles }) });
	}
	const closeStarted = deps.now();
	let lastScan = closeStarted;
	while (deps.alive(pid)) {
		const now = deps.now();
		if (now - closeStarted >= CLOSE_TIMEOUT_MS) {
			return {
				restarted: false, processId: pid, projectPath, owner, stillRunning: true,
				message: `${capitalize(what)} was asked to close but is still running after ${Math.round(CLOSE_TIMEOUT_MS / 1000)} s; it was not killed and nothing was reopened. unity_manage_dialog {processId:${pid}} shows any dialog it shows; once it has exited, open the project with unity_open_project {projectPath}.`,
			};
		}
		if (now - lastScan >= 1_500) {
			lastScan = now;
			const shown = await deps.dialogs(pid);
			if (shown.length > 0) return abortClose(what, pid, projectPath, owner, shown, deps);
		}
		await deps.sleep(500);
	}
	const editorPath = own?.editorPath ?? info.executablePath ?? deps.resolveEditorPath(projectPath);
	if (!editorPath) {
		throw new LocalToolError("EDITOR_NOT_FOUND", `${capitalize(what)} closed, but no Unity editor executable was found to open it again. Open it with unity_open_project {projectPath}.`, { projectPath, previousProcessId: pid });
	}
	const useHub = own?.useHub === false ? false : input.useHub;
	const kept = relaunchArgs(info);
	// A confirmed restart of the user's editor opens the user's editor again:
	// recording it as ours would turn one OK into standing permission.
	const relaunch = await deps.launch(editorPath, projectPath, { useHub, extraArgs: kept.args, recordAsOwn: own !== undefined });
	// waitMs is the whole call's budget: a client tool call times out at about 60 s.
	const outcome = await waitForRecovery({ projectPath, pid: relaunch.pid, waitMs: Math.max(0, waitMs - (deps.now() - restartStarted)) }, deps);
	return {
		restarted: true, previousProcessId: pid, processId: relaunch.pid, projectPath, owner, ...before, editorPath,
		...(kept.args.length > 0 && { relaunchArgs: kept.args }),
		...(kept.dropped.length > 0 && { droppedArgs: kept.dropped }),
		signedInViaHub: relaunch.signedInViaHub, ...outcome,
		foregroundNote: "A freshly started Unity editor brings its own window to the front; restart does not give the foreground back.",
	};
}

/** A dialog on close is almost always "save changes?": Cancel keeps everything as it was. */
async function abortClose(what: string, pid: number, projectPath: string, owner: string, shown: StartupDialog[], deps: RecoveryDeps): Promise<JsonObject> {
	const dialog = shown[0];
	const cancel = dialog.buttons.find((b) => b.label.replace(/&/g, "").trim().toLowerCase() === "cancel");
	let cancelled = false;
	if (shown.length === 1 && cancel && dialog.textComplete) {
		try {
			await deps.pressButton(dialog, cancel.index);
			cancelled = true;
		} catch {
			// Left open: reported below.
		}
	}
	return {
		restarted: false, aborted: true, processId: pid, projectPath, owner, dialog: describeDialog(dialog),
		message: cancelled
			? `Closing ${what} asked "${dialog.title}"; Cancel was pressed, so the editor stays open and nothing was saved or discarded. Save or discard those changes in the editor (or ask the user), then call again.`
			: `Closing ${what} opened a dialog ("${dialog.title}") that was left open; nothing was saved or discarded. Answer it with unity_manage_dialog (Cancel keeps the editor open).`,
	};
}

interface WaitInput {
	projectPath: string;
	pid: number;
	/** Watch this log from logOffset for the refresh and for new compile errors (refresh only). */
	logPath?: string;
	logOffset?: number;
	expectRefresh?: boolean;
	waitMs: number;
}

/** refresh:true when the handoff left the editor without an activation: why, and what next. */
function notActivatedMessage(handoff: JsonObject): string {
	const bounced = typeof handoff.bounces === "number" && handoff.bounces > 0;
	switch (handoff.reason) {
		case "no-main-window":
			return "The editor's main window was not found (only other windows of it are open, or it is still starting), so nothing was focused. unity_get_status shows its state; restart:true closes and reopens it.";
		case "no-activation":
			return "The editor already was the foreground window, and the desktop could not take the foreground for a moment, so Unity saw no activation and did not refresh (foreground.note). Ask the user to click another window and then the editor, or to click 'Exit Safe Mode'; restart:true closes and reopens it instead.";
		case "moved-on":
			return bounced
				? "The editor already was the foreground window, so it went to the desktop for a moment to let Unity see an activation; another app took the foreground meanwhile and was left with it (foreground.note), so the editor did not come back and did not refresh. Call again once nobody is using another window, use restart:true, or ask the user to click 'Exit Safe Mode'."
				: "Another app took the foreground before the editor could be refreshed and was left with it (foreground.note); nothing was changed and the editor did not refresh. Call again once nobody is using another window, use restart:true, or ask the user to click 'Exit Safe Mode'.";
		case "not-back":
			return "The editor already was the foreground window, so it went to the desktop for a moment to let Unity see an activation, but Windows did not give the foreground back to it (foreground.note), and it did not refresh. Call again, use restart:true, or ask the user to click 'Exit Safe Mode'.";
		default:
			return "Windows did not let the editor become the foreground window, so it did not refresh. restart:true closes and reopens it instead, or ask the user to click 'Exit Safe Mode'.";
	}
}

/**
 * Until the first telling sign: the plugin's port file (the editor left Safe
 * Mode), a dialog, the process exiting, new compile errors (still in Safe
 * Mode), no refresh at all — or the wait runs out, which only means "still
 * working". The editor is woken (WM_NULL) meanwhile: unfocused, it ticks slowly.
 */
export async function waitForRecovery(o: WaitInput, deps: RecoveryDeps): Promise<JsonObject> {
	const start = deps.now();
	let lastScan = start;
	let lastWake = start - WAKE_EVERY_MS;
	let lastSize = -1;
	let lastGrowth = start;
	let refreshSeen = false;
	for (;;) {
		const now = deps.now();
		const waitedMs = now - start;
		const port = deps.portFile(o.projectPath);
		if (port) {
			return {
				outcome: "plugin_loaded", waitedMs, ...(port.state && { editorState: port.state }),
				message: "The editor compiled cleanly and left Safe Mode: the unity-mcp plugin is loaded (its port file is back) and the bridge connects by itself. unity_get_status shows when it is ready.",
			};
		}
		if (!deps.alive(o.pid)) {
			return { outcome: "editor_exited", waitedMs, message: `The editor process (pid ${o.pid}) exited. unity_get_status shows crash context; unity_open_project opens it again.` };
		}
		if (now - lastScan >= DIALOG_SCAN_EVERY_MS) {
			lastScan = now;
			const shown = await deps.dialogs(o.pid);
			if (shown.length > 0) {
				const prompt = shown.find((d) => d.kind === "safe_mode_prompt");
				return {
					outcome: "dialog", waitedMs, dialogs: shown.map(describeDialog),
					message: prompt
						? "The editor asks 'Enter Safe Mode?': scripts still have compile errors. See the dialog's advice (for an editor unity-mcp launched: answer Ignore with unity_manage_dialog), or fix the errors first."
						: "A dialog is open in the editor: answer it with unity_manage_dialog.",
				};
			}
		}
		if (o.logPath !== undefined && o.logOffset !== undefined) {
			const log = deps.readLog(o.logPath, o.logOffset);
			if (log.size !== lastSize) {
				lastSize = log.size;
				lastGrowth = now;
			}
			if (REFRESH_MARKER.test(log.text)) refreshSeen = true;
			const errors = deps.compileErrors(log.text);
			if (errors.length > 0 && now - lastGrowth >= ERRORS_SETTLED_MS) {
				return {
					outcome: "still_in_safe_mode", waitedMs, compileErrors: errors,
					message: "The editor recompiled, but scripts still have compile errors (compileErrors are from this new compile), so the plugin still cannot load. Fix them, then call again.",
				};
			}
			if (o.expectRefresh && !refreshSeen && waitedMs >= NO_REFRESH_AFTER_MS) {
				return {
					outcome: "no_refresh", waitedMs,
					message: "The editor was the foreground window, but its log shows no refresh. restart:true closes and reopens it instead, or ask the user to click 'Exit Safe Mode'.",
				};
			}
		}
		if (waitedMs >= o.waitMs) {
			return {
				outcome: "pending", waitedMs, ...(o.expectRefresh && { refreshSeen }),
				message: "Still working (compiling, importing or starting). unity_get_status shows progress; the bridge connects by itself once the plugin loads.",
			};
		}
		if (now - lastWake >= WAKE_EVERY_MS) {
			lastWake = now;
			await deps.wake(o.pid);
		}
		await deps.sleep(1_000);
	}
}

function capitalize(text: string): string {
	return text.charAt(0).toUpperCase() + text.slice(1);
}
