// McpProgress — progress that rides the `working` heartbeat frames.
//
// Two sources, explicit first:
//   1. McpProgress.Report(...) from tool code (batch op i/n, tests, builds,
//      or an agent's own run_command loop) — tagged with the current request
//      id so a report never shows up on a different call's heartbeat.
//   2. An ambient mirror of UnityEditor.Progress (2020.1+): the most recently
//      updated running item (imports, bakes, builds that report through it).
// Both are lock-free snapshots readable from the relay thread while the main
// thread is busy. EditorUtility.DisplayProgressBar has no public hook and is
// deliberately not chased.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Threading;

using UnityEditor;

namespace UnityMCP
{
    public static class McpProgress
    {
        internal sealed class Snapshot
        {
            public readonly long Sequence = Interlocked.Increment(ref s_ReportSequence);
            public string RequestId;
            public string Title;
            public string Info;
            public double? Current;
            public double? Total;
            public double? Pct;
            public int UpdatedTick;
            public DateTime UpdatedAtUtc;
            public string Source;
        }

        /// <summary>An explicit report is considered live for this long after its last update.</summary>
        private const int ExplicitFreshMs = 30_000;
        private const int AmbientFreshMs = 5_000;

        private static long s_ReportSequence;
        private static volatile Snapshot s_Explicit;
        private static volatile Snapshot s_Ambient;
        private static bool s_Hooked;

        /// <summary>
        /// Report progress for the tool call currently executing (any thread).
        /// <paramref name="pct"/> is 0–1; when omitted it is derived from
        /// current/total when both are given.
        /// </summary>
        public static void Report(string title, string info = null, double? current = null, double? total = null, double? pct = null) =>
            ReportFor(McpCancellation.CurrentRequestId, title, info, current, total, pct);

        /// <summary>
        /// Report progress for <paramref name="requestId"/> explicitly: for
        /// callbacks that run outside the call's async flow (Test Framework
        /// callbacks run from its own update loop), where
        /// McpCancellation.CurrentRequestId is null. Progress credited to its
        /// call is what keeps a long-running call from reading as a stall.
        /// </summary>
        internal static void ReportFor(string requestId, string title, string info = null, double? current = null, double? total = null, double? pct = null)
        {
            if (pct == null && current.HasValue && total.HasValue && total.Value > 0)
                pct = Math.Max(0, Math.Min(1, current.Value / total.Value));
            var snapshot = new Snapshot
            {
                RequestId = requestId,
                Title = Bound(title, 160) ?? "",
                Info = Bound(info, 512),
                Current = current,
                Total = total,
                Pct = pct,
                UpdatedTick = Environment.TickCount,
                UpdatedAtUtc = DateTime.UtcNow,
                Source = "tool"
            };
            s_Explicit = snapshot;
            JobRegistry.RecordProgress(snapshot);
        }

        // A phase boundary is useful in job status even when the command cannot
        // estimate a percentage. It is not an explicit project heartbeat.
        internal static void ReportJobPhase(string title) => ReportJobPhase(McpCancellation.CurrentRequestId, title);

        internal static void ReportJobPhase(string requestId, string title)
        {
            if (requestId == null) return;
            JobRegistry.RecordProgress(new Snapshot
            {
                RequestId = requestId, Title = Bound(title, 160), Source = "tool", UpdatedAtUtc = DateTime.UtcNow
            });
        }

        private static string Bound(string text, int limit) => text != null && text.Length > limit ? text.Substring(0, limit) : text;

        /// <summary>Clear the explicit report (called when a call finishes).</summary>
        internal static void ClearFor(string requestId)
        {
            var e = s_Explicit;
            if (e != null && (requestId == null || e.RequestId == requestId)) s_Explicit = null;
        }

        /// <summary>Hook the UnityEditor.Progress mirror (main thread, idempotent).</summary>
        internal static void HookAmbient()
        {
            if (s_Hooked) return;
            s_Hooked = true;
            try
            {
                Progress.updated -= OnProgressItems;
                Progress.updated += OnProgressItems;
                Progress.added -= OnProgressItems;
                Progress.added += OnProgressItems;
                Progress.removed -= OnProgressItems;
                Progress.removed += OnProgressItems;
            }
            catch { /* Progress API unavailable — ambient source stays empty */ }
        }

        private static void OnProgressItems(Progress.Item[] items)
        {
            try
            {
                Progress.Item best = null;
                foreach (var item in items)
                {
                    if (item == null || !item.running) continue;
                    if (best == null || item.updateTime > best.updateTime) best = item;
                }
                if (best == null)
                {
                    // Nothing running among the changed items; keep the previous
                    // snapshot only if it is still running.
                    var previous = s_Ambient;
                    if (previous != null && Environment.TickCount - previous.UpdatedTick > AmbientFreshMs) s_Ambient = null;
                    return;
                }
                s_Ambient = new Snapshot
                {
                    Title = best.name ?? "",
                    Info = best.description,
                    Pct = best.progress >= 0 ? Math.Max(0, Math.Min(1, (double)best.progress)) : (double?)null,
                    Current = best.currentStep > 0 ? best.currentStep : (double?)null,
                    Total = best.totalSteps > 0 ? best.totalSteps : (double?)null,
                    UpdatedTick = Environment.TickCount,
                    Source = "editor"
                };
            }
            catch { }
        }

        /// <summary>
        /// Milliseconds since <paramref name="requestId"/>'s own explicit
        /// McpProgress.Report (-1 when it has none): proof the call's code ran
        /// on the main thread that recently (any thread).
        /// </summary>
        internal static long ExplicitAgeMs(string requestId)
        {
            var e = s_Explicit;
            if (e == null || requestId == null || e.RequestId != requestId) return -1;
            return unchecked(Environment.TickCount - e.UpdatedTick);
        }

        /// <summary>
        /// The progress to attach to a heartbeat for <paramref name="requestId"/>,
        /// or null when nothing fresh is known (any thread).
        /// </summary>
        internal static Dictionary<string, object> Describe(string requestId)
        {
            var e = s_Explicit;
            if (e != null && (e.RequestId == null || e.RequestId == requestId) && Environment.TickCount - e.UpdatedTick < ExplicitFreshMs)
                return ToDict(e);
            var a = s_Ambient;
            if (a != null && Environment.TickCount - a.UpdatedTick < AmbientFreshMs)
                return ToDict(a);
            return null;
        }

        internal static Dictionary<string, object> DescribeJob(Snapshot report, DateTime nowUtc)
        {
            if (report == null) return new Dictionary<string, object> { { "status", "unknown" } };
            var progress = ToDict(report);
            progress["status"] = (nowUtc - report.UpdatedAtUtc).TotalMilliseconds >= ExplicitFreshMs ? "stale" : "current";
            progress["lastProgressAt"] = report.UpdatedAtUtc.ToString("o");
            return progress;
        }

        private static Dictionary<string, object> ToDict(Snapshot s)
        {
            var d = new Dictionary<string, object>
            {
                { "title", s.Title },
                { "source", s.Source }
            };
            if (!string.IsNullOrEmpty(s.Info)) d["info"] = s.Info;
            if (s.Current.HasValue) d["current"] = s.Current.Value;
            if (s.Total.HasValue) d["total"] = s.Total.Value;
            if (s.Pct.HasValue) d["pct"] = s.Pct.Value;
            return d;
        }
    }
}

#endif
