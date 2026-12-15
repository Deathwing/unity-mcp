import "./test-temp.js";
import { test, type TestContext } from "node:test";
import assert from "node:assert/strict";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { runSoak } from "./soak.js";
import { playerDeps, runScenario } from "./player-scenario.js";
import { runPlaytestLab } from "./playtest-lab.js";
import { createWorkflowContext } from "./workflow-context.js";

const players = { host: { pid: 12, processStartedAt: "first" }, guest: { pid: 13, processStartedAt: "second" } };
async function setup(t: TestContext) {
	const project = await mkdtemp(join(tmpdir(), "soak-"));
	t.after(() => rm(project, { recursive: true, force: true }));
	const records = Object.values(players).map(p => ({ ...p, port: p.pid + 5000, token: "secret-" + p.pid }));
	const connected = new Set<number>();
	const calls: string[] = [];
	const profiles = new Map<number, Record<string, unknown>>();
	const player: typeof playerDeps = {
		scan: () => records, hello: async () => ({ commands: [{ name: "test_soak_state", builtin: false, readOnly: true },
			{ name: "test_soak_control", builtin: false, readOnly: false }] }),
		call: async (req, options) => {
			assert.ok(options?.scan?.().some(p => p.pid === req.pid));
			const pid = req.pid!, op = req.params?.operation;
			const profile = profiles.get(pid) ?? {};
			if (req.command === "test_soak_control") {
				calls.push(String(op));
				switch (op) {
					case "join": case "reconnect": connected.add(pid); break;
					case "disconnect": connected.delete(pid); break;
					case "controller": Object.assign(profile, { controllerOnly: true, focusAdvanced: true, activated: true }); break;
					case "inputTiming": Object.assign(profile, { windowMs: req.params?.windowMs, inputAccepted: true, inputLatencyMs: 12 }); break;
					case "reducedMotion": Object.assign(profile, { reducedMotion: true, cameraShake: false, transitionMotion: false }); break;
					case "restore": connected.delete(pid); Object.assign(profile, { restored: true }); break;
					default: throw new Error("Unexpected operation");
				}
				profiles.set(pid, profile);
				return { result: { accepted: true } };
			}
			assert.equal(req.command, "test_soak_state");
			return { result: { ...profile, connected: connected.has(pid), memberCount: connected.size, sharedRevision: 7, runId: req.params?.runId } };
		},
	};
	return { project, calls, connected, records, deps: { player, scenario: runScenario, lab: runPlaytestLab } };
}
test("two pinned roles complete repeated reconnects and accessibility sweeps with measured evidence", async t => {
	const { project, calls, connected, deps } = await setup(t);
	const result = await runSoak({ players, adapter: "test", suites: ["multiplayer", "controller", "inputTiming", "reducedMotion"], cycles: 2 }, project, undefined, undefined, deps);
	assert.equal(result.success, true, JSON.stringify(result));
	assert.equal(result.passed, 2);
	assert.equal(calls.filter(s => s === "reconnect").length, 2);
	assert.equal(connected.size, 0);
	const report = JSON.parse(await readFile(result.reportPath as string, "utf8"));
	assert.equal(report.trials.length, 2);
	assert.equal(report.trials[0].measurements.find((m: { name: string }) => m.name.includes("100 ms")).observations.host.inputLatencyMs, 12);
	assert.doesNotMatch(JSON.stringify(report), /secret-12/);
});
test("abort a partial cycle and restore only the original pinned endpoints", async t => {
	const { project, calls, records, deps } = await setup(t);
	const control = new AbortController();
	deps.scenario = async () => {
		records[1] = { ...records[1], token: "replacement" };
		control.abort();
		return { success: false, code: "CANCELED" };
	};
	const result = await runSoak({ players, adapter: "test", suites: ["multiplayer"] }, project, control.signal, undefined, deps);
	assert.equal(result.code, "CLEANUP_INCOMPLETE");
	assert.equal(calls.filter(s => s === "restore").length, 1);
	const report = JSON.parse(await readFile(result.reportPath as string, "utf8"));
	assert.deepEqual(report.trials[0].cleanup.map((r: { restored: boolean }) => r.restored), [true, false]);
});
test("respect disabled scenario and lab gates before discovery or build launch", async t => {
	const { project, calls, deps } = await setup(t);
	const denied = createWorkflowContext(new Set(["unity_multiplayer_scenario", "unity_playtest_lab"]));
	assert.equal((await runSoak({ players, adapter: "test", suites: ["multiplayer"] }, project, undefined, denied, deps)).code, "TOOL_DISABLED");
	assert.equal((await runSoak({ build: "game", adapter: "test", suites: ["controller"] }, project, undefined, denied, deps)).code, "TOOL_DISABLED");
	assert.equal(calls.length, 0);
});
test("lab mode passes only generated plan and approved adapter to the configured build runner", async t => {
	const { project, deps } = await setup(t);
	deps.lab = async (args, root, signal, _context, hooks) => {
		assert.deepEqual(args.allowedActions, ["test_soak_control"]);
		assert.equal(args.build, "portable");
		const plan = JSON.parse(await readFile(join(project, args.scenarioPath as string), "utf8"));
		assert.equal(plan.steps[0].params.operation, "controller");
		assert.ok(hooks);
		const observed = await hooks.scenario({ ...players.host, scenario: plan, allowedActions: args.allowedActions }, root, false, signal);
		assert.equal(observed.success, true, JSON.stringify(observed));
		return { success: true, verdict: "pass", evidencePath: "lab.json" };
	};
	assert.equal((await runSoak({ build: "portable", adapter: "test", suites: ["controller"], cycles: 1 }, project, undefined, undefined, deps)).passed, 1);
});
