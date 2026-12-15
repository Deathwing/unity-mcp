// CancelMarkersTests — a cancel outlives the domain reload that cuts its call
// off: the marker survives the reload (memory forgotten, status file kept),
// expires and is bounded, and the dispatch decision answers the bridge's
// re-send CANCELED instead of resuming or running it; a re-send canceled while
// queued never claims it "did NOT run" when an earlier domain started it; a
// canceled refresh_assets still names a script left at its temporary name.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class CancelMarkersTests
    {
        private string _previousDir;
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _previousDir = StatusFileStore.Directory;
            _tempDir = Path.Combine(Path.GetTempPath(), "unity-mcp-cancelmarkers-" + Guid.NewGuid().ToString("N"));
            StatusFileStore.Directory = _tempDir;
            CancelMarkers.ResetForTests();
            JobRegistry.ResetForTests();
        }

        [TearDown]
        public void TearDown()
        {
            CancelMarkers.ResetForTests();
            JobRegistry.ResetForTests();
            StatusFileStore.Directory = _previousDir;
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private static ExecutionLedger.Record Started(bool finished = false) =>
            new ExecutionLedger.Record { StartedUtc = DateTime.UtcNow.AddSeconds(-3), Finished = finished, Tool = "execute_menu_item", Signature = "sig" };

        private static CancelMarkers.Marker Marker(bool executing, DateTime? at = null, string signature = "sig") =>
            new CancelMarkers.Marker { RequestId = "r", Tool = "execute_menu_item", Signature = signature, WasExecuting = executing, CanceledUtc = at ?? DateTime.UtcNow };

        [Test]
        public void Marker_SurvivesADomainReload()
        {
            var now = DateTime.UtcNow;
            CancelMarkers.Record("req-1", "execute_menu_item", "sig", wasExecuting: true, now);
            CancelMarkers.ResetForTests(); // the domain reloads: only the status file is left
            var m = CancelMarkers.TryGet("req-1");
            Assert.IsNotNull(m);
            Assert.AreEqual("execute_menu_item", m.Tool);
            Assert.AreEqual("sig", m.Signature);
            Assert.IsTrue(m.WasExecuting);
            Assert.AreEqual(now.Ticks, m.CanceledUtc.Ticks);
            Assert.IsNull(CancelMarkers.TryGet("other"));
        }

        [Test]
        public void ReSentCall_CanceledWhileExecuting_AnswersCanceled_InsteadOfResuming()
        {
            // An execute_menu_item wait answered cancel_requested, then a reload cut it off before its poll saw the token.
            CancelMarkers.Record("req-2", "execute_menu_item", "sig", wasExecuting: true, DateTime.UtcNow);
            CancelMarkers.ResetForTests();
            var answer = CancelMarkers.Decide(CancelMarkers.TryGet("req-2"), "execute_menu_item", "sig", Started(), DateTime.UtcNow);
            Assert.IsNotNull(answer, "a resumable tool must not resume its wait after a cancel");
            Assert.IsTrue(ToolError.IsError(answer, out var code));
            Assert.AreEqual(ToolErrorCodes.Canceled, code);
            Assert.AreEqual(true, answer["canceled"]);
            Assert.AreEqual(false, answer["retryable"]);
            Assert.AreEqual(true, answer["operationAlreadyInvoked"], "the ledger says the work started");
            Assert.AreEqual(true, answer["canceledAcrossDomainReload"]);
            Assert.AreEqual("execute_menu_item", answer["tool"]);
            StringAssert.Contains("NOT resumed or run again", (string)answer["error"]);
            StringAssert.DoesNotContain("response was lost", (string)answer["error"]);
        }

        [Test]
        public void ReadOnlyCall_CanceledWhileExecuting_IsCanceled_WithoutClaimingAnInvocation()
        {
            var answer = CancelMarkers.Decide(Marker(executing: true), "find_scene_objects", "sig", null, DateTime.UtcNow);
            Assert.AreEqual(ToolErrorCodes.Canceled, answer["code"]);
            Assert.AreEqual(true, answer["canceled"]);
            Assert.IsFalse(answer.ContainsKey("operationAlreadyInvoked"), "no ledger record: nothing was invoked");
            Assert.IsFalse(answer.ContainsKey("executed"));
        }

        [Test]
        public void QueuedCall_CanceledBeforeTheReload_IsNotRunByItsReSend()
        {
            // Its "canceled" answer died with the socket, so the bridge re-sent it.
            var answer = CancelMarkers.Decide(Marker(executing: false), "manage_gameobject", "sig", null, DateTime.UtcNow);
            Assert.AreEqual(ToolErrorCodes.Canceled, answer["code"]);
            Assert.AreEqual(false, answer["executed"]);
            Assert.IsFalse(answer.ContainsKey("operationAlreadyInvoked"));
            StringAssert.Contains("did NOT run", (string)answer["error"]);
        }

        [Test]
        public void FinishedBeforeTheReload_SaysItsResponseWasLost()
        {
            var answer = CancelMarkers.Decide(Marker(executing: true), "execute_menu_item", "sig", Started(finished: true), DateTime.UtcNow);
            Assert.AreEqual(true, answer["operationAlreadyInvoked"]);
            StringAssert.Contains("response was lost", (string)answer["error"]);
        }

        [Test]
        public void QueuedCancel_OfACallNothingStartedEarlier_SaysItDidNotRun()
        {
            var now = DateTime.UtcNow;
            foreach (var marker in new[] { null, Marker(executing: false), Marker(true, signature: "other"), Marker(true, now - CancelMarkers.Retention - TimeSpan.FromMinutes(1)) })
            {
                var answer = CancelMarkers.DecideQueued(marker, "manage_gameobject", "sig", null, now);
                Assert.AreEqual(ToolErrorCodes.Canceled, answer["code"]);
                Assert.AreEqual(true, answer["canceled"]);
                StringAssert.Contains("did NOT run", (string)answer["error"]);
                Assert.IsFalse(answer.ContainsKey("operationAlreadyInvoked"));
            }
        }

        [Test]
        public void QueuedCancel_OfAReSendTheLedgerSaysStartedBeforeTheReload_NeverSaysDidNotRun()
        {
            // The first cancel failed NOT_CONNECTED during the reload (no marker); the
            // re-send is canceled while it waits behind the play-scene load.
            var answer = CancelMarkers.DecideQueued(null, "execute_menu_item", "sig", Started(), DateTime.UtcNow);
            Assert.AreEqual(ToolErrorCodes.Canceled, answer["code"]);
            Assert.AreEqual(true, answer["canceled"]);
            Assert.AreEqual(false, answer["retryable"]);
            Assert.AreEqual(true, answer["operationAlreadyInvoked"], "the ledger says the work started");
            Assert.AreEqual("execute_menu_item", answer["tool"]);
            StringAssert.DoesNotContain("did NOT run", (string)answer["error"]);
            StringAssert.Contains("NOT run again", (string)answer["error"]);
            StringAssert.Contains("may have partly or fully run", (string)answer["suggestion"]);
            StringAssert.Contains("response was lost", (string)CancelMarkers.DecideQueued(null, "execute_menu_item", "sig", Started(finished: true), DateTime.UtcNow)["error"]);
        }

        [Test]
        public void QueuedCancel_AfterACancelThatReachedItExecuting_SaysItMayHaveRun()
        {
            // A read-only tool has no ledger record: the merged marker is the evidence.
            CancelMarkers.Record("q", "find_scene_objects", "sig", wasExecuting: true, DateTime.UtcNow);
            CancelMarkers.ResetForTests();
            CancelMarkers.Record("q", "find_scene_objects", "sig", wasExecuting: false, DateTime.UtcNow);
            var answer = CancelMarkers.DecideQueued(CancelMarkers.TryGet("q"), "find_scene_objects", "sig", null, DateTime.UtcNow);
            Assert.AreEqual(true, answer["operationAlreadyInvoked"]);
            StringAssert.DoesNotContain("did NOT run", (string)answer["error"]);
        }

        private static ExecutionLedger.Record RefreshThatLeftAScriptBehind() => new ExecutionLedger.Record
        {
            StartedUtc = DateTime.UtcNow.AddSeconds(-20), Tool = "manage_editor", Signature = "sig",
            Note = ExecutionLedger.FormatNote(new Dictionary<string, string>
            {
                { "phase", AssetRefresh.CompileRequestedPhase }, { "staleBefore", "0" },
                { "reimported", AssetRefresh.EncodeList(new[] { "Assets/Game/P.cs" }) }, { "reimportedCount", "1" },
                { "repair", AssetRefresh.EncodeList(new[] { "Assets/Game/P.cs" }) }, { "repairFailed", AssetRefresh.EncodeList(new[] { "Assets/Game/P.cs" }) },
                { "repairErrors", AssetRefresh.EncodeList(new[] { string.Join("|", new[] { "Assets/Game/P.cs", "Assets/Game/P.mcp-repair.cs", "Destination path is in use" }.Select(Uri.EscapeDataString)) }) }
            })
        };

        [Test]
        public void CanceledRefreshAssets_ThatLeftAScriptAtItsTemporaryName_SaysWhereAndHowToMoveItBack()
        {
            // refresh_assets failed to move a script back, then a cancel pre-empted the
            // re-send after the reload: its report (and LeftAtWarning) never runs.
            const string moveBack = "manage_asset {action:'move', path:'Assets/Game/P.mcp-repair.cs', destination:'Assets/Game/P.cs'}";
            var prior = RefreshThatLeftAScriptBehind();
            foreach (var answer in new[]
                     {
                         CancelMarkers.Decide(Marker(executing: true), "manage_editor", "sig", prior, DateTime.UtcNow),
                         CancelMarkers.DecideQueued(null, "manage_editor", "sig", prior, DateTime.UtcNow)
                     })
            {
                Assert.AreEqual(ToolErrorCodes.Canceled, answer["code"]);
                var left = ((List<object>)answer["leftAtTemporaryName"]).Cast<Dictionary<string, object>>().Single();
                Assert.AreEqual("Assets/Game/P.cs", left["path"]);
                Assert.AreEqual("Assets/Game/P.mcp-repair.cs", left["leftAt"]);
                StringAssert.Contains("now at Assets/Game/P.mcp-repair.cs", (string)answer["error"]);
                StringAssert.Contains(moveBack, (string)answer["error"]);
            }
            Assert.IsFalse(CancelMarkers.Decide(Marker(executing: true), "manage_editor", "sig", Started(), DateTime.UtcNow).ContainsKey("leftAtTemporaryName"), "another tool's record leaves nothing behind");
        }

        [Test]
        public void Decide_IgnoresNoMarker_AnotherCall_AndAnExpiredMarker()
        {
            var now = DateTime.UtcNow;
            Assert.IsNull(CancelMarkers.Decide(null, "execute_menu_item", "sig", Started(), now));
            Assert.IsNull(CancelMarkers.Decide(Marker(true, signature: "other"), "execute_menu_item", "sig", Started(), now), "a different call under the same id");
            Assert.IsNull(CancelMarkers.Decide(Marker(true, now - CancelMarkers.Retention - TimeSpan.FromMinutes(1)), "execute_menu_item", "sig", Started(), now));
        }

        [Test]
        public void ExpiredMarkers_AreDroppedOnLoad_AndTheStoreIsBounded()
        {
            var now = DateTime.UtcNow;
            CancelMarkers.Record("old", "t", "s", true, now - CancelMarkers.Retention - TimeSpan.FromMinutes(1));
            CancelMarkers.ResetForTests();
            Assert.IsNull(CancelMarkers.TryGet("old"));

            for (var i = 0; i < CancelMarkers.MaxEntries + 5; i++)
                CancelMarkers.Record("r" + i, "t", "s", true, now.AddMilliseconds(i));
            CancelMarkers.ResetForTests();
            Assert.IsNull(CancelMarkers.TryGet("r0"), "the oldest are pruned");
            Assert.IsNull(CancelMarkers.TryGet("r4"));
            Assert.IsNotNull(CancelMarkers.TryGet("r5"));
            Assert.IsNotNull(CancelMarkers.TryGet("r" + (CancelMarkers.MaxEntries + 4)));
        }

        [Test]
        public void Clear_ForgetsTheMarker_AcrossAReload()
        {
            CancelMarkers.Record("c", "t", "s", true, DateTime.UtcNow);
            CancelMarkers.Clear("c");
            CancelMarkers.ResetForTests();
            Assert.IsNull(CancelMarkers.TryGet("c"));
            Assert.IsFalse(File.Exists(StatusFileStore.PathFor(CancelMarkers.FileName)), "an empty store leaves no file");
        }

        [Test]
        public void RepeatedCancel_KeepsThatTheCallWasExecuting()
        {
            var now = DateTime.UtcNow;
            CancelMarkers.Record("x", "t", "s", wasExecuting: true, now);
            CancelMarkers.Record("x", "t", "s", wasExecuting: false, now.AddSeconds(1));
            Assert.IsTrue(CancelMarkers.TryGet("x").WasExecuting);
        }

        [Test]
        public void CancelOfAFinishedCall_LeavesNoMarker()
        {
            // The replay cache answers a finished call's re-send; the cancel must change nothing.
            var scheduler = CommandReplayCache.PersistScheduler;
            CommandReplayCache.PersistScheduler = _ => { };
            try
            {
                var id = "done-" + Guid.NewGuid().ToString("N");
                CommandReplayCache.Store(id, "sig", MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", new Dictionary<string, object>() } }));
                Assert.AreEqual("already_completed", MCPServer.CancelRequest(id)["status"]);
                Assert.IsNull(CancelMarkers.TryGet(id));
            }
            finally { CommandReplayCache.PersistScheduler = scheduler; }
        }

        [Test]
        public void UnityCancel_OfAnAdoptedJob_AlsoStopsABridgeReSendOfIt()
        {
            var prms = new Dictionary<string, object> { { "menuPath", "Tools/Never" }, { "waitForArtifact", "Library/never.json" }, { "timeoutSeconds", 120L } };
            JobRegistry.Submit("w", "execute_menu_item", () => true, prms);
            JobRegistry.ResetForTests();
            JobRegistry.AdoptInterrupted(DateTime.UtcNow);
            Assert.AreEqual("canceled", MCPServer.CancelRequest("w")["status"]);
            CancelMarkers.ResetForTests();
            var marker = CancelMarkers.TryGet("w");
            Assert.IsNotNull(marker);
            Assert.IsTrue(marker.WasExecuting, "it may have started before the reload");
            // The signature from the stored params matches the re-sent call's.
            var answer = CancelMarkers.Decide(marker, "execute_menu_item", MCPServer.BuildToolCallSignature("execute_menu_item", prms), null, DateTime.UtcNow);
            Assert.IsNotNull(answer);
            Assert.AreEqual(ToolErrorCodes.Canceled, answer["code"]);
        }
    }
}
