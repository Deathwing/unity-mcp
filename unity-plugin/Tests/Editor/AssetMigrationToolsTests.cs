#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public class AssetMigrationToolsTests
    {
        string folder;
        GameObject target, source, environment;
        string PrefabPath => folder + "/Donor.prefab";

        [SetUp]
        public void SetUp()
        {
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Migration" + Guid.NewGuid().ToString("N")));
        }

        [TearDown]
        public void Clean()
        {
            if (source) Object.DestroyImmediate(source);
            if (target) Object.DestroyImmediate(target);
            if (environment) Object.DestroyImmediate(environment);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
        }
        Map Call(Map args) => (Map)ToolRegistry.Execute("asset_migrate", args);
        Map Args() => D(("target", ToolRegistry.GetObjectId(target)), ("sourceAsset", PrefabPath));
        static Transform Child(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            return go.transform;
        }

        [Test]
        public void PreviewGuardsAndAppliesInPlaceWithSocketColliderAndUndo()
        {
            source = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            var donorMesh = source.GetComponent<MeshFilter>().sharedMesh;
            Child(Child(source.transform, "Hand"), "Grip").localPosition = Vector3.right;
            PrefabUtility.SaveAsPrefabAsset(source, PrefabPath);
            target = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var hand = Child(target.transform, "Hand");
            var prop = Child(target.transform, "Equipment");
            var visual = target.GetComponent<MeshRenderer>();
            var filter = target.GetComponent<MeshFilter>();
            var oldMesh = filter.sharedMesh;
            var lod = target.AddComponent<LODGroup>();
            lod.SetLODs(new[] { new LOD(.1f, new Renderer[] { visual }) });
            var args = Args();
            args["fitCollider"] = ".";
            args["attachments"] = L(D(("targetPath", "Equipment"), ("sourceSocket", "Hand/Grip")));
            var preview = Call(args);
            AssertOk(preview);
            Assert.IsTrue((bool)preview["compatible"], MiniJSON.Serialize(preview));
            Assert.AreSame(oldMesh, filter.sharedMesh);
            Assert.AreSame(target.transform, prop.parent);
            args["action"] = "apply";
            args["dryRun"] = true;
            Assert.AreEqual(false, Call(args)["applied"]);
            Assert.AreSame(oldMesh, filter.sharedMesh);
            args.Remove("dryRun");
            args["expectedPlanHash"] = preview["planHash"];
            var box = target.GetComponent<BoxCollider>();
            box.center = Vector3.forward;
            AssertError(Call(args), "STALE_PLAN");
            Assert.AreSame(oldMesh, filter.sharedMesh);
            args["action"] = "preview";
            args["expectedPlanHash"] = Call(args)["planHash"];
            args["action"] = "apply";
            var result = Call(args);
            AssertOk(result);
            Assert.AreSame(donorMesh, filter.sharedMesh);
            Assert.AreSame(visual, lod.GetLODs()[0].renderers[0]);
            Assert.AreSame(hand, prop.parent);
            Assert.AreEqual(Vector3.right, prop.localPosition);
            Assert.AreEqual(donorMesh.bounds.size, box.size);
            Assert.AreEqual(donorMesh.bounds.center, box.center);
            Undo.PerformUndo();
            Assert.AreSame(oldMesh, filter.sharedMesh);
            Assert.AreSame(target.transform, prop.parent);
            Assert.AreEqual(Vector3.forward, box.center);
        }

        [Test]
        public void BeforeAndAfterEvidenceBecomesOneInlineImage()
        {
            Map Frame(Color32 color)
            {
                var tex = new Texture2D(8, 8, TextureFormat.RGBA32, false);
                try
                {
                    tex.SetPixels32(Enumerable.Repeat(color, 64).ToArray());
                    tex.Apply();
                    return CaptureCore.EncodeResult(tex, null, true, 0);
                }
                finally { Object.DestroyImmediate(tex); }
            }
            var result = new Map();
            AssetMigrationTools.PackCapturePair(result, Frame(Color.red), Frame(Color.blue));
            Assert.AreEqual(16, result["width"]);
            Assert.AreEqual(8, result["height"]);
            Assert.AreEqual("png", result["format"]);
            Assert.AreEqual("base64", result["encoding"]);
            Assert.IsFalse(((Map)result["beforeCapture"]).ContainsKey("image"));
            Assert.IsFalse(((Map)result["afterCapture"]).ContainsKey("image"));
            Assert.IsTrue(result.ContainsKey("visualDifference"));
            var sheet = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                Assert.IsTrue(sheet.LoadImage(Convert.FromBase64String((string)result["image"])));
                var p = sheet.GetPixels32();
                Assert.AreEqual((Color32)Color.red, p[0]);
                Assert.AreEqual((Color32)Color.blue, p[8]);
            }
            finally { Object.DestroyImmediate(sheet); }
        }

        [Test]
        public void PreviewReportsBottomGapAndEquipmentBoundsEnteringAnObstacle()
        {
            const int layer = 29;
            source = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            Child(source.transform, "Socket").localPosition = Vector3.right * 2;
            PrefabUtility.SaveAsPrefabAsset(source, PrefabPath);
            target = GameObject.CreatePrimitive(PrimitiveType.Cube);
            target.transform.position = new Vector3(280, 42, -270);
            var prop = GameObject.CreatePrimitive(PrimitiveType.Cube);
            prop.name = "Prop";
            prop.transform.SetParent(target.transform, false);
            prop.transform.localScale = Vector3.one * .25f;
            environment = new GameObject("Migration environment");
            environment.transform.position = target.transform.position;
            var ground = Child(environment.transform, "Ground");
            ground.gameObject.layer = layer;
            ground.localPosition = Vector3.down * 2.5f;
            ground.gameObject.AddComponent<BoxCollider>().size = new Vector3(10, 1, 10);
            var wall = Child(environment.transform, "Pillar");
            wall.gameObject.layer = layer;
            wall.localPosition = Vector3.right * 2;
            wall.gameObject.AddComponent<BoxCollider>();
            var args = Args();
            args["environmentMask"] = 1 << layer;
            args["attachments"] = L(D(("targetPath", "Prop"), ("sourceSocket", "Socket")));
            var preview = Call(args);
            AssertOk(preview);
            Assert.AreEqual(true, preview["compatible"]);
            var model = ((List<Map>)preview["renderers"]).Single();
            var measured = (Map)model["proposedEnvironment"];
            Assert.AreEqual("above_ground", measured["bottomSupport"]);
            Assert.That((float)measured["bottomGap"], Is.EqualTo(1).Within(.02f));
            var equipment = ((List<Map>)preview["attachments"]).Single();
            CollectionAssert.Contains((string[])equipment["beforeBodyBoundsOverlaps"], ".");
            CollectionAssert.IsEmpty((string[])equipment["proposedBodyBoundsOverlaps"]);
            StringAssert.Contains("Pillar", MiniJSON.Serialize(((Map)equipment["proposedEnvironment"])["boundsOverlaps"]));
            StringAssert.DoesNotContain("Pillar", MiniJSON.Serialize(((Map)equipment["beforeEnvironment"])["boundsOverlaps"]));
            Assert.AreEqual(Vector3.zero, prop.transform.localPosition);
        }

        [Test]
        public void BoneMapRejectsMissingBonesAndRestMismatch()
        {
            Mesh MeshAsset(string name, Matrix4x4 rest)
            {
                var mesh = new Mesh { name = name, vertices = new[] { Vector3.zero, Vector3.up, Vector3.right },
                    triangles = new[] { 0, 1, 2 }, bindposes = new[] { rest },
                    boneWeights = Enumerable.Repeat(new BoneWeight { boneIndex0 = 0, weight0 = 1 }, 3).ToArray() };
                mesh.RecalculateBounds();
                AssetDatabase.CreateAsset(mesh, folder + "/" + name + ".asset");
                return mesh;
            }
            SkinnedMeshRenderer Rig(GameObject go, string boneName, Mesh mesh)
            {
                var bone = Child(go.transform, boneName);
                var renderer = go.AddComponent<SkinnedMeshRenderer>();
                renderer.sharedMesh = mesh;
                renderer.bones = new[] { bone };
                renderer.rootBone = bone;
                renderer.sharedMaterials = new Material[1];
                return renderer;
            }
            target = new GameObject("Character");
            source = new GameObject("New Character");
            var old = Rig(target, "ExistingHand", MeshAsset("Original", Matrix4x4.identity));
            var donor = Rig(source, "NewHand", MeshAsset("Replacement", Matrix4x4.identity));
            PrefabUtility.SaveAsPrefabAsset(source, PrefabPath);
            var args = Args();
            var preview = Call(args);
            Assert.IsFalse((bool)preview["compatible"]);
            args["boneMap"] = D(("NewHand", "ExistingHand"));
            preview = Call(args);
            Assert.IsTrue((bool)preview["compatible"], MiniJSON.Serialize(preview));
            var bone = old.rootBone;
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            AssertOk(Call(args));
            Assert.AreSame(donor.sharedMesh, old.sharedMesh);
            Assert.AreSame(bone, old.bones.Single());
            Assert.AreSame(bone, old.rootBone);
            Undo.PerformUndo();
            donor.sharedMesh = MeshAsset("BadBind", Matrix4x4.Translate(Vector3.up));
            PrefabUtility.SaveAsPrefabAsset(source, PrefabPath);
            args["action"] = "preview";
            var mismatch = Call(args);
            Assert.IsFalse((bool)mismatch["compatible"]);
            StringAssert.Contains("bind pose", MiniJSON.Serialize(mismatch["problems"]));
        }
    }
}
#endif
