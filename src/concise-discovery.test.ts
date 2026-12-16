import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { coreDescription } from "./core-descriptions.js";
import { compactStatus } from "./local-tools.js";
import { queryCatalog, type CatalogEntry } from "./tool-catalog.js";

test("short intents prioritize live operations over incidental mentions", () => {
	const tool = (name: string, ...actions: string[]): CatalogEntry => ({
		name: "unity_" + name, source: "unity",
		inputSchema: { properties: { action: { enum: actions }, code: { type: "string" } } },
	});
	const entries = [
		tool("manage_rendering", "get_profile", "create_profile"), tool("asset_pipeline", "inspect"),
		tool("manage_editor", "execute_menu_item"), tool("run_command", "run"),
		tool("manage_profiler", "status"), tool("analyze_profiler", "top_markers"),
		tool("manage_scene", "get_hierarchy"), tool("get_object_data"), tool("ui_interact", "find_elements"),
	];
	for (const [query, name, action] of [
		["profil", "manage_profiler", "status"], ["Profiler", "manage_profiler", "status"],
		["ui", "ui_interact", "find_elements"], ["hierarchy", "manage_scene", "get_hierarchy"],
		["execute code", "run_command", "run"], ["code", "run_command", "run"],
		["inspect", "get_object_data", undefined],
	] as const) {
		const first = queryCatalog(entries, { query, compact: true, limit: 1 }).tools![0];
		assert.equal(first.name, "unity_" + name, query);
		assert.equal(first.matchingActions?.[0]?.callTemplate.action, action);
		if (action === "run") {
			assert.ok(first.matchingActions![0].callTemplate.code);
			assert.equal(first.matchingActions![0].required, undefined);
		}
	}
	assert.equal(queryCatalog(entries, { query: "profil", offset: 1, limit: 1 }).tools![0].name, "unity_analyze_profiler");
	assert.equal(queryCatalog(entries, { query: "create profile" }).tools![0].name, "unity_manage_rendering");
	assert.equal(queryCatalog([tool("manage_profiler","start")], { query: "profil" }).tools![0].matchingActions, undefined);
	assert.equal(queryCatalog([], { query: "execute" }).count, 0);
});

test("an older tool without all documented fields keeps its own description", () => {
	const old = { name: "unity_run_command", description: "Older command.", inputSchema: { type: "object" as const, properties: { code: {} } } };
	assert.equal(coreDescription(old), old);
});

test("compact connection checks keep identities, fresh state and unfamiliar diagnostics", () => {
	const good = { bridgeConnected: true, connectedProject: "/project", detectedProjectPath: "/project",
		connectedEditor: { project: "/project", pid: 82 }, projectScope: { project: "/project" },
		serverProcess: { runsFilesOnDisk: true, sourceHash: "abc", onDisk: { sourceHash: "abc" }, pid: 42, version: "1" },
		serverRoot: "/server", pluginCapabilities: ["jobs"], unityPackagePath: "/server/plugin",
		sourceFreshness: { pending: 3 }, futureWarning: "retain" };
	const original = structuredClone(good);
	assert.deepEqual(compactStatus(good), {
		compact: true, bridgeConnected: true, connectedProject: "/project", connectedEditor: { pid: 82 },
		projectScope: good.projectScope, serverProcess: { runsFilesOnDisk: true, pid: 42, version: "1" },
		sourceFreshness: good.sourceFreshness, futureWarning: "retain",
	});
	assert.deepEqual(good, original);
	for (const problem of [{bridgeConnected:false}, {serverProcess:{restartNeeded:true}}, {projectMismatch:true},
		{compilationFailed:true}, {editorBlocked:true}, {workspaceRootConflict:{}}]) {
		const warning = { ...good, ...problem };
		assert.equal(compactStatus(warning), warning);
	}
});
