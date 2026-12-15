#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class PrefabResourceTests
    {
        const string Prefix = "unity://project/prefab/";

        static void AssertEquivalent(Map full, Map packed)
        {
            var nodes = (List<object>)full["nodes"];
            var rows = (List<object>)packed["rows"];
            var types = (List<string>)packed["types"];
            var siblings = new Dictionary<int, int>();
            var original = packed.TryGetValue("componentCounts", out var raw) ? (Map)raw : new Map();
            CollectionAssert.AreEqual(new[] { "parentIndex", "name", "activeSelf", "layer", "childCount",
                "componentTypeIds" }, (string[])packed["columns"]);
            Assert.AreEqual(nodes.Count, rows.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                var row = (object[])rows[i];
                var node = (Map)nodes[i];
                int parent = (int)row[0];
                siblings.TryGetValue(parent, out int sibling);
                siblings[parent] = sibling + 1;
                Assert.AreEqual(i, node["index"]);
                Assert.AreEqual(sibling, node["siblingIndex"]);
                for (int j = 0; j < 5; j++) Assert.AreEqual(node[((string[])packed["columns"])[j]], row[j]);
                var codes = (List<object>)row[5];
                CollectionAssert.AreEqual((List<object>)node["components"],
                    codes.ConvertAll(id => id == null ? null : types[(int)id]));
                bool clipped = original.TryGetValue(i.ToString(System.Globalization.CultureInfo.InvariantCulture), out var count);
                Assert.AreEqual(clipped, node["componentsTruncated"]);
                Assert.AreEqual(clipped ? (int)count : codes.Count, node["componentCount"]);
            }
        }

        [Test]
        public void OnlyExactGuidRoutesMatch()
        {
            string guid = Guid.NewGuid().ToString("N");
            Assert.IsTrue(PrefabResources.Matches(Prefix + guid));
            Assert.IsTrue(PrefabResources.Matches(Prefix + guid.ToUpperInvariant() + "/hierarchy"));
            Assert.IsTrue(PrefabResources.Matches(Prefix + guid + "/hierarchy/compact"));
            Assert.IsFalse(PrefabResources.Matches(Prefix + guid + "/compact"));
            Assert.IsFalse(PrefabResources.Matches(Prefix + guid + "/hierarchy/compact/"));
            Assert.IsFalse(PrefabResources.Matches(null));
            foreach (string token in new[] {
                "", guid.Substring(1), guid + "1", new string('g', 32), guid + "/", guid + "?x",
                guid + "/hierarchy/", guid + "/hierarchy\n", guid + "%2fhierarchy", "../Assets/Test.prefab"
            })
            {
                Assert.IsFalse(PrefabResources.Matches(Prefix + token));
                Assert.Throws<ArgumentException>(() => PrefabResources.Describe(Prefix + token));
            }
            Assert.Throws<ArgumentException>(() => PrefabResources.Describe(Prefix + guid));
        }

        [Test, Category("WritesProjectAssets")]
        public void ReadsImportedAssetWithoutInstantiatingOrChangingSelectionOrAsset()
        {
            string path = "Assets/PrefabResource_" + Guid.NewGuid().ToString("N") + ".prefab";
            var root = new GameObject("Root", typeof(BoxCollider));
            try
            {
                var a = new GameObject("Same");
                a.transform.SetParent(root.transform, false);
                a.SetActive(false);
                new GameObject("Same").transform.SetParent(root.transform, false);
                new GameObject("Nested").transform.SetParent(a.transform, false);
                var asset = PrefabUtility.SaveAsPrefabAsset(root, path);
                Assert.IsNotNull(asset);
                string guid = AssetDatabase.AssetPathToGUID(path);
                string uri = Prefix + guid.ToUpperInvariant();
                var scene = SceneManager.GetActiveScene();
                int roots = scene.rootCount, scenes = SceneManager.sceneCount;
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                var selection = Selection.objects;
                var bytes = File.ReadAllBytes(path);
                int dirty = EditorUtility.GetDirtyCount(asset);

                var summary = PrefabResources.Describe(uri);
                Assert.AreEqual(path, summary["path"]);
                Assert.AreEqual(guid, summary["guid"]);
                Assert.AreEqual("Regular", summary["assetType"]);
                Assert.AreEqual(false, summary["truncated"]);
                Assert.IsFalse(summary.ContainsKey("nodes"));
                var info = (Map)summary["root"];
                Assert.AreEqual(2, info["childCount"]);
                CollectionAssert.AreEqual(new[] { "UnityEngine.Transform", "UnityEngine.BoxCollider" },
                    (List<object>)info["components"]);
                var hierarchy = PrefabResources.Describe(uri + "/hierarchy");
                var nodes = (List<object>)hierarchy["nodes"];
                Assert.AreEqual(false, hierarchy["truncated"]);
                Assert.AreEqual(4, nodes.Count);
                Assert.AreEqual(-1, ((Map)nodes[0])["parentIndex"]);
                Assert.AreEqual(false, ((Map)nodes[1])["activeSelf"]);
                Assert.AreEqual(1, ((Map)nodes[2])["siblingIndex"]);
                Assert.AreEqual(1, ((Map)nodes[3])["parentIndex"]);
                Assert.AreEqual("Nested", ((Map)nodes[3])["name"]);
                var packed = PrefabResources.Describe(uri + "/hierarchy/compact");
                Assert.AreEqual("prefab-rows/1", packed["format"]);
                Assert.IsFalse(packed.ContainsKey("nodes"));
                Assert.AreEqual(false, packed["truncated"]);
                AssertEquivalent(hierarchy, packed);
                Assert.IsFalse(packed.ContainsKey("componentCounts"));
                Assert.Less(MiniJSON.Serialize(packed).Length, MiniJSON.Serialize(hierarchy).Length);
                Assert.AreEqual(scene, SceneManager.GetActiveScene());
                Assert.AreEqual(roots, scene.rootCount);
                Assert.AreEqual(scenes, SceneManager.sceneCount);
                Assert.AreSame(stage, PrefabStageUtility.GetCurrentPrefabStage());
                CollectionAssert.AreEqual(selection, Selection.objects);
                Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(asset));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            }
            finally
            {
                Object.DestroyImmediate(root);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test, Category("WritesProjectAssets")]
        public void BoundsWidePrefabsLongNamesAndComponentLists()
        {
            string path = "Assets/PrefabResource_" + Guid.NewGuid().ToString("N") + ".prefab";
            var root = new GameObject("Wide");
            try
            {
                for (int i = 0; i < 33; i++) root.AddComponent<BoxCollider>();
                for (int i = 0; i < 130; i++)
                    new GameObject(new string('x', 110) + i, typeof(BoxCollider)).transform.SetParent(root.transform, false);
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, path));
                var data = PrefabResources.Describe(Prefix + AssetDatabase.AssetPathToGUID(path) + "/hierarchy");
                Assert.AreEqual(true, data["truncated"]);
                Assert.AreEqual(true, data["stringsTruncated"]);
                Assert.AreEqual(true, data["nodesTruncated"]);
                var nodes = (List<object>)data["nodes"];
                Assert.AreEqual(128, nodes.Count);
                Assert.AreEqual(130, ((Map)nodes[0])["childCount"]);
                var packed = PrefabResources.Describe(Prefix + AssetDatabase.AssetPathToGUID(path) + "/hierarchy/compact");
                Assert.AreEqual(true, packed["truncated"]);
                Assert.AreEqual(true, packed["stringsTruncated"]);
                Assert.AreEqual(true, packed["nodesTruncated"]);
                Assert.AreEqual(128, ((List<object>)packed["rows"]).Count);
                AssertEquivalent(data, packed);
                Assert.AreEqual(32, ((List<object>)((Map)nodes[0])["components"]).Count);
                Assert.AreEqual(true, ((Map)nodes[0])["componentsTruncated"]);
                Assert.AreEqual(0, ((List<object>)((Map)nodes[127])["components"]).Count);
                Assert.Less(Encoding.UTF8.GetByteCount(MiniJSON.Serialize(data)), 256 * 1024);
            }
            finally
            {
                Object.DestroyImmediate(root);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test, Category("WritesProjectAssets")]
        public void RejectsProjectAssetsThatAreNotPrefabs()
        {
            string path = "Assets/PrefabResource_" + Guid.NewGuid().ToString("N") + ".asset";
            try
            {
                AssetDatabase.CreateAsset(new Mesh(), path);
                string guid = AssetDatabase.AssetPathToGUID(path);
                Assert.AreEqual(32, guid.Length);
                Assert.Throws<ArgumentException>(() => PrefabResources.Describe(Prefix + guid));
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }
    }
}
#endif
