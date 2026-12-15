import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { performanceRegression } from "./performance-regression.js";
import type { Obj } from "./player-scenario.js";

const capture = { format: "unity-mcp.cpu.v1", frameMs: [5, 15], settings: { platform: "Windows" },
	markers: [{ name: "Physics", selfMs: 8 }] };
async function compare(data: unknown[], budgets?: Obj[]) {
	const root = await fs.mkdtemp(path.join(testTempDir, "captures-"));
	const captures = await Promise.all(data.map(async (d, i) => {
		const file = i + ".json";
		await fs.writeFile(path.join(root, file), JSON.stringify(d));
		return { path: file, revision: "r" + i };
	}));
	return performanceRegression({ captures, budgets }, root);
}
test("ordered regression windows use interpolated percentiles and normalize main thread sums by frame count", async () => {
	const r = await compare([capture, capture, { ...capture, frameMs: [17, 18, 19, 20],
		markers: [{ name: "Physics", selfMs: 16 }, { name: "Rendering", selfMs: 20 }] }, capture]);
	assert.equal(r.status, "fail");
	assert.equal((r.firstFailure as Obj).revision, "r2");
	assert.equal(((r.firstFailure as Obj).lastPassingSample as Obj).revision, "r1");
	const results = r.results as Obj[];
	assert.equal((results[0].values as Obj).p95Ms, 14.5);
	assert.deepEqual(results[2].markerMsPerFrame, { increased: [{ name: "Rendering", baselineMs: 0, selfMs: 5, deltaMs: 5 }], decreased: [] });
});
test("missing counters and different environments never produce a green verdict", async () => {
	const unavailable = await compare([capture, capture], [{ metric: "gpuP95Ms", max: 10 }]);
	assert.equal(unavailable.status, "inconclusive");
	const gpu = await compare([capture, { ...capture, counters: { gpuMs: [20, 20] } }], [{ metric: "gpuP95Ms", max: 10 }]);
	assert.equal((gpu.firstFailure as Obj).index, 1);
	const different = await compare([capture, { ...capture, settings: { platform: "Linux" }, frameMs: [80] }]);
	assert.equal(different.status, "inconclusive");
	assert.equal(different.firstFailure, null);
});
test("check absolute limits and zero baselines for optional counters", async () => {
	const a = { ...capture, counters: { gcAllocBytes: [0, 0], memoryBytes: [2, 4], drawCalls: [30, 40] } };
	const b = { ...capture, counters: { ...a.counters, gcAllocBytes: [1, 0] } };
	const result = await compare([a, b], [{ metric: "gcBytesPerFrame", maxIncreasePct: 20 }, { metric: "peakMemoryBytes", max: 4 }]);
	assert.equal((result.firstFailure as Obj).index, 1);
	assert.equal((await compare([a, b], [{ metric: "drawCallsPerFrame", max: 35 }])).status, "pass");
	assert.equal(((await compare([a, b], [{ metric: "meanMs", max: 9 }])).firstFailure as Obj).index, 0);
});
test("reject malformed frames, duplicate markers, incompatible counters, paths outside the project and cancellation", async () => {
	for (const bad of [{ frameMs: [-1] }, { markers: [...capture.markers, ...capture.markers] }, { counters: { gpuMs: [4] } }])
		assert.equal((await compare([capture, { ...capture, ...bad }])).success, false);
	const args = { captures: [{ path: "../outside.json" }, { path: "b.json" }] };
	assert.equal((await performanceRegression(args, testTempDir)).code, "INVALID_PATH");
	assert.equal((await performanceRegression(args, testTempDir, AbortSignal.abort())).code, "CANCELED");
});
