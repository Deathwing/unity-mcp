// ScreenCoordsTests — screen / image / viewport conversions and the UI
// Toolkit panel mapping used by simulate_input and ui_interact.

#if UNITY_EDITOR

using System.Collections.Generic;

using NUnit.Framework;

using UnityEngine;

namespace UnityMCP.Tests
{
    public class ScreenCoordsTests
    {
        private const float W = 1920, H = 1080;

        private static void AreEqual(Vector2 expected, Vector2 actual, string message = null)
        {
            Assert.AreEqual(expected.x, actual.x, 1e-3, message + " x");
            Assert.AreEqual(expected.y, actual.y, 1e-3, message + " y");
        }

        [Test]
        public void Image_FlipsY()
        {
            AreEqual(new Vector2(100, 1080 - 50), ScreenCoords.ToScreen(new Vector2(100, 50), CoordSpace.Image, W, H));
            AreEqual(new Vector2(100, 50), ScreenCoords.FromScreen(new Vector2(100, 1030), CoordSpace.Image, W, H));
        }

        [Test]
        public void Viewport_ScalesBySize()
        {
            AreEqual(new Vector2(960, 270), ScreenCoords.ToScreen(new Vector2(0.5f, 0.25f), CoordSpace.Viewport, W, H));
            AreEqual(new Vector2(0.5f, 0.25f), ScreenCoords.FromScreen(new Vector2(960, 270), CoordSpace.Viewport, W, H));
        }

        [Test]
        public void Screen_IsIdentity()
        {
            AreEqual(new Vector2(12, 34), ScreenCoords.ToScreen(new Vector2(12, 34), CoordSpace.Screen, W, H));
        }

        [TestCase("Screen")]
        [TestCase("Image")]
        [TestCase("Viewport")]
        public void RoundTrip(string spaceName)
        {
            var space = (CoordSpace)System.Enum.Parse(typeof(CoordSpace), spaceName);
            var p = new Vector2(123.5f, 777.25f);
            AreEqual(p, ScreenCoords.ToScreen(ScreenCoords.FromScreen(p, space, W, H), space, W, H));
        }

        [TestCase("screen", "Screen")]
        [TestCase("IMAGE", "Image")]
        [TestCase("viewport", "Viewport")]
        [TestCase("normalized", "Viewport")]
        [TestCase(null, "Screen")]
        public void ParseSpace(string given, string expected)
        {
            Assert.IsTrue(ScreenCoords.TryParseSpace(given, out var s, out var error), error);
            Assert.AreEqual(expected, s.ToString());
        }

        [Test]
        public void ParseSpace_TypoSuggests()
        {
            Assert.IsFalse(ScreenCoords.TryParseSpace("imgae", out _, out var error));
            StringAssert.Contains("did you mean 'image'", error);
        }

        [Test]
        public void ScreenRectToImageRect_FlipsAroundHeight()
        {
            // A 200x100 rect whose bottom edge is 30 px above the screen bottom.
            var img = ScreenCoords.ScreenRectToImageRect(new Rect(10, 30, 200, 100), H);
            Assert.AreEqual(10, img.x);
            Assert.AreEqual(H - 130, img.y);
            Assert.AreEqual(200, img.width);
            Assert.AreEqual(100, img.height);
        }

        [Test]
        public void BoundsOf_Points()
        {
            var r = ScreenCoords.BoundsOf(new[] { new Vector2(5, 9), new Vector2(-3, 20), new Vector2(7, 1) });
            Assert.AreEqual(-3, r.xMin);
            Assert.AreEqual(1, r.yMin);
            Assert.AreEqual(7, r.xMax);
            Assert.AreEqual(20, r.yMax);
            Assert.AreEqual(Rect.zero, ScreenCoords.BoundsOf(new Vector2[0]));
        }

        [Test]
        public void Visibility()
        {
            Assert.IsTrue(ScreenCoords.Intersects(new Rect(-10, -10, 20, 20), W, H), "partly on screen");
            Assert.IsFalse(ScreenCoords.Intersects(new Rect(-30, 0, 20, 20), W, H), "left of the screen");
            Assert.IsFalse(ScreenCoords.Intersects(new Rect(0, H, 20, 20), W, H), "above the screen");
            Assert.IsFalse(ScreenCoords.Intersects(new Rect(5, 5, 0, 10), W, H), "zero width");
            Assert.IsTrue(ScreenCoords.FullyInside(new Rect(0, 0, W, H), W, H));
            Assert.IsFalse(ScreenCoords.FullyInside(new Rect(1, 0, W, H), W, H));
        }

        [Test]
        public void ClipToScreen()
        {
            var c = ScreenCoords.ClipToScreen(new Rect(-50, 1000, 100, 200), W, H);
            Assert.AreEqual(0, c.xMin);
            Assert.AreEqual(1000, c.yMin);
            Assert.AreEqual(50, c.xMax);
            Assert.AreEqual(H, c.yMax);
        }

        [Test]
        public void DescribeRect_HasBothSpacesAndCenters()
        {
            var d = ScreenCoords.DescribeRect(new Rect(100, 200, 50, 40), W, H);
            var img = (Dictionary<string, object>)d["imageRect"];
            Assert.AreEqual(100.0, img["x"]);
            Assert.AreEqual((double)(H - 240), img["y"]);
            var center = (Dictionary<string, object>)d["center"];
            Assert.AreEqual(125.0, center["x"]);
            Assert.AreEqual(220.0, center["y"]);
            var imageCenter = (Dictionary<string, object>)d["imageCenter"];
            Assert.AreEqual((double)(H - 220), imageCenter["y"]);
            Assert.AreEqual(true, d["visibleOnScreen"]);
            Assert.AreEqual(true, d["fullyOnScreen"]);
            Assert.IsFalse(d.ContainsKey("visibleImageRect"));
        }

        [Test]
        public void DescribeRect_PartlyOffScreen_ReportsVisiblePart()
        {
            var d = ScreenCoords.DescribeRect(new Rect(-20, 10, 40, 10), W, H);
            Assert.AreEqual(true, d["visibleOnScreen"]);
            Assert.AreEqual(false, d["fullyOnScreen"]);
            var vis = (Dictionary<string, object>)d["visibleImageRect"];
            Assert.AreEqual(0.0, vis["x"]);
            Assert.AreEqual(20.0, vis["width"]);
        }

        [Test]
        public void DescribePoint()
        {
            var d = ScreenCoords.DescribePoint(new Vector2(960, 1080), W, H);
            Assert.AreEqual(0.0, ((Dictionary<string, object>)d["image"])["y"]);
            Assert.AreEqual(1.0, ((Dictionary<string, object>)d["viewport"])["y"]);
            Assert.AreEqual(true, d["onScreen"]);
            Assert.AreEqual(false, ScreenCoords.DescribePoint(new Vector2(-1, 5), W, H)["onScreen"]);
        }

        // ─── PanelMapping (UI Toolkit) ─────────────────────────────────

        [Test]
        public void PanelMapping_ScaleAndOffset()
        {
            // A panel at half scale (reference 960x540 on a 1920x1080 screen).
            var m = ScreenCoords.PanelMapping.FromSamples(Vector2.zero, Vector2.zero, new Vector2(W, H), new Vector2(960, 540));
            AreEqual(new Vector2(0.5f, 0.5f), m.Scale);
            AreEqual(new Vector2(480, 270), m.ImageToPanel(new Vector2(960, 540)));
            AreEqual(new Vector2(960, 540), m.PanelToImage(new Vector2(480, 270)));
        }

        [Test]
        public void PanelMapping_PanelRectToScreenRect()
        {
            var m = ScreenCoords.PanelMapping.FromSamples(Vector2.zero, Vector2.zero, new Vector2(W, H), new Vector2(960, 540));
            // Panel rect at (10,20) 100x50 (y down) → image (20,40) 200x100 → screen y = 1080-140.
            var r = m.PanelRectToScreenRect(new Rect(10, 20, 100, 50), H);
            Assert.AreEqual(20, r.x, 1e-3);
            Assert.AreEqual(H - 140, r.y, 1e-3);
            Assert.AreEqual(200, r.width, 1e-3);
            Assert.AreEqual(100, r.height, 1e-3);
        }

        [Test]
        public void PanelMapping_Offset()
        {
            // Letterboxed panel: image x 160 is panel x 0.
            var m = ScreenCoords.PanelMapping.FromSamples(new Vector2(0, 0), new Vector2(-160, 0), new Vector2(W, H), new Vector2(W - 160, H));
            AreEqual(new Vector2(0, 100), m.ImageToPanel(new Vector2(160, 100)));
            AreEqual(new Vector2(160, 100), m.PanelToImage(new Vector2(0, 100)));
        }
    }
}

#endif
