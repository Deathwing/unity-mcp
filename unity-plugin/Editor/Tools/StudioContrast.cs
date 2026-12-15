#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
#if UNITY_MCP_HAS_UGUI
using UnityEngine.UI;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    // Static prefab evidence only. Never instantiate prefabs or run layout,
    // rendering, animation or user scripts to infer a missing color.
    internal static class StudioContrast
    {
        internal static Map Inspect(Map args)
        {
#if UNITY_MCP_HAS_UGUI
            try
            {
                if (!args.TryGetValue("target", out var raw) || !(raw is string folder) ||
                    !(folder == "Assets" || folder.StartsWith("Assets/", StringComparison.Ordinal)) ||
                    folder.Contains("\\") || folder.Split('/').Any(s => s == "" || s == "." || s == "..") ||
                    !AssetDatabase.IsValidFolder(folder))
                    return ToolError.InvalidArgs("Select a prefab folder under Assets with target.");
                var paths = AssetDatabase.FindAssets("t:Prefab", new[] { folder }).Select(AssetDatabase.GUIDToAssetPath)
                    .Where(p => p.StartsWith(folder + "/", StringComparison.Ordinal) && p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray();
                int offset = SceneAuthoringPlan.Integer(args, "offset", 0, 0, paths.Length);
                int limit = SceneAuthoringPlan.Integer(args, "limit", 16, 1, 16);
                int end = Math.Min(offset + limit, paths.Length);
                var items = new List<object>();
                var skipped = new Dictionary<string, int>();
                void Skip(string reason, int count = 1)
                {
                    skipped.TryGetValue(reason, out var n);
                    skipped[reason] = n + count;
                }
                for (int i = offset; i < end; i++)
                {
                    string path = paths[i];
                    var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (!root) { Skip("unavailablePrefab"); continue; }
                    var graphics = root.GetComponentsInChildren<Graphic>(true);
                    var labels = graphics.Where(g => g && (g.GetType() == typeof(Text) ||
                        g.GetType().FullName == "TMPro.TextMeshProUGUI")).ToList();
                    if (labels.Count == 0) { Skip("noSupportedLabel"); continue; }
                    if (graphics.Length > 512) { Skip("graphicsLimit", labels.Count); continue; }
                    string hash = AssetDatabase.GetAssetDependencyHash(path).ToString();
                    string guid = AssetDatabase.AssetPathToGUID(path);
                    foreach (var label in labels)
                    {
                        if (items.Count >= 128) { Skip("itemLimit"); continue; }
                        string reason = Pair(label, graphics, out var fg, out var bg);
                        if (reason != null) { Skip(reason); continue; }
                        var segments = new Stack<string>();
                        for (var t = label.transform; t; t = t.parent)
                            segments.Push(Uri.EscapeDataString(t.name) + (t.parent ? "[" + t.GetSiblingIndex() + "]" : ""));
                        string objectPath = string.Join("/", segments);
                        if (objectPath.Length > 1024) { Skip("pathLimit"); continue; }
                        items.Add(new Map {
                            ["path"] = path, ["guid"] = guid, ["objectPath"] = objectPath, ["dependencyHash"] = hash,
                            ["foreground"] = "#" + ColorUtility.ToHtmlStringRGB(fg),
                            ["background"] = "#" + ColorUtility.ToHtmlStringRGB(bg),
                            ["system"] = label is Text ? "uGUI" : "TMP"
                        });
                    }
                }
                var result = new Map {
                    ["target"] = folder, ["offset"] = offset, ["total"] = paths.Length, ["scanned"] = end-offset,
                    ["items"] = items, ["skipped"] = skipped.Values.Sum(), ["skippedByReason"] = skipped,
                    ["source"] = "serializedPrefabColors"
                };
                if (end < paths.Length) result["nextOffset"] = end;
                return result;
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
#else
            return ToolError.NotSupported("Prefab contrast evidence requires com.unity.ugui.");
#endif
        }

#if UNITY_MCP_HAS_UGUI
        static bool Opaque(Color c) => c.a == 1 && c.r >= 0 && c.r <= 1 && c.g >= 0 && c.g <= 1 && c.b >= 0 && c.b <= 1;

        static bool Active(Graphic g)
        {
            if (!g || !g.enabled) return false;
            for (var t = g.transform; t; t = t.parent) if (!t.gameObject.activeSelf) return false;
            return true;
        }

        static Rect BoundsOf(RectTransform rect)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            return Rect.MinMaxRect(corners.Min(p => p.x), corners.Min(p => p.y), corners.Max(p => p.x), corners.Max(p => p.y));
        }

        static bool Custom(Graphic g)
        {
            using (var serialized = new SerializedObject(g))
            {
                var material = serialized.FindProperty("m_Material");
                return material == null || material.objectReferenceValue != null;
            }
        }

        static string Pair(Graphic label, Graphic[] graphics, out Color foreground, out Color background)
        {
            foreground = background = default;
            if (!Active(label)) return "inactive";
            string text;
            if (label is Text legacy)
            {
                if (!legacy.font || Custom(legacy) || legacy.fontStyle != FontStyle.Normal ||
                    legacy.horizontalOverflow == HorizontalWrapMode.Overflow || legacy.verticalOverflow == VerticalWrapMode.Overflow)
                    return "styledText";
                foreground = legacy.color;
                text = legacy.text;
            }
            else
            {
                using (var serialized = new SerializedObject(label))
                {
                    var color = serialized.FindProperty("m_fontColor");
                    var material = serialized.FindProperty("m_sharedMaterial")?.objectReferenceValue as Material;
                    if (color == null || serialized.FindProperty("m_enableVertexGradient")?.boolValue != false ||
                        serialized.FindProperty("m_fontStyle")?.intValue != 0 || !material || !material.shader ||
                        !material.shader.name.StartsWith("TextMeshPro/", StringComparison.Ordinal) ||
                        !material.HasProperty("_FaceColor") || material.GetColor("_FaceColor") != Color.white ||
                        (material.HasProperty("_OutlineWidth") && material.GetFloat("_OutlineWidth") != 0) ||
                        material.IsKeywordEnabled("UNDERLAY_ON") || material.IsKeywordEnabled("GLOW_ON") ||
                        material.IsKeywordEnabled("BEVEL_ON"))
                        return "styledText";
                    foreground = color.colorValue;
                    text = serialized.FindProperty("m_text")?.stringValue;
                }
            }
            if (string.IsNullOrWhiteSpace(text)) return "blank";
            if (text.Contains("<") || text.Contains(">")) return "possibleMarkup";
            if (!Opaque(foreground)) return "foregroundAlphaOrRange";
            var area = BoundsOf(label.rectTransform);
            if (!(area.width > 0 && area.height > 0)) return "emptyBounds";
            Image panel = null;
            for (var t = label.transform; t; t = t.parent)
            {
                if (t.localRotation != Quaternion.identity || t.localScale.x <= 0 || t.localScale.y <= 0 ||
                    t.GetComponent<Mask>() || t.GetComponent<RectMask2D>() || t.GetComponent<BaseMeshEffect>() ||
                    t.GetComponent<Animator>() || t.GetComponent<Animation>() || t.GetComponent<LayoutGroup>() ||
                    t.GetComponent<ContentSizeFitter>() || t.GetComponent<AspectRatioFitter>() ||
                    t.GetComponents<CanvasGroup>().Any(g => g.enabled && g.alpha != 1))
                    return "dynamicOrMasked";
                if (t == label.transform || panel) continue;
                var parent = t.GetComponent<Graphic>();
                if (!parent || !parent.enabled) continue;
                panel = parent as Image;
                if (!panel || panel.GetType() != typeof(Image) || panel.sprite || panel.overrideSprite ||
                    panel.type != Image.Type.Simple || Custom(panel) || !Opaque(panel.color)) return "ambiguousBackground";
                var box = BoundsOf(panel.rectTransform);
                if (box.xMin > area.xMin || box.yMin > area.yMin || box.xMax < area.xMax || box.yMax < area.yMax)
                    return "partialCoverage";
            }
            if (!panel) return "noBackground";
            for (var t = label.transform; t; t = t.parent)
            {
                var selectable = t.GetComponent<Selectable>();
                if (selectable && selectable.transition != Selectable.Transition.None &&
                    (selectable.targetGraphic == label || selectable.targetGraphic == panel)) return "selectableTint";
            }
            foreach (var other in graphics)
                if (other != label && Active(other) && !label.transform.IsChildOf(other.transform) &&
                    area.Overlaps(BoundsOf(other.rectTransform))) return "overlappingGraphic";
            background = panel.color;
            return null;
        }
#endif
    }
}
#endif
