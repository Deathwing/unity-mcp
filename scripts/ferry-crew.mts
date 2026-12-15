import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { createHmac, randomBytes, randomUUID } from "node:crypto";
import { realpath, writeFile } from "node:fs/promises";
import { dirname, join, relative } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { z } from "zod";
import { artifactsDirectory } from "../src/player-journey-visual.js";
import { runFlight } from "../src/flight-recorder.js";
import { makeLaunchSpec, readyPlayer, resolveLabBuild } from "../src/playtest-lab-player.js";

const usage = "node --import tsx scripts/ferry-crew.mts <project> <configured-build> <seats: 2..8> [--flight]";
const argv = process.argv.slice(2);
const recording = argv[3] === "--flight" && argv.length === 4;
if (recording) argv.pop();
if (argv.length === 1 && argv[0] === "--help") { console.log(usage); process.exit(0); }
if (argv.length !== 3 || !/^[2-8]$/.test(argv[2])) throw new Error(usage);
const project = await realpath(argv[0]);
const seats = Number(argv[2]), signalController = new AbortController();
const signal = AbortSignal.any([signalController.signal, AbortSignal.timeout(120000 + seats * 90000)]);
const build = await resolveLabBuild(project, argv[1], signal);
const dir = await artifactsDirectory(project), group = randomUUID(), master = randomBytes(32);
const started = Date.now(), events: Record<string, unknown>[] = [], cleanup: Record<string, unknown>[] = [];
const stateSchema = z.object({ enabled: z.literal(true), ready: z.boolean(), protocol: z.literal(1), session: z.string().nullable().optional(),
	instance: z.string(), seat: z.int(), seats: z.int(), port: z.int(), online: z.int(), revision: z.int(), controller: z.int(), sequence: z.int(),
	battery: z.string(), carrierSeat: z.int().nullable(), fingerprint: z.string(), save: z.string(), pending: z.int(), busy: z.boolean(), transfers: z.int(), moves: z.int(), duplicates: z.int() });
type State = z.infer<typeof stateSchema>;
type Peer = Awaited<ReturnType<typeof readyPlayer>>["peer"];
const peers: Peer[] = [];
const folders: string[] = [], sessions: string[] = [];
const timelines: Record<string,string> = {};
let comparison: Record<string,unknown> | undefined;
async function flight(seat: number, action: string, extra: Record<string,unknown> = {}) {
	const {pid,processStartedAt} = peers[seat].identity;
	const response = await runFlight({ action, pid, processStartedAt, discoveryDirectories:[folders[seat]],
		...(sessions[seat] && {session:sessions[seat]}), ...extra },project,signal);
	assert.equal(response.success,true,JSON.stringify(response).slice(0,512));
	return response;
}
const owned: { child: ChildProcess; done: Promise<void>; exited: () => boolean }[] = [];
const leases: { seat: number; channel: string; lease: string }[] = [];
const snapshots: { phase: string; revision: number; controller: number; sequence: number; battery: string; elapsedMs: number }[] = [];
const interrupt = () => signalController.abort();
const killOwned = () => { for (const p of owned) if (!p.exited()) p.child.kill("SIGKILL"); };
process.on("SIGINT", interrupt); process.on("SIGTERM", interrupt); process.once("exit", killOwned);

async function launch(seat: number, port: number) {
	const readyStart = Date.now();
	const role = seat ? "crew" + seat : "captain";
	const spec = await makeLaunchSpec(dir, role, 14, group);
	await build.verifyArchive?.(signal);
	const env: NodeJS.ProcessEnv = {};
	for (const name of ["PATH", "SystemRoot", "SystemDrive", "WINDIR", "ComSpec", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "LANG", "LC_ALL"])
		if (process.env[name]) env[name] = process.env[name];
	Object.assign(env, { HOME: spec.profile, USERPROFILE: spec.profile, APPDATA: spec.profile, LOCALAPPDATA: spec.profile,
		XDG_CONFIG_HOME: spec.profile, XDG_DATA_HOME: spec.profile, XDG_CACHE_HOME: spec.profile,
		TEMP: spec.temporary, TMP: spec.temporary, TMPDIR: spec.temporary, UNITY_MCP_LAB_PROFILE: spec.profile, UNITY_MCP_LAB_ROLE: role,
		UNITY_MCP_LAB_SEED: "14", UNITY_MCP_LAB_GROUP: group, ASTERION_SURVEY_PROFILE: "crew-" + group.slice(0, 8) + "-" + seat });
	if (seat) env.FERRY_CREW_SEAT_KEY = createHmac("sha256", master).update("last-ferry/crew/v1/seat/" + seat).digest("base64");
	else env.FERRY_CREW_HOST_KEY = master.toString("base64");
	const flags = seat ? ["-ferryCrewJoin", "127.0.0.1:" + port, "-ferryCrewSeat", String(seat)] : ["-ferryCrewHost", "0"];
	const child = spawn(build.executable, ["-batchmode", "-nographics", "-mcpPlayerId", spec.label, "-logFile", spec.log,
		"-ferryCrewBind", "127.0.0.1", "-ferryCrewSeats", String(seats), ...flags], { cwd: dirname(build.executable), env, windowsHide: true, stdio: "ignore" });
	let closed = false;
	const done = new Promise<void>(resolve => {
		const finished = () => { closed = true; resolve(); };
		child.once("exit", finished);
		child.once("close", finished);
	});
	child.on("error", () => {});
	const exited = () => closed || child.exitCode !== null || child.signalCode !== null;
	owned.push({ child, done, exited });
	assert(child.pid, "Development player did not start");
	const { peer } = await readyPlayer({ pid: child.pid, exited, stop: async () => false }, spec, project, Date.now() + 90000, signal);
	peers.push(peer);
	folders.push(spec.temporary);
	events.push({ role, seat, pid: child.pid, processStartedAt: peer.identity.processStartedAt, readyMs: Date.now() - readyStart, log: relative(dir, spec.log) });
}
const call = (seat: number, command: string, args: Record<string, unknown> = {}) => peers[seat].call(command, args, Date.now() + 12000);
const status = async (seat: number) => stateSchema.parse(await call(seat, "ferry_crew_status"));
async function wait<T>(label: string, read: () => Promise<T>, check: (v: T) => boolean, ms = 30000) {
	const end = Date.now() + ms;
	do {
		signal.throwIfAborted();
		const value = await read();
		if (check(value)) return value;
		await delay(120, undefined, { signal });
	} while (Date.now() < end);
	throw new Error("Timed out waiting for " + label);
}
async function converge(phase: string, revision: number, controller: number, battery: string) {
	const states = await wait(phase, () => Promise.all(peers.map((_, i) => status(i))), rows => rows.every((s, seat) =>
		s.ready && s.seat === seat && s.online === (1 << seats) - 1 && s.revision === revision && s.pending === 0 && !s.busy &&
		s.controller === controller && s.battery === battery && s.carrierSeat === (battery === "pack" ? controller : null) &&
		s.session === rows[0].session && s.fingerprint === rows[0].fingerprint &&
		s.save === rows[0].save && s.transfers === rows[0].transfers && s.moves === rows[0].moves));
	assert.equal(new Set(states.map(s => s.instance)).size, seats);
	const save = JSON.parse(states[0].save);
	assert.deepEqual(save.values.filter((f: { key: string }) => f.key === "battery"), [{ key: "battery", value: battery }]);
	snapshots.push({ phase, revision, controller, sequence: save.sequence, battery, elapsedMs: Date.now() - started });
	return states;
}
function guard(s: State) { return { session: s.session, revision: s.revision, fingerprint: s.fingerprint }; }
const submitted = (reply: unknown) => z.object({ submitted: z.boolean() }).parse(reply).submitted;
async function move(seat: number, action: string) {
	const before = await status(seat);
	assert(submitted(await call(seat, "ferry_crew_order", { ...guard(before), action })), "Rejected action " + action);
}
async function pass(from: number, to: number) {
	const before = await status(from);
	assert(submitted(await call(from, "ferry_crew_pass", { ...guard(before), seat: to })), "Rejected handoff from " + from + " to " + to);
}
async function impair(seat: number, channel: string, settings: Record<string, number>) {
	const lease = randomBytes(16).toString("hex");
	await call(seat, "player_network", { channel, action: "apply", lease, durationMs: 20000, seed: 1417, ...settings });
	leases.push({ seat, channel, lease });
}
let impairment: unknown, fault: string | undefined, verifiedSeats = 0;
try {
	await launch(0, 0);
	const captain = await wait("captain", () => status(0), s => s.ready && s.port > 0);
	assert.deepEqual(await call(0, "ferry_crew_check_envelope"), { passed: true });
	for (let seat = 1; seat < seats; seat++) await launch(seat, captain.port);
	const joined = await converge("authenticated seats", 0, 0, "store");
	verifiedSeats = joined.length;
	if (recording) {
		for (let seat=0;seat<seats;seat++) {
			const start = await flight(seat,"start",{ options:{preSeconds:120,postSeconds:0,triggerOnError:false,persist:seat===1} });
			assert.ok(typeof start.session === "string");
			sessions.push(start.session);
			if (seat===1) assert.ok(start.checkpoint,"Rebuild the development player with disk recording enabled.");
		}
	}
	assert.equal(submitted(await call(0, "ferry_crew_order", { ...guard(joined[0]), fingerprint: "wrong-rules", action: "pick_up" })), false);
	assert.equal(submitted(await call(0, "ferry_crew_order", { ...guard(joined[0]), revision: -1, action: "pick_up" })), false);
	assert.equal(submitted(await call(1, "ferry_crew_order", { ...guard(joined[1]), action: "pick_up" })), false);
	await move(0, "pick_up");
	const carrying = await converge("cell collected", 1, 0, "pack");
	assert.equal(submitted(await call(0, "ferry_crew_pass", { ...guard(carrying[0]), seat: seats })), false);
	await pass(0, 1);
	await converge("guest holds cell controls", 2, 1, "pack");
	await impair(1, "ferry_up", { latencyMs: 90, jitterMs: 65, lossPercent: 35 });
	await impair(0, "ferry_down_1", { latencyMs: 100, jitterMs: 75, lossPercent: 20, disconnectMs: 3500 });
	await pass(1, 0);
	await wait("captain committed handoff", () => status(0), s => s.revision === 3 && s.controller === 0);
	const blackout = z.object({ connected: z.boolean() }).parse(await call(0, "player_network_status", { channel: "ferry_down_1" }));
	assert.equal(blackout.connected, false, "Handoff must commit while receipts are disconnected");
	assert((await status(1)).pending > 0, "Guest must retain its unacknowledged handoff");
	const recovered = await converge("handoff recovered", 3, 0, "pack");
	assert.equal(recovered[0].transfers, 2);
	assert(recovered[0].duplicates > 0, "Expected at least one retransmitted order");
	const down = z.object({ disconnectedDrops: z.int(), delivered: z.int(), lost: z.int() }).parse(await call(0, "player_network_status", { channel: "ferry_down_1" }));
	const up = z.object({ lost: z.int(), delivered: z.int() }).parse(await call(1, "player_network_status", { channel: "ferry_up" }));
	assert(down.disconnectedDrops > 0 && up.lost > 0 && up.delivered > 0);
	impairment = { down, up, repeatedRequests: recovered[0].duplicates, committedDuringDisconnect: true };
	for (const l of leases) await call(l.seat, "player_network", { ...l, action: "restore" });
	leases.length = 0;
	await move(0, "install_crane"); await converge("crane socket", 4, 0, "crane");
	await move(0, "remove_crane"); await converge("cell recovered", 5, 0, "pack");
	let revision = 5;
	for (let i = 1; i < seats; i++) { await pass(i - 1, i); await converge("handed to seat " + i, ++revision, i, "pack"); }
	const last = seats - 1;
	await move(last, "walk_dock"); await converge("dock crossing", ++revision, last, "pack");
	await move(last, "install_beacon"); await converge("beacon socket", ++revision, last, "beacon");
	await move(last, "signal_ferry"); const won = await converge("ferry home", ++revision, last, "beacon");
	assert.equal(won[0].moves, 6);
	assert.equal(won[0].transfers, seats + 1);
	if (recording) {
		for (let seat=0;seat<seats;seat++) {
			if (seat === 1) continue;
			await flight(seat,"stop");
			const result = await flight(seat,"export");
			timelines[seat ? "crew"+seat : "captain"] = String(result.timelinePath);
		}
		// Interrupt only the guest we launched. It must have no opportunity to
		// answer a stop/export call, and the final handoff must be on disk.
		const marker = await flight(1,"marker",{label:"Mission complete"});
		await wait("guest disk checkpoint", () => flight(1,"status"), state => {
			const checkpoint = z.object({savedThrough:z.int(),error:z.string().nullable()}).parse(state.checkpoint);
			assert.equal(checkpoint.error,null);
			return checkpoint.savedThrough >= Number(marker.lastSeq);
		});
		const guest = owned[1];
		assert.ok(!guest.exited() && guest.child.kill("SIGKILL"));
		await Promise.race([guest.done,delay(15000,undefined,{ref:false})]);
		assert.ok(guest.exited());
		const recovered = await flight(1,"recover");
		assert.equal(recovered.originalState,"recording");
		timelines.crew1 = String(recovered.timelinePath);
		comparison = await runFlight({action:"compare",timelines,fromTick:1,throughTick:revision},project,signal);
		assert.equal(comparison.status,"agreed",JSON.stringify(comparison).slice(0,768));
		assert.equal(comparison.compared,revision);
	}
	assert(JSON.parse(won[0].save).values.some((f: { key: string; value: string }) => f.key === "ferry" && f.value === "home"));
} catch (e) { fault = String((e as Error).message); }
finally {
	await Promise.allSettled(leases.map(l => call(l.seat, "player_network", { ...l, action: "restore" })));
	await Promise.all(owned.map(async p => {
		for (const [stopSignal, waitMs] of [["SIGTERM", 5000], ["SIGKILL", 20000]] as const) {
			if (p.exited()) break;
			p.child.kill(stopSignal);
			await Promise.race([p.done, delay(waitMs, undefined, { ref: false })]);
		}
		const pid = p.child.pid;
		let stopped = p.exited() || !pid;
		if (!stopped && pid) {
			try { process.kill(pid, 0); }
			catch (error) { stopped = (error as NodeJS.ErrnoException).code === "ESRCH"; }
		}
		cleanup.push({ pid, stopped });
	}));
	if (cleanup.some(p => !p.stopped)) fault ??= "A launched player did not exit.";
	process.off("SIGTERM", interrupt); process.off("SIGINT", interrupt);
	if (cleanup.every(p => p.stopped)) process.off("exit", killOwned);
}
const report = { format: "last-ferry-crew-v1", correctness: fault ? "failed" : "passed", fault,
	capacity: { requested: seats, authenticatedPlayerProcesses: verifiedSeats }, build: argv[1], executableSha256: build.sha256,
	archiveSha256: build.archiveSha256, revision: build.revision, platform: process.platform, elapsedMs: Date.now() - started,
	players: events, snapshots, impairment, cleanup, ...(recording && { timelines, comparison }) };
const reportPath = join(dir, "crew-report.json");
await writeFile(reportPath, JSON.stringify(report, null, 2), { flag: "wx", mode: 0o600 });
console.log(JSON.stringify({ correctness: report.correctness, capacity: report.capacity, reportPath, fault }));
if (fault) process.exitCode = 1;
