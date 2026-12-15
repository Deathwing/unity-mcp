// EditorBusyTests — known busy work versus a stall:
// the shared classifier, the main-thread pump, the heartbeat, the play-mode
// transition marker and the relay's give-up policy.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class EditorBusyTests
    {
        private IDisposable _quietWatchdog;
        private IDisposable _quietPump;

        [SetUp]
        public void SetUp()
        {
            _quietWatchdog = EditorModalWatchdog.SuppressProductionForTests();
            _quietPump = MainThreadPump.SuppressTimerPumpsForTests();
            ResetHealth();
        }

        [TearDown]
        public void TearDown()
        {
            ResetHealth();
            PlayModeTransitionMarker.SetForTests(null, DateTime.UtcNow);
            _quietPump?.Dispose();
            _quietWatchdog?.Dispose();
        }

        private static void ResetHealth()
        {
            EditorHealth.MainThreadStalled = false;
            EditorHealth.HeartbeatStalled = false;
            EditorHealth.PumpBusy = null;
            EditorHealth.HeartbeatBusy = null;
            EditorHealth.PumpStallContext = null;
            EditorHealth.HeartbeatStallContext = null;
        }

        private static EditorStateSnapshot Idle(long ageMs = 0) => new EditorStateSnapshot { Settled = true, Sampled = true, AgeMs = ageMs };

        private static ActiveWork Call(string tool, string id, bool sync = false, long progressAgeMs = -1, bool detached = true, long elapsedMs = 130_000) =>
            new ActiveWork { Kind = ActiveWork.McpTool, Tool = tool, JobId = id, InSyncSection = sync, ProgressAgeMs = progressAgeMs, Detached = detached, ElapsedMs = elapsedMs, State = "executing" };

        private static BusyVerdict Classify(long blockedMs, List<ActiveWork> calls = null, EditorStateSnapshot? snapshot = null, string longOp = "",
            string transition = null, long transitionMs = 0, List<ActiveWork> resuming = null) =>
            EditorBusy.Classify(new BusyInputs
            {
                Snapshot = snapshot ?? Idle(blockedMs),
                LongOperation = longOp,
                Calls = calls,
                Resuming = resuming,
                TransitionKind = transition,
                TransitionMs = transitionMs,
                BlockedForMs = blockedMs
            });

        [Test]
        public void WelcomeServesCurrentCatalogWhileTheEditorThreadCannotPump()
        {
            var previous = ToolDenylist.TestOverride;
            try
            {
                ToolDenylist.TestOverride = new HashSet<string>();
                var first = MCPServer.BuildWelcome(null);
                string hash = (string)first["toolsHash"];
                Assert.That(hash, Has.Length.EqualTo(16));
                Assert.AreEqual(MiniJSON.Serialize(ToolRegistry.GetToolsMetadata()), MiniJSON.Serialize(first["tools"]));

                // Occupy the Editor thread until the welcome builder has served
                // both a new client and a client with a matching cache.
                var request = System.Threading.Tasks.Task.Run(() =>
                    new[] { MCPServer.BuildWelcome(null), MCPServer.BuildWelcome(hash) });
                Assert.IsTrue(request.Wait(2000), "Welcome waited for an Editor update.");
                Assert.AreSame(first["tools"], request.Result[0]["tools"]);
                Assert.AreEqual(hash, request.Result[0]["toolsHash"]);
                Assert.AreEqual(hash, request.Result[1]["toolsHash"]);
                Assert.IsFalse(request.Result[1].ContainsKey("tools"));
                Assert.IsFalse(request.Result[1].ContainsKey("toolsError"));

                ToolDenylist.TestOverride = new HashSet<string> { "run_command" };
                var filtered = System.Threading.Tasks.Task.Run(() => MCPServer.BuildWelcome(hash));
                Assert.IsTrue(filtered.Wait(2000), "Policy change waited for the Editor thread.");
                var next = filtered.Result;
                Assert.AreNotEqual(hash, next["toolsHash"]);
                var tools = (List<object>)((Dictionary<string, object>)next["tools"])["tools"];
                Assert.IsFalse(tools.Any(t => (string)((Dictionary<string, object>)t)["name"] == "run_command"));
                Assert.IsTrue(ToolDenylist.IsDisabled("run_command"));
                ToolRegistry.Reload();
                var reloaded = MCPServer.BuildWelcome(null);
                Assert.AreNotSame(next["tools"], reloaded["tools"], "Rediscovery must invalidate the previous snapshot.");
                ToolDenylist.TestOverride = new HashSet<string>();
                Assert.AreEqual(hash, MCPServer.BuildWelcome(null)["toolsHash"]);
            }
            finally { ToolDenylist.TestOverride = previous; }
        }

        [TestCase(3, false)]
        [TestCase(2, true)]
        [TestCase(null, false)]
        public void RefusedHandshakeReportsAdmissionSampleWithoutToolMetadata(int? occupied, bool reservedSlot)
        {
            var reply = MCPServer.CapacityRefusal("retry", occupied, reservedSlot);
            var capacity = (Dictionary<string, object>)reply["clientCapacity"];
            Assert.AreEqual("EDITOR_CLIENT_LIMIT", reply["code"]);
            Assert.That((int)capacity["limit"], Is.GreaterThan(0));
            Assert.IsNotEmpty((string)capacity["source"]);
            Assert.AreEqual(occupied.HasValue, capacity.ContainsKey("occupied"));
            if (occupied.HasValue) Assert.AreEqual(occupied.Value, capacity["occupied"]);
            Assert.AreEqual(reservedSlot, reply.ContainsKey("reservedSlot"));
            if (reservedSlot) Assert.AreEqual(true, reply["reservedSlot"]);
            Assert.IsFalse(reply.ContainsKey("tools"));
            Assert.IsFalse(reply.ContainsKey("toolsHash"));
        }

        [Test]
        public void Classify_ACallInItsSynchronousSection_IsStrong_AndNeverEscalates()
        {
            var v = Classify(600_000, new List<ActiveWork> { Call("run_command", "oig-1350", sync: true) });
            Assert.AreEqual(BusyEvidence.Strong, v.Evidence);
            Assert.IsTrue(v.Known);
            StringAssert.Contains("run_command", v.Summary);
            StringAssert.Contains("oig-1350", v.Summary);
            StringAssert.Contains("2m10s", v.Summary);
            StringAssert.DoesNotContain("modal", v.Summary, "known work never gets modal advice");
            StringAssert.DoesNotContain("ask the user", v.Summary);
            var work = (List<object>)v.ToDict()["activeWork"];
            Assert.AreEqual("oig-1350", ((Dictionary<string, object>)work[0])["jobId"]);
        }

        [Test]
        public void Classify_FreshProgress_IsStrong_StaleProgressIsWeak()
        {
            Assert.AreEqual(BusyEvidence.Strong, Classify(90_000, new List<ActiveWork> { Call("run_command", "a", progressAgeMs: 2_000) }).Evidence);
            var stale = Classify(90_000, new List<ActiveWork> { Call("run_command", "a", progressAgeMs: 60_000) });
            Assert.AreEqual(BusyEvidence.Weak, stale.Evidence);
            Assert.IsTrue(stale.Escalated);
        }

        [Test]
        public void Classify_AnAsyncCallInFlight_IsWeak_KnownUntilTheBound_ThenStalledNamingIt()
        {
            // A detached runner whose heavy work runs between awaits.
            var calls = new List<ActiveWork> { Call("execute_menu_item", "xrk-6713") };
            var early = Classify(8_000, calls);
            Assert.AreEqual(BusyEvidence.Weak, early.Evidence);
            Assert.IsTrue(early.Known);
            StringAssert.Contains("execute_menu_item", early.Summary);

            var late = Classify(EditorBusy.WeakBoundMs + 1, calls);
            Assert.IsFalse(late.Known, "a modal or a hang must still surface");
            Assert.IsTrue(late.Escalated);
            StringAssert.Contains("xrk-6713", late.Summary);
            StringAssert.Contains("unity_job", late.Summary);
        }

        [Test]
        public void Classify_LongOperation_Compiling_Importing_AreStrong()
        {
            Assert.AreEqual(BusyEvidence.Strong, Classify(300_000, longOp: "build").Evidence);
            StringAssert.Contains("build", Classify(300_000, longOp: "build").Summary);
            var compiling = Idle(44_578); compiling.IsCompiling = true;
            Assert.AreEqual(BusyEvidence.Strong, Classify(300_000, snapshot: compiling).Evidence);
            var importing = Idle(300_000); importing.IsUpdating = true;
            Assert.AreEqual(BusyEvidence.Strong, Classify(300_000, snapshot: importing).Evidence);
        }

        [Test]
        public void CompilationProgress_NamesLiveWorkAndPreservesActionableModals()
        {
            var dialog = new ModalDialogInfo { Source = "win32", Title = "Compiling Scripts", Message = "Compiling C# (Assembly-CSharp)" };
            Assert.IsTrue(dialog.IsCompilerProgress);
            dialog.Buttons.Add(new ModalButtonInfo { Label = "Enter Safe Mode" });
            Assert.IsFalse(dialog.IsCompilerProgress);
            dialog.Buttons.Clear();
            dialog.Message = "There are compiler errors";
            Assert.IsFalse(dialog.IsCompilerProgress);

            var snapshot = Idle(300_000);
            snapshot.IsCompiling = true;
            Assert.AreEqual(BusyEvidence.None, Classify(300_000, snapshot: snapshot).Evidence);
            Assert.AreEqual(HeartbeatVerdict.Stalled, HeartbeatMonitor.Evaluate(snapshot, ""));
            snapshot.CompilerProgress = true;
            Assert.AreEqual(BusyEvidence.Strong, Classify(300_000, snapshot: snapshot).Evidence);
            Assert.AreEqual(EditorStates.Compiling, EditorStateModel.Derive(snapshot, false, true));
            Assert.AreEqual(EditorStates.BlockedByDialog, EditorStateModel.Derive(snapshot, true, true));
        }

        [Test]
        public void Classify_PlayModeTransition_IsStrongUpToItsBound()
        {
            // Play-mode entry is known work, not an unexplained stall.
            var v = Classify(10_094, transition: PlayModeTransitionMarker.Entering, transitionMs: 10_094);
            Assert.AreEqual(BusyEvidence.Strong, v.Evidence);
            StringAssert.Contains("entering play mode", v.Summary);

            var willChange = Idle(20_000); willChange.WillChangePlaymode = true;
            Assert.AreEqual(BusyEvidence.Strong, Classify(20_000, snapshot: willChange).Evidence, "the snapshot covers a missed marker");

            var expired = Classify(EditorBusy.TransitionBoundMs + 10_000, transition: PlayModeTransitionMarker.Entering, transitionMs: EditorBusy.TransitionBoundMs + 10_000);
            Assert.IsTrue(expired.Escalated);
            StringAssert.Contains("play-mode transition has not finished", expired.Summary);
        }

        [Test]
        public void Classify_ResumingDetachedJob_IsNamed()
        {
            // During the play-mode reload the smoke job exists only as an adopted record.
            var resuming = new List<ActiveWork> { new ActiveWork { Kind = ActiveWork.DetachedJob, State = "resuming", Tool = "execute_menu_item", JobId = "xrk-6713", Detached = true } };
            var v = Classify(6_000, resuming: resuming, transition: PlayModeTransitionMarker.Entering, transitionMs: 6_000);
            Assert.IsTrue(v.Known);
            StringAssert.Contains("xrk-6713", v.Summary);
            StringAssert.Contains("entering play mode", v.Summary);
        }

        [Test]
        public void Classify_Nothing_IsNotKnown()
        {
            var v = Classify(8_000);
            Assert.AreEqual(BusyEvidence.None, v.Evidence);
            Assert.IsFalse(v.Known);
        }

        // ── play-mode transition marker ─────────────────────────────

        [Test]
        public void Transition_Entering_ClearsAfterTheFirstFrameInPlayMode()
        {
            var t = new PlayModeTransitionMarker.Tracker();
            Assert.IsFalse(t.Observe(PlayModeTransitionMarker.Entering, false, true, 100), "still in edit mode, about to enter");
            Assert.IsFalse(t.Observe(PlayModeTransitionMarker.Entering, true, true, 100), "first update in play mode");
            Assert.IsFalse(t.Observe(PlayModeTransitionMarker.Entering, true, true, 100), "the player loop has not run a frame yet (Start pending)");
            Assert.IsTrue(t.Observe(PlayModeTransitionMarker.Entering, true, true, 101));
        }

        [Test]
        public void Transition_Exiting_ClearsInEditMode_AndAnAbortedEntryClearsToo()
        {
            var exit = new PlayModeTransitionMarker.Tracker();
            Assert.IsFalse(exit.Observe(PlayModeTransitionMarker.Exiting, true, false, 50));
            Assert.IsFalse(exit.Observe(PlayModeTransitionMarker.Exiting, false, false, 50));
            Assert.IsTrue(exit.Observe(PlayModeTransitionMarker.Exiting, false, false, 50));

            var aborted = new PlayModeTransitionMarker.Tracker();
            var cleared = false;
            for (var i = 0; i < 20 && !cleared; i++) cleared = aborted.Observe(PlayModeTransitionMarker.Entering, false, false, 1);
            Assert.IsTrue(cleared, "play mode was refused (compile errors): the marker must not linger");
        }

        [Test]
        public void Transition_PausedOnEntry_ClearsWithoutAFrame()
        {
            var t = new PlayModeTransitionMarker.Tracker();
            var cleared = false;
            for (var i = 0; i < 25 && !cleared; i++) cleared = t.Observe(PlayModeTransitionMarker.Entering, true, true, 7);
            Assert.IsTrue(cleared);
        }

        // ── main-thread pump ────────────────────────────────────────

        private sealed class RecordingContext : SynchronizationContext
        {
            public readonly List<Action> Posted = new List<Action>();
            public override void Post(SendOrPostCallback d, object state) => Posted.Add(() => d(state));
        }

        private static MainThreadPump Pump(RecordingContext ctx, Func<bool> relevant, Func<long, BusyVerdict> classify, Func<int> clock) =>
            new MainThreadPump(ctx, () => true, () => { }, hasStallRelevantWork: relevant, classify: classify, startTimer: false, clock: clock);

        [Test]
        public void Pump_KnownWork_PublishesBusyWith_NotAStall()
        {
            var now = 1_000;
            var ctx = new RecordingContext();
            var known = Classify(6_000, new List<ActiveWork> { Call("run_command", "oig-1350", sync: true) });
            using (var pump = Pump(ctx, () => true, _ => known, () => now))
            {
                pump.TickOnce();
                Assert.AreEqual(1, ctx.Posted.Count);
                now += 6_000;
                pump.TickOnce();
                Assert.IsFalse(EditorHealth.MainThreadStalled, "an executing MCP call is not a stall");
                Assert.AreSame(known, EditorHealth.PumpBusy);
                Assert.AreSame(known, EditorHealth.Busy);
                Assert.AreEqual(EditorStates.Ready, EditorStateModel.DeriveCurrent(Idle()));

                ctx.Posted[0]();
                Assert.IsNull(EditorHealth.PumpBusy, "the drain ran: nothing holds the main thread any more");
            }
        }

        [Test]
        public void Pump_NothingKnown_IsAStall_AndAnEscalatedVerdictNamesTheWork()
        {
            var now = 1_000;
            var ctx = new RecordingContext();
            using (var pump = Pump(ctx, () => true, _ => Classify(6_000), () => now))
            {
                pump.TickOnce();
                now += 6_000;
                pump.TickOnce();
                Assert.IsTrue(EditorHealth.MainThreadStalled);
                Assert.IsNull(EditorHealth.Busy);
            }
            ResetHealth();

            var escalated = Classify(EditorBusy.WeakBoundMs + 1, new List<ActiveWork> { Call("run_command", "job-9") });
            using (var pump = Pump(ctx, () => true, _ => escalated, () => now))
            {
                pump.TickOnce();
                now += 40_000;
                pump.TickOnce();
                Assert.IsTrue(EditorHealth.MainThreadStalled);
                StringAssert.Contains("job-9", EditorHealth.Describe(), "the stall text names the in-flight job");
            }
        }

        [Test]
        public void Pump_HousekeepingOnly_NeverSetsAStall()
        {
            // After a play-mode reload ResumeDetachedJobs / handshake metadata
            // always wait behind the scene load; nobody waits on them.
            var now = 1_000;
            var ctx = new RecordingContext();
            using (var pump = Pump(ctx, () => false, _ => Classify(60_000), () => now))
            {
                pump.TickOnce();
                now += 60_000;
                pump.TickOnce();
                Assert.IsFalse(EditorHealth.MainThreadStalled);
                Assert.IsNull(EditorHealth.PumpBusy);
            }
        }

        // ── heartbeat ───────────────────────────────────────────────

        [Test]
        public void ProgressReportedForARequest_OutsideItsAsyncFlow_IsThatCallsProof()
        {
            // Test Framework callbacks run from its own update loop, where McpCancellation.CurrentRequestId is null.
            McpProgress.ClearFor(null);
            try
            {
                McpProgress.ReportFor("req-tests", "run_tests", "Fixture.SlowTest", 3, 10);
                var age = McpProgress.ExplicitAgeMs("req-tests");
                Assert.IsTrue(age >= 0 && age < EditorBusy.ProgressFreshMs, "fresh progress of the run_tests call");
                Assert.AreEqual(-1, McpProgress.ExplicitAgeMs("another-call"), "never credited to another call");
                Assert.AreEqual("Fixture.SlowTest", McpProgress.Describe("req-tests")["info"]);
                var verdict = EditorBusy.Classify(new BusyInputs
                {
                    BlockedForMs = EditorBusy.WeakBoundMs + 5_000,
                    Snapshot = Idle(EditorBusy.WeakBoundMs + 5_000),
                    Calls = new List<ActiveWork> { new ActiveWork { Kind = ActiveWork.McpTool, Tool = "run_tests", State = "executing", ProgressAgeMs = age } }
                });
                Assert.AreEqual(BusyEvidence.Strong, verdict.Evidence);
                Assert.IsFalse(verdict.Escalated, "a test run that reports progress is not escalated to a stall");
            }
            finally { McpProgress.ClearFor(null); }
        }

        [Test]
        public void LongOperationScope_NamesTheWork_ExemptsTheHeartbeat_AndRestoresTheSlot()
        {
            var before = LongOperations.Current;
            using (LongOperations.Scope("run_tests"))
            {
                Assert.AreEqual("run_tests", LongOperations.Current);
                Assert.AreEqual(HeartbeatVerdict.Exempt, HeartbeatMonitor.Evaluate(Idle(HeartbeatMonitor.StallAfterMs + 30_000), LongOperations.Current));
            }
            Assert.AreEqual(before, LongOperations.Current);
            var outer = LongOperations.Scope("build");
            var inner = LongOperations.Scope("asset_refresh");
            inner.Dispose();
            Assert.AreEqual("build", LongOperations.Current, "an inner scope puts the outer label back");
            outer.Dispose();
            Assert.AreEqual(before, LongOperations.Current);
        }

        [Test]
        public void Heartbeat_ExemptsAPlayModeTransitionUpToItsBound()
        {
            var entering = Idle(30_000); entering.WillChangePlaymode = true;
            Assert.AreEqual(HeartbeatVerdict.Exempt, HeartbeatMonitor.Evaluate(entering, ""));
            var stuck = Idle(EditorBusy.TransitionBoundMs + 10_000); stuck.WillChangePlaymode = true;
            Assert.AreEqual(HeartbeatVerdict.Stalled, HeartbeatMonitor.Evaluate(stuck, ""));
        }

        [Test]
        public void Heartbeat_StaleSnapshotExplainedByKnownWork_IsBusyNotStalled()
        {
            var snapshot = Idle(20_000);
            var known = Classify(20_000, transition: PlayModeTransitionMarker.Entering, transitionMs: 20_000);
            using (var dog = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false, heartbeat: true,
                       snapshot: () => snapshot, longOperation: () => "", nudge: () => { }, mcpWorkExecuting: () => false, knownWork: _ => known))
            {
                dog.RunOnce();
                Assert.IsFalse(EditorHealth.HeartbeatStalled, "entering play mode is not a stall");
                Assert.AreSame(known, EditorHealth.HeartbeatBusy);
            }

            var unknown = Classify(20_000);
            using (var dog = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false, heartbeat: true,
                       snapshot: () => snapshot, longOperation: () => "", nudge: () => { }, mcpWorkExecuting: () => false, knownWork: _ => unknown))
            {
                dog.RunOnce();
                Assert.IsTrue(EditorHealth.HeartbeatStalled);
                Assert.IsNull(EditorHealth.HeartbeatBusy);
            }
        }

        [Test]
        public void LongOperationScope_SameLabelsHaveDistinctOwners_AndDisposedAncestorsStayClosed()
        {
            var slot = new LongOperationSlot();
            string before = slot.Current;
            var outer = slot.Scope("build");
            var inner = slot.Scope("build");
            try
            {
                outer.Dispose();
                Assert.AreEqual("build", slot.Current, "an outer owner cannot close a same-labelled inner owner");
                inner.Dispose();
                Assert.AreEqual(before, slot.Current, "out-of-order disposal cannot resurrect the completed outer scope");
            }
            finally { inner.Dispose(); outer.Dispose(); }
        }

        [Test]
        public void LongOperationScope_ForeignWriteOfSameLabelIsNotClosedByTheOldOwner()
        {
            var slot = new LongOperationSlot();
            string before = slot.Current;
            var scope = slot.Scope("build");
            try
            {
                slot.Current = "build";
                scope.Dispose();
                Assert.AreEqual("build", slot.Current, "a direct writer owns its slot even when the text matches");
            }
            finally { scope.Dispose(); slot.Current = before; }
        }

        [Test]
        public void BuildPipelineScope_OneOwner_RequiresTheMatchingReport_AndPreservesNestedWork()
        {
            var slot = new LongOperationSlot();
            string before = slot.Current;
            using (var build = new BuildPipelineOperation(slot.Scope))
            {
                build.Started("owned-build");
                build.Started("owned-build");
                build.Completed("duplicate-or-unowned-build");
                Assert.IsTrue(build.Active, "an unrelated callback cannot complete the owned report");
                Assert.AreEqual("build", slot.Current);
                using (slot.Scope("build"))
                {
                    build.Completed("owned-build");
                    Assert.IsFalse(build.Active);
                    Assert.AreEqual("build", slot.Current, "postprocess cannot close nested same-labelled work");
                }
                Assert.AreEqual(before, slot.Current, "one duplicate callback must not leave a second scope behind");
            }
            Assert.AreEqual(int.MinValue, new BuildPipelineActivityStart().callbackOrder);
            Assert.AreEqual(int.MaxValue, new BuildPipelineActivityEnd().callbackOrder);
        }

        [Test]
        public void BuildPipelineScope_AbortedBuildClosesOnIdle_AndRetainsItsExistingOuterOwner()
        {
            var slot = new LongOperationSlot();
            string before = slot.Current;
            using (slot.Scope("run_tests"))
            using (var build = new BuildPipelineOperation(slot.Scope))
            {
                build.Started("aborted-build");
                build.Observe(true);
                Assert.IsTrue(build.Active);
                Assert.AreEqual("build", slot.Current);
                build.Observe(false);
                Assert.IsFalse(build.Active);
                Assert.AreEqual("run_tests", slot.Current);
                build.Started("aborted-build");
                build.Started("next-build");
                build.Completed("aborted-build");
                Assert.IsTrue(build.Active, "a late callback from the aborted build cannot close the next build");
                build.Completed("next-build");
                Assert.IsFalse(build.Active);
                Assert.AreEqual("run_tests", slot.Current, "idle recovery restores rather than closes the outer work");
            }
            Assert.AreEqual(before, slot.Current);
        }

        [Test]
        public void BuildPipelineScope_ExplainsStaleHeartbeat_ThenAnUnownedStallStillWarns()
        {
            var slot = new LongOperationSlot();
            string before = slot.Current;
            slot.Current = "";
            try
            {
                var snapshot = Idle(HeartbeatMonitor.StallAfterMs + EditorBusy.WeakBoundMs + 5_000);
                using (var build = new BuildPipelineOperation(slot.Scope))
                using (var dog = new EditorModalWatchdog(null, NativeDialogMode.Off, startTimer: false, heartbeat: true,
                           snapshot: () => snapshot, longOperation: () => slot.Current, nudge: () => { }, mcpWorkExecuting: () => false,
                           knownWork: age => Classify(age, longOp: slot.Current)))
                {
                    build.Started("known-synchronous-build");
                    dog.RunOnce();
                    Assert.IsFalse(EditorHealth.HeartbeatStalled, "known build work is not a warning or a hung-editor diagnosis");
                    Assert.IsNotNull(EditorHealth.HeartbeatBusy);
                    Assert.AreEqual(BusyEvidence.Strong, EditorHealth.HeartbeatBusy.Evidence);
                    StringAssert.Contains("build", EditorHealth.HeartbeatBusy.Summary);
                    UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
                    build.Completed("known-synchronous-build");
                    UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Warning,
                        new System.Text.RegularExpressions.Regex("\\[UnityMCP\\] Editor main thread has not ticked.*heartbeat"));
                    dog.RunOnce();
                    Assert.IsTrue(EditorHealth.HeartbeatStalled, "an unexplained stale main thread remains diagnosable after the build");
                    Assert.IsNull(EditorHealth.HeartbeatBusy);
                }
            }
            finally { slot.Current = before; }
        }

        // ── relay give-up policy ────────────────────────────────────

        [Test]
        public void Relay_ACallThatIsItselfExecuting_IsNeverQueuedBehindItself()
        {
            Assert.AreEqual(MCPServer.RelayGiveUp.KeepWaiting, MCPServer.DecideGiveUp(true, false, false, true, 0, 600_000, true));
            // …but a dialog still releases it, so manage_dialog stays reachable.
            Assert.AreEqual(MCPServer.RelayGiveUp.Dialog, MCPServer.DecideGiveUp(true, true, false, false, 16_000, 16_000, true));
        }

        [Test]
        public void Relay_QueuedBehindKnownWork_GetsAHandleAfterTheWindow()
        {
            Assert.AreEqual(MCPServer.RelayGiveUp.KeepWaiting, MCPServer.DecideGiveUp(false, false, false, true, 0, 10_000, true));
            Assert.AreEqual(MCPServer.RelayGiveUp.Busy, MCPServer.DecideGiveUp(false, false, false, true, 0, 16_000, true));
            Assert.AreEqual(MCPServer.RelayGiveUp.KeepWaiting, MCPServer.DecideGiveUp(false, false, false, true, 0, 16_000, false), "a resource read cannot become a job");
            Assert.AreEqual(MCPServer.RelayGiveUp.KeepWaiting, MCPServer.DecideGiveUp(false, false, false, false, 0, 60_000, true), "a slow queue alone is no reason");
            Assert.AreEqual(MCPServer.RelayGiveUp.Stalled, MCPServer.DecideGiveUp(false, false, true, false, 16_000, 16_000, true));
        }

        [Test]
        public void Relay_BusyFrame_CarriesAJobHandle_AndNoModalAdvice()
        {
            var busy = Classify(16_000, new List<ActiveWork> { Call("run_command", "oig-1350", sync: true) });
            var frame = (Dictionary<string, object>)MiniJSON.Deserialize(
                MCPServer.BuildGiveUpFrame("req-7", MCPServer.RelayGiveUp.Busy, executing: false, tracked: true, busy.Summary, busy, EditorStates.Ready));
            Assert.AreEqual("EDITOR_BUSY", frame["code"]);
            Assert.AreEqual("busy", frame["busyReason"]);
            Assert.AreEqual(false, frame["retryable"]);
            Assert.AreEqual(true, frame["queued"]);
            Assert.AreEqual("req-7", frame["jobId"]);
            var text = (string)frame["error"];
            StringAssert.Contains("oig-1350", text);
            StringAssert.Contains("unity_job", text);
            StringAssert.Contains("Do NOT re-send", text);
            StringAssert.DoesNotContain("modal", text);
            Assert.AreEqual("oig-1350", ((Dictionary<string, object>)((List<object>)frame["activeWork"])[0])["jobId"]);
            // A job now — the job's own state and the terminal flag; "state" stays the editor's.
            Assert.AreEqual(JobStates.Queued, frame["jobState"]);
            Assert.AreEqual(false, frame["terminal"]);
            Assert.AreEqual(EditorStates.Ready, frame["state"]);

            var dialog = (Dictionary<string, object>)MiniJSON.Deserialize(
                MCPServer.BuildGiveUpFrame("req-8", MCPServer.RelayGiveUp.Dialog, executing: true, tracked: true, "A modal dialog…", null, EditorStates.BlockedByDialog));
            Assert.AreEqual("blocked_by_dialog", dialog["busyReason"]);
            Assert.AreEqual(false, dialog["queued"]);
            Assert.AreEqual(true, dialog["executing"]);
            StringAssert.Contains("is still executing", (string)dialog["error"]);
            Assert.AreEqual(JobStates.Running, dialog["jobState"]);
            Assert.AreEqual(false, dialog["terminal"]);
        }

        [Test]
        public void Relay_UntrackedGiveUpFrame_CarriesNoJobFields()
        {
            var frame = (Dictionary<string, object>)MiniJSON.Deserialize(
                MCPServer.BuildGiveUpFrame("req-9", MCPServer.RelayGiveUp.Stalled, executing: false, tracked: false, "Stalled.", null, EditorStates.Stalled));
            Assert.AreEqual("stalled", frame["busyReason"]);
            Assert.AreEqual("stalled", frame["state"], "the editor's state");
            Assert.IsFalse(frame.ContainsKey("jobId"));
            Assert.IsFalse(frame.ContainsKey("jobState"));
            Assert.IsFalse(frame.ContainsKey("terminal"), "no job to describe: the call stays queued and still runs");
        }
    }
}
