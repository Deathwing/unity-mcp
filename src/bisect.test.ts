import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { bisectBuilds, runBisect } from "./bisect.js";
import { testTempDir } from "./test-temp.js";
import type { Obj } from "./player-scenario.js";
const signal = new AbortController().signal;
async function probe(statuses: ("pass" | "fail" | "inconclusive")[], budget = statuses.length, archive = false) {
	const names = statuses.map((_, i) => "build" + i);
	return bisectBuilds(names, async i => ({ build: names[i], verdict: statuses[i] }), budget, archive, signal);
}
test("cancellation retains completed endpoints and a bounded interval without inventing a culprit", async () => {
	const ctl = new AbortController();
	const result = await bisectBuilds(["good", "unknown", "bad"], async i => {
		if (i === 1) { ctl.abort(); ctl.signal.throwIfAborted(); }
		return { build: i === 0 ? "good" : "bad", verdict: i === 0 ? "pass" : "fail", evidencePath: i + ".json" };
	}, 3, false, ctl.signal);
	assert.equal(result.outcome, "bounded_failure");
	assert.equal(result.firstFailingBuild, null);
	assert.equal(result.lastObservedPass?.evidencePath, "0.json");
	assert.equal(result.firstObservedFailure?.evidencePath, "2.json");
	assert.deepEqual(result.unresolved.map(u => u.build), ["unknown"]);
});

test("binary search locates a persistent transition with fewer probes and bounds an unknown neighbor", async () => {
	const s = await probe([...Array(13).fill("pass"), ...Array(7).fill("fail")]);
	assert.equal(s.firstFailingBuild?.index, 13);
	assert.ok(s.probes.length <= 7);
	const unknown = await probe(["pass", "pass", "inconclusive", "fail", "fail"]);
	assert.equal(unknown.firstFailingBuild, null);
	assert.equal(unknown.firstObservedFailure?.index, 3);
	assert.deepEqual(unknown.unresolved.map(x => x.index), [2]);
	const limited = await probe(["pass", "pass", "fail", "fail"], 2);
	assert.equal(limited.outcome, "bounded_failure");
	assert.equal(limited.untestedCount, 2);
});
test("offline mode distinguishes recovery and missing evidence before the first failure", async () => {
	const r = await probe(["inconclusive", "pass", "fail", "pass"], 4, true);
	assert.equal(r.nonMonotonic, true);
	assert.equal(r.firstFailingBuild, null);
	assert.deepEqual(r.unresolved.map(x => x.index), [0]);
	assert.equal((await probe(["pass", "pass"], 2, true)).outcome, "all_passed");
	assert.equal((await probe(["fail", "pass", "pass"])).firstFailingBuild?.index, 0);
});
test("stored evidence uses only matching contracts and a read-only semantic comparison between the tested revisions", async () => {
	const root = await fs.mkdtemp(path.join(testTempDir, "bisect-"));
	const shas = ["a".repeat(40), "b".repeat(40)];
	const evidencePaths = [];
	for (const [i, build] of ["good", "bad"].entries()) {
		const verdict = i === 0 ? "pass" : "fail";
		const file = build + ".json";
		evidencePaths.push(file);
		await fs.writeFile(path.join(root, file), JSON.stringify({ format: "unity-mcp.playtest-lab.v1", build, sha256: "1".repeat(64),
			revision: shas[i], contract: "a".repeat(64), seed: 3, requested: 2, verdict,
			trials: [3, 4].map(seed => ({ seed, verdict, signature: i === 1 ? "f".repeat(64) : undefined, reportPath: "unused.json" })) }));
	}
	const diffs: Obj[] = [];
	const deps: NonNullable<Parameters<typeof runBisect>[4]> = {
		lab: async () => { throw new Error("archive mode launched a build"); },
		perf: async () => { throw new Error("unexpected performance check"); },
		diff: async args => { diffs.push(args); return { base: shas[0], target: shas[1], files: [], totalChanges: 0,
			candidateFiles: 0, omittedFiles: 0, omittedChanges: 0, referenceRisks: 0, complete: true }; },
	};
	const result = await runBisect({ evidencePaths }, root, undefined, undefined, deps);
	assert.equal((result.firstFailingBuild as Obj).build, "bad");
	assert.equal(diffs.length, 1);
	assert.equal(diffs[0].target, shas[1]);
	const file = path.join(root, "bad.json");
	const data = JSON.parse(await fs.readFile(file, "utf8"));
	data.contract = "0".repeat(64);
	await fs.writeFile(file, JSON.stringify(data));
	assert.equal((await runBisect({ evidencePaths }, root, undefined, undefined, deps)).outcome, "inconclusive");
	data.trials[0].seed = 0;
	await fs.writeFile(file, JSON.stringify(data));
	assert.equal((await runBisect({ evidencePaths }, root, undefined, undefined, deps)).success, false);
});
test("paired CPU samples retain mixed or incomparable evidence and permit a confirmed budget crossing", async () => {
	const root = await fs.mkdtemp(path.join(testTempDir, "perf-bisect-"));
	const performance = [];
	for (const [build, times] of [["base", [10, 10]], ["mid", [10, 10]], ["tip", [20, 20]]] as const) {
		const captures = [];
		for (const [i, time] of times.entries()) {
			const name = build + i + ".json";
			captures.push(name);
			await fs.writeFile(path.join(root, name), JSON.stringify({ format: "unity-mcp.cpu.v1", frameMs: [time], settings: { device: "test" }, markers: [] }));
		}
		performance.push({ build, captures, scenario: "scene" });
	}
	const args = { performance, budgets: [{ metric: "p95Ms", maxIncreasePct: 20 }] };
	assert.equal(((await runBisect(args, root)).firstFailingBuild as Obj).index, 2);
	await fs.copyFile(path.join(root, "base0.json"), path.join(root, "tip0.json"));
	assert.equal((await runBisect(args, root)).outcome, "inconclusive");
	assert.equal((await runBisect(args, root, AbortSignal.abort())).code, "CANCELED");
});
