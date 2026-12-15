using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    /// <summary>Opt in to development player inspection. Implementations must be synchronous and side-effect free.</summary>
    public interface IMCPInspectable
    {
        void DescribeMCP(MCPFields fields);
    }

    /// <summary>Only explicitly supplied scalar values are published. Never pass secrets.</summary>
    public sealed class MCPFields
    {
        internal readonly Row Data = new Row();
        internal MCPFields() { }

        public void Add(string name, bool value) => Put(name, value);
        public void Add(string name, double value)
        {
            if (double.IsInfinity(value) || double.IsNaN(value)) throw new ArgumentOutOfRangeException(nameof(value));
            Put(name, value);
        }
        public void Add(string name, string value)
        {
            if (value?.Length > 256) throw new ArgumentOutOfRangeException(nameof(value));
            Put(name, value);
        }

        private void Put(string name, object value)
        {
            if (Data.Count >= 32 || string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Contains(".") ||
                name == "__proto__" || name == "constructor" || name == "prototype")
                throw new ArgumentException("Expected up to 32 short, distinct field names without dots.");
            Data.Add(name, value);
        }
    }

    internal static class PlayerInspector
    {
        public const string Description = "Read loaded scenes and components. Exact scene, escaped path, name, id or component filter. offset and limit (1–64). includeInactive defaults true. Project fields via IMCPInspectable only.";
        private const int VisitLimit = 20000, MaxDepth = 128;

        internal static object Read(Row args)
        {
            var sceneName = PlayerArgs.Str(args, "scene");
            var name = PlayerArgs.Str(args, "name");
            var path = PlayerArgs.Str(args, "path");
            var id = PlayerArgs.Str(args, "id");
            var component = PlayerArgs.Str(args, "component");
            var inactive = PlayerArgs.Bool(args, "includeInactive", true);
            int offset = PlayerArgs.IntStrict(args, "offset", 0, 0, VisitLimit - 1);
            int limit = PlayerArgs.IntStrict(args, "limit", 20, 1, 64);
            int visited = 0, skipped = 0, bytes = 0;
            bool incomplete = false, more = false;
            var rows = new List<Row>();
            var components = new List<Component>();
            var stack = new Stack<(Transform node, string prefix, int depth)>();
            for (int i = 0; i < SceneManager.sceneCount && !more && visited < VisitLimit; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || (sceneName != null && scene.name != sceneName)) continue;
                var roots = scene.GetRootGameObjects();
                if (roots.Length > VisitLimit) incomplete = true;
                for (int j = Math.Min(VisitLimit, roots.Length) - 1; j >= 0; j--)
                    if (roots[j]) stack.Push((roots[j].transform, "", 0));
                while (stack.Count > 0 && !more)
                {
                    if (visited >= VisitLimit) { incomplete = true; break; }
                    visited++;
                    var (node, prefix, depth) = stack.Pop();
                    if (!node) continue;
                    var go = node.gameObject;
                    if (!inactive && !go.activeInHierarchy) continue;
                    string segment = go.name.Replace("~", "~0").Replace("/", "~1");
                    var key = prefix + "/" + segment;
                    if (key.Length > 2048) { incomplete = true; continue; }
                    if (depth < MaxDepth)
                    {
                        int count = Math.Min(node.childCount, VisitLimit - visited);
                        if (count < node.childCount) incomplete = true;
                        // Visit children before later siblings. Cap the pending frontier, even for wide trees.
                        if (count > VisitLimit - stack.Count) { count = VisitLimit - stack.Count; incomplete = true; }
                        for (int j = count - 1; j >= 0; j--) stack.Push((node.GetChild(j), key, depth + 1));
                    }
                    else if (node.childCount > 0) incomplete = true;
                    if ((name != null && go.name != name) || (path != null && key != path) ||
                        (id != null && JsonValue.ObjectId(go) != id)) continue;
                    go.GetComponents(components);
                    if (component != null && !components.Exists(c => c &&
                        (c.GetType().Name == component || c.GetType().FullName == component))) continue;
                    if (skipped < offset) { skipped++; continue; }
                    if (rows.Count >= limit) { more = true; break; }
                    var details = new List<Row>();
                    int detailBytes = 0;
                    foreach (var c in components)
                    {
                        if (details.Count >= 64) break;
                        var info = Describe(c);
                        detailBytes += Encoding.UTF8.GetByteCount(MiniJSON.Serialize(info));
                        if (detailBytes > 32768) break;
                        details.Add(info);
                    }
                    var row = new Row
                    {
                        ["id"] = JsonValue.ObjectId(go), ["scene"] = scene.name, ["path"] = key,
                        ["name"] = go.name, ["depth"] = depth, ["children"] = node.childCount,
                        ["activeSelf"] = go.activeSelf, ["activeInHierarchy"] = go.activeInHierarchy,
                        ["layer"] = go.layer, ["position"] = V(node.position), ["rotation"] = V(node.eulerAngles),
                        ["scale"] = V(node.lossyScale), ["components"] = details,
                        ["omittedComponents"] = components.Count - details.Count
                    };
                    bytes += Encoding.UTF8.GetByteCount(MiniJSON.Serialize(row));
                    if (bytes > 131072) { more = true; break; }
                    rows.Add(row);
                }
            }
            return new Row
            {
                ["frame"] = Time.frameCount, ["objects"] = rows, ["visited"] = visited,
                ["incomplete"] = incomplete || visited >= VisitLimit,
                ["nextOffset"] = more ? (object)(offset + rows.Count) : null
            };
        }

        private static float[] V(Vector3 v) => new[] { v.x, v.y, v.z };

        private static Row Describe(Component c)
        {
            if (!c) return new Row { ["missing"] = true };
            var info = new Row { ["type"] = c.GetType().FullName };
            if (c is Behaviour behaviour) info["enabled"] = behaviour.enabled;
            if (c is Renderer renderer) info["enabled"] = renderer.enabled;
#if UNITY_MCP_INSPECT_PHYSICS
            if (c is Collider collider)
            {
                info["enabled"] = collider.enabled;
                info["trigger"] = collider.isTrigger;
                info["boundsCenter"] = V(collider.bounds.center);
                info["boundsSize"] = V(collider.bounds.size);
            }
#endif
#if UNITY_MCP_INSPECT_PHYSICS2D
            if (c is Collider2D collider2D)
            {
                info["enabled"] = collider2D.enabled;
                info["trigger"] = collider2D.isTrigger;
                info["boundsCenter"] = V(collider2D.bounds.center);
                info["boundsSize"] = V(collider2D.bounds.size);
            }
#endif
            if (c is IMCPInspectable provider)
            {
                var fields = new MCPFields();
                try { provider.DescribeMCP(fields); info["fields"] = new Row(fields.Data); }
                catch (Exception ex) { info["providerError"] = ex.GetType().Name; }
            }
            return info;
        }
    }
}
