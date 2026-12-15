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
    public class AnimationContactTests
    {
        const string Pelvis = "Pelvis", Foot = "Pelvis/Hip/Knee/Foot";
        GameObject source, target;
        AnimationClip clip;
        string folder;
        readonly List<Object> scratch = new List<Object>();

        static Transform Child(Transform parent, string name, float x, float y, float z)
        {
            var t = new GameObject(name).transform;
            t.SetParent(parent, false);
            t.localPosition = new Vector3(x, y, z);
            return t;
        }

        static void Leg(GameObject root, string side, float length, float bend)
        {
            var hip = Child(root.transform.Find(Pelvis), side + "Hip", side == "" ? 0 : .35f, 0, 0);
            var knee = Child(hip, "Knee", 0, -length, bend);
            Child(knee, side + "Foot", 0, -length, -bend);
        }

        void Set(string path, char axis, AnimationCurve curve) => AnimationUtility.SetEditorCurve(clip,
            EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalPosition." + axis), curve);

        void Translate(string path, float x, float y, float z)
        {
            Set(path, 'x', AnimationCurve.Linear(0, 0, 1, x));
            Set(path, 'y', AnimationCurve.Constant(0, 1, y));
            Set(path, 'z', AnimationCurve.Constant(0, 1, z));
        }

        [SetUp]
        public void SetUp()
        {
            source = new GameObject("ContactSource");
            target = new GameObject("ContactTarget");
            Child(source.transform, Pelvis, 0, 1.6f, 0);
            Child(target.transform, Pelvis, 0, 1.6f, 0);
            Leg(source, "", .8f, .5f);
            Leg(target, "", .85f, .6f);
            clip = new AnimationClip { name = "Plant", frameRate = 20 };
            Translate(Pelvis, .35f, 1.6f, 0);
            Translate(Foot, -.35f, -.8f, -.5f);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var o in scratch) if (o) Object.DestroyImmediate(o);
            scratch.Clear();
            if (source) Object.DestroyImmediate(source);
            if (target) Object.DestroyImmediate(target);
            if (clip && !AssetDatabase.Contains(clip)) Object.DestroyImmediate(clip);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
        }

        Dictionary<string, string> Paths() => AnimationUtility.GetCurveBindings(clip)
            .Select(b => b.path).Distinct().ToDictionary(p => p, p => p);

        AnimationPoseConversion Prepare(Map options) => AnimationPoseConversion.Prepare(clip, source, target,
            Paths(), options == null ? new Map() : new Map { ["contacts"] = options });

        GameObject Player(AnimationPoseConversion pose, out AnimationClip baked)
        {
            baked = AnimationRetargetTools.Copy(clip, Paths(), "Corrected", pose);
            scratch.Add(baked);
            var rig = Object.Instantiate(target);
            scratch.Add(rig);
            return rig;
        }

        [Test]
        public void CorrectedClipLocksThePlantWithoutChangingSourceOrRestPose()
        {
            var original = EditorJsonUtility.ToJson(clip);
            var rest = target.transform.Find(Foot).position;
            var pose = Prepare(new Map());
            var report = (Map)pose.Report["contacts"];
            var before = (Map)report["before"];
            var after = (Map)report["after"];
            Assert.AreEqual(1, report["plants"]);
            Assert.Greater((float)before["slideDistance"], .02f);
            Assert.AreEqual(.1f, (float)before["maxPenetration"], .0001f);
            Assert.Less((float)after["slideDistance"], .001f);
            Assert.Less((float)after["maxPenetration"], .0002f);
            var player = Player(pose, out var output);
            var foot = player.transform.Find(Foot);
            for (int i = 0; i <= 40; i++)
            {
                output.SampleAnimation(player, i / 40f);
                Assert.Less(foot.position.magnitude, .001f, "Ground contact at sample " + i);
                Assert.Less(Quaternion.Angle(Quaternion.identity, foot.rotation), .15f);
                Assert.AreEqual(new Vector3(0, -.85f, .6f), foot.parent.localPosition);
            }
            Assert.AreEqual(original, EditorJsonUtility.ToJson(clip));
            Assert.AreEqual(rest, target.transform.Find(Foot).position);
            Assert.AreEqual(Vector3.zero, source.transform.Find(Foot).position);
        }

        [Test]
        public void PartialPlantsKeepTheSwingAndUseTwoIndependentAnchors()
        {
            Set(Foot, 'y', new AnimationCurve(new Keyframe(0, -.8f), new Keyframe(.25f, -.8f),
                new Keyframe(.5f, -.4f), new Keyframe(.75f, -.8f), new Keyframe(1, -.8f)));
            var pose = Prepare(new Map { ["feet"] = new List<object> { Foot } });
            var report = (Map)pose.Report["contacts"];
            var leg = ((List<Map>)report["feet"]).Single();
            var intervals = (List<Map>)leg["intervals"];
            Assert.AreEqual(2, intervals.Count);
            Assert.AreEqual(.25f, intervals[0]["end"]);
            Assert.AreEqual(.75f, intervals[1]["start"]);
            var player = Player(pose, out var output);
            var uncorrected = Player(Prepare(null), out var baseline);
            output.SampleAnimation(player, .5f);
            baseline.SampleAnimation(uncorrected, .5f);
            var foot = player.transform.Find(Foot);
            Assert.Greater(foot.position.y, .2f);
            Assert.Less(Vector3.Distance(foot.position, uncorrected.transform.Find(Foot).position), .0001f);
            output.SampleAnimation(player, .75f);
            var landing = foot.position;
            output.SampleAnimation(player, 1);
            Assert.Less(Vector3.Distance(landing, foot.position), .0002f);
            Assert.Greater(Mathf.Abs(landing.x), .01f);
        }

        [Test]
        public void SimultaneousPlantsCorrectConflictingOffsetsWithoutMovingThePelvis()
        {
            Leg(source, "Right", .8f, .5f);
            Leg(target, "Right", .9f, .55f);
            const string other = "Pelvis/RightHip/Knee/RightFoot";
            Translate(other, -.35f, -.8f, -.5f);
            var pose = Prepare(new Map());
            var report = (Map)pose.Report["contacts"];
            Assert.AreEqual(2, report["plants"]);
            Assert.AreEqual(21, report["simultaneousSamples"]);
            Assert.Greater((int)report["conflictingSamples"], 0);
            var player = Player(pose, out var output);
            output.SampleAnimation(player, .8f);
            Assert.Less(player.transform.Find(Foot).position.magnitude, .001f);
            Assert.Less(Vector3.Distance(player.transform.Find(other).position, new Vector3(.35f, 0, 0)), .001f);
            Assert.AreEqual(.28f, player.transform.Find(Pelvis).localPosition.x, .0001f);
        }

        [Test]
        public void StraightLegNeedsAnExplicitBendDirection()
        {
            target.transform.Find(Foot).localPosition = Vector3.down * .85f;
            target.transform.Find(Foot).parent.localPosition = Vector3.down * .85f;
            StringAssert.Contains("pole", Assert.Throws<ArgumentException>(() => Prepare(new Map())).Message);
            var pair = new Map { ["from"] = Foot, ["to"] = Foot, ["pole"] = new List<object> { 0, 0, 1 } };
            var pose = Prepare(new Map { ["feet"] = new List<object> { pair } });
            var player = Player(pose, out var output);
            output.SampleAnimation(player, 0);
            Assert.Greater(player.transform.Find(Foot).parent.position.z, .001f);
            Assert.Less(player.transform.Find(Foot).position.magnitude, .0002f);
        }

        [Test]
        public void InvalidOrImpossibleRequestsFailBeforeWriting()
        {
            void Reject(Map options, string reason) =>
                StringAssert.Contains(reason, Assert.Throws<ArgumentException>(() => Prepare(options)).Message);
            Reject(new Map { ["sourceGround"] = 2 }, "No sustained");
            Reject(new Map { ["maxCorrection"] = .01 }, "maxCorrection");
            Reject(new Map { ["targetGround"] = -1, ["maxCorrection"] = 2 }, "Unreachable");
            Reject(new Map { ["unknown"] = true }, "contacts accepts");
            Reject(new Map { ["feet"] = new List<object> { Foot, Foot } }, "independent");
            Reject(new Map { ["feet"] = new List<object> { new Map { ["from"] = Foot, ["to"] = "Pelvis/Fake" } } }, "conflicts");
            Reject(new Map { ["feet"] = new List<object> { new Map { ["from"] = Foot, ["pole"] = new List<object> { 0, 0, 0 } } } }, "nonzero");
        }

        GameObject SurfaceRoot()
        {
            var root = new GameObject("ContactSurface" + Guid.NewGuid().ToString("N"));
            scratch.Add(root);
            return root;
        }

        static BoxCollider Tread(GameObject root, float x, float y, float width = 4, float slope = 0)
        {
            var t = Child(root.transform, "Tread", x, y, 0);
            t.localRotation = Quaternion.Euler(0, 0, slope);
            var box = t.gameObject.AddComponent<BoxCollider>();
            box.center = Vector3.down * .1f;
            box.size = new Vector3(width, .2f, 2);
            return box;
        }

        static Map Ground(GameObject root, bool align = false) => new Map {
            ["surface"] = new Map { ["target"] = ToolRegistry.GetObjectId(root), ["align"] = align }
        };

        static Map Key(float time, float x = 0, float y = 0, float yaw = 0, float tilt = 0) => new Map {
            ["time"] = time, ["position"] = new List<object> { x, y, 0 },
            ["rotation"] = new List<object> { 0, yaw, tilt }
        };

        static Map Moving(GameObject root, Map motion)
        {
            var options = Ground(root, true);
            ((Map)options["surface"])["motion"] = motion;
            return options;
        }

        [Test]
        public void OffCenterPlatformCarriesThePlantAroundItsPivotAndInsertsMotionKeys()
        {
            var root = SurfaceRoot();
            root.transform.position = new Vector3(.2f, .1f, 0);
            Tread(root, 0, 0);
            var motion = new Map { ["keys"] = new List<object> {
                Key(0), Key(.375f, .03f, .02f, 15), Key(1, .1f, .04f, 30)
            } };
            var original = root.transform.position;
            var pose = Prepare(Moving(root, motion));
            var report = (Map)pose.Report["contacts"];
            Assert.AreEqual(22, report["samples"]);
            var after = (Map)report["after"];
            Assert.Less((float)after["slideDistance"], .0005f);
            Assert.Less((float)after["maxAnchorError"], .0005f);
            Assert.Less((float)after["maxOrientationErrorDegrees"], .15f);
            Assert.Greater((float)after["plantedTravel"], .12f);
            Assert.Greater((float)((Map)report["before"])["slideDistance"], .1f);
            var player = Player(pose, out var output);
            output.SampleAnimation(player, .375f);
            var foot = player.transform.Find(Foot);
            var expected = Quaternion.Euler(0, 15, 0);
            var point = original + new Vector3(.03f, .02f, 0) + expected * Vector3.left * .2f;
            Assert.Less(Vector3.Distance(foot.position, point), .0005f);
            Assert.Less(Quaternion.Angle(foot.rotation, expected), .15f);
            Assert.AreEqual(original, root.transform.position);
            Assert.AreEqual(Quaternion.identity, root.transform.rotation);
        }

        [Test]
        public void LatePlantUsesItsOwnTouchdownAndFollowsTheTiltingDeck()
        {
            var root = SurfaceRoot();
            Tread(root, 0, .1f);
            Set(Foot, 'y', new AnimationCurve(new Keyframe(0, -.45f), new Keyframe(.45f, -.8f), new Keyframe(1, -.8f)));
            var motion = new Map { ["keys"] = new List<object> { Key(0), Key(1, .15f, .05f, tilt: 10) } };
            var pose = Prepare(Moving(root, motion));
            var report = (Map)pose.Report["contacts"];
            var plant = ((List<Map>)((List<Map>)report["feet"]).Single()["intervals"]).Single();
            float t = (float)plant["start"];
            Assert.Greater(t, .35f);
            var p = (float[])plant["anchor"];
            var local = Quaternion.Euler(0, 0, -10 * t) * (new Vector3(p[0], p[1], p[2]) - new Vector3(.15f,.05f,0) * t);
            Assert.AreEqual(.1f, local.y, .0005f);
            var expected = Quaternion.Euler(0, 0, 10) * local + new Vector3(.15f,.05f,0);
            var player = Player(pose, out var output);
            output.SampleAnimation(player, 1);
            Assert.Less(Vector3.Distance(player.transform.Find(Foot).position, expected), .0005f);
            Assert.Less(Quaternion.Angle(player.transform.Find(Foot).rotation, Quaternion.Euler(0, 0, 10)), .15f);
        }

        [Test]
        public void UnsafePlatformMotionFailsClosed()
        {
            var root = SurfaceRoot();
            Tread(root, 0, .1f);
            void Reject(string reason, params object[] keys)
            {
                var options = Moving(root, new Map { ["keys"] = keys.ToList() });
                StringAssert.Contains(reason, Assert.Throws<ArgumentException>(() => Prepare(options)).Message);
            }
            Reject("increasing times", Key(0), Key(.5f));
            Reject("increasing times", Key(0), Key(0), Key(1));
            Reject("zero offset", Key(0, .1f), Key(1));
            Reject("ambiguous turns", Key(0), Key(1, yaw: 180));
            Reject("maxCorrection", Key(0), Key(1, 1));
            Reject("maxSlope", Key(0), Key(1, tilt: 50));
            var mixed = new Map { ["assetPath"] = "Assets/Invalid.anim", ["keys"] = new List<object>() };
            StringAssert.Contains("surface.motion", Assert.Throws<ArgumentException>(() => Prepare(Moving(root, mixed))).Message);
        }

        [Test, Category("WritesProjectAssets")]
        public void PlatformClipUsesRelativeMotionAndChangingItsCurveInvalidatesApproval()
        {
            var root = SurfaceRoot();
            Tread(root, 0, .1f);
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Motion" + Guid.NewGuid().ToString("N")));
            string input = folder + "/Plant.anim", output = folder + "/Corrected.anim", path = folder + "/Deck.anim";
            AssetDatabase.CreateAsset(clip, input);
            var platform = new AnimationClip { name = "Deck" };
            var binding = EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.x");
            AnimationUtility.SetEditorCurve(platform, binding, AnimationCurve.Linear(0, 3, 1, 3.15f));
            AssetDatabase.CreateAsset(platform, path);
            var options = Moving(root, new Map { ["assetPath"] = path });
            var args = new Map {
                ["action"] = "preview", ["sourceRig"] = ToolRegistry.GetObjectId(source),
                ["target"] = ToolRegistry.GetObjectId(target), ["assetPath"] = input,
                ["outputPath"] = output, ["contacts"] = options
            };
            Map Run() => (Map)AnimationRetargetTools.Run(args);
            var plan = Run();
            Assert.IsTrue(plan.ContainsKey("planHash"), MiniJSON.Serialize(plan));
            args["expectedPlanHash"] = plan["planHash"];
            args["action"] = "apply";
            AnimationUtility.SetEditorCurve(platform, binding, AnimationCurve.Linear(0, 3, 1, 3.2f));
            Assert.AreEqual("STALE_PLAN", Run()["code"]);
            Assert.IsFalse(File.Exists(output));
            args["action"] = "preview";
            args["expectedPlanHash"] = Run()["planHash"];
            args["action"] = "apply";
            var receipt = Run();
            Assert.IsTrue(receipt.ContainsKey("created"), MiniJSON.Serialize(receipt));
            AssetDatabase.LoadAssetAtPath<AnimationClip>(output).SampleAnimation(target, .5f);
            Assert.AreEqual(.1f, target.transform.Find(Foot).position.x, .0005f);
            Assert.AreEqual(Vector3.zero, root.transform.position);
            AnimationUtility.SetEditorCurve(platform, EditorCurveBinding.FloatCurve("", typeof(Transform), "localEulerAnglesRaw.y"),
                AnimationCurve.Linear(0, 0, 1, 7200));
            StringAssert.Contains("Euler turn", Assert.Throws<ArgumentException>(() => Prepare(options)).Message);
            AnimationUtility.SetEditorCurve(platform, EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalScale.x"),
                AnimationCurve.Linear(0, 1, 1, 2));
            StringAssert.Contains("root Transform", Assert.Throws<ArgumentException>(() => Prepare(options)).Message);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RampUsesOnlySelectedColliderAndOptionalNormalAlignment(bool align)
        {
            var root = SurfaceRoot();
            Tread(root, 0, .15f, slope: 10);
            Tread(SurfaceRoot(), 0, .4f);
            var options = Ground(root, align);
            ((Map)options["surface"])["offset"] = .02;
            var pose = Prepare(options);
            var report = (Map)pose.Report["contacts"];
            Assert.AreEqual(10, (float)((Map)report["before"])["maxNormalErrorDegrees"], .01f);
            Assert.AreEqual(align ? 0 : 10, (float)((Map)report["after"])["maxNormalErrorDegrees"], .15f);
            var player = Player(pose, out var output);
            output.SampleAnimation(player, .5f);
            var foot = player.transform.Find(Foot);
            Assert.AreEqual(.17f, foot.position.y, .0005f);
            Assert.Less(Quaternion.Angle(foot.rotation, Quaternion.Euler(0, 0, align ? 10 : 0)), .15f);
        }

        [Test]
        public void SeparatePlantsUseDifferentStepHeights()
        {
            Set(Foot, 'y', new AnimationCurve(new Keyframe(0, -.8f), new Keyframe(.25f, -.8f),
                new Keyframe(.5f, -.4f), new Keyframe(.75f, -.8f), new Keyframe(1, -.8f)));
            Set(Foot, 'x', new AnimationCurve(new Keyframe(0, 0, -.35f, -.35f), new Keyframe(.25f, -.0875f, -.35f, -.35f),
                new Keyframe(.75f, .1875f, -.35f, -.35f), new Keyframe(1, .1f, -.35f, -.35f)));
            var root = SurfaceRoot();
            Tread(root, -.5f, .04f, 1.4f);
            Tread(root, .9f, .15f, 1.4f);
            var pose = Prepare(Ground(root));
            var report = (Map)pose.Report["contacts"];
            var plants = (List<Map>)((List<Map>)report["feet"]).Single()["intervals"];
            Assert.AreEqual(2, plants.Count);
            Assert.AreNotEqual(plants[0]["surfaceId"], plants[1]["surfaceId"]);
            var player = Player(pose, out var output);
            output.SampleAnimation(player, .15f);
            Assert.AreEqual(.04f, player.transform.Find(Foot).position.y, .0005f);
            output.SampleAnimation(player, .9f);
            Assert.AreEqual(.15f, player.transform.Find(Foot).position.y, .0005f);
        }

        [Test]
        public void UnsafeSurfaceSelectionOrGoalsAreRejected()
        {
            var root = SurfaceRoot();
            var options = Ground(root);
            void Reject(string reason) =>
                StringAssert.Contains(reason, Assert.Throws<ArgumentException>(() => Prepare(options)).Message);
            var box = Tread(root, 10, .1f);
            Reject("Missing surface");
            box.transform.localPosition = Vector3.up * .15f;
            var duplicate = Tread(root, 0, .2f);
            Reject("Ambiguous surface");
            duplicate.isTrigger = true;
            options["targetGround"] = 0;
            Reject("targetGround");
            options.Remove("targetGround");
            box.transform.localRotation = Quaternion.Euler(0, 0, 50);
            Reject("maxSlope");
            box.transform.localRotation = Quaternion.identity;
            ((Map)options["surface"])["probe"] = .05f;
            Reject("Missing surface");
            ((Map)options["surface"])["probe"] = 2;
            box.transform.localPosition = Vector3.down;
            options["maxCorrection"] = 2;
            Reject("Unreachable");
            box.gameObject.AddComponent<Rigidbody>();
            Reject("rigidbodies");
        }

#if UNITY_MCP_HAS_TERRAIN
        [Test]
        public void TerrainTracksUnsavedHeightEditsAndHoles()
        {
            var data = new TerrainData { heightmapResolution = 33, size = new Vector3(10, 1, 10) };
            var root = Terrain.CreateTerrainGameObject(data);
            root.transform.position = new Vector3(-5, 0, -5);
            scratch.Add(root);
            scratch.Add(data);
            Map At(float h)
            {
                var heights = new float[33, 33];
                for (int i = 0; i < 33; i++)
                    for (int j = 0; j < 33; j++) heights[i, j] = h;
                data.SetHeights(0, 0, heights);
                var report = (Map)Prepare(Ground(root)).Report["contacts"];
                var surface = (Map)report["surface"];
                Assert.AreEqual(h, (float)surface["minHeight"], .001f);
                return surface;
            }
            Assert.AreNotEqual(At(.125f)["sampleHash"], At(.18f)["sampleHash"]);
            data.SetHoles(15, 15, new bool[2, 2]);
            StringAssert.Contains("Missing surface", Assert.Throws<ArgumentException>(() => Prepare(Ground(root))).Message);
        }
#endif

        [Test, Category("WritesProjectAssets")]
        public void MovingSupportingGeometryInvalidatesReviewEvenWhenHeightIsUnchanged()
        {
            var root = SurfaceRoot();
            Tread(root, 0, .1f);
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Surface" + Guid.NewGuid().ToString("N")));
            string input = folder + "/Plant.anim", output = folder + "/Corrected.anim";
            AssetDatabase.CreateAsset(clip, input);
            var args = new Map {
                ["action"] = "preview", ["sourceRig"] = ToolRegistry.GetObjectId(source),
                ["target"] = ToolRegistry.GetObjectId(target), ["assetPath"] = input,
                ["outputPath"] = output, ["contacts"] = Ground(root)
            };
            Map Run() => (Map)AnimationRetargetTools.Run(args);
            args["expectedPlanHash"] = Run()["planHash"];
            args["action"] = "apply";
            root.transform.position = Vector3.right * .1f;
            Assert.AreEqual("STALE_PLAN", Run()["code"]);
            Assert.IsFalse(File.Exists(output));
            args["action"] = "preview";
            args["expectedPlanHash"] = Run()["planHash"];
            args["action"] = "apply";
            var receipt = Run();
            Assert.IsTrue(receipt.ContainsKey("created"), MiniJSON.Serialize(receipt));
        }

        [Test, Category("WritesProjectAssets")]
        public void HashIncludesSettingsAndUnanimatedLegTransforms()
        {
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Contact" + Guid.NewGuid().ToString("N")));
            string input = folder + "/Plant.anim", output = folder + "/Corrected.anim";
            // A static source foot can be planted without having any direct curves.
            clip.ClearCurves();
            Translate(Pelvis, 0, 1.6f, 0);
            AssetDatabase.CreateAsset(clip, input);
            var settings = new Map();
            var args = new Map {
                ["action"] = "preview", ["sourceRig"] = ToolRegistry.GetObjectId(source),
                ["target"] = ToolRegistry.GetObjectId(target), ["assetPath"] = input,
                ["outputPath"] = output, ["contacts"] = settings
            };
            Map Run() => (Map)AnimationRetargetTools.Run(args);
            var plan = Run();
            Assert.IsTrue(plan.ContainsKey("planHash"), MiniJSON.Serialize(plan));
            args["action"] = "apply";
            args["expectedPlanHash"] = plan["planHash"];
            settings["height"] = .05;
            Assert.AreEqual("STALE_PLAN", Run()["code"]);
            settings.Clear();
            target.transform.Find(Foot).localPosition += Vector3.right * .01f;
            Assert.AreEqual("STALE_PLAN", Run()["code"]);
            Assert.IsFalse(File.Exists(output));
            args["action"] = "preview";
            args["expectedPlanHash"] = Run()["planHash"];
            args["action"] = "apply";
            var receipt = Run();
            Assert.IsTrue(receipt.ContainsKey("created"), MiniJSON.Serialize(receipt));
            var asset = AssetDatabase.LoadAssetAtPath<AnimationClip>(output);
            asset.SampleAnimation(target, .5f);
            Assert.AreEqual(0, target.transform.Find(Foot).position.y, .0002f);
        }
    }
}
#endif
