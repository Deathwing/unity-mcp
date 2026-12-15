// ProfilerAnalysis — pure aggregation / ranking math behind analyze_profiler
// and manage_profiler counters. No Unity API: the capture wrapper
// (ProfilerCapture.cs) walks HierarchyFrameDataView items and feeds them in
// as ProfilerNode values, one frame at a time, so every number an agent sees
// is unit-testable on synthetic data.
//
// Conventions:
//   • A "frame" is one profiler frame; per-frame averages divide by the number
//     of frames in the analysed range (a marker absent from a frame counts 0),
//     so avg × frames = total cost over the range.
//   • Total time of a marker nested inside itself (recursion, or the same
//     marker reached again lower in the tree) is counted once — only the
//     outermost occurrence contributes. Self time always adds.
//   • "selfGcBytes" of a marker = the bytes of the GC.Alloc samples that are
//     its DIRECT children (who allocated), not the inclusive subtree.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace UnityMCP
{
    internal enum MarkerKind { Engine, Script, Editor }

    internal enum MarkerSort { Self, Total, GcAlloc, Calls }

    /// <summary>One merged hierarchy item of one frame on one thread.</summary>
    internal struct ProfilerNode
    {
        public string Name;
        public string Thread;
        public double TotalMs;
        public double SelfMs;
        public int Calls;
        /// <summary>Inclusive GC bytes (Unity's "GC Alloc" column).</summary>
        public long GcBytes;
        public MarkerKind Kind;
        /// <summary>Names from the thread root down to the parent (excludes self). A live stack — copy before retaining.</summary>
        public IReadOnlyList<string> Ancestors;

        public string Parent => Ancestors != null && Ancestors.Count > 0 ? Ancestors[Ancestors.Count - 1] : null;

        public bool HasAncestorNamed(string name)
        {
            if (Ancestors == null) return false;
            for (var i = 0; i < Ancestors.Count; i++)
                if (string.Equals(Ancestors[i], name, StringComparison.Ordinal)) return true;
            return false;
        }
    }

    internal sealed class StatSummary
    {
        public int Count;
        public double Sum, Avg, Min, Max, P50, P95, StdDev;

        public Dictionary<string, object> ToDict(int digits = 3) => new Dictionary<string, object>
        {
            { "avg", ProfilerStats.Round(Avg, digits) },
            { "min", ProfilerStats.Round(Min, digits) },
            { "max", ProfilerStats.Round(Max, digits) },
            { "p50", ProfilerStats.Round(P50, digits) },
            { "p95", ProfilerStats.Round(P95, digits) },
            { "stdDev", ProfilerStats.Round(StdDev, digits) },
            { "count", Count }
        };
    }

    internal static class ProfilerStats
    {
        public const string GcAllocMarker = "GC.Alloc";

        public static double Round(double v, int digits = 3)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0;
            return Math.Round(v, digits, MidpointRounding.AwayFromZero);
        }

        /// <summary>Linear-interpolated percentile (p in 0..100) of an ascending list; 0 when empty.</summary>
        public static double Percentile(IList<double> sortedAscending, double p)
        {
            if (sortedAscending == null || sortedAscending.Count == 0) return 0;
            if (sortedAscending.Count == 1) return sortedAscending[0];
            p = Math.Max(0, Math.Min(100, p));
            var rank = p / 100.0 * (sortedAscending.Count - 1);
            var lo = (int)Math.Floor(rank);
            var hi = (int)Math.Ceiling(rank);
            if (lo == hi) return sortedAscending[lo];
            return sortedAscending[lo] + (sortedAscending[hi] - sortedAscending[lo]) * (rank - lo);
        }

        public static StatSummary Summarize(IEnumerable<double> values)
        {
            var list = values == null ? new List<double>() : values.Where(v => !double.IsNaN(v)).ToList();
            var s = new StatSummary { Count = list.Count };
            if (list.Count == 0) return s;
            list.Sort();
            s.Min = list[0];
            s.Max = list[list.Count - 1];
            s.Sum = list.Sum();
            s.Avg = s.Sum / list.Count;
            s.P50 = Percentile(list, 50);
            s.P95 = Percentile(list, 95);
            var variance = list.Sum(v => (v - s.Avg) * (v - s.Avg)) / list.Count;
            s.StdDev = Math.Sqrt(variance);
            return s;
        }

        public static double BytesToMB(double bytes) => bytes / (1024.0 * 1024.0);

        /// <summary>Median absolute deviation scaled to σ for normal data (× 1.4826).</summary>
        public static double ScaledMad(IList<double> values)
        {
            if (values == null || values.Count == 0) return 0;
            var sorted = values.OrderBy(v => v).ToList();
            var median = Percentile(sorted, 50);
            var deviations = sorted.Select(v => Math.Abs(v - median)).OrderBy(v => v).ToList();
            return Percentile(deviations, 50) * 1.4826;
        }

        /// <summary>Outlier threshold: max(1.5 × median, median + 3 × scaled MAD, median + 0.05).</summary>
        public static double RobustSpikeThreshold(IList<double> values)
        {
            if (values == null || values.Count == 0) return 0;
            var median = Percentile(values.OrderBy(v => v).ToList(), 50);
            return Math.Max(Math.Max(median * 1.5, median + 3 * ScaledMad(values)), median + 0.05);
        }
    }

    /// <summary>Whose managed code a subtree runs: unknown, the project's, or Unity's / a package's.</summary>
    internal enum ScriptContext { None, User, Package }

    /// <summary>Script / engine / editor split from marker metadata.</summary>
    internal static class MarkerClassifier
    {
        // Unity.Profiling.LowLevel.MarkerFlags values (stable since 2020.1).
        public const int FlagScript = 1 << 1;
        public const int FlagAvailabilityEditor = 1 << 2;
        public const int FlagScriptInvoke = 1 << 5;
        public const int FlagScriptDeepProfiler = 1 << 6;

        public static MarkerKind Classify(string name, int markerFlags, string categoryName, bool underEditorLoop) =>
            Classify(name, markerFlags, categoryName, underEditorLoop, ScriptContext.None);

        /// <summary>
        /// Managed markers (script flags, the "Scripts" category, [Invoke] /
        /// [Coroutine]) are "script" only when they are the project's code:
        /// Unity and packages create their ProfilerMarkers / CustomSamplers in
        /// the Scripts category too (URP's "Inl_…" samplers, Render Graph), so
        /// the origin comes from the marker's assembly ("X.dll!…"), known
        /// Unity / SRP marker names, or the nearest enclosing invoke
        /// (<paramref name="context"/>). User code wins over EditorLoop (a user
        /// MonoBehaviour stays "script" in an edit-mode capture); then anything
        /// editor-only or below EditorLoop is "editor"; the rest is "engine".
        /// </summary>
        public static MarkerKind Classify(string name, int markerFlags, string categoryName, bool underEditorLoop, ScriptContext context)
        {
            var managed = (markerFlags & (FlagScript | FlagScriptInvoke | FlagScriptDeepProfiler)) != 0
                          || string.Equals(categoryName, "Scripts", StringComparison.OrdinalIgnoreCase)
                          || IsInvokeName(name);
            if (managed && OriginOf(name, markerFlags, context) == ScriptContext.User) return MarkerKind.Script;
            if (underEditorLoop || IsEditorRoot(name, markerFlags)) return MarkerKind.Editor;
            return MarkerKind.Engine;
        }

        /// <summary>The script context the children of this marker run in.</summary>
        public static ScriptContext ChildContext(string name, int markerFlags, ScriptContext context)
        {
            var assembly = AssemblyOf(name);
            if (assembly != null) return IsUserAssembly(assembly) ? ScriptContext.User : ScriptContext.Package;
            if (IsUnityMarkerName(name)) return ScriptContext.Package;
            if (IsInvokeName(name) || (markerFlags & FlagScriptInvoke) != 0) return ScriptContext.User;
            return context;
        }

        /// <summary>Who owns a managed marker: its assembly, then its name, then the enclosing context (unknown = the project's).</summary>
        public static ScriptContext OriginOf(string name, int markerFlags, ScriptContext context)
        {
            var assembly = AssemblyOf(name);
            if (assembly != null) return IsUserAssembly(assembly) ? ScriptContext.User : ScriptContext.Package;
            if (IsUnityMarkerName(name)) return ScriptContext.Package;
            // A MonoBehaviour message / coroutine is the boundary into the project's code.
            if (IsInvokeName(name) || (markerFlags & FlagScriptInvoke) != 0) return ScriptContext.User;
            return context == ScriptContext.Package ? ScriptContext.Package : ScriptContext.User;
        }

        public static bool IsInvokeName(string name) =>
            !string.IsNullOrEmpty(name) && (name.EndsWith("[Invoke]", StringComparison.Ordinal) || name.EndsWith("[Coroutine]", StringComparison.Ordinal));

        private static readonly string[] s_UnityPrefixes =
        {
            "Inl_", // SRP Core ProfilingSampler inline samplers (URP / HDRP passes)
            "UnityEngine.", "UnityEditor.", "Unity.", "UniversalRenderPipeline", "HDRenderPipeline", "ScriptableRenderer",
            "RenderPipelineManager"
        };

        private static readonly string[] s_UnityFragments = { "Render Graph", "RenderGraph", "RenderPipeline", "ScriptableRenderContext" };

        /// <summary>Marker names created by Unity's own managed code or its render pipelines (by name alone).</summary>
        public static bool IsUnityMarkerName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (var p in s_UnityPrefixes)
                if (name.StartsWith(p, StringComparison.Ordinal)) return true;
            foreach (var f in s_UnityFragments)
                if (name.IndexOf(f, StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>Does this marker open an editor-only subtree (its descendants count as editor work)?</summary>
        public static bool IsEditorRoot(string name, int markerFlags) =>
            string.Equals(name, "EditorLoop", StringComparison.Ordinal) || (markerFlags & FlagAvailabilityEditor) != 0;

        /// <summary>"Assembly-CSharp.dll!::Foo.Update() [Invoke]" → "Assembly-CSharp"; null when the marker carries no assembly.</summary>
        public static string AssemblyOf(string markerName)
        {
            if (string.IsNullOrEmpty(markerName)) return null;
            var bang = markerName.IndexOf(".dll!", StringComparison.Ordinal);
            if (bang <= 0) return null;
            var name = markerName.Substring(0, bang);
            return name.IndexOf(' ') >= 0 ? null : name;
        }

        /// <summary>Project code rather than Unity / .NET / package code (by assembly name).</summary>
        public static bool IsUserAssembly(string assembly)
        {
            if (string.IsNullOrEmpty(assembly)) return false;
            foreach (var prefix in new[] { "Unity.", "UnityEngine", "UnityEditor", "System", "mscorlib", "netstandard", "Mono.", "nunit." })
                if (assembly.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        public static string KindName(MarkerKind k) => k == MarkerKind.Script ? "script" : k == MarkerKind.Editor ? "editor" : "engine";
    }

    /// <summary>Per-marker accumulation over a frame range.</summary>
    internal sealed class MarkerRow
    {
        public string Name;
        public MarkerKind Kind;
        public double SelfSum, TotalSum;
        public long Calls;
        public long SelfGcBytes;
        public long SelfGcCount;
        public int FramesPresent;
        public double SelfMax, TotalMax;
        public int TotalMaxFrame = -1;
        public HashSet<string> Threads = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Parent marker → total ms spent in this marker under it.</summary>
        public Dictionary<string, double> Parents = new Dictionary<string, double>(StringComparer.Ordinal);

        /// <summary>The parent this marker spends most of its time under (null at thread root).</summary>
        public string DominantParent
        {
            get
            {
                string best = null;
                var bestMs = -1.0;
                foreach (var kv in Parents)
                    if (kv.Value > bestMs || (kv.Value == bestMs && string.CompareOrdinal(kv.Key, best) < 0)) { best = kv.Key; bestMs = kv.Value; }
                return best;
            }
        }

        // Current-frame scratch.
        internal double CurSelf, CurTotal;
        internal long CurGc;
        internal bool Touched;
    }

    internal sealed class MarkerAggregator
    {
        private readonly Dictionary<string, MarkerRow> _rows = new Dictionary<string, MarkerRow>(StringComparer.Ordinal);
        private readonly List<MarkerRow> _touched = new List<MarkerRow>();
        private readonly bool _trackPerFrame;
        private int _frame = int.MinValue;
        private bool _inFrame;
        private readonly double[] _kindSelf = new double[3];
        private double _userScriptSelf;

        public readonly List<KeyValuePair<int, double>> Frames = new List<KeyValuePair<int, double>>();
        /// <summary>frame → marker → (self, total) — only when constructed with trackPerFrame.</summary>
        public readonly Dictionary<int, Dictionary<string, double[]>> PerFrame = new Dictionary<int, Dictionary<string, double[]>>();
        public readonly Dictionary<int, long> GcBytesPerFrame = new Dictionary<int, long>();

        public MarkerAggregator(bool trackPerFrame = false) { _trackPerFrame = trackPerFrame; }

        public int FrameCount => Frames.Count;
        public double FrameMsSum => Frames.Sum(f => f.Value);
        public IEnumerable<MarkerRow> Rows => _rows.Values;

        public void BeginFrame(int frame, double frameMs)
        {
            if (_inFrame) EndFrame();
            _frame = frame;
            _inFrame = true;
            Frames.Add(new KeyValuePair<int, double>(frame, frameMs));
            GcBytesPerFrame[frame] = 0;
            if (_trackPerFrame) PerFrame[frame] = new Dictionary<string, double[]>(StringComparer.Ordinal);
        }

        public void Add(ProfilerNode n)
        {
            if (!_inFrame) throw new InvalidOperationException("BeginFrame must be called before Add.");
            if (string.IsNullOrEmpty(n.Name)) return;
            var row = GetOrCreate(n.Name, n.Kind);
            if (!row.Touched) { row.Touched = true; _touched.Add(row); }
            row.CurSelf += n.SelfMs;
            row.SelfSum += n.SelfMs;
            row.Calls += Math.Max(0, n.Calls);
            if (!string.IsNullOrEmpty(n.Thread)) row.Threads.Add(n.Thread);
            var parentKey = n.Parent;
            if (parentKey != null)
                row.Parents[parentKey] = (row.Parents.TryGetValue(parentKey, out var pm) ? pm : 0) + Math.Max(n.TotalMs, n.SelfMs);
            if (!n.HasAncestorNamed(n.Name))
            {
                row.CurTotal += n.TotalMs;
                row.TotalSum += n.TotalMs;
            }
            _kindSelf[(int)n.Kind] += n.SelfMs;
            if (n.Kind == MarkerKind.Script && MarkerClassifier.IsUserAssembly(MarkerClassifier.AssemblyOf(n.Name)))
                _userScriptSelf += n.SelfMs;

            if (string.Equals(n.Name, ProfilerStats.GcAllocMarker, StringComparison.Ordinal) && n.GcBytes > 0)
            {
                GcBytesPerFrame[_frame] += n.GcBytes;
                var parentName = n.Parent;
                if (parentName != null)
                {
                    var parent = GetOrCreate(parentName, n.Kind);
                    if (!parent.Touched) { parent.Touched = true; _touched.Add(parent); }
                    parent.SelfGcBytes += n.GcBytes;
                    parent.SelfGcCount += Math.Max(1, n.Calls);
                    parent.CurGc += n.GcBytes;
                }
            }
        }

        public void EndFrame()
        {
            if (!_inFrame) return;
            Dictionary<string, double[]> perFrame = null;
            if (_trackPerFrame) PerFrame.TryGetValue(_frame, out perFrame);
            foreach (var row in _touched)
            {
                if (row.CurSelf > 0 || row.CurTotal > 0 || row.CurGc > 0) row.FramesPresent++;
                if (row.CurSelf > row.SelfMax) row.SelfMax = row.CurSelf;
                if (row.CurTotal > row.TotalMax) { row.TotalMax = row.CurTotal; row.TotalMaxFrame = _frame; }
                if (perFrame != null) perFrame[row.Name] = new[] { row.CurSelf, row.CurTotal };
                row.CurSelf = row.CurTotal = 0;
                row.CurGc = 0;
                row.Touched = false;
            }
            _touched.Clear();
            _inFrame = false;
        }

        private MarkerRow GetOrCreate(string name, MarkerKind kind)
        {
            if (!_rows.TryGetValue(name, out var row))
            {
                row = new MarkerRow { Name = name, Kind = kind };
                _rows[name] = row;
            }
            return row;
        }

        public MarkerRow Get(string name) => name != null && _rows.TryGetValue(name, out var r) ? r : null;

        public static double SortKey(MarkerRow r, MarkerSort sort)
        {
            switch (sort)
            {
                case MarkerSort.Total: return r.TotalSum;
                case MarkerSort.GcAlloc: return r.SelfGcBytes;
                case MarkerSort.Calls: return r.Calls;
                default: return r.SelfSum;
            }
        }

        /// <summary>Rows ranked by <paramref name="sort"/> (descending, ties by name). Thread-root pseudo items are the caller's job to exclude.</summary>
        public List<MarkerRow> Rank(MarkerSort sort, int limit, Func<MarkerRow, bool> filter = null)
        {
            IEnumerable<MarkerRow> rows = _rows.Values;
            if (filter != null) rows = rows.Where(filter);
            if (sort == MarkerSort.GcAlloc) rows = rows.Where(r => r.SelfGcBytes > 0);
            return rows
                .OrderByDescending(r => SortKey(r, sort))
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .Take(Math.Max(1, limit))
                .ToList();
        }

        /// <summary>Average self ms per frame by kind (script / engine / editor).</summary>
        public Dictionary<string, object> KindSplit()
        {
            var frames = Math.Max(1, FrameCount);
            var total = _kindSelf.Sum();
            var d = new Dictionary<string, object>();
            foreach (MarkerKind k in Enum.GetValues(typeof(MarkerKind)))
            {
                var avg = _kindSelf[(int)k] / frames;
                d[MarkerClassifier.KindName(k)] = new Dictionary<string, object>
                {
                    { "selfMsPerFrame", ProfilerStats.Round(avg) },
                    { "pctOfSampledSelf", ProfilerStats.Round(total > 0 ? _kindSelf[(int)k] / total * 100.0 : 0, 1) }
                };
            }
            // Project code (assembly-tagged markers such as "Assembly-CSharp.dll!::Foo.Update()") within "script".
            if (_userScriptSelf > 0 && d["script"] is Dictionary<string, object> script)
                script["userCodeSelfMsPerFrame"] = ProfilerStats.Round(_userScriptSelf / frames);
            return d;
        }

        public Dictionary<string, object> RowToDict(MarkerRow r, MarkerSort sort)
        {
            var frames = Math.Max(1, FrameCount);
            var avgFrameMs = FrameCount > 0 ? FrameMsSum / FrameCount : 0;
            var selfAvg = r.SelfSum / frames;
            var totalAvg = r.TotalSum / frames;
            var d = new Dictionary<string, object>
            {
                { "name", r.Name },
                { "kind", MarkerClassifier.KindName(r.Kind) },
                { "selfMs", ProfilerStats.Round(selfAvg) },
                { "selfMsMax", ProfilerStats.Round(r.SelfMax) },
                { "totalMs", ProfilerStats.Round(totalAvg) },
                { "totalMsMax", ProfilerStats.Round(r.TotalMax) },
                { "pctOfFrame", ProfilerStats.Round(avgFrameMs > 0 ? (sort == MarkerSort.Total ? totalAvg : selfAvg) / avgFrameMs * 100.0 : 0, 1) },
                { "callsPerFrame", ProfilerStats.Round((double)r.Calls / frames, 2) },
                { "frames", r.FramesPresent }
            };
            if (r.SelfGcBytes > 0)
            {
                d["gcBytesPerFrame"] = (long)Math.Round((double)r.SelfGcBytes / frames);
                d["gcAllocsPerFrame"] = ProfilerStats.Round((double)r.SelfGcCount / frames, 2);
            }
            if (r.TotalMaxFrame >= 0) d["worstFrame"] = r.TotalMaxFrame;
            var parent = r.DominantParent;
            if (parent != null) d["calledFrom"] = parent;
            var assembly = MarkerClassifier.AssemblyOf(r.Name);
            if (assembly != null)
            {
                d["assembly"] = assembly;
                d["userCode"] = MarkerClassifier.IsUserAssembly(assembly);
            }
            if (r.Threads.Count > 1) d["threads"] = r.Threads.OrderBy(t => t, StringComparer.Ordinal).Cast<object>().ToList();
            return d;
        }

        /// <summary>Range-level frame-time stats.</summary>
        public Dictionary<string, object> FrameStats()
        {
            var s = ProfilerStats.Summarize(Frames.Select(f => f.Value));
            var d = s.ToDict();
            d.Remove("count");
            d["frames"] = FrameCount;
            if (FrameCount > 0)
            {
                d["from"] = Frames.Min(f => f.Key);
                d["to"] = Frames.Max(f => f.Key);
            }
            var gcFrames = GcBytesPerFrame.Values.ToList();
            if (gcFrames.Count > 0)
            {
                d["gcBytesPerFrame"] = (long)Math.Round(gcFrames.Average());
                d["gcBytesMaxFrame"] = gcFrames.Max();
            }
            return d;
        }
    }

    /// <summary>Everything about one marker: per-frame series, callers, callees, call paths.</summary>
    internal sealed class MarkerFocus
    {
        public readonly string Target;
        private int _frame;
        private bool _inFrame;
        private double _curTotal, _curSelf;
        private long _curCalls, _curGc;

        public readonly List<double[]> Series = new List<double[]>(); // [frame, totalMs, selfMs, calls, gcBytes]
        public readonly Dictionary<string, double[]> Callers = new Dictionary<string, double[]>(StringComparer.Ordinal);   // name → [totalMs, occurrences]
        public readonly Dictionary<string, double[]> Callees = new Dictionary<string, double[]>(StringComparer.Ordinal);   // name → [totalMs, calls]
        public readonly Dictionary<string, double[]> Paths = new Dictionary<string, double[]>(StringComparer.Ordinal);     // path → [totalMs, occurrences]
        public readonly HashSet<string> Threads = new HashSet<string>(StringComparer.Ordinal);
        public MarkerKind Kind;
        public int Occurrences;

        public MarkerFocus(string target) { Target = target; }

        public void BeginFrame(int frame)
        {
            if (_inFrame) EndFrame();
            _frame = frame;
            _inFrame = true;
            _curTotal = _curSelf = 0;
            _curCalls = _curGc = 0;
        }

        public void Add(ProfilerNode n)
        {
            if (!_inFrame) throw new InvalidOperationException("BeginFrame must be called before Add.");
            if (string.Equals(n.Name, Target, StringComparison.Ordinal))
            {
                Occurrences++;
                Kind = n.Kind;
                if (!string.IsNullOrEmpty(n.Thread)) Threads.Add(n.Thread);
                _curSelf += n.SelfMs;
                _curCalls += Math.Max(0, n.Calls);
                if (!n.HasAncestorNamed(Target))
                {
                    _curTotal += n.TotalMs;
                    _curGc += n.GcBytes;
                }
                Bump(Callers, n.Parent ?? "(thread root)", n.TotalMs, 1);
                Bump(Paths, PathOf(n.Ancestors, Target), n.TotalMs, 1);
            }
            else if (string.Equals(n.Parent, Target, StringComparison.Ordinal))
            {
                Bump(Callees, n.Name, n.TotalMs, Math.Max(0, n.Calls));
            }
        }

        public void EndFrame()
        {
            if (!_inFrame) return;
            Series.Add(new double[] { _frame, _curTotal, _curSelf, _curCalls, _curGc });
            _inFrame = false;
        }

        public bool Found => Occurrences > 0;

        private static void Bump(Dictionary<string, double[]> d, string key, double ms, double count)
        {
            if (!d.TryGetValue(key, out var v)) { v = new double[2]; d[key] = v; }
            v[0] += ms;
            v[1] += count;
        }

        /// <summary>"A > B > C > Target", keeping at most the last 6 ancestors.</summary>
        public static string PathOf(IReadOnlyList<string> ancestors, string leaf, int keep = 6)
        {
            var parts = new List<string>();
            if (ancestors != null)
            {
                var start = Math.Max(0, ancestors.Count - keep);
                if (start > 0) parts.Add("…");
                for (var i = start; i < ancestors.Count; i++) parts.Add(ancestors[i]);
            }
            parts.Add(leaf);
            return string.Join(" > ", parts);
        }

        /// <summary>
        /// Frames where the marker's total time spiked, worst first. Robust to
        /// short captures (a mean+2σ rule can never fire on 3 samples): above
        /// max(1.5 × median, median + 3 × scaled MAD, median + 0.05 ms).
        /// </summary>
        public List<double[]> SpikeFrames(int limit)
        {
            var totals = Series.Select(s => s[1]).ToList();
            var threshold = ProfilerStats.RobustSpikeThreshold(totals);
            return Series.Where(s => s[1] > threshold && s[1] > 0)
                .OrderByDescending(s => s[1]).ThenBy(s => s[0])
                .Take(Math.Max(1, limit)).ToList();
        }

        public static List<object> Ranked(Dictionary<string, double[]> d, int frames, int limit, string countLabel)
        {
            var n = Math.Max(1, frames);
            return d.OrderByDescending(kv => kv.Value[0]).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(Math.Max(1, limit))
                .Select(kv => (object)new Dictionary<string, object>
                {
                    { "name", kv.Key },
                    { "totalMsPerFrame", ProfilerStats.Round(kv.Value[0] / n) },
                    { countLabel, ProfilerStats.Round(kv.Value[1] / n, 2) }
                }).ToList();
        }
    }

    /// <summary>GC.Alloc attribution: who allocated, how much, how often.</summary>
    internal sealed class GcAggregator
    {
        private sealed class Site
        {
            public string Caller;
            public string Path;
            public MarkerKind Kind;
            public long Bytes;
            public long Count;
            public HashSet<int> Frames = new HashSet<int>();
            public long MaxFrameBytes;
            public long CurFrameBytes;
        }

        private readonly Dictionary<string, Site> _sites = new Dictionary<string, Site>(StringComparer.Ordinal);
        private readonly Dictionary<string, MarkerKind> _kinds = new Dictionary<string, MarkerKind>(StringComparer.Ordinal);
        private readonly List<Site> _touched = new List<Site>();
        private int _frame;
        private bool _inFrame;
        private long _curFrameBytes;
        public readonly List<KeyValuePair<int, long>> BytesPerFrame = new List<KeyValuePair<int, long>>();

        public void BeginFrame(int frame)
        {
            if (_inFrame) EndFrame();
            _frame = frame;
            _inFrame = true;
            _curFrameBytes = 0;
        }

        public void Add(ProfilerNode n)
        {
            if (!_inFrame) throw new InvalidOperationException("BeginFrame must be called before Add.");
            if (!string.Equals(n.Name, ProfilerStats.GcAllocMarker, StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(n.Name)) _kinds[n.Name] = n.Kind;
                return;
            }
            if (n.GcBytes <= 0) return;
            var caller = n.Parent ?? "(thread root)";
            var path = MarkerFocus.PathOf(TrimLast(n.Ancestors), caller, 5);
            if (!_sites.TryGetValue(path, out var site))
            {
                site = new Site { Caller = caller, Path = path, Kind = _kinds.TryGetValue(caller, out var k) ? k : MarkerKind.Engine };
                _sites[path] = site;
            }
            site.Bytes += n.GcBytes;
            site.Count += Math.Max(1, n.Calls);
            site.Frames.Add(_frame);
            if (site.CurFrameBytes == 0) _touched.Add(site);
            site.CurFrameBytes += n.GcBytes;
            _curFrameBytes += n.GcBytes;
        }

        private static IReadOnlyList<string> TrimLast(IReadOnlyList<string> ancestors)
        {
            if (ancestors == null || ancestors.Count == 0) return ancestors;
            var l = new List<string>(ancestors.Count - 1);
            for (var i = 0; i < ancestors.Count - 1; i++) l.Add(ancestors[i]);
            return l;
        }

        public void EndFrame()
        {
            if (!_inFrame) return;
            foreach (var s in _touched)
            {
                if (s.CurFrameBytes > s.MaxFrameBytes) s.MaxFrameBytes = s.CurFrameBytes;
                s.CurFrameBytes = 0;
            }
            _touched.Clear();
            BytesPerFrame.Add(new KeyValuePair<int, long>(_frame, _curFrameBytes));
            _inFrame = false;
        }

        public long TotalBytes => _sites.Values.Sum(s => s.Bytes);
        public long TotalCount => _sites.Values.Sum(s => s.Count);

        public Dictionary<string, object> Result(int limit)
        {
            var frames = Math.Max(1, BytesPerFrame.Count);
            var perFrame = ProfilerStats.Summarize(BytesPerFrame.Select(kv => (double)kv.Value));
            var sites = _sites.Values.OrderByDescending(s => s.Bytes).ThenBy(s => s.Path, StringComparer.Ordinal).Take(Math.Max(1, limit))
                .Select(s => (object)new Dictionary<string, object>
                {
                    { "caller", s.Caller },
                    { "kind", MarkerClassifier.KindName(s.Kind) },
                    { "path", s.Path },
                    { "bytesPerFrame", (long)Math.Round((double)s.Bytes / frames) },
                    { "allocsPerFrame", ProfilerStats.Round((double)s.Count / frames, 2) },
                    { "maxFrameBytes", s.MaxFrameBytes },
                    { "frames", s.Frames.Count },
                    { "pctOfGc", ProfilerStats.Round(TotalBytes > 0 ? (double)s.Bytes / TotalBytes * 100.0 : 0, 1) }
                }).ToList();
            var byCaller = _sites.Values.GroupBy(s => s.Caller, StringComparer.Ordinal)
                .Select(g => new { Caller = g.Key, Kind = g.First().Kind, Bytes = g.Sum(s => s.Bytes), Count = g.Sum(s => s.Count) })
                .OrderByDescending(x => x.Bytes).ThenBy(x => x.Caller, StringComparer.Ordinal).Take(Math.Max(1, limit))
                .Select(x => (object)new Dictionary<string, object>
                {
                    { "caller", x.Caller },
                    { "kind", MarkerClassifier.KindName(x.Kind) },
                    { "bytesPerFrame", (long)Math.Round((double)x.Bytes / frames) },
                    { "allocsPerFrame", ProfilerStats.Round((double)x.Count / frames, 2) }
                }).ToList();
            return new Dictionary<string, object>
            {
                { "totalBytes", TotalBytes },
                { "totalAllocs", TotalCount },
                { "bytesPerFrame", new Dictionary<string, object>
                    {
                        { "avg", (long)Math.Round(perFrame.Avg) },
                        { "p95", (long)Math.Round(perFrame.P95) },
                        { "max", (long)Math.Round(perFrame.Max) }
                    }
                },
                { "framesWithAllocs", BytesPerFrame.Count(kv => kv.Value > 0) },
                { "frames", BytesPerFrame.Count },
                { "byCaller", byCaller },
                { "sites", sites }
            };
        }
    }

    internal sealed class SpikeResult
    {
        public string Mode;
        public double Threshold;
        public double Median;
        public double Avg;
        public List<KeyValuePair<int, double>> Spikes = new List<KeyValuePair<int, double>>();
        public int Above;
    }

    internal static class SpikeDetector
    {
        /// <summary>
        /// Frames at or above the threshold, worst first. thresholdMs wins;
        /// otherwise the given percentile (default 95) of the frame times.
        /// A flat capture (every frame equal) yields no spikes.
        /// </summary>
        public static SpikeResult Detect(IList<KeyValuePair<int, double>> frames, double? thresholdMs, double? percentile, int limit)
        {
            var r = new SpikeResult();
            if (frames == null || frames.Count == 0) { r.Mode = thresholdMs.HasValue ? "thresholdMs" : "percentile"; return r; }
            var sorted = frames.Select(f => f.Value).OrderBy(v => v).ToList();
            r.Median = ProfilerStats.Percentile(sorted, 50);
            r.Avg = sorted.Average();
            if (thresholdMs.HasValue)
            {
                r.Mode = "thresholdMs";
                r.Threshold = thresholdMs.Value;
            }
            else
            {
                r.Mode = "percentile";
                r.Threshold = ProfilerStats.Percentile(sorted, percentile ?? 95);
            }
            var flat = sorted[sorted.Count - 1] - sorted[0] < 1e-9;
            var hits = frames.Where(f => f.Value >= r.Threshold && !(flat && !thresholdMs.HasValue)).ToList();
            r.Above = hits.Count;
            r.Spikes = hits.OrderByDescending(f => f.Value).ThenBy(f => f.Key).Take(Math.Max(1, limit)).ToList();
            return r;
        }

        /// <summary>
        /// What made a spike frame expensive: markers ranked by how far their
        /// self time in that frame exceeds their per-frame average over the
        /// range (excess), each with its in-frame self/total time.
        /// </summary>
        public static List<object> Contributors(Dictionary<string, double[]> frameMarkers, Func<string, double> baselineSelfAvg, Func<string, string> kindOf, int limit, Func<string, string> calledFrom = null)
        {
            if (frameMarkers == null) return new List<object>();
            return frameMarkers
                .Select(kv => new { Name = kv.Key, Self = kv.Value[0], Total = kv.Value[1], Excess = kv.Value[0] - baselineSelfAvg(kv.Key) })
                .Where(x => x.Self > 0)
                .OrderByDescending(x => x.Excess).ThenByDescending(x => x.Self).ThenBy(x => x.Name, StringComparer.Ordinal)
                .Take(Math.Max(1, limit))
                .Select(x =>
                {
                    var d = new Dictionary<string, object>
                    {
                        { "name", x.Name },
                        { "kind", kindOf(x.Name) },
                        { "selfMs", ProfilerStats.Round(x.Self) },
                        { "totalMs", ProfilerStats.Round(x.Total) },
                        { "excessMs", ProfilerStats.Round(x.Excess) }
                    };
                    var parent = calledFrom?.Invoke(x.Name);
                    if (parent != null) d["calledFrom"] = parent;
                    return (object)d;
                }).ToList();
        }
    }

    /// <summary>Live-counter sample statistics with unit-aware display values.</summary>
    internal static class CounterMath
    {
        /// <summary>Unit token from ProfilerMarkerDataUnit's name.</summary>
        public static string UnitToken(string unitTypeName)
        {
            switch ((unitTypeName ?? "").ToLowerInvariant())
            {
                case "timenanoseconds": return "ns";
                case "bytes": return "bytes";
                case "count": return "count";
                case "percent": return "percent";
                case "frequencyhz": return "hz";
                default: return string.IsNullOrEmpty(unitTypeName) ? "undefined" : unitTypeName.ToLowerInvariant();
            }
        }

        /// <summary>Raw samples → summary in display units (ns → ms, bytes → MB kept alongside bytes).</summary>
        public static Dictionary<string, object> Summarize(IList<double> raw, string unitToken)
        {
            var scale = 1.0;
            var display = unitToken;
            if (unitToken == "ns") { scale = 1e-6; display = "ms"; }
            var values = (raw ?? new List<double>()).Select(v => v * scale).ToList();
            var s = ProfilerStats.Summarize(values);
            var digits = display == "ms" ? 3 : display == "count" ? 1 : 2;
            var d = new Dictionary<string, object>
            {
                { "unit", display },
                { "samples", s.Count },
                { "avg", ProfilerStats.Round(s.Avg, digits) },
                { "min", ProfilerStats.Round(s.Min, digits) },
                { "max", ProfilerStats.Round(s.Max, digits) },
                { "p95", ProfilerStats.Round(s.P95, digits) },
                { "last", values.Count > 0 ? ProfilerStats.Round(values[values.Count - 1], digits) : 0 }
            };
            if (unitToken == "bytes")
            {
                d["avgMB"] = ProfilerStats.Round(ProfilerStats.BytesToMB(s.Avg), 2);
                d["maxMB"] = ProfilerStats.Round(ProfilerStats.BytesToMB(s.Max), 2);
            }
            return d;
        }
    }

    /// <summary>Pure argument parsing for the profiler tools.</summary>
    internal static class ProfilerArgs
    {
        public const int DefaultMaxAnalyzeFrames = 300;
        public const int HardMaxAnalyzeFrames = 2000;

        public static bool TryParseSort(string s, out MarkerSort sort)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "":
                case "self": sort = MarkerSort.Self; return true;
                case "total": sort = MarkerSort.Total; return true;
                case "gc":
                case "gcalloc":
                case "gc_alloc": sort = MarkerSort.GcAlloc; return true;
                case "calls": sort = MarkerSort.Calls; return true;
                default: sort = MarkerSort.Self; return false;
            }
        }

        /// <summary>
        /// Resolve the analysed frame range against the captured [first, last].
        /// from &lt; 0 means "the last |from| frames". Defaults: the newest
        /// <paramref name="maxSpan"/> frames of the preferred range (session or
        /// whole capture). Ranges wider than maxSpan keep their newest end.
        /// </summary>
        public static bool TryResolveRange(int? from, int? to, int first, int last, int maxSpan,
            out int resolvedFrom, out int resolvedTo, out string error, out bool clamped)
        {
            resolvedFrom = resolvedTo = -1;
            clamped = false;
            error = null;
            if (first < 0 || last < 0 || last < first)
            {
                error = "No profiler frames are captured.";
                return false;
            }
            maxSpan = Math.Max(1, Math.Min(HardMaxAnalyzeFrames, maxSpan));

            int f, t;
            if (from.HasValue && from.Value < 0)
            {
                t = to ?? last;
                f = t + from.Value + 1;
            }
            else
            {
                t = to ?? (from.HasValue ? Math.Min(last, from.Value + maxSpan - 1) : last);
                f = from ?? (t - maxSpan + 1);
            }

            if (f > t)
            {
                error = $"'from' ({f}) is after 'to' ({t}).";
                return false;
            }
            if (t < first || f > last)
            {
                error = $"Frames {f}..{t} are outside the captured range {first}..{last}.";
                return false;
            }
            if (f < first) { f = first; if (from.HasValue) clamped = true; }
            if (t > last) { t = last; clamped = true; }
            if (t - f + 1 > maxSpan)
            {
                f = t - maxSpan + 1;
                clamped = true;
            }
            resolvedFrom = f;
            resolvedTo = t;
            return true;
        }

        /// <summary>Thread selector: "main" (default), "render", "all", or a thread name (case-insensitive; "Group/Name" or a unique substring).</summary>
        public static string NormalizeThread(string s)
        {
            var t = (s ?? "").Trim();
            if (t.Length == 0) return "main";
            var lower = t.ToLowerInvariant();
            if (lower == "main" || lower == "main thread") return "main";
            if (lower == "render" || lower == "render thread") return "render";
            if (lower == "all" || lower == "*") return "all";
            return t;
        }

        /// <summary>Does a thread (index/name/group) match the normalized selector?</summary>
        public static bool ThreadMatches(string selector, int threadIndex, string threadName, string groupName)
        {
            switch (selector)
            {
                case "main": return threadIndex == 0;
                case "render": return string.Equals(threadName, "Render Thread", StringComparison.OrdinalIgnoreCase);
                case "all": return true;
            }
            if (string.Equals(threadName, selector, StringComparison.OrdinalIgnoreCase)) return true;
            var full = string.IsNullOrEmpty(groupName) ? threadName : groupName + "/" + threadName;
            if (string.Equals(full, selector, StringComparison.OrdinalIgnoreCase)) return true;
            return threadName != null && threadName.IndexOf(selector, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Parses an optional nullable number argument (null when absent or not numeric).</summary>
        public static double? OptDouble(Dictionary<string, object> args, string key)
        {
            if (args == null || !args.TryGetValue(key, out var v) || v == null) return null;
            if (v is double d) return d;
            if (v is long l) return l;
            if (v is int i) return i;
            if (v is float f) return f;
            if (double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
            return null;
        }

        public static int? OptInt(Dictionary<string, object> args, string key)
        {
            var d = OptDouble(args, key);
            return d.HasValue ? (int?)(int)Math.Round(d.Value) : null;
        }

        /// <summary>Reads a string-or-array argument as a list of non-empty strings.</summary>
        public static List<string> StringList(Dictionary<string, object> args, string key)
        {
            var result = new List<string>();
            if (args == null || !args.TryGetValue(key, out var v) || v == null) return result;
            if (v is IEnumerable<object> list)
            {
                foreach (var o in list)
                    if (o != null && o.ToString().Trim().Length > 0) result.Add(o.ToString().Trim());
            }
            else
            {
                foreach (var part in v.ToString().Split(','))
                    if (part.Trim().Length > 0) result.Add(part.Trim());
            }
            return result;
        }
    }
}

#endif
