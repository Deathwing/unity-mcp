// JobRegistryTests — detached job bookkeeping.

using System.Collections.Generic;
using System.IO;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class JobRegistryTests
    {
        private string _previousDir;
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _previousDir = StatusFileStore.Directory;
            _tempDir = Path.Combine(Path.GetTempPath(), "unity-mcp-jobtests-" + System.Guid.NewGuid().ToString("N"));
            StatusFileStore.Directory = _tempDir;
            JobRegistry.ResetForTests();
            // Cancels record markers in the status directory too (CancelMarkers).
            CancelMarkers.ResetForTests();
        }

        [TearDown]
        public void TearDown()
        {
            JobRegistry.ResetForTests();
            CancelMarkers.ResetForTests();
            StatusFileStore.Directory = _previousDir;
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        [Test]
        public void PromotingAndRetryingAnInlineCallKeepsItsOriginalSubmissionTime()
        {
            var submitted = System.DateTime.UtcNow.AddSeconds(-51);
            var args = new Dictionary<string, object>();
            var call = new MCPServer.InFlightToolCall("sig", "promoted", "run_command", args,
                System.Threading.CancellationToken.None, submittedAtUtc: submitted);
            Assert.IsTrue(call.TryRegisterJob(args, null, false));
            Assert.IsTrue(call.TryRegisterJob(args, System.DateTime.UtcNow, false));
            JobRegistry.Complete("promoted", "{\"result\":{\"success\":true}}");
            var job = JobRegistry.Describe("promoted");
            Assert.AreEqual("completed", job["state"]);
            Assert.AreEqual(submitted.ToString("o"), job["submittedAt"]);
            Assert.GreaterOrEqual((long)job["elapsedMs"], 51000);
        }

        [Test]
        public void SynchronousCommandEvidenceIsRequestBoundExpiresAndUnwindsOnThrow()
        {
            using (new MCPServer.SynchronousCommandScope("outer"))
            {
                Assert.IsTrue(MCPServer.SynchronousCommandScope.HoldsThread("outer", false));
                Assert.Throws<System.InvalidOperationException>(() =>
                {
                    using (new MCPServer.SynchronousCommandScope("inner"))
                    {
                        Assert.IsFalse(MCPServer.SynchronousCommandScope.HoldsThread("outer", true));
                        Assert.IsTrue(MCPServer.SynchronousCommandScope.HoldsThread("inner", false));
                        Assert.IsFalse(MCPServer.SynchronousCommandScope.HoldsThread("inner", true, long.MaxValue));
                        throw new System.InvalidOperationException();
                    }
                });
                Assert.IsTrue(MCPServer.SynchronousCommandScope.HoldsThread("outer", false));
            }
            Assert.IsFalse(MCPServer.SynchronousCommandScope.HoldsThread("outer", false));
        }

        [Test]
        public void Submit_ThenDescribe_ReportsQueued_ThenRunning()
        {
            var executing = false;
            JobRegistry.Submit("j1", "run_command", () => executing);
            var d = JobRegistry.Describe("j1");
            Assert.AreEqual("queued", d["state"]);
            Assert.AreEqual("run_command", d["tool"]);
            executing = true;
            Assert.AreEqual("running", JobRegistry.Describe("j1")["state"]);
        }

        [Test]
        public void Complete_ClassifiesResultErrorAndCancel()
        {
            JobRegistry.Submit("ok", "t", () => false);
            JobRegistry.Complete("ok", MiniJSON.Serialize(new Dictionary<string, object> { { "id", "ok" }, { "result", new Dictionary<string, object> { { "x", 1L } } } }));
            var ok = JobRegistry.Describe("ok");
            Assert.AreEqual("completed", ok["state"]);
            Assert.AreEqual(1L, ((Dictionary<string, object>)ok["result"])["x"]);

            JobRegistry.Submit("bad", "t", () => false);
            JobRegistry.Complete("bad", MiniJSON.Serialize(new Dictionary<string, object> { { "id", "bad" }, { "error", "boom" }, { "code", "TOOL_EXCEPTION" } }));
            var bad = JobRegistry.Describe("bad");
            Assert.AreEqual("failed", bad["state"]);
            Assert.AreEqual("boom", bad["error"]);
            Assert.AreEqual("TOOL_EXCEPTION", bad["code"]);

            JobRegistry.Submit("toolerr", "t", () => false);
            JobRegistry.Complete("toolerr", MiniJSON.Serialize(new Dictionary<string, object> { { "id", "toolerr" }, { "result", new Dictionary<string, object> { { "error", "nope" }, { "code", "INVALID_ARGS" } } } }));
            Assert.AreEqual("failed", JobRegistry.Describe("toolerr")["state"]);

            JobRegistry.Submit("c", "t", () => false);
            JobRegistry.MarkCanceled("c");
            Assert.AreEqual("canceled", JobRegistry.Describe("c")["state"]);
        }

        [Test]
        public void ADetachedRunCommandResult_KeepsItsStructure_AndBigIds_WhenReadBack()
        {
            // What a detached run_command stores (MiniJSON) and unity_job status re-parses.
            var response = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(response, new { a = 1u, owner = ulong.MaxValue, rows = new[] { new { v = new[] { 1.5f } } } }, false);
            JobRegistry.Submit("rc", "run_command", () => false);
            JobRegistry.Complete("rc", MiniJSON.Serialize(new Dictionary<string, object> { { "id", "rc" }, { "result", response } }));
            var d = JobRegistry.Describe("rc");
            Assert.AreEqual("completed", d["state"]);
            var result = (Dictionary<string, object>)((Dictionary<string, object>)d["result"])["result"];
            Assert.AreEqual(1L, System.Convert.ToInt64(result["a"]));
            Assert.AreEqual("18446744073709551615", result["owner"]);
            var row = (Dictionary<string, object>)((List<object>)result["rows"])[0];
            Assert.AreEqual(1.5, ((List<object>)row["v"])[0]);
        }

        [Test]
        public void Unknown_IsStructuredError_AndStaleFileReportsInterrupted()
        {
            var missing = JobRegistry.Describe("nope");
            Assert.AreEqual("JOB_NOT_FOUND", missing["code"]);

            // A file left by a previous domain (queued/running) → interrupted.
            StatusFileStore.Write("job-old", new Dictionary<string, object> { { "jobId", "old" }, { "state", "running" }, { "tool", "build" } });
            var old = JobRegistry.Describe("old");
            Assert.AreEqual("interrupted", old["state"]);
            StringAssert.Contains("reload", (string)old["note"]);
            StringAssert.DoesNotContain("Re-run it", (string)old["note"], "never advise blindly re-running work that may have finished");
            StringAssert.Contains("check the state", (string)old["note"]);
        }

        // ── Detached jobs survive a domain reload ────────────────────

        private static Dictionary<string, object> MenuParams() => new Dictionary<string, object>
        {
            { "menuPath", "SpaceGame/Tests/Run Scene Smoke Tests" }, { "waitForPlayModeExit", true }, { "timeoutSeconds", 120L }
        };

        private static Dictionary<string, object> Params(JobRecord r) => (Dictionary<string, object>)MiniJSON.Deserialize(r.ParamsJson);

        private static string Frame(string id, string code, string error = "x") =>
            MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "error", error }, { "code", code } });

        private static string ResultFrame(string id, Dictionary<string, object> result) =>
            MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", result } });

        [Test]
        public void AdoptInterrupted_RegistersAPendingJobAsReloading_Once()
        {
            JobRegistry.Submit("menu-1", "execute_menu_item", () => true, MenuParams());
            JobRegistry.ResetForTests(); // the domain reloads: memory is gone, the status file stays

            var adopted = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow);
            Assert.AreEqual(1, adopted.Count);
            Assert.AreEqual("menu-1", adopted[0].Id);
            Assert.AreEqual("execute_menu_item", adopted[0].Tool);
            Assert.AreEqual("SpaceGame/Tests/Run Scene Smoke Tests", Params(adopted[0])["menuPath"]);
            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count, "a job is adopted only once");

            // Answered from memory before any dispatch — never "interrupted"/"failed".
            var d = JobRegistry.Describe("menu-1");
            Assert.AreEqual("reloading", d["state"]);
            Assert.AreEqual(false, d["terminal"]);
            Assert.AreEqual(true, d["willResume"]);
            Assert.AreEqual(true, d["resumedAfterDomainReload"]);
            Assert.IsFalse(d.ContainsKey("error"));
            StringAssert.Contains("do NOT resubmit", (string)d["note"]);
            var listed = (Dictionary<string, object>)JobRegistry.List()[0];
            Assert.AreEqual("reloading", listed["state"]);
            Assert.AreEqual(1, JobRegistry.TakeAdopted().Count);
        }

        [Test]
        public void AdoptInterrupted_SkipsFinishedJobs_AndJobsWithoutParams()
        {
            JobRegistry.Submit("done", "execute_menu_item", () => false, MenuParams());
            JobRegistry.Complete("done", ResultFrame("done", new Dictionary<string, object> { { "success", true } }));
            JobRegistry.Submit("noparams", "manage_build", () => true);
            JobRegistry.ResetForTests();

            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count);
            Assert.IsFalse(StatusFileStore.Read("job-done").ContainsKey("resumeParams"), "a finished job keeps no params");
            Assert.AreEqual("completed", JobRegistry.Describe("done")["state"]);
            Assert.AreEqual(true, JobRegistry.Describe("done")["terminal"]);
            var noParams = JobRegistry.Describe("noparams");
            Assert.AreEqual("interrupted", noParams["state"], "nothing can resume it");
            Assert.AreEqual(true, noParams["terminal"]);
        }

        [Test]
        public void AdoptInterrupted_PicksUpALegacyQueueDrop_AndAStaleResumingFile()
        {
            // Written by plugin 0.15.x: a queue drop as failed + SERVER_STOPPING, and "resuming" left by a second reload.
            StatusFileStore.Write("job-dropped", new Dictionary<string, object>
            {
                { "jobId", "dropped" }, { "tool", "run_tests" }, { "state", "failed" }, { "code", ToolErrorCodes.ServerStopping },
                { "submittedAt", System.DateTime.UtcNow.ToString("o") }, { "resumeParams", "{\"action\":\"run\"}" }
            });
            StatusFileStore.Write("job-stale", new Dictionary<string, object>
            {
                { "jobId", "stale" }, { "tool", "execute_menu_item" }, { "state", "resuming" },
                { "submittedAt", System.DateTime.UtcNow.ToString("o") }, { "resumeParams", MiniJSON.Serialize(MenuParams()) }
            });

            var adopted = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow);
            CollectionAssert.AreEquivalent(new[] { "dropped", "stale" }, adopted.ConvertAll(r => r.Id));
            Assert.AreEqual("run", Params(adopted.Find(r => r.Id == "dropped"))["action"]);
            Assert.AreEqual("reloading", JobRegistry.Describe("dropped")["state"]);
        }

        [Test]
        public void ServerStoppingDuringAStop_StaysReloading_AndTheNextDomainAdoptsIt()
        {
            JobRegistry.Submit("j", "run_tests", () => false, new Dictionary<string, object> { { "action", "run" } });
            JobRegistry.Complete("j", Frame("j", ToolErrorCodes.ServerStopping, "stopped"), serverStopping: true);
            var d = JobRegistry.Describe("j");
            Assert.AreEqual("reloading", d["state"], "a reload's queue drop is not a terminal failure");
            Assert.AreEqual(false, d["terminal"]);
            Assert.IsFalse(d.ContainsKey("error"));
            Assert.IsTrue(StatusFileStore.Read("job-j").ContainsKey("resumeParams"));

            JobRegistry.ResetForTests();
            Assert.AreEqual("reloading", JobRegistry.Describe("j")["state"], "before this domain adopted it");
            var adopted = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow);
            Assert.AreEqual(1, adopted.Count);
            Assert.AreEqual(false, JobRegistry.Describe("j")["executed"], "it never started");
        }

        [Test]
        public void ServerStoppingWithoutAStop_IsTerminal_AndNeverDispatchedAgain()
        {
            JobRegistry.Submit("j", "run_tests", () => false, new Dictionary<string, object> { { "action", "run" } });
            JobRegistry.Complete("j", Frame("j", ToolErrorCodes.ServerStopping), serverStopping: false);
            var d = JobRegistry.Describe("j");
            Assert.AreEqual("failed", d["state"]);
            Assert.AreEqual(true, d["terminal"]);
            Assert.AreEqual(false, d["executed"]);
            JobRegistry.ResetForTests();
            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count);
        }

        [Test]
        public void StatusFileBeforeAdoption_ReadsReloading_WithoutParamsInterrupted()
        {
            StatusFileStore.Write("job-r", new Dictionary<string, object>
            {
                { "jobId", "r" }, { "tool", "execute_menu_item" }, { "state", "running" }, { "elapsedMs", 7207L }, { "resumedAfterDomainReload", true },
                { "submittedAt", System.DateTime.UtcNow.ToString("o") }, { "resumeParams", MiniJSON.Serialize(MenuParams()) }
            });
            var d = JobRegistry.Describe("r");
            Assert.AreEqual("reloading", d["state"], "the pre-adoption window must not read interrupted");
            Assert.AreEqual(false, d["terminal"]);
            Assert.IsFalse(d.ContainsKey("resumeParams"));

            JobRegistry.AdoptInterrupted(System.DateTime.UtcNow);
            Assert.AreEqual("reloading", JobRegistry.Describe("r")["state"]);
            Assert.AreEqual(true, JobRegistry.Describe("r")["resumedAfterDomainReload"]);
        }

        [Test]
        public void Canceled_IsTerminal_AndACancelRequestSurvivesTheReload()
        {
            JobRegistry.Submit("c", "t", () => false);
            JobRegistry.MarkCanceled("c");
            Assert.AreEqual("canceled", JobRegistry.Describe("c")["state"]);
            Assert.AreEqual(true, JobRegistry.Describe("c")["terminal"]);

            // A cooperative cancel reached a running job, then a reload cut it off.
            JobRegistry.Submit("run", "execute_menu_item", () => true, MenuParams());
            JobRegistry.MarkCancelRequested("run");
            var file = StatusFileStore.Read("job-run");
            Assert.AreEqual(true, file["cancelRequested"]);
            Assert.IsFalse(file.ContainsKey("resumeParams"), "a canceled job is never dispatched again");
            JobRegistry.ResetForTests();
            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count);
            var d = JobRegistry.Describe("run");
            Assert.AreEqual("interrupted", d["state"]);
            Assert.AreEqual(true, d["cancelRequested"]);
            Assert.IsNull(d["cleanupSettled"]);
            Assert.AreEqual(true, d["terminal"]);
        }

        [Test]
        public void CanceledMenuWaitResult_IsTerminalCanceled_AndNeverDispatchedAgain()
        {
            // execute_menu_item answers a cancel with a result (never a canceled
            // Task, which would read SERVER_STOPPING and be dispatched again).
            JobRegistry.Submit("menu-c", "execute_menu_item", () => true, MenuParams());
            JobRegistry.MarkCancelRequested("menu-c");
            JobRegistry.Complete("menu-c", MiniJSON.Serialize(new Dictionary<string, object>
            {
                { "id", "menu-c" },
                { "result", new Dictionary<string, object>
                    {
                        { "success", false }, { "canceled", true }, { "code", "CANCELED" }, { "completion", "canceled" },
                        { "invoked", true }, { "operationAlreadyInvoked", true }, { "error", "Wait canceled by client request" }
                    } }
            }));
            var d = JobRegistry.Describe("menu-c");
            Assert.AreEqual("canceled", d["state"]);
            Assert.AreEqual(true, d["terminal"]);
            Assert.IsFalse(StatusFileStore.Read("job-menu-c").ContainsKey("resumeParams"));
            JobRegistry.ResetForTests();
            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count, "a canceled wait is never dispatched (and its menu never invoked) again");
            Assert.AreEqual("canceled", JobRegistry.Describe("menu-c")["state"]);
        }

        [Test]
        public void CancelAdopted_BeforeDispatch_PreventsTheDispatch()
        {
            JobRegistry.Submit("a", "execute_menu_item", () => true, MenuParams());
            JobRegistry.ResetForTests();
            var record = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow)[0];
            Assert.IsTrue(JobRegistry.CancelAdopted("a"));
            Assert.IsFalse(JobRegistry.TryClaimAdopted(record), "ResumeDetachedJobs must skip it");
            Assert.AreEqual(0, JobRegistry.TakeAdopted().Count);
            var d = JobRegistry.Describe("a");
            Assert.AreEqual("canceled", d["state"]);
            StringAssert.Contains("did NOT run again", (string)d["note"]);
            Assert.IsFalse(JobRegistry.CancelAdopted("a"), "only once");
        }

        [Test]
        public void CanceledWhileQueued_ThenDroppedByTheReload_StaysCanceled_AndNeverRuns()
        {
            // unity_job cancel / unity_cancel on a call queued behind a play-mode entry, then the reload drops the queue.
            JobRegistry.Submit("q", "manage_gameobject", () => false, new Dictionary<string, object> { { "action", "create" } });
            JobRegistry.MarkCanceled("q");
            JobRegistry.Complete("q", Frame("q", ToolErrorCodes.ServerStopping, "stopped"), serverStopping: true);
            var d = JobRegistry.Describe("q");
            Assert.AreEqual("canceled", d["state"], "a user cancel is never relabeled failed by the queue drop");
            Assert.AreEqual(true, d["terminal"]);
            Assert.AreEqual(false, d["executed"]);
            Assert.IsFalse(d.ContainsKey("error"));
            JobRegistry.ResetForTests();
            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count, "never dispatched again");
            Assert.AreEqual("canceled", JobRegistry.Describe("q")["state"]);
        }

        [Test]
        public void UnityCancel_OfAnAdoptedJob_CancelsIt_LikeUnityJobCancel()
        {
            // In the window between adoption and dispatch the job is in no queue: unity_cancel must still reach it.
            JobRegistry.Submit("w", "execute_menu_item", () => true, MenuParams());
            JobRegistry.ResetForTests();
            var record = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow)[0];
            var answer = MCPServer.CancelRequest("w");
            Assert.AreEqual("canceled", answer["status"]);
            StringAssert.Contains("will NOT execute", (string)answer["note"]);
            Assert.IsFalse(JobRegistry.TryClaimAdopted(record), "ResumeDetachedJobs must skip it");
            Assert.AreEqual("canceled", JobRegistry.Describe("w")["state"]);
            Assert.AreEqual("not_found", MCPServer.CancelRequest("nobody")["status"]);
            Assert.AreEqual("error", MCPServer.CancelRequest(null)["status"]);
        }

        [Test]
        public void AdoptedRecord_TakenOverByABridgeReSend_CompletesThroughTheReSend()
        {
            // ResumeDetachedJobs found a bridge re-send of the id in flight: it claims the record and
            // tracks the re-send (TrackDetached → Submit), so the job ends with that call's result.
            JobRegistry.Submit("r", "execute_menu_item", () => true, MenuParams());
            JobRegistry.ResetForTests();
            var record = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow)[0];
            Assert.IsTrue(JobRegistry.TryClaimAdopted(record));
            JobRegistry.Submit("r", "execute_menu_item", () => true, MenuParams(), resumed: true);
            Assert.AreEqual(0, JobRegistry.ResumingWork().Count, "no phantom 'waiting to be picked up' work");
            JobRegistry.Complete("r", MiniJSON.Serialize(new Dictionary<string, object> { { "id", "r" }, { "result", new Dictionary<string, object> { { "success", true } } } }));
            var d = JobRegistry.Describe("r");
            Assert.AreEqual("completed", d["state"]);
            Assert.AreEqual(true, d["resumedAfterDomainReload"]);
            Assert.IsFalse(StatusFileStore.Read("job-r").ContainsKey("resumeParams"), "never re-adopted by a later reload");
            JobRegistry.ResetForTests();
            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count);
        }

        [Test]
        public void AdoptedRecord_SupersededByAReSentCall_IsNotClaimed()
        {
            JobRegistry.Submit("s", "execute_menu_item", () => true, MenuParams());
            JobRegistry.ResetForTests();
            var record = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow)[0];
            // The bridge re-sent the detached call before the dispatch ran.
            JobRegistry.Submit("s", "execute_menu_item", () => true, MenuParams(), resumed: true);
            Assert.IsFalse(JobRegistry.TryClaimAdopted(record), "the re-send runs it; never twice");

            JobRegistry.Submit("t", "execute_menu_item", () => true, MenuParams());
            JobRegistry.ResetForTests();
            var fresh = JobRegistry.AdoptInterrupted(System.DateTime.UtcNow)[0];
            Assert.IsTrue(JobRegistry.TryClaimAdopted(fresh));
            Assert.IsFalse(JobRegistry.TryClaimAdopted(fresh), "claimed once");
        }

        [Test]
        public void AbandonAdopted_WhenTheServerDidNotStart_ReadsInterrupted()
        {
            JobRegistry.Submit("x", "execute_menu_item", () => true, MenuParams());
            JobRegistry.ResetForTests();
            JobRegistry.AdoptInterrupted(System.DateTime.UtcNow);
            JobRegistry.AbandonAdopted("server not started");
            var d = JobRegistry.Describe("x");
            Assert.AreEqual("interrupted", d["state"]);
            Assert.AreEqual(true, d["terminal"]);
        }

        // ── A timed-out run_command Task stays tracked ───────────────

        private static string Timeout(string id) =>
            ResultFrame(id, new Dictionary<string, object> { { "success", false }, { "code", "TIMEOUT" }, { "error", "budget" }, { "taskStillRunning", true } });

        [Test]
        public void Continuation_StaysRunningAfterTheTimeout_ThenRecordsTheRealResult()
        {
            JobRegistry.Submit("rc", "run_command", () => true, new Dictionary<string, object> { { "code", "return 7;" } });
            JobRegistry.TrackContinuation("rc", "run_command", 100, null);
            JobRegistry.Complete("rc", Timeout("rc"));
            var d = JobRegistry.Describe("rc");
            Assert.AreEqual("running", d["state"], "the TIMEOUT answer is not the job's result");
            Assert.AreEqual(false, d["terminal"]);
            Assert.AreEqual(true, d["awaitTimedOut"]);
            Assert.AreEqual(100L, d["timedOutAfterMs"]);
            Assert.IsFalse(StatusFileStore.Read("job-rc").ContainsKey("resumeParams"), "a reload kills the Task: never re-run it");

            JobRegistry.SettleContinuation("rc", ResultFrame("rc", new Dictionary<string, object> { { "success", true }, { "result", 7L } }));
            d = JobRegistry.Describe("rc");
            Assert.AreEqual("completed", d["state"]);
            Assert.AreEqual(true, d["settledAfterTimeout"]);
            Assert.AreEqual(7L, ((Dictionary<string, object>)d["result"])["result"]);
        }

        [Test]
        public void Continuation_SettlingBeforeTheTimeoutFrame_KeepsTheRealResult()
        {
            JobRegistry.Submit("rc", "run_command", () => true);
            JobRegistry.TrackContinuation("rc", "run_command", 100, null);
            JobRegistry.SettleContinuation("rc", ResultFrame("rc", new Dictionary<string, object> { { "success", true }, { "result", 1L } }));
            JobRegistry.Complete("rc", Timeout("rc"));
            Assert.AreEqual("completed", JobRegistry.Describe("rc")["state"]);
        }

        [Test]
        public void Continuation_OfACallThatWasNotDetached_BecomesAJob_AndCancelReachesIt()
        {
            var canceled = false;
            JobRegistry.TrackContinuation("sync-1", "run_command", 30000, () => canceled = true);
            var d = JobRegistry.Describe("sync-1");
            Assert.AreEqual("running", d["state"]);
            Assert.AreEqual(true, d["awaitTimedOut"]);
            Assert.IsTrue(JobRegistry.HasContinuation("sync-1"));
            Assert.IsTrue(JobRegistry.TryCancelContinuation("sync-1"));
            Assert.IsTrue(canceled, "unity_job cancel signals the orphaned Task's token");
            Assert.AreEqual(true, JobRegistry.Describe("sync-1")["cancelRequested"]);
            JobRegistry.SettleContinuation("sync-1", ResultFrame("sync-1", new Dictionary<string, object> { { "success", false }, { "canceled", true }, { "code", "CANCELED" } }));
            Assert.AreEqual("canceled", JobRegistry.Describe("sync-1")["state"]);
            Assert.IsFalse(JobRegistry.TryCancelContinuation("sync-1"));
        }

        [Test]
        public void Continuation_CutOffByAReload_ReadsInterrupted_NotFailedTimeout()
        {
            JobRegistry.Submit("rc", "run_command", () => true, new Dictionary<string, object> { { "code", "x" } });
            JobRegistry.TrackContinuation("rc", "run_command", 100, null);
            JobRegistry.Complete("rc", Timeout("rc"));
            JobRegistry.ResetForTests();
            Assert.AreEqual(0, JobRegistry.AdoptInterrupted(System.DateTime.UtcNow).Count, "never dispatched again");
            var d = JobRegistry.Describe("rc");
            Assert.AreEqual("interrupted", d["state"]);
            StringAssert.Contains("died with that domain", (string)d["note"]);
        }

        [Test]
        public void Progress_BelongsToItsJob_AndPreservesTheLastPhaseWhenStale()
        {
            var job = JobRegistry.Submit("build", "run_command", () => true);
            JobRegistry.Submit("other", "run_command", () => true);
            var unknown = (Dictionary<string, object>)JobRegistry.Describe("build")["progress"];
            Assert.AreEqual("unknown", unknown["status"]);
            McpProgress.ReportFor("build", "Checking inputs");
            var older = job.Progress;
            McpProgress.ReportFor("build", "Building", current: 3, total: 4);
            JobRegistry.RecordProgress(older); // A reporting thread was preempted before acquiring the registry lock.
            McpProgress.ReportFor("other", "Unrelated");
            var progress = (Dictionary<string, object>)JobRegistry.Describe("build")["progress"];
            Assert.AreEqual("Building", progress["title"]);
            Assert.AreEqual("current", progress["status"]);
            Assert.AreEqual(0.75, progress["pct"]);
            var stale = McpProgress.DescribeJob(job.Progress, job.Progress.UpdatedAtUtc.AddMinutes(1));
            Assert.AreEqual("stale", stale["status"]);
            Assert.AreEqual(progress["lastProgressAt"], stale["lastProgressAt"]);
            Assert.AreEqual("Building", stale["title"]);
        }

        [Test]
        public void CancelledContinuation_OutlivesTrackingBoundUntilCleanupSettles()
        {
            var record = JobRegistry.Submit("cleanup", "run_command", () => true);
            JobRegistry.TrackContinuation("cleanup", "run_command", 100, null);
            JobRegistry.TryCancelContinuation("cleanup");
            record.TimedOutAtUtc = System.DateTime.UtcNow - JobRegistry.ContinuationMax;
            Assert.AreEqual(1, JobRegistry.CountOwnedContinuations(System.DateTime.UtcNow));
            var pending = JobRegistry.Describe("cleanup");
            Assert.AreEqual(false, pending["terminal"]);
            Assert.AreEqual(true, pending["cancelRequested"]);
            JobRegistry.SettleContinuation("cleanup", ResultFrame("cleanup", new Dictionary<string, object> { { "success", false }, { "error", "cleanup failed" } }));
            Assert.AreEqual("failed", JobRegistry.Describe("cleanup")["state"]);
            Assert.AreEqual(0, JobRegistry.CountOwnedContinuations(System.DateTime.UtcNow));
        }

        [Test]
        public void CanceledContinuation_StopsForcingTicksWithoutInventingACleanupOutcome()
        {
            var record = JobRegistry.Submit("quiet-cleanup", "run_command", () => true);
            JobRegistry.TrackContinuation(record.Id, record.Tool, 100, null);
            JobRegistry.TryCancelContinuation(record.Id);
            var first = record.CleanupWakeStartedAtUtc.Value;
            var expired = first + JobRegistry.CleanupWakeGrace;
            JobRegistry.TryCancelContinuation(record.Id);
            Assert.AreEqual(first, record.CleanupWakeStartedAtUtc, "another cancel cannot extend the grace period");
            Assert.AreEqual(0, JobRegistry.CountOwnedContinuations(expired));
            Assert.IsTrue(JobRegistry.HasContinuation(record.Id));
            Assert.AreEqual(false, JobRegistry.Describe(record.Id)["terminal"]);
            JobRegistry.RecordProgress(new McpProgress.Snapshot
            {
                RequestId = record.Id, Title = "Restoring scene", UpdatedAtUtc = expired
            });
            Assert.AreEqual(1, JobRegistry.CountOwnedContinuations(expired));
            Assert.AreEqual(0, JobRegistry.CountOwnedContinuations(expired + JobRegistry.CleanupWakeGrace));
            JobRegistry.SettleContinuation(record.Id, ResultFrame(record.Id, new Dictionary<string, object> { { "success", true } }));
            Assert.AreEqual(0, JobRegistry.CountOwnedContinuations(expired));
        }

        [Test]
        public void Continuation_ThatNeverSettles_EndsAtTheBound()
        {
            var bound = JobRegistry.ContinuationMax;
            JobRegistry.ContinuationMax = System.TimeSpan.FromMilliseconds(1);
            try
            {
                JobRegistry.TrackContinuation("forever", "run_command", 100, null);
                System.Threading.Thread.Sleep(20);
                Assert.AreEqual(0, JobRegistry.CountOwnedContinuations(System.DateTime.UtcNow),
                    "a timed-out task past its tracking bound cannot keep an idle editor awake until somebody polls");
                var d = JobRegistry.Describe("forever");
                Assert.AreEqual("failed", d["state"]);
                Assert.AreEqual(true, d["terminal"]);
                Assert.AreEqual("TIMEOUT", d["code"]);
                StringAssert.Contains("stopped tracking", (string)d["error"]);
            }
            finally { JobRegistry.ContinuationMax = bound; }
        }

        [Test]
        public void FailureFrame_TellsAQueueDropFromAUserCancel()
        {
            var drop = MCPServer.FailureFrame("f", new System.OperationCanceledException(), dropped: true, cancelRequested: false, out var dropCached);
            Assert.IsFalse(dropCached, "the tool never ran: a retry must execute it");
            StringAssert.Contains(ToolErrorCodes.ServerStopping, drop);

            // An async tool's Task that ended canceled after unity_job cancel.
            var cancel = MCPServer.FailureFrame("f", new System.Threading.Tasks.TaskCanceledException(), dropped: false, cancelRequested: true, out var cancelCached);
            Assert.IsTrue(cancelCached);
            JobRegistry.Submit("f", "run_tests", () => true, new Dictionary<string, object> { { "action", "run" } });
            JobRegistry.Complete("f", cancel, serverStopping: true);
            Assert.AreEqual("canceled", JobRegistry.Describe("f")["state"], "a user cancel, even during a stop");
            Assert.IsFalse(StatusFileStore.Read("job-f").ContainsKey("resumeParams"));

            var other = MCPServer.FailureFrame("g", new System.Threading.Tasks.TaskCanceledException(), dropped: false, cancelRequested: false, out _);
            StringAssert.Contains(ToolErrorCodes.ToolException, other);
        }

        [Test]
        public void ResumedJob_IsMarked_AndDescribeNeverLeaksParams()
        {
            JobRegistry.Submit("r", "execute_menu_item", () => true, MenuParams(), System.DateTime.UtcNow.AddSeconds(-30), resumed: true);
            var d = JobRegistry.Describe("r");
            Assert.AreEqual(true, d["resumedAfterDomainReload"]);
            Assert.IsFalse(d.ContainsKey("resumeParams"));
            Assert.Greater(System.Convert.ToInt64(d["elapsedMs"]), 20000L, "the original submission time is kept");
            JobRegistry.ResetForTests();
            Assert.IsFalse(JobRegistry.Describe("r").ContainsKey("resumeParams"));
        }

        [Test]
        public void List_IsNewestFirst_AndOmitsResults()
        {
            JobRegistry.Submit("a", "t", () => false);
            JobRegistry.Submit("b", "t", () => false);
            JobRegistry.Complete("a", MiniJSON.Serialize(new Dictionary<string, object> { { "id", "a" }, { "result", "big" } }));
            var list = JobRegistry.List();
            Assert.AreEqual(2, list.Count);
            var first = (Dictionary<string, object>)list[0];
            Assert.AreEqual("b", first["jobId"]);
            Assert.IsFalse(((Dictionary<string, object>)list[1]).ContainsKey("result"));
        }

        [Test]
        public void Cap_RejectsNewWorkUntilACancelRequestedOwnerSettles()
        {
            for (var i = 0; i < 100; i++)
            {
                var id = "clean-" + i;
                Assert.IsNotNull(JobRegistry.Submit(id, "run_command", () => true));
                JobRegistry.MarkCancelRequested(id);
            }
            Assert.IsNull(JobRegistry.Submit("new", "run_command", () => true));
            Assert.IsFalse(JobRegistry.TrackContinuation("new", "run_command", 100, null));
            Assert.AreEqual(100, JobRegistry.List().Count);
            Assert.AreEqual(false, JobRegistry.Describe("clean-0")["terminal"]);
            JobRegistry.Complete("clean-0", ResultFrame("clean-0", new Dictionary<string, object> { { "success", true } }));
            Assert.IsNotNull(JobRegistry.Submit("new", "run_command", () => true));
            Assert.AreEqual(100, JobRegistry.Count);
        }

        [Test]
        public void Cap_DropsOldestFinishedFirst()
        {
            for (var i = 0; i < 105; i++)
            {
                var id = "job" + i;
                JobRegistry.Submit(id, "t", () => false);
                if (i < 100) JobRegistry.Complete(id, MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", i } }));
            }
            Assert.LessOrEqual(JobRegistry.Count, 100);
            // The still-pending ones survive the cap.
            Assert.AreEqual("queued", JobRegistry.Describe("job104")["state"]);
        }

        // ── One state enum, one authoritative terminal flag ───

        [Test]
        public void EveryDescribedState_IsAJobState_AndTerminalFollowsIt()
        {
            var seen = new HashSet<string>();
            void Check(Dictionary<string, object> d, string label)
            {
                var state = (string)d["state"];
                CollectionAssert.Contains(JobStates.All, state, label);
                Assert.AreEqual(JobStates.IsTerminal(state), d["terminal"], label);
                seen.Add(state);
            }

            JobRegistry.Submit("q", "t", () => false);
            JobRegistry.Submit("r", "t", () => true);
            JobRegistry.Submit("ok", "t", () => false);
            JobRegistry.Complete("ok", ResultFrame("ok", new Dictionary<string, object> { { "x", 1L } }));
            JobRegistry.Submit("bad", "t", () => false);
            JobRegistry.Complete("bad", MiniJSON.Serialize(new Dictionary<string, object> { { "id", "bad" }, { "error", "boom" }, { "code", "TOOL_EXCEPTION" } }));
            JobRegistry.Submit("c", "t", () => false);
            JobRegistry.MarkCanceled("c");
            JobRegistry.Submit("menu", "execute_menu_item", () => true, MenuParams());
            foreach (var id in new[] { "q", "r", "ok", "bad", "c", "menu" }) Check(JobRegistry.Describe(id), id);
            foreach (var row in JobRegistry.List()) Check((Dictionary<string, object>)row, "list row");

            JobRegistry.ResetForTests(); // a domain reload: memory is gone, the status files stay
            JobRegistry.AdoptInterrupted(System.DateTime.UtcNow);
            Check(JobRegistry.Describe("menu"), "adopted"); // reloading
            Check(JobRegistry.Describe("q"), "cut off without params"); // interrupted

            CollectionAssert.AreEquivalent(JobStates.All, seen, "every job state is reachable, and no other is reported");
            var both = new List<string>(JobStates.Pending);
            both.AddRange(JobStates.Terminal);
            CollectionAssert.AreEquivalent(JobStates.All, both, "pending and terminal split the states");
        }

        [Test]
        public void DetachAck_IsAJobDescription_QueuedAndNotTerminal()
        {
            var ack = MCPServer.DetachAck("req-1", "run_command");
            Assert.AreEqual("req-1", ack["jobId"]);
            Assert.AreEqual("run_command", ack["tool"]);
            Assert.AreEqual(JobStates.Queued, ack["state"]);
            Assert.AreEqual(false, ack["terminal"]);
            StringAssert.Contains("unity_job", (string)ack["note"]);
        }
    }
}
