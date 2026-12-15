import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { queryCatalog, type CatalogEntry } from "./tool-catalog.js";
import { EXPERIMENTAL_TOOLS, toolStability } from "./tool-stability.js";
import { ALWAYS_ADVERTISED, CORE_TOOLS } from "./tool-surface.js";

interface Generator {
	collectRows(): { local: Array<{ name: string }>; unity: Array<{ name: string }> };
}

// scripts/ sits outside tsconfig's rootDir, so load the module through a computed specifier.
const gen = (await import(new URL("../scripts/gen-readme-tools.ts", import.meta.url).href)) as Generator;

test("every experimental tool is a documented tool", () => {
	const rows = gen.collectRows();
	const documented = new Set([...rows.local, ...rows.unity].map((row) => row.name));
	const unknown = [...EXPERIMENTAL_TOOLS].filter((name) => !documented.has(name));
	assert.deepEqual(unknown, [], "a renamed or removed tool is still listed in src/tool-stability.ts");
});

// The stable set changes only on purpose: a tool reaches it in the release that takes it out of EXPERIMENTAL_TOOLS.
const STABLE_TOOLS = [
	"unity_analyze_memory",
	"unity_analyze_profiler",
	"unity_apply_text_edits",
	"unity_asset_preview",
	"unity_asset_transaction",
	"unity_batch",
	"unity_call",
	"unity_camera_capture",
	"unity_cancel",
	"unity_capture_ab",
	"unity_capture_buffers",
	"unity_capture_editor_window",
	"unity_capture_multi_angle",
	"unity_cli",
	"unity_docs",
	"unity_doctor",
	"unity_edit_script",
	"unity_editor_log",
	"unity_evaluate_expression",
	"unity_execute_menu_item",
	"unity_find_asset_references",
	"unity_find_in_file",
	"unity_find_project_assets",
	"unity_find_scene_objects",
	"unity_focus_editor",
	"unity_frame_debugger",
	"unity_get_object_data",
	"unity_get_selection",
	"unity_get_status",
	"unity_install_package",
	"unity_invoke_member",
	"unity_job",
	"unity_list_editors",
	"unity_list_players",
	"unity_list_tools",
	"unity_manage_addressables",
	"unity_manage_animation",
	"unity_manage_animation_import",
	"unity_manage_asset",
	"unity_manage_asset_checkpoint",
	"unity_manage_asset_store",
	"unity_manage_build",
	"unity_manage_capabilities",
	"unity_manage_cinemachine",
	"unity_manage_dialog",
	"unity_manage_editor",
	"unity_manage_gameobject",
	"unity_manage_material",
	"unity_manage_packages",
	"unity_manage_particles",
	"unity_manage_physics",
	"unity_manage_prefab",
	"unity_manage_probuilder",
	"unity_manage_profiler",
	"unity_manage_project_settings",
	"unity_manage_rendering",
	"unity_manage_scene",
	"unity_manage_scene_view",
	"unity_manage_script",
	"unity_manage_scriptable_object",
	"unity_manage_shader_graph",
	"unity_manage_sprite_sheet",
	"unity_manage_terrain",
	"unity_manage_texture",
	"unity_manage_timeline",
	"unity_manage_tools",
	"unity_manage_transform",
	"unity_manage_ugui",
	"unity_manage_uitk",
	"unity_manage_undo",
	"unity_manage_vfx_graph",
	"unity_observe_editor_exit",
	"unity_open_project",
	"unity_pipeline",
	"unity_player_command",
	"unity_player_firewall",
	"unity_player_journey",
	"unity_preview_asset",
	"unity_profile_player",
	"unity_read_console",
	"unity_record",
	"unity_reflect",
	"unity_run_command",
	"unity_run_tests",
	"unity_set_selection",
	"unity_simulate_input",
	"unity_ui_interact",
	"unity_verify_asset_dependencies",
	"unity_visual_baseline",
	"unity_visual_compare",
	"unity_wait_for",
];

test("every documented tool is experimental or in the stable list, never both", () => {
	const rows = gen.collectRows();
	const documented = [...rows.local, ...rows.unity].map((row) => row.name);
	const stable = new Set(STABLE_TOOLS);
	assert.deepEqual(documented.filter((name) => !EXPERIMENTAL_TOOLS.has(name) && !stable.has(name)), [], "add a new tool to EXPERIMENTAL_TOOLS in src/tool-stability.ts");
	assert.deepEqual(STABLE_TOOLS.filter((name) => EXPERIMENTAL_TOOLS.has(name)), [], "a tool is listed as stable and as experimental");
	assert.deepEqual(STABLE_TOOLS.filter((name) => !documented.includes(name)), [], "a renamed or removed tool is still in the stable list");
});

test("the default tool list is stable", () => {
	for (const name of [...CORE_TOOLS, ...ALWAYS_ADVERTISED]) assert.equal(toolStability(name), "stable", name);
});

test("listings name the stability of an experimental tool with its whole description only", () => {
	const entries: CatalogEntry[] = [
		{ name: "unity_flight_recorder", source: "local", description: "Record incidents. Export a timeline." },
		{ name: "unity_get_status", source: "local", description: "Report the bridge. Add a project path." },
	];
	const full = queryCatalog(entries, {}).tools!;
	assert.equal(full.find((tool) => tool.name === "unity_flight_recorder")!.stability, "experimental");
	assert.equal("stability" in full.find((tool) => tool.name === "unity_get_status")!, false);

	for (const query of [{ descriptions: "summary" as const }, { compact: true }]) {
		for (const tool of queryCatalog(entries, query).tools!) assert.equal("stability" in tool, false, tool.name);
	}
});
