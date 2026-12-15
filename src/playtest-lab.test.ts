import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { PNG } from "pngjs";
import { testTempDir } from "./test-temp.js";
import { sha256 } from "./project-memory-index.js";
import { labVerdict, runPlaytestLab } from "./playtest-lab.js";
import { launchPlayer, readyPlayer, resolveLabBuild, type LaunchSpec, type OwnedPlayer } from "./playtest-lab-player.js";
import { startFailureClip } from "./playtest-lab-video.js";
import { assertionDigest, type Obj, type PlayerDeps } from "./player-scenario.js";
import { createWorkflowContext } from "./workflow-context.js";

async function fixture() {
	// Match the normal entry point when macOS exposes TMPDIR via /var → /private/var.
	const root = await fs.realpath(await fs.mkdtemp(path.join(testTempDir, "lab-")));
	await fs.writeFile(path.join(root, "match.json"), JSON.stringify({ name: "Match", steps: [
		{ name: "Health", command: "health", expect: [{ path: "hp", min: 1 }] },
	] }));
	const specs: LaunchSpec[] = [];
	const stopped: number[] = [];
	const calls: Obj[] = [];
	const resets: Obj[] = [];
	const deps: NonNullable<Parameters<typeof runPlaytestLab>[4]> = {
		build: async () => ({ executable: "", sha256: "1".repeat(64), resetCommand: "lab_reset" }),
		launch: (_build, spec) => {
			specs.push(spec);
			const pid = specs.length;
			return { pid, exited: () => false, stop: async () => { stopped.push(pid); return true; } };
		},
		ready: async (child, spec) => {
			const binding = { pid: child.pid, processStartedAt: "now" };
			return { binding, peer: { identity: { ...binding, playerId: spec.label }, commands: new Map([
				["lab_reset", { name: "lab_reset", builtin: false }],
			]), call: async (_name, args) => { resets.push(args); return { ready: true }; },
			capture: async () => ({ outputPath: "", frame: 1 }) } };
		},
		scenario: async args => { calls.push(args); return { success: true }; },
	};
	return { root, specs, stops: stopped, resets, calls, deps };
}
const args = { build: "alpha", scenarioPath: "match.json", failureVideo: false };

test("launches fresh role groups and seeds, hands over the exact bindings and records every outcome", async () => {
	const f = await fixture();
	const r = await runPlaytestLab({ ...args, roles: ["host", "guest"], trials: 2, seed: 11, checkpoint: "gate" }, f.root, undefined, undefined, f.deps);
	assert.equal(r.verdict, "pass");
	assert.deepEqual(f.stops, [1, 2, 3, 4]);
	assert.deepEqual(f.resets.map(x => [x.role, x.seed, x.checkpoint]), [
		["host", 11, "gate"], ["guest", 11, "gate"], ["host", 12, "gate"], ["guest", 12, "gate"],
	]);
	assert.equal(new Set(f.specs.map(s => s.profile)).size, 4);
	assert.equal(new Set(f.specs.map(s => s.group)).size, 2);
	assert.equal(new Set(f.specs.map(s => s.label)).size, 4);
	assert.deepEqual(f.calls[1].players, { host: { pid: 3, processStartedAt: "now" }, guest: { pid: 4, processStartedAt: "now" } });
	assert.deepEqual(f.calls[1].discoveryDirectories, f.specs.slice(2).map(s => s.temporary));
	const summary = JSON.parse(await fs.readFile(path.join(f.root, String(r.evidencePath)), "utf8"));
	assert.equal(summary.format, "unity-mcp.playtest-lab.v1");
	assert.match(summary.contract, /^[0-9a-f]{64}$/);
	const trial = JSON.parse(await fs.readFile(path.join(f.root, summary.trials[0].reportPath), "utf8"));
	assert.deepEqual(trial.stopped, { host: true, guest: true });
	assert.equal(trial.roles[1].log, f.specs[1].log);
});
test("different assertion paths remain mixed when oversized observations need a preview", async () => {
	const f = await fixture();
	let n = 0;
	f.deps.scenario = async () => ({
		success: false, code: "SCENARIO_DIVERGED", firstFailure: {
			index: 0, command: "health", difference: { truncated: true, preview: "x".repeat(2048) },
			assertionDigest: assertionDigest([{ role: "player", expected: { path: ++n === 1 ? "hp" : "stamina" } }]),
		},
	});
	const result = await runPlaytestLab({ ...args, trials: 2 }, f.root, undefined, undefined, f.deps);
	assert.equal(result.verdict, "mixed");
});

test("mixed trial assertions and infrastructure failures stay distinguishable", async () => {
	const f = await fixture();
	let n = 0;
	f.deps.scenario = async () => ++n === 1 ? { success: true } : {
		success: false, code: "SCENARIO_DIVERGED", firstFailure: { index: 0, command: "health", difference: [{ path: "hp" }] },
	};
	const r = await runPlaytestLab({ ...args, trials: 3 }, f.root, undefined, undefined, f.deps);
	assert.equal(r.verdict, "mixed");
	assert.deepEqual(r.counts, { pass: 1, fail: 2, inconclusive: 0 });
	assert.equal((r.firstFailure as Obj).seed, 2);
	assert.equal(labVerdict([{ verdict: "fail", signature: "x" }, { verdict: "fail", signature: "y" }], 2), "mixed");
	f.deps.ready = async () => { throw new Error("handshake refused"); };
	const failed = await runPlaytestLab({ ...args, trials: 3, roles: ["host", "guest"] }, f.root, undefined, undefined, f.deps);
	assert.equal(failed.verdict, "inconclusive");
	assert.equal(failed.completed, 1);
	assert.deepEqual(f.stops, [1, 2, 3, 4, 5]);
});
test("release partial launches, handle cancellation and flag unsuccessful child cleanup", async () => {
	const f = await fixture();
	const launch = f.deps.launch;
	f.deps.launch = (b, s) => { if (s.role === "guest") throw new Error("unavailable"); return launch(b, s); };
	const r = await runPlaytestLab({ ...args, roles: ["host", "guest"] }, f.root, undefined, undefined, f.deps);
	assert.deepEqual(f.stops, [1]);
	assert.equal(r.verdict, "inconclusive");
	const ctrl = new AbortController();
	f.deps.launch = launch;
	f.deps.ready = async () => { ctrl.abort(); throw new Error(); };
	const canceled = await runPlaytestLab(args, f.root, ctrl.signal, undefined, f.deps);
	assert.deepEqual(f.stops, [1, 2]);
	assert.equal(canceled.code, "CANCELED");
	const g = await fixture();
	g.deps.launch = () => ({ pid: 100, exited: () => false, stop: async () => false });
	assert.equal((await runPlaytestLab(args, g.root, undefined, undefined, g.deps)).code, "CLEANUP_INCOMPLETE");
});
test("reject disabled commands, ambiguous roles and indirect executable paths before launch", async () => {
	const f = await fixture();
	const blocked = createWorkflowContext(new Set(["unity_player_command"]));
	assert.equal((await runPlaytestLab(args, f.root, undefined, blocked, f.deps)).code, "TOOL_DISABLED");
	assert.equal((await runPlaytestLab({ ...args, roles: ["a", "a"] }, f.root, undefined, undefined, f.deps)).success, false);
	assert.equal((await runPlaytestLab({ ...args, executable: "bad" }, f.root, undefined, undefined, f.deps)).success, false);
	assert.equal(f.specs.length, 0);
});
test("verify the trusted manifest opt-in, Unity layout, native signature and SHA-256 without launching", async () => {
	const f = await fixture();
	const signal = new AbortController().signal;
	await assert.rejects(resolveLabBuild(f.root, "alpha", signal), /valid ProjectSettings/);
	const name = process.platform === "win32" ? "Game.exe" : process.platform === "linux" ? "Game.x86_64" : "Game";
	const directory = process.platform === "darwin" ? "Builds/Game.app/Contents/MacOS" : "Builds/Game";
	const exe = directory + "/" + name;
	const data = process.platform === "darwin" ? "Builds/Game.app/Contents/Resources/Data" : directory + "/Game_Data";
	const header = Buffer.from(process.platform === "win32" ? "4d5a0000" : process.platform === "linux" ? "7f454c46" : "feedfacf", "hex");
	await fs.mkdir(path.join(f.root, "ProjectSettings"));
	await fs.mkdir(path.join(f.root, directory), { recursive: true });
	await fs.mkdir(path.join(f.root, data), { recursive: true });
	await fs.writeFile(path.join(f.root, data, "globalgamemanagers"), "fixture");
	await fs.writeFile(path.join(f.root, exe), header);
	const manifest = path.join(f.root, "ProjectSettings", "UnityMCPPlaytestLab.json");
	const config = (executable: string, hash = sha256(header)) => fs.writeFile(manifest, JSON.stringify({
		allowLaunch: true, profileAware: true, builds: { alpha: { executable, sha256: hash } },
	}));
	await config(exe);
	const pinned = await resolveLabBuild(f.root, "alpha", signal);
	assert.equal(pinned.executable, path.join(f.root, exe));
	const print = await runPlaytestLab({ build: "alpha", fingerprintOnly: true }, f.root);
	assert.equal(print.launched, false);
	assert.equal(print.archiveSha256, pinned.archiveSha256);
	assert.match(pinned.archiveSha256!, /^[0-9a-f]{64}$/);
	await fs.writeFile(path.join(f.root, data, "globalgamemanagers"), "different build data");
	await assert.rejects(pinned.verifyArchive!(signal), /changed/);
	const changed = await resolveLabBuild(f.root, "alpha", signal);
	assert.equal(changed.sha256, pinned.sha256);
	assert.notEqual(changed.archiveSha256, pinned.archiveSha256);
	await fs.writeFile(manifest, JSON.stringify({
		allowLaunch: true, profileAware: true, builds: { alpha: { executable: exe, sha256: pinned.sha256, archiveSha256: pinned.archiveSha256 } },
	}));
	await assert.rejects(resolveLabBuild(f.root, "alpha", signal), /Archive SHA-256/);
	await config(exe, "0".repeat(64));
	await assert.rejects(resolveLabBuild(f.root, "alpha", signal), /SHA-256/);
	await config("../outside.exe");
	await assert.rejects(resolveLabBuild(f.root, "alpha", signal), /relative/);
	await config(exe);
	await fs.writeFile(path.join(f.root, exe), "#!/bin/sh");
	await assert.rejects(resolveLabBuild(f.root, "alpha", signal), /native/);
	assert.throws(() => launchPlayer(pinned, { role: "player", profile: f.root, temporary: f.root, log: "", label: "", seed: 1, group: "" }), /changed/);
});
test("require the launched label in both private discovery and the authenticated welcome", async () => {
	const f = await fixture();
	const child: OwnedPlayer = { pid: 42, exited: () => false, stop: async () => true };
	const spec: LaunchSpec = { role: "player", seed: 1, group: "trial", profile: f.root, log: "", temporary: "private", label: "lab-id" };
	const seen: unknown[] = [];
	const deps: PlayerDeps = { scan: dirs => {
		seen.push(dirs);
		return [{ pid: 42, playerId: "lab-id", token: "secret", processStartedAt: "now", port: 33600 }];
	}, hello: async () => ({ playerId: "foreign" }), call: async () => { throw new Error("unexpected command"); } };
	await assert.rejects(readyPlayer(child, spec, f.root, Date.now() + 1000, new AbortController().signal, deps), /Authenticated player/);
	assert.deepEqual(seen, [["private"], ["private"]]);
});
test("show only fully authenticated windows before render-dependent scenarios start", async () => {
	const f = await fixture();
	const calls: string[] = [];
	const spawn = f.deps.launch, ready = f.deps.ready;
	f.deps.launch = (b, s) => ({ ...spawn(b, s), showWithoutFocus: async () => { calls.push("show " + s.role); } });
	f.deps.ready = async (...params) => { calls.push("ready " + params[1].role); return ready(...params); };
	f.deps.scenario = async () => { calls.push("scenario"); return { success: true }; };
	await fs.writeFile(path.join(f.root, "match.json"), JSON.stringify({ name: "Match", steps: [{ name: "Screenshot", command: "health", capture: true }] }));
	const r = await runPlaytestLab({ ...args, roles: ["host", "guest"] }, f.root, undefined, undefined, f.deps);
	assert.equal(r.verdict, "pass");
	assert.deepEqual(calls, ["ready host", "ready guest", "show host", "show guest", "scenario"]);
	calls.length = 0;
	f.deps.ready = async () => { throw new Error("Unverified"); };
	await runPlaytestLab(args, f.root, undefined, undefined, f.deps);
	assert.deepEqual(calls, []);
});
test("bounded failure movie keeps real capture pixels and records timing without an encoder", async () => {
	const f = await fixture();
	const png = new PNG({ width: 2, height: 2 });
	png.data.fill(255);
	const reply = { image: PNG.sync.write(png).toString("base64") };
	const finish = startFailureClip(async () => reply, f.root, Date.now() + 3000, new AbortController().signal);
	const movie = await finish(true);
	assert.equal(movie?.frames, 2);
	assert.equal(movie?.postFailureFrames, 1);
	const data = await fs.readFile(String(movie!.videoPath));
	assert.match(data.toString("ascii", 0, 50), /^YUV4MPEG2 W2 H2 F1000:\d+ Ip A1:1 C444\nFRAME/);
	assert.equal(data.at(-1), 128);
});
