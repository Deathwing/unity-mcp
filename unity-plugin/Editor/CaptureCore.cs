// CaptureCore — shared capture plumbing for camera_capture / capture_multi_angle:
// dimension clamping, inline-image downscaling, PNG output + result shaping,
// and the synchronous Game-view backbuffer grab (source:"screen").

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class CaptureCore
    {
        internal const int MinDimension = 1;
        internal const int MaxDimension = 4096;
        internal const int DefaultWidth = 1920;
        internal const int DefaultHeight = 1080;

        // ─── Pure math (covered by CaptureMathTests) ─────────────────────

        /// <summary>
        /// Clamp a requested render size to 1–4096 per axis. Non-positive
        /// values mean "not given" and fall back to 1920x1080.
        /// </summary>
        internal static (int w, int h) ClampDimensions(int w, int h)
        {
            if (w <= 0) w = DefaultWidth;
            if (h <= 0) h = DefaultHeight;
            return (Math.Min(Math.Max(w, MinDimension), MaxDimension),
                    Math.Min(Math.Max(h, MinDimension), MaxDimension));
        }

        /// <summary>
        /// Shrink (never grow) a size so its longest edge is at most
        /// <paramref name="maxLongEdge"/>, preserving aspect ratio with
        /// integer rounding. No-op when maxLongEdge &lt;= 0 or the size already
        /// fits. Never returns a zero axis.
        /// </summary>
        internal static (int w, int h) ClampToLongEdge(int w, int h, int maxLongEdge)
        {
            if (w < 1) w = 1;
            if (h < 1) h = 1;
            if (maxLongEdge <= 0) return (w, h);
            if (Math.Max(w, h) <= maxLongEdge) return (w, h);

            if (w >= h)
            {
                // Round-half-up in integer math: (h * max + w/2) / w.
                var nh = (int)(((long)h * maxLongEdge + w / 2) / w);
                return (maxLongEdge, Math.Max(1, nh));
            }
            else
            {
                var nw = (int)(((long)w * maxLongEdge + h / 2) / h);
                return (Math.Max(1, nw), maxLongEdge);
            }
        }

        // ─── Shared option parsing / errors ──────────────────────────────

        internal struct OutputOptions
        {
            public string OutputPath;
            public bool IncludeInline;
            public int MaxResolution;
        }

        /// <summary>Reads outputPath / includeInlineImage / maxResolution.</summary>
        internal static OutputOptions ReadOutputOptions(Dictionary<string, object> args)
        {
            var maxRes = ToolRegistry.GetInt(args, "maxResolution", 0);
            return new OutputOptions
            {
                OutputPath = ToolRegistry.GetString(args, "outputPath"),
                IncludeInline = ToolRegistry.GetBool(args, "includeInlineImage"),
                MaxResolution = maxRes < 0 ? 0 : maxRes,
            };
        }

        internal static Dictionary<string, object> Error(string code, string message, string suggestion = null)
        {
            var d = new Dictionary<string, object> { { "error", message }, { "code", code } };
            if (!string.IsNullOrEmpty(suggestion)) d["suggestion"] = suggestion;
            return d;
        }

        // ─── Output path resolution ──────────────────────────────────────

        private static string ProjectRoot => Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));

        /// <summary>
        /// Absolute paths are used as-is; relative paths resolve against the
        /// project root (parent of Assets/). Returns null for empty input.
        /// </summary>
        internal static string ResolveOutputPath(string outputPath) => ResolveOutputPath(outputPath, ProjectRoot);

        internal static string ResolveOutputPath(string outputPath, string projectRoot)
        {
            if (string.IsNullOrWhiteSpace(outputPath)) return null;
            var p = outputPath.Trim();
            return Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(projectRoot, p));
        }

        /// <summary>Writes PNG bytes, creating parent directories; returns the resolved path.</summary>
        internal static string WritePng(byte[] png, string outputPath)
        {
            var resolved = ResolveOutputPath(outputPath);
            var dir = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(resolved, png);
            TryImportAsset(resolved);
            return resolved;
        }

        /// <summary>If the file landed under Assets/, let the AssetDatabase see it.</summary>
        private static void TryImportAsset(string fullPath)
        {
            try
            {
                var assets = Path.GetFullPath(Application.dataPath).Replace('\\', '/').TrimEnd('/');
                var normalized = fullPath.Replace('\\', '/');
                if (!normalized.StartsWith(assets + "/", StringComparison.OrdinalIgnoreCase)) return;
                var rel = "Assets" + normalized.Substring(assets.Length);
                AssetDatabase.ImportAsset(rel, ImportAssetOptions.ForceSynchronousImport);
            }
            catch { /* best effort */ }
        }

        // ─── Result shaping ──────────────────────────────────────────────

        /// <summary>
        /// Encode <paramref name="tex"/>: write the full-resolution PNG to
        /// <paramref name="outputPath"/> when given, and attach an inline
        /// base64 copy when there is no outputPath or includeInline is set.
        /// The inline copy honours maxResolution (longest edge, 0 = off);
        /// <paramref name="renderInlineAt"/> may supply a freshly rendered
        /// texture at the reduced size (sharper than a blit downscale); when
        /// it is null or fails, the full texture is blit-downscaled instead.
        /// The caller keeps ownership of <paramref name="tex"/>.
        /// Result keys: width, height, format:"png", savedTo?, image?,
        /// encoding?("base64", only with image), inlineWidth?, inlineHeight?.
        /// </summary>
        internal static Dictionary<string, object> EncodeResult(
            Texture2D tex, string outputPath, bool includeInline, int maxResolution,
            Func<int, int, Texture2D> renderInlineAt = null)
        {
            var hasPath = !string.IsNullOrWhiteSpace(outputPath);
            byte[] fullPng = null;
            string savedTo = null;
            if (hasPath)
            {
                fullPng = tex.EncodeToPNG();
                savedTo = WritePng(fullPng, outputPath);
            }
            return BuildResult(tex, fullPng, savedTo, !hasPath || includeInline, maxResolution, renderInlineAt);
        }

        /// <summary>
        /// Shape the result dictionary without touching the disk. Used by
        /// EncodeResult and by the async ScreenCapture fallback (whose file
        /// was already written by Unity). <paramref name="fullPng"/> may be
        /// null (encoded lazily when needed).
        /// </summary>
        internal static Dictionary<string, object> BuildResult(
            Texture2D tex, byte[] fullPng, string savedTo, bool wantInline, int maxResolution,
            Func<int, int, Texture2D> renderInlineAt = null)
        {
            var result = new Dictionary<string, object>
            {
                { "format", "png" },
                { "width", tex.width },
                { "height", tex.height },
            };
            if (!string.IsNullOrEmpty(savedTo)) result["savedTo"] = savedTo;
            if (!wantInline) return result;

            var (iw, ih) = ClampToLongEdge(tex.width, tex.height, maxResolution);
            byte[] inlinePng;
            if (iw == tex.width && ih == tex.height)
            {
                inlinePng = fullPng ?? tex.EncodeToPNG();
            }
            else
            {
                Texture2D small = null;
                try
                {
                    if (renderInlineAt != null)
                    {
                        try { small = renderInlineAt(iw, ih); }
                        catch (Exception ex)
                        {
                            Debug.LogWarning($"[UnityMCP] inline re-render failed ({ex.Message}); falling back to blit downscale.");
                            small = null;
                        }
                    }
                    if (small == null) small = Downscale(tex, iw, ih);
                    inlinePng = small.EncodeToPNG();
                    result["inlineWidth"] = small.width;
                    result["inlineHeight"] = small.height;
                }
                finally
                {
                    if (small != null && !ReferenceEquals(small, tex)) UnityEngine.Object.DestroyImmediate(small);
                }
            }

            result["image"] = Convert.ToBase64String(inlinePng);
            result["encoding"] = "base64";
            return result;
        }

        // ─── Texture helpers ─────────────────────────────────────────────

        /// <summary>Render <paramref name="cam"/> into a fresh RGB24 Texture2D of the given size. Caller destroys it.</summary>
        internal static Texture2D RenderCamera(Camera cam, int width, int height)
        {
            var prevTarget = cam.targetTexture;
            var prevActive = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
            try
            {
                cam.targetTexture = rt;
                cam.Render();
                cam.targetTexture = prevTarget;
                return ReadPixelsFrom(rt);
            }
            finally
            {
                cam.targetTexture = prevTarget;
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        /// <summary>Blit-downscale a texture into a fresh RGB24 Texture2D. Caller destroys it.</summary>
        internal static Texture2D Downscale(Texture2D src, int width, int height)
        {
            var prevActive = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            try
            {
                var prevFilter = src.filterMode;
                src.filterMode = FilterMode.Bilinear;
                Graphics.Blit(src, rt);
                src.filterMode = prevFilter;
                return ReadPixelsFrom(rt);
            }
            finally
            {
                RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        /// <summary>Read the whole RenderTexture into a new RGB24 Texture2D (caller restores RenderTexture.active).</summary>
        private static Texture2D ReadPixelsFrom(RenderTexture rt)
        {
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();
            return tex;
        }

        /// <summary>In-place vertical flip (used when the source was a display-oriented target on graphicsUVStartsAtTop platforms).</summary>
        internal static void FlipVertically(Texture2D tex)
        {
            var w = tex.width;
            var h = tex.height;
            var px = tex.GetPixels32();
            var row = new Color32[w];
            for (var y = 0; y < h / 2; y++)
            {
                var top = y * w;
                var bottom = (h - 1 - y) * w;
                Array.Copy(px, top, row, 0, w);
                Array.Copy(px, bottom, px, top, w);
                Array.Copy(row, 0, px, bottom, w);
            }
            tex.SetPixels32(px);
            tex.Apply();
        }

        // ─── source:"screen" — synchronous Game-view backbuffer grab ─────

        /// <summary>
        /// Grab the composited Game view (including Screen Space-Overlay UI)
        /// at its true pixel size without waiting for a frame:
        ///   1. reflect UnityEditor.PlayModeView.GetMainPlayModeView() and
        ///      read its render target (m_TargetTexture / targetTexture),
        ///   2. else ScreenCapture.CaptureScreenshotIntoRenderTexture sized
        ///      from PlayModeView.GetMainPlayModeViewTargetSize(), validated
        ///      against a sentinel clear so a not-yet-completed grab is not
        ///      reported as a screenshot.
        /// Returns false with a human-readable reason when neither works.
        /// Play mode only. Caller destroys the returned texture.
        /// </summary>
        internal static bool TryCaptureScreen(out Texture2D tex, out string reason)
        {
            tex = null;
            reason = null;
            if (!Application.isPlaying)
            {
                reason = "source:\"screen\" needs play mode (the Game view backbuffer only exists while the game renders).";
                return false;
            }

            var failures = new List<string>();

            // 1. PlayModeView target texture (last rendered frame).
            try
            {
                var rt = GetPlayModeViewTargetTexture(out var why);
                if (rt != null)
                {
                    var prevActive = RenderTexture.active;
                    try { tex = ReadPixelsFrom(rt); }
                    finally { RenderTexture.active = prevActive; }
                    if (SystemInfo.graphicsUVStartsAtTop) FlipVertically(tex);
                    return true;
                }
                failures.Add(why);
            }
            catch (Exception ex)
            {
                if (tex != null) { UnityEngine.Object.DestroyImmediate(tex); tex = null; }
                failures.Add("PlayModeView target texture: " + ex.Message);
            }

            // 2. ScreenCapture into a RenderTexture sized like the Game view.
            try
            {
                var size = GetMainPlayModeViewTargetSize(out var why);
                if (size.x >= 1 && size.y >= 1)
                {
                    if (TryScreenCaptureIntoTexture((int)size.x, (int)size.y, out tex, out var captureWhy))
                    {
                        if (SystemInfo.graphicsUVStartsAtTop) FlipVertically(tex);
                        return true;
                    }
                    failures.Add(captureWhy);
                }
                else
                {
                    failures.Add(why ?? "PlayModeView.GetMainPlayModeViewTargetSize() returned an empty size");
                }
            }
            catch (Exception ex)
            {
                if (tex != null) { UnityEngine.Object.DestroyImmediate(tex); tex = null; }
                failures.Add("ScreenCapture.CaptureScreenshotIntoRenderTexture: " + ex.Message);
            }

            reason = string.Join("; ", failures);
            return false;
        }

        private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly string[] TargetTextureMemberNames = { "m_TargetTexture", "targetTexture", "m_RenderTexture", "renderTexture" };

        private static Type PlayModeViewType => typeof(EditorWindow).Assembly.GetType("UnityEditor.PlayModeView");

        private static object GetMainPlayModeView(out string why)
        {
            why = null;
            var type = PlayModeViewType;
            if (type == null) { why = "UnityEditor.PlayModeView type not found in this Unity version"; return null; }
            var m = type.GetMethod("GetMainPlayModeView", AnyStatic, null, Type.EmptyTypes, null);
            if (m == null) { why = "PlayModeView.GetMainPlayModeView() not found"; return null; }
            var view = m.Invoke(null, null);
            if (view == null || (view is UnityEngine.Object uo && uo == null))
            {
                why = "No Game view is open (PlayModeView.GetMainPlayModeView() returned null)";
                return null;
            }
            return view;
        }

        internal static RenderTexture GetPlayModeViewTargetTexture(out string why)
        {
            var view = GetMainPlayModeView(out why);
            if (view == null) return null;

            // Private fields declared on PlayModeView are invisible through the
            // derived GameView type, so walk the hierarchy.
            for (var t = view.GetType(); t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var name in TargetTextureMemberNames)
                {
                    object value = null;
                    var prop = t.GetProperty(name, AnyInstance);
                    if (prop != null && typeof(RenderTexture).IsAssignableFrom(prop.PropertyType) && prop.GetIndexParameters().Length == 0)
                        value = prop.GetValue(view, null);
                    if (value == null)
                    {
                        var field = t.GetField(name, AnyInstance);
                        if (field != null && typeof(RenderTexture).IsAssignableFrom(field.FieldType))
                            value = field.GetValue(view);
                    }
                    var rt = value as RenderTexture;
                    if (rt == null) continue;
                    if (rt.width < 1 || rt.height < 1 || !rt.IsCreated())
                    {
                        why = $"PlayModeView.{name} exists but has not been rendered yet ({rt.width}x{rt.height}); make sure the Game view is visible and play mode is not paused";
                        return null;
                    }
                    return rt;
                }
            }
            why = "PlayModeView render target not found (tried " + string.Join(", ", TargetTextureMemberNames) + ")";
            return null;
        }

        internal static Vector2 GetMainPlayModeViewTargetSize(out string why)
        {
            why = null;
            var type = PlayModeViewType;
            if (type == null) { why = "UnityEditor.PlayModeView type not found"; return Vector2.zero; }
            var m = type.GetMethod("GetMainPlayModeViewTargetSize", AnyStatic, null, Type.EmptyTypes, null);
            if (m == null) { why = "PlayModeView.GetMainPlayModeViewTargetSize() not found"; return Vector2.zero; }
            var result = m.Invoke(null, null);
            if (result is Vector2 v) return v;
            if (result is Vector2Int vi) return new Vector2(vi.x, vi.y);
            why = "PlayModeView.GetMainPlayModeViewTargetSize() returned " + (result?.GetType().Name ?? "null");
            return Vector2.zero;
        }

        // Kept alive across calls: ScreenCapture may complete the grab at the
        // end of a later frame, so the target must not be destroyed under it.
        private static RenderTexture s_ScreenCaptureRt;

        private static bool TryScreenCaptureIntoTexture(int width, int height, out Texture2D tex, out string why)
        {
            tex = null;
            why = null;
            (width, height) = ClampDimensions(width, height);

            if (s_ScreenCaptureRt != null && (s_ScreenCaptureRt.width != width || s_ScreenCaptureRt.height != height))
            {
                UnityEngine.Object.DestroyImmediate(s_ScreenCaptureRt);
                s_ScreenCaptureRt = null;
            }
            if (s_ScreenCaptureRt == null)
            {
                s_ScreenCaptureRt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32) { name = "UnityMCP ScreenCapture RT", hideFlags = HideFlags.HideAndDontSave };
                s_ScreenCaptureRt.Create();
            }

            var sentinel = new Color(1f, 0f, 1f, 1f);
            var prevActive = RenderTexture.active;
            try
            {
                RenderTexture.active = s_ScreenCaptureRt;
                GL.Clear(true, true, sentinel);
                RenderTexture.active = prevActive;

                ScreenCapture.CaptureScreenshotIntoRenderTexture(s_ScreenCaptureRt);

                tex = ReadPixelsFrom(s_ScreenCaptureRt);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            if (LooksLikeSentinel(tex, sentinel))
            {
                UnityEngine.Object.DestroyImmediate(tex);
                tex = null;
                why = "ScreenCapture.CaptureScreenshotIntoRenderTexture did not complete synchronously (it is queued for the end of the next rendered frame)";
                return false;
            }
            return true;
        }

        /// <summary>True when a sparse sample of the texture is still entirely the sentinel clear colour.</summary>
        private static bool LooksLikeSentinel(Texture2D tex, Color sentinel)
        {
            var s = (Color32)sentinel;
            var w = tex.width;
            var h = tex.height;
            var px = tex.GetPixels32();
            const int Steps = 8;
            for (var iy = 0; iy < Steps; iy++)
            {
                var y = (int)((long)h * iy / Steps);
                for (var ix = 0; ix < Steps; ix++)
                {
                    var x = (int)((long)w * ix / Steps);
                    var c = px[y * w + x];
                    if (Math.Abs(c.r - s.r) > 2 || Math.Abs(c.g - s.g) > 2 || Math.Abs(c.b - s.b) > 2)
                        return false;
                }
            }
            return true;
        }
    }
}

#endif
