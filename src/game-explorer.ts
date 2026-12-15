import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { readReplayFile } from "./player-journey.js";
import { exploreWorld, worldOptions } from "./world-explorer.js";
import { artifactsDirectory } from "./player-journey-visual.js";
import {
	asFailure, compact, connectPlayer, isObject, pause, playerDeps, playerIdentity, remaining, runOptions,
	scenarioSchema, ScenarioError, toolSchema, writeReplay, type Obj, type Scenario,
} from "./player-scenario.js";

const name = z.string().min(1).max(96).refine(v => v === v.trim() && Buffer.byteLength(JSON.stringify(v)) <= 192);
const names = z.array(name).max(32).refine(a => new Set(a).size === a.length);
const options = z.strictObject({
	...playerIdentity, ...runOptions,
	observation: name.optional(),
	world: worldOptions.optional(),
	allowedActions: names.optional(),
	goal: name.optional(),
	memoryPath: z.string().min(1).optional(),
	maxActions: z.int().min(1).max(30).optional(),
	settleMs: z.int().min(0).max(5000).optional(),
});
export const GAME_EXPLORER_TOOL: Tool = {
	name: "unity_game_explorer",
	description: "Explore a disposable development player. world:{} surveys. world:{auto:true,keys} seeks a unique goal, or give actor and destination. Adapters use observation, allowedActions and goal.",
	inputSchema: toolSchema(options),
};

const node = z.strictObject({ state: name, actions: names, goals: names.optional() });
const observation = node.extend({
	blockers: z.array(z.string().max(256)).max(16).optional(),
	gameError: z.string().min(1).max(512).optional(),
});
const edge = z.strictObject({ from: name, action: name, to: name });
const memory = z.strictObject({
	format: z.literal("unity-game-explorer/1"), observation: name,
	states: z.array(node).max(128), edges: z.array(edge).max(256),
});
type State = z.infer<typeof node>;
type Edge = z.infer<typeof edge>;
type View = z.infer<typeof observation>;

// Paths in a previous run are predictions. Plan again after each single input.
// Even intermediate nodes must offer the action and it must still be permitted.
function plan(start: string, states: Map<string, State>, edges: Edge[], allowed: Set<string>, goal?: string) {
	const queue = [{ state: start, first: "" }];
	const seen = new Set([start]);
	let frontier: string | undefined;
	for (const { state, first } of queue) {
		const here = states.get(state);
		if (!here) continue;
		if (goal && here.goals?.includes(goal)) return first;
		for (const action of here.actions) {
			if (!allowed.has(action)) continue;
			const step = first || action;
			const known = edges.find(e => e.from === state && e.action === action);
			if (!known) frontier ??= step;
			else if (!seen.has(known.to)) {
				seen.add(known.to);
				queue.push({ state: known.to, first: step });
			}
		}
	}
	return frontier;
}

function check(command: string, view: View): Scenario["steps"][number] {
	const expect: NonNullable<Scenario["steps"][number]["expect"]> = [{ path: "state", equals: view.state },
		{ path: "actions", equals: view.actions }];
	if (view.goals) expect.push({ path: "goals", equals: view.goals });
	expect.push(view.gameError ? { path: "gameError", equals: view.gameError } : { path: "gameError", absent: true });
	if (view.blockers) expect.push({ path: "blockers", equals: view.blockers });
	return { name: "Observe " + view.state, command, expect };
}

export async function runGameExplorer(args: Obj, project: string, signal?: AbortSignal, deps = playerDeps): Promise<Obj> {
	const findings: Obj[] = [], transitions: Edge[] = [];
	const report: Obj = { findings, transitions, actions: 0 };
	try {
		const input = options.parse(args);
		const deadline = Date.now() + (input.timeoutMs ?? 60000);
		const previous = input.memoryPath ? memory.parse(await readReplayFile(project, input.memoryPath)) : undefined;
		const player = await connectPlayer(input, input.discoveryDirectories, project, deadline, signal, deps);
		const reads = [...player.commands.values()].filter(c => c.builtin === false && c.readOnly === true);
		const adapters = reads.filter(c => c.description?.includes("[game-explorer]")).map(c => c.name);
		const custom = input.observation || input.memoryPath || input.allowedActions || input.goal;
		if (input.world && custom) throw new ScenarioError("INVALID_ARGS", "Choose either world or custom observation options.");
		if (input.world || (!custom && !adapters.length && player.commands.get("player_world")?.builtin))
			return exploreWorld(player, input.world ?? {}, project, deadline, input.maxActions, input.settleMs, signal);
		Object.assign(report, { player: player.identity, adapters: adapters.slice(0, 64) });
		const command = input.observation ?? (adapters.length === 1 ? adapters[0] : undefined);
		if (!command || !reads.some(c => c.name === command))
			throw new ScenarioError("OBSERVATION_REQUIRED", "Choose one advertised read-only custom observation returning {state, actions, goals?}.",
				{ readOnly: reads.slice(0, 64).map(c => c.name) });
		name.parse(command);
		report.observation = command;
		if (previous && previous.observation !== command) throw new Error("Memory belongs to a different observation.");
		const allowed = new Set(input.allowedActions);
		for (const action of allowed) {
			const c = player.commands.get(action);
			if (c?.builtin !== false || c.readOnly !== false)
				throw new ScenarioError("ACTION_NOT_ALLOWED", "Expected an advertised custom action: " + action);
		}
		const read = async () => {
			const parsed = observation.safeParse(await player.call(command, {}, deadline));
			if (!parsed.success) throw new ScenarioError("INVALID_OBSERVATION", z.prettifyError(parsed.error).slice(0, 1024));
			// Guarantee that even the longest candidate fits the scenario reader.
			if (Buffer.byteLength(JSON.stringify(check(command, parsed.data))) > 1600)
				throw new ScenarioError("OBSERVATION_TOO_LARGE", "Use shorter state, action and evidence labels.");
			return parsed.data;
		};
		const logs = player.commands.get("player_logs")?.builtin === true;
		report.logMonitoring = logs;
		const seen = new Set<number>();
		async function errors() {
			if (!logs) return [];
			const result = await player.call("player_logs", { types: ["Assert", "Error", "Exception"], count: 100 }, deadline);
			if (!isObject(result) || !Array.isArray(result.logs)) throw new ScenarioError("INVALID_LOGS", "Expected player logs.");
			if (result.logs.length >= 100) report.logWindowFull = true;
			return result.logs.filter(e => {
				if (!isObject(e) || typeof e.seq !== "number") return true;
				if (seen.has(e.seq)) return false;
				seen.add(e.seq);
				return true;
			});
		}
		const states = new Map(previous?.states.map(s => [s.state, s]));
		let edges = previous?.edges ?? [];
		if (previous && (states.size !== previous.states.length ||
			edges.some(e => !states.get(e.from)?.actions.includes(e.action) || !states.has(e.to)) ||
			new Set(edges.map(e => JSON.stringify([e.from, e.action]))).size !== edges.length))
			throw new Error("Memory must describe unique states and one destination per observed action.");
		const dir = await artifactsDirectory(project);
		report.directory = dir;
		const steps: Scenario["steps"] = [];
		const settleMs = input.settleMs ?? 200;
		await errors();
		let view = await read();
		let reason: string;
		for (;;) {
			remaining(deadline, signal);
			report.current = view;
			steps.push(check(command, view));
			const { state, actions, goals } = view;
			const last = transitions.at(-1);
			if (last?.from === state) findings.push({ kind: "unchanged", ...last });
			if (view.blockers?.length) findings.push({ kind: "blocked", state, blockers: view.blockers });
			const failures = await errors();
			if (view.gameError || failures.length) {
				findings.push({ kind: "error", state, error: view.gameError, logs: compact(failures) });
				reason = "error";
				break;
			}
			const old = states.get(state);
			if (old && JSON.stringify([old.actions, old.goals]) !== JSON.stringify([actions, goals])) {
				findings.push({ kind: "state_changed", state });
				edges = edges.filter(e => e.from !== state);
			}
			states.delete(state);
			states.set(state, { state, actions, goals });
			if (last && states.get(last.from)?.actions.includes(last.action)) {
				const prior = edges.find(e => e.from === last.from && e.action === last.action);
				if (prior && prior.to !== state) findings.push({ kind: "route_changed", expected: prior.to, ...last });
				edges = edges.filter(e => e !== prior);
				edges.push(last);
			}
			if (input.goal && goals?.includes(input.goal)) { reason = "goal"; break; }
			if (!actions.length && !goals?.length) findings.push({ kind: "dead_end", state });
			if (!allowed.size) { reason = "survey"; break; }
			if (!actions.length) { reason = goals?.length ? "terminal" : "dead_end"; break; }
			if (!actions.some(a => allowed.has(a))) { reason = "no_allowed_actions"; break; }
			const action = plan(state, states, edges, allowed, input.goal);
			if (!action) { reason = "exhausted"; break; }
			if (transitions.length >= (input.maxActions ?? 12)) { reason = "action_limit"; break; }
			const fresh = await read();
			if (JSON.stringify(fresh) !== JSON.stringify(view) || !fresh.actions.includes(action) || !allowed.has(action))
				throw new ScenarioError("STATE_CHANGED", "Observation changed before dispatch. Survey again.", fresh);
			steps.push({ name: action, command: action, settleMs });
			report.attemptPath = await writeReplay(dir, "attempt-" + (transitions.length + 1), scenarioSchema.parse({ name: "Game exploration", steps }));
			report.actions = transitions.length + 1;
			await player.call(action, {}, deadline);
			await pause(Math.min(settleMs, remaining(deadline, signal)), signal);
			view = await read();
			transitions.push({ from: state, action, to: view.state });
		}
		report.scenarioPath = await writeReplay(dir, "scenario", scenarioSchema.parse({ name: "Game exploration", steps }));
		const file = { format: "unity-game-explorer/1", observation: command, states: [...states.values()], edges };
		while (file.states.length > 128 || file.edges.length > 256 || Buffer.byteLength(JSON.stringify(file)) > 65536) {
			if (file.edges.length > 256) file.edges.shift();
			else {
				const removed = file.states.shift()!.state;
				file.edges = file.edges.filter(e => e.from !== removed && e.to !== removed);
			}
			report.memoryTrimmed = true;
		}
		report.memoryPath = await writeReplay(dir, "memory", file);
		return { ...report, success: reason !== "error", ...(reason === "error" && { code: "GAME_ERROR", error: "See game or player errors in findings." }), reason, knownStates: file.states.length, knownEdges: file.edges.length,
			...(input.goal && { goal: input.goal, reached: reason === "goal" }) };
	} catch (error) {
		return { ...asFailure(error), ...report };
	}
}

