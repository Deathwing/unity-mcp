// VfxExposedParameters — the exposed-parameter model behind manage_vfx_graph's
// list_exposed / set_exposed / reset_exposed.
//
// Source of truth is the graph's editor model (VFXGraph.m_ParameterInfo — the
// same list the VisualEffect inspector draws), NOT the compiled runtime sheet
// (VisualEffectAsset.GetExposedProperties). The runtime sheet only exists once
// the graph compiled, and VFX Graph compiles only while URP/HDRP is the ACTIVE
// pipeline: in a project with the package but no pipeline asset assigned (or
// right after a copy) GetExposedProperties returns nothing although the graph
// exposes parameters. m_ParameterInfo is serialized in the .vfx itself, so it
// is available immediately after import, without compiling.
//
// m_ParameterInfo is a flat pre-order list: categories (no realType, no
// sheetType), leaves (sheetType = the VisualEffect property-sheet field such as
// m_Vector3f, path = the sheet / runtime name) and struct "space" types (AABox,
// Sphere, TCone, Transform, Position, Direction, Vector …: realType but no
// sheetType, descendantCount = direct children). VFX flattens a struct into its
// leaves named "<exposed name>_<field>[_<sub field>…]" — e.g. an AABox exposed
// as "Bounds" is set through "Bounds_center" and "Bounds_size" (Vector3s).
//
// The tree building, default-value parsing, name lookup and struct flattening
// are pure (no VFX package needed) so they are unit-tested directly.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>One exposed parameter (root) or one of its struct fields.</summary>
    internal sealed class VfxParam
    {
        public string Name;       // exposed name (root) or field name (child)
        public string Path;       // property-sheet / runtime name for leaves; flattened prefix for structs
        public string RealType;   // "Single", "Vector3", "AABox", "Texture2D" …
        public string Sheet;      // "m_Vector3f" … ; null for structs
        public string DefaultJson;
        public string Category;
        public string Tooltip;
        public int Space = -1;
        public bool Spaceable;
        public float Min = float.NegativeInfinity, Max = float.PositiveInfinity;
        public List<string> EnumValues;
        public VfxParam Parent;
        public readonly List<VfxParam> Children = new List<VfxParam>();

        public bool IsLeaf => !string.IsNullOrEmpty(Sheet);

        public IEnumerable<VfxParam> Leaves()
        {
            if (IsLeaf) { yield return this; yield break; }
            foreach (var c in Children)
                foreach (var l in c.Leaves()) yield return l;
        }

        public IEnumerable<VfxParam> SelfAndDescendants()
        {
            yield return this;
            foreach (var c in Children)
                foreach (var d in c.SelfAndDescendants()) yield return d;
        }
    }

    internal static class VfxExposedParameters
    {
        /// <summary>One m_ParameterInfo entry as serialized.</summary>
        internal struct RawInfo
        {
            public string name, path, realType, sheetType, defaultJson, tooltip;
            public int descendantCount, space;
            public bool spaceable;
            public float min, max;
            public List<string> enumValues;
        }

        // ── tree ──────────────────────────────────────────────────────

        /// <summary>Rebuilds the parameter tree from the flat pre-order list (categories become VfxParam.Category).</summary>
        internal static List<VfxParam> BuildTree(IList<RawInfo> flat)
        {
            var roots = new List<VfxParam>();
            string category = null;
            var i = 0;
            while (i < flat.Count)
            {
                var e = flat[i];
                if (string.IsNullOrEmpty(e.sheetType) && string.IsNullOrEmpty(e.realType))
                {
                    category = string.IsNullOrEmpty(e.name) ? null : e.name;
                    i++;
                    continue;
                }
                var node = Read(flat, ref i, null);
                node.Category = category;
                roots.Add(node);
            }
            return roots;
        }

        private static VfxParam Read(IList<RawInfo> flat, ref int i, VfxParam parent)
        {
            var e = flat[i++];
            var p = new VfxParam
            {
                Name = e.name,
                Path = string.IsNullOrEmpty(e.path) ? e.name : e.path,
                RealType = e.realType,
                Sheet = string.IsNullOrEmpty(e.sheetType) ? null : e.sheetType,
                DefaultJson = e.defaultJson,
                Tooltip = string.IsNullOrEmpty(e.tooltip) ? null : e.tooltip,
                Space = e.space,
                Spaceable = e.spaceable,
                Min = e.min,
                Max = e.max,
                EnumValues = e.enumValues != null && e.enumValues.Count > 0 ? e.enumValues : null,
                Parent = parent
            };
            if (!p.IsLeaf)
            {
                for (var c = 0; c < e.descendantCount && i < flat.Count; c++)
                    p.Children.Add(Read(flat, ref i, p));
            }
            return p;
        }

        /// <summary>"Single" → "float", "Int32" → "int", "UInt32" → "uint", "Boolean" → "bool"; others unchanged.</summary>
        internal static string FriendlyType(string realType)
        {
            switch (realType)
            {
                case "Single": return "float";
                case "Int32": return "int";
                case "UInt32": return "uint";
                case "Boolean": return "bool";
                default: return string.IsNullOrEmpty(realType) ? "?" : realType;
            }
        }

        internal static string SpaceName(int space) => space == 0 ? "Local" : space == 1 ? "World" : null;

        // ── lookup ────────────────────────────────────────────────────

        /// <summary>
        /// Resolves a set_exposed / reset_exposed key: an exposed name, a flattened
        /// path ("Bounds_size", "Cone_transform"), the same with '.' separators
        /// ("Bounds.size"), each exact first, then case-insensitively.
        /// </summary>
        internal static VfxParam Find(List<VfxParam> roots, string key, out string didYouMean)
        {
            didYouMean = null;
            if (string.IsNullOrEmpty(key)) return null;
            var all = roots.SelectMany(r => r.SelfAndDescendants()).ToList();
            var dotted = key.Replace('.', '_');
            foreach (var cmp in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
            {
                var hit = roots.FirstOrDefault(r => string.Equals(r.Name, key, cmp))
                       ?? all.FirstOrDefault(n => string.Equals(n.Path, key, cmp))
                       ?? all.FirstOrDefault(n => string.Equals(n.Path, dotted, cmp));
                if (hit != null) return hit;
            }
            didYouMean = StringSuggest.Closest(key, Keys(roots));
            return null;
        }

        /// <summary>Every name set_exposed accepts: root names plus every flattened path.</summary>
        internal static List<string> Keys(List<VfxParam> roots) =>
            roots.SelectMany(r => r.SelfAndDescendants()).Select(n => n.Parent == null ? n.Name : n.Path).Distinct().ToList();

        /// <summary>
        /// Expands a value for <paramref name="p"/> into leaf assignments. A struct takes an
        /// object of its fields ({center:[x,y,z], size:[x,y,z]}, nested for nested structs,
        /// partial allowed); a struct with a single leaf (Position, Direction, Vector) also
        /// takes that leaf's value directly.
        /// </summary>
        internal static bool TryFlatten(VfxParam p, object value, List<KeyValuePair<VfxParam, object>> leaves, out string error)
        {
            error = null;
            if (p.IsLeaf)
            {
                leaves.Add(new KeyValuePair<VfxParam, object>(p, value));
                return true;
            }
            if (value is Dictionary<string, object> d)
            {
                if (d.Count == 0)
                {
                    error = $"{FriendlyType(p.RealType)} '{p.Path}' expects an object with any of: {string.Join(", ", p.Children.Select(c => c.Name))}.";
                    return false;
                }
                foreach (var kv in d)
                {
                    var child = p.Children.FirstOrDefault(c => c.Name == kv.Key)
                             ?? p.Children.FirstOrDefault(c => string.Equals(c.Name, kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (child == null)
                    {
                        var guess = StringSuggest.Closest(kv.Key, p.Children.Select(c => c.Name));
                        error = $"{FriendlyType(p.RealType)} '{p.Path}' has no field '{kv.Key}'" + (guess != null ? $" — did you mean '{guess}'?" : "") +
                                $" Fields: {string.Join(", ", p.Children.Select(c => c.Name + " (" + FriendlyType(c.RealType) + ")"))}.";
                        return false;
                    }
                    if (!TryFlatten(child, kv.Value, leaves, out error)) return false;
                }
                return true;
            }
            var only = p.Leaves().ToList();
            if (only.Count == 1)
            {
                leaves.Add(new KeyValuePair<VfxParam, object>(only[0], value));
                return true;
            }
            error = $"{FriendlyType(p.RealType)} '{p.Path}' expects an object of its fields, e.g. {Example(p)}.";
            return false;
        }

        private static string Example(VfxParam p) =>
            "{" + string.Join(", ", p.Children.Select(c => c.Name + ":" + (c.IsLeaf ? ExampleLeaf(c.RealType) : Example(c)))) + "}";

        private static string ExampleLeaf(string realType)
        {
            switch (realType)
            {
                case "Vector2": return "[x,y]";
                case "Vector3": return "[x,y,z]";
                case "Vector4": return "[x,y,z,w]";
                case "Color": return "\"#RRGGBB\"";
                case "Boolean": return "true";
                default: return "1";
            }
        }

        // ── values ────────────────────────────────────────────────────

        internal static double R(float f) => Math.Round(f, 5);

        /// <summary>
        /// The JSON-friendly value of a serialized default (VFXSerializableObject text):
        /// numbers/bools, vectors and colors as [x,y,z(,w)] lists, gradients and curves in
        /// CurveValues' shapes, object references as {name,type,assetPath}.
        /// </summary>
        internal static object ParseDefault(string sheet, string realType, string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                switch (sheet)
                {
                    case "m_Float":
                        return double.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? (object)Math.Round(f, 5) : json;
                    case "m_Int":
                    case "m_Uint":
                        return long.TryParse(json, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? (object)l : json;
                    case "m_Bool":
                        return bool.TryParse(json, out var b) ? (object)b : json;
                    case "m_Vector2f":
                    case "m_Vector3f":
                    case "m_Vector4f":
                        {
                            if (!(MiniJSON.Deserialize(json) is Dictionary<string, object> v)) return json;
                            var keys = realType == "Color" || v.ContainsKey("r") ? new[] { "r", "g", "b", "a" }
                                     : sheet == "m_Vector2f" ? new[] { "x", "y" }
                                     : sheet == "m_Vector3f" ? new[] { "x", "y", "z" } : new[] { "x", "y", "z", "w" };
                            var list = new List<object>();
                            foreach (var k in keys)
                                list.Add(v.TryGetValue(k, out var n) && SerializedEdit.TryDouble(n, out var dn) ? Math.Round(dn, 5) : 0.0);
                            return list;
                        }
                    case "m_Gradient":
                        {
                            var g = ParseGradient(json);
                            return g != null ? (object)CurveValues.GradientToJson(g) : json;
                        }
                    case "m_AnimationCurve":
                        {
                            var c = ParseCurve(json);
                            return c != null ? (object)CurveValues.CurveToJson(c) : json;
                        }
                    case "m_NamedObject":
                        return ParseObjectRef(json);
                    default:
                        return MiniJSON.Deserialize(json) ?? json;
                }
            }
            catch (Exception)
            {
                return json;
            }
        }

        private static float F(Dictionary<string, object> d, string key, float fallback = 0f) =>
            d != null && d.TryGetValue(key, out var v) && SerializedEdit.TryDouble(v, out var x) ? (float)x : fallback;

        internal static Gradient ParseGradient(string json)
        {
            if (!(MiniJSON.Deserialize(json) is Dictionary<string, object> d)) return null;
            var colors = (d.TryGetValue("colorKeys", out var ck) ? ck as List<object> : null) ?? new List<object>();
            var alphas = (d.TryGetValue("alphaKeys", out var ak) ? ak as List<object> : null) ?? new List<object>();
            var g = new Gradient();
            var mode = (int)F(d, "gradientMode");
            if (Enum.IsDefined(typeof(GradientMode), mode)) g.mode = (GradientMode)mode;
            g.SetKeys(
                colors.OfType<Dictionary<string, object>>().Select(k =>
                {
                    var c = k.TryGetValue("color", out var cv) ? cv as Dictionary<string, object> : null;
                    return new GradientColorKey(new Color(F(c, "r"), F(c, "g"), F(c, "b"), F(c, "a", 1f)), F(k, "time"));
                }).ToArray(),
                alphas.OfType<Dictionary<string, object>>().Select(k => new GradientAlphaKey(F(k, "alpha", 1f), F(k, "time"))).ToArray());
            return g;
        }

        internal static AnimationCurve ParseCurve(string json)
        {
            if (!(MiniJSON.Deserialize(json) is Dictionary<string, object> d)) return null;
            var frames = (d.TryGetValue("frames", out var fr) ? fr as List<object> : null) ?? new List<object>();
            var curve = new AnimationCurve(frames.OfType<Dictionary<string, object>>()
                .Select(k => new Keyframe(F(k, "time"), F(k, "value"), F(k, "inTangent"), F(k, "outTangent"))).ToArray());
            var pre = (int)F(d, "preWrapMode", (int)WrapMode.ClampForever);
            var post = (int)F(d, "postWrapMode", (int)WrapMode.ClampForever);
            if (Enum.IsDefined(typeof(WrapMode), pre)) curve.preWrapMode = (WrapMode)pre;
            if (Enum.IsDefined(typeof(WrapMode), post)) curve.postWrapMode = (WrapMode)post;
            return curve;
        }

        private static object ParseObjectRef(string json)
        {
            if (!(MiniJSON.Deserialize(json) is Dictionary<string, object> d) || !(d.TryGetValue("obj", out var o) && o is Dictionary<string, object> obj)) return json;
            var guid = obj.TryGetValue("guid", out var g) ? g as string : null;
            if (string.IsNullOrEmpty(guid)) return null;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return new Dictionary<string, object> { { "missing", true }, { "guid", guid } };
            long fileId = obj.TryGetValue("fileID", out var fid) && SerializedEdit.TryLong(fid, out var fl) ? fl : 0;
            UnityEngine.Object asset = null;
            foreach (var a in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                if (a != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(a, out string _, out long local) && local == fileId) { asset = a; break; }
            }
            if (asset == null) asset = AssetDatabase.LoadMainAssetAtPath(path);
            return asset == null ? (object)new Dictionary<string, object> { { "assetPath", path } } : Ref(asset);
        }

        internal static Dictionary<string, object> Ref(UnityEngine.Object o)
        {
            var d = new Dictionary<string, object> { { "name", o.name }, { "type", o.GetType().Name } };
            var p = AssetDatabase.GetAssetPath(o);
            if (!string.IsNullOrEmpty(p)) d["assetPath"] = p;
            return d;
        }

        /// <summary>The value of a VisualEffect property-sheet entry's m_Value in the same shapes as ParseDefault.</summary>
        internal static object ReadSheetValue(SerializedProperty valueProp, string realType)
        {
            if (valueProp == null) return null;
            switch (valueProp.propertyType)
            {
                case SerializedPropertyType.Float: return R(valueProp.floatValue);
                case SerializedPropertyType.Integer: return valueProp.longValue;
                case SerializedPropertyType.Boolean: return valueProp.boolValue;
                case SerializedPropertyType.Vector2: { var v = valueProp.vector2Value; return new List<object> { R(v.x), R(v.y) }; }
                case SerializedPropertyType.Vector3: { var v = valueProp.vector3Value; return new List<object> { R(v.x), R(v.y), R(v.z) }; }
                case SerializedPropertyType.Vector4: { var v = valueProp.vector4Value; return new List<object> { R(v.x), R(v.y), R(v.z), R(v.w) }; }
                case SerializedPropertyType.Color: { var c = valueProp.colorValue; return new List<object> { R(c.r), R(c.g), R(c.b), R(c.a) }; }
                case SerializedPropertyType.AnimationCurve: return CurveValues.CurveToJson(valueProp.animationCurveValue);
                case SerializedPropertyType.Gradient: return CurveValues.GradientToJson(CurveValues.GetGradient(valueProp));
                case SerializedPropertyType.ObjectReference: return valueProp.objectReferenceValue == null ? null : Ref(valueProp.objectReferenceValue);
                default: return SerializedEdit.Snapshot(valueProp);
            }
        }

        /// <summary>Converts agent input to what SerializedEdit.TryAssign expects for the leaf's sheet field.</summary>
        internal static bool TryConvertLeaf(VfxParam leaf, object value, out object converted, out string error)
        {
            converted = value;
            error = null;
            if (leaf.Sheet == "m_Vector4f")
            {
                if (value is string || (value is Dictionary<string, object> cd && cd.Keys.Any(k => k == "r" || k == "g" || k == "b")))
                {
                    if (!SerializedEdit.TryColor(value, Color.white, out var c, out error)) return false;
                    converted = new List<object> { (double)c.r, (double)c.g, (double)c.b, (double)c.a };
                }
                return true;
            }
            if (leaf.Sheet == "m_Vector3f" && value is string)
            {
                // A color given to a Vector3 (VFX colors are often exposed as Vector3).
                if (!SerializedEdit.TryColor(value, Color.white, out var c, out error)) return false;
                converted = new List<object> { (double)c.r, (double)c.g, (double)c.b };
            }
            return true;
        }

        /// <summary>
        /// A property-sheet entry just appended with arraySize++ (which copies the previous
        /// entry): zero its value — colors get alpha 1 (a Color set as [r,g,b] must not end
        /// up transparent) — and clear the override flag until the caller assigns it.
        /// </summary>
        internal static void ResetFreshEntry(SerializedProperty entry, string realType)
        {
            if (entry == null) return;
            var ov = entry.FindPropertyRelative("m_Overridden");
            if (ov != null) ov.boolValue = false;
            var v = entry.FindPropertyRelative("m_Value");
            if (v == null) return;
            switch (v.propertyType)
            {
                case SerializedPropertyType.Float: v.floatValue = 0f; break;
                case SerializedPropertyType.Integer: v.longValue = 0; break;
                case SerializedPropertyType.Boolean: v.boolValue = false; break;
                case SerializedPropertyType.Vector2: v.vector2Value = Vector2.zero; break;
                case SerializedPropertyType.Vector3: v.vector3Value = Vector3.zero; break;
                case SerializedPropertyType.Vector4: v.vector4Value = realType == "Color" ? new Vector4(0f, 0f, 0f, 1f) : Vector4.zero; break;
                case SerializedPropertyType.Color: v.colorValue = new Color(0f, 0f, 0f, 1f); break;
                case SerializedPropertyType.AnimationCurve: v.animationCurveValue = new AnimationCurve(); break;
                case SerializedPropertyType.Gradient: CurveValues.SetGradient(v, new Gradient()); break;
                case SerializedPropertyType.ObjectReference: v.objectReferenceValue = null; break;
            }
        }

        /// <summary>The UnityEngine.Object type an object-typed exposed parameter takes ("Texture2D" → Texture2D), or null.</summary>
        internal static Type ObjectTypeFor(string realType)
        {
            if (string.IsNullOrEmpty(realType)) return null;
            switch (realType)
            {
                case "Texture2D": return typeof(Texture2D);
                case "Texture3D": return typeof(Texture3D);
                case "Cubemap": return typeof(Cubemap);
                case "Texture2DArray": return typeof(Texture2DArray);
                case "CubemapArray": return typeof(CubemapArray);
                case "Texture": return typeof(Texture);
                case "Mesh": return typeof(Mesh);
            }
            var hits = TypeCache.GetTypesDerivedFrom<UnityEngine.Object>().Where(t => t.Name == realType || t.FullName == realType).ToList();
            return hits.Count == 1 ? hits[0] : null;
        }

        /// <summary>
        /// An object reference written to a VFX sheet (typed PPtr&lt;Object&gt;, so Unity accepts
        /// anything) must match the parameter's type: a Material in a Texture2D slot is
        /// refused. True for non-object values and unknown types.
        /// </summary>
        internal static bool CheckObjectType(SerializedProperty valueProp, Type expected, out string error)
        {
            error = null;
            if (valueProp == null || valueProp.propertyType != SerializedPropertyType.ObjectReference || expected == null) return true;
            var o = valueProp.objectReferenceValue;
            if (o == null || expected.IsInstanceOfType(o)) return true;
            // An asset path to a texture's main asset may have sub-assets of the right type.
            var adapted = SerializedEdit.Adapt(o, new List<Type> { expected });
            if (adapted != null && expected.IsInstanceOfType(adapted))
            {
                valueProp.objectReferenceValue = adapted;
                return true;
            }
            error = $"expects a {expected.Name}; '{o.name}' is a {o.GetType().Name}.";
            return false;
        }

        // ── reading the graph ─────────────────────────────────────────

        private static Type s_ResourceType;
        private static bool s_ResourceTypeSearched;

        private static Type ResourceType()
        {
            if (s_ResourceTypeSearched) return s_ResourceType;
            s_ResourceTypeSearched = true;
            s_ResourceType = Type.GetType("UnityEditor.VFX.VisualEffectResource, UnityEditor.VFXModule");
            if (s_ResourceType == null)
            {
                foreach (var asm in ToolRegistry.LoadedAssemblies())
                {
                    s_ResourceType = asm.GetType("UnityEditor.VFX.VisualEffectResource", false);
                    if (s_ResourceType != null) break;
                }
            }
            return s_ResourceType;
        }

        /// <summary>The graph model (UnityEditor.VFX.VFXGraph) of a .vfx asset, or null (not a source asset, or the editor API is unavailable).</summary>
        internal static UnityEngine.Object GraphObject(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return null;
            var t = ResourceType();
            if (t == null) return null;
            try
            {
                var resource = t.GetMethod("GetResourceAtPath", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(string) }, null)?.Invoke(null, new object[] { assetPath });
                if (resource == null) return null;
                return t.GetProperty("graph", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(resource) as UnityEngine.Object;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The exposed parameters of the .vfx at <paramref name="assetPath"/> from its graph model.
        /// False when the graph model is unavailable (caller falls back to the compiled sheet).
        /// </summary>
        internal static bool TryRead(string assetPath, out List<VfxParam> roots)
        {
            roots = null;
            var graph = GraphObject(assetPath);
            if (graph == null) return false;
            var raw = ReadRaw(graph);
            if (raw == null) return false;
            if (raw.Count == 0)
            {
                // Never built (old graph never opened since the field was added): build it like the inspector does.
                try
                {
                    graph.GetType().GetMethod("BuildParameterInfo", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)?.Invoke(graph, null);
                    raw = ReadRaw(graph) ?? raw;
                }
                catch (Exception)
                {
                    // keep the empty list
                }
            }
            roots = BuildTree(raw);
            return true;
        }

        private static List<RawInfo> ReadRaw(UnityEngine.Object graph)
        {
            var so = new SerializedObject(graph);
            var arr = so.FindProperty("m_ParameterInfo");
            if (arr == null || !arr.isArray) return null;
            var list = new List<RawInfo>(arr.arraySize);
            for (var i = 0; i < arr.arraySize; i++)
            {
                var e = arr.GetArrayElementAtIndex(i);
                var info = new RawInfo
                {
                    name = Str(e, "name"),
                    path = Str(e, "path"),
                    realType = Str(e, "realType"),
                    sheetType = Str(e, "sheetType"),
                    tooltip = Str(e, "tooltip"),
                    defaultJson = Str(e, "defaultValue.m_SerializableObject"),
                    descendantCount = e.FindPropertyRelative("descendantCount")?.intValue ?? 0,
                    space = e.FindPropertyRelative("space")?.intValue ?? -1,
                    spaceable = e.FindPropertyRelative("spaceable")?.boolValue ?? false,
                    min = e.FindPropertyRelative("min")?.floatValue ?? float.NegativeInfinity,
                    max = e.FindPropertyRelative("max")?.floatValue ?? float.PositiveInfinity
                };
                var ev = e.FindPropertyRelative("enumValues");
                if (ev != null && ev.isArray && ev.arraySize > 0)
                {
                    info.enumValues = new List<string>();
                    for (var k = 0; k < ev.arraySize; k++) info.enumValues.Add(ev.GetArrayElementAtIndex(k).stringValue);
                }
                list.Add(info);
            }
            return list;
        }

        private static string Str(SerializedProperty e, string rel) => e.FindPropertyRelative(rel)?.stringValue;
    }
}

#endif
