#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
#if UNITY_MCP_HAS_UITK
using UnityEngine.UIElements;
#endif
#if UNITY_MCP_HAS_UGUI
using UnityEngine.UI;
#endif
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Live measurements use the control's own layout and font. No locale switch or text assignment.
    internal static class InterfaceAudit
    {
        internal sealed class LabelInfo
        {
            public string Name, Path, System, Text;
            public float Size, Width, Height;
            public Color Foreground;
            public Color? Background;
            public Func<string, Vector2> Measure;
            public Func<int, bool?> Glyph;
            public bool Rich;
        }

        internal static float Number(Row args, string key, float fallback, float min, float max)
        {
            if (!args.TryGetValue(key, out var raw)) return fallback;
            if (raw is string || raw is bool || !SerializedEdit.TryDouble(raw, out var n) || !(n >= min && n <= max))
                throw new ArgumentException(key + " must be a number in range.");
            return (float)n;
        }

        internal static string Path(Transform t)
        {
            var names = new List<string>();
            for (; t && names.Count < 64; t = t.parent)
                names.Add(t.name.Replace("~", "~0").Replace("/", "~1"));
            names.Reverse();
            return Short("/" + string.Join("/", names), 512);
        }

        internal static string Short(string value, int limit = 120) =>
            value != null && value.Length > limit ? value.Substring(0, limit) + "…" : value;

        internal static IEnumerable<LabelInfo> Labels()
        {
#if UNITY_MCP_HAS_UGUI
            foreach (var graphic in ScreenGeometry.FindAll<Graphic>())
            {
                if (!graphic || !graphic.isActiveAndEnabled || !graphic.canvas || !graphic.canvas.isActiveAndEnabled) continue;
                if (graphic is UnityEngine.UI.Text text)
                {
                    var r = text.rectTransform.rect;
                    var font = text.font;
                    yield return new LabelInfo
                    {
                        Name = text.name, Path = Path(text.transform), System = "uGUI", Text = text.text,
                        Size = text.fontSize, Width = r.width, Height = r.height, Foreground = text.color,
                        Background = Behind(text), Rich = text.supportRichText,
                        Glyph = code => !font || code > 65535 ? (bool?)null : font.HasCharacter((char)code),
                        Measure = value =>
                        {
                            if (!font) throw new InvalidOperationException();
                            var settings = text.GetGenerationSettings(r.size);
                            using var generator = new TextGenerator();
                            var w = generator.GetPreferredWidth(value, settings) / text.pixelsPerUnit;
                            var h = generator.GetPreferredHeight(value, settings) / text.pixelsPerUnit;
                            return new Vector2(text.horizontalOverflow == HorizontalWrapMode.Wrap ? Mathf.Min(r.width, w) : w, h);
                        }
                    };
                }
                else if (graphic.GetType().FullName == "TMPro.TextMeshProUGUI")
                {
                    var label = Tmp(graphic);
                    if (label != null) yield return label;
                }
            }
#endif
#if UNITY_MCP_HAS_UITK
            foreach (var (element, panel) in Elements())
            {
                if (!(element is TextElement text) || !UitkSupport.IsVisible(text)) continue;
                var style = text.resolvedStyle;
                var font = style.unityFont;
                Color? background = null;
                for (VisualElement p = text; p != null; p = p.parent)
                {
                    var rs = p.resolvedStyle;
                    if (rs.backgroundImage.texture != null || rs.backgroundImage.sprite != null || rs.opacity < .999f) break;
                    if (rs.backgroundColor.a <= 0) continue;
                    if (rs.backgroundColor.a >= .999f) background = rs.backgroundColor;
                    break;
                }
                var rect = text.contentRect;
                bool wrap = style.whiteSpace == WhiteSpace.Normal;
                yield return new LabelInfo
                {
                    Name = text.name, Path = Short(Path(panel.Document.transform) + ":" + UitkSupport.PathOf(text, panel), 512),
                    System = "UI Toolkit", Text = text.text, Size = style.fontSize, Rich = text.enableRichText,
                    Width = rect.width, Height = rect.height, Foreground = style.color, Background = background,
                    Glyph = code => !font || code > 65535 ? (bool?)null : font.HasCharacter((char)code),
                    Measure = value => text.MeasureTextSize(value, rect.width,
                        wrap ? VisualElement.MeasureMode.AtMost : VisualElement.MeasureMode.Undefined, 0, VisualElement.MeasureMode.Undefined)
                };
            }
#endif
            yield break;
        }

#if UNITY_MCP_HAS_UITK
        internal static IEnumerable<(VisualElement element, UitkSupport.PanelInfo panel)> Elements()
        {
            var seen = new HashSet<VisualElement>();
            foreach (var panel in UitkSupport.AllPanels())
            {
                var stack = new Stack<VisualElement>();
                stack.Push(panel.Root);
                while (stack.Count > 0)
                {
                    if (seen.Count >= 10000) throw new ArgumentException("Over 10,000 live UI Toolkit elements. Narrow the test scene.");
                    var e = stack.Pop();
                    if (e == null || !seen.Add(e)) continue;
                    yield return (e, panel);
                    for (int i = e.hierarchy.childCount - 1; i >= 0; i--) stack.Push(e.hierarchy[i]);
                }
            }
        }
#endif
#if UNITY_MCP_HAS_UGUI
        private static Color? Behind(Graphic g)
        {
            for (var t = g.transform.parent; t; t = t.parent)
            {
                var image = t.GetComponent<UnityEngine.UI.Image>();
                if (!image || !image.isActiveAndEnabled) continue;
                if (image.sprite || image.overrideSprite || image.color.a < .999f) return null;
                return image.color;
            }
            return null;
        }

        // TextMeshPro is optional. Only bind public TMP APIs on the concrete package component.
        private static LabelInfo Tmp(Graphic g)
        {
            try
            {
                var t = g.GetType();
                var get = t.GetMethod("GetPreferredValues", new[] { typeof(string), typeof(float), typeof(float) });
                var font = t.GetProperty("font")?.GetValue(g);
                var has = font?.GetType().GetMethod("HasCharacter", new[] { typeof(int) });
                var r = g.rectTransform.rect;
                return new LabelInfo
                {
                    Name = g.name, Path = Path(g.transform), System = "TextMeshPro", Foreground = g.color,
                    Text = (string)t.GetProperty("text").GetValue(g), Size = (float)t.GetProperty("fontSize").GetValue(g),
                    Width = r.width, Height = r.height, Background = Behind(g), Rich = t.GetProperty("richText")?.GetValue(g) is true,
                    Measure = value => (Vector2)get.Invoke(g, new object[] { value, r.width, 100000f }),
                    Glyph = code => (bool?)has?.Invoke(font, new object[] { code })
                };
            }
            catch (Exception)
            {
                return new LabelInfo { Name = g.name, Path = Path(g.transform), System = "TextMeshPro (unavailable)" };
            }
        }
#endif
    }
}
#endif
