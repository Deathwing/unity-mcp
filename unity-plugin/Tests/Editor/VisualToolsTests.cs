// VisualToolsTests — end-to-end checks of visual_baseline / visual_compare /
// capture_ab / capture_buffers through ToolRegistry.Execute, rendering a temp
// scene with an offscreen camera. Needs a graphics device (skipped under
// -nographics). Works under Built-in and URP.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace UnityMCP.Tests
{
    public class VisualToolsTests
    {
        private const int W = 256;
        private const int H = 144;

        private Scene _scene;
        private string _id;
        private string _dirRel;
        private GameObject _camGo;
        private GameObject _cube;
        private GameObject _floor;
        private GameObject _lightGo;

        private string CamPath => "/" + _camGo.name;
        private string CubePath => "/" + _cube.name;

        [SetUp]
        public void SetUp()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("Rendering tests need a graphics device (do not pass -nographics).");

            // A fresh, clean scene (same convention as PrefabAuthoringTests): additive
            // scenes are refused while an untitled scene is loaded, and earlier tests
            // may leave that untitled scene dirty.
            _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            _id = Guid.NewGuid().ToString("N").Substring(0, 8);
            _dirRel = "Temp/UnityMCPTests/Visual_" + _id;

            _camGo = new GameObject("VTCam_" + _id);
            var cam = _camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.12f, 0.14f, 0.2f, 1f);
            cam.transform.position = new Vector3(0f, 1.5f, -5f);
            cam.transform.LookAt(new Vector3(0f, 0f, 0f));
            cam.fieldOfView = 50f;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 50f;
            cam.enabled = false;

            _lightGo = new GameObject("VTLight_" + _id);
            var light = _lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.2f;
            light.shadows = LightShadows.Hard;
            _lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

            _floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            _floor.name = "VTFloor_" + _id;
            _floor.transform.position = new Vector3(0f, -0.5f, 0f);

            _cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _cube.name = "VTCube_" + _id;
            _cube.transform.position = Vector3.zero;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var go in new[] { _cube, _floor, _lightGo, _camGo })
                if (go != null) UnityEngine.Object.DestroyImmediate(go);
            try
            {
                var full = Path.Combine(Path.GetDirectoryName(Application.dataPath), _dirRel ?? "__none__");
                if (Directory.Exists(full)) Directory.Delete(full, true);
            }
            catch { }
        }

        private static Dictionary<string, object> Exec(string tool, Dictionary<string, object> args)
        {
            var result = ToolRegistry.Execute(tool, args) as Dictionary<string, object>;
            Assert.IsNotNull(result, tool + " returned no dictionary");
            return result;
        }

        private static void AssertOk(Dictionary<string, object> r)
        {
            if (ToolError.IsError(r, out var code))
                Assert.Fail($"[{code}] {r["error"]}");
        }

        private Dictionary<string, object> Args(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        // ─── visual_baseline round trip ──────────────────────────────────

        [Test]
        public void Baseline_SaveCheckPass_ThenSceneChangeFails()
        {
            var save = Exec("visual_baseline", Args("action", "save", "name", "cube_view", "dir", _dirRel, "camera", CamPath, "width", (double)W, "height", (double)H));
            AssertOk(save);
            Assert.IsTrue(File.Exists((string)save["savedTo"]), "baseline png");
            Assert.IsTrue(File.Exists((string)save["sidecar"]), "sidecar json");
            Assert.AreEqual(W, save["width"]);

            var pass = Exec("visual_baseline", Args("action", "check", "name", "cube_view", "dir", _dirRel));
            AssertOk(pass);
            Assert.AreEqual(true, pass["pass"], "unchanged scene passes: " + MiniJSON.Serialize(pass));
            Assert.IsFalse(pass.ContainsKey("image"), "no inline image on pass by default");
            Assert.AreEqual(0, ((List<object>)pass["environmentWarnings"]).Count);

            // Change the scene: move and recolour the cube.
            _cube.transform.position = new Vector3(1.2f, 0.3f, 0f);
            var fail = Exec("visual_baseline", Args("action", "check", "name", "cube_view", "dir", _dirRel));
            AssertOk(fail);
            Assert.AreEqual(false, fail["pass"]);
            Assert.AreEqual("fail", fail["verdict"]);
            Assert.Greater(Convert.ToDouble(fail["mismatchPercent"]), 0.1);
            Assert.Greater(((List<object>)fail["boxes"]).Count, 0);
            Assert.IsTrue(File.Exists((string)fail["diffPath"]), "diff written on failure");
            Assert.IsTrue(File.Exists((string)fail["actualPath"]), "actual written on failure");
            Assert.IsTrue(fail.ContainsKey("image"), "diff inline on failure");

            var list = Exec("visual_baseline", Args("action", "list", "dir", _dirRel));
            AssertOk(list);
            Assert.AreEqual(1, list["count"]);

            var refused = Exec("visual_baseline", Args("action", "delete", "name", "cube_view", "dir", _dirRel));
            Assert.IsTrue(ToolError.IsError(refused, out var code));
            Assert.AreEqual(ToolErrorCodes.ConfirmRequired, code);
            Assert.IsTrue(File.Exists((string)save["savedTo"]), "refused delete keeps files");

            var deleted = Exec("visual_baseline", Args("action", "delete", "name", "cube_view", "dir", _dirRel, "confirm", true));
            AssertOk(deleted);
            Assert.IsFalse(File.Exists((string)save["savedTo"]));
            Assert.IsFalse(File.Exists((string)save["sidecar"]));
        }

        [Test]
        public void Baseline_RejectsUnsafeNamesAndDirs_AndRefusesSilentOverwrite()
        {
            var bad = Exec("visual_baseline", Args("action", "save", "name", "../escape", "dir", _dirRel, "camera", CamPath));
            Assert.IsTrue(ToolError.IsError(bad, out var c1));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, c1);

            var outside = Exec("visual_baseline", Args("action", "list", "dir", "../outside"));
            Assert.IsTrue(ToolError.IsError(outside, out var c2));
            Assert.AreEqual(ToolErrorCodes.PathOutsideRoot, c2);

            AssertOk(Exec("visual_baseline", Args("action", "save", "name", "dup", "dir", _dirRel, "camera", CamPath, "width", 64.0, "height", 36.0)));
            var again = Exec("visual_baseline", Args("action", "save", "name", "dup", "dir", _dirRel, "camera", CamPath, "width", 64.0, "height", 36.0));
            Assert.IsTrue(ToolError.IsError(again, out var c3));
            Assert.AreEqual(ToolErrorCodes.ConfirmRequired, c3);
            AssertOk(Exec("visual_baseline", Args("action", "save", "name", "dup", "dir", _dirRel, "camera", CamPath, "width", 64.0, "height", 36.0, "overwrite", true)));
        }

        // ─── visual_compare ──────────────────────────────────────────────

        [Test]
        public void Compare_TwoCapturesOfTheSameCamera_AreIdentical_AndFilesCanBeCompared()
        {
            var spec = Args("camera", CamPath, "width", (double)W, "height", (double)H);
            var r = Exec("visual_compare", Args("a", spec, "b", new Dictionary<string, object>(spec)));
            AssertOk(r);
            Assert.AreEqual(0L, r["mismatchedPixels"], MiniJSON.Serialize(r));
            Assert.IsTrue(r.ContainsKey("image"), "inline diff without outputPath");

            // Save a baseline, move the cube, compare the saved file against a fresh capture.
            var save = Exec("visual_baseline", Args("action", "save", "name", "file_cmp", "dir", _dirRel, "camera", CamPath, "width", (double)W, "height", (double)H));
            AssertOk(save);
            _cube.transform.position = new Vector3(-1f, 0f, 0f);
            var outPath = _dirRel + "/cmp.diff.png";
            var r2 = Exec("visual_compare", Args("a", save["savedTo"], "b", spec, "outputPath", outPath, "diffStyle", "heatmap"));
            AssertOk(r2);
            Assert.Greater(Convert.ToInt64(r2["mismatchedPixels"]), 0L);
            Assert.IsTrue(File.Exists((string)r2["savedTo"]));
            Assert.IsFalse(r2.ContainsKey("image"), "outputPath without includeInlineImage → no inline copy");

            var mismatch = Exec("visual_compare", Args("a", save["savedTo"], "b", Args("camera", CamPath, "width", 128.0, "height", 72.0)));
            Assert.IsTrue(ToolError.IsError(mismatch, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
            var fitted = Exec("visual_compare", Args("a", save["savedTo"], "b", Args("camera", CamPath, "width", 128.0, "height", 72.0), "resize", "fit"));
            AssertOk(fitted);
        }

        // ─── capture_ab ──────────────────────────────────────────────────

        [Test]
        public void CaptureAB_Hide_FindsTheCube_AndRestoresEverything()
        {
            var renderer = _cube.GetComponent<Renderer>();
            var dirtyBefore = _scene.isDirty;
            Assume.That(dirtyBefore, Is.False, "fixture objects created via script leave a fresh scene clean");

            var r = Exec("capture_ab", Args("target", CubePath, "camera", CamPath, "width", (double)W, "height", (double)H, "noiseFloor", true));
            AssertOk(r);
            var footprint = (Dictionary<string, object>)r["footprint"];
            Assert.Greater(Convert.ToInt64(footprint["pixels"]), 0L, MiniJSON.Serialize(r));
            Assert.IsNotNull(footprint["bounds"]);
            Assert.AreEqual(true, r["visible"]);
            Assert.IsTrue(r.ContainsKey("noiseFloor"));
            var projected = (Dictionary<string, object>)r["projectedBounds"];
            Assert.AreEqual(true, projected["onScreen"]);

            Assert.IsTrue(renderer.enabled, "renderer still enabled");
            Assert.IsFalse(renderer.forceRenderingOff, "forceRenderingOff restored");
            Assert.IsTrue(_cube.activeSelf);
            Assert.AreEqual(dirtyBefore, _scene.isDirty, "capture_ab must not dirty the scene");
        }

        [Test]
        public void CaptureAB_Isolate_ShowsOnlyTheTarget_AndOffscreenTargetIsInvisible()
        {
            var floorRenderer = _floor.GetComponent<Renderer>();
            var r = Exec("capture_ab", Args("target", CubePath, "mode", "isolate", "camera", CamPath, "width", (double)W, "height", (double)H));
            AssertOk(r);
            Assert.Greater(Convert.ToInt64(((Dictionary<string, object>)r["footprint"])["pixels"]), 0L);
            Assert.AreEqual("with", r["output"]);
            Assert.GreaterOrEqual(Convert.ToInt32(r["renderersToggled"]), 1, "the floor was hidden");
            Assert.IsFalse(floorRenderer.forceRenderingOff, "other renderers restored");
            Assert.IsFalse(_cube.GetComponent<Renderer>().forceRenderingOff);

            _cube.transform.position = new Vector3(0f, 0f, -20f); // behind the camera
            var hidden = Exec("capture_ab", Args("target", CubePath, "camera", CamPath, "width", (double)W, "height", (double)H));
            AssertOk(hidden);
            Assert.AreEqual(false, hidden["visible"]);
            Assert.AreEqual(0L, ((Dictionary<string, object>)hidden["footprint"])["pixels"]);
        }

        [Test]
        public void CaptureAB_RequiresATargetWithRenderers()
        {
            var r = Exec("capture_ab", Args("target", CamPath, "camera", CamPath));
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
            var missing = Exec("capture_ab", Args("target", "/NoSuchObject_" + _id, "camera", CamPath));
            Assert.IsTrue(ToolError.IsError(missing, out var code2));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, code2);
        }

        // ─── capture_buffers ─────────────────────────────────────────────

        [Test]
        public void CaptureBuffers_ProduceDepthAndNormals_MotionIsNotSupported()
        {
            var basePath = _dirRel + "/buffers.png";
            var r = Exec("capture_buffers", Args("camera", CamPath, "width", (double)W, "height", (double)H,
                "buffers", new List<object> { "color", "depth", "normals", "motion" }, "outputPath", basePath, "includeInlineImage", true, "rawDepth", true));
            AssertOk(r);
            var entries = (List<object>)r["buffers"];
            Assert.AreEqual(4, entries.Count);

            Dictionary<string, object> Entry(string name) => (Dictionary<string, object>)entries.Find(e => (string)((Dictionary<string, object>)e)["buffer"] == name);

            var depth = Entry("depth");
            Assert.AreEqual("ok", depth["status"], MiniJSON.Serialize(depth));
            Assert.Greater(Convert.ToDouble(depth["coveragePercent"]), 1.0, "geometry covers part of the frame");
            var min = Convert.ToDouble(depth["minDepth"]);
            var max = Convert.ToDouble(depth["maxDepth"]);
            Assert.Greater(min, 0.1);
            Assert.Less(max, 50.0);
            Assert.Less(min, max);
            // The cube's centre is ~5.2 units from the camera; its front face is closer.
            Assert.That(Convert.ToDouble(depth["centerDepth"]), Is.InRange(3.5, 5.6));
            Assert.IsTrue(File.Exists((string)depth["savedTo"]));
            Assert.IsTrue(File.Exists((string)depth["rawDepthPath"]));

            var normals = Entry("normals");
            Assert.AreEqual("ok", normals["status"]);
            Assert.Greater(Convert.ToDouble(normals["coveragePercent"]), 1.0);

            Assert.AreEqual("ok", Entry("color")["status"]);

            var motion = Entry("motion");
            Assert.AreEqual("not_supported", motion["status"]);
            Assert.AreEqual(ToolErrorCodes.NotSupported, motion["code"]);

            Assert.AreEqual(3, r["produced"]);
            Assert.AreEqual(W * 3, r["stripWidth"]);
            Assert.IsTrue(r.ContainsKey("image"));

            // Depth and colour agree on where geometry is: a background pixel in the
            // depth buffer (top-left corner, sky) must be the camera's clear colour.
            var depthImg = VisualCapture.LoadImage((string)depth["savedTo"], out _);
            Assert.AreEqual(0, depthImg.Pixels[0].r, "top-left is empty space in depth");
            Assert.Greater(depthImg.Pixels[(H / 2) * W + W / 2].r, 0, "image centre hits the cube");
        }

#if UNITY_MCP_HAS_TERRAIN
        [Test]
        public void CaptureBuffers_DrawTerrainHeightmaps_NotSilentlyDropped()
        {
            // Terrain only: no other geometry, so any coverage comes from the terrain.
            UnityEngine.Object.DestroyImmediate(_cube);
            UnityEngine.Object.DestroyImmediate(_floor);
            _cube = _floor = null;

            var td = new TerrainData { heightmapResolution = 33 };
            td.size = new Vector3(20f, 4f, 20f);
            var heights = new float[33, 33];
            for (var z = 0; z < 33; z++) for (var x = 0; x < 33; x++) heights[z, x] = 0.25f + 0.25f * Mathf.Sin(x * 0.3f);
            td.SetHeights(0, 0, heights);
            var terrainGo = Terrain.CreateTerrainGameObject(td);
            terrainGo.name = "VTTerrain_" + _id;
            terrainGo.transform.position = new Vector3(-10f, -2f, -3f);
            try
            {
                var r = Exec("capture_buffers", Args("camera", CamPath, "width", (double)W, "height", (double)H,
                    "buffers", new List<object> { "depth", "normals" }));
                AssertOk(r);
                foreach (Dictionary<string, object> entry in (List<object>)r["buffers"])
                {
                    Assert.AreEqual("ok", entry["status"], MiniJSON.Serialize(entry));
                    Assert.AreEqual(1, entry["drawnTerrains"], MiniJSON.Serialize(entry));
                    Assert.Greater(Convert.ToDouble(entry["coveragePercent"]), 5.0, "the terrain covers the lower part of the frame");
                    if (entry.TryGetValue("skippedRenderers", out var sk))
                        Assert.IsFalse(((Dictionary<string, object>)sk).ContainsKey("Terrain"), "a drawn terrain is not also skipped");
                }

                // The temporary heightmap mesh: n*n vertices, heights within the terrain's size.
                var mesh = RenderBufferCapture.BuildTerrainMesh(td, 17);
                try
                {
                    Assert.AreEqual(17 * 17, mesh.vertexCount);
                    Assert.That(mesh.bounds.max.y, Is.LessThanOrEqualTo(4.01f));
                    Assert.That(mesh.bounds.size.x, Is.EqualTo(20f).Within(0.01f));
                }
                finally { UnityEngine.Object.DestroyImmediate(mesh); }

                // A terrain that would be visible but cannot be drawn is reported with a reason.
                terrainGo.GetComponent<Terrain>().terrainData = null;
                var r2 = Exec("capture_buffers", Args("camera", CamPath, "width", (double)W, "height", (double)H, "buffers", new List<object> { "depth" }));
                AssertOk(r2);
                var e2 = (Dictionary<string, object>)((List<object>)r2["buffers"])[0];
                Assert.AreEqual(0, e2["drawnTerrains"]);
                Assert.AreEqual(1, ((Dictionary<string, object>)e2["skippedRenderers"])["Terrain"], MiniJSON.Serialize(e2));
                StringAssert.Contains("TerrainData", (string)((Dictionary<string, object>)e2["skippedReasons"])["Terrain"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(terrainGo);
                UnityEngine.Object.DestroyImmediate(td);
            }
        }
#endif

        // ─── determinism ─────────────────────────────────────────────────

        [Test]
        public void Determinism_PureVerdicts()
        {
            Assert.IsTrue(VisualCapture.IsDeterministic(false, false, 0));
            Assert.IsFalse(VisualCapture.IsDeterministic(false, false, 1), "edit mode with a live particle system");
            Assert.IsFalse(VisualCapture.IsDeterministic(true, false, 0), "running play mode");
            Assert.IsTrue(VisualCapture.IsDeterministic(true, true, 0));

            Assert.IsTrue(VisualCapture.IsParticleSystemLive(true, false, false));
            Assert.IsTrue(VisualCapture.IsParticleSystemLive(false, false, true));
            Assert.IsFalse(VisualCapture.IsParticleSystemLive(true, true, true), "paused");
            Assert.IsFalse(VisualCapture.IsParticleSystemLive(false, false, false), "stopped");

            Assert.IsTrue(VisualCapture.IsVisualEffectLive(true, true, false, 1f));
            Assert.IsFalse(VisualCapture.IsVisualEffectLive(true, true, true, 1f), "paused");
            Assert.IsFalse(VisualCapture.IsVisualEffectLive(true, true, false, 0f), "playRate 0");
            Assert.IsFalse(VisualCapture.IsVisualEffectLive(false, true, false, 1f), "disabled");
            Assert.IsFalse(VisualCapture.IsVisualEffectLive(true, false, false, 1f), "no asset");
        }

#if UNITY_MCP_HAS_PARTICLESYSTEM
        [Test]
        public void Baseline_PlayingParticleSystem_MakesTheCaptureNondeterministic()
        {
            Assume.That(VisualCapture.Determinism(null)["deterministic"], Is.EqualTo(true), "the fresh scene starts deterministic");
            var psGo = new GameObject("VTParticles_" + _id);
            try
            {
                var ps = psGo.AddComponent<ParticleSystem>();
                ps.Play(true);
                Assume.That(ps.isPlaying || ps.isEmitting, "ParticleSystem.Play() in edit mode marks it playing");

                var save = Exec("visual_baseline", Args("action", "save", "name", "particles", "dir", _dirRel, "camera", CamPath, "width", 64.0, "height", 36.0));
                AssertOk(save);
                var det = (Dictionary<string, object>)save["determinism"];
                Assert.AreEqual(false, det["deterministic"], MiniJSON.Serialize(det));
                var sources = (List<object>)det["nondeterministicSources"];
                Assert.IsTrue(sources.Exists(s => (string)((Dictionary<string, object>)s)["hierarchyPath"] == "/" + psGo.name), MiniJSON.Serialize(sources));
                Assert.AreEqual("ParticleSystem", ((Dictionary<string, object>)sources[0])["kind"]);
                StringAssert.Contains("Simulate", (string)det["advice"]);

                var check = Exec("visual_baseline", Args("action", "check", "name", "particles", "dir", _dirRel));
                AssertOk(check);
                Assert.AreEqual(false, ((Dictionary<string, object>)check["determinism"])["deterministic"]);

                ps.Pause(true);
                Assert.AreEqual(true, VisualCapture.Determinism(null)["deterministic"], "a paused particle system is frozen");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(psGo);
            }
        }
#endif

        // ─── baseline store hygiene ──────────────────────────────────────

        [Test]
        public void Baseline_ForeignJsonIsNotABaseline_AndLegacySidecarsStillList()
        {
            var full = Path.Combine(Path.GetDirectoryName(Application.dataPath), _dirRel);
            Directory.CreateDirectory(full);
            var foreign = Path.Combine(full, "settings.json");
            File.WriteAllText(foreign, "{\"foo\": 1, \"capture\": {}}");
            File.WriteAllText(Path.Combine(full, "legacy.json"),
                "{\"formatVersion\": 1, \"name\": \"legacy\", \"capture\": {\"view\": \"scene\", \"source\": \"camera\", \"width\": 64, \"height\": 36}, \"image\": {\"width\": 64, \"height\": 36}}");

            var save = Exec("visual_baseline", Args("action", "save", "name", "real", "dir", _dirRel, "camera", CamPath, "width", 64.0, "height", 36.0));
            AssertOk(save);
            var sidecar = VisualBaselineStore.ReadSidecar((string)save["sidecar"]);
            Assert.AreEqual(VisualBaselineStore.Schema, sidecar["schema"]);

            var list = Exec("visual_baseline", Args("action", "list", "dir", _dirRel));
            AssertOk(list);
            var names = ((List<object>)list["baselines"]).ConvertAll(b => (string)((Dictionary<string, object>)b)["name"]);
            CollectionAssert.AreEquivalent(new[] { "legacy", "real" }, names, MiniJSON.Serialize(list));

            var check = Exec("visual_baseline", Args("action", "check", "name", "settings", "dir", _dirRel));
            Assert.IsTrue(ToolError.IsError(check, out var c1));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, c1);

            var overwrite = Exec("visual_baseline", Args("action", "save", "name", "settings", "dir", _dirRel, "camera", CamPath, "width", 64.0, "height", 36.0, "overwrite", true));
            Assert.IsTrue(ToolError.IsError(overwrite, out var c2), "never overwrite a foreign json");
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, c2);

            var delete = Exec("visual_baseline", Args("action", "delete", "name", "settings", "dir", _dirRel, "confirm", true));
            Assert.IsTrue(ToolError.IsError(delete, out var c3));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, c3);
            Assert.AreEqual("{\"foo\": 1, \"capture\": {}}", File.ReadAllText(foreign), "foreign json untouched");

            Assert.IsFalse(VisualBaselineStore.IsBaselineSidecar(null));
            Assert.IsFalse(VisualBaselineStore.IsBaselineSidecar(new Dictionary<string, object> { { "schema", "something/else@1" }, { "formatVersion", 1.0 } }));
        }

        [TestCase("Library/VisualBaselines")]
        [TestCase("library")]
        [TestCase("ProjectSettings/x")]
        [TestCase("Packages/com.example/baselines")]
        [TestCase("Temp/../Library/x")]
        [TestCase("../outside")]
        [TestCase("C:/Windows/Temp/baselines")]
        [TestCase("/outside/baselines")]
        public void Baseline_DirOutsideProjectOrInUnityManagedFolders_IsRefused(string dir)
        {
            if (dir.StartsWith("C:") && Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("A drive path is absolute on Windows only.");
            var r = Exec("visual_baseline", Args("action", "list", "dir", dir));
            Assert.IsTrue(ToolError.IsError(r, out var code), MiniJSON.Serialize(r));
            Assert.AreEqual(ToolErrorCodes.PathOutsideRoot, code);
        }

        [Test]
        public void Baseline_ReservedDirMatching_IsPure()
        {
            Assert.IsTrue(VisualBaselineStore.IsReservedDir("Library", out var root));
            Assert.AreEqual("Library", root);
            Assert.IsTrue(VisualBaselineStore.IsReservedDir("packages/a/b", out _));
            Assert.IsFalse(VisualBaselineStore.IsReservedDir("VisualBaselines", out _));
            Assert.IsFalse(VisualBaselineStore.IsReservedDir("Tests/Library", out _), "only top-level folders are reserved");
            Assert.IsFalse(VisualBaselineStore.IsReservedDir("LibraryShots", out _));
        }
    }
}

#endif
