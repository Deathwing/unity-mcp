#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class ComponentResources
    {
        const string Prefix = "unity://scene/component/";
        const int PageSize = 16, ScanLimit = 512;
        static readonly Regex Route = new Regex(@"\Aunity://scene/component/(-?[1-9][0-9]{0,19})(?:/(0|[1-9][0-9]?))?\z");
        static readonly Regex Sensitive = new Regex(
            "pass|pwd|secret|credential|token|key|auth|bearer|cookie|session|signature|certificate|private|security|pin|salt|hash|encrypt|cipher|account|userid|email|phone|address|login|payment|creditcard|otp|connectionstring",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static bool Parse(string uri, out string token, out int page)
        {
            token = null;
            page = 0;
            if (uri == null || uri.Length > Prefix.Length + 23) return false;
            var match = Route.Match(uri);
            if (!match.Success) return false;
            token = match.Groups[1].Value;
            if (match.Groups[2].Success) page = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            return page < ScanLimit / PageSize && ObjectRefResolver.TryParseId(token, out var id) && id != 0;
        }

        internal static bool Matches(string uri) => Parse(uri, out _, out _);

        // InstanceIDToObject can load arbitrary assets. Search only existing hierarchies,
        // including inactive children, and never resolve a serialized reference.
        static Component Find(string token)
        {
            int remaining = 50000, components = 200000;
            var pending = new Stack<Transform>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)) continue;
                if (scene.rootCount > remaining) break;
                foreach (var root in scene.GetRootGameObjects()) pending.Push(root.transform);
                while (pending.Count > 0)
                {
                    if (--remaining < 0) throw new ArgumentException("Scene component lookup exceeded the scan limit.");
                    if ((remaining & 255) == 0) McpCancellation.ThrowIfCancellationRequested();
                    var node = pending.Pop();
                    var go = node.gameObject;
                    int count = go.GetComponentCount();
                    if (count > components) throw new ArgumentException("Scene component lookup exceeded the scan limit.");
                    components -= count;
                    for (int j = 0; j < count; j++)
                    {
                        var c = go.GetComponentAtIndex(j);
                        if (!c || ToolRegistry.GetObjectId(c) != token) continue;
                        if (EditorUtility.IsPersistent(c) || PrefabStageUtility.GetPrefabStage(go) != null ||
                            ((go.hideFlags | c.hideFlags) & HideFlags.DontSaveInEditor) != 0)
                            throw new ArgumentException("Expected a component in a loaded scene outside Prefab Mode.");
                        return c;
                    }
                    if (node.childCount > remaining - pending.Count)
                        throw new ArgumentException("Scene component lookup exceeded the scan limit.");
                    for (int j = node.childCount - 1; j >= 0; j--) pending.Push(node.GetChild(j));
                }
            }
            throw new ArgumentException("Expected a current loaded scene component ID within the scan limit.");
        }

        internal static Map Describe(string uri)
        {
            if (!Parse(uri, out string token, out int page))
                throw new ArgumentException("Expected a scene component instanceId and optionally a zero-based page.");
            var component = Find(token);
            var fields = new List<object>();
            int offset = page * PageSize, seen = 0, scanned = 0;
            bool next = false, truncated = false;
            using var so = new SerializedObject(component);
            using var it = so.GetIterator();
            for (bool more = it.NextVisible(true); more; more = it.NextVisible(false))
            {
                if (scanned++ == ScanLimit) { truncated = true; break; }
                string path = it.propertyPath;
                if (path.Length > 256 || path == "m_Script" || path == "m_EditorClassIdentifier" ||
                    Sensitive.IsMatch(new string(path.Where(char.IsLetterOrDigit).ToArray()))) continue;
                if (seen++ < offset) continue;
                if (fields.Count == PageSize) { next = true; break; }
                fields.Add(Field(it, path));
            }
            if (page > 0 && fields.Count == 0) throw new ArgumentException("Page is outside the visible component fields.");
            return new Map {
                ["instanceId"] = token, ["gameObjectId"] = ToolRegistry.GetObjectId(component.gameObject),
                ["type"] = component.GetType().FullName, ["page"] = page, ["pageSize"] = PageSize,
                ["fields"] = fields, ["truncated"] = truncated,
                ["next"] = next ? Prefix + token + "/" + (page + 1).ToString(CultureInfo.InvariantCulture) : null
            };
        }

        static Map Field(SerializedProperty property, string path)
        {
            var field = new Map { ["path"] = path, ["type"] = property.propertyType.ToString() };
            // Explicit scalar allowlist. Do not feed strings, references, arrays or
            // arbitrary structs into the general recursive serializer.
            switch (property.propertyType)
            {
                case SerializedPropertyType.Boolean:
                    field["value"] = property.boolValue;
                    break;
                case SerializedPropertyType.Integer:
                    string kind = SerializedEdit.IntegerKind(property);
                    if (kind != "byte" && kind != "sbyte" && kind != "integer")
                        field["value"] = SerializedEdit.IntegerValue(property);
                    break;
                case SerializedPropertyType.Float:
                    if (MiniJSON.NonFiniteToken(property.doubleValue) == null)
                        field["value"] = property.doubleValue;
                    break;
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Rect:
                    var values = (Map)ToolRegistry.SerializedPropertyToValue(property);
                    if (values.Values.All(value => MiniJSON.NonFiniteToken(value) == null))
                        field["value"] = values;
                    break;
                case SerializedPropertyType.Generic:
                    if (property.isArray) field["arraySize"] = property.arraySize;
                    break;
            }
            return field;
        }
    }
}
#endif
