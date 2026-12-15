using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    // A test run must never reach the Test Framework with a dirty scene: it would open the modal save prompt.
    [Category("WritesProjectAssets")]
    public class UnsavedScenesTests
    {
        private string Folder;
        private string PathA => Folder + "/A.unity";
        private string PathB => Folder + "/B.unity";
        private string PrefabPath => Folder + "/P.prefab";

        private string _note;
        private string _policy;
        private SerializationMode _serialization;
        private double _enteredEditModeAt;
        private static readonly FieldInfo EnteredEditModeAt = typeof(UnsavedScenes).GetField(
            "s_EnteredEditModeAt", BindingFlags.Static | BindingFlags.NonPublic);

        [SetUp]
        public void SetUp()
        {
            _serialization = EditorSettings.serializationMode;
            EditorSettings.serializationMode = SerializationMode.ForceText;
            _enteredEditModeAt = (double)EnteredEditModeAt.GetValue(null);
            EnteredEditModeAt.SetValue(null, double.NegativeInfinity);
            Folder = "Assets/__UnityMcpTestsScenes_" + System.Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
            _note = null;
            _policy = ModalPolicy.SaveChanges;
            ModalPolicy.Apply(ModalPolicy.Ask, null);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("saved");
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, PathA));
        }

        [TearDown]
        public void TearDown()
        {
            EditorSettings.serializationMode = _serialization;
            EnteredEditModeAt.SetValue(null, _enteredEditModeAt);
            ModalPolicy.Apply(_policy, null);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null)
            {
                stage.ClearDirtiness();
                StageUtility.GoToMainStage();
            }

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
        }

        private Dictionary<string, object> Resolve(params (string key, object value)[] args)
        {
            var task = UnsavedScenes.ResolveForTestRun(args.ToDictionary(a => a.key, a => a.value), text => _note = text);
            Assert.IsTrue(task.IsCompleted, "only waits right after play mode");
            return task.Result;
        }

        private static void ChangeActiveScene(string objectName = "unsaved")
        {
            new GameObject(objectName);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
        }

        private static List<string> Roots(string path) =>
            SceneManager.GetSceneByPath(path).GetRootGameObjects().Select(g => g.name).ToList();

        private static void AssertRefused(Dictionary<string, object> result, params string[] scenes)
        {
            Assert.IsNotNull(result);
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, result["code"]);
            CollectionAssert.AreEquivalent(scenes, (List<object>)result["dirtyScenes"]);
        }

        [Test]
        public void CleanScenes_NeedNothing()
        {
            Assert.IsNull(Resolve());
            Assert.IsNull(_note);
        }

        [Test]
        public void StaleDirtyFlag_IsClearedFromDisk_AndLeavesNoCopyBehind()
        {
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            Assert.IsNull(Resolve());

            Assert.AreEqual(PathA, SceneManager.GetActiveScene().path);
            Assert.IsFalse(SceneManager.GetActiveScene().isDirty);
            CollectionAssert.AreEqual(new[] { "saved" }, Roots(PathA));
            StringAssert.Contains(PathA, _note);
            Assert.IsEmpty(Directory.GetFiles("Temp/UnityMCP", "scene-compare-*"));
        }

        [Test]
        public void StaleDirtyFlag_IsRecognisedWhenTheFileHasWindowsLineEndings()
        {
            var text = File.ReadAllText(PathA).Replace("\r\n", "\n").Replace("\n", "\r\n");
            File.WriteAllText(PathA, text);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());

            Assert.IsTrue(UnsavedScenes.MatchesFile(SceneManager.GetActiveScene()));
        }

        [Test]
        public void BinaryComparison_PreservesCarriageReturnBytes()
        {
            var left = Path.Combine(Folder, "left.bytes");
            var right = Path.Combine(Folder, "right.bytes");
            File.WriteAllBytes(left, new byte[] { 0, 0, 0, 0, 0, 0, 13, 10, 65 });
            File.WriteAllBytes(right, new byte[] { 0, 0, 0, 0, 0, 0, 10, 65 });
            Assert.IsFalse(UnsavedScenes.SameContent(left, right));
        }

        [Test]
        public void EditedBinaryTransform_IsRefusedAndPreserved()
        {
            EditorSettings.serializationMode = SerializationMode.ForceBinary;
            var scene = SceneManager.GetActiveScene();
            var transform = scene.GetRootGameObjects().Single().transform;
            var saved = System.BitConverter.ToSingle(System.BitConverter.GetBytes(0x3f80000d), 0);
            var changed = System.BitConverter.ToSingle(System.BitConverter.GetBytes(0x3f800d00), 0);
            transform.localPosition = new Vector3(saved, 0, 0);
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, PathB));
            if (File.ReadAllBytes(PathB)[0] == '%')
                Assert.Ignore("This Editor writes text scenes in ForceBinary mode.");

            transform.localPosition = new Vector3(changed, 0, 0);
            EditorSceneManager.MarkSceneDirty(scene);
            AssertRefused(Resolve(), PathB);
            Assert.AreEqual(changed, transform.localPosition.x);
            Assert.IsTrue(scene.isDirty);
        }

        [Test]
        public void StaleFlag_WithCleanUntitledAdditiveScene_PreservesBothScenes()
        {
            var named = SceneManager.GetActiveScene();
            var untitled = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            Assert.IsFalse(untitled.isDirty);
            EditorSceneManager.MarkSceneDirty(named);
            AssertRefused(Resolve(), PathA);
            Assert.IsTrue(named.isLoaded);
            Assert.IsTrue(untitled.isLoaded);
            Assert.AreEqual(2, SceneManager.sceneCount);
        }

        [Test]
        public void OwnershipRefusalAtEntry_PreservesChanges()
        {
            ChangeActiveScene();
            var refusal = ToolError.InvalidArgs("Ownership changed");
            var task = UnsavedScenes.ResolveForTestRun(
                new Dictionary<string, object> { { "discardSceneChanges", true } }, text => Assert.Fail(text), () => refusal);
            Assert.IsTrue(task.IsCompleted);
            Assert.AreSame(refusal, task.Result);
            CollectionAssert.Contains(Roots(PathA), "unsaved");
        }

        [UnityTest]
        public IEnumerator OwnershipLostDuringRestore_PreservesChanges()
        {
            ChangeActiveScene();
            var refusal = ToolError.InvalidArgs("Ownership changed");
            var calls = 0;
            EnteredEditModeAt.SetValue(null, EditorApplication.timeSinceStartup);
            var task = UnsavedScenes.ResolveForTestRun(
                new Dictionary<string, object> { { "discardSceneChanges", true } }, text => Assert.Fail(text),
                () => ++calls == 1 ? null : refusal);
            Assert.IsFalse(task.IsCompleted);
            while (!task.IsCompleted)
                yield return null;
            Assert.AreSame(refusal, task.Result);
            CollectionAssert.Contains(Roots(PathA), "unsaved");
        }

        [UnityTest]
        public IEnumerator DialogPolicyChangedDuringRestore_UsesCurrentPolicy()
        {
            ChangeActiveScene();
            ModalPolicy.Apply(ModalPolicy.Discard, null);
            EnteredEditModeAt.SetValue(null, EditorApplication.timeSinceStartup);
            var task = UnsavedScenes.ResolveForTestRun(new Dictionary<string, object>(), text => Assert.Fail(text));
            Assert.IsFalse(task.IsCompleted);
            ModalPolicy.Apply(ModalPolicy.Ask, null);
            EnteredEditModeAt.SetValue(null, double.NegativeInfinity);
            while (!task.IsCompleted)
                yield return null;
            AssertRefused(task.Result, PathA);
            CollectionAssert.Contains(Roots(PathA), "unsaved");
        }

        [Test]
        public void RealChanges_AreRefused_AndKept()
        {
            ChangeActiveScene();

            AssertRefused(Resolve(), PathA);

            Assert.IsTrue(SceneManager.GetActiveScene().isDirty);
            CollectionAssert.AreEquivalent(new[] { "saved", "unsaved" }, Roots(PathA));
            Assert.IsNull(_note);
        }

        [Test]
        public void RealChanges_AreSavedOrDiscardedOnlyWhenAsked()
        {
            ChangeActiveScene("dropped");
            Assert.IsNull(Resolve(("discardSceneChanges", true)));
            CollectionAssert.AreEqual(new[] { "saved" }, Roots(PathA));
            Assert.IsFalse(SceneManager.GetActiveScene().isDirty);
            StringAssert.Contains("discarded", _note);

            ChangeActiveScene("kept");
            Assert.IsNull(Resolve(("saveScenes", true)));
            StringAssert.Contains("m_Name: kept", File.ReadAllText(PathA));
            Assert.IsFalse(SceneManager.GetActiveScene().isDirty);
            StringAssert.Contains("saved", _note);
        }

        [Test]
        public void SaveAndDiscardTogether_AreRefused()
        {
            ChangeActiveScene();

            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Resolve(("saveScenes", true), ("discardSceneChanges", true))["code"]);
            Assert.IsTrue(SceneManager.GetActiveScene().isDirty);
        }

        [Test]
        public void UntitledScene_IsRefused_AndOnlyDiscardDropsIt()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            ChangeActiveScene();

            AssertRefused(Resolve(), "Untitled (never saved)");
            AssertRefused(Resolve(("saveScenes", true)), "Untitled (never saved)");

            Assert.IsNull(Resolve(("discardSceneChanges", true)));
            Assert.AreEqual(0, SceneManager.GetActiveScene().rootCount);
            Assert.IsEmpty(UnsavedScenes.Dirty());
        }

        [Test]
        public void DialogPolicy_StillAnswersForTheCaller()
        {
            ChangeActiveScene("dropped");
            ModalPolicy.Apply(ModalPolicy.Discard, null);
            Assert.IsNull(Resolve());
            CollectionAssert.AreEqual(new[] { "saved" }, Roots(PathA));

            ChangeActiveScene("kept");
            ModalPolicy.Apply(ModalPolicy.Save, null);
            Assert.IsNull(Resolve());
            StringAssert.Contains("m_Name: kept", File.ReadAllText(PathA));

            ChangeActiveScene("explicit");
            Assert.IsNull(Resolve(("discardSceneChanges", true)), "an argument wins over the policy");
            CollectionAssert.DoesNotContain(Roots(PathA), "explicit");
        }

        private void OpenChangedPrefab()
        {
            var root = new GameObject("P");
            PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
            Object.DestroyImmediate(root);
            EditorSceneManager.OpenScene(PathA);
            var stage = PrefabStageUtility.OpenPrefab(PrefabPath);
            new GameObject("child").transform.SetParent(stage.prefabContentsRoot.transform);
            EditorSceneManager.MarkSceneDirty(stage.scene);
            Assert.IsTrue(stage.scene.isDirty);
        }

        [Test]
        public void PrefabModeChanges_AreRefused_ThenSavedWhenAsked()
        {
            OpenChangedPrefab();

            AssertRefused(Resolve(), PrefabPath + " (Prefab Mode)");
            Assert.IsNotNull(PrefabStageUtility.GetCurrentPrefabStage());

            Assert.IsNull(Resolve(("saveScenes", true)));
            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            Assert.AreEqual(1, AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).transform.childCount);
        }

        [Test]
        public void PrefabModeChanges_AreDroppedWhenAsked()
        {
            OpenChangedPrefab();

            Assert.IsNull(Resolve(("discardSceneChanges", true)));

            Assert.IsNull(PrefabStageUtility.GetCurrentPrefabStage());
            Assert.AreEqual(0, AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath).transform.childCount);
        }

        [Test]
        public void SeveralScenes_KeepTheirSetup()
        {
            var second = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            Assert.IsTrue(EditorSceneManager.SaveScene(second, PathB));
            SceneManager.SetActiveScene(second);
            EditorSceneManager.MarkSceneDirty(SceneManager.GetSceneByPath(PathA));

            Assert.IsNull(Resolve(), "only a stale flag");
            Assert.AreEqual(2, SceneManager.sceneCount);
            Assert.AreEqual(PathB, SceneManager.GetActiveScene().path);
            Assert.IsEmpty(UnsavedScenes.Dirty());

            ChangeActiveScene();
            EditorSceneManager.MarkSceneDirty(SceneManager.GetSceneByPath(PathA));
            AssertRefused(Resolve(), PathA, PathB);
        }
    }
}
