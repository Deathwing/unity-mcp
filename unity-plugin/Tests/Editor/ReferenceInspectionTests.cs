#if UNITY_EDITOR
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class ReferenceInspectionTests
    {
        private const string Target = Root + "/Used.mat";
        private const string OwnerPrefab = Root + "/Owner.prefab";
        private const string Variant = Root + "/Variant.prefab";
        private const string OwnerScene = Root + "/Owner.unity";

        [SetUp]
        public void SetUp()
        {
            EnsureRoot();
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            AssetDatabase.CreateAsset(material, Target);
            var root = new GameObject("Owner");
            try
            {
                var child = new GameObject("Nested");
                child.transform.SetParent(root.transform, false);
                child.AddComponent<MeshRenderer>().sharedMaterials = new[] { material, material };
                PrefabUtility.SaveAsPrefabAsset(root, OwnerPrefab);
            }
            finally { Object.DestroyImmediate(root); }
        }

        [TearDown]
        public void TearDown() => AssetDatabase.DeleteAsset(Root);

        private static Task<object> Run(params (string key, object value)[] args)
        {
            var data = D(args);
            data["path"] = Target;
            data["timeoutMs"] = 30000;
            return (Task<object>)ToolRegistry.Execute("inspect_references", data);
        }

        private static Dictionary<string, object> Result(Task<object> task)
        {
            var result = (Dictionary<string, object>)task.GetAwaiter().GetResult();
            AssertOk(result);
            return result;
        }

        [UnityTest]
        public IEnumerator NestedPrefabArraysIncludeVariantAndStableObjectIdentity()
        {
            var source = AssetDatabase.LoadAssetAtPath<GameObject>(OwnerPrefab);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(source);
            try { PrefabUtility.SaveAsPrefabAsset(instance, Variant); }
            finally { Object.DestroyImmediate(instance); }
            var task = Run(("scope", Root));
            while (!task.IsCompleted) yield return null;
            var result = Result(task);
            var edges = (List<Dictionary<string, object>>)result["edges"];
            foreach (var ownerPath in new[] { OwnerPrefab, Variant })
            {
                var fields = edges.Where(e => Equals(e["ownerPath"], ownerPath) && Equals(e["objectType"], "UnityEngine.MeshRenderer")).ToList();
                CollectionAssert.IsSubsetOf(new[] { "m_Materials.Array.data[0]", "m_Materials.Array.data[1]" }, fields.Select(e => e["propertyPath"]).ToArray());
                StringAssert.EndsWith("/Nested", (string)fields[0]["hierarchyPath"]);
                Assert.IsTrue(fields[0].ContainsKey("globalObjectId"));
                Assert.IsTrue(((Dictionary<string, object>)fields[0]["target"]).ContainsKey("fileId"));
            }
            var bounded = Run(("owners", new[] { OwnerPrefab }), ("maxResults", 1));
            while (!bounded.IsCompleted) yield return null;
            var partial = Result(bounded);
            Assert.AreEqual(false, partial["complete"]);
            Assert.AreEqual("maxResults", partial["stopReason"]);
            Assert.AreEqual(1, ((List<Dictionary<string, object>>)partial["edges"]).Count);
        }

        [UnityTest]
        public IEnumerator DiscoveryInspectsNewReferencesInDirtySavedScene()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, OwnerScene));
                var renderer = new GameObject("Unsaved material owner").AddComponent<MeshRenderer>();
                renderer.sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(Target);
                EditorSceneManager.MarkSceneDirty(scene);
                CollectionAssert.DoesNotContain(AssetDatabase.GetDependencies(OwnerScene, true), Target);
                var task = Run(("scope", Root));
                while (!task.IsCompleted) yield return null;
                var result = Result(task);
                Assert.AreEqual(false, result["complete"]);
                Assert.IsTrue(((List<Dictionary<string, object>>)result["edges"]).Any(e =>
                    Equals(e["ownerPath"], OwnerScene) && Equals(e["propertyPath"], "m_Materials.Array.data[0]")));
                Assert.IsTrue(((List<Dictionary<string, object>>)result["unresolvedOwners"]).Any(g =>
                    Equals(g["ownerPath"], OwnerScene) && Equals(g["reason"], "inspectedUnsavedScene")));
                Assert.IsTrue(scene.isDirty);
            }
            finally { EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single); }
        }

        [UnityTest]
        public IEnumerator SceneCoverageDistinguishesClosedAndInspectedAndRestoresSetup()
        {
            var active = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.IsTrue(EditorSceneManager.SaveScene(active, Root + "/Active.unity"));
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(OwnerPrefab), scene);
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, OwnerScene));
            }
            finally
            {
                EditorSceneManager.CloseScene(scene, true);
                SceneManager.SetActiveScene(active);
            }
            var closed = Run(("owners", new[] { OwnerScene }));
            while (!closed.IsCompleted) yield return null;
            var skipped = Result(closed);
            Assert.AreEqual(false, skipped["complete"]);
            Assert.AreEqual("sceneNotLoaded", ((List<Dictionary<string, object>>)skipped["unresolvedOwners"])[0]["reason"]);
            var task = Run(("owners", new[] { OwnerScene }), ("openClosedScenes", true));
            while (!task.IsCompleted) yield return null;
            var result = Result(task);
            Assert.IsTrue(((List<Dictionary<string, object>>)result["edges"]).Any(e =>
                Equals(e["ownerPath"], OwnerScene) && Equals(e["propertyPath"], "m_Materials.Array.data[0]")));
            Assert.IsFalse(SceneManager.GetSceneByPath(OwnerScene).isLoaded);
            Assert.AreEqual(active, SceneManager.GetActiveScene());

            var untitled = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.MarkSceneDirty(untitled);
            var blocked = Run(("owners", new[] { OwnerScene }), ("openClosedScenes", true));
            while (!blocked.IsCompleted) yield return null;
            var partial = Result(blocked);
            Assert.AreEqual(false, partial["complete"]);
            Assert.AreEqual("untitledSceneLoaded", ((List<Dictionary<string, object>>)partial["unresolvedOwners"])[0]["reason"]);
            Assert.IsFalse(SceneManager.GetSceneByPath(OwnerScene).isLoaded);
            Assert.AreEqual(untitled, SceneManager.GetActiveScene());
            Assert.IsTrue(untitled.isDirty);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }
    }
}
#endif
