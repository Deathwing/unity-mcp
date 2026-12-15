// ExecutionLedger — remembers, across a domain reload, that a mutating tool
// call already STARTED executing.
//
// The replay cache (CommandReplayCache) covers calls that completed: their
// response is replayed when the TS bridge re-sends the request after a
// reconnect. It cannot cover a call that was still running when the domain
// reloaded — typically a script edit awaiting the compile it caused. The
// re-sent request then found no cached response and ran the tool again:
// edit_script deletions answered "oldString not found" for an edit that had
// landed, insertions whose newString still contains oldString were applied
// twice, and apply_text_edits deleted the next lines too.
//
// The record is written synchronously on the main thread right before the
// tool runs (SessionState survives the reload). When a re-send finds it, the
// tool either resumes (tools declaring ResumesAfterReload / ResumableActions
// read ExecutionLedger.Resumed and verify instead of re-applying) or the call
// is refused with INTERRUPTED and never executed a second time.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

using UnityEditor;

namespace UnityMCP
{
    internal static class ExecutionLedger
    {
        internal const string KeyPrefix = "UnityMCP.Exec.";
        internal const string IndexKey = "UnityMCP.Exec.Index";
        private const int MaxEntries = 32;

        internal sealed class Record
        {
            public DateTime StartedUtc;
            public bool Finished;
            public string Tool = "";
            public string Signature = "";
            /// <summary>Tool-owned resume data (e.g. pre/post-edit hashes), set via <see cref="Annotate"/>.</summary>
            public string Note = "";
        }

        /// <summary>Storage seam (SessionState in production; a dictionary in tests).</summary>
        internal static Func<string, string> Get = key => SessionState.GetString(key, null);
        internal static Action<string, string> Set = (key, value) => SessionState.SetString(key, value);
        internal static Action<string> Erase = key => SessionState.EraseString(key);

        // The record of the call being resumed on this logical flow (null for a
        // first execution). AsyncLocal so async tools still see it after awaits.
        private static readonly AsyncLocal<Record> s_Resumed = new AsyncLocal<Record>();
        private static readonly AsyncLocal<string> s_RequestId = new AsyncLocal<string>();

        /// <summary>Non-null while a tool runs as the re-send of a call that already started before a domain reload.</summary>
        public static Record Resumed => s_Resumed.Value;

        public static string Encode(Record r) =>
            r.StartedUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + (r.Finished ? "1" : "0") + "|" +
            r.Tool + "|" + r.Signature + "|" + (r.Note ?? "");

        public static bool TryDecode(string raw, out Record r)
        {
            r = null;
            if (string.IsNullOrEmpty(raw)) return false;
            // Note is last and may itself contain '|'.
            var parts = raw.Split(new[] { '|' }, 5);
            if (parts.Length != 5) return false;
            if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)) return false;
            r = new Record
            {
                StartedUtc = new DateTime(ticks, DateTimeKind.Utc),
                Finished = parts[1] == "1",
                Tool = parts[2],
                Signature = parts[3],
                Note = parts[4]
            };
            return true;
        }

        /// <summary>The record for a request id, or null. Main thread only.</summary>
        public static Record TryGet(string requestId)
        {
            if (string.IsNullOrEmpty(requestId)) return null;
            try { return TryDecode(Get(KeyPrefix + requestId), out var r) ? r : null; }
            catch { return null; }
        }

        /// <summary>The request ids that have a record, oldest first. Main thread only.</summary>
        public static List<string> RecordedIds()
        {
            try { return (Get(IndexKey) ?? "").Split(new[] { '\u0001' }, StringSplitOptions.RemoveEmptyEntries).ToList(); }
            catch { return new List<string>(); }
        }

        /// <summary>Records that <paramref name="requestId"/> starts executing now. Main thread only.</summary>
        public static void Begin(string requestId, string tool, string signature, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(requestId)) return;
            try
            {
                Set(KeyPrefix + requestId, Encode(new Record { StartedUtc = nowUtc, Tool = tool ?? "", Signature = signature ?? "" }));
                Erase(KeyPrefix + requestId + AttachmentSuffix);
                var index = (Get(IndexKey) ?? "").Split(new[] { '\u0001' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                index.Remove(requestId);
                index.Add(requestId);
                while (index.Count > MaxEntries)
                {
                    Erase(KeyPrefix + index[0]);
                    Erase(KeyPrefix + index[0] + AttachmentSuffix);
                    index.RemoveAt(0);
                }
                Set(IndexKey, string.Join("\u0001", index));
            }
            catch { /* SessionState unavailable: no interruption protection */ }
        }

        /// <summary>Marks the call as having produced its result (its response may still be lost to a reload). Main thread only.</summary>
        public static void MarkFinished(string requestId) => Update(requestId, r => r.Finished = true);

        /// <summary>A detached strict check is about to yield before its handler runs.
        /// An absent record lets an adopted job recheck in the new domain. Put the
        /// ordinary record back immediately before the first invocation.</summary>
        internal static Action DeferInvocation()
        {
            string id = s_RequestId.Value;
            var record = TryGet(id);
            if (record == null || Resumed != null || record.Finished)
                throw new InvalidOperationException("Could not identify the uninvoked strict request in the execution ledger.");
            Erase(KeyPrefix + id);
            return () =>
            {
                // Other requests can have pruned the index while verification yielded.
                Begin(id, record.Tool, record.Signature, record.StartedUtc);
                var restored = TryGet(id);
                if (restored == null || restored.Signature != record.Signature)
                    throw new InvalidOperationException("Could not record the strict request before invocation.");
            };
        }

        /// <summary>
        /// Stores tool-owned resume data for the CURRENT call (no-op outside a
        /// tracked call). Must run on the main thread BEFORE the change it
        /// describes, so a reload right after the change still finds it.
        /// </summary>
        public static void Annotate(string note)
        {
            var id = s_RequestId.Value;
            if (string.IsNullOrEmpty(id)) return;
            Update(id, r => r.Note = note ?? "");
        }

        internal const string AttachmentSuffix = ".data";

        /// <summary>
        /// Stores resume data too large for <see cref="Annotate"/> (e.g. an
        /// import's preflight plan) for the CURRENT call; no-op outside a
        /// tracked call. It is pruned together with the call's record, so a
        /// second reload still finds it. Main thread only, written BEFORE the
        /// change it describes.
        /// </summary>
        public static void Attach(string data)
        {
            var id = s_RequestId.Value;
            if (string.IsNullOrEmpty(id)) return;
            try { Set(KeyPrefix + id + AttachmentSuffix, data ?? ""); }
            catch { /* best effort */ }
        }

        /// <summary>The CURRENT call's <see cref="Attach"/> data, or null. Main thread only.</summary>
        public static string Attachment()
        {
            var id = s_RequestId.Value;
            if (string.IsNullOrEmpty(id)) return null;
            try { var v = Get(KeyPrefix + id + AttachmentSuffix); return string.IsNullOrEmpty(v) ? null : v; }
            catch { return null; }
        }

        private static void Update(string requestId, Action<Record> change)
        {
            if (string.IsNullOrEmpty(requestId)) return;
            try
            {
                if (!TryDecode(Get(KeyPrefix + requestId), out var r)) return;
                change(r);
                Set(KeyPrefix + requestId, Encode(r));
            }
            catch { /* best effort */ }
        }

        /// <summary>
        /// Enter the ledger context of a tracked call: <paramref name="resumed"/>
        /// is the record found for a re-send (null for a first execution).
        /// </summary>
        internal static IDisposable Enter(string requestId, Record resumed)
        {
            var previousId = s_RequestId.Value;
            var previousResumed = s_Resumed.Value;
            s_RequestId.Value = requestId;
            s_Resumed.Value = resumed;
            return new Scope(previousId, previousResumed);
        }

        private sealed class Scope : IDisposable
        {
            private readonly string _id;
            private readonly Record _resumed;
            private bool _disposed;
            public Scope(string id, Record resumed) { _id = id; _resumed = resumed; }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                s_RequestId.Value = _id;
                s_Resumed.Value = _resumed;
            }
        }

        /// <summary>Note helpers: "key=value;key=value" with values free of ';' and '='.</summary>
        public static string FormatNote(IDictionary<string, string> values) =>
            string.Join(";", values.Select(kv => kv.Key + "=" + (kv.Value ?? "")));

        public static Dictionary<string, string> ParseNote(string note)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(note)) return d;
            foreach (var pair in note.Split(';'))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0) d[pair.Substring(0, eq)] = pair.Substring(eq + 1);
            }
            return d;
        }

        /// <summary>The answer for a re-sent call whose tool cannot resume: it is NOT run again.</summary>
        public static Dictionary<string, object> Interrupted(string tool, Record prior, DateTime nowUtc)
        {
            var ago = Math.Max(0, (nowUtc - prior.StartedUtc).TotalSeconds).ToString("0.#", CultureInfo.InvariantCulture);
            var message = prior.Finished
                ? $"'{tool}' already ran ({ago}s ago) but its response was lost to a domain reload. It was NOT run again, because repeating a change can apply it twice."
                : $"'{tool}' started {ago}s ago but a domain reload interrupted it before it answered, so it may have partly or fully applied. It was NOT run again, because repeating a change can apply it twice.";
            return ToolError.Make(ToolErrorCodes.Interrupted, message,
                "Check the current state (read_console, manage_editor get_state, the affected objects or files) before deciding. To run it again on purpose, send it as a new request.",
                false,
                new Dictionary<string, object>
                {
                    { "tool", tool },
                    { "startedUtc", prior.StartedUtc.ToString("o", CultureInfo.InvariantCulture) },
                    { "finished", prior.Finished }
                });
        }
    }
}

#endif
