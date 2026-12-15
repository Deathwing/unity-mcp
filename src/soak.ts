import { randomUUID } from "node:crypto";
import { writeFile } from "node:fs/promises";
import * as path from "node:path";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { newestPerPort } from "./player-bridge.js";
import { artifactsDirectory } from "./player-journey-visual.js";
import { asFailure, compact, connectPlayer, isObject, playerDeps, playerIdentity, remaining, runOptions, runScenario, ScenarioError, toolSchema, type Obj, type Scenario } from "./player-scenario.js";
import { labError, runPlaytestLab } from "./playtest-lab.js";
import { identifier, launchPlayer, readyPlayer, resolveLabBuild } from "./playtest-lab-player.js";
import { createWorkflowContext } from "./workflow-context.js";

const suite = z.enum(["multiplayer", "controller", "inputTiming", "reducedMotion"]);
const role = identifier.refine(r => !Object.hasOwn(Object.prototype, r));
const schema = z.strictObject({
	adapter: z.string().regex(/^[a-z][a-z0-9_]{0,31}$/).refine(a => a !== "player"),
	suites: z.array(suite).min(1).max(4), cycles: z.int().min(1).max(30).default(3),
	players: z.record(role, z.strictObject(playerIdentity)).optional(), discoveryDirectories: runOptions.discoveryDirectories,
	build: identifier.optional(), roles: z.array(role).min(1).max(8).optional(),
	inputWindowsMs: z.array(z.int().min(16).max(3000)).min(1).max(4).default([100, 250]),
	timeoutMs: z.int().min(1000).max(3600000).default(120000),
});
type Input = z.infer<typeof schema>;
export const SOAK_TOOL: Tool = {
	name: "unity_soak",
	description: "Exercise repeated multiplayer disconnect/recovery and accessibility profiles on an explicit player group or a trusted Playtest Lab build. Check adapter observations at barriers and retain duration, diagnostics and cleanup evidence.",
	inputSchema: toolSchema(schema),
};
const dependencies = { player: playerDeps, scenario: runScenario, lab: runPlaytestLab };

function plan(input: Input, roles: string[], runId: string): Scenario {
	const steps: Scenario["steps"] = [];
	const control = input.adapter + "_soak_control", state = input.adapter + "_soak_state";
	const act = (operation: string, extra: Obj = {}, selected?: string[]) => steps.push({
		name: operation, command: control, roles: selected, params: { operation, runId, ...extra },
		expect: [{ path: "accepted", equals: true }],
	});
	const check = (name: string, expect: NonNullable<Scenario["steps"][number]["expect"]>, selected?: string[], agree?: string[]) =>
		steps.push({ name, command: state, roles: selected, params: { runId }, expect, agree, waitMs: 2000, track: expect.map(a => a.path) });
	if (input.suites.includes("multiplayer")) {
		act("join");
		const joined = [{ path: "connected", equals: true }, { path: "memberCount", equals: roles.length }, { path: "runId", equals: runId },
			{ path: "sharedRevision", min: 0 }];
		check("group joined and synchronized", joined, undefined, ["sharedRevision"]);
		const client = [roles[roles.length - 1]];
		act("disconnect", {}, client);
		check("client disconnected", [{ path: "connected", equals: false }], client);
		check("remaining peers observed departure", [{ path: "memberCount", equals: roles.length - 1 }], roles.slice(0, -1));
		act("reconnect", {}, client);
		check("group recovered and synchronized", joined, undefined, ["sharedRevision"]);
	}
	if (input.suites.includes("controller")) {
		act("controller");
		check("controller-only navigation", [{ path: "controllerOnly", equals: true }, { path: "focusAdvanced", equals: true }, { path: "activated", equals: true }]);
	}
	if (input.suites.includes("inputTiming")) {
		for (const windowMs of input.inputWindowsMs) {
			act("inputTiming", { windowMs });
			check("input acknowledged within " + windowMs + " ms", [{ path: "windowMs", equals: windowMs }, { path: "inputAccepted", equals: true },
				{ path: "inputLatencyMs", min: 0, max: windowMs }]);
		}
	}
	if (input.suites.includes("reducedMotion")) {
		act("reducedMotion");
		check("reduced motion preference applied", [{ path: "reducedMotion", equals: true }, { path: "cameraShake", equals: false }, { path: "transitionMotion", equals: false }]);
	}
	act("restore");
	check("original settings restored", [{ path: "restored", equals: true }]);
	return { name: "soak-" + runId, steps };
}

type Peer = Awaited<ReturnType<typeof connectPlayer>>;
function trust(peer: Peer, adapter: string) {
	const observe = peer.commands.get(adapter + "_soak_state"), control = peer.commands.get(adapter + "_soak_control");
	if (observe?.builtin !== false || observe.readOnly !== true || control?.builtin !== false || control.readOnly !== false)
		throw new ScenarioError("ADAPTER_UNAVAILABLE", "Every player must advertise the custom read-only soak state and writable control pair.");
}

type Binding = { pid: number; processStartedAt: string };
async function pinGroup(identities: Binding[], directories: string[] | undefined, project: string, deadline: number,
	signal: AbortSignal | undefined, adapter: string, deps: typeof playerDeps) {
	if (new Set(identities.map(p => p.pid)).size !== identities.length) throw new Error("Each role must select a distinct player process.");
	const scan = () => newestPerPort(deps.scan(directories)).current;
	const records = scan();
	const anchors = identities.map(p => {
		const matches = records.filter(r => r.pid === p.pid && r.processStartedAt === p.processStartedAt);
		if (matches.length !== 1 || !matches[0].token) throw new ScenarioError("PLAYER_IDENTITY_MISMATCH", "Expected one authenticated process for each role.");
		return matches[0];
	});
	const pinned = { ...deps, scan: () => scan().filter(p => anchors.some(a => a.pid === p.pid && a.processStartedAt === p.processStartedAt && a.port === p.port && a.token === p.token)) };
	const peers = await Promise.all(identities.map(p => connectPlayer(p, directories, project, deadline, signal, pinned)));
	for (const p of peers) trust(p, adapter);
	return pinned;
}

export async function runSoak(args: Obj, project: string, signal?: AbortSignal, context = createWorkflowContext(), deps = dependencies): Promise<Obj> {
	let running = signal;
	try {
		const input = schema.parse(args);
		if (Boolean(input.build) === Boolean(input.players) || (input.build && input.discoveryDirectories) || (input.players && input.roles))
			throw new Error("Provide either an explicit player group or a configured build with optional roles.");
		const roles = input.players ? Object.keys(input.players) : input.roles ?? ["player"];
		if (roles.length < 1 || roles.length > 8 || new Set(roles).size !== roles.length || (roles.length === 1 && roles[0] !== "player") ||
			new Set(input.suites).size !== input.suites.length || new Set(input.inputWindowsMs).size !== input.inputWindowsMs.length ||
			(input.suites.includes("multiplayer") && roles.length < 2)) throw new Error("Use distinct suites, windows and roles. Multiplayer needs at least two roles; solo uses player.");
		const multi = roles.length > 1, start = Date.now(), deadline = start + input.timeoutMs;
		context.assertAllowed("unity_player_command");
		context.assertAllowed(multi ? "unity_multiplayer_scenario" : "unity_gameplay_scenario");
		if (input.build) context.assertAllowed("unity_playtest_lab");
		const timer = AbortSignal.timeout(input.timeoutMs);
		running = signal ? AbortSignal.any([signal, timer]) : timer;
		running.throwIfAborted();
		const allowedActions = [input.adapter + "_soak_control"];
		const pinned = input.players ? await pinGroup(Object.values(input.players), input.discoveryDirectories, project, deadline, running, input.adapter, deps.player) : deps.player;
		const labScenario: typeof runScenario = async (args, root, multi, childSignal) => {
			const identities = multi ? Object.values(args.players as Record<string, Binding>) : [{ pid: args.pid as number, processStartedAt: args.processStartedAt as string }];
			const launched = await pinGroup(identities, args.discoveryDirectories as string[], root, deadline, childSignal, input.adapter, deps.player);
			return deps.scenario(args, root, multi, childSignal, launched);
		};
		const dir = await artifactsDirectory(project);
		const reportPath = path.join(dir, "soak.json");
		const trials: Obj[] = [];
		let interruption: Obj | undefined;
		for (let cycle = 0; cycle < input.cycles; cycle++) {
			const started = Date.now(), runId = randomUUID();
			const scenario = plan(input, roles, runId);
			const one: Obj = { cycle: cycle + 1, runId };
			let attachedStarted = false;
			try {
				const timeoutMs = remaining(deadline, running);
				if (timeoutMs < 100) throw new ScenarioError("TIMEOUT", "Cycle budget exhausted.");
				let answer: Obj;
				if (input.build) {
					const file = path.join(dir, "plan-" + cycle + ".json");
					await writeFile(file, JSON.stringify(scenario), { flag: "wx", mode: 0o600 });
					answer = await deps.lab({ build: input.build, roles, seed: cycle + 1, trials: 1, allowedActions, scenarioPath: path.relative(project, file).split(path.sep).join("/"), timeoutMs }, project, running, context,
						{ build: resolveLabBuild, launch: launchPlayer, ready: readyPlayer, scenario: labScenario });
					one.evidencePath = answer.evidencePath;
					one.verdict = answer.verdict;
				} else {
					attachedStarted = true;
					answer = await deps.scenario({ ...(multi ? { players: input.players } : input.players!.player), discoveryDirectories: input.discoveryDirectories,
						scenario, allowedActions, timeoutMs: Math.min(timeoutMs, 900000) }, project, multi, running, pinned);
					one.scenarioPath = answer.replayPath;
					one.recordedPath = answer.recordedPath;
					if (Array.isArray(answer.steps)) one.measurements = answer.steps.filter(isObject).map(s =>
						({ name: s.name, elapsedMs: s.elapsedMs, rounds: s.rounds, observations: compact(s.observations, 4096) }));
				}
				one.success = answer.success === true && (!input.build || answer.verdict === "pass");
				if (!one.success) {
					one.failure = { code: answer.code, error: answer.error, firstFailure: compact(answer.firstFailure, 4096), evidence: compact(answer.evidence, 8192) };
					interruption = { code: answer.code ?? "SOAK_CHECK_FAILED" };
				}
			} catch (e) { one.success = false; interruption = labError(e, running); one.failure = interruption; }
			finally {
				if (attachedStarted && !one.success) {
					const cleanupDeadline = Date.now() + 3000;
					// Cancellation stops the experiment. Use a separate bounded signal to restore each exact process.
					const cleanupSignal = AbortSignal.timeout(3000);
					const cleanup = await Promise.all(roles.map(async role => {
						try {
							const peer = await connectPlayer(input.players![role], input.discoveryDirectories, project, cleanupDeadline, cleanupSignal, pinned);
							trust(peer, input.adapter);
							const result = await peer.call(input.adapter + "_soak_control", { operation: "restore", runId }, cleanupDeadline);
							if (!isObject(result) || result.accepted !== true) throw new Error("Restore rejected.");
							const observed = await peer.call(input.adapter + "_soak_state", { runId }, cleanupDeadline);
							if (!isObject(observed) || observed.restored !== true) throw new Error("Restoration unconfirmed.");
							return { role, restored: true };
						} catch (e) { return { role, restored: false, error: (e as Error).message.slice(0, 256) }; }
					}));
					one.cleanup = cleanup;
					if (cleanup.some(c => !c.restored)) interruption = { code: "CLEANUP_INCOMPLETE", cause: interruption?.code };
				}
				one.elapsedMs = Date.now() - started;
				trials.push(one);
			}
			if (interruption) break;
		}
		const elapsedMs = Date.now() - start;
		const passed = trials.filter(t => t.success === true).length;
		const summary = { success: !interruption && passed === input.cycles, ...interruption, suites: input.suites, roles, requestedCycles: input.cycles,
			passed, elapsedMs, reportPath };
		await writeFile(reportPath, JSON.stringify({ ...summary, trials }), { flag: "wx", mode: 0o600 });
		return { ...summary, lastCycle: trials.at(-1) };
	} catch (e) { return running?.aborted ? labError(e, running) : { ...asFailure(e), ...((e as {code?: string}).code && { code: (e as {code: string}).code }) }; }
}
