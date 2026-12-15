// ToolSuggest — what an unknown tool name most likely meant, for UNKNOWN_TOOL
// replies (ToolRegistry.Execute, batch dry runs).
//
// Agents often send an ACTION as the tool ("is_playing", "refresh") or a
// tool's subject ("material"), so spelling distance over tool names alone
// points them at unrelated tools (refresh → reflect). The ranking, first hit
// wins:
//   1. the tool name itself, ignoring case, or one edit away;
//   2. a whole '_' segment of tool names (material → manage_material);
//   3. an exact action (is_playing → manage_editor {action:"is_playing"});
//      shared by several tools: the one whose name contains it, else candidates;
//   4. a unique action prefix on a '_' boundary (refresh → refresh_assets);
//   5. a tool-name substring;
//   6. a tool name at most two edits away.
// Pure: tested with the live registry and synthetic tables.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityMCP
{
    internal sealed class ToolSuggestion
    {
        /// <summary>The single best tool, or null when nothing or several fit equally.</summary>
        public string Tool;
        /// <summary>The action of <see cref="Tool"/> the name matched (null: the tool itself).</summary>
        public string Action;
        /// <summary>Equally good (tool, action?) pairs when no single one wins (at most <see cref="ToolSuggest.MaxCandidates"/>).</summary>
        public readonly List<KeyValuePair<string, string>> Candidates = new List<KeyValuePair<string, string>>();

        public bool IsEmpty => Tool == null && Candidates.Count == 0;

        /// <summary>`manage_editor {action:"is_playing"}` or `reflect`.</summary>
        public static string CallText(string tool, string action) => action == null ? tool : tool + " {action:\"" + action + "\"}";
    }

    internal static class ToolSuggest
    {
        public const int MaxCandidates = 5;

        public static ToolSuggestion Resolve(string given, IReadOnlyDictionary<string, string[]> actionsByTool)
        {
            var s = new ToolSuggestion();
            if (string.IsNullOrWhiteSpace(given) || actionsByTool == null || actionsByTool.Count == 0) return s;
            var g = given.Trim().ToLowerInvariant();
            if (g.StartsWith("unity_", StringComparison.Ordinal) && g.Length > 6) g = g.Substring(6);
            var tools = actionsByTool.Keys.Where(t => !string.IsNullOrEmpty(t)).OrderBy(t => t, StringComparer.Ordinal).ToList();
            string[] Actions(string t) => actionsByTool.TryGetValue(t, out var a) && a != null ? a : Array.Empty<string>();

            // 1. The tool itself, or a one-letter slip.
            var near = tools.Select(t => (tool: t, d: StringSuggest.Distance(g, t))).Where(x => x.d <= 1).OrderBy(x => x.d).FirstOrDefault();
            if (near.tool != null) return Single(s, near.tool, null);

            // 2. A whole name segment: material → manage_material, scene → manage_scene.
            var segment = tools.Where(t => t.Split('_').Contains(g)).ToList();
            if (segment.Count == 1) return Single(s, segment[0], null);
            if (segment.Count > 1)
            {
                var manage = segment.FirstOrDefault(t => t == "manage_" + g);
                return manage != null ? Single(s, manage, null) : Several(s, segment.Select(t => new KeyValuePair<string, string>(t, null)));
            }

            // 3. An action sent as the tool.
            var exact = tools.Select(t => (tool: t, action: Actions(t).FirstOrDefault(a => string.Equals(a, g, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.action != null).ToList();
            if (exact.Count == 1) return Single(s, exact[0].tool, exact[0].action);
            if (exact.Count > 1)
            {
                var named = exact.Where(x => x.tool.Contains(g)).ToList();
                return named.Count == 1
                    ? Single(s, named[0].tool, named[0].action)
                    : Several(s, exact.Select(x => new KeyValuePair<string, string>(x.tool, x.action)));
            }

            // 4. The start of one action: refresh → refresh_assets.
            var prefixed = tools.SelectMany(t => Actions(t).Where(a => a.StartsWith(g + "_", StringComparison.OrdinalIgnoreCase)).Select(a => new KeyValuePair<string, string>(t, a))).ToList();
            if (prefixed.Count == 1) return Single(s, prefixed[0].Key, prefixed[0].Value);
            if (prefixed.Count > 1) return Several(s, prefixed);

            // 5. Part of a tool name.
            if (g.Length >= 3)
            {
                var sub = tools.Where(t => t.Contains(g) || g.Contains(t)).ToList();
                if (sub.Count == 1) return Single(s, sub[0], null);
                if (sub.Count > 1) return Several(s, sub.Select(t => new KeyValuePair<string, string>(t, null)));
            }

            // 6. A close spelling only (three edits turned refresh into reflect).
            var close = tools.Select(t => (tool: t, d: StringSuggest.Distance(g, t))).Where(x => x.d <= 2).OrderBy(x => x.d).FirstOrDefault();
            return close.tool != null ? Single(s, close.tool, null) : s;
        }

        private static ToolSuggestion Single(ToolSuggestion s, string tool, string action)
        {
            s.Tool = tool;
            s.Action = action;
            return s;
        }

        private static ToolSuggestion Several(ToolSuggestion s, IEnumerable<KeyValuePair<string, string>> pairs)
        {
            foreach (var p in pairs)
            {
                if (s.Candidates.Count >= MaxCandidates) break;
                s.Candidates.Add(p);
            }
            return s;
        }
    }
}

#endif
