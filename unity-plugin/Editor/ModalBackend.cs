// ModalBackend — the platform seam for native modal-dialog detection and
// answering, plus the platform-agnostic service the watchdog and the
// manage_dialog tool share.
//
//   IModalBackend           Scan() → dialogs, PressButton()/PressKey() → answer.
//   ├─ Win32ModalBackend    Windows: #32770 windows + BM_CLICK. VERIFIED on real
//   │                       editors (6000.3 / 6000.6). Also reports Unity-drawn
//   │                       modal windows (kind "unity-modal", answerable:false).
//   ├─ MacAxModalBackend    macOS: Accessibility API (AXUIElement). VERIFIED on
//   │                       6000.6 / macOS 27; also reports Unity-drawn modal
//   │                       windows. Answering is opt-in.
//   └─ X11ModalBackend      Linux/X11: EWMH window properties + XTest/XSendEvent
//                           keys. EXPERIMENTAL — UNTESTED ON REAL HARDWARE.
//
// ModalBackendSelector decides — purely from the OS and the environment, so
// the decision is unit-testable on any machine — which backend runs and in
// which mode:
//
//   UNITY_MCP_NATIVE_DIALOGS   unset    Windows: answer (as before)
//                                       macOS: detect only (read-only)
//                                       Linux: OFF (opt-in, see below)
//                              1/on/answer   detect + answer (+ policy auto-answer)
//                              detect        detect only
//                              0/off         no native scanning on any platform
//                                            (EditorDialogEvents, 6000.7+, still reports)
//
// macOS detection is on by default because it only reads window state over
// Accessibility IPC. Answering sends real clicks to the editor's dialogs, so
// it stays opt-in (UNITY_MCP_NATIVE_DIALOGS=1).
//
// Linux is OPT-IN even for detection: Xlib keeps process-global state (the
// X error handler, which GTK swaps on the main thread around its error
// traps) and the editor has not called XInitThreads, so driving a second X
// connection from a background thread can race GTK and take the editor down.
// The X11 backend installs its error handler once, on the main thread, and
// only when the user explicitly asked for it.
//
// NOTHING here may touch a Unity API: Scan/Press run on the watchdog's timer
// thread and on manage_dialog's request thread while the main thread is
// blocked by the very dialog being inspected.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>Whether a backend can work right now (permission, display, …).</summary>
    internal sealed class ModalBackendHealth
    {
        public bool Ok = true;
        /// <summary>Stable token when not Ok: ACCESSIBILITY_PERMISSION_REQUIRED, NOT_SUPPORTED, …</summary>
        public string Code = "";
        public string Reason = "";
        public string Fix = "";

        public static readonly ModalBackendHealth Healthy = new ModalBackendHealth();

        public static ModalBackendHealth Problem(string code, string reason, string fix) =>
            new ModalBackendHealth { Ok = false, Code = code ?? "", Reason = reason ?? "", Fix = fix ?? "" };
    }

    /// <summary>Result of sending one click / key to a dialog. Sent ≠ accepted: the caller re-scans to see whether the dialog closed.</summary>
    internal sealed class ModalPressOutcome
    {
        public bool Sent;
        /// <summary>How it was delivered, for the agent: "BM_CLICK", "AXPress", "xtest:Return", "xsendevent:Escape", …</summary>
        public string Via = "";
        public string Error = "";

        /// <summary>The platform reported an error although the input may have reached the dialog; only whether it closes tells.</summary>
        public bool Unconfirmed;

        public static ModalPressOutcome Ok(string via) => new ModalPressOutcome { Sent = true, Via = via ?? "" };
        public static ModalPressOutcome Fail(string error) => new ModalPressOutcome { Sent = false, Error = error ?? "" };
        public static ModalPressOutcome Uncertain(string via, string error) => new ModalPressOutcome { Sent = false, Unconfirmed = true, Via = via ?? "", Error = error ?? "" };
    }

    /// <summary>Keyboard intents every backend understands (manage_dialog answer key:…).</summary>
    internal static class ModalKey
    {
        /// <summary>The dialog's default button — what Return/Enter would press.</summary>
        public const string Default = "default";
        /// <summary>The dialog's cancel response — what Escape would do.</summary>
        public const string Cancel = "cancel";

        public static readonly string[] All = { Default, Cancel };
    }

    /// <summary>
    /// One native dialog detector/answerer. Implementations must be callable
    /// from ANY thread and must never call a Unity API.
    /// </summary>
    internal interface IModalBackend
    {
        /// <summary>"win32" | "macos-ax" | "x11" — also the dialog's `source`.</summary>
        string Name { get; }
        /// <summary>True for backends that have never run on real hardware (macOS, Linux).</summary>
        bool Experimental { get; }
        /// <summary>
        /// True when an empty scan PROVES no native modal is open, so stale
        /// editor-events entries may be dropped (DialogTracker safety valve).
        /// Only the verified Win32 scanner claims this.
        /// </summary>
        bool Authoritative { get; }
        /// <summary>True when individual buttons can be pressed (Win32, AX); false when only keys can be sent (X11 → GTK).</summary>
        bool CanPressButtons { get; }
        /// <summary>Can the backend work right now? Cheap; called before every scan/answer.</summary>
        ModalBackendHealth Probe();
        /// <summary>Blocking modal dialogs owned by this editor process, most relevant first.</summary>
        List<ModalDialogInfo> Scan();
        /// <summary>Press one button of a dialog returned by the latest <see cref="Scan"/>.</summary>
        ModalPressOutcome PressButton(ModalDialogInfo dialog, ModalButtonInfo button);
        /// <summary>Send a <see cref="ModalKey"/> intent to the dialog (Return / Escape).</summary>
        ModalPressOutcome PressKey(ModalDialogInfo dialog, string key);
    }

    internal enum HostOs { Windows, MacOS, Linux, Other }

    internal enum NativeDialogMode
    {
        /// <summary>No native scanning at all.</summary>
        Off,
        /// <summary>Scan and report; never click.</summary>
        Detect,
        /// <summary>Scan, report, answer on request and auto-answer per ModalPolicy.</summary>
        Answer
    }

    /// <summary>Which backend runs, in which mode, and why — the pure output of <see cref="ModalBackendSelector"/>.</summary>
    internal sealed class ModalBackendSelection
    {
        public HostOs Os;
        /// <summary>"win32" | "macos-ax" | "x11" | "" (none).</summary>
        public string BackendName = "";
        public NativeDialogMode Mode = NativeDialogMode.Off;
        /// <summary>"" when a backend was selected; otherwise NOT_SUPPORTED or DISABLED.</summary>
        public string Code = "";
        public string Reason = "";
        public bool Experimental;
        /// <summary>One line on how well this platform is supported — copied verbatim into manage_dialog get.</summary>
        public string PlatformSupport = "";

        public string ModeName => Mode == NativeDialogMode.Answer ? "answer" : Mode == NativeDialogMode.Detect ? "detect" : "off";
    }

    internal static class ModalBackendSelector
    {
        public const string EnvVar = "UNITY_MCP_NATIVE_DIALOGS";

        public const string Win32 = "win32";
        public const string MacAx = "macos-ax";
        public const string X11 = "x11";

        public const string CodeNotSupported = "NOT_SUPPORTED";
        public const string CodeDisabled = "DISABLED";

        public const string WindowsSupport =
            "windows: supported and verified on real editors (Win32 #32770 dialogs, buttons clicked with BM_CLICK).";
        public const string MacSupport =
            "macos: supported and verified on real editors (Accessibility API). Detection is on by default; answering is opt-in (UNITY_MCP_NATIVE_DIALOGS=1 in the editor's environment, e.g. open -n -a Unity.app --env UNITY_MCP_NATIVE_DIALOGS=1 --args -projectPath <project>). Needs the Accessibility permission (System Settings > Privacy & Security > Accessibility) for the app macOS holds responsible for the editor: Unity when it was started on its own (unity_open_project, Finder, open), otherwise the app that started it as its child (e.g. a terminal) — 'backend' names it when the permission is missing.";
        public const string LinuxSupport =
            "linux: EXPERIMENTAL and OFF by default — X11 backend, UNTESTED ON REAL HARDWARE; enable with UNITY_MCP_NATIVE_DIALOGS=detect (report only) or =1 (also answer) in the editor's environment, at your own risk (it talks to the X server from a background thread; a crash of the editor is possible). Sees the dialog's window title only (GTK draws the message and buttons itself); answers by key only (key:'default' = Return; key:'cancel' = Escape, refused on save prompts and three-button dialogs because Unity maps Escape to their middle slot — \"Don't Save\"). Wayland sessions are not supported.";

        public const string LinuxOptInReason =
            "Native dialog scanning is OFF by default on Linux: the X11 backend is experimental, untested on real hardware, and shares Xlib's process-global state with the editor's GTK main thread, so it could crash the editor. Opt in with UNITY_MCP_NATIVE_DIALOGS=detect (report only) or UNITY_MCP_NATIVE_DIALOGS=1 (also answer) in the editor's environment. Unity 6000.7+ still reports dialogs through EditorDialogEvents.";
        public const string OtherSupport =
            "no native dialog backend for this OS; only EditorDialogEvents (Unity 6000.7+) can report dialogs.";

        public static HostOs CurrentOs()
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return HostOs.Windows;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return HostOs.MacOS;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return HostOs.Linux;
            }
            catch { }
            return HostOs.Other;
        }

        /// <summary>
        /// Parses UNITY_MCP_NATIVE_DIALOGS. Unset or unrecognized → null (use
        /// the platform default).
        /// </summary>
        public static NativeDialogMode? ParseMode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "0": case "off": case "false": case "no": case "none": case "disabled":
                    return NativeDialogMode.Off;
                case "detect": case "read": case "readonly": case "read-only": case "report":
                    return NativeDialogMode.Detect;
                case "1": case "on": case "true": case "yes": case "answer": case "full":
                    return NativeDialogMode.Answer;
                default:
                    return null;
            }
        }

        public static ModalBackendSelection Select(HostOs os, Func<string, string> env)
        {
            env = env ?? (_ => null);
            var requested = ParseMode(env(EnvVar));
            var selection = new ModalBackendSelection { Os = os };

            switch (os)
            {
                case HostOs.Windows:
                    selection.BackendName = Win32;
                    selection.Mode = requested ?? NativeDialogMode.Answer;
                    selection.PlatformSupport = WindowsSupport;
                    break;

                case HostOs.MacOS:
                    selection.BackendName = MacAx;
                    selection.Mode = requested ?? NativeDialogMode.Detect;
                    selection.PlatformSupport = MacSupport;
                    break;

                case HostOs.Linux:
                {
                    selection.Experimental = true;
                    selection.PlatformSupport = LinuxSupport;
                    var problem = LinuxProblem(env);
                    if (problem != null)
                    {
                        selection.Code = CodeNotSupported;
                        selection.Reason = problem;
                        return selection;
                    }
                    selection.BackendName = X11;
                    // Opt-in only — see the file header (Xlib global state vs GTK).
                    selection.Mode = requested ?? NativeDialogMode.Off;
                    break;
                }

                default:
                    selection.Code = CodeNotSupported;
                    selection.Reason = "No native dialog backend exists for this operating system.";
                    selection.PlatformSupport = OtherSupport;
                    return selection;
            }

            if (selection.Mode == NativeDialogMode.Off)
            {
                selection.Code = CodeDisabled;
                selection.Reason = requested == null && os == HostOs.Linux
                    ? LinuxOptInReason
                    : $"Native dialog scanning is switched off ({EnvVar}={env(EnvVar)}).";
                selection.BackendName = "";
            }
            return selection;
        }

        /// <summary>
        /// Why the X11 backend cannot work in this Linux session, or null when
        /// it can. Wayland gives a client no way to list or drive another
        /// client's surfaces, and GTK (which draws Unity's dialogs on Linux)
        /// picks its Wayland backend in a Wayland session — so even with
        /// XWayland running, those dialogs are invisible to X11 unless the
        /// editor was started with GDK_BACKEND=x11.
        /// </summary>
        internal static string LinuxProblem(Func<string, string> env)
        {
            var display = env("DISPLAY");
            var sessionType = (env("XDG_SESSION_TYPE") ?? "").Trim().ToLowerInvariant();
            var wayland = sessionType == "wayland" || !string.IsNullOrEmpty(env("WAYLAND_DISPLAY"));
            var gdkBackend = (env("GDK_BACKEND") ?? "").Trim().ToLowerInvariant();
            var gdkForcesX11 = gdkBackend.StartsWith("x11", StringComparison.Ordinal);

            if (string.IsNullOrEmpty(display))
                return wayland
                    ? "Wayland session without an X server (DISPLAY is unset): Wayland offers no global window inspection or input injection, so the editor's dialogs cannot be seen or answered from inside the process. Answer them in the editor."
                    : "DISPLAY is unset — there is no X server to inspect (a -batchmode editor never shows dialogs).";

            if (wayland && !gdkForcesX11)
                return "Wayland session: GTK draws the editor's dialogs as Wayland surfaces, which no client can inspect or drive (no global window list, no input injection). Start the editor with GDK_BACKEND=x11 (runs under XWayland) to use the experimental X11 backend, or answer dialogs in the editor.";

            return null;
        }
    }

    /// <summary>Outcome of manage_dialog answer, shaped by <see cref="NativeDialogs.Answer"/>.</summary>
    internal sealed class ModalAnswerResult
    {
        /// <summary>clicked | still_open | no_dialog | unknown_button | ambiguous_button | unsupported_button | unsupported | answering_disabled | failed.</summary>
        public string Status = "";
        public string Note = "";
        /// <summary>
        /// Error code whenever nothing was pressed because of the request or
        /// the platform: INVALID_ARGS (unknown/ambiguous button or key),
        /// NOT_SUPPORTED, ACCESSIBILITY_PERMISSION_REQUIRED, DISABLED.
        /// </summary>
        public string Code = "";
        public string Fix = "";
        public string Via = "";
        public ModalDialogInfo Dialog = new ModalDialogInfo();
        /// <summary>The labels the request was matched against (unknown/ambiguous button).</summary>
        public List<string> AvailableButtons = new List<string>();
        /// <summary>Closest label to an unknown request, or null.</summary>
        public string DidYouMean;

        public bool IsError => !string.IsNullOrEmpty(Code);
    }

    /// <summary>
    /// The platform-agnostic half of dialog handling: owns the selected
    /// backend and implements inspect/answer (button resolution, key intents,
    /// waiting for the dialog to close) once for every backend.
    /// </summary>
    internal static class NativeDialogs
    {
        private const int CloseWaitMs = 3000;
        private const int ClosePollMs = 100;

        private static readonly object s_Lock = new object();
        private static ModalBackendSelection s_Selection;
        private static IModalBackend s_Backend;
        private static bool s_Initialized;

        public static ModalBackendSelection Selection { get { EnsureInit(); lock (s_Lock) return s_Selection; } }

        /// <summary>The active backend, or null when none applies / scanning is off.</summary>
        public static IModalBackend Backend { get { EnsureInit(); lock (s_Lock) return s_Backend; } }

        public static NativeDialogMode Mode => Selection.Mode;

        private static void EnsureInit()
        {
            lock (s_Lock)
            {
                if (s_Initialized) return;
                s_Initialized = true;
                try
                {
                    s_Selection = ModalBackendSelector.Select(ModalBackendSelector.CurrentOs(), Environment.GetEnvironmentVariable);
                    s_Backend = Create(s_Selection.BackendName, s_Selection.Mode);
                }
                catch (Exception ex)
                {
                    s_Selection = new ModalBackendSelection { Code = ModalBackendSelector.CodeNotSupported, Reason = "Backend selection failed: " + ex.Message };
                    s_Backend = null;
                }
            }
        }

        internal static IModalBackend Create(string name, NativeDialogMode mode = NativeDialogMode.Detect)
        {
            switch (name)
            {
                case ModalBackendSelector.Win32: return new Win32ModalBackend();
                case ModalBackendSelector.MacAx: return new MacAxModalBackend(requestPermission: mode == NativeDialogMode.Answer);
                case ModalBackendSelector.X11: return new X11ModalBackend();
                default: return null;
            }
        }

        /// <summary>Test hook: route everything to <paramref name="backend"/> until the returned scope is disposed.</summary>
        internal static IDisposable OverrideForTests(IModalBackend backend, NativeDialogMode mode, bool experimental = false)
        {
            EnsureInit();
            ModalBackendSelection previousSelection;
            IModalBackend previousBackend;
            lock (s_Lock)
            {
                previousSelection = s_Selection;
                previousBackend = s_Backend;
                s_Backend = backend;
                s_Selection = new ModalBackendSelection
                {
                    Os = previousSelection?.Os ?? HostOs.Other,
                    BackendName = backend?.Name ?? "",
                    Mode = mode,
                    Experimental = experimental,
                    PlatformSupport = "test backend"
                };
            }
            return new Restore(() =>
            {
                lock (s_Lock)
                {
                    s_Selection = previousSelection;
                    s_Backend = previousBackend;
                }
            });
        }

        private sealed class Restore : IDisposable
        {
            private Action _undo;
            public Restore(Action undo) { _undo = undo; }
            public void Dispose() { Interlocked.Exchange(ref _undo, null)?.Invoke(); }
        }

        /// <summary>True when the active backend may click/send keys right now (mode answer + healthy).</summary>
        public static bool CanAnswerNow()
        {
            var backend = Backend;
            if (backend == null || Mode != NativeDialogMode.Answer) return false;
            try { return backend.Probe().Ok; } catch { return false; }
        }

        public static ModalBackendHealth Health()
        {
            var backend = Backend;
            if (backend == null)
            {
                var sel = Selection;
                return ModalBackendHealth.Problem(string.IsNullOrEmpty(sel.Code) ? ModalBackendSelector.CodeNotSupported : sel.Code, sel.Reason, "");
            }
            try { return backend.Probe() ?? ModalBackendHealth.Healthy; }
            catch (Exception ex) { return ModalBackendHealth.Problem(ModalBackendSelector.CodeNotSupported, ex.Message, ""); }
        }

        /// <summary>Scan without ever throwing; empty when no backend or the backend is unhealthy.</summary>
        public static List<ModalDialogInfo> ScanSafe(IModalBackend backend)
        {
            if (backend == null) return new List<ModalDialogInfo>();
            try
            {
                var health = backend.Probe();
                if (health != null && !health.Ok) return new List<ModalDialogInfo>();
                return backend.Scan() ?? new List<ModalDialogInfo>();
            }
            catch { return new List<ModalDialogInfo>(); }
        }

        /// <summary>The blocking dialog right now (Present=false when none). Any thread.</summary>
        public static ModalDialogInfo Inspect()
        {
            var dialogs = ScanSafe(Backend);
            return dialogs.Count == 0 ? new ModalDialogInfo() : dialogs[0];
        }

        /// <summary>
        /// Answers the blocking dialog. Precedence: <paramref name="key"/>
        /// (default/cancel intent) → <paramref name="buttonIndex"/> (≥0) →
        /// <paramref name="requestedButton"/> (label or intent word).
        /// <paramref name="fallbackLabels"/> are button labels from another
        /// source (EditorDialogEvents) for a backend that cannot read buttons
        /// itself (X11) — used only to understand what the caller asked for.
        /// </summary>
        public static ModalAnswerResult Answer(string requestedButton, int buttonIndex, string key, IList<string> fallbackLabels = null)
        {
            var backend = Backend;
            var selection = Selection;
            if (backend == null)
                return new ModalAnswerResult
                {
                    Status = "unsupported",
                    Code = string.IsNullOrEmpty(selection.Code) ? ModalBackendSelector.CodeNotSupported : selection.Code,
                    Note = (string.IsNullOrEmpty(selection.Reason) ? "No native dialog backend is active." : selection.Reason) +
                           " This tool cannot click the dialog here — tell the user exactly which button to press in the Unity Editor.",
                    Fix = selection.Code == ModalBackendSelector.CodeDisabled ? $"Set {ModalBackendSelector.EnvVar}=1 (answer) or =detect (report only) in the editor's environment and restart the editor." : ""
                };

            var health = SafeProbe(backend);
            if (!health.Ok)
                return new ModalAnswerResult
                {
                    Status = "unsupported",
                    Code = health.Code,
                    Note = health.Reason + " This tool cannot answer the dialog until that is fixed — meanwhile tell the user which button to press.",
                    Fix = health.Fix
                };

            List<ModalDialogInfo> dialogs;
            try { dialogs = backend.Scan() ?? new List<ModalDialogInfo>(); }
            catch (Exception ex)
            {
                return new ModalAnswerResult { Status = "failed", Code = ToolErrorCodes.ToolError, Note = $"The {backend.Name} backend failed to scan for dialogs: {ex.Message}" };
            }
            if (dialogs.Count == 0)
                return new ModalAnswerResult { Status = "no_dialog", Note = "No modal dialog is blocking the editor right now." };

            var info = dialogs[0];

            if (info.IsCompilerProgress)
                return new ModalAnswerResult { Status = "no_dialog", Dialog = info, Note = "Unity is compiling scripts. This progress window has no choices." };

            if (!info.Answerable)
                return new ModalAnswerResult
                {
                    Status = "unsupported",
                    Code = ModalBackendSelector.CodeNotSupported,
                    Dialog = info,
                    Note = string.IsNullOrEmpty(info.Advice)
                        ? $"The {backend.Name} backend sees this dialog but cannot press its buttons. Ask the user to answer it in the Unity Editor."
                        : info.Advice
                };

            if (selection.Mode != NativeDialogMode.Answer)
                return new ModalAnswerResult
                {
                    Status = "answering_disabled",
                    Code = ModalBackendSelector.CodeNotSupported,
                    Dialog = info,
                    Note = $"The {backend.Name} backend runs detect-only on this platform ({(backend.Experimental ? "it is experimental and untested on real hardware, so it never clicks unless asked to" : "answering is opt-in here")}). Tell the user which button to press, or have them start the editor with {ModalBackendSelector.EnvVar}=1 to let this tool answer.",
                    Fix = $"Set {ModalBackendSelector.EnvVar}=1 in the editor's environment and restart the editor."
                };

            // ── What to press ─────────────────────────────────────────
            var plan = PlanPress(backend.CanPressButtons, info, requestedButton, buttonIndex, key, fallbackLabels);
            if (plan.Refusal != null) return plan.Refusal;
            var button = plan.Button;
            var sendKey = plan.Key;

            // ── Press ─────────────────────────────────────────────────
            ModalPressOutcome outcome;
            string what;
            try
            {
                if (button != null)
                {
                    what = $"'{button.Label}'";
                    Debug.LogWarning($"[UnityMCP] Answering modal '{info.Title}' by clicking {what} via {backend.Name} (requested by an MCP client). {ConsequenceOf(info.Kind, ModalDialogs.Normalize(button.Label))}");
                    outcome = backend.PressButton(info, button);
                }
                else
                {
                    what = sendKey == ModalKey.Cancel ? "Escape (cancel)" : "Return (default button)";
                    Debug.LogWarning($"[UnityMCP] Answering modal '{info.Title}' by sending {what} via {backend.Name} (requested by an MCP client).");
                    outcome = backend.PressKey(info, sendKey);
                }
            }
            catch (Exception ex)
            {
                outcome = ModalPressOutcome.Fail(ex.Message);
                what = button != null ? $"'{button.Label}'" : sendKey;
            }

            if (outcome == null || (!outcome.Sent && !outcome.Unconfirmed))
                return new ModalAnswerResult
                {
                    Status = "failed", Code = ToolErrorCodes.ToolError, Dialog = info, Via = outcome?.Via ?? "",
                    Note = $"Could not deliver {what} to the dialog: {outcome?.Error ?? "unknown error"}. Ask the user to answer it in the editor."
                };

            // The click/key is processed by the dialog's own loop, so it closes
            // within a few frames. Poll rather than report an outcome we have
            // not observed.
            var consequence = button != null ? ConsequenceOf(info.Kind, ModalDialogs.Normalize(button.Label)) : "";
            for (var waited = 0; waited < CloseWaitMs; waited += ClosePollMs)
            {
                Thread.Sleep(ClosePollMs);
                var after = ScanSafe(backend);
                if (after.All(d => d.Id != info.Id))
                {
                    PublishScan(backend, after, answerable: true);
                    var followUp = after.Count > 0 ? $" Another dialog is now open ('{after[0].Title}') — inspect it with unity_manage_dialog {{action:'get'}}." : " The editor main thread is unblocked.";
                    var reported = outcome.Unconfirmed ? $" (the platform reported {outcome.Error})" : "";
                    return new ModalAnswerResult
                    {
                        Status = "clicked", Dialog = info, Via = outcome.Via,
                        Note = $"Sent {what}{reported}; the dialog closed.{followUp}{(consequence.Length > 0 ? " " + consequence : "")} Any tool call that failed with a 'blocked' error is still queued in Unity and will now execute — do not blindly re-send it; check the resulting editor state first."
                    };
                }
            }

            if (outcome.Unconfirmed)
                return new ModalAnswerResult
                {
                    Status = "failed", Code = ToolErrorCodes.ToolError, Dialog = info, Via = outcome.Via,
                    Note = $"Could not deliver {what} to the dialog: {outcome.Error}, and it is still open after {CloseWaitMs / 1000}s. Ask the user to answer it in the editor."
                };

            return new ModalAnswerResult
            {
                Status = "still_open", Dialog = info, Via = outcome.Via,
                Note = $"Sent {what} but the dialog is still open after {CloseWaitMs / 1000}s — the input may not have been accepted" +
                       (backend.Experimental ? $" (the {backend.Name} backend is experimental and untested on real hardware)" : "") +
                       ". Run unity_manage_dialog {action:'get'} again; if it persists, ask the user to answer it in the editor."
            };
        }

        /// <summary>The button a key intent stands for on a backend that can press buttons.</summary>
        internal static ModalButtonInfo ButtonForKey(ModalDialogInfo info, string key)
        {
            if (key == ModalKey.Default)
                return info.Buttons.Find(b => b.IsDefault);
            if (key == ModalKey.Cancel)
                return info.Buttons.Find(b => b.IsCancel) ?? info.Buttons.Find(b => b.Role == ModalButtonRole.Cancel);
            return null;
        }

        /// <summary>What <see cref="Answer"/> will press — a button, a key, or a refusal (nothing pressed).</summary>
        internal sealed class PressPlan
        {
            public ModalButtonInfo Button;
            public string Key;
            public ModalAnswerResult Refusal;
        }

        /// <summary>
        /// Pure decision of what an answer request presses. Never guesses: an
        /// unknown or ambiguous button is INVALID_ARGS (with the real labels),
        /// and a key-only backend refuses anything it cannot reach safely.
        /// </summary>
        internal static PressPlan PlanPress(bool canPressButtons, ModalDialogInfo info, string requestedButton, int buttonIndex, string key, IList<string> fallbackLabels)
        {
            var plan = new PressPlan();
            var normalizedKey = (key ?? "").Trim().ToLowerInvariant();

            if (normalizedKey.Length > 0)
            {
                if (!ModalKey.All.Contains(normalizedKey))
                {
                    plan.Refusal = Invalid(info, info.Labels, $"key must be one of: {string.Join(", ", ModalKey.All)}.", StringSuggest.Closest(normalizedKey, ModalKey.All));
                    return plan;
                }

                if (canPressButtons)
                {
                    plan.Button = ButtonForKey(info, normalizedKey);
                    if (plan.Button == null)
                        plan.Refusal = Invalid(info, info.Labels, $"The dialog does not mark a {normalizedKey} button. Answer by index instead — {DescribeButtons(info)}.", null);
                    return plan;
                }
                plan.Key = normalizedKey;
            }
            else if (canPressButtons)
            {
                if (buttonIndex >= 0)
                {
                    if (buttonIndex >= info.Buttons.Count)
                    {
                        plan.Refusal = Invalid(info, info.Labels, $"buttonIndex {buttonIndex} is out of range; the dialog has {info.Buttons.Count} button(s): {DescribeButtons(info)}.", null);
                        return plan;
                    }
                    plan.Button = info.Buttons[buttonIndex];
                    return plan;
                }

                var match = ModalDialogs.ResolveButton(requestedButton, info.Labels);
                if (match.IsAmbiguous)
                {
                    plan.Refusal = Ambiguous(info, requestedButton, match.Ambiguous);
                    return plan;
                }
                plan.Button = match.Label == null ? null : info.Buttons.Find(b => ModalDialogs.Normalize(b.Label) == match.Label);
                if (plan.Button == null)
                    plan.Refusal = Invalid(info, info.Labels,
                        $"The dialog has no button matching '{requestedButton}'. Answer by index instead — {DescribeButtons(info)}.",
                        SuggestButton(requestedButton, info.Labels));
                return plan;
            }
            else
            {
                // Key-only backend (X11): a specific button can only be reached
                // when the request clearly means "cancel" (Escape). Anything
                // else could land on the wrong button of a save prompt, so it
                // is refused rather than guessed (no Tab-cycling).
                var labels = info.Buttons.Count > 0 ? info.Labels : (fallbackLabels?.ToList() ?? new List<string>());
                string wanted = null;
                if (buttonIndex >= 0)
                {
                    if (buttonIndex < labels.Count) wanted = labels[buttonIndex];
                    else if (labels.Count > 0)
                    {
                        plan.Refusal = Invalid(info, labels, $"buttonIndex {buttonIndex} is out of range; the dialog has {labels.Count} button(s): {ListLabels(labels)}.", null);
                        return plan;
                    }
                }
                else if (!string.IsNullOrEmpty(requestedButton))
                {
                    var match = ModalDialogs.ResolveButton(requestedButton, labels);
                    if (match.IsAmbiguous)
                    {
                        plan.Refusal = Ambiguous(info, requestedButton, match.Ambiguous);
                        return plan;
                    }
                    if (match.Label == null && labels.Count > 0)
                    {
                        plan.Refusal = Invalid(info, labels, $"The dialog has no button matching '{requestedButton}'; its buttons are: {ListLabels(labels)}.",
                            SuggestButton(requestedButton, labels));
                        return plan;
                    }
                    wanted = match.Label ?? requestedButton;
                }

                if (wanted != null && ModalDialogs.RoleOf(wanted) == ModalButtonRole.Cancel)
                    plan.Key = ModalKey.Cancel;
                else
                {
                    plan.Refusal = new ModalAnswerResult
                    {
                        Status = "unsupported_button",
                        Code = ModalBackendSelector.CodeNotSupported,
                        Dialog = info,
                        AvailableButtons = labels,
                        Note = "This backend cannot click a specific button: GTK draws the dialog's buttons itself, so they are not separate windows. Use key:'default' (Return — the dialog's default button, normally its affirmative first choice such as OK/Save; check 'message' first) or key:'cancel' (Escape — only on dialogs with at most two known buttons that are not save prompts). For any other button, click it yourself in the editor / ask the user to."
                    };
                    return plan;
                }
            }

            // Key-only backends: Escape is not "the Cancel button" on Unity's
            // dialogs. Unity maps it to the CANCEL SLOT of DisplayDialogComplex
            // — the MIDDLE parameter, which on the save prompt is "Don't
            // Save". Sending it there throws the user's work away.
            if (!canPressButtons && plan.Key == ModalKey.Cancel)
            {
                var labels = info.Buttons.Count > 0 ? info.Labels : (fallbackLabels?.ToList() ?? new List<string>());
                var escapeProblem = EscapeRefusalReason(info, labels);
                if (escapeProblem != null)
                {
                    plan.Key = null;
                    plan.Refusal = new ModalAnswerResult
                    {
                        Status = "unsupported_button",
                        Code = ModalBackendSelector.CodeNotSupported,
                        Dialog = info,
                        AvailableButtons = labels,
                        Note = escapeProblem + " Nothing was sent — click the button yourself in the editor (or ask the user to)."
                    };
                }
            }
            return plan;
        }

        /// <summary>
        /// Why a cancel intent must not be sent as Escape on a key-only
        /// backend, or null when it is safe: the dialog's labels are known,
        /// it has at most two buttons, and it is not a save prompt.
        /// </summary>
        internal static string EscapeRefusalReason(ModalDialogInfo info, IList<string> labels)
        {
            labels = labels ?? new List<string>();
            var kind = ModalDialogs.Classify(info?.Title, info?.Message, labels);
            var savePrompt = kind == ModalKind.SaveChanges || (info != null && info.Kind == ModalKind.SaveChanges) ||
                             labels.Any(l => ModalDialogs.IsDiscard(l));
            if (savePrompt)
                return "This is a save-changes prompt: on Linux/X11 a cancel is sent as Escape, and Unity maps Escape to the save prompt's \"Don't Save\" slot, so it would DISCARD unsaved work instead of cancelling.";
            if (labels.Count == 0)
                return "The dialog's buttons are unknown (X11 cannot read them and EditorDialogEvents, Unity 6000.7+, did not report them), so it cannot be ruled out that Escape lands on a destructive button (Unity maps Escape to a dialog's middle 'cancel' slot).";
            if (labels.Count > 2)
                return $"The dialog has {labels.Count} buttons; Unity maps Escape to the middle ('cancel') slot of a three-button dialog, which is not necessarily the button labelled Cancel.";
            return null;
        }

        /// <summary>Did-you-mean for an unknown button — never across a negation ("save" is not "Don't Save").</summary>
        internal static string SuggestButton(string requested, IEnumerable<string> labels)
        {
            var negated = ModalDialogs.IsNegated(requested);
            return StringSuggest.Closest(requested, (labels ?? Enumerable.Empty<string>()).Where(l => ModalDialogs.IsNegated(l) == negated));
        }

        private static string ListLabels(IList<string> labels) =>
            string.Join(", ", labels.Select((l, i) => $"[{i}] '{l}'"));

        private static ModalAnswerResult Invalid(ModalDialogInfo info, IList<string> labels, string note, string didYouMean) => new ModalAnswerResult
        {
            Status = "unknown_button",
            Code = ToolErrorCodes.InvalidArgs,
            Dialog = info,
            AvailableButtons = labels?.ToList() ?? new List<string>(),
            DidYouMean = didYouMean,
            Note = note + (string.IsNullOrEmpty(didYouMean) ? "" : $" Did you mean '{didYouMean}'?")
        };

        private static ModalAnswerResult Ambiguous(ModalDialogInfo info, string requested, List<string> candidates) => new ModalAnswerResult
        {
            Status = "ambiguous_button",
            Code = ToolErrorCodes.InvalidArgs,
            Dialog = info,
            AvailableButtons = info.Buttons.Count > 0 ? info.Labels : candidates,
            Note = $"'{requested}' matches more than one button ({string.Join(", ", candidates.Select(c => $"'{c}'"))}); nothing was pressed. Give the exact label or answer by buttonIndex — {(info.Buttons.Count > 0 ? DescribeButtons(info) : ListLabels(candidates))}."
        };

        /// <summary>Folds a scan into DialogTracker (first dialog wins; empty = cleared).</summary>
        internal static void PublishScan(IModalBackend backend, List<ModalDialogInfo> dialogs, bool answerable)
        {
            if (backend == null) return;
            if (dialogs == null || dialogs.Count == 0)
            {
                DialogTracker.OnClearedNative(backend.Authoritative);
                return;
            }
            var d = dialogs[0];
            if (d.IsCompilerProgress)
            {
                DialogTracker.OnClearedNative(authoritative: false);
                return;
            }
            DialogTracker.OnShownNative(backend.Name, d.Id, d.Title, d.Message, d.Kind, d.Labels,
                answerable: answerable && d.Answerable, textComplete: d.TextComplete, category: d.Category, securityPrompt: d.SecurityPrompt, categoryBasis: d.CategoryBasis);
        }

        private static ModalBackendHealth SafeProbe(IModalBackend backend)
        {
            try { return backend.Probe() ?? ModalBackendHealth.Healthy; }
            catch (Exception ex) { return ModalBackendHealth.Problem(ModalBackendSelector.CodeNotSupported, ex.Message, ""); }
        }

        internal static string DescribeButtons(ModalDialogInfo info) =>
            info.Buttons.Count == 0
                ? "this dialog exposes no clickable buttons"
                : "available: " + string.Join(", ", info.Buttons.ConvertAll(b => $"[{b.Index}] '{b.Label}'"));

        internal static string ConsequenceOf(string kind, string normalizedLabel)
        {
            if (kind == ModalKind.ExternalChange)
                return "The on-disk version is loaded; unsaved in-memory changes to the affected file(s) are discarded.";
            if (ModalDialogs.IsDiscard(normalizedLabel))
                return "Unsaved changes are DISCARDED.";
            if (ModalDialogs.IsSave(normalizedLabel))
                return "Modified scenes/assets are written to disk.";
            return "";
        }

        /// <summary>The `backend` block of manage_dialog get.</summary>
        public static Dictionary<string, object> DescribeBackend()
        {
            var selection = Selection;
            var backend = Backend;
            var health = Health();
            var d = new Dictionary<string, object>
            {
                { "name", backend?.Name ?? "" },
                { "mode", selection.ModeName },
                { "healthy", backend != null && health.Ok },
                { "experimental", selection.Experimental },
                { "canPressButtons", backend?.CanPressButtons ?? false },
                { "answerKeys", backend != null ? ModalKey.All.Cast<object>().ToList() : new List<object>() }
            };
            if (!health.Ok)
            {
                d["code"] = health.Code;
                if (!string.IsNullOrEmpty(health.Reason)) d["reason"] = health.Reason;
                if (!string.IsNullOrEmpty(health.Fix)) d["fix"] = health.Fix;
            }
            return d;
        }
    }
}

#endif
