// CancelMarkers — a cancel outlives the domain reload that cuts its call off.
//
// unity_cancel / unity_job cancel on an EXECUTING call only signal its
// cooperative token, and that token dies with the domain. The TS bridge
// re-sends a plain awaited call after the reload (no detach, so no JobRegistry
// record remembers the cancel), and a tool that resumes (execute_menu_item's
// wait, read-only tools) carried on as if never canceled: a canceled menu wait
// ran to its timeout. A QUEUED call whose "canceled" answer died with the
// socket was likewise re-sent and run.
//
// The cancel path records a marker per request id BEFORE it answers, in a
// status file: StatusFileStore writes from any thread and survives the reload
// (wiped with Temp/ at editor launch). SessionState would need a hop to the
// main thread, which a play-mode transition holds exactly when such a cancel
// lands, and the reload drops that queue. RunGuarded consults the marker
// before a re-sent call runs or resumes (Decide) and answers CANCELED instead.
// A re-send canceled again while queued in the new domain never ran there, but
// may have run in the old one: DecideQueued says so (operationAlreadyInvoked)
// instead of "did NOT run". The replay cache is consulted before RunGuarded,
// so a call that already finished keeps its real answer. Bounded and expiring.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace UnityMCP
{
    internal static class CancelMarkers
    {
        internal sealed class Marker
        {
            public string RequestId = "";
            public string Tool = "";
            /// <summary>The call's request signature: a different call reusing the id is not affected.</summary>
            public string Signature = "";
            /// <summary>The cancel reached it while it executed (cancel_requested); false = it was still queued and never ran.</summary>
            public bool WasExecuting;
            public DateTime CanceledUtc;
        }

        internal const string FileName = "cancel-markers";
        internal const int MaxEntries = 64;
        internal static readonly TimeSpan Retention = TimeSpan.FromHours(1);

        private static readonly object s_Lock = new object();
        // Loaded from the file on first use in each domain, authoritative afterwards.
        private static Dictionary<string, Marker> s_Markers;

        /// <summary>Remembers that a cancel reached <paramref name="requestId"/>. Any thread; call it before the cancel is answered.</summary>
        public static void Record(string requestId, string tool, string signature, bool wasExecuting, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(requestId)) return;
            lock (s_Lock)
            {
                var markers = Load(nowUtc);
                // A repeated cancel never makes a call that ran look as if it never did.
                var executed = wasExecuting || (markers.TryGetValue(requestId, out var earlier) && earlier.WasExecuting);
                markers[requestId] = new Marker { RequestId = requestId, Tool = tool ?? "", Signature = signature ?? "", WasExecuting = executed, CanceledUtc = nowUtc };
                foreach (var stale in markers.Values.Where(m => nowUtc - m.CanceledUtc > Retention).Select(m => m.RequestId).ToList())
                    markers.Remove(stale);
                foreach (var oldest in markers.Values.OrderBy(m => m.CanceledUtc).Take(Math.Max(0, markers.Count - MaxEntries)).Select(m => m.RequestId).ToList())
                    markers.Remove(oldest);
                Save(markers);
            }
        }

        /// <summary>The marker for <paramref name="requestId"/>, or null. Any thread.</summary>
        public static Marker TryGet(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return null;
            lock (s_Lock) return Load(DateTime.UtcNow).TryGetValue(requestId, out var marker) ? marker : null;
        }

        /// <summary>Forgets the marker once its call has been answered. Any thread.</summary>
        public static void Clear(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return;
            lock (s_Lock)
            {
                var markers = Load(DateTime.UtcNow);
                if (markers.Remove(requestId)) Save(markers);
            }
        }

        /// <summary>
        /// The answer a call gets INSTEAD of running or resuming, or null when no
        /// cancel applies (pure). A live marker for this exact call means the
        /// cancel was answered before a domain reload cut it off: it is neither
        /// resumed nor run again. <paramref name="prior"/> is its ExecutionLedger
        /// record when that matches the call (null: read-only, or never started).
        /// </summary>
        public static Dictionary<string, object> Decide(Marker marker, string tool, string signature, ExecutionLedger.Record prior, DateTime nowUtc)
        {
            if (marker == null || nowUtc - marker.CanceledUtc > Retention) return null;
            if (!string.Equals(marker.Signature, signature ?? "", StringComparison.Ordinal)) return null;
            var extra = new Dictionary<string, object>
            {
                { "canceled", true },
                { "canceledAcrossDomainReload", true },
                { "tool", tool ?? marker.Tool },
                { "canceledAt", marker.CanceledUtc.ToString("o", CultureInfo.InvariantCulture) }
            };
            if (!marker.WasExecuting && prior == null)
            {
                extra["executed"] = false;
                return ToolError.Make(ToolErrorCodes.Canceled,
                    "Canceled by client request before execution — the tool did NOT run. That cancel was answered before a domain reload, so the call re-sent after it does not run either.",
                    "Send it as a new request only if you still want it.", false, extra);
            }
            // The ledger records mutating calls right before they run.
            if (prior != null) extra["operationAlreadyInvoked"] = true;
            var message = $"Canceled by client request: the cancel reached '{tool ?? marker.Tool}' while it was executing, and a domain reload cut the call off before it stopped. The re-sent call was NOT resumed or run again." +
                          (prior != null && prior.Finished ? " It had already produced its result before the reload, but that response was lost." : "");
            return ToolError.Make(ToolErrorCodes.Canceled, message + LeftBehind(prior, extra),
                "It may have partly or fully run before the reload: check the state it changes (read_console, the affected objects or files) before sending a new call.",
                false, extra);
        }

        /// <summary>
        /// The answer for a call canceled while QUEUED in this domain (pure). The
        /// call never ran here, but a bridge re-send has the same id and signature
        /// as a send that already started before a domain reload: its
        /// ExecutionLedger record (<paramref name="prior"/>, null for read-only
        /// tools) or a marker of a cancel that reached it while executing says
        /// so. Then the answer is not "did NOT run", which invites a second run.
        /// </summary>
        public static Dictionary<string, object> DecideQueued(Marker marker, string tool, string signature, ExecutionLedger.Record prior, DateTime nowUtc)
        {
            var executedEarlier = marker != null && marker.WasExecuting && nowUtc - marker.CanceledUtc <= Retention &&
                                  string.Equals(marker.Signature, signature ?? "", StringComparison.Ordinal);
            if (prior == null && !executedEarlier)
                return new Dictionary<string, object>
                {
                    { "canceled", true },
                    { "error", "Canceled by client request before execution — the tool did NOT run." },
                    { "code", ToolErrorCodes.Canceled }
                };
            var extra = new Dictionary<string, object>
            {
                { "canceled", true },
                { "operationAlreadyInvoked", true },
                { "tool", tool ?? marker?.Tool ?? "" }
            };
            var message = $"Canceled by client request before this send of '{tool ?? marker?.Tool}' ran, but an earlier send of the same request had already started it before a domain reload, so it was NOT run again." +
                          (prior != null && prior.Finished ? " That earlier run had already produced its result, but the response was lost to the reload." : "");
            return ToolError.Make(ToolErrorCodes.Canceled, message + LeftBehind(prior, extra),
                "It may have partly or fully run before the reload: check the state it changes (read_console, the affected objects or files) before sending a new call.",
                false, extra);
        }

        /// <summary>
        /// What a call that a cancel cut off left for the user to fix, from its
        /// ledger note (refresh_assets: a script stuck at its temporary repair
        /// name). Adds the entries to <paramref name="extra"/>; returns the warning text.
        /// </summary>
        private static string LeftBehind(ExecutionLedger.Record prior, Dictionary<string, object> extra)
        {
            var stuck = AssetRefresh.LeftBehindRepairs(prior);
            if (stuck.Count == 0) return "";
            extra["leftAtTemporaryName"] = stuck.Cast<object>().ToList();
            return " " + string.Join(" ", stuck.Select(AssetRefresh.LeftAtWarning).Where(w => w != null));
        }

        private static Dictionary<string, Marker> Load(DateTime nowUtc)
        {
            if (s_Markers != null) return s_Markers;
            s_Markers = new Dictionary<string, Marker>(StringComparer.Ordinal);
            var stored = StatusFileStore.Read(FileName);
            if (stored == null || !(stored.TryGetValue("markers", out var raw) && raw is List<object> list)) return s_Markers;
            foreach (var item in list)
            {
                if (!(item is Dictionary<string, object> d) || !(d.TryGetValue("requestId", out var i) && i is string id) || string.IsNullOrEmpty(id)) continue;
                if (!(d.TryGetValue("canceledAt", out var c) && c is string at) ||
                    !DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var canceledAt)) continue;
                canceledAt = canceledAt.ToUniversalTime();
                if (nowUtc - canceledAt > Retention) continue;
                s_Markers[id] = new Marker
                {
                    RequestId = id,
                    Tool = d.TryGetValue("tool", out var t) ? t as string ?? "" : "",
                    Signature = d.TryGetValue("signature", out var s) ? s as string ?? "" : "",
                    WasExecuting = d.TryGetValue("executing", out var e) && e is bool eb && eb,
                    CanceledUtc = canceledAt
                };
            }
            return s_Markers;
        }

        private static void Save(Dictionary<string, Marker> markers)
        {
            if (markers.Count == 0)
            {
                StatusFileStore.Delete(FileName);
                return;
            }
            var list = markers.Values.OrderBy(m => m.CanceledUtc).Select(m => (object)new Dictionary<string, object>
            {
                { "requestId", m.RequestId },
                { "tool", m.Tool },
                { "signature", m.Signature },
                { "executing", m.WasExecuting },
                { "canceledAt", m.CanceledUtc.ToString("o", CultureInfo.InvariantCulture) }
            }).ToList();
            StatusFileStore.Write(FileName, new Dictionary<string, object> { { "markers", list } });
        }

        /// <summary>Tests: forget the in-memory markers (a domain reload) — the file stays.</summary>
        internal static void ResetForTests()
        {
            lock (s_Lock) s_Markers = null;
        }
    }
}

#endif
