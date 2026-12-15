// RunCommandResultTests — run_command end to end (compiles with the bundled
// Roslyn): structured results (anonymous objects, Task<DTO>, uint, nested
// float arrays, the depth that used to be cut), cuts with a full-result file,
// lazy results that throw, engine objects kept small, reflection-wrapped and
// async exceptions with their real cause and chain, cooperative cancels,
// locale-independent IO error facts, and the warning for JsonUtility on
// command-declared types.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class RunCommandResultTests
    {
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

        private static string Dump(Dictionary<string, object> r) => MiniJSON.Serialize(r);
        private static Dictionary<string, object> D(object o) => (Dictionary<string, object>)o;
        private static List<object> L(object o) => (List<object>)o;

        // ─── Results ────────────────────────────────────────────────

        [UnityTest]
        public IEnumerator AnonymousResult_WithUintAndNestedFloatArrays_IsTypedJson()
        {
            Dictionary<string, object> r = null;
            yield return Await(Call("code", "return new { a = 1u, rows = new[] { new { v = new float[] { 1.5f, 1.0000001f } } }, methods = new[] { \"A\", \"B\" } };", "record", false), x => r = x);
            Assert.AreEqual(true, r["success"], Dump(r));
            var result = D(r["result"]);
            Assert.AreEqual(1L, result["a"]);
            var v = L(D(L(result["rows"])[0])["v"]);
            Assert.AreEqual(1.5, v[0]);
            Assert.AreEqual(1.0000001, (double)v[1], 0);
            CollectionAssert.AreEqual(new object[] { "A", "B" }, L(result["methods"]));
            Assert.IsFalse(r.ContainsKey("resultTruncated"), Dump(r));
            StringAssert.Contains("\"a\":1,", MiniJSON.Serialize(result), "a uint is a JSON number");
        }

        [UnityTest]
        public IEnumerator DeepReports_PastTheOldDepthFour_KeepTheirMeasurements()
        {
            const string code =
                "var pose = new Dictionary<string, object> { { \"state\", \"Run\" }, { \"size\", new Dictionary<string, object> { { \"x\", 1.25f } } } };\n" +
                "var runner = new Dictionary<string, object> { { \"validation\", new Dictionary<string, object> { { \"poses\", new List<object> { pose, pose } } } } };\n" +
                "var variants = new List<object> { new Dictionary<string, object> { { \"castBounds\", new Dictionary<string, object> { { \"min\", new float[] { -1f, 0f, 2f } } } } } };\n" +
                "return new Dictionary<string, object> { { \"runner\", runner }, { \"variants\", variants } };";
            Dictionary<string, object> r = null;
            yield return Await(Call("code", code, "record", false), x => r = x);
            Assert.AreEqual(true, r["success"], Dump(r));
            var result = D(r["result"]);
            var poses = L(D(D(result["runner"])["validation"])["poses"]);
            Assert.AreEqual(2, poses.Count);
            Assert.AreEqual(1.25, D(D(poses[1])["size"])["x"], "result → runner → validation → poses[i] → size.x is a number");
            var min = L(D(D(L(result["variants"])[0])["castBounds"])["min"]);
            CollectionAssert.AreEqual(new object[] { -1.0, 0.0, 2.0 }, min);
        }

        [UnityTest]
        public IEnumerator TaskOfDto_FromARawEntry_ReturnsItsFields()
        {
            const string code =
                "using System.Collections.Generic;\nusing System.Threading.Tasks;\n" +
                "public class SmokeReport { public bool passed; public string error; public List<string> checks = new List<string>(); public int Count { get; set; } }\n" +
                "public static class McpCommand {\n" +
                "  public static async Task<SmokeReport> Run() { await Task.Yield(); return new SmokeReport { passed = true, checks = { \"a\", \"b\" }, Count = 2 }; }\n" +
                "}";
            Dictionary<string, object> r = null;
            yield return Await(Call("code", code, "raw", true, "record", false), x => r = x);
            Assert.AreEqual(true, r["success"], Dump(r));
            var report = D(r["result"]);
            Assert.AreEqual(true, report["passed"]);
            CollectionAssert.AreEqual(new object[] { "a", "b" }, L(report["checks"]));
            Assert.AreEqual(2L, report["Count"]);
        }

        [UnityTest]
        public IEnumerator LargeResults_AreCut_WithMarkers_AndTheFullResultIsKeptInAFile()
        {
            // Rows of objects: the per-collection cap (only a flat list of strings gets its own, larger one; see RunCommandTruncationTests).
            const string rows = "return Enumerable.Range(0, 3000).Select(i => new { i }).ToList();";
            Dictionary<string, object> r = null;
            yield return Await(Call("code", rows), x => r = x);
            Assert.AreEqual(true, r["success"], Dump(r));
            var list = L(r["result"]);
            Assert.AreEqual(RunCommandTools.InlineMaxElements + 1, list.Count);
            Assert.AreEqual("max elements", D(list[list.Count - 1])["$truncated"]);
            Assert.AreEqual(true, r["resultTruncated"]);
            Assert.AreEqual("$", D(L(r["resultTruncations"])[0])["path"]);
            var path = (string)r["resultPath"];
            try
            {
                Assert.IsTrue(File.Exists(path), path);
                var full = D(MiniJSON.Deserialize(File.ReadAllText(path)));
                Assert.AreEqual(3000, L(full["result"]).Count);
                Assert.AreEqual(true, full["complete"]);
            }
            finally
            {
                try { File.Delete(path); } catch { }
            }

            Dictionary<string, object> secret = null;
            yield return Await(Call("code", rows, "record", false), x => secret = x);
            Assert.AreEqual(true, secret["resultTruncated"]);
            Assert.IsFalse(secret.ContainsKey("resultPath"), "record:false writes nothing to disk");
            Assert.AreEqual(RunCommandTools.NotRecordedReason, secret["resultPathUnavailable"]);
        }

        [UnityTest]
        public IEnumerator ALazyResultThatThrows_StaysASuccess_WithAnErrorMarker_AndItsLogs()
        {
            const string code = "Debug.Log(\"before\");\nreturn Enumerable.Range(0, 3).Select(i => i < 2 ? i : throw new InvalidOperationException(\"lazy\"));";
            Dictionary<string, object> r = null;
            yield return Await(Call("code", code, "record", false), x => r = x);
            Assert.AreEqual(true, r["success"], Dump(r));
            var list = L(r["result"]);
            Assert.AreEqual(0L, list[0]);
            Assert.AreEqual(1L, list[1]);
            Assert.AreEqual("error", D(list[2])["$truncated"]);
            StringAssert.Contains("lazy", (string)D(list[2])["detail"]);
            Assert.AreEqual(true, r["resultTruncated"]);
            Assert.IsTrue(L(r["logs"]).Cast<Dictionary<string, object>>().Any(l => (string)l["message"] == "before"));
        }

        [UnityTest]
        public IEnumerator AnEngineObject_StaysSmall_AndSaysWhatWasNotExpanded()
        {
            const string code =
                "using UnityEngine.UIElements;\n" +
                "var root = new VisualElement { name = \"lane-root\" };\n" +
                "for (var i = 0; i < 30; i++) { var c = new VisualElement { name = \"c\" + i }; c.Add(new Label(\"x\")); root.Add(c); }\n" +
                "return new { root, first = root[0], count = root.childCount };";
            Dictionary<string, object> r = null;
            yield return Await(Call("code", code, "record", false), x => r = x);
            Assert.AreEqual(true, r["success"], Dump(r));
            var json = Dump(r);
            Assert.Less(json.Length, 20_000, json.Substring(0, Math.Min(1000, json.Length)));
            var result = D(r["result"]);
            Assert.AreEqual(30L, result["count"]);
            Assert.AreEqual("VisualElement", D(result["root"])["$type"]);
            StringAssert.Contains("lane-root", (string)D(result["root"])["$value"]);
            StringAssert.Contains("c0", (string)D(result["first"])["$value"]);
            Assert.IsTrue(L(r["resultTruncations"]).Cast<Dictionary<string, object>>().Any(t => (string)t["reason"] == "engine object" && (string)t["path"] == "$.root"), json);
        }

        // ─── Exceptions ─────────────────────────────────────────────

        private const string BoomUnit =
            "using System;\nusing System.Reflection;\nusing System.Threading.Tasks;\n" +
            "public static class McpCommand {\n" +
            "  public static void Boom() { throw new InvalidOperationException(\"real cause\"); }\n" +
            "  public static object Run() { typeof(McpCommand).GetMethod(\"Boom\").Invoke(null, null); return null; }\n" +
            "  public static async Task<object> RunAsync() { await Task.Yield(); typeof(McpCommand).GetMethod(\"Boom\").Invoke(null, null); return null; }\n" +
            "}";

        [UnityTest]
        public IEnumerator AReflectionWrappedFailure_ReportsTheRealCause_AndTheChain()
        {
            Dictionary<string, object> r = null;
            yield return Await(Call("code", BoomUnit, "raw", true, "entry", "McpCommand.Run"), x => r = x);
            Assert.AreEqual(false, r["success"], Dump(r));
            Assert.AreEqual("TOOL_ERROR", r["code"]);
            StringAssert.Contains("InvalidOperationException: real cause", (string)r["error"]);
            Assert.AreEqual("System.InvalidOperationException", r["exceptionType"]);
            StringAssert.Contains("Boom", (string)r["stackTrace"]);
            var chain = L(r["exceptionChain"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual("System.Reflection.TargetInvocationException", chain[0]["type"]);
            StringAssert.Contains("Run", (string)chain[0]["stackTrace"], "the wrapper keeps its own call site");
            Assert.AreEqual("System.InvalidOperationException", chain[chain.Count - 1]["type"]);

            var entry = D(D(Call("action", "get", "id", r["historyId"]))["entry"]);
            StringAssert.Contains("InvalidOperationException: real cause", (string)entry["error"], "the history shows the real cause");
        }

        [UnityTest]
        public IEnumerator AnAsyncFailure_WrappedByReflection_ReportsTheRealCause()
        {
            Dictionary<string, object> r = null;
            yield return Await(Call("code", BoomUnit, "raw", true, "entry", "McpCommand.RunAsync", "record", false), x => r = x);
            Assert.AreEqual(false, r["success"], Dump(r));
            StringAssert.Contains("InvalidOperationException: real cause", (string)r["error"]);
            var chain = L(r["exceptionChain"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual("System.Reflection.TargetInvocationException", chain[0]["type"], "the Task's own AggregateException is not part of the chain");
        }

        [UnityTest]
        public IEnumerator ACooperativeCancel_IsReportedAsCanceled_FromSyncAndAsyncCode()
        {
            const string unit =
                "using System.Threading.Tasks;\n" +
                "public static class McpCommand {\n" +
                "  public static object Run() { UnityMCP.McpCancellation.ThrowIfCancellationRequested(); return 1; }\n" +
                "  public static async Task<object> RunAsync() { await Task.Yield(); UnityMCP.McpCancellation.ThrowIfCancellationRequested(); return 1; }\n" +
                "}";
            foreach (var entry in new[] { "McpCommand.Run", "McpCommand.RunAsync" })
            {
                var cts = new System.Threading.CancellationTokenSource();
                cts.Cancel();
                object raw;
                // The call context flows into the run's awaits; the scope only has to cover the start.
                using (McpCancellation.Enter("req-cancel-" + entry, cts))
                    raw = Call("code", unit, "raw", true, "entry", entry, "record", false);
                Dictionary<string, object> r = null;
                yield return Await(raw, x => r = x);
                Assert.AreEqual("CANCELED", r["code"], entry + ": " + Dump(r));
                Assert.AreEqual(true, r["canceled"]);
            }
        }

        [UnityTest]
        public IEnumerator IoFailures_CarryHResult_Win32Code_IoErrorName_AndFileName()
        {
            Dictionary<string, object> r = null;
            yield return Await(Call("code", "throw new System.IO.IOException(\"Der Prozess kann nicht zugreifen\", unchecked((int)0x80070020));", "record", false), x => r = x);
            Assert.AreEqual(false, r["success"], Dump(r));
            Assert.AreEqual("System.IO.IOException", r["exceptionType"]);
            Assert.AreEqual(-2147024864L, r["hResult"]);
            Assert.AreEqual("0x80070020", r["hResultHex"]);
            Assert.AreEqual(32L, r["win32Error"]);
            Assert.AreEqual("sharing_violation", r["ioError"]);
            Assert.IsFalse(r.ContainsKey("exceptionChain"), "a lone exception has no chain");

            Dictionary<string, object> f = null;
            yield return Await(Call("code", "throw new System.IO.FileNotFoundException(\"missing\", \"Assets/Nope.asset\");", "record", false), x => f = x);
            Assert.AreEqual("Assets/Nope.asset", f["fileName"], Dump(f));
        }

        // ─── JsonUtility on command-declared types ──────────────────

        [Test]
        public void TheWarningScan_FiresOnCommandDeclaredSerializableTypesWithJsonUtility_Only()
        {
            Assert.AreEqual(1, RunCommandHints.Warnings("[Serializable] public class Manifest { public Role[] roles; }\nvar m = JsonUtility.FromJson<Manifest>(text);").Count);
            Assert.AreEqual(1, RunCommandHints.Warnings("[System.Serializable] class A {}\nvar a = new A(); EditorJsonUtility.ToJson(a);").Count);
            Assert.AreEqual(0, RunCommandHints.Warnings("var m = JsonUtility.FromJson<Gameplay195ArtBuilder.Manifest>(text);").Count, "project types are fine");
            Assert.AreEqual(0, RunCommandHints.Warnings("[Serializable] class Mirror {} void Write(Project.Mirror row) { JsonUtility.ToJson(row); JsonUtility.FromJson<Project.Mirror>(text); }").Count);
            Assert.AreEqual(1, RunCommandHints.Warnings("[Serializable] class Mirror {} void Read(Mirror row) { JsonUtility.FromJsonOverwrite(text, row); }").Count);
            Assert.AreEqual(0, RunCommandHints.Warnings("[SerializeField] int x;\n// JsonUtility.FromJson in a comment").Count);
        }

        [UnityTest]
        public IEnumerator JsonUtility_CannotFillCommandDeclaredNestedArrays_AndTheResultWarns()
        {
            // Pins the engine behaviour the docs describe; if Unity starts filling
            // these, the run_command docs and the warning must change.
            const string code =
                "using System;\nusing UnityEngine;\n" +
                "public static class McpCommand {\n" +
                "  [Serializable] public class Role { public string name; }\n" +
                "  [Serializable] public class Manifest { public Role[] roles; public string title; }\n" +
                "  public static object Run() {\n" +
                "    var m = JsonUtility.FromJson<Manifest>(\"{\\\"title\\\":\\\"t\\\",\\\"roles\\\":[{\\\"name\\\":\\\"a\\\"},{\\\"name\\\":\\\"b\\\"}]}\");\n" +
                "    return new { manifest = m != null, title = m?.title, roles = m?.roles == null ? -1 : m.roles.Length };\n" +
                "  }\n" +
                "}";
            Dictionary<string, object> r = null;
            yield return Await(Call("code", code, "raw", true, "record", false), x => r = x);
            Assert.IsTrue(r.ContainsKey("warnings"), Dump(r));
            StringAssert.Contains("JsonUtility", (string)L(r["warnings"])[0]);
            UnityEngine.Debug.Log("[RunCommandResultTests] JsonUtility on a command-declared type: " + Dump(r));
            if (true.Equals(r["success"]))
                Assert.AreNotEqual(2L, D(r["result"])["roles"], "nested arrays of command-declared types are not filled: " + Dump(r));
        }
    }
}

#endif
