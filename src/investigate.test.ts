import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { investigate } from "./investigate.js";
import { runScenario, scenarioLogs, type Obj, type Scenario, type PlayerDeps } from "./player-scenario.js";

const player = { pid: 12, processStartedAt: "start" };
const assertion = { name: "check", command: "state", expect: [{ path: "coins", equals: 1 }] };
const scenario = { name: "coins", steps: [
	{ name: "skip", command: "look" }, { name: "buy", command: "buy" }, assertion, { name: "later", command: "look" },
] };
const reset = { command: "restore", params: { seed: 3 } };
async function setup() {
	const project = await fs.mkdtemp(path.join(testTempDir, "case-"));
	await fs.mkdir(path.join(project, "Assets"));
	await fs.writeFile(path.join(project, "Assets", "Shop.cs"), "class Shop {}");
	const attempts: Obj[] = [];
	async function run(input: Obj): Promise<Obj> {
		attempts.push(input);
		const dir = await fs.mkdtemp(path.join(project, "run-"));
		const replayPath = path.join(dir, "scenario.json");
		const steps = (input.scenario as Scenario).steps;
		if (!steps.some(s => s.command === "buy")) return { success: true, replayPath };
		return { success: false, code: "SCENARIO_DIVERGED", replayPath, firstFailure: {
			index: steps.findIndex(s => s.command === "state"), difference: [{ expected: assertion.expect[0], observed: 0 }],
		}, evidence: { player: { logs: { logs: [
			{ type: "Exception", message: "x", stackTrace: "Shop.Buy () (at Assets/Shop.cs:42)\n(at Assets/../outside.cs:8)" },
		] } } } };
	}
	return { project, run, attempts };
}

test("investigation confirms the same symptom, reduces the prefix, keeps a playable reset and finds source leads", async () => {
	const { project, run, attempts } = await setup();
	const r = await investigate({ ...player, scenario, allowedActions: ["buy"], reset }, project, undefined, run);
	assert.equal(r.outcome, "reproduced");
	assert.deepEqual(r.retainedSteps, [1, 2]);
	assert.deepEqual(r.suggestedBreakpoints, [{ file: "Assets/Shop.cs", line: 42 }]);
	assert.ok(attempts.length <= 6);
	for (const attempt of attempts) {
		assert.deepEqual(attempt.allowedActions, ["buy", "restore"]);
		assert.deepEqual((attempt.scenario as Scenario).steps[0].params, reset.params);
	}
	const replay = JSON.parse(await fs.readFile(String(r.regressionPath), "utf8")) as Scenario;
	assert.deepEqual(replay.steps.map(s => s.command), ["restore", "buy", "state"]);
});
test("no independent reset means one observation, no retries or implicit permissions from files", async () => {
	const { project, run, attempts } = await setup();
	const r = await investigate({ ...player, scenario }, project, undefined, run);
	assert.equal(r.outcome, "observed");
	assert.equal(r.confirmed, false);
	await fs.writeFile(path.join(project, "plan.json"), JSON.stringify({ ...scenario, steps: [{ name: "test", ...reset }, assertion] }));
	const cases = [{ scenario, maxAttempts: 2 }, { scenarioPath: "plan.json", reset }, { scenario, scenarioPath: "plan.json" }];
	for (const invalid of cases) assert.equal((await investigate({ ...player, ...invalid }, project, undefined, run)).success, false);
	assert.equal(attempts.length, 1);
});
test("changed symptoms, canceled trials and transport failures cannot confirm a regression", async () => {
	const { project, run, attempts } = await setup();
	const args = { ...player, scenario, reset };
	const changed = await investigate(args, project, undefined, async input => {
		const r = await run(input);
		if (attempts.length > 1) (r.firstFailure as Obj).difference = [{ expected: assertion.expect[0], observed: 2 }];
		return r;
	});
	assert.equal(changed.outcome, "inconsistent");
	assert.equal(attempts.length, 2);
	const interrupted = await investigate(args, project, undefined, input => attempts.length === 2 ? run(input) :
		Promise.resolve({ success: false, code: "DISCONNECTED" }));
	assert.equal(interrupted.outcome, "inconclusive");
	assert.equal(interrupted.code, "DISCONNECTED");
	assert.equal((await investigate(args, project, AbortSignal.abort(), run)).code, "CANCELED");
	assert.equal(attempts.length, 3);
});
test("a passing scenario is reported separately from a reproduced regression", async () => {
	const { project, run } = await setup();
	const result = await investigate({ ...player, scenario: { name: "ok", steps: [assertion] } }, project, undefined, run);
	assert.equal(result.outcome, "not_reproduced");
});
test("object-valued recordings keep their field and long log buffers keep exception locations", async () => {
	const { project, run } = await setup();
	const r = await investigate({ ...player, scenario, reset, maxAttempts: 2 }, project, undefined, async input => {
		const result = await run(input);
		(result.firstFailure as Obj).difference = [{ path: "inventory", expected: { coins: 1 }, observed: { coins: 0 }, recorded: true }];
		result.evidence = { player: { logs: scenarioLogs({ logs: [
			{ type: "Log", message: "x".repeat(9000) }, { type: "Error", stackTrace: "Buy (at Assets/Shop.cs:9)" },
		] }) } };
		return result;
	});
	assert.equal(r.confirmed, true);
	assert.deepEqual(r.suggestedBreakpoints, [{ file: "Assets/Shop.cs", line: 9 }]);
});
test("the player cursor excludes earlier errors, and large observations use complete values to confirm", async () => {
	const { project } = await setup();
	const cursors: unknown[] = [];
	let attempt = 0;
	const deps: PlayerDeps = {
		scan: () => [{ ...player, port: 3123, token: "fixture" }],
		hello: async () => ({ commands: [
			{ name: "state", readOnly: true, builtin: false }, { name: "restore", builtin: false },
		] }),
		call: async command => {
			const params = command.params as Obj;
			if (command.command === "player_logs") {
				cursors.push(params.afterSeq);
				return { result: { totalCaptured: 25, logs: [] } };
			}
			if (command.command === "state") return { result: { coins: "x".repeat(5000) + ++attempt } };
			return { result: {} };
		},
	};
	const r = await investigate({ ...player, reset, scenario: { name: "test", steps: [assertion] } }, project,
		undefined, (args, root, multi, signal) => runScenario(args, root, multi, signal, deps, true));
	assert.equal(r.outcome, "inconsistent");
	assert.deepEqual(cursors, [undefined, 25, undefined, 25]);
});
