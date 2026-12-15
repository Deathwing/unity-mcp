// SceneTools — manage_scene tool implementation.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    internal static class SceneTools
    {
        [MCPTool("manage_scene", Description = "Query, load, save, or create scenes in the Unity project. load/create replace the open scene: when the active scene has UNSAVED changes they REQUIRE confirm:true (save first with action 'save' to keep them — with confirm the editor may still raise its save prompt, which manage_dialog answers). create writes a NEW scene file under the authoring root (bare paths are relative to it; missing folders are created; an existing file needs overwrite:true + confirm:true) and fails with an error if Unity does not write it. save {scenePath} = Save As: an existing file must be inside Assets/ (replacing a different scene needs confirm), a new one under the authoring root; '..' segments are refused. Scene files are not undoable via Ctrl+Z.", Destructive = true, Tags = new[] { "scenes" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "get_hierarchy", "get_open_scenes", "load", "save", "create" }, Description = "Action to perform")]
        [MCPParam("scenePath", Description = "Scene asset path (for load/save/create; create: bare paths resolve under the authoring root, '.unity' is appended)")]
        [MCPParam("overwrite", Type = "boolean", Description = "create: replace an existing scene file (also requires confirm:true).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required (true) for irreversible actions: load/create while the active scene has unsaved changes, create over an existing file, save over a different existing scene. Without it the call is refused with CONFIRM_REQUIRED and nothing changes.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview what a mutating action would do without doing it (wins over confirm).")]
        [MCPParam("rootOnly", Type = "boolean", Description = "Only return root objects in hierarchy")]
        [MCPParam("maxDepth", Type = "number", Description = "Maximum child depth for hierarchy (default 10, range 0-10)")]
        [MCPParam("page", Type = "number", Description = "1-based root-object page (default 1)")]
        [MCPParam("pageSize", Type = "number", Description = "Root objects per page (default 20, max 50)")]
        internal static object ManageScene(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "get_hierarchy":
                {
                    var rootOnly = ToolRegistry.GetBool(args, "rootOnly", false);
                    var maxDepth = rootOnly ? 0 : Math.Max(0, Math.Min(10, ToolRegistry.GetInt(args, "maxDepth", 10)));
                    var pagingRequested = args.ContainsKey("page") || args.ContainsKey("pageSize");
                    var scene = SceneManager.GetActiveScene();
                    var roots = scene.GetRootGameObjects();
                    var selectedRoots = roots.AsEnumerable();
                    var page = 1;
                    var pageSize = 20;
                    var pageCount = 0;
                    if (pagingRequested)
                    {
                        page = Math.Max(1, ToolRegistry.GetInt(args, "page", 1));
                        pageSize = Math.Max(1, Math.Min(50, ToolRegistry.GetInt(args, "pageSize", 20)));
                        pageCount = (roots.Length + pageSize - 1) / pageSize;
                        var pageOffset = (long)(page - 1) * pageSize;
                        selectedRoots = pageOffset >= roots.Length
                            ? Enumerable.Empty<GameObject>()
                            : selectedRoots.Skip((int)pageOffset).Take(pageSize);
                    }
                    var hierarchy = new List<object>();

                    foreach (var root in selectedRoots)
                        hierarchy.Add(GameObjectToDict(root, 0, maxDepth));

                    var result = new Dictionary<string, object>
                    {
                        { "scene", scene.name },
                        { "path", scene.path },
                        { "rootCount", roots.Length },
                        { "objects", hierarchy }
                    };
                    if (pagingRequested)
                    {
                        result["page"] = page;
                        result["pageSize"] = pageSize;
                        result["pageCount"] = pageCount;
                        result["hasMore"] = page < pageCount;
                    }
                    return result;
                }

                case "get_open_scenes":
                {
                    var scenes = new List<object>();
                    for (int i = 0; i < SceneManager.sceneCount; i++)
                    {
                        var s = SceneManager.GetSceneAt(i);
                        scenes.Add(new Dictionary<string, object>
                        {
                            { "name", s.name },
                            { "path", s.path },
                            { "isLoaded", s.isLoaded },
                            { "isDirty", s.isDirty },
                            { "rootCount", s.rootCount }
                        });
                    }
                    return scenes;
                }

                case "load":
                {
                    var path = ToolRegistry.GetString(args, "scenePath");
                    if (string.IsNullOrEmpty(path))
                        return new Dictionary<string, object> { { "error", "scenePath is required" } };
                    var dirty = DirtyScenes();
                    var gate = MutationGate.Check(args, action,
                        dirty.Count > 0
                            ? $"load '{path}', replacing open scene(s) with UNSAVED changes: {string.Join(", ", dirty)}"
                            : $"load '{path}', replacing the open scene(s)",
                        requiresConfirm: dirty.Count > 0,
                        preview: () => new Dictionary<string, object> { { "scenePath", path }, { "exists", AssetDatabase.LoadAssetAtPath<SceneAsset>(path) != null }, { "dirtyScenes", dirty.Cast<object>().ToList() } });
                    if (gate != null)
                    {
                        if (dirty.Count > 0 && !MutationGate.IsDryRun(args))
                            gate["suggestion"] = "Keep the changes: manage_scene {action:'save'} first, then load. Discard them: pass confirm:true (the editor may still show its save prompt — answer it with unity_manage_dialog, or set_policy saveChanges:'discard').";
                        return gate;
                    }
                    EditorSceneManager.OpenScene(path);
                    return new Dictionary<string, object> { { "loaded", path } };
                }

                case "save":
                    return SaveScenes(args, action);

                case "create":
                    return CreateScene(args, action);

                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        /// <summary>
        /// create: a new scene file under the authoring root (missing folders are
        /// created; an existing file needs overwrite:true + confirm:true), opened as
        /// the only scene. Everything is validated before the open scene is replaced,
        /// and SaveScene's result is checked: when Unity does not write the file the
        /// previous scene is reopened (when it had a file) and an error is returned
        /// instead of claiming success.
        /// </summary>
        internal static object CreateScene(Dictionary<string, object> args, string action)
        {
            var raw = ToolRegistry.GetString(args, "scenePath");
            if (string.IsNullOrWhiteSpace(raw))
                return ToolError.InvalidArgs("scenePath is required (e.g. 'Scenes/Level1.unity' under the authoring root).");
            if (!AuthoringAssets.TryResolveNewAssetPath(raw, ".unity", "scenePath", out var path, out var pathError)) return pathError;
            var exists = AuthoringAssets.Exists(path);
            var overwrite = ToolRegistry.GetBool(args, "overwrite");
            if (exists && !overwrite) return AuthoringAssets.ExistsError(path, "scenePath", "the file is replaced by the new empty scene");
            if (exists && AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null)
                return ToolError.InvalidArgs($"'{path}' exists and is not a scene asset; refusing to replace it.");

            var dirty = DirtyScenes();
            var parts = new List<string> { $"create '{path}' as the new open scene (writes the file; not undoable via Ctrl+Z)" };
            if (exists) parts.Add("REPLACING the existing scene file");
            if (dirty.Count > 0) parts.Add($"discarding UNSAVED changes in: {string.Join(", ", dirty)}");
            var gate = MutationGate.Check(args, action, string.Join("; ", parts),
                requiresConfirm: dirty.Count > 0 || exists,
                preview: () => new Dictionary<string, object> { { "scenePath", path }, { "alreadyExists", exists }, { "dirtyScenes", dirty.Cast<object>().ToList() } });
            if (gate != null)
            {
                if (dirty.Count > 0 && !MutationGate.IsDryRun(args))
                    gate["suggestion"] = "Keep the changes: manage_scene {action:'save'} first, then create. Discard them: pass confirm:true.";
                return gate;
            }

            if (!AuthoringAssets.EnsureParentFolders(path, out var folderError))
                return ToolError.Make(ToolErrorCodes.ToolError, $"Could not create the folder for '{path}': {folderError}", null, false);
            if (!ProjectPathResolver.TryResolveProjectPath(path, false, out var fullPath, out var fullError))
                return ToolError.Make(ToolErrorCodes.PathOutsideRoot, fullError);

            var previous = SceneManager.GetActiveScene().path;
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var saved = EditorSceneManager.SaveScene(scene, path);
            if (!saved || !File.Exists(fullPath))
            {
                string restored = null;
                if (!string.IsNullOrEmpty(previous) && File.Exists(previous) && !string.Equals(previous, path, StringComparison.OrdinalIgnoreCase))
                {
                    try { EditorSceneManager.OpenScene(previous, OpenSceneMode.Single); restored = previous; } catch { }
                }
                var extra = new Dictionary<string, object> { { "scenePath", path }, { "written", false } };
                if (restored != null) extra["reopened"] = restored;
                return ToolError.Make(ToolErrorCodes.ToolError, $"Unity did not write the new scene to '{path}'.",
                    "Check that the path is writable (read_console shows Unity's reason)." + (restored == null ? " The open scene is now an unsaved untitled scene." : ""), false, extra);
            }
            return new Dictionary<string, object>
            {
                { "created", path },
                { "scene", scene.name },
                { "overwritten", exists },
                { "object", ObjectRefResolver.Describe(AssetDatabase.LoadAssetAtPath<SceneAsset>(path)) }
            };
        }

        /// <summary>
        /// save: with scenePath, "Save As" for the active scene (an existing
        /// different scene file needs confirm). Without it, every loaded scene
        /// that has a path is saved; untitled scenes cannot be saved without a
        /// path, so they are reported instead of claiming success (the old
        /// SaveOpenScenes call returned saved:true even when nothing was written).
        /// The target is confined like every write: no '..' segments, an existing
        /// file inside Assets/ (or an embedded package), a new one under the
        /// authoring root.
        /// </summary>
        internal static object SaveScenes(Dictionary<string, object> args, string action)
        {
            var path = ToolRegistry.GetString(args, "scenePath");
            if (!string.IsNullOrEmpty(path))
            {
                path = path.Trim().Replace('\\', '/');
                if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) path += ".unity";
                if (!ProjectPathResolver.TryResolveWriteTarget(path, out var fullPath, out var projectPath, out var fileExists, out var pathError))
                    return ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"scenePath: {pathError}", "Pass e.g. 'Assets/Scenes/Level1.unity' (new files go under the authoring root: manage_editor get_authoring_root).", false);
                path = projectPath;
                var active = SceneManager.GetActiveScene();
                var exists = fileExists;
                if (exists && AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null && !string.Equals(active.path, path, StringComparison.OrdinalIgnoreCase))
                    return ToolError.InvalidArgs($"'{path}' exists and is not a scene asset; refusing to replace it.");
                var replacing = exists && !string.Equals(active.path, path, StringComparison.OrdinalIgnoreCase);
                var gate = MutationGate.Check(args, action,
                    replacing ? $"save the active scene '{active.name}' over the existing scene file '{path}'" : $"save the active scene '{active.name}' to '{path}'",
                    requiresConfirm: replacing,
                    preview: () => new Dictionary<string, object> { { "scene", active.name }, { "scenePath", path }, { "replacesExisting", replacing } });
                if (gate != null) return gate;
                if (!exists && path.StartsWith("Assets/", StringComparison.Ordinal) && !AuthoringAssets.EnsureParentFolders(path, out var folderError))
                    return ToolError.Make(ToolErrorCodes.ToolError, $"Could not create the folder for '{path}': {folderError}", null, false);
                if (!EditorSceneManager.SaveScene(active, path) || !File.Exists(fullPath))
                    return ToolError.Make(ToolErrorCodes.ToolError, $"Unity refused to save the active scene to '{path}'.", "Check the path and that the file is writable.", false);
                return new Dictionary<string, object> { { "saved", new List<object> { path } }, { "savedAs", path } };
            }

            var saved = new List<object>();
            var untitled = new List<object>();
            var failed = new List<object>();
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                if (string.IsNullOrEmpty(scene.path)) { untitled.Add(string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name); continue; }
                if (EditorSceneManager.SaveScene(scene)) saved.Add(scene.path);
                else failed.Add(scene.path);
            }
            if (saved.Count == 0 && untitled.Count > 0)
                return ToolError.InvalidArgs($"The open scene{(untitled.Count > 1 ? "s are" : " is")} untitled and has no file to save to.", null,
                    "Pass scenePath (e.g. 'Assets/Scenes/Main.unity') to save the active scene there.");
            var result = new Dictionary<string, object> { { "saved", saved } };
            if (untitled.Count > 0)
            {
                result["untitled"] = untitled;
                result["note"] = "Untitled scenes were not saved; pass scenePath to save the active one.";
            }
            if (failed.Count > 0) result["failed"] = failed;
            return result;
        }

        /// <summary>Names/paths of open scenes with unsaved changes.</summary>
        private static List<string> DirtyScenes()
        {
            var dirty = new List<string>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isLoaded && s.isDirty) dirty.Add(string.IsNullOrEmpty(s.path) ? (string.IsNullOrEmpty(s.name) ? "Untitled" : s.name) : s.path);
            }
            return dirty;
        }

        private static Dictionary<string, object> GameObjectToDict(GameObject go, int depth, int maxDepth)
        {
            var dict = new Dictionary<string, object>
            {
                { "name", go.name },
                { "instanceId", ToolRegistry.GetObjectId(go) },
                { "active", go.activeSelf },
                { "tag", go.tag },
                { "layer", LayerMask.LayerToName(go.layer) },
                { "components", go.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name).ToList() }
            };

            if (depth < maxDepth)
            {
                var children = new List<object>();
                for (int i = 0; i < go.transform.childCount; i++)
                    children.Add(GameObjectToDict(go.transform.GetChild(i).gameObject, depth + 1, maxDepth));
                if (children.Count > 0)
                    dict["children"] = children;
            }
            else if (go.transform.childCount > 0)
            {
                dict["childCount"] = go.transform.childCount;
                dict["childrenTruncated"] = true;
            }

            return dict;
        }
    }
}

#endif
