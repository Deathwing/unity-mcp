// ViewTools — camera_capture, get_selection, set_selection, run_tests.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class ViewTools
    {
        [MCPTool("camera_capture", Description = "Take a screenshot. For overlays use source=screen with view=game in Play Mode. PNG inline unless saved.", Details = "Capture a screenshot. source:\"camera\" (default) renders the Scene view or Game view camera at width x height — this does NOT include UI Toolkit / Screen Space-Overlay UI. source:\"screen\" (play mode, view:\"game\") grabs the composited Game view backbuffer including overlay UI at its true pixel size. Without outputPath the PNG is returned inline; with outputPath it is written to disk (project-relative or absolute) and returned inline only when includeInlineImage:true. maxResolution caps the longest edge of the INLINE copy only (the file keeps full resolution).", ReadOnly = true, Tags = new[] { "capture" })]
        [MCPParam("view", EnumValues = new[] { "scene", "game" }, Description = "Default scene. Screen requires game.")]
        [MCPParam("source", EnumValues = new[] { "camera", "screen" }, Description = "Camera excludes overlay UI. Screen captures native game resolution in Play Mode.")]
        [MCPParam("width", Type = "number", Description = "Camera px 1..4096 (1920)")]
        [MCPParam("height", Type = "number", Description = "Camera px 1..4096 (1080)")]
        [MCPParam("includeUI", Type = "boolean", Description = "Deprecated. True selects screen (Play Mode)")]
        [MCPParam("outputPath", Description = "PNG path, absolute or project-relative")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "Also inline saved PNG")]
        [MCPParam("maxResolution", Type = "number", Description = "Inline longest edge px (0 unlimited)")]
        internal static object CameraCapture(Dictionary<string, object> args)
        {
            var view = ToolRegistry.GetString(args, "view", "scene");
            var source = ToolRegistry.GetString(args, "source", "camera");
            var includeUI = ToolRegistry.GetBool(args, "includeUI");
            var (width, height) = CaptureCore.ClampDimensions(ToolRegistry.GetInt(args, "width", 0), ToolRegistry.GetInt(args, "height", 0));
            var output = CaptureCore.ReadOutputOptions(args);

            if (view != "scene" && view != "game")
                return CaptureCore.Error("INVALID_ARGS", $"Unknown view \"{view}\". Use \"scene\" or \"game\".");
            if (source != "camera" && source != "screen")
                return CaptureCore.Error("INVALID_ARGS", $"Unknown source \"{source}\". Use \"camera\" or \"screen\".");
            if (includeUI) source = "screen"; // legacy alias

            try
            {
                if (source == "screen")
                {
                    if (view != "game")
                        return CaptureCore.Error("INVALID_ARGS", "source:\"screen\" captures the Game view backbuffer; use view:\"game\" (or source:\"camera\" for the Scene view).");
                    if (!Application.isPlaying)
                        return CaptureCore.Error("NOT_SUPPORTED", "source:\"screen\" requires play mode — the composited Game view (with overlay UI) only exists while the game renders.", "use source:camera or enter play mode");

                    Texture2D screen = null;
                    try
                    {
                        if (CaptureCore.TryCaptureScreen(out screen, out var reason))
                        {
                            var result = CaptureCore.EncodeResult(screen, output.OutputPath, output.IncludeInline, output.MaxResolution);
                            result["source"] = "screen";
                            result["view"] = "game";
                            result["includesUI"] = true;
                            return result;
                        }

                        // Last resort: the proven-but-slow file-based grab. Only
                        // when the caller gave us a destination — it needs a
                        // rendered frame and a file round-trip.
                        if (!string.IsNullOrWhiteSpace(output.OutputPath))
                            return CaptureScreenWithUIAsync(output, reason);

                        return CaptureCore.Error("NOT_SUPPORTED", "Could not read the Game view backbuffer synchronously: " + reason,
                            "use source:camera, or pass outputPath to fall back to the frame-synchronous ScreenCapture.CaptureScreenshot path");
                    }
                    finally
                    {
                        if (screen != null) UnityEngine.Object.DestroyImmediate(screen);
                    }
                }

                Camera cam;
                if (view == "game")
                {
                    cam = Camera.main;
                    if (cam == null)
                        return CaptureCore.Error("TOOL_ERROR", "No main camera found (tag a camera MainCamera or use view:\"scene\").");
                }
                else
                {
                    var sceneView = SceneView.lastActiveSceneView;
                    if (sceneView == null || sceneView.camera == null)
                        return CaptureCore.Error("TOOL_ERROR", "No active Scene view (open one, or use view:\"game\").");
                    cam = sceneView.camera;
                }

                Texture2D tex = null;
                try
                {
                    tex = CaptureCore.RenderCamera(cam, width, height);
                    // Inline downscale = re-render at the smaller size (sharper than a blit).
                    var result = CaptureCore.EncodeResult(tex, output.OutputPath, output.IncludeInline, output.MaxResolution,
                        (w, h) => CaptureCore.RenderCamera(cam, w, h));
                    result["source"] = "camera";
                    result["view"] = view;
                    return result;
                }
                finally
                {
                    if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                }
            }
            catch (Exception ex)
            {
                return CaptureCore.Error("TOOL_ERROR", ex.Message);
            }
        }

        /// <summary>
        /// Last-resort screen grab, used only when CaptureCore.TryCaptureScreen
        /// cannot read the Game view target synchronously AND the caller gave
        /// an outputPath. ScreenCapture.CaptureScreenshot queues the composited
        /// grab for the end of the next rendered frame, so request it, then
        /// poll for the file. The result is shaped like the sync path
        /// (savedTo, optional inline copy honouring maxResolution) plus
        /// `fallback` describing why the sync path was skipped.
        /// </summary>
        private static async Task<object> CaptureScreenWithUIAsync(CaptureCore.OutputOptions output, string syncFailureReason)
        {
            var path = CaptureCore.ResolveOutputPath(output.OutputPath);

            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);

            ScreenCapture.CaptureScreenshot(path);

            // Await continuations resume on Unity's SynchronizationContext, so
            // the editor keeps pumping frames while we poll (play mode renders
            // continuously). 10 s guards against a paused/hidden game view.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!System.IO.File.Exists(path))
            {
                if (DateTime.UtcNow > deadline)
                    return CaptureCore.Error("TOOL_ERROR", "Screenshot was not written within 10s. The Game view must render a frame for ScreenCapture to complete — make sure play mode is running (not paused) and the Game view is visible. (sync path: " + syncFailureReason + ")");
                await Task.Delay(100);
            }
            // Give the writer a moment to finish flushing.
            await Task.Delay(50);

            var bytes = System.IO.File.ReadAllBytes(path);
            Texture2D tex = null;
            try
            {
                tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!tex.LoadImage(bytes))
                    return CaptureCore.Error("TOOL_ERROR", "ScreenCapture wrote a file that could not be decoded as PNG: " + path);

                var result = CaptureCore.BuildResult(tex, bytes, path, output.IncludeInline, output.MaxResolution);
                result["source"] = "screen";
                result["view"] = "game";
                result["includesUI"] = true;
                result["fallback"] = "ScreenCapture.CaptureScreenshot (async file round-trip); sync path failed: " + syncFailureReason;
                return result;
            }
            finally
            {
                if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        [MCPTool("capture_multi_angle", Description = "Frame a PNG grid. Orbit up to 64 cells. PNG inline unless saved.", Details = "Capture a framed PNG grid. Defaults to isometric, front, top and right. Supply azimuths or elevations for a repeated orthographic orbit grid (up to 64 cells, total dimensions rounded down to equal cells). Without outputPath the PNG is returned inline; with outputPath it is written to disk and returned inline only when includeInlineImage:true. maxResolution caps the inline copy only.", ReadOnly = true, Tags = new[] { "capture" })]
        [MCPParam("azimuths", Type = "array", ItemType = "number", Description = "Columns in degrees around Y (0 at -Z, 90 at +X)")]
        [MCPParam("elevations", Type = "array", ItemType = "number", Description = "Rows in degrees above horizontal (-90..90)")]
        [MCPParam("isolated", Type = "boolean", Description = "Neutral scene with visible LOD0 meshes, baked skins and unmasked sprites from focus hierarchies")]
        [MCPParam("instanceIds", Type = "array", ItemType = "string", Description = "Focus objects (all scene geometry by default)")]
        [MCPParam("names", Type = "array", ItemType = "string", Description = "Focus names, paths or handles")]
        [MCPParam("width", Type = "number", Description = "Grid px 256..4096 (1920)")]
        [MCPParam("height", Type = "number", Description = "Grid px 256..4096 (1080)")]
        [MCPParam("padding", Type = "number", Description = "Framing factor (1.15)")]
        [MCPParam("outputPath", Description = "PNG path, absolute or project-relative")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "Also inline saved PNG")]
        [MCPParam("maxResolution", Type = "number", Description = "Inline longest edge px (0 unlimited)")]
        internal static object CaptureMultiAngle(Dictionary<string, object> args)
        {
            var (width, height) = CaptureCore.ClampDimensions(ToolRegistry.GetInt(args, "width", 0), ToolRegistry.GetInt(args, "height", 0));
            var padding = ToolRegistry.GetFloat(args, "padding", 1.15f);
            var output = CaptureCore.ReadOutputOptions(args);
            width = Mathf.Clamp(width, 256, 4096);
            height = Mathf.Clamp(height, 256, 4096);
            var isolated = ToolRegistry.GetBool(args, "isolated");
            var orbit = args.ContainsKey("azimuths") || args.ContainsKey("elevations");
            if (!ReadOrbitAxis(args, "azimuths", out var azimuths))
                return ToolError.InvalidArgs("azimuths must contain 1–64 finite numbers.");
            if (!ReadOrbitAxis(args, "elevations", out var elevations))
                return ToolError.InvalidArgs("elevations must contain 1–64 numbers between -90 and 90 degrees.");
            if (azimuths.Length * elevations.Length > 64)
                return ToolError.InvalidArgs("The orbit grid can contain at most 64 views.");
            if (float.IsNaN(padding) || float.IsInfinity(padding) || padding <= 0)
                return ToolError.InvalidArgs("padding must be a positive finite number.");
            int columns = orbit ? azimuths.Length : 2, rows = orbit ? elevations.Length : 2;

            // ── Resolve focus objects → bounds ──────────────────────────
            var focus = new List<GameObject>();
            var notFound = new List<object>();
            var requested = 0;
            if (args.TryGetValue("instanceIds", out var idsRaw) && idsRaw is List<object> ids)
            {
                foreach (var idObj in ids)
                {
                    requested++;
                    long parsed = idObj is double d ? (long)d
                        : idObj is long l ? l
                        : long.TryParse(idObj?.ToString(), out var p) ? p : 0;
                    var obj = parsed != 0 ? ToolRegistry.ObjectFromId(parsed) : null;
                    var go = obj as GameObject ?? (obj as Component)?.gameObject;
                    if (go != null && go.scene.IsValid()) { if (!focus.Contains(go)) focus.Add(go); }
                    else notFound.Add("instanceId:" + (idObj?.ToString() ?? "null"));
                }
            }
            if (args.TryGetValue("names", out var namesRaw) && namesRaw is List<object> names)
            {
                foreach (var n in names)
                {
                    requested++;
                    var go = ResolveFocusName(n?.ToString());
                    if (go != null) { if (!focus.Contains(go)) focus.Add(go); }
                    else notFound.Add("name:" + (n?.ToString() ?? "null"));
                }
            }
            if (requested > 0 && focus.Count == 0)
                return ToolError.NotFound("Focus object(s) to frame", notFound.Select(o => o.ToString()),
                    "Pass instanceIds / names (or '/Hierarchy/Paths') of scene objects (find_scene_objects lists them), or omit both to frame all scene geometry.");

            if (isolated && focus.Count == 0)
                return ToolError.InvalidArgs("isolated capture requires explicit focus names or instanceIds.");
            Bounds? bounds = null;
            var lowerLods = focus.Count > 0 && (orbit || isolated) ? IsolatedCapture.LowerLods(focus) : null;
            void Encapsulate(Renderer r)
            {
                if (bounds == null) bounds = r.bounds;
                else { var b = bounds.Value; b.Encapsulate(r.bounds); bounds = b; }
            }

            if (focus.Count > 0)
            {
                Bounds? visibleBounds = null;
                foreach (var go in focus)
                    foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                    {
                        if (lowerLods != null)
                        {
                            if (!IsolatedCapture.Visible(r, lowerLods)) continue;
                            if (!IsolatedCapture.Supported(r))
                            {
                                var other = visibleBounds ?? r.bounds;
                                other.Encapsulate(r.bounds);
                                visibleBounds = other;
                                continue;
                            }
                        }
                        Encapsulate(r);
                    }
                if (!isolated && bounds == null) bounds = visibleBounds;
                // Renderless objects (empties, lights): fall back to their positions.
                if (bounds == null)
                {
                    bounds = new Bounds(focus[0].transform.position, Vector3.one);
                    foreach (var go in focus)
                    {
                        var b = bounds.Value; b.Encapsulate(go.transform.position); bounds = b;
                    }
                }
            }
            else
            {
                // FindObjectsSortMode was deprecated in Unity 6000.4; the parameterless
                // overload does not exist on older versions.
#if UNITY_6000_4_OR_NEWER
                foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>())
#else
                foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
#endif
                    Encapsulate(r);
            }

            if (bounds == null)
                return CaptureCore.Error("TOOL_ERROR", "Nothing to frame: no renderers found in the scene (and no valid focus objects given).");

            var b0 = bounds.Value;
            if (b0.size.magnitude < 0.01f) b0.size = Vector3.one;
            var radius = b0.extents.magnitude * padding;
            // Include clip planes, displaced camera coordinates, and the narrowest
            // possible inline grid cell (1px wide, up to the requested height).
            double centerMax = Math.Max(Math.Abs(b0.center.x), Math.Max(Math.Abs(b0.center.y), Math.Abs(b0.center.z)));
            var near = Mathf.Max(0.01f, radius * 0.001f);
            var far = radius * 10f;
            if (!(far > near && far <= float.MaxValue && centerMax + (double)far <= float.MaxValue &&
                  (double)radius * height <= float.MaxValue))
                return ToolError.InvalidArgs("Focus bounds and padding must produce finite camera coordinates and a usable clipping range.");

            // ── Angles: label, direction (from center to camera), orthographic? ──
            var angles = new (string label, Vector3 dir, bool ortho)[]
            {
                ("isometric", new Vector3(1f, 0.85f, -1f).normalized, false),
                ("front",     new Vector3(0f, 0f, -1f),              true),
                ("top",       new Vector3(0f, 1f, 0.0001f),          true),
                ("right",     new Vector3(1f, 0f, 0f),               true),
            };

            GameObject camGo = null;
            IsolatedCapture preview = null;
            Texture2D grid = null;
            var previousActive = RenderTexture.active;
            try
            {
                Camera cam;
                if (isolated)
                {
                    preview = IsolatedCapture.Create(focus, lowerLods);
                    if (preview.RendererCount == 0)
                        return ToolError.InvalidArgs("No supported visible meshes or unmasked sprites in the requested focus roots.");
                    cam = preview.Camera;
                }
                else
                {
                    camGo = new GameObject("MCP_MultiAngleCamera") { hideFlags = HideFlags.HideAndDontSave };
                    cam = camGo.AddComponent<Camera>();
                    cam.enabled = false;
                    cam.clearFlags = CameraClearFlags.Skybox;
                    cam.cullingMask = ~0;
                }
                cam.nearClipPlane = near;
                cam.farClipPlane = far;

                const float Fov = 40f;
                // Distance at which a sphere of `radius` fits the vertical FOV.
                var perspectiveDist = radius / Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad) * 1.1f;

                // Warm-up render: a freshly created camera often skips the
                // skybox (and some lighting) on its very first Render() call.
                cam.transform.position = b0.center + Vector3.back * radius * 2f;
                cam.transform.rotation = Quaternion.identity;
                var warm = RenderTexture.GetTemporary(16, 16, 24);
                try
                {
                    cam.targetTexture = warm;
                    cam.Render();
                }
                finally
                {
                    cam.targetTexture = null;
                    RenderTexture.active = previousActive;
                    RenderTexture.ReleaseTemporary(warm);
                }

                // Renders the grid at the given total size. Called once
                // for the main image and again (smaller) for the inline copy
                // when maxResolution asks for a downscale.
                Texture2D RenderGrid(int gridW, int gridH)
                {
                    if (gridW < columns || gridH < rows) return null; // Inline copy uses the full-grid downscaler.
                    var cellW = gridW / columns;
                    var cellH = gridH / rows;
                    var cellAspect = (float)cellW / cellH;
                    var rt = RenderTexture.GetTemporary(cellW, cellH, 24, RenderTextureFormat.ARGB32);
                    var prevActive = RenderTexture.active;
                    Texture2D tex = null;
                    try
                    {
                        tex = new Texture2D(cellW * columns, cellH * rows, TextureFormat.RGB24, false);
                        for (int i = 0; i < rows * columns; i++)
                        {
                            var row = i / columns;
                            var column = i % columns;
                            var ortho = orbit || angles[i].ortho;
                            var rotation = orbit ? Quaternion.Euler(elevations[row], -azimuths[column], 0f)
                                : Quaternion.LookRotation(-angles[i].dir, Mathf.Abs(angles[i].dir.y) > 0.99f ? Vector3.forward : Vector3.up);
                            var dir = orbit ? rotation * Vector3.back : angles[i].dir;
                            cam.transform.rotation = rotation;
                            cam.orthographic = ortho;
                            if (ortho)
                            {
                                cam.transform.position = b0.center + dir * radius * 2f;
                                // Fit the bounds sphere in both axes of the cell.
                                cam.orthographicSize = cellAspect >= 1f ? radius : radius / cellAspect;
                            }
                            else
                            {
                                cam.transform.position = b0.center + dir * perspectiveDist;
                                cam.fieldOfView = Fov;
                            }

                            cam.targetTexture = rt;
                            cam.Render();
                            cam.targetTexture = null;

                            RenderTexture.active = rt;
                            // Texture2D has a bottom-left origin; the first row is visually on top.
                            var dstX = column * cellW;
                            var dstY = (rows - 1 - row) * cellH;
                            tex.ReadPixels(new Rect(0, 0, cellW, cellH), dstX, dstY, false);
                        }
                        tex.Apply();
                        return tex;
                    }
                    catch
                    {
                        if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
                        throw;
                    }
                    finally
                    {
                        cam.targetTexture = null;
                        RenderTexture.active = prevActive;
                        RenderTexture.ReleaseTemporary(rt);
                    }
                }

                grid = RenderGrid(width, height);
                var result = CaptureCore.EncodeResult(grid, output.OutputPath, output.IncludeInline, output.MaxResolution, RenderGrid);
                result["layout"] = orbit ? $"{columns}x{rows} orbit grid — columns: azimuths, rows from top: elevations"
                    : "2x2 grid — top-left: isometric, top-right: front (-Z), bottom-left: top (down), bottom-right: right (+X)";
                if (orbit)
                {
                    result["azimuths"] = azimuths;
                    result["elevations"] = elevations;
                    result["projection"] = "orthographic";
                }
                if (isolated)
                {
                    result["isolated"] = true;
                    result["rendererCount"] = preview.RendererCount;
                    result["skippedRendererCount"] = preview.SkippedRendererCount;
                }
                result["framedCenter"] = new Dictionary<string, object> { { "x", b0.center.x }, { "y", b0.center.y }, { "z", b0.center.z } };
                result["framedSize"] = new Dictionary<string, object> { { "x", b0.size.x }, { "y", b0.size.y }, { "z", b0.size.z } };
                result["framedObjects"] = focus.Count;
                if (notFound.Count > 0)
                {
                    result["notFound"] = notFound;
                    result["argWarnings"] = new List<object> { $"{notFound.Count} of {requested} focus object(s) did not resolve and were ignored: {string.Join(", ", notFound)}" };
                }
                return result;
            }
            catch (Exception ex)
            {
                return CaptureCore.Error("TOOL_ERROR", ex.Message);
            }
            finally
            {
                RenderTexture.active = previousActive;
                if (grid != null) UnityEngine.Object.DestroyImmediate(grid);
                if (camGo != null) UnityEngine.Object.DestroyImmediate(camGo);
                preview?.Dispose();
            }
        }

        private static bool ReadOrbitAxis(Dictionary<string, object> args, string key, out float[] values)
        {
            values = new[] { 0f };
            if (!args.TryGetValue(key, out var raw)) return true;
            if (!(raw is System.Collections.IList list) || list.Count == 0 || list.Count > 64) return false;
            values = new float[list.Count];
            for (var i = 0; i < values.Length; i++)
            {
                var item = list[i];
                if (!(item is double || item is float || item is int || item is long)) return false;
                var angle = Convert.ToDouble(item);
                if (double.IsNaN(angle) || double.IsInfinity(angle)) return false;
                if (key == "elevations" && Math.Abs(angle) > 90) return false;
                values[i] = (float)(angle % 360);
            }
            return true;
        }

        /// <summary>capture_multi_angle names: GameObject.Find (active objects, paths), then any ObjectRefResolver handle form (inactive objects, globalId, …).</summary>
        private static GameObject ResolveFocusName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var go = GameObject.Find(name);
            if (go != null) return go;
            var handle = ObjectRefResolver.ParseHandle(name);
            if (handle.IsEmpty) return null;
            var obj = ObjectRefResolver.Resolve(handle, out _);
            go = obj as GameObject ?? (obj as Component)?.gameObject;
            return go != null && go.scene.IsValid() ? go : null;
        }

        [MCPTool("get_selection", Description = "Read selection. Returns scene objects, project assets and active identity.", Details = "Get the current Editor selection. selection/count: scene GameObjects ({name, instanceId, path} plus globalId/hierarchyPath/scene). assets/assetCount: selected project assets (Project window: prefabs, materials, folders, …) with assetPath, guid, fileId, globalId, type. activeObject: name of the active GameObject; active: identity of the active object (scene object or asset). totalCount = scene objects + assets.", ReadOnly = true, Tags = new[] { "gameobjects" })]
        internal static object GetSelection(Dictionary<string, object> args)
        {
            var selected = new List<Dictionary<string, object>>();
            var assets = new List<object>();
            var seen = new HashSet<UnityEngine.Object>();
            foreach (var go in Selection.gameObjects)
            {
                if (go == null || EditorUtility.IsPersistent(go) || !seen.Add(go)) continue;
                var entry = new Dictionary<string, object>
                {
                    { "name", go.name },
                    { "instanceId", ToolRegistry.GetObjectId(go) },
                    { "path", ToolRegistry.GetGameObjectPath(go) }
                };
                MergeIdentity(entry, ObjectRefResolver.Describe(go));
                selected.Add(entry);
            }
            foreach (var obj in Selection.objects)
            {
                if (obj == null || !EditorUtility.IsPersistent(obj) || !seen.Add(obj)) continue;
                var d = ObjectRefResolver.Describe(obj);
                if (d == null) continue;
                if (obj is DefaultAsset && AssetDatabase.IsValidFolder(AssetDatabase.GetAssetPath(obj))) d["isFolder"] = true;
                assets.Add(d);
            }

            var result = new Dictionary<string, object>
            {
                { "selection", selected.Cast<object>().ToList() },
                { "count", selected.Count },
                { "assets", assets },
                { "assetCount", assets.Count },
                { "totalCount", selected.Count + assets.Count },
                { "activeObject", Selection.activeGameObject != null && !EditorUtility.IsPersistent(Selection.activeGameObject) ? Selection.activeGameObject.name : null }
            };
            var active = Selection.activeObject;
            if (active != null) result["active"] = ObjectRefResolver.Describe(active);
            return result;
        }

        /// <summary>Add Describe()'s identity keys that the legacy entry does not already carry (legacy keys win).</summary>
        private static void MergeIdentity(Dictionary<string, object> entry, Dictionary<string, object> identity)
        {
            if (identity == null) return;
            foreach (var kv in identity)
                if (!entry.ContainsKey(kv.Key)) entry[kv.Key] = kv.Value;
        }

        [MCPTool("set_selection", Description = "Set selection. Empty clears it. Unresolved handles appear in notFound.", Details = "Set the selected objects in the Unity Editor (scene objects or assets). Pass target / targets (object handles, like every other tool), names, or instanceIds; an empty selection clears it. Unresolved handles are reported in notFound.", Tags = new[] { "gameobjects" })]
        [MCPParam("target", Description = "Object handle: globalId, '/Root/Child' hierarchy path, instanceId, asset guid, 'Assets/…' path, or a name.")]
        [MCPParam("targets", Type = "array", Description = "Multiple handles")]
        [MCPParam("names", Type = "array", ItemType = "string", Description = "GameObjects")]
        [MCPParam("instanceIds", Type = "array", ItemType = "string")]
        internal static object SetSelection(Dictionary<string, object> args)
        {
            var objects = new List<UnityEngine.Object>();
            var notFound = new List<object>();

            var handles = new List<object>();
            if (args.TryGetValue("target", out var single) && single != null) handles.Add(single);
            if (args.TryGetValue("targets", out var many) && many is List<object> list) handles.AddRange(list.Where(h => h != null));
            foreach (var h in handles)
            {
                var obj = ObjectRefResolver.Resolve(ObjectRefResolver.ParseHandle(h), out _);
                if (obj != null) objects.Add(obj);
                else notFound.Add(h);
            }

            if (args.ContainsKey("names") && args["names"] is List<object> names)
            {
                foreach (var name in names)
                {
                    var go = GameObject.Find(name.ToString());
                    if (go != null) objects.Add(go);
                }
            }

            if (args.ContainsKey("instanceIds") && args["instanceIds"] is List<object> ids)
            {
                foreach (var id in ids)
                {
                    long parsed = id is double d ? (long)d
                        : id is long l ? l
                        : long.TryParse(id?.ToString(), out var p) ? p : 0;
                    if (parsed != 0)
                    {
                        var obj = ToolRegistry.ObjectFromId(parsed);
                        if (obj != null) objects.Add(obj);
                    }
                }
            }

            objects = objects.Distinct().ToList();
            Selection.objects = objects.ToArray();
            var result = new Dictionary<string, object>
            {
                { "selected", objects.Count },
                { "names", objects.Select(o => o.name).ToList() }
            };
            if (notFound.Count > 0) result["notFound"] = notFound;
            return result;
        }

#if !UNITY_MCP_HAS_TESTFRAMEWORK
        // Reflection fallback compiled only when com.unity.test-framework is absent. With the
        // package installed, Editor/TestBridge/TestRunTools.cs serves run_tests with structured results.
        [MCPTool("run_tests", Description = "List or run tests. Runs start asynchronously.", Details = "List or run Unity Test Runner tests. Listing is synchronous; running starts async—check console for results.", Tags = new[] { "tests" })]
        [MCPParam("action", EnumValues = new[] { "list", "run" }, Description = "Default list")]
        [MCPParam("mode", EnumValues = new[] { "edit", "play" }, Description = "Default edit")]
        [MCPParam("filter", Description = "Test name substring")]
        internal static object RunTests(Dictionary<string, object> args)
        {
            if (args.ContainsKey("exactNames") || args.ContainsKey("excludeNames") || args.ContainsKey("excludeCategories"))
                return ToolError.NotSupported("Exact test selection and exclusions require the Unity Test Framework package.");
            var action = ToolRegistry.GetString(args, "action", "list");
            var mode = ToolRegistry.GetString(args, "mode", "edit");
            var filter = ToolRegistry.GetString(args, "filter", "");

            if (action == "list")
            {
                // Discover tests via reflection — no compile-time dependency on test-framework
                var tests = new List<Dictionary<string, object>>();
                foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic) continue;
                    System.Type[] types;
                    try { types = asm.GetTypes(); }
                    catch (System.Reflection.ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
                    catch { continue; }

                    foreach (var type in types)
                    {
                        System.Reflection.MethodInfo[] methods;
                        try { methods = type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance); }
                        catch { continue; }

                        foreach (var method in methods)
                        {
                            object[] attrs;
                            try { attrs = method.GetCustomAttributes(false); }
                            catch { continue; }

                            bool isTest = attrs.Any(a =>
                            {
                                var name = a.GetType().Name;
                                return name == "TestAttribute" || name == "UnityTestAttribute" || name == "TestCaseAttribute";
                            });
                            if (!isTest) continue;

                            var fullName = $"{type.FullName}.{method.Name}";
                            if (!string.IsNullOrEmpty(filter) && !fullName.Contains(filter, System.StringComparison.OrdinalIgnoreCase))
                                continue;

                            tests.Add(new Dictionary<string, object>
                            {
                                { "name", method.Name },
                                { "fullName", fullName },
                                { "class", type.FullName },
                                { "assembly", asm.GetName().Name }
                            });
                        }
                    }
                }
                return new Dictionary<string, object> { { "tests", tests }, { "count", tests.Count } };
            }

            if (action == "run")
            {
                // Invoke TestRunnerApi via reflection to avoid asmdef dependency
                var apiType = System.Type.GetType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi, UnityEditor.TestRunner");
                if (apiType == null)
                    return new Dictionary<string, object> { { "error", "Unity Test Framework not found. Ensure com.unity.test-framework is installed." } };

                var filterType = System.Type.GetType("UnityEditor.TestTools.TestRunner.Api.Filter, UnityEditor.TestRunner");
                var testModeType = System.Type.GetType("UnityEditor.TestTools.TestRunner.Api.TestMode, UnityEditor.TestRunner");
                var execSettingsType = System.Type.GetType("UnityEditor.TestTools.TestRunner.Api.ExecutionSettings, UnityEditor.TestRunner");
                if (filterType == null || testModeType == null || execSettingsType == null)
                    return new Dictionary<string, object> { { "error", "Test Framework API types not resolved" } };

                try
                {
                    var api = ScriptableObject.CreateInstance(apiType);
                    var filterObj = System.Activator.CreateInstance(filterType);

                    // NOTE: Filter's members (testMode, assemblyNames, groupNames, …) are
                    // public FIELDS, not properties — GetProperty() returns null and a
                    // ?.SetValue silently no-ops, leaving a default filter that runs
                    // nothing. Support both layouts defensively.
                    void SetFilterMember(string name, object value)
                    {
                        var f = filterType.GetField(name);
                        if (f != null) { f.SetValue(filterObj, value); return; }
                        filterType.GetProperty(name)?.SetValue(filterObj, value);
                    }

                    int testModeValue = mode == "play" ? 2 : 1; // EditMode=1, PlayMode=2
                    SetFilterMember("testMode", System.Enum.ToObject(testModeType, testModeValue));

                    // Explicitly target every loaded assembly that references nunit.framework.
                    // Without assemblyNames the Test Runner can skip package test
                    // assemblies even when listed in the manifest's testables.
                    var testAssemblies = System.AppDomain.CurrentDomain.GetAssemblies()
                        .Where(a => !a.IsDynamic)
                        .Where(a =>
                        {
                            try { return a.GetReferencedAssemblies().Any(r => r.Name == "nunit.framework"); }
                            catch { return false; }
                        })
                        .Select(a => a.GetName().Name)
                        .ToArray();
                    if (testAssemblies.Length > 0)
                        SetFilterMember("assemblyNames", testAssemblies);

                    if (!string.IsNullOrEmpty(filter))
                    {
                        // groupNames are regex patterns matched against full test names —
                        // wrap the escaped filter in .* so it behaves as a substring
                        // match. testNames would require exact full-name matches.
                        SetFilterMember("groupNames", new[] { ".*" + System.Text.RegularExpressions.Regex.Escape(filter) + ".*" });
                    }

                    var settings = System.Activator.CreateInstance(execSettingsType, filterObj);
                    apiType.GetMethod("Execute")?.Invoke(api, new[] { settings });

                    return new Dictionary<string, object>
                    {
                        { "status", "started" },
                        { "mode", mode },
                        { "filter", filter },
                        { "message", "Tests started. Use read_console to check results." }
                    };
                }
                catch (Exception ex)
                {
                    return new Dictionary<string, object> { { "error", $"Failed to start tests: {ex.Message}" } };
                }
            }

            return new Dictionary<string, object> { { "error", $"Unknown action: {action}. Use 'list' or 'run'." } };
        }
#endif // !UNITY_MCP_HAS_TESTFRAMEWORK
    }
}

#endif
