// SceneSearchTools — find_scene_objects: Unity Search ("scene" provider) based
// scene queries with a hierarchy-tree result, modeled after Unity AI
// Assistant's Unity.FindSceneObjects.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using UnityEditor;
using UnityEditor.Search;

using UnityEngine;

namespace UnityMCP
{
    internal static class SceneSearchTools
    {
        [MCPTool("find_scene_objects", Description = "Find GameObjects in loaded scenes using Unity Search query syntax. Examples: 't:Light' (by component type), 'wall' (by name substring), 'path=/Structures/Wall5' (by hierarchy path), 'layer=7', 'tag=Player', 't:Renderer -t:MeshRenderer' (negation), 't:Light or t:Camera' (boolean). Returns matches with instanceId, path, and components, plus a hierarchy tree view. Paginated.", ReadOnly = true, Tags = new[] { "scenes" })]
        [MCPParam("query", Required = true, Description = "Unity Search scene query (see tool description for syntax)")]
        [MCPParam("countOnly", Type = "boolean", Description = "Return only query and total across all matches, ignoring page and pageSize (default false).")]
        [MCPParam("pageSize", Type = "number", Description = "Results per page (default 20, max 50)")]
        [MCPParam("page", Type = "number", Description = "1-based page number (default 1)")]
        internal static object FindSceneObjects(Dictionary<string, object> args)
        {
            var query = ToolRegistry.GetString(args, "query");
            if (string.IsNullOrEmpty(query))
                return new Dictionary<string, object> { { "error", "query is required" } };

            var pageSize = Math.Clamp(ToolRegistry.GetInt(args, "pageSize", 20), 1, 50);
            var page = Math.Max(1, ToolRegistry.GetInt(args, "page", 1));

            List<GameObject> matches;
            try
            {
                using var context = SearchService.CreateContext("scene", query);
                using var request = SearchService.Request(context, SearchFlags.Synchronous);
                var distinctMatches = request
                    .Select(item => item?.ToObject<GameObject>())
                    .Where(go => go != null)
                    .Distinct();
                if (ToolRegistry.GetBool(args, "countOnly"))
                    return new Dictionary<string, object> { { "query", query }, { "total", distinctMatches.Count() } };
                matches = distinctMatches.ToList();
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "error", $"Search failed: {ex.Message}" } };
            }

            var total = matches.Count;
            var pageItems = matches.Skip((page - 1) * pageSize).Take(pageSize).ToList();

            var results = pageItems.Select(go => new Dictionary<string, object>
            {
                { "name", go.name },
                { "instanceId", ToolRegistry.GetObjectId(go) },
                { "path", ToolRegistry.GetGameObjectPath(go) },
                { "hierarchyPath", ObjectRefResolver.HierarchyPath(go) },
                { "globalId", GlobalIdOrNull(go) },
                { "active", go.activeInHierarchy },
                { "tag", go.tag },
                { "layer", LayerMask.LayerToName(go.layer) },
                { "components", go.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name).ToList() }
            }).Cast<object>().ToList();

            var response = new Dictionary<string, object>
            {
                { "query", query },
                { "total", total },
                { "page", page },
                { "pageCount", (total + pageSize - 1) / pageSize },
                { "results", results },
                { "tree", BuildHierarchyTree(pageItems) }
            };
            return response;
        }

        private static string GlobalIdOrNull(UnityEngine.Object o)
        {
            try { return GlobalObjectId.GetGlobalObjectIdSlow(o).ToString(); } catch { return null; }
        }

        /// <summary>
        /// Renders the matched objects (plus their ancestor chain) as an
        /// indented tree — matched nodes are marked with '*'.
        /// </summary>
        private static string BuildHierarchyTree(List<GameObject> matches)
        {
            var matchSet = new HashSet<Transform>(matches.Select(m => m.transform));
            var visible = new HashSet<Transform>();
            foreach (var m in matches)
            {
                var t = m.transform;
                while (t != null && visible.Add(t))
                    t = t.parent;
            }

            var sb = new StringBuilder();
            var roots = visible.Where(t => t.parent == null).OrderBy(t => t.GetSiblingIndex());
            foreach (var root in roots)
                AppendNode(sb, root, 0, visible, matchSet);
            return sb.ToString().TrimEnd();
        }

        private static void AppendNode(StringBuilder sb, Transform node, int indent, HashSet<Transform> visible, HashSet<Transform> matches)
        {
            sb.Append(new string(' ', indent * 2));
            if (matches.Contains(node)) sb.Append("* ");
            sb.AppendLine(node.name);
            foreach (Transform child in node)
            {
                if (visible.Contains(child))
                    AppendNode(sb, child, indent + 1, visible, matches);
            }
        }
    }
}

#endif
