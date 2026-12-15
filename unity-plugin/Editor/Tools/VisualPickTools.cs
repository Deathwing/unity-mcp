#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class VisualPickTools
    {
        private const string CameraSchema = @"{""anyOf"":[{""type"":""string""},{""type"":""object""}]}";
        private const string PixelSchema = @"{""type"":""object"",""properties"":{""x"":{""type"":""integer""},""y"":{""type"":""integer""}},""required"":[""x"",""y""]}";
        private const string RegionSchema = @"{""type"":""object"",""properties"":{""x"":{""type"":""integer""},""y"":{""type"":""integer""},""width"":{""type"":""integer""},""height"":{""type"":""integer""}},""required"":[""x"",""y"",""width"",""height""]}";
        private const int MaxDimension = 1024;
        private static VisualPickBuffer.Frame latest;

        [MCPTool("visual_pick", Description = "Identify opaque mesh renderers, material slots and world positions at a pixel or region in a camera image.",
            Details = "Capture returns a camera PNG and a captureId for its paired object-ID buffer. Pick with that captureId or render a fresh buffer from the specified camera or view. Pixels start at the upper-left of the PNG. The buffer covers MeshRenderer and SkinnedMeshRenderer geometry and skips transparent material slots. Alpha clipping, some render states, LODs, post-processing, terrain, overlays and composited screen images have limited or no coverage. The result reports the buffer's limits.",
            ReadOnly = true, Tags = new[] { "capture/visual" })]
        [MCPParam("action", EnumValues = new[] { "capture", "pick" }, Description = "capture returns a PNG and captureId. pick (default) queries a pixel or region.")]
        [MCPParam("captureId", Description = "For pick, query the latest paired capture without rendering again.")]
        [MCPParam("camera", JsonSchema = CameraSchema, Description = "Camera or GameObject handle. Overrides view.")]
        [MCPParam("view", EnumValues = new[] { "scene", "game" }, Description = "Scene view (default) or Camera.main.")]
        [MCPParam("source", EnumValues = new[] { "camera" }, Description = "Offscreen camera image.")]
        [MCPParam("width", Type = "number", Description = "Capture width, 1–1024 pixels (default 768).")]
        [MCPParam("height", Type = "number", Description = "Capture height, 1–1024 pixels (default 432).")]
        [MCPParam("pixel", JsonSchema = PixelSchema, Description = "One pixel {x,y}, top-left origin.")]
        [MCPParam("region", JsonSchema = RegionSchema, Description = "One in-bounds rectangle {x,y,width,height}, top-left origin.")]
        [MCPParam("maxHits", Type = "number", Description = "Return up to 1–32 visible material-slot hits, sorted by pixel count (default 12).")]
        [MCPParam("includeImage", Type = "boolean", Description = "Return the paired PNG and captureId with a fresh pick (default false).")]
        internal static object Pick(Map args)
        {
            var action = ToolRegistry.GetString(args, "action", "pick");
            if (action != "capture" && action != "pick") return ToolError.InvalidArgs("Use action capture or pick.");
            var capture = action == "capture";
            if (ToolRegistry.GetString(args, "source", "camera") != "camera")
                return ToolError.NotSupported("Visual picking requires an offscreen camera capture.");
            if (args.TryGetValue("includeImage", out var imageArg) && !(imageArg is bool))
                return ToolError.InvalidArgs("includeImage must be a boolean.");
            var includeImage = capture || imageArg is true;
            if (!TryInt(args, "maxHits", 12, 1, 32, out var maxHits))
                return ToolError.InvalidArgs("maxHits must be an integer from 1 to 32.");
            if (capture && (args.ContainsKey("pixel") || args.ContainsKey("region")))
                return ToolError.InvalidArgs("Use action pick to query a pixel or region.");

            if (args.TryGetValue("captureId", out var idArg))
            {
                if (!(idArg is string id) || string.IsNullOrEmpty(id) || capture || includeImage ||
                    args.ContainsKey("camera") || args.ContainsKey("view") || args.ContainsKey("width") ||
                    args.ContainsKey("height"))
                    return ToolError.InvalidArgs("Use captureId with action pick and a pixel or region.");
                if (latest == null || latest.Id != id)
                    return ToolError.Make(ToolErrorCodes.ObjectNotFound, "Capture is no longer available.",
                        "Capture a new image and use its captureId.", false);
                if (!TryRegion(args, latest.Width, latest.Height, out var region, out var regionError))
                    return ToolError.InvalidArgs(regionError);
                return Result(latest, region, maxHits);
            }

            var view = ToolRegistry.GetString(args, "view", "scene");
            if (view != "scene" && view != "game") return ToolError.InvalidArgs("Use view scene or game.");
            if (!TryInt(args, "width", 768, 1, MaxDimension, out var width) ||
                !TryInt(args, "height", 432, 1, MaxDimension, out var height))
                return ToolError.InvalidArgs($"width and height must be integers from 1 to {MaxDimension}.");

            RectInt? query = null;
            if (!capture)
            {
                if (!TryRegion(args, width, height, out var region, out var regionError))
                    return ToolError.InvalidArgs(regionError);
                query = region;
            }

            var shader = VisualPickBuffer.LoadShader(out var shaderError);
            if (shader == null) return ToolError.NotSupported(shaderError);
            args.TryGetValue("camera", out var cameraHandle);
            var camera = VisualCapture.ResolveSpecCamera(new CaptureSpec { View = view, Camera = cameraHandle }, out var cameraError);
            if (camera == null) return cameraError;
            if (camera.stereoEnabled)
                return ToolError.NotSupported("Visual picking requires a monoscopic camera.");

            Texture2D screenshot = null;
            try
            {
                // A paired screenshot can be queried again at any pixel. An image-free
                // pick only reads back the requested part of the full-size ID target.
                var area = includeImage ? new RectInt(0, 0, width, height) : query.Value;
                var frame = VisualPickBuffer.Render(camera, shader, width, height, area, includeImage, out screenshot);
                var result = Result(frame, query, maxHits);
                if (includeImage)
                {
                    foreach (var item in CaptureCore.EncodeResult(screenshot, null, true, 0))
                        result[item.Key] = item.Value;
                    latest = frame;
                }
                return result;
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, "Visual pick failed. " + ex.Message);
            }
            finally
            {
                if (screenshot != null) UnityEngine.Object.DestroyImmediate(screenshot);
            }
        }

        private static bool TryInt(Map args, string name, int? fallback, int min, int max, out int value)
        {
            if (!args.TryGetValue(name, out var raw) && fallback.HasValue)
            {
                value = fallback.Value;
                return true;
            }
            double number = raw is int i ? i : raw is long l ? l : raw is double d ? d : double.NaN;
            if (double.IsNaN(number) || number < min || number > max || Math.Truncate(number) != number)
            {
                value = 0;
                return false;
            }
            value = (int)number;
            return true;
        }

        private static bool TryRegion(Map args, int width, int height, out RectInt region, out string error)
        {
            region = default;
            var hasPixel = args.TryGetValue("pixel", out var pixel);
            var hasRegion = args.TryGetValue("region", out var rectangle);
            error = "Supply exactly one pixel {x,y} or region {x,y,width,height}.";
            if (hasPixel == hasRegion || !((hasPixel ? pixel : rectangle) is Map spec)) return false;
            error = $"Coordinates and sizes must be integers fully inside the {width} × {height} image.";
            if (!TryInt(spec, "x", null, 0, width - 1, out var x) ||
                !TryInt(spec, "y", null, 0, height - 1, out var y)) return false;
            var w = 1;
            var h = 1;
            if (hasRegion && (!TryInt(spec, "width", null, 1, width - x, out w) ||
                              !TryInt(spec, "height", null, 1, height - y, out h))) return false;
            region = new RectInt(x, y, w, h);
            error = null;
            return true;
        }

        private static Map Result(VisualPickBuffer.Frame frame, RectInt? query, int maxHits)
        {
            var result = new Map
            {
                ["source"] = "camera",
                ["method"] = "objectIdBuffer",
                ["width"] = frame.Width,
                ["height"] = frame.Height,
                ["pixelOrigin"] = "top-left",
                ["camera"] = frame.Camera,
                ["frame"] = frame.Number,
                ["drawnSlots"] = frame.DrawnSlots,
                ["skipped"] = frame.Skipped,
                ["drawLimitReached"] = frame.DrawLimitReached,
                ["limitations"] = new[]
                {
                    "Transparent material slots are omitted. An opaque hit may sit behind transparent geometry.",
                    "The ID pass rasterizes base mesh geometry with one depth-tested sample per pixel. Alpha clipping, vertex shader deformation, LOD choice and custom render state can differ from the screenshot.",
                    "Terrain, sprites, particles, UI, camera stacking, effects and screen compositing are outside the ID pass."
                }
            };
            if (frame.Id != null) result["captureId"] = frame.Id;
            if (!query.HasValue) return result;

            var area = query.Value;
            var hits = new Dictionary<int, Hit>();
            var covered = 0;
            for (var y = area.yMin; y < area.yMax; y++)
            for (var x = area.xMin; x < area.xMax; x++)
            {
                var sample = frame.At(x, y);
                var id = (int)sample.r;
                if (id <= 0 || !frame.Slots.ContainsKey(id)) continue;
                covered++;
                if (!hits.TryGetValue(id, out var hit))
                {
                    hit = new Hit { MinX = x, MaxX = x, MinY = y, MaxY = y };
                    hits.Add(id, hit);
                }
                hit.Count++;
                hit.MinX = Math.Min(hit.MinX, x);
                hit.MaxX = Math.Max(hit.MaxX, x);
                hit.MaxY = y;
                var dx = 2 * (x - area.x) + 1 - area.width;
                var dy = 2 * (y - area.y) + 1 - area.height;
                var distance = dx * dx + dy * dy;
                if (distance < hit.SampleDistance)
                {
                    hit.SampleDistance = distance;
                    hit.SampleX = x;
                    hit.SampleY = y;
                    hit.ViewPosition = new Vector3(sample.g, sample.b, sample.a);
                }
            }

            var total = area.width * area.height;
            var selected = new List<object>();
            foreach (var pair in hits.OrderByDescending(p => p.Value.Count).ThenBy(p => p.Key).Take(maxHits))
            {
                var hit = pair.Value;
                var world = frame.CameraToWorld.MultiplyPoint3x4(hit.ViewPosition);
                selected.Add(new Map(frame.Slots[pair.Key])
                {
                    ["pixelCount"] = hit.Count,
                    ["coverage"] = (double)hit.Count / total,
                    ["bounds"] = Rect(new RectInt(hit.MinX, hit.MinY, hit.MaxX - hit.MinX + 1, hit.MaxY - hit.MinY + 1)),
                    ["sample"] = new Map
                    {
                        ["x"] = hit.SampleX,
                        ["y"] = hit.SampleY,
                        ["eyeDepth"] = (double)-hit.ViewPosition.z,
                        ["worldPosition"] = new Map { ["x"] = (double)world.x, ["y"] = (double)world.y, ["z"] = (double)world.z }
                    }
                });
            }
            result["region"] = Rect(area);
            result["backgroundPixels"] = total - covered;
            result["hitCount"] = hits.Count;
            result["truncated"] = hits.Count > maxHits;
            result["hits"] = selected;
            return result;
        }

        private static Map Rect(RectInt area) =>
            new Map { ["x"] = area.x, ["y"] = area.y, ["width"] = area.width, ["height"] = area.height };

        private sealed class Hit
        {
            public int Count, MinX, MaxX, MinY, MaxY, SampleX, SampleY;
            public int SampleDistance = int.MaxValue;
            public Vector3 ViewPosition;
        }
    }
}
#endif
