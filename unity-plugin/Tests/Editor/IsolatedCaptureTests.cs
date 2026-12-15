using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UnityMCP.Tests
{
    public class IsolatedCaptureTests
    {
        [Test]
        public void CopiesUnmaskedSpriteAppearanceAndSkipsMaskDependentSprites()
        {
            var root = new GameObject("Sign");
            var texture = new Texture2D(8, 8);
            var image = Sprite.Create(texture, new Rect(0, 0, 8, 8), new Vector2(.5f, .5f), 8, 0, SpriteMeshType.FullRect);
            try
            {
                var source = root.AddComponent<SpriteRenderer>();
                source.sprite = image;
                source.color = Color.magenta;
                source.flipX = true;
                source.sortingOrder = 9;
                source.drawMode = SpriteDrawMode.Tiled;
                source.size = new Vector2(4, 2);
                var masked = new GameObject("Masked");
                masked.transform.SetParent(root.transform, false);
                var maskDependent = masked.AddComponent<SpriteRenderer>();
                maskDependent.sprite = image;
                maskDependent.maskInteraction = SpriteMaskInteraction.VisibleInsideMask;
                using (var preview = IsolatedCapture.Create(new[] { root }))
                {
                    Assert.AreEqual(1, preview.RendererCount);
                    Assert.AreEqual(1, preview.SkippedRendererCount);
                    var copy = preview.Camera.scene.GetRootGameObjects()
                        .SelectMany(r => r.GetComponentsInChildren<SpriteRenderer>()).Single();
                    Assert.AreSame(image, copy.sprite);
                    Assert.AreEqual(source.color, copy.color);
                    Assert.IsTrue(copy.flipX);
                    Assert.AreEqual(9, copy.sortingOrder);
                    Assert.AreEqual(SpriteDrawMode.Tiled, copy.drawMode);
                    Assert.AreEqual(source.size, copy.size);
                }
            }
            finally
            {
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(image);
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void BakesCurrentSkinPoseAndReleasesTemporaryMesh()
        {
            var root = new GameObject("Skinned subject");
            var mesh = new Mesh();
            try
            {
                var skin = root.AddComponent<SkinnedMeshRenderer>();
                var bone = new GameObject("Bone").transform;
                bone.SetParent(root.transform, false);
                mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
                mesh.triangles = new[] { 0, 1, 2 };
                mesh.bindposes = new[] { Matrix4x4.identity };
                var weight = new BoneWeight { boneIndex0 = 0, weight0 = 1f };
                mesh.boneWeights = new[] { weight, weight, weight };
                skin.bones = new[] { bone };
                skin.sharedMesh = mesh;
                bone.localPosition = Vector3.right;
                Mesh baked;
                using (var preview = IsolatedCapture.Create(new[] { root }))
                {
                    Assert.AreEqual(1, preview.RendererCount);
                    baked = preview.Camera.scene.GetRootGameObjects()
                        .SelectMany(r => r.GetComponentsInChildren<MeshFilter>()).Single().sharedMesh;
                    Assert.AreNotSame(mesh, baked);
                    Assert.That(Vector3.Distance(Vector3.right, baked.vertices[0]), Is.LessThan(.001f));
                }
                Assert.IsTrue(baked == null);
                Assert.AreSame(mesh, skin.sharedMesh);
            }
            finally
            {
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void CopiesOnlySelectedGeometryOnceAndClosesPreviewScene()
        {
            var unrelated = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var root = new GameObject("Isolated root");
            var source = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            source.transform.SetParent(root.transform, false);
            root.transform.localScale = new Vector3(2, 4, 3);
            source.transform.localRotation = Quaternion.Euler(20, 45, 15);
            var unsupported = new GameObject("Line");
            unsupported.transform.SetParent(root.transform, false);
            unsupported.AddComponent<LineRenderer>();
            var selected = Selection.activeObject;
            int previews = EditorSceneManager.previewSceneCount;
            var dirty = root.scene.isDirty;
            try
            {
                using (var preview = IsolatedCapture.Create(new[] { root, source }))
                {
                    Assert.AreEqual(1, preview.RendererCount);
                    Assert.AreEqual(1, preview.SkippedRendererCount);
                    var scene = preview.Camera.scene;
                    Assert.IsTrue(EditorSceneManager.IsPreviewScene(scene));
                    var roots = scene.GetRootGameObjects();
                    var renderer = roots.SelectMany(r => r.GetComponentsInChildren<Renderer>()).Single();
                    Assert.AreEqual(source.transform.localToWorldMatrix, renderer.localToWorldMatrix);
                    Assert.AreEqual(source.GetComponent<MeshFilter>().sharedMesh, renderer.GetComponent<MeshFilter>().sharedMesh);
                    Assert.IsEmpty(roots.SelectMany(r => r.GetComponentsInChildren<Collider>()));
                    Assert.IsEmpty(roots.SelectMany(r => r.GetComponentsInChildren<MonoBehaviour>()));
                }
                Assert.AreEqual(previews, EditorSceneManager.previewSceneCount);
                Assert.AreEqual(selected, Selection.activeObject);
                Assert.AreEqual(dirty, root.scene.isDirty);
            }
            finally
            {
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(unrelated);
            }
        }
    }
}
