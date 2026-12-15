#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class VisualPickBuffer
    {
        private const int DrawLimit = 8192;
        private const string ShaderPath = "Packages/com.mcp.unity-mcp/Editor/Shaders/VisualPick.shader";
        private static readonly int PickId = Shader.PropertyToID("_UnityMCPVisualPickId");
        private static readonly int View = Shader.PropertyToID("_UnityMCPVisualPickView");
        private static readonly int Projection = Shader.PropertyToID("_UnityMCPVisualPickProjection");
        private static readonly int Cull = Shader.PropertyToID("_UnityMCPVisualPickCull");

        internal sealed class Frame
        {
            public string Id;
            public int Width, Height, Number, DrawnSlots;
            public Map Camera;
            public RectInt Area;
            public Matrix4x4 CameraToWorld;
            public Color[] Samples;
            public bool DrawLimitReached;
            public readonly Dictionary<int, Map> Slots = new Dictionary<int, Map>();
            public readonly Dictionary<string, int> Skipped = new Dictionary<string, int>();

            public Color At(int x, int y) => Samples[(Area.yMax - 1 - y) * Area.width + x - Area.x];

            public void Skip(string reason) => Skipped[reason] = Skipped.TryGetValue(reason, out var count) ? count + 1 : 1;
        }

        internal static Shader LoadShader(out string error)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null ||
                !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat) ||
                !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
            {
                error = "Visual picking requires a graphics device with a readable RGBA float render target.";
                return null;
            }
            var shader = AssetDatabase.LoadAssetAtPath<Shader>(ShaderPath) ?? Shader.Find("Hidden/UnityMCP/VisualPick");
            error = shader != null && shader.isSupported ? null : "The visual pick shader is missing or unsupported.";
            return error == null ? shader : null;
        }

        internal static Frame Render(Camera camera, Shader shader, int width, int height, RectInt area, bool includeImage,
            out Texture2D screenshot)
        {
            screenshot = null;
            var frame = new Frame
            {
                Id = includeImage ? Guid.NewGuid().ToString("N") : null,
                Camera = VisualCapture.DescribeCamera(camera),
                Number = Time.frameCount,
                Width = width,
                Height = height,
                Area = area
            };
            RenderTexture ids = null, color = null;
            Texture2D readback = null;
            CommandBuffer commands = null;
            var materials = new Material[3];
            var previousTarget = camera.targetTexture;
            var previousActive = RenderTexture.active;
            var previousId = Shader.GetGlobalFloat(PickId);
            try
            {
                ids = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                if (includeImage) color = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
                camera.targetTexture = color != null ? color : ids;
                var view = camera.worldToCameraMatrix;
                var projection = camera.projectionMatrix;
                frame.CameraToWorld = view.inverse;
                if (includeImage)
                {
                    RenderTexture.active = color;
                    GL.Clear(true, true, Color.clear);
                    camera.Render();
                    screenshot = new Texture2D(width, height, TextureFormat.RGB24, false);
                    RenderTexture.active = color;
                    screenshot.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                }
                camera.targetTexture = previousTarget;

                commands = new CommandBuffer { name = "UnityMCP visual_pick" };
                commands.SetRenderTarget(ids);
                commands.ClearRenderTarget(true, true, Color.clear);
                commands.SetViewport(new Rect(0, 0, width, height));
                var gpuProjection = GL.GetGPUProjectionMatrix(projection, true);
                var planes = GeometryUtility.CalculateFrustumPlanes(projection * view);
                var slots = QueueDraws(commands, camera, shader, materials, view, gpuProjection, planes, frame);
                Graphics.ExecuteCommandBuffer(commands);

                RenderTexture.active = ids;
                readback = new Texture2D(area.width, area.height, TextureFormat.RGBAFloat, false, true);
                readback.ReadPixels(new Rect(area.x, height - area.yMax, area.width, area.height), 0, 0, false);
                frame.Samples = readback.GetPixels();
                var objects = new Dictionary<Object, Map>();
                var owners = new Dictionary<Renderer, Map>();
                foreach (var sample in frame.Samples)
                {
                    var id = (int)sample.r;
                    if (id > 0 && id <= slots.Count && !frame.Slots.ContainsKey(id))
                        frame.Slots.Add(id, DescribeSlot(slots[id - 1], objects, owners));
                }
                return frame;
            }
            finally
            {
                if (camera != null) camera.targetTexture = previousTarget;
                Shader.SetGlobalFloat(PickId, previousId);
                RenderTexture.active = previousActive;
                if (color != null) RenderTexture.ReleaseTemporary(color);
                if (ids != null) RenderTexture.ReleaseTemporary(ids);
                if (readback != null) Object.DestroyImmediate(readback);
                commands?.Release();
                foreach (var material in materials)
                    if (material != null) Object.DestroyImmediate(material);
            }
        }

        private static List<Slot> QueueDraws(CommandBuffer commands, Camera camera, Shader shader, Material[] materials,
            Matrix4x4 view, Matrix4x4 projection, Plane[] planes, Frame frame)
        {
            var slots = new List<Slot>();
            var shared = new List<Material>();
            foreach (var renderer in VisualCapture.SceneRenderers())
            {
                if (!renderer.enabled || renderer.forceRenderingOff ||
                    renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly ||
                    !InCamera(camera, renderer.gameObject, planes, renderer.bounds)) continue;
                Mesh mesh;
                if (renderer is SkinnedMeshRenderer skinned) mesh = skinned.sharedMesh;
                else if (renderer is MeshRenderer) mesh = renderer.GetComponent<MeshFilter>()?.sharedMesh;
                else
                {
                    frame.Skip(renderer.GetType().Name);
                    continue;
                }
                if (mesh == null || mesh.subMeshCount == 0) continue;

                shared.Clear();
                renderer.GetSharedMaterials(shared);
                for (var index = 0; index < shared.Count; index++)
                {
                    var original = shared[index];
                    if (original == null)
                    {
                        frame.Skip("missingMaterialSlots");
                        continue;
                    }
                    var renderType = original.GetTag("RenderType", false);
                    if (original.renderQueue > (int)RenderQueue.GeometryLast || renderType == "Transparent")
                    {
                        frame.Skip("transparentMaterialSlots");
                        continue;
                    }
                    var submesh = Math.Min(index, mesh.subMeshCount - 1);
                    if (mesh.GetIndexCount(submesh) == 0) continue;
                    if (slots.Count >= DrawLimit)
                    {
                        frame.DrawLimitReached = true;
                        break;
                    }
                    if (renderType == "TransparentCutout" || original.IsKeywordEnabled("_ALPHATEST_ON") ||
                        (original.HasProperty("_AlphaClip") && original.GetFloat("_AlphaClip") >= 0.5f))
                        frame.Skip("alphaClippedSlotsDrawnSolid");
                    if (index >= mesh.subMeshCount) frame.Skip("extraMaterialSlotsLayered");
                    var cullMode = CullModeFor(original);
                    var material = materials[cullMode];
                    if (material == null)
                    {
                        material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                        material.SetMatrix(View, view);
                        material.SetMatrix(Projection, projection);
                        material.SetInt(Cull, cullMode);
                        materials[cullMode] = material;
                    }
                    slots.Add(new Slot(renderer, mesh, original, index, submesh));
                    commands.SetGlobalFloat(PickId, slots.Count);
                    if (renderer is MeshRenderer && renderer.isPartOfStaticBatch)
                        commands.DrawMesh(mesh, renderer.transform.localToWorldMatrix, material, submesh, 0);
                    else
                        commands.DrawRenderer(renderer, material, submesh, 0);
                }
                if (frame.DrawLimitReached) break;
            }
#if UNITY_MCP_HAS_TERRAIN
            foreach (var terrain in VisualCapture.SceneTerrains())
            {
                if (terrain.enabled && terrain.drawHeightmap && terrain.terrainData != null)
                {
                    var bounds = terrain.terrainData.bounds;
                    bounds.center += terrain.GetPosition();
                    if (InCamera(camera, terrain.gameObject, planes, bounds)) frame.Skip("Terrain");
                }
            }
#endif
            frame.DrawnSlots = slots.Count;
            return slots;
        }

        private static bool InCamera(Camera camera, GameObject go, Plane[] planes, Bounds bounds) =>
            go.activeInHierarchy && (camera.cullingMask & (1 << go.layer)) != 0 &&
            GeometryUtility.TestPlanesAABB(planes, bounds) &&
            StageUtility.IsGameObjectRenderedByCamera(go, camera) &&
            (camera.cameraType != CameraType.SceneView || !SceneVisibilityManager.instance.IsHidden(go));

        private static int CullModeFor(Material material)
        {
            if (material.HasProperty("_Cull")) return Mathf.Clamp(material.GetInt("_Cull"), 0, 2);
            if (material.HasProperty("_CullMode")) return Mathf.Clamp(material.GetInt("_CullMode"), 0, 2);
            return (int)CullMode.Back;
        }

        private static Map DescribeSlot(Slot slot, Dictionary<Object, Map> objects, Dictionary<Renderer, Map> owners)
        {
            Map Describe(Object value)
            {
                if (value == null) return null;
                if (!objects.TryGetValue(value, out var result))
                {
                    result = ObjectRefResolver.Describe(value);
                    if (value is Material mat) result["shader"] = mat.shader != null ? mat.shader.name : null;
                    objects.Add(value, result);
                }
                return result;
            }
            if (!owners.TryGetValue(slot.Renderer, out var owner))
            {
                var go = slot.Renderer.gameObject;
                owner = new Map { ["gameObject"] = Describe(go), ["renderer"] = Describe(slot.Renderer) };
                var instance = PrefabUtility.GetNearestPrefabInstanceRoot(go);
                if (instance != null)
                    owner["prefab"] = new Map
                    {
                        ["instanceRoot"] = Describe(instance),
                        ["assetPath"] = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go),
                        ["sourceObject"] = Describe(PrefabUtility.GetCorrespondingObjectFromSource(go))
                    };
                owners.Add(slot.Renderer, owner);
            }
            return new Map(owner)
            {
                ["materialSlot"] = slot.MaterialIndex,
                ["submeshIndex"] = slot.SubmeshIndex,
                ["material"] = Describe(slot.Material),
                ["mesh"] = Describe(slot.Mesh)
            };
        }

        private readonly struct Slot
        {
            public readonly Renderer Renderer;
            public readonly Mesh Mesh;
            public readonly Material Material;
            public readonly int MaterialIndex, SubmeshIndex;

            public Slot(Renderer renderer, Mesh mesh, Material material, int index, int submesh)
            {
                Renderer = renderer;
                Mesh = mesh;
                Material = material;
                MaterialIndex = index;
                SubmeshIndex = submesh;
            }
        }
    }
}
#endif
