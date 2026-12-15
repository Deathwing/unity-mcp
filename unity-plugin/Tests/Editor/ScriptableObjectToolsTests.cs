// ScriptableObjectToolsTests — manage_scriptable_object end to end through
// ToolRegistry.Execute against UnityMcpTestScriptableObject. Assets land under
// Assets/__UnityMcpTests, which TearDown deletes.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class ScriptableObjectToolsTests
    {
        private const string TypeName = "UnityMcpTestScriptableObject";
        private const string FullTypeName = "UnityMCP.Tests.UnityMcpTestScriptableObject";

        private readonly List<GameObject> _sceneObjects = new List<GameObject>();

        [SetUp]
        public void SetUp() => EnsureRoot();

        [TearDown]
        public void TearDown()
        {
            foreach (var go in _sceneObjects)
                if (go != null) Object.DestroyImmediate(go);
            _sceneObjects.Clear();
            AssetDatabase.DeleteAsset(Root);
        }

        private static UnityMcpTestScriptableObject Load(string path) =>
            AssetDatabase.LoadAssetAtPath<UnityMcpTestScriptableObject>(path);

        private static string CreateData(string name, Dictionary<string, object> properties = null)
        {
            var path = $"{Root}/{name}.asset";
            var args = new List<(string, object)> { ("action", "create"), ("type", TypeName), ("assetPath", path) };
            if (properties != null) args.Add(("properties", properties));
            AssertOk(Exec("manage_scriptable_object", args.ToArray()));
            return path;
        }

        [Test]
        public void ListTypes_FindsProjectTypes_WithCreateAssetMenu()
        {
            var r = Exec("manage_scriptable_object", ("action", "list_types"), ("query", "UnityMcpTest"));
            AssertOk(r);
            var types = ((List<object>)r["types"]).Cast<Dictionary<string, object>>().ToList();
            var mine = types.Single(t => (string)t["type"] == FullTypeName);
            Assert.AreEqual("UnityMCP Tests/Test Data", mine["menuName"]);
            Assert.AreEqual("TestData", mine["fileName"]);

            var all = Exec("manage_scriptable_object", ("action", "list_types"), ("pageSize", 200L));
            foreach (var t in ((List<object>)all["types"]).Cast<Dictionary<string, object>>())
                Assert.IsFalse(((string)t["assembly"]).StartsWith("UnityEngine") || ((string)t["assembly"]).StartsWith("UnityEditor"),
                    "Unity's own types are hidden by default: " + t["type"]);

            var withUnity = Exec("manage_scriptable_object", ("action", "list_types"), ("includeUnity", true), ("query", "UnityEngine."));
            Assert.Greater((int)withUnity["total"], 0);
        }

        [Test]
        public void Create_WithProperties_SavesValues()
        {
            var path = CreateData("Data", D(
                ("count", 3L), ("label", "Boss"), ("mode", "hard"), ("tint", "#FF0000"),
                ("offset", L(0.0, 1.0, 0.0)), ("items", L(1L, 2L)), ("stats", D(("hp", 10L), ("armor", 0.5)))));
            var data = Load(path);
            Assert.IsNotNull(data);
            Assert.AreEqual(3, data.count);
            Assert.AreEqual("Boss", data.label);
            Assert.AreEqual(UnityMcpTestScriptableObject.Mode.Hard, data.mode);
            Assert.AreEqual(Color.red, data.tint);
            Assert.AreEqual(Vector3.up, data.offset);
            CollectionAssert.AreEqual(new[] { 1, 2 }, data.items);
            Assert.AreEqual(10, data.stats.hp);
            Assert.AreEqual(0.5f, data.stats.armor);
            Assert.AreEqual("Data", data.name);
        }

        [Test]
        public void Create_BadTypeName_HasDidYouMean()
        {
            var r = Exec("manage_scriptable_object", ("action", "create"), ("type", "UnityMcpTestScriptableObjekt"), ("assetPath", Root + "/X.asset"));
            AssertError(r, "INVALID_ARGS");
            Assert.AreEqual(FullTypeName, r["didYouMean"]);
            Assert.IsFalse(File.Exists(Root + "/X.asset"));
        }

        [Test]
        public void Create_DryRun_And_OverwriteRules()
        {
            var dry = Exec("manage_scriptable_object", ("action", "create"), ("type", FullTypeName), ("assetPath", Root + "/Dry"), ("dryRun", true),
                ("properties", D(("count", 9L))));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.AreEqual(1, ((List<object>)dry["changes"]).Count);
            Assert.IsFalse(File.Exists(Root + "/Dry.asset"));

            var path = CreateData("Twice", D(("count", 1L)));
            var guid = AssetDatabase.AssetPathToGUID(path);
            AssertError(Exec("manage_scriptable_object", ("action", "create"), ("type", TypeName), ("assetPath", path)), "INVALID_ARGS");
            AssertError(Exec("manage_scriptable_object", ("action", "create"), ("type", TypeName), ("assetPath", path), ("overwrite", true)), "CONFIRM_REQUIRED");
            var replaced = Exec("manage_scriptable_object", ("action", "create"), ("type", TypeName), ("assetPath", path), ("overwrite", true), ("confirm", true),
                ("properties", D(("count", 2L))));
            AssertOk(replaced);
            Assert.AreEqual(guid, replaced["guid"], "same type keeps the GUID");
            Assert.AreEqual(2, Load(path).count);
        }

        [Test]
        public void Set_GrowsArrays_AndResolvesObjectReferences()
        {
            var path = CreateData("Refs", D(("items", L(1L, 2L))));
            var material = new Material(Shader.Find("Sprites/Default"));
            AssetDatabase.CreateAsset(material, Root + "/M.mat");
            var go = new GameObject("RefPrefab");
            var prefab = PrefabUtility.SaveAsPrefabAsset(go, Root + "/RefPrefab.prefab");
            Object.DestroyImmediate(go);

            var r = Exec("manage_scriptable_object", ("action", "set"), ("assetPath", path), ("properties", D(
                ("items.Array.data[3]", 9L),       // listed first on purpose: size keys are applied first
                ("items.Array.size", 4L),
                ("items[2]", 7L),
                ("material", AssetDatabase.AssetPathToGUID(Root + "/M.mat")),
                ("prefab", Root + "/RefPrefab.prefab"),
                ("speed", "2.5"))));
            AssertOk(r);
            Assert.AreEqual(true, r["saved"]);

            var data = Load(path);
            CollectionAssert.AreEqual(new[] { 1, 2, 7, 9 }, data.items);
            Assert.AreEqual(material, data.material);
            Assert.AreEqual(prefab, data.prefab);
            Assert.AreEqual(2.5f, data.speed);
            Assert.IsFalse(EditorUtility.IsDirty(data), "written to disk");

            var changes = ((List<object>)r["changes"]).Cast<Dictionary<string, object>>().ToList();
            var size = changes.Single(c => (string)c["propertyPath"] == "items.Array.size");
            Assert.AreEqual(2, size["before"]);
            Assert.AreEqual(4, size["after"]);
        }

        [Test]
        public void Set_UnknownProperty_HasDidYouMean_AndChangesNothing()
        {
            var path = CreateData("Hints", D(("count", 1L), ("items", L(5L))));
            var r = Exec("manage_scriptable_object", ("action", "set"), ("target", path), ("properties", D(("count", 4L), ("cuont", 2L))));
            AssertError(r, "INVALID_ARGS");
            var problems = ((List<object>)r["propertyProblems"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual("count", problems.Single()["didYouMean"]);
            Assert.AreEqual(1, Load(path).count, "all-or-nothing");

            var outOfRange = Exec("manage_scriptable_object", ("action", "set"), ("target", path), ("properties", D(("items.Array.data[5]", 1L))));
            AssertError(outOfRange, "INVALID_ARGS");
            var p = ((List<object>)outOfRange["propertyProblems"]).Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual(1, p["arraySize"]);
            StringAssert.Contains("out of range", (string)p["error"]);

            var badEnum = Exec("manage_scriptable_object", ("action", "set"), ("target", path), ("properties", D(("mode", "Hrad"))));
            AssertError(badEnum, "INVALID_ARGS");
            StringAssert.Contains("Hard", (string)badEnum["error"]);
        }

        [Test]
        public void Set_DryRun_ChangesNothing_AndSceneRefsAreRefused()
        {
            var path = CreateData("DrySet", D(("count", 1L)));
            var dry = Exec("manage_scriptable_object", ("action", "set"), ("assetPath", path), ("dryRun", true), ("properties", D(("count", 8L))));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            var change = (Dictionary<string, object>)((List<object>)dry["changes"])[0];
            Assert.AreEqual(1, change["before"]);
            Assert.AreEqual(8, change["after"]);
            Assert.AreEqual(1, Load(path).count);

            var sceneGo = new GameObject("UmcpSceneRef");
            _sceneObjects.Add(sceneGo);
            var refused = Exec("manage_scriptable_object", ("action", "set"), ("assetPath", path), ("properties", D(("prefab", "/UmcpSceneRef"))));
            AssertError(refused, "INVALID_ARGS");
            StringAssert.Contains("scene object", (string)refused["error"]);
        }

        [Test]
        public void Find_And_Get()
        {
            var path = CreateData("Findable", D(("items", L(3L, 4L))));
            var found = Exec("manage_scriptable_object", ("action", "find"), ("type", TypeName));
            AssertOk(found);
            var results = ((List<object>)found["results"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(results.Any(x => (string)x["assetPath"] == path), MiniJSON.Serialize(found));

            var got = Exec("manage_scriptable_object", ("action", "get"), ("assetPath", path), ("propertyPath", "items"));
            AssertOk(got);
            CollectionAssert.AreEqual(new List<object> { 3, 4 }, (List<object>)got["value"]);
        }
    }
}

#endif
