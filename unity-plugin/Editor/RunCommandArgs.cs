// RunCommandArgs — pure argument coercion, binding and entry-point resolution
// for run_command. Turns the MiniJSON values an agent passes as `args`
// (double/long/string/bool/List<object>/Dictionary<string,object>) into the
// CLR values a compiled entry method expects. Everything here is testable
// without a scene: the only Unity-object lookup goes through an injectable
// resolver.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class RunCommandArgs
    {
        /// <summary>
        /// Resolves a JSON handle (number/numeric string instanceId, or a dict
        /// with instanceId/assetPath/hierarchyPath/name) to a UnityEngine.Object
        /// assignable to <paramref name="target"/>. Swappable for tests.
        /// </summary>
        internal delegate bool UnityObjectResolverDelegate(object json, Type target, out UnityEngine.Object value, out string error);

        internal static UnityObjectResolverDelegate UnityObjectResolver = ResolveUnityObject;

        // ─── Coercion ───────────────────────────────────────────

        internal static bool TryCoerce(object json, Type target, out object value, out string error)
        {
            value = null;
            error = null;
            if (target == null) { error = "target type is null"; return false; }
            if (target.IsByRef) target = target.GetElementType();

            var underlying = Nullable.GetUnderlyingType(target);
            if (json == null)
            {
                if (target.IsValueType && underlying == null)
                {
                    error = $"null is not valid for non-nullable {TypeName(target)}";
                    return false;
                }
                return true;
            }
            if (underlying != null) target = underlying;

            if (target == typeof(object)) { value = json; return true; }
            // Already the right shape (string→string, double→double,
            // List<object>→List<object>/IEnumerable<object>, …): pass through
            // untouched rather than rebuilding it.
            if (target.IsInstanceOfType(json)) { value = json; return true; }

            if (target == typeof(string))
            {
                switch (json)
                {
                    case string s: value = s; return true;
                    case bool b: value = b ? "true" : "false"; return true;
                    case double d: value = d.ToString("R", CultureInfo.InvariantCulture); return true;
                    case long l: value = l.ToString(CultureInfo.InvariantCulture); return true;
                    case int i: value = i.ToString(CultureInfo.InvariantCulture); return true;
                    case ulong u: value = u.ToString(CultureInfo.InvariantCulture); return true;
                }
                error = $"expected string, got {Describe(json)}";
                return false;
            }

            if (target == typeof(bool))
            {
                if (json is bool b) { value = b; return true; }
                if (json is string s && bool.TryParse(s, out var parsed)) { value = parsed; return true; }
                error = $"expected boolean, got {Describe(json)}";
                return false;
            }

            if (target == typeof(char))
            {
                if (json is string s && s.Length == 1) { value = s[0]; return true; }
                error = $"expected a single-character string, got {Describe(json)}";
                return false;
            }

            if (target.IsEnum)
                return TryCoerceEnum(json, target, out value, out error);

            if (IsNumeric(target))
                return TryCoerceNumber(json, target, out value, out error);

            if (target == typeof(Vector2)) return TryCoerceVector(json, target, new[] { "x", "y" }, new[] { 0f, 0f }, v => new Vector2(v[0], v[1]), out value, out error);
            if (target == typeof(Vector3)) return TryCoerceVector(json, target, new[] { "x", "y", "z" }, new[] { 0f, 0f, 0f }, v => new Vector3(v[0], v[1], v[2]), out value, out error);
            if (target == typeof(Vector4)) return TryCoerceVector(json, target, new[] { "x", "y", "z", "w" }, new[] { 0f, 0f, 0f, 0f }, v => new Vector4(v[0], v[1], v[2], v[3]), out value, out error);
            if (target == typeof(Quaternion)) return TryCoerceVector(json, target, new[] { "x", "y", "z", "w" }, new[] { 0f, 0f, 0f, 1f }, v => new Quaternion(v[0], v[1], v[2], v[3]), out value, out error);
            if (target == typeof(Color)) return TryCoerceVector(json, target, new[] { "r", "g", "b", "a" }, new[] { 0f, 0f, 0f, 1f }, v => new Color(v[0], v[1], v[2], v[3]), out value, out error);
            if (target == typeof(Vector2Int)) return TryCoerceVector(json, target, new[] { "x", "y" }, new[] { 0f, 0f }, v => new Vector2Int((int)v[0], (int)v[1]), out value, out error);
            if (target == typeof(Vector3Int)) return TryCoerceVector(json, target, new[] { "x", "y", "z" }, new[] { 0f, 0f, 0f }, v => new Vector3Int((int)v[0], (int)v[1], (int)v[2]), out value, out error);

            if (target == typeof(DateTime))
            {
                if (json is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) { value = dt; return true; }
                error = $"expected an ISO-8601 date string, got {Describe(json)}";
                return false;
            }

            if (target == typeof(Guid))
            {
                if (json is string s && Guid.TryParse(s, out var g)) { value = g; return true; }
                error = $"expected a GUID string, got {Describe(json)}";
                return false;
            }

            if (typeof(UnityEngine.Object).IsAssignableFrom(target))
            {
                var resolver = UnityObjectResolver ?? ResolveUnityObject;
                if (!resolver(json, target, out var uo, out error)) return false;
                value = uo;
                return true;
            }

            if (target.IsArray)
            {
                if (target.GetArrayRank() != 1) { error = $"multi-dimensional arrays are not supported ({TypeName(target)})"; return false; }
                if (!(json is List<object> items)) { error = $"expected array for {TypeName(target)}, got {Describe(json)}"; return false; }
                var elem = target.GetElementType();
                var arr = Array.CreateInstance(elem, items.Count);
                for (var i = 0; i < items.Count; i++)
                {
                    if (!TryCoerce(items[i], elem, out var ev, out var ee)) { error = $"[{i}]: {ee}"; return false; }
                    arr.SetValue(ev, i);
                }
                value = arr;
                return true;
            }

            if (target.IsGenericType)
            {
                var def = target.GetGenericTypeDefinition();
                var ga = target.GetGenericArguments();
                if (ga.Length == 1 && (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IEnumerable<>) ||
                                       def == typeof(ICollection<>) || def == typeof(IReadOnlyList<>) || def == typeof(IReadOnlyCollection<>)))
                {
                    if (!(json is List<object> items)) { error = $"expected array for {TypeName(target)}, got {Describe(json)}"; return false; }
                    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ga[0]));
                    for (var i = 0; i < items.Count; i++)
                    {
                        if (!TryCoerce(items[i], ga[0], out var ev, out var ee)) { error = $"[{i}]: {ee}"; return false; }
                        list.Add(ev);
                    }
                    value = list;
                    return true;
                }
                if (ga.Length == 2 && ga[0] == typeof(string) &&
                    (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>)))
                {
                    if (!(json is Dictionary<string, object> src)) { error = $"expected object for {TypeName(target)}, got {Describe(json)}"; return false; }
                    var dict = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(ga[0], ga[1]));
                    foreach (var kv in src)
                    {
                        if (!TryCoerce(kv.Value, ga[1], out var ev, out var ee)) { error = $"[\"{kv.Key}\"]: {ee}"; return false; }
                        dict[kv.Key] = ev;
                    }
                    value = dict;
                    return true;
                }
            }

            error = $"cannot convert JSON {Describe(json)} to {TypeName(target)}";
            return false;
        }

        private static bool TryCoerceEnum(object json, Type target, out object value, out string error)
        {
            value = null;
            error = null;
            if (json is string s)
            {
                var name = s.Trim();
                try
                {
                    value = Enum.Parse(target, name, true);
                    return true;
                }
                catch (Exception)
                {
                    if (long.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var asNumber))
                        return TryCoerceEnum(asNumber, target, out value, out error);
                    error = $"'{s}' is not a member of {TypeName(target)} (expected one of: {string.Join(", ", Enum.GetNames(target))})";
                    return false;
                }
            }
            if (json is double || json is long || json is int)
            {
                var d = Convert.ToDouble(json, CultureInfo.InvariantCulture);
                if (Math.Floor(d) != d) { error = $"{d} is not an integral value for {TypeName(target)}"; return false; }
                var l = (long)d;
                var boxed = Enum.ToObject(target, l);
                var isFlags = target.GetCustomAttribute<FlagsAttribute>() != null;
                if (!isFlags && !Enum.IsDefined(target, boxed))
                {
                    error = $"{l} is not a defined value of {TypeName(target)} (expected one of: {string.Join(", ", Enum.GetNames(target))})";
                    return false;
                }
                value = boxed;
                return true;
            }
            error = $"expected enum name or number for {TypeName(target)}, got {Describe(json)}";
            return false;
        }

        private static bool TryCoerceNumber(object json, Type target, out object value, out string error)
        {
            value = null;
            error = null;
            var integral = target != typeof(float) && target != typeof(double) && target != typeof(decimal);
            // Exact first: ids beyond 2^53 arrive as decimal strings (and MiniJSON parses those beyond long as
            // ulong); through double they would be rounded silently.
            if (integral && TryExactInteger(json, out var exactInteger))
            {
                try
                {
                    value = Convert.ChangeType(exactInteger, target, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (OverflowException)
                {
                    error = $"{Convert.ToString(exactInteger, CultureInfo.InvariantCulture)} is out of range for {TypeName(target)}";
                    return false;
                }
                catch (Exception ex)
                {
                    error = $"cannot convert {Convert.ToString(exactInteger, CultureInfo.InvariantCulture)} to {TypeName(target)}: {ex.Message}";
                    return false;
                }
            }
            double d;
            switch (json)
            {
                case double dd: d = dd; break;
                case long ll: d = ll; break;
                case ulong ul: d = ul; break;
                case int ii: d = ii; break;
                case float ff: d = ff; break;
                case string s:
                    if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                    {
                        error = $"expected {TypeName(target)}, got non-numeric string \"{s}\"";
                        return false;
                    }
                    break;
                default:
                    error = $"expected {TypeName(target)}, got {Describe(json)}";
                    return false;
            }

            if (integral && (double.IsNaN(d) || double.IsInfinity(d) || Math.Floor(d) != d))
            {
                error = $"{d.ToString("R", CultureInfo.InvariantCulture)} is not an integer ({TypeName(target)} expected)";
                return false;
            }
            try
            {
                value = Convert.ChangeType(d, target, CultureInfo.InvariantCulture);
                return true;
            }
            catch (OverflowException)
            {
                error = $"{d.ToString("R", CultureInfo.InvariantCulture)} is out of range for {TypeName(target)}";
                return false;
            }
            catch (Exception ex)
            {
                error = $"cannot convert {d.ToString("R", CultureInfo.InvariantCulture)} to {TypeName(target)}: {ex.Message}";
                return false;
            }
        }

        /// <summary>An integer held exactly: a JSON long / ulong / int, or a string of digits that fits long or ulong.</summary>
        private static bool TryExactInteger(object json, out object exact)
        {
            switch (json)
            {
                case long l: exact = l; return true;
                case ulong u: exact = u; return true;
                case int i: exact = (long)i; return true;
                case string s:
                    var t = s.Trim();
                    if (long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var sl)) { exact = sl; return true; }
                    if (ulong.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var su)) { exact = su; return true; }
                    break;
            }
            exact = null;
            return false;
        }

        private static bool TryCoerceVector(object json, Type target, string[] keys, float[] defaults, Func<float[], object> make, out object value, out string error)
        {
            value = null;
            error = null;
            var comps = (float[])defaults.Clone();
            if (json is Dictionary<string, object> dict)
            {
                for (var i = 0; i < keys.Length; i++)
                {
                    if (!dict.TryGetValue(keys[i], out var raw) || raw == null) continue;
                    if (!TryCoerce(raw, typeof(float), out var f, out var fe)) { error = $"{TypeName(target)}.{keys[i]}: {fe}"; return false; }
                    comps[i] = (float)f;
                }
                var unknown = dict.Keys.Where(k => Array.IndexOf(keys, k) < 0).ToList();
                if (unknown.Count > 0)
                {
                    error = $"{TypeName(target)} accepts keys {{{string.Join(", ", keys)}}}, got unknown key(s) {string.Join(", ", unknown)}";
                    return false;
                }
                value = make(comps);
                return true;
            }
            if (json is List<object> list)
            {
                if (list.Count > keys.Length) { error = $"{TypeName(target)} takes at most {keys.Length} components, got {list.Count}"; return false; }
                for (var i = 0; i < list.Count; i++)
                {
                    if (!TryCoerce(list[i], typeof(float), out var f, out var fe)) { error = $"{TypeName(target)}[{i}]: {fe}"; return false; }
                    comps[i] = (float)f;
                }
                value = make(comps);
                return true;
            }
            error = $"expected object {{{string.Join(", ", keys)}}} or array for {TypeName(target)}, got {Describe(json)}";
            return false;
        }

        private static bool IsNumeric(Type t) =>
            t == typeof(int) || t == typeof(long) || t == typeof(float) || t == typeof(double) ||
            t == typeof(short) || t == typeof(byte) || t == typeof(sbyte) || t == typeof(ushort) ||
            t == typeof(uint) || t == typeof(ulong) || t == typeof(decimal);

        // ─── Unity object handles ───────────────────────────────

        private static bool ResolveUnityObject(object json, Type target, out UnityEngine.Object value, out string error)
        {
            value = null;
            error = null;
            UnityEngine.Object found = null;
            string handle;

            switch (json)
            {
                case double d:
                    found = ToolRegistry.ObjectFromId((long)d);
                    handle = $"instanceId {(long)d}";
                    break;
                case long l:
                    found = ToolRegistry.ObjectFromId(l);
                    handle = $"instanceId {l}";
                    break;
                case string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid):
                    found = ToolRegistry.ObjectFromId(sid);
                    handle = $"instanceId {sid}";
                    break;
                case string s:
                {
                    // A bare string: name / hierarchy path first (historical
                    // behaviour), then every other ObjectRefResolver form —
                    // "GlobalObjectId_V1-…", "/Root/Child" (inactive too),
                    // a 32-hex asset guid, "Assets/…" (typed sub-asset first).
                    found = GameObject.Find(s);
                    handle = $"name \"{s}\"";
                    if (found == null)
                    {
                        var parsed = ObjectRefResolver.ParseHandle(s);
                        if (parsed.AssetPath != null)
                            found = AssetDatabase.LoadAssetAtPath(parsed.AssetPath, target);
                        if (found == null && !parsed.IsEmpty)
                            found = ObjectRefResolver.Resolve(parsed, out _);
                        if (parsed.Kind.Length > 0 && parsed.Kind != "name") handle = $"{parsed.Kind} \"{s}\"";
                    }
                    break;
                }
                case Dictionary<string, object> dict when dict.ContainsKey("globalId") || dict.ContainsKey("guid"):
                {
                    var parsed = ObjectRefResolver.ParseHandle(dict);
                    found = ObjectRefResolver.Resolve(parsed, out var why);
                    handle = parsed.ToString() + (found == null && why != null ? $" ({why})" : "");
                    break;
                }
                case Dictionary<string, object> dict:
                {
                    var id = dict.ContainsKey("instanceId") ? ToolRegistry.GetLong(dict, "instanceId")
                           : dict.ContainsKey("instanceID") ? ToolRegistry.GetLong(dict, "instanceID") : 0;
                    var assetPath = ToolRegistry.GetString(dict, "assetPath");
                    var hierarchyPath = ToolRegistry.GetString(dict, "hierarchyPath");
                    var name = ToolRegistry.GetString(dict, "name");
                    if (id != 0)
                    {
                        found = ToolRegistry.ObjectFromId(id);
                        handle = $"instanceId {id}";
                    }
                    else if (!string.IsNullOrEmpty(assetPath))
                    {
                        found = AssetDatabase.LoadAssetAtPath(assetPath, target)
                                ?? AssetDatabase.LoadMainAssetAtPath(assetPath);
                        handle = $"assetPath \"{assetPath}\"";
                    }
                    else if (!string.IsNullOrEmpty(hierarchyPath))
                    {
                        found = GameObject.Find(hierarchyPath) ?? ObjectRefResolver.FindByHierarchyPath(hierarchyPath);
                        handle = $"hierarchyPath \"{hierarchyPath}\"";
                    }
                    else if (!string.IsNullOrEmpty(name))
                    {
                        found = GameObject.Find(name);
                        handle = $"name \"{name}\"";
                    }
                    else
                    {
                        error = $"object handle for {TypeName(target)} needs one of instanceId, assetPath, hierarchyPath or name";
                        return false;
                    }
                    break;
                }
                default:
                    error = $"expected an object handle (instanceId number, or {{instanceId|assetPath|hierarchyPath|name}}) for {TypeName(target)}, got {Describe(json)}";
                    return false;
            }

            if (found == null)
            {
                error = $"no object found for {handle} ({TypeName(target)} expected)";
                return false;
            }
            return AdaptUnityObject(found, target, handle, out value, out error);
        }

        /// <summary>GameObject ↔ Component adaptation once a handle resolved to some object.</summary>
        internal static bool AdaptUnityObject(UnityEngine.Object found, Type target, string handle, out UnityEngine.Object value, out string error)
        {
            value = null;
            error = null;
            if (target.IsInstanceOfType(found)) { value = found; return true; }
            if (found is GameObject go && typeof(Component).IsAssignableFrom(target))
            {
                var comp = go.GetComponent(target);
                if (comp != null) { value = comp; return true; }
                error = $"GameObject \"{go.name}\" ({handle}) has no {TypeName(target)} component";
                return false;
            }
            if (found is Component c && target == typeof(GameObject)) { value = c.gameObject; return true; }
            if (found is GameObject go2 && target.IsInterface)
            {
                var comp = go2.GetComponent(target);
                if (comp != null) { value = comp; return true; }
            }
            error = $"{handle} is a {found.GetType().Name}, not assignable to {TypeName(target)}";
            return false;
        }

        // ─── Binding ────────────────────────────────────────────

        internal static bool BindArguments(MethodInfo method, List<object> args, out object[] bound, out string error)
        {
            bound = null;
            error = null;
            if (method == null) { error = "method is null"; return false; }
            args ??= new List<object>();
            var ps = method.GetParameters();
            var name = MethodDisplayName(method);

            var hasParamArray = ps.Length > 0 && ps[ps.Length - 1].IsDefined(typeof(ParamArrayAttribute), false);
            if (args.Count > ps.Length && !hasParamArray)
            {
                error = $"{name} takes {ps.Length} argument(s), got {args.Count}";
                return false;
            }

            var result = new object[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                if (p.ParameterType.IsByRef)
                {
                    error = $"{name}: ref/out parameter '{p.Name}' is not supported";
                    return false;
                }

                var isParams = hasParamArray && i == ps.Length - 1;
                if (isParams)
                {
                    // Either a single array argument in the params slot, or the
                    // remaining arguments packed into one.
                    var rest = args.Skip(i).ToList();
                    object packed;
                    if (rest.Count == 1 && (rest[0] is List<object> || rest[0] == null))
                        packed = rest[0];
                    else
                        packed = rest;
                    if (!TryCoerce(packed, p.ParameterType, out var pv, out var pe))
                    {
                        error = $"argument {i} ('{p.Name}': {TypeName(p.ParameterType)}): {pe}";
                        return false;
                    }
                    result[i] = pv ?? Array.CreateInstance(p.ParameterType.GetElementType(), 0);
                    continue;
                }

                if (i < args.Count)
                {
                    if (!TryCoerce(args[i], p.ParameterType, out var v, out var e))
                    {
                        error = $"argument {i} ('{p.Name}': {TypeName(p.ParameterType)}): {e}";
                        return false;
                    }
                    result[i] = v;
                }
                else if (p.HasDefaultValue)
                {
                    result[i] = DefaultFor(p);
                }
                else
                {
                    error = $"missing required argument {i} ('{p.Name}': {TypeName(p.ParameterType)})";
                    return false;
                }
            }
            bound = result;
            return true;
        }

        internal static object DefaultFor(ParameterInfo p)
        {
            var t = p.ParameterType;
            if (p.HasDefaultValue)
            {
                var dv = p.DefaultValue;
                if (dv == null) return t.IsValueType && Nullable.GetUnderlyingType(t) == null ? Activator.CreateInstance(t) : null;
                // Enum defaults come back as the underlying integer on some runtimes.
                if (t.IsEnum && !t.IsInstanceOfType(dv)) return Enum.ToObject(t, dv);
                var nt = Nullable.GetUnderlyingType(t);
                if (nt != null && nt.IsEnum && !nt.IsInstanceOfType(dv)) return Enum.ToObject(nt, dv);
                return dv;
            }
            return t.IsValueType && Nullable.GetUnderlyingType(t) == null ? Activator.CreateInstance(t) : null;
        }

        // ─── Entry-point resolution ─────────────────────────────

        /// <summary>Splits "Ns.Type.Method" / "Type.Method" / "Method" at the last dot.</summary>
        internal static bool TryParseEntry(string entry, out string typeName, out string methodName, out string error)
        {
            typeName = null;
            methodName = null;
            error = null;
            var e = entry?.Trim();
            if (string.IsNullOrEmpty(e)) { error = "entry is empty"; return false; }
            if (e.EndsWith("()", StringComparison.Ordinal)) e = e.Substring(0, e.Length - 2).TrimEnd();
            var dot = e.LastIndexOf('.');
            var plus = e.LastIndexOf('+');
            var split = Math.Max(dot, plus);
            string type = null, method = e;
            if (split >= 0)
            {
                type = e.Substring(0, split);
                method = e.Substring(split + 1);
            }
            if (!IsIdentifier(method))
            {
                error = $"entry '{entry}': '{method}' is not a valid method name";
                return false;
            }
            if (type != null)
            {
                if (type.Length == 0 || !type.Split('.', '+').All(IsIdentifier))
                {
                    error = $"entry '{entry}': '{type}' is not a valid type name";
                    return false;
                }
            }
            typeName = type;
            methodName = method;
            return true;
        }

        private static bool IsIdentifier(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            var start = s[0] == '@' ? 1 : 0;
            if (s.Length <= start) return false;
            if (!(char.IsLetter(s[start]) || s[start] == '_')) return false;
            for (var i = start + 1; i < s.Length; i++)
                if (!(char.IsLetterOrDigit(s[i]) || s[i] == '_')) return false;
            return true;
        }

        /// <summary>
        /// "A.B.C" → ["A.B.C", "A.B+C", "A+B+C"]: nested types use '+' in
        /// reflection names, so retry the dots from the right as '+'.
        /// </summary>
        internal static List<string> NestedTypeVariants(string typeName)
        {
            var variants = new List<string> { typeName };
            var current = typeName;
            while (true)
            {
                var dot = current.LastIndexOf('.');
                if (dot < 0) break;
                // Only convert dots to the right of any existing '+'.
                var plus = current.IndexOf('+');
                if (plus >= 0 && dot > plus) break;
                current = current.Substring(0, dot) + "+" + current.Substring(dot + 1);
                variants.Add(current);
            }
            return variants;
        }

        /// <summary>Finds the types whose full (or namespace-less) name matches, with nested-type retry.</summary>
        internal static List<Type> FindTypes(IEnumerable<Type> types, string typeName)
        {
            var all = types?.Where(t => t != null).ToList() ?? new List<Type>();
            foreach (var variant in NestedTypeVariants(typeName))
            {
                var exact = all.Where(t => t.FullName == variant).ToList();
                if (exact.Count > 0) return exact;
                var suffix = all.Where(t => t.FullName != null &&
                                            (t.FullName.EndsWith("." + variant, StringComparison.Ordinal) ||
                                             t.FullName.EndsWith("+" + variant, StringComparison.Ordinal))).ToList();
                if (suffix.Count > 0) return suffix;
            }
            return new List<Type>();
        }

        private static bool IsUserType(Type t) =>
            t != null && !t.IsDefined(typeof(CompilerGeneratedAttribute), false) && !t.Name.Contains("<");

        private static IEnumerable<MethodInfo> PublicStaticMethods(Type t) =>
            t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
             .Where(m => !m.IsSpecialName && !m.IsGenericMethodDefinition);

        /// <summary>
        /// Resolves an explicit `entry` against the compiled types. Overloads
        /// are disambiguated by argument count.
        /// </summary>
        internal static MethodInfo ResolveEntry(IEnumerable<Type> types, string entry, int argCount, out string error)
        {
            error = null;
            if (!TryParseEntry(entry, out var typeName, out var methodName, out error)) return null;
            var all = types?.Where(IsUserType).ToList() ?? new List<Type>();

            List<Type> candidates;
            if (typeName == null)
            {
                candidates = all;
            }
            else
            {
                candidates = FindTypes(all, typeName);
                if (candidates.Count == 0)
                {
                    error = $"entry '{entry}': type '{typeName}' not found in the compiled code. Types: {ListNames(all.Select(t => t.FullName))}";
                    return null;
                }
            }

            var methods = candidates.SelectMany(PublicStaticMethods).Where(m => m.Name == methodName).ToList();
            if (methods.Count == 0)
            {
                var available = candidates.SelectMany(PublicStaticMethods).Select(MethodDisplayName);
                error = $"entry '{entry}': no public static method '{methodName}' found. Public static methods: {ListNames(available)}";
                return null;
            }
            return PickOverload(methods, argCount, entry, out error);
        }

        /// <summary>
        /// Prefer the public global McpCommand wrapper, then an unambiguous
        /// Run, the only public static method, or an unambiguous Main.
        /// </summary>
        internal static MethodInfo ResolveDefaultEntry(IEnumerable<Type> types, int argCount, out string error)
        {
            error = null;
            var all = types?.Where(IsUserType).ToList() ?? new List<Type>();

            var statics = all.SelectMany(PublicStaticMethods).ToList();
            var runs = statics.Where(m => m.Name == "Run").ToList();
            var wrapper = all.FirstOrDefault(t => t.IsPublic && t.FullName == "McpCommand");
            if (wrapper != null)
            {
                var entries = runs.Where(m => m.DeclaringType == wrapper).ToList();
                if (entries.Count != 0) return PickOverload(entries, argCount, "McpCommand.Run", out error);
            }
            if (runs.Count > 0) return PickOverload(runs, argCount, "Run", out error);
            if (statics.Count == 1) return statics[0];

            var mains = statics.Where(m => m.Name == "Main").ToList();
            if (mains.Count > 0) return PickOverload(mains, argCount, "Main", out error);

            error = statics.Count == 0
                ? "No public static method found in the compiled code. Define `public static object Run()` or pass `entry`."
                : $"No Run/Main method found and the code has {statics.Count} public static methods; pass `entry` to pick one: {ListNames(statics.Select(MethodDisplayName))}";
            return null;
        }

        private static MethodInfo PickOverload(List<MethodInfo> methods, int argCount, string label, out string error)
        {
            error = null;
            if (methods.Count == 1) return methods[0];
            var byCount = methods.Where(m => m.GetParameters().Length == argCount).ToList();
            if (byCount.Count == 1) return byCount[0];
            var byMin = methods.Where(m =>
            {
                var ps = m.GetParameters();
                var required = ps.Count(p => !p.HasDefaultValue && !p.IsDefined(typeof(ParamArrayAttribute), false));
                var variadic = ps.Length > 0 && ps[ps.Length - 1].IsDefined(typeof(ParamArrayAttribute), false);
                return argCount >= required && (variadic || argCount <= ps.Length);
            }).ToList();
            if (byMin.Count == 1) return byMin[0];
            error = $"entry '{label}' is ambiguous between {methods.Count} overloads: {ListNames(methods.Select(MethodDisplayName))}. Pass a qualified `entry` or adjust `args` to match exactly one.";
            return null;
        }

        // ─── Formatting ─────────────────────────────────────────

        internal static string MethodDisplayName(MethodInfo m)
        {
            var ps = string.Join(", ", m.GetParameters().Select(p =>
            {
                var parameter = TypeName(p.ParameterType) + " " + p.Name;
                if (p.IsDefined(typeof(ParamArrayAttribute), false)) return "params " + parameter;
                if (!p.HasDefaultValue) return parameter;
                var value = DefaultFor(p);
                var display = value is string s ? "\"" + s + "\"" : value is bool b ? (b ? "true" : "false")
                    : value == null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture);
                return parameter + " = " + display;
            }));
            var owner = m.DeclaringType != null ? m.DeclaringType.FullName?.Replace('+', '.') : "";
            return $"{owner}.{m.Name}({ps})";
        }

        internal static string TypeName(Type t)
        {
            if (t == null) return "null";
            var nt = Nullable.GetUnderlyingType(t);
            if (nt != null) return TypeName(nt) + "?";
            if (t.IsArray) return TypeName(t.GetElementType()) + "[]";
            if (t.IsGenericType)
            {
                var name = t.Name;
                var tick = name.IndexOf('`');
                if (tick >= 0) name = name.Substring(0, tick);
                return name + "<" + string.Join(", ", t.GetGenericArguments().Select(TypeName)) + ">";
            }
            if (t == typeof(int)) return "int";
            if (t == typeof(long)) return "long";
            if (t == typeof(float)) return "float";
            if (t == typeof(double)) return "double";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(string)) return "string";
            if (t == typeof(object)) return "object";
            return t.Name;
        }

        internal static string Describe(object json)
        {
            switch (json)
            {
                case null: return "null";
                case string s: return $"string \"{(s.Length > 40 ? s.Substring(0, 40) + "…" : s)}\"";
                case bool b: return $"boolean {(b ? "true" : "false")}";
                case double d: return $"number {d.ToString("R", CultureInfo.InvariantCulture)}";
                case long l: return $"number {l}";
                case ulong u: return $"number {u}";
                case int i: return $"number {i}";
                case List<object> list: return $"array[{list.Count}]";
                case Dictionary<string, object> dict: return $"object{{{string.Join(", ", dict.Keys.Take(5))}}}";
                default: return json.GetType().Name;
            }
        }

        private static string ListNames(IEnumerable<string> names)
        {
            var list = names.Where(n => !string.IsNullOrEmpty(n)).Distinct().Take(10).ToList();
            return list.Count == 0 ? "(none)" : string.Join(", ", list);
        }
    }
}

#endif
