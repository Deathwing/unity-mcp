#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Obj = UnityEngine.Object;

namespace UnityMCP
{
    // Bounded summaries, without walking serialized data, invoking property
    // getters on user scripts, opening assets or changing the active scene.
    internal static class EditorResources
    {
        const string ObjectPrefix = "unity://scene/gameobject/";
        const string AssetPrefix = "unity://project/asset/";
        const string MenuUri = "unity://editor/menu-items";
        const int Limit = 128;
        static readonly (string uri, string name, string description)[] Entries =
        {
            ("unity://editor/selection", "Selection", "Active item and selected object IDs"),
            ("unity://editor/state", "Editor State", "Play and compile state, active scene and loaded scene count"),
            ("unity://editor/active-tool", "Active Tool", "Current transform tool and pivot settings"),
            ("unity://editor/windows", "Editor Windows", "Loaded Editor window types and focus"),
            (MenuUri, "Editor Menu", "First page of known Editor menu paths"),
            (MenuUri + "/{page}", "Editor Menu Page", "Menu paths by zero-based page, without invoking an item"),
            ("unity://editor/prefab-stage", "Prefab Stage", "Current Prefab Mode asset and root"),
            ("unity://scene/cameras", "Scene Cameras", "Loaded scene cameras, including disabled cameras"),
            ("unity://project/layers", "Layers", "Physics layer names and numeric indices"),
            ("unity://project/tags", "Tags", "Available GameObject tags"),
            ("unity://pipeline/renderer-features", "Renderer Features", "Renderer features in the current pipeline"),
            ("unity://scene/volumes", "Scene Volumes", "Loaded render volumes and profile references"),
            ("unity://rendering/stats", "Rendering Statistics", "Current Editor rendering counters"),
            (ObjectPrefix + "{instanceId}", "Scene Object", "A loaded GameObject, its parent and immediate children"),
            (ObjectPrefix + "{instanceId}/components", "Attached Components", "Component IDs in Inspector order, including missing scripts"),
            ("unity://scene/component/{instanceId}", "Component Fields", "First page of bounded numeric serialized values"),
            ("unity://scene/component/{instanceId}/{page}", "Component Field Page", "Serialized fields by zero-based page"),
            ("unity://tests/editmode", "EditMode Tests", "Last unfiltered EditMode discovery in this domain"),
            ("unity://tests/playmode", "PlayMode Tests", "Last unfiltered PlayMode discovery in this domain"),
            ("unity://tests/{mode}/{page}", "Test Inventory Page", "Use editmode or playmode and a zero-based page"),
            (AssetPrefix + "{guid}", "Asset", "Path, main type and importer identity for a project GUID"),
            ("unity://project/prefab/{guid}", "Prefab", "Prefab root and asset metadata"),
            ("unity://project/prefab/{guid}/hierarchy", "Prefab Hierarchy", "Bounded saved prefab hierarchy"),
            ("unity://project/prefab/{guid}/hierarchy/compact", "Compact Prefab Hierarchy",
                "Hierarchy rows in sibling order. Index by row, zero-based type IDs, null for missing scripts. componentCounts holds original totals by clipped row index.")
        };

        internal static void AppendTo(List<object> resources, List<object> templates)
        {
            foreach (var (uri, name, description) in Entries)
            {
                if (IsMenu(uri) && ToolDenylist.IsDisabled("execute_menu_item")) continue;
                if (uri.StartsWith("unity://scene/component/", StringComparison.Ordinal) && ComponentBlocked) continue;
                if (uri.StartsWith("unity://tests/", StringComparison.Ordinal) && ToolDenylist.IsDisabled("run_tests")) continue;
                if (uri == "unity://rendering/stats" && ToolDenylist.IsDisabled("manage_profiler")) continue;
                if (IsRendering(uri) && ToolDenylist.IsDisabled("manage_rendering")) continue;
                if (uri.StartsWith("unity://project/prefab/", StringComparison.Ordinal) && ToolDenylist.IsDisabled("manage_prefab")) continue;
                bool template = uri.Contains("{");
                (template ? templates : resources).Add(new Map {
                    [template ? "uriTemplate" : "uri"] = uri, ["name"] = name,
                    ["description"] = description, ["mimeType"] = "application/json"
                });
            }
        }

        static Map Describe(Obj obj) => obj ? new Map {
            ["instanceId"] = ToolRegistry.GetObjectId(obj), ["name"] = obj.name, ["type"] = obj.GetType().FullName
        } : null;

        static Map Items<T>(IReadOnlyList<T> items, Func<T, object> map) => new Map {
            ["total"] = items.Count, ["truncated"] = items.Count > Limit, ["items"] = items.Take(Limit).Select(map).ToList()
        };

        internal static bool IsObject(string uri, out string token, out long id, out bool components)
        {
            token = null;
            id = 0;
            const string tail = "/components";
            components = uri.EndsWith(tail, StringComparison.Ordinal);
            if (!uri.StartsWith(ObjectPrefix, StringComparison.Ordinal) || uri.Length > 90) return false;
            token = uri.Substring(ObjectPrefix.Length);
            if (components && token.Length <= tail.Length) return false;
            if (components) token = token.Substring(0, token.Length - tail.Length);
            if (token.Length == 0 || token.Length > 20) return false;
            int start = token[0] == '-' ? 1 : 0;
            if (start == token.Length || token[start] == '0') return false;
            for (int i = start; i < token.Length; i++)
                if (token[i] < '0' || token[i] > '9') return false;
            return ObjectRefResolver.TryParseId(token, out id) && id != 0;
        }

        internal static bool IsAsset(string uri) => uri.Length == AssetPrefix.Length + 32 &&
            uri.StartsWith(AssetPrefix, StringComparison.Ordinal) && Guid.TryParseExact(uri.Substring(AssetPrefix.Length), "N", out _);

        static Map DescribeObject(string token, long id, bool components)
        {
            var go = ToolRegistry.ObjectFromId(id) as GameObject;
            if (!go || ToolRegistry.GetObjectId(go) != token || !go.scene.IsValid() || !go.scene.isLoaded || EditorUtility.IsPersistent(go))
                throw new ArgumentException("Expected a current GameObject ID in a loaded scene.");
            var info = Describe(go);
            info["scene"] = go.scene.path;
            if (components)
            {
                var parts = go.GetComponents<Component>();
                info["components"] = Items(parts, component => component ? Describe(component) : new Map { ["missing"] = true });
                return info;
            }
            info["activeSelf"] = go.activeSelf;
            info["activeInHierarchy"] = go.activeInHierarchy;
            info["layer"] = go.layer;
            info["tag"] = go.tag;
            info["parent"] = go.transform.parent ? Describe(go.transform.parent.gameObject) : null;
            int count = go.transform.childCount;
            info["childCount"] = count;
            info["children"] = Enumerable.Range(0, Math.Min(count, Limit)).Select(i => Describe(go.transform.GetChild(i).gameObject)).ToList();
            info["truncated"] = count > Limit;
            return info;
        }

        internal static bool IsRendering(string uri) => uri == "unity://pipeline/renderer-features" ||
            uri == "unity://scene/volumes" || uri == "unity://rendering/stats";

        static bool IsMenu(string uri) => uri == MenuUri || uri.StartsWith(MenuUri + "/", StringComparison.Ordinal);

        static Map MenuPage(string uri)
        {
            if (ToolDenylist.IsDisabled("execute_menu_item")) throw new InvalidOperationException("Menu resources are disabled.");
            string key = uri == MenuUri ? "0" : uri.Substring(MenuUri.Length + 1);
            if (key.Length == 0 || key.Length > 6 || (key.Length > 1 && key[0] == '0') ||
                key.Any(c => c < '0' || c > '9')) throw new ArgumentException("Expected a zero-based menu page.");
            int page = int.Parse(key, System.Globalization.CultureInfo.InvariantCulture);
            var all = MenuCatalog.TryGetAllPaths();
            var paths = all ?? MenuCatalog.TryGetAllPaths(includeInternal: false) ?? new List<string>();
            paths.Sort(StringComparer.Ordinal);
            int offset = page * Limit;
            if (page > 0 && offset >= paths.Count) throw new ArgumentException("Menu page is outside the current catalog.");
            bool more = offset + Limit < paths.Count;
            return new Map {
                ["page"] = page, ["total"] = paths.Count, ["source"] = all == null ? "attributes" : "editorAndAttributes",
                ["items"] = paths.Skip(offset).Take(Limit).ToList(),
                ["next"] = more ? MenuUri + "/" + (page + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null
            };
        }

        internal static bool ComponentBlocked => ToolDenylist.IsDisabled("manage_gameobject") || ToolDenylist.IsDisabled("scene_query");

        static Map Data(string uri)
        {
            if (ComponentResources.Matches(uri))
            {
                if (ComponentBlocked) throw new InvalidOperationException("Component resources are disabled.");
                return ComponentResources.Describe(uri);
            }
            if (TestInventoryResources.Matches(uri))
            {
                if (ToolDenylist.IsDisabled("run_tests")) throw new InvalidOperationException("Test resources are disabled.");
                return TestInventoryResources.Describe(uri);
            }
            if (IsMenu(uri)) return MenuPage(uri);
            if (IsRendering(uri))
            {
                if (ToolDenylist.IsDisabled("manage_rendering") ||
                    (uri == "unity://rendering/stats" && ToolDenylist.IsDisabled("manage_profiler")))
                    throw new InvalidOperationException("Rendering resources are disabled.");
                return RenderResources.Describe(uri);
            }
            if (PrefabResources.Matches(uri))
            {
                if (ToolDenylist.IsDisabled("manage_prefab")) throw new InvalidOperationException("Prefab resources are disabled.");
                return PrefabResources.Describe(uri);
            }
            switch (uri)
            {
                case "unity://editor/selection":
                    var selection = Items(Selection.objects, Describe);
                    selection["active"] = Describe(Selection.activeObject);
                    return selection;
                case "unity://editor/state":
                    var active = SceneManager.GetActiveScene();
                    return new Map {
                        ["playing"] = EditorApplication.isPlaying, ["paused"] = EditorApplication.isPaused,
                        ["changingPlayMode"] = EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying,
                        ["compiling"] = EditorApplication.isCompiling, ["updating"] = EditorApplication.isUpdating,
                        ["activeScene"] = active.path, ["dirty"] = active.isDirty, ["sceneCount"] = SceneManager.sceneCount
                    };
                case "unity://editor/active-tool":
                    return new Map { ["tool"] = Tools.current.ToString(), ["pivotMode"] = Tools.pivotMode.ToString(),
                        ["pivotRotation"] = Tools.pivotRotation.ToString() };
                case "unity://editor/windows":
                    return Items(Resources.FindObjectsOfTypeAll<EditorWindow>(), window => new Map {
                        ["type"] = window.GetType().FullName, ["instanceId"] = ToolRegistry.GetObjectId(window),
                        ["focused"] = window == EditorWindow.focusedWindow
                    });
                case "unity://editor/prefab-stage":
                    var stage = PrefabStageUtility.GetCurrentPrefabStage();
                    return new Map { ["open"] = stage != null, ["path"] = stage?.assetPath, ["root"] = Describe(stage?.prefabContentsRoot) };
                case "unity://scene/cameras":
                    var cameras = Resources.FindObjectsOfTypeAll<Camera>().Where(c => c && c.gameObject.scene.IsValid() &&
                        c.gameObject.scene.isLoaded && !EditorSceneManager.IsPreviewScene(c.gameObject.scene) && !EditorUtility.IsPersistent(c)).ToList();
                    return Items(cameras, camera => new Map {
                        ["camera"] = Describe(camera), ["gameObject"] = Describe(camera.gameObject), ["scene"] = camera.gameObject.scene.path,
                        ["enabled"] = camera.enabled, ["active"] = camera.isActiveAndEnabled,
                        ["orthographic"] = camera.orthographic, ["depth"] = camera.depth, ["cullingMask"] = camera.cullingMask
                    });
                case "unity://project/layers":
                    return Items(Enumerable.Range(0, 32).ToArray(), index => new Map {
                        ["index"] = index, ["name"] = LayerMask.LayerToName(index)
                    });
                case "unity://project/tags":
                    return Items(UnityEditorInternal.InternalEditorUtility.tags, tag => tag);
            }
            if (IsObject(uri, out var token, out var id, out var components))
                return DescribeObject(token, id, components);
            if (IsAsset(uri))
            {
                var guid = uri.Substring(AssetPrefix.Length);
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || !(path.StartsWith("Assets/", StringComparison.Ordinal) ||
                    path.StartsWith("Packages/", StringComparison.Ordinal))) throw new ArgumentException("Unknown project asset GUID.");
                return new Map {
                    ["guid"] = guid, ["path"] = path, ["mainType"] = AssetDatabase.GetMainAssetTypeAtPath(path)?.FullName,
                    ["importer"] = AssetImporter.GetAtPath(path)?.GetType().FullName
                };
            }
            throw new ArgumentException("Unknown Editor resource URI.");
        }

        internal static Map Read(string uri)
        {
            var json = MiniJSON.Serialize(Data(uri));
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 256 * 1024) throw new InvalidOperationException("Editor resource is too large.");
            return new Map { ["uri"] = uri, ["mimeType"] = "application/json", ["text"] = json };
        }
    }
}
#endif
