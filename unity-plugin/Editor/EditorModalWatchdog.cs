// EditorModalWatchdog — detects, reports and (by policy) answers modal dialogs
// that block the Unity Editor's main thread.
//
// A native modal dialog (e.g. "Scene(s) Have Been Modified — do you want to
// save?") runs its own message loop on the main thread: the editor stops
// ticking, SynchronizationContext posts never execute, and every queued MCP
// tool call stalls forever while the bridge still looks perfectly healthy
// (the port file is written by a background timer and "working" heartbeats
// are sent from the thread pool).
//
// This watchdog runs a background timer that:
//   1. DETECTS a true modal through the platform's IModalBackend (see
//      ModalBackend.cs): Win32 on Windows (verified; Unity-drawn modal windows
//      are reported as kind "unity-modal", never answered); the Accessibility
//      API on macOS (verified; answering opt-in); X11 on Linux (EXPERIMENTAL,
//      untested on real hardware; only when opted in).
//   2. CLASSIFIES it (see ModalDialogPolicy) and reads its button labels.
//   3. AUTO-ANSWERS it when the policy says so AND the backend runs in answer
//      mode (default on Windows; opt-in via UNITY_MCP_NATIVE_DIALOGS=1 on
//      macOS/Linux; never for a Yes/No or otherwise unrecognized dialog): "modified externally" → Reload by default; "save your
//      changes?" → only when the agent/user has set a save-changes policy
//      (default "ask"). Actions are logged loudly.
//   4. PUBLISHES health state (EditorHealth, via DialogTracker) that MCPServer
//      folds into the port file and uses to fail pending requests fast with an
//      actionable error instead of heartbeating forever.
//   5. HEARTBEAT: independent of any backend, checks that the main thread
//      still refreshes the EditorStateSampler snapshot. A stale snapshot is
//      first answered with a wake (EditorWaker + EditorAutoTick — an idle,
//      unfocused editor may simply have stopped ticking); one that stays
//      stale past HeartbeatMonitor.StallAfterMs (outside declared long
//      operations / compilation / asset updates / play-mode transitions, and
//      unless EditorBusy names known work — then EditorHealth.HeartbeatBusy)
//      sets EditorHealth.HeartbeatStalled, so get_status reports "stalled"
//      even when no MCP work is queued (MainThreadPump only notices stalls
//      while it has work to drain).
//
// Everything here runs off the main thread on purpose: the main thread is the
// one the dialog is blocking.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Threading;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>
    /// Snapshot of a blocking modal dialog, safe to hand to a client.
    /// </summary>
    internal sealed class ModalDialogInfo
    {
        public bool Present;
        /// <summary>Backend-stable id: "win32:0x…" (HWND), "ax:…" (content hash), "x11:0x…" (XID).</summary>
        public string Id = "";
        /// <summary>Backend that read it: "win32" | "macos-ax" | "x11".</summary>
        public string Source = "";
        /// <summary>Native handle when the platform has one (HWND, XID); 0 otherwise.</summary>
        public long NativeId;
        /// <summary>Best-effort naming; "unknown" for anything the word lists do not recognize (localized editors included).</summary>
        public string Kind = "";
        public string Title = "";
        public string Message = "";
        /// <summary>
        /// False when the backend cannot read the dialog's body text or
        /// buttons (X11: GTK draws them inside the window). Message/Buttons
        /// are then empty and must come from EditorDialogEvents, if anywhere.
        /// </summary>
        public bool TextComplete = true;
        /// <summary>Every button of the dialog, read from the window — answer by Index to bypass all naming heuristics.</summary>
        public List<ModalButtonInfo> Buttons = new List<ModalButtonInfo>();
        /// <summary>Asset paths the dialog names (which scenes/prefabs are at stake), when it names any.</summary>
        public List<string> Paths = new List<string>();
        /// <summary>"scenes" | "prefabs" | "assets" | "" — what those paths are.</summary>
        public string Subject = "";
        /// <summary>
        /// False when the backend can see the dialog but has no way to press
        /// its buttons (a Unity-drawn modal window — kind "unity-modal").
        /// Such a dialog is reported and never answered.
        /// </summary>
        public bool Answerable = true;
        /// <summary>What to tell the user when the dialog cannot be answered from here ("" otherwise).</summary>
        public string Advice = "";
        /// <summary>Finer naming of a unity-modal window (<see cref="ModalCategory"/>), "" when none applies.</summary>
        public string Category = "";
        /// <summary>Why <see cref="Category"/> was given: <see cref="ModalCategory.ByTitle"/> or <see cref="ModalCategory.ByImportInFlight"/> ("" without a category).</summary>
        public string CategoryBasis = "";
        /// <summary>A security decision (package trust prompt): it belongs to the user and is never answered by a tool.</summary>
        public bool SecurityPrompt;

        public List<string> Labels => Buttons.ConvertAll(b => b.Label);

        // The title alone also occurs on compiler errors and user-choice dialogs.
        public bool HasInteractiveControl;
        public bool IsCompilerProgress => Source == ModalBackendSelector.Win32 && TextComplete && !HasInteractiveControl &&
            !SecurityPrompt && Buttons.Count == 0 && Title == "Compiling Scripts" &&
            System.Text.RegularExpressions.Regex.IsMatch(Message ?? "",
                @"\A(?:Compiling C#|IL postprocessing|IL Post Processing) \([^()\r\n]+\)\z");
    }

    /// <summary>
    /// Shared health flags: written by <see cref="EditorModalWatchdog"/> on its
    /// timer thread, read by MCPServer (port file writer + heartbeat loops).
    /// </summary>
    internal static class EditorHealth
    {
        public static volatile bool ModalPresent;
        // Refreshed by the native scanner while the Editor thread is occupied.
        // A stopped scanner must not leave the Editor in compilation forever.
        private static long s_CompilerSeen;
        private static long s_CompilerPhaseStarted;
        private static string s_CompilerPhase;
        public static void ObserveCompilerProgress(string phase)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (Interlocked.Exchange(ref s_CompilerPhase, phase) != phase)
                Interlocked.Exchange(ref s_CompilerPhaseStarted, now);
            Interlocked.Exchange(ref s_CompilerSeen, phase == null ? 0 : now);
        }
        public static bool CompilerProgress
        {
            get
            {
                var seen = Interlocked.Read(ref s_CompilerSeen);
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                return seen != 0 && now - seen < 6L * System.Diagnostics.Stopwatch.Frequency &&
                    now - Interlocked.Read(ref s_CompilerPhaseStarted) < 300L * System.Diagnostics.Stopwatch.Frequency;
            }
        }
        public static volatile string ModalTitle = "";
        public static volatile string ModalText = "";
        public static volatile string ModalKindName = "";
        /// <summary>Button labels of the current dialog, joined with " | " for lock-free publication.</summary>
        public static volatile string ModalButtons = "";
        public static volatile bool AutoDismissAttempted;
        /// <summary>Which detector saw the dialog: "win32" / "macos-ax" / "x11" (native) or "editor-events" (report only).</summary>
        public static volatile string ModalSource = "";
        public static volatile string ModalId = "";
        public static volatile string ModalLevel = "";
        /// <summary>True when a native backend in answer mode sees it, i.e. manage_dialog can answer it.</summary>
        public static volatile bool ModalAnswerable;
        /// <summary><see cref="ModalCategory"/> of the current dialog ("" when none applies).</summary>
        public static volatile string ModalCategoryName = "";
        /// <summary>Why the category was given (<see cref="ModalCategory.ByTitle"/> / <see cref="ModalCategory.ByImportInFlight"/>; "" without one).</summary>
        public static volatile string ModalCategoryBasis = "";
        /// <summary>The current dialog is a security decision (package trust prompt) that only the user may take.</summary>
        public static volatile bool ModalSecurityPrompt;

        /// <summary>Only the user can clear the current dialog: nothing here can answer it, or it is a security decision.</summary>
        public static bool ModalUserActionRequired => ModalPresent && (!ModalAnswerable || ModalSecurityPrompt);

        // Generic main-thread liveness (set by MainThreadPump): true when a
        // posted drain has not executed for several seconds while work is
        // pending — catches blockages that aren't a recognizable dialog.
        public static volatile bool MainThreadStalled;

        /// <summary>
        /// Main-thread heartbeat (set by EditorModalWatchdog): true when the
        /// EditorStateSampler snapshot has not been refreshed for
        /// <see cref="HeartbeatMonitor.StallAfterMs"/> although the editor was
        /// nudged awake, outside declared long operations / compilation /
        /// asset updates. Unlike <see cref="MainThreadStalled"/> it does not
        /// need queued MCP work to notice a wedged editor.
        /// </summary>
        public static volatile bool HeartbeatStalled;

        /// <summary>Either stall signal — what the derived editor state should see.</summary>
        public static bool AnyStall => (MainThreadStalled || HeartbeatStalled) && !CompilerProgress;

        public static bool Blocked => ModalPresent || AnyStall;

        // Known work that explains an unresponsive main thread (EditorBusy),
        // published instead of a stall flag by the pump and the heartbeat; and
        // the escalated verdict behind a stall, so its text names that work.
        public static volatile BusyVerdict PumpBusy;
        public static volatile BusyVerdict HeartbeatBusy;
        public static volatile BusyVerdict PumpStallContext;
        public static volatile BusyVerdict HeartbeatStallContext;

        /// <summary>Known work keeping the main thread busy right now (null when none / when stalled).</summary>
        public static BusyVerdict Busy => AnyStall || ModalPresent ? null : PumpBusy ?? HeartbeatBusy;

        /// <summary>Raised (from any thread) when a stall or busy flag flips, so the port file is rewritten at once.</summary>
        public static Action Changed;

        public static void NotifyChanged()
        {
            try { Changed?.Invoke(); } catch { }
        }

        /// <summary>One-line human/agent-readable description of the blockage.</summary>
        public static string Describe()
        {
            if (ModalPresent && ModalSecurityPrompt)
                return (ModalCategoryBasis == ModalCategory.ByImportInFlight
                           // Only the running import says so (the title is not the English one): hedge.
                           ? $"A window drawn by Unity ('{ModalTitle}') is blocking the Unity editor main thread while a package import runs: probably Unity's package security prompt (a package being imported is unsigned or its signature is invalid). If it is only the import's progress window, it closes by itself. "
                           : $"Unity's package security prompt ('{ModalTitle}') is blocking the Unity editor main thread: a package being imported is unsigned or its signature is invalid. ") +
                       "This is a security decision for the user — tell them; never answer it (unity_manage_dialog cannot press it either). " +
                       "Once it is closed, check what was really imported (manage_asset_store inspect {packagePath}) instead of assuming. " +
                       "Import .unitypackage files with manage_asset_store import {packagePath, onlyPaths?} instead: it asks for the user's OK (confirm:true) up front and reports outcome/importedAssets. Queued tool calls resume by themselves once the prompt closes.";
            if (ModalPresent && ModalKindName == ModalKind.UnityModal)
                return $"A modal window drawn by Unity itself ('{ModalTitle}') is blocking the Unity editor main thread. Its buttons are not native controls, so unity_manage_dialog cannot press them — ask the user to close it or press its button in the Unity Editor. Queued tool calls resume by themselves once it closes.";
            if (ModalPresent)
            {
                var s = $"A modal dialog is blocking the Unity editor main thread: '{ModalTitle}'";
                if (!string.IsNullOrEmpty(ModalText)) s += $" — {ModalText.Replace('\n', ' ')}";
                if (!string.IsNullOrEmpty(ModalButtons)) s += $" [buttons: {ModalButtons}]";
                s += AutoDismissAttempted
                    ? ". Auto-answer was attempted but the dialog is still open."
                    : ".";
                if (ModalAnswerable)
                    s += " Answer it with unity_manage_dialog {action:'answer', button:'<label>'} or {action:'answer', buttonIndex:N} " +
                         "(inspect it first with unity_manage_dialog {action:'get'}); that tool works while the editor is blocked. " +
                         "If you cannot decide, ask the user to dismiss the dialog in the Unity Editor.";
                else
                    s += " This editor cannot click it from here (unity_manage_dialog {action:'get'} says why) — tell the user exactly which button to press in the Unity Editor.";
                return s;
            }
            if (MainThreadStalled)
            {
                var context = PumpStallContext;
                if (context != null && context.Work.Count > 0) return context.Summary;
                return "The Unity editor main thread is not processing work (stalled for several seconds). Likely causes: a modal dialog, a long synchronous import/bake, or a hung editor. " +
                       "Check unity_manage_dialog {action:'get'} for a dialog this watchdog could not classify, and unity_get_status; if the blockage persists, ask the user to look at the Unity Editor.";
            }
            if (HeartbeatStalled)
            {
                var context = HeartbeatStallContext;
                if (context != null && context.Work.Count > 0) return context.Summary;
                return $"The Unity editor main thread has not ticked for over {HeartbeatMonitor.StallAfterMs / 1000}s (no editor-state sample although it was woken). Likely causes: a modal window this tool cannot see, a long synchronous operation, or a hung editor. " +
                       "Check unity_manage_dialog {action:'get'}; if the blockage persists, ask the user to look at the Unity Editor.";
            }
            return "";
        }

        public static void Set(string title, string text, string kind, IEnumerable<string> buttons)
        {
            ModalTitle = title ?? "";
            ModalText = text ?? "";
            ModalKindName = kind ?? "";
            ModalButtons = buttons == null ? "" : string.Join(" | ", buttons);
            ModalPresent = true;
        }

        public static void Clear()
        {
            ModalPresent = false;
            AutoDismissAttempted = false;
            ModalTitle = "";
            ModalText = "";
            ModalKindName = "";
            ModalButtons = "";
            ModalSource = "";
            ModalId = "";
            ModalLevel = "";
            ModalAnswerable = false;
            ModalCategoryName = "";
            ModalCategoryBasis = "";
            ModalSecurityPrompt = false;
        }

        /// <summary>Machine-readable facts about the blockage for the port file and EDITOR_BUSY data (empty when nothing blocks).</summary>
        public static Dictionary<string, object> DescribeFields()
        {
            var d = new Dictionary<string, object>();
            if (!ModalPresent) return d;
            d["blockedKind"] = ModalKindName ?? "";
            d["blockedAnswerable"] = ModalAnswerable;
            d["userActionRequired"] = ModalUserActionRequired;
            if (ModalSecurityPrompt) d["securityPrompt"] = true;
            if (!string.IsNullOrEmpty(ModalCategoryName)) d["blockedCategory"] = ModalCategoryName;
            if (!string.IsNullOrEmpty(ModalCategoryBasis)) d["blockedCategoryBasis"] = ModalCategoryBasis;
            return d;
        }
    }

    internal enum HeartbeatVerdict
    {
        /// <summary>Not judged: never sampled, or a declared long operation / compile / asset update holds the main thread on purpose.</summary>
        Exempt,
        Fresh,
        /// <summary>Getting old — wake the editor loop (an unfocused Windows editor can stop ticking when idle).</summary>
        Nudge,
        /// <summary>Old despite the nudges — the main thread is not ticking.</summary>
        Stalled
    }

    /// <summary>
    /// Pure main-thread heartbeat rule. EditorStateSampler refreshes its
    /// snapshot every 0.25 s from EditorApplication.update; an idle editor
    /// keeps doing so once woken (EditorWaker + EditorAutoTick), so a snapshot
    /// that stays older than <see cref="StallAfterMs"/> through several
    /// nudges means the main thread is stuck — e.g. in a Unity-drawn modal
    /// loop that no native backend can see — even with no MCP work queued.
    /// </summary>
    internal static class HeartbeatMonitor
    {
        public const long NudgeAfterMs = 2_000;
        public const long StallAfterMs = 10_000;

        /// <summary>
        /// True while the main thread provably runs MCP work: a call inside its
        /// synchronous section, or one that reported McpProgress recently
        /// (wired by MCPServer). That holds the main thread on purpose — work,
        /// not a stall, and flagging it would fail the very request that is
        /// running with EDITOR_BUSY. An async call merely in flight is weaker
        /// evidence, judged by EditorBusy with a bound. Until this is wired,
        /// the production heartbeat stays inert (never reports).
        /// </summary>
        public static Func<bool> McpWorkExecuting;

        public static HeartbeatVerdict Evaluate(EditorStateSnapshot snapshot, string longOperation) =>
            Evaluate(snapshot, longOperation, mcpWorkExecuting: false);

        public static HeartbeatVerdict Evaluate(EditorStateSnapshot snapshot, string longOperation, bool mcpWorkExecuting)
        {
            if (!snapshot.Sampled) return HeartbeatVerdict.Exempt;
            if (!string.IsNullOrEmpty(longOperation)) return HeartbeatVerdict.Exempt;
            if (mcpWorkExecuting) return HeartbeatVerdict.Exempt;
            // The last sample saw a compile / asset update (or a domain reload
            // starting): a synchronous import holds the main thread by design.
            if (snapshot.LiveCompilation || (!snapshot.IsCompiling && snapshot.IsUpdating)) return HeartbeatVerdict.Exempt;
            // Entering / exiting play mode (domain reload, scene load, game
            // Awake/Start) — up to a bound, then it is a stall again.
            if (snapshot.WillChangePlaymode && snapshot.AgeMs < EditorBusy.TransitionBoundMs) return HeartbeatVerdict.Exempt;
            if (snapshot.AgeMs >= StallAfterMs) return HeartbeatVerdict.Stalled;
            if (snapshot.AgeMs >= NudgeAfterMs) return HeartbeatVerdict.Nudge;
            return HeartbeatVerdict.Fresh;
        }
    }

    internal sealed class EditorModalWatchdog : IDisposable
    {
        private const int IntervalMs = 2000;
        private const int MaxDismissAttemptsPerDialog = 5;

        private readonly IModalBackend _backend;
        private readonly NativeDialogMode _mode;
        private readonly Timer _timer;
        private readonly bool _heartbeat;
        private readonly Func<EditorStateSnapshot> _snapshot;
        private readonly Func<string> _longOperation;
        private readonly Func<bool?> _mcpWorkExecuting;
        private readonly Func<long, BusyVerdict> _knownWork;
        private readonly Action _nudge;
        private readonly bool _ownsX11ErrorHandler;
        private string _dismissTarget;
        private int _dismissAttempts;
        private int _ticking;
        private bool _disposed;
        private string _lastHealthCode = "";

        /// <summary>
        /// Production: the platform backend chosen by ModalBackendSelector plus
        /// the main-thread heartbeat, on a 2 s timer. Must be constructed on
        /// the main thread (MCPServer.Start) — the X11 backend installs its X
        /// error handler here, never from the timer thread.
        /// </summary>
        public EditorModalWatchdog() : this(NativeDialogs.Backend, NativeDialogs.Mode, startTimer: true, heartbeat: true, installX11Handler: true,
            knownWork: EditorBusy.Current)
        {
            _production = true;
        }

        private readonly bool _production;

        /// <summary>
        /// Tests: an explicit backend, optionally without the timer (drive it
        /// with <see cref="RunOnce"/>). The heartbeat is off unless asked for;
        /// its inputs (snapshot, long-operation label, wake action) are
        /// injectable so the rule can be driven deterministically.
        /// </summary>
        internal EditorModalWatchdog(IModalBackend backend, NativeDialogMode mode, bool startTimer,
            bool heartbeat = false, Func<EditorStateSnapshot> snapshot = null, Func<string> longOperation = null, Action nudge = null,
            bool installX11Handler = false, Func<bool> mcpWorkExecuting = null, Func<long, BusyVerdict> knownWork = null)
        {
            _backend = backend;
            _mode = backend == null ? NativeDialogMode.Off : mode;
            _heartbeat = heartbeat;
            _snapshot = snapshot ?? EditorStateSampler.Snapshot;
            _longOperation = longOperation ?? (() => LongOperations.Current);
            // Default: the MCPServer hook; null result = not wired → see CheckHeartbeat.
            _mcpWorkExecuting = mcpWorkExecuting != null ? () => mcpWorkExecuting() : (Func<bool?>)(() => HeartbeatMonitor.McpWorkExecuting?.Invoke());
            // Tests get no live work unless they inject it (the test runner's own call would count).
            _knownWork = knownWork ?? (_ => null);
            _nudge = nudge ?? DefaultNudge;

            var scanning = _backend != null && _mode != NativeDialogMode.Off;
            if (scanning)
            {
                if (installX11Handler && _backend is X11ModalBackend)
                {
                    var error = X11ModalBackend.InstallErrorHandler();
                    _ownsX11ErrorHandler = error == null;
                    Debug.LogWarning($"[UnityMCP] EXPERIMENTAL Linux/X11 native-dialog backend enabled by {ModalBackendSelector.EnvVar} ({(_mode == NativeDialogMode.Answer ? "answer" : "detect-only")} mode). It is UNTESTED ON REAL HARDWARE and talks to the X server from a background thread while the editor's GTK main thread also uses Xlib (no XInitThreads) — if the editor becomes unstable or crashes, unset {ModalBackendSelector.EnvVar}." +
                                     (error == null ? "" : $" Not starting it: {error}"));
                }
                else if (_backend.Experimental)
                    Debug.Log($"[UnityMCP] Native modal-dialog backend '{_backend.Name}' active in {(_mode == NativeDialogMode.Answer ? "answer" : "detect-only")} mode — EXPERIMENTAL, untested on real hardware." +
                              (_mode == NativeDialogMode.Answer ? "" : $" Set {ModalBackendSelector.EnvVar}=1 to let manage_dialog answer dialogs."));
            }

            if (startTimer && (scanning || _heartbeat)) _timer = new Timer(_ => Tick(), null, IntervalMs, IntervalMs);
        }

        private static void DefaultNudge()
        {
            try
            {
                EditorWaker.Wake();
                EditorAutoTick.ArmAuto();
            }
            catch { /* never throw on the timer thread */ }
        }

        private void Tick()
        {
            if (_disposed) return;
            // A periodic Timer fires again even if the previous callback has not
            // returned, and a tick can take a while (each GetWindowText is a
            // cross-thread WM_GETTEXT answered by the modal's own loop; an AX
            // query can wait for its messaging timeout). Overlapping ticks
            // would double-count dismiss attempts and could click twice.
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try { RunOnce(); }
            catch { /* never throw on the timer thread */ }
            finally { Volatile.Write(ref _ticking, 0); }
        }

        private static int s_ProductionSuppressed;

        /// <summary>
        /// Tests: pause the PRODUCTION watchdog (the one MCPServer runs on a
        /// timer in the same editor) until disposed, so its real scans and
        /// heartbeat do not overwrite the EditorHealth/DialogTracker state a
        /// test is asserting on. Test-constructed watchdogs are unaffected.
        /// </summary>
        internal static IDisposable SuppressProductionForTests()
        {
            Interlocked.Increment(ref s_ProductionSuppressed);
            return new Resume();
        }

        private sealed class Resume : IDisposable
        {
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Decrement(ref s_ProductionSuppressed);
            }
        }

        /// <summary>One heartbeat check, then one scan → publish → auto-answer pass.</summary>
        internal void RunOnce()
        {
            if (_production && Volatile.Read(ref s_ProductionSuppressed) > 0) return;
            try { ScanDialogs(); }
            finally { if (_heartbeat) CheckHeartbeat(); }
        }

        private void ScanDialogs()
        {
            if (_backend == null || _mode == NativeDialogMode.Off) return;

            var health = SafeProbe();
            if (!health.Ok)
            {
                EditorHealth.ObserveCompilerProgress(null);
                if (health.Code != _lastHealthCode)
                    Debug.LogWarning($"[UnityMCP] Modal-dialog backend '{_backend.Name}' cannot inspect dialogs: {health.Code} — {health.Reason} {health.Fix}");
                _lastHealthCode = health.Code;
                // Blind, not "nothing there": never let this clear editor-events entries.
                DialogTracker.OnClearedNative(authoritative: false);
                return;
            }
            _lastHealthCode = "";

            var dialogs = _backend.Scan() ?? new List<ModalDialogInfo>();
            var progress = dialogs.Count > 0 && dialogs[0].IsCompilerProgress;
            EditorHealth.ObserveCompilerProgress(progress ? dialogs[0].Message : null);
            if (dialogs.Count == 0 || progress)
            {
                if (EditorHealth.ModalPresent && EditorHealth.ModalSource == _backend.Name)
                    Debug.Log("[UnityMCP] Modal dialog cleared — main thread unblocked.");
                NativeDialogs.PublishScan(_backend, dialogs, answerable: false);
                _dismissTarget = null;
                _dismissAttempts = 0;
                return;
            }

            var info = dialogs[0];
            if (!EditorHealth.ModalPresent)
                Debug.LogWarning(info.SecurityPrompt
                    ? $"[UnityMCP] {(info.CategoryBasis == ModalCategory.ByImportInFlight ? "A Unity-drawn window opened during a package import, probably Unity's package security prompt," : "Unity's package security prompt")} is blocking the editor main thread: '{info.Title}' (detected by {_backend.Name}). The decision belongs to the user; this tool never answers it."
                    : info.Kind == ModalKind.UnityModal
                    ? $"[UnityMCP] A Unity-drawn modal window is blocking the editor main thread: '{info.Title}' (detected by {_backend.Name}; it cannot be answered from here — press its button in the editor)."
                    : $"[UnityMCP] Modal dialog is blocking the editor main thread: '{info.Title}' — {Truncate(info.Message, 200)} [buttons: {string.Join(" | ", info.Labels)}] (detected by {_backend.Name})");
            // Publish through the tracker so an editor-events sighting of the
            // same dialog collapses into this one.
            NativeDialogs.PublishScan(_backend, dialogs, answerable: _mode == NativeDialogMode.Answer);

            if (_mode == NativeDialogMode.Answer) TryAutoAnswer(info);
        }

        /// <summary>
        /// Clicks the button the current <see cref="ModalPolicy"/> prescribes for
        /// this dialog kind, if any. Policy "ask" (the default for save prompts)
        /// leaves the dialog standing so the agent can decide via manage_dialog.
        /// Key-only backends (X11) never auto-answer: they cannot read the
        /// buttons, so they cannot know which one the policy means.
        /// </summary>
        private void TryAutoAnswer(ModalDialogInfo info)
        {
            if (!_backend.CanPressButtons || !info.Answerable) return;

            var label = ModalDialogs.ResolveAutoAnswer(
                info.Kind, info.Labels, ModalPolicy.SaveChanges, ModalPolicy.ExternalChange);
            if (label == null) return;

            if (info.Id != _dismissTarget)
            {
                _dismissTarget = info.Id;
                _dismissAttempts = 0;
            }
            if (_dismissAttempts >= MaxDismissAttemptsPerDialog) return;

            var button = info.Buttons.Find(b => ModalDialogs.Normalize(b.Label) == label);
            if (button == null) return;

            _dismissAttempts++;
            EditorHealth.AutoDismissAttempted = true;
            Debug.LogWarning($"[UnityMCP] Auto-answering modal '{info.Title}' by clicking '{button.Label}' via {_backend.Name} (policy: {DescribePolicy(info.Kind)}, attempt {_dismissAttempts}/{MaxDismissAttemptsPerDialog}). {NativeDialogs.ConsequenceOf(info.Kind, label)}");
            _backend.PressButton(info, button);
        }

        /// <summary>Publishes <see cref="EditorHealth.HeartbeatStalled"/> from the sampler snapshot's age.</summary>
        private void CheckHeartbeat()
        {
            HeartbeatVerdict verdict;
            EditorStateSnapshot snapshot;
            BusyVerdict known = null;
            try
            {
                // null = MCPServer has not wired McpWorkExecuting: without it a
                // long synchronous tool would read as a stall, so stay silent.
                var mcpWork = _mcpWorkExecuting();
                if (mcpWork == null)
                {
                    SetHeartbeatState(false, null, null);
                    return;
                }
                snapshot = _snapshot();
                verdict = HeartbeatMonitor.Evaluate(snapshot, _longOperation(), mcpWork.Value);
                // Unresponsive for a while: name the known work (busyWith) — and
                // a stale snapshot that known work explains is not a stall.
                if (snapshot.Sampled && snapshot.AgeMs >= HeartbeatMonitor.NudgeAfterMs) known = _knownWork(snapshot.AgeMs);
            }
            catch { return; }

            switch (verdict)
            {
                case HeartbeatVerdict.Nudge:
                    _nudge();
                    SetHeartbeatState(false, known != null && known.Known ? known : null, null);
                    break;
                case HeartbeatVerdict.Stalled:
                    _nudge();
                    if (known != null && known.Known)
                    {
                        SetHeartbeatState(false, known, null);
                        break;
                    }
                    if (!EditorHealth.HeartbeatStalled)
                        Debug.LogWarning($"[UnityMCP] Editor main thread has not ticked for over {HeartbeatMonitor.StallAfterMs / 1000}s (heartbeat). " +
                                         (EditorHealth.ModalPresent ? "Cause: " + EditorHealth.Describe()
                                             : known != null && known.Work.Count > 0 ? known.Summary : "Likely a modal window, a long synchronous operation or a hung editor."));
                    SetHeartbeatState(true, null, known != null && known.Work.Count > 0 ? known : null);
                    break;
                default:
                    if (EditorHealth.HeartbeatStalled)
                        Debug.Log("[UnityMCP] Editor main thread is ticking again (heartbeat).");
                    SetHeartbeatState(false, known != null && known.Known ? known : null, null);
                    break;
            }
        }

        private static void SetHeartbeatState(bool stalled, BusyVerdict busy, BusyVerdict stallContext)
        {
            var changed = EditorHealth.HeartbeatStalled != stalled || (EditorHealth.HeartbeatBusy == null) != (busy == null);
            EditorHealth.HeartbeatStallContext = stallContext;
            EditorHealth.HeartbeatBusy = busy;
            EditorHealth.HeartbeatStalled = stalled;
            if (changed) EditorHealth.NotifyChanged();
        }

        private ModalBackendHealth SafeProbe()
        {
            try { return _backend.Probe() ?? ModalBackendHealth.Healthy; }
            catch (Exception ex) { return ModalBackendHealth.Problem(ModalBackendSelector.CodeNotSupported, ex.Message, ""); }
        }

        private static string DescribePolicy(string kind) =>
            kind == ModalKind.ExternalChange
                ? $"externalChange={ModalPolicy.ExternalChange}"
                : $"saveChanges={ModalPolicy.SaveChanges}";

        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            if (_backend != null && _mode != NativeDialogMode.Off) EditorHealth.ObserveCompilerProgress(null);
            if (_heartbeat)
            {
                EditorHealth.HeartbeatStalled = false;
                EditorHealth.HeartbeatBusy = null;
                EditorHealth.HeartbeatStallContext = null;
            }
            if (_backend != null && _mode != NativeDialogMode.Off)
                DialogTracker.OnClearedNative(authoritative: false);
            // Main thread (MCPServer.Stop / beforeAssemblyReload): the X error
            // handler points into this assembly and must go before it unloads.
            if (_ownsX11ErrorHandler) X11ModalBackend.Shutdown();
        }
    }
}

#endif
