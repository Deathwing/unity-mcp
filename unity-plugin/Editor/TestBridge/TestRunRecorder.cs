// TestRunRecorder — the ICallbacks sink that turns Unity Test Framework runs
// into the `test_status` StatusFileStore record run_tests reports from.
//
// Registered from a static constructor under [InitializeOnLoad] because that
// is the one registration that survives the domain reload a play-mode run
// causes: UTF's callback holder is not serialized, so after the reload it
// delivers the resumed run's TestFinished/RunFinished to whatever registered
// on load. State is therefore file-backed (a callback arriving in a fresh
// domain re-reads the record) and the final results are rebuilt from the
// authoritative result tree, never from the in-memory accumulator alone.
// Nothing here throws: a callback that fails is logged and ignored.

#if UNITY_EDITOR && UNITY_MCP_HAS_TESTFRAMEWORK

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;

using UnityEngine;

namespace UnityMCP
{
    internal sealed class TestRunAudioMute
    {
        private readonly Func<bool> _getMute;
        private readonly Action<bool> _setMute;
        private string _owner;
        private bool _previous;

        internal TestRunAudioMute(Func<bool> getMute, Action<bool> setMute)
        {
            _getMute = getMute;
            _setMute = setMute;
        }

        /// <summary>Mutes for <paramref name="runId"/>; returns the master mute captured before it.</summary>
        internal bool Acquire(string runId)
        {
            if (_owner == runId) return _previous;
            if (_owner != null) throw new InvalidOperationException("Another test run owns the Editor audio mute.");
            _previous = _getMute();
            _owner = runId;
            if (!_previous) _setMute(true);
            return _previous;
        }

        internal void Release(string runId)
        {
            if (runId == null || _owner != runId) return;
            if (!_previous && _getMute()) _setMute(false);
            _owner = null;
        }

        internal string Owner => _owner;
        internal bool Muted => _getMute();
        internal bool ManuallyUnmuted => _owner != null && !_getMute();
        internal void Restore() => Release(_owner);

        /// <summary>The audio block a run starts with: {requested, previous, applied}.</summary>
        internal static Dictionary<string, object> StartReceipt(bool requested, bool previous) =>
            new Dictionary<string, object>
            {
                { "requested", requested },
                { "previous", previous },
                { "applied", requested && !previous }
            };

        /// <summary>
        /// The audio block of a finished run: the start receipt plus after (the mute now), restored (after equals
        /// previous; only when the run applied the mute), releasedForReloads (when any) and, for a requested mute with
        /// a known observation, mutedDuringRun: observed on throughout and never lifted for a domain reload.
        /// </summary>
        internal static Dictionary<string, object> EndReceipt(Dictionary<string, object> start, bool? mutedThroughout, int releasedForReloads, bool after)
        {
            var receipt = start != null ? new Dictionary<string, object>(start) : new Dictionary<string, object>();
            var requested = Flag(receipt, "requested");
            if (requested && mutedThroughout.HasValue) receipt["mutedDuringRun"] = mutedThroughout.Value && releasedForReloads == 0;
            if (releasedForReloads > 0) receipt["releasedForReloads"] = releasedForReloads;
            if (Flag(receipt, "applied")) receipt["restored"] = after == Flag(receipt, "previous");
            receipt["after"] = after;
            return receipt;
        }

        private static bool Flag(Dictionary<string, object> d, string key) => d.TryGetValue(key, out var v) && v is bool b && b;
    }

    [InitializeOnLoad]
    internal static class TestRunRecorder
    {
        internal const string StatusFile = "test_status";
        internal const string RequestFile = "test_request";
        private const int MaxTextLength = 2048;
        private const int ProgressWriteEvery = 10;

        private static readonly object s_Lock = new object();

        private static readonly Dictionary<string, TaskCompletionSource<Dictionary<string, object>>> s_Waiters =
            new Dictionary<string, TaskCompletionSource<Dictionary<string, object>>>(StringComparer.Ordinal);
        private static TestRunnerApi s_Api;
        internal static readonly TestRunAudioMute Audio = new TestRunAudioMute(
            () => EditorUtility.audioMasterMute, value => EditorUtility.audioMasterMute = value);

        internal static readonly Callbacks RunnerCallbacks = new Callbacks(Audio, StatusFile, RequestFile);

        static TestRunRecorder()
        {
            AssemblyReloadEvents.beforeAssemblyReload += RunnerCallbacks.BeforeReload;
            EditorApplication.quitting += RunnerCallbacks.BeforeReload;
            RunnerCallbacks.ResumeCancellation();
            try
            {
                s_Api = CreateApi();
                s_Api.RegisterCallbacks(RunnerCallbacks);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] run_tests: could not register Test Framework callbacks: {ex.Message}");
            }
        }

        /// <summary>The shared TestRunnerApi instance (main thread only).</summary>
        internal static TestRunnerApi Api
        {
            get
            {
                if (s_Api == null) s_Api = CreateApi();
                return s_Api;
            }
        }

        private static TestRunnerApi CreateApi()
        {
            var api = ScriptableObject.CreateInstance<TestRunnerApi>();
            api.hideFlags = HideFlags.HideAndDontSave;
            return api;
        }

        /// <summary>
        /// A task RunFinished completes with the `completed` record of
        /// <paramref name="runId"/>. Lives in this domain only — a play-mode
        /// run's reload discards it, which is why run forces wait:false there.
        /// </summary>
        internal static Task<Dictionary<string, object>> WaitFor(string runId)
        {
            var tcs = new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (s_Lock) s_Waiters[runId] = tcs;
            return tcs.Task;
        }

        internal static void ForgetWaiter(string runId)
        {
            lock (s_Lock) s_Waiters.Remove(runId);
        }

        /// <summary>Complete every pending waiter with <paramref name="payload"/> (used by cancel).</summary>
        internal static void CompleteAllWaiters(Dictionary<string, object> payload)
        {
            List<TaskCompletionSource<Dictionary<string, object>>> pending;
            lock (s_Lock)
            {
                pending = new List<TaskCompletionSource<Dictionary<string, object>>>(s_Waiters.Values);
                s_Waiters.Clear();
            }
            foreach (var tcs in pending) tcs.TrySetResult(payload);
        }

        private static void CompleteWaiter(string runId, Dictionary<string, object> payload)
        {
            TaskCompletionSource<Dictionary<string, object>> tcs;
            lock (s_Lock)
            {
                if (!s_Waiters.TryGetValue(runId, out tcs)) return;
                s_Waiters.Remove(runId);
            }
            tcs.TrySetResult(payload);
        }

        internal static string Truncate(string s, int max = MaxTextLength)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
            return s.Substring(0, max) + "\n… (truncated)";
        }

        /// <summary>Leaf results of a result tree: {fullName, name, status, durationMs, message?, stackTrace?, output?}.</summary>
        internal static void CollectLeaves(ITestResultAdaptor r, List<object> into)
        {
            if (r == null) return;
            var test = r.Test;
            var isSuite = test != null && test.IsSuite;
            if (!isSuite && !r.HasChildren)
            {
                into.Add(Leaf(r));
                return;
            }
            var children = r.Children;
            if (children == null) return;
            foreach (var child in children) CollectLeaves(child, into);
        }

        private static Dictionary<string, object> Leaf(ITestResultAdaptor r)
        {
            var status = r.TestStatus.ToString();
            var d = new Dictionary<string, object>
            {
                { "fullName", r.Test?.FullName ?? r.FullName ?? "" },
                { "name", r.Test?.Name ?? r.Name ?? "" },
                { "status", status },
                { "durationMs", (long)(r.Duration * 1000.0) }
            };
            if (!string.IsNullOrEmpty(r.Message)) d["message"] = Truncate(r.Message);
            if (!string.IsNullOrEmpty(r.StackTrace)) d["stackTrace"] = Truncate(r.StackTrace);
            // Console output is only worth its bytes for tests that did not pass.
            if (!string.Equals(status, "Passed", StringComparison.Ordinal) && !string.IsNullOrEmpty(r.Output))
                d["output"] = Truncate(r.Output);
            return d;
        }

        internal sealed class Callbacks : IErrorCallbacks
        {
            private readonly TestRunAudioMute _audio;
            private readonly string _statusFile;
            private readonly string _requestFile;
            private string _runId;
            private string _canceling;

            internal Callbacks(TestRunAudioMute audio, string statusFile, string requestFile)
            {
                _audio = audio;
                _statusFile = statusFile;
                _requestFile = requestFile;
            }

            internal void BeforeReload()
            {
                var owner = _audio.Owner;
                var request = owner != null ? StatusFileStore.Read(_requestFile) : null;
                var ownsRequest = owner != null && Field(request, "runId") == owner;
                var manuallyUnmuted = _audio.ManuallyUnmuted;
                var mutedBefore = owner != null && _audio.Muted;
                _audio.Restore();
                if (ownsRequest)
                {
                    var changes = new Dictionary<string, object>();
                    if (manuallyUnmuted)
                    {
                        changes["muteAudio"] = false;
                        changes[InterruptedKey] = true;
                    }
                    // The package lifts its own mute for the reload (a crash must not leave the Editor muted)
                    // and re-applies it at the next test callback: the gap is reported, not hidden.
                    else if (mutedBefore && !_audio.Muted)
                        changes[ReloadsKey] = ToInt(request, ReloadsKey) + 1;
                    if (changes.Count > 0) StatusFileStore.Update(_requestFile, changes);
                }
                StopObservingCancellation();
            }

            private const string ReloadsKey = "audioReleasedForReloads";
            private const string InterruptedKey = "audioInterrupted";

            /// <summary>At a test start or finish: a run that owns the mute but finds it off was unmuted from outside.</summary>
            private void NoteAudio()
            {
                if (_interruptNoted || _runId == null || _audio.Owner != _runId || _audio.Muted) return;
                _interruptNoted = true;
                if (Field(StatusFileStore.Read(_requestFile), "runId") == _runId)
                    StatusFileStore.Update(_requestFile, new Dictionary<string, object> { { InterruptedKey, true } });
            }

            private bool _interruptNoted;

            /// <summary>
            /// Releases the run's mute and builds its final audio block from the start receipt (status or request) and
            /// the reload and interruption marks the request carries; null for a run that has no start receipt.
            /// </summary>
            private Dictionary<string, object> ReleaseAudio(string runId, Dictionary<string, object> status, Dictionary<string, object> request)
            {
                var ownRequest = runId != null && Field(request, "runId") == runId ? request : null;
                var mutedAtEnd = runId != null && _audio.Owner == runId && _audio.Muted;
                _audio.Release(runId);
                Dictionary<string, object> start = null;
                if (runId != null && Field(status, "runId") == runId && status.TryGetValue("audio", out var fromStatus))
                    start = fromStatus as Dictionary<string, object>;
                if (start == null && ownRequest != null && ownRequest.TryGetValue("audio", out var fromRequest))
                    start = fromRequest as Dictionary<string, object>;
                if (start == null) return null;
                // Already final (a cancellation finished first): keep it.
                if (start.ContainsKey("after")) return start;
                var interrupted = (ownRequest != null && ToolRegistry.GetBool(ownRequest, InterruptedKey)) || (_interruptNoted && _runId == runId);
                return TestRunAudioMute.EndReceipt(start, mutedAtEnd && !interrupted, ToInt(ownRequest, ReloadsKey), _audio.Muted);
            }

            internal void CancellationAccepted(string runId, string canceledAt)
            {
                StatusFileStore.Update(_statusFile, new Dictionary<string, object>
                {
                    { "status", "canceled" }, { "canceledAt", canceledAt }
                });
                ObserveCancellation(runId);
            }

            private void ObserveCancellation(string runId)
            {
                if (runId == null || _canceling == runId) return;
                StopObservingCancellation();
                _canceling = runId;
                EditorApplication.update += CheckCancellation;
            }

            internal void ResumeCancellation()
            {
                var record = StatusFileStore.Read(_statusFile);
                if (Field(record, "status") != "canceled") return;
                var runId = Field(record, "runId");
                if (Field(StatusFileStore.Read(_requestFile), "runId") == runId)
                    ObserveCancellation(runId);
            }

            private void CheckCancellation() => CheckCancellation(TestRunTools.FrameworkRunActive());

            // Some UTF versions finish cancellation without delivering RunFinished.
            internal void CheckCancellation(bool? frameworkActive)
            {
                if (_canceling == null || frameworkActive != false) return;
                var runId = _canceling;
                StopObservingCancellation();
                var request = StatusFileStore.Read(_requestFile);
                var status = StatusFileStore.Read(_statusFile);
                Dictionary<string, object> audio = null;
                try { audio = ReleaseAudio(runId, status, request); }
                catch (Exception ex) { Debug.LogWarning($"[UnityMCP] run_tests audio receipt failed: {ex.Message}"); }
                finally { _audio.Release(runId); }
                if (audio != null && Field(status, "runId") == runId)
                    StatusFileStore.Update(_statusFile, new Dictionary<string, object> { { "audio", audio } });
                if (Field(request, "runId") == runId)
                    StatusFileStore.Delete(_requestFile);
                if (_runId == runId) ClearCallbackState();
            }

            private void StopObservingCancellation()
            {
                EditorApplication.update -= CheckCancellation;
                _canceling = null;
            }

            // Called only after admission establishes the old runner is inactive.
            internal void ClearAbandonedRun()
            {
                StopObservingCancellation();
                _audio.Restore();
                StatusFileStore.Delete(_requestFile);
                ClearCallbackState();
            }

            private void ClearCallbackState()
            {
                _runId = null;
                _requestId = null;
                _interruptNoted = false;
                _accumulated.Clear();
            }

            /// <summary>The run_tests call that started this run (null for runs started elsewhere): its progress is credited to it.</summary>
            private string _requestId;
            private string _startedAt;
            private int _total;
            private int _done;
            private int _passed, _failed, _skipped, _inconclusive;
            private readonly List<object> _accumulated = new List<object>();

            public void RunStarted(ITestAdaptor testsToRun)
            {
                try
                {
                    var request = StatusFileStore.Read(_requestFile);
                    _runId = Field(request, "runId") ?? "external";
                    _interruptNoted = false;
                    ResumeAudio(request);
                    var previous = StatusFileStore.Read(_statusFile);
                    var canceling = Field(previous, "runId") == _runId && Field(previous, "status") == "canceled";
                    if (canceling) ObserveCancellation(_runId);
                    _requestId = Field(request, "requestId");
                    _startedAt = DateTime.UtcNow.ToString("o");
                    _total = testsToRun != null ? testsToRun.TestCaseCount : 0;
                    _done = _passed = _failed = _skipped = _inconclusive = 0;
                    _accumulated.Clear();

                    var record = new Dictionary<string, object>
                    {
                        { "runId", _runId },
                        { "status", canceling ? "canceled" : "running" },
                        { "startedAt", _startedAt },
                        { "total", _total },
                        { "done", 0 },
                        { "passed", 0 },
                        { "failed", 0 },
                        { "skipped", 0 },
                        { "inconclusive", 0 }
                    };
                    CopyIfPresent(request, record, "mode", "filter", "filterType", "exactNames", "skippedOwnTests", "excludeNames", "excludeCategories", "excluded", "includeExplicit", "audio", "requestedAt", "staleSources");
                    if (canceling) CopyIfPresent(previous, record, "canceledAt");
                    StatusFileStore.Write(_statusFile, record);
                    McpProgress.ReportFor(_requestId, "run_tests", $"{_total} test(s) starting", 0, _total);
                }
                catch (Exception ex) { Debug.LogWarning($"[UnityMCP] run_tests RunStarted callback failed: {ex.Message}"); }
            }

            public void TestStarted(ITestAdaptor test)
            {
                try
                {
                    EnsureState();
                    NoteAudio();
                    if (test == null || test.IsSuite) return;
                    McpProgress.ReportFor(_requestId, "run_tests", test.FullName, _done, _total > 0 ? _total : (double?)null);
                }
                catch (Exception ex) { Debug.LogWarning($"[UnityMCP] run_tests TestStarted callback failed: {ex.Message}"); }
            }

            public void TestFinished(ITestResultAdaptor result)
            {
                try
                {
                    if (result == null || (result.Test != null && result.Test.IsSuite)) return;
                    EnsureState();
                    NoteAudio();
                    _done++;
                    switch (result.TestStatus)
                    {
                        case TestStatus.Passed: _passed++; break;
                        case TestStatus.Failed: _failed++; break;
                        case TestStatus.Skipped: _skipped++; break;
                        default: _inconclusive++; break;
                    }
                    _accumulated.Add(Leaf(result));

                    if (_done % ProgressWriteEvery == 0 || (_total > 0 && _done >= _total))
                        StatusFileStore.Update(_statusFile, new Dictionary<string, object>
                        {
                            { "done", _done },
                            { "passed", _passed },
                            { "failed", _failed },
                            { "skipped", _skipped },
                            { "inconclusive", _inconclusive },
                            { "lastTest", result.Test?.FullName ?? "" }
                        });
                }
                catch (Exception ex) { Debug.LogWarning($"[UnityMCP] run_tests TestFinished callback failed: {ex.Message}"); }
            }

            public void RunFinished(ITestResultAdaptor result) => Finish(result, null);

            public void OnError(string message) => Finish(null, message ?? "Test Framework execution failed.");

            private void Finish(ITestResultAdaptor result, string error)
            {
                try
                {
                    EnsureState(resumeAudio: false);
                    var previous = StatusFileStore.Read(_statusFile);
                    // Release the mute before the record is written, so its audio block reports the value the Editor is left with.
                    Dictionary<string, object> audio = null;
                    try { audio = ReleaseAudio(_runId, previous, StatusFileStore.Read(_requestFile)); }
                    catch (Exception ex) { Debug.LogWarning($"[UnityMCP] run_tests audio receipt failed: {ex.Message}"); }
                    finally { _audio.Release(_runId); }

                    // The tree is authoritative (after a play-mode reload the
                    // incremental callbacks went to the previous domain).
                    var leaves = new List<object>();
                    CollectLeaves(result, leaves);
                    if (leaves.Count == 0 && _accumulated.Count > 0) leaves = new List<object>(_accumulated);

                    int passed = 0, failed = 0, skipped = 0, inconclusive = 0;
                    foreach (var o in leaves)
                    {
                        var s = o is Dictionary<string, object> d && d.TryGetValue("status", out var sv) ? sv?.ToString() : null;
                        switch (s)
                        {
                            case "Passed": passed++; break;
                            case "Failed": failed++; break;
                            case "Skipped": skipped++; break;
                            default: inconclusive++; break;
                        }
                    }

                    // A cancel that landed before this callback keeps its verdict; the partial results are still attached.
                    var wasCanceled = previous != null && Field(previous, "status") == "canceled" && Field(previous, "runId") == _runId;

                    var record = new Dictionary<string, object>
                    {
                        { "runId", _runId },
                        { "status", wasCanceled ? "canceled" : "completed" },
                        { "summary", new Dictionary<string, object>
                            {
                                { "total", leaves.Count },
                                { "passed", passed },
                                { "failed", failed },
                                { "skipped", skipped },
                                { "inconclusive", inconclusive }
                            } },
                        { "results", leaves },
                        { "durationMs", result != null ? (long)(result.Duration * 1000.0) : 0L },
                        { "startedAt", _startedAt ?? Field(previous, "startedAt") ?? "" },
                        { "finishedAt", DateTime.UtcNow.ToString("o") }
                    };
                    CopyIfPresent(previous, record, "mode", "filter", "filterType", "exactNames", "skippedOwnTests", "excludeNames", "excludeCategories", "excluded", "includeExplicit", "requestedAt", "canceledAt", "staleSources");
                    if (audio != null) record["audio"] = audio;
                    if (error != null) record["error"] = error;

                    StatusFileStore.Write(_statusFile, record);
                    StatusFileStore.Delete(_requestFile);
                    McpProgress.ReportFor(_requestId, "run_tests", $"finished: {passed} passed, {failed} failed", leaves.Count, leaves.Count);
                    CompleteWaiter(_runId, record);
                }
                catch (Exception ex) { Debug.LogWarning($"[UnityMCP] run_tests RunFinished callback failed: {ex.Message}"); }
                finally
                {
                    StopObservingCancellation();
                    _audio.Release(_runId);
                    _runId = null;
                    _requestId = null;
                    _startedAt = null;
                    _interruptNoted = false;
                    _accumulated.Clear();
                }
            }

            /// <summary>After a domain reload RunStarted never fired in this domain — recover the run identity from the record.</summary>
            private void EnsureState(bool resumeAudio = true)
            {
                if (_runId != null) return;
                var record = StatusFileStore.Read(_statusFile);
                var request = StatusFileStore.Read(_requestFile);
                _runId = Field(request, "runId") ?? Field(record, "runId") ?? "external";
                if (resumeAudio) ResumeAudio(request);
                if (Field(record, "status") == "canceled") ObserveCancellation(_runId);
                _requestId = Field(request, "requestId");
                _startedAt = Field(record, "startedAt");
                _total = ToInt(record, "total");
                _done = ToInt(record, "done");
                _passed = ToInt(record, "passed");
                _failed = ToInt(record, "failed");
                _skipped = ToInt(record, "skipped");
                _inconclusive = ToInt(record, "inconclusive");
            }

            private void ResumeAudio(Dictionary<string, object> request)
            {
                if (request != null && ToolRegistry.GetBool(request, "muteAudio"))
                    _audio.Acquire(_runId);
            }

            private static string Field(Dictionary<string, object> d, string key) =>
                d != null && d.TryGetValue(key, out var v) && v != null ? v.ToString() : null;

            private static int ToInt(Dictionary<string, object> d, string key)
            {
                if (d == null || !d.TryGetValue(key, out var v) || v == null) return 0;
                if (v is long l) return (int)l;
                if (v is double dd) return (int)dd;
                return int.TryParse(v.ToString(), out var i) ? i : 0;
            }

            private static void CopyIfPresent(Dictionary<string, object> from, Dictionary<string, object> to, params string[] keys)
            {
                if (from == null) return;
                foreach (var k in keys)
                    if (from.TryGetValue(k, out var v) && v != null && !to.ContainsKey(k)) to[k] = v;
            }
        }
    }
}

#endif
