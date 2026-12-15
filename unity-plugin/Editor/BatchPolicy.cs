// BatchPolicy — pure classification of (tool, action) pairs for the `batch`
// tool. Says which ops may run inside a batch at all, which additionally may
// not run inside a TRANSACTIONAL batch (they mutate outside the Undo system,
// so rollback would be a lie), and which wipe the Undo stack (always rejected).
//
// v1: a curated table, audited against Editor/Tools/*.cs. When in doubt a tool
// is listed rather than omitted — a false rejection costs one standalone call,
// a false acceptance costs a rollback that silently did nothing.

#if UNITY_EDITOR

using System;
using System.Linq;
using System.Collections.Generic;

namespace UnityMCP
{
    internal enum BatchClass
    {
        Ok,
        /// <summary>Async, main-thread-escaping, arbitrary code, modal hazard or lives outside the editor.</summary>
        NotBatchable,
        /// <summary>Runs only with transactional:false — its mutation cannot be reverted by Undo.</summary>
        NotBatchableTransactional,
        /// <summary>Clears the Editor Undo stack — never allowed inside a batch.</summary>
        UndoStackWipe
    }

    internal sealed class BatchVerdict
    {
        public BatchClass Class;
        public string Reason;
        public string Suggestion;
        public bool IsOk => Class == BatchClass.Ok;
        /// <summary>Optional `kind` replacing the class name (e.g. "tool_disabled").</summary>
        public string KindOverride;
        /// <summary>Stable snake_case token reported as `kind`.</summary>
        public string Kind => KindOverride ?? BatchPolicy.KindName(Class);
    }

    internal static class BatchPolicy
    {
        public const string UnityPrefix = "unity_";

        private sealed class Rule
        {
            public string Tool;
            /// <summary>null → every action of the tool.</summary>
            public string[] Actions;
            public BatchClass Class;
            public string Reason;
            public string Suggestion;
            /// <summary>Optional: the rule applies only when the op's args satisfy this predicate.</summary>
            public Func<Dictionary<string, object>, bool> ArgsPredicate;
            /// <summary>Optional: actions exempt from a whole-tool rule (Actions == null).</summary>
            public string[] ExceptActions;
            /// <summary>
            /// Actions of this rule whose dryRun:true is a faithful preview (MutationGate:
            /// validate + describe, mutate nothing, synchronous) — such an op is Ok.
            /// "*" = every action the rule matches. null = dryRun does not exempt.
            /// </summary>
            public string[] DryRunActions;
        }

        /// <summary>
        /// Tools implemented by the TS server (advertised as unity_*), not by
        /// the editor plugin — a batch runs inside the editor and cannot reach
        /// them.
        /// </summary>
        public static readonly HashSet<string> LocalServerTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "get_status", "focus_editor", "open_project", "docs", "doctor", "list_editors", "cli",
            "list_players", "player_command", "install_package", "cancel", "list_tools", "call", "pipeline",
            "job", "editor_log", "manage_tools", "preview_asset", "asset_transaction",
            "player_journey", "gameplay_scenario", "multiplayer_scenario", "explore", "debug_session",
            "investigate", "semantic_diff", "project_memory", "demonstration", "performance_regression", "quality_audit",
            "runtime_inspect", "playtest_lab", "bisect", "network_simulation", "balance", "android_device"
        };

        /// <summary>
        /// The value a tool uses when its (optional) `action` param is omitted —
        /// an op without `action` is classified as that action (a bare run_tests
        /// is a `list`, a bare wait_for is a `wait`).
        /// </summary>
        internal static readonly Dictionary<string, string> DefaultActions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "run_tests", "list" },
            { "run_command", "run" },
            { "wait_for", "wait" },
            { "ui_interact", "hit_test" },
            { "simulate_input", "status" },
        };

        /// <summary>The op's effective action: its `action` arg, else the tool's default (null when it has none).</summary>
        public static string EffectiveAction(string tool, string action)
        {
            if (!string.IsNullOrEmpty(action)) return action;
            return DefaultActions.TryGetValue(NormalizeToolName(tool), out var d) ? d : action;
        }

        /// <summary>Render-pipeline name provider for predicates ("URP" | "BuiltIn" | "HDRP" | type name). Swappable by tests.</summary>
        internal static Func<string> PipelineProvider = () => EffectMaterials.Pipeline();

        private static readonly Rule[] Rules =
        {
            DryRun(R("manage_physics",new[]{"create_material","set_material","apply_force"},BatchClass.NotBatchableTransactional,"physics material files and runtime impulses are outside Undo"),"*"),
            R("manage_physics",new[]{"simulate_validation"},BatchClass.NotBatchable,"temporary physics scenes are outside Undo","Call standalone."),
            DryRun(R("manage_timeline",new[]{"play","pause","stop"},BatchClass.NotBatchableTransactional,"Director runtime playback is outside Undo"),"*"),
            R("manage_capabilities",new[]{"record_validation"},BatchClass.NotBatchableTransactional,"validation receipts are saved outside Undo"),
            R("manage_asset_checkpoint",new[]{"restore"},BatchClass.NotBatchable,"restoring may trigger asset imports and a domain reload","Call standalone."),
            DryRun(R("manage_asset_checkpoint",new[]{"create","delete"},BatchClass.NotBatchableTransactional,"checkpoint files are outside Undo"),"*"),
            DryRun(R("manage_animation",new[]{"create_override_controller","set_overrides"},BatchClass.NotBatchableTransactional,"override assets are saved to disk"),"*"),
            DryRun(R("manage_animation",new[]{"play_state","crossfade","set_parameter"},BatchClass.NotBatchableTransactional,"runtime animation state is outside Undo"),"*"),
            DryRun(R("manage_animation_import",new[]{"configure","bake_clip"},BatchClass.NotBatchableTransactional,"imports and baked assets are saved to disk"),"*"),
            Except(R("navigation", null, BatchClass.NotBatchableTransactional,
                "surface bakes create a NavMeshData asset outside Undo"), "agents", "route", "preview_surface", "preview_link", "apply_link"),
            Except(R("manage_input_actions", null, BatchClass.NotBatchableTransactional,
                "input actions are written and imported from disk outside Undo"), "query", "validate", "preview"),
            Except(R("design_sync", null, BatchClass.NotBatchableTransactional,
                "imported Sprite and PSD recipe files are outside Undo"), "preview", "apply", "preview_sprites", "preview_recipe", "read_recipe"),
            DryRun(Except(R("retarget_animation", null, BatchClass.NotBatchableTransactional,
                "new animation clips are saved to disk"), "preview"), "apply"),
            Except(R("trace_ui_events", null, BatchClass.NotBatchableTransactional,
                "UI event observers and trace history are outside Undo"), "read"),
            Except(R("game_view", null, BatchClass.NotBatchableTransactional,
                "Game view changes and restore tokens are outside Undo"), "get", "list"),
            R("asset_preview", null, BatchClass.NotBatchable, "preview lifecycle creates temporary scenes outside Undo", "Use unity_preview_asset standalone."),
            R("audio_engineering", new[] { "create_mixer", "add_group", "set_group_volume" }, BatchClass.NotBatchableTransactional,
                "mixer assets are stored outside scene Undo"),
            R("trace_writes", new[] { "start", "stop", "clear" }, BatchClass.NotBatchable,
                "write tracing changes recording state outside Undo"),
            R("asset_migrate", null, BatchClass.NotBatchable, "a migration owns its preview and Undo group"),
            R("model_revision", null, BatchClass.NotBatchable, "a model revision owns its preview and migration Undo group"),
            Except(R("studio_review", null, BatchClass.NotBatchable, "Studio receipts and source edits are outside scene Undo"),
                "inspect", "history"),
            R("debug_timeline", new[] { "start", "stop", "clear", "mark" }, BatchClass.NotBatchable,
                "changing a debug timeline recording is outside Undo"),
            R("inspect_references", null, BatchClass.NotBatchable,
                "reference inspection yields between owners and can temporarily open scenes"),
            R("refactor", null, BatchClass.NotBatchable,
                "source changes use independent checkpoints and may trigger compilation"),
            R("find_asset_references", null, BatchClass.NotBatchable,
                "reference discovery yields between asset batches"),
            // ── Undo-stack wipe: always rejected ─────────────────────
            DryRun(R("manage_scene", new[] { "load", "create" }, BatchClass.UndoStackWipe,
                "loading or creating a scene clears the Editor Undo stack, which would destroy the batch's ability to revert earlier ops",
                "Call manage_scene load/create standalone before or after the batch."), "*"),

            // ── Not batchable at all ─────────────────────────────────
            Except(R("run_command", null, BatchClass.NotBatchable, "arbitrary code (async, cannot be rolled back); replay re-runs code and clear_history is not undoable",
                "Run run_command standalone; run_command history / get / report:true stay batchable.", args => !GetBoolArg(args, "report")), "history", "get"),
            DryRun(R("invoke_member", new[] { "call" }, BatchClass.NotBatchable, "calls arbitrary methods: unknown side effects outside Undo, and a returned Task would need the main thread the batch holds",
                "Call invoke_member call standalone (dryRun:true previews stay batchable); invoke_member set_value on an object stays batchable."), "*"),
            R("manage_script", new[] { "create", "update", "delete" }, BatchClass.NotBatchable, "script writes wait for compilation (async, domain reload)", "Call manage_script standalone; read/list stay batchable."),
            R("edit_script", null, BatchClass.NotBatchable, "script edits wait for compilation (async, domain reload)", "Call edit_script standalone."),
            R("apply_text_edits", null, BatchClass.NotBatchable, "text edits to C# wait for compilation (async, domain reload)", "Call apply_text_edits standalone."),
            R("execute_menu_item", null, BatchClass.NotBatchable, "menu items can open modal dialogs or enter play mode (async) and would wedge an unattended batch", "Call execute_menu_item standalone."),
            R("manage_editor", new[] { "play", "pause", "stop", "step", "refresh_assets", "execute_menu_item", "observe_artifact_quiescence" }, BatchClass.NotBatchable,
                "play-mode transitions, asset operations and menu items require separate Editor updates", "Call manage_editor standalone."),
            DryRun(R("manage_build", new[] { "build", "switch_platform" }, BatchClass.NotBatchable, "builds and platform switches are long-running and cannot be rolled back", "Call manage_build standalone."), "*"),
            DryRun(R("manage_packages", new[] { "add", "remove" }, BatchClass.NotBatchable, "package changes trigger a domain reload", "Call manage_packages standalone."), "*"),
            R("manage_asset_store", new[] { "inspect", "import", "search_owned", "details", "download" }, BatchClass.NotBatchable,
                "package reads run on a worker thread, imports wait for editor callbacks (and cannot be rolled back), Asset Store requests wait for the network",
                "Call manage_asset_store standalone; status, list_cached and download_status stay batchable."),
            R("manage_asset_store", new[] { "download_cancel" }, BatchClass.NotBatchableTransactional, "aborting an Asset Store download is outside Undo"),
            R("run_tests", new[] { "run", "list", "cancel" }, BatchClass.NotBatchable,
                "test listing and runs are async (the Test Runner answers through editor callbacks that cannot fire while the batch holds the main thread); cancel acts on a run outside the batch",
                "Call run_tests standalone; run_tests status stays batchable."),
            R("wait_for", new[] { "wait" }, BatchClass.NotBatchable, "the batch holds the main thread for its whole turn, so a blocking wait could never observe a change",
                "Run wait_for before or after the batch, or start it with async:true (poll with action status).", args => !GetBoolArg(args, "async")),
            R("manage_dialog", new[] { "answer" }, BatchClass.NotBatchable, "dialog handling runs off the main thread and targets a blocked editor", "Call manage_dialog answer standalone; get / get_policy stay batchable."),
            R("manage_dialog", new[] { "set_policy" }, BatchClass.NotBatchableTransactional, "the dialog policy is editor-session state that Undo does not track"),
            R("batch", null, BatchClass.NotBatchable, "nested batches are not allowed", "Flatten the operations into the outer batch."),
            R("manage_undo", new[] { "undo", "redo" }, BatchClass.NotBatchable,
                "undo/redo walk the Editor Undo stack that a batch relies on for its own rollback (and would revert earlier ops of the same batch)",
                "Call manage_undo standalone; manage_undo history stays batchable."),
            R("camera_capture", null, BatchClass.NotBatchable, "source:\"screen\" / includeUI:true captures are async (they wait for the Game view to render)", "Use source:\"camera\" inside a batch, or capture standalone.", CapturesScreen),
            R("record", new[] { "start", "mark", "stop", "delete", "encode", "encoders" }, BatchClass.NotBatchable,
                "recordings capture across many rendered frames (a batch holds the main thread, so no frame renders), stop/encode/encoders are async (encoders runs ffmpeg probes) and delete removes files outside Undo",
                "Call record standalone; record status/list stay batchable."),
            // Visual regression tools are synchronous offscreen renders (batchable),
            // except captures of the composited Game view: no frame renders while the
            // batch holds the main thread, so the backbuffer would predate earlier ops.
            R("visual_compare", null, BatchClass.NotBatchable, VisualScreenReason, "Use source:\"camera\" capture specs inside a batch, or compare standalone.", VisualSpecUsesScreen),
            R("visual_baseline", new[] { "save", "check" }, BatchClass.NotBatchable, VisualScreenReason, "Use source:\"camera\" inside a batch, or run the baseline standalone.", VisualSpecUsesScreen),
            R("simulate_input", new[] { "key_down", "key_up", "key_press", "combo", "type_text", "mouse_move", "mouse_click", "mouse_drag", "scroll", "touch_tap", "touch_swipe", "gamepad", "release_all", "replay" }, BatchClass.NotBatchable,
                "simulated input is processed over real player frames (every injecting action waits at least one frame), which cannot run while the batch holds the main thread",
                "Call simulate_input standalone (status / list_devices stay batchable); chain it with wait_for to observe the effect."),
            R("simulate_input", new[] { "record_start", "record_stop" }, BatchClass.NotBatchableTransactional, "input recording starts/stops an Input System event trace (and record_stop writes a file) — not tracked by Undo"),
            R("ui_interact", new[] { "click" }, BatchClass.NotBatchable, "via:\"input\" clicks are simulated over real frames (async)", "Call ui_interact click standalone, or use the default via:\"event\".", ClicksViaInput),
            R("ui_interact", new[] { "click", "set_text", "submit" }, BatchClass.NotBatchableTransactional, "UI events run the game's own handlers (onClick, onValueChanged, onSubmit), whose effects Undo cannot revert"),
            R("manage_profiler", new[] { "start", "stop", "clear", "save", "load", "counters", "memory_snapshot" }, BatchClass.NotBatchable,
                "profiler recording, frame sampling and capture/snapshot files are async (they need editor frames) or change global profiler state outside Undo",
                "Call manage_profiler standalone; status, list_counters, list_snapshots and the memory/GC reads stay batchable."),
            R("frame_debugger", new[] { "enable", "disable", "event" }, BatchClass.NotBatchable,
                "the Frame Debugger needs rendered frames (async) and changes global editor state (freezes rendering, pauses play mode)",
                "Call frame_debugger standalone; frame_debugger status and events (details:false) stay batchable."),
            R("frame_debugger", new[] { "events" }, BatchClass.NotBatchable,
                "events with details:true replays every listed event (one rendered replay per event, async)",
                "Call frame_debugger events standalone, or omit details inside a batch.", args => GetBoolArg(args, "details")),

            // ── Batchable only with transactional:false ──────────────
            DryRun(R("manage_asset", new[] { "move", "copy", "delete", "import" }, BatchClass.NotBatchableTransactional, "asset database writes are not tracked by Undo"), "*"),
            DryRun(R("manage_prefab", new[] { "apply" }, BatchClass.NotBatchableTransactional, "applying overrides writes the prefab asset, which Undo does not revert"), "*"),
            DryRun(R("manage_prefab", new[] { "create", "create_variant", "edit_contents" }, BatchClass.NotBatchableTransactional, "writes a prefab asset to disk, which Undo does not revert"), "*"),
            DryRun(R("manage_scriptable_object", new[] { "create", "set" }, BatchClass.NotBatchableTransactional, "the .asset file is written to disk; Undo cannot delete a created asset or un-save a write"), "*"),
            DryRun(R("manage_scene", new[] { "save" }, BatchClass.NotBatchableTransactional, "saving scenes writes to disk"), "*"),
            DryRun(R("manage_material", new[] { "create", "set_shader", "set_property", "set_color" }, BatchClass.NotBatchableTransactional, "the .mat asset is saved to disk"), "create"),
            DryRun(R("manage_texture", new[] { "create", "create_sprite", "set_import_settings" }, BatchClass.NotBatchableTransactional, "texture files and import settings are written to disk"), "create", "create_sprite"),
            DryRun(R("manage_sprite_sheet", null, BatchClass.NotBatchableTransactional, "sprite slicing writes texture metadata and animation creation writes asset files"), "slice", "create_animation"),
            DryRun(Except(R("guarded_edit", null, BatchClass.NotBatchableTransactional,
                "guarded prefab edits write an asset and recovery checkpoint to disk", null, HasGuardedPrefabTarget), "inspect"), "*"),
            DryRun(R("manage_build", new[] { "set_scenes" }, BatchClass.NotBatchableTransactional, "Build Settings are not tracked by Undo"), "*"),
            R("manage_build", new[] { "build_report" }, BatchClass.NotBatchableTransactional, "exportPath writes the report JSON to disk, which Undo cannot revert", null,
                args => args != null && args.TryGetValue("exportPath", out var e) && e != null && e.ToString().Trim().Length > 0),
            DryRun(R("manage_project_settings", new[] { "set", "add_tag", "remove_tag", "set_layer", "add_layer", "remove_layer", "add_sorting_layer", "remove_sorting_layer" },
                BatchClass.NotBatchableTransactional, "project settings are saved to ProjectSettings/*.asset immediately; a rollback would revert them in memory only"), "*"),
            DryRun(R("visual_baseline", new[] { "save", "delete" }, BatchClass.NotBatchableTransactional, "baseline PNG/JSON files are written to / deleted from disk, which Undo cannot revert"), "delete"),
            R("visual_baseline", new[] { "check" }, BatchClass.NotBatchableTransactional, "check writes the current capture (and diff) PNGs next to the baseline, which Undo cannot revert"),
            // Captures that write a PNG to outputPath: the file write is outside Undo.
            R("camera_capture", null, BatchClass.NotBatchableTransactional, OutputPathReason, null, HasOutputPath),
            R("capture_multi_angle", null, BatchClass.NotBatchableTransactional, OutputPathReason, null, HasOutputPath),
            R("capture_editor_window", null, BatchClass.NotBatchableTransactional, OutputPathReason, null, HasOutputPath),
            R("capture_ab", null, BatchClass.NotBatchableTransactional, OutputPathReason, null, HasOutputPath),
            R("capture_buffers", null, BatchClass.NotBatchableTransactional, OutputPathReason, null, HasOutputPath),
            R("visual_compare", null, BatchClass.NotBatchableTransactional, OutputPathReason, null, HasOutputPath),
            R("manage_uitk", new[] { "render" }, BatchClass.NotBatchableTransactional, OutputPathReason, null, HasOutputPath),
            R("manage_editor", new[] { "set_authoring_root", "set_auto_tick" }, BatchClass.NotBatchableTransactional,
                "editor preferences (authoring root, auto-tick) are persisted outside the Undo system"),
            DryRun(R("invoke_member", new[] { "set_value" }, BatchClass.NotBatchableTransactional,
                "a static member (`type` root) is process-wide state that Undo does not track", null, HasStaticTypeRoot), "*"),

            // ── memory analysis ──
            R("analyze_memory", new[] { "summary", "top_objects", "by_type", "compare", "references" }, BatchClass.NotBatchable,
                "reading a memory snapshot is async (loading a .snap takes seconds and yields to the editor between steps)",
                "Call analyze_memory standalone; live_memory stays batchable."),
            // ── end memory analysis ──
            // ── world authoring: terrain / addressables / shader graph ──
            DryRun(R("manage_terrain", new[] { "create", "set_heights", "import_heightmap", "export_heightmap", "add_layer", "paint_layer", "paint_by_rule", "remove_layer", "add_tree_prototype", "place_trees", "clear_trees", "add_detail", "paint_details" },
                BatchClass.NotBatchableTransactional, "TerrainData / TerrainLayer assets and exported heightmaps are saved to disk immediately; a rollback would revert them in memory only"),
                "create", "export_heightmap", "add_layer", "remove_layer", "add_tree_prototype", "add_detail"),
            R("manage_addressables", new[] { "build", "analyze" }, BatchClass.NotBatchable,
                "content builds and analyze rules are long-running build-pipeline runs (they may save scenes) and cannot be rolled back",
                "Call manage_addressables build/analyze standalone (build async:true + build_status to poll)."),
            DryRun(R("manage_addressables", new[] { "init", "create_group", "remove_group", "mark", "unmark", "set_address", "add_label", "remove_label" },
                BatchClass.NotBatchableTransactional, "Addressables settings and group assets are written to disk and are not tracked by Undo"),
                "init", "create_group", "remove_group", "mark", "unmark"),
            DryRun(R("manage_animation", AnimationAuthoring.Actions.Where(a => a != "get_controller" && a != "assign_controller").ToArray(), BatchClass.NotBatchableTransactional,
                "animation assets are saved to disk, which transactional Undo cannot revert"), "*"),
            DryRun(R("manage_timeline", new[] { "create", "create_signal", "add_signal", "update_signal", "remove_signal", "add_track", "update_track", "remove_track", "add_clip", "update_clip", "remove_clip" }, BatchClass.NotBatchableTransactional,
                "Timeline assets are saved to disk, which transactional Undo cannot revert"), "*"),
            DryRun(R("manage_timeline", new[] { "evaluate" }, BatchClass.NotBatchableTransactional, "Timeline evaluation changes animated objects outside Undo"), "*"),
            DryRun(R("manage_shader_graph", new[] { "create", "create_subgraph", "create_material", "set_property_default", "edit_graph" }, BatchClass.NotBatchableTransactional,
                "graph and material files are written and reimported; Undo cannot delete or un-write them"), "*"),
            // ── UI authoring (manage_uitk / manage_ugui) ─────────────
            // manage_ugui is scene authoring through the Undo API (every action Ok).
            // manage_uitk reads (read, validate, get_visual_tree, render) are Ok:
            // render draws synchronously offscreen and restores the panel.
            DryRun(R("manage_uitk", new[] { "create_uxml", "create_uss", "write", "edit_uxml", "setup_document" }, BatchClass.NotBatchableTransactional,
                "UXML/USS files (and setup_document's PanelSettings/theme assets) are written to disk and imported; Undo cannot revert file writes"), "*"),
            R("manage_uitk", new[] { "link_stylesheet", "modify_element" }, BatchClass.NotBatchableTransactional,
                "changes the UXML file on disk (link_stylesheet with path) or the live runtime visual tree, neither of which Undo tracks"),
            // ── rendering ──
            // Reads (pipeline_info, get_*, list_*, bake_status) and set_camera (a scene
            // component, Undo-tracked) stay batchable.
            R("manage_rendering", new[] { "bake_lighting" }, BatchClass.NotBatchable,
                "lightmap baking runs over many editor frames (async, or a long blocking bake) and replaces baked data outside Undo",
                "Call manage_rendering bake_lighting standalone; bake_status stays batchable."),
            DryRun(R("manage_rendering", new[] { "set_pipeline_asset", "create_urp_asset", "set_asset_settings", "create_volume", "create_profile", "add_override", "set_override", "remove_override",
                    "add_renderer_feature", "set_renderer_feature", "remove_renderer_feature", "set_lighting", "bake_reflection_probes", "bake_cancel", "clear_baked" },
                BatchClass.NotBatchableTransactional,
                "pipeline assets, volume profiles, renderer data, LightingSettings and ProjectSettings are saved to disk immediately (bakes write/delete files), which a rollback cannot revert"),
                "set_pipeline_asset", "create_urp_asset", "set_asset_settings", "create_volume", "create_profile", "set_override", "remove_override",
                "add_renderer_feature", "set_renderer_feature", "remove_renderer_feature", "set_lighting", "bake_reflection_probes", "clear_baked"),
            // ── end rendering ──
            // ── effects & cameras ──
            DryRun(R("manage_particles", new[] { "create" }, BatchClass.NotBatchableTransactional,
                "additive presets (fire, sparks, explosion, magic) create the shared additive particle material asset on first use, which Undo does not delete",
                null, CreatesAdditiveParticleMaterial), "*"),
            DryRun(R("manage_particles", new[] { "create", "create_line", "add_trail" }, BatchClass.NotBatchableTransactional,
                "without an explicit material, a render pipeline other than URP/Built-in has no shipped particle material, so one is created as an asset on first use (Undo does not delete it)",
                null, CreatesPipelineFallbackMaterial), "*"),
            DryRun(R("manage_vfx_graph", new[] { "create_asset", "create_subgraph", "edit_graph", "bake_sdf" }, BatchClass.NotBatchableTransactional, "VFX assets are written to disk, which Undo does not revert"), "*"),
            DryRun(R("manage_probuilder", new[] { "topology" }, BatchClass.NotBatchableTransactional, "Saved meshes are outside scene Undo"), "*"),
            R("character_lab", new[] { "apply_rig" }, BatchClass.NotBatchableTransactional, "Saved skins and prefabs are outside scene Undo"),
            R("manage_cinemachine", new[] { "set_blend" }, BatchClass.NotBatchableTransactional,
                "custom blends (from/to) are written into the CinemachineBlenderSettings asset (created on first use) and saved to disk",
                null, args => args != null && (args.ContainsKey("from") || args.ContainsKey("to"))),
        };

        /// <summary>manage_particles create of an additive preset without an explicit material.</summary>
        internal static bool CreatesAdditiveParticleMaterial(Dictionary<string, object> args)
        {
            if (args == null) return false;
            if (args.TryGetValue("material", out var m) && m != null && m.ToString().Length > 0) return false;
            var preset = args.TryGetValue("preset", out var p) && p != null ? p.ToString().Trim().ToLowerInvariant() : "blank";
            return preset == "fire" || preset == "sparks" || preset == "explosion" || preset == "magic";
        }

        private const string VisualScreenReason =
            "source:\"screen\" reads the composited Game view backbuffer, which no frame refreshes while the batch holds the main thread (the image would predate earlier ops)";

        /// <summary>
        /// visual_compare / visual_baseline args that capture the composited Game
        /// view: top-level source/includeUI (baseline save) or an a/b capture spec
        /// with source:"screen". A stored screen-source baseline re-checked by name
        /// cannot be detected from the args (the spec lives in its sidecar).
        /// </summary>
        internal static bool VisualSpecUsesScreen(Dictionary<string, object> args)
        {
            if (args == null) return false;
            if (CapturesScreen(args)) return true;
            foreach (var key in new[] { "a", "b" })
            {
                if (args.TryGetValue(key, out var spec) && spec is Dictionary<string, object> d && CapturesScreen(d))
                    return true;
            }
            return false;
        }

        /// <summary>ui_interact click args routing the click through simulate_input (via:"input").</summary>
        internal static bool ClicksViaInput(Dictionary<string, object> args) =>
            args != null && args.TryGetValue("via", out var via) && via != null &&
            string.Equals(via.ToString(), "input", StringComparison.OrdinalIgnoreCase);

        private static Rule R(string tool, string[] actions, BatchClass cls, string reason, string suggestion = null, Func<Dictionary<string, object>, bool> predicate = null) =>
            new Rule { Tool = tool, Actions = actions, Class = cls, Reason = reason, Suggestion = suggestion, ArgsPredicate = predicate };

        private static Rule Except(Rule rule, params string[] exemptActions)
        {
            rule.ExceptActions = exemptActions;
            return rule;
        }

        /// <summary>Marks actions of <paramref name="rule"/> whose dryRun:true is a faithful, synchronous preview ("*" = all).</summary>
        private static Rule DryRun(Rule rule, params string[] actions)
        {
            rule.DryRunActions = actions;
            return rule;
        }

        private const string OutputPathReason = "outputPath writes the PNG to disk, which Undo cannot revert";

        internal static bool GetBoolArg(Dictionary<string, object> args, string key)
        {
            if (args == null || !args.TryGetValue(key, out var v) || v == null) return false;
            if (v is bool b) return b;
            return bool.TryParse(v.ToString(), out var pb) && pb;
        }

        /// <summary>Capture args that write a file (a non-empty outputPath).</summary>
        internal static bool HasOutputPath(Dictionary<string, object> args) =>
            args != null && args.TryGetValue("outputPath", out var o) && o != null && o.ToString().Trim().Length > 0;

        private static bool HasGuardedPrefabTarget(Dictionary<string, object> args) =>
            args != null && args.TryGetValue("target", out var target) &&
            target is Dictionary<string, object> selector && selector.ContainsKey("prefabPath");

        /// <summary>invoke_member args rooted at a static `type` (no object target).</summary>
        internal static bool HasStaticTypeRoot(Dictionary<string, object> args)
        {
            if (args == null || !args.TryGetValue("type", out var t) || t == null || t.ToString().Trim().Length == 0) return false;
            return !(args.TryGetValue("target", out var target) && target != null && target.ToString().Length > 0);
        }

        /// <summary>
        /// manage_particles create/create_line/add_trail without a material under a
        /// pipeline that ships no particle material (anything but URP / Built-in):
        /// EffectMaterials creates one as an asset.
        /// </summary>
        internal static bool CreatesPipelineFallbackMaterial(Dictionary<string, object> args)
        {
            if (args != null && args.TryGetValue("material", out var m) && m != null && m.ToString().Length > 0) return false;
            string pipeline;
            try { pipeline = PipelineProvider?.Invoke() ?? "BuiltIn"; }
            catch { return true; }
            return pipeline != "URP" && pipeline != "BuiltIn";
        }

        /// <summary>camera_capture/capture_multi_angle args asking for the composited Game view.</summary>
        internal static bool CapturesScreen(Dictionary<string, object> args)
        {
            if (args == null) return false;
            if (args.TryGetValue("includeUI", out var ui) && ui != null)
            {
                if (ui is bool b && b) return true;
                if (bool.TryParse(ui.ToString(), out var pb) && pb) return true;
            }
            if (args.TryGetValue("source", out var src) && src != null &&
                string.Equals(src.ToString(), "screen", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        /// <summary>Strips a leading `unity_` (the TS server's advertised prefix).</summary>
        public static string NormalizeToolName(string tool, out bool hadPrefix)
        {
            hadPrefix = false;
            if (string.IsNullOrEmpty(tool)) return tool ?? "";
            var t = tool.Trim();
            if (t.StartsWith(UnityPrefix, StringComparison.Ordinal))
            {
                hadPrefix = true;
                t = t.Substring(UnityPrefix.Length);
            }
            return t;
        }

        public static string NormalizeToolName(string tool) => NormalizeToolName(tool, out _);

        public static string KindName(BatchClass c)
        {
            switch (c)
            {
                case BatchClass.NotBatchable: return "not_batchable";
                case BatchClass.NotBatchableTransactional: return "not_batchable_transactional";
                case BatchClass.UndoStackWipe: return "undo_stack_wipe";
                default: return "ok";
            }
        }

        /// <summary>
        /// Classifies an op. <paramref name="tool"/> may carry a `unity_`
        /// prefix; <paramref name="action"/> is the op's `action` arg (null when
        /// absent); <paramref name="args"/> feeds rules with an ArgsPredicate.
        /// Unknown tools are Ok here — name validity is checked elsewhere.
        /// </summary>
        public static BatchVerdict Classify(string tool, string action, Dictionary<string, object> args = null)
        {
            var name = NormalizeToolName(tool, out var hadPrefix);
            // An omitted action means the tool's default (a bare run_tests lists, a bare wait_for waits).
            action = EffectiveAction(name, action);
            var dryRun = GetBoolArg(args, "dryRun");

            if (LocalServerTools.Contains(name))
                return new BatchVerdict
                {
                    Class = BatchClass.NotBatchable,
                    Reason = $"'{(hadPrefix ? UnityPrefix : "")}{name}' is a local tool of the MCP server process, not an editor tool — a batch runs inside the Unity Editor and cannot reach it",
                    Suggestion = "Call it standalone, outside the batch."
                };

            BatchVerdict best = null;
            foreach (var rule in Rules)
            {
                if (!string.Equals(rule.Tool, name, StringComparison.Ordinal)) continue;
                if (rule.Actions != null)
                {
                    if (action == null) continue;
                    var hit = false;
                    foreach (var a in rule.Actions)
                        if (string.Equals(a, action, StringComparison.OrdinalIgnoreCase)) { hit = true; break; }
                    if (!hit) continue;
                }
                if (rule.ArgsPredicate != null && !rule.ArgsPredicate(args)) continue;
                if (rule.ExceptActions != null && action != null)
                {
                    var exempt = false;
                    foreach (var a in rule.ExceptActions)
                        if (string.Equals(a, action, StringComparison.OrdinalIgnoreCase)) { exempt = true; break; }
                    if (exempt) continue;
                }
                // A MutationGate preview (dryRun:true) of an action that honours it mutates nothing.
                if (dryRun && rule.DryRunActions != null)
                {
                    var preview = false;
                    foreach (var a in rule.DryRunActions)
                        if (a == "*" || (action != null && string.Equals(a, action, StringComparison.OrdinalIgnoreCase))) { preview = true; break; }
                    if (preview) continue;
                }

                var verdict = new BatchVerdict
                {
                    Class = rule.Class,
                    Reason = rule.Reason,
                    Suggestion = rule.Suggestion ?? (rule.Class == BatchClass.NotBatchableTransactional
                        ? "Run the batch with transactional:false (no rollback), or call this tool standalone."
                        : "Call this tool standalone.")
                };
                // Severity order: UndoStackWipe > NotBatchable > NotBatchableTransactional.
                if (best == null || Severity(verdict.Class) > Severity(best.Class)) best = verdict;
            }
            return best ?? new BatchVerdict { Class = BatchClass.Ok };
        }

        private static int Severity(BatchClass c)
        {
            switch (c)
            {
                case BatchClass.UndoStackWipe: return 3;
                case BatchClass.NotBatchable: return 2;
                case BatchClass.NotBatchableTransactional: return 1;
                default: return 0;
            }
        }
    }
}

#endif
