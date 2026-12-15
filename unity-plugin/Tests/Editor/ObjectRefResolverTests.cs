// ObjectRefResolverTests — handle parsing (pure) and a live resolve/describe round trip.

using System.Collections.Generic;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class ObjectRefParserTests
    {
        [Test]
        public void String_GlobalId()
        {
            var h = ObjectRefResolver.ParseHandle("GlobalObjectId_V1-2-abc-123-0");
            Assert.AreEqual("globalId", h.Kind);
            Assert.AreEqual("GlobalObjectId_V1-2-abc-123-0", h.GlobalId);
        }

        [Test]
        public void String_HierarchyPath_InstanceId_Guid()
        {
            Assert.AreEqual("hierarchyPath", ObjectRefResolver.ParseHandle("/Root/Child").Kind);
            var id = ObjectRefResolver.ParseHandle("568105584918855890");
            Assert.AreEqual("instanceId", id.Kind);
            Assert.AreEqual(568105584918855890L, id.InstanceId);
            Assert.AreEqual("instanceId", ObjectRefResolver.ParseHandle("-42").Kind);
            Assert.AreEqual("instanceId", ObjectRefResolver.ParseHandle(1234.0).Kind, "MiniJSON numbers arrive as double");
            Assert.AreEqual("guid", ObjectRefResolver.ParseHandle("0123456789abcdef0123456789ABCDEF").Kind);
        }

        [Test]
        public void String_AssetPaths_AndAmbiguousNames()
        {
            Assert.AreEqual("assetPath", ObjectRefResolver.ParseHandle("Assets/Materials/Floor.mat").Kind);
            Assert.AreEqual("Assets/Materials/Floor.mat", ObjectRefResolver.ParseHandle("Assets\\Materials\\Floor.mat").AssetPath);
            Assert.AreEqual("assetPath", ObjectRefResolver.ParseHandle("Packages/com.x/Runtime/A.cs").Kind);
            var ambiguous = ObjectRefResolver.ParseHandle("Player.001");
            Assert.AreEqual("assetPathOrName", ambiguous.Kind, "a dotted name is both a candidate asset path and a name");
            Assert.AreEqual("Player.001", ambiguous.Name);
            Assert.AreEqual("name", ObjectRefResolver.ParseHandle("Main Camera").Kind);
            Assert.IsTrue(ObjectRefResolver.LooksLikeAssetPath("Materials/Stone.mat"));
            Assert.IsFalse(ObjectRefResolver.LooksLikeAssetPath("/Root/Child.x"));
            Assert.IsFalse(ObjectRefResolver.LooksLikeAssetPath("Cube"));
        }

        [Test]
        public void Dictionary_Forms()
        {
            var h = ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { "guid", "abc" }, { "fileId", 4300000L } });
            Assert.AreEqual("guid", h.Kind);
            Assert.AreEqual(4300000L, h.FileId);
            Assert.AreEqual("assetPath", ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { "path", "Assets/x.mat" } }).Kind);
            Assert.AreEqual("instanceId", ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { "instanceID", "77" } }).Kind);
            Assert.AreEqual("hierarchyPath", ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { "hierarchyPath", "/A/B" } }).Kind);
            Assert.IsTrue(ObjectRefResolver.ParseHandle(new Dictionary<string, object>()).IsEmpty);
            Assert.IsTrue(ObjectRefResolver.ParseHandle(null).IsEmpty);
            Assert.IsTrue(ObjectRefResolver.ParseHandle("   ").IsEmpty);
        }

        [Test]
        public void Precedence_GlobalIdWinsInDictionaries()
        {
            var h = ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { "name", "X" }, { "globalId", "GlobalObjectId_V1-1-a-1-0" }, { "instanceId", 5L } });
            Assert.AreEqual("globalId", h.Kind);
        }
    }

    public class ObjectRefResolverLiveTests
    {
        [Test]
        public void ResolveAndDescribe_RoundTrip_OnATemporaryGameObject()
        {
            var parent = new GameObject("McpRefParent");
            var child = new GameObject("McpRefChild");
            child.transform.SetParent(parent.transform);
            child.SetActive(false); // inactive objects must still be reachable by hierarchy path
            try
            {
                var described = ObjectRefResolver.Describe(child);
                Assert.AreEqual("GameObject", described["type"]);
                Assert.AreEqual("/McpRefParent/McpRefChild", described["hierarchyPath"]);
                Assert.IsTrue(described.ContainsKey("instanceId"));
                // The test scene is untitled: a globalId would not resolve, so none is offered.
                var sceneSaved = !string.IsNullOrEmpty(child.scene.path);
                Assert.AreEqual(sceneSaved, described.ContainsKey("globalId"));
                if (!sceneSaved) Assert.IsTrue(described.ContainsKey("note"));

                // by hierarchy path (inactive)
                Assert.AreSame(child, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle("/McpRefParent/McpRefChild"), out _));
                // by instance id (string, as returned)
                Assert.AreSame(child, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(described["instanceId"]), out _));
                // by global id — only meaningful in a saved scene
                if (sceneSaved)
                    Assert.AreSame(child, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(described["globalId"]), out _));
                // by name (active parent)
                Assert.AreSame(parent, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle("McpRefParent"), out _));

                // TryResolve through args: target wins, legacy still works, not-found is structured
                Assert.IsTrue(ObjectRefResolver.TryResolve(new Dictionary<string, object> { { "target", "/McpRefParent" } }, out var byTarget, out _));
                Assert.AreSame(parent, byTarget);
                Assert.IsTrue(ObjectRefResolver.TryResolve(new Dictionary<string, object> { { "name", "McpRefParent" } }, out var byName, out _));
                Assert.AreSame(parent, byName);
                Assert.IsFalse(ObjectRefResolver.TryResolve(new Dictionary<string, object> { { "target", "/Nope/Nothing" } }, out _, out var error));
                Assert.AreEqual(ToolErrorCodes.ObjectNotFound, error["code"]);

                // FindGameObject accepts a component handle and returns its GameObject
                var described2 = ObjectRefResolver.Describe(child.transform);
                Assert.AreEqual("Transform", described2["type"]);
                var go = ToolRegistry.FindGameObject(new Dictionary<string, object> { { "target", described2["instanceId"] } });
                Assert.AreSame(child, go);
            }
            finally
            {
                Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void GlobalId_RoundTrips_ForAssets()
        {
            const string path = "Assets/McpRefResolverTest.mat";
            var material = new Material(Shader.Find("Standard") ?? Shader.Find("Unlit/Color"));
            AssetDatabase.CreateAsset(material, path);
            try
            {
                var asset = AssetDatabase.LoadMainAssetAtPath(path);
                var described = ObjectRefResolver.Describe(asset);
                Assert.AreEqual(path, described["assetPath"]);
                Assert.IsTrue(described.ContainsKey("guid"));
                Assert.IsTrue(described.ContainsKey("globalId"));
                Assert.AreSame(asset, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(described["globalId"]), out _));
                Assert.AreSame(asset, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(path), out _));
                Assert.AreSame(asset, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { "guid", described["guid"] } }), out _));
                // Bare name with an extension resolves as an asset path under Assets/ when it exists
                Assert.AreSame(asset, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle("Assets/McpRefResolverTest.mat"), out _));
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void InMemoryObject_GetsNoNullGlobalId()
        {
            var tex = new Texture2D(4, 4);
            try
            {
                var d = ObjectRefResolver.Describe(tex);
                Assert.IsFalse(d.ContainsKey("globalId"), "a runtime-created object has no resolvable globalId (Unity returns the all-zero id)");
                StringAssert.Contains("instanceId", (string)d["note"]);
                Assert.AreSame(tex, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(d["instanceId"]), out _));
            }
            finally
            {
                Object.DestroyImmediate(tex);
            }
        }

        [Test]
        public void SceneSave_RefusesUntitled_SavesAs_ThenSavesInPlace()
        {
            const string dir = "Assets/__UnityMcpTestsScene";
            const string path = dir + "/Saved.unity";
            UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);
            try
            {
                var untitled = (Dictionary<string, object>)SceneTools.SaveScenes(new Dictionary<string, object>(), "save");
                Assert.AreEqual(ToolErrorCodes.InvalidArgs, untitled["code"], "an untitled scene is not reported as saved");

                var savedAs = (Dictionary<string, object>)SceneTools.SaveScenes(new Dictionary<string, object> { { "scenePath", path } }, "save");
                Assert.AreEqual(path, savedAs["savedAs"]);
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<SceneAsset>(path));

                var again = (Dictionary<string, object>)SceneTools.SaveScenes(new Dictionary<string, object>(), "save");
                CollectionAssert.AreEqual(new object[] { path }, (List<object>)again["saved"]);
            }
            finally
            {
                UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);
                AssetDatabase.DeleteAsset(dir);
            }
        }

        [Test]
        public void SetSelection_AcceptsHandles_AndReportsUnresolvedOnes()
        {
            var go = new GameObject("McpSelectMe");
            var prev = Selection.objects;
            try
            {
                var r = (Dictionary<string, object>)ViewTools.SetSelection(new Dictionary<string, object>
                {
                    { "target", "/McpSelectMe" },
                    { "targets", new List<object> { "/Does/Not/Exist" } }
                });
                Assert.AreEqual(1, r["selected"]);
                Assert.AreSame(go, Selection.activeGameObject);
                CollectionAssert.AreEqual(new object[] { "/Does/Not/Exist" }, (List<object>)r["notFound"]);
            }
            finally
            {
                Selection.objects = prev;
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void PrefabAssetHandle_FileIdIsAStringThatRoundTrips_AndCarriesNoUnsavedSceneNote()
        {
            const string path = "Assets/McpRefResolverTest.prefab";
            var temp = new GameObject("McpRefPrefab");
            try
            {
                PrefabUtility.SaveAsPrefabAsset(temp, path);
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                var described = ObjectRefResolver.Describe(asset);
                Assert.IsInstanceOf<string>(described["fileId"], "64-bit file ids lose precision as JSON numbers in the JS client");
                Assert.IsFalse(described.ContainsKey("note"), "an asset has a working globalId; the unsaved-scene note does not apply");
                var handle = new Dictionary<string, object> { { "guid", described["guid"] }, { "fileId", described["fileId"] } };
                Assert.AreSame(asset, ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(handle), out _));
            }
            finally
            {
                Object.DestroyImmediate(temp);
                AssetDatabase.DeleteAsset(path);
            }
        }
    }
}
