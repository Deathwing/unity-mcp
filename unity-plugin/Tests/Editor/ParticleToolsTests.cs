// ParticleToolsTests — manage_particles end to end through ToolRegistry.Execute:
// every preset builds a valid multi-module system, set writes modules by
// friendly name (all three key forms, enums by name, bursts, renderer
// material, auto-enable, did-you-mean, all-or-nothing, dryRun, one Undo step),
// simulate advances particles in edit mode, and line / trail authoring.
// Created assets land under Assets/__UnityMcpTests (the authoring root for
// the duration of each test), which TearDown deletes.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class ParticleToolsTests
    {
        private readonly List<GameObject> _objects = new List<GameObject>();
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
            foreach (var go in _objects)
                if (go != null) Object.DestroyImmediate(go);
            _objects.Clear();
            ProjectPathResolver.TrySetAuthoringRoot(_previousRoot, out _);
            AssetDatabase.DeleteAsset(Root);
        }

        private GameObject Track(Dictionary<string, object> result)
        {
            AssertOk(result);
            var obj = (Dictionary<string, object>)result["object"];
            var go = ObjectRefResolver.FindByHierarchyPath((string)obj["hierarchyPath"]);
            Assert.IsNotNull(go, "created object resolves by hierarchyPath");
            _objects.Add(go);
            return go;
        }

        private static Dictionary<string, object> Particles(params (string, object)[] args) => Exec("manage_particles", args);

        private static string Path(GameObject go) => ObjectRefResolver.HierarchyPath(go);

#if UNITY_MCP_HAS_PARTICLESYSTEM
        private static int SceneParticleCount() =>
            Resources.FindObjectsOfTypeAll<ParticleSystem>().Count(p => !EditorUtility.IsPersistent(p) && p.gameObject.scene.IsValid());
#endif

        // ── create / presets ──────────────────────────────────────────

#if UNITY_MCP_HAS_PARTICLESYSTEM
        private static readonly Dictionary<string, string[]> ExpectedModules = new Dictionary<string, string[]>
        {
            { "fire", new[] { "emission", "shape", "colorOverLifetime", "sizeOverLifetime", "noise" } },
            { "smoke", new[] { "emission", "shape", "colorOverLifetime", "sizeOverLifetime", "rotationOverLifetime", "forceOverLifetime", "noise" } },
            { "sparks", new[] { "emission", "shape", "colorOverLifetime" } },
            { "rain", new[] { "emission", "shape", "velocityOverLifetime" } },
            { "snow", new[] { "emission", "shape", "velocityOverLifetime", "noise" } },
            { "dust", new[] { "emission", "shape", "colorOverLifetime", "noise" } },
            { "explosion", new[] { "emission", "shape", "limitVelocityOverLifetime", "colorOverLifetime", "sizeOverLifetime" } },
            { "magic", new[] { "emission", "shape", "velocityOverLifetime", "colorOverLifetime", "sizeOverLifetime", "noise" } },
            { "blank", new[] { "emission", "shape" } },
        };

        [Test]
        public void EveryPreset_BuildsAValidSystem_ThatSimulatesParticles()
        {
            foreach (var preset in ParticleTools.Presets)
            {
                var r = Particles(("action", "create"), ("preset", preset), ("position", L(0.0, 0.0, 0.0)));
                var go = Track(r);
                var ps = go.GetComponent<ParticleSystem>();
                Assert.IsNotNull(ps, preset);
                var enabled = ((List<object>)r["enabledModules"]).Cast<string>().ToList();
                foreach (var m in ExpectedModules[preset])
                    CollectionAssert.Contains(enabled, m, $"{preset}: {m} enabled");
                Assert.IsNotNull(go.GetComponent<ParticleSystemRenderer>().sharedMaterial, $"{preset}: a particle material is assigned");

                var sim = Particles(("action", "simulate"), ("target", Path(go)), ("time", 0.4));
                AssertOk(sim);
                var count = (int)((Dictionary<string, object>)sim["state"])["particleCount"];
                Assert.Greater(count, 0, $"{preset}: simulate produced particles");
            }
        }

        [Test]
        public void AdditivePresets_ShareOneMaterialUnderTheAuthoringRoot()
        {
            var first = Particles(("action", "create"), ("preset", "fire"));
            var a = Track(first);
            var second = Particles(("action", "create"), ("preset", "sparks"));
            var b = Track(second);
            var mat = a.GetComponent<ParticleSystemRenderer>().sharedMaterial;
            Assert.AreSame(mat, b.GetComponent<ParticleSystemRenderer>().sharedMaterial);
            var path = AssetDatabase.GetAssetPath(mat);
            StringAssert.StartsWith(Root + "/Materials/MCP_ParticlesAdditive_", path);
            Assert.IsTrue(first.ContainsKey("createdAssets"), "the first additive preset creates the material");
            Assert.IsFalse(second.ContainsKey("createdAssets"), "later ones reuse it");

            var smoke = Track(Particles(("action", "create"), ("preset", "smoke")));
            Assert.AreNotSame(mat, smoke.GetComponent<ParticleSystemRenderer>().sharedMaterial, "alpha presets use the shipped material");
        }

        [Test]
        public void Create_WithOverrides_ParentAndErrors()
        {
            var parent = new GameObject("FxParent");
            _objects.Add(parent);
            var r = Particles(("action", "create"), ("preset", "smoke"), ("name", "Chimney"), ("parent", "/FxParent"),
                ("properties", D(("emission.rateOverTime", 3.0), ("main", D(("maxParticles", 42L))))));
            var go = Track(r);
            Assert.AreEqual(parent.transform, go.transform.parent);
            var ps = go.GetComponent<ParticleSystem>();
            Assert.AreEqual(3f, ps.emission.rateOverTime.constant, 1e-4f);
            Assert.AreEqual(42, ps.main.maxParticles);

            var bad = Particles(("action", "create"), ("preset", "fyre"));
            AssertError(bad, "INVALID_ARGS");
            Assert.AreEqual("fire", SceneViewToolsTests.DidYouMean(bad));

            var before = SceneParticleCount();
            var badProps = Particles(("action", "create"), ("preset", "fire"), ("properties", D(("emission.rateOverTme", 3.0))));
            AssertError(badProps, "INVALID_ARGS");
            Assert.AreEqual(before, SceneParticleCount(), "a failed create leaves nothing behind");

            var dry = Particles(("action", "create"), ("preset", "dust"), ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.AreEqual(before, SceneParticleCount(), "dryRun creates nothing");
        }

        // ── set / get ─────────────────────────────────────────────────

        private GameObject Blank(string name)
        {
            return Track(Particles(("action", "create"), ("preset", "blank"), ("name", name)));
        }

        [Test]
        public void Set_AllKeyForms_EnumsAndMinMax()
        {
            var go = Blank("SetForms");
            var ps = go.GetComponent<ParticleSystem>();
            AssertOk(Particles(("action", "set"), ("target", Path(go)), ("module", "main"), ("properties", D(
                ("startLifetime", L(1.0, 2.0)), ("duration", 3.0), ("loop", false), ("simulationSpace", "World"), ("startColor", "#FF0000")))));
            Assert.AreEqual(ParticleSystemCurveMode.TwoConstants, ps.main.startLifetime.mode);
            Assert.AreEqual(2f, ps.main.startLifetime.constantMax, 1e-4f);
            Assert.AreEqual(3f, ps.main.duration, 1e-4f);
            Assert.IsFalse(ps.main.loop);
            Assert.AreEqual(ParticleSystemSimulationSpace.World, ps.main.simulationSpace);
            Assert.AreEqual(Color.red, ps.main.startColor.color);

            AssertOk(Particles(("action", "set"), ("target", Path(go)), ("properties", D(
                ("shape.shapeType", "Box"), ("shape.scale", L(2.0, 1.0, 2.0)),
                ("sizeOverLifetime", D(("size", D(("curve", "fadeOut"))))),
                ("colorOverLifetime.color", D(("gradient", L(L(0.0, "#FFFFFF"), L(1.0, "#FFFFFF00")))))))));
            Assert.AreEqual(ParticleSystemShapeType.Box, ps.shape.shapeType);
            Assert.AreEqual(new Vector3(2, 1, 2), ps.shape.scale);
            Assert.IsTrue(ps.sizeOverLifetime.enabled, "setting a module's values enables it");
            Assert.AreEqual(ParticleSystemCurveMode.Curve, ps.sizeOverLifetime.size.mode);
            Assert.IsTrue(ps.colorOverLifetime.enabled);
            Assert.AreEqual(0f, ps.colorOverLifetime.color.gradient.Evaluate(1f).a, 1e-3f);

            AssertOk(Particles(("action", "set"), ("target", Path(go)), ("module", "noise"), ("properties", D(("enabled", false), ("strength", 2.0)))));
            Assert.IsFalse(ps.noise.enabled, "explicit enabled:false wins over auto-enable");
            Assert.AreEqual(2f, ps.noise.strength.constant, 1e-4f);

            var get = Particles(("action", "get"), ("target", Path(go)));
            AssertOk(get);
            var modules = (Dictionary<string, object>)get["modules"];
            foreach (var m in ParticleModules.All.Where(x => !x.IsRenderer))
                if (new SerializedObject(ps).FindProperty(m.Prefix) != null) Assert.IsTrue(modules.ContainsKey(m.Name), m.Name);
            Assert.IsTrue(modules.ContainsKey("renderer"));
            var shape = (Dictionary<string, object>)modules["shape"];
            Assert.AreEqual("Box", shape["shapeType"], "integer-backed enums read back by name");
            var main = (Dictionary<string, object>)modules["main"];
            Assert.AreEqual("World", main["simulationSpace"]);
            var lifetime = (Dictionary<string, object>)main["startLifetime"];
            Assert.AreEqual(2.0, (double)lifetime["max"], 1e-4);
            Assert.AreEqual(D(("enabled", false)).Count, ((Dictionary<string, object>)modules["collision"]).Count, "disabled modules are summarized");

            var one = Particles(("action", "get"), ("target", Path(go)), ("module", "collision"));
            Assert.Greater(((Dictionary<string, object>)((Dictionary<string, object>)one["modules"])["collision"]).Count, 1, "module: returns a disabled module in full");
        }

        [Test]
        public void Set_BurstsAndRendererMaterial()
        {
            var go = Blank("SetBursts");
            var ps = go.GetComponent<ParticleSystem>();
            AssertOk(Particles(("action", "set"), ("target", Path(go)), ("module", "emission"), ("properties", D(
                ("rateOverTime", 0.0), ("bursts", L(D(("time", 0.0), ("count", L(10.0, 20.0)), ("cycles", 2L), ("interval", 0.5))))))));
            Assert.AreEqual(1, ps.emission.burstCount);
            var bursts = new ParticleSystem.Burst[1];
            ps.emission.GetBursts(bursts);
            Assert.AreEqual(2, bursts[0].cycleCount);
            Assert.AreEqual(20f, bursts[0].count.constantMax, 1e-4f);

            var mat = new Material(Shader.Find("Sprites/Default") ?? Shader.Find("Hidden/InternalErrorShader"));
            AssetDatabase.CreateAsset(mat, Root + "/FxMat.mat");
            AssertOk(Particles(("action", "set"), ("target", Path(go)), ("properties", D(("renderer.material", Root + "/FxMat.mat"), ("renderer.renderMode", "Stretch")))));
            var r = go.GetComponent<ParticleSystemRenderer>();
            Assert.AreEqual(mat, r.sharedMaterial);
            Assert.AreEqual(ParticleSystemRenderMode.Stretch, r.renderMode);

            var get = Particles(("action", "get"), ("target", Path(go)), ("module", "emission"));
            var emission = (Dictionary<string, object>)((Dictionary<string, object>)get["modules"])["emission"];
            Assert.AreEqual(1, ((List<object>)emission["bursts"]).Count);
        }

        [Test]
        public void Set_DidYouMean_AllOrNothing_DryRun_AndOneUndoStep()
        {
            var go = Blank("SetErrors");
            var ps = go.GetComponent<ParticleSystem>();
            var rate = ps.emission.rateOverTime.constant;

            var badModule = Particles(("action", "set"), ("target", Path(go)), ("module", "emision"), ("properties", D(("rateOverTime", 1.0))));
            AssertError(badModule, "INVALID_ARGS");
            Assert.AreEqual("emission", badModule["didYouMean"]);

            var badProp = Particles(("action", "set"), ("target", Path(go)), ("module", "emission"), ("properties", D(("rateOverTime", 99.0), ("rateOverTme", 1.0))));
            AssertError(badProp, "INVALID_ARGS");
            var problem = (Dictionary<string, object>)((List<object>)badProp["propertyProblems"])[0];
            Assert.AreEqual("rateOverTime", problem["didYouMean"]);
            Assert.AreEqual(rate, ps.emission.rateOverTime.constant, "all-or-nothing: the valid key was not applied");

            var badEnum = Particles(("action", "set"), ("target", Path(go)), ("properties", D(("shape.shapeType", "Boxx"))));
            AssertError(badEnum, "INVALID_ARGS");
            StringAssert.Contains("Box", (string)badEnum["error"]);

            var badKey = Particles(("action", "set"), ("target", Path(go)), ("properties", D(("rateOverTime", 1.0))));
            AssertError(badKey, "INVALID_ARGS");

            var dry = Particles(("action", "set"), ("target", Path(go)), ("properties", D(("emission.rateOverTime", 77.0))), ("dryRun", true));
            AssertOk(dry);
            Assert.AreEqual(rate, ps.emission.rateOverTime.constant, "dryRun changes nothing");

            Undo.IncrementCurrentGroup();
            AssertOk(Particles(("action", "set"), ("target", Path(go)), ("properties", D(("emission.rateOverTime", 77.0), ("main.maxParticles", 5L)))));
            Assert.AreEqual(77f, ps.emission.rateOverTime.constant, 1e-4f);
            Undo.PerformUndo();
            Assert.AreEqual(rate, ps.emission.rateOverTime.constant, 1e-4f, "one Ctrl+Z reverts the whole set");
            Assert.AreNotEqual(5, ps.main.maxParticles);

            var noPs = new GameObject("NoParticles");
            _objects.Add(noPs);
            AssertError(Particles(("action", "set"), ("target", "/NoParticles"), ("module", "main"), ("properties", D(("loop", true)))), "OBJECT_NOT_FOUND");
        }

        [Test]
        public void Playback_SimulateStopRestart()
        {
            var go = Blank("Playback");
            var path = Path(go);
            AssertOk(Particles(("action", "set"), ("target", path), ("properties", D(("emission.rateOverTime", 50.0), ("main.startLifetime", 5.0)))));

            var sim = Particles(("action", "simulate"), ("target", path), ("time", 1.0));
            var c1 = (int)((Dictionary<string, object>)sim["state"])["particleCount"];
            Assert.Greater(c1, 10);
            var more = Particles(("action", "simulate"), ("target", path), ("time", 1.0), ("restart", false));
            Assert.Greater((int)((Dictionary<string, object>)more["state"])["particleCount"], c1, "restart:false advances further");

            var stop = Particles(("action", "stop"), ("target", path));
            AssertOk(stop);
            Assert.AreEqual(0, (int)((Dictionary<string, object>)stop["state"])["particleCount"], "stop clears by default");
            AssertOk(Particles(("action", "restart"), ("target", path)));
            AssertOk(Particles(("action", "pause"), ("target", path)));
            AssertOk(Particles(("action", "play"), ("target", path)));
            AssertError(Particles(("action", "simulate"), ("target", path), ("time", -1.0)), "INVALID_ARGS");
        }
#else
        [Test]
        public void ParticleActions_WithoutModule_AreNotSupported()
        {
            AssertError(Particles(("action", "create"), ("preset", "fire")), "NOT_SUPPORTED");
        }
#endif

        [Test]
        public void ListPresets_DescribesEveryPreset()
        {
            var r = Particles(("action", "list_presets"));
            AssertOk(r);
            Assert.AreEqual(ParticleTools.Presets.Length, ((List<object>)r["presets"]).Count);
        }

        // ── line / trail ──────────────────────────────────────────────

        [Test]
        public void Lines_CreateSetAndTrail()
        {
            var r = Particles(("action", "create_line"), ("name", "Beam"), ("points", L(L(0.0, 0.0, 0.0), L(1.0, 2.0, 0.0), L(3.0, 2.0, 1.0))),
                ("width", L(0.4, 0.1)), ("color", L("#FF0000", "#0000FF")));
            var go = Track(r);
            var lr = go.GetComponent<LineRenderer>();
            Assert.AreEqual(3, lr.positionCount);
            Assert.AreEqual(new Vector3(1, 2, 0), lr.GetPosition(1));
            Assert.AreEqual(0.4f, lr.widthMultiplier, 1e-4f);
            Assert.AreEqual(0.1f, lr.widthCurve.Evaluate(1f) * lr.widthMultiplier, 1e-3f);
            Assert.AreEqual(Color.blue, lr.colorGradient.Evaluate(1f));
            Assert.IsNotNull(lr.sharedMaterial, "a default material is assigned");
            Assert.IsTrue(lr.useWorldSpace);

            AssertOk(Particles(("action", "set_line"), ("target", Path(go)), ("loop", true), ("width", 0.05), ("properties", D(("numCornerVertices", 4L)))));
            Assert.IsTrue(lr.loop);
            Assert.AreEqual(4, lr.numCornerVertices);
            Assert.AreEqual(0.05f, lr.widthMultiplier, 1e-4f);
            Assert.AreEqual(1f, lr.widthCurve.Evaluate(0.5f), 1e-4f);

            var bad = Particles(("action", "set_line"), ("target", Path(go)), ("properties", D(("numCornerVertexes", 4L))));
            AssertError(bad, "INVALID_ARGS");

            var get = Particles(("action", "get"), ("target", Path(go)));
            AssertOk(get);
            Assert.AreEqual("LineRenderer", get["type"]);

            var mover = new GameObject("TrailHost");
            _objects.Add(mover);
            var t = Particles(("action", "add_trail"), ("target", "/TrailHost"), ("time", 1.25), ("width", D(("curve", "fadeOut"), ("multiplier", 0.3))), ("color", "#00FFFF"));
            AssertOk(t);
            Assert.AreEqual(true, t["added"]);
            var tr = mover.GetComponent<TrailRenderer>();
            Assert.AreEqual(1.25f, tr.time, 1e-4f);
            Assert.AreEqual(0.3f, tr.widthMultiplier, 1e-4f);
            Assert.AreEqual(0f, tr.widthCurve.Evaluate(1f), 1e-3f);
            var again = Particles(("action", "add_trail"), ("target", "/TrailHost"), ("time", 2.0));
            Assert.AreEqual(false, again["added"], "a second add_trail updates the existing trail");
            Assert.AreEqual(2f, tr.time, 1e-4f);

            var dry = Particles(("action", "create_line"), ("name", "DryLine"), ("dryRun", true));
            AssertOk(dry);
            Assert.IsNull(GameObject.Find("DryLine"));
        }
    }
}

#endif
