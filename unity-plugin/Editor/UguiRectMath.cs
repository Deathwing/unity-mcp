// UguiRectMath — RectTransform anchor presets and the math behind the
// inspector's anchor-preset box, kept pure for tests:
//
//   presets   "<vertical>-<horizontal>" with vertical top|middle|bottom|stretch
//             and horizontal left|center|right|stretch ("top-left",
//             "middle-center"/"center", "stretch" = full stretch,
//             "top-stretch", "stretch-left", …). A point anchor's pivot is the
//             anchor itself; a stretched axis pivots at 0.5.
//   keep      changing anchors/pivot without moving the rect (the inspector's
//             default): offsets are recomputed from the rect's corners in the
//             parent.
//   snap      the inspector's Alt+preset: point axes move onto the anchor
//             (anchoredPosition 0, size kept), stretched axes fill the parent
//             (offsets 0).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEngine;

namespace UnityMCP
{
    internal static class UguiRectMath
    {
        public static readonly string[] PresetNames =
        {
            "top-left", "top-center", "top-right", "top-stretch",
            "middle-left", "middle-center", "middle-right", "middle-stretch",
            "bottom-left", "bottom-center", "bottom-right", "bottom-stretch",
            "stretch-left", "stretch-center", "stretch-right", "stretch"
        };

        /// <summary>Canonical preset name ("center" → "middle-center", "fill"/"stretch-stretch" → "stretch", underscores/spaces → dashes), or null.</summary>
        public static string Normalize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var n = name.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
            switch (n)
            {
                case "center": case "middle": case "centre": return "middle-center";
                case "fill": case "full": case "stretch-stretch": case "stretch-all": return "stretch";
                case "top": return "top-stretch";
                case "bottom": return "bottom-stretch";
                case "left": return "stretch-left";
                case "right": return "stretch-right";
            }
            n = n.Replace("centre", "center");
            if (n == "middle-centre") n = "middle-center";
            return Array.IndexOf(PresetNames, n) >= 0 ? n : null;
        }

        public static bool TryPreset(string name, out Vector2 anchorMin, out Vector2 anchorMax, out Vector2 pivot)
        {
            anchorMin = anchorMax = pivot = default;
            var n = Normalize(name);
            if (n == null) return false;
            string v, h;
            if (n == "stretch") { v = "stretch"; h = "stretch"; }
            else
            {
                var dash = n.IndexOf('-');
                v = n.Substring(0, dash);
                h = n.Substring(dash + 1);
            }
            float yMin, yMax, xMin, xMax;
            switch (v)
            {
                case "top": yMin = yMax = 1f; break;
                case "middle": yMin = yMax = 0.5f; break;
                case "bottom": yMin = yMax = 0f; break;
                default: yMin = 0f; yMax = 1f; break;
            }
            switch (h)
            {
                case "left": xMin = xMax = 0f; break;
                case "center": xMin = xMax = 0.5f; break;
                case "right": xMin = xMax = 1f; break;
                default: xMin = 0f; xMax = 1f; break;
            }
            anchorMin = new Vector2(xMin, yMin);
            anchorMax = new Vector2(xMax, yMax);
            pivot = new Vector2(xMin == xMax ? xMin : 0.5f, yMin == yMax ? yMin : 0.5f);
            return true;
        }

        /// <summary>The preset name matching anchors exactly, or null ("custom").</summary>
        public static string PresetOf(Vector2 anchorMin, Vector2 anchorMax)
        {
            foreach (var n in PresetNames)
            {
                TryPreset(n, out var mn, out var mx, out _);
                if (Approximately(mn, anchorMin) && Approximately(mx, anchorMax)) return n;
            }
            return null;
        }

        private static bool Approximately(Vector2 a, Vector2 b) => Mathf.Abs(a.x - b.x) < 1e-4f && Mathf.Abs(a.y - b.y) < 1e-4f;

        /// <summary>
        /// Offsets that keep a rect's corners in place under new anchors.
        /// Corners are relative to the parent rect's lower-left:
        /// corner = anchor * parentSize + offset.
        /// </summary>
        public static void KeepRect(Vector2 parentSize, Vector2 oldAnchorMin, Vector2 oldAnchorMax, Vector2 oldOffsetMin, Vector2 oldOffsetMax,
            Vector2 newAnchorMin, Vector2 newAnchorMax, out Vector2 newOffsetMin, out Vector2 newOffsetMax)
        {
            var cornerMin = Vector2.Scale(oldAnchorMin, parentSize) + oldOffsetMin;
            var cornerMax = Vector2.Scale(oldAnchorMax, parentSize) + oldOffsetMax;
            newOffsetMin = cornerMin - Vector2.Scale(newAnchorMin, parentSize);
            newOffsetMax = cornerMax - Vector2.Scale(newAnchorMax, parentSize);
        }

        /// <summary>
        /// Alt+preset: per axis, a point anchor keeps the rect's size and sits on
        /// the anchor (anchoredPosition 0); a stretched axis fills the parent
        /// (sizeDelta 0, anchoredPosition 0). Returns sizeDelta/anchoredPosition.
        /// </summary>
        public static void Snap(Vector2 currentSize, Vector2 anchorMin, Vector2 anchorMax, out Vector2 sizeDelta, out Vector2 anchoredPosition)
        {
            sizeDelta = new Vector2(
                Mathf.Approximately(anchorMin.x, anchorMax.x) ? currentSize.x : 0f,
                Mathf.Approximately(anchorMin.y, anchorMax.y) ? currentSize.y : 0f);
            anchoredPosition = Vector2.zero;
        }

        /// <summary>The rect (in the parent's coordinates, origin at the parent's lower-left) described by anchors + offsets.</summary>
        public static Rect RectIn(Vector2 parentSize, Vector2 anchorMin, Vector2 anchorMax, Vector2 offsetMin, Vector2 offsetMax)
        {
            var min = Vector2.Scale(anchorMin, parentSize) + offsetMin;
            var max = Vector2.Scale(anchorMax, parentSize) + offsetMax;
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        public static Dictionary<string, object> Describe(RectTransform rt)
        {
            if (rt == null) return null;
            var r = rt.rect;
            var d = new Dictionary<string, object>
            {
                { "anchorPreset", PresetOf(rt.anchorMin, rt.anchorMax) ?? "custom" },
                { "anchorMin", V(rt.anchorMin) },
                { "anchorMax", V(rt.anchorMax) },
                { "pivot", V(rt.pivot) },
                { "anchoredPosition", V(rt.anchoredPosition) },
                { "sizeDelta", V(rt.sizeDelta) },
                { "offsetMin", V(rt.offsetMin) },
                { "offsetMax", V(rt.offsetMax) },
                { "size", new Dictionary<string, object> { { "width", Math.Round(r.width, 2) }, { "height", Math.Round(r.height, 2) } } }
            };
            return d;
        }

        public static Dictionary<string, object> V(Vector2 v) =>
            new Dictionary<string, object> { { "x", Math.Round(v.x, 3) }, { "y", Math.Round(v.y, 3) } };

        /// <summary>{x, y} / [x, y] / {width, height} → Vector2 (missing components keep <paramref name="current"/>).</summary>
        public static bool TryVector2(object raw, Vector2 current, out Vector2 v, out string error)
        {
            error = null;
            v = current;
            if (raw is List<object> l && l.Count == 2 && SerializedEdit.TryDouble(l[0], out var a) && SerializedEdit.TryDouble(l[1], out var b))
            {
                v = new Vector2((float)a, (float)b);
                return true;
            }
            if (raw is Dictionary<string, object> d)
            {
                var ok = false;
                if ((d.TryGetValue("x", out var x) || d.TryGetValue("width", out x)) && SerializedEdit.TryDouble(x, out var dx)) { v.x = (float)dx; ok = true; }
                if ((d.TryGetValue("y", out var y) || d.TryGetValue("height", out y)) && SerializedEdit.TryDouble(y, out var dy)) { v.y = (float)dy; ok = true; }
                if (ok) return true;
            }
            if (SerializedEdit.TryDouble(raw, out var s))
            {
                v = new Vector2((float)s, (float)s);
                return true;
            }
            error = "expected {x, y} or [x, y].";
            return false;
        }
    }
}

#endif
