// ArgValidator — central, pure validation of tool arguments against the
// [MCPParam] metadata, so every tool gets the same structured INVALID_ARGS
// envelope (accumulated problems, did-you-mean) without per-tool code.
//
// Deliberately lenient where the codebase is lenient: unknown parameter names
// are NOT rejected (tools accept aliases such as `types`/`contents`), they are
// reported as warnings unless the tool sets StrictParameters; enum values are matched case-insensitively and
// normalized to the declared casing so handlers' switch statements match.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityMCP
{
    internal sealed class ArgValidation
    {
        public readonly List<object> Problems = new();
        public readonly List<object> Warnings = new();
        /// <summary>The args to hand to the handler — a copy with normalized enum casing.</summary>
        public Dictionary<string, object> Args;
        public bool Ok => Problems.Count == 0;

        public string Summary()
        {
            var parts = new List<string>();
            foreach (var p in Problems.OfType<Dictionary<string, object>>())
            {
                if (p.TryGetValue("message", out var m) && m != null) parts.Add(m.ToString());
            }
            return string.Join(" ", parts);
        }
    }

    internal static class ArgValidator
    {
        public static ArgValidation Validate(MCPParamAttribute[] parameters, Dictionary<string, object> args, bool strict = false,
            string tool = null)
        {
            var v = new ArgValidation { Args = args == null ? new Dictionary<string, object>() : new Dictionary<string, object>(args) };
            if (!strict && (parameters == null || parameters.Length == 0)) return v;
            parameters ??= Array.Empty<MCPParamAttribute>();

            var declared = new Dictionary<string, MCPParamAttribute>(StringComparer.Ordinal);
            foreach (var p in parameters) if (p != null && !string.IsNullOrEmpty(p.Name)) declared[p.Name] = p;

            foreach (var p in declared.Values)
            {
                var present = v.Args.TryGetValue(p.Name, out var value) && value != null;
                if (p.Required && !present)
                {
                    v.Problems.Add(Problem("missingRequired", p.Name, $"'{p.Name}' is required."));
                    continue;
                }
                if (!present) continue;
                // A raw JSON-schema override means the declared Type is not authoritative.
                if (!string.IsNullOrEmpty(p.JsonSchema)) continue;

                if (p.EnumValues != null && p.EnumValues.Length > 0)
                {
                    var given = value.ToString();
                    var exact = p.EnumValues.FirstOrDefault(e => string.Equals(e, given, StringComparison.Ordinal));
                    if (exact != null) continue;
                    var ci = p.EnumValues.FirstOrDefault(e => string.Equals(e, given, StringComparison.OrdinalIgnoreCase));
                    if (ci != null)
                    {
                        v.Args[p.Name] = ci;
                        continue;
                    }
                    var suggestion = StringSuggest.Closest(given, p.EnumValues);
                    var problem = Problem("invalidEnum", p.Name,
                        $"'{p.Name}' must be one of: {string.Join(", ", p.EnumValues)} (got '{given}'{(suggestion != null ? $"; did you mean '{suggestion}'?" : "")}).");
                    problem["given"] = given;
                    problem["allowed"] = p.EnumValues.Cast<object>().ToList();
                    if (suggestion != null) problem["suggestion"] = suggestion;
                    v.Problems.Add(problem);
                    continue;
                }

                var mismatch = TypeMismatch(p.Type, value);
                if (mismatch != null)
                {
                    var problem = Problem("typeMismatch", p.Name, $"'{p.Name}' should be a {p.Type}, got {mismatch}.");
                    problem["expectedType"] = p.Type;
                    problem["givenType"] = mismatch;
                    v.Problems.Add(problem);
                }
            }

            foreach (var key in v.Args.Keys.ToList())
            {
                if (declared.ContainsKey(key)) continue;
                bool waitTimeout = tool == "wait_for" && key == "timeoutMs" && declared.ContainsKey("timeoutSeconds");
                var suggestion = waitTimeout ? "timeoutSeconds" : StringSuggest.Closest(key, declared.Keys);
                var guess = waitTimeout ? " (use 'timeoutSeconds' in seconds, for example 5 for 5000 ms)" :
                    suggestion != null ? $" (did you mean '{suggestion}'?)" : "";
                var unknown = Problem("unknownName", key, strict
                    ? $"'{key}' is not a parameter of this tool{guess}. It takes: {string.Join(", ", declared.Keys)}."
                    : $"'{key}' is not a declared parameter{guess}; it is ignored unless the tool accepts it as an alias.");
                if (suggestion != null)
                    unknown["suggestion"] = suggestion;

                (strict ? v.Problems : v.Warnings).Add(unknown);
            }
            return v;
        }

        /// <summary>Returns a description of the given value's type when it cannot satisfy the declared schema type, else null.</summary>
        private static string TypeMismatch(string declaredType, object value)
        {
            var isObject = value is Dictionary<string, object>;
            var isList = value is List<object>;
            switch (declaredType)
            {
                case "number":
                    if (isObject) return "object";
                    if (isList) return "array";
                    if (value is bool) return "boolean";
                    if (value is string s && !double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) return "string";
                    return null;
                case "boolean":
                    if (isObject) return "object";
                    if (isList) return "array";
                    if (value is string bs && !bool.TryParse(bs, out _)) return "string";
                    return null;
                case "array":
                    return isObject ? "object" : null;
                case "object":
                    if (isList) return "array";
                    return value is string || value is bool || value is double || value is long ? "scalar" : null;
                default:
                    // "string" and anything else: every JSON scalar converts via ToString.
                    return isObject ? "object" : isList ? "array" : null;
            }
        }

        private static Dictionary<string, object> Problem(string kind, string name, string message) =>
            new Dictionary<string, object> { { "kind", kind }, { "name", name }, { "message", message } };
    }
}

#endif
