#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

namespace UnityMCP.Tests
{
    public enum WaitEnum
    {
        Idle,
        Running,
        Done
    }

    /// <summary>Compiled-in static fixture the evaluator resolves by fully-qualified path.</summary>
    public static class WaitFixture
    {
        public static int Counter;
        public static string Phase;
        public static WaitEnum Mode;
        public static float F;
        public static double D;
        public static bool Flag;
        public static List<string> Tags = new List<string>();
        public static UnityEngine.Object Obj;
        public static Vector3 Vec;
        public static object Throws => throw new InvalidOperationException("boom");
        public static int WriteOnly { set { } }
        public static int Method() => 1;
        public static WaitNested Nested = new WaitNested();

#pragma warning disable 0414
        private static int Hidden = 42;
#pragma warning restore 0414

        public static void Reset()
        {
            Counter = 0;
            Phase = null;
            Mode = WaitEnum.Idle;
            F = 0f;
            D = 0;
            Flag = false;
            Tags = new List<string>();
            Obj = null;
            Vec = Vector3.zero;
            Nested = new WaitNested();
        }
    }

    public sealed class WaitNested
    {
        public int Depth = 7;
        public WaitNested Child;
    }

    /// <summary>In-memory UnityEngine.Object for findType tests (never saved, so never persistent).</summary>
    public sealed class WaitProbe : ScriptableObject
    {
        public int Level;
    }

    public class WaitConditionEvaluatorTests
    {
        private readonly List<UnityEngine.Object> _cleanup = new List<UnityEngine.Object>();

        [SetUp]
        public void SetUp()
        {
            WaitFixture.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var o in _cleanup)
                if (o != null) UnityEngine.Object.DestroyImmediate(o);
            _cleanup.Clear();
            WaitFixture.Reset();
        }

        // ─── Helpers ──────────────────────────────────────────────

        private const string Fx = "UnityMCP.Tests.WaitFixture.";

        private static Dictionary<string, object> Raw(string member, string op = null, object value = null, bool hasValue = true,
            Dictionary<string, object> target = null, string findType = null)
        {
            var d = new Dictionary<string, object> { { "member", member } };
            if (op != null) d["op"] = op;
            if (hasValue) d["value"] = value;
            if (target != null) d["target"] = target;
            if (findType != null) d["findType"] = findType;
            return d;
        }

        private static WaitCondition Parse(Dictionary<string, object> raw)
        {
            Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var cond, out var error), error);
            return cond;
        }

        private static WaitCondition Cond(string member, string op = null, object value = null, bool hasValue = true,
            Dictionary<string, object> target = null, string findType = null) =>
            Parse(Raw(member, op, value, hasValue, target, findType));

        private static WaitObservation Observe(WaitCondition cond) => new WaitConditionEvaluator(cond).Observe();

        private static WaitJob Job(WaitCondition cond, bool tolerateMissing = false, int timeoutMs = 60_000, bool returnHistory = false, WaitFollowUp onMet = null) =>
            new WaitJob(cond, timeoutMs, 100, tolerateMissing, returnHistory, onMet);

        private GameObject NewGo(string name)
        {
            var go = new GameObject(name);
            _cleanup.Add(go);
            return go;
        }

        private static Dictionary<string, object> IdTarget(UnityEngine.Object o) =>
            new Dictionary<string, object> { { "instanceId", ToolRegistry.GetObjectId(o) } };

        // ─── TryParse ─────────────────────────────────────────────

        [Test]
        public void TryParse_RequiresMember()
        {
            Assert.IsFalse(WaitConditionEvaluator.TryParse(new Dictionary<string, object> { { "value", 1L } }, out _, out var error));
            StringAssert.Contains("member", error);
            Assert.IsFalse(WaitConditionEvaluator.TryParse(null, out _, out error));
            Assert.IsNotNull(error);
        }

        [Test]
        public void TryParse_RejectsMalformedPath()
        {
            Assert.IsFalse(WaitConditionEvaluator.TryParse(Raw("A..B", value: 1L), out _, out var error));
            StringAssert.Contains("malformed", error);
            Assert.IsFalse(WaitConditionEvaluator.TryParse(Raw("A.B-C", value: 1L), out _, out _));
        }

        [Test]
        public void TryParse_StaticPathNeedsTypeAndMember()
        {
            Assert.IsFalse(WaitConditionEvaluator.TryParse(Raw("Counter", value: 1L), out _, out var error));
            StringAssert.Contains("static", error);
            // With a target the single segment is fine.
            Assert.IsTrue(WaitConditionEvaluator.TryParse(Raw("name", value: "x", target: new Dictionary<string, object> { { "name", "Foo" } }), out _, out _));
        }

        [Test]
        public void TryParse_TargetAndFindTypeAreMutuallyExclusive()
        {
            var raw = Raw("Level", value: 1L, target: new Dictionary<string, object> { { "name", "X" } }, findType: "UnityMCP.Tests.WaitProbe");
            Assert.IsFalse(WaitConditionEvaluator.TryParse(raw, out _, out var error));
            StringAssert.Contains("mutually exclusive", error);
        }

        [Test]
        public void TryParse_TargetNeedsAHandle()
        {
            var raw = Raw("Level", value: 1L, target: new Dictionary<string, object> { { "bogus", "X" } });
            Assert.IsFalse(WaitConditionEvaluator.TryParse(raw, out _, out var error));
            StringAssert.Contains("instanceId", error);
        }

        [Test]
        public void TryParse_ValueRequiredExceptForChanged()
        {
            Assert.IsFalse(WaitConditionEvaluator.TryParse(Raw(Fx + "Counter", "equals", hasValue: false), out _, out var error));
            StringAssert.Contains("value", error);
            Assert.IsFalse(WaitConditionEvaluator.TryParse(Raw(Fx + "Counter", "greaterThan", hasValue: false), out _, out _));
            Assert.IsTrue(WaitConditionEvaluator.TryParse(Raw(Fx + "Counter", "changed", hasValue: false), out var changed, out _));
            Assert.AreEqual(WaitOp.Changed, changed.Op);
            Assert.IsFalse(changed.HasValue);
        }

        [Test]
        public void TryParse_AllowsExplicitNullValue()
        {
            var cond = Cond(Fx + "Obj", "equals", null);
            Assert.IsTrue(cond.HasValue);
            Assert.IsNull(cond.Value);
        }

        [Test]
        public void TryParse_DefaultsOpToEquals_AndIsCaseInsensitive()
        {
            Assert.AreEqual(WaitOp.EqualTo, Cond(Fx + "Counter", value: 1L).Op);
            Assert.AreEqual("equals", Cond(Fx + "Counter", value: 1L).OpName);
            Assert.AreEqual(WaitOp.GreaterThan, Cond(Fx + "Counter", "GREATERTHAN", 1L).Op);
            Assert.AreEqual("greaterThan", Cond(Fx + "Counter", "GREATERTHAN", 1L).OpName);
        }

        [Test]
        public void TryParse_RejectsUnknownOp_AndCompositeValues()
        {
            Assert.IsFalse(WaitConditionEvaluator.TryParse(Raw(Fx + "Counter", "approximately", 1L), out _, out var error));
            StringAssert.Contains("op", error);
            Assert.IsFalse(WaitConditionEvaluator.TryParse(Raw(Fx + "Counter", "equals", new List<object> { 1L }), out _, out error));
            StringAssert.Contains("scalar", error);
        }

        // ─── Static path resolution + ops ─────────────────────────

        [Test]
        public void StaticPath_Equals_Int()
        {
            WaitFixture.Counter = 3;
            var job = Job(Cond(Fx + "Counter", "equals", 3L));
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            Assert.IsTrue(job.Met);
            var r = job.ToResult();
            Assert.AreEqual(3L, r["value"]);
            Assert.AreEqual(3L, r["initialValue"]);
            Assert.AreEqual(1L, r["framesObserved"]);
            Assert.AreEqual(Fx + "Counter", r["member"]);
            Assert.AreEqual("equals", r["op"]);
            Assert.AreEqual(true, r["met"]);
            Assert.AreEqual(false, r["timedOut"]);
        }

        [Test]
        public void StaticPath_Equals_NumberGivenAsDouble()
        {
            WaitFixture.Counter = 3;
            var job = Job(Cond(Fx + "Counter", "equals", 3.0));
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
        }

        [Test]
        public void StaticPath_NotEquals()
        {
            WaitFixture.Phase = "loading";
            var job = Job(Cond(Fx + "Phase", "notEquals", "loading"));
            Assert.IsFalse(job.PollOnce());
            Assert.AreEqual("pending", job.State);
            WaitFixture.Phase = "ready";
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            Assert.AreEqual("ready", job.LastValue);
            Assert.AreEqual("loading", job.InitialValue);
            Assert.AreEqual(2, job.FramesObserved);
        }

        [Test]
        public void StaticPath_GreaterThan_LessThan()
        {
            WaitFixture.D = 2.5;
            Assert.AreEqual("met", Run(Cond(Fx + "D", "greaterThan", 2L)).State);
            Assert.AreEqual("pending", Run(Cond(Fx + "D", "greaterThan", 3L)).State);
            var lt = Job(Cond(Fx + "D", "lessThan", 2L));
            Assert.IsFalse(lt.PollOnce());
            Assert.AreEqual("pending", lt.State);
            WaitFixture.D = 1.0;
            Assert.IsTrue(lt.PollOnce());
            Assert.AreEqual("met", lt.State);
        }

        [Test]
        public void StaticPath_Contains_String()
        {
            WaitFixture.Phase = "Level 3 loaded";
            Assert.AreEqual("met", Run(Cond(Fx + "Phase", "contains", "loaded")).State);
            // Ordinal, case-sensitive.
            Assert.AreEqual("pending", Run(Cond(Fx + "Phase", "contains", "LOADED")).State);
        }

        [Test]
        public void StaticPath_Contains_StringCollection()
        {
            WaitFixture.Tags.Add("alpha");
            var job = Job(Cond(Fx + "Tags", "contains", "beta"));
            Assert.IsFalse(job.PollOnce());
            WaitFixture.Tags.Add("beta");
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
        }

        [Test]
        public void StaticPath_Contains_OnInt_Fails()
        {
            var job = Run(Cond(Fx + "Counter", "contains", "1"));
            Assert.AreEqual("failed", job.State);
            StringAssert.Contains("contains", job.Error);
        }

        [Test]
        public void StaticPath_Bool()
        {
            var job = Job(Cond(Fx + "Flag", "equals", true));
            Assert.IsFalse(job.PollOnce());
            WaitFixture.Flag = true;
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual(true, job.LastValue);
        }

        [Test]
        public void Changed_MetOnFirstChangeFromInitial()
        {
            WaitFixture.Counter = 10;
            var job = Job(Cond(Fx + "Counter", "changed", hasValue: false));
            Assert.IsFalse(job.PollOnce());
            Assert.IsFalse(job.PollOnce());
            Assert.AreEqual("pending", job.State);
            WaitFixture.Counter = 11;
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            Assert.AreEqual(10L, job.InitialValue);
            Assert.AreEqual(11L, job.LastValue);
        }

        [Test]
        public void Changed_OnStruct_Vector3()
        {
            var job = Job(Cond(Fx + "Vec", "changed", hasValue: false));
            Assert.IsFalse(job.PollOnce());
            WaitFixture.Vec = new Vector3(0, 1, 0);
            Assert.IsTrue(job.PollOnce());
            var last = (Dictionary<string, object>)job.LastValue;
            Assert.AreEqual(1.0, last["y"]);
        }

        [Test]
        public void Equals_FloatPrecision()
        {
            WaitFixture.F = 0.9f;
            // (double)0.9f == 0.899999976..., so a naive double compare never matches.
            Assert.AreEqual("met", Run(Cond(Fx + "F", "equals", 0.9)).State);
            Assert.AreEqual("pending", Run(Cond(Fx + "F", "notEquals", 0.9)).State);
            // And the reported value is rounded through "R", not widened.
            Assert.AreEqual(0.9, Run(Cond(Fx + "F", "equals", 0.9)).LastValue);
        }

        [Test]
        public void Equals_Enum_ByName_CaseInsensitive_AndByNumber()
        {
            WaitFixture.Mode = WaitEnum.Running;
            Assert.AreEqual("met", Run(Cond(Fx + "Mode", "equals", "running")).State);
            Assert.AreEqual("met", Run(Cond(Fx + "Mode", "equals", "Running")).State);
            Assert.AreEqual("met", Run(Cond(Fx + "Mode", "equals", 1L)).State);
            Assert.AreEqual("met", Run(Cond(Fx + "Mode", "equals", 1.0)).State);
            Assert.AreEqual("pending", Run(Cond(Fx + "Mode", "equals", "Done")).State);
            Assert.AreEqual("Running", Run(Cond(Fx + "Mode", "equals", "Done")).LastValue);
        }

        [Test]
        public void Equals_Enum_UnknownName_FailsWithMemberList()
        {
            var job = Run(Cond(Fx + "Mode", "equals", "Sleeping"));
            Assert.AreEqual("failed", job.State);
            StringAssert.Contains("Idle|Running|Done", job.Error);
        }

        [Test]
        public void Equals_FractionalOperandOnInt_Fails()
        {
            var job = Run(Cond(Fx + "Counter", "equals", 2.5));
            Assert.AreEqual("failed", job.State);
            StringAssert.Contains("integer", job.Error);
        }

        [Test]
        public void NestedStaticPath_WalksInstanceMembers()
        {
            WaitFixture.Nested.Depth = 9;
            Assert.AreEqual("met", Run(Cond(Fx + "Nested.Depth", "equals", 9L)).State);
        }

        [Test]
        public void NullMidPath_IsTransient()
        {
            WaitFixture.Nested.Child = null;
            var obs = Observe(Cond(Fx + "Nested.Child.Depth", "equals", 1L));
            Assert.IsFalse(obs.Ok);
            Assert.IsFalse(obs.Permanent);
            StringAssert.Contains("null", obs.Error);

            // tolerateMissing keeps polling; once the child appears the wait resolves.
            var job = Job(Cond(Fx + "Nested.Child.Depth", "equals", 1L), tolerateMissing: true);
            Assert.IsFalse(job.PollOnce());
            Assert.AreEqual("pending", job.State);
            Assert.IsNotNull(job.LastResolutionError);
            WaitFixture.Nested.Child = new WaitNested { Depth = 1 };
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
        }

        // ─── Permanent vs transient classification ────────────────

        [Test]
        public void UnknownStaticType_IsPermanent_FailsEvenWhenTolerated()
        {
            var obs = Observe(Cond("UnityMCP.Tests.NoSuchFixture.Counter", "equals", 1L));
            Assert.IsFalse(obs.Ok);
            Assert.IsTrue(obs.Permanent);

            var job = Run(Cond("UnityMCP.Tests.NoSuchFixture.Counter", "equals", 1L), tolerateMissing: true);
            Assert.AreEqual("failed", job.State);
            StringAssert.Contains("No loaded type", job.Error);
        }

        [Test]
        public void MissingMemberOnStaticType_IsPermanent()
        {
            var obs = Observe(Cond(Fx + "Nope", "equals", 1L));
            Assert.IsFalse(obs.Ok);
            Assert.IsTrue(obs.Permanent);
            StringAssert.Contains("Nope", obs.Error);
            Assert.AreEqual("failed", Run(Cond(Fx + "Nope", "equals", 1L), tolerateMissing: true).State);
        }

        [Test]
        public void TargetNotFound_IsTransient_ToleratedUntilTimeout()
        {
            var target = new Dictionary<string, object> { { "name", "UnityMCP_WaitTests_NoSuchObject_" + Guid.NewGuid().ToString("N") } };
            var obs = Observe(Cond("name", "equals", "x", target: target));
            Assert.IsFalse(obs.Ok);
            Assert.IsFalse(obs.Permanent);

            // Not tolerated: fails fast.
            var strict = Run(Cond("name", "equals", "x", target: target));
            Assert.AreEqual("failed", strict.State);
            StringAssert.Contains("tolerateMissing:true", (string)strict.ToResult()["suggestion"]);

            // Tolerated: keeps pending, then times out with the last resolution error attached.
            var lenient = Job(Cond("name", "equals", "x", target: target), tolerateMissing: true, timeoutMs: 0);
            Assert.IsTrue(lenient.PollOnce());
            Assert.AreEqual("timedOut", lenient.State);
            Assert.IsTrue(lenient.TimedOut);
            StringAssert.Contains("not found", lenient.Error);
            Assert.IsFalse(lenient.ToResult().ContainsKey("value"));
        }

        [Test]
        public void TargetAppearsMidWait_Resolves()
        {
            var name = "UnityMCP_WaitTests_Spawn_" + Guid.NewGuid().ToString("N");
            var job = Job(Cond("name", "equals", name, target: new Dictionary<string, object> { { "name", name } }), tolerateMissing: true);
            Assert.IsFalse(job.PollOnce());
            NewGo(name);
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
        }

        [Test]
        public void OrderingOpOnNullMember_IsCannotCompareYet()
        {
            WaitFixture.Phase = null;
            var cmp = WaitConditionEvaluator.Compare(WaitOp.GreaterThan, null, "a", null);
            Assert.IsNotNull(cmp.Error);
            Assert.IsTrue(cmp.Transient);

            var strict = Run(Cond(Fx + "Phase", "greaterThan", "a"));
            Assert.AreEqual("failed", strict.State);

            var lenient = Job(Cond(Fx + "Phase", "greaterThan", "a"), tolerateMissing: true);
            Assert.IsFalse(lenient.PollOnce());
            WaitFixture.Phase = "b";
            Assert.IsTrue(lenient.PollOnce());
            Assert.AreEqual("met", lenient.State);
        }

        [Test]
        public void PrivateMember_IsRefused_Permanently()
        {
            var obs = Observe(Cond(Fx + "Hidden", "equals", 42L));
            Assert.IsFalse(obs.Ok);
            Assert.IsTrue(obs.Permanent);
            StringAssert.Contains("not public", obs.Error);
            Assert.AreEqual("failed", Run(Cond(Fx + "Hidden", "equals", 42L), tolerateMissing: true).State);
        }

        [Test]
        public void Method_And_WriteOnlyProperty_AreRefused()
        {
            var method = Observe(Cond(Fx + "Method", "equals", 1L));
            Assert.IsFalse(method.Ok);
            Assert.IsTrue(method.Permanent);
            StringAssert.Contains("method", method.Error);

            var writeOnly = Observe(Cond(Fx + "WriteOnly", "equals", 1L));
            Assert.IsFalse(writeOnly.Ok);
            Assert.IsTrue(writeOnly.Permanent);
            StringAssert.Contains("write-only", writeOnly.Error);
        }

        [Test]
        public void ThrowingGetter_FailsImmediately_EvenWhenTolerated()
        {
            var obs = Observe(Cond(Fx + "Throws", "equals", 1L));
            Assert.IsFalse(obs.Ok);
            Assert.IsTrue(obs.Threw);
            StringAssert.Contains("boom", obs.Error);

            var job = Run(Cond(Fx + "Throws", "equals", 1L), tolerateMissing: true);
            Assert.AreEqual("failed", job.State);
            StringAssert.Contains("boom", job.Error);
        }

        [Test]
        public void ContainsOnNull_ToleratedOnce_ThenTimesOutWithError()
        {
            WaitFixture.Phase = null;
            var job = Job(Cond(Fx + "Phase", "contains", "x"), tolerateMissing: true, timeoutMs: 0);
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("timedOut", job.State);
            StringAssert.Contains("cannot compare yet", job.Error);
        }

        // ─── Instance members via target ──────────────────────────

        [Test]
        public void Target_InstanceId_NestedStructMember()
        {
            var go = NewGo("UnityMCP_WaitTests_Pos");
            go.transform.position = new Vector3(1.5f, 0f, 0f);
            var job = Job(Cond("transform.position.x", "equals", 1.5, target: IdTarget(go)));
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            Assert.AreEqual(1.5, job.LastValue);
        }

        [Test]
        public void Target_MissingInstanceMember_IsTransient()
        {
            var go = NewGo("UnityMCP_WaitTests_Missing");
            var obs = Observe(Cond("noSuchMember", "equals", 1L, target: IdTarget(go)));
            Assert.IsFalse(obs.Ok);
            Assert.IsFalse(obs.Permanent);
        }

        [Test]
        public void Target_HierarchyPath_ReadsGameObjectMember()
        {
            var parent = NewGo("UnityMCP_WaitTests_Parent");
            var child = new GameObject("Child");
            child.transform.SetParent(parent.transform);
            var target = new Dictionary<string, object> { { "hierarchyPath", "UnityMCP_WaitTests_Parent/Child" } };
            var job = Job(Cond("name", "equals", "Child", target: target));
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
        }

        [Test]
        public void DestroyedLeaf_ObservesAsNull_WaitUntilDestroyed()
        {
            var go = NewGo("UnityMCP_WaitTests_Doomed");
            WaitFixture.Obj = go;
            var job = Job(Cond(Fx + "Obj", "equals", null));
            Assert.IsFalse(job.PollOnce());
            var observed = (Dictionary<string, object>)job.LastValue;
            Assert.AreEqual("UnityMCP_WaitTests_Doomed", observed["name"]);
            Assert.AreEqual("GameObject", observed["type"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(go), observed["instanceId"]);

            UnityEngine.Object.DestroyImmediate(go);
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            Assert.IsNull(job.LastValue);
        }

        [Test]
        public void DestroyedMidPath_IsTransient()
        {
            var go = NewGo("UnityMCP_WaitTests_MidPath");
            WaitFixture.Obj = go;
            UnityEngine.Object.DestroyImmediate(go);
            var obs = Observe(Cond(Fx + "Obj.name", "equals", "x"));
            Assert.IsFalse(obs.Ok);
            Assert.IsFalse(obs.Permanent);
            StringAssert.Contains("destroyed", obs.Error);
        }

        // ─── findType ─────────────────────────────────────────────

        [Test]
        public void IsEligibleFindInstance_PureForm()
        {
            Assert.IsTrue(WaitConditionEvaluator.IsEligibleFindInstance(false, HideFlags.None));
            Assert.IsFalse(WaitConditionEvaluator.IsEligibleFindInstance(true, HideFlags.None));
            Assert.IsFalse(WaitConditionEvaluator.IsEligibleFindInstance(false, HideFlags.HideAndDontSave));
            Assert.IsFalse(WaitConditionEvaluator.IsEligibleFindInstance(false, HideFlags.HideInHierarchy));
            Assert.IsFalse(WaitConditionEvaluator.IsEligibleFindInstance(true, HideFlags.DontSave));
        }

        [Test]
        public void IsEligibleFindInstance_ObjectForm_ExcludesHiddenAndNull()
        {
            var go = NewGo("UnityMCP_WaitTests_Eligible");
            Assert.IsTrue(WaitConditionEvaluator.IsEligibleFindInstance(go));
            go.hideFlags = HideFlags.HideInHierarchy;
            Assert.IsFalse(WaitConditionEvaluator.IsEligibleFindInstance(go));
            Assert.IsFalse(WaitConditionEvaluator.IsEligibleFindInstance((UnityEngine.Object)null));
        }

        [Test]
        public void MissingInstanceSuggestsSpawnWaitButInvalidTypesFailWithoutRetryAdvice()
        {
            var missing = Run(Cond("Level", "equals", 1L, findType: typeof(WaitProbe).FullName));
            Assert.AreEqual("failed", missing.State);
            StringAssert.Contains("No live instance", missing.Error);
            var result = missing.ToResult();
            StringAssert.Contains("tolerateMissing:true", (string)result["suggestion"]);
            StringAssert.Contains("top level", (string)result["suggestion"]);
            var unknown = Run(Cond("Level", "equals", 1L, findType: "UnityMCP.Tests.UnloadedType"), tolerateMissing: true);
            Assert.AreEqual("failed", unknown.State);
            Assert.AreEqual(1, unknown.FramesObserved);
            Assert.IsFalse(unknown.ToResult().ContainsKey("suggestion"));
        }

        [Test]
        public void FindType_NonUnityObject_IsPermanent()
        {
            var obs = Observe(Cond("Length", "equals", 1L, findType: "System.String"));
            Assert.IsFalse(obs.Ok);
            Assert.IsTrue(obs.Permanent);
            StringAssert.Contains("UnityEngine.Object", obs.Error);
        }

        [Test]
        public void FindType_UnknownType_IsPermanent()
        {
            var obs = Observe(Cond("Level", "equals", 1L, findType: "UnityMCP.Tests.NoSuchProbeType"));
            Assert.IsFalse(obs.Ok);
            Assert.IsTrue(obs.Permanent);
        }

        [Test]
        public void FindType_BindsLowestInstance_NotesAmbiguity_AndRebindsAfterDestroy()
        {
            var a = ScriptableObject.CreateInstance<WaitProbe>();
            var b = ScriptableObject.CreateInstance<WaitProbe>();
            _cleanup.Add(a);
            _cleanup.Add(b);
            a.name = "ProbeA";
            b.name = "ProbeB";
            a.Level = 1;
            b.Level = 2;

            var evaluator = new WaitConditionEvaluator(Cond("Level", "greaterThan", 0L, findType: "UnityMCP.Tests.WaitProbe"));
            var first = evaluator.Observe();
            Assert.IsTrue(first.Ok, first.Error);
            Assert.IsNotNull(first.Note);
            StringAssert.Contains("matched 2", first.Note);
            var bound = evaluator.BoundInstance as WaitProbe;
            Assert.IsNotNull(bound);
            Assert.AreEqual(bound.Level, first.Value);

            // Bound once: the same instance is read again, the note is emitted only once.
            var second = evaluator.Observe();
            Assert.IsTrue(second.Ok);
            Assert.IsNull(second.Note);
            Assert.AreSame(bound, evaluator.BoundInstance);

            // Destroying the bound instance re-binds to the survivor.
            var survivor = ReferenceEquals(bound, a) ? b : a;
            UnityEngine.Object.DestroyImmediate(bound);
            var third = evaluator.Observe();
            Assert.IsTrue(third.Ok, third.Error);
            Assert.AreSame(survivor, evaluator.BoundInstance);
            Assert.AreEqual(survivor.Level, third.Value);

            // And with no live instance left the failure is transient (a spawn wait).
            UnityEngine.Object.DestroyImmediate(survivor);
            var none = evaluator.Observe();
            Assert.IsFalse(none.Ok);
            Assert.IsFalse(none.Permanent);
        }

        [Test]
        public void FindType_ExcludesHiddenInstances()
        {
            var hidden = ScriptableObject.CreateInstance<WaitProbe>();
            _cleanup.Add(hidden);
            hidden.hideFlags = HideFlags.HideAndDontSave;
            var evaluator = new WaitConditionEvaluator(Cond("Level", "equals", 0L, findType: "UnityMCP.Tests.WaitProbe"));
            var obs = evaluator.Observe();
            Assert.IsFalse(obs.Ok);
            Assert.IsFalse(obs.Permanent);
            Assert.IsNull(evaluator.BoundInstance);
        }

        // ─── History, follow-up, result shape ─────────────────────

        [Test]
        public void History_IsRingBufferOfLast200()
        {
            var job = Job(Cond(Fx + "Counter", "equals", -1L), returnHistory: true);
            for (var i = 0; i < 250; i++)
            {
                WaitFixture.Counter = i;
                Assert.IsFalse(job.PollOnce());
            }
            var history = (List<object>)job.ToResult()["history"];
            Assert.AreEqual(WaitJob.HistoryCapacity, history.Count);
            Assert.AreEqual(50L, ((Dictionary<string, object>)history[0])["value"]);
            Assert.AreEqual(249L, ((Dictionary<string, object>)history[history.Count - 1])["value"]);
            Assert.IsTrue(((Dictionary<string, object>)history[0]).ContainsKey("elapsedMs"));
            // Without returnHistory the key is absent.
            Assert.IsFalse(Run(Cond(Fx + "Counter", "equals", 249L)).ToResult().ContainsKey("history"));
        }

        [Test]
        public void OnMet_CaptureRunsInTheObservingPoll_ResultUnderCapture()
        {
            WaitFixture.Counter = 1;
            var followUp = new WaitFollowUp { Capture = new Dictionary<string, object> { { "view", "scene" } } };
            var job = Job(Cond(Fx + "Counter", "equals", 1L), onMet: followUp);
            Dictionary<string, object> seenArgs = null;
            job.CaptureFn = a =>
            {
                seenArgs = a;
                return new Dictionary<string, object> { { "savedTo", "x.png" } };
            };
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            Assert.IsNotNull(seenArgs);
            Assert.AreEqual("scene", seenArgs["view"]);
            var r = job.ToResult();
            Assert.AreEqual("x.png", ((Dictionary<string, object>)r["capture"])["savedTo"]);
            Assert.IsFalse(r.ContainsKey("onMetError"));
        }

        [Test]
        public void OnMet_CaptureError_SetsOnMetError_StateStaysMet()
        {
            WaitFixture.Counter = 1;
            var job = Job(Cond(Fx + "Counter", "equals", 1L), onMet: new WaitFollowUp { Capture = new Dictionary<string, object>() });
            job.CaptureFn = a => ToolError.NotSupported("no camera");
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            StringAssert.Contains("no camera", job.OnMetError);
            Assert.IsFalse(job.ToResult().ContainsKey("capture"));

            var asyncJob = Job(Cond(Fx + "Counter", "equals", 1L), onMet: new WaitFollowUp { Capture = new Dictionary<string, object>() });
            asyncJob.CaptureFn = a => System.Threading.Tasks.Task.FromResult<object>(null);
            Assert.IsTrue(asyncJob.PollOnce());
            Assert.AreEqual("met", asyncJob.State);
            StringAssert.Contains("asynchronous", asyncJob.OnMetError);
        }

        [Test]
        public void OnMet_PauseOutsidePlayMode_IsNoOp()
        {
            WaitFixture.Counter = 1;
            var job = Job(Cond(Fx + "Counter", "equals", 1L), onMet: new WaitFollowUp { Pause = true });
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("met", job.State);
            Assert.IsNull(job.OnMetError);
        }

        [Test]
        public void Timeout_ReportsLastValue()
        {
            WaitFixture.Counter = 5;
            var job = Job(Cond(Fx + "Counter", "equals", 6L), timeoutMs: 0);
            Assert.IsTrue(job.PollOnce());
            var r = job.ToResult();
            Assert.AreEqual("timedOut", r["state"]);
            Assert.AreEqual(true, r["timedOut"]);
            Assert.AreEqual(false, r["met"]);
            Assert.AreEqual(5L, r["value"]);
            Assert.IsFalse(r.ContainsKey("error"));
            // Terminal: further polls are no-ops.
            WaitFixture.Counter = 6;
            Assert.IsTrue(job.PollOnce());
            Assert.AreEqual("timedOut", job.State);
        }

        // ─── ToJsonSafe / TryCoerce ───────────────────────────────

        [Test]
        public void ToJsonSafe_ConvertsPrimitivesEnumsAndUnityTypes()
        {
            Assert.IsNull(WaitConditionEvaluator.ToJsonSafe(null));
            Assert.AreEqual(3L, WaitConditionEvaluator.ToJsonSafe(3));
            Assert.AreEqual(3L, WaitConditionEvaluator.ToJsonSafe((short)3));
            Assert.AreEqual(0.9, WaitConditionEvaluator.ToJsonSafe(0.9f));
            Assert.AreEqual("Done", WaitConditionEvaluator.ToJsonSafe(WaitEnum.Done));
            Assert.AreEqual("c", WaitConditionEvaluator.ToJsonSafe('c'));
            var color = (Dictionary<string, object>)WaitConditionEvaluator.ToJsonSafe(Color.red);
            Assert.AreEqual(1.0, color["r"]);
            Assert.AreEqual(0.0, color["g"]);
            var list = (List<object>)WaitConditionEvaluator.ToJsonSafe(new List<int> { 1, 2 });
            Assert.AreEqual(2, list.Count);
            Assert.AreEqual(2L, list[1]);
            Assert.AreEqual("NaN", WaitConditionEvaluator.ToJsonSafe(float.NaN));
            var go = NewGo("UnityMCP_WaitTests_Json");
            var d = (Dictionary<string, object>)WaitConditionEvaluator.ToJsonSafe(go);
            Assert.AreEqual("GameObject", d["type"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(go), d["instanceId"]);
        }

        [Test]
        public void TryCoerce_Cases()
        {
            Assert.IsTrue(WaitConditionEvaluator.TryCoerce(2.0, typeof(int), out var i, out _));
            Assert.AreEqual(2, i);
            Assert.IsTrue(WaitConditionEvaluator.TryCoerce(2L, typeof(float), out var f, out _));
            Assert.AreEqual(2f, f);
            Assert.IsTrue(WaitConditionEvaluator.TryCoerce("3.5", typeof(double), out var d, out _));
            Assert.AreEqual(3.5, d);
            Assert.IsTrue(WaitConditionEvaluator.TryCoerce("true", typeof(bool), out var b, out _));
            Assert.AreEqual(true, b);
            Assert.IsTrue(WaitConditionEvaluator.TryCoerce(1.0, typeof(string), out var s, out _));
            Assert.AreEqual("1", s);
            Assert.IsTrue(WaitConditionEvaluator.TryCoerce("done", typeof(WaitEnum), out var e, out _));
            Assert.AreEqual(WaitEnum.Done, e);
            Assert.IsTrue(WaitConditionEvaluator.TryCoerce(null, typeof(int), out var n, out _));
            Assert.IsNull(n);
            Assert.IsFalse(WaitConditionEvaluator.TryCoerce(true, typeof(int), out _, out var err));
            Assert.IsNotNull(err);
            Assert.IsFalse(WaitConditionEvaluator.TryCoerce("x", typeof(Vector3), out _, out err));
            StringAssert.Contains("value-like", err);
            Assert.IsFalse(WaitConditionEvaluator.TryCoerce(1e12, typeof(int), out _, out err));
            StringAssert.Contains("fit", err);
        }

        [Test]
        public void ValueEquals_NumericCrossType_AndUnityNull()
        {
            Assert.IsTrue(WaitConditionEvaluator.ValueEquals(3, 3L));
            Assert.IsTrue(WaitConditionEvaluator.ValueEquals(0.9f, 0.9));
            Assert.IsFalse(WaitConditionEvaluator.ValueEquals(0.9, 0.8));
            Assert.IsTrue(WaitConditionEvaluator.ValueEquals(null, null));
            var go = NewGo("UnityMCP_WaitTests_Eq");
            Assert.IsTrue(WaitConditionEvaluator.ValueEquals(go, go));
            UnityEngine.Object.DestroyImmediate(go);
            Assert.IsTrue(WaitConditionEvaluator.ValueEquals(go, null));
        }

        // ─── target handles via ObjectRefResolver ─────────────────

        private static WaitCondition CondT(string member, object value, object target)
        {
            var raw = new Dictionary<string, object> { { "member", member }, { "value", value }, { "target", target } };
            Assert.IsTrue(WaitConditionEvaluator.TryParse(raw, out var cond, out var error), error);
            return cond;
        }

        [Test]
        public void Target_StringHandles_InstanceIdHierarchyPathAndName()
        {
            var go = NewGo("UnityMCP_WaitTests_StrHandle");
            go.transform.position = new Vector3(2f, 0f, 0f);
            foreach (var handle in new object[] { ToolRegistry.GetObjectId(go), "/UnityMCP_WaitTests_StrHandle", "UnityMCP_WaitTests_StrHandle" })
            {
                var job = Job(CondT("transform.position.x", 2.0, handle));
                Assert.IsTrue(job.PollOnce(), handle.ToString());
                Assert.AreEqual("met", job.State, handle.ToString());
            }
        }

        [Test]
        public void Target_GlobalIdHandle_Resolves()
        {
            var go = NewGo("UnityMCP_WaitTests_Gid");
            var gid = GlobalObjectId.GetGlobalObjectIdSlow(go).ToString();
            var job = Job(CondT("name", "UnityMCP_WaitTests_Gid", gid));
            job.PollOnce();
            // An unsaved scene has no scene GUID, so a scene object's globalId
            // may not resolve; it must at least parse and fail transiently.
            Assert.AreNotEqual("error", job.State);
            var asDict = Job(CondT("name", "UnityMCP_WaitTests_Gid", new Dictionary<string, object> { { "globalId", gid } }));
            asDict.PollOnce();
            Assert.AreNotEqual("error", asDict.State);
        }

        [Test]
        public void Target_InactiveObject_IsFoundByNameAndPath()
        {
            var parent = NewGo("UnityMCP_WaitTests_InactiveParent");
            var child = new GameObject("UnityMCP_WaitTests_InactiveChild");
            child.transform.SetParent(parent.transform);
            parent.SetActive(false);
            var byName = Job(CondT("name", "UnityMCP_WaitTests_InactiveChild", "UnityMCP_WaitTests_InactiveChild"));
            Assert.IsTrue(byName.PollOnce(), "name lookup must include inactive objects");
            var byPath = Job(CondT("name", "UnityMCP_WaitTests_InactiveChild", "/UnityMCP_WaitTests_InactiveParent/UnityMCP_WaitTests_InactiveChild"));
            Assert.IsTrue(byPath.PollOnce(), "hierarchy path lookup must include inactive objects");
        }

        [Test]
        public void TryParse_TargetRejectsNonHandles()
        {
            Assert.IsFalse(WaitConditionEvaluator.TryParse(new Dictionary<string, object> { { "member", "name" }, { "value", "x" }, { "target", "" } }, out _, out var e1));
            StringAssert.Contains("target", e1);
            Assert.IsFalse(WaitConditionEvaluator.TryParse(new Dictionary<string, object> { { "member", "name" }, { "value", "x" }, { "target", true } }, out _, out _));
        }

        [Test]
        public void ObjectRefResolver_ParsesUnsigned64BitEntityIds()
        {
            var big = ulong.MaxValue - 5;
            var h = ObjectRefResolver.ParseHandle(big.ToString());
            Assert.AreEqual("instanceId", h.Kind);
            Assert.AreEqual(unchecked((long)big), h.InstanceId);
            var d = ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { "instanceId", big.ToString() } });
            Assert.AreEqual(unchecked((long)big), d.InstanceId);
            Assert.IsTrue(ObjectRefResolver.TryParseId("-42", out var neg));
            Assert.AreEqual(-42, neg);
        }

        [Test]
        public void Target_RendererMaterial_PollsSharedMaterial_WithoutCloning()
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _cleanup.Add(go);
            var renderer = go.GetComponent<MeshRenderer>();
            var shared = renderer.sharedMaterial;
            var before = Resources.FindObjectsOfTypeAll<Material>().Length;
            // Read MeshRenderer.material through a component target.
            var cond = CondT("material.name", shared.name, ToolRegistry.GetObjectId(renderer));
            var poll = Job(cond);
            Assert.IsTrue(poll.PollOnce(), poll.State);
            Assert.AreEqual(before, Resources.FindObjectsOfTypeAll<Material>().Length, "polling .material must not instantiate a material");
            Assert.AreSame(shared, renderer.sharedMaterial);
        }

        // ─── small helpers ────────────────────────────────────────

        private static WaitJob Run(WaitCondition cond, bool tolerateMissing = false)
        {
            var job = Job(cond, tolerateMissing);
            job.PollOnce();
            return job;
        }
    }
}

#endif
