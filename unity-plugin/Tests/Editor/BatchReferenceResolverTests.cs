// BatchReferenceResolverTests — pure cross-op reference resolution for `batch`.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class BatchReferenceResolverTests
    {
        private static BatchOpState Succeeded(int index, object result, string id = null) =>
            new BatchOpState { Index = index, Id = id, Tool = "t", Status = BatchOpStatus.Succeeded, Result = result };

        private static Dictionary<string, object> D(params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in entries) d[k] = v;
            return d;
        }

        private static List<object> L(params object[] items) => items.ToList();

        // ─── ParseReference ──────────────────────────────────────────

        [Test]
        public void ParseReference_TargetOnly()
        {
            Assert.IsTrue(BatchReferenceResolver.ParseReference("$0", out var target, out var path, out var error));
            Assert.AreEqual("0", target);
            Assert.AreEqual("", path);
            Assert.IsNull(error);
        }

        [Test]
        public void ParseReference_IdWithNestedPath()
        {
            Assert.IsTrue(BatchReferenceResolver.ParseReference("$go.components[0].type", out var target, out var path, out var error));
            Assert.AreEqual("go", target);
            Assert.AreEqual("components[0].type", path);
            Assert.IsNull(error);
        }

        [Test]
        public void ParseReference_BracketDirectlyAfterTarget()
        {
            Assert.IsTrue(BatchReferenceResolver.ParseReference("$0[2].x", out var target, out var path, out var error));
            Assert.AreEqual("0", target);
            Assert.AreEqual("[2].x", path);
            Assert.IsNull(error);
        }

        [Test]
        public void ParseReference_NotAReference()
        {
            Assert.IsFalse(BatchReferenceResolver.ParseReference("plain", out _, out _, out _));
            Assert.IsFalse(BatchReferenceResolver.ParseReference("$", out _, out _, out _));
            Assert.IsFalse(BatchReferenceResolver.ParseReference("$$0", out _, out _, out _), "escaped strings are not references");
            Assert.IsFalse(BatchReferenceResolver.ParseReference(null, out _, out _, out _));
        }

        [Test]
        public void ParseReference_Malformed_ReportsError()
        {
            Assert.IsTrue(BatchReferenceResolver.ParseReference("$.x", out _, out _, out var e1));
            StringAssert.Contains("malformed", e1);
            Assert.IsTrue(BatchReferenceResolver.ParseReference("$0 x", out _, out _, out var e2));
            StringAssert.Contains("malformed", e2);
            Assert.IsTrue(BatchReferenceResolver.ParseReference("$0.", out _, out _, out var e3));
            StringAssert.Contains("empty path", e3);
            Assert.IsTrue(BatchReferenceResolver.ParseReference("$0.a[x]", out _, out _, out var e4));
            StringAssert.Contains("non-numeric", e4);
        }

        // ─── Path grammar ────────────────────────────────────────────

        [Test]
        public void TryParsePath_Segments()
        {
            Assert.IsTrue(BatchReferenceResolver.TryParsePath("a.b[3].c", out var segments, out var error), error);
            CollectionAssert.AreEqual(new object[] { "a", "b", 3, "c" }, segments);

            Assert.IsTrue(BatchReferenceResolver.TryParsePath("[0].x", out segments, out _));
            CollectionAssert.AreEqual(new object[] { 0, "x" }, segments);

            Assert.IsTrue(BatchReferenceResolver.TryParsePath("", out segments, out _));
            Assert.IsEmpty(segments);
        }

        [Test]
        public void TryParsePath_Malformed()
        {
            Assert.IsFalse(BatchReferenceResolver.TryParsePath("a..b", out _, out var e1));
            StringAssert.Contains("empty segment", e1);
            Assert.IsFalse(BatchReferenceResolver.TryParsePath("a[", out _, out var e2));
            StringAssert.Contains("unterminated", e2);
            Assert.IsFalse(BatchReferenceResolver.TryParsePath("a.", out _, out var e3));
            StringAssert.Contains("trailing", e3);
            Assert.IsFalse(BatchReferenceResolver.TryParsePath("a]", out _, out _));
        }

        [Test]
        public void TrySelect_WalksTypedCollections()
        {
            // Tools return List<Dictionary<string, object>> (not List<object>); the selector must not care.
            var typed = new List<Dictionary<string, object>> { D(("type", "Rigidbody")) };
            var root = D(("components", typed));
            Assert.IsTrue(BatchReferenceResolver.TrySelectPath(root, "components[0].type", out var value, out _));
            Assert.AreEqual("Rigidbody", value);
            Assert.IsFalse(BatchReferenceResolver.TrySelectPath(root, "components[1].type", out _, out var error));
            StringAssert.Contains("not found", error);
        }

        // ─── Resolve ─────────────────────────────────────────────────

        [Test]
        public void WholeValueReference_PreservesStringType()
        {
            var ops = new List<BatchOpState> { Succeeded(0, D(("instanceId", "12345"), ("created", "Foo"))) };
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(D(("instanceId", "$0.instanceId")), ops, 1, out var error);
            Assert.IsNull(error);
            Assert.IsInstanceOf<string>(resolved["instanceId"]);
            Assert.AreEqual("12345", resolved["instanceId"]);
        }

        [Test]
        public void WholeValueReference_PreservesNumberBoolAndDictTypes()
        {
            var inner = D(("x", 1.5), ("flag", true), ("count", 7L));
            var ops = new List<BatchOpState> { Succeeded(0, D(("pos", inner), ("count", 7L), ("flag", true))) };
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(
                D(("pos", "$0.pos"), ("count", "$0.count"), ("flag", "$0.flag"), ("whole", "$0")), ops, 1, out var error);
            Assert.IsNull(error);
            Assert.IsInstanceOf<Dictionary<string, object>>(resolved["pos"]);
            Assert.AreEqual(1.5, ((Dictionary<string, object>)resolved["pos"])["x"]);
            Assert.AreEqual(7L, resolved["count"]);
            Assert.AreEqual(true, resolved["flag"]);
            Assert.IsInstanceOf<Dictionary<string, object>>(resolved["whole"]);
            Assert.AreEqual(7L, ((Dictionary<string, object>)resolved["whole"])["count"]);
        }

        [Test]
        public void Reference_ResolvesNestedInsideDictsAndLists()
        {
            var ops = new List<BatchOpState> { Succeeded(0, D(("instanceId", "42")), id: "root") };
            var tree = D(("properties", D(("target", "$root.instanceId"))), ("list", L("$0.instanceId", "literal", D(("deep", "$root")))));
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(tree, ops, 1, out var error);
            Assert.IsNull(error);
            Assert.AreEqual("42", ((Dictionary<string, object>)resolved["properties"])["target"]);
            var list = (List<object>)resolved["list"];
            Assert.AreEqual("42", list[0]);
            Assert.AreEqual("literal", list[1]);
            Assert.AreEqual("42", ((Dictionary<string, object>)((Dictionary<string, object>)list[2])["deep"])["instanceId"]);
        }

        [Test]
        public void IdMatch_WinsOverIndexMatch()
        {
            // An op with id "1" is impossible (ids cannot be numeric), but an id lookup must be tried first.
            var ops = new List<BatchOpState> { Succeeded(0, D(("v", "zero"))), Succeeded(1, D(("v", "one"))), Succeeded(2, D(("v", "two")), id: "one") };
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(D(("a", "$one.v"), ("b", "$1.v")), ops, 3, out var error);
            Assert.IsNull(error);
            Assert.AreEqual("two", resolved["a"]);
            Assert.AreEqual("one", resolved["b"]);
        }

        [Test]
        public void Escape_ProducesLiteralDollar()
        {
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(D(("a", "$$5"), ("b", "$$$0"), ("c", "$$")), new List<BatchOpState>(), 0, out var error);
            Assert.IsNull(error);
            Assert.AreEqual("$5", resolved["a"]);
            Assert.AreEqual("$$0", resolved["b"]);
            Assert.AreEqual("$", resolved["c"]);
        }

        [Test]
        public void NonReferenceStrings_PassThroughUnchanged()
        {
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(D(("a", "plain"), ("b", "$"), ("n", 3L)), new List<BatchOpState>(), 0, out var error);
            Assert.IsNull(error);
            Assert.AreEqual("plain", resolved["a"]);
            Assert.AreEqual("$", resolved["b"]);
            Assert.AreEqual(3L, resolved["n"]);
        }

        [Test]
        public void ForwardReference_Errors()
        {
            var ops = new List<BatchOpState> { Succeeded(0, D(("v", 1L))), new BatchOpState { Index = 1, Id = "later" }, new BatchOpState { Index = 2 } };
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$later.v")), ops, 1, out var e1));
            StringAssert.Contains("backward-only", e1);
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$1.v")), ops, 1, out var e2), "self reference");
            StringAssert.Contains("backward-only", e2);
        }

        [Test]
        public void UnknownTarget_Errors()
        {
            var ops = new List<BatchOpState> { Succeeded(0, D(("v", 1L))) };
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$nope.v")), ops, 1, out var error));
            StringAssert.Contains("unknown op 'nope'", error);
        }

        [Test]
        public void FailedOrSkippedTarget_ErrorsExplicitly()
        {
            var ops = new List<BatchOpState>
            {
                new BatchOpState { Index = 0, Id = "bad", Status = BatchOpStatus.Failed },
                new BatchOpState { Index = 1, Id = "skip", Status = BatchOpStatus.Skipped },
            };
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$bad.v")), ops, 2, out var e1));
            StringAssert.Contains("op bad which failed", e1);
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$skip")), ops, 2, out var e2));
            StringAssert.Contains("op skip which was skipped", e2);
        }

        [Test]
        public void NullResult_Errors()
        {
            var ops = new List<BatchOpState> { Succeeded(0, null) };
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$0")), ops, 1, out var error));
            StringAssert.Contains("returned no result", error);
        }

        [Test]
        public void MissingPath_Errors()
        {
            var ops = new List<BatchOpState> { Succeeded(0, D(("instanceId", "1"))) };
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$0.nope")), ops, 1, out var error));
            StringAssert.Contains("resolved to nothing", error);
            StringAssert.Contains("'nope'", error);
        }

        [Test]
        public void MalformedReference_Errors()
        {
            var ops = new List<BatchOpState> { Succeeded(0, D(("v", 1L))) };
            Assert.IsNull(BatchReferenceResolver.Resolve(D(("a", "$0.a..b")), ops, 1, out var error));
            StringAssert.Contains("malformed", error);
        }

        [Test]
        public void SubstitutedValue_DoesNotAliasTheStoredResult()
        {
            var stored = D(("nested", D(("k", "v"))));
            var ops = new List<BatchOpState> { Succeeded(0, stored) };
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(D(("a", "$0.nested")), ops, 1, out _);
            ((Dictionary<string, object>)resolved["a"])["k"] = "mutated";
            Assert.AreEqual("v", ((Dictionary<string, object>)stored["nested"])["k"]);
        }

        [Test]
        public void ResolvedTree_IsACopy()
        {
            var original = D(("a", "$$x"), ("list", L("1")));
            var resolved = (Dictionary<string, object>)BatchReferenceResolver.Resolve(original, new List<BatchOpState>(), 0, out _);
            Assert.AreNotSame(original, resolved);
            Assert.AreNotSame(original["list"], resolved["list"]);
            Assert.AreEqual("$$x", original["a"], "input untouched");
        }

        // ─── Ids + topology ──────────────────────────────────────────

        [Test]
        public void IsValidId_Pattern()
        {
            Assert.IsTrue(BatchReferenceResolver.IsValidId("createHead"));
            Assert.IsTrue(BatchReferenceResolver.IsValidId("_a-b_9"));
            Assert.IsFalse(BatchReferenceResolver.IsValidId("0"));
            Assert.IsFalse(BatchReferenceResolver.IsValidId("9abc"));
            Assert.IsFalse(BatchReferenceResolver.IsValidId("a.b"));
            Assert.IsFalse(BatchReferenceResolver.IsValidId(""));
            Assert.IsFalse(BatchReferenceResolver.IsValidId(null));
        }

        private static BatchOperation Op(int index, string tool, Dictionary<string, object> p, string id = null) =>
            new BatchOperation { Index = index, Id = id, Tool = tool, RawTool = tool, Params = p ?? new Dictionary<string, object>() };

        [Test]
        public void ValidateTopology_AcceptsBackwardReferences()
        {
            var ops = new List<BatchOperation>
            {
                Op(0, "manage_gameobject", D(("action", "create")), id: "root"),
                Op(1, "manage_gameobject", D(("action", "add_component"), ("instanceId", "$root.instanceId"))),
                Op(2, "manage_transform", D(("instanceId", "$0.instanceId"), ("position", D(("x", "$1.foo"))))),
                Op(3, "x", D(("literal", "$$1"))),
            };
            Assert.IsTrue(BatchReferenceResolver.ValidateTopology(ops, out var errors), string.Join("; ", errors));
            Assert.IsEmpty(errors);
        }

        [Test]
        public void ValidateTopology_ReportsUnknownForwardAndSelfReferences()
        {
            var ops = new List<BatchOperation>
            {
                Op(0, "a", D(("p", "$1.x"))),          // forward
                Op(1, "b", D(("p", "$1.x")), id: "me"), // self
                Op(2, "c", D(("p", "$nope"))),          // unknown
                Op(3, "d", D(("p", "$.x"))),            // malformed
            };
            Assert.IsFalse(BatchReferenceResolver.ValidateTopology(ops, out var errors));
            Assert.AreEqual(4, errors.Count);
            Assert.AreEqual(0, errors[0].Index); StringAssert.Contains("backward-only", errors[0].Message);
            Assert.AreEqual(1, errors[1].Index); StringAssert.Contains("backward-only", errors[1].Message);
            Assert.AreEqual(2, errors[2].Index); StringAssert.Contains("unknown op 'nope'", errors[2].Message);
            Assert.AreEqual(3, errors[3].Index); StringAssert.Contains("malformed", errors[3].Message);
        }

        [Test]
        public void ValidateTopology_ReportsBadAndDuplicateIds()
        {
            var ops = new List<BatchOperation>
            {
                Op(0, "a", null, id: "dup"),
                Op(1, "b", null, id: "dup"),
                Op(2, "c", null, id: "1bad"),
            };
            Assert.IsFalse(BatchReferenceResolver.ValidateTopology(ops, out var errors));
            Assert.IsTrue(errors.Any(e => e.Index == 1 && e.Message.Contains("not unique")));
            Assert.IsTrue(errors.Any(e => e.Index == 2 && e.Message.Contains("invalid")));
        }
    }
}

#endif
