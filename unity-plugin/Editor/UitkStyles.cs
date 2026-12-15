// UitkStyles — inline style overrides on live VisualElements (USS property
// names or camelCase, USS-like values) and a compact resolved-style summary
// for get_visual_tree. Pure parsing helpers (lengths, colors, keyword enums)
// are separated so they can be unit-tested without a panel.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using UnityEngine;
using UnityEngine.UIElements;

namespace UnityMCP
{
    internal static class UitkStyles
    {
        // ── Names ─────────────────────────────────────────────────────

        /// <summary>"backgroundColor" → "background-color", "unityFontStyle" → "-unity-font-style"; kebab names pass through.</summary>
        public static string ToUssName(string key)
        {
            if (string.IsNullOrEmpty(key)) return key;
            var k = key.Trim();
            if (k.Contains("-")) return k.ToLowerInvariant();
            var sb = new StringBuilder();
            foreach (var ch in k)
            {
                if (char.IsUpper(ch)) { sb.Append('-'); sb.Append(char.ToLowerInvariant(ch)); }
                else sb.Append(ch);
            }
            var s = sb.ToString();
            if (s.StartsWith("unity-", StringComparison.Ordinal)) s = "-" + s;
            return s;
        }

        /// <summary>"flex-start" → "FlexStart", "middle-center" → "MiddleCenter", "bold-and-italic" → "BoldAndItalic".</summary>
        public static string KebabToPascal(string s)
        {
            var sb = new StringBuilder();
            foreach (var part in s.Trim().Split(new[] { '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                sb.Append(char.ToUpperInvariant(part[0])).Append(part.Substring(1));
            return sb.ToString();
        }

        public static string PascalToKebab(string s)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < s.Length; i++)
            {
                if (char.IsUpper(s[i]) && i > 0) sb.Append('-');
                sb.Append(char.ToLowerInvariant(s[i]));
            }
            return sb.ToString();
        }

        // ── Value parsing (pure) ──────────────────────────────────────

        private static readonly Regex LengthRx = new Regex(@"^\s*(-?\d+(\.\d+)?|-?\.\d+)\s*(px|%)?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RgbRx = new Regex(@"^\s*rgba?\(\s*([^)]*)\)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool IsClear(object v) =>
            v == null || (v is string s && (s.Equals("initial", StringComparison.OrdinalIgnoreCase) || s.Equals("null", StringComparison.OrdinalIgnoreCase) || s.Equals("unset", StringComparison.OrdinalIgnoreCase)));

        public static bool TryLength(object v, out StyleLength length, out string error)
        {
            error = null;
            length = default;
            if (IsClear(v)) { length = new StyleLength(StyleKeyword.Null); return true; }
            if (v is double d) { length = new StyleLength((float)d); return true; }
            if (v is long l) { length = new StyleLength(l); return true; }
            var s = v.ToString().Trim();
            if (s.Equals("auto", StringComparison.OrdinalIgnoreCase)) { length = new StyleLength(StyleKeyword.Auto); return true; }
            if (s.Equals("none", StringComparison.OrdinalIgnoreCase)) { length = new StyleLength(StyleKeyword.None); return true; }
            var m = LengthRx.Match(s);
            if (!m.Success) { error = $"'{s}' is not a length (use 120, \"120px\", \"50%\", \"auto\" or null to clear)."; return false; }
            var n = float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            length = m.Groups[3].Value == "%" ? new StyleLength(new Length(n, LengthUnit.Percent)) : new StyleLength(n);
            return true;
        }

        public static bool TryFloat(object v, out StyleFloat value, out string error)
        {
            error = null;
            value = default;
            if (IsClear(v)) { value = new StyleFloat(StyleKeyword.Null); return true; }
            if (SerializedEdit.TryDouble(v, out var d)) { value = new StyleFloat((float)d); return true; }
            var s = v.ToString().Trim();
            if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase) && float.TryParse(s.Substring(0, s.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out var px)) { value = new StyleFloat(px); return true; }
            error = $"'{s}' is not a number.";
            return false;
        }

        /// <summary>"#RGB", "#RRGGBB", "#RRGGBBAA", "rgb(r,g,b)", "rgba(r,g,b,a 0–1)", CSS color names, or {r,g,b,a} (0–1).</summary>
        public static bool TryColor(object v, out Color color, out string error)
        {
            error = null;
            color = default;
            if (v is Dictionary<string, object> || v is List<object>)
                return SerializedEdit.TryColor(v, Color.white, out color, out error);
            var s = v?.ToString().Trim() ?? "";
            var m = RgbRx.Match(s);
            if (m.Success)
            {
                var parts = m.Groups[1].Value.Split(',').Select(p => p.Trim()).ToList();
                if (parts.Count == 3 || parts.Count == 4)
                {
                    var ok = true;
                    var c = new float[4];
                    for (var i = 0; i < parts.Count; i++)
                        ok &= float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out c[i]);
                    if (ok)
                    {
                        color = new Color(c[0] / 255f, c[1] / 255f, c[2] / 255f, parts.Count == 4 ? c[3] : 1f);
                        return true;
                    }
                }
            }
            if (s.Length > 0 && ColorUtility.TryParseHtmlString(s, out color)) return true;
            error = $"'{s}' is not a color (use \"#RRGGBB\", \"#RRGGBBAA\", \"rgb(…)\", \"rgba(…)\" or a name like \"white\").";
            return false;
        }

        public static string Hex(Color c) =>
            c.a >= 0.999f ? "#" + ColorUtility.ToHtmlStringRGB(c) : "#" + ColorUtility.ToHtmlStringRGBA(c);

        public static bool TryEnum<T>(object v, out T value, out string error) where T : struct
        {
            error = null;
            value = default;
            var s = v?.ToString() ?? "";
            if (Enum.TryParse(KebabToPascal(s), true, out value)) return true;
            if (Enum.TryParse(s, true, out value)) return true;
            error = $"'{s}' is not one of: {string.Join(", ", Enum.GetNames(typeof(T)).Select(PascalToKebab))}.";
            return false;
        }

        /// <summary>Split a CSS shorthand ("10px 20px") or list into 1–4 values expanded to top, right, bottom, left.</summary>
        public static bool TryBox(object v, out object[] trbl, out string error)
        {
            error = null;
            trbl = null;
            List<object> vals;
            if (v is List<object> l) vals = l;
            else if (v is string s && s.Trim().Contains(" ")) vals = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Cast<object>().ToList();
            else vals = new List<object> { v };
            switch (vals.Count)
            {
                case 1: trbl = new[] { vals[0], vals[0], vals[0], vals[0] }; return true;
                case 2: trbl = new[] { vals[0], vals[1], vals[0], vals[1] }; return true;
                case 3: trbl = new[] { vals[0], vals[1], vals[2], vals[1] }; return true;
                case 4: trbl = vals.ToArray(); return true;
                default: error = "expected 1–4 values (top right bottom left)."; return false;
            }
        }

        // ── Inline style application ──────────────────────────────────

        public static readonly string[] Supported =
        {
            "width", "height", "min-width", "min-height", "max-width", "max-height", "left", "top", "right", "bottom",
            "margin", "margin-top", "margin-right", "margin-bottom", "margin-left",
            "padding", "padding-top", "padding-right", "padding-bottom", "padding-left",
            "flex-basis", "flex-grow", "flex-shrink", "flex-direction", "flex-wrap", "align-items", "align-self", "align-content", "justify-content",
            "position", "display", "visibility", "overflow", "opacity",
            "color", "background-color", "border-color", "border-top-color", "border-right-color", "border-bottom-color", "border-left-color",
            "border-width", "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
            "border-radius", "border-top-left-radius", "border-top-right-radius", "border-bottom-right-radius", "border-bottom-left-radius",
            "font-size", "-unity-font-style", "-unity-text-align", "white-space", "-unity-background-image-tint-color", "rotate", "scale", "translate"
        };

        /// <summary>
        /// Apply inline style overrides; every key is validated first, nothing is
        /// applied when any fails. Returns the applied USS names.
        /// </summary>
        public static bool TryApply(VisualElement el, Dictionary<string, object> styles, List<object> applied, List<object> problems)
        {
            var actions = new List<Action>();
            foreach (var kv in styles)
            {
                var name = ToUssName(kv.Key);
                if (!TryBuild(el.style, name, kv.Value, actions, out var error))
                {
                    var p = new Dictionary<string, object> { { "property", kv.Key }, { "error", error } };
                    if (error.StartsWith("unsupported", StringComparison.Ordinal))
                    {
                        var guess = StringSuggest.Closest(name, Supported);
                        if (guess != null) p["didYouMean"] = guess;
                    }
                    problems.Add(p);
                    continue;
                }
                applied.Add(name);
            }
            if (problems.Count > 0) return false;
            foreach (var a in actions) a();
            return true;
        }

        private static bool TryBuild(IStyle st, string name, object v, List<Action> actions, out string error)
        {
            error = null;
            StyleLength len;
            StyleFloat fl;
            switch (name)
            {
                case "width": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.width = len); return true;
                case "height": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.height = len); return true;
                case "min-width": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.minWidth = len); return true;
                case "min-height": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.minHeight = len); return true;
                case "max-width": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.maxWidth = len); return true;
                case "max-height": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.maxHeight = len); return true;
                case "left": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.left = len); return true;
                case "top": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.top = len); return true;
                case "right": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.right = len); return true;
                case "bottom": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.bottom = len); return true;
                case "flex-basis": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.flexBasis = len); return true;
                case "font-size": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.fontSize = len); return true;
                case "margin-top": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.marginTop = len); return true;
                case "margin-right": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.marginRight = len); return true;
                case "margin-bottom": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.marginBottom = len); return true;
                case "margin-left": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.marginLeft = len); return true;
                case "padding-top": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.paddingTop = len); return true;
                case "padding-right": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.paddingRight = len); return true;
                case "padding-bottom": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.paddingBottom = len); return true;
                case "padding-left": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.paddingLeft = len); return true;
                case "border-top-left-radius": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.borderTopLeftRadius = len); return true;
                case "border-top-right-radius": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.borderTopRightRadius = len); return true;
                case "border-bottom-right-radius": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.borderBottomRightRadius = len); return true;
                case "border-bottom-left-radius": if (!TryLength(v, out len, out error)) return false; actions.Add(() => st.borderBottomLeftRadius = len); return true;
                case "margin": return Box(st, v, "margin-", "", actions, out error);
                case "padding": return Box(st, v, "padding-", "", actions, out error);
                case "border-width": return Box(st, v, "border-", "-width", actions, out error);
                case "border-color": return Box(st, v, "border-", "-color", actions, out error);
                case "border-radius":
                {
                    if (!TryBox(v, out var c, out error)) return false;
                    var names = new[] { "border-top-left-radius", "border-top-right-radius", "border-bottom-right-radius", "border-bottom-left-radius" };
                    for (var i = 0; i < 4; i++) if (!TryBuild(st, names[i], c[i], actions, out error)) return false;
                    return true;
                }
                case "flex-grow": if (!TryFloat(v, out fl, out error)) return false; actions.Add(() => st.flexGrow = fl); return true;
                case "flex-shrink": if (!TryFloat(v, out fl, out error)) return false; actions.Add(() => st.flexShrink = fl); return true;
                case "opacity": if (!TryFloat(v, out fl, out error)) return false; actions.Add(() => st.opacity = fl); return true;
                case "border-top-width": if (!TryFloat(v, out fl, out error)) return false; actions.Add(() => st.borderTopWidth = fl); return true;
                case "border-right-width": if (!TryFloat(v, out fl, out error)) return false; actions.Add(() => st.borderRightWidth = fl); return true;
                case "border-bottom-width": if (!TryFloat(v, out fl, out error)) return false; actions.Add(() => st.borderBottomWidth = fl); return true;
                case "border-left-width": if (!TryFloat(v, out fl, out error)) return false; actions.Add(() => st.borderLeftWidth = fl); return true;
                case "color": return Col(v, c => st.color = c, actions, out error);
                case "background-color": return Col(v, c => st.backgroundColor = c, actions, out error);
                case "border-top-color": return Col(v, c => st.borderTopColor = c, actions, out error);
                case "border-right-color": return Col(v, c => st.borderRightColor = c, actions, out error);
                case "border-bottom-color": return Col(v, c => st.borderBottomColor = c, actions, out error);
                case "border-left-color": return Col(v, c => st.borderLeftColor = c, actions, out error);
                case "-unity-background-image-tint-color": return Col(v, c => st.unityBackgroundImageTintColor = c, actions, out error);
                case "display": return En<DisplayStyle>(v, e => st.display = e, actions, out error);
                case "visibility": return En<Visibility>(v, e => st.visibility = e, actions, out error);
                case "position": return En<Position>(v, e => st.position = e, actions, out error);
                case "overflow": return En<Overflow>(v, e => st.overflow = e, actions, out error);
                case "flex-direction": return En<FlexDirection>(v, e => st.flexDirection = e, actions, out error);
                case "flex-wrap": return En<Wrap>(v, e => st.flexWrap = e, actions, out error);
                case "align-items": return En<Align>(v, e => st.alignItems = e, actions, out error);
                case "align-self": return En<Align>(v, e => st.alignSelf = e, actions, out error);
                case "align-content": return En<Align>(v, e => st.alignContent = e, actions, out error);
                case "justify-content": return En<Justify>(v, e => st.justifyContent = e, actions, out error);
                case "-unity-font-style": return En<FontStyle>(v, e => st.unityFontStyleAndWeight = e, actions, out error);
                case "-unity-text-align": return En<TextAnchor>(v, e => st.unityTextAlign = e, actions, out error);
                case "white-space": return En<WhiteSpace>(v, e => st.whiteSpace = e, actions, out error);
                case "rotate":
                    if (IsClear(v)) { actions.Add(() => st.rotate = new StyleRotate(StyleKeyword.Null)); return true; }
                    {
                        var s = v.ToString().Trim().ToLowerInvariant().Replace("deg", "");
                        if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg)) { error = "rotate takes degrees (e.g. 45 or \"45deg\")."; return false; }
                        actions.Add(() => st.rotate = new StyleRotate(new Rotate(new Angle(deg, AngleUnit.Degree))));
                        return true;
                    }
                case "scale":
                    if (IsClear(v)) { actions.Add(() => st.scale = new StyleScale(StyleKeyword.Null)); return true; }
                    {
                        var parts = (v is List<object> sl ? sl.Select(o => o.ToString()) : v.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)).ToList();
                        if (parts.Count < 1 || parts.Count > 2 || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sx)) { error = "scale takes 1 or 2 numbers (e.g. 1.2 or \"1 0.5\")."; return false; }
                        var sy = sx;
                        if (parts.Count == 2 && !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out sy)) { error = "scale takes 1 or 2 numbers."; return false; }
                        actions.Add(() => st.scale = new StyleScale(new Scale(new Vector2(sx, sy))));
                        return true;
                    }
                case "translate":
                    if (IsClear(v)) { actions.Add(() => st.translate = new StyleTranslate(StyleKeyword.Null)); return true; }
                    {
                        var parts = (v is List<object> tl ? tl : v.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Cast<object>().ToList());
                        if (parts.Count != 2 || !TryLength(parts[0], out var tx, out error) || !TryLength(parts[1], out var ty, out error)) { error = error ?? "translate takes two lengths (e.g. \"10px 50%\")."; return false; }
                        actions.Add(() => st.translate = new StyleTranslate(new Translate(tx.value, ty.value)));
                        return true;
                    }
                default:
                    error = $"unsupported style property '{name}'. Supported: {string.Join(", ", Supported)}.";
                    return false;
            }
        }

        private static bool Box(IStyle st, object v, string prefix, string suffix, List<Action> actions, out string error)
        {
            if (!TryBox(v, out var c, out error)) return false;
            var sides = new[] { "top", "right", "bottom", "left" };
            for (var i = 0; i < 4; i++)
                if (!TryBuild(st, prefix + sides[i] + suffix, c[i], actions, out error)) return false;
            return true;
        }

        private static bool Col(object v, Action<StyleColor> set, List<Action> actions, out string error)
        {
            error = null;
            if (IsClear(v)) { actions.Add(() => set(new StyleColor(StyleKeyword.Null))); return true; }
            if (!TryColor(v, out var c, out error)) return false;
            actions.Add(() => set(new StyleColor(c)));
            return true;
        }

        private static bool En<T>(object v, Action<StyleEnum<T>> set, List<Action> actions, out string error) where T : struct, IConvertible
        {
            error = null;
            if (IsClear(v)) { actions.Add(() => set(new StyleEnum<T>(StyleKeyword.Null))); return true; }
            if (!TryEnum<T>(v, out var e, out error)) return false;
            actions.Add(() => set(new StyleEnum<T>(e)));
            return true;
        }

        // ── Resolved style summary ────────────────────────────────────

        private static double R(float f) => Math.Round(f, 2);

        /// <summary>Resolved (computed) style subset; defaults omitted except display/size.</summary>
        public static Dictionary<string, object> Resolved(VisualElement e)
        {
            var rs = e.resolvedStyle;
            var d = new Dictionary<string, object>
            {
                { "display", PascalToKebab(rs.display.ToString()) },
                { "width", float.IsNaN(rs.width) ? null : (object)R(rs.width) },
                { "height", float.IsNaN(rs.height) ? null : (object)R(rs.height) }
            };
            if (rs.visibility != Visibility.Visible) d["visibility"] = PascalToKebab(rs.visibility.ToString());
            if (rs.position != Position.Relative) d["position"] = "absolute";
            if (rs.position == Position.Absolute)
            {
                d["left"] = R(rs.left);
                d["top"] = R(rs.top);
            }
            if (e.childCount > 0)
            {
                d["flexDirection"] = PascalToKebab(rs.flexDirection.ToString());
                d["alignItems"] = PascalToKebab(rs.alignItems.ToString());
                d["justifyContent"] = PascalToKebab(rs.justifyContent.ToString());
                if (rs.flexWrap != Wrap.NoWrap) d["flexWrap"] = PascalToKebab(rs.flexWrap.ToString());
            }
            if (rs.flexGrow != 0) d["flexGrow"] = R(rs.flexGrow);
            if (rs.flexShrink != 1) d["flexShrink"] = R(rs.flexShrink);
            if (rs.alignSelf != Align.Auto) d["alignSelf"] = PascalToKebab(rs.alignSelf.ToString());
            var margin = Box4(rs.marginTop, rs.marginRight, rs.marginBottom, rs.marginLeft);
            if (margin != null) d["margin"] = margin;
            var padding = Box4(rs.paddingTop, rs.paddingRight, rs.paddingBottom, rs.paddingLeft);
            if (padding != null) d["padding"] = padding;
            if (rs.backgroundColor.a > 0.001f) d["backgroundColor"] = Hex(rs.backgroundColor);
            var border = Box4(rs.borderTopWidth, rs.borderRightWidth, rs.borderBottomWidth, rs.borderLeftWidth);
            if (border != null)
            {
                d["borderWidth"] = border;
                d["borderColor"] = Hex(rs.borderTopColor);
            }
            var radius = Box4(rs.borderTopLeftRadius, rs.borderTopRightRadius, rs.borderBottomRightRadius, rs.borderBottomLeftRadius);
            if (radius != null) d["borderRadius"] = radius;
            if (rs.opacity < 0.999f) d["opacity"] = R(rs.opacity);
            if (e is TextElement)
            {
                d["color"] = Hex(rs.color);
                d["fontSize"] = R(rs.fontSize);
                if (rs.unityFontStyleAndWeight != FontStyle.Normal) d["fontStyle"] = PascalToKebab(rs.unityFontStyleAndWeight.ToString());
                d["textAlign"] = PascalToKebab(rs.unityTextAlign.ToString());
            }
            if (rs.backgroundImage.texture != null || rs.backgroundImage.sprite != null || rs.backgroundImage.vectorImage != null)
            {
                var img = (UnityEngine.Object)rs.backgroundImage.texture ?? (UnityEngine.Object)rs.backgroundImage.sprite ?? rs.backgroundImage.vectorImage;
                d["backgroundImage"] = img != null ? img.name : "set";
            }
            return d;
        }

        private static object Box4(float t, float r, float b, float l)
        {
            if (Math.Abs(t) < 0.001f && Math.Abs(r) < 0.001f && Math.Abs(b) < 0.001f && Math.Abs(l) < 0.001f) return null;
            if (Math.Abs(t - r) < 0.001f && Math.Abs(t - b) < 0.001f && Math.Abs(t - l) < 0.001f) return R(t);
            return new List<object> { R(t), R(r), R(b), R(l) };
        }
    }
}

#endif
