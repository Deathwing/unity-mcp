#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class ReferenceInspection
    {
        [MCPTool("inspect_references", Description = "Find serialized fields referencing an asset.", Details = "Trace nested fields and arrays on assets, prefab variants and scene components. Check complete and unresolvedOwners. Excludes runtime string lookups.", ReadOnly = true, Tags = new[] { "assets/references" })]
        [MCPParam("path", Required = true, Description = "Imported asset path.")]
        [MCPParam("fileId", Description = "Subasset local ID (decimal string).")]
        [MCPParam("owners", Type = "array", ItemType = "string", Description = "Inspect 1–64 paths instead of scope.")]
        [MCPParam("scope", Description = "Recursive folder (default Assets).")]
        [MCPParam("openClosedScenes", Type = "boolean", Description = "Temporarily open closed scenes in Edit mode. Runs callbacks. Default false.")]
        [MCPParam("maxCandidates", Type = "number", Description = "Discovery budget (1–10000, default 1000).")]
        [MCPParam("maxResults", Type = "number", Description = "Maximum property edges (1–500, default 100).")]
        [MCPParam("maxProperties", Type = "number", Description = "Maximum serialized properties visited across owners (1–1000000, default 50000).")]
        [MCPParam("timeoutMs", Type = "number", Description = "Total elapsed budget, checked between native calls (1–30000, default 3000).")]
        internal static object Inspect(Dictionary<string, object> args) => Run(args);

        private sealed class Scan
        {
            internal string Target, FileId, Stop;
            internal int MaxProperties, MaxResults, Timeout, Properties;
            internal bool OpenScenes;
            internal readonly Stopwatch Timer = Stopwatch.StartNew();
            internal readonly List<Dictionary<string, object>> Edges = new List<Dictionary<string, object>>();
            internal readonly List<Dictionary<string, object>> Gaps = new List<Dictionary<string, object>>();

            internal bool CanContinue()
            {
                if (Stop == null && McpCancellation.IsCancellationRequested) Stop = "cancelled";
                if (Stop == null && Timer.ElapsedMilliseconds >= Timeout) Stop = "timeoutMs";
                return Stop == null;
            }

            internal void Gap(string path, string reason)
            {
                if (!Gaps.Any(g => Equals(g["ownerPath"], path) && Equals(g["reason"], reason)))
                    Gaps.Add(new Dictionary<string, object> { { "ownerPath", path }, { "reason", reason } });
            }

            internal void InspectObject(string path, Object owner)
            {
                if (owner == null) { Gap(path, "missingObjectOrScript"); return; }
                using (var serialized = new SerializedObject(owner))
                using (var property = serialized.GetIterator())
                {
                    var managedAncestors = new Stack<(int depth, long id)>();
                    bool enter = true;
                    while (CanContinue() && property.Next(enter))
                    {
                        if (Properties >= MaxProperties) { Stop = "maxProperties"; return; }
                        Properties++;
                        // Descend into structs, arrays and managed references. References to other
                        // Unity objects belong to those owners and must not be followed inline.
                        while (managedAncestors.Count > 0 && managedAncestors.Peek().depth >= property.depth) managedAncestors.Pop();
                        enter = property.propertyType == SerializedPropertyType.Generic;
                        if (property.propertyType == SerializedPropertyType.ManagedReference)
                        {
                            long managedId = property.managedReferenceId;
                            enter = !managedAncestors.Any(ancestor => ancestor.id == managedId);
                            if (enter) managedAncestors.Push((property.depth, managedId));
                        }
                        if (property.propertyType != SerializedPropertyType.ObjectReference) continue;
                        var target = property.objectReferenceValue;
                        if (target == null || AssetDatabase.GetAssetPath(target) != Target) continue;
                        var targetIdentity = ObjectRefResolver.Describe(target);
                        if (FileId != null && (!targetIdentity.TryGetValue("fileId", out var local) || !Equals(local, FileId))) continue;
                        if (Edges.Count >= MaxResults) { Stop = "maxResults"; return; }
                        var identity = ObjectRefResolver.Describe(owner);
                        var edge = new Dictionary<string, object> {
                            { "ownerPath", path }, { "owner", identity }, { "objectType", owner.GetType().FullName },
                            { "propertyPath", property.propertyPath }, { "targetPath", Target }, { "target", targetIdentity }
                        };
                        if (identity.TryGetValue("hierarchyPath", out var hierarchy)) edge["hierarchyPath"] = hierarchy;
                        if (identity.TryGetValue("globalId", out var id)) edge["globalObjectId"] = id;
                        var source = owner is GameObject || owner is Component ? PrefabUtility.GetCorrespondingObjectFromSource(owner) : null;
                        if (source != null)
                        {
                            edge["prefabSourcePath"] = AssetDatabase.GetAssetPath(source);
                            edge["prefabOverride"] = property.prefabOverride;
                        }
                        Edges.Add(edge);
                    }
                }
            }

            internal void Hierarchy(string path, GameObject root)
            {
                var pending = new Stack<Transform>();
                pending.Push(root.transform);
                while (pending.Count > 0 && CanContinue())
                {
                    var current = pending.Pop();
                    InspectObject(path, current.gameObject);
                    foreach (var component in current.GetComponents<Component>())
                    {
                        if (!CanContinue()) return;
                        InspectObject(path, component);
                    }
                    for (int i = current.childCount - 1; i >= 0; i--) pending.Push(current.GetChild(i));
                }
            }

            internal void SceneOwner(string path)
            {
                var scene = SceneManager.GetSceneByPath(path);
                bool open = !scene.isLoaded;
                if (open && (!OpenScenes || EditorApplication.isPlayingOrWillChangePlaymode || scene.IsValid()))
                {
                    Gap(path, "sceneNotLoaded");
                    return;
                }
                if (open)
                {
                    for (int i = 0; i < SceneManager.sceneCount; i++)
                    {
                        var loaded = SceneManager.GetSceneAt(i);
                        if (loaded.isLoaded && string.IsNullOrEmpty(loaded.path))
                        {
                            Gap(path, "untitledSceneLoaded");
                            return;
                        }
                    }
                }
                var previous = SceneManager.GetActiveScene();
                if (open) scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                try
                {
                    if (scene.isDirty) Gap(path, "inspectedUnsavedScene");
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        if (!CanContinue()) return;
                        Hierarchy(path, root);
                    }
                }
                finally
                {
                    if (open)
                    {
                        try { EditorSceneManager.CloseScene(scene, true); }
                        finally { if (previous.IsValid() && previous.isLoaded && previous != SceneManager.GetActiveScene()) SceneManager.SetActiveScene(previous); }
                    }
                }
            }

            internal void Owner(string path)
            {
                if (AssetLoadSafety.IsScenePath(path)) { SceneOwner(path); return; }
                var main = AssetDatabase.LoadMainAssetAtPath(path);
                if (main == null) { Gap(path, "assetUnavailable"); return; }
                if (main is GameObject root) Hierarchy(path, root);
                foreach (var obj in AssetLoadSafety.LoadAllAssetsOrMain(path))
                {
                    if (!CanContinue()) return;
                    if (main is GameObject && (obj is GameObject || obj is Component)) continue;
                    InspectObject(path, obj);
                }
            }
        }

        private static bool Limit(Dictionary<string, object> args, string key, int fallback, int maximum, out int limit) =>
            int.TryParse(ToolRegistry.GetString(args, key, fallback.ToString()), out limit) && limit >= 1 && limit <= maximum;

        private static async Task<object> Run(Dictionary<string, object> args)
        {
            string path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrWhiteSpace(path)) return ToolError.InvalidArgs("path is required.");
            string guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(guid)) return ToolError.NotFound($"Imported target '{path}'");
            path = AssetDatabase.GUIDToAssetPath(guid);
            if (AssetDatabase.IsValidFolder(path)) return ToolError.InvalidArgs("path must identify an asset file.");
            var scan = new Scan { Target = path, OpenScenes = ToolRegistry.GetBool(args, "openClosedScenes", false) };
            if (args.TryGetValue("fileId", out var rawId))
            {
                if (!(rawId is string id) || !long.TryParse(id, out long number)) return ToolError.InvalidArgs("fileId must be a decimal string.");
                scan.FileId = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            if (!Limit(args, "maxProperties", 50000, 1000000, out scan.MaxProperties) ||
                !Limit(args, "maxResults", 100, 500, out scan.MaxResults) ||
                !Limit(args, "timeoutMs", 3000, 30000, out scan.Timeout) ||
                !Limit(args, "maxCandidates", 1000, 10000, out _))
                return ToolError.InvalidArgs("Expected maxProperties 1–1000000, maxResults 1–500, timeoutMs 1–30000 and maxCandidates 1–10000.");

            var graph = EditorTools.ArtifactSample.Read();
            var owners = new SortedSet<string>(StringComparer.Ordinal);
            string discoveryStop = null;
            var explicitOwners = args.TryGetValue("owners", out var raw);
            if (explicitOwners)
            {
                if (!(raw is IList names) || names.Count < 1 || names.Count > 64) return ToolError.InvalidArgs("owners must contain 1–64 asset paths.");
                foreach (var value in names)
                {
                    if (!(value is string owner) || string.IsNullOrWhiteSpace(owner)) return ToolError.InvalidArgs("Each owner must be an asset path.");
                    string ownerGuid = AssetDatabase.AssetPathToGUID(owner, AssetPathToGUIDOptions.OnlyExistingAssets);
                    if (string.IsNullOrEmpty(ownerGuid)) { scan.Gap(owner, "unimportedOwner"); continue; }
                    string canonical = AssetDatabase.GUIDToAssetPath(ownerGuid);
                    if (AssetDatabase.IsValidFolder(canonical)) return ToolError.InvalidArgs("An owner must identify a file.");
                    owners.Add(canonical);
                }
            }
            else
            {
                var query = new Dictionary<string, object>(args) { ["maxResults"] = 64 };
                var found = (Dictionary<string, object>)await AssetTools.FindAssetReferencesAsync(query, true);
                if (found.ContainsKey("error")) return found;
                owners.UnionWith((List<string>)found["referrers"]);
                discoveryStop = (string)found["stopReason"];
                if (discoveryStop == "maxResults") discoveryStop = "maxOwners";
                // The import index sees the saved scene. Newly assigned references
                // in the open scene can be absent even from transitive dependencies.
                string folder = ((string)found["scope"]).TrimEnd('/') + "/";
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded || !scene.isDirty || string.IsNullOrEmpty(scene.path) ||
                        !scene.path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || scene.path == path ||
                        owners.Contains(scene.path)) continue;
                    if (owners.Count < 64) owners.Add(scene.path);
                    else { scan.Gap(scene.path, "dirtySceneOutsideOwnerBudget"); discoveryStop = discoveryStop ?? "maxOwners"; }
                }
            }
            int visited = 0;
            long lastYield = scan.Timer.ElapsedMilliseconds;
            foreach (var owner in owners)
            {
                if (!scan.CanContinue()) break;
                int before = scan.Edges.Count, gaps = scan.Gaps.Count;
                try
                {
                    scan.Owner(owner);
                    if (scan.CanContinue() && scan.Edges.Count == before && scan.Gaps.Count == gaps &&
                        (!explicitOwners || AssetDatabase.GetDependencies(owner, true).Contains(path)))
                        scan.Gap(owner, "dependencyWithoutMatchingProperty");
                }
                catch (Exception ex) { scan.Gap(owner, "inspectionFailed: " + ex.Message); }
                if (!scan.CanContinue()) break;
                visited++;
                if (scan.Timer.ElapsedMilliseconds - lastYield >= 12)
                {
                    McpProgress.Report("Inspecting serialized references", owner, visited, owners.Count);
                    await Task.Yield();
                    lastYield = scan.Timer.ElapsedMilliseconds;
                }
            }
            scan.CanContinue();
            string stop = scan.Stop ?? discoveryStop;
            if (stop == null && !EditorTools.ArtifactSample.Read().QuietSince(graph)) stop = "assetGraphChanged";
            return new Dictionary<string, object> {
                { "path", path }, { "fileId", scan.FileId }, { "scope", explicitOwners ? null : ToolRegistry.GetString(args, "scope", "Assets") },
                { "edges", scan.Edges }, { "unresolvedOwners", scan.Gaps }, { "ownersFound", owners.Count },
                { "remainingOwners", owners.Skip(visited).ToArray() },
                { "ownersInspected", visited }, { "propertiesVisited", scan.Properties }, { "elapsedMs", scan.Timer.ElapsedMilliseconds },
                { "complete", stop == null && scan.Gaps.Count == 0 }, { "stopReason", stop ?? (scan.Gaps.Count > 0 ? "unresolvedOwners" : null) }
            };
        }
    }
}
#endif
