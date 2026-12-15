import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test, { type TestContext } from "node:test";
import { runProjectMemory } from "./project-memory.js";

async function setup(t: TestContext) {
	const root = await fs.mkdtemp(path.join(os.tmpdir(), "check-plan-"));
	t.after(() => fs.rm(root, { force: true, recursive: true }));
	await fs.mkdir(path.join(root, "Assets"));
	async function write(file: string, guid: string, dependency?: string) {
		const name = path.join(root, "Assets", file);
		await fs.writeFile(name, "%YAML 1.1\n--- !u!114 &123\nMonoBehaviour:\n" +
			(dependency ? "  ref: {fileID: 1, guid: " + dependency.repeat(32) + ", type: 3}\n" : ""));
		await fs.writeFile(name + ".meta", "fileFormatVersion: 2\nguid: " + guid.repeat(32) + "\n");
	}
	await write("Bridge.mat", "a");
	await write("Dock.prefab", "b", "a");
	await write("Ferry.unity", "c", "b");
	await write("Title.unity", "d");
	const run = (params: Record<string, unknown> = {}) => runProjectMemory({
		action: "plan_checks", sources: ["Assets/Bridge.mat.meta"], checks: [
			{ id: "Cross", kind: "journey", sources: ["Assets/Ferry.unity"] },
			{ id: "Title", kind: "visual", sources: ["Assets/Title.unity"] },
			{ id: "Dock.Render", kind: "play", sources: ["Assets/Dock.prefab"] },
			{ id: "Material.Check", kind: "edit", sources: ["Assets/Bridge.mat"] },
		], ...params,
	}, root);
	return { root, run, write };
}

test("plan_checks traces meta changes, ranks paths and emits exact leaf runs", async t => {
	const { run } = await setup(t);
	const plan = await run();
	assert.equal(plan.success, true);
	assert.deepEqual(plan.gaps, []);
	assert.equal(plan.recommendedRun, "prioritizedFirst");
	assert.equal(plan.releaseRequiresFullSuite, true);
	assert.deepEqual(plan.calls, [
		{ tool: "unity_run_tests", params: { action: "run", mode: "edit", exactNames: ["Material.Check"] } },
		{ tool: "unity_run_tests", params: { action: "run", mode: "play", exactNames: ["Dock.Render"] } },
	]);
	assert.ok(Array.isArray(plan.ranked));
	assert.deepEqual(plan.ranked.map(r => [r.id, r.reasons[0].distance]), [["Material.Check", 0], ["Dock.Render", 1], ["Cross", 2]]);
	assert.equal(plan.ranked[2].reasons[0].via, "Assets/Dock.prefab");
});

test("plan_checks flags actual misses even for failures outside the coverage map", async t => {
	const { run } = await setup(t);
	const plan = await run({ fullResults: [
		{ id: "Cross", status: "Failed" }, { id: "Title", status: "Failed" },
		{ id: "Unexpected", status: "Failed" }, { id: "Dock.Render", status: "Skipped" },
	] });
	assert.deepEqual(plan.comparison, {
		reported: 4, failures: ["Cross", "Title", "Unexpected"], missedFailures: ["Title", "Unexpected"],
		missing: ["Material.Check"], inconclusive: ["Dock.Render"],
		omitted: ["Title", "Unexpected"], selected: 2, missedFailureFraction: 2 / 3,
	});
	assert.equal(plan.recommendedRun, "full");
});

test("plan_checks widens for stale evidence, dynamic, incomplete, unindexed and uncovered changes", async t => {
	const { run, root, write } = await setup(t);
	const recorded = await runProjectMemory({ action: "record", kind: "verified_scenario",
		title: "Cross", text: "Reach ferry", sources: ["Assets/Ferry.unity"], evidence: "trial-7" }, root);
	assert.equal(recorded.success, true);
	assert.equal((await run()).matchingRecords, 1);
	await fs.appendFile(path.join(root, "Assets/Ferry.unity"), "\n");
	assert.deepEqual((await run()).gaps, ["staleOrUnverifiedScenario"]);
	assert.equal((await run({ depth: 1 })).recommendedRun, "full");
	assert.equal((await run({ dynamicReferences: true })).recommendedRun, "full");
	assert.deepEqual((await run({ sources: ["Assets/Unknown.png", "ProjectSettings/TagManager.asset"] })).uncovered,
		["Assets/Unknown.png", "ProjectSettings/TagManager.asset"]);
	await write("Alias.mat", "a");
	const dup = await run();
	assert.ok(Array.isArray(dup.gaps) && dup.gaps.includes("unresolvedOrAmbiguousAsset"));
});

test("plan_checks rejects unsafe paths, absent changes and duplicated result IDs", async t => {
	const { run } = await setup(t);
	assert.equal((await run({ checks: [{ id: "a", kind: "edit", sources: ["Assets/../secret"] }] })).code, "INVALID_PATH");
	assert.equal((await run({ sources: undefined })).code, "INVALID_ARGS");
	assert.equal((await run({ fullResults: [{ id: "a", status: "Passed" }, { id: "a", status: "Failed" }] })).code, "INVALID_ARGS");
});

test("native list follows the nearest asmref, GUID and named transitive references, with independent run evidence", async t => {
	const { root, run, write } = await setup(t);
	async function asset(file: string, guid: string, data: object) {
		await fs.mkdir(path.dirname(path.join(root, "Assets", file)), { recursive: true });
		await write(file, guid);
		await fs.writeFile(path.join(root, "Assets", file), JSON.stringify(data));
	}
	await asset("Parent.asmdef", "7", { name: "Parent" });
	await asset("Lib/Core.asmdef", "1", { name: "Core" });
	await asset("Shared/Ref.asmref", "2", { reference: "GUID:" + "1".repeat(32) });
	await asset("Shared/Nested/Example.cs", "3", {});
	await asset("Feature/Feature.asmdef", "4", { name: "Feature", references: ["Core"] });
	await asset("Tests/Tests.asmdef", "5", { name: "Tests", references: ["GUID:" + "4".repeat(32)] });
	const testList = { mode: "edit", count: 4, tests: [
		{ fullName: "Example.Case(1)", assembly: "Tests", isExplicit: false },
		{ fullName: "Other", assembly: "Parent", isExplicit: false },
		{ fullName: "Manual", assembly: "Tests", isExplicit: true },
		{ fullName: "Self", assembly: "UnityMCP.Editor.Tests", isExplicit: false },
	] };
	const testRun = { mode: "edit", status: "completed", summary: { total: 2, passed: 1, failed: 1 }, results: [
		{ fullName: "Example.Case(1)", status: "Passed", durationMs: 1.5 }, { fullName: "Other", status: "Failed" },
	] };
	const input = { sources: ["Assets/Shared/Nested/Example.cs"], checks: [], testList, testRun };
	const plan = await run(input);
	assert.deepEqual(plan.gaps, ["codeOrConfiguration", "missedFailures"]);
	assert.deepEqual(plan.discovery, { mode: "edit", listed: 4, ignored: { explicit: 1, package: 1 }, unresolvedAssemblies: [] });
	assert.deepEqual(plan.calls, [{ tool: "unity_run_tests", params: { action: "run", mode: "edit", exactNames: ["Example.Case(1)"] } }]);
	assert.ok(Array.isArray(plan.ranked));
	assert.equal(plan.ranked[0].reasons[0].distance, 3);
	assert.deepEqual(plan.affectedAssemblies, [
		{ name: "Core", path: "Assets/Lib/Core.asmdef", distance: 1 },
		{ name: "Feature", path: "Assets/Feature/Feature.asmdef", distance: 2 },
		{ name: "Tests", path: "Assets/Tests/Tests.asmdef", distance: 3 },
	]);
	assert.deepEqual(plan.comparison, { reported: 2, selected: 1, failures: ["Other"], omitted: ["Other"],
		missedFailures: ["Other"], missedFailureFraction: 1, missing: [], inconclusive: [] });
	assert.deepEqual((await run({ ...input, depth: 2 })).calls, []);
	await asset("Shared/Ref.asmref", "2", { reference: "Core" });
	assert.deepEqual((await run(input)).calls, plan.calls);
	await asset("Shared/Nested/Conflict.asmdef", "6", { name: "Core" });
	assert.deepEqual((await run(input)).calls, []);
});

test("large lists tolerate repeated excluded leaves but never an ambiguous runnable selector", async t => {
	const { run } = await setup(t);
	const ignored = { assembly: "UnityMCP.Editor.Tests", fullName: "Duplicate", isExplicit: false };
	const tests = Array.from({ length: 2456 }, (_, i) => ({ assembly: "Game.Tests", fullName: "Game.Case" + i, isExplicit: false }));
	const results = tests.map(t => ({ fullName: t.fullName, status: "Passed" }));
	const plan = await run({ checks: [], testList: { mode: "edit", count: 2458, tests: [ignored, ...tests, ignored] },
		testRun: { mode: "edit", status: "completed", summary: { total: results.length }, results } });
	assert.equal(plan.success, true);
	assert.deepEqual((plan.discovery as Record<string, unknown>).ignored, { explicit: 0, package: 2 });
	assert.equal((plan.comparison as Record<string, unknown>).reported, tests.length);
	const selectable = { ...ignored, assembly: "Game.Tests" };
	for (const pair of [[ignored, selectable], [selectable, ignored]]) {
		assert.equal((await run({ checks: [], testList: { mode: "edit", count: 2, tests: pair } })).code, "INVALID_ARGS");
	}
});

test("rejects filtered, stale, inconsistent and ambiguous Unity evidence", async t => {
	const { run } = await setup(t);
	const leaf = { fullName: "Example", assembly: "Missing", isExplicit: false };
	const testList = { mode: "play", count: 1, tests: [leaf] };
	const testRun = { mode: "play", status: "completed", summary: { total: 1 }, results: [{ fullName: "Example", status: "Passed" }] };
	for (const bad of [{ count: 2 }, { filter: "Example" }, { excluded: {} }, { tests: [leaf, leaf], count: 2 }])
		assert.equal((await run({ testList: { ...testList, ...bad } })).code, "INVALID_ARGS");
	for (const bad of [{ mode: "edit" }, { staleSources: [] }, { failuresOnly: true }, { summary: { total: 2 } }, { status: "running" }])
		assert.equal((await run({ checks: [], testList, testRun: { ...testRun, ...bad } })).code, "INVALID_ARGS");
	const plan = await run({ checks: [], testList, testRun });
	assert.ok(Array.isArray(plan.gaps) && plan.gaps.includes("unresolvedTestAssemblies"));
});
