import { writeFile } from "node:fs/promises";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { isDeepStrictEqual } from "node:util";
import { z } from "zod";
import { artifactsDirectory } from "./player-journey-visual.js";
import { connectPlayer, isObject, playerDeps, playerIdentity, remaining, runOptions, ScenarioError, toolSchema, type Obj } from "./player-scenario.js";
import { createWorkflowContext } from "./workflow-context.js";

const id = z.string().regex(/^[a-z][a-z0-9_]{0,31}$/);
const distinct = <T>(values: T[]) => new Set(values).size === values.length;
const term = z.object({ key: id, value: id });
const terms = z.array(term).max(48).refine(values => distinct(values.map(v => v.key)), "Repeated fact");
const nonemptyTerms = terms.refine(values => values.length > 0, "At least one fact is required");
const action = z.object({ id, label: z.string().min(1).max(96).refine(v => !!v.trim() && !/\p{Cc}/u.test(v)), actor: z.union([id, z.literal("")]).nullish().transform(v => v ?? ""),
	ticks: z.int().min(1).max(10000), risk: z.int().min(0).max(10000), requires: terms.nullish().transform(v => v ?? []), changes: nonemptyTerms });
const rulesSchema = z.object({
	id, revision: z.int().min(1), deadline: z.int().min(0).max(1000000),
	facts: z.array(z.object({ id, choices: z.array(id).min(2).max(32).refine(distinct), initial: id })).min(1).max(48),
	actions: z.array(action).min(1).max(96), goal: nonemptyTerms,
	forbidden: z.array(z.object({ id, when: nonemptyTerms })).max(48).nullish().transform(v => v ?? []),
});
const saveSchema = z.object({ format: z.literal(1), mission: id, fingerprint: z.string().regex(/^[0-9a-f]{64}$/),
	tick: z.int().min(0).max(2147483647), sequence: z.int().min(0), values: nonemptyTerms });
const options = z.object({
	mode: z.literal("mission"), adapter: id.refine(v => v !== "player"), allowedActions: z.array(id).min(1).max(96).refine(distinct),
	goal: nonemptyTerms.optional(), policy: z.enum(["fast", "cautious", "exploratory"]).default("fast"),
	seed: z.int().min(-2147483648).max(2147483647).default(1), maxSteps: z.int().min(1).max(64).default(32),
	restart: z.boolean().default(false),
});
export const MISSION_AGENT_PROPERTIES = toolSchema(options).properties;
type Rules = z.infer<typeof rulesSchema>;
type Save = z.infer<typeof saveSchema>;
type Action = Rules["actions"][number];
type Terms = Rules["goal"];
type Policy = z.infer<typeof options>["policy"];
type State = Map<string, string>;
type Observation = { save: Save; state: State; available: string[]; won: boolean; generation: string; capabilities: { actions: string[]; actors: string[] } };
type Frame = { action: string | null; actor: string; elapsedMs: number; save: Save };
type Difference = { key: string; expected: string; observed: string | null };
const matches = (state: State, expected: Terms) => expected.every(t => state.get(t.key) === t.value);
const stateKey = (rules: Rules, values: State) => rules.facts.map(f => values.get(f.id)).join("|");
const valid = (condition: unknown, message: string): void => { if (!condition) throw new Error(message); };

function validateTerms(rules: Rules, values: Terms) {
	for (const { key, value } of values) valid(rules.facts.some(f => f.id === key && f.choices.includes(value)), "Unknown mission fact or choice: " + key + "=" + value);
}
function stateDifferences(expected: State, actual: State) {
	const result: Difference[] = [];
	for (const [key, value] of expected) if (value !== actual.get(key))
		result.push({ key, expected: value, observed: actual.get(key) ?? null });
	return result;
}

function model(raw: unknown) {
	if (!isObject(raw) || JSON.stringify(raw).length > 131072) throw new Error("Missing or oversized mission rules.");
	const rules = rulesSchema.parse(raw);
	for (const rows of [rules.facts, rules.actions, rules.forbidden]) valid(distinct(rows.map(row => row.id)), "Duplicate mission definition identifier.");
	for (const f of rules.facts) valid(f.choices.includes(f.initial), "Initial choice missing for " + f.id);
	validateTerms(rules, rules.goal);
	for (const a of rules.actions) { validateTerms(rules, a.requires); validateTerms(rules, a.changes); }
	const initial = new Map(rules.facts.map(f => [f.id, f.initial]));
	for (const e of rules.forbidden) {
		validateTerms(rules, e.when);
		valid(!matches(initial, e.when), "Starting state violates " + e.id);
	}
	return rules;
}

function observation(raw: Obj, rules: Rules): Observation {
	const save = saveSchema.parse(raw.save);
	const ticks = rules.actions.map(a => a.ticks);
	valid(save.mission === rules.id && save.sequence * Math.min(...ticks) <= save.tick && save.tick <= save.sequence * Math.max(...ticks) &&
		(!rules.deadline || save.tick <= rules.deadline), "Save mission or clock is invalid.");
	validateTerms(rules, save.values);
	const state = new Map(save.values.map(t => [t.key, t.value]));
	for (const f of rules.facts) {
		valid(state.has(f.id), "Save is missing fact " + f.id);
		if (!save.sequence) valid(state.get(f.id) === f.initial, "Unexpected initial value for " + f.id);
	}
	for (const e of rules.forbidden) valid(!matches(state, e.when), "Save violates " + e.id);
	valid(typeof raw.won === "boolean" && raw.won === matches(state, rules.goal), "Adapter win flag disagrees with mission facts.");
	const available = z.array(id).max(96).refine(distinct).parse(raw.available);
	const generation = z.string().regex(/^[0-9a-f]{32}$/).parse(raw.generation);
	const capabilities = z.object({ actions: z.array(id).max(96).refine(distinct), actors: z.array(z.union([id, z.literal("")])).max(97).refine(distinct) }).parse(raw.capabilities);
	capabilities.actions.sort();
	capabilities.actors.sort();
	valid(capabilities.actions.every(name => rules.actions.some(a => a.id === name)), "Adapter capability contains an unknown action.");
	valid(available.every(name => rules.actions.some(a => a.id === name && capabilities.actions.includes(name) && capabilities.actors.includes(a.actor))), "Available action exceeds the adapter capability.");
	return { save, state, available, generation, capabilities, won: raw.won === true };
}

function advance(rules: Rules, state: State, tick: number, a: Action) {
	if (tick > (rules.deadline || 2147483647) - a.ticks || !matches(state, a.requires) || matches(state, a.changes)) return;
	const next = new Map(state);
	for (const t of a.changes) next.set(t.key, t.value);
	if (!rules.forbidden.some(e => matches(next, e.when))) return next;
}

function seeded(seed: number, name: string) {
	let hash = seed >>> 0;
	for (const c of name) hash = Math.imul(hash ^ c.charCodeAt(0), 0x01000193);
	hash ^= hash >>> 16;
	return Math.imul(hash, 0x85ebca6b) >>> 0;
}
function stopReason(e: unknown, signal: AbortSignal | undefined, deadline: number) {
	const code = e instanceof ScenarioError ? e.code : (e as { code?: string })?.code;
	const outcome = signal?.aborted || code === "CANCELED" ? "canceled" :
		code === "TIMEOUT" || Date.now() >= deadline ? "timeout" : "interrupted";
	return { outcome, code, error: String((e as Error).message).slice(0, 512) };
}
type Node = { state: State; tick: number; cost: number; depth: number; first?: Action; active: boolean };

/** Search cost, arrival time and step count are separate: a cheaper late route can miss the tide. */
function choose(rules: Rules, seen: Observation, goal: Terms, allowed: Set<string>, policy: Policy, seed: number, steps: number,
	deadline: number, signal?: AbortSignal): { first?: Action; outcome: string; explored: number } {
	const actions = rules.actions.filter(a => allowed.has(a.id) && seen.capabilities.actions.includes(a.id) && seen.capabilities.actors.includes(a.actor)).map(a => {
		const tie = seeded(seed, a.id);
		const cost = policy === "fast" ? a.ticks : policy === "cautious" ? a.risk * 2147483648 + a.ticks : a.ticks + tie % 19;
		return { a, cost, tie };
	}).sort((a, b) => a.tie - b.tie);
	const start: Node = { state: seen.state, tick: seen.save.tick, cost: 0, depth: 0, active: true };
	// A sorted frontier, largest cost first; popping the cheapest node is constant time.
	const frontier = [start];
	const labels = new Map<string, Node[]>([[stateKey(rules, seen.state), [start]]]);
	let explored = 0, generated = 1, transitions = 0, clipped = false;
	while (frontier.length) {
		remaining(deadline, signal);
		const node = frontier.pop()!;
		if (!node.active) continue;
		if (++explored > 2048) return { outcome: "planner_budget", explored };
		if (matches(node.state, goal)) return { first: node.first, outcome: "found", explored };
		if (matches(node.state, rules.goal)) continue;
		if (node.depth === steps) { clipped = true; continue; }
		for (const { a, cost } of actions) {
			if (!node.depth && !seen.available.includes(a.id)) continue;
			if (++transitions > 65536) return { outcome: "planner_budget", explored };
			const state = advance(rules, node.state, node.tick, a);
			if (!state) continue;
			const next: Node = { state, tick: node.tick + a.ticks, cost: node.cost + cost, depth: node.depth + 1, first: node.first ?? a, active: true };
			const key = stateKey(rules, state);
			const previous = labels.get(key) ?? [];
			const dominates = (one: Node, other: Node) => one.cost <= other.cost && one.tick <= other.tick && one.depth <= other.depth;
			if (previous.some(p => dominates(p, next))) continue;
			if (++generated > 4096) return { outcome: "planner_budget", explored };
			for (const p of previous) if (dominates(next, p)) p.active = false;
			labels.set(key, [...previous.filter(p => p.active), next]);
			let lo = 0, hi = frontier.length;
			while (lo < hi) {
				const mid = (lo + hi) >>> 1;
				if (frontier[mid].cost > next.cost) lo = mid + 1;
				else hi = mid;
			}
			frontier.splice(lo, 0, next);
		}
	}
	return { outcome: clipped ? "step_budget" : "stuck", explored };
}

export async function runMissionAgent(args: Obj, project: string, signal?: AbortSignal, deps = { ...playerDeps, delay }, context = createWorkflowContext()): Promise<Obj> {
	try {
		context.assertAllowed("unity_player_command");
		const spec = options.parse(args);
		const identity = z.object(playerIdentity).parse(args);
		const directories = runOptions.discoveryDirectories.parse(args.discoveryDirectories);
		const timeout = z.int().min(100).max(120000).default(30000).parse(args.timeoutMs);
		const start = Date.now(), deadline = start + timeout;
		const peer = await connectPlayer(identity, directories, project, deadline, signal, deps);
		for (const suffix of spec.restart ? ["inspect", "step", "restart"] : ["inspect", "step"]) {
			const command = peer.commands.get(spec.adapter + "_" + suffix);
			valid(command?.builtin === false && command.readOnly === (suffix === "inspect"), "Missing or incorrectly classified custom adapter command: " + suffix);
		}
		const path = join(await artifactsDirectory(project), "mission.json");
		const call = async (suffix: "inspect" | "step" | "restart", params: Obj) => {
			const reply = await peer.call(spec.adapter + "_" + suffix, params, deadline);
			if (!isObject(reply) || reply.success !== true || reply.error) throw new Error("Adapter rejected " + suffix + ".");
			return reply;
		};
		let rules: Rules | undefined, fingerprint: string | undefined, rulesText: string | undefined;
		let failedSave: Save | undefined;
		let binding: Pick<Observation, "generation" | "capabilities"> | undefined;
		const observe = async (restartedFrom?: string) => {
			for (;;) {
				const raw = await call("inspect", {});
				if (!rules) { rules = model(raw.rules); rulesText = JSON.stringify(raw.rules); }
				else if (JSON.stringify(raw.rules) !== rulesText) {
					valid(isDeepStrictEqual(model(raw.rules), rules), "Mission rules changed during observation.");
					rulesText = JSON.stringify(raw.rules);
				}
				let seen: Observation;
				try { seen = observation(raw, rules); }
				catch (e) {
					const candidate = saveSchema.safeParse(raw.save);
					if (candidate.success && candidate.data.fingerprint === fingerprint && candidate.data.mission === rules.id)
						failedSave = candidate.data;
					throw e;
				}
				if (fingerprint === undefined) fingerprint = seen.save.fingerprint;
				valid(fingerprint === seen.save.fingerprint, "Mission fingerprint changed during observation.");
				if (restartedFrom) valid(seen.generation !== restartedFrom, "Restart did not rotate mission generation.");
				if (binding) {
					valid(seen.generation === binding.generation, "Mission generation changed during observation.");
					valid(isDeepStrictEqual(seen.capabilities, binding.capabilities), "Adapter capabilities changed within the mission generation.");
				} else binding = { generation: seen.generation, capabilities: seen.capabilities };
				valid(typeof raw.busy === "boolean", "Adapter must report busy.");
				if (raw.busy === false) return seen;
				await deps.delay(Math.min(100, remaining(deadline, signal)), undefined, { signal });
			}
		};
		const frames: Frame[] = [], visited = new Set<string>();
		const record = (seen: Observation, a?: Action) => {
			frames.push({ action: a?.id ?? null, actor: a?.actor ?? "", elapsedMs: Date.now() - start, save: seen.save });
			visited.add(stateKey(rules!, seen.state));
		};
		let outcome = "interrupted", error: string | undefined, explored = 0, pending: string | undefined;
		let beforeRestart: Save | undefined, goal: Terms | undefined;
		let differences: Difference[] | undefined, expected: State | undefined;
		let stuckAt: Obj | undefined;
		let code: string | undefined;
		try {
			let seen = await observe();
			const mission = rules!;
			goal = spec.goal ?? mission.goal;
			validateTerms(mission, goal);
			const allowed = new Set(spec.allowedActions);
			valid(spec.allowedActions.every(name => mission.actions.some(a => a.id === name)), "An approved action ID is absent from the mission.");
			if (spec.restart) {
				beforeRestart = seen.save;
				pending = "restart";
				await call("restart", { seed: spec.seed });
				binding = undefined;
				seen = await observe(seen.generation);
				valid(seen.save.sequence === 0 && seen.save.tick === 0, "Restart did not restore the initial mission.");
				pending = undefined;
			}
			record(seen);
			while (!matches(seen.state, goal)) {
				const steps = spec.maxSteps - (frames.length - 1);
				if (!steps) { outcome = "step_budget"; break; }
				const route = choose(mission, seen, goal, allowed, spec.policy, spec.seed, steps, deadline, signal);
				explored += route.explored;
				const a = route.first;
				if (!a) {
					outcome = route.outcome;
					stuckAt = { tick: seen.save.tick, sequence: seen.save.sequence, available: seen.available,
						unmetGoal: goal.filter(t => seen.state.get(t.key) !== t.value) };
					break;
				}
				expected = advance(mission, seen.state, seen.save.tick, a)!;
				pending = a.id;
				await call("step", { action: a.id, actor: a.actor, expectedSequence: seen.save.sequence, fingerprint, generation: seen.generation });
				const next = await observe();
				record(next, a);
				differences = stateDifferences(expected, next.state);
				if (differences.length || next.save.sequence !== seen.save.sequence + 1 || next.save.tick !== seen.save.tick + a.ticks) {
					outcome = "diverged"; break;
				}
				pending = undefined;
				expected = undefined;
				seen = next;
			}
			if (matches(seen.state, goal)) outcome = seen.won ? "won" : "goal_reached";
		} catch (e) {
			({ code, outcome, error } = stopReason(e, signal, deadline));
			if (expected && failedSave) {
				outcome = "diverged";
				const actual = new Map(failedSave.values.map(t => [t.key, t.value]));
				differences = stateDifferences(expected, actual);
			}
		}
		const summary = { success: outcome === "won" || outcome === "goal_reached", outcome, code, error, pending, differences,
			fingerprint, explored, statesVisited: visited.size, stuckAt, actions: frames.slice(1).map(f => f.action), steps: Math.max(0, frames.length - 1) };
		await writeFile(path, JSON.stringify({ format: "unity-mission-run-v1", ...spec, identity: peer.identity, ...summary,
			goal, rules, beforeRestart, frames, failedSave }), { flag: "wx", mode: 0o600 });
		return { ...summary, replayPath: path };
	} catch (e) {
		return { success: false, ...stopReason(e, signal, Infinity) };
	}
}
