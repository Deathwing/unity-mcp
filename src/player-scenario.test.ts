import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { runScenario, type Obj, type PlayerDeps } from "./player-scenario.js";

const host = { pid: 7, processStartedAt: "first" }, guest = { pid: 8, processStartedAt: "second" };
const records = [host, guest].map((p, i) => ({ ...p, port: 3123 + i, token: "secret-" + i }));
const players = { host, guest };
const read = { name: "observe", command: "checkpoint" };
const press = { name: "press", command: "player_ui_click", params: { name: "start" } };
function setup(handler: PlayerDeps["call"]) {
	const deps: PlayerDeps = {
		scan: () => records, call: handler,
		hello: async () => ({ commands: [
			{ name: "checkpoint", readOnly: true, builtin: false },
			{ name: "reset_progress", builtin: false, readOnly: false },
			{ name: "player_ui_click", builtin: true },
		] }),
	};
	const run = (steps: Obj[], extra: Obj = {}, multiple = false, signal?: AbortSignal) =>
		runScenario({ ...multiple ? { players } : host, scenario: { name: "replay", steps }, ...extra }, testTempDir, multiple, signal, deps);
	return { deps, run };
}

test("all actions are preflighted before sending any input, and only explicit reads may poll", async () => {
	let sent = 0;
	const { run } = setup(async () => { sent++; return { result: {} }; });
	const reset = { name: "reset", command: "reset_progress" };
	assert.equal((await run([press, reset])).code, "ACTION_NOT_ALLOWED");
	assert.equal((await run([press, { ...reset, waitMs: 200, expect: [{ path: "ok", equals: true }] }],
		{ allowedActions: ["reset_progress"] })).code, "READ_ONLY_REQUIRED");
	assert.equal((await run([press, { ...read, command: "typo" }])).code, "COMMAND_UNAVAILABLE");
	assert.equal((await run([press, { ...read, roles: ["stranger"] }])).code, "INVALID_ARGS");
	assert.equal((await run([press, { ...read, expect: [{ path: "n", min: 2, max: 1 }] }])).code, "INVALID_ARGS");
	assert.equal((await run([press], { players: { a: host, b: host } }, true)).code, "INVALID_ARGS");
	assert.equal(sent, 0);
	assert.equal((await run([reset], { allowedActions: ["reset_progress"] })).success, true);
	assert.equal(sent, 1);
});

test("late poll wakeups keep a completed mismatch unless the run itself expired", async t => {
	let now = Date.now();
	t.mock.method(Date, "now", () => now);
	for (const expired of [false, true]) {
		let observations = 0, inputs = 0;
		const { run } = setup(async ({ command }) => {
			if (command === read.command) {
				observations++;
				setTimeout(() => { now += expired ? 2000 : 300; }, 0);
			}
			if (command === press.command) inputs++;
			return { result: { status: "BadSave" } };
		});
		const result = await run([{ ...read, waitMs: 100, expect: [{ path: "status", equals: "Ready" }] }, press],
			{ timeoutMs: 1000 });
		assert.equal(result.code, expired ? "TIMEOUT" : "SCENARIO_DIVERGED");
		assert.equal(observations, 1);
		assert.equal(inputs, 0);
		const failure = result.firstFailure as Obj;
		assert.match(JSON.stringify(failure.firstDifference), /BadSave/);
		if (!expired) assert.ok(failure.assertionDigest);
	}
});

test("replay captures only selected fields, detects the first divergent value and stops", async () => {
	let level = 4, clicked = 0;
	const { run, deps } = setup(async a => {
		if (a.command === press.command) clicked++;
		return { result: { run: { level }, other: "untracked" } };
	});
	const result = await run([{ ...read, expect: [{ path: "run.level", min: 2, max: 5 }], track: ["run.level"] }, press]);
	assert.equal(result.success, true);
	const saved = await fs.readFile(String(result.recordedPath), "utf8");
	assert.doesNotMatch(saved, /untracked|secret-|processStartedAt/);
	level = 5;
	const difference = await runScenario({ ...host, scenarioPath: result.recordedPath }, testTempDir, false, undefined, deps);
	assert.equal(difference.code, "SCENARIO_DIVERGED");
	assert.equal((difference.firstFailure as Obj).index, 0);
	assert.equal(clicked, 1);
	assert.doesNotMatch(JSON.stringify(difference), /secret-/);
});

test("advancing shared ticks and stable agreement are required after simultaneous per-role inputs", async () => {
	let actions = 0, polls = 0;
	const { run } = setup(async ({ command, params, pid }) => {
		if (command === press.command) {
			actions++;
			assert.equal(params?.name, pid === host.pid ? "A" : "B");
			await new Promise(resolve => setTimeout(resolve, 10));
			assert.equal(actions, 2);
			return { result: {} };
		}
		assert.equal(actions, 2);
		const round = Math.floor(polls++ / 2);
		return { result: { tick: round === 0 ? pid : round < 3 ? 9 : 10, winner: "B" } };
	});
	const result = await run([{ ...press, perRole: { host: { name: "A" }, guest: { name: "B" } } },
		{ ...read, tickPath: "tick", agree: ["winner"], waitMs: 5000, stableSamples: 2 }], {}, true);
	assert.equal(result.success, true);
	assert.equal(actions, 2);
	assert.equal(polls, 8);
	assert.equal((result.steps as Obj[])[1].stableSamples, 2);
});

test("missing is different from null, peer failures retain evidence without repeating inputs", async () => {
	const calls: string[] = [];
	const { run } = setup(async a => {
		calls.push(a.command);
		if (a.command === "player_capture") return { success: false, code: "PLAYER_NOT_RENDERING", error: "hidden" };
		return { result: {} };
	});
	const r = await run([{ ...read, expect: [{ path: "missing", equals: null }], agree: ["missing"] }, press], {}, true);
	assert.equal(r.code, "SCENARIO_DIVERGED");
	assert.equal(calls.filter(c => c === "player_logs").length, 2);
	assert.ok(!calls.includes(press.command));
	assert.match(JSON.stringify(r.evidence), /PLAYER_NOT_RENDERING/);
});

test("a token change, cancellation or an unsafe file path stops execution", async () => {
	let sent = 0, switched = false;
	const { run, deps } = setup(async () => { sent++; switched = true; return { result: {} }; });
	deps.scan = () => switched ? records.map(r => ({ ...r, token: "different" })) : records;
	assert.equal((await run([read, press])).code, "PLAYER_IDENTITY_MISMATCH");
	assert.equal(sent, 1);
	assert.equal((await run([press], {}, false, AbortSignal.abort())).code, "CANCELED");
	const invalid = await runScenario({ ...host, scenarioPath: fileURLToPath(new URL("../package.json", import.meta.url)) },
		testTempDir, false, undefined, deps);
	assert.equal(invalid.success, false);
	assert.equal(sent, 1);
});

test("a canceled barrier distinguishes known replies from transmitted commands", async () => {
	const controller = new AbortController();
	const { run } = setup(async a => {
		if (a.pid === host.pid) return { result: { ok: true } };
		controller.abort();
		return { success: false, code: "PLAYER_CALL_CANCELED", error: "canceled", transmitted: true };
	});
	const result = await run([press, press], {}, true, controller.signal);
	assert.equal(result.code, "CANCELED");
	const failure = result.firstFailure as Obj;
	assert.deepEqual(failure.answered, ["host"]);
	assert.deepEqual(failure.failed, [{ role: "guest", code: "PLAYER_CALL_CANCELED", transmitted: true }]);
	assert.equal(result.evidence, undefined);
});

test("registry prevents all player workflows from bypassing a disabled player_command", async () => {
	const { UnityBridge } = await import("./unity-bridge.js");
	const { createLocalToolRegistry } = await import("./local-tools.js");
	const bridge = new UnityBridge({ projectPath: testTempDir });
	try {
		const registry = createLocalToolRegistry(bridge, { disabledTools: new Set(["unity_player_command"]) });
		for (const name of ["unity_gameplay_scenario", "unity_multiplayer_scenario", "unity_explore", "unity_player_journey"]) {
			assert.ok(registry.hasTool(name));
			await assert.rejects(registry.callTool(name, {}), { code: "TOOL_DISABLED" });
		}
		assert.ok(registry.hasTool("unity_debug_session"));
	} finally { bridge.destroy(); }
});
