// ConsoleArrivals — the UTC time each Console entry was logged, for the
// `time` field of read_console's entries.
//
// Unity's own console time is not used. It is a local time of day without a
// date, to the whole second, and before Unity 6.x it is readable only through
// the Console's Show Timestamp display, which a read-only tool must not switch
// on. So the package records the time itself: Application.logMessageReceivedThreaded
// runs on the thread that logs, at the log call, which also covers a warning
// logged from another thread while the main thread is blocked.
//
// ConsoleTimeline pairs those arrivals with the console's entries by the
// message's first line and type (error, warning, log) and keys each time on the
// entry's LogEntry.globalLineIndex, which stays put when the user toggles
// Collapse, a type button or the search. A pass runs at most every 0.25 s while
// messages arrive, inside read_console, and before a domain reload (the times
// survive the reload in SessionState). An entry the package cannot pair keeps no
// time; a time is never guessed: entries logged before the package was listening
// (editor start, a domain reload gap), entries without a log callback, bursts
// larger than one pass holds, and the rows of a clear the package cannot tell
// from a repeated line stay untimed, and only the newest 2048 timed entries keep
// their time.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>
    /// Pairs log arrivals with console rows (no Unity API, so it is tested without a console). Record runs on any
    /// thread; everything else runs on the main thread.
    /// </summary>
    internal sealed class ConsoleTimeline
    {
        /// <summary>Arrivals one pass takes, and new rows one pass pairs. More than that leaves the pass's rows untimed.</summary>
        internal const int ArrivalCapacity = 4096;
        /// <summary>Timed entries kept (the newest).</summary>
        internal const int StampCapacity = 2048;
        /// <summary>Periodic passes an arrival waits for its row: rows hidden by the Console's filters never come.</summary>
        internal const int PassesKept = 2;
        private const int KeyChars = 256;
        private const int FormatVersion = 2;

        /// <summary>The type a log call and its console row share, as read_console reports it.</summary>
        internal enum LogKind
        {
            Log,
            Warning,
            Error
        }

        /// <summary>One visible console row: its entry's globalLineIndex, its message and its type.</summary>
        internal struct Row
        {
            public int Id;
            public string Message;
            public LogKind Kind;

            public Row(int id, string message, LogKind kind = LogKind.Log)
            {
                Id = id;
                Message = message;
                Kind = kind;
            }
        }

        /// <summary>What one pass sees of the console.</summary>
        internal struct View
        {
            /// <summary>Visible rows, after the Console's type, Collapse and search filters.</summary>
            public int Rows;
            public Func<int, Row> Read;
            /// <summary>Entries of every type, unfiltered (-1 unknown).</summary>
            public int Total;
            /// <summary>Collapse merges repeats, so Total can grow less than messages logged.</summary>
            public bool Collapsed;
            /// <summary>With Collapse on, the entries merged into the visible row r (null, or below 1: unknown).</summary>
            public Func<int, int> Merged;
        }

        private struct Arrival
        {
            public long Ticks;
            public int Key;
            public int Passes;
        }

        private struct Stamp
        {
            public long Ticks;
            public int Key;
        }

        private readonly object _lock = new object();
        private List<Arrival> _incoming = new List<Arrival>();
        private int _incomingMain;
        private bool _overflow;

        private readonly List<Arrival> _pending = new List<Arrival>();
        private readonly Dictionary<int, Stamp> _stamps = new Dictionary<int, Stamp>();
        private readonly Queue<int> _stampOrder = new Queue<int>();
        private int _through = -1;
        private int _throughKey;
        private bool _throughKnown;
        private int _held = -1;
        private int _total = -1;
        /// <summary>
        /// Entries of every type at the end of the previous pass. An entry logged since then has an id at least
        /// that high (ids grow with every entry), so a lower id is an older row coming back into view (a type or
        /// search filter switched off), not a new one.
        /// </summary>
        private int _floor;
        private bool? _collapsed;
        /// <summary>The ids restarted (a clear): every row now in the console was logged after it.</summary>
        private bool _restart;

        /// <summary>Highest row id a pass has finished with (-1 none).</summary>
        internal int Through => _through;

        /// <summary>Records one log call; any thread, never throws or logs.</summary>
        public void Record(long utcTicks, string condition, bool mainThread, LogKind kind = LogKind.Log)
        {
            var key = Key(condition, kind);
            lock (_lock)
            {
                if (mainThread) _incomingMain++;
                if (_incoming.Count >= ArrivalCapacity)
                {
                    _overflow = true;
                    return;
                }
                _incoming.Add(new Arrival { Ticks = utcTicks, Key = key });
            }
        }

        /// <summary>Whether a periodic pass has anything to do.</summary>
        public bool HasWork
        {
            get
            {
                lock (_lock)
                {
                    if (_incoming.Count > 0 || _overflow) return true;
                }
                return _pending.Count > 0 || _held >= 0;
            }
        }

        /// <summary>
        /// FNV-1a of the type and the first line (at most 256 chars, '\r' skipped): a log call's condition and its
        /// console row share it, and a line of one type never pairs with the same line of another.
        /// </summary>
        internal static int Key(string message, LogKind kind)
        {
            unchecked
            {
                uint hash = (2166136261 ^ (uint)kind) * 16777619;
                if (message != null)
                {
                    var n = 0;
                    foreach (var c in message)
                    {
                        if (c == '\n' || n == KeyChars) break;
                        if (c == '\r') continue;
                        hash = (hash ^ c) * 16777619;
                        n++;
                    }
                }
                return (int)hash;
            }
        }

        /// <summary>
        /// One pass, with the console's entries open: takes the arrivals logged since the previous pass, notices a
        /// clear, and gives each row added since then the time of the earliest waiting arrival with the same first
        /// line and type (after a clear, the latest: the rows left are the newest). Arrivals wait for their row for
        /// <see cref="PassesKept"/> passes with <paramref name="age"/> set (the periodic ones, at least a frame
        /// apart), since a message logged on another thread can reach the console later than its callback.
        /// </summary>
        public void Align(View view, bool age)
        {
            List<Arrival> fresh;
            int main;
            bool overflow;
            lock (_lock)
            {
                fresh = _incoming;
                _incoming = new List<Arrival>();
                main = _incomingMain;
                _incomingMain = 0;
                overflow = _overflow;
                _overflow = false;
            }

            // Fewer entries than before, or fewer than the main thread logged since: the console was cleared.
            // Messages from other threads are not counted, so a race with them can only hide a clear. Collapse
            // merges repeats, so the counts are compared only while it stays off (or, for a shrink, unchanged).
            if (view.Total >= 0 && _total >= 0 && _collapsed == view.Collapsed &&
                (view.Total < _total || (!view.Collapsed && view.Total < _total + main)))
                Forget();
            _total = view.Total;
            _collapsed = view.Collapsed;

            var rows = NewRows(view, out var unusable, out var older);
            var restarted = _restart;
            _restart = false;
            // Arrivals still waiting from earlier passes belonged to rows a clear removed.
            if (restarted) _pending.Clear();
            else if (older >= 0 && LoggedAgain(view, older, rows, fresh))
            {
                // A clear the counts do not show (Collapse on, or lines logged on other threads) let the console
                // refill up to a row the previous pass had already seen, with ids that may repeat the cleared rows'.
                // The rows now in the console cannot be told from the cleared ones, so none of them gets a time and
                // the old times go: never a cleared line's time on a new one.
                Forget();
                _restart = false;
                _pending.Clear();
                _held = -1;
                if (view.Rows > 0) Advance(view.Read(view.Rows - 1));
                _floor = Math.Max(0, view.Total);
                return;
            }
            if (overflow || unusable)
            {
                // More than one pass holds, or ids out of order: pairing could put times on the wrong rows, so
                // these rows stay untimed.
                _pending.Clear();
                _held = -1;
                if (view.Rows > 0) Advance(view.Read(view.Rows - 1));
                _floor = Math.Max(0, view.Total);
                return;
            }

            _pending.AddRange(fresh);
            var byKey = new Dictionary<int, List<int>>();
            for (var i = 0; i < _pending.Count; i++)
            {
                if (!byKey.TryGetValue(_pending[i].Key, out var list)) byKey[_pending[i].Key] = list = new List<int>();
                list.Add(i);
            }
            var taken = new Dictionary<int, int>();
            var used = new bool[_pending.Count];
            var paired = new bool[rows.Count];
            for (var n = 0; n < rows.Count; n++)
            {
                var r = restarted ? rows.Count - 1 - n : n;
                var key = Key(rows[r]);
                if (!byKey.TryGetValue(key, out var list)) continue;
                taken.TryGetValue(key, out var count);
                if (count >= list.Count) continue;
                taken[key] = count + 1;
                var i = restarted ? list[list.Count - 1 - count] : list[count];
                used[i] = true;
                paired[r] = true;
                Put(rows[r].Id, _pending[i].Ticks, key);
            }

            // Trailing rows without an arrival wait one more pass (their callback may still be on its way from
            // another thread). Still unpaired after that, they stay untimed.
            var holdFrom = rows.Count;
            while (holdFrom > 0 && !paired[holdFrom - 1]) holdFrom--;
            var done = rows.Count;
            if (holdFrom < rows.Count && rows[holdFrom].Id != _held)
            {
                done = holdFrom;
                _held = rows[holdFrom].Id;
            }
            else _held = -1;
            if (done > 0) Advance(rows[done - 1]);
            _floor = Math.Max(0, view.Total);

            // Arrivals left over belong to rows the console does not show (collapsed repeats, hidden types, the
            // search) or not yet: they wait a little, then go.
            var kept = new List<Arrival>(_pending.Count);
            for (var i = 0; i < _pending.Count; i++)
            {
                if (used[i]) continue;
                var arrival = _pending[i];
                if (age) arrival.Passes++;
                if (arrival.Passes < PassesKept) kept.Add(arrival);
            }
            _pending.Clear();
            _pending.AddRange(kept);
            if (_pending.Count > ArrivalCapacity) _pending.RemoveRange(0, _pending.Count - ArrivalCapacity);
        }

        /// <summary>
        /// When the package starts listening (editor start, after a domain reload): the rows already in the console
        /// were logged while nothing recorded their time, so they stay untimed even when a later message repeats
        /// their text.
        /// </summary>
        public void SkipExisting(View view)
        {
            lock (_lock)
            {
                _incoming.Clear();
                _incomingMain = 0;
                _overflow = false;
            }
            _pending.Clear();
            _held = -1;
            if (view.Total >= 0 && _total >= 0 && _collapsed == view.Collapsed && view.Total < _total) Forget();
            _total = view.Total;
            _collapsed = view.Collapsed;
            if (view.Rows > 0)
            {
                if (_throughKnown) NewRows(view, out _, out _);
                Advance(view.Read(view.Rows - 1));
            }
            _floor = Math.Max(0, view.Total);
            _restart = false;
        }

        /// <summary>The package cleared the console: every time and every waiting arrival belongs to the old rows.</summary>
        public void Reset()
        {
            lock (_lock)
            {
                _incoming.Clear();
                _incomingMain = 0;
                _overflow = false;
            }
            _pending.Clear();
            Forget();
            _total = -1;
        }

        /// <summary>
        /// A clear is about to happen (Clear on Play): the next pass pairs the rows it finds with the newest
        /// arrivals, so rows still waiting for the clear cannot take the times of the rows that follow it.
        /// </summary>
        public void ExpectClear()
        {
            _pending.Clear();
            Forget();
            _total = -1;
        }

        /// <summary>The time a row was logged, when it was paired and the row still shows the same first line and type.</summary>
        public bool TryGetTime(int id, string message, LogKind kind, out long utcTicks)
        {
            utcTicks = 0;
            if (!_stamps.TryGetValue(id, out var stamp) || stamp.Key != Key(message, kind)) return false;
            utcTicks = stamp.Ticks;
            return true;
        }

        public string Serialize()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(FormatVersion);
                writer.Write(_through);
                writer.Write(_throughKey);
                writer.Write(_throughKnown);
                writer.Write(_total);
                writer.Write((byte)(_collapsed == null ? 0 : _collapsed.Value ? 2 : 1));
                var ids = new List<int>(_stampOrder.Count);
                foreach (var id in _stampOrder)
                    if (_stamps.ContainsKey(id)) ids.Add(id);
                writer.Write(ids.Count);
                foreach (var id in ids)
                {
                    var stamp = _stamps[id];
                    writer.Write(id);
                    writer.Write(stamp.Ticks);
                    writer.Write(stamp.Key);
                }
                writer.Flush();
                return Convert.ToBase64String(stream.ToArray());
            }
        }

        /// <summary>Takes the state Serialize wrote; anything unreadable leaves no times.</summary>
        public void Restore(string data)
        {
            Forget();
            _total = -1;
            _collapsed = null;
            if (string.IsNullOrEmpty(data)) return;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(Convert.FromBase64String(data))))
                {
                    if (reader.ReadInt32() != FormatVersion) return;
                    var through = reader.ReadInt32();
                    var throughKey = reader.ReadInt32();
                    var throughKnown = reader.ReadBoolean();
                    var total = reader.ReadInt32();
                    var collapsed = reader.ReadByte();
                    var count = reader.ReadInt32();
                    if (count < 0 || count > StampCapacity) return;
                    var ids = new int[count];
                    var stamps = new Stamp[count];
                    for (var i = 0; i < count; i++)
                    {
                        ids[i] = reader.ReadInt32();
                        stamps[i] = new Stamp { Ticks = reader.ReadInt64(), Key = reader.ReadInt32() };
                    }
                    for (var i = 0; i < count; i++) Put(ids[i], stamps[i].Ticks, stamps[i].Key);
                    _through = through;
                    _throughKey = throughKey;
                    _throughKnown = throughKnown;
                    _total = total;
                    _collapsed = collapsed == 0 ? (bool?)null : collapsed == 2;
                    _restart = false;
                }
            }
            catch
            {
                Forget();
                _total = -1;
            }
        }

        /// <summary>
        /// The rows after the newest one a pass finished with, oldest first. Rows are in log order, so the walk
        /// stops at the first row at or below the watermark (or below the floor), and <paramref name="older"/> is
        /// that row's index (-1 when the walk did not stop on a row); when the watermark row now says something else,
        /// the console was cleared and refilled past the watermark, and the walk goes on from the start. Ids that do
        /// not fall toward the top, or more new rows than one pass holds, make the pass <paramref name="unusable"/>.
        /// </summary>
        private List<Row> NewRows(View view, out bool unusable, out int older)
        {
            unusable = false;
            older = -1;
            var rows = new List<Row>();
            var later = int.MaxValue;
            for (var r = view.Rows - 1; r >= 0; r--)
            {
                var row = view.Read(r);
                if (row.Id >= later)
                {
                    unusable = true;
                    rows.Clear();
                    return rows;
                }
                later = row.Id;
                if (row.Id <= _through)
                {
                    if (row.Id != _through || !_throughKnown || Key(row) == _throughKey)
                    {
                        older = r;
                        break;
                    }
                    Forget();
                }
                if (row.Id < _floor && (_held < 0 || row.Id < _held))
                {
                    older = r;
                    break;
                }
                if (rows.Count >= ArrivalCapacity)
                {
                    unusable = true;
                    break;
                }
                rows.Add(row);
            }
            rows.Reverse();
            return rows;
        }

        /// <summary>
        /// Whether the row the walk stopped at, which a previous pass already saw, holds no entry from before the
        /// previous pass: the arrivals waiting with its first line and type are at least as many as its entries
        /// (more than one with Collapse on) plus the new rows with that line. Without a clear, its first entry was
        /// paired before, or had no arrival at all, so fewer arrivals wait. After a clear the counts did not show
        /// (Collapse on, or lines logged on other threads), every entry it holds arrived since. A late callback, or
        /// a repeat whose entry the console has not shown yet, can also make it true: that only costs times.
        /// </summary>
        private bool LoggedAgain(View view, int older, List<Row> rows, List<Arrival> fresh)
        {
            var key = Key(view.Read(older));
            var waiting = 0;
            foreach (var arrival in fresh)
                if (arrival.Key == key) waiting++;
            foreach (var arrival in _pending)
                if (arrival.Key == key) waiting++;
            if (waiting == 0) return false;
            var entries = 1;
            // Unknown merged counts stay 1, the fewest: then a repeat of the row counts as a possible clear too.
            if (view.Collapsed && view.Merged != null) entries = Math.Max(1, view.Merged(older));
            foreach (var row in rows)
                if (Key(row) == key) entries++;
            return waiting >= entries;
        }

        private static int Key(Row row) => Key(row.Message, row.Kind);

        private void Advance(Row row)
        {
            if (row.Id <= _through) return;
            _through = row.Id;
            _throughKey = Key(row);
            _throughKnown = true;
        }

        private void Put(int id, long ticks, int key)
        {
            if (!_stamps.ContainsKey(id)) _stampOrder.Enqueue(id);
            _stamps[id] = new Stamp { Ticks = ticks, Key = key };
            while (_stamps.Count > StampCapacity && _stampOrder.Count > 0) _stamps.Remove(_stampOrder.Dequeue());
        }

        /// <summary>The console was cleared: its rows are gone and the next ones may reuse their ids.</summary>
        private void Forget()
        {
            _stamps.Clear();
            _stampOrder.Clear();
            _through = -1;
            _throughKey = 0;
            _throughKnown = false;
            _held = -1;
            _floor = 0;
            _restart = true;
        }
    }

    /// <summary>
    /// Counts callback observations independently of retained Console rows and timestamp pairing.
    /// Never receives message text. A snapshot and its sequence describe one instant, even with
    /// several logging threads. Only the main thread touches SessionState, outside this lock.
    /// </summary>
    internal sealed class ConsoleTotals
    {
        private readonly object _gate = new object();
        private string _epoch = Guid.NewGuid().ToString("N");
        private long _errors, _warnings, _logs, _reloads;

        internal void Record(ConsoleTimeline.LogKind kind)
        {
            lock (_gate)
            {
                if (kind == ConsoleTimeline.LogKind.Error) _errors++;
                else if (kind == ConsoleTimeline.LogKind.Warning) _warnings++;
                else _logs++;
            }
        }

        internal Dictionary<string, object> Snapshot()
        {
            lock (_gate)
                return new Dictionary<string, object>
                {
                    ["epoch"] = _epoch, ["sequence"] = _errors + _warnings + _logs,
                    ["errors"] = _errors, ["warnings"] = _warnings, ["logs"] = _logs,
                    ["reloads"] = _reloads, ["possibleReloadGaps"] = _reloads != 0
                };
        }

        internal string Serialize()
        {
            lock (_gate)
                return FormattableString.Invariant($"1|{_epoch}|{_errors}|{_warnings}|{_logs}|{_reloads}");
        }

        // Consume once on initialization. A missing or malformed checkpoint starts a
        // different epoch, so clients never subtract unrelated snapshots.
        internal static ConsoleTotals Restore(string saved)
        {
            if (string.IsNullOrEmpty(saved) || saved.Length > 128) return new ConsoleTotals();
            var parts = saved.Split('|');
            if (parts.Length != 6 || parts[0] != "1" || !Guid.TryParseExact(parts[1], "N", out var epoch) || epoch == Guid.Empty)
                return new ConsoleTotals();
            var counts = new long[4];
            for (int i = 0; i < counts.Length; i++)
                if (!long.TryParse(parts[i + 2], NumberStyles.None, CultureInfo.InvariantCulture, out counts[i]) ||
                    counts[i] > 1000000000000000L) return new ConsoleTotals();
            return new ConsoleTotals
            {
                _epoch = epoch.ToString("N"), _errors = counts[0], _warnings = counts[1], _logs = counts[2], _reloads = counts[3] + 1
            };
        }
    }

    /// <summary>Feeds <see cref="ConsoleTimeline"/> from Unity's log callback and console store.</summary>
    [InitializeOnLoad]
    internal static class ConsoleArrivals
    {
        internal const string StateKey = "UnityMCP.Console.Arrivals";
        private const string TotalsKey = "UnityMCP.Console.ObservedTotals";
        private static readonly ConsoleTotals Totals;
        internal static Dictionary<string, object> ObservedTotals() => Totals.Snapshot();
        private const double PassSeconds = 0.25;
        private const int CollapseFlag = 1 << 0;
        private const int ClearOnPlayFlag = 1 << 1;
        private const int ClearOnRecompileFlag = 1 << 12;
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        internal static readonly ConsoleTimeline Timeline = new ConsoleTimeline();

        // The internal console API, present in Unity 2022.3, 6000.0 and 6000.6.
        private static readonly Type s_LogEntries = Type.GetType("UnityEditor.LogEntries, UnityEditor");
        private static readonly Type s_LogEntry = Type.GetType("UnityEditor.LogEntry, UnityEditor");
        private static readonly MethodInfo s_GetCount = s_LogEntries?.GetMethod("GetCount", AnyStatic, null, Type.EmptyTypes, null);
        private static readonly MethodInfo s_Start = s_LogEntries?.GetMethod("StartGettingEntries", AnyStatic, null, Type.EmptyTypes, null);
        private static readonly MethodInfo s_End = s_LogEntries?.GetMethod("EndGettingEntries", AnyStatic, null, Type.EmptyTypes, null);
        private static readonly MethodInfo s_GetEntry = s_LogEntries?.GetMethod("GetEntryInternal", AnyStatic);
        private static readonly MethodInfo s_CountsByType = s_LogEntries?.GetMethod("GetCountsByType", AnyStatic);
        private static readonly MethodInfo s_GetEntryCount = s_LogEntries?.GetMethod("GetEntryCount", AnyStatic, null, new[] { typeof(int) }, null);
        private static readonly PropertyInfo s_ConsoleFlags = s_LogEntries?.GetProperty("consoleFlags", AnyStatic);
        private static readonly FieldInfo s_Message = s_LogEntry?.GetField("message", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo s_Mode = s_LogEntry?.GetField("mode", BindingFlags.Instance | BindingFlags.Public);
        private static readonly FieldInfo s_GlobalLineIndex = s_LogEntry?.GetField("globalLineIndex", BindingFlags.Instance | BindingFlags.Public);

        private static readonly int s_MainThread;
        private static double s_LastPass;

        /// <summary>Without these members no entry gets a time.</summary>
        internal static bool Available =>
            s_GetCount != null && s_Start != null && s_End != null && s_GetEntry != null && s_Message != null && s_Mode != null && s_GlobalLineIndex != null;

        static ConsoleArrivals()
        {
            s_MainThread = Thread.CurrentThread.ManagedThreadId;
            try
            {
                var saved = SessionState.GetString(TotalsKey, "");
                SessionState.EraseString(TotalsKey);
                Totals = ConsoleTotals.Restore(saved);
            }
            catch { Totals = new ConsoleTotals(); }
            if (Available)
            {
                try { Timeline.Restore(SessionState.GetString(StateKey, "")); }
                catch { /* no times from before the reload */ }
                Pass(skip: true, age: false);
            }
            Application.logMessageReceivedThreaded -= OnLog;
            Application.logMessageReceivedThreaded += OnLog;
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            if (!Available) return;
            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        // Runs on the logging thread, at the log call. Must never throw or log.
        private static void OnLog(string condition, string stackTrace, LogType type)
        {
            try
            {
                var ticks = DateTime.UtcNow.Ticks;
                var kind = KindOf(type);
                Totals.Record(kind);
                if (Available) Timeline.Record(ticks, condition, Thread.CurrentThread.ManagedThreadId == s_MainThread, kind);
            }
            catch { /* never let a log callback fail */ }
        }

        /// <summary>A log call's type as read_console reports its row: Error and Exception are errors, Warning and Assert warnings.</summary>
        internal static ConsoleTimeline.LogKind KindOf(LogType type)
        {
            switch (type)
            {
                case LogType.Error:
                case LogType.Exception:
                    return ConsoleTimeline.LogKind.Error;
                case LogType.Warning:
                case LogType.Assert:
                    return ConsoleTimeline.LogKind.Warning;
                default:
                    return ConsoleTimeline.LogKind.Log;
            }
        }

        private static void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now - s_LastPass < PassSeconds || !Timeline.HasWork) return;
            s_LastPass = now;
            Pass(skip: false, age: true);
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change != PlayModeStateChange.ExitingEditMode || (ConsoleFlags() & ClearOnPlayFlag) == 0) return;
            // Clear on Play empties the console next, and the new rows may repeat the old ones word for word.
            Pass(skip: false, age: false);
            Timeline.ExpectClear();
        }

        private static void BeforeReload()
        {
            // Separate from the timestamp cache. Clear on Play/Recompile invalidates
            // row identities, but the callback totals should still cross the reload.
            try { SessionState.SetString(TotalsKey, Totals.Serialize()); }
            catch { /* next domain starts a new epoch */ }
            if (!Available) return;
            Pass(skip: false, age: false);
            // A reload that clears the console (Clear on Play, Clear on Recompile) keeps no times.
            var flags = ConsoleFlags();
            var clears = EditorApplication.isPlayingOrWillChangePlaymode ? (flags & ClearOnPlayFlag) != 0 : (flags & ClearOnRecompileFlag) != 0;
            try { SessionState.SetString(StateKey, clears ? "" : Timeline.Serialize()); }
            catch { /* best effort */ }
        }

        private static void Pass(bool skip, bool age)
        {
            if (!Available) return;
            try
            {
                var started = s_Start.Invoke(null, null);
                try
                {
                    var rows = started is int n ? n : (int)s_GetCount.Invoke(null, null);
                    var view = View(rows);
                    if (skip) Timeline.SkipExisting(view);
                    else Timeline.Align(view, age);
                }
                finally
                {
                    s_End.Invoke(null, null);
                }
            }
            catch { /* the console API changed shape: no times */ }
        }

        /// <summary>A pass inside read_console's own StartGettingEntries/EndGettingEntries block.</summary>
        internal static void AlignOpen(int rows)
        {
            if (!Available) return;
            try { Timeline.Align(View(rows), age: false); }
            catch { /* no times */ }
        }

        /// <summary>read_console cleared the console.</summary>
        internal static void Cleared() => Timeline.Reset();

        /// <summary>The logged time of the row just read into <paramref name="entry"/> (ISO-8601 UTC), or null.</summary>
        internal static string TimeOf(object entry, string message)
        {
            if (!Available || entry == null) return null;
            try
            {
                var id = Convert.ToInt32(s_GlobalLineIndex.GetValue(entry), CultureInfo.InvariantCulture);
                var kind = EditorTools.LogKindOf(Convert.ToInt32(s_Mode.GetValue(entry), CultureInfo.InvariantCulture));
                return Timeline.TryGetTime(id, message, kind, out var ticks)
                    ? new DateTime(ticks, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture)
                    : null;
            }
            catch { return null; }
        }

        private static ConsoleTimeline.View View(int rows)
        {
            var entry = Activator.CreateInstance(s_LogEntry);
            var args = new object[2];
            var collapsed = (ConsoleFlags() & CollapseFlag) != 0;
            Func<int, int> merged = null;
            if (collapsed && s_GetEntryCount != null)
            {
                var countArgs = new object[1];
                merged = row =>
                {
                    try
                    {
                        countArgs[0] = row;
                        return Convert.ToInt32(s_GetEntryCount.Invoke(null, countArgs), CultureInfo.InvariantCulture);
                    }
                    catch { return 0; } // unknown: counted as one entry, the cautious side
                };
            }
            return new ConsoleTimeline.View
            {
                Rows = rows,
                Read = row =>
                {
                    args[0] = row;
                    args[1] = entry;
                    s_GetEntry.Invoke(null, args);
                    return new ConsoleTimeline.Row(
                        Convert.ToInt32(s_GlobalLineIndex.GetValue(entry), CultureInfo.InvariantCulture),
                        s_Message.GetValue(entry) as string,
                        EditorTools.LogKindOf(Convert.ToInt32(s_Mode.GetValue(entry), CultureInfo.InvariantCulture)));
                },
                Total = TotalEntries(),
                Collapsed = collapsed,
                Merged = merged
            };
        }

        /// <summary>Entries of every type (LogEntries.GetCountsByType), -1 when unreadable.</summary>
        private static int TotalEntries()
        {
            try
            {
                if (s_CountsByType == null || s_CountsByType.GetParameters().Length != 3) return -1;
                var counts = new object[] { 0, 0, 0 };
                s_CountsByType.Invoke(null, counts);
                return Convert.ToInt32(counts[0]) + Convert.ToInt32(counts[1]) + Convert.ToInt32(counts[2]);
            }
            catch { return -1; }
        }

        /// <summary>The Console's flags; unreadable counts as Collapse on, which only switches the count check off.</summary>
        private static int ConsoleFlags()
        {
            try { return s_ConsoleFlags?.GetValue(null) is int flags ? flags : CollapseFlag; }
            catch { return CollapseFlag; }
        }
    }
}

#endif
