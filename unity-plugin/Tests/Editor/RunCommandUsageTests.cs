#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class RunCommandUsageTests
    {
        private static List<string> Fp(string source) => RunCommandUsage.Fingerprint(source);

        // ─── Fingerprinter ──────────────────────────────────────

        [Test]
        public void StringAndCharLiterals_AreStripped()
        {
            var fps = Fp("Debug.Log(\"AssetDatabase.Refresh() \\\" GameObject.Find\"); var c = 'x'; var v = @\"C:\\dir \"\"Selection.activeObject\"\"\";");
            CollectionAssert.Contains(fps, "Debug.Log");
            CollectionAssert.DoesNotContain(fps, "AssetDatabase.Refresh");
            CollectionAssert.DoesNotContain(fps, "GameObject.Find");
            CollectionAssert.DoesNotContain(fps, "Selection.activeObject");
        }

        [Test]
        public void Comments_AreStripped()
        {
            var fps = Fp("// AssetDatabase.Refresh();\n/* Selection.activeObject\n GameObject.Find */\nvar x = Mathf.Abs(1);");
            CollectionAssert.AreEqual(new[] { "Mathf.Abs" }, fps);
        }

        [Test]
        public void StripLiteralsAndComments_KeepsStructure()
        {
            var stripped = RunCommandUsage.StripLiteralsAndComments("a(\"x\\\"y\", 'c', $\"z{q}\") /* k */ // t\n+ 1");
            Assert.AreEqual("a(\"\", '', \"\")   \n+ 1", stripped);
        }

        [Test]
        public void GenericArguments_AreNormalizedToT()
        {
            var fps = Fp("var m = AssetDatabase.LoadAssetAtPath<Material>(p); var all = Resources.FindObjectsOfTypeAll<GameObject>(); var d = new Dictionary<string, List<int>>();");
            CollectionAssert.Contains(fps, "AssetDatabase.LoadAssetAtPath<T>");
            CollectionAssert.Contains(fps, "Resources.FindObjectsOfTypeAll<T>");
            CollectionAssert.Contains(fps, "new Dictionary<T>");
        }

        [Test]
        public void NewExpressions_ProduceNewFingerprint_AndKnownReceiverCalls()
        {
            var fps = Fp("var go = new GameObject(\"Cube\").AddComponent<Rigidbody>(); var v = new UnityEngine.Vector3 { x = 1 };");
            CollectionAssert.Contains(fps, "new GameObject");
            CollectionAssert.Contains(fps, "GameObject.AddComponent<T>");
            CollectionAssert.Contains(fps, "new Vector3");
        }

        [Test]
        public void NamespaceQualifiers_AreDropped()
        {
            var fps = Fp("UnityEngine.SceneManagement.SceneManager.GetActiveScene(); System.IO.File.ReadAllText(p); UnityEditor.AssetDatabase.Refresh();");
            CollectionAssert.AreEquivalent(new[] { "SceneManager.GetActiveScene", "File.ReadAllText", "AssetDatabase.Refresh" }, fps);
        }

        [Test]
        public void LocalVariableChains_AreIgnored_ButTypeKeywordsCount()
        {
            var fps = Fp("var go = Selection.activeGameObject; go.transform.position = Vector3.zero; var s = string.Join(\",\", list); this.x = 1;");
            CollectionAssert.AreEquivalent(new[] { "Selection.activeGameObject", "Vector3.zero", "string.Join" }, fps);
        }

        [Test]
        public void ComparisonOperators_AreNotMistakenForGenerics()
        {
            var fps = Fp("if (Count < Foo.Bar && Baz.Qux > 0) return;");
            CollectionAssert.AreEquivalent(new[] { "Foo.Bar", "Baz.Qux" }, fps);
        }

        [Test]
        public void ContextualKeywordMembers_DoNotBreakChains()
        {
            var fps = Fp("var v = Prop.value; var q = Items.Select(x => x);");
            CollectionAssert.AreEquivalent(new[] { "Prop.value", "Items.Select" }, fps);
        }

        [Test]
        public void Fingerprints_AreDeduplicated_InFirstSeenOrder()
        {
            var fps = Fp("Debug.Log(1); AssetDatabase.Refresh(); Debug.Log(2); AssetDatabase.Refresh();");
            CollectionAssert.AreEqual(new[] { "Debug.Log", "AssetDatabase.Refresh" }, fps);
        }

        [Test]
        public void Fingerprints_AreCapped()
        {
            var sb = new StringBuilder();
            for (var i = 0; i < RunCommandUsage.MaxFingerprints + 50; i++)
                sb.Append("Type").Append(i).Append(".Method();\n");
            var fps = Fp(sb.ToString());
            Assert.AreEqual(RunCommandUsage.MaxFingerprints, fps.Count);
            Assert.AreEqual(fps.Count, fps.Distinct().Count());
        }

        [Test]
        public void EmptySource_YieldsNothing()
        {
            Assert.IsEmpty(Fp(""));
            Assert.IsEmpty(Fp(null));
            Assert.IsEmpty(Fp("return 1 + 2;"));
        }

        // ─── Log line ───────────────────────────────────────────

        [Test]
        public void FormatLine_IsOneJsonObject_WithoutSource()
        {
            var ts = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var line = RunCommandUsage.FormatLine(ts, false, 120, 7, new List<string> { "Debug.Log" });
            Assert.IsFalse(line.Contains("\n"));
            var parsed = MiniJSON.Deserialize(line) as Dictionary<string, object>;
            Assert.IsNotNull(parsed);
            Assert.AreEqual("2026-01-02T03:04:05.0000000Z", parsed["ts"]);
            Assert.AreEqual(false, parsed["ok"]);
            Assert.AreEqual(120, Convert.ToInt64(parsed["compileMs"]));
            Assert.AreEqual(7, Convert.ToInt64(parsed["executeMs"]));
            CollectionAssert.AreEqual(new object[] { "Debug.Log" }, (List<object>)parsed["fingerprints"]);
            CollectionAssert.AreEquivalent(new[] { "ts", "ok", "compileMs", "executeMs", "fingerprints" }, parsed.Keys);
        }

        // ─── Aggregation ────────────────────────────────────────

        private static string Line(int day, bool ok, params string[] fps) =>
            RunCommandUsage.FormatLine(new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc), ok, 1, 1, fps.ToList());

        [Test]
        public void Aggregate_RanksByCount_AndTracksLastSeen()
        {
            var report = RunCommandUsage.Aggregate(new[]
            {
                Line(1, true, "A", "B"),
                Line(2, true, "A", "C"),
                Line(3, false, "A", "B"),
                "not json at all",
                "",
                Line(4, true),
            });

            Assert.AreEqual(4, report["runs"]);
            Assert.AreEqual(1, report["failures"]);
            Assert.AreEqual(0.25, (double)report["failureRate"], 1e-9);

            var top = (List<object>)report["topApis"];
            Assert.AreEqual(3, top.Count);
            var first = (Dictionary<string, object>)top[0];
            Assert.AreEqual("A", first["fingerprint"]);
            Assert.AreEqual(3, first["count"]);
            Assert.AreEqual("2026-01-03T00:00:00.0000000Z", first["lastSeen"]);
            var second = (Dictionary<string, object>)top[1];
            Assert.AreEqual("B", second["fingerprint"]);
            Assert.AreEqual(2, second["count"]);
            var third = (Dictionary<string, object>)top[2];
            Assert.AreEqual("C", third["fingerprint"]);
            Assert.AreEqual("2026-01-02T00:00:00.0000000Z", third["lastSeen"]);
            Assert.IsNotEmpty((string)report["note"]);
        }

        [Test]
        public void Aggregate_TruncatesToTopFifty()
        {
            var lines = new List<string>();
            for (var i = 0; i < 70; i++)
                lines.Add(Line(1, true, "Api" + i));
            var top = (List<object>)RunCommandUsage.Aggregate(lines)["topApis"];
            Assert.AreEqual(RunCommandUsage.TopApiCount, top.Count);
        }

        [Test]
        public void Aggregate_Empty_IsZeroedReport()
        {
            var report = RunCommandUsage.Aggregate(new string[0]);
            Assert.AreEqual(0, report["runs"]);
            Assert.AreEqual(0, report["failures"]);
            Assert.AreEqual(0.0, (double)report["failureRate"], 1e-9);
            Assert.IsEmpty((List<object>)report["topApis"]);
            StringAssert.Contains("No run_command usage recorded", (string)report["note"]);

            var nullReport = RunCommandUsage.Aggregate(null);
            Assert.AreEqual(0, nullReport["runs"]);
        }

        // ─── Enablement ─────────────────────────────────────────

        [Test]
        public void EnvValue_OnlyOneOrTrueEnable()
        {
            Assert.IsTrue(RunCommandUsage.IsEnabledByEnvValue("1"));
            Assert.IsTrue(RunCommandUsage.IsEnabledByEnvValue("true"));
            Assert.IsTrue(RunCommandUsage.IsEnabledByEnvValue(" TRUE "));
            Assert.IsFalse(RunCommandUsage.IsEnabledByEnvValue("0"));
            Assert.IsFalse(RunCommandUsage.IsEnabledByEnvValue("yes"));
            Assert.IsFalse(RunCommandUsage.IsEnabledByEnvValue(""));
            Assert.IsFalse(RunCommandUsage.IsEnabledByEnvValue(null));
        }
    }
}

#endif
