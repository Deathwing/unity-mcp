using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    internal sealed class IsolatedCapture : IDisposable
    {
        readonly Scene scene = EditorSceneManager.NewPreviewScene();
        readonly List<Mesh> bakedMeshes = new List<Mesh>();
        readonly Dictionary<Transform, Transform> transforms = new Dictionary<Transform, Transform>();
        internal Camera Camera { get; private set; }
        internal int RendererCount { get; private set; }
        internal int SkippedRendererCount { get; private set; }

        private IsolatedCapture() {}

        // A LODGroup can reference renderers outside its transform subtree.
        // Build this once per capture, using the focus scenes, including prefab stages.
        internal static HashSet<Renderer> LowerLods(IEnumerable<GameObject> roots)
        {
            var scanned = new HashSet<Scene>();
            var excluded = new HashSet<Renderer>();
            foreach (var root in roots)
            {
                if (root == null || !root.scene.IsValid() || !scanned.Add(root.scene)) continue;
                foreach (var sceneRoot in root.scene.GetRootGameObjects())
                foreach (var group in sceneRoot.GetComponentsInChildren<LODGroup>())
                {
                    if (!group.enabled || !group.gameObject.activeInHierarchy) continue;
                    var levels = group.GetLODs();
                    if (levels.Length < 2) continue;
                    var highest = new HashSet<Renderer>(levels[0].renderers);
                    for (var index = 1; index < levels.Length; index++)
                        foreach (var renderer in levels[index].renderers)
                            if (!highest.Contains(renderer)) excluded.Add(renderer);
                }
            }
            return excluded;
        }

        internal static bool Visible(Renderer r, HashSet<Renderer> lowerLods) =>
            r.gameObject.activeInHierarchy && r.enabled && !r.forceRenderingOff &&
            r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly && !lowerLods.Contains(r);

        internal static bool Supported(Renderer r) =>
            (r is SpriteRenderer sprite && sprite.sprite != null && sprite.maskInteraction == SpriteMaskInteraction.None) ||
            (r is SkinnedMeshRenderer skin && skin.sharedMesh != null) ||
            (r is MeshRenderer && !r.isPartOfStaticBatch && r.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh != null);

        internal static IsolatedCapture Create(IEnumerable<GameObject> roots, HashSet<Renderer> lowerLods = null, bool animate = false)
        {
            var preview = new IsolatedCapture();
            try
            {
                preview.Camera = preview.NewObject("MCP isolated camera").AddComponent<Camera>();
                preview.Camera.enabled = false;
                preview.Camera.cameraType = CameraType.Preview;
                preview.Camera.scene = preview.scene;
                preview.Camera.clearFlags = CameraClearFlags.SolidColor;
                preview.Camera.backgroundColor = new Color(.16f, .16f, .16f, 1f);
                preview.AddLight(Quaternion.Euler(40, -35, 0), 1.1f);
                preview.AddLight(Quaternion.Euler(-20, 145, 0), .65f);
                lowerLods = lowerLods ?? LowerLods(roots);
                var seen = new HashSet<Renderer>();
                foreach (var root in roots)
                {
                    if (root == null) continue;
                    foreach (var source in root.GetComponentsInChildren<Renderer>())
                    {
                        if (!Visible(source, lowerLods) || !seen.Add(source)) continue;
                        if (!Supported(source)) { preview.SkippedRendererCount++; continue; }
                        preview.CopyRenderer(source, animate);
                        preview.RendererCount++;
                    }
                }
                return preview;
            }
            catch
            {
                preview.Dispose();
                throw;
            }
        }

        internal GameObject NewObject(string name)
        {
            var go = EditorUtility.CreateGameObjectWithHideFlags(name, HideFlags.HideAndDontSave);
            try
            {
                SceneManager.MoveGameObjectToScene(go, scene);
                return go;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(go);
                throw;
            }
        }

        void AddLight(Quaternion rotation, float intensity)
        {
            var light = NewObject("MCP isolated light").AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = intensity;
            light.transform.rotation = rotation;
        }

        // Preserve full world matrices, including shear under scaled and rotated ancestors.
        internal Transform CopyTransform(Transform source)
        {
            if (transforms.TryGetValue(source, out var existing)) return existing;
            var target = NewObject(source.name).transform;
            if (source.parent != null) target.SetParent(CopyTransform(source.parent), false);
            target.localPosition = source.localPosition;
            target.localRotation = source.localRotation;
            target.localScale = source.localScale;
            target.gameObject.SetActive(source.gameObject.activeSelf);
            transforms.Add(source, target);
            return target;
        }

        void CopyRenderer(Renderer source, bool animate)
        {
            var target = CopyTransform(source.transform).gameObject;
            if (animate) target.layer = source.gameObject.layer;
            Renderer renderer;
            if (source is SpriteRenderer sprite)
            {
                var copy = target.AddComponent<SpriteRenderer>();
                copy.sprite = sprite.sprite;
                copy.color = sprite.color;
                copy.flipX = sprite.flipX;
                copy.flipY = sprite.flipY;
                copy.spriteSortPoint = sprite.spriteSortPoint;
                copy.drawMode = sprite.drawMode;
                if (sprite.drawMode != SpriteDrawMode.Simple) copy.size = sprite.size;
                if (sprite.drawMode == SpriteDrawMode.Tiled)
                {
                    copy.tileMode = sprite.tileMode;
                    copy.adaptiveModeThreshold = sprite.adaptiveModeThreshold;
                }
                renderer = copy;
            }
            else if (animate && source is SkinnedMeshRenderer animated)
            {
                var skin = target.AddComponent<SkinnedMeshRenderer>();
                skin.sharedMesh = animated.sharedMesh;
                skin.bones = animated.bones.Select(b => b ? CopyTransform(b) : null).ToArray();
                if (animated.rootBone) skin.rootBone = CopyTransform(animated.rootBone);
                skin.localBounds = animated.localBounds;
                skin.updateWhenOffscreen = true;
                for (int i = 0; i < skin.sharedMesh.blendShapeCount; i++)
                    skin.SetBlendShapeWeight(i, animated.GetBlendShapeWeight(i));
                renderer = skin;
            }
            else
            {
                Mesh mesh;
                if (source is SkinnedMeshRenderer skin)
                {
                    mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                    bakedMeshes.Add(mesh);
                    skin.BakeMesh(mesh, false);
                }
                else mesh = source.GetComponent<MeshFilter>().sharedMesh;
                target.AddComponent<MeshFilter>().sharedMesh = mesh;
                renderer = target.AddComponent<MeshRenderer>();
            }

            renderer.sortingLayerID = source.sortingLayerID;
            renderer.sortingOrder = source.sortingOrder;
            var materials = source.sharedMaterials;
            renderer.sharedMaterials = materials;
            if (source.HasPropertyBlock())
            {
                var block = new MaterialPropertyBlock();
                source.GetPropertyBlock(block);
                if (!block.isEmpty) renderer.SetPropertyBlock(block);
                for (int i = 0; i < materials.Length; i++)
                {
                    source.GetPropertyBlock(block, i);
                    if (!block.isEmpty) renderer.SetPropertyBlock(block, i);
                }
            }
        }

        public void Dispose()
        {
            try
            {
                if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
            }
            finally
            {
                foreach (var mesh in bakedMeshes) UnityEngine.Object.DestroyImmediate(mesh);
                bakedMeshes.Clear();
            }
        }
    }
}
