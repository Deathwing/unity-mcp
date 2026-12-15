#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace UnityMCP
{
    // Optional packages remain reflection-bound: projects without graph packages still compile.
    internal static class GraphAuthoringApi
    {
        internal const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        internal static void Require(bool value, string message) { if (!value) throw new ArgumentException(message); }
        internal static object Get(object obj, string name)
        {
            for (var t = obj.GetType(); t != null; t = t.BaseType)
            {
                var p = t.GetProperty(name, Flags | BindingFlags.DeclaredOnly); if (p != null) return p.GetValue(obj);
                var f = t.GetField(name, Flags | BindingFlags.DeclaredOnly); if (f != null) return f.GetValue(obj);
            }
            throw new MissingMemberException(obj.GetType().FullName, name);
        }
        internal static void Set(object obj, string name, object value)
        {
            for (var t = obj.GetType(); t != null; t = t.BaseType)
            {
                var p = t.GetProperty(name, Flags | BindingFlags.DeclaredOnly);
                if (p != null && p.CanWrite) { p.SetValue(obj, ConvertValue(value, p.PropertyType)); return; }
                var f = t.GetField(name, Flags | BindingFlags.DeclaredOnly);
                if (f != null) { f.SetValue(obj, ConvertValue(value, f.FieldType)); return; }
            }
            throw new ArgumentException(name + " is not writable on " + obj.GetType().Name);
        }
        internal static object Call(object obj, string name, params object[] values)
        {
            var type = obj as Type ?? obj.GetType();
            var m = type.GetMethods(Flags).Where(x => x.Name == name && !x.IsGenericMethod && x.GetParameters().Length >= values.Length)
                .OrderBy(x => x.GetParameters().Length).FirstOrDefault(x => x.GetParameters().Select((p, i) => i < values.Length ? values[i] == null || p.ParameterType.IsInstanceOfType(values[i]) : p.IsOptional).All(v => v));
            if (m == null) throw new MissingMethodException(type.FullName, name);
            return m.Invoke(obj is Type ? null : obj, m.GetParameters().Select((p, i) => i < values.Length ? values[i] : p.DefaultValue).ToArray());
        }
        internal static List<object> Items(object value) => value is IEnumerable e ? e.Cast<object>().ToList() : new List<object>();
        internal static Dictionary<string, object> Obj(object value) { Require(value is Dictionary<string, object>, "Expected an object."); return (Dictionary<string, object>)value; }
        internal static string Str(Dictionary<string, object> a, string key) => ToolRegistry.GetString(a, key);
        internal static List<object> Operations(Dictionary<string, object> a)
        {
            Require(a.TryGetValue("operations", out var value) && value is List<object> l && l.Count > 0 && l.Count <= 200, "operations must contain 1–200 objects.");
            return (List<object>)value;
        }
        internal static string Hash(string text) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant(); }
        internal static void CheckHash(Dictionary<string, object> a, string content) { var expected = Str(a, "expectedSha256"); Require(expected.Length == 0 || expected.Equals(Hash(content), StringComparison.OrdinalIgnoreCase), "Graph changed since inspection; get_graph again before editing."); }
        internal static object ConvertValue(object value, Type type)
        {
            if (value != null && type.IsInstanceOfType(value)) return value;
            if (type == typeof(AnimationCurve))
            {
                Require(CurveValues.TryParseCurve(value, out var curve, out var error), error);
                Require(curve.length <= 10000 && curve.keys.All(k => Finite(k.time) && Finite(k.value) && !float.IsNaN(k.inTangent) && !float.IsNaN(k.outTangent)), "Curve times/values must be finite, tangents cannot be NaN, and at most 10000 keys are allowed."); return curve;
            }
            if (type == typeof(Gradient))
            {
                Require(CurveValues.TryParseGradient(value, out var gradient, out var error), error);
                Require(gradient.colorKeys.All(k => Finite(k.time) && Finite(k.color.r) && Finite(k.color.g) && Finite(k.color.b)) && gradient.alphaKeys.All(k => Finite(k.time) && Finite(k.alpha)), "Gradient values must be finite."); return gradient;
            }
            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
            {
                if (value == null) return null;
                if(type==typeof(AnimationClip)){if(value is Dictionary<string,object> selector)return AnimationImportTools.ResolveClip(Str(selector,"assetPath"),Str(selector,"clipName"));Require(value is string,"Clip requires a path or {assetPath,clipName}.");return AnimationImportTools.ResolveClip((string)value);}
                Require(value is string, "Asset values require a path or guid.");
                var path = UnityEditor.AssetDatabase.GUIDToAssetPath((string)value); if (string.IsNullOrEmpty(path)) path = (string)value;
                var asset = UnityEditor.AssetDatabase.LoadAssetAtPath(path, type); Require(asset != null, "Asset not found or wrong type: " + value); return asset;
            }
            if (type.IsEnum) { Require(value is string && Enum.TryParse(type, (string)value, true, out var e) && Enum.IsDefined(type, e), "Expected a named " + type.Name + " value."); return Enum.Parse(type, (string)value, true); }
            if (type == typeof(bool)) { Require(value is bool, "Expected a boolean."); return value; }
            if (type == typeof(string)) { Require(value is string, "Expected a string."); return value; }
            if (type.IsValueType && type.Namespace == "UnityEditor.VFX" && value is Dictionary<string, object> fields)
            {
                Require(new[] { "AABox", "Sphere", "TCone", "Position", "Direction", "Vector", "Transform" }.Contains(type.Name), "Unsupported VFX struct: " + type.Name);
                var result = Activator.CreateInstance(type);
                foreach (var field in fields) Set(result, field.Key, field.Value);
                return result;
            }
            var count = type == typeof(Vector2) ? 2 : type == typeof(Vector3) ? 3 : type == typeof(Vector4) || type == typeof(Color) ? 4 : 0;
            if (count > 0)
            {
                var list = value as List<object>; Require(list != null && list.Count == count, "Expected " + count + " numbers for " + type.Name);
                var v = list.Select(x => (float)ConvertValue(x, typeof(float))).ToArray();
                if (count == 2) return new Vector2(v[0], v[1]); if (count == 3) return new Vector3(v[0], v[1], v[2]);
                if (type == typeof(Color)) return new Color(v[0], v[1], v[2], v[3]); return new Vector4(v[0], v[1], v[2], v[3]);
            }
            Require(type.IsPrimitive && type != typeof(char) && value != null && !(value is bool) && !(value is string), "Unsupported value type: " + type.Name);
            var number = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
            Require(!double.IsNaN(number) && !double.IsInfinity(number), "Numbers must be finite.");
            if (type != typeof(float) && type != typeof(double)) Require(number == Math.Truncate(number), "Expected an integer.");
            var converted = System.Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
            if (converted is float f) Require(!float.IsInfinity(f), "Number exceeds float range."); return converted;
        }
        internal static object JsonValue(object value)
        {
            if (value is AnimationCurve curve) return CurveValues.CurveToJson(curve);
            if (value is Gradient gradient) return CurveValues.GradientToJson(gradient);
            if (value is UnityEngine.Object asset) return UnityEditor.AssetDatabase.GetAssetPath(asset);
            if (value is uint u) return (long)u;
            if (value == null || value is string || value is bool || value.GetType().IsPrimitive) return value;
            if (value.GetType().IsEnum) return value.ToString();
            if (value is Vector2 a) return new List<object> { a.x, a.y }; if (value is Vector3 b) return new List<object> { b.x, b.y, b.z };
            if (value is Vector4 c) return new List<object> { c.x, c.y, c.z, c.w }; if (value is Color d) return new List<object> { d.r, d.g, d.b, d.a };
            if (value.GetType().IsValueType && value.GetType().Namespace == "UnityEditor.VFX") return value.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).ToDictionary(f => f.Name, f => JsonValue(f.GetValue(value)));
            if (new[]{"JointMotor","JointSpring","JointLimits","SoftJointLimit","SoftJointLimitSpring","JointDrive"}.Contains(value.GetType().Name))
            {
                var fields = value.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).ToDictionary(f => f.Name, f => JsonValue(f.GetValue(value)));
                foreach (var p in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0)) fields[p.Name] = JsonValue(p.GetValue(value));
                return fields;
            }
            return value.ToString();
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
#endif
