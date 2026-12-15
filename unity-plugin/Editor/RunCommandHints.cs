// RunCommandHints — "a native tool already does this" hints for run_command.
//
// A static, data-driven rule table maps Unity API patterns in agent code to
// the shipped tool/action that covers them (PrefabUtility.SaveAsPrefabAsset →
// manage_prefab create, Undo.PerformUndo → manage_undo undo, …). run_command
// scans the submitted code (comments always stripped, string literals
// stripped unless a rule opts in) and returns the matches as `toolHints` —
// live advice for the next call, never a gate: execution is unaffected.
//
// Pure: no Unity API, so the table is unit-tested directly; a test also
// asserts every tool/action referenced here exists in the live ToolRegistry.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace UnityMCP
{
    internal static class RunCommandHints
    {
        /// <summary>At most this many hints per run (the most specific rules come first in the table).</summary>
        internal const int MaxHints = 4;

        internal sealed class Rule
        {
            public string Id;
            public string Tool;
            /// <summary>The `action` value, or null for tools without an action parameter.</summary>
            public string Action;
            public string Reason;
            /// <summary>Example arguments for the tool (always includes `action` when the rule has one).</summary>
            public Dictionary<string, object> Example;
            /// <summary>Every pattern must match.</summary>
            public Regex[] All;
            /// <summary>The rule is skipped when this matches.</summary>
            public Regex Unless;
            /// <summary>Match against the code with string literals kept (comments are always removed).</summary>
            public bool OnLiterals;

            /// <summary>"tool action" (or just "tool") — the aggregation key used by RunCommandUsage.</summary>
            public string Key => Action == null ? Tool : Tool + " " + Action;
        }

        private const RegexOptions Opts = RegexOptions.CultureInvariant | RegexOptions.Compiled;

        // Shorthands for readable patterns: `Member("PrefabUtility", "SaveAsPrefabAsset")`
        // → \bPrefabUtility\s*\.\s*SaveAsPrefabAsset\b (optionally namespace-qualified).
        private static string Member(string type, string members) =>
            @"\b" + type + @"\s*\.\s*(?:" + members + @")\b";

        private const string Assign = @"\s*=(?!=)";

        private static Dictionary<string, object> Ex(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        private static Rule R(string id, string tool, string action, string reason, Dictionary<string, object> example, params string[] all)
        {
            example ??= new Dictionary<string, object>();
            if (action != null && !example.ContainsKey("action"))
            {
                var withAction = new Dictionary<string, object> { { "action", action } };
                foreach (var kv in example) withAction[kv.Key] = kv.Value;
                example = withAction;
            }
            return new Rule
            {
                Id = id,
                Tool = tool,
                Action = action,
                Reason = reason,
                Example = example,
                All = all.Select(p => new Regex(p, Opts)).ToArray(),
            };
        }

        private static Rule Unless(this Rule rule, string pattern)
        {
            rule.Unless = new Regex(pattern, Opts);
            return rule;
        }

        private static Rule Literals(this Rule rule)
        {
            rule.OnLiterals = true;
            return rule;
        }

        private static List<object> Vec(params double[] v) => v.Cast<object>().ToList();

        /// <summary>The rule table, most specific first. Order decides which hints survive <see cref="MaxHints"/>.</summary>
        internal static readonly Rule[] Rules =
        {
            // ── Prefabs ───────────────────────────────────────────
            R("prefab_variant", "manage_prefab", "create_variant",
                "Creates a prefab variant (base → variantPath) with optional edits, verified, without touching the open scene.",
                Ex("assetPath", "Assets/Prefabs/Base.prefab", "variantPath", "Assets/Prefabs/Base Variant.prefab"),
                Member("PrefabUtility", "InstantiatePrefab"), Member("PrefabUtility", "SaveAsPrefabAsset(?:AndConnect)?")),
            R("prefab_create", "manage_prefab", "create",
                "Saves a scene GameObject as a .prefab (connect:true links it) in one undoable step.",
                Ex("target", "/MyObject", "assetPath", "Assets/Prefabs/MyObject.prefab"),
                Member("PrefabUtility", "SaveAsPrefabAsset(?:AndConnect)?|CreatePrefab")),
            R("prefab_edit_contents", "manage_prefab", "edit_contents",
                "Edits a prefab asset headlessly (all-or-nothing op list, dryRun on a throwaway copy) — no Load/SaveAsPrefabAsset/Unload dance.",
                Ex("assetPath", "Assets/Prefabs/Enemy.prefab", "operations", new List<object> { Ex("op", "set_properties", "path", "", "component", "Transform", "properties", Ex("m_LocalScale", Vec(2, 2, 2))) }),
                @"\b(?:LoadPrefabContents|EditPrefabContentsScope)\b"),
            R("prefab_apply", "manage_prefab", "apply",
                "Applies a prefab instance's overrides to its asset.",
                Ex("target", "/EnemyInstance"),
                Member("PrefabUtility", @"Apply(?:PrefabInstance|ObjectOverride|PropertyOverride|AddedComponent|AddedGameObject|RemovedComponent)s?")),
            R("prefab_revert", "manage_prefab", "revert",
                "Reverts a prefab instance's overrides.",
                Ex("target", "/EnemyInstance"),
                Member("PrefabUtility", @"Revert(?:PrefabInstance|ObjectOverride|PropertyOverride|AddedComponent|AddedGameObject|RemovedComponent)s?")),
            R("prefab_unpack", "manage_prefab", "unpack",
                "Unpacks a prefab instance (root or completely).",
                Ex("target", "/EnemyInstance", "unpackMode", "completely"),
                Member("PrefabUtility", "UnpackPrefabInstance(?:AndReturnNewOutermostRoots)?")),
            R("prefab_instantiate", "manage_prefab", "instantiate",
                "Instantiates a prefab asset into the open scene, keeping the prefab link.",
                Ex("assetPath", "Assets/Prefabs/Enemy.prefab", "parentName", "Enemies"),
                Member("PrefabUtility", "InstantiatePrefab"))
                .Unless(Member("PrefabUtility", "SaveAsPrefabAsset(?:AndConnect)?")),
            R("prefab_status", "manage_prefab", "status",
                "Reports prefab instance/asset status and overrides without code.",
                Ex("target", "/EnemyInstance"),
                Member("PrefabUtility", "GetPrefabInstanceStatus|GetPrefabAssetType|IsPartOfPrefabInstance|IsPartOfPrefabAsset|GetCorrespondingObjectFromSource|HasPrefabInstanceAnyOverrides|GetObjectOverrides|GetPrefabAssetPathOfNearestInstanceRoot")),

            // ── Undo ──────────────────────────────────────────────
            R("undo", "manage_undo", "undo",
                "Undoes N steps and reports what was undone (manage_undo history lists both stacks).",
                Ex("steps", 1),
                Member("Undo", "PerformUndo")),
            R("redo", "manage_undo", "redo",
                "Redoes N steps and reports what was redone.",
                Ex("steps", 1),
                Member("Undo", "PerformRedo")),

            // ── Project settings, tags and layers ─────────────────
            R("tag_add", "manage_project_settings", "add_tag",
                "Adds a tag to the TagManager (and saves it) without reflection.",
                Ex("name", "Enemy"),
                Member("InternalEditorUtility", "AddTag")),
            R("tag_remove", "manage_project_settings", "remove_tag",
                "Removes a tag (needs confirm:true; reports objects still using it).",
                Ex("name", "Enemy", "confirm", true),
                Member("InternalEditorUtility", "RemoveTag")),
            R("tag_list", "manage_project_settings", "list_tags",
                "Lists tags (builtin + custom).",
                null,
                Member("InternalEditorUtility", "tags")),
            R("layer_list", "manage_project_settings", "list_layers",
                "Lists the 32 layers with their indices; set_layer / add_layer / remove_layer edit them.",
                null,
                Member("InternalEditorUtility", "layers|GetLayersFromMask")),
            R("tagmanager_asset", "manage_project_settings", "set_layer",
                "TagManager.asset has native actions: add_tag/remove_tag, set_layer/add_layer/remove_layer, add_sorting_layer/remove_sorting_layer.",
                Ex("index", 8, "name", "Interactable"),
                @"TagManager(?:\.asset)?\b").Literals(),
            R("sorting_layers", "manage_project_settings", "list_sorting_layers",
                "Lists sorting layers; add_sorting_layer / remove_sorting_layer edit them.",
                null,
                Member("SortingLayer", "layers")),
            R("settings_set", "manage_project_settings", "set",
                "Writes Project Settings (player, quality, physics, time, editor, …) as one undo step, saved to disk, with before/after per path.",
                Ex("category", "time", "properties", Ex("Fixed Timestep", 0.01)),
                @"\b(?:PlayerSettings|QualitySettings|EditorSettings|GraphicsSettings)\s*\.\s*\w+(?:\s*\.\s*\w+)*" + Assign +
                @"|" + Member("PlayerSettings", @"Set\w+") +
                @"|\bTime\s*\.\s*(?:fixedDeltaTime|maximumDeltaTime|maximumParticleDeltaTime)" + Assign +
                @"|\bPhysics2?D?\s*\.\s*(?:gravity|defaultContactOffset|bounceThreshold|defaultSolverIterations|defaultSolverVelocityIterations|sleepThreshold|queriesHitTriggers|simulationMode)" + Assign),
            R("settings_get", "manage_project_settings", "get",
                "Dumps a Project Settings category as JSON (filter narrows the big 'player' category).",
                Ex("category", "player", "filter", "company"),
                Member("PlayerSettings", @"\w+"))
                .Unless(@"\bPlayerSettings\s*\.\s*\w+(?:\s*\.\s*\w+)*" + Assign + "|" + Member("PlayerSettings", @"Set\w+")),

            // ── Private state via reflection ──────────────────────
            R("nonpublic_invoke", "invoke_member", "call",
                "Calls any method (private included) on a live object or static type — no compile.",
                Ex("target", "/Player", "component", "PlayerController", "member", "ResetState"),
                Member("BindingFlags", "NonPublic"), @"\.\s*Invoke\s*\("),
            R("nonpublic_set", "invoke_member", "set_value",
                "Assigns a private field/property (dotted paths) on a live object — no compile.",
                Ex("target", "/Player", "component", "PlayerController", "path", "m_Health", "value", 100),
                Member("BindingFlags", "NonPublic"), @"\.\s*SetValue\s*\("),
            R("nonpublic_get", "reflect", "get_value",
                "Reads private fields/properties (dotted paths, indexers) of a live object or static type — no compile.",
                Ex("target", "/Player", "component", "PlayerController", "paths", new List<object> { "m_Health", "m_State" }),
                Member("BindingFlags", "NonPublic"))
                .Unless(@"\.\s*(?:Invoke|SetValue)\s*\("),

            // ── Asset authoring ───────────────────────────────────
            R("so_create", "manage_scriptable_object", "create",
                "Creates a ScriptableObject asset with initial field values in one call.",
                Ex("type", "EnemyConfig", "assetPath", "Assets/Data/Enemy.asset", "properties", Ex("speed", 2.5)),
                Member("ScriptableObject", "CreateInstance"), Member("AssetDatabase", "CreateAsset")),
            R("material_create", "manage_material", "create",
                "Creates a .mat asset (shader or copyFrom) in one call.",
                Ex("assetPath", "Assets/Materials/Red.mat"),
                @"\bnew\s+Material\s*\(", Member("AssetDatabase", "CreateAsset")),
            R("material_color", "manage_material", "set_color",
                "Sets a material color property on the asset (saved to disk).",
                Ex("assetPath", "Assets/Materials/Wood.mat", "property", "_BaseColor", "colorValue", Vec(1, 0, 0, 1)),
                @"\.\s*SetColor\s*\(", @"\bMaterial\b|\bsharedMaterials?\b"),
            R("material_property", "manage_material", "set_property",
                "Sets float/int/vector/texture properties and keywords on a material asset.",
                Ex("assetPath", "Assets/Materials/Wood.mat", "property", "_Smoothness", "floatValue", 0.5),
                @"\.\s*(?:SetFloat|SetInt|SetInteger|SetVector|SetTexture|EnableKeyword|DisableKeyword)\s*\(", @"\bMaterial\b|\bsharedMaterials?\b")
                .Unless(@"\bAnimator\b"),
            R("material_shader", "manage_material", "set_shader",
                "Changes a material's shader.",
                Ex("assetPath", "Assets/Materials/Wood.mat", "shader", "Universal Render Pipeline/Lit"),
                @"\.\s*shader" + Assign, @"\bMaterial\b|\bsharedMaterials?\b"),
            R("material_assign", "manage_material", "assign",
                "Assigns a material to a renderer slot.",
                Ex("target", "/Cube", "materialAssetPath", "Assets/Materials/Wood.mat"),
                @"\.\s*sharedMaterials?" + Assign),
            R("texture_create", "manage_texture", "create",
                "Creates procedural PNG textures (solid, checkerboard, gradients, noise, …) as imported assets.",
                Ex("assetPath", "Assets/Textures/Checker.png", "width", 256, "height", 256, "fill", "checkerboard"),
                @"\bnew\s+Texture2D\s*\(", @"\.\s*SetPixels?(?:32)?\s*\(", @"\bEncodeToPNG\b"),
            R("texture_import", "manage_texture", "set_import_settings",
                "Changes texture import settings (type, filter, wrap, max size, compression, sRGB, readable).",
                Ex("assetPath", "Assets/Textures/Icon.png", "textureType", "Sprite"),
                @"\bTextureImporter\b"),

            // ── Asset database ────────────────────────────────────
            R("asset_move", "manage_asset", "move",
                "Moves/renames an asset (GUID and references preserved).",
                Ex("path", "Assets/Old/A.mat", "destination", "Assets/Materials/A.mat"),
                Member("AssetDatabase", "MoveAsset|RenameAsset")),
            R("asset_copy", "manage_asset", "copy",
                "Copies an asset.",
                Ex("path", "Assets/Materials/A.mat", "destination", "Assets/Materials/B.mat"),
                Member("AssetDatabase", "CopyAsset")),
            R("asset_delete", "manage_asset", "delete",
                "Deletes an asset (dryRun previews it).",
                Ex("path", "Assets/Old/A.mat"),
                Member("AssetDatabase", "DeleteAssets?|MoveAssetsToTrash|MoveAssetToTrash")),
            R("asset_dependencies", "manage_asset", "get_dependencies",
                "Lists an asset's dependencies.",
                Ex("path", "Assets/Prefabs/Player.prefab"),
                Member("AssetDatabase", "GetDependencies")),
            R("asset_find", "find_project_assets", null,
                "Finds assets by type, name or label.",
                Ex("type", "Material", "query", "Wood"),
                Member("AssetDatabase", "FindAssets")),

            // ── Scenes ────────────────────────────────────────────
            R("scene_load", "manage_scene", "load",
                "Opens a scene (handles the save-changes prompt policy).",
                Ex("scenePath", "Assets/Scenes/Main.unity"),
                Member("EditorSceneManager", "OpenScene")),
            R("scene_save", "manage_scene", "save",
                "Saves the open scene(s).",
                null,
                Member("EditorSceneManager", "SaveScene|SaveScenes|SaveOpenScenes")),
            R("scene_create", "manage_scene", "create",
                "Creates and opens a new scene.",
                Ex("scenePath", "Assets/Scenes/New.unity"),
                Member("EditorSceneManager", "NewScene")),
            R("scene_hierarchy", "manage_scene", "get_hierarchy",
                "Returns the scene hierarchy (paged, rootOnly/maxDepth).",
                Ex("maxDepth", 2),
                @"\.\s*GetRootGameObjects\s*\("),

            // ── Physics ───────────────────────────────────────────
            R("physics_raycast", "manage_physics", "raycast",
                "Runs a physics raycast and returns the hits.",
                Ex("origin", Ex("x", 0, "y", 10, "z", 0), "direction", Ex("x", 0, "y", -1, "z", 0)),
                Member("Physics", "Raycast|RaycastAll|RaycastNonAlloc|SphereCast|SphereCastAll")),
            R("physics_overlap_sphere", "manage_physics", "overlap_sphere",
                "Lists colliders overlapping a sphere.",
                Ex("center", Ex("x", 0, "y", 0, "z", 0), "radius", 2),
                Member("Physics", "OverlapSphere(?:NonAlloc)?")),
            R("physics_overlap_box", "manage_physics", "overlap_box",
                "Lists colliders overlapping a box.",
                Ex("center", Ex("x", 0, "y", 0, "z", 0), "halfExtents", Ex("x", 1, "y", 1, "z", 1)),
                Member("Physics", "OverlapBox(?:NonAlloc)?")),

            // ── Selection ─────────────────────────────────────────
            R("selection_set", "set_selection", null,
                "Selects objects by name or instance id.",
                Ex("names", new List<object> { "Player" }),
                Member("Selection", "activeObject|activeGameObject|activeTransform|activeInstanceID|activeEntityId|objects") + Assign),
            R("selection_get", "get_selection", null,
                "Returns the current selection (names, ids, paths).",
                null,
                Member("Selection", "activeObject|activeGameObject|activeTransform|objects|gameObjects|transforms"))
                .Unless(Member("Selection", "activeObject|activeGameObject|activeTransform|activeInstanceID|activeEntityId|objects") + Assign),

            // ── Capture ───────────────────────────────────────────
            R("capture_screenshot", "camera_capture", null,
                "Captures the Scene/Game view as PNG (source:'screen' includes overlay UI in play mode).",
                Ex("view", "game", "source", "screen", "outputPath", "Temp/shot.png"),
                Member("ScreenCapture", @"CaptureScreenshot\w*")),
            R("capture_render", "camera_capture", null,
                "Renders the Scene or Game camera to PNG (outputPath, maxResolution for the inline copy).",
                Ex("view", "scene", "width", 1280, "height", 720, "outputPath", "Temp/scene.png"),
                @"\.\s*Render\s*\(\s*\)|\bReadPixels\s*\(", @"\bEncodeTo(?:PNG|JPG)\b")
                .Unless(@"\bScreenCapture\b"),

            // ── Editor state ──────────────────────────────────────
            R("editor_stop", "manage_editor", "stop",
                "Exits play mode (waits through the domain reload).",
                null,
                @"\bEditorApplication\s*\.\s*(?:isPlaying\s*=\s*false\b|ExitPlaymode\b)"),
            R("editor_play", "manage_editor", "play",
                "Enters play mode (waits through the domain reload).",
                null,
                @"\bEditorApplication\s*\.\s*(?:isPlaying" + Assign + @"(?!\s*false\b)|EnterPlaymode\b)"),
            R("editor_pause", "manage_editor", "pause",
                "Pauses/unpauses play mode.",
                null,
                @"\bEditorApplication\s*\.\s*isPaused" + Assign),
            R("editor_step", "manage_editor", "step",
                "Advances one frame while paused.",
                null,
                Member("EditorApplication", "Step")),
            R("editor_compiling", "manage_editor", "is_compiling",
                "Reports compilation state (and compilationFailed) without polling in code.",
                null,
                Member("EditorApplication", "isCompiling") + @"|" + Member("CompilationPipeline", "RequestScriptCompilation")),
            R("editor_refresh", "manage_editor", "refresh_assets",
                "Refreshes the AssetDatabase and waits for the import/compile to settle.",
                null,
                Member("AssetDatabase", "Refresh")),
            R("menu_item", "execute_menu_item", null,
                "Runs a menu item by path.",
                Ex("menuPath", "GameObject/3D Object/Cube"),
                Member("EditorApplication", "ExecuteMenuItem")),
            R("console_read", "read_console", null,
                "Reads console entries (type filter, contains, stack traces) — no LogEntries reflection.",
                Ex("count", 50, "types", new List<object> { "error", "warning" }),
                @"\bLogEntr(?:ies|y)\b|" + Member("Application", "logMessageReceived(?:Threaded)?")).Literals(),

            // ── GameObjects & components ──────────────────────────
            R("go_add_component", "manage_gameobject", "add_component",
                "Adds a component (undoable) and can set its properties in the same call.",
                Ex("target", "/Player", "componentType", "Rigidbody"),
                @"\.\s*AddComponent\s*(?:<|\()"),
            R("go_create", "manage_gameobject", "create",
                "Creates a GameObject or primitive (undoable).",
                Ex("name", "Enemy", "primitiveType", "Cube"),
                @"\bnew\s+GameObject\s*\(|" + Member("GameObject", "CreatePrimitive") + "|" + Member("ObjectFactory", "CreateGameObject")),
            R("go_serialized_edit", "manage_gameobject", "set_properties",
                "Sets serialized component fields by name/propertyPath (all-or-nothing, did-you-mean); use batch for many objects.",
                Ex("target", "/Player", "componentType", "PlayerController", "properties", Ex("speed", 5)),
                @"\bnew\s+SerializedObject\s*\(", @"\.\s*FindProperty\s*\("),
            R("go_set_active", "manage_gameobject", "set_active",
                "Activates/deactivates a GameObject (undoable).",
                Ex("target", "/Enemy", "active", false),
                @"\.\s*SetActive\s*\("),
            R("go_set_parent", "manage_gameobject", "set_parent",
                "Re-parents a GameObject (undoable).",
                Ex("target", "/Enemy", "parentName", "Enemies"),
                @"\.\s*SetParent\s*\(|\btransform\s*\.\s*parent" + Assign),
            R("transform_set", "manage_transform", "set",
                "Sets position/rotation/scale (world or local) in one undoable call.",
                Ex("target", "/Player", "position", Ex("x", 0, "y", 1, "z", 0)),
                @"\.\s*(?:position|localPosition|rotation|localRotation|eulerAngles|localEulerAngles|localScale)" + Assign),
            R("scene_find", "find_scene_objects", null,
                "Finds scene objects with Unity Search syntax (type, name, component filters).",
                Ex("query", "t:Camera"),
                Member("GameObject", "Find|FindWithTag|FindGameObjectsWithTag|FindGameObjectWithTag") +
                @"|\bFind(?:First|Any)?Object(?:s)?(?:ByType|OfType)\b"),

            // ── Build, packages, scripts, tests, animation, profiling ──
            R("build_player", "manage_build", "build",
                "Builds the player (async with build_status) and returns the report.",
                Ex("platform", "StandaloneWindows64", "outputPath", "Builds/Game.exe"),
                Member("BuildPipeline", "BuildPlayer")),
            R("build_scenes", "manage_build", "set_scenes",
                "Replaces the Build Settings scene list.",
                Ex("scenes", new List<object> { "Assets/Scenes/Main.unity" }),
                Member("EditorBuildSettings", "scenes") + Assign),
            R("build_switch", "manage_build", "switch_platform",
                "Switches the active build target.",
                Ex("platform", "Android"),
                Member("EditorUserBuildSettings", "SwitchActiveBuildTarget(?:Async)?")),
            R("packages_add", "manage_packages", "add",
                "Adds a UPM package (waits for resolution).",
                Ex("packageId", "com.unity.cinemachine"),
                @"\bClient\s*\.\s*(?:Add|AddAndRemove)\s*\(", @"\bPackageManager\b"),
            R("unitypackage_import", "manage_asset_store", "import",
                "Imports a .unitypackage non-interactively with a conflict preview (dryRun) and a per-asset outcome.",
                Ex("packagePath", "C:/Downloads/Pack.unitypackage", "dryRun", true),
                Member("AssetDatabase", "ImportPackage") + "|" + Member(@"AssetPackage\s*\.\s*Package", "Import")),
            R("packages_list", "manage_packages", "list",
                "Lists installed UPM packages.",
                null,
                @"\bClient\s*\.\s*(?:List|Search|SearchAll)\s*\(", @"\bPackageManager\b"),
            R("script_write", "manage_script", "create",
                "Writes a C# script under Assets and waits for compilation (reports compile errors).",
                Ex("path", "Scripts/Foo.cs", "content", "public class Foo : UnityEngine.MonoBehaviour { }"),
                Member("File", "WriteAllText|WriteAllLines|AppendAllText"), @"\.cs""").Literals(),
            R("tests_run", "run_tests", "run",
                "Runs Test Runner tests and returns structured results.",
                Ex("mode", "edit", "filter", "MyTests"),
                @"\bTestRunnerApi\b"),
            R("animator_parameter", "manage_animation", "set_parameter",
                "Sets an Animator parameter on a live object.",
                Ex("target", "/Player", "parameterName", "Speed", "parameterValue", 1),
                @"\bAnimator\b", @"\.\s*Set(?:Bool|Trigger|Integer|Float)\s*\("),
            R("animator_controller", "manage_animation", "get_animator_info",
                "Inspects an Animator controller (layers, states, parameters).",
                Ex("target", "/Player"),
                @"\bAnimatorController\b"),
            R("profiler_memory", "manage_profiler", "memory_summary",
                "Returns allocated/reserved/mono memory in one call.",
                null,
                Member("Profiler", "GetTotalAllocatedMemoryLong|GetTotalReservedMemoryLong|GetMonoUsedSizeLong|GetMonoHeapSizeLong|GetRuntimeMemorySizeLong")),
            R("profiler_gc", "manage_profiler", "gc_info",
                "Returns GC collection counts and heap size.",
                null,
                Member("GC", "CollectionCount|GetTotalMemory")),
            R("probuilder_shape", "manage_probuilder", "create_shape",
                "Creates ProBuilder shapes without referencing the package assembly.",
                Ex("shape", "Cube"),
                @"\bShapeGenerator\b|\bProBuilderMesh\s*\.\s*Create\b"),

            // ── Rendering ─────────────────────────────────────────
            R("rendering_bake", "manage_rendering", "bake_lighting",
                "Starts a lightmap bake (async; bake_status / bake_cancel, or wait:true with progress and unity_cancel).",
                Ex("wait", true),
                Member("Lightmapping", "BakeAsync|Bake")),
            R("rendering_pipeline_asset", "manage_rendering", "set_pipeline_asset",
                "Assigns a render pipeline asset to the Graphics default and/or quality levels (one undo step, saved).",
                Ex("asset", "Assets/Settings/URP.asset", "qualityLevel", "all"),
                Member("GraphicsSettings", "defaultRenderPipeline|renderPipelineAsset") + Assign),
            R("rendering_volume_override", "manage_rendering", "add_override",
                "Adds a Volume override (Bloom, ColorAdjustments, …) as a profile sub-asset with parameters, did-you-mean on the type.",
                Ex("profile", "Assets/Settings/PostFX.asset", "type", "Bloom", "parameters", Ex("intensity", 1.0)),
                @"\b(?:VolumeProfile|sharedProfile|profile)\s*\.\s*(?:Add|TryGet)\s*<"),
            R("rendering_renderer_feature", "manage_rendering", "add_renderer_feature",
                "Adds a URP renderer feature as a sub-asset of the renderer data, keeping m_RendererFeatures / m_RendererFeatureMap in sync.",
                Ex("type", "ScreenSpaceAmbientOcclusion"),
                @"\brendererFeatures\s*\.\s*(?:Add|Insert)\s*\("),
            R("rendering_lighting", "manage_rendering", "set_lighting",
                "Sets environment lighting / fog / skybox (RenderSettings) as one undo step.",
                Ex("properties", Ex("fog", true, "fogColor", "#8899AA")),
                Member("RenderSettings", "fog|fogColor|fogMode|fogDensity|ambientMode|ambientIntensity|ambientLight|ambientSkyColor|skybox|sun") + Assign),
        };

        /// <summary>The rules whose patterns match <paramref name="source"/>, in table order, de-duplicated by tool+action.</summary>
        internal static List<Rule> Match(string source)
        {
            var matched = new List<Rule>();
            if (string.IsNullOrWhiteSpace(source)) return matched;
            string stripped = null, withLiterals = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in Rules)
            {
                string text;
                if (rule.OnLiterals) text = withLiterals ??= RunCommandUsage.StripLiteralsAndComments(source, true);
                else text = stripped ??= RunCommandUsage.StripLiteralsAndComments(source);
                var ok = true;
                foreach (var p in rule.All)
                {
                    if (!p.IsMatch(text)) { ok = false; break; }
                }
                if (!ok) continue;
                if (rule.Unless != null && rule.Unless.IsMatch(text)) continue;
                if (seen.Add(rule.Key)) matched.Add(rule);
            }
            return matched;
        }

        /// <summary>
        /// The `toolHints` payload: at most <see cref="MaxHints"/> entries
        /// {tool, action?, reason, example, rule}. Empty when nothing matches.
        /// </summary>
        internal static List<object> Build(string source) => ToPayload(Match(source));

        internal static List<object> ToPayload(List<Rule> rules)
        {
            var list = new List<object>();
            foreach (var rule in rules.Take(MaxHints))
            {
                var hint = new Dictionary<string, object> { { "tool", rule.Tool } };
                if (rule.Action != null) hint["action"] = rule.Action;
                hint["reason"] = rule.Reason;
                hint["example"] = new Dictionary<string, object>(rule.Example);
                hint["rule"] = rule.Id;
                list.Add(hint);
            }
            return list;
        }

        /// <summary>"tool action" keys of every match (uncapped) — what the opt-in usage log aggregates.</summary>
        internal static List<string> Keys(List<Rule> rules) => rules.Select(r => r.Key).ToList();

        // ─── Correctness warnings (`warnings`; never change execution) ───

        // Match a declaration and the statically visible argument at each serializer call.
        // A scratch mirror and an unrelated qualified project DTO can share a simple name.
        private static readonly Regex SerializableType = new Regex(
            @"\[\s*(?:System\s*\.\s*)?Serializable(?:Attribute)?\s*(?:\(\s*\))?\s*(?:,[^\]]*)?\]\s*(?:\[[^\]]+\]\s*)*(?:(?:public|private|protected|internal|sealed|abstract|partial|readonly|new)\s+)*(?:class|struct|record)\s+(?<type>\w+)", Opts);
        private static readonly Regex UnityReadType = new Regex(
            @"\b(?:Editor)?JsonUtility\s*\.\s*FromJson\s*(?:<\s*(?<type>[\w.:]+)\s*>|\(\s*[^,;]+,\s*typeof\s*\(\s*(?<type>[\w.:]+)\s*\))", Opts);
        private static readonly Regex UnityObjectArgument = new Regex(
            @"\b(?:Editor)?JsonUtility\s*\.\s*(?:ToJson\s*\(\s*|FromJsonOverwrite\s*\(\s*[^,;]+,\s*)(?:new\s+(?<type>[\w.:]+)\s*\(|(?<value>\w+)\s*(?=[,)]))", Opts);
        private static readonly Regex VariableDeclaration = new Regex(
            @"(?<![\w.:])(?=(?:var\s+(?<value>\w+)\s*=\s*new\s+(?<type>[\w.:]+)|(?<type>[\w.:]+)\s+(?<value>\w+)))", Opts);

        internal const string CommandTypeSerializerWarning =
            "This code declares a [Serializable] type and calls JsonUtility. Unity's serializer cannot see types declared in run_command code " +
            "(the command assembly is loaded from memory), so their nested arrays/lists can come back null or be dropped without an error. " +
            "Use a [Serializable] type defined in the project, or Dictionary/List data with UnityMCP.MiniJSON.Deserialize / UnityMCP.JsonValue.Serialize.";

        /// <summary>Static warnings about code that compiles but is known not to behave in a command assembly.</summary>
        internal static List<string> Warnings(string source)
        {
            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(source)) return warnings;
            var text = RunCommandUsage.StripLiteralsAndComments(source);
            var types = new HashSet<string>(SerializableType.Matches(text).Cast<Match>().Select(m => m.Groups["type"].Value));
            if (types.Count == 0) return warnings;
            bool Scratch(Match m) => types.Contains(m.Groups["type"].Value);
            var values = new HashSet<string>(VariableDeclaration.Matches(text).Cast<Match>()
                .Where(Scratch).Select(m => m.Groups["value"].Value));
            if (UnityReadType.Matches(text).Cast<Match>().Any(Scratch) ||
                UnityObjectArgument.Matches(text).Cast<Match>().Any(m => Scratch(m) || values.Contains(m.Groups["value"].Value)))
                warnings.Add(CommandTypeSerializerWarning);
            return warnings;
        }
    }
}

#endif
