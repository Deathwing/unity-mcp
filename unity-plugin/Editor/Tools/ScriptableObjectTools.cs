// ScriptableObjectTools — manage_scriptable_object: discover ScriptableObject
// types, create .asset instances (authoring-root confined, properties applied
// before the first save), dump them, edit serialized fields with before/after
// and did-you-mean, and find assets of a type. Value coercion, property-path
// resolution and object-reference handling are SerializedEdit's (shared with
// manage_gameobject set_properties and manage_prefab edit_contents).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class ScriptableObjectTools
    {
        [MCPTool("manage_scriptable_object", Description = "Edit ScriptableObjects and serialized fields. Preview with dryRun. Replacing an asset requires overwrite:true and confirm:true.", Details = "ScriptableObject assets. Actions: list_types (concrete ScriptableObject classes, with their [CreateAssetMenu] names), create (new .asset of `type` with `properties`), get (serialized dump), set (write `properties` on ANY object handle: assets or scene objects; all-or-nothing, one Ctrl+Z step, returns before/after), find (assets of a type). create/set support dryRun:true; replacing an asset needs overwrite:true + confirm:true. Asset writes are saved immediately; Ctrl+Z never deletes a created asset. " + "list_types: concrete ScriptableObject classes from project assemblies (Unity's own with includeUnity:true), with [CreateAssetMenu] menuName/fileName; paged. create: new .asset of `type` (full or short name; did-you-mean on a miss) at assetPath (authoring-root confined; '.asset' appended if missing), `properties` applied before the first save; replacing an existing asset needs overwrite:true + confirm:true. get: serialized dump (same as get_object_data; propertyPath drills in). set: write `properties` {propertyPath or field name: value} on ANY object handle - ScriptableObjects and other native assets (saved to disk) or scene objects/components - all-or-nothing, one Ctrl+Z step, returns before/after; array elements as 'items.Array.data[2]' or 'items[2]', grow arrays with 'items.Array.size' in the same call or pass a whole list; object references by asset path/guid/globalId/handle. find: assets of a ScriptableObject type (t:Type, derived types included); paged. create/set support dryRun:true. Asset writes are saved immediately; Ctrl+Z reverts set in memory (the next save persists the revert) but never deletes a created asset.", Destructive = true, Tags = new[] { "assets" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "list_types", "create", "get", "set", "find" }, Description = "Action to perform")]
        [MCPParam("type", Description = "create/find: ScriptableObject class (short name like 'EnemyConfig' or full name 'Game.EnemyConfig'). find without type lists every ScriptableObject asset.")]
        [MCPParam("assetPath", Description = "create: NEW asset path (bare paths are relative to the authoring root). get/set: the asset to read/write (alternative to target).")]
        [MCPParam("target", Description = "get/set: object handle - asset path, guid, globalId, instanceId, '/Root/Child' hierarchy path, or {guid, fileId} for a sub-asset.")]
        [MCPParam("properties", Type = "object", Description = "create/set: {propertyPath or field name: value}, e.g. {\"speed\": 2.5, \"items.Array.size\": 4, \"material\": \"Assets/M.mat\"}. Unknown paths fail with did-you-mean and nothing changes.")]
        [MCPParam("propertyPath", Description = "get: drill into one serialized property (exact path from a previous get).")]
        [MCPParam("query", Description = "list_types: substring filter on type name / namespace / menuName. find: extra AssetDatabase search terms (e.g. a name).")]
        [MCPParam("includeUnity", Type = "boolean", Description = "list_types: also list types from Unity's own assemblies (UnityEngine.*, UnityEditor.*, Unity.*).")]
        [MCPParam("overwrite", Type = "boolean", Description = "create: replace an existing asset at assetPath (also requires confirm:true; same type keeps the GUID).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("dryRun", Type = "boolean", Description = "create/set: validate and return the would-be values (before/after) without writing anything.")]
        [MCPParam("page", Type = "number", Description = "list_types/find: 1-based page (default 1).")]
        [MCPParam("pageSize", Type = "number", Description = "list_types/find: results per page (default 50, max 200).")]
        internal static object ManageScriptableObject(Dictionary<string, object> args)
        {
            if (ToolRegistry.RequireObjectArgs(args, "properties") is Dictionary<string, object> notAnObject) return notAnObject;
            var action = ToolRegistry.GetString(args, "action");
            switch (action)
            {
                case "list_types": return ListTypes(args);
                case "create": return Create(args);
                case "get": return ObjectDataTools.GetObjectData(args);
                case "set": return Set(args);
                case "find": return Find(args);
                default: return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        // ── list_types ───────────────────────────────────────────────

        private static readonly string[] UnityAssemblyPrefixes = { "UnityEngine", "UnityEditor", "Unity.", "com.unity." };

        internal static bool IsUnityAssembly(string assemblyName) =>
            UnityAssemblyPrefixes.Any(p => assemblyName.StartsWith(p, StringComparison.Ordinal));

        /// <summary>Concrete ScriptableObject types an agent would sensibly instantiate as assets.</summary>
        internal static IEnumerable<Type> CreatableTypes(bool includeUnity)
        {
            foreach (var t in TypeCache.GetTypesDerivedFrom<ScriptableObject>())
            {
                if (t.IsAbstract || t.ContainsGenericParameters || t.Name.IndexOf('<') >= 0) continue;
                if (typeof(EditorWindow).IsAssignableFrom(t) || typeof(UnityEditor.Editor).IsAssignableFrom(t)) continue;
                if (typeof(StateMachineBehaviour).IsAssignableFrom(t) || IsScriptableSingleton(t)) continue;
                if (!includeUnity && IsUnityAssembly(t.Assembly.GetName().Name)) continue;
                yield return t;
            }
        }

        private static bool IsScriptableSingleton(Type t)
        {
            for (var b = t.BaseType; b != null; b = b.BaseType)
                if (b.IsGenericType && b.GetGenericTypeDefinition().Name.StartsWith("ScriptableSingleton", StringComparison.Ordinal)) return true;
            return false;
        }

        private static object ListTypes(Dictionary<string, object> args)
        {
            var includeUnity = ToolRegistry.GetBool(args, "includeUnity");
            var query = ToolRegistry.GetString(args, "query");
            var pageSize = Math.Clamp(ToolRegistry.GetInt(args, "pageSize", 50), 1, 200);
            var page = Math.Max(1, ToolRegistry.GetInt(args, "page", 1));

            var items = new List<Dictionary<string, object>>();
            foreach (var t in CreatableTypes(includeUnity))
            {
                var menu = (CreateAssetMenuAttribute)Attribute.GetCustomAttribute(t, typeof(CreateAssetMenuAttribute), false);
                if (!string.IsNullOrEmpty(query))
                {
                    var hay = t.FullName + " " + (menu?.menuName ?? "");
                    if (hay.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                var item = new Dictionary<string, object>
                {
                    { "type", t.FullName },
                    { "name", t.Name },
                    { "namespace", t.Namespace },
                    { "assembly", t.Assembly.GetName().Name }
                };
                if (menu != null)
                {
                    item["menuName"] = menu.menuName;
                    item["fileName"] = menu.fileName;
                    item["order"] = menu.order;
                }
                items.Add(item);
            }
            items.Sort((a, b) => string.CompareOrdinal((string)a["type"], (string)b["type"]));
            var total = items.Count;
            return new Dictionary<string, object>
            {
                { "total", total },
                { "page", page },
                { "pageCount", (total + pageSize - 1) / pageSize },
                { "includeUnity", includeUnity },
                { "types", items.Skip((page - 1) * pageSize).Take(pageSize).Cast<object>().ToList() }
            };
        }

        // ── create ───────────────────────────────────────────────────

        /// <summary>
        /// True when a project (non-engine) ScriptableObject type has no MonoScript — its class
        /// is not in a file of the same name, so a saved asset would reference a missing script.
        /// </summary>
        internal static bool MissingScriptAsset(ScriptableObject instance, Type type)
        {
            var asm = type.Assembly.GetName().Name ?? "";
            if (asm.StartsWith("UnityEngine", StringComparison.Ordinal) || asm.StartsWith("UnityEditor", StringComparison.Ordinal)) return false;
            return MonoScript.FromScriptableObject(instance) == null;
        }

        private static object Create(Dictionary<string, object> args)
        {
            var type = SerializedEdit.ResolveType(ToolRegistry.GetString(args, "type"), typeof(ScriptableObject), out var typeError);
            if (type == null) return typeError;
            if (typeof(EditorWindow).IsAssignableFrom(type) || typeof(UnityEditor.Editor).IsAssignableFrom(type))
                return ToolError.InvalidArgs($"'{type.FullName}' is an editor window/inspector type, not a data asset.");

            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "assetPath"), ".asset", "assetPath", out var assetPath, out var pathError))
                return pathError;
            var exists = AuthoringAssets.Exists(assetPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(assetPath, "assetPath", "an existing asset of the same type keeps its GUID");

            var instance = ScriptableObject.CreateInstance(type);
            if (instance == null)
                return ToolError.Make(ToolErrorCodes.ToolError, $"ScriptableObject.CreateInstance({type.FullName}) returned null (is the class in a file of the same name?).");
            if (MissingScriptAsset(instance, type))
            {
                UnityEngine.Object.DestroyImmediate(instance);
                return ToolError.InvalidArgs(
                    $"'{type.FullName}' has no script asset Unity can reference: a ScriptableObject class must live in a .cs file named exactly like the class ('{type.Name}.cs'). An asset created now would load as a missing script.",
                    null, $"Rename the file (or move the class) to '{type.Name}.cs', let it compile, then retry.");
            }
            instance.name = Path.GetFileNameWithoutExtension(assetPath);

            var keep = false;
            try
            {
                var changes = new List<object>();
                var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
                if (properties != null && properties.Count > 0)
                {
                    var so = new SerializedObject(instance);
                    var problems = new List<object>();
                    if (!SerializedEdit.TryApply(so, properties, changes, problems))
                        return PropertyError($"create {type.Name}", problems);
                    so.ApplyModifiedPropertiesWithoutUndo();
                }

                var existing = exists ? AssetDatabase.LoadMainAssetAtPath(assetPath) : null;
                var sameType = existing != null && existing.GetType() == type;
                var description = $"create {type.FullName} asset '{assetPath}'" + (exists ? (sameType ? " REPLACING the existing asset's data (GUID kept)" : " REPLACING the existing asset (new GUID; references to it break)") : "")
                    + (changes.Count > 0 ? $" with {changes.Count} property value(s)" : "");
                var gate = MutationGate.Check(args, "create", description, requiresConfirm: exists,
                    preview: () => new Dictionary<string, object>
                    {
                        { "assetPath", assetPath },
                        { "type", type.FullName },
                        { "exists", exists },
                        { "changes", changes }
                    });
                if (gate != null) return gate;

                if (!AuthoringAssets.EnsureParentFolders(assetPath, out var folderError))
                    return ToolError.Make(ToolErrorCodes.ToolError, folderError);

                UnityEngine.Object asset;
                if (sameType)
                {
                    EditorUtility.CopySerialized(instance, existing);
                    existing.name = instance.name;
                    EditorUtility.SetDirty(existing);
                    AssetDatabase.SaveAssetIfDirty(existing);
                    asset = existing;
                }
                else
                {
                    if (exists && !AssetDatabase.DeleteAsset(assetPath))
                        return ToolError.Make(ToolErrorCodes.ToolError, $"Could not replace '{assetPath}'.");
                    AssetDatabase.CreateAsset(instance, assetPath);
                    AssetDatabase.SaveAssetIfDirty(instance);
                    keep = true;
                    asset = instance;
                }

                return new Dictionary<string, object>
                {
                    { "created", assetPath },
                    { "assetPath", assetPath },
                    { "type", type.FullName },
                    { "guid", AssetDatabase.AssetPathToGUID(assetPath) },
                    { "overwritten", exists },
                    { "changes", changes },
                    { "object", ObjectRefResolver.Describe(asset) }
                };
            }
            finally
            {
                if (!keep) UnityEngine.Object.DestroyImmediate(instance);
            }
        }

        // ── set ──────────────────────────────────────────────────────

        private static object Set(Dictionary<string, object> args)
        {
            if (!ObjectRefResolver.TryResolve(args, out var target, out var notFound))
                return notFound;
            var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties == null || properties.Count == 0)
                return ToolError.InvalidArgs("properties is required: {propertyPath or field name: value}.");

            var so = new SerializedObject(target);
            var changes = new List<object>();
            var problems = new List<object>();
            if (!SerializedEdit.TryApply(so, properties, changes, problems))
            {
                var error = PropertyError($"set on {target.GetType().Name} '{target.name}'", problems);
                if (target is GameObject)
                    error["suggestion"] = "The target is a GameObject: to edit a component, pass the component's handle, or use manage_gameobject set_properties with componentType.";
                return error;
            }

            var persistent = EditorUtility.IsPersistent(target);
            var imported = persistent && !AssetDatabase.IsNativeAsset(target);
            if (MutationGate.IsDryRun(args))
            {
                return new Dictionary<string, object>
                {
                    { "dryRun", true },
                    { "action", "set" },
                    { "would", $"set {changes.Count} propert{(changes.Count == 1 ? "y" : "ies")} on {target.GetType().Name} '{target.name}'" + (persistent ? " and save the asset" : "") },
                    { "changes", changes },
                    { "object", ObjectRefResolver.Describe(target) },
                    { "note", "Nothing was changed. Re-run without dryRun to apply." }
                };
            }

            using (new AuthoringUndoScope($"MCP set {target.name}"))
                so.ApplyModifiedProperties();

            if (persistent)
            {
                EditorUtility.SetDirty(target);
                AssetDatabase.SaveAssetIfDirty(target);
            }

            var result = new Dictionary<string, object>
            {
                { "set", true },
                { "changes", changes },
                { "saved", persistent },
                { "object", ObjectRefResolver.Describe(target) }
            };
            if (imported)
                result["warning"] = "This object belongs to an imported asset (model/texture/…): a reimport regenerates it and discards these values. Change the importer settings instead.";
            return result;
        }

        // ── find ─────────────────────────────────────────────────────

        private static object Find(Dictionary<string, object> args)
        {
            var typeName = ToolRegistry.GetString(args, "type");
            var type = typeof(ScriptableObject);
            if (!string.IsNullOrEmpty(typeName))
            {
                type = SerializedEdit.ResolveType(typeName, typeof(ScriptableObject), out var typeError, allowAbstract: true);
                if (type == null) return typeError;
            }
            var query = ToolRegistry.GetString(args, "query");
            var pageSize = Math.Clamp(ToolRegistry.GetInt(args, "pageSize", 50), 1, 200);
            var page = Math.Max(1, ToolRegistry.GetInt(args, "page", 1));

            var filter = $"t:{type.Name}" + (string.IsNullOrEmpty(query) ? "" : " " + query);
            var hits = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var guid in AssetDatabase.FindAssets(filter))
            {
                if (!seen.Add(guid)) continue;
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var mainType = AssetDatabase.GetMainAssetTypeAtPath(path);
                if (mainType == null || !type.IsAssignableFrom(mainType)) continue;
                hits.Add(new Dictionary<string, object>
                {
                    { "assetPath", path },
                    { "name", Path.GetFileNameWithoutExtension(path) },
                    { "type", mainType.FullName },
                    { "guid", guid }
                });
            }
            hits.Sort((a, b) => string.CompareOrdinal((string)a["assetPath"], (string)b["assetPath"]));
            var total = hits.Count;
            return new Dictionary<string, object>
            {
                { "type", type.FullName },
                { "filter", filter },
                { "total", total },
                { "page", page },
                { "pageCount", (total + pageSize - 1) / pageSize },
                { "results", hits.Skip((page - 1) * pageSize).Take(pageSize).Cast<object>().ToList() }
            };
        }

        private static Dictionary<string, object> PropertyError(string what, List<object> problems) =>
            ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"{what}: nothing was changed — " + SerializedEdit.Summarize(problems),
                "Fix the listed propertyProblems (exact paths: manage_scriptable_object get) and retry.", false,
                new Dictionary<string, object> { { "propertyProblems", problems } });
    }
}

#endif
