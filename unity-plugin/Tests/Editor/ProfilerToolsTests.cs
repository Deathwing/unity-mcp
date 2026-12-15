// ProfilerToolsTests — argument validation, batch policy and capture-path
// rules of manage_profiler / analyze_profiler / frame_debugger, plus a real
// editor-profiling round trip (start → frames → status → stop → analysis →
// clear) driven by editor updates.

#if UNITY_EDITOR

using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditorInternal;

using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class ProfilerToolsTests
    {
        private static Dictionary<string, object> A(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        private static string Code(object result)
        {
            Assert.IsTrue(ToolError.IsError(result, out var code), "expected an error, got: " + MiniJSON.Serialize(result));
            return code;
        }

        private static Dictionary<string, object> Ok(object result)
        {
            Assert.IsFalse(ToolError.IsError(result, out _), "unexpected error: " + MiniJSON.Serialize(result));
            return (Dictionary<string, object>)result;
        }

        // ─── validation ────────────────────────────────────────────

#if UNITY_6000_0_OR_NEWER
#if UNITY_EDITOR_WIN
        [Test]
        public void StandaloneDirectConnectionRequiresOneEstablishedLoopbackPairOwnedByBothProcesses()
        {
            var editor = new StandaloneProfilerWindow.TcpRow { State = 5, LocalAddress = 0x0100007f, LocalPort = 100,
                RemoteAddress = 0x0100007f, RemotePort = 200, Pid = 10 };
            var player = new StandaloneProfilerWindow.TcpRow { State = 5, LocalAddress = editor.RemoteAddress, LocalPort = 200,
                RemoteAddress = editor.LocalAddress, RemotePort = 100, Pid = 20 };
            bool Matches(params StandaloneProfilerWindow.TcpRow[] rows) =>
                StandaloneProfilerWindow.FindLoopbackPair(rows, 10, 20).HasValue;
            Assert.IsTrue(Matches(editor, player));
            Assert.IsFalse(Matches(editor));
            Assert.IsFalse(Matches(editor, player, player));
            var other = player; other.Pid = 21;
            Assert.IsFalse(Matches(editor, other));
            other = player; other.RemotePort++;
            Assert.IsFalse(Matches(editor, other));
            other = player; other.State = 8;
            Assert.IsFalse(Matches(editor, other));
            editor.RemoteAddress = player.LocalAddress = 0x0100000a;
            Assert.IsFalse(Matches(editor, player));
        }
#endif
        [Test]
        public void StandaloneDynamicSamplesRequireExactNameAndCannotMatchBySentinelId()
        {
            Assert.IsFalse(StandaloneProfilerWindow.MatchesSample(int.MinValue, int.MinValue, "Other", "Gameplay"));
            Assert.IsFalse(StandaloneProfilerWindow.MatchesSample(int.MinValue, int.MinValue, "gameplay", "Gameplay"));
            Assert.IsTrue(StandaloneProfilerWindow.MatchesSample(int.MinValue, int.MinValue, "Gameplay", "Gameplay"));
            Assert.IsTrue(StandaloneProfilerWindow.MatchesSample(42, 42, null, "Gameplay"));
            Assert.IsFalse(StandaloneProfilerWindow.MatchesSample(41, 42, null, "Gameplay"));
        }

        [Test]
        public void StandaloneCaptureSeeksFreshTailUntilFirstVerifiedFrame()
        {
            Assert.AreEqual(75496, StandaloneProfilerWindow.ReadCursor(4, 73500, 75499, 0));
            Assert.AreEqual(75498, StandaloneProfilerWindow.ReadCursor(75498, 73500, 75499, 0));
            Assert.AreEqual(73505, StandaloneProfilerWindow.ReadCursor(73505, 73500, 75499, 1));
        }

        [Test]
        public void StandaloneProofRequiresFullLowercaseRandomChallenge()
        {
            Assert.IsTrue(StandaloneProfilerWindow.ValidProof(new string('b', 64)));
            Assert.IsFalse(StandaloneProfilerWindow.ValidProof(new string('B', 64)));
            Assert.IsFalse(StandaloneProfilerWindow.ValidProof(new string('a', 63)));
            Assert.IsFalse(StandaloneProfilerWindow.ValidProof(new string('g', 64)));
        }

        [Test]
        public void StandaloneDirectFrameCannotBeAdmittedWithAnotherPlayersChallenge()
        {
            string proof = new string('a', 64);
            using (var nonce = new Unity.Collections.NativeArray<byte>(System.Text.Encoding.ASCII.GetBytes(proof),
                Unity.Collections.Allocator.Temp))
            {
                Assert.IsTrue(StandaloneProfilerWindow.MatchesFrameProof(nonce, proof));
                Assert.IsFalse(StandaloneProfilerWindow.MatchesFrameProof(nonce, new string('a', 63) + "b"));
                Assert.IsFalse(StandaloneProfilerWindow.MatchesFrameProof(nonce, new string('a', 63)));
            }
        }

        [Test]
        public void StandaloneActiveProofRejectsAConflictingPeerAfterTheHandshakeCacheExpires()
        {
            const string birth = "2026-12-01T00:00:00Z";
            string proof = new string('b', 64);
            var type = typeof(StandaloneProfilerWindow);
            const System.Reflection.BindingFlags instance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            const System.Reflection.BindingFlags statics = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var active = type.GetField("current", statics);
            Assert.IsNull(active.GetValue(null));
            var window = System.Activator.CreateInstance(type, true);
            var receipt = new StandaloneProfilerWindow.Receipt { NativeId = 12, Pid = 34,
                Birth = System.DateTimeOffset.Parse(birth).ToUnixTimeMilliseconds(), Time = UnityEditor.EditorApplication.timeSinceStartup - 20 };
            type.GetField("proof", instance).SetValue(window, proof);
            type.GetField("activeReceipt", instance).SetValue(window, receipt);
            var deliver = type.GetMethod("OnProof", statics);
            byte[] data = System.Text.Encoding.UTF8.GetBytes(MiniJSON.Serialize(A("proof", proof, "playerPid", 34, "processStartedAt", birth)));
            void Send(int peer) => deliver.Invoke(null, new object[] { new UnityEngine.Networking.PlayerConnection.MessageEventArgs { playerId = peer, data = data } });
            try
            {
                active.SetValue(null, window);
                Send(12);
                Assert.IsFalse(receipt.Ambiguous);
                Send(13);
                Assert.IsTrue(receipt.Ambiguous);
                Send(12);
                Assert.IsTrue(receipt.Ambiguous);
                type.GetField("process", instance).SetValue(window, Process.GetCurrentProcess());
                type.GetMethod("Tick", instance).Invoke(window, null);
                var completion = (TaskCompletionSource<object>)type.GetField("done", instance).GetValue(window);
                Assert.IsTrue(completion.Task.IsCompleted);
                object result = completion.Task.Result;
                Assert.AreEqual("native_proof_mismatch", result.GetType().GetProperty("outcome").GetValue(result));
                Assert.IsNull(result.GetType().GetProperty("snapshotPath").GetValue(result));
            }
            finally { active.SetValue(null, null); }
        }

        [TestCase(0, 2)]
        [TestCase(301, 2)]
        [TestCase(10, 0)]
        [TestCase(10, 61)]
        public void StandaloneCaptureRejectsInvalidBudgetsBeforeTouchingProfiler(int frames, int seconds)
        {
            var selection = ProfilerDriver.connectedProfiler;
            var recording = ProfilerDriver.enabled;
            var result = ProfilerTools.ManageProfiler(A("action", "capture_player", "proof", new string('a', 64),
                "playerPid", 1234, "processStartedAt", "2026-01-01T00:00:00Z", "frames", frames, "timeoutSeconds", seconds));
            Assert.IsTrue(ToolError.IsError(result, out _));
            Assert.IsFalse(StandaloneProfilerWindow.Active);
            Assert.AreEqual(selection, ProfilerDriver.connectedProfiler);
            Assert.AreEqual(recording, ProfilerDriver.enabled);
        }
#endif

        [Test]
        public void Start_Validation()
        {
            Assert.IsEmpty(ProfilerTools.ValidateStart(300, 0, false, false, false));
            Assert.IsEmpty(ProfilerTools.ValidateStart(120, 0, true, false, true));
            Assert.IsEmpty(ProfilerTools.ValidateStart(0, 5, true, false, true));
            Assert.IsNotEmpty(ProfilerTools.ValidateStart(-1, 0, false, false, true));
            Assert.IsNotEmpty(ProfilerTools.ValidateStart(300, -2, false, false, false));
            StringAssert.Contains("end condition", ProfilerTools.ValidateStart(0, 0, true, false, true).Single());
            StringAssert.Contains("deep", ProfilerTools.ValidateStart(100, 0, true, true, true).Single());
        }

        [Test]
        public void Analyze_Validation()
        {
            StringAssert.Contains("'name' is required", ProfilerAnalysisTools.ValidateArgs("marker", A()).Single());
            Assert.IsEmpty(ProfilerAnalysisTools.ValidateArgs("marker", A("name", "Foo")));
            Assert.IsNotEmpty(ProfilerAnalysisTools.ValidateArgs("top_markers", A("limit", 0.0)));
            Assert.IsNotEmpty(ProfilerAnalysisTools.ValidateArgs("top_markers", A("limit", 101.0)));
            Assert.IsNotEmpty(ProfilerAnalysisTools.ValidateArgs("top_markers", A("maxFrames", 5000.0)));
            Assert.IsNotEmpty(ProfilerAnalysisTools.ValidateArgs("top_markers", A("from", 50.0, "to", 10.0)));
            Assert.IsEmpty(ProfilerAnalysisTools.ValidateArgs("top_markers", A("from", -60.0, "to", 10.0)), "negative from is relative");
            Assert.IsNotEmpty(ProfilerAnalysisTools.ValidateArgs("spikes", A("thresholdMs", -1.0)));
            Assert.IsNotEmpty(ProfilerAnalysisTools.ValidateArgs("spikes", A("percentile", 100.0)));
            Assert.IsEmpty(ProfilerAnalysisTools.ValidateArgs("spikes", A("percentile", 99.0, "thresholdMs", 33.3)));
            Assert.IsNotEmpty(ProfilerAnalysisTools.ValidateArgs("frame_summary", A("frame", -3.0)));
        }

        [Test]
        public void FrameDebugger_Validation()
        {
            StringAssert.Contains("'index' is required", FrameDebuggerTools.ValidateArgs("event", A()).Single());
            Assert.IsNotEmpty(FrameDebuggerTools.ValidateArgs("event", A("index", -1.0)));
            Assert.IsEmpty(FrameDebuggerTools.ValidateArgs("event", A("index", 3.0)));
            Assert.IsNotEmpty(FrameDebuggerTools.ValidateArgs("events", A("limit", 600.0)));
            Assert.IsNotEmpty(FrameDebuggerTools.ValidateArgs("events", A("limit", 150.0, "details", true)), "details pages are capped at 100");
            Assert.IsEmpty(FrameDebuggerTools.ValidateArgs("events", A("limit", 150.0)));
            Assert.IsNotEmpty(FrameDebuggerTools.ValidateArgs("events", A("offset", -1.0)));
            Assert.IsNotEmpty(FrameDebuggerTools.ValidateArgs("enable", A("timeoutSeconds", 0.0)));
        }

        [Test]
        public void Counters_Validation()
        {
            Assert.IsNull(ProfilerTools.ValidateCountersArgs(A(), out var names, out var frames, out var timeout));
            Assert.IsEmpty(names);
            Assert.AreEqual(60, frames);
            Assert.AreEqual(30, timeout);
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ProfilerTools.ValidateCountersArgs(A("frames", 0.0), out _, out _, out _)));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ProfilerTools.ValidateCountersArgs(A("frames", 5000.0), out _, out _, out _)));
            Assert.IsNull(ProfilerTools.ValidateCountersArgs(A("names", new List<object> { "Render/Batches Count" }, "frames", 5.0), out names, out frames, out _));
            CollectionAssert.AreEqual(new[] { "Render/Batches Count" }, names);
        }

        [Test]
        public void CapturePaths_AreProjectConfinedWithExtensions()
        {
            Assert.IsNull(ProfilerTools.ResolveCapturePath("ProfilerCaptures/run", ".data", new[] { ".data" }, out var full));
            StringAssert.EndsWith("run.data", full.Replace('\\', '/'));
            Assert.AreEqual("ProfilerCaptures/run.data", ProfilerTools.ToProjectRelative(full));

            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ProfilerTools.ResolveCapturePath("x.raw", ".data", new[] { ".data" }, out _)));
            Assert.IsNull(ProfilerTools.ResolveCapturePath("x.raw", ".data", new[] { ".data", ".raw" }, out _));
            Assert.AreEqual(ToolErrorCodes.PathOutsideRoot, Code(ProfilerTools.ResolveCapturePath("../outside.data", ".data", new[] { ".data" }, out _)));
            Assert.AreEqual(ToolErrorCodes.PathOutsideRoot, Code(ProfilerTools.ResolveCapturePath(System.IO.Path.GetTempPath() + "x.data", ".data", new[] { ".data" }, out _)));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ProfilerTools.ResolveCapturePath("", ".data", new[] { ".data" }, out _)));

            var abs = System.IO.Path.Combine(ProfilerTools.ProjectRoot, "Captures", "a.snap");
            Assert.IsNull(ProfilerTools.ResolveCapturePath(abs, ".snap", new[] { ".snap" }, out full), "absolute paths inside the project are accepted");
            Assert.AreEqual("Captures/a.snap", ProfilerTools.ToProjectRelative(full));
        }

        [Test]
        public void ToolDispatch_RejectsBadArgsWithStructuredErrors()
        {
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("manage_profiler", A("action", "record"))));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("analyze_profiler", A("action", "marker"))));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("analyze_profiler", A("action", "top_markers", "sort", "speed"))));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("frame_debugger", A("action", "event"))));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("manage_profiler", A("action", "start", "wait", true, "maxFrames", 0.0))));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("manage_profiler", A("action", "start", "modules", new List<object> { "Renderingg" }))));
        }

        [Test]
        public void ReadActions_StillWork()
        {
            var mem = Ok(ToolRegistry.Execute("manage_profiler", A("action", "memory_summary")));
            Assert.IsTrue(mem.ContainsKey("totalAllocatedMB"));
            Assert.IsTrue(Ok(ToolRegistry.Execute("manage_profiler", A("action", "gc_info"))).ContainsKey("collectionCounts"));
            Assert.IsTrue(Ok(ToolRegistry.Execute("manage_profiler", A("action", "frame_timing"))).ContainsKey("isPlaying"));
            Assert.IsTrue(Ok(ToolRegistry.Execute("manage_profiler", A("action", "asset_memory"))).ContainsKey("textures"));
        }

        [Test]
        public void ListCounters_FindsRenderCounters()
        {
            var all = Ok(ToolRegistry.Execute("manage_profiler", A("action", "list_counters", "category", "Render", "limit", 500.0)));
            var names = ((List<object>)all["counters"]).Cast<Dictionary<string, object>>().Select(c => (string)c["name"]).ToList();
            // Render counters register lazily (a headless editor may not have rendered yet), so only require some.
            Assert.IsNotEmpty(names, "the Render category has counters");
            Assert.IsTrue(((List<object>)all["counters"]).Cast<Dictionary<string, object>>().All(c => (string)c["category"] == "Render"));
            var filtered = Ok(ToolRegistry.Execute("manage_profiler", A("action", "list_counters", "filter", "gc used")));
            Assert.Greater((int)filtered["total"], 0);
        }

        [Test]
        public void ListSnapshots_EmptyFolderIsFine()
        {
            var d = Ok(ToolRegistry.Execute("manage_profiler", A("action", "list_snapshots", "path", "NoSuchSnapshotFolder")));
            Assert.AreEqual(0, d["total"]);
            Assert.IsTrue(d.ContainsKey("hint"));
        }

        [Test]
        public void FrameDebugger_StatusAndDisable_AreSafe()
        {
            var s = Ok(ToolRegistry.Execute("frame_debugger", A("action", "status")));
            Assert.IsTrue(s.ContainsKey("supported"));
            var off = Ok(ToolRegistry.Execute("frame_debugger", A("action", "disable")));
            Assert.AreEqual(false, off["enabled"]);
            Assert.AreEqual("NOT_ENABLED", Code(ToolRegistry.Execute("frame_debugger", A("action", "events"))));
        }

        // ─── session rules (pure) ──────────────────────────────────

#if UNITY_2022_3_OR_NEWER
        private static readonly UnityEngine.Profiling.ProfilerArea[] AllAreas =
            (UnityEngine.Profiling.ProfilerArea[])System.Enum.GetValues(typeof(UnityEngine.Profiling.ProfilerArea));

        [Test]
        public void ModuleStates_RequestedSetIsExclusive_DefaultKeepsCurrent()
        {
            var current = AllAreas.ToDictionary(a => a, a => a == UnityEngine.Profiling.ProfilerArea.Audio || a == UnityEngine.Profiling.ProfilerArea.UI);
            var requested = new List<UnityEngine.Profiling.ProfilerArea> { UnityEngine.Profiling.ProfilerArea.GPU, UnityEngine.Profiling.ProfilerArea.Physics };
            var exclusive = ProfilerSessionRules.ModuleStates(AllAreas, requested, current);
            CollectionAssert.AreEquivalent(
                new[] { UnityEngine.Profiling.ProfilerArea.CPU, UnityEngine.Profiling.ProfilerArea.GPU, UnityEngine.Profiling.ProfilerArea.Physics },
                exclusive.Where(kv => kv.Value).Select(kv => kv.Key), "exactly the listed modules + CPU");
            Assert.IsFalse(exclusive[UnityEngine.Profiling.ProfilerArea.Audio], "modules on before but not listed are switched off");
            Assert.AreEqual(AllAreas.Length, exclusive.Count, "every module gets a state");

            var dflt = ProfilerSessionRules.ModuleStates(AllAreas, null, current);
            CollectionAssert.AreEquivalent(
                new[] { UnityEngine.Profiling.ProfilerArea.CPU, UnityEngine.Profiling.ProfilerArea.Rendering, UnityEngine.Profiling.ProfilerArea.Memory, UnityEngine.Profiling.ProfilerArea.Audio, UnityEngine.Profiling.ProfilerArea.UI },
                dflt.Where(kv => kv.Value).Select(kv => kv.Key), "default keeps the current set and ensures CPU/Rendering/Memory");
        }

        [Test]
        public void HistoryLength_RaisedOnlyWhenNeeded_CappedAndNeverShrinkingAKeptBuffer()
        {
            Assert.AreEqual(2000, ProfilerSessionRules.TargetHistoryLength(300, 2000, 4000), "Unity 6 default history already fits");
            Assert.AreEqual(2500, ProfilerSessionRules.TargetHistoryLength(2500, 2000, 4000));
            Assert.AreEqual(4000, ProfilerSessionRules.TargetHistoryLength(9000, 2000, 4000), "capped at the profiler maximum");
            Assert.AreEqual(300, ProfilerSessionRules.TargetHistoryLength(0, 300, 2000), "record-until-stop keeps the user's length");
            Assert.AreEqual(1200, ProfilerSessionRules.TargetHistoryLength(300, 300, 2000, 1200), "a capture appending to kept frames never shrinks the buffer");
        }

        [Test]
        public void StopReason_MaxFramesDurationAndFullHistory()
        {
            Assert.IsNull(ProfilerSessionRules.StopReason(10, 300, 2000, false, 0, 0));
            StringAssert.StartsWith("maxFrames (300)", ProfilerSessionRules.StopReason(300, 300, 2000, false, 0, 0));
            Assert.AreEqual("durationSeconds elapsed", ProfilerSessionRules.StopReason(10, 300, 2000, false, 5000, 4000));

            // maxFrames above the history: stop when the history is full instead of wrapping.
            Assert.IsNull(ProfilerSessionRules.StopReason(1999, 5000, 2000, false, 0, 0));
            var full = ProfilerSessionRules.StopReason(2000, 5000, 2000, false, 0, 0);
            StringAssert.StartsWith(ProfilerSessionRules.HistoryFullPrefix, full);
            StringAssert.Contains("maxFrames (5000)", full);
            StringAssert.StartsWith(ProfilerSessionRules.HistoryFullPrefix, ProfilerSessionRules.StopReason(1500, 5000, 2000, true, 0, 0), "a dropped first frame also stops it");
            // record until stop (0) is bounded by the history too.
            StringAssert.StartsWith(ProfilerSessionRules.HistoryFullPrefix, ProfilerSessionRules.StopReason(300, 0, 300, false, 0, 0));
            Assert.IsNull(ProfilerSessionRules.StopReason(299, 0, 300, false, 0, 0));
            // within the history a dropped frame (memory pressure) does not end a bounded capture early.
            Assert.IsNull(ProfilerSessionRules.StopReason(100, 300, 2000, true, 0, 0));
        }

        [Test]
        public void GpuMs_OnlyFromGatheredGpuSamples()
        {
            // frameGpuTimeMs falls back to the CPU frame time when nothing was gathered.
            Assert.IsNull(ProfilerSessionRules.GpuMs(16.6, 16.6, ProfilerSessionRules.GpuSupported, out var note));
            StringAssert.Contains("not recording", note);
            StringAssert.Contains("modules", note, "the note says how to get GPU times");
            Assert.IsNull(ProfilerSessionRules.GpuMs(16.6, 16.6, ProfilerSessionRules.GpuEnabled | 8, out note));
            StringAssert.Contains("profiling the editor", note);
            Assert.AreEqual(4.2, ProfilerSessionRules.GpuMs(4.2, 16.6, ProfilerSessionRules.GpuGathered | ProfilerSessionRules.GpuEnabled | ProfilerSessionRules.GpuSupported, out note));
            Assert.IsNull(note);
            // Unknown availability API: equal to the CPU time means "no GPU data".
            Assert.IsNull(ProfilerSessionRules.GpuMs(16.6, 16.6, -1, out note));
            Assert.IsNotNull(note);
            Assert.AreEqual(3.0, ProfilerSessionRules.GpuMs(3.0, 16.6, -1, out _));
        }
#endif

        [Test]
        public void FrameDebugger_FailedEnable_RestoresPlayModePause()
        {
            var paused = false;
            var pauseCalls = new List<bool>();
            var ok = FrameDebuggerTools.EnableWithPause(() => throw new System.InvalidOperationException("boom"),
                () => true, () => paused, v => { paused = v; pauseCalls.Add(v); }, out var pausedByUs, out var error);
            Assert.IsFalse(ok);
            Assert.IsFalse(pausedByUs);
            Assert.AreEqual("boom", error.Message);
            Assert.IsFalse(paused, "a failed enable must not leave play mode paused");
            CollectionAssert.AreEqual(new[] { true, false }, pauseCalls, "paused for the enable, then unpaused");

            // Already paused by the user: untouched on failure.
            paused = true;
            pauseCalls.Clear();
            Assert.IsFalse(FrameDebuggerTools.EnableWithPause(() => throw new System.Exception("x"), () => true, () => paused, v => { paused = v; pauseCalls.Add(v); }, out _, out _));
            Assert.IsTrue(paused);
            Assert.IsEmpty(pauseCalls);

            // Success: the pause is reported so disable can undo it later.
            paused = false;
            Assert.IsTrue(FrameDebuggerTools.EnableWithPause(() => { }, () => true, () => paused, v => paused = v, out pausedByUs, out error));
            Assert.IsTrue(pausedByUs);
            Assert.IsTrue(paused);
            Assert.IsNull(error);
            // Edit mode: no pause at all.
            paused = false;
            Assert.IsTrue(FrameDebuggerTools.EnableWithPause(() => { }, () => false, () => paused, v => paused = v, out pausedByUs, out _));
            Assert.IsFalse(pausedByUs);
            Assert.IsFalse(paused);
        }

        // ─── batch policy ──────────────────────────────────────────

        [Test]
        public void BatchPolicy_ProfilerRules()
        {
            foreach (var a in new[] { "start", "stop", "clear", "save", "load", "counters", "memory_snapshot" })
                Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("manage_profiler", a).Class, a);
            foreach (var a in new[] { "status", "memory_summary", "asset_memory", "frame_timing", "gc_info", "list_counters", "list_snapshots" })
                Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("manage_profiler", a).Class, a);
            foreach (var a in new[] { "top_markers", "marker", "spikes", "gc", "frame_summary" })
                Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("analyze_profiler", a).Class, a);
            foreach (var a in new[] { "enable", "disable", "event" })
                Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("unity_frame_debugger", a).Class, a);
            // events without details is a synchronous read of the captured event list.
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("unity_frame_debugger", "events").Class);
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("unity_frame_debugger", "events",
                new System.Collections.Generic.Dictionary<string, object> { { "details", true } }).Class);
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("frame_debugger", "status").Class);
        }

        // ─── real round trip ───────────────────────────────────────

#if UNITY_2022_3_OR_NEWER
        [UnityTest]
        public IEnumerator EditorProfiling_RoundTrip_StartStatusStopAnalyzeClear()
        {
            var previousEditor = ProfilerDriver.profileEditor;
            try
            {
                var started = Ok(ToolRegistry.Execute("manage_profiler", A("action", "start", "profileEditor", true, "maxFrames", 0.0)));
                Assert.AreEqual(true, started["recording"]);
                Assert.IsTrue(ProfilerDriver.enabled);

                var sw = Stopwatch.StartNew();
                while (ProfilerSession.SessionFrames() < 8 && sw.Elapsed.TotalSeconds < 30) yield return null;
                var framesSeen = ProfilerSession.SessionFrames();
                if (framesSeen == 0)
                {
                    ToolRegistry.Execute("manage_profiler", A("action", "stop"));
                    Assert.Ignore("The profiler recorded no editor frames in this (headless) editor; the round trip needs a ticking editor loop.");
                }

                var status = Ok(ToolRegistry.Execute("manage_profiler", A("action", "status")));
                var session = (Dictionary<string, object>)status["session"];
                Assert.AreEqual(true, session["active"]);
                Assert.Greater((int)session["framesRecorded"], 0);

                var stopped = Ok(ToolRegistry.Execute("manage_profiler", A("action", "stop")));
                Assert.AreEqual(false, stopped["recording"]);
                Assert.IsFalse(ProfilerDriver.enabled, "stop must switch the profiler off");

                var top = Ok(ToolRegistry.Execute("analyze_profiler", A("action", "top_markers", "limit", 5.0)));
                var markers = (List<object>)top["markers"];
                Assert.IsNotEmpty(markers, "editor frames have markers");
                var range = (Dictionary<string, object>)top["range"];
                Assert.AreEqual("session", range["source"]);
                Assert.Greater((int)range["frames"], 0);
                var firstName = (string)((Dictionary<string, object>)markers[0])["name"];

                var marker = Ok(ToolRegistry.Execute("analyze_profiler", A("action", "marker", "name", firstName)));
                Assert.AreEqual(firstName, marker["name"]);
                Ok(ToolRegistry.Execute("analyze_profiler", A("action", "spikes")));
                Ok(ToolRegistry.Execute("analyze_profiler", A("action", "gc", "thread", "all")));
                var summary = Ok(ToolRegistry.Execute("analyze_profiler", A("action", "frame_summary")));
                Assert.IsTrue(summary.ContainsKey("cpu"));
                Assert.AreEqual(ToolErrorCodes.ObjectNotFound, Code(ToolRegistry.Execute("analyze_profiler", A("action", "marker", "name", "No.Such.Marker.Anywhere"))));

                var cleared = Ok(ToolRegistry.Execute("manage_profiler", A("action", "clear")));
                Assert.AreEqual(0, ((Dictionary<string, object>)cleared["capture"])["frames"]);
                Assert.AreEqual(ProfilerTools.NoDataCode, Code(ToolRegistry.Execute("analyze_profiler", A("action", "top_markers"))));
            }
            finally
            {
                if (ProfilerDriver.enabled) ProfilerSession.Stop("test cleanup");
                ProfilerDriver.profileEditor = previousEditor;
                ProfilerDriver.ClearAllFrames();
            }
        }

        [UnityTest]
        public IEnumerator StartWithWait_AutoStopsAndNeverLeavesRecording()
        {
            var previousEditor = ProfilerDriver.profileEditor;
            try
            {
                var task = ToolRegistry.Execute("manage_profiler", A("action", "start", "profileEditor", true, "maxFrames", 5.0, "wait", true, "timeoutSeconds", 20.0)) as Task<object>;
                Assert.IsNotNull(task, "wait:true returns an async result");
                var sw = Stopwatch.StartNew();
                while (!task.IsCompleted && sw.Elapsed.TotalSeconds < 40) yield return null;
                Assert.IsTrue(task.IsCompleted, "the wait did not finish in time");
                var d = Ok(task.Result);
                Assert.IsFalse(ProfilerDriver.enabled, "the profiler is off after a wait, whatever the outcome");
                Assert.AreEqual(false, d["recording"]);
                Assert.IsTrue(d["outcome"] is string);
            }
            finally
            {
                if (ProfilerDriver.enabled) ProfilerSession.Stop("test cleanup");
                ProfilerDriver.profileEditor = previousEditor;
                ProfilerDriver.ClearAllFrames();
            }
        }

        [Test]
        public void StartWithModules_AppliesExclusiveSetAndGpu_StopRestoresEverything([Values(false, true)] bool userWasRecording)
        {
            var areas = (UnityEngine.Profiling.ProfilerArea[])System.Enum.GetValues(typeof(UnityEngine.Profiling.ProfilerArea));
            var before = areas.ToDictionary(a => a, ProfilerDriver.IsAreaEnabled);
            var prevEditor = ProfilerDriver.profileEditor;
            var prevEnabled = ProfilerDriver.enabled;
            try
            {
                // A user setup that differs from the request: Audio on, GPU off.
                ProfilerDriver.SetAreaEnabled(UnityEngine.Profiling.ProfilerArea.Audio, true);
                ProfilerDriver.profileGPU = false;
                ProfilerDriver.enabled = userWasRecording;
                var setup = areas.ToDictionary(a => a, ProfilerDriver.IsAreaEnabled);
                var userHistory = ProfilerSession.ReadUserHistory(out var capacity);
                var maxFrames = System.Math.Min(capacity, userHistory + 100);

                var started = Ok(ToolRegistry.Execute("manage_profiler", A("action", "start", "profileEditor", true, "maxFrames", (double)maxFrames,
                    "modules", new List<object> { "CPU", "GPU", "Physics" })));
                Assert.IsTrue(ProfilerDriver.enabled);
                Assert.IsTrue(ProfilerDriver.profileGPU, "GPU requested → profileGPU on while recording");
                Assert.IsTrue(ProfilerDriver.IsAreaEnabled(UnityEngine.Profiling.ProfilerArea.Physics));
                Assert.IsFalse(ProfilerDriver.IsAreaEnabled(UnityEngine.Profiling.ProfilerArea.Audio), "modules are exclusive: Audio was not requested");
                Assert.IsFalse(ProfilerDriver.IsAreaEnabled(UnityEngine.Profiling.ProfilerArea.Memory), "modules are exclusive: Memory was not requested");
                var session = (Dictionary<string, object>)started["session"];
                CollectionAssert.AreEquivalent(new[] { "CPU", "GPU", "Physics" }, ((List<object>)session["recordedModules"]).Cast<string>());
                Assert.AreEqual(true, session["recordedGpu"]);
                if (maxFrames > userHistory)
                    Assert.AreEqual(maxFrames, session["historyLength"], "the frame history is raised for a capture larger than it");

                var stopped = Ok(ToolRegistry.Execute("manage_profiler", A("action", "stop")));
                Assert.AreEqual(userWasRecording, ProfilerDriver.enabled, "the user's recording state is restored");
                Assert.AreEqual(false, ProfilerDriver.profileGPU, "profileGPU restored");
                Assert.AreEqual(prevEditor, ProfilerDriver.profileEditor, "profiled target restored");
                foreach (var a in areas)
                    Assert.AreEqual(setup[a], ProfilerDriver.IsAreaEnabled(a), "module " + a + " restored");
                var s2 = (Dictionary<string, object>)stopped["session"];
                Assert.AreEqual(userHistory, s2["historyLength"], "an (empty) capture fits the user's history: restored at once");
                Assert.IsFalse(s2.ContainsKey("historyRestorePending"));
                Assert.AreEqual(true, s2["recordedGpu"], "status after stop still says what was recorded");
            }
            finally
            {
                if (ProfilerSession.McpSessionActive) ProfilerSession.Stop("test cleanup", false, false);
                ProfilerDriver.enabled = prevEnabled;
                foreach (var kv in before) ProfilerDriver.SetAreaEnabled(kv.Key, kv.Value);
                ProfilerDriver.profileEditor = prevEditor;
                ProfilerDriver.ClearAllFrames();
            }
        }

        [UnityTest]
        public IEnumerator Counters_SampleOverFrames()
        {
            var task = ToolRegistry.Execute("manage_profiler", A("action", "counters", "frames", 3.0, "timeoutSeconds", 10.0,
                "names", new List<object> { "Memory/GC Reserved Memory", "GC Used Memory", "Definitely Not A Counter" })) as Task<object>;
            Assert.IsNotNull(task);
            var sw = Stopwatch.StartNew();
            while (!task.IsCompleted && sw.Elapsed.TotalSeconds < 30) yield return null;
            Assert.IsTrue(task.IsCompleted, "counters did not finish in time");
            var d = Ok(task.Result);
            var counters = (List<object>)d["counters"];
            Assert.AreEqual(2, counters.Count);
            var gc = counters.Cast<Dictionary<string, object>>().Single(c => (string)c["name"] == "GC Used Memory");
            Assert.AreEqual("bytes", gc["unit"]);
            Assert.IsTrue(((List<object>)d["missing"]).Cast<string>().Any(m => m.StartsWith("Definitely Not A Counter")));
        }
#endif
    }
}

#endif
