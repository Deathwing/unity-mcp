#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class LightingDiagnosticsTools
    {
        private static readonly double[] Linear = Enumerable.Range(0, 256).Select(i =>
        {
            double v = i / 255.0;
            return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4);
        }).ToArray();

        [MCPTool("lighting_diagnostics", Tags = new[] { "rendering", "diagnostics" },
            Description = "Check baked atlas assignments and shadow settings, measure exposure and compare lighting.",
            Details = "lightmaps checks loaded lightmap textures, renderer atlas indices, UV2 and atlas transforms. shadows identifies configuration risks. exposure and compare measure display-referred luminance in PNGs or synchronous camera captures; compare reports thresholds, signed exposure change and worst tiles. Use matching viewpoints and dimensions.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "lightmaps", "shadows", "exposure", "compare" })]
        [MCPParam("a", Type = "object", Description = "Image or baseline: {path:'Captures/before.png'} or {camera:'/Main Camera',width:320,height:180}.")]
        [MCPParam("b", Type = "object", Description = "compare: candidate PNG or camera capture spec with the same dimensions as a.")]
        [MCPParam("limit", Type = "number", Description = "Maximum atlases, renderers or lights reported per list, 1–512 (default 100).")]
        [MCPParam("pixelDelta", Type = "number", Description = "compare: absolute linear luminance difference defining a changed pixel (default 0.05).")]
        [MCPParam("maxChangedFraction", Type = "number", Description = "compare: allowed changed pixel fraction, 0–1 (default 0.1).")]
        [MCPParam("maxAbsStops", Type = "number", Description = "compare: allowed absolute change in log2 mean luminance (default 0.5).")]
        internal static object Run(Map args)
        {
            string action = ToolRegistry.GetString(args, "action");
            int limit = ToolRegistry.GetInt(args, "limit", 100);
            if (limit < 1 || limit > 512) return ToolError.InvalidArgs("limit must be 1–512.");
            if (action == "lightmaps") return Lightmaps(limit);
            if (action == "shadows") return Shadows(limit);
            if (action != "exposure" && action != "compare") return ToolError.InvalidArgs("Unknown lighting diagnostic action.");
            float delta = ToolRegistry.GetFloat(args, "pixelDelta", .05f);
            float fraction = ToolRegistry.GetFloat(args, "maxChangedFraction", .1f);
            float stops = ToolRegistry.GetFloat(args, "maxAbsStops", .5f);
            if (!(delta >= 0 && delta <= 1 && fraction >= 0 && fraction <= 1 && stops >= 0 && stops <= 24))
                return ToolError.InvalidArgs("Use pixelDelta and maxChangedFraction in [0,1] and maxAbsStops in [0,24].");
            args.TryGetValue("a", out var rawA);
            var a = Image(rawA, out var error);
            if (error != null) return error;
            if (action == "exposure") return Exposure(a);
            args.TryGetValue("b", out var rawB);
            var b = Image(rawB, out error);
            return error ?? Compare(a, b, delta, fraction, stops);
        }

        private static VisualImage Image(object raw, out Map error)
        {
            error = null;
            if (!(raw is Map spec)) { error = ToolError.InvalidArgs("Supply an image object with a PNG path or camera capture settings."); return null; }
            if (spec.ContainsKey("path"))
            {
                var path = ToolRegistry.GetString(spec, "path");
                if (!ProjectPathResolver.TryResolveProjectPath(path, false, out var full, out string why) ||
                    !File.Exists(full) || !string.Equals(Path.GetExtension(full), ".png", StringComparison.OrdinalIgnoreCase))
                { error = ToolError.InvalidArgs(why ?? "Select an existing PNG under the project."); return null; }
                // Bound dimensions before Unity allocates the decoded texture.
                using (var stream = File.OpenRead(full))
                {
                    var header = new byte[24];
                    if (stream.Length > 32 * 1024 * 1024 || stream.Read(header, 0, 24) != 24 ||
                        !header.Take(16).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82 }) ||
                        !ValidSize(BigEndian(header, 16), BigEndian(header, 20)))
                    { error = ToolError.InvalidArgs("PNG exceeds 32 MiB/4096 pixels per side/8 megapixels or has an invalid header."); return null; }
                }
                return VisualCapture.LoadImage(full, out error);
            }
            if (!CaptureSpec.TryParse(spec, out var capture, out string problem)) { error = ToolError.InvalidArgs(problem); return null; }
            if (capture.IsScreen || !ValidSize(capture.Width, capture.Height)) { error = ToolError.InvalidArgs("Use a bounded camera capture or a saved PNG."); return null; }
            return VisualCapture.Capture(capture, out error);
        }

        private static int BigEndian(byte[] b, int i) => (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];
        private static bool ValidSize(int w, int h) => w > 0 && h > 0 && w <= 4096 && h <= 4096 && (long)w * h <= 8388608;
        private static double Luma(Color32 c) => .2126 * Linear[c.r] + .7152 * Linear[c.g] + .0722 * Linear[c.b];

        internal static Map Exposure(VisualImage image)
        {
            var bins = new int[256];
            int dark = 0, bright = 0, saturated = 0;
            double total = 0;
            foreach (var c in image.Pixels)
            {
                double lum = Luma(c);
                total += lum;
                bins[Math.Min(255, (int)Math.Round(lum * 255))]++;
                if (lum <= .01) dark++;
                if (lum >= .99) bright++;
                if (c.r == 255 || c.g == 255 || c.b == 255) saturated++;
            }
            int n = image.Pixels.Length;
            double Quantile(double q)
            {
                int wanted = (int)Math.Ceiling(q * n), count = 0;
                for (int i = 0; i < bins.Length; i++) if ((count += bins[i]) >= wanted) return i / 255.0;
                return 1;
            }
            return new Map { ["origin"] = image.Origin, ["width"] = image.Width, ["height"] = image.Height, ["meanLuminance"] = total / n,
                ["p05"] = Quantile(.05), ["p50"] = Quantile(.50), ["p95"] = Quantile(.95), ["nearBlackFraction"] = dark / (double)n,
                ["nearWhiteFraction"] = bright / (double)n, ["saturatedChannelFraction"] = saturated / (double)n };
        }

        internal static Map Compare(VisualImage a, VisualImage b, double threshold, double maxFraction, double maxStops)
        {
            if (a.Width != b.Width || a.Height != b.Height) return ToolError.InvalidArgs("Use equal image dimensions to compare the same pixel grid.");
            var left = Exposure(a);
            var right = Exposure(b);
            double x = (double)left["meanLuminance"], y = (double)right["meanLuminance"];
            double? stops = x == y ? 0.0 : x > 0 && y > 0 ? (double?)Math.Log(y / x, 2) : null;
            int changed = 0;
            int nx = Math.Min(4, a.Width), ny = Math.Min(4, a.Height);
            var tiles = new List<Map>();
            double totalError = 0;
            for (int ty = 0; ty < ny; ty++)
            for (int tx = 0; tx < nx; tx++)
            {
                int minX = tx * a.Width / nx, endX = (tx + 1) * a.Width / nx;
                int minY = ty * a.Height / ny, endY = (ty + 1) * a.Height / ny;
                double difference = 0, signed = 0;
                for (int j = minY; j < endY; j++)
                for (int i = minX; i < endX; i++)
                {
                    int index = j * a.Width + i;
                    double d = Luma(b.Pixels[index]) - Luma(a.Pixels[index]);
                    difference += Math.Abs(d);
                    signed += d;
                    if (Math.Abs(d) > threshold) changed++;
                }
                int pixels = (endX - minX) * (endY - minY);
                totalError += difference;
                tiles.Add(new Map { ["x"] = minX, ["y"] = minY, ["width"] = endX - minX, ["height"] = endY - minY,
                    ["meanAbsDelta"] = difference / pixels, ["meanSignedDelta"] = signed / pixels });
            }
            double fraction = changed / (double)a.Pixels.Length;
            return new Map { ["baseline"] = left, ["candidate"] = right, ["meanLuminanceDeltaStops"] = stops,
                ["meanAbsDelta"] = totalError / a.Pixels.Length, ["changedFraction"] = fraction, ["pixelDelta"] = threshold,
                ["maxChangedFraction"] = maxFraction, ["maxAbsStops"] = maxStops,
                ["pass"] = fraction <= maxFraction && stops.HasValue && Math.Abs(stops.Value) <= maxStops,
                ["worstTiles"] = tiles.OrderByDescending(t => (double)t["meanAbsDelta"]).Take(4).Cast<object>().ToList() };
        }

        private static Map TextureInfo(Texture2D t) => t ? new Map { ["name"] = t.name, ["path"] = AssetDatabase.GetAssetPath(t),
            ["width"] = t.width, ["height"] = t.height, ["format"] = t.format.ToString() } : null;

        private static Map Lightmaps(int limit)
        {
            var maps = LightmapSettings.lightmaps ?? Array.Empty<LightmapData>();
            var atlasRows = new List<object>();
            for (int i = 0; i < Math.Min(maps.Length, limit); i++)
            {
                var m = maps[i];
                var color = m?.lightmapColor;
                var dir = m?.lightmapDir;
                var mask = m?.shadowMask;
                var issues = new List<string>();
                if (!color) issues.Add("missingColorAtlas");
                if (!dir && LightmapSettings.lightmapsMode == LightmapsMode.CombinedDirectional) issues.Add("missingDirectionalAtlas");
                if (color && ((dir && (dir.width != color.width || dir.height != color.height)) ||
                    (mask && (mask.width != color.width || mask.height != color.height)))) issues.Add("atlasDimensionsDiffer");
                atlasRows.Add(new Map { ["index"] = i, ["color"] = TextureInfo(color), ["direction"] = TextureInfo(dir), ["shadowMask"] = TextureInfo(mask), ["issues"] = issues });
            }
            var renderers = ScreenGeometry.FindAll<MeshRenderer>(true);
            var rows = new List<object>();
            foreach (var r in renderers.Take(limit))
            {
                int index = r.lightmapIndex;
                var uv = r.lightmapScaleOffset;
                bool indexAssigned = index >= 0 && index < 65534;
                bool expects = GameObjectUtility.AreStaticEditorFlagsSet(r.gameObject, StaticEditorFlags.ContributeGI) &&
                    r.receiveGI == ReceiveGI.Lightmaps && r.scaleInLightmap > 0;
                var issues = new List<string>();
                if (!indexAssigned && expects) issues.Add("contributorWithoutBakedAtlas");
                if (indexAssigned && (index >= maps.Length || maps[index]?.lightmapColor == null)) issues.Add("invalidAtlasReference");
                if (indexAssigned && (uv.x <= 0 || uv.y <= 0 || uv.z < -.001f || uv.w < -.001f ||
                    uv.x + uv.z > 1.001f || uv.y + uv.w > 1.001f)) issues.Add("atlasTransformOutsideUnitSquare");
                var filter = r.GetComponent<MeshFilter>();
                if (expects && filter && filter.sharedMesh && !filter.sharedMesh.HasVertexAttribute(VertexAttribute.TexCoord1)) issues.Add("meshHasNoUV2");
                rows.Add(new Map { ["renderer"] = ToolRegistry.GetGameObjectPath(r.gameObject), ["instanceId"] = ToolRegistry.GetObjectId(r),
                    ["lightmapIndex"] = index, ["expectsLightmap"] = expects, ["scaleOffset"] = WaitConditionEvaluator.ToJsonSafe(uv), ["issues"] = issues });
            }
            return new Map { ["mode"] = LightmapSettings.lightmapsMode.ToString(), ["atlasCount"] = maps.Length,
                ["atlases"] = atlasRows, ["atlasesOmitted"] = maps.Length - atlasRows.Count,
                ["meshRendererCount"] = renderers.Length, ["renderers"] = rows, ["renderersOmitted"] = renderers.Length - rows.Count };
        }

        internal static List<string> ShadowRisks(Light l)
        {
            var risks = new List<string>();
            if (!l.isActiveAndEnabled || l.shadows == LightShadows.None || l.lightmapBakeType == LightmapBakeType.Baked) return risks;
            if (l.shadowStrength <= .001f) risks.Add("zeroRealtimeShadowStrength");
            if (l.shadowBias < .001f && l.shadowNormalBias < .001f) risks.Add("nearZeroBiasSelfShadowRisk");
            if (l.shadowBias >= 1.5f || l.shadowNormalBias >= 1.5f) risks.Add("largeBiasDetachedShadowRisk");
            if (l.shadowCustomResolution > 0 && l.shadowCustomResolution <= 256) risks.Add("lowCustomResolutionAliasingRisk");
            if (l.type != LightType.Directional && l.shadowNearPlane >= l.range * .25f) risks.Add("largeNearPlaneCasterClippingRisk");
            return risks;
        }

        private static Map Shadows(int limit)
        {
            var lights = ScreenGeometry.FindAll<Light>(true);
            var rows = new List<object>();
            foreach (var light in lights.Take(limit))
                rows.Add(new Map { ["light"] = ToolRegistry.GetGameObjectPath(light.gameObject), ["instanceId"] = ToolRegistry.GetObjectId(light),
                    ["type"] = light.type.ToString(), ["mode"] = light.lightmapBakeType.ToString(), ["shadows"] = light.shadows.ToString(),
                    ["bias"] = light.shadowBias, ["normalBias"] = light.shadowNormalBias, ["strength"] = light.shadowStrength,
                    ["nearPlane"] = light.shadowNearPlane, ["customResolution"] = light.shadowCustomResolution, ["risks"] = ShadowRisks(light) });
            return new Map { ["pipeline"] = VisualCapture.RenderPipelineName(), ["lightCount"] = lights.Length, ["lights"] = rows,
                ["omitted"] = lights.Length - rows.Count, ["builtInQuality"] = new Map {
                    ["shadows"] = QualitySettings.shadows.ToString(), ["shadowDistance"] = QualitySettings.shadowDistance,
                    ["cascades"] = QualitySettings.shadowCascades, ["resolution"] = QualitySettings.shadowResolution.ToString() } };
        }
    }
}
#endif
