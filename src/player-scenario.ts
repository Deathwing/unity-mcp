import * as fs from "node:fs/promises";
import { createHash } from "node:crypto";
import * as path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { isDeepStrictEqual } from "node:util";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import {
	callPlayer, discoverPlayerPortFiles, newestPerPort, runPlayerCommand,
	type PlayerCommandInfo, type PlayerPortInfo, type PlayerWelcome,
} from "./player-bridge.js";
import { readReplayFile } from "./player-journey.js";
import { artifactsDirectory } from "./player-journey-visual.js";

export type Obj = Record<string, unknown>;
export const isObject = (v: unknown): v is Obj => !!v && typeof v === "object" && !Array.isArray(v);
const name = z.string().trim().min(1).max(160);
const role = z.string().regex(/^[A-Za-z][A-Za-z0-9_-]{0,31}$/).refine(v => !Object.hasOwn(Object.prototype, v));
const field = name.refine(v => v.split(".").every(Boolean));
const params = z.record(z.string(), z.unknown());
const assertion = z.strictObject({
	path: field, equals: z.unknown().optional(), min: z.number().optional(), max: z.number().optional(),
	absent: z.literal(true).optional(),
}).refine(a => Number(Object.hasOwn(a, "equals")) + Number(a.min !== undefined || a.max !== undefined) + Number(!!a.absent) === 1 &&
	(a.min === undefined || a.max === undefined || a.min <= a.max), "Use exactly one of absent:true, equals or an inclusive min/max range.");
const operation = { command: name, params: params.optional() };
const step = z.strictObject({
	recorded: z.record(role, z.record(field, z.unknown())).optional().describe("Exact observations from a previous run, keyed by role and field."),
	name, ...operation,
	roles: z.array(role).min(1).max(8).optional().describe("All roles by default. Each receives the command once per round."),
	perRole: z.record(role, params).optional().describe("Replace params for selected roles, e.g. different player inputs at the same barrier."),
	expect: z.array(assertion).min(1).max(16).optional(),
	agree: z.array(field).min(1).max(16).optional().describe("Require the same observed values across peers in one round."),
	tickPath: field.optional().describe("Require the same game-provided tick or event sequence across peers. Stable samples count advancing ticks."),
	waitMs: z.int().min(1).max(30000).optional(),
	settleMs: z.int().min(0).max(5000).optional().describe("Delay after the step before capture and the next step."),
	stableSamples: z.int().min(1).max(30).optional(),
	capture: z.boolean().optional(),
	track: z.array(field).min(1).max(16).optional().describe("Save observed values as exact assertions in a replay file."),
});
export const scenarioSchema = z.strictObject({ name, steps: z.array(step).min(1).max(64) });
export type Scenario = z.infer<typeof scenarioSchema>;
type Step = Scenario["steps"][number];
export const playerIdentity = {
	pid: z.int().min(1).max(2147483647), processStartedAt: name,
};
export const runOptions = {
	discoveryDirectories: z.array(z.string().min(1)).min(1).max(8).optional(),
	timeoutMs: z.int().min(100).max(900000).optional(),
};
export const failureTarget = z.strictObject({
	scene: name.optional(), path: z.string().trim().min(1).max(2048).optional(), name: name.optional(),
	id: name.optional(), component: name.optional(),
}).refine(value => Object.keys(value).length > 0, "Select a failure inspection target.");
const options = {
	...runOptions,
	inspectOnFailure: failureTarget.optional().describe("Selector for a player_inspect snapshot when a step fails."),
	scenario: scenarioSchema.optional(), scenarioPath: z.string().min(1).optional(),
	allowedActions: z.array(name).max(32).optional().describe("Explicitly permit these custom project commands once per step. Never read from the replay file."),
};
const solo = z.strictObject({ ...playerIdentity, ...options });
const multi = z.strictObject({ players: z.record(role, z.strictObject(playerIdentity)), ...options });

export function toolSchema(schema: z.ZodObject): Tool["inputSchema"] {
	const { $schema, ...input } = z.toJSONSchema(schema, { target: "draft-7", io: "input" });
	return input as Tool["inputSchema"];
}
const usage = " Use pid and processStartedAt from unity_list_players. Supply scenario or a project-relative scenarioPath. Inputs run once. Only advertised readOnly commands may poll. Assertions use dot paths. Returns a replay and first failure with per-player evidence.";
export const GAMEPLAY_TOOL: Tool = {
	name: "unity_gameplay_scenario",
	description: "Execute a development-player gameplay test with project observations, timed assertions, screenshots and recorded values." + usage,
	inputSchema: toolSchema(solo),
};
export const MULTIPLAYER_TOOL: Tool = {
	name: "unity_multiplayer_scenario",
	description: "Coordinate 2–8 named development players. Steps run concurrently across selected roles, then wait at a barrier. Check agreement on shared events or ticks." + usage,
	inputSchema: toolSchema(multi),
};

export const playerDeps = {
	scan: discoverPlayerPortFiles, call: runPlayerCommand,
	hello: async (target: PlayerPortInfo, ms: number, signal?: AbortSignal): Promise<PlayerWelcome> =>
		(await callPlayer(target, null, {}, ms, ms, undefined, signal)).welcome,
};
export type PlayerDeps = typeof playerDeps;
export class ScenarioError extends Error {
	constructor(readonly code: string, message: string, readonly detail?: unknown) { super(message); }
}
export function asFailure(e: unknown) {
	return { success: false, code: e instanceof ScenarioError ? e.code : "INVALID_ARGS",
		error: e instanceof z.ZodError ? z.prettifyError(e) : String((e as Error).message ?? e),
		...(e instanceof ScenarioError && e.detail !== undefined && { detail: compact(e.detail) }) };
}
export function compact(value: unknown, limit = 2048) {
	const json = JSON.stringify(value);
	return json && json.length > limit ? { truncated: true, preview: json.slice(0, limit) } : value;
}
type Binding = { pid: number; processStartedAt: string };
export function remaining(until: number, signal?: AbortSignal) {
	if (signal?.aborted) throw new ScenarioError("CANCELED", "Run canceled.");
	const ms = until - Date.now();
	if (ms <= 0) throw new ScenarioError("TIMEOUT", "Run deadline reached.");
	return ms;
}
export async function pause(ms: number, signal?: AbortSignal) {
	try { await delay(ms, undefined, { signal }); }
	catch { throw new ScenarioError("CANCELED", "Run canceled."); }
}

// Hold the original discovery credentials for the entire call, without ever serializing them.
export async function connectPlayer(binding: Binding, directories: string[] | undefined, project: string,
	until: number, signal: AbortSignal | undefined, deps: PlayerDeps) {
	const find = () => newestPerPort(deps.scan(directories)).current.filter(p =>
		p.pid === binding.pid && p.processStartedAt === binding.processStartedAt);
	const matches = find();
	const target = matches[0];
	if (matches.length !== 1 || !target.token)
		throw new ScenarioError("PLAYER_IDENTITY_MISMATCH", "Expected one authenticated process for pid " + binding.pid);
	const scan = () => {
		const now = find();
		if (now.length !== 1 || now[0].port !== target.port || now[0].token !== target.token)
			throw new ScenarioError("PLAYER_IDENTITY_MISMATCH", "Player identity changed during the run.");
		return now;
	};
	const welcome = await deps.hello(target, Math.min(5000, remaining(until, signal)), signal)
		.catch(e => { throw new ScenarioError(signal?.aborted ? "CANCELED" : "PLAYER_UNAVAILABLE", e.message); });
	const commands = new Map<string, PlayerCommandInfo>();
	for (const c of welcome.commands ?? []) commands.set(c.name, c);
	async function call(command: string, params: Obj, deadline: number): Promise<unknown> {
		const timeoutMs = remaining(deadline, signal);
		scan();
		const reply = await deps.call({ pid: binding.pid, command, params, timeoutMs }, {
			scan, baseDir: project, signal, verify: { identity: async () => null, prune: false },
		});
		if (!isObject(reply) || reply.success === false || !Object.hasOwn(reply, "result"))
			throw new ScenarioError(String(isObject(reply) && reply.code || "PLAYER_CALL_FAILED"),
				String(isObject(reply) && reply.error || "Player did not return a result for " + command), reply);
		return reply.result;
	}
	async function capture(dir: string, label: string, deadline: number) {
		const outputPath = path.join(dir, label + ".png");
		const result = await call("player_capture", { outputPath, includeInlineImage: false }, deadline);
		if (!isObject(result) || result.outputPath !== outputPath || !(await fs.stat(outputPath).catch(() => null))?.size)
			throw new ScenarioError("CAPTURE_MISSING", "Player did not produce the requested screenshot.");
		return { outputPath, frame: result.frame };
	}
	return { commands, call, capture, identity: { pid: binding.pid, processStartedAt: binding.processStartedAt, playerId: welcome.playerId } };
}
type Peer = Awaited<ReturnType<typeof connectPlayer>>;
const inputs = new Set(["player_ui_click", "player_ugui_click", "player_ui_key", "player_ui_pointer", "player_ui_scroll", "player_input"]);
const builtInReads = new Set(["player_info", "player_logs", "player_ui_query", "player_input_actions"]);
function validatePlan(scenario: Scenario, peers: Map<string, Peer>, allowed: string[]) {
	return scenario.steps.map(s => {
		const roles = s.roles ?? Array.from(peers.keys());
		if (new Set(roles).size !== roles.length || roles.some(r => !peers.has(r)) ||
			[...Object.keys(s.perRole ?? {}), ...Object.keys(s.recorded ?? {})].some(r => !roles.includes(r)))
			throw new Error(s.name + " has an unknown, duplicate or unselected role.");
		if (s.agree && roles.length < 2) throw new Error("agree requires at least two selected roles.");
		if ((s.stableSamples ?? 1) > 1 && !s.waitMs) throw new Error("stableSamples needs waitMs.");
		if (s.waitMs && !s.expect && !s.agree && !s.tickPath && !s.stableSamples && !s.recorded)
			throw new Error("waitMs requires a condition.");
		for (const r of roles) {
			const c = peers.get(r)!.commands.get(s.command);
			if (!c) throw new ScenarioError("COMMAND_UNAVAILABLE", r + " does not advertise " + s.command);
			const read = c.readOnly === true || (c.builtin === true && builtInReads.has(c.name));
			if (!read && (s.waitMs || s.agree || s.tickPath || s.track || s.recorded))
				throw new ScenarioError("READ_ONLY_REQUIRED", "Polling, agreement and recording require a read-only command: " + s.command);
			if (!read && !(c.builtin === true ? inputs.has(c.name) : c.builtin === false && allowed.includes(c.name)))
				throw new ScenarioError("ACTION_NOT_ALLOWED", "Unsupported input or unapproved custom action: " + c.name);
		}
		return { ...s, roles };
	});
}
function at(value: unknown, field: string) {
	for (const key of field.split(".")) {
		if (value === null || typeof value !== "object" || !Object.hasOwn(value, key)) return undefined;
		value = (value as Obj)[key];
	}
	return value;
}

function checkRound(s: Step & { roles: string[] }, results: Map<string, unknown>) {
	const reference = s.roles[0];
	const observations: Record<string, Obj> = Object.create(null);
	const problems: Obj[] = [];
	for (const r of s.roles) {
		const value = results.get(r);
		const observed: Obj = Object.create(null);
		observations[r] = observed;
		const fields = new Set([...(s.expect ?? []).filter(a => !a.absent).map(a => a.path), ...s.agree ?? [], ...s.track ?? [],
			...Object.keys(s.recorded?.[r] ?? {}), ...(s.tickPath ? [s.tickPath] : [])]);
		for (const key of fields) {
			const v = at(value, key);
			if (v === undefined) problems.push({ role: r, path: key, missing: true });
			else observed[key] = v;
		}
		for (const a of s.expect ?? []) {
			if (a.absent) {
				const actual = at(value, a.path);
				if (actual !== undefined) problems.push({ role: r, expected: a, observed: compact(actual) });
				continue;
			}
			const v = observed[a.path];
			if (Object.hasOwn(a, "equals") ? !isDeepStrictEqual(v, a.equals) :
				typeof v !== "number" || v < (a.min ?? -Infinity) || v > (a.max ?? Infinity))
				problems.push({ role: r, expected: a, observed: compact(v) });
		}
		for (const [key, expected] of Object.entries(s.recorded?.[r] ?? {})) {
			if (!isDeepStrictEqual(observed[key], expected))
				problems.push({ role: r, path: key, expected: compact(expected), observed: compact(observed[key]), recorded: true });
		}
		if (s.tickPath && !Number.isSafeInteger(observed[s.tickPath]))
			problems.push({ role: r, path: s.tickPath, expected: "integer game tick" });
		if (r !== reference) for (const key of [...s.agree ?? [], ...(s.tickPath ? [s.tickPath] : [])]) {
			if (!isDeepStrictEqual(observations[reference][key], observed[key]))
				problems.push({ role: r, path: key, reference, expected: compact(observations[reference][key]), observed: compact(observed[key]) });
		}
	}
	return { observations, problems, tick: s.tickPath ? observations[reference][s.tickPath] as number : undefined };
}

// Preserve stack frames for investigations even when the log buffer exceeds a compact preview.
export function scenarioLogs(value: unknown) {
	if (!isObject(value) || !Array.isArray(value.logs) || JSON.stringify(value).length <= 2048) return compact(value);
	const errors = value.logs.filter(isObject).filter(e => ["Exception", "Error", "Assert"].includes(String(e.type)));
	if (!errors.length) return compact(value);
	return { truncated: true, logs: errors.slice(-3).map(e => ({
		type: e.type, message: String(e.message ?? "").slice(0, 240), stackTrace: String(e.stackTrace ?? "").slice(0, 2000),
	})) };
}

// Keep failure identity independent of preview size and the values observed for a particular seed.
export function assertionDigest(problems: Obj[]) {
	const checks = problems.map(d => ({
		role: d.role, path: d.path ?? (isObject(d.expected) ? d.expected.path : undefined),
		missing: d.missing === true, reference: d.reference, recorded: d.recorded === true,
	}));
	return createHash("sha256").update(JSON.stringify(checks)).digest("hex");
}

export async function writeReplay(dir: string, file: string, data: unknown) {
	const json = JSON.stringify(data);
	if (Buffer.byteLength(json) > 65536) throw new ScenarioError("REPLAY_TOO_LARGE", "Replay exceeds 64 KiB. Track fewer or smaller fields.");
	const destination = path.join(dir, file + ".json");
	await fs.writeFile(destination, json, { flag: "wx", mode: 0o600 });
	return destination;
}

export async function runScenario(args: Obj, project: string, multiplayer: boolean, signal?: AbortSignal, deps = playerDeps,
	investigation = false): Promise<Obj> {
	const report: Obj = {};
	let afterSeq: number | undefined;
	let inspectOnFailure: z.infer<typeof failureTarget> | undefined;
	const peers = new Map<string, Peer>();
	const steps: Obj[] = [];
	let current: Obj | undefined;
	let dir: string | undefined;
	try {
		const input = multiplayer ? multi.parse(args) : solo.parse(args);
		inspectOnFailure = input.inspectOnFailure;
		const deadline = Date.now() + (input.timeoutMs ?? 60000);
		if ((input.scenario === undefined) === (input.scenarioPath === undefined))
			throw new Error("Provide either scenario or scenarioPath.");
		const scenario = input.scenario ?? scenarioSchema.parse(await readReplayFile(project, input.scenarioPath));
		if (Buffer.byteLength(JSON.stringify(scenario)) > 65536) throw new Error("Limit a scenario to 64 KiB.");
		const bindings = "players" in input ? Object.entries(input.players) : [["player", input] as const];
		if ((multiplayer && (bindings.length < 2 || bindings.length > 8)) ||
			new Set(bindings.map(([, p]) => p.pid)).size !== bindings.length)
			throw new Error("Use 2–8 distinct player processes for multiplayer.");
		const connections = await Promise.all(bindings.map(([, p]) =>
			connectPlayer(p, input.discoveryDirectories, project, deadline, signal, deps)));
		bindings.forEach(([r], i) => peers.set(r, connections[i]));
		const plan = validatePlan(scenario, peers, input.allowedActions ?? []);
		dir = await artifactsDirectory(project);
		const replayPath = await writeReplay(dir, "scenario", scenario);
		if (investigation) {
			const cursor = await peers.get("player")!.call("player_logs", { count: 1 }, deadline).catch(() => undefined);
			if (isObject(cursor) && Number.isSafeInteger(cursor.totalCaptured)) afterSeq = Number(cursor.totalCaptured);
		}
		Object.assign(report, { scenario: scenario.name, replayPath, steps,
			players: Object.fromEntries([...peers].map(([r, p]) => [r, p.identity])) });
		for (const [index, s] of plan.entries()) {
			const started = Date.now();
			const until = Math.min(deadline, started + (s.waitMs ?? 900000));
			const stepReport: Obj = { index, name: s.name, command: s.command, roles: s.roles };
			current = stepReport;
			let stable = 0, lastTick: number | undefined, rounds = 0;
			let firstDifference: unknown;
			for (;;) {
				remaining(until, signal);
				stepReport.rounds = ++rounds;
				// Wait for every in-flight peer even when one fails. Never retry a partially sent input.
				const responses = await Promise.allSettled(s.roles.map(r =>
					peers.get(r)!.call(s.command, s.perRole?.[r] ?? s.params ?? {}, until)));
				const results = new Map<string, unknown>();
				const failed: Obj[] = [];
				responses.forEach((v, i) => {
					if (v.status === "fulfilled") results.set(s.roles[i], v.value);
					else failed.push({ role: s.roles[i], ...asFailure(v.reason) });
				});
				if (failed.length || signal?.aborted) {
					stepReport.answered = [...results.keys()];
					stepReport.failed = failed.map(f => ({ role: f.role, code: f.code,
						transmitted: isObject(f.detail) ? f.detail.transmitted : undefined }));
					if (signal?.aborted)
						throw new ScenarioError("CANCELED", "Run canceled. Check answered and failed roles before retrying an input.", failed);
					throw new ScenarioError(String(failed[0].code), String(failed[0].error), failed);
				}
				const { problems, observations, tick } = checkRound(s, results);
				stepReport.observations = compact(observations, 4096);
				if (problems.length) {
					firstDifference ??= compact(problems);
					stepReport.firstDifference = firstDifference;
					stepReport.difference = compact(problems);
					stable = 0;
					lastTick = undefined;
				} else {
					delete stepReport.difference;
					if (tick === undefined || lastTick === undefined || tick > lastTick) stable++;
					else if (tick < lastTick) stable = 1;
					lastTick = tick;
				}
				stepReport.stableSamples = stable;
				if (stable >= (s.stableSamples ?? 1)) {
					if (s.track) {
						scenario.steps[index].recorded = Object.fromEntries(s.roles.map(r => [r, {
							...s.recorded?.[r], ...Object.fromEntries(s.track!.map(f => [f, observations[r][f]])),
						}]));
						if (Buffer.byteLength(JSON.stringify(scenario)) > 65536)
							throw new ScenarioError("REPLAY_TOO_LARGE", "Tracked state exceeds 64 KiB. Select smaller fields.");
					}
					break;
				}
				const timeLeft = until - Date.now();
				if (s.waitMs && timeLeft > 60) {
					await pause(Math.min(100, Math.floor(timeLeft / 2)), signal);
					// When a timer wakes late, keep the last completed observation
					// for a step deadline. Cancellation and the run deadline still win.
					remaining(deadline, signal);
					if (Date.now() < until) continue;
				}
				if (problems.length) stepReport.assertionDigest = assertionDigest(problems);
				if (s.command === "player_inspect") {
					// Preserve the actual failing frame. An optional follow-up inspection can observe a later one.
					stepReport.snapshots = Object.fromEntries([...results].map(([r, value]) => [r, compact(value, 8192)]));
				}
				if (investigation && problems.length) {
					const problem = problems[0];
					const field = problem.path ?? (isObject(problem.expected) ? problem.expected.path : undefined);
					if (typeof field === "string") {
						const actual = at(results.get("player"), field);
						stepReport.symptom = { field, missing: problem.missing === true, recorded: problem.recorded === true,
							digest: createHash("sha256").update(JSON.stringify(actual) ?? "undefined").digest("hex") };
					}
				}
				throw new ScenarioError("SCENARIO_DIVERGED", "Expected observations did not converge at " + s.name + ".");
			}
			if (s.settleMs) await pause(Math.min(s.settleMs, remaining(deadline, signal)), signal);
			if (s.capture) {
				const shots = await Promise.all(s.roles.map(r =>
					peers.get(r)!.capture(dir!, "step-" + index + "-" + r, deadline).catch(asFailure)));
				stepReport.captures = Object.fromEntries(s.roles.map((r, i) => [r, shots[i]]));
				if (shots.some(v => "error" in v)) throw new ScenarioError("CAPTURE_MISSING", "A requested checkpoint failed.");
			}
			remaining(deadline, signal);
			stepReport.elapsedMs = Date.now() - started;
			steps.push(stepReport);
			current = undefined;
		}
		if (scenario.steps.some(s => s.track)) report.recordedPath = await writeReplay(dir, "recorded", scenario);
		return { success: true, ...report };
	} catch (e) {
		if (dir && current && !signal?.aborted) {
			const end = Date.now() + 5000;
			report.evidence = Object.fromEntries(await Promise.all([...peers].map(async ([r, peer]) => {
				const inspect = peer.commands.get("player_inspect");
				const [capture, logs, input, inspection] = await Promise.all([
					peer.capture(dir!, "failure-" + r, end).catch(asFailure),
					investigation && afterSeq === undefined ? { unavailable: true } :
						peer.call("player_logs", { count: 15, ...(afterSeq !== undefined && { afterSeq }) }, end).catch(asFailure),
					peer.commands.has("player_input") ? peer.call("player_input", { action: "status" }, end).catch(asFailure) : undefined,
					!inspectOnFailure ? undefined : inspect?.builtin && inspect.readOnly
						? peer.call("player_inspect", { ...inspectOnFailure, limit: 4 }, end).catch(asFailure)
						: { unavailable: true, reason: "Rebuild with player_inspect support." },
				]);
				return [r, { capture, logs: scenarioLogs(logs), input: compact(input),
					...(inspection !== undefined && { inspection: compact(inspection, 16384) }) }];
			})));
		}
		return { ...asFailure(e), ...report, ...(current && { firstFailure: current }) };
	}
}
