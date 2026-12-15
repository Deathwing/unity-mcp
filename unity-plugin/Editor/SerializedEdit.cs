// SerializedEdit — the one place that turns agent-supplied JSON values into
// SerializedProperty writes. Shared by manage_gameobject set_properties,
// manage_prefab edit_contents / create_variant and manage_scriptable_object,
// so every tool coerces values, resolves property paths, reports
// did-you-mean and resolves object references the same way.
//
//   property keys  exact propertyPath ("m_Mass", "items.Array.data[2]"),
//                  inspector-style field names ("mass" → "m_Mass"),
//                  bracket indices ("items[2]" → "items.Array.data[2]") and
//                  "items.Array.size" (applied before element writes so an
//                  array can be grown and filled in one call).
//   values         numbers/bools/strings; enums by name or numeric value;
//                  AnimationCurve / Gradient / particle MinMaxCurve /
//                  MinMaxGradient in CurveValues' compact forms;
//                  vectors/quaternions/colors/rects as {x,y,…} or [..]
//                  (partial objects keep the other components); colors also
//                  as "#RRGGBB(AA)"; nested structs as objects; arrays as
//                  lists (resized to fit); object references as any
//                  ObjectRefResolver handle (asset path, guid, globalId,
//                  instanceId, hierarchy path) or null. A GameObject handle
//                  given to a Component field yields that component; an asset
//                  path given to a sub-asset field (Sprite, Mesh) yields the
//                  matching sub-asset.
//
// Nothing here calls ApplyModifiedProperties: the caller decides between
// Undo-tracked apply, apply-without-undo (isolated prefab contents) and
// discarding (dryRun).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>
    /// Context-specific object-reference resolution tried before the global
    /// handle resolver (e.g. {prefabPath:"Child"} inside prefab contents).
    /// Returns null with a null error when the value is not its concern.
    /// </summary>
    internal delegate UnityEngine.Object LocalReferenceResolver(object value, out string error);

    internal static class SerializedEdit
    {
        private const int SnapshotArrayLimit = 20;
        private const int MaxListedPaths = 40;

        private static readonly Regex BracketIndex = new Regex(@"\[(\d+)\]", RegexOptions.Compiled);
        private static readonly Regex ArrayElement = new Regex(@"^(.*)\.Array\.data\[(\d+)\]", RegexOptions.Compiled);
        private static readonly Regex PPtr = new Regex(@"^PPtr<\$?(.+)>$", RegexOptions.Compiled);

        // ── Property lookup ───────────────────────────────────────────

        /// <summary>Find a property by exact path, bracket-index shorthand, m_ field convention or "x.size".</summary>
        public static SerializedProperty FindProperty(SerializedObject so, string key)
        {
            if (so == null || string.IsNullOrEmpty(key)) return null;
            var p = so.FindProperty(key);
            if (p != null) return p;

            var normalized = NormalizePath(key);
            if (!string.Equals(normalized, key, StringComparison.Ordinal))
            {
                p = so.FindProperty(normalized);
                if (p != null) return p;
            }

            var mPrefixed = WithMPrefix(normalized);
            if (mPrefixed != null)
            {
                p = so.FindProperty(mPrefixed);
                if (p != null) return p;
            }

            // "items.size" / "items.Count" / "items.Length" → "items.Array.size"
            foreach (var suffix in new[] { ".size", ".Count", ".Length", ".count", ".length" })
            {
                if (!normalized.EndsWith(suffix, StringComparison.Ordinal)) continue;
                var arrayKey = normalized.Substring(0, normalized.Length - suffix.Length);
                var arr = so.FindProperty(arrayKey) ?? (WithMPrefix(arrayKey) is string m ? so.FindProperty(m) : null);
                if (arr != null && arr.isArray && arr.propertyType == SerializedPropertyType.Generic)
                    return so.FindProperty(arr.propertyPath + ".Array.size");
            }
            return null;
        }

        /// <summary>Child of a struct property by field name (m_ convention honoured).</summary>
        public static SerializedProperty FindRelative(SerializedProperty parent, string key)
        {
            var p = parent.FindPropertyRelative(key);
            if (p != null) return p;
            var normalized = NormalizePath(key);
            p = parent.FindPropertyRelative(normalized);
            if (p != null) return p;
            var m = WithMPrefix(normalized);
            return m != null ? parent.FindPropertyRelative(m) : null;
        }

        /// <summary>"items[2].name" → "items.Array.data[2].name" (already-canonical paths are returned unchanged).</summary>
        public static string NormalizePath(string key)
        {
            if (string.IsNullOrEmpty(key) || key.IndexOf(".Array.data[", StringComparison.Ordinal) >= 0) return key;
            return BracketIndex.Replace(key, ".Array.data[$1]");
        }

        private static string WithMPrefix(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("m_", StringComparison.Ordinal)) return null;
            var dot = path.IndexOf('.');
            var head = dot < 0 ? path : path.Substring(0, dot);
            var tail = dot < 0 ? "" : path.Substring(dot);
            if (head.Length == 0) return null;
            return "m_" + char.ToUpperInvariant(head[0]) + head.Substring(1) + tail;
        }

        private static bool IsSizeKey(string key) =>
            key.EndsWith(".Array.size", StringComparison.Ordinal) || key.EndsWith(".size", StringComparison.Ordinal) ||
            key.EndsWith(".Count", StringComparison.Ordinal) || key.EndsWith(".Length", StringComparison.Ordinal);

        /// <summary>Visible property paths (arrays contribute "x.Array.size", not their elements), capped.</summary>
        public static List<string> PropertyPaths(SerializedObject so, int cap = 400)
        {
            var paths = new List<string>();
            if (so == null) return paths;
            var it = so.GetIterator();
            var enter = true;
            while (paths.Count < cap && it.NextVisible(enter))
            {
                paths.Add(it.propertyPath);
                if (it.propertyType == SerializedPropertyType.Generic && it.isArray)
                {
                    paths.Add(it.propertyPath + ".Array.size");
                    enter = false;
                }
                else
                {
                    enter = it.propertyType == SerializedPropertyType.Generic && it.hasVisibleChildren && it.depth < 3;
                }
            }
            return paths;
        }

        /// <summary>Problem entry for a key that matched no property: did-you-mean over real paths (and their m_-less aliases).</summary>
        public static Dictionary<string, object> UnknownProperty(SerializedObject so, string key)
        {
            var problem = new Dictionary<string, object> { { "property", key } };
            var normalized = NormalizePath(key);
            var element = ArrayElement.Match(normalized);
            if (element.Success)
            {
                var arr = FindProperty(so, element.Groups[1].Value);
                if (arr != null && arr.isArray)
                {
                    problem["error"] = $"index {element.Groups[2].Value} is out of range for '{arr.propertyPath}' (size {arr.arraySize}).";
                    problem["suggestion"] = $"Grow it first with '{arr.propertyPath}.Array.size' in the same call, or pass the whole array as a list to '{arr.propertyPath}'.";
                    problem["arraySize"] = arr.arraySize;
                    return problem;
                }
            }

            var paths = PropertyPaths(so);
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in paths)
            {
                aliases[p] = p;
                if (p.StartsWith("m_", StringComparison.Ordinal) && p.Length > 2)
                {
                    var alias = char.ToLowerInvariant(p[2]) + p.Substring(3);
                    if (!aliases.ContainsKey(alias)) aliases[alias] = p;
                }
            }
            var guess = StringSuggest.Closest(key, aliases.Keys);
            var didYouMean = guess != null ? aliases[guess] : null;
            problem["error"] = $"no serialized property '{key}' on {DescribeTarget(so)}" + (didYouMean != null ? $" — did you mean '{didYouMean}'?" : ".");
            if (didYouMean != null) problem["didYouMean"] = didYouMean;
            problem["validPaths"] = paths.Take(MaxListedPaths).Cast<object>().ToList();
            problem["suggestion"] = "Use an exact propertyPath (get_object_data lists them) or the field name.";
            return problem;
        }

        private static string DescribeTarget(SerializedObject so)
        {
            var t = so?.targetObject;
            return t == null ? "the target" : $"{t.GetType().Name} '{t.name}'";
        }

        // ── Batch apply ───────────────────────────────────────────────

        /// <summary>
        /// Assign every key of <paramref name="properties"/> on <paramref name="so"/>
        /// (array-size keys first). Records {property, propertyPath, before, after}
        /// per success and a problem per failure; true when there were no problems.
        /// Does NOT apply the SerializedObject.
        /// </summary>
        public static bool TryApply(SerializedObject so, Dictionary<string, object> properties,
            List<object> changes, List<object> problems, LocalReferenceResolver local = null)
        {
            if (properties == null) return true;
            var ordered = properties.Where(kv => IsSizeKey(kv.Key)).Concat(properties.Where(kv => !IsSizeKey(kv.Key))).ToList();
            foreach (var kv in ordered)
            {
                var prop = FindProperty(so, kv.Key);
                if (prop == null)
                {
                    problems.Add(UnknownProperty(so, kv.Key));
                    continue;
                }
                var before = Snapshot(prop);
                if (!TryAssign(prop, kv.Value, out var error, local))
                {
                    problems.Add(new Dictionary<string, object>
                    {
                        { "property", kv.Key },
                        { "propertyPath", prop.propertyPath },
                        { "propertyType", prop.propertyType.ToString() },
                        { "error", error }
                    });
                    continue;
                }
                changes.Add(new Dictionary<string, object>
                {
                    { "property", kv.Key },
                    { "propertyPath", prop.propertyPath },
                    { "before", before },
                    { "after", Snapshot(prop) }
                });
            }
            return problems.Count == 0;
        }

        /// <summary>One-line summary of TryApply problems for an error message.</summary>
        public static string Summarize(List<object> problems)
        {
            var parts = new List<string>();
            foreach (var p in problems.OfType<Dictionary<string, object>>())
            {
                var key = p.TryGetValue("property", out var k) ? k?.ToString() : "?";
                var err = p.TryGetValue("error", out var e) ? e?.ToString() : "";
                parts.Add($"'{key}': {err}");
            }
            return string.Join("; ", parts);
        }

        /// <summary>JSON-friendly value of a property for before/after reporting (large arrays summarized).</summary>
        public static object Snapshot(SerializedProperty prop)
        {
            try
            {
                if (prop.propertyType == SerializedPropertyType.Generic && prop.isArray && prop.arraySize > SnapshotArrayLimit)
                    return new Dictionary<string, object> { { "arraySize", prop.arraySize } };
                return ToolRegistry.SerializedPropertyToValue(prop.Copy());
            }
            catch (Exception ex)
            {
                return "<unreadable: " + ex.Message + ">";
            }
        }

        // ── Single assignment ─────────────────────────────────────────

        public static bool TryAssign(SerializedProperty prop, object value, out string error, LocalReferenceResolver local = null)
        {
            error = null;
            try
            {
                switch (prop.propertyType)
                {
                    case SerializedPropertyType.Integer:
                        return TryAssignInteger(prop, value, out error);
                    case SerializedPropertyType.ArraySize:
                        {
                            if (!TryLong(value, out var size) || size < 0 || size > 100000) return Fail(out error, "expects an array size (0–100000)", value);
                            prop.intValue = (int)size;
                            return true;
                        }
                    case SerializedPropertyType.Boolean:
                        {
                            if (!TryBool(value, out var b)) return Fail(out error, "expects a boolean", value);
                            prop.boolValue = b;
                            return true;
                        }
                    case SerializedPropertyType.Float:
                        {
                            if (!TryDouble(value, out var d)) return Fail(out error, "expects a number", value);
                            if (prop.type == "double") prop.doubleValue = d; else prop.floatValue = (float)d;
                            return true;
                        }
                    case SerializedPropertyType.String:
                        {
                            if (value is Dictionary<string, object> || value is List<object>) return Fail(out error, "expects a string", value);
                            prop.stringValue = value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture);
                            return true;
                        }
                    case SerializedPropertyType.Character:
                        {
                            if (value is string cs && cs.Length == 1) { prop.intValue = cs[0]; return true; }
                            if (TryLong(value, out var cl)) { prop.intValue = (int)cl; return true; }
                            return Fail(out error, "expects a single character", value);
                        }
                    case SerializedPropertyType.Enum:
                        return TryAssignEnum(prop, value, out error);
                    case SerializedPropertyType.LayerMask:
                        return TryAssignLayerMask(prop, value, out error);
                    case SerializedPropertyType.Vector2:
                        {
                            var v = prop.vector2Value;
                            if (!TryFloats(value, new[] { "x", "y" }, new[] { v.x, v.y }, out var f, out error)) return false;
                            prop.vector2Value = new Vector2(f[0], f[1]);
                            return true;
                        }
                    case SerializedPropertyType.Vector3:
                        {
                            var v = prop.vector3Value;
                            if (!TryFloats(value, new[] { "x", "y", "z" }, new[] { v.x, v.y, v.z }, out var f, out error)) return false;
                            prop.vector3Value = new Vector3(f[0], f[1], f[2]);
                            return true;
                        }
                    case SerializedPropertyType.Vector4:
                        {
                            var v = prop.vector4Value;
                            if (!TryFloats(value, new[] { "x", "y", "z", "w" }, new[] { v.x, v.y, v.z, v.w }, out var f, out error)) return false;
                            prop.vector4Value = new Vector4(f[0], f[1], f[2], f[3]);
                            return true;
                        }
                    case SerializedPropertyType.Vector2Int:
                        {
                            var v = prop.vector2IntValue;
                            if (!TryFloats(value, new[] { "x", "y" }, new float[] { v.x, v.y }, out var f, out error)) return false;
                            prop.vector2IntValue = new Vector2Int(Mathf.RoundToInt(f[0]), Mathf.RoundToInt(f[1]));
                            return true;
                        }
                    case SerializedPropertyType.Vector3Int:
                        {
                            var v = prop.vector3IntValue;
                            if (!TryFloats(value, new[] { "x", "y", "z" }, new float[] { v.x, v.y, v.z }, out var f, out error)) return false;
                            prop.vector3IntValue = new Vector3Int(Mathf.RoundToInt(f[0]), Mathf.RoundToInt(f[1]), Mathf.RoundToInt(f[2]));
                            return true;
                        }
                    case SerializedPropertyType.Quaternion:
                        {
                            if (!TryQuaternion(value, prop.quaternionValue, out var q, out error)) return false;
                            prop.quaternionValue = q;
                            return true;
                        }
                    case SerializedPropertyType.Color:
                        {
                            if (!TryColor(value, prop.colorValue, out var c, out error)) return false;
                            prop.colorValue = c;
                            return true;
                        }
                    case SerializedPropertyType.Rect:
                        {
                            var r = prop.rectValue;
                            if (!TryFloats(value, new[] { "x", "y", "width", "height" }, new[] { r.x, r.y, r.width, r.height }, out var f, out error)) return false;
                            prop.rectValue = new Rect(f[0], f[1], f[2], f[3]);
                            return true;
                        }
                    case SerializedPropertyType.RectInt:
                        {
                            var r = prop.rectIntValue;
                            if (!TryFloats(value, new[] { "x", "y", "width", "height" }, new float[] { r.x, r.y, r.width, r.height }, out var f, out error)) return false;
                            prop.rectIntValue = new RectInt(Mathf.RoundToInt(f[0]), Mathf.RoundToInt(f[1]), Mathf.RoundToInt(f[2]), Mathf.RoundToInt(f[3]));
                            return true;
                        }
                    case SerializedPropertyType.Bounds:
                        {
                            if (!(value is Dictionary<string, object> bd)) return Fail(out error, "expects {center:{x,y,z}, size:{x,y,z}}", value);
                            var b = prop.boundsValue;
                            var center = b.center;
                            var size = b.size;
                            if (bd.TryGetValue("center", out var cv) && !TryVector3(cv, center, out center, out error)) return false;
                            if (bd.TryGetValue("size", out var sv) && !TryVector3(sv, size, out size, out error)) return false;
                            if (bd.TryGetValue("extents", out var ev))
                            {
                                if (!TryVector3(ev, b.extents, out var ext, out error)) return false;
                                size = ext * 2f;
                            }
                            prop.boundsValue = new Bounds(center, size);
                            return true;
                        }
                    case SerializedPropertyType.ObjectReference:
                        return TryAssignReference(prop, value, out error, local);
                    case SerializedPropertyType.AnimationCurve:
                        return CurveValues.TryAssignCurveProperty(prop, value, out error);
                    case SerializedPropertyType.Gradient:
                        return CurveValues.TryAssignGradientProperty(prop, value, out error);
                    case SerializedPropertyType.Generic when CurveValues.IsMinMax(prop):
                        return CurveValues.TryAssignMinMax(prop, value, out error);
                    case SerializedPropertyType.Generic:
                        return TryAssignGeneric(prop, value, out error, local);
                    default:
                        error = $"properties of type {prop.propertyType} ('{prop.propertyPath}') cannot be set by this tool.";
                        return false;
                }
            }
            catch (Exception ex)
            {
                error = $"could not set '{prop.propertyPath}': {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// Integer fields by their real width: byte/sbyte/short/ushort/int/uint/long/ulong each
        /// accept only their own range (an out-of-range value is an error, never silently
        /// clamped or wrapped), and uint / ulong values above the signed range round-trip.
        /// </summary>
        private static bool TryAssignInteger(SerializedProperty prop, object value, out string error)
        {
            error = null;
            var kind = IntegerKind(prop);
            if (kind == "ulong")
            {
                ulong u;
                if (value is string us && ulong.TryParse(us.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out u)) { }
                else if (TryLong(value, out var ul) && ul >= 0) u = (ulong)ul;
                else if (value is double ud && ud >= 0 && ud <= ulong.MaxValue && Math.Abs(ud - Math.Round(ud)) < 1e-9) u = (ulong)ud;
                else return Fail(out error, $"expects an integer in [0, {ulong.MaxValue}] (ulong)", value);
#if UNITY_2022_1_OR_NEWER
                prop.ulongValue = u;
#else
                prop.longValue = unchecked((long)u);
#endif
                return true;
            }
            if (!TryLong(value, out var l)) return Fail(out error, "expects an integer", value);
            if (!IntegerRange(kind, out var min, out var max)) { min = long.MinValue; max = long.MaxValue; }
            if (l < min || l > max) return Fail(out error, $"expects an integer in [{min}, {max}] ({kind})", value);
            switch (kind)
            {
                case "long": prop.longValue = l; break;
#if UNITY_2022_1_OR_NEWER
                case "uint": prop.uintValue = (uint)l; break;
#else
                case "uint": prop.longValue = l; break;
#endif
                case "int": case "short": case "ushort": case "sbyte": case "byte": prop.intValue = (int)l; break;
                default:
                    if (l >= int.MinValue && l <= int.MaxValue) prop.intValue = (int)l; else prop.longValue = l;
                    break;
            }
            return true;
        }

        /// <summary>The C# width of an Integer property: sbyte, byte, short, ushort, int, uint, long, ulong (or "integer" when unknown).</summary>
        internal static string IntegerKind(SerializedProperty prop)
        {
#if UNITY_2022_1_OR_NEWER
            switch (prop.numericType)
            {
                case SerializedPropertyNumericType.Int8: return "sbyte";
                case SerializedPropertyNumericType.UInt8: return "byte";
                case SerializedPropertyNumericType.Int16: return "short";
                case SerializedPropertyNumericType.UInt16: return "ushort";
                case SerializedPropertyNumericType.Int32: return "int";
                case SerializedPropertyNumericType.UInt32: return "uint";
                case SerializedPropertyNumericType.Int64: return "long";
                case SerializedPropertyNumericType.UInt64: return "ulong";
            }
#endif
            switch (prop.type)
            {
                case "int": return "int";
                case "uint": case "unsigned int": return "uint";
                case "long": case "SInt64": return "long";
                case "ulong": case "UInt64": return "ulong";
                case "short": case "SInt16": return "short";
                case "ushort": case "UInt16": return "ushort";
                case "byte": case "UInt8": return "byte";
                case "sbyte": case "SInt8": return "sbyte";
                default: return "integer";
            }
        }

        internal static bool IntegerRange(string kind, out long min, out long max)
        {
            switch (kind)
            {
                case "sbyte": min = sbyte.MinValue; max = sbyte.MaxValue; return true;
                case "byte": min = byte.MinValue; max = byte.MaxValue; return true;
                case "short": min = short.MinValue; max = short.MaxValue; return true;
                case "ushort": min = ushort.MinValue; max = ushort.MaxValue; return true;
                case "int": min = int.MinValue; max = int.MaxValue; return true;
                case "uint": min = uint.MinValue; max = uint.MaxValue; return true;
                case "long": min = long.MinValue; max = long.MaxValue; return true;
                default: min = long.MinValue; max = long.MaxValue; return false;
            }
        }

        /// <summary>JSON value of an Integer property by its width (uint above 2^31 stays positive; ulong above long.MaxValue is a string).</summary>
        internal static object IntegerValue(SerializedProperty prop)
        {
            switch (IntegerKind(prop))
            {
#if UNITY_2022_1_OR_NEWER
                case "uint": return (long)prop.uintValue;
                case "ulong":
                    {
                        var u = prop.ulongValue;
                        return u <= long.MaxValue ? (object)(long)u : u.ToString(CultureInfo.InvariantCulture);
                    }
#else
                case "uint": return prop.longValue & 0xFFFFFFFFL;
                case "ulong": return prop.longValue;
#endif
                case "long": return prop.longValue;
                default: return prop.intValue;
            }
        }

        private static bool Fail(out string error, string expectation, object value)
        {
            error = $"{expectation}, got {Describe(value)}.";
            return false;
        }

        private static string Describe(object value)
        {
            if (value == null) return "null";
            if (value is string s) return $"\"{(s.Length > 60 ? s.Substring(0, 60) + "…" : s)}\"";
            if (value is Dictionary<string, object>) return "an object";
            if (value is List<object>) return "an array";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static bool TryAssignGeneric(SerializedProperty prop, object value, out string error, LocalReferenceResolver local)
        {
            error = null;
            if (prop.isArray)
            {
                if (!(value is List<object> list)) return Fail(out error, $"'{prop.propertyPath}' is an array and expects a list (or set '{prop.propertyPath}.Array.size' / '.Array.data[i]')", value);
                prop.arraySize = list.Count;
                for (var i = 0; i < list.Count; i++)
                {
                    var element = prop.GetArrayElementAtIndex(i);
                    if (!TryAssign(element, list[i], out var inner, local))
                    {
                        error = $"[{i}]: {inner}";
                        return false;
                    }
                }
                return true;
            }

            if (value is Dictionary<string, object> fields)
            {
                foreach (var kv in fields)
                {
                    var child = FindRelative(prop, kv.Key);
                    if (child == null)
                    {
                        var names = new List<string>();
                        var it = prop.Copy();
                        var end = prop.GetEndProperty();
                        if (it.NextVisible(true))
                        {
                            do
                            {
                                if (SerializedProperty.EqualContents(it, end)) break;
                                names.Add(it.name);
                            } while (it.NextVisible(false));
                        }
                        var guess = StringSuggest.Closest(kv.Key, names);
                        error = $"'{prop.propertyPath}' has no field '{kv.Key}'" + (guess != null ? $" (did you mean '{guess}'?)" : "") + $"; fields: {string.Join(", ", names)}.";
                        return false;
                    }
                    if (!TryAssign(child, kv.Value, out var inner, local))
                    {
                        error = $"{kv.Key}: {inner}";
                        return false;
                    }
                }
                return true;
            }

            error = $"'{prop.propertyPath}' is a {prop.type} struct and expects an object of its fields, got {Describe(value)}.";
            return false;
        }

        private static bool TryAssignEnum(SerializedProperty prop, object value, out string error)
        {
            error = null;
            var names = prop.enumNames ?? Array.Empty<string>();
            // [Flags] enums: "A, B", "A | B" or ["A", "B"] combine; a single name sets just that bit set.
            var flagsType = FlagsEnumType(prop);
            if (flagsType != null && (value is string || value is List<object>))
                return TryAssignFlags(prop, flagsType, value, out error);
            if (value is List<object>)
                return Fail(out error, $"expects one enum name ({string.Join(", ", names)}) — this enum is not [Flags], so names cannot be combined", value);
            if (value is string s)
            {
                var trimmed = s.Trim();
                var idx = Array.FindIndex(names, n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase));
                if (idx < 0)
                {
                    var display = prop.enumDisplayNames ?? Array.Empty<string>();
                    idx = Array.FindIndex(display, n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase));
                }
                if (idx >= 0)
                {
                    prop.enumValueIndex = idx;
                    return true;
                }
                if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    prop.intValue = (int)parsed;
                    return true;
                }
                var guess = StringSuggest.Closest(trimmed, names);
                error = $"'{trimmed}' is not a value of this enum" + (guess != null ? $" (did you mean '{guess}'?)" : "") + $"; values: {string.Join(", ", names)}.";
                return false;
            }
            if (TryLong(value, out var l))
            {
                prop.intValue = (int)l;
                return true;
            }
            return Fail(out error, $"expects an enum name ({string.Join(", ", names)}) or its numeric value", value);
        }

        private static bool TryAssignFlags(SerializedProperty prop, Type enumType, object value, out string error)
        {
            error = null;
            var parts = value is List<object> list
                ? list.Select(o => o?.ToString()?.Trim()).ToList()
                : ((string)value).Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            var enumNames = Enum.GetNames(enumType);
            long bits = 0;
            foreach (var part in parts)
            {
                if (string.IsNullOrEmpty(part)) continue;
                if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) { bits |= n; continue; }
                var name = enumNames.FirstOrDefault(x => string.Equals(x, part, StringComparison.Ordinal))
                        ?? enumNames.FirstOrDefault(x => string.Equals(x, part, StringComparison.OrdinalIgnoreCase));
                if (name == null)
                {
                    if (string.Equals(part, "Everything", StringComparison.OrdinalIgnoreCase)) { bits = ~0L; continue; }
                    if (string.Equals(part, "Nothing", StringComparison.OrdinalIgnoreCase)) continue;
                    var guess = StringSuggest.Closest(part, enumNames);
                    error = $"'{part}' is not a value of [Flags] enum {enumType.Name}" + (guess != null ? $" (did you mean '{guess}'?)" : "") + $"; values: {string.Join(", ", enumNames)} (combine as \"A, B\" or [\"A\", \"B\"]).";
                    return false;
                }
                bits |= Convert.ToInt64(Enum.Parse(enumType, name), CultureInfo.InvariantCulture);
            }
            prop.intValue = unchecked((int)bits);
            return true;
        }

        /// <summary>The managed [Flags] enum type behind an Enum property (reflection over the field path), or null.</summary>
        internal static Type FlagsEnumType(SerializedProperty prop)
        {
            try
            {
                var t = ManagedFieldType(prop);
                return t != null && t.IsEnum && t.IsDefined(typeof(FlagsAttribute), false) ? t : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The C# type of the field a property path points to on a managed (script) target —
        /// "a.b.Array.data[2].c" walks fields (any visibility, base classes included) and
        /// array/List element types. Null for native-only properties.
        /// </summary>
        internal static Type ManagedFieldType(SerializedProperty prop)
        {
            var t = prop?.serializedObject?.targetObject?.GetType();
            if (t == null) return null;
            var path = prop.propertyPath.Replace(".Array.data[", "[");
            foreach (var segment in path.Split('.'))
            {
                var name = segment;
                var element = false;
                var bracket = segment.IndexOf('[');
                if (bracket >= 0) { name = segment.Substring(0, bracket); element = true; }
                System.Reflection.FieldInfo field = null;
                for (var c = t; c != null && field == null; c = c.BaseType)
                    field = c.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                if (field == null) return null;
                t = field.FieldType;
                if (element)
                    t = t.IsArray ? t.GetElementType() : t.IsGenericType ? t.GetGenericArguments()[0] : null;
                if (t == null) return null;
            }
            return t;
        }

        private static bool TryAssignLayerMask(SerializedProperty prop, object value, out string error)
        {
            error = null;
            if (TryLong(value, out var bits))
            {
                prop.intValue = (int)bits;
                return true;
            }
            var names = value is List<object> list ? list.Select(o => o?.ToString()).ToList()
                : value is string s ? s.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList()
                : null;
            if (names == null) return Fail(out error, "expects a layer mask (number, layer name, or list of layer names)", value);
            var mask = 0;
            foreach (var n in names)
            {
                if (string.Equals(n, "Everything", StringComparison.OrdinalIgnoreCase)) { mask = ~0; continue; }
                if (string.Equals(n, "Nothing", StringComparison.OrdinalIgnoreCase)) continue;
                var layer = LayerMask.NameToLayer(n);
                if (layer < 0)
                {
                    error = $"unknown layer '{n}'.";
                    return false;
                }
                mask |= 1 << layer;
            }
            prop.intValue = mask;
            return true;
        }

        // ── Object references ─────────────────────────────────────────

        private static bool TryAssignReference(SerializedProperty prop, object value, out string error, LocalReferenceResolver local)
        {
            error = null;
            if (value == null || (value is string empty && empty.Length == 0))
            {
                prop.objectReferenceValue = null;
                return true;
            }

            UnityEngine.Object candidate = null;
            if (local != null)
            {
                candidate = local(value, out var localError);
                if (localError != null)
                {
                    error = localError;
                    return false;
                }
            }
            if (candidate == null)
            {
                var handle = ObjectRefResolver.ParseHandle(value);
                if (handle.IsEmpty)
                    return Fail(out error, "expects an object reference (asset path, guid, globalId, instanceId, hierarchy path, or {…} handle) or null", value);
                candidate = ObjectRefResolver.Resolve(handle, out var why);
                if (candidate == null)
                {
                    error = $"reference {handle} not found" + (why != null ? $" ({why})" : "") + ".";
                    return false;
                }
            }

            var expected = ExpectedReferenceTypes(prop);
            candidate = Adapt(candidate, expected);

            var owner = prop.serializedObject.targetObject;
            if (owner != null && EditorUtility.IsPersistent(owner) && !EditorUtility.IsPersistent(candidate))
            {
                error = $"'{candidate.name}' is a scene object; an asset cannot reference objects in a scene.";
                return false;
            }
            if (owner != null && !EditorUtility.IsPersistent(owner) && !EditorUtility.IsPersistent(candidate))
            {
                var ownerScene = SceneOf(owner);
                var candidateScene = SceneOf(candidate);
                if (ownerScene.HasValue && candidateScene.HasValue && ownerScene.Value != candidateScene.Value)
                {
                    error = $"'{candidate.name}' lives in a different scene than '{owner.name}'; cross-scene references are not serialized.";
                    return false;
                }
            }

            prop.objectReferenceValue = candidate;
            if (prop.objectReferenceValue != candidate)
            {
                var wanted = expected.Count > 0 ? string.Join(" or ", expected.Select(t => t.Name).Distinct()) : prop.type;
                error = $"field '{prop.propertyPath}' expects {wanted}; '{candidate.name}' ({candidate.GetType().Name}) is not assignable.";
                return false;
            }
            return true;
        }

        private static UnityEngine.SceneManagement.Scene? SceneOf(UnityEngine.Object o)
        {
            var go = o as GameObject ?? (o as Component)?.gameObject;
            return go != null ? go.scene : (UnityEngine.SceneManagement.Scene?)null;
        }

        /// <summary>The managed types a PPtr field accepts, parsed from prop.type ("PPtr&lt;$Material&gt;").</summary>
        internal static List<Type> ExpectedReferenceTypes(SerializedProperty prop)
        {
            var result = new List<Type>();
            var m = PPtr.Match(prop.type ?? "");
            if (!m.Success) return result;
            var name = m.Groups[1].Value;
            if (name == "Object") { result.Add(typeof(UnityEngine.Object)); return result; }
            if (name == "GameObject") { result.Add(typeof(GameObject)); return result; }
            foreach (var t in TypeCache.GetTypesDerivedFrom<UnityEngine.Object>())
                if (t.Name == name) result.Add(t);
            return result;
        }

        /// <summary>GameObject ↔ Component and main-asset → sub-asset adaptation toward the field type.</summary>
        internal static UnityEngine.Object Adapt(UnityEngine.Object candidate, List<Type> expected)
        {
            if (candidate == null || expected == null || expected.Count == 0) return candidate;
            if (expected.Any(t => t.IsInstanceOfType(candidate))) return candidate;

            var go = candidate as GameObject ?? (candidate as Component)?.gameObject;
            if (go != null)
            {
                foreach (var t in expected)
                {
                    if (t == typeof(GameObject)) return go;
                    if (typeof(Component).IsAssignableFrom(t))
                    {
                        var c = go.GetComponent(t);
                        if (c != null) return c;
                    }
                }
            }

            if (EditorUtility.IsPersistent(candidate))
            {
                var path = AssetDatabase.GetAssetPath(candidate);
                if (!string.IsNullOrEmpty(path))
                {
                    foreach (var sub in AssetLoadSafety.LoadAllAssetsOrMain(path))
                        if (sub != null && expected.Any(t => t.IsInstanceOfType(sub))) return sub;
                }
            }
            return candidate;
        }

        // ── Value parsing (shared with transform ops) ─────────────────

        public static bool TryLong(object value, out long result)
        {
            result = 0;
            switch (value)
            {
                case long l: result = l; return true;
                case int i: result = i; return true;
                case double d when Math.Abs(d - Math.Round(d)) < 1e-9 && d <= long.MaxValue && d >= long.MinValue: result = (long)Math.Round(d); return true;
                case float f when Math.Abs(f - Mathf.Round(f)) < 1e-6f: result = (long)Mathf.Round(f); return true;
                case bool b: result = b ? 1 : 0; return true;
                case string s: return long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
                default: return false;
            }
        }

        public static bool TryDouble(object value, out double result)
        {
            result = 0;
            switch (value)
            {
                case double d: result = d; return true;
                case long l: result = l; return true;
                case int i: result = i; return true;
                case float f: result = f; return true;
                case string s: return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
                default: return false;
            }
        }

        public static bool TryBool(object value, out bool result)
        {
            result = false;
            switch (value)
            {
                case bool b: result = b; return true;
                case long l when l == 0 || l == 1: result = l == 1; return true;
                case double d when d == 0 || d == 1: result = d == 1; return true;
                case string s: return bool.TryParse(s.Trim(), out result);
                default: return false;
            }
        }

        /// <summary>{x,y,…} (partial keeps <paramref name="current"/>) or a positional list.</summary>
        public static bool TryFloats(object value, string[] keys, float[] current, out float[] result, out string error)
        {
            result = (float[])current.Clone();
            error = null;
            if (value is Dictionary<string, object> d)
            {
                foreach (var kv in d)
                {
                    var idx = Array.FindIndex(keys, k => string.Equals(k, kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (idx < 0)
                    {
                        error = $"unexpected component '{kv.Key}' (expected {string.Join(", ", keys)}).";
                        return false;
                    }
                    if (!TryDouble(kv.Value, out var f))
                    {
                        error = $"component '{kv.Key}' must be a number, got {Describe(kv.Value)}.";
                        return false;
                    }
                    result[idx] = (float)f;
                }
                return true;
            }
            if (value is List<object> list)
            {
                if (list.Count == 0 || list.Count > keys.Length)
                {
                    error = $"expects 1–{keys.Length} numbers [{string.Join(", ", keys)}], got {list.Count}.";
                    return false;
                }
                for (var i = 0; i < list.Count; i++)
                {
                    if (!TryDouble(list[i], out var f))
                    {
                        error = $"element {i} must be a number, got {Describe(list[i])}.";
                        return false;
                    }
                    result[i] = (float)f;
                }
                return true;
            }
            error = $"expects {{{string.Join(",", keys)}}} or [{string.Join(", ", keys)}], got {Describe(value)}.";
            return false;
        }

        public static bool TryVector3(object value, Vector3 current, out Vector3 result, out string error)
        {
            result = current;
            if (!TryFloats(value, new[] { "x", "y", "z" }, new[] { current.x, current.y, current.z }, out var f, out error)) return false;
            result = new Vector3(f[0], f[1], f[2]);
            return true;
        }

        /// <summary>{x,y,z,w} / [x,y,z,w] as a quaternion; {x,y,z} / [x,y,z] as Euler degrees.</summary>
        public static bool TryQuaternion(object value, Quaternion current, out Quaternion result, out string error)
        {
            result = current;
            error = null;
            var isQuaternion = (value is Dictionary<string, object> d && d.Keys.Any(k => string.Equals(k, "w", StringComparison.OrdinalIgnoreCase)))
                || (value is List<object> l && l.Count == 4);
            if (isQuaternion)
            {
                if (!TryFloats(value, new[] { "x", "y", "z", "w" }, new[] { current.x, current.y, current.z, current.w }, out var q, out error)) return false;
                result = new Quaternion(q[0], q[1], q[2], q[3]);
                return true;
            }
            var e = current.eulerAngles;
            if (!TryVector3(value, e, out var euler, out error)) return false;
            result = Quaternion.Euler(euler);
            return true;
        }

        public static bool TryColor(object value, Color current, out Color result, out string error)
        {
            result = current;
            error = null;
            if (value is string s)
            {
                if (ColorUtility.TryParseHtmlString(s.Trim(), out var parsed)) { result = parsed; return true; }
                error = $"'{s}' is not a color (use \"#RRGGBB\", \"#RRGGBBAA\", a color name, {{r,g,b,a}} or [r,g,b,a]).";
                return false;
            }
            if (!TryFloats(value, new[] { "r", "g", "b", "a" }, new[] { current.r, current.g, current.b, current.a }, out var f, out error)) return false;
            result = new Color(f[0], f[1], f[2], f[3]);
            return true;
        }

        // ── Types and components ──────────────────────────────────────

        /// <summary>
        /// Resolve a type name (full or short, case-insensitive fallback) among
        /// types derived from <paramref name="baseType"/>. Ambiguous short names
        /// list the candidates; misses carry a did-you-mean.
        /// </summary>
        public static Type ResolveType(string name, Type baseType, out Dictionary<string, object> error, bool allowAbstract = false)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(name))
            {
                error = ToolError.InvalidArgs($"a {baseType.Name} type name is required.");
                return null;
            }
            name = name.Trim();
            bool Usable(Type t) => t != null && baseType.IsAssignableFrom(t) && !t.ContainsGenericParameters && (allowAbstract || !t.IsAbstract);

            var direct = ToolRegistry.FindType(name);
            if (Usable(direct)) return direct;

            var all = TypeCache.GetTypesDerivedFrom(baseType).Where(Usable).ToList();
            var matches = all.Where(t => t.FullName == name || t.Name == name).ToList();
            if (matches.Count == 0)
                matches = all.Where(t => string.Equals(t.FullName, name, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
            {
                // A bare engine name shadowed by a user type of the same name resolves to UnityEngine's own.
                var engine = matches.Where(t => t.Namespace == "UnityEngine").ToList();
                if (engine.Count == 1) return engine[0];
                error = ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"{baseType.Name} type '{name}' is ambiguous ({matches.Count} matches) — pass the full name.",
                    "Use one of the listed full names.", false,
                    new Dictionary<string, object> { { "candidates", matches.Select(t => (object)t.FullName).ToList() } });
                return null;
            }

            if (direct != null && !baseType.IsAssignableFrom(direct))
            {
                error = ToolError.InvalidArgs($"'{direct.FullName}' is not a {baseType.Name}.");
                return null;
            }
            if (direct != null && direct.IsAbstract && !allowAbstract)
            {
                error = ToolError.InvalidArgs($"'{direct.FullName}' is abstract and cannot be instantiated.");
                return null;
            }

            var guess = StringSuggest.Closest(name, all.Select(t => t.Name).Distinct());
            var guessType = guess != null ? all.FirstOrDefault(t => t.Name == guess) : null;
            var extra = new Dictionary<string, object>();
            if (guessType != null) extra["didYouMean"] = guessType.FullName;
            error = ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"{baseType.Name} type '{name}' not found" + (guessType != null ? $" — did you mean '{guessType.FullName}'?" : "."),
                guessType != null ? $"Did you mean '{guessType.FullName}'?" : "Pass the class name or full name of a loaded (compiled) type.",
                false, extra);
            return null;
        }

        /// <summary>The index-th component of the named type (abstract base types allowed, e.g. "Collider").</summary>
        public static Component FindComponent(GameObject go, string typeName, int index, out Dictionary<string, object> error)
        {
            error = null;
            var type = ResolveType(typeName, typeof(Component), out var typeError, allowAbstract: true);
            if (type == null)
            {
                // Last resort: Unity's own lookup by script/class name.
                var byName = string.IsNullOrEmpty(typeName) ? null : go.GetComponent(typeName);
                if (byName != null && index <= 0) return byName;
                error = typeError;
                return null;
            }
            var comps = go.GetComponents(type);
            if (comps.Length == 0)
            {
                var present = go.GetComponents<Component>().Select(c => c == null ? "<Missing Script>" : c.GetType().Name).ToList();
                error = ToolError.Make(ToolErrorCodes.ObjectNotFound,
                    $"Component '{type.Name}' not found on '{go.name}'.",
                    "Components present: " + string.Join(", ", present),
                    false,
                    new Dictionary<string, object> { { "components", present.Cast<object>().ToList() } });
                return null;
            }
            if (index < 0 || index >= comps.Length)
            {
                error = ToolError.InvalidArgs($"'{go.name}' has {comps.Length} {type.Name} component(s); index {index} is out of range.");
                return null;
            }
            return comps[index];
        }

        /// <summary>Components on <paramref name="go"/> whose [RequireComponent] would be broken by removing <paramref name="victim"/>.</summary>
        public static List<string> DependentsOf(GameObject go, Component victim)
        {
            var result = new List<string>();
            var victimType = victim.GetType();
            foreach (var other in go.GetComponents<Component>())
            {
                if (other == null || other == victim) continue;
                foreach (RequireComponent req in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                {
                    foreach (var t in new[] { req.m_Type0, req.m_Type1, req.m_Type2 })
                    {
                        if (t == null || !t.IsAssignableFrom(victimType)) continue;
                        var remaining = go.GetComponents(t).Count(c => c != victim);
                        if (remaining == 0) result.Add(other.GetType().Name);
                    }
                }
            }
            return result.Distinct().ToList();
        }
    }
}

#endif
