#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

namespace UnityMCP.Tests
{
    // The registry is static; every test starts from an empty table and
    // leaves it empty so waits never leak across tests (or into a live
    // MCPServer session running in the same editor).
    public class WaitRegistryTests
    {
        [SetUp]
        public void SetUp()
        {
            WaitRegistry.ResetForTests();
            WaitFixture.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            WaitRegistry.ResetForTests();
            WaitFixture.Reset();
        }

        private static WaitCondition Cond(string member = "UnityMCP.Tests.WaitFixture.Counter", object value = null)
        {
            var raw = new Dictionary<string, object> { { "member", member }, { "value", value ?? 1L } };
            Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var cond, out var error), error);
            return cond;
        }

        private static WaitJob NewJob(int timeoutMs = 60_000) =>
            new WaitJob(Cond(), timeoutMs, 100, false, false, null);

        private static WaitJob Register(int timeoutMs = 60_000)
        {
            var job = NewJob(timeoutMs);
            Assert.IsTrue(WaitRegistry.TryRegister(job, out var error), error != null ? error["error"].ToString() : null);
            return job;
        }

        [Test]
        public void Register_AssignsUniqueIds_AndTracksActive()
        {
            Assert.IsFalse(WaitRegistry.HasActiveWaits);
            var a = Register();
            var b = Register();
            Assert.IsNotNull(a.Id);
            Assert.AreNotEqual(a.Id, b.Id);
            Assert.IsTrue(a.Registered);
            Assert.IsTrue(WaitRegistry.HasActiveWaits);
            Assert.AreEqual(2, WaitRegistry.ActiveCount);
            Assert.AreSame(a, WaitRegistry.Find(a.Id));
            Assert.IsNull(WaitRegistry.Find("wait-nope"));
            Assert.IsNull(WaitRegistry.Find(null));
        }

        [Test]
        public void Register_CapsActiveWaitsAtEight()
        {
            var jobs = new List<WaitJob>();
            for (var i = 0; i < WaitRegistry.MaxActive; i++) jobs.Add(Register());
            Assert.AreEqual(WaitRegistry.MaxActive, WaitRegistry.ActiveCount);

            var ninth = NewJob();
            Assert.IsFalse(WaitRegistry.TryRegister(ninth, out var error));
            Assert.IsNotNull(error);
            Assert.AreEqual(WaitRegistry.TooManyWaitsCode, error["code"]);
            Assert.IsTrue(ToolError.IsError(error, out var code));
            Assert.AreEqual("TOO_MANY_WAITS", code);
            StringAssert.Contains("cancel", error["suggestion"].ToString());
            Assert.AreEqual(WaitRegistry.MaxActive, ((List<object>)error["activeWaits"]).Count);
            Assert.IsNull(ninth.Id);
            Assert.IsFalse(ninth.Registered);

            // Finishing one frees a slot.
            Assert.IsTrue(jobs[0].Resolve(WaitStates.Met));
            Assert.AreEqual(WaitRegistry.MaxActive - 1, WaitRegistry.ActiveCount);
            Assert.IsTrue(WaitRegistry.TryRegister(ninth, out _));
            Assert.AreEqual(WaitRegistry.MaxActive, WaitRegistry.ActiveCount);
        }

        [Test]
        public void Resolve_DecrementsActiveOnlyOnce()
        {
            var job = Register();
            Assert.IsTrue(job.Resolve(WaitStates.TimedOut));
            Assert.IsFalse(job.Resolve(WaitStates.Canceled));
            Assert.IsFalse(job.Resolve(WaitStates.Met));
            Assert.AreEqual(0, WaitRegistry.ActiveCount);
            Assert.IsFalse(WaitRegistry.HasActiveWaits);
            Assert.AreEqual(WaitStates.TimedOut, job.State);
        }

        [Test]
        public void TerminalResults_AreRetainedUpTo32_PrunedOldestFirst()
        {
            var ids = new List<string>();
            for (var i = 0; i < WaitRegistry.MaxRetained + 5; i++)
            {
                var job = Register();
                ids.Add(job.Id);
                job.Resolve(WaitStates.Met);
            }
            // Pruning runs when a NEW wait registers (never on resolve), so the
            // table can hold MaxRetained terminal results plus the wait that
            // was just registered — and a session that never submits again
            // keeps everything it has.
            Assert.AreEqual(WaitRegistry.MaxRetained + 1, WaitRegistry.Snapshot().Count);

            var trigger = Register();
            var snapshot = WaitRegistry.Snapshot();
            Assert.AreEqual(WaitRegistry.MaxRetained, snapshot.Count(j => j.IsTerminal));
            Assert.AreEqual(WaitRegistry.MaxRetained + 1, snapshot.Count);
            // The five oldest are gone, the newest terminal ones survive.
            for (var i = 0; i < 5; i++) Assert.IsNull(WaitRegistry.Find(ids[i]));
            for (var i = 5; i < ids.Count; i++) Assert.IsNotNull(WaitRegistry.Find(ids[i]));
            Assert.AreSame(trigger, WaitRegistry.Find(trigger.Id));
        }

        [Test]
        public void Prune_NeverDropsActiveWaits()
        {
            var active = Register();
            for (var i = 0; i < WaitRegistry.MaxRetained + 3; i++)
                Register().Resolve(WaitStates.Failed, "x");
            Register();
            Assert.AreSame(active, WaitRegistry.Find(active.Id));
            Assert.AreEqual(WaitStates.Pending, active.State);
            Assert.AreEqual(2, WaitRegistry.ActiveCount);
        }

        [Test]
        public void InterruptAll_MarksActiveWaitsInterrupted_LeavesTerminalOnes()
        {
            var a = Register();
            var b = Register();
            var done = Register();
            done.Resolve(WaitStates.Met);

            WaitRegistry.InterruptAll("exiting play mode");

            Assert.AreEqual(WaitStates.Interrupted, a.State);
            Assert.AreEqual(WaitStates.Interrupted, b.State);
            StringAssert.Contains("exiting play mode", a.Error);
            Assert.AreEqual(WaitStates.Met, done.State);
            Assert.IsNull(done.Error);
            Assert.IsFalse(WaitRegistry.HasActiveWaits);
            Assert.AreEqual(0, WaitRegistry.ActiveCount);

            var r = a.ToResult();
            Assert.AreEqual("interrupted", r["state"]);
            Assert.AreEqual(false, r["met"]);
            Assert.AreEqual(false, r["timedOut"]);
            Assert.AreEqual(a.Id, r["waitId"]);
        }

        private static WaitJob RegisterCondition(string member, string op, object value)
        {
            var raw = new Dictionary<string, object> { { "member", member }, { "op", op } };
            if (op != "changed")
                raw["value"] = value;

            Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var cond, out var parseError), parseError);
            var job = new WaitJob(cond, 60_000, 100, false, false, null);
            Assert.IsTrue(WaitRegistry.TryRegister(job, out var error), error != null ? error["error"].ToString() : null);
            return job;
        }

        [Test]
        public void LeavingPlayMode_ReportsWaitsItSatisfiesAsMet_InterruptsTheRest()
        {
            var equalsFalse = RegisterCondition("UnityEditor.EditorApplication.isPlaying", "equals", false);
            var notEqualsTrue = RegisterCondition("UnityEditor.EditorApplication.isPlaying", "notEquals", true);
            var shortName = RegisterCondition("EditorApplication.isPlaying", "equals", "false");
            var willChange = RegisterCondition("UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode", "equals", false);
            var equalsTrue = RegisterCondition("UnityEditor.EditorApplication.isPlaying", "equals", true);
            var counter = Register();

            WaitRegistry.OnPlayModeStateChanged(PlayModeStateChange.ExitingPlayMode);

            var spared = new[] { equalsFalse, notEqualsTrue, shortName, willChange };
            foreach (var job in spared)
            {
                Assert.AreEqual(WaitStates.Pending, job.State, job.Condition.Member + " " + job.Condition.OpName);
                Assert.IsTrue(job.AwaitsEditMode);
            }

            foreach (var job in new[] { equalsTrue, counter })
            {
                Assert.AreEqual(WaitStates.Interrupted, job.State, job.Condition.Member + " " + job.Condition.OpName);
                Assert.AreEqual("interrupted: exiting play mode", job.Error);
                Assert.AreEqual(false, job.ToResult()["met"]);
            }

            Assert.AreEqual(spared.Length, WaitRegistry.ActiveCount);

            // EditMode tests run outside play mode, so isPlaying reads false here as it does after a real exit.
            WaitRegistry.OnPlayModeStateChanged(PlayModeStateChange.EnteredEditMode);

            foreach (var job in spared)
            {
                var r = job.ToResult();
                Assert.AreEqual("met", r["state"], job.Condition.Member + " " + job.Condition.OpName);
                Assert.AreEqual(true, r["met"]);
                Assert.AreEqual(false, r["value"]);
                Assert.IsFalse(r.ContainsKey("error"));
                Assert.IsFalse(job.AwaitsEditMode);
            }

            Assert.IsFalse(WaitRegistry.HasActiveWaits);
        }

        [Test]
        public void LeavingPlayMode_ChangedWaitThatSawEditMode_IsInterrupted()
        {
            // Started in edit mode: the first poll observes isPlaying false, so leaving play mode changes nothing.
            var changed = RegisterCondition("UnityEditor.EditorApplication.isPlaying", "changed", null);
            Assert.IsFalse(changed.PollOnce());
            Assert.AreEqual(false, changed.InitialValue);

            WaitRegistry.OnPlayModeStateChanged(PlayModeStateChange.ExitingPlayMode);

            Assert.AreEqual(WaitStates.Interrupted, changed.State);
            Assert.AreEqual("interrupted: exiting play mode", changed.Error);
        }

        [Test]
        public void EnteringPlayMode_InterruptsNothing()
        {
            var counter = Register();
            WaitRegistry.OnPlayModeStateChanged(PlayModeStateChange.ExitingEditMode);
            WaitRegistry.OnPlayModeStateChanged(PlayModeStateChange.EnteredPlayMode);
            Assert.AreEqual(WaitStates.Pending, counter.State);
            Assert.IsFalse(counter.AwaitsEditMode);
        }

        [Test]
        public void ReadsEditorPlayState_OnlyStaticPlayStateReads()
        {
            bool ReadsPlayState(Dictionary<string, object> raw)
            {
                Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var cond, out var error), error);
                return new WaitConditionEvaluator(cond).ReadsEditorPlayState();
            }

            Assert.IsTrue(ReadsPlayState(new Dictionary<string, object> { { "member", "UnityEditor.EditorApplication.isPlaying" }, { "value", false } }));
            Assert.IsTrue(ReadsPlayState(new Dictionary<string, object> { { "member", "EditorApplication.isPlayingOrWillChangePlaymode" }, { "value", false } }));
            Assert.IsFalse(ReadsPlayState(new Dictionary<string, object> { { "member", "UnityEditor.EditorApplication.isPaused" }, { "value", false } }));
            Assert.IsFalse(ReadsPlayState(new Dictionary<string, object> { { "member", "MyGame.EditorApplication.isPlaying" }, { "value", false } }));
            Assert.IsFalse(ReadsPlayState(new Dictionary<string, object> { { "member", "isPlaying" }, { "findType", "MyGame.Match" }, { "value", false } }));
        }

        [Test]
        public void CancelAfterTerminal_ReturnsRealState()
        {
            WaitFixture.Counter = 1;
            var job = Register();
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual(WaitStates.Met, job.State);

            var args = new Dictionary<string, object> { { "action", "cancel" }, { "waitId", job.Id } };
            var result = (Dictionary<string, object>)WaitTools.WaitFor(args);
            Assert.AreEqual("met", result["state"]);
            Assert.AreEqual(true, result["met"]);
            Assert.IsFalse(result.ContainsKey("error"));
        }

        [Test]
        public void CancelActive_ResolvesCanceled()
        {
            var job = Register();
            var result = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object> { { "action", "cancel" }, { "waitId", job.Id } });
            Assert.AreEqual("canceled", result["state"]);
            Assert.AreEqual(false, result["met"]);
            StringAssert.Contains("canceled", result["error"].ToString());
            Assert.AreEqual(WaitStates.Canceled, job.State);
            Assert.IsFalse(WaitRegistry.HasActiveWaits);
        }

        [Test]
        public void Status_UnknownId_IsNotFound()
        {
            var result = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object> { { "action", "status" }, { "waitId", "wait-unknown" } });
            Assert.AreEqual("not_found", result["state"]);
            Assert.AreEqual(false, result["met"]);
            Assert.AreEqual("wait-unknown", result["waitId"]);
            Assert.IsTrue(result.ContainsKey("error"));

            var missing = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object> { { "action", "status" } });
            Assert.IsTrue(ToolError.IsError(missing, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
        }

        [Test]
        public void Status_ReturnsCurrentResult()
        {
            var job = Register();
            var pending = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object> { { "action", "status" }, { "waitId", job.Id } });
            Assert.AreEqual("pending", pending["state"]);
            Assert.AreEqual(job.Id, pending["waitId"]);

            WaitFixture.Counter = 1;
            job.PollOnce();
            var met = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object> { { "action", "status" }, { "waitId", job.Id } });
            Assert.AreEqual("met", met["state"]);
            Assert.AreEqual(1L, met["value"]);
        }

        [Test]
        public void List_ShowsAllKnownWaits()
        {
            var a = Register();
            var b = Register();
            b.Resolve(WaitStates.Met);
            var result = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object> { { "action", "list" } });
            var waits = (List<object>)result["waits"];
            Assert.AreEqual(2, waits.Count);
            Assert.AreEqual(1L, result["active"]);
            Assert.AreEqual((long)WaitRegistry.MaxActive, result["maxActive"]);
            var rowA = (Dictionary<string, object>)waits[0];
            Assert.AreEqual(a.Id, rowA["waitId"]);
            Assert.AreEqual("pending", rowA["state"]);
            Assert.AreEqual("UnityMCP.Tests.WaitFixture.Counter", rowA["member"]);
            Assert.IsTrue(rowA.ContainsKey("elapsedMs"));
            Assert.AreEqual("met", ((Dictionary<string, object>)waits[1])["state"]);
        }

        [Test]
        public void WaitFor_AsyncAlreadyMet_ReturnsMetWithWaitId()
        {
            WaitFixture.Counter = 7;
            var args = new Dictionary<string, object>
            {
                { "action", "wait" },
                { "async", true },
                { "condition", new Dictionary<string, object> { { "member", "UnityMCP.Tests.WaitFixture.Counter" }, { "value", 7L } } }
            };
            var result = (Dictionary<string, object>)WaitTools.WaitFor(args);
            Assert.AreEqual("met", result["state"]);
            Assert.AreEqual(7L, result["value"]);
            Assert.IsTrue(result.ContainsKey("waitId"));
            Assert.IsFalse(WaitRegistry.HasActiveWaits);
            Assert.AreEqual(WaitStates.Met, WaitRegistry.Find(result["waitId"].ToString()).State);
        }

        [Test]
        public void WaitFor_RejectsBadArguments()
        {
            var noCondition = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object> { { "action", "wait" } });
            Assert.IsTrue(ToolError.IsError(noCondition, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);

            var badCondition = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object>
            {
                { "action", "wait" },
                { "condition", new Dictionary<string, object> { { "member", "Counter" }, { "value", 1L } } }
            });
            Assert.IsTrue(ToolError.IsError(badCondition, out code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);

            var nanTimeout = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object>
            {
                { "action", "wait" },
                { "timeoutSeconds", double.NaN },
                { "condition", new Dictionary<string, object> { { "member", "UnityMCP.Tests.WaitFixture.Counter" }, { "value", 1L } } }
            });
            Assert.IsTrue(ToolError.IsError(nanTimeout, out code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);

            var badOnMet = (Dictionary<string, object>)WaitTools.WaitFor(new Dictionary<string, object>
            {
                { "action", "wait" },
                { "onMet", "capture" },
                { "condition", new Dictionary<string, object> { { "member", "UnityMCP.Tests.WaitFixture.Counter" }, { "value", 1L } } }
            });
            Assert.IsTrue(ToolError.IsError(badOnMet, out code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);

            // None of the rejected calls registered a wait.
            Assert.AreEqual(0, WaitRegistry.Snapshot().Count);
        }

        [Test]
        public void TryReadNumber_AcceptsScalars_RejectsNonFinite()
        {
            var args = new Dictionary<string, object> { { "a", 2.5 }, { "b", 3L }, { "c", "4" }, { "d", double.PositiveInfinity }, { "e", "x" } };
            Assert.IsTrue(WaitTools.TryReadNumber(args, "a", 0, out var a, out _));
            Assert.AreEqual(2.5, a);
            Assert.IsTrue(WaitTools.TryReadNumber(args, "b", 0, out var b, out _));
            Assert.AreEqual(3.0, b);
            Assert.IsTrue(WaitTools.TryReadNumber(args, "c", 0, out var c, out _));
            Assert.AreEqual(4.0, c);
            Assert.IsTrue(WaitTools.TryReadNumber(args, "missing", 30, out var m, out _));
            Assert.AreEqual(30.0, m);
            Assert.IsFalse(WaitTools.TryReadNumber(args, "d", 0, out _, out var err));
            StringAssert.Contains("finite", err);
            Assert.IsFalse(WaitTools.TryReadNumber(args, "e", 0, out _, out err));
            Assert.IsNotNull(err);
        }

        [Test]
        public void TryParseFollowUp_Shapes()
        {
            Assert.IsTrue(WaitTools.TryParseFollowUp(new Dictionary<string, object>(), out var none, out _));
            Assert.IsNull(none);

            var empty = new Dictionary<string, object> { { "onMet", new Dictionary<string, object>() } };
            Assert.IsTrue(WaitTools.TryParseFollowUp(empty, out var emptyFollowUp, out _));
            Assert.IsNull(emptyFollowUp);

            var full = new Dictionary<string, object>
            {
                { "onMet", new Dictionary<string, object>
                    {
                        { "pause", true },
                        { "capture", new Dictionary<string, object> { { "view", "game" }, { "outputPath", "Shots/a.png" } } }
                    }
                }
            };
            Assert.IsTrue(WaitTools.TryParseFollowUp(full, out var followUp, out _));
            Assert.IsTrue(followUp.Pause);
            Assert.AreEqual("game", followUp.Capture["view"]);
            Assert.AreEqual("Shots/a.png", followUp.Capture["outputPath"]);

            var badCapture = new Dictionary<string, object> { { "onMet", new Dictionary<string, object> { { "capture", "scene" } } } };
            Assert.IsFalse(WaitTools.TryParseFollowUp(badCapture, out _, out var error));
            StringAssert.Contains("capture", error);
        }
    }
}

#endif
