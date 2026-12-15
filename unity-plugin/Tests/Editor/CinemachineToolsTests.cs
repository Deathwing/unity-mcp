// CinemachineToolsTests — manage_cinemachine with Cinemachine 3: every preset
// adds its components, set (aliases, case-insensitive paths, did-you-mean),
// add_component stage replacement / extensions, priority activation (the
// brain goes live on the raised camera) and blends (default + custom asset).
// Without the package: NOT_SUPPORTED with an install hint.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
#if UNITY_MCP_HAS_CINEMACHINE
using Unity.Cinemachine;
#endif

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class CinemachineToolsTests
    {
        private static Dictionary<string, object> Cm(params (string, object)[] args) => Exec("manage_cinemachine", args);

#if UNITY_MCP_HAS_CINEMACHINE
        private readonly List<Object> _cleanup = new List<Object>();
        private string _previousRoot;

        [SetUp]
        public void SetUp()
        {
            EnsureRoot();
            _previousRoot = ProjectPathResolver.AuthoringRoot;
            ProjectPathResolver.TrySetAuthoringRoot(Root, out _);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var o in _cleanup)
                if (o != null) Object.DestroyImmediate(o);
            _cleanup.Clear();
            ProjectPathResolver.TrySetAuthoringRoot(_previousRoot, out _);
            AssetDatabase.DeleteAsset(Root);
        }

        private GameObject _target;

        private GameObject Target()
        {
            if (_target != null) return _target;
            _target = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _target.name = "CmTarget";
            _target.transform.position = new Vector3(0, 0.5f, 0);
            _cleanup.Add(_target);
            return _target;
        }

        private GameObject Create(string preset, params (string, object)[] extra)
        {
            var args = new List<(string, object)> { ("action", "create_camera"), ("preset", preset), ("follow", "/CmTarget") };
            args.AddRange(extra);
            Target();
            var r = Cm(args.ToArray());
            AssertOk(r);
            TrackBrain(r);
            var cam = (Dictionary<string, object>)r["camera"];
            var go = ObjectRefResolver.FindByHierarchyPath((string)((Dictionary<string, object>)cam["object"])["hierarchyPath"]);
            Assert.IsNotNull(go);
            _cleanup.Add(go);
            if (r.TryGetValue("track", out var t) && t is Dictionary<string, object> td)
                _cleanup.Add(ObjectRefResolver.FindByHierarchyPath((string)td["hierarchyPath"]));
            return go;
        }

        private void TrackBrain(Dictionary<string, object> r)
        {
            var brain = AllBrain();
            if (brain == null) return;
            if (r.TryGetValue("cameraCreated", out var cc) && cc is bool created && created) _cleanup.Add(brain.gameObject);
            else if (r.TryGetValue("brainAdded", out var ba) && ba is bool added && added) _cleanup.Add(brain);
        }

        private static CinemachineBrain AllBrain() =>
            Resources.FindObjectsOfTypeAll<CinemachineBrain>().FirstOrDefault(b => !EditorUtility.IsPersistent(b) && b.gameObject.scene.IsValid());

        [Test]
        public void EveryPreset_AddsItsComponents()
        {
            var expected = new Dictionary<string, System.Type[]>
            {
                { "follow", new[] { typeof(CinemachineFollow), typeof(CinemachineRotationComposer) } },
                { "third_person", new[] { typeof(CinemachineThirdPersonFollow) } },
                { "first_person", new[] { typeof(CinemachineHardLockToTarget), typeof(CinemachineRotateWithFollowTarget) } },
                { "orbital", new[] { typeof(CinemachineOrbitalFollow), typeof(CinemachineRotationComposer) } },
                { "dolly", new[] { typeof(CinemachineSplineDolly), typeof(CinemachineRotationComposer) } },
                { "fixed", new System.Type[0] },
                { "look_at", new[] { typeof(CinemachineHardLookAt) } },
                { "2d_follow", new[] { typeof(CinemachinePositionComposer) } },
            };
            foreach (var kv in expected)
            {
                var go = Create(kv.Key);
                var cm = go.GetComponent<CinemachineCamera>();
                Assert.IsNotNull(cm, kv.Key);
                Assert.AreEqual(Target().transform, cm.Follow, kv.Key);
                foreach (var t in kv.Value) Assert.IsNotNull(go.GetComponent(t), $"{kv.Key}: {t.Name}");
                if (kv.Key == "fixed") Assert.AreEqual(0, go.GetComponents<CinemachineComponentBase>().Length);
                if (kv.Key == "2d_follow") Assert.AreEqual(LensSettings.OverrideModes.Orthographic, cm.Lens.ModeOverride);
                if (kv.Key == "dolly")
                {
                    var dolly = go.GetComponent<CinemachineSplineDolly>();
                    Assert.IsNotNull(dolly.Spline, "dolly track assigned");
                    Assert.AreEqual(3, dolly.Spline.Spline.Count);
                    Assert.IsTrue(dolly.AutomaticDolly.Enabled);
                }
            }
            Assert.IsNotNull(AllBrain(), "a brain is ensured");
        }

        [Test]
        public void CreateCamera_LensPriorityNoise_AndErrors()
        {
            var go = Create("follow", ("name", "LensCam"), ("priority", 12L), ("lens", D(("fov", 35.0), ("near", 0.2))), ("offset", L(0.0, 4.0, -6.0)), ("noise", "Handheld_normal_mild"));
            var cm = go.GetComponent<CinemachineCamera>();
            Assert.AreEqual(12, (int)cm.Priority);
            Assert.AreEqual(35f, cm.Lens.FieldOfView, 1e-4f);
            Assert.AreEqual(0.2f, cm.Lens.NearClipPlane, 1e-4f);
            Assert.AreEqual(new Vector3(0, 4, -6), go.GetComponent<CinemachineFollow>().FollowOffset);
            Assert.IsNotNull(go.GetComponent<CinemachineBasicMultiChannelPerlin>().NoiseProfile);

            var badPreset = Cm(("action", "create_camera"), ("preset", "folow"));
            AssertError(badPreset, "INVALID_ARGS");
            Assert.AreEqual("follow", SceneViewToolsTests.DidYouMean(badPreset));
            AssertError(Cm(("action", "create_camera"), ("noise", "Handheld_normal_mlid")), "INVALID_ARGS");
            AssertError(Cm(("action", "create_camera"), ("lens", D(("fvo", 30.0)))), "INVALID_ARGS");
        }

        [Test]
        public void Set_AliasesComponentsAndDidYouMean()
        {
            var go = Create("follow", ("name", "SetCam"));
            var path = ObjectRefResolver.HierarchyPath(go);
            var cm = go.GetComponent<CinemachineCamera>();
            AssertOk(Cm(("action", "set"), ("target", path), ("properties", D(("fov", 50.0), ("priority", 7L), ("lens.dutch", 5.0)))));
            Assert.AreEqual(50f, cm.Lens.FieldOfView, 1e-4f);
            Assert.AreEqual(7, (int)cm.Priority);
            Assert.AreEqual(5f, cm.Lens.Dutch, 1e-4f);

            AssertOk(Cm(("action", "set"), ("target", path), ("component", "Follow"), ("properties", D(("followoffset", L(0.0, 5.0, -5.0)), ("trackerSettings.positionDamping", L(0.5, 0.5, 0.5))))));
            Assert.AreEqual(new Vector3(0, 5, -5), go.GetComponent<CinemachineFollow>().FollowOffset);

            var bad = Cm(("action", "set"), ("target", path), ("properties", D(("fovv", 10.0))));
            AssertError(bad, "INVALID_ARGS");
            var badComp = Cm(("action", "set"), ("target", path), ("component", "Folow"), ("properties", D(("x", 1.0))));
            AssertError(badComp, "OBJECT_NOT_FOUND");

            var get = Cm(("action", "get"), ("target", path));
            AssertOk(get);
            var comps = ((List<object>)get["components"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsTrue(comps.Any(c => (string)c["type"] == "CinemachineFollow" && (string)c["stage"] == "Body"));
            Assert.IsTrue(comps.Any(c => (string)c["type"] == "CinemachineRotationComposer" && (string)c["stage"] == "Aim"));
        }

        [Test]
        public void AddComponent_ReplacesStage_AddsExtensions()
        {
            var go = Create("look_at", ("name", "AddCam"));
            var path = ObjectRefResolver.HierarchyPath(go);
            var r = Cm(("action", "add_component"), ("target", path), ("type", "RotationComposer"));
            AssertOk(r);
            Assert.IsNull(go.GetComponent<CinemachineHardLookAt>(), "same-stage component replaced");
            Assert.IsNotNull(go.GetComponent<CinemachineRotationComposer>());
            CollectionAssert.Contains((List<object>)r["replaced"], "CinemachineHardLookAt");

            AssertOk(Cm(("action", "add_extension"), ("target", path), ("type", "CinemachineDeoccluder")));
            AssertOk(Cm(("action", "add_component"), ("target", path), ("type", "FollowZoom"), ("properties", D(("Width", 3.0)))));
            Assert.IsNotNull(go.GetComponent<CinemachineDeoccluder>());
            Assert.AreEqual(3f, go.GetComponent<CinemachineFollowZoom>().Width, 1e-4f);

            var bad = Cm(("action", "add_component"), ("target", path), ("type", "Confiner3"));
            AssertError(bad, "INVALID_ARGS");
            AssertError(Cm(("action", "add_component"), ("target", "/CmTarget"), ("type", "CinemachineFollow")), "INVALID_ARGS");

            AssertOk(Cm(("action", "remove_component"), ("target", path), ("type", "Deoccluder")));
            Assert.IsNull(go.GetComponent<CinemachineDeoccluder>());
        }

        [Test]
        public void Activate_RaisesPriority_AndBrainGoesLive()
        {
            var a = Create("fixed", ("name", "CamA"), ("priority", 20L));
            var b = Create("fixed", ("name", "CamB"), ("priority", 1L), ("position", L(5.0, 1.0, -10.0)));
            var r = Cm(("action", "activate"), ("target", ObjectRefResolver.HierarchyPath(b)));
            AssertOk(r);
            Assert.Greater((int)b.GetComponent<CinemachineCamera>().Priority, (int)a.GetComponent<CinemachineCamera>().Priority);
            var brain = AllBrain();
            Assert.IsNotNull(brain);
            Assert.AreEqual(b.GetComponent<CinemachineCamera>(), brain.ActiveVirtualCamera as CinemachineCamera, "edit mode: the brain snaps to the activated camera");

            AssertOk(Cm(("action", "set_priority"), ("target", ObjectRefResolver.HierarchyPath(a)), ("priority", 99L)));
            Assert.AreEqual(99, (int)a.GetComponent<CinemachineCamera>().Priority);

            var list = Cm(("action", "list"));
            AssertOk(list);
            var names = ((List<object>)list["cameras"]).Cast<Dictionary<string, object>>().Select(c => (string)c["name"]).ToList();
            Assert.AreEqual("CamA", names.First(), "list is sorted by priority");
        }

        [Test]
        public void Blends_DefaultAndCustomAsset()
        {
            Create("fixed", ("name", "BlendA"));
            Create("fixed", ("name", "BlendB"));
            var brain = AllBrain();
            AssertOk(Cm(("action", "set_blend"), ("style", "Cut")));
            Assert.AreEqual(CinemachineBlendDefinition.Styles.Cut, brain.DefaultBlend.Style);

            var r = Cm(("action", "set_blend"), ("from", "BlendA"), ("to", "BlendB"), ("style", "Linear"), ("time", 1.5));
            AssertOk(r);
            Assert.IsNotNull(brain.CustomBlends);
            StringAssert.StartsWith(Root + "/Cinemachine/", AssetDatabase.GetAssetPath(brain.CustomBlends));
            Assert.AreEqual(1, brain.CustomBlends.CustomBlends.Length);
            var again = Cm(("action", "set_blend"), ("from", "BlendA"), ("to", "BlendB"), ("time", 0.5));
            Assert.AreEqual(true, again["updated"]);
            Assert.AreEqual(1, brain.CustomBlends.CustomBlends.Length);
            Assert.AreEqual(0.5f, brain.CustomBlends.CustomBlends[0].Blend.Time, 1e-4f);
            Assert.AreEqual(CinemachineBlendDefinition.Styles.Linear, brain.CustomBlends.CustomBlends[0].Blend.Style);

            var any = Cm(("action", "set_blend"), ("from", "*"), ("to", "BlendB"), ("style", "EaseIn"));
            AssertOk(any);
            Assert.IsTrue(brain.CustomBlends.CustomBlends.Any(b => b.From == CinemachineTools.AnyCamera));
            var warn = Cm(("action", "set_blend"), ("from", "BlendX"), ("to", "BlendB"), ("style", "Cut"));
            Assert.IsTrue(warn.ContainsKey("warnings"), "unknown camera names warn");
            AssertError(Cm(("action", "set_blend"), ("style", "Smoth")), "INVALID_ARGS");
            brain.CustomBlends = null;
        }

        // ── review / QA regressions ──

        [Test]
        public void SetupBrain_InvalidBlend_AddsNoBrain()
        {
            UnityEditor.SceneManagement.EditorSceneManager.NewScene(UnityEditor.SceneManagement.NewSceneSetup.EmptyScene, UnityEditor.SceneManagement.NewSceneMode.Single);
            var cam = new GameObject("CmFixCam");
            _cleanup.Add(cam);
            cam.AddComponent<Camera>();
            AssertError(Cm(("action", "setup_brain"), ("camera", "/CmFixCam"), ("time", -1.0)), "INVALID_ARGS");
            Assert.IsNull(cam.GetComponent<CinemachineBrain>(), "validated before the brain is added");
            Assert.IsNull(AllBrain());
            var ok = Cm(("action", "setup_brain"), ("camera", "/CmFixCam"), ("time", 0.5));
            AssertOk(ok);
            Assert.IsNotNull(cam.GetComponent<CinemachineBrain>());
        }

        [Test]
        public void SetBlend_InvalidCustomBlend_WritesNoBlendsAsset()
        {
            Create("fixed", ("name", "FixA"));
            Create("fixed", ("name", "FixB"));
            var brain = AllBrain();
            brain.CustomBlends = null;
            var bad = Cm(("action", "set_blend"), ("from", "FixA"), ("to", "FixB"), ("time", -2.0), ("blendsPath", "Cinemachine/NotWritten"));
            AssertError(bad, "INVALID_ARGS");
            Assert.IsFalse(System.IO.File.Exists(Root + "/Cinemachine/NotWritten.asset"), "the blends asset is not created for an invalid blend");
            Assert.IsNull(brain.CustomBlends);
            AssertOk(Cm(("action", "set_blend"), ("from", "FixA"), ("to", "FixB"), ("time", 1.0), ("blendsPath", "Cinemachine/Written")));
            Assert.IsTrue(System.IO.File.Exists(Root + "/Cinemachine/Written.asset"));
            brain.CustomBlends = null;
        }
#else
        [Test]
        public void WithoutPackage_IsNotSupported_WithInstallHint()
        {
            var r = Cm(("action", "create_camera"), ("preset", "follow"));
            AssertError(r, "NOT_SUPPORTED");
            StringAssert.Contains("manage_packages add com.unity.cinemachine", (string)r["suggestion"]);
        }
#endif
    }
}

#endif
