import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { isDeepStrictEqual } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { prepareTemplate, type PreparedTemplate } from "./visual-template.js";
import { discoverPlayerPortFiles, newestPerPort, runPlayerCommand, type PlayerPortInfo } from "./player-bridge.js";
import { artifactsDirectory, loadBaseline, checkpointSchema, recordCheckpoint, validCheckpoint, type Baseline, type Checkpoint, type VisualRun } from "./player-journey-visual.js";

const readCommands = ["player_info", "player_ui_query", "player_input_actions", "player_logs", "player_inspect", "player_network_status"];
const commands = [...readCommands, "player_ui_click", "player_ui_key", "player_ui_pointer", "player_ui_scroll", "player_input"];
const maxBytes = 64 * 1024;
type Obj = Record<string, unknown>;
const record = (v: unknown): v is Obj => !!v && typeof v === "object" && !Array.isArray(v);
const named = (v: unknown): v is string => typeof v === "string" && !!v.trim() && v.length <= 160;
const integer = (v: unknown, min: number, max: number): v is number => typeof v === "number" && Number.isInteger(v) && v >= min && v <= max;
type Expect = { path: string; equals: unknown };
interface Step { name: string; command: string; params?: Obj; expect?: Expect[]; waitMs?: number; checkpoint?: Checkpoint }
interface Journey { name: string; steps: Step[] }

export const PLAYER_JOURNEY_TOOL: Tool = {
	name: "unity_player_journey",
	description: "Replay UI and image checks. Get pid and processStartedAt from unity_list_players. Supply journey or journeyPath. Steps run once. expect uses dot paths. waitMs polls reads only. Use checkpoint for PNG comparisons, element bounds, local OCR or template matching to find icons. Failures stop playback.",
	inputSchema: { type: "object", additionalProperties: false, required: ["pid", "processStartedAt"], properties: {
		pid: { type: "integer", minimum: 1 }, processStartedAt: { type: "string" },
		discoveryDirectories: { type: "array", minItems: 1, maxItems: 8, items: { type: "string" } },
		timeoutMs: { type: "integer", minimum: 100, maximum: 120000, default: 30000 },
		journeyPath: { type: "string", description: "Path to a UTF-8 JSON journey in the scoped project, up to 64 KiB." },
		savePath: { type: "string", description: "With an inline journey, create a new .json file in an existing directory of the scoped project before playback. Contains steps only, reusable with another player's identity." },
		journey: { type: "object", required: ["name", "steps"], additionalProperties: false, properties: {
			name: { type: "string" }, steps: { type: "array", minItems: 1, maxItems: 64, items: {
				type: "object", additionalProperties: false, required: ["name", "command"], properties: {
					name: { type: "string" }, command: { type: "string", enum: commands }, params: { type: "object" },
					expect: { type: "array", minItems: 1, maxItems: 16, items: { type: "object", required: ["path", "equals"], properties: { path: { type: "string" }, equals: {} } } },
					waitMs: { type: "integer", minimum: 1, maximum: 30000 },
					checkpoint: checkpointSchema,
				},
			} },
		} },
	} },
};

function validate(value: unknown): asserts value is Journey {
	if (!record(value) || !named(value.name) || !Array.isArray(value.steps) || !integer(value.steps.length, 1, 64) ||
		Object.keys(value).some(k => !["name", "steps"].includes(k)) || Buffer.byteLength(JSON.stringify(value)) > maxBytes)
		throw new Error("A journey needs a name and 1–64 steps, within 64 KiB.");
	const checkpointNames = new Set<string>();
	for (const [i, s] of value.steps.entries()) {
		const bad = (reason: string): never => { throw new Error("Step " + (i + 1) + ": " + reason); };
		if (!record(s) || !named(s.name) || typeof s.command !== "string" || !commands.includes(s.command) ||
			Object.keys(s).some(k => !["name", "command", "params", "expect", "waitMs", "checkpoint"].includes(k)) ||
			(s.params !== undefined && !record(s.params))) bad("expected a named player command and optional params object.");
		if (s.expect !== undefined && (!Array.isArray(s.expect) || !integer(s.expect.length, 1, 16) ||
			s.expect.some((e: unknown) => !record(e) || !named(e.path) || e.path.split(".").some(k => !k) || !Object.hasOwn(e, "equals") ||
				Object.keys(e).some(k => k !== "path" && k !== "equals")))) bad("expect must contain 1–16 {path, equals} assertions.");
		if (s.waitMs !== undefined && (!integer(s.waitMs, 1, 30000) || !readCommands.includes(s.command) || !s.expect))
			bad("waitMs requires assertions on a read-only command.");
		if (s.checkpoint !== undefined) {
			if (!validCheckpoint(s.checkpoint)) bad("Invalid checkpoint. Check name, baselinePath, tolerances, visibleElement, offscreen, template and ocr.");
			if (checkpointNames.has(s.checkpoint.name) || checkpointNames.size >= 16) bad("Use up to 16 distinct checkpoint names.");
			checkpointNames.add(s.checkpoint.name);
		}
	}
}

async function projectFile(project: string, file: unknown, create = false) {
	if (typeof file !== "string" || !file.trim()) throw new Error("Provide a JSON file path.");
	const root = await fs.realpath(project);
	const requested = path.resolve(root, file);
	const target = create ? path.join(await fs.realpath(path.dirname(requested)), path.basename(requested)) : await fs.realpath(requested);
	const rel = path.relative(root, target);
	if (rel === ".." || rel.startsWith(".." + path.sep) || path.isAbsolute(rel) || path.extname(target).toLowerCase() !== ".json")
		throw new Error("Journey files must be JSON files inside the scoped project.");
	return target;
}

async function saveJourney(project: string, file: unknown, journey: Journey) {
	const target = await projectFile(project, file, true);
	const temp = path.join(path.dirname(target), ".journey-" + randomUUID() + ".tmp");
	await fs.writeFile(temp, JSON.stringify(journey), { flag: "wx", mode: 0o600 });
	try { await fs.link(temp, target); }
	finally { await fs.unlink(temp); }
	return target;
}

export async function readReplayFile(project: string, file: unknown) {
	const target = await projectFile(project, file);
	const stat = await fs.stat(target);
	if (!stat.isFile() || stat.size > maxBytes) throw new Error("Replay must be a regular file up to 64 KiB.");
	const handle = await fs.open(target, "r");
	try {
		const bytes = Buffer.alloc(maxBytes + 1);
		const { bytesRead } = await handle.read(bytes);
		if (bytesRead > maxBytes) throw new Error("Journey exceeds 64 KiB.");
		return JSON.parse(bytes.toString("utf8", 0, bytesRead).replace(/^\uFEFF/, ""));
	} finally { await handle.close(); }
}

function mismatch(result: unknown, assertions: Expect[] = []) {
	for (const { path: field, equals } of assertions) {
		let observed = result;
		for (const key of field.split(".")) {
			if (!observed || typeof observed !== "object" || !Object.hasOwn(observed, key))
				return { path: field, expected: equals, observed: null, missing: true };
			observed = (observed as Obj)[key];
		}
		if (!isDeepStrictEqual(observed, equals)) return { path: field, expected: equals, observed: compact(observed) };
	}
}

function compact(value: unknown) {
	const json = JSON.stringify(value);
	return json && json.length > 4096 ? { truncated: true, preview: json.slice(0, 4096) } : value;
}

function failureUi(query: Obj, status: Obj, lastNavigation?: Obj) {
	const ui = record(query.result) ? query.result : {};
	const input = record(status.result) ? status.result : {};
	const paths = Array.isArray(ui.focusedElements) ? ui.focusedElements.slice(0, 16) : [];
	const hasControl = Object.hasOwn(input, "focusedControl");
	const focus = hasControl ? { source: "player_input status", control: input.focusedControl } :
		paths.length ? { source: "player_ui_query", controls: compact(paths) } :
		{ status: "unavailable", reason: "No focused UI Toolkit element was reported and this player did not report a focusedControl in input status." };
	const controls = Array.isArray(ui.elements) ? ui.elements.slice(0, 12).filter(record).map(e =>
		({ path: e.path, name: e.name, type: e.type, text: compact(e.text), enabled: e.enabled })) : undefined;
	return { focus, ...(lastNavigation && { lastNavigation }), ...(controls ? { visibleControls: controls, totalVisible: ui.total } : { queryError: compact(query) }) };
}

function inputState(answer: Obj) {
	const r = answer.result;
	if (!record(r) || !Object.hasOwn(r, "held")) return { status: "unavailable", detail: compact(answer) };
	return { sessionActive: r.sessionActive, held: compact(r.held), runningCalls: compact(r.runningCalls), releaseAfterMs: r.releaseAfterMs,
		idleMs: r.idleMs, note: "The player's input session is shared. A release_all here would also release another caller's inputs." };
}

const defaults = { scan: discoverPlayerPortFiles, call: runPlayerCommand };
export async function runPlayerJourney(args: Obj, project: string, signal?: AbortSignal, deps = defaults): Promise<Obj> {
	const { pid, processStartedAt, timeoutMs = 30000 } = args;
	const fail = (code: string, error: string) => ({ success: false, code, error });
	if (signal?.aborted) return fail("JOURNEY_CANCELED", "Playback canceled.");
	if (!integer(pid, 1, 2147483647) || !named(processStartedAt) || !integer(timeoutMs, 100, 120000) ||
		(args.journey === undefined) === (args.journeyPath === undefined) || (args.savePath !== undefined && args.journey === undefined))
		return fail("INVALID_ARGS", "Provide pid, processStartedAt and exactly one of journey or journeyPath; timeoutMs is 100–120000.");
	let journey: Journey, target: PlayerPortInfo, savedPath: string | undefined;
	let visuals: VisualRun | undefined;
	const baselines = new Map<string, Baseline>();
	const checkpoints: Obj[] = [];
	try {
		const input = args.journey ?? await readReplayFile(project, args.journeyPath);
		validate(input);
		journey = input;
		const matches = newestPerPort(deps.scan(args.discoveryDirectories)).current.filter(p => p.pid === pid && p.processStartedAt === processStartedAt);
		if (matches.length !== 1 || !matches[0].token) return fail("PLAYER_IDENTITY_MISMATCH", "Expected one authenticated discovery record matching pid and processStartedAt.");
		target = matches[0];
		const distinctBaselines = new Map<string, Baseline>();
		const templates = new Map<string, PreparedTemplate>();
		let remainingPixels = 4_000_000;
		for (const { checkpoint } of journey.steps) {
			if (checkpoint?.baselinePath) baselines.set(checkpoint.name, await loadBaseline(project, checkpoint.baselinePath, distinctBaselines));
			if (checkpoint?.template) {
				const source = await loadBaseline(project, checkpoint.template.path, distinctBaselines);
				const prepared = prepareTemplate(source.image, checkpoint.template);
				for (const v of prepared.variants) remainingPixels -= v.width * v.height;
				if (remainingPixels < 0) throw new Error("A journey supports up to 4 million scaled template pixels.");
				templates.set(checkpoint.name, prepared);
				// Don't retain screenshots used only as crop sources.
				if (![...baselines.values()].includes(source)) distinctBaselines.delete(source.path);
			}
		}
		if (journey.steps.some(s => s.checkpoint)) visuals = { dir: await artifactsDirectory(project), thumbnails: [], templates };
		if (args.savePath !== undefined) savedPath = await saveJourney(project, args.savePath, journey);
	} catch (e) { return fail("INVALID_ARGS", (e as Error).message); }

	// Keep the original endpoint and token for the entire replay, including failure evidence.
	const deadline = Date.now() + timeoutMs;
	const call = async (command: string, params: Obj, until: number): Promise<Obj> => {
		if (signal?.aborted) return fail("JOURNEY_CANCELED", "Playback canceled.");
		const remaining = until - Date.now();
		if (remaining <= 0) return fail("JOURNEY_TIMEOUT", "Playback deadline reached.");
		try {
			const scan = () => newestPerPort(deps.scan(args.discoveryDirectories)).current.filter(p =>
				p.pid === pid && p.processStartedAt === processStartedAt && p.port === target.port && p.token === target.token);
			// The scan pins process birth, endpoint and token. A second OS identity lookup after a
			// failed handshake is diagnostic only and can overrun the remaining playback budget.
			const answer = await deps.call({ pid, command, params, timeoutMs: remaining }, {
				scan, baseDir: project, signal, verify: { identity: async () => null, prune: false },
			});
			if (!record(answer) || (answer.success !== false && !record(answer.result)))
				return fail("PLAYER_INVALID_REPLY", "Player returned no result object for " + command + ".");
			return answer;
		} catch (e) { return fail("PLAYER_CALL_FAILED", (e as Error).message); }
	};
	const completed: string[] = [];
	let lastNavigation: Obj | undefined;
	const report = { journey: journey.name, ...(savedPath && { savedPath }), player: { pid, processStartedAt, playerId: target.playerId, port: target.port }, completed, ...(visuals && { checkpoints }) };
	for (const [index, step] of journey.steps.entries()) {
		const waitUntil = Math.min(deadline, Date.now() + (step.waitMs ?? 0));
		let failure: Obj;
		for (;;) {
			const answer = await call(step.command, step.params ?? {}, step.waitMs ? waitUntil : deadline);
			if (signal?.aborted) return { ...fail("JOURNEY_CANCELED", "Playback canceled."), ...report, step: step.name, observed: compact(answer) };
			if (answer.success === false) {
				failure = { ...fail(String(answer.code ?? "PLAYER_CALL_FAILED"), String(answer.error ?? "Player command failed.")), expected: "command succeeded", observed: compact(answer) };
				break;
			}
			if (record(answer.result) && Object.hasOwn(answer.result, "focusedAfter"))
				lastNavigation = { step: step.name, control: answer.result.focusedAfter, frame: answer.result.endFrame };
			const diff = mismatch(answer.result, step.expect);
			if (!diff) {
				if (visuals && step.checkpoint) {
					const checkpoint = await recordCheckpoint(visuals, step.checkpoint, step.name, baselines.get(step.checkpoint.name),
						(command, params) => call(command, params, deadline), () => {
							if (signal?.aborted || Date.now() >= deadline) throw new Error("Checkpoint budget exhausted.");
						}, signal, deadline);
					checkpoints.push(checkpoint);
					if (signal?.aborted) return { ...fail("JOURNEY_CANCELED", "Playback canceled."), ...report, step: step.name };
					if (Date.now() >= deadline) { failure = fail("JOURNEY_TIMEOUT", "Playback deadline reached."); break; }
					if (!checkpoint.success) {
						failure = { ...fail(String(checkpoint.code), String(checkpoint.error ?? "Checkpoint failed: " + checkpoint.name)), checkpoint };
						break;
					}
				}
				completed.push(step.name);
				break;
			}
			failure = { ...fail("JOURNEY_ASSERTION_FAILED", "Player result did not match the step assertion."), ...diff };
			if (Date.now() >= waitUntil) break;
			try { await delay(Math.min(120, waitUntil - Date.now()), undefined, { signal }); }
			catch { return { ...fail("JOURNEY_CANCELED", "Playback canceled."), ...report, step: step.name }; }
			if (Date.now() >= waitUntil) break;
		}
		if (completed.length > index) continue;
		const evidenceDeadline = Date.now() + 5000;
		// Report the exact checkpoint frame that failed instead of capturing a later transition.
		const failedCheckpoint = failure! && record(failure.checkpoint) ? failure.checkpoint : undefined;
		let outputPath: string | undefined, capture: Obj | undefined;
		if (!failedCheckpoint?.actualPath) {
			try { outputPath = path.join(visuals?.dir ?? await artifactsDirectory(project), randomUUID() + ".png"); }
			catch (error) { capture = fail("CAPTURE_MISSING", (error as Error).message); }
		}
		const [captureAnswer, logs, ui, status] = await Promise.all([
			outputPath ? call("player_capture", { outputPath, includeInlineImage: false }, evidenceDeadline) : Promise.resolve(capture),
			call("player_logs", { count: 15 }, evidenceDeadline),
			call("player_ui_query", { limit: 12 }, evidenceDeadline),
			call("player_input", { action: "status" }, evidenceDeadline),
		]);
		if (signal?.aborted) return { ...fail("JOURNEY_CANCELED", "Playback canceled while collecting failure evidence."), ...report, firstFailure: { index, name: step.name, command: step.command } };
		let screenshot: unknown = captureAnswer?.success === false ? compact(captureAnswer) : fail("CAPTURE_MISSING", "Player did not return a readable PNG.");
		if (failedCheckpoint?.actualPath) screenshot = { outputPath: failedCheckpoint.actualPath, frame: failedCheckpoint.frame };
		else if (outputPath && record(captureAnswer?.result) && captureAnswer.result.outputPath === outputPath && (await fs.stat(outputPath).catch(() => null))?.size)
			screenshot = { outputPath, frame: captureAnswer.result.frame };
		return { ...failure!, ...report, firstFailure: { index, name: step.name, command: step.command }, screenshot,
			ui: failureUi(ui, status, lastNavigation), inputState: inputState(status), logs: compact(logs.result ?? logs) };
	}
	return { success: true, ...report };
}
