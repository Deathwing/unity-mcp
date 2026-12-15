#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    // Keep live targets only for this invocation. Apply rebuilds the entire plan, then
    // rechecks each target just before writing because an earlier OnValidate can change it.
    internal static class SerializedQueryEdit
    {
        internal static Map Run(Map args, List<Component[]> selections, int index, int cap)
        {
            if (!(args["properties"] is Map writes) || !ValidPaths(writes) ||
                (args.TryGetValue("expect", out var raw) && (!(raw is Map expected) || !ValidPaths(expected))))
                return ToolError.InvalidArgs("properties and optional expect each require 1–8 exact paths of up to 256 characters.");
            var guards = raw as Map ?? new Map();
            var paths = writes.Keys.Union(guards.Keys).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            if (paths.Any(p => paths.Any(other => other.StartsWith(p + ".", StringComparison.Ordinal))))
                return ToolError.InvalidArgs("Do not combine a property and its descendant.");

            var targets = new List<Target>();
            var changes = new List<object>();
            var plan = new Map { ["changes"] = changes };
            if (selections == null)
            {
                if (!(args["assets"] is List<object> assets) || assets.Count < 1 || assets.Count > cap ||
                    assets.Any(a => !(a is string)) || assets.Distinct().Count() != assets.Count)
                    return ToolError.InvalidArgs("assets requires 1–32 distinct exact asset paths.");
                foreach (string path in assets)
                {
                    McpCancellation.ThrowIfCancellationRequested();
                    if (!AssetPath(path))
                        return ToolError.InvalidArgs($"Expected an editable main asset at an exact Assets/ path. Check '{path}'.");
                    var asset = AssetDatabase.LoadMainAssetAtPath(path);
                    if (!EditableAsset(asset, path))
                        return ToolError.InvalidArgs($"'{path}' is not an editable native data asset.");
                    targets.Add(new Target { Value = asset, AssetPath = path });
                }
            }
            else
            {
                plan["component"] = index;
                foreach (var selection in selections)
                    targets.Add(new Target { Value = selection[index], Selection = selection, Index = index });
            }

            foreach (var target in targets)
            {
                McpCancellation.ThrowIfCancellationRequested();
                try
                {
                    using var so = new SerializedObject(target.Value);
                    var error = target.Stage(so, paths, writes, guards, out target.Plan);
                    if (error != null) return error;
                    changes.Add(target.Plan);
                }
                catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
            }

            var reservation = TeamTools.Guard(args, targets.Select(t => t.Value));
            if (reservation != null) return reservation;
            return SceneQueryTools.Review(args, plan, targets.Count(t => t.Changed), () =>
            {
                foreach (var target in targets)
                {
                    McpCancellation.ThrowIfCancellationRequested();
                    using var so = new SerializedObject(target.Value);
                    var error = target.Stage(so, paths, writes, guards, out var current);
                    if (error != null || SceneAuthoringPlan.Hash(current) != SceneAuthoringPlan.Hash(target.Plan))
                        throw new InvalidOperationException("Target or serialized values changed during apply.");
                    McpCancellation.ThrowIfCancellationRequested();
                    if (target.Changed && !so.ApplyModifiedProperties())
                        throw new InvalidOperationException("Unity did not apply the requested changes.");
                }
            }, () =>
            {
                foreach (var target in targets) target.Verify();
            });
        }

        static bool ValidPaths(Map values) => values.Count >= 1 && values.Count <= 8 &&
            values.Keys.All(k => !string.IsNullOrWhiteSpace(k) && k.Length <= 256 && !k.Any(char.IsControl));

        static bool AssetPath(string path)
        {
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Length > 512 ||
                !ProjectPathResolver.TryResolveExistingFileForWrite(path, out var full, out var exact, out _, out _) ||
                exact != path || new FileInfo(full).IsReadOnly || !AssetDatabase.IsOpenForEdit(path))
                return false;
            // Refuse links to data outside the project, even through parent folders.
            var root = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
            for (var entry = full; !string.IsNullOrEmpty(entry) && entry != root; entry = Path.GetDirectoryName(entry))
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }

        static bool EditableAsset(Object asset, string path) =>
            asset != null && !(asset is EditorWindow || asset is UnityEditor.Editor) &&
            (asset is ScriptableObject || asset is Material || asset.GetType().FullName == "UnityEngine.PhysicsMaterial2D" ||
             asset.GetType().FullName == "UnityEngine.PhysicMaterial" || asset.GetType().FullName == "UnityEngine.PhysicsMaterial") &&
            AssetDatabase.GetAssetPath(asset) == path && AssetDatabase.IsMainAsset(asset) && AssetDatabase.IsNativeAsset(asset) &&
            (asset.hideFlags & (HideFlags.NotEditable | HideFlags.DontSaveInEditor)) == 0;

        sealed class Target
        {
            internal Object Value;
            internal string AssetPath;
            internal Component[] Selection;
            internal int Index;
            internal Map Plan;
            internal bool Changed;

            Map Identity()
            {
                if (!SceneAuthoringPlan.Stable || Value == null)
                    throw new InvalidOperationException("Target lost or Editor mode changed.");
                var row = new Map { ["targetId"] = ToolRegistry.GetObjectId(Value), ["type"] = Value.GetType().FullName };
                if (AssetPath != null)
                {
                    if (!SerializedQueryEdit.AssetPath(AssetPath) || !EditableAsset(Value, AssetPath) ||
                        !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(Value, out string guid, out long fileId))
                        throw new ArgumentException($"Asset '{AssetPath}' is no longer editable.");
                    row["assetPath"] = AssetPath;
                    row["guid"] = guid;
                    row["fileId"] = fileId.ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    if (!SceneQueryTools.Editable((Component)Value) || Selection.Any(c => c == null))
                        throw new ArgumentException("Selected component is no longer available for editing.");
                    row["globalId"] = GlobalObjectId.GetGlobalObjectIdSlow(Value).ToString();
                    row["sceneHandle"] = ((Component)Value).gameObject.scene.handle.ToString();
                    SceneQueryTools.DescribeSelection(row, Selection, Index);
                }
                return row;
            }

            internal Map Stage(SerializedObject so, string[] paths, Map writes, Map guards, out Map row)
            {
                row = Identity();
                var fields = new List<object>();
                row["fields"] = fields;
                Changed = false;
                var visible = new HashSet<string>();
                using var it = so.GetIterator();
                for (bool more = it.NextVisible(true); more && visible.Count < 512; more = it.NextVisible(false))
                    visible.Add(it.propertyPath);
                // Normalize expected values at field precision in a throwaway buffer.
                // Guard-only assignments must never create prefab overrides.
                using var checks = guards.Count > 0 ? new SerializedObject(Value) : null;
                foreach (var path in paths)
                {
                    if (!visible.Contains(path.Split('.')[0]))
                        throw new ArgumentException($"'{path}' must start at a visible serialized field on '{Value.name}'.");
                    using var prop = Property(so, path);
                    object before = Snapshot(prop);
                    var field = new Map { ["path"] = path, ["kind"] = prop.propertyType.ToString(), ["type"] = prop.type, ["before"] = before };
                    if (guards.TryGetValue(path, out var required))
                    {
                        using var check = Property(checks, path);
                        object expected = Assign(check, required);
                        if (!Same(before, expected))
                            return ToolError.Make("PRECONDITION_FAILED", $"'{path}' differs on '{Value.name}'. No changes applied.",
                                null, false, new Map { ["targetId"] = row["targetId"], ["path"] = path, ["actual"] = before, ["expected"] = expected });
                        field["guarded"] = true;
                    }
                    if (writes.TryGetValue(path, out var requested))
                    {
                        var after = Assign(prop, requested);
                        field["after"] = after;
                        Changed |= !Same(before, after);
                    }
                    fields.Add(field);
                }
                return null;
            }

            internal void Verify()
            {
                using var so = new SerializedObject(Value);
                var row = Identity();
                foreach (var pair in row)
                    if (!Same(pair.Value, Plan[pair.Key]))
                        throw new InvalidOperationException("A selected target changed during apply.");
                foreach (Map field in (List<object>)Plan["fields"])
                {
                    var path = (string)field["path"];
                    using var prop = Property(so, path);
                    var wanted = field.TryGetValue("after", out var after) ? after : field["before"];
                    if (!Equals(prop.type, field["type"]) || !Equals(prop.propertyType.ToString(), field["kind"]) ||
                        !Same(Snapshot(prop), wanted))
                        throw new InvalidOperationException($"'{Value.name}' did not retain the reviewed value of '{path}'.");
                }
            }
        }

        static bool Same(object a, object b) => MiniJSON.Serialize(a) == MiniJSON.Serialize(b);

        static SerializedProperty Property(SerializedObject so, string path)
        {
            // Only descend into regular serialized data or existing array elements.
            // Never expose backing fields of pointers, managed references or UnityEvent calls.
            var parts = path.Split('.');
            string prefix = "";
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part == "" || part == "m_Script" || part == "m_ObjectHideFlags" || part == "m_Name" ||
                    part == "m_RootOrder" || part == "m_LocalEulerAnglesHint" || part == "m_PersistentCalls" ||
                    part == "m_EditorClassIdentifier" || part == "m_EditorHideFlags" || part == "m_Children" ||
                    part == "m_GameObject" || part == "m_Father" || part.StartsWith("m_Prefab", StringComparison.Ordinal))
                    throw new ArgumentException($"'{path}' is not an editable data path.");
                prefix = i == 0 ? part : prefix + "." + part;
                if (i == parts.Length - 1) break;
                using var parent = so.FindProperty(prefix);
                if (parent == null || !parent.editable || parent.propertyType != SerializedPropertyType.Generic)
                    throw new ArgumentException($"'{path}' requires editable serialized data at '{prefix}'.");
                if (parent.isArray)
                {
                    if (parts[i + 1] != "Array" || i + 2 >= parts.Length || !Element(parts[i + 2], parent.arraySize))
                        throw new ArgumentException($"Use an existing Array.data[index] element at '{prefix}'.");
                    i++; // The synthetic Array segment is not a property.
                    prefix += ".Array";
                }
            }
            var prop = so.FindProperty(path);
            if (prop == null || !prop.editable || prop.propertyPath != path)
                throw new ArgumentException($"'{path}' must be an exact, existing, editable property on '{so.targetObject.name}'.");
            return prop;
        }

        static bool Element(string part, int size) =>
            part.StartsWith("data[", StringComparison.Ordinal) && part.EndsWith("]", StringComparison.Ordinal) &&
            int.TryParse(part.Substring(5, part.Length - 6), NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
            index >= 0 && index < size;

        static object Snapshot(SerializedProperty prop)
        {
            switch (prop.propertyType)
            {
                case SerializedPropertyType.Float:
                    if (!Finite(prop.doubleValue)) break;
                    // Mono's default formatting loses the low bits of a double. Bind the
                    // reviewed value to its full round-trip representation in the hash.
                    if (prop.type == "double") return prop.doubleValue.ToString("G17", CultureInfo.InvariantCulture);
                    return prop.floatValue;
                case SerializedPropertyType.String:
                    if (Text(prop.stringValue)) return prop.stringValue;
                    break;
                case SerializedPropertyType.Boolean:
                case SerializedPropertyType.Integer:
                    return ToolRegistry.SerializedPropertyToValue(prop);
                case SerializedPropertyType.Enum:
                    if (ToolRegistry.SerializedPropertyToValue(prop) is string name) return name;
                    break;
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Rect:
                    var map = (Map)ToolRegistry.SerializedPropertyToValue(prop);
                    if (map.Values.All(v => Finite((float)v))) return map;
                    break;
            }
            throw new ArgumentException($"Unsupported {prop.propertyType} or unsafe current value at '{prop.propertyPath}'.");
        }

        static bool Text(string text) => text != null && text.Length <= 1024 && !text.Contains('\0');
        static bool Finite(double d) => !double.IsInfinity(d) && !double.IsNaN(d);
        static bool Number(object input, out double n)
        {
            n = 0;
            return !(input is string) && SerializedEdit.TryDouble(input, out n) && Finite(n);
        }

        static bool Components(object input, params string[] axes) =>
            input is Map map && map.Count == axes.Length &&
            axes.All(axis => map.TryGetValue(axis, out var value) && Number(value, out var n) && Finite((float)n));

        static bool UnitRotation(object input) => Components(input, "x", "y", "z", "w") &&
            Math.Abs(((Map)input).Values.Sum(v => Math.Pow(Convert.ToDouble(v), 2)) - 1) <= 1e-5;

        static object Assign(SerializedProperty prop, object input)
        {
            bool valid = prop.propertyType switch
            {
                SerializedPropertyType.Boolean => input is bool,
                SerializedPropertyType.String => input is string s && Text(s),
                SerializedPropertyType.Enum => input is string name && prop.enumNames.Contains(name),
                SerializedPropertyType.Integer => Number(input, out var i) && i == Math.Truncate(i) && Math.Abs(i) <= 9007199254740991d,
                SerializedPropertyType.Float => Number(input, out var f) && (prop.type == "double" || Finite((float)f)),
                SerializedPropertyType.Vector2 => Components(input, "x", "y"),
                SerializedPropertyType.Vector3 => Components(input, "x", "y", "z"),
                SerializedPropertyType.Vector4 => Components(input, "x", "y", "z", "w"),
                SerializedPropertyType.Quaternion => UnitRotation(input),
                SerializedPropertyType.Color => Components(input, "r", "g", "b", "a"),
                SerializedPropertyType.Rect => Components(input, "x", "y", "width", "height"),
                _ => false
            };
            if (!valid)
                throw new ArgumentException($"'{prop.propertyPath}' requires a complete {prop.propertyType} value of type '{prop.type}'.");
            if (!SerializedEdit.TryAssign(prop, input, out var error))
                throw new ArgumentException($"'{prop.propertyPath}' {error}");
            var result = Snapshot(prop);
            if ((prop.propertyType == SerializedPropertyType.Integer && Convert.ToDouble(result) != Convert.ToDouble(input)) ||
                ((prop.propertyType == SerializedPropertyType.String || prop.propertyType == SerializedPropertyType.Enum) && !Equals(result, input)))
                throw new ArgumentException($"'{prop.propertyPath}' could not represent the supplied value exactly.");
            return result;
        }
    }
}
#endif
