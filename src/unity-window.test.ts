import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	buildEditorWindowOpScript,
	buildUnityWindowScript,
	DEFAULT_BOUNCE_AWAY_MS,
	DEFAULT_BOUNCE_WATCH_MS,
	runEditorWindowOp,
	runPowerShellViaStdin,
	STDIN_SCRIPT_BOOTSTRAP,
	wakeEditorWindows,
} from "./unity-window.js";

/** The base64 payload the script decodes, as the object PowerShell will see. */
function decodePayload(script: string): Record<string, unknown> {
	const match = /FromBase64String\("([A-Za-z0-9+/=]+)"\)/.exec(script);
	assert.ok(match, "script must embed a base64 payload");
	return JSON.parse(Buffer.from(match[1], "base64").toString("utf8")) as Record<string, unknown>;
}

/** Everything after the candidate selection — the part that acts on a window. */
function actionBranches(script: string): { wake: string; focus: string } {
	const wakeStart = script.indexOf('if ($params.action -eq "wake") {\n\t# WM_NULL');
	const focusStart = script.indexOf("$target = @($candidates | Sort-Object");
	assert.ok(wakeStart > 0 && focusStart > wakeStart, "script must contain both action branches in order");
	return { wake: script.slice(wakeStart, focusStart), focus: script.slice(focusStart) };
}

test("the wake branch only posts WM_NULL and never activates a window", () => {
	const script = buildUnityWindowScript("wake", { projectPath: "D:\\Projects\\Game" });
	const { wake } = actionBranches(script);
	assert.match(wake, /PostMessage\(/);
	assert.match(wake, /0x0000/);
	for (const forbidden of ["SetForegroundWindow(", "AppActivate(", "ShowWindowAsync("]) {
		assert.ok(!wake.includes(forbidden), `wake branch must not call ${forbidden}`);
	}
});

test("the focus branch is the one that activates", () => {
	const script = buildUnityWindowScript("focus", {});
	const { focus } = actionBranches(script);
	assert.match(focus, /SetForegroundWindow\(/);
	assert.match(focus, /AppActivate\(/);
	assert.match(focus, /IsIconic\(/, "restore must stay gated on IsIconic");
	assert.ok(!focus.includes("PostMessage("), "focus branch does not post messages");
});

test("the action is carried in the payload, not hard-coded", () => {
	assert.equal(decodePayload(buildUnityWindowScript("wake", {})).action, "wake");
	assert.equal(decodePayload(buildUnityWindowScript("focus", {})).action, "focus");
});

test("the target round-trips through the payload", () => {
	const payload = decodePayload(buildUnityWindowScript("wake", { processId: 4242, projectPath: "D:\\Projects\\Game" }));
	assert.equal(payload.processId, 4242);
	assert.equal(payload.projectPath, "D:\\Projects\\Game");

	const empty = decodePayload(buildUnityWindowScript("focus", {}));
	assert.equal(empty.processId, null);
	assert.equal(empty.processIds, null);
	assert.equal(empty.projectPath, null);

	assert.deepEqual(decodePayload(buildUnityWindowScript("wake", { processIds: [101, 102] })).processIds, [101, 102]);
});

test("neither action falls back to another project's editor: a wake reaches only the pids or the project it names", () => {
	const script = buildUnityWindowScript("wake", { projectPath: "D:\\Projects\\Game" });
	assert.ok(!script.includes("fallback-all"), "no wake of every editor when the command line does not match");
	assert.match(script, /\n\t\$candidates = \$filtered\n\}/, "the project filter applies to the wake too");
	assert.match(script, /\$candidates = @\(\$candidates \| Where-Object \{ \$wantedIds -contains \$_\.Id \}\)/, "processIds filters the candidates");
});

// ─── Safe Mode way out: foreground handoff / close ────────────

test("the handoff gives the foreground back and never synthesizes input or moves the window", () => {
	const script = buildEditorWindowOpScript("handoff", { processId: 4242, projectName: "Game", logPath: "C:\\Game\\Logs\\Editor.log" });
	const payload = decodePayload(script);
	assert.equal(payload.op, "handoff");
	assert.equal(payload.processId, 4242);
	assert.equal(payload.projectName, "Game");
	assert.equal(payload.logPath, "C:\\Game\\Logs\\Editor.log");
	assert.equal(payload.maxHoldMs, 5000, "the foreground is held a few seconds at most");
	assert.match(script, /var previous = SettledForeground\(\);/);
	assert.match(script, /r\.restored = Activate\(previous, fg => fg == IntPtr\.Zero \|\| IsEditorWindow\(fg, pid\)\) != null;/, "the previous window gets the foreground back, only from the editor");
	// Another app taking the foreground ends the hold; the editor's own popup (a compile progress bar) does not.
	assert.match(script, /if \(EditorLostForeground\(pid\)\) \{ movedOn = true; break; \}/, "never fights the user for the foreground");
	assert.match(script, /return owner == \(uint\)pid;/);
	// No foreground window at all is a switch under way (live: some 40 ms), not another app.
	assert.match(script, /static bool EditorLostForeground\(int pid\) \{\n\t\tif \(EditorHasForeground\(pid\)\) return false;\n\t\tWaitUntil\(\(\) => GetForegroundWindow\(\) != IntPtr\.Zero, 300\);\n\t\treturn !EditorHasForeground\(pid\);/);
	assert.match(script, /AttachThreadInput\(/);
	for (const forbidden of ["keybd_event", "SendInput", "ShowWindow", "SetWindowPos", "AppActivate", "Stop-Process", "TerminateProcess"]) {
		assert.ok(!script.includes(forbidden), `the handoff script must not use ${forbidden}`);
	}
});

test("close only posts WM_CLOSE to the main window of the one process given and never kills it", () => {
	const script = buildEditorWindowOpScript("close", { processId: 77, projectName: "Game" });
	assert.equal(decodePayload(script).processId, 77);
	assert.match(script, /PostMessage\(h, 0x0010,/);
	assert.match(script, /Get-Process -Id \(\[int\]\$params\.processId\)/, "an exact pid, never a fallback to another editor");
	// Process.MainWindowHandle may be a floating panel: closing that would leave the editor running.
	assert.ok(!script.includes("MainWindowHandle"));
	assert.match(script, /FindMainWindow\(\[int\]\$editor\.Id, \[string\]\$params\.projectName, \$seen\)/);
	assert.match(script, /title\.StartsWith\(prefix, StringComparison\.OrdinalIgnoreCase\)/, "'<project> - …' is the main window");
	assert.match(script, /GetWindow\(h, 4\) != IntPtr\.Zero\) return true;/, "owned popups are never the main window");
	assert.match(script, /reason = "no-main-window"/);
	for (const forbidden of ["Stop-Process", "TerminateProcess", ".Kill(", "Get-Process -Name"]) {
		assert.ok(!script.includes(forbidden), `close must not use ${forbidden}`);
	}
});

// ─── An editor that already is the foreground window: the bounce ─

test("an editor that already is the foreground window is bounced away and back, then keeps the foreground", () => {
	const script = buildEditorWindowOpScript("handoff", { processId: 4242, projectName: "Game", logPath: "C:\\Game\\Logs\\Editor.log" });
	const payload = decodePayload(script);
	assert.deepEqual(payload.bounceAwayMs, [300, 1000]);
	assert.equal(payload.bounceWatchMs, 2000);
	assert.equal(payload.maxHoldMs, 5000, "the bounces count within the same hold budget");
	// Only the "already" case bounces; another window in front still gets the foreground back.
	assert.match(script, /if \(editorWasForeground\) \{\n\t\t\t\/\/ Already the foreground window: no activation, no refresh\. Bounce it\.\n\t\t\tint first = HandoffPolicy\.NextAwayMs\(0,/);
	// Nothing handed away (the desktop could not take it, another app took it first) is "already", never "bounced".
	assert.match(script, /r\.technique = r\.bounces > 0 \? "bounced" : "already";/);
	assert.match(script, /r\.restored = Activate\(previous, /);
	// Only the desktop: no other window (a dialog, the user's IDE, a security prompt) is ever activated.
	const bounce = /static int Bounce\([\s\S]*?\n\t\treturn BounceBack;\n\t\}/.exec(script)?.[0] ?? "";
	const target = /static IntPtr DesktopTarget\([\s\S]*?\n\t\}/.exec(script)?.[0] ?? "";
	assert.ok(bounce.length > 0 && target.length > 0);
	assert.match(target, /var w = GetShellWindow\(\);/);
	assert.ok(!script.includes("GetWindow(w, 2)") && !script.includes("BounceTargets"), "no walk down the z-order");
	assert.deepEqual(bounce.match(/Activate\(\w+/g), ["Activate(desktop", "Activate(h"], "the desktop away, the editor back: nothing else");
	assert.match(bounce, /if \(desktop == IntPtr\.Zero\) return BounceNoTarget;/);
	assert.match(bounce, /if \(EditorHasForeground\(pid\)\) return BounceNoTarget;/, "the desktop refused: nothing changed");
	// The cheap checks before the process name (a whole-system snapshot, ~25 ms), read for this one window.
	assert.ok(target.indexOf("IsIconic(w)") > 0 && target.indexOf("IsIconic(w)") < target.indexOf("ProcessName("));
	assert.equal(script.match(/ProcessName\(shellPid\)/g)?.length, 1);
	// Never a Unity editor (the user's own would run its focus refresh).
	assert.match(script, /string\.Equals\(processName, "Unity", StringComparison\.OrdinalIgnoreCase\)\) return false;/);
	assert.match(script, /className\.StartsWith\("UnityContainerWndClass", StringComparison\.Ordinal\)\) return false;/);
	// The desktop is only asked for the foreground, never raised; it counts as reached only once a desktop window has it
	// (no foreground window is "not yet"); the editor's thread is waited for each way.
	assert.match(bounce, /Activate\(desktop, \(\) => IsDesktop\(GetForegroundWindow\(\), desktop, shellPid\), fg => IsEditorWindow\(fg, pid\), false, false\)/);
	assert.match(script, /static bool IsDesktop\(IntPtr fg, IntPtr desktop, uint shellPid\) \{\n\t\tif \(fg == IntPtr\.Zero\) return false;/);
	assert.match(script, /if \(raise\) BringWindowToTop\(h\);/);
	assert.equal(script.match(/LetEditorRun\(h\);/g)?.length, 2);
	// The user picking another window while the editor is away wins: it is not taken back. No window at all is no pick.
	assert.match(script, /return fg != IntPtr\.Zero && ProcessOf\(fg\) != \(uint\)pid && !IsDesktop\(fg, desktop, shellPid\);/);
	assert.match(bounce, /if \(OtherHasForeground\(pid, desktop, shellPid\)\) break;/);
	assert.match(bounce, /string picked = EditorHasForeground\(pid\) \? null : PickNote\(pid, h, desktop, shellPid\);\n\t\tif \(picked != null\) \{[\s\S]*?return MovedOn\(r, picked\);/);
	assert.match(script, /if \(\$r\.reason\) \{ \$out\.reason = \$r\.reason \}/);
	// It had the foreground before and keeps it: nothing is "restored" to another window.
	const keep = /\/\/ It had the foreground before: it keeps it\.[\s\S]*?return r;/.exec(script)?.[0] ?? "";
	assert.ok(keep.length > 0 && !keep.includes("Activate("), "a bounced editor is not handed to the previous window");
	assert.match(script, /\$out\.lostForegroundMs = \[long\]\$r\.lostForegroundMs/);
});

test("no step takes the foreground from a window the user picked meanwhile, a switch under way included", () => {
	const script = buildEditorWindowOpScript("handoff", { processId: 4242, projectName: "Game", logPath: "C:\\Game\\Logs\\Editor.log" });
	const body = (signature: string) => new RegExp(`${signature}[\\s\\S]*?\\n\\t\\}\\n`).exec(script)?.[0] ?? "";
	// No foreground window at all is a switch still under way (some 40 ms): it is waited out before anything is told.
	assert.match(script, /static IntPtr SettledForeground\(\) \{\n\t\tWaitUntil\(\(\) => GetForegroundWindow\(\) != IntPtr\.Zero, 300\);\n\t\treturn GetForegroundWindow\(\);/);
	// Every Activate says which foreground it may take; the old unguarded overload is gone.
	assert.ok(!/static string Activate\(IntPtr h\) \{/.test(script));
	assert.ok(!/static string Activate\(IntPtr h, Func<bool> done, bool raise, bool plainFirst\)/.test(script));
	const activate = body("static string Activate\\(IntPtr h, Func<bool> done, Func<IntPtr, bool> mayTake, bool raise, bool plainFirst\\) \\{");
	assert.ok(activate.length > 0);
	// Before each step (the lone SetForegroundWindow, the attach, SwitchToThisWindow): the settled foreground,
	// then mayTake — after whatever the step before did, so the check sees the foreground as it is now.
	const steps = ["SetForegroundWindow(h) && WaitUntil(done, 250)", "AttachThreadInput(me, fgThread, true)", "SwitchToThisWindow(h, true)"];
	let from = 0;
	for (const step of steps) {
		const at = activate.indexOf(step, from);
		assert.ok(at > from, `Activate has ${step}`);
		const before = activate.slice(from, at);
		const guard = before.lastIndexOf("if (!mayTake(");
		assert.ok(guard >= 0 && before.includes("SettledForeground()", before.lastIndexOf("SetForegroundWindow(") + 1), `the settled foreground is checked before ${step}`);
		assert.ok(guard > before.lastIndexOf("SetForegroundWindow(") && guard > before.lastIndexOf("BringWindowToTop("), `nothing is asked between the check and ${step}`);
		from = at + step.length;
	}
	// Attached to the foreground thread, the foreground is asked for only while it still is that window
	// (or another it may take); no window at all there is a switch under way: nothing is asked.
	assert.match(activate, /var now = GetForegroundWindow\(\);\n\t\t\tif \(now == fg \|\| \(now != IntPtr\.Zero && mayTake\(now\)\)\) \{\n\t\t\t\tif \(raise\) BringWindowToTop\(h\);\n\t\t\t\tSetForegroundWindow\(h\);/);
	assert.match(activate, /if \(!asked\) return done\(\) \? "already" : null;/);
	// The bounce's way back: the user's pick (after a switch under way landed) wins before anything is activated,
	// and the return itself only takes the foreground from the desktop, the editor or nobody, on this virtual desktop.
	const bounce = body("static int Bounce\\(");
	const pick = body("static string PickNote\\(");
	assert.match(pick, /var fg = SettledForeground\(\);/);
	assert.match(pick, /if \(!OnCurrentVirtualDesktop\(h\)\) return "The user switched to another virtual desktop/);
	assert.ok(bounce.indexOf("PickNote(") > 0 && bounce.indexOf("PickNote(") < bounce.indexOf("Activate(h,"), "the pick is read before the return");
	assert.match(bounce, /Func<IntPtr, bool> mayTake = fg => \(fg == IntPtr\.Zero \|\| IsEditorWindow\(fg, pid\) \|\| IsDesktop\(fg, desktop, shellPid\)\) && OnCurrentVirtualDesktop\(h\);/);
	assert.match(bounce, /Activate\(h, \(\) => GetForegroundWindow\(\) == h, mayTake, true, false\)/);
	// Activate stopped for a pick: moved-on, never "not-back".
	assert.match(bounce, /if \(r\.returnedBy == null\) \{\n[^\n]*\n\t\t\tpicked = PickNote\(pid, h, desktop, shellPid\);\n\t\t\tif \(picked != null\) return MovedOn\(r, picked\);/);
	// The desktop goes only from the editor: attach and SetForegroundWindow only while the editor has the foreground.
	assert.match(bounce, /Activate\(desktop, [^;]*fg => IsEditorWindow\(fg, pid\), false, false\)/);
	// A handoff of an editor in the background takes the foreground only from the window that had it.
	assert.match(script, /r\.technique = Activate\(h, fg => fg == previous \|\| fg == IntPtr\.Zero \|\| IsEditorWindow\(fg, pid\)\);/);
	// The disabled desktop (a shell dialog in front of it) is no bounce target; checked before the costly process name.
	const target = body("static IntPtr DesktopTarget\\(");
	assert.ok(target.indexOf("!IsWindowEnabled(w)") > 0 && target.indexOf("!IsWindowEnabled(w)") < target.indexOf("ProcessName("));
});

test("an editor in front that the desktop cannot take the foreground from is not held: no activation, said at once", () => {
	const script = buildEditorWindowOpScript("handoff", { processId: 4242, projectName: "Game", logPath: "C:\\Game\\Logs\\Editor.log" });
	const handoff = /public static UnityHandoffResult Handoff\([\s\S]*?\n\t\}\n/.exec(script)?.[0] ?? "";
	assert.ok(handoff.length > 0);
	assert.match(handoff, /if \(b == BounceNoTarget\) \{\n[^\n]*\n\t\t\t\tr\.reason = "no-activation";[\s\S]*?return r;\n\t\t\t\}/);
	// Returned before the editor counts as activated and before the hold loop.
	assert.ok(handoff.indexOf('r.reason = "no-activation";') < handoff.indexOf("r.activated = true;"));
	assert.ok(handoff.indexOf('r.reason = "no-activation";') < handoff.indexOf("while (held.ElapsedMilliseconds < maxHoldMs)"));
	// Sampled after a switch under way landed: a moment with no foreground window is not "the editor is in the background".
	assert.match(handoff, /var previous = SettledForeground\(\);\n\t\tbool editorWasForeground = IsEditorWindow\(previous, pid\);/);
});

/** Runs the handoff's own C# (its Add-Type source) with PowerShell and returns the JSON of `expression`. */
async function runHandoffCSharp(expression: string): Promise<unknown> {
	const csharp = /Add-Type @"\r?\n([\s\S]*?)\r?\n"@/.exec(buildEditorWindowOpScript("handoff", { processId: 1 }))?.[1];
	assert.ok(csharp, "the handoff script compiles its C# with Add-Type");
	const stdout = await runPowerShellViaStdin(`$ErrorActionPreference = "Stop"\nAdd-Type @"\n${csharp}\n"@\nConvertTo-Json -Compress -InputObject ${expression}`, 60_000);
	return JSON.parse(stdout.trim());
}

const psValue = (v: unknown): string => typeof v === "boolean" ? (v ? "$true" : "$false")
	: typeof v === "string" ? `'${v.replace(/'/g, "''")}'`
	: v === null ? "$null"
	: Array.isArray(v) ? `[int[]]@(${v.join(", ")})`
	: String(v);

const windowsOnly = process.platform === "win32" ? {} : { skip: "Windows-only: compiles the handoff's C# with PowerShell" };

test("the desktop takes the foreground for a moment only when it is no Unity editor, not the editor itself or this helper", windowsOnly, async () => {
	// processId, processName, className, editorPid, selfPid, visible, minimized, enabled
	const desktop = [10, "explorer", "Progman", 500, 7, true, false, true];
	const vary = (base: unknown[], index: number, value: unknown) => base.map((v, i) => (i === index ? value : v));
	const cases: Array<[string, unknown[], boolean]> = [
		["the desktop", desktop, true],
		["another shell's desktop", vary(vary(desktop, 1, "OtherShell"), 2, "OtherShellDesktop"), true],
		["a Unity editor as the shell window (the user's)", vary(desktop, 1, "Unity"), false],
		["a Unity editor, any case", vary(desktop, 1, "unity"), false],
		["an editor main window under another process name", vary(desktop, 2, "UnityContainerWndClass"), false],
		["the editor itself", vary(desktop, 0, 500), false],
		["this helper", vary(desktop, 0, 7), false],
		["an unreadable process name", vary(desktop, 1, null), false],
		["no process", vary(desktop, 0, 0), false],
		["invisible", vary(desktop, 5, false), false],
		["minimized", vary(desktop, 6, true), false],
		// A shell dialog ('Delete File?') disables the desktop: that dialog would end up in front.
		["disabled by a shell dialog", vary(desktop, 7, false), false],
	];
	const results = await runHandoffCSharp(`@(${cases.map(([, args]) => `[HandoffPolicy]::IsBounceTarget(${args.map(psValue).join(", ")})`).join(", ")})`) as boolean[];
	cases.forEach(([name, , expected], i) => assert.equal(results[i], expected, name));
});

test("on the desktop: the shell window or the shell's WorkerW / Progman, never a File Explorer window or the taskbar", windowsOnly, async () => {
	// isShellWindow, inShellProcess, className
	const cases: Array<[string, unknown[], boolean]> = [
		["the shell window (Progman)", [true, true, "Progman"], true],
		// Live: asked for the foreground, Progman hands it to the WorkerW that shows the icons.
		["the desktop's WorkerW", [false, true, "WorkerW"], true],
		["another Progman of the shell", [false, true, "Progman"], true],
		["a File Explorer window (same process: the user's pick)", [false, true, "CabinetWClass"], false],
		["the taskbar", [false, true, "Shell_TrayWnd"], false],
		["a WorkerW of another process", [false, false, "WorkerW"], false],
		["no class (no window)", [false, false, null], false],
	];
	const results = await runHandoffCSharp(`@(${cases.map(([, args]) => `[HandoffPolicy]::IsDesktopWindow(${args.map(psValue).join(", ")})`).join(", ")})`) as boolean[];
	cases.forEach(([name, , expected], i) => assert.equal(results[i], expected, name));
});

test("an unknown virtual desktop answer never strands the editor on the desktop", windowsOnly, async () => {
	// The shell's IVirtualDesktopManager answers E_INVALIDARG for no window: unknown counts as "on this desktop".
	assert.equal(await runHandoffCSharp("([UnityEditorWindowOps]::OnCurrentVirtualDesktop([IntPtr]::Zero))"), true);
});

test("when to bounce: once right away, again only if Unity showed nothing at all, never past the hold budget", windowsOnly, async () => {
	const away = [300, 1000];
	// bouncesDone, elapsedMs, sinceLastBounceMs, refreshSeen, logSilent, awayMs, watchMs, maxHoldMs
	const cases: Array<[string, unknown[], number]> = [
		["the first bounce, right away", [0, 0, 0, false, true, away, 2000, 5000], 300],
		["at least a moment away", [0, 0, 0, false, true, [20], 2000, 5000], 150],
		["no bounce configured", [0, 0, 0, false, true, [], 2000, 5000], 0],
		["a refresh already shows", [0, 0, 0, true, true, away, 2000, 5000], 0],
		["a second, longer one when Unity stayed silent", [1, 2700, 2100, false, true, away, 2000, 5000], 1000],
		["not while the log moves (a refresh can take seconds to show)", [1, 2700, 2100, false, false, away, 2000, 5000], 0],
		["not before watchMs back in the foreground", [1, 1500, 900, false, true, away, 2000, 5000], 0],
		["not when coming back would overrun the hold", [1, 3100, 2500, false, true, away, 2000, 5000], 0],
		["not after a refresh shows", [1, 2700, 2100, true, true, away, 2000, 5000], 0],
		["never more than configured", [2, 4000, 2500, false, true, away, 2000, 5000], 0],
		// About 0.6 s for the first bounce (live), then the watch: the defaults leave room for the second.
		["the defaults fit the default hold", [1, 600 + DEFAULT_BOUNCE_WATCH_MS + 100, DEFAULT_BOUNCE_WATCH_MS + 100, false, true, [...DEFAULT_BOUNCE_AWAY_MS], DEFAULT_BOUNCE_WATCH_MS, 5000], DEFAULT_BOUNCE_AWAY_MS[1]],
	];
	const results = await runHandoffCSharp(`@(${cases.map(([, args]) => `[HandoffPolicy]::NextAwayMs(${args.map(psValue).join(", ")})`).join(", ")})`) as number[];
	cases.forEach(([name, , expected], i) => assert.equal(results[i], expected, name));
});

test("the window-op script goes through stdin: it outgrew -EncodedCommand's 32K command line", windowsOnly, async () => {
	const encoded = (script: string) => Buffer.from(script, "utf16le").toString("base64").length;
	assert.ok(encoded(buildEditorWindowOpScript("handoff", { processId: 1, logPath: "C:\\Game\\Logs\\Editor.log" })) > 32_767, "too long for the command line");
	assert.ok(encoded(STDIN_SCRIPT_BOOTSTRAP) < 1_000);
	// The whole script parses and compiles that way; this pid is no Unity process, so no window is touched.
	assert.deepEqual(await runEditorWindowOp("handoff", { processId: process.pid }), { ok: false, reason: "no-process", message: "No Unity process with that id." });
	assert.equal((await runEditorWindowOp("close", { processId: process.pid })).reason, "no-process");
});

test("wakeEditorWindows does not spawn anything off Windows", { skip: process.platform === "win32" }, () => {
	const result = wakeEditorWindows({});
	assert.equal(result.woke, false);
	assert.equal(result.reason, "unsupported-platform");
});
