// LiveReflectionTarget — the root a live-reflection call operates on, shared
// by reflect (get_value / list_members) and invoke_member:
//
//   target   any ObjectRefResolver handle (globalId, '/hierarchy/path',
//            instanceId, guid, 'Assets/…' path, name) → that object
//   component (with a GameObject — or Component — target) → a component on
//            that GameObject, by type name ("Rigidbody", "MyGame.Player",
//            a base class/interface, "BoxCollider[1]" for the 2nd one)
//   type     (instead of target) → static members of a type
//
// Plus ResolveTypeName: type names with C# aliases (int, string, …), array
// suffixes and nested-type dots — for genericArgs / argTypes.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using UnityEngine;

namespace UnityMCP
{
    internal sealed class LiveReflectionTarget
    {
        /// <summary>The live instance (null for a static root).</summary>
        public object Instance;
        /// <summary>Runtime type of Instance, or the static type.</summary>
        public Type Type;
        public UnityEngine.Object UnityObject => Instance as UnityEngine.Object;
        public bool IsStatic => Instance == null;

        /// <summary>Identity block for results: a Describe handle, or {static type}.</summary>
        public Dictionary<string, object> Describe()
        {
            if (UnityObject != null) return ObjectRefResolver.Describe(UnityObject);
            return new Dictionary<string, object> { { "static", true }, { "type", Type?.FullName } };
        }

        private static readonly Regex IndexedName = new Regex(@"^(?<name>.+?)\s*\[\s*(?<index>\d+)\s*\]$", RegexOptions.Compiled);

        private static readonly Dictionary<string, Type> Aliases = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            { "object", typeof(object) }, { "string", typeof(string) }, { "bool", typeof(bool) }, { "char", typeof(char) },
            { "byte", typeof(byte) }, { "sbyte", typeof(sbyte) }, { "short", typeof(short) }, { "ushort", typeof(ushort) },
            { "int", typeof(int) }, { "uint", typeof(uint) }, { "long", typeof(long) }, { "ulong", typeof(ulong) },
            { "float", typeof(float) }, { "double", typeof(double) }, { "decimal", typeof(decimal) }
        };

        /// <summary>
        /// Resolve args `target` (+ optional `component`) or `type` (alias
        /// `typeName` when <paramref name="allowTypeNameAlias"/>). Errors are
        /// structured tool errors (INVALID_ARGS / OBJECT_NOT_FOUND).
        /// </summary>
        public static bool TryResolve(Dictionary<string, object> args, out LiveReflectionTarget target, out Dictionary<string, object> error, bool allowTypeNameAlias = false)
        {
            target = null;
            error = null;
            var hasTarget = args != null && args.TryGetValue("target", out var rawTarget) && rawTarget != null && rawTarget.ToString().Length > 0;
            var typeName = ToolRegistry.GetString(args, "type");
            if (string.IsNullOrEmpty(typeName) && allowTypeNameAlias && !hasTarget) typeName = ToolRegistry.GetString(args, "typeName");
            var component = ToolRegistry.GetString(args, "component");

            if (hasTarget && !string.IsNullOrEmpty(typeName))
            {
                error = ToolError.InvalidArgs("Pass either `target` (a live object) or `type` (static members), not both.",
                    suggestion: "To pick a component on a GameObject target use `component`.");
                return false;
            }

            if (hasTarget)
            {
                if (!ObjectRefResolver.TryResolve(args, out var obj, out error)) return false;
                if (!string.IsNullOrEmpty(component))
                {
                    if (!TryPickComponent(obj, component, out var comp, out error)) return false;
                    obj = comp;
                }
                target = new LiveReflectionTarget { Instance = obj, Type = obj.GetType() };
                return true;
            }

            if (!string.IsNullOrEmpty(component))
            {
                error = ToolError.InvalidArgs("`component` needs a GameObject `target`.");
                return false;
            }

            if (string.IsNullOrEmpty(typeName))
            {
                error = ToolError.InvalidArgs("Pass `target` (object handle: globalId, '/hierarchy/path', instanceId, guid, asset path or name) or `type` (a type name, for static members).");
                return false;
            }

            var type = ResolveTypeName(typeName, out var typeError);
            if (type == null)
            {
                error = typeError;
                return false;
            }
            target = new LiveReflectionTarget { Type = type };
            return true;
        }

        /// <summary>Pick a component on the GameObject behind <paramref name="obj"/> by type name ("Name" or "Name[n]").</summary>
        public static bool TryPickComponent(UnityEngine.Object obj, string component, out Component picked, out Dictionary<string, object> error)
        {
            picked = null;
            error = null;
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go == null)
            {
                error = ToolError.InvalidArgs($"`component` needs a GameObject target; '{obj.name}' is a {obj.GetType().Name}.");
                return false;
            }

            var name = component.Trim();
            var ordinal = 0;
            var m = IndexedName.Match(name);
            if (m.Success)
            {
                name = m.Groups["name"].Value.Trim();
                ordinal = int.Parse(m.Groups["index"].Value);
            }

            var all = go.GetComponents<Component>().Where(c => c != null).ToList();
            var matches = all.Where(c =>
                string.Equals(c.GetType().Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.GetType().FullName, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
            {
                // A base class or interface ("Collider", "Renderer", "IDamageable").
                Type baseType = null;
                try { baseType = ReflectionTools.ResolveType(name, out _); } catch { }
                if (baseType != null)
                    matches = all.Where(c => baseType.IsInstanceOfType(c)).ToList();
            }

            var names = all.Select(c => c.GetType().Name).Distinct().ToList();
            if (matches.Count == 0)
            {
                var dym = StringSuggest.Closest(name, names);
                var extra = new Dictionary<string, object> { { "available", names.Cast<object>().ToList() } };
                if (dym != null) extra["didYouMean"] = dym;
                error = ToolError.Make(ToolErrorCodes.ObjectNotFound,
                    $"GameObject '{go.name}' has no component '{name}'" + (dym != null ? $" — did you mean '{dym}'?" : "."),
                    "Pass one of the component type names listed in `available`.", false, extra);
                return false;
            }
            if (ordinal >= matches.Count)
            {
                error = ToolError.InvalidArgs($"GameObject '{go.name}' has {matches.Count} '{name}' component(s); index [{ordinal}] is out of range.");
                return false;
            }
            picked = matches[ordinal];
            return true;
        }

        /// <summary>
        /// A type by C# alias, full name, simple name (unique across loaded
        /// assemblies), nested name with dots, with an optional "[]" suffix.
        /// Null + a structured error (ambiguous / not found) otherwise.
        /// </summary>
        public static Type ResolveTypeName(string name, out Dictionary<string, object> error)
        {
            error = null;
            var n = (name ?? "").Trim();
            if (n.Length == 0)
            {
                error = ToolError.InvalidArgs("type name is empty");
                return null;
            }
            if (n.EndsWith("[]", StringComparison.Ordinal))
            {
                var elem = ResolveTypeName(n.Substring(0, n.Length - 2), out error);
                return elem?.MakeArrayType();
            }
            if (Aliases.TryGetValue(n, out var alias)) return alias;

            List<string> ambiguous = null;
            foreach (var variant in RunCommandArgs.NestedTypeVariants(n))
            {
                Type t = null;
                try { t = ReflectionTools.ResolveType(variant, out ambiguous); } catch { }
                if (t != null) return t;
                if (ambiguous != null && ambiguous.Count > 0) break;
            }
            if (ambiguous != null && ambiguous.Count > 0)
            {
                error = ToolError.InvalidArgs($"Type name '{n}' is ambiguous — use a full name.",
                    suggestion: "Pass one of the full names listed in `matches`.");
                error["matches"] = ambiguous.Cast<object>().ToList();
                return null;
            }
            error = ToolError.NotFound($"Type '{n}'", null, "Use the full name (Namespace.Type); reflect action:\"search\" query:\"<part of the name>\" finds it.");
            return null;
        }

        /// <summary>True when <paramref name="given"/> names <paramref name="t"/> (alias, simple, pretty or full name; ref/out prefixes ignored).</summary>
        public static bool TypeNameMatches(string given, Type t)
        {
            if (string.IsNullOrEmpty(given) || t == null) return false;
            var g = given.Trim();
            foreach (var prefix in new[] { "ref ", "out ", "in ", "params " })
                if (g.StartsWith(prefix, StringComparison.Ordinal)) g = g.Substring(prefix.Length).Trim();
            g = g.TrimEnd('&');
            if (t.IsByRef) t = t.GetElementType();
            if (t == null) return false;
            return string.Equals(g, t.Name, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(g, t.FullName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(g, t.FullName?.Replace('+', '.'), StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(g, ReflectionTools.PrettyName(t), StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(g, RunCommandArgs.TypeName(t), StringComparison.OrdinalIgnoreCase);
        }
    }
}

#endif
