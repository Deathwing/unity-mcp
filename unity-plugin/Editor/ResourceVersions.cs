#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class ResourceVersions
    {
        // A new domain always invalidates old snapshots. Account for eviction
        // separately so a notification cannot go unnoticed by a slow client.
        static readonly string Generation = Guid.NewGuid().ToString("N");
        static readonly Dictionary<string, long> Changes = new Dictionary<string, long>(StringComparer.Ordinal);
        static long sequence, baseline, scene, project, selection;

        static ResourceVersions()
        {
            EditorApplication.hierarchyChanged += () => scene++;
            EditorApplication.projectChanged += () => project++;
            Selection.selectionChanged += () => selection++;
            EditorApplication.playModeStateChanged += _ => scene++;
            Undo.undoRedoPerformed += () => { scene++; project++; };
            ObjectChangeEvents.changesPublished += OnObjectsChanged;
        }

        static void OnObjectsChanged(ref ObjectChangeEventStream events)
        {
            if (events.length > 0) scene++;
        }

        internal static bool Notify(string uri)
        {
            if (ProjectResources.Current?.Contains(uri) != true) return false;
            if (Changes.Count >= 512 && !Changes.ContainsKey(uri))
            {
                baseline = ++sequence;
                Changes.Clear();
            }
            Changes[uri] = ++sequence;
            return true;
        }

        static string Stamp(string uri)
        {
            if (string.IsNullOrEmpty(uri) || uri.Length > 512) return null;
            if (uri.StartsWith(ProjectResources.Prefix, StringComparison.Ordinal))
            {
                if (ProjectResources.Current?.Contains(uri) != true) return null;
                return (Changes.TryGetValue(uri, out var change) ? change : baseline).ToString();
            }
            switch (uri)
            {
                case "unity://editor/selection": return selection.ToString();
                case "unity://scene/hierarchy":
                case "unity://scene/cameras":
                case "unity://editor/prefab-stage": return scene.ToString();
                case "unity://project/tags":
                case "unity://project/layers":
                case "unity://project/info":
                case "unity://build/settings": return project.ToString();
                case "unity://editor/state":
                case "unity://editor/active-tool":
                case "unity://editor/windows":
                    return Hash128.Compute((string)EditorResources.Read(uri)["text"]).ToString();
            }
            if (EditorResources.IsObject(uri, out _, out _, out _)) return scene.ToString();
            if (ComponentResources.Matches(uri) && !EditorResources.ComponentBlocked) return scene.ToString();
            if (TestInventoryResources.Matches(uri) && !ToolDenylist.IsDisabled("run_tests")) return TestInventoryResources.Version(uri);
            if (EditorResources.IsAsset(uri)) return project.ToString();
            if (PrefabResources.Matches(uri) && !ToolDenylist.IsDisabled("manage_prefab")) return project.ToString();
            if ((uri == "unity://pipeline/renderer-features" || uri == "unity://scene/volumes") &&
                !ToolDenylist.IsDisabled("manage_rendering")) return project + "." + scene;
            return null;
        }

        internal static Map Read(List<object> uris)
        {
            if (uris == null || uris.Count == 0 || uris.Count > 32)
                throw new ArgumentException("Expected 1 to 32 concrete resource URIs.");
            var versions = uris.Select(raw => {
                var stamp = Stamp(raw as string);
                return stamp == null ? null : Generation + "-" + stamp;
            }).ToArray();
            return new Map { ["versions"] = versions };
        }
    }
}
#endif
