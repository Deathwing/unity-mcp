// UnityMCP — Resource registry for MCP Resources protocol.
// Exposes project info, scene hierarchy, and console logs as resources.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    public static class ResourceRegistry
    {
        /// <summary>On the Editor main thread, invalidate one published custom URI.
        /// Returns false for an unknown or disabled URI. No provider runs here.</summary>
        public static bool NotifyChanged(string uri) => ResourceVersions.Notify(uri);

        public static object ListResources()
        {
            var resources = new List<object>
            {
                new Dictionary<string, object>
                {
                    { "uri", "unity://project/info" },
                    { "name", "Project Info" },
                    { "description", "Unity project settings, platform, and version info" },
                    { "mimeType", "application/json" }
                },
                new Dictionary<string, object>
                {
                    { "uri", "unity://scene/hierarchy" },
                    { "name", "Scene Hierarchy" },
                    { "description", "Current scene's GameObject hierarchy tree" },
                    { "mimeType", "application/json" }
                },
                new Dictionary<string, object>
                {
                    { "uri", "unity://console/logs" },
                    { "name", "Console Logs" },
                    { "description", "Recent Unity console log entries" },
                    { "mimeType", "application/json" }
                },
                new Dictionary<string, object>
                {
                    { "uri", "unity://build/settings" },
                    { "name", "Build Settings" },
                    { "description", "Build target, scenes in build, scripting backend" },
                    { "mimeType", "application/json" }
                }
            };

            var templates = new List<object>();
            EditorResources.AppendTo(resources, templates);
            ProjectResources.Current?.AppendTo(resources, templates);
            return new Dictionary<string, object> { { "resources", resources }, { "resourceTemplates", templates } };
        }

        public static object ReadResource(string uri)
        {
            if (string.IsNullOrEmpty(uri)) throw new ArgumentException("Missing resource URI.");
            if (uri.StartsWith(ProjectResources.Prefix, StringComparison.Ordinal))
            {
                var registry = ProjectResources.Current ?? throw new InvalidOperationException("Project resources are disabled.");
                return registry.Read(uri);
            }
            var queryIndex = uri.IndexOf('?');
            var baseUri = queryIndex >= 0 ? uri.Substring(0, queryIndex) : uri;
            switch (baseUri)
            {
                case "unity://project/info":
                    return ReadProjectInfo();
                case "unity://scene/hierarchy":
                    return ReadSceneHierarchy(uri, queryIndex >= 0 ? uri.Substring(queryIndex + 1) : null);
                case "unity://console/logs":
                    return ReadConsoleLogs();
                case "unity://build/settings":
                    return ReadBuildSettings();
                default:
                    return EditorResources.Read(uri);
            }
        }

        private static object ReadProjectInfo()
        {
            return new Dictionary<string, object>
            {
                { "uri", "unity://project/info" },
                { "mimeType", "application/json" },
                { "text", MiniJSON.Serialize(new Dictionary<string, object>
                    {
                        { "productName", Application.productName },
                        { "companyName", Application.companyName },
                        { "version", Application.version },
                        { "unityVersion", Application.unityVersion },
                        { "platform", Application.platform.ToString() },
                        { "buildTarget", EditorUserBuildSettings.activeBuildTarget.ToString() },
                        { "scriptingBackend", PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup)).ToString() },
                        { "dataPath", Application.dataPath },
                        { "isPlaying", EditorApplication.isPlaying }
                    })
                }
            };
        }

        private static object ReadSceneHierarchy(string requestedUri, string query)
        {
            var scene = SceneManager.GetActiveScene();
            var roots = scene.GetRootGameObjects();
            var parameterized = query != null;
            var parameters = ParseQuery(query);
            var page = Math.Max(1, GetQueryInt(parameters, "page", 1));
            var pageSize = Math.Max(1, Math.Min(50, GetQueryInt(parameters, "pageSize", 20)));
            var maxDepth = Math.Max(0, Math.Min(10, GetQueryInt(parameters, "maxDepth", 3)));
            var pageCount = (roots.Length + pageSize - 1) / pageSize;
            var pageOffset = (long)(page - 1) * pageSize;
            var selectedRoots = !parameterized
                ? roots.AsEnumerable()
                : pageOffset >= roots.Length
                    ? Enumerable.Empty<GameObject>()
                    : roots.Skip((int)pageOffset).Take(pageSize);
            var hierarchy = new List<object>();

            foreach (var root in selectedRoots)
                hierarchy.Add(BuildHierarchyNode(root.transform, 0, maxDepth));

            var payload = new Dictionary<string, object>
            {
                { "sceneName", scene.name },
                { "scenePath", scene.path },
                { "rootCount", roots.Length },
                { "hierarchy", hierarchy }
            };
            if (parameterized)
            {
                payload["page"] = page;
                payload["pageSize"] = pageSize;
                payload["pageCount"] = pageCount;
                payload["hasMore"] = page < pageCount;
                payload["maxDepth"] = maxDepth;
            }

            return new Dictionary<string, object>
            {
                { "uri", requestedUri },
                { "mimeType", "application/json" },
                { "text", MiniJSON.Serialize(payload) }
            };
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query))
                return parameters;

            foreach (var part in query.Split('&'))
            {
                if (part.Length == 0) continue;
                var equalsIndex = part.IndexOf('=');
                var key = equalsIndex >= 0 ? part.Substring(0, equalsIndex) : part;
                var value = equalsIndex >= 0 ? part.Substring(equalsIndex + 1) : "";
                parameters[Uri.UnescapeDataString(key.Replace('+', ' '))] =
                    Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            return parameters;
        }

        private static int GetQueryInt(Dictionary<string, string> parameters, string key, int defaultValue)
        {
            return parameters.TryGetValue(key, out var value) && int.TryParse(value, out var parsed)
                ? parsed
                : defaultValue;
        }

        private static Dictionary<string, object> BuildHierarchyNode(Transform t, int depth, int maxDepth)
        {
            var node = new Dictionary<string, object>
            {
                { "name", t.name },
                { "active", t.gameObject.activeSelf },
                { "childCount", t.childCount }
            };

            var components = t.GetComponents<Component>();
            var compNames = new List<object>();
            foreach (var c in components)
            {
                if (c != null) compNames.Add(c.GetType().Name);
            }
            node["components"] = compNames;

            if (depth < maxDepth && t.childCount > 0)
            {
                var children = new List<object>();
                for (int i = 0; i < t.childCount; i++)
                    children.Add(BuildHierarchyNode(t.GetChild(i), depth + 1, maxDepth));
                node["children"] = children;
            }
            else if (t.childCount > 0)
            {
                node["childrenTruncated"] = true;
            }

            return node;
        }

        private static object ReadConsoleLogs()
        {
            // Use reflection to access LogEntries (internal Unity API)
            var entries = new List<object>();
            try
            {
                var logEntriesType = typeof(Editor).Assembly.GetType("UnityEditor.LogEntries");
                if (logEntriesType != null)
                {
                    var getCount = logEntriesType.GetMethod("GetCount",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    var startGetting = logEntriesType.GetMethod("StartGettingEntries",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    var endGetting = logEntriesType.GetMethod("EndGettingEntries",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                    var getEntry = logEntriesType.GetMethod("GetEntryInternal",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);

                    if (getCount != null && startGetting != null && endGetting != null)
                    {
                        int count = (int)getCount.Invoke(null, null);
                        int start = Math.Max(0, count - 50); // last 50 entries
                        startGetting.Invoke(null, null);

                        var logEntryType = typeof(Editor).Assembly.GetType("UnityEditor.LogEntry");
                        if (logEntryType != null && getEntry != null)
                        {
                            var entry = Activator.CreateInstance(logEntryType);
                            var messageField = logEntryType.GetField("message");
                            var modeField = logEntryType.GetField("mode");

                            for (int i = start; i < count; i++)
                            {
                                getEntry.Invoke(null, new object[] { i, entry });
                                var msg = messageField?.GetValue(entry)?.ToString() ?? "";
                                var mode = modeField?.GetValue(entry);
                                entries.Add(new Dictionary<string, object>
                                {
                                    { "index", i },
                                    { "message", msg.Length > 500 ? msg.Substring(0, 500) + "..." : msg },
                                    { "mode", mode?.ToString() ?? "" }
                                });
                            }
                        }

                        endGetting.Invoke(null, null);
                    }
                }
            }
            catch (Exception ex)
            {
                entries.Add(new Dictionary<string, object>
                {
                    { "error", $"Failed to read console: {ex.Message}" }
                });
            }

            return new Dictionary<string, object>
            {
                { "uri", "unity://console/logs" },
                { "mimeType", "application/json" },
                { "text", MiniJSON.Serialize(new Dictionary<string, object>
                    {
                        { "count", entries.Count },
                        { "entries", entries }
                    })
                }
            };
        }

        private static object ReadBuildSettings()
        {
            var scenes = new List<object>();
            foreach (var scene in EditorBuildSettings.scenes)
            {
                scenes.Add(new Dictionary<string, object>
                {
                    { "path", scene.path },
                    { "enabled", scene.enabled },
                    { "guid", scene.guid.ToString() }
                });
            }

            return new Dictionary<string, object>
            {
                { "uri", "unity://build/settings" },
                { "mimeType", "application/json" },
                { "text", MiniJSON.Serialize(new Dictionary<string, object>
                    {
                        { "activeBuildTarget", EditorUserBuildSettings.activeBuildTarget.ToString() },
                        { "targetGroup", EditorUserBuildSettings.selectedBuildTargetGroup.ToString() },
                        { "scenes", scenes },
                        { "scriptingBackend", PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup)).ToString() },
                        { "il2cpp", PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup)) == ScriptingImplementation.IL2CPP }
                    })
                }
            };
        }
    }
}

#endif
