// InvokeMemberTools — invoke_member: call methods (any visibility) and assign
// member paths on LIVE objects or static types, without compiling code.
//
//   call      — overload resolution by `argTypes` or by argument count +
//               coercibility (RunCommandArgs coercion: numbers, enums,
//               Vector/Color/Quaternion, object handles → UnityEngine.Object /
//               Component), generic methods via `genericArgs`, ref/out values
//               reported back, Task/Task<T> awaited (timeoutMs), IEnumerator
//               methods reported as coroutines and only run on request.
//   set_value — MemberPathResolver path, last segment assigned, value-type
//               containers written back up the chain (struct-in-field).
//
// UnityEngine.Objects on the path are Undo-recorded inside one
// AuthoringUndoScope (one Ctrl+Z), SetDirty'd, prefab-instance modifications
// recorded and their scene marked dirty (edit mode). Undo only covers
// Unity-SERIALIZED state: the result's `undo.coverage` says when a write
// (e.g. a private non-[SerializeField] field) will not be reverted.
// dryRun:true resolves everything and returns the plan without invoking
// (and without running project-defined property getters on the path).
//
// Static-call policy (StaticCallPolicy): static methods declared in the
// framework namespaces (System*, Microsoft*, Mono*, UnityEngine*,
// UnityEditor*) need confirm:true — they reach files, prefs and editor state
// outside the target — except a small allow-list of side-effect-free ones
// (Math/Mathf, vector/color helpers, string formatting, AssetDatabase lookups,
// File/Directory.Exists, JsonUtility.ToJson, Find* queries, prefs Get*/HasKey,
// Application/SystemInfo/Time/EditorApplication getters). A hard deny-list
// (file/asset delete-move-replace, *Prefs.DeleteAll, Process.Start,
// Environment.Exit/FailFast, EditorApplication.Exit, Application.Quit) is
// refused with NOT_SUPPORTED (destructive:true) — confirm does NOT unlock it.
// set_value with a static framework root/member needs confirm too. dryRun is
// never gated by confirm (deny-listed calls are refused even then).

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;

namespace UnityMCP
{
    /// <summary>Collects Debug.Log output while a reflected call runs.</summary>
    internal sealed class LogCapture : IDisposable
    {
        private const int MaxLogs = 200;
        public readonly List<object> Logs = new List<object>();
        private bool _disposed;

        public LogCapture() { Application.logMessageReceived += OnLog; }

        private void OnLog(string message, string stackTrace, LogType type)
        {
            if (Logs.Count >= MaxLogs) return;
            var entry = new Dictionary<string, object> { { "type", type.ToString() }, { "message", message } };
            if ((type == LogType.Error || type == LogType.Exception) && !string.IsNullOrEmpty(stackTrace))
                entry["stackTrace"] = stackTrace.Length > 2000 ? stackTrace.Substring(0, 2000) : stackTrace;
            Logs.Add(entry);
        }

        public void AttachTo(Dictionary<string, object> response)
        {
            if (response != null && Logs.Count > 0) response["logs"] = new List<object>(Logs);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Application.logMessageReceived -= OnLog;
        }
    }

    /// <summary>Method lookup, overload resolution and argument binding for invoke_member call (pure apart from object-handle coercion).</summary>
    internal static class InvokeBinder
    {
        /// <summary>Every method callable on <paramref name="type"/> (own + inherited, overrides listed once at the most-derived level).</summary>
        public static List<MethodInfo> CollectMethods(Type type, bool instance, bool includeNonPublic)
        {
            var flags = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Static;
            if (instance) flags |= BindingFlags.Instance;
            if (includeNonPublic) flags |= BindingFlags.NonPublic;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<MethodInfo>();
            for (var t = type; t != null; t = t.BaseType)
            {
                MethodInfo[] declared;
                try { declared = t.GetMethods(flags); }
                catch { continue; }
                foreach (var m in declared)
                {
                    var key = m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.FullName ?? p.ParameterType.Name)) + ")" +
                              (m.IsGenericMethodDefinition ? "`" + m.GetGenericArguments().Length : "");
                    if (seen.Add(key)) list.Add(m);
                }
            }
            return list;
        }

        public static string Signature(MethodInfo m)
        {
            var owner = m.DeclaringType != null ? ReflectionTools.PrettyName(m.DeclaringType) + "." : "";
            var vis = m.IsPublic ? "" : ReflectionTools.Visibility(m) + " ";
            var stat = m.IsStatic ? "static " : "";
            var generic = m.IsGenericMethod ? "<" + string.Join(", ", m.GetGenericArguments().Select(ReflectionTools.PrettyName)) + ">" : "";
            return $"{vis}{stat}{ReflectionTools.PrettyName(m.ReturnType)} {owner}{m.Name}{generic}{ReflectionTools.FormatParameters(m.GetParameters())}";
        }

        /// <summary>
        /// Pick the method named <paramref name="name"/> on <paramref name="type"/>
        /// and bind <paramref name="args"/>. Overloads: `argTypes` filter →
        /// candidates whose parameters the args coerce to → exact parameter
        /// count → best natural JSON fit → otherwise a structured ambiguity
        /// error listing the overloads.
        /// </summary>
        public static bool TryResolve(Type type, bool hasInstance, string name, List<object> args, List<string> argTypes, Type[] genericArgs,
            bool includeNonPublic, out MethodInfo method, out object[] bound, out Dictionary<string, object> error)
        {
            method = null;
            bound = null;
            error = null;
            args ??= new List<object>();

            var all = CollectMethods(type, hasInstance, includeNonPublic);
            var named = all.Where(m => m.Name == name).ToList();
            var owner = ReflectionTools.PrettyName(type);

            if (named.Count == 0)
            {
                if (!includeNonPublic && CollectMethods(type, hasInstance, true).Any(m => m.Name == name))
                {
                    error = ToolError.InvalidArgs($"'{owner}.{name}' is not public; pass includeNonPublic:true (the default) to call it.");
                    return false;
                }
                if (!hasInstance && CollectMethods(type, true, includeNonPublic).Any(m => m.Name == name))
                {
                    error = ToolError.InvalidArgs($"'{owner}.{name}' is an instance method; pass `target` (a live object) instead of `type`.");
                    return false;
                }
                if (MemberPathResolver.FindDataMember(type, name, hasInstance, true, true) != null)
                {
                    error = ToolError.InvalidArgs($"'{owner}.{name}' is a field or property, not a method.",
                        suggestion: "Read it with reflect action:\"get_value\", assign it with invoke_member action:\"set_value\" (path).");
                    return false;
                }
                var names = all.Where(m => !MemberPathResolver.IsCompilerGenerated(m.Name)).Select(m => m.Name).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
                var dym = StringSuggest.Closest(name, names);
                error = ToolError.NotFound($"Method '{name}' on {owner}", null,
                    (dym != null ? $"Did you mean '{dym}'? " : "") + "reflect list_members memberKinds:[\"method\"] lists the callable methods.");
                error["error"] = $"{owner} has no {(hasInstance ? "" : "static ")}method '{name}'" + (dym != null ? $" — did you mean '{dym}'?" : ".");
                if (dym != null) error["didYouMean"] = dym;
                error["available"] = names.Where(n => !n.StartsWith("get_", StringComparison.Ordinal) && !n.StartsWith("set_", StringComparison.Ordinal) &&
                                                      !n.StartsWith("add_", StringComparison.Ordinal) && !n.StartsWith("remove_", StringComparison.Ordinal))
                                          .Take(40).Cast<object>().ToList();
                return false;
            }

            List<MethodInfo> candidates;
            if (genericArgs != null && genericArgs.Length > 0)
            {
                candidates = new List<MethodInfo>();
                var problems = new List<object>();
                foreach (var m in named.Where(m => m.IsGenericMethodDefinition))
                {
                    if (m.GetGenericArguments().Length != genericArgs.Length)
                    {
                        problems.Add($"{Signature(m)}: takes {m.GetGenericArguments().Length} type argument(s)");
                        continue;
                    }
                    try { candidates.Add(m.MakeGenericMethod(genericArgs)); }
                    catch (ArgumentException ex) { problems.Add($"{Signature(m)}: {ex.Message}"); }
                }
                if (candidates.Count == 0)
                {
                    error = ToolError.InvalidArgs($"No generic overload of '{owner}.{name}' accepts {genericArgs.Length} type argument(s) [{string.Join(", ", genericArgs.Select(ReflectionTools.PrettyName))}].",
                        suggestion: "Match genericArgs to the method's type parameters (count and constraints).");
                    error["overloads"] = named.Select(Signature).Cast<object>().ToList();
                    if (problems.Count > 0) error["problems"] = problems;
                    return false;
                }
            }
            else
            {
                candidates = named.Where(m => !m.IsGenericMethodDefinition).ToList();
                if (candidates.Count == 0)
                {
                    error = ToolError.InvalidArgs($"'{owner}.{name}' is generic; pass genericArgs (type names), e.g. [\"UnityEngine.Rigidbody\"].");
                    error["overloads"] = named.Select(Signature).Cast<object>().ToList();
                    return false;
                }
            }

            if (argTypes != null)
            {
                var byTypes = candidates.Where(m =>
                {
                    var ps = m.GetParameters();
                    if (ps.Length != argTypes.Count) return false;
                    for (var i = 0; i < ps.Length; i++)
                        if (!LiveReflectionTarget.TypeNameMatches(argTypes[i], ps[i].ParameterType)) return false;
                    return true;
                }).ToList();
                if (byTypes.Count == 0)
                {
                    error = ToolError.InvalidArgs($"No overload of '{owner}.{name}' has parameter types ({string.Join(", ", argTypes)}).",
                        suggestion: "Use the parameter type names shown in `overloads` (C# aliases like int/string, simple or full names).");
                    error["overloads"] = candidates.Select(Signature).Cast<object>().ToList();
                    return false;
                }
                candidates = byTypes;
            }

            var bindable = new List<(MethodInfo m, object[] b, int score)>();
            var bindErrors = new List<object>();
            string firstBindError = null;
            foreach (var m in candidates)
            {
                if (TryBind(m, args, out var b, out var e)) bindable.Add((m, b, Score(m, args)));
                else
                {
                    firstBindError ??= e;
                    bindErrors.Add($"{Signature(m)}: {e}");
                }
            }

            if (bindable.Count == 0)
            {
                error = candidates.Count == 1
                    ? ToolError.InvalidArgs($"Cannot bind `args` to {Signature(candidates[0])}: {firstBindError}",
                        suggestion: "Pass `args` positionally, one per parameter (out parameters take a null placeholder or may be omitted at the end); object handles (instanceId, globalId, '/path', {assetPath}) coerce to UnityEngine.Object/Component parameters.")
                    : ToolError.InvalidArgs($"None of the {candidates.Count} overloads of '{owner}.{name}' accepts these {args.Count} argument(s).",
                        suggestion: "Match `args` to one overload, or pick it with argTypes.");
                error["overloads"] = candidates.Select(Signature).Cast<object>().ToList();
                error["bindErrors"] = bindErrors;
                return false;
            }

            if (bindable.Count > 1)
            {
                var exact = bindable.Where(x => x.m.GetParameters().Length == args.Count).ToList();
                if (exact.Count >= 1 && exact.Count < bindable.Count) bindable = exact;
            }
            if (bindable.Count > 1)
            {
                var best = bindable.Max(x => x.score);
                bindable = bindable.Where(x => x.score == best).ToList();
            }
            if (bindable.Count > 1)
            {
                error = ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"'{owner}.{name}' is ambiguous: {bindable.Count} overloads accept these arguments.",
                    "Pass argTypes (one type name per parameter, e.g. [\"int\"] or [\"UnityEngine.Vector3\", \"float\"]) to pick one.",
                    false,
                    new Dictionary<string, object>
                    {
                        { "ambiguous", true },
                        { "overloads", bindable.Select(x => Signature(x.m)).Cast<object>().ToList() }
                    });
                return false;
            }

            method = bindable[0].m;
            bound = bindable[0].b;
            return true;
        }

        /// <summary>
        /// Strict positional binding: every parameter without a default needs an
        /// argument (out parameters excepted — they take a placeholder or may be
        /// omitted at the end); ref values are coerced to the element type.
        /// </summary>
        public static bool TryBind(MethodInfo m, List<object> args, out object[] bound, out string error)
        {
            bound = null;
            error = null;
            args ??= new List<object>();
            var ps = m.GetParameters();
            var hasParams = ps.Length > 0 && ps[ps.Length - 1].IsDefined(typeof(ParamArrayAttribute), false);
            if (args.Count > ps.Length && !hasParams)
            {
                error = $"takes {ps.Length} argument(s), got {args.Count}";
                return false;
            }

            var result = new object[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                var pt = p.ParameterType;
                var elem = pt.IsByRef ? pt.GetElementType() : pt;
                var label = $"argument {i} ('{p.Name}': {ReflectionTools.PrettyName(pt)})";

                if (hasParams && i == ps.Length - 1)
                {
                    var rest = args.Skip(i).ToList();
                    object packed = rest.Count == 1 && (rest[0] is List<object> || rest[0] == null) ? rest[0] : rest;
                    if (!RunCommandArgs.TryCoerce(packed, pt, out var pv, out var pe)) { error = $"{label}: {pe}"; return false; }
                    result[i] = pv ?? Array.CreateInstance(pt.GetElementType(), 0);
                    continue;
                }

                if (p.IsOut)
                {
                    result[i] = elem.IsValueType ? Activator.CreateInstance(elem) : null;
                    continue;
                }

                if (i < args.Count)
                {
                    if (!RunCommandArgs.TryCoerce(args[i], elem, out var v, out var e)) { error = $"{label}: {e}"; return false; }
                    result[i] = v;
                }
                else if (p.HasDefaultValue || p.IsOptional)
                {
                    result[i] = RunCommandArgs.DefaultFor(p);
                }
                else
                {
                    error = $"missing {label}";
                    return false;
                }
            }
            bound = result;
            return true;
        }

        /// <summary>How naturally the JSON args fit the parameters (tie-break between overloads that all bind).</summary>
        private static int Score(MethodInfo m, List<object> args)
        {
            var ps = m.GetParameters();
            var score = 0;
            for (var i = 0; i < args.Count && i < ps.Length; i++)
            {
                var t = ps[i].ParameterType;
                if (t.IsByRef) t = t.GetElementType();
                t = Nullable.GetUnderlyingType(t) ?? t;
                var a = args[i];
                switch (a)
                {
                    case string _ when t == typeof(string): score += 2; break;
                    case string _ when t.IsEnum: score += 1; break;
                    case bool _ when t == typeof(bool): score += 2; break;
                    case long _ when IsIntegral(t): score += 2; break;
                    case long _ when t == typeof(float) || t == typeof(double) || t == typeof(decimal): score += 1; break;
                    case double _ when t == typeof(float) || t == typeof(double) || t == typeof(decimal): score += 2; break;
                    case double _ when IsIntegral(t): score += 1; break;
                    case List<object> _ when t.IsArray || (t.IsGenericType && typeof(IEnumerable).IsAssignableFrom(t)): score += 2; break;
                    case Dictionary<string, object> _ when t.IsValueType: score += 1; break;
                    default:
                        if (t != typeof(object)) score += 1;
                        break;
                }
            }
            return score;
        }

        private static bool IsIntegral(Type t) =>
            t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) ||
            t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort) || t == typeof(sbyte);
    }

    internal enum StaticCallRisk
    {
        /// <summary>Runs without confirm (project code, instance calls, allow-listed framework statics).</summary>
        Free,
        /// <summary>Framework static outside the allow-list: needs confirm:true.</summary>
        NeedsConfirm,
        /// <summary>Destructive framework static: always refused, confirm does not unlock it.</summary>
        Blocked
    }

    /// <summary>Which static calls / static writes invoke_member gates (pure: names in, verdict out).</summary>
    internal static class StaticCallPolicy
    {
        /// <summary>Deny-list by type: member names refused outright (exact names).</summary>
        private static readonly Dictionary<string, string[]> BlockedMembers = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            { "System.Diagnostics.Process", new[] { "Start" } },
            { "System.Environment", new[] { "Exit", "FailFast" } },
            { "UnityEditor.EditorApplication", new[] { "Exit" } },
            { "UnityEngine.Application", new[] { "Quit" } },
            { "UnityEditor.EditorPrefs", new[] { "DeleteAll" } },
            { "UnityEngine.PlayerPrefs", new[] { "DeleteAll" } }
        };

        /// <summary>File-system types whose *Delete* / *Move* / *Replace* members (any visibility) are refused outright.</summary>
        private static readonly HashSet<string> FileSystemTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.IO.File", "System.IO.Directory", "UnityEditor.FileUtil"
        };

        /// <summary>Framework types whose every static method is side-effect free (pure math / formatting / value helpers).</summary>
        private static readonly HashSet<string> SafeTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.Math", "System.MathF", "System.String", "System.Convert", "System.BitConverter", "System.Guid",
            "System.TimeSpan", "System.DateTime", "System.Decimal", "System.IO.Path",
            "UnityEngine.Mathf", "UnityEngine.Vector2", "UnityEngine.Vector3", "UnityEngine.Vector4",
            "UnityEngine.Vector2Int", "UnityEngine.Vector3Int", "UnityEngine.Quaternion", "UnityEngine.Color",
            "UnityEngine.Color32", "UnityEngine.Matrix4x4", "UnityEngine.Rect", "UnityEngine.Hash128", "UnityEditor.GUID"
        };

        /// <summary>Exceptions inside <see cref="SafeTypes"/>: members with a side effect.</summary>
        private static readonly HashSet<string> UnsafeInSafeTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.IO.Path.GetTempFileName" // creates a file
        };

        /// <summary>Individually allow-listed read-only framework statics.</summary>
        private static readonly HashSet<string> SafeMembers = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.IO.File.Exists", "System.IO.Directory.Exists",
            "UnityEditor.AssetDatabase.GetAssetPath", "UnityEditor.AssetDatabase.FindAssets",
            "UnityEditor.AssetDatabase.AssetPathToGUID", "UnityEditor.AssetDatabase.GUIDToAssetPath",
            "UnityEditor.AssetDatabase.GetMainAssetTypeAtPath", "UnityEditor.AssetDatabase.LoadAssetAtPath",
            "UnityEditor.AssetDatabase.GetDependencies", "UnityEditor.AssetDatabase.IsValidFolder",
            "UnityEditor.AssetDatabase.GetSubFolders", "UnityEditor.AssetDatabase.GetLabels",
            "UnityEditor.AssetDatabase.Contains", "UnityEditor.AssetDatabase.IsMainAsset", "UnityEditor.AssetDatabase.IsSubAsset",
            "UnityEngine.JsonUtility.ToJson", "UnityEngine.JsonUtility.FromJson", "UnityEditor.EditorJsonUtility.ToJson",
            "UnityEngine.Object.FindObjectsByType", "UnityEngine.Object.FindFirstObjectByType", "UnityEngine.Object.FindAnyObjectByType",
            "UnityEngine.Object.FindObjectsOfType", "UnityEngine.Object.FindObjectOfType",
            "UnityEngine.GameObject.Find", "UnityEngine.GameObject.FindWithTag", "UnityEngine.GameObject.FindGameObjectWithTag",
            "UnityEngine.GameObject.FindGameObjectsWithTag", "UnityEngine.Resources.FindObjectsOfTypeAll",
            "UnityEditor.EditorPrefs.HasKey", "UnityEditor.EditorPrefs.GetInt", "UnityEditor.EditorPrefs.GetFloat",
            "UnityEditor.EditorPrefs.GetString", "UnityEditor.EditorPrefs.GetBool",
            "UnityEngine.PlayerPrefs.HasKey", "UnityEngine.PlayerPrefs.GetInt", "UnityEngine.PlayerPrefs.GetFloat", "UnityEngine.PlayerPrefs.GetString"
        };

        /// <summary>Types whose static property GETTERS (get_*) are allow-listed.</summary>
        private static readonly HashSet<string> SafeGetterTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "UnityEngine.Application", "UnityEngine.SystemInfo", "UnityEngine.Time", "UnityEditor.EditorApplication"
        };

        /// <summary>Verdict for a method about to be invoked. Instance methods and project code are Free.</summary>
        public static StaticCallRisk Classify(MethodInfo method)
        {
            if (method == null || !method.IsStatic) return StaticCallRisk.Free;
            var t = method.DeclaringType;
            if (t == null) return StaticCallRisk.Free;
            if (t.IsGenericType && !t.IsGenericTypeDefinition) t = t.GetGenericTypeDefinition();
            if (t.IsPrimitive) return StaticCallRisk.Free; // int.Parse, float.TryParse, ...
            return Classify(t.Namespace, TypeKey(t), method.Name);
        }

        /// <summary>Pure core: <paramref name="typeFullName"/> is Namespace.Type (nested types with '+').</summary>
        public static StaticCallRisk Classify(string ns, string typeFullName, string memberName)
        {
            if (IsBlocked(typeFullName, memberName)) return StaticCallRisk.Blocked;
            if (!MemberPathResolver.IsFrameworkNamespace(ns)) return StaticCallRisk.Free;
            if (IsAllowListed(typeFullName, memberName)) return StaticCallRisk.Free;
            return StaticCallRisk.NeedsConfirm;
        }

        public static bool IsBlocked(string typeFullName, string memberName)
        {
            if (string.IsNullOrEmpty(typeFullName) || string.IsNullOrEmpty(memberName)) return false;
            if (BlockedMembers.TryGetValue(typeFullName, out var names) && Array.IndexOf(names, memberName) >= 0) return true;
            if (FileSystemTypes.Contains(typeFullName))
                return memberName.IndexOf("Delete", StringComparison.Ordinal) >= 0 ||
                       memberName.IndexOf("Move", StringComparison.Ordinal) >= 0 ||
                       memberName.IndexOf("Replace", StringComparison.Ordinal) >= 0;
            if (typeFullName == "UnityEditor.AssetDatabase")
                return memberName.IndexOf("Delete", StringComparison.Ordinal) >= 0 ||
                       memberName.IndexOf("Trash", StringComparison.Ordinal) >= 0;
            return false;
        }

        public static bool IsAllowListed(string typeFullName, string memberName)
        {
            if (string.IsNullOrEmpty(typeFullName) || string.IsNullOrEmpty(memberName)) return false;
            if (memberName.StartsWith("set_", StringComparison.Ordinal) || memberName.StartsWith("add_", StringComparison.Ordinal) ||
                memberName.StartsWith("remove_", StringComparison.Ordinal))
                return false;
            var key = typeFullName + "." + memberName;
            if (SafeTypes.Contains(typeFullName)) return !UnsafeInSafeTypes.Contains(key);
            if (SafeMembers.Contains(key)) return true;
            return memberName.StartsWith("get_", StringComparison.Ordinal) && SafeGetterTypes.Contains(typeFullName);
        }

        /// <summary>
        /// set_value: a static framework root (`type` = a UnityEngine/UnityEditor/System... type,
        /// or a first member declared by one) or a static framework member as the
        /// assigned (last) segment needs confirm. Null when free, else the reason.
        /// </summary>
        public static string StaticWriteReason(LiveReflectionTarget root, PathResult r)
        {
            if (root == null || r == null || r.Steps.Count == 0) return null;
            if (root.IsStatic)
            {
                if (root.Type != null && MemberPathResolver.IsFrameworkNamespace(root.Type.Namespace))
                    return $"static root {root.Type.FullName} is a framework type";
                var firstOwner = r.Steps[0].Member?.DeclaringType;
                if (firstOwner != null && MemberPathResolver.IsFrameworkNamespace(firstOwner.Namespace))
                    return $"'{r.Steps[0].PathText}' is a static member of the framework type {firstOwner.FullName}";
            }
            var last = r.Steps[r.Steps.Count - 1];
            var lastOwner = last.Member?.DeclaringType;
            if (lastOwner != null && IsStaticMember(last.Member) && MemberPathResolver.IsFrameworkNamespace(lastOwner.Namespace))
                return $"'{last.PathText}' is a static member of the framework type {lastOwner.FullName}";
            return null;
        }

        private static bool IsStaticMember(MemberInfo m)
        {
            switch (m)
            {
                case FieldInfo f: return f.IsStatic;
                case PropertyInfo p:
                    var accessor = p.GetSetMethod(true) ?? p.GetGetMethod(true);
                    return accessor != null && accessor.IsStatic;
                default: return false;
            }
        }

        internal static string TypeKey(Type t) => t.FullName ?? ((t.Namespace != null ? t.Namespace + "." : "") + t.Name);

        /// <summary>The structured refusal for a deny-listed call (NOT_SUPPORTED, destructive:true — confirm cannot unlock it).</summary>
        public static Dictionary<string, object> BlockedError(MethodInfo method, string signature)
        {
            var t = method.DeclaringType;
            var member = (t != null ? ReflectionTools.PrettyName(t) + "." : "") + method.Name;
            return ToolError.Make(ToolErrorCodes.NotSupported,
                $"Refusing to call {member}: this is destructive (deletes/moves/replaces files or assets, wipes preferences, quits the editor or starts an external process). " +
                "invoke_member never runs it — confirm:true does NOT unlock it.",
                "Use a dedicated tool (e.g. manage_asset delete/move, which preview with dryRun and ask for confirm) or ask the user to do it by hand.",
                false,
                new Dictionary<string, object>
                {
                    { "destructive", true },
                    { "blocked", true },
                    { "member", member },
                    { "method", signature }
                });
        }
    }

    internal static class InvokeMemberTools
    {
        private const int DefaultTimeoutMs = 30_000;

        [MCPTool("invoke_member", Destructive = true, Tags = new[] { "scripts/eval" },
            Description = "Invoke live methods or set member values. Reflection includes private and static state. Use target and optional component, or type for statics. Preview with dryRun before invoking project code. Undo may be partial. System and engine static calls and writes can require confirm:true. Destructive static operations remain blocked.",
            Details = "Call a method or assign a member on a LIVE object or static type via reflection, non-public members included, no compilation. Faster and more precise than run_command for private state. Root: `target` (+ `component` on a GameObject) or `type` (static). call: `member` with `args` (coerced like run_command's; overloads by argTypes or arg count; genericArgs) → {result, returnType, outArgs, logs}; a returned Task is awaited (timeoutMs). set_value: `path` (reflect get_value grammar, e.g. 'm_Settings.range.min', 'items[2]') + `value`. UnityEngine.Objects on the path are Undo-recorded as one Ctrl+Z step (undo.coverage warns when Undo cannot restore). dryRun:true returns the plan without invoking anything. CONFIRM: static calls and static set_value into System*/Microsoft*/Mono*/UnityEngine*/UnityEditor* namespaces need confirm:true, except side-effect-free ones; destructive statics (file delete/move, AssetDatabase.DeleteAsset, *Prefs.DeleteAll, Process.Start, Exit/Quit) are ALWAYS refused, and confirm does not unlock them." + "\n\n" +
                "Call a method or assign a member on a LIVE object or static type via reflection — non-public members included, no compilation (faster and more precise than run_command for poking private state). Root: `target` (object handle: globalId, '/hierarchy/path', instanceId, guid, asset path, name; + `component` on a GameObject) or `type` (static). action call: `member` = method name; overloads resolve by `argTypes` (type names) or by arg count + coercibility (ambiguity returns the overload list); `args` are coerced like run_command's (numbers, strings, enums, Vector2/3/4, Color, Quaternion, arrays/lists, string-keyed dicts, UnityEngine.Object/Component from any object handle); generic methods take `genericArgs`; returns {result, returnType, outArgs (ref/out values), logs}; Task/Task<T> results are awaited (timeoutMs, default 30000); IEnumerator methods are NOT run (reported as a coroutine) unless startCoroutine:true on a MonoBehaviour target in play mode. action set_value: `path` (same grammar as reflect get_value: 'm_Health', 'm_Settings.range.min', 'items[2]', 'lookup[\"k\"]', 'transform.position.y') + `value` coerced to the member type; structs nested in fields/properties are written back up the chain; const/readonly fields and getter-only properties are refused. UnityEngine.Objects on the path are Undo-recorded as ONE Ctrl+Z step, SetDirty'd and their scene marked dirty — but Undo restores only Unity-serialized state (`undo.coverage` warns when it will not). Exceptions return code TOOL_EXCEPTION with the inner exception type, message and stack. dryRun:true resolves member, overload and coerced args/value and returns the plan without invoking anything (project-defined property getters on a set_value path are not run either; the preview then says what it could not evaluate). CONFIRM: static methods declared in System*/Microsoft*/Mono*/UnityEngine*/UnityEditor* namespaces (and set_value on a static framework root/member) require confirm:true (else CONFIRM_REQUIRED), except side-effect-free ones (Math/Mathf, Vector/Quaternion/Color helpers, string/Convert/Path formatting, AssetDatabase lookups like GetAssetPath/FindAssets/GUIDToAssetPath, File/Directory.Exists, JsonUtility.ToJson/FromJson, Object/GameObject Find*, *Prefs Get*/HasKey, Application/SystemInfo/Time/EditorApplication getters); project methods and instance calls need no confirm. Destructive statics (File/Directory/FileUtil delete/move/replace, AssetDatabase.DeleteAsset(s)/MoveAsset(s)ToTrash, EditorPrefs/PlayerPrefs.DeleteAll, Process.Start, Environment.Exit/FailFast, EditorApplication.Exit, Application.Quit) are ALWAYS refused with NOT_SUPPORTED + destructive:true; confirm does not unlock them (use a dedicated tool or ask the user). Outside play mode, set_value through an instancing getter (e.g. a Renderer's 'material.color') is refused with the shared* path as didYouMean; reading it maps to sharedMaterial/sharedMesh.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "call", "set_value" }, Description = "call: invoke a method. set_value: assign a member path.")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Live " + ReflectionTools.TargetHandle + " Omit and pass `type` for static members.")]
        [MCPParam("component", Description = "With a GameObject target: operate on this component — type name ('Rigidbody', 'MyGame.Player', base class/interface); 'BoxCollider[1]' picks the 2nd.")]
        [MCPParam("type", Description = "Static root: a type name (full or unique simple name) whose static method/member is used. Mutually exclusive with target.")]
        [MCPParam("member", Description = "call: the method name (any visibility; inherited methods included).")]
        [MCPParam("args", Type = "array", Description = "call: positional arguments, one per parameter (out parameters: null placeholder, or omit at the end; trailing optional parameters may be omitted). Object handles coerce to UnityEngine.Object/Component parameters.")]
        [MCPParam("argTypes", Type = "array", ItemType = "string", Description = "call: pick the overload by parameter type names, one per parameter (e.g. [\"int\"], [\"UnityEngine.Vector3\", \"float\"], \"ref int\" accepted).")]
        [MCPParam("genericArgs", Type = "array", ItemType = "string", Description = "call: type arguments for a generic method (e.g. [\"UnityEngine.Rigidbody\"], [\"int\"]).")]
        [MCPParam("path", Description = "set_value: member path to assign (dotted, [int] / [\"key\"] indexers; the last segment is assigned).")]
        [MCPParam("value", JsonSchema = "{}", Description = "set_value: the new value (any JSON; explicit null allowed), coerced to the member's type.")]
        [MCPParam("timeoutMs", Type = "number", Description = "call: how long to await a returned Task before answering TIMEOUT (default 30000). The task keeps running detached.")]
        [MCPParam("startCoroutine", Type = "boolean", Description = "call: for a method returning IEnumerator, start it with StartCoroutine on the MonoBehaviour target (play mode only). Default false: the method is not invoked at all.")]
        [MCPParam("includeNonPublic", Type = "boolean", Description = "Allow non-public methods/members (default true).")]
        [MCPParam("depth", Type = "number", Description = "How deep the returned value / out values are expanded (default 3, max 8).")]
        [MCPParam("dryRun", Type = "boolean", Description = "Resolve target, member, overload and coerced arguments/value and return the plan without invoking or assigning anything. Never needs confirm.")]
        [MCPParam("confirm", Type = "boolean", Description = "Required (true) for static calls / static set_value into framework namespaces (System*, Microsoft*, Mono*, UnityEngine*, UnityEditor*) outside the read-only allow-list; without it the call is refused with CONFIRM_REQUIRED and nothing runs. Does not unlock deny-listed destructive calls.")]
        internal static object InvokeMember(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            switch (action)
            {
                case "call": return Call(args);
                case "set_value": return SetValue(args);
                default:
                    return ToolError.InvalidArgs($"Unknown action '{action}' (use call or set_value).");
            }
        }

        // ─── call ─────────────────────────────────────────────────

        private static object Call(Dictionary<string, object> args)
        {
            var member = ToolRegistry.GetString(args, "member");
            if (string.IsNullOrWhiteSpace(member)) member = ToolRegistry.GetString(args, "method");
            member = member?.Trim();
            if (string.IsNullOrEmpty(member))
                return ToolError.InvalidArgs("call needs `member` (the method name).", suggestion: "reflect list_members memberKinds:[\"method\"] lists what can be called.");
            if (member.EndsWith("()", StringComparison.Ordinal)) member = member.Substring(0, member.Length - 2);

            if (!LiveReflectionTarget.TryResolve(args, out var root, out var error)) return error;
            var includeNonPublic = ToolRegistry.GetBool(args, "includeNonPublic", true);
            var depth = Math.Max(0, Math.Min(8, ToolRegistry.GetInt(args, "depth", 3)));

            List<object> callArgs = null;
            if (args.TryGetValue("args", out var rawArgs) && rawArgs != null)
            {
                callArgs = rawArgs as List<object>;
                if (callArgs == null)
                    return ToolError.InvalidArgs("`args` must be a JSON array (one entry per parameter).");
            }

            List<string> argTypes = null;
            if (args.TryGetValue("argTypes", out var rawTypes) && rawTypes != null)
            {
                if (!(rawTypes is List<object> typeList))
                    return ToolError.InvalidArgs("`argTypes` must be a JSON array of type names.");
                argTypes = typeList.Select(t => t?.ToString() ?? "").ToList();
            }

            Type[] genericArgs = null;
            if (args.TryGetValue("genericArgs", out var rawGeneric) && rawGeneric != null)
            {
                if (!(rawGeneric is List<object> genericList))
                    return ToolError.InvalidArgs("`genericArgs` must be a JSON array of type names.");
                genericArgs = new Type[genericList.Count];
                for (var i = 0; i < genericList.Count; i++)
                {
                    genericArgs[i] = LiveReflectionTarget.ResolveTypeName(genericList[i]?.ToString(), out var typeError);
                    if (genericArgs[i] == null) return typeError;
                }
            }

            var timeoutMs = ToolRegistry.GetInt(args, "timeoutMs", DefaultTimeoutMs);
            if (timeoutMs <= 0) return ToolError.InvalidArgs("`timeoutMs` must be a positive number of milliseconds.");

            if (!InvokeBinder.TryResolve(root.Type, !root.IsStatic, member, callArgs, argTypes, genericArgs, includeNonPublic,
                    out var method, out var bound, out error))
                return error;

            var signature = InvokeBinder.Signature(method);
            var startCoroutine = ToolRegistry.GetBool(args, "startCoroutine");
            var isCoroutine = typeof(IEnumerator).IsAssignableFrom(method.ReturnType);
            if (startCoroutine && !isCoroutine)
                return ToolError.InvalidArgs($"startCoroutine applies to methods returning IEnumerator; {signature} returns {ReflectionTools.PrettyName(method.ReturnType)}.");
            var host = root.Instance as MonoBehaviour;
            if (startCoroutine && host == null)
                return ToolError.NotSupported("startCoroutine needs a MonoBehaviour target to host the coroutine.",
                    "Target the MonoBehaviour (use `component`), or drive the IEnumerator yourself with run_command.");

            var plan = new Dictionary<string, object>
            {
                { "method", signature },
                { "declaringType", method.DeclaringType?.FullName },
                { "isStatic", method.IsStatic },
                { "visibility", ReflectionTools.Visibility(method) },
                { "returnType", ReflectionTools.PrettyName(method.ReturnType) },
                { "target", root.Describe() },
                { "boundArgs", DescribeArgs(method, bound, depth) }
            };
            if (isCoroutine) plan["coroutine"] = true;

            var risk = StaticCallPolicy.Classify(method);
            if (risk == StaticCallRisk.Blocked) return StaticCallPolicy.BlockedError(method, signature);
            if (risk == StaticCallRisk.NeedsConfirm) plan["requiresConfirm"] = true;

            var gate = MutationGate.Check(args, "call", $"invoke {signature}", risk == StaticCallRisk.NeedsConfirm, () => plan);
            if (gate != null)
            {
                if (risk == StaticCallRisk.NeedsConfirm && ToolError.IsError(gate, out var gateCode) && gateCode == ToolErrorCodes.ConfirmRequired)
                {
                    gate["reason"] = $"{method.DeclaringType?.FullName} is a framework type: its static methods can touch files, prefs and editor state outside the target, so invoke_member asks for confirm:true.";
                    gate["method"] = signature;
                }
                return gate;
            }

            if (isCoroutine && !startCoroutine)
            {
                return new Dictionary<string, object>
                {
                    { "success", true },
                    { "invoked", false },
                    { "coroutine", true },
                    { "method", signature },
                    { "target", root.Describe() },
                    { "note", "The method returns IEnumerator (a coroutine) and was NOT invoked — calling it alone would run nothing. Pass startCoroutine:true on a MonoBehaviour target in play mode to start it." }
                };
            }
            if (startCoroutine && !Application.isPlaying)
                return ToolError.NotSupported("Coroutines only run in play mode (StartCoroutine is a no-op in edit mode).",
                    "Enter play mode (manage_editor play), then call again; or run the IEnumerator manually via run_command.");

            var logs = new LogCapture();
            var watch = Stopwatch.StartNew();
            object ret;
            try
            {
                using (new AuthoringUndoScope("MCP invoke " + method.Name))
                {
                    if (root.UnityObject != null) Undo.RecordObject(root.UnityObject, "MCP invoke " + method.Name);
                    ret = method.Invoke(method.IsStatic ? null : root.Instance, bound);
                }
            }
            catch (Exception ex)
            {
                var response = ExceptionError(MemberPathResolver.Unwrap(ex), signature, logs);
                logs.Dispose();
                return response;
            }

            if (startCoroutine)
            {
                try
                {
                    if (ret is IEnumerator routine) host.StartCoroutine(routine);
                    var started = new Dictionary<string, object>
                    {
                        { "success", true },
                        { "invoked", true },
                        { "coroutine", true },
                        { "started", ret is IEnumerator },
                        { "method", signature },
                        { "target", root.Describe() }
                    };
                    logs.AttachTo(started);
                    return started;
                }
                finally { logs.Dispose(); }
            }

            if (ret is Task task)
            {
                if (task.IsCompleted)
                {
                    try { return FinishTask(task, method, signature, root, bound, depth, logs, watch); }
                    finally { logs.Dispose(); }
                }
                return AwaitTaskAsync(task, timeoutMs, method, signature, root, bound, depth, logs, watch);
            }

            try { return Success(ret, method, signature, root, bound, depth, logs, watch, false); }
            finally { logs.Dispose(); }
        }

        private static async Task<object> AwaitTaskAsync(Task task, int timeoutMs, MethodInfo method, string signature, LiveReflectionTarget root,
            object[] bound, int depth, LogCapture logs, Stopwatch watch)
        {
            try
            {
                var token = McpCancellation.Token;
                var delay = Task.Delay(timeoutMs, token);
                var finished = await Task.WhenAny(task, delay);
                if (finished != task)
                {
                    var canceled = token.IsCancellationRequested;
                    var response = ToolError.Make(canceled ? ToolErrorCodes.ToolError : ToolErrorCodes.Timeout,
                        canceled
                            ? $"Canceled while awaiting the Task returned by {signature}; it keeps running detached."
                            : $"The Task returned by {signature} did not complete within {timeoutMs} ms. It keeps running detached; later logs go to the Unity console only.",
                        canceled ? null : "Raise timeoutMs, or poll its effect with reflect get_value / wait_for.",
                        canceled ? (bool?)null : true);
                    if (canceled) response["canceled"] = true;
                    response["method"] = signature;
                    logs.AttachTo(response);
                    return response;
                }
                return FinishTask(task, method, signature, root, bound, depth, logs, watch);
            }
            finally
            {
                logs.Dispose();
            }
        }

        private static object FinishTask(Task task, MethodInfo method, string signature, LiveReflectionTarget root, object[] bound, int depth, LogCapture logs, Stopwatch watch)
        {
            if (task.IsFaulted)
            {
                var inner = task.Exception?.InnerException ?? (Exception)task.Exception ?? new Exception("Task faulted");
                return ExceptionError(MemberPathResolver.Unwrap(inner), signature, logs);
            }
            if (task.IsCanceled)
            {
                var canceled = ToolError.Make(ToolErrorCodes.ToolError, $"The Task returned by {signature} was canceled.", null, false);
                canceled["canceled"] = true;
                canceled["method"] = signature;
                logs.AttachTo(canceled);
                return canceled;
            }
            return Success(RunCommandTools.TaskResult(task), method, signature, root, bound, depth, logs, watch, true);
        }

        private static Dictionary<string, object> Success(object ret, MethodInfo method, string signature, LiveReflectionTarget root,
            object[] bound, int depth, LogCapture logs, Stopwatch watch, bool awaited)
        {
            var response = new Dictionary<string, object>
            {
                { "success", true },
                { "invoked", true },
                { "method", signature },
                { "target", root.Describe() },
                { "returnType", ReflectionTools.PrettyName(method.ReturnType) }
            };
            if (method.ReturnType != typeof(void) && !(awaited && !IsGenericTask(method.ReturnType) && ret == null))
            {
                var json = new ReflectedValueJson { MaxDepth = depth };
                response["result"] = json.ToJson(ret);
                if (ret != null) response["resultType"] = ReflectionTools.PrettyName(ret.GetType());
                if (json.Truncated) response["resultTruncated"] = true;
            }
            if (awaited) response["awaited"] = true;

            var outArgs = new Dictionary<string, object>();
            var ps = method.GetParameters();
            for (var i = 0; i < ps.Length; i++)
            {
                if (!ps[i].ParameterType.IsByRef) continue;
                outArgs[ps[i].Name ?? ("arg" + i)] = new ReflectedValueJson { MaxDepth = depth }.ToJson(bound[i]);
            }
            if (outArgs.Count > 0) response["outArgs"] = outArgs;

            response["durationMs"] = watch.ElapsedMilliseconds;
            logs.AttachTo(response);
            return response;
        }

        private static bool IsGenericTask(Type t)
        {
            for (; t != null; t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>)) return true;
            return false;
        }

        private static Dictionary<string, object> ExceptionError(Exception inner, string signature, LogCapture logs)
        {
            // Every top-level field describes ONE exception, the actionable one (a
            // single-inner AggregateException from task.Wait() is stripped); the
            // wrappers stay in exceptionChain.
            var thrown = ExceptionReport.Actionable(inner) ?? inner;
            var message = ExceptionReport.MessageOf(thrown);
            var response = ToolError.Make(ToolErrorCodes.ToolException,
                $"{signature} threw {thrown.GetType().Name}: {message}",
                "The method may have partially executed — check state before retrying. Undo (Ctrl+Z) reverts Undo-recorded (serialized) changes on the target.",
                false,
                new Dictionary<string, object>
                {
                    { "exceptionMessage", message },
                    { "method", signature }
                });
            var stack = MemberPathResolver.TrimStack(ExceptionReport.StackOf(thrown), 20);
            if (stack != null) response["stackTrace"] = stack;
            if (thrown.InnerException != null)
                response["innerException"] = $"{thrown.InnerException.GetType().FullName}: {ExceptionReport.MessageOf(thrown.InnerException)}";
            // exceptionType, hResult / ioError (locale-independent) of that same exception and, when it was wrapped, the whole chain.
            ExceptionReport.AddTo(response, inner);
            logs.AttachTo(response);
            return response;
        }

        private static List<object> DescribeArgs(MethodInfo method, object[] bound, int depth)
        {
            var list = new List<object>();
            var ps = method.GetParameters();
            for (var i = 0; i < ps.Length; i++)
            {
                var entry = new Dictionary<string, object>
                {
                    { "name", ps[i].Name },
                    { "type", ReflectionTools.PrettyName(ps[i].ParameterType) },
                    { "value", new ReflectedValueJson { MaxDepth = depth }.ToJson(bound[i]) }
                };
                if (ps[i].ParameterType.IsByRef) entry["modifier"] = ps[i].IsOut ? "out" : ps[i].IsIn ? "in" : "ref";
                list.Add(entry);
            }
            return list;
        }

        // ─── set_value ────────────────────────────────────────────

        private static object SetValue(Dictionary<string, object> args)
        {
            var path = ToolRegistry.GetString(args, "path")?.Trim();
            if (string.IsNullOrEmpty(path))
                return ToolError.InvalidArgs("set_value needs `path` (the member path to assign, e.g. 'm_Health' or 'm_Settings.range.min').");
            if (args == null || !args.ContainsKey("value"))
                return ToolError.InvalidArgs("set_value needs `value` (any JSON; pass an explicit null to clear a reference).");

            if (!LiveReflectionTarget.TryResolve(args, out var root, out var error)) return error;
            var includeNonPublic = ToolRegistry.GetBool(args, "includeNonPublic", true);
            var depth = Math.Max(0, Math.Min(8, ToolRegistry.GetInt(args, "depth", 3)));

            var dryRun = MutationGate.IsDryRun(args);
            // Writes never go through an instancing getter (a Renderer's material.color would clone the
            // material outside play mode); a dry run additionally runs no project-defined getters.
            var writeOptions = new ResolveOptions { Instancing = InstancingGetterMode.Refuse, InvokeScriptCode = !dryRun };
            var readOptions = new ResolveOptions { Instancing = InstancingGetterMode.MapToShared, InvokeScriptCode = !dryRun };

            var r = MemberPathResolver.Resolve(root.Instance, root.Type, path, includeNonPublic, stopBeforeLast: true, options: writeOptions);
            if (!r.Ok && r.Skipped && dryRun) return UnevaluatedDryRun(args, path, root, r);
            if (!r.Ok) return PathError(r, path);

            if (!MemberPathResolver.CanApply(r, includeNonPublic, out var reason, out var applyError))
            {
                var refused = ToolError.InvalidArgs(applyError);
                refused["reason"] = reason;
                refused["path"] = path;
                return refused;
            }

            var last = r.Steps[r.Steps.Count - 1];
            var memberType = last.DeclaredType ?? typeof(object);
            if (!RunCommandArgs.TryCoerce(args["value"], memberType, out var coerced, out var coerceError))
            {
                var bad = ToolError.InvalidArgs($"value cannot be converted to {ReflectionTools.PrettyName(memberType)} ('{path}'): {coerceError}");
                bad["expectedType"] = ReflectionTools.PrettyName(memberType);
                bad["path"] = path;
                return bad;
            }

            var before = MemberPathResolver.Resolve(root.Instance, root.Type, path, includeNonPublic, options: readOptions);
            var previous = before.Ok ? new ReflectedValueJson { MaxDepth = depth }.ToJson(before.Value) : null;
            var staticReason = StaticCallPolicy.StaticWriteReason(root, r);

            var unityObjects = new List<UnityEngine.Object>();
            void AddObject(object o)
            {
                if (o is UnityEngine.Object uo && uo != null && !unityObjects.Contains(uo)) unityObjects.Add(uo);
            }
            AddObject(root.Instance);
            foreach (var s in r.Steps) AddObject(s.Container);

            var writeBack = MemberPathResolver.WriteBackChain(r.Steps).Select(s => (object)s.PathText).ToList();
            var undo = UndoCoverage(r);

            var plan = new Dictionary<string, object>
            {
                { "path", path },
                { "memberType", ReflectionTools.PrettyName(memberType) },
                { "kind", last.Kind.ToString() },
                { "previous", previous },
                { "value", new ReflectedValueJson { MaxDepth = depth }.ToJson(coerced) },
                { "target", root.Describe() },
                { "undo", undo }
            };
            if (last.Member?.DeclaringType != null) plan["declaringType"] = last.Member.DeclaringType.FullName;
            if (writeBack.Count > 0) plan["writeBack"] = writeBack;
            if (!before.Ok) plan["previousError"] = before.Error;
            if (before.Ok && before.Mappings != null) plan["previousMappedTo"] = before.Mappings.Cast<object>().ToList();
            if (!before.Ok && before.Skipped) plan["previousNotRead"] = "the current value sits behind a project-defined getter, which a dry run does not run";
            if (staticReason != null) plan["requiresConfirm"] = true;

            var gate = MutationGate.Check(args, "set_value", $"set {path} = {MiniJSON.Serialize(plan["value"])}", staticReason != null, () => plan);
            if (gate != null)
            {
                if (staticReason != null && ToolError.IsError(gate, out var gateCode) && gateCode == ToolErrorCodes.ConfirmRequired)
                    gate["reason"] = staticReason + ": writing framework statics changes editor/engine state outside any target, so invoke_member asks for confirm:true.";
                return gate;
            }

            var undoName = "MCP set " + path;
            using (var logs = new LogCapture())
            {
                using (new AuthoringUndoScope(undoName))
                {
                    foreach (var o in unityObjects) Undo.RecordObject(o, undoName);
                    try
                    {
                        MemberPathResolver.Apply(r, coerced);
                    }
                    catch (Exception ex)
                    {
                        var inner = MemberPathResolver.Unwrap(ex);
                        var thrown = ExceptionError(inner, $"set {path}", logs);
                        thrown["path"] = path;
                        return thrown;
                    }
                    foreach (var o in unityObjects) MarkDirty(o);
                }

                var after = MemberPathResolver.Resolve(root.Instance, root.Type, path, includeNonPublic, options: readOptions);
                var response = new Dictionary<string, object>
                {
                    { "success", true },
                    { "path", path },
                    { "type", ReflectionTools.PrettyName(memberType) },
                    { "previous", previous },
                    { "value", after.Ok ? new ReflectedValueJson { MaxDepth = depth }.ToJson(after.Value) : null },
                    { "target", root.Describe() },
                    { "undo", undo }
                };
                if (writeBack.Count > 0) response["writeBack"] = writeBack;
                if (!after.Ok) response["readBackError"] = after.Error;
                logs.AttachTo(response);
                return response;
            }
        }

        /// <summary>
        /// set_value dryRun whose path crosses a project-defined getter / collection:
        /// the preview is returned without resolving further (nothing evaluated,
        /// value not coerced: its type is only known by running that code).
        /// </summary>
        private static Dictionary<string, object> UnevaluatedDryRun(Dictionary<string, object> args, string path, LiveReflectionTarget root, PathResult r)
        {
            var raw = args["value"];
            return MutationGate.Check(args, "set_value", $"set {path} = {MiniJSON.Serialize(raw)}", false, () => new Dictionary<string, object>
            {
                { "path", path },
                { "value", raw },
                { "target", root.Describe() },
                { "evaluated", false },
                { "resolvedPath", r.ResolvedPath ?? "" },
                { "stoppedAt", r.FailedSegment },
                { "previewNote", $"Not evaluated: {r.Error} The member type, current value and assignability are only checked by the real call." }
            });
        }

        private static Dictionary<string, object> PathError(PathResult r, string path)
        {
            var code = r.Threw ? ToolErrorCodes.ToolException : r.Reason == "member_not_found" ? ToolErrorCodes.ObjectNotFound : ToolErrorCodes.InvalidArgs;
            var suggestion = r.DidYouMean != null
                ? $"Did you mean '{r.DidYouMean}'? reflect list_members shows every member of the target."
                : "reflect list_members / get_value show what exists along the path.";
            var e = ToolError.Make(code, r.Error, suggestion, false);
            foreach (var kv in r.ErrorFields())
                if (kv.Key != "error") e[kv.Key] = kv.Value;
            e["path"] = path;
            return e;
        }

        private static void MarkDirty(UnityEngine.Object o)
        {
            if (o == null) return;
            EditorUtility.SetDirty(o);
            try
            {
                if (PrefabUtility.IsPartOfPrefabInstance(o))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(o);
            }
            catch { /* not a prefab-capable object */ }
            if (Application.isPlaying || EditorUtility.IsPersistent(o)) return;
            var go = o as GameObject ?? (o as Component)?.gameObject;
            if (go != null && go.scene.IsValid() && go.scene.isLoaded)
            {
                try { EditorSceneManager.MarkSceneDirty(go.scene); } catch { /* preview scenes etc. */ }
            }
        }

        /// <summary>
        /// Will Ctrl+Z revert this write? Undo.RecordObject snapshots SERIALIZED
        /// state only, so the write is covered when every field from the
        /// deepest UnityEngine.Object on the path down to the assigned member
        /// is Unity-serialized (Unity's own native properties count as covered).
        /// </summary>
        internal static Dictionary<string, object> UndoCoverage(PathResult r)
        {
            var steps = r.Steps;
            var k = -1;
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                if (steps[i].Container is UnityEngine.Object uo && uo != null) { k = i; break; }
            }
            if (k < 0)
                return new Dictionary<string, object>
                {
                    { "coverage", "none" },
                    { "note", "No UnityEngine.Object owns this member (static or plain C# state): Undo cannot revert it." }
                };

            var coverage = "recorded";
            string why = null;
            for (var i = k; i < steps.Count; i++)
            {
                var s = steps[i];
                switch (s.Kind)
                {
                    case PathStepKind.Field:
                        if (!ReflectionTools.IsUnitySerialized((FieldInfo)s.Member))
                        {
                            coverage = "not_serialized";
                            why = $"'{s.PathText}' is not a Unity-serialized field (private without [SerializeField], static, readonly or [NonSerialized])";
                        }
                        break;
                    case PathStepKind.Property:
                        var ns = s.Member.DeclaringType?.Namespace ?? "";
                        if (!ns.StartsWith("UnityEngine", StringComparison.Ordinal) && coverage == "recorded")
                        {
                            coverage = "unknown";
                            why = $"'{s.PathText}' is a script property — covered only if its setter writes serialized fields";
                        }
                        break;
                    case PathStepKind.DictionaryEntry:
                    case PathStepKind.Indexer:
                        coverage = "not_serialized";
                        why = $"'{s.PathText}' is a dictionary/indexer entry, which Unity does not serialize";
                        break;
                }
                if (coverage == "not_serialized") break;
            }
            var d = new Dictionary<string, object> { { "coverage", coverage } };
            if (why != null) d["note"] = coverage == "not_serialized" ? why + ": Ctrl+Z will NOT revert this write (and it is not saved with the scene/asset)." : why + ".";
            return d;
        }
    }
}

#endif
