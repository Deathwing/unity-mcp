// ProfilerAnalysisTests — the pure aggregation / ranking / spike / counter
// math behind analyze_profiler and manage_profiler counters, on synthetic
// hierarchy data (no Profiler needed).

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class ProfilerAnalysisTests
    {
#if UNITY_2022_3_OR_NEWER
        [Test]
        public void Comparison_NormalizesMarkersByFrameCountAndRanksBothDirections()
        {
            var a = new ProfilerComparison.Data { format = "unity-mcp.cpu.v1", frameMs = new[] { 4d, 12d },
                settings = new ProfilerComparison.Settings { platform = "WindowsPlayer" },
                markers = new[] { new ProfilerComparison.Cost { name = "AbsentNext", selfMs = 6 }, new ProfilerComparison.Cost { name = "Shared", selfMs = 4 } } };
            var b = new ProfilerComparison.Data { format = a.format, frameMs = new[] { 9d },
                settings = new ProfilerComparison.Settings { platform = "WindowsEditor" },
                markers = new[] { new ProfilerComparison.Cost { name = "Shared", selfMs = 2 }, new ProfilerComparison.Cost { name = "New", selfMs = 1 } } };
            var r = ProfilerComparison.Difference(a, b, 2);
            var json = (Dictionary<string, object>)MiniJSON.Deserialize(JsonValue.Serialize(r));
            var median = (Dictionary<string, object>)json["medianFrameMs"];
            Assert.AreEqual(1d, System.Convert.ToDouble(median["delta"]));
            var p95 = (Dictionary<string, object>)json["p95FrameMs"];
            Assert.AreEqual(-2.6, System.Convert.ToDouble(p95["delta"]), .00001);
            var markers = ((List<object>)json["markers"]).Cast<Dictionary<string, object>>().ToList();
            CollectionAssert.AreEqual(new[] { "AbsentNext", "New" }, markers.Select(m => m["name"]));
            Assert.AreEqual(-3d, System.Convert.ToDouble(markers[0]["deltaMs"]));
            Assert.AreEqual("removed", markers[0]["presence"]);
            Assert.AreEqual("added", markers[1]["presence"]);
            Assert.AreEqual(1, ((List<object>)json["mismatchedSettings"]).Count);
            CollectionAssert.Contains((List<object>)json["unknownSettings"], "unityVersion");
            b.frameMs[0] = double.NaN;
            Assert.Throws<System.IO.InvalidDataException>(() => ProfilerComparison.Difference(a, b, 1));
        }
#endif

        // ─── synthetic frame builder ───────────────────────────────

        private sealed class Frame
        {
            public int Index;
            public double Ms;
            public readonly List<ProfilerNode> Nodes = new List<ProfilerNode>();
            private readonly List<string> _stack = new List<string>();

            public Frame Push(string name, double total, double self, int calls = 1, long gc = 0, MarkerKind kind = MarkerKind.Engine, string thread = "Main Thread")
            {
                Nodes.Add(new ProfilerNode { Name = name, TotalMs = total, SelfMs = self, Calls = calls, GcBytes = gc, Kind = kind, Thread = thread, Ancestors = _stack.ToList() });
                _stack.Add(name);
                return this;
            }

            public Frame Leaf(string name, double total, double self, int calls = 1, long gc = 0, MarkerKind kind = MarkerKind.Engine, string thread = "Main Thread")
            {
                Nodes.Add(new ProfilerNode { Name = name, TotalMs = total, SelfMs = self, Calls = calls, GcBytes = gc, Kind = kind, Thread = thread, Ancestors = _stack.ToList() });
                return this;
            }

            public Frame Pop() { _stack.RemoveAt(_stack.Count - 1); return this; }
        }

        /// <summary>
        /// PlayerLoop(total) ─ Update.ScriptRunBehaviourUpdate ─ BehaviourUpdate ─ Spinner.Update() [Invoke] ─ GC.Alloc
        ///                  └ Physics.Simulate
        /// </summary>
        private static Frame GameFrame(int index, double spinnerSelf, long gcBytes, double physics = 1.0)
        {
            var spinnerTotal = spinnerSelf + 0.1;
            var behaviour = spinnerTotal + 0.2;
            var script = behaviour + 0.2;
            var loop = script + physics + 0.5;
            var f = new Frame { Index = index, Ms = loop + 1.0 };
            f.Push("PlayerLoop", loop, 0.5)
                .Push("Update.ScriptRunBehaviourUpdate", script, 0.2)
                .Push("BehaviourUpdate", behaviour, 0.2)
                .Push("Spinner.Update() [Invoke]", spinnerTotal, spinnerSelf, 1, gcBytes, MarkerKind.Script)
                .Leaf(ProfilerStats.GcAllocMarker, 0.1, 0.1, 4, gcBytes)
                .Pop().Pop().Pop()
                .Leaf("Physics.Simulate", physics, physics)
                .Pop();
            return f;
        }

        private static void Feed(MarkerAggregator agg, IEnumerable<Frame> frames)
        {
            foreach (var f in frames)
            {
                agg.BeginFrame(f.Index, f.Ms);
                foreach (var n in f.Nodes) agg.Add(n);
                agg.EndFrame();
            }
        }

        // ─── stats ─────────────────────────────────────────────────

        [Test]
        public void Percentile_InterpolatesLinearly()
        {
            var v = new List<double> { 1, 2, 3, 4, 5 };
            Assert.AreEqual(1, ProfilerStats.Percentile(v, 0), 1e-9);
            Assert.AreEqual(3, ProfilerStats.Percentile(v, 50), 1e-9);
            Assert.AreEqual(5, ProfilerStats.Percentile(v, 100), 1e-9);
            Assert.AreEqual(4.8, ProfilerStats.Percentile(v, 95), 1e-9);
            Assert.AreEqual(0, ProfilerStats.Percentile(new List<double>(), 50));
            Assert.AreEqual(7, ProfilerStats.Percentile(new List<double> { 7 }, 95));
        }

        [Test]
        public void Summarize_ComputesAvgMinMaxStdDev()
        {
            var s = ProfilerStats.Summarize(new double[] { 2, 4, 4, 4, 5, 5, 7, 9 });
            Assert.AreEqual(8, s.Count);
            Assert.AreEqual(5, s.Avg, 1e-9);
            Assert.AreEqual(2, s.Min);
            Assert.AreEqual(9, s.Max);
            Assert.AreEqual(2, s.StdDev, 1e-9);
            Assert.AreEqual(4.5, s.P50, 1e-9);
            var empty = ProfilerStats.Summarize(new double[0]);
            Assert.AreEqual(0, empty.Count);
            Assert.AreEqual(0, empty.Avg);
        }

        // ─── aggregation / ranking ─────────────────────────────────

        [Test]
        public void TopMarkers_RanksBySelf_AndAveragesOverAllFrames()
        {
            var agg = new MarkerAggregator();
            Feed(agg, new[] { GameFrame(10, 6, 1000), GameFrame(11, 8, 3000), GameFrame(12, 4, 0) });

            var top = agg.Rank(MarkerSort.Self, 3);
            Assert.AreEqual("Spinner.Update() [Invoke]", top[0].Name);
            Assert.AreEqual(MarkerKind.Script, top[0].Kind);
            Assert.AreEqual(18, top[0].SelfSum, 1e-9);
            Assert.AreEqual(8, top[0].SelfMax, 1e-9);
            Assert.AreEqual(11, top[0].TotalMaxFrame, "worst frame is the 8 ms one");
            Assert.AreEqual("Physics.Simulate", top[1].Name);

            var row = agg.RowToDict(top[0], MarkerSort.Self);
            Assert.AreEqual(6.0, (double)row["selfMs"], 1e-9, "18 ms over 3 frames");
            Assert.AreEqual(3, row["frames"]);
            Assert.AreEqual(1333L, row["gcBytesPerFrame"], "GC.Alloc bytes are attributed to the direct parent");
            Assert.AreEqual("script", row["kind"]);
            // frame ms = PlayerLoop total + 1: 9, 11, 7 → avg 9; 6 ms self / 9 ms
            Assert.AreEqual(66.7, (double)row["pctOfFrame"], 0.05);
        }

        [Test]
        public void TopMarkers_SortsByTotalGcAndCalls()
        {
            var agg = new MarkerAggregator();
            Feed(agg, new[] { GameFrame(1, 6, 1000), GameFrame(2, 6, 1000) });
            Assert.AreEqual("PlayerLoop", agg.Rank(MarkerSort.Total, 1)[0].Name);
            var gc = agg.Rank(MarkerSort.GcAlloc, 5);
            Assert.AreEqual(1, gc.Count, "only markers that allocate are listed for gcAlloc");
            Assert.AreEqual("Spinner.Update() [Invoke]", gc[0].Name);
            Assert.AreEqual(ProfilerStats.GcAllocMarker, agg.Rank(MarkerSort.Calls, 1)[0].Name, "GC.Alloc has 4 calls per frame");
        }

        [Test]
        public void MarkerAbsentFromSomeFrames_CountsZeroInAverage()
        {
            var agg = new MarkerAggregator();
            var withSpike = new Frame { Index = 1, Ms = 10 };
            withSpike.Push("PlayerLoop", 9, 1).Leaf("Rare.Thing", 8, 8).Pop();
            var without = new Frame { Index = 2, Ms = 2 };
            without.Leaf("PlayerLoop", 1, 1);
            Feed(agg, new[] { withSpike, without });
            var rare = agg.Get("Rare.Thing");
            Assert.AreEqual(1, rare.FramesPresent);
            Assert.AreEqual(4.0, (double)agg.RowToDict(rare, MarkerSort.Self)["selfMs"], 1e-9);
        }

        [Test]
        public void RecursiveMarker_TotalCountedOnce_SelfAdds()
        {
            var agg = new MarkerAggregator();
            var f = new Frame { Index = 1, Ms = 10 };
            f.Push("Walk", 10, 2).Push("Walk", 8, 3).Leaf("Walk", 5, 5).Pop().Pop();
            Feed(agg, new[] { f });
            var walk = agg.Get("Walk");
            Assert.AreEqual(10, walk.TotalSum, 1e-9, "outermost total only");
            Assert.AreEqual(10, walk.SelfSum, 1e-9, "self times add up");
            Assert.AreEqual(3, walk.Calls);
        }

        [Test]
        public void KindSplit_SumsSelfByKind()
        {
            var agg = new MarkerAggregator();
            Feed(agg, new[] { GameFrame(1, 6, 0) });
            var split = agg.KindSplit();
            var script = (Dictionary<string, object>)split["script"];
            var engine = (Dictionary<string, object>)split["engine"];
            Assert.AreEqual(6.0, (double)script["selfMsPerFrame"], 1e-9);
            // engine self: PlayerLoop 0.5 + ScriptRun 0.2 + BehaviourUpdate 0.2 + GC.Alloc 0.1 + Physics 1.0
            Assert.AreEqual(2.0, (double)engine["selfMsPerFrame"], 1e-9);
            Assert.AreEqual(75.0, (double)script["pctOfSampledSelf"], 0.05);
        }

        [Test]
        public void FrameStats_ReportsRangeAndGc()
        {
            var agg = new MarkerAggregator();
            Feed(agg, new[] { GameFrame(5, 6, 1000), GameFrame(6, 6, 3000) });
            var fs = agg.FrameStats();
            Assert.AreEqual(2, fs["frames"]);
            Assert.AreEqual(5, fs["from"]);
            Assert.AreEqual(6, fs["to"]);
            Assert.AreEqual(2000L, fs["gcBytesPerFrame"]);
            Assert.AreEqual(3000L, fs["gcBytesMaxFrame"]);
        }

        [Test]
        public void Add_WithoutBeginFrame_Throws()
        {
            Assert.Throws<System.InvalidOperationException>(() => new MarkerAggregator().Add(new ProfilerNode { Name = "x" }));
        }

        // ─── marker focus ──────────────────────────────────────────

        [Test]
        public void MarkerFocus_CollectsCallersCalleesPathsAndSeries()
        {
            var focus = new MarkerFocus("BehaviourUpdate");
            foreach (var f in new[] { GameFrame(1, 6, 100), GameFrame(2, 6, 100), GameFrame(3, 30, 100) })
            {
                focus.BeginFrame(f.Index);
                foreach (var n in f.Nodes) focus.Add(n);
                focus.EndFrame();
            }
            Assert.IsTrue(focus.Found);
            Assert.AreEqual(3, focus.Series.Count);
            Assert.AreEqual("Update.ScriptRunBehaviourUpdate", focus.Callers.Keys.Single());
            Assert.AreEqual("Spinner.Update() [Invoke]", focus.Callees.Keys.Single());
            Assert.AreEqual("PlayerLoop > Update.ScriptRunBehaviourUpdate > BehaviourUpdate", focus.Paths.Keys.Single());
            var spikes = focus.SpikeFrames(5);
            Assert.AreEqual(1, spikes.Count);
            Assert.AreEqual(3, (int)spikes[0][0], "frame 3 is the outlier");

            var ranked = MarkerFocus.Ranked(focus.Callees, 3, 5, "callsPerFrame");
            var first = (Dictionary<string, object>)ranked[0];
            Assert.AreEqual("Spinner.Update() [Invoke]", first["name"]);
            Assert.AreEqual(1.0, (double)first["callsPerFrame"], 1e-9);
        }

        [Test]
        public void MarkerFocus_PathOf_TrimsLongPaths()
        {
            var path = MarkerFocus.PathOf(new List<string> { "a", "b", "c", "d" }, "leaf", 2);
            Assert.AreEqual("… > c > d > leaf", path);
            Assert.AreEqual("leaf", MarkerFocus.PathOf(null, "leaf"));
        }

        [Test]
        public void MarkerFocus_UnknownMarker_NotFound()
        {
            var focus = new MarkerFocus("Nope");
            var f = GameFrame(1, 6, 0);
            focus.BeginFrame(1);
            foreach (var n in f.Nodes) focus.Add(n);
            focus.EndFrame();
            Assert.IsFalse(focus.Found);
            Assert.AreEqual(0, focus.Series[0][1]);
        }

        // ─── gc ────────────────────────────────────────────────────

        [Test]
        public void Gc_AttributesBytesToCallers_RankedByBytes()
        {
            var gc = new GcAggregator();
            for (var i = 0; i < 4; i++)
            {
                var f = new Frame { Index = i, Ms = 5 };
                f.Push("PlayerLoop", 4, 1)
                    .Push("Spinner.Update() [Invoke]", 2, 1.9, 1, 4096, MarkerKind.Script).Leaf(ProfilerStats.GcAllocMarker, 0.1, 0.1, 8, 4096).Pop()
                    .Push("UI.Layout", 1, 0.9, 1, i == 0 ? 100 : 0).Leaf(ProfilerStats.GcAllocMarker, 0.1, 0.1, 1, i == 0 ? 100 : 0).Pop()
                    .Pop();
                gc.BeginFrame(f.Index);
                foreach (var n in f.Nodes) gc.Add(n);
                gc.EndFrame();
            }
            var r = gc.Result(10);
            Assert.AreEqual(4 * 4096L + 100, r["totalBytes"]);
            Assert.AreEqual(33L, r["totalAllocs"]);
            Assert.AreEqual(4, r["framesWithAllocs"]);
            var sites = (List<object>)r["sites"];
            var top = (Dictionary<string, object>)sites[0];
            Assert.AreEqual("Spinner.Update() [Invoke]", top["caller"]);
            Assert.AreEqual("script", top["kind"]);
            Assert.AreEqual("PlayerLoop > Spinner.Update() [Invoke]", top["path"]);
            Assert.AreEqual(4096L, top["bytesPerFrame"]);
            Assert.AreEqual(8.0, (double)top["allocsPerFrame"], 1e-9);
            Assert.AreEqual(4, top["frames"]);
            var second = (Dictionary<string, object>)sites[1];
            Assert.AreEqual("UI.Layout", second["caller"]);
            Assert.AreEqual(1, second["frames"]);
            Assert.AreEqual(100L, second["maxFrameBytes"]);
        }

        // ─── spikes ────────────────────────────────────────────────

        private static List<KeyValuePair<int, double>> Times(params double[] ms) =>
            ms.Select((v, i) => new KeyValuePair<int, double>(100 + i, v)).ToList();

        [Test]
        public void Spikes_PercentileMode_FindsWorstFramesFirst()
        {
            var frames = Times(10, 10, 11, 10, 40, 10, 12, 10, 10, 25);
            var r = SpikeDetector.Detect(frames, null, 80, 5);
            Assert.AreEqual("percentile", r.Mode);
            Assert.AreEqual(10, r.Median, 1e-9);
            Assert.AreEqual(2, r.Above);
            Assert.AreEqual(104, r.Spikes[0].Key);
            Assert.AreEqual(109, r.Spikes[1].Key);
        }

        [Test]
        public void Spikes_ThresholdMode_AndLimit()
        {
            var frames = Times(10, 30, 31, 32, 10);
            var r = SpikeDetector.Detect(frames, 20, null, 2);
            Assert.AreEqual("thresholdMs", r.Mode);
            Assert.AreEqual(20, r.Threshold);
            Assert.AreEqual(3, r.Above);
            Assert.AreEqual(2, r.Spikes.Count);
            Assert.AreEqual(32, r.Spikes[0].Value);
        }

        [Test]
        public void Spikes_FlatCapture_HasNone_AndEmptyIsSafe()
        {
            Assert.AreEqual(0, SpikeDetector.Detect(Times(16, 16, 16, 16), null, null, 5).Above);
            Assert.AreEqual(0, SpikeDetector.Detect(new List<KeyValuePair<int, double>>(), null, null, 5).Spikes.Count);
        }

        [Test]
        public void SpikeContributors_RankByExcessOverBaseline()
        {
            var agg = new MarkerAggregator(trackPerFrame: true);
            Feed(agg, new[] { GameFrame(1, 6, 0, 1), GameFrame(2, 6, 0, 1), GameFrame(3, 6, 0, 20) });
            var det = SpikeDetector.Detect(agg.Frames, null, 90, 1);
            Assert.AreEqual(3, det.Spikes[0].Key);
            var contributors = SpikeDetector.Contributors(agg.PerFrame[3],
                n => agg.Get(n).SelfSum / agg.FrameCount,
                n => MarkerClassifier.KindName(agg.Get(n).Kind), 3);
            var top = (Dictionary<string, object>)contributors[0];
            Assert.AreEqual("Physics.Simulate", top["name"], "Spinner costs the same every frame; physics is what spiked");
            Assert.AreEqual(20.0, (double)top["selfMs"], 1e-9);
            Assert.AreEqual(12.667, (double)top["excessMs"], 0.001);
        }

        // ─── counters ──────────────────────────────────────────────

        [Test]
        public void CounterMath_ConvertsNanosecondsAndBytes()
        {
            Assert.AreEqual("ns", CounterMath.UnitToken("TimeNanoseconds"));
            Assert.AreEqual("bytes", CounterMath.UnitToken("Bytes"));
            Assert.AreEqual("count", CounterMath.UnitToken("Count"));

            var ms = CounterMath.Summarize(new List<double> { 1_000_000, 3_000_000, 2_000_000 }, "ns");
            Assert.AreEqual("ms", ms["unit"]);
            Assert.AreEqual(2.0, (double)ms["avg"], 1e-9);
            Assert.AreEqual(1.0, (double)ms["min"], 1e-9);
            Assert.AreEqual(3.0, (double)ms["max"], 1e-9);
            Assert.AreEqual(2.0, (double)ms["last"], 1e-9);
            Assert.AreEqual(3, ms["samples"]);

            var bytes = CounterMath.Summarize(new List<double> { 1048576, 3145728 }, "bytes");
            Assert.AreEqual(2.0, (double)bytes["avgMB"], 1e-9);
            Assert.AreEqual(3.0, (double)bytes["maxMB"], 1e-9);

            var none = CounterMath.Summarize(new List<double>(), "count");
            Assert.AreEqual(0, none["samples"]);
        }

        // ─── classification ────────────────────────────────────────

        [Test]
        public void Classifier_ScriptWinsOverEditorLoop()
        {
            Assert.AreEqual(MarkerKind.Script, MarkerClassifier.Classify("Foo.Update() [Invoke]", 0, "", false));
            Assert.AreEqual(MarkerKind.Script, MarkerClassifier.Classify("MyMarker", 0, "Scripts", true), "user markers inside EditorLoop stay script");
            Assert.AreEqual(MarkerKind.Script, MarkerClassifier.Classify("Deep", MarkerClassifier.FlagScriptDeepProfiler, "", false));
            Assert.AreEqual(MarkerKind.Editor, MarkerClassifier.Classify("EditorLoop", 0, "", false));
            Assert.AreEqual(MarkerKind.Editor, MarkerClassifier.Classify("Inspector.Repaint", 0, "GUI", true));
            Assert.AreEqual(MarkerKind.Editor, MarkerClassifier.Classify("X", MarkerClassifier.FlagAvailabilityEditor, "", false));
            Assert.AreEqual(MarkerKind.Engine, MarkerClassifier.Classify("Physics.Simulate", 0, "Physics", false));
            Assert.IsTrue(MarkerClassifier.IsEditorRoot("EditorLoop", 0));
            Assert.IsFalse(MarkerClassifier.IsEditorRoot("PlayerLoop", 0));
        }

        [Test]
        public void Classifier_PackageMarkersInScriptsCategoryAreEngine()
        {
            const int script = MarkerClassifier.FlagScript;
            // URP's ProfilingSampler / Render Graph markers live in the Scripts category with the script flag.
            Assert.AreEqual(MarkerKind.Engine, MarkerClassifier.Classify("Inl_On Record Render Graph", script, "Scripts", false));
            Assert.AreEqual(MarkerKind.Engine, MarkerClassifier.Classify("Inl_UniversalRenderPipeline.RenderSingleCameraInternal: Main Camera", script, "Scripts", false));
            Assert.AreEqual(MarkerKind.Engine, MarkerClassifier.Classify("RecordAndExecuteRenderGraph", script, "Scripts", false));
            Assert.AreEqual(MarkerKind.Engine, MarkerClassifier.Classify("Execute Render Graph", 0, "Render", false));
            // By assembly: package code is engine, project code is script.
            Assert.AreEqual(MarkerKind.Engine, MarkerClassifier.Classify("Unity.RenderPipelines.Core.Runtime.dll!UnityEngine.Rendering::RenderPipelineManager.DoRenderLoop_Internal() [Invoke]", MarkerClassifier.FlagScriptInvoke, "Scripts", false));
            Assert.AreEqual(MarkerKind.Script, MarkerClassifier.Classify("Assembly-CSharp.dll!Game::PlayerController.Update() [Invoke]", MarkerClassifier.FlagScriptInvoke, "Scripts", false));
            Assert.AreEqual(MarkerKind.Script, MarkerClassifier.Classify("PlayerController.Update() [Invoke]", MarkerClassifier.FlagScriptInvoke, "Scripts", false));
            Assert.AreEqual(MarkerKind.Script, MarkerClassifier.Classify("MyGame.Pathfinding", script, "Scripts", false), "a user ProfilerMarker outside any context is the project's");
            // By context: a plain marker inside package code is engine, inside project code script.
            Assert.AreEqual(MarkerKind.Engine, MarkerClassifier.Classify("DrawOpaqueObjects", script, "Scripts", false, ScriptContext.Package));
            Assert.AreEqual(MarkerKind.Script, MarkerClassifier.Classify("MyGame.Pathfinding", script, "Scripts", false, ScriptContext.User));
            Assert.AreEqual(MarkerKind.Editor, MarkerClassifier.Classify("Inl_Something", script, "Scripts", true), "package markers in the EditorLoop are editor");

            Assert.AreEqual(ScriptContext.Package, MarkerClassifier.ChildContext("Unity.RenderPipelines.Universal.Runtime.dll!UnityEngine.Rendering.Universal::UniversalRenderPipeline.Render() [Invoke]", 0, ScriptContext.None));
            Assert.AreEqual(ScriptContext.Package, MarkerClassifier.ChildContext("Inl_Draw Opaques", script, ScriptContext.User));
            Assert.AreEqual(ScriptContext.User, MarkerClassifier.ChildContext("Assembly-CSharp.dll!::Spinner.Update() [Invoke]", 0, ScriptContext.Package));
            Assert.AreEqual(ScriptContext.User, MarkerClassifier.ChildContext("Spinner.Update() [Invoke]", 0, ScriptContext.None));
            Assert.AreEqual(ScriptContext.Package, MarkerClassifier.ChildContext("PlainMarker", script, ScriptContext.Package), "plain markers inherit");
        }

        // ─── argument parsing ──────────────────────────────────────

        [Test]
        public void Range_DefaultsToNewestMaxSpan()
        {
            Assert.IsTrue(ProfilerArgs.TryResolveRange(null, null, 100, 999, 300, out var f, out var t, out _, out var clamped));
            Assert.AreEqual(700, f);
            Assert.AreEqual(999, t);
            Assert.IsFalse(clamped, "default clamping to the span is not reported");

            Assert.IsTrue(ProfilerArgs.TryResolveRange(null, null, 10, 50, 300, out f, out t, out _, out _));
            Assert.AreEqual(10, f);
            Assert.AreEqual(50, t);
        }

        [Test]
        public void Range_NegativeFrom_IsLastNFrames()
        {
            Assert.IsTrue(ProfilerArgs.TryResolveRange(-60, null, 0, 999, 300, out var f, out var t, out _, out _));
            Assert.AreEqual(940, f);
            Assert.AreEqual(999, t);
        }

        [Test]
        public void Range_ExplicitBounds_ClampAndReport()
        {
            Assert.IsTrue(ProfilerArgs.TryResolveRange(5, 2000, 10, 999, 300, out var f, out var t, out _, out var clamped));
            Assert.AreEqual(999, t);
            Assert.AreEqual(700, f, "span limit keeps the newest end");
            Assert.IsTrue(clamped);

            Assert.IsTrue(ProfilerArgs.TryResolveRange(20, null, 10, 999, 50, out f, out t, out _, out _));
            Assert.AreEqual(20, f);
            Assert.AreEqual(69, t, "from alone spans maxSpan frames forward");
        }

        [Test]
        public void Range_Errors()
        {
            Assert.IsFalse(ProfilerArgs.TryResolveRange(null, null, -1, -1, 300, out _, out _, out var error, out _));
            StringAssert.Contains("No profiler frames", error);
            Assert.IsFalse(ProfilerArgs.TryResolveRange(50, 40, 0, 100, 300, out _, out _, out error, out _));
            StringAssert.Contains("after", error);
            Assert.IsFalse(ProfilerArgs.TryResolveRange(500, 600, 0, 100, 300, out _, out _, out error, out _));
            StringAssert.Contains("outside", error);
        }

        [Test]
        public void SortAndThreadSelectors()
        {
            Assert.IsTrue(ProfilerArgs.TryParseSort(null, out var s)); Assert.AreEqual(MarkerSort.Self, s);
            Assert.IsTrue(ProfilerArgs.TryParseSort("gcAlloc", out s)); Assert.AreEqual(MarkerSort.GcAlloc, s);
            Assert.IsTrue(ProfilerArgs.TryParseSort("TOTAL", out s)); Assert.AreEqual(MarkerSort.Total, s);
            Assert.IsFalse(ProfilerArgs.TryParseSort("speed", out _));

            Assert.AreEqual("main", ProfilerArgs.NormalizeThread(null));
            Assert.AreEqual("main", ProfilerArgs.NormalizeThread("Main Thread"));
            Assert.AreEqual("render", ProfilerArgs.NormalizeThread("Render"));
            Assert.AreEqual("all", ProfilerArgs.NormalizeThread("*"));
            Assert.AreEqual("Job.Worker 3", ProfilerArgs.NormalizeThread(" Job.Worker 3 "));

            Assert.IsTrue(ProfilerArgs.ThreadMatches("main", 0, "Main Thread", ""));
            Assert.IsFalse(ProfilerArgs.ThreadMatches("main", 1, "Render Thread", ""));
            Assert.IsTrue(ProfilerArgs.ThreadMatches("render", 1, "Render Thread", ""));
            Assert.IsTrue(ProfilerArgs.ThreadMatches("Job/Worker 0", 4, "Worker 0", "Job"));
            Assert.IsTrue(ProfilerArgs.ThreadMatches("worker", 4, "Worker 0", "Job"));
            Assert.IsFalse(ProfilerArgs.ThreadMatches("Audio", 4, "Worker 0", "Job"));
        }

        [Test]
        public void ArgHelpers_ParseNumbersAndLists()
        {
            var args = new Dictionary<string, object>
            {
                { "a", 3.6 }, { "b", "12" }, { "c", "x" }, { "list", new List<object> { "CPU", " ", "GPU" } }, { "csv", "CPU, Memory" }
            };
            Assert.AreEqual(4, ProfilerArgs.OptInt(args, "a"));
            Assert.AreEqual(12, ProfilerArgs.OptInt(args, "b"));
            Assert.IsNull(ProfilerArgs.OptInt(args, "c"));
            Assert.IsNull(ProfilerArgs.OptDouble(args, "missing"));
            CollectionAssert.AreEqual(new[] { "CPU", "GPU" }, ProfilerArgs.StringList(args, "list"));
            CollectionAssert.AreEqual(new[] { "CPU", "Memory" }, ProfilerArgs.StringList(args, "csv"));
        }
    }
}

#endif
