// ConsoleTimelineTests — pairing log arrivals with console rows for
// read_console's entry 'time', against a console kept in memory.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class ConsoleTimelineTests
    {
        private const string Stack = "\nUnityEngine.Debug:Log (object)\nSpaceGame.Player:Update () (at Assets/Scripts/Player.cs:12)\n";

        private const ConsoleTimeline.LogKind Info = ConsoleTimeline.LogKind.Log;
        private const ConsoleTimeline.LogKind Warning = ConsoleTimeline.LogKind.Warning;

        [Test]
        public void Totals_SurviveBurstClearAndReloadIndependentOfRetainedRows()
        {
            var totals = new ConsoleTotals();
            var timeline = new ConsoleTimeline();
            for (int i = 0; i <= ConsoleTimeline.ArrivalCapacity; ++i)
            {
                totals.Record(Warning);
                timeline.Record(T(1), "private text", true, Warning);
            }
            totals.Record(ConsoleTimeline.LogKind.Error);
            totals.Record(Info);
            timeline.ExpectClear();
            timeline.Reset();
            var before = totals.Snapshot();
            Assert.AreEqual(false, before["possibleReloadGaps"]);
            var saved = totals.Serialize();
            Assert.That(saved, Does.Not.Contain("private text"));
            var restored = ConsoleTotals.Restore(saved);
            restored.Record(Info);
            var after = restored.Snapshot();
            Assert.AreEqual(before["epoch"], after["epoch"]);
            Assert.AreEqual(ConsoleTimeline.ArrivalCapacity + 1, after["warnings"]);
            Assert.AreEqual(1, after["errors"]);
            Assert.AreEqual(2, after["logs"]);
            Assert.AreEqual(ConsoleTimeline.ArrivalCapacity + 4, after["sequence"]);
            Assert.AreEqual(1, after["reloads"]);
            Assert.AreEqual(true, after["possibleReloadGaps"]);
            Assert.AreEqual(2, ConsoleTotals.Restore(restored.Serialize()).Snapshot()["reloads"]);
        }

        [Test]
        public void Totals_DiscardIncompleteNegativeOrOverflowingCheckpoints()
        {
            var epoch = Guid.NewGuid().ToString("N");
            foreach (var saved in new[] { null, "", "garbage", $"2|{epoch}|1|1|1|1", $"1|{epoch}|1|2",
                $"1|{epoch}|1|-1|1|0", $"1|{epoch}|1|2|3|{long.MaxValue}", new string('1', 129) })
            {
                var result = ConsoleTotals.Restore(saved).Snapshot();
                Assert.AreNotEqual(epoch, result["epoch"]);
                Assert.AreEqual(0, result["sequence"]);
                Assert.AreEqual(0, result["reloads"]);
            }
        }

        [Test]
        public void Totals_ConcurrentSnapshotsAreCoherent()
        {
            var totals = new ConsoleTotals();
            var threads = new[] { Info, Warning, ConsoleTimeline.LogKind.Error }.Select(kind => new Thread(() =>
            {
                for (int i = 0; i < 5000; i++) totals.Record(kind);
            })).ToArray();
            foreach (var thread in threads) thread.Start();
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    var snapshot = totals.Snapshot();
                    Assert.AreEqual((long)snapshot["logs"] + (long)snapshot["warnings"] + (long)snapshot["errors"], snapshot["sequence"]);
                }
            }
            finally { foreach (var thread in threads) thread.Join(); }
            Assert.AreEqual(15000, totals.Snapshot()["sequence"]);
        }

        [Test]
        public void ReadConsole_ObservedTotalsIncludeFilteredOutMessages()
        {
            var probe = "totals probe " + Guid.NewGuid().ToString("N");
            var before = ConsoleArrivals.ObservedTotals();
            UnityEngine.Debug.Log(probe);
            var result = (Dictionary<string, object>)ToolRegistry.Execute("read_console", new Dictionary<string, object>
                { ["contains"] = "excluded " + probe, ["refreshAssets"] = false });
            Assert.AreEqual(0, result["count"]);
            var after = (Dictionary<string, object>)result["observedTotals"];
            Assert.AreEqual(before["epoch"], after["epoch"]);
            Assert.Greater((long)after["logs"], (long)before["logs"]);
            Assert.That(MiniJSON.Serialize(after), Does.Not.Contain(probe));
        }

        /// <summary>The console's entry list, unfiltered, with the Console window's Collapse and filters on top.</summary>
        private sealed class FakeConsole
        {
            public readonly List<ConsoleTimeline.Row> Entries = new List<ConsoleTimeline.Row>();
            public Func<ConsoleTimeline.Row, bool> Visible = _ => true;
            /// <summary>Shows one row per message and type: the first entry's, with the count of entries merged into it.</summary>
            public bool Collapsed;
            /// <summary>With Collapse on, whether the type counts (Total) count every entry rather than the rows Collapse shows.</summary>
            public bool TotalCountsEveryEntry;
            /// <summary>Whether the view reports how many entries Collapse merged into a row.</summary>
            public bool MergedCountsKnown = true;
            public int? Total;
            private int _nextId;

            public int Log(string text, ConsoleTimeline.LogKind kind = Info)
            {
                var id = _nextId++;
                Entries.Add(new ConsoleTimeline.Row(id, text + Stack, kind));
                return id;
            }

            /// <summary>Clears; with <paramref name="restartIds"/> the next entries reuse the old ids.</summary>
            public void Clear(bool restartIds = true)
            {
                Entries.Clear();
                if (restartIds) _nextId = 0;
            }

            public ConsoleTimeline.Row EntryOf(int id) => Entries.First(e => e.Id == id);

            public ConsoleTimeline.View View()
            {
                var shown = Collapsed
                    ? Entries.GroupBy(e => (e.Message, e.Kind)).Select(g => (row: g.First(), merged: g.Count())).ToList()
                    : Entries.Select(e => (row: e, merged: 1)).ToList();
                var rows = shown.Where(s => Visible(s.row)).ToList();
                return new ConsoleTimeline.View
                {
                    Rows = rows.Count,
                    Read = r => rows[r].row,
                    Total = Total ?? (Collapsed && !TotalCountsEveryEntry ? shown.Count : Entries.Count),
                    Collapsed = Collapsed,
                    Merged = MergedCountsKnown ? r => rows[r].merged : (Func<int, int>)null
                };
            }
        }

        private static long T(int second) => new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc).AddSeconds(second).Ticks;

        private static long? TimeOf(ConsoleTimeline timeline, FakeConsole console, int id)
        {
            var entry = console.EntryOf(id);
            return timeline.TryGetTime(id, entry.Message, entry.Kind, out var ticks) ? ticks : (long?)null;
        }

        /// <summary>A timeline that started listening with the console as it is.</summary>
        private static ConsoleTimeline Listening(FakeConsole console)
        {
            var timeline = new ConsoleTimeline();
            timeline.SkipExisting(console.View());
            return timeline;
        }

        /// <summary>Logs: the callback, then the row.</summary>
        private static int Log(ConsoleTimeline timeline, FakeConsole console, string text, int second,
            ConsoleTimeline.LogKind kind = Info, bool mainThread = true)
        {
            timeline.Record(T(second), text, mainThread, kind);
            return console.Log(text, kind);
        }

        [Test]
        public void Key_MatchesTheConditionAgainstTheRowWithItsStackTrace()
        {
            Assert.AreEqual(ConsoleTimeline.Key("Player spawned", Info), ConsoleTimeline.Key("Player spawned" + Stack, Info));
            Assert.AreEqual(ConsoleTimeline.Key("Player spawned", Info), ConsoleTimeline.Key("Player spawned\r\nat line 2", Info));
            Assert.AreNotEqual(ConsoleTimeline.Key("Player spawned", Info), ConsoleTimeline.Key("Player spawned twice", Info));
            Assert.AreNotEqual(ConsoleTimeline.Key("Player spawned", Info), ConsoleTimeline.Key("Player spawned", Warning), "the type counts");
            Assert.AreNotEqual(ConsoleTimeline.Key("Player spawned", Warning), ConsoleTimeline.Key("Player spawned", ConsoleTimeline.LogKind.Error));
            var longLine = new string('x', 300);
            Assert.AreEqual(ConsoleTimeline.Key(longLine, Info), ConsoleTimeline.Key(longLine.Substring(0, 256), Info), "only the first 256 characters count");
            Assert.AreEqual(ConsoleTimeline.Key("", Info), ConsoleTimeline.Key(null, Info));
        }

        [Test]
        public void Align_GivesEachNewRowTheTimeItWasLogged()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var a1 = Log(timeline, console, "Tick", 1);
            var b = Log(timeline, console, "Saved", 2);
            var a2 = Log(timeline, console, "Tick", 3);

            timeline.Align(console.View(), age: false);

            Assert.AreEqual(T(1), TimeOf(timeline, console, a1));
            Assert.AreEqual(T(2), TimeOf(timeline, console, b));
            Assert.AreEqual(T(3), TimeOf(timeline, console, a2), "repeats pair in order");

            var a3 = Log(timeline, console, "Tick", 4);
            timeline.Align(console.View(), age: true);
            Assert.AreEqual(T(4), TimeOf(timeline, console, a3));
            Assert.AreEqual(T(1), TimeOf(timeline, console, a1), "earlier times stay");
        }

        [Test]
        public void Align_RowsFromBeforeListeningStayUntimed()
        {
            var console = new FakeConsole();
            var old = console.Log("Tick");
            var timeline = Listening(console);
            var fresh = Log(timeline, console, "Tick", 5);

            timeline.Align(console.View(), age: false);

            Assert.IsNull(TimeOf(timeline, console, old), "logged while nothing listened");
            Assert.AreEqual(T(5), TimeOf(timeline, console, fresh));
        }

        [Test]
        public void Align_RowAheadOfItsCallbackWaitsOnePass()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var warning = console.Log("Pool exhausted");
            timeline.Align(console.View(), age: true);
            Assert.IsNull(TimeOf(timeline, console, warning));

            // The worker thread's callback comes in after its row.
            timeline.Record(T(7), "Pool exhausted", mainThread: false);
            timeline.Align(console.View(), age: true);

            Assert.AreEqual(T(7), TimeOf(timeline, console, warning));
        }

        [Test]
        public void Align_RowWithoutCallbackStaysUntimedAndLeavesLaterArrivalsAlone()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var compilerMessage = console.Log("Assets/Scripts/Player.cs(12,5): warning CS0168");
            timeline.Align(console.View(), age: true);
            timeline.Align(console.View(), age: true);

            var logged = Log(timeline, console, "Assets/Scripts/Player.cs(12,5): warning CS0168", 9);
            timeline.Align(console.View(), age: true);

            Assert.IsNull(TimeOf(timeline, console, compilerMessage));
            Assert.AreEqual(T(9), TimeOf(timeline, console, logged));
        }

        [Test]
        public void Align_ArrivalsForHiddenRowsExpireAndHiddenRowsStayUntimedWhenShownAgain()
        {
            var console = new FakeConsole { Visible = row => !row.Message.StartsWith("Hidden", StringComparison.Ordinal) };
            var timeline = Listening(console);
            var hidden = Log(timeline, console, "Hidden warning", 1);
            timeline.Align(console.View(), age: true);
            timeline.Align(console.View(), age: true);

            console.Visible = _ => true;
            var shown = Log(timeline, console, "Hidden warning", 30);
            timeline.Align(console.View(), age: false);

            Assert.IsNull(TimeOf(timeline, console, hidden), "a row that comes back into view is not new");
            Assert.AreEqual(T(30), TimeOf(timeline, console, shown), "the expired arrival is not reused");
        }

        [Test]
        public void Align_TimesSurviveFilterAndCollapseChanges()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var a = Log(timeline, console, "Tick", 1);
            var b = Log(timeline, console, "Saved", 2);
            timeline.Align(console.View(), age: false);

            console.Visible = row => row.Message.StartsWith("Saved", StringComparison.Ordinal);
            timeline.Align(console.View(), age: true);
            console.Visible = _ => true;
            console.Collapsed = true;
            console.Total = 1; // counts that drop when Collapse is switched on are not a clear
            timeline.Align(console.View(), age: true);
            console.Collapsed = false;
            console.Total = null;
            timeline.Align(console.View(), age: true);

            Assert.AreEqual(T(1), TimeOf(timeline, console, a));
            Assert.AreEqual(T(2), TimeOf(timeline, console, b));
        }

        [Test]
        public void Align_ClearThatReusesIdsDropsTheOldTimes([Values] bool refillToTheSameCount)
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            Log(timeline, console, "Tick", 1);
            Log(timeline, console, "Tick", 2);
            timeline.Align(console.View(), age: false);

            console.Clear();
            var first = Log(timeline, console, "Tick", 10);
            int? second = null;
            if (refillToTheSameCount) second = Log(timeline, console, "Tick", 11);
            timeline.Align(console.View(), age: false);

            Assert.AreEqual(T(10), TimeOf(timeline, console, first), "a reused id gets the new row's time");
            if (second.HasValue) Assert.AreEqual(T(11), TimeOf(timeline, console, second.Value));
        }

        [Test]
        public void Align_ClearRefilledPastTheWatermarkIsNoticedByTheChangedRow()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            Log(timeline, console, "Tick", 1);
            Log(timeline, console, "Tick", 2);
            timeline.Align(console.View(), age: false);

            // Cleared and refilled with more rows than before, from threads the count does not see.
            console.Clear();
            var ids = new List<int>();
            for (var i = 0; i < 3; i++)
            {
                timeline.Record(T(20 + i), "Loaded chunk " + i, mainThread: false);
                ids.Add(console.Log("Loaded chunk " + i));
            }
            timeline.Align(console.View(), age: false);

            for (var i = 0; i < 3; i++) Assert.AreEqual(T(20 + i), TimeOf(timeline, console, ids[i]));
        }

        [Test]
        public void Align_UnseenClearRefilledToTheOldCountNeverGivesTheClearedTime([Values] bool collapsed, [Values] bool fromAnotherThread)
        {
            var console = new FakeConsole { Collapsed = collapsed };
            var timeline = Listening(console);
            var warning = Log(timeline, console, "Pool exhausted", 1, Warning);
            timeline.Align(console.View(), age: true);
            Assert.AreEqual(T(1), TimeOf(timeline, console, warning));

            // The Console window's Clear button: nothing tells the timeline, and nothing is logged, so no pass runs
            // until the same warning is logged again five minutes later, under the cleared row's id.
            console.Clear();
            Assert.IsFalse(timeline.HasWork);
            var again = Log(timeline, console, "Pool exhausted", 300, Warning, mainThread: !fromAnotherThread);
            Assert.AreEqual(warning, again, "the id was reused");
            timeline.Align(console.View(), age: true);

            var time = TimeOf(timeline, console, again);
            Assert.AreNotEqual(T(1), time, "never the cleared line's time");
            if (time.HasValue) Assert.AreEqual(T(300), time.Value, "a time, when there is one, is the new line's");

            var next = Log(timeline, console, "Saved", 301);
            timeline.Align(console.View(), age: true);
            Assert.AreEqual(T(301), TimeOf(timeline, console, next), "the lines after it are timed again");
        }

        [Test]
        public void Align_UnseenClearWithCollapseOnLeavesTheRepeatedLinesUntimed([Values] bool totalCountsEveryEntry)
        {
            var console = new FakeConsole { Collapsed = true, TotalCountsEveryEntry = totalCountsEveryEntry };
            var timeline = Listening(console);
            var lines = new[] { "Boot", "Loaded level", "Spawned player" };
            var ids = lines.Select((line, i) => Log(timeline, console, line, 1 + i)).ToList();
            timeline.Align(console.View(), age: true);

            // Cleared in the Console window, then the same startup lines again in one frame (Enter Play Mode
            // without a domain reload, Clear on Play off).
            console.Clear();
            var again = lines.Select((line, i) => Log(timeline, console, line, 100 + i)).ToList();
            CollectionAssert.AreEqual(ids, again, "the ids were reused");
            timeline.Align(console.View(), age: true);

            for (var i = 0; i < lines.Length; i++)
            {
                var time = TimeOf(timeline, console, again[i]);
                Assert.AreNotEqual(T(1 + i), time, lines[i] + ": never the cleared line's time");
                if (time.HasValue) Assert.AreEqual(T(100 + i), time.Value, lines[i]);
            }
        }

        [Test]
        public void Align_CollapsedRepeatOfTheNewestLineKeepsItsTime([Values] bool mergedCountsKnown)
        {
            var console = new FakeConsole { Collapsed = true, MergedCountsKnown = mergedCountsKnown };
            var timeline = Listening(console);
            var warning = Log(timeline, console, "Pool exhausted", 1, Warning);
            timeline.Align(console.View(), age: true);

            // Collapse merges the repeats into the row, whose count grows with them.
            Log(timeline, console, "Pool exhausted", 2, Warning);
            Log(timeline, console, "Pool exhausted", 3, Warning, mainThread: false);
            timeline.Align(console.View(), age: true);

            if (mergedCountsKnown) Assert.AreEqual(T(1), TimeOf(timeline, console, warning), "the row keeps its first time");
            else Assert.IsNull(TimeOf(timeline, console, warning), "without the merged count a repeat looks like a clear: no time rather than a guess");

            var next = Log(timeline, console, "Saved", 4);
            timeline.Align(console.View(), age: true);
            Assert.AreEqual(T(4), TimeOf(timeline, console, next));
            if (mergedCountsKnown) Assert.AreEqual(T(1), TimeOf(timeline, console, warning));
        }

        [Test]
        public void Align_PairsARowOnlyWithAnArrivalOfItsType()
        {
            // Info lines are hidden in the Console window.
            var console = new FakeConsole { Visible = row => row.Kind != Info };
            var timeline = Listening(console);
            // A worker logs an info line, the main thread is blocked for 20 s, then the worker logs a warning with
            // the same text. No pass ran in between.
            var info = Log(timeline, console, "Pool exhausted", 0, Info, mainThread: false);
            var warning = Log(timeline, console, "Pool exhausted", 20, Warning, mainThread: false);
            timeline.Align(console.View(), age: true);

            Assert.AreEqual(T(20), TimeOf(timeline, console, warning), "not the hidden info line's time");

            console.Visible = _ => true;
            timeline.Align(console.View(), age: true);
            Assert.IsNull(TimeOf(timeline, console, info), "a row that comes back into view is not new");
            Assert.AreEqual(T(20), TimeOf(timeline, console, warning));
        }

        [Test]
        public void Align_AfterAClearTheRowsLeftTakeTheNewestArrivals()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            // Logged and cleared away before the pass, then logged again.
            timeline.Record(T(1), "Entering play mode", mainThread: true);
            timeline.Record(T(2), "Entering play mode", mainThread: true);
            var row = console.Log("Entering play mode");
            // Two messages since the previous pass, one entry: the first was cleared away.
            timeline.Align(console.View(), age: false);

            Assert.AreEqual(T(2), TimeOf(timeline, console, row));
        }

        [Test]
        public void ExpectClear_RowsAfterTheClearDoNotTakeEarlierArrivals()
        {
            var console = new FakeConsole { Visible = row => !row.Message.StartsWith("Ready", StringComparison.Ordinal) };
            var timeline = Listening(console);
            Log(timeline, console, "Ready", 1); // hidden, its arrival waits
            timeline.Align(console.View(), age: true);

            timeline.ExpectClear();
            console.Clear();
            console.Visible = _ => true;
            var after = Log(timeline, console, "Ready", 40);
            timeline.Align(console.View(), age: true);

            Assert.AreEqual(T(40), TimeOf(timeline, console, after));
        }

        [Test]
        public void Reset_ForgetsTimesAndWaitingArrivals()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var before = Log(timeline, console, "Tick", 1);
            timeline.Align(console.View(), age: false);
            timeline.Record(T(2), "Tick", mainThread: true);

            console.Clear();
            timeline.Reset();
            var after = Log(timeline, console, "Tick", 3);
            timeline.Align(console.View(), age: false);

            Assert.AreEqual(before, after, "the id was reused");
            Assert.AreEqual(T(3), TimeOf(timeline, console, after));
        }

        [Test]
        public void TryGetTime_RequiresTheSameFirstLineAndType()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var id = Log(timeline, console, "Tick", 1);
            timeline.Align(console.View(), age: false);

            Assert.IsTrue(timeline.TryGetTime(id, "Tick", Info, out _));
            Assert.IsFalse(timeline.TryGetTime(id, "Saved" + Stack, Info, out _));
            Assert.IsFalse(timeline.TryGetTime(id, "Tick", Warning, out _));
            Assert.IsFalse(timeline.TryGetTime(id + 1, "Tick", Info, out _));
        }

        [Test]
        public void Align_OnlyTheNewestTimedEntriesKeepTheirTime()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var first = Log(timeline, console, "Early warning", 1, Warning);
            timeline.Align(console.View(), age: false);
            var last = 0;
            for (var i = 0; i < ConsoleTimeline.StampCapacity; i++) last = Log(timeline, console, "Tick " + i, 2);
            timeline.Align(console.View(), age: false);

            Assert.IsNull(TimeOf(timeline, console, first), "older than the newest StampCapacity timed entries");
            Assert.AreEqual(T(2), TimeOf(timeline, console, first + 1));
            Assert.AreEqual(T(2), TimeOf(timeline, console, last));
        }

        [Test]
        public void Align_BurstLargerThanOnePassStaysUntimed([Values] bool tooManyArrivals)
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var count = ConsoleTimeline.ArrivalCapacity + 1;
            var ids = new List<int>();
            for (var i = 0; i < count; i++)
            {
                if (tooManyArrivals) timeline.Record(T(1), "Spam", mainThread: true);
                ids.Add(console.Log("Spam"));
            }
            if (!tooManyArrivals) timeline.Record(T(1), "Spam", mainThread: true);
            timeline.Align(console.View(), age: false);

            Assert.IsNull(TimeOf(timeline, console, ids[0]));
            Assert.IsNull(TimeOf(timeline, console, ids[count - 1]));

            var next = Log(timeline, console, "Spam", 2);
            timeline.Align(console.View(), age: false);
            Assert.AreEqual(T(2), TimeOf(timeline, console, next), "the next pass times new rows again");
        }

        [Test]
        public void Align_IdsOutOfOrderGiveNoTimes()
        {
            var timeline = new ConsoleTimeline();
            timeline.SkipExisting(new ConsoleTimeline.View { Rows = 0, Total = 0 });
            timeline.Record(T(1), "Tick", mainThread: true);
            timeline.Record(T(2), "Saved", mainThread: true);
            var rows = new[] { new ConsoleTimeline.Row(0, "Tick"), new ConsoleTimeline.Row(0, "Saved") };
            timeline.Align(new ConsoleTimeline.View { Rows = 2, Read = r => rows[r], Total = 2 }, age: false);

            Assert.IsFalse(timeline.TryGetTime(0, "Tick", Info, out _));
            Assert.IsFalse(timeline.TryGetTime(0, "Saved", Info, out _));
        }

        [Test]
        public void SerializeRestore_KeepsTimesAcrossADomainReload()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var a = Log(timeline, console, "Tick", 1);
            timeline.Align(console.View(), age: false);
            var state = timeline.Serialize();

            // Logged during the reload, while nothing listened.
            var during = console.Log("Reloading");
            var reloaded = new ConsoleTimeline();
            reloaded.Restore(state);
            reloaded.SkipExisting(console.View());
            var after = Log(reloaded, console, "Reloading", 5);
            reloaded.Align(console.View(), age: false);

            Assert.AreEqual(T(1), TimeOf(reloaded, console, a));
            Assert.IsNull(TimeOf(reloaded, console, during));
            Assert.AreEqual(T(5), TimeOf(reloaded, console, after));
        }

        [Test]
        public void Restore_ClearedDuringTheReloadDropsTheTimes()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            var a = Log(timeline, console, "Tick", 1);
            Log(timeline, console, "Saved", 2);
            timeline.Align(console.View(), age: false);
            var state = timeline.Serialize();

            console.Clear();
            var reused = console.Log("Tick");
            var reloaded = new ConsoleTimeline();
            reloaded.Restore(state);
            reloaded.SkipExisting(console.View());

            Assert.AreEqual(a, reused);
            Assert.IsNull(TimeOf(reloaded, console, reused));
        }

        [Test]
        public void Restore_UnreadableStateGivesNoTimes()
        {
            var timeline = new ConsoleTimeline();
            Assert.DoesNotThrow(() => timeline.Restore("not base64 at all"));
            Assert.DoesNotThrow(() => timeline.Restore(Convert.ToBase64String(new byte[] { 1, 0, 0 })));
            Assert.DoesNotThrow(() => timeline.Restore(""));
            Assert.IsFalse(timeline.TryGetTime(0, "Tick", Info, out _));
        }

        [Test]
        public void Record_IsSafeFromManyThreads()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            const int perThread = 200;
            var threads = Enumerable.Range(0, 4).Select(t => new Thread(() =>
            {
                for (var i = 0; i < perThread; i++) timeline.Record(T(t), "Worker " + t, mainThread: false);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            var ids = new List<int>();
            for (var t = 0; t < 4; t++)
                for (var i = 0; i < perThread; i++) ids.Add(console.Log("Worker " + t));

            timeline.Align(console.View(), age: false);

            Assert.That(ids.All(id => TimeOf(timeline, console, id).HasValue), "every row was paired");
        }

        [Test]
        public void HasWork_OnlyWhileArrivalsOrRowsWait()
        {
            var console = new FakeConsole();
            var timeline = Listening(console);
            Assert.IsFalse(timeline.HasWork);
            Log(timeline, console, "Tick", 1);
            Assert.IsTrue(timeline.HasWork);
            timeline.Align(console.View(), age: true);
            Assert.IsFalse(timeline.HasWork);
        }
    }
}

#endif
