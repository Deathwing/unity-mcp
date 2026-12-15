#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class VisualPickToolsTests
    {
        private readonly List<Object> owned = new List<Object>();

        [TearDown]
        public void DestroyFixtures()
        {
            for (var index = owned.Count - 1; index >= 0; index--)
                if (owned[index] != null) Object.DestroyImmediate(owned[index]);
            owned.Clear();
        }

        [Test]
        public void InvalidCoordinatesAndImageSourcesAreRejectedBeforeRendering()
        {
            Assert.AreEqual("INVALID_ARGS", Call(D())["code"]);
            Assert.AreEqual("INVALID_ARGS", Call(D(("pixel", D(("x", .5), ("y", 1)))))["code"]);
            Assert.AreEqual("INVALID_ARGS", Call(D(("width", 1025), ("pixel", D(("x", 0), ("y", 0)))))["code"]);
            Assert.AreEqual("INVALID_ARGS", Call(D(("width", 16), ("region", D(("x", 15), ("y", 0), ("width", 2), ("height", 2)))))["code"]);
            Assert.AreEqual("INVALID_ARGS", Call(D(("captureId", "old"), ("width", 16)))["code"]);
            Assert.AreEqual("OBJECT_NOT_FOUND", Call(D(("captureId", "old"), ("pixel", D(("x", 0), ("y", 0)))))["code"]);
            Assert.AreEqual("NOT_SUPPORTED", Call(D(("source", "screen")))["code"]);
        }

        [Test]
        public void PairedPngAndIdsUseTopLeftPixelsAndPreserveOcclusionAndMaterialSlots()
        {
            RequireGraphics();
            var camera = CreateCamera();
            var red = CreateMaterial("Red", Color.red);
            var green = CreateMaterial("Green", Color.green);
            var blue = CreateMaterial("Blue", Color.blue);
            var front = CreateQuads("Foreground", 4, new[] { new Vector2(-1.5f, 1), new Vector2(1.5f, -1) }, red, green);
            CreateQuads("Occluded", 8, new[] { new Vector2(-1.5f, 1) }, blue);
            var target = Keep(new RenderTexture(32, 32, 24));
            var previousActive = RenderTexture.active;
            string captureId;
            try
            {
                camera.targetTexture = target;
                RenderTexture.active = target;
                var capture = Success(D(("action", "capture"), ("camera", Handle(camera)), ("width", 96), ("height", 64)));
                Assert.AreSame(target, camera.targetTexture);
                Assert.AreSame(target, RenderTexture.active);
                captureId = (string)capture["captureId"];
                var png = Keep(new Texture2D(2, 2));
                Assert.IsTrue(png.LoadImage(Convert.FromBase64String((string)capture["image"])));
                Assert.AreEqual(96, png.width);
                Assert.AreEqual(64, png.height);
                var upperLeft = png.GetPixel(24, png.height - 1 - 16);
                var lowerRight = png.GetPixel(72, png.height - 1 - 48);
                Assert.Greater(upperLeft.r, upperLeft.g + .3f);
                Assert.Greater(lowerRight.g, lowerRight.r + .3f);
            }
            finally
            {
                RenderTexture.active = previousActive;
                camera.targetTexture = null;
            }

            var left = OnlyHit(PickPixel(captureId, 24, 16));
            Assert.AreEqual("/Foreground", ((Map)left["gameObject"])["hierarchyPath"]);
            Assert.AreEqual(Handle(front), ((Map)left["renderer"])["instanceId"]);
            Assert.AreEqual(0, left["submeshIndex"]);
            Assert.AreEqual(0, left["materialSlot"]);
            Assert.AreEqual("Red", ((Map)left["material"])["name"]);
            var sample = (Map)left["sample"];
            var world = (Map)sample["worldPosition"];
            Assert.That((double)sample["eyeDepth"], Is.EqualTo(4).Within(.0001));
            Assert.That((double)world["z"], Is.EqualTo(4).Within(.0001));
            Assert.That((double)world["x"], Is.EqualTo(-1.46875).Within(.001));
            Assert.That((double)world["y"], Is.EqualTo(.96875).Within(.001));

            var right = OnlyHit(PickPixel(captureId, 72, 48));
            Assert.AreEqual(1, right["submeshIndex"]);
            Assert.AreEqual(1, right["materialSlot"]);
            Assert.AreEqual("Green", ((Map)right["material"])["name"]);
            var empty = PickPixel(captureId, 2, 2);
            Assert.AreEqual(0, empty["hitCount"]);
            Assert.AreEqual(1, empty["backgroundPixels"]);
            var region = Success(D(("captureId", captureId),
                ("region", D(("x", 0), ("y", 0), ("width", 96), ("height", 64))), ("maxHits", 1)));
            Assert.AreEqual(2, region["hitCount"]);
            Assert.AreEqual(true, region["truncated"]);
            Assert.Greater((int)region["backgroundPixels"], 0);
            var regionHit = OnlyHit(region);
            Assert.Greater((int)regionHit["pixelCount"], 1);
            Assert.That((double)regionHit["coverage"], Is.EqualTo((int)regionHit["pixelCount"] / 6144.0));

            front.name = "Renamed";
            front.transform.position += Vector3.right * 100;
            Assert.AreEqual("/Foreground", ((Map)OnlyHit(PickPixel(captureId, 24, 16))["gameObject"])["hierarchyPath"]);
            var fresh = OnlyHit(Success(D(("camera", Handle(camera)), ("width", 96), ("height", 64),
                ("pixel", D(("x", 24), ("y", 16))))));
            Assert.AreEqual("/Occluded", ((Map)fresh["gameObject"])["hierarchyPath"]);
        }

        [Test]
        public void TransparentFrontSlotIsSkippedAndPrefabAncestryIsReported()
        {
            RequireGraphics();
            var camera = CreateCamera();
            var transparent = CreateMaterial("Transparent", Color.clear);
            transparent.renderQueue = (int)RenderQueue.Transparent;
            CreateQuads("TransparentFront", 2, new[] { Vector2.zero }, transparent);

            var root = Keep(new GameObject("VisualPickPrefab"));
            var child = GameObject.CreatePrimitive(PrimitiveType.Cube);
            child.name = "Mesh";
            child.layer = 31;
            child.transform.SetParent(root.transform, false);
            child.transform.localPosition = Vector3.forward * 5;
            // The built-in cube mesh and default material survive prefab serialization.
            var path = "Assets/VisualPickPrefab-" + Guid.NewGuid().ToString("N") + ".prefab";
            GameObject instance = null;
            try
            {
                var asset = PrefabUtility.SaveAsPrefabAsset(root, path);
                Assert.IsNotNull(asset);
                Object.DestroyImmediate(root);
                instance = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                Assert.IsNotNull(instance);
                var answer = Success(D(("camera", Handle(camera)), ("width", 64), ("height", 64),
                    ("pixel", D(("x", 32), ("y", 32)))));
                var hit = OnlyHit(answer);
                Assert.AreEqual("/" + instance.name + "/Mesh", ((Map)hit["gameObject"])["hierarchyPath"]);
                var prefab = (Map)hit["prefab"];
                Assert.AreEqual(path, prefab["assetPath"]);
                Assert.AreEqual(Handle(instance), ((Map)prefab["instanceRoot"])["instanceId"]);
                Assert.AreEqual("Mesh", ((Map)prefab["sourceObject"])["name"]);
                Assert.AreEqual(1, ((Dictionary<string, int>)answer["skipped"])["transparentMaterialSlots"]);
            }
            finally
            {
                if (instance != null) Object.DestroyImmediate(instance);
                AssetDatabase.DeleteAsset(path);
            }
        }

        private static void RequireGraphics()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null ||
                !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat) ||
                !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
                Assert.Ignore("The visual picking tests need a graphics device with a readable RGBA float render target.");
        }

        private Camera CreateCamera()
        {
            var camera = Keep(new GameObject("Visual Pick Camera")).AddComponent<Camera>();
            camera.enabled = false;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.orthographic = true;
            camera.orthographicSize = 2;
            camera.cullingMask = 1 << 31;
            return camera;
        }

        private Material CreateMaterial(string name, Color color)
        {
            var shader = Shader.Find("Unlit/Color");
            Assert.IsNotNull(shader);
            return Keep(new Material(shader) { name = name, color = color });
        }

        private MeshRenderer CreateQuads(string name, float depth, Vector2[] centers, params Material[] materials)
        {
            var mesh = Keep(new Mesh());
            var vertices = new List<Vector3>();
            foreach (var center in centers)
            {
                vertices.Add(new Vector3(center.x - .5f, center.y - .5f, 0));
                vertices.Add(new Vector3(center.x - .5f, center.y + .5f, 0));
                vertices.Add(new Vector3(center.x + .5f, center.y + .5f, 0));
                vertices.Add(new Vector3(center.x + .5f, center.y - .5f, 0));
            }
            mesh.SetVertices(vertices);
            mesh.subMeshCount = centers.Length;
            for (var index = 0; index < centers.Length; index++)
            {
                var start = index * 4;
                mesh.SetTriangles(new[] { start, start + 1, start + 2, start, start + 2, start + 3 }, index);
            }
            var go = Keep(new GameObject(name));
            go.layer = 31;
            go.transform.position = Vector3.forward * depth;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = materials;
            return renderer;
        }

        private T Keep<T>(T value) where T : Object
        {
            owned.Add(value);
            return value;
        }

        private static string Handle(Object value) => ToolRegistry.GetObjectId(value);
        private static Map Call(Map args) => (Map)VisualPickTools.Pick(args);
        private static Map PickPixel(string captureId, int x, int y) =>
            Success(D(("captureId", captureId), ("pixel", D(("x", x), ("y", y)))));

        private static Map Success(Map args)
        {
            var result = Call(args);
            Assert.IsFalse(result.ContainsKey("error"), MiniJSON.Serialize(result));
            return result;
        }

        private static Map OnlyHit(Map result)
        {
            var hits = (List<object>)result["hits"];
            Assert.AreEqual(1, hits.Count, MiniJSON.Serialize(result));
            return (Map)hits[0];
        }
    }
}
#endif
