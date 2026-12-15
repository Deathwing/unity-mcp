import "./test-temp.js";
import assert from "node:assert/strict";
import type * as child_process from "node:child_process";
import * as path from "node:path";
import test from "node:test";
import {
	classifyDiscoveryAccess,
	classifySafeModeErrorFiles,
	BUILD_SYSTEM_FAILURE_FIX,
	detectSafeMode,
	detectScriptlessBuildFailure,
	detectScriptlessCompileErrors,
	pickEditorLogScope,
	probeLoopback,
	SAFE_MODE_FIX,
	safeModeCheckApplies,
	safeModeNextStep,
	scriptlessCompileErrorsStatus,
	stripExtendedLogPrefix,
	type LoopbackConnector,
} from "./local-tools.js";

// ─── Safe Mode errors vs files fixed since ────────────────────

test("Safe Mode error files are paired with whether they changed after the session compiled", () => {
	const compiledAt = Date.UTC(2026, 9, 21, 10, 0, 0);
	const mtimes: Record<string, number> = {
		[path.join("C:/Game", "Assets/Scripts/EnemySpawner.cs")]: compiledAt + 60_000,
		[path.join("C:/Game", "Assets/Scripts/Player.cs")]: compiledAt - 60_000,
	};
	const stat = (file: string) => mtimes[file] ?? null;
	const errors = [
		"Assets/Scripts/EnemySpawner.cs(1,1): error CS1056: Unexpected character",
		"Assets/Scripts/EnemySpawner.cs(4,2): error CS1002: ; expected",
		"Assets/Scripts/Player.cs(12,5): error CS0246: The type 'Foo' could not be found",
	];
	const mixed = classifySafeModeErrorFiles(errors, "C:/Game", compiledAt, stat);
	assert.deepEqual(mixed.errorFiles, [
		{ file: "Assets/Scripts/EnemySpawner.cs", modifiedAfterCompile: true },
		{ file: "Assets/Scripts/Player.cs", modifiedAfterCompile: false },
	]);
	assert.equal(mixed.probablyFixed, undefined, "Player.cs was not touched since");
	assert.equal(mixed.compiledAt, new Date(compiledAt).toISOString());

	const fixed = classifySafeModeErrorFiles(errors.slice(0, 2), "C:/Game", compiledAt, stat);
	assert.equal(fixed.probablyFixed, true, "every named file changed after the compile");
	assert.deepEqual(classifySafeModeErrorFiles(errors, "C:/Game", undefined, stat).errorFiles?.[0], { file: "Assets/Scripts/EnemySpawner.cs" }, "no compile time: no claim");
	assert.deepEqual(classifySafeModeErrorFiles(["error CS0001: no file"], "C:/Game", compiledAt, stat), {});
});

test("the Safe Mode fix never sends the agent to a recompile that cannot run there, and names Ignore", () => {
	assert.doesNotMatch(SAFE_MODE_FIX, /unity_cli \{|'cmd','recompile'/, "com.unity.pipeline is a package: not loaded in Safe Mode");
	assert.match(SAFE_MODE_FIX, /Exit Safe Mode/);
	assert.match(SAFE_MODE_FIX, /answer Ignore/);
	assert.match(SAFE_MODE_FIX, /unity_open_project \{projectPath, refresh:true\}/, "the tool-driven way out is named");
});

test("Safe Mode's next step refreshes the agent's own editor and asks the user for theirs", () => {
	const own = safeModeNextStep("C:/Game", true, "win32");
	assert.match(own, /unity_open_project \{projectPath:"C:\/Game", refresh:true\}/);
	assert.doesNotMatch(own, /confirm:true/);
	const user = safeModeNextStep("C:/Game", false, "win32");
	assert.match(user, /ask the user to click 'Exit Safe Mode'/);
	assert.match(user, /with their OK, unity_open_project \{projectPath:"C:\/Game", refresh:true, confirm:true\}/);
});
import {
	listPipelineInstancesViaCli,
	resetRecompileState,
	resetUnityCliCache,
	setUnityCliLauncher,
	setUnityCliEnvironmentLoader,
	type UnityCliLauncher,
} from "./unity-cli.js";

// ─── detectSafeMode ───────────────────────────────────────────

const BANNER = "Unity Editor version:  6000.2.3f1 (abcdef123456)";
const CS_ERROR = "Assets/Scripts/Player.cs(12,5): error CS1002: ; expected";

test("detectSafeMode: Safe Mode marker plus CS errors in the current session is detected", () => {
	const log = [
		BANNER,
		"[Package Manager] Done resolving packages",
		"Entering Safe Mode: scripts have compile errors",
		CS_ERROR,
		CS_ERROR,
		"Assets/Scripts/Enemy.cs(3,1): error CS0246: The type or namespace name 'Foo' could not be found",
	].join("\n");
	const result = detectSafeMode(log);
	assert.equal(result.detected, true);
	// Evidence is deduplicated, capped and trimmed.
	assert.ok(result.evidence.length >= 2 && result.evidence.length <= 5);
	assert.ok(result.evidence.some((line) => /Safe Mode/.test(line)));
	assert.ok(result.evidence.some((line) => /error CS1002/.test(line)));
	assert.equal(result.evidence.filter((line) => line === CS_ERROR).length, 1);
	assert.ok(result.evidence.every((line) => line.length <= 200));
});

test("detectSafeMode: the -safeMode launch flag counts as a marker", () => {
	const log = [BANNER, "COMMAND LINE ARGUMENTS: Unity.exe -projectPath D:\\game -safeMode", CS_ERROR].join("\n");
	assert.equal(detectSafeMode(log).detected, true);
});

test("detectSafeMode: a new editor-version banner resets the evidence", () => {
	// A previous session was in Safe Mode; the current session is clean.
	const log = [
		BANNER,
		"Entering Safe Mode",
		CS_ERROR,
		BANNER,
		"[ScriptCompilation] Requested script compilation",
		"Finished compiling graph: 12 nodes",
	].join("\n");
	const result = detectSafeMode(log);
	assert.equal(result.detected, false);
	assert.deepEqual(result.evidence, []);
});

test("detectSafeMode: Unity's own Safe Mode entry needs no CS errors (a startup compile the build system cancelled); a loose mention still does", () => {
	// macOS, 6000.6.4f1: the editor started while a just-finished batch run's bee_backend was still running.
	const cancelled = [
		BANNER,
		"Starting: /Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/Resources/BuildPipeline/bee_backend --ipc ScriptAssemblies",
		"Internal build system error. Request cancelled while reading the binlog.",
		"The backend process appears to still be running.",
		"AssetDatabase: script compilation time: 0.747068s",
		"Safe Mode: Only loading a subset of assemblies",
		"Begin MonoManager ReloadAssembly",
		"Scripting: successfully reloaded assembly",
	];
	const result = detectSafeMode(cancelled.join("\n"));
	assert.equal(result.detected, true);
	assert.deepEqual(result.evidence, ["Safe Mode: Only loading a subset of assemblies", "Internal build system error. Request cancelled while reading the binlog."]);
	assert.equal(detectSafeMode([...cancelled, "Reloading assemblies after forced synchronous recompile.", "[UnityMCP] Listening on 127.0.0.1:52719"].join("\n")).detected, false, "left Safe Mode");
	const exited = [
		...cancelled,
		"User-requested exit Safe Mode (RequestPartialScriptReload called).",
		"UnityEngine.StackTraceUtility:ExtractStackTrace () (at /Users/bokken/build/output/unity/unity/Runtime/Export/Scripting/StackTrace.cs:23)",
		"UnityEditor.SafeModeToolbarWindow:TryForceExitSafeMode () (at /Users/bokken/build/output/unity/unity/Modules/SafeMode/SafeModeToolbarWindow.cs:72)",
		"[ScriptCompilation] Requested script compilation because: Exiting safe mode",
		"Internal build system error. Request cancelled while reading the binlog.",
	];
	assert.deepEqual(detectSafeMode(exited.join("\n")), { detected: false, evidence: [] }, "'Exit Safe Mode' clicked: out of Safe Mode even when the compile after it fails");
	assert.equal(detectSafeMode([BANNER, "COMMAND LINE ARGUMENTS: Unity -projectPath /p -safeMode"].join("\n")).detected, false, "the launch flag alone is no proof");
	assert.equal(detectSafeMode([BANNER, "Safe Mode is mentioned in a user log line"].join("\n")).detected, false);
});

test("detectScriptlessBuildFailure: a build-system failure after 'Exit Safe Mode' with no script load after it, and only then", () => {
	// macOS, 6000.6.4f1: a stale Library/Bee failed the startup compile and every recompile after 'Exit Safe Mode'.
	const exited = [
		BANNER,
		"Internal build system error. Request cancelled while reading the binlog.",
		"Safe Mode: Only loading a subset of assemblies",
		"User-requested exit Safe Mode (RequestPartialScriptReload called).",
		"UnityEditor.SafeModeToolbarWindow:TryForceExitSafeMode () (at /Users/bokken/build/output/unity/unity/Modules/SafeMode/SafeModeToolbarWindow.cs:72)",
		"[ScriptCompilation] Requested script compilation because: Exiting safe mode",
		"Internal build system error. Request cancelled while reading the binlog.",
		"The backend process appears to still be running.",
		"Caught exception:",
		"AssetDatabase: script compilation time: 0.747068s",
	];
	assert.deepEqual(detectScriptlessBuildFailure(exited.join("\n")), [
		"Internal build system error. Request cancelled while reading the binlog.",
		"The backend process appears to still be running.",
		"Caught exception:",
	]);
	assert.equal(detectSafeMode(exited.join("\n")).detected, false, "out of Safe Mode, so this is the only explanation");
	assert.deepEqual(detectScriptlessBuildFailure([...exited, "Reloading assemblies after forced synchronous recompile.", "[UnityMCP] Listening on 127.0.0.1:52719"].join("\n")), [], "a later compile loaded the scripts");
	assert.deepEqual(detectScriptlessBuildFailure([...exited, CS_ERROR].join("\n")), [], "C# errors are the compile-error path's");
	const startup = [BANNER, "[ScriptCompilation] Requested script compilation", "Internal build system error. Request cancelled while reading the binlog."];
	assert.deepEqual(detectScriptlessBuildFailure(startup.join("\n")), [], "startup may still retry or enter Safe Mode");
	assert.equal(detectScriptlessBuildFailure([...startup, "[Project] Loading completed in 12.3 seconds"].join("\n")).length, 1);
	assert.match(BUILD_SYSTEM_FAILURE_FIX, /Library\/Bee/);
});

test("detectSafeMode: CS errors without a Safe Mode marker are just compile errors", () => {
	const log = [BANNER, "[ScriptCompilation] Requested script compilation", CS_ERROR].join("\n");
	assert.equal(detectSafeMode(log).detected, false);
});

test("detectSafeMode: Unity 6.6's compiler reference to SafeModeModule.dll is not a marker, its real Safe Mode lines are", () => {
	// Every compile in a 6.6 Editor.log dumps its references; one is UnityEditor.SafeModeModule.dll.
	// An editor whose startup compile failed and was answered Ignore is not in Safe Mode.
	const reference = '-r:"C:/Program Files/Unity/Hub/Editor/6000.6.4f1/Editor/Data/Managed/UnityEngine/UnityEditor.SafeModeModule.dll"';
	const ignored = ["[Package Manager] Done resolving packages in 0.98 seconds", reference, "Assets\\Tests\\Probe.cs(2,44): error CS1525: Invalid expression term ';'"].join("\n");
	assert.equal(detectSafeMode(ignored).detected, false);
	const entered = [ignored, "Safe Mode: Only loading a subset of assemblies", "[MODES] ModeService[default].ChangeMode(safe_mode)"].join("\n");
	const result = detectSafeMode(entered);
	assert.equal(result.detected, true);
	assert.ok(!result.evidence.some((line) => /SafeModeModule/.test(line)));
});

test("detectSafeMode: an editor that left Safe Mode is not in it again while a reload hides its port file", () => {
	// An Editor.log from 6000.6 (no banner): Safe Mode at startup, a refresh compiled cleanly, later a reload request.
	const session = [
		"Assets\\Tests\\ReviewProbe.cs(2,50): error CS1525: Invalid expression term ';'",
		"Safe Mode: Only loading a subset of assemblies",
		"Begin MonoManager ReloadAssembly",
		"Application.AssetDatabase Initial Refresh End",
		"[MODES] ModeService[none].Initialize",
		"[MODES] ModeService[default].ChangeMode(safe_mode)",
		"[Project] Loading completed in 38.377 seconds",
	];
	assert.equal(detectSafeMode(session.join("\n")).detected, true, "the ModeService line before the Safe Mode switch is not a script load");
	const failedRefresh = [...session, "[ScriptCompilation] Requested script compilation because: AssetDatabase observed changes", "Assets\\Tests\\ReviewProbe.cs(2,30): error CS0103: The name 'x' does not exist"];
	assert.equal(detectSafeMode(failedRefresh.join("\n")).detected, true, "a failed refresh keeps it in Safe Mode");
	const left = [...session, "*** Tundra build success (0.51 seconds)", "Reloading assemblies after forced synchronous recompile.", "[UnityMCP] Port 52719 failed (in use), trying next…", "Reloading assemblies due to reload request.", "[UnityMCP] Stopped"];
	const result = detectSafeMode(left.join("\n"));
	assert.equal(result.detected, false);
	assert.ok(!result.evidence.some((line) => /Safe Mode/.test(line)), "the old marker is no evidence");
	assert.equal(detectSafeMode([...left, "Safe Mode is mentioned in a user log line"].join("\n")).detected, true, "a marker after the last load still counts (conservative)");
});

test("detectSafeMode: extended logging (-timestamps / UNITY_EXT_LOGGING) prefixes every line, and the load order still counts", () => {
	// Unity's format: "%i-%02i-%02iT%02i:%02i:%02i.%03iZ|0x%llx|%s".
	let ms = 0;
	const stamp = (lines: string[]) => lines.map((line) => `2026-10-28T10:00:${String(10 + Math.floor(ms / 1000)).padStart(2, "0")}.${String(ms++ % 1000).padStart(3, "0")}Z|0x5a3c|${line}`);
	const stuck = [
		"Assets/Scripts/Bomb.cs(3,30): error CS0103: The name 'Boom' does not exist in the current context",
		"Safe Mode: Only loading a subset of assemblies",
		"Application.AssetDatabase Initial Refresh End",
		"[Project] Loading completed in 21.0 seconds",
	];
	assert.equal(detectSafeMode(stamp(stuck).join("\n")).detected, true, "the stuck Safe Mode editor is still detected");
	const left = [...stuck, "Reloading assemblies after forced synchronous recompile.", "[UnityMCP] Listening on 127.0.0.1:52720", "Reloading assemblies due to reload request.", "[UnityMCP] Stopped"];
	const result = detectSafeMode(stamp(left).join("\n"));
	assert.equal(result.detected, false, "an editor that left Safe Mode is not in it again during a later reload");
	assert.deepEqual(result.evidence.filter((line) => /Safe Mode/.test(line)), []);
	const evidence = detectSafeMode(stamp(stuck).join("\r\n")).evidence;
	assert.ok(evidence.includes("Safe Mode: Only loading a subset of assemblies"), "evidence lines lose the prefix");
	assert.deepEqual(detectScriptlessCompileErrors(stamp([...stuck.filter((l) => !/Safe Mode/.test(l)), "[UnityMCP] Listening on 127.0.0.1:52720"]).join("\n")), [], "a plugin that loaded after the errors");
	assert.deepEqual(detectScriptlessCompileErrors(stamp(stuck.filter((l) => !/Safe Mode/.test(l))).join("\n")), [stuck[0]], "the errors themselves are reported without the prefix");
	assert.equal(stripExtendedLogPrefix("2026-10-28T10:00:00.123Z|0x5a3c|Reloading assemblies"), "Reloading assemblies");
	assert.equal(stripExtendedLogPrefix("Reloading assemblies"), "Reloading assemblies");
	assert.equal(stripExtendedLogPrefix("[UnityMCP] 2026-10-28T10:00:00.123Z|0x5a3c|x"), "[UnityMCP] 2026-10-28T10:00:00.123Z|0x5a3c|x", "only a leading prefix");
});

test("detectScriptlessCompileErrors: only a finished startup whose last compile failed with no scripts loaded after it", () => {
	const error = "Assets/Scripts/Bomb.cs(3,40): error CS1525: Invalid expression term ';'";
	const stuck = [error, "Begin MonoManager ReloadAssembly", "Application.AssetDatabase Initial Refresh End", "[Project] Loading completed in 21.0 seconds"];
	assert.deepEqual(detectScriptlessCompileErrors(stuck.join("\n")), [error]);
	assert.deepEqual(detectScriptlessCompileErrors(stuck.slice(0, 2).join("\n")), [], "still starting: a plugin from an older compile may load yet");
	assert.deepEqual(detectScriptlessCompileErrors([...stuck, "[UnityMCP] Listening on 127.0.0.1:52720"].join("\n")), [], "the plugin loaded from an older compile");
	assert.deepEqual(detectScriptlessCompileErrors([...stuck, "[ScriptCompilation] Requested script compilation", "Reloading assemblies after forced synchronous recompile."].join("\n")), [], "a good compile since");
	const again = [...stuck, "[UnityMCP] Listening on 127.0.0.1:52720", "[ScriptCompilation] Requested script compilation", "Assets/Scripts/Bomb.cs(3,30): error CS0103: The name 'Boom' does not exist"];
	assert.deepEqual(detectScriptlessCompileErrors(again.join("\n")), ["Assets/Scripts/Bomb.cs(3,30): error CS0103: The name 'Boom' does not exist"], "new errors after the last load: only the port file tells (the plugin still runs from the old compile)");
});

test("the 'compile errors, no plugin' status names refresh only where it exists", () => {
	assert.match(scriptlessCompileErrorsStatus("win32"), /unity_open_project \{projectPath, refresh:true\}/);
	assert.doesNotMatch(scriptlessCompileErrorsStatus("linux"), /refresh:true/);
	assert.match(scriptlessCompileErrorsStatus("darwin"), /ask the user to click into the editor/);
	assert.doesNotMatch(safeModeNextStep("C:/Game", true, "linux"), /unity_open_project \{/);
});

test("status and doctor read the bound project's log, never the sole port file of another project's editor", () => {
	const userEditor = { port: 52719, project: "C:/Users/me/SpaceGame", pid: 41040 };
	assert.deepEqual(pickEditorLogScope([userEditor], null, "C:/Temp/AgentGame"), { projectPath: "C:/Temp/AgentGame" }, "no pid of the user's editor: the agent's editor (in Safe Mode, no port file) is chosen by project");
	assert.deepEqual(pickEditorLogScope([userEditor], null, undefined), { pid: 41040 }, "unbound: the only editor there is");
	assert.deepEqual(pickEditorLogScope([userEditor, { port: 5000, project: "C:/Temp/AgentGame", pid: 7 }], null, "C:/Temp/AgentGame"), { projectPath: "C:/Temp/AgentGame", pid: 7 });
	assert.deepEqual(pickEditorLogScope([userEditor], 52719, undefined), { projectPath: "C:/Users/me/SpaceGame", pid: 41040 }, "the connected editor");
});

test("doctor checks the bound project for Safe Mode even while another project's editor has a port file", () => {
	const userEditor = { port: 52719, project: "C:/Users/me/SpaceGame", pid: 41040 };
	const ours = { port: 52720, project: "C:/Temp/AgentGame", pid: 7 };
	assert.equal(safeModeCheckApplies([userEditor], "C:/Temp/AgentGame"), true, "the user's SpaceGame editor is no sign that ours loaded");
	assert.equal(safeModeCheckApplies([userEditor, ours], "C:/Temp/AgentGame"), false, "ours has a port file: its plugin runs");
	assert.equal(safeModeCheckApplies([], "C:/Temp/AgentGame"), true);
	assert.equal(safeModeCheckApplies([], undefined), true, "no port file at all");
	assert.equal(safeModeCheckApplies([userEditor], undefined), false, "unbound: the only editor there is answers for itself");
});

test("detectSafeMode: a Safe Mode marker without CS errors is not Safe Mode", () => {
	const log = [BANNER, "Safe Mode is available from the Project Settings", "Finished compiling"].join("\n");
	assert.equal(detectSafeMode(log).detected, false);
});

test("detectSafeMode: 'unsafe mode' is not a marker and the marker match is case-insensitive", () => {
	assert.equal(detectSafeMode([BANNER, "running in unsafe mode", CS_ERROR].join("\n")).detected, false);
	assert.equal(detectSafeMode([BANNER, "SAFEMODE enabled", CS_ERROR].join("\n")).detected, true);
	assert.equal(detectSafeMode([BANNER, "safe mode", CS_ERROR].join("\n")).detected, true);
});

test("detectSafeMode: an empty tail is never Safe Mode", () => {
	assert.deepEqual(detectSafeMode(""), { detected: false, evidence: [] });
});

// ─── classifyDiscoveryAccess ──────────────────────────────────

test("classifyDiscoveryAccess table", () => {
	const table: Array<{ input: Parameters<typeof classifyDiscoveryAccess>[0]; status: string; fixIncludes?: string }> = [
		{ input: { unityRunning: true, candidates: 0, accessError: { path: "/tmp/unity-mcp.abcd1234.port", code: "EACCES" } }, status: "fail", fixIncludes: "Do NOT disable the sandbox" },
		{ input: { unityRunning: true, candidates: 1, accessError: { path: "/tmp", code: "EPERM" } }, status: "fail", fixIncludes: "UNITY_PROJECT_PATH" },
		{ input: { unityRunning: false, candidates: 0, accessError: { path: "/tmp", code: "EACCES" } }, status: "fail" },
		{ input: { unityRunning: false, candidates: 0 }, status: "info" },
		{ input: { unityRunning: true, candidates: 2 }, status: "ok" },
		{ input: { unityRunning: true, candidates: 0 }, status: "info" },
		// Another account's port file in a shared temp folder is unreadable by design.
		{ input: { unityRunning: true, candidates: 1, accessErrors: [{ path: "/tmp/unity-mcp.0badc0de.port", code: "EACCES" }] }, status: "info" },
		{ input: { unityRunning: true, candidates: 1, accessErrors: [{ path: "/tmp/unity-mcp.0badc0de.port", code: "EACCES" }, { path: "/tmp/unity-mcp.abcd1234.port", code: "EACCES" }], ownPortFile: "/tmp/unity-mcp.abcd1234.port" }, status: "fail", fixIncludes: "Do NOT disable the sandbox" },
		{ input: { unityRunning: true, candidates: 0, accessErrors: [{ path: "/tmp/unity-mcp.0badc0de.port", code: "EACCES" }] }, status: "fail" },
		// macOS and Linux: another account's port file is skipped unread and reported as foreign.
		{ input: { unityRunning: true, candidates: 1, foreignOwned: [{ path: "/tmp/unity-mcp.0badc0de.port", uid: 502 }], processUid: 501 }, status: "ok" },
		{ input: { unityRunning: true, candidates: 1, foreignOwned: [{ path: "/tmp/unity-mcp.abcd1234.port", uid: 502 }], processUid: 501, ownPortFile: "/tmp/unity-mcp.abcd1234.port" }, status: "fail", fixIncludes: "Do NOT disable the sandbox" },
		{ input: { unityRunning: true, candidates: 0, foreignOwned: [{ path: "/tmp/unity-mcp.0badc0de.port", uid: 502 }], processUid: 501 }, status: "fail", fixIncludes: "Do NOT disable the sandbox" },
		{ input: { unityRunning: false, candidates: 0, foreignOwned: [{ path: "/tmp/unity-mcp.0badc0de.port", uid: 502 }], processUid: 501 }, status: "info" },
	];
	for (const row of table) {
		const check = classifyDiscoveryAccess(row.input);
		assert.equal(check.name, "discovery-access");
		assert.equal(check.status, row.status, JSON.stringify(row.input));
		if (row.fixIncludes) {
			assert.ok(check.fix?.includes(row.fixIncludes), `fix for ${JSON.stringify(row.input)} should mention ${row.fixIncludes}`);
		}
		if (row.status !== "fail") assert.equal(check.fix, undefined);
	}
	const denied = classifyDiscoveryAccess({ unityRunning: true, candidates: 0, accessError: { path: "/tmp/unity-mcp.port", code: "EACCES" } });
	assert.match(denied.detail, /EACCES reading \/tmp\/unity-mcp\.port/);
	const own = classifyDiscoveryAccess({
		unityRunning: true,
		candidates: 2,
		accessErrors: [{ path: "/tmp/unity-mcp.0badc0de.port", code: "EACCES" }, { path: "/tmp/unity-mcp.abcd1234.port", code: "EPERM" }],
		ownPortFile: "/tmp/unity-mcp.abcd1234.port",
	});
	assert.match(own.detail, /EPERM reading \/tmp\/unity-mcp\.abcd1234\.port/, "the project's own file is the one reported");
	const foreign = classifyDiscoveryAccess({ unityRunning: true, candidates: 1, accessErrors: [{ path: "/tmp/unity-mcp.0badc0de.port", code: "EACCES" }] });
	assert.match(foreign.detail, /another account's editor/);
	const sandboxed = classifyDiscoveryAccess({ unityRunning: true, candidates: 0, foreignOwned: [{ path: "/tmp/unity-mcp.abcd1234.port", uid: 501 }], processUid: 1029 });
	assert.match(sandboxed.detail, /belongs to uid 501, but this process runs as uid 1029/);
	const noFile = classifyDiscoveryAccess({ unityRunning: true, candidates: 0 });
	assert.match(noFile.detail, /not a sandbox problem/);
});

// ─── probeLoopback ────────────────────────────────────────────

function fakeConnector(behaviour: "open" | "refused" | "etimedout" | "hang" | "throw"): { connect: LoopbackConnector; destroyed: () => number } {
	let destroyed = 0;
	const connect: LoopbackConnector = (_port, onOpen, onError) => {
		if (behaviour === "throw") throw new Error("boom");
		if (behaviour === "open") setTimeout(onOpen, 0);
		if (behaviour === "refused") setTimeout(() => onError(Object.assign(new Error("ECONNREFUSED"), { code: "ECONNREFUSED" })), 0);
		if (behaviour === "etimedout") setTimeout(() => onError(Object.assign(new Error("ETIMEDOUT"), { code: "ETIMEDOUT" })), 0);
		return { destroy: () => { destroyed += 1; } };
	};
	return { connect, destroyed: () => destroyed };
}

test("probeLoopback reports open / refused / timeout and always destroys the socket", async () => {
	const open = fakeConnector("open");
	assert.equal(await probeLoopback(52719, 1_000, open.connect), "open");
	assert.equal(open.destroyed(), 1);

	const refused = fakeConnector("refused");
	assert.equal(await probeLoopback(52719, 1_000, refused.connect), "refused");
	assert.equal(refused.destroyed(), 1);

	const etimedout = fakeConnector("etimedout");
	assert.equal(await probeLoopback(52719, 1_000, etimedout.connect), "timeout");

	const hang = fakeConnector("hang");
	assert.equal(await probeLoopback(52719, 20, hang.connect), "timeout");
	assert.equal(hang.destroyed(), 1);

	assert.equal(await probeLoopback(52719, 1_000, fakeConnector("throw").connect), "refused");
});

test("probeLoopback against a closed local port reports refused with the real connector", async () => {
	// Port 1 is privileged and nothing listens on it on a dev box; a refusal
	// must come back quickly rather than hang the doctor.
	const started = Date.now();
	const result = await probeLoopback(1, 2_000);
	assert.ok(result === "refused" || result === "timeout");
	assert.ok(Date.now() - started < 2_500);
});

// ─── listPipelineInstancesViaCli ──────────────────────────────

interface StubCall {
	args: string[];
	options: child_process.ExecFileOptions & { encoding: "utf8" };
	finish(stdout: string, error?: child_process.ExecFileException | null): void;
}

function stubCli(): { calls: StubCall[]; restore: () => void } {
	const previousEnv = process.env.UNITY_CLI_PATH;
	process.env.UNITY_CLI_PATH = process.execPath;
	resetUnityCliCache();
	resetRecompileState();
	const calls: StubCall[] = [];
	const launcher: UnityCliLauncher = (_file, args, options, callback) => {
		calls.push({ args, options, finish: (stdout, error = null) => callback(error, stdout, "") });
		return { kill: () => true } as unknown as child_process.ChildProcess;
	};
	setUnityCliLauncher(launcher);
	setUnityCliEnvironmentLoader(async()=>({...process.env,APPDATA:"fixture-appdata"}));
	return {
		calls,
		restore: () => {
			setUnityCliLauncher(null);
			setUnityCliEnvironmentLoader(null);
			resetRecompileState();
			if (previousEnv === undefined) delete process.env.UNITY_CLI_PATH;
			else process.env.UNITY_CLI_PATH = previousEnv;
			resetUnityCliCache();
		},
	};
}

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

test("listPipelineInstancesViaCli returns null when the CLI is absent", async () => {
	const previousCli = process.env.UNITY_CLI_PATH;
	const previousPath = process.env.PATH;
	// A bogus explicit path AND no PATH: `where`/`which` cannot even be found,
	// so the lookup fails the same way on a machine that has the CLI installed.
	process.env.UNITY_CLI_PATH = "/definitely/not/here/unity";
	process.env.PATH = "";
	resetUnityCliCache();
	try {
		assert.equal(await listPipelineInstancesViaCli(), null);
	} finally {
		if (previousCli === undefined) delete process.env.UNITY_CLI_PATH;
		else process.env.UNITY_CLI_PATH = previousCli;
		process.env.PATH = previousPath;
		resetUnityCliCache();
	}
});

test("listPipelineInstancesViaCli maps `unity pipeline list` JSON into instances", async () => {
	const stub = stubCli();
	try {
		const pending = listPipelineInstancesViaCli();
		await tick();
		assert.equal(stub.calls.length, 1);
		assert.deepEqual(stub.calls[0].args, ["pipeline", "list", "--format", "json", "--no-banner"]);
		assert.equal(stub.calls[0].options.timeout, 10_000);
		stub.calls[0].finish(JSON.stringify({
			success: true,
			data: {
				instances: [
					{ projectPath: "D:\\work\\Game", pid: 4242, safeMode: { detected: true, reason: "compile errors" }, reachable: false },
					{ project: "/home/me/other", pid: "77", safeMode: false, reachable: true },
					{ pid: 1 },
					"garbage",
				],
			},
		}));
		const result = await pending;
		assert.ok(result);
		assert.equal(result.error, undefined);
		assert.deepEqual(result.instances, [
			{ project: "D:\\work\\Game", pid: 4242, safeMode: true, reachable: false },
			{ project: "/home/me/other", pid: 77, safeMode: false, reachable: true },
			{ pid: 1 },
		]);
	} finally {
		stub.restore();
	}
});

test("listPipelineInstancesViaCli reports a CLI failure instead of pretending there are no editors", async () => {
	const stub = stubCli();
	try {
		const pending = listPipelineInstancesViaCli();
		await tick();
		const error = Object.assign(new Error("exit 1"), { code: 1 }) as unknown as child_process.ExecFileException;
		stub.calls[0].finish(JSON.stringify({ success: false, errors: [{ message: "No Pipeline package found" }] }), error);
		const result = await pending;
		assert.ok(result);
		assert.deepEqual(result.instances, []);
		assert.equal(result.error, "No Pipeline package found");
	} finally {
		stub.restore();
	}
});
