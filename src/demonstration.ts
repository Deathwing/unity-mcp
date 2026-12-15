import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { isDeepStrictEqual } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { readReplayFile } from "./player-journey.js";
import { asFailure, isObject, scenarioSchema, ScenarioError, toolSchema, type Obj, type Scenario } from "./player-scenario.js";
import { canonicalMemoryProject, checkMemoryDirectory, sha256 } from "./project-memory-index.js";

const label = z.string().trim().min(1).max(128);
const field = label.refine(s => s.split(".").every(Boolean));
const params = z.record(z.string(), z.unknown());
const scalar = z.union([z.string().max(512), z.number(), z.boolean()]);
const event = z.strictObject({
	command: label, params: params.optional(), result: params.optional(),
	fields: z.array(field).min(1).max(12).optional().describe("For observed reads, keep only these result paths. Defaults to activeScene for player_info or one visible named label's text for player_ui_query."),
});
const goal = z.strictObject({ command: label, params: params.optional(), path: field, equals: scalar });
const options = z.strictObject({
	name: label,
	events: z.array(event).min(1).max(64).optional().describe("uGUI or UI Toolkit clicks, key presses, focus and read-only observations."),
	replayPath: z.string().min(1).optional().describe("Instead of events, use a unity_explore replay without resets."),
	bindings: z.record(label, label).optional().describe("Map recorded Button names to replacement names in the same document."),
	keys: z.record(label, label).optional().describe("Map recorded key_press keys to new keys."),
	goal: goal.optional().describe("Explicit success assertion on a read-only command. Omit to inspect a proposed goal first."),
	waitMs: z.int().min(100).max(30000).optional(),
	approve: z.string().regex(/^[a-f0-9]{64}$/).optional().describe("Repeat the reviewed request with its reviewToken to create a JSON scenario in Playtests/."),
});
export const DEMONSTRATION_TOOL: Tool = {
	name: "unity_demonstration",
	description: "Turn a development-player demonstration into a reviewable unity_gameplay_scenario. Offline preview, rebind controls and confirm an explicit goal before saving. Never sends input.",
	inputSchema: toolSchema(options),
};
type Options = z.infer<typeof options>;
type Event = z.infer<typeof event>;
type Step = Scenario["steps"][number];
const click = "player_ui_click", query = "player_ui_query", input = "player_input", navigate = "player_ui_key";
const uguiClick = "player_ugui_click", uguiQuery = "player_ugui_query";
const dispatched = { path: "dispatched", equals: true };
const invocation = { path: "buttonAction.invocations", equals: 1 };
const unique = { path: "total", equals: 1 };
const visible = { path: "elements.0.visible", equals: true };
const clickable = { path: "elements.0.clickableAtCenter", equals: true };

// Recognize the explorer's paired query + click. Rebuild both together when a
// name changes. Never silently strip arbitrary conditions or custom reset steps.
function explored(raw: unknown): Event[] {
	const { steps } = scenarioSchema.parse(raw);
	const events: Event[] = [];
	for (let i = 0; i < steps.length; i++) {
		const check = steps[i];
		const action = [query, uguiQuery].includes(check.command) ? steps[++i] : check;
		if (!action || Object.keys(action).some(k => !["name", "command", "params", "expect", "settleMs"].includes(k)))
			throw new Error("Expected an unedited unity_explore replay.");
		const { command, params, expect } = action;
		if (command === click && check.command === query && params?.type === "Button" && params.scope === "documents" &&
			isDeepStrictEqual(check, { name: check.name, command: query, params: { ...params, includeHidden: true },
				expect: [unique, clickable], waitMs: 2000 }) && (!expect || isDeepStrictEqual(expect, [invocation]))) {
			events.push({ command, params });
		} else if (command === uguiClick && check.command === uguiQuery && params?.type === "Button" &&
			isDeepStrictEqual(check, { name: check.name, command: uguiQuery, params,
				expect: [unique, clickable], waitMs: 2000 }) && isDeepStrictEqual(expect, [dispatched])) {
			events.push({ command, params });
		} else if (command === navigate && action === check &&
			(!expect || (expect.length === 1 && expect[0].path === "focusedAfter" && Object.hasOwn(expect[0], "equals")))) {
			events.push({ command, params, ...(expect && { result: { focusedAfter: expect[0].equals } }) });
		} else throw new Error("Only unity_explore button and focus paths without custom resets are supported.");
	}
	return events;
}

function valueAt(result: unknown, key: string) {
	for (const part of key.split(".")) {
		if (!result || typeof result !== "object" || !Object.hasOwn(result, part))
			throw new Error("Missing observation: " + key);
		result = (result as Obj)[part];
	}
	return scalar.parse(result);
}

function observation(command: string, args: Obj, expect: NonNullable<Step["expect"]>, waitMs: number): Step {
	// The scenario runner verifies the live command's readOnly declaration for
	// every wait before it sends the first action, including project commands.
	if (command.startsWith("player_") && !["player_info", query, uguiQuery, "player_inspect", "player_input_actions"].includes(command))
		throw new Error("Unsupported observation: " + command);
	if (command === uguiQuery) {
		uguiSelector.parse(args);
		expect = [unique, visible, ...expect];
	}
	if (command === query) {
		if (!label.safeParse(args.name).success || args.offset || args.includeHidden)
			throw new Error("Use a named visible player_ui_query target without an offset.");
		expect = [unique, visible, ...expect];
	}
	return { name: "Check " + command, command, params: args, expect, waitMs, stableSamples: 2 };
}

function button(e: Event, rebind: (name: string) => string, waitMs: number): Step[] {
	const args = e.params ?? {};
	const el = isObject(e.result?.element) ? e.result.element : {};
	if (args.force || (args.mode && args.mode !== "auto") || (args.button && args.button !== "left") ||
		(args.clickCount !== undefined && args.clickCount !== 1) || (args.scope && args.scope !== "documents") ||
		(el.type ?? args.type ?? "Button") !== "Button" || el.overlay ||
		(isObject(e.result?.buttonAction) && e.result.buttonAction.invocations !== 1))
		throw new Error("Use one normal click on a UI Toolkit document Button.");
	const source = label.parse(el.name ?? args.name);
	const name = rebind(source);
	const document = el.document ?? args.document;
	const element = el.path ?? args.element;
	const selector = { name, type: "Button", scope: "documents",
		...(document !== undefined && { document: label.parse(document) }),
		...(name === source && element !== undefined && { element: z.string().min(1).max(2048).parse(element) }) };
	return [
		{ name: "Wait for " + name, command: query, params: { ...selector, includeHidden: true }, waitMs,
			expect: [unique, visible, { path: "elements.0.enabled", equals: true }, clickable] },
		{ name: "Click " + name, command: click, params: selector, expect: [invocation] },
	];
}

const uiPath = z.string().min(1).max(2048);
const uguiSelector = z.strictObject({ name: label, document: uiPath, element: uiPath.optional(), type: z.enum(["Button", "Text"]).optional() });
function canvasButton(e: Event, rebind: (name: string) => string, waitMs: number): Step[] {
	const args = uguiSelector.parse(e.params);
	const el = e.result?.element;
	if (args.type === "Text" || (e.result && (e.result.dispatched !== true ||
		!isObject(el) || el.type !== "Button" || el.name !== args.name || el.document !== args.document ||
		(args.element !== undefined && args.element !== el.path))))
		throw new Error("Expected one dispatched uGUI Button click matching the recorded selector.");
	const name = rebind(args.name);
	const element = isObject(el) ? uiPath.parse(el.path) : args.element;
	const selector = { name, document: args.document, type: "Button", ...(name === args.name && element && { element }) };
	return [
		{ name: "Wait for " + name, command: uguiQuery, params: selector, waitMs,
			expect: [unique, visible, { path: "elements.0.enabled", equals: true }, clickable] },
		{ name: "Click " + name, command: uguiClick, params: selector, expect: [dispatched] },
	];
}

const press = z.strictObject({
	action: z.literal("key_press"), key: label, holdMs: z.int().min(0).max(60000).optional(),
	holdFrames: z.int().min(1).max(3600).optional(),
});
const focus = z.strictObject({ navigate: z.enum(["next", "previous", "up", "down", "left", "right"]) });

function compile(events: Event[], spec: Options) {
	const waitMs = spec.waitMs ?? 10000;
	const steps: Step[] = [];
	const unused = new Set([...Object.keys(spec.bindings ?? {}).map(k => "bindings." + k),
		...Object.keys(spec.keys ?? {}).map(k => "keys." + k)]);
	const rebind = (kind: "bindings" | "keys") => (name: string) => {
		unused.delete(kind + "." + name);
		const map = spec[kind];
		return map && Object.hasOwn(map, name) ? map[name] : name;
	};
	let actions = 0;
	let candidates: z.infer<typeof goal>[] = [];
	for (const { command, params = {}, result, fields } of events) {
		if (result?.success === false || result?.ok === false || result?.outcome === "not_delivered" ||
			result?.dispatchOutcome === "not_delivered")
			throw new Error("Cannot demonstrate a failed command: " + command);
		if ([click, uguiClick, input, navigate].includes(command)) {
			if (fields) throw new Error("Observe fields on a separate read after " + command);
			actions++;
			candidates = [];
			if (command === click) steps.push(...button({ command, params, result }, rebind("bindings"), waitMs));
			if (command === uguiClick) steps.push(...canvasButton({ command, params, result }, rebind("bindings"), waitMs));
			if (command === input) {
				const keyPress = press.parse(params);
				keyPress.key = rebind("keys")(keyPress.key);
				steps.push({ name: "Press " + keyPress.key, command, params: keyPress });
			}
			if (command === navigate) {
				const move = focus.parse(params);
				steps.push({ name: "Navigate " + move.navigate, command, params: move,
					...(result && Object.hasOwn(result, "focusedAfter") &&
						{ expect: [{ path: "focusedAfter", equals: result.focusedAfter }] }) });
			}
			continue;
		}
		const paths = fields ?? (command === "player_info" ? ["activeScene"] :
			[query, uguiQuery].includes(command) ? ["elements.0.text"] : []);
		if (!paths.length || !result) throw new Error("Supply a result and select observed fields for " + command);
		if (command === uguiQuery && (result.total !== 1 || valueAt(result, "elements.0.visible") !== true ||
			valueAt(result, "elements.0.name") !== params.name || valueAt(result, "elements.0.document") !== params.document ||
			valueAt(result, "elements.0.type") !== (params.type ?? "Button") ||
			(params.element !== undefined && valueAt(result, "elements.0.path") !== params.element)))
			throw new Error("Expected one visible uGUI control matching the observation.");
		if (command === query && (result.total !== 1 || valueAt(result, "elements.0.visible") !== true ||
			valueAt(result, "elements.0.name") !== params.name))
			throw new Error("Expected one visible UI Toolkit target with the queried name.");
		const expect = paths.map(path => ({ path, equals: valueAt(result, path) }));
		steps.push(observation(command, params, expect, waitMs));
		candidates = expect.map(a => ({ command, params, ...a }));
	}
	if (!actions) throw new Error("Include at least one demonstrated action.");
	if (unused.size) throw new Error("Unmatched remapping: " + [...unused].join(", "));
	const target = spec.goal;
	let observed = false;
	if (target) {
		const { command, params = {}, path, equals } = target;
		observed = candidates.some(c => isDeepStrictEqual(c, { command, params, path, equals }));
		if (!observed) steps.push(observation(command, params, [{ path, equals }], waitMs));
		steps.at(-1)!.name = "Goal " + path;
	}
	const scenario = scenarioSchema.parse({ name: spec.name, steps });
	return { scenario, actions, candidates, observed };
}

async function save(root: string, token: string, json: string) {
	const dir = path.join(root, "Playtests");
	await fs.mkdir(dir, { recursive: true });
	await checkMemoryDirectory(dir);
	const dest = path.join(dir, "demonstration-" + token.slice(0, 16) + ".json");
	const temp = path.join(dir, "." + randomUUID() + ".tmp");
	await fs.writeFile(temp, json, { flag: "wx", mode: 0o600 });
	try { await fs.link(temp, dest); }
	finally { await fs.unlink(temp); }
	return dest;
}

export async function runDemonstration(args: Obj, project: string): Promise<Obj> {
	try {
		if (Buffer.byteLength(JSON.stringify(args)) > 262144) throw new Error("Limit a demonstration to 256 KiB.");
		const spec = options.parse(args);
		if (!!spec.events === !!spec.replayPath) throw new Error("Provide either events or replayPath.");
		const root = await canonicalMemoryProject(project);
		const events = spec.events ?? explored(await readReplayFile(root, spec.replayPath));
		const { scenario, actions, candidates, observed } = compile(events, spec);
		const json = JSON.stringify(scenario, null, 2) + "\n";
		if (Buffer.byteLength(json) > 65536) throw new Error("Limit the generated scenario to 64 KiB.");
		if (!spec.goal) return {
			success: !spec.approve, status: "inconclusive", actions, draftSteps: scenario.steps,
			goalCandidates: candidates,
			hint: "Choose an explicit read-only goal that distinguishes success from a loading screen. An interaction alone proves no outcome.",
		};
		const reviewToken = sha256(JSON.stringify([root, spec.goal, observed, json]));
		if (spec.approve && spec.approve !== reviewToken)
			throw new ScenarioError("REVIEW_CHANGED", "Preview again and review the current scenario before saving.");
		const preview = { success: true, actions, scenario, goalSource: observed ? "observed" : "specified" };
		if (!spec.approve) return { ...preview, status: "review", reviewToken,
			hint: "Review the actions and assertions. Repeat with approve set to reviewToken to save the scenario." };
		const scenarioPath = await save(root, reviewToken, json);
		return { ...preview, status: "saved", scenarioPath,
			hint: "Reset a disposable player. Pass scenarioPath, pid and processStartedAt to unity_gameplay_scenario." };
	} catch (error) { return asFailure(error); }
}
