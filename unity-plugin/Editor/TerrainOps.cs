// TerrainOps — the pure math behind manage_terrain: brush areas (rect /
// circle, world or normalized space, smooth falloff), the height-op kernels
// (flat / raise / lower / smooth / noise / ramp / crater / plateau), seeded
// fBm noise, slope/height rule masks, bilinear resampling and the RAW
// heightmap codec. Everything works on plain arrays in normalized terrain
// space (u along +X, v along +Z, both 0..1) so it is unit-testable without a
// Terrain; TerrainTools does the Unity I/O, Undo and reporting.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>A brush footprint in normalized terrain space with a smooth edge.</summary>
    internal sealed class TerrainArea
    {
        public bool IsCircle;
        /// <summary>Circle: center (normalized). Rect: unused.</summary>
        public float Cu, Cv;
        /// <summary>Circle: radius in normalized units along u and v (a world circle is an ellipse in normalized space).</summary>
        public float Ru, Rv;
        /// <summary>Rect: bounds (normalized). Circle: its bounding box.</summary>
        public float MinU, MinV, MaxU, MaxV;
        /// <summary>0..1 — fraction of the radius / half-extent over which the effect fades out.</summary>
        public float Falloff;
        /// <summary>True when the caller gave neither region nor circle (the whole terrain).</summary>
        public bool Whole;

        public static TerrainArea WholeTerrain(float falloff = 0f) =>
            new TerrainArea { MinU = 0, MinV = 0, MaxU = 1, MaxV = 1, Falloff = falloff, Whole = true };

        public static TerrainArea Rect(float minU, float minV, float maxU, float maxV, float falloff) =>
            new TerrainArea
            {
                MinU = Math.Min(minU, maxU), MaxU = Math.Max(minU, maxU),
                MinV = Math.Min(minV, maxV), MaxV = Math.Max(minV, maxV),
                Falloff = Mathf.Clamp01(falloff)
            };

        public static TerrainArea Circle(float cu, float cv, float ru, float rv, float falloff) =>
            new TerrainArea
            {
                IsCircle = true, Cu = cu, Cv = cv, Ru = Math.Max(ru, 1e-6f), Rv = Math.Max(rv, 1e-6f),
                MinU = cu - ru, MaxU = cu + ru, MinV = cv - rv, MaxV = cv + rv,
                Falloff = Mathf.Clamp01(falloff)
            };

        /// <summary>Normalized distance from the center: 0 at the center, 1 on the edge (Chebyshev for rects).</summary>
        public float Distance(float u, float v)
        {
            if (IsCircle)
            {
                var du = (u - Cu) / Ru;
                var dv = (v - Cv) / Rv;
                return Mathf.Sqrt(du * du + dv * dv);
            }
            var hu = (MaxU - MinU) * 0.5f;
            var hv = (MaxV - MinV) * 0.5f;
            var cu = (MinU + MaxU) * 0.5f;
            var cv = (MinV + MaxV) * 0.5f;
            var dx = hu <= 1e-9f ? (Math.Abs(u - cu) <= 1e-9f ? 0f : float.PositiveInfinity) : Math.Abs(u - cu) / hu;
            var dz = hv <= 1e-9f ? (Math.Abs(v - cv) <= 1e-9f ? 0f : float.PositiveInfinity) : Math.Abs(v - cv) / hv;
            return Math.Max(dx, dz);
        }

        /// <summary>Brush weight 0..1 at (u,v): 1 inside the core, smooth fade over the falloff band, 0 outside.</summary>
        public float Weight(float u, float v)
        {
            if (Whole && Falloff <= 0f) return 1f;
            var d = Distance(u, v);
            return TerrainOps.FalloffWeight(d, Falloff);
        }

        /// <summary>Inclusive sample window [i0..i1] x [j0..j1] of a grid of <paramref name="res"/> samples spanning 0..1 (sample k at k/(res-1)).</summary>
        public bool SampleWindow(int res, out int i0, out int j0, out int i1, out int j1)
        {
            var scale = res - 1;
            i0 = Mathf.Clamp(Mathf.CeilToInt(MinU * scale - 1e-4f), 0, res - 1);
            i1 = Mathf.Clamp(Mathf.FloorToInt(MaxU * scale + 1e-4f), 0, res - 1);
            j0 = Mathf.Clamp(Mathf.CeilToInt(MinV * scale - 1e-4f), 0, res - 1);
            j1 = Mathf.Clamp(Mathf.FloorToInt(MaxV * scale + 1e-4f), 0, res - 1);
            return MaxU >= 0f && MaxV >= 0f && MinU <= 1f && MinV <= 1f && i1 >= i0 && j1 >= j0;
        }

        /// <summary>Inclusive cell window of a cell-centered grid of <paramref name="res"/> cells (cell k centered at (k+0.5)/res).</summary>
        public bool CellWindow(int res, out int x0, out int y0, out int x1, out int y1)
        {
            x0 = Mathf.Clamp(Mathf.FloorToInt(MinU * res), 0, res - 1);
            x1 = Mathf.Clamp(Mathf.CeilToInt(MaxU * res), 0, res - 1);
            y0 = Mathf.Clamp(Mathf.FloorToInt(MinV * res), 0, res - 1);
            y1 = Mathf.Clamp(Mathf.CeilToInt(MaxV * res), 0, res - 1);
            return MaxU >= 0f && MaxV >= 0f && MinU <= 1f && MinV <= 1f && x1 >= x0 && y1 >= y0;
        }

        /// <summary>
        /// Inclusive texel window of a vertex-aligned grid (texel k at k/(res-1), like Unity's
        /// splat maps), widened by one texel each way so soft brush edges are included.
        /// </summary>
        public bool VertexWindow(int res, out int x0, out int y0, out int x1, out int y1)
        {
            var scale = Math.Max(1, res - 1);
            x0 = Mathf.Clamp(Mathf.FloorToInt(MinU * scale), 0, res - 1);
            x1 = Mathf.Clamp(Mathf.CeilToInt(MaxU * scale), 0, res - 1);
            y0 = Mathf.Clamp(Mathf.FloorToInt(MinV * scale), 0, res - 1);
            y1 = Mathf.Clamp(Mathf.CeilToInt(MaxV * scale), 0, res - 1);
            return MaxU >= 0f && MaxV >= 0f && MinU <= 1f && MinV <= 1f && x1 >= x0 && y1 >= y0;
        }

        public Dictionary<string, object> Describe(Vector3 terrainPos, Vector3 size)
        {
            var d = new Dictionary<string, object>
            {
                { "shape", Whole ? "whole" : IsCircle ? "circle" : "rect" },
                { "falloff", Falloff }
            };
            if (IsCircle)
            {
                d["center"] = new List<object> { terrainPos.x + Cu * size.x, terrainPos.z + Cv * size.z };
                d["radius"] = Ru * size.x;
            }
            else
            {
                d["min"] = new List<object> { terrainPos.x + MinU * size.x, terrainPos.z + MinV * size.z };
                d["max"] = new List<object> { terrainPos.x + MaxU * size.x, terrainPos.z + MaxV * size.z };
            }
            return d;
        }
    }

    internal static class TerrainOps
    {
        public static readonly string[] HeightModes = { "flat", "raise", "lower", "smooth", "noise", "ramp", "crater", "plateau" };

        public static float Smoothstep01(float t)
        {
            t = Mathf.Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        /// <summary>Weight for a normalized distance d (≤1 inside) with a falloff band of width <paramref name="falloff"/> at the edge.</summary>
        public static float FalloffWeight(float d, float falloff)
        {
            if (d > 1f || float.IsNaN(d)) return 0f;
            if (falloff <= 0f) return 1f;
            var inner = 1f - falloff;
            if (d <= inner) return 1f;
            return Smoothstep01((1f - d) / falloff);
        }

        /// <summary>
        /// Normalized terrain coordinate of splat (alphamap) texel <paramref name="k"/>: Unity's
        /// terrain shaders map the terrain's 0..1 onto texel CENTERS 0..res-1, so texel k shows
        /// at k/(res-1) — the same grid as the heightmap.
        /// </summary>
        public static float SplatTexelCoord(int k, int res) => res <= 1 ? 0f : k / (float)(res - 1);

        /// <summary>The splat texel nearest to normalized coordinate <paramref name="u"/> (inverse of SplatTexelCoord).</summary>
        public static int SplatTexelIndex(float u, int res) => Mathf.Clamp(Mathf.RoundToInt(u * (res - 1)), 0, Math.Max(0, res - 1));

        // ── Area parsing ──────────────────────────────────────────────

        /// <summary>
        /// Parse `circle` {center:[x,z]|{x,z}, radius} or `region` {x,z,width,depth}
        /// (or [x,z,width,depth]) in `space` ("world" default, or "normalized");
        /// neither → the whole terrain. Yields null + error on bad input.
        /// </summary>
        public static TerrainArea ParseArea(Dictionary<string, object> args, Vector3 terrainPos, Vector3 size, float defaultFalloff, out string error)
        {
            error = null;
            var space = args != null && args.TryGetValue("space", out var sp) && sp != null ? sp.ToString().ToLowerInvariant() : "world";
            if (space != "world" && space != "normalized")
            {
                error = $"space must be 'world' or 'normalized' (got '{space}').";
                return null;
            }
            var normalized = space == "normalized";
            var falloff = defaultFalloff;
            if (args != null && args.TryGetValue("falloff", out var fo) && fo != null)
            {
                if (!SerializedEdit.TryDouble(fo, out var f) || f < 0 || f > 1)
                {
                    error = "falloff must be a number between 0 and 1.";
                    return null;
                }
                falloff = (float)f;
            }

            object circleRaw = null, regionRaw = null, areaRaw = null;
            args?.TryGetValue("circle", out circleRaw);
            args?.TryGetValue("region", out regionRaw);
            args?.TryGetValue("area", out areaRaw);
            if (circleRaw != null && regionRaw != null)
            {
                error = "Pass either circle or region, not both.";
                return null;
            }
            if (areaRaw != null)
            {
                // `area` = either shape: {center, radius} is a circle, {x, z, width, depth} /
                // [x, z, width, depth] a region, "all" the whole terrain. Anything else is an
                // error — never a silent fall-back to the whole terrain.
                if (circleRaw != null || regionRaw != null)
                {
                    error = "Pass one of area, circle or region.";
                    return null;
                }
                if (areaRaw is string areaName)
                {
                    var n = areaName.Trim().ToLowerInvariant();
                    if (n == "all" || n == "whole" || n == "terrain" || n == "everything") return TerrainArea.WholeTerrain(falloff);
                    error = $"area '{areaName}' is not an area: pass {{center:[x,z], radius}} (circle), {{x, z, width, depth}} or [x, z, width, depth] (region), or \"all\".";
                    return null;
                }
                if (areaRaw is Dictionary<string, object> ad && (ad.ContainsKey("radius") || ad.ContainsKey("center"))) circleRaw = ad;
                else if (areaRaw is Dictionary<string, object> || areaRaw is List<object>) regionRaw = areaRaw;
                else
                {
                    error = "area must be {center:[x,z], radius} (circle), {x, z, width, depth} or [x, z, width, depth] (region), or \"all\".";
                    return null;
                }
            }
            else if (circleRaw == null && regionRaw == null && args != null)
            {
                // Area-looking keys at the top level are a mistake, not "the whole terrain".
                foreach (var stray in new[] { "center", "radius", "rect", "bounds", "areas" })
                {
                    if (args.TryGetValue(stray, out var sv) && sv != null)
                    {
                        error = $"'{stray}' is not an area parameter: pass circle {{center:[x,z], radius}}, region {{x, z, width, depth}} or area (either shape). Neither = the whole terrain.";
                        return null;
                    }
                }
            }

            if (circleRaw != null)
            {
                if (!(circleRaw is Dictionary<string, object> c))
                {
                    error = "circle must be an object {center:[x,z], radius}.";
                    return null;
                }
                if (!c.TryGetValue("center", out var centerRaw) || !TryXZ(centerRaw, out var cx, out var cz))
                {
                    error = "circle.center is required: [x,z] or {x,z}.";
                    return null;
                }
                if (!c.TryGetValue("radius", out var rRaw) || !SerializedEdit.TryDouble(rRaw, out var r) || r <= 0)
                {
                    error = "circle.radius must be a positive number.";
                    return null;
                }
                if (normalized)
                    return TerrainArea.Circle((float)cx, (float)cz, (float)r, (float)r, falloff);
                return TerrainArea.Circle(
                    (float)((cx - terrainPos.x) / size.x), (float)((cz - terrainPos.z) / size.z),
                    (float)(r / size.x), (float)(r / size.z), falloff);
            }

            if (regionRaw != null)
            {
                double x, z, w, dpt;
                if (regionRaw is List<object> l && l.Count == 4
                    && SerializedEdit.TryDouble(l[0], out x) && SerializedEdit.TryDouble(l[1], out z)
                    && SerializedEdit.TryDouble(l[2], out w) && SerializedEdit.TryDouble(l[3], out dpt))
                {
                }
                else if (regionRaw is Dictionary<string, object> rd
                    && rd.TryGetValue("x", out var xr) && SerializedEdit.TryDouble(xr, out x)
                    && rd.TryGetValue("z", out var zr) && SerializedEdit.TryDouble(zr, out z)
                    && rd.TryGetValue("width", out var wr) && SerializedEdit.TryDouble(wr, out w)
                    && rd.TryGetValue("depth", out var dr) && SerializedEdit.TryDouble(dr, out dpt))
                {
                }
                else
                {
                    error = "region must be {x, z, width, depth} (min corner + extent) or [x, z, width, depth].";
                    return null;
                }
                if (w <= 0 || dpt <= 0)
                {
                    error = "region width and depth must be positive.";
                    return null;
                }
                if (normalized)
                    return TerrainArea.Rect((float)x, (float)z, (float)(x + w), (float)(z + dpt), falloff);
                return TerrainArea.Rect(
                    (float)((x - terrainPos.x) / size.x), (float)((z - terrainPos.z) / size.z),
                    (float)((x + w - terrainPos.x) / size.x), (float)((z + dpt - terrainPos.z) / size.z), falloff);
            }

            return TerrainArea.WholeTerrain(falloff);
        }

        /// <summary>[x,z], [x,y,z] (y ignored) or {x,z}.</summary>
        public static bool TryXZ(object raw, out double x, out double z)
        {
            x = z = 0;
            if (raw is List<object> l)
            {
                if (l.Count == 2) return SerializedEdit.TryDouble(l[0], out x) && SerializedEdit.TryDouble(l[1], out z);
                if (l.Count == 3) return SerializedEdit.TryDouble(l[0], out x) && SerializedEdit.TryDouble(l[2], out z);
                return false;
            }
            if (raw is Dictionary<string, object> d)
                return d.TryGetValue("x", out var xr) && SerializedEdit.TryDouble(xr, out x)
                    && d.TryGetValue("z", out var zr) && SerializedEdit.TryDouble(zr, out z);
            return false;
        }

        // ── Noise ─────────────────────────────────────────────────────

        /// <summary>Per-octave offsets derived from <paramref name="seed"/> (deterministic).</summary>
        public static Vector2[] NoiseOffsets(int seed, int octaves)
        {
            var rng = new System.Random(seed);
            var offsets = new Vector2[Math.Max(1, octaves)];
            for (var o = 0; o < offsets.Length; o++)
                offsets[o] = new Vector2((float)(rng.NextDouble() * 20000.0 - 10000.0), (float)(rng.NextDouble() * 20000.0 - 10000.0));
            return offsets;
        }

        /// <summary>Fractal Perlin noise in [0,1] at (x,z) measured in noise cells.</summary>
        public static float Fbm(float x, float z, Vector2[] offsets, float persistence, float lacunarity)
        {
            float sum = 0f, norm = 0f, amp = 1f, freq = 1f;
            for (var o = 0; o < offsets.Length; o++)
            {
                var n = Mathf.PerlinNoise(x * freq + offsets[o].x, z * freq + offsets[o].y);
                sum += Mathf.Clamp01(n) * amp;
                norm += amp;
                amp *= persistence;
                freq *= lacunarity;
            }
            return norm > 0f ? sum / norm : 0f;
        }

        // ── Crater profile ────────────────────────────────────────────

        /// <summary>
        /// Height offset (world units) of a crater at normalized distance d from
        /// its center (1 = the radius): a parabolic bowl of <paramref name="depth"/>
        /// inside, plus a Gaussian rim of <paramref name="rimHeight"/> peaking at
        /// d≈0.9 that fades out by d≈1.35.
        /// </summary>
        public static float CraterOffset(float d, float depth, float rimHeight)
        {
            if (d >= 1.35f) return 0f;
            var bowl = d < 1f ? -depth * (1f - d * d) : 0f;
            var rd = (d - 0.9f) / 0.15f;
            var rim = rimHeight * Mathf.Exp(-rd * rd);
            if (d > 1.2f) rim *= Smoothstep01((1.35f - d) / 0.15f);
            return bowl + rim;
        }

        // ── Smoothing ─────────────────────────────────────────────────

        /// <summary>Separable box blur (radius <paramref name="kernel"/>, clamped edges), <paramref name="iterations"/> times.</summary>
        public static float[,] BoxBlur(float[,] src, int kernel, int iterations)
        {
            var h = src.GetLength(0);
            var w = src.GetLength(1);
            var cur = (float[,])src.Clone();
            var tmp = new float[h, w];
            kernel = Math.Max(1, kernel);
            for (var it = 0; it < Math.Max(1, iterations); it++)
            {
                for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    float s = 0; var n = 0;
                    for (var k = -kernel; k <= kernel; k++)
                    {
                        var xx = Mathf.Clamp(x + k, 0, w - 1);
                        s += cur[y, xx]; n++;
                    }
                    tmp[y, x] = s / n;
                }
                for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    float s = 0; var n = 0;
                    for (var k = -kernel; k <= kernel; k++)
                    {
                        var yy = Mathf.Clamp(y + k, 0, h - 1);
                        s += tmp[yy, x]; n++;
                    }
                    cur[y, x] = s / n;
                }
            }
            return cur;
        }

        // ── Rule masks (auto-texturing / scatter limits) ──────────────

        /// <summary>
        /// 1 inside [min,max], fading to 0 over <paramref name="blend"/> outside
        /// the range (blend 0 = hard edge). Null bounds are open.
        /// </summary>
        public static float RangeMask(float value, float? min, float? max, float blend)
        {
            var m = 1f;
            if (min.HasValue && value < min.Value)
                m = Math.Min(m, blend <= 0f ? 0f : Smoothstep01(1f - (min.Value - value) / blend));
            if (max.HasValue && value > max.Value)
                m = Math.Min(m, blend <= 0f ? 0f : Smoothstep01(1f - (value - max.Value) / blend));
            return m;
        }

        /// <summary>Parse [min,max] (either may be null) from args[key]; false + error when malformed.</summary>
        public static bool TryRange(Dictionary<string, object> args, string key, out float? min, out float? max, out string error)
        {
            min = max = null;
            error = null;
            if (args == null || !args.TryGetValue(key, out var raw) || raw == null) return true;
            if (raw is List<object> l && l.Count == 2)
            {
                if (l[0] != null)
                {
                    if (!SerializedEdit.TryDouble(l[0], out var a)) { error = $"{key}[0] must be a number or null."; return false; }
                    min = (float)a;
                }
                if (l[1] != null)
                {
                    if (!SerializedEdit.TryDouble(l[1], out var b)) { error = $"{key}[1] must be a number or null."; return false; }
                    max = (float)b;
                }
                if (min.HasValue && max.HasValue && min.Value > max.Value) { error = $"{key}: min must be <= max."; return false; }
                return true;
            }
            if (raw is Dictionary<string, object> d)
            {
                if (d.TryGetValue("min", out var mn) && mn != null)
                {
                    if (!SerializedEdit.TryDouble(mn, out var a)) { error = $"{key}.min must be a number."; return false; }
                    min = (float)a;
                }
                if (d.TryGetValue("max", out var mx) && mx != null)
                {
                    if (!SerializedEdit.TryDouble(mx, out var b)) { error = $"{key}.max must be a number."; return false; }
                    max = (float)b;
                }
                if (min.HasValue && max.HasValue && min.Value > max.Value) { error = $"{key}: min must be <= max."; return false; }
                return true;
            }
            error = $"{key} must be [min, max] or {{min, max}} (either may be null).";
            return false;
        }

        // ── Splat weights ─────────────────────────────────────────────

        /// <summary>
        /// Paint layer <paramref name="layer"/> at one texel with strength t (0..1):
        /// its weight moves toward 1, the others scale down so the texel still sums to 1.
        /// </summary>
        public static void PaintTexel(float[,,] maps, int y, int x, int layer, float t)
        {
            var layers = maps.GetLength(2);
            if (t <= 0f) return;
            t = Mathf.Clamp01(t);
            var old = maps[y, x, layer];
            var target = old + (1f - old) * t;
            var restOld = 1f - old;
            var restNew = 1f - target;
            float othersSum = 0f;
            for (var l = 0; l < layers; l++) if (l != layer) othersSum += maps[y, x, l];
            for (var l = 0; l < layers; l++)
            {
                if (l == layer) continue;
                if (othersSum > 1e-6f) maps[y, x, l] = maps[y, x, l] / othersSum * restNew;
                else maps[y, x, l] = 0f;
            }
            maps[y, x, layer] = othersSum > 1e-6f || restOld <= 1e-6f ? target : 1f;
        }

        /// <summary>Mean weight of every layer over the whole map (coverage fractions summing to ~1).</summary>
        public static float[] Coverage(float[,,] maps)
        {
            var h = maps.GetLength(0);
            var w = maps.GetLength(1);
            var layers = maps.GetLength(2);
            var sums = new double[layers];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            for (var l = 0; l < layers; l++)
                sums[l] += maps[y, x, l];
            var n = (double)Math.Max(1, h * w);
            var result = new float[layers];
            for (var l = 0; l < layers; l++) result[l] = (float)(sums[l] / n);
            return result;
        }

        // ── Heightmap I/O ─────────────────────────────────────────────

        /// <summary>Bilinear resample of a [h,w] grid to [res,res] (corner-aligned).</summary>
        public static float[,] Resample(float[,] src, int res)
        {
            var sh = src.GetLength(0);
            var sw = src.GetLength(1);
            if (sh == res && sw == res) return (float[,])src.Clone();
            var dst = new float[res, res];
            for (var j = 0; j < res; j++)
            {
                var fy = res == 1 ? 0f : j * (sh - 1f) / (res - 1f);
                var y0 = Mathf.Clamp((int)fy, 0, sh - 1);
                var y1 = Math.Min(y0 + 1, sh - 1);
                var ty = fy - y0;
                for (var i = 0; i < res; i++)
                {
                    var fx = res == 1 ? 0f : i * (sw - 1f) / (res - 1f);
                    var x0 = Mathf.Clamp((int)fx, 0, sw - 1);
                    var x1 = Math.Min(x0 + 1, sw - 1);
                    var tx = fx - x0;
                    var a = Mathf.Lerp(src[y0, x0], src[y0, x1], tx);
                    var b = Mathf.Lerp(src[y1, x0], src[y1, x1], tx);
                    dst[j, i] = Mathf.Lerp(a, b, ty);
                }
            }
            return dst;
        }

        /// <summary>RAW heightmap: 16-bit little-endian (or 8-bit), row 0 = terrain z 0 unless flipped.</summary>
        public static byte[] EncodeRaw(float[,] heights, int bitDepth, bool flip)
        {
            var h = heights.GetLength(0);
            var w = heights.GetLength(1);
            var bpp = bitDepth == 8 ? 1 : 2;
            var bytes = new byte[w * h * bpp];
            var k = 0;
            for (var row = 0; row < h; row++)
            {
                var y = flip ? h - 1 - row : row;
                for (var x = 0; x < w; x++)
                {
                    var v = Mathf.Clamp01(heights[y, x]);
                    if (bpp == 1) bytes[k++] = (byte)Mathf.RoundToInt(v * 255f);
                    else
                    {
                        var s = (ushort)Mathf.RoundToInt(v * 65535f);
                        bytes[k++] = (byte)(s & 0xFF);
                        bytes[k++] = (byte)(s >> 8);
                    }
                }
            }
            return bytes;
        }

        /// <summary>Decode a square (or <paramref name="width"/>-wide) RAW heightmap; null + error when the size does not fit.</summary>
        public static float[,] DecodeRaw(byte[] bytes, int bitDepth, int width, bool flip, out string error)
        {
            error = null;
            var bpp = bitDepth == 8 ? 1 : 2;
            if (bytes == null || bytes.Length == 0 || bytes.Length % bpp != 0)
            {
                error = $"RAW data length {bytes?.Length ?? 0} is not a multiple of {bpp} byte(s) per sample.";
                return null;
            }
            var samples = bytes.Length / bpp;
            int w, h;
            if (width > 0)
            {
                if (samples % width != 0) { error = $"RAW data has {samples} samples, not a multiple of width {width}."; return null; }
                w = width; h = samples / width;
            }
            else
            {
                w = (int)Math.Round(Math.Sqrt(samples));
                if (w * w != samples) { error = $"RAW data has {samples} samples, which is not square; pass width (and check bitDepth)."; return null; }
                h = w;
            }
            var result = new float[h, w];
            var k = 0;
            for (var row = 0; row < h; row++)
            {
                var y = flip ? h - 1 - row : row;
                for (var x = 0; x < w; x++)
                {
                    if (bpp == 1) result[y, x] = bytes[k++] / 255f;
                    else
                    {
                        var s = bytes[k] | (bytes[k + 1] << 8);
                        k += 2;
                        result[y, x] = s / 65535f;
                    }
                }
            }
            return result;
        }

        // ── 16-bit PNG (exact; Unity's ImageConversion rounds 16-bit PNGs to 8 bits on load) ──

        private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private static uint[] s_CrcTable;

        private static uint Crc(byte[] type, byte[] data)
        {
            if (s_CrcTable == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    var c = n;
                    for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    t[n] = c;
                }
                s_CrcTable = t;
            }
            var crc = 0xFFFFFFFFu;
            foreach (var b in type) crc = s_CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            foreach (var b in data) crc = s_CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        private static void WriteBE(System.IO.Stream s, uint v)
        {
            s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
        }

        private static void Chunk(System.IO.Stream s, string type, byte[] data)
        {
            var t = System.Text.Encoding.ASCII.GetBytes(type);
            WriteBE(s, (uint)data.Length);
            s.Write(t, 0, 4);
            s.Write(data, 0, data.Length);
            WriteBE(s, Crc(t, data));
        }

        /// <summary>16-bit grayscale PNG of [h,w] heights; the image is a top-down map (top row = max z).</summary>
        public static byte[] EncodePng16(float[,] heights)
        {
            var h = heights.GetLength(0);
            var w = heights.GetLength(1);
            var raw = new byte[h * (1 + w * 2)];
            var k = 0;
            for (var row = 0; row < h; row++)
            {
                var y = h - 1 - row;
                raw[k++] = 0; // filter: none
                for (var x = 0; x < w; x++)
                {
                    var s = (ushort)Mathf.RoundToInt(Mathf.Clamp01(heights[y, x]) * 65535f);
                    raw[k++] = (byte)(s >> 8);
                    raw[k++] = (byte)(s & 0xFF);
                }
            }
            byte[] deflated;
            using (var ms = new System.IO.MemoryStream())
            {
                using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
                    ds.Write(raw, 0, raw.Length);
                deflated = ms.ToArray();
            }
            uint a = 1, b = 0;
            foreach (var by in raw) { a = (a + by) % 65521; b = (b + a) % 65521; }
            var z = new byte[deflated.Length + 6];
            z[0] = 0x78; z[1] = 0x9C;
            Buffer.BlockCopy(deflated, 0, z, 2, deflated.Length);
            var adler = (b << 16) | a;
            z[z.Length - 4] = (byte)(adler >> 24); z[z.Length - 3] = (byte)(adler >> 16); z[z.Length - 2] = (byte)(adler >> 8); z[z.Length - 1] = (byte)adler;

            using (var png = new System.IO.MemoryStream())
            {
                png.Write(PngSignature, 0, 8);
                var ihdr = new byte[13];
                ihdr[0] = (byte)(w >> 24); ihdr[1] = (byte)(w >> 16); ihdr[2] = (byte)(w >> 8); ihdr[3] = (byte)w;
                ihdr[4] = (byte)(h >> 24); ihdr[5] = (byte)(h >> 16); ihdr[6] = (byte)(h >> 8); ihdr[7] = (byte)h;
                ihdr[8] = 16; ihdr[9] = 0; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
                Chunk(png, "IHDR", ihdr);
                Chunk(png, "IDAT", z);
                Chunk(png, "IEND", new byte[0]);
                return png.ToArray();
            }
        }

        /// <summary>
        /// Decode a non-interlaced 16-bit PNG (gray, gray+alpha, RGB or RGBA; first channel used)
        /// into [h,w] heights, row 0 = bottom of the image. Returns null (no error) for other
        /// PNG flavours so the caller can fall back to an 8-bit decoder.
        /// </summary>
        public static float[,] DecodePng16(byte[] bytes, out string error)
        {
            error = null;
            if (bytes == null || bytes.Length < 33) { error = "Not a PNG file."; return null; }
            for (var i = 0; i < 8; i++) if (bytes[i] != PngSignature[i]) { error = "Not a PNG file."; return null; }
            int w = 0, h = 0, depth = 0, colorType = 0, interlace = 0;
            var idat = new System.IO.MemoryStream();
            var p = 8;
            while (p + 8 <= bytes.Length)
            {
                var len = (bytes[p] << 24) | (bytes[p + 1] << 16) | (bytes[p + 2] << 8) | bytes[p + 3];
                var type = System.Text.Encoding.ASCII.GetString(bytes, p + 4, 4);
                var data = p + 8;
                if (len < 0 || data + len > bytes.Length) { error = "Truncated PNG chunk."; return null; }
                if (type == "IHDR")
                {
                    w = (bytes[data] << 24) | (bytes[data + 1] << 16) | (bytes[data + 2] << 8) | bytes[data + 3];
                    h = (bytes[data + 4] << 24) | (bytes[data + 5] << 16) | (bytes[data + 6] << 8) | bytes[data + 7];
                    depth = bytes[data + 8];
                    colorType = bytes[data + 9];
                    interlace = bytes[data + 12];
                }
                else if (type == "IDAT") idat.Write(bytes, data, len);
                else if (type == "IEND") break;
                p = data + len + 4;
            }
            var channels = colorType == 0 ? 1 : colorType == 4 ? 2 : colorType == 2 ? 3 : colorType == 6 ? 4 : 0;
            if (depth != 16 || channels == 0 || interlace != 0 || w <= 0 || h <= 0) return null;
            var bpp = channels * 2;
            var stride = w * bpp;
            var raw = new byte[h * (stride + 1)];
            var z = idat.ToArray();
            if (z.Length < 6) { error = "PNG has no image data."; return null; }
            using (var ds = new System.IO.Compression.DeflateStream(new System.IO.MemoryStream(z, 2, z.Length - 2), System.IO.Compression.CompressionMode.Decompress))
            {
                var read = 0;
                while (read < raw.Length)
                {
                    var n = ds.Read(raw, read, raw.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < raw.Length) { error = "PNG image data is truncated."; return null; }
            }
            var result = new float[h, w];
            var prev = new byte[stride];
            var cur = new byte[stride];
            for (var row = 0; row < h; row++)
            {
                var o = row * (stride + 1);
                var filter = raw[o];
                Buffer.BlockCopy(raw, o + 1, cur, 0, stride);
                for (var i = 0; i < stride; i++)
                {
                    int left = i >= bpp ? cur[i - bpp] : 0, up = prev[i], ul = i >= bpp ? prev[i - bpp] : 0;
                    switch (filter)
                    {
                        case 1: cur[i] = (byte)(cur[i] + left); break;
                        case 2: cur[i] = (byte)(cur[i] + up); break;
                        case 3: cur[i] = (byte)(cur[i] + ((left + up) >> 1)); break;
                        case 4:
                            {
                                var pa = Math.Abs(up - ul); var pb = Math.Abs(left - ul); var pc = Math.Abs(left + up - 2 * ul);
                                cur[i] = (byte)(cur[i] + (pa <= pb && pa <= pc ? left : pb <= pc ? up : ul));
                                break;
                            }
                    }
                }
                var y = h - 1 - row;
                for (var x = 0; x < w; x++) result[y, x] = ((cur[x * bpp] << 8) | cur[x * bpp + 1]) / 65535f;
                var tmp = prev; prev = cur; cur = tmp;
            }
            return result;
        }

        // ── Stats ─────────────────────────────────────────────────────

        public static Dictionary<string, object> HeightStats(float[,] heights, float sizeY)
        {
            var h = heights.GetLength(0);
            var w = heights.GetLength(1);
            float min = float.MaxValue, max = float.MinValue;
            double sum = 0;
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var v = heights[y, x];
                if (v < min) min = v;
                if (v > max) max = v;
                sum += v;
            }
            var n = Math.Max(1, w * h);
            return new Dictionary<string, object>
            {
                { "min", Round(min * sizeY) },
                { "max", Round(max * sizeY) },
                { "mean", Round((float)(sum / n) * sizeY) }
            };
        }

        public static double Round(float v) => Math.Round(v, 4);

        /// <summary>Largest 2^n+1 heightmap resolution within Unity's 33..4097 range closest to <paramref name="requested"/>.</summary>
        public static int SnapHeightmapResolution(int requested)
        {
            var best = 33;
            for (var p = 32; p <= 4096; p *= 2)
                if (Math.Abs(p + 1 - requested) < Math.Abs(best - requested)) best = p + 1;
            return best;
        }

        /// <summary>Closest power of two within <paramref name="min"/>..<paramref name="max"/>.</summary>
        public static int SnapPowerOfTwo(int requested, int min, int max)
        {
            var best = min;
            for (var p = min; p <= max; p *= 2)
                if (Math.Abs(p - requested) < Math.Abs(best - requested)) best = p;
            return best;
        }
    }
}

#endif
