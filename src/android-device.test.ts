import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { runAndroidDevice } from "./android-device.js";
import { sha256 } from "./project-memory-index.js";
import { testTempDir } from "./test-temp.js";

const pkg = "com.studio.arena";
const serial = "emulator-5554";
const authorized = "List of devices attached\n" + serial + " device product:sdk model:SDK transport_id:5";
const window = (owner: string) => "mCurrentFocus=Window{1abcd u0 " + owner + "/.Main}\n Window #3 Window{1abcd u0 " +
	owner + "/.Main}:\n mDisplayId=0\n Frames: parent=[0,0][100,200] frame=[10,20][110,220]\n";
const timing = (rows: string[]) => ["---PROFILEDATA---", "Flags,IntendedVsync,Vsync,FrameCompleted,", ...rows, "---PROFILEDATA---"].join("\n");

async function fixture() {
	const root = await fs.mkdtemp(path.join(testTempDir, "device-"));
	await fs.mkdir(path.join(root, "ProjectSettings"));
	await fs.mkdir(path.join(root, "Builds"));
	const apk = Buffer.from("PK-TEST-APK");
	await fs.writeFile(path.join(root, "Builds", "test.apk"), apk);
	const manifest = { allowDeviceTesting: true, dedicatedDevices: [serial], packageId: pkg, activity: ".Main",
		apk: { path: "Builds/test.apk", sha256: sha256(apk) } };
	await fs.writeFile(path.join(root, "ProjectSettings", "UnityMCPAndroidDevice.json"), JSON.stringify(manifest));
	const state = { inventory: authorized, installed: true, debug: true, user: "0", focused: pkg, badging: pkg, timings: 0 };
	const calls: { executable: string; args: string[] }[] = [];
	const deps: NonNullable<Parameters<typeof runAndroidDevice>[4]> = {
		tools: async () => ({ adb: "test-adb", aapt: "test-aapt2" }),
		run: async (executable, args) => {
			calls.push({ executable, args });
			if (executable === "test-aapt2") {
				assert.equal(await fs.readFile(args[2], "utf8"), apk.toString());
				return "package: name='" + state.badging + "' versionCode='1'\napplication-debuggable";
			}
			assert.equal(executable, "test-adb");
			if (args.join(" ") === "devices -l") return state.inventory;
			assert.deepEqual(args.slice(0, 2), ["-t", "5"]);
			if (args[2] === "install") return "Success";
			assert.deepEqual(args.slice(2, 4), ["shell", "-T"]);
			const cmd = args.slice(4).join(" ");
			if (cmd === "am get-current-user") return state.user;
			if (cmd.startsWith("pm list packages ")) return state.installed ? "package:" + pkg : "";
			if (cmd.startsWith("dumpsys package ")) return "Packages:\n Package [" + pkg + "] (abc):\n pkgFlags=[ HAS_CODE " + (state.debug ? "DEBUGGABLE" : "") + " ]";
			if (cmd === "dumpsys window -a") return window(state.focused);
			if (cmd.startsWith("dumpsys gfxinfo ")) return timing(state.timings++ ? ["0,1,1,5000001,", "0,10,10,12000010,", "1,20,20,50000020,"] : ["0,1,1,5000001,"]);
			if (cmd.startsWith("dumpsys meminfo ")) return " TOTAL PSS: 24,100    TOTAL RSS: 98,400";
			if (cmd.startsWith("getprop ")) return "test";
			if (cmd.startsWith("am start ")) return "Status: ok";
			if (cmd.startsWith("input touchscreen ")) return "";
			throw new Error("Unexpected command in Android fixture: " + cmd);
		},
	};
	return { root, state, deps, calls };
}
test("verbose window reports bind input to one visible matching app frame", async () => {
	const f = await fixture();
	const frame = "Frames: parent=[0,0][1080,2340] display=[0,0][1080,2340] frame=[0,0][1080,2340] last=[0,0][1080,2340]";
	const header = "Window #11 Window{abc1 u0 " + pkg + "/" + pkg + ".Main}:";
	const dump = "mCurrentFocus=Window{abc1 u0 " + pkg + "/" + pkg + ".Main}\n  " + header +
		"\n mDisplayId=0\n mHaveFrame=true mObscured=false\n " + frame;
	const run = f.deps.run;
	let response = dump;
	f.deps.run = async (exe,args,signal) => args.slice(-3).join(" ") === "dumpsys window -a" ? response : run(exe,args,signal);
	const tap = () => runAndroidDevice({serial,action:"test",steps:[{type:"tap",x:.5,y:.5}]}, f.root, undefined, undefined, f.deps);
	assert.equal((await tap()).success,true);
	assert.ok(f.calls.some(c=>c.args.join(" ").endsWith("touchscreen tap 540 1170")));
	for (response of [dump.replace(frame,""), dump.replace(header,header.replace(pkg,"com.other.app")),
		dump.replace("mObscured=false","mObscured=true"),dump.replace("mHaveFrame=true","mHaveFrame=false"),dump+"\n"+header]) {
		assert.equal((await tap()).success,false);
	}
	assert.equal(f.calls.filter(c=>c.args.includes("touchscreen")).length,1);
});
test("qualified device tests map app-relative gestures and compare only newly measured frames", async () => {
	const f = await fixture();
	const report = await runAndroidDevice({ serial, action: "test", maxP95Ms: 10, steps: [
		{ type: "tap", x: .5, y: .5 }, { type: "swipe", x: .1, y: .1, toX: .9, toY: .9 },
	] }, f.root, undefined, undefined, f.deps);
	assert.equal(report.success, true);
	assert.equal(report.completedGestures, 2);
	assert.equal(report.verdict, "fail");
	assert.equal(report.totalPssKiB, 24100);
	assert.equal(report.frames, 1);
	assert.equal(report.p95Ms, 12);
	assert.ok(f.calls.some(c => c.args.join(" ") === "-t 5 shell -T input touchscreen tap 60 120"));
	assert.ok(f.calls.some(c => c.args.join(" ") === "-t 5 shell -T input touchscreen swipe 20 40 100 200 300"));
	assert.equal(f.calls.filter(c => c.args.includes("window")).length, 4);
	const evidence = await fs.readFile(path.join(f.root, String(report.evidencePath)), "utf8");
	assert.equal(evidence.includes("mCurrentFocus"), false);
});
test("fail closed for incorrect target, unauthorized transport, personal app or foreign focus", async () => {
	const f = await fixture();
	const args = { serial, action: "test", steps: [{ type: "tap", x: .5, y: .5 }] };
	for (const bad of [{ serial: "other" }, { serial: "-s" }, { x: "100;ls" }])
		assert.equal((await runAndroidDevice({ ...args, ...bad }, f.root, undefined, undefined, f.deps)).success, false);
	assert.equal(f.calls.length, 0);
	f.state.inventory = authorized.replace(" device ", " unauthorized ");
	assert.equal((await runAndroidDevice(args, f.root, undefined, undefined, f.deps)).success, false);
	assert.equal(f.calls.length, 1);
	f.state.inventory = authorized;
	f.state.user = "10";
	assert.equal((await runAndroidDevice(args, f.root, undefined, undefined, f.deps)).success, false);
	f.state.user = "0";
	f.state.debug = false;
	assert.equal((await runAndroidDevice(args, f.root, undefined, undefined, f.deps)).success, false);
	f.state.debug = true;
	f.state.focused = "com.android.settings";
	assert.equal((await runAndroidDevice(args, f.root, undefined, undefined, f.deps)).success, false);
	assert.ok(!f.calls.some(c => c.args.includes("input")));
});
test("install inspects a digest-pinned snapshot, requires explicit replacement and rejects package mismatches", async () => {
	const f = await fixture();
	const args = { serial, action: "install" };
	const denied = await runAndroidDevice(args, f.root, undefined, undefined, f.deps);
	assert.match(String(denied.error), /replace:true/);
	assert.ok(!f.calls.some(c => c.args.includes("install")));
	const r = await runAndroidDevice({ ...args, replace: true }, f.root, undefined, undefined, f.deps);
	assert.equal(r.replaced, true);
	const install = f.calls.find(c => c.args.includes("install"))!;
	assert.deepEqual(install.args.slice(0, -1), ["-t", "5", "install", "--user", "0", "-t", "-r"]);
	await assert.rejects(fs.stat(install.args.at(-1)!), /ENOENT/);
	f.state.installed = false;
	for (const replace of [false, true]) {
		f.calls.length = 0;
		const fresh = await runAndroidDevice({ ...args, replace }, f.root, undefined, undefined, f.deps);
		assert.equal(fresh.replaced, false);
		const freshInstall = f.calls.find(c => c.args.includes("install"))!;
		assert.deepEqual(freshInstall.args.slice(0, -1), ["-t", "5", "install", "--user", "0", "-t", "-R"]);
	}
	f.calls.length = 0;
	f.state.badging = "com.studio.other";
	assert.equal((await runAndroidDevice(args, f.root, undefined, undefined, f.deps)).success, false);
	assert.equal(f.calls.length, 1);
	await fs.writeFile(path.join(f.root, "Builds", "test.apk"), "different");
	f.calls.length = 0;
	assert.equal((await runAndroidDevice(args, f.root, undefined, undefined, f.deps)).success, false);
	assert.equal(f.calls.length, 0);
});
const rows = (...ids: number[]) => timing(ids.map(n => "0," + n + "," + n + "," + (n + (n === 2 ? 30000000 : 8000000)) + ","));
test("collect overlapping samples during a single long gesture, deduplicate frames and retain rolled-off values", async () => {
	const f = await fixture(), call = f.deps.run;
	let triggered: (() => void) | undefined, segment = 0;
	f.deps.run = async (exe, args, signal) => {
		if (args.includes("gfxinfo")) {
			segment++;
			if (segment === 3) triggered?.();
			return [rows(1), rows(1, 2), rows(2, 3), rows(3, 4)][Math.min(segment - 1, 3)];
		}
		if (args.includes("swipe")) {
			await new Promise<void>((resolve, reject) => {
				const timeout = setTimeout(() => reject(new Error("No periodic sampling during swipe")), 3000);
				triggered = () => { clearTimeout(timeout); resolve(); };
			});
			return "";
		}
		return call(exe, args, signal);
	};
	const r = await runAndroidDevice({ serial, action: "test", maxP95Ms: 40,
		steps: [{ type: "swipe", x: .2, y: .2, toX: .8, toY: .8, ms: 2000 }] }, f.root, undefined, undefined, f.deps);
	assert.equal(r.frames, 3);
	assert.equal(r.p95Ms, 30);
	assert.equal(r.verdict, "pass");
	assert.deepEqual(r.coverage, { complete: true, samples: 4, gaps: 0, reasons: [] });
});
test("resolve only a trailing in-flight frame from the same window and epoch", async () => {
	const pending = timing(["0,1,1,8000001,", "0,3,3,2,"]);
	for (const [confirmation, expected] of [
		[rows(1,3,4), "pass"], [pending, "inconclusive"], [rows(1,4), "inconclusive"],
		["Window: Other\n" + rows(1,3), "inconclusive"], ["Stats since: 2ns\n" + rows(1,3), "inconclusive"],
	]) {
		const f = await fixture(), call = f.deps.run;
		const samples = [rows(1),pending,confirmation];
		f.deps.run = async (exe,args,signal) => args.includes("gfxinfo") ? samples.shift()! : call(exe,args,signal);
		const r = await runAndroidDevice({serial,action:"test",maxP95Ms:25,steps:[{type:"tap",x:.5,y:.5}]},f.root,undefined,undefined,f.deps);
		assert.equal(r.verdict,expected);
		assert.equal(r.frames,expected==="pass"?1:0);
	}
});
test("passing samples from a lost ring, reset, changed window set or unsupported layout remain inconclusive", async () => {
	const f = await fixture(), call = f.deps.run;
	for (const [before, after] of [
		[rows(1), rows(3, 4)],
		[rows(1), timing(["0,1,1,8000001,", "0,2,2,1,", "0,3,3,8000003,"])],
		["Stats since: 1ns\n" + rows(1), "Stats since: 2ns\n" + rows(1, 3)],
		["Window: A\n" + rows(1) + "\nWindow: B\n" + rows(10), "Window: A\n" + rows(1, 3)],
		[rows(1), rows(1, 3) + "\nWindow: B\nFlags,Unknown,\n0,10,"],
	]) {
		let index = 0;
		f.deps.run = async (exe, args, signal) => args.includes("gfxinfo") ? index++ ? after : before : call(exe, args, signal);
		const result = await runAndroidDevice({ serial, action: "test", maxP95Ms: 50, steps: [{ type: "tap", x: .2, y: .2 }] },
			f.root, undefined, undefined, f.deps);
		assert.equal(result.verdict, "inconclusive");
		assert.equal(result.p95Ms, 8);
		assert.equal((result.coverage as { complete: boolean }).complete, false);
	}
});
test("report empty frame windows, interrupted input and verified activity start accurately", async () => {
	const f = await fixture();
	assert.equal((await runAndroidDevice({ serial, action: "launch" }, f.root, undefined, undefined, f.deps)).success, true);
	assert.equal((await runAndroidDevice({ serial, action: "status" }, f.root, undefined, undefined, f.deps)).installed, true);
	f.state.timings = 1;
	const none = await runAndroidDevice({ serial, action: "test", maxP95Ms: 16, steps: [{ type: "wait", ms: 1 }] }, f.root, undefined, undefined, f.deps);
	assert.equal(none.verdict, "inconclusive");
	assert.equal(none.p95Ms, null);
	const call = f.deps.run;
	f.deps.run = async (exe, args, signal) => { if (args.includes("input")) throw new Error("connection lost"); return call(exe, args, signal); };
	const failed = await runAndroidDevice({ serial, action: "test", steps: [{ type: "tap", x: .2, y: .2 }] }, f.root, undefined, undefined, f.deps);
	assert.equal(failed.attempted, "tap");
	assert.equal(failed.resultKnown, false);
	assert.equal((await runAndroidDevice({ serial, action: "test" }, f.root, AbortSignal.abort(), undefined, f.deps)).code, "CANCELED");
});
