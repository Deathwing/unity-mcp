import "./test-temp.js";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdtemp, readFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { runMissionAgent } from "./mission-agent.js";
import { runPlayAgent } from "./play-agent.js";
import { playerDeps, type Obj } from "./player-scenario.js";
import { createWorkflowContext } from "./workflow-context.js";

type Term = { key: string; value: string };
type Rules = { id: string; revision: number; deadline: number; facts: { id: string; choices: string[]; initial: string }[];
	actions: { id: string; label: string; actor: string; ticks: number; risk: number; requires: Term[]; changes: Term[] }[];
	goal: Term[]; forbidden: { id: string; when: Term[] }[] };
const ferry: Rules = JSON.parse(await readFile(new URL("../showcase/Assets/Ferry/LastFerry.json", import.meta.url), "utf8"));
const record = { pid: 7, processStartedAt: "test-start", port: 24000, token: "secret" };
const args = { mode: "mission", adapter: "port", pid: record.pid, processStartedAt: record.processStartedAt, allowedActions: ferry.actions.map(a => a.id) };

function game(rules = ferry, capabilities = { actions: rules.actions.map(a => a.id), actors: [...new Set(rules.actions.map(a => a.actor))] }) {
	const commands: string[] = [], steps: Obj[] = [];
	let tick = 0, sequence = 0, generation = 0;
	const facts = new Map<string, string>();
	const nonce = () => generation.toString(16).padStart(32, "0");
	const initial = () => { generation++; tick = 0; sequence = 0; for (const f of rules.facts) facts.set(f.id, f.initial); };
	initial();
	const fingerprint = createHash("sha256").update(JSON.stringify(rules)).digest("hex");
	const matches = (terms: Term[], state = facts) => terms.every(t => state.get(t.key) === t.value);
	const available = () => rules.actions.filter(a => {
		if (!capabilities.actions.includes(a.id) || !capabilities.actors.includes(a.actor)) return false;
		if (matches(rules.goal) || !matches(a.requires) || matches(a.changes) || (rules.deadline && tick + a.ticks > rules.deadline)) return false;
		const next = new Map(facts);
		for (const { key, value } of a.changes) next.set(key, value);
		return rules.forbidden.every(e => !matches(e.when, next));
	});
	const deps = { ...playerDeps, delay,
		hello: async () => ({ commands: ["inspect", "step", "restart"].map(s => ({ name: "port_" + s, readOnly: s === "inspect", builtin: false })) }),
		scan: () => [record], call: (async (request, options) => {
			commands.push(request.command);
			assert.deepEqual(options?.scan?.(), [record]);
			const params = request.params!;
			if (request.command === "port_restart") { initial(); return { result: { success: true } }; }
			if (request.command === "port_step") {
				if (params.generation !== nonce()) return { result: { success: false } };
				assert.equal(params.expectedSequence, sequence);
				assert.equal(params.fingerprint, fingerprint);
				const a = available().find(a => a.id === params.action && a.actor === params.actor);
				assert.ok(a);
				for (const { key, value } of a.changes) facts.set(key, value);
				tick += a.ticks; sequence++; steps.push(params);
				return { result: { success: true } };
			}
			assert.equal(request.command, "port_inspect");
			return { result: { success: true, rules, generation: nonce(), capabilities, won: matches(rules.goal), busy: false, available: available().map(a => a.id),
				save: { format: 1, mission: rules.id, fingerprint, tick, sequence, values: [...facts].map(([key, value]) => ({ key, value })) } } };
		}) satisfies typeof playerDeps.call,
	};
	return { deps: deps as typeof playerDeps & { delay: typeof delay }, facts, commands, steps };
}

test("100 isolated seeded ferry trials retain a result, replay, legal battery ownership and both routes", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-trials-"));
	const routes = new Set<string>();
	const policies = ["fast", "cautious", "exploratory"];
	for (let seed = 0; seed < 100; seed++) {
		const trial = game();
		const policy = policies[seed % 3];
		const result = await runPlayAgent({ ...args, policy, seed, restart: true }, project, undefined, trial.deps);
		assert.equal(result.outcome, "won", JSON.stringify(result));
		const replay = JSON.parse(await readFile(result.replayPath as string, "utf8"));
		assert.equal(replay.seed, seed);
		assert.equal(replay.frames.length, trial.steps.length + 1);
		assert.equal(replay.identity.pid, record.pid);
		assert.ok(!JSON.stringify(replay).includes(record.token));
		assert.equal(replay.frames.at(-1).save.values.find((f: Term) => f.key === "battery").value, "beacon");
		assert.ok(replay.frames.at(-1).save.tick <= ferry.deadline);
		const route = trial.steps.find(s => String(s.action).startsWith("walk_"))?.action;
		assert.ok(typeof route === "string");
		if (policy === "fast") assert.equal(route, "walk_cliff");
		if (policy === "cautious") assert.equal(route, "walk_dock");
		if (policy === "exploratory") routes.add(route);
		assert.equal(trial.commands.filter(c => c === "port_restart").length, 1);
	}
	assert.deepEqual(routes, new Set(["walk_cliff", "walk_dock"]));
});

test("custom objectives, cooperative actor bindings, state exclusions and time/step limits work in another mission", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-crew-"));
	const term = (value: string) => [{ key: "keycard", value }];
	const crew: Rules = { id: "crew", revision: 1, deadline: 3, facts: [{ id: "keycard", choices: ["locker", "pilot", "engineer", "used"], initial: "locker" }],
		actions: [
			{ id: "take", label: "Take card", actor: "pilot", ticks: 1, risk: 0, requires: term("locker"), changes: term("pilot") },
			{ id: "pass", label: "Pass to engineer", actor: "pilot", ticks: 1, risk: 0, requires: term("pilot"), changes: term("engineer") },
			{ id: "unlock", label: "Open hatch", actor: "engineer", ticks: 1, risk: 0, requires: term("engineer"), changes: term("used") },
		], goal: term("used"), forbidden: [] };
	const run = async (rules: Rules, arg: Obj) => {
		const g = game(rules);
		const result = await runMissionAgent({ ...args, allowedActions: ["take", "pass", "unlock"], ...arg }, project, undefined, g.deps);
		assert.ok(!g.commands.includes("port_restart"));
		return { result, g };
	};
	const complete = await run(crew, {});
	assert.equal(complete.result.outcome, "won");
	assert.deepEqual(complete.g.steps.map(a => a.actor), ["pilot", "pilot", "engineer"]);
	assert.equal((await run(crew, { goal: term("engineer") })).result.outcome, "goal_reached");
	assert.equal((await run({ ...crew, deadline: 2 }, {})).result.outcome, "stuck");
	assert.equal((await run({ ...crew, forbidden: [{ id: "quarantine", when: term("engineer") }] }, {})).result.outcome, "stuck");
	assert.equal((await run(crew, { maxSteps: 1 })).result.outcome, "step_budget");
	assert.deepEqual((await run(crew, { allowedActions: ["take", "unlock"] })).g.steps, []);
});

test("the first move avoids shortcuts requiring a disabled later action or actor", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-fork-"));
	const value = (v: string) => [{ key: "place", value: v }];
	const edge = (id: string, from: string, to: string, ticks: number, actor = "") => ({
		id, label: id, actor, ticks, risk: 0, requires: value(from), changes: value(to),
	});
	const rules: Rules = { id: "fork", revision: 1, deadline: 9, facts: [{ id: "place", initial: "start", choices: ["start", "shortcut", "detour", "exit"] }],
		actions: [edge("turn", "start", "shortcut", 1), edge("unlock", "shortcut", "exit", 1, "keeper"),
			edge("walk", "start", "detour", 2), edge("cross", "detour", "exit", 2)], goal: value("exit"), forbidden: [] };
	const allowedActions = rules.actions.map(a => a.id);
	for (const capabilities of [{ actions: ["turn", "walk", "cross"], actors: ["", "keeper"] }, { actions: allowedActions, actors: [""] }]) {
		const g = game(rules, capabilities);
		const result = await runMissionAgent({ ...args, allowedActions }, project, undefined, g.deps);
		assert.equal(result.outcome, "won");
		assert.deepEqual(result.actions, ["walk", "cross"]);
	}
});

test("missing binding, impossible min/max clocks and a reset between observation and dispatch fail closed", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-generation-"));
	const rules = { ...ferry, actions: ferry.actions.map(a => ({ ...a, ticks: 2 })) };
	for (const scenario of ["legacy", "low", "high", "reset"]) {
		const g = game(rules), call = g.deps.call;
		g.deps.call = async (req, opt) => {
			if (scenario === "reset" && req.command === "port_step") await call({ ...req, command: "port_restart" }, opt);
			const reply = await call(req, opt) as { result: Obj };
			if (req.command === "port_inspect") {
				if (scenario === "legacy") delete reply.result.generation;
				if (scenario === "low" || scenario === "high")
					Object.assign(reply.result.save as Obj, { sequence: 1, tick: scenario === "low" ? 1 : 3 });
			}
			return reply;
		};
		const result = await runMissionAgent(args, project, undefined, g.deps);
		assert.equal(result.success, false);
		assert.equal(g.steps.length, 0);
		assert.equal(g.commands.filter(name => name === "port_step").length, scenario === "reset" ? 1 : 0);
	}
});

test("a resource diverging after an accepted input retains its expected and observed owners and stops at that step", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-divergence-"));
	const g = game();
	const call = g.deps.call;
	g.deps.call = async (req, opt) => {
		const response = await call(req, opt);
		if (req.command === "port_step" && req.params?.action === "install_crane") g.facts.set("battery", "pack");
		return response;
	};
	const result = await runMissionAgent({ ...args, policy: "cautious" }, project, undefined, g.deps);
	assert.equal(result.outcome, "diverged");
	assert.deepEqual(result.differences, [{ key: "battery", expected: "crane", observed: "pack" }]);
	assert.deepEqual(g.steps.map(s => s.action), ["pick_up", "install_crane"]);
	const replay = JSON.parse(await readFile(result.replayPath as string, "utf8"));
	assert.equal(replay.frames.length, 3);
	assert.equal(replay.pending, "install_crane");
});

test("busy adapters time out and a dropped post-action observation never repeats a step", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-busy-"));
	const g = game(), call = g.deps.call;
	g.deps.call = async (req, opt) => {
		const response = await call(req, opt) as { result: Obj };
		response.result.busy = true;
		return response;
	};
	assert.equal((await runMissionAgent({ ...args, timeoutMs: 120 }, project, undefined, g.deps)).outcome, "timeout");
	assert.equal(g.steps.length, 0);
	g.deps.call = async (req, opt) => {
		if (g.steps.length) throw new Error("Player disconnected");
		return call(req, opt);
	};
	const failed = await runMissionAgent(args, project, undefined, g.deps);
	assert.equal(failed.outcome, "interrupted");
	assert.equal(failed.pending, "pick_up");
	assert.equal(g.steps.length, 1);
});

test("missing ownership in an otherwise identified save records the first failed checkpoint", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-missing-"));
	const g = game(), call = g.deps.call;
	g.deps.call = async (req, opt) => {
		const response = await call(req, opt) as { result: Obj };
		if (req.command === "port_inspect" && g.steps.length) {
			const save = response.result.save as { values: Term[] };
			save.values = save.values.filter(t => t.key !== "battery");
		}
		return response;
	};
	const result = await runPlayAgent(args, project, undefined, g.deps);
	assert.equal(result.outcome, "diverged");
	assert.deepEqual(result.differences, [{ key: "battery", expected: "pack", observed: null }]);
	const replay = JSON.parse(await readFile(result.replayPath as string, "utf8"));
	assert.equal(replay.failedSave.sequence, 1);
	assert.equal(replay.frames[0].save.sequence, 0);
	assert.equal(g.steps.length, 1);
});

test("player identity, denylist and trusted command metadata are enforced before inputs", async () => {
	const project = await mkdtemp(join(tmpdir(), "mission-binding-"));
	const g = game();
	assert.equal((await runMissionAgent({ ...args, processStartedAt: "wrong" }, project, undefined, g.deps)).code, "PLAYER_IDENTITY_MISMATCH");
	assert.equal((await runMissionAgent(args, project, undefined, g.deps, createWorkflowContext(new Set(["unity_player_command"])))).code, "TOOL_DISABLED");
	assert.equal((await runMissionAgent({ ...args, allowedActions: undefined }, project, undefined, g.deps)).success, false);
	g.deps.hello = async () => ({ commands: [{ name: "port_inspect", builtin: true, readOnly: true }] });
	assert.equal((await runMissionAgent(args, project, undefined, g.deps)).success, false);
	assert.deepEqual(g.commands, []);
});
