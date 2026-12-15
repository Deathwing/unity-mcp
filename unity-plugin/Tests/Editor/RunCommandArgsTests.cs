#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEngine;

namespace UnityMCP.Tests
{
    // Reflection targets for the binding / entry-resolution tests. Compiled
    // into the test assembly so no run_command compile is needed.
    public static class RunCommandArgsFixture
    {
        public enum Mode { Off, Fast, Slow }

        public static class Nested
        {
            public static int Twice(int x) => x * 2;
        }

        public static object Run() => "run";
        public static string Greet(string name, int times = 2, bool loud = false) => name + times + loud;
        public static Vector3 Move(Vector3 v, Color c, Quaternion q) => v;
        public static int Sum(params int[] xs) => xs.Sum();
        public static string WithNullable(int? a, string b) => a + b;
        public static Mode Pick(Mode m) => m;
        public static Mode WithDefaultEnum(Mode m = Mode.Slow) => m;
        public static string Over(int a) => "one";
        public static string Over(int a, int b) => "two";
        public static void ByRef(ref int x) => x++;
    }

    public static class RunCommandDefaultRunFixture
    {
        public static object Run() => 1;
        public static object Run(int a) => a;
        public static int Other(int a) => a;
    }

    public static class RunCommandSingleFixture
    {
        public static int Only(int a) => a;
    }

    public static class RunCommandMainFixture
    {
        public static void Main() { }
        public static void Helper() { }
    }

    public static class RunCommandNoEntryFixture
    {
        public static void A() { }
        public static void B() { }
    }

    public class RunCommandArgsTests
    {
        private RunCommandArgs.UnityObjectResolverDelegate _originalResolver;

        [SetUp]
        public void SetUp() => _originalResolver = RunCommandArgs.UnityObjectResolver;

        [TearDown]
        public void TearDown() => RunCommandArgs.UnityObjectResolver = _originalResolver;

        private static object Coerce(object json, Type target)
        {
            var ok = RunCommandArgs.TryCoerce(json, target, out var value, out var error);
            Assert.IsTrue(ok, error);
            return value;
        }

        private static string CoerceError(object json, Type target)
        {
            var ok = RunCommandArgs.TryCoerce(json, target, out _, out var error);
            Assert.IsFalse(ok, "expected coercion to fail");
            Assert.IsNotNull(error);
            return error;
        }

        private static Dictionary<string, object> Dict(params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (key, value) in entries) d[key] = value;
            return d;
        }

        // ─── Primitives ─────────────────────────────────────────

        [Test]
        public void Numbers_FromMiniJsonDoubleAndLong()
        {
            Assert.AreEqual(3, Coerce(3.0, typeof(int)));
            Assert.AreEqual(5, Coerce(5L, typeof(int)));
            Assert.AreEqual(5L, Coerce(5L, typeof(long)));
            Assert.AreEqual(2.5f, Coerce(2.5, typeof(float)));
            Assert.AreEqual(1.5, Coerce("1.5", typeof(double)));
            Assert.AreEqual((byte)7, Coerce(7L, typeof(byte)));
        }

        [Test]
        public void Numbers_IdsBeyond2Pow53_RoundTripExactly_AsResultsReturnThem()
        {
            // Results write integers beyond 2^53 as decimal strings; passing one back must not round it.
            Assert.AreEqual(9007199254740993L, Coerce("9007199254740993", typeof(long)));
            Assert.AreEqual(9007199254740993UL, Coerce("9007199254740993", typeof(ulong)));
            Assert.AreEqual(18446744073709551615UL, Coerce("18446744073709551615", typeof(ulong)));
            Assert.AreEqual(-9007199254740993L, Coerce("-9007199254740993", typeof(long)));
            // MiniJSON parses numbers beyond long as ulong.
            Assert.AreEqual(18446744073709551615UL, Coerce(18446744073709551615UL, typeof(ulong)));
            Assert.AreEqual(1.8446744073709552E19, (double)Coerce(18446744073709551615UL, typeof(double)), 1e4);
            StringAssert.Contains("out of range", CoerceError("18446744073709551615", typeof(long)));
            StringAssert.Contains("out of range", CoerceError("-1", typeof(ulong)));
            Assert.AreEqual(12, Coerce(" 12 ", typeof(int)));
            Assert.AreEqual(1000, Coerce("1e3", typeof(int)), "a float form still works through double");
        }

        [Test]
        public void Numbers_RejectFractionsAndOverflowForIntegralTargets()
        {
            StringAssert.Contains("not an integer", CoerceError(3.5, typeof(int)));
            StringAssert.Contains("out of range", CoerceError(300.0, typeof(byte)));
            StringAssert.Contains("non-numeric", CoerceError("abc", typeof(int)));
            StringAssert.Contains("expected int", CoerceError(true, typeof(int)));
        }

        [Test]
        public void Bools_AndStrings()
        {
            Assert.AreEqual(true, Coerce(true, typeof(bool)));
            Assert.AreEqual(false, Coerce("False", typeof(bool)));
            StringAssert.Contains("expected boolean", CoerceError(1.0, typeof(bool)));

            Assert.AreEqual("hi", Coerce("hi", typeof(string)));
            Assert.AreEqual("3", Coerce(3L, typeof(string)));
            StringAssert.Contains("expected string", CoerceError(new List<object>(), typeof(string)));
        }

        // ─── Enums ──────────────────────────────────────────────

        [Test]
        public void Enum_ByNameCaseInsensitive_AndByNumber()
        {
            Assert.AreEqual(RunCommandArgsFixture.Mode.Fast, Coerce("fast", typeof(RunCommandArgsFixture.Mode)));
            Assert.AreEqual(RunCommandArgsFixture.Mode.Slow, Coerce(2.0, typeof(RunCommandArgsFixture.Mode)));
            Assert.AreEqual(RunCommandArgsFixture.Mode.Off, Coerce("0", typeof(RunCommandArgsFixture.Mode)));
        }

        [Test]
        public void Enum_UnknownNameOrValue_ListsMembers()
        {
            var error = CoerceError("Turbo", typeof(RunCommandArgsFixture.Mode));
            StringAssert.Contains("Turbo", error);
            StringAssert.Contains("Off, Fast, Slow", error);
            StringAssert.Contains("not a defined value", CoerceError(99.0, typeof(RunCommandArgsFixture.Mode)));
        }

        // ─── Unity structs ──────────────────────────────────────

        [Test]
        public void Vector3_FromDict_MissingComponentsDefaultToZero()
        {
            var v = (Vector3)Coerce(Dict(("x", 1.0), ("y", 2L)), typeof(Vector3));
            Assert.AreEqual(new Vector3(1, 2, 0), v);
        }

        [Test]
        public void Vector3_FromArray()
        {
            var v = (Vector3)Coerce(new List<object> { 1.0, 2.0, 3.0 }, typeof(Vector3));
            Assert.AreEqual(new Vector3(1, 2, 3), v);
        }

        [Test]
        public void Vector3_UnknownKey_IsRejected()
        {
            StringAssert.Contains("unknown key", CoerceError(Dict(("x", 1.0), ("r", 1.0)), typeof(Vector3)));
        }

        [Test]
        public void Color_AlphaDefaultsToOne_AndQuaternionWDefaultsToOne()
        {
            var c = (Color)Coerce(Dict(("r", 0.5), ("g", 0.25), ("b", 1.0)), typeof(Color));
            Assert.AreEqual(new Color(0.5f, 0.25f, 1f, 1f), c);

            var q = (Quaternion)Coerce(Dict(("x", 0.0), ("y", 0.0), ("z", 0.0)), typeof(Quaternion));
            Assert.AreEqual(Quaternion.identity, q);
        }

        // ─── Collections ────────────────────────────────────────

        [Test]
        public void StringArray_AndListOfString_FromJsonArray()
        {
            var arr = (string[])Coerce(new List<object> { "a", "b" }, typeof(string[]));
            CollectionAssert.AreEqual(new[] { "a", "b" }, arr);

            var list = (List<string>)Coerce(new List<object> { "x" }, typeof(List<string>));
            CollectionAssert.AreEqual(new[] { "x" }, list);

            var ints = (int[])Coerce(new List<object> { 1.0, 2L }, typeof(int[]));
            CollectionAssert.AreEqual(new[] { 1, 2 }, ints);
        }

        [Test]
        public void Array_ElementMismatch_ReportsIndex()
        {
            var error = CoerceError(new List<object> { 1.0, "nope" }, typeof(int[]));
            StringAssert.StartsWith("[1]:", error);
        }

        [Test]
        public void StringDictionary_FromJsonObject()
        {
            var d = (Dictionary<string, int>)Coerce(Dict(("a", 1.0), ("b", 2L)), typeof(Dictionary<string, int>));
            Assert.AreEqual(2, d.Count);
            Assert.AreEqual(2, d["b"]);
        }

        [Test]
        public void ObjectAndRawJsonTargets_PassThrough()
        {
            var raw = new List<object> { 1.0 };
            Assert.AreSame(raw, Coerce(raw, typeof(object)));
            Assert.AreSame(raw, Coerce(raw, typeof(List<object>)));
        }

        // ─── Null rules ─────────────────────────────────────────

        [Test]
        public void Null_AllowedForReferenceAndNullable_RejectedForValueTypes()
        {
            Assert.IsNull(Coerce(null, typeof(string)));
            Assert.IsNull(Coerce(null, typeof(int?)));
            Assert.IsNull(Coerce(null, typeof(GameObject)));
            StringAssert.Contains("non-nullable", CoerceError(null, typeof(int)));
            StringAssert.Contains("non-nullable", CoerceError(null, typeof(Vector3)));
        }

        [Test]
        public void TypeMismatch_MessageNamesBothSides()
        {
            var error = CoerceError(Dict(("x", 1.0)), typeof(int));
            StringAssert.Contains("expected int", error);
            StringAssert.Contains("object{x}", error);
        }

        // ─── Unity object handles (resolver injected) ───────────

        private static bool FakeResolver(object json, Type target, out UnityEngine.Object value, out string error)
        {
            value = null;
            error = "fake: " + RunCommandArgs.Describe(json) + " -> " + target.Name;
            return false;
        }

        [Test]
        public void UnityObjectTargets_GoThroughTheResolver()
        {
            RunCommandArgs.UnityObjectResolver = FakeResolver;
            var error = CoerceError(1234.0, typeof(GameObject));
            StringAssert.Contains("fake: number 1234 -> GameObject", error);

            error = CoerceError(Dict(("assetPath", "Assets/x.mat")), typeof(Material));
            StringAssert.Contains("-> Material", error);
        }

        // ─── Binding ────────────────────────────────────────────

        private static System.Reflection.MethodInfo Method(string name, int paramCount = -1) =>
            typeof(RunCommandArgsFixture).GetMethods()
                .First(m => m.Name == name && (paramCount < 0 || m.GetParameters().Length == paramCount));

        [TestCase("Greet", "name", "string")]
        [TestCase("Over", "a", "int")]
        [TestCase("WithNullable", "a", "int?")]
        public void Bind_OmittedRequiredArgument_ReportsNameAndType(string method, string name, string type)
        {
            Assert.IsFalse(RunCommandArgs.BindArguments(Method(method), new List<object>(), out var bound, out var error));
            Assert.IsNull(bound);
            StringAssert.Contains($"missing required argument 0 ('{name}': {type})", error);
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator RawCommand_PrefersWrapperAndRejectsMissingRequiredBeforeInvocation()
        {
            const string code = @"internal class Helper { public static int Run() => 99; }
                public class McpCommand {
                    public static int Run() => 42;
                    public static int Required(string evidenceDirectory, int count = 3) =>
                        throw new System.InvalidOperationException(""entered user code"");
                }";
            var request = new Dictionary<string, object> { ["code"] = code, ["raw"] = true, ["record"] = false };
            foreach (var entry in new[] { null, "Helper.Run", "McpCommand.Required" })
            {
                if (entry != null) request["entry"] = entry;
                object result = ToolRegistry.Execute("run_command", request);
                if (result is System.Threading.Tasks.Task<object> task)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (!task.IsCompleted && watch.Elapsed.TotalSeconds < 90) yield return null;
                    Assert.IsTrue(task.IsCompleted, "run_command did not finish within 90 s");
                    result = task.Result;
                }
                var reply = (Dictionary<string, object>)result;
                if (entry == "McpCommand.Required")
                {
                    Assert.AreEqual("INVALID_ARGS", reply["code"]);
                    StringAssert.Contains("McpCommand.Required(string evidenceDirectory, int count = 3)", (string)reply["error"]);
                    StringAssert.Contains("missing required argument", (string)reply["error"]);
                }
                else
                {
                    Assert.AreEqual(true, reply["success"], MiniJSON.Serialize(reply));
                    Assert.AreEqual(entry == null ? 42 : 99, reply["result"]);
                }
            }
        }

        [Test]
        public void ResolveDefaultEntry_RequiresQualifiedEntryForCompetingRunTypes()
        {
            var types = new[] { typeof(RunCommandArgsFixture), typeof(RunCommandDefaultRunFixture) };
            Assert.IsNull(RunCommandArgs.ResolveDefaultEntry(types, 0, out var error));
            StringAssert.Contains("ambiguous", error);
            StringAssert.Contains("RunCommandArgsFixture.Run()", error);
            StringAssert.Contains("RunCommandDefaultRunFixture.Run()", error);
            var unique = RunCommandArgs.ResolveDefaultEntry(types, 1, out error);
            Assert.IsNotNull(unique, error);
            Assert.AreEqual(typeof(RunCommandDefaultRunFixture), unique.DeclaringType);
        }

        [Test]
        public void Bind_MissingTrailingArgs_UseDefaults()
        {
            var ok = RunCommandArgs.BindArguments(Method("Greet"), new List<object> { "Bob" }, out var bound, out var error);
            Assert.IsTrue(ok, error);
            CollectionAssert.AreEqual(new object[] { "Bob", 2, false }, bound);
            Assert.AreEqual("Bob2False", Method("Greet").Invoke(null, bound));
        }

        [Test]
        public void Bind_DefaultEnumParameter_IsTyped()
        {
            var ok = RunCommandArgs.BindArguments(Method("WithDefaultEnum"), new List<object>(), out var bound, out var error);
            Assert.IsTrue(ok, error);
            Assert.AreEqual(RunCommandArgsFixture.Mode.Slow, bound[0]);
            Assert.AreEqual(RunCommandArgsFixture.Mode.Slow, Method("WithDefaultEnum").Invoke(null, bound));
        }

        [Test]
        public void Bind_TooManyArgs_IsAnError()
        {
            var ok = RunCommandArgs.BindArguments(Method("Greet"), new List<object> { "a", 1.0, true, "extra" }, out _, out var error);
            Assert.IsFalse(ok);
            StringAssert.Contains("takes 3 argument(s), got 4", error);
        }

        [Test]
        public void Bind_TypeMismatch_NamesParameter()
        {
            var ok = RunCommandArgs.BindArguments(Method("Greet"), new List<object> { "a", "many" }, out _, out var error);
            Assert.IsFalse(ok);
            StringAssert.Contains("argument 1 ('times': int)", error);
            StringAssert.Contains("non-numeric", error);
        }

        [Test]
        public void Bind_UnityStructs()
        {
            var args = new List<object>
            {
                Dict(("x", 1.0), ("y", 2.0), ("z", 3.0)),
                Dict(("r", 1.0)),
                Dict(("w", 1.0)),
            };
            var ok = RunCommandArgs.BindArguments(Method("Move"), args, out var bound, out var error);
            Assert.IsTrue(ok, error);
            Assert.AreEqual(new Vector3(1, 2, 3), bound[0]);
            Assert.AreEqual(new Color(1, 0, 0, 1), bound[1]);
            Assert.AreEqual(Quaternion.identity, bound[2]);
        }

        [Test]
        public void Bind_ParamsArray_PacksRemainingOrAcceptsArray()
        {
            var ok = RunCommandArgs.BindArguments(Method("Sum"), new List<object> { 1.0, 2.0, 3.0 }, out var bound, out var error);
            Assert.IsTrue(ok, error);
            Assert.AreEqual(6, Method("Sum").Invoke(null, bound));

            ok = RunCommandArgs.BindArguments(Method("Sum"), new List<object> { new List<object> { 4.0, 5.0 } }, out bound, out error);
            Assert.IsTrue(ok, error);
            Assert.AreEqual(9, Method("Sum").Invoke(null, bound));

            ok = RunCommandArgs.BindArguments(Method("Sum"), new List<object>(), out bound, out error);
            Assert.IsTrue(ok, error);
            Assert.AreEqual(0, Method("Sum").Invoke(null, bound));
        }

        [Test]
        public void Bind_NullsForNullableAndReference()
        {
            var ok = RunCommandArgs.BindArguments(Method("WithNullable"), new List<object> { null, null }, out var bound, out var error);
            Assert.IsTrue(ok, error);
            Assert.IsNull(bound[0]);
            Assert.IsNull(bound[1]);
        }

        [Test]
        public void Bind_RefParameter_IsRejected()
        {
            var ok = RunCommandArgs.BindArguments(Method("ByRef"), new List<object> { 1.0 }, out _, out var error);
            Assert.IsFalse(ok);
            StringAssert.Contains("ref/out", error);
        }

        // ─── Entry parsing ──────────────────────────────────────

        [Test]
        public void ParseEntry_SplitsAtLastDot()
        {
            Assert.IsTrue(RunCommandArgs.TryParseEntry("Ns.Sub.Type.Method", out var type, out var method, out _));
            Assert.AreEqual("Ns.Sub.Type", type);
            Assert.AreEqual("Method", method);

            Assert.IsTrue(RunCommandArgs.TryParseEntry("Type.Method()", out type, out method, out _));
            Assert.AreEqual("Type", type);
            Assert.AreEqual("Method", method);

            Assert.IsTrue(RunCommandArgs.TryParseEntry("Method", out type, out method, out _));
            Assert.IsNull(type);
            Assert.AreEqual("Method", method);
        }

        [Test]
        public void ParseEntry_RejectsEmptyAndInvalidNames()
        {
            Assert.IsFalse(RunCommandArgs.TryParseEntry("  ", out _, out _, out var error));
            Assert.IsNotNull(error);
            Assert.IsFalse(RunCommandArgs.TryParseEntry("Type.1bad", out _, out _, out error));
            StringAssert.Contains("1bad", error);
            Assert.IsFalse(RunCommandArgs.TryParseEntry("Ty pe.Method", out _, out _, out error));
            StringAssert.Contains("Ty pe", error);
        }

        [Test]
        public void NestedTypeVariants_RetryDotsAsPlusFromTheRight()
        {
            CollectionAssert.AreEqual(new[] { "A.B.C", "A.B+C", "A+B+C" }, RunCommandArgs.NestedTypeVariants("A.B.C"));
            CollectionAssert.AreEqual(new[] { "A" }, RunCommandArgs.NestedTypeVariants("A"));
        }

        private static readonly Type[] FixtureTypes =
        {
            typeof(RunCommandArgsFixture),
            typeof(RunCommandArgsFixture.Nested),
            typeof(RunCommandArgsFixture.Mode),
        };

        [Test]
        public void ResolveEntry_NestedTypeWithDots_AndWithoutNamespace()
        {
            var m = RunCommandArgs.ResolveEntry(FixtureTypes, "UnityMCP.Tests.RunCommandArgsFixture.Nested.Twice", 1, out var error);
            Assert.IsNotNull(m, error);
            Assert.AreEqual(typeof(RunCommandArgsFixture.Nested), m.DeclaringType);

            m = RunCommandArgs.ResolveEntry(FixtureTypes, "RunCommandArgsFixture.Nested.Twice", 1, out error);
            Assert.IsNotNull(m, error);
            Assert.AreEqual("Twice", m.Name);

            m = RunCommandArgs.ResolveEntry(FixtureTypes, "RunCommandArgsFixture+Nested.Twice", 1, out error);
            Assert.IsNotNull(m, error);
        }

        [Test]
        public void ResolveEntry_BareMethodName_SearchesAllTypes()
        {
            var m = RunCommandArgs.ResolveEntry(FixtureTypes, "Twice", 1, out var error);
            Assert.IsNotNull(m, error);
            Assert.AreEqual(typeof(RunCommandArgsFixture.Nested), m.DeclaringType);
        }

        [Test]
        public void ResolveEntry_OverloadsPickedByArgCount_AmbiguousOtherwise()
        {
            var one = RunCommandArgs.ResolveEntry(FixtureTypes, "RunCommandArgsFixture.Over", 1, out var error);
            Assert.IsNotNull(one, error);
            Assert.AreEqual(1, one.GetParameters().Length);

            var two = RunCommandArgs.ResolveEntry(FixtureTypes, "RunCommandArgsFixture.Over", 2, out error);
            Assert.IsNotNull(two, error);
            Assert.AreEqual(2, two.GetParameters().Length);

            var none = RunCommandArgs.ResolveEntry(FixtureTypes, "RunCommandArgsFixture.Over", 5, out error);
            Assert.IsNull(none);
            StringAssert.Contains("ambiguous", error);
        }

        [Test]
        public void ResolveEntry_UnknownTypeOrMethod_ExplainsWhatExists()
        {
            Assert.IsNull(RunCommandArgs.ResolveEntry(FixtureTypes, "Nope.Run", 0, out var error));
            StringAssert.Contains("type 'Nope' not found", error);
            StringAssert.Contains("RunCommandArgsFixture", error);

            Assert.IsNull(RunCommandArgs.ResolveEntry(FixtureTypes, "RunCommandArgsFixture.Missing", 0, out error));
            StringAssert.Contains("no public static method 'Missing'", error);
            StringAssert.Contains("Greet", error);
        }

        [Test]
        public void ResolveDefaultEntry_PrefersRun_ThenSingleStatic_ThenMain()
        {
            var run = RunCommandArgs.ResolveDefaultEntry(new[] { typeof(RunCommandDefaultRunFixture) }, 0, out var error);
            Assert.IsNotNull(run, error);
            Assert.AreEqual("Run", run.Name);
            Assert.AreEqual(0, run.GetParameters().Length);

            var runWithArg = RunCommandArgs.ResolveDefaultEntry(new[] { typeof(RunCommandDefaultRunFixture) }, 1, out error);
            Assert.IsNotNull(runWithArg, error);
            Assert.AreEqual(1, runWithArg.GetParameters().Length);

            var single = RunCommandArgs.ResolveDefaultEntry(new[] { typeof(RunCommandSingleFixture) }, 1, out error);
            Assert.IsNotNull(single, error);
            Assert.AreEqual("Only", single.Name);

            var main = RunCommandArgs.ResolveDefaultEntry(new[] { typeof(RunCommandMainFixture) }, 0, out error);
            Assert.IsNotNull(main, error);
            Assert.AreEqual("Main", main.Name);

            Assert.IsNull(RunCommandArgs.ResolveDefaultEntry(new[] { typeof(RunCommandNoEntryFixture) }, 0, out error));
            StringAssert.Contains("pass `entry`", error);
        }

        [Test]
        public void TypeName_IsReadable()
        {
            Assert.AreEqual("int", RunCommandArgs.TypeName(typeof(int)));
            Assert.AreEqual("int?", RunCommandArgs.TypeName(typeof(int?)));
            Assert.AreEqual("string[]", RunCommandArgs.TypeName(typeof(string[])));
            Assert.AreEqual("List<string>", RunCommandArgs.TypeName(typeof(List<string>)));
            Assert.AreEqual("Dictionary<string, object>", RunCommandArgs.TypeName(typeof(Dictionary<string, object>)));
        }
    }
}

#endif
