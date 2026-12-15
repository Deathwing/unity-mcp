import { isDeepStrictEqual } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { canonicalMemoryProject, readMemoryFile } from "./project-memory-index.js";
import * as path from "node:path";
import { createWorkflowContext } from "./workflow-context.js";
import { bounded, connect, defaults, equivalent, liveProperties, object, objective, state, type Args, type Frame } from "./play-agent.js";
import { diagnoseMissionTrace } from "./mission-trace.js";

export const REPLAY_TOOL: Tool = {
	name: "unity_replay",
	description: "Scrub or compare gameplay recordings, or diagnose a pair of mission traces offline. Guarded playback requires a pinned live player, matching objective and matching initial observation, and stops on divergence.",
	inputSchema: { type: "object", additionalProperties: false, required: ["action", "replayPath"], properties: {
		action: { type: "string", enum: ["scrub", "diff", "play", "diagnose"] }, replayPath: { type: "string" },
		sample: { type: "integer", minimum: 0, maximum: 47, description: "Scrub the rolling in-motion sample window." }, frame: { type: "integer", minimum: 0, maximum: 16 }, comparePath: { type: "string" }, ...liveProperties,
	} },
};

async function load(project: string, file: unknown) {
	const root = await canonicalMemoryProject(project);
	if (typeof file !== "string" || path.extname(file).toLowerCase() !== ".json") throw new Error("Supply a project gameplay JSON path.");
	const relative = path.relative(root, path.resolve(root, file)).split(path.sep).join("/");
	const raw: unknown = JSON.parse((await readMemoryFile(root, relative, 65536)).toString("utf8"));
	if (!object(raw) || raw.format !== "unity-gameplay-v1" || !Object.hasOwn(raw, "adapter") || !Object.hasOwn(raw, "targets") ||
		!Object.hasOwn(raw, "exit") || !Array.isArray(raw.frames) || raw.frames.length > 17 ||
		typeof raw.outcome !== "string" || !["won", "blocked", "stuck", "move_budget", "interrupted", "canceled"].includes(raw.outcome))
		throw new Error("Invalid gameplay recording.");
	const spec = objective(raw);
	let lastTime = 0;
	const frames: Frame[] = raw.frames.map((f: unknown, i: number) => {
		if (!object(f) || !bounded(f.elapsedMs, lastTime, Number.MAX_SAFE_INTEGER) ||
			(i === 0 ? f.target !== null : typeof f.target !== "string" || ![...spec.targets, spec.exit, ...spec.waypoints].includes(f.target)))
			throw new Error("Invalid recorded frame " + i + ".");
		lastTime = f.elapsedMs;
		return { elapsedMs: lastTime, target: f.target as string | null, state: state(f.state) };
	});
	const history = raw.samples ?? [];
	if (!Array.isArray(history) || history.length > 48 || !bounded(raw.droppedSamples ?? 0, 0, Number.MAX_SAFE_INTEGER)) throw new Error("Invalid sample window.");
	const samples = history.map((s: unknown) => {
		if (!object(s) || !bounded(s.elapsedMs, 0, Number.MAX_SAFE_INTEGER) || !bounded(s.frame, 0, 16)) throw new Error("Invalid playback sample.");
		const { moving, blocked, won, position } = state({ ...s, collectedTargets: [] });
		return { elapsedMs: s.elapsedMs, frame: s.frame, moving, blocked, won, position };
	});
	return { spec, frames, samples, droppedSamples: raw.droppedSamples ?? 0, outcome: raw.outcome, incomplete: raw.pendingTarget !== undefined || ["interrupted", "canceled"].includes(raw.outcome) };
}

export async function runReplay(args: Args, project: string, signal?: AbortSignal, deps = defaults, context = createWorkflowContext()): Promise<Args> {
	try {
		if (args.action === "diagnose") return await diagnoseMissionTrace(project, args.replayPath, args.comparePath, signal);
		if (args.action === "play") context.assertAllowed("unity_player_command");
		const trace = await load(project, args.replayPath);
		if (args.action === "scrub") {
			if (args.sample !== undefined) {
				if (args.frame !== undefined || !bounded(args.sample, 0, trace.samples.length - 1)) throw new Error("Choose one valid frame or sample index.");
				return { success: true, index: args.sample, sample: trace.samples[args.sample], samples: trace.samples.length, droppedSamples: trace.droppedSamples };
			}
			const index = args.frame ?? trace.frames.length - 1;
			if (!trace.frames.length && args.frame === undefined) return { success: true, outcome: trace.outcome, frames: 0, observation: null };
			if (!bounded(index, 0, trace.frames.length - 1)) throw new Error("Frame index outside this recording.");
			return { success: true, outcome: trace.outcome, frames: trace.frames.length, index, samples: trace.samples.length, droppedSamples: trace.droppedSamples, observation: trace.frames[index] };
		}
		if (args.action === "diff") {
			const other = await load(project, args.comparePath);
			const count = Math.max(trace.frames.length, other.frames.length);
			const differences = [];
			for (let i = 0; i < count; i++) {
				const left = trace.frames[i], right = other.frames[i];
				if (!left || !right || left.target !== right.target || !equivalent(left.state, right.state)) differences.push({ index: i, left: left ?? null, right: right ?? null });
			}
			const objectiveMatches = isDeepStrictEqual(trace.spec, other.spec);
			return { success: true, equal: objectiveMatches && differences.length === 0 && trace.outcome === other.outcome,
				objectiveMatches, outcomes: [trace.outcome, other.outcome], differences };
		}
		if (args.action !== "play") throw new Error("Use scrub, diff, play or diagnose.");
		if (trace.incomplete || !trace.frames.length) throw new Error("Cannot replay an incomplete recording.");
		if (!isDeepStrictEqual(trace.spec, objective(args))) throw new Error("Supply the trusted objective explicitly for a custom recording.");
		const live = await connect(args, project, signal, deps);
		for (const [index, frame] of trace.frames.entries()) {
			const seen = frame.target === null ? await live.observe() : await live.move(frame.target);
			if (!equivalent(seen, frame.state)) return { success: false, outcome: "diverged", index, expected: frame.state, observed: seen };
		}
		return { success: true, outcome: "matched", recordedOutcome: trace.outcome, frames: trace.frames.length };
	} catch (e) { return { success: false, code: (e as {code?: string}).code, error: (e as Error).message }; }
}
