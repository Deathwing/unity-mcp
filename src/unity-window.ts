// unity-window.ts — talking to the Unity Editor's OS window (Windows only).
//
// Two actions share one PowerShell script: process selection is identical,
// what happens to the selected window is not.
//
//  - "wake": PostMessage(WM_NULL) to the editor's main window. WM_NULL is a
//    no-op message; delivering it only wakes the editor's message loop so an
//    unfocused editor that has stopped ticking runs a frame. It cannot
//    activate, raise, resize or show a window. This is the same mechanism the
//    plugin's own EditorWaker uses from inside the editor — the server needs
//    its own copy for the one moment the plugin cannot help: while its
//    assembly is unloaded during a domain reload.
//  - "focus": SetForegroundWindow (with an AppActivate fallback that beats
//    Windows' foreground lock). This takes the foreground away from whatever
//    the user is doing, so it is only ever run on an explicit
//    unity_focus_editor call — never by the server on its own.
//
// buildUnityWindowScript is pure so the script text is testable on any OS.
// buildEditorWindowOpScript is the Safe Mode way out (unity_open_project
// refresh / restart): one exact process, never a fallback to another editor.

import * as child_process from "node:child_process";
import { promisify } from "node:util";

type JsonObject = Record<string, unknown>;

export type UnityWindowAction = "focus" | "wake";

export interface UnityWindowTarget {
	/** Pin one editor by process id. */
	processId?: number;
	/** Only these editors (the compile nudge: the ones known to serve the server's project). */
	processIds?: number[];
	/** Pick the editor whose command line names this project (several may be open). */
	projectPath?: string;
}

/** The PowerShell source for `action`, with the target baked into a base64 payload. */
export function buildUnityWindowScript(action: UnityWindowAction, target: UnityWindowTarget): string {
	const payload = Buffer.from(JSON.stringify({
		action,
		processId: target.processId ?? null,
		processIds: target.processIds ?? null,
		projectPath: target.projectPath ?? null,
	}), "utf8").toString("base64");

	return `
$ErrorActionPreference = "Stop"
$payloadJson = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String("${payload}"))
$params = $payloadJson | ConvertFrom-Json

Add-Type @"
using System;
using System.Runtime.InteropServices;

public static class NativeWindow {
	[DllImport("user32.dll")]
	public static extern bool SetForegroundWindow(IntPtr hWnd);

	[DllImport("user32.dll")]
	public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

	[DllImport("user32.dll")]
	public static extern bool IsIconic(IntPtr hWnd);

	[DllImport("user32.dll")]
	public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
"@

$allUnityProcesses = @(Get-Process -Name Unity -ErrorAction SilentlyContinue)
# MainWindowHandle is 0 for import workers and for an editor still booting
# before its splash — nothing to focus or wake there.
$windowedProcesses = @($allUnityProcesses | Where-Object { $_.MainWindowHandle -ne 0 })
$candidates = $windowedProcesses
$matchedBy = "firstWindow"

if ($null -ne $params.processId) {
	$matchedBy = "processId"
	$candidates = @($candidates | Where-Object { $_.Id -eq [int]$params.processId })
}

if ($null -ne $params.processIds) {
	$matchedBy = "processIds"
	$wantedIds = @($params.processIds | ForEach-Object { [int]$_ })
	$candidates = @($candidates | Where-Object { $wantedIds -contains $_.Id })
}

$projectPath = [string]$params.projectPath
if (-not [string]::IsNullOrWhiteSpace($projectPath)) {
	$matchedBy = if ($null -ne $params.processId) { "processId+projectPath" } else { "projectPath" }
	$normalizedProjectPath = [System.IO.Path]::GetFullPath($projectPath).TrimEnd([char[]]@('\\','/'))
	$normalizedProjectPathAlt = $normalizedProjectPath.Replace('\\','/')
	$filtered = @()

	foreach ($unityProcess in @($candidates)) {
		$commandLine = $null
		try {
			$commandLine = (Get-CimInstance Win32_Process -Filter "ProcessId = $($unityProcess.Id)").CommandLine
		} catch {}

		if ($commandLine -and (
			$commandLine.IndexOf($normalizedProjectPath, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or
			$commandLine.IndexOf($normalizedProjectPathAlt, [System.StringComparison]::OrdinalIgnoreCase) -ge 0
		)) {
			$filtered += $unityProcess
		}
	}

	# Strict for both actions: an editor whose command line does not name the
	# project (another project's) is never woken or raised. The wake once fell
	# back to every editor here; the compile nudge now names its editors by pid
	# (processIds), matched by folder (junction, subst, 8.3) on the server side.
	$candidates = $filtered
}

if (@($candidates).Count -eq 0) {
	$result = [ordered]@{
		platform = "win32"
		matchedBy = $matchedBy
		unityProcessCount = @($allUnityProcesses).Count
		windowedProcessCount = @($windowedProcesses).Count
		message = "No running Unity Editor window matched the requested criteria."
	}
	if ($params.action -eq "wake") {
		$result.woke = $false
		$result.reason = if (@($allUnityProcesses).Count -gt 0) { "no-window" } else { "no-process" }
	} else {
		$result.focused = $false
	}
	$result | ConvertTo-Json -Compress
	exit 0
}

if ($params.action -eq "wake") {
	# WM_NULL (0x0000): the message loop wakes and the editor ticks; the
	# window itself is left exactly as it was. Post to every candidate —
	# over-posting a no-op costs nothing.
	$WM_NULL = [uint32]0x0000
	$targets = @()
	$woke = $false
	foreach ($unityProcess in @($candidates)) {
		$posted = [NativeWindow]::PostMessage($unityProcess.MainWindowHandle, $WM_NULL, [IntPtr]::Zero, [IntPtr]::Zero)
		if ($posted) { $woke = $true }
		$targets += [ordered]@{
			processId = [int]$unityProcess.Id
			windowTitle = [string]$unityProcess.MainWindowTitle
			posted = [bool]$posted
		}
	}
	$first = @($candidates)[0]
	$result = [ordered]@{
		woke = [bool]$woke
		platform = "win32"
		processId = [int]$first.Id
		windowTitle = [string]$first.MainWindowTitle
		targets = $targets
		matchedBy = $matchedBy
		unityProcessCount = @($allUnityProcesses).Count
		windowedProcessCount = @($windowedProcesses).Count
	}
	if (-not $woke) {
		$result.reason = "post-failed"
		$result.message = "Unity window was found, but PostMessage reported failure."
	}
	$result | ConvertTo-Json -Compress -Depth 4
	exit 0
}

$target = @($candidates | Sort-Object -Property StartTime -Descending)[0]

# Only un-minimize. SW_RESTORE (9) on a window that is NOT minimized also
# un-maximizes it, snapping the editor back to its saved restored rect.
# IsIconic gates it: minimized -> restore, anything else -> leave geometry
# alone and let SetForegroundWindow do the focusing.
$wasMinimized = [NativeWindow]::IsIconic($target.MainWindowHandle)
if ($wasMinimized) {
	[NativeWindow]::ShowWindowAsync($target.MainWindowHandle, 9) | Out-Null
}
$focused = [NativeWindow]::SetForegroundWindow($target.MainWindowHandle)

if (-not $focused) {
	try {
		$shell = New-Object -ComObject WScript.Shell
		$focused = [bool]$shell.AppActivate([int]$target.Id)
	} catch {}
}

$result = [ordered]@{
	focused = [bool]$focused
	platform = "win32"
	processId = [int]$target.Id
	windowTitle = [string]$target.MainWindowTitle
	restoredFromMinimized = [bool]$wasMinimized
	matchedBy = $matchedBy
	unityProcessCount = @($allUnityProcesses).Count
	windowedProcessCount = @($windowedProcesses).Count
}

if (-not $focused) {
	$result.message = "Unity window was found, but Windows did not report successful foreground activation."
}

$result | ConvertTo-Json -Compress
`;
}

function isRecord(value: unknown): value is JsonObject {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function getProcessErrorMessage(error: unknown): string {
	const execError = error as { message?: unknown; stderr?: unknown };
	const message = typeof execError.message === "string" ? execError.message : String(error);
	const stderrValue = execError.stderr;
	const stderr = typeof stderrValue === "string"
		? stderrValue.trim()
		: stderrValue && typeof stderrValue === "object"
			? String(stderrValue).trim()
			: "";
	return stderr.length > 0 ? `${message}: ${stderr}` : message;
}

function parseJsonObjectOutput(output: string, label: string): JsonObject {
	const trimmed = output.trim();
	if (trimmed.length === 0) throw new Error(`${label} returned no output`);
	const parsed = JSON.parse(trimmed) as unknown;
	if (!isRecord(parsed)) throw new Error(`${label} returned non-object JSON`);
	return parsed;
}

function runUnityWindowScript(action: UnityWindowAction, target: UnityWindowTarget, label: string): JsonObject {
	const encodedCommand = Buffer.from(buildUnityWindowScript(action, target), "utf16le").toString("base64");
	try {
		const output = child_process.execFileSync("powershell.exe", [
			"-NoProfile",
			"-NonInteractive",
			"-ExecutionPolicy",
			"Bypass",
			"-EncodedCommand",
			encodedCommand,
		], {
			encoding: "utf8",
			stdio: ["ignore", "pipe", "pipe"],
			windowsHide: true,
		});
		return parseJsonObjectOutput(output, label);
	} catch (error) {
		return {
			[action === "wake" ? "woke" : "focused"]: false,
			platform: "win32",
			error: getProcessErrorMessage(error),
		};
	}
}

/**
 * Bring a Unity Editor window to the foreground. A foreground steal — only
 * for an explicit user request, never something the server does by itself.
 * Callers guard the platform; this runs PowerShell unconditionally.
 */
export function focusEditorWindows(target: UnityWindowTarget): JsonObject {
	return runUnityWindowScript("focus", target, "unity_focus_editor");
}

export type EditorWindowOp = "handoff" | "close";

export interface EditorWindowOpTarget {
	processId: number;
	/** The project folder name: the editor's main window title starts with "<name> - ". */
	projectName?: string;
	/** handoff: the editor's log, watched so the foreground goes back as soon as a refresh shows. */
	logPath?: string;
	minHoldMs?: number;
	maxHoldMs?: number;
	/** handoff of an editor that already is the foreground window: how long each bounce keeps it away at least (at most this many bounces). */
	bounceAwayMs?: number[];
	/** handoff: a further bounce only after this long back in the foreground with no refresh and nothing at all new in the log. */
	bounceWatchMs?: number;
}

/**
 * Live on a 6000.6.4f1 editor in Safe Mode that held the foreground: one bounce
 * to the desktop, about 0.5 s away (the editor's thread is waited for, so it
 * takes in the deactivation), refresh in the log 1–2 s later, plugin_loaded.
 * The second, longer bounce is for an editor that showed no reaction at all.
 */
export const DEFAULT_BOUNCE_AWAY_MS: readonly number[] = [300, 1000];
export const DEFAULT_BOUNCE_WATCH_MS = 2_000;

/**
 * "handoff": make the editor the foreground window, hold it until its log
 * shows a refresh (or maxHoldMs), then give the foreground back to the window
 * that had it — unless another app took it meanwhile. Unity only runs its
 * focus refresh on a real activation, i.e. when it BECOMES the foreground app:
 * posted WM_ACTIVATEAPP / WM_ACTIVATE did nothing on a 6000.6 editor in Safe
 * Mode, and neither does an editor that already is the foreground window
 * (typical after its startup: it took the foreground and kept it while the
 * 'Enter Safe Mode?' prompt was answered). That editor is "bounced": the
 * desktop gets the foreground for a moment and the editor takes it back, so
 * Unity sees deactivate → activate; it then keeps the foreground, as before.
 * Only ever the desktop: no app of the user's is activated and no window
 * rises. The desktop's icon view does get the keyboard for that moment (0.3 s,
 * up to 1–2 s when Unity does not react to the first bounce), so keys typed
 * then reach the desktop (Enter opens the selected icon, Delete recycles it).
 * When the desktop cannot take the foreground (none, or disabled by a shell
 * dialog), nothing changes and nothing is held: activated false, technique
 * "already", reason "no-activation". Every step that takes the foreground
 * first waits out a switch under way and checks the foreground is still where
 * the handoff left it, so a window the user picks meanwhile is never taken
 * from them; a switch to another virtual desktop counts as such a pick, a
 * click on the desktop itself cannot be told from the bounce (the editor
 * takes the foreground back). The bounces count within maxHoldMs (a slow trip
 * can still end the hold up to ~2 s later). result.reason: "moved-on" (another
 * app took the foreground; it was left there), "not-back" (Windows did not
 * give it back to the editor) or "no-activation".
 * "close": WM_CLOSE to the main window, the same as its close button (Unity
 * still asks to save unsaved changes).
 * Both act on the editor's main window only ("<project> - … - <version>"),
 * never on a floating panel that Process.MainWindowHandle may pick.
 */
export function buildEditorWindowOpScript(op: EditorWindowOp, target: EditorWindowOpTarget): string {
	const payload = Buffer.from(JSON.stringify({
		op,
		processId: target.processId,
		projectName: target.projectName ?? null,
		logPath: target.logPath ?? null,
		minHoldMs: target.minHoldMs ?? 500,
		maxHoldMs: target.maxHoldMs ?? 5000,
		bounceAwayMs: target.bounceAwayMs ?? DEFAULT_BOUNCE_AWAY_MS,
		bounceWatchMs: target.bounceWatchMs ?? DEFAULT_BOUNCE_WATCH_MS,
	}), "utf8").toString("base64");

	return `
$ErrorActionPreference = "Stop"
$params = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String("${payload}")) | ConvertFrom-Json

Add-Type @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

public class UnityHandoffResult {
	public bool activated, refreshSeen, restored, wasMinimized;
	public string technique, restoreNote, reason, bouncedTo, bouncedToProcess, returnedBy;
	public long heldMs, lostForegroundMs;
	public int bounces;
}

// The decisions of a handoff, apart from the Win32 calls that act on them.
public static class HandoffPolicy {
	public const int MinAwayMs = 150;
	// Back in the foreground, the editor needs a moment before its refresh can show in the log.
	public const int MinWatchMs = 1000;

	// Where the foreground may go for a moment while the editor holds it: the desktop
	// (GetShellWindow) and nothing else — no app of the user's is activated, no window
	// rises (the desktop's icon view does get the keyboard for that moment). Even that only
	// when it is no Unity editor (activating one runs ITS focus refresh), not the editor
	// itself or this helper, its process name can be read, and it takes input: a shell
	// dialog ('Delete File?') disables it, and that dialog would end up in front instead.
	public static bool IsBounceTarget(uint processId, string processName, string className, uint editorPid, uint selfPid, bool visible, bool minimized, bool enabled) {
		if (processId == 0 || processId == editorPid || processId == selfPid) return false;
		if (string.IsNullOrEmpty(processName) || string.Equals(processName, "Unity", StringComparison.OrdinalIgnoreCase)) return false;
		if (className != null && className.StartsWith("UnityContainerWndClass", StringComparison.Ordinal)) return false;
		return visible && !minimized && enabled;
	}

	// Whether the foreground window is the desktop the editor was bounced to: the shell
	// window itself, or the desktop's WorkerW / Progman of the shell's process (asked for
	// the foreground, Progman hands it to the WorkerW that shows the icons). A File
	// Explorer window or the taskbar is the same process but not the desktop: that is the
	// user picking a window. No window at all (a switch under way) is neither.
	public static bool IsDesktopWindow(bool isShellWindow, bool inShellProcess, string className) {
		if (isShellWindow) return true;
		return inShellProcess && (className == "WorkerW" || className == "Progman");
	}

	// How long to hand the foreground away now (0 = not now). The first bounce right away.
	// Another (a longer one) only when Unity did not react at all: no refresh in the log and
	// the log silent since the editor came back (logSilent; false when there is no log to
	// tell) for watchMs — a refresh can take seconds to show, and a bounce in the middle of
	// one only disturbs. At most awayMs.Length in all, and only with room left in the hold for
	// the time away and MinWatchMs back to see the refresh. That plans the trip, it does not
	// cap it: a slow one (a busy editor answering late, a step Windows refuses) can still end
	// the hold up to ~2 s past maxHoldMs.
	public static int NextAwayMs(int bouncesDone, long elapsedMs, long sinceLastBounceMs, bool refreshSeen, bool logSilent, int[] awayMs, int watchMs, int maxHoldMs) {
		if (refreshSeen || awayMs == null || bouncesDone >= awayMs.Length) return 0;
		int away = Math.Max(MinAwayMs, awayMs[bouncesDone]);
		if (bouncesDone == 0) return away;
		if (!logSilent || sinceLastBounceMs < watchMs) return 0;
		return elapsedMs + away + MinWatchMs <= maxHoldMs ? away : 0;
	}
}

// The shell's IVirtualDesktopManager (shobjidl_core.h); only the first method is called.
[ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IVirtualDesktopManager {
	[PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out int onCurrentDesktop);
}

[ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")]
class VirtualDesktopManagerClass { }

public static class UnityEditorWindowOps {
	delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
	[DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
	[DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
	[DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
	[DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder name, int max);
	[DllImport("user32.dll")] static extern IntPtr GetShellWindow();
	[DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
	[DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
	[DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
	[DllImport("user32.dll")] static extern void SwitchToThisWindow(IntPtr h, bool altTab);
	[DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
	[DllImport("user32.dll")] static extern bool AttachThreadInput(uint attach, uint to, bool on);
	[DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
	[DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
	[DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
	[DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
	[DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
	[DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
	[DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);

	static bool WaitUntil(Func<bool> done, int ms) {
		var sw = Stopwatch.StartNew();
		while (true) { if (done()) return true; if (sw.ElapsedMilliseconds >= ms) return false; Thread.Sleep(15); }
	}

	static string TitleOf(IntPtr h) { var sb = new StringBuilder(512); GetWindowText(h, sb, sb.Capacity); return sb.ToString(); }
	static string ClassOf(IntPtr h) { var sb = new StringBuilder(256); GetClassName(h, sb, sb.Capacity); return sb.ToString(); }
	static uint ProcessOf(IntPtr h) { uint pid = 0; if (h != IntPtr.Zero) GetWindowThreadProcessId(h, out pid); return pid; }
	static string ProcessName(uint pid) { try { using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; } catch { return null; } }

	static readonly Regex VersionInTitle = new Regex(@" - .*\\b\\d{4}\\.\\d+\\.\\d+[abfpx]\\d+\\b");

	// The main window's title is "<project> - <scene or SAFE MODE> - … <version>";
	// floating panels (a detached Game view) are top-level windows of the same
	// process too, and closing one of those would leave the editor running.
	public static IntPtr FindMainWindow(int pid, string projectName, List<string> seen) {
		IntPtr byName = IntPtr.Zero, byVersion = IntPtr.Zero;
		string prefix = string.IsNullOrEmpty(projectName) ? null : projectName + " - ";
		EnumWindows((h, l) => {
			uint owner; GetWindowThreadProcessId(h, out owner);
			if (owner != (uint)pid || !IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
			string title = TitleOf(h);
			if (title.Length == 0) return true;
			seen.Add(title);
			if (byName == IntPtr.Zero && prefix != null && title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) byName = h;
			if (byVersion == IntPtr.Zero && VersionInTitle.IsMatch(title)) byVersion = h;
			return true;
		}, IntPtr.Zero);
		return byName != IntPtr.Zero ? byName : byVersion;
	}

	public static string Title(IntPtr h) { return TitleOf(h); }

	// The editor's own popups (a progress bar, "Hold on") count as the editor.
	static bool EditorHasForeground(int pid) {
		var fg = GetForegroundWindow();
		if (fg == IntPtr.Zero) return false;
		uint owner; GetWindowThreadProcessId(fg, out owner);
		return owner == (uint)pid;
	}

	static bool IsEditorWindow(IntPtr w, int pid) { return w != IntPtr.Zero && ProcessOf(w) == (uint)pid; }

	// Another window has the foreground now. No foreground window at all is a switch still
	// under way (it lasts some 40 ms): wait for it to land before telling.
	static bool EditorLostForeground(int pid) {
		if (EditorHasForeground(pid)) return false;
		WaitUntil(() => GetForegroundWindow() != IntPtr.Zero, 300);
		return !EditorHasForeground(pid);
	}

	// The foreground window once a switch under way (no foreground window, some 40 ms) has
	// landed; IntPtr.Zero only when nobody has had it for longer than that.
	static IntPtr SettledForeground() {
		WaitUntil(() => GetForegroundWindow() != IntPtr.Zero, 300);
		return GetForegroundWindow();
	}

	// Whether h is on the virtual desktop the user is looking at. The desktop's windows are
	// shared by every virtual desktop, so a switch to an empty one looks like the bounce's own
	// desktop: only this tells them apart. Unknown (an error, no such API) counts as yes.
	public static bool OnCurrentVirtualDesktop(IntPtr h) {
		try {
			var m = (IVirtualDesktopManager)new VirtualDesktopManagerClass();
			try { int on; return m.IsWindowOnCurrentVirtualDesktop(h, out on) != 0 || on != 0; }
			finally { Marshal.ReleaseComObject(m); }
		} catch { return true; }
	}

	// Windows' foreground lock refuses SetForegroundWindow from a background
	// process; sharing the foreground thread's input state lifts it. No
	// keystrokes are synthesized (the ALT trick would reach the user's app).
	// done says when it worked. mayTake says whether the foreground may be taken from the
	// window that has it (IntPtr.Zero: nobody has had it for a while); it is asked before
	// every step, once a switch under way has landed, so a window the user picks while this
	// runs (a step waits up to 400 ms) is never taken from them: Activate stops there (null).
	// raise:false (the desktop a bounce goes to) only asks for the foreground: no
	// BringWindowToTop, no SwitchToThisWindow. plainFirst:false skips the lone
	// SetForegroundWindow, which the lock ignores while the editor or the desktop has the
	// foreground (live: 250 ms lost per trip of a bounce).
	static string Activate(IntPtr h, Func<bool> done, Func<IntPtr, bool> mayTake, bool raise, bool plainFirst) {
		if (done()) return "already";
		if (plainFirst) {
			if (!mayTake(SettledForeground())) return done() ? "already" : null;
			if (SetForegroundWindow(h) && WaitUntil(done, 250)) return "SetForegroundWindow";
		}
		var fg = SettledForeground();
		if (done()) return plainFirst ? "SetForegroundWindow" : "already";
		if (!mayTake(fg)) return null;
		uint ignored;
		uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out ignored);
		uint me = GetCurrentThreadId();
		bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
		bool asked = false;
		try {
			// Attached to fg's thread: ask only while the foreground still is fg (or another window
			// it may be taken from; no window at all is a switch under way, not one of those).
			var now = GetForegroundWindow();
			if (now == fg || (now != IntPtr.Zero && mayTake(now))) {
				if (raise) BringWindowToTop(h);
				SetForegroundWindow(h);
				asked = true;
			}
		} finally { if (attached) AttachThreadInput(me, fgThread, false); }
		if (!asked) return done() ? "already" : null;
		if (WaitUntil(done, 400)) return "AttachThreadInput";
		if (!raise) return null;
		fg = SettledForeground();
		if (done()) return "AttachThreadInput";
		if (!mayTake(fg)) return null;
		SwitchToThisWindow(h, true);
		if (WaitUntil(done, 400)) return "SwitchToThisWindow";
		return null;
	}

	static string Activate(IntPtr h, Func<IntPtr, bool> mayTake) { return Activate(h, () => GetForegroundWindow() == h, mayTake, true, true); }

	// Lets the editor's thread take in an activation change: it answers once it has pumped its messages.
	static void LetEditorRun(IntPtr h) { IntPtr ignored; SendMessageTimeout(h, 0, IntPtr.Zero, IntPtr.Zero, 0x0002, 1000, out ignored); }

	// The desktop a bounce goes to (GetShellWindow), or IntPtr.Zero when it cannot take the
	// foreground. The cheap checks first: the process name (Process.GetProcessById takes a
	// whole-system snapshot, about 25 ms) is read for this one window only.
	static IntPtr DesktopTarget(uint editorPid, out uint shellPid, out string shellName) {
		shellPid = 0; shellName = null;
		var w = GetShellWindow();
		if (w == IntPtr.Zero || !IsWindow(w) || !IsWindowVisible(w) || IsIconic(w) || !IsWindowEnabled(w)) return IntPtr.Zero;
		shellPid = ProcessOf(w);
		if (shellPid == 0 || shellPid == editorPid) return IntPtr.Zero;
		shellName = ProcessName(shellPid);
		return HandoffPolicy.IsBounceTarget(shellPid, shellName, ClassOf(w), editorPid, (uint)Process.GetCurrentProcess().Id, true, false, true) ? w : IntPtr.Zero;
	}

	static bool IsDesktop(IntPtr fg, IntPtr desktop, uint shellPid) {
		if (fg == IntPtr.Zero) return false;
		bool inShell = ProcessOf(fg) == shellPid;
		return HandoffPolicy.IsDesktopWindow(fg == desktop, inShell, inShell ? ClassOf(fg) : null);
	}

	// A window that is neither the editor's nor the desktop has the foreground: the user's
	// pick. No foreground window at all is a switch still under way, not a pick.
	static bool OtherHasForeground(int pid, IntPtr desktop, uint shellPid) {
		var fg = GetForegroundWindow();
		return fg != IntPtr.Zero && ProcessOf(fg) != (uint)pid && !IsDesktop(fg, desktop, shellPid);
	}

	const int BounceBack = 0, BounceNoTarget = 1, BounceMovedOn = 2, BounceNotBack = 3;

	static int MovedOn(UnityHandoffResult r, string note) { r.reason = "moved-on"; r.restoreNote = note; return BounceMovedOn; }

	// The user's pick while the editor is on the desktop, as the note to leave; null for none.
	// Read once a switch under way (no foreground window) has landed: a window that is neither
	// the editor's nor the desktop, or another virtual desktop (the desktop's windows are
	// shared by all of them). A click on the desktop itself cannot be told from the bounce.
	static string PickNote(int pid, IntPtr h, IntPtr desktop, uint shellPid) {
		var fg = SettledForeground();
		if (IsEditorWindow(fg, pid)) return null;
		if (fg != IntPtr.Zero && !IsDesktop(fg, desktop, shellPid)) return "Another app took the foreground while the editor was on the desktop for a moment; it was left there.";
		if (!OnCurrentVirtualDesktop(h)) return "The user switched to another virtual desktop while the editor was on the desktop for a moment; the editor was not brought back.";
		return null;
	}

	// The editor holds the foreground: give it to the desktop for awayMs, then back to the
	// editor's main window, so Unity sees a real deactivate → activate. The editor is woken
	// meanwhile (WM_NULL) so its thread takes in the deactivation. Only the desktop: when it
	// cannot take the foreground nothing changes (BounceNoTarget), no other window is tried.
	static int Bounce(IntPtr h, int pid, int awayMs, UnityHandoffResult r) {
		uint shellPid; string shellName;
		var desktop = DesktopTarget((uint)pid, out shellPid, out shellName);
		if (desktop == IntPtr.Zero) return BounceNoTarget;
		if (OtherHasForeground(pid, desktop, shellPid)) return MovedOn(r, "Another app took the foreground from the editor meanwhile; it was left there.");
		// On the desktop = a desktop window has the foreground; no window at all is "not yet".
		// Only away from the editor: every step first checks the editor still has the foreground.
		if (Activate(desktop, () => IsDesktop(GetForegroundWindow(), desktop, shellPid), fg => IsEditorWindow(fg, pid), false, false) == null) {
			WaitUntil(() => GetForegroundWindow() != IntPtr.Zero, 600);
			// The desktop could not take it: nothing changed.
			if (EditorHasForeground(pid)) return BounceNoTarget;
			if (OtherHasForeground(pid, desktop, shellPid)) return MovedOn(r, "Another app took the foreground from the editor before it went to the desktop; it was left there.");
			// The desktop took it late, or still nobody has it: the editor is away either way.
		}
		var lost = Stopwatch.StartNew();
		r.bounces++;
		r.bouncedTo = "desktop";
		r.bouncedToProcess = shellName;
		LetEditorRun(h);
		while (lost.ElapsedMilliseconds < awayMs && !EditorHasForeground(pid)) {
			// The user picked a window meanwhile: never take the foreground from them.
			if (OtherHasForeground(pid, desktop, shellPid)) break;
			PostMessage(h, 0, IntPtr.Zero, IntPtr.Zero);
			Thread.Sleep(30);
		}
		// No foreground window at all may be the user's pick landing: PickNote waits it out.
		string picked = EditorHasForeground(pid) ? null : PickNote(pid, h, desktop, shellPid);
		if (picked != null) {
			r.lostForegroundMs += lost.ElapsedMilliseconds;
			return MovedOn(r, picked);
		}
		// Back only from the desktop (or from nobody) on this virtual desktop, checked before every step.
		Func<IntPtr, bool> mayTake = fg => (fg == IntPtr.Zero || IsEditorWindow(fg, pid) || IsDesktop(fg, desktop, shellPid)) && OnCurrentVirtualDesktop(h);
		r.returnedBy = EditorHasForeground(pid) ? "itself" : Activate(h, () => GetForegroundWindow() == h, mayTake, true, false);
		if (r.returnedBy == null && EditorHasForeground(pid)) r.returnedBy = "itself";
		r.lostForegroundMs += lost.ElapsedMilliseconds;
		if (r.returnedBy == null) {
			// Activate stopped for the user's pick meanwhile: it is left with them.
			picked = PickNote(pid, h, desktop, shellPid);
			if (picked != null) return MovedOn(r, picked);
			r.reason = "not-back";
			r.restoreNote = "Windows refused to give the foreground back to the editor after a moment on the desktop; " + (GetForegroundWindow() == IntPtr.Zero ? "no window" : "the desktop") + " has it.";
			return BounceNotBack;
		}
		LetEditorRun(h);
		return BounceBack;
	}

	// Through an open handle: FileInfo.Length reads the directory entry, which
	// lags behind a log another process keeps writing.
	static long LogLength(string path) {
		if (string.IsNullOrEmpty(path)) return -1;
		try { using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) return fs.Length; } catch { return -1; }
	}

	static string ReadFrom(string path, long offset) {
		try {
			using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
				if (offset < 0 || offset > fs.Length) offset = 0;
				fs.Seek(offset, SeekOrigin.Begin);
				var buf = new byte[(int)Math.Min(fs.Length - offset, 1 << 20)];
				int n = fs.Read(buf, 0, buf.Length);
				return Encoding.UTF8.GetString(buf, 0, n);
			}
		} catch { return ""; }
	}

	static readonly Regex RefreshMarker = new Regex(@"Asset Pipeline Refresh|\\[ScriptCompilation\\]|Requested script compilation|Reloading assemblies|Safe ?Mode", RegexOptions.IgnoreCase);

	public static UnityHandoffResult Handoff(IntPtr h, int pid, string logPath, int minHoldMs, int maxHoldMs, int[] bounceAwayMs, int bounceWatchMs) {
		var r = new UnityHandoffResult();
		if (maxHoldMs < minHoldMs) maxHoldMs = minHoldMs;
		r.wasMinimized = IsIconic(h);
		// Sampled once a switch under way has landed: a moment with no foreground window is
		// neither "the editor has it" nor a window to give it back to.
		var previous = SettledForeground();
		bool editorWasForeground = IsEditorWindow(previous, pid);
		long logStart = LogLength(logPath);
		var held = Stopwatch.StartNew();
		long backAt = 0, logAtBack = logStart;
		if (editorWasForeground) {
			// Already the foreground window: no activation, no refresh. Bounce it.
			int first = HandoffPolicy.NextAwayMs(0, 0, 0, false, true, bounceAwayMs, bounceWatchMs, maxHoldMs);
			int b = first > 0 ? Bounce(h, pid, first, r) : BounceNoTarget;
			// Nothing was handed away (the desktop could not take it, or another app took it first): "already".
			r.technique = r.bounces > 0 ? "bounced" : "already";
			if (b == BounceMovedOn || b == BounceNotBack) { r.heldMs = held.ElapsedMilliseconds; return r; }
			if (b == BounceNoTarget) {
				// No activation, so no refresh can come: nothing to hold, and the caller need not wait.
				r.reason = "no-activation";
				r.restored = EditorHasForeground(pid);
				r.restoreNote = "The editor already was the foreground window, and the desktop could not take the foreground for a moment, so Unity saw no activation; it keeps the foreground.";
				r.heldMs = held.ElapsedMilliseconds;
				return r;
			}
			backAt = held.ElapsedMilliseconds;
			logAtBack = LogLength(logPath);
		} else {
			// Only from the window that had it (or the editor's own popup, or nobody): the user's pick meanwhile wins.
			r.technique = Activate(h, fg => fg == previous || fg == IntPtr.Zero || IsEditorWindow(fg, pid));
			if (r.technique == null) {
				var now = SettledForeground();
				if (now != IntPtr.Zero && now != previous && !IsEditorWindow(now, pid)) { r.reason = "moved-on"; r.restoreNote = "Another app took the foreground before the editor got it; it was left there."; }
				else r.restoreNote = "Windows did not give the editor the foreground; nothing changed.";
				r.heldMs = held.ElapsedMilliseconds;
				return r;
			}
		}
		r.activated = true;
		bool movedOn = false, bounceRefused = false;
		while (held.ElapsedMilliseconds < maxHoldMs) {
			Thread.Sleep(100);
			if (EditorLostForeground(pid)) { movedOn = true; break; }
			if (!r.refreshSeen && logStart >= 0 && LogLength(logPath) > logStart && RefreshMarker.IsMatch(ReadFrom(logPath, logStart))) r.refreshSeen = true;
			if (r.refreshSeen && held.ElapsedMilliseconds >= minHoldMs) break;
			bool logSilent = logAtBack >= 0 && LogLength(logPath) <= logAtBack;
			int away = r.technique == "bounced" && !bounceRefused ? HandoffPolicy.NextAwayMs(r.bounces, held.ElapsedMilliseconds, held.ElapsedMilliseconds - backAt, r.refreshSeen, logSilent, bounceAwayMs, bounceWatchMs, maxHoldMs) : 0;
			if (away > 0) {
				int b = Bounce(h, pid, away, r);
				if (b == BounceMovedOn || b == BounceNotBack) { r.heldMs = held.ElapsedMilliseconds; return r; }
				// The desktop could not take it this time: no further tries, the editor just holds on.
				if (b == BounceNoTarget) { bounceRefused = true; continue; }
				backAt = held.ElapsedMilliseconds;
				logAtBack = LogLength(logPath);
			}
		}
		r.heldMs = held.ElapsedMilliseconds;
		if (movedOn) { r.reason = "moved-on"; r.restoreNote = "Another app took the foreground meanwhile; it was left there."; return r; }
		if (editorWasForeground) {
			// It had the foreground before: it keeps it.
			r.restored = EditorHasForeground(pid);
			r.restoreNote = r.technique == "bounced"
				? "The editor already was the foreground window: it went to the desktop for a moment and came back so Unity saw an activation, and it keeps the foreground."
				: "The editor already was the foreground window, and the desktop could not take the foreground for a moment, so Unity saw no activation; it keeps the foreground.";
			return r;
		}
		if (previous == IntPtr.Zero || !IsWindow(previous) || !IsWindowVisible(previous)) { r.heldMs = held.ElapsedMilliseconds; r.restoreNote = "No previous foreground window to give it back to."; return r; }
		// Only from the editor (or nobody): a window the user picked meanwhile keeps the foreground.
		r.restored = Activate(previous, fg => fg == IntPtr.Zero || IsEditorWindow(fg, pid)) != null;
		r.heldMs = held.ElapsedMilliseconds;
		if (!r.restored) {
			var now = SettledForeground();
			if (now == previous) r.restored = true; // it landed late
			else if (now != IntPtr.Zero && !IsEditorWindow(now, pid)) { r.reason = "moved-on"; r.restoreNote = "Another app took the foreground meanwhile; it was left there."; }
			else r.restoreNote = "Windows refused to give the foreground back; the editor keeps it.";
		}
		return r;
	}

	public static bool Close(IntPtr h) { return PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); }
}
"@

$editor = Get-Process -Id ([int]$params.processId) -ErrorAction SilentlyContinue
if (-not $editor -or $editor.ProcessName -ine "Unity") {
	@{ ok = $false; reason = "no-process"; message = "No Unity process with that id." } | ConvertTo-Json -Compress
	exit 0
}
$seen = New-Object 'System.Collections.Generic.List[string]'
$handle = [UnityEditorWindowOps]::FindMainWindow([int]$editor.Id, [string]$params.projectName, $seen)
if ($handle -eq [IntPtr]::Zero) {
	@{ ok = $false; reason = "no-main-window"; message = "That Unity process shows no editor main window ('<project> - … - <version>'): still starting, or only other windows are open."; windowTitles = @($seen) } | ConvertTo-Json -Compress
	exit 0
}
$title = [UnityEditorWindowOps]::Title($handle)

if ($params.op -eq "close") {
	$posted = [UnityEditorWindowOps]::Close($handle)
	[ordered]@{ ok = [bool]$posted; posted = [bool]$posted; processId = [int]$editor.Id; windowTitle = $title } | ConvertTo-Json -Compress
	exit 0
}

$r = [UnityEditorWindowOps]::Handoff($handle, [int]$editor.Id, [string]$params.logPath, [int]$params.minHoldMs, [int]$params.maxHoldMs, [int[]]@($params.bounceAwayMs), [int]$params.bounceWatchMs)
$out = [ordered]@{
	ok = [bool]$r.activated
	activated = [bool]$r.activated
	technique = $r.technique
	heldMs = [long]$r.heldMs
	refreshSeen = [bool]$r.refreshSeen
	restored = [bool]$r.restored
	wasMinimized = [bool]$r.wasMinimized
	processId = [int]$editor.Id
	windowTitle = $title
}
if ($r.bounces -gt 0) {
	$out.bounces = [int]$r.bounces
	$out.lostForegroundMs = [long]$r.lostForegroundMs
	$out.bouncedTo = $r.bouncedTo
	if ($r.bouncedToProcess) { $out.bouncedToProcess = $r.bouncedToProcess }
	if ($r.returnedBy) { $out.returnedBy = $r.returnedBy }
}
if ($r.reason) { $out.reason = $r.reason }
if ($r.restoreNote) { $out.note = $r.restoreNote }
$out | ConvertTo-Json -Compress
`;
}

/**
 * The window-op script outgrew -EncodedCommand's 32K command line, so a short
 * bootstrap reads it from stdin as UTF-8 and runs it as a script block (as
 * with -EncodedCommand, no script-file execution policy is involved).
 */
export const STDIN_SCRIPT_BOOTSTRAP = "$in = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), (New-Object System.Text.UTF8Encoding $false)); & ([ScriptBlock]::Create($in.ReadToEnd()))";

export function runPowerShellViaStdin(script: string, timeoutMs: number): Promise<string> {
	return new Promise((resolve, reject) => {
		const child = child_process.execFile("powershell.exe", [
			"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Buffer.from(STDIN_SCRIPT_BOOTSTRAP, "utf16le").toString("base64"),
		], { encoding: "utf8", windowsHide: true, timeout: timeoutMs }, (error, stdout, stderr) => {
			if (error) reject(Object.assign(error, { stderr }));
			else resolve(stdout);
		});
		child.stdin?.on("error", () => undefined); // a failed start is reported by the callback
		child.stdin?.end(script, "utf8");
	});
}

/** Runs a window op without blocking the server's event loop (a handoff holds for seconds). */
export async function runEditorWindowOp(op: EditorWindowOp, target: EditorWindowOpTarget): Promise<JsonObject> {
	if (process.platform !== "win32") return { ok: false, reason: "unsupported-platform", message: "Editor window operations are Windows-only." };
	try {
		const stdout = await runPowerShellViaStdin(buildEditorWindowOpScript(op, target), 30_000 + (target.maxHoldMs ?? 5000));
		return parseJsonObjectOutput(stdout, `editor window ${op}`);
	} catch (error) {
		return { ok: false, reason: "script-failed", error: getProcessErrorMessage(error) };
	}
}

/** wakeEditorWindows for one exact process, without blocking the event loop (a polling wait wakes repeatedly). */
export async function wakeEditorProcess(processId: number): Promise<void> {
	if (process.platform !== "win32") return;
	const encodedCommand = Buffer.from(buildUnityWindowScript("wake", { processId }), "utf16le").toString("base64");
	await promisify(child_process.execFile)("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encodedCommand], { encoding: "utf8", windowsHide: true, timeout: 15_000 }).catch(() => undefined);
}

/**
 * Wake the editor's message loop without touching its window. Safe to call
 * from anywhere at any time; returns `{ woke: false }` with a reason rather
 * than throwing. On macOS/Linux an unfocused editor keeps ticking on its own,
 * so this is a no-op there.
 */
export function wakeEditorWindows(target: UnityWindowTarget): JsonObject {
	if (process.platform !== "win32") {
		return {
			woke: false,
			platform: process.platform,
			reason: "unsupported-platform",
			message: "Waking the editor window is Windows-only; other platforms keep ticking unfocused.",
		};
	}
	return runUnityWindowScript("wake", target, "wake_editor");
}
