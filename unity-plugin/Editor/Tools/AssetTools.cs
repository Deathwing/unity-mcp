// AssetTools — manage_asset, find_in_file, find_project_assets.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class AssetTools
    {
        [MCPTool("manage_asset", Description = "Find, import, copy, move or delete assets. Writes stay within the authoring root and cannot be undone. Preview with dryRun. Delete needs confirm:true. Import requires an existing path and can repair script registration. Set recursive:true for subfolders.",
            Details = "Import, move, copy, delete, or search for assets in the project. Mutations (move/copy/delete/import) are AssetDatabase operations — not undoable via Ctrl+Z; delete REQUIRES confirm:true; every mutation supports dryRun:true. Paths are confined to the authoring root (manage_editor get_authoring_root). import needs an existing file or folder (else OBJECT_NOT_FOUND with didYouMean) and returns the guid/mainType Unity registered; a folder is reimported non-recursively unless recursive:true. Importing a .cs adds script {guid, assembly, asmdef, inCompilation}; a script Unity imports but leaves out of its compile list is re-registered at once (moved to a temporary name and back, GUID kept; script.repair).", Destructive = true, Tags = new[] { "assets" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "find", "get_info", "get_dependencies", "move", "copy", "delete", "import" }, Description = "Action to perform")]
        [MCPParam("path", Description = "Asset path")]
        [MCPParam("query", Description = "Search query for find action")]
        [MCPParam("destination", Description = "Destination path for move/copy")]
        [MCPParam("type", Description = "Asset type filter for find")]
        [MCPParam("confirm", Type = "boolean", Description = "Required (true) for irreversible actions: delete. Without it the call is refused with CONFIRM_REQUIRED and nothing changes.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview what a mutating action would do without doing it (wins over confirm).")]
        [MCPParam("recursive", Type = "boolean", Description = "import, folder path: also reimport everything under it (default false: the folder asset only).")]
        [MCPParam("repairOmitted", Type = "boolean", Description = "import of a .cs (default true): when Unity imports the script but leaves it out of its compile list (no later import or compile adds it), move it to a temporary name and back to re-register it (GUID and content kept), reported as script.repair (leftAt = the move back failed and the script is at that temporary name). false: only report it.")]
        internal static object ManageAsset(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "find":
                    {
                        var query = ToolRegistry.GetString(args, "query");
                        var type = ToolRegistry.GetString(args, "type");
                        var searchFilter = string.IsNullOrEmpty(type) ? query : $"{query} t:{type}";

                        var guids = AssetDatabase.FindAssets(searchFilter);
                        var results = guids
                            .Take(50)
                            .Select(g =>
                            {
                                var p = AssetDatabase.GUIDToAssetPath(g);
                                return new Dictionary<string, object>
                                {
                                { "path", p },
                                { "guid", g },
                                { "type", AssetDatabase.GetMainAssetTypeAtPath(p)?.Name ?? "Unknown" }
                                };
                            })
                            .ToList();

                        return new Dictionary<string, object> { { "results", results }, { "count", results.Count } };
                    }

                case "get_info":
                    {
                        var path = ToolRegistry.GetString(args, "path");
                        if (string.IsNullOrEmpty(path))
                            return new Dictionary<string, object> { { "error", "path is required" } };

                        var asset = AssetDatabase.LoadMainAssetAtPath(path);
                        var currentGuid = RegisteredGuid(path);
                        if (asset == null)
                        {
                            var missing = ToolError.NotFound($"Asset '{path}'");
                            missing["existsInAssetDatabase"] = currentGuid.Length > 0;
                            missing["guid"] = currentGuid;
                            var recentGuid = AssetDatabase.AssetPathToGUID(path);
                            if (currentGuid.Length == 0 && !string.IsNullOrEmpty(recentGuid))
                                missing["recentlyDeletedGuid"] = recentGuid;
                            return missing;
                        }

                        return new Dictionary<string, object>
                    {
                        { "path", path },
                        { "type", asset.GetType().FullName },
                        { "name", asset.name },
                        { "guid", currentGuid },
                        { "existsInAssetDatabase", currentGuid.Length > 0 }
                    };
                    }

                case "get_dependencies":
                    {
                        var path = ToolRegistry.GetString(args, "path");
                        if (string.IsNullOrEmpty(path))
                            return new Dictionary<string, object> { { "error", "path is required" } };

                        var deps = AssetDatabase.GetDependencies(path, true).Where(d => d != path).ToList();
                        return new Dictionary<string, object> { { "dependencies", deps }, { "count", deps.Count } };
                    }

                case "move":
                    {
                        if (!ResolveAuthoringAssetPath(args, "path", out var path, out var pathErr)) return pathErr;
                        if (!ResolveAuthoringAssetPath(args, "destination", out var dest, out var destErr)) return destErr;
                        var gate = MutationGate.Check(args, action, $"move '{path}' to '{dest}' (not undoable via Ctrl+Z)", requiresConfirm: false,
                            preview: () => new Dictionary<string, object> { { "path", path }, { "destination", dest }, { "exists", AssetDatabase.LoadMainAssetAtPath(path) != null }, { "validation", AssetDatabase.ValidateMoveAsset(path, dest) } });
                        if (gate != null) return gate;
                        var result = AssetDatabase.MoveAsset(path, dest);
                        return string.IsNullOrEmpty(result)
                            ? new Dictionary<string, object> { { "moved", dest }, { "from", path } }
                            : ToolError.Make(ToolErrorCodes.ToolError, result);
                    }

                case "copy":
                    {
                        if (!ResolveAuthoringAssetPath(args, "path", out var path, out var pathErr)) return pathErr;
                        if (!ResolveAuthoringAssetPath(args, "destination", out var dest, out var destErr)) return destErr;
                        var gate = MutationGate.Check(args, action, $"copy '{path}' to '{dest}' (not undoable via Ctrl+Z)", requiresConfirm: false,
                            preview: () => new Dictionary<string, object> { { "path", path }, { "destination", dest }, { "destinationExists", AssetDatabase.LoadMainAssetAtPath(dest) != null } });
                        if (gate != null) return gate;
                        var success = AssetDatabase.CopyAsset(path, dest);
                        return success
                            ? new Dictionary<string, object> { { "copied", true }, { "destination", dest } }
                            : ToolError.Make(ToolErrorCodes.ToolError, $"Unity did not copy '{path}' to '{dest}'.", "The source may not exist, the destination may already exist, or its folder is missing — read_console has Unity's reason; dryRun:true shows destinationExists.", false);
                    }

                case "delete":
                    {
                        if (!ResolveAuthoringAssetPath(args, "path", out var path, out var pathErr)) return pathErr;
                        var gate = MutationGate.Check(args, action, $"permanently delete asset '{path}' (and its .meta; not undoable via Ctrl+Z)", requiresConfirm: true,
                            preview: () => new Dictionary<string, object>
                            {
                                { "path", path },
                                { "exists", AssetDatabase.LoadMainAssetAtPath(path) != null },
                                { "isFolder", AssetDatabase.IsValidFolder(path) },
                                { "dependencies", AssetDatabase.GetDependencies(path, false).Where(d => d != path).Take(20).Cast<object>().ToList() },
                                { "referrerSearch", "Use find_asset_references with this path to check incoming direct imported references." }
                            });
                        if (gate != null) return gate;
                        var success = AssetDatabase.DeleteAsset(path);
                        return success
                            ? new Dictionary<string, object> { { "deleted", true }, { "path", path } }
                            : ToolError.Make(ToolErrorCodes.ToolError, $"Unity did not delete '{path}'.", "It may not exist (dryRun:true shows exists) — read_console has Unity's reason.", false);
                    }

                case "import":
                    {
                        if (!ResolveAuthoringAssetPath(args, "path", out var path, out var full, out var pathErr)) return pathErr;
                        // ImportAsset is silent for a missing path, so check first (dryRun included).
                        var isFolder = Directory.Exists(full);
                        if (!isFolder && !File.Exists(full)) return MissingAsset(path);
                        var conflict = DetectGuidConflict(path);
                        if (conflict != null) return conflict;
                        var recursive = isFolder && ToolRegistry.GetBool(args, "recursive");
                        var gate = MutationGate.Check(args, action, $"(re)import '{path}'{(recursive ? " and everything under it" : "")}", requiresConfirm: false,
                            preview: () => new Dictionary<string, object> { { "path", path }, { "isFolder", isFolder }, { "recursive", recursive }, { "guid", RegisteredGuid(path) } });
                        if (gate != null) return gate;
                        AssetDatabase.ImportAsset(path, recursive ? ImportAssetOptions.ImportRecursive : ImportAssetOptions.Default);
                        var guid = RegisteredGuid(path);
                        if (guid.Length == 0)
                            return ToolError.Make(ToolErrorCodes.ToolError, $"'{path}' exists on disk but Unity did not register it as an asset.",
                                "Unity ignores files and folders whose name starts with '.' or ends with '~' (and names like cvs or *.tmp). Rename it if it should be an asset.", false,
                                new Dictionary<string, object> { { "path", path }, { "isFolder", isFolder } });
                        var importResult = new Dictionary<string, object>
                        {
                            { "imported", path },
                            { "guid", guid },
                            { "mainType", AssetDatabase.GetMainAssetTypeAtPath(path)?.FullName },
                            { "isFolder", isFolder },
                            { "recursive", recursive },
                            { "compiling", EditorApplication.isCompiling },
                            { "updating", EditorApplication.isUpdating }
                        };
                        // An imported script is not necessarily compiled: say which
                        // assembly it belongs to and whether the pipeline includes it.
                        if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            importResult["script"] = ImportedScript(path, ToolRegistry.GetBool(args, "repairOmitted", true));
                        return importResult;
                    }

                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        /// <summary>
        /// Compare on-disk metadata with live registrations before force-importing.
        /// </summary>
        internal static Dictionary<string, object> DetectGuidConflict(string path)
        {
            string meta = FileUtil.GetPhysicalPath(path) + ".meta";
            if (!File.Exists(meta) || new FileInfo(meta).Length > 65536) return null;
            string disk = File.ReadLines(meta).Take(32).Select(line => line.Trim())
                .Where(line => line.StartsWith("guid: ", StringComparison.Ordinal))
                .Select(line => line.Substring(6).Trim()).FirstOrDefault();
            if (!Guid.TryParseExact(disk, "N", out _)) return null;
            string registered = RegisteredGuid(path);
            string owner = AssetDatabase.GUIDToAssetPath(disk);
            if (!string.IsNullOrEmpty(owner) && !string.Equals(RegisteredGuid(owner), disk, StringComparison.OrdinalIgnoreCase))
                owner = "";
            if ((registered.Length == 0 || string.Equals(registered, disk, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(owner) || string.Equals(owner, path, StringComparison.OrdinalIgnoreCase))) return null;
            return ToolError.Make("GUID_CONFLICT", $"Metadata identity conflict for '{path}'. No import or repair was performed.",
                "Compare registeredGuid, diskGuid and diskGuidOwner, and inspect serialized references before restoring the intended metadata. Do not generate a new GUID speculatively.", false,
                new Dictionary<string, object> { { "path", path }, { "registeredGuid", registered }, { "diskGuid", disk }, { "diskGuidOwner", owner } });
        }

        internal static Dictionary<string, object> ImportedScript(string path, bool repair)
        {
            var conflict = DetectGuidConflict(path);
            if (conflict != null) return conflict;
            var repaired = repair ? AssetRefresh.RepairMissingFromPipeline(new[] { path }) : new List<Dictionary<string, object>>();
            var script = SourceFreshness.DescribeScript(path);
            if (repaired.Count > 0)
            {
                var r = repaired[0];
                script["repair"] = r;
                script["note"] = r["repaired"] is bool ok && ok
                    ? "Unity had imported the script but left it out of its compile list, which no import or compile fixes; it was re-registered by moving it to a temporary name and back (GUID and content unchanged). The compile that move started builds it."
                    : AssetRefresh.LeftAtWarning(r) is string leftAt
                        ? "Unity imported the script but left it out of its compile list, so it was moved to a temporary name to re-register it. " + leftAt
                        : "Unity imported the script but leaves it out of its compile list, and moving it to a temporary name and back did not help (see repair): rename it with manage_asset {action:'move'} (keeps the GUID).";
            }
            else if (!repair && script.TryGetValue("inCompilation", out var inc) && inc is bool b && !b && !script.ContainsKey("excludedByAsmdef")
                     && SourceFreshness.ClassifyScript(false, AssetDatabase.GetMainAssetTypeAtPath(path)) == SourceFreshness.ScriptState.Uncompiled)
                script["note"] += " repairOmitted:false: not repaired; import it again without it, or run manage_editor refresh_assets.";
            return script;
        }

        private static bool ResolveAuthoringAssetPath(Dictionary<string, object> args, string key, out string assetPath, out Dictionary<string, object> error) =>
            ResolveAuthoringAssetPath(args, key, out assetPath, out _, out error);

        /// <summary>Resolve an asset-path argument through the authoring root; returns the "Assets/…" form and the full path.</summary>
        private static bool ResolveAuthoringAssetPath(Dictionary<string, object> args, string key, out string assetPath, out string fullPath, out Dictionary<string, object> error)
        {
            assetPath = null;
            fullPath = null;
            error = null;
            var raw = ToolRegistry.GetString(args, key);
            if (string.IsNullOrEmpty(raw))
            {
                error = ToolError.InvalidArgs($"{key} is required");
                return false;
            }
            if (!ProjectPathResolver.TryResolveAuthoringPath(raw, false, out var full, out var pathError))
            {
                error = ToolError.Make(ToolErrorCodes.PathOutsideRoot, pathError, "Use a path under the authoring root, or widen it with manage_editor set_authoring_root.");
                return false;
            }
            assetPath = ProjectPathResolver.ToAssetPath(full);
            fullPath = full;
            return true;
        }

        private static string RegisteredGuid(string path) =>
            AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) ?? "";

        /// <summary>OBJECT_NOT_FOUND for a path that is not on disk, with same-named assets elsewhere as didYouMean.</summary>
        internal static Dictionary<string, object> MissingAsset(string path)
        {
            var suggestions = SameNamedAssets(path, 5);
            return ToolError.Make(ToolErrorCodes.ObjectNotFound, $"Asset '{path}' not found: no file or folder exists at that path.",
                suggestions.Count > 0 ? $"Did you mean '{suggestions[0]}'?" : "Check the path with manage_asset {action:'find'} or find_project_assets.", false,
                suggestions.Count > 0 ? new Dictionary<string, object> { { "didYouMean", suggestions.Cast<object>().ToList() } } : null);
        }

        /// <summary>Existing assets whose file name (extension included) equals the one in <paramref name="path"/>.</summary>
        internal static List<string> SameNamedAssets(string path, int max)
        {
            var name = Path.GetFileName(path ?? "");
            var stem = Path.GetFileNameWithoutExtension(name);
            if (string.IsNullOrWhiteSpace(stem)) return new List<string>();
            try
            {
                return AssetDatabase.FindAssets(stem)
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(p => !string.IsNullOrEmpty(p) && string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(max)
                    .ToList();
            }
            catch { return new List<string>(); }
        }

        [MCPTool("find_in_file", Description = "Search for text patterns in project files (like grep)", ReadOnly = true, Tags = new[] { "assets" })]
        [MCPParam("pattern", Required = true, Description = "Search pattern (supports regex)")]
        [MCPParam("filePattern", Description = "File glob pattern (e.g. '*.cs', '*.shader')")]
        [MCPParam("directory", Description = "Directory to search in (relative to Assets/)")]
        [MCPParam("maxResults", Type = "number", Description = "Maximum number of results (default: 50)")]
        internal static object FindInFile(Dictionary<string, object> args)
        {
            var pattern = ToolRegistry.GetString(args, "pattern");
            var filePattern = ToolRegistry.GetString(args, "filePattern", "*.cs");
            var directory = ToolRegistry.GetString(args, "directory", "");
            var maxResults = ToolRegistry.GetInt(args, "maxResults", 50);

            if (!ProjectPathResolver.TryResolveAssetsPath(directory, true, out var searchDir, out var pathError))
                return new Dictionary<string, object> { { "error", pathError } };
            if (!Directory.Exists(searchDir))
                return new Dictionary<string, object> { { "error", $"Directory not found: {directory}" } };

            var results = new List<object>();
            var files = ProjectPathResolver.GetFilesUnderRoot(searchDir, filePattern);

            System.Text.RegularExpressions.Regex regex = null;
            try
            {
                regex = new System.Text.RegularExpressions.Regex(pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            catch (System.ArgumentException)
            {
                // Invalid regex — fall back to simple string search
            }

            foreach (var file in files)
            {
                if (results.Count >= maxResults) break;

                string[] lines;
                try { lines = File.ReadAllLines(file); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                for (int i = 0; i < lines.Length; i++)
                {
                    if (results.Count >= maxResults) break;

                    bool match = regex != null
                        ? regex.IsMatch(lines[i])
                        : lines[i].Contains(pattern, StringComparison.OrdinalIgnoreCase);

                    if (match)
                    {
                        results.Add(new Dictionary<string, object>
                        {
                            { "file", file.Replace(Application.dataPath + "/", "")
                                         .Replace(Application.dataPath + "\\", "") },
                            { "line", i + 1 },
                            { "text", lines[i].Trim() }
                        });
                    }
                }
            }

            return new Dictionary<string, object> { { "results", results }, { "count", results.Count } };
        }

        [MCPTool("verify_asset_dependencies", Description = "After moving or editing an asset, check whether each named owner has the target in its imported dependency graph. Reports missing edges separately from unimported owners. Reads only, without refreshing or importing assets.", ReadOnly = true, Tags = new[] { "assets" })]
        [MCPParam("path", Required = true, Description = "Current path of the imported target asset.")]
        [MCPParam("owners", Required = true, Type = "array", ItemType = "string", Description = "1–64 imported asset paths expected to depend on the target, for example a shared UXML template and its owners.")]
        [MCPParam("recursive", Type = "boolean", Description = "Include transitive dependencies such as styles used through a template (default true). False checks direct edges only.")]
        internal static object VerifyAssetDependencies(Dictionary<string, object> args)
        {
            string path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrWhiteSpace(path)) return ToolError.InvalidArgs("path is required.");
            string targetGuid = RegisteredGuid(path);
            if (targetGuid.Length == 0) return ToolError.NotFound($"Imported asset '{path}'");
            path = AssetDatabase.GUIDToAssetPath(targetGuid);
            if (AssetDatabase.IsValidFolder(path)) return ToolError.InvalidArgs("path must identify a file.");
            if (!args.TryGetValue("owners", out var value) || !(value is System.Collections.IList owners)
                || owners.Count < 1 || owners.Count > 64)
                return ToolError.InvalidArgs("owners must contain 1–64 asset paths.");

            bool recursive = ToolRegistry.GetBool(args, "recursive", true);
            var matched = new List<string>();
            var missing = new List<string>();
            var unimported = new List<string>();
            foreach (var owner in owners)
            {
                McpCancellation.ThrowIfCancellationRequested();
                if (!(owner is string name) || string.IsNullOrWhiteSpace(name))
                    return ToolError.InvalidArgs("Each owner must be an asset path.");
                string guid = RegisteredGuid(name);
                if (guid.Length == 0) { unimported.Add(name); continue; }
                string canonical = AssetDatabase.GUIDToAssetPath(guid);
                if (guid == targetGuid || AssetDatabase.IsValidFolder(canonical))
                    return ToolError.InvalidArgs($"Expected an owner file distinct from the target: '{name}'.");
                if (AssetDatabase.GetDependencies(canonical, recursive).Contains(path)) matched.Add(canonical);
                else missing.Add(canonical);
            }
            return new Dictionary<string, object> {
                { "path", path }, { "recursive", recursive }, { "verified", missing.Count == 0 && unimported.Count == 0 },
                { "matchedOwners", matched }, { "missingDependency", missing }, { "unimportedOwners", unimported }
            };
        }

        [MCPTool("find_asset_references", Description = "Find imported assets in a folder that directly depend on the target asset path. Uses Unity's indexed dependency graph, including scene and prefab asset paths. References are asset-level; runtime string lookups and individual serialized properties are outside this graph. Check complete and stopReason before interpreting an empty result. Time and cancellation are checked between native AssetDatabase calls.", ReadOnly = true, Tags = new[] { "assets" })]
        [MCPParam("path", Required = true, Description = "Existing imported target asset path, e.g. Assets/Materials/Ice.mat")]
        [MCPParam("scope", Description = "Imported folder to search recursively (default Assets).")]
        [MCPParam("maxCandidates", Type = "number", Description = "Maximum indexed entries examined (1–10000, default 1000).")]
        [MCPParam("maxResults", Type = "number", Description = "Maximum referring paths returned (1–500, default 100).")]
        [MCPParam("timeoutMs", Type = "number", Description = "Elapsed time budget including candidate discovery (1–30000, default 3000).")]
        internal static object FindAssetReferences(Dictionary<string, object> args) => FindAssetReferencesAsync(args);

        internal static async Task<object> FindAssetReferencesAsync(Dictionary<string, object> args, bool recursive = false)
        {
            string path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrWhiteSpace(path)) return ToolError.InvalidArgs("path is required.");
            string guid = RegisteredGuid(path);
            if (guid.Length == 0) return ToolError.NotFound($"Imported asset '{path}'");
            path = AssetDatabase.GUIDToAssetPath(guid);
            string scope = ToolRegistry.GetString(args, "scope", "Assets");
            if (!AssetDatabase.IsValidFolder(scope)) return ToolError.InvalidArgs($"scope '{scope}' must be an imported folder.");
            if (!int.TryParse(ToolRegistry.GetString(args, "maxCandidates", "1000"), out int maxCandidates) || maxCandidates < 1 || maxCandidates > 10000 ||
                !int.TryParse(ToolRegistry.GetString(args, "maxResults", "100"), out int maxResults) || maxResults < 1 || maxResults > 500 ||
                !int.TryParse(ToolRegistry.GetString(args, "timeoutMs", "3000"), out int timeoutMs) || timeoutMs < 1 || timeoutMs > 30000)
                return ToolError.InvalidArgs("Expected maxCandidates 1–10000, maxResults 1–500 and timeoutMs 1–30000.");

            var timer = System.Diagnostics.Stopwatch.StartNew();
            var referrers = new List<string>();
            int processed = 0;
            int total = 0;
            long lastYield = 0;
            string stop = null;
            string BudgetStop() => McpCancellation.IsCancellationRequested ? "cancelled" :
                timer.ElapsedMilliseconds >= timeoutMs ? "timeoutMs" : null;
            McpProgress.Report("Finding asset references", $"Listing imported assets in {scope}");
            var initialGraph = EditorTools.ArtifactSample.Read();
            stop = BudgetStop();
            if (stop == null)
            {
                var candidates = AssetDatabase.FindAssets("", new[] { scope });
                total = candidates.Length;
                // Reject whole batches with one native query, then attribute positive batches individually.
                while (processed < total)
                {
                    stop = BudgetStop();
                    if (stop != null) break;
                    if (processed >= maxCandidates) { stop = "maxCandidates"; break; }
                    if (referrers.Count >= maxResults) { stop = "maxResults"; break; }
                    if (timer.ElapsedMilliseconds - lastYield >= 12)
                    {
                        McpProgress.Report("Finding asset references", scope, processed, total);
                        await Task.Yield();
                        lastYield = timer.ElapsedMilliseconds;
                        continue;
                    }
                    int count = Math.Min(32, Math.Min(total, maxCandidates) - processed);
                    var paths = new List<string>(count);
                    for (int i = 0; i < count; i++)
                    {
                        string candidate = AssetDatabase.GUIDToAssetPath(candidates[processed + i]);
                        if (string.IsNullOrEmpty(candidate)) { stop = "candidateDisappeared"; break; }
                        if (candidate != path && !AssetDatabase.IsValidFolder(candidate)) paths.Add(candidate);
                    }
                    if (stop != null) break;
                    stop = BudgetStop();
                    if (stop != null) break;
                    if (paths.Count > 0 && AssetDatabase.GetDependencies(paths.ToArray(), recursive).Contains(path))
                    {
                        foreach (string candidate in paths)
                        {
                            stop = BudgetStop();
                            if (stop != null) break;
                            if (referrers.Count >= maxResults) { stop = "maxResults"; break; }
                            if (paths.Count == 1 || AssetDatabase.GetDependencies(candidate, recursive).Contains(path))
                                referrers.Add(candidate);
                            if (timer.ElapsedMilliseconds - lastYield >= 12)
                            {
                                McpProgress.Report("Finding asset references", candidate, processed, total);
                                await Task.Yield();
                                lastYield = timer.ElapsedMilliseconds;
                            }
                        }
                    }
                    if (stop != null) break;
                    processed += count;
                }
            }
            if (stop == null && !EditorTools.ArtifactSample.Read().QuietSince(initialGraph)) stop = "assetGraphChanged";
            return new Dictionary<string, object>
            {
                { "path", path }, { "scope", scope }, { "referrers", referrers }, { "count", referrers.Count },
                { "complete", stop == null }, { "stopReason", stop }, { "candidateCount", total },
                { "completedBatchCandidates", processed }, { "elapsedMs", timer.ElapsedMilliseconds }
            };
        }

        [MCPTool("find_project_assets", Description = "Find assets in the project by type, name, or label", ReadOnly = true, Tags = new[] { "assets" })]
        [MCPParam("query", Required = true, Description = "Search query")]
        [MCPParam("type", Description = "Asset type (e.g. 'Prefab', 'Material', 'Texture2D')")]
        [MCPParam("labels", Type = "array", ItemType = "string", Description = "Asset labels to filter by")]
        [MCPParam("maxResults", Type = "number", Description = "Maximum number of results (default: 50)")]
        internal static object FindProjectAssets(Dictionary<string, object> args)
        {
            var query = ToolRegistry.GetString(args, "query");
            var type = ToolRegistry.GetString(args, "type");
            var maxResults = ToolRegistry.GetInt(args, "maxResults", 50);

            var searchFilter = string.IsNullOrEmpty(type) ? query : $"{query} t:{type}";
            var guids = AssetDatabase.FindAssets(searchFilter);

            var results = guids.Take(maxResults).Select(guid =>
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                return new Dictionary<string, object>
                {
                    { "path", path },
                    { "guid", guid },
                    { "type", AssetDatabase.GetMainAssetTypeAtPath(path)?.Name ?? "Unknown" }
                };
            }).ToList();

            return new Dictionary<string, object> { { "results", results }, { "count", results.Count } };
        }
    }
}

#endif
