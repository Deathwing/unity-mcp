import { writeFile } from "node:fs/promises";
import { MISSION_AGENT_PROPERTIES, runMissionAgent } from "./mission-agent.js";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { isDeepStrictEqual } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { connectPlayer, playerDeps, runOptions } from "./player-scenario.js";
import { createWorkflowContext } from "./workflow-context.js";
import { artifactsDirectory } from "./player-journey-visual.js";

export type Args = Record<string, unknown>;
export const object = (v: unknown): v is Args => !!v && typeof v === "object" && !Array.isArray(v);
const id = (v: unknown): v is string => typeof v === "string" && /^[a-z][a-z0-9_]{0,31}$/.test(v);
export const bounded = (v: unknown, min: number, max: number): v is number => typeof v === "number" && Number.isInteger(v) && v >= min && v <= max;
export const liveProperties = {
	pid: { type: "integer", minimum: 1 }, processStartedAt: { type: "string" },
	discoveryDirectories: { type: "array", items: { type: "string" }, minItems: 1, maxItems: 8 },
	adapter: { type: "string", description: "Trusted game command prefix, defaults to isle." },
	targets: { type: "array", description: "Ordered collectible identifiers, default amber, jade, frost.", items: { type: "string" }, minItems: 1, maxItems: 8 },
	waypoints: { type: "array", items: { type: "string" }, maxItems: 4, description: "Optional alternate destinations. Each is explored at most once after a blocked or stuck move." },
	exit: { type: "string", description: "Exit target after collecting, defaults to portal." },
	timeoutMs: { type: "integer", minimum: 100, maximum: 120000 },
};
export const PLAY_AGENT_TOOL: Tool = {
	name: "unity_play_agent",
	description: "Drive a development player to collect targets or plan from live mission rules. For mode mission supply adapter and allowedActions. Save observed steps and stop at divergence.",
	inputSchema: { type: "object", additionalProperties: false, required: ["pid", "processStartedAt"], properties: {
		...MISSION_AGENT_PROPERTIES, ...liveProperties,
		mode: { type: "string", enum: ["collect", "mission"], default: "collect", description: "Use mission to select approved actions toward a goal using the live rules." },
		maxMoves: { type: "integer", minimum: 1, maximum: 16, default: 12 },
	} },
};

export function objective(args: Args) {
	const { adapter = "isle", targets = ["amber", "jade", "frost"], exit = "portal" } = args;
	if (!id(adapter) || adapter === "player" || !id(exit) || !Array.isArray(targets) || !bounded(targets.length, 1, 8) ||
		!targets.every(id) || new Set(targets).size !== targets.length || targets.includes(exit)) throw new Error("Provide a trusted adapter, distinct collectible targets and a separate exit.");
	const waypoints = args.waypoints ?? [];
	if (!Array.isArray(waypoints) || waypoints.length > 4 || !waypoints.every(id) ||
		new Set([...targets, exit, ...waypoints]).size !== targets.length + 1 + waypoints.length) throw new Error("Provide up to four distinct alternate waypoint identifiers.");
	return { adapter, targets: targets as string[], exit, waypoints: waypoints as string[] };
}

export function state(raw: unknown) {
	if (!object(raw) || !Array.isArray(raw.collectedTargets) || raw.collectedTargets.length > 16 || !raw.collectedTargets.every(id) ||
		new Set(raw.collectedTargets).size !== raw.collectedTargets.length ||
		typeof raw.won !== "boolean" || typeof raw.blocked !== "boolean" || typeof raw.moving !== "boolean" ||
		(raw.bridgeBroken !== undefined && typeof raw.bridgeBroken !== "boolean")) throw new Error("Adapter returned an invalid gameplay observation.");
	const position = raw.position;
	if (position !== undefined && (!Array.isArray(position) || position.length !== 3 || !position.every(Number.isFinite)))
		throw new Error("Adapter position must be three finite coordinates.");
	return { ...(Array.isArray(position) && { position: [...position] as number[] }), collectedTargets: (raw.collectedTargets as string[]).slice().sort(), won: raw.won, moving: raw.moving, blocked: raw.blocked,
		...(typeof raw.bridgeBroken === "boolean" && { bridgeBroken: raw.bridgeBroken }) };
}
export type State = ReturnType<typeof state>;
export function equivalent(a: State, b: State) {
	const { position: left, ...fields } = a;
	const { position: right, ...other } = b;
	if (!isDeepStrictEqual(fields, other)) return false;
	if (!left || !right) return left === right;
	return Math.hypot(...left.map((n, i) => n - right[i])) <= 0.25;
}
export type Frame = { target: string | null; state: State; elapsedMs: number };
export const defaults = { ...playerDeps, delay };
export type Sample = { elapsedMs: number; frame: number; moving: boolean; blocked: boolean; won: boolean; position?: number[] };
export async function connect(args: Args, project: string, signal?: AbortSignal, deps = defaults) {
	const spec = objective(args);
	const { pid, processStartedAt, timeoutMs = 30000 } = args;
	if (!bounded(pid, 1, 2147483647) || typeof processStartedAt !== "string" || !processStartedAt || !bounded(timeoutMs, 100, 120000))
		throw new Error("Supply pid, processStartedAt and a timeout of 100–120000 ms.");
	const directories = runOptions.discoveryDirectories.parse(args.discoveryDirectories);
	const start = Date.now(), deadline = start + timeoutMs;
	const peer = await connectPlayer({ pid, processStartedAt }, directories, project, deadline, signal, deps);
	const observation = peer.commands.get(spec.adapter + "_state"), movement = peer.commands.get(spec.adapter + "_move");
	if (observation?.builtin !== false || observation.readOnly !== true || movement?.builtin !== false || movement.readOnly !== false)
		throw new Error("Expected an advertised read-only custom state command and a custom movement action.");
	const call = async (suffix: "state" | "move", params: Args) => {
		const reply = await peer.call(spec.adapter + "_" + suffix, params, deadline);
		if (!object(reply) || reply.success === false || reply.error) throw new Error("Gameplay adapter rejected " + suffix + ".");
		return reply;
	};
	const samples: Sample[] = [];
	let droppedSamples = 0, frame = 0;
	const sample = async () => {
		const seen = state(await call("state", {}));
		samples.push({ elapsedMs: Date.now() - start, frame, moving: seen.moving, blocked: seen.blocked, won: seen.won, position: seen.position });
		if (samples.length > 48) { samples.shift(); droppedSamples++; }
		return seen;
	};
	const observe = async () => {
		let seen = await sample();
		while (seen.moving && !seen.blocked && !seen.won) {
			await deps.delay(Math.max(0, Math.min(100, deadline - Date.now())), undefined, { signal });
			seen = await sample();
		}
		return seen;
	};
	return { spec, start, observe, history: () => ({ samples, droppedSamples }), move: async (target: string) => {
		if (!spec.targets.includes(target) && target !== spec.exit && !spec.waypoints.includes(target)) throw new Error("Target is outside the trusted objective.");
		frame++;
		await call("move", { target });
		return observe();
	} };
}

export async function runPlayAgent(args: Args, project: string, signal?: AbortSignal, deps = defaults, context = createWorkflowContext()): Promise<Args> {
	if (args.mode === "mission") {
		if (["targets", "waypoints", "exit", "maxMoves"].some(k => args[k] !== undefined))
			return { success: false, error: "Collection options are not valid in mission mode." };
		return runMissionAgent(args, project, signal, deps, context);
	}
	if ((args.mode !== undefined && args.mode !== "collect") ||
		["allowedActions", "goal", "policy", "seed", "maxSteps", "restart"].some(k => args[k] !== undefined))
		return { success: false, error: "Set mode to mission to use mission actions or policies." };
	const frames: Frame[] = [];
	try {
		context.assertAllowed("unity_player_command");
		const maxMoves = args.maxMoves ?? 12;
		if (!bounded(maxMoves, 1, 16)) throw new Error("maxMoves must be 1–16.");
		const live = await connect(args, project, signal, deps);
		const path = join(await artifactsDirectory(project), "gameplay.json");
		let outcome = "move_budget";
		let error: string | undefined;
		let pendingTarget: string | undefined;
		try {
			let seen = await live.observe();
			frames.push({ target: null, state: seen, elapsedMs: Date.now() - live.start });
			let waypoint = 0, stalled = false;
			while (!seen.won && frames.length <= maxMoves) {
				const reroute = seen.blocked || stalled;
				if (reroute && waypoint >= live.spec.waypoints.length) { outcome = seen.blocked ? "blocked" : "stuck"; break; }
				const target = reroute ? live.spec.waypoints[waypoint++] : live.spec.targets.find(t => !seen.collectedTargets.includes(t)) ?? live.spec.exit;
				pendingTarget = target;
				const next = await live.move(target);
				frames.push({ target, state: next, elapsedMs: Date.now() - live.start });
				pendingTarget = undefined;
				stalled = equivalent(next, seen);
				seen = next;
			}
			if (seen.won) outcome = "won";
			else if (seen.blocked) outcome = "blocked";
		} catch (e) { outcome = signal?.aborted ? "canceled" : "interrupted"; error = String((e as Error).message).slice(0, 512); }
		await writeFile(path, JSON.stringify({ format: "unity-gameplay-v1", ...live.spec, outcome, frames, ...live.history(), pendingTarget, error }), { flag: "wx", mode: 0o600 });
		return { success: outcome === "won", outcome, frames: frames.length, replayPath: path, lastObservation: frames.at(-1)?.state, pendingTarget, error };
	} catch (e) { return { success: false, code: (e as {code?: string}).code, error: (e as Error).message }; }
}
