import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { runExplore } from "./player-explore.js";
import type { Obj, PlayerDeps } from "./player-scenario.js";

const target = { pid: 7, processStartedAt: "now" };
const button = (name: string) => ({
	type: "Button", name, path: "menu/" + name, document: "Menu", clickableAtCenter: true, enabled: true, visible: true,
});
function fixture(graph: Record<string, Obj[]>, transitions: Record<string, string>) {
	let state = "root";
	const moves: string[] = [];
	const deps: PlayerDeps = {
		scan: () => [{ ...target, port: 4321, token: "secret" }],
		hello: async () => ({ commands: ["player_ui_click", "player_ui_key", "player_logs", "player_ui_query", "restore"]
			.map(name => ({ name, builtin: name !== "restore" })) }),
		call: async ({ command, params }) => {
			if (command === "player_logs") return { result: { totalCaptured: moves.length + 2,
				logs: moves.at(-1) === "Broken" ? [{ type: "Exception", message: "missing" }] : [] } };
			if (command === "player_ui_query") return { result: { elements: graph[state], total: graph[state].length } };
			const move = command === "restore" ? "restore" : String(params?.name);
			moves.push(move);
			state = transitions[move] ?? state;
			return { result: {} };
		},
	};
	return { moves, deps, run: (extra: Obj = {}) =>
		runExplore({ ...target, capture: "off", settleMs: 0, ...extra }, testTempDir, undefined, deps) };
}

test("saved branch coverage prioritizes new routes without granting any permissions", async () => {
	const menus = { root: [button("A"), button("B"), button("Forbidden")], left: [], right: [] };
	const links = { A: "left", B: "right" };
	const first = fixture(menus, links);
	const controls = { coverage: true, allowedButtons: ["A", "B"] };
	const one = (await first.run(controls)).coverage as Obj;
	assert.deepEqual(first.moves, ["A"]);
	assert.equal(one.newBranches, 1);
	const end = (one.paths as Obj[]).find(p => p.steps === 1)!;
	assert.equal(end.returnObserved, false);
	const scenario = JSON.parse(await fs.readFile(String(end.candidate), "utf8"));
	assert.equal(scenario.steps[1].params.name, "A");
	const coveragePath = one.coveragePath;
	assert.doesNotMatch(await fs.readFile(String(coveragePath), "utf8"), /player_ui|Forbidden|menu\//);
	const second = fixture(menus, links);
	const two = (await second.run({ ...controls, coveragePath })).coverage as Obj;
	assert.deepEqual(second.moves, ["B"]);
	assert.equal(two.newBranches, 1);
	assert.equal(two.retained, 2);
	const survey = fixture(menus, links);
	assert.equal((await survey.run({ coveragePath })).reason, "survey");
	assert.equal((await survey.run({ coveragePath: end.candidate, allowedButtons: ["A"] })).success, false);
	assert.deepEqual(survey.moves, []);
});

test("survey reports obstructions without input, explores only explicitly named buttons", async () => {
	const { run, moves } = fixture({ root: [button("Buy"), button("Next"),
		{ ...button("Blocked"), clickableAtCenter: false, blockedBy: "shade" }], second: [button("Back")] },
		{ Next: "second", Back: "root" });
	const survey = await run();
	assert.equal(survey.reason, "survey");
	assert.match(JSON.stringify(survey.findings), /blocked_center/);
	assert.equal(moves.length, 0);
	const result = await run({ allowedButtons: ["Next", "Back", "Blocked"] });
	assert.equal(result.reason, "exhausted");
	assert.equal((result.states as Obj[]).length, 2);
	assert.deepEqual(moves, ["Next", "Back"]);
});

test("routing follows observed edges, records a failure path and a shorter candidate", async () => {
	const { run, moves } = fixture({ root: [button("Options"), button("Broken")], options: [button("Back")] },
		{ Options: "options", Back: "root" });
	const result = await run({ allowedButtons: ["Options", "Back", "Broken"] });
	assert.deepEqual(moves, ["Options", "Back", "Broken"]);
	const [finding] = result.findings as Obj[];
	assert.match(JSON.stringify(finding), /new_errors/);
	assert.match(JSON.stringify(finding), /unchanged_screen/);
	const read = async (file: unknown) => JSON.parse(await fs.readFile(String(file), "utf8"));
	assert.equal((await read(finding.replayPath)).steps.length, 6);
	assert.equal((await read(finding.shorterCandidate)).steps.length, 2);
});

test("exploration respects budgets, verifies reset and refuses ambiguous names", async () => {
	const graph = { root: [button("A"), button("B"), button("No"), button("No")], end: [] };
	const input = { allowedButtons: ["A", "B", "No"], reset: { command: "restore" } };
	const capped = fixture(graph, { A: "end", restore: "root" });
	assert.equal((await capped.run({ ...input, maxActions: 1 })).reason, "action_limit");
	assert.deepEqual(capped.moves, ["A"]);
	const stuck = fixture(graph, { A: "end" });
	assert.equal((await stuck.run(input)).reason, "reset_mismatch");
	const normal = fixture(graph, { A: "end", restore: "root" });
	const report = await normal.run(input);
	assert.equal(report.success, true);
	assert.deepEqual(normal.moves, ["A", "restore", "B"]);
	assert.match(JSON.stringify(report.findings), /ambiguous_name/);
});

test("declines to click a menu that changed after observation", async () => {
	const { run, moves, deps } = fixture({ root: [button("Next")] }, {});
	const call = deps.call;
	let queries = 0;
	deps.call = (a, opts) => a.command === "player_ui_query" && ++queries > 1 ?
		Promise.resolve({ result: { elements: [button("Delete")], total: 1 } }) : call(a, opts);
	assert.equal((await run({ allowedButtons: ["Next"] })).code, "UI_CHANGED");
	assert.equal(moves.length, 0);
});

test("absorbed clicks and layered panels never become navigation edges", async () => {
	const { run, deps } = fixture({ root: [button("Next")] }, {});
	const call = deps.call;
	deps.call = (a, opts) => a.command === "player_ui_click" ?
		Promise.resolve({ result: { ok: true, buttonAction: { invocations: 0 } } }) : call(a, opts);
	const stopped = await run({ allowedButtons: ["Next"] });
	assert.equal(stopped.reason, "click_not_delivered");
	assert.deepEqual(stopped.edges, []);
	deps.call = (a, opts) => a.command === "player_ui_query" ? Promise.resolve({
		result: { elements: [button("Next")], documents: [{ panel: "top" }, { panel: "below" }] },
	}) : call(a, opts);
	const survey = await run({ allowedButtons: ["Next"] });
	assert.equal(survey.actions, 0);
	assert.match(JSON.stringify(survey.findings), /layered_ui/);
});

test("focus exploration saves observed destinations without submitting", async () => {
	const { run, deps, moves } = fixture({ root: [button("Buy")] }, {});
	const call = deps.call;
	let focus = "Menu:Start";
	deps.call = async (a, opts) => {
		if (a.command === "player_ui_key") {
			assert.deepEqual(a.params, { navigate: "next" });
			focus = "Menu:Buy";
			return { result: { focusedAfter: focus } };
		}
		if (a.command === "player_ui_query") return { result: { elements: [button("Buy")], focusedElements: [focus] } };
		return call(a, opts);
	};
	const result = await run({ navigation: ["next"] });
	assert.equal(result.actions, 2);
	assert.deepEqual(moves, []);
	assert.match(JSON.stringify(result.findings), /unchanged_focus/);
	const replay = JSON.parse(await fs.readFile(String(result.replayPath), "utf8"));
	assert.deepEqual(replay.steps[0].expect, [{ path: "focusedAfter", equals: "Menu:Buy" }]);
});
