#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public class ModelRevisionTests
    {
        string folder;
        GameObject target;
        Mesh revision;
        Map args;
        Map Run() => (Map)ToolRegistry.Execute("model_revision", args);

        [SetUp]
        public void SetUp()
        {
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Revision" + Guid.NewGuid().ToString("N")));
            var bridge = GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                foreach (var side in new[] { "West", "East" })
                {
                    var socket = new GameObject(side).transform;
                    socket.SetParent(bridge.transform, false);
                    socket.localPosition = new Vector3(side == "West" ? -.35f : .35f, .5f, 0);
                }
                var renderer = bridge.GetComponent<MeshRenderer>();
                bridge.AddComponent<LODGroup>().SetLODs(new[] { new LOD(.1f, new Renderer[] { renderer }) });
                var prefab = PrefabUtility.SaveAsPrefabAsset(bridge, folder + "/Original.prefab");
                target = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                target.transform.position = new Vector3(130, 12, 150);
                target.transform.localScale = new Vector3(8, 1, 2);
                PrefabUtility.RecordPrefabInstancePropertyModifications(target.transform);
                var filter = bridge.GetComponent<MeshFilter>();
                revision = Object.Instantiate(filter.sharedMesh);
                revision.name = "Revised deck";
                AssetDatabase.CreateAsset(revision, folder + "/Deck.asset");
                filter.sharedMesh = revision;
                var staged = folder + "/Staged.prefab";
                PrefabUtility.SaveAsPrefabAsset(bridge, staged);
                args = D(("target", ToolRegistry.GetObjectId(target)), ("sourceAsset", staged),
                    ("socketMap", D(("West", "West"), ("East", "East"))),
                    ("walk", D(("from", "West"), ("to", "East"))));
            }
            finally { Object.DestroyImmediate(bridge); }
        }

        [TearDown]
        public void Clean()
        {
            if (target) Object.DestroyImmediate(target);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
        }

        [Test]
        public void WalkAndReviewKeepSceneBindingsThroughApplyAndUndo()
        {
            var filter = target.GetComponent<MeshFilter>();
            var original = filter.sharedMesh;
            var renderer = target.GetComponent<MeshRenderer>();
            var material = renderer.sharedMaterial;
            var collider = target.GetComponent<BoxCollider>();
            var preview = Run();
            AssertOk(preview);
            Assert.AreEqual(true, preview["compatible"], MiniJSON.Serialize(preview));
            Assert.Greater((int)((Map)preview["walk"])["samples"], 2);
            Assert.AreSame(original, filter.sharedMesh);
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            collider.size = new Vector3(1, 1, 2);
            AssertError(Run(), "STALE_PLAN");
            Assert.AreSame(original, filter.sharedMesh);
            args["dryRun"] = true;
            var reviewed = Run();
            Assert.AreEqual(false, reviewed["applied"]);
            args["expectedPlanHash"] = reviewed["planHash"];
            args.Remove("dryRun");
            var result = Run();
            AssertOk(result);
            Assert.AreEqual(true, result["applied"]);
            Assert.AreSame(revision, filter.sharedMesh);
            Assert.AreSame(renderer, target.GetComponent<LODGroup>().GetLODs()[0].renderers[0]);
            Assert.AreSame(material, renderer.sharedMaterial);
            Assert.AreSame(collider, target.GetComponent<BoxCollider>());
            Assert.AreEqual(new Vector3(8, 1, 2), target.transform.localScale);
            Assert.IsTrue(PrefabUtility.IsPartOfPrefabInstance(target));
            Undo.PerformUndo();
            Assert.AreSame(original, filter.sharedMesh);
            args.Remove("action");
            Assert.AreEqual(true, Run()["compatible"]);
        }

        [Test]
        public void RejectsMissingAndShiftedSocketsAndMissingSupport()
        {
            args["socketMap"] = D(("Gone", "West"), ("East", "East"));
            var missing = Run();
            Assert.AreEqual(false, missing["compatible"]);
            Assert.IsFalse(missing.ContainsKey("planHash"));
            StringAssert.Contains("Missing or ambiguous socket", MiniJSON.Serialize(missing));
            args["socketMap"] = D(("West", "West"), ("East", "East"));
            target.transform.Find("West").localPosition += Vector3.right * .01f;
            StringAssert.Contains("socket drift", MiniJSON.Serialize(Run()));
            args["maxSocketDrift"] = .1;
            target.GetComponent<BoxCollider>().enabled = false;
            StringAssert.Contains("missing solid target support", MiniJSON.Serialize(Run()));
            args["action"] = "apply";
            AssertError(Run(), "INCOMPATIBLE_MODEL");
            Assert.AreNotSame(revision, target.GetComponent<MeshFilter>().sharedMesh);
        }

        [Test]
        public void MovedRendererRequiresApprovalAndRotationCanFailDespiteIdenticalBounds()
        {
            args.Remove("walk");
            args.Remove("socketMap");
            GameObject AddRail(Transform parent, string group)
            {
                var holder = new GameObject(group).transform;
                holder.SetParent(parent, false);
                var rail = GameObject.CreatePrimitive(PrimitiveType.Cube);
                rail.name = "Rail";
                rail.transform.SetParent(holder, false);
                return rail;
            }
            var rail = AddRail(target.transform, "Visual");
            var original = rail.GetComponent<MeshFilter>().sharedMesh;
            var export = new GameObject("Export");
            try
            {
                var incoming = AddRail(export.transform, "Revised");
                incoming.GetComponent<MeshFilter>().sharedMesh = revision;
                incoming.transform.localRotation = Quaternion.Euler(0, 180, 0);
                args["sourceAsset"] = folder + "/New.prefab";
                PrefabUtility.SaveAsPrefabAsset(export, (string)args["sourceAsset"]);
            }
            finally { Object.DestroyImmediate(export); }
            var unmapped = Run();
            AssertOk(unmapped);
            Assert.IsFalse(unmapped.ContainsKey("planHash"));
            var suggestion = (Map)unmapped["suggestedRendererMap"];
            Assert.AreEqual("Visual/Rail", suggestion["Revised/Rail"]);
            args["rendererMap"] = suggestion;
            args["maxSizeDelta"] = .001;
            args["maxPivotDrift"] = .001;
            var preview = Run();
            Assert.AreEqual(true, preview["compatible"], MiniJSON.Serialize(preview));
            var row = ((List<Map>)preview["renderers"])[0];
            Assert.AreEqual(Mathf.Sqrt(68), (float)row["placementDrift"], .001f);
            args["maxPlacementDrift"] = .1;
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            AssertError(Run(), "INCOMPATIBLE_MODEL");
            Assert.AreSame(original, rail.GetComponent<MeshFilter>().sharedMesh);
            args.Remove("action");
            args.Remove("rendererMap");
            AddRail(target.transform, "Duplicate");
            var ambiguous = Run();
            AssertOk(ambiguous);
            Assert.IsFalse(ambiguous.ContainsKey("suggestedRendererMap"));
            Assert.IsFalse(ambiguous.ContainsKey("planHash"));
        }

        [Test]
        public void SocketOrientationIsRootRelativeAndLimitIsPartOfApproval()
        {
            args.Remove("walk");
            target.transform.rotation = Quaternion.Euler(0, 80, 0);
            target.transform.Find("West").localRotation = Quaternion.Euler(0, 20, 0);
            args["maxSocketAngle"] = 21;
            var preview = Run();
            Assert.AreEqual(true, preview["compatible"], MiniJSON.Serialize(preview));
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            args["maxSocketAngle"] = 22;
            AssertError(Run(), "STALE_PLAN");
            args["maxSocketAngle"] = 19;
            AssertError(Run(), "INCOMPATIBLE_MODEL");
            args["maxSocketAngle"] = 181;
            AssertError(Run(), "INVALID_ARGS");
            args.Remove("socketMap");
            args["maxSocketAngle"] = 0;
            AssertError(Run(), "INVALID_ARGS");
        }

        [Test]
        public void WarnsOnRetainedVisualCollisionAndRejectsMovedChildCollider()
        {
            args.Remove("walk");
            var collider = target.AddComponent<MeshCollider>();
            collider.sharedMesh = target.GetComponent<MeshFilter>().sharedMesh;
            var child = new GameObject("Collision");
            child.transform.SetParent(target.transform, false);
            child.AddComponent<BoxCollider>();
            var preview = Run();
            AssertOk(preview);
            var row = ((List<Map>)preview["renderers"])[0];
            CollectionAssert.Contains((string[])row["retainedOldMeshColliderIds"], ToolRegistry.GetObjectId(collider));
            StringAssert.Contains("MeshCollider keeps", MiniJSON.Serialize(preview["warnings"]));
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            child.transform.localPosition = Vector3.left;
            AssertError(Run(), "STALE_PLAN");
            Assert.AreNotSame(revision, collider.sharedMesh);
        }

        [Test]
        public void RejectsVisualAndPhysicalObstructionsIndependently()
        {
            var blocker = target.AddComponent<BoxCollider>();
            blocker.center = Vector3.up;
            StringAssert.Contains("insufficient collision clearance", MiniJSON.Serialize(Run()));
            blocker.enabled = false;
            revision.bounds = new Bounds(Vector3.up * .25f, new Vector3(1, 1.5f, 1));
            args["maxSizeDelta"] = .1;
            args["maxPivotDrift"] = .1;
            var result = Run();
            Assert.AreEqual(false, result["compatible"]);
            string issues = MiniJSON.Serialize(result["problems"]);
            StringAssert.Contains("maxSizeDelta", issues);
            StringAssert.Contains("maxPivotDrift", issues);
            StringAssert.Contains("mesh bounds intersect", issues);
        }

        [Test]
        public void ImportedObjCanBeReviewedAndCannotBeReusedAsItsOwnBaseline()
        {
            var path = folder + "/Deck.obj";
            File.WriteAllText(path, "o Deck\nv 0 0 0\nv 1 0 0\nv 0 0 1\nvn 0 1 0\nf 1//1 3//1 2//1\n");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            args.Remove("walk");
            args.Remove("socketMap");
            args["sourceAsset"] = path;
            var preview = Run();
            AssertOk(preview);
            Assert.AreEqual(true, preview["compatible"], MiniJSON.Serialize(preview));
            args["expectedPlanHash"] = preview["planHash"];
            args["action"] = "apply";
            AssertOk(Run());
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(target.GetComponent<MeshFilter>().sharedMesh));
            args.Remove("action");
            StringAssert.Contains("fresh asset path", MiniJSON.Serialize(Run()));
            Undo.PerformUndo();
        }
    }
}
#endif
