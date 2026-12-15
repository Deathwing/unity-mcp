// AddressablesTools — manage_addressables over the public AddressableAssetSettings
// API (com.unity.addressables 2.0+, optional: compiled only under
// UNITY_MCP_HAS_ADDRESSABLES). Settings/groups/entries/labels, a search, the
// AnalyzeSystem rules and a content build (sync, or async with a
// main-thread-free build_status). Without the package every action answers
// NOT_SUPPORTED with the install hint. Addressables edits write the settings /
// group assets immediately and are NOT tracked by Undo.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using UnityEditor;

using UnityEngine;

#if UNITY_MCP_HAS_ADDRESSABLES
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Build.AnalyzeRules;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
#endif

namespace UnityMCP
{
    internal static class AddressablesTools
    {
        internal const string BuildStatusFile = "addressables_build";
        private const string InstallHint = "Install it with manage_packages {action:'add', name:'com.unity.addressables'} (2.0 or newer; Unity 6), then retry.";

        [MCPTool("manage_addressables",
            Description = "Manage Addressables 2+ groups and labels. Writes save immediately outside Undo. Preview mark, unmark and remove_group with dryRun. Removing needs confirm:true. Build and analyze require clean scenes or saveScenes:true.",
            Details = "Addressables (com.unity.addressables 2.0+, optional; NOT_SUPPORTED with an install hint when missing). " +
                          "Actions: status, init (default settings), list_groups, create_group, remove_group (needs confirm:true), mark / unmark, set_address, add_label / remove_label (all-or-nothing), find, analyze (AnalyzeSystem rules), build (sync, or async:true + build_status), build_status. " +
                          "Builds and analyze refuse while scenes have unsaved changes unless saveScenes:true. Writes the settings and group assets immediately; NOT undoable via Ctrl+Z (mark/unmark/remove_group support dryRun)." + "\n\n" +
                "status: settings exist?, default group, active profile + its variables, data builder, build path, group/entry/label counts, last build. init: create the default settings (Assets/AddressableAssetsData; idempotent). " +
                          "list_groups (entries, schemas, build/load paths, compression). create_group {group, setDefault?}; remove_group {group} needs confirm:true (its entries become non-addressable). " +
                          "mark {assets: paths/guids/folders (folders expand recursively; scripts/Editor/Resources skipped), group (default: the default group), address (single asset; default: the asset path; addressFromName:true = file name), labels} / unmark {assets}; set_address {asset, address}; add_label/remove_label {assets, labels}. All-or-nothing: unknown assets fail the call with nothing changed. " +
                          "find {address (substring), label, group, query (path/address substring)}; paged. analyze {rules?}: runs the AnalyzeSystem rules (duplicate bundle/resources/scene dependencies, bundle layout) and reports results by severity. " +
                          "build {clean?, saveScenes?}: content build with the active data builder — synchronous by default (returns error, duration, output path, bundles), async:true queues it and build_status polls (answers while the build blocks). Builds and analyze refuse while scenes have unsaved changes unless saveScenes:true.",
            Destructive = true,
            Tags = new[] { "assets/addressables" },
            MainThreadFreeActions = new[] { "build_status" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "status", "init", "list_groups", "create_group", "remove_group", "mark", "unmark", "set_address", "add_label", "remove_label", "find", "analyze", "build", "build_status" }, Description = "Action to perform")]
        [MCPParam("group", Description = "create_group/remove_group: group name. mark: target group (default: the default group). find: filter by group name.")]
        [MCPParam("setDefault", Type = "boolean", Description = "create_group: make it the default group.")]
        [MCPParam("createGroup", Type = "boolean", Description = "mark: create `group` when it does not exist.")]
        [MCPParam("assets", Type = "array", ItemType = "string", Description = "mark/unmark/add_label/remove_label: asset paths, guids or folders (a single string is accepted).")]
        [MCPParam("asset", Description = "set_address: the asset (path or guid).")]
        [MCPParam("address", Description = "mark (one asset) / set_address: the address. find: substring filter on addresses.")]
        [MCPParam("addressFromName", Type = "boolean", Description = "mark: use the file name without extension as each address (instead of the asset path).")]
        [MCPParam("labels", Type = "array", ItemType = "string", Description = "mark/add_label/remove_label: labels (created in the settings when missing).")]
        [MCPParam("label", Description = "find: entries carrying this label.")]
        [MCPParam("query", Description = "find: substring filter on asset path or address.")]
        [MCPParam("rules", Type = "array", ItemType = "string", Description = "analyze: rule names or substrings (default: all rules).")]
        [MCPParam("clean", Type = "boolean", Description = "build: clean the previous content build (CleanPlayerContent) first.")]
        [MCPParam("saveScenes", Type = "boolean", Description = "build/analyze: save modified scenes first (Addressables requires saved scenes; untitled scenes cannot be saved).")]
        [MCPParam("async", Type = "boolean", Description = "build: queue the build on the next editor tick and return {buildId} at once; poll manage_addressables {action:\"build_status\"}.")]
        [MCPParam("buildId", Description = "build_status: only report this build.")]
        [MCPParam("confirm", Type = "boolean", Description = "remove_group: required (true).")]
        [MCPParam("dryRun", Type = "boolean", Description = "mark/unmark/remove_group/create_group/build: describe the change without applying it.")]
        [MCPParam("page", Type = "number", Description = "find: 1-based page (default 1).")]
        [MCPParam("pageSize", Type = "number", Description = "find: results per page (default 50, max 500).")]
        internal static object ManageAddressables(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
#if UNITY_MCP_HAS_ADDRESSABLES
            switch (action)
            {
                case "status": return Status();
                case "init": return Init(args);
                case "list_groups": return WithSettings(s => ListGroups(s));
                case "create_group": return WithSettings(s => CreateGroup(s, args));
                case "remove_group": return WithSettings(s => RemoveGroup(s, args));
                case "mark": return WithSettings(s => Mark(s, args));
                case "unmark": return WithSettings(s => Unmark(s, args));
                case "set_address": return WithSettings(s => SetAddress(s, args));
                case "add_label": return WithSettings(s => Labels(s, args, true));
                case "remove_label": return WithSettings(s => Labels(s, args, false));
                case "find": return WithSettings(s => Find(s, args));
                case "analyze": return WithSettings(s => Analyze(s, args));
                case "build": return WithSettings(s => Build(s, args));
                case "build_status": return BuildStatus(args);
                default: return ToolError.InvalidArgs($"Unknown action: {action}");
            }
#else
            return ToolError.NotSupported("com.unity.addressables (2.0 or newer) is not installed in this project.", InstallHint);
#endif
        }

        /// <summary>Main-thread-free: reads the retained build record only.</summary>
        private static object BuildStatus(Dictionary<string, object> args)
        {
            var file = StatusFileStore.Read(BuildStatusFile);
            if (file == null)
                return new Dictionary<string, object> { { "status", "idle" }, { "note", "No Addressables build has run in this editor session." } };
            var wanted = ToolRegistry.GetString(args, "buildId");
            var have = file.TryGetValue("buildId", out var h) ? h?.ToString() : null;
            if (!string.IsNullOrEmpty(wanted) && !string.Equals(wanted, have, StringComparison.Ordinal))
                return new Dictionary<string, object> { { "status", "idle" }, { "buildId", wanted }, { "note", $"No record of build '{wanted}'; the retained record is '{have}'." } };
            return file;
        }

#if UNITY_MCP_HAS_ADDRESSABLES

        private static readonly object s_Lock = new object();
        private static bool s_Busy;

        private static object WithSettings(Func<AddressableAssetSettings, object> body)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, "Addressables is installed but not initialized (no AddressableAssetSettings).",
                    "Run manage_addressables {action:'init'} first.", false);
            return body(settings);
        }

        private static string PackageVersion()
        {
            try { return UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AddressableAssetSettings).Assembly)?.version; }
            catch { return null; }
        }

        // ── status / init ─────────────────────────────────────────────

        private static object Status()
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var d = new Dictionary<string, object>
            {
                { "installed", true },
                { "packageVersion", PackageVersion() },
                { "settingsExist", settings != null }
            };
            if (settings == null)
            {
                d["note"] = "No AddressableAssetSettings yet: run manage_addressables {action:'init'}.";
                return d;
            }
            var ps = settings.profileSettings;
            var profileId = settings.activeProfileId;
            var vars = new Dictionary<string, object>();
            foreach (var name in ps.GetVariableNames())
            {
                var raw = ps.GetValueByName(profileId, name);
                vars[name] = new Dictionary<string, object> { { "value", raw }, { "evaluated", ps.EvaluateString(profileId, raw) } };
            }
            var entries = new List<AddressableAssetEntry>();
            settings.GetAllAssets(entries, false);
            d["settingsPath"] = AssetDatabase.GetAssetPath(settings);
            d["defaultGroup"] = PeekDefaultGroup(settings)?.Name;
            d["activeProfile"] = ps.GetProfileName(profileId);
            d["profileVariables"] = vars;
            d["activePlayerDataBuilder"] = settings.ActivePlayerDataBuilder?.Name;
            d["buildPath"] = UnityEngine.AddressableAssets.Addressables.BuildPath;
            d["groupCount"] = settings.groups.Count(g => g != null);
            d["entryCount"] = entries.Count;
            d["labels"] = settings.GetLabels().Cast<object>().ToList();
            var last = StatusFileStore.Read(BuildStatusFile);
            if (last != null)
                d["lastBuild"] = new Dictionary<string, object>
                {
                    { "buildId", last.TryGetValue("buildId", out var b) ? b : null },
                    { "status", last.TryGetValue("status", out var st) ? st : null },
                    { "buildError", last.TryGetValue("buildError", out var e) ? e : null }
                };
            return d;
        }

        private static object Init(Dictionary<string, object> args)
        {
            var existed = AddressableAssetSettingsDefaultObject.Settings != null;
            if (!existed)
            {
                var gate = MutationGate.Check(args, "init", $"create the default Addressables settings under {AddressableAssetSettingsDefaultObject.kDefaultConfigFolder}", false);
                if (gate != null) return gate;
                var created = AddressableAssetSettingsDefaultObject.GetSettings(true);
                if (created == null)
                    return ToolError.Make(ToolErrorCodes.ToolError, "Creating the Addressables settings failed (is the editor compiling or importing?).", "Retry once the editor is idle.", true);
                AssetDatabase.SaveAssets();
            }
            var status = (Dictionary<string, object>)Status();
            status["initialized"] = !existed;
            if (existed) status["note"] = "Settings already existed; nothing was changed.";
            return status;
        }

        // ── groups ────────────────────────────────────────────────────

        private static Dictionary<string, object> GroupInfo(AddressableAssetSettings settings, AddressableAssetGroup g)
        {
            var d = new Dictionary<string, object>
            {
                { "name", g.Name },
                { "guid", g.Guid },
                { "assetPath", AssetDatabase.GetAssetPath(g) },
                { "isDefault", PeekDefaultGroup(settings) == g },
                { "readOnly", g.ReadOnly },
                { "entryCount", g.entries.Count },
                { "schemas", g.Schemas.Where(s => s != null).Select(s => (object)s.GetType().Name).ToList() }
            };
            var bundled = g.GetSchema<BundledAssetGroupSchema>();
            if (bundled != null)
            {
                d["includeInBuild"] = bundled.IncludeInBuild;
                d["buildPath"] = bundled.BuildPath.GetValue(settings);
                d["loadPath"] = bundled.LoadPath.GetValue(settings);
                d["compression"] = bundled.Compression.ToString();
                d["bundleMode"] = bundled.BundleMode.ToString();
            }
            return d;
        }

        private static object ListGroups(AddressableAssetSettings settings)
        {
            var groups = settings.groups.Where(g => g != null).Select(g => (object)GroupInfo(settings, g)).ToList();
            return new Dictionary<string, object> { { "count", groups.Count }, { "groups", groups } };
        }

        private static AddressableAssetGroup FindGroup(AddressableAssetSettings settings, string name, out Dictionary<string, object> error)
        {
            error = null;
            var g = settings.FindGroup(name);
            if (g != null) return g;
            var names = settings.groups.Where(x => x != null).Select(x => x.Name).ToList();
            var s = StringSuggest.Closest(name, names);
            error = ToolError.Make(ToolErrorCodes.ObjectNotFound, $"Addressables group '{name}' not found.",
                s != null ? $"Did you mean '{s}'?" : "Use list_groups, or create it with create_group (mark also accepts createGroup:true).", false,
                new Dictionary<string, object> { { "groups", names.Cast<object>().ToList() } });
            return null;
        }

        private static void SaveGroup(AddressableAssetSettings settings, AddressableAssetGroup g)
        {
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssetIfDirty(settings);
            if (g == null) return;
            EditorUtility.SetDirty(g);
            AssetDatabase.SaveAssetIfDirty(g);
            foreach (var s in g.Schemas)
                if (s != null) AssetDatabase.SaveAssetIfDirty(s);
        }

        /// <summary>
        /// The group settings.DefaultGroup would return, WITHOUT its side effect (that getter
        /// creates "Default Local Group" when no group qualifies). Null when there is none.
        /// </summary>
        internal static AddressableAssetGroup PeekDefaultGroup(AddressableAssetSettings settings)
        {
            if (settings == null) return null;
            string guid = null;
            try { guid = typeof(AddressableAssetSettings).GetField("m_DefaultGroup", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(settings) as string; }
            catch { }
            var groups = settings.groups.Where(x => x != null).ToList();
            var byGuid = !string.IsNullOrEmpty(guid) ? groups.FirstOrDefault(x => x.Guid == guid && x.CanBeSetAsDefault()) : null;
            return byGuid ?? groups.FirstOrDefault(x => x.CanBeSetAsDefault());
        }

        private static AddressableAssetGroup NewGroup(AddressableAssetSettings settings, string name, bool setDefault) =>
            settings.CreateGroup(name, setDefault, false, true, null, typeof(BundledAssetGroupSchema), typeof(ContentUpdateGroupSchema));

        private static object CreateGroup(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            var name = ToolRegistry.GetString(args, "group").Trim();
            if (name.Length == 0) return ToolError.InvalidArgs("group (the new group's name) is required.");
            if (settings.FindGroup(name) != null)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Addressables group '{name}' already exists.", "Pick another name, or use it directly.", false);
            var setDefault = ToolRegistry.GetBool(args, "setDefault");
            var gate = MutationGate.Check(args, "create_group", $"create Addressables group '{name}' (packed assets){(setDefault ? " and make it the default" : "")}", false);
            if (gate != null) return gate;
            var g = NewGroup(settings, name, setDefault);
            if (g == null) return ToolError.Make(ToolErrorCodes.ToolError, $"CreateGroup('{name}') returned null.");
            SaveGroup(settings, g);
            return new Dictionary<string, object> { { "created", true }, { "group", GroupInfo(settings, g) } };
        }

        private static object RemoveGroup(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            var name = ToolRegistry.GetString(args, "group").Trim();
            if (name.Length == 0) return ToolError.InvalidArgs("group is required.");
            var g = FindGroup(settings, name, out var err);
            if (g == null) return err;
            if (g.ReadOnly) return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Group '{name}' is read-only and cannot be removed.");
            var entryCount = g.entries.Count;
            var wasDefault = PeekDefaultGroup(settings) == g;
            var gate = MutationGate.Check(args, "remove_group",
                $"delete Addressables group '{name}' and its asset file; its {entryCount} entr{(entryCount == 1 ? "y becomes" : "ies become")} non-addressable{(wasDefault ? " (it is the DEFAULT group; another group becomes default)" : "")}. Not undoable.",
                requiresConfirm: true,
                preview: () => new Dictionary<string, object> { { "group", GroupInfo(settings, g) } });
            if (gate != null) return gate;
            settings.RemoveGroup(g);
            SaveGroup(settings, null);
            return new Dictionary<string, object>
            {
                { "removed", name },
                { "entriesRemoved", entryCount },
                { "defaultGroup", PeekDefaultGroup(settings)?.Name },
                { "groupCount", settings.groups.Count(x => x != null) }
            };
        }

        // ── entries ───────────────────────────────────────────────────

        private static readonly string[] SkippedExtensions = { ".cs", ".js", ".boo", ".dll", ".exe", ".asmdef", ".asmref", ".rsp", ".meta" };

        private static bool IsUnderSpecialFolder(string path, string folder) =>
            path.IndexOf("/" + folder + "/", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Why <paramref name="path"/> cannot be an Addressables entry (null when it can).</summary>
        internal static string EntryRefusal(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (SkippedExtensions.Contains(ext)) return "scripts/assemblies cannot be addressable";
            if (IsUnderSpecialFolder("/" + path, "Editor")) return "assets under an Editor folder are editor-only";
            if (IsUnderSpecialFolder("/" + path, "Resources")) return "assets under Resources/ are loaded via Resources (move them out to make them addressable)";
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal)) return "not a project asset";
            return null;
        }

        private static List<string> ArgList(Dictionary<string, object> args, string key)
        {
            if (!args.TryGetValue(key, out var raw) || raw == null) return new List<string>();
            if (raw is List<object> l) return l.Where(x => x != null).Select(x => x.ToString().Trim()).Where(x => x.Length > 0).ToList();
            var s = raw.ToString().Trim();
            return s.Length > 0 ? new List<string> { s } : new List<string>();
        }

        /// <summary>
        /// Resolve assets (paths/guids/folders) to (guid, path) pairs. Folders expand
        /// recursively. Unknown handles go to <paramref name="missing"/>; assets that
        /// cannot be entries go to <paramref name="skipped"/> (folder expansions) or
        /// <paramref name="refused"/> (explicitly named).
        /// </summary>
        private static List<KeyValuePair<string, string>> ResolveAssets(List<string> handles, List<object> missing, List<object> skipped, List<object> refused)
        {
            var result = new List<KeyValuePair<string, string>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in handles)
            {
                var path = AssetDatabase.GUIDToAssetPath(h);
                if (string.IsNullOrEmpty(path)) path = h.Replace('\\', '/').TrimEnd('/');
                if (AssetDatabase.IsValidFolder(path))
                {
                    foreach (var guid in AssetDatabase.FindAssets("", new[] { path }))
                    {
                        var p = AssetDatabase.GUIDToAssetPath(guid);
                        if (AssetDatabase.IsValidFolder(p)) continue;
                        var why = EntryRefusal(p);
                        if (why != null) { skipped.Add(new Dictionary<string, object> { { "path", p }, { "reason", why } }); continue; }
                        if (seen.Add(guid)) result.Add(new KeyValuePair<string, string>(guid, p));
                    }
                    continue;
                }
                var g = AssetDatabase.AssetPathToGUID(path);
                if (string.IsNullOrEmpty(g) || AssetDatabase.LoadMainAssetAtPath(path) == null)
                {
                    missing.Add(h);
                    continue;
                }
                var reason = EntryRefusal(path);
                if (reason != null) { refused.Add(new Dictionary<string, object> { { "path", path }, { "reason", reason } }); continue; }
                if (seen.Add(g)) result.Add(new KeyValuePair<string, string>(g, path));
            }
            return result;
        }

        private static Dictionary<string, object> EntryInfo(AddressableAssetEntry e) => new Dictionary<string, object>
        {
            { "address", e.address },
            { "path", e.AssetPath },
            { "guid", e.guid },
            { "group", e.parentGroup != null ? e.parentGroup.Name : null },
            { "labels", e.labels.OrderBy(x => x, StringComparer.Ordinal).Cast<object>().ToList() }
        };

        private static object Mark(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            var handles = ArgList(args, "assets");
            if (handles.Count == 0) return ToolError.InvalidArgs("assets is required: asset paths, guids or folders.");
            var missing = new List<object>(); var skipped = new List<object>(); var refused = new List<object>();
            var assets = ResolveAssets(handles, missing, skipped, refused);
            if (missing.Count > 0 || refused.Count > 0)
                return ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"mark: nothing was changed — {missing.Count} unknown asset(s), {refused.Count} asset(s) that cannot be addressable.",
                    "Fix or drop the listed assets and retry.", false,
                    new Dictionary<string, object> { { "missing", missing }, { "refused", refused } });
            if (assets.Count == 0)
                return ToolError.InvalidArgs("No addressable assets found under the given folder(s).", null, "Folders skip scripts, Editor/ and Resources/ content.");
            var address = ToolRegistry.GetString(args, "address");
            if (!string.IsNullOrEmpty(address) && assets.Count != 1)
                return ToolError.InvalidArgs($"address applies to exactly one asset ({assets.Count} given); use addressFromName:true or set_address per asset.");
            var labels = ArgList(args, "labels");
            var fromName = ToolRegistry.GetBool(args, "addressFromName");

            var groupName = ToolRegistry.GetString(args, "group").Trim();
            AddressableAssetGroup group = null;
            var createGroup = false;
            var createDefault = false;
            if (groupName.Length == 0)
            {
                // Read without side effects: settings.DefaultGroup CREATES a group when none qualifies.
                group = PeekDefaultGroup(settings);
                createDefault = group == null;
            }
            else
            {
                group = settings.FindGroup(groupName);
                if (group == null)
                {
                    if (!ToolRegistry.GetBool(args, "createGroup")) { FindGroup(settings, groupName, out var gerr); return gerr; }
                    createGroup = true;
                }
            }
            if (group != null && group.ReadOnly) return ToolError.InvalidArgs($"Group '{group.Name}' is read-only.");
            var targetName = group != null ? group.Name : createDefault ? "(new default group)" : groupName;

            var plan = assets.Select(a =>
            {
                var existing = settings.FindAssetEntry(a.Key);
                var addr = !string.IsNullOrEmpty(address) ? address : fromName ? Path.GetFileNameWithoutExtension(a.Value) : (existing != null ? existing.address : a.Value);
                return new Dictionary<string, object>
                {
                    { "path", a.Value },
                    { "address", addr },
                    { "wasAddressable", existing != null },
                    { "fromGroup", existing?.parentGroup?.Name }
                };
            }).ToList();

            var gate = MutationGate.Check(args, "mark", $"mark {assets.Count} asset(s) addressable in group '{targetName}'{(createGroup ? " (created)" : "")}{(labels.Count > 0 ? $" with labels {string.Join(", ", labels)}" : "")}", false,
                () => new Dictionary<string, object> { { "entries", plan.Cast<object>().ToList() }, { "skipped", skipped } });
            if (gate != null) return gate;

            if (createGroup) group = NewGroup(settings, groupName, false);
            if (createDefault) group = settings.DefaultGroup; // creates Unity's default group, as the Groups window would
            // Groups the entries move OUT of change too: save them with the target.
            var sourceGroups = new HashSet<AddressableAssetGroup>();
            foreach (var a in assets)
            {
                var prev = settings.FindAssetEntry(a.Key)?.parentGroup;
                if (prev != null && prev != group) sourceGroups.Add(prev);
            }
            var entries = new List<AddressableAssetEntry>();
            for (var i = 0; i < assets.Count; i++)
            {
                var e = settings.CreateOrMoveEntry(assets[i].Key, group, false, false);
                if (e == null) continue;
                e.SetAddress((string)plan[i]["address"], false);
                foreach (var l in labels) e.SetLabel(l, true, true, false);
                entries.Add(e);
            }
            settings.SetDirty(AddressableAssetSettings.ModificationEvent.EntryMoved, entries, true, true);
            SaveGroup(settings, group);
            foreach (var g in sourceGroups) SaveGroup(settings, g);
            return new Dictionary<string, object>
            {
                { "marked", entries.Count },
                { "group", group.Name },
                { "createdGroup", createGroup || createDefault },
                { "movedFromGroups", sourceGroups.Select(g => (object)g.Name).ToList() },
                { "entries", entries.Take(200).Select(e => (object)EntryInfo(e)).ToList() },
                { "skipped", skipped }
            };
        }

        private static object Unmark(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            var handles = ArgList(args, "assets");
            if (handles.Count == 0) return ToolError.InvalidArgs("assets is required: asset paths, guids or folders.");
            var missing = new List<object>(); var skipped = new List<object>(); var refused = new List<object>();
            var assets = ResolveAssets(handles, missing, skipped, refused);
            if (missing.Count > 0) return ToolError.Make(ToolErrorCodes.InvalidArgs, $"unmark: nothing was changed — {missing.Count} unknown asset(s).", null, false, new Dictionary<string, object> { { "missing", missing } });
            var entries = assets.Select(a => settings.FindAssetEntry(a.Key)).Where(e => e != null).ToList();
            var notAddressable = assets.Count - entries.Count;
            var gate = MutationGate.Check(args, "unmark", $"make {entries.Count} asset(s) non-addressable", false,
                () => new Dictionary<string, object> { { "entries", entries.Select(e => (object)EntryInfo(e)).ToList() } });
            if (gate != null) return gate;
            var groups = new HashSet<AddressableAssetGroup>();
            var removed = new List<object>();
            foreach (var e in entries)
            {
                if (e.parentGroup != null) groups.Add(e.parentGroup);
                removed.Add(e.AssetPath);
                settings.RemoveAssetEntry(e.guid, false);
            }
            settings.SetDirty(AddressableAssetSettings.ModificationEvent.EntryRemoved, null, true, true);
            foreach (var g in groups) SaveGroup(settings, g);
            if (groups.Count == 0) SaveGroup(settings, null);
            return new Dictionary<string, object> { { "unmarked", removed.Count }, { "assets", removed }, { "notAddressable", notAddressable } };
        }

        private static object SetAddress(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            var handle = ToolRegistry.GetString(args, "asset");
            var address = ToolRegistry.GetString(args, "address");
            if (string.IsNullOrEmpty(handle) || string.IsNullOrEmpty(address)) return ToolError.InvalidArgs("asset and address are required.");
            var missing = new List<object>(); var skipped = new List<object>(); var refused = new List<object>();
            var assets = ResolveAssets(new List<string> { handle }, missing, skipped, refused);
            if (assets.Count != 1) return ToolError.NotFound($"Asset '{handle}'", null, "Pass one asset path or guid (not a folder).");
            var e = settings.FindAssetEntry(assets[0].Key);
            if (e == null) return ToolError.Make(ToolErrorCodes.InvalidArgs, $"'{assets[0].Value}' is not addressable.", "Mark it first: manage_addressables {action:'mark', assets:[…], address}.", false);
            var before = e.address;
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object> { { "dryRun", true }, { "path", e.AssetPath }, { "before", before }, { "after", address } };
            e.SetAddress(address, true);
            SaveGroup(settings, e.parentGroup);
            return new Dictionary<string, object> { { "path", e.AssetPath }, { "before", before }, { "after", e.address }, { "entry", EntryInfo(e) } };
        }

        private static object Labels(AddressableAssetSettings settings, Dictionary<string, object> args, bool add)
        {
            var handles = ArgList(args, "assets");
            var labels = ArgList(args, "labels");
            if (handles.Count == 0 || labels.Count == 0) return ToolError.InvalidArgs("assets and labels are required.");
            var missing = new List<object>(); var skipped = new List<object>(); var refused = new List<object>();
            var assets = ResolveAssets(handles, missing, skipped, refused);
            if (missing.Count > 0) return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Nothing was changed — {missing.Count} unknown asset(s).", null, false, new Dictionary<string, object> { { "missing", missing } });
            var entries = assets.Select(a => settings.FindAssetEntry(a.Key)).ToList();
            var notAddressable = assets.Where((a, i) => entries[i] == null).Select(a => (object)a.Value).ToList();
            if (notAddressable.Count > 0)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"Nothing was changed — {notAddressable.Count} asset(s) are not addressable.", "Mark them first (mark accepts labels too).", false,
                    new Dictionary<string, object> { { "notAddressable", notAddressable } });
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object> { { "dryRun", true }, { "would", $"{(add ? "add" : "remove")} labels {string.Join(", ", labels)} on {entries.Count} entr(ies)" } };
            var changed = 0;
            var groups = new HashSet<AddressableAssetGroup>();
            foreach (var e in entries)
            {
                foreach (var l in labels)
                    if (e.SetLabel(l, add, add, false)) changed++;
                if (e.parentGroup != null) groups.Add(e.parentGroup);
            }
            settings.SetDirty(AddressableAssetSettings.ModificationEvent.EntryModified, entries, true, true);
            foreach (var g in groups) SaveGroup(settings, g);
            return new Dictionary<string, object>
            {
                { add ? "added" : "removed", changed },
                { "entries", entries.Select(e => (object)EntryInfo(e)).ToList() },
                { "settingsLabels", settings.GetLabels().Cast<object>().ToList() }
            };
        }

        private static object Find(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            var address = ToolRegistry.GetString(args, "address");
            var label = ToolRegistry.GetString(args, "label");
            var groupName = ToolRegistry.GetString(args, "group");
            var query = ToolRegistry.GetString(args, "query");
            var pageSize = Math.Clamp(ToolRegistry.GetInt(args, "pageSize", 50), 1, 500);
            var page = Math.Max(1, ToolRegistry.GetInt(args, "page", 1));
            if (!string.IsNullOrEmpty(groupName) && settings.FindGroup(groupName) == null)
            {
                FindGroup(settings, groupName, out var gerr);
                return gerr;
            }
            var all = new List<AddressableAssetEntry>();
            settings.GetAllAssets(all, false,
                g => g != null && (string.IsNullOrEmpty(groupName) || string.Equals(g.Name, groupName, StringComparison.Ordinal)),
                e => (string.IsNullOrEmpty(address) || (e.address ?? "").IndexOf(address, StringComparison.OrdinalIgnoreCase) >= 0)
                     && (string.IsNullOrEmpty(label) || e.labels.Contains(label))
                     && (string.IsNullOrEmpty(query) || (e.address ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 || (e.AssetPath ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
            var sorted = all.OrderBy(e => e.address, StringComparer.Ordinal).ToList();
            var total = sorted.Count;
            var result = new Dictionary<string, object>
            {
                { "total", total },
                { "page", page },
                { "pageCount", (total + pageSize - 1) / pageSize },
                { "results", sorted.Skip((page - 1) * pageSize).Take(pageSize).Select(e => (object)EntryInfo(e)).ToList() }
            };
            if (!string.IsNullOrEmpty(label) && !settings.GetLabels().Contains(label))
                result["warning"] = $"Label '{label}' is not defined in the settings (labels: {string.Join(", ", settings.GetLabels())}).";
            return result;
        }

        // ── analyze ───────────────────────────────────────────────────

        private static object Analyze(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return ToolError.Make(ToolErrorCodes.EditorBusy, "Cannot analyze in play mode.", "Stop play mode first.", true);
            var wanted = ArgList(args, "rules");
            var ruleTypes = TypeCache.GetTypesDerivedFrom<AnalyzeRule>()
                .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && t != typeof(BundleRuleBase) && (t.Namespace == null || (t.Namespace.IndexOf("DocExample", StringComparison.Ordinal) < 0 && t.Namespace.IndexOf("Tests", StringComparison.Ordinal) < 0)) && t.GetConstructor(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null)
                .OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
            var rules = new List<AnalyzeRule>();
            foreach (var t in ruleTypes)
            {
                try { rules.Add((AnalyzeRule)Activator.CreateInstance(t, true)); } catch { }
            }
            var available = rules.Select(r => r.ruleName).ToList();
            if (wanted.Count > 0)
            {
                rules = rules.Where(r => wanted.Any(w => r.ruleName.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 || r.GetType().Name.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
                if (rules.Count == 0)
                    return ToolError.InvalidArgs("No analyze rule matches " + string.Join(", ", wanted) + ".", null, "Available: " + string.Join("; ", available));
            }
            var scenes = UnsavedScenes.EnsureSaved(args, "Addressables analyze");
            if (scenes != null) return scenes;

            var report = new List<object>();
            int errors = 0, warnings = 0;
            foreach (var rule in rules)
            {
                var entry = new Dictionary<string, object> { { "rule", rule.ruleName }, { "type", rule.GetType().Name }, { "canFix", rule.CanFix } };
                try
                {
                    var results = rule.RefreshAnalysis(settings) ?? new List<AnalyzeRule.AnalyzeResult>();
                    var bySeverity = results.GroupBy(r => r.severity.ToString()).ToDictionary(g => g.Key, g => (object)g.Count());
                    errors += results.Count(r => r.severity == MessageType.Error);
                    warnings += results.Count(r => r.severity == MessageType.Warning);
                    entry["resultCount"] = results.Count;
                    entry["bySeverity"] = bySeverity;
                    entry["results"] = results.Take(100).Select(r => (object)new Dictionary<string, object>
                    {
                        { "name", r.resultName },
                        { "path", (r.resultName ?? "").Split(AnalyzeRule.kDelimiter).Cast<object>().ToList() },
                        { "severity", r.severity.ToString() }
                    }).ToList();
                    if (results.Count > 100) entry["truncated"] = true;
                }
                catch (Exception ex)
                {
                    entry["error"] = ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    try { rule.ClearAnalysis(); } catch { }
                }
                report.Add(entry);
            }
            return new Dictionary<string, object>
            {
                { "rulesRun", report.Count },
                { "errors", errors },
                { "warnings", warnings },
                { "rules", report },
                { "availableRules", available.Cast<object>().ToList() },
                { "note", "Rule fixes are not applied; results named 'No issues found' mean the rule passed." }
            };
        }

        // ── build ─────────────────────────────────────────────────────

        private static object Build(AddressableAssetSettings settings, Dictionary<string, object> args)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return ToolError.Make(ToolErrorCodes.EditorBusy, "Cannot build Addressables content in play mode.", "Stop play mode first.", true);
            if (EditorApplication.isCompiling) return ToolError.Make(ToolErrorCodes.EditorBusy, "Scripts are compiling.", "Retry when compilation finishes.", true);
            var clean = ToolRegistry.GetBool(args, "clean");
            var runAsync = ToolRegistry.GetBool(args, "async");
            var builder = settings.ActivePlayerDataBuilder;
            var dirty = UnsavedScenes.Dirty();
            var gate = MutationGate.Check(args, "build",
                $"build Addressables content with '{builder?.Name}'{(clean ? " after cleaning the previous build" : "")} to {UnityEngine.AddressableAssets.Addressables.BuildPath}; not undoable",
                false,
                () => new Dictionary<string, object>
                {
                    { "groups", settings.groups.Where(g => g != null).Select(g => (object)g.Name).ToList() },
                    { "dirtyScenes", dirty.Select(s => (object)(string.IsNullOrEmpty(s.path) ? s.name : s.path)).ToList() },
                    { "async", runAsync }
                });
            if (gate != null) return gate;
            var scenes = UnsavedScenes.EnsureSaved(args, "Addressables content build");
            if (scenes != null) return scenes;

            lock (s_Lock)
            {
                if (s_Busy) return ToolError.Make(ToolErrorCodes.EditorBusy, "An Addressables build is already queued or running.", "Poll manage_addressables {action:'build_status'}.", true);
                s_Busy = true;
            }
            var buildId = "aa_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            if (runAsync)
            {
                StatusFileStore.Write(BuildStatusFile, new Dictionary<string, object> { { "buildId", buildId }, { "status", "queued" }, { "queuedAt", DateTime.UtcNow.ToString("o") } });
                EditorApplication.CallbackFunction tick = null;
                tick = () =>
                {
                    EditorApplication.update -= tick;
                    try { RunBuild(buildId, clean); }
                    finally { lock (s_Lock) s_Busy = false; }
                };
                EditorApplication.update += tick;
                return new Dictionary<string, object>
                {
                    { "status", "queued" },
                    { "buildId", buildId },
                    { "note", "Poll manage_addressables {action:'build_status', buildId} until status is 'completed'." }
                };
            }
            try { return RunBuild(buildId, clean); }
            finally { lock (s_Lock) s_Busy = false; }
        }

        private static Dictionary<string, object> RunBuild(string buildId, bool clean)
        {
            var started = DateTime.UtcNow;
            StatusFileStore.Write(BuildStatusFile, new Dictionary<string, object> { { "buildId", buildId }, { "status", "building" }, { "startedAt", started.ToString("o") } });
            var logErrors = new List<object>();
            Application.LogCallback onLog = (msg, stack, type) =>
            {
                if ((type == LogType.Error || type == LogType.Exception) && logErrors.Count < 50)
                    logErrors.Add(new Dictionary<string, object> { { "type", type.ToString() }, { "message", msg } });
            };
            SuppressBuildReportPrompt();
            Dictionary<string, object> result;
            LongOperations.Current = "addressables_build";
            McpProgress.Report("manage_addressables", "Building Addressables content");
            Application.logMessageReceived += onLog;
            try
            {
                var settings = AddressableAssetSettingsDefaultObject.Settings;
                if (clean) AddressableAssetSettings.CleanPlayerContent(settings.ActivePlayerDataBuilder);
                AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult r);
                var bundles = new List<object>();
                long totalBytes = 0;
                if (r?.AssetBundleBuildResults != null)
                {
                    foreach (var b in r.AssetBundleBuildResults)
                    {
                        long size = 0;
                        try { if (!string.IsNullOrEmpty(b.FilePath) && File.Exists(b.FilePath)) size = new FileInfo(b.FilePath).Length; } catch { }
                        totalBytes += size;
                        bundles.Add(new Dictionary<string, object>
                        {
                            { "file", b.FilePath },
                            { "group", b.SourceAssetGroup != null ? b.SourceAssetGroup.Name : null },
                            { "bytes", size },
                            { "hash", b.Hash }
                        });
                    }
                }
                var error = r?.Error;
                result = new Dictionary<string, object>
                {
                    { "result", string.IsNullOrEmpty(error) ? "Succeeded" : "Failed" },
                    { "durationSeconds", Math.Round(r?.Duration ?? 0, 3) },
                    { "outputPath", r?.OutputPath },
                    { "buildPath", UnityEngine.AddressableAssets.Addressables.BuildPath },
                    { "locationCount", r?.LocationCount ?? 0 },
                    { "bundleCount", bundles.Count },
                    { "totalBundleBytes", totalBytes },
                    { "bundles", bundles.Take(100).ToList() },
                    { "cleaned", clean }
                };
                if (!string.IsNullOrEmpty(error)) result["buildError"] = error;
            }
            catch (Exception ex)
            {
                result = new Dictionary<string, object> { { "result", "Failed" }, { "buildError", $"BuildPlayerContent threw {ex.GetType().Name}: {ex.Message}" }, { "cleaned", clean } };
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                LongOperations.Current = "";
            }
            result["logErrors"] = logErrors;
            result["status"] = "completed";
            result["buildId"] = buildId;
            result["startedAt"] = started.ToString("o");
            result["finishedAt"] = DateTime.UtcNow.ToString("o");
            StatusFileStore.Write(BuildStatusFile, result);
            // A tool-level failure envelope keeps agents from mistaking a failed build for success.
            if ((string)result["result"] != "Succeeded")
            {
                var err = ToolError.Make(ToolErrorCodes.ToolError, "Addressables content build failed: " + (result.TryGetValue("buildError", out var be) ? be : "unknown error"), "Read logErrors; fix the reported assets/settings and rebuild.", false);
                foreach (var kv in result) if (!err.ContainsKey(kv.Key)) err[kv.Key] = kv.Value;
                return err;
            }
            return result;
        }

        /// <summary>
        /// The first build in a windowed editor asks (modal) whether to enable the
        /// build-layout report; answer "already informed" so an unattended build
        /// never blocks on it. Internal API → reflection, best effort.
        /// </summary>
        private static void SuppressBuildReportPrompt()
        {
            if (Application.isBatchMode) return;
            try
            {
                var t = typeof(AddressableAssetSettings).Assembly.GetType("UnityEditor.AddressableAssets.Settings.ProjectConfigData");
                var p = t?.GetProperty("UserHasBeenInformedAboutBuildReportSettingPreBuild", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                if (p != null && p.CanWrite && !(bool)p.GetValue(null)) p.SetValue(null, true);
            }
            catch { }
        }

#endif
    }
}

#endif
