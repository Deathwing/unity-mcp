import { flightOrigin, readCheckpoint } from "./flight-disk.js";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import {
	asFailure, connectPlayer, isObject, playerDeps, playerIdentity, runOptions,
	scenarioSchema, ScenarioError, toolSchema, type Obj, type PlayerDeps,
} from "./player-scenario.js";
import { artifactsDirectory } from "./player-journey-visual.js";
import { compareFlight, comparison } from "./flight-divergence.js";

const startOptions = z.strictObject({
	persist: z.boolean().optional().describe("Keep a rotating checkpoint in local desktop temp for offline recovery."),
	preSeconds: z.int().min(1).max(120).optional(), postSeconds: z.int().min(0).max(30).optional(),
	sampleMs: z.int().min(16).max(5000).optional(), screenshotMs: z.union([z.literal(0), z.int().min(500).max(60000)]).optional(),
	spikeMs: z.int().min(1).max(10000).optional(), triggerOnSpike: z.boolean().optional(), triggerOnError: z.boolean().optional(),
	target: z.string().startsWith("/").max(384).optional(), telemetry: z.union([z.string().min(1), z.strictObject({
		command: z.string().min(1), params: z.record(z.string(), z.unknown()).optional(),
	})]).optional(),
});
const argsSchema = z.strictObject({
	action: z.enum(["start","marker","trigger","status","read","stop","export","clear"]),
	...playerIdentity, ...runOptions, session: z.string().min(1).max(128).optional(),
	options: startOptions.optional(), label: z.string().trim().min(1).max(256).optional(),
	afterSeq: z.int().nonnegative().optional(), limit: z.int().min(1).max(256).optional(),
});

export const FLIGHT_TOOL: Tool = {
	name: "unity_flight_recorder",
	description: "Record and export player incident timelines and input replays. Compare frozen timelines by simulation tick to identify divergent fields. Use persist on start and recover after player exit. Requires pid/processStartedAt except compare.",
	inputSchema: toolSchema(argsSchema.partial({pid:true,processStartedAt:true}).extend({
		action:z.enum(["start","marker","trigger","status","read","stop","export","clear","compare","recover"]),
		...comparison.omit({action:true,timeoutMs:true}).partial().shape,
	})),
};

const command = "player_flight_recorder";
const replayCommands = new Set(["player_input","player_ui_key","player_ui_click","player_ui_pointer","player_ui_scroll","player_ugui_click"]);
const failedOutcomes = new Set(["not_delivered","interrupted","overridden"]);
const failedInput = (data: Obj) => !!data.error || !!data.code || failedOutcomes.has(String(data.outcome));
type Row = { seq: number; frame: number; ms: number; kind: string; data: unknown };
function isRow(row: unknown): row is Row {
	return isObject(row) && Number.isSafeInteger(row.seq) && Number.isSafeInteger(row.frame) &&
		Number.isSafeInteger(row.ms) && typeof row.kind === "string" && Object.hasOwn(row,"data");
}
export function reviewFlight(rows: Row[]) {
	const counts: Record<string,number> = Object.create(null);
	const problems: { seq: number; frame: number; kind: string }[] = [];
	const steps = [];
	const omittedInputs: number[] = [];
	const ends = new Map<number,Row>();
	for (const r of rows) {
		counts[r.kind] = (counts[r.kind] ?? 0) + 1;
		const d = isObject(r.data) ? r.data : {};
		if (r.kind === "inputResult" && typeof d.inputSeq === "number") ends.set(d.inputSeq,r);
		if (r.kind === "gap" || r.kind === "trigger" || r.kind === "spike" ||
			r.kind === "log" && ["Error","Assert","Exception"].includes(String(d.type)) ||
			r.kind === "inputResult" && failedInput(d) ||
			r.kind === "sample" && (d.targetMissing || isObject(d.probe) && (d.probe.telemetryError || d.probe.telemetryTruncated)))
			problems.push({ seq: r.seq, frame: r.frame, kind: r.kind });
	}
	let endMs = 0;
	for (const r of rows) {
		if (r.kind !== "input") continue;
		const d = isObject(r.data) ? r.data : {};
		const end = ends.get(r.seq);
		if (!end || !isObject(end.data) || failedInput(end.data) || !replayCommands.has(String(d.command)) ||
			!isObject(d.params) || r.ms < endMs || steps.length === 64) { omittedInputs.push(r.seq); continue; }
		if (steps.length) steps[steps.length-1].settleMs = Math.min(5000,r.ms-endMs);
		steps.push({ name: "Input at frame " + r.frame, command: String(d.command), params: d.params, settleMs: 0 });
		endMs = end.ms;
	}
	const scenario = steps.length ? scenarioSchema.parse({name:"Flight recorder input replay",steps}) : null;
	return { counts, problems, omittedInputs, scenario };
}

export async function runFlight(args: Obj, project: string, signal?: AbortSignal, deps: PlayerDeps = playerDeps): Promise<Obj> {
	try {
		if (args.action === "compare") return await compareFlight(args,project,signal);
		if (args.action === "recover") {
			const { player, status, events } = await readCheckpoint(args, project, signal);
			const rows: Row[] = [];
			for (const row of events) {
				if (!isRow(row) || row.seq !== Number(status.firstSeq) + rows.length) throw new Error("Corrupt checkpoint sequence.");
				rows.push(row);
			}
			return await saveFlight(rows, status, player, project);
		}
		const spec = argsSchema.parse(args);
		if ((spec.action === "start") === !!spec.session) throw new Error("Provide session for every action after start.");
		if (spec.options && spec.action !== "start") throw new Error("options applies to start.");
		if ((spec.action === "marker" || spec.action === "trigger") !== !!spec.label) throw new Error("marker and trigger require label.");
		if ((spec.afterSeq !== undefined || spec.limit !== undefined) && spec.action !== "read") throw new Error("Pagination applies to read.");
		const deadline = Date.now() + (spec.timeoutMs ?? 30000);
		const peer = await connectPlayer(spec, spec.discoveryDirectories, project, deadline, signal, deps);
		if (peer.commands.get(command)?.builtin !== true) throw new ScenarioError("PLAYER_FEATURE_MISSING","Rebuild this development player with the flight recorder package.");
		const call = async (action: string, params: Obj = {}) => {
			const result = await peer.call(command, { action, ...(spec.session && {session:spec.session}), ...params }, deadline);
			if (!isObject(result)) throw new ScenarioError("INVALID_PLAYER_REPLY","Expected a recorder response.");
			if (result.code || result.error) throw new ScenarioError(String(result.code ?? "RECORDER_FAILED"),String(result.error ?? result.code));
			if (action !== "start" && action !== "clear" && result.session !== spec.session)
				throw new ScenarioError("RECORDER_SESSION_MISMATCH","Player returned a different recording.");
			return result;
		};
		if (spec.action !== "export") {
			const result = await call(spec.action, { ...spec.options,
				...(spec.options?.persist && {origin:await flightOrigin(project)}), ...(spec.label && {label:spec.label}),
				...(spec.afterSeq !== undefined && {afterSeq:spec.afterSeq}), ...(spec.limit && {limit:spec.limit}) });
			if (spec.options?.persist && !isObject(result.checkpoint))
				return {success:true, ...result, persisted:false, warning:"This player did not confirm disk recording. Rebuild it to enable recovery."};
			return {success:true, ...result};
		}
		const status = await call("status");
		if (status.state !== "frozen") throw new ScenarioError("RECORDER_ACTIVE","Stop the recorder or wait for the post-trigger window.");
		if (!Number.isSafeInteger(status.count) || Number(status.count) < 0 || Number(status.count) > 4096 ||
			!Number.isSafeInteger(status.firstSeq) || !Number.isSafeInteger(status.lastSeq) ||
			Number(status.lastSeq)-Number(status.firstSeq)+1 !== status.count)
			throw new ScenarioError("INVALID_PLAYER_REPLY","Invalid recording bounds.");
		const rows: Row[] = [];
		let cursor = Number(status.firstSeq)-1;
		let bytes = 0;
		while (rows.length < Number(status.count)) {
			const page = await call("read",{afterSeq:cursor,limit:128});
			if (page.state !== "frozen" || !Array.isArray(page.events) || !page.events.length || page.events.length > 128 ||
				page.firstSeq !== status.firstSeq || page.lastSeq !== status.lastSeq) throw new Error("Missing or changed timeline page.");
			for (const row of page.events) {
				if (!isRow(row) || row.seq !== ++cursor || cursor > Number(status.lastSeq)) throw new Error("Timeline sequence gap.");
				bytes += Buffer.byteLength(JSON.stringify(row));
				if (bytes > 9*1024*1024) throw new Error("Recording exceeds the export limit.");
				rows.push(row);
			}
		}
		return await saveFlight(rows, status, peer.identity, project);
	} catch (error) { return asFailure(error); }
}

async function saveFlight(rows: Row[], status: Obj, player: Obj, project: string): Promise<Obj> {
	const review = reviewFlight(rows);
	const dir = await artifactsDirectory(project);
	const write = (name: string, data: string | Buffer) => fs.writeFile(path.join(dir,name),data,{flag:"wx",mode:0o600});
	for (const row of rows) {
		if (row.kind !== "screenshot" || !isObject(row.data)) continue;
		const {png, ...metadata} = row.data;
		if (typeof png !== "string" || png.length > 160000 || !png.startsWith("iVBORw0KGgo")) throw new Error("Invalid screenshot.");
		const filename = "frame-" + row.frame + "-" + row.seq + ".png";
		await write(filename,Buffer.from(png,"base64"));
		row.data = {...metadata, path:filename};
	}
	const warnings: string[] = status.recovered ? ["Recovered the last saved window. Events after this checkpoint may be missing."] : [];
	if (Number(status.evicted) > 0) warnings.push("Capacity evictions occurred. Earlier evidence may be incomplete.");
	if (review.omittedInputs.length) warnings.push("Some inputs overlap, failed, lack a result or exceed the replay limit.");
	const replayPath = review.scenario && Buffer.byteLength(JSON.stringify(review.scenario)) <= 65536 ? path.join(dir,"replay.json") : null;
	if (replayPath) await write("replay.json",JSON.stringify(review.scenario));
	else if (review.scenario) warnings.push("The generated replay exceeds the scenario file size limit.");
	const timelinePath = path.join(dir,"timeline.json");
	await write("timeline.json",JSON.stringify({version:1, player, status, events:rows, warnings}));
	return {success:true, ...(status.recovered === true && {recovered:true,savedAt:status.savedAt,originalState:status.originalState,savedThrough:status.lastSeq}), timelinePath, replayPath, counts:review.counts, trigger:status.trigger,
		findings:review.problems.slice(0,32), totalFindings:review.problems.length, omittedInputs:review.omittedInputs, warnings};
}
