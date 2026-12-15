#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class GuardedEditTools
    {
        private const int MaxProperties = 64;

        [MCPTool("guarded_edit", Tags = new[] { "gameobjects", "prefabs" },
            Description = "Guard scene and prefab edits against stale values.",
            Details = "Inspect or compare-and-set one object. Scene edits have Undo. Prefab writes create a recovery checkpoint. Use inspect {target,paths} to get round-trip values, then edit {target,edits:[{path,expected,value}]} with those exact values. Optional expectedTargetId from inspect guards against a handle resolving to a different object. For prefab assets, optional expectedPrefabSha256 from inspect also protects the whole file. Paths are exact Unity property paths. Supports scalar, vector, color, quaternion and rect properties, including existing array elements of those types. Structural properties and object references are excluded. Scene edits do not save the scene. Dry-run applies no edits and creates no checkpoint.")]
        [MCPParam("action", EnumValues = new[] { "inspect", "edit" }, Description = "Default edit.")]
        [MCPParam("target", Required = true, JsonSchema = ReflectionTools.TargetSchema, Description = "Scene handle or {prefabPath,childIndices?}. Both accept componentType and componentIndex.")]
        [MCPParam("paths", Type = "array", ItemType = "string", Description = "Inspect: 1–64 exact serialized property paths.")]
        [MCPParam("edits", Type = "array", ItemType = "object", Description = "Edit: 1–64 {path,expected,value} entries. Copy expected from inspect.")]
        [MCPParam("expectedTargetId", Description = "Check targetId from inspect.")]
        [MCPParam("expectedPrefabSha256", Description = "Check prefabSha256 from inspect.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview diff without writing.")]
        internal static object Run(Map args)
        {
            var action = ToolRegistry.GetString(args, "action", "edit");
            if (action != "inspect" && action != "edit") return ToolError.InvalidArgs("Use inspect or edit.");
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling)
                return ToolError.NotSupported("Guarded edits require stable Edit mode.");
            if (!args.TryGetValue("target", out var handle) || handle == null)
                return ToolError.InvalidArgs("target is required.");
            try
            {
                var options = handle as Map;
                if (options != null && options.ContainsKey("prefabPath"))
                    return RunPrefab(args, options, action == "inspect");
                if (args.ContainsKey("expectedPrefabSha256"))
                    return ToolError.InvalidArgs("expectedPrefabSha256 requires a prefabPath target.");
                if (!ObjectRefResolver.TryResolve(args, out var target, out var error)) return error;
                target = SelectComponent(target, options);
                var go = target as GameObject ?? (target as Component)?.gameObject;
                if (go == null || EditorUtility.IsPersistent(target) || !go.scene.IsValid() ||
                    !go.scene.isLoaded || EditorSceneManager.IsPreviewScene(go.scene))
                    return ToolError.InvalidArgs("Use a loaded scene object or a prefabPath target.");
                var id = GlobalObjectId.GetGlobalObjectIdSlow(target);
                // Unsaved scenes may have no asset GUID or persistent object ID.
                var targetId = string.IsNullOrEmpty(go.scene.path) || id.targetObjectId == 0
                    ? "instance:" + ToolRegistry.GetObjectId(target) : id.ToString();
                return EditTarget(args, target, targetId, action == "inspect", null, null);
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
            catch (Exception ex) { return ToolError.Make(ToolErrorCodes.ToolException, ex.Message); }
        }

        private static object RunPrefab(Map args, Map selector, bool inspect)
        {
            if (!(selector["prefabPath"] is string path) || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                return ToolError.InvalidArgs("prefabPath must be an existing Assets/*.prefab path.");
            if (!ProjectPathResolver.TryResolveExistingFileForWrite(path, out var full, out var assetPath, out _, out var error))
                return ToolError.InvalidArgs(error);
            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal))
                return ToolError.InvalidArgs("prefabPath must be under Assets/.");
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && string.Equals(stage.assetPath, assetPath, StringComparison.OrdinalIgnoreCase))
                return ToolError.NotSupported("Close this asset's Prefab Mode before using guarded edits.");
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (asset == null || PrefabUtility.IsPartOfImmutablePrefab(asset))
                return ToolError.InvalidArgs("prefabPath must select an editable prefab asset.");

            var sha = HashFile(full);
            var indices = new List<int>();
            if (selector.TryGetValue("childIndices", out var rawIndices))
            {
                if (!(rawIndices is List<object> array) || array.Count > 64)
                    return ToolError.InvalidArgs("childIndices must be an array of up to 64 zero-based indices.");
                foreach (var raw in array) indices.Add(Index(raw, "childIndices"));
            }
            var assetTarget = SelectComponent(Follow(asset.transform, indices), selector);
            var id = GlobalObjectId.GetGlobalObjectIdSlow(assetTarget).ToString();
            return EditTarget(args, assetTarget, id, inspect, assetPath, sha, full, indices, selector);
        }

        private static GameObject Follow(Transform root, List<int> indices)
        {
            foreach (var index in indices)
            {
                if (index >= root.childCount) throw new ArgumentException("childIndices selects a missing child.");
                root = root.GetChild(index);
            }
            return root.gameObject;
        }

        private static Object SelectComponent(Object target, Map options)
        {
            if (options == null) return target;
            var indexed = options.TryGetValue("componentIndex", out var rawIndex);
            if (!options.TryGetValue("componentType", out var rawType))
            {
                if (indexed) throw new ArgumentException("componentIndex requires componentType.");
                return target;
            }
            if (!(target is GameObject go) || !(rawType is string name) || string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("componentType requires a GameObject target and a nonempty type name.");
            var type = ReflectionTools.ResolveType(name, out var ambiguous);
            if (type == null || !typeof(Component).IsAssignableFrom(type))
                throw new ArgumentException(ambiguous != null && ambiguous.Count > 0
                    ? $"Component type '{name}' is ambiguous. Use a fully qualified name."
                    : $"Component type '{name}' was not found.");
            var components = go.GetComponents(type).Where(c => c != null && c.GetType() == type).ToArray();
            if (!indexed && components.Length > 1)
                throw new ArgumentException("Multiple components match. Pass componentIndex or a component handle.");
            var index = indexed ? Index(rawIndex, "componentIndex") : 0;
            if (index >= components.Length) throw new ArgumentException($"Component '{name}' at index {index} was not found.");
            return components[index];
        }

        private static int Index(object value, string name)
        {
            if (!SerializedEdit.TryLong(value, out var i) || i < 0 || i > int.MaxValue || value is string || value is bool)
                throw new ArgumentException(name + " must contain a zero-based integer.");
            return (int)i;
        }

        private static object EditTarget(Map args, Object target, string targetId, bool inspect, string assetPath, string prefabSha,
            string full = null, List<int> childIndices = null, Map selector = null)
        {
            var result = new Map { ["targetId"] = targetId, ["targetType"] = target.GetType().FullName };
            if (assetPath != null)
            {
                result["assetPath"] = assetPath;
                result["prefabSha256"] = prefabSha;
            }
            if (args.TryGetValue("expectedTargetId", out var expectedId) && !Equals(expectedId, targetId))
                return Stale("The target now resolves to a different object.", result);
            if (args.TryGetValue("expectedPrefabSha256", out var expectedHash) && !Equals(expectedHash, prefabSha))
                return Stale("The prefab file changed after it was inspected.", result);
            if (inspect)
            {
                using (var serialized = new SerializedObject(target))
                {
                    var values = new Map();
                    foreach (var item in Entries(args, "paths"))
                    {
                        var property = Property(serialized, item as string);
                        values.Add(property.propertyPath, Snapshot(property));
                    }
                    result["values"] = values;
                    return result;
                }
            }

            var edits = Entries(args, "edits");
            if (assetPath == null)
            {
                using (var serialized = new SerializedObject(target))
                {
                    var failure = Prepare(serialized, edits, result);
                    if (failure != null) return failure;
                    if (MutationGate.IsDryRun(args) || !serialized.hasModifiedProperties)
                        return Complete(result, MutationGate.IsDryRun(args), false, "none");
                    using (new AuthoringUndoScope("MCP guarded edit"))
                    {
                        var applied = serialized.ApplyModifiedProperties();
                        ReadApplied(serialized, result);
                        return Complete(result, false, applied, applied ? "undo" : "none");
                    }
                }
            }

            // Validate against the asset first. Inspect and dry run never apply
            // serialized changes or run user callbacks in a temporary scene.
            using (var serialized = new SerializedObject(target))
            {
                var failure = Prepare(serialized, edits, result);
                if (failure != null) return failure;
                if (MutationGate.IsDryRun(args) || !serialized.hasModifiedProperties)
                    return Complete(result, MutationGate.IsDryRun(args), false, "none");
            }
            return SavePrefab(assetPath, full, prefabSha, selector, childIndices, edits, result);
        }

        private static object SavePrefab(string assetPath, string full, string prefabSha, Map selector, List<int> indices,
            List<object> edits, Map result)
        {
            if (ToolDenylist.IsDisabled("manage_asset_checkpoint"))
                return ToolError.Make(ToolErrorCodes.ToolDisabled, "Prefab edits require manage_asset_checkpoint to be enabled.");
            var checkpointResult = (Map)AssetCheckpointTools.Run(new Map
            {
                ["action"] = "create", ["paths"] = new List<object> { assetPath }, ["label"] = "Before guarded edit"
            });
            if (checkpointResult.ContainsKey("error")) return checkpointResult;
            var checkpoint = (string)checkpointResult["checkpoint"];
            var recovery = new Map
            {
                ["tool"] = "unity_manage_asset_checkpoint",
                ["params"] = new Map { ["action"] = "restore", ["checkpoint"] = checkpoint, ["confirm"] = true }
            };
            result["checkpoint"] = checkpoint;
            result["recovery"] = recovery;
            var attemptedSave = false;
            GameObject root = null;
            try
            {
                root = PrefabUtility.LoadPrefabContents(assetPath);
                var target = SelectComponent(Follow(root.transform, indices), selector);
                using (var serialized = new SerializedObject(target))
                {
                    var failure = Prepare(serialized, edits, result);
                    if (failure != null) return failure;
                    if (!serialized.ApplyModifiedPropertiesWithoutUndo())
                        return Complete(result, false, false, "none");
                    ReadApplied(serialized, result);
                }
                if (!string.Equals(HashFile(full), prefabSha, StringComparison.Ordinal))
                    return Stale("The prefab changed on disk before Unity saved it.", result);
                attemptedSave = true;
                PrefabUtility.SaveAsPrefabAsset(root, assetPath, out var saved);
                if (!saved) throw new IOException("Unity could not save the prefab.");
                var newSha = HashFile(full);
                result["fileEffects"] = new List<object> { assetPath };
                result["prefabSha256"] = newSha;
                string metaPath = assetPath + ".meta";
                string metaFull = full + ".meta";
                ((Map)recovery["params"])["expectedCurrentSha256"] = new Map
                {
                    [assetPath] = newSha, [metaPath] = File.Exists(metaFull) ? HashFile(metaFull) : null
                };
                return Complete(result, false, true, "checkpoint");
            }
            catch (Exception ex)
            {
                result["applied"] = attemptedSave ? (object)null : false;
                result["resultKnown"] = !attemptedSave;
                if (attemptedSave) result["possibleFileEffects"] = new List<object> { assetPath };
                return ToolError.Make(ToolErrorCodes.ToolException, ex.Message,
                    attemptedSave ? "Inspect the prefab file before using the recovery checkpoint." : null, false, result);
            }
            finally
            {
                if (root != null) PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static Map Prepare(SerializedObject serialized, List<object> edits, Map result)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            var diff = new List<Map>();
            var pending = new List<(SerializedProperty Property, object Value)>();
            var stale = new List<object>();
            foreach (var item in edits)
            {
                if (!(item is Map edit) || !edit.TryGetValue("path", out var path) ||
                    !edit.TryGetValue("expected", out var expected) || !edit.TryGetValue("value", out var value))
                    throw new ArgumentException("Each edit requires path, expected, and value.");
                var property = Property(serialized, path as string);
                var propertyPath = property.propertyPath;
                if (!paths.Add(propertyPath)) throw new ArgumentException($"Duplicate property path '{propertyPath}'.");
                var before = Snapshot(property);
                if (!Equal(before, expected))
                    stale.Add(new Map { ["path"] = propertyPath, ["expected"] = expected, ["actual"] = before });
                pending.Add((property, value));
                diff.Add(new Map { ["path"] = propertyPath, ["before"] = before });
            }
            if (paths.Any(path => paths.Any(other => other.StartsWith(path + ".", StringComparison.Ordinal))))
                throw new ArgumentException("Cannot edit both a property and its descendant in one request.");
            if (stale.Count > 0)
            {
                result["conflicts"] = stale;
                return Stale("One or more serialized values changed after inspection.", result);
            }
            for (var i = 0; i < pending.Count; i++)
            {
                var (property, value) = pending[i];
                if (property.propertyType == SerializedPropertyType.String && !(value is string))
                    throw new ArgumentException($"'{property.propertyPath}' requires a string.");
                if (!SerializedEdit.TryAssign(property, value, out var error))
                    throw new ArgumentException($"'{property.propertyPath}': {error}");
                var after = Snapshot(property);
                if (HasNonFiniteNumber(after))
                    throw new ArgumentException($"'{property.propertyPath}' cannot be set to a non-finite value.");
                diff[i]["after"] = after;
            }
            result["diff"] = diff;
            return null;
        }

        private static void ReadApplied(SerializedObject serialized, Map result)
        {
            serialized.Update();
            foreach (var change in (List<Map>)result["diff"])
            {
                var property = serialized.FindProperty((string)change["path"]);
                if (property == null) change["missingAfterApply"] = true;
                else change["after"] = Snapshot(property);
            }
        }

        private static List<object> Entries(Map args, string key)
        {
            if (!args.TryGetValue(key, out var raw) || !(raw is List<object> list) || list.Count < 1 || list.Count > MaxProperties)
                throw new ArgumentException($"'{key}' requires 1–{MaxProperties} entries.");
            return list;
        }

        private static SerializedProperty Property(SerializedObject serialized, string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 512) throw new ArgumentException("Use an exact nonempty property path.");
            var property = serialized.FindProperty(path);
            if (property == null) throw new ArgumentException($"Serialized property '{path}' was not found.");
            if (!property.editable || path == "m_ObjectHideFlags" || path == "m_RootOrder" || path == "m_LocalEulerAnglesHint")
                throw new ArgumentException($"Serialized property '{path}' is not editable with guarded_edit.");
            switch (property.propertyType)
            {
                case SerializedPropertyType.Boolean:
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.Float:
                case SerializedPropertyType.String:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Quaternion:
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Rect:
                    return property;
                default:
                    throw new ArgumentException($"Guarded editing does not support {property.propertyType} at '{path}'.");
            }
        }

        private static object Snapshot(SerializedProperty property) =>
            property.propertyType == SerializedPropertyType.Float && property.type == "double"
                ? (object)property.doubleValue : ToolRegistry.SerializedPropertyToValue(property);

        private static bool Equal(object actual, object expected)
        {
            if (actual is Map map)
                return expected is Map other && map.Count == other.Count &&
                    map.All(kv => other.TryGetValue(kv.Key, out var value) && Equal(kv.Value, value));
            if (Equals(actual, expected)) return true;
            if (actual is string || actual is bool || actual == null || expected is bool || expected == null || expected is Map || expected is List<object>)
                return false;
            if (actual is float || actual is double)
                return !(expected is string) &&
                    double.TryParse(MiniJSON.Serialize(actual), NumberStyles.Float, CultureInfo.InvariantCulture, out var current) &&
                    double.TryParse(MiniJSON.Serialize(expected), NumberStyles.Float, CultureInfo.InvariantCulture, out var proposed) &&
                    current.Equals(proposed);
            if (decimal.TryParse(MiniJSON.Serialize(actual), NumberStyles.Number, CultureInfo.InvariantCulture, out var integer))
            {
                // MiniJSON renders integers outside JavaScript's safe range as strings.
                return decimal.TryParse(MiniJSON.Serialize(expected), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                    integer == number;
            }
            return MiniJSON.Serialize(actual) == MiniJSON.Serialize(expected);
        }

        private static bool HasNonFiniteNumber(object value) =>
            value is Map map ? map.Values.Any(HasNonFiniteNumber) : MiniJSON.NonFiniteToken(value) != null;

        private static Map Stale(string message, Map result)
        {
            result["applied"] = false;
            return ToolError.Make("STALE_EDIT", message, "Inspect the target again and review its current values.", false, result);
        }

        private static Map Complete(Map result, bool dryRun, bool applied, string rollback)
        {
            result["dryRun"] = dryRun;
            result["applied"] = applied;
            result["rollback"] = rollback;
            return result;
        }

        private static string HashFile(string path)
        {
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }
    }
}
#endif
