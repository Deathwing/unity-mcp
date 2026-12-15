// EditorStateModelTests — precedence table for the one-word editor state.

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class EditorStateModelTests
    {
        private static EditorStateSnapshot Idle() => new EditorStateSnapshot { Settled = true, Sampled = true, AgeMs = 10 };

        [Test]
        public void Ready_WhenIdleAndSettled()
        {
            Assert.AreEqual(EditorStates.Ready, EditorStateModel.Derive(Idle(), false, false));
        }

        [Test]
        public void Settling_UntilFirstIdle()
        {
            var s = Idle(); s.Settled = false;
            Assert.AreEqual(EditorStates.Settling, EditorStateModel.Derive(s, false, false));
        }

        [Test]
        public void Compiling_BeatsSettlingAndPlaying()
        {
            var s = Idle(); s.IsCompiling = true; s.Settled = false; s.IsPlaying = true;
            Assert.AreEqual(EditorStates.Compiling, EditorStateModel.Derive(s, false, false));
        }

        [Test]
        public void Reloading_BeatsCompiling()
        {
            var s = Idle(); s.IsCompiling = true; s.IsUpdating = true;
            Assert.AreEqual(EditorStates.Reloading, EditorStateModel.Derive(s, false, false));
            Assert.AreEqual(EditorStates.Reloading, EditorStateModel.Derive(Idle(), false, false, serverStopping: true));
        }

        [Test]
        public void Playing_IncludesTransition()
        {
            var s = Idle(); s.WillChangePlaymode = true;
            Assert.AreEqual(EditorStates.Playing, EditorStateModel.Derive(s, false, false));
            var p = Idle(); p.IsPlaying = true;
            Assert.AreEqual(EditorStates.Playing, EditorStateModel.Derive(p, false, false));
        }

        [Test]
        public void Blocked_BeatsEverything()
        {
            var s = Idle(); s.IsCompiling = true; s.IsUpdating = true; s.Settled = false;
            Assert.AreEqual(EditorStates.BlockedByDialog, EditorStateModel.Derive(s, modalPresent: true, mainThreadStalled: true));
            Assert.AreEqual(EditorStates.Stalled, EditorStateModel.Derive(s, modalPresent: false, mainThreadStalled: true));
        }

        [Test]
        public void AnyStall_CoversTheHeartbeat_AndDialogStillWins()
        {
            var before = EditorHealth.HeartbeatStalled;
            try
            {
                EditorHealth.HeartbeatStalled = true;
                Assert.IsTrue(EditorHealth.AnyStall);
                Assert.IsTrue(EditorHealth.Blocked);
                Assert.AreEqual(EditorStates.Stalled, EditorStateModel.Derive(Idle(), modalPresent: false, mainThreadStalled: EditorHealth.AnyStall));
                Assert.AreEqual(EditorStates.BlockedByDialog, EditorStateModel.Derive(Idle(), modalPresent: true, mainThreadStalled: EditorHealth.AnyStall));
            }
            finally { EditorHealth.HeartbeatStalled = before; }
        }

        [Test]
        public void Stale_WhenNeverSampledOrOld()
        {
            Assert.IsTrue(EditorStateModel.IsStale(new EditorStateSnapshot()));
            var old = Idle(); old.AgeMs = EditorStateModel.StaleAfterMs + 1;
            Assert.IsTrue(EditorStateModel.IsStale(old));
            Assert.IsFalse(EditorStateModel.IsStale(Idle()));
        }

        [Test]
        public void RefusesMainThreadWork_OnlyWhenSettlingOrBlocked()
        {
            Assert.IsTrue(EditorStateModel.RefusesMainThreadWork(EditorStates.Settling));
            Assert.IsTrue(EditorStateModel.RefusesMainThreadWork(EditorStates.BlockedByDialog));
            Assert.IsFalse(EditorStateModel.RefusesMainThreadWork(EditorStates.Compiling));
            Assert.IsFalse(EditorStateModel.RefusesMainThreadWork(EditorStates.Ready));
        }

        [Test]
        public void PlayFreeze_CountsOnlyUnpausedPlayThatEditorUpdatesKeepSeeingOnOneFrame()
        {
            var playing = Idle(); playing.IsPlaying = true;
            Assert.AreEqual(3000, PlayFreezeModel.FrozenMs(playing, 3000, 12));
            Assert.AreEqual(0, PlayFreezeModel.FrozenMs(playing, 3000, 1), "one sample after the frame changed is a long frame, not a freeze");
            Assert.AreEqual(0, PlayFreezeModel.FrozenMs(Idle(), 3000, 12));
            var paused = playing; paused.IsPaused = true;
            Assert.AreEqual(0, PlayFreezeModel.FrozenMs(paused, 3000, 12));
            var transition = playing; transition.WillChangePlaymode = true;
            Assert.AreEqual(0, PlayFreezeModel.FrozenMs(transition, 3000, 12));
            var stale = playing; stale.AgeMs = EditorStateModel.StaleAfterMs + 1;
            Assert.AreEqual(0, PlayFreezeModel.FrozenMs(stale, 3000, 12), "a blocked main thread is a stall, not a paused player loop");
        }

        [Test]
        public void PlayFreeze_ExplainsTheFocusPauseAndTheResumeThatWorksOnlyForABackgroundEditor()
        {
            var off = PlayFreezeModel.Reason(false, false);
            Assert.That(off, Does.Contain("Run In Background off").And.Contain("Application.runInBackground = false; Application.runInBackground = true"));
            Assert.That(off, Does.Contain("manage_project_settings does not").And.Contain("leave the Player Setting off"));
            Assert.That(PlayFreezeModel.Reason(false, true), Does.Contain("Run In Background is on now"));
            Assert.That(PlayFreezeModel.Reason(true, false), Does.Not.Contain("Run In Background"));
            Assert.That(PlayFreezeModel.PlayWarning, Does.Contain("playFrozen"));
        }
    }

    public class AutoTickGateTests
    {
        [Test]
        public void Off_NeverTicks()
        {
            Assert.IsFalse(AutoTickGate.ShouldTick(1000, AutoTickMode.Off, long.MaxValue, 0, 16));
        }

        [Test]
        public void Always_TicksAtInterval()
        {
            Assert.IsTrue(AutoTickGate.ShouldTick(100, AutoTickMode.Always, 0, 0, 16));
            Assert.IsFalse(AutoTickGate.ShouldTick(110, AutoTickMode.Always, 0, 100, 16));
            Assert.IsTrue(AutoTickGate.ShouldTick(116, AutoTickMode.Always, 0, 100, 16));
        }

        [Test]
        public void Auto_TicksOnlyWhileArmed()
        {
            Assert.IsTrue(AutoTickGate.ShouldTick(100, AutoTickMode.Auto, armedUntilMs: 500, lastTickMs: 0, intervalMs: 16));
            Assert.IsFalse(AutoTickGate.ShouldTick(500, AutoTickMode.Auto, armedUntilMs: 500, lastTickMs: 0, intervalMs: 16));
            Assert.IsFalse(AutoTickGate.ShouldTick(600, AutoTickMode.Auto, armedUntilMs: 500, lastTickMs: 0, intervalMs: 16));
        }

        [TestCase("off")]
        [TestCase("auto")]
        [TestCase("always")]
        public void AwaitedTask_DrivesPumpUntilSettlementWithoutChangingConfiguredMode(string choice)
        {
            var previous = EditorAutoTick.Mode;
            var interval = EditorAutoTick.IntervalMs;
            var pending = new System.Threading.Tasks.TaskCompletionSource<bool>();
            try
            {
                Assert.IsTrue(AutoTickGate.TryParseMode(choice, out var mode));
                EditorAutoTick.Configure(mode, 37, persist: false);
                var baseline = (int)EditorAutoTick.Describe()["awaitedTasks"];
                EditorAutoTick.Track(pending.Task);
                Assert.AreEqual(baseline + 1, EditorAutoTick.Describe()["awaitedTasks"]);
                Assert.AreEqual(mode != AutoTickMode.Off, EditorAutoTick.NeedsAsyncWake);
                pending.SetCanceled();
                Assert.AreEqual(baseline, EditorAutoTick.Describe()["awaitedTasks"]);
                Assert.AreEqual(mode, EditorAutoTick.Mode);
                Assert.AreEqual(37, EditorAutoTick.IntervalMs);
            }
            finally
            {
                pending.TrySetResult(true);
                EditorAutoTick.Configure(previous, interval, persist: false);
            }
        }

        [Test]
        public void ConcurrentTasks_ReleaseExactlyTheirOwnWakeOnSuccessFaultAndCancellation()
        {
            var group = new AutoTickTasks();
            var success = new System.Threading.Tasks.TaskCompletionSource<bool>();
            var fault = new System.Threading.Tasks.TaskCompletionSource<bool>();
            var canceled = new System.Threading.Tasks.TaskCompletionSource<bool>();
            group.Track(success.Task);
            group.Track(fault.Task);
            group.Track(canceled.Task);
            group.Track(System.Threading.Tasks.Task.CompletedTask);
            Assert.AreEqual(3, group.Count);
            success.SetResult(true);
            Assert.AreEqual(2, group.Count);
            fault.SetException(new System.InvalidOperationException("fixture fault"));
            Assert.IsNotNull(fault.Task.Exception);
            Assert.AreEqual(1, group.Count);
            canceled.SetCanceled();
            Assert.AreEqual(0, group.Count);
        }

        [Test]
        public void Cadence_SeparatesEditorUpdatesFromActualPlayFramesAndResetsAtExit()
        {
            var cadence = new EditorTickCadence();
            cadence.Observe(100, true, 400);
            cadence.Observe(250, true, 400);
            cadence.Observe(1100, true, 401);
            var sample = cadence.Describe(1200);
            Assert.AreEqual(true, sample["sampleReady"]);
            Assert.AreEqual(2.0, sample["editorUpdatesPerSecond"]);
            Assert.AreEqual(1.0, sample["playFramesPerSecond"]);
            Assert.AreEqual(100L, sample["lastUpdateAgeMs"]);
            Assert.AreEqual(850L, sample["lastUpdateGapMs"]);
            cadence.Observe(1250, false, 0);
            Assert.AreEqual(false, cadence.Describe(1250)["sampleReady"]);
            cadence.Observe(2250, false, 0);
            Assert.IsFalse(cadence.Describe(2250).ContainsKey("playFramesPerSecond"));
        }

        [Test]
        public void Interval_IsClampedToMinimum()
        {
            Assert.AreEqual(AutoTickGate.MinIntervalMs, AutoTickGate.ClampInterval(0));
            Assert.AreEqual(AutoTickGate.MinIntervalMs, AutoTickGate.ClampInterval(-5));
            Assert.AreEqual(50, AutoTickGate.ClampInterval(50));
            // A zero interval still cannot tick twice within MinIntervalMs.
            Assert.IsFalse(AutoTickGate.ShouldTick(102, AutoTickMode.Always, 0, 100, 0));
            Assert.IsTrue(AutoTickGate.ShouldTick(104, AutoTickMode.Always, 0, 100, 0));
        }

        [Test]
        public void ParseMode_IsCaseInsensitive_AndRejectsUnknown()
        {
            Assert.IsTrue(AutoTickGate.TryParseMode("ALWAYS", out var m) && m == AutoTickMode.Always);
            Assert.IsTrue(AutoTickGate.TryParseMode(" off ", out m) && m == AutoTickMode.Off);
            Assert.IsFalse(AutoTickGate.TryParseMode("sometimes", out m));
            Assert.AreEqual(AutoTickMode.Auto, m);
        }
    }
}
