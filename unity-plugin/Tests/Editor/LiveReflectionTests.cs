// LiveReflectionTests — MemberPathResolver, reflect get_value / list_members
// and invoke_member call / set_value against a MonoBehaviour with private
// state on a temporary GameObject (destroyed in TearDown).

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    [Serializable]
    public struct ReflRange
    {
        public float min;
        public float max;
    }

    public struct ReflSettings
    {
        public ReflRange range;
        public int level;
    }

    [Serializable]
    public class ReflInner
    {
        public string name = "inner";
#pragma warning disable 0414
        private int m_Secret = 5;
#pragma warning restore 0414
    }

    public static class ReflStatics
    {
        private static int s_Total = 10;
        private static int Add(int a, int b) => a + b;
        public static int Total => s_Total;
        public static void Reset() => s_Total = 10;
    }

    public class ReflBaseBehaviour : MonoBehaviour
    {
#pragma warning disable 0414
        [SerializeField] private int m_BaseSecret = 11;
        private string m_BaseName = "base";
#pragma warning restore 0414
    }

    public class ReflProbeBehaviour : ReflBaseBehaviour
    {
#pragma warning disable 0414, 0649
        [SerializeField] private int m_Health = 42;
        [SerializeField] private ReflRange m_Range = new ReflRange { min = 1, max = 2 };
        private ReflSettings m_Settings = new ReflSettings { range = new ReflRange { min = 3, max = 4 }, level = 2 };
        private List<ReflInner> m_Items = new List<ReflInner> { new ReflInner { name = "a" }, new ReflInner { name = "b" } };
        private Dictionary<string, int> m_Lookup = new Dictionary<string, int> { { "alpha", 1 }, { "beta", 2 } };
        private readonly int m_ReadOnly = 7;
        private const int Max = 99;
        private static int s_Counter = 3;
#pragma warning restore 0414, 0649

        private int ThrowingProp => throw new InvalidOperationException("boom");

        public int Health => m_Health;
        public ReflSettings Settings => m_Settings;
        public ReflRange Range => m_Range;
        public int Calls;
        public Vector3 LastMoved;
        public GameObject LastOther;
        public bool RoutineRan;

        private Vector3 Move(Vector3 delta, GameObject other)
        {
            LastMoved = delta;
            LastOther = other;
            return transform.position + delta;
        }

        private int Pick(int x) => 1;
        private int Pick(long x) => 2;
        private string Pick(string s) => "s";

        private void TryGet(string key, out int value) => m_Lookup.TryGetValue(key, out value);

        private Task<int> FastAdd(int a, int b) => Task.FromResult(a + b);

        private async Task<int> SlowAdd(int a, int b)
        {
            await Task.Delay(30);
            return a + b;
        }

        private IEnumerator Routine()
        {
            RoutineRan = true;
            yield return null;
        }

        private void Bump()
        {
            Calls++;
            Debug.Log("bumped " + Calls);
        }

        private T Echo<T>(T value) => value;

        private void Boom() => throw new ArgumentException("bad arg");
    }

    public class MemberPathResolverTests
    {
        private GameObject _go;
        private ReflProbeBehaviour _probe;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject("McpPathProbe");
            _probe = _go.AddComponent<ReflProbeBehaviour>();
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null) UnityEngine.Object.DestroyImmediate(_go);
        }

        private PathResult Read(string path, bool includeNonPublic = true) => MemberPathResolver.Resolve(_probe, null, path, includeNonPublic);

        [Test]
        public void PrivateField_DeclaredInBaseClass_IsFound()
        {
            var r = Read("m_BaseSecret");
            Assert.IsTrue(r.Ok, r.Error);
            Assert.AreEqual(11, r.Value);
            Assert.AreEqual("base", Read("m_BaseName").Value);
        }

        [Test]
        public void NestedStruct_IsWalked()
        {
            var r = Read("m_Settings.range.max");
            Assert.IsTrue(r.Ok, r.Error);
            Assert.AreEqual(4f, r.Value);
            Assert.AreEqual(typeof(float), r.DeclaredType);
        }

        [Test]
        public void ListIndex_PositiveNegativeAndOutOfRange()
        {
            Assert.AreEqual("b", Read("m_Items[1].name").Value);
            Assert.AreEqual("b", Read("m_Items[-1].name").Value);
            Assert.AreEqual(5, Read("m_Items[0].m_Secret").Value);
            var bad = Read("m_Items[5].name");
            Assert.IsFalse(bad.Ok);
            Assert.AreEqual("index_out_of_range", bad.Reason);
            Assert.AreEqual("[5]", bad.FailedSegment);
        }

        [Test]
        public void DictionaryKey_QuotedOrBare_AndMissingKeySuggests()
        {
            Assert.AreEqual(2, Read("m_Lookup[\"beta\"]").Value);
            Assert.AreEqual(1, Read("m_Lookup['alpha']").Value);
            Assert.AreEqual(1, Read("m_Lookup[alpha]").Value);
            var missing = Read("m_Lookup[\"alpah\"]");
            Assert.IsFalse(missing.Ok);
            Assert.AreEqual("key_not_found", missing.Reason);
            Assert.AreEqual("alpha", missing.DidYouMean);
        }

        [Test]
        public void BadSegment_ReportsSegmentAndDidYouMean()
        {
            var r = Read("m_Helth");
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("member_not_found", r.Reason);
            Assert.AreEqual("m_Health", r.DidYouMean);
            Assert.AreEqual(0, r.FailedIndex);
            Assert.AreEqual("m_Helth", r.FailedSegment);
            CollectionAssert.Contains(r.Available, "m_Health");

            var nested = Read("m_Settings.rnge.min");
            Assert.IsFalse(nested.Ok);
            Assert.AreEqual(1, nested.FailedIndex);
            Assert.AreEqual("range", nested.DidYouMean);
            Assert.AreEqual("m_Settings", nested.ResolvedPath);
        }

        [Test]
        public void PublicOnly_RefusesPrivateWithHint()
        {
            var r = Read("m_Health", includeNonPublic: false);
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("not_public", r.Reason);
            Assert.IsTrue(Read("Health", includeNonPublic: false).Ok);
        }

        [Test]
        public void ThrowingGetter_IsReported_NotThrown()
        {
            var r = Read("ThrowingProp");
            Assert.IsFalse(r.Ok);
            Assert.AreEqual("getter_threw", r.Reason);
            StringAssert.Contains("boom", r.Error);
            Assert.AreEqual(typeof(InvalidOperationException).FullName, r.ExceptionType);
        }

        [Test]
        public void MethodName_IsExplained()
        {
            var r = Read("Bump");
            Assert.AreEqual("is_method", r.Reason);
        }

        [Test]
        public void StaticRoot_ReadsStaticPrivates()
        {
            var r = MemberPathResolver.Resolve(null, typeof(ReflProbeBehaviour), "s_Counter");
            Assert.IsTrue(r.Ok, r.Error);
            Assert.AreEqual(3, r.Value);
            var inst = MemberPathResolver.Resolve(null, typeof(ReflProbeBehaviour), "m_Health");
            Assert.IsFalse(inst.Ok);
            StringAssert.Contains("instance", inst.Error);
        }

        [Test]
        public void Parse_RejectsMalformedPaths()
        {
            foreach (var bad in new[] { "", "a..b", "a[", "a.", "a[1]b", ".a" })
            {
                Assert.IsFalse(MemberPathResolver.TryParse(bad, out _, out var error), bad);
                Assert.IsNotNull(error, bad);
            }
            Assert.IsTrue(MemberPathResolver.TryParse("a.b[3][\"k\\\"q\"].c", out var segs, out var err), err);
            Assert.AreEqual(5, segs.Count);
            Assert.AreEqual("k\"q", segs[3].Key);
            Assert.AreEqual(3L, segs[2].Key);
        }

        [Test]
        public void Apply_WritesNestedStructBackThroughFields()
        {
            var r = MemberPathResolver.Resolve(_probe, null, "m_Settings.range.max", true, stopBeforeLast: true);
            Assert.IsTrue(r.Ok, r.Error);
            Assert.IsTrue(MemberPathResolver.CanApply(r, true, out _, out var why), why);
            Assert.AreEqual(2, MemberPathResolver.WriteBackChain(r.Steps).Count);
            MemberPathResolver.Apply(r, 9f);
            Assert.AreEqual(9f, _probe.Settings.range.max);
            Assert.AreEqual(3f, _probe.Settings.range.min);
        }

        [Test]
        public void Apply_RefusesReadonlyAndConst()
        {
            var ro = MemberPathResolver.Resolve(_probe, null, "m_ReadOnly", true, stopBeforeLast: true);
            Assert.IsFalse(MemberPathResolver.CanApply(ro, true, out var reason, out _));
            Assert.AreEqual("readonly", reason);
            var c = MemberPathResolver.Resolve(_probe, null, "Max", true, stopBeforeLast: true);
            Assert.IsFalse(MemberPathResolver.CanApply(c, true, out reason, out _));
            Assert.AreEqual("const", reason);
            var getterOnly = MemberPathResolver.Resolve(_probe, null, "Health", true, stopBeforeLast: true);
            Assert.IsFalse(MemberPathResolver.CanApply(getterOnly, true, out reason, out _));
            Assert.AreEqual("read_only", reason);
        }
    }

    public class LiveReflectionToolTests
    {
        private const string ProbeName = "McpReflProbe";
        private const string OtherName = "McpReflOther";
        private GameObject _go;
        private GameObject _other;
        private ReflProbeBehaviour _probe;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject(ProbeName);
            _probe = _go.AddComponent<ReflProbeBehaviour>();
            _other = new GameObject(OtherName);
            _other.SetActive(false); // handles must resolve inactive objects too
            ReflStatics.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null) UnityEngine.Object.DestroyImmediate(_go);
            if (_other != null) UnityEngine.Object.DestroyImmediate(_other);
        }

        private static Dictionary<string, object> P(params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in entries) d[k] = v;
            return d;
        }

        private static Dictionary<string, object> Reflect(Dictionary<string, object> args) =>
            (Dictionary<string, object>)ToolRegistry.Execute("reflect", args);

        private static object InvokeRaw(Dictionary<string, object> args) => ToolRegistry.Execute("invoke_member", args);

        private static Dictionary<string, object> Invoke(Dictionary<string, object> args) => (Dictionary<string, object>)InvokeRaw(args);

        private static Dictionary<string, object> Vec(double x, double y, double z) =>
            new Dictionary<string, object> { { "x", x }, { "y", y }, { "z", z } };

        private Dictionary<string, object> OnProbe(params (string key, object value)[] entries)
        {
            var d = P(entries);
            d["target"] = "/" + ProbeName;
            d["component"] = "ReflProbeBehaviour";
            return d;
        }

        private static string Err(Dictionary<string, object> r) =>
            r.TryGetValue("error", out var e) ? e + " | " + MiniJSON.Serialize(r) : null;

        // ─── reflect get_value / list_members ────────────────────

        [Test]
        public void GetValue_ReadsPrivateState_PerPathErrors()
        {
            var r = Reflect(OnProbe(("action", "get_value"), ("paths", new List<object>
            {
                "m_Health", "m_BaseSecret", "m_Range.min", "m_Items[0].name", "m_Lookup[\"alpha\"]", "m_Helth", "ThrowingProp", "transform", "m_Items"
            })));
            Assert.IsFalse(r.ContainsKey("error"), Err(r));
            var values = ((List<object>)r["values"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(9, values.Count);
            Assert.AreEqual(42L, values[0]["value"]);
            Assert.AreEqual("int", values[0]["type"]);
            Assert.AreEqual(11L, values[1]["value"]);
            Assert.AreEqual(1.0, values[2]["value"]);
            Assert.AreEqual("a", values[3]["value"]);
            Assert.AreEqual(1L, values[4]["value"]);
            Assert.AreEqual("member_not_found", values[5]["reason"]);
            Assert.AreEqual("m_Health", values[5]["didYouMean"]);
            Assert.AreEqual("getter_threw", values[6]["reason"]);
            var handle = (Dictionary<string, object>)values[7]["value"];
            Assert.AreEqual("/" + ProbeName, handle["hierarchyPath"]);
            var items = (List<object>)values[8]["value"];
            Assert.AreEqual(2, items.Count);
            Assert.AreEqual("b", ((Dictionary<string, object>)items[1])["name"]);
            Assert.AreEqual(5L, ((Dictionary<string, object>)items[1])["m_Secret"]);
            Assert.AreEqual(2, r["errorCount"]);
        }

        [Test]
        public void GetValue_ComponentDidYouMean_AndStaticType()
        {
            var bad = Reflect(P(("action", "get_value"), ("target", "/" + ProbeName), ("component", "ReflProbeBehavior"), ("paths", new List<object> { "m_Health" })));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, bad["code"]);
            Assert.AreEqual("ReflProbeBehaviour", bad["didYouMean"]);

            var stat = Reflect(P(("action", "get_value"), ("type", "UnityMCP.Tests.ReflStatics"), ("paths", new List<object> { "s_Total", "Total" })));
            Assert.IsFalse(stat.ContainsKey("error"), Err(stat));
            var values = ((List<object>)stat["values"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(10L, values[0]["value"]);
            Assert.AreEqual(10L, values[1]["value"]);
        }

        [Test]
        public void GetValue_RejectsTooManyPaths()
        {
            var paths = Enumerable.Range(0, 51).Select(i => (object)"m_Health").ToList();
            var r = Reflect(OnProbe(("action", "get_value"), ("paths", paths)));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, r["code"]);
        }

        [Test]
        public void ListMembers_IncludesPrivatesWithPreviews_FiltersAndPages()
        {
            var r = Reflect(OnProbe(("action", "list_members"), ("memberKinds", new List<object> { "field" })));
            Assert.IsFalse(r.ContainsKey("error"), Err(r));
            var members = ((List<object>)r["members"]).Cast<Dictionary<string, object>>().ToList();
            var health = members.Single(m => (string)m["name"] == "m_Health");
            Assert.AreEqual(42L, health["value"]);
            Assert.AreEqual("private", health["visibility"]);
            Assert.AreEqual(true, health["serialized"]);
            Assert.AreEqual("ReflProbeBehaviour", health["declaringType"]);
            var baseSecret = members.Single(m => (string)m["name"] == "m_BaseSecret");
            Assert.AreEqual("ReflBaseBehaviour", baseSecret["declaringType"]);
            Assert.AreEqual(false, members.Single(m => (string)m["name"] == "m_Settings")["serialized"]);
            Assert.IsFalse(members.Any(m => (string)m["declaringType"] == "MonoBehaviour"), "Unity base members are hidden by default");

            var filtered = Reflect(OnProbe(("action", "list_members"), ("query", "m_Base")));
            var names = ((List<object>)filtered["members"]).Cast<Dictionary<string, object>>().Select(m => (string)m["name"]).ToList();
            CollectionAssert.AreEquivalent(new[] { "m_BaseSecret", "m_BaseName" }, names);

            var page = Reflect(OnProbe(("action", "list_members"), ("limit", 2L)));
            Assert.AreEqual(2, page["count"]);
            Assert.AreEqual(2, page["nextOffset"]);
            var methods = Reflect(OnProbe(("action", "list_members"), ("memberKinds", new List<object> { "method" }), ("query", "Pick")));
            Assert.AreEqual(3, ((List<object>)methods["members"]).Count);
        }

        [Test]
        public void GetMember_And_Search_HonourIncludeNonPublic()
        {
            var priv = Reflect(P(("action", "get_member"), ("typeName", "UnityMCP.Tests.ReflProbeBehaviour"), ("memberName", "m_BaseSecret")));
            Assert.IsFalse(priv.ContainsKey("error"), Err(priv));
            var publicOnly = Reflect(P(("action", "get_member"), ("typeName", "UnityMCP.Tests.ReflProbeBehaviour"), ("memberName", "m_Health"), ("includeNonPublic", false)));
            Assert.IsTrue(publicOnly.ContainsKey("error"));
            var typeInfo = Reflect(P(("action", "get_type"), ("typeName", "UnityMCP.Tests.ReflProbeBehaviour"), ("includeNonPublic", true), ("memberFilter", "Pick")));
            Assert.AreEqual(3, ((List<string>)typeInfo["methods"]).Count);
        }

        // ─── invoke_member call ──────────────────────────────────

        [Test]
        public void Call_PrivateMethod_WithVector3AndObjectHandleArgs()
        {
            var r = Invoke(OnProbe(("action", "call"), ("member", "Move"), ("args", new List<object> { Vec(1, 2, 3), "/" + OtherName })));
            Assert.AreEqual(true, r["success"], Err(r));
            var result = (Dictionary<string, object>)r["result"];
            Assert.AreEqual(1.0, result["x"]);
            Assert.AreEqual(3.0, result["z"]);
            Assert.AreEqual(new Vector3(1, 2, 3), _probe.LastMoved);
            Assert.AreSame(_other, _probe.LastOther);

            // An instanceId handle (as returned by other tools) works too.
            var byId = Invoke(OnProbe(("action", "call"), ("member", "Move"),
                ("args", new List<object> { new List<object> { 0.0, 1.0, 0.0 }, new Dictionary<string, object> { { "instanceId", ToolRegistry.GetObjectId(_go) } } })));
            Assert.AreEqual(true, byId["success"], Err(byId));
            Assert.AreSame(_go, _probe.LastOther);
        }

        [Test]
        public void Call_OverloadAmbiguity_ListsOverloads_ArgTypesResolves()
        {
            var r = Invoke(OnProbe(("action", "call"), ("member", "Pick"), ("args", new List<object> { 5L })));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, r["code"], Err(r));
            Assert.AreEqual(true, r["ambiguous"]);
            Assert.AreEqual(2, ((List<object>)r["overloads"]).Count);

            var picked = Invoke(OnProbe(("action", "call"), ("member", "Pick"), ("args", new List<object> { 5L }), ("argTypes", new List<object> { "long" })));
            Assert.AreEqual(true, picked["success"], Err(picked));
            Assert.AreEqual(2L, picked["result"]);

            var str = Invoke(OnProbe(("action", "call"), ("member", "Pick"), ("args", new List<object> { "x" })));
            Assert.AreEqual("s", str["result"], Err(str));
        }

        [Test]
        public void Call_UnknownMethod_DidYouMean()
        {
            var r = Invoke(OnProbe(("action", "call"), ("member", "Bmp")));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, r["code"]);
            Assert.AreEqual("Bump", r["didYouMean"]);
        }

        [Test]
        public void Call_OutParam_ReportedInOutArgs()
        {
            var r = Invoke(OnProbe(("action", "call"), ("member", "TryGet"), ("args", new List<object> { "beta" })));
            Assert.AreEqual(true, r["success"], Err(r));
            Assert.AreEqual(2L, ((Dictionary<string, object>)r["outArgs"])["value"]);
        }

        [Test]
        public void Call_GenericMethod_StaticMethod_Logs()
        {
            var echo = Invoke(OnProbe(("action", "call"), ("member", "Echo"), ("genericArgs", new List<object> { "int" }), ("args", new List<object> { 7L })));
            Assert.AreEqual(7L, echo["result"], Err(echo));

            var add = Invoke(P(("action", "call"), ("type", "UnityMCP.Tests.ReflStatics"), ("member", "Add"), ("args", new List<object> { 2L, 3L })));
            Assert.AreEqual(5L, add["result"], Err(add));

            var bump = Invoke(OnProbe(("action", "call"), ("member", "Bump")));
            Assert.AreEqual(true, bump["success"], Err(bump));
            Assert.AreEqual(1, _probe.Calls);
            var logs = ((List<object>)bump["logs"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(logs.Any(l => ((string)l["message"]).Contains("bumped 1")));
        }

        [Test]
        public void Call_Exception_IsStructured()
        {
            var r = Invoke(OnProbe(("action", "call"), ("member", "Boom")));
            Assert.AreEqual(ToolErrorCodes.ToolException, r["code"]);
            Assert.AreEqual(typeof(ArgumentException).FullName, r["exceptionType"]);
            Assert.AreEqual("bad arg", r["exceptionMessage"]);
            Assert.IsTrue(r.ContainsKey("stackTrace"));
        }

        [Test]
        public void Call_Coroutine_IsNotRunWithoutStartCoroutine()
        {
            var r = Invoke(OnProbe(("action", "call"), ("member", "Routine")));
            Assert.AreEqual(true, r["coroutine"], Err(r));
            Assert.AreEqual(false, r["invoked"]);
            Assert.IsFalse(_probe.RoutineRan);
        }

        [Test]
        public void Call_DryRun_DoesNotInvoke()
        {
            var r = Invoke(OnProbe(("action", "call"), ("member", "Bump"), ("dryRun", true)));
            Assert.AreEqual(true, r["dryRun"], Err(r));
            Assert.IsTrue(((string)r["method"]).Contains("Bump"));
            Assert.AreEqual(0, _probe.Calls);

            var move = Invoke(OnProbe(("action", "call"), ("member", "Move"), ("args", new List<object> { Vec(1, 1, 1), "/" + OtherName }), ("dryRun", true)));
            Assert.AreEqual(true, move["dryRun"], Err(move));
            Assert.AreEqual(2, ((List<object>)move["boundArgs"]).Count);
            Assert.IsNull(_probe.LastOther);
        }

        [Test]
        public void Call_CompletedTask_IsUnwrappedSynchronously()
        {
            var raw = InvokeRaw(OnProbe(("action", "call"), ("member", "FastAdd"), ("args", new List<object> { 2L, 3L })));
            Assert.IsInstanceOf<Dictionary<string, object>>(raw);
            var r = (Dictionary<string, object>)raw;
            Assert.AreEqual(5L, r["result"], Err(r));
            Assert.AreEqual(true, r["awaited"]);
        }

        [UnityTest]
        public IEnumerator Call_AsyncTask_IsAwaited()
        {
            var raw = InvokeRaw(OnProbe(("action", "call"), ("member", "SlowAdd"), ("args", new List<object> { 20L, 22L }), ("timeoutMs", 5000L)));
            var task = raw as Task<object>;
            Assert.IsNotNull(task, "a pending Task must be returned for an async method");
            // Wall-clock bound, not a frame count: a batch-mode editor can run 1000
            // frames faster than the method's 30 ms delay, which made this flaky.
            var deadline = System.DateTime.UtcNow.AddSeconds(5);
            while (!task.IsCompleted && System.DateTime.UtcNow < deadline) yield return null;
            Assert.IsTrue(task.IsCompleted, "the awaited task did not complete");
            var r = (Dictionary<string, object>)task.Result;
            Assert.AreEqual(42L, r["result"], Err(r));
            Assert.AreEqual(true, r["awaited"]);
        }

        // ─── invoke_member set_value ─────────────────────────────

        [Test]
        public void SetValue_PrivateStructField_WritesBack()
        {
            var r = Invoke(OnProbe(("action", "set_value"), ("path", "m_Settings.range.max"), ("value", 9.5)));
            Assert.AreEqual(true, r["success"], Err(r));
            Assert.AreEqual(9.5f, _probe.Settings.range.max);
            Assert.AreEqual(3f, _probe.Settings.range.min);
            Assert.AreEqual(9.5, r["value"]);
            Assert.AreEqual(4.0, r["previous"]);
            Assert.AreEqual("not_serialized", ((Dictionary<string, object>)r["undo"])["coverage"]);

            var serialized = Invoke(OnProbe(("action", "set_value"), ("path", "m_Range.min"), ("value", 5L)));
            Assert.AreEqual(true, serialized["success"], Err(serialized));
            Assert.AreEqual(5f, _probe.Range.min);
            Assert.AreEqual("recorded", ((Dictionary<string, object>)serialized["undo"])["coverage"]);
        }

        [Test]
        public void SetValue_UndoReverts()
        {
            var r = Invoke(OnProbe(("action", "set_value"), ("path", "m_Health"), ("value", 100L)));
            Assert.AreEqual(true, r["success"], Err(r));
            Assert.AreEqual(100, _probe.Health);
            Undo.PerformUndo();
            Assert.AreEqual(42, _probe.Health, "one Ctrl+Z must revert the set_value");
        }

        [Test]
        public void SetValue_DryRun_ChangesNothing_AndReportsPlan()
        {
            var r = Invoke(OnProbe(("action", "set_value"), ("path", "m_Health"), ("value", 7L), ("dryRun", true)));
            Assert.AreEqual(true, r["dryRun"], Err(r));
            Assert.AreEqual(42L, r["previous"]);
            Assert.AreEqual(7L, r["value"]);
            Assert.AreEqual(42, _probe.Health);
        }

        [Test]
        public void SetValue_Refusals_AreStructured()
        {
            var ro = Invoke(OnProbe(("action", "set_value"), ("path", "m_ReadOnly"), ("value", 1L)));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, ro["code"]);
            Assert.AreEqual("readonly", ro["reason"]);

            var badType = Invoke(OnProbe(("action", "set_value"), ("path", "m_Health"), ("value", "lots")));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, badType["code"]);
            Assert.AreEqual("int", badType["expectedType"]);

            var typo = Invoke(OnProbe(("action", "set_value"), ("path", "m_Helth"), ("value", 1L)));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, typo["code"]);
            Assert.AreEqual("m_Health", typo["didYouMean"]);
        }

        [Test]
        public void SetValue_DictionaryEntryAndStatic()
        {
            var r = Invoke(OnProbe(("action", "set_value"), ("path", "m_Lookup[\"gamma\"]"), ("value", 3L)));
            Assert.AreEqual(true, r["success"], Err(r));
            var read = Reflect(OnProbe(("action", "get_value"), ("path", "m_Lookup[\"gamma\"]")));
            Assert.AreEqual(3L, ((Dictionary<string, object>)((List<object>)read["values"])[0])["value"], Err(read));

            var stat = Invoke(P(("action", "set_value"), ("type", "ReflStatics"), ("path", "s_Total"), ("value", 25L)));
            Assert.AreEqual(true, stat["success"], Err(stat));
            Assert.AreEqual(25, ReflStatics.Total);
            Assert.AreEqual("none", ((Dictionary<string, object>)stat["undo"])["coverage"]);
        }

        [Test]
        public void SetValue_TransformPositionThroughProperty()
        {
            var r = Invoke(OnProbe(("action", "set_value"), ("path", "transform.position.y"), ("value", 4L)));
            Assert.AreEqual(true, r["success"], Err(r));
            Assert.AreEqual(4f, _go.transform.position.y);
            Undo.PerformUndo();
            Assert.AreEqual(0f, _go.transform.position.y);
        }

        // ─── policy / wait_for ───────────────────────────────────

        [Test]
        public void BatchPolicy_CallIsNotBatchable_SetValueIs()
        {
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("invoke_member", "call").Class);
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("invoke_member", "set_value").Class);
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("reflect", "get_value").Class);
        }

        [Test]
        public void WaitFor_IncludeNonPublic_ReadsPrivateMembers()
        {
            var raw = new Dictionary<string, object>
            {
                { "member", "m_Health" },
                { "findType", typeof(ReflProbeBehaviour).FullName },
                { "op", "equals" },
                { "value", 42L }
            };
            Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var publicOnly, out var error), error);
            var refused = new WaitConditionEvaluator(publicOnly).Observe();
            Assert.IsFalse(refused.Ok);
            StringAssert.Contains("includeNonPublic", refused.Error);

            raw["includeNonPublic"] = true;
            Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var withPrivate, out error), error);
            var obs = new WaitConditionEvaluator(withPrivate).Observe();
            Assert.IsTrue(obs.Ok, obs.Error);
            Assert.AreEqual(42, obs.Value);

            raw["member"] = "m_Range.max";
            Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var nested, out error), error);
            var nestedObs = new WaitConditionEvaluator(nested).Observe();
            Assert.IsTrue(nestedObs.Ok, nestedObs.Error);
            Assert.AreEqual(2f, nestedObs.Value);
        }
    }
}

#endif
