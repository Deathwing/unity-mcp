// BatchPolicyTests — the curated batchability table for `batch`.

#if UNITY_EDITOR

using System.Collections.Generic;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class BatchPolicyTests
    {
        private static BatchClass Classify(string tool, string action = null, Dictionary<string, object> args = null) =>
            BatchPolicy.Classify(tool, action, args).Class;

        [Test]
        public void AssetAuthoringRequiresExplicitBatchExemptions()
        {
            var dry = new Dictionary<string, object> { ["dryRun"] = true };
            foreach (var action in new[] { "apply_surface", "future_action", null })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("navigation", action, dry));
            foreach (var action in new[] { "agents", "route", "preview_surface", "preview_link", "apply_link" })
                Assert.AreEqual(BatchClass.Ok, Classify("navigation", action));
            foreach (var action in new[] { "apply", "future_action", null })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_input_actions", action, dry));
            foreach (var action in new[] { "query", "validate", "preview" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_input_actions", action));
        }

        [Test]
        public void OnlyRecognizedPreviewsCanBypassAssetAndSessionGuards()
        {
            var dry = new Dictionary<string, object> { ["dryRun"] = true };
            foreach (var action in new[] { "set", "restore", "abandon", "future_action", null })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("game_view", action, dry));
            foreach (var action in new[] { "start", "stop", "clear", "future_action", null })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("trace_ui_events", action, dry));
            Assert.AreEqual(BatchClass.Ok, Classify("game_view", "get"));
            Assert.AreEqual(BatchClass.Ok, Classify("game_view", "list"));
            Assert.AreEqual(BatchClass.Ok, Classify("trace_ui_events", "read"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("retarget_animation", "apply"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("retarget_animation", "future_action", dry));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("design_sync", "apply_sprites"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("design_sync", "apply_recipe"));
            Assert.AreEqual(BatchClass.Ok, Classify("design_sync", "preview_recipe"));
            Assert.AreEqual(BatchClass.Ok, Classify("design_sync", "read_recipe"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("design_sync", "future_action", dry));
            Assert.AreEqual(BatchClass.Ok, Classify("design_sync", "preview_sprites"));
            Assert.AreEqual(BatchClass.Ok, Classify("design_sync", "apply"));
            Assert.AreEqual(BatchClass.Ok, Classify("retarget_animation", "preview"));
            Assert.AreEqual(BatchClass.Ok, Classify("retarget_animation", "apply", dry));
        }

        [Test]
        public void StudioWritesAndModelRevisionsRequireStandaloneCalls()
        {
            foreach (var action in new[] { "prepare", "accept", "revert", "close", "future_action", null })
                Assert.AreEqual(BatchClass.NotBatchable, Classify("studio_review", action));
            Assert.AreEqual(BatchClass.Ok, Classify("studio_review", "inspect"));
            Assert.AreEqual(BatchClass.Ok, Classify("studio_review", "history"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("model_revision", "apply"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("unity_demonstration"));
        }

        [TestCase("slice")]
        [TestCase("create_animation")]
        public void SpriteSheetWritesAreOutsideUndoButPreviewsAreAllowed(string action)
        {
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_sprite_sheet", action));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_sprite_sheet", action,
                new Dictionary<string, object> { ["dryRun"] = true }));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_sprite_sheet", "future_action",
                new Dictionary<string, object> { ["dryRun"] = true }));
        }

        [Test]
        public void GuardedPrefabWritesAreOutsideUndoButSceneEditsAndPreviewsAreAllowed()
        {
            var args = new Dictionary<string, object>
            {
                ["target"] = new Dictionary<string, object> { ["prefabPath"] = "Assets/Fixture.prefab" }
            };
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("guarded_edit", null, args));
            Assert.AreEqual(BatchClass.Ok, Classify("guarded_edit", "inspect", args));
            args["dryRun"] = true;
            Assert.AreEqual(BatchClass.Ok, Classify("guarded_edit", "edit", args));
            args.Remove("dryRun");
            args["target"] = "/Root";
            Assert.AreEqual(BatchClass.Ok, Classify("guarded_edit", "edit", args));
        }

        [Test]
        public void DebugTimelineRecordingCannotRunInABatch()
        {
            foreach (var action in new[] { "start", "stop", "clear", "mark" })
                Assert.AreEqual(BatchClass.NotBatchable, Classify("debug_timeline", action), action);
            Assert.AreEqual(BatchClass.Ok, Classify("debug_timeline", "status"));
            Assert.AreEqual(BatchClass.Ok, Classify("debug_timeline", "read"));
        }

        [TestCase("refactor")]
        [TestCase("inspect_references")]
        [TestCase("find_asset_references")]
        public void IndependentWorkflowsCannotRunInABatch(string tool)
        {
            Assert.AreEqual(BatchClass.NotBatchable, Classify(tool));
        }

        [Test]
        public void UndoTrackedSceneOps_AreOk()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("manage_gameobject", "create"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_gameobject", "add_component"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_gameobject", "destroy"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_transform", "set"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_prefab", "instantiate"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_prefab", "unpack"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_prefab", "revert"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_material", "assign"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_probuilder", "create_shape"));
            Assert.AreEqual(BatchClass.Ok, Classify("set_selection"));
        }

        [Test]
        public void RuntimeAnimationState_IsOutsideTransactionalUndo()
        {
            foreach (var action in new[] { "set_parameter", "play_state", "crossfade" })
            {
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_animation", action), action);
                Assert.AreEqual(BatchClass.Ok, Classify("manage_animation", action,
                    new Dictionary<string, object> { { "dryRun", true } }), action + " dry run");
            }
        }

        [Test]
        public void Reads_AreOk()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("manage_scene", "get_hierarchy"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_asset", "find"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_build", "get_settings"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_editor", "get_state"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_editor", "is_compiling"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_texture", "get_info"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_packages", "list"));
            Assert.AreEqual(BatchClass.Ok, Classify("run_tests", "status"));
            Assert.AreEqual(BatchClass.Ok, Classify("read_console"));
            Assert.AreEqual(BatchClass.Ok, Classify("get_object_data"));
            Assert.AreEqual(BatchClass.Ok, Classify("find_scene_objects"));
            Assert.AreEqual(BatchClass.Ok, Classify("reflect", "search"));
        }

        [Test]
        public void NotBatchable_Tools()
        {
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_command"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_script", "create"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_script", "update"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_script", "delete"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("edit_script"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("apply_text_edits"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("execute_menu_item"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_dialog", "answer"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("batch"));
        }

        [Test]
        public void NotBatchable_Actions()
        {
            foreach (var a in new[] { "play", "pause", "stop", "step", "refresh_assets", "execute_menu_item" })
                Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_editor", a), a);
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_build", "build"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_build", "switch_platform"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_packages", "add"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_packages", "remove"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_tests", "run"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("wait_for", "wait"));
        }

        [Test]
        public void BuildReport_IsOk_UnlessItExportsToDisk()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("manage_build", "build_report"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_build", "build_status"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_build", "build_report",
                new Dictionary<string, object> { { "exportPath", "Builds/Reports/r.json" } }));
        }

        [Test]
        public void UndoStackWipe_SceneLoadAndCreate()
        {
            Assert.AreEqual(BatchClass.UndoStackWipe, Classify("manage_scene", "load"));
            Assert.AreEqual(BatchClass.UndoStackWipe, Classify("manage_scene", "create"));
            Assert.AreEqual(BatchClass.UndoStackWipe, Classify("manage_scene", "Load"), "action match is case-insensitive");
        }

        [Test]
        public void NotBatchableTransactional_AssetWriters()
        {
            foreach (var a in new[] { "move", "copy", "delete", "import" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_asset", a), a);
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_prefab", "apply"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_scene", "save"));
            foreach (var a in new[] { "create", "set_shader", "set_property", "set_color" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_material", a), a);
            foreach (var a in new[] { "create", "create_sprite", "set_import_settings" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_texture", a), a);
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_build", "set_scenes"));
            foreach (var a in new[] { "create", "create_variant", "edit_contents" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_prefab", a), a);
            foreach (var a in new[] { "create", "set" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_scriptable_object", a), a);
        }

        [Test]
        public void AssetReads_AreOk()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("manage_prefab", "get_contents"));
            foreach (var a in new[] { "list_types", "get", "find" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_scriptable_object", a), a);
        }

        [Test]
        public void Verdict_CarriesKindReasonAndSuggestion()
        {
            var v = BatchPolicy.Classify("manage_asset", "delete");
            Assert.AreEqual("not_batchable_transactional", v.Kind);
            Assert.IsFalse(v.IsOk);
            Assert.IsNotEmpty(v.Reason);
            StringAssert.Contains("transactional:false", v.Suggestion);

            var ok = BatchPolicy.Classify("manage_gameobject", "create");
            Assert.IsTrue(ok.IsOk);
            Assert.AreEqual("ok", ok.Kind);

            Assert.AreEqual("not_batchable", BatchPolicy.KindName(BatchClass.NotBatchable));
            Assert.AreEqual("undo_stack_wipe", BatchPolicy.KindName(BatchClass.UndoStackWipe));
        }

        [Test]
        public void Capture_IsOkUnlessItGrabsTheScreen()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("camera_capture"));
            Assert.AreEqual(BatchClass.Ok, Classify("camera_capture", null, new Dictionary<string, object> { { "source", "camera" }, { "includeUI", false } }));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("camera_capture", null, new Dictionary<string, object> { { "includeUI", true } }));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("camera_capture", null, new Dictionary<string, object> { { "includeUI", "true" } }), "string bool");
            Assert.AreEqual(BatchClass.NotBatchable, Classify("camera_capture", null, new Dictionary<string, object> { { "source", "screen" } }));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("camera_capture", null, new Dictionary<string, object> { { "source", "Screen" } }), "case-insensitive");
            Assert.AreEqual(BatchClass.Ok, Classify("capture_multi_angle"));
            Assert.AreEqual(BatchClass.Ok, Classify("capture_multi_angle", null, new Dictionary<string, object> { { "includeUI", true } }),
                "capture_multi_angle has no source/includeUI params — the old screen predicate was dead");
        }

        [Test]
        public void VisualTools_OffscreenIsOk_ScreenAndBaselineWritesAreNot()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("capture_ab"));
            Assert.AreEqual(BatchClass.Ok, Classify("capture_buffers"));
            Assert.AreEqual(BatchClass.Ok, Classify("visual_compare", null, new Dictionary<string, object>
            {
                { "a", "Captures/a.png" }, { "b", new Dictionary<string, object> { { "view", "game" }, { "source", "camera" } } }
            }));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("visual_compare", null, new Dictionary<string, object>
            {
                { "a", "Captures/a.png" }, { "b", new Dictionary<string, object> { { "view", "game" }, { "source", "screen" } } }
            }), "a/b spec grabbing the Game view");

            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("visual_baseline", "check"), "check writes actual/diff PNGs");
            Assert.AreEqual(BatchClass.Ok, Classify("visual_baseline", "list"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("visual_baseline", "check", new Dictionary<string, object> { { "source", "screen" } }));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("visual_baseline", "save"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("visual_baseline", "delete"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("visual_baseline", "save", new Dictionary<string, object> { { "source", "screen" } }),
                "the stricter verdict wins");
        }

        [Test]
        public void UnityPrefix_IsStrippedForEditorTools()
        {
            Assert.AreEqual("manage_gameobject", BatchPolicy.NormalizeToolName("unity_manage_gameobject", out var hadPrefix));
            Assert.IsTrue(hadPrefix);
            Assert.AreEqual("manage_gameobject", BatchPolicy.NormalizeToolName("manage_gameobject", out hadPrefix));
            Assert.IsFalse(hadPrefix);
            Assert.AreEqual(BatchClass.Ok, Classify("unity_manage_gameobject", "create"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("unity_run_command"));
            Assert.AreEqual(BatchClass.UndoStackWipe, Classify("unity_manage_scene", "load"));
        }

        [Test]
        public void LocalServerTools_AreNotBatchable_WithANote()
        {
            foreach (var t in new[] { "unity_get_status", "unity_cancel", "unity_list_tools", "unity_call", "unity_doctor", "unity_install_package", "unity_pipeline", "get_status",
                         "unity_job", "unity_editor_log", "unity_manage_tools", "job" })
            {
                var v = BatchPolicy.Classify(t, null);
                Assert.AreEqual(BatchClass.NotBatchable, v.Class, t);
                StringAssert.Contains("local tool", v.Reason, t);
            }
        }

        [Test]
        public void SimulateInput_OnlyStatusAndListAreBatchable()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("simulate_input"), "defaults to status");
            Assert.AreEqual(BatchClass.Ok, Classify("simulate_input", "status"));
            Assert.AreEqual(BatchClass.Ok, Classify("simulate_input", "list_devices"));
            foreach (var a in new[] { "key_down", "key_up", "key_press", "combo", "type_text", "mouse_move", "mouse_click", "mouse_drag", "scroll", "touch_tap", "touch_swipe", "gamepad", "release_all", "replay" })
                Assert.AreEqual(BatchClass.NotBatchable, Classify("simulate_input", a), a);
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("simulate_input", "record_start"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("simulate_input", "record_stop"));
        }

        [Test]
        public void UiInteract_ReadsOk_EventsNotTransactional_InputClicksNotBatchable()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("ui_interact"), "defaults to hit_test");
            foreach (var a in new[] { "hit_test", "find_elements", "screen_rect", "world_to_screen" })
                Assert.AreEqual(BatchClass.Ok, Classify("ui_interact", a), a);
            foreach (var a in new[] { "click", "set_text", "submit" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("ui_interact", a), a);
            Assert.AreEqual(BatchClass.NotBatchable, Classify("ui_interact", "click", new Dictionary<string, object> { { "via", "input" } }));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("ui_interact", "click", new Dictionary<string, object> { { "via", "event" } }));
        }

        [Test]
        public void AnalyzeMemory_SnapshotReadsAsync_LiveMemoryOk()
        {
            foreach (var a in new[] { "summary", "top_objects", "by_type", "compare", "references" })
                Assert.AreEqual(BatchClass.NotBatchable, Classify("analyze_memory", a), a);
            Assert.AreEqual(BatchClass.NotBatchable, Classify("unity_analyze_memory", "compare"), "unity_ prefix");
            Assert.AreEqual(BatchClass.Ok, Classify("analyze_memory", "live_memory"));
        }

        [Test]
        public void WorldAuthoring_TerrainAddressablesShaderGraph()
        {
            foreach (var a in new[] { "get", "sample_height" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_terrain", a), a);
            foreach (var a in new[] { "create", "set_heights", "import_heightmap", "export_heightmap", "add_layer", "paint_layer", "paint_by_rule", "remove_layer", "add_tree_prototype", "place_trees", "clear_trees", "add_detail", "paint_details" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_terrain", a), a);

            foreach (var a in new[] { "status", "list_groups", "find", "build_status" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_addressables", a), a);
            foreach (var a in new[] { "init", "create_group", "remove_group", "mark", "unmark", "set_address", "add_label", "remove_label" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_addressables", a), a);
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_addressables", "build"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("unity_manage_addressables", "analyze"));

            foreach (var a in new[] { "info", "shader_info" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_shader_graph", a), a);
            foreach (var a in new[] { "create", "create_material", "set_property_default" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_shader_graph", a), a);
        }

        [Test]
        public void UiAuthoring_UitkWritesNotTransactional_ReadsAndUguiOk()
        {
            foreach (var a in new[] { "read", "validate", "get_visual_tree", "render" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_uitk", a), a);
            foreach (var a in new[] { "create_uxml", "create_uss", "write", "edit_uxml", "setup_document", "link_stylesheet", "modify_element" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_uitk", a), a);
            foreach (var a in new[] { "create_canvas", "create_element", "set_rect", "layout", "wire_event", "unwire_event", "list_events" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_ugui", a), a);
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("unity_manage_uitk", "edit_uxml"), "unity_ prefix");
        }

        [Test]
        public void EffectsAndCameras_AssetWritesAreNotTransactional()
        {
            foreach (var a in new[] { "get", "set", "play", "stop", "pause", "restart", "simulate", "list_presets", "create_line", "set_line", "add_trail" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", a), a);
            Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", "create", new Dictionary<string, object> { { "preset", "smoke" } }), "alpha presets use the shipped material");
            Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", "create"), "blank");
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_particles", "create", new Dictionary<string, object> { { "preset", "fire" } }));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", "create", new Dictionary<string, object> { { "preset", "Fire" }, { "material", "Assets/M.mat" } }));

            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_vfx_graph", "create_asset"));
            foreach (var a in new[] { "status", "list_templates", "instantiate", "get_info", "list_exposed", "set_exposed", "reset_exposed", "send_event", "play", "stop", "pause", "reinit", "simulate" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_vfx_graph", a), a);

            Assert.AreEqual(BatchClass.Ok, Classify("manage_cinemachine", "set_blend", new Dictionary<string, object> { { "style", "Cut" } }), "default blend lives on the brain (Undo)");
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_cinemachine", "set_blend", new Dictionary<string, object> { { "from", "A" }, { "to", "B" } }));
            foreach (var a in new[] { "status", "list", "setup_brain", "create_camera", "get", "set", "add_component", "remove_component", "set_priority", "activate" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_cinemachine", a), a);

            foreach (var a in new[] { "get", "frame", "look_through", "align_camera", "set" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_scene_view", a), a);
        }

        [Test]
        public void UnknownTool_IsOkHere()
        {
            // Name validity is the registry's job (UNKNOWN_TOOL); the policy only vetoes.
            Assert.AreEqual(BatchClass.Ok, Classify("no_such_tool", "whatever"));
        }

        private static Dictionary<string, object> A(params (string key, object value)[] entries)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in entries) d[k] = v;
            return d;
        }

        [Test]
        public void MissingAction_IsClassifiedAsTheToolsDefault()
        {
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_tests"), "bare run_tests = list, which returns a Task");
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_tests", "list"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_tests", "cancel"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("wait_for"), "bare wait_for = wait");
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_command"), "bare run_command = run");
            Assert.AreEqual(BatchClass.Ok, Classify("simulate_input"), "bare simulate_input = status");
            Assert.AreEqual("list", BatchPolicy.EffectiveAction("unity_run_tests", null));
            Assert.AreEqual("wait", BatchPolicy.EffectiveAction("wait_for", ""));
            Assert.AreEqual("status", BatchPolicy.EffectiveAction("wait_for", "status"));
            Assert.IsNull(BatchPolicy.EffectiveAction("manage_gameobject", null));
        }

        [Test]
        public void ReadOnlyActions_AreBatchable()
        {
            Assert.AreEqual(BatchClass.Ok, Classify("manage_script", "read"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_script", "list"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_dialog", "get"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_dialog", "get_policy"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_dialog", "set_policy"));
            Assert.AreEqual(BatchClass.Ok, Classify("run_command", null, A(("report", true))));
            Assert.AreEqual(BatchClass.Ok, Classify("run_command", "history"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_command", "run", A(("report", false))));
            Assert.AreEqual(BatchClass.Ok, Classify("wait_for", "wait", A(("async", true))));
            Assert.AreEqual(BatchClass.Ok, Classify("wait_for", null, A(("async", "true"))), "string bool");
            Assert.AreEqual(BatchClass.Ok, Classify("wait_for", "status"));
            Assert.AreEqual(BatchClass.Ok, Classify("frame_debugger", "events"));
            Assert.AreEqual(BatchClass.Ok, Classify("frame_debugger", "events", A(("details", false))));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("frame_debugger", "events", A(("details", true))));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("frame_debugger", "enable"));
        }

        [Test]
        public void DryRunPreviews_OfGatedMutations_AreBatchable()
        {
            var dry = A(("dryRun", true));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_asset", "delete", dry));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_scene", "load", dry), "even an Undo-stack wipe is only a preview");
            Assert.AreEqual(BatchClass.Ok, Classify("manage_project_settings", "remove_tag", dry));
            Assert.AreEqual(BatchClass.Ok, Classify("invoke_member", "call", dry));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_material", "create", dry));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_packages", "add", dry));
            // Actions whose dryRun is not a MutationGate preview stay blocked.
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_material", "set_property", dry), "set_property ignores dryRun");
            Assert.AreEqual(BatchClass.NotBatchable, Classify("run_command", "run", dry), "run_command dryRun still compiles (async)");
            Assert.AreEqual(BatchClass.NotBatchable, Classify("record", "delete", dry));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_asset", "delete", A(("dryRun", false))));
        }

        [Test]
        public void FileWritingCaptures_AndEditorPrefs_AreNotTransactional()
        {
            var output = A(("outputPath", "Captures/x.png"));
            foreach (var t in new[] { "camera_capture", "capture_multi_angle", "capture_editor_window", "capture_ab", "capture_buffers", "visual_compare" })
            {
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify(t, null, output), t);
                Assert.AreEqual(BatchClass.Ok, Classify(t, null, A(("outputPath", "  "))), t + " blank outputPath");
            }
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_uitk", "render", output));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_uitk", "render"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("camera_capture", null, A(("outputPath", "a.png"), ("source", "screen"))), "the stricter verdict wins");
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_editor", "set_authoring_root"));
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_editor", "set_auto_tick"));
            Assert.AreEqual(BatchClass.Ok, Classify("manage_editor", "get_authoring_root"));
        }

        [Test]
        public void InvokeMember_StaticSetValue_IsNotTransactional()
        {
            Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("invoke_member", "set_value", A(("type", "MyGame.Settings"), ("member", "Volume"), ("value", 1))));
            Assert.AreEqual(BatchClass.Ok, Classify("invoke_member", "set_value", A(("target", "/Player"), ("member", "speed"), ("value", 1))));
            Assert.AreEqual(BatchClass.Ok, Classify("invoke_member", "set_value", A(("type", "MyGame.Settings"), ("dryRun", true))));
        }

        [Test]
        public void Particles_WithoutMaterial_OnAPipelineWithoutShippedMaterial_AreNotTransactional()
        {
            var saved = BatchPolicy.PipelineProvider;
            try
            {
                BatchPolicy.PipelineProvider = () => "HDRP";
                foreach (var a in new[] { "create", "create_line", "add_trail" })
                {
                    Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_particles", a), a);
                    Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", a, A(("material", "Assets/M.mat"))), a + " with material");
                    Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", a, A(("dryRun", true))), a + " dryRun");
                }
                BatchPolicy.PipelineProvider = () => "URP";
                Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", "create_line"));
                BatchPolicy.PipelineProvider = () => "BuiltIn";
                Assert.AreEqual(BatchClass.Ok, Classify("manage_particles", "add_trail"));
            }
            finally
            {
                BatchPolicy.PipelineProvider = saved;
            }
        }

        [Test]
        public void ManageRendering_ReadsOk_AssetWritesNotTransactional_BakeNotBatchable()
        {
            foreach (var a in new[] { "pipeline_info", "get_asset_settings", "list_volumes", "get_profile", "list_override_types", "get_camera", "set_camera",
                         "list_renderer_features", "get_lighting", "bake_status" })
                Assert.AreEqual(BatchClass.Ok, Classify("manage_rendering", a), a);
            foreach (var a in new[] { "set_pipeline_asset", "create_urp_asset", "set_asset_settings", "create_volume", "create_profile", "add_override", "set_override",
                         "remove_override", "add_renderer_feature", "set_renderer_feature", "remove_renderer_feature", "set_lighting", "bake_reflection_probes", "bake_cancel", "clear_baked" })
                Assert.AreEqual(BatchClass.NotBatchableTransactional, Classify("manage_rendering", a), a);
            Assert.AreEqual(BatchClass.NotBatchable, Classify("manage_rendering", "bake_lighting"));
            Assert.AreEqual(BatchClass.NotBatchable, Classify("unity_manage_rendering", "bake_lighting"), "unity_ prefix");
        }
    }
}

#endif
