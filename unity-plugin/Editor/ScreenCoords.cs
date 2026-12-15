// ScreenCoords — the coordinate spaces shared by simulate_input and
// ui_interact, and pure conversions between them.
//
//   screen   — Unity screen pixels, origin BOTTOM-left (Input.mousePosition,
//              Mouse.current.position, Camera.WorldToScreenPoint, uGUI
//              PointerEventData.position). The default everywhere.
//   image    — pixels, origin TOP-left: the PNG camera_capture source:"screen"
//              returns, so a point read off a screenshot can be used as-is.
//   viewport — 0..1 fractions, origin bottom-left (Camera viewport space);
//              "normalized" is accepted as an alias.
//
// Every location these tools report carries both `screen` and `image` forms
// so an agent can aim with either and crop captures without converting.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEngine;

namespace UnityMCP
{
    internal enum CoordSpace { Screen, Image, Viewport }

    internal static class ScreenCoords
    {
        public static readonly string[] SpaceNames = { "screen", "image", "viewport" };

        public static bool TryParseSpace(string given, out CoordSpace space, out string error)
        {
            error = null;
            space = CoordSpace.Screen;
            if (string.IsNullOrEmpty(given)) return true;
            switch (given.Trim().ToLowerInvariant())
            {
                case "screen": case "pixels": case "unity": space = CoordSpace.Screen; return true;
                case "image": case "capture": case "topleft": space = CoordSpace.Image; return true;
                case "viewport": case "normalized": case "normalised": space = CoordSpace.Viewport; return true;
            }
            var s = StringSuggest.Closest(given, SpaceNames);
            error = $"Unknown coordinate space '{given}'. Use screen (pixels, origin bottom-left), image (pixels, origin top-left — matches camera_capture source:\"screen\") or viewport (0–1, origin bottom-left){(s != null ? $"; did you mean '{s}'?" : "")}.";
            return false;
        }

        /// <summary>Convert a point in <paramref name="space"/> to Unity screen pixels for a w×h screen.</summary>
        public static Vector2 ToScreen(Vector2 p, CoordSpace space, float w, float h)
        {
            switch (space)
            {
                case CoordSpace.Image: return new Vector2(p.x, h - p.y);
                case CoordSpace.Viewport: return new Vector2(p.x * w, p.y * h);
                default: return p;
            }
        }

        /// <summary>Convert Unity screen pixels to <paramref name="space"/>.</summary>
        public static Vector2 FromScreen(Vector2 p, CoordSpace space, float w, float h)
        {
            switch (space)
            {
                case CoordSpace.Image: return new Vector2(p.x, h - p.y);
                case CoordSpace.Viewport: return new Vector2(w > 0 ? p.x / w : 0f, h > 0 ? p.y / h : 0f);
                default: return p;
            }
        }

        /// <summary>A bottom-left-origin screen rect as the same rect in top-left image pixels.</summary>
        public static Rect ScreenRectToImageRect(Rect r, float screenHeight) =>
            new Rect(r.xMin, screenHeight - r.yMax, r.width, r.height);

        /// <summary>Axis-aligned bounds of screen points (z ignored); Rect.zero for none.</summary>
        public static Rect BoundsOf(IEnumerable<Vector2> points)
        {
            float xMin = float.MaxValue, yMin = float.MaxValue, xMax = float.MinValue, yMax = float.MinValue;
            var any = false;
            foreach (var p in points)
            {
                any = true;
                if (p.x < xMin) xMin = p.x;
                if (p.y < yMin) yMin = p.y;
                if (p.x > xMax) xMax = p.x;
                if (p.y > yMax) yMax = p.y;
            }
            return any ? Rect.MinMaxRect(xMin, yMin, xMax, yMax) : Rect.zero;
        }

        public static bool IsOnScreen(Vector2 p, float w, float h) => p.x >= 0 && p.y >= 0 && p.x <= w && p.y <= h;

        /// <summary>True when <paramref name="r"/> overlaps the w×h screen by a positive area.</summary>
        public static bool Intersects(Rect r, float w, float h) =>
            r.width > 0 && r.height > 0 && r.xMax > 0 && r.yMax > 0 && r.xMin < w && r.yMin < h;

        public static bool FullyInside(Rect r, float w, float h) =>
            r.xMin >= 0 && r.yMin >= 0 && r.xMax <= w && r.yMax <= h;

        /// <summary>The visible part of <paramref name="r"/> clipped to the screen (zero size when off-screen).</summary>
        public static Rect ClipToScreen(Rect r, float w, float h)
        {
            var xMin = Mathf.Max(0, r.xMin);
            var yMin = Mathf.Max(0, r.yMin);
            var xMax = Mathf.Min(w, r.xMax);
            var yMax = Mathf.Min(h, r.yMax);
            return xMax > xMin && yMax > yMin ? Rect.MinMaxRect(xMin, yMin, xMax, yMax) : new Rect(xMin, yMin, 0, 0);
        }

        // ─── Result shaping ─────────────────────────────────────────────

        public static Dictionary<string, object> Xy(Vector2 p) => new Dictionary<string, object>
        {
            { "x", Round(p.x) }, { "y", Round(p.y) }
        };

        public static Dictionary<string, object> RectDict(Rect r) => new Dictionary<string, object>
        {
            { "x", Round(r.xMin) }, { "y", Round(r.yMin) }, { "width", Round(r.width) }, { "height", Round(r.height) }
        };

        /// <summary>A screen point in every space: {screen, image, viewport, onScreen}.</summary>
        public static Dictionary<string, object> DescribePoint(Vector2 screen, float w, float h) => new Dictionary<string, object>
        {
            { "screen", Xy(screen) },
            { "image", Xy(FromScreen(screen, CoordSpace.Image, w, h)) },
            { "viewport", new Dictionary<string, object> { { "x", Round(w > 0 ? screen.x / w : 0, 4) }, { "y", Round(h > 0 ? screen.y / h : 0, 4) } } },
            { "onScreen", IsOnScreen(screen, w, h) }
        };

        /// <summary>
        /// A screen rect in both spaces plus centers and visibility:
        /// {screenRect, imageRect, center, imageCenter, visibleOnScreen, fullyOnScreen, visibleImageRect}.
        /// </summary>
        public static Dictionary<string, object> DescribeRect(Rect screenRect, float w, float h)
        {
            var center = screenRect.center;
            var visible = Intersects(screenRect, w, h);
            var d = new Dictionary<string, object>
            {
                { "screenRect", RectDict(screenRect) },
                { "imageRect", RectDict(ScreenRectToImageRect(screenRect, h)) },
                { "center", Xy(center) },
                { "imageCenter", Xy(FromScreen(center, CoordSpace.Image, w, h)) },
                { "visibleOnScreen", visible },
                { "fullyOnScreen", visible && FullyInside(screenRect, w, h) }
            };
            if (visible && !FullyInside(screenRect, w, h))
            {
                var clipped = ClipToScreen(screenRect, w, h);
                d["visibleImageRect"] = RectDict(ScreenRectToImageRect(clipped, h));
                d["visibleCenter"] = Xy(clipped.center);
            }
            return d;
        }

        public static double Round(double v, int digits = 1) => Math.Round(v, digits, MidpointRounding.AwayFromZero);

        // ─── UI Toolkit panel mapping ───────────────────────────────────

        /// <summary>
        /// Linear screen↔panel mapping derived from two samples of
        /// RuntimePanelUtils.ScreenToPanel (which takes TOP-left-origin pixels):
        /// panel = imagePoint * scale + offset. Exact for screen-space panels
        /// (constant scale, no rotation).
        /// </summary>
        internal struct PanelMapping
        {
            public Vector2 Scale;
            public Vector2 Offset;

            public static PanelMapping FromSamples(Vector2 imageA, Vector2 panelA, Vector2 imageB, Vector2 panelB)
            {
                var dx = imageB.x - imageA.x;
                var dy = imageB.y - imageA.y;
                var sx = Mathf.Approximately(dx, 0) ? 1f : (panelB.x - panelA.x) / dx;
                var sy = Mathf.Approximately(dy, 0) ? 1f : (panelB.y - panelA.y) / dy;
                return new PanelMapping
                {
                    Scale = new Vector2(sx, sy),
                    Offset = new Vector2(panelA.x - imageA.x * sx, panelA.y - imageA.y * sy)
                };
            }

            public Vector2 ImageToPanel(Vector2 image) => new Vector2(image.x * Scale.x + Offset.x, image.y * Scale.y + Offset.y);

            public Vector2 PanelToImage(Vector2 panel) => new Vector2(
                Mathf.Approximately(Scale.x, 0) ? panel.x : (panel.x - Offset.x) / Scale.x,
                Mathf.Approximately(Scale.y, 0) ? panel.y : (panel.y - Offset.y) / Scale.y);

            /// <summary>A panel-space rect (worldBound, y down) as a bottom-left-origin screen rect.</summary>
            public Rect PanelRectToScreenRect(Rect panelRect, float screenHeight)
            {
                var a = PanelToImage(new Vector2(panelRect.xMin, panelRect.yMin));
                var b = PanelToImage(new Vector2(panelRect.xMax, panelRect.yMax));
                var imageRect = Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
                return new Rect(imageRect.xMin, screenHeight - imageRect.yMax, imageRect.width, imageRect.height);
            }
        }
    }
}

#endif
