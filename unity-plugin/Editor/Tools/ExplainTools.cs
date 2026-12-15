#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class ExplainTools
    {
        [MCPTool("explain", Description = "Trace a field, USS style or shader value to its source.",
            Details = "Reports prefab overrides, possible animation drivers, matching USS declarations and layout context. Use target plus optional componentType and propertyPath from get_object_data, a Material and shader property name, or element and a USS longhand propertyPath (width, color, flex-grow…). For UI, target a UIDocument or pass a UXML path for offscreen layout. Matched rules depend on the Unity version. Animation bindings are potential drivers, not evidence that a clip wrote this frame.",
            ReadOnly = true, Tags = new[] { "gameobjects", "ui/uitk", "materials" })]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Object handle or asset path.")]
        [MCPParam("componentType", Description = "Select a unique component on the target GameObject.")]
        [MCPParam("propertyPath", Required = true, Description = "Serialized path, shader key or USS longhand.")]
        [MCPParam("element", Description = "UI Toolkit selector from get_visual_tree or ui_interact. Must match one element.")]
        [MCPParam("path", Description = "UI only: UXML asset path instead of a live UIDocument.")]
        [MCPParam("width", Type = "number", Description = "Offscreen width (default 1280).")]
        [MCPParam("height", Type = "number", Description = "Offscreen height (default 720).")]
        internal static object Explain(Map args)
        {
            string path = ToolRegistry.GetString(args, "propertyPath");
            if (string.IsNullOrWhiteSpace(path)) return ToolError.InvalidArgs("Specify propertyPath.");
            if (args.ContainsKey("element") || args.ContainsKey("path")) return ExplainElement(args, path);
            if (!ObjectRefResolver.TryResolve(args, out var target, out var error)) return error;
            if (args.ContainsKey("componentType"))
            {
                var type = ToolRegistry.FindType(ToolRegistry.GetString(args, "componentType"));
                if (!(target is GameObject go) || type == null || !typeof(Component).IsAssignableFrom(type))
                    return ToolError.InvalidArgs("componentType requires a GameObject and a known component type.");
                var matches = go.GetComponents(type);
                if (matches.Length != 1) return ToolError.InvalidArgs("Expected one matching component. Use its instanceId to disambiguate.");
                target = matches[0];
            }
            if (target is Material material && material.shader != null && material.shader.FindPropertyIndex(path) >= 0)
                return ShaderValue(material, path);
            return Serialized(target, path);
        }

        private static object Serialized(Object target, string path)
        {
            var layers = new List<object>();
            var result = new Map { ["propertyPath"] = path, ["layers"] = layers, ["kind"] = "serialized" };
            var seen = new HashSet<Object>();
            for (var o = target; o != null; )
            {
                if (!seen.Add(o) || layers.Count == 32) { result["truncated"] = true; break; }
                using (var so = new SerializedObject(o))
                using (var prop = so.FindProperty(path))
                {
                    if (prop == null)
                    {
                        if (o == target) return ToolError.InvalidArgs("Unknown propertyPath. Check get_object_data for the serialized names.");
                        result["note"] = "The property does not exist in the next source layer.";
                        break;
                    }
                    var source = o is Component || o is GameObject ? PrefabUtility.GetCorrespondingObjectFromSource(o) : null;
                    var value = ObjectDataTools.SerializeProperty(prop, 0);
                    var layer = new Map {
                        ["object"] = ObjectRefResolver.Describe(o), ["assetPath"] = AssetDatabase.GetAssetPath(o),
                        ["value"] = value, ["prefabOverride"] = prop.prefabOverride
                    };
                    layers.Add(layer);
                    if (o == target) result["resolvedValue"] = value;
                    if ((prop.prefabOverride || source == null) && !result.ContainsKey("source"))
                        result["source"] = layer;
                    o = source;
                }
            }
            if (target is Component component)
            {
                if (component is RectTransform rect && rect.drivenByObject != null)
                    result["layoutDriver"] = ObjectRefResolver.Describe(rect.drivenByObject);
                result["animationModeActive"] = AnimationMode.IsPropertyAnimated(component, path);
                var drivers = new List<object>();
                result["possibleAnimationBindings"] = drivers;
                int inspected = 0;
                foreach (var animator in component.GetComponentsInParent<Animator>(true))
                {
                    if (animator.runtimeAnimatorController == null) continue;
                    string relative = AnimationUtility.CalculateTransformPath(component.transform, animator.transform);
                    foreach (var clip in animator.runtimeAnimatorController.animationClips.Distinct())
                    {
                        if (clip == null) continue;
                        if (++inspected > 64 || drivers.Count >= 32) { result["bindingsTruncated"] = true; return result; }
                        var bindings = AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip));
                        var match = bindings.FirstOrDefault(b => b.path == relative && b.type != null &&
                            b.type.IsAssignableFrom(component.GetType()) && (b.propertyName == path || b.propertyName.StartsWith(path + ".", StringComparison.Ordinal)));
                        if (match.type != null) drivers.Add(new Map {
                            ["clip"] = ObjectRefResolver.Describe(clip), ["animator"] = ObjectRefResolver.Describe(animator),
                            ["enabled"] = animator.isActiveAndEnabled, ["binding"] = match.propertyName
                        });
                    }
                }
            }
            return result;
        }

        private static object ShaderValue(Material m, string path)
        {
            var shader = m.shader;
            int index = shader.FindPropertyIndex(path);
            var kind = shader.GetPropertyType(index);
            object fallback;
            switch (kind)
            {
                case ShaderPropertyType.Texture: fallback = shader.GetPropertyTextureDefaultName(index); break;
                case ShaderPropertyType.Vector:
                case ShaderPropertyType.Color: fallback = shader.GetPropertyDefaultVectorValue(index); break;
                case ShaderPropertyType.Int: fallback = shader.GetPropertyDefaultIntValue(index); break;
                default: fallback = shader.GetPropertyDefaultFloatValue(index); break;
            }
            var layers = new List<object>();
            var result = new Map {
                ["kind"] = "material", ["shader"] = shader.name, ["shaderPath"] = AssetDatabase.GetAssetPath(shader),
                ["propertyPath"] = path, ["shaderDefault"] = WaitConditionEvaluator.ToJsonSafe(fallback), ["layers"] = layers
            };
            for (var layer = m; layer != null; layer = layer.parent)
            {
                if (layers.Count == 32) { result["truncated"] = true; break; }
                object value;
                switch (kind)
                {
                    case ShaderPropertyType.Texture: value = layer.GetTexture(path); break;
                    case ShaderPropertyType.Vector: value = layer.GetVector(path); break;
                    case ShaderPropertyType.Color: value = layer.GetColor(path); break;
                    case ShaderPropertyType.Int: value = layer.GetInteger(path); break;
                    default: value = layer.GetFloat(path); break;
                }
                bool isBase = layer.parent == null;
                bool variantOverride = !isBase && layer.IsPropertyOverriden(path);
                var info = new Map {
                    ["material"] = ObjectRefResolver.Describe(layer), ["value"] = WaitConditionEvaluator.ToJsonSafe(value),
                    ["inherited"] = !isBase && !variantOverride,
                    ["origin"] = isBase ? "baseMaterial" : variantOverride ? "variantOverride" : "parentMaterial"
                };
                if (layer == m) result["resolvedValue"] = info["value"];
                if (isBase)
                {
                    // A base material can expose the shader's default even if it
                    // has no saved entry. Value equality alone proves no authorship.
                    bool? stored = HasSavedProperty(layer, path, kind);
                    info["savedProperty"] = stored;
                    if (!result.ContainsKey("source"))
                    {
                        if (stored == true) result["source"] = info;
                        else result["note"] = "No saved base material value confirmed. Compare the effective value with shaderDefault.";
                    }
                }
                else if (variantOverride && !result.ContainsKey("source")) result["source"] = info;
                layers.Add(info);
            }
            return result;
        }

        private static bool? HasSavedProperty(Material material, string path, ShaderPropertyType type)
        {
            string group;
            switch (type)
            {
                case ShaderPropertyType.Texture: group = "m_TexEnvs"; break;
                case ShaderPropertyType.Int: group = "m_Ints"; break;
                case ShaderPropertyType.Color:
                case ShaderPropertyType.Vector: group = "m_Colors"; break;
                default: group = "m_Floats"; break;
            }
            using (var so = new SerializedObject(material))
            using (var entries = so.FindProperty("m_SavedProperties." + group))
            {
                if (entries == null || !entries.isArray) return null;
                for (int i = 0; i < entries.arraySize; i++)
                {
                    using (var entry = entries.GetArrayElementAtIndex(i))
                    using (var key = entry.FindPropertyRelative("first"))
                    {
                        if (key == null || key.propertyType != SerializedPropertyType.String) return null;
                        if (key.stringValue == path) return true;
                    }
                }
                return false;
            }
        }

        private static object ExplainElement(Map args, string name)
        {
            string selector = ToolRegistry.GetString(args, "element");
            if (string.IsNullOrWhiteSpace(selector)) return ToolError.InvalidArgs("Specify an element selector.");
            VisualElement root;
            var uxml = ToolRegistry.GetString(args, "path");
            UitkPanels.Offscreen panel = null;
            try
            {
                if (args.ContainsKey("path"))
                {
                    if (args.ContainsKey("target") || !(uxml.StartsWith("Assets/") || uxml.StartsWith("Packages/")) ||
                        !uxml.EndsWith(".uxml", StringComparison.OrdinalIgnoreCase) || uxml.Contains("..") || uxml.Contains("\\"))
                        return ToolError.InvalidArgs("Supply one UXML asset path or one live document.");
                    var tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(uxml);
                    if (tree == null) return ToolError.InvalidArgs("Expected an imported UXML asset.");
                    panel = UitkPanels.Offscreen.Create(Mathf.Clamp(ToolRegistry.GetInt(args, "width", 1280), 1, 4096),
                        Mathf.Clamp(ToolRegistry.GetInt(args, "height", 720), 1, 4096), null,
                        UitkPanels.FindProjectTheme() ?? UitkPanels.BuiltinTheme(), Color.clear, out var reason);
                    if (panel == null) return ToolError.NotSupported("Could not lay out the document: " + reason);
                    panel.Load(tree, null);
                    root = panel.Content;
                }
                else
                {
                    if (!ObjectRefResolver.TryResolve(args, out var target, out var error)) return error;
                    var doc = target is GameObject go ? go.GetComponent<UIDocument>() : target as UIDocument;
                    if (doc == null || doc.rootVisualElement == null) return ToolError.InvalidArgs("Select a live UIDocument or supply path.");
                    root = doc.rootVisualElement;
                    uxml = AssetDatabase.GetAssetPath(doc.visualTreeAsset);
                }
                var found = UitkSupport.FindIn(root, selector, out var issue);
                if (issue != null || found.Count != 1)
                    return ToolError.InvalidArgs(issue ?? $"Expected one element, found {found.Count}. Use a path from get_visual_tree.");
                var result = DescribeStyle(found[0], name);
                result["uxml"] = uxml;
                result["element"] = UitkSupport.PathUnder(found[0], root);
                return result;
            }
            finally { panel?.Dispose(); }
        }

        internal static Map DescribeStyle(VisualElement element, string property)
        {
            string key = string.Concat(property.TrimStart('-').Split('-').Select((part, i) =>
                i == 0 || part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part.Substring(1)));
            var prop = typeof(IResolvedStyle).GetProperty(key);
            if (prop == null) return ToolError.InvalidArgs("Unknown resolved style. Use a USS longhand such as width or font-size.");
            var value = prop.GetValue(element.resolvedStyle);
            var layers = new List<object>();
            var result = new Map {
                ["kind"] = "style", ["propertyPath"] = property,
                ["resolvedValue"] = WaitConditionEvaluator.ToJsonSafe(value), ["layers"] = layers,
                ["bounds"] = WaitConditionEvaluator.ToJsonSafe(element.worldBound)
            };
            var parent = element.hierarchy.parent;
            if (parent != null) result["parentLayout"] = UitkStyles.Resolved(parent);
            try
            {
                for (var elementAt = element; elementAt != null; elementAt = elementAt.hierarchy.parent)
                {
                    var inline = typeof(IStyle).GetProperty(key)?.GetValue(elementAt.style);
                    bool hasInline = inline != null && Field(inline, "keyword") is StyleKeyword keyword && keyword != StyleKeyword.Null;
                    if (hasInline)
                        layers.Add(new Map { ["origin"] = "inline", ["value"] = inline.ToString() });
                    if (elementAt.panel != null)
                        layers.AddRange(StyleMatches(elementAt, property));
                    if (layers.Count != 0)
                    {
                        result["source"] = layers[0];
                        if (elementAt != element) result["inheritedFrom"] = elementAt.GetType().Name + "#" + elementAt.name;
                        break;
                    }
                    if (!Inherited.Contains(property)) break;
                }
                if (layers.Count == 0) result["note"] = "No explicit declaration found. Check default styles and parent layout.";
            }
            catch (Exception ex)
            {
                result["incomplete"] = true;
                result["note"] = "Matched rule details unavailable in this Editor: " + ex.GetBaseException().Message;
            }
            return result;
        }

        private static readonly HashSet<string> Inherited = new HashSet<string> {
            "color", "font-size", "letter-spacing", "word-spacing", "white-space", "visibility",
            "-unity-font", "-unity-font-definition", "-unity-text-align", "-unity-font-style", "-unity-paragraph-spacing"
        };

        // Unity's Debugger uses internal matching APIs. Never substitute a home-grown
        // CSS selector parser if the installed Editor has a different interface.
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static object Field(object obj, string key) =>
            obj?.GetType().GetField(key, Any)?.GetValue(obj) ?? obj?.GetType().GetProperty(key, Any)?.GetValue(obj);

        private static List<object> StyleMatches(VisualElement el, string property)
        {
            var assembly = typeof(VisualElement).Assembly;
            var type = assembly.GetType("UnityEngine.UIElements.MatchedRulesExtractor", true);
            Func<StyleSheet, string> path = sheet => AssetDatabase.GetAssetPath(sheet);
            var extractor = Activator.CreateInstance(type, Any, null, new object[] { path }, null);
            type.GetMethod("FindMatchingRules", Any).Invoke(extractor, new object[] { el });
            var matches = Field(extractor, "matchRecords") as IEnumerable;
            if (matches == null) throw new MissingMemberException("matchRecords");
            var read = assembly.GetType("UnityEngine.UIElements.StyleSheets.StyleSheetExtensions")?
                .GetMethod("ReadAsString", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var results = new List<object>();
            foreach (var record in matches)
            {
                var selector = Field(record, "complexSelector");
                var sheet = Field(record, "sheet") as StyleSheet;
                var rule = Field(selector, "rule");
                if (!(Field(rule, "properties") is IEnumerable properties)) throw new MissingMemberException("rule properties");
                foreach (var p in properties)
                {
                    var declaration = Field(p, "name") as string;
                    if (declaration != property && !Expands(declaration, property)) continue;
                    var item = new Map { ["origin"] = "stylesheet", ["assetPath"] = path(sheet),
                        ["selector"] = SelectorText(selector), ["line"] = Field(rule, "line"), ["property"] = declaration };
                    if (read != null && Field(p, "values") is IEnumerable handles)
                    {
                        try { item["value"] = string.Join(" ", handles.Cast<object>().Take(32).Select(h => read.Invoke(null, new object[] { sheet, h })?.ToString())); }
                        catch (TargetInvocationException) { item["valueUnavailable"] = true; }
                    }
                    results.Add(item);
                }
            }
            // Unity's matchRecords are in cascade order, from least to most specific.
            results.Reverse();
            return results;
        }

        private static string SelectorText(object selector)
        {
            if (!(Field(selector, "selectors") is IEnumerable segments)) return selector.ToString();
            var text = new System.Text.StringBuilder();
            foreach (var segment in segments)
            {
                if (text.Length != 0) text.Append(Field(segment, "previousRelationship")?.ToString() == "Child" ? " > " : " ");
                if (!(Field(segment, "parts") is IEnumerable parts)) return selector.ToString();
                foreach (var part in parts)
                {
                    switch (Field(part, "type")?.ToString())
                    {
                        case "Class": text.Append('.'); break;
                        case "ID": text.Append('#'); break;
                        case "PseudoClass": text.Append(':'); break;
                        case "Wildcard": text.Append('*'); continue;
                        case "Type": break;
                        default: return selector.ToString();
                    }
                    text.Append(Field(part, "value"));
                }
            }
            return text.ToString();
        }

        private static bool Expands(string declaration, string property)
        {
            if (declaration == null) return false;
            var debug = typeof(VisualElement).Assembly.GetType("UnityEngine.UIElements.StyleDebug");
            var expand = debug?.GetMethod("GetLonghandPropertyNames", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                null, new[] { typeof(string) }, null);
            return expand?.Invoke(null, new object[] { declaration }) is string[] names && names.Contains(property);
        }
    }
}
#endif
