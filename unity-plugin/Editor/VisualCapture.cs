// VisualCapture — capture specs, synchronous renders into top-down Color32[]
// arrays, image file IO, environment fingerprints and the renderer-hiding
// scope shared by visual_compare / visual_baseline / capture_ab /
// capture_buffers.
//
// Every render here is synchronous and restores what it touches in finally
// blocks: camera targetTexture, RenderTexture.active, temporary cameras
// (HideAndDontSave, destroyed) and Renderer.forceRenderingOff (a runtime-only,
// non-serialized flag — hiding through it never dirties the scene).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    /// <summary>A captured or loaded image: top-down row-major pixels.</summary>
    internal sealed class VisualImage
    {
        public Color32[] Pixels;
        public int Width;
        public int Height;
        /// <summary>Human-readable origin ("file:…", "camera:/Main Camera", "scene view", …).</summary>
        public string Origin;
    }

    /// <summary>Camera pose snapshot so a capture can be repeated from exactly the same viewpoint.</summary>
    internal sealed class CameraPose
    {
        public Vector3 Position;
        public Vector3 Euler;
        public bool Orthographic;
        public float FieldOfView = 60f;
        public float OrthographicSize = 5f;
        public float Near = 0.3f;
        public float Far = 1000f;

        public static CameraPose From(Camera cam) => new CameraPose
        {
            Position = cam.transform.position,
            Euler = cam.transform.eulerAngles,
            Orthographic = cam.orthographic,
            FieldOfView = cam.fieldOfView,
            OrthographicSize = cam.orthographicSize,
            Near = cam.nearClipPlane,
            Far = cam.farClipPlane,
        };

        public void ApplyTo(Camera cam)
        {
            cam.transform.SetPositionAndRotation(Position, Quaternion.Euler(Euler));
            cam.orthographic = Orthographic;
            cam.fieldOfView = FieldOfView;
            cam.orthographicSize = OrthographicSize;
            cam.nearClipPlane = Near;
            cam.farClipPlane = Far;
        }

        public Dictionary<string, object> ToDict() => new Dictionary<string, object>
        {
            { "position", Vec(Position) },
            { "rotation", Vec(Euler) },
            { "orthographic", Orthographic },
            { "fieldOfView", FieldOfView },
            { "orthographicSize", OrthographicSize },
            { "near", Near },
            { "far", Far },
        };

        public static CameraPose FromDict(Dictionary<string, object> d)
        {
            if (d == null) return null;
            var p = new CameraPose();
            if (d.TryGetValue("position", out var pos)) p.Position = ParseVec(pos, p.Position);
            if (d.TryGetValue("rotation", out var rot)) p.Euler = ParseVec(rot, p.Euler);
            p.Orthographic = ToolRegistry.GetBool(d, "orthographic", p.Orthographic);
            p.FieldOfView = ToolRegistry.GetFloat(d, "fieldOfView", p.FieldOfView);
            p.OrthographicSize = ToolRegistry.GetFloat(d, "orthographicSize", p.OrthographicSize);
            p.Near = ToolRegistry.GetFloat(d, "near", p.Near);
            p.Far = ToolRegistry.GetFloat(d, "far", p.Far);
            return p;
        }

        private static Dictionary<string, object> Vec(Vector3 v) => new Dictionary<string, object>
        {
            { "x", (double)v.x }, { "y", (double)v.y }, { "z", (double)v.z }
        };

        private static Vector3 ParseVec(object raw, Vector3 fallback)
        {
            if (raw is Dictionary<string, object> d)
                return new Vector3(ToolRegistry.GetFloat(d, "x", fallback.x), ToolRegistry.GetFloat(d, "y", fallback.y), ToolRegistry.GetFloat(d, "z", fallback.z));
            if (raw is List<object> l && l.Count >= 3)
            {
                float F(object o, float f) => o != null && float.TryParse(Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : f;
                return new Vector3(F(l[0], fallback.x), F(l[1], fallback.y), F(l[2], fallback.z));
            }
            return fallback;
        }
    }

    /// <summary>
    /// What to capture: view scene|game, or an explicit camera handle;
    /// source camera (offscreen render) | screen (composited Game view,
    /// play mode); width/height; optional pose (render through a temporary
    /// camera that copies the source camera's settings but uses this pose).
    /// </summary>
    internal sealed class CaptureSpec
    {
        public const int DefaultWidth = 1280;
        public const int DefaultHeight = 720;

        public string View = "scene";
        /// <summary>Raw camera handle (string or {globalId|hierarchyPath|…}); overrides View.</summary>
        public object Camera;
        public string Source = "camera";
        public int Width = DefaultWidth;
        public int Height = DefaultHeight;
        public CameraPose Pose;

        public bool IsScreen => string.Equals(Source, "screen", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Read a spec from a dictionary (flat tool args or a nested spec):
        /// view, camera, source, width, height, pose. Missing size → 1280x720.
        /// </summary>
        public static bool TryParse(Dictionary<string, object> d, out CaptureSpec spec, out string error)
        {
            spec = new CaptureSpec();
            error = null;
            if (d == null) return true;
            spec.Source = ToolRegistry.GetString(d, "source", "camera").ToLowerInvariant();
            // The screen source only exists for the Game view, so it implies view:"game".
            spec.View = ToolRegistry.GetString(d, "view", spec.Source == "screen" ? "game" : "scene").ToLowerInvariant();
            if (d.TryGetValue("camera", out var cam) && cam != null && cam.ToString().Length > 0) spec.Camera = cam;
            var w = ToolRegistry.GetInt(d, "width", 0);
            var h = ToolRegistry.GetInt(d, "height", 0);
            (spec.Width, spec.Height) = CaptureCore.ClampDimensions(w > 0 ? w : DefaultWidth, h > 0 ? h : DefaultHeight);
            if (d.TryGetValue("pose", out var pose) && pose is Dictionary<string, object> pd) spec.Pose = CameraPose.FromDict(pd);

            if (spec.View != "scene" && spec.View != "game")
            {
                error = $"view must be \"scene\" or \"game\" (got \"{spec.View}\"); pass camera:<handle> to render a specific camera.";
                return false;
            }
            if (spec.Source != "camera" && spec.Source != "screen")
            {
                error = $"source must be \"camera\" or \"screen\" (got \"{spec.Source}\").";
                return false;
            }
            if (spec.IsScreen && (spec.Camera != null || spec.View != "game"))
            {
                error = "source:\"screen\" grabs the composited Game view; use view:\"game\" without camera (or source:\"camera\").";
                return false;
            }
            return true;
        }

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>
            {
                { "view", View },
                { "source", Source },
                { "width", Width },
                { "height", Height },
            };
            if (Camera != null) d["camera"] = Camera;
            if (Pose != null) d["pose"] = Pose.ToDict();
            return d;
        }

        public string Describe() =>
            IsScreen ? "screen (composited Game view)"
            : Camera != null ? "camera " + (Camera is Dictionary<string, object> cd ? MiniJSON.Serialize(cd) : Camera.ToString())
            : View == "game" ? "game view (Camera.main)" : "scene view camera";
    }

    internal static class VisualCapture
    {
        // ─── Camera resolution ───────────────────────────────────────────

        /// <summary>Resolve a camera handle (any ObjectRefResolver form; a GameObject must carry a Camera).</summary>
        public static Camera ResolveCameraHandle(object raw, out Dictionary<string, object> error)
        {
            error = null;
            // "main" means Camera.main, as in `record` — unless an object is literally named "main".
            if (raw is string s && string.Equals(s.Trim(), "main", StringComparison.OrdinalIgnoreCase)
                && GameObject.Find(s.Trim()) == null)
            {
                if (Camera.main != null) return Camera.main;
                error = ToolError.NotFound("Camera", new List<string> { "main: no enabled camera tagged MainCamera" }, "Tag a camera MainCamera, or pass its hierarchy path (\"/Main Camera\"), name, instanceId or globalId.");
                return null;
            }
            // A stored {globalId, hierarchyPath, name} block: try each form in turn
            // (globalId alone fails for unsaved scenes).
            if (raw is Dictionary<string, object> d)
            {
                var tried = new List<string>();
                foreach (var key in new[] { "globalId", "hierarchyPath", "instanceId", "name" })
                {
                    if (!d.TryGetValue(key, out var v) || v == null || v.ToString().Length == 0) continue;
                    var h = ObjectRefResolver.ParseHandle(new Dictionary<string, object> { { key, v } });
                    var cam = AsCamera(ObjectRefResolver.Resolve(h, out var why));
                    if (cam != null) return cam;
                    tried.Add($"{key}:{v}" + (why != null ? $" ({why})" : ""));
                }
                if (tried.Count > 0)
                {
                    error = ToolError.NotFound("Camera", tried, "Pass camera as a hierarchy path (\"/Main Camera\"), name, instanceId or globalId of a GameObject with a Camera.");
                    return null;
                }
            }

            var handle = ObjectRefResolver.ParseHandle(raw);
            if (handle.IsEmpty)
            {
                error = ToolError.InvalidArgs("camera must be an object handle ({globalId|hierarchyPath|instanceId|name}) or a string.");
                return null;
            }
            var obj = ObjectRefResolver.Resolve(handle, out var reason);
            var c = AsCamera(obj);
            if (c != null) return c;
            error = obj != null
                ? ToolError.InvalidArgs($"'{obj.name}' has no Camera component.")
                : ToolError.NotFound("Camera", new[] { handle + (reason != null ? $" ({reason})" : "") },
                    "Pass camera as a hierarchy path (\"/Main Camera\"), name, instanceId or globalId of a GameObject with a Camera.");
            return null;
        }

        private static Camera AsCamera(UnityEngine.Object obj)
        {
            if (obj is Camera c) return c;
            if (obj is GameObject go) return go.GetComponent<Camera>();
            if (obj is Component comp) return comp.GetComponent<Camera>();
            return null;
        }

        /// <summary>The camera a (non-screen) spec renders through, before any pose override.</summary>
        public static Camera ResolveSpecCamera(CaptureSpec spec, out Dictionary<string, object> error)
        {
            error = null;
            if (spec.Camera != null) return ResolveCameraHandle(spec.Camera, out error);
            if (spec.View == "game")
            {
                var main = Camera.main;
                if (main == null)
                    error = ToolError.Make(ToolErrorCodes.ObjectNotFound, "No main camera found (tag a camera MainCamera, pass camera:<handle>, or use view:\"scene\").", null, false);
                return main;
            }
            var sv = SceneView.lastActiveSceneView;
            if (sv == null || sv.camera == null)
            {
                error = ToolError.Make(ToolErrorCodes.NotSupported,
                    "No active Scene view (none is open — e.g. a batchmode editor).",
                    "Open a Scene view, or pass camera:<handle> / view:\"game\".", false);
                return null;
            }
            return sv.camera;
        }

        /// <summary>Compact identity of a camera for results and baseline sidecars.</summary>
        public static Dictionary<string, object> DescribeCamera(Camera cam)
        {
            var d = new Dictionary<string, object> { { "name", cam.name } };
            if (cam.cameraType == CameraType.SceneView) { d["sceneView"] = true; return d; }
            var desc = ObjectRefResolver.Describe(cam.gameObject);
            if (desc != null)
            {
                if (desc.TryGetValue("hierarchyPath", out var hp)) d["hierarchyPath"] = hp;
                if (desc.TryGetValue("globalId", out var gid)) d["globalId"] = gid;
            }
            return d;
        }

        // ─── Rendering ───────────────────────────────────────────────────

        /// <summary>
        /// Capture per spec. Offscreen renders do one warm-up render first
        /// (a camera's first Render() can skip the skybox / lighting setup),
        /// so two captures of an unchanged scene match.
        /// </summary>
        public static VisualImage Capture(CaptureSpec spec, out Dictionary<string, object> error)
        {
            error = null;
            if (spec.IsScreen)
            {
                if (!Application.isPlaying)
                {
                    error = ToolError.NotSupported("source:\"screen\" requires play mode — the composited Game view only exists while the game renders.", "Use source:\"camera\" (offscreen render) or enter play mode.");
                    return null;
                }
                Texture2D screen = null;
                try
                {
                    if (!CaptureCore.TryCaptureScreen(out screen, out var reason))
                    {
                        error = ToolError.NotSupported("Could not read the Game view backbuffer synchronously: " + reason, "Use source:\"camera\".");
                        return null;
                    }
                    return FromTexture(screen, "screen");
                }
                finally
                {
                    if (screen != null) UnityEngine.Object.DestroyImmediate(screen);
                }
            }

            var cam = ResolveSpecCamera(spec, out error);
            if (cam == null) return null;
            var origin = cam.cameraType == CameraType.SceneView ? "scene view" : "camera:" + (ObjectRefResolver.HierarchyPath(cam.gameObject) ?? cam.name);
            if (spec.Pose != null)
            {
                using (var temp = new TempCamera(cam, spec.Pose))
                    return RenderToImage(temp.Camera, spec.Width, spec.Height, true, origin + " (saved pose)");
            }
            return RenderToImage(cam, spec.Width, spec.Height, true, origin);
        }

        /// <summary>Render a camera into a top-down image (optionally after a warm-up render).</summary>
        public static VisualImage RenderToImage(Camera cam, int width, int height, bool warmup, string origin)
        {
            Texture2D tex = null;
            try
            {
                if (warmup)
                {
                    var w = CaptureCore.RenderCamera(cam, width, height);
                    UnityEngine.Object.DestroyImmediate(w);
                }
                tex = CaptureCore.RenderCamera(cam, width, height);
                return FromTexture(tex, origin);
            }
            finally
            {
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        /// <summary>A hidden temporary camera copying <paramref name="source"/>'s settings, optionally re-posed. Destroyed on Dispose.</summary>
        internal sealed class TempCamera : IDisposable
        {
            private GameObject _go;
            public Camera Camera { get; }

            public TempCamera(Camera source, CameraPose pose)
            {
                _go = new GameObject("UnityMCP_VisualCamera") { hideFlags = HideFlags.HideAndDontSave };
                Camera = _go.AddComponent<Camera>();
                if (source != null) Camera.CopyFrom(source);
                Camera.enabled = false;
                Camera.cameraType = CameraType.Game;
                Camera.targetTexture = null;
                if (pose != null) pose.ApplyTo(Camera);
            }

            public void Dispose()
            {
                if (_go != null) UnityEngine.Object.DestroyImmediate(_go);
                _go = null;
            }
        }

        // ─── Texture ⇄ image conversion ──────────────────────────────────

        public static VisualImage FromTexture(Texture2D tex, string origin)
        {
            var px = tex.GetPixels32();
            VisualDiff.FlipRows(px, tex.width, tex.height);
            return new VisualImage { Pixels = px, Width = tex.width, Height = tex.height, Origin = origin };
        }

        /// <summary>Top-down pixels → new RGBA32 Texture2D (caller destroys).</summary>
        public static Texture2D ToTexture(Color32[] topDown, int width, int height)
        {
            var copy = (Color32[])topDown.Clone();
            VisualDiff.FlipRows(copy, width, height);
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            tex.SetPixels32(copy);
            tex.Apply();
            return tex;
        }

        public static byte[] EncodePng(Color32[] topDown, int width, int height)
        {
            var tex = ToTexture(topDown, width, height);
            try { return tex.EncodeToPNG(); }
            finally { UnityEngine.Object.DestroyImmediate(tex); }
        }

        /// <summary>Write a PNG at a resolved absolute path (parent folders created).</summary>
        public static void WritePngFile(string fullPath, Color32[] topDown, int width, int height)
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(fullPath, EncodePng(topDown, width, height));
        }

        /// <summary>
        /// Shape an image result exactly like camera_capture (format, width,
        /// height, savedTo?, image?/encoding?, inlineWidth?/inlineHeight?).
        /// </summary>
        public static Dictionary<string, object> EncodeImage(Color32[] topDown, int width, int height, string outputPath, bool includeInline, int maxResolution)
        {
            var tex = ToTexture(topDown, width, height);
            try { return CaptureCore.EncodeResult(tex, outputPath, includeInline, maxResolution); }
            finally { UnityEngine.Object.DestroyImmediate(tex); }
        }

        /// <summary>Load a PNG/JPG (absolute, or relative to the project root).</summary>
        public static VisualImage LoadImage(string path, out Dictionary<string, object> error)
        {
            error = null;
            string full;
            try { full = CaptureCore.ResolveOutputPath(path); }
            catch (Exception ex)
            {
                error = ToolError.InvalidArgs($"invalid image path '{path}': {ex.Message}");
                return null;
            }
            if (full == null || !File.Exists(full))
            {
                error = ToolError.NotFound($"Image file '{path}'", full != null ? new[] { full } : null, "Pass an absolute path or one relative to the project root (parent of Assets/).");
                return null;
            }
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                if (!tex.LoadImage(File.ReadAllBytes(full)))
                {
                    error = ToolError.InvalidArgs($"'{full}' is not a PNG or JPG image Unity can decode.");
                    return null;
                }
                return FromTexture(tex, "file:" + full);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        // ─── Environment fingerprint ─────────────────────────────────────

        public static string RenderPipelineName()
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            if (rp == null) return "Built-in";
            var t = rp.GetType().Name;
            if (t.IndexOf("Universal", StringComparison.Ordinal) >= 0) return "URP";
            if (t.IndexOf("HDRenderPipeline", StringComparison.Ordinal) >= 0 || t.IndexOf("HighDefinition", StringComparison.Ordinal) >= 0) return "HDRP";
            return t;
        }

        public static Dictionary<string, object> EnvironmentInfo()
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            var level = QualitySettings.GetQualityLevel();
            var names = QualitySettings.names;
            return new Dictionary<string, object>
            {
                { "unityVersion", Application.unityVersion },
                { "renderPipeline", RenderPipelineName() },
                { "renderPipelineAsset", rp != null ? rp.name : null },
                { "colorSpace", QualitySettings.activeColorSpace.ToString() },
                { "qualityLevel", level >= 0 && level < names.Length ? names[level] : level.ToString() },
                { "graphicsDeviceType", SystemInfo.graphicsDeviceType.ToString() },
                { "platform", Application.platform.ToString() },
            };
        }

        /// <summary>Pure: list human-readable differences between a saved and the current environment.</summary>
        public static List<object> CompareEnvironment(Dictionary<string, object> saved, Dictionary<string, object> now)
        {
            var warnings = new List<object>();
            if (saved == null || now == null) return warnings;
            foreach (var key in new[] { "renderPipeline", "renderPipelineAsset", "colorSpace", "qualityLevel", "graphicsDeviceType", "unityVersion" })
            {
                saved.TryGetValue(key, out var a);
                now.TryGetValue(key, out var b);
                var sa = a?.ToString() ?? "";
                var sb = b?.ToString() ?? "";
                if (!string.Equals(sa, sb, StringComparison.Ordinal))
                    warnings.Add($"{key} differs: baseline '{sa}', now '{sb}'");
            }
            return warnings;
        }

        /// <summary>
        /// Whether a capture taken now is reproducible, plus a hint when it is
        /// not. Besides running play mode, live particle systems and VFX
        /// graphs keep simulating (also in edit mode: the selected particle
        /// system's preview, every enabled VisualEffect), so they are listed
        /// as nondeterministicSources.
        /// </summary>
        public static Dictionary<string, object> Determinism(CaptureSpec spec)
        {
            var playing = Application.isPlaying;
            var paused = EditorApplication.isPaused;
            // A paused player freezes particles/VFX too; otherwise scan for live simulations.
            var sources = playing && paused ? new List<object>() : FindNondeterministicSources(MaxListedSources, out _);
            var total = sources.Count;
            if (sources.Count >= MaxListedSources) FindNondeterministicSources(int.MaxValue, out total);
            var d = new Dictionary<string, object>
            {
                { "playMode", playing },
                { "paused", paused },
                { "deterministic", IsDeterministic(playing, paused, total) },
            };
            if (total > 0)
            {
                d["nondeterministicSources"] = sources;
                if (total > sources.Count) d["nondeterministicSourcesTotal"] = total;
                d["advice"] = "Particle systems / VFX graphs are simulating, so two captures will differ. Freeze them first: pause them (particles {action:\"pause\"}, VisualEffect.pause = true), or put particles at a fixed time with particles {action:\"simulate\", time:t} (ParticleSystem.Simulate(t, true, true)); or exclude their area with ignoreRegions.";
            }
            if (playing && !paused)
                d["note"] = "Play mode is running: the scene changes every frame, so captures are not reproducible. Pause first (manage_editor pause, or wait_for … onMet:{pause:true}).";
            else if (spec != null && spec.Camera == null && spec.View == "scene" && spec.Pose == null)
                d["note"] = "The Scene view camera moves with the user; baselines snapshot its pose so checks re-render from the same viewpoint.";
            return d;
        }

        private const int MaxListedSources = 20;

        /// <summary>Pure: the overall verdict.</summary>
        internal static bool IsDeterministic(bool playing, bool paused, int liveSources) => (!playing || paused) && liveSources == 0;

        /// <summary>Pure: does a particle system with this state change between two captures?</summary>
        internal static bool IsParticleSystemLive(bool isPlaying, bool isPaused, bool isEmitting) =>
            !isPaused && (isPlaying || isEmitting);

        /// <summary>Pure: does a VisualEffect with this state change between two captures?</summary>
        internal static bool IsVisualEffectLive(bool enabledAndActive, bool hasAsset, bool pause, float playRate) =>
            enabledAndActive && hasAsset && !pause && playRate > 0f;

        /// <summary>Live ParticleSystems (playing/emitting, incl. the edit-mode preview of the selected one) and enabled, unpaused VisualEffects in loaded scenes.</summary>
        internal static List<object> FindNondeterministicSources(int max, out int total)
        {
            var list = new List<object>();
            total = 0;
#if UNITY_MCP_HAS_PARTICLESYSTEM
            var selected = new HashSet<GameObject>(Selection.gameObjects);
#if UNITY_6000_4_OR_NEWER
            foreach (var ps in UnityEngine.Object.FindObjectsByType<ParticleSystem>())
#else
            foreach (var ps in UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None))
#endif
            {
                try
                {
                    if (ps == null || !ps.gameObject.activeInHierarchy || !ps.gameObject.scene.IsValid() || !ps.gameObject.scene.isLoaded) continue;
                    if (!IsParticleSystemLive(ps.isPlaying, ps.isPaused, ps.isEmitting)) continue;
                    total++;
                    if (list.Count >= max) continue;
                    var preview = !Application.isPlaying && IsSelectedOrChildOfSelected(ps.transform, selected);
                    list.Add(new Dictionary<string, object>
                    {
                        { "kind", "ParticleSystem" },
                        { "hierarchyPath", ObjectRefResolver.HierarchyPath(ps.gameObject) },
                        { "isPlaying", ps.isPlaying },
                        { "isEmitting", ps.isEmitting },
                        { "particleCount", ps.particleCount },
                        { "reason", preview ? "edit-mode preview of the selected particle system is simulating" : "particle system is playing" },
                    });
                }
                catch (Exception) { }
            }
#endif
            var vfxType = VisualEffectType;
            if (vfxType != null)
            {
                // FindObjectsOfTypeAll also returns prefab assets; the scene check below keeps scene instances only.
                foreach (var o in Resources.FindObjectsOfTypeAll(vfxType))
                {
                    try
                    {
                        var b = o as Behaviour;
                        if (b == null || EditorUtility.IsPersistent(b) || !b.gameObject.scene.IsValid() || !b.gameObject.scene.isLoaded) continue;
                        var hasAsset = GetProp(o, "visualEffectAsset") is UnityEngine.Object asset && asset != null;
                        var pause = GetProp(o, "pause") is bool p && p;
                        var playRate = GetProp(o, "playRate") is float pr ? pr : 1f;
                        if (!IsVisualEffectLive(b.isActiveAndEnabled, hasAsset, pause, playRate)) continue;
                        total++;
                        if (list.Count >= max) continue;
                        var entry = new Dictionary<string, object>
                        {
                            { "kind", "VisualEffect" },
                            { "hierarchyPath", ObjectRefResolver.HierarchyPath(b.gameObject) },
                            { "reason", "VFX graph is simulating (enabled, not paused)" },
                        };
                        if (GetProp(o, "aliveParticleCount") is int alive) entry["aliveParticleCount"] = alive;
                        list.Add(entry);
                    }
                    catch (Exception) { }
                }
            }
            return list;
        }

        private static bool IsSelectedOrChildOfSelected(Transform t, HashSet<GameObject> selected)
        {
            for (var cur = t; cur != null; cur = cur.parent)
                if (selected.Contains(cur.gameObject)) return true;
            return false;
        }

        private static Type s_VisualEffectType;
        private static bool s_VisualEffectTypeResolved;

        /// <summary>UnityEngine.VFX.VisualEffect (VFX module), or null when the module is not present.</summary>
        private static Type VisualEffectType
        {
            get
            {
                if (!s_VisualEffectTypeResolved)
                {
                    s_VisualEffectTypeResolved = true;
                    s_VisualEffectType = Type.GetType("UnityEngine.VFX.VisualEffect, UnityEngine.VFXModule", false);
                }
                return s_VisualEffectType;
            }
        }

        private static object GetProp(object o, string name)
        {
            try { return o.GetType().GetProperty(name)?.GetValue(o); }
            catch { return null; }
        }

        // ─── Renderer enumeration / hiding ───────────────────────────────

        /// <summary>Enabled renderers on active GameObjects in loaded scenes.</summary>
        public static List<Renderer> SceneRenderers()
        {
            var list = new List<Renderer>();
#if UNITY_6000_4_OR_NEWER
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>())
#else
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
#endif
            {
                if (r == null || !r.gameObject.scene.IsValid() || !r.gameObject.scene.isLoaded) continue;
                list.Add(r);
            }
            return list;
        }

        public static List<Terrain> SceneTerrains()
        {
            var list = new List<Terrain>();
#if UNITY_6000_4_OR_NEWER
            foreach (var t in UnityEngine.Object.FindObjectsByType<Terrain>())
#else
            foreach (var t in UnityEngine.Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None))
#endif
            {
                if (t == null || !t.gameObject.scene.IsValid() || !t.gameObject.scene.isLoaded) continue;
                list.Add(t);
            }
            return list;
        }

        /// <summary>
        /// Temporarily hides renderers via Renderer.forceRenderingOff (and
        /// terrains via drawHeightmap/drawTreesAndFoliage). Runtime-only
        /// flags: nothing is serialized, the scene is not dirtied. Dispose
        /// restores every original value.
        /// </summary>
        internal sealed class HideScope : IDisposable
        {
            private readonly List<KeyValuePair<Renderer, bool>> _renderers = new List<KeyValuePair<Renderer, bool>>();
            private readonly List<(Terrain t, bool heightmap, bool trees)> _terrains = new List<(Terrain, bool, bool)>();

            public int HiddenRenderers => _renderers.Count;
            public int HiddenTerrains => _terrains.Count;

            public void Hide(Renderer r)
            {
                if (r == null) return;
                foreach (var kv in _renderers) if (kv.Key == r) return;
                _renderers.Add(new KeyValuePair<Renderer, bool>(r, r.forceRenderingOff));
                r.forceRenderingOff = true;
            }

            public void Hide(Terrain t)
            {
                if (t == null) return;
                foreach (var e in _terrains) if (e.t == t) return;
                _terrains.Add((t, t.drawHeightmap, t.drawTreesAndFoliage));
                t.drawHeightmap = false;
                t.drawTreesAndFoliage = false;
            }

            public void Dispose()
            {
                for (var i = _renderers.Count - 1; i >= 0; i--)
                {
                    var kv = _renderers[i];
                    try { if (kv.Key != null) kv.Key.forceRenderingOff = kv.Value; }
                    catch (Exception ex) { Debug.LogWarning("[UnityMCP] could not restore renderer visibility: " + ex.Message); }
                }
                _renderers.Clear();
                for (var i = _terrains.Count - 1; i >= 0; i--)
                {
                    var e = _terrains[i];
                    try
                    {
                        if (e.t != null)
                        {
                            e.t.drawHeightmap = e.heightmap;
                            e.t.drawTreesAndFoliage = e.trees;
                        }
                    }
                    catch (Exception ex) { Debug.LogWarning("[UnityMCP] could not restore terrain visibility: " + ex.Message); }
                }
                _terrains.Clear();
            }
        }

        // ─── Projection helpers ──────────────────────────────────────────

        /// <summary>
        /// Screen-space rect (top-left origin, in a width x height image) of a
        /// world AABB as seen by <paramref name="cam"/>; null when the box is
        /// entirely behind the camera. onScreen = the rect overlaps the image.
        /// </summary>
        public static PixelRect? ProjectBounds(Camera cam, Bounds b, int width, int height, out bool onScreen)
        {
            onScreen = false;
            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = new Vector2(float.MinValue, float.MinValue);
            var any = false;
            for (var i = 0; i < 8; i++)
            {
                var corner = new Vector3(
                    (i & 1) == 0 ? b.min.x : b.max.x,
                    (i & 2) == 0 ? b.min.y : b.max.y,
                    (i & 4) == 0 ? b.min.z : b.max.z);
                var vp = cam.WorldToViewportPoint(corner);
                if (vp.z <= 0) continue;
                any = true;
                min = Vector2.Min(min, vp);
                max = Vector2.Max(max, vp);
            }
            if (!any) return null;
            var x0 = Mathf.FloorToInt(min.x * width);
            var x1 = Mathf.CeilToInt(max.x * width);
            // Viewport y is bottom-up; image rows are top-down.
            var y0 = Mathf.FloorToInt((1f - max.y) * height);
            var y1 = Mathf.CeilToInt((1f - min.y) * height);
            var rect = new PixelRect(x0, y0, x1 - x0, y1 - y0);
            onScreen = !rect.Clip(width, height).IsEmpty;
            return rect;
        }

        /// <summary>Active scene path (or name when unsaved).</summary>
        public static string ActiveSceneLabel()
        {
            var s = SceneManager.GetActiveScene();
            return string.IsNullOrEmpty(s.path) ? s.name : s.path;
        }
    }
}

#endif
