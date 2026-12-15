// ProfilerAnalysisTools — analyze_profiler: ranked, compact answers over the
// frames the Profiler captured (manage_profiler start, or a loaded .data):
// top_markers, marker drill-down, spikes, GC allocation callers and a
// one-frame summary. Read-only; the math lives in ProfilerAnalysis.cs.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEngine;

namespace UnityMCP
{
    internal static class ProfilerAnalysisTools
    {
        [MCPTool("analyze_profiler", Description = "Analyze recorded Profiler frames.", Details = "Analyse captured Profiler frames (record with manage_profiler start, or load a .data): top_markers (ranked by self/total/gcAlloc/calls with avg+max ms per frame, % of frame, script (project code) vs engine (Unity + packages, e.g. URP passes) vs editor split), marker {name} (per-frame stats, spike frames, callers, callees, call paths), spikes (worst frames by thresholdMs or percentile + the markers that made each one slow), gc (GC.Alloc callers by bytes per frame), frame_summary {frame} (CPU main/render ms, GPU ms when the capture recorded GPU samples (start modules incl. GPU), batches, SetPass, triangles, vertices, GC alloc, memory, busiest threads). Defaults: the last manage_profiler session's frames (newest 300), main thread; from/to/thread narrow it.", ReadOnly = true, Tags = new[] { "observability/performance" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "top_markers", "marker", "spikes", "gc", "frame_summary", "compare" }, Description = "compare: compare main-thread CPU captures by median/p95 frame time, mean marker self time changes, and recorded settings.")]
        [MCPParam("baseline", Description = "compare: first project-relative CPU snapshot (.json from save_comparison or unity_profile_player) or native .data/.raw capture.")]
        [MCPParam("candidate", Description = "compare: second capture, same formats as baseline. Native files require an idle Profiler with empty history. JSON comparisons preserve existing history.")]
        [MCPParam("from", Type = "number", Description = "First frame index (inclusive). Negative = the last |from| frames (e.g. -60). Default: the newest maxFrames frames of the last recording session, else of the whole capture.")]
        [MCPParam("to", Type = "number", Description = "Last frame index (inclusive; default newest).")]
        [MCPParam("thread", Description = "main (default) | render | all | a thread name or unique substring ('Job.Worker 0', 'Loading.AsyncRead').")]
        [MCPParam("sort", EnumValues = new[] { "self", "total", "gcAlloc", "calls" }, Description = "top_markers: ranking metric (default self).")]
        [MCPParam("kind", EnumValues = new[] { "all", "script", "engine", "editor" }, Description = "top_markers: only markers of this kind (default all). script = MonoBehaviour/user ProfilerMarkers.")]
        [MCPParam("limit", Type = "number", Description = "Rows per list (default 15; spikes: 5 frames; max 100).")]
        [MCPParam("name", Description = "marker: marker name, e.g. 'Spinner.Update() [Invoke]' (exact, case-insensitive, or a unique substring).")]
        [MCPParam("thresholdMs", Type = "number", Description = "spikes: frames at or above this CPU frame time (ms). Default: the percentile rule.")]
        [MCPParam("percentile", Type = "number", Description = "spikes: frames at or above this percentile of frame time (default 95).")]
        [MCPParam("frame", Type = "number", Description = "frame_summary: frame index (default the newest frame of the range).")]
        [MCPParam("includeEditor", Type = "boolean", Description = "Count the EditorLoop subtree in Play-mode captures (default false: game cost only). Edit-mode (profileEditor) captures always include it.")]
        [MCPParam("maxFrames", Type = "number", Description = "Analyse at most this many frames (default 300, max 2000); wider ranges keep their newest end.")]
        internal static object AnalyzeProfiler(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            var problems = ValidateArgs(action, args);
            if (problems.Count > 0) return ToolError.InvalidArgs(string.Join(" ", problems));
#if UNITY_2022_3_OR_NEWER
            if (ProfilerComparison.Importing && action != "compare")
                return ToolError.Make("PROFILER_BUSY", "Reading a native capture for comparison.", "Wait for the comparison to finish.", true);
            switch (action)
            {
                case "top_markers": return TopMarkers(args);
                case "marker": return Marker(args);
                case "spikes": return Spikes(args);
                case "gc": return Gc(args);
                case "frame_summary": return FrameSummary(args);
                case "compare": return ProfilerComparison.Compare(args);
                default: return ToolError.InvalidArgs($"Unknown action: {action}");
            }
#else
            return ToolError.NotSupported($"analyze_profiler needs Unity 2022.3 or newer (this editor: {Application.unityVersion}).");
#endif
        }

        /// <summary>Pure per-action argument checks (unit-tested).</summary>
        internal static List<string> ValidateArgs(string action, Dictionary<string, object> args)
        {
            var problems = new List<string>();
            if (action == "compare" && args.Keys.Any(k => new[] { "from", "to", "thread", "kind", "includeEditor", "sort", "frame", "percentile", "thresholdMs", "name" }.Contains(k)))
                problems.Add("compare accepts baseline, candidate, limit and maxFrames (newest frames of native captures).");
            var limit = ProfilerArgs.OptInt(args, "limit");
            if (limit.HasValue && (limit.Value < 1 || limit.Value > 100)) problems.Add($"'limit' must be between 1 and 100 (got {limit.Value}).");
            var maxFrames = ProfilerArgs.OptInt(args, "maxFrames");
            if (maxFrames.HasValue && (maxFrames.Value < 1 || maxFrames.Value > ProfilerArgs.HardMaxAnalyzeFrames))
                problems.Add($"'maxFrames' must be between 1 and {ProfilerArgs.HardMaxAnalyzeFrames} (got {maxFrames.Value}).");
            var from = ProfilerArgs.OptInt(args, "from");
            var to = ProfilerArgs.OptInt(args, "to");
            if (to.HasValue && to.Value < 0) problems.Add("'to' must be a frame index >= 0.");
            if (from.HasValue && to.HasValue && from.Value >= 0 && from.Value > to.Value) problems.Add($"'from' ({from.Value}) is after 'to' ({to.Value}).");
            if (action == "marker" && string.IsNullOrWhiteSpace(ToolRegistry.GetString(args, "name")))
                problems.Add("'name' is required for action 'marker' (top_markers lists candidates).");
            if (action == "spikes")
            {
                var t = ProfilerArgs.OptDouble(args, "thresholdMs");
                if (t.HasValue && t.Value <= 0) problems.Add("'thresholdMs' must be > 0.");
                var p = ProfilerArgs.OptDouble(args, "percentile");
                if (p.HasValue && (p.Value <= 0 || p.Value >= 100)) problems.Add("'percentile' must be between 0 and 100 (exclusive).");
            }
            var sort = ToolRegistry.GetString(args, "sort");
            if (sort.Length > 0 && !ProfilerArgs.TryParseSort(sort, out _)) problems.Add($"'sort' must be self, total, gcAlloc or calls (got '{sort}').");
            if (action == "frame_summary")
            {
                var f = ProfilerArgs.OptInt(args, "frame");
                if (f.HasValue && f.Value < 0) problems.Add("'frame' must be a frame index >= 0.");
            }
            return problems;
        }

#if UNITY_2022_3_OR_NEWER
        private sealed class RangeInfo
        {
            public int From, To;
            public string Source;
            public bool Clamped;
            public string Thread;
            public bool IncludeEditor;
            public int Visited;
            public int Missing;
            public int SkippedEditorLoop;
            public HashSet<string> ThreadsSeen = new HashSet<string>(StringComparer.Ordinal);

            public Dictionary<string, object> ToDict()
            {
                var d = new Dictionary<string, object>
                {
                    { "from", From },
                    { "to", To },
                    { "frames", Visited },
                    { "source", Source },
                    { "thread", Thread }
                };
                if (Clamped) d["clamped"] = true;
                if (Missing > 0) d["framesUnavailable"] = Missing;
                if (SkippedEditorLoop > 0) d["editorLoopExcluded"] = true;
                if (Thread != "main" && ThreadsSeen.Count > 0) d["threads"] = ThreadsSeen.OrderBy(t => t, StringComparer.Ordinal).Take(20).Cast<object>().ToList();
                return d;
            }
        }

        internal static object ExportSnapshot(Dictionary<string, object> args)
        {
            var problems = ValidateArgs("snapshot", args);
            if (problems.Count > 0) return ToolError.InvalidArgs(string.Join(" ", problems));
            var error = ResolveRange(args, out var range);
            return error != null ? (object)error : ProfilerComparison.Snapshot(args, range.From, range.To);
        }

        private static Dictionary<string, object> NoData() => ToolError.Make(ProfilerTools.NoDataCode,
            "No profiler frames are captured.",
            "Record first: manage_profiler {action:'start', wait:true, maxFrames:120} while playing (or profileEditor:true), or manage_profiler load {path}.", false);

        private static Dictionary<string, object> ResolveRange(Dictionary<string, object> args, out RangeInfo r)
        {
            r = null;
            if (!ProfilerFrameData.HasFrames) return NoData();
            ProfilerSession.PreferredRange(out var first, out var last, out var source);
            var from = ProfilerArgs.OptInt(args, "from");
            var to = ProfilerArgs.OptInt(args, "to");
            if ((from.HasValue && from.Value >= 0) || to.HasValue)
            {
                first = UnityEditorInternal.ProfilerDriver.firstFrameIndex;
                last = UnityEditorInternal.ProfilerDriver.lastFrameIndex;
                source = "explicit";
            }
            var maxSpan = ProfilerArgs.OptInt(args, "maxFrames") ?? ProfilerArgs.DefaultMaxAnalyzeFrames;
            if (!ProfilerArgs.TryResolveRange(from, to, first, last, maxSpan, out var f, out var t, out var error, out var clamped))
                return ToolError.InvalidArgs(error, null,
                    $"Captured frames: {UnityEditorInternal.ProfilerDriver.firstFrameIndex}..{UnityEditorInternal.ProfilerDriver.lastFrameIndex} (manage_profiler status).");
            r = new RangeInfo
            {
                From = f,
                To = t,
                Source = source,
                Clamped = clamped,
                Thread = ProfilerArgs.NormalizeThread(ToolRegistry.GetString(args, "thread")),
                IncludeEditor = ToolRegistry.GetBool(args, "includeEditor")
            };
            return null;
        }

        /// <summary>Walks every frame of the range: begin(frame, frameMs) → sink(node)… → end().</summary>
        private static void WalkRange(RangeInfo r, Action<int, double> begin, Action<ProfilerNode> sink, Action end)
        {
            var total = r.To - r.From + 1;
            for (var f = r.From; f <= r.To; f++)
            {
                var ms = ProfilerFrameData.MainFrameMs(f);
                if (ms < 0) { r.Missing++; continue; }
                begin(f, ms);
                foreach (var thread in ProfilerFrameData.SelectThreads(f, r.Thread))
                {
                    if (ProfilerFrameData.Walk(f, thread, r.IncludeEditor, sink, out var skipped))
                    {
                        r.ThreadsSeen.Add(thread.Display);
                        if (skipped) r.SkippedEditorLoop++;
                    }
                }
                end();
                r.Visited++;
                if ((f - r.From) % 25 == 0)
                    McpProgress.Report("analyze_profiler", $"frame {f - r.From + 1}/{total}", f - r.From + 1, total);
            }
        }

        private static Dictionary<string, object> ThreadNotFound(RangeInfo r)
        {
            var threads = ProfilerFrameData.Threads(r.To).Select(t => t.Display).Distinct().Take(40).Cast<object>().ToList();
            return ToolError.Make(ToolErrorCodes.ObjectNotFound, $"No thread matching '{r.Thread}' in frames {r.From}..{r.To}.",
                "Use main, render, all, or one of the listed thread names.", false,
                new Dictionary<string, object> { { "availableThreads", threads } });
        }

        private static Func<MarkerRow, bool> KindFilter(string kind)
        {
            switch ((kind ?? "all").ToLowerInvariant())
            {
                case "script": return r => r.Kind == MarkerKind.Script;
                case "engine": return r => r.Kind == MarkerKind.Engine;
                case "editor": return r => r.Kind == MarkerKind.Editor;
                default: return null;
            }
        }

        // ─── top_markers ───────────────────────────────────────────

        private static object TopMarkers(Dictionary<string, object> args)
        {
            var err = ResolveRange(args, out var r);
            if (err != null) return err;
            ProfilerArgs.TryParseSort(ToolRegistry.GetString(args, "sort"), out var sort);
            var limit = ProfilerArgs.OptInt(args, "limit") ?? 15;
            var agg = new MarkerAggregator();
            WalkRange(r, agg.BeginFrame, agg.Add, agg.EndFrame);
            if (r.Visited == 0) return ToolError.Make(ProfilerTools.NoDataCode, $"Frames {r.From}..{r.To} are not available.", "Check manage_profiler status for the captured range.", false);
            if (r.ThreadsSeen.Count == 0) return ThreadNotFound(r);

            var kind = ToolRegistry.GetString(args, "kind", "all");
            var rows = agg.Rank(sort, limit, KindFilter(kind));
            var d = new Dictionary<string, object>
            {
                { "range", r.ToDict() },
                { "sort", SortName(sort) },
                { "frameMs", agg.FrameStats() },
                { "split", agg.KindSplit() },
                { "markers", rows.Select(x => (object)agg.RowToDict(x, sort)).ToList() }
            };
            if (kind != "all") d["kind"] = kind;
            var topScript = agg.Rank(MarkerSort.Self, 1, KindFilter("script")).FirstOrDefault();
            if (topScript != null && topScript.SelfSum > 0)
                d["next"] = $"analyze_profiler {{action:'marker', name:'{topScript.Name}'}} drills into the costliest script marker; {{action:'spikes'}} explains the worst frames.";
            return d;
        }

        private static string SortName(MarkerSort s) => s == MarkerSort.GcAlloc ? "gcAlloc" : s.ToString().ToLowerInvariant();

        // ─── marker ────────────────────────────────────────────────

        private static object Marker(Dictionary<string, object> args)
        {
            var err = ResolveRange(args, out var r);
            if (err != null) return err;
            var query = ToolRegistry.GetString(args, "name").Trim();
            var limit = ProfilerArgs.OptInt(args, "limit") ?? 10;

            var focus = new MarkerFocus(query);
            var agg = new MarkerAggregator();
            WalkRange(r,
                (f, ms) => { focus.BeginFrame(f); agg.BeginFrame(f, ms); },
                n => { focus.Add(n); agg.Add(n); },
                () => { focus.EndFrame(); agg.EndFrame(); });
            if (r.Visited == 0) return ToolError.Make(ProfilerTools.NoDataCode, $"Frames {r.From}..{r.To} are not available.", null, false);
            if (r.ThreadsSeen.Count == 0) return ThreadNotFound(r);

            string resolvedFrom = null;
            if (!focus.Found)
            {
                var names = agg.Rows.Select(x => x.Name).ToList();
                var match = names.Where(n => string.Equals(n, query, StringComparison.OrdinalIgnoreCase)).ToList();
                if (match.Count != 1) match = names.Where(n => n.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (match.Count != 1)
                {
                    var candidates = agg.Rows
                        .Where(x => match.Count == 0 || match.Contains(x.Name))
                        .OrderByDescending(x => x.SelfSum).Take(10).Select(x => (object)x.Name).ToList();
                    var closest = StringSuggest.Closest(query, names, Math.Max(3, query.Length / 3));
                    var extra = new Dictionary<string, object> { { "candidates", candidates }, { "range", r.ToDict() } };
                    if (closest != null) extra["didYouMean"] = closest;
                    return ToolError.Make(ToolErrorCodes.ObjectNotFound,
                        match.Count > 1 ? $"'{query}' matches {match.Count} markers; pass the exact name." : $"Marker '{query}' not found in frames {r.From}..{r.To} ({r.Thread} thread).",
                        match.Count > 1 ? "Pick one of the candidates." : "top_markers lists the markers present; try thread:'all' if it runs on a worker thread.",
                        false, extra);
                }
                resolvedFrom = query;
                focus = new MarkerFocus(match[0]);
                var again = new RangeInfo { From = r.From, To = r.To, Source = r.Source, Clamped = r.Clamped, Thread = r.Thread, IncludeEditor = r.IncludeEditor };
                WalkRange(again, (f, ms) => focus.BeginFrame(f), focus.Add, focus.EndFrame);
            }

            var frames = focus.Series.Count;
            var totals = ProfilerStats.Summarize(focus.Series.Select(s => s[1]));
            var selfs = ProfilerStats.Summarize(focus.Series.Select(s => s[2]));
            var avgFrameMs = agg.FrameCount > 0 ? agg.FrameMsSum / agg.FrameCount : 0;
            var d = new Dictionary<string, object>
            {
                { "name", focus.Target },
                { "kind", MarkerClassifier.KindName(focus.Kind) },
                { "range", r.ToDict() },
                { "framesPresent", focus.Series.Count(s => s[1] > 0 || s[2] > 0) },
                { "totalMs", totals.ToDict() },
                { "selfMs", selfs.ToDict() },
                { "pctOfFrame", ProfilerStats.Round(avgFrameMs > 0 ? totals.Avg / avgFrameMs * 100.0 : 0, 1) },
                { "callsPerFrame", ProfilerStats.Round(frames > 0 ? focus.Series.Sum(s => s[3]) / frames : 0, 2) },
                { "gcBytesPerFrame", (long)Math.Round(frames > 0 ? focus.Series.Sum(s => s[4]) / frames : 0) },
                { "spikeFrames", focus.SpikeFrames(5).Select(s => (object)new Dictionary<string, object>
                    {
                        { "frame", (int)s[0] },
                        { "totalMs", ProfilerStats.Round(s[1]) },
                        { "selfMs", ProfilerStats.Round(s[2]) },
                        { "calls", (int)s[3] }
                    }).ToList()
                },
                { "callers", MarkerFocus.Ranked(focus.Callers, frames, limit, "occurrencesPerFrame") },
                { "callees", MarkerFocus.Ranked(focus.Callees, frames, limit, "callsPerFrame") },
                { "paths", MarkerFocus.Ranked(focus.Paths, frames, Math.Min(limit, 5), "occurrencesPerFrame") }
            };
            if (resolvedFrom != null) d["resolvedFrom"] = resolvedFrom;
            if (focus.Threads.Count > 1) d["threads"] = focus.Threads.OrderBy(t => t, StringComparer.Ordinal).Cast<object>().ToList();
            return d;
        }

        // ─── spikes ────────────────────────────────────────────────

        private static object Spikes(Dictionary<string, object> args)
        {
            var err = ResolveRange(args, out var r);
            if (err != null) return err;
            var limit = ProfilerArgs.OptInt(args, "limit") ?? 5;
            var agg = new MarkerAggregator(trackPerFrame: true);
            WalkRange(r, agg.BeginFrame, agg.Add, agg.EndFrame);
            if (r.Visited == 0) return ToolError.Make(ProfilerTools.NoDataCode, $"Frames {r.From}..{r.To} are not available.", null, false);
            if (r.ThreadsSeen.Count == 0) return ThreadNotFound(r);

            var det = SpikeDetector.Detect(agg.Frames, ProfilerArgs.OptDouble(args, "thresholdMs"), ProfilerArgs.OptDouble(args, "percentile"), limit);
            var frames = Math.Max(1, agg.FrameCount);
            double Baseline(string name) { var row = agg.Get(name); return row == null ? 0 : row.SelfSum / frames; }
            string KindOf(string name) { var row = agg.Get(name); return row == null ? "engine" : MarkerClassifier.KindName(row.Kind); }

            var recurring = new Dictionary<string, int>(StringComparer.Ordinal);
            var spikes = new List<object>();
            foreach (var s in det.Spikes)
            {
                agg.PerFrame.TryGetValue(s.Key, out var markers);
                var contributors = SpikeDetector.Contributors(markers, Baseline, KindOf, 5, n => agg.Get(n)?.DominantParent);
                if (contributors.Count > 0 && contributors[0] is Dictionary<string, object> top)
                {
                    var n = (string)top["name"];
                    recurring[n] = recurring.TryGetValue(n, out var c) ? c + 1 : 1;
                }
                var spike = new Dictionary<string, object>
                {
                    { "frame", s.Key },
                    { "frameMs", ProfilerStats.Round(s.Value) },
                    { "overMedianMs", ProfilerStats.Round(s.Value - det.Median) },
                    { "contributors", contributors }
                };
                if (agg.GcBytesPerFrame.TryGetValue(s.Key, out var gc) && gc > 0) spike["gcBytes"] = gc;
                spikes.Add(spike);
            }

            var frameStats = agg.FrameStats();
            var d = new Dictionary<string, object>
            {
                { "range", r.ToDict() },
                { "mode", det.Mode },
                { "thresholdMs", ProfilerStats.Round(det.Threshold) },
                { "frameMs", frameStats },
                { "framesAtOrAbove", det.Above },
                { "spikes", spikes }
            };
            var rec = recurring.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => (object)new Dictionary<string, object> { { "name", kv.Key }, { "spikes", kv.Value } }).ToList();
            if (rec.Count > 0) d["recurringTopContributors"] = rec;
            if (det.Above == 0)
                d["note"] = det.Mode == "thresholdMs"
                    ? $"No frame reached {ProfilerStats.Round(det.Threshold)} ms."
                    : "Frame times are flat — no spikes in this range.";
            return d;
        }

        // ─── gc ────────────────────────────────────────────────────

        private static object Gc(Dictionary<string, object> args)
        {
            var err = ResolveRange(args, out var r);
            if (err != null) return err;
            var limit = ProfilerArgs.OptInt(args, "limit") ?? 15;
            var gc = new GcAggregator();
            WalkRange(r, (f, ms) => gc.BeginFrame(f), gc.Add, gc.EndFrame);
            if (r.Visited == 0) return ToolError.Make(ProfilerTools.NoDataCode, $"Frames {r.From}..{r.To} are not available.", null, false);
            if (r.ThreadsSeen.Count == 0) return ThreadNotFound(r);
            var d = gc.Result(limit);
            d["range"] = r.ToDict();
            if (gc.TotalBytes == 0)
                d["note"] = r.Thread == "main"
                    ? "No GC.Alloc samples on the main thread in this range. Try thread:'all' for job/worker allocations."
                    : "No GC.Alloc samples in this range.";
            else
                d["hint"] = "Callers are the profiler markers directly above GC.Alloc. Without deep profiling a MonoBehaviour's allocations show under its 'Type.Update() [Invoke]' marker; wrap suspect code in ProfilerMarker scopes (or record with deep:true) to pin the exact method.";
            return d;
        }

        // ─── frame_summary ─────────────────────────────────────────

        private static object FrameSummary(Dictionary<string, object> args)
        {
            if (!ProfilerFrameData.HasFrames) return NoData();
            var firstCaptured = UnityEditorInternal.ProfilerDriver.firstFrameIndex;
            var lastCaptured = UnityEditorInternal.ProfilerDriver.lastFrameIndex;
            ProfilerSession.PreferredRange(out _, out var preferredLast, out _);
            var frame = ProfilerArgs.OptInt(args, "frame") ?? preferredLast;
            if (frame < firstCaptured || frame > lastCaptured)
                return ToolError.InvalidArgs($"Frame {frame} is outside the captured range {firstCaptured}..{lastCaptured}.");
            var mainMs = ProfilerFrameData.MainFrameMs(frame);
            if (mainMs < 0) return ToolError.Make(ProfilerTools.NoDataCode, $"Frame {frame} is not available.", null, false);

            var threads = ProfilerFrameData.Threads(frame);
            var busy = new List<KeyValuePair<string, double>>();
            double? renderMs = null;
            foreach (var t in threads)
            {
                var ms = ProfilerFrameData.ThreadBusyMs(frame, t.Index);
                if (ms < 0) continue;
                busy.Add(new KeyValuePair<string, double>(t.Display, ms));
                if (renderMs == null && string.Equals(t.Name, "Render Thread", StringComparison.OrdinalIgnoreCase)) renderMs = ms;
            }

            var r = new RangeInfo { From = frame, To = frame, Source = "frame", Thread = "main", IncludeEditor = ToolRegistry.GetBool(args, "includeEditor") };
            var agg = new MarkerAggregator();
            WalkRange(r, agg.BeginFrame, agg.Add, agg.EndFrame);

            var cpu = new Dictionary<string, object>
            {
                { "mainThreadMs", ProfilerStats.Round(mainMs) },
                { "fps", ProfilerStats.Round(mainMs > 0 ? 1000.0 / mainMs : 0, 1) }
            };
            if (renderMs.HasValue) cpu["renderThreadBusyMs"] = ProfilerStats.Round(renderMs.Value);
            var gpu = ProfilerFrameData.GpuFrameMs(frame, out var gpuNote);
            if (gpu.HasValue) cpu["gpuMs"] = ProfilerStats.Round(gpu.Value);

            var counters = ProfilerFrameData.FrameCounters(frame, out var missing);
            var d = new Dictionary<string, object>
            {
                { "frame", frame },
                { "cpu", cpu },
                { "counters", counters },
                { "gcAllocBytes", agg.GcBytesPerFrame.TryGetValue(frame, out var gcb) ? gcb : 0 },
                { "split", agg.KindSplit() },
                { "topSelf", agg.Rank(MarkerSort.Self, ProfilerArgs.OptInt(args, "limit") ?? 8).Select(x => (object)agg.RowToDict(x, MarkerSort.Self)).ToList() },
                { "busiestThreads", busy.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).Take(8).Select(kv => (object)new Dictionary<string, object>
                    { { "thread", kv.Key }, { "busyMs", ProfilerStats.Round(kv.Value) } }).ToList()
                },
                { "threadCount", threads.Count }
            };
            if (!gpu.HasValue) d["gpuNote"] = gpuNote ?? ProfilerSessionRules.GpuHowTo;
            if (missing.Count > 0) d["missingCounters"] = missing;
            return d;
        }
#endif
    }
}

#endif
