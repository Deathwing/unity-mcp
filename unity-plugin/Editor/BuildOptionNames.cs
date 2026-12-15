// BuildOptionNames — turns the requested BuildOptions names into the mask
// handed to BuildPipeline and the canonical names shown back to the caller.
//
// Never formats a BuildOptions value with Enum.ToString: Unity 6 declares
// obsolete aliases equal to 0 (Il2CPP, CompressTextures, StripDebugSymbols,
// ForceOptimizeScriptCompilation, ShaderLivelinkSupport) and the editor's
// Mono flags formatter prepends every one of them, so "Development" printed
// as "ForceOptimizeScriptCompilation, Il2CPP, …, Development" and a Mono
// build looked like it requested IL2CPP. The names shown are the declared
// field names that matched, read once through reflection.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;

namespace UnityMCP
{
    internal sealed class ParsedBuildOptions
    {
        public BuildOptions Options = BuildOptions.None;
        /// <summary>Canonical declared names, in request order, without duplicates.</summary>
        public readonly List<string> Names = new List<string>();
        /// <summary>argProblems entries (invalidEnum / obsolete); non-empty means INVALID_ARGS.</summary>
        public readonly List<object> Problems = new List<object>();
        /// <summary>Accepted but deprecated or renamed names.</summary>
        public readonly List<string> Warnings = new List<string>();

        public long Mask => (long)Options;
        public bool Development => (Options & BuildOptions.Development) != 0;
    }

    internal static class BuildOptionNames
    {
        private sealed class Field
        {
            public string Name;
            public long Value;
            public ObsoleteAttribute Obsolete;
        }

        // Real flags that only Unity's own pipeline sets; accepted, not advertised.
        private static readonly HashSet<string> s_InternalOnly =
            new HashSet<string>(StringComparer.Ordinal) { "BuildAdditionalStreamedScenes", "InstallInBuildFolder" };

        private static List<Field> s_Fields;

        private static List<Field> Fields()
        {
            if (s_Fields != null) return s_Fields;
            s_Fields = typeof(BuildOptions)
                .GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(f => new Field
                {
                    Name = f.Name,
                    Value = Convert.ToInt64(f.GetRawConstantValue()),
                    Obsolete = f.GetCustomAttribute<ObsoleteAttribute>()
                })
                .ToList();
            return s_Fields;
        }

        /// <summary>Names worth requesting: current, non-zero, public flags.</summary>
        public static List<object> ValidNames() =>
            Fields().Where(f => f.Obsolete == null && f.Value != 0 && !s_InternalOnly.Contains(f.Name))
                .Select(f => (object)f.Name).ToList();

        /// <summary>
        /// Case-insensitive parse. Names that do nothing in this Unity version
        /// (aliases of None, [Obsolete(error)] flags) are rejected as 'obsolete';
        /// a renamed flag maps to its current name; other deprecated flags are
        /// accepted with a warning.
        /// </summary>
        public static ParsedBuildOptions Parse(IEnumerable<object> requested)
        {
            var parsed = new ParsedBuildOptions();
            var sawNone = false;
            foreach (var raw in requested ?? Enumerable.Empty<object>())
            {
                var name = raw?.ToString()?.Trim();
                if (string.IsNullOrEmpty(name)) continue;

                var field = char.IsDigit(name[0]) || name[0] == '-' || name.Contains(",")
                    ? null
                    : Fields().FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
                if (field == null)
                {
                    parsed.Problems.Add(Problem("invalidEnum", $"Unknown BuildOptions value '{name}'.", ValidNames()));
                    continue;
                }
                if (field.Name == "None") { sawNone = true; continue; }

                if (field.Value == 0 || (field.Obsolete != null && field.Obsolete.IsError))
                {
                    parsed.Problems.Add(Problem("obsolete", ObsoleteMessage(field)));
                    continue;
                }

                var canonical = field.Name;
                if (field.Obsolete != null)
                {
                    var current = Fields().FirstOrDefault(f => f.Obsolete == null && f.Value == field.Value);
                    if (current != null)
                    {
                        canonical = current.Name;
                        parsed.Warnings.Add($"'{field.Name}' is obsolete; using '{current.Name}' (the same flag).");
                    }
                    else
                    {
                        parsed.Warnings.Add($"'{field.Name}' is deprecated: {field.Obsolete.Message}");
                    }
                }

                parsed.Options |= (BuildOptions)field.Value;
                if (!parsed.Names.Contains(canonical)) parsed.Names.Add(canonical);
            }
            if (parsed.Names.Count == 0 && sawNone && parsed.Problems.Count == 0) parsed.Names.Add("None");
            return parsed;
        }

        private static string ObsoleteMessage(Field field)
        {
            var unity = string.IsNullOrEmpty(field.Obsolete?.Message) ? "" : $" Unity: {field.Obsolete.Message}";
            var text = $"BuildOptions '{field.Name}' is obsolete and has no effect in this Unity version, so it was not applied.{unity}";
            if (field.Name == "Il2CPP")
                text += " The scripting backend is a Player setting (PlayerSettings.SetScriptingBackend); the build preview reports it as scriptingBackend.";
            return text;
        }

        private static Dictionary<string, object> Problem(string kind, string message, List<object> validValues = null)
        {
            var d = new Dictionary<string, object> { { "kind", kind }, { "name", "options" }, { "message", message } };
            if (validValues != null) d["validValues"] = validValues;
            return d;
        }
    }
}

#endif
