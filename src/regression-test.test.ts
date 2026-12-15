import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { runRegressionTest } from "./regression-test.js";
import { runScenario, type Obj, type PlayerDeps } from "./player-scenario.js";
import { testTempDir } from "./test-temp.js";

test("exports an actual scenario failure as an independent Unity test and refuses changed or unsupported inputs", async () => {
	const project = await fs.mkdtemp(path.join(testTempDir, "regression-"));
	await fs.mkdir(path.join(project, "Assets"));
	const scenePath = "Assets/Gate.unity";
	await fs.writeFile(path.join(project, scenePath), "");
	const identity = { pid: 7, processStartedAt: "first" };
	const deps: PlayerDeps = { scan: () => [{ ...identity, token: "fixture-token", port: 3123 }],
		hello: async () => ({ commands: [{ name: "player_input", builtin: true }, { name: "player_inspect", builtin: true, readOnly: true }] }),
		call: async () => ({ result: { objects: [{ layer: 0 }] } }) };
	const steps = [{ name: "Press space", command: "player_input", params: { action: "key_press", key: "Space" } },
		{ name: 'Check "gate"', command: "player_inspect", params: { scene: "Gate", path: "/Gate" }, expect: [{ path: "objects.0.layer", equals: 8 }] }];
	const failure = await runScenario({ ...identity, scenario: { name: "Gate repro", steps } }, project, false, undefined, deps);
	assert.equal(failure.code, "SCENARIO_DIVERGED");
	const args = { failure, scenePath };
	const preview = await runRegressionTest(args, project);
	assert.match(preview.files[0].content, /go.layer == 8d/);
	assert.match(preview.files[0].content, /yield return Press\("Space"/);
	assert.doesNotMatch(preview.files[0].content, /UnityMCP|fixture-token/);
	await assert.rejects(fs.stat(path.join(project, preview.directory)), { code: "ENOENT" });
	await assert.rejects(runRegressionTest({ ...args, approve: "0".repeat(64) }, project));
	const exported = await runRegressionTest({ ...args, approve: preview.reviewToken }, project);
	assert.equal(exported.exported, true);
	for (const f of preview.files) assert.equal(await fs.readFile(path.join(project, preview.directory, f.name), "utf8"), f.content);
	const retry = await runRegressionTest({ ...args, approve: preview.reviewToken }, project);
	assert.equal("alreadyPresent" in retry && retry.alreadyPresent, true);
	await fs.writeFile(path.join(project, preview.directory, preview.files[0].name), "// hand edit");
	await assert.rejects(runRegressionTest({ ...args, approve: preview.reviewToken }, project), /changed generated/);
	await assert.rejects(runRegressionTest({ ...args, failure: { ...failure, success: true } }, project), /assertion failure/);
	const firstFailure = failure.firstFailure as Obj;
	await assert.rejects(runRegressionTest({ ...args, failure: { ...failure, firstFailure: { ...firstFailure, name: "different" } } }, project), /same assertion/);
	const unsupported = { ...steps[0], command: "custom_reset" };
	await fs.writeFile(String(failure.replayPath), JSON.stringify({ name: "Gate repro", steps: [unsupported, steps[1]] }));
	await assert.rejects(runRegressionTest(args, project), /Unsupported reproduction command/);
});
