#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class AnimationRetargetTests
    {
        GameObject rig;
        AnimationClip clip;
        string folder;

        [SetUp]
        public void SetUp()
        {
            rig = new GameObject("DestinationRig");
            Child(rig, "Ankle");
            clip = new AnimationClip { name = "Step", frameRate = 24 };
            AnimationUtility.SetEditorCurve(clip, Position("Foot"), AnimationCurve.Linear(0, 0, 1, 2));
        }

        [TearDown]
        public void TearDown()
        {
            if (rig) Object.DestroyImmediate(rig);
            if (clip && !AssetDatabase.Contains(clip)) Object.DestroyImmediate(clip);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
        }

        static GameObject Child(GameObject parent, string name)
        {
            var child = new GameObject(name);
            child.transform.SetParent(parent.transform, false);
            return child;
        }

        static EditorCurveBinding Position(string path) =>
            EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalPosition.x");

        static Map Pair(string from, string to) => new Map { ["from"] = from, ["to"] = to };

        static readonly Dictionary<string, string> FootMap = new Dictionary<string, string> { ["Foot"] = "Ankle" };

        static EditorCurveBinding Channel(string path, string property) =>
            EditorCurveBinding.FloatCurve(path, typeof(Transform), property);

        static float Read(AnimationClip copy, string property, float time) =>
            AnimationUtility.GetEditorCurve(copy, Channel("Ankle", property)).Evaluate(time);

        static Quaternion RotationAt(AnimationClip copy, float time) => new Quaternion(
            Read(copy, "m_LocalRotation.x", time), Read(copy, "m_LocalRotation.y", time),
            Read(copy, "m_LocalRotation.z", time), Read(copy, "m_LocalRotation.w", time)).normalized;

        static void SetRotation(AnimationClip target, string path, Quaternion first, Quaternion last)
        {
            AnimationUtility.SetEditorCurves(target,
                "xyzw".Select(axis => Channel(path, "m_LocalRotation." + axis)).ToArray(),
                Enumerable.Range(0, 4).Select(i => AnimationCurve.Linear(0, first[i], 1, last[i])).ToArray());
        }

        [TestCase("world")]
        [TestCase("local")]
        public void RestPoseAndAnimatedDeltaAreTransferredWithoutMovingEitherRig(string space)
        {
            var source = new GameObject("SourceRig");
            AnimationClip copy = null;
            try
            {
                var foot = Child(source, "Foot").transform;
                var ankle = rig.transform.GetChild(0);
                source.transform.localRotation = Quaternion.Euler(0, 0, 90);
                rig.transform.localRotation = Quaternion.Euler(0, 45, 0);
                foot.localPosition = Vector3.right;
                ankle.localPosition = Vector3.up * 2;
                var a = foot.localRotation = Quaternion.Euler(5, 15, 25);
                var b = ankle.localRotation = Quaternion.Euler(0, 40, 35);
                var turn = Quaternion.Euler(30, 0, 0);
                SetRotation(clip, "Foot", a, turn * a);
                AnimationUtility.SetEditorCurve(clip, Position("Foot"),
                    new AnimationCurve(new Keyframe(0, 1), new Keyframe(.37f, 3), new Keyframe(1, 1)));
                AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { time = .25f, functionName = "Step" } });
                var plan = AnimationPoseConversion.Prepare(clip, source, rig, FootMap,
                    new Map { ["poseSpace"] = space, ["sampleRate"] = 4 });
                copy = AnimationRetargetTools.Copy(clip, FootMap, "Converted", plan);
                Assert.AreEqual(4, copy.frameRate);
                Assert.AreEqual(1, copy.length);
                Assert.AreEqual("Step", AnimationUtility.GetAnimationEvents(copy).Single().functionName);
                Assert.Less(Quaternion.Angle(b, RotationAt(copy, 0)), .1f);
                var expected = space == "world"
                    ? Quaternion.Inverse(rig.transform.rotation) * source.transform.rotation * turn *
                        Quaternion.Inverse(source.transform.rotation) * rig.transform.rotation * b
                    : b * Quaternion.Inverse(a) * turn * a;
                Assert.Less(Quaternion.Angle(expected, RotationAt(copy, 1)), .1f);
                var direction = space == "world" ? Quaternion.Inverse(rig.transform.rotation) *
                    source.transform.rotation * Vector3.right : Vector3.right;
                var position = new Vector3(Read(copy, "m_LocalPosition.x", .37f),
                    Read(copy, "m_LocalPosition.y", .37f), Read(copy, "m_LocalPosition.z", .37f));
                Assert.Less(Vector3.Distance(ankle.localPosition + direction * 4, position), .001f);
                CollectionAssert.Contains(AnimationUtility.GetEditorCurve(copy, Position("Ankle")).keys
                    .Select(k => k.time).ToList(), .37f, "Original key between regular samples");
                Assert.AreEqual(Vector3.right, foot.localPosition);
                Assert.AreEqual(Vector3.up * 2, ankle.localPosition);
                Assert.Less(Quaternion.Angle(b, ankle.localRotation), .1f);
            }
            finally
            {
                if (copy) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [Test]
        public void WorldDeltaFactorsOutAnimatedParentThroughAnUnanimatedSpacer()
        {
            var source = new GameObject("SourceRig");
            AnimationClip copy = null;
            try
            {
                var arm = Child(source, "Arm").transform;
                var hand = Child(arm.gameObject, "Hand").transform;
                var elbow = Child(rig, "Elbow").transform;
                var spacer = Child(elbow.gameObject, "Spacer").transform;
                var palm = Child(spacer.gameObject, "Palm").transform;
                arm.localRotation = Quaternion.Euler(0, 20, 0);
                hand.localRotation = Quaternion.Euler(20, 10, 0);
                elbow.localRotation = Quaternion.Euler(10, 0, 30);
                spacer.localRotation = Quaternion.Euler(0, 0, 45);
                palm.localRotation = Quaternion.Euler(0, 40, 0);
                var armEnd = Quaternion.Euler(20, 55, 10);
                var handEnd = Quaternion.Euler(5, 25, 30);
                var expected = armEnd * handEnd * Quaternion.Inverse(hand.rotation) * palm.rotation;
                clip.ClearCurves();
                SetRotation(clip, "Arm", arm.localRotation, armEnd);
                SetRotation(clip, "Arm/Hand", hand.localRotation, handEnd);
                var paths = new Dictionary<string, string> { ["Arm"] = "Elbow", ["Arm/Hand"] = "Elbow/Spacer/Palm" };
                var plan = AnimationPoseConversion.Prepare(clip, source, rig, paths, new Map());
                copy = AnimationRetargetTools.Copy(clip, paths, "World", plan);
                copy.SampleAnimation(rig, copy.length);
                Assert.Less(Quaternion.Angle(expected, palm.rotation), .1f);
                paths["Arm/Hand"] = "Ankle";
                StringAssert.Contains("ancestry", Assert.Throws<ArgumentException>(() =>
                    AnimationPoseConversion.Prepare(clip, source, rig, paths, new Map())).Message);
            }
            finally
            {
                if (copy) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [Test]
        public void OrientedScaleUsesRestRatiosAndRejectsShear()
        {
            var source = new GameObject("SourceRig");
            AnimationClip copy = null;
            try
            {
                var foot = Child(source, "Foot").transform;
                var ankle = rig.transform.GetChild(0);
                foot.localScale = new Vector3(2, 1, 1);
                ankle.localScale = new Vector3(1, 3, 1);
                ankle.localRotation = Quaternion.Euler(0, 0, 90);
                clip.ClearCurves();
                AnimationUtility.SetEditorCurve(clip, Channel("Foot", "m_LocalScale.x"), AnimationCurve.Linear(0, 2, 1, 4));
                var plan = AnimationPoseConversion.Prepare(clip, source, rig, FootMap, new Map());
                copy = AnimationRetargetTools.Copy(clip, FootMap, "Scaled", plan);
                Assert.AreEqual(1, Read(copy, "m_LocalScale.x", 1), .001f);
                Assert.AreEqual(3, Read(copy, "m_LocalScale.y", 0), .001f);
                Assert.AreEqual(6, Read(copy, "m_LocalScale.y", 1), .001f);
                ankle.localRotation = Quaternion.Euler(0, 0, 45);
                StringAssert.Contains("shear", Assert.Throws<ArgumentException>(() =>
                    AnimationPoseConversion.Prepare(clip, source, rig, FootMap, new Map())).Message);
                Assert.DoesNotThrow(() => AnimationPoseConversion.Prepare(clip, source, rig, FootMap,
                    new Map { ["poseSpace"] = "local" }));
            }
            finally
            {
                if (copy) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(source);
            }
        }

        [Test]
        public void PoseConversionRefusesInvalidRestRigAndUnsupportedCurveData()
        {
            var source = new GameObject("SourceRig");
            try
            {
                void Reject(Map args) => Assert.Throws<ArgumentException>(() =>
                    AnimationPoseConversion.Prepare(clip, source, rig, FootMap, args));
                Reject(new Map());
                var foot = Child(source, "Foot").transform;
                foot.localPosition = Vector3.up;
                Reject(new Map());
                foot.localPosition = Vector3.zero;
                Reject(new Map { ["sampleRate"] = 121 });
                Reject(new Map { ["positionScale"] = 0 });
                foot.localScale = new Vector3(-1, 1, 1);
                Reject(new Map());
                foot.localScale = Vector3.one;
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Foot", typeof(Light), "m_Intensity"),
                    AnimationCurve.Linear(0, 1, 1, 2));
                Reject(new Map());
            }
            finally { Object.DestroyImmediate(source); }
        }

        [Test, Category("WritesProjectAssets")]
        public void PoseHashCoversBothRestHierarchiesAndConversionSettings()
        {
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__RestPose" + Guid.NewGuid().ToString("N")));
            string path = folder + "/Step.anim", output = folder + "/Converted.anim";
            AssetDatabase.CreateAsset(clip, path);
            var source = new GameObject("SourceRig");
            try
            {
                var foot = Child(source, "Foot").transform;
                var args = new Map {
                    ["action"] = "preview", ["assetPath"] = path, ["target"] = ToolRegistry.GetObjectId(rig),
                    ["sourceRig"] = ToolRegistry.GetObjectId(source), ["outputPath"] = output, ["positionScale"] = 2,
                    ["mappings"] = new List<object> { Pair("Foot", "Ankle") }
                };
                Map Run() => (Map)AnimationRetargetTools.Run(args);
                var preview = Run();
                Assert.IsTrue(preview.ContainsKey("pose"), MiniJSON.Serialize(preview));
                args["expectedPlanHash"] = preview["planHash"];
                args["action"] = "apply";
                foot.localPosition = Vector3.right;
                Assert.AreEqual("STALE_PLAN", Run()["code"]);
                foot.localPosition = Vector3.zero;
                rig.transform.localRotation = Quaternion.Euler(0, 0, 45);
                Assert.AreEqual("STALE_PLAN", Run()["code"]);
                rig.transform.localRotation = Quaternion.identity;
                args["sampleRate"] = 15;
                Assert.AreEqual("STALE_PLAN", Run()["code"]);
                Assert.IsFalse(File.Exists(output));
                args["action"] = "preview";
                args["expectedPlanHash"] = Run()["planHash"];
                args["action"] = "apply";
                var applied = Run();
                Assert.AreEqual(output, applied["created"], MiniJSON.Serialize(applied));
                var asset = AssetDatabase.LoadAssetAtPath<AnimationClip>(output);
                Assert.AreEqual(4f, Read(asset, "m_LocalPosition.x", 1), .001f);
            }
            finally { Object.DestroyImmediate(source); }
        }

        string Problem(Map args)
        {
            var preview = AnimationRetargetTools.Plan(clip, rig, "Unused.anim", args, out _);
            Assert.AreEqual(false, preview["compatible"]);
            Assert.IsFalse(preview.ContainsKey("planHash"));
            return (string)((List<Map>)preview["problems"])[0]["reason"];
        }

        [Test]
        public void MissingAndAmbiguousNamesNeverChooseAnArbitraryTarget()
        {
            Child(rig.transform.GetChild(0).gameObject, "Foot");
            Assert.AreEqual("unmapped", Problem(new Map()));
            Child(Child(rig, "Other"), "Foot");
            Assert.AreEqual("ambiguousName", Problem(new Map { ["matchByName"] = true }));
            var invalid = new Map { ["mappings"] = new List<object> { Pair("Foot", "../Ankle") } };
            Assert.Throws<ArgumentException>(() => Problem(invalid));
        }

        [Test]
        public void AUniqueLeafBehindDuplicateAncestorsIsAmbiguous()
        {
            Child(rig.transform.GetChild(0).gameObject, "Foot");
            Child(rig, "Ankle");
            Assert.AreEqual("ambiguousPath", Problem(new Map { ["matchByName"] = true }));
        }

        [Test]
        public void DestinationCollisionsAndMissingPropertiesAreRejected()
        {
            var args = new Map { ["mappings"] = new List<object> { Pair("Foot", "Ankle") } };
            AnimationUtility.SetEditorCurve(clip, Position("Ankle"), AnimationCurve.Linear(0, 1, 1, 2));
            Assert.AreEqual("destinationCollision", Problem(args));
            clip.ClearCurves();
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Foot", typeof(Light), "m_Intensity"),
                AnimationCurve.Linear(0, 1, 1, 3));
            Assert.AreEqual("missingComponentOrProperty", Problem(args));
        }

        [Test]
        public void SwappedBindingsKeepTimingEventsAndObjectReferences()
        {
            AnimationUtility.SetEditorCurve(clip, Position("Ankle"), AnimationCurve.Linear(0, 4, 1, 7));
            var asset = Texture2D.whiteTexture;
            var binding = EditorCurveBinding.PPtrCurve("Foot", typeof(MeshRenderer), "m_Materials.Array.data[0]");
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            AnimationClip copy = null;
            try
            {
                AnimationUtility.SetObjectReferenceCurve(clip, binding,
                    new[] { new ObjectReferenceKeyframe { time = .25f, value = material } });
                AnimationUtility.SetAnimationEvents(clip, new[] {
                    new AnimationEvent { time = .5f, functionName = "Step", objectReferenceParameter = asset, stringParameter = "left" }
                });
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = true;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
                copy = AnimationRetargetTools.Copy(clip, new Dictionary<string, string> {
                    ["Foot"] = "Ankle", ["Ankle"] = "Foot"
                }, "Rebound");
                Assert.AreEqual(2, AnimationUtility.GetEditorCurve(copy, Position("Ankle")).Evaluate(1));
                Assert.AreEqual(7, AnimationUtility.GetEditorCurve(copy, Position("Foot")).Evaluate(1));
                Assert.AreEqual(2, AnimationUtility.GetEditorCurve(clip, Position("Foot")).Evaluate(1));
                binding.path = "Ankle";
                var frame = AnimationUtility.GetObjectReferenceCurve(copy, binding).Single();
                Assert.AreEqual(material, frame.value);
                Assert.AreEqual(.25f, frame.time);
                var evt = AnimationUtility.GetAnimationEvents(copy).Single();
                Assert.AreEqual(asset, evt.objectReferenceParameter);
                Assert.AreEqual(.5f, evt.time);
                Assert.AreEqual("left", evt.stringParameter);
                Assert.AreEqual("Step", evt.functionName);
                Assert.AreEqual(24, copy.frameRate);
                Assert.IsTrue(AnimationUtility.GetAnimationClipSettings(copy).loopTime);
            }
            finally
            {
                if (copy) Object.DestroyImmediate(copy);
                Object.DestroyImmediate(material);
            }
        }

        [Test, Category("WritesProjectAssets")]
        public void ApplyRequiresCurrentHashAndNeverReplacesAnAsset()
        {
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Retarget" + Guid.NewGuid().ToString("N")));
            string source = folder + "/Step.anim", output = folder + "/Copy.anim";
            AssetDatabase.CreateAsset(clip, source);
            Child(rig.transform.GetChild(0).gameObject, "Foot");
            var byName = AnimationRetargetTools.Plan(clip, rig, output,
                new Map { ["matchByName"] = true }, out var inferred);
            Assert.AreEqual(true, byName["compatible"], MiniJSON.Serialize(byName));
            Assert.AreEqual("Ankle/Foot", inferred["Foot"]);
            var args = new Map {
                ["action"] = "preview", ["assetPath"] = source, ["target"] = ToolRegistry.GetObjectId(rig),
                ["outputPath"] = output, ["mappings"] = new List<object> { Pair("Foot", "Ankle") }
            };
            Map Run() => (Map)AnimationRetargetTools.Run(args);
            var plan = Run();
            Assert.IsTrue(plan.ContainsKey("planHash"), MiniJSON.Serialize(plan));
            Assert.IsFalse(File.Exists(output));
            args["action"] = "apply";
            args["expectedPlanHash"] = plan["planHash"];
            AnimationUtility.SetEditorCurve(clip, Position("Foot"), AnimationCurve.Linear(0, 0, 1, 9));
            Assert.AreEqual("STALE_PLAN", Run()["code"]);
            Assert.IsFalse(File.Exists(output));
            args["dryRun"] = true;
            args["expectedPlanHash"] = Run()["planHash"];
            Assert.IsFalse(File.Exists(output));
            args["dryRun"] = false;
            var receipt = Run();
            Assert.IsTrue(receipt.ContainsKey("created"), MiniJSON.Serialize(receipt));
            Assert.AreEqual("DESTINATION_EXISTS", Run()["code"]);
            var copy = AssetDatabase.LoadAssetAtPath<AnimationClip>(output);
            Assert.AreEqual(9, AnimationUtility.GetEditorCurve(copy, Position("Ankle")).Evaluate(1));
            Assert.AreEqual(9, AnimationUtility.GetEditorCurve(clip, Position("Foot")).Evaluate(1));
            Assert.AreEqual(Vector3.zero, rig.transform.GetChild(0).localPosition);
        }
    }
}
#endif
