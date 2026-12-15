// RunCommandHistory — a bounded, session-scoped record of run_command
// invocations so an agent can list, inspect and replay earlier snippets
// (run_command action:"history" / "get" / "replay" / "clear_history").
//
// Each entry keeps the full request (code — or codePath + content hash when
// the file is too large — raw/usings/entry/args/defines/timeoutMs) plus a
// short outcome summary (success, error code/message, duration, a capped
// result preview, the first compiler errors and the native-tool hints).
// Sizes are capped per field and in total; the oldest entries are evicted
// first. run_command record:false keeps a call out of the history entirely.
//
// Persistence: one JSON blob in SessionState, written synchronously on every
// change — run_command executes on the main thread, so the write lands before
// any domain reload, and the history survives script compiles and play-mode
// entry but not an editor restart (same lifetime as the replay cache).
// The store is main-thread-only (SessionState); the load/save delegates are
// injectable so tests can round-trip without touching the real key.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

using UnityEditor;

namespace UnityMCP
{
    internal sealed class RunCommandHistoryStore
    {
        public const string DefaultKey = "UnityMCP.RunCommandHistory";
        public const int DefaultCapacity = 50;
        public const int MaxCodeChars = 64 * 1024;
        public const int MaxArgsJsonChars = 8 * 1024;
        public const int MaxPreviewChars = 1000;
        public const int MaxErrorChars = 1000;
        public const int MaxDiagnostics = 5;
        public const int MaxTotalChars = 1024 * 1024;

        private static RunCommandHistoryStore _default;

        /// <summary>The editor-wide store (SessionState key <see cref="DefaultKey"/>).</summary>
        public static RunCommandHistoryStore Default => _default ??= new RunCommandHistoryStore(DefaultKey, DefaultCapacity);

        private readonly string _key;
        private readonly int _capacity;
        private readonly int _maxTotalChars;
        private readonly Func<string, string> _load;
        private readonly Action<string, string> _save;

        // Oldest first.
        private List<Dictionary<string, object>> _entries = new List<Dictionary<string, object>>();
        private long _seq;
        private long _evictedFrom;
        private long _evictedThrough;
        private bool _loaded;

        public RunCommandHistoryStore(string key, int capacity, int maxTotalChars = MaxTotalChars,
            Func<string, string> load = null, Action<string, string> save = null)
        {
            _key = key;
            _capacity = Math.Max(1, capacity);
            _maxTotalChars = Math.Max(1024, maxTotalChars);
            _load = load ?? (k => SessionState.GetString(k, ""));
            _save = save ?? ((k, v) => SessionState.SetString(k, v));
        }

        public int Capacity => _capacity;

        public int Count
        {
            get { EnsureLoaded(); return _entries.Count; }
        }

        public Dictionary<string, object> Retention()
        {
            EnsureLoaded();
            var oldest = _entries.Count > 0 ? _entries[0] : null;
            var newest = _entries.Count > 0 ? _entries[_entries.Count - 1] : null;
            return new Dictionary<string, object>
            {
                { "maxEntries", _capacity }, { "maxSerializedChars", _maxTotalChars }, { "maxPreviewChars", MaxPreviewChars },
                { "count", _entries.Count }, { "oldestId", Str(oldest, "id") }, { "oldestUtc", Str(oldest, "ts") },
                { "newestId", Str(newest, "id") }, { "newestUtc", Str(newest, "ts") },
            };
        }

        // Called on misses only. Old-format stores have no evidence distinguishing clear from eviction.
        public string MissingReason(string id)
        {
            EnsureLoaded();
            var number = (id ?? "").Trim();
            if (number.StartsWith("rc-", StringComparison.OrdinalIgnoreCase)) number = number.Substring(3);
            if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ||
                n <= 0 || number != n.ToString(CultureInfo.InvariantCulture)) return "invalidId";
            if (n > _seq) return "neverRecordedThisSession";
            if (_evictedFrom > 0 && n >= _evictedFrom && n <= _evictedThrough) return "evicted";
            return "noLongerRetained";
        }

        /// <summary>Drops the in-memory copy so the next access re-reads persistence (domain-reload simulation for tests).</summary>
        public void Reload()
        {
            _loaded = false;
            _entries = new List<Dictionary<string, object>>();
            _seq = 0;
        }

        /// <summary>Assigns id + timestamp, stores the entry (evicting the oldest past the budgets) and persists. Returns the id.</summary>
        public string Add(Dictionary<string, object> entry)
        {
            EnsureLoaded();
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            _seq++;
            var id = "rc-" + _seq.ToString(CultureInfo.InvariantCulture);
            entry["id"] = id;
            if (!entry.ContainsKey("ts")) entry["ts"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            _entries.Add(entry);
            Trim();
            Persist();
            return id;
        }

        /// <summary>The stored entry (a shallow copy), or null. Accepts "rc-7" and "7".</summary>
        public Dictionary<string, object> Get(string id)
        {
            EnsureLoaded();
            var found = Find(id);
            return found == null ? null : new Dictionary<string, object>(found);
        }

        /// <summary>Changes a stored entry in place and persists (false when the id is unknown or evicted).</summary>
        public bool Update(string id, Action<Dictionary<string, object>> mutate)
        {
            EnsureLoaded();
            var found = Find(id);
            if (found == null || mutate == null) return false;
            mutate(found);
            Trim();
            Persist();
            return true;
        }

        /// <summary>Newest first, filtered by a case-insensitive substring (code, codePath, entry, error, id) and/or failures only.</summary>
        public List<Dictionary<string, object>> Query(int limit, string query, bool onlyFailed)
        {
            EnsureLoaded();
            if (limit <= 0) limit = 20;
            var q = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
            var result = new List<Dictionary<string, object>>();
            for (var i = _entries.Count - 1; i >= 0 && result.Count < limit; i--)
            {
                var e = _entries[i];
                if (onlyFailed && Bool(e, "success")) continue;
                if (q != null && !MatchesQuery(e, q)) continue;
                result.Add(e);
            }
            return result;
        }

        /// <summary>Ids, newest first (for not-found suggestions).</summary>
        public List<string> RecentIds(int max)
        {
            EnsureLoaded();
            var ids = new List<string>();
            for (var i = _entries.Count - 1; i >= 0 && ids.Count < max; i--)
                ids.Add(Str(_entries[i], "id"));
            return ids;
        }

        /// <summary>Removes every entry (ids keep counting up so an old id never names a new entry). Returns how many were removed.</summary>
        public int Clear()
        {
            EnsureLoaded();
            var n = _entries.Count;
            _entries.Clear();
            _evictedFrom = _evictedThrough = 0;
            Persist();
            return n;
        }

        // ─── internals ───────────────────────────────────────────

        private Dictionary<string, object> Find(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            var wanted = id.Trim();
            if (!wanted.StartsWith("rc-", StringComparison.OrdinalIgnoreCase) && long.TryParse(wanted, out _))
                wanted = "rc-" + wanted;
            foreach (var e in _entries)
                if (string.Equals(Str(e, "id"), wanted, StringComparison.OrdinalIgnoreCase)) return e;
            return null;
        }

        private static bool MatchesQuery(Dictionary<string, object> e, string q)
        {
            foreach (var key in new[] { "code", "codePath", "entry", "error", "errorCode", "id" })
            {
                var v = Str(e, key);
                if (v != null && v.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private void Trim()
        {
            while (_entries.Count > _capacity) EvictOldest();
            // Total size budget: evict oldest while the serialized blob is too
            // large, but never the entry just added.
            while (_entries.Count > 1 && Serialize().Length > _maxTotalChars) EvictOldest();
        }

        private void EvictOldest()
        {
            var id = Str(_entries[0], "id");
            if (id != null && id.StartsWith("rc-", StringComparison.Ordinal) &&
                long.TryParse(id.Substring(3), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                if (n != _evictedThrough + 1 || _evictedFrom == 0) _evictedFrom = n;
                _evictedThrough = n;
            }
            _entries.RemoveAt(0);
        }

        private string Serialize() => MiniJSON.Serialize(new Dictionary<string, object>
        {
            { "version", 1L },
            { "seq", _seq },
            { "evictedFrom", _evictedFrom }, { "evictedThrough", _evictedThrough },
            { "entries", _entries.Cast<object>().ToList() },
        });

        private void Persist()
        {
            try { _save(_key, Serialize()); }
            catch { /* best-effort: memory stays authoritative for this domain */ }
        }

        private void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            _entries = new List<Dictionary<string, object>>();
            _seq = _evictedFrom = _evictedThrough = 0;
            string json;
            try { json = _load(_key); }
            catch { json = null; }
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                if (!(MiniJSON.Deserialize(json) is Dictionary<string, object> root)) return;
                if (root.TryGetValue("seq", out var seqRaw) && seqRaw != null)
                    long.TryParse(Convert.ToString(seqRaw, CultureInfo.InvariantCulture), out _seq);
                long.TryParse(Str(root, "evictedFrom"), out _evictedFrom);
                long.TryParse(Str(root, "evictedThrough"), out _evictedThrough);
                if (root.TryGetValue("entries", out var listRaw) && listRaw is List<object> list)
                    foreach (var item in list)
                        if (item is Dictionary<string, object> d) _entries.Add(d);
            }
            catch
            {
                _entries.Clear();
            }
            // Never hand out an id twice even when the blob lost its seq.
            foreach (var e in _entries)
            {
                var id = Str(e, "id");
                if (id != null && id.StartsWith("rc-", StringComparison.Ordinal) &&
                    long.TryParse(id.Substring(3), out var n) && n > _seq) _seq = n;
            }
        }

        internal static string Str(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

        internal static bool Bool(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v is bool b && b;
    }

    /// <summary>Pure helpers that shape history entries (unit-tested).</summary>
    internal static class RunCommandHistory
    {
        /// <summary>The request half of an entry, capped. <paramref name="args"/> may be null.</summary>
        internal static Dictionary<string, object> BuildRequest(
            string code, string codePath, bool raw, List<string> usings, string entry,
            List<object> args, List<string> defines, bool useProjectDefines, int timeoutMs, bool dryRun, string replayOf)
        {
            code = code ?? "";
            var e = new Dictionary<string, object>
            {
                { "mode", raw ? "raw" : "snippet" },
                { "codeHash", Hash(code) },
                { "codeLength", (long)code.Length },
            };
            if (code.Length <= RunCommandHistoryStore.MaxCodeChars)
            {
                e["code"] = code;
            }
            else
            {
                e["code"] = code.Substring(0, RunCommandHistoryStore.MaxCodeChars);
                e["codeTruncated"] = true;
            }
            if (!string.IsNullOrEmpty(codePath)) e["codePath"] = codePath;
            if (usings != null && usings.Count > 0) e["usings"] = usings.Cast<object>().ToList();
            if (!string.IsNullOrEmpty(entry)) e["entry"] = entry;
            if (args != null && args.Count > 0)
            {
                var json = SafeSerialize(args);
                if (json != null && json.Length <= RunCommandHistoryStore.MaxArgsJsonChars)
                    e["args"] = MiniJSON.Deserialize(json) as List<object> ?? new List<object>();
                else
                {
                    e["argsOmitted"] = true;
                    e["argsJsonLength"] = (long)(json?.Length ?? 0);
                }
            }
            if (defines != null && defines.Count > 0) e["defines"] = defines.Cast<object>().ToList();
            if (!useProjectDefines) e["useProjectDefines"] = false;
            e["timeoutMs"] = (long)timeoutMs;
            if (dryRun) e["dryRun"] = true;
            if (!string.IsNullOrEmpty(replayOf)) e["replayOf"] = replayOf;
            return e;
        }

        /// <summary>Adds the outcome half (success, error, preview, diagnostics, hints) from a run_command response.</summary>
        internal static void ApplyOutcome(Dictionary<string, object> e, object response, long durationMs, List<string> hintKeys)
        {
            e["durationMs"] = durationMs;
            var r = response as Dictionary<string, object>;
            var success = r != null && RunCommandHistoryStore.Bool(r, "success");
            e["success"] = success;
            if (r == null) return;

            if (r.TryGetValue("compileMs", out var cms) && cms != null) e["compileMs"] = ToLong(cms);
            if (r.TryGetValue("executeMs", out var ems) && ems != null) e["executeMs"] = ToLong(ems);
            // The method that actually ran (display form); `entry` stays the requested one so replay can pass it back.
            if (r.TryGetValue("entry", out var resolved) && resolved != null) e["resolvedEntry"] = resolved.ToString();

            if (!success)
            {
                var code = RunCommandHistoryStore.Str(r, "code");
                if (code != null) e["errorCode"] = code;
                var err = RunCommandHistoryStore.Str(r, "error");
                if (err != null) e["error"] = Cap(err, RunCommandHistoryStore.MaxErrorChars);
            }
            else if (r.TryGetValue("result", out var result))
            {
                // A cut result stays visibly partial here too, BEFORE its preview (which never
                // reaches the trailing marker of a long list): the note with its counts, and
                // the complete copy.
                if (RunCommandHistoryStore.Bool(r, "resultTruncated"))
                {
                    e["resultTruncated"] = true;
                    var note = RunCommandHistoryStore.Str(r, "resultNote");
                    if (note != null) e["resultNote"] = Cap(note, RunCommandHistoryStore.MaxErrorChars);
                }
                var fullPath = RunCommandHistoryStore.Str(r, "resultPath");
                if (fullPath != null)
                {
                    e["resultPath"] = fullPath;
                    if (r.TryGetValue("resultPathComplete", out var complete)) e["resultPathComplete"] = complete;
                }
                var preview = result is string s ? s : SafeSerialize(result);
                if (preview != null) e["resultPreview"] = Cap(preview, RunCommandHistoryStore.MaxPreviewChars);
            }

            var diags = SummarizeDiagnostics(r);
            if (diags.Count > 0) e["diagnostics"] = diags.Cast<object>().ToList();
            if (r.TryGetValue("logs", out var logs) && logs is List<object> logList) e["logCount"] = (long)logList.Count;
            if (hintKeys != null && hintKeys.Count > 0) e["toolHints"] = hintKeys.Cast<object>().ToList();
        }

        /// <summary>"CS0103 L3: message" for the first compiler errors (warnings only when there are no errors).</summary>
        internal static List<string> SummarizeDiagnostics(Dictionary<string, object> r)
        {
            var lines = new List<string>();
            if (r == null || !r.TryGetValue("diagnostics", out var raw) || !(raw is List<object> list)) return lines;
            foreach (var severity in new[] { "error", "warning" })
            {
                foreach (var d in list.OfType<Dictionary<string, object>>())
                {
                    if (RunCommandHistoryStore.Str(d, "severity") != severity) continue;
                    var line = RunCommandHistoryStore.Str(d, "line");
                    var text = (RunCommandHistoryStore.Str(d, "code") ?? severity) +
                               (line != null ? " L" + line : "") + ": " + (RunCommandHistoryStore.Str(d, "message") ?? "");
                    lines.Add(Cap(text, 300));
                    if (lines.Count >= RunCommandHistoryStore.MaxDiagnostics) return lines;
                }
                if (lines.Count > 0) break;
            }
            return lines;
        }

        /// <summary>The compact row returned by action:"history".</summary>
        internal static Dictionary<string, object> Summarize(Dictionary<string, object> e)
        {
            var row = new Dictionary<string, object>();
            foreach (var key in new[] { "id", "ts", "success", "errorCode", "durationMs", "mode", "entry", "codePath", "codeLength", "replayOf" })
                if (e.TryGetValue(key, out var v) && v != null) row[key] = v;
            if (RunCommandHistoryStore.Bool(e, "dryRun")) row["dryRun"] = true;
            var err = RunCommandHistoryStore.Str(e, "error");
            if (err != null) row["error"] = Cap(err, 160);
            row["codePreview"] = FirstCodeLine(RunCommandHistoryStore.Str(e, "code"), 100);
            if (e.TryGetValue("toolHints", out var hints) && hints is List<object> hl && hl.Count > 0) row["toolHints"] = hl;
            return row;
        }

        /// <summary>First non-blank, non-comment, non-using line of the code, capped.</summary>
        internal static string FirstCodeLine(string code, int max)
        {
            if (string.IsNullOrEmpty(code)) return "";
            string fallback = null;
            foreach (var rawLine in code.Replace("\r\n", "\n").Split('\n'))
            {
                var t = rawLine.Trim();
                if (t.Length == 0) continue;
                fallback ??= t;
                if (t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("using ", StringComparison.Ordinal)) continue;
                return Cap(t, max);
            }
            return Cap(fallback ?? "", max);
        }

        internal static string Hash(string code)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(code ?? ""));
                var sb = new StringBuilder(16);
                for (var i = 0; i < 8; i++) sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        internal static string Cap(string s, int max) =>
            s == null ? null : s.Length <= max ? s : s.Substring(0, Math.Max(0, max - 1)) + "…";

        private static string SafeSerialize(object value)
        {
            try { return MiniJSON.Serialize(value); }
            catch { return null; }
        }

        private static long ToLong(object v)
        {
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }
    }
}

#endif
