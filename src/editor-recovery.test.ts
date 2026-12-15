import "./test-temp.js";
import assert from "node:assert/strict";
import type * as child_process from "node:child_process";
import { EventEmitter } from "node:events";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import type { EditorProcessInfo } from "./editor-log.js";
import {
	CLOSE_TIMEOUT_MS,
	ownLaunchFor,
	readLaunchLedger,
	recordLaunch,
	recoverFromSafeMode,
	relaunchArgs,
	type LaunchRecord,
	type RecoveryDeps,
} from "./editor-recovery.js";
import { detectSafeMode, detectScriptlessCompileErrors, openProjectMode, parseCompileErrors, safeModeOwnership, spawnEditor } from "./local-tools.js";
import type { StartupDialog } from "./startup-dialogs.js";
import type { PortFileInfo } from "./unity-bridge.js";

// ─── Launch ledger ────────────────────────────────────────────

test("the launch ledger proves an editor by pid AND process start, never by pid alone", () => {
	const spawnedAtMs = Date.UTC(2026, 9, 28, 9, 0, 0);
	const records: LaunchRecord[] = [{ pid: 4100, spawnedAtMs, projectPath: "C:/Game", editorPath: "C:/Unity/Unity.exe" }];
	assert.equal(ownLaunchFor({ pid: 4100, startTimeMs: spawnedAtMs + 80 }, records)?.pid, 4100);
	assert.equal(ownLaunchFor({ pid: 4100, startTimeMs: spawnedAtMs + 3_600_000 }, records), undefined, "a reused pid (the user's later editor) is not ours");
	assert.equal(ownLaunchFor({ pid: 4100 }, records), undefined, "an unknown start time proves nothing");
	assert.equal(ownLaunchFor({ pid: 4101, startTimeMs: spawnedAtMs + 80 }, records), undefined);
});

test("recording a launch replaces the same pid, drops week-old records and survives a corrupt file", () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "editor-launch-ledger-"));
	try {
		const file = path.join(dir, "launches.json");
		const now = Date.UTC(2026, 9, 28);
		fs.writeFileSync(file, "{not json");
		assert.deepEqual(readLaunchLedger(file), []);
		recordLaunch({ pid: 1, spawnedAtMs: now - 8 * 24 * 3600_000, projectPath: "C:/Old", editorPath: "u" }, file, now - 8 * 24 * 3600_000);
		recordLaunch({ pid: 2, spawnedAtMs: now - 1000, projectPath: "C:/A", editorPath: "u" }, file, now);
		recordLaunch({ pid: 2, spawnedAtMs: now, projectPath: "C:/B", editorPath: "u", useHub: false }, file, now);
		assert.deepEqual(readLaunchLedger(file), [{ pid: 2, spawnedAtMs: now, projectPath: "C:/B", editorPath: "u", useHub: false }]);
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

/** A child_process.spawn stand-in: records the call, reports "spawn" with a pid. */
function fakeSpawn(spawned: string[][], pid = 4321): typeof child_process.spawn {
	return ((file: string, args: readonly string[]) => {
		spawned.push([file, ...args]);
		const child = Object.assign(new EventEmitter(), { pid, unref: () => undefined });
		queueMicrotask(() => child.emit("spawn"));
		return child;
	}) as unknown as typeof child_process.spawn;
}

test("unity_open_project's launch is recorded in the ledger; a relaunch of the user's editor is not", async () => {
	const spawned: string[][] = [];
	const recorded: LaunchRecord[] = [];
	const deps = { spawn: fakeSpawn(spawned), hubRunning: async () => true, environment: async () => ({}), record: (e: LaunchRecord) => recorded.push(e), now: () => 1_000 };
	const own = await spawnEditor("C:/U/Unity.exe", "C:/Game", { recordAsOwn: true }, deps);
	assert.deepEqual(own, { pid: 4321, spawnedAtMs: 1_000, signedInViaHub: true });
	assert.deepEqual(recorded, [{ pid: 4321, spawnedAtMs: 1_000, projectPath: "C:/Game", editorPath: "C:/U/Unity.exe" }], "this is what makes it the agent's own editor");
	assert.deepEqual(spawned[0], ["C:/U/Unity.exe", "-projectPath", "C:/Game", "-useHub", "-hubIPC", "-cloudEnvironment", "production"]);

	await spawnEditor("C:/U/Unity.exe", "C:/Game", { useHub: false, extraArgs: ["-logFile", "C:/l.log"], recordAsOwn: false }, deps);
	assert.equal(recorded.length, 1, "not recorded: the user's editor stays the user's");
	assert.deepEqual(spawned[1], ["C:/U/Unity.exe", "-projectPath", "C:/Game", "-logFile", "C:/l.log"], "its own flags, no Hub sign-in when declined");

	await spawnEditor("C:/U/Unity.exe", "C:/Game", { useHub: false, recordAsOwn: true }, deps);
	assert.equal(recorded.at(-1)?.useHub, false, "a declined Hub sign-in stays declined on the next restart");
});

test("on macOS the editor starts through open, so Unity's own Accessibility grant applies, and its pid is looked up", async () => {
	const exe = "/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/MacOS/Unity";
	const opened: string[][] = [];
	const recorded: LaunchRecord[] = [];
	let listings = 0;
	const spawn = (() => { throw new Error("must not spawn the editor as a child"); }) as unknown as typeof child_process.spawn;
	const deps = {
		spawn, hubRunning: async () => false, environment: async () => ({ PATH: "/usr/bin" }), record: (e: LaunchRecord) => recorded.push(e), now: () => 2_000,
		platform: "darwin" as const, sleep: async () => undefined,
		openApp: async (args: string[]) => { opened.push(args); },
		macProcesses: async () => (++listings, listings < 3 ? "  10     1 /sbin/launchd-thing\n" : `  10     1 /sbin/launchd-thing\n  777     1 ${exe} -projectPath /p/My Game -unityMcpMaxClients 4\n`),
	};
	const result = await spawnEditor(exe, "/p/My Game", { recordAsOwn: true, extraArgs: ["-unityMcpMaxClients", "4"] }, deps);
	assert.deepEqual(result, { pid: 777, spawnedAtMs: 2_000, signedInViaHub: false });
	assert.deepEqual(recorded, [{ pid: 777, spawnedAtMs: 2_000, projectPath: "/p/My Game", editorPath: exe }]);
	const args = opened[0];
	assert.deepEqual(args.slice(0, 3), ["-n", "-a", "/Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app"]);
	assert.deepEqual(args.slice(args.indexOf("--args")), ["--args", "-projectPath", "/p/My Game", "-unityMcpMaxClients", "4"]);
	assert.ok(args.includes("PATH=/usr/bin"));
	assert.ok(args.some((a) => /^UNITY_MCP_EDITOR_LAUNCH_ID=[0-9a-f-]{36}$/.test(a)), "the plugin still reports the launch id");

	await assert.rejects(spawnEditor(exe, "/p/Other", { recordAsOwn: true }, { ...deps, openApp: async () => { throw new Error("LSOpenURLsWithRole() failed"); } }), /with open: LSOpenURLsWithRole/);
	await assert.rejects(spawnEditor(exe, "/p/Never", { recordAsOwn: true }, { ...deps, macProcesses: async () => "" }), /no editor process with these arguments appeared/);
	assert.equal(recorded.length, 1, "a failed launch is never recorded as the agent's editor");
});

test("unity_open_project modes: refresh or restart, confirm only with one of them", () => {
	assert.equal(openProjectMode({}), "open");
	assert.equal(openProjectMode({ refresh: true }), "refresh");
	assert.equal(openProjectMode({ restart: true, confirm: true }), "restart");
	assert.throws(() => openProjectMode({ refresh: true, restart: true }), /not both/);
	assert.throws(() => openProjectMode({ confirm: true }), /confirm only applies/);
});

test("status names the call for the agent's own editor, and asks for the user's OK otherwise", () => {
	const editor = { pid: 500, startTimeMs: 10_000 };
	const ledger: LaunchRecord[] = [{ pid: 500, spawnedAtMs: 9_950, projectPath: "C:/Game", editorPath: "u" }];
	const own = safeModeOwnership("C:/Game", editor, ledger, "win32");
	assert.equal(own.launchedByUnityMcp, true);
	assert.match(String(own.next), /refresh:true\}/);
	assert.doesNotMatch(String(own.next), /confirm/);
	const user = safeModeOwnership("C:/Game", editor, [], "win32");
	assert.equal(user.launchedByUnityMcp, false);
	assert.match(String(user.next), /confirm:true/);
	const mac = safeModeOwnership("C:/Game", editor, ledger, "darwin");
	assert.doesNotMatch(String(mac.next), /unity_open_project \{/, "refresh / restart are Windows-only");
	assert.match(String(mac.next), /Exit Safe Mode/);
	assert.deepEqual(safeModeOwnership("C:/Game", undefined, ledger, "win32"), {}, "no editor known: no claim");
});

test("relaunch keeps the editor's own flags and drops the project, Hub's session (secrets) and -safeMode", () => {
	const kept = relaunchArgs({ commandLine: '"D:\\Unity\\Unity.exe" -projectpath "C:\\Game" -logFile "C:\\logs\\game.log" -useHub -hubIPC -cloudEnvironment production -hubSessionId abc -accessToken SECRET -buildTarget Android -safeMode' });
	assert.deepEqual(kept.args, ["-logFile", "C:\\logs\\game.log", "-buildTarget", "Android"]);
	assert.deepEqual(kept.dropped, ["-useHub", "-hubIPC", "-cloudEnvironment", "-hubSessionId", "-accessToken", "-safeMode"]);
	assert.deepEqual(relaunchArgs({}), { args: [], dropped: [] }, "no readable command line: project only");
});

// ─── refresh / restart ────────────────────────────────────────

const PROJECT = "C:/Game";
const EDITOR_EXE = "C:/Program Files/Unity/Hub/Editor/6000.6.4f1/Editor/Unity.exe";
const STARTED = Date.UTC(2026, 9, 28, 9, 0, 0);
const SAFE_LOG = [
	"Unity Editor version:    6000.6.4f1 (12bfff696524)",
	"Assets/Scripts/Bomb.cs(3,40): error CS1525: Invalid expression term ';'",
	"Safe Mode: Only loading a subset of assemblies",
	"Begin MonoManager ReloadAssembly",
	"Application.AssetDatabase Initial Refresh End",
	"[MODES] ModeService[none].Initialize",
	"[MODES] ModeService[default].ChangeMode(safe_mode)",
	"[Project] Loading completed in 38.377 seconds",
].join("\n");
/** The same session after a refresh left Safe Mode, now in a routine domain reload (port file deleted for a moment). */
const LEFT_SAFE_MODE_LOG = [
	SAFE_LOG,
	"[ScriptCompilation] Requested script compilation because: AssetDatabase observed changes in script compilation related files",
	"*** Tundra build success (0.51 seconds), 5 items updated, 356 evaluated",
	"Reloading assemblies after forced synchronous recompile.",
	"Begin MonoManager ReloadAssembly",
	"[MODES] ModeService[none].Initialize",
	"[UnityMCP] Listening on 127.0.0.1:52720",
	"Reloading assemblies due to reload request.",
	"Begin MonoManager ReloadAssembly",
	"[UnityMCP] Stopped",
].join("\n");

const safeModePrompt = (pid: number): StartupDialog => ({
	handle: "77", processId: pid, title: "Enter Safe Mode?", message: "The project you are opening contains compilation errors.", textComplete: true, kind: "safe_mode_prompt", id: "win32-host:x",
	buttons: [{ handle: "1", index: 0, label: "Enter Safe Mode", isDefault: true }, { handle: "2", index: 1, label: "Ignore", isDefault: false }, { handle: "3", index: 2, label: "Quit", isDefault: false }],
});

interface Fake {
	deps: RecoveryDeps;
	calls: string[];
	ledger: LaunchRecord[];
	clock: { now: number };
	state: { log: string; port: PortFileInfo | undefined; alive: Set<number>; dialogs: StartupDialog[]; processes: EditorProcessInfo[] };
}

/** A Windows host with one editor for PROJECT in Safe Mode; tests tweak what the polls see. */
function fake(options: { own?: boolean; processes?: EditorProcessInfo[]; onSleep?: (f: Fake) => void } = {}): Fake {
	const clock = { now: STARTED + 60_000 };
	const ledger: LaunchRecord[] = options.own === false ? [] : [{ pid: 500, spawnedAtMs: STARTED - 50, projectPath: PROJECT, editorPath: EDITOR_EXE }];
	const calls: string[] = [];
	const processes = options.processes ?? [{ pid: 500, commandLine: `"${EDITOR_EXE}" -projectPath C:/Game`, executablePath: EDITOR_EXE, startTimeMs: STARTED }];
	const state = { log: SAFE_LOG, port: undefined as PortFileInfo | undefined, alive: new Set([500]), dialogs: [] as StartupDialog[], processes };
	const f: Fake = { calls, ledger, clock, state, deps: undefined as unknown as RecoveryDeps };
	f.deps = {
		listProcesses: async () => state.processes,
		portFile: () => state.port,
		logPath: () => "C:/Game/Logs/Editor.log",
		readLog: (_file, from) => ({ size: state.log.length, text: from === undefined ? state.log : state.log.slice(from > state.log.length ? 0 : from) }),
		logSize: () => state.log.length,
		safeMode: detectSafeMode,
		scriptlessErrors: detectScriptlessCompileErrors,
		compileErrors: parseCompileErrors,
		dialogs: async (pid) => state.dialogs.filter((d) => d.processId === pid),
		pressButton: async (d, index) => {
			calls.push(`press:${d.buttons[index].label}`);
			state.dialogs = [];
		},
		handoff: async (pid, projectName) => {
			calls.push(`handoff:${pid}:${projectName}`);
			return { ok: true, activated: true, technique: "AttachThreadInput", heldMs: 900, refreshSeen: true, restored: true, windowTitle: "Game - SAFE MODE - 6000.6.4f1 <DX12>" };
		},
		close: async (pid, projectName) => {
			calls.push(`close:${pid}:${projectName}`);
			return { ok: true, posted: true };
		},
		alive: (pid) => state.alive.has(pid),
		wake: async () => undefined,
		resolveEditorPath: () => "C:/resolved/Unity.exe",
		launch: async (editorPath, projectPath, launch) => {
			calls.push(`launch:${editorPath}|${projectPath}|${String(launch.useHub)}|${launch.recordAsOwn ? "own" : "not-own"}|${(launch.extraArgs ?? []).join(" ")}`);
			state.alive.add(900);
			state.processes = [{ pid: 900, commandLine: `"${editorPath}" -projectPath ${projectPath}`, executablePath: editorPath, startTimeMs: clock.now + 40 }];
			if (launch.recordAsOwn) ledger.push({ pid: 900, spawnedAtMs: clock.now, projectPath, editorPath, ...(launch.useHub === false && { useHub: false as const }) });
			return { pid: 900, spawnedAtMs: clock.now, signedInViaHub: launch.useHub !== false };
		},
		ledger: { read: () => ledger },
		now: () => clock.now,
		sleep: async (ms) => {
			clock.now += ms;
			options.onSleep?.(f);
		},
	};
	return f;
}

const code = (expected: string) => (error: unknown) => (error as { code?: string }).code === expected;

test("refresh and restart refuse, touching nothing, unless the project's editor is stuck right now", async () => {
	for (const mode of ["refresh", "restart"] as const) {
		const none = fake({ processes: [] });
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, none.deps), code("EDITOR_NOT_RUNNING"));

		const plugin = fake();
		plugin.state.port = { port: 5000, project: PROJECT, state: "ready" };
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, plugin.deps), (e: Error) => code("NOT_IN_SAFE_MODE")(e) && /refresh_assets/.test(e.message));

		const loading = fake();
		loading.state.log = "Unity Editor version:    6000.6.4f1\n[Package Manager] resolving";
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, loading.deps), (e: Error) => code("NOT_IN_SAFE_MODE")(e) && /unity_get_status/.test(e.message));

		const prompt = fake();
		prompt.state.dialogs = [safeModePrompt(500)];
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, prompt.deps), (e: Error & { data?: { dialogs?: unknown[] } }) => code("DIALOG_OPEN")(e) && e.data?.dialogs?.length === 1);

		// The plugin comes back while the checks run (a reload finishing): still nothing is touched.
		const late = fake();
		late.deps.dialogs = async () => {
			late.state.port = { port: 5000, project: PROJECT, state: "settling" };
			return [];
		};
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, late.deps), code("NOT_IN_SAFE_MODE"));

		for (const f of [none, plugin, loading, prompt, late]) assert.deepEqual(f.calls, [], `${mode}: nothing focused, closed or launched`);
	}
});

test("an editor that left Safe Mode earlier is not stuck while a domain reload hides its port file", async () => {
	// Seen live: after refresh → plugin_loaded, a RequestScriptReload deleted the
	// port file for a moment, and the old Safe Mode lines were still in the log.
	for (const mode of ["refresh", "restart"] as const) {
		const healthy = fake();
		healthy.state.log = LEFT_SAFE_MODE_LOG;
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, healthy.deps), code("NOT_IN_SAFE_MODE"));
		assert.deepEqual(healthy.calls, [], `${mode}: the healthy editor is not focused or closed`);
	}
});

test("an editor answered Ignore with no earlier good compile (no plugin, compile errors, not Safe Mode) is handled too", async () => {
	const ignoredLog = [
		'-r:"C:/Program Files/Unity/Hub/Editor/6000.6.4f1/Editor/Data/Managed/UnityEngine/UnityEditor.SafeModeModule.dll"',
		"Assets/Scripts/Bomb.cs(3,40): error CS1525: Invalid expression term ';'",
		"Begin MonoManager ReloadAssembly",
		"Application.AssetDatabase Initial Refresh End",
		"[Project] Loading completed in 21.0 seconds",
	].join("\n");
	const f = fake({ onSleep: (s) => { if (s.calls.includes("handoff:500:Game")) s.state.port = { port: 5003, project: PROJECT, state: "settling" }; } });
	f.state.log = ignoredLog;
	const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, f.deps);
	assert.equal(result.startedFrom, "compile_errors");
	assert.equal(result.outcome, "plugin_loaded");

	const user = fake({ own: false });
	user.state.log = ignoredLog;
	await assert.rejects(recoverFromSafeMode("refresh", { projectPath: PROJECT }, user.deps), (e: Error) => code("CONFIRM_REQUIRED")(e) && /click into it/.test(e.message) && !/Exit Safe Mode/.test(e.message));

	// Still starting: the plugin (from an older good compile) has not loaded YET — not stuck.
	const starting = fake();
	starting.state.log = ignoredLog.split("\n").slice(0, 3).join("\n");
	await assert.rejects(recoverFromSafeMode("refresh", { projectPath: PROJECT }, starting.deps), code("NOT_IN_SAFE_MODE"));
	// The plugin loaded from an older compile after those errors: not stuck either.
	const loaded = fake();
	loaded.state.log = `${ignoredLog}\n[UnityMCP] Listening on 127.0.0.1:52720`;
	await assert.rejects(recoverFromSafeMode("restart", { projectPath: PROJECT }, loaded.deps), code("NOT_IN_SAFE_MODE"));
	assert.deepEqual([...starting.calls, ...loaded.calls], []);
});

test("the user's own editor (no launch record) is only refreshed or restarted with confirm:true", async () => {
	for (const mode of ["refresh", "restart"] as const) {
		const user = fake({ own: false });
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, user.deps), (e: Error & { data?: Record<string, unknown> }) =>
			code("CONFIRM_REQUIRED")(e) && /ask the user/i.test(e.message) && /Exit Safe Mode/.test(e.message) && e.data?.launchedByUnityMcp === false);
		assert.deepEqual(user.calls, [], `${mode}: refused before any window was touched`);
	}
	const confirmed = fake({ own: false, onSleep: (f) => { if (f.calls.includes("handoff:500:Game")) f.state.port = { port: 5001, project: PROJECT, state: "settling" }; } });
	const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT, confirm: true }, confirmed.deps);
	assert.equal(result.owner, "user (confirm:true)");
	assert.equal(result.outcome, "plugin_loaded");
});

test("refresh hands the foreground to the editor's main window once and reports the plugin coming back", async () => {
	const f = fake({ onSleep: (s) => { if (s.clock.now > STARTED + 63_000) s.state.port = { port: 5001, project: PROJECT, state: "settling" }; } });
	const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, f.deps);
	assert.deepEqual(f.calls, ["handoff:500:Game"], "the project folder name picks the main window, not a floating panel");
	assert.equal(result.refreshed, true);
	assert.equal(result.owner, "unity-mcp");
	assert.equal(result.outcome, "plugin_loaded");
	assert.equal(result.editorState, "settling");
	assert.equal(result.windowTitle, "Game - SAFE MODE - 6000.6.4f1 <DX12>");
	assert.deepEqual(result.foreground, { technique: "AttachThreadInput", heldMs: 900, refreshSeen: true, restored: true });
});

test("refresh of an editor that already is the foreground window reports the bounce: where to, how long away, and that it keeps the foreground", async () => {
	// Live (5.9 smoke): Unity took the foreground at startup and kept it after 'Enter Safe Mode?'.
	const f = fake({ onSleep: (s) => { if (s.calls.includes("handoff:500:Game")) s.state.port = { port: 5002, project: PROJECT, state: "reloading" }; } });
	f.deps.handoff = async (pid, projectName) => {
		f.calls.push(`handoff:${pid}:${projectName}`);
		return {
			ok: true, activated: true, technique: "bounced", heldMs: 2177, bounces: 1, lostForegroundMs: 527, bouncedTo: "desktop", bouncedToProcess: "explorer", returnedBy: "AttachThreadInput",
			refreshSeen: true, restored: true, wasMinimized: false, windowTitle: "Game - SAFE MODE - 6000.6.4f1 <DX12>",
			note: "The editor already was the foreground window: it went to the desktop for a moment and came back so Unity saw an activation, and it keeps the foreground.",
		};
	};
	const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, f.deps);
	assert.deepEqual(f.calls, ["handoff:500:Game"]);
	assert.equal(result.refreshed, true);
	assert.equal(result.outcome, "plugin_loaded");
	assert.deepEqual(result.foreground, {
		technique: "bounced", heldMs: 2177, bounces: 1, lostForegroundMs: 527, bouncedTo: "desktop", bouncedToProcess: "explorer", returnedBy: "AttachThreadInput",
		refreshSeen: true, restored: true,
		note: "The editor already was the foreground window: it went to the desktop for a moment and came back so Unity saw an activation, and it keeps the foreground.",
	});
});

test("a bounce that does not get the foreground back is no refresh, and says why", async () => {
	const cases: Array<[string, string, RegExp]> = [
		["moved-on", "Another app took the foreground while the editor was on the desktop for a moment; it was left there.", /went to the desktop for a moment[\s\S]*another app took the foreground meanwhile[\s\S]*did not come back and did not refresh/],
		["not-back", "Windows refused to give the foreground back to the editor after a moment on the desktop; the desktop has it.", /went to the desktop for a moment[\s\S]*Windows did not give the foreground back to it \(foreground\.note\)/],
	];
	for (const [reason, note, message] of cases) {
		const f = fake();
		f.deps.handoff = async () => ({ ok: false, activated: false, technique: "bounced", reason, heldMs: 400, bounces: 1, lostForegroundMs: 380, bouncedTo: "desktop", bouncedToProcess: "explorer", refreshSeen: false, restored: false, note });
		const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, f.deps);
		assert.equal(result.refreshed, false);
		assert.equal(result.outcome, undefined, "no wait for a refresh that cannot come");
		assert.match(String(result.message), message, reason);
		assert.equal((result.foreground as Record<string, unknown>).note, note);
		assert.equal((result.foreground as Record<string, unknown>).lostForegroundMs, 380);
	}
	// Another app took the foreground before anything was handed away: no "away for a moment" claim.
	const first = fake();
	first.deps.handoff = async () => ({ ok: false, activated: false, technique: "already", reason: "moved-on", heldMs: 30, refreshSeen: false, restored: false, note: "Another app took the foreground from the editor meanwhile; it was left there." });
	const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, first.deps);
	assert.equal(result.refreshed, false);
	assert.equal(result.outcome, undefined);
	assert.match(String(result.message), /^Another app took the foreground before the editor could be refreshed[\s\S]*nothing was changed/);
	assert.doesNotMatch(String(result.message), /desktop|for a moment/);
});

test("an editor in front that the desktop could not take the foreground from: no_refresh at once, whatever waitMs", async () => {
	for (const waitMs of [0, 5_000, 60_000]) {
		const f = fake();
		f.deps.handoff = async () => ({
			ok: false, activated: false, technique: "already", reason: "no-activation", heldMs: 3, refreshSeen: false, restored: true,
			note: "The editor already was the foreground window, and the desktop could not take the foreground for a moment, so Unity saw no activation; it keeps the foreground.",
		});
		let slept = 0;
		f.deps.sleep = async (ms) => { slept += ms; };
		const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT, waitMs }, f.deps);
		assert.equal(result.refreshed, false);
		assert.equal(result.outcome, "no_refresh", `waitMs ${waitMs}: never "pending" for a refresh that cannot come`);
		assert.equal(result.waitedMs, 0);
		assert.equal(slept, 0, "no wait at all");
		assert.equal((result.foreground as Record<string, unknown>).technique, "already");
		assert.equal((result.foreground as Record<string, unknown>).restored, true);
		assert.match(String(result.message), /already was the foreground window, and the desktop could not take the foreground[\s\S]*restart:true/);
	}
	// An activated handoff that found the editor in front just then (technique "already") is no desktop's fault.
	const late = fake();
	late.deps.handoff = async () => ({ ok: true, activated: true, technique: "already", heldMs: 5000, refreshSeen: false, restored: false });
	const result = await recoverFromSafeMode("refresh", { projectPath: PROJECT, waitMs: 60_000 }, late.deps);
	assert.equal(result.outcome, "no_refresh");
	assert.doesNotMatch(String(result.message), /desktop/);
});

test("refresh tells new compile errors (still Safe Mode) apart from no refresh at all", async () => {
	const stillBroken = fake({ onSleep: (s) => {
		if (!s.state.log.includes("CS0103")) s.state.log += "\n[ScriptCompilation] Requested script compilation because: AssetDatabase observed changes\nAssets/Scripts/Bomb.cs(3,30): error CS0103: The name 'Boom' does not exist";
	} });
	const broken = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, stillBroken.deps);
	assert.equal(broken.outcome, "still_in_safe_mode");
	assert.deepEqual(broken.compileErrors, ["Assets/Scripts/Bomb.cs(3,30): error CS0103: The name 'Boom' does not exist"], "only the new compile's errors, not the startup ones");
	assert.equal(detectSafeMode(stillBroken.state.log).detected, true, "a failed refresh in Safe Mode is still Safe Mode");

	const silent = await recoverFromSafeMode("refresh", { projectPath: PROJECT, waitMs: 60_000 }, fake().deps);
	assert.equal(silent.outcome, "no_refresh");
	assert.match(String(silent.message), /restart:true/);

	const refused = fake();
	refused.deps.handoff = async () => ({ ok: false, activated: false, note: "Windows did not give the editor the foreground; nothing changed." });
	const notActivated = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, refused.deps);
	assert.equal(notActivated.refreshed, false);
	assert.equal(notActivated.outcome, undefined, "no wait when nothing happened");

	const noMain = fake();
	noMain.deps.handoff = async () => ({ ok: false, reason: "no-main-window", message: "That Unity process shows no editor main window", windowTitles: ["Game"] });
	const panelOnly = await recoverFromSafeMode("refresh", { projectPath: PROJECT }, noMain.deps);
	assert.equal(panelOnly.refreshed, false);
	assert.match(String(panelOnly.message), /main window was not found/);
});

test("restart closes the editor, waits for it to exit and reopens the project with the same editor, recorded as ours", async () => {
	const f = fake({ onSleep: (s) => {
		if (s.calls.includes("close:500:Game") && s.clock.now > STARTED + 62_000) s.state.alive.delete(500);
		if (s.state.alive.has(900) && s.clock.now > STARTED + 70_000 && s.state.dialogs.length === 0) s.state.dialogs = [safeModePrompt(900)];
	} });
	const result = await recoverFromSafeMode("restart", { projectPath: PROJECT }, f.deps);
	assert.deepEqual(f.calls, ["close:500:Game", `launch:${EDITOR_EXE}|${PROJECT}|undefined|own|`]);
	assert.equal(result.restarted, true);
	assert.equal(result.previousProcessId, 500);
	assert.equal(result.processId, 900);
	assert.equal(result.outcome, "dialog", "errors remain: the new editor asks Enter Safe Mode? again");
	assert.match(String(result.message), /answer Ignore/);
	assert.match(String(result.foregroundNote), /does not give the foreground back/);
	assert.equal(f.ledger.at(-1)?.pid, 900, "the relaunched editor is ours too (it replaced ours)");
	assert.ok(ownLaunchFor({ pid: 900, startTimeMs: f.ledger.at(-1)!.spawnedAtMs + 40 }, f.ledger));
});

test("a confirmed restart of the user's editor does not make the new editor the agent's", async () => {
	const user = fake({ own: false, processes: [{ pid: 500, commandLine: '"D:/Unity/6000.6.4f1/Unity.exe" -projectpath C:/Game -logFile C:/logs/game.log -useHub -hubIPC -accessToken SECRET', executablePath: "D:/Unity/6000.6.4f1/Unity.exe", startTimeMs: STARTED }], onSleep: (s) => {
		if (s.calls.includes("close:500:Game")) s.state.alive.delete(500);
	} });
	const confirmed = await recoverFromSafeMode("restart", { projectPath: PROJECT, confirm: true, useHub: false }, user.deps);
	assert.equal(confirmed.restarted, true);
	assert.deepEqual(user.calls, ["close:500:Game", "launch:D:/Unity/6000.6.4f1/Unity.exe|C:/Game|false|not-own|-logFile C:/logs/game.log"], "its own executable and flags");
	assert.deepEqual(confirmed.relaunchArgs, ["-logFile", "C:/logs/game.log"]);
	assert.ok(!JSON.stringify(confirmed).includes("SECRET"), "Hub's session token is neither passed on nor reported");
	assert.deepEqual(user.ledger, [], "not recorded as unity-mcp's");

	// The relaunched editor (pid 900) lands in Safe Mode again: the next refresh / restart needs the user's OK again.
	user.state.log = SAFE_LOG;
	for (const mode of ["refresh", "restart"] as const) {
		await assert.rejects(recoverFromSafeMode(mode, { projectPath: PROJECT }, user.deps), (e: Error & { data?: Record<string, unknown> }) => code("CONFIRM_REQUIRED")(e) && e.data?.processId === 900);
	}
	assert.equal(user.calls.length, 2, "nothing touched after the confirmed restart");
});

test("restart treats waitMs as the whole call's budget, closing included", async () => {
	// Closing takes 25 s of a 30 s budget: about 5 s are left to watch the new editor.
	const slow = fake({ onSleep: (s) => { if (s.calls.includes("close:500:Game") && s.clock.now >= STARTED + 85_000) s.state.alive.delete(500); } });
	const started = slow.clock.now;
	const result = await recoverFromSafeMode("restart", { projectPath: PROJECT, waitMs: 30_000 }, slow.deps);
	assert.equal(result.restarted, true);
	assert.equal(result.outcome, "pending");
	assert.ok(slow.clock.now - started <= 31_000, `the call took ${slow.clock.now - started} ms`);

	// Closing alone takes longer than the budget: the new editor is reported right after its launch.
	const slower = fake({ onSleep: (s) => { if (s.calls.includes("close:500:Game") && s.clock.now >= STARTED + 100_000) s.state.alive.delete(500); } });
	const late = await recoverFromSafeMode("restart", { projectPath: PROJECT }, slower.deps);
	assert.equal(late.outcome, "pending");
	assert.equal(late.waitedMs, 0);
	assert.ok(slower.clock.now - STARTED - 60_000 <= CLOSE_TIMEOUT_MS);
});

test("restart never discards work: a save prompt on close is cancelled and nothing is relaunched", async () => {
	const f = fake({ onSleep: (s) => {
		if (s.calls.includes("close:500:Game") && s.calls.length === 1) s.state.dialogs = [{ handle: "88", processId: 500, title: "Scene(s) Have Been Modified", message: "Do you want to save the changes you made in the scenes?", textComplete: true, buttons: [{ handle: "1", index: 0, label: "Save", isDefault: true }, { handle: "2", index: 1, label: "Don't Save", isDefault: false }, { handle: "3", index: 2, label: "Cancel", isDefault: false }] }];
	} });
	const result = await recoverFromSafeMode("restart", { projectPath: PROJECT }, f.deps);
	assert.deepEqual(f.calls, ["close:500:Game", "press:Cancel"]);
	assert.equal(result.restarted, false);
	assert.equal(result.aborted, true);
	assert.match(String(result.message), /nothing was saved or discarded/);
});

test("restart never kills an editor that does not exit", async () => {
	const stuck = fake();
	const result = await recoverFromSafeMode("restart", { projectPath: PROJECT }, stuck.deps);
	assert.equal(result.restarted, false);
	assert.equal(result.stillRunning, true);
	assert.deepEqual(stuck.calls, ["close:500:Game"]);
	assert.match(String(result.message), /not killed/);

	const noMain = fake();
	noMain.deps.close = async () => ({ ok: false, reason: "no-main-window", message: "That Unity process shows no editor main window", windowTitles: ["Game"] });
	await assert.rejects(recoverFromSafeMode("restart", { projectPath: PROJECT }, noMain.deps), (e: Error & { data?: Record<string, unknown> }) => code("CLOSE_FAILED")(e) && Array.isArray(e.data?.windowTitles));
});
