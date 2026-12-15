import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { PNG } from "pngjs";
import { testTempDir } from "./test-temp.js";
import { runPlayerJourney } from "./player-journey.js";
import { loadBaseline, type Baseline } from "./player-journey-visual.js";
import type { PlayerCommandArgs, PlayerToolOptions } from "./player-bridge.js";

const identity = { pid: 3, processStartedAt: "birth" };
const player = { ...identity, playerId: "menu", port: 3456, token: "test" };
const scan = () => [player];
const read = { name: "menu state", command: "player_info", expect: [{ path: "buttons.0.focus", equals: "Search" }] };
const move = { name: "D-pad down", command: "player_input", params: { action: "gamepad", button: "DpadDown" } };

test("absolute and relative checkpoint paths share a baseline when the scoped project has a filesystem alias", async () => {
	const dir = await fs.mkdtemp(path.join(testTempDir, "checkpoint-"));
	const project = path.join(dir, "Project"), alias = path.join(dir, "Alias"), outside = path.join(dir, "Other");
	await fs.mkdir(project);
	await fs.mkdir(outside);
	const linkType = process.platform === "win32" ? "junction" : "dir";
	await fs.symlink(project, alias, linkType);
	await fs.symlink(outside, path.join(project, "External"), linkType);
	const bytes = PNG.sync.write(new PNG({ width: 1, height: 1 }));
	await fs.writeFile(path.join(project, "menu.png"), bytes);
	await fs.writeFile(path.join(outside, "menu.png"), bytes);
	const cache = new Map<string, Baseline>();
	const baseline = await loadBaseline(alias, path.join(alias, "menu.png"), cache);
	assert.equal(await loadBaseline(alias, baseline.path, cache), baseline);
	assert.equal(await loadBaseline(alias, "menu.png", cache), baseline);
	await assert.rejects(loadBaseline(alias, path.join(alias, "External", "menu.png"), cache), /inside the scoped project/);
});

test("saved journey applies input once, then polls the read-only observation", async () => {
	const file = path.join(testTempDir, "menu.json");
	await fs.writeFile(file, JSON.stringify({ name: "Menu", steps: [move, { ...read, waitMs: 1500 }] }));
	const commands: string[] = [];
	const call = async (a: PlayerCommandArgs, o?: PlayerToolOptions) => {
		assert.deepEqual(o?.scan?.(), [player]);
		commands.push(a.command);
		return { result: { buttons: [{ focus: commands.length === 3 ? "Search" : "Courses" }] } };
	};
	const r = await runPlayerJourney({ ...identity, journeyPath: "menu.json" }, testTempDir, undefined, { scan, call });
	assert.deepEqual(commands, ["player_input", "player_info", "player_info"]);
	assert.deepEqual(r.completed, [move.name, read.name]);
	assert.equal(r.success, true);
});

test("mismatch stops actions, preserves the first observation and reports unavailable screenshot", async () => {
	const commands: string[] = [];
	const call = async (a: PlayerCommandArgs) => {
		commands.push(a.command);
		if (a.command === "player_capture") return { success: false, code: "CAPTURE_BLANK" };
		if (a.command === "player_ui_query") return { result: { focusedElements: [{ path: "Search" }], elements: [{ path: "Play" }], total: 1 } };
		if (a.command === "player_input") {
			assert.deepEqual(a.params, { action: "status" });
			return { result: { held: { keys: ["DownArrow"] }, sessionActive: true } };
		}
		return { result: a.command === "player_logs" ? { entries: ["recent"] } : { buttons: [{ focus: "Play" }] } };
	};
	const r = await runPlayerJourney({ ...identity, journey: { name: "Menu", steps: [read, move] } }, testTempDir, undefined, { scan, call });
	assert.deepEqual(commands, ["player_info", "player_capture", "player_logs", "player_ui_query", "player_input"]);
	assert.equal(r.code, "JOURNEY_ASSERTION_FAILED");
	assert.equal(r.expected, "Search");
	assert.equal(r.observed, "Play");
	assert.deepEqual(r.firstFailure, { index: 0, name: read.name, command: "player_info" });
	assert.deepEqual(r.logs, { entries: ["recent"] });
	assert.deepEqual(r.screenshot, { success: false, code: "CAPTURE_BLANK" });
	assert.deepEqual((r.ui as {focus: unknown}).focus, { source: "player_ui_query", controls: [{ path: "Search" }] });
	assert.deepEqual((r.inputState as {held: unknown}).held, { keys: ["DownArrow"] });
});

test("preflight rejects invalid later steps and process birth mismatches before dispatch", async () => {
	const call = async () => assert.fail("must not dispatch");
	for (const bad of [{ ...move, waitMs: 1 }, { ...read, expect: [{ path: "scene" }] }]) {
		const args = { ...identity, journey: { name: "Menu", steps: [move, bad] } };
		assert.equal((await runPlayerJourney(args, testTempDir, undefined, { scan, call })).code, "INVALID_ARGS");
	}
	const args = { ...identity, processStartedAt: "replacement", journey: { name: "Menu", steps: [move] } };
	assert.equal((await runPlayerJourney(args, testTempDir, undefined, { scan, call })).code, "PLAYER_IDENTITY_MISMATCH");
});

test("a recycled endpoint is excluded at dispatch, and cancellation stops evidence and remaining steps", async () => {
	const ac = new AbortController();
	let scans = 0;
	const changing = () => ++scans === 1 ? [player] : [{ ...player, token: "replacement" }];
	const call = async (_: PlayerCommandArgs, opts?: PlayerToolOptions) => {
		assert.deepEqual(opts?.scan?.(), []);
		assert.equal(opts?.signal, ac.signal);
		ac.abort();
		return { success: false, transmitted: false };
	};
	const args = { ...identity, journey: { name: "Menu", steps: [move, read] } };
	const r = await runPlayerJourney(args, testTempDir, ac.signal, { scan: changing, call });
	assert.equal(r.code, "JOURNEY_CANCELED");
	assert.deepEqual(r.completed, []);
	assert.equal(scans, 2);
});

test("inline journeys save once as replayable portable JSON, without player identity or overwrite", async () => {
	const journey = { name: "Menu", steps: [move] };
	const args = { ...identity, journey, savePath: "saved-menu.json" };
	let calls = 0;
	const call = async () => { calls++; return { result: {} }; };
	const saved = await runPlayerJourney(args, testTempDir, undefined, { scan, call });
	assert.equal(saved.success, true);
	assert.deepEqual(JSON.parse(await fs.readFile(String(saved.savedPath), "utf8")), journey);
	assert.equal((await runPlayerJourney(args, testTempDir, undefined, { scan, call })).code, "INVALID_ARGS");
	assert.equal((await runPlayerJourney({ ...args, savePath: "../outside.json" }, testTempDir, undefined, { scan, call })).code, "INVALID_ARGS");
	assert.equal(calls, 1);
	const replay = await runPlayerJourney({ ...identity, journeyPath: "saved-menu.json" }, testTempDir, undefined, { scan, call });
	assert.equal(replay.success, true);
	assert.equal(calls, 2);
});

test("cancel during evidence supersedes the assertion without losing its step", async () => {
	const cancel = new AbortController();
	const call = async (args: PlayerCommandArgs, options?: PlayerToolOptions) => {
		assert.equal(await options?.verify?.identity?.([identity.pid]), null);
		if (args.command === "player_logs") cancel.abort();
		return { result: {} };
	};
	const r = await runPlayerJourney({ ...identity, journey: { name: "menu", steps: [read] } }, testTempDir, cancel.signal, { scan, call });
	assert.equal(r.code, "JOURNEY_CANCELED");
	assert.deepEqual(r.firstFailure, { name: read.name, command: read.command, index: 0 });
});

test("artwork checkpoints preflight the whole replay and retain the failing frame without extra player input", async () => {
	const ref = new PNG({ width: 10, height: 8 });
	for (let i = 0; i < 80; i++) ref.data.writeUInt32BE(i % 5 < 3 ? 255 : 0xe9f0ffff, i * 4);
	const filename = "journey-badge.png";
	await fs.writeFile(path.join(testTempDir, filename), PNG.sync.write(ref));
	const frame = new PNG({ width: 60, height: 30 });
	PNG.bitblt(ref, frame, 0, 0, 10, 8, 41, 5);
	let inputs = 0, captures = 0;
	const call = async (args: PlayerCommandArgs) => {
		if (args.command === "player_input" && args.params?.action !== "status") inputs++;
		if (args.command !== "player_capture") return { result: {} };
		const file = String(args.params?.outputPath);
		await fs.writeFile(file, PNG.sync.write(frame));
		return { result: { outputPath: file, frame: ++captures } };
	};
	const journey = (file: string) => ({ name: "collect", steps: [
		{ ...move, checkpoint: { name: "found", template: { path: filename } } },
		{ ...move, checkpoint: { name: "gone", template: { path: file, expect: "absent" } } }, move,
	] });
	for (const file of ["../wrong.png", "missing.png", "wrong.jpg"]) {
		const invalid = await runPlayerJourney({ ...identity, journey: journey(file) }, testTempDir, undefined, { scan, call });
		assert.equal(invalid.code, "INVALID_ARGS");
	}
	assert.equal(inputs, 0);
	const result = await runPlayerJourney({ ...identity, journey: journey(filename) }, testTempDir, undefined, { scan, call });
	assert.equal(result.code, "JOURNEY_TEMPLATE_MISMATCH");
	assert.equal(inputs, 2);
	assert.equal(captures, 2);
	const steps = result.checkpoints as { template: { status: string; matches: { x: number }[] }; frame: number }[];
	assert.equal(steps[0].template.status, "matched");
	assert.equal(steps[0].template.matches[0].x, 41);
	assert.equal(steps[1].frame, 2);
});

test("visual checkpoints retain successful steps, compare decoded pixels, and stop on the first regression", async () => {
	const pixels = new PNG({ width: 3, height: 2 });
	pixels.data.fill(255);
	const baselinePath = path.join(testTempDir, "menu-baseline.png");
	await fs.writeFile(baselinePath, PNG.sync.write(pixels));
	let captures = 0, inputs = 0;
	const call = async (args: PlayerCommandArgs) => {
		if (args.command !== "player_capture") {
			if (args.command === "player_input" && args.params?.action !== "status") inputs++;
			return { result: {} };
		}
		const file = String(args.params?.outputPath);
		captures++;
		if (captures === 2) pixels.data[0] = 100;
		await fs.writeFile(file, PNG.sync.write(pixels, { filterType: 1 }));
		return { result: { outputPath: file, frame: captures } };
	};
	const journey = { name: "menu", steps: [
		{ ...move, checkpoint: { name: "open", baselinePath } },
		{ ...move, checkpoint: { name: "selected", baselinePath, channelTolerance: 4, maxChangedFraction: 0.1 } }, move,
	] };
	const result = await runPlayerJourney({ ...identity, journey }, testTempDir, undefined, { scan, call });
	assert.equal(result.code, "JOURNEY_VISUAL_MISMATCH");
	assert.equal(inputs, 2);
	assert.deepEqual(result.completed, [move.name]);
	const checks = result.checkpoints as Array<Record<string, unknown>>;
	assert.equal(checks[0].changedPixels, 0);
	assert.equal(checks[1].changedPixels, 1);
	assert.equal(checks[1].observed, 1 / 6);
	assert.equal(checks[1].expected, 0.1);
	const diff = PNG.sync.read(await fs.readFile(String(checks[1].diffPath)));
	assert.equal(diff.data.readUInt32BE(), 0xff00ffff);
	assert.equal(diff.data.readUInt32BE(4), 0);
	assert.ok((await fs.stat(String(checks[1].contactSheetPath))).size > 0);
	assert.equal(PNG.sync.read(await fs.readFile(baselinePath)).data[0], 255);
});

test("layout assertion uses capture-frame query telemetry and reports off-screen bounds", async () => {
	const image = PNG.sync.write(new PNG({ width: 10, height: 10 }));
	const rect = { x: 8, y: 1, width: 3, height: 2 };
	let clickableAtCenter = false;
	const call = async (args: PlayerCommandArgs) => {
		if (args.command !== "player_capture") return { result: {} };
		if (args.params?.telemetry) assert.deepEqual(args.params.telemetry, { command: "player_ui_query", params: { name: "Play", includeHidden: true, limit: 1 } });
		const outputPath = String(args.params?.outputPath);
		await fs.writeFile(outputPath, image);
		return { result: { outputPath, frame: 9, telemetry: { total: 1, elements: [
			{ visible: true, imageRect: rect, clickableAtCenter, blockedBy: clickableAtCenter ? undefined : "Overlay" },
		] } } };
	};
	const journey = { name: "menu", steps: [{ ...move, checkpoint: { name: "play", visibleElement: { name: "Play" } } }] };
	const run = () => runPlayerJourney({ ...identity, journey }, testTempDir, undefined, { scan, call });
	const failed = await run();
	assert.equal(failed.code, "JOURNEY_LAYOUT_MISMATCH");
	assert.deepEqual((failed.checkpoint as { layout: {imageRect: unknown} }).layout.imageRect, rect);
	rect.x = 7;
	assert.equal((await run()).success, true);
	Object.assign(journey.steps[0].checkpoint, { requireClickable: true });
	const blocked = await run();
	assert.equal(blocked.code, "JOURNEY_LAYOUT_MISMATCH");
	assert.equal((blocked.checkpoint as { layout: { blockedBy: string } }).layout.blockedBy, "Overlay");
	clickableAtCenter = true;
	assert.equal((await run()).success, true);
});

test("invalid visual checkpoints fail before a preceding action is sent", async () => {
	const call = async () => assert.fail("must not dispatch");
	for (const checkpoint of [
		{ name: "outside", baselinePath: "../outside.png" },
		{ name: "invalid tolerance", channelTolerance: 2 },
		{ name: "ambiguous selector", visibleElement: {} },
		{ name: "missing selector", requireClickable: true },
	]) {
		const journey = { name: "menu", steps: [move, { ...move, checkpoint }] };
		const result = await runPlayerJourney({ ...identity, journey }, testTempDir, undefined, { scan, call });
		assert.equal(result.code, "INVALID_ARGS");
	}
});

test("a damaged baseline payload fails preflight before any player command", async () => {
	const bytes = PNG.sync.write(new PNG({ width: 3, height: 2 }));
	const idat = bytes.indexOf("IDAT", 33, "ascii");
	assert.ok(idat >= 33);
	bytes[idat + 4] ^= 0xff;
	const baselinePath = path.join(testTempDir, "corrupt-payload.png");
	await fs.writeFile(baselinePath, bytes);
	const journey = { name: "menu", steps: [move, { ...move, checkpoint: { name: "selected", baselinePath } }] };
	let calls = 0;
	const call = async () => { calls++; return { result: {} }; };
	const result = await runPlayerJourney({ ...identity, journey }, testTempDir, undefined, { scan, call });
	assert.equal(calls, 0);
	assert.equal(result.code, "INVALID_ARGS");
	assert.match(String(result.error), /Cannot decode checkpoint baseline.*corrupt-payload/);
});

test("checkpoints sharing a baseline use the pixels accepted before the first input", async () => {
	const bytes = PNG.sync.write(new PNG({ width: 2, height: 2 }));
	const baselinePath = path.join(testTempDir, "shared-before-input.png");
	await fs.writeFile(baselinePath, bytes);
	let mutated = false;
	const call = async (args: PlayerCommandArgs) => {
		if (!mutated) {
			await fs.writeFile(baselinePath, "modified during playback");
			mutated = true;
		}
		if (args.command !== "player_capture") return { result: {} };
		const outputPath = String(args.params?.outputPath);
		await fs.writeFile(outputPath, bytes);
		return { result: { outputPath } };
	};
	const journey = { name: "menu", steps: [
		{ ...move, checkpoint: { name: "one", baselinePath } },
		{ ...move, checkpoint: { name: "two", baselinePath: path.basename(baselinePath) } },
	] };
	const result = await runPlayerJourney({ ...identity, journey }, testTempDir, undefined, { scan, call });
	assert.equal(result.success, true);
	assert.deepEqual((result.checkpoints as Array<{changedPixels: number}>).map(c => c.changedPixels), [0, 0]);
});

test("hidden camera OCR checks only a verified offscreen capture and preserves its source", async () => {
	const offscreen = {camera:"/GoalCamera",width:64,height:64};
	const checkpoint = {name:"sign",offscreen,ocr:{expected:"GOAL",region:[0,0,1,1]}};
	const journey = {name:"hidden",steps:[{...move,checkpoint}]};
	const pixels = PNG.sync.write(new PNG({width:64,height:64}));
	let verified = true, grabs = 0;
	const call = async (args:PlayerCommandArgs) => {
		if (args.command !== "player_capture_offscreen") return {result:{}};
		grabs++;
		assert.equal(args.params?.camera,offscreen.camera);
		const outputPath = String(args.params?.outputPath);
		await fs.writeFile(outputPath,pixels);
		return {result:{outputPath,frame:22,...verified && {source:"offscreen-camera",camera:offscreen.camera,screenOverlaysIncluded:false,
			window:{visible:false},method:"Camera.Render"}}};
	};
	const invoke=()=>runPlayerJourney({...identity,journey},testTempDir,undefined,{scan,call});
	const r=await invoke();
	assert.equal(r.code,"JOURNEY_TEXT_MISMATCH");
	assert.equal(grabs,1);
	assert.match(JSON.stringify(r.checkpoints),/offscreen-camera/);
	assert.match(JSON.stringify(r.checkpoints),/uniform-pixels/);
	verified=false;
	assert.equal((await invoke()).code,"OFFSCREEN_UNVERIFIED");
	const invalid=await runPlayerJourney({...identity,journey:{...journey,steps:[{...move,
		checkpoint:{...checkpoint,visibleElement:{name:"overlay"}}}]}},testTempDir,undefined,{scan,call});
	assert.equal(invalid.success,false);
	assert.equal(grabs,2);
});
