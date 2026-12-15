// RunCommandContinuationTests — a run_command Task that outlives its
// await budget is tracked to its real result (never a terminal TIMEOUT), a
// detached run is not bound by the 30 s default, unity_job cancel preserves the
// await, and async tools still report misspelled parameters.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class RunCommandContinuationTests
    {
        private string _previousDir;
        private string _tempDir;
        private int _previousDefault;

        [SetUp]
        public void SetUp()
        {
            _previousDir = StatusFileStore.Directory;
            _tempDir = Path.Combine(Path.GetTempPath(), "unity-mcp-rctests-" + Guid.NewGuid().ToString("N"));
            StatusFileStore.Directory = _tempDir;
            JobRegistry.ResetForTests();
            _previousDefault = RunCommandTools.DefaultTimeoutMs;
        }

        [TearDown]
        public void TearDown()
        {
            RunCommandTools.DefaultTimeoutMs = _previousDefault;
            JobRegistry.ResetForTests();
            StatusFileStore.Directory = _previousDir;
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private static string DelayThenReturn(int delayMs, int value) =>
            "public static class McpCommand { public static async System.Threading.Tasks.Task<object> Run() { await System.Threading.Tasks.Task.Delay(" + delayMs + "); return " + value + "; } }";

        /// <summary>Executes run_command inside a call context, as MCPServer does for request <paramref name="requestId"/>.</summary>
        private static object Execute(string requestId, bool detached, CancellationTokenSource cts, Dictionary<string, object> args)
        {
            using (McpCancellation.Enter(requestId, cts, detached, "run_command"))
                return ToolRegistry.Execute("run_command", args);
        }

        private static IEnumerator Await(object raw, Action<Dictionary<string, object>> onDone, double seconds = 90)
        {
            if (raw is Task<object> task)
            {
                var watch = Stopwatch.StartNew();
                while (!task.IsCompleted && watch.Elapsed.TotalSeconds < seconds) yield return null;
                Assert.IsTrue(task.IsCompleted, "run_command did not finish in time");
                raw = task.Result;
            }
            onDone((Dictionary<string, object>)raw);
        }

        private static IEnumerator WaitForJobState(string id, string state, double seconds = 20)
        {
            var watch = Stopwatch.StartNew();
            while ((string)JobRegistry.Describe(id)["state"] != state && watch.Elapsed.TotalSeconds < seconds) yield return null;
        }

        [UnityTest]
        public IEnumerator SynchronousEntryOwnsThreadAfterCompilationUntilItsFirstAwait()
        {
            const string code = @"using System.Reflection;
using System.Threading.Tasks;
public static class McpCommand {
    public static async Task<object> Run() {
        var scope = typeof(UnityMCP.MCPServer).GetNestedType(""SynchronousCommandScope"", BindingFlags.NonPublic);
        var probe = scope.GetMethod(""HoldsThread"", BindingFlags.Static | BindingFlags.NonPublic);
        var args = new object[] { UnityMCP.McpCancellation.CurrentRequestId, false, null };
        var during = (bool)probe.Invoke(null, args);
        await Task.Yield();
        return new [] { during, (bool)probe.Invoke(null, args) };
    }
}";
            using (var cancel = new CancellationTokenSource())
            {
                Dictionary<string, object> result = null;
                yield return Await(Execute("sync-after-compile", false, cancel, new Dictionary<string, object>
                {
                    { "code", code }, { "raw", true }, { "record", false }
                }), r => result = r);
                Assert.AreEqual(true, result["success"], MiniJSON.Serialize(result));
                CollectionAssert.AreEqual(new[] { true, false }, (List<object>)result["result"]);
            }
        }

        [UnityTest]
        public IEnumerator DetachedTimeout_StaysRunning_ThenRecordsTheRealResult()
        {
            const string id = "rc-cont-1";
            JobRegistry.Submit(id, "run_command", () => true, new Dictionary<string, object> { { "code", "x" } });
            Dictionary<string, object> r = null;
            yield return Await(Execute(id, true, new CancellationTokenSource(), new Dictionary<string, object>
            {
                { "code", DelayThenReturn(1500, 7) }, { "raw", true }, { "timeoutMs", 200L }
            }), d => r = d);
            Assert.AreEqual("TIMEOUT", r["code"], MiniJSON.Serialize(r));
            Assert.AreEqual(true, r["taskStillRunning"]);
            Assert.AreEqual(id, r["continuationJobId"]);
            StringAssert.Contains("do NOT re-run", (string)r["error"]);

            // What the server does with the response of a detached call.
            JobRegistry.Complete(id, MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", r } }));
            var running = JobRegistry.Describe(id);
            Assert.AreEqual("running", running["state"], "the job is not failed while its Task runs");
            Assert.AreEqual(false, running["terminal"]);
            Assert.AreEqual(true, running["awaitTimedOut"]);

            yield return WaitForJobState(id, "completed");
            var done = JobRegistry.Describe(id);
            Assert.AreEqual("completed", done["state"], MiniJSON.Serialize(done));
            Assert.AreEqual(true, done["settledAfterTimeout"]);
            var result = (Dictionary<string, object>)done["result"];
            Assert.AreEqual(7L, Convert.ToInt64(result["result"]));
            Assert.IsNotNull(r["historyId"]);
            Assert.AreEqual(r["historyId"], result["historyId"], "the real result names its history entry like the TIMEOUT answer did");

            // The history entry shows the real outcome as well.
            var entry = (Dictionary<string, object>)((Dictionary<string, object>)ToolRegistry.Execute("run_command",
                new Dictionary<string, object> { { "action", "get" }, { "id", r["historyId"] } }))["entry"];
            Assert.AreEqual(true, entry["success"], MiniJSON.Serialize(entry));
            Assert.AreEqual(true, entry["settledAfterTimeout"]);
        }

        [UnityTest]
        public IEnumerator Detached_WithoutTimeoutMs_IsNotBoundByTheDefault_ButASyncCallIs()
        {
            RunCommandTools.DefaultTimeoutMs = 300;
            Dictionary<string, object> detached = null;
            yield return Await(Execute("rc-cont-2", true, new CancellationTokenSource(), new Dictionary<string, object>
            {
                { "code", DelayThenReturn(1200, 5) }, { "raw", true }
            }), d => detached = d);
            Assert.AreEqual(true, detached["success"], MiniJSON.Serialize(detached));
            Assert.AreEqual(5L, Convert.ToInt64(detached["result"]));

            Dictionary<string, object> sync = null;
            yield return Await(Execute("rc-cont-3", false, new CancellationTokenSource(), new Dictionary<string, object>
            {
                { "code", DelayThenReturn(1200, 5) }, { "raw", true }
            }), d => sync = d);
            Assert.AreEqual("TIMEOUT", sync["code"], "a call someone waits on keeps its 30 s default");
            Assert.AreEqual("rc-cont-3", sync["continuationJobId"]);
            Assert.AreEqual("running", JobRegistry.Describe("rc-cont-3")["state"], "unity_job status reaches the continuation of a synchronous call");
            yield return WaitForJobState("rc-cont-3", "completed");
            Assert.AreEqual("completed", JobRegistry.Describe("rc-cont-3")["state"]);
        }

        [UnityTest]
        public IEnumerator Cancel_WaitsForCleanup_AndRecordsCancellation()
        {
            yield return CancelDuringCleanup(false);
        }

        [UnityTest]
        public IEnumerator Cancel_WaitsForCleanup_AndRecordsCleanupFailure()
        {
            yield return CancelDuringCleanup(true);
        }

        private static IEnumerator CancelDuringCleanup(bool failCleanup)
        {
            const string id = "rc-cont-cleanup";
            var gate = new TaskCompletionSource<bool>();
            var entered = new TaskCompletionSource<bool>();
            AppDomain.CurrentDomain.SetData(id, gate);
            AppDomain.CurrentDomain.SetData(id + "-entered", entered);
            try
            {
                JobRegistry.Submit(id, "run_command", () => true);
                var cts = new CancellationTokenSource();
                var code = @"public static class McpCommand {
                    public static async System.Threading.Tasks.Task<object> Run() {
                        try {
                            await System.Threading.Tasks.Task.Delay(-1, UnityMCP.McpCancellation.Token);
                            return null;
                        } finally {
                            var domain = System.AppDomain.CurrentDomain;
                            ((System.Threading.Tasks.TaskCompletionSource<bool>)domain.GetData(""rc-cont-cleanup-entered"")).SetResult(true);
                            await ((System.Threading.Tasks.TaskCompletionSource<bool>)domain.GetData(""rc-cont-cleanup"")).Task;
                            " + (failCleanup ? "throw new System.InvalidOperationException(\"cleanup failed\");" : "") + @"
                        }
                    }
                }";
                var pending = (Task<object>)Execute(id, true, cts, new Dictionary<string, object> { { "code", code }, { "raw", true } });
                cts.Cancel();
                JobRegistry.MarkCancelRequested(id);
                var watch = Stopwatch.StartNew();
                while (!entered.Task.IsCompleted && !pending.IsCompleted && watch.Elapsed.TotalSeconds < 20) yield return null;
                Assert.IsTrue(entered.Task.IsCompleted, "cleanup did not start");
                yield return null;
                Assert.IsFalse(pending.IsCompleted, "the job returned while its finally block still owned the gate");
                var running = JobRegistry.Describe(id);
                Assert.AreEqual(false, running["terminal"]);
                Assert.AreEqual(true, running["cancelRequested"]);
                gate.SetResult(true);
                Dictionary<string, object> result = null;
                yield return Await(pending, value => result = value);
                JobRegistry.Complete(id, MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", result } }));
                Assert.AreEqual(failCleanup ? "failed" : "canceled", JobRegistry.Describe(id)["state"]);
                Assert.AreEqual(failCleanup ? "TOOL_ERROR" : "CANCELED", result["code"]);
                if (failCleanup) StringAssert.Contains("cleanup failed", (string)result["error"]);
            }
            finally
            {
                gate.TrySetResult(true);
                AppDomain.CurrentDomain.SetData(id, null);
                AppDomain.CurrentDomain.SetData(id + "-entered", null);
            }
        }

        [UnityTest]
        public IEnumerator AsyncTool_ReportsAMisspelledParameter()
        {
            // Task171: `timeout` instead of `timeoutMs` silently used the default budget.
            Dictionary<string, object> r = null;
            yield return Await(ToolRegistry.Execute("run_command", new Dictionary<string, object>
            {
                { "code", "return 1;" }, { "dryRun", true }, { "timeout", 600000L }
            }), d => r = d);
            Assert.AreEqual(true, r["success"], MiniJSON.Serialize(r));
            var warning = (Dictionary<string, object>)((List<object>)r["argWarnings"])[0];
            Assert.AreEqual("timeout", warning["name"]);
            Assert.AreEqual("timeoutMs", warning["suggestion"]);
        }

        [Test]
        public void LateResult_CarriesWhatTheTimeoutAnswerCarried_AndFaultsLikeTheImmediatePath()
        {
            var stale = new Dictionary<string, object> { { "count", 2L } };
            var timeout = new Dictionary<string, object>
            {
                { "code", "TIMEOUT" }, { "staleSources", stale }, { "warnings", new List<object> { "JsonUtility" } },
                { "toolHints", new List<object>() }, { "historyId", "rc-9" }, { "continuationJobId", "j" }
            };
            var late = new Dictionary<string, object> { { "success", true }, { "warnings", new List<object> { "own" } } };
            RunCommandTools.CarryOver(timeout, late);
            Assert.AreSame(stale, late["staleSources"], "the real result says the code it ran may be stale");
            Assert.AreEqual("rc-9", late["historyId"]);
            Assert.IsTrue(late.ContainsKey("toolHints"));
            Assert.AreEqual("own", ((List<object>)late["warnings"])[0], "the late result's own fields win");
            Assert.IsFalse(late.ContainsKey("continuationJobId"));
            Assert.IsFalse(late.ContainsKey("code"));

            var one = Task.FromException(new InvalidOperationException("one"));
            Assert.IsInstanceOf<InvalidOperationException>(RunCommandTools.FaultOf(one));
            var both = Task.WhenAll(Task.FromException(new InvalidOperationException("a")), Task.FromException(new IOException("b")));
            try { both.Wait(); } catch (AggregateException) { }
            var fault = RunCommandTools.FaultOf(both);
            Assert.IsInstanceOf<AggregateException>(fault, "several faults keep the aggregate (exceptionChain lists them)");
            Assert.AreEqual(2, ((AggregateException)fault).InnerExceptions.Count);
        }
    }
}

#endif
