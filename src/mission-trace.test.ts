import "./test-temp.js";
import assert from "node:assert/strict";
import { mkdtemp, writeFile } from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { diagnoseMissionTrace } from "./mission-trace.js";
import { runReplay } from "./replay.js";

type Fields = Record<string, string>;
type Row = [number, string, string, Fields?];

function trace(rows: Row[], droppedThroughTick: number | null = null) {
	const dropped = droppedThroughTick === null ? 0 : 1;
	return { format: "unity-mission-trace-v1", scenario: "ferry", seed: 1, maxTicks: 128, maxEntries: 256,
		dropped, rejected: 0, droppedThroughTick, entries: rows.map(([tick, kind, name, fields], i) => ({
			tick, sequence: dropped + i + 1, kind, name, fields: fields ?? {},
		})) };
}

async function fixture(left: unknown, right: unknown) {
	const project = await mkdtemp(path.join(os.tmpdir(), "mission-trace-"));
	await Promise.all([writeFile(path.join(project, "left.json"), JSON.stringify(left)),
		writeFile(path.join(project, "right.json"), JSON.stringify(right))]);
	return project;
}

test("replay diagnose links the first observed difference to prior write and frame evidence", async () => {
	const initial: Row = [0, "state", "inventory", { battery: "carried" }];
	const project = await fixture(trace([
		initial, [1, "checkpoint", "capture", { covers: "inventory" }],
		[1, "event", "reload"], [1, "write", "restore", { path: "battery", before: "depot", after: "carried" }],
		[1, "state", "inventory", { battery: "carried" }], [1, "frame", "screenshot", { ref: "frames/good.png" }],
	]), { result: { trace: trace([
		initial, [1, "event", "reload"], [1, "write", "restore", { path: "battery", before: "carried", after: "depot" }],
		[1, "state", "inventory", { battery: "depot" }], [2, "write", "later", { path: "battery", after: "lost" }],
	]) } });
	const result = await runReplay({ action: "diagnose", replayPath: "left.json", comparePath: "right.json" }, project);
	assert.equal(result.success, true);
	assert.equal(result.outcome, "diverged");
	const divergence = result.firstDivergence as NonNullable<Awaited<ReturnType<typeof diagnoseMissionTrace>>["firstDivergence"]>;
	assert.equal(divergence.tick, 1);
	assert.deepEqual(divergence.fields, [{ field: "battery", left: "carried", right: "depot" }]);
	assert.equal(divergence.rightEvidence.writes[0].recordedWrite?.name, "restore");
	assert.equal(divergence.rightEvidence.writes[0].matchesObservedValue, true);
	assert.equal(divergence.leftEvidence.frame?.fields.ref, "frames/good.png");
	assert.match(String(result.assessment), /causal role remains unconfirmed/);
	assert.match(JSON.stringify(result.restore), /untracked physics/);
});

test("comparison excludes partially evicted ticks and treats missing observations as coverage gaps", async () => {
	const project = await fixture(trace([
		[1, "state", "inventory", { battery: "carried" }], [2, "state", "inventory"], [3, "state", "location"],
	]), trace([
		[1, "state", "inventory", { battery: "lost" }], [2, "state", "inventory"], [3, "event", "finish"],
	], 1));
	const result = await diagnoseMissionTrace(project, "left.json", "right.json");
	assert.equal(result.outcome, "inconclusive");
	assert.equal(result.firstDivergence, null);
	assert.ok("comparedWindow" in result && result.comparedWindow);
	assert.equal(result.comparedWindow.startTick, 2);
	assert.deepEqual(result.comparedWindow.firstUnmatched, { tick: 3, name: "location", occurrence: 1, missing: "right" });
});

test("trace digests canonicalize field ordering and compare only aligned scenarios and seeds", async () => {
	const project = await fixture(trace([[0, "state", "inventory", { battery: "carried", key: "missing" }]]),
		trace([[0, "state", "inventory", { key: "missing", battery: "carried" }]]));
	let result = await diagnoseMissionTrace(project, "left.json", "right.json");
	assert.equal(result.outcome, "observationsMatch");
	assert.equal(result.left.digest, result.right.digest);
	await writeFile(path.join(project, "right.json"), JSON.stringify({ ...trace([]), seed: 2 }));
	result = await diagnoseMissionTrace(project, "left.json", "right.json");
	assert.ok("reason" in result);
	assert.equal(result.reason, "scenarioOrSeedMismatch");
});

test("diagnose rejects paths outside the project, oversized files and invalid sequencing", async () => {
	const bad = trace([[1, "state", "inventory"], [0, "state", "inventory"]]);
	const project = await fixture(trace([]), bad);
	await assert.rejects(diagnoseMissionTrace(project, "../outside.json", "left.json"), /relative to the selected Unity project/);
	await assert.rejects(diagnoseMissionTrace(project, "left.json", "right.json"), /Invalid mission trace entry 1/);
	await writeFile(path.join(project, "right.json"), " ".repeat(64 * 1024 + 1));
	await assert.rejects(diagnoseMissionTrace(project, "left.json", "right.json"), /exceeds the read limit/);
});
