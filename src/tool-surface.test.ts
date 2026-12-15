import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { parseDisabledUnityTools } from "./disabled-tools.js";
import {
	ALWAYS_ADVERTISED,
	advertisedTools,
	CORE_TOOLS,
	createToolSurface,
	MANAGE_TOOLS_TOOL,
	parseToolProfile,
	routeUnityCall,
	ToolProfile,
	withLocalToolCandidates,
	type SurfaceTool,
} from "./tool-surface.js";
import { LOCAL_TOOL_TAGS } from "./tool-catalog.js";

type Result = Record<string, unknown>;

function tool(name: string, tags: string[] = []): SurfaceTool {
	return { tool: { name, inputSchema: { type: "object" } } as Tool, tags };
}

const CATALOG: SurfaceTool[] = [
	tool("unity_list_tools", ["control"]),
	tool("unity_call", ["control"]),
	tool("unity_manage_tools", ["control"]),
	tool("unity_get_status", ["setup"]),
	tool("unity_doctor", ["setup"]),
	tool("unity_editor_log", ["observability"]),
	tool("unity_install_package", ["setup"]),
	tool("unity_run_command", ["scripts/eval"]),
	tool("unity_edit_script", ["scripts"]),
	tool("unity_manage_scene", ["scenes"]),
	tool("unity_manage_prefab", ["prefabs"]),
	tool("unity_camera_capture", ["capture"]),
	tool("unity_capture_multi_angle", ["capture"]),
	tool("unity_manage_build", ["build"]),
	tool("unity_manage_animation", ["animation"]),
];

const names = (tools: Tool[]) => tools.map((t) => t.name).sort();

test("profile parsing: blank is core; keywords, tags and tool names; dedupe and normalization", () => {
	assert.deepEqual(parseToolProfile(undefined), { name: "core", selectors: [{ kind: "core" }] });
	assert.deepEqual(parseToolProfile("  , "), { name: "core", selectors: [{ kind: "core" }] });
	assert.deepEqual(parseToolProfile("full"), { name: "full", selectors: [{ kind: "all" }] });
	assert.deepEqual(parseToolProfile("ALL").selectors, [{ kind: "all" }]);
	const p = parseToolProfile(" core, Prefabs ,capture,core, unity_manage_build , /scripts/eval/ ");
	assert.equal(p.name, "core,prefabs,capture,unity_manage_build,scripts/eval");
	assert.deepEqual(p.selectors, [
		{ kind: "core" },
		{ kind: "any", value: "prefabs" },
		{ kind: "any", value: "capture" },
		{ kind: "any", value: "unity_manage_build" },
		{ kind: "any", value: "scripts/eval" },
	]);
});

test("core profile: the curated set plus the always-advertised meta tools", () => {
	assert.equal(CORE_TOOLS.length + ALWAYS_ADVERTISED.size, 25, "the documented 25-tool core");
	for (const name of ["unity_get_status", "unity_doctor", "unity_job", "unity_cancel", "unity_editor_log", "unity_run_command", "unity_open_project", "unity_camera_capture"]) {
		assert.ok(CORE_TOOLS.includes(name), name);
	}
	for (const name of CORE_TOOLS) assert.ok(!ALWAYS_ADVERTISED.has(name), `${name} is already always advertised`);
	const profile = new ToolProfile(parseToolProfile("core"));
	assert.deepEqual(names(advertisedTools(CATALOG, profile, new Set())), [
		"unity_call",
		"unity_camera_capture",
		"unity_doctor",
		"unity_edit_script",
		"unity_editor_log",
		"unity_get_status",
		"unity_list_tools",
		"unity_manage_scene",
		"unity_manage_tools",
		"unity_run_command",
	]);
});

test("full profile advertises everything; a custom profile mixes core, tags and tool names", () => {
	const full = new ToolProfile(parseToolProfile("full"));
	assert.equal(advertisedTools(CATALOG, full, new Set()).length, CATALOG.length);

	const custom = new ToolProfile(parseToolProfile("core,capture,manage_build"));
	const shown = names(advertisedTools(CATALOG, custom, new Set()));
	for (const n of ["unity_camera_capture", "unity_capture_multi_angle", "unity_manage_build", "unity_get_status"]) assert.ok(shown.includes(n), n);
	for (const n of ["unity_manage_prefab", "unity_manage_animation", "unity_install_package"]) assert.ok(!shown.includes(n), n);

	// Tags are segment-aware: "scripts" covers scripts/eval.
	const scripts = new ToolProfile(parseToolProfile("scripts"));
	assert.deepEqual(names(advertisedTools(CATALOG, scripts, new Set())).filter((n) => !ALWAYS_ADVERTISED.has(n)), ["unity_edit_script", "unity_run_command"]);
});

test("UNITY_MCP_DISABLED_TOOLS wins over every profile, even for the meta tools", () => {
	const disabled = parseDisabledUnityTools("run_command,unity_manage_tools,camera_capture");
	for (const profileName of ["full", "core", "core,capture"]) {
		const shown = names(advertisedTools(CATALOG, new ToolProfile(parseToolProfile(profileName)), disabled));
		assert.ok(!shown.includes("unity_run_command"), profileName);
		assert.ok(!shown.includes("unity_manage_tools"), profileName);
		assert.ok(!shown.includes("unity_camera_capture"), profileName);
	}
});

test("session operations: the last matching operation wins, reset restores the startup profile", () => {
	const profile = new ToolProfile(parseToolProfile("core"));
	const visible = (n: string) => profile.isAdvertised(n, CATALOG.find((t) => t.tool.name === n)?.tags ?? []);
	assert.equal(visible("unity_manage_prefab"), false);
	profile.apply("activate", [{ kind: "tag", value: "prefabs" }, { kind: "tag", value: "capture" }]);
	assert.equal(visible("unity_manage_prefab"), true);
	profile.apply("deactivate", [{ kind: "tool", value: "unity_camera_capture" }]);
	assert.equal(visible("unity_camera_capture"), false);
	assert.equal(visible("unity_capture_multi_angle"), true);
	profile.apply("deactivate", [{ kind: "core" }]);
	assert.equal(visible("unity_run_command"), false);
	assert.equal(visible("unity_list_tools"), true, "meta tools cannot be deactivated");
	profile.apply("activate", [{ kind: "tag", value: "capture" }]);
	assert.equal(visible("unity_camera_capture"), true, "re-activating the tag beats the earlier tool deactivation");
	assert.deepEqual(profile.sessionChanges, ["+prefabs", "-unity_camera_capture", "-core", "+capture"]);
	profile.reset();
	assert.deepEqual(profile.sessionChanges, []);
	assert.equal(visible("unity_manage_prefab"), false);
	assert.equal(visible("unity_run_command"), true);
});

function surfaceFor(profileName: string, disabled: ReadonlySet<string> = new Set<string>()) {
	const profile = new ToolProfile(parseToolProfile(profileName));
	let notified = 0;
	const catalog = [...CATALOG];
	const surface = createToolSurface({
		profile,
		disabled,
		catalog: () => catalog,
		notifyListChanged: () => {
			notified += 1;
		},
	});
	return { surface, catalog, notified: () => notified };
}

test("unity_manage_tools activate/deactivate emits tools/list_changed only when the advertised set changes", async () => {
	const { surface, notified } = surfaceFor("core");
	const status = await surface.manage({}) as Result;
	assert.equal(status.action, "status");
	assert.equal(status.profile, "core");
	assert.ok((status.hiddenTools as string[]).includes("unity_manage_prefab"));
	// camera_capture is in core; the other capture tool is hidden.
	assert.equal((status.hiddenByTag as Record<string, number>).capture, 1);

	const activated = await surface.manage({ action: "activate", tags: ["prefabs", "capture"] }) as Result;
	assert.equal(activated.changed, true);
	assert.equal(activated.listChangedSent, true);
	assert.deepEqual(activated.added, ["unity_capture_multi_angle", "unity_manage_prefab"]);
	assert.equal(notified(), 1);
	assert.ok(names(surface.advertised()).includes("unity_manage_prefab"));

	const again = await surface.manage({ action: "activate", tags: "prefabs" }) as Result;
	assert.equal(again.changed, false, "no-op activation");
	assert.equal(notified(), 1, "no notification for a no-op");

	const removed = await surface.manage({ action: "deactivate", tools: ["camera_capture"] }) as Result;
	assert.deepEqual(removed.removed, ["unity_camera_capture"]);
	assert.equal(notified(), 2);

	const pinned = await surface.manage({ action: "deactivate", tools: ["unity_call"] }) as Result;
	assert.equal(pinned.changed, false);
	assert.match((pinned.notes as string[]).join(" "), /Always advertised/);

	const reset = await surface.manage({ action: "reset" }) as Result;
	assert.deepEqual(reset.removed, ["unity_capture_multi_angle", "unity_manage_prefab"]);
	assert.equal(notified(), 3);
	assert.equal((surface.describe() as Result).sessionChanges, undefined);

	await assert.rejects(surface.manage({ action: "activate" }), /requires tags and\/or tools/);
	await assert.rejects(surface.manage({ action: "explode" }), /Unknown action/);
});

test("activating a denylisted tool keeps it hidden and says why; unknown names are kept for later", async () => {
	const { surface, catalog, notified } = surfaceFor("core", parseDisabledUnityTools("manage_build"));
	const r = await surface.manage({ action: "activate", tools: ["manage_build", "manage_future_thing"] }) as Result;
	assert.equal(r.changed, false);
	assert.equal(notified(), 0);
	const notes = (r.notes as string[]).join(" ");
	assert.match(notes, /UNITY_MCP_DISABLED_TOOLS.*unity_manage_build/);
	assert.match(notes, /'unity_manage_future_thing' matches no known tool yet/);

	// The tool appears later (e.g. after a plugin recompile): the activation applies.
	catalog.push(tool("unity_manage_future_thing", ["future"]));
	assert.ok(names(surface.advertised()).includes("unity_manage_future_thing"));
	assert.ok(!names(surface.advertised()).includes("unity_manage_build"));
});

test("unity_call routing ignores the profile: hidden tools are reached, only the denylist refuses", () => {
	const profile = new ToolProfile(parseToolProfile("core"));
	assert.equal(profile.isAdvertised("unity_manage_animation", ["animation"]), false, "hidden under core");
	const disabled = parseDisabledUnityTools("manage_build");
	const isLocal = (n: string) => n === "unity_doctor" || n === "unity_manage_tools";
	assert.deepEqual(routeUnityCall("manage_animation", { disabled, isLocal }), { kind: "unity", tool: "manage_animation" });
	assert.deepEqual(routeUnityCall("unity_manage_animation", { disabled, isLocal }), { kind: "unity", tool: "manage_animation" });
	assert.deepEqual(routeUnityCall("doctor", { disabled, isLocal }), { kind: "local", tool: "unity_doctor" });
	assert.deepEqual(routeUnityCall("manage_build", { disabled, isLocal }), { kind: "disabled", tool: "unity_manage_build" });
	assert.deepEqual(routeUnityCall("pipeline:bake", { disabled, isLocal }), { kind: "pipeline", command: "bake" });
	assert.deepEqual(routeUnityCall("list_tools", { disabled, isLocal }), { kind: "list_tools" });
	assert.deepEqual(routeUnityCall("unity_call", { disabled, isLocal }), { kind: "self" });
	assert.equal(routeUnityCall("", { disabled, isLocal }).kind, "invalid");
	assert.equal(routeUnityCall(42, { disabled, isLocal }).kind, "invalid");
});

test("an UNKNOWN_TOOL reply gains the local tools the name points at; other results pass unchanged", () => {
	const local = ["unity_get_status", "unity_doctor", "unity_job", "unity_list_players"];
	const unknown = { error: "Unknown tool: status", code: "UNKNOWN_TOOL", candidates: [{ tool: "run_tests", action: "status" }] };
	assert.deepEqual(withLocalToolCandidates(unknown, "status", local), {
		...unknown,
		candidates: [{ tool: "run_tests", action: "status" }, { tool: "unity_get_status", source: "local" }],
	});
	assert.deepEqual((withLocalToolCandidates({ error: "x", code: "UNKNOWN_TOOL" }, "unity_players", local) as { candidates: unknown }).candidates,
		[{ tool: "unity_list_players", source: "local" }], "a segment of a local name, with or without unity_");
	const noMatch = { error: "Unknown tool: reflct", code: "UNKNOWN_TOOL", didYouMean: "reflect" };
	assert.equal(withLocalToolCandidates(noMatch, "reflct", local), noMatch);
	const other = { error: "bad", code: "INVALID_ARGS" };
	assert.equal(withLocalToolCandidates(other, "status", local), other);
	const ok = { ok: true };
	assert.equal(withLocalToolCandidates(ok, "status", local), ok);
});

// Regression: the pipeline: route was checked before the denylist, so
// UNITY_MCP_DISABLED_TOOLS=unity_pipeline left every pipeline command callable.
test("disabling unity_pipeline also refuses unity_call {tool:'pipeline:…'}", () => {
	const isLocal = () => false;
	for (const spec of ["unity_pipeline", "pipeline"]) {
		const disabled = parseDisabledUnityTools(spec);
		assert.deepEqual(routeUnityCall("pipeline:lighting.bake", { disabled, isLocal }), { kind: "disabled", tool: "unity_pipeline" }, spec);
	}
});

test("the new local tools are tagged and the manage tool schema is well formed", () => {
	assert.deepEqual(LOCAL_TOOL_TAGS.unity_editor_log, ["observability"]);
	assert.deepEqual(LOCAL_TOOL_TAGS.unity_manage_tools, ["control"]);
	const props = (MANAGE_TOOLS_TOOL.inputSchema as { properties: Record<string, { enum?: string[] }> }).properties;
	assert.deepEqual(props.action.enum, ["status", "activate", "deactivate", "reset"]);
	assert.ok(props.tags && props.tools);
});
