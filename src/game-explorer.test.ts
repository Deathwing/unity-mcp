import "./test-temp.js";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { runGameExplorer } from "./game-explorer.js";
import { runScenario, type Obj, type PlayerDeps } from "./player-scenario.js";

const target = { pid: 7, processStartedAt: "now" };
const allowedActions = ["wait", "lift", "leave", "trap", "unlock"];
function game() {
	let state = "hall";
	const moves: string[] = [];
	const rooms: Record<string, Obj> = {
		hall: { actions: ["wait", "lift", "trap", "player_input", "secret"], blockers: ["gate locked"] },
		tower: { actions: ["unlock", "leave"] },
		cell: { actions: [] },
		exit: { actions: [], goals: ["escaped"] },
	};
	const commands = [
		{ name: "observe", description: "[game-explorer]", builtin: false, readOnly: true },
		{ name: "player_input", builtin: true }, { name: "player_logs", builtin: true, readOnly: true },
		...[...allowedActions, "secret"].map(name => ({ name, builtin: false, readOnly: false })),
	];
	const deps: PlayerDeps = {
		scan: () => [{ ...target, port: 4321, token: "secret" }],
		hello: async () => ({ commands }),
		call: async ({ command, params }) => {
			if (command === "observe") return { result: { state, ...rooms[state] } };
			if (command === "player_logs") return { result: { logs: [{ seq: 1, message: "old" }] } };
			assert.deepEqual(params, {});
			moves.push(command);
			state = ({ lift: "tower", trap: "cell", leave: "hall", unlock: "exit" } as Record<string, string>)[command] ?? state;
			return { result: {} };
		},
	};
	return { deps, commands, rooms, moves, run: (args: Obj = {}, signal?: AbortSignal) =>
		runGameExplorer({ ...target, settleMs: 0, ...args }, testTempDir, signal, deps) };
}

test("survey uses a unique marked adapter, fails closed on ambiguity and explicit unsafe choices", async () => {
	const { run, moves, commands } = game();
	const result = await run();
	assert.equal(result.reason, "survey");
	assert.match(JSON.stringify(result.findings), /gate locked/);
	commands.push({ ...commands[0], name: "other" });
	assert.equal((await run()).code, "OBSERVATION_REQUIRED");
	assert.equal((await run({ observation: "observe" })).reason, "survey");
	for (const observation of ["player_logs", "secret", "unknown"])
		assert.equal((await run({ observation })).code, "OBSERVATION_REQUIRED");
	for (const action of ["player_input", "observe", "unknown"])
		assert.equal((await run({ observation: "observe", allowedActions: [action] })).code, "ACTION_NOT_ALLOWED");
	assert.deepEqual(moves, []);
});

test("learns an unknown route, seeks a known goal and exports executable checkpoints", async () => {
	const first = game();
	const result = await first.run({ allowedActions, goal: "escaped" });
	assert.equal(result.reason, "goal");
	assert.match(JSON.stringify(result.findings), /unchanged/);
	assert.deepEqual(first.moves, ["wait", "lift", "unlock"]);
	const second = game();
	const learned = await second.run({ allowedActions, memoryPath: result.memoryPath, goal: "escaped" });
	assert.equal(learned.reached, true);
	assert.deepEqual(second.moves, ["lift", "unlock"]);
	const replay = game();
	const args = { ...target, scenarioPath: learned.scenarioPath, allowedActions };
	const verified = await runScenario(args, testTempDir, false, undefined, replay.deps);
	assert.equal(verified.success, true);
	assert.deepEqual(replay.moves, second.moves);
	for (const room of ["hall", "tower", "exit"]) {
		const failed = game();
		failed.rooms[room].gameError = "broken";
		const result = await runScenario(args, testTempDir, false, undefined, failed.deps);
		assert.equal(result.code, "SCENARIO_DIVERGED");
		assert.deepEqual(failed.moves, room === "hall" ? [] : room === "tower" ? ["lift"] : ["lift", "unlock"]);
	}
	const changed = game();
	changed.rooms.hall.actions = ["trap"];
	assert.equal((await runScenario(args, testTempDir, false, undefined, changed.deps)).success, false);
	assert.deepEqual(changed.moves, []);
	const restricted = game();
	const stuck = await restricted.run({ allowedActions: ["trap"], memoryPath: learned.memoryPath, goal: "escaped" });
	assert.equal(stuck.reason, "dead_end");
	assert.equal(stuck.reached, false);
	assert.deepEqual(restricted.moves, ["trap"]);
	assert.match(await readFile(String(stuck.memoryPath), "utf8"), /tower/);
});

test("plans through visited rooms to new branches, stops on action cap and exhausted cycles", async () => {
	const first = game();
	const options = { allowedActions: ["lift", "leave", "trap"] };
	assert.equal((await first.run(options)).reason, "dead_end");
	assert.deepEqual(first.moves, ["lift", "leave", "trap"]);
	assert.equal((await game().run({ ...options, maxActions: 1 })).reason, "action_limit");
	assert.equal((await game().run({ allowedActions: ["lift", "leave"] })).reason, "exhausted");
});

test("rejects state drift, malformed observations, identity changes and cancellation before input", async () => {
	for (const fault of ["STATE_CHANGED", "INVALID_OBSERVATION", "PLAYER_IDENTITY_MISMATCH", "CANCELED"]) {
		const { run, moves, deps, rooms } = game();
		const abort = new AbortController();
		const call = deps.call;
		deps.call = async (args, opts) => {
			const result = await call(args, opts);
			if (args.command === "observe") {
				if (fault === "STATE_CHANGED") rooms.hall.actions = ["trap"];
				if (fault === "INVALID_OBSERVATION") rooms.hall.actions = [{ command: "secret" }];
				if (fault === "PLAYER_IDENTITY_MISMATCH") deps.scan = () => [];
				if (fault === "CANCELED") abort.abort();
			}
			return result;
		};
		assert.equal((await run({ allowedActions }, abort.signal)).code, fault);
		assert.deepEqual(moves, []);
	}
});

test("stops on new exceptions or game errors and preserves evidence", async () => {
	for (const log of [true, false]) {
		const { run, moves, deps, rooms } = game();
		const call = deps.call;
		if (log) deps.call = async (args, opts) => args.command === "player_logs" && moves.length ?
			{ result: { logs: [{ seq: 2, message: "broken" }] } } : call(args, opts);
		else rooms.tower.gameError = "broken";
		const result = await run({ allowedActions: ["lift", "unlock"] });
		assert.equal(result.reason, "error");
		assert.equal(result.success, false);
		assert.match(JSON.stringify(result.findings), /broken/);
		assert.deepEqual(moves, ["lift"]);
		assert.ok(result.scenarioPath);
	}
});

test("replans when a remembered transition changes and invalidates actions missing from live state", async () => {
	const learned = await game().run({ allowedActions, goal: "escaped" });
	const changed = game();
	const call = changed.deps.call;
	changed.deps.call = (args, opts) => call(args.command === "lift" ? { ...args, command: "trap" } : args, opts);
	const result = await changed.run({ allowedActions, goal: "escaped", memoryPath: learned.memoryPath });
	assert.equal(result.reason, "dead_end");
	assert.match(JSON.stringify(result.findings), /route_changed/);
	const missing = game();
	missing.rooms.hall.actions = ["secret"];
	const denied = await missing.run({ allowedActions, goal: "escaped", memoryPath: learned.memoryPath });
	assert.equal(denied.reason, "no_allowed_actions");
	assert.match(JSON.stringify(denied.findings), /state_changed/);
	assert.deepEqual(missing.moves, []);
});

test("never retries an uncertain action and retains an attempted scenario", async () => {
	const { run, deps, moves } = game();
	const call = deps.call;
	deps.call = async (args, opts) => {
		const response = await call(args, opts);
		return args.command === "lift" ? { success: false, code: "LOST_RESPONSE", error: "lost reply" } : response;
	};
	const result = await run({ allowedActions: ["lift"] });
	assert.equal(result.code, "LOST_RESPONSE");
	assert.deepEqual(moves, ["lift"]);
	assert.equal(JSON.parse(await readFile(String(result.attemptPath), "utf8")).steps.at(-1).command, "lift");
	assert.equal(result.scenarioPath, undefined);
});

