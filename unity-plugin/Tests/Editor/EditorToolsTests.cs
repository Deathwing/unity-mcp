// EditorToolsTests — execute_menu_item (idempotent across domain reloads,
// structured errors for unknown/disabled items), read_console cursor
// bookkeeping (survives reloads, detects Clear on Play) and get_project_info.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class EditorToolsTests
    {
        private const string BumpPath = "Tools/UnityMcpTests/Bump Counter";
        private const string DisabledPath = "Tools/UnityMcpTests/Always Disabled";
        private static int s_Bumps;

        [MenuItem(BumpPath)]
        private static void Bump() => s_Bumps++;

        [MenuItem(DisabledPath)]
        private static void NeverRuns() => s_Bumps += 1000;

        [MenuItem(DisabledPath, true)]
        private static bool NeverRunsValidate() => false;

        private Func<string, string> _get;
        private Action<string, string> _set;
        private Action<string> _erase;
        private Dictionary<string, string> _store;

        [SetUp]
        public void SetUp()
        {
            s_Bumps = 0;
            _get = MenuInvocationLedger.Get;
            _set = MenuInvocationLedger.Set;
            _erase = MenuInvocationLedger.Erase;
            _store = new Dictionary<string, string>();
            MenuInvocationLedger.Get = k => _store.TryGetValue(k, out var v) ? v : null;
            MenuInvocationLedger.Set = (k, v) => _store[k] = v;
            MenuInvocationLedger.Erase = k => _store.Remove(k);
        }

        [TearDown]
        public void TearDown()
        {
            MenuInvocationLedger.Get = _get;
            MenuInvocationLedger.Set = _set;
            MenuInvocationLedger.Erase = _erase;
        }

        private static Dictionary<string, object> Exec(Dictionary<string, object> args) =>
            (Dictionary<string, object>)ToolRegistry.Execute("execute_menu_item", args);

        [Test]
        public void GetState_AnswersFromWorkerWhileMainThreadIsWaiting()
        {
            var args = new Dictionary<string, object> { { "action", "get_state" } };
            Assert.IsTrue(ToolRegistry.IsMainThreadFree("manage_editor", args));
            Assert.IsNull(SourceFreshness.ProbeOverride, "The production freshness reader must be exercised.");
            EditorStateSampler.SampleNow();
            var worker = System.Threading.Tasks.Task.Run(() => ToolRegistry.Execute("manage_editor", args));
            Assert.IsTrue(worker.Wait(TimeSpan.FromSeconds(5)), "get_state waited for an editor update.");
            var state = (Dictionary<string, object>)worker.GetAwaiter().GetResult();
            Assert.IsFalse(ToolError.IsError(state, out _), MiniJSON.Serialize(state));
            Assert.That(state, Contains.Key("state"));
            Assert.That(state, Contains.Key("isUpdating"));
        }

        // ── execute_menu_item ────────────────────────────────────────

        [Test]
        public void ArtifactObservation_ResetsOnEitherCounterAndOnEitherEndOfBusyInterval()
        {
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("manage_editor", "observe_artifact_quiescence", null).Class);
            var idle = new EditorTools.ArtifactSample(22, 5585, false, false);
            Assert.IsTrue(idle.QuietSince(idle));
            foreach (var change in new[]
            {
                new EditorTools.ArtifactSample(22, 8983, false, false),
                new EditorTools.ArtifactSample(23, 5585, false, false),
                new EditorTools.ArtifactSample(22, 5585, false, true),
                new EditorTools.ArtifactSample(22, 5585, true, false)
            })
            {
                Assert.IsFalse(change.QuietSince(idle));
                Assert.IsFalse(idle.QuietSince(change));
            }
        }

        [UnityTest]
        public System.Collections.IEnumerator ArtifactObservation_SamplesNativeCountersWithoutImportingPendingAsset()
        {
            var path = "Assets/__McpQuiescence_" + Guid.NewGuid().ToString("N") + ".txt";
            // The pending file and its missing meta are a witness for an unexpected refresh.
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                File.WriteAllText(path, "pending");
                var pending = (System.Threading.Tasks.Task<object>)EditorTools.ManageEditor(
                    new Dictionary<string, object> { { "action", "observe_artifact_quiescence" }, { "stableMs", 50 } });
                while (!pending.IsCompleted) yield return null;
                var result = (Dictionary<string, object>)pending.GetAwaiter().GetResult();
                Assert.AreEqual(true, result["quiescent"], MiniJSON.Serialize(result));
                Assert.GreaterOrEqual((int)result["samples"], 2);
                Assert.GreaterOrEqual((long)result["stableMs"], 50);
                Assert.That((Dictionary<string, object>)result["after"], Contains.Key("globalArtifactProcessedVersion"));
                Assert.IsFalse(File.Exists(path + ".meta"));
            }
            finally
            {
                File.Delete(path);
                File.Delete(path + ".meta");
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public void ExecuteMenuItem_InvokesAnExistingItem()
        {
            var r = Exec(new Dictionary<string, object> { { "menuPath", BumpPath } });
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual(true, r["success"]);
            Assert.AreEqual(1, s_Bumps);
        }

        [Test]
        public void ExecuteMenuItem_UnknownPath_IsObjectNotFoundWithDidYouMean()
        {
            var r = Exec(new Dictionary<string, object> { { "menuPath", "Tools/UnityMcpTests/Bump Countr" } });
            Assert.IsTrue(ToolError.IsError(r, out var code), MiniJSON.Serialize(r));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, code);
            Assert.AreEqual(BumpPath, r["didYouMean"], MiniJSON.Serialize(r));
            Assert.AreEqual(0, s_Bumps);
        }

        [Test]
        public void ExecuteMenuItem_DisabledItem_IsInvalidArgs()
        {
            LogAssert.ignoreFailingMessages = true;
            try
            {
                var r = Exec(new Dictionary<string, object> { { "menuPath", DisabledPath } });
                Assert.IsTrue(ToolError.IsError(r, out var code), MiniJSON.Serialize(r));
                Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
                StringAssert.Contains("disabled", (string)r["error"]);
                Assert.AreEqual(0, s_Bumps);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }
        }

        [Test]
        public void ExecuteMenuItem_ReSentRequest_AfterReload_DoesNotInvokeAgain()
        {
            // The first delivery recorded the invocation, then a domain reload
            // killed the call before it could answer; the bridge re-sends the
            // SAME request id. It must resume, not toggle the item again.
            Assert.AreEqual(MenuInvocationLedger.Outcome.Fresh,
                MenuInvocationLedger.Begin("req-menu-1", BumpPath, 300, DateTime.UtcNow.AddSeconds(-3), out _));

            using (McpCancellation.Enter("req-menu-1", new CancellationTokenSource()))
            {
                var r = Exec(new Dictionary<string, object> { { "menuPath", BumpPath } });
                Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
                Assert.AreEqual(true, r["resumedAfterDomainReload"]);
            }
            Assert.AreEqual(0, s_Bumps, "the menu item must not run a second time");
            Assert.IsNull(MenuInvocationLedger.Get(MenuInvocationLedger.KeyPrefix + "req-menu-1"), "completed requests leave no record");

            // A NEW request id invokes normally.
            using (McpCancellation.Enter("req-menu-2", new CancellationTokenSource()))
                Exec(new Dictionary<string, object> { { "menuPath", BumpPath } });
            Assert.AreEqual(1, s_Bumps);
        }

        [Test]
        public void MenuInvocationLedger_FreshReplayAndUntracked()
        {
            var now = DateTime.UtcNow;
            Assert.AreEqual(MenuInvocationLedger.Outcome.Untracked, MenuInvocationLedger.Begin(null, "Edit/Play", 30, now, out _));
            Assert.AreEqual(MenuInvocationLedger.Outcome.Fresh, MenuInvocationLedger.Begin("a", "Edit/Play Mode/Play", 30, now, out _));
            Assert.AreEqual(MenuInvocationLedger.Outcome.Replay, MenuInvocationLedger.Begin("a", "Edit/Play Mode/Play", 30, now.AddSeconds(4), out var prior));
            Assert.AreEqual("Edit/Play Mode/Play", prior.MenuPath);
            Assert.AreEqual(30, prior.TimeoutSeconds);
            Assert.AreEqual(now.Ticks, prior.InvokedUtc.Ticks);
            Assert.AreEqual(MenuInvocationLedger.Outcome.Fresh, MenuInvocationLedger.Begin("b", "Edit/Play Mode/Play", 30, now, out _), "other request ids are independent");
            Assert.AreEqual(MenuInvocationLedger.Outcome.Fresh, MenuInvocationLedger.Begin("a", "File/Save", 30, now, out _), "a different item under the same id is not a replay");
            MenuInvocationLedger.Complete("a");
            Assert.AreEqual(MenuInvocationLedger.Outcome.Fresh, MenuInvocationLedger.Begin("a", "File/Save", 30, now, out _));
            Assert.AreEqual(MenuInvocationLedger.Outcome.Fresh, MenuInvocationLedger.Begin("a", "File/Save", 30, now.AddHours(2), out _), "an ancient record is not a replay");
        }

        [Test]
        public void MenuCatalog_StripsShortcutsAndSuggests()
        {
            Assert.AreEqual("Tools/Do It", MenuCatalog.StripShortcut("Tools/Do It %#d"));
            Assert.AreEqual("Tools/Do It", MenuCatalog.StripShortcut("Tools/Do It _g"));
            Assert.AreEqual("Tools/Do It Now", MenuCatalog.StripShortcut("Tools/Do It Now"));
            var known = new List<string> { "Edit/Play Mode/Play", "Edit/Play Mode/Pause", "File/Save", "File/Save As...", "Edit/Copy" };
            Assert.AreEqual("Edit/Play Mode/Play", MenuCatalog.Suggest("Edit/Pley", known, 3).FirstOrDefault(), "a near-miss leaf beats an unrelated sibling");
            Assert.AreEqual("Edit/Play Mode/Play", MenuCatalog.Suggest("Edit/Play", known, 3).FirstOrDefault());
            Assert.AreEqual("File/Save", MenuCatalog.Suggest("File/Sav", known, 3).FirstOrDefault());
            Assert.IsTrue(MenuCatalog.Contains(known, "file/save"));
        }

        // ── read_console cursor ─────────────────────────────────────

        [Test]
        public void ConsoleCursor_ClearOnPlayAfterReload_ResetsAStaleCursor()
        {
            // Reported repro: lastIndex 845 in session 0, then play (Clear on
            // Play + domain reload) → 10 entries. Must be a reset, not "nothing new".
            var before = new ConsoleCursor.State { Session = 0, LastSeenCount = 846, FirstFingerprint = "0:old first" };
            var d = ConsoleCursor.Evaluate(before, 10, "0:new first", afterIndex: 845, requestedSession: 0);
            Assert.IsTrue(d.Cleared);
            Assert.IsTrue(d.CursorReset);
            Assert.AreEqual(1, d.State.Session);
            Assert.AreEqual(10, d.State.LastSeenCount);
        }

        [Test]
        public void ConsoleCursor_ClearThatGrewPastTheOldCount_IsDetectedByFirstEntry()
        {
            var before = new ConsoleCursor.State { Session = 3, LastSeenCount = 5, FirstFingerprint = "0:A" };
            var d = ConsoleCursor.Evaluate(before, 50, "0:B", afterIndex: 4, requestedSession: 3);
            Assert.IsTrue(d.Cleared);
            Assert.AreEqual(4, d.State.Session);
            Assert.IsTrue(d.CursorReset);
        }

        [Test]
        public void ConsoleCursor_NormalGrowth_KeepsTheCursor()
        {
            var before = new ConsoleCursor.State { Session = 2, LastSeenCount = 5, FirstFingerprint = "0:A" };
            var d = ConsoleCursor.Evaluate(before, 9, "0:A", afterIndex: 4, requestedSession: 2);
            Assert.IsFalse(d.Cleared);
            Assert.IsFalse(d.CursorReset);
            Assert.AreEqual(2, d.State.Session);

            var noNews = ConsoleCursor.Evaluate(d.State, 9, "0:A", afterIndex: 8, requestedSession: 2);
            Assert.IsFalse(noNews.CursorReset, "afterIndex == count-1 just means nothing new");

            var pastEnd = ConsoleCursor.Evaluate(d.State, 9, "0:A", afterIndex: 9, requestedSession: 2);
            Assert.IsTrue(pastEnd.CursorReset, "a cursor past the end can only predate a clear");

            var noSession = ConsoleCursor.Evaluate(d.State, 9, "0:A", afterIndex: 4, requestedSession: -1);
            Assert.IsFalse(noSession.CursorReset);
        }

        [Test]
        public void ConsoleCursor_PersistsInSessionState()
        {
            var saved = ConsoleCursor.Load();
            try
            {
                ConsoleCursor.Save(new ConsoleCursor.State { Session = 41, LastSeenCount = 7, FirstFingerprint = "1:x" });
                var loaded = ConsoleCursor.Load();
                Assert.AreEqual(41, loaded.Session);
                Assert.AreEqual(7, loaded.LastSeenCount);
                Assert.AreEqual("1:x", loaded.FirstFingerprint);
            }
            finally
            {
                ConsoleCursor.Save(saved);
            }
        }

        [Test]
        public void ReadConsole_RefreshOptOutLeavesExternalFileUnimported()
        {
            var path = $"Assets/ConsoleRefresh-{Guid.NewGuid():N}.txt";
            try
            {
                File.WriteAllText(path, "pending import");
                var args = new Dictionary<string, object> { { "refreshAssets", false }, { "count", 1 } };
                var result = (Dictionary<string, object>)ToolRegistry.Execute("read_console", args);
                Assert.That(result.ContainsKey("groundTruth"), Is.True, MiniJSON.Serialize(result));
                Assert.That(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets), Is.Empty);

                args.Remove("refreshAssets");
                ToolRegistry.Execute("read_console", args);
                Assert.That(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets), Is.Not.Empty);
            }
            finally
            {
                if (!AssetDatabase.DeleteAsset(path) && File.Exists(path)) File.Delete(path);
            }
        }

        [Test]
        public void ReadConsole_StaleSessionCursor_ReturnsCursorResetFromIndexZero()
        {
            Debug.Log("[EditorToolsTests] cursor probe");
            var first = (Dictionary<string, object>)ToolRegistry.Execute("read_console", new Dictionary<string, object> { { "count", 5 } });
            var session = Convert.ToInt32(first["session"]);
            var r = (Dictionary<string, object>)ToolRegistry.Execute("read_console", new Dictionary<string, object>
            {
                { "afterIndex", 1_000_000 }, { "session", session }, { "count", 3 }
            });
            Assert.AreEqual(true, r["cursorReset"], MiniJSON.Serialize(r));
            var entries = (List<object>)r["entries"];
            Assert.IsTrue(entries.Count > 0);
            // Entry 0 itself may be filtered (compile-timing noise), so compare
            // with the first entry a full read returns.
            var all = (Dictionary<string, object>)ToolRegistry.Execute("read_console", new Dictionary<string, object> { { "count", 100000 } });
            var firstIndex = ((Dictionary<string, object>)((List<object>)all["entries"])[0])["index"];
            Assert.AreEqual(firstIndex, ((Dictionary<string, object>)entries[0])["index"], "entries start at the beginning of the console after a reset");
        }

        private static Dictionary<string, object> ConsoleEntry(string probe)
        {
            var r = (Dictionary<string, object>)ToolRegistry.Execute("read_console", new Dictionary<string, object>
            {
                { "contains", probe }, { "refreshAssets", false }, { "count", 5 }
            });
            var entries = (List<object>)r["entries"];
            Assert.That(entries.Count, Is.LessThanOrEqualTo(1), MiniJSON.Serialize(r));
            return entries.Count == 1 ? (Dictionary<string, object>)entries[0] : null;
        }

        private static DateTime LoggedTime(Dictionary<string, object> entry)
        {
            Assert.That(entry.ContainsKey("time"), Is.True, MiniJSON.Serialize(entry));
            var time = DateTime.Parse((string)entry["time"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            Assert.AreEqual(DateTimeKind.Utc, time.Kind, (string)entry["time"]);
            return time;
        }

        [Test]
        public void ReadConsole_EntryCarriesTheUtcTimeItWasLogged()
        {
            var probe = "[EditorToolsTests] time probe " + Guid.NewGuid().ToString("N");
            var before = DateTime.UtcNow;
            Debug.Log(probe);
            var after = DateTime.UtcNow;

            var entry = ConsoleEntry(probe);
            Assert.IsNotNull(entry, "the probe reached the console");
            Assert.That(LoggedTime(entry), Is.InRange(before, after));
        }

        [UnityTest]
        public System.Collections.IEnumerator ReadConsole_WarningFromAnotherThreadKeepsItsOwnTime()
        {
            var probe = "[EditorToolsTests] worker time probe " + Guid.NewGuid().ToString("N");
            DateTime before = default, after = default;
            var worker = new Thread(() =>
            {
                before = DateTime.UtcNow;
                Debug.LogWarning(probe);
                after = DateTime.UtcNow;
            });
            worker.Start();
            worker.Join();
            // The main thread stays busy well past the log call, as a long import or test would.
            Thread.Sleep(1500);

            Dictionary<string, object> entry = null;
            for (var frame = 0; frame < 300 && entry == null; frame++)
            {
                entry = ConsoleEntry(probe);
                if (entry == null) yield return null;
            }
            Assert.IsNotNull(entry, "the worker's warning reached the console");
            Assert.That(LoggedTime(entry), Is.InRange(before, after), "the time of the log call, not of the main thread's next look");
        }

        // ── get_project_info ────────────────────────────────────────

        [Test]
        public void GetProjectInfo_ProjectPathIsTheProjectRoot()
        {
            var r = (Dictionary<string, object>)ToolRegistry.Execute("manage_editor", new Dictionary<string, object> { { "action", "get_project_info" } });
            var projectPath = (string)r["projectPath"];
            Assert.AreEqual(Application.dataPath, r["assetsPath"]);
            Assert.IsFalse(projectPath.EndsWith("/Assets", StringComparison.Ordinal), projectPath);
            Assert.IsTrue(Directory.Exists(Path.Combine(projectPath, "ProjectSettings")), projectPath);
        }
    }
}

#endif
