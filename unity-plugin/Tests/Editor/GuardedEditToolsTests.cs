#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class GuardedEditToolsTests
    {
        private GameObject _object;

        [SetUp]
        public void CreateObject() => _object = new GameObject("Guarded Edit Fixture");

        [TearDown]
        public void DestroyObject() => Object.DestroyImmediate(_object);

        [Test]
        public void StaleSecondPropertyRefusesTheEntireEdit()
        {
            var result = Edit(SceneTarget(), false,
                Change("m_LocalPosition", Vec(0, 0, 0), Vec(1, 2, 3)),
                Change("m_LocalScale", Vec(2, 2, 2), Vec(3, 3, 3)));
            Assert.That(result["code"], Is.EqualTo("STALE_EDIT"));
            var conflicts = (List<object>)result["conflicts"];
            Assert.That(((Map)conflicts[0])["path"], Is.EqualTo("m_LocalScale"));
            Assert.That(_object.transform.localPosition, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void ScenePreviewReportsDiffAndActualEditCanBeUndone()
        {
            var target = SceneTarget();
            var initial = Inspect(target, "m_LocalPosition");
            var change = Change("m_LocalPosition", ((Map)initial["values"])["m_LocalPosition"], Vec(2, 3, 4));
            var plan = Edit(target, true, change);
            Assert.That(plan["applied"], Is.False);
            Assert.That(plan["rollback"], Is.EqualTo("none"));
            Assert.That(((Map)((List<Map>)plan["diff"])[0]["after"])["z"], Is.EqualTo(4));
            Assert.That(_object.transform.localPosition, Is.EqualTo(Vector3.zero));

            var result = Edit(target, false, change);
            Assert.That(result["applied"], Is.True);
            Assert.That(result["rollback"], Is.EqualTo("undo"));
            Assert.That(_object.transform.localPosition, Is.EqualTo(new Vector3(2, 3, 4)));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.That(_object.transform.localPosition, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void EditRefusesMismatchedTargetIdentity()
        {
            var args = new Map
            {
                ["target"] = SceneTarget(),
                ["expectedTargetId"] = "previous-target",
                ["edits"] = new List<object> { Change("m_LocalPosition", Vec(0, 0, 0), Vec(1, 2, 3)) }
            };
            var result = Run(args);
            Assert.That(result["code"], Is.EqualTo("STALE_EDIT"));
            Assert.That(_object.transform.localPosition, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void InvalidProposedValueLeavesAllScenePropertiesUntouched()
        {
            var result = Edit(SceneTarget(), false,
                Change("m_LocalPosition", Vec(0, 0, 0), Vec(1, 2, 3)),
                Change("m_LocalScale", Vec(1, 1, 1), new Map { ["x"] = "not a number" }));
            Assert.That(result["code"], Is.EqualTo("INVALID_ARGS"));
            Assert.That(_object.transform.localPosition, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void PrefabPreviewLeavesAssetUnchangedAndSaveProducesRecoveryCheckpoint()
        {
            var path = "Assets/GuardedEdit-" + Guid.NewGuid().ToString("N") + ".prefab";
            string checkpoint = null;
            try
            {
                var child = new GameObject("Child");
                child.transform.SetParent(_object.transform, false);
                Assert.That(PrefabUtility.SaveAsPrefabAsset(_object, path), Is.Not.Null);
                var target = new Map
                {
                    ["prefabPath"] = path, ["childIndices"] = new List<object> { 0 }, ["componentType"] = "UnityEngine.Transform"
                };
                var old = Inspect(target, "m_LocalPosition");
                var edit = Change("m_LocalPosition", Vec(0, 0, 0), Vec(1, 2, 3));
                var plan = Edit(target, true, edit);
                Assert.That(plan["applied"], Is.False);
                Assert.That(plan.ContainsKey("checkpoint"), Is.False);
                Assert.That(Inspect(target, "m_LocalPosition")["prefabSha256"], Is.EqualTo(old["prefabSha256"]));

                var result = Edit(target, false, edit);
                Assert.That(result.ContainsKey("checkpoint"), Is.True, MiniJSON.Serialize(result));
                checkpoint = (string)result["checkpoint"];
                Assert.That(result["rollback"], Is.EqualTo("checkpoint"));
                Assert.That(result["prefabSha256"], Is.Not.EqualTo(old["prefabSha256"]));
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(path).transform.GetChild(0).localPosition,
                    Is.EqualTo(new Vector3(1, 2, 3)));
                Assert.That(child.transform.localPosition, Is.EqualTo(Vector3.zero));

                var stale = Run(new Map
                {
                    ["target"] = target, ["expectedPrefabSha256"] = old["prefabSha256"], ["edits"] = new List<object> { edit }
                });
                Assert.That(stale["code"], Is.EqualTo("STALE_EDIT"));

                var recovery = (Map)((Map)result["recovery"])["params"];
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                EditorUtility.SetDirty(prefab);
                try
                {
                    var dirty = (Map)AssetCheckpointTools.Run(recovery);
                    Assert.That((string)dirty["error"], Does.Contain("dirty target assets"));
                }
                finally { EditorUtility.ClearDirty(prefab); }

                var meta = path + ".meta";
                var originalMeta = File.ReadAllBytes(meta);
                try
                {
                    File.AppendAllText(meta, "\n# Metadata edited after the guarded write\n");
                    var changed = (Map)AssetCheckpointTools.Run(recovery);
                    Assert.That((string)changed["error"], Does.Contain("Asset changed since inspection: " + meta));
                }
                finally { File.WriteAllBytes(meta, originalMeta); }

                var restore = (Map)AssetCheckpointTools.Run(recovery);
                Assert.That(restore.ContainsKey("error"), Is.False, MiniJSON.Serialize(restore));
                Assert.That(Inspect(target, "m_LocalPosition")["prefabSha256"], Is.EqualTo(old["prefabSha256"]));
            }
            finally
            {
                if (checkpoint != null)
                    AssetCheckpointTools.Run(new Map { ["action"] = "delete", ["checkpoint"] = checkpoint, ["confirm"] = true });
                AssetDatabase.DeleteAsset(path);
            }
        }

        private Map SceneTarget() => new Map
        {
            ["instanceId"] = ToolRegistry.GetObjectId(_object), ["componentType"] = "UnityEngine.Transform"
        };

        private static Map Inspect(Map target, string path) =>
            Run(new Map { ["action"] = "inspect", ["target"] = target, ["paths"] = new List<object> { path } });

        private static Map Edit(Map target, bool dryRun, params object[] edits) =>
            Run(new Map { ["target"] = target, ["edits"] = new List<object>(edits), ["dryRun"] = dryRun });

        private static Map Run(Map args) => (Map)GuardedEditTools.Run(args);

        private static Map Change(string path, object expected, object value) => new Map
        {
            ["path"] = path, ["expected"] = expected, ["value"] = value
        };

        private static Map Vec(int x, int y, int z) => new Map { ["x"] = x, ["y"] = y, ["z"] = z };
    }
}
#endif
