#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class PrefabResources
    {
        const int MaxNodes = 128, MaxComponents = 256, PerNode = 32;
        const string Prefix = "unity://project/prefab/";
        static readonly Regex Route = new Regex(@"\Aunity://project/prefab/[0-9a-fA-F]{32}(/hierarchy(/compact)?)?\z");

        internal static bool Matches(string uri) => uri != null && Route.IsMatch(uri);

        internal static Map Describe(string uri)
        {
            if (!Matches(uri)) throw new ArgumentException("Expected a prefab GUID or its hierarchy resource.");
            string guid = uri.Substring(Prefix.Length, 32).ToLowerInvariant();
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path) || !(path.StartsWith("Assets/", StringComparison.Ordinal) ||
                path.StartsWith("Packages/", StringComparison.Ordinal)) ||
                !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ||
                AssetDatabase.GetMainAssetTypeAtPath(path) != typeof(GameObject))
                throw new ArgumentException("Unknown project prefab GUID.");

            // Read only the imported main asset. Neither a scene instance nor
            // an editable Prefab Mode copy is needed to inspect this tree.
            var root = AssetDatabase.LoadMainAssetAtPath(path) as GameObject;
            if (!root || !EditorUtility.IsPersistent(root) || !PrefabUtility.IsPartOfPrefabAsset(root))
                throw new ArgumentException("The GUID does not resolve to a prefab asset.");
            var kind = PrefabUtility.GetPrefabAssetType(root);
            if (kind != PrefabAssetType.Regular && kind != PrefabAssetType.Variant)
                throw new ArgumentException("Expected a regular prefab or prefab variant.");

            bool clipped = false;
            string Clip(string value, int limit)
            {
                if (value == null || value.Length <= limit) return value;
                clipped = true;
                if (char.IsHighSurrogate(value[limit - 1])) limit--;
                return value.Substring(0, limit) + "…";
            }

            var result = new Map {
                ["guid"] = guid, ["path"] = Clip(path, 512), ["assetType"] = kind.ToString()
            };
            bool compact = uri.EndsWith("/compact", StringComparison.Ordinal);
            bool hierarchy = compact || uri.EndsWith("/hierarchy", StringComparison.Ordinal);
            var types = new List<string>();
            var originalCounts = new Map();
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            // Bound the queue itself even for a very wide prefab. Parent
            // indices distinguish siblings with duplicate or slash-containing names.
            var pending = new List<(Transform node, int parent, int sibling)> { (root.transform, -1, 0) };
            var nodes = new List<object>();
            bool nodesTruncated = false, componentsTruncated = false;
            int remaining = MaxComponents;
            for (int i = 0; i < pending.Count; i++)
            {
                var (node, parent, sibling) = pending[i];
                var go = node.gameObject;
                int count = go.GetComponentCount();
                int take = Math.Min(count, Math.Min(remaining, PerNode));
                var components = new List<object>(take);
                for (int c = 0; c < take; c++)
                {
                    var component = go.GetComponentAtIndex(c);
                    var type = component ? Clip(component.GetType().FullName, 80) : null;
                    if (!compact || type == null) components.Add(type);
                    else
                    {
                        if (!ids.TryGetValue(type, out int id))
                        {
                            ids[type] = id = types.Count;
                            types.Add(type);
                        }
                        components.Add(id);
                    }
                }
                remaining -= take;
                componentsTruncated |= take < count;
                if (compact)
                {
                    // This walk always emits a contiguous prefix of the children
                    // in sibling order. Component count is implicit unless clipped.
                    if (take < count) originalCounts[i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = count;
                    nodes.Add(new object[] { parent, Clip(go.name, 96), go.activeSelf, go.layer,
                        node.childCount, components });
                }
                else nodes.Add(new Map {
                    ["index"] = i, ["parentIndex"] = parent, ["siblingIndex"] = sibling,
                    ["name"] = Clip(go.name, 96), ["activeSelf"] = go.activeSelf, ["layer"] = go.layer,
                    ["childCount"] = node.childCount, ["componentCount"] = count,
                    ["components"] = components, ["componentsTruncated"] = take < count
                });
                if (!hierarchy) break;
                int children = Math.Min(node.childCount, MaxNodes - pending.Count);
                nodesTruncated |= children < node.childCount;
                for (int c = 0; c < children; c++) pending.Add((node.GetChild(c), i, c));
            }
            if (hierarchy)
            {
                if (compact)
                {
                    result["format"] = "prefab-rows/1";
                    result["columns"] = new[] { "parentIndex", "name", "activeSelf", "layer", "childCount", "componentTypeIds" };
                    if (originalCounts.Count != 0) result["componentCounts"] = originalCounts;
                    result["types"] = types;
                    result["rows"] = nodes;
                }
                else result["nodes"] = nodes;
                result["nodesTruncated"] = nodesTruncated;
            }
            else result["root"] = nodes[0];
            result["stringsTruncated"] = clipped;
            result["truncated"] = clipped || nodesTruncated || componentsTruncated;
            return result;
        }
    }
}
#endif
