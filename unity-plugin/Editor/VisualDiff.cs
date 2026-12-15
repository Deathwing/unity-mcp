// VisualDiff — the pure image-diff math behind visual_compare,
// visual_baseline check and capture_ab: per-pixel delta with a per-channel
// tolerance, ignore regions, pixelmatch-style anti-aliasing detection, PSNR,
// a windowed grayscale SSIM, changed-region clustering into bounding boxes,
// and the overlay / heatmap renderings of a result.
//
// Pure: operates on Color32[] arrays (no textures, no editor state) so it is
// unit-testable headless (VisualDiffTests). Every array is ROW-MAJOR with
// row 0 at the TOP (screen/viewer convention) — rects in and out use that
// origin too. VisualCapture converts from/to Unity's bottom-up textures.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>Axis-aligned pixel rectangle, top-left origin, exclusive right/bottom.</summary>
    internal struct PixelRect
    {
        public int X, Y, Width, Height;

        public PixelRect(int x, int y, int width, int height)
        {
            X = x; Y = y; Width = width; Height = height;
        }

        // Edges are computed in long and saturated to int, so agent-supplied
        // rects with huge / negative coordinates (x = int.MaxValue, width =
        // int.MaxValue, …) never wrap around.
        public int Right => Sat((long)X + Width);
        public int Bottom => Sat((long)Y + Height);
        public long Area => (long)Math.Max(0, Width) * Math.Max(0, Height);
        public bool IsEmpty => Width <= 0 || Height <= 0;
        public bool Contains(int x, int y) => x >= X && (long)x < (long)X + Width && y >= Y && (long)y < (long)Y + Height;

        /// <summary>Saturating long → int.</summary>
        internal static int Sat(long v) => v > int.MaxValue ? int.MaxValue : v < int.MinValue ? int.MinValue : (int)v;

        /// <summary>Clip to [0,w)x[0,h); may become empty. Overflow-safe for any input.</summary>
        public PixelRect Clip(int w, int h)
        {
            long x0 = Math.Max(0L, X);
            long y0 = Math.Max(0L, Y);
            long x1 = Math.Min((long)w, (long)X + Width);
            long y1 = Math.Min((long)h, (long)Y + Height);
            return new PixelRect((int)Math.Min(x0, Math.Max(0, w)), (int)Math.Min(y0, Math.Max(0, h)),
                (int)Math.Max(0L, x1 - x0), (int)Math.Max(0L, y1 - y0));
        }

        public static PixelRect Union(PixelRect a, PixelRect b)
        {
            long x0 = Math.Min(a.X, b.X);
            long y0 = Math.Min(a.Y, b.Y);
            long x1 = Math.Max((long)a.X + a.Width, (long)b.X + b.Width);
            long y1 = Math.Max((long)a.Y + a.Height, (long)b.Y + b.Height);
            return new PixelRect((int)x0, (int)y0, Sat(x1 - x0), Sat(y1 - y0));
        }

        /// <summary>Chebyshev gap between two rects (0 when they touch or overlap).</summary>
        public static int Gap(PixelRect a, PixelRect b)
        {
            var dx = Math.Max(0L, Math.Max((long)a.X - ((long)b.X + b.Width), (long)b.X - ((long)a.X + a.Width)));
            var dy = Math.Max(0L, Math.Max((long)a.Y - ((long)b.Y + b.Height), (long)b.Y - ((long)a.Y + a.Height)));
            return Sat(Math.Max(dx, dy));
        }

        public Dictionary<string, object> ToDict() => new Dictionary<string, object>
        {
            { "x", X }, { "y", Y }, { "width", Width }, { "height", Height }
        };

        public override string ToString() => $"({X},{Y} {Width}x{Height})";
    }

    internal sealed class DiffOptions
    {
        /// <summary>Per-channel tolerance 0–255: a pixel mismatches when any compared channel differs by MORE than this.</summary>
        public int Threshold = VisualDiff.DefaultThreshold;
        /// <summary>Also compare the alpha channel (default: RGB only).</summary>
        public bool CompareAlpha;
        /// <summary>Do not count pixels that look like anti-aliased edges as mismatches (reported separately).</summary>
        public bool IgnoreAntialiasing;
        /// <summary>Regions excluded from every metric (top-left origin).</summary>
        public List<PixelRect> IgnoreRegions = new List<PixelRect>();
        /// <summary>Maximum number of changed-region boxes reported.</summary>
        public int MaxBoxes = VisualDiff.DefaultMaxBoxes;
        /// <summary>Mismatches closer than this many pixels join one box; &lt;= 0 = automatic (~1/80 of the long edge, min 4).</summary>
        public int ClusterGap;
        /// <summary>SSIM window edge in pixels (non-overlapping windows).</summary>
        public int SsimWindow = 8;
    }

    internal sealed class DiffBox
    {
        public PixelRect Rect;
        public long Pixels;

        public Dictionary<string, object> ToDict()
        {
            var d = Rect.ToDict();
            d["pixels"] = Pixels;
            return d;
        }
    }

    internal sealed class DiffResult
    {
        // Pixel classes in Kind[].
        public const byte KindSame = 0;
        public const byte KindMismatch = 1;
        public const byte KindAntialiased = 2;
        public const byte KindIgnored = 3;

        public int Width, Height;
        public int Threshold;
        public long TotalPixels, ComparedPixels, IgnoredPixels, MismatchedPixels, AntialiasedPixels;
        /// <summary>MismatchedPixels / ComparedPixels * 100.</summary>
        public double MismatchPercent;
        /// <summary>Largest per-channel delta over compared pixels (0–255).</summary>
        public int MaxDelta;
        /// <summary>Mean per-pixel delta (max channel) over compared pixels (0–255).</summary>
        public double MeanDelta;
        /// <summary>Peak signal-to-noise ratio in dB, capped at <see cref="VisualDiff.PsnrIdentical"/> (= identical).</summary>
        public double Psnr;
        /// <summary>Mean SSIM of grayscale windows (1 = structurally identical).</summary>
        public double Ssim;
        /// <summary>Bounding box of all mismatched pixels (null when none).</summary>
        public PixelRect? Bounds;
        public List<DiffBox> Boxes = new List<DiffBox>();
        /// <summary>Per-pixel max-channel delta, top-down row-major.</summary>
        public byte[] Delta;
        /// <summary>Per-pixel class (KindSame/KindMismatch/KindAntialiased/KindIgnored).</summary>
        public byte[] Kind;

        public bool Identical => MismatchedPixels == 0 && MaxDelta == 0;
    }

    internal static class VisualDiff
    {
        public const int DefaultThreshold = 3;
        public const int DefaultMaxBoxes = 8;
        public const double PsnrIdentical = 100.0;
        /// <summary>Above this many raw clusters the grid is coarsened before pairwise merging (keeps merging O(n²) cheap).</summary>
        private const int MaxRawClusters = 256;

        // ─── Compare ─────────────────────────────────────────────────────

        public static DiffResult Compare(Color32[] a, Color32[] b, int width, int height, DiffOptions options = null)
        {
            if (a == null) throw new ArgumentNullException(nameof(a));
            if (b == null) throw new ArgumentNullException(nameof(b));
            if (width < 1 || height < 1) throw new ArgumentException($"invalid size {width}x{height}");
            var n = (long)width * height;
            if (a.Length != n || b.Length != n)
                throw new ArgumentException($"image sizes differ: expected {n} pixels ({width}x{height}), got {a.Length} and {b.Length}");
            var o = options ?? new DiffOptions();
            var threshold = Math.Max(0, Math.Min(255, o.Threshold));

            var r = new DiffResult
            {
                Width = width,
                Height = height,
                Threshold = threshold,
                TotalPixels = n,
                Delta = new byte[n],
                Kind = new byte[n],
            };

            // Ignore mask.
            if (o.IgnoreRegions != null)
            {
                foreach (var region in o.IgnoreRegions)
                {
                    var c = region.Clip(width, height);
                    if (c.IsEmpty) continue;
                    for (var y = c.Y; y < c.Bottom; y++)
                        for (var x = c.X; x < c.Right; x++)
                            r.Kind[y * width + x] = DiffResult.KindIgnored;
                }
            }

            double sumDelta = 0, sumSq = 0;
            long channels = 0;
            var minX = int.MaxValue; var minY = int.MaxValue; var maxX = -1; var maxY = -1;

            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var i = y * width + x;
                    if (r.Kind[i] == DiffResult.KindIgnored) { r.IgnoredPixels++; continue; }
                    r.ComparedPixels++;

                    var pa = a[i];
                    var pb = b[i];
                    int dr = Math.Abs(pa.r - pb.r), dg = Math.Abs(pa.g - pb.g), db = Math.Abs(pa.b - pb.b);
                    var d = Math.Max(dr, Math.Max(dg, db));
                    sumSq += dr * dr + dg * dg + db * db;
                    channels += 3;
                    if (o.CompareAlpha)
                    {
                        var da = Math.Abs(pa.a - pb.a);
                        d = Math.Max(d, da);
                        sumSq += da * da;
                        channels++;
                    }
                    r.Delta[i] = (byte)d;
                    sumDelta += d;
                    if (d > r.MaxDelta) r.MaxDelta = d;
                    if (d <= threshold) continue;

                    if (o.IgnoreAntialiasing &&
                        (IsAntialiased(a, x, y, width, height, b) || IsAntialiased(b, x, y, width, height, a)))
                    {
                        r.Kind[i] = DiffResult.KindAntialiased;
                        r.AntialiasedPixels++;
                        continue;
                    }

                    r.Kind[i] = DiffResult.KindMismatch;
                    r.MismatchedPixels++;
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }

            r.MeanDelta = r.ComparedPixels > 0 ? sumDelta / r.ComparedPixels : 0;
            r.MismatchPercent = r.ComparedPixels > 0 ? r.MismatchedPixels * 100.0 / r.ComparedPixels : 0;
            r.Psnr = ComputePsnr(channels > 0 ? sumSq / channels : 0);
            r.Ssim = ComputeSsim(a, b, width, height, r.Kind, o.SsimWindow);
            if (r.MismatchedPixels > 0)
            {
                r.Bounds = new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
                r.Boxes = ClusterBoxes(r.Kind, width, height, o.MaxBoxes, o.ClusterGap);
            }
            return r;
        }

        /// <summary>10·log10(255²/MSE), capped at PsnrIdentical (MSE 0 → cap).</summary>
        public static double ComputePsnr(double mse)
        {
            if (mse <= 1e-12) return PsnrIdentical;
            var p = 10.0 * Math.Log10(255.0 * 255.0 / mse);
            return Math.Min(PsnrIdentical, p);
        }

        // ─── SSIM ────────────────────────────────────────────────────────

        private static double Luma(Color32 c) => 0.299 * c.r + 0.587 * c.g + 0.114 * c.b;

        /// <summary>
        /// Mean SSIM over non-overlapping grayscale windows (edge windows are
        /// partial). Windows containing an ignored pixel are skipped; with no
        /// usable window the result is 1.
        /// </summary>
        public static double ComputeSsim(Color32[] a, Color32[] b, int width, int height, byte[] kind = null, int window = 8)
        {
            const double C1 = (0.01 * 255) * (0.01 * 255);
            const double C2 = (0.03 * 255) * (0.03 * 255);
            if (window < 2) window = 2;
            double total = 0;
            long windows = 0;

            for (var wy = 0; wy < height; wy += window)
            {
                for (var wx = 0; wx < width; wx += window)
                {
                    var x1 = Math.Min(width, wx + window);
                    var y1 = Math.Min(height, wy + window);
                    double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
                    var count = 0;
                    var skip = false;
                    for (var y = wy; y < y1 && !skip; y++)
                    {
                        for (var x = wx; x < x1; x++)
                        {
                            var i = y * width + x;
                            if (kind != null && kind[i] == DiffResult.KindIgnored) { skip = true; break; }
                            var la = Luma(a[i]);
                            var lb = Luma(b[i]);
                            sa += la; sb += lb; saa += la * la; sbb += lb * lb; sab += la * lb;
                            count++;
                        }
                    }
                    if (skip || count == 0) continue;
                    var ma = sa / count;
                    var mb = sb / count;
                    var va = Math.Max(0, saa / count - ma * ma);
                    var vb = Math.Max(0, sbb / count - mb * mb);
                    var cov = sab / count - ma * mb;
                    var s = ((2 * ma * mb + C1) * (2 * cov + C2)) / ((ma * ma + mb * mb + C1) * (va + vb + C2));
                    total += s;
                    windows++;
                }
            }
            return windows == 0 ? 1.0 : total / windows;
        }

        // ─── Anti-aliasing detection (after pixelmatch's heuristic) ──────

        /// <summary>
        /// True when pixel (x,y) of <paramref name="img"/> looks like an
        /// anti-aliased edge: at most two neighbours share its brightness, it
        /// lies between a darker and a brighter neighbour, and one of those
        /// extremes is part of a flat area in BOTH images.
        /// </summary>
        internal static bool IsAntialiased(Color32[] img, int x1, int y1, int width, int height, Color32[] other)
        {
            var x0 = Math.Max(x1 - 1, 0);
            var y0 = Math.Max(y1 - 1, 0);
            var x2 = Math.Min(x1 + 1, width - 1);
            var y2 = Math.Min(y1 + 1, height - 1);
            var center = Luma(img[y1 * width + x1]);
            var zeroes = x1 == x0 || x1 == x2 || y1 == y0 || y1 == y2 ? 1 : 0;
            double min = 0, max = 0;
            int minX = 0, minY = 0, maxX = 0, maxY = 0;

            for (var x = x0; x <= x2; x++)
            {
                for (var y = y0; y <= y2; y++)
                {
                    if (x == x1 && y == y1) continue;
                    var delta = Luma(img[y * width + x]) - center;
                    if (Math.Abs(delta) < 1e-9)
                    {
                        zeroes++;
                        if (zeroes > 2) return false;
                    }
                    else if (delta < min)
                    {
                        min = delta; minX = x; minY = y;
                    }
                    else if (delta > max)
                    {
                        max = delta; maxX = x; maxY = y;
                    }
                }
            }
            if (min == 0 || max == 0) return false;
            return (HasManySiblings(img, minX, minY, width, height) && HasManySiblings(other, minX, minY, width, height)) ||
                   (HasManySiblings(img, maxX, maxY, width, height) && HasManySiblings(other, maxX, maxY, width, height));
        }

        /// <summary>More than two of the pixel's neighbours have exactly its colour (edge pixels count one free sibling).</summary>
        private static bool HasManySiblings(Color32[] img, int x1, int y1, int width, int height)
        {
            var x0 = Math.Max(x1 - 1, 0);
            var y0 = Math.Max(y1 - 1, 0);
            var x2 = Math.Min(x1 + 1, width - 1);
            var y2 = Math.Min(y1 + 1, height - 1);
            var c = img[y1 * width + x1];
            var zeroes = x1 == x0 || x1 == x2 || y1 == y0 || y1 == y2 ? 1 : 0;
            for (var x = x0; x <= x2; x++)
            {
                for (var y = y0; y <= y2; y++)
                {
                    if (x == x1 && y == y1) continue;
                    var p = img[y * width + x];
                    if (p.r == c.r && p.g == c.g && p.b == c.b && p.a == c.a) zeroes++;
                    if (zeroes > 2) return true;
                }
            }
            return false;
        }

        // ─── Changed-region clustering ───────────────────────────────────

        /// <summary>Automatic merge distance: ~1/80 of the long edge, at least 4 px.</summary>
        public static int AutoGap(int width, int height) => Math.Max(4, Math.Max(width, height) / 80);

        /// <summary>
        /// Group mismatched pixels (Kind == KindMismatch) into at most
        /// <paramref name="maxBoxes"/> boxes: bin into gap-sized cells, take
        /// 8-connected cell components (each box is the tight pixel bounds of
        /// its component), coarsen the grid while there are too many, then
        /// greedily merge the closest pair until the cap holds. Sorted by
        /// pixel count, largest first.
        /// </summary>
        public static List<DiffBox> ClusterBoxes(byte[] kind, int width, int height, int maxBoxes, int gap)
        {
            if (maxBoxes < 1) maxBoxes = 1;
            var cell = gap > 0 ? gap : AutoGap(width, height);
            List<DiffBox> boxes;
            while (true)
            {
                boxes = CellComponents(kind, width, height, cell);
                if (boxes.Count <= MaxRawClusters || cell >= Math.Max(width, height)) break;
                cell *= 2;
            }

            while (boxes.Count > maxBoxes)
            {
                int bi = 0, bj = 1;
                var best = int.MaxValue;
                long bestArea = long.MaxValue;
                for (var i = 0; i < boxes.Count; i++)
                {
                    for (var j = i + 1; j < boxes.Count; j++)
                    {
                        var g = PixelRect.Gap(boxes[i].Rect, boxes[j].Rect);
                        var area = PixelRect.Union(boxes[i].Rect, boxes[j].Rect).Area;
                        if (g < best || (g == best && area < bestArea))
                        {
                            best = g; bestArea = area; bi = i; bj = j;
                        }
                    }
                }
                boxes[bi] = new DiffBox { Rect = PixelRect.Union(boxes[bi].Rect, boxes[bj].Rect), Pixels = boxes[bi].Pixels + boxes[bj].Pixels };
                boxes.RemoveAt(bj);
            }

            boxes.Sort((p, q) => q.Pixels != p.Pixels ? q.Pixels.CompareTo(p.Pixels) : p.Rect.Y != q.Rect.Y ? p.Rect.Y.CompareTo(q.Rect.Y) : p.Rect.X.CompareTo(q.Rect.X));
            return boxes;
        }

        private static List<DiffBox> CellComponents(byte[] kind, int width, int height, int cell)
        {
            var cw = (width + cell - 1) / cell;
            var ch = (height + cell - 1) / cell;
            var count = new long[cw * ch];
            var cminX = new int[cw * ch];
            var cminY = new int[cw * ch];
            var cmaxX = new int[cw * ch];
            var cmaxY = new int[cw * ch];

            for (var y = 0; y < height; y++)
            {
                var row = y * width;
                var cy = y / cell;
                for (var x = 0; x < width; x++)
                {
                    if (kind[row + x] != DiffResult.KindMismatch) continue;
                    var c = cy * cw + x / cell;
                    if (count[c] == 0)
                    {
                        cminX[c] = x; cmaxX[c] = x; cminY[c] = y; cmaxY[c] = y;
                    }
                    else
                    {
                        if (x < cminX[c]) cminX[c] = x;
                        if (x > cmaxX[c]) cmaxX[c] = x;
                        if (y < cminY[c]) cminY[c] = y;
                        if (y > cmaxY[c]) cmaxY[c] = y;
                    }
                    count[c]++;
                }
            }

            var visited = new bool[cw * ch];
            var result = new List<DiffBox>();
            var stack = new Stack<int>();
            for (var start = 0; start < count.Length; start++)
            {
                if (count[start] == 0 || visited[start]) continue;
                visited[start] = true;
                stack.Push(start);
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
                long pixels = 0;
                while (stack.Count > 0)
                {
                    var c = stack.Pop();
                    pixels += count[c];
                    x0 = Math.Min(x0, cminX[c]); y0 = Math.Min(y0, cminY[c]);
                    x1 = Math.Max(x1, cmaxX[c]); y1 = Math.Max(y1, cmaxY[c]);
                    var cx = c % cw;
                    var cy = c / cw;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            var nx = cx + dx;
                            var ny = cy + dy;
                            if (nx < 0 || ny < 0 || nx >= cw || ny >= ch) continue;
                            var nc = ny * cw + nx;
                            if (count[nc] == 0 || visited[nc]) continue;
                            visited[nc] = true;
                            stack.Push(nc);
                        }
                    }
                }
                result.Add(new DiffBox { Rect = new PixelRect(x0, y0, x1 - x0 + 1, y1 - y0 + 1), Pixels = pixels });
            }
            return result;
        }

        // ─── Renderings ──────────────────────────────────────────────────

        private static readonly Color32 MismatchColor = new Color32(230, 20, 20, 255);
        private static readonly Color32 AntialiasColor = new Color32(255, 200, 0, 255);
        private static readonly Color32 BoxColor = new Color32(255, 0, 255, 255);

        /// <summary>
        /// Overlay: <paramref name="baseImage"/> as a faded grayscale, mismatched
        /// pixels red, anti-aliased pixels yellow, ignored regions tinted blue,
        /// and (optionally) each changed-region box outlined in magenta.
        /// </summary>
        public static Color32[] RenderOverlay(Color32[] baseImage, DiffResult r, bool drawBoxes = true)
        {
            var w = r.Width;
            var h = r.Height;
            var outPx = new Color32[w * h];
            for (var i = 0; i < outPx.Length; i++)
            {
                var g = (byte)(150 + Luma(baseImage[i]) * 0.38);
                switch (r.Kind[i])
                {
                    case DiffResult.KindMismatch: outPx[i] = MismatchColor; break;
                    case DiffResult.KindAntialiased: outPx[i] = AntialiasColor; break;
                    case DiffResult.KindIgnored: outPx[i] = new Color32((byte)(g * 0.55), (byte)(g * 0.7), 255, 255); break;
                    default: outPx[i] = new Color32(g, g, g, 255); break;
                }
            }
            if (drawBoxes && r.Boxes != null)
                foreach (var box in r.Boxes) DrawRect(outPx, w, h, Inflate(box.Rect, 2, w, h), BoxColor, 2);
            return outPx;
        }

        /// <summary>
        /// Heatmap: black where identical, every non-zero delta coloured by
        /// magnitude (blue → green → yellow → red, sqrt-scaled so small
        /// deltas stay visible); ignored regions dark blue.
        /// </summary>
        public static Color32[] RenderHeatmap(DiffResult r)
        {
            var outPx = new Color32[r.Width * r.Height];
            for (var i = 0; i < outPx.Length; i++)
            {
                if (r.Kind[i] == DiffResult.KindIgnored) { outPx[i] = new Color32(0, 0, 60, 255); continue; }
                var d = r.Delta[i];
                if (d == 0) { outPx[i] = new Color32(0, 0, 0, 255); continue; }
                var t = Math.Sqrt(d / 255.0);
                var c = Ramp(t);
                // Sub-threshold deltas are drawn at half brightness.
                if (d <= r.Threshold) c = new Color32((byte)(c.r / 2), (byte)(c.g / 2), (byte)(c.b / 2), 255);
                outPx[i] = c;
            }
            return outPx;
        }

        private static Color32 Ramp(double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            double r, g, b;
            if (t < 0.25) { r = 0; g = t / 0.25; b = 1; }
            else if (t < 0.5) { r = 0; g = 1; b = 1 - (t - 0.25) / 0.25; }
            else if (t < 0.75) { r = (t - 0.5) / 0.25; g = 1; b = 0; }
            else { r = 1; g = 1 - (t - 0.75) / 0.25; b = 0; }
            return new Color32((byte)(r * 255), (byte)(g * 255), (byte)(b * 255), 255);
        }

        private static PixelRect Inflate(PixelRect r, int by, int w, int h) =>
            new PixelRect(PixelRect.Sat((long)r.X - by), PixelRect.Sat((long)r.Y - by),
                PixelRect.Sat((long)r.Width + 2L * by), PixelRect.Sat((long)r.Height + 2L * by)).Clip(w, h);

        /// <summary>Outline a rect (clipped) with the given thickness.</summary>
        public static void DrawRect(Color32[] px, int w, int h, PixelRect rect, Color32 color, int thickness)
        {
            var c = rect.Clip(w, h);
            if (c.IsEmpty) return;
            for (var t = 0; t < thickness; t++)
            {
                var top = c.Y + t;
                var bottom = c.Bottom - 1 - t;
                var left = c.X + t;
                var right = c.Right - 1 - t;
                if (top > bottom || left > right) break;
                for (var x = left; x <= right; x++)
                {
                    px[top * w + x] = color;
                    px[bottom * w + x] = color;
                }
                for (var y = top; y <= bottom; y++)
                {
                    px[y * w + left] = color;
                    px[y * w + right] = color;
                }
            }
        }

        // ─── Geometry helpers ────────────────────────────────────────────

        /// <summary>Bilinear resample to dw x dh (returns a new array; same-size input is copied).</summary>
        public static Color32[] ResizeBilinear(Color32[] src, int sw, int sh, int dw, int dh)
        {
            if (src == null) throw new ArgumentNullException(nameof(src));
            if (src.Length != (long)sw * sh) throw new ArgumentException("source size does not match its dimensions");
            if (dw < 1 || dh < 1) throw new ArgumentException($"invalid target size {dw}x{dh}");
            var dst = new Color32[dw * dh];
            if (sw == dw && sh == dh) { Array.Copy(src, dst, src.Length); return dst; }
            for (var y = 0; y < dh; y++)
            {
                var fy = sh == 1 ? 0 : Math.Max(0, (y + 0.5) * sh / dh - 0.5);
                var y0 = Math.Min(sh - 1, (int)fy);
                var y1 = Math.Min(sh - 1, y0 + 1);
                var ty = fy - y0;
                for (var x = 0; x < dw; x++)
                {
                    var fx = sw == 1 ? 0 : Math.Max(0, (x + 0.5) * sw / dw - 0.5);
                    var x0 = Math.Min(sw - 1, (int)fx);
                    var x1 = Math.Min(sw - 1, x0 + 1);
                    var tx = fx - x0;
                    var p00 = src[y0 * sw + x0];
                    var p10 = src[y0 * sw + x1];
                    var p01 = src[y1 * sw + x0];
                    var p11 = src[y1 * sw + x1];
                    dst[y * dw + x] = new Color32(
                        Lerp2(p00.r, p10.r, p01.r, p11.r, tx, ty),
                        Lerp2(p00.g, p10.g, p01.g, p11.g, tx, ty),
                        Lerp2(p00.b, p10.b, p01.b, p11.b, tx, ty),
                        Lerp2(p00.a, p10.a, p01.a, p11.a, tx, ty));
                }
            }
            return dst;
        }

        private static byte Lerp2(byte a, byte b, byte c, byte d, double tx, double ty)
        {
            var top = a + (b - a) * tx;
            var bottom = c + (d - c) * tx;
            var v = top + (bottom - top) * ty;
            return (byte)Math.Max(0, Math.Min(255, Math.Round(v)));
        }

        /// <summary>Flip rows in place (bottom-up ⇄ top-down).</summary>
        public static void FlipRows(Color32[] px, int width, int height)
        {
            var row = new Color32[width];
            for (var y = 0; y < height / 2; y++)
            {
                var top = y * width;
                var bottom = (height - 1 - y) * width;
                Array.Copy(px, top, row, 0, width);
                Array.Copy(px, bottom, px, top, width);
                Array.Copy(row, 0, px, bottom, width);
            }
        }

        /// <summary>Lay images (top-down) side by side, top-aligned, on black.</summary>
        public static Color32[] ConcatHorizontal(IList<Color32[]> images, IList<int> widths, IList<int> heights, out int width, out int height)
        {
            width = 0; height = 0;
            for (var i = 0; i < images.Count; i++)
            {
                width += widths[i];
                height = Math.Max(height, heights[i]);
            }
            var outPx = new Color32[Math.Max(1, width * height)];
            for (var i = 0; i < outPx.Length; i++) outPx[i] = new Color32(0, 0, 0, 255);
            var ox = 0;
            for (var i = 0; i < images.Count; i++)
            {
                for (var y = 0; y < heights[i]; y++)
                    Array.Copy(images[i], y * widths[i], outPx, y * width + ox, widths[i]);
                ox += widths[i];
            }
            return outPx;
        }

        // ─── Result shaping ──────────────────────────────────────────────

        public static double Round(double v, int digits = 4) => Math.Round(v, digits, MidpointRounding.AwayFromZero);

        /// <summary>Shared metrics block used by every visual tool's result.</summary>
        public static Dictionary<string, object> MetricsToDict(DiffResult r)
        {
            var boxes = new List<object>();
            foreach (var b in r.Boxes) boxes.Add(b.ToDict());
            var d = new Dictionary<string, object>
            {
                { "identical", r.Identical },
                { "mismatchedPixels", r.MismatchedPixels },
                { "mismatchPercent", Round(r.MismatchPercent) },
                { "comparedPixels", r.ComparedPixels },
                { "maxDelta", r.MaxDelta },
                { "meanDelta", Round(r.MeanDelta) },
                { "psnr", Round(r.Psnr, 2) },
                { "ssim", Round(r.Ssim, 5) },
                { "threshold", r.Threshold },
                { "boxes", boxes },
            };
            if (r.IgnoredPixels > 0) d["ignoredPixels"] = r.IgnoredPixels;
            if (r.AntialiasedPixels > 0) d["antialiasedPixels"] = r.AntialiasedPixels;
            d["changedBounds"] = r.Bounds.HasValue ? r.Bounds.Value.ToDict() : null;
            return d;
        }
    }
}

#endif
