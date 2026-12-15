import { createHash } from "node:crypto";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { artifactsDirectory } from "./player-journey-visual.js";
import { readReplayFile } from "./player-journey.js";
import {
	asFailure, compact, connectPlayer, isObject, pause, playerDeps, playerIdentity, remaining, runOptions,
	ScenarioError, toolSchema, writeReplay, type Obj,
} from "./player-scenario.js";

const label = z.string().min(1).max(128);
const options = z.strictObject({
	...playerIdentity, ...runOptions,
	ui: z.enum(["uitk", "ugui"]).optional().describe("UI Toolkit (default) or uGUI Canvas."),
	allowedButtons: z.array(label).max(64).optional().describe("Button names safe on every menu. Omit for survey."),
	navigation: z.array(z.enum(["next", "previous", "up", "down", "left", "right"])).min(1).max(6).optional()
		.describe("Also explore these UI Toolkit focus directions. Never submits. Omit document for global focus."),
	document: z.string().min(1).max(2048).optional().describe("UIDocument name or uGUI root Canvas path."),
	stateLabels: z.array(label).max(16).optional().describe("Also consider text of these labels when distinguishing screens."),
	reset: z.strictObject({ command: label, params: z.record(z.string(), z.unknown()).optional() }).optional()
		.describe("Explicit project command to restore the initial menu when a branch has no path back. Use a disposable profile."),
	maxActions: z.int().min(1).max(30).optional(),
	maxStates: z.int().min(1).max(30).optional(),
	settleMs: z.int().min(0).max(5000).optional(),
	capture: z.enum(["findings", "states", "off"]).optional(),
	coverage: z.boolean().optional().describe("Save route candidates and branch fingerprints."),
	coveragePath: z.string().min(1).optional().describe("Prefer untried branches using a previous coverage file."),
});
export const EXPLORE_TOOL: Tool = {
	name: "unity_explore",
	description: "Survey uGUI or UI Toolkit menus in a disposable development player. Walk allowedButtons, flag blocked controls, exceptions and unchanged screens, and save replayable paths.",
	inputSchema: toolSchema(options),
};
type Button = { name: string; path: string; document: string; text?: string; enabled: boolean; clickable: boolean; blocker?: unknown };
type Move = { name: string; command: string; params: Obj; settleMs?: number; expect?: { path: string; equals: unknown }[] };
type Screen = { id: string; buttons: Button[]; labels: Obj; focus?: unknown; available: Move[]; issues: Obj[] };
type Edge = { from: string; to: string; action: Move; reset: boolean };
type Options = z.infer<typeof options>;
// Previously seen edges only affect ordering. A saved file contains no commands
// and can never add to the user's current permissions or supply a reset.
const coverageFile = z.strictObject({
	format: z.literal("unity-explore/1"), ui: z.enum(["uitk", "ugui"]),
	attempts: z.array(z.string().regex(/^[a-f0-9]{64}$/)).max(800),
});
function branch(id: string, action: Move) {
	return createHash("sha256").update(JSON.stringify([id, action.command, action.params])).digest("hex");
}
const asText = (v: unknown) => typeof v === "string" ? v : "";
function screen(result: unknown, input: Options): Screen {
	if (!isObject(result) || !Array.isArray(result.elements) || !result.elements.every(isObject))
		throw new ScenarioError("INVALID_UI", "The player did not return UI elements.");
	if (Number(result.total) > result.elements.length)
		throw new ScenarioError("UI_TRUNCATED", "Incomplete UI. Restrict exploration with document.");
	const buttons: Button[] = [];
	const labels: Obj = Object.create(null);
	const issues: Obj[] = [];
	const panels = new Set(Array.isArray(result.documents) ? result.documents.filter(isObject).map(d => d.panel) : []);
	const layered = panels.size > 1 || (Array.isArray(result.overlays) && result.overlays.length > 0);
	if (layered) issues.push({ kind: "layered_ui", message: "Only surveying. Multiple panels or overlays make click reachability ambiguous." });
	for (const e of result.elements) {
		if (e.visible !== true) continue;
		const name = asText(e.name), text = asText(e.text);
		if (input.stateLabels?.includes(name)) labels[name] = text.slice(0, 256);
		if (/^\s*(?:\[MISSING(?: TRANSLATION)?\]|Missing translation for\b|No translation found for\b)/i.test(text))
			issues.push({ kind: "possible_missing_translation", path: e.path, text: text.slice(0, 256) });
		if (e.type !== "Button" || !name) continue;
		const button = { name, text: text.slice(0, 256), document: asText(e.document), path: asText(e.path),
			enabled: e.enabled === true, clickable: e.clickableAtCenter === true, blocker: e.blockedBy };
		buttons.push(button);
		if (button.enabled && !button.clickable && button.blocker)
			issues.push({ kind: "blocked_center", button: name, path: button.path, blocker: button.blocker });
	}
	const allowed = new Set(input.allowedButtons);
	const available: Move[] = [];
	for (const b of buttons) {
		if (layered || !allowed.has(b.name) || !b.enabled || !b.clickable || !b.path || !b.document) continue;
		if (buttons.filter(x => x.name === b.name).length !== 1)
			issues.push({ kind: "ambiguous_name", button: b.name });
		else available.push(click(b, input.ui));
	}
	const focus = input.navigation ? compact(result.focusedElements ?? []) : undefined;
	if (!layered) for (const navigate of new Set(input.navigation)) {
		available.push({ name: "Navigate " + navigate, command: "player_ui_key", params: { navigate } });
	}
	const id = createHash("sha256").update(JSON.stringify({ buttons, labels, focus })).digest("hex").slice(0, 16);
	return { id, buttons, labels, focus, available, issues };
}
function click(button: Button, ui: Options["ui"]): Move {
	if (ui === "ugui") return { name: "Click " + button.name, command: "player_ugui_click",
		params: { name: button.name, document: button.document, element: button.path, type: "Button" },
		expect: [{ path: "dispatched", equals: true }] };
	return { name: "Click " + button.name, command: "player_ui_click",
		params: { name: button.name, document: button.document, element: button.path, type: "Button", scope: "documents" } };
}

// Breadth first through proven transitions. Never invent a back gesture, restart or click.
function route(start: string, goal: (id: string) => boolean, edges: Edge[]): Edge[] | undefined {
	const seen = new Set([start]);
	const queue = [{ id: start, steps: [] as Edge[] }];
	for (const { id, steps } of queue) {
		if (goal(id)) return steps;
		for (const edge of edges) {
			if (edge.from !== id || seen.has(edge.to) || edge.reset) continue;
			seen.add(edge.to);
			queue.push({ id: edge.to, steps: [...steps, edge] });
		}
	}
}

function reproSteps(moves: Move[]) {
	return moves.flatMap((m, i): Obj[] => !["player_ui_click", "player_ugui_click"].includes(m.command) ? [m] : [
		{ name: "Verify button " + (i + 1), command: m.command === "player_ugui_click" ? "player_ugui_query" : "player_ui_query",
			params: m.command === "player_ugui_click" ? m.params : { ...m.params, includeHidden: true },
			expect: [{ path: "total", equals: 1 }, { path: "elements.0.clickableAtCenter", equals: true }], waitMs: 2000 }, m,
	]);
}

export async function runExplore(args: Obj, project: string, signal?: AbortSignal, deps = playerDeps): Promise<Obj> {
	const states = new Map<string, Screen>();
	const visited = new Map<string, Set<string>>();
	const edges: Edge[] = [], findings: Obj[] = [], history: Move[] = [];
	const captures = new Map<string, unknown>();
	const report: Obj = { findings, edges };
	try {
		const input = options.parse(args);
		const ugui = input.ui === "ugui";
		const ui = input.ui ?? "uitk";
		const prior = input.coveragePath ? coverageFile.parse(await readReplayFile(project, input.coveragePath)) : undefined;
		if (prior && prior.ui !== ui) throw new Error("Coverage file is for a different UI system.");
		const previouslySeen = new Set(prior?.attempts);
		const attempts = new Set<string>();
		if (ugui && input.navigation) throw new Error("Focus navigation requires UI Toolkit.");
		const queryName = ugui ? "player_ugui_query" : "player_ui_query";
		const clickName = ugui ? "player_ugui_click" : "player_ui_click";
		const deadline = Date.now() + (input.timeoutMs ?? 60000);
		const player = await connectPlayer(input, input.discoveryDirectories, project, deadline, signal, deps);
		const canAct = !!input.allowedButtons?.length || !!input.navigation;
		if (input.document && input.navigation) throw new Error("Focus navigation is global. Omit document or navigation.");
		if (input.reset && (!canAct || player.commands.get(input.reset.command)?.builtin !== false))
			throw new Error("reset requires permitted actions and an advertised custom project command.");
		for (const cmd of [queryName, "player_logs", ...(input.allowedButtons?.length ? [clickName] : []),
			...(input.navigation ? ["player_ui_key"] : [])]) {
			if (!player.commands.get(cmd)?.builtin) throw new ScenarioError("COMMAND_UNAVAILABLE", "Missing built-in " + cmd);
		}
		const dir = await artifactsDirectory(project);
		Object.assign(report, { directory: dir, player: player.identity });
		const scope = input.document ? { document: input.document } : {};
		const query = async () => {
			if (!ugui) return screen(await player.call(queryName,
				{ includeText: true, limit: 500, scope: "documents", ...scope }, deadline), input);
			// Read labels only when named. Never return the text of every input on screen.
			const labels: Obj[] = [];
			for (const name of new Set(input.stateLabels)) {
				const r = await player.call(queryName, { ...scope, type: "Text", name }, deadline);
				if (!isObject(r) || !Array.isArray(r.elements) || r.elements.length !== r.total || r.total > 1)
					throw new ScenarioError("AMBIGUOUS_LABEL", "Expected at most one uGUI label named " + name);
				labels.push(...r.elements);
			}
			const buttons = await player.call(queryName, scope, deadline);
			if (!isObject(buttons) || !Array.isArray(buttons.elements) || buttons.elements.length !== buttons.total)
				throw new ScenarioError("INVALID_UI", "Incomplete uGUI button survey.");
			return screen({ elements: [...buttons.elements, ...labels] }, input);
		};
		// Read an overlapping error window. The player's totalCaptured counter can advance
		// before a concurrently queued entry becomes visible to a log snapshot.
		const seenLogs = new Set<number>();
		const readErrors = async () => {
			const result = await player.call("player_logs", { count: 100, types: ["Assert", "Error", "Exception"] }, deadline);
			if (!isObject(result) || !Array.isArray(result.logs)) throw new ScenarioError("INVALID_LOGS", "Player did not return logs.");
			const errors = result.logs.filter(e => isObject(e) && !seenLogs.has(Number(e.seq)));
			for (const e of errors) if (typeof e.seq === "number") seenLogs.add(e.seq);
			if (errors.length >= 100) report.logWindowFull = true;
			return errors;
		};
		await readErrors();
		let current = await query();
		const root = current.id;
		const available = (id: string) => (states.get(id)?.available.filter(b => !visited.get(id)?.has(b.name)) ?? [])
			.sort((a, b) => Number(previouslySeen.has(branch(id, a))) - Number(previouslySeen.has(branch(id, b))));
		const capture = async (id: string, evidence = false) => {
			if (input.capture === "off" || (!evidence && input.capture !== "states")) return;
			const result = await player.capture(dir, id + "-" + history.length, deadline).catch(asFailure);
			captures.set(id, result);
			return result;
		};
		let last: Edge | undefined;
		let reason = "exhausted";
		const seenIssues = new Set<string>();
		const save = async (name: string, moves: Move[]) => {
			try { return await writeReplay(dir, name, { name, steps: reproSteps(moves) }); }
			catch (e) { return asFailure(e); }
		};
		for (;;) {
			remaining(deadline, signal);
			const fresh = !states.has(current.id);
			if (fresh) {
				states.set(current.id, current);
				visited.set(current.id, new Set());
			}
			const issues = fresh ? current.issues.slice(0, 16) : [];
			if (last) {
				if (last.from === current.id && !last.reset) issues.push(last.action.command === "player_ui_key" ?
					{ kind: "unchanged_focus", direction: last.action.params.navigate } :
					{ kind: "unchanged_screen", button: last.action.params.name });
				if (last.reset && current.id !== root) issues.push({ kind: "reset_mismatch", expected: root });
				const errors = await readErrors();
				if (errors.length) issues.push({ kind: "new_errors", logs: compact(errors) });
			}
			const newIssues = issues.filter(issue => {
				const key = current.id + JSON.stringify(issue);
				if (seenIssues.has(key)) return false;
				seenIssues.add(key);
				return true;
			});
			if (newIssues.length) {
				const evidence: Obj = { state: current.id, issues: newIssues, capture: await capture(current.id, true) };
				findings.push(evidence);
				if (history.length) {
					const id = "finding-" + findings.length;
					evidence.replayPath = await save(id, history);
					// Keep the triggering action even on self-loops and returns to a known state.
					const shortest = last && route(root, s => s === last!.from, edges);
					if (shortest && shortest.length + 1 < history.length)
						evidence.shorterCandidate = await save(id + "-short", [...shortest.map(e => e.action), last!.action]);
				}
			} else if (fresh) await capture(current.id);
			if (!canAct) { reason = "survey"; break; }
			if (last?.reset && current.id !== root) { reason = "reset_mismatch"; break; }
			if (history.length >= (input.maxActions ?? 12)) { reason = "action_limit"; break; }
			if (states.size >= (input.maxStates ?? 16)) { reason = "state_limit"; break; }
			const next = available(current.id)[0];
			let move: Move;
			let reset = false;
			if (next) move = next;
			else {
				const frontier = (id: string) => available(id).length > 0;
				const back = route(current.id, frontier, edges)?.[0];
				if (back) move = back.action;
				else if (input.reset && current.id !== root && route(root, frontier, edges)) {
					reset = true;
					move = { name: "Restore start menu", command: input.reset.command, params: input.reset.params ?? {} };
				} else {
					if ([...states.keys()].some(frontier)) reason = "unreachable_frontier";
					break;
				}
			}
			if (!reset) {
				const recheck = await query();
				if (recheck.id !== current.id || !recheck.available.some(b => b.name === move.name && b.params.element === move.params.element))
					throw new ScenarioError("UI_CHANGED", "The menu changed before input. Survey again.");
				visited.get(current.id)!.add(move.name);
			}
			move = { ...move, settleMs: input.settleMs ?? 200 };
			history.push(move);
			report.actions = history.length;
			report.replayPath = await save("path-" + history.length, history);
			const result = await player.call(move.command, move.params, deadline);
			if ((move.command === "player_ugui_click" && (!isObject(result) || result.dispatched !== true)) ||
				(move.command === "player_ui_click" && isObject(result) && (result.outcome === "not_delivered" ||
				result.dispatchOutcome === "not_delivered" || (isObject(result.buttonAction) && result.buttonAction.invocations === 0)))) {
				findings.push({ state: current.id, issues: [{ kind: "click_not_delivered", button: move.params.name }],
					replayPath: report.replayPath, capture: await capture(current.id, true) });
				reason = "click_not_delivered";
				break;
			}
			if (isObject(result)) {
				if (move.command === "player_ui_key" && Object.hasOwn(result, "focusedAfter"))
					move.expect = [{ path: "focusedAfter", equals: result.focusedAfter }];
				if (move.command === "player_ui_click" && isObject(result.buttonAction) && result.buttonAction.invocations === 1)
					move.expect = [{ path: "buttonAction.invocations", equals: 1 }];
			}
			await pause(Math.min(input.settleMs ?? 200, remaining(deadline, signal)), signal);
			const destination = await query();
			if (!reset) attempts.add(branch(current.id, move));
			last = { from: current.id, to: destination.id, action: move, reset };
			edges.push(last);
			current = destination;
		}
		if (history.length) report.replayPath = await save("replay", history);
		if (input.coverage || prior) {
			const fresh = [...attempts].filter(id => !previouslySeen.has(id));
			const combined = [...previouslySeen, ...fresh];
			const paths = [];
			for (const state of states.values()) {
				const path = route(root, id => id === state.id, edges);
				const returns = route(state.id, id => id === root, edges);
				const pending = state.available.filter(a => !attempts.has(branch(state.id, a)) && !previouslySeen.has(branch(state.id, a)));
				paths.push({ state: state.id, untried: pending.map(a => a.name), returnObserved: !!returns,
					...(path && { steps: path.length }),
					...(path?.length && { candidate: await save("route-" + state.id, path.map(e => e.action)) }) });
			}
			const file = { format: "unity-explore/1", ui, attempts: combined.slice(-800) };
			report.coverage = { root, paths, attempted: attempts.size, newBranches: fresh.length,
				retained: file.attempts.length, omitted: combined.length - file.attempts.length,
				coveragePath: await writeReplay(dir, "coverage", file).catch(asFailure) };
		}
		return { success: true, ...report, reason, actions: history.length, states: [...states.values()].map(s => ({
			id: s.id, buttons: compact(s.buttons, 4096), labels: s.labels, focus: s.focus,
			untried: available(s.id).map(b => b.name), capture: captures.get(s.id),
		})) };
	} catch (error) {
		return { ...asFailure(error), ...report, observedStates: [...states.keys()] };
	}
}
