// BatchReferenceResolver — pure cross-operation reference resolution for the
// `batch` tool. No Unity API: a later op's params may contain string values of
// the form "$<id-or-index>.<path>" (or "$<id-or-index>") which are replaced by
// the referenced earlier op's FULL result (whole value, type preserved). "$$"
// escapes a literal leading "$". Path grammar over MiniJSON-shaped data:
// `a.b[3].c` — `.`-separated keys, `[n]` indexes lists.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace UnityMCP
{
    /// <summary>One parsed entry of the batch `operations` array.</summary>
    internal sealed class BatchOperation
    {
        public int Index;
        /// <summary>Optional user-chosen id (validated against <see cref="BatchReferenceResolver.IdPattern"/>).</summary>
        public string Id;
        /// <summary>Bare tool name (a `unity_` prefix has already been stripped).</summary>
        public string Tool;
        /// <summary>The tool name exactly as the caller wrote it.</summary>
        public string RawTool;
        public Dictionary<string, object> Params = new Dictionary<string, object>();

        /// <summary>The op's `action` argument when present (null otherwise).</summary>
        public string Action
        {
            get
            {
                if (Params != null && Params.TryGetValue("action", out var a) && a != null) return a.ToString();
                return null;
            }
        }

        public string Label => string.IsNullOrEmpty(Id) ? Index.ToString(CultureInfo.InvariantCulture) : Id;
    }

    internal enum BatchOpStatus { Pending, Succeeded, Failed, Skipped }

    /// <summary>Execution state of one op — what references resolve against.</summary>
    internal sealed class BatchOpState
    {
        public int Index;
        public string Id;
        public string Tool;
        public BatchOpStatus Status = BatchOpStatus.Pending;
        /// <summary>The FULL result of a succeeded op (never the truncated/projected copy).</summary>
        public object Result;

        public string Label => string.IsNullOrEmpty(Id) ? Index.ToString(CultureInfo.InvariantCulture) : Id;
    }

    internal sealed class BatchTopologyError
    {
        public int Index;
        public string Message;
        public override string ToString() => $"op {Index}: {Message}";
    }

    internal static class BatchReferenceResolver
    {
        public const string IdPattern = "^[A-Za-z_][A-Za-z0-9_-]*$";
        private static readonly Regex IdRegex = new Regex(IdPattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex TargetRegex = new Regex("^[A-Za-z0-9_-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsValidId(string id) => !string.IsNullOrEmpty(id) && IdRegex.IsMatch(id);

        /// <summary>True for a "$$…" string — a literal whose leading "$" was escaped.</summary>
        public static bool IsEscaped(string value) => value != null && value.StartsWith("$$", StringComparison.Ordinal);

        /// <summary>"$$5" → "$5" (one escaping "$" removed). Non-escaped strings are returned unchanged.</summary>
        public static string Unescape(string value) => IsEscaped(value) ? value.Substring(1) : value;

        /// <summary>
        /// Parses "$&lt;target&gt;", "$&lt;target&gt;.&lt;path&gt;" or "$&lt;target&gt;[n]…".
        /// Returns true when the string is a reference (target non-empty).
        /// Escaped strings ("$$…") and strings not starting with "$" are not
        /// references. A malformed reference ("$", "$.x", "$0 x") returns true
        /// with <paramref name="error"/> set so callers can report it instead
        /// of silently passing the literal through.
        /// </summary>
        public static bool ParseReference(string value, out string target, out string path, out string error)
        {
            target = null; path = null; error = null;
            if (value == null || value.Length < 2 || value[0] != '$' || value[1] == '$') return false;

            var body = value.Substring(1);
            int i = 0;
            while (i < body.Length && body[i] != '.' && body[i] != '[') i++;
            var candidate = body.Substring(0, i);
            if (!TargetRegex.IsMatch(candidate))
            {
                error = $"malformed reference '{value}': expected \"$<id-or-index>\" or \"$<id-or-index>.<path>\" (use \"$$\" for a literal '$')";
                return true;
            }
            target = candidate;
            if (i >= body.Length) { path = ""; return true; }
            path = body[i] == '.' ? body.Substring(i + 1) : body.Substring(i);
            if (path.Length == 0)
            {
                error = $"malformed reference '{value}': empty path after '.'";
                return true;
            }
            if (!TryParsePath(path, out _, out var pathError))
                error = $"malformed reference '{value}': {pathError}";
            return true;
        }

        public static bool ParseReference(string value, out string target, out string path) =>
            ParseReference(value, out target, out path, out _);

        // ─── Path grammar ────────────────────────────────────────────

        /// <summary>
        /// `a.b[3].c` → ["a", "b", 3, "c"]. Segments are string keys or int
        /// indexes. An empty path selects the whole value.
        /// </summary>
        public static bool TryParsePath(string path, out List<object> segments, out string error)
        {
            segments = new List<object>();
            error = null;
            if (string.IsNullOrEmpty(path)) return true;

            int i = 0, n = path.Length;
            bool expectKey = true;
            while (i < n)
            {
                var c = path[i];
                if (c == '[')
                {
                    var close = path.IndexOf(']', i + 1);
                    if (close < 0) { error = $"unterminated '[' in path '{path}'"; return false; }
                    var numText = path.Substring(i + 1, close - i - 1);
                    if (!int.TryParse(numText, NumberStyles.None, CultureInfo.InvariantCulture, out var idx))
                    {
                        error = $"non-numeric index '[{numText}]' in path '{path}'";
                        return false;
                    }
                    segments.Add(idx);
                    i = close + 1;
                    expectKey = false;
                    continue;
                }
                if (c == '.')
                {
                    if (expectKey) { error = $"empty segment in path '{path}'"; return false; }
                    i++;
                    expectKey = true;
                    if (i >= n) { error = $"trailing '.' in path '{path}'"; return false; }
                    continue;
                }
                if (c == ']') { error = $"unexpected ']' in path '{path}'"; return false; }
                var start = i;
                while (i < n && path[i] != '.' && path[i] != '[' && path[i] != ']') i++;
                segments.Add(path.Substring(start, i - start));
                expectKey = false;
            }
            return true;
        }

        /// <summary>
        /// Walks MiniJSON-shaped data (also tolerates typed collections such as
        /// List&lt;Dictionary&lt;string,object&gt;&gt; that tools return). False when
        /// any segment does not exist.
        /// </summary>
        public static bool TrySelect(object root, IList<object> segments, out object value)
        {
            value = root;
            if (segments == null) return true;
            foreach (var seg in segments)
            {
                if (seg is int idx)
                {
                    if (value is string) return false;
                    if (value is IList list)
                    {
                        if (idx < 0 || idx >= list.Count) return false;
                        value = list[idx];
                        continue;
                    }
                    return false;
                }
                var key = seg as string;
                if (key == null) return false;
                if (value is IDictionary<string, object> dict)
                {
                    if (!dict.TryGetValue(key, out var v)) return false;
                    value = v;
                    continue;
                }
                if (value is IDictionary anyDict)
                {
                    if (!anyDict.Contains(key)) return false;
                    value = anyDict[key];
                    continue;
                }
                return false;
            }
            return true;
        }

        public static bool TrySelectPath(object root, string path, out object value, out string error)
        {
            value = null;
            if (!TryParsePath(path, out var segments, out error)) return false;
            if (TrySelect(root, segments, out value)) return true;
            error = $"path '{path}' not found";
            return false;
        }

        /// <summary>
        /// Deep copy into plain MiniJSON types (Dictionary&lt;string,object&gt; /
        /// List&lt;object&gt;) so a substituted value never aliases the stored
        /// result and typed collections are normalized.
        /// </summary>
        public static object CloneJson(object value)
        {
            switch (value)
            {
                case null: return null;
                case string s: return s;
                case IDictionary<string, object> d:
                {
                    var copy = new Dictionary<string, object>(d.Count);
                    foreach (var kv in d) copy[kv.Key] = CloneJson(kv.Value);
                    return copy;
                }
                case IDictionary anyDict:
                {
                    var copy = new Dictionary<string, object>();
                    foreach (DictionaryEntry kv in anyDict) copy[kv.Key?.ToString() ?? ""] = CloneJson(kv.Value);
                    return copy;
                }
                case IEnumerable enumerable:
                {
                    var copy = new List<object>();
                    foreach (var item in enumerable) copy.Add(CloneJson(item));
                    return copy;
                }
                default: return value;
            }
        }

        // ─── Resolution ──────────────────────────────────────────────

        /// <summary>
        /// Returns a copy of <paramref name="paramsTree"/> with every reference
        /// replaced by the referenced op's full result (cloned) and every "$$"
        /// escape unescaped. <paramref name="ops"/> holds the state of ALL ops;
        /// only ops with Index &lt; <paramref name="currentIndex"/> may be
        /// referenced. Returns null with <paramref name="error"/> set on the
        /// first unresolvable reference.
        /// </summary>
        public static object Resolve(object paramsTree, IReadOnlyList<BatchOpState> ops, int currentIndex, out string error)
        {
            error = null;
            return ResolveNode(paramsTree, ops, currentIndex, ref error);
        }

        /// <summary>Convenience overload: every op in <paramref name="results"/> counts as earlier.</summary>
        public static object Resolve(object paramsTree, IReadOnlyList<BatchOpState> results, out string error) =>
            Resolve(paramsTree, results, results?.Count ?? 0, out error);

        private static object ResolveNode(object node, IReadOnlyList<BatchOpState> ops, int currentIndex, ref string error)
        {
            if (error != null) return null;
            switch (node)
            {
                case string s:
                    return ResolveString(s, ops, currentIndex, ref error);
                case Dictionary<string, object> dict:
                {
                    var copy = new Dictionary<string, object>(dict.Count);
                    foreach (var kv in dict)
                    {
                        var v = ResolveNode(kv.Value, ops, currentIndex, ref error);
                        if (error != null) return null;
                        copy[kv.Key] = v;
                    }
                    return copy;
                }
                case List<object> list:
                {
                    var copy = new List<object>(list.Count);
                    foreach (var item in list)
                    {
                        var v = ResolveNode(item, ops, currentIndex, ref error);
                        if (error != null) return null;
                        copy.Add(v);
                    }
                    return copy;
                }
                default:
                    return node;
            }
        }

        private static object ResolveString(string s, IReadOnlyList<BatchOpState> ops, int currentIndex, ref string error)
        {
            if (IsEscaped(s)) return Unescape(s);
            if (!ParseReference(s, out var target, out var path, out var parseError)) return s;
            if (parseError != null) { error = parseError; return null; }

            var state = FindTarget(ops, target);
            if (state == null)
            {
                error = $"reference '{s}' targets unknown op '{target}' (only an earlier op's id or 0-based index can be referenced)";
                return null;
            }
            if (state.Index >= currentIndex)
            {
                error = $"reference '{s}' targets op {state.Label} which runs later — references are backward-only";
                return null;
            }
            switch (state.Status)
            {
                case BatchOpStatus.Failed:
                    error = $"reference '{s}' targets op {state.Label} which failed";
                    return null;
                case BatchOpStatus.Skipped:
                case BatchOpStatus.Pending:
                    error = $"reference '{s}' targets op {state.Label} which was skipped";
                    return null;
            }
            if (state.Result == null)
            {
                error = $"reference '{s}' targets op {state.Label} which returned no result";
                return null;
            }
            if (!TryParsePath(path, out var segments, out var pathError))
            {
                error = $"malformed reference '{s}': {pathError}";
                return null;
            }
            if (!TrySelect(state.Result, segments, out var value))
            {
                error = $"reference '{s}' resolved to nothing: path '{path}' not found in op {state.Label}'s result";
                return null;
            }
            return CloneJson(value);
        }

        /// <summary>An id match wins over an index match.</summary>
        public static BatchOpState FindTarget(IReadOnlyList<BatchOpState> ops, string target)
        {
            if (ops == null || string.IsNullOrEmpty(target)) return null;
            foreach (var op in ops)
                if (op != null && !string.IsNullOrEmpty(op.Id) && string.Equals(op.Id, target, StringComparison.Ordinal)) return op;
            if (int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                foreach (var op in ops)
                    if (op != null && op.Index == index) return op;
            return null;
        }

        private static BatchOperation FindTarget(IReadOnlyList<BatchOperation> ops, string target)
        {
            if (ops == null || string.IsNullOrEmpty(target)) return null;
            foreach (var op in ops)
                if (op != null && !string.IsNullOrEmpty(op.Id) && string.Equals(op.Id, target, StringComparison.Ordinal)) return op;
            if (int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                foreach (var op in ops)
                    if (op != null && op.Index == index) return op;
            return null;
        }

        // ─── Topology (dry run) ──────────────────────────────────────

        /// <summary>
        /// Static validation without results: ids well-formed and unique,
        /// every reference well-formed and pointing at an EARLIER op.
        /// </summary>
        public static bool ValidateTopology(IReadOnlyList<BatchOperation> operations, out List<BatchTopologyError> errors)
        {
            errors = new List<BatchTopologyError>();
            if (operations == null) return true;

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var op in operations)
            {
                if (op == null) continue;
                if (op.Id == null) continue;
                if (!IsValidId(op.Id))
                    errors.Add(new BatchTopologyError { Index = op.Index, Message = $"id '{op.Id}' is invalid (must match {IdPattern})" });
                else if (!seenIds.Add(op.Id))
                    errors.Add(new BatchTopologyError { Index = op.Index, Message = $"id '{op.Id}' is not unique" });
            }

            foreach (var op in operations)
            {
                if (op == null) continue;
                var opErrors = errors;
                var opIndex = op.Index;
                WalkStrings(op.Params, s =>
                {
                    if (IsEscaped(s)) return;
                    if (!ParseReference(s, out var target, out _, out var parseError)) return;
                    if (parseError != null)
                    {
                        opErrors.Add(new BatchTopologyError { Index = opIndex, Message = parseError });
                        return;
                    }
                    var targetOp = FindTarget(operations, target);
                    if (targetOp == null)
                        opErrors.Add(new BatchTopologyError { Index = opIndex, Message = $"reference '{s}' targets unknown op '{target}'" });
                    else if (targetOp.Index >= opIndex)
                        opErrors.Add(new BatchTopologyError { Index = opIndex, Message = $"reference '{s}' targets op {targetOp.Label} which does not run earlier — references are backward-only" });
                });
            }
            return errors.Count == 0;
        }

        /// <summary>Visits every string leaf of a MiniJSON tree.</summary>
        public static void WalkStrings(object node, Action<string> visit)
        {
            switch (node)
            {
                case string s: visit(s); break;
                case IDictionary<string, object> dict:
                    foreach (var kv in dict) WalkStrings(kv.Value, visit);
                    break;
                case IList list:
                    foreach (var item in list) WalkStrings(item, visit);
                    break;
            }
        }
    }
}

#endif
