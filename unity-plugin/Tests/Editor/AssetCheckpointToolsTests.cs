// AssetCheckpointToolsTests — manage_asset_checkpoint create over scene files:
// it must never deserialize a .unity file (that logs "Do not use
// ReadObjectThreaded on scene objects!"), dryRun included, and it refuses a
// dirty loaded scene instead of silently snapshotting the disk version.
// Tests open their own scenes (the test runner restores the scene setup after the run).

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class AssetCheckpointToolsTests
    {
        private const string Folder = Root + "/Checkpoint";
        private const string ScenePath = Folder + "/Checkpoint.unity";
        private const string MaterialPath = Folder + "/Checkpoint.mat";
        private readonly List<string> _checkpoints = new List<string>();
        private readonly List<string> _errors = new List<string>();

        private void OnLog(string message, string stackTrace, LogType type)
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) _errors.Add(type + ": " + message);
        }

        /// <summary>Engine errors logged since SetUp finished (e.g. "Do not use ReadObjectThreaded on scene objects!").</summary>
        private void AssertNoErrorsLogged() => CollectionAssert.IsEmpty(_errors, string.Join("\n", _errors));

        [SetUp]
        public void SetUp()
        {
            EnsureRoot();
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder(Root, "Checkpoint");
            var shader = Shader.Find("Unlit/Color") ?? Shader.Find("Hidden/InternalErrorShader");
            AssetDatabase.CreateAsset(new Material(shader), MaterialPath);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            new GameObject("CheckpointObject");
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, ScenePath));
            // The scene file is closed again: the plain case is a checkpoint of a scene that is not open.
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            _errors.Clear();
            Application.logMessageReceived += OnLog;
        }

        [TearDown]
        public void TearDown()
        {
            Application.logMessageReceived -= OnLog;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            foreach (var id in _checkpoints)
                Exec("manage_asset_checkpoint", ("action", "delete"), ("checkpoint", id), ("confirm", true));
            _checkpoints.Clear();
            AssetDatabase.DeleteAsset(Root);
        }

        private Dictionary<string, object> Create(bool dryRun = false, params string[] paths)
        {
            var r = Exec("manage_asset_checkpoint", ("action", "create"), ("paths", paths.Cast<object>().ToList()), ("dryRun", dryRun));
            if (!dryRun && !r.ContainsKey("error")) _checkpoints.Add((string)r["checkpoint"]);
            return r;
        }

        [Test]
        public void Create_OverASceneAndAMaterial_LogsNoSceneLoadingErrors()
        {
            var r = Create(false, ScenePath, MaterialPath);
            AssertOk(r);
            var paths = ((List<object>)r["paths"]).Cast<Dictionary<string, object>>().ToList();
            Assert.AreEqual(2, paths.Count);
            Assert.IsTrue(paths.All(p => (bool)p["existed"]));
            AssertNoErrorsLogged();
        }

        [Test]
        public void Create_DryRun_LogsNothingEither()
        {
            var r = Create(true, ScenePath, MaterialPath);
            AssertOk(r);
            Assert.AreEqual(true, r["dryRun"]);
            AssertNoErrorsLogged();
        }

        [Test]
        public void Create_CleanLoadedScene_IsSnapshotted_DirtyOneIsRefused()
        {
            var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            AssertOk(Create(false, ScenePath));

            new GameObject("CheckpointDirty");
            EditorSceneManager.MarkSceneDirty(scene);
            Assert.IsTrue(scene.isDirty);
            var refused = Create(false, ScenePath, MaterialPath);
            AssertError(refused, "INVALID_ARGS");
            StringAssert.Contains("dirty scene", (string)refused["error"]);
            AssertNoErrorsLogged();
        }

        [Test]
        public void Create_PathThatDoesNotExistYet_SnapshotsAsAbsent()
        {
            var r = Create(false, Folder + "/CheckpointFuture.mat");
            AssertOk(r);
            var entry = (Dictionary<string, object>)((List<object>)r["paths"])[0];
            Assert.AreEqual(false, entry["existed"]);
        }

        [Test]
        public void Create_VerifiesAssetAndMetaBytesBeforeSaving()
        {
            string Digest(string path)
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    return System.BitConverter.ToString(sha.ComputeHash(System.IO.File.ReadAllBytes(path))).Replace("-", "").ToLowerInvariant();
            }
            var future = Folder + "/Future.mat";
            var hashes = new Dictionary<string, object> { [MaterialPath] = Digest(MaterialPath),
                [MaterialPath + ".meta"] = Digest(MaterialPath + ".meta"), [future] = null };
            Dictionary<string, object> GuardedCreate() => Exec("manage_asset_checkpoint", ("action", "create"),
                ("paths", new List<object> { MaterialPath, future }), ("expectedCurrentSha256", hashes));
            var saved = GuardedCreate();
            AssertOk(saved);
            _checkpoints.Add((string)saved["checkpoint"]);
            foreach (var key in new[] { MaterialPath, MaterialPath + ".meta", future })
            {
                var previous = hashes[key];
                hashes[key] = "stale";
                var refused = GuardedCreate();
                AssertError(refused, "INVALID_ARGS");
                StringAssert.Contains(key, (string)refused["error"]);
                Assert.IsFalse(refused.ContainsKey("checkpoint"));
                hashes[key] = previous;
            }
            hashes[ScenePath] = null;
            AssertError(GuardedCreate(), "INVALID_ARGS");
        }

        [Test]
        public void LoadAllAssetsOrMain_SceneYieldsOnlyItsSceneAsset()
        {
            var objects = AssetLoadSafety.LoadAllAssetsOrMain(ScenePath);
            Assert.AreEqual(1, objects.Length);
            Assert.IsInstanceOf<SceneAsset>(objects[0]);
            Assert.IsTrue(AssetLoadSafety.IsScenePath(ScenePath));
            Assert.IsFalse(AssetLoadSafety.IsScenePath(MaterialPath));
            Assert.AreEqual(1, AssetLoadSafety.LoadAllAssetsOrMain(MaterialPath).Length);
            Assert.IsEmpty(AssetLoadSafety.LoadAllAssetsOrMain(null));
            AssertNoErrorsLogged();
        }
    }
}

#endif
