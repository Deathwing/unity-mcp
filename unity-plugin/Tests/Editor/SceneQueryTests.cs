#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class SceneQueryProbe : MonoBehaviour
    {
        public string label;
        public double score;
        public int rank;
        public CameraType kind = CameraType.Game;
        public Object target;
        public SceneQueryProbe[] links;
        public int[] ranks = { 1, 2 };
        public byte small;
        public bool clampRank;

        void OnValidate()
        {
            if (clampRank && rank > 10) rank = 10;
        }
    }

    public class SceneQueryTests
    {
        GameObject root;
        string RootId => ToolRegistry.GetObjectId(root);

        [SetUp]
        public void SetUp() => root = new GameObject("Query fixture");

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(root);

        BoxCollider Child(bool trigger = true)
        {
            var go = new GameObject("Duplicate");
            go.transform.SetParent(root.transform, false);
            var box = go.AddComponent<BoxCollider>();
            box.isTrigger = trigger;
            return box;
        }

        static Map Entry(Map map, string key, int index = 0) => (Map)((List<object>)map[key])[index];
        static Map Fields(Map result, int component = 0) => (Map)Entry(Entry(result, "rows"), "components", component)["fields"];

        static Map Condition(string path, string op, object value) => D(("path", path), ("op", op), ("value", value));

        static Map Link(string type, int source = 0, string path = "target", bool owner = false) =>
            D(("type", type), ("from", D(("component", source), ("path", path), ("owner", owner))));

        Map BoxQuery() => D(("rootId", RootId), ("components", L(D(("type", "BoxCollider")))));
        static Map Edit(Map query, string hash = null, int component = 0) =>
            Exec("scene_query_edit", ("action", hash == null ? "preview" : "apply"), ("expectedPlanHash", hash),
                ("component", component), ("enabled", false), ("query", query));

        Map Probes() => D(("rootId", RootId), ("components", L(D(("type", "SceneQueryProbe")))));

        static Map Change(Map query, Map properties, string hash = null, int component = 0) =>
            Exec("scene_query_edit", ("action", hash == null ? "preview" : "apply"), ("expectedPlanHash", hash),
                ("component", component), ("properties", properties), ("query", query));

        [Test]
        public void TypedQueryPlanGuardsEveryValueIncludingNoOpsAndMembership()
        {
            var first = Probe(1, 1);
            var second = Probe(2, 1);
            var query = Probes();
            var properties = D(("rank", 2), ("score", 1.0), ("label", "Updated"), ("kind", "SceneView"), ("ranks.Array.data[1]", 9));
            var preview = Change(query, properties);
            AssertOk(preview);
            Assert.AreEqual(2, preview["wouldChange"]);
            Assert.AreEqual(1, first.rank);
            Assert.AreEqual(2, second.ranks[1]);
            var hash = (string)preview["planHash"];
            second.score = 1.0000000000000002;
            AssertError(Change(query, properties, hash), "STALE_PLAN");
            second.score = 1;
            properties["rank"] = 4;
            AssertError(Change(query, properties, hash), "STALE_PLAN");
            properties["rank"] = 2;
            var third = Probe(3, 1);
            AssertError(Change(query, properties, hash), "STALE_PLAN");
            Assert.AreEqual(1, first.rank);
            var apply = Change(query, properties, (string)Change(query, properties)["planHash"]);
            AssertOk(apply);
            Assert.AreEqual(true, apply["applied"]);
            Assert.AreEqual("Updated", first.label);
            Assert.AreEqual(CameraType.SceneView, second.kind);
            Assert.AreEqual(9, third.ranks[1]);
            Assert.AreEqual(2, third.rank);
            var unchanged = Change(query, properties);
            Assert.AreEqual(0, unchanged["wouldChange"]);
            AssertError(Change(query, properties, (string)unchanged["planHash"]), "NO_CHANGE");
            Undo.PerformUndo();
            Assert.AreEqual(1, first.rank);
            Assert.AreEqual(CameraType.Game, second.kind);
            Assert.AreEqual(2, third.ranks[1]);
        }

        [Test]
        public void LinkedQuerySupportsTypedVectorsAndAllTargetGuards()
        {
            var one = Probe(1, 1);
            var two = Probe(2, 1);
            var first = Child();
            var second = Child(false);
            one.target = first;
            two.target = second;
            var query = D(("rootId", RootId), ("components", L(D(("type", "SceneQueryProbe")), Link("BoxCollider"))));
            var properties = D(("m_Size", D(("x", 2), ("y", 3), ("z", 4))), ("m_IsTrigger", false));
            Map EditBoth(string hash = null) => Exec("scene_query_edit", ("query", query), ("component", 1),
                ("properties", properties), ("expect", D(("m_IsTrigger", true))),
                ("action", hash == null ? "preview" : "apply"), ("expectedPlanHash", hash));
            AssertError(EditBoth(), "PRECONDITION_FAILED");
            second.isTrigger = true;
            var preview = EditBoth();
            AssertOk(preview);
            var hash = (string)preview["planHash"];
            AssertError(Change(query, properties, hash, 1), "STALE_PLAN");
            second.isTrigger = false;
            AssertError(EditBoth(hash), "PRECONDITION_FAILED");
            Assert.IsTrue(first.isTrigger);
            Assert.AreEqual(Vector3.one, first.size);
            second.isTrigger = true;
            AssertOk(EditBoth(hash));
            Assert.AreEqual(new Vector3(2, 3, 4), first.size);
            Assert.IsFalse(second.isTrigger);
            Undo.PerformUndo();
            Assert.IsTrue(first.isTrigger && second.isTrigger);
            Assert.AreEqual(Vector3.one, second.size);
        }

        [Test]
        public void TypedQueryRejectsInvalidOrStructuralWritesBeforeApplyingAnything()
        {
            var first = Probe(1, 1);
            var second = Probe(2, 1);
            second.ranks = new int[1];
            var query = Probes();
            foreach (var properties in new[] {
                D(), D(("rank", 1.5)), D(("rank", "3")), D(("rank", true)), D(("small", 256)),
                D(("score", double.NaN)), D(("label", 5)), D(("kind", "Missing")), D(("kind", 1)),
                D(("missing", true)), D(("target", null)), D(("m_Script", null)), D(("m_ObjectHideFlags", 1)),
                D(("ranks.Array.size", 3)), D(("rank", 8), ("ranks.Array.data[1]", 3)), D(("ranks", L(1, 2))),
                D(("ranks.Array.data[0]", 3), ("ranks", L(1))) })
                AssertError(Change(query, properties), "INVALID_ARGS");
            AssertError(Change(BoxQuery(), D(("m_Size", D(("x", 1))))), "INVALID_ARGS");
            AssertError(Change(BoxQuery(), D(("m_Size", D(("x", 1), ("y", 1), ("z", double.MaxValue))))), "INVALID_ARGS");
            AssertError(Exec("scene_query_edit", ("query", query), ("component", 0), ("enabled", true),
                ("properties", D(("rank", 2)))), "INVALID_ARGS");
            Assert.AreEqual(1, first.rank);
            Assert.AreEqual(2, first.ranks[1]);
            Assert.AreEqual(2, second.rank);
        }

        [Test]
        public void TypedEditRevertsWholeGroupWhenValidationChangesALaterTarget()
        {
            var first = Probe(1, 1);
            var second = Probe(2, 1);
            second.clampRank = true;
            var query = Probes();
            var properties = D(("rank", 12));
            var preview = Change(query, properties);
            AssertOk(preview);
            Assert.Throws<System.InvalidOperationException>(() => SceneQueryTools.Edit(
                D(("query", query), ("properties", properties), ("component", 0), ("action", "apply"),
                    ("expectedPlanHash", preview["planHash"]))));
            Assert.AreEqual(1, first.rank);
            Assert.AreEqual(2, second.rank);
        }

        [Test]
        public void AssetInputsRequireExactBoundedPathsAndNoSceneSelector()
        {
            var fields = D(("cost", 1));
            foreach (var paths in new[] { L(), L(12), L("Assets/../ProjectSettings/a.asset"), L("Packages/Foo/test.asset"),
                L("Assets/Foo.asset", "Assets/Foo.asset"), new List<object>(new object[33]) })
                AssertError(Exec("scene_query_edit", ("assets", paths), ("properties", fields)), "INVALID_ARGS");
            AssertError(Exec("scene_query_edit", ("assets", L("Assets/Foo.asset")), ("query", Probes()),
                ("component", 0), ("properties", fields)), "INVALID_ARGS");
        }

        [Test, Category(TestCategories.WritesProjectAssets)]
        public void ScriptableObjectBatchChecksNestedDataAndUndoesWithoutSaving()
        {
            var stem = "Assets/__QueryEdit_" + System.Guid.NewGuid().ToString("N");
            var a = stem + "_a.asset";
            var b = stem + "_b.asset";
            var first = ScriptableObject.CreateInstance<QueryEditFixture>();
            var second = ScriptableObject.CreateInstance<QueryEditFixture>();
            try
            {
                AssetDatabase.CreateAsset(first, a);
                AssetDatabase.CreateAsset(second, b);
                var original = System.IO.File.ReadAllBytes(a);
                var paths = L(a, b);
                var properties = D(("tiers.Array.data[1].cost", 5),
                    ("tiers.Array.data[1].tint", D(("r", 1), ("g", 0), ("b", 0), ("a", 1))));
                Map Assets(string hash = null) => Exec("scene_query_edit", ("assets", paths), ("properties", properties),
                    ("expect", D(("retired", false))), ("action", hash == null ? "preview" : "apply"), ("expectedPlanHash", hash));
                var preview = Assets();
                AssertOk(preview);
                Assert.AreEqual(a, Entry((Map)preview["plan"], "changes")["assetPath"]);
                var hash = (string)preview["planHash"];
                second.retired = true;
                AssertError(Assets(hash), "PRECONDITION_FAILED");
                second.retired = false;
                second.tiers[1].cost = 1;
                AssertError(Assets(hash), "STALE_PLAN");
                second.tiers[1].cost = 0;
                paths.RemoveAt(1);
                AssertError(Assets(hash), "STALE_PLAN");
                paths.Add(b);
                Assert.AreEqual(0, first.tiers[1].cost);
                AssertOk(Assets(hash));
                Assert.AreEqual(5, first.tiers[1].cost);
                Assert.AreEqual(Color.red, second.tiers[1].tint);
                Assert.IsTrue(EditorUtility.IsDirty(first));
                CollectionAssert.AreEqual(original, System.IO.File.ReadAllBytes(a));
                Undo.PerformUndo();
                Assert.AreEqual(0, first.tiers[1].cost);
                Assert.AreEqual(Color.clear, second.tiers[1].tint);
            }
            finally
            {
                AssetDatabase.DeleteAsset(a);
                AssetDatabase.DeleteAsset(b);
                if (first != null) Object.DestroyImmediate(first);
                if (second != null) Object.DestroyImmediate(second);
            }
        }

        [Test]
        public void QueryEditsRejectChangedValuesAndMembershipThenUndoTogether()
        {
            var first = Child();
            var second = Child();
            var query = BoxQuery();
            var preview = Edit(query);
            AssertOk(preview);
            Assert.AreEqual(2, preview["wouldChange"]);
            Assert.IsTrue(first.enabled && second.enabled);
            var hash = (string)preview["planHash"];
            second.enabled = false;
            AssertError(Edit(query, hash), "STALE_PLAN");
            Assert.IsTrue(first.enabled);
            second.enabled = true;
            var third = Child();
            AssertError(Edit(query, hash), "STALE_PLAN");
            Assert.IsTrue(first.enabled && second.enabled && third.enabled);
            var apply = Edit(query, (string)Edit(query)["planHash"]);
            AssertOk(apply);
            Assert.AreEqual(true, apply["applied"]);
            Assert.IsFalse(first.enabled || second.enabled || third.enabled);
            Undo.PerformUndo();
            Assert.IsTrue(first.enabled && second.enabled && third.enabled);
        }

        [Test]
        public void QueryEditRollsBackWhenCanceledDuringFinalUndoFlush()
        {
            var box = Child();
            var query = BoxQuery();
            string hash = (string)Edit(query)["planHash"];
            using (var cancellation = new System.Threading.CancellationTokenSource())
            using (McpCancellation.Enter("test-edit-flush", cancellation))
            {
                UndoPropertyModification[] Cancel(UndoPropertyModification[] modifications)
                {
                    if (System.Array.Exists(modifications, modification => modification.currentValue?.target == box))
                        cancellation.Cancel();
                    return modifications;
                }
                Undo.postprocessModifications += Cancel;
                try
                {
                    Assert.Throws<System.OperationCanceledException>(() => SceneQueryTools.Edit(
                        D(("action", "apply"), ("expectedPlanHash", hash), ("component", 0), ("enabled", false), ("query", query))));
                    Assert.IsTrue(box.enabled);
                }
                finally { Undo.postprocessModifications -= Cancel; }
            }
        }

        [Test]
        public void QueryEditsRequireACompleteUnpagedSelectionAndBoolean()
        {
            var box = Child();
            var query = BoxQuery();
            AssertError(Edit(query, ""), "STALE_PLAN");
            AssertError(Exec("scene_query_edit", ("component", 0), ("query", query), ("enabled", "false")), "INVALID_ARGS");
            AssertError(Edit(query, null, 1), "INVALID_ARGS");
            query["limit"] = 1;
            AssertError(Edit(query), "INVALID_ARGS");
            query.Remove("limit");
            query["maxScanned"] = 1;
            AssertError(Edit(query), "INCOMPLETE_SELECTION");
            query.Remove("maxScanned");
            for (int i = 0; i < 32; i++) Child();
            AssertError(Edit(query), "INCOMPLETE_SELECTION");
            Assert.IsTrue(box.enabled);
        }

        [Test]
        public void QueryEditsRejectGapsAndRepeatedLinkedTargets()
        {
            var box = Child();
            var one = Probe(1, 0);
            var two = Probe(2, 0);
            one.target = two.target = box;
            var query = D(("rootId", RootId), ("components", L(D(("type", "SceneQueryProbe")), Link("BoxCollider"))));
            AssertError(Edit(query, null, 1), "INVALID_ARGS");
            two.target = null;
            var preview = Edit(query, null, 1);
            AssertOk(preview);
            Assert.AreEqual(ToolRegistry.GetObjectId(box), Entry((Map)preview["plan"], "changes")["targetId"]);
            two.target = box.gameObject;
            box.gameObject.AddComponent<BoxCollider>();
            AssertError(Edit(query, (string)preview["planHash"], 1), "INCOMPLETE_SELECTION");
            Assert.IsTrue(box.enabled);
        }

        [Test]
        public void ReferencesFollowExactComponentsThroughACycleAndAggregateSharedTargetsPerRow()
        {
            var first = Probe(1, 0);
            var second = Probe(2, 0);
            var peer = Probe(3, 10);
            first.target = second.target = peer;
            peer.links = new[] { first };
            var next = Link("SceneQueryProbe");
            next["any"] = L(Condition("rank", "lt", 1), Condition("label", "endsWith", "-3"));
            next["stats"] = L("score");
            var back = Link("SceneQueryProbe", 1, "links.Array.data[0]");
            back["fields"] = L("rank");
            var specs = L(D(("type", "SceneQueryProbe")), next, back);
            var result = Exec("scene_query", ("rootId", RootId), ("components", specs), ("limit", 1));
            AssertOk(result);
            Assert.AreEqual(true, result["complete"], MiniJSON.Serialize(result));
            Assert.AreEqual(2, result["matched"]);
            Assert.AreEqual(20d, Entry(result, "stats")["sum"]);
            Assert.AreEqual(1, Fields(result, 2)["rank"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(peer.gameObject), Entry(Entry(result, "rows"), "components", 1)["gameObjectId"]);
            next["any"] = L(Condition("rank", "eq", 3), Condition("score", "eq", "bad"));
            result = Exec("scene_query", ("rootId", RootId), ("components", specs), ("limit", 0));
            Assert.AreEqual("incompatibleFilter", Entry(result, "gaps")["reason"]);
            Assert.AreEqual(0, Entry(result, "stats")["count"]);
        }

        [Test]
        public void ReferencesStayInScopeAndDistinguishDirectAndOwnerSelection()
        {
            var source = Probe(1, 0);
            var other = Child();
            var extra = other.gameObject.AddComponent<BoxCollider>();
            source.target = extra;
            var spec = Link("BoxCollider");
            var specs = L(D(("type", "SceneQueryProbe")), spec);
            Map Scan(string id) => Exec("scene_query", ("rootId", id), ("components", specs));
            var result = Scan(RootId);
            AssertOk(result);
            Assert.AreEqual(ToolRegistry.GetObjectId(extra), Entry(Entry(result, "rows"), "components", 1)["instanceId"]);
            Assert.AreEqual("unresolvedReference", Entry(Scan(ToolRegistry.GetObjectId(source.gameObject)), "gaps")["reason"]);
            ((Map)spec["from"])["owner"] = true;
            Assert.AreEqual("ambiguousComponent", Entry(Scan(RootId), "gaps")["reason"]);
            source.target = other.gameObject;
            spec["index"] = 0;
            Assert.AreEqual(ToolRegistry.GetObjectId(other), Entry(Entry(Scan(RootId), "rows"), "components", 1)["instanceId"]);
            source.target = null;
            Assert.AreEqual(0, Scan(RootId)["matched"]);
            Assert.AreEqual(true, Scan(RootId)["complete"]);
        }

        [Test]
        public void LinksValidateShapeAndDoNotInvokeGetters()
        {
            var source = Probe(1, 0);
            source.target = root.AddComponent<SafetyGetterProbe>();
            SafetyGetterProbe.GetterCalls = 0;
            var link = Link(typeof(SafetyGetterProbe).FullName);
            link["fields"] = L("Level");
            Map Scan(Map spec) => Exec("scene_query", ("rootId", RootId), ("components", L(D(("type", "SceneQueryProbe")), spec)));
            Assert.AreEqual("missingPath", Entry(Scan(link), "gaps")["reason"]);
            Assert.AreEqual(0, SafetyGetterProbe.GetterCalls);
            Assert.AreEqual("notObjectReference", Entry(Scan(Link("Transform", 0, "rank")), "gaps")["reason"]);
            AssertError(Scan(Link("Transform", 1)), "INVALID_ARGS");
            AssertError(Scan(D(("type", "Transform"), ("any", L()))), "INVALID_ARGS");
        }

        SceneQueryProbe Probe(int rank, double score, bool trigger = true)
        {
            var probe = Child(trigger).gameObject.AddComponent<SceneQueryProbe>();
            probe.label = "North-" + rank;
            probe.rank = rank;
            probe.score = score;
            return probe;
        }

        [Test]
        public void StatsIncludeEveryQualifyingRowEvenOutsidePageAndRequireLaterComponentsToMatch()
        {
            Probe(0, 100);
            Probe(1, 1.25);
            Probe(2, 200, false);
            var third = Probe(3, -0.75);
            Probe(4, 300);
            var specs = L(D(("type", "SceneQueryProbe"), ("where", L(
                Condition("rank", "gte", 1L), Condition("rank", "lt", 4),
                Condition("kind", "in", L("SceneView", "Game")), Condition("label", "startsWith", "North"))),
                ("stats", L("score", "rank"))), D(("type", "BoxCollider"), ("equals", D(("m_IsTrigger", true)))));
            var page = Exec("scene_query", ("rootId", RootId), ("components", specs), ("offset", 1), ("limit", 1));
            AssertOk(page);
            Assert.AreEqual(true, page["complete"], MiniJSON.Serialize(page));
            Assert.AreEqual(ToolRegistry.GetObjectId(third.gameObject), Entry(page, "rows")["instanceId"]);
            var stat = Entry(page, "stats");
            Assert.AreEqual(0, stat["component"]);
            Assert.AreEqual("score", stat["path"]);
            Assert.AreEqual(2, stat["count"]);
            Assert.AreEqual(-0.75, stat["min"]);
            Assert.AreEqual(1.25, stat["max"]);
            Assert.AreEqual(0.5, stat["sum"]);
            Assert.AreEqual(0.25, stat["mean"]);
            Assert.AreEqual(4d, Entry(page, "stats", 1)["sum"]);
            var summary = Exec("scene_query", ("rootId", RootId), ("components", specs), ("limit", 0));
            Assert.AreEqual(page["stats"], summary["stats"]);
            Assert.IsEmpty((List<object>)summary["rows"]);
        }

        [Test]
        public void NamePrefixCountsOnlyCaseSensitiveMatches()
        {
            Child().name = "Tree Oak";
            Child().name = "Tree Pine";
            Child().name = "tree birch";
            var result = Exec("scene_query", ("rootId", RootId), ("components", L(D(("type", "BoxCollider")))),
                ("nameStartsWith", "Tree"), ("limit", 0));
            AssertOk(result);
            Assert.AreEqual(2, result["matched"]);
            Assert.AreEqual(true, result["complete"]);
        }

        [Test]
        public void WithoutExcludesAnyNamedTypeAndStringTestsAreOrdinal()
        {
            Probe(1, 0).gameObject.AddComponent<SphereCollider>();
            Probe(2, 0);
            Probe(3, 0);
            Probe(4, 0).label = "north-4";
            var specs = L(D(("type", "SceneQueryProbe"), ("where", L(
                Condition("rank", "notIn", L(2, 7)), Condition("label", "contains", "North"),
                Condition("label", "ne", "North-5")))));
            var result = Exec("scene_query", ("rootId", RootId), ("components", specs),
                ("without", L("UnityEngine.SphereCollider", "MeshFilter")));
            AssertOk(result);
            Assert.AreEqual(true, result["complete"]);
            Assert.AreEqual(1, result["matched"]);
            AssertError(Exec("scene_query", ("components", specs), ("without", L("SceneQueryProbe"))), "INVALID_ARGS");
            AssertError(Exec("scene_query", ("components", specs), ("without", L("MissingTypeXYZ"))), "INVALID_ARGS");
        }

        [Test]
        public void MixedMembershipAndUnsupportedStatsReportGapsEvenAtZeroLimit()
        {
            Probe(1, 10);
            var spec = D(("type", "SceneQueryProbe"), ("stats", L("score")), ("where", L(Condition("rank", "in", L(1, "1")))));
            var result = Exec("scene_query", ("rootId", RootId), ("components", L(spec)), ("limit", 0));
            AssertOk(result);
            Assert.AreEqual(false, result["complete"]);
            Assert.AreEqual("incompatibleFilter", Entry(result, "gaps")["reason"]);
            Assert.AreEqual(0, Entry(result, "stats")["count"]);
            Assert.IsFalse(Entry(result, "stats").ContainsKey("mean"));
            spec.Remove("where");
            spec["stats"] = L("score", "label");
            result = Exec("scene_query", ("rootId", RootId), ("components", L(spec)), ("limit", 0));
            Assert.AreEqual("incompatibleStatistic", Entry(result, "gaps")["reason"]);
            Assert.AreEqual("label", Entry(result, "gaps")["path"]);
            Assert.AreEqual(0, Entry(result, "stats")["count"]);
        }

        [Test]
        public void PartialStatsExcludeAmbiguousRowsAndReportOverflowWithoutInvalidJson()
        {
            Probe(1, double.MaxValue);
            Probe(2, 42).gameObject.AddComponent<BoxCollider>();
            Probe(3, double.MaxValue);
            var specs = L(D(("type", "SceneQueryProbe"), ("stats", L("score", "rank"))), D(("type", "BoxCollider")));
            var result = Exec("scene_query", ("rootId", RootId), ("components", specs));
            AssertOk(result);
            Assert.AreEqual(false, result["complete"]);
            Assert.AreEqual(1, result["skipped"]);
            Assert.AreEqual(2, result["matched"]);
            Assert.AreEqual(4d, Entry(result, "stats", 1)["sum"]);
            Assert.AreEqual(true, Entry(result, "stats")["overflow"]);
            Assert.IsFalse(Entry(result, "stats").ContainsKey("sum"));
            StringAssert.DoesNotContain("Infinity", MiniJSON.Serialize(result));
        }

        [Test]
        public void RejectsMalformedPredicatesBeforeScanning()
        {
            foreach (var condition in new[] {
                Condition("rank", "in", L()), Condition("rank", "notIn", new List<object>(new object[17])),
                Condition("rank", "gt", "2"), Condition("label", "endsWith", false),
                Condition("rank", "eq", L(1)), Condition("rank", "unknown", true),
                D(("op", "ne"), ("path", "rank")), D(("path", "rank"), ("op", "eq"), ("value", 1), ("extra", true)) })
                AssertError(Exec("scene_query", ("components", L(D(("type", "SceneQueryProbe"), ("where", L(condition)))))), "INVALID_ARGS");
        }

        [Test]
        public void ProjectsMatchingComponentsAndPaginatesDuplicateNamesInHierarchyOrder()
        {
            var first = Child();
            first.size = new Vector3(3, 2, 1);
            first.transform.localPosition = Vector3.up;
            Child(false);
            var last = Child();
            last.gameObject.SetActive(false);
            last.gameObject.layer = 2;
            var specs = L(D(("type", "UnityEngine.BoxCollider"), ("fields", L("m_Size")), ("equals", D(("m_IsTrigger", true)))),
                D(("type", "Transform"), ("fields", L("m_LocalPosition"))));
            var result = Exec("scene_query", ("rootId", RootId), ("components", specs), ("limit", 1), ("discover", true));
            AssertOk(result);
            Assert.AreEqual(true, result["complete"], MiniJSON.Serialize(result));
            Assert.AreEqual(true, result["truncated"]);
            Assert.AreEqual(2, result["matched"]);
            Assert.AreEqual(1, result["active"]);
            Assert.AreEqual(1, result["inactive"]);
            Assert.AreEqual(1, ((Map)result["byLayer"])["2"]);
            Assert.AreEqual("Vector3", ((Map)Entry(result, "schema")["paths"])["m_Size"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(first.gameObject), Entry(result, "rows")["instanceId"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(first), Entry(Entry(result, "rows"), "components")["instanceId"]);
            Assert.AreEqual(3f, ((Map)Fields(result)["m_Size"])["x"]);
            Assert.AreEqual(1f, ((Map)Fields(result, 1)["m_LocalPosition"])["y"]);

            var second = Exec("scene_query", ("rootId", RootId), ("components", specs), ("offset", result["nextOffset"]));
            AssertOk(second);
            Assert.AreEqual(ToolRegistry.GetObjectId(last.gameObject), Entry(second, "rows")["instanceId"]);
            Assert.AreEqual(false, second["truncated"]);
            Assert.IsFalse(second.ContainsKey("nextOffset"));
            var counts = Exec("scene_query", ("rootId", RootId), ("components", specs), ("limit", 0), ("active", false));
            Assert.AreEqual(1, counts["matched"]);
            Assert.IsEmpty((List<object>)counts["rows"]);
        }

        [Test]
        public void NestedRootIncludesItselfButNoSiblingsAndDuplicateComponentsNeedIndex()
        {
            var child = Child();
            var extra = child.gameObject.AddComponent<BoxCollider>();
            Child();
            var subtree = ToolRegistry.GetObjectId(child.gameObject);
            var result = Exec("scene_query", ("rootId", subtree), ("components", L(D(("type", "BoxCollider")))));
            AssertOk(result);
            Assert.AreEqual(false, result["complete"]);
            Assert.AreEqual("ambiguousComponent", Entry(result, "gaps")["reason"]);
            Assert.AreEqual(0, result["matched"]);

            var indexed = Exec("scene_query", ("rootId", subtree), ("components", L(D(("type", "BoxCollider"), ("index", 1L)))));
            AssertOk(indexed);
            Assert.AreEqual(1, indexed["matched"]);
            Assert.AreEqual(ToolRegistry.GetObjectId(extra), Entry(Entry(indexed, "rows"), "components")["instanceId"]);
        }

        [Test]
        public void ReferenceIdsCanBeFilteredAndProjectedWithoutInstantiatingAMesh()
        {
            var mesh = new Mesh();
            try
            {
                var filter = root.AddComponent<MeshFilter>();
                filter.sharedMesh = mesh;
                Child().gameObject.AddComponent<MeshFilter>();
                var id = ToolRegistry.GetObjectId(mesh);
                var spec = D(("type", "MeshFilter"), ("fields", L("m_Mesh")), ("equals", D(("m_Mesh", id))));
                var result = Exec("scene_query", ("rootId", RootId), ("components", L(spec)));
                AssertOk(result);
                Assert.AreEqual(1, result["matched"], MiniJSON.Serialize(result));
                Assert.AreEqual(id, ((Map)Fields(result)["m_Mesh"])["instanceId"]);
                Assert.AreSame(mesh, filter.sharedMesh);
                spec["equals"] = D(("m_Mesh", null));
                var empty = Exec("scene_query", ("rootId", RootId), ("components", L(spec)));
                Assert.AreEqual(1, empty["matched"]);
                Assert.IsNull(Fields(empty)["m_Mesh"]);
                spec.Remove("equals");
                spec["where"] = L(Condition("m_Mesh", "notIn", L(null, id)));
                var neither = Exec("scene_query", ("rootId", RootId), ("components", L(spec)));
                Assert.AreEqual(true, neither["complete"]);
                Assert.AreEqual(0, neither["matched"]);
                spec["where"] = L(Condition("m_Mesh", "ne", "Assets/no.mesh"));
                var invalid = Exec("scene_query", ("rootId", RootId), ("components", L(spec)));
                Assert.AreEqual("incompatibleFilter", Entry(invalid, "gaps")["reason"]);
                Assert.AreEqual(0, invalid["matched"]);
                Assert.AreSame(mesh, filter.sharedMesh);
            }
            finally { Object.DestroyImmediate(mesh); }
        }

        [Test]
        public void MissingSerializedPathReportsAGapWithoutRunningUserGetter()
        {
            root.AddComponent<SafetyGetterProbe>();
            SafetyGetterProbe.GetterCalls = 0;
            var result = Exec("scene_query", ("rootId", RootId),
                ("components", L(D(("type", typeof(SafetyGetterProbe).FullName), ("fields", L("Level"))))));
            AssertOk(result);
            Assert.AreEqual(0, SafetyGetterProbe.GetterCalls);
            Assert.AreEqual(false, result["complete"]);
            Assert.AreEqual("missingPath", Entry(result, "gaps")["reason"]);
            Assert.AreEqual("Level", Entry(result, "gaps")["path"]);
        }

        [Test]
        public void ScanBudgetIsIndependentOfPageSizeAndValidationRejectsUnknownOperations()
        {
            Child();
            var components = L(D(("type", "Transform")));
            var result = Exec("scene_query", ("components", components), ("maxScanned", 1));
            AssertOk(result);
            Assert.AreEqual(1, result["scanned"]);
            Assert.AreEqual(false, result["complete"]);
            Assert.AreEqual("maxScanned", result["stopReason"]);
            AssertError(Exec("scene_query", ("components", components), ("limit", 0.5)), "INVALID_ARGS");
            AssertError(Exec("scene_query", ("components", components), ("active", 1)), "INVALID_ARGS");
            AssertError(Exec("scene_query", ("components", L(D(("type", "Transform"), ("call", "DetachChildren"))))), "INVALID_ARGS");
            AssertError(Exec("scene_query", ("components", L(D(("type", "Transform"), ("index", -1))))), "INVALID_ARGS");
            AssertError(Exec("scene_query", ("components", components), ("scenePath", "Assets/__NoSuchLoadedScene.unity")), "OBJECT_NOT_FOUND");
            Assert.AreEqual(1, root.transform.childCount);
        }
    }
}
#endif
