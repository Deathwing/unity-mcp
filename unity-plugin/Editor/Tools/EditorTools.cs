// EditorTools — execute_menu_item, manage_editor, read_console, evaluate_expression.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class EditorTools
    {
        [MCPTool("execute_menu_item", Description = "Invoke a Unity Editor menu item. Use a completion wait for follow-on work. An item that threw already ran.", Details = "Execute a Unity Editor menu item by path (e.g. 'Edit/Play', 'File/Save'). Its success:true means it was INVOKED and did not throw, not that its work completed; an exception out of the item → MENU_ITEM_THREW (it still ran once and is not re-run). To wait for the work: waitForPlayModeExit:true (until it finishes or play mode it entered is finally exited) or waitForArtifact:'<path>' (until that result file is fresh and stable; read it to know whether the run passed). Never invoked twice across a domain reload; unity_cancel stops a wait (the item is not undone). An unknown path is OBJECT_NOT_FOUND with did-you-mean. staleSources warns the item may have run the PREVIOUS code; ensureFresh:true refuses with STALE_ASSEMBLIES instead. " + "Answers carry invoked:true once the item ran. success:true means it was INVOKED and did not throw, not that its work completed — async runners (play-mode test drivers, coroutines) may still be running. An exception thrown out of the item's own method (Unity catches and logs it) → success:false, code MENU_ITEM_THREW, exceptions[] — the item still ran once, changes it made before the throw are kept, and it is not re-run; other errors logged meanwhile are informational (otherErrors). Pass waitForPlayModeExit:true to wait until the item's work is done: completion 'synchronous' (finished without entering play mode; idle for settleSeconds) or 'play_mode_exited' (after the LAST cycle of runners that cycle play mode; playModeCycles counts them); or waitForArtifact:'<path>' to wait for its result file → 'artifact_written', which only means the file is fresh and stable — read it to know whether the run passed. 'invocation_threw' = the item threw and nothing took over, so the wait ended early; 'timeout' (completionMet:false) carries artifact diagnostics (exists/fresh/size/mtime, sameNameWrittenElsewhere for a wrong path). unity_cancel / unity_job cancel stop a running wait within ~250 ms (canceled:true, operationAlreadyInvoked:true — the item is not undone). Idempotent across domain reloads: if the editor reloads mid-call (entering play mode) and the client re-sends the same request, the item is NOT invoked again — the call resumes waiting (resumedAfterDomainReload:true), or answers canceled (canceledAcrossDomainReload:true) when a cancel reached it before the reload. An unknown path is OBJECT_NOT_FOUND with did-you-mean suggestions; a disabled item (validation failed) is INVALID_ARGS. When script files changed after their assembly was last compiled, the result carries staleSources (the item may have run the PREVIOUS code); ensureFresh:true refuses with STALE_ASSEMBLIES instead and starts the compile. ensureFresh: not retryable with compilationFailed:true (fix the compile errors first) or in play mode, which defers compilation (stop play mode, refresh_assets, then re-send). waitForPlayModeExit suits menu items that run test/smoke runners, so the response means 'finished', not 'started'. artifactPlayMode auto: in edit mode if the item was invoked from edit mode (runners that cycle play mode answer after their last cycle), in any state if it was invoked during play mode (play-mode tests that stay in play mode). settleSeconds: no play mode requested, not compiling or importing; a waitForArtifact file accepted in edit mode after play mode waits for it too; also how long a wait whose item threw waits for a runner to take over before ending early.", Destructive = true, Tags = new[] { "editor" }, ResumesAfterReload = true)]
        [MCPParam("menuPath", Required = true, Description = "Full menu item path, e.g. 'Edit/Play'")]
        [MCPParam("ensureFresh", Type = "boolean", Description = "Refuse with STALE_ASSEMBLIES (retryable, NOT invoked) while scripts changed after their last compile; re-send once manage_editor get_state shows ready and sourceFresh:true. Default false.")]
        [MCPParam("waitForPlayModeExit", Type = "boolean", Description = "Respond when the item's work is done (default false): after play mode was entered and finally exited, or for items that never enter play mode, after settleSeconds idle. With waitForArtifact, true = artifactPlayMode 'edit_mode'.")]
        [MCPParam("waitForArtifact", Description = "File the item writes when done (project-relative or absolute). Waits until it changed, was modified after the call and stayed unchanged for 1 s → completion 'artifact_written' (validate its content yourself). Implies waiting.")]
        [MCPParam("artifactPlayMode", EnumValues = new[] { "auto", "any", "edit_mode" }, Description = "When a waitForArtifact file counts: auto (default; in the mode the item was invoked from), any (as soon as fresh and stable) or edit_mode (only once play mode exited).")]
        [MCPParam("settleSeconds", Type = "number", Description = "Edit-mode idle time that ends a wait (default 2, max 60). Raise it for runners that start play mode late.")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "Max seconds to wait when waiting (default: 300)")]
        internal static object ExecuteMenuItem(Dictionary<string, object> args)
        {
            // The freshness check runs before MenuInvocationLedger.Begin, so a
            // refused call never counts as invoked.
            return SourceFreshness.Guard(args, () => ExecuteMenuItemCore(args));
        }

        private const double DefaultSettleSeconds = 2;

        /// <summary>Everything a menu-item wait needs, fresh or resumed after a domain reload.</summary>
        private sealed class MenuWait
        {
            public string RequestId;
            public string MenuPath;
            public string ArtifactRequested;
            public string ArtifactPath;
            public string ProjectRoot;
            public int TimeoutSeconds;
            public DateTime InvokedUtc;
            public double RemainingSeconds;
            public double SettleSeconds;
            public bool Resumed;
            public bool StartedInPlayMode;
            public MenuArtifactPlayMode ArtifactPlayMode;
            public ArtifactStamp? Baseline;
            public MenuExceptionCapture Capture;
            /// <summary>read_console cursor taken before the invocation (null for a resumed wait).</summary>
            public Dictionary<string, object> Console;
        }

        private static object ExecuteMenuItemCore(Dictionary<string, object> args)
        {
            var menuPath = ToolRegistry.GetString(args, "menuPath")?.Trim();
            if (string.IsNullOrEmpty(menuPath))
                return ToolError.InvalidArgs("menuPath is required (e.g. 'Edit/Play', 'File/Save').");

            var waitForExit = ToolRegistry.GetBool(args, "waitForPlayModeExit");
            var wait = waitForExit;
            var timeoutSeconds = ToolRegistry.GetInt(args, "timeoutSeconds", 300);
            var settleSeconds = Math.Max(0.5, Math.Min(60, ToolRegistry.GetFloat(args, "settleSeconds", (float)DefaultSettleSeconds)));
            var artifact = ToolRegistry.GetString(args, "waitForArtifact")?.Trim();
            var projectRoot = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
            string artifactPath = null;
            if (!string.IsNullOrEmpty(artifact))
            {
                try { artifactPath = Path.IsPathRooted(artifact) ? Path.GetFullPath(artifact) : Path.GetFullPath(Path.Combine(projectRoot, artifact)); }
                catch (Exception ex) { return ToolError.InvalidArgs($"waitForArtifact '{artifact}' is not a valid path: {ex.Message}"); }
                wait = true;
            }
            var artifactPlayMode = MenuWaitPolicy.ParseArtifactPlayMode(ToolRegistry.GetString(args, "artifactPlayMode"), waitForExit);

            // A re-send of the same request after a domain reload (the item
            // itself entered play mode) must not invoke the item a second time:
            // "Edit/Play Mode/Play" would toggle play mode back OFF.
            var requestId = McpCancellation.CurrentRequestId;
            var ledger = MenuInvocationLedger.Begin(requestId, menuPath, timeoutSeconds, DateTime.UtcNow, out var prior);
            if (ledger == MenuInvocationLedger.Outcome.Replay)
            {
                var priorExceptions = MenuInvocationLedger.LoadExceptions(requestId);
                if (!wait)
                {
                    MenuInvocationLedger.Complete(requestId);
                    var replayed = new Dictionary<string, object>
                    {
                        { "success", true },
                        { "invoked", true },
                        { "menuPath", menuPath },
                        { "completion", "invoked" },
                        { "resumedAfterDomainReload", true },
                        { "note", "This request already invoked the menu item before a domain reload; it was NOT invoked again." }
                    };
                    ApplyMenuThrew(replayed, menuPath, priorExceptions, priorExceptions?.Count ?? 0, canceled: false);
                    return replayed;
                }
                var elapsed = (DateTime.UtcNow - prior.InvokedUtc).TotalSeconds;
                var resumedCapture = new MenuExceptionCapture(MenuMethodMatcher.Resolve(menuPath));
                resumedCapture.Restore(priorExceptions);
                return WaitForCompletionAsync(new MenuWait
                {
                    RequestId = requestId, MenuPath = menuPath, ArtifactRequested = artifact, ArtifactPath = artifactPath, ProjectRoot = projectRoot,
                    TimeoutSeconds = prior.TimeoutSeconds, InvokedUtc = prior.InvokedUtc,
                    RemainingSeconds = Math.Max(1, Math.Max(5, prior.TimeoutSeconds) - elapsed), SettleSeconds = settleSeconds,
                    Resumed = true, StartedInPlayMode = prior.StartedInPlayMode, ArtifactPlayMode = artifactPlayMode, Baseline = prior.Baseline,
                    Capture = resumedCapture
                });
            }

            // Unknown paths fail fast with suggestions instead of a bare
            // success:false (and without Unity's own console error).
            var known = MenuCatalog.TryGetAllPaths();
            var inCatalog = known != null && MenuCatalog.Contains(known, menuPath);
            // The catalog only enumerates the standard top-level menus; a path under
            // another root (a native package menu) is tried and judged by its result.
            if (known != null && !inCatalog && MenuCatalog.CoversRoot(menuPath))
            {
                MenuInvocationLedger.Complete(requestId);
                return MenuNotFound(menuPath, known);
            }

            // Taken right before the item runs: it may write its report (or
            // leave play mode) synchronously, before the first poll.
            var startedInPlayMode = EditorApplication.isPlayingOrWillChangePlaymode;
            ArtifactStamp? baseline = artifactPath != null ? ArtifactStamp.Of(artifactPath) : (ArtifactStamp?)null;
            MenuInvocationLedger.RecordInvocation(requestId, startedInPlayMode, baseline);
            var console = MenuConsoleCursor.Take();
            var capture = new MenuExceptionCapture(MenuMethodMatcher.Resolve(menuPath)) { InInvocation = true };
            var invokedUtc = DateTime.UtcNow;
            bool result;
            try { result = EditorApplication.ExecuteMenuItem(menuPath); }
            catch (Exception ex)
            {
                // Unity normally catches and logs a menu callback's exception
                // itself (see MenuItemWait.cs); this is the rare one it rethrows.
                capture.Dispose();
                MenuInvocationLedger.Complete(requestId);
                var thrown = new Dictionary<string, object>
                {
                    { "success", true }, { "invoked", true }, { "menuPath", menuPath }, { "completion", "invocation_threw" }, { "completionMet", false }
                };
                ApplyMenuThrew(thrown, menuPath, new List<object> { MenuExceptionCapture.Summarize(ex.GetType().Name + ": " + ex.Message, ex.StackTrace) }, 1, canceled: false, rethrown: true);
                if (console != null) thrown["console"] = console;
                var otherThrown = capture.DescribeOther();
                if (otherThrown != null) thrown["otherErrors"] = otherThrown;
                return thrown;
            }
            finally { capture.InInvocation = false; }
            if (!result)
            {
                capture.Dispose();
                MenuInvocationLedger.Complete(requestId);
                if (known == null) return MenuNotFound(menuPath, MenuCatalog.TryGetAllPaths(includeInternal: false));
                if (!inCatalog) return MenuNotFound(menuPath, known);
                return ToolError.InvalidArgs($"Menu item '{menuPath}' exists but did not execute — it is currently disabled (its validation function returned false, e.g. it needs a selection or edit mode).",
                    suggestion: "Satisfy the item's precondition (selection, play/edit mode, open window) and retry.");
            }
            MenuInvocationLedger.SaveExceptions(requestId, capture.Owned);

            if (!wait)
            {
                capture.Dispose();
                MenuInvocationLedger.Complete(requestId);
                var invoked = new Dictionary<string, object>
                {
                    { "success", true },
                    { "invoked", true },
                    { "menuPath", menuPath },
                    { "completion", "invoked" }
                };
                ApplyMenuThrew(invoked, menuPath, capture.Owned, capture.OwnedCount, canceled: false);
                if (invoked.ContainsKey("exceptions")) { if (console != null) invoked["console"] = console; }
                else invoked["note"] = "The menu item was invoked; if it runs asynchronously (play-mode runner, coroutine) its work may not be done yet. Poll manage_editor {action:\"is_playing\"} or re-check artifacts (file mtime) before trusting results — or re-call with waitForPlayModeExit:true for play-mode-driving items.";
                var other = capture.DescribeOther();
                if (other != null) invoked["otherErrors"] = other;
                return invoked;
            }

            return WaitForCompletionAsync(new MenuWait
            {
                RequestId = requestId, MenuPath = menuPath, ArtifactRequested = artifact, ArtifactPath = artifactPath, ProjectRoot = projectRoot,
                TimeoutSeconds = timeoutSeconds, InvokedUtc = invokedUtc, RemainingSeconds = Math.Max(5, timeoutSeconds), SettleSeconds = settleSeconds,
                Resumed = false, StartedInPlayMode = startedInPlayMode, ArtifactPlayMode = artifactPlayMode, Baseline = baseline,
                Capture = capture, Console = console
            });
        }

        /// <summary>
        /// An exception escaped the item's own method: success:false +
        /// MENU_ITEM_THREW (the completion stays as observed, so a written
        /// receipt is still reported). A canceled wait keeps code CANCELED and
        /// only lists the exceptions. <paramref name="rethrown"/>: the rare
        /// exception EditorApplication.ExecuteMenuItem rethrew instead of logging.
        /// </summary>
        internal static void ApplyMenuThrew(Dictionary<string, object> d, string menuPath, List<object> owned, int ownedCount, bool canceled, bool rethrown = false)
        {
            if (owned == null || owned.Count == 0) return;
            d["exceptions"] = new List<object>(owned);
            if (ownedCount > owned.Count) d["exceptionCount"] = ownedCount;
            if (canceled) return;
            var first = owned[0] as Dictionary<string, object>;
            var type = first != null && first.TryGetValue("type", out var t) ? t as string : "Exception";
            var message = first != null && first.TryGetValue("message", out var m) ? m as string : "";
            d["success"] = false;
            d["code"] = ToolErrorCodes.MenuItemThrew;
            d["error"] = $"Menu item '{menuPath}' threw {type}: {message} — " + (rethrown ? "rethrown by EditorApplication.ExecuteMenuItem" : "Unity caught and logged it") +
                         ", so the item's own work failed part-way. It was invoked once and is not re-run; changes it made before the throw are kept (not undone).";
            d["retryable"] = false;
        }

        private static Dictionary<string, object> MenuNotFound(string menuPath, List<string> known)
        {
            var suggestions = MenuCatalog.Suggest(menuPath, known, 5);
            var error = ToolError.NotFound($"menu item '{menuPath}'", null,
                suggestions.Count > 0 ? $"Did you mean: {string.Join(" | ", suggestions)}?" : "Check the exact path (case-sensitive, '/'-separated, as shown in the editor's menu bar).");
            if (suggestions.Count > 0)
            {
                error["didYouMean"] = suggestions[0];
                error["suggestions"] = suggestions.Cast<object>().ToList();
            }
            return error;
        }

        /// <summary>
        /// After invoking a menu item: wait until its work is done, so the
        /// response means the runner finished rather than merely started (rules:
        /// <see cref="MenuWaitPolicy.Evaluate"/>). Ends early when the call is
        /// canceled (unity_cancel / unity_job cancel — always as a result, never
        /// a canceled Task, which the server would report as a retryable
        /// SERVER_STOPPING and a reload would dispatch again) or when the item's
        /// own code threw and nothing took over. Survives play-mode domain
        /// reloads through <see cref="MenuInvocationLedger"/>: the re-sent
        /// request resumes here instead of invoking the item again.
        /// </summary>
        private static async Task<object> WaitForCompletionAsync(MenuWait w)
        {
            // Read before the first await: this call's cooperative token.
            var ct = McpCancellation.Token;
            var capture = w.Capture;
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(w.RemainingSeconds);
                var playing = EditorApplication.isPlayingOrWillChangePlaymode;
                // Entering play mode is what usually reloads the domain under a
                // waiting call, so a resumed wait may start in play mode.
                if (playing) MenuInvocationLedger.MarkPlayMode(w.RequestId);
                // A resumed wait runs in a new domain: something (play mode, a
                // recompile) took over since the invocation.
                var playStateChanged = w.Resumed || playing != w.StartedInPlayMode;
                var requireEditMode = MenuWaitPolicy.RequiresEditMode(w.ArtifactPlayMode, w.StartedInPlayMode);
                DateTime? idleSince = null;
                DateTime? quietSince = w.InvokedUtc;
                var stamp = default(ArtifactStamp);
                string stampKey = null;
                var stableSince = default(DateTime);
                var savedOwned = capture.OwnedCount;
                var nextProgress = DateTime.MinValue;
                var compileDeferredWhilePlaying = MenuWaitPolicy.CompileDeferredWhilePlaying();

                while (true)
                {
                    var now = DateTime.UtcNow;
                    var nowPlaying = EditorApplication.isPlayingOrWillChangePlaymode;
                    if (nowPlaying && !playing) MenuInvocationLedger.MarkPlayMode(w.RequestId);
                    else if (!nowPlaying && playing) MenuInvocationLedger.AddCycle(w.RequestId);
                    playing = nowPlaying;
                    if (playing != w.StartedInPlayMode) playStateChanged = true;
                    var isPlaying = EditorApplication.isPlaying;
                    var transitioning = isPlaying != playing;
                    var compiling = EditorApplication.isCompiling;
                    var inPlayMode = isPlaying && playing;
                    var busy = MenuWaitPolicy.IsBusy(compiling, EditorApplication.isUpdating, inPlayMode, compileDeferredWhilePlaying);
                    if (playing || busy || transitioning) idleSince = null;
                    else idleSince ??= now;

                    // The artifact is looked at in every play state; whether it
                    // may complete the wait mid-play-mode is the policy's call.
                    var fresh = false;
                    double stableFor = 0;
                    if (w.ArtifactPath != null)
                    {
                        stamp = ArtifactStamp.Of(w.ArtifactPath);
                        fresh = ArtifactStamp.IsFresh(stamp, w.Baseline, w.InvokedUtc);
                        if (!fresh) stampKey = null;
                        else
                        {
                            var key = stamp.Size + "@" + stamp.MtimeTicks;
                            if (key != stampKey)
                            {
                                stampKey = key;
                                stableSince = now;
                            }
                            stableFor = (now - stableSince).TotalSeconds;
                        }
                    }
                    if (busy || playStateChanged || fresh) quietSince = null;
                    else quietSince ??= now;

                    if (capture.OwnedCount > savedOwned)
                    {
                        // An async void item's throw arrives a frame later: keep it for a resumed wait too.
                        MenuInvocationLedger.SaveExceptions(w.RequestId, capture.Owned);
                        savedOwned = capture.OwnedCount;
                    }

                    var observation = new MenuWaitObservation
                    {
                        CancelRequested = ct.IsCancellationRequested,
                        TimedOut = now >= deadline,
                        Playing = playing,
                        Transitioning = transitioning,
                        Busy = busy,
                        CompileDeferred = compiling && inPlayMode && compileDeferredWhilePlaying,
                        SawPlayMode = MenuInvocationLedger.Progress(w.RequestId).SawPlayMode,
                        PlayStateChanged = playStateChanged,
                        IdleSeconds = idleSince.HasValue ? (now - idleSince.Value).TotalSeconds : 0,
                        QuietSeconds = quietSince.HasValue ? (now - quietSince.Value).TotalSeconds : 0,
                        SettleSeconds = w.SettleSeconds,
                        WaitsForArtifact = w.ArtifactPath != null,
                        ArtifactFresh = fresh,
                        ArtifactStableSeconds = stableFor,
                        RequireEditMode = requireEditMode,
                        MenuThrew = capture.OwnedCount > 0
                    };
                    var verdict = MenuWaitPolicy.Evaluate(observation);
                    if (verdict != MenuWaitVerdict.Continue)
                        return FinishMenuWait(w, verdict, observation, stamp);

                    if (now >= nextProgress)
                    {
                        nextProgress = now.AddSeconds(1);
                        ReportMenuWaitProgress(w, observation, stamp);
                    }
                    await Task.Delay(250);
                }
            }
            finally
            {
                capture.Dispose();
            }
        }

        /// <summary>Heartbeat progress, so unity_job status shows WHAT the wait is waiting for (and the resolved artifact path).</summary>
        private static void ReportMenuWaitProgress(MenuWait w, in MenuWaitObservation o, ArtifactStamp stamp)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string info;
            if (w.ArtifactPath != null)
            {
                var state = !stamp.Exists ? "missing"
                    : !o.ArtifactFresh ? "stale (not written since the call)"
                    : o.ArtifactStableSeconds < MenuWaitPolicy.ArtifactStableSeconds ? "changing"
                    : o.RequireEditMode && o.Playing ? "fresh and stable, waiting for edit mode"
                    : !MenuWaitPolicy.ArtifactStateAllowed(o) ? "fresh and stable, settling in edit mode " + o.IdleSeconds.ToString("0.0", inv) + "s"
                    : "stable " + o.ArtifactStableSeconds.ToString("0.0", inv) + "s";
                info = ArtifactStamp.Relative(w.ProjectRoot, w.ArtifactPath) + ": " + state + (o.Playing ? " (play mode)" : "");
            }
            else info = o.Playing ? "play mode" : o.Busy ? "compiling / importing" : "idle " + o.IdleSeconds.ToString("0.0", inv) + "s of " + o.SettleSeconds.ToString("0.#", inv) + "s";
            McpProgress.Report(w.ArtifactPath != null ? "Waiting for artifact" : "Waiting for menu item", w.MenuPath + " — " + info);
        }

        private static Dictionary<string, object> FinishMenuWait(MenuWait w, MenuWaitVerdict verdict, in MenuWaitObservation o, ArtifactStamp stamp)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var state = MenuInvocationLedger.Progress(w.RequestId);
            MenuInvocationLedger.Complete(w.RequestId);
            var d = new Dictionary<string, object>
            {
                { "success", true },
                { "invoked", true },
                { "menuPath", w.MenuPath },
                { "completion", MenuWaitPolicy.Completion(verdict) },
                { "completionMet", MenuWaitPolicy.CompletionMet(verdict) },
                { "playModeCycles", state.Cycles },
                { "waitedMs", (long)Math.Max(0, (DateTime.UtcNow - w.InvokedUtc).TotalMilliseconds) }
            };
            if (w.Resumed) d["resumedAfterDomainReload"] = true;
            if (w.StartedInPlayMode) d["startedInPlayMode"] = true;

            string sameNameHint = null;
            string rel = null;
            if (w.ArtifactPath != null)
            {
                rel = ArtifactStamp.Relative(w.ProjectRoot, w.ArtifactPath);
                var a = new Dictionary<string, object>
                {
                    { "path", w.ArtifactPath },
                    { "requested", w.ArtifactRequested },
                    { "resolvedPath", w.ArtifactPath },
                    { "exists", stamp.Exists },
                    { "fresh", o.ArtifactFresh },
                    { "stableForMs", (long)(o.ArtifactStableSeconds * 1000) },
                    { "acceptedIn", o.RequireEditMode ? "edit_mode" : "any" },
                    { "playModeAtCompletion", EditorApplication.isPlaying }
                };
                if (stamp.Exists)
                {
                    a["sizeBytes"] = stamp.Size;
                    a["modifiedUtc"] = stamp.ModifiedUtc.ToString("o", inv);
                }
                d["artifact"] = a;
                if (!o.ArtifactFresh && (verdict == MenuWaitVerdict.Timeout || verdict == MenuWaitVerdict.Canceled || verdict == MenuWaitVerdict.InvocationThrew))
                {
                    var elsewhere = ArtifactStamp.SameNameWrittenElsewhere(w.ProjectRoot, w.ArtifactPath, w.InvokedUtc);
                    if (elsewhere.Count > 0)
                    {
                        d["sameNameWrittenElsewhere"] = elsewhere;
                        sameNameHint = $" A file with the same name WAS written after the call at '{((Dictionary<string, object>)elsewhere[0])["path"]}' — check the waitForArtifact path.";
                    }
                }
            }

            string note = null;
            switch (verdict)
            {
                case MenuWaitVerdict.Canceled:
                    d["success"] = false;
                    d["canceled"] = true;
                    d["code"] = ToolErrorCodes.Canceled;
                    d["operationAlreadyInvoked"] = true;
                    d["error"] = "Wait canceled by client request; the menu item WAS already invoked and was not undone (a runner it started keeps running).";
                    note = sameNameHint?.Trim();
                    break;
                case MenuWaitVerdict.Synchronous:
                    note = $"The item did not enter play mode and the editor stayed idle for {w.SettleSeconds.ToString("0.#", inv)}s, so its synchronous work is done. Work it handed to a background job or a later frame may still be running; use waitForArtifact or a larger settleSeconds for such runners.";
                    break;
                case MenuWaitVerdict.InvocationThrew:
                    note = $"The item threw and nothing took over (no play-mode change, no fresh artifact, no compile or import for {w.SettleSeconds.ToString("0.#", inv)}s), so the wait ended early." + (sameNameHint ?? "");
                    break;
                case MenuWaitVerdict.Timeout:
                    note = TimeoutNote(w, o, stamp, rel) + (sameNameHint ?? "");
                    break;
            }
            if (o.CompileDeferred)
            {
                d["scriptCompilePending"] = true;
                note = ((note ?? "") + " A script change waits to compile until play mode exits ('Script Changes While Playing' preference), so the item ran the scripts loaded before it.").Trim();
            }
            ApplyMenuThrew(d, w.MenuPath, w.Capture.Owned, w.Capture.OwnedCount, canceled: verdict == MenuWaitVerdict.Canceled);
            var other = w.Capture.DescribeOther();
            if (other != null) d["otherErrors"] = other;
            if (w.Console != null && (verdict == MenuWaitVerdict.Timeout || d.ContainsKey("exceptions"))) d["console"] = w.Console;
            if (!string.IsNullOrEmpty(note)) d["note"] = note;
            return d;
        }

        private static string TimeoutNote(MenuWait w, in MenuWaitObservation o, ArtifactStamp stamp, string rel)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (w.ArtifactPath == null)
                return o.Playing
                    ? $"Still in play mode after {w.TimeoutSeconds}s (the item has not left it). Poll manage_editor {{action:\"is_playing\"}}, or raise timeoutSeconds."
                    : $"The editor did not settle in edit mode within {w.TimeoutSeconds}s (compiling, importing or cycling play mode).";
            if (o.ArtifactFresh && o.ArtifactStableSeconds >= MenuWaitPolicy.ArtifactStableSeconds && o.RequireEditMode && o.Playing)
                return $"'{rel}' was written after the call and is stable, but the editor is still in play mode and this wait only accepts it in edit mode " +
                       "(the item was invoked from edit mode, or waitForPlayModeExit:true / artifactPlayMode:'edit_mode'). Pass artifactPlayMode:'any' to accept it during play mode.";
            if (o.ArtifactFresh)
                return $"'{rel}' was written after the call but kept changing, or the editor did not stay in edit mode long enough (compiling, importing or cycling play mode; settleSeconds {w.SettleSeconds.ToString("0.#", inv)}) before the {w.TimeoutSeconds}s timeout.";
            if (stamp.Exists)
                return $"'{rel}' exists but was not written by this call (last modified {stamp.ModifiedUtc.ToString("o", inv)}, before the invocation at {w.InvokedUtc.ToString("o", inv)}).";
            return $"'{rel}' was not written within {w.TimeoutSeconds}s{(o.Playing ? " (the editor is still in play mode)" : "")}.";
        }

        [MCPTool("manage_editor", Description = "Control and observe the Unity Editor: play mode, asset refresh and compilation, editor state, auto-tick, authoring root, project info and menu items. Actions: play/pause/stop/step, refresh_assets, is_compiling (compilationFailed is ground truth), get_state, set_auto_tick off|auto|always (keeps an unfocused editor ticking), get/set_authoring_root, get_project_info, execute_menu_item. The get_state action answers even while the main thread is blocked: settling|ready|compiling|reloading|playing|blocked_by_dialog|stalled; 'ready' describes the editor, and sourceFresh:false means scripts changed after their last compile (run_command and menu items may run the PREVIOUS code). refresh_assets imports and compiles every script changed outside the editor and reports what it compiled and whether sources are fresh; a domain reload it causes is resumed, never repeated.", Details = "get_state (one-word editor state: settling|ready|compiling|reloading|playing|blocked_by_dialog|stalled — answers even while the main thread is blocked; busyWith names known work holding it, transition a play-mode entry/exit in progress; 'ready' describes the editor, not your code: sourceFresh:false means script files changed after their assembly was last compiled, so run_command and menu items may run the PREVIOUS code), auto-tick control (keep an unfocused editor ticking: set_auto_tick mode off|auto|always), project info, and menu items. refresh_assets imports and compiles every script changed outside the editor (the file watcher misses some, e.g. while the editor is unfocused) and reports {compileRequested, compiled (a compile that started during this call, never one from before it), compiledAssemblies, fresh, reloadPending, freshness:{staleBefore, reimported, stillStale, repaired, omittedFromCompilation}}; scripts Unity imported but leaves out of its compile list are re-registered (repaired); a domain reload it causes is resumed, never repeated. refresh_assets reports {compileRequested, compiled, compiledAssemblies, fresh, reloadPending, freshness:{staleBefore, reimported, stillStale, repaired, omittedFromCompilation}}. repairOmitted: at most 10 per call; leftAt = the move back failed and the script is at that temporary name. observe_artifact_quiescence: compare subsequent checkpoints with the after counters; start a new observation after a domain reload.", Tags = new[] { "editor" }, MainThreadFreeActions = new[] { "get_state" },
            // pause and step toggle/advance state: a second run is a second change.
            ResumableActions = new[] { "play", "stop", "is_playing", "refresh_assets", "is_compiling", "get_auto_tick", "set_auto_tick", "get_authoring_root", "set_authoring_root", "get_project_info", "execute_menu_item" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "play", "pause", "stop", "step", "is_playing", "refresh_assets", "observe_artifact_quiescence", "is_compiling", "get_state", "get_auto_tick", "set_auto_tick", "get_authoring_root", "set_authoring_root", "get_project_info", "execute_menu_item" }, Description = "Editor action. observe_artifact_quiescence samples the native artifact counters across Editor updates without importing or refreshing.")]
        [MCPParam("stableMs", Type = "number", Description = "observe_artifact_quiescence: required quiet time with both counters unchanged and no known import or compile activity (default 500 ms, range 50–10000).")]
        [MCPParam("timeoutMs", Type = "number", Description = "observe_artifact_quiescence: observation deadline (default 5000 ms, max 30000; allow 50 ms beyond stableMs). An expired window returns quiescent:false.")]
        [MCPParam("root", Description = "set_authoring_root: folder under Assets/ that bare authoring paths resolve against and writes are confined to (e.g. 'Assets/AgentWork'). Session-scoped; default from UNITY_MCP_AUTHORING_ROOT.")]
        [MCPParam("menuPath", Description = "Menu item path for execute_menu_item, e.g. 'Tools/Run Scene Smoke Tests'")]
        [MCPParam("force", Type = "boolean", Description = "For refresh_assets: request a script compilation even when no source looks changed (the compiler re-checks every script). Use when an edit kept an old file timestamp.")]
        [MCPParam("paths", Type = "array", ItemType = "string", Description = "For refresh_assets: project paths to force-import in addition to detected changes. Scripts, assembly inputs and folders can request compilation. Ordinary assets such as stylesheets are imported without requesting a script compile.")]
        [MCPParam("repairOmitted", Type = "boolean", Description = "refresh_assets (default true): re-register scripts Unity imported but left out of its compile list (renamed and back; freshness.repaired reports each). false: only report them (freshness.omittedFromCompilation).")]
        [MCPParam("ensureFresh", Type = "boolean", Description = "For execute_menu_item: refuse with STALE_ASSEMBLIES (item NOT invoked, compile started) while script sources are not all loaded.")]
        [MCPParam("mode", EnumValues = new[] { "off", "auto", "always" }, Description = "set_auto_tick: off, auto (default; full rate only while MCP work is pending) or always (costs CPU like a focused editor; set back to auto after long unattended runs).")]
        [MCPParam("intervalMs", Type = "number", Description = "For set_auto_tick: minimum milliseconds between forced ticks (default 16 ≈ 60 Hz, minimum 4).")]
        [MCPParam("persist", Type = "boolean", Description = "For set_auto_tick: remember the choice for the rest of this editor session across domain reloads (default true). false = revert to the previous choice at the next reload.")]
        internal static object ManageEditor(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "get_state":
                    // MainThreadFree action: reads only the sampler snapshot +
                    // health flags, so it answers while the main thread is blocked.
                {
                    var state = EditorStateSampler.Describe();
                    state["autoTick"] = EditorAutoTick.Describe();
                    // 'ready' is about the editor, not the code: sourceFresh says
                    // whether every script source is in the loaded assemblies.
                    SourceFreshness.AddTo(state);
                    if (EditorHealth.AnyStall && !EditorHealth.ModalPresent)
                        state["note"] = EditorHealth.Describe();
                    // Known work holding the main thread (not a stall), and a play-mode transition in progress.
                    var busy = EditorHealth.Busy;
                    if (busy != null) state["busyWith"] = busy.ToDict();
                    var transition = PlayModeTransitionMarker.Current;
                    if (transition != null) state["transition"] = new Dictionary<string, object> { { "kind", transition.Kind }, { "elapsedMs", transition.ElapsedMs } };
                    return state;
                }

                case "get_auto_tick":
                    return EditorAutoTick.Describe(probeDelayCall: true);

                case "get_authoring_root":
                    return new Dictionary<string, object>
                    {
                        { "root", ProjectPathResolver.AuthoringRoot },
                        { "fullPath", ProjectPathResolver.AuthoringRootFullPath },
                        { "note", "Bare paths given to authoring tools (manage_script create, manage_material create, manage_texture create, manage_asset move/copy/import) resolve against this folder and may not escape it. Reads, searches and edit_script/apply_text_edits are not confined." }
                    };

                case "set_authoring_root":
                {
                    var root = ToolRegistry.GetString(args, "root");
                    var normalized = ProjectPathResolver.TrySetAuthoringRoot(root, out var rootError);
                    if (normalized == null) return ToolError.InvalidArgs(rootError);
                    return new Dictionary<string, object>
                    {
                        { "root", normalized },
                        { "fullPath", ProjectPathResolver.AuthoringRootFullPath },
                        { "note", "Applies to this editor session (survives domain reloads; resets on editor restart). Set UNITY_MCP_AUTHORING_ROOT in the editor's environment for a persistent default." }
                    };
                }

                case "set_auto_tick":
                {
                    var modeText = ToolRegistry.GetString(args, "mode", "auto");
                    if (!AutoTickGate.TryParseMode(modeText, out var mode))
                        return ToolError.InvalidArgs($"mode must be off, auto or always (got '{modeText}').");
                    var interval = ToolRegistry.GetInt(args, "intervalMs", AutoTickGate.DefaultIntervalMs);
                    var persist = ToolRegistry.GetBool(args, "persist", true);
                    var result = EditorAutoTick.Configure(mode, interval, persist);
                    if (!EditorAutoTick.Supported)
                        result["note"] = "EditorApplication.SignalTick is not available in this editor version — auto-tick is inert; the Windows message-loop wake still applies.";
                    else if (mode == AutoTickMode.Always)
                        result["note"] = "The editor loop now runs at full rate even while unfocused (CPU cost like a focused editor). Set mode:auto when the long-running work is done.";
                    return result;
                }

                case "play":
                {
                    EditorApplication.isPlaying = true;
                    var played = new Dictionary<string, object>
                    {
                        { "playing", true },
                        { "note", "Play mode entry is asynchronous (scene load + domain reload). Poll manage_editor {action:\"is_playing\"} until isPlaying:true AND inTransition:false before driving play-mode state." },
                        { "poll", PlayModePoll(true) }
                    };
#if UNITY_EDITOR_OSX
                    if (!UnityEditorInternal.InternalEditorUtility.isApplicationActive && !Application.runInBackground)
                        played["warning"] = PlayFreezeModel.PlayWarning;
#endif
                    return played;
                }

                case "pause":
                    EditorApplication.isPaused = !EditorApplication.isPaused;
                    return new Dictionary<string, object> { { "paused", EditorApplication.isPaused } };

                case "stop":
                    EditorApplication.isPlaying = false;
                    return new Dictionary<string, object>
                    {
                        { "playing", false },
                        { "note", "Play mode exit is asynchronous (teardown + domain reload); EditorApplication.isPlaying can still read true for a moment. Poll manage_editor {action:\"is_playing\"} until isPlaying:false AND inTransition:false before re-entering play mode." },
                        { "poll", PlayModePoll(false) }
                    };

                case "step":
                    EditorApplication.Step();
                    return new Dictionary<string, object> { { "stepped", true } };

                case "is_playing":
                    // isPlayingOrWillChangePlaymode catches the async transition window where
                    // isPlaying hasn't flipped yet — agents racing stop→play saw stale readings.
                    var inTransition = EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying;
                    var isPlayingResult = new Dictionary<string, object>
                    {
                        { "isPlaying", EditorApplication.isPlaying },
                        { "isPaused", EditorApplication.isPaused },
                        { "inTransition", inTransition }
                    };
                    if (inTransition)
                        isPlayingResult["note"] = "Play-mode transition in progress — isPlaying will flip shortly; poll again before acting on it.";
                    var playFrozen = EditorStateSampler.DescribePlayFrozen();
                    if (playFrozen != null) isPlayingResult["playFrozen"] = playFrozen;
                    return isPlayingResult;

                case "refresh_assets":
                    // Async: refresh, force-import what the watcher missed, wait
                    // for the compile THIS call caused, and report whether every
                    // script source is now loaded (AssetRefresh).
                    return AssetRefresh.RunAsync(args);

                case "observe_artifact_quiescence":
                    return ObserveArtifactQuiescence(args);

                case "is_compiling":
                    var compilingResult = new Dictionary<string, object>
                    {
                        { "isCompiling", EditorApplication.isCompiling },
                        // Ground truth from the editor itself: true while a past
                        // compilation's errors are still standing (a failed compile
                        // suppresses the domain reload and leaves them in place).
                        { "compilationFailed", EditorUtility.scriptCompilationFailed },
                        { "state", EditorStateSampler.CurrentState() }
                    };
                    if (EditorUtility.scriptCompilationFailed && !EditorApplication.isCompiling)
                        compilingResult["note"] = "Scripts have compile errors: the last successfully compiled assemblies are still loaded, so run_command / menu items execute OLD code. read_console {filter:'error'} lists them.";
                    // Play mode defers script compilation entirely — without this
                    // flag, isCompiling:true polls forever and looks like a hang.
                    if (EditorApplication.isPlayingOrWillChangePlaymode)
                    {
                        compilingResult["isPlaying"] = true;
                        compilingResult["note"] = "Editor is in play mode: script compilation is DEFERRED until play mode exits. New/edited scripts will not compile or load while playing — call manage_editor stop first.";
                    }
                    SourceFreshness.AddTo(compilingResult);
                    return compilingResult;

                case "get_project_info":
                {
                    var info = new Dictionary<string, object>
                    {
                        // projectPath = project root (parent of Assets/); assetsPath keeps the old value.
                        { "projectPath", System.IO.Path.GetDirectoryName(Application.dataPath)?.Replace('\\', '/') ?? Application.dataPath },
                        { "assetsPath", Application.dataPath },
                        { "productName", Application.productName },
                        { "companyName", Application.companyName },
                        { "unityVersion", Application.unityVersion },
                        { "platform", EditorUserBuildSettings.activeBuildTarget.ToString() },
                        { "isPlaying", EditorApplication.isPlaying },
                        { "isCompiling", EditorApplication.isCompiling },
                        { "compilationFailed", EditorUtility.scriptCompilationFailed },
                        { "state", EditorStateSampler.CurrentState() },
                        { "autoTick", EditorAutoTick.Describe() }
                    };
                    SourceFreshness.AddTo(info);
                    return info;
                }

                case "execute_menu_item":
                    return SourceFreshness.Guard(args, () => ExecuteMenuItemCore(args));

                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        internal readonly struct ArtifactSample
        {
            internal readonly ulong Dependency, Processed;
            internal readonly bool Updating, Compiling;
            internal ArtifactSample(ulong dependency, ulong processed, bool updating, bool compiling)
                => (Dependency, Processed, Updating, Compiling) = (dependency, processed, updating, compiling);

            internal static ArtifactSample Read() => new ArtifactSample(
                (ulong)AssetDatabase.GlobalArtifactDependencyVersion, (ulong)AssetDatabase.GlobalArtifactProcessedVersion,
                EditorApplication.isUpdating, EditorApplication.isCompiling);

            internal bool QuietSince(ArtifactSample previous) =>
                !Updating && !Compiling && !previous.Updating && !previous.Compiling
                && Dependency == previous.Dependency && Processed == previous.Processed;

            internal Dictionary<string, object> Describe() => new Dictionary<string, object>
            {
                { "globalArtifactDependencyVersion", Dependency }, { "globalArtifactProcessedVersion", Processed },
                { "isUpdating", Updating }, { "isCompiling", Compiling }
            };
        }

        private static async Task<object> ObserveArtifactQuiescence(Dictionary<string, object> args)
        {
            var stableMs = ToolRegistry.GetInt(args, "stableMs", 500);
            var timeoutMs = ToolRegistry.GetInt(args, "timeoutMs", 5000);
            if (stableMs < 50 || stableMs > 10000 || timeoutMs < stableMs + 50 || timeoutMs > 30000)
                return ToolError.InvalidArgs("Use stableMs between 50 and 10000 and timeoutMs between stableMs + 50 and 30000.");

            var token = McpCancellation.Token;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var before = ArtifactSample.Read();
            var previous = before;
            long quietSince = 0;
            int samples = 1;
            while (true)
            {
                // Resume on Unity's main thread. The asset database is only observed.
                await Task.Delay(Math.Min(50, stableMs), token);
                token.ThrowIfCancellationRequested();
                var current = ArtifactSample.Read();
                long elapsed = clock.ElapsedMilliseconds;
                samples++;
                if (!current.QuietSince(previous)) quietSince = elapsed;
                long stable = elapsed - quietSince;
                bool quiescent = stable >= stableMs && elapsed <= timeoutMs;
                if (quiescent || elapsed >= timeoutMs)
                    return new Dictionary<string, object>
                    {
                        { "quiescent", quiescent }, { "timedOut", !quiescent },
                        { "before", before.Describe() }, { "after", current.Describe() },
                        { "elapsedMs", elapsed }, { "stableMs", stable }, { "requiredStableMs", stableMs },
                        { "samples", samples }
                    };
                previous = current;
            }
        }

        /// <summary>
        /// The complete next call after play / stop, so a caller never has to
        /// guess that is_playing is an action of manage_editor (not a tool).
        /// </summary>
        internal static Dictionary<string, object> PlayModePoll(bool playing) => new Dictionary<string, object>
        {
            { "tool", "manage_editor" },
            { "params", new Dictionary<string, object> { { "action", "is_playing" } } },
            { "until", new Dictionary<string, object> { { "isPlaying", playing }, { "inTransition", false } } },
            { "fallback", "manage_editor {action:\"get_state\"} answers even while the main thread is blocked by the transition (state reloading / playing / ready)." },
        };

        [MCPTool("read_console", Description = "Read Unity Editor console logs (errors, warnings, info). Entries carry a monotonically increasing 'index' (until the console is cleared) — snapshot lastIndex before an action and pass afterIndex to read only what that action logged. Responses also carry 'session' (changes when the console was cleared, so a stale afterIndex is detected instead of silently returning nothing), 'counts' per severity for the whole console, and 'groundTruth' (the editor's own compilationFailed/compiling/isPlaying flags, plus sourceFresh: false when script files changed after their assembly was last compiled). Entries carry 'time' (UTC, when logged) when known.",
            Details = "time is the ISO-8601 UTC time of the log call, recorded on the thread that logged, so a warning logged from another thread while the main thread was blocked keeps its own time; compare it with run_tests startedAt/finishedAt. " +
                      "Entries have no time when they were logged before the Unity package was listening (editor start, a domain reload), when the message raised no log callback (compiler messages, a connected player), while the Console window's type or search filter hid them, or in a burst of more than 4096 messages between two looks at the console. Only the newest 2048 timed entries keep their time. " +
                      "Times survive domain reloads and Collapse, type and search changes in the Console window; a clear, or fixed compile errors leaving the console, starts over, and where a clear cannot be told from a repeated line, times are dropped, never guessed. Select new lines with afterIndex + session, not by time.",
            ReadOnly = true, Tags = new[] { "observability/console" })]
        [MCPParam("count", Type = "number", Description = "Max number of log entries to return (default: 50)")]
        [MCPParam("filter", EnumValues = new[] { "all", "error", "warning", "log" }, Description = "Filter by log type. Alias: 'types' (array of the same values) is also accepted.")]
        [MCPParam("types", Type = "array", ItemType = "string", Description = "Alias for filter as an array, e.g. [\"error\",\"warning\"]. Matches any listed type.")]
        [MCPParam("afterIndex", Type = "number", Description = "Only return entries with index > afterIndex. Snapshot the previous response's lastIndex before an action to attribute log lines to THAT action. Note: indices reset when the console is cleared.")]
        [MCPParam("contains", Description = "Only return entries whose message contains this substring (case-insensitive) — great for fishing your own '[Tag] ...' logs out of editor spam")]
        [MCPParam("clear", Type = "boolean", Description = "Clear console after reading")]
        [MCPParam("refreshAssets", Type = "boolean", Description = "Refresh the asset database before reading in idle Edit mode (default true). Set false to inspect existing console entries without importing external file changes.")]
        [MCPParam("stripStackTraces", Type = "boolean", Description = "Drop stack-trace lines from each entry, keeping only the message (default: true — traces can dominate the payload)")]
        [MCPParam("maxCharsPerEntry", Type = "number", Description = "Truncate each message to this many characters (default: 2000, 0 = unlimited). Guards against huge editor blobs like 'Timings:' dumps.")]
        [MCPParam("excludeCompileTimings", Type = "boolean", Description = "Drop IL2CPP/Burst compile-timing dumps ('Timings:', 'While compiling job:') that Unity mislabels as errors after a domain reload (default: true). Set false to see them.")]
        [MCPParam("session", Type = "number", Description = "The 'session' value from the response whose lastIndex you are passing as afterIndex. If the console was cleared since (session changed), afterIndex is ignored and cursorReset:true is returned instead of an empty result.")]
        internal static object ReadConsole(Dictionary<string, object> args)
        {
            // Import externally-written scripts first so their compile errors
            // show up in this read. Skipped in play mode (imports would disrupt
            // the running game) and while already compiling.
            if (ToolRegistry.GetBool(args, "refreshAssets", true) && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling)
            {
                try { AssetDatabase.Refresh(); } catch { }
            }

            var count = ToolRegistry.GetInt(args, "count", 50);
            var filter = ToolRegistry.GetString(args, "filter", "all");
            // 'types' array alias — agents habitually pass types:["error"].
            HashSet<string> typeFilter = null;
            if (args.TryGetValue("types", out var typesRaw) && typesRaw is List<object> typesList && typesList.Count > 0)
                typeFilter = new HashSet<string>(typesList.Select(t => t?.ToString()?.ToLowerInvariant()).Where(t => !string.IsNullOrEmpty(t)));
            var afterIndex = ToolRegistry.GetInt(args, "afterIndex", -1);
            var requestedSession = ToolRegistry.GetInt(args, "session", -1);
            var cursorReset = false;
            var contains = ToolRegistry.GetString(args, "contains");
            var stripStackTraces = ToolRegistry.GetBool(args, "stripStackTraces", true);
            var maxCharsPerEntry = ToolRegistry.GetInt(args, "maxCharsPerEntry", 2000);
            var excludeCompileTimings = ToolRegistry.GetBool(args, "excludeCompileTimings", true);
            var logEntries = new List<object>();
            var excludedCompileTimings = 0;

            try
            {
                var logEntriesType = Type.GetType("UnityEditor.LogEntries, UnityEditor");
                if (logEntriesType == null)
                    return new Dictionary<string, object> { { "error", "Cannot access LogEntries API" } };

                var getCountMethod = logEntriesType.GetMethod("GetCount",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                var startMethod = logEntriesType.GetMethod("StartGettingEntries",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                var getEntryMethod = logEntriesType.GetMethod("GetEntryInternal",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                var endMethod = logEntriesType.GetMethod("EndGettingEntries",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);

                if (getCountMethod == null || startMethod == null || endMethod == null)
                    return new Dictionary<string, object> { { "error", "LogEntries API methods not found" } };

                var totalCount = (int)getCountMethod.Invoke(null, null);
                startMethod.Invoke(null, null);

                try
                {
                    var logEntryType = Type.GetType("UnityEditor.LogEntry, UnityEditor");
                    if (logEntryType == null)
                        return new Dictionary<string, object> { { "error", "LogEntry type not found" } };

                    var entry = Activator.CreateInstance(logEntryType);
                    var messageField = logEntryType.GetField("message",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                    var modeField = logEntryType.GetField("mode",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);

                    // Session bookkeeping (persisted in SessionState, so it
                    // survives the domain reload that entering play mode causes):
                    // a console that was cleared (Clear on Play / Clear on Build /
                    // manual clear / a runner calling LogEntries.Clear) makes an
                    // afterIndex from before meaningless.
                    var timestampMethod = logEntriesType.GetMethod("GetEntryTimestampInternal",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    string RowFingerprint(int row, bool withTimestamp = true)
                    {
                        if (row < 0 || row >= totalCount || getEntryMethod == null) return null;
                        getEntryMethod.Invoke(null, new object[] { row, entry });
                        string timestamp = null;
                        if (withTimestamp && timestampMethod != null && timestampMethod.GetParameters().Length == 2)
                        {
                            var callArgs = new object[] { row, null };
                            try { if (timestampMethod.Invoke(null, callArgs) is bool ok && ok) timestamp = callArgs[1] as string; } catch { }
                        }
                        return ConsoleCursor.Fingerprint(messageField?.GetValue(entry)?.ToString(), modeField != null ? (int)modeField.GetValue(entry) : 0, timestamp);
                    }
                    var cursor = ConsoleCursor.Load();
                    var typeCounts = ReadConsoleCounts();
                    var observation = new ConsoleCursor.Observation
                    {
                        Rows = totalCount,
                        // Without the timestamp: the first row is compared with the
                        // fingerprint saved by earlier plugin versions too.
                        FirstFingerprint = RowFingerprint(0, withTimestamp: false) ?? "",
                        PreviousLastRowFingerprint = cursor.LastSeenCount > 0 ? RowFingerprint(cursor.LastSeenCount - 1) : null,
                        LastFingerprint = RowFingerprint(totalCount - 1) ?? "",
                        TypeTotal = typeCounts != null ? typeCounts.Values.Sum(v => Convert.ToInt32(v)) : -1,
                        // Taken right after the counts: a message logged in between
                        // can only make the check weaker, never report a clear.
                        LogsSinceRead = ConsoleCursor.TakeLogsSinceRead(),
                        Collapsed = IsConsoleCollapsed(logEntriesType)
                    };
                    var decision = ConsoleCursor.Evaluate(cursor, observation, afterIndex, requestedSession);
                    ConsoleCursor.Save(decision.State);
                    _consoleSession = decision.State.Session;
                    // Pair the rows logged since the last pass with their logged times (entry 'time').
                    ConsoleArrivals.AlignOpen(totalCount);
                    if (decision.CursorReset)
                    {
                        cursorReset = true;
                        afterIndex = -1;
                    }

                    // With a substring/type/index filter, scan the whole console
                    // and keep the last `count` MATCHES (matches may be sparse);
                    // otherwise only read the last `count` entries. After a cursor
                    // reset, read FROM index 0 (the first `count` matches) so the
                    // caller can page forward with the new session + lastIndex.
                    var mustScanAll = cursorReset || !string.IsNullOrEmpty(contains) || typeFilter != null || afterIndex >= 0 || filter != "all";
                    var startIdx = mustScanAll ? 0 : Math.Max(0, totalCount - count);
                    for (int i = startIdx; i < totalCount; i++)
                    {
                        if (i <= afterIndex) continue;
                        if (getEntryMethod != null)
                            getEntryMethod.Invoke(null, new object[] { i, entry });

                        var message = messageField?.GetValue(entry)?.ToString() ?? "";
                        var mode = modeField != null ? (int)modeField.GetValue(entry) : 0;

                        var logType = ClassifyLogMode(mode, message);

                        if (typeFilter != null)
                        {
                            if (!typeFilter.Contains(logType)) continue;
                        }
                        else if (filter != "all" && filter != logType) continue;

                        // IL2CPP/Burst emit multi-line compile-timing dumps that
                        // Unity flags as errors after a domain reload; they
                        // otherwise dominate an error-only view. Skip unless the
                        // caller explicitly asked to keep them.
                        if (excludeCompileTimings && IsCompileTimingNoise(message))
                        {
                            excludedCompileTimings++;
                            continue;
                        }

                        if (!string.IsNullOrEmpty(contains) &&
                            message.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0) continue;

                        // Looked up by the entry's identity and checked against its full, unstripped text.
                        var loggedAt = ConsoleArrivals.TimeOf(entry, message);

                        if (stripStackTraces)
                            message = StripStackTrace(message);

                        if (maxCharsPerEntry > 0 && message.Length > maxCharsPerEntry)
                            message = message.Substring(0, maxCharsPerEntry) + "… [truncated; pass maxCharsPerEntry=0 for full text]";

                        var logEntry = new Dictionary<string, object>
                        {
                            { "message", message },
                            { "type", logType },
                            { "index", i }
                        };
                        if (loggedAt != null) logEntry["time"] = loggedAt;
                        logEntries.Add(logEntry);
                        if (cursorReset && logEntries.Count >= count) break;
                    }

                    if (mustScanAll && logEntries.Count > count)
                        logEntries.RemoveRange(0, logEntries.Count - count);
                }
                finally
                {
                    endMethod.Invoke(null, null);
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "error", ex.Message } };
            }

            if (ToolRegistry.GetBool(args, "clear"))
            {
                var clearMethod = Type.GetType("UnityEditor.LogEntries, UnityEditor")?
                    .GetMethod("Clear", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                clearMethod?.Invoke(null, null);
                ConsoleArrivals.Cleared();
                var cleared = ConsoleCursor.Load();
                cleared.Session++;
                cleared.LastSeenCount = 0;
                cleared.FirstFingerprint = "";
                cleared.LastFingerprint = "";
                cleared.TypeTotal = 0;
                ConsoleCursor.TakeLogsSinceRead();
                ConsoleCursor.Save(cleared);
                _consoleSession = cleared.Session;
            }

            var lastIndex = -1;
            foreach (var e in logEntries.OfType<Dictionary<string, object>>())
                if (e.TryGetValue("index", out var idx) && idx is int ii && ii > lastIndex) lastIndex = ii;

            var consoleResult = new Dictionary<string, object>
            {
                { "entries", logEntries },
                { "count", logEntries.Count },
                { "lastIndex", lastIndex },
                { "session", _consoleSession }
            };
            if (cursorReset)
            {
                consoleResult["cursorReset"] = true;
                consoleResult["note"] = "The console was cleared (or the editor reloaded and cleared it, e.g. Clear on Play) since the session your afterIndex came from — afterIndex was ignored and entries are returned from index 0. Continue with the new session + lastIndex.";
            }
            if (excludedCompileTimings > 0)
                consoleResult["excludedCompileTimings"] = excludedCompileTimings;
            var counts = ReadConsoleCounts();
            if (counts != null) consoleResult["counts"] = counts;
            consoleResult["observedTotals"] = ConsoleArrivals.ObservedTotals();
            var groundTruth = new Dictionary<string, object>
            {
                { "compilationFailed", EditorUtility.scriptCompilationFailed },
                { "compiling", EditorApplication.isCompiling },
                { "isPlaying", EditorApplication.isPlaying }
            };
            SourceFreshness.AddTo(groundTruth);
            consoleResult["groundTruth"] = groundTruth;
            return consoleResult;
        }

        // Console "session" of the last read (the persisted state lives in
        // ConsoleCursor / SessionState and survives domain reloads).
        private static int _consoleSession;

        /// <summary>Whole-console severity counts via LogEntries.GetCountsByType (internal API; null when unavailable).</summary>
        /// <summary>
        /// Whether the Console's Collapse toggle is on (ConsoleFlags.Collapse = 1 &lt;&lt; 0).
        /// Unreadable counts as collapsed, which only switches the message-count check off.
        /// </summary>
        private static bool IsConsoleCollapsed(Type logEntriesType)
        {
            try
            {
                var flags = logEntriesType.GetProperty("consoleFlags",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(null);
                return !(flags is int f) || (f & 1) != 0;
            }
            catch { return true; }
        }

        private static Dictionary<string, object> ReadConsoleCounts()
        {
            try
            {
                var logEntriesType = Type.GetType("UnityEditor.LogEntries, UnityEditor");
                var method = logEntriesType?.GetMethod("GetCountsByType",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (method == null || method.GetParameters().Length != 3) return null;
                var boxed = new object[] { 0, 0, 0 };
                method.Invoke(null, boxed);
                return new Dictionary<string, object>
                {
                    { "error", Convert.ToInt32(boxed[0]) },
                    { "warning", Convert.ToInt32(boxed[1]) },
                    { "log", Convert.ToInt32(boxed[2]) }
                };
            }
            catch { return null; }
        }

        // Unity's internal ConsoleWindow.Mode bitmask. The old `mode & 1` check
        // only caught Mode.Error — Debug.LogError sets ScriptingError (1<<8) and
        // compiler errors ScriptCompileError (1<<11), so EVERYTHING read as "log".
        private const int ModeErrorMask =
            (1 << 0)  |  // Error
            (1 << 4)  |  // Fatal
            (1 << 6)  |  // AssetImportError
            (1 << 8)  |  // ScriptingError
            (1 << 11) |  // ScriptCompileError
            (1 << 13) |  // StickyError
            (1 << 17) |  // ScriptingException
            (1 << 20) |  // GraphCompileError
            (1 << 22);   // VisualScriptingError
        private const int ModeWarningMask =
            (1 << 7)  |  // AssetImportWarning
            (1 << 9)  |  // ScriptingWarning
            (1 << 12);   // ScriptCompileWarning
        private const int ModeAssertMask =
            (1 << 1)  |  // Assert
            (1 << 21);   // ScriptingAssertion

        /// <summary>
        /// The type of a console entry from its mode bits alone, which a log call's LogType shares (Error and
        /// Exception: error; Warning and Assert: warning): ConsoleArrivals pairs rows and log calls by it.
        /// </summary>
        internal static ConsoleTimeline.LogKind LogKindOf(int mode)
        {
            if ((mode & ModeErrorMask) != 0) return ConsoleTimeline.LogKind.Error;
            if ((mode & (ModeWarningMask | ModeAssertMask)) != 0) return ConsoleTimeline.LogKind.Warning;
            return ConsoleTimeline.LogKind.Log;
        }

        private static string ClassifyLogMode(int mode, string message)
        {
            switch (LogKindOf(mode))
            {
                case ConsoleTimeline.LogKind.Error: return "error";
                case ConsoleTimeline.LogKind.Warning: return "warning";
            }
            // Fallback: compiler messages Unity logs at info level still carry
            // the severity token in their text.
            if (message.Contains(" error CS")) return "error";
            if (message.Contains(" warning CS")) return "warning";
            return "log";
        }

        /// <summary>
        /// True for IL2CPP/Burst compile-timing / job-compilation dumps that
        /// Unity logs at error level after a domain reload but which carry no
        /// actionable error — e.g. blocks starting with "Timings:" or
        /// containing "While compiling job:".
        /// </summary>
        private static bool IsCompileTimingNoise(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            var trimmed = message.TrimStart();
            return trimmed.StartsWith("Timings:", StringComparison.Ordinal) ||
                   trimmed.StartsWith("Counters:", StringComparison.Ordinal) ||
                   message.Contains("While compiling job:") ||
                   (message.Contains("- All") && message.Contains("Discover Methods to Compile"));
        }

        /// <summary>
        /// Console entries embed the stack trace below the message. Keep leading
        /// message lines and cut at the first line that looks like a trace frame
        /// ("UnityEngine.Debug:Log (object)", "at Foo.Bar () [0x0] in ...", or an
        /// indented "Method (args) (at Path/File.cs:123)" line).
        /// </summary>
        private static string StripStackTrace(string message)
        {
            if (string.IsNullOrEmpty(message) || !message.Contains('\n')) return message;

            var lines = message.Split('\n');
            var kept = new List<string>();
            foreach (var line in lines)
            {
                var trimmed = line.TrimEnd('\r');
                var t = trimmed.TrimStart();
                var isFrame =
                    t.StartsWith("at ", StringComparison.Ordinal) ||
                    t.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                    t.StartsWith("UnityEditor.", StringComparison.Ordinal) ||
                    (t.Contains("(at ") && t.EndsWith(")"));
                if (isFrame && kept.Count > 0) break;
                kept.Add(trimmed);
            }
            return string.Join("\n", kept).TrimEnd();
        }

        [MCPTool("evaluate_expression", Description = "Read a predefined Unity Editor property. Supports: Application.dataPath, Application.unityVersion, Application.productName, Application.companyName, Application.isPlaying, EditorApplication.isCompiling, EditorApplication.isPlaying, QualitySettings.names, Screen.width/height, SystemInfo.* properties. For complex queries use manage_editor, manage_gameobject, or manage_scene instead.", ReadOnly = true, Tags = new[] { "observability" })]
        [MCPParam("expression", Required = true, Description = "Property to read (e.g. 'Application.dataPath', 'SystemInfo.graphicsDeviceName')")]
        internal static object EvaluateExpression(Dictionary<string, object> args)
        {
            var expression = ToolRegistry.GetString(args, "expression");
            if (string.IsNullOrEmpty(expression))
                return new Dictionary<string, object> { { "error", "expression is required" } };

            try
            {
                // Application properties
                if (expression == "Application.dataPath")
                    return new Dictionary<string, object> { { "result", Application.dataPath } };
                if (expression == "Application.unityVersion")
                    return new Dictionary<string, object> { { "result", Application.unityVersion } };
                if (expression == "Application.productName")
                    return new Dictionary<string, object> { { "result", Application.productName } };
                if (expression == "Application.companyName")
                    return new Dictionary<string, object> { { "result", Application.companyName } };
                if (expression == "Application.isPlaying")
                    return new Dictionary<string, object> { { "result", Application.isPlaying } };
                if (expression == "Application.platform")
                    return new Dictionary<string, object> { { "result", Application.platform.ToString() } };
                if (expression == "Application.targetFrameRate")
                    return new Dictionary<string, object> { { "result", Application.targetFrameRate } };

                // Editor properties
                if (expression == "EditorApplication.isCompiling")
                    return new Dictionary<string, object> { { "result", EditorApplication.isCompiling } };
                if (expression == "EditorApplication.isPlaying")
                    return new Dictionary<string, object> { { "result", EditorApplication.isPlaying } };
                if (expression == "EditorApplication.timeSinceStartup")
                    return new Dictionary<string, object> { { "result", EditorApplication.timeSinceStartup } };

                // Quality/Screen info
                if (expression == "QualitySettings.names")
                    return new Dictionary<string, object> { { "result", QualitySettings.names.ToList() } };
                if (expression == "Screen.width")
                    return new Dictionary<string, object> { { "result", Screen.width } };
                if (expression == "Screen.height")
                    return new Dictionary<string, object> { { "result", Screen.height } };

                // SystemInfo properties
                if (expression == "SystemInfo.graphicsDeviceName")
                    return new Dictionary<string, object> { { "result", SystemInfo.graphicsDeviceName } };
                if (expression == "SystemInfo.operatingSystem")
                    return new Dictionary<string, object> { { "result", SystemInfo.operatingSystem } };
                if (expression == "SystemInfo.systemMemorySize")
                    return new Dictionary<string, object> { { "result", SystemInfo.systemMemorySize } };
                if (expression == "SystemInfo.processorType")
                    return new Dictionary<string, object> { { "result", SystemInfo.processorType } };

                // Build target
                if (expression == "EditorUserBuildSettings.activeBuildTarget")
                    return new Dictionary<string, object> { { "result", EditorUserBuildSettings.activeBuildTarget.ToString() } };

                return new Dictionary<string, object>
                {
                    { "error", $"Unknown property: '{expression}'. Supported: Application.*, EditorApplication.*, QualitySettings.names, Screen.width/height, SystemInfo.*, EditorUserBuildSettings.activeBuildTarget. For complex queries use manage_editor, manage_gameobject, or manage_scene." }
                };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "error", ex.Message } };
            }
        }
    }
    /// <summary>
    /// read_console cursor state, persisted in SessionState so a play-mode
    /// domain reload (which also triggers Clear on Play) cannot reset the
    /// session counter back to a value an old cursor still carries.
    /// </summary>
    internal static class ConsoleCursor
    {
        internal const string SessionKey = "UnityMCP.Console.Session";
        internal const string LastSeenKey = "UnityMCP.Console.LastSeen";
        internal const string FirstKey = "UnityMCP.Console.First";
        internal const string LastKey = "UnityMCP.Console.Last";
        internal const string TypeTotalKey = "UnityMCP.Console.TypeTotal";

        internal sealed class State
        {
            public int Session;
            public int LastSeenCount;
            public string FirstFingerprint = "";
            /// <summary>Fingerprint (with timestamp) of the last row seen, row LastSeenCount-1.</summary>
            public string LastFingerprint = "";
            /// <summary>Sum of the per-type counts at the last read (-1 unknown); unaffected by console filters.</summary>
            public int TypeTotal = -1;
        }

        /// <summary>One look at the console, as read_console takes it.</summary>
        internal struct Observation
        {
            /// <summary>Rows (GetCount) — what indices refer to.</summary>
            public int Rows;
            public string FirstFingerprint;
            /// <summary>Row LastSeenCount-1 of the previous read, read again now (null when the console is shorter).</summary>
            public string PreviousLastRowFingerprint;
            /// <summary>The current last row.</summary>
            public string LastFingerprint;
            /// <summary>Sum of the per-type counts now (-1 unknown).</summary>
            public int TypeTotal;
            /// <summary>Main-thread messages logged since the previous read (-1 unknown).</summary>
            public int LogsSinceRead;
            /// <summary>Collapse merges repeated messages, so counts may grow less than messages logged.</summary>
            public bool Collapsed;
        }

        internal struct Decision
        {
            public State State;
            public bool CursorReset;
            public bool Cleared;
        }

        // Main-thread messages since the last read_console. A clear that the
        // runner immediately refills with the same lines keeps the row count and
        // both fingerprints, but the console then holds fewer messages than
        // were logged into it. In memory only: after a domain reload it counts
        // from zero, which can only miss a clear, never invent one.
        private static int s_LogsSinceRead;

        [InitializeOnLoadMethod]
        private static void HookLogCount()
        {
            Application.logMessageReceived -= OnLog;
            Application.logMessageReceived += OnLog;
        }

        private static void OnLog(string message, string stackTrace, LogType type) => s_LogsSinceRead++;

        /// <summary>Messages logged since the previous call; restarts the count.</summary>
        public static int TakeLogsSinceRead()
        {
            var n = s_LogsSinceRead;
            s_LogsSinceRead = 0;
            return n;
        }

        public static string Fingerprint(string message, int mode, string timestamp = null)
        {
            message = message ?? "";
            if (message.Length > 256) message = message.Substring(0, 256);
            var fingerprint = mode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + message;
            return string.IsNullOrEmpty(timestamp) ? fingerprint : timestamp + "|" + fingerprint;
        }

        /// <summary>Compatibility overload: count and first entry only.</summary>
        public static Decision Evaluate(State previous, int totalCount, string firstFingerprint, int afterIndex, int requestedSession) =>
            Evaluate(previous, new Observation { Rows = totalCount, FirstFingerprint = firstFingerprint, TypeTotal = -1, LogsSinceRead = -1 }, afterIndex, requestedSession);

        /// <summary>
        /// Pure: folds one observation of the console into the cursor state and
        /// decides whether the caller's (afterIndex, session) cursor must be
        /// reset. The console counts as cleared (session bump) when it shrank,
        /// its first row or the previously last row changed, or it holds fewer
        /// messages than were logged into it since the previous read.
        /// </summary>
        public static Decision Evaluate(State previous, Observation o, int afterIndex, int requestedSession)
        {
            var next = new State
            {
                Session = previous?.Session ?? 0,
                LastSeenCount = previous?.LastSeenCount ?? 0,
                FirstFingerprint = previous?.FirstFingerprint ?? "",
                LastFingerprint = previous?.LastFingerprint ?? "",
                TypeTotal = previous?.TypeTotal ?? -1
            };
            var totalCount = o.Rows;
            var firstFingerprint = o.FirstFingerprint ?? "";
            var cleared = totalCount < next.LastSeenCount ||
                          (next.LastSeenCount > 0 && next.FirstFingerprint.Length > 0 && firstFingerprint != next.FirstFingerprint) ||
                          (next.LastSeenCount > 0 && next.LastFingerprint.Length > 0 && o.PreviousLastRowFingerprint != null && o.PreviousLastRowFingerprint != next.LastFingerprint) ||
                          (!o.Collapsed && next.TypeTotal >= 0 && o.TypeTotal >= 0 && o.LogsSinceRead > 0 && o.TypeTotal < next.TypeTotal + o.LogsSinceRead);
            if (cleared) next.Session++;
            next.LastSeenCount = totalCount;
            next.FirstFingerprint = firstFingerprint;
            next.LastFingerprint = o.LastFingerprint ?? "";
            next.TypeTotal = o.TypeTotal;

            var reset = false;
            if (afterIndex >= 0)
            {
                // A cursor from another session is stale; a cursor past the end
                // of the console can only come from before a clear.
                if (requestedSession >= 0 && requestedSession != next.Session) reset = true;
                else if (afterIndex >= totalCount && requestedSession >= 0) reset = true;
            }
            return new Decision { State = next, CursorReset = reset, Cleared = cleared };
        }

        public static State Load()
        {
            try
            {
                return new State
                {
                    Session = SessionState.GetInt(SessionKey, 0),
                    LastSeenCount = SessionState.GetInt(LastSeenKey, 0),
                    FirstFingerprint = SessionState.GetString(FirstKey, ""),
                    LastFingerprint = SessionState.GetString(LastKey, ""),
                    TypeTotal = SessionState.GetInt(TypeTotalKey, -1)
                };
            }
            catch { return new State(); }
        }

        public static void Save(State s)
        {
            if (s == null) return;
            try
            {
                SessionState.SetInt(SessionKey, s.Session);
                SessionState.SetInt(LastSeenKey, s.LastSeenCount);
                SessionState.SetString(FirstKey, s.FirstFingerprint ?? "");
                SessionState.SetString(LastKey, s.LastFingerprint ?? "");
                SessionState.SetInt(TypeTotalKey, s.TypeTotal);
            }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Records "request R invoked menu item M at T" in SessionState BEFORE the
    /// item runs, so a re-send of R after a domain reload (the client retries
    /// requests whose response was lost to the reload) resumes instead of
    /// invoking the item again.
    /// </summary>
    internal static class MenuInvocationLedger
    {
        internal const string KeyPrefix = "UnityMCP.MenuInvoke.";
        internal const string IndexKey = "UnityMCP.MenuInvoke.Index";
        private const int MaxEntries = 32;

        internal enum Outcome { Untracked, Fresh, Replay }

        internal struct Record
        {
            public string MenuPath;
            public DateTime InvokedUtc;
            public int TimeoutSeconds;
            /// <summary>Play mode was entered (or requested) since the invocation.</summary>
            public bool SawPlayMode;
            /// <summary>Completed play-mode exits since the invocation.</summary>
            public int Cycles;
            /// <summary>The editor was in (or entering) play mode when the item was invoked.</summary>
            public bool StartedInPlayMode;
            /// <summary>The waited-for artifact right before the item ran (null: no artifact, or a pre-v3 record).</summary>
            public ArtifactStamp? Baseline;
        }

        internal const string ExceptionsKeyPrefix = "UnityMCP.MenuInvokeEx.";
        private const int MaxExceptionsChars = 8000;

        /// <summary>Storage seam (SessionState in production; a dictionary in tests).</summary>
        internal static Func<string, string> Get = key => SessionState.GetString(key, null);
        internal static Action<string, string> Set = (key, value) => SessionState.SetString(key, value);
        internal static Action<string> Erase = key => SessionState.EraseString(key);

        [InitializeOnLoadMethod]
        private static void HookPlayMode()
        {
            // The domain reload of entering play mode can come before the next
            // poll of a waiting call sees isPlayingOrWillChangePlaymode; this
            // fires first and survives the reload in SessionState.
            EditorApplication.playModeStateChanged += change =>
            {
                if (change != PlayModeStateChange.ExitingEditMode) return;
                try
                {
                    foreach (var id in (Get(IndexKey) ?? "").Split(new[] { '\u0001' }, StringSplitOptions.RemoveEmptyEntries))
                        MarkPlayMode(id);
                }
                catch { /* best effort */ }
            };
        }

        // v3|ticks|timeout|sawPlay|cycles|startedInPlay|baseline(0 none, 1 missing, 2 file)|baseSize|baseTicks|menuPath
        // (the menu path is last: it may contain '|'). v2 and the legacy form still decode.
        public static string Encode(Record r)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var b = r.Baseline;
            return "v3|" + r.InvokedUtc.Ticks.ToString(inv) + "|" + r.TimeoutSeconds.ToString(inv) + "|" +
                   (r.SawPlayMode ? "1" : "0") + "|" + r.Cycles.ToString(inv) + "|" + (r.StartedInPlayMode ? "1" : "0") + "|" +
                   (b == null ? "0" : b.Value.Exists ? "2" : "1") + "|" + (b?.Size ?? 0).ToString(inv) + "|" + (b?.MtimeTicks ?? 0).ToString(inv) + "|" + r.MenuPath;
        }

        public static bool TryDecode(string raw, out Record r)
        {
            r = default;
            if (string.IsNullOrEmpty(raw)) return false;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var integer = System.Globalization.NumberStyles.Integer;
            if (raw.StartsWith("v3|", StringComparison.Ordinal))
            {
                var v3 = raw.Split(new[] { '|' }, 10);
                if (v3.Length != 10) return false;
                if (!long.TryParse(v3[1], integer, inv, out var t3) || !int.TryParse(v3[2], integer, inv, out var timeout3) || !int.TryParse(v3[4], integer, inv, out var cycles3) ||
                    !long.TryParse(v3[7], integer, inv, out var size) || !long.TryParse(v3[8], integer, inv, out var mtime)) return false;
                r = new Record
                {
                    InvokedUtc = new DateTime(t3, DateTimeKind.Utc), TimeoutSeconds = timeout3, SawPlayMode = v3[3] == "1", Cycles = cycles3,
                    StartedInPlayMode = v3[5] == "1",
                    Baseline = v3[6] == "2" ? new ArtifactStamp { Exists = true, Size = size, MtimeTicks = mtime } : v3[6] == "1" ? new ArtifactStamp() : (ArtifactStamp?)null,
                    MenuPath = v3[9]
                };
                return true;
            }
            if (raw.StartsWith("v2|", StringComparison.Ordinal))
            {
                var v2 = raw.Split(new[] { '|' }, 6);
                if (v2.Length != 6) return false;
                if (!long.TryParse(v2[1], integer, inv, out var t2) || !int.TryParse(v2[2], integer, inv, out var timeout2) || !int.TryParse(v2[4], integer, inv, out var cycles)) return false;
                r = new Record { InvokedUtc = new DateTime(t2, DateTimeKind.Utc), TimeoutSeconds = timeout2, SawPlayMode = v2[3] == "1", Cycles = cycles, MenuPath = v2[5] };
                return true;
            }
            var parts = raw.Split(new[] { '|' }, 3);
            if (parts.Length != 3) return false;
            if (!long.TryParse(parts[0], integer, inv, out var ticks)) return false;
            if (!int.TryParse(parts[1], integer, inv, out var timeout)) return false;
            r = new Record { InvokedUtc = new DateTime(ticks, DateTimeKind.Utc), TimeoutSeconds = timeout, MenuPath = parts[2] };
            return true;
        }

        /// <summary>Play-mode progress of a waiting call (default when untracked).</summary>
        public static Record Progress(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return s_Untracked;
            try { return TryDecode(Get(KeyPrefix + requestId), out var r) ? r : default; }
            catch { return default; }
        }

        public static void MarkPlayMode(string requestId) => Update(requestId, r => { r.SawPlayMode = true; return r; });

        public static void AddCycle(string requestId) => Update(requestId, r => { r.SawPlayMode = true; r.Cycles++; return r; });

        /// <summary>Right before the item runs: the play-mode state and the artifact as they were, for a wait resumed after a reload.</summary>
        public static void RecordInvocation(string requestId, bool startedInPlayMode, ArtifactStamp? baseline) =>
            Update(requestId, r => { r.StartedInPlayMode = startedInPlayMode; r.Baseline = baseline; return r; });

        /// <summary>Exceptions thrown out of the item, kept (capped JSON) beside the record so a resumed wait still reports them.</summary>
        public static void SaveExceptions(string requestId, List<object> exceptions)
        {
            if (string.IsNullOrEmpty(requestId) || exceptions == null || exceptions.Count == 0) return;
            try
            {
                var list = new List<object>(exceptions);
                var json = MiniJSON.Serialize(list);
                while (json.Length > MaxExceptionsChars && list.Count > 1)
                {
                    list.RemoveAt(list.Count - 1);
                    json = MiniJSON.Serialize(list);
                }
                if (json.Length > MaxExceptionsChars && list[0] is Dictionary<string, object> only && only.TryGetValue("stackTrace", out var st) && st is string s && s.Length > 1000)
                {
                    only["stackTrace"] = s.Substring(0, 1000) + "…";
                    json = MiniJSON.Serialize(list);
                }
                Set(ExceptionsKeyPrefix + requestId, json);
            }
            catch { /* best effort */ }
        }

        public static List<object> LoadExceptions(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return null;
            try { return MiniJSON.Deserialize(Get(ExceptionsKeyPrefix + requestId) ?? "") as List<object>; }
            catch { return null; }
        }

        // Calls without a request id (tests, direct calls) keep their progress in memory.
        private static Record s_Untracked;

        private static void Update(string requestId, Func<Record, Record> change)
        {
            if (string.IsNullOrEmpty(requestId))
            {
                s_Untracked = change(s_Untracked);
                return;
            }
            try
            {
                if (TryDecode(Get(KeyPrefix + requestId), out var r)) Set(KeyPrefix + requestId, Encode(change(r)));
            }
            catch { /* best effort */ }
        }

        /// <summary>
        /// Fresh: recorded (invoke now). Replay: this request already invoked
        /// the same item (do not invoke again). Untracked: no request id
        /// (direct/test call) — invoke without bookkeeping.
        /// </summary>
        public static Outcome Begin(string requestId, string menuPath, int timeoutSeconds, DateTime nowUtc, out Record prior)
        {
            prior = default;
            if (string.IsNullOrEmpty(requestId))
            {
                s_Untracked = default;
                return Outcome.Untracked;
            }
            try
            {
                if (TryDecode(Get(KeyPrefix + requestId), out var existing) &&
                    string.Equals(existing.MenuPath, menuPath, StringComparison.Ordinal) &&
                    (nowUtc - existing.InvokedUtc).TotalSeconds < Math.Max(5, existing.TimeoutSeconds) + 60)
                {
                    prior = existing;
                    return Outcome.Replay;
                }
                Set(KeyPrefix + requestId, Encode(new Record { MenuPath = menuPath, InvokedUtc = nowUtc, TimeoutSeconds = timeoutSeconds }));
                Erase(ExceptionsKeyPrefix + requestId);
                var index = (Get(IndexKey) ?? "").Split(new[] { '\u0001' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                index.Remove(requestId);
                index.Add(requestId);
                while (index.Count > MaxEntries)
                {
                    Erase(KeyPrefix + index[0]);
                    Erase(ExceptionsKeyPrefix + index[0]);
                    index.RemoveAt(0);
                }
                Set(IndexKey, string.Join("\u0001", index));
            }
            catch { /* SessionState unavailable: behave as before (no replay protection) */ }
            return Outcome.Fresh;
        }

        public static void Complete(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return;
            try { Erase(KeyPrefix + requestId); } catch { }
            try { Erase(ExceptionsKeyPrefix + requestId); } catch { }
        }
    }

    /// <summary>Every menu item path the editor knows (internal Menu.GetMenuItems + [MenuItem] attributes), for existence checks and did-you-mean.</summary>
    internal static class MenuCatalog
    {
        private static readonly string[] Roots = { "File", "Edit", "Assets", "GameObject", "Component", "Services", "Jobs", "Window", "Help", "Tools", "Tests", "CONTEXT" };

        /// <summary>
        /// All menu paths, or null when the internal enumeration API is not
        /// available (then existence cannot be decided up front).
        /// </summary>
        public static List<string> TryGetAllPaths(bool includeInternal = true)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            var internalOk = false;
            if (includeInternal)
            {
                try
                {
                    var m = typeof(Menu).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
                        .FirstOrDefault(x => x.Name == "GetMenuItems" && x.GetParameters().Length == 3 && x.GetParameters()[0].ParameterType == typeof(string));
                    if (m != null)
                    {
                        var roots = new List<string>(Roots);
                        foreach (var root in roots)
                        {
                            if (!(m.Invoke(null, new object[] { root, false, false }) is Array items)) continue;
                            foreach (var item in items)
                            {
                                if (item == null) continue;
                                var t = item.GetType();
                                var path = (t.GetProperty("path")?.GetValue(item) ?? t.GetField("path")?.GetValue(item)
                                            ?? t.GetField("m_Path", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(item)) as string;
                                if (!string.IsNullOrEmpty(path)) { set.Add(path); internalOk = true; }
                            }
                        }
                    }
                }
                catch { internalOk = false; }
            }
            try
            {
                foreach (var method in TypeCache.GetMethodsWithAttribute<MenuItem>())
                    foreach (MenuItem attr in method.GetCustomAttributes(typeof(MenuItem), false))
                        if (!attr.validate && !string.IsNullOrEmpty(attr.menuItem)) set.Add(StripShortcut(attr.menuItem));
            }
            catch { }
            if (includeInternal && !internalOk) return null;
            return set.ToList();
        }

        /// <summary>"Tools/Do It %#d" → "Tools/Do It" (MenuItem hotkey suffix).</summary>
        public static string StripShortcut(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            var space = path.LastIndexOf(' ');
            if (space > 0 && space < path.Length - 1)
            {
                var suffix = path.Substring(space + 1);
                if (suffix.Length > 0 && "%#&_".IndexOf(suffix[0]) >= 0) return path.Substring(0, space);
            }
            return path;
        }

        /// <summary>True when the path's top-level menu is one the catalog enumerates (so absence from it means "no such item").</summary>
        public static bool CoversRoot(string menuPath)
        {
            if (string.IsNullOrEmpty(menuPath)) return false;
            var slash = menuPath.IndexOf('/');
            var root = slash > 0 ? menuPath.Substring(0, slash) : menuPath;
            foreach (var r in Roots)
                if (string.Equals(r, root, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool Contains(List<string> known, string menuPath)
        {
            foreach (var k in known)
                if (string.Equals(k, menuPath, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Closest paths: same leaf name first, then edit distance over the whole path.</summary>
        public static List<string> Suggest(string menuPath, List<string> known, int max)
        {
            var result = new List<string>();
            if (known == null || known.Count == 0 || string.IsNullOrEmpty(menuPath)) return result;
            var leaf = menuPath.Substring(menuPath.LastIndexOf('/') + 1);
            var scored = new List<KeyValuePair<int, string>>();
            foreach (var k in known)
            {
                var kLeaf = k.Substring(k.LastIndexOf('/') + 1);
                var d = StringSuggest.Distance(menuPath.ToLowerInvariant(), k.ToLowerInvariant());
                var leafDistance = StringSuggest.Distance(leaf.ToLowerInvariant(), kLeaf.ToLowerInvariant());
                if (string.Equals(kLeaf, leaf, StringComparison.OrdinalIgnoreCase)) d = Math.Min(d, 1);
                else if (leafDistance <= 2 && leaf.Length >= 3) d = Math.Min(d, leafDistance + 1);
                else if (kLeaf.IndexOf(leaf, StringComparison.OrdinalIgnoreCase) >= 0 && leaf.Length >= 3) d = Math.Min(d, 2 + Math.Abs(kLeaf.Length - leaf.Length) / 4);
                if (d <= Math.Max(3, menuPath.Length / 3)) scored.Add(new KeyValuePair<int, string>(d, k));
            }
            foreach (var kv in scored.OrderBy(x => x.Key).ThenBy(x => x.Value.Length))
            {
                if (result.Count >= max) break;
                result.Add(kv.Value);
            }
            return result;
        }
    }
}

#endif
