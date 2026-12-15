// ViewToolsTests — get_selection reports project assets as well as scene
// objects; capture_multi_angle reports focus ids/names it could not resolve
// (and refuses when none resolve) instead of silently framing everything.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP.Tests
{
    public class ViewToolsTests
    {
        private string _folder;
        private GameObject _go;
        private UnityEngine.Object[] _previousSelection;

        [SetUp]
        public void SetUp()
        {
            _previousSelection = Selection.objects;
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var id = Guid.NewGuid().ToString("N").Substring(0, 8);
            _folder = "Assets/__UnityMcpTests_View_" + id;
            AssetDatabase.CreateFolder("Assets", "__UnityMcpTests_View_" + id);
            _go = new GameObject("VwSel_" + id);
        }

        [TearDown]
        public void TearDown()
        {
            try { Selection.objects = _previousSelection ?? new UnityEngine.Object[0]; } catch { }
            if (_go != null) UnityEngine.Object.DestroyImmediate(_go);
            if (!string.IsNullOrEmpty(_folder) && AssetDatabase.IsValidFolder(_folder)) AssetDatabase.DeleteAsset(_folder);
        }

        private static Dictionary<string, object> Exec(string tool, Dictionary<string, object> args)
        {
            var result = ToolRegistry.Execute(tool, args) as Dictionary<string, object>;
            Assert.IsNotNull(result, tool + " returned no dictionary");
            return result;
        }

        // ─── get_selection ───────────────────────────────────────────────

        [Test]
        public void GetSelection_IncludesSelectedAssets_AlongsideSceneObjects()
        {
            var clipPath = _folder + "/SelClip.anim";
            AssetDatabase.CreateAsset(new AnimationClip(), clipPath);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            Assert.IsNotNull(clip);
            var folderAsset = AssetDatabase.LoadAssetAtPath<DefaultAsset>(_folder);

            Selection.objects = new UnityEngine.Object[] { _go, clip, folderAsset };
            var r = Exec("get_selection", new Dictionary<string, object>());
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));

            // Scene objects: legacy shape kept.
            Assert.AreEqual(1, r["count"], MiniJSON.Serialize(r));
            var scene = (Dictionary<string, object>)((List<object>)r["selection"])[0];
            Assert.AreEqual(_go.name, scene["name"]);
            Assert.AreEqual(_go.name, scene["path"]);
            Assert.IsTrue(scene.ContainsKey("instanceId"));
            Assert.AreEqual("/" + _go.name, scene["hierarchyPath"]);

            // Assets: described with asset path + guid handles.
            Assert.AreEqual(2, r["assetCount"], MiniJSON.Serialize(r));
            Assert.AreEqual(3, r["totalCount"]);
            var assets = (List<object>)r["assets"];
            var clipEntry = (Dictionary<string, object>)assets.Find(a => (string)((Dictionary<string, object>)a)["name"] == "SelClip");
            Assert.IsNotNull(clipEntry, MiniJSON.Serialize(assets));
            Assert.AreEqual(clipPath, clipEntry["assetPath"]);
            Assert.AreEqual(AssetDatabase.AssetPathToGUID(clipPath), clipEntry["guid"]);
            Assert.AreEqual("AnimationClip", clipEntry["type"]);
            var folderEntry = (Dictionary<string, object>)assets.Find(a => (string)((Dictionary<string, object>)a)["assetPath"] == _folder);
            Assert.IsNotNull(folderEntry, MiniJSON.Serialize(assets));
            Assert.AreEqual(true, folderEntry["isFolder"]);

            // Only an asset selected: the scene list is empty, the asset is still reported.
            Selection.objects = new UnityEngine.Object[] { clip };
            var onlyAsset = Exec("get_selection", new Dictionary<string, object>());
            Assert.AreEqual(0, onlyAsset["count"]);
            Assert.AreEqual(1, onlyAsset["assetCount"]);
            Assert.IsNull(onlyAsset["activeObject"], "activeObject stays the active scene GameObject's name");
            Assert.AreEqual(clipPath, ((Dictionary<string, object>)onlyAsset["active"])["assetPath"]);
        }

        // ─── capture_multi_angle ─────────────────────────────────────────

        [Test]
        public void CaptureMultiAngle_InvalidOrbit_IsRejectedBeforeRendering()
        {
            foreach (var invalid in new[] {
                new Dictionary<string, object> { { "azimuths", new List<object>() } },
                new Dictionary<string, object> { { "azimuths", new List<object> { double.NaN } } },
                new Dictionary<string, object> { { "elevations", new List<object> { 91.0 } } },
                new Dictionary<string, object> { { "azimuths", new int[9] }, { "elevations", new int[8] } },
            })
            {
                var r = Exec("capture_multi_angle", invalid);
                Assert.IsTrue(ToolError.IsError(r, out var code));
                Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
            }
        }

        [Test]
        public void CaptureMultiAngle_RejectsOverflowBeforeRendering()
        {
            GameObject.CreatePrimitive(PrimitiveType.Cube).transform.SetParent(_go.transform, false);
            var result = Exec("capture_multi_angle", new Dictionary<string, object>
            {
                { "names", new List<object> { _go.name } }, { "padding", 3e38 }
            });
            Assert.IsTrue(ToolError.IsError(result, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void OrbitBoundsExcludeHiddenUnsupportedAndLowerLodChildren(bool isolated)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("Rendering needs a graphics device.");
            Renderer Cube(float x)
            {
                var child = GameObject.CreatePrimitive(PrimitiveType.Cube);
                child.transform.SetParent(_go.transform, false);
                child.transform.localPosition = Vector3.right * x;
                return child.GetComponent<Renderer>();
            }
            var subject = Cube(0);
            Cube(200).enabled = false;
            Cube(300).shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            var low = Cube(400);
            var group = _go.AddComponent<LODGroup>();
            group.SetLODs(new[] { new LOD(.4f, new[] { subject }), new LOD(.01f, new[] { low }) });
            var line = new GameObject("line").AddComponent<LineRenderer>();
            line.transform.SetParent(_go.transform, false);
            line.SetPositions(new[] { Vector3.right * 500, Vector3.right * 600 });
            var result = Exec("capture_multi_angle", new Dictionary<string, object>
            {
                { "names", new List<object> { _go.name } }, { "isolated", isolated },
                { "azimuths", new[] { 0 } }, { "width", 256 }, { "height", 256 }
            });
            Assert.IsFalse(ToolError.IsError(result, out _), MiniJSON.Serialize(result));
            Assert.AreEqual(0f, ((Dictionary<string, object>)result["framedCenter"])["x"]);
            Assert.AreEqual(1f, ((Dictionary<string, object>)result["framedSize"])["x"]);
            if (isolated) Assert.AreEqual(1, result["rendererCount"]);
        }

        [Test]
        public void CaptureMultiAngle_OrbitGrid_RendersCardinalAndPoleViewsInRequestedOrder()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("Rendering needs a graphics device.");
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.SetParent(_go.transform, false);
            cube.transform.localScale = new Vector3(4, 2, 1);
            var r = Exec("capture_multi_angle", new Dictionary<string, object>
            {
                { "names", new List<object> { _go.name } }, { "isolated", true },
                { "width", 384 }, { "height", 256 },
                { "azimuths", new List<object> { 0, 90, 360 } },
                { "elevations", new List<object> { 0, 90 } }
            });
            Assert.IsFalse(ToolError.IsError(r, out _), r.TryGetValue("error", out var error) ? error.ToString() : "");
            Assert.AreEqual(384, r["width"]);
            Assert.AreEqual(256, r["height"]);
            var texture = new Texture2D(2, 2);
            try
            {
                Assert.IsTrue(texture.LoadImage(Convert.FromBase64String((string)r["image"])));
                // Each 128px square has a solid background. Measure the silhouette
                // across its central scan lines to identify the visible cuboid faces.
                var pixels = texture.GetPixels32();
                (int width, int height) Silhouette(int col, int row)
                {
                    int x = col * 128, y = (1 - row) * 128, w = 0, h = 0;
                    var bg = pixels[y * texture.width + x];
                    for (var j = 0; j < 128; j++)
                    {
                        if (!pixels[(y + 64) * texture.width + x + j].Equals(bg)) w++;
                        if (!pixels[(y + j) * texture.width + x + 64].Equals(bg)) h++;
                    }
                    return (w, h);
                }
                var front = Silhouette(0, 0);
                var right = Silhouette(1, 0);
                var top = Silhouette(0, 1);
                Assert.Greater(front.width, front.height * 1.6f);
                Assert.Greater(right.height, right.width * 1.6f);
                Assert.Greater(top.width, top.height * 3f);
                Assert.AreEqual(front, Silhouette(2, 0));
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        [Test]
        public void CaptureMultiAngle_NoFocusResolves_IsObjectNotFound()
        {
            var r = Exec("capture_multi_angle", new Dictionary<string, object>
            {
                { "instanceIds", new List<object> { "987654321" } },
                { "names", new List<object> { "NoSuchObject_" + Guid.NewGuid().ToString("N") } },
            });
            Assert.IsTrue(ToolError.IsError(r, out var code), MiniJSON.Serialize(r));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, code);
            StringAssert.Contains("987654321", MiniJSON.Serialize(r));
        }

        [Test]
        public void CaptureMultiAngle_PartlyUnresolved_ReportsNotFoundAndArgWarnings()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("Rendering needs a graphics device (do not pass -nographics).");
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.SetParent(_go.transform, false);
            var bogus = "NoSuchObject_" + Guid.NewGuid().ToString("N").Substring(0, 8);

            var r = Exec("capture_multi_angle", new Dictionary<string, object>
            {
                { "names", new List<object> { _go.name, bogus } },
                { "instanceIds", new List<object> { "987654321" } },
                { "width", 256.0 },
                { "height", 256.0 },
            });
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.AreEqual(1, r["framedObjects"]);
            var notFound = (List<object>)r["notFound"];
            CollectionAssert.AreEquivalent(new object[] { "name:" + bogus, "instanceId:987654321" }, notFound);
            var warnings = (List<object>)r["argWarnings"];
            Assert.AreEqual(1, warnings.Count);
            StringAssert.Contains(bogus, (string)warnings[0]);
        }
    }
}

#endif
