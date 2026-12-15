#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
#if UNITY_MCP_HAS_INPUTSYSTEM
using UnityEngine.InputSystem;
#endif
using UnityEditor;
using UnityEditor.Presets;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Items = System.Collections.Generic.List<object>;
using Plan = UnityMCP.SceneAuthoringPlan;

namespace UnityMCP
{
    internal static class InputActionsTools
    {
#if UNITY_MCP_HAS_INPUTSYSTEM
        internal static Type AssetType => typeof(InputActionAsset);
#else
        internal static Type AssetType => null;
#endif
        static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        const string ImporterName = "UnityEngine.InputSystem.Editor.InputActionImporter";
        const string GenerateWrapper = "m_GenerateWrapperCode";
        const int MaxBytes = 1024 * 1024;

        [MCPTool("manage_input_actions", Description = "Author Input System actions.",
            Details = "Query or validate a .inputactions asset. Preview ordered edits, then repeat with apply and expectedPlanHash. Map/action selectors accept names or IDs. Composite parts are ordered {name,path} rows. Collisions compare exact paths per map and overlapping groups. Apply checkpoints and verifies the imported asset.",
            Tags = new[] { "input", "assets" }, StrictParameters = true)]
        [MCPParam("action", EnumValues = new[] { "query", "validate", "preview", "apply" })]
        [MCPParam("path", Required = true, Description = "Assets/ path ending in .inputactions.")]
        [MCPParam("map", Description = "Optional map selector for query.")]
        [MCPParam("edits", Type = "array", ItemType = "object", Description = "1–64 edits. op=add_map(name), add_action(map,name,type?,expectedControlType?), add_binding(map,action,path,groups?), add_composite(map,action,path,parts,groups?), rebind(map,id,path).")]
        [MCPParam("expectedPlanHash", Description = "Reviewed preview hash for apply.")]
        internal static object Run(Map args)
        {
            if (AssetType == null) return ToolError.NotSupported("Install com.unity.inputsystem 1.7 or newer to use Input System assets.");
            try
            {
                string mode = ToolRegistry.GetString(args, "action", "query");
                bool editing = mode == "preview" || mode == "apply";
                Require(editing || mode == "query" || mode == "validate", "Unknown action.");
                Require(!editing || Plan.Stable, "Input asset edits require stable Edit mode.");
                Require(editing || !args.ContainsKey("edits"), "Use preview or apply with edits.");
                Require(!args.ContainsKey("map") || mode == "query", "map only filters query.");
                string path = Text(args, "path");
                Require(path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".inputactions", StringComparison.OrdinalIgnoreCase)
                    && !path.Contains("\\") && !ProjectPathResolver.HasDotSegments(path)
                    && path.Split('/').All(s => s.Length > 0 && !s.EndsWith(".", StringComparison.Ordinal) && s == s.TrimEnd()
                        && s.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !s.Contains(":")), "Provide a canonical Assets/*.inputactions path.");
                Require(ProjectPathResolver.TryResolveAssetsPath(path.Substring(7), false, out var full, out var reason), reason);
                Require(ProjectPathResolver.ToAssetPath(full) == path, "Use a canonical asset path.");
                if (editing)
                {
                    Require(ProjectPathResolver.TryResolveAuthoringPath(path, false, out _, out reason), reason);
                    Require(ProjectPathResolver.TryResolveAuthoringPath(path + ".meta", false, out _, out reason), reason);
                }
                bool exists = File.Exists(full);
                Require(exists || editing, "Input action asset does not exist.");
                Require(Directory.Exists(Path.GetDirectoryName(full)) && !Directory.Exists(full), "Select an existing asset folder.");
                Require(!Directory.Exists(full + ".meta") && (exists || !File.Exists(full + ".meta")), "A metadata file already occupies this path.");
                string name = Path.GetFileNameWithoutExtension(path);
                byte[] original = exists ? Read(full) : null;
                bool bom = original != null && original.Take(3).SequenceEqual(Encoding.UTF8.GetPreamble());
                string source = exists ? Utf8.GetString(original, bom ? 3 : 0, original.Length - (bom ? 3 : 0))
                    : "{\n    \"name\": " + MiniJSON.Serialize(name) + ",\n    \"maps\": [],\n    \"controlSchemes\": []\n}\n";
                var doc = new Source(source);
                var maps = Rows(doc.Root, "maps");
                if (mode == "query")
                {
                    object selected = args.ContainsKey("map") ? new Items { Select(maps, Text(args, "map"), "map") } : maps;
                    return new Map { ["path"] = path, ["maps"] = selected, ["controlSchemes"] = doc.Root.TryGetValue("controlSchemes", out var schemes) ? schemes : new Items() };
                }
                var existing = Inspect(maps);
                if (mode == "validate")
                {
                    NativeJson(source);
                    return new Map { ["path"] = path, ["valid"] = existing.Count == 0, ["collisions"] = existing.Values.ToList() };
                }
                Require(Text(doc.Root, "name") == name, "Match the JSON asset name to its filename before editing.");
                if (exists)
                {
                    var importer = AssetImporter.GetAtPath(path);
                    Require(importer != null && importer.GetType().Name == "InputActionImporter", "Import the asset with the Input System importer first.");
                    var wrapper = new SerializedObject(importer).FindProperty(GenerateWrapper);
                    Require(wrapper != null && !wrapper.boolValue, "Disable Generate C# Class before a reviewed single-file edit.");
                    Require(!ProjectSettingsEditing(path), "Close the project-wide Input Actions page in Project Settings before editing this asset.");
                    Require(!Resources.FindObjectsOfTypeAll<EditorWindow>().Any(w => IsOpenEditor(w, AssetDatabase.AssetPathToGUID(path))),
                        "Save and close this asset's Input Actions editor before editing.");
                }
                else
                {
                    foreach (var presetType in Preset.GetAllDefaultTypes().Where(IsInputImporter))
                        CheckDefaultPresets(Preset.GetDefaultPresetsForType(presetType));
                }
                string seed = path + "|" + (exists ? Hash(original) : "new");
                var changes = new Items();
                int serial = 0;
                string NextId()
                {
                    using (var sha = SHA256.Create())
                        return new Guid(sha.ComputeHash(Utf8.GetBytes(seed + "|" + (++serial).ToString(System.Globalization.CultureInfo.InvariantCulture))).Take(16).ToArray()).ToString();
                }
                foreach (var raw in Plan.List(args, "edits", 1, 64))
                    changes.Add(Edit(raw, maps, NextId));
                var conflicts = Inspect(maps).Where(pair => !existing.ContainsKey(pair.Key)).Select(pair => pair.Value).ToList();
                if (conflicts.Count > 0) return ToolError.Make("BINDING_COLLISION", "The edits introduce overlapping bindings.", extra: new Map { ["collisions"] = conflicts });
                string changed = doc.Render();
                Require(changed != source, "The edits already match the source.");
                string expectedNative = NativeJson(changed);
                byte[] bytes = Utf8.GetBytes(exists ? changed : expectedNative + "\n");
                if (bom) bytes = Encoding.UTF8.GetPreamble().Concat(bytes).ToArray();
                Require(bytes.Length <= MaxBytes, "Result exceeds the 1 MiB asset limit.");
                var before = new Map { [path] = exists ? Hash(original) : null, [path + ".meta"] = File.Exists(full + ".meta") ? Hash(Read(full + ".meta")) : null };
                var plan = new Map { ["path"] = path, ["before"] = before, ["afterSha256"] = Hash(bytes), ["changes"] = changes };
                return ReviewedAssetOutput.Review(args, plan, mode == "apply", report => Apply(path, full, before, bytes, expectedNative, report, ImportedJson));
            }
            catch (Exception ex) { return ToolError.InvalidArgs(ex.GetBaseException().Message); }
        }

        internal static bool IsInputImporter(PresetType type) => type.GetManagedTypeName() == ImporterName;

        internal static void CheckDefaultPresets(IEnumerable<DefaultPreset> defaults)
        {
            foreach (var entry in defaults)
            {
                if (!entry.enabled) continue;
                var preset = entry.preset;
                Require(preset && preset.IsValid(), "Resolve the missing or invalid default Input Action Importer preset before creating this asset.");
                if (preset.excludedProperties.Contains(GenerateWrapper)) continue;
                var settings = preset.PropertyModifications.Where(p => p.propertyPath == GenerateWrapper).ToArray();
                Require(settings.Length == 1 && (settings[0].value == "0" || Names.Equals(settings[0].value, "false")),
                    "A default Input Action Importer preset may enable Generate C# Class. Disable or exclude wrapper generation in the preset before creating this asset.");
            }
        }

        static bool ProjectSettingsEditing(string path)
        {
            var assembly = AssetType.Assembly;
            var provider = assembly.GetType("UnityEngine.InputSystem.Editor.InputActionsEditorSettingsProvider");
            var active = provider?.GetProperty("IsInputActionsPageActive", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (!Equals(active?.GetValue(null), true)) return false;
            var projectActions = assembly.GetType("UnityEngine.InputSystem.InputSystem")?.GetProperty("actions", BindingFlags.Public | BindingFlags.Static);
            return projectActions == null || AssetDatabase.GetAssetPath(projectActions.GetValue(null) as UnityEngine.Object) == path;
        }
        static bool IsOpenEditor(EditorWindow window, string guid)
        {
            var t = window.GetType();
            if (t.Namespace != "UnityEngine.InputSystem.Editor" || !t.Name.Contains("Action") || !t.Name.Contains("Editor")) return false;
            var field = new SerializedObject(window).FindProperty("m_AssetGUID");
            return field == null || Names.Equals(field.stringValue, guid);
        }

        static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        static byte[] Read(string path)
        {
            Require(new FileInfo(path).Length <= MaxBytes, "Input action files and metadata must fit in 1 MiB.");
            return File.ReadAllBytes(path);
        }

        static void Require(bool ok, string why) { if (!ok) throw new ArgumentException(why); }
        static string Text(Map row, string key, string fallback = null)
        {
            if (!row.TryGetValue(key, out var raw) && fallback != null) return fallback;
            Require(raw is string, key + " requires a string.");
            return (string)raw;
        }

        static Items Rows(Map obj, string key)
        {
            Require(obj.TryGetValue(key, out var value) && value is Items rows && rows.All(x => x is Map), "Expected an array of objects in " + key + ".");
            return (Items)value;
        }

        static Map Select(Items rows, string selector, string kind)
        {
            var matches = rows.Cast<Map>().Where(r => Names.Equals(Text(r, "name", ""), selector) || Names.Equals(Text(r, "id"), selector)).ToList();
            Require(selector.Length > 0 && matches.Count == 1, "Expected one " + kind + " named or identified by '" + selector + "'.");
            return matches[0];
        }

        static string Control(Map row)
        {
            var path = Text(row, "path");
            int end = path.IndexOf(">/", StringComparison.Ordinal);
            Require(path.StartsWith("<", StringComparison.Ordinal) && end > 1 && end + 2 < path.Length && path.Length <= 256 && !path.Any(char.IsControl),
                "Use a control path such as <Keyboard>/space.");
            return path;
        }

        static Map Edit(object raw, Items maps, Func<string> nextId)
        {
            var edit = raw as Map;
            Require(edit != null, "Each edit must be an object.");
            string op = Text(edit, "op");
            if (op == "add_map")
            {
                Plan.Fields(edit, op, "op", "name");
                var row = new Map { ["name"] = Plan.Name(Text(edit, "name"), "name"), ["id"] = nextId(), ["actions"] = new Items(), ["bindings"] = new Items() };
                maps.Add(row);
                return new Map { ["op"] = op, ["map"] = row["name"], ["id"] = row["id"] };
            }
            var map = Select(maps, Text(edit, "map"), "map");
            var actions = Rows(map, "actions");
            var bindings = Rows(map, "bindings");
            var change = new Map { ["op"] = op, ["map"] = map["name"] };
            if (op == "add_action")
            {
                Plan.Fields(edit, op, "op", "map", "name", "type", "expectedControlType");
                string type = Text(edit, "type", "Button");
                Require(type == "Button" || type == "Value" || type == "PassThrough", "Choose Button, Value or PassThrough.");
                var row = new Map { ["name"] = Plan.Name(Text(edit, "name"), "name"), ["id"] = nextId(), ["type"] = type,
                    ["expectedControlType"] = Text(edit, "expectedControlType", ""), ["initialStateCheck"] = type == "Value" };
                actions.Add(row);
                change["action"] = row;
                return change;
            }
            if (op == "rebind")
            {
                Plan.Fields(edit, op, "op", "map", "id", "path");
                var binding = bindings.Cast<Map>().SingleOrDefault(b => Names.Equals(Text(b, "id"), Text(edit, "id")));
                Require(binding != null && !Flag(binding, "isComposite"), "Choose a regular binding or composite part by binding ID.");
                change["id"] = binding["id"];
                change["before"] = binding["path"];
                change["after"] = binding["path"] = Control(edit);
                return change;
            }
            Require(op == "add_binding" || op == "add_composite", "Unknown edit op: " + op);
            bool composite = op == "add_composite";
            if (composite) Plan.Fields(edit, op, "op", "map", "action", "path", "groups", "parts");
            else Plan.Fields(edit, op, "op", "map", "action", "path", "groups");
            var action = Select(actions, Text(edit, "action"), "action");
            string groups = Text(edit, "groups", "");
            Require(groups.Length <= 256 && (groups.Length == 0 || groups.Split(';').All(g => g.Length > 0 && g == g.Trim() && !g.Any(char.IsControl))),
                "groups requires semicolon-separated binding groups.");
            var added = new Items();
            void Bind(string name, string path, bool root, bool part)
            {
                var binding = new Map { ["name"] = name, ["id"] = nextId(), ["path"] = path, ["groups"] = root ? "" : groups,
                    ["action"] = action["name"], ["isComposite"] = root, ["isPartOfComposite"] = part };
                bindings.Add(binding);
                added.Add(binding);
            }
            if (composite)
            {
                string path = Text(edit, "path");
#if UNITY_MCP_HAS_INPUTSYSTEM
                var compositeType = InputSystem.TryGetBindingComposite(path);
#else
                Type compositeType = null;
#endif
                Require(compositeType != null, "Use a registered composite name, such as 2DVector.");
                Bind(path, path, true, false);
                foreach (var item in Plan.List(edit, "parts", 1, 32))
                {
                    var part = Plan.Fields(item, "part", "name", "path");
                    string name = Text(part, "name");
                    var field = compositeType.GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    Require(field != null && field.GetCustomAttributesData().Any(a => a.AttributeType.FullName == "UnityEngine.InputSystem.Layouts.InputControlAttribute"), "Unknown composite part: " + name);
                    Bind(name, Control(part), false, true);
                }
            }
            else Bind("", Control(edit), false, false);
            change["bindings"] = added;
            return change;
        }

        static bool Flag(Map row, string key)
        {
            if (!row.TryGetValue(key, out var value)) return false;
            Require(value is bool, key + " requires a boolean.");
            return (bool)value;
        }

        static Dictionary<string, Map> Inspect(Items maps)
        {
            var conflicts = new Dictionary<string, Map>();
            var ids = new HashSet<Guid>();
            void Identity(Map row)
            {
                Require(Guid.TryParse(Text(row, "id"), out var id) && id != Guid.Empty && ids.Add(id), "Missing, invalid or duplicate ID.");
            }
            var mapNames = new HashSet<string>(Names);
            foreach (Map map in maps)
            {
                Identity(map);
                Require(mapNames.Add(Text(map, "name")), "Duplicate map name: " + map["name"]);
                var actions = Rows(map, "actions");
                var names = new HashSet<string>(Names);
                foreach (Map action in actions)
                {
                    Identity(action);
                    Require(names.Add(Text(action, "name")), "Duplicate action name in " + map["name"] + ": " + action["name"]);
                    Require(!action.ContainsKey("bindings"), "Move inline bindings into the map bindings array before editing.");
                }
                string parentAction = null;
                bool needsPart = false;
                var byPath = new Dictionary<string, List<Map>>(Names);
                foreach (Map binding in Rows(map, "bindings"))
                {
                    Identity(binding);
                    var owner = Select(actions, Text(binding, "action"), "binding action");
                    var path = Text(binding, "path");
                    bool root = Flag(binding, "isComposite"), part = Flag(binding, "isPartOfComposite");
                    Require(!part || (!root && Equals(parentAction, owner["id"])), "Composite part must follow its parent for the same action.");
                    Require(!needsPart || part, "A composite must be followed by at least one part.");
                    needsPart = root;
                    if (!part) parentAction = root ? (string)owner["id"] : null;
                    if (root || path.Length == 0) continue;
                    if (!byPath.TryGetValue(path, out var others)) byPath[path] = others = new List<Map>();
                    var groups = Text(binding, "groups", "");
                    foreach (var other in others)
                    {
                        string otherGroups = Text(other, "groups", "");
                        if (groups.Length != 0 && otherGroups.Length != 0 && !groups.Split(';').Intersect(otherGroups.Split(';'), Names).Any()) continue;
                        Require(conflicts.Count < 256, "More than 256 overlapping bindings. Narrow the asset before editing.");
                        string key = MiniJSON.Serialize(new[] { Text(other, "id"), Text(binding, "id"), path.ToLowerInvariant() });
                        conflicts[key] = new Map { ["map"] = map["name"], ["path"] = path, ["bindings"] = new[] { other["id"], binding["id"] },
                            ["actions"] = new[] { other["action"], binding["action"] }, ["groups"] = new[] { otherGroups, groups } };
                    }
                    others.Add(binding);
                }
                Require(!needsPart, "A composite must be followed by at least one part.");
            }
            return conflicts;
        }

        static string NativeJson(string json)
        {
#if UNITY_MCP_HAS_INPUTSYSTEM
            var asset = ScriptableObject.CreateInstance<InputActionAsset>();
            try
            {
                asset.LoadFromJson(json);
                return asset.ToJson();
            }
            finally { UnityEngine.Object.DestroyImmediate(asset); }
#else
            throw new NotSupportedException();
#endif
        }

        static string ImportedJson(string path)
        {
#if UNITY_MCP_HAS_INPUTSYSTEM
            var asset = AssetDatabase.LoadAssetAtPath<InputActionAsset>(path);
            return asset ? asset.ToJson() : null;
#else
            return null;
#endif
        }

        // Even when a scripted import produces no main object Unity may register a GUID.
        // Match it to the metadata on disk before allowing a failed creation to remove that file.
        static string NewMetadataHash(string path)
        {
            if (!ProjectPathResolver.TryResolveAuthoringPath(path + ".meta", false, out var full, out _) || !File.Exists(full)) return null;
            var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (!Guid.TryParseExact(guid, "N", out _) || AssetDatabase.GUIDToAssetPath(guid) != path) return null;
            var bytes = Read(full);
            var expected = "guid: " + guid;
            return Utf8.GetString(bytes).Split('\n').Any(line => Names.Equals(line.TrimEnd('\r'), expected)) ? Hash(bytes) : null;
        }

        internal static object Apply(string path, string full, Map before, byte[] bytes, string expected, Map report, Func<string, string> importedJson)
        {
            var checkpoint = (Map)AssetCheckpointTools.Run(new Map { ["action"] = "create", ["paths"] = new Items { path },
                ["label"] = "Edit " + path, ["expectedCurrentSha256"] = before });
            if (checkpoint.ContainsKey("error")) return checkpoint;
            report["checkpoint"] = checkpoint["checkpoint"];
            string temp = full + "." + Guid.NewGuid().ToString("N") + "~";
            bool wrote = false;
            object importedMetaHash = before[path + ".meta"];
            try
            {
                File.WriteAllBytes(temp, bytes);
                if (before[path] == null) File.Move(temp, full);
                else
                {
                    Require(Equals(Hash(Read(full)), before[path]), "Source changed after preview.");
                    File.Replace(temp, full, null);
                }
                wrote = true;
                if (before[path] == null) Require(!File.Exists(full + ".meta") && !Directory.Exists(full + ".meta"), "Metadata appeared before import.");
                try { AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate); }
                finally { if (before[path] == null) importedMetaHash = NewMetadataHash(path); }
                Require(expected == importedJson(path), "Imported actions differ from the preview.");
                Require(Read(full).SequenceEqual(bytes), "The import changed the source.");
                report["assetGuid"] = AssetDatabase.AssetPathToGUID(path);
                report["importVerified"] = true;
                report["applied"] = true;
                return report;
            }
            catch (Exception e)
            {
                if (wrote)
                {
                    var current = new Map { [path] = Hash(bytes), [path + ".meta"] = importedMetaHash };
                    report["recovery"] = AssetCheckpointTools.Run(new Map { ["action"] = "restore", ["checkpoint"] = report["checkpoint"],
                        ["confirm"] = true, ["expectedCurrentSha256"] = current });
                }
                return ToolError.Make("INPUT_ASSET_WRITE_FAILED", e.GetBaseException().Message, extra: report);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        // Retain original byte spelling (including unknown fields and number precision). The editor
        // changes only existing binding path tokens and appends rows to existing JSON arrays.
        sealed class Source
        {
            internal readonly Map Root;
            readonly string text;
            int pos;
            readonly List<Func<(int start, int end, string value)>> edits = new List<Func<(int, int, string)>>();
            internal Source(string source)
            {
                text = source;
                Root = MiniJSON.Deserialize(text) as Map;
                Require(Root != null, "Expected an input action JSON object.");
                Walk(Root);
                Space();
                Require(pos == text.Length, "Trailing data in input action JSON.");
            }
            void Space() { while (pos < text.Length && char.IsWhiteSpace(text[pos])) pos++; }
            void Expect(char c) { Space(); Require(pos < text.Length && text[pos++] == c, "Invalid source JSON."); }
            void Quoted()
            {
                Expect('"');
                while (pos < text.Length)
                {
                    char c = text[pos++];
                    if (c == '"') return;
                    if (c == '\\') pos++;
                }
                throw new ArgumentException("Unterminated source string.");
            }
            void Walk(object node)
            {
                Space();
                if (node is Map obj)
                {
                    Expect('{');
                    var seen = new HashSet<string>();
                    for (int i = 0; i < obj.Count; i++)
                    {
                        if (i > 0) Expect(',');
                        Space();
                        int keyAt = pos;
                        Quoted();
                        var key = (string)MiniJSON.Deserialize(text.Substring(keyAt, pos - keyAt));
                        Require(seen.Add(key), "Duplicate JSON property: " + key);
                        Expect(':');
                        Space();
                        int start = pos;
                        object original = obj[key];
                        Walk(original);
                        int end = pos;
                        if (key == "path" && original is string)
                            edits.Add(() => (start, end, Equals(original, obj[key]) ? null : MiniJSON.Serialize(obj[key])));
                    }
                    Expect('}');
                }
                else if (node is Items list)
                {
                    Expect('[');
                    int count = list.Count;
                    for (int i = 0; i < count; i++) { if (i > 0) Expect(','); Walk(list[i]); }
                    int insert = pos;
                    edits.Add(() => (insert, insert, count == list.Count ? null :
                        (count > 0 ? "," : "") + string.Join(",", list.Skip(count).Select(x => MiniJSON.Serialize(x)))));
                    Expect(']');
                }
                else if (node is string) Quoted();
                else while (pos < text.Length && ",]} \t\r\n".IndexOf(text[pos]) < 0) pos++;
            }
            internal string Render()
            {
                var result = new StringBuilder(text.Length);
                int copied = 0;
                foreach (var change in edits.Select(get => get()).Where(x => x.value != null).OrderBy(x => x.start))
                {
                    result.Append(text, copied, change.start - copied).Append(change.value);
                    copied = change.end;
                }
                return result.Append(text, copied, text.Length - copied).ToString();
            }
        }
    }
}
#endif
