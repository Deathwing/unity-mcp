// TestRunTools — run_tests with structured results, built on the Unity Test
// Framework API (UnityEditor.TestTools.TestRunner.Api). Compiled only when
// com.unity.test-framework is installed (see UnityMCP.TestBridge.asmdef);
// otherwise the reflection fallback in ViewTools serves the same tool name.
//
// list / run are async (RetrieveTestList calls back on a later editor tick),
// so they return Task<object> — MCPServer awaits it while streaming
// heartbeats. status is main-thread-free: it reads the StatusFileStore
// record TestRunRecorder maintains and must touch no Unity API.

#if UNITY_EDITOR && UNITY_MCP_HAS_TESTFRAMEWORK

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

using UnityEngine;

namespace UnityMCP
{
    internal static class TestRunTools
    {
        private const int DefaultTimeoutSeconds = 300;
        private const int ListTimeoutSeconds = 60;
        private const int RecentRequestSeconds = 30;
        private const string OwnTestAssembly = "UnityMCP.Editor.Tests";

        [MCPTool("run_tests",
            Description = "Run Unity Test Framework tests and get structured results. " +
                          "Actions: list (tests of mode edit|play, optional filter/filterType), run (edit mode waits by default and returns summary + results; play mode returns {status:'queued', runId} at once because entering play mode reloads the domain: reconnect, then poll run_tests {action:\"status\"}), " +
                          "status (the latest run; failuresOnly:true by default), cancel (Test Framework 1.3+).",
            Details = "list returns {fullName, name, class, assembly, categories, isExplicit}. " +
                      "run in edit mode waits by default (wait:true, bounded by timeoutSeconds; on timeout the run continues and status keeps reporting) and returns {runId, status:'completed', summary:{total,passed,failed,skipped,inconclusive}, results:[{fullName,status,durationMs,message?,stackTrace?,output?}]}; " +
                      "play mode always returns {status:'queued', runId} immediately because entering play mode reloads the scripting domain (the connection drops: reconnect, then poll run_tests {action:\"status\"}). " +
                      "status answers even while the main thread is busy; failuresOnly:true (default) collapses passed tests to passedCount. Per-test status: Passed | Failed | Skipped | Inconclusive. " +
                      "exactNames: list/run: nonempty array of case-sensitive leaf fullName values from list. Both actions respect mode and filter. List includes explicit tests. Run excludes them unless includeExplicit is true. unmatchedNames reports names that are missing or left out by filter, includeExplicit, excludeNames or excludeCategories. Run rejects selections that also match a suite or excluded leaf in the same assembly, or whose assembly name starts with ! (ambiguousNames). " +
                      "excludeNames/excludeCategories: list/run: leave tests out after mode, filter, includeExplicit and exactNames have selected them. excludeNames takes case-sensitive full names: a test's fullName, or the full name of a suite above it (its fixture, a parameterized test without arguments, a namespace). excludeCategories matches a test's categories exactly, ignoring case; categories set on the fixture count. An entry that matches no test of the mode refuses the call before anything runs (INVALID_ARGS, unmatchedExcludeNames / unmatchedExcludeCategories). The answer carries excluded:{count, tests (the first 100 fullNames), testsOmitted?}. A kept test whose full name is also that of a left-out test, or of a suite above one, in the same assembly is refused (ambiguousNames). A Unity package without these params ignores them (argWarnings, no excluded): preview with list first. " +
                      "audio (run): {requested (muteAudio), previous (the Editor master mute when the run started), applied (the run switched it on)}; once the run ends also after (the mute now), restored (after equals previous; only when applied) and, with muteAudio, mutedDuringRun: the mute was on at every test start and finish and at the end, as observed, and no domain reload lifted it. The package lifts its mute for each domain reload (entering Play mode) and re-applies it at the next test callback; releasedForReloads counts those reloads. A canceled run's final audio values appear in status once the Test Framework stops. " +
                      "Unsaved scenes or Prefab Mode edits block a run with INVALID_ARGS and dirtyScenes. saveScenes:true saves them. discardSceneChanges:true drops them permanently. Otherwise the manage_dialog saveChanges policy applies (default ask). Unchanged files may reopen to clear stale flags when safe. sceneNote reports the action. " +
                      "Unknown parameters return INVALID_ARGS. Without filter or exactNames, run skips UnityMCP.Editor.Tests and reports skippedOwnTests. To run these package tests in a disposable project, use filterType:'assembly' and filter:'UnityMCP.Editor.Tests'. " +
                      "ensureFresh: run: refuse while script files changed after their assembly was last compiled — STALE_ASSEMBLIES (retryable, tests NOT run) after starting their import and compile; re-send once manage_editor get_state shows ready and sourceFresh:true. Not retryable with compilationFailed:true (fix the compile errors first) or in play mode, which defers compilation (stop play mode, refresh_assets, then re-send). Without it the result carries staleSources when the tests may have run the previous code.",
            Tags = new[] { "tests" },
            MainThreadFreeActions = new[] { "status" },
            StrictParameters = true)]
        [MCPParam("detach", Type = "boolean", Description = "Run as a detached job: returns {jobId, state:'queued', terminal:false, next} immediately; wait for the result with unity_job {action:'wait', jobId}.")]
        [MCPParam("action", EnumValues = new[] { "list", "run", "status", "cancel" }, Description = "list (default) | run | status | cancel")]
        [MCPParam("mode", EnumValues = new[] { "edit", "play" }, Description = "Test mode (default: edit). play forces wait:false.")]
        [MCPParam("filter", Description = "Case-insensitive substring of the test's full name (or an exact full name); with filterType it matches the assembly name or a category instead.")]
        [MCPParam("filterType", EnumValues = new[] { "testName", "assembly", "category" }, Description = "What `filter` matches (default: testName). category is an exact, case-insensitive match.")]
        [MCPParam("exactNames", Type = "array", ItemType = "string", Description = "list/run: case-sensitive leaf fullName values from list (nonempty); unmatchedNames and ambiguousNames report names that did not select cleanly.")]
        [MCPParam("excludeNames", Type = "array", ItemType = "string", Description = "list/run: leave out tests by case-sensitive full name of the test or of a suite above it (fixture, parameterized test, namespace).")]
        [MCPParam("excludeCategories", Type = "array", ItemType = "string", Description = "list/run: leave out tests with any of these categories (exact, case-insensitive; fixture categories count).")]
        [MCPParam("includeExplicit", Type = "boolean", Description = "run: also run tests/fixtures marked [Explicit] (default: false). list always includes them, flagged isExplicit.")]
        [MCPParam("muteAudio", Type = "boolean", Description = "run: temporarily mute Editor audio output while tests execute, preserving audio simulation and restoring the previous master mute setting (default: false); the result's audio block reports it.")]
        [MCPParam("wait", Type = "boolean", Description = "run: block until the run finishes and return the results inline (default: true for edit mode; always false for play mode).")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "run with wait: how long to wait before returning status:'timeout' (default: 300). The run itself is not stopped.")]
        [MCPParam("failuresOnly", Type = "boolean", Description = "run/status: omit Passed entries from results and report passedCount instead (default: true).")]
        [MCPParam("saveScenes", Type = "boolean", Description = "run: save unsaved scene and Prefab Mode changes first (default: false, the run is refused with dirtyScenes).")]
        [MCPParam("discardSceneChanges", Type = "boolean", Description = "run: drop unsaved scene and Prefab Mode changes first, untitled scenes included (default: false). Not undoable.")]
        [MCPParam("runId", Description = "status: only report if the retained record is this run (otherwise status:'no_run').")]
        [MCPParam("ensureFresh", Type = "boolean", Description = "run: refuse with STALE_ASSEMBLIES (retryable, tests NOT run) while scripts changed after their last compile; re-send once manage_editor get_state shows ready and sourceFresh:true. Without it, staleSources flags a run that may have used old code.")]
        internal static object RunTests(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action", "list").Trim().ToLowerInvariant();
            var spec = FilterSpec.From(args);
            if (spec.Error != null) return ToolError.InvalidArgs(spec.Error);
            switch (action)
            {
                case "list": return ListAsync(args, spec);
                // Tests must exercise the code on disk: warn (or with ensureFresh
                // refuse) when script sources are not all compiled and loaded.
                case "run":
                    var invocation = new Dictionary<string, object>();
                    return SourceFreshness.Guard(args, () => RunAsync(args, spec, invocation), invocation);
                case "status": return Status(args);
                case "cancel": return Cancel();
                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}. Use list, run, status or cancel.");
            }
        }

        // ─── list ────────────────────────────────────────────────

        private static async Task<object> ListAsync(Dictionary<string, object> args, FilterSpec spec)
        {
            var mode = ParseMode(args);

            var root = await RetrieveTestListAsync(mode);
            if (root == null)
                return ToolError.Make(ToolErrorCodes.Timeout, $"The Test Framework did not return the {ModeName(mode)} test tree within {ListTimeoutSeconds}s.",
                    "Retry once scripts have finished compiling (manage_editor / get_console).", retryable: true);

            var leaves = new List<LeafInfo>();
            CollectLeaves(root, null, leaves, spec, includeExplicit: true);
            var missing = spec.UnmatchedError(leaves) ?? spec.UnmatchedExclusionError(ModeName(mode));
            if (missing != null) return missing;

            var tests = leaves.Select(l => (object)new Dictionary<string, object>
            {
                { "fullName", l.FullName },
                { "name", l.Name },
                { "class", l.ClassName },
                { "assembly", l.Assembly },
                { "categories", l.Categories.Cast<object>().ToList() },
                { "isExplicit", l.IsExplicit }
            }).ToList();

            var result = new Dictionary<string, object>
            {
                { "mode", ModeName(mode) },
                { "count", tests.Count },
                { "tests", tests }
            };
            // Only a complete, unfiltered list may replace the domain snapshot.
            if (!spec.HasExactNames && !spec.HasExclusions && string.IsNullOrEmpty(spec.Filter))
                TestInventoryResources.Publish(mode == TestMode.PlayMode ? "playmode" : "editmode", tests);
            spec.Describe(result);
            return result;
        }

        // ─── run ─────────────────────────────────────────────────

        private static async Task<object> RunAsync(Dictionary<string, object> args, FilterSpec spec, Dictionary<string, object> invocation)
        {
            var mode = ParseMode(args);
            var isPlay = mode == TestMode.PlayMode;
            var includeExplicit = ToolRegistry.GetBool(args, "includeExplicit");
            var failuresOnly = ToolRegistry.GetBool(args, "failuresOnly", true);
            var timeoutSeconds = Math.Max(5, ToolRegistry.GetInt(args, "timeoutSeconds", DefaultTimeoutSeconds));
            var wait = ToolRegistry.GetBool(args, "wait", !isPlay);
            string playNote = null;
            if (isPlay && wait)
            {
                wait = false;
                playNote = "wait was forced to false: a play-mode run reloads the scripting domain, which drops this connection. Reconnect if needed, then poll run_tests {action:'status', runId}.";
            }

            var busy = RunPreflightError();
            if (busy != null) return busy;

            var root = await RetrieveTestListAsync(mode);
            // Discovery yields the main thread. Another request may now own the runner.
            busy = RunPreflightError();
            if (busy != null) return busy;
            if (root == null)
                return ToolError.Make(ToolErrorCodes.Timeout, $"The Test Framework did not return the {ModeName(mode)} test tree within {ListTimeoutSeconds}s.",
                    "Retry once scripts have finished compiling.", retryable: true);

            var leaves = new List<LeafInfo>();
            CollectLeaves(root, null, leaves, spec, includeExplicit);
            spec.SkipOwnTests(leaves);
            var missing = spec.UnmatchedError(leaves) ?? spec.UnmatchedExclusionError(ModeName(mode));
            if (missing != null) return missing;
            var ambiguous = spec.UnsafeSelectionError(leaves);
            if (ambiguous != null) return ambiguous;
            TestRunRecorder.RunnerCallbacks.ClearAbandonedRun();
            var names = leaves.Select(l => l.FullName).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).ToArray();

            var runId = "run_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            var now = DateTime.UtcNow.ToString("o");

            if (names.Length == 0)
            {
                var empty = new Dictionary<string, object>(invocation)
                {
                    { "runId", runId },
                    { "status", "completed" },
                    { "mode", ModeName(mode) },
                    { "summary", Summary(0, 0, 0, 0, 0) },
                    { "results", new List<object>() },
                    { "durationMs", 0L },
                    { "startedAt", now },
                    { "finishedAt", now },
                    { "note", spec.ExcludedCount > 0
                        ? $"All {spec.ExcludedCount} matching test(s) were excluded by excludeNames/excludeCategories; nothing ran."
                        : "No tests matched; nothing ran. run_tests {action:'list'} shows what exists." }
                };
                spec.Describe(empty);
                StatusFileStore.Write(TestRunRecorder.StatusFile, empty);
                return empty;
            }

            // Before anything is recorded: the Test Framework would open the modal save prompt, and answering it
            // with Cancel leaves a run that never reports.
            string sceneNote = null;
            var scenes = await UnsavedScenes.ResolveForTestRun(args, text => sceneNote = text, RunPreflightError);
            if (scenes != null)
                return scenes;

            // That may have yielded the main thread too.
            busy = RunPreflightError();
            if (busy != null)
                return busy;

            var muteAudio = ToolRegistry.GetBool(args, "muteAudio");
            // The master mute as Acquire below captures it: ClearAbandonedRun has already restored
            // an abandoned run's mute, and nothing yields the main thread between here and Acquire.
            var audio = TestRunAudioMute.StartReceipt(muteAudio, TestRunRecorder.Audio.Muted);
            var request = new Dictionary<string, object>(invocation)
            {
                { "runId", runId },
                { "mode", ModeName(mode) },
                { "includeExplicit", includeExplicit },
                { "muteAudio", muteAudio },
                { "audio", audio },
                { "wait", wait },
                { "requestedAt", now }
            };
            // The Test Framework's callbacks run outside this call's async flow: they credit their
            // progress to this request id, which keeps a waiting run_tests call from reading as a stall.
            if (wait && McpCancellation.CurrentRequestId != null) request["requestId"] = McpCancellation.CurrentRequestId;
            spec.Describe(request);
            StatusFileStore.Write(TestRunRecorder.RequestFile, request);

            var queued = new Dictionary<string, object>(invocation)
            {
                { "runId", runId },
                { "status", "queued" },
                { "mode", ModeName(mode) },
                { "total", leaves.Count },
                { "audio", audio },
                { "requestedAt", now },
                { "startedAt", now }
            };
            spec.Describe(queued);
            StatusFileStore.Write(TestRunRecorder.StatusFile, queued);

            var waiter = wait ? TestRunRecorder.WaitFor(runId) : null;
            try
            {
                var filters = spec.ExecutionFilters(mode, leaves, names);
                if (muteAudio) TestRunRecorder.Audio.Acquire(runId);
                // Keep the job guid: TestRunnerApi.CancelTestRun(guid) is the
                // only cancel API in Test Framework 1.3+ (CancelAllTestRuns
                // never shipped). SessionState survives the play-mode reload.
                var guid = TestRunRecorder.Api.Execute(new ExecutionSettings(filters));
                TestRunCancel.RememberGuid(runId, guid);
            }
            catch (Exception ex)
            {
                TestRunRecorder.Audio.Release(runId);
                TestRunRecorder.ForgetWaiter(runId);
                StatusFileStore.Delete(TestRunRecorder.RequestFile);
                StatusFileStore.Write(TestRunRecorder.StatusFile, new Dictionary<string, object>
                {
                    { "runId", runId },
                    { "status", "completed" },
                    { "mode", ModeName(mode) },
                    { "error", $"Failed to start the run: {ex.Message}" },
                    { "summary", Summary(0, 0, 0, 0, 0) },
                    { "results", new List<object>() },
                    { "audio", TestRunAudioMute.EndReceipt(audio, null, 0, TestRunRecorder.Audio.Muted) },
                    { "finishedAt", DateTime.UtcNow.ToString("o") }
                });
                return ToolError.Make(ToolErrorCodes.ToolError, $"Failed to start tests: {ex.Message}", retryable: false);
            }

            if (!wait)
            {
                var started = new Dictionary<string, object>
                {
                    { "runId", runId },
                    { "status", "queued" },
                    { "mode", ModeName(mode) },
                    { "total", leaves.Count },
                    { "audio", audio },
                    { "note", $"Run queued. Poll run_tests {{action:'status', runId:'{runId}'}} until status is completed." + (playNote != null ? " " + playNote : "") }
                };
                spec.Describe(started);
                return WithSceneNote(started, sceneNote);
            }

            // Tests run in the Test Framework's update loop, and one long test (or a fixture's plain tests,
            // which share one update) holds the main thread without a fresh progress report: named as known
            // work, the waiting call is never read as a stall and turned into a job.
            using (LongOperations.Scope("run_tests"))
            {
                var result = await WaitForRunAsync(waiter, runId, mode, leaves.Count, timeoutSeconds, failuresOnly);
                // A canceled wait or timeout can return before the recorder has written the final selection.
                if (result is Dictionary<string, object> response) spec.Describe(response);
                return WithSceneNote(result, sceneNote);
            }
        }

        private static Dictionary<string, object> RunPreflightError()
        {
            McpCancellation.ThrowIfCancellationRequested();
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return ToolError.Make(ToolErrorCodes.EditorBusy, "The editor is in play mode; tests cannot be started now.",
                    "Exit play mode (manage_editor) and retry.", retryable: true);
            return ActiveRunError();
        }

        private static object WithSceneNote(object result, string sceneNote)
        {
            if (sceneNote != null && result is Dictionary<string, object> dict)
                dict["sceneNote"] = sceneNote;

            return result;
        }

        private static async Task<object> WaitForRunAsync(Task<Dictionary<string, object>> waiter, string runId, TestMode mode, int total, int timeoutSeconds, bool failuresOnly)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!waiter.IsCompleted)
            {
                if (McpCancellation.IsCancellationRequested)
                {
                    TestRunRecorder.ForgetWaiter(runId);
                    return new Dictionary<string, object>
                    {
                        { "runId", runId },
                        { "status", "running" },
                        { "mode", ModeName(mode) },
                        { "total", total },
                        { "note", "The wait was canceled; the run itself continues. Poll run_tests {action:'status'} or {action:'cancel'} it." }
                    };
                }
                if (DateTime.UtcNow >= deadline)
                {
                    TestRunRecorder.ForgetWaiter(runId);
                    var progress = StatusFileStore.Read(TestRunRecorder.StatusFile);
                    var timedOut = new Dictionary<string, object>
                    {
                        { "runId", runId },
                        { "status", "timeout" },
                        { "mode", ModeName(mode) },
                        { "total", total },
                        { "note", $"Still running after {timeoutSeconds}s; the run continues. Poll run_tests {{action:'status', runId:'{runId}'}}." }
                    };
                    if (progress != null && Field(progress, "runId") == runId)
                    {
                        foreach (var k in new[] { "done", "passed", "failed", "skipped", "inconclusive", "lastTest" })
                            if (progress.TryGetValue(k, out var v)) timedOut[k] = v;
                    }
                    return timedOut;
                }
                await Task.Delay(250);
            }

            var record = await waiter;
            return Shape(record, failuresOnly);
        }

        // ─── status (main-thread-free: no Unity API here) ────────

        private static object Status(Dictionary<string, object> args)
        {
            var file = StatusFileStore.Read(TestRunRecorder.StatusFile);
            if (file == null)
                return new Dictionary<string, object>
                {
                    { "status", "no_run" },
                    { "note", "No test run has been recorded in this editor session." }
                };

            var wanted = ToolRegistry.GetString(args, "runId");
            var have = Field(file, "runId");
            if (!string.IsNullOrEmpty(wanted) && !string.Equals(wanted, have, StringComparison.Ordinal))
                return new Dictionary<string, object>
                {
                    { "status", "no_run" },
                    { "runId", wanted },
                    { "note", $"No record of run '{wanted}'; the retained record is '{have}' (kept until the next run or editor restart)." }
                };

            var status = Field(file, "status");
            if (status == "queued" || status == "running")
            {
                if (file.TryGetValue("startedAt", out var raw) &&
                    DateTime.TryParse(raw?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var startedAt))
                    file["elapsedMs"] = (long)Math.Max(0, (DateTime.UtcNow - startedAt.ToUniversalTime()).TotalMilliseconds);
                file["note"] = "Keep polling; results appear when status is completed.";
            }

            return Shape(file, ToolRegistry.GetBool(args, "failuresOnly", true));
        }

        // ─── cancel ──────────────────────────────────────────────

        private static object Cancel()
        {
            var file = StatusFileStore.Read(TestRunRecorder.StatusFile);
            var status = Field(file, "status");
            var runId = Field(file, "runId");
            var guid = TestRunCancel.GuidFor(runId);

            var plan = TestRunCancel.Plan(typeof(TestRunnerApi), guid);
            if (plan.Method == null)
                return ToolError.NotSupported(
                    "This Unity Test Framework version exposes no cancel API (TestRunnerApi.CancelTestRun(guid), com.unity.test-framework 1.3+).",
                    "Stop the run from the Test Runner window, or exit play mode via manage_editor for a play-mode run.");

            if (status != "queued" && status != "running")
                return new Dictionary<string, object>
                {
                    { "status", status ?? "no_run" },
                    { "canceled", false },
                    { "note", "No test run is in progress." }
                };

            if (plan.NeedsGuid && string.IsNullOrEmpty(guid))
                return ToolError.Make(ToolErrorCodes.ToolError,
                    $"Run {runId ?? "?"} was not started by run_tests in this editor session, so its Test Framework job id is unknown and it cannot be canceled from here.",
                    "Stop it from the Test Runner window.", retryable: false);

            object returned;
            try
            {
                returned = plan.Method.Invoke(null, plan.NeedsGuid ? new object[] { guid } : null);
            }
            catch (TargetInvocationException tie)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"{plan.Method.Name} threw: {tie.InnerException?.Message ?? tie.Message}", retryable: false);
            }
            if (returned is bool accepted && !accepted)
                return new Dictionary<string, object>
                {
                    { "runId", runId ?? "" },
                    { "status", status },
                    { "canceled", false },
                    { "note", "The Test Framework refused to cancel the run (it is not running any more, is already canceling, or its job is unknown). Poll run_tests {action:'status'}." }
                };

            var canceledAt = DateTime.UtcNow.ToString("o");
            TestRunRecorder.RunnerCallbacks.CancellationAccepted(runId, canceledAt);

            var payload = new Dictionary<string, object>
            {
                { "runId", runId ?? "" },
                { "status", "canceled" },
                { "canceledAt", canceledAt },
                { "via", plan.Method.Name },
                { "note", "Cancellation requested; the Test Framework marks the current test Canceled and the rest NotRun (it may take a few frames to wind down). status shows the partial results and, once the run stops, the final audio values." }
            };
            // The start receipt only: the mute is released when the framework stops, after this answer.
            if (file != null && file.TryGetValue("audio", out var audio) && audio != null) payload["audio"] = audio;
            TestRunRecorder.CompleteAllWaiters(payload);

            return new Dictionary<string, object>(payload) { ["canceled"] = true };
        }

        // ─── helpers ─────────────────────────────────────────────

        internal sealed class LeafInfo
        {
            public string FullName;
            public string Name;
            public string ClassName;
            public string Assembly;
            public List<string> Categories = new List<string>();
            /// <summary>Full names of the suites above the leaf inside its assembly (namespaces, fixture, parameterized test), outermost first.</summary>
            public List<string> Suites = new List<string>();
            public bool IsExplicit;
        }

        internal sealed class FilterSpec
        {
            internal const int MaxExcludedListed = 100;
            private static readonly System.Text.RegularExpressions.Regex GeneratedSuffix =
                new System.Text.RegularExpressions.Regex(@" GeneratedTestCase\d+(?=\)?\z)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

            private HashSet<string> exactNames;
            private HashSet<string> excludeNames;
            private HashSet<string> excludeCategories;
            private readonly HashSet<string> matchedExcludeNames = new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> matchedExcludeCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly List<LeafInfo> excludedLeaves = new List<LeafInfo>();
            private readonly Dictionary<string, HashSet<string>> nonSelectable = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            public bool HasExactNames => exactNames != null;
            public bool HasExclusions => excludeNames != null || excludeCategories != null;
            /// <summary>The walk must reach every leaf (explicit ones too) so that names can be checked against the whole tree.</summary>
            public bool VisitsWholeTree => HasExactNames || HasExclusions;
            /// <summary>Run one filter per assembly, so a full name cannot select a same-named test of another assembly.</summary>
            public bool IsolatesLeaves => HasExactNames || HasExclusions || skipOwnAssembly;
            /// <summary>Leaves the selection would have run but an exclusion left out.</summary>
            public int ExcludedCount => excludedLeaves.Count;

            public void RecordNonSelectable(string assembly, string fullName)
            {
                if (exactNames == null || !exactNames.Contains(fullName)) return;
                assembly = assembly ?? "";
                if (!nonSelectable.TryGetValue(assembly, out var names))
                    nonSelectable[assembly] = names = new HashSet<string>(StringComparer.Ordinal);
                names.Add(fullName);
            }

            /// <summary>
            /// Whether an exclusion leaves this leaf out: its full name or the full name of a suite above it is in
            /// excludeNames, or one of its categories is in excludeCategories. Every matching entry is marked as used,
            /// so call it for every leaf of the mode's tree, selected or not.
            /// </summary>
            public bool Excludes(LeafInfo leaf)
            {
                var excluded = false;
                if (excludeNames != null)
                {
                    if (leaf.FullName != null && excludeNames.Contains(leaf.FullName)) { matchedExcludeNames.Add(leaf.FullName); excluded = true; }
                    foreach (var suite in leaf.Suites)
                        if (suite != null && excludeNames.Contains(suite)) { matchedExcludeNames.Add(suite); excluded = true; }
                }
                if (excludeCategories != null)
                    foreach (var category in leaf.Categories)
                        if (category != null && excludeCategories.Contains(category)) { matchedExcludeCategories.Add(category); excluded = true; }
                return excluded;
            }

            /// <summary>Remember a leaf the selection matched but an exclusion left out (reported in excluded, checked by UnsafeSelectionError).</summary>
            public void RecordExcluded(LeafInfo leaf) => excludedLeaves.Add(leaf);

            /// <summary>Sorts one leaf of the mode's tree: added to <paramref name="into"/>, recorded as excluded, or neither.</summary>
            public void Select(LeafInfo leaf, bool eligible, List<LeafInfo> into)
            {
                var excluded = Excludes(leaf);
                if (eligible && Matches(leaf))
                {
                    if (excluded) RecordExcluded(leaf);
                    else into.Add(leaf);
                }
                else RecordNonSelectable(leaf.Assembly, leaf.FullName);
            }

            /// <summary>excludeNames / excludeCategories entries that matched no test of the mode's tree (INVALID_ARGS), else null.</summary>
            public object UnmatchedExclusionError(string mode)
            {
                if (!HasExclusions) return null;
                var names = excludeNames?.Where(n => !matchedExcludeNames.Contains(n)).ToArray() ?? new string[0];
                var categories = excludeCategories?.Where(c => !matchedExcludeCategories.Contains(c)).ToArray() ?? new string[0];
                if (names.Length == 0 && categories.Length == 0) return null;
                var extra = new Dictionary<string, object>();
                if (names.Length > 0) extra["unmatchedExcludeNames"] = names;
                if (categories.Length > 0) extra["unmatchedExcludeCategories"] = categories;
                return ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"Some excludeNames/excludeCategories entries match no test of the {mode} test tree. No tests were started.",
                    "excludeNames takes full names of tests or of suites above them (fixture, parameterized test, namespace), case-sensitive; excludeCategories takes exact category names. Check them with list in the same mode.", false,
                    extra);
            }

            /// <summary>A full name without the " GeneratedTestCaseN" suffix the Test Framework adds to tell duplicates apart.</summary>
            internal static string BaseName(string fullName) =>
                string.IsNullOrEmpty(fullName) ? fullName ?? "" : GeneratedSuffix.Replace(fullName, "");

            public object UnsafeSelectionError(List<LeafInfo> leaves)
            {
                if (!IsolatesLeaves) return null;
                // The run names only the kept leaves, and a name selects every test of that name and everything below a
                // suite of that name. So a kept leaf must not share its name with an excluded leaf of its assembly
                // (duplicates differ only by a generated suffix) or with a suite above one (a parameterized test whose
                // case was left out, next to a plain overload of the same method).
                var excludedNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var excluded in excludedLeaves)
                {
                    var assembly = excluded.Assembly ?? "";
                    if (!excludedNames.TryGetValue(assembly, out var taken))
                        excludedNames[assembly] = taken = new HashSet<string>(StringComparer.Ordinal);
                    taken.Add(BaseName(excluded.FullName));
                    foreach (var suite in excluded.Suites)
                        if (!string.IsNullOrEmpty(suite)) taken.Add(BaseName(suite));
                }
                var unsafeNames = leaves.Where(l => string.IsNullOrEmpty(l.Assembly) || l.Assembly.StartsWith("!", StringComparison.Ordinal)
                    || (nonSelectable.TryGetValue(l.Assembly, out var names) && names.Contains(l.FullName))
                    || (excludedNames.TryGetValue(l.Assembly, out var taken) && taken.Contains(BaseName(l.FullName))))
                    .Select(l => l.FullName).Distinct(StringComparer.Ordinal).ToArray();
                return unsafeNames.Length == 0 ? null : ToolError.Make(ToolErrorCodes.InvalidArgs,
                    "Unity Test Framework cannot isolate the selected leaves by assembly and full name. No tests were started.",
                    "Check for a colliding suite or excluded test with the same full name, or an empty or leading-! assembly name.", false,
                    new Dictionary<string, object> { { "ambiguousNames", unsafeNames } });
            }
            public string Error { get; private set; }
            private bool skipOwnAssembly;
            private int skippedOwnTests;

            /// <summary>
            /// Without a filter, leaves out this package's own tests: they create and delete assets and scenes, so
            /// they belong into a disposable project and not into a run of the project's tests.
            /// </summary>
            public void SkipOwnTests(List<LeafInfo> leaves)
            {
                // Pin the execution filters even if discovery only saw explicit package tests.
                skipOwnAssembly = exactNames == null && string.IsNullOrEmpty(Filter);
                skippedOwnTests = skipOwnAssembly
                    ? leaves.RemoveAll(l => string.Equals(l.Assembly, OwnTestAssembly, StringComparison.OrdinalIgnoreCase))
                    : 0;
            }

            public string Filter = "";
            public string Type = "testName";

            public static FilterSpec From(Dictionary<string, object> args)
            {
                var spec = new FilterSpec
                {
                    Filter = ToolRegistry.GetString(args, "filter").Trim(),
                    Type = ToolRegistry.GetString(args, "filterType", "testName").Trim()
                };
                if (string.Equals(spec.Type, "assembly", StringComparison.OrdinalIgnoreCase)) spec.Type = "assembly";
                else if (string.Equals(spec.Type, "category", StringComparison.OrdinalIgnoreCase)) spec.Type = "category";
                else spec.Type = "testName";
                spec.exactNames = spec.ReadNames(args, "exactNames", StringComparer.Ordinal, "full test names", "full test name");
                spec.excludeNames = spec.ReadNames(args, "excludeNames", StringComparer.Ordinal, "full test or suite names", "full test or suite name");
                spec.excludeCategories = spec.ReadNames(args, "excludeCategories", StringComparer.OrdinalIgnoreCase, "category names", "category name");
                return spec;
            }

            /// <summary>A nonempty array of nonblank strings, or null when the key is absent; anything else sets Error.</summary>
            private HashSet<string> ReadNames(Dictionary<string, object> args, string key, StringComparer comparer, string plural, string singular)
            {
                if (!args.TryGetValue(key, out var raw)) return null;
                var set = new HashSet<string>(comparer);
                if (raw is System.Collections.IList items && items.Count > 0)
                {
                    foreach (var item in items)
                    {
                        if (item is string name && !string.IsNullOrWhiteSpace(name))
                            set.Add(name);
                        else
                            Error = Error ?? $"Every {key} entry must be a nonblank {singular}.";
                    }
                }
                else Error = Error ?? $"{key} must be a nonempty array of {plural}.";
                return set;
            }

            public object UnmatchedError(List<LeafInfo> leaves)
            {
                if (exactNames == null) return null;
                var missing = exactNames.Except(leaves.Select(l => l.FullName), StringComparer.Ordinal).ToArray();
                return missing.Length == 0 ? null : ToolError.Make(ToolErrorCodes.InvalidArgs,
                    "Some exactNames did not match eligible tests. No tests were started.",
                    "Check names with list in the requested mode, filter and includeExplicit settings.", false,
                    new Dictionary<string, object> { { "unmatchedNames", missing } });
            }

            public Filter[] ExecutionFilters(TestMode mode, List<LeafInfo> leaves, string[] names)
            {
                if (!IsolatesLeaves) return new[] { new Filter { testMode = mode, testNames = names } };
                // Only the kept leaves are named; UnsafeSelectionError refuses what that cannot isolate. Excluded leaves
                // are not negated ("!name"): a negation never matches a test explicitly, so the Test Framework would
                // skip the kept [Explicit] tests and fixtures of that assembly under includeExplicit.
                return leaves.GroupBy(l => l.Assembly).Select(group =>
                {
                    var filter = new Filter { testMode = mode, assemblyNames = new[] { group.Key } };
                    var selected = group.Select(l => l.FullName).Distinct(StringComparer.Ordinal).ToArray();
                    // Unity interprets a leading ! as exclusion, even in testNames.
                    if (selected.Any(n => n.StartsWith("!", StringComparison.Ordinal)))
                        filter.groupNames = selected.Select(n => @"\A" + System.Text.RegularExpressions.Regex.Escape(n) + @"\z").ToArray();
                    else filter.testNames = selected;
                    return filter;
                }).ToArray();
            }

            public bool Matches(LeafInfo leaf)
            {
                if (exactNames != null && !exactNames.Contains(leaf.FullName)) return false;
                if (string.IsNullOrEmpty(Filter)) return true;
                switch (Type)
                {
                    case "assembly":
                        return leaf.Assembly != null && leaf.Assembly.IndexOf(Filter, StringComparison.OrdinalIgnoreCase) >= 0;
                    case "category":
                        return leaf.Categories.Any(c => string.Equals(c, Filter, StringComparison.OrdinalIgnoreCase));
                    default:
                        return leaf.FullName != null && leaf.FullName.IndexOf(Filter, StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }

            public void Describe(Dictionary<string, object> into)
            {
                if (skippedOwnTests > 0)
                    into["skippedOwnTests"] = skippedOwnTests;

                if (exactNames != null) into["exactNames"] = exactNames.ToArray();
                if (excludeNames != null) into["excludeNames"] = excludeNames.ToArray();
                if (excludeCategories != null) into["excludeCategories"] = excludeCategories.ToArray();
                if (HasExclusions) into["excluded"] = ExcludedReport();
                if (string.IsNullOrEmpty(Filter)) return;
                into["filter"] = Filter;
                into["filterType"] = Type;
            }

            /// <summary>{count, tests: the first MaxExcludedListed full names in tree order, testsOmitted when more}.</summary>
            public Dictionary<string, object> ExcludedReport()
            {
                var report = new Dictionary<string, object>
                {
                    { "count", excludedLeaves.Count },
                    { "tests", excludedLeaves.Take(MaxExcludedListed).Select(l => l.FullName ?? "").ToArray() }
                };
                if (excludedLeaves.Count > MaxExcludedListed) report["testsOmitted"] = excludedLeaves.Count - MaxExcludedListed;
                return report;
            }
        }

        private static TestMode ParseMode(Dictionary<string, object> args)
        {
            var mode = ToolRegistry.GetString(args, "mode", "edit").Trim().ToLowerInvariant();
            return mode == "play" || mode == "playmode" ? TestMode.PlayMode : TestMode.EditMode;
        }

        private static string ModeName(TestMode mode) => mode == TestMode.PlayMode ? "play" : "edit";

        /// <summary>RetrieveTestList calls back on a later editor tick; null when it never does.</summary>
        private static async Task<ITestAdaptor> RetrieveTestListAsync(TestMode mode)
        {
            var tcs = new TaskCompletionSource<ITestAdaptor>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                TestRunRecorder.Api.RetrieveTestList(mode, root => tcs.TrySetResult(root));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"RetrieveTestList failed: {ex.Message}", ex);
            }

            var deadline = DateTime.UtcNow.AddSeconds(ListTimeoutSeconds);
            while (!tcs.Task.IsCompleted)
            {
                if (DateTime.UtcNow >= deadline) return null;
                McpCancellation.ThrowIfCancellationRequested();
                await Task.Delay(100);
            }
            return await tcs.Task;
        }

        /// <summary>
        /// Flatten the test tree into leaves. [Explicit] is honored at every
        /// node (a class-level [Explicit] is not always propagated to leaf
        /// RunState); the assembly is the nearest IsTestAssembly ancestor,
        /// which avoids touching ITypeInfo (an NUnit type) from this assembly.
        /// With exactNames or exclusions the walk also visits explicit subtrees,
        /// so a name is checked against the whole tree of the mode.
        /// </summary>
        private static void CollectLeaves(ITestAdaptor node, string assembly, List<LeafInfo> into, FilterSpec spec, bool includeExplicit, bool parentExplicit = false, List<string> suites = null)
        {
            if (node == null) return;

            var isExplicit = parentExplicit || string.Equals(node.RunState.ToString(), "Explicit", StringComparison.Ordinal);
            if (isExplicit && !includeExplicit && !spec.VisitsWholeTree) return;

            if (node.IsTestAssembly)
            {
                assembly = node.Name ?? "";
                if (assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) assembly = assembly.Substring(0, assembly.Length - 4);
            }

            if (!node.IsSuite && !node.HasChildren)
            {
                var leaf = new LeafInfo
                {
                    FullName = node.FullName ?? "",
                    Name = node.Name ?? "",
                    ClassName = ClassOf(node.FullName, node.Name),
                    Assembly = assembly ?? "",
                    IsExplicit = isExplicit
                };
                if (suites != null) leaf.Suites.AddRange(suites);
                var categories = node.Categories;
                if (categories != null) leaf.Categories.AddRange(categories.Where(c => !string.IsNullOrEmpty(c)));
                spec.Select(leaf, includeExplicit || !isExplicit, into);
                return;
            }

            spec.RecordNonSelectable(assembly, node.FullName);
            if (node.IsTestAssembly) spec.RecordNonSelectable(assembly, node.Name);
            // Suites inside an assembly (namespaces, fixtures, parameterized tests) are what excludeNames can name.
            var childSuites = suites;
            if (assembly != null && !node.IsTestAssembly && !string.IsNullOrEmpty(node.FullName))
                childSuites = new List<string>(suites ?? Enumerable.Empty<string>()) { node.FullName };
            var children = node.Children;
            if (children == null) return;
            foreach (var child in children) CollectLeaves(child, assembly, into, spec, includeExplicit, isExplicit, childSuites);
        }

        private static string ClassOf(string fullName, string name)
        {
            if (string.IsNullOrEmpty(fullName)) return "";
            if (!string.IsNullOrEmpty(name) && fullName.Length > name.Length + 1 && fullName.EndsWith("." + name, StringComparison.Ordinal))
                return fullName.Substring(0, fullName.Length - name.Length - 1);
            var paren = fullName.IndexOf('(');
            var head = paren >= 0 ? fullName.Substring(0, paren) : fullName;
            var dot = head.LastIndexOf('.');
            return dot > 0 ? head.Substring(0, dot) : "";
        }

        /// <summary>
        /// Trust a `queued`/`running` record only while the Test Framework
        /// agrees (TestRunnerApi.IsRunActive, 1.3+) or the record is fresh:
        /// a run aborted by a compile error never gets its RunFinished.
        /// </summary>
        private static Dictionary<string, object> ActiveRunError()
        {
            var current = StatusFileStore.Read(TestRunRecorder.StatusFile);
            var status = Field(current, "status");
            // Accepted cancellation can return before the framework drains the old callbacks.
            // Keep its run identity intact until the runner actually stops.
            if ((status == "queued" || status == "running" || status == "canceled") && RunLooksActive(current))
                return ToolError.Make(ToolErrorCodes.EditorBusy,
                    $"A test run is already {status} (runId {Field(current, "runId")}).",
                    "Poll run_tests {action:'status'} until it completes, or {action:'cancel'} it.", retryable: true,
                    extra: new Dictionary<string, object> { { "runId", Field(current, "runId") ?? "" } });
            return null;
        }

        private static bool RunLooksActive(Dictionary<string, object> record)
        {
            var active = FrameworkRunActive();
            if (Field(record, "status") == "canceled") return active ?? false;
            return active != false || IsRecent(record, RecentRequestSeconds);
        }

        private static readonly MethodInfo IsRunActive = typeof(TestRunnerApi).GetMethod("IsRunActive",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);

        internal static bool? FrameworkRunActive()
        {
            try { return IsRunActive?.Invoke(null, null) as bool?; }
            catch { return null; }
        }


        private static bool IsRecent(Dictionary<string, object> record, int seconds)
        {
            var raw = Field(record, "requestedAt") ?? Field(record, "startedAt");
            return raw != null &&
                   DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) &&
                   (DateTime.UtcNow - at.ToUniversalTime()).TotalSeconds < seconds;
        }

        private static Dictionary<string, object> Summary(int total, int passed, int failed, int skipped, int inconclusive) =>
            new Dictionary<string, object>
            {
                { "total", total },
                { "passed", passed },
                { "failed", failed },
                { "skipped", skipped },
                { "inconclusive", inconclusive }
            };

        /// <summary>Pure: optionally collapse Passed entries to passedCount.</summary>
        private static Dictionary<string, object> Shape(Dictionary<string, object> record, bool failuresOnly)
        {
            var d = new Dictionary<string, object>(record);
            if (!failuresOnly || !d.TryGetValue("results", out var raw) || !(raw is List<object> results)) return d;

            var kept = new List<object>();
            var passed = 0;
            foreach (var r in results)
            {
                if (r is Dictionary<string, object> t && t.TryGetValue("status", out var s) &&
                    string.Equals(s?.ToString(), "Passed", StringComparison.OrdinalIgnoreCase))
                    passed++;
                else
                    kept.Add(r);
            }
            d["results"] = kept;
            d["passedCount"] = passed;
            d["failuresOnly"] = true;
            return d;
        }

        private static string Field(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v != null ? v.ToString() : null;
    }
    /// <summary>Picks the Test Framework cancel API and remembers run → job guid.</summary>
    internal static class TestRunCancel
    {
        internal const string GuidKey = "UnityMCP.TestRun.Guid";

        internal struct CancelPlan
        {
            public MethodInfo Method;
            public bool NeedsGuid;
        }

        /// <summary>
        /// Prefers the per-run TestRunnerApi.CancelTestRun(string guid) (1.3+),
        /// falls back to a parameterless CancelAllTestRuns() if a version has
        /// one; Method is null when neither exists.
        /// </summary>
        public static CancelPlan Plan(Type api, string guid)
        {
            var byGuid = api?.GetMethod("CancelTestRun", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
            if (byGuid != null) return new CancelPlan { Method = byGuid, NeedsGuid = true };
            var all = api?.GetMethod("CancelAllTestRuns", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            return new CancelPlan { Method = all, NeedsGuid = false };
        }

        public static void RememberGuid(string runId, string guid)
        {
            if (string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(guid)) return;
            try { SessionState.SetString(GuidKey, runId + "|" + guid); } catch { }
        }

        public static string GuidFor(string runId)
        {
            if (string.IsNullOrEmpty(runId)) return null;
            string raw;
            try { raw = SessionState.GetString(GuidKey, ""); } catch { return null; }
            var bar = raw.IndexOf('|');
            if (bar <= 0) return null;
            return string.Equals(raw.Substring(0, bar), runId, StringComparison.Ordinal) ? raw.Substring(bar + 1) : null;
        }
    }
}

#endif
