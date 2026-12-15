import "./test-temp.js";
import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { defaults, runPlayAgent } from "./play-agent.js";
import { runReplay } from "./replay.js";

const args = { pid: 7, processStartedAt: "test-start" };
function game(broken = false) {
	const record = { ...args, port: 24000, token: "secret" };
	const collectedTargets: string[] = [];
	const commands: string[] = [];
	let won = false, blocked = false;
	const deps: typeof defaults = { ...defaults, hello: async () => ({ commands: [{ name: "isle_state", readOnly: true, builtin: false }, { name: "isle_move", readOnly: false, builtin: false }] }), scan: () => [record], call: async (req, options) => {
		assert.deepEqual(options?.scan?.(), [record]);
		commands.push(req.command);
		if (req.command === "isle_move") {
			const target = String(req.params?.target);
			if (target === "portal") won = collectedTargets.length === 3;
			else if (target === "frost" && broken) blocked = true;
			else collectedTargets.push(target);
			return { result: {} };
		}
		assert.equal(req.command, "isle_state");
		return { result: { collectedTargets, won, blocked, moving: false, bridgeBroken: broken } };
	} };
	return { deps, commands };
}

test("collect, scrub, compare and replay a development game", async t => {
	const project = await mkdtemp(join(tmpdir(), "play-test-"));
	t.after(() => rm(project, { recursive: true, force: true }));
	const win = await runPlayAgent(args, project, undefined, game().deps);
	assert.equal(win.outcome, "won");
	assert.equal(win.frames, 5);
	const replay = { ...args, replayPath: win.replayPath };
	const scrub = await runReplay({ ...replay, action: "scrub", frame: 2 }, project);
	assert.equal((scrub.observation as { target: string }).target, "jade");
	const other = game(true);
	const stopped = await runPlayAgent(args, project, undefined, other.deps);
	assert.equal(stopped.outcome, "blocked");
	const diff = await runReplay({ ...replay, action: "diff", comparePath: stopped.replayPath }, project);
	assert.equal(diff.equal, false);
	assert.equal((await runReplay({ ...replay, action: "play" }, project, undefined, game().deps)).outcome, "matched");
	const divergent = game(true);
	assert.equal((await runReplay({ ...replay, action: "play" }, project, undefined, divergent.deps)).index, 0);
	assert.deepEqual(divergent.commands, ["isle_state"]);
});

test("reject recording-supplied adapter and action outside trusted objective before dispatch", async t => {
	const project = await mkdtemp(join(tmpdir(), "play-test-"));
	t.after(() => rm(project, { recursive: true, force: true }));
	const recorded = await runPlayAgent(args, project, undefined, game().deps);
	const path = recorded.replayPath as string;
	const data = JSON.parse(await readFile(path, "utf8"));
	const live = game();
	for (const change of [{ ...data, adapter: "other" }, { ...data, frames: [data.frames[0], { ...data.frames[1], target: "run_command" }] }]) {
		await writeFile(path, JSON.stringify(change));
		const result = await runReplay({ ...args, replayPath: path, action: "play" }, project, undefined, live.deps);
		assert.equal(result.success, false);
	}
	assert.deepEqual(live.commands, []);
});

test("bound movement and preserve an interrupted move without issuing a retry", async t => {
	const project = await mkdtemp(join(tmpdir(), "play-test-"));
	t.after(() => rm(project, { recursive: true, force: true }));
	const short = await runPlayAgent({ ...args, maxMoves: 1 }, project, undefined, game().deps);
	assert.equal(short.outcome, "move_budget");
	assert.equal(short.frames, 2);
	const live = game();
	const ordinary = live.deps.call;
	live.deps.call = async (request, options) => {
		if (request.command === "isle_state" && live.commands.includes("isle_move")) throw new Error("player disconnected");
		return ordinary(request, options);
	};
	const failed = await runPlayAgent(args, project, undefined, live.deps);
	assert.equal(failed.outcome, "interrupted");
	assert.equal(failed.pendingTarget, "amber");
	const replay = await runReplay({ ...args, action: "play", replayPath: failed.replayPath }, project, undefined, live.deps);
	assert.equal(replay.success, false);
	assert.deepEqual(live.commands, ["isle_state", "isle_move"]);
});

test("reject a player identity mismatch before sending a command", async () => {
	const live = game();
	const failed = await runPlayAgent({ ...args, pid: 8 }, ".", undefined, live.deps);
	assert.equal(failed.code, "PLAYER_IDENTITY_MISMATCH");
	assert.deepEqual(live.commands, []);
});

test("explore a caller-approved detour and scrub in-motion samples", async t => {
	const project = await mkdtemp(join(tmpdir(), "play-test-"));
	t.after(() => rm(project, { recursive: true, force: true }));
	const live = game();
	const ordinary = live.deps.call;
	let blocked = false, detoured = false, moving = false;
	live.deps.call = async (req, opt) => {
		const target = req.params?.target;
		if (req.command === "isle_move" && target === "amber" && !detoured) {
			blocked = true;
			return { result: {} };
		}
		if (req.command === "isle_move" && target === "west") {
			detoured = true; moving = true; blocked = false;
			return { result: {} };
		}
		const result = await ordinary(req, opt) as { result: Record<string, unknown> };
		if (req.command === "isle_state") {
			Object.assign(result.result, { blocked, moving });
			moving = false;
		}
		return result;
	};
	const won = await runPlayAgent({ ...args, waypoints: ["west"] }, project, undefined, live.deps);
	assert.equal(won.outcome, "won");
	const bytes = JSON.parse(await readFile(won.replayPath as string, "utf8"));
	assert.deepEqual(bytes.frames.map((f: { target: string }) => f.target), [null, "amber", "west", "amber", "jade", "frost", "portal"]);
	const sample = await runReplay({ action: "scrub", replayPath: won.replayPath, sample: 2 }, project);
	assert.equal((sample.sample as { moving: boolean }).moving, true);
});

test("reject untrusted advertised observation and honor disabled player command before discovery", async t => {
	const project = await mkdtemp(join(tmpdir(), "play-test-"));
	t.after(() => rm(project, { recursive: true, force: true }));
	const live = game();
	live.deps.hello = async () => ({ commands: [{ name: "isle_state", readOnly: false, builtin: false }] });
	assert.match(String((await runPlayAgent(args, project, undefined, live.deps)).error), /advertised/);
	assert.deepEqual(live.commands, []);
	const { createWorkflowContext } = await import("./workflow-context.js");
	const result = await runPlayAgent(args, project, undefined, live.deps, createWorkflowContext(new Set(["unity_player_command"])));
	assert.equal(result.code, "TOOL_DISABLED");
});
