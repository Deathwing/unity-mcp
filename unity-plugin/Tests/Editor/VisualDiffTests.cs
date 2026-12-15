// VisualDiffTests — the pure diff math behind visual_compare / visual_baseline
// / capture_ab (no textures, no rendering).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using NUnit.Framework;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class VisualDiffTests
    {
        private static Color32[] Solid(int w, int h, byte r, byte g, byte b)
        {
            var px = new Color32[w * h];
            for (var i = 0; i < px.Length; i++) px[i] = new Color32(r, g, b, 255);
            return px;
        }

        private static Color32[] Copy(Color32[] px) => (Color32[])px.Clone();

        private static void Fill(Color32[] px, int w, PixelRect rect, Color32 c)
        {
            for (var y = rect.Y; y < rect.Bottom; y++)
                for (var x = rect.X; x < rect.Right; x++)
                    px[y * w + x] = c;
        }

        /// <summary>Deterministic pseudo-random gradient image (so SSIM has structure to compare).</summary>
        private static Color32[] Pattern(int w, int h)
        {
            var px = new Color32[w * h];
            var rng = new System.Random(1234);
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                    px[y * w + x] = new Color32((byte)(x * 255 / w), (byte)(y * 255 / h), (byte)rng.Next(0, 256), 255);
            return px;
        }

        // ─── Basic metrics ───────────────────────────────────────────────

        [Test]
        public void Identical_ReportsZeroDifference()
        {
            var a = Pattern(32, 24);
            var r = VisualDiff.Compare(a, Copy(a), 32, 24, new DiffOptions { Threshold = 0 });
            Assert.AreEqual(0, r.MismatchedPixels);
            Assert.AreEqual(0.0, r.MismatchPercent);
            Assert.AreEqual(0, r.MaxDelta);
            Assert.AreEqual(0.0, r.MeanDelta);
            Assert.AreEqual(VisualDiff.PsnrIdentical, r.Psnr);
            Assert.AreEqual(1.0, r.Ssim, 1e-9);
            Assert.IsNull(r.Bounds);
            Assert.AreEqual(0, r.Boxes.Count);
            Assert.IsTrue(r.Identical);
            Assert.AreEqual(32 * 24, r.ComparedPixels);
        }

        [Test]
        public void SinglePixel_IsFoundWithExactBounds()
        {
            const int W = 20, H = 10;
            var a = Solid(W, H, 10, 20, 30);
            var b = Copy(a);
            b[3 * W + 7] = new Color32(200, 20, 30, 255); // (x=7, y=3) top-left origin
            var r = VisualDiff.Compare(a, b, W, H, new DiffOptions { Threshold = 0 });

            Assert.AreEqual(1, r.MismatchedPixels);
            Assert.AreEqual(100.0 / (W * H), r.MismatchPercent, 1e-9);
            Assert.AreEqual(190, r.MaxDelta);
            Assert.AreEqual(190.0 / (W * H), r.MeanDelta, 1e-9);
            Assert.IsTrue(r.Bounds.HasValue);
            Assert.AreEqual(new PixelRect(7, 3, 1, 1).ToString(), r.Bounds.Value.ToString());
            Assert.AreEqual(1, r.Boxes.Count);
            Assert.AreEqual(1, r.Boxes[0].Pixels);
            Assert.AreEqual(new PixelRect(7, 3, 1, 1).ToString(), r.Boxes[0].Rect.ToString());
            Assert.Less(r.Psnr, VisualDiff.PsnrIdentical);
            Assert.AreEqual(DiffResult.KindMismatch, r.Kind[3 * W + 7]);
        }

        [Test]
        public void Threshold_IsAStrictPerChannelTolerance()
        {
            var a = Solid(8, 8, 100, 100, 100);
            var b = Solid(8, 8, 105, 100, 98); // max channel delta 5
            Assert.AreEqual(0, VisualDiff.Compare(a, b, 8, 8, new DiffOptions { Threshold = 5 }).MismatchedPixels, "delta == threshold passes");
            Assert.AreEqual(64, VisualDiff.Compare(a, b, 8, 8, new DiffOptions { Threshold = 4 }).MismatchedPixels, "delta > threshold fails");
            var r = VisualDiff.Compare(a, b, 8, 8, new DiffOptions { Threshold = 5 });
            Assert.AreEqual(5, r.MaxDelta, "maxDelta is reported even below threshold");
            Assert.AreEqual(5.0, r.MeanDelta, 1e-9);
            Assert.IsFalse(r.Identical);
        }

        [Test]
        public void Alpha_IsIgnoredUnlessRequested()
        {
            var a = Solid(4, 4, 50, 50, 50);
            var b = Copy(a);
            b[0] = new Color32(50, 50, 50, 0);
            Assert.AreEqual(0, VisualDiff.Compare(a, b, 4, 4, new DiffOptions { Threshold = 0 }).MismatchedPixels);
            Assert.AreEqual(1, VisualDiff.Compare(a, b, 4, 4, new DiffOptions { Threshold = 0, CompareAlpha = true }).MismatchedPixels);
        }

        [Test]
        public void IgnoreRegions_ExcludePixelsFromEveryMetric()
        {
            const int W = 16, H = 16;
            var a = Solid(W, H, 0, 0, 0);
            var b = Copy(a);
            Fill(b, W, new PixelRect(4, 4, 3, 2), new Color32(255, 255, 255, 255));
            var opts = new DiffOptions { Threshold = 0, IgnoreRegions = new List<PixelRect> { new PixelRect(3, 3, 5, 5) } };
            var r = VisualDiff.Compare(a, b, W, H, opts);
            Assert.AreEqual(0, r.MismatchedPixels);
            Assert.AreEqual(0, r.MaxDelta);
            Assert.AreEqual(25, r.IgnoredPixels);
            Assert.AreEqual(W * H - 25, r.ComparedPixels);
            Assert.AreEqual(VisualDiff.PsnrIdentical, r.Psnr);
            Assert.AreEqual(DiffResult.KindIgnored, r.Kind[4 * W + 4]);

            // A region hanging off the image is clipped, not an error.
            opts.IgnoreRegions = new List<PixelRect> { new PixelRect(-10, -10, 15, 15) };
            var r2 = VisualDiff.Compare(a, b, W, H, opts);
            Assert.AreEqual(25, r2.IgnoredPixels);
            Assert.AreEqual(5, r2.MismatchedPixels, "pixels outside the clipped region still count: (4..6,4..5) minus the (4,4) corner");
        }

        [Test]
        public void IgnoreRegions_HugeOrNegativeCoordinates_ClampWithoutOverflow()
        {
            const int W = 16, H = 8;
            var a = Solid(W, H, 0, 0, 0);
            var b = Copy(a);
            b[2 * W + 3] = new Color32(255, 0, 0, 255);
            var opts = new DiffOptions
            {
                Threshold = 0,
                IgnoreRegions = new List<PixelRect>
                {
                    new PixelRect(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue), // far off, right edge would wrap
                    new PixelRect(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue), // ends at -1: off-image
                    new PixelRect(int.MinValue, 0, int.MaxValue, 4),
                },
            };
            Dictionary<string, object> metrics = null;
            Assert.DoesNotThrow(() => metrics = VisualDiff.MetricsToDict(VisualDiff.Compare(a, b, W, H, opts)));
            var r = VisualDiff.Compare(a, b, W, H, opts);
            Assert.AreEqual(0, r.IgnoredPixels, "no wrapped region may mask pixels");
            Assert.AreEqual(1, r.MismatchedPixels);
            Assert.IsNotNull(metrics);

            // A region covering the whole image from far outside it masks everything.
            opts.IgnoreRegions = new List<PixelRect> { new PixelRect(-5, -5, int.MaxValue, int.MaxValue) };
            var all = VisualDiff.Compare(a, b, W, H, opts);
            Assert.AreEqual(W * H, all.IgnoredPixels);
            Assert.AreEqual(0, all.MismatchedPixels);

            // Edge arithmetic saturates instead of wrapping.
            var huge = new PixelRect(int.MaxValue - 1, 0, int.MaxValue, 1);
            Assert.AreEqual(int.MaxValue, huge.Right);
            Assert.IsTrue(huge.Clip(W, H).IsEmpty);
            var u = PixelRect.Union(new PixelRect(int.MinValue, 0, 1, 1), new PixelRect(int.MaxValue - 1, 0, 1, 1));
            Assert.AreEqual(int.MaxValue, u.Width, "union width saturates");
            Assert.GreaterOrEqual(PixelRect.Gap(new PixelRect(int.MinValue, 0, 1, 1), new PixelRect(int.MaxValue - 1, 0, 1, 1)), 0);
        }

        [Test]
        public void ParseIgnoreRegion_ClampsHugeNumbersInsteadOfWrapping()
        {
            Assert.IsTrue(VisualTools.TryParseRect(new Dictionary<string, object> { { "x", 0.0 }, { "y", 0.0 }, { "width", 1e20 }, { "height", (double)int.MaxValue * 4 } }, out var r1));
            Assert.AreEqual(VisualTools.RegionEdgeLimit, r1.Width);
            Assert.AreEqual(VisualTools.RegionEdgeLimit, r1.Height);
            Assert.IsTrue(VisualTools.TryParseRect(new List<object> { -1e30, 5L, 10.0, "3" }, out var r2), "far off-image is accepted (and empty), not an error");
            Assert.AreEqual(-VisualTools.RegionEdgeLimit, r2.X);
            Assert.AreEqual(0, r2.Width, "ends far left of the image");
            Assert.AreEqual(3, r2.Height);
            Assert.IsTrue(VisualTools.TryParseRect(new Dictionary<string, object> { { "x", double.NegativeInfinity }, { "y", 0.0 }, { "width", double.PositiveInfinity }, { "height", 2.0 } }, out var r3));
            Assert.GreaterOrEqual(r3.Width, 0);
            Assert.IsFalse(VisualTools.TryParseRect(new Dictionary<string, object> { { "x", 0.0 }, { "y", 0.0 }, { "width", -1e20 }, { "height", 4.0 } }, out _), "non-positive width");
            Assert.IsFalse(VisualTools.TryParseRect(new Dictionary<string, object> { { "x", double.NaN }, { "y", 0.0 }, { "width", 4.0 }, { "height", 4.0 } }, out _), "NaN");

            // Through the tool option parser, then the diff: no exception, whole image ignored.
            Assert.IsTrue(VisualTools.TryReadDiffOptions(new Dictionary<string, object>
            {
                { "ignoreRegions", new List<object> { new Dictionary<string, object> { { "x", -1e12 }, { "y", -1e12 }, { "width", 1e15 }, { "height", 1e15 } } } },
            }, null, out var opts, out var err), err != null ? MiniJSON.Serialize(err) : "");
            var a = Solid(8, 8, 1, 2, 3);
            var r = VisualDiff.Compare(a, Solid(8, 8, 9, 9, 9), 8, 8, opts);
            Assert.AreEqual(64, r.IgnoredPixels);
        }

        // ─── Anti-aliasing ───────────────────────────────────────────────

        [Test]
        public void IgnoreAntialiasing_SkipsSoftenedEdgePixels()
        {
            const int W = 10, H = 10;
            var a = new Color32[W * H];
            for (var y = 0; y < H; y++)
                for (var x = 0; x < W; x++)
                    a[y * W + x] = x < 5 ? new Color32(0, 0, 0, 255) : new Color32(255, 255, 255, 255);
            var b = Copy(a);
            for (var y = 0; y < H; y++) b[y * W + 5] = new Color32(128, 128, 128, 255); // anti-aliased edge column

            var strict = VisualDiff.Compare(a, b, W, H, new DiffOptions { Threshold = 0 });
            Assert.AreEqual(H, strict.MismatchedPixels);

            var lenient = VisualDiff.Compare(a, b, W, H, new DiffOptions { Threshold = 0, IgnoreAntialiasing = true });
            Assert.AreEqual(0, lenient.MismatchedPixels);
            Assert.AreEqual(H, lenient.AntialiasedPixels);
        }

        [Test]
        public void IgnoreAntialiasing_StillCatchesRealChanges()
        {
            const int W = 12, H = 12;
            var a = Solid(W, H, 40, 40, 40);
            var b = Copy(a);
            Fill(b, W, new PixelRect(3, 3, 5, 5), new Color32(250, 10, 10, 255));
            var r = VisualDiff.Compare(a, b, W, H, new DiffOptions { Threshold = 0, IgnoreAntialiasing = true });
            Assert.Greater(r.MismatchedPixels, 15, "the interior of a solid block is not anti-aliasing");
        }

        // ─── Box clustering ──────────────────────────────────────────────

        [Test]
        public void Clustering_SeparatesDistantBlobs_AndMergesToMaxBoxes()
        {
            const int W = 200, H = 100;
            var a = Solid(W, H, 0, 0, 0);
            var b = Copy(a);
            var white = new Color32(255, 255, 255, 255);
            Fill(b, W, new PixelRect(10, 10, 20, 10), white);   // 200 px
            Fill(b, W, new PixelRect(150, 60, 10, 10), white);  // 100 px

            var two = VisualDiff.Compare(a, b, W, H, new DiffOptions { Threshold = 0, ClusterGap = 8 });
            Assert.AreEqual(2, two.Boxes.Count);
            Assert.AreEqual(new PixelRect(10, 10, 20, 10).ToString(), two.Boxes[0].Rect.ToString(), "largest first");
            Assert.AreEqual(200, two.Boxes[0].Pixels);
            Assert.AreEqual(new PixelRect(150, 60, 10, 10).ToString(), two.Boxes[1].Rect.ToString());
            Assert.AreEqual(new PixelRect(10, 10, 150, 60).ToString(), two.Bounds.Value.ToString());

            var one = VisualDiff.Compare(a, b, W, H, new DiffOptions { Threshold = 0, ClusterGap = 8, MaxBoxes = 1 });
            Assert.AreEqual(1, one.Boxes.Count);
            Assert.AreEqual(two.Bounds.Value.ToString(), one.Boxes[0].Rect.ToString(), "merged box covers both blobs");
            Assert.AreEqual(300, one.Boxes[0].Pixels);
        }

        [Test]
        public void Clustering_JoinsNearbyPixels_AndCapsScatteredNoise()
        {
            const int W = 64, H = 64;
            var kind = new byte[W * H];
            // Two pixels 3 px apart join with gap 4.
            kind[10 * W + 10] = DiffResult.KindMismatch;
            kind[10 * W + 13] = DiffResult.KindMismatch;
            var boxes = VisualDiff.ClusterBoxes(kind, W, H, 8, 4);
            Assert.AreEqual(1, boxes.Count);
            Assert.AreEqual(new PixelRect(10, 10, 4, 1).ToString(), boxes[0].Rect.ToString());

            // Noise everywhere never exceeds maxBoxes.
            var noise = new byte[W * H];
            for (var i = 0; i < noise.Length; i += 7) noise[i] = DiffResult.KindMismatch;
            var capped = VisualDiff.ClusterBoxes(noise, W, H, 3, 1);
            Assert.LessOrEqual(capped.Count, 3);
            long total = 0;
            foreach (var bx in capped) total += bx.Pixels;
            var expected = 0;
            for (var i = 0; i < noise.Length; i += 7) expected++;
            Assert.AreEqual(expected, total, "merging keeps every pixel");
        }

        // ─── PSNR / SSIM sanity ──────────────────────────────────────────

        [Test]
        public void PsnrAndSsim_DegradeMonotonicallyWithChange()
        {
            const int W = 64, H = 64;
            var a = Pattern(W, H);
            var light = Copy(a);
            var heavy = Copy(a);
            var rng = new System.Random(7);
            for (var i = 0; i < a.Length; i++)
            {
                var p = a[i];
                var n = rng.Next(-3, 4);
                light[i] = new Color32((byte)Mathf.Clamp(p.r + n, 0, 255), p.g, p.b, 255);
                heavy[i] = new Color32((byte)(255 - p.r), (byte)(255 - p.g), p.b, 255);
            }
            var rl = VisualDiff.Compare(a, light, W, H, new DiffOptions { Threshold = 0 });
            var rh = VisualDiff.Compare(a, heavy, W, H, new DiffOptions { Threshold = 0 });

            Assert.Greater(rl.Psnr, 40.0, "±3 noise is high PSNR");
            Assert.Less(rh.Psnr, 20.0, "an inverted image is low PSNR");
            Assert.Greater(rl.Ssim, 0.95);
            Assert.Less(rh.Ssim, rl.Ssim);
            Assert.LessOrEqual(rl.Ssim, 1.0 + 1e-9);
            Assert.GreaterOrEqual(rh.Ssim, -1.0 - 1e-9);
        }

        [Test]
        public void Psnr_MatchesTheFormula()
        {
            Assert.AreEqual(VisualDiff.PsnrIdentical, VisualDiff.ComputePsnr(0));
            Assert.AreEqual(10 * Math.Log10(255.0 * 255.0 / 100.0), VisualDiff.ComputePsnr(100), 1e-9);
            // Uniform +10 on one of three channels: MSE = 100/3.
            var a = Solid(4, 4, 0, 0, 0);
            var b = Solid(4, 4, 10, 0, 0);
            Assert.AreEqual(VisualDiff.ComputePsnr(100.0 / 3), VisualDiff.Compare(a, b, 4, 4).Psnr, 1e-9);
        }

        // ─── Sizes / geometry ────────────────────────────────────────────

        [Test]
        public void SizeMismatch_Throws_AndResizeFitsSizes()
        {
            var a = Solid(8, 4, 1, 2, 3);
            var b = Solid(4, 2, 1, 2, 3);
            Assert.Throws<ArgumentException>(() => VisualDiff.Compare(a, b, 8, 4));

            var fitted = VisualDiff.ResizeBilinear(b, 4, 2, 8, 4);
            Assert.AreEqual(32, fitted.Length);
            var r = VisualDiff.Compare(a, fitted, 8, 4, new DiffOptions { Threshold = 0 });
            Assert.AreEqual(0, r.MismatchedPixels, "a uniform image stays uniform when resampled");
        }

        [Test]
        public void ResizeBilinear_SameSizeIsACopy_AndShrinksGradients()
        {
            var p = Pattern(10, 6);
            var same = VisualDiff.ResizeBilinear(p, 10, 6, 10, 6);
            Assert.AreNotSame(p, same);
            CollectionAssert.AreEqual(p, same);
            var small = VisualDiff.ResizeBilinear(p, 10, 6, 5, 3);
            Assert.AreEqual(15, small.Length);
        }

        [Test]
        public void FlipRows_IsAnInvolution()
        {
            var p = Pattern(7, 5);
            var q = Copy(p);
            VisualDiff.FlipRows(q, 7, 5);
            Assert.AreEqual(p[0], q[4 * 7]);
            VisualDiff.FlipRows(q, 7, 5);
            CollectionAssert.AreEqual(p, q);
        }

        // ─── Renderings / result shape ───────────────────────────────────

        [Test]
        public void Overlay_PaintsMismatchesRed_AndHeatmapIsBlackWhereIdentical()
        {
            const int W = 30, H = 20;
            var a = Solid(W, H, 90, 90, 90);
            var b = Copy(a);
            Fill(b, W, new PixelRect(12, 8, 4, 4), new Color32(255, 255, 0, 255));
            var r = VisualDiff.Compare(a, b, W, H, new DiffOptions { Threshold = 0 });

            var overlay = VisualDiff.RenderOverlay(a, r, drawBoxes: false);
            Assert.AreEqual(W * H, overlay.Length);
            var hit = overlay[9 * W + 13];
            Assert.Greater(hit.r, 200);
            Assert.Less(hit.g, 60);
            var miss = overlay[0];
            Assert.AreEqual(miss.r, miss.g, "unchanged pixels are gray");

            var heat = VisualDiff.RenderHeatmap(r);
            Assert.AreEqual(new Color32(0, 0, 0, 255), heat[0]);
            Assert.AreNotEqual(new Color32(0, 0, 0, 255), heat[9 * W + 13]);
        }

        [Test]
        public void MetricsToDict_HasStableKeys()
        {
            var a = Solid(4, 4, 0, 0, 0);
            var b = Copy(a);
            b[5] = new Color32(255, 0, 0, 255);
            var d = VisualDiff.MetricsToDict(VisualDiff.Compare(a, b, 4, 4, new DiffOptions { Threshold = 0 }));
            foreach (var key in new[] { "identical", "mismatchedPixels", "mismatchPercent", "comparedPixels", "maxDelta", "meanDelta", "psnr", "ssim", "threshold", "boxes", "changedBounds" })
                Assert.IsTrue(d.ContainsKey(key), key);
            Assert.AreEqual(1L, d["mismatchedPixels"]);
            Assert.AreEqual(false, d["identical"]);
            // No NaN/Infinity can reach the JSON encoder.
            Assert.IsFalse(double.IsInfinity((double)d["psnr"]) || double.IsNaN((double)d["psnr"]));
        }

        [Test]
        public void PixelRect_GapAndUnion()
        {
            var a = new PixelRect(0, 0, 10, 10);
            var b = new PixelRect(15, 0, 5, 5);
            Assert.AreEqual(5, PixelRect.Gap(a, b));
            Assert.AreEqual(0, PixelRect.Gap(a, new PixelRect(5, 5, 10, 10)), "overlap");
            Assert.AreEqual(new PixelRect(0, 0, 20, 10).ToString(), PixelRect.Union(a, b).ToString());
            Assert.IsTrue(new PixelRect(-5, -5, 3, 3).Clip(10, 10).IsEmpty);
        }

        // ─── Baseline names (pure part of VisualBaselineStore) ───────────

        [TestCase("main_menu", true)]
        [TestCase("ui/main-menu.v2", true)]
        [TestCase("a/b/c", true)]
        [TestCase("", false)]
        [TestCase("../escape", false)]
        [TestCase("a/../b", false)]
        [TestCase("/rooted", false)]
        [TestCase("trailing/", false)]
        [TestCase("a//b", false)]
        [TestCase("C:/abs", false)]
        [TestCase("has space", false)]
        [TestCase("hero.actual", false)]
        [TestCase("hero.diff", false)]
        [TestCase(".hidden", false)]
        [TestCase("dot.", false)]
        public void BaselineNames_AreValidated(string name, bool ok)
        {
            Assert.AreEqual(ok, VisualBaselineStore.IsValidName(name, out var error), error);
        }

        [Test]
        public void EnvironmentComparison_ReportsDrift()
        {
            var saved = new Dictionary<string, object> { { "renderPipeline", "URP" }, { "qualityLevel", "High" }, { "unityVersion", "6000.6.4f1" } };
            var now = new Dictionary<string, object> { { "renderPipeline", "Built-in" }, { "qualityLevel", "High" }, { "unityVersion", "6000.6.4f1" } };
            var w = VisualCapture.CompareEnvironment(saved, now);
            Assert.AreEqual(1, w.Count);
            StringAssert.Contains("renderPipeline", w[0].ToString());
            Assert.AreEqual(0, VisualCapture.CompareEnvironment(saved, saved).Count);
        }
    }
}

#endif
