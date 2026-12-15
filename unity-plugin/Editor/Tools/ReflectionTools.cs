// ReflectionTools — reflect: live C# API verification (get_type, get_member, search).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

namespace UnityMCP
{
    internal static class ReflectionTools
    {
        private const int MaxTypeMembers = 200;
        private const int MaxSearchResults = 50;

        private const int MaxValuePaths = 50;
        private const int DefaultListLimit = 100;
        private const int MaxListLimit = 500;

        internal const string TargetSchema = "{\"type\":[\"string\",\"number\",\"object\"]}";

        /// <summary>The object-handle forms a `target` parameter accepts, shared by the tools that take one.</summary>
        internal const string TargetHandle = "Object handle: globalId (stable across reloads), '/Root/Child' path, instanceId, asset guid, 'Assets/…' path or GameObject name; or {globalId|instanceId|hierarchyPath|name}.";

        [MCPTool("reflect", Description = "Inspect C# types and live state. Look up signatures or query private members on target or static type. get_value runs property getters, including project code. Use invoke_member for calls and writes.",
            Details = "Inspect the live C# API surface AND live private state. API: get_type, get_member (all overloads, public + non-public), search (type names): verify a signature before writing code. Live state: get_value reads up to 50 member paths of ANY visibility from a live object (`target`, + `component` on a GameObject) or a static `type`, e.g. 'm_Health', 'controller.m_State.current', 'items[3].name', 'lookup[\"key\"]'; each path answers its value or its own error without failing the call. get_value INVOKES property getters (project code runs); instancing getters such as Renderer.material are read as their shared* form outside play mode. list_members lists members with value previews. To CHANGE state or call methods use invoke_member." + "\n\n" +
                "Live state: get_value reads up to 50 member paths from a live object (`target` handle, + `component` on a GameObject) or a static `type` — fields/properties of ANY visibility incl. base-class privates, dotted with indexers: 'm_Health', 'controller.m_State.current', 'items[3].name', 'lookup[\"key\"]', 'list[-1]' — each path answers {path, value, type} or its own {error, reason, segment, didYouMean, available} without failing the call; Unity objects come back as handles (globalId/instanceId/hierarchyPath) usable as `target`. get_value INVOKES property getters (project code runs, so a getter with side effects has them); the instancing getters Renderer.material/materials, MeshFilter.mesh and Collider.material are read as sharedMaterial/sharedMaterials/sharedMesh/sharedMaterial outside play mode (they would clone the asset into the scene) — the entry then carries `mappedTo` + `note`; in play mode the real getter runs. list_members lists fields/properties/methods (non-public included by default) with declaring type, static flag and a capped value preview for fields; filter with query/memberKinds, page with offset/limit. To CHANGE state or call methods use invoke_member.", ReadOnly = true, Tags = new[] { "scripts/eval" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "get_type", "get_member", "search", "get_value", "list_members" }, Description = "get_type: full type info + members; get_member: all overloads of one member; search: substring search over type full names; get_value: read member paths from a live object / static type; list_members: members of a live object / type with value previews")]
        [MCPParam("typeName", Description = "get_type/get_member: full ('UnityEngine.Texture2D') or simple name (ambiguous matches are listed). Alias: type.")]
        [MCPParam("memberName", Description = "Member name for get_member (method/property/field/event name). Alias: `member`.")]
        [MCPParam("member", Description = "Alias of memberName (get_member), as invoke_member spells it.")]
        [MCPParam("memberFilter", Description = "get_type only: case-insensitive substring filter on member names")]
        [MCPParam("query", Description = "search: case-insensitive substring matched against type full names (min 3 chars). list_members: case-insensitive substring filter on member names.")]
        [MCPParam("assemblyFilter", Description = "search only: case-insensitive substring filter on assembly name")]
        [MCPParam("includeNonPublic", Type = "boolean", Description = "Include non-public members/types. Defaults: get_value, list_members, get_member, search → true; get_type → false (public API only).")]
        [MCPParam("target", JsonSchema = TargetSchema, Description = "get_value / list_members: " + TargetHandle)]
        [MCPParam("component", Description = "get_value / list_members with a GameObject target: read this component instead — type name ('Rigidbody', 'MyGame.Player', a base class or interface); 'BoxCollider[1]' picks the 2nd of several.")]
        [MCPParam("type", Description = "get_value / list_members without target: a type whose STATIC members are read (full or unique simple name). get_type / get_member: alias of typeName; search: alias of query.")]
        [MCPParam("paths", Type = "array", ItemType = "string", Description = "get_value: up to 50 member paths (dotted, with [int] / [\"key\"] indexers; negative int = from the end). A single `path` string is accepted too.")]
        [MCPParam("path", Description = "get_value: one member path (alternative to paths).")]
        [MCPParam("depth", Type = "number", Description = "get_value: how deep plain objects/collections are expanded (default 3, max 8). Unity objects are never expanded — read a path into them instead.")]
        [MCPParam("memberKinds", Type = "array", ItemType = "string", Description = "list_members: only these kinds — field, property, method, event (default all).")]
        [MCPParam("includeInherited", Type = "boolean", Description = "list_members: include members declared by base types (default true).")]
        [MCPParam("includeUnityBase", Type = "boolean", Description = "list_members: also list members declared by UnityEngine.Object/Component/Behaviour/MonoBehaviour/ScriptableObject (default false — they are noise for scripts).")]
        [MCPParam("offset", Type = "number", Description = "list_members: index of the first member to return (default 0).")]
        [MCPParam("limit", Type = "number", Description = "list_members: page size (default 100, max 500).")]
        internal static object Reflect(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "get_type":
                    return GetTypeInfo(args);
                case "get_member":
                    return GetMemberInfo(args);
                case "search":
                    return SearchTypes(args);
                case "get_value":
                    return GetValues(args);
                case "list_members":
                    return ListMembers(args);
                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }

        // ─── get_value ────────────────────────────────────────────

        private static object GetValues(Dictionary<string, object> args)
        {
            var paths = new List<string>();
            if (args.TryGetValue("paths", out var rawPaths) && rawPaths != null)
            {
                if (rawPaths is List<object> list)
                {
                    foreach (var p in list)
                        if (p != null && p.ToString().Trim().Length > 0) paths.Add(p.ToString().Trim());
                }
                else if (rawPaths.ToString().Trim().Length > 0)
                {
                    paths.Add(rawPaths.ToString().Trim());
                }
            }
            var single = ToolRegistry.GetString(args, "path");
            if (!string.IsNullOrWhiteSpace(single)) paths.Add(single.Trim());

            if (paths.Count == 0)
                return ToolError.InvalidArgs("get_value needs `paths` (array of member paths) or `path`.",
                    suggestion: "e.g. paths: [\"m_Health\", \"controller.m_State\", \"items[0].name\"]; reflect list_members shows what exists.");
            if (paths.Count > MaxValuePaths)
                return ToolError.InvalidArgs($"get_value reads at most {MaxValuePaths} paths per call (got {paths.Count}).",
                    suggestion: "Split the paths over several calls.");

            if (!LiveReflectionTarget.TryResolve(args, out var root, out var error, allowTypeNameAlias: true))
                return error;

            var includeNonPublic = ToolRegistry.GetBool(args, "includeNonPublic", true);
            var depth = Math.Max(0, Math.Min(8, ToolRegistry.GetInt(args, "depth", 3)));

            var values = new List<object>();
            var errors = 0;
            foreach (var path in paths)
            {
                var entry = new Dictionary<string, object> { { "path", path } };
                var r = MemberPathResolver.Resolve(root.Instance, root.Type, path, includeNonPublic);
                if (r.Ok)
                {
                    var json = new ReflectedValueJson { MaxDepth = depth };
                    entry["value"] = json.ToJson(r.Value);
                    var runtime = r.Value?.GetType();
                    entry["type"] = PrettyName(runtime ?? r.DeclaredType);
                    if (runtime != null && r.DeclaredType != null && runtime != r.DeclaredType)
                        entry["declaredType"] = PrettyName(r.DeclaredType);
                    if (json.Truncated) entry["truncated"] = true;
                    if (r.Mappings != null && r.Mappings.Count > 0)
                    {
                        entry["mappedTo"] = r.Mappings.Cast<object>().ToList();
                        entry["note"] = r.MappingNote;
                    }
                }
                else
                {
                    errors++;
                    foreach (var kv in r.ErrorFields()) entry[kv.Key] = kv.Value;
                }
                values.Add(entry);
            }

            var result = new Dictionary<string, object>
            {
                { "target", root.Describe() },
                { "type", root.Type.FullName },
                { "values", values },
                { "count", values.Count },
                { "errorCount", errors }
            };
            if (errors > 0 && errors == values.Count)
                result["note"] = "No path resolved; each entry carries its error, didYouMean and available member names. reflect list_members shows everything readable.";
            return result;
        }

        // ─── list_members ─────────────────────────────────────────

        private static readonly string[] MemberKinds = { "field", "property", "method", "event" };

        private static bool IsUnityBaseType(Type t) =>
            t == typeof(object) || t == typeof(UnityEngine.Object) || t == typeof(UnityEngine.Component) ||
            t == typeof(UnityEngine.Behaviour) || t == typeof(UnityEngine.MonoBehaviour) || t == typeof(UnityEngine.ScriptableObject);

        private static object ListMembers(Dictionary<string, object> args)
        {
            if (!LiveReflectionTarget.TryResolve(args, out var root, out var error, allowTypeNameAlias: true))
                return error;

            var includeNonPublic = ToolRegistry.GetBool(args, "includeNonPublic", true);
            var includeInherited = ToolRegistry.GetBool(args, "includeInherited", true);
            var includeUnityBase = ToolRegistry.GetBool(args, "includeUnityBase", false);
            var query = ToolRegistry.GetString(args, "query");
            var offset = Math.Max(0, ToolRegistry.GetInt(args, "offset", 0));
            var limit = Math.Max(1, Math.Min(MaxListLimit, ToolRegistry.GetInt(args, "limit", DefaultListLimit)));

            var kinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args.TryGetValue("memberKinds", out var rawKinds) && rawKinds is List<object> kindList)
            {
                foreach (var k in kindList)
                {
                    var kind = k?.ToString().Trim().ToLowerInvariant();
                    if (kind == "properties") kind = "property";
                    else if (kind != null && kind.EndsWith("s", StringComparison.Ordinal)) kind = kind.Substring(0, kind.Length - 1);
                    if (string.IsNullOrEmpty(kind)) continue;
                    if (Array.IndexOf(MemberKinds, kind) < 0)
                    {
                        var dym = StringSuggest.Closest(kind, MemberKinds);
                        return ToolError.InvalidArgs($"memberKinds: unknown kind '{k}' (use field, property, method, event){(dym != null ? $" — did you mean '{dym}'?" : "")}.");
                    }
                    kinds.Add(kind);
                }
            }
            bool Want(string kind) => kinds.Count == 0 || kinds.Contains(kind);
            bool Matches(string name) => string.IsNullOrEmpty(query) || name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

            var instance = root.Instance;
            var isUnityTarget = instance is UnityEngine.Object;
            var flags = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
            if (includeNonPublic) flags |= BindingFlags.NonPublic;

            var members = new List<Dictionary<string, object>>();
            var seenMethods = new HashSet<string>(StringComparer.Ordinal);
            var stoppedAt = (string)null;

            for (var t = root.Type; t != null; t = t.BaseType)
            {
                if (t != root.Type)
                {
                    if (!includeInherited) break;
                    if (!includeUnityBase && IsUnityBaseType(t)) { stoppedAt = t.FullName; break; }
                }

                if (Want("field"))
                {
                    foreach (var f in SafeGet(() => t.GetFields(flags)).OrderBy(f => f.Name, StringComparer.Ordinal))
                    {
                        if (MemberPathResolver.IsCompilerGenerated(f.Name) || !Matches(f.Name)) continue;
                        var entry = new Dictionary<string, object>
                        {
                            { "kind", "field" },
                            { "name", f.Name },
                            { "type", PrettyName(f.FieldType) },
                            { "declaringType", PrettyName(f.DeclaringType) },
                            { "isStatic", f.IsStatic },
                            { "visibility", Visibility(f) }
                        };
                        if (f.IsLiteral) entry["const"] = true;
                        else if (f.IsInitOnly) entry["readonly"] = true;
                        if (isUnityTarget && !f.IsStatic) entry["serialized"] = IsUnitySerialized(f);
                        if (f.IsStatic || instance != null)
                        {
                            try
                            {
                                var preview = new ReflectedValueJson { MaxDepth = 1, MaxElements = 5, MaxStringLength = 200, MaxNodes = 40, DescribeNestedObjects = false };
                                entry["value"] = preview.ToJson(f.GetValue(f.IsStatic ? null : instance));
                                if (preview.Truncated) entry["valueTruncated"] = true;
                            }
                            catch (Exception ex)
                            {
                                entry["valueError"] = MemberPathResolver.Unwrap(ex).Message;
                            }
                        }
                        members.Add(entry);
                    }
                }

                if (Want("property"))
                {
                    foreach (var p in SafeGet(() => t.GetProperties(flags)).OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (MemberPathResolver.IsCompilerGenerated(p.Name) || !Matches(p.Name)) continue;
                        var getter = p.GetGetMethod(true);
                        var setter = p.GetSetMethod(true);
                        var accessor = getter ?? setter;
                        var entry = new Dictionary<string, object>
                        {
                            { "kind", "property" },
                            { "name", p.Name },
                            { "type", PrettyName(p.PropertyType) },
                            { "declaringType", PrettyName(p.DeclaringType) },
                            { "isStatic", accessor != null && accessor.IsStatic },
                            { "visibility", accessor != null ? Visibility(accessor) : "?" },
                            { "canRead", getter != null },
                            { "canWrite", setter != null }
                        };
                        if (getter != null && setter != null && Visibility(getter) != Visibility(setter))
                            entry["setterVisibility"] = Visibility(setter);
                        var indexParams = p.GetIndexParameters();
                        if (indexParams.Length > 0)
                            entry["indexer"] = FormatParameters(indexParams);
                        members.Add(entry);
                    }
                }

                if (Want("method"))
                {
                    foreach (var m in SafeGet(() => t.GetMethods(flags)).OrderBy(m => m.Name, StringComparer.Ordinal))
                    {
                        if (m.IsSpecialName || MemberPathResolver.IsCompilerGenerated(m.Name) || !Matches(m.Name)) continue;
                        // An override is listed once, at its most-derived declaration.
                        var key = m.Name + FormatParameters(m.GetParameters()) + (m.IsGenericMethodDefinition ? "`" + m.GetGenericArguments().Length : "");
                        if (!seenMethods.Add(key)) continue;
                        members.Add(new Dictionary<string, object>
                        {
                            { "kind", "method" },
                            { "name", m.Name },
                            { "signature", MethodSignature(m) },
                            { "returnType", PrettyName(m.ReturnType) },
                            { "declaringType", PrettyName(m.DeclaringType) },
                            { "isStatic", m.IsStatic },
                            { "visibility", Visibility(m) }
                        });
                    }
                }

                if (Want("event"))
                {
                    foreach (var e in SafeGet(() => t.GetEvents(flags)).OrderBy(e => e.Name, StringComparer.Ordinal))
                    {
                        if (MemberPathResolver.IsCompilerGenerated(e.Name) || !Matches(e.Name)) continue;
                        var add = e.GetAddMethod(true);
                        members.Add(new Dictionary<string, object>
                        {
                            { "kind", "event" },
                            { "name", e.Name },
                            { "type", PrettyName(e.EventHandlerType) },
                            { "declaringType", PrettyName(e.DeclaringType) },
                            { "isStatic", add != null && add.IsStatic },
                            { "visibility", add != null ? Visibility(add) : "?" }
                        });
                    }
                }
            }

            var page = members.Skip(offset).Take(limit).Cast<object>().ToList();
            var result = new Dictionary<string, object>
            {
                { "target", root.Describe() },
                { "type", root.Type.FullName },
                { "total", members.Count },
                { "offset", offset },
                { "count", page.Count },
                { "members", page }
            };
            if (offset + page.Count < members.Count) result["nextOffset"] = offset + page.Count;
            if (stoppedAt != null) result["stoppedAtBaseType"] = stoppedAt;
            if (root.IsStatic) result["note"] = "Static root: value previews are shown for static fields only.";
            return result;
        }

        private static T[] SafeGet<T>(Func<T[]> get)
        {
            try { return get() ?? Array.Empty<T>(); }
            catch { return Array.Empty<T>(); }
        }

        internal static string Visibility(FieldInfo f) =>
            f.IsPublic ? "public" : f.IsPrivate ? "private" : f.IsFamily ? "protected" : f.IsAssembly ? "internal" : f.IsFamilyOrAssembly ? "protected internal" : "private protected";

        internal static string Visibility(MethodBase m) =>
            m.IsPublic ? "public" : m.IsPrivate ? "private" : m.IsFamily ? "protected" : m.IsAssembly ? "internal" : m.IsFamilyOrAssembly ? "protected internal" : "private protected";

        /// <summary>Would Unity serialize this field on a UnityEngine.Object (so Undo / SetDirty cover it)? Heuristic: instance, writable, not [NonSerialized], public or [SerializeField]/[SerializeReference].</summary>
        internal static bool IsUnitySerialized(FieldInfo f)
        {
            if (f == null || f.IsStatic || f.IsLiteral || f.IsInitOnly || f.IsNotSerialized) return false;
            if (f.IsPublic) return true;
            try
            {
                return f.IsDefined(typeof(UnityEngine.SerializeField), true) || f.IsDefined(typeof(UnityEngine.SerializeReference), true);
            }
            catch { return false; }
        }

        // ─── get_type ─────────────────────────────────────────────

        internal const string GetTypeExample = "reflect {action:\"get_type\", typeName:\"UnityEngine.Transform\"}";
        internal const string GetMemberExample = "reflect {action:\"get_member\", typeName:\"UnityEngine.Object\", memberName:\"GetInstanceID\"}";
        internal const string SearchExample = "reflect {action:\"search\", query:\"Texture2D\"}";

        /// <summary>
        /// `primary` or its alias (the spelling invoke_member / wait_for use);
        /// conflicting values are INVALID_ARGS instead of a silent pick.
        /// </summary>
        private static string ArgOrAlias(Dictionary<string, object> args, string primary, string alias, string example, ref Dictionary<string, object> error)
        {
            var a = ToolRegistry.GetString(args, primary);
            var b = ToolRegistry.GetString(args, alias);
            if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && a != b)
            {
                error ??= ToolError.InvalidArgs($"`{primary}` ('{a}') and its alias `{alias}` ('{b}') disagree; pass one of them.",
                    new List<object> { new Dictionary<string, object> { { "kind", "conflict" }, { "name", primary }, { "alias", alias }, { "message", $"'{primary}' and '{alias}' disagree." } } },
                    "Example: " + example);
                return null;
            }
            return string.IsNullOrEmpty(a) ? b : a;
        }

        /// <summary>INVALID_ARGS naming every missing argument, with a complete example call.</summary>
        private static Dictionary<string, object> MissingArgs(string action, string example, params (string name, string alias, bool missing)[] args)
        {
            var problems = new List<object>();
            var names = new List<string>();
            foreach (var (name, alias, missing) in args)
            {
                if (!missing) continue;
                names.Add(name);
                problems.Add(new Dictionary<string, object> { { "kind", "missingRequired" }, { "name", name }, { "alias", alias }, { "message", $"'{name}' (alias '{alias}') is required for {action}." } });
            }
            return ToolError.InvalidArgs($"{string.Join(" and ", names)} {(names.Count > 1 ? "are" : "is")} required for reflect {action}.", problems, "Example: " + example);
        }

        private static object GetTypeInfo(Dictionary<string, object> args)
        {
            Dictionary<string, object> argError = null;
            var typeName = ArgOrAlias(args, "typeName", "type", GetTypeExample, ref argError);
            if (argError != null) return argError;
            if (string.IsNullOrEmpty(typeName))
                return MissingArgs("get_type", GetTypeExample, ("typeName", "type", true));

            var type = ResolveType(typeName, out var ambiguous);
            if (ambiguous != null)
                return new Dictionary<string, object>
                {
                    { "error", $"Simple name '{typeName}' is ambiguous — use one of the full names" },
                    { "matches", ambiguous }
                };
            if (type == null)
                return new Dictionary<string, object> { { "error", $"Type not found: {typeName}" } };

            var memberFilter = ToolRegistry.GetString(args, "memberFilter");

            var result = new Dictionary<string, object>
            {
                { "fullName", type.FullName },
                { "assembly", type.Assembly.GetName().Name },
                { "baseType", type.BaseType != null ? PrettyName(type.BaseType) : null },
                { "interfaces", type.GetInterfaces().Select(PrettyName).ToList() },
                { "isStatic", type.IsAbstract && type.IsSealed },
                { "isAbstract", type.IsAbstract },
                { "isEnum", type.IsEnum },
                { "isGenericType", type.IsGenericType }
            };

            if (type.IsEnum)
            {
                result["enumValues"] = Enum.GetNames(type).ToList();
                return result;
            }

            bool Matches(string name) =>
                string.IsNullOrEmpty(memberFilter) || name.IndexOf(memberFilter, StringComparison.OrdinalIgnoreCase) >= 0;

            var remaining = MaxTypeMembers;
            var truncated = false;

            List<string> Take(IEnumerable<string> items)
            {
                var list = new List<string>();
                foreach (var item in items)
                {
                    if (remaining <= 0) { truncated = true; break; }
                    list.Add(item);
                    remaining--;
                }
                return list;
            }

            // Public API by default; includeNonPublic adds non-public members
            // (declared or inherited-visible), prefixed with their visibility.
            var includeNonPublic = ToolRegistry.GetBool(args, "includeNonPublic", false);
            var memberFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
            if (includeNonPublic) memberFlags |= BindingFlags.NonPublic;

            string Vis(MethodBase m) => m == null || m.IsPublic ? "" : Visibility(m) + " ";

            result["constructors"] = Take(type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | (includeNonPublic ? BindingFlags.NonPublic : 0))
                .Where(c => Matches(type.Name))
                .Select(c => Vis(c) + PrettyName(type) + FormatParameters(c.GetParameters())));

            result["methods"] = Take(type.GetMethods(memberFlags)
                .Where(m => !m.IsSpecialName && !MemberPathResolver.IsCompilerGenerated(m.Name) && Matches(m.Name))
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .Select(m => Vis(m) + MethodSignature(m)));

            result["properties"] = Take(type.GetProperties(memberFlags)
                .Where(p => Matches(p.Name))
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => Vis(p.GetGetMethod(true) ?? p.GetSetMethod(true)) + PropertySignature(p)));

            result["fields"] = Take(type.GetFields(memberFlags)
                .Where(f => !f.IsSpecialName && !MemberPathResolver.IsCompilerGenerated(f.Name) && Matches(f.Name))
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => (f.IsPublic ? "" : Visibility(f) + " ") + FieldSignature(f)));

            result["events"] = Take(type.GetEvents(memberFlags)
                .Where(e => Matches(e.Name))
                .OrderBy(e => e.Name, StringComparer.Ordinal)
                .Select(e => $"{PrettyName(e.EventHandlerType)} {e.Name}"));

            if (!includeNonPublic)
                result["note"] = "Public members only; pass includeNonPublic:true for private/internal ones (and reflect list_members on a live target for values).";

            if (truncated)
                result["truncated"] = true;

            return result;
        }

        // ─── get_member ───────────────────────────────────────────

        private static object GetMemberInfo(Dictionary<string, object> args)
        {
            Dictionary<string, object> argError = null;
            var typeName = ArgOrAlias(args, "typeName", "type", GetMemberExample, ref argError);
            var memberName = ArgOrAlias(args, "memberName", "member", GetMemberExample, ref argError);
            if (argError != null) return argError;
            if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(memberName))
                return MissingArgs("get_member", GetMemberExample, ("typeName", "type", string.IsNullOrEmpty(typeName)), ("memberName", "member", string.IsNullOrEmpty(memberName)));

            var type = ResolveType(typeName, out var ambiguous);
            if (ambiguous != null)
                return new Dictionary<string, object>
                {
                    { "error", $"Simple name '{typeName}' is ambiguous — use one of the full names" },
                    { "matches", ambiguous }
                };
            if (type == null)
                return new Dictionary<string, object> { { "error", $"Type not found: {typeName}" } };

            // FlattenHierarchy walks inherited static members; instance members
            // of base types are returned by GetMember on the derived type anyway.
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.Instance | BindingFlags.Static |
                                       BindingFlags.FlattenHierarchy;

            var includeNonPublic = ToolRegistry.GetBool(args, "includeNonPublic", true);

            List<MemberInfo> members;
            try
            {
                members = type.GetMember(memberName, flags).ToList();
                // Private members of base classes are invisible to GetMember on
                // the derived type: walk the chain for them explicitly.
                for (var b = type.BaseType; b != null; b = b.BaseType)
                {
                    foreach (var m in b.GetMember(memberName, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                        if (!members.Any(x => x.MetadataToken == m.MetadataToken && x.Module == m.Module)) members.Add(m);
                }
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "error", $"GetMember failed: {ex.Message}" } };
            }

            if (!includeNonPublic)
                members = members.Where(IsPublicMember).ToList();

            if (members.Count == 0)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    foreach (var m in type.GetMembers(flags))
                        if (!MemberPathResolver.IsCompilerGenerated(m.Name) && !(m is MethodBase mb && mb.IsSpecialName)) names.Add(m.Name);
                }
                catch { }
                var dym = StringSuggest.Closest(memberName, names);
                var notFound = ToolError.NotFound($"Member '{memberName}' on {type.FullName}", null,
                    (dym != null ? $"Did you mean '{dym}'? " : "") + "reflect get_type (includeNonPublic:true) lists the members.");
                notFound["error"] = $"Member '{memberName}' not found on {type.FullName} (searched {(includeNonPublic ? "public + non-public" : "public")}, including inherited)" + (dym != null ? $" — did you mean '{dym}'?" : "");
                if (dym != null) notFound["didYouMean"] = dym;
                return notFound;
            }

            var overloads = new List<Dictionary<string, object>>();
            foreach (var member in members)
            {
                var entry = new Dictionary<string, object>
                {
                    { "memberType", member.MemberType.ToString() },
                    { "declaringType", member.DeclaringType != null ? member.DeclaringType.FullName : null }
                };

                switch (member)
                {
                    case MethodInfo m:
                        entry["signature"] = MethodSignature(m);
                        entry["visibility"] = Visibility(m);
                        entry["isStatic"] = m.IsStatic;
                        entry["isPublic"] = m.IsPublic;
                        entry["parameters"] = m.GetParameters().Select(ParameterDetail).ToList();
                        entry["returnType"] = PrettyName(m.ReturnType);
                        break;
                    case ConstructorInfo c:
                        entry["signature"] = PrettyName(type) + FormatParameters(c.GetParameters());
                        entry["isStatic"] = c.IsStatic;
                        entry["isPublic"] = c.IsPublic;
                        entry["parameters"] = c.GetParameters().Select(ParameterDetail).ToList();
                        break;
                    case PropertyInfo p:
                        entry["signature"] = PropertySignature(p);
                        entry["isStatic"] = (p.GetMethod ?? p.SetMethod)?.IsStatic ?? false;
                        entry["propertyType"] = PrettyName(p.PropertyType);
                        entry["canRead"] = p.CanRead;
                        entry["canWrite"] = p.CanWrite;
                        break;
                    case FieldInfo f:
                        entry["signature"] = FieldSignature(f);
                        entry["visibility"] = Visibility(f);
                        entry["isStatic"] = f.IsStatic;
                        entry["isPublic"] = f.IsPublic;
                        entry["fieldType"] = PrettyName(f.FieldType);
                        break;
                    case EventInfo e:
                        entry["signature"] = $"{PrettyName(e.EventHandlerType)} {e.Name}";
                        entry["isStatic"] = e.AddMethod?.IsStatic ?? false;
                        break;
                    default:
                        entry["signature"] = member.ToString();
                        break;
                }

                var obsolete = GetObsoleteMessage(member);
                if (obsolete != null)
                    entry["obsolete"] = obsolete;

                overloads.Add(entry);
            }

            return new Dictionary<string, object>
            {
                { "type", type.FullName },
                { "member", memberName },
                { "overloads", overloads }
            };
        }

        private static bool IsPublicMember(MemberInfo m)
        {
            switch (m)
            {
                case MethodBase mb: return mb.IsPublic;
                case FieldInfo f: return f.IsPublic;
                case PropertyInfo p: return (p.GetGetMethod(false) ?? p.GetSetMethod(false)) != null;
                case EventInfo e: return e.GetAddMethod(false) != null;
                case Type t: return t.IsNestedPublic || t.IsPublic;
                default: return true;
            }
        }

        // ─── search ───────────────────────────────────────────────

        private static object SearchTypes(Dictionary<string, object> args)
        {
            var query = ToolRegistry.GetString(args, "query");
            if (string.IsNullOrEmpty(query)) query = ToolRegistry.GetString(args, "typeName");
            if (string.IsNullOrEmpty(query)) query = ToolRegistry.GetString(args, "type");
            if (string.IsNullOrEmpty(query))
                return MissingArgs("search", SearchExample, ("query", "typeName", true));
            if (query.Length < 3)
                return ToolError.InvalidArgs($"query '{query}' is too short: search needs at least 3 characters.",
                    new List<object> { new Dictionary<string, object> { { "kind", "tooShort" }, { "name", "query" }, { "message", "'query' needs at least 3 characters." } } },
                    "Example: " + SearchExample);

            var assemblyFilter = ToolRegistry.GetString(args, "assemblyFilter");
            var includeNonPublicTypes = ToolRegistry.GetBool(args, "includeNonPublic", true);

            var results = new List<Dictionary<string, object>>();
            var truncated = false;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;

                string assemblyName;
                try { assemblyName = assembly.GetName().Name; }
                catch { continue; }

                if (!string.IsNullOrEmpty(assemblyFilter) &&
                    assemblyName.IndexOf(assemblyFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                foreach (var type in GetTypesSafe(assembly))
                {
                    var fullName = type.FullName;
                    if (fullName == null) continue;
                    if (fullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (!includeNonPublicTypes && !type.IsVisible) continue;

                    if (results.Count >= MaxSearchResults)
                    {
                        truncated = true;
                        break;
                    }

                    results.Add(new Dictionary<string, object>
                    {
                        { "fullName", fullName },
                        { "assembly", assemblyName }
                    });
                }

                if (truncated) break;
            }

            var result = new Dictionary<string, object>
            {
                { "count", results.Count },
                { "results", results }
            };
            if (truncated)
                result["truncated"] = true;
            return result;
        }

        // ─── Type resolution ──────────────────────────────────────

        /// <summary>
        /// Resolve a type by full name, or by simple name across all loaded
        /// assemblies. When a simple name matches multiple types, returns null
        /// and sets <paramref name="ambiguousFullNames"/> to the candidates.
        /// </summary>
        internal static Type ResolveType(string typeName, out List<string> ambiguousFullNames)
        {
            ambiguousFullNames = null;

            // Fast paths: assembly-qualified or mscorlib-resolvable full name.
            var direct = Type.GetType(typeName, false);
            if (direct != null) return direct;

            var fullNameMatches = new List<Type>();
            var simpleNameMatches = new List<Type>();

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;

                // Full-name lookup per assembly is cheap and avoids GetTypes.
                try
                {
                    var t = assembly.GetType(typeName, false);
                    if (t != null)
                    {
                        fullNameMatches.Add(t);
                        continue;
                    }
                }
                catch { /* fall through to scan */ }

                if (typeName.IndexOf('.') >= 0) continue; // full name given; no simple-name scan

                foreach (var type in GetTypesSafe(assembly))
                {
                    if (string.Equals(type.Name, typeName, StringComparison.Ordinal))
                        simpleNameMatches.Add(type);
                }
            }

            if (fullNameMatches.Count > 0)
                return fullNameMatches[0];

            if (simpleNameMatches.Count == 1)
                return simpleNameMatches[0];

            if (simpleNameMatches.Count > 1)
            {
                ambiguousFullNames = simpleNameMatches
                    .Select(t => t.FullName)
                    .Distinct()
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
                return null;
            }

            return null;
        }

        private static Type[] GetTypesSafe(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null).ToArray(); }
            catch { return Array.Empty<Type>(); }
        }

        // ─── Signature formatting ─────────────────────────────────

        internal static string MethodSignature(MethodInfo m)
        {
            var sb = new StringBuilder();
            if (m.IsStatic) sb.Append("static ");
            sb.Append(PrettyName(m.ReturnType)).Append(' ').Append(m.Name);
            if (m.IsGenericMethod)
                sb.Append('<').Append(string.Join(", ", m.GetGenericArguments().Select(PrettyName))).Append('>');
            sb.Append(FormatParameters(m.GetParameters()));
            return sb.ToString();
        }

        internal static string PropertySignature(PropertyInfo p)
        {
            var accessors = new List<string>();
            if (p.CanRead) accessors.Add("get");
            if (p.CanWrite) accessors.Add("set");
            var isStatic = (p.GetMethod ?? p.SetMethod)?.IsStatic == true;
            var prefix = isStatic ? "static " : "";
            return $"{prefix}{PrettyName(p.PropertyType)} {p.Name} {{ {string.Join("; ", accessors)}; }}";
        }

        internal static string FieldSignature(FieldInfo f)
        {
            var prefix = f.IsLiteral ? "const " : f.IsStatic ? "static " : "";
            if (f.IsInitOnly) prefix += "readonly ";
            return $"{prefix}{PrettyName(f.FieldType)} {f.Name}";
        }

        internal static string FormatParameters(ParameterInfo[] parameters)
        {
            var parts = parameters.Select(p =>
            {
                var s = "";
                if (p.ParameterType.IsByRef)
                    s += p.IsOut ? "out " : p.IsIn ? "in " : "ref ";
                s += PrettyName(p.ParameterType) + " " + p.Name;
                if (p.HasDefaultValue)
                    s += " = " + FormatDefaultValue(p.DefaultValue);
                return s;
            });
            return "(" + string.Join(", ", parts) + ")";
        }

        private static Dictionary<string, object> ParameterDetail(ParameterInfo p)
        {
            var detail = new Dictionary<string, object>
            {
                { "name", p.Name },
                { "type", PrettyName(p.ParameterType) }
            };
            if (p.ParameterType.IsByRef)
                detail["modifier"] = p.IsOut ? "out" : p.IsIn ? "in" : "ref";
            if (p.HasDefaultValue)
                detail["default"] = FormatDefaultValue(p.DefaultValue);
            return detail;
        }

        private static string FormatDefaultValue(object value)
        {
            if (value == null) return "null";
            if (value is string s) return "\"" + s + "\"";
            if (value is bool b) return b ? "true" : "false";
            if (value is char c) return "'" + c + "'";
            if (value is float f) return f.ToString(System.Globalization.CultureInfo.InvariantCulture) + "f";
            if (value.GetType().IsEnum) return value.GetType().Name + "." + value;
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static readonly Dictionary<Type, string> PrimitiveNames = new Dictionary<Type, string>
        {
            { typeof(void), "void" },
            { typeof(object), "object" },
            { typeof(string), "string" },
            { typeof(bool), "bool" },
            { typeof(char), "char" },
            { typeof(byte), "byte" },
            { typeof(sbyte), "sbyte" },
            { typeof(short), "short" },
            { typeof(ushort), "ushort" },
            { typeof(int), "int" },
            { typeof(uint), "uint" },
            { typeof(long), "long" },
            { typeof(ulong), "ulong" },
            { typeof(float), "float" },
            { typeof(double), "double" },
            { typeof(decimal), "decimal" }
        };

        /// <summary>C#-friendly type name: primitives, arrays, generics, nullable, nested types with '.'.</summary>
        internal static string PrettyName(Type type)
        {
            if (type == null) return "?";

            if (type.IsByRef)
                return PrettyName(type.GetElementType());

            if (PrimitiveNames.TryGetValue(type, out var primitive))
                return primitive;

            if (type.IsArray)
            {
                var rank = type.GetArrayRank();
                return PrettyName(type.GetElementType()) + "[" + new string(',', rank - 1) + "]";
            }

            var nullableInner = Nullable.GetUnderlyingType(type);
            if (nullableInner != null)
                return PrettyName(nullableInner) + "?";

            var name = type.Name;
            if (type.IsNested && !type.IsGenericParameter && type.DeclaringType != null)
                name = type.DeclaringType.Name + "." + name;

            if (type.IsGenericType)
            {
                var backtick = name.IndexOf('`');
                if (backtick >= 0) name = name.Substring(0, backtick);
                var argNames = type.GetGenericArguments().Select(PrettyName);
                return name + "<" + string.Join(", ", argNames) + ">";
            }

            return name;
        }

        private static string GetObsoleteMessage(MemberInfo member)
        {
            try
            {
                var attr = member.GetCustomAttribute<ObsoleteAttribute>();
                if (attr == null) return null;
                return string.IsNullOrEmpty(attr.Message) ? "(obsolete, no message)" : attr.Message;
            }
            catch { return null; }
        }
    }
}

#endif
