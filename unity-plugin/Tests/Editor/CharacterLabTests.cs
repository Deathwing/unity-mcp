#if UNITY_EDITOR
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
    public class CharacterLabTests
    {
        GameObject root;
        Transform middle, tip;
        [SetUp] public void SetUp()
        {
            root = new GameObject("Arm");
            middle = new GameObject("Elbow").transform;
            middle.SetParent(root.transform, false);
            middle.localPosition = Vector3.right;
            tip = new GameObject("Hand").transform;
            tip.SetParent(middle, false);
            tip.localPosition = Vector3.right;
        }
        [TearDown] public void Clean() => Object.DestroyImmediate(root);
        static Map Call(Map args) => (Map)ToolRegistry.Execute("character_lab",args);

        [Test] public void SolveReachableChainThenUndoAppliedPose()
        {
            var args = D(("action","solve_ik"),("instanceId",ToolRegistry.GetObjectId(root)),("upper",""),("middle","Elbow"),
                ("end","Elbow/Hand"),("goal",L(1,1,0)),("pole",L(0,0,1)));
            var preview = Call(args);
            AssertOk(preview);
            Assert.That((float)preview["reachError"],Is.LessThan(.0001f));
            Assert.AreEqual(Vector3.right*2,tip.position);
            args["action"]="apply_ik";
            args["expectedPlanHash"]="old";
            AssertError(Call(args),"STALE_PLAN");
            args["expectedPlanHash"]=preview["planHash"];
            AssertOk(Call(args));
            Assert.That(Vector3.Distance(tip.position,new Vector3(1,1,0)),Is.LessThan(.0002f));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.That(Vector3.Distance(tip.position,Vector3.right*2),Is.LessThan(.0002f));
        }

        [Test] public void RetargetComparisonRequiresDistinctHumanoids()
        {
            var args = D(("action", "compare_retarget"), ("instanceId", ToolRegistry.GetObjectId(root)));
            AssertError(Call(args), "INVALID_ARGS");
            args["destination"] = ToolRegistry.GetObjectId(root);
            AssertError(Call(args), "INVALID_ARGS");
            args["destination"] = ToolRegistry.GetObjectId(tip.gameObject);
            AssertError(Call(args), "INVALID_ARGS");
        }

        [Test] public void RetargetComparisonMatchesHumanSlotsAcrossDifferentHierarchies()
        {
            var source = new GameObject("Source");
            var destination = new GameObject("Destination");
            Avatar from = null, to = null;
            try
            {
                from = MakeHumanoid(source, true);
                to = MakeHumanoid(destination, false);
                var args = D(("action", "compare_retarget"), ("instanceId", ToolRegistry.GetObjectId(source)),
                    ("destination", ToolRegistry.GetObjectId(destination)));
                var result = Call(args);
                AssertOk(result);
                Assert.AreEqual(true, result["requiredSlotsCovered"]);
                var hand = ((List<Map>)result["sharedSlots"]).Single(row => (string)row["slot"] == "LeftHand");
                StringAssert.EndsWith("/SourceLeftHand", (string)hand["sourcePath"]);
                StringAssert.EndsWith("/DestinationLeftHand", (string)hand["destinationPath"]);
                CollectionAssert.AreEquivalent(new[] { "LeftToes" }, (List<string>)result["sourceOnlySlots"]);
                Assert.IsEmpty((List<string>)result["destinationOnlySlots"]);
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(destination);
                if (from) Object.DestroyImmediate(from);
                if (to) Object.DestroyImmediate(to);
            }
        }

        static Avatar MakeHumanoid(GameObject character, bool includeLeftToes)
        {
            var mapping = new List<HumanBone>();
            Transform Bone(string slot, Transform parent, float x, float y, float z = 0)
            {
                var bone = new GameObject(character.name + slot).transform;
                bone.SetParent(parent, false);
                bone.localPosition = new Vector3(x, y, z);
                mapping.Add(new HumanBone { humanName = slot, boneName = bone.name, limit = new HumanLimit { useDefaultValues = true } });
                return bone;
            }
            var hips = Bone("Hips", character.transform, 0, 1);
            var spine = Bone("Spine", hips, 0, .2f);
            var chest = Bone("Chest", spine, 0, .2f);
            var neck = Bone("Neck", chest, 0, .2f);
            Bone("Head", neck, 0, .12f);
            foreach (var side in new[] { "Left", "Right" })
            {
                float sign = side == "Left" ? -1 : 1;
                var arm = Bone(side + "UpperArm", chest, sign * .2f, .14f);
                var forearm = Bone(side + "LowerArm", arm, sign * .3f, 0);
                Bone(side + "Hand", forearm, sign * .25f, 0);
                var thigh = Bone(side + "UpperLeg", hips, sign * .12f, -.06f);
                var shin = Bone(side + "LowerLeg", thigh, 0, -.45f);
                var foot = Bone(side + "Foot", shin, 0, -.42f, .02f);
                if (includeLeftToes && side == "Left") Bone("LeftToes", foot, 0, -.04f, .13f);
            }
            var skeleton = character.GetComponentsInChildren<Transform>().Select(t => new SkeletonBone {
                name = t.name, position = t.localPosition, rotation = t.localRotation, scale = t.localScale }).ToArray();
            var avatar = AvatarBuilder.BuildHumanAvatar(character, new HumanDescription { human = mapping.ToArray(),
                skeleton = skeleton, upperArmTwist = .5f, lowerArmTwist = .5f, upperLegTwist = .5f, lowerLegTwist = .5f,
                armStretch = .05f, legStretch = .05f });
            character.AddComponent<Animator>().avatar = avatar;
            return avatar;
        }

        [Test] public void GenericRigAndSkinWeightsAreMeasured()
        {
            var args = D(("action","inspect_rig"),("instanceId",ToolRegistry.GetObjectId(root)));
            var rig = Call(args);
            AssertOk(rig);
            Assert.AreEqual(false,rig["humanoid"]);
            Assert.AreEqual(3,rig["transformCount"]);
            var mesh = new Mesh();
            try
            {
                mesh.vertices = new[] { Vector3.zero,Vector3.right,Vector3.up };
                mesh.triangles = new[] { 0,1,2 };
                mesh.bindposes = new[] { Matrix4x4.identity };
                var weight = new BoneWeight { boneIndex0=0,weight0=1 };
                mesh.boneWeights = new[] { weight,weight,weight };
                var skin = root.AddComponent<SkinnedMeshRenderer>();
                skin.sharedMesh=mesh;
                skin.bones=new[]{middle};
                args["action"]="skin_weights";
                var result = Call(args);
                AssertOk(result);
                var row=((List<Map>)result["skins"])[0];
                Assert.AreEqual(3,row["influences"]);
                Assert.AreEqual(0,row["invalidInfluences"]);
            }
            finally { Object.DestroyImmediate(mesh); }
        }
    }
}
#endif
