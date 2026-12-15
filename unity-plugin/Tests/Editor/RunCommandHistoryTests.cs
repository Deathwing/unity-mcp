// RunCommandHistoryTests — the run_command session history: ring buffer and
// size caps, persistence round trips (injected backing + real SessionState),
// entry shaping, and an end-to-end run → history → get → replay through the
// live tool (compiles a trivial snippet with the bundled Roslyn).

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditor;

using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class RunCommandHistoryTests
    {
        private Dictionary<string, string> _backing;

        [SetUp]
        public void SetUp() => _backing = new Dictionary<string, string>();

        private RunCommandHistoryStore NewStore(int capacity = 3, int maxChars = RunCommandHistoryStore.MaxTotalChars) =>
            new RunCommandHistoryStore("test", capacity, maxChars,
                k => _backing.TryGetValue(k, out var v) ? v : "",
                (k, v) => _backing[k] = v);

        private static Dictionary<string, object> Entry(string code, bool success) => new Dictionary<string, object>
        {
            { "code", code }, { "success", success }, { "mode", "snippet" },
        };

        // ─── Store ───────────────────────────────────────────────

        [Test]
        public void RingBuffer_EvictsOldest_AndListsNewestFirst()
        {
            var store = NewStore(3);
            var ids = Enumerable.Range(1, 5).Select(i => store.Add(Entry("return " + i + ";", i % 2 == 0))).ToList();
            CollectionAssert.AreEqual(new[] { "rc-1", "rc-2", "rc-3", "rc-4", "rc-5" }, ids);
            Assert.AreEqual(3, store.Count);
            Assert.IsNull(store.Get("rc-1"), "oldest evicted");
            Assert.IsNull(store.Get("rc-2"));
            Assert.IsNotNull(store.Get("rc-3"));
            Assert.IsNotNull(store.Get("5"), "bare number accepted");

            var all = store.Query(10, null, false).Select(e => e["id"]).ToList();
            CollectionAssert.AreEqual(new[] { "rc-5", "rc-4", "rc-3" }, all);
            var failed = store.Query(10, null, true).Select(e => e["id"]).ToList();
            CollectionAssert.AreEqual(new[] { "rc-5", "rc-3" }, failed);
            var queried = store.Query(10, "RETURN 4", false).Select(e => e["id"]).ToList();
            CollectionAssert.AreEqual(new[] { "rc-4" }, queried, "query is a case-insensitive substring");
            Assert.AreEqual(1, store.Query(1, null, false).Count, "limit");
        }

        [Test]
        public void RetentionReportsExactBoundsAndProvenEvictionsAcrossReload()
        {
            var store = NewStore(50);
            Assert.IsNull(store.Retention()["oldestUtc"]);
            Assert.IsNull(store.Retention()["newestId"]);
            Assert.AreEqual("neverRecordedThisSession", store.MissingReason("rc-1"));
            for (int i = 1; i <= 52; i++)
                store.Add(Entry("return " + i + ";", true));
            store.Reload();
            var retention = store.Retention();
            Assert.AreEqual(50, retention["maxEntries"]);
            Assert.AreEqual(1048576, retention["maxSerializedChars"]);
            Assert.AreEqual(1000, retention["maxPreviewChars"]);
            Assert.AreEqual("rc-3", retention["oldestId"]);
            Assert.AreEqual("rc-52", retention["newestId"]);
            Assert.AreEqual(store.Get("rc-3")["ts"], retention["oldestUtc"]);
            Assert.AreEqual(store.Get("52")["ts"], retention["newestUtc"]);
            Assert.AreEqual("evicted", store.MissingReason("rc-1"));
            Assert.AreEqual("evicted", store.MissingReason("2"));
            Assert.AreEqual("neverRecordedThisSession", store.MissingReason("53"));
            Assert.AreEqual("invalidId", store.MissingReason("unrelated"));
            store.Clear();
            Assert.AreEqual("noLongerRetained", store.MissingReason("rc-3"));
            Assert.IsNull(store.Retention()["oldestId"]);
            _backing.Clear();
            store.Reload();
            Assert.AreEqual("neverRecordedThisSession", store.MissingReason("3"));
        }

        [Test]
        public void Persistence_RoundTrips_AndIdsKeepCounting()
        {
            var a = NewStore(5);
            a.Add(Entry("return 1;", true));
            var second = a.Add(new Dictionary<string, object>
            {
                { "code", "return 2;" }, { "success", false }, { "args", new List<object> { 1L, "x", new Dictionary<string, object> { { "x", 1.5 } } } },
                { "durationMs", 42L },
            });
            Assert.IsTrue(_backing.ContainsKey("test") && _backing["test"].Length > 0, "persisted");

            var b = NewStore(5); // a fresh domain reading the same backing
            Assert.AreEqual(2, b.Count);
            var e = b.Get(second);
            Assert.AreEqual("return 2;", e["code"]);
            Assert.AreEqual(false, e["success"]);
            Assert.AreEqual(42L, Convert.ToInt64(e["durationMs"]));
            var args = (List<object>)e["args"];
            Assert.AreEqual("x", args[1]);
            Assert.AreEqual(1.5, Convert.ToDouble(((Dictionary<string, object>)args[2])["x"]), 1e-9);
            Assert.AreEqual("rc-3", b.Add(Entry("return 3;", true)), "sequence continues after reload");

            Assert.AreEqual(3, b.Clear());
            Assert.AreEqual(0, NewStore(5).Count, "clear persisted");
            Assert.AreEqual("rc-4", b.Add(Entry("return 4;", true)), "ids are never reused after clear");
        }

        [Test]
        public void Persistence_RealSessionState_RoundTrip()
        {
            const string key = "UnityMCP.Tests.RunCommandHistory";
            SessionState.EraseString(key);
            try
            {
                var store = new RunCommandHistoryStore(key, 5);
                var id = store.Add(Entry("return \"persisted\";", true));
                store.Reload(); // simulate a domain reload: memory gone, SessionState kept
                var e = store.Get(id);
                Assert.IsNotNull(e);
                Assert.AreEqual("return \"persisted\";", e["code"]);
                Assert.AreEqual(1, new RunCommandHistoryStore(key, 5).Count);
            }
            finally
            {
                SessionState.EraseString(key);
            }
        }

        [Test]
        public void TotalSizeBudget_EvictsOldest_ButKeepsNewest()
        {
            var store = NewStore(50, 4096);
            for (var i = 0; i < 10; i++) store.Add(Entry(new string('x', 1500) + i, true));
            Assert.Less(_backing["test"].Length, 4096 + 1700);
            Assert.GreaterOrEqual(store.Count, 1);
            Assert.IsNotNull(store.Get("rc-10"), "newest kept");
            Assert.IsNull(store.Get("rc-1"), "oldest evicted");
        }

        [Test]
        public void CorruptBacking_StartsEmpty()
        {
            _backing["test"] = "{not json";
            var store = NewStore(5);
            Assert.AreEqual(0, store.Count);
            Assert.AreEqual("rc-1", store.Add(Entry("return 1;", true)));
        }

        // ─── Entry shaping ───────────────────────────────────────

        [Test]
        public void BuildRequest_CapsCodeAndArgs()
        {
            var bigCode = new string('a', RunCommandHistoryStore.MaxCodeChars + 10);
            var e = RunCommandHistory.BuildRequest(bigCode, "C:/tmp/x.cs", false, new List<string> { "UnityEngine.UIElements" }, null,
                null, new List<string> { "FOO" }, false, 5000, true, "rc-1");
            Assert.AreEqual(true, e["codeTruncated"]);
            Assert.AreEqual(RunCommandHistoryStore.MaxCodeChars, ((string)e["code"]).Length);
            Assert.AreEqual((long)bigCode.Length, e["codeLength"]);
            Assert.AreEqual(RunCommandHistory.Hash(bigCode), e["codeHash"]);
            Assert.AreEqual("C:/tmp/x.cs", e["codePath"]);
            Assert.AreEqual(false, e["useProjectDefines"]);
            Assert.AreEqual(true, e["dryRun"]);
            Assert.AreEqual("rc-1", e["replayOf"]);
            CollectionAssert.AreEqual(new object[] { "FOO" }, (List<object>)e["defines"]);

            var hugeArgs = new List<object> { new string('z', RunCommandHistoryStore.MaxArgsJsonChars + 1) };
            var e2 = RunCommandHistory.BuildRequest("return 1;", null, true, null, "Run", hugeArgs, null, true, 1000, false, null);
            Assert.AreEqual(true, e2["argsOmitted"]);
            Assert.IsFalse(e2.ContainsKey("args"));
            Assert.AreEqual("raw", e2["mode"]);
            Assert.AreEqual("Run", e2["entry"]);
            Assert.IsFalse(e2.ContainsKey("codeTruncated"));
        }

        [Test]
        public void ApplyOutcome_SummarizesFailuresAndSuccesses()
        {
            var e = new Dictionary<string, object>();
            RunCommandHistory.ApplyOutcome(e, new Dictionary<string, object>
            {
                { "success", false }, { "code", "COMPILE_FAILED" }, { "error", "Compilation failed with 1 error(s)." }, { "compileMs", 120L },
                { "diagnostics", new List<object>
                    {
                        new Dictionary<string, object> { { "severity", "warning" }, { "code", "CS0168" }, { "message", "unused" } },
                        new Dictionary<string, object> { { "severity", "error" }, { "code", "CS0103" }, { "message", "The name 'x' does not exist" }, { "line", 3 } },
                    } },
            }, 150, new List<string> { "manage_undo undo" });
            Assert.AreEqual(false, e["success"]);
            Assert.AreEqual("COMPILE_FAILED", e["errorCode"]);
            Assert.AreEqual(150L, e["durationMs"]);
            Assert.AreEqual(120L, e["compileMs"]);
            CollectionAssert.AreEqual(new object[] { "CS0103 L3: The name 'x' does not exist" }, (List<object>)e["diagnostics"], "errors win over warnings");
            CollectionAssert.AreEqual(new object[] { "manage_undo undo" }, (List<object>)e["toolHints"]);

            var ok = new Dictionary<string, object>();
            RunCommandHistory.ApplyOutcome(ok, new Dictionary<string, object>
            {
                { "success", true }, { "result", new string('r', 5000) }, { "entry", "McpCommand.Run()" },
            }, 10, null);
            Assert.AreEqual(true, ok["success"]);
            Assert.AreEqual(RunCommandHistoryStore.MaxPreviewChars, ((string)ok["resultPreview"]).Length);
            Assert.AreEqual("McpCommand.Run()", ok["resolvedEntry"]);
            Assert.IsFalse(ok.ContainsKey("entry"), "the requested entry stays unset for snippet runs");
            Assert.IsFalse(ok.ContainsKey("toolHints"));
        }

        [Test]
        public void Summarize_ShowsFirstCodeLine()
        {
            var row = RunCommandHistory.Summarize(new Dictionary<string, object>
            {
                { "id", "rc-1" }, { "success", true }, { "code", "// comment\nusing UnityEngine.UIElements;\n\nvar go = new GameObject(\"A\");\nreturn go.name;" },
            });
            Assert.AreEqual("var go = new GameObject(\"A\");", row["codePreview"]);
            Assert.IsFalse(row.ContainsKey("code"), "history rows omit the full code");
        }

        // ─── End to end through the tool ─────────────────────────

        private static object Call(params object[] kv)
        {
            var args = new Dictionary<string, object>();
            for (var i = 0; i + 1 < kv.Length; i += 2) args[(string)kv[i]] = kv[i + 1];
            return ToolRegistry.Execute("run_command", args);
        }

        private static IEnumerator Await(object raw, Action<Dictionary<string, object>> onDone)
        {
            if (raw is Task<object> task)
            {
                var watch = Stopwatch.StartNew();
                while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(90)) yield return null;
                Assert.IsTrue(task.IsCompleted, "run_command did not finish within 90 s");
                raw = task.Result;
            }
            Assert.IsInstanceOf<Dictionary<string, object>>(raw);
            onDone((Dictionary<string, object>)raw);
        }

        private static string Describe(Dictionary<string, object> r) => MiniJSON.Serialize(r);

        [UnityTest]
        public IEnumerator Run_History_Get_Replay_RoundTrip()
        {
            Dictionary<string, object> first = null;
            yield return Await(Call("code", "return 6 * 7;"), r => first = r);
            Assert.AreEqual(true, first["success"], Describe(first));
            Assert.AreEqual(42L, Convert.ToInt64(first["result"]));
            Assert.IsFalse(first.ContainsKey("toolHints"), "plain arithmetic has no hints");
            var id = (string)first["historyId"];
            StringAssert.StartsWith("rc-", id);

            var history = (Dictionary<string, object>)Call("action", "history", "limit", 5L);
            Assert.AreEqual(true, history["success"]);
            var rows = (List<object>)history["entries"];
            var row = rows.Cast<Dictionary<string, object>>().FirstOrDefault(x => (string)x["id"] == id);
            Assert.IsNotNull(row, "the run is listed");
            Assert.AreEqual("return 6 * 7;", row["codePreview"]);
            Assert.AreEqual(true, row["success"]);

            var got = (Dictionary<string, object>)Call("action", "get", "id", id);
            Assert.AreEqual(true, got["success"], Describe(got));
            Assert.AreEqual("return 6 * 7;", ((Dictionary<string, object>)got["entry"])["code"]);
            Assert.AreEqual(true, got["replayable"]);

            var exported = (Dictionary<string, object>)Call("action", "export", "id", id);
            Assert.AreEqual("run-command-" + id + ".json", exported["suggestedFilename"]);
            Assert.AreEqual(Describe((Dictionary<string, object>)got["entry"]), Describe((Dictionary<string, object>)exported["entry"]));
            Assert.IsFalse(exported.ContainsKey("entries"));
            Assert.AreEqual("INVALID_ARGS", ((Dictionary<string, object>)Call("action", "export"))["code"]);

            Dictionary<string, object> replay = null;
            yield return Await(Call("action", "replay", "id", id), r => replay = r);
            Assert.AreEqual(true, replay["success"], Describe(replay));
            Assert.AreEqual(42L, Convert.ToInt64(replay["result"]));
            Assert.AreEqual(id, replay["replayOf"]);
            Assert.AreNotEqual(id, replay["historyId"]);
            var replayEntry = (Dictionary<string, object>)((Dictionary<string, object>)Call("action", "get", "id", replay["historyId"]))["entry"];
            Assert.AreEqual(id, replayEntry["replayOf"]);

            Dictionary<string, object> dry = null;
            yield return Await(Call("action", "replay", "id", id, "dryRun", true), r => dry = r);
            Assert.AreEqual(true, dry["success"], Describe(dry));
            Assert.AreEqual(true, dry["dryRun"], "dryRun override compiles only");

            var missing = (Dictionary<string, object>)Call("action", "get", "id", "rc-999999");
            Assert.AreEqual("OBJECT_NOT_FOUND", missing["code"]);
            Assert.IsTrue(missing.ContainsKey("recentIds"));
            Assert.AreEqual("neverRecordedThisSession", missing["missingReason"]);
            Assert.IsTrue(missing.ContainsKey("retention"));
            var noId = (Dictionary<string, object>)Call("action", "replay");
            Assert.AreEqual("INVALID_ARGS", noId["code"]);
        }

        [UnityTest]
        public IEnumerator Run_AttachesToolHints_AndRecordFalseSkipsHistory()
        {
            Dictionary<string, object> hinted = null;
            // dryRun: compile only — the snippet must never actually undo anything.
            yield return Await(Call("code", "UnityEditor.Undo.PerformUndo(); return null;", "dryRun", true), r => hinted = r);
            Assert.AreEqual(true, hinted["success"], Describe(hinted));
            var hints = (List<object>)hinted["toolHints"];
            var hint = (Dictionary<string, object>)hints[0];
            Assert.AreEqual("manage_undo", hint["tool"]);
            Assert.AreEqual("undo", hint["action"]);

            Dictionary<string, object> quiet = null;
            yield return Await(Call("code", "UnityEditor.Undo.PerformUndo(); return null;", "dryRun", true, "hints", false, "record", false), r => quiet = r);
            Assert.AreEqual(true, quiet["success"], Describe(quiet));
            Assert.IsFalse(quiet.ContainsKey("toolHints"), "hints:false hides them");
            Assert.IsFalse(quiet.ContainsKey("historyId"), "record:false skips the history");

            Dictionary<string, object> broken = null;
            yield return Await(Call("code", "return undefinedName;"), r => broken = r);
            Assert.AreEqual("COMPILE_FAILED", broken["code"]);
            var failedId = (string)broken["historyId"];
            var failedRows = (List<object>)((Dictionary<string, object>)Call("action", "history", "onlyFailed", true))["entries"];
            var failedRow = failedRows.Cast<Dictionary<string, object>>().First(x => (string)x["id"] == failedId);
            Assert.AreEqual("COMPILE_FAILED", failedRow["errorCode"]);
            var full = (Dictionary<string, object>)((Dictionary<string, object>)Call("action", "get", "id", failedId))["entry"];
            StringAssert.StartsWith("CS0103", (string)((List<object>)full["diagnostics"])[0]);
        }
    }
}

#endif
