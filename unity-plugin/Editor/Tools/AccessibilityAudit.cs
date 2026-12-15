#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
#if UNITY_MCP_HAS_UGUI
using UnityEngine.UI;
#endif
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class AccessibilityAudit
    {
        [MCPTool("accessibility", Description = "Check UI readability, color contrast, focus paths and simulated color vision.",
            Details = "Audits active scene labels and navigation. Unknown backgrounds stay unscored unless background is supplied. Optional readable Texture2D preview returns a simulated PNG. Color transforms and layout metrics are design estimates.",
            Tags = new[] { "ui", "testing", "accessibility" })]
        [MCPParam("mode", EnumValues = new[] { "normal", "protan", "deutan", "tritan", "grayscale" }, Description = "Color preview and contrast model.")]
        [MCPParam("background", Description = "Assume this #RRGGBB backdrop only when a solid one is unknown.")]
        [MCPParam("minContrast", Type = "number", Description = "Minimum contrast ratio (1–21, default 4.5).")]
        [MCPParam("minFontSize", Type = "number", Description = "Minimum label size in layout units (default 14).")]
        [MCPParam("start", Description = "Unique uGUI Selectable name or path for directional reachability.")]
        [MCPParam("textureAsset", Description = "Optional readable Texture2D under Assets, up to 4 MP. Returns a preview up to 384 px.")]
        [MCPParam("limit", Type = "number", Description = "Max labels and navigation examples, 1–100 per group (default 32).")]
        internal static object Run(Row args)
        {
            try
            {
                string mode = ToolRegistry.GetString(args, "mode", "normal");
                Simulate(Color.black, mode);
                int limit = (int)InterfaceAudit.Number(args, "limit", 32, 1, 100);
                float contrast = InterfaceAudit.Number(args, "minContrast", 4.5f, 1, 21);
                float size = InterfaceAudit.Number(args, "minFontSize", 14, 1, 512);
                Color? fallback = null;
                if (args.TryGetValue("background", out var value))
                {
                    if (!(value is string html) || html.Length != 7 || !html.StartsWith("#", StringComparison.Ordinal) ||
                        !ColorUtility.TryParseHtmlString(html, out var color)) throw new ArgumentException("Expected #RRGGBB for background.");
                    fallback = color;
                }
                var labels = InterfaceAudit.Labels().Take(513).ToList();
                var result = Describe(labels, mode, fallback, size, contrast, limit);
                result["navigation"] = NavigationReport(ToolRegistry.GetString(args, "start", null), limit);
                if (args.ContainsKey("textureAsset"))
                    foreach (var item in Preview(ToolRegistry.GetString(args, "textureAsset"), mode)) result[item.Key] = item.Value;
                return result;
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
        }

        internal static Row Describe(List<InterfaceAudit.LabelInfo> labels, string mode, Color? assumed, float minSize, float minContrast, int limit)
        {
            var examples = new List<Row>();
            int small = 0, low = 0, unknown = 0, estimated = 0, blank = 0;
            foreach (var label in labels.Take(512))
            {
                if (string.IsNullOrWhiteSpace(label.Text)) { blank++; continue; }
                var bg = label.Background ?? assumed;
                var entry = new Row { ["path"] = label.Path, ["system"] = label.System, ["size"] = label.Size };
                bool issue = label.Size < minSize;
                if (issue) { small++; entry["small"] = true; }
                if (!bg.HasValue) { unknown++; entry["unknownBackground"] = true; }
                else
                {
                    if (!label.Background.HasValue) { estimated++; entry["assumedBackground"] = true; }
                    var surface = Simulate(bg.Value, mode);
                    var ink = Simulate(Color.Lerp(bg.Value, label.Foreground, label.Foreground.a), mode);
                    float ratio = Ratio(surface, ink);
                    entry["ratio"] = Math.Round(ratio, 3);
                    entry["foreground"] = "#" + ColorUtility.ToHtmlStringRGB(ink);
                    entry["background"] = "#" + ColorUtility.ToHtmlStringRGB(surface);
                    if (ratio < minContrast) { issue = true; entry["lowContrast"] = true; low++; }
                }
                if (issue) examples.Insert(0, entry);
                else if (examples.Count < limit) examples.Add(entry);
                if (examples.Count > limit) examples.RemoveAt(limit);
            }
            return new Row { ["mode"] = mode, ["inspected"] = Math.Min(512, labels.Count), ["scanLimited"] = labels.Count > 512,
                ["small"] = small, ["lowContrast"] = low, ["unknownBackground"] = unknown, ["assumedBackground"] = estimated,
                ["blank"] = blank, ["labels"] = examples };
        }

        private static float Luma(Color c) => .2126f * c.r + .7152f * c.g + .0722f * c.b;
        internal static float Ratio(Color a, Color b)
        {
            float x = Luma(a.linear), y = Luma(b.linear);
            return (Mathf.Max(x, y) + .05f) / (Mathf.Min(x, y) + .05f);
        }

        // Approximate full dichromacy in linear RGB. These are comparison previews, not vision diagnoses.
        internal static Color Simulate(Color input, string mode)
        {
            if (mode == "normal") return input;
            Color c = input.linear;
            float r = c.r, g = c.g, b = c.b;
            switch (mode)
            {
                case "protan": c = new Color(.152286f*r + 1.052583f*g - .204868f*b, .114503f*r + .786281f*g + .099216f*b, -.003882f*r - .048116f*g + 1.051998f*b); break;
                case "deutan": c = new Color(.367322f*r + .860646f*g - .227968f*b, .280085f*r + .672501f*g + .047413f*b, -.011820f*r + .042940f*g + .968881f*b); break;
                case "tritan": c = new Color(1.255528f*r - .076749f*g - .178779f*b, -.078411f*r + .930809f*g + .147602f*b, .004733f*r + .691367f*g + .303900f*b); break;
                case "grayscale": float v = Luma(c); c = new Color(v, v, v); break;
                default: throw new ArgumentException("Unknown color mode.");
            }
            return new Color(Mathf.Clamp01(c.r), Mathf.Clamp01(c.g), Mathf.Clamp01(c.b), input.a).gamma;
        }

        private static Row Preview(string path, string mode)
        {
            if (path == null || !path.StartsWith("Assets/", StringComparison.Ordinal) || path.Contains("..") || path.Contains("\\"))
                throw new ArgumentException("Select a readable texture under Assets.");
            var image = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (!image || !image.isReadable || (long)image.width * image.height > 4194304)
                throw new ArgumentException("Expected a readable Texture2D up to 4 MP. Import settings were left untouched.");
            float scale = Mathf.Min(1, 384f / Mathf.Max(image.width, image.height));
            int w = Mathf.Max(1, Mathf.RoundToInt(image.width * scale)), h = Mathf.Max(1, Mathf.RoundToInt(image.height * scale));
            var output = new Texture2D(w, h, TextureFormat.RGBA32, false);
            try
            {
                var pixels = image.GetPixels32();
                var result = new Color32[w*h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        result[y*w+x] = Simulate(pixels[(y*image.height/h)*image.width + x*image.width/w], mode);
                output.SetPixels32(result);
                output.Apply();
                return new Row { ["width"] = w, ["height"] = h, ["format"] = "png", ["encoding"] = "base64",
                    ["image"] = Convert.ToBase64String(output.EncodeToPNG()) };
            }
            catch (UnityException) { throw new ArgumentException("The selected texture format cannot be sampled."); }
            finally { UnityEngine.Object.DestroyImmediate(output); }
        }

        private static Row NavigationReport(string start, int limit)
        {
            var report = new Row();
#if UNITY_MCP_HAS_UGUI
            var controls = ScreenGeometry.FindAll<Selectable>().Where(c => c && c.isActiveAndEnabled && c.IsInteractable())
                .Take(257).ToList();
            var edges = new Dictionary<Selectable, Selectable[]>();
            if (controls.Count > 256)
                report["ugui"] = new Row { ["scanLimited"] = true, ["reason"] = "More than 256 interactable controls." };
            else
            {
                var known = new HashSet<Selectable>(controls);
                foreach (var control in controls)
                {
                    var next = control.navigation.mode == Navigation.Mode.None ? Array.Empty<Selectable>() :
                        new[] { control.FindSelectableOnLeft(), control.FindSelectableOnRight(), control.FindSelectableOnUp(), control.FindSelectableOnDown() };
                    edges[control] = next.Where(x => x && x != control && known.Contains(x)).Distinct().ToArray();
                }
                var roots = controls.Where(c => start != null && (c.name == start || InterfaceAudit.Path(c.transform) == start)).ToList();
                if (start != null && roots.Count != 1) throw new ArgumentException("Select one unique active, interactable uGUI start control.");
                if (start == null && UnityEngine.EventSystems.EventSystem.current)
                {
                    var first = UnityEngine.EventSystems.EventSystem.current.firstSelectedGameObject;
                    if (first && known.Contains(first.GetComponent<Selectable>())) roots.Add(first.GetComponent<Selectable>());
                }
                var reached = new HashSet<Selectable>(roots);
                var queue = new Queue<Selectable>(roots);
                while (queue.Count > 0) foreach (var candidate in edges[queue.Dequeue()])
                    if (reached.Add(candidate)) queue.Enqueue(candidate);
                string[] Names(IEnumerable<Selectable> items) => items.Take(limit).Select(c => InterfaceAudit.Path(c.transform)).ToArray();
                var nav = new Row { ["count"] = controls.Count, ["deadEnds"] = Names(controls.Where(c => edges[c].Length == 0)),
                    ["noNavigation"] = Names(controls.Where(c => c.navigation.mode == Navigation.Mode.None)), ["hasStart"] = roots.Count > 0 };
                if (roots.Count > 0)
                {
                    nav["start"] = InterfaceAudit.Path(roots[0].transform);
                    nav["reachable"] = reached.Count;
                    nav["unreachable"] = Names(controls.Where(c => !reached.Contains(c)));
                }
                report["ugui"] = nav;
            }
#else
            if (start != null) throw new ArgumentException("uGUI navigation is not installed.");
#endif
#if UNITY_MCP_HAS_UITK
            var focus = InterfaceAudit.Elements().Where(p => p.element.focusable && p.element.enabledInHierarchy && UitkSupport.IsVisible(p.element)).ToList();
            report["uitk"] = new Row { ["focusable"] = focus.Count, ["negativeTabIndex"] = focus.Count(p => p.element.tabIndex < 0),
                ["focusCandidates"] = focus.Where(p => p.element.tabIndex >= 0).Take(limit).Select(p => UitkSupport.PathOf(p.element, p.panel)).ToList() };
#endif
            return report;
        }
    }
}
#endif
