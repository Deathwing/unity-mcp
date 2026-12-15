// RenderBufferCapture — geometry buffers (linear depth, view/world normals)
// for capture_buffers, without touching the render pipeline.
//
// Approach (works the same in Built-in, URP and HDRP, no render graph): build
// a CommandBuffer that clears a float render texture and draws every visible
// MeshRenderer / SkinnedMeshRenderer with a tiny shipped shader
// (Editor/Shaders/UnityMCPBufferViz.shader) using the camera's view and a
// GPU projection we compute ourselves, then Graphics.ExecuteCommandBuffer it
// immediately and read the result back. Nothing in the scene is modified —
// no material swaps, no replacement shaders, no renderer-feature edits.
//
// Terrains are drawn too: their heightmap is resampled (at most
// TerrainMeshMaxResolution vertices per side) into a temporary mesh that is
// destroyed right after the draw.
//
// Limits (reported in the result as skippedRenderers + skippedReasons): only
// mesh/skinned renderers and terrain heightmaps are drawn (particles,
// sprites, VFX, terrain trees/details are skipped); terrain holes, vertex
// animation and alpha clipping in the real materials are not reproduced;
// lens-shift / custom projection matrices are approximated by fov/aspect
// (or ortho size).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP
{
    internal static class RenderBufferCapture
    {
        public const string ShaderName = "Hidden/UnityMCP/BufferViz";
        private const string ShaderAssetPath = "Packages/com.mcp.unity-mcp/Editor/Shaders/UnityMCPBufferViz.shader";

        public const int ModeDepth = 0;
        public const int ModeViewNormals = 1;
        public const int ModeWorldNormals = 2;

        /// <summary>Upper bound on the vertices per side of a terrain's temporary mesh.</summary>
        public const int TerrainMeshMaxResolution = 257;

        internal sealed class GeometryBuffer
        {
            /// <summary>Visualization, top-down.</summary>
            public Color32[] Viz;
            /// <summary>Linear eye depth per pixel (top-down), 0 where nothing was drawn. Depth mode only.</summary>
            public float[] Depth;
            public int Width, Height;
            public long CoveredPixels;
            public int DrawnRenderers;
            public int DrawnTerrains;
            public Dictionary<string, int> Skipped = new Dictionary<string, int>();
            /// <summary>Why each Skipped key was not drawn.</summary>
            public Dictionary<string, string> SkippedReasons = new Dictionary<string, string>();

            public void Skip(string key, string reason)
            {
                Skipped[key] = Skipped.TryGetValue(key, out var n) ? n + 1 : 1;
                if (!SkippedReasons.ContainsKey(key)) SkippedReasons[key] = reason;
            }
            public Dictionary<string, object> Stats = new Dictionary<string, object>();
        }

        /// <summary>Load the shipped shader (package path, then Shader.Find, then an asset search).</summary>
        public static Shader LoadShader(out string why)
        {
            why = null;
            Shader shader = null;
            try { shader = AssetDatabase.LoadAssetAtPath<Shader>(ShaderAssetPath); } catch { }
            if (shader == null) shader = Shader.Find(ShaderName);
            if (shader == null)
            {
                try
                {
                    foreach (var guid in AssetDatabase.FindAssets("UnityMCPBufferViz t:Shader"))
                    {
                        shader = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid));
                        if (shader != null) break;
                    }
                }
                catch { }
            }
            if (shader == null) { why = $"shader '{ShaderName}' not found (expected at {ShaderAssetPath})"; return null; }
            if (!shader.isSupported) { why = $"shader '{ShaderName}' is not supported on {SystemInfo.graphicsDeviceType}"; return null; }
            return shader;
        }

        /// <summary>Projection for a width x height target from the camera's fov/ortho settings.</summary>
        public static Matrix4x4 ProjectionFor(Camera cam, int width, int height)
        {
            var aspect = (float)width / Math.Max(1, height);
            if (cam.orthographic)
            {
                var s = cam.orthographicSize;
                return Matrix4x4.Ortho(-s * aspect, s * aspect, -s, s, cam.nearClipPlane, cam.farClipPlane);
            }
            return Matrix4x4.Perspective(cam.fieldOfView, aspect, cam.nearClipPlane, cam.farClipPlane);
        }

        /// <summary>
        /// Render one geometry buffer. Throws on GPU/readback failure (the
        /// tool turns that into a per-buffer error); restores
        /// RenderTexture.active and releases everything it allocates.
        /// </summary>
        public static GeometryBuffer Render(Camera cam, Shader shader, int width, int height, int mode)
        {
            var result = new GeometryBuffer { Width = width, Height = height };
            var proj = ProjectionFor(cam, width, height);
            var view = cam.worldToCameraMatrix;
            var planes = GeometryUtility.CalculateFrustumPlanes(proj * view);

            var floatOk = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat);
            var rtFormat = floatOk ? RenderTextureFormat.ARGBFloat : RenderTextureFormat.ARGBHalf;
            var texFormat = floatOk ? TextureFormat.RGBAFloat : TextureFormat.RGBAHalf;

            Material mat = null;
            CommandBuffer cmd = null;
            Texture2D readback = null;
            var tempMeshes = new List<Mesh>();
            var prevActive = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(width, height, 24, rtFormat, RenderTextureReadWrite.Linear);
            try
            {
                mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                mat.SetFloat("_Mode", mode);

                cmd = new CommandBuffer { name = "UnityMCP capture_buffers" };
                cmd.SetRenderTarget(rt);
                cmd.ClearRenderTarget(true, true, new Color(0f, 0f, 0f, 0f));
                cmd.SetGlobalMatrix("_UMCP_View", view);
                cmd.SetGlobalMatrix("_UMCP_Proj", GL.GetGPUProjectionMatrix(proj, true));

                foreach (var r in VisualCapture.SceneRenderers())
                {
                    if (!r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy) continue;
                    if ((cam.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                    Mesh mesh = null;
                    if (r is MeshRenderer)
                    {
                        var mf = r.GetComponent<MeshFilter>();
                        mesh = mf != null ? mf.sharedMesh : null;
                    }
                    else if (r is SkinnedMeshRenderer smr)
                    {
                        mesh = smr.sharedMesh;
                    }
                    else
                    {
                        result.Skip(r.GetType().Name, "only MeshRenderer, SkinnedMeshRenderer and Terrain heightmaps are drawn into geometry buffers");
                        continue;
                    }
                    if (mesh == null) continue;
                    if (!GeometryUtility.TestPlanesAABB(planes, r.bounds)) continue;
                    for (var sub = 0; sub < mesh.subMeshCount; sub++)
                        cmd.DrawRenderer(r, mat, sub, 0);
                    result.DrawnRenderers++;
                }

#if UNITY_MCP_HAS_TERRAIN
                foreach (var t in VisualCapture.SceneTerrains())
                    DrawTerrain(cmd, mat, t, cam, planes, tempMeshes, result);
#endif

                Graphics.ExecuteCommandBuffer(cmd);

                RenderTexture.active = rt;
                readback = new Texture2D(width, height, texFormat, false, true) { hideFlags = HideFlags.HideAndDontSave };
                readback.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                readback.Apply();
                var px = readback.GetPixels();

                result.Viz = new Color32[width * height];
                if (mode == ModeDepth) Decode(px, width, height, result);
                else DecodeNormals(px, width, height, result);
                return result;
            }
            finally
            {
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
                cmd?.Release();
                if (mat != null) UnityEngine.Object.DestroyImmediate(mat);
                if (readback != null) UnityEngine.Object.DestroyImmediate(readback);
                foreach (var m in tempMeshes) if (m != null) UnityEngine.Object.DestroyImmediate(m);
            }
        }

#if UNITY_MCP_HAS_TERRAIN
        /// <summary>
        /// Queue one terrain's heightmap (as a temporary mesh) into the command
        /// buffer. Invisible terrains (disabled, culled, drawHeightmap off,
        /// outside the frustum) are ignored like invisible renderers; a terrain
        /// that should be visible but cannot be drawn is reported in Skipped.
        /// </summary>
        private static void DrawTerrain(CommandBuffer cmd, Material mat, Terrain t, Camera cam, Plane[] planes, List<Mesh> tempMeshes, GeometryBuffer result)
        {
            if (t == null || !t.enabled || !t.gameObject.activeInHierarchy) return;
            if ((cam.cullingMask & (1 << t.gameObject.layer)) == 0) return;
            if (!t.drawHeightmap) return;
            var td = t.terrainData;
            if (td == null)
            {
                result.Skip("Terrain", "terrain has no TerrainData");
                return;
            }
            var pos = t.GetPosition();
            var local = td.bounds;
            var world = new Bounds(local.center + pos, local.size);
            if (!GeometryUtility.TestPlanesAABB(planes, world)) return;
            Mesh mesh;
            try
            {
                mesh = BuildTerrainMesh(td, TerrainMeshMaxResolution);
            }
            catch (Exception ex)
            {
                result.Skip("Terrain", "could not build the terrain heightmap mesh: " + ex.Message);
                return;
            }
            if (mesh == null)
            {
                result.Skip("Terrain", "terrain heightmap is empty");
                return;
            }
            tempMeshes.Add(mesh);
            cmd.DrawMesh(mesh, Matrix4x4.Translate(pos), mat, 0, 0);
            result.DrawnTerrains++;
            if (t.drawTreesAndFoliage && (td.treeInstanceCount > 0 || HasDetails(td)))
                result.Skip("TerrainTreesAndDetails", "terrain trees and detail/grass are not drawn into geometry buffers (only the heightmap)");
        }

        private static bool HasDetails(TerrainData td)
        {
            try { return td.detailPrototypes != null && td.detailPrototypes.Length > 0; }
            catch { return false; }
        }

        /// <summary>
        /// Temporary mesh of a terrain's heightmap in terrain-local space
        /// (origin at the terrain's corner, like Terrain.GetPosition()),
        /// resampled to at most <paramref name="maxResolution"/> vertices per
        /// side. Caller destroys it. Null for a degenerate heightmap.
        /// </summary>
        internal static Mesh BuildTerrainMesh(TerrainData td, int maxResolution)
        {
            var hr = td.heightmapResolution;
            if (hr < 2) return null;
            var n = Math.Max(2, Math.Min(hr, maxResolution));
            var size = td.size;
            var verts = new Vector3[n * n];
            for (var j = 0; j < n; j++)
            {
                var v = j / (float)(n - 1);
                for (var i = 0; i < n; i++)
                {
                    var u = i / (float)(n - 1);
                    verts[j * n + i] = new Vector3(u * size.x, td.GetInterpolatedHeight(u, v), v * size.z);
                }
            }
            var tris = new int[(n - 1) * (n - 1) * 6];
            var k = 0;
            for (var j = 0; j < n - 1; j++)
            {
                for (var i = 0; i < n - 1; i++)
                {
                    var a = j * n + i;
                    var b = a + 1;
                    var c = a + n;
                    var d = c + 1;
                    tris[k++] = a; tris[k++] = c; tris[k++] = b;
                    tris[k++] = b; tris[k++] = c; tris[k++] = d;
                }
            }
            var mesh = new Mesh { name = "UnityMCP_TerrainBuffer", hideFlags = HideFlags.HideAndDontSave };
            if (verts.Length > 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = verts;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }
#endif

        /// <summary>Bottom-up float readback → top-down depth array + grayscale viz (near = bright, far = dark, empty = black).</summary>
        private static void Decode(Color[] px, int w, int h, GeometryBuffer result)
        {
            result.Depth = new float[w * h];
            var min = float.MaxValue;
            var max = float.MinValue;
            double sum = 0;
            for (var y = 0; y < h; y++)
            {
                var src = (h - 1 - y) * w;
                var dst = y * w;
                for (var x = 0; x < w; x++)
                {
                    var c = px[src + x];
                    if (c.a < 0.5f || float.IsNaN(c.r)) continue;
                    var d = c.r;
                    result.Depth[dst + x] = d;
                    result.CoveredPixels++;
                    if (d < min) min = d;
                    if (d > max) max = d;
                    sum += d;
                }
            }
            var range = Math.Max(1e-6f, max - min);
            for (var i = 0; i < result.Depth.Length; i++)
            {
                var d = result.Depth[i];
                if (d <= 0f) { result.Viz[i] = new Color32(0, 0, 0, 255); continue; }
                var t = 1f - 0.85f * ((d - min) / range);
                var v = (byte)Mathf.Clamp(Mathf.RoundToInt(t * 255f), 0, 255);
                result.Viz[i] = new Color32(v, v, v, 255);
            }
            if (result.CoveredPixels > 0)
            {
                result.Stats["minDepth"] = VisualDiff.Round(min);
                result.Stats["maxDepth"] = VisualDiff.Round(max);
                result.Stats["meanDepth"] = VisualDiff.Round(sum / result.CoveredPixels);
                var center = result.Depth[(h / 2) * w + w / 2];
                result.Stats["centerDepth"] = center > 0 ? (object)VisualDiff.Round(center) : null;
            }
            else
            {
                result.Stats["minDepth"] = null;
                result.Stats["maxDepth"] = null;
            }
        }

        private static void DecodeNormals(Color[] px, int w, int h, GeometryBuffer result)
        {
            for (var y = 0; y < h; y++)
            {
                var src = (h - 1 - y) * w;
                var dst = y * w;
                for (var x = 0; x < w; x++)
                {
                    var c = px[src + x];
                    if (c.a < 0.5f) { result.Viz[dst + x] = new Color32(0, 0, 0, 255); continue; }
                    result.CoveredPixels++;
                    result.Viz[dst + x] = new Color32(
                        (byte)Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255),
                        (byte)Mathf.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255),
                        255);
                }
            }
        }

        /// <summary>Encode a top-down depth array as a single-channel float EXR (0 = empty).</summary>
        public static byte[] EncodeDepthExr(float[] depth, int w, int h)
        {
            var tex = new Texture2D(w, h, TextureFormat.RFloat, false, true) { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                var px = new Color[w * h];
                for (var y = 0; y < h; y++)
                {
                    var src = y * w;
                    var dst = (h - 1 - y) * w;
                    for (var x = 0; x < w; x++) px[dst + x] = new Color(depth[src + x], 0, 0, 1);
                }
                tex.SetPixels(px);
                tex.Apply();
                return tex.EncodeToEXR(Texture2D.EXRFlags.OutputAsFloat);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }
    }
}

#endif
