import assert from "node:assert/strict";
import { spawn, type ChildProcess } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { readFile, realpath, writeFile } from "node:fs/promises";
import { dirname, join, relative } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { isDeepStrictEqual } from "node:util";
import { z } from "zod";
import { runPlayAgent } from "../src/play-agent.js";
import { artifactsDirectory } from "../src/player-journey-visual.js";
import { makeLaunchSpec, readyPlayer, resolveLabBuild, type LabBuild } from "../src/playtest-lab-player.js";
import { runReplay } from "../src/replay.js";
import { createWorkflowContext } from "../src/workflow-context.js";

const usage = [
	"node --import tsx scripts/ferry-solo.mts trials <project> <build> [count=100] [first-seed=1]",
	"node --import tsx scripts/ferry-solo.mts invariant <project> <build>",
	"node --import tsx scripts/ferry-solo.mts compare <project> <failing-build> <fixed-build>",
].join("\n");
const [mode, suppliedProject, primary, other, first, ...extra] = process.argv.slice(2);
if (mode === "--help") { console.log(usage); process.exit(0); }
const count = mode === "trials" ? Number(other ?? 100) : 0, firstSeed = Number(first ?? 1);
if (!suppliedProject || !primary || extra.length || (mode === "trials" ? !Number.isInteger(count) || count < 1 || count > 100 ||
	!Number.isInteger(firstSeed) || firstSeed < -2147483648 || firstSeed + count - 1 > 2147483647 :
	mode === "compare" ? !other || other === primary || first !== undefined : mode !== "invariant" || other !== undefined)) {
	console.error(usage); process.exit(2);
}
const project = await realpath(suppliedProject), dir = await artifactsDirectory(project);
const campaign = new AbortController(), group = randomUUID(), context = createWorkflowContext(), started = Date.now();
const allowedActions = ["pick_up", "install_crane", "remove_crane", "walk_dock", "walk_cliff", "install_beacon", "signal_ferry"];
const term = z.object({ key: z.string(), value: z.string() });
const saveSchema = z.object({ format: z.literal(1), mission: z.literal("last_ferry"), fingerprint: z.string().regex(/^[a-f0-9]{64}$/),
	tick: z.int().nonnegative(), sequence: z.int().nonnegative(), values: z.array(term).max(48) });
type Save = z.infer<typeof saveSchema>;
type Row = Record<string, unknown>;
type Peer = Awaited<ReturnType<typeof readyPlayer>>["peer"];
type Live = { peer: Peer; inspect: () => Promise<Save>; play: (opts: Row) => Promise<Row>; call: (name: string, args?: Row) => Promise<unknown> };
const children = new Set<ChildProcess>(), processes: Row[] = [], builds: Record<string, Row> = Object.create(null);
const detail = (e: unknown) => ({ code: typeof e === "object" && e !== null && "code" in e ? String(e.code) : undefined,
	error: String(e instanceof Error ? e.message : e).slice(0, 512) });
const hash = (bytes: Buffer) => createHash("sha256").update(bytes).digest("hex");
const write = (name: string, data: unknown) => writeFile(join(dir, name), JSON.stringify(data, null, 2) + "\n", { flag: "wx", mode: 0o600 });
const readOnlyActions = new Set(["ferry_inspect", "ferry_checkpoint"]);
const required = [...readOnlyActions, "ferry_step", "ferry_restart", "ferry_restore", "ferry_trace"];
const cancel = () => campaign.abort();
const stopOwned = () => { for (const child of children) if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL"); };
process.on("SIGTERM", cancel); process.on("SIGINT", cancel); process.once("exit", stopOwned);

async function buildFor(name: string) {
	const build = await resolveLabBuild(project, name, campaign.signal);
	builds[name] = { executable: relative(project, build.executable), executableSha256: build.sha256, archiveSha256: build.archiveSha256, revision: build.revision };
	return build;
}

async function withPlayer<T>(build: LabBuild, role: string, seed: number, work: (live: Live) => Promise<T>) {
	const signal = AbortSignal.any([campaign.signal, AbortSignal.timeout(180000)]);
	const spec = await makeLaunchSpec(dir, role, seed, group);
	await build.verifyArchive?.(signal);
	const env: NodeJS.ProcessEnv = {};
	for (const name of ["PATH", "SystemRoot", "SystemDrive", "WINDIR", "ComSpec", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "LANG", "LC_ALL"])
		if (process.env[name]) env[name] = process.env[name];
	Object.assign(env, { HOME: spec.profile, USERPROFILE: spec.profile, APPDATA: spec.profile, LOCALAPPDATA: spec.profile,
		XDG_CONFIG_HOME: spec.profile, XDG_DATA_HOME: spec.profile, XDG_CACHE_HOME: spec.profile,
		TEMP: spec.temporary, TMP: spec.temporary, TMPDIR: spec.temporary, UNITY_MCP_LAB_PROFILE: spec.profile,
		UNITY_MCP_LAB_GROUP: group, UNITY_MCP_LAB_SEED: String(seed), UNITY_MCP_LAB_ROLE: role,
		ASTERION_SURVEY_PROFILE: "solo-" + randomUUID().replaceAll("-", "") });
	const child = spawn(build.executable, ["-batchmode", "-nographics", "-mcpPlayerId", spec.label, "-logFile", spec.log],
		{ cwd: dirname(build.executable), env, windowsHide: true, stdio: "ignore" });
	children.add(child);
	let closed = false;
	const done = new Promise<void>(resolve => {
		child.once("exit", resolveExit);
		child.once("close", resolveExit);
		function resolveExit() {
			closed = true;
			children.delete(child);
			resolve();
		}
	});
	child.on("error", () => {});
	const exited = () => closed || child.exitCode !== null || child.signalCode !== null;
	const launch: Row = { role, seed, pid: child.pid, log: relative(dir, spec.log) };
	processes.push(launch);
	try {
		assert(child.pid, "Development player did not start.");
		const { peer, binding } = await readyPlayer({ pid: child.pid, exited, stop: async () => false }, spec, project, Date.now() + 90000, signal);
		launch.processStartedAt = binding.processStartedAt;
		for (const name of mode === "trials" ? ["ferry_inspect", "ferry_step", "ferry_restart"] : required) {
			const command = peer.commands.get(name);
			assert(command?.builtin === false && command.readOnly === readOnlyActions.has(name), "Missing or incorrectly classified " + name);
		}
		const call = (name: string, args: Row = {}) => peer.call(name, args, Date.now() + 12000);
		const inspect = async () => z.object({ success: z.literal(true), save: saveSchema }).parse(await call("ferry_inspect")).save;
		const initial = await inspect();
		assert.equal(initial.sequence, 0, "Expected a new in-memory mission in this private profile.");
		const play = async (opts: Row) => {
			const result = await runPlayAgent({ ...binding, discoveryDirectories: [spec.temporary],
				mode: "mission", adapter: "ferry", allowedActions, timeoutMs: 45000, ...opts }, project, signal, undefined, context);
			if (typeof result.replayPath !== "string") return result;
			const relativeReplayPath = role + "-mission.json";
			await writeFile(join(dir, relativeReplayPath), await readFile(result.replayPath), { flag: "wx", mode: 0o600 });
			return { ...result, relativeReplayPath };
		};
		return await work({ peer, call, inspect, play });
	} finally {
		for (const [stopSignal, waitMs] of [["SIGTERM", 5000], ["SIGKILL", 20000]] as const) {
			if (exited()) break;
			child.kill(stopSignal);
			await Promise.race([done, delay(waitMs, undefined, { ref: false })]);
		}
		let gone = exited() || !child.pid;
		if (!gone && child.pid) {
			try { process.kill(child.pid, 0); }
			catch (error) { gone = (error as NodeJS.ErrnoException).code === "ESRCH"; }
		}
		if (gone) children.delete(child);
		launch.stopped = gone;
		assert(launch.stopped, "Owned player did not exit.");
	}
}

function prefix(result: Row) {
	return { actions: z.array(z.string()).max(64).catch([]).parse(result.actions),
		pending: typeof result.pending === "string" ? result.pending : undefined, replayPath: result.replayPath, relativeReplayPath: result.relativeReplayPath };
}
const policies = ["fast", "cautious", "exploratory"];
async function trials() {
	const rows: Row[] = [], shortest = new Map<string, Row & { length: number }>();
	let build: LabBuild | undefined, setup: ReturnType<typeof detail> | undefined;
	try { context.assertAllowed("unity_player_command"); context.assertAllowed("unity_play_agent"); build = await buildFor(primary); }
	catch (e) { setup = detail(e); }
	for (let i = 0; i < count; i++) {
		const seed = firstSeed + i, policy = policies[i % 3], start = Date.now();
		let result: Row = { outcome: "not_run" }, verdict = "inconclusive";
		if (campaign.signal.aborted) result.error = "Campaign canceled before this seed.";
		else if (!build || setup) Object.assign(result, setup);
		else {
			try {
				await withPlayer(build, "trial" + (i + 1), seed, async live => {
					result = await live.play({ seed, policy, restart: true });
					const route = prefix(result).actions.find(a => a === "walk_dock" || a === "walk_cliff");
					if (result.success === true && result.outcome === "won") {
						const expected = policy === "fast" ? "walk_cliff" : policy === "cautious" ? "walk_dock" : undefined;
						verdict = route && (!expected || route === expected) ? "pass" : "fail";
						if (verdict === "fail") result.error = "Winning route did not satisfy the selected policy.";
					} else if (result.outcome === "stuck" || result.outcome === "diverged") verdict = "fail";
				});
			} catch (e) {
				const diagnosed = detail(e);
				if (diagnosed.code === "BUILD_CHANGED") setup = diagnosed;
				result = { ...result, outcome: result.outcome === "not_run" ? (campaign.signal.aborted ? "canceled" : "interrupted") : result.outcome, ...diagnosed };
				verdict = "inconclusive";
			}
		}
		const evidence = prefix(result);
		const row = { seed, policy, verdict, ...result, elapsedMs: Date.now() - start, observedPrefix: evidence };
		rows.push(row);
		if (verdict !== "pass" && evidence.replayPath) {
			const kind = JSON.stringify([result.fingerprint, result.outcome, result.differences, result.pending, result.error]);
			const length = evidence.actions.length + Number(!!evidence.pending && evidence.actions.at(-1) !== evidence.pending);
			if (!shortest.has(kind) || shortest.get(kind)!.length > length) shortest.set(kind, { seed, policy, length, ...evidence });
		}
		await write("trial-" + (i + 1) + ".json", row);
	}
	const verdict = rows.some(r => r.verdict === "fail") ? "fail" : rows.every(r => r.verdict === "pass") ? "pass" : "inconclusive";
	return { verdict, requested: count, reported: rows.length, rows, shortestObservedFailures: [...shortest.values()] };
}

type Capture = { file: string; relativeFile: string; sha256: string; trace: string; relativeTrace: string; before: Save; path: ReturnType<typeof prefix> };
async function capture(build: LabBuild, lane: string): Promise<Capture> {
	return withPlayer(build, lane + "Capture", 14, async live => {
		z.object({ success: z.literal(true) }).parse(await live.call("ferry_trace", { enabled: true, seed: 14 }));
		const goal = await live.play({ policy: "fast", seed: 14, goal: [{ key: "battery", value: "crane" }] });
		await write(lane + "-approach.json", goal);
		assert.equal(goal.outcome, "goal_reached", "Could not reach the crane checkpoint.");
		const path = prefix(goal);
		assert.deepEqual(path.actions, ["pick_up", "install_crane"]);
		const before = await live.inspect();
		assert.equal(before.values.find(v => v.key === "battery")?.value, "crane");
		const { checkpoint } = z.object({ success: z.literal(true), checkpoint: z.string().min(1).max(65536) }).parse(await live.call("ferry_checkpoint"));
		const file = join(dir, lane + "-original-save.json"), bytes = Buffer.from(checkpoint, "utf8");
		await writeFile(file, bytes, { flag: "wx", mode: 0o400 });
		await write(lane + "-before-save.json", before);
		const { trace } = z.object({ success: z.literal(true), trace: z.object({ rejected: z.literal(0), dropped: z.literal(0) }).passthrough() })
			.parse(await live.call("ferry_trace", { enabled: false }));
		const traceName = lane + "-trace.json";
		await write(traceName, trace);
		assert.deepEqual(await live.inspect(), before, "Mission changed during checkpoint capture.");
		return { file, relativeFile: relative(dir, file), sha256: hash(bytes), trace: join(dir, traceName), relativeTrace: traceName, before, path };
	});
}

async function exactBytes(receipt: Pick<Capture, "file" | "sha256">) {
	const bytes = await readFile(receipt.file);
	assert.equal(hash(bytes), receipt.sha256, "Original checkpoint digest changed.");
	return bytes;
}
function sameSave(a: Save, b: Save) {
	const sort = (s: Save) => ({ ...s, values: [...s.values].sort((x, y) => x.key.localeCompare(y.key)) });
	return isDeepStrictEqual(sort(a), sort(b));
}
type Resume = { verdict: "pass" | "fail"; outcome: string; error?: string; actual?: Save; path?: ReturnType<typeof prefix> };
async function resume(build: LabBuild, record: Capture, lane: string): Promise<Resume> {
	const bytes = await exactBytes(record);
	const text = bytes.toString("utf8");
	return withPlayer(build, lane + "Resume", 14, async live => {
		const initial = await live.inspect();
		assert.equal(initial.fingerprint, record.before.fingerprint, "Rules fingerprint differs from the original capture.");
		let restored: Save;
		try {
			const reply = await live.call("ferry_restore", { checkpoint: text });
			restored = z.object({ success: z.literal(true), save: saveSchema }).parse(reply).save;
		} catch (e) {
			const parsed = saveSchema.safeParse(JSON.parse(text));
			if (!parsed.success || parsed.data.values.some(t => t.key === "battery") || !/missing fact battery/i.test(detail(e).error)) throw e;
			const actual = await live.inspect();
			assert(sameSave(initial, actual), "Rejected checkpoint changed the fresh player's state.");
			return { verdict: "fail", outcome: "missing_battery_restore_rejected", error: detail(e).error, actual };
		}
		const actual = await live.inspect();
		if (!sameSave(record.before, restored) || !sameSave(record.before, actual)) return { verdict: "fail", outcome: "restored_state_differs", actual };
		const finish = await live.play({ policy: "cautious", seed: 14 });
		await write(lane + "-continuation.json", finish);
		const path = prefix(finish);
		if (finish.outcome === "stuck" || finish.outcome === "diverged") return { verdict: "fail", outcome: String(finish.outcome), path, actual };
		assert.equal(finish.outcome, "won", "Continuation ended without a confirmed game verdict.");
		return path.actions.includes("remove_crane") && path.actions.includes("walk_dock") ?
			{ verdict: "pass", outcome: "recovered_battery_and_won", path } : { verdict: "fail", outcome: "required_recovery_route_missing", path };
	});
}

async function invariant(build: LabBuild, lane: string) {
	const record = await capture(build, lane);
	const continuation = await resume(build, record, lane);
	await exactBytes(record);
	const report = { verdict: continuation.verdict, record, continuation };
	await write(lane + "-invariant.json", report);
	return report;
}

async function compare() {
	const bad = await buildFor(primary), fixed = await buildFor(other!);
	assert.notEqual(bad.archiveSha256, fixed.archiveSha256, "The two specified archives have identical content.");
	const first = await invariant(bad, "suspect"), second = await invariant(fixed, "reference");
	if (first.continuation.outcome !== "missing_battery_restore_rejected" || second.verdict !== "pass")
		return { verdict: "fail", outcome: "expected_build_pair_not_reproduced", first, second };
	const diagnosis = await runReplay({ action: "diagnose", replayPath: second.record.trace, comparePath: first.record.trace }, project, campaign.signal);
	await write("trace-comparison.json", diagnosis);
	const difference = z.object({ outcome: z.literal("diverged"), firstDivergence: z.object({ name: z.literal("serialized"),
		fields: z.array(z.object({ field: z.string(), left: z.string().nullable(), right: z.string().nullable() })) }) }).parse(diagnosis);
	assert.deepEqual(difference.firstDivergence.fields, [{ field: "battery", left: "crane", right: null }]);
	assert(sameSave(first.record.before, second.record.before), "Runs did not start from the same crane state.");
	// Work on a separate copy. Only a recorded owner at this exact checkpoint may supply the missing mapping.
	const original = await exactBytes(first.record);
	const candidate = saveSchema.parse(JSON.parse(original.toString("utf8")));
	assert(!candidate.values.some(t => t.key === "battery"), "Expected the original battery field to be absent.");
	const owner = first.record.before.values.find(t => t.key === "battery");
	assert(owner?.value === "crane");
	candidate.values.push({ ...owner });
	assert(sameSave(candidate, first.record.before), "Repair would require changing another value or clock.");
	const fixedBytes = await exactBytes(second.record);
	assert(sameSave(candidate, saveSchema.parse(JSON.parse(fixedBytes.toString("utf8")))), "Repair disagrees with the verified fixed encoding.");
	const copy = Buffer.from(JSON.stringify(candidate), "utf8");
	const patch = { ...first.record, file: join(dir, "repaired-copy.json"), relativeFile: "repaired-copy.json", sha256: hash(copy) };
	await writeFile(patch.file, copy, { flag: "wx", mode: 0o400 });
	const reproduced = await resume(fixed, patch, "repair");
	await exactBytes(first.record); await exactBytes(patch);
	return { verdict: reproduced.verdict, outcome: reproduced.outcome, first, second, firstDivergence: difference.firstDivergence,
		original: { path: first.record.file, relativePath: first.record.relativeFile, sha256: first.record.sha256 },
		repairedCopy: { path: patch.file, relativePath: patch.relativeFile, sha256: patch.sha256 }, reproduced };
}

let result: Row;
try {
	if (mode === "trials") result = await trials();
	else {
		context.assertAllowed("unity_player_command"); context.assertAllowed("unity_play_agent");
		if (mode === "compare") { context.assertAllowed("unity_replay"); result = await compare(); }
		else result = await invariant(await buildFor(primary), "build");
	}
} catch (e) { result = { verdict: "inconclusive", outcome: campaign.signal.aborted ? "canceled" : "interrupted", ...detail(e) }; }
finally {
	process.off("SIGTERM", cancel); process.off("SIGINT", cancel);
	if (!children.size) process.off("exit", stopOwned);
}
await write("solo-report.json", { format: "last-ferry-solo-v1", mode, builds, processes, elapsedMs: Date.now() - started, ...result });
console.log(JSON.stringify({ verdict: result.verdict, outcome: result.outcome, reported: result.reported, reportPath: join(dir, "solo-report.json") }));
process.exitCode = result.verdict === "pass" ? 0 : result.verdict === "fail" ? 1 : 2;
