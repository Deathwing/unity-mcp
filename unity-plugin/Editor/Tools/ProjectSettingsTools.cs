// ProjectSettingsTools — manage_project_settings: read and write the
// ProjectSettings/*.asset singletons (player, quality, physics, time, …)
// through SerializedObject, plus first-class tag / layer / sorting-layer
// management on the TagManager. Native on Unity 2022.3+ — no dependency on
// the com.unity.pipeline package.
//
// Every write goes through SerializedObject.ApplyModifiedProperties inside one
// AuthoringUndoScope (so one Ctrl+Z / manage_undo undo reverts it in memory)
// and is then persisted to the selected settings file. Destructive tag /
// layer / sorting-layer removals REQUIRE confirm:true; every mutation supports
// dryRun:true (MutationGate).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

using UnityEditor;
using UnityEditorInternal;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    internal static class ProjectSettingsTools
    {
        internal sealed class Category
        {
            public string Name;
            /// <summary>File under ProjectSettings/.</summary>
            public string File;
            /// <summary>Native class name for Unsupported.GetSerializedAssetInterfaceSingleton (fallback loader).</summary>
            public string ClassName;
            public string Description;
            /// <summary>Not every project/version has this file (e.g. navigation without the AI module).</summary>
            public bool Optional;
        }

        internal static readonly Category[] Categories =
        {
            Cat("player", "ProjectSettings.asset", "PlayerSettings", "Player settings — company/product name, bundle version, color space, scripting defines, icons, splash …"),
            Cat("quality", "QualitySettings.asset", "QualitySettings", "Quality levels (m_QualitySettings array) and the current level."),
            Cat("physics", "DynamicsManager.asset", "PhysicsManager", "3D physics — gravity, default material, layer collision matrix, solver iterations …"),
            Cat("physics2d", "Physics2DSettings.asset", "Physics2DSettings", "2D physics — gravity, velocity/position iterations, layer collision matrix …"),
            Cat("time", "TimeManager.asset", "TimeManager", "Time — fixed timestep, maximum allowed timestep, time scale."),
            Cat("audio", "AudioManager.asset", "AudioManager", "Audio — volume, DSP buffer size, sample rate, virtual/real voice counts."),
            Cat("graphics", "GraphicsSettings.asset", "GraphicsSettings", "Graphics — render pipeline asset, always-included shaders, tier settings …"),
            Cat("editor", "EditorSettings.asset", "EditorSettings", "Editor settings — serialization mode, line endings, enter-play-mode options …"),
            Cat("tags", "TagManager.asset", "TagManager", "Tags, layers and sorting layers (prefer the dedicated *_tag / *_layer / *_sorting_layer actions)."),
            Cat("input", "InputManager.asset", "InputManager", "Legacy Input Manager axes (m_Axes)."),
            Cat("navigation", "NavMeshAreas.asset", "NavMeshProjectSettings", "NavMesh areas and agent types (only when the AI module is present).", optional: true),
        };

        private static Category Cat(string name, string file, string className, string description, bool optional = false) =>
            new Category { Name = name, File = file, ClassName = className, Description = description, Optional = optional };

        internal static readonly string[] CategoryNames = Categories.Select(c => c.Name).ToArray();

        /// <summary>Unity's always-present tags (not stored in TagManager.tags).</summary>
        internal static readonly string[] BuiltinTags = { "Untagged", "Respawn", "Finish", "EditorOnly", "MainCamera", "Player", "GameController" };

        private const int LayerCount = 32;
        private const int FirstAddLayerSlot = 8;
        private const int MaxUsageSamples = 10;

        [MCPTool("manage_project_settings",
            Description = "Edit settings, tags and layers. Set properties by category and propertyPath with Undo. Changes save immediately. Preview with dryRun. Removals and replacing a named layer require confirm:true. Check affected scene objects first.",
            Details = "Read and write Project Settings natively (no pipeline package needed): list_categories; get (category [+ propertyPath drill-down]) dumps the settings asset as JSON; set (category + properties {propertyPath: value, …}) applies several values as ONE undo step and saves to disk, returning before/after per path (unknown paths → INVALID_ARGS with did-you-mean). Tags: list_tags / add_tag (idempotent) / remove_tag. Layers: list_layers (32 slots, builtin flag) / set_layer (index+name) / add_layer (first free slot ≥8) / remove_layer. Sorting layers: list_sorting_layers / add_sorting_layer / remove_sorting_layer. Every mutation supports dryRun:true; remove_* (and set_layer over a differently-named slot) REQUIRE confirm:true. Removals report how many objects in the open scenes still use the tag/layer.",
            Destructive = true, Tags = new[] { "project" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "list_categories", "get", "set", "list_tags", "add_tag", "remove_tag", "list_layers", "set_layer", "add_layer", "remove_layer", "list_sorting_layers", "add_sorting_layer", "remove_sorting_layer" }, Description = "Action to perform")]
        [MCPParam("category", EnumValues = new[] { "player", "quality", "physics", "physics2d", "time", "audio", "graphics", "editor", "tags", "input", "navigation" }, Description = "For get/set: the settings asset (manage_project_settings {action:\"list_categories\"} lists the ProjectSettings file each maps to).")]
        [MCPParam("propertyPath", Description = "For get: serialized property path to drill into (exact paths as returned by get, e.g. 'm_TimeScale' or 'm_QualitySettings.Array.data[2]').")]
        [MCPParam("filter", Description = "For get without propertyPath: only return top-level properties whose path contains this text (case-insensitive) — handy for the large 'player' category.")]
        [MCPParam("properties", Type = "object", Description = "For set: {propertyPath: value, …}. Values: numbers/bools/strings; enums by name (or index); vectors/colors as {x,y,z}/{r,g,b,a} (colors also '#RRGGBB'); object references as an 'Assets/…' path, {instanceID} or null; LayerMask as an int or a list of layer names; '<array>.Array.size' resizes an array.")]
        [MCPParam("name", Description = "Tag / layer / sorting-layer name for add_tag, remove_tag, set_layer, add_layer, remove_layer (alternative to index), add_sorting_layer, remove_sorting_layer.")]
        [MCPParam("index", Type = "number", Description = "Layer index 0–31 for set_layer / remove_layer. Builtin layers 0,1,2,4,5 are read-only; 3,6,7 and 8–31 are user layers.")]
        [MCPParam("dryRun", Type = "boolean", Description = "For any mutation: validate and report what would change (set: before/after per path) without changing anything.")]
        [MCPParam("confirm", Type = "boolean", Description = "Required (true) for remove_tag, remove_layer, remove_sorting_layer, and set_layer over a slot that already holds a different name.")]
        internal static object Manage(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            switch (action)
            {
                case "list_categories": return ListCategories();
                case "get": return Get(args);
                case "set": return Set(args);
                case "list_tags": return ListTags();
                case "add_tag": return AddTag(args);
                case "remove_tag": return RemoveTag(args);
                case "list_layers": return ListLayers();
                case "set_layer": return SetLayer(args, false);
                case "add_layer": return SetLayer(args, true);
                case "remove_layer": return RemoveLayer(args);
                case "list_sorting_layers": return ListSortingLayers();
                case "add_sorting_layer": return AddSortingLayer(args);
                case "remove_sorting_layer": return RemoveSortingLayer(args);
                default: return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        // ─── Category loading ───────────────────────────────────

        internal static Category FindCategory(string name) =>
            Categories.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Loads the settings singleton for a category. ProjectSettings/*.asset
        /// files are not regular assets, but LoadAllAssetsAtPath returns their
        /// object on every supported version; the GetSerializedAssetInterfaceSingleton
        /// fallback covers singletons that are not (yet) backed by a file.
        /// </summary>
        internal static UnityEngine.Object LoadSettings(Category category)
        {
            if (category == null) return null;
            try
            {
                var all = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/" + category.File);
                if (all != null)
                    foreach (var o in all)
                        if (o != null) return o;
            }
            catch { /* fall through */ }

            if (!string.IsNullOrEmpty(category.ClassName))
            {
                try
                {
                    var o = Unsupported.GetSerializedAssetInterfaceSingleton(category.ClassName);
                    if (o != null) return o;
                }
                catch { /* not available for this class */ }
            }
            return null;
        }

        private static bool TryLoadCategory(Dictionary<string, object> args, out Category category, out UnityEngine.Object obj, out Dictionary<string, object> error)
        {
            obj = null;
            error = null;
            var name = ToolRegistry.GetString(args, "category");
            category = FindCategory(name);
            if (string.IsNullOrEmpty(name) || category == null)
            {
                var suggestion = StringSuggest.Closest(name, CategoryNames);
                error = ToolError.InvalidArgs(
                    string.IsNullOrEmpty(name) ? "'category' is required for this action." : $"Unknown category '{name}'.",
                    suggestion: (suggestion != null ? $"Did you mean '{suggestion}'? " : "") + "Valid: " + string.Join(", ", CategoryNames) + ".");
                return false;
            }
            obj = LoadSettings(category);
            if (obj == null)
            {
                error = ToolError.NotFound($"Settings asset for category '{category.Name}' (ProjectSettings/{category.File})",
                    suggestion: category.Optional ? "This category is optional and not present in this project/Unity version." : "Run list_categories to see which categories load in this editor.");
                return false;
            }
            return true;
        }

        private static object ListCategories()
        {
            var list = new List<object>();
            foreach (var c in Categories)
            {
                var obj = LoadSettings(c);
                var d = new Dictionary<string, object>
                {
                    { "category", c.Name },
                    { "asset", "ProjectSettings/" + c.File },
                    { "available", obj != null },
                    { "description", c.Description }
                };
                if (obj != null) d["type"] = obj.GetType().FullName;
                list.Add(d);
            }
            return new Dictionary<string, object>
            {
                { "categories", list },
                { "count", list.Count },
                { "note", "get dumps a category as JSON (arrays capped at 20 elements, depth 6 — drill in with propertyPath); set takes {propertyPath: value}." }
            };
        }

        // ─── get / set ──────────────────────────────────────────

        private static object Get(Dictionary<string, object> args)
        {
            if (!TryLoadCategory(args, out var category, out var obj, out var error)) return error;
            var so = new SerializedObject(obj);
            var result = new Dictionary<string, object>
            {
                { "category", category.Name },
                { "asset", "ProjectSettings/" + category.File },
                { "type", obj.GetType().FullName }
            };

            var requestedPath = ToolRegistry.GetString(args, "propertyPath");
            if (!string.IsNullOrEmpty(requestedPath))
            {
                var prop = so.FindProperty(requestedPath);
                if (prop == null) return UnknownPaths(category, so, new[] { requestedPath });
                result["propertyPath"] = requestedPath;
                result["propertyType"] = prop.propertyType.ToString();
                result["value"] = ObjectDataTools.SerializeProperty(prop, 0);
                if (prop.propertyType == SerializedPropertyType.Enum)
                    result["enumNames"] = prop.enumNames.Cast<object>().ToList();
                return result;
            }

            var filter = ToolRegistry.GetString(args, "filter");
            var data = new Dictionary<string, object>();
            var iterator = so.GetIterator();
            if (iterator.NextVisible(true))
            {
                do
                {
                    if (!string.IsNullOrEmpty(filter) && iterator.propertyPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    data[iterator.propertyPath] = ObjectDataTools.SerializeProperty(iterator.Copy(), 0);
                }
                while (iterator.NextVisible(false));
            }
            result["properties"] = data;
            result["propertyCount"] = data.Count;
            return result;
        }

        private static object Set(Dictionary<string, object> args)
        {
            if (!TryLoadCategory(args, out var category, out var obj, out var error)) return error;
            if (!args.TryGetValue("properties", out var rawProps) || !(rawProps is Dictionary<string, object> properties) || properties.Count == 0)
                return ToolError.InvalidArgs("'properties' must be a non-empty object {propertyPath: value}.",
                    suggestion: "Example: {action:'set', category:'time', properties:{'m_TimeScale': 1}}. Use action:'get' to find exact property paths.");

            var so = new SerializedObject(obj);

            // Resolve every path first so nothing is half-applied on a typo.
            var unknown = properties.Keys.Where(k => so.FindProperty(k) == null).ToList();
            if (unknown.Count > 0) return UnknownPaths(category, so, unknown);

            var changes = new List<object>();
            var problems = new List<object>();
            foreach (var kv in properties)
            {
                var prop = so.FindProperty(kv.Key);
                var before = ObjectDataTools.SerializeProperty(prop, 0);
                if (!TryAssign(prop, kv.Value, out var assignError))
                {
                    problems.Add(new Dictionary<string, object>
                    {
                        { "propertyPath", kv.Key },
                        { "propertyType", prop.propertyType.ToString() },
                        { "message", assignError }
                    });
                    continue;
                }
                changes.Add(new Dictionary<string, object>
                {
                    { "propertyPath", kv.Key },
                    { "propertyType", prop.propertyType.ToString() },
                    { "before", before },
                    { "after", ObjectDataTools.SerializeProperty(prop, 0) }
                });
            }
            if (problems.Count > 0)
                return ToolError.InvalidArgs(
                    $"{problems.Count} value(s) could not be assigned; nothing was changed.",
                    problems,
                    "Fix the listed values (get with propertyPath shows the current value, type and enum names) and retry.");

            var gate = MutationGate.Check(args, "set", $"set {changes.Count} propert{(changes.Count == 1 ? "y" : "ies")} on ProjectSettings/{category.File}", requiresConfirm: false,
                preview: () => new Dictionary<string, object> { { "category", category.Name }, { "changes", changes } });
            if (gate != null) return gate; // the in-memory SerializedObject is discarded unapplied

            var persistence = ApplySettings(so, category, $"MCP set {category.Name} settings", properties.Keys);
            if (ToolError.IsError(persistence, out _)) return persistence;

            // Re-read so the reported value is what Unity actually kept (native clamping).
            var fresh = new SerializedObject(obj);
            foreach (Dictionary<string, object> change in changes)
            {
                var p = fresh.FindProperty((string)change["propertyPath"]);
                if (p != null) change["after"] = ObjectDataTools.SerializeProperty(p, 0);
            }

            return new Dictionary<string, object>
            {
                { "category", category.Name },
                { "asset", "ProjectSettings/" + category.File },
                { "changes", changes },
                { "persistence", persistence },
                { "saved", true },
                { "undo", "One undo step (manage_undo undo) reverts these values in memory; the file on disk changes again on the next save." }
            };
        }

        /// <summary>Structured INVALID_ARGS for unknown property paths, with did-you-mean against the real paths.</summary>
        internal static Dictionary<string, object> UnknownPaths(Category category, SerializedObject so, IEnumerable<string> paths)
        {
            var candidates = CollectPropertyPaths(so);
            var entries = new List<object>();
            string firstSuggestion = null;
            foreach (var path in paths)
            {
                var closest = StringSuggest.Closest(path, candidates);
                var similar = candidates
                    .Select(c => new { c, d = StringSuggest.Distance(path, c) })
                    .OrderBy(x => x.d)
                    .Take(5)
                    .Select(x => (object)x.c)
                    .ToList();
                var entry = new Dictionary<string, object> { { "propertyPath", path }, { "similar", similar } };
                if (closest != null)
                {
                    entry["didYouMean"] = closest;
                    if (firstSuggestion == null) firstSuggestion = closest;
                }
                entries.Add(entry);
            }
            var list = string.Join(", ", paths.Select(p => "'" + p + "'"));
            var extra = new Dictionary<string, object> { { "category", category.Name }, { "unknownPaths", entries } };
            if (firstSuggestion != null) extra["didYouMean"] = firstSuggestion;
            return ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"Unknown propertyPath {list} on ProjectSettings/{category.File}; nothing was changed.",
                (firstSuggestion != null ? $"Did you mean '{firstSuggestion}'? " : "") + $"Use action:'get' category:'{category.Name}' for the exact property paths.",
                false, extra);
        }

        /// <summary>Every visible property path of a SerializedObject (array elements excluded, capped).</summary>
        internal static List<string> CollectPropertyPaths(SerializedObject so, int cap = 5000)
        {
            var paths = new List<string>();
            var it = so.GetIterator();
            var enter = true;
            while (it.NextVisible(enter) && paths.Count < cap)
            {
                // Don't descend into array elements: their paths are positional noise.
                enter = !it.isArray || it.propertyType == SerializedPropertyType.String;
                if (it.propertyType == SerializedPropertyType.String) enter = false;
                paths.Add(it.propertyPath);
            }
            return paths;
        }

        /// <summary>
        /// Validates <paramref name="value"/> against the property's type and assigns it (in
        /// memory — the caller applies) through SerializedEdit.TryAssign, the shared writer,
        /// so coercion and range rules match every other tool. Project-settings aliases kept
        /// on top: an enum given as a NUMBER is its index (0..n-1, as `get` lists the names),
        /// a boolean for a string field is "true"/"false", and null is not a string.
        /// </summary>
        internal static bool TryAssign(SerializedProperty prop, object value, out string error)
        {
            error = null;
            if (prop.propertyType == SerializedPropertyType.Enum && !(value is string) && TryGetLong(value, out var enumIndex))
                return AssignEnumIndex(prop, enumIndex, prop.enumNames, out error);
            if (prop.propertyType == SerializedPropertyType.String)
            {
                if (value == null || value is Dictionary<string, object> || value is List<object>) { error = $"expected a string, got {Describe(value)}"; return false; }
                if (value is bool bs) value = bs ? "true" : "false";
            }
            if (prop.propertyType == SerializedPropertyType.Generic && !CurveValues.IsMinMax(prop))
            {
                error = prop.isArray
                    ? $"'{prop.propertyPath}' is an array — set '{prop.propertyPath}.Array.size' or individual '{prop.propertyPath}.Array.data[N]' (or their fields) instead"
                    : $"'{prop.propertyPath}' is a {prop.propertyType} — set its leaf fields (e.g. '{prop.propertyPath}.<field>') instead";
                return false;
            }
            return SerializedEdit.TryAssign(prop, value, out error);
        }

        private static bool AssignEnumIndex(SerializedProperty prop, long index, string[] names, out string error)
        {
            error = null;
            if (index < 0 || index >= names.Length)
            {
                error = $"enum index {index} is out of range 0–{names.Length - 1} ({string.Join(", ", names)})";
                return false;
            }
            prop.enumValueIndex = (int)index;
            return true;
        }

        internal static bool TryGetLong(object value, out long result)
        {
            result = 0;
            switch (value)
            {
                case long l: result = l; return true;
                case int i: result = i; return true;
                case double d when Math.Abs(d - Math.Round(d)) < 1e-9 && d >= long.MinValue && d <= long.MaxValue: result = (long)Math.Round(d); return true;
                case float f when Math.Abs(f - Math.Round(f)) < 1e-6: result = (long)Math.Round(f); return true;
                case string s: return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
                default: return false;
            }
        }

        internal static bool TryGetDouble(object value, out double result)
        {
            result = 0;
            switch (value)
            {
                case double d: result = d; return true;
                case float f: result = f; return true;
                case long l: result = l; return true;
                case int i: result = i; return true;
                case string s: return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
                default: return false;
            }
        }

        private static string Describe(object value)
        {
            switch (value)
            {
                case null: return "null";
                case Dictionary<string, object> _: return "an object";
                case List<object> _: return "an array";
                case string s: return $"'{s}'";
                default: return Convert.ToString(value, CultureInfo.InvariantCulture);
            }
        }

        // ─── TagManager plumbing ────────────────────────────────

        private static bool TryTagManager(out SerializedObject so, out Dictionary<string, object> error)
        {
            so = null;
            error = null;
            var obj = LoadSettings(FindCategory("tags"));
            if (obj == null)
            {
                error = ToolError.NotFound("ProjectSettings/TagManager.asset");
                return false;
            }
            so = new SerializedObject(obj);
            return true;
        }

        // ProjectSettings singletons are persistent native managers outside the imported asset
        // database. SaveAssetIfDirty may silently skip them. Use Unity's native YAML snapshots
        // to replace only changed fields whose complete disk preimage still matches.
        private static readonly MethodInfo NativeYaml = typeof(Editor).Assembly
            .GetType("UnityEditor.SerializationDebug")?.GetMethod("ToYAMLString", BindingFlags.Static | BindingFlags.NonPublic);

        private static readonly Regex YamlField = new Regex(@"^  [^\s-][^:\r\n]*:", RegexOptions.Multiline);
        private static readonly Regex SessionReference = new Regex(
            @"^[ \t]*(?:-[ \t]+)?(?:[^:\r\n]+:[ \t]*)?\{[ \t]*instanceI[Dd]:[ \t]*[+-]?\d+[ \t]*\}[ \t]*$", RegexOptions.Multiline);
        // Test seam at the two boundaries where other processes can change the settings file.
        internal static Action<string, bool> PersistenceBoundaryForTests;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static string Snapshot(UnityEngine.Object owner)
        {
            var yaml = NativeYaml?.Invoke(null, new object[] { owner }) as string;
            if (string.IsNullOrEmpty(yaml)) throw new InvalidOperationException("Unity did not provide a native YAML snapshot.");
            return yaml.Replace("\r\n", "\n");
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static Dictionary<string, string> Fields(string yaml)
        {
            var matches = YamlField.Matches(yaml);
            var fields = new Dictionary<string, string>();
            for (int i = 0; i < matches.Count; i++)
            {
                var match = matches[i];
                int end = i + 1 < matches.Count ? matches[i + 1].Index : yaml.Length;
                fields.Add(match.Value, yaml.Substring(match.Index, end - match.Index));
            }
            if (fields.Count == 0) throw new InvalidDataException("Unity YAML has no identifiable settings fields.");
            return fields;
        }

        private static Dictionary<string, object> ApplySettings(SerializedObject so, Category category, string undoName, IEnumerable<string> requestedPaths = null)
        {
            string path = "ProjectSettings/" + category.File;
            var owner = so.targetObject;
            string temporary = null;
            string displaced = null;
            bool replaced = false;
            byte[] target = null;
            var receipt = new Dictionary<string, object> { { "asset", path }, { "method", "verifiedNativeYamlFieldEdit" },
                { "ownerDirtyBefore", EditorUtility.IsDirty(owner) } };
            using (var undo = new AuthoringUndoScope(undoName))
            {
                try
                {
                    var original = File.ReadAllBytes(path);
                    receipt["fileSha256Before"] = Hash(original);
                    string source = StrictUtf8.GetString(original);
                    string disk = source.Replace("\r\n", "\n");
                    if (source.Contains("\r\n") && disk.Replace("\n", "\r\n") != source)
                        throw new InvalidDataException("Mixed line endings in " + path + " prevent a byte-preserving settings edit.");
                    if (!disk.TrimStart('\uFEFF').StartsWith("%YAML ") || Regex.Matches(disk, @"^--- !u!", RegexOptions.Multiline).Count != 1)
                        throw new InvalidDataException("Expected a single Unity YAML document in " + path);
                    var before = Snapshot(owner);
                    var oldFields = Fields(before);
                    var diskFields = Fields(disk);
                    so.ApplyModifiedProperties();
                    string after = Snapshot(owner);
                    receipt["nativeSha256"] = Hash(StrictUtf8.GetBytes(after));
                    var newFields = Fields(after);
                    if (!oldFields.Keys.SequenceEqual(newFields.Keys))
                        throw new InvalidDataException("Native serialization changed the settings schema.");
                    var requestedFields = new HashSet<string>((requestedPaths ?? Enumerable.Empty<string>())
                        .Select(p => "  " + p.Split('.')[0] + ":"));
                    var expected = new StringBuilder(disk);
                    // Replace from the end, so offsets always refer to the original file.
                    foreach (Match field in YamlField.Matches(disk).Cast<Match>().Reverse())
                    {
                        if (!newFields.TryGetValue(field.Value, out var next)) continue;
                        if (oldFields[field.Value] == next)
                        {
                            if (!requestedFields.Contains(field.Value) || diskFields[field.Value] == next) continue;
                            // An undo can restore a scalar in memory while leaving its last saved value
                            // on disk. A repeat set owns that scalar, never other nested values.
                            if (!requestedPaths.Contains(field.Value.Trim().TrimEnd(':')) ||
                                next.TrimEnd('\n').Contains("\n") || diskFields[field.Value].TrimEnd('\n').Contains("\n"))
                                throw new InvalidDataException("The requested native field differs on disk: " + field.Value.Trim());
                        }
                        else if (diskFields[field.Value] != oldFields[field.Value] && diskFields[field.Value] != next)
                            throw new InvalidDataException("Disk and native preimages differ for " + field.Value.Trim());
                        if (SessionReference.IsMatch(next))
                            throw new InvalidDataException("Unity supplied a session-local reference for " + field.Value.Trim());
                        expected.Remove(field.Index, diskFields[field.Value].Length).Insert(field.Index, next);
                    }
                    if (requestedFields.Any(key => !diskFields.ContainsKey(key) || !newFields.ContainsKey(key)) ||
                        newFields.Any(kv => kv.Value != oldFields[kv.Key] && !diskFields.ContainsKey(kv.Key)))
                        throw new InvalidDataException("A changed native field is absent from the owned settings file.");
                    string output = expected.ToString();
                    if (source.Contains("\r\n")) output = output.Replace("\n", "\r\n");
                    target = StrictUtf8.GetBytes(output);
                    if (!original.SequenceEqual(target))
                    {
                        temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        File.WriteAllBytes(temporary, target);
                        if (!File.ReadAllBytes(path).SequenceEqual(original))
                            throw new IOException("The settings file changed during the edit.");
                        displaced = temporary + ".previous";
                        PersistenceBoundaryForTests?.Invoke(path, false);
                        File.Replace(temporary, path, displaced);
                        replaced = true;
                        if (!File.ReadAllBytes(displaced).SequenceEqual(original))
                            throw new IOException("A concurrent settings edit was displaced during replacement.");
                    }
                    PersistenceBoundaryForTests?.Invoke(path, true);
                    var actual = File.ReadAllBytes(path);
                    receipt["fileSha256After"] = Hash(actual);
                    receipt["persistedFileVerified"] = target.SequenceEqual(actual);
                    receipt["nativeVerified"] = Snapshot(owner) == after;
                    if (!(bool)receipt["persistedFileVerified"] || !(bool)receipt["nativeVerified"])
                        throw new IOException("Post-save native or file readback failed.");
                    receipt["ownerDirtyAfter"] = EditorUtility.IsDirty(owner);
                    CleanTemporary(displaced, receipt);
                    return receipt;
                }
                catch (Exception ex)
                {
                    if (replaced || (displaced != null && File.Exists(displaced)))
                        RestoreDisplacedFile(path, displaced, target, receipt);
                    undo.Revert();
                    receipt["ownerDirtyAfter"] = EditorUtility.IsDirty(owner);
                    try { receipt["nativeSha256AfterRollback"] = Hash(StrictUtf8.GetBytes(Snapshot(owner))); }
                    catch (Exception readbackError) { receipt["nativeRollbackReadbackError"] = readbackError.GetBaseException().Message; }
                    return ToolError.Make(ToolErrorCodes.ToolError, ex.GetBaseException().Message, extra: receipt);
                }
                finally
                {
                    CleanTemporary(temporary, receipt);
                }
            }
        }

        // Move the current file aside before determining whose bytes it contains. File.Move
        // never overwrites a file created by another writer during this recovery interval.
        private static void RestoreDisplacedFile(string path, string displaced, byte[] target, Dictionary<string, object> receipt)
        {
            string current = displaced + ".current";
            try
            {
                File.Move(path, current);
                bool ours = File.ReadAllBytes(current).SequenceEqual(target);
                File.Move(ours ? displaced : current, path);
                receipt["fileState"] = ours ? "restoredDisplacedFile" : "preservedLaterWriter";
                receipt["fileSha256AfterRollback"] = Hash(File.ReadAllBytes(path));
                if (ours) CleanTemporary(current, receipt);
            }
            catch (Exception recoveryError)
            {
                receipt["fileState"] = "recoveryRequired";
                receipt["recoveryError"] = recoveryError.Message;
                // A failed read or a sharing violation must not leave the original name
                // vacant if the latest file can still be put back without overwriting.
                if (!File.Exists(path) && File.Exists(current))
                {
                    try { File.Move(current, path); }
                    catch (IOException) { /* Retain both candidates below. */ }
                    catch (UnauthorizedAccessException) { /* Retain both candidates below. */ }
                }
            }
            var retained = new[] { displaced, current }.Where(File.Exists).ToArray();
            if (retained.Length > 0) receipt["recoveryFiles"] = retained;
        }

        private static void CleanTemporary(string path, Dictionary<string, object> receipt)
        {
            if (path == null) return;
            try { File.Delete(path); }
            catch (IOException) { receipt["retainedTemporaryFile"] = path; }
            catch (UnauthorizedAccessException) { receipt["retainedTemporaryFile"] = path; }
        }

        private static IEnumerable<GameObject> OpenSceneObjects()
        {
            for (var s = 0; s < SceneManager.sceneCount; s++)
            {
                var scene = SceneManager.GetSceneAt(s);
                if (!scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects())
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                        yield return t.gameObject;
            }
        }

        private static Dictionary<string, object> Usage(IEnumerable<GameObject> users)
        {
            var list = users.ToList();
            return new Dictionary<string, object>
            {
                { "count", list.Count },
                { "sample", list.Take(MaxUsageSamples).Select(g => (object)ObjectRefResolver.HierarchyPath(g)).ToList() },
                { "scope", "open scenes only (prefab assets and closed scenes are not scanned)" }
            };
        }

        // ─── Tags ───────────────────────────────────────────────

        internal static bool IsBuiltinTag(string tag) => BuiltinTags.Contains(tag, StringComparer.Ordinal);

        private static object ListTags()
        {
            var tags = InternalEditorUtility.tags ?? Array.Empty<string>();
            return new Dictionary<string, object>
            {
                { "tags", tags.Select(t => (object)new Dictionary<string, object> { { "name", t }, { "builtin", IsBuiltinTag(t) } }).ToList() },
                { "count", tags.Length },
                { "customCount", tags.Count(t => !IsBuiltinTag(t)) }
            };
        }

        /// <summary>Pure tag-name validation (null when valid).</summary>
        internal static string ValidateTagName(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "'name' (the tag) is required and must not be blank.";
            if (tag.Trim() != tag) return "Tag names must not start or end with whitespace.";
            return null;
        }

        private static object AddTag(Dictionary<string, object> args)
        {
            var tag = ToolRegistry.GetString(args, "name");
            var invalid = ValidateTagName(tag);
            if (invalid != null) return ToolError.InvalidArgs(invalid);

            var existing = InternalEditorUtility.tags ?? Array.Empty<string>();
            if (existing.Contains(tag, StringComparer.Ordinal))
                return new Dictionary<string, object> { { "tag", tag }, { "added", false }, { "alreadyExisted", true }, { "builtin", IsBuiltinTag(tag) } };

            var caseTwin = existing.FirstOrDefault(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
            var gate = MutationGate.Check(args, "add_tag", $"add tag '{tag}' to ProjectSettings/TagManager.asset", requiresConfirm: false,
                preview: () => new Dictionary<string, object> { { "tag", tag }, { "alreadyExisted", false } });
            if (gate != null) return gate;

            if (!TryTagManager(out var so, out var err)) return err;
            var tags = so.FindProperty("tags");
            tags.InsertArrayElementAtIndex(tags.arraySize);
            tags.GetArrayElementAtIndex(tags.arraySize - 1).stringValue = tag;
            var persistence = ApplySettings(so, FindCategory("tags"), "MCP add tag " + tag);
            if (ToolError.IsError(persistence, out _)) return persistence;

            var result = new Dictionary<string, object> { { "tag", tag }, { "added", true }, { "alreadyExisted", false }, { "persistence", persistence }, { "saved", true } };
            if (caseTwin != null) result["warning"] = $"A tag differing only in case already exists ('{caseTwin}'); tags are case-sensitive.";
            return result;
        }

        private static object RemoveTag(Dictionary<string, object> args)
        {
            var tag = ToolRegistry.GetString(args, "name");
            if (string.IsNullOrEmpty(tag)) return ToolError.InvalidArgs("'name' (the tag to remove) is required.");
            if (IsBuiltinTag(tag)) return ToolError.NotSupported($"'{tag}' is a builtin Unity tag and cannot be removed.");

            if (!TryTagManager(out var so, out var err)) return err;
            var tags = so.FindProperty("tags");
            var index = -1;
            var custom = new List<string>();
            for (var i = 0; i < tags.arraySize; i++)
            {
                var t = tags.GetArrayElementAtIndex(i).stringValue;
                custom.Add(t);
                if (index < 0 && string.Equals(t, tag, StringComparison.Ordinal)) index = i;
            }
            if (index < 0)
            {
                var s = StringSuggest.Closest(tag, custom);
                var nf = ToolError.NotFound($"Tag '{tag}'", null, (s != null ? $"Did you mean '{s}'? " : "") + "list_tags shows the project's tags.");
                if (s != null) nf["didYouMean"] = s;
                return nf;
            }

            var usage = Usage(OpenSceneObjects().Where(g => SafeTag(g) == tag));
            var gate = MutationGate.Check(args, "remove_tag", $"remove tag '{tag}' from ProjectSettings/TagManager.asset ({usage["count"]} object(s) in open scenes use it)", requiresConfirm: true,
                preview: () => new Dictionary<string, object> { { "tag", tag }, { "objectsUsingTag", usage } });
            if (gate != null) return gate;

            tags.DeleteArrayElementAtIndex(index);
            var persistence = ApplySettings(so, FindCategory("tags"), "MCP remove tag " + tag);
            if (ToolError.IsError(persistence, out _)) return persistence;

            var result = new Dictionary<string, object> { { "tag", tag }, { "removed", true }, { "objectsUsingTag", usage }, { "persistence", persistence }, { "saved", true } };
            if ((int)usage["count"] > 0)
                result["warning"] = $"{usage["count"]} object(s) in the open scenes still carry tag '{tag}'; Unity reports them as using an undefined tag until retagged.";
            return result;
        }

        private static string SafeTag(GameObject go)
        {
            try { return go.tag; } catch { return null; }
        }

        // ─── Layers ─────────────────────────────────────────────

        /// <summary>Layers Unity reserves (0 Default, 1 TransparentFX, 2 Ignore Raycast, 4 Water, 5 UI); 3, 6, 7 are user layers.</summary>
        internal static bool IsBuiltinLayer(int index) => index == 0 || index == 1 || index == 2 || index == 4 || index == 5;

        internal static string[] ReadLayerNames(SerializedObject so)
        {
            var names = new string[LayerCount];
            var layers = so.FindProperty("layers");
            for (var i = 0; i < LayerCount; i++)
                names[i] = layers != null && i < layers.arraySize ? layers.GetArrayElementAtIndex(i).stringValue ?? "" : LayerMask.LayerToName(i);
            return names;
        }

        /// <summary>First empty user slot at or above <paramref name="from"/>, or -1.</summary>
        internal static int FirstFreeLayer(string[] names, int from = FirstAddLayerSlot)
        {
            for (var i = Math.Max(0, from); i < names.Length; i++)
                if (!IsBuiltinLayer(i) && string.IsNullOrEmpty(names[i])) return i;
            return -1;
        }

        private static object ListLayers()
        {
            if (!TryTagManager(out var so, out var err)) return err;
            var names = ReadLayerNames(so);
            var list = new List<object>();
            for (var i = 0; i < LayerCount; i++)
                list.Add(new Dictionary<string, object>
                {
                    { "index", i },
                    { "name", names[i] },
                    { "builtin", IsBuiltinLayer(i) },
                    { "empty", string.IsNullOrEmpty(names[i]) }
                });
            return new Dictionary<string, object>
            {
                { "layers", list },
                { "count", LayerCount },
                { "used", names.Count(n => !string.IsNullOrEmpty(n)) },
                { "nextFree", FirstFreeLayer(names) }
            };
        }

        private static object SetLayer(Dictionary<string, object> args, bool add)
        {
            var action = add ? "add_layer" : "set_layer";
            var name = ToolRegistry.GetString(args, "name");
            if (string.IsNullOrWhiteSpace(name) || name.Trim() != name)
                return ToolError.InvalidArgs("'name' is required (non-blank, no leading/trailing whitespace)." + (add ? "" : " To clear a layer use remove_layer."));

            if (!TryTagManager(out var so, out var err)) return err;
            var names = ReadLayerNames(so);
            var existingIndex = Array.FindIndex(names, n => string.Equals(n, name, StringComparison.Ordinal));

            int index;
            if (add)
            {
                if (existingIndex >= 0)
                    return new Dictionary<string, object> { { "layer", name }, { "index", existingIndex }, { "added", false }, { "alreadyExisted", true } };
                index = FirstFreeLayer(names);
                if (index < 0)
                    return ToolError.Make(ToolErrorCodes.ToolError, "No free user layer slot (8–31) left.",
                        "Free a slot with remove_layer, or use set_layer with an explicit index (3, 6 and 7 are user slots too).", false);
            }
            else
            {
                if (!args.ContainsKey("index")) return ToolError.InvalidArgs("'index' (0–31) is required for set_layer; use add_layer to pick the first free slot.");
                index = ToolRegistry.GetInt(args, "index", -1);
                if (index < 0 || index >= LayerCount) return ToolError.InvalidArgs($"'index' must be 0–31 (got {index}).");
                if (IsBuiltinLayer(index))
                    return ToolError.NotSupported($"Layer {index} ('{names[index]}') is a builtin Unity layer and cannot be renamed.",
                        "Use a user layer: 3, 6, 7 or 8–31 (add_layer picks the first free one).");
                if (existingIndex >= 0 && existingIndex != index)
                    return ToolError.InvalidArgs($"Layer name '{name}' is already used by layer {existingIndex}; layer names must be unique.");
                if (existingIndex == index)
                    return new Dictionary<string, object> { { "layer", name }, { "index", index }, { "changed", false }, { "note", "Layer already has this name." } };
            }

            var previous = names[index];
            var overwrite = !add && !string.IsNullOrEmpty(previous);
            Dictionary<string, object> usage = overwrite ? Usage(OpenSceneObjects().Where(g => g.layer == index)) : null;
            var description = overwrite
                ? $"rename layer {index} from '{previous}' to '{name}' ({usage["count"]} object(s) in open scenes are on it)"
                : $"name layer {index} '{name}'";
            var gate = MutationGate.Check(args, action, description, requiresConfirm: overwrite,
                preview: () =>
                {
                    var p = new Dictionary<string, object> { { "index", index }, { "name", name }, { "previousName", previous } };
                    if (usage != null) p["objectsOnLayer"] = usage;
                    return p;
                });
            if (gate != null) return gate;

            so.FindProperty("layers").GetArrayElementAtIndex(index).stringValue = name;
            var persistence = ApplySettings(so, FindCategory("tags"), $"MCP {action} {index} {name}");
            if (ToolError.IsError(persistence, out _)) return persistence;

            var result = new Dictionary<string, object> { { "layer", name }, { "index", index }, { "previousName", previous }, { "persistence", persistence }, { "saved", true } };
            if (add) { result["added"] = true; result["alreadyExisted"] = false; }
            else result["changed"] = true;
            if (usage != null) result["objectsOnLayer"] = usage;
            return result;
        }

        private static object RemoveLayer(Dictionary<string, object> args)
        {
            if (!TryTagManager(out var so, out var err)) return err;
            var names = ReadLayerNames(so);

            int index;
            var name = ToolRegistry.GetString(args, "name");
            if (args.ContainsKey("index"))
            {
                index = ToolRegistry.GetInt(args, "index", -1);
                if (index < 0 || index >= LayerCount) return ToolError.InvalidArgs($"'index' must be 0–31 (got {index}).");
            }
            else if (!string.IsNullOrEmpty(name))
            {
                index = Array.FindIndex(names, n => string.Equals(n, name, StringComparison.Ordinal));
                if (index < 0)
                {
                    var s = StringSuggest.Closest(name, names.Where(n => !string.IsNullOrEmpty(n)));
                    var nf = ToolError.NotFound($"Layer '{name}'", null, (s != null ? $"Did you mean '{s}'? " : "") + "list_layers shows all 32 slots.");
                    if (s != null) nf["didYouMean"] = s;
                    return nf;
                }
            }
            else return ToolError.InvalidArgs("remove_layer needs 'index' or 'name'.");

            if (IsBuiltinLayer(index))
                return ToolError.NotSupported($"Layer {index} ('{names[index]}') is a builtin Unity layer and cannot be removed.");
            if (string.IsNullOrEmpty(names[index]))
                return new Dictionary<string, object> { { "index", index }, { "removed", false }, { "alreadyEmpty", true } };

            var layerName = names[index];
            var usage = Usage(OpenSceneObjects().Where(g => g.layer == index));
            var gate = MutationGate.Check(args, "remove_layer", $"clear layer {index} ('{layerName}') ({usage["count"]} object(s) in open scenes are on it)", requiresConfirm: true,
                preview: () => new Dictionary<string, object> { { "index", index }, { "name", layerName }, { "objectsOnLayer", usage } });
            if (gate != null) return gate;

            so.FindProperty("layers").GetArrayElementAtIndex(index).stringValue = "";
            var persistence = ApplySettings(so, FindCategory("tags"), $"MCP remove layer {index} {layerName}");
            if (ToolError.IsError(persistence, out _)) return persistence;

            var result = new Dictionary<string, object> { { "index", index }, { "name", layerName }, { "removed", true }, { "objectsOnLayer", usage }, { "persistence", persistence }, { "saved", true } };
            if ((int)usage["count"] > 0)
                result["warning"] = $"{usage["count"]} object(s) in the open scenes are still on layer {index}, which is now unnamed; physics/camera masks that referenced it keep the bit.";
            return result;
        }

        // ─── Sorting layers ─────────────────────────────────────

        private sealed class SortingEntry
        {
            public int Order;
            public string Name;
            public long UniqueId;
            public bool Locked;
        }

        private static List<SortingEntry> ReadSortingLayers(SerializedProperty array)
        {
            var list = new List<SortingEntry>();
            for (var i = 0; i < array.arraySize; i++)
            {
                var el = array.GetArrayElementAtIndex(i);
                var idProp = el.FindPropertyRelative("uniqueID");
                var lockedProp = el.FindPropertyRelative("locked");
                list.Add(new SortingEntry
                {
                    Order = i,
                    Name = el.FindPropertyRelative("name")?.stringValue ?? "",
                    // uniqueID is a uint on disk; longValue keeps it unsigned on every version.
                    UniqueId = idProp != null ? idProp.longValue & 0xFFFFFFFFL : 0,
                    Locked = lockedProp != null && (lockedProp.propertyType == SerializedPropertyType.Boolean ? lockedProp.boolValue : lockedProp.intValue != 0)
                });
            }
            return list;
        }

        /// <summary>
        /// A fresh sorting-layer id. Unity's TagManager gives each new sorting
        /// layer a random non-zero 32-bit id that is unique among the existing
        /// layers (0 is reserved for "Default"); we do the same, restricted to
        /// the positive int range so the value round-trips through
        /// SerializedProperty.intValue on every supported version.
        /// </summary>
        internal static int NewSortingLayerId(ICollection<long> existing, System.Random random = null)
        {
            random = random ?? new System.Random();
            for (var attempt = 0; attempt < 1000; attempt++)
            {
                var id = random.Next(1, int.MaxValue);
                if (!existing.Contains(id)) return id;
            }
            throw new InvalidOperationException("Could not generate a unique sorting layer id.");
        }

        private static object ListSortingLayers()
        {
            if (!TryTagManager(out var so, out var err)) return err;
            var array = so.FindProperty("m_SortingLayers");
            if (array == null) return ToolError.NotSupported("This Unity version's TagManager has no m_SortingLayers.");
            var entries = ReadSortingLayers(array);
            return new Dictionary<string, object>
            {
                { "sortingLayers", entries.Select(e => (object)new Dictionary<string, object>
                    {
                        { "order", e.Order }, { "name", e.Name }, { "uniqueID", e.UniqueId }, { "locked", e.Locked }
                    }).ToList() },
                { "count", entries.Count },
                { "note", "Renderers draw sorting layers in this order (later = on top)." }
            };
        }

        private static object AddSortingLayer(Dictionary<string, object> args)
        {
            var name = ToolRegistry.GetString(args, "name");
            if (string.IsNullOrWhiteSpace(name) || name.Trim() != name)
                return ToolError.InvalidArgs("'name' is required (non-blank, no leading/trailing whitespace).");

            if (!TryTagManager(out var so, out var err)) return err;
            var array = so.FindProperty("m_SortingLayers");
            if (array == null) return ToolError.NotSupported("This Unity version's TagManager has no m_SortingLayers.");
            var entries = ReadSortingLayers(array);
            var existing = entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
            if (existing != null)
                return new Dictionary<string, object> { { "sortingLayer", name }, { "uniqueID", existing.UniqueId }, { "order", existing.Order }, { "added", false }, { "alreadyExisted", true } };

            var gate = MutationGate.Check(args, "add_sorting_layer", $"append sorting layer '{name}' (drawn on top of the existing {entries.Count})", requiresConfirm: false,
                preview: () => new Dictionary<string, object> { { "sortingLayer", name }, { "order", entries.Count } });
            if (gate != null) return gate;

            var id = NewSortingLayerId(entries.Select(e => e.UniqueId).ToList());
            array.InsertArrayElementAtIndex(array.arraySize);
            var el = array.GetArrayElementAtIndex(array.arraySize - 1);
            el.FindPropertyRelative("name").stringValue = name;
            var idProp = el.FindPropertyRelative("uniqueID");
            if (idProp != null) idProp.longValue = id;
            var lockedProp = el.FindPropertyRelative("locked");
            if (lockedProp != null)
            {
                if (lockedProp.propertyType == SerializedPropertyType.Boolean) lockedProp.boolValue = false;
                else lockedProp.intValue = 0;
            }
            var persistence = ApplySettings(so, FindCategory("tags"), "MCP add sorting layer " + name);
            if (ToolError.IsError(persistence, out _)) return persistence;

            return new Dictionary<string, object> { { "sortingLayer", name }, { "uniqueID", (long)id }, { "order", entries.Count }, { "added", true }, { "alreadyExisted", false }, { "persistence", persistence }, { "saved", true } };
        }

        private static object RemoveSortingLayer(Dictionary<string, object> args)
        {
            var name = ToolRegistry.GetString(args, "name");
            if (string.IsNullOrEmpty(name)) return ToolError.InvalidArgs("'name' (the sorting layer to remove) is required.");

            if (!TryTagManager(out var so, out var err)) return err;
            var array = so.FindProperty("m_SortingLayers");
            if (array == null) return ToolError.NotSupported("This Unity version's TagManager has no m_SortingLayers.");
            var entries = ReadSortingLayers(array);
            var entry = entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
            if (entry == null)
            {
                var s = StringSuggest.Closest(name, entries.Select(e => e.Name));
                var nf = ToolError.NotFound($"Sorting layer '{name}'", null, (s != null ? $"Did you mean '{s}'? " : "") + "list_sorting_layers shows them.");
                if (s != null) nf["didYouMean"] = s;
                return nf;
            }
            if (entry.UniqueId == 0)
                return ToolError.NotSupported("The 'Default' sorting layer (uniqueID 0) cannot be removed.");

            var renderers = OpenSceneObjects()
                .Where(g => g.TryGetComponent<Renderer>(out var r) && (r.sortingLayerID & 0xFFFFFFFFL) == entry.UniqueId);
            var usage = Usage(renderers);
            var gate = MutationGate.Check(args, "remove_sorting_layer", $"remove sorting layer '{name}' ({usage["count"]} renderer(s) in open scenes use it)", requiresConfirm: true,
                preview: () => new Dictionary<string, object> { { "sortingLayer", name }, { "uniqueID", entry.UniqueId }, { "renderersUsingLayer", usage } });
            if (gate != null) return gate;

            array.DeleteArrayElementAtIndex(entry.Order);
            var persistence = ApplySettings(so, FindCategory("tags"), "MCP remove sorting layer " + name);
            if (ToolError.IsError(persistence, out _)) return persistence;

            var result = new Dictionary<string, object> { { "sortingLayer", name }, { "uniqueID", entry.UniqueId }, { "removed", true }, { "renderersUsingLayer", usage }, { "persistence", persistence }, { "saved", true } };
            if ((int)usage["count"] > 0)
                result["warning"] = $"{usage["count"]} renderer(s) in the open scenes still reference sorting layer '{name}' and will fall back to Default.";
            return result;
        }
    }
}

#endif
