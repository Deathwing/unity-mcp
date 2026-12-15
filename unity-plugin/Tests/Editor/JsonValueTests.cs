// JsonValueTests — the shared result normalizer (Runtime/JsonValue) behind
// run_command, player commands and reflection: anonymous objects, DTOs,
// Task<T> payloads, every integral type (64-bit ids as strings), Unity
// structs, engine classes kept shallow, cycles / caps with explicit markers,
// lazy sequences enumerated once; MiniJSON's numbers, big-integer parsing and
// anonymous fallback; the exception report (headline unwrapping, HResult /
// ioError, chain, throwing Message getters, invoke_member); and the player
// bridge's result / error payloads.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEngine;

using UnityMCP.Runtime;

namespace UnityMCP.Tests
{
    public static class ExceptionReportProbe
    {
        /// <summary>task.Wait() on a faulted task throws AggregateException(IOException).</summary>
        public static void WaitOnAFaultedTask() => Task.FromException(new IOException("locked", unchecked((int)0x80070020))).Wait();
    }

    public class JsonValueTests
    {
        // ─── Test types (declared in a project assembly, unlike run_command code) ───

        public class Report
        {
            public bool passed;
            public string error;
            public List<string> checks = new List<string>();
            public int Score { get; set; }
        }

        public class PrivateBacked
        {
            private int _hp = 5;
            private readonly string _name = "knight";
            public int Hp => _hp;
            public string Name => _name;
        }

        public struct Sample
        {
            public float value;
            public Vector3 at;
        }

        public readonly struct Pose
        {
            public Pose(string state, float t) { State = state; NormalizedTime = t; }
            public string State { get; }
            public float NormalizedTime { get; }
        }

        [Serializable]
        public class PoseRecord
        {
            public string state;
            public float normalizedTime;
            public Vector3 size;
            public Vector3 center;
            public double fingerprint;
        }

        [Serializable]
        public class RunnerReport
        {
            public string label;
            public List<PoseRecord> poses = new List<PoseRecord>();
        }

        public class HoldsAnElement
        {
            public string label = "hud";
            public UnityEngine.UIElements.VisualElement root;
            public List<int> counts = new List<int> { 1, 2 };
        }

        public class TreeNode
        {
            public string name;
            public TreeNode parent;
            public List<TreeNode> children = new List<TreeNode>();
#pragma warning disable 0414
            private readonly object _lock = new object();
#pragma warning restore 0414
        }

        public class MessageThrows : Exception
        {
            public override string Message => throw new InvalidOperationException("no message");
        }

        private static Dictionary<string, object> D(object o) => (Dictionary<string, object>)o;
        private static List<object> L(object o) => (List<object>)o;

        // ─── Shapes ─────────────────────────────────────────────────

        [Test]
        public void AnonymousObjects_KeepEveryMember_TopLevelAndNested()
        {
            var json = new JsonValue();
            var data = D(json.ToJson(new
            {
                methods = new[] { "Load", "Save" },
                data = new List<object> { 1, "two", new { nested = true, list = new List<int> { 3, 4 } } }
            }));
            CollectionAssert.AreEqual(new object[] { "Load", "Save" }, L(data["methods"]));
            var rows = L(data["data"]);
            Assert.AreEqual(1L, rows[0]);
            Assert.AreEqual("two", rows[1]);
            Assert.AreEqual(true, D(rows[2])["nested"]);
            CollectionAssert.AreEqual(new object[] { 3L, 4L }, L(D(rows[2])["list"]));
            Assert.IsFalse(data.ContainsKey("$type"), "plain results carry no type names");
            Assert.IsFalse(json.Truncated);
        }

        [Test]
        public void Dtos_Structs_GetOnlyProperties_And_PrivateBackedProperties_KeepTheirFields()
        {
            var report = D(JsonValue.Normalize(new Report { passed = true, error = null, checks = { "a", "b" }, Score = 7 }));
            Assert.AreEqual(true, report["passed"]);
            Assert.IsTrue(report.ContainsKey("error") && report["error"] == null);
            CollectionAssert.AreEqual(new object[] { "a", "b" }, L(report["checks"]));
            Assert.AreEqual(7L, report["Score"], "auto-property backing field under its property name");

            var hidden = D(JsonValue.Normalize(new PrivateBacked()));
            Assert.AreEqual(5L, hidden["_hp"], "explicit properties over private fields are not an empty object");
            Assert.AreEqual("knight", hidden["_name"]);

            var sample = D(JsonValue.Normalize(new Sample { value = 1.0000001f, at = new Vector3(1, 2, 3) }));
            Assert.AreEqual(1.0000001, (double)sample["value"], 0, "floats keep their shortest round-trip form");
            Assert.AreEqual(3.0, D(sample["at"])["z"]);

            var pose = D(JsonValue.Normalize(new Pose("Run", 0.35f)));
            Assert.AreEqual("Run", pose["State"]);
            Assert.AreEqual(0.35, (double)pose["NormalizedTime"], 0);
        }

        [Test]
        public void TaskOfDto_IsUnwrapped_AndItsFieldsKept()
        {
            var task = Task.FromResult(new Report { passed = true, checks = { "x" } });
            var value = RunCommandTools.TaskResult(task);
            var report = D(JsonValue.Normalize(value));
            Assert.AreEqual(true, report["passed"]);
            CollectionAssert.AreEqual(new object[] { "x" }, L(report["checks"]));
            Assert.AreEqual(42L, JsonValue.Normalize(RunCommandTools.TaskResult(Task.FromResult(42))), "Task<int> (value type) too");
            Assert.IsNull(RunCommandTools.TaskResult(Task.CompletedTask));
        }

        [Test]
        public void IntegralTypes_AreNumbers_And64BitIdsBeyond2Pow53_AreStrings()
        {
            var data = D(JsonValue.Normalize(new Dictionary<string, object>
            {
                { "u0", 0u }, { "u1", 1u }, { "uMax", uint.MaxValue }, { "us", (ushort)7 }, { "b", (byte)8 }, { "sb", (sbyte)-9 }, { "s", (short)-10 },
                { "safe", 9007199254740991L }, { "big", 9007199254740993L }, { "neg", -9007199254740993L },
                { "ulBig", ulong.MaxValue }, { "ulSmall", 12UL }, { "dec", 1.5m }, { "decWide", 1.2345678901234567890123m },
            }));
            Assert.AreEqual(0L, data["u0"]);
            Assert.AreEqual(1L, data["u1"]);
            Assert.AreEqual((long)uint.MaxValue, data["uMax"]);
            Assert.AreEqual(7L, data["us"]);
            Assert.AreEqual(8L, data["b"]);
            Assert.AreEqual(-9L, data["sb"]);
            Assert.AreEqual(-10L, data["s"]);
            Assert.AreEqual(9007199254740991L, data["safe"]);
            Assert.AreEqual("9007199254740993", data["big"]);
            Assert.AreEqual("-9007199254740993", data["neg"]);
            Assert.AreEqual("18446744073709551615", data["ulBig"]);
            Assert.AreEqual(12L, data["ulSmall"]);
            Assert.AreEqual(1.5, data["dec"]);
            Assert.AreEqual("1.2345678901234567890123", data["decWide"], "a decimal a double cannot hold stays exact as text");
        }

        [Test]
        public void UnityStructs_BecomeObjects()
        {
            var data = D(JsonValue.Normalize(new Dictionary<string, object>
            {
                { "bounds", new Bounds(new Vector3(1, 2, 3), new Vector3(4, 5, 6)) },
                { "q", Quaternion.identity },
                { "c32", new Color32(1, 2, 3, 4) },
                { "m", Matrix4x4.Translate(new Vector3(7, 8, 9)) },
                { "v2i", new Vector2Int(3, 4) },
                { "mask", (LayerMask)5 },
                { "curve", AnimationCurve.Linear(0, 0, 1, 2) },
                { "gradient", new Gradient { colorKeys = new[] { new GradientColorKey(Color.red, 0f), new GradientColorKey(Color.blue, 1f) }, alphaKeys = new[] { new GradientAlphaKey(1f, 0f) } } },
            }));
            var gradient = D(data["gradient"]);
            Assert.AreEqual(2, L(gradient["colorKeys"]).Count, "a Gradient (an engine class holding a native pointer) shows its keys");
            Assert.AreEqual(1.0, D(D(L(gradient["colorKeys"])[1])["color"])["b"]);
            Assert.AreEqual(6.0, D(D(data["bounds"])["size"])["z"]);
            Assert.AreEqual(1.0, D(data["q"])["w"]);
            Assert.AreEqual(4L, D(data["c32"])["a"]);
            Assert.AreEqual(7.0, D(data["m"])["m03"], "row-major mRC keys");
            Assert.AreEqual(4L, D(data["v2i"])["y"]);
            Assert.AreEqual(5L, data["mask"]);
            Assert.AreEqual(2, L(D(data["curve"])["keys"]).Count);
        }

        [Test]
        public void UnityObjects_AreHandles_AndDestroyedOnesSayso()
        {
            var go = new GameObject("JsonValueHandle");
            try
            {
                var handle = D(JsonValue.Normalize(new { target = go, transform = go.transform }));
                var target = D(handle["target"]);
                Assert.AreEqual("JsonValueHandle", target["name"]);
                Assert.AreEqual("GameObject", target["type"]);
                Assert.AreEqual(ToolRegistry.GetObjectId(go), target["instanceId"], "same id text as every other tool");
                Assert.AreEqual("Transform", D(handle["transform"])["type"], "a Transform is a handle, not an enumerated child list");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
            var destroyed = D(JsonValue.Normalize(go));
            Assert.AreEqual(true, destroyed["destroyed"]);
        }

        [Test]
        public void LibraryTypes_PairsTuplesText_AndExplicitUnsupported()
        {
            var json = new JsonValue();
            var data = D(json.ToJson(new Dictionary<string, object>
            {
                { "pair", new KeyValuePair<string, int>("k", 3) },
                { "vt", (1, "a") },
                { "tuple", Tuple.Create(2, "b") },
                { "version", new Version(1, 2, 3) },
                { "token", CancellationToken.None },
                { "type", typeof(List<int>) },
                { "guid", Guid.Empty },
            }));
            Assert.AreEqual("k", D(data["pair"])["key"]);
            Assert.AreEqual(3L, D(data["pair"])["value"]);
            Assert.AreEqual(1L, D(data["vt"])["Item1"]);
            Assert.AreEqual("b", D(data["tuple"])["Item2"]);
            Assert.AreEqual("1.2.3", data["version"]);
            Assert.AreEqual("no JSON form for this .NET type", D(data["token"])["$unsupported"]);
            StringAssert.StartsWith("System.Collections.Generic.List`1", (string)data["type"]);
            Assert.AreEqual(Guid.Empty.ToString(), data["guid"]);
            Assert.IsTrue(json.Truncations.Cast<Dictionary<string, object>>().Any(t => (string)t["reason"] == "unsupported" && (string)t["path"] == "$.token"));
            Assert.AreEqual(0, D(JsonValue.Normalize(new object())).Count, "a bare object (a lock) is an empty object, not unsupported");
        }

        [Test]
        public void EngineClasses_AreTheirTextAndScalarFields_NotTheirWholeGraph()
        {
            // A panel-attached element reaches the whole panel (and every other
            // element) through private fields: walking that was megabytes and seconds.
            var settings = ScriptableObject.CreateInstance<UnityEngine.UIElements.PanelSettings>();
            var go = new GameObject("JsonValuePanel");
            try
            {
                var doc = go.AddComponent<UnityEngine.UIElements.UIDocument>();
                doc.panelSettings = settings;
                var root = doc.rootVisualElement ?? new UnityEngine.UIElements.VisualElement();
                UnityEngine.UIElements.VisualElement picked = null;
                for (var i = 0; i < 20; i++)
                {
                    var child = new UnityEngine.UIElements.VisualElement { name = "child" + i };
                    for (var j = 0; j < 5; j++) child.Add(new UnityEngine.UIElements.Label("label " + j));
                    root.Add(child);
                    if (i == 3) picked = child;
                }
                TestContext.WriteLine("panel attached: " + (picked.panel != null));

                var response = new Dictionary<string, object>();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                RunCommandTools.AddResult(response, picked, false);
                watch.Stop();
                var text = MiniJSON.Serialize(response);
                TestContext.WriteLine($"{text.Length} chars in {watch.ElapsedMilliseconds} ms: {text.Substring(0, Math.Min(800, text.Length))}");
                Assert.Less(text.Length, 16_000, "one element is a few KB, not its panel");
                Assert.Less(watch.ElapsedMilliseconds, 1000);
                var data = D(response["result"]);
                Assert.AreEqual("VisualElement", data["$type"]);
                StringAssert.Contains("child3", (string)data["$value"], "its own text form names it");
                Assert.AreEqual("engine object", data["$truncated"]);
                Assert.Greater((long)data["$omitted"], 0L);
                var cut = L(response["resultTruncations"]).Cast<Dictionary<string, object>>().First();
                Assert.AreEqual("engine object", cut["reason"]);
                StringAssert.Contains("return the properties you need", (string)cut["detail"]);

                // A project DTO keeps its own fields; only the element inside it is shallow.
                var holder = D(JsonValue.Normalize(new HoldsAnElement { root = picked }));
                Assert.AreEqual("hud", holder["label"]);
                CollectionAssert.AreEqual(new object[] { 1L, 2L }, L(holder["counts"]));
                Assert.AreEqual("VisualElement", D(holder["root"])["$type"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(settings);
            }

            // Engine STRUCTS (Keyframe, RaycastHit …) keep their full fields.
            var key = D(JsonValue.Normalize(new Keyframe(1f, 2f)));
            Assert.IsFalse(key.ContainsKey("$truncated"), MiniJSON.Serialize(key));
            CollectionAssert.Contains(key.Values.ToList(), 1.0);
            CollectionAssert.Contains(key.Values.ToList(), 2.0);
        }

        [Test]
        public void TasksWhoseResultIsATask_EndInACycleOrDepthMarker_NotAStackOverflow()
        {
            var tcs = new TaskCompletionSource<object>();
            tcs.SetResult(tcs.Task);
            var self = D(JsonValue.Normalize(tcs.Task));
            Assert.AreEqual("cycle", D(self["result"])["$truncated"], MiniJSON.Serialize(self));

            object chain = Task.FromResult<object>(1);
            for (var i = 0; i < 10_000; i++) chain = Task.FromResult<object>(chain);
            object cur = new JsonValue().ToJson(chain);
            var levels = 0;
            while (cur is Dictionary<string, object> d && d.ContainsKey("result")) { cur = d["result"]; levels++; }
            Assert.AreEqual(32, levels);
            Assert.AreEqual("max depth", D(cur)["$truncated"]);
        }

        // ─── Cuts ───────────────────────────────────────────────────

        [Test]
        public void SixLevels_WithAFloatArrayAtDepth5_SurviveWithNumbers()
        {
            var root = new Dictionary<string, object>
            {
                { "scaleAudit", new List<object>
                    {
                        new Dictionary<string, object>
                        {
                            { "skins", new List<object> { new Dictionary<string, object> { { "bounds", new[] { 1.0000001f, 2f } } } } }
                        }
                    }
                }
            };
            var json = new JsonValue();
            var data = D(json.ToJson(root));
            var bounds = L(D(L(D(L(data["scaleAudit"])[0])["skins"])[0])["bounds"]);
            Assert.AreEqual(1.0000001, (double)bounds[0], 0);
            Assert.IsFalse(json.Truncated);
        }

        [Test]
        public void FortyLevels_EndInAMaxDepthMarker_WithPathAndReason()
        {
            object node = new List<object> { 1 };
            for (var i = 0; i < 40; i++) node = new Dictionary<string, object> { { "n", node } };
            var json = new JsonValue();
            var data = json.ToJson(node);
            var cur = data;
            for (var i = 0; i < 32; i++) cur = D(cur)["n"];
            Assert.AreEqual("max depth", D(cur)["$truncated"]);
            var cut = json.Truncations.Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual("max depth", cut["reason"]);
            StringAssert.StartsWith("$.n.n.n", (string)cut["path"]);
        }

        [Test]
        public void SelfReferences_AndFanOutGraphs_FinishQuickly_WithMarkers()
        {
            var dict = new Dictionary<string, object> { { "name", "loop" } };
            dict["self"] = dict;
            dict["twice"] = dict;
            var list = new List<object> { 1 };
            list.Add(list);
            var json = new JsonValue();
            var data = D(json.ToJson(new { dict, list }));
            Assert.AreEqual("cycle", D(D(data["dict"])["self"])["$truncated"]);
            Assert.AreEqual("cycle", D(L(data["list"])[1])["$truncated"]);

            // Shared references are not cycles: fan-out 2 over 40 levels is 2^40 paths, bounded by the node budget.
            object shared = "leaf";
            for (var i = 0; i < 40; i++) shared = new List<object> { shared, shared };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var big = new JsonValue { MaxNodes = 20_000 };
            big.ToJson(shared);
            Assert.Less(watch.ElapsedMilliseconds, 5000);
            Assert.IsTrue(big.Truncated);
            Assert.IsTrue(big.Truncations.Cast<Dictionary<string, object>>().Any(t => (string)t["reason"] == "size cap" || (string)t["reason"] == "max depth"));
        }

        [Test]
        public void ElementCap_LeavesAnExplicitMarker_WithTheOmittedCount()
        {
            var json = new JsonValue { MaxElements = 3 };
            var list = L(json.ToJson(Enumerable.Range(0, 10).ToList()));
            Assert.AreEqual(4, list.Count);
            Assert.AreEqual("max elements", D(list[3])["$truncated"]);
            Assert.AreEqual(7L, D(list[3])["omitted"]);
            var dict = D(json.ToJson(Enumerable.Range(0, 10).ToDictionary(i => "k" + i, i => (object)i)));
            Assert.AreEqual("max elements", dict["$truncated"]);
            Assert.AreEqual(7L, dict["$omitted"]);
        }

        [Test]
        public void LazySequences_RunOnce_AndAThrowKeepsWhatCameBefore()
        {
            var runs = 0;
            IEnumerable<int> Counted() { runs++; yield return 1; yield return 2; }
            var json = new JsonValue();
            CollectionAssert.AreEqual(new object[] { 1L, 2L }, L(json.ToJson(Counted())));
            Assert.AreEqual(1, runs, "a lazy sequence (agent code) is enumerated exactly once");

            IEnumerable<int> Throws() { yield return 1; throw new InvalidOperationException("lazy boom"); }
            var partial = L(json.ToJson(Throws()));
            Assert.AreEqual(1L, partial[0]);
            Assert.AreEqual("error", D(partial[1])["$truncated"]);
            StringAssert.Contains("InvalidOperationException: lazy boom", (string)D(partial[1])["detail"]);
            Assert.IsTrue(json.Truncated);
        }

        [Test]
        public void Shrink_CutsNormalizedData_ToTheInlineBudget()
        {
            var full = new JsonValue { MaxElements = 100_000 }.ToJson(new { rows = Enumerable.Range(0, 3000).ToList(), text = new string('x', 50_000) });
            var inline = new JsonValue { MaxElements = 1000, MaxBytes = 20_000 };
            var shown = D(inline.Shrink(full));
            var rows = L(shown["rows"]);
            Assert.AreEqual(1001, rows.Count);
            Assert.AreEqual("max elements", D(rows[1000])["$truncated"]);
            StringAssert.Contains("chars)", (string)shown["text"], "a string beyond the budget is cut with its length");
            Assert.IsTrue(inline.Truncated);
            Assert.AreEqual(3000, L(D(full)["rows"]).Count, "the full copy is untouched");
        }

        [Test]
        public void ReflectedValueJson_ShowsAnonymousMembers_WithTypeNames()
        {
            var data = D(ReflectedValueJson.Render(new { hp = 3, tag = "a" }));
            Assert.AreEqual(3L, data["hp"]);
            Assert.AreEqual("a", data["tag"]);
            StringAssert.Contains("AnonymousType", (string)data["$type"]);
            Assert.AreEqual("Health", ReflectedValueJson.DisplayFieldName("<Health>i__Field"));
            Assert.AreEqual("Health", ReflectedValueJson.DisplayFieldName("<Health>k__BackingField"));
            Assert.IsNull(ReflectedValueJson.DisplayFieldName("<>4__this"));
        }

        [Test]
        public void ReflectedValueJson_FlagsOnlyRealCuts_NotBackReferencesOrLockObjects()
        {
            var root = new TreeNode { name = "root" };
            root.children.Add(new TreeNode { name = "child", parent = root });
            var deep = new ReflectedValueJson { MaxDepth = 5 };
            var data = D(deep.ToJson(root));
            Assert.IsFalse(deep.Truncated, "a back-reference and a lock object hide nothing: " + MiniJSON.Serialize(data));
            Assert.AreEqual("cycle", D(D(L(data["children"])[0])["parent"])["$truncated"]);
            Assert.AreEqual("object", D(data["_lock"])["$type"]);
            Assert.IsFalse(D(data["_lock"]).ContainsKey("$unsupported"));

            var shallow = new ReflectedValueJson { MaxDepth = 1 };
            shallow.ToJson(root);
            Assert.IsTrue(shallow.Truncated, "a depth cut is a real cut");
        }

        // ─── MiniJSON ───────────────────────────────────────────────

        [Test]
        public void MiniJson_WritesEveryIntegralTypeAsANumber_AndBigOnesAsStrings()
        {
            var json = MiniJSON.Serialize(new Dictionary<string, object>
            {
                { "u0", 0u }, { "u1", 1u }, { "uMax", uint.MaxValue }, { "us", (ushort)2 }, { "b", (byte)3 }, { "sb", (sbyte)-4 }, { "s", (short)-5 },
                { "ulMax", ulong.MaxValue }, { "beyond", 9007199254740993L }, { "f", 1.0000001f }, { "m", 2.25m },
            });
            Assert.AreEqual("{\"u0\":0,\"u1\":1,\"uMax\":4294967295,\"us\":2,\"b\":3,\"sb\":-4,\"s\":-5,\"ulMax\":\"18446744073709551615\",\"beyond\":\"9007199254740993\",\"f\":1.0000001,\"m\":2.25}", json);
            var back = (Dictionary<string, object>)MiniJSON.Deserialize(json);
            Assert.AreEqual(1, back["u1"]);
            Assert.AreEqual(4294967295L, back["uMax"]);
            Assert.AreEqual("18446744073709551615", back["ulMax"], "the string round-trips unchanged");
        }

        [Test]
        public void MiniJson_ParsesIntegersBeyondLong_InsteadOfZero()
        {
            Assert.AreEqual(ulong.MaxValue, MiniJSON.Deserialize("18446744073709551615"));
            Assert.AreEqual(1e20, (double)MiniJSON.Deserialize("100000000000000000000"), 1e5);
            Assert.AreEqual(-9223372036854775808L, MiniJSON.Deserialize("-9223372036854775808"));
        }

        [Test]
        public void MiniJson_WritesAnonymousObjectsAsObjects_ButKeepsLibraryTypesShort()
        {
            Assert.AreEqual("{\"a\":1,\"b\":[\"x\"]}", MiniJSON.Serialize(new { a = 1, b = new[] { "x" } }));
            Assert.AreEqual("\"System.Int32\"", MiniJSON.Serialize(typeof(int)));
            StringAssert.StartsWith("\"System.Threading.Tasks.Task", MiniJSON.Serialize(Task.CompletedTask));
            StringAssert.StartsWith("\"", MiniJSON.Serialize(typeof(string).GetMethod("Trim", Type.EmptyTypes)));
            Assert.AreEqual("{\"a\":1,\"rows\":[{\"v\":[1.5]}]}", JsonValue.Serialize(new { a = 1u, rows = new[] { new { v = new[] { 1.5f } } } }));
        }

        [Test]
        public void MiniJson_RoundTripsAJsonUtilityReport_WithEightNestedPoses()
        {
            var report = new RunnerReport { label = "runner" };
            for (var i = 0; i < 8; i++)
                report.poses.Add(new PoseRecord { state = "S" + i, normalizedTime = 0.35f * i, size = new Vector3(i, 1, 2), center = new Vector3(0, i, 0), fingerprint = 561830.353060612 + i });
            var source = JsonUtility.ToJson(report);
            var wrapped = new Dictionary<string, object> { { "runner", new Dictionary<string, object> { { "validation", MiniJSON.Deserialize(source) } } } };
            var written = MiniJSON.Serialize(wrapped);

            // Structural comparison: MiniJSON and JsonUtility format numbers differently.
            var back = D(D(D(MiniJSON.Deserialize(written))["runner"])["validation"]);
            var expected = D(MiniJSON.Deserialize(source));
            Assert.AreEqual(expected["label"], back["label"]);
            var poses = L(back["poses"]);
            Assert.AreEqual(8, poses.Count);
            for (var i = 0; i < 8; i++)
            {
                var pose = D(poses[i]);
                Assert.AreEqual("S" + i, pose["state"]);
                Assert.AreEqual(0.35 * i, Convert.ToDouble(pose["normalizedTime"]), 1e-5);
                Assert.AreEqual((double)i, Convert.ToDouble(D(pose["size"])["x"]), 1e-6);
                Assert.AreEqual((double)i, Convert.ToDouble(D(pose["center"])["y"]), 1e-6);
                Assert.AreEqual(561830.353060612 + i, Convert.ToDouble(pose["fingerprint"]), 1e-6);
            }
        }

        // ─── Exception report ───────────────────────────────────────

        private static void Boom() => throw new InvalidOperationException("real cause");

        private static Exception Wrapped()
        {
            try { typeof(JsonValueTests).GetMethod(nameof(Boom), BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null); }
            catch (Exception ex) { return ex; }
            return null;
        }

        [Test]
        public void ExceptionReport_HeadlineIsTheInnermostActionableCause_AndTheChainKeepsEveryLevel()
        {
            var tie = Wrapped();
            Assert.IsInstanceOf<TargetInvocationException>(tie);
            var actionable = ExceptionReport.Actionable(new AggregateException(tie));
            Assert.IsInstanceOf<InvalidOperationException>(actionable);
            Assert.AreEqual("InvalidOperationException: real cause", ExceptionReport.Headline(actionable));

            var userWrapper = new InvalidOperationException("build failed", new FileNotFoundException("nope", "C:/x.asset"));
            Assert.AreSame(userWrapper, ExceptionReport.Actionable(userWrapper), "a user wrapper stays the headline");

            var response = new Dictionary<string, object>();
            ExceptionReport.AddTo(response, tie);
            Assert.AreEqual("System.InvalidOperationException", response["exceptionType"]);
            var chain = L(response["exceptionChain"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual("System.Reflection.TargetInvocationException", chain[0]["type"]);
            Assert.AreEqual("System.InvalidOperationException", chain[chain.Count - 1]["type"]);
            Assert.AreEqual(true, chain[chain.Count - 1]["headline"]);

            var nested = new Dictionary<string, object>();
            ExceptionReport.AddTo(nested, userWrapper);
            var inner = L(nested["exceptionChain"]).Cast<Dictionary<string, object>>().Last();
            Assert.AreEqual("C:/x.asset", inner["fileName"]);
        }

        [Test]
        public void ExceptionReport_ClassifiesWin32IoErrors_IndependentOfTheMessageLanguage()
        {
            var facts = ExceptionReport.Facts(new IOException("Der Prozess kann nicht auf die Datei zugreifen", unchecked((int)0x80070020)));
            Assert.AreEqual(-2147024864L, facts["hResult"]);
            Assert.AreEqual("0x80070020", facts["hResultHex"]);
            Assert.AreEqual(32L, facts["win32Error"]);
            Assert.AreEqual("sharing_violation", facts["ioError"]);
            Assert.AreEqual("replace_remove_failed", ExceptionReport.IoErrorName(1175));
            Assert.AreEqual("replace_move_failed", ExceptionReport.IoErrorName(1177));
            Assert.IsFalse(ExceptionReport.Facts(new InvalidOperationException("x")).ContainsKey("win32Error"), "only FACILITY_WIN32 HResults carry a Win32 code");

            var withData = new InvalidOperationException("x");
            for (var i = 0; i < 30; i++) withData.Data["k" + i] = new string('v', 500);
            var data = D(ExceptionReport.Facts(withData)["data"]);
            Assert.AreEqual(21, data.Count, "20 entries + the overflow note");
            Assert.LessOrEqual(((string)data["k0"]).Length, 201);
        }

        [Test]
        public void ExceptionReport_RealWindowsSharingViolation_IsClassified()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("Windows file locking only.");
            var dir = Path.Combine(Path.GetTempPath(), "unity-mcp-ioerror-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            var locked = Path.Combine(dir, "locked.txt");
            var source = Path.Combine(dir, "source.txt");
            File.WriteAllText(locked, "a");
            File.WriteAllText(source, "b");
            try
            {
                using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var delete = Catch(() => File.Delete(locked));
                    var replace = Catch(() => File.Replace(source, locked, null));
                    foreach (var (what, ex) in new[] { ("delete", delete), ("replace", replace) })
                    {
                        Assert.IsNotNull(ex, what + " of a locked file must fail");
                        var facts = ExceptionReport.Facts(ExceptionReport.Actionable(ex));
                        TestContext.WriteLine($"{what}: {ex.GetType().FullName} {facts["hResultHex"]} win32={(facts.TryGetValue("win32Error", out var w) ? w : "-")} ioError={(facts.TryGetValue("ioError", out var io) ? io : "-")} :: {ex.Message}");
                        Assert.IsTrue(facts.ContainsKey("win32Error"), $"{what}: a Win32 IO failure carries its code ({facts["hResultHex"]})");
                        Assert.IsTrue(facts.ContainsKey("ioError"), $"{what}: win32Error {facts["win32Error"]} has a stable ioError name");
                    }
                }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        private static Exception Catch(Action a)
        {
            try { a(); return null; }
            catch (Exception ex) { return ex; }
        }

        [Test]
        public void AnExceptionWhoseMessageThrows_StillProducesAReport()
        {
            // Reports are built inside error handlers: a second throw there would lose the reply.
            var err = PlayerBridge.ErrorPayload("1", new MessageThrows());
            StringAssert.Contains("message unavailable", (string)err["error"]);
            Assert.AreEqual(typeof(MessageThrows).FullName, err["exceptionType"]);

            IEnumerable<int> Bad() { yield return 1; throw new MessageThrows(); }
            var list = L(PlayerBridge.NormalizeResult(Bad()));
            Assert.AreEqual(1L, list[0]);
            StringAssert.Contains("message unavailable", (string)D(list[1])["detail"]);
            StringAssert.Contains("message unavailable", (string)D(PlayerBridge.NormalizeResult(new MessageThrows()))["message"]);
        }

        [Test]
        public void InvokeMember_AWaitedFaultedTask_DescribesOneExceptionInEveryTopLevelField()
        {
            var r = (Dictionary<string, object>)ToolRegistry.Execute("invoke_member", new Dictionary<string, object>
            {
                { "action", "call" }, { "type", typeof(ExceptionReportProbe).FullName }, { "member", nameof(ExceptionReportProbe.WaitOnAFaultedTask) }
            });
            var dump = MiniJSON.Serialize(r);
            Assert.AreEqual("System.IO.IOException", r["exceptionType"], dump);
            Assert.AreEqual("locked", r["exceptionMessage"], dump);
            StringAssert.Contains("threw IOException: locked", (string)r["error"]);
            Assert.AreEqual(32L, r["win32Error"], "the facts describe the same exception as exceptionType");
            Assert.AreEqual("sharing_violation", r["ioError"]);
            var chain = L(r["exceptionChain"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual("System.AggregateException", chain[0]["type"], "the stripped wrapper stays in the chain");
        }

        // ─── Player bridge payloads ─────────────────────────────────

        [Test]
        public void PlayerResult_AnonymousRowsAndUintCounters_AreTypedJson()
        {
            var result = D(PlayerBridge.NormalizeResult(new
            {
                watch = true,
                requested = 1u,
                ghosts = new[] { new { id = 7u, position = new Vector3(1, 2, 3) } },
                owner = ulong.MaxValue,
            }));
            var json = MiniJSON.Serialize(result);
            StringAssert.Contains("\"requested\":1,", json);
            StringAssert.Contains("\"ghosts\":[{\"id\":7,\"position\":{\"x\":1,\"y\":2,\"z\":3}}]", json);
            StringAssert.Contains("\"owner\":\"18446744073709551615\"", json);
            Assert.AreEqual(true, result["watch"]);
        }

        [Test]
        public void PlayerResult_TaskOfDto_IsAwaitedThroughTaskResult()
        {
            var task = Task.FromResult(new Report { passed = true, Score = 3 });
            var dto = D(PlayerBridge.NormalizeResult(JsonValue.TaskResult(task)));
            Assert.AreEqual(true, dto["passed"]);
            Assert.AreEqual(3L, dto["Score"]);
        }

        [Test]
        public void PlayerError_ReportsTheInnerCause_WithTypeAndChain()
        {
            var err = PlayerBridge.ErrorPayload("1", Wrapped());
            Assert.AreEqual("1", err["id"]);
            Assert.AreEqual("InvalidOperationException: real cause", err["error"]);
            Assert.AreEqual("System.InvalidOperationException", err["exceptionType"]);
            Assert.IsTrue(err.ContainsKey("exceptionChain"));
            StringAssert.Contains("Boom", (string)err["stackTrace"]);
            Assert.IsFalse(err.ContainsKey("code"), "unexpected exceptions keep their old code-less shape");
        }

        [Test]
        public void PlayerPayload_ThatCannotBeSerialized_BecomesAnErrorFrame_NotSilence()
        {
            IEnumerable<int> Throws() { yield return 1; throw new InvalidOperationException("enumeration failed"); }
            var json = PlayerBridge.SerializePayload("9", new Dictionary<string, object> { { "id", "9" }, { "result", Throws() } });
            var frame = D(MiniJSON.Deserialize(json));
            Assert.AreEqual("9", frame["id"]);
            Assert.AreEqual("PLAYER_RESULT_NOT_SERIALIZABLE", frame["code"]);
            StringAssert.Contains("enumeration failed", (string)frame["error"]);

            // Normalized results never throw: a throwing lazy sequence is a marker.
            var normalized = L(PlayerBridge.NormalizeResult(Throws()));
            Assert.AreEqual("error", D(normalized[1])["$truncated"]);
        }
    }
}

#endif
