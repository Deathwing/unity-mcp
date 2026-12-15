import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { runDemonstration } from "./demonstration.js";
import { runExplore } from "./player-explore.js";
import { runScenario, type Obj, type PlayerDeps, type Scenario } from "./player-scenario.js";
import { testTempDir } from "./test-temp.js";

const example = JSON.parse(await fs.readFile(new URL("../examples/demonstrations/harbor.json", import.meta.url), "utf8")) as Obj;
const events = example.events as Obj[];
const root = () => fs.mkdtemp(path.join(testTempDir, "demonstration-"));
const binding = { pid: 3, processStartedAt: "first" };

test("uGUI exploration replays one center click and requires an independent visible goal", async () => {
	const project = await root();
	const document = "/Menu";
	const button = { name: "Continue", type: "Button", document, path: "/Menu/Continue", visible: true, enabled: true, clickableAtCenter: true };
	const label = { name: "Ticket", type: "Text", document, path: "/Menu/Ticket", visible: true, text: "Boarded" };
	const commands = ["player_ugui_click", "player_ugui_query", "player_logs"].map(name => ({
		name, builtin: true, readOnly: name !== "player_ugui_click",
	}));
	let clicks = 0, blocked = false;
	const deps: PlayerDeps = {
		scan: () => [{ ...binding, port: 4321, token: "secret" }],
		hello: async () => ({ commands }),
		call: async ({ command, params }) => {
			if (command === "player_logs") return { result: { logs: [] } };
			if (command === "player_ugui_query") {
				const elements = params?.type === "Text" ? (clicks ? [label] : []) : clicks ? [] :
					[blocked ? { ...button, clickableAtCenter: false, blockedBy: "/Menu/Modal" } : button];
				return { result: { total: elements.length, elements } };
			}
			assert.equal(command, "player_ugui_click");
			assert.deepEqual(params, { name: button.name, element: button.path, document, type: "Button" });
			clicks++;
			return { result: { element: button, dispatched: true } };
		},
	};
	const config = { ...binding, ui: "ugui", document, capture: "off", settleMs: 0, stateLabels: ["Ticket"] };
	const walk = { ...config, allowedButtons: [button.name] };
	assert.equal((await runExplore(config, project, undefined, deps)).reason, "survey");
	assert.equal((await runExplore({ ...walk, navigation: ["next"] }, project, undefined, deps)).success, false);
	blocked = true;
	assert.match(JSON.stringify((await runExplore(walk, project, undefined, deps)).findings), /blocked_center/);
	assert.equal(clicks, 0);
	blocked = false;
	const trace = await runExplore(walk, project, undefined, deps);
	assert.equal(trace.success, true);
	assert.equal(clicks, 1);
	const draft = { name: "Continue", replayPath: trace.replayPath };
	assert.equal((await runDemonstration(draft, project)).status, "inconclusive");
	const goal = { command: "player_ugui_query", params: { document, name: "Ticket", type: "Text" }, path: "elements.0.text", equals: "Boarded" };
	const preview = await runDemonstration({ ...draft, goal }, project);
	assert.equal(preview.status, "review");
	clicks = 0;
	const result = await runScenario({ ...binding, scenario: preview.scenario }, project, false, undefined, deps);
	assert.equal(result.success, true, JSON.stringify(result));
	assert.equal(clicks, 1);
	commands.splice(0, 1);
	assert.equal((await runExplore(walk, project, undefined, deps)).code, "COMMAND_UNAVAILABLE");
	assert.equal(clicks, 1);
});

test("uGUI demonstration checks the exact receipt and drops only the obsolete path on rebind", async () => {
	const project = await root();
	const params = { name: "Old", document: "/Menu", element: "/Menu/Old" };
	const element = { type: "Button", name: "Old", document: "/Menu", path: "/Menu/Old" };
	const click = { command: "player_ugui_click", params, result: { element, dispatched: true } };
	const bad = [
		{ ...click, params: { ...params, force: true } },
		{ ...click, params: { ...params, name: "Other" } },
		{ ...click, result: { element, dispatched: false } },
	];
	for (const event of bad) assert.equal((await runDemonstration({ name: "Old", events: [event] }, project)).success, false);
	const converted = await runDemonstration({ name: "Next", events: [click], bindings: { Old: "Next" } }, project);
	for (const step of converted.draftSteps as Obj[]) assert.deepEqual(step.params, { name: "Next", document: "/Menu", type: "Button" });
});

// Use the production runner and scenario files. Only live discovery and the
// development player's command replies are replaced.
function harbor(broken = false, duplicates = false) {
	const actions: string[] = [];
	let reads = 0;
	const deps: PlayerDeps = {
		scan: () => [{ ...binding, port: 3123, token: "secret" }],
		hello: async () => ({ commands: [
			...["player_ui_query", "player_ui_click", "player_input", "player_info"].map(name => ({ name, builtin: true })),
			{ name: "save_state", builtin: false, readOnly: false },
		] }),
		call: async ({ command, params }) => {
			if (command === "player_ui_query" && params?.name === "Continue")
				return { result: { total: duplicates ? 2 : 1, elements: [{ visible: true, clickableAtCenter: true, enabled: true }] } };
			if (command === "player_ui_click") {
				actions.push(String(params?.name));
				return { result: { buttonAction: { invocations: 1 } } };
			}
			if (command === "player_info") {
				reads++;
				return { result: { activeScene: broken ? "BadSave" : reads <= 2 ? "Loading" : "Harbor" } };
			}
			if (command === "player_input" && params?.action !== "status") actions.push(String(params?.key));
			if (command === "player_ui_query" && params?.name === "Ticket")
				return { result: { total: 1, elements: [{ visible: true, text: actions.includes("Space") ? "Boarded" : "Waiting" }] } };
			return { result: {} };
		},
	};
	return { actions, deps, reads: () => reads };
}

test("the reviewed example replays a remapped input once, through a slow load, without a mission adapter", async () => {
	const project = await root();
	const preview = await runDemonstration(example, project);
	assert.equal(preview.status, "review");
	assert.equal(preview.goalSource, "observed");
	assert.deepEqual(await fs.readdir(project), []);
	const saved = await runDemonstration({ ...example, approve: preview.reviewToken }, project);
	assert.equal(saved.status, "saved");
	const file = await fs.readFile(String(saved.scenarioPath), "utf8");
	assert.deepEqual(JSON.parse(file), preview.scenario);
	assert.doesNotMatch(file, /Panel\/Load|442|screenWidth|completion|processStartedAt|secret/);
	const game = harbor();
	const result = await runScenario({ ...binding, scenarioPath: saved.scenarioPath }, project, false, undefined, game.deps);
	assert.equal(result.success, true);
	assert.deepEqual(game.actions, ["Continue", "Space"]);
	assert.equal(game.reads(), 4);
	assert.equal((result.steps as Obj[]).length, 5);
});

test("the first bad save or ambiguous button stops the replay before further input", async () => {
	const project = await root();
	const { scenario } = await runDemonstration({ ...example, waitMs: 200 }, project);
	for (const duplicates of [true, false]) {
		const game = harbor(true, duplicates);
		const result = await runScenario({ ...binding, scenario }, project, false, undefined, game.deps);
		assert.equal(result.code, "SCENARIO_DIVERGED");
		assert.equal((result.firstFailure as Obj).index, duplicates ? 0 : 2);
		assert.deepEqual(game.actions, duplicates ? [] : ["Continue"]);
	}
});

test("dispatch alone and a loading screen cannot approve a test without an explicit goal", async () => {
	const project = await root();
	const loading = { command: "player_info", result: { activeScene: "Loading" } };
	for (const reads of [[], [loading]]) {
		const preview = await runDemonstration({ name: "Load", events: [events[0], ...reads] }, project);
		assert.equal(preview.status, "inconclusive");
		assert.equal(preview.reviewToken, undefined);
		assert.equal(preview.scenario, undefined);
		assert.equal((preview.goalCandidates as Obj[]).length, reads.length);
	}
	assert.deepEqual(await fs.readdir(project), []);
});

test("only selected state is retained and a custom read is preflighted before the first input", async () => {
	const project = await root();
	const read = { command: "save_state", fields: ["save.slot"], result: { save: { slot: 2, private: "omitted" } } };
	const preview = await runDemonstration({ name: "Read a slot", events: [events[0], read],
		goal: { command: read.command, path: "save.slot", equals: 2 } }, project);
	assert.equal(preview.status, "review");
	assert.doesNotMatch(JSON.stringify(preview), /omitted/);
	const game = harbor();
	const result = await runScenario({ ...binding, scenario: preview.scenario }, project, false, undefined, game.deps);
	assert.equal(result.code, "READ_ONLY_REQUIRED");
	assert.deepEqual(game.actions, []);
});

test("an explorer replay updates the query and click together and never imports a custom reset", async () => {
	const project = await root();
	const button = { name: "Load", document: "Menu", type: "Button", path: "Panel/Load",
		clickableAtCenter: true, visible: true, enabled: true };
	const { deps } = harbor();
	deps.hello = async () => ({ commands: ["player_logs", "player_ui_click", "player_ui_query"].map(name => ({ name, builtin: true })) });
	deps.call = async ({ command }) => {
		if (command === "player_logs") return { result: { logs: [] } };
		if (command === "player_ui_query") return { result: { elements: [button], total: 1 } };
		return { result: { buttonAction: { invocations: 1 } } };
	};
	const walk = await runExplore({ ...binding, allowedButtons: ["Load"], settleMs: 0, capture: "off", maxActions: 1 },
		project, undefined, deps);
	assert.equal(walk.success, true);
	const replayPath = String(walk.replayPath);
	const args = { name: "Replay", replayPath, bindings: example.bindings, goal: example.goal };
	const preview = await runDemonstration(args, project);
	assert.equal(preview.goalSource, "specified");
	const { steps: generated } = preview.scenario as Scenario;
	assert.deepEqual(generated[0].params, { ...generated[1].params, includeHidden: true });
	assert.equal(generated[1].params?.name, "Continue");
	assert.equal(generated[1].params?.element, undefined);
	assert.equal(generated[1].settleMs, undefined);
	assert.equal((await runDemonstration(args, await root())).success, false);
	const replay = JSON.parse(await fs.readFile(replayPath, "utf8"));
	replay.steps.push({ name: "Reset", command: "reset" });
	await fs.writeFile(replayPath, JSON.stringify(replay));
	assert.equal((await runDemonstration(args, project)).success, false);
});

test("a linked Playtests directory cannot redirect an approved save", async () => {
	const project = await root(), other = await root();
	const { reviewToken: approve } = await runDemonstration(example, project);
	await fs.symlink(other, path.join(project, "Playtests"), process.platform === "win32" ? "junction" : "dir");
	assert.equal((await runDemonstration({ ...example, approve }, project)).success, false);
	assert.deepEqual(await fs.readdir(other), []);
});

test("review is scoped to the project and content, never overwriting an edited scenario", async () => {
	const project = await root();
	const { reviewToken: approve } = await runDemonstration(example, project);
	const approved = { ...example, approve };
	assert.equal((await runDemonstration({ ...approved, keys: { E: "K" } }, project)).code, "REVIEW_CHANGED");
	assert.equal((await runDemonstration(approved, await root())).code, "REVIEW_CHANGED");
	const file = String((await runDemonstration(approved, project)).scenarioPath);
	await fs.writeFile(file, "edited");
	assert.equal((await runDemonstration(approved, project)).success, false);
	assert.equal(await fs.readFile(file, "utf8"), "edited");
});

test("unsupported and ambiguous actions, missing observations and unmatched bindings fail closed", async () => {
	const project = await root();
	for (const bad of [
		{ command: "player_ui_click", params: { x: 2, y: 3 } },
		{ command: "player_ui_click", params: { name: "Play", force: true } },
		{ command: "player_ui_click", result: { element: { name: "Play" }, buttonAction: { invocations: 0 } } },
		{ command: "player_input", params: { action: "key_down", key: "E" } },
		{ command: "player_info", result: {} },
		{ command: "player_ui_query", params: { name: "Play" }, result: { total: 2 } },
		{ command: "player_ui_key", params: { typeText: "password" } },
	]) assert.equal((await runDemonstration({ name: "Invalid", events: [events[0], bad] }, project)).success, false);
	assert.equal((await runDemonstration({ ...example, bindings: { Typo: "Load" } }, project)).success, false);
	assert.deepEqual(await fs.readdir(project), []);
});
