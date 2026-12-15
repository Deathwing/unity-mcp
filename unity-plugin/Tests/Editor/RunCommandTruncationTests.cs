// RunCommandTruncationTests — a cut run_command result never
// reads as a complete one. Its report (resultTruncated, resultNote and
// resultTruncations with kept / originalCount / omitted) comes BEFORE `result`
// on every path — snippet, nested value, entry/args, Task<string[]>,
// record:false, a detached job's status, a timed-out Task's late result and
// the history entry — and an inline cut leaves the complete conversion in
// resultPath or says why there is none. A flat list of 1852 asset paths (the
// reported case) now arrives whole.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class RunCommandTruncationTests
    {
        private string _resultsDir;
        private string _previousStatusDir;
        private string _statusDir;

        [SetUp]
        public void SetUp()
        {
            _resultsDir = Path.Combine(Path.GetTempPath(), "unity-mcp-rc-results-" + Guid.NewGuid().ToString("N"));
            RunCommandTools.FullResultDirectory = _resultsDir;
            _previousStatusDir = StatusFileStore.Directory;
            _statusDir = Path.Combine(Path.GetTempPath(), "unity-mcp-rc-trunc-jobs-" + Guid.NewGuid().ToString("N"));
            StatusFileStore.Directory = _statusDir;
            JobRegistry.ResetForTests();
        }

        [TearDown]
        public void TearDown()
        {
            RunCommandTools.FullResultDirectory = null;
            JobRegistry.ResetForTests();
            StatusFileStore.Directory = _previousStatusDir;
            foreach (var dir in new[] { _resultsDir, _statusDir })
                try { Directory.Delete(dir, true); } catch { }
        }

        private static Dictionary<string, object> Args(params object[] kv)
        {
            var args = new Dictionary<string, object>();
            for (var i = 0; i + 1 < kv.Length; i += 2) args[(string)kv[i]] = kv[i + 1];
            return args;
        }

        private static object Call(params object[] kv) => ToolRegistry.Execute("run_command", Args(kv));

        /// <summary>Executes run_command inside a call context, as MCPServer does for request <paramref name="requestId"/>.</summary>
        private static object Execute(string requestId, bool detached, params object[] kv)
        {
            using (McpCancellation.Enter(requestId, new CancellationTokenSource(), detached, "run_command"))
                return ToolRegistry.Execute("run_command", Args(kv));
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

        private static IEnumerator WaitForJobState(string id, string state, double seconds = 30)
        {
            var watch = Stopwatch.StartNew();
            while ((string)JobRegistry.Describe(id)["state"] != state && watch.Elapsed.TotalSeconds < seconds) yield return null;
        }

        private static string Dump(Dictionary<string, object> r)
        {
            var text = MiniJSON.Serialize(r);
            return text.Length > 1500 ? text.Substring(0, 1500) + "…" : text;
        }

        private static Dictionary<string, object> D(object o) => (Dictionary<string, object>)o;
        private static List<object> L(object o) => (List<object>)o;

        private const string PathsExpr = "Enumerable.Range(0, 1852).Select(i => \"Assets/Spaceworks/Art/Environment/Props/Generated/Asset_\" + i.ToString(\"D5\") + \".prefab\")";

        /// <summary>1852 dependency rows: objects, so the per-collection cap (1000) cuts them.</summary>
        private const string RowsCode = "return new { root = \"Assets/Scenes/Main.unity\", deps = Enumerable.Range(0, 1852).Select(i => new { path = \"Assets/A\" + i + \".prefab\", size = i }).ToList() };";

        private const string Unit =
            "using System.Linq;\nusing System.Threading.Tasks;\n" +
            "public static class DepQuery {\n" +
            "  public static string[] Ids(int n) => Enumerable.Range(0, n).Select(i => \"id\" + i).ToArray();\n" +
            "  public static async Task<string[]> IdsAsync(int n) { await Task.Yield(); return Ids(n); }\n" +
            "  public static async Task<object> SlowRows(int n) { await Task.Delay(1500); return new { rows = Enumerable.Range(0, n).Select(i => new { i }).ToList() }; }\n" +
            "}";

        /// <summary>
        /// The report every cut result carries, ahead of the data: kept / originalCount /
        /// omitted for <paramref name="path"/> (kept &lt; 0: any), and the note naming them.
        /// </summary>
        private static Dictionary<string, object> AssertCutReport(Dictionary<string, object> r, string path, long kept, long original, string reason = "max elements")
        {
            Assert.AreEqual(true, r["success"], Dump(r));
            Assert.AreEqual(true, r["resultTruncated"], Dump(r));
            var keys = r.Keys.ToList();
            foreach (var key in new[] { "resultTruncated", "resultNote", "resultTruncations" })
                Assert.Less(keys.IndexOf(key), keys.IndexOf("result"), key + " comes before `result`: " + string.Join(",", keys));
            var json = MiniJSON.Serialize(r);
            Assert.Less(json.IndexOf("\"resultTruncated\"", StringComparison.Ordinal), json.IndexOf("\"result\":", StringComparison.Ordinal),
                "a reader of the head of the answer sees the cut before the data");

            var cut = L(r["resultTruncations"]).Cast<Dictionary<string, object>>().FirstOrDefault(t => (string)t["path"] == path);
            Assert.IsNotNull(cut, "no cut at " + path + ": " + Dump(r));
            Assert.AreEqual(reason, cut["reason"]);
            if (kept >= 0) Assert.AreEqual(kept, cut["kept"]);
            Assert.AreEqual(original, cut["originalCount"]);
            Assert.AreEqual(original - Convert.ToInt64(cut["kept"]), cut["omitted"], "counts survive a JSON round trip as numbers");
            var note = (string)r["resultNote"];
            StringAssert.StartsWith("PARTIAL result", note);
            StringAssert.Contains($"{path}: {cut["kept"]} of {original} entries kept", note);
            return cut;
        }

        /// <summary>The marker that ends the cut list carries the same counts.</summary>
        private static void AssertListMarker(List<object> list, long kept, long original)
        {
            Assert.AreEqual(kept + 1, list.Count);
            var marker = D(list[list.Count - 1]);
            Assert.IsTrue(marker.ContainsKey("$truncated"), MiniJSON.Serialize(marker));
            Assert.AreEqual(kept, marker["kept"]);
            Assert.AreEqual(original, marker["originalCount"]);
            Assert.AreEqual(original - kept, marker["omitted"]);
        }

        private static Dictionary<string, object> ReadFull(Dictionary<string, object> r)
        {
            var path = (string)r["resultPath"];
            Assert.IsTrue(File.Exists(path), path);
            return D(MiniJSON.Deserialize(File.ReadAllText(path)));
        }

        // ─── The reported case: 1852 asset paths ────────────────────

        [UnityTest]
        public IEnumerator A1852PathList_ComesBackWhole_FlatNestedOrInADictionary()
        {
            Dictionary<string, object> flat = null;
            yield return Await(Call("code", "return " + PathsExpr + ".ToArray();", "record", false), x => flat = x);
            Assert.AreEqual(true, flat["success"], Dump(flat));
            Assert.AreEqual(1852, L(flat["result"]).Count);
            Assert.IsTrue(L(flat["result"]).All(p => p is string), "only paths, no cut marker");
            Assert.IsFalse(flat.ContainsKey("resultTruncated"), Dump(flat));

            Dictionary<string, object> nested = null;
            yield return Await(Call("code", "var paths = " + PathsExpr + ".ToList();\nreturn new { count = paths.Count, dependencies = paths };", "record", false), x => nested = x);
            Assert.AreEqual(1852, L(D(nested["result"])["dependencies"]).Count, Dump(nested));
            Assert.IsFalse(nested.ContainsKey("resultTruncated"));

            Dictionary<string, object> dict = null;
            yield return Await(Call("code", "return new Dictionary<string, object> { { \"paths\", " + PathsExpr + ".ToList() } };", "record", false), x => dict = x);
            Assert.AreEqual(1852, L(D(dict["result"])["paths"]).Count, Dump(dict));
        }

        // ─── Cuts: report first, counts, complete file ──────────────

        [TestCase(false)]
        [TestCase(true)]
        public void LateFalseVerdictSurvivesBulkyRows(bool dictionary)
        {
            int enumerations = 0;
            IEnumerable<string> Rows()
            {
                if (++enumerations != 1) throw new InvalidOperationException("rows enumerated twice");
                for (int i = 0; i < 1000; i++) yield return new string('x', 512);
            }
            var rows = Rows();
            object report = dictionary
                ? (object)new Dictionary<string, object> { { "rows", rows }, { "allExecutedGatesPassed", false }, { "error", "two routes failed" } }
                : new { rows, allExecutedGatesPassed = false, error = "two routes failed" };
            var response = new Dictionary<string, object>();
            RunCommandTools.AddResult(response, report, true);
            var shown = D(response["result"]);
            Assert.AreEqual(false, shown["allExecutedGatesPassed"]);
            Assert.AreEqual("two routes failed", shown["error"]);
            Assert.AreEqual(true, response["resultTruncated"]);
            var file = ReadFull(response);
            Assert.AreEqual(true, file["complete"]);
            Assert.AreEqual(1000, L(D(file["result"])["rows"]).Count);
            Assert.AreEqual(1, enumerations);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LateVerdictSurvivesConversionNodeLimit(bool dictionary)
        {
            var rows = Enumerable.Range(0, 100).ToArray();
            object report = dictionary
                ? (object)new Dictionary<string, object> { { "rows", rows }, { "verdict", false } }
                : new { rows, verdict = false };
            var json = new JsonValue { MaxNodes = 8, PrioritizeRootScalars = true };
            var result = D(json.ToJson(report));
            Assert.AreEqual(false, result["verdict"]);
            var cut = D(L(result["rows"]).Last());
            Assert.AreEqual("size cap", cut["$truncated"]);
            Assert.AreEqual(100L, cut["originalCount"]);
            Assert.AreEqual(100L - (long)cut["kept"], cut["omitted"]);
        }

        [UnityTest]
        public IEnumerator ACutNestedArray_ReportsItsCountsFirst_AndTheCompleteResultIsInResultPath()
        {
            Dictionary<string, object> r = null;
            yield return Await(Call("code", RowsCode), x => r = x);
            AssertCutReport(r, "$.deps", 1000, 1852);
            AssertListMarker(L(D(r["result"])["deps"]), 1000, 1852);
            StringAssert.Contains("resultPath", (string)r["resultNote"]);
            Assert.IsFalse(r.ContainsKey("resultPathUnavailable"));
            Assert.AreEqual(true, r["resultPathComplete"], "the conversion itself was not cut");
            StringAssert.StartsWith(Path.GetFullPath(_resultsDir), Path.GetFullPath((string)r["resultPath"]));

            var full = ReadFull(r);
            Assert.AreEqual(true, full["complete"]);
            var deps = L(D(full["result"])["deps"]);
            Assert.AreEqual(1852, deps.Count);
            Assert.AreEqual("Assets/A1851.prefab", D(deps[1851])["path"]);

            // The history entry stays visibly partial — with the counts, ahead of its preview
            // (which never reaches the marker of a long list) — and points at the same file.
            var entry = D(D(Call("action", "get", "id", r["historyId"]))["entry"]);
            Assert.AreEqual(true, entry["resultTruncated"], MiniJSON.Serialize(entry));
            Assert.AreEqual(r["resultPath"], entry["resultPath"]);
            StringAssert.Contains("$.deps: 1000 of 1852 entries kept", (string)entry["resultNote"]);
            var entryKeys = entry.Keys.ToList();
            foreach (var key in new[] { "resultTruncated", "resultNote", "resultPath" })
                Assert.Less(entryKeys.IndexOf(key), entryKeys.IndexOf("resultPreview"), key + " comes before the preview: " + string.Join(",", entryKeys));
        }

        [UnityTest]
        public IEnumerator RecordFalse_SaysWhyThereIsNoCompleteCopy()
        {
            Dictionary<string, object> r = null;
            yield return Await(Call("code", RowsCode, "record", false), x => r = x);
            AssertCutReport(r, "$.deps", 1000, 1852);
            Assert.IsFalse(r.ContainsKey("resultPath"));
            Assert.AreEqual(RunCommandTools.NotRecordedReason, r["resultPathUnavailable"]);
            var note = (string)r["resultNote"];
            StringAssert.Contains("record:false", note);
            Assert.IsFalse(Directory.Exists(_resultsDir) && Directory.GetFiles(_resultsDir).Length > 0, "no resultPath file was written");
            // Only what record:false guarantees: a detached run's job status file still holds its response.
            foreach (var text in new[] { note, RunCommandTools.NotRecordedReason })
                StringAssert.DoesNotContain("off disk", text);
            StringAssert.Contains("not when the code or args hold secrets", note, "re-running with record:true is no advice for a secrets run");
        }

        [UnityTest]
        public IEnumerator FlatLists_AreBoundBySize_AndBeyond10000Entries_WithCountsAndAFile()
        {
            // Long paths: the ~200 KB budget ends the list long before 10 000 entries.
            Dictionary<string, object> big = null;
            yield return Await(Call("code", "return Enumerable.Range(0, 20000).Select(i => \"Assets/Some/Deep/Folder/Structure/With/A/Long/Name_\" + i.ToString(\"D6\") + \".asset\").ToList();"), x => big = x);
            var cut = AssertCutReport(big, "$", -1, 20000, "size cap");
            Assert.Greater(Convert.ToInt64(cut["kept"]), 1000L, "a flat list is not held to the 1000-entry cap");
            Assert.Less(Convert.ToInt64(cut["kept"]), 20000L);
            AssertListMarker(L(big["result"]), Convert.ToInt64(cut["kept"]), 20000);
            Assert.AreEqual(20000, L(ReadFull(big)["result"]).Count);

            // Short ids: the 10 000-entry cap for flat lists; entry/args mode.
            Dictionary<string, object> ids = null;
            yield return Await(Call("code", Unit, "raw", true, "entry", "DepQuery.Ids", "args", new List<object> { 12000L }), x => ids = x);
            AssertCutReport(ids, "$", RunCommandTools.InlineMaxStringElements, 12000);
            AssertListMarker(L(ids["result"]), RunCommandTools.InlineMaxStringElements, 12000);
            Assert.AreEqual(12000, L(ReadFull(ids)["result"]).Count);
        }

        [UnityTest]
        public IEnumerator ATaskOfStringArray_IsCutAndReported_LikeASynchronousResult()
        {
            Dictionary<string, object> r = null;
            yield return Await(Call("code", Unit, "raw", true, "entry", "DepQuery.IdsAsync", "args", new List<object> { 12000L }), x => r = x);
            AssertCutReport(r, "$", RunCommandTools.InlineMaxStringElements, 12000);
            Assert.AreEqual("id11999", L(ReadFull(r)["result"])[11999]);
        }

        // ─── Jobs ───────────────────────────────────────────────────

        [UnityTest]
        public IEnumerator ADetachedRun_KeepsTheReport_AheadOfTheData_InItsJobStatus()
        {
            const string id = "rc-trunc-detached";
            JobRegistry.Submit(id, "run_command", () => true, new Dictionary<string, object> { { "code", "x" } });
            Dictionary<string, object> r = null;
            yield return Await(Execute(id, true, "code", RowsCode), x => r = x);
            AssertCutReport(r, "$.deps", 1000, 1852);

            // What the server does with a detached call's response, and what unity_job status returns.
            JobRegistry.Complete(id, MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", r } }));
            var status = JobRegistry.Describe(id);
            Assert.AreEqual("completed", status["state"]);
            var result = D(status["result"]);
            AssertCutReport(result, "$.deps", 1000, 1852);
            AssertListMarker(L(D(result["result"])["deps"]), 1000, 1852);
            Assert.AreEqual(r["resultPath"], result["resultPath"]);
            Assert.AreEqual(1852, L(D(ReadFull(result)["result"])["deps"]).Count);
        }

        [UnityTest]
        public IEnumerator DetachedFiveRouteReceiptKeepsLateFalseVerdictAndCompleteExport()
        {
            const string id = "rc-trunc-five-routes";
            const string code = "return new { rows = Enumerable.Range(0, 5).Select(route => new { " +
                "route, passes = Enumerable.Range(0, 4).Select(pass => Enumerable.Range(0, 27000)) }), " +
                "allExecutedGatesPassed = false };";
            JobRegistry.Submit(id, "run_command", () => true, new Dictionary<string, object> { { "code", code } });
            Dictionary<string, object> response = null;
            yield return Await(Execute(id, true, "code", code), x => response = x);
            JobRegistry.Complete(id, MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", response } }));
            var terminal = D(JobRegistry.Describe(id)["result"]);
            Assert.AreEqual(false, D(terminal["result"])["allExecutedGatesPassed"]);
            Assert.AreEqual(true, terminal["resultTruncated"]);
            Assert.AreEqual(true, terminal["resultPathComplete"]);
            var file = ReadFull(terminal);
            Assert.AreEqual(true, file["complete"]);
            var routes = L(D(file["result"])["rows"]);
            Assert.AreEqual(5, routes.Count);
            var passes = L(D(routes[4])["passes"]);
            Assert.AreEqual(26999L, L(passes[3]).Last());
        }

        [UnityTest]
        public IEnumerator ATimedOutTask_SettlesWithTheReport_AndTheCompleteFile()
        {
            const string id = "rc-trunc-late";
            JobRegistry.Submit(id, "run_command", () => true, new Dictionary<string, object> { { "code", "x" } });
            Dictionary<string, object> timeout = null;
            yield return Await(Execute(id, true, "code", Unit, "raw", true, "entry", "DepQuery.SlowRows", "args", new List<object> { 1852L }, "timeoutMs", 200L), x => timeout = x);
            Assert.AreEqual("TIMEOUT", timeout["code"], Dump(timeout));
            JobRegistry.Complete(id, MiniJSON.Serialize(new Dictionary<string, object> { { "id", id }, { "result", timeout } }));

            yield return WaitForJobState(id, "completed");
            var done = JobRegistry.Describe(id);
            Assert.AreEqual("completed", done["state"], Dump(done));
            var result = D(done["result"]);
            AssertCutReport(result, "$.rows", 1000, 1852);
            Assert.AreEqual(true, result["settledAfterTimeout"]);
            Assert.AreEqual(1852, L(D(ReadFull(result)["result"])["rows"]).Count);
        }

        // ─── AddResult without a compile ────────────────────────────

        [Test]
        public void ByteLimitRemovesPartialFileAndReportsUnavailable()
        {
            long previous = RunCommandTools.MaxEncodedResultBytes;
            try
            {
                RunCommandTools.MaxEncodedResultBytes = 1000;
                var response = new Dictionary<string, object>();
                RunCommandTools.AddResult(response, Enumerable.Range(0, 2000), true);
                StringAssert.Contains("1000 bytes", (string)response["resultPathUnavailable"]);
                Assert.IsFalse(response.ContainsKey("resultPath"));
                Assert.IsEmpty(Directory.GetFiles(_resultsDir));
            }
            finally { RunCommandTools.MaxEncodedResultBytes = previous; }
        }

        [Test]
        public void PruningPreservesNewlyReturnedReceiptEvenWhenNeighborsSortAhead()
        {
            Directory.CreateDirectory(_resultsDir);
            var stamp = DateTime.UtcNow.AddMinutes(1);
            for (int i = 0; i < 20; i++)
            {
                var neighbor = Path.Combine(_resultsDir, "z-" + i + ".json");
                File.WriteAllText(neighbor, "{}");
                File.SetLastWriteTimeUtc(neighbor, stamp);
            }
            var response = new Dictionary<string, object>();
            RunCommandTools.AddResult(response, Enumerable.Range(0, 2000), true);
            Assert.AreEqual(true, ReadFull(response)["complete"]);
            Assert.AreEqual(20, Directory.GetFiles(_resultsDir, "*.json").Length);
        }

        [Test]
        public void AFailedWrite_IsExplained_NotSilent()
        {
            var blocker = _resultsDir + "-blocker";
            File.WriteAllText(blocker, "a file where the results directory would go");
            try
            {
                RunCommandTools.FullResultDirectory = Path.Combine(blocker, "results");
                var response = new Dictionary<string, object> { { "success", true } };
                RunCommandTools.AddResult(response, Enumerable.Range(0, 1500).Select(i => new { i }).ToList(), true);
                AssertCutReport(response, "$", 1000, 1500);
                Assert.IsFalse(response.ContainsKey("resultPath"));
                StringAssert.StartsWith("writing the complete copy failed", (string)response["resultPathUnavailable"]);
                StringAssert.Contains("No complete copy exists", (string)response["resultNote"]);
            }
            finally
            {
                File.Delete(blocker);
            }
        }

        [Test]
        public void ConversionCuts_MarkTheFileIncomplete_AndMarkersAloneAddNoNote()
        {
            // 40 nested lists (depth cap 32) next to 1500 rows (inline cap 1000).
            object deep = 1;
            for (var i = 0; i < 40; i++) deep = new List<object> { deep };
            var response = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(response, new Dictionary<string, object> { { "rows", Enumerable.Range(0, 1500).Select(i => new { i }).ToList() }, { "deep", deep } }, true);
            AssertCutReport(response, "$.rows", 1000, 1500);
            Assert.AreEqual(false, response["resultPathComplete"]);
            StringAssert.Contains("not converted at all", (string)response["resultNote"]);
            StringAssert.Contains("max depth", (string)response["resultNote"]);
            Assert.AreEqual(false, ReadFull(response)["complete"]);

            // A depth cut alone: nothing more to read elsewhere, so no file — but still a note.
            var depthOnly = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(depthOnly, deep, true);
            StringAssert.StartsWith("PARTIAL result: parts of the value were not converted at all", (string)depthOnly["resultNote"]);
            Assert.IsFalse(depthOnly.ContainsKey("resultPath"));
            Assert.IsFalse(depthOnly.ContainsKey("resultPathUnavailable"));

            // A reference cycle is marked, but nothing was cut: no note, no file.
            var self = new List<object> { 1 };
            self.Add(self);
            var cycle = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(cycle, self, true);
            Assert.AreEqual(true, cycle["resultTruncated"]);
            Assert.IsFalse(cycle.ContainsKey("resultNote"), MiniJSON.Serialize(cycle));
            Assert.IsFalse(cycle.ContainsKey("resultPath"));
            Assert.AreEqual("result", cycle.Keys.Last());
        }

        [Test]
        public void TheReportedCutsLeadWithTheInlineOnes_WhenConversionMarkersFillTheList()
        {
            // 25 unsupported values (more than the 20 reported) before a cut list.
            var value = new Dictionary<string, object>();
            for (var i = 0; i < 25; i++) value["p" + i.ToString("D2")] = new System.Threading.SemaphoreSlim(1);
            value["rows"] = Enumerable.Range(0, 1500).Select(i => new { i }).ToList();
            var response = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(response, value, false);
            AssertCutReport(response, "$.rows", 1000, 1500);
            Assert.AreEqual("$.rows", D(L(response["resultTruncations"])[0])["path"]);
            Assert.Greater((long)response["resultTruncationCount"], 20L);
        }

        // ─── JsonValue counts and the flat-list cap ─────────────────

        [Test]
        public void Shrink_KeepsFlatStringLists_ToTheirOwnCap_AndCountsEveryCut()
        {
            var inline = new JsonValue { MaxElements = 1000, MaxStringElements = 10_000, MaxBytes = 200_000 };
            var paths = Enumerable.Range(0, 1852).Select(i => (object)("Assets/P" + i)).ToList();
            Assert.AreEqual(1852, L(inline.Shrink(paths)).Count);
            Assert.IsFalse(inline.Truncated);

            // A list the full conversion already ended with a marker is still a flat list; the marker passes through.
            var fullMarker = new Dictionary<string, object> { { "$truncated", "max elements" }, { "kept", 1852L }, { "originalCount", 5000L }, { "omitted", 3148L } };
            var marked = L(inline.Shrink(new List<object>(paths) { fullMarker }));
            Assert.AreEqual(1853, marked.Count);
            Assert.AreSame(fullMarker, marked[1852]);
            Assert.IsFalse(inline.Truncated, "the inline copy cut nothing more");

            var rows = Enumerable.Range(0, 1500).Select(i => (object)new Dictionary<string, object> { { "i", (long)i } }).ToList();
            AssertListMarker(L(inline.Shrink(rows)), 1000, 1500);
            var record = inline.Truncations.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("$", record["path"]);
            Assert.AreEqual(1000L, record["kept"]);
            Assert.AreEqual(1500L, record["originalCount"]);
            Assert.AreEqual(500L, record["omitted"]);
            Assert.AreEqual("500 more", record["detail"]);

            var dict = D(inline.Shrink(Enumerable.Range(0, 1500).ToDictionary(i => "k" + i, i => (object)(long)i)));
            Assert.AreEqual("max elements", dict["$truncated"]);
            Assert.AreEqual(1000L, dict["$kept"]);
            Assert.AreEqual(1500L, dict["$originalCount"]);
            Assert.AreEqual(500L, dict["$omitted"]);

            // Without MaxStringElements a flat list keeps the container cap.
            var plain = new JsonValue { MaxElements = 1000, MaxBytes = 200_000 };
            AssertListMarker(L(plain.Shrink(paths)), 1000, 1852);

            // Paths with gaps (an unresolved GUID) are still a string list.
            var withNulls = new List<object>(paths) { null, "Assets/Last.prefab" };
            Assert.AreEqual(1854, L(inline.Shrink(withNulls)).Count);
        }

        [Test]
        public void NumberAndBoolLists_KeepTheContainerCap_OnlyStringListsGetTheirOwn()
        {
            // An accidental `return mesh.triangles;` or File.ReadAllBytes: 1000 numbers, not 10 000 (tokens).
            var ints = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(ints, Enumerable.Range(0, 50_000).ToArray(), true);
            AssertCutReport(ints, "$", RunCommandTools.InlineMaxElements, 50_000);
            AssertListMarker(L(ints["result"]), RunCommandTools.InlineMaxElements, 50_000);
            Assert.AreEqual(50_000, L(ReadFull(ints)["result"]).Count, "the complete list is in resultPath");

            var inline = new JsonValue { MaxElements = 1000, MaxStringElements = 10_000, MaxBytes = 200_000 };
            AssertListMarker(L(inline.Shrink(Enumerable.Range(0, 1500).Select(i => (object)(i % 2 == 0)).ToList())), 1000, 1500);
            AssertListMarker(L(inline.Shrink(Enumerable.Range(0, 1500).Select(i => (object)(double)i).ToList())), 1000, 1500);
            AssertListMarker(L(inline.Shrink(Enumerable.Range(0, 1500).Select(i => i == 7 ? (object)7L : "p" + i).ToList())), 1000, 1500);
        }

        [Test]
        public void ACollectionCutByTheConversionAndInline_ReportsItsRealSize_NotTheMarkerCount()
        {
            // 150 000 paths (GetAllAssetPaths in a big project): the conversion keeps 100 000, the inline copy 10 000.
            var response = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(response, Enumerable.Range(0, 150_000).Select(i => "p" + i).ToList(), true);
            var cut = AssertCutReport(response, "$", RunCommandTools.InlineMaxStringElements, 150_000);
            Assert.AreEqual(140_000L, cut["omitted"]);
            AssertListMarker(L(response["result"]), RunCommandTools.InlineMaxStringElements, 150_000);
            var note = (string)response["resultNote"];
            StringAssert.DoesNotContain("The complete result is in the file", note, "resultPath holds 100 000 of them");
            StringAssert.Contains("not complete either", note);
            Assert.AreEqual(false, response["resultPathComplete"]);
            var file = ReadFull(response);
            Assert.AreEqual(false, file["complete"]);
            var kept = L(file["result"]);
            Assert.AreEqual(100_001, kept.Count, "100 000 entries and the conversion's marker");
            Assert.AreEqual(150_000L, D(kept[100_000])["originalCount"]);

            // The same through JsonValue alone, for lists and dictionaries, counted and lazy.
            var full = new JsonValue { MaxElements = 2000 };
            var inline = new JsonValue { MaxElements = 1000 };
            var rows = full.ToJson(Enumerable.Range(0, 3000).Select(i => new { i }).ToList());
            AssertListMarker(L(inline.Shrink(rows)), 1000, 3000);
            var record = inline.Truncations.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual(3000L, record["originalCount"]);
            Assert.AreEqual("2000 more", record["detail"]);

            var dict = D(inline.Shrink(full.ToJson(Enumerable.Range(0, 3000).ToDictionary(i => "k" + i, i => i))));
            Assert.AreEqual(1000L, dict["$kept"]);
            Assert.AreEqual(3000L, dict["$originalCount"], "the conversion's $-keys are no entries");
            Assert.AreEqual(2000L, dict["$omitted"]);
            Assert.AreEqual(1000 + 4, dict.Count, "1000 entries and this cut's keys only");

            // Cut by the conversion exactly at the inline cap: nothing more is cut, its marker passes through.
            var exact = new JsonValue { MaxElements = 1000 }.ToJson(Enumerable.Range(0, 1500).Select(i => new { i }).ToList());
            AssertListMarker(L(inline.Shrink(exact)), 1000, 1500);
            Assert.IsFalse(inline.Truncated);
            var exactDict = D(inline.Shrink(new JsonValue { MaxElements = 1000 }.ToJson(Enumerable.Range(0, 1500).ToDictionary(i => "k" + i, i => i))));
            Assert.AreEqual(1500L, exactDict["$originalCount"]);
            Assert.IsFalse(inline.Truncated);

            // A lazy sequence has no originalCount: the inline cut reports what it kept, nothing invented.
            var lazy = new JsonValue { MaxElements = 2000 }.ToJson(Lazy(3000).Select(i => new { i }));
            var lazyShown = L(inline.Shrink(lazy));
            var marker = D(lazyShown[lazyShown.Count - 1]);
            Assert.AreEqual(1000L, marker["kept"]);
            Assert.IsFalse(marker.ContainsKey("originalCount"), MiniJSON.Serialize(marker));
        }

        private static IEnumerable<int> Lazy(int n)
        {
            for (var i = 0; i < n; i++) yield return i;
        }

        /// <summary>A lazy query whose lookup throws after <paramref name="n"/> items (a dependency query with one bad asset).</summary>
        private static IEnumerable<object> ThrowAfter(int n, Func<int, object> item)
        {
            for (var i = 0; i < n; i++) yield return item(i);
            throw new InvalidOperationException("lookup failed");
        }

        /// <summary>A dictionary whose enumeration throws after <c>n</c> entries (a collection changed under it).</summary>
        private sealed class ThrowingDictionary : Hashtable
        {
            private readonly int _n;

            public ThrowingDictionary(int n)
            {
                _n = n;
                for (var i = 0; i < n + 2; i++) this["k" + i] = i;
            }

            public override IDictionaryEnumerator GetEnumerator() => new Enumerator(_n);

            private sealed class Enumerator : IDictionaryEnumerator
            {
                private readonly int _n;
                private int _i = -1;

                public Enumerator(int n) { _n = n; }

                public bool MoveNext()
                {
                    if (++_i >= _n) throw new InvalidOperationException("collection was modified");
                    return true;
                }

                public void Reset() { _i = -1; }
                public DictionaryEntry Entry => new DictionaryEntry("k" + _i, _i);
                public object Key => Entry.Key;
                public object Value => Entry.Value;
                public object Current => Entry;
            }
        }

        /// <summary>A sequence that cannot even start: one value's error, nothing after it is lost.</summary>
        private sealed class ThrowingEnumerable : IEnumerable
        {
            public IEnumerator GetEnumerator() => throw new InvalidOperationException("no enumerator");
        }

        [Test]
        public void ASequenceThatThrows_CountsWhatItProduced_AndItsErrorMarkerIsNoEntry()
        {
            // 1852 paths, then the throw: a flat list of strings, whole, its error marker last.
            var paths = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(paths, ThrowAfter(1852, i => "Assets/P" + i), false);
            var shown = L(paths["result"]);
            Assert.AreEqual(1853, shown.Count, Dump(paths));
            Assert.IsTrue(shown.Take(1852).All(p => p is string));
            var errorMarker = D(shown[1852]);
            Assert.AreEqual("error", errorMarker["$truncated"]);
            Assert.AreEqual(1852L, errorMarker["kept"], "how many items came before the throw");
            Assert.IsFalse(errorMarker.ContainsKey("originalCount"), "nothing says how many would have come");
            var record = L(paths["resultTruncations"]).Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("error", record["reason"]);
            Assert.AreEqual(1852L, record["kept"]);
            // Nothing was cut to fit, but what came after the throw is missing: a PARTIAL note like any cut, ahead of `result`.
            StringAssert.StartsWith("PARTIAL result: enumerating stopped at an exception ($: threw after 1852 entries (InvalidOperationException: lookup failed)): the items after it are missing",
                (string)paths["resultNote"], Dump(paths));
            Assert.Less(paths.Keys.ToList().IndexOf("resultNote"), paths.Keys.ToList().IndexOf("result"));

            // Rows, cut inline: the real count is what the sequence produced (1500), not 1501.
            var rows = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(rows, ThrowAfter(1500, i => new { i }), false);
            AssertCutReport(rows, "$", 1000, 1500);
            AssertListMarker(L(rows["result"]), 1000, 1500);
            StringAssert.Contains("Also, enumerating stopped at an exception ($: threw after 1500 entries", (string)rows["resultNote"], "both the inline cut and the throw are named");

            // A dictionary whose enumeration throws: the entries before it stay ($kept), and the note says so.
            var dict = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(dict, new ThrowingDictionary(3), false);
            var cutDict = D(dict["result"]);
            Assert.AreEqual("error", cutDict["$truncated"], Dump(dict));
            Assert.AreEqual(3L, cutDict["$kept"]);
            StringAssert.StartsWith("PARTIAL result: enumerating stopped at an exception ($: threw after 3 entries", (string)dict["resultNote"], Dump(dict));

            // A single value whose getter threw is marked, but nothing after it is missing: no note.
            var single = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(single, new { ok = 1, bad = new ThrowingEnumerable() }, false);
            Assert.AreEqual(true, single["resultTruncated"], Dump(single));
            Assert.IsFalse(single.ContainsKey("resultNote"), Dump(single));

            // 12 000 short strings, then the throw: still a flat list (10 000 kept), counted exactly.
            var many = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(many, ThrowAfter(12_000, i => "p" + i), false);
            AssertCutReport(many, "$", RunCommandTools.InlineMaxStringElements, 12_000);
            AssertListMarker(L(many["result"]), RunCommandTools.InlineMaxStringElements, 12_000);
        }

        [Test]
        public void ARecordedRunWhoseEnumerationThrew_NeverCallsItsFileComplete()
        {
            // The file holds the 1500 the sequence produced, not what came after the throw: the
            // note, resultPathComplete and the file's own complete flag all say it is short.
            var recorded = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(recorded, ThrowAfter(1500, i => new { i }), true);
            Assert.IsTrue(recorded.ContainsKey("resultPath"), Dump(recorded));
            var note = (string)recorded["resultNote"];
            StringAssert.DoesNotContain("The complete result is in the file resultPath", note);
            StringAssert.Contains("More of it is in the file resultPath, which is not complete either (see below)", note);
            StringAssert.Contains("the items after it are missing, in resultPath too", note);
            Assert.AreEqual(false, recorded["resultPathComplete"], "no size cut, but items were lost");
            var file = ReadFull(recorded);
            Assert.AreEqual(false, file["complete"], "the file never says complete for data that lost items");
            Assert.AreEqual(1501, L(file["result"]).Count, "the 1500 it produced and the error marker");
            Assert.AreEqual("error", D(L(file["result"])[1500])["$truncated"]);

            // A dictionary that threw, cut inline: the same.
            var dict = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(dict, new ThrowingDictionary(1500), true);
            Assert.AreEqual(false, dict["resultPathComplete"], Dump(dict));
            Assert.AreEqual(false, ReadFull(dict)["complete"]);

            // Nothing lost in the conversion (only the inline copy was cut): the file is complete.
            var whole = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(whole, Enumerable.Range(0, 1500).Select(i => new { i }).ToList(), true);
            Assert.AreEqual(true, whole["resultPathComplete"], Dump(whole));
            Assert.AreEqual(true, ReadFull(whole)["complete"]);
        }

        [Test]
        public void ADictionaryThatThrows_CutInline_CountsWhatItProducedAsItsSize()
        {
            // Like a sequence that throws: the inline cut says 1000 of the 1500 it produced.
            var r = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(r, new ThrowingDictionary(1500), false);
            AssertCutReport(r, "$", 1000, 1500);
            var shown = D(r["result"]);
            Assert.AreEqual(1500L, shown["$originalCount"], Dump(r));
            Assert.AreEqual(500L, shown["$omitted"]);
            StringAssert.Contains("Also, enumerating stopped at an exception ($: threw after 1500 entries", (string)r["resultNote"]);
        }

        [Test]
        public void AThrowPastTheRecordCap_NeverLabelsAnotherValuesRecord()
        {
            // 20 single values whose enumerator cannot start fill the records; the throw after 5 has none of its own.
            var crowded = new List<object>();
            for (var i = 0; i < 20; i++) crowded.Add(new ThrowingEnumerable());
            crowded.Add(ThrowAfter(5, i => i));
            var json = new JsonValue();
            json.ToJson(crowded);
            Assert.AreEqual(1, json.EnumerationErrorCount);
            var records = json.Truncations.Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(20, records.Count);
            Assert.IsFalse(records.Any(t => t.ContainsKey("kept")), "a single value's error never reads as a throw after 5 entries");
            var r = new Dictionary<string, object> { { "success", true } };
            RunCommandTools.AddResult(r, crowded, false);
            StringAssert.DoesNotContain("$[19]: threw after", (string)r["resultNote"], Dump(r));
        }

        [Test]
        public void ToJson_CountsWhatItCan_ALazySequenceHasNoOriginalCount()
        {
            var json = new JsonValue { MaxElements = 3 };
            var counted = L(json.ToJson(Enumerable.Range(0, 10).ToArray()));
            AssertListMarker(counted, 3, 10);

            var lazy = L(json.ToJson(Lazy(10)));
            var marker = D(lazy[3]);
            Assert.AreEqual(3L, marker["kept"]);
            Assert.IsFalse(marker.ContainsKey("originalCount"), "a lazy sequence is never enumerated twice to count it");
            Assert.AreEqual(3L, json.Truncations.Cast<Dictionary<string, object>>().Single()["kept"]);

            var text = new JsonValue { MaxStringLength = 10 };
            text.ToJson(new string('x', 50));
            var cut = text.Truncations.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual(50L, cut["originalLength"]);
            Assert.AreEqual(10L, cut["keptLength"]);
        }
    }
}

#endif
