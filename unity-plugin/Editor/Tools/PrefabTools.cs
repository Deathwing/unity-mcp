// PrefabTools — manage_prefab: scene-instance workflow (instantiate, status,
// apply/revert/unpack) plus headless prefab ASSET authoring (create from a
// scene object, create_variant, all-or-nothing edit_contents in an isolated
// LoadPrefabContents context, get_contents). The edit op language lives in
// PrefabContentOps; value coercion in SerializedEdit.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;

namespace UnityMCP
{
    internal static class PrefabTools
    {
        private const string OperationsSchema =
            @"{""type"":""array"",""maxItems"":200,""items"":{""type"":""object"",""required"":[""op""],""properties"":{" +
            @"""op"":{""type"":""string"",""enum"":[""set_properties"",""add_component"",""remove_component"",""create_child"",""delete"",""rename"",""set_active"",""set_parent"",""set_transform"",""instantiate_prefab""]}," +
            @"""path"":{""type"":""string"",""description"":""Target object, relative to the prefab root ('' or '/' = root; 'Body/Arm').""}," +
            @"""parentPath"":{""type"":""string"",""description"":""create_child / instantiate_prefab: parent (default root).""}," +
            @"""newParentPath"":{""type"":""string"",""description"":""set_parent: new parent ('' = root).""}," +
            @"""component"":{""type"":""string"",""description"":""Component type name (short or full); set_properties also accepts 'GameObject'.""}," +
            @"""index"":{""type"":""number"",""description"":""Which component when several of the type exist (default 0).""}," +
            @"""properties"":{""type"":""object"",""description"":""set_properties / add_component: {propertyPath or field name: value}, same coercion as manage_gameobject set_properties; object refs by handle, or {prefabPath:'Child'} for an object of this prefab.""}," +
            @"""name"":{""type"":""string"",""description"":""create_child / rename / instantiate_prefab: object name.""}," +
            @"""primitive"":{""type"":""string"",""enum"":[""Cube"",""Sphere"",""Capsule"",""Cylinder"",""Plane"",""Quad""],""description"":""create_child: primitive mesh (omit for an empty GameObject).""}," +
            @"""active"":{""type"":""boolean""}," +
            @"""assetPath"":{""type"":""string"",""description"":""instantiate_prefab: prefab asset to nest.""}," +
            @"""localPosition"":{""description"":""[x,y,z] or {x,y,z} (alias position).""}," +
            @"""localEulerAngles"":{""description"":""Euler degrees [x,y,z] or {x,y,z}; a 4-component value is a quaternion (alias rotation).""}," +
            @"""localScale"":{""description"":""[x,y,z], {x,y,z} or a uniform number (alias scale).""}," +
            @"""worldPositionStays"":{""type"":""boolean"",""description"":""set_parent: keep world pose (default true).""}}}}";

        [MCPTool("manage_prefab", Description = "Create, edit and place prefabs. Inspect instances, manage overrides and edit isolated prefab contents. Apply and asset writes are outside Undo. Preview with dryRun. Replacement needs overwrite:true and confirm:true.",
            Details = "Prefab workflow. Scene instances: instantiate, status, apply/revert overrides, unpack, find_prefab_assets. Asset authoring that never touches the open scene: create (scene GameObject → new .prefab), create_variant, edit_contents (ALL-OR-NOTHING ordered operations on a prefab asset in an isolated context), get_contents. instantiate/unpack/revert are one Ctrl+Z step; apply/create/create_variant/edit_contents write prefab ASSETS, which Ctrl+Z does not revert. Replacing an existing asset needs overwrite:true + confirm:true. dryRun:true describes the change, or runs the operations on a throwaway copy." + "\n\n" +
                "Asset authoring that never touches the open scene: create (scene GameObject -> new .prefab; connect:true (default) turns the scene object into an instance), create_variant (base assetPath -> variantPath, optional operations applied first; verified to be a Prefab Variant), edit_contents (headless declarative edit of a prefab asset in an isolated context: operations run in order and are ALL-OR-NOTHING - the asset is saved only if every op succeeds, otherwise nothing is written and the failing op index is returned), get_contents (hierarchy of a prefab asset: paths, components, nested prefabs, variant base; paged). instantiate/unpack/revert are one Ctrl+Z step; apply/create/create_variant/edit_contents write prefab ASSETS, which Ctrl+Z does not revert. New asset paths are confined to the authoring root; replacing an existing asset needs overwrite:true + confirm:true. dryRun:true on apply/revert/unpack/create describes the change; on edit_contents/create_variant it runs every op on a throwaway copy and returns per-op results without saving. operations: set_properties {path, component, properties, index?}; add_component {path, component, properties?}; remove_component {path, component, index?}; create_child {parentPath?, name, primitive?, localPosition?, localEulerAngles?, localScale?}; delete {path}; rename {path, name}; set_active {path, active}; set_parent {path, newParentPath, worldPositionStays?}; set_transform {path, localPosition?, localEulerAngles?, localScale?}; instantiate_prefab {parentPath?, assetPath, name?, transform fields}.", Destructive = true, Tags = new[] { "prefabs" })]
        [MCPParam("dryRun", Type = "boolean", Description = "apply/revert/unpack/create: describe without changing anything. edit_contents/create_variant: run the operations on a throwaway copy, report per-op results, save nothing.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "instantiate", "status", "apply", "revert", "unpack", "find_prefab_assets", "create", "create_variant", "edit_contents", "get_contents" }, Description = "Action to perform")]
        [MCPParam("assetPath", Description = "Prefab asset path. create: the NEW asset ('.prefab' appended; bare = under the authoring root). create_variant: the BASE prefab. edit_contents/get_contents/instantiate: the prefab to use.")]
        [MCPParam("variantPath", Description = "create_variant: path of the new variant asset (authoring-root confined, '.prefab').")]
        [MCPParam("operations", Type = "array", JsonSchema = OperationsSchema, Description = "edit_contents (required) / create_variant: ordered ops {op, …}, paths relative to the prefab root ('' = root); see each property.")]
        [MCPParam("properties", Type = "object", Description = "create_variant: shorthand for a set_properties op on the variant root (component = componentType, default Transform).")]
        [MCPParam("componentType", Description = "create_variant: component for the `properties` shorthand (default Transform).")]
        [MCPParam("connect", Type = "boolean", Description = "create: true (default) = SaveAsPrefabAssetAndConnect (the scene object becomes a prefab instance; the connection is one Ctrl+Z step); false = SaveAsPrefabAsset (scene object untouched).")]
        [MCPParam("overwrite", Type = "boolean", Description = "create/create_variant: replace an existing asset at the target path (also requires confirm:true; the GUID is kept so references survive).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required with overwrite:true.")]
        [MCPParam("target", Description = ReflectionTools.TargetHandle + " create: the scene GameObject to save.")]
        [MCPParam("name", Description = "GameObject name or path (for scene instance)")]
        [MCPParam("instanceId", Type = "string", Description = "Instance ID of the scene instance")]
        [MCPParam("parentName", Description = "Parent GameObject name for instantiation")]
        [MCPParam("query", Description = "Search query for find_prefab_assets")]
        [MCPParam("unpackMode", EnumValues = new[] { "root", "completely" }, Description = "Unpack mode (default: root)")]
        [MCPParam("maxDepth", Type = "number", Description = "get_contents: deepest child level listed (root = 0; default 10, max 50).")]
        [MCPParam("page", Type = "number", Description = "get_contents: 1-based page of nodes (default 1).")]
        [MCPParam("pageSize", Type = "number", Description = "get_contents: nodes per page (default 100, max 500).")]
        internal static object ManagePrefab(Dictionary<string, object> args)
        {
            if (ToolRegistry.RequireObjectArgs(args, "properties") is Dictionary<string, object> notAnObject) return notAnObject;
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "instantiate":
                    {
                        var assetPath = ToolRegistry.GetString(args, "assetPath");
                        if (string.IsNullOrEmpty(assetPath))
                            return new Dictionary<string, object> { { "error", "assetPath is required" } };

                        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                        if (prefab == null)
                            return new Dictionary<string, object> { { "error", $"Prefab not found at '{assetPath}'" } };

                        GameObject instance;
                        using (new AuthoringUndoScope("MCP instantiate prefab"))
                        {
                            instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                            Undo.RegisterCreatedObjectUndo(instance, "MCP Instantiate Prefab");

                            var parentName = ToolRegistry.GetString(args, "parentName");
                            if (!string.IsNullOrEmpty(parentName))
                            {
                                var parent = GameObject.Find(parentName);
                                if (parent != null)
                                    Undo.SetTransformParent(instance.transform, parent.transform, "MCP Instantiate Prefab");
                            }
                        }

                        return new Dictionary<string, object>
                    {
                        { "instantiated", instance.name },
                        { "instanceId", ToolRegistry.GetObjectId(instance) },
                        { "path", ToolRegistry.GetGameObjectPath(instance) },
                        { "assetPath", assetPath },
                        { "object", ObjectRefResolver.Describe(instance) }
                    };
                    }

                case "status":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var status = PrefabUtility.GetPrefabInstanceStatus(go);
                        var type = PrefabUtility.GetPrefabAssetType(go);
                        var isPartOfPrefab = PrefabUtility.IsPartOfAnyPrefab(go);
                        var nearestRoot = PrefabUtility.GetNearestPrefabInstanceRoot(go);
                        var assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);

                        var result = new Dictionary<string, object>
                    {
                        { "gameObject", go.name },
                        { "instanceStatus", status.ToString() },
                        { "assetType", type.ToString() },
                        { "isPartOfPrefab", isPartOfPrefab },
                        { "assetPath", assetPath },
                        { "nearestRoot", nearestRoot != null ? nearestRoot.name : null }
                    };

                        if (status == PrefabInstanceStatus.Connected)
                        {
                            var overrides = PrefabUtility.GetObjectOverrides(go, true);
                            var propOverrides = PrefabUtility.GetPropertyModifications(go);
                            result["overrideCount"] = overrides.Count;
                            result["propertyModificationCount"] = propOverrides?.Length ?? 0;
                            result["hasOverrides"] = PrefabUtility.HasPrefabInstanceAnyOverrides(go, false);
                        }

                        return result;
                    }

                case "apply":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var root = PrefabUtility.GetNearestPrefabInstanceRoot(go);
                        if (root == null)
                            return new Dictionary<string, object> { { "error", "Not a prefab instance" } };

                        var assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
                        var applyGate = MutationGate.Check(args, action, $"apply instance overrides of '{root.name}' to prefab asset '{assetPath}' (writes the asset; not undoable via Ctrl+Z)", requiresConfirm: false,
                            preview: () => new Dictionary<string, object> { { "gameObject", root.name }, { "assetPath", assetPath }, { "hasOverrides", PrefabUtility.HasPrefabInstanceAnyOverrides(root, false) } });
                        if (applyGate != null) return applyGate;
                        PrefabUtility.ApplyPrefabInstance(root, InteractionMode.UserAction);

                        return new Dictionary<string, object>
                    {
                        { "applied", true },
                        { "gameObject", root.name },
                        { "assetPath", assetPath }
                    };
                    }

                case "revert":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var root = PrefabUtility.GetNearestPrefabInstanceRoot(go);
                        if (root == null)
                            return new Dictionary<string, object> { { "error", "Not a prefab instance" } };

                        var revertGate = MutationGate.Check(args, action, $"revert all overrides on prefab instance '{root.name}' (undoable via Ctrl+Z)", requiresConfirm: false,
                            preview: () => new Dictionary<string, object> { { "gameObject", root.name }, { "hasOverrides", PrefabUtility.HasPrefabInstanceAnyOverrides(root, false) } });
                        if (revertGate != null) return revertGate;
                        using (new AuthoringUndoScope("MCP prefab revert"))
                            PrefabUtility.RevertPrefabInstance(root, InteractionMode.UserAction);

                        return new Dictionary<string, object>
                    {
                        { "reverted", true },
                        { "gameObject", root.name }
                    };
                    }

                case "unpack":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var root = PrefabUtility.GetNearestPrefabInstanceRoot(go);
                        if (root == null)
                            return new Dictionary<string, object> { { "error", "Not a prefab instance" } };

                        var mode = ToolRegistry.GetString(args, "unpackMode", "root") == "completely"
                            ? PrefabUnpackMode.Completely
                            : PrefabUnpackMode.OutermostRoot;

                        var unpackGate = MutationGate.Check(args, action, $"unpack prefab instance '{root.name}' ({mode}; undoable via Ctrl+Z)", requiresConfirm: false,
                            preview: () => new Dictionary<string, object> { { "gameObject", root.name }, { "mode", mode.ToString() } });
                        if (unpackGate != null) return unpackGate;
                        using (new AuthoringUndoScope("MCP prefab unpack"))
                            PrefabUtility.UnpackPrefabInstance(root, mode, InteractionMode.UserAction);

                        return new Dictionary<string, object>
                    {
                        { "unpacked", true },
                        { "gameObject", root.name },
                        { "mode", mode.ToString() }
                    };
                    }

                case "find_prefab_assets":
                    {
                        var query = ToolRegistry.GetString(args, "query");
                        var filter = string.IsNullOrEmpty(query) ? "t:Prefab" : $"t:Prefab {query}";
                        var guids = AssetDatabase.FindAssets(filter);

                        var results = guids.Take(50).Select(guid =>
                        {
                            var path = AssetDatabase.GUIDToAssetPath(guid);
                            return new Dictionary<string, object>
                            {
                            { "path", path },
                            { "name", System.IO.Path.GetFileNameWithoutExtension(path) },
                            { "guid", guid }
                            };
                        }).ToList();

                        return new Dictionary<string, object> { { "results", results }, { "count", results.Count } };
                    }

                case "create":
                    return CreatePrefab(args);

                case "create_variant":
                    return CreateVariant(args);

                case "edit_contents":
                    return EditContents(args);

                case "get_contents":
                    return GetContents(args);

                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }

        // ── Asset authoring: create / create_variant / edit_contents / get_contents ──

        private const string AssetWriteNote = "The prefab asset was written to disk; Ctrl+Z does not revert asset writes.";

        private static object CreatePrefab(Dictionary<string, object> args)
        {
            var go = ToolRegistry.FindGameObject(args);
            if (go == null)
            {
                var hasHandle = args.ContainsKey("target") || args.ContainsKey("instanceId") || args.ContainsKey("name");
                return hasHandle
                    ? ObjectRefResolver.NotFound(args)
                    : ToolError.InvalidArgs("create needs target: the scene GameObject to save as a prefab.");
            }
            if (EditorUtility.IsPersistent(go))
                return ToolError.InvalidArgs($"'{go.name}' is part of a prefab asset, not a scene object; use create_variant to derive a new prefab from an asset.");

            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "assetPath"), ".prefab", "assetPath", out var assetPath, out var pathError))
                return pathError;
            var exists = AuthoringAssets.Exists(assetPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(assetPath, "assetPath", "the asset's GUID is kept, so references to it survive");

            var connect = ToolRegistry.GetBool(args, "connect", true);
            var sourcePath = ObjectRefResolver.HierarchyPath(go);
            var expectedType = PrefabUtility.IsOutermostPrefabInstanceRoot(go) ? "Variant" : "Regular";
            var description = $"save '{sourcePath}' as {(exists ? "a REPLACEMENT for the" : "a new")} prefab asset '{assetPath}'"
                + (connect ? " and connect the scene object to it" : "") + " (writes an asset; Ctrl+Z does not revert it)";
            var gate = MutationGate.Check(args, "create", description, requiresConfirm: exists,
                preview: () => new Dictionary<string, object>
                {
                    { "assetPath", assetPath },
                    { "exists", exists },
                    { "connect", connect },
                    { "expectedAssetType", expectedType },
                    { "childCount", go.transform.childCount },
                    { "source", ObjectRefResolver.Describe(go) }
                });
            if (gate != null) return gate;

            if (!AuthoringAssets.EnsureParentFolders(assetPath, out var folderError))
                return ToolError.Make(ToolErrorCodes.ToolError, folderError);

            GameObject asset;
            bool ok;
            try
            {
                if (connect)
                {
                    using (new AuthoringUndoScope("MCP create prefab"))
                        asset = PrefabUtility.SaveAsPrefabAssetAndConnect(go, assetPath, InteractionMode.UserAction, out ok);
                }
                else
                {
                    asset = PrefabUtility.SaveAsPrefabAsset(go, assetPath, out ok);
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"Saving '{go.name}' as '{assetPath}' failed: {ex.Message}");
            }
            if (!ok || asset == null)
                return ToolError.Make(ToolErrorCodes.ToolError, $"Unity could not save '{go.name}' as a prefab at '{assetPath}' (see the Console).");

            return new Dictionary<string, object>
            {
                { "created", assetPath },
                { "assetPath", assetPath },
                { "guid", AssetDatabase.AssetPathToGUID(assetPath) },
                { "assetType", PrefabUtility.GetPrefabAssetType(asset).ToString() },
                { "overwritten", exists },
                { "connected", connect },
                { "object", ObjectRefResolver.Describe(asset) },
                { "instance", connect ? ObjectRefResolver.Describe(go) : null },
                { "note", connect ? AssetWriteNote + " Ctrl+Z only undoes the scene object's connection." : AssetWriteNote }
            };
        }

        private static object CreateVariant(Dictionary<string, object> args)
        {
            var basePath = ToolRegistry.GetString(args, "assetPath").Replace('\\', '/');
            if (string.IsNullOrEmpty(basePath))
                return ToolError.InvalidArgs("create_variant needs assetPath: the BASE prefab (and variantPath for the new asset).");
            var basePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(basePath);
            var baseType = basePrefab != null ? PrefabUtility.GetPrefabAssetType(basePrefab) : PrefabAssetType.NotAPrefab;
            if (basePrefab == null || baseType == PrefabAssetType.NotAPrefab || baseType == PrefabAssetType.MissingAsset)
                return ToolError.NotFound($"Base prefab '{basePath}'", null, "Use manage_prefab find_prefab_assets to list prefab paths.");

            if (!AuthoringAssets.TryResolveNewAssetPath(ToolRegistry.GetString(args, "variantPath"), ".prefab", "variantPath", out var variantPath, out var pathError))
                return pathError;
            if (string.Equals(variantPath, basePath, StringComparison.OrdinalIgnoreCase))
                return ToolError.InvalidArgs("variantPath must differ from the base assetPath.");

            var ops = PrefabContentOps.Parse(args.TryGetValue("operations", out var rawOps) ? rawOps : null, false, out var opsError);
            if (opsError != null) return opsError;
            if (args.TryGetValue("properties", out var rawProps) && rawProps is Dictionary<string, object> props && props.Count > 0)
            {
                // Appended (not prepended) so the caller's op indices stay valid in error reports.
                ops.Add(new Dictionary<string, object>
                {
                    { "op", "set_properties" },
                    { "path", "" },
                    { "component", ToolRegistry.GetString(args, "componentType", "Transform") },
                    { "properties", props }
                });
            }

            var exists = AuthoringAssets.Exists(variantPath);
            if (exists && !ToolRegistry.GetBool(args, "overwrite"))
                return AuthoringAssets.ExistsError(variantPath, "variantPath", "the asset's GUID is kept, so references to it survive");
            var description = $"create prefab variant '{variantPath}' of '{basePath}'" + (exists ? " REPLACING the existing asset" : "")
                + (ops.Count > 0 ? $" with {ops.Count} operation(s)" : "") + " (writes an asset; Ctrl+Z does not revert it)";
            var dryRun = MutationGate.IsDryRun(args);
            if (!dryRun && exists)
            {
                var gate = MutationGate.Check(args, "create_variant", description, requiresConfirm: true);
                if (gate != null) return gate;
            }

            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var instance = PrefabUtility.InstantiatePrefab(basePrefab, scene) as GameObject;
                if (instance == null)
                    return ToolError.Make(ToolErrorCodes.ToolError, $"Could not instantiate '{basePath}'.");

                var results = new List<object>();
                if (!PrefabContentOps.Run(instance, ops, variantPath, results, out var failure))
                    return PrefabContentOps.RunFailure(failure, results, "create_variant", variantPath);

                if (dryRun)
                {
                    return new Dictionary<string, object>
                    {
                        { "dryRun", true },
                        { "action", "create_variant" },
                        { "would", description },
                        { "basePath", basePath },
                        { "variantPath", variantPath },
                        { "exists", exists },
                        { "operationCount", ops.Count },
                        { "results", results },
                        { "note", "Every operation ran on a throwaway instance of the base prefab; nothing was saved." + (exists ? " Re-run with overwrite:true and confirm:true to replace the existing asset." : " Re-run without dryRun to create it.") }
                    };
                }

                if (!AuthoringAssets.EnsureParentFolders(variantPath, out var folderError))
                    return ToolError.Make(ToolErrorCodes.ToolError, folderError);
                var saved = PrefabUtility.SaveAsPrefabAsset(instance, variantPath, out var ok);
                if (!ok || saved == null)
                    return ToolError.Make(ToolErrorCodes.ToolError, $"Unity could not save the variant at '{variantPath}' (see the Console).");
                var savedType = PrefabUtility.GetPrefabAssetType(saved);
                if (savedType != PrefabAssetType.Variant)
                    return ToolError.Make(ToolErrorCodes.ToolError, $"'{variantPath}' was saved but is a {savedType} prefab, not a Variant of '{basePath}'.",
                        null, false, new Dictionary<string, object> { { "assetPath", variantPath } });

                return new Dictionary<string, object>
                {
                    { "created", variantPath },
                    { "assetPath", variantPath },
                    { "basePath", basePath },
                    { "guid", AssetDatabase.AssetPathToGUID(variantPath) },
                    { "assetType", savedType.ToString() },
                    { "overwritten", exists },
                    { "operationCount", ops.Count },
                    { "results", results },
                    { "object", ObjectRefResolver.Describe(saved) },
                    { "note", AssetWriteNote }
                };
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"create_variant failed: {ex.Message}", null, false,
                    new Dictionary<string, object> { { "saved", false } });
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        private static object EditContents(Dictionary<string, object> args)
        {
            if (!TryLoadEditablePrefab(args, out var assetPath, out var prefab, out var loadError)) return loadError;

            var ops = PrefabContentOps.Parse(args.TryGetValue("operations", out var rawOps) ? rawOps : null, true, out var opsError);
            if (opsError != null) return opsError;

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && string.Equals(stage.assetPath, assetPath, StringComparison.OrdinalIgnoreCase) && stage.scene.isDirty)
                return ToolError.NotSupported($"'{assetPath}' is open in Prefab Mode with unsaved changes; edit_contents would discard them.",
                    "Save or discard the Prefab Mode changes first (or edit the open stage with manage_gameobject).");

            var dryRun = MutationGate.IsDryRun(args);
            GameObject root = null;
            try
            {
                root = PrefabUtility.LoadPrefabContents(assetPath);
                var results = new List<object>();
                if (!PrefabContentOps.Run(root, ops, assetPath, results, out var failure))
                    return PrefabContentOps.RunFailure(failure, results, "edit_contents", assetPath);

                if (dryRun)
                {
                    return new Dictionary<string, object>
                    {
                        { "dryRun", true },
                        { "action", "edit_contents" },
                        { "would", $"apply {ops.Count} operation(s) to '{assetPath}' and save it (not undoable via Ctrl+Z)" },
                        { "assetPath", assetPath },
                        { "operationCount", ops.Count },
                        { "results", results },
                        { "note", "Every operation ran on a throwaway copy of the prefab contents; nothing was saved. Re-run without dryRun to apply." }
                    };
                }

                PrefabUtility.SaveAsPrefabAsset(root, assetPath, out var ok);
                if (!ok)
                    return ToolError.Make(ToolErrorCodes.ToolError, $"Unity could not save '{assetPath}' (see the Console). Nothing was written.", null, false,
                        new Dictionary<string, object> { { "saved", false }, { "results", results } });

                var saved = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                return new Dictionary<string, object>
                {
                    { "edited", assetPath },
                    { "assetPath", assetPath },
                    { "saved", true },
                    { "guid", AssetDatabase.AssetPathToGUID(assetPath) },
                    { "assetType", saved != null ? PrefabUtility.GetPrefabAssetType(saved).ToString() : null },
                    { "operationCount", ops.Count },
                    { "results", results },
                    { "object", ObjectRefResolver.Describe(saved) },
                    { "note", AssetWriteNote }
                };
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"edit_contents on '{assetPath}' failed: {ex.Message} Nothing was saved.", null, false,
                    new Dictionary<string, object> { { "saved", false } });
            }
            finally
            {
                if (root != null) PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static bool TryLoadEditablePrefab(Dictionary<string, object> args, out string assetPath, out GameObject prefab, out Dictionary<string, object> error)
        {
            error = null;
            prefab = null;
            assetPath = ToolRegistry.GetString(args, "assetPath").Replace('\\', '/');
            if (string.IsNullOrEmpty(assetPath))
            {
                error = ToolError.InvalidArgs("assetPath (the prefab asset to edit) is required.");
                return false;
            }
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            var type = prefab != null ? PrefabUtility.GetPrefabAssetType(prefab) : PrefabAssetType.NotAPrefab;
            if (prefab == null || type == PrefabAssetType.NotAPrefab || type == PrefabAssetType.MissingAsset)
            {
                error = ToolError.NotFound($"Prefab '{assetPath}'", null, "Use manage_prefab find_prefab_assets to list prefab paths.");
                return false;
            }
            if (type == PrefabAssetType.Model)
            {
                error = ToolError.NotSupported($"'{assetPath}' is a Model prefab (imported file) and cannot be edited.",
                    "create_variant from it and edit the variant, or change the model's import settings.");
                return false;
            }
            if (PrefabUtility.IsPartOfImmutablePrefab(prefab))
            {
                error = ToolError.NotSupported($"'{assetPath}' is read-only (immutable package content).", "create_variant from it under Assets/ and edit the variant.");
                return false;
            }
            return true;
        }

        private static object GetContents(Dictionary<string, object> args)
        {
            var assetPath = ToolRegistry.GetString(args, "assetPath").Replace('\\', '/');
            if (string.IsNullOrEmpty(assetPath))
                return ToolError.InvalidArgs("assetPath (the prefab asset to inspect) is required.");
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (root == null)
                return ToolError.NotFound($"Prefab '{assetPath}'", null, "Use manage_prefab find_prefab_assets to list prefab paths.");

            var maxDepth = Math.Clamp(ToolRegistry.GetInt(args, "maxDepth", 10), 0, 50);
            var pageSize = Math.Clamp(ToolRegistry.GetInt(args, "pageSize", 100), 1, 500);
            var page = Math.Max(1, ToolRegistry.GetInt(args, "page", 1));

            var nodes = new List<object>();
            var hiddenByDepth = 0;
            Visit(root, root.transform, 0, maxDepth, nodes, ref hiddenByDepth);

            var total = nodes.Count;
            var result = new Dictionary<string, object>
            {
                { "assetPath", assetPath },
                { "guid", AssetDatabase.AssetPathToGUID(assetPath) },
                { "assetType", PrefabUtility.GetPrefabAssetType(root).ToString() },
                { "rootName", root.name },
                { "total", total },
                { "page", page },
                { "pageCount", (total + pageSize - 1) / pageSize },
                { "maxDepth", maxDepth },
                { "hiddenByDepth", hiddenByDepth },
                { "nodes", nodes.Skip((page - 1) * pageSize).Take(pageSize).ToList() }
            };
            var basePath = SourcePrefabPath(root);
            if (basePath != null) result["variantBase"] = basePath;
            return result;
        }

        private static void Visit(GameObject root, Transform t, int depth, int maxDepth, List<object> nodes, ref int hiddenByDepth)
        {
            var go = t.gameObject;
            var node = new Dictionary<string, object>
            {
                { "path", PrefabContentOps.RelPath(root, t) },
                { "name", go.name },
                { "depth", depth },
                { "active", go.activeSelf },
                { "tag", go.tag },
                { "layer", LayerMask.LayerToName(go.layer) },
                { "childCount", t.childCount },
                { "components", go.GetComponents<Component>().Select(c => (object)(c == null ? "<Missing Script>" : c.GetType().Name)).ToList() }
            };
            if (t != root.transform && PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                var nestedPath = SourcePrefabPath(go);
                if (nestedPath != null) node["nestedPrefab"] = nestedPath;
            }
            nodes.Add(node);

            if (depth >= maxDepth)
            {
                if (t.childCount > 0)
                {
                    node["childrenHidden"] = true;
                    hiddenByDepth += t.GetComponentsInChildren<Transform>(true).Length - 1;
                }
                return;
            }
            for (var i = 0; i < t.childCount; i++)
                Visit(root, t.GetChild(i), depth + 1, maxDepth, nodes, ref hiddenByDepth);
        }

        /// <summary>Asset path of the prefab whose ROOT this object instantiates (nested prefab or variant base), else null.</summary>
        private static string SourcePrefabPath(GameObject go)
        {
            UnityEngine.Object current = go;
            for (var guard = 0; guard < 32; guard++)
            {
                var source = PrefabUtility.GetCorrespondingObjectFromSource(current) as GameObject;
                if (source == null) return null;
                if (source.transform.parent == null) return AssetDatabase.GetAssetPath(source);
                current = source;
            }
            return null;
        }
    }
}

#endif
