// RecordingTests — the pure parts of `record` (sampling, layout, font,
// scheduler, lifecycle, options, paths, manifest, ffmpeg command) plus one
// synchronous edit-mode camera pipeline run (render → async readback →
// worker encode → manifest + contact sheet) when a graphics device exists.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP.Tests
{
    public class RecordingTests
    {
        [Test]
        public void BackgroundRateNote_OnlyForABackgroundEditorAskedForMoreThanItsUpdateRate()
        {
            Assert.That(RecordTools.BackgroundRateNote(30, false), Does.Contain("about 10 frames a second").And.Contain("30 fps").And.Contain("skippedSlots"));
            Assert.IsNull(RecordTools.BackgroundRateNote(30, true));
            Assert.IsNull(RecordTools.BackgroundRateNote(10, false));
        }

        // ─── Recording analysis ──────────────────────────────────────────

        [Test]
        public void Motion_UsesAllRgbChannelsAndRejectsMismatchedHeaders()
        {
            var black = new[] { new Color32(0, 0, 0, 1), new Color32(0, 0, 0, 0) };
            var red = new[] { new Color32(255, 0, 0, 255), new Color32(0, 0, 0, 255) };
            Assert.AreEqual(42.5, new RecordingMotion.ChangeGrid(2, 1).Measure(black, red, null, 1, A()));
            var m = new RecordingManifest { Width = 8, Height = 4 };
            var png = RecordingArtifacts.EncodePng(new PixelCanvas(8, 4, new Color32(1, 2, 3, 255)));
            Assert.IsTrue(RecordingMotion.MatchesHeader(png, m));
            png[16] = 127;
            Assert.IsFalse(RecordingMotion.MatchesHeader(png, m));
            m.FrameFormat = "jpg";
            var jpeg = ImageConversion.EncodeArrayToJPG(new byte[8 * 4 * 4],
                UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, 8, 4, 0, 85);
            Assert.IsTrue(RecordingMotion.MatchesHeader(jpeg, m));
            Assert.IsFalse(RecordingMotion.MatchesHeader(jpeg.Take(17).ToArray(), m));
            m.Width = 4;
            Assert.IsFalse(RecordingMotion.MatchesHeader(jpeg, m));
        }

        [Test]
        public void Motion_LocalReturnAgainstMovingBackgroundUsesTopLeftPixels()
        {
            const int w = 33, h = 19;
            var grid = new RecordingMotion.ChangeGrid(w, h);
            var first = new Color32[w * h];
            var middle = new Color32[w * h];
            var last = new Color32[w * h];
            middle[(h - 1) * w + 1] = new Color32(255, 255, 255, 255); // top-left cell
            middle[w - 1] = new Color32(1, 0, 0, 255); // bottom-right cell keeps changing
            last[w - 1] = new Color32(2, 0, 0, 255);
            var pair = A();
            Assert.AreEqual(766.0 / (3 * w * h), grid.Measure(middle, last, first, 9, pair), 1e-10);
            Assert.IsFalse(grid.MatchesTwoBack);
            Assert.AreEqual(2, pair["changedPixels"]);
            var bounds = (Dictionary<string, object>)pair["bounds"];
            Assert.AreEqual(1, bounds["x"]);
            Assert.AreEqual(0, bounds["y"]);
            Assert.AreEqual(w - 1, bounds["width"]);
            Assert.AreEqual(h, bounds["height"]);
            var hotspot = (Dictionary<string, object>)pair["strongestCell"];
            Assert.AreEqual(63.75, hotspot["meanAbsRgb"]);
            grid.Measure(middle, last, first, 11, A());
            grid.Measure(last, last, last, 12, A()); // unchanged cells must not count
            var report = grid.Report();
            Assert.AreEqual(1, report["alternatingCellCount"]);
            var cell = ((List<Dictionary<string, object>>)report["topAlternatingCells"]).Single();
            Assert.AreEqual(0, cell["x"]);
            Assert.AreEqual(0, cell["y"]);
            Assert.AreEqual(2, cell["count"]);
            Assert.AreEqual(9, cell["firstReturn"]);
            Assert.AreEqual(11, cell["lastReturn"]);
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Motion_ScoresFlashAndStaticFramesWithoutCrossingGaps()
        {
            var id = RecordingPaths.NewId(DateTime.UtcNow);
            var dir = Path.Combine(StatusFileStore.Directory, id);
            var m = new RecordingManifest { Id = id, Dir = dir, State = RecordingStates.Completed, Width = 8, Height = 8 };
            Directory.CreateDirectory(dir);
            try
            {
                foreach (var i in new[] { 0, 1, 2, 3, 4, 5, 7 })
                {
                    var file = RecordingPaths.FrameFileName(i, "png");
                    m.Frames.Add(new RecordedFrame { Index = i, File = file, T = i * 0.25 });
                    if (i == 4) continue;
                    var c = (byte)(i == 2 ? 255 : 0);
                    File.WriteAllBytes(Path.Combine(dir, file), RecordingArtifacts.EncodePng(new PixelCanvas(8, 8, new Color32(c, c, c, 255))));
                }
                RecordingIndex.Write(m);
                RecordingIndex.SaveManifest(m);
                var args = A("action", "analyze", "recordingId", id, "includeInlineImage", true);
                var task = (System.Threading.Tasks.Task<object>)RecordTools.Record(args);
                while (!task.IsCompleted) yield return null;
                var report = (Dictionary<string, object>)task.Result;
                Assert.AreEqual(3, report["comparedPairs"]);
                Assert.AreEqual(170.0, report["meanAbsRgb"]);
                Assert.AreEqual(false, report["completeRange"]);
                CollectionAssert.AreEqual(new[] { 4 }, (List<int>)report["unreadable"]);
                CollectionAssert.AreEqual(new[] { 7 }, (List<int>)report["indexGapsBefore"]);
                CollectionAssert.AreEqual(new[] { 3 }, (List<int>)report["returnsToTwoBack"]);
                var spatial = (Dictionary<string, object>)report["spatial"];
                Assert.AreEqual(2, spatial["comparedTriples"]);
                Assert.AreEqual(64, spatial["alternatingCellCount"]);
                Assert.AreEqual(8, ((List<Dictionary<string, object>>)spatial["topAlternatingCells"]).Count);
                var peak = ((List<Dictionary<string, object>>)report["peaks"])[0];
                Assert.AreEqual(0.5, peak["toSec"]);
                Assert.AreEqual(255.0, peak["meanAbsRgb"]);
                Assert.IsTrue(report.ContainsKey("image"));

                args["framesLimit"] = 2;
                task = RecordingMotion.Analyze(args);
                while (!task.IsCompleted) yield return null;
                report = (Dictionary<string, object>)task.Result;
                Assert.AreEqual(0.0, report["meanAbsRgb"]);
                Assert.AreEqual(0, ((Dictionary<string, object>)report["spatial"])["alternatingCellCount"]);
                Assert.IsFalse(report.ContainsKey("image"));
                Assert.AreEqual(1, report["nextFramesOffset"]);
                Assert.AreEqual(1, ((List<Dictionary<string, object>>)report["identicalRuns"]).Single()["to"]);

                foreach (var limit in new object[] { 0, 1, 2.5, 49, double.NaN, "bad" })
                {
                    args["framesLimit"] = limit;
                    var invalid = RecordingMotion.Analyze(args);
                    Assert.IsTrue(invalid.IsCompleted);
                    Assert.IsTrue(((Dictionary<string, object>)invalid.Result).ContainsKey("error"));
                }
                args["framesLimit"] = 2;
                m.Frames[0].File = "../frame_000000.png";
                RecordingIndex.SaveManifest(m);
                Assert.AreEqual("RECORDING_UNREADABLE", ((Dictionary<string, object>)RecordingMotion.Analyze(args).Result)["code"]);
                m.Frames[0].File = RecordingPaths.FrameFileName(0, "png");
                m.Width = 50000;
                RecordingIndex.SaveManifest(m);
                Assert.AreEqual("RECORDING_UNREADABLE", ((Dictionary<string, object>)RecordingMotion.Analyze(args).Result)["code"]);
            }
            finally
            {
                RecordingIndex.Delete(id);
                Directory.Delete(dir, true);
            }
        }

        [Test]
        public void Sample_AllFramesWhenTheyFit()
        {
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 4 }, ContactSheetPlanner.SampleFrames(5, null, 24));
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, ContactSheetPlanner.SampleFrames(3, new[] { 1 }, 3));
            Assert.IsEmpty(ContactSheetPlanner.SampleFrames(0, new[] { 0 }, 10));
        }

        [Test]
        public void Sample_EvenSpacingIncludesFirstAndLast()
        {
            var s = ContactSheetPlanner.SampleFrames(101, null, 5);
            CollectionAssert.AreEqual(new[] { 0, 25, 50, 75, 100 }, s);

            var big = ContactSheetPlanner.SampleFrames(300, null, 24);
            Assert.AreEqual(24, big.Count);
            Assert.AreEqual(0, big.First());
            Assert.AreEqual(299, big.Last());
            var gaps = big.Zip(big.Skip(1), (a, b) => b - a).ToList();
            Assert.LessOrEqual(gaps.Max() - gaps.Min(), 1, "even spacing (±1 from rounding)");
        }

        [Test]
        public void Sample_AlwaysIncludesMarkedFrames()
        {
            var marks = new[] { 3, 77, 78, 141 };
            var s = ContactSheetPlanner.SampleFrames(200, marks, 10);
            Assert.AreEqual(10, s.Count);
            foreach (var m in marks) CollectionAssert.Contains(s, m);
            CollectionAssert.AreEqual(s.OrderBy(x => x).Distinct().ToList(), s, "sorted and distinct");
            CollectionAssert.Contains(s, 0);
            CollectionAssert.Contains(s, 199);
        }

        [Test]
        public void Sample_MarkCollidingWithEvenSlotIsNotDuplicated()
        {
            // Even slots for 3 of 101 frames are 0, 50, 100 — a mark on 50 must not eat a tile.
            var s = ContactSheetPlanner.SampleFrames(101, new[] { 50 }, 4);
            Assert.AreEqual(4, s.Count);
            CollectionAssert.Contains(s, 50);
            Assert.AreEqual(4, s.Distinct().Count());
        }

        [Test]
        public void Sample_TooManyMarksAreThinnedEvenly()
        {
            var marks = Enumerable.Range(0, 50).Select(i => i * 2).ToArray(); // 0..98 even
            var s = ContactSheetPlanner.SampleFrames(100, marks, 6);
            Assert.AreEqual(6, s.Count);
            Assert.IsTrue(s.All(x => x % 2 == 0), "only marked frames when marks exceed the budget");
            Assert.AreEqual(0, s.First());
            Assert.AreEqual(98, s.Last());
        }

        [Test]
        public void Sample_IgnoresOutOfRangeMarks()
        {
            var s = ContactSheetPlanner.SampleFrames(50, new[] { -1, 60, 10 }, 5);
            Assert.AreEqual(5, s.Count);
            CollectionAssert.Contains(s, 10);
            Assert.IsTrue(s.All(x => x >= 0 && x < 50));
        }

        [Test]
        public void EvenIndices_EdgeCases()
        {
            CollectionAssert.AreEqual(new[] { 4 }, ContactSheetPlanner.EvenIndices(10, 1));
            CollectionAssert.AreEqual(new[] { 0, 9 }, ContactSheetPlanner.EvenIndices(10, 2));
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, ContactSheetPlanner.EvenIndices(3, 7));
            Assert.IsEmpty(ContactSheetPlanner.EvenIndices(0, 3));
        }

        // ─── Grid layout ─────────────────────────────────────────────────

        [Test]
        public void Layout_ExplicitColumns()
        {
            var l = ContactSheetPlanner.Layout(10, 960, 540, 4, 320);
            Assert.AreEqual(4, l.Columns);
            Assert.AreEqual(3, l.Rows);
            Assert.AreEqual(320, l.TileW);
            Assert.AreEqual(180, l.TileH);
            Assert.AreEqual(l.Gap + 4 * (320 + l.Gap), l.Width);
            Assert.AreEqual(l.HeaderH + l.Gap + 3 * (180 + l.LabelH + l.Gap), l.Height);
            Assert.AreEqual((l.Gap, l.HeaderH + l.Gap), l.TileOrigin(0));
            Assert.AreEqual((l.Gap + 1 * (320 + l.Gap), l.HeaderH + l.Gap + 1 * (180 + l.LabelH + l.Gap)), l.TileOrigin(5));
            // The last tile's label strip ends inside the sheet.
            var (_, y9) = l.TileOrigin(9);
            Assert.LessOrEqual(y9 + l.TileH + l.LabelH, l.Height);
        }

        [Test]
        public void Layout_ColumnsNeverExceedTileCount()
        {
            var l = ContactSheetPlanner.Layout(3, 960, 540, 8, 320);
            Assert.AreEqual(3, l.Columns);
            Assert.AreEqual(1, l.Rows);
        }

        [Test]
        public void Layout_AutoColumnsGiveLandscapeSheet()
        {
            var l = ContactSheetPlanner.Layout(24, 960, 540, 0, 320);
            Assert.GreaterOrEqual(l.Columns * l.Rows, 24);
            Assert.Less((l.Rows - 1) * l.Columns, 24, "no empty trailing row");
            Assert.Greater(l.Width, l.Height, "landscape");
            Assert.AreEqual(1, ContactSheetPlanner.AutoColumns(1, 320, 200));
            Assert.AreEqual(4, ContactSheetPlanner.AutoColumns(16, 320, 220), "16 tiles → 4x4 rather than 5,5,5,1");
            Assert.AreEqual(6, ContactSheetPlanner.AutoColumns(24, 320, 220), "24 tiles → 6x4");
            Assert.LessOrEqual(ContactSheetPlanner.AutoColumns(1000, 64, 400), RecordingOptions.MaxColumns);
        }

        [Test]
        public void Layout_ShrinksTilesToFitMaxSheet()
        {
            var l = ContactSheetPlanner.Layout(100, 1920, 1080, 16, 1024);
            Assert.LessOrEqual(l.Width, ContactSheetPlanner.MaxSheetDimension);
            Assert.LessOrEqual(l.Height, ContactSheetPlanner.MaxSheetDimension);
            Assert.Less(l.TileW, 1024);
            Assert.GreaterOrEqual(l.TileW, ContactSheetPlanner.MinTileWidth);
        }

        [Test]
        public void Layout_SmallTilesUseScaleOneText()
        {
            Assert.AreEqual(1, ContactSheetPlanner.Layout(4, 960, 540, 2, 160).TextScale);
            Assert.AreEqual(2, ContactSheetPlanner.Layout(4, 960, 540, 2, 320).TextScale);
        }

        // ─── Bitmap font / canvas ────────────────────────────────────────

        [Test]
        public void Font_DrawProducesPixels()
        {
            var bg = new Color32(0, 0, 0, 255);
            var canvas = new PixelCanvas(200, 40, bg);
            var set = BitmapFont.Draw(canvas, 2, 2, "#12 1.25S F345 > JUMP!", new Color32(255, 255, 255, 255), 2);
            Assert.Greater(set, 100);
            var lit = canvas.Pixels.Count(p => p.r == 255);
            Assert.AreEqual(set, lit, "every reported pixel is in the canvas");
            // Nothing drawn below the glyph box (7 rows * scale 2 + y 2).
            for (var y = 16; y < 40; y++)
                for (var x = 0; x < 200; x++)
                    Assert.AreEqual(0, canvas.Pixels[y * 200 + x].r, $"pixel ({x},{y}) should be background");
        }

        [Test]
        public void Font_CoversPrintableAscii()
        {
            for (var c = (char)32; c < 127; c++)
                Assert.IsTrue(BitmapFont.HasGlyph(c), $"glyph for '{c}' ({(int)c})");
            CollectionAssert.AreEqual(BitmapFont.Glyph('A'), BitmapFont.Glyph('a'), "lowercase renders as uppercase");
            CollectionAssert.AreEqual(BitmapFont.Glyph('?'), BitmapFont.Glyph('\u00e9'), "unknown → '?'");
            Assert.IsTrue(BitmapFont.Glyph(' ').All(b => b == 0));
            // Distinct digits (a typo in the table would make two identical).
            var digits = Enumerable.Range(0, 10).Select(d => string.Join(",", BitmapFont.Glyph((char)('0' + d)))).ToList();
            Assert.AreEqual(10, digits.Distinct().Count());
        }

        [Test]
        public void Font_MeasureAndFit()
        {
            Assert.AreEqual(0, BitmapFont.Measure("", 2));
            Assert.AreEqual((3 * 6 - 1) * 2, BitmapFont.Measure("ABC", 2));
            Assert.AreEqual("HELLO", BitmapFont.Fit("HELLO", 1000, 1));
            var fit = BitmapFont.Fit("A VERY LONG MARK LABEL THAT DOES NOT FIT", 60, 1);
            Assert.LessOrEqual(BitmapFont.Measure(fit, 1), 60);
            StringAssert.EndsWith("..", fit);
        }

        [Test]
        public void Canvas_DrawScaledKeepsOrientation()
        {
            // 2x2 source in Unity order (row 0 = bottom): bottom red, top green.
            var red = new Color32(255, 0, 0, 255);
            var green = new Color32(0, 255, 0, 255);
            var src = new[] { red, red, green, green };
            var canvas = new PixelCanvas(4, 4, new Color32(0, 0, 0, 255));
            canvas.DrawScaled(src, 2, 2, 0, 0, 4, 4);
            Assert.AreEqual(green, canvas.Pixels[0], "top-left of canvas = top of source");
            Assert.AreEqual(red, canvas.Pixels[15], "bottom-right of canvas = bottom of source");
            var bottomUp = canvas.ToBottomUp();
            Assert.AreEqual(red, bottomUp[0], "ToBottomUp row 0 = bottom");
        }

        [Test]
        public void Canvas_DownscaleAveragesBlocks()
        {
            var canvas = new PixelCanvas(4, 2, new Color32(0, 0, 0, 255));
            canvas.FillRect(0, 0, 2, 2, new Color32(200, 100, 0, 255));
            var small = canvas.Downscaled(2, 1);
            Assert.AreEqual(200, small.Pixels[0].r);
            Assert.AreEqual(0, small.Pixels[1].r);
        }

        [Test]
        public void Composer_DrawsTilesLabelsAndMarkBorders()
        {
            var m = FakeManifest(30, 64, 36);
            m.Marks.Add(new RecordingMark { Label = "jump", FrameIndex = 17, T = 1.7, GameFrame = 170 });
            var blue = new Color32(10, 40, 220, 255);
            var px = Enumerable.Repeat(blue, 64 * 36).ToArray();
            var canvas = ContactSheetComposer.Compose(m, new SheetOptions { MaxTiles = 6, TileWidth = 128 }, f => (px, 64, 36), out var layout, out var sampled);

            Assert.AreEqual(layout.Width, canvas.Width);
            Assert.AreEqual(layout.Height, canvas.Height);
            Assert.AreEqual(6, sampled.Count);
            CollectionAssert.Contains(sampled, 17);
            Assert.Greater(canvas.Pixels.Count(p => p.Equals(blue)), 6 * 128 * 72 / 2, "tiles carry the frame pixels");
            Assert.Greater(canvas.Pixels.Count(p => p.Equals(ContactSheetComposer.MarkBorder)), 0, "marked tile has a border");
            Assert.Greater(canvas.Pixels.Count(p => p.Equals(ContactSheetComposer.MarkText)), 0, "mark label drawn");
            Assert.Greater(canvas.Pixels.Count(p => p.Equals(ContactSheetComposer.Text)), 0, "time/frame labels drawn");
        }

        [Test]
        public void Composer_MissingFrameBecomesPlaceholder()
        {
            var m = FakeManifest(2, 32, 32);
            var canvas = ContactSheetComposer.Compose(m, new SheetOptions(), f => null, out _, out var sampled);
            Assert.AreEqual(2, sampled.Count);
            Assert.Greater(canvas.Pixels.Count(p => p.Equals(ContactSheetComposer.Missing)), 0);
        }

        // ─── Scheduler / lifecycle ───────────────────────────────────────

        [Test]
        public void Scheduler_SteadyFastGameCapturesAtRequestedRate()
        {
            var s = new CaptureScheduler(10, 1000, 600);
            var captures = 0;
            for (var frame = 0; frame <= 300; frame++) // 5 s at 60 fps
            {
                var d = s.Decide(frame / 60.0, captures, false);
                if (d.Kind == CaptureDecisionKind.Capture) captures++;
            }
            Assert.That(captures, Is.InRange(50, 51));
            Assert.AreEqual(0, s.SkippedSlots);
        }

        [Test]
        public void Scheduler_SlowGameCountsSkippedSlots()
        {
            var s = new CaptureScheduler(10, 1000, 600);
            var captures = 0;
            for (var frame = 0; frame <= 20; frame++) // 5 s at 4 fps
            {
                var d = s.Decide(frame / 4.0, captures, false);
                if (d.Kind == CaptureDecisionKind.Capture) captures++;
            }
            Assert.AreEqual(21, captures, "every rendered frame is taken");
            Assert.That(s.SkippedSlots, Is.InRange(27, 30), "the other slots of 50 are counted as skipped");
        }

        [Test]
        public void Scheduler_JitterJustBeforeSlotStillCaptures()
        {
            var s = new CaptureScheduler(10, 1000, 600);
            Assert.AreEqual(CaptureDecisionKind.Capture, s.Decide(0, 0, false).Kind);
            Assert.AreEqual(CaptureDecisionKind.Capture, s.Decide(0.099, 1, false).Kind, "1 ms early is within tolerance");
            Assert.AreEqual(CaptureDecisionKind.Idle, s.Decide(0.12, 2, false).Kind);
            Assert.AreEqual(CaptureDecisionKind.Capture, s.Decide(0.2, 2, false).Kind);
            Assert.AreEqual(0, s.SkippedSlots);
        }

        [Test]
        public void Scheduler_ForcedCaptureOutsideSlot()
        {
            var s = new CaptureScheduler(1, 1000, 600);
            s.Decide(0, 0, false);
            var d = s.Decide(0.3, 1, true);
            Assert.AreEqual(CaptureDecisionKind.Capture, d.Kind);
            Assert.IsTrue(d.Forced);
            Assert.AreEqual(CaptureDecisionKind.Idle, s.Decide(0.4, 2, false).Kind, "forced capture does not move the slot grid");
            Assert.AreEqual(CaptureDecisionKind.Capture, s.Decide(1.0, 2, false).Kind);
        }

        [Test]
        public void Scheduler_Limits()
        {
            var byFrames = new CaptureScheduler(10, 3, 600);
            var d = byFrames.Decide(5, 3, false);
            Assert.AreEqual(CaptureDecisionKind.Stop, d.Kind);
            Assert.AreEqual(RecordingStopReasons.MaxFrames, d.StopReason);

            var bySeconds = new CaptureScheduler(10, 300, 2);
            Assert.AreEqual(CaptureDecisionKind.Capture, bySeconds.Decide(1.99, 0, false).Kind);
            d = bySeconds.Decide(2.0, 1, true);
            Assert.AreEqual(CaptureDecisionKind.Stop, d.Kind, "limits win over forced captures");
            Assert.AreEqual(RecordingStopReasons.MaxSeconds, d.StopReason);
        }

        [Test]
        public void Lifecycle_Transitions()
        {
            Assert.IsTrue(RecordingStates.CanTransition(RecordingStates.Recording, RecordingStates.Finalizing));
            Assert.IsTrue(RecordingStates.CanTransition(RecordingStates.Finalizing, RecordingStates.Completed));
            Assert.IsTrue(RecordingStates.CanTransition(RecordingStates.Recording, RecordingStates.Failed));
            Assert.IsTrue(RecordingStates.CanTransition(RecordingStates.Finalizing, RecordingStates.Failed));
            Assert.IsFalse(RecordingStates.CanTransition(RecordingStates.Recording, RecordingStates.Completed), "must finalize first");
            Assert.IsFalse(RecordingStates.CanTransition(RecordingStates.Completed, RecordingStates.Finalizing));
            Assert.IsFalse(RecordingStates.CanTransition(RecordingStates.Failed, RecordingStates.Recording));
            Assert.IsFalse(RecordingStates.CanTransition(RecordingStates.Finalizing, RecordingStates.Finalizing), "stop is not re-entrant");
            Assert.IsTrue(RecordingStates.IsActive(RecordingStates.Finalizing));
            Assert.IsFalse(RecordingStates.IsActive(RecordingStates.Completed));
        }

        // ─── Options ─────────────────────────────────────────────────────

        private static Dictionary<string, object> A(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        [Test]
        public void Options_Defaults()
        {
            Assert.IsTrue(RecordingOptions.TryParse(A(), true, out var o, out var e), e?["error"]?.ToString());
            Assert.AreEqual("screen", o.Source, "screen by default in play mode");
            Assert.AreEqual(10, o.Fps);
            Assert.AreEqual(300, o.MaxFrames);
            Assert.AreEqual(600, o.MaxSeconds);
            Assert.AreEqual(960, o.MaxResolution);
            Assert.AreEqual("png", o.Extension);
            Assert.AreEqual(24, o.Sheet.MaxTiles);

            Assert.IsTrue(RecordingOptions.TryParse(A(), false, out o, out _));
            Assert.AreEqual("camera", o.Source, "camera by default in edit mode");
        }

        [Test]
        public void Options_ScreenNeedsPlayMode()
        {
            Assert.IsFalse(RecordingOptions.TryParse(A("source", "screen"), false, out _, out var e));
            Assert.AreEqual(ToolErrorCodes.NotSupported, e["code"]);
            Assert.IsFalse(RecordingOptions.TryParse(A("includeUI", true), false, out _, out e), "includeUI implies screen");
            Assert.AreEqual(ToolErrorCodes.NotSupported, e["code"]);
        }

        [TestCase("fps", 0.0)]
        [TestCase("fps", 120.0)]
        [TestCase("maxFrames", 0.0)]
        [TestCase("maxFrames", 20000.0)]
        [TestCase("maxSeconds", -1.0)]
        [TestCase("quality", 101.0)]
        [TestCase("tileWidth", 8.0)]
        [TestCase("maxTiles", 0.0)]
        [TestCase("columns", 40.0)]
        public void Options_OutOfRangeIsInvalidArgs(string key, double value)
        {
            Assert.IsFalse(RecordingOptions.TryParse(A(key, value), true, out _, out var e));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, e["code"]);
            StringAssert.Contains(key, e["error"].ToString());
        }

        [Test]
        public void Options_Normalization()
        {
            Assert.IsTrue(RecordingOptions.TryParse(A("source", "camera", "format", "JPEG", "maxResolution", 0L, "fps", "2.5", "width", 640L, "height", 360L), false, out var o, out var e), e?["error"]?.ToString());
            Assert.AreEqual("jpg", o.Format);
            Assert.AreEqual(4096, o.MaxResolution, "0 = native up to 4096");
            Assert.AreEqual(2.5, o.Fps);
            Assert.AreEqual(640, o.Width);

            Assert.IsFalse(RecordingOptions.TryParse(A("source", "screen", "width", 640L), true, out _, out e), "width/height are camera-only");
            Assert.IsFalse(RecordingOptions.TryParse(A("format", "bmp"), true, out _, out e));
            Assert.IsFalse(RecordingOptions.TryParse(A("source", "camera", "includeUI", true), true, out _, out e), "camera cannot include UI");
            Assert.IsFalse(RecordingOptions.TryParse(A("fps", "fast"), true, out _, out e));
        }

        // ─── Paths ───────────────────────────────────────────────────────

        private string _tmp;

        [SetUp]
        public void SetUp()
        {
            _tmp = Path.Combine(Path.GetTempPath(), "umcp-rec-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_tmp);
        }

        [TearDown]
        public void TearDown()
        {
            try { if (Directory.Exists(_tmp)) Directory.Delete(_tmp, true); } catch { }
        }

        [Test]
        public void Paths_DefaultRelativeAbsolute()
        {
            var project = Path.Combine(_tmp, "Proj");
            Assert.IsTrue(RecordingPaths.TryResolveOutputDir(null, project, "rec-1", out var p, out var isDefault, out var err), err);
            Assert.IsTrue(isDefault);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(project, "Temp", "unity-mcp", "recordings", "rec-1")), p);

            Assert.IsTrue(RecordingPaths.TryResolveOutputDir("Captures/run1", project, "rec-1", out p, out isDefault, out err), err);
            Assert.IsFalse(isDefault);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(project, "Captures", "run1")), p);

            var abs = Path.Combine(_tmp, "abs");
            Assert.IsTrue(RecordingPaths.TryResolveOutputDir(abs, project, "rec-1", out p, out _, out err), err);
            Assert.AreEqual(Path.GetFullPath(abs), p);
        }

        [Test]
        public void Paths_RefusesDirWithAnotherRecordingOrAFile()
        {
            var used = Path.Combine(_tmp, "used");
            Directory.CreateDirectory(used);
            File.WriteAllText(Path.Combine(used, RecordingPaths.ManifestName), "{}");
            Assert.IsFalse(RecordingPaths.TryResolveOutputDir(used, _tmp, "rec-2", out _, out _, out var err));
            StringAssert.Contains("already holds a recording", err);

            var file = Path.Combine(_tmp, "file.txt");
            File.WriteAllText(file, "x");
            Assert.IsFalse(RecordingPaths.TryResolveOutputDir(file, _tmp, "rec-2", out _, out _, out err));
            Assert.IsFalse(RecordingPaths.TryResolveOutputDir("a\0b", _tmp, "rec-2", out _, out _, out err));
        }

        [Test]
        public void Paths_Helpers()
        {
            Assert.AreEqual("frame_000042.png", RecordingPaths.FrameFileName(42, "png"));
            Assert.AreEqual("frame_%06d.jpg", RecordingPaths.FramePattern("jpg"));
            var project = Path.Combine(_tmp, "P");
            Assert.IsTrue(RecordingPaths.IsUnderAssets(Path.Combine(project, "Assets", "Rec"), project));
            Assert.IsFalse(RecordingPaths.IsUnderAssets(Path.Combine(project, "AssetsX"), project));
            Assert.IsFalse(RecordingPaths.IsUnderAssets(Path.Combine(project, "Temp"), project));
            var root = RecordingPaths.DefaultRoot(project);
            Assert.IsTrue(RecordingPaths.IsStrictlyUnder(Path.Combine(root, "rec-1"), root));
            Assert.IsFalse(RecordingPaths.IsStrictlyUnder(root, root), "the root itself is not 'under'");
            Assert.IsFalse(RecordingPaths.IsStrictlyUnder(root + "x", root));
            StringAssert.StartsWith("rec-", RecordingPaths.NewId(DateTime.UtcNow));
            Assert.AreNotEqual(RecordingPaths.NewId(DateTime.UtcNow), RecordingPaths.NewId(DateTime.UtcNow));
        }

        // ─── Manifest / ffmpeg ───────────────────────────────────────────

        private static RecordingManifest FakeManifest(int frames, int w, int h)
        {
            var m = new RecordingManifest { Id = "rec-test", Dir = "/tmp/x", Source = "camera", Width = w, Height = h, Fps = 10, DurationSec = frames / 10.0, State = RecordingStates.Completed };
            for (var i = 0; i < frames; i++)
                m.Frames.Add(new RecordedFrame { Index = i, File = RecordingPaths.FrameFileName(i, "png"), T = i * 0.1, GameFrame = 100 + i * 6, UnscaledTime = 5 + i * 0.1, Realtime = 9 + i * 0.1 });
            return m;
        }

        [Test]
        public void Manifest_RoundTripsThroughJson()
        {
            var m = FakeManifest(5, 320, 180);
            m.StopReason = RecordingStopReasons.MaxFrames;
            m.Marks.Add(new RecordingMark { Label = "boom", FrameIndex = 3, T = 0.3, GameFrame = 118 });
            m.Marks.Add(new RecordingMark { Label = "pending", FrameIndex = -1, T = 0.45, GameFrame = 121 });
            m.Sheet = new SheetOptions { Columns = 3, MaxTiles = 9, TileWidth = 200 };
            m.ContactSheet = new Dictionary<string, object> { { "path", "/tmp/x/contact_sheet.png" } };

            var back = RecordingManifest.FromDict(MiniJSON.Deserialize(MiniJSON.Serialize(m.ToDict())) as Dictionary<string, object>);
            Assert.AreEqual(m.Id, back.Id);
            Assert.AreEqual(5, back.Frames.Count);
            Assert.AreEqual("frame_000004.png", back.Frames[4].File);
            Assert.AreEqual(124, back.Frames[4].GameFrame);
            Assert.AreEqual(0.4, back.Frames[4].T, 1e-6);
            Assert.AreEqual(2, back.Marks.Count);
            Assert.AreEqual(3, back.Marks[0].FrameIndex);
            Assert.AreEqual(-1, back.Marks[1].FrameIndex);
            Assert.AreEqual(RecordingStopReasons.MaxFrames, back.StopReason);
            Assert.AreEqual(9, back.Sheet.MaxTiles);
            Assert.AreEqual(200, back.Sheet.TileWidth);
            Assert.IsNotNull(back.ContactSheet);
            Assert.AreEqual(10.0, back.EffectiveFps, 1e-6);
        }

        [Test]
        public void Manifest_EffectiveFps()
        {
            Assert.AreEqual(0, FakeManifest(1, 2, 2).EffectiveFps);
            var m = FakeManifest(3, 2, 2);
            m.Frames[2].T = 1.0; // 3 frames over 1 s
            Assert.AreEqual(2.0, m.EffectiveFps, 1e-9);
        }

        [Test]
        public void Ffmpeg_ConcatListUsesRealDurations()
        {
            var m = FakeManifest(3, 2, 2);
            m.Frames[2].T = 0.5; // frame 1 lasted 0.4 s (skipped slots)
            var list = FfmpegCommand.BuildConcatList(m.Frames, 10);
            var lines = list.Split('\n').Where(l => l.Length > 0).ToList();
            Assert.AreEqual("ffconcat version 1.0", lines[0]);
            Assert.AreEqual("file 'frame_000000.png'", lines[1]);
            Assert.AreEqual("duration 0.1", lines[2]);
            Assert.AreEqual("duration 0.4", lines[4]);
            Assert.AreEqual("duration 0.1", lines[6], "last frame gets the nominal duration");
            Assert.AreEqual("file 'frame_000002.png'", lines.Last(), "last file repeated (concat demuxer quirk)");
        }

        [Test]
        public void Ffmpeg_Arguments()
        {
            var mp4 = FfmpegCommand.BuildArguments("mp4", "C:/r/frames.ffconcat", "C:/r/out.mp4", 10, 0);
            StringAssert.Contains("-f concat -safe 0 -i \"C:/r/frames.ffconcat\"", mp4);
            StringAssert.Contains("libx264", mp4);
            StringAssert.Contains("yuv420p", mp4);
            StringAssert.Contains("pad=ceil(iw/2)*2:ceil(ih/2)*2", mp4);
            StringAssert.EndsWith("\"C:/r/out.mp4\"", mp4);
            StringAssert.Contains("libvpx-vp9", FfmpegCommand.BuildArguments("webm", "c", "o.webm", 10, 0));
            var gif = FfmpegCommand.BuildArguments("gif", "c", "o.gif", 30, 480);
            StringAssert.Contains("palettegen", gif);
            StringAssert.Contains("fps=15", gif, "gif frame rate is capped at 15");
            StringAssert.Contains("min(480,iw)", gif);
            Assert.Throws<ArgumentException>(() => FfmpegCommand.BuildArguments("avi", "c", "o", 10, 0));
        }

        [Test]
        public void Ffmpeg_ParseListing()
        {
            var encoders = "Encoders:\n V..... = Video\n ------\n V....D h264_nvenc           NVIDIA NVENC H.264 encoder\n VF...D png                  PNG\n";
            var e = FfmpegCommand.ParseListing(encoders);
            Assert.IsTrue(e.Contains("h264_nvenc") && e.Contains("png"));
            Assert.IsFalse(e.Contains("Video"), "legend lines before the separator are skipped");
            var demux = "File formats:\n D. = Demuxing supported\n --\n D   image2           image2 sequence\n D   mov,mp4,m4a,3gp  QuickTime / MOV\n";
            var d = FfmpegCommand.ParseListing(demux);
            Assert.IsTrue(d.Contains("image2") && d.Contains("mp4") && d.Contains("mov"), "comma aliases are split");
        }

        [Test]
        public void Ffmpeg_PlanAdaptsToAStrippedBuild()
        {
            // An app-bundled build: no concat demuxer, no libx264, only hardware H.264, no format filter.
            var caps = new FfmpegCaps();
            caps.Demuxers.UnionWith(new[] { "image2", "mov", "mp4" });
            caps.Muxers.UnionWith(new[] { "mp4", "mov" });
            caps.Encoders.UnionWith(new[] { "h264_nvenc", "h264_amf", "png" });
            caps.Filters.UnionWith(new[] { "fps", "scale", "pad" });
            var plans = FfmpegCommand.Plan("mp4", caps, "c.ffconcat", "frame_%06d.png", "o.mp4", 10, 0, out var why);
            Assert.IsNull(why);
            CollectionAssert.AreEqual(new[] { "h264_nvenc", "h264_amf" }, plans.Select(p => p.Encoder).ToArray(), "only compiled-in encoders, best first");
            Assert.AreEqual("image2", plans[0].InputMode);
            StringAssert.Contains("-framerate 10 -start_number 0 -i \"frame_%06d.png\"", plans[0].Arguments);
            StringAssert.DoesNotContain("-f concat", plans[0].Arguments);
            StringAssert.Contains("-pix_fmt yuv420p", plans[0].Arguments, "no format filter → pixel format on the output");
            StringAssert.Contains("pad=ceil(iw/2)*2:ceil(ih/2)*2", plans[0].Arguments);

            Assert.AreEqual(0, FfmpegCommand.Plan("webm", caps, "c", "frame_%06d.png", "o.webm", 10, 0, out var webmWhy).Count);
            StringAssert.Contains("muxer", webmWhy);
            Assert.AreEqual(0, FfmpegCommand.Plan("gif", caps, "c", "frame_%06d.png", "o.gif", 10, 0, out var gifWhy).Count);
            StringAssert.Contains("gif", gifWhy);

            var full = FfmpegCommand.Plan("mp4", null, "c.ffconcat", "frame_%06d.png", "o.mp4", 10, 0, out _);
            Assert.AreEqual("libx264", full[0].Encoder, "unknown capabilities: assume a full build");
            Assert.AreEqual("concat", full[0].InputMode);
        }

        [Test]
        public void Ffmpeg_Find()
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine("C:\\tools\\ff", "ffmpeg.exe"), "D:\\x\\my-ffmpeg.exe" };
            Func<string, bool> exists = existing.Contains;
            Assert.AreEqual(Path.Combine("C:\\tools\\ff", "ffmpeg.exe"), FfmpegCommand.Find(null, null, "C:\\nope;C:\\tools\\ff", true, exists));
            Assert.AreEqual("D:\\x\\my-ffmpeg.exe", FfmpegCommand.Find("D:\\x\\my-ffmpeg", null, "C:\\tools\\ff", true, exists), "explicit path wins, .exe appended");
            Assert.AreEqual("D:\\x\\my-ffmpeg.exe", FfmpegCommand.Find(null, "\"D:\\x\\my-ffmpeg.exe\"", null, true, exists), "env override, quotes trimmed");
            Assert.IsNull(FfmpegCommand.Find(null, null, "C:\\nope", true, exists));
            Assert.IsNull(FfmpegCommand.Find(null, null, null, true, exists));
        }

        [Test]
        public void Ffmpeg_Resolve_ReportsSourceInPriorityOrder_AndWhatWasChecked()
        {
            var onPath = Path.Combine("C:\\tools\\ff", "ffmpeg.exe");
            var inUserPath = Path.Combine("C:\\Users\\me\\ffmpeg\\bin", "ffmpeg.exe");
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { onPath, "D:\\x\\my-ffmpeg.exe", "E:\\env\\ffmpeg.exe", inUserPath };
            Func<string, bool> exists = existing.Contains;

            var explicitWins = FfmpegCommand.Resolve("D:\\x\\my-ffmpeg", "E:\\env\\ffmpeg.exe", "C:\\tools\\ff", true, exists);
            Assert.AreEqual("D:\\x\\my-ffmpeg.exe", explicitWins.Path, ".exe appended on Windows");
            Assert.AreEqual("ffmpegPath", explicitWins.Source);
            Assert.AreEqual("start", FfmpegCommand.Resolve("D:\\x\\my-ffmpeg.exe", null, null, true, exists, explicitSource: "start").Source);

            var env = FfmpegCommand.Resolve(null, "E:\\env\\ffmpeg.exe", "C:\\tools\\ff", true, exists);
            Assert.AreEqual("UNITY_MCP_FFMPEG", env.Source);

            var missingExplicit = FfmpegCommand.Resolve("D:\\gone\\ffmpeg.exe", null, "C:\\nope;C:\\tools\\ff", true, exists);
            Assert.AreEqual(onPath, missingExplicit.Path, "a missing explicit path falls through");
            Assert.AreEqual("PATH", missingExplicit.Source);
            Assert.AreEqual("D:\\gone\\ffmpeg.exe", missingExplicit.ExplicitMissing);
            Assert.AreEqual(2, missingExplicit.Checked.Count, string.Join(" | ", missingExplicit.Checked));
            Assert.AreEqual("D:\\gone\\ffmpeg.exe", missingExplicit.ToDict()["explicitPathMissing"]);

            var userPath = FfmpegCommand.Resolve(null, null, "C:\\nope", true, exists, extraPathEnv: "C:\\Users\\me\\ffmpeg\\bin");
            Assert.AreEqual(inUserPath, userPath.Path, "found on the persisted user/machine PATH only");
            Assert.AreEqual("userPATH", userPath.Source);

            var none = FfmpegCommand.Resolve(null, null, "C:\\nope", true, exists);
            Assert.IsFalse(none.Found);
            Assert.AreEqual(false, none.ToDict()["found"]);
            CollectionAssert.IsNotEmpty((List<object>)none.ToDict()["checked"]);

            var probed = new List<string>();
            FfmpegCommand.Resolve(null, null, "\\\\server\\share;//server/x;C:\\nope", true, p => { probed.Add(p); return false; }, skipUnc: true);
            CollectionAssert.AreEqual(new[] { Path.Combine("C:\\nope", "ffmpeg.exe") }, probed, "network PATH entries are not touched at start");

            var unix = Path.Combine("/usr/bin", "ffmpeg");
            Assert.AreEqual(unix, FfmpegCommand.Resolve(null, null, "/opt/x:/usr/bin", false, p => p == unix).Path, "':' separated, no .exe elsewhere");
        }

        [Test]
        public void StartEncoderDict_IsFactsOnly()
        {
            var found = new FfmpegResolution { Path = "C:/ff/ffmpeg.exe", Source = "PATH" };
            var d = RecordTools.StartEncoderDict(found);
            Assert.AreEqual(true, d["found"]);
            Assert.AreEqual("PATH", d["source"]);
            var missing = RecordTools.StartEncoderDict(new FfmpegResolution { ExplicitMissing = "D:/nope.exe" });
            Assert.AreEqual(false, missing["found"]);
            Assert.AreEqual("D:/nope.exe", missing["explicitPathMissing"]);
            Assert.IsFalse(missing.ContainsKey("path"));
        }

        // ─── Integration with batch / wait_for / the tool surface ───────

        [Test]
        public void BatchPolicy_RecordOnlyReadsAreBatchable()
        {
            foreach (var a in new[] { "start", "mark", "stop", "delete", "encode", "encoders" })
                Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("record", a).Class, a);
            Assert.AreEqual(BatchClass.NotBatchable, BatchPolicy.Classify("unity_record", "start").Class, "unity_ prefix");
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("record", "status").Class);
            Assert.AreEqual(BatchClass.Ok, BatchPolicy.Classify("record", "list").Class);
        }

        [Test]
        public void WaitFor_OnMetStopRecordingParses()
        {
            var args = A("onMet", A("stopRecording", " rec-1 ", "pause", false));
            Assert.IsTrue(WaitTools.TryParseFollowUp(args, out var f, out var err), err);
            Assert.AreEqual("rec-1", f.StopRecording);
            Assert.IsFalse(f.IsEmpty);

            Assert.IsFalse(WaitTools.TryParseFollowUp(A("onMet", A("stopRecording", 5L)), out _, out err));
            StringAssert.Contains("stopRecording", err);
        }

        [Test]
        public void Tool_ErrorsAreStructured()
        {
            var r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "mark", "recordingId", "rec-does-not-exist"));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, r["code"]);

            r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "start", "source", "screen"));
            Assert.AreEqual(ToolErrorCodes.NotSupported, r["code"], "screen recording needs play mode");

            r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "delete", "recordingId", "rec-x"));
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, r["code"]);

            r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "encode"));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, r["code"]);

            r = (Dictionary<string, object>)ToolRegistry.Execute("record", A());
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, r["code"], "action is required");

            r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "list"));
            Assert.IsTrue(r.ContainsKey("recordings"));

            // encoders with an explicit path that does not exist: a report, not an error (it may still find ffmpeg elsewhere).
            var enc = ToolRegistry.Execute("record", A("action", "encoders", "ffmpegPath", "Z:/definitely/not/ffmpeg.exe"));
            if (enc is Dictionary<string, object> noFfmpeg)
            {
                Assert.IsFalse(noFfmpeg.ContainsKey("error"));
                Assert.AreEqual(false, ((Dictionary<string, object>)noFfmpeg["ffmpeg"])["found"]);
                Assert.AreEqual(false, ((Dictionary<string, object>)((Dictionary<string, object>)noFfmpeg["formats"])["mp4"])["usable"]);
                StringAssert.Contains("ffmpeg", (string)noFfmpeg["installHint"]);
            }
            else Assert.IsInstanceOf<System.Threading.Tasks.Task<object>>(enc, "ffmpeg found elsewhere: the probe runs asynchronously");
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("record", A("action", "encoders")), "read-only: safe to re-run after a reload");
            Assert.IsFalse(ToolRegistry.ResumesAfterReload("record", A("action", "encode")));
        }

        // ─── Edit-mode camera pipeline (needs a GPU) ─────────────────────

        [Test]
        public void EditModeCameraPipeline_WritesFramesManifestAndContactSheet()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("No graphics device (-nographics): camera rendering is unavailable.");

            var camGo = new GameObject("UnityMCP RecordingTests Camera");
            var cubeGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            RecordingSession session = null;
            try
            {
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.1f, 0.3f, 0.8f, 1f);
                camGo.transform.position = new Vector3(0, 0, -4);

                Assert.IsTrue(RecordingOptions.TryParse(A("source", "camera", "camera", camGo.name, "fps", 50.0, "maxFrames", 6L, "width", 160L, "height", 90L, "maxTiles", 4L, "tileWidth", 128L), false, out var options, out var perr), perr?["error"]?.ToString());
                var dir = Path.Combine(_tmp, "rec");
                session = new RecordingSession("rec-test-pipeline", dir, false, options, _tmp);
                var startError = session.Start();
                Assert.IsNull(startError, startError?["error"]?.ToString());

                // Drive the edit-mode hook by hand: ~25 ms per "editor update".
                var deadline = DateTime.UtcNow.AddSeconds(15);
                var mark = session.Mark("hello");
                Assert.IsFalse(ToolError.IsError(mark, out _));
                while (session.State == RecordingStates.Recording && DateTime.UtcNow < deadline)
                {
                    cubeGo.transform.Rotate(0, 15, 0);
                    session.Tick();
                    Thread.Sleep(25);
                }
                Assert.That(session.State, Is.EqualTo(RecordingStates.Finalizing).Or.EqualTo(RecordingStates.Completed), "maxFrames reached");
                session.FinalizeNow(RecordingStopReasons.Requested);

                var m = session.Manifest;
                Assert.AreEqual(RecordingStates.Completed, m.State, m.LastError);
                Assert.AreEqual(RecordingStopReasons.MaxFrames, m.StopReason);
                Assert.AreEqual(6, m.Frames.Count, m.LastError);
                Assert.AreEqual(160, m.Width);
                Assert.AreEqual(90, m.Height);
                Assert.AreEqual(0, m.Marks[0].FrameIndex, "the mark attaches to the next captured frame");
                foreach (var f in m.Frames)
                {
                    var path = Path.Combine(dir, f.File);
                    Assert.IsTrue(File.Exists(path), path);
                    var tex = new Texture2D(2, 2);
                    try
                    {
                        Assert.IsTrue(tex.LoadImage(File.ReadAllBytes(path)));
                        Assert.AreEqual(160, tex.width);
                        var c = tex.GetPixel(2, 2);
                        Assert.AreEqual(1f, c.a, 0.01f, "alpha forced opaque");
                        Assert.Greater(c.b, c.r, "background colour was rendered");
                    }
                    finally { UnityEngine.Object.DestroyImmediate(tex); }
                }
                Assert.IsTrue(File.Exists(Path.Combine(dir, RecordingPaths.ManifestName)));
                Assert.IsNotNull(m.ContactSheet, m.LastError);
                Assert.IsTrue(File.Exists(m.ContactSheet["path"].ToString()));
                Assert.AreEqual(4L, m.ContactSheet["tiles"]);
                var reloaded = RecordingIndex.LoadFromDir(dir);
                Assert.AreEqual(6, reloaded.Frames.Count);
                Assert.AreEqual(RecordingStates.Completed, reloaded.State);
            }
            finally
            {
                if (session != null)
                {
                    try { session.FinalizeNow(RecordingStopReasons.Requested); } catch { }
                    RecordingIndex.Delete(session.Id);
                }
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(cubeGo);
            }
        }
    }
}

#endif
