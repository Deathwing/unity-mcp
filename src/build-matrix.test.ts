import "./test-temp.js";
import { test } from "node:test";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import { runBuildMatrix } from "./build-matrix.js";

const offline = { call: async () => { throw new Error("Offline comparison contacted the editor."); }, assertAllowed: () => {} };
function report(mesh: number, generated: number, total: number) {
	return { platform: "StandaloneWindows64", reportedSubtarget: "player", result: "Succeeded", totalSizeBytes: total, steps: [],
		files: [{ path: "Player.exe", role: "Executable", sizeBytes: total }],
		packedAssets: [{ entryCount: 3, totalBytes: mesh + generated, overheadBytes: 4, contents: [
			{ assetPath: "Assets/Land.asset", type: "Mesh", sizeBytes: mesh - 1 },
			{ assetPath: "Assets/Land.asset", type: "Mesh", sizeBytes: 1 },
			{ assetPath: "", type: "Texture2D", sizeBytes: generated },
		] }] };
}

test("matrix attributes packed bytes and evaluates growth per platform", async () => {
	const root = await fs.mkdtemp(path.join(os.tmpdir(), "unity-matrix-"));
	try {
		await fs.writeFile(path.join(root, "a.json"), JSON.stringify(report(64, 10, 100)));
		await fs.writeFile(path.join(root, "b.json"), JSON.stringify(report(75, 12, 120)));
		const result = await runBuildMatrix(root, { action: "compare", rows: [
			{ platform: "StandaloneWindows64", candidate: "b.json", baseline: "a.json", gates: { maxGrowthBytes: 10, maxPackedAssetBytes: 80 } },
		] }, offline);
		assert.equal(result.passed, false);
		const [row] = result.rows as Record<string, unknown>[];
		assert.equal(row.deltaBytes, 20);
		assert.deepEqual(row.assetChanges, [{ name: "Assets/Land.asset", bytes: 75, beforeBytes: 64, deltaBytes: 11 }]);
		assert.equal(row.generatedOrUnknownPackedBytes, 12);
		await assert.rejects(runBuildMatrix(root, { action: "compare", rows: [{ platform: "Android", candidate: "a.json" }] }, offline), /uncapped/);
		await fs.writeFile(path.join(root, "a.json"), JSON.stringify({ ...report(2, 1, 4), filesTruncated: true }));
		await assert.rejects(runBuildMatrix(root, { action: "compare", rows: [{ platform: "StandaloneWindows64", candidate: "a.json" }] }, offline), /uncapped/);
		await assert.rejects(runBuildMatrix(root, { action: "compare", rows: [{ platform: "Android", candidate: "../outside.json" }] }, offline), /relative/);
	} finally { await fs.rm(root, { recursive: true, force: true }); }
});

test("plan and queue stay on active platform and use a distinct detailed output", async () => {
	const calls: Record<string, unknown>[] = [], allowed: string[] = [];
	const deps = { assertAllowed: (name: string) => { allowed.push(name); }, call: async (name: string, args: Record<string, unknown>) => {
		assert.equal(name, "manage_build"); calls.push(args);
		return args.action === "get_settings" ? { activeBuildTarget: "Android" } : { status: "queued", buildId: "id" };
	} };
	const blocked = await runBuildMatrix(".", { action: "build", platform: "WebGL", confirm: true }, deps);
	assert.equal(blocked.code, "ACTIVE_TARGET_MISMATCH");
	assert.equal(calls.length, 1);
	await assert.rejects(runBuildMatrix(".", { action: "build", platform: "Android" }, deps), /confirm/);
	await runBuildMatrix(".", { action: "plan", platform: "Android" }, deps);
	assert.equal(calls.at(-1)?.dryRun, true);
	const planPath = calls.at(-1)?.outputPath;
	const queued = await runBuildMatrix(".", { action: "build", platform: "Android", development: true, confirm: true }, deps);
	assert.equal(queued.buildId, "id");
	assert.notEqual(queued.outputPath, planPath);
	assert.match(String(queued.outputPath), /^Builds\/UnityMCPMatrix\/[\da-f-]+\/Player\.apk$/);
	assert.deepEqual(calls.at(-1)?.options, ["DetailedBuildReport", "Development"]);
	assert.equal(calls.at(-1)?.platform, undefined);
	assert.equal(calls.at(-1)?.async, true);
	assert.equal(allowed.length, calls.length);
	await runBuildMatrix(".", { action: "status", buildId: "id" }, deps);
	assert.deepEqual(calls.at(-1), { action: "build_status", buildId: "id" });
});

test("disabled dependency prevents all build dispatch", async () => {
	let dispatched = false;
	await assert.rejects(runBuildMatrix(".", { action: "build", confirm: true, platform: "Android" }, {
		assertAllowed: () => { throw new Error("Disabled"); }, call: async () => { dispatched = true; },
	}), /Disabled/);
	assert.equal(dispatched, false);
});
