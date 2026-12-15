import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { Script, type Context, type RunningScriptOptions } from "node:vm";
import {
	checkCursor,
	chooseEditorLog,
	classifyLogLine,
	compileSection,
	crashSection,
	createBoundedLineMatcher,
	parseLogProject,
	parseLogRedirect,
	probeLogFile,
	summarizeCrash,
	type LogProbe,
	lineMeetsLevel,
	defaultEditorLogPath,
	isStackTraceLine,
	parseCommandLineArgs,
	parseEditorProcess,
	parseMacUnityProcesses,
	previousLogPath,
	readFlagValue,
	reloadSection,
	runEditorLogTool,
	type EditorProcessInfo,
} from "./editor-log.js";

type Result = Record<string, unknown>;

function withTempDir(fn: (dir: string) => Promise<void>): Promise<void> {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-editor-log-"));
	return fn(dir).finally(() => fs.rmSync(dir, { recursive: true, force: true }));
}

/** Calls the tool against an explicit log file (no process lookup). */
async function call(logPath: string, args: Result): Promise<Result> {
	return (await runEditorLogTool({ path: logPath, ...args }, { resolveScope: () => ({}) })) as Result;
}

test("tail returns the last lines, strips CR, shows a half-written line but keeps the cursor before it", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, "one\r\ntwo\r\nthree\r\nfour\r\nhalf-writ");
		const r = await call(log, { action: "tail", lines: 3 });
		assert.equal(r.text, "three\nfour\nhalf-writ");
		assert.equal(r.offset, Buffer.byteLength("one\r\ntwo\r\nthree\r\nfour\r\n"));
		assert.equal((r.log as Result).source, "argument");

		fs.appendFileSync(log, "ten\nfive\n");
		const next = await call(log, { action: "since", cursor: r.cursor });
		assert.equal(next.text, "half-written\nfive", "the completed line is returned whole");
		assert.equal(next.reset, undefined);
	});
});

test("since follows appends with no loss or duplication, and holds back a partial line", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, "boot 1\nboot 2\n");
		const first = await call(log, { action: "tail", lines: 10 });
		assert.equal(first.text, "boot 1\nboot 2");

		const empty = await call(log, { action: "since", cursor: first.cursor });
		assert.equal(empty.text, "");
		assert.equal(empty.cursor, first.cursor, "nothing new: same cursor");

		fs.appendFileSync(log, "a\nb\npart");
		const second = await call(log, { action: "since", cursor: first.cursor });
		assert.equal(second.text, "a\nb");
		assert.equal(second.partialLine, "part");
		assert.equal(second.more, false);

		fs.appendFileSync(log, "ial\nc\n");
		const third = await call(log, { action: "since", cursor: second.cursor });
		assert.equal(third.text, "partial\nc");
		assert.equal(third.partialLine, undefined);

		// A bare byte offset is accepted too.
		const byOffset = await call(log, { action: "since", cursor: String(second.offset) });
		assert.equal(byOffset.text, "partial\nc");
		// cursor alone implies since.
		const implied = await call(log, { cursor: third.cursor });
		assert.equal(implied.action, "since");
	});
});

test("since resets when the log is truncated or replaced by a new editor session", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, `${"old session line\n".repeat(50)}`);
		const before = await call(log, { action: "tail", lines: 1 });

		fs.writeFileSync(log, "new session\n");
		const truncated = await call(log, { action: "since", cursor: before.cursor });
		assert.equal(truncated.reset, true);
		assert.equal(truncated.resetReason, "truncated");
		assert.equal(truncated.text, "new session");

		// Editor restart: Editor.log → Editor-prev.log, a fresh (longer) Editor.log.
		fs.writeFileSync(log, `${"session A\n".repeat(20)}`);
		const a = await call(log, { action: "tail", lines: 1 });
		fs.renameSync(log, previousLogPath(log));
		fs.writeFileSync(log, `${"session B, much longer than A\n".repeat(40)}`);
		const rotated = await call(log, { action: "since", cursor: a.cursor });
		assert.equal(rotated.reset, true);
		assert.ok(["rotated", "rewritten"].includes(String(rotated.resetReason)), String(rotated.resetReason));
		assert.ok(String(rotated.text).startsWith("session B"));

		// The previous session is still one flag away.
		const prev = await runEditorLogTool({ path: log, previous: true, lines: 1 }, { resolveScope: () => ({}) }) as Result;
		assert.equal(prev.text, "session A");
		assert.equal((prev.log as Result).previous, true);
	});
});

test("since with maxChars pages through a burst without losing lines", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, "start\n");
		const start = await call(log, { action: "tail", lines: 1 });
		const lines = Array.from({ length: 300 }, (_, i) => `line ${String(i).padStart(3, "0")} ${"x".repeat(20)}`);
		fs.appendFileSync(log, `${lines.join("\n")}\n`);
		const seen: string[] = [];
		let cursor = start.cursor;
		for (let page = 0; page < 50; page += 1) {
			const r = await call(log, { action: "since", cursor, maxChars: 1000 });
			if (r.text !== "") seen.push(...String(r.text).split("\n"));
			cursor = r.cursor;
			if (r.more === false) break;
		}
		assert.deepEqual(seen, lines);
	});
});

test("cursor from another file is rejected; checkCursor validates formats", async () => {
	await withTempDir(async (dir) => {
		const a = path.join(dir, "a.log");
		const b = path.join(dir, "b.log");
		fs.writeFileSync(a, "x\n");
		fs.writeFileSync(b, "y\n");
		const fromA = await call(a, { action: "tail" });
		const onB = await call(b, { action: "since", cursor: fromA.cursor });
		assert.equal(onB.resetReason, "other_file");
		const garbage = await call(b, { action: "since", cursor: "nonsense" });
		assert.equal(garbage.resetReason, "invalid");
		assert.deepEqual(checkCursor(-1, { pathKey: "00000000", ino: "0" }, 0, 10), { ok: false, reason: "invalid", detail: "cursor must be a non-negative byte offset" });
	});
});

// Regression: a client regex ran on the main loop; ^(a+)+$ blocked it for
// 18 s and froze every HTTP session.
test("grep time-boxes a catastrophic pattern instead of blocking the event loop", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		const evil = `${"a".repeat(40)}!`;
		fs.writeFileSync(log, `aaa\n${Array.from({ length: 20 }, () => evil).join("\n")}\n`);
		const started = Date.now();
		const r = await runEditorLogTool(
			{ path: log, action: "grep", pattern: "^(a+)+$" },
			{ resolveScope: () => ({}), regexBudget: { batchMs: 150, totalMs: 400 } },
		) as Result;
		const elapsed = Date.now() - started;
		assert.equal(r.timedOut, true);
		assert.match(String(r.note), /time budget/);
		assert.ok(elapsed < 2_000, `stopped in ${elapsed} ms`);

		// Exercise a real successful match with the normal production budget.
		const ok = await call(log, { action: "grep", pattern: "^a+$" });
		assert.equal(ok.timedOut, undefined);
		assert.equal(ok.matchCount, 1);
	});
});

test("createBoundedLineMatcher charges successful and interrupted batches to the same budget", (t) => {
	// The integration test above exercises V8's real watchdog. Here, control
	// elapsed time so a scheduling pause cannot consume the first batch.
	const match = createBoundedLineMatcher(/^a+$/, { batchMs: 50, totalMs: 120 });
	const timeouts: number[] = [];
	let now = 0;
	t.mock.method(performance, "now", () => now);
	t.mock.method(Script.prototype, "runInContext", (_context: Context, { timeout }: RunningScriptOptions) => {
		assert.ok(timeout);
		timeouts.push(timeout);
		if (timeouts.length === 1) {
			now += 30;
			return [true, false];
		}
		now += timeout;
		throw Object.assign(new Error("batch timed out"), { code: "ERR_SCRIPT_EXECUTION_TIMEOUT" });
	});

	assert.deepEqual(match(["aaa", "b"]), [true, false]);
	assert.equal(match(["aaa"]), null);
	assert.equal(match(["aaa"]), null);
	assert.deepEqual(timeouts, [50, 50, 40], "the last batch gets only the remaining time");
	assert.equal(match(["aaa"]), null);
	assert.equal(timeouts.length, 3, "an exhausted matcher never starts another batch");
});

// Regression: the header length inside a cursor was trusted, so a forged
// "2000000000" sized a ~2 GB read before the hash comparison.
test("checkCursor rejects a header length that is not min(1024, offset)", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, `${"z".repeat(3000)}\n`);
		const real = String((await call(log, { action: "tail", lines: 1 })).cursor);
		const parts = real.split(".");
		assert.equal(parts[3], "1024", "a genuine cursor hashes 1024 bytes once past them");
		const fd = fs.openSync(log, "r");
		try {
			const id = { pathKey: parts[1], ino: parts[2] };
			const size = fs.fstatSync(fd).size;
			assert.equal(checkCursor(real, id, fd, size).ok, true);
			for (const headLen of ["2000000000", "1023", "1025", "0"]) {
				const forged = [...parts.slice(0, 3), headLen, ...parts.slice(4)].join(".");
				const check = checkCursor(forged, id, fd, size);
				assert.equal(check.ok, false, headLen);
				assert.equal(!check.ok && check.reason, "invalid", headLen);
			}
			const huge = [...parts.slice(0, 3), "1024", parts[4], "99999999999999999999"].join(".");
			assert.equal(!checkCursor(huge, id, fd, size).ok && (checkCursor(huge, id, fd, size) as { reason: string }).reason, "invalid");
		} finally {
			fs.closeSync(fd);
		}
	});
});

const UNITY_LOG = [
	"Refresh completed in 0.1 seconds.",
	"NullReferenceException: Object reference not set to an instance of an object",
	"Game.Player.Update () (at Assets/Scripts/Player.cs:42)",
	"UnityEngine.Debug:LogException (System.Exception)",
	"",
	"(Filename: Assets/Scripts/Player.cs Line: 42)",
	"",
	"Assets/Scripts/Enemy.cs(10,5): warning CS0414: The field 'Enemy.speed' is assigned but its value is never used",
	"Loading scene took 12ms",
	"Assets/Scripts/Boss.cs(3,1): error CS1002: ; expected",
	"Shader compiled ok",
].join("\n") + "\n";

test("level filters and stripStackTraces work on whole entries", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, UNITY_LOG);

		const errors = await call(log, { action: "tail", lines: 10, level: "error" });
		assert.equal(errors.matchedEntries, 2);
		assert.match(String(errors.text), /^NullReferenceException: .*\nGame\.Player\.Update/);
		assert.match(String(errors.text), /error CS1002/);
		assert.doesNotMatch(String(errors.text), /warning CS0414|Shader compiled/);

		const stripped = await call(log, { action: "tail", lines: 10, level: "warning", stripStackTraces: true });
		assert.deepEqual(String(stripped.text).split("\n"), [
			"NullReferenceException: Object reference not set to an instance of an object",
			"Assets/Scripts/Enemy.cs(10,5): warning CS0414: The field 'Enemy.speed' is assigned but its value is never used",
			"Assets/Scripts/Boss.cs(3,1): error CS1002: ; expected",
		]);

		const exceptions = await call(log, { action: "tail", lines: 1, level: "exception", stripStackTraces: true });
		assert.equal(exceptions.text, "NullReferenceException: Object reference not set to an instance of an object");

		const since = await call(log, { action: "since", cursor: 0, level: "error", stripStackTraces: true });
		assert.deepEqual(String(since.text).split("\n"), [
			"NullReferenceException: Object reference not set to an instance of an object",
			"Assets/Scripts/Boss.cs(3,1): error CS1002: ; expected",
		]);
	});
});

test("grep: regex, context, newest maxMatches, invalid patterns", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, Array.from({ length: 30 }, (_, i) => (i % 10 === 5 ? `MARK ${i}` : `noise ${i}`)).join("\n") + "\n");

		const all = await call(log, { action: "grep", pattern: "mark \\d+" });
		assert.deepEqual((all.matches as Result[]).map((m) => m.line), ["MARK 5", "MARK 15", "MARK 25"], "case-insensitive, file order");

		const newest = await call(log, { action: "grep", pattern: "MARK", maxMatches: 2, context: 1 });
		const matches = newest.matches as Result[];
		assert.deepEqual(matches.map((m) => m.line), ["MARK 15", "MARK 25"], "the newest matches are kept");
		assert.deepEqual(matches[0].before, ["noise 14"]);
		assert.deepEqual(matches[0].after, ["noise 16"]);
		assert.deepEqual(matches[1].after, ["noise 26"]);

		const none = await call(log, { action: "grep", pattern: "MARK", caseSensitive: true, cursor: newest.cursor });
		assert.equal(none.matchCount, 0, "grep after a cursor only searches newer lines");
		fs.appendFileSync(log, "MARK 99\n");
		const fresh = await call(log, { action: "grep", pattern: "MARK", cursor: newest.cursor });
		assert.deepEqual((fresh.matches as Result[]).map((m) => m.line), ["MARK 99"]);

		await assert.rejects(call(log, { action: "grep", pattern: "(" }), /not a valid regular expression/);
		await assert.rejects(call(log, { action: "grep" }), /requires pattern/);
	});
});

test("tail and grep on a large log read only the end of the file", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		const block = Buffer.from(`${"filler line with some text in it to look like a log entry\n".repeat(16_384)}`);
		const fd = fs.openSync(log, "w");
		for (let i = 0; i < 40; i += 1) fs.writeSync(fd, block); // ≈ 38 MB
		fs.writeSync(fd, "Assets/Late.cs(1,1): error CS0103: late error\nthe very last line\n");
		fs.closeSync(fd);
		const size = fs.statSync(log).size;
		assert.ok(size > 30 * 1024 * 1024);

		const started = Date.now();
		const tail = await call(log, { action: "tail", lines: 50 });
		assert.ok(Number(tail.scannedBytes) <= 512 * 1024, `scanned ${String(tail.scannedBytes)} bytes`);
		assert.ok(String(tail.text).endsWith("late error\nthe very last line"));

		const errs = await call(log, { action: "grep", pattern: "error CS\\d+", maxMatches: 1 });
		assert.equal((errs.matches as Result[])[0].line, "Assets/Late.cs(1,1): error CS0103: late error");
		assert.ok(Number(errs.scannedBytes) <= 512 * 1024, "grep stops at maxMatches");

		const filtered = await call(log, { action: "tail", lines: 5, level: "error", scanMB: 2 });
		assert.equal(filtered.matchedEntries, 1);
		assert.ok(Number(filtered.scannedBytes) <= 3 * 1024 * 1024, "a filtered tail honours scanMB");
		assert.ok(Date.now() - started < 5_000, `took ${Date.now() - started}ms`);
	});
});

test("sections: last compile block, reload timings and in-progress reload, crash from Editor-prev.log", async () => {
	const compile = compileSection([
		"[ScriptCompilation] Requested script compilation because: old",
		"Assets/Old.cs(1,1): error CS0001: old",
		"*** Tundra build failed (1.00 seconds), 1 items updated",
		"[ScriptCompilation] Requested script compilation because: Assetdatabase observed changes",
		"Assets/A.cs(2,3): error CS0103: The name 'x' does not exist",
		"Assets/A.cs(2,3): error CS0103: The name 'x' does not exist",
		"Assets/B.cs(4,1): warning CS0168: unused",
		"*** Tundra build failed (2.50 seconds), 9 items updated, 486 evaluated",
	], { stripStackTraces: false, maxChars: 10_000 });
	assert.equal(compile.found, true);
	assert.equal(compile.succeeded, false);
	assert.equal(compile.seconds, 2.5);
	assert.deepEqual(compile.errors, ["Assets/A.cs(2,3): error CS0103: The name 'x' does not exist"]);
	assert.equal(compile.warningCount, 1);

	const reload = reloadSection([
		"Reloading assemblies after forced synchronous recompile.",
		"Begin MonoManager ReloadAssembly",
		"- Completed reload, in  1.234 seconds",
		"Domain Reload Profiling: 1500ms",
		"Asset Pipeline Refresh (id=abc): Total: 0.321 seconds - Initiated by RefreshV2(NoUpdateAssetOptions)",
		"Begin MonoManager ReloadAssembly",
	]);
	assert.equal(reload.inProgress, true, "the last reload has no completion line");
	assert.deepEqual([reload.reloadCount, reload.refreshCount], [2, 1]);
	const reloads = reload.reloads as Result[];
	assert.equal(reloads[0].finished, false);
	assert.deepEqual(reloads[1], { reason: "Reloading assemblies after forced synchronous recompile.", completedSeconds: 1.234, profilingMs: 1500, finished: true });
	assert.deepEqual(reload.refreshes, [{ totalSeconds: 0.321, initiatedBy: "RefreshV2(NoUpdateAssetOptions)" }]);

	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(previousLogPath(log), "Unity Editor version: 6000.0\nworking\nCrash!!!\n0x00007FF6 (Unity) StackWalker::GetCurrentCallstack\n");
		fs.writeFileSync(log, "Unity Editor version: 6000.0\nall fine\n");
		const crash = await call(log, { action: "section", section: "crash" });
		assert.equal(crash.found, true);
		assert.equal(crash.fromPreviousLog, true);
		assert.equal(crash.currentSession, false);
		assert.match(String(crash.text), /Crash!!!/);
		await assert.rejects(call(log, { action: "section" }), /section requires/);
	});
});

const RELOAD_BEGIN = "Begin MonoManager ReloadAssembly";

/** `n` lines of the output Burst and [InitializeOnLoad] code print inside a domain reload, before its end lines. */
function reloadBody(n: number): string[] {
	const kinds = [
		(i: number) => `While compiling job: System.Void ShipController/ThrustJob${i}::Execute()`,
		(i: number) => `  at ShipController.OnAfterReload () [0x0000${i % 10}] in Assets/Scripts/ShipController.cs:${i + 1}`,
		() => "Timings:",
		(i: number) => `  Frontend: ${(i % 97) + 0.5}ms`,
		() => "Counters:",
		(i: number) => `  Functions: ${i}`,
	];
	return Array.from({ length: n }, (_, i) => kinds[i % kinds.length](i));
}

test("reload section: a reload's end lines count however far below its begin, never for the reload before it", async () => {
	const longReload = [
		RELOAD_BEGIN,
		...reloadBody(10),
		"- Finished resetting the current domain, in  6.866 seconds",
		"Domain Reload Profiling: 13862ms",
		...Array.from({ length: 150 }, (_, i) => `Loaded asset Assets/Prefabs/Asteroid${i}.prefab`),
		"Reloading assemblies after forced synchronous recompile.",
		RELOAD_BEGIN,
		...reloadBody(700),
		"- Finished resetting the current domain, in  2.637 seconds",
		"Domain Reload Profiling: 6209ms",
	];
	const r = reloadSection(longReload);
	assert.equal(r.inProgress, false, "the newest reload ended 700 lines below its begin");
	assert.equal(r.note, undefined);
	assert.deepEqual(r.reloads, [
		{ reason: "Reloading assemblies after forced synchronous recompile.", completedSeconds: 2.637, profilingMs: 6209, finished: true },
		{ completedSeconds: 6.866, profilingMs: 13862, finished: true },
	], "newest first");

	// The older of two reloads never takes the newer one's end line, however far below it is.
	const back2back = reloadSection([RELOAD_BEGIN, ...reloadBody(3), RELOAD_BEGIN, ...reloadBody(500), "Domain Reload Profiling: 900ms"]);
	assert.deepEqual(back2back.reloads, [{ profilingMs: 900, finished: true }, { finished: false }]);
	assert.equal(back2back.inProgress, false);

	// A long reload still running, in a scan that starts below the begin of the reload before it:
	// that reload's end line is not paired with anything.
	const running = reloadSection(["Domain Reload Profiling: 111ms", RELOAD_BEGIN, ...reloadBody(900)]);
	assert.equal(running.inProgress, true);
	assert.match(String(running.note), /no completion line yet/);
	assert.deepEqual(running.reloads, [{ finished: false }]);

	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, `${longReload.join("\n")}\n`);
		const viaTool = await call(log, { action: "section", section: "reload" });
		assert.equal(viaTool.inProgress, false);
		assert.equal((viaTool.reloads as Result[])[0].profilingMs, 6209);
	});
});

test("reload section: the end line of Unity 2022.3+ and of players counts as completion", () => {
	// A development player prints this end line and never a profiling line.
	const player = reloadSection([RELOAD_BEGIN, "- Finished resetting the current domain, in  0.019 seconds", "UnloadTime: 1.5 ms", ...reloadBody(300)]);
	assert.deepEqual(player.reloads, [{ completedSeconds: 0.019, finished: true }]);
	assert.equal(player.inProgress, false);
});

// ─── Reload section: the layout of a Unity 6 session ───

const FORCED_RELOAD = "Reloading assemblies after forced synchronous recompile.";

/** Unity's license check, as it sits between a reload's "Reloading assemblies …" lines and its begin line (invented ids). */
const LICENSING_BLOCK = [
	"[Licensing::Client] Successfully resolved entitlement details",
	"[Licensing::Module] License group:",
	"  Id: 0123456789012-UnityPersXXXX",
	"  Product: Unity Personal",
	"  Type: Assigned",
	"  Expiration: Unlimited",
	"[Licensing::Module] License group:",
	"  Id: 9876543210987-UnityPersXXXX",
	"  Product: Unity Personal",
	"  Type: ULF",
	"  Expiration: Unlimited",
];

/** A reload's profiling line and the tab-indented breakdown Unity prints below it. */
function reloadProfile(ms: number): string[] {
	return [
		`Domain Reload Profiling: ${ms}ms`,
		`\tBeginReloadAssembly (${Math.round(ms / 10)}ms)`,
		"\t\tExecutionOrderSort (0ms)",
		"\t\tDisableScriptedObjects (131ms)",
		"\tRebuildCommonClasses (51ms)",
		"\tLoadAllAssembliesAndSetupDomain (515ms)",
		"\t\tLoadAssemblies (402ms)",
		`\tFinalizeReload (${ms - 900}ms)`,
		"\t\tSetupLoadedEditorAssemblies (2511ms)",
		"\t\t\tProcessInitializeOnLoadAttributes (1902ms)",
		"\t\tAwakeInstancesAfterBackupRestoration (45ms)",
	];
}

/** An asset refresh line and the start of its indented summary. */
function refreshLines(id: number, seconds: string, initiatedBy = "RefreshV2(AllowForceSynchronousImport)"): string[] {
	return [
		`Asset Pipeline Refresh (id=${id.toString(16).padStart(32, "0")}): Total: ${seconds} seconds - Initiated by ${initiatedBy}`,
		"\tSummary:",
		"\t\tImports: total=1 (actual=1, local cache=0, cache server=0)",
		"\t\tScripting: domain reloads=1, domain reload time=4120 ms, compile time=3120 ms, other=59 ms",
	];
}

/**
 * Reload `i` of a Unity 6 session after a script edit: the compile's end, the trigger and forced-recompile lines, the license
 * check, `extra` lines, the reload with Burst output, its end and profiling lines, and the asset refresh that ran it.
 * Its completedSeconds is 3 + i/100, its profilingMs 4000 + i.
 */
function unity6Reload(i: number, extra: string[] = []): string[] {
	return [
		`*** Tundra build success (${(3 + i / 10).toFixed(2)} seconds), 6 items updated, 862 evaluated`,
		"Reloading assemblies after finishing script compilation.",
		FORCED_RELOAD,
		...LICENSING_BLOCK,
		...extra,
		RELOAD_BEGIN,
		"- Loaded All Assemblies, in  1.104 seconds",
		"Refreshing native plugins compatible for Editor in 3.71 ms, found 2 plugins.",
		...reloadBody(40),
		"Mono: successfully reloaded assembly",
		`- Finished resetting the current domain, in  ${(3 + i / 100).toFixed(3)} seconds`,
		...reloadProfile(4000 + i),
		...refreshLines(i, (7 + i / 100).toFixed(3)),
	];
}

test("reload section: Unity's license check between a reload's reason and its begin line does not hide the reason", async () => {
	// The 11-line license check right above the begin line.
	assert.deepEqual(reloadSection(unity6Reload(1)).reloads, [{ reason: FORCED_RELOAD, completedSeconds: 3.01, profilingMs: 4001, finished: true }]);
	// The license check and a cache line below it.
	assert.equal((reloadSection(unity6Reload(2, ["Total cache size 123456789"])).reloads as Result[])[0].reason, FORCED_RELOAD);

	// The trigger far up, above Package Manager output; the forced-recompile line right above the license check is the nearest reason.
	const farTrigger = reloadSection([
		"Reloading assemblies for play mode.",
		"[Package Manager] Done resolving packages in 0.42 seconds",
		"[Package Manager] Registered 52 packages:",
		"  Packages from [https://packages.unity.com]:",
		...Array.from({ length: 48 }, (_, i) => `    com.example.package${i}@1.0.${i} (location: C:\\Users\\me\\SpaceGame\\Library\\PackageCache\\com.example.package${i})`),
		"  Embedded packages:",
		"    com.example.tools@file:C:\\Users\\me\\SpaceGame\\Packages\\com.example.tools (location: C:\\Users\\me\\SpaceGame\\Packages\\com.example.tools)",
		FORCED_RELOAD,
		...LICENSING_BLOCK,
		RELOAD_BEGIN,
		"- Finished resetting the current domain, in  0.810 seconds",
		...reloadProfile(1200),
	]);
	assert.deepEqual(farTrigger.reloads, [{ reason: FORCED_RELOAD, completedSeconds: 0.81, profilingMs: 1200, finished: true }]);

	// Through the tool, from a log with Windows line endings: every reload keeps its reason.
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		const session = [...unity6Reload(1), ...unity6Reload(2, ["Total cache size 123456789"]), ...unity6Reload(3)];
		fs.writeFileSync(log, `${session.join("\r\n")}\r\n`);
		const r = await call(log, { action: "section", section: "reload" });
		assert.deepEqual(r.reloads, [3, 2, 1].map((i) => ({ reason: FORCED_RELOAD, completedSeconds: 3 + i / 100, profilingMs: 4000 + i, finished: true })));
		assert.deepEqual([r.reloadCount, r.refreshCount, r.inProgress], [3, 3, false]);
	});
});

test("reload section: license-check output does not count toward the reason's five lines, other output does, and the search stops at the previous reload", () => {
	const reasonOf = (lines: string[]) => (reloadSection(lines).reloads as Result[])[0].reason;
	const ordinary = (n: number) => Array.from({ length: n }, (_, i) => `Refreshing native plugins compatible for Editor in ${i}.5 ms, found 2 plugins.`);
	assert.equal(reasonOf([FORCED_RELOAD, ...ordinary(4), ...LICENSING_BLOCK, RELOAD_BEGIN]), FORCED_RELOAD, "four other lines and the license check");
	assert.equal(reasonOf([FORCED_RELOAD, ...ordinary(5), ...LICENSING_BLOCK, RELOAD_BEGIN]), undefined, "five other lines");
	assert.equal(reasonOf([FORCED_RELOAD, ...LICENSING_BLOCK, ...ordinary(2), ...LICENSING_BLOCK, ...ordinary(2), RELOAD_BEGIN]), FORCED_RELOAD, "two license checks");

	// Indented lines count, unless a [Licensing::…] line heads them: here an exception's stack frames.
	const exception = [
		FORCED_RELOAD,
		"NullReferenceException: Object reference not set to an instance of an object",
		...Array.from({ length: 6 }, (_, i) => `  at SpaceGame.Player.OnEnable () [0x0000${i}] in Assets/Scripts/Player.cs:${40 + i}`),
		RELOAD_BEGIN,
	];
	assert.equal(reasonOf(exception), undefined);

	// A short reload right behind another never takes the other's reason, even across its profiling breakdown.
	const backToBack = reloadSection([
		"Reloading assemblies for play mode.",
		RELOAD_BEGIN,
		"- Finished resetting the current domain, in  0.019 seconds",
		...reloadProfile(1010),
		...LICENSING_BLOCK,
		RELOAD_BEGIN,
		"- Finished resetting the current domain, in  0.021 seconds",
		"Domain Reload Profiling: 1012ms",
	]);
	assert.deepEqual(backToBack.reloads, [
		{ completedSeconds: 0.021, profilingMs: 1012, finished: true },
		{ reason: "Reloading assemblies for play mode.", completedSeconds: 0.019, profilingMs: 1010, finished: true },
	]);

	// A reload Unity refused for compile errors keeps its reason line; a later reload's begin does not take it.
	const refused = [FORCED_RELOAD, "Editor compiler errors found. Will not reload assemblies.", "Reloading assemblies failed.Timings:", " - All : 25ms"];
	assert.equal(reasonOf([...refused, RELOAD_BEGIN]), undefined);
	const fixedAfterRefusal = reloadSection([...refused, "[ScriptCompilation] Requested script compilation because: Assetdatabase observed changes", ...unity6Reload(4)]);
	assert.deepEqual([fixedAfterRefusal.reloadCount, (fixedAfterRefusal.reloads as Result[])[0].reason], [1, FORCED_RELOAD], "the attempt that never began is not counted");

	// The search reads at most 64 lines, license-check output included.
	assert.equal(reasonOf([FORCED_RELOAD, ...Array.from({ length: 7 }, () => LICENSING_BLOCK).flat(), RELOAD_BEGIN]), undefined);
});

test("reload section: counts every reload and refresh in the scan, lists maxEvents of them, and always reports inProgress", async () => {
	const session = Array.from({ length: 14 }, (_, i) => unity6Reload(i)).flat();
	const listed = (r: Result) => (r.reloads as Result[]).length;

	const r = reloadSection(session);
	assert.deepEqual([r.found, r.inProgress, r.note, r.eventsOmitted], [true, false, undefined, undefined]);
	assert.deepEqual([r.reloadCount, r.refreshCount, r.reloadsOmitted, r.refreshesOmitted], [14, 14, 9, 9]);
	assert.deepEqual((r.reloads as Result[]).map((x) => x.profilingMs), [4013, 4012, 4011, 4010, 4009], "the newest five, newest first");
	assert.ok((r.reloads as Result[]).every((x) => x.reason === FORCED_RELOAD));
	assert.deepEqual((r.refreshes as Result[])[0], { totalSeconds: 7.13, initiatedBy: "RefreshV2(AllowForceSynchronousImport)" });
	assert.equal((r.refreshes as Result[]).length, 5);
	assert.equal(r.hint, "Newest first; maxEvents (up to 50) lists more.");

	const all = reloadSection(session, 20);
	assert.deepEqual((all.reloads as Result[]).map((x) => x.profilingMs), Array.from({ length: 14 }, (_, i) => 4013 - i));
	assert.deepEqual([all.reloadsOmitted, all.refreshesOmitted, all.hint], [undefined, undefined, undefined]);

	// Refreshes run into the thousands in a long session: they get a count, never a hint.
	const quiet = reloadSection([...unity6Reload(0), ...unity6Reload(1), ...unity6Reload(2), ...Array.from({ length: 27 }, (_, i) => refreshLines(100 + i, "0.051", "RefreshV2(NoUpdateAssetOptions)")).flat()]);
	assert.deepEqual([quiet.reloadCount, quiet.refreshCount, listed(quiet), quiet.reloadsOmitted, quiet.refreshesOmitted, quiet.hint], [3, 30, 3, undefined, 25, undefined]);

	// maxEvents 0 (the tool's minimum is 1) lists nothing but still counts and reports the latest reload's state.
	const none = reloadSection(session, 0);
	assert.deepEqual([none.found, none.inProgress, none.reloads, none.refreshes, none.reloadsOmitted, none.refreshesOmitted], [true, false, [], [], 14, 14]);

	assert.deepEqual(reloadSection(["Unity Editor version:    6000.0.40f1 (abcdef123456)", "nothing else"]), {
		found: false,
		inProgress: false,
		note: "No domain reload or asset refresh in the scanned part of the log.",
		reloadCount: 0,
		refreshCount: 0,
	});

	// A play-mode reload still running after the 14 finished ones.
	const running = reloadSection([...session, "Reloading assemblies for play mode.", FORCED_RELOAD, ...LICENSING_BLOCK, RELOAD_BEGIN, "- Loaded All Assemblies, in  0.912 seconds", ...reloadBody(30)]);
	assert.deepEqual([running.inProgress, running.reloadCount, running.reloadsOmitted], [true, 15, 10]);
	assert.match(String(running.note), /no completion line yet/);
	assert.deepEqual((running.reloads as Result[])[0], { reason: FORCED_RELOAD, finished: false });

	// maxChars drops the oldest listed events; the counts stay complete and the hint names maxChars.
	const tight = reloadSection(session, 50, 1_000);
	assert.ok(JSON.stringify(tight).length <= 1_000, `reload ${JSON.stringify(tight).length}`);
	assert.equal(tight.reloadsOmitted, 14 - listed(tight));
	assert.equal(tight.refreshesOmitted, 14 - (tight.refreshes as Result[]).length);
	assert.equal(tight.eventsOmitted, Number(tight.reloadsOmitted) + Number(tight.refreshesOmitted), "all 14 fit maxEvents: maxChars cut every omitted one");
	assert.match(String(tight.hint), /maxChars/);
	assert.equal((tight.reloads as Result[])[0].profilingMs, 4013, "the newest stays");
	for (const maxChars of [500, 700, 2_000]) {
		const s = reloadSection(session, 50, maxChars);
		assert.ok(JSON.stringify(s).length <= maxChars, `maxChars ${maxChars}: ${JSON.stringify(s).length}`);
		assert.deepEqual([s.reloadCount, s.refreshCount, s.inProgress], [14, 14, false]);
	}

	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, `${session.join("\n")}\n`);
		const section = (args: Result) => call(log, { action: "section", section: "reload", ...args });
		assert.equal(listed(await section({})), 5);
		assert.equal(listed(await section({ maxEvents: 20 })), 14);
		assert.equal(listed(await section({ maxEvents: "20" })), 14, "a number in a string, as from the CLI");
		const one = await section({ maxEvents: 0 });
		assert.deepEqual([listed(one), (one.refreshes as Result[]).length, one.reloadsOmitted, one.refreshesOmitted], [1, 1, 13, 13], "raised to the minimum of 1");
		await assert.rejects(section({ maxEvents: "x" }), /maxEvents must be a number/);
		const compile = await call(log, { action: "section", section: "compile", maxEvents: "x" });
		assert.equal(compile.section, "compile", "other sections ignore maxEvents");

		const long = path.join(dir, "Long.log");
		fs.writeFileSync(long, `${Array.from({ length: 60 }, (_, i) => unity6Reload(i)).flat().join("\n")}\n`);
		const capped = await call(long, { action: "section", section: "reload", maxEvents: 500 });
		assert.deepEqual([listed(capped), capped.reloadCount, capped.reloadsOmitted, capped.eventsOmitted], [50, 60, 10, undefined], "at most 50");
		assert.equal(capped.hint, "Newest first; grep pattern:\"Begin MonoManager ReloadAssembly\" finds older reloads.");
	});
});

// ─── Section budget: maxChars bounds the lists, not only `text` ───

/** A compile block with `n` long CS0618 warnings on Windows paths (backslashes double in JSON) and `e` errors. */
function noisyCompile(n: number, e = 0): string[] {
	const warn = (i: number, code = "CS0618") => `C:\\Users\\dev\\SpaceGame\\Assets\\Scripts\\Gameplay\\Module${i}\\SomeVeryLongScriptName${i}.cs(${i + 1},17): warning ${code}: 'UnityEngine.Object.FindObjectOfType<T>()' is obsolete: 'Object.FindObjectOfType has been deprecated. Use Object.FindFirstObjectByType instead or if finding any instance is acceptable the faster Object.FindAnyObjectByType'`;
	return [
		"[ScriptCompilation] Requested script compilation because: Assetdatabase observed changes",
		...Array.from({ length: n }, (_, i) => warn(i, i % 16 === 0 ? "CS0168" : "CS0618")),
		// Unity repeats diagnostics: the same location + code again.
		...Array.from({ length: Math.min(n, 20) }, (_, i) => warn(i, i % 16 === 0 ? "CS0168" : "CS0618")),
		...Array.from({ length: e }, (_, i) => `C:\\Proj\\Assets\\Broken${i}.cs(${i + 1},1): error CS0103: The name 'missingThing${i}' does not exist in the current context ${"x".repeat(400)}`),
		"Compiling all scripts...",
		`*** Tundra build ${e > 0 ? "failed" : "success"} (4.20 seconds), 9 items updated, 486 evaluated`,
	];
}

test("compile section: maxChars bounds the whole JSON payload, with complete counts, per-code totals and omitted counts", () => {
	const r = compileSection(noisyCompile(256), { stripStackTraces: false, maxChars: 2700 });
	assert.ok(JSON.stringify(r).length <= 2700, `section JSON is ${JSON.stringify(r).length} chars`);
	assert.equal(r.succeeded, true);
	assert.equal(r.warningCount, 256, "repeated location + code counted once");
	assert.deepEqual(r.warningCodes, { CS0618: 240, CS0168: 16 });
	const shown = r.warnings as string[];
	assert.ok(shown.length > 0 && shown.length < 256);
	assert.equal(r.warningsOmitted, 256 - shown.length);
	assert.ok(shown.every((w) => w.length <= 301), "each entry is clipped");
	assert.match(String(r.hint), /grep/);
	assert.equal(r.truncated, true);

	// Small budgets hold too (the envelope is part of it).
	for (const maxChars of [500, 1200, 20_000]) {
		const s = compileSection(noisyCompile(256), { stripStackTraces: false, maxChars });
		assert.ok(JSON.stringify(s).length <= maxChars, `maxChars ${maxChars}: ${JSON.stringify(s).length}`);
	}
});

test("compile section: errors are spent first and never dropped to zero; level error omits the warning list but keeps its counts", () => {
	const r = compileSection(noisyCompile(100, 30), { stripStackTraces: false, maxChars: 500 });
	assert.equal(r.succeeded, false);
	assert.equal(r.errorCount, 30);
	assert.equal((r.errors as string[]).length, 1, "at least one (clipped) error even at the smallest budget");
	assert.equal(r.errorsOmitted, 29);
	assert.deepEqual(r.warnings, []);
	assert.equal(r.warningsOmitted, 100);
	assert.ok(JSON.stringify(r).length <= 500, `section JSON is ${JSON.stringify(r).length} chars`);

	// Long errors on deep Windows paths (every backslash doubles in JSON): the hint goes, then the error is clipped to fit.
	const deep = (i: number) => `C:\\Users\\dev\\SpaceGame\\Assets\\Scripts\\Gameplay\\Networking\\Replication\\Snapshots\\Module${i}\\Broken${i}.cs(${i + 1},1): error CS0103: The name 'missingThing${i}' does not exist in the current context ${"x".repeat(400)}`;
	// Six warning codes and no end marker yet (note) leave even less room for the forced error.
	const codes = ["CS0618", "CS0168", "CS0219", "CS0414", "CS0649", "CS0108"];
	const deepLog = [
		"[ScriptCompilation] Requested script compilation because: Assetdatabase observed changes",
		...Array.from({ length: 30 }, (_, i) => deep(i)),
		...Array.from({ length: 12 }, (_, i) => `C:\\Proj\\Assets\\W${i}.cs(${i + 1},1): warning ${codes[i % codes.length]}: something`),
	];
	const clipped: string[] = [];
	for (const maxChars of [500, 600, 800]) {
		const s = compileSection(deepLog, { stripStackTraces: false, maxChars });
		assert.ok(JSON.stringify(s).length <= maxChars, `maxChars ${maxChars}: ${JSON.stringify(s).length}`);
		const [first] = s.errors as string[];
		assert.match(first, /^C:\\Users\\dev\\SpaceGame\\.*Module0\\Broken0\.cs\(1,1\): error CS0103/, "the clipped error keeps its location and code");
		assert.deepEqual([s.errorCount, s.errorsOmitted, s.warningCount], [30, 29, 12]);
		clipped.push(first);
	}
	assert.ok(clipped[0].length < clipped[2].length && clipped[0].endsWith("…"), "the smallest budget clips the error further instead of overflowing");

	const roomy = compileSection(noisyCompile(100, 3), { stripStackTraces: false, maxChars: 5_000 });
	assert.equal((roomy.errors as string[]).length, 3, "errors take the budget before warnings");
	assert.ok(JSON.stringify(roomy).length <= 5_000);

	const errorsOnly = compileSection(noisyCompile(100, 2), { stripStackTraces: false, level: "error", maxChars: 20_000 });
	assert.equal("warnings" in errorsOnly, false);
	assert.equal(errorsOnly.warningCount, 100);
	assert.equal(errorsOnly.warningsOmitted, undefined);
	assert.equal((errorsOnly.errors as string[]).length, 2);
	assert.doesNotMatch(String(errorsOnly.text), /warning CS/);
	const warningsToo = compileSection(noisyCompile(5), { stripStackTraces: false, level: "warning", maxChars: 20_000 });
	assert.equal((warningsToo.warnings as string[]).length, 5);
});

test("section through the tool: the whole response stays within maxChars plus the fixed log envelope", async () => {
	await withTempDir(async (dir) => {
		const log = path.join(dir, "Editor.log");
		fs.writeFileSync(log, `${noisyCompile(256).join("\n")}\n`);
		const r = await call(log, { action: "section", section: "compile", maxChars: 2700 });
		const sectionKeys = new Set(["found", "finished", "succeeded", "seconds", "errorCount", "warningCount", "warningCodes", "errors", "errorsOmitted", "warnings", "warningsOmitted", "hint", "note", "text", "truncated"]);
		const envelope = JSON.stringify(Object.fromEntries(Object.entries(r).filter(([k]) => !sectionKeys.has(k)))).length;
		assert.ok(JSON.stringify(r).length <= 2700 + envelope, `response ${JSON.stringify(r).length}, envelope ${envelope}`);
		assert.ok(JSON.stringify(r).length < 4_000, "was ~14k before the budget covered the lists");
		assert.equal(r.warningCount, 256);
	});
});

test("crash and reload sections fit maxChars too: the crash summary is trimmed before it overflows, old reload events are dropped", () => {
	const crash = [
		"Unity Editor version: 6000.0",
		...Array.from({ length: 10 }, (_, i) => `doing thing ${i} ${"y".repeat(300)}`),
		"=================================================================",
		"Native Crash Reporting",
		"=================================================================",
		`Got a UNKNOWN while executing native code. ${"z".repeat(300)}`,
		"=================================================================",
		"Managed Stacktrace:",
		"=================================================================",
		...Array.from({ length: 8 }, (_, i) => `\t  at Some.Namespace.Type${i}:Method${i} (${"a".repeat(300)}) <0x00012>`),
		"=================================================================",
		"Obtained 30 stack frames.",
		...Array.from({ length: 8 }, (_, i) => `0x00007FF6${String(i).padStart(6, "0")} (Unity) Function${i}${"b".repeat(300)}`),
	];
	for (const maxChars of [800, 2_000]) {
		const r = crashSection(crash, { stripStackTraces: false, maxChars });
		assert.ok(JSON.stringify(r).length <= maxChars + 300, `crash ${JSON.stringify(r).length} at maxChars ${maxChars}`);
		assert.ok((r.summary as Result).marker, "the summary survives, trimmed");
		assert.equal(r.summaryTrimmed, true);
	}
	const full = crashSection(crash, { stripStackTraces: false, maxChars: 50_000 });
	assert.equal(full.summaryTrimmed, undefined);
	assert.equal(((full.summary as Result).managedFrames as string[]).length, 8);

	const reloads = Array.from({ length: 6 }, (_, i) => [`Reloading assemblies for play mode ${"r".repeat(1000)} ${i}`, "Begin MonoManager ReloadAssembly", "- Completed reload, in  1.000 seconds"]).flat();
	const bounded = reloadSection(reloads, 5, 1_000);
	assert.ok(JSON.stringify(bounded).length <= 1_000, `reload ${JSON.stringify(bounded).length}`);
	assert.ok(Number(bounded.eventsOmitted) > 0);
	assert.ok(String((bounded.reloads as Result[])[0].reason).length <= 301, "reasons are clipped");
});

test("a missing log is reported with candidates instead of throwing", async () => {
	await withTempDir(async (dir) => {
		const r = await call(path.join(dir, "nope.log"), { action: "tail" });
		assert.equal(r.exists, false);
		assert.match(String(r.error), /No log file/);
	});
});

test("command-line parsing: quoted Windows paths, unquoted macOS paths, stdout logs", () => {
	const win = parseCommandLineArgs('"C:\\Program Files\\Unity\\Hub\\Editor\\6000.0.23f1\\Editor\\Unity.exe" -projectpath "D:\\My Game" -useHub -logFile "D:\\logs\\editor one.log"');
	assert.equal(readFlagValue(win, "-projectPath"), "D:\\My Game", "flags are case-insensitive");
	assert.equal(readFlagValue(win, "-logFile"), "D:\\logs\\editor one.log");
	const mac = "/Applications/Unity/Hub/Editor/6000.0.23f1/Unity.app/Contents/MacOS/Unity -projectPath /Users/me/My Game -logFile /tmp/my log.txt".split(/\s+/);
	assert.equal(readFlagValue(mac, "-projectPath"), "/Users/me/My Game");
	assert.equal(readFlagValue(mac, "-logFile"), "/tmp/my log.txt");
	assert.equal(readFlagValue(["Unity", "-logFile", "-", "-batchmode"], "-logFile"), "-");
	assert.equal(readFlagValue(["Unity", "-logFile"], "-logFile"), undefined);
	const worker = parseEditorProcess({ pid: 9, commandLine: "Unity.exe -adb2 -batchMode -name AssetImportWorker0 -projectPath D:\\G -logFile Logs/AssetImportWorker0.log" });
	assert.equal(worker.isWorker, true);
	const hub = parseEditorProcess({ pid: 7, commandLine: '"C:\\Program Files\\Unity Hub\\resources\\unity.exe" serve' });
	assert.equal(hub.isHelper, true, "Unity Hub's helper is not an editor");
	const editor = parseEditorProcess({ pid: 8, commandLine: '"C:\\Program Files\\Unity\\Hub\\Editor\\6000.6.4f1\\Editor\\Unity.exe" -projectPath "C:\\G"' });
	assert.deepEqual([editor.isWorker, editor.isHelper, editor.projectPath], [false, false, "C:\\G"]);
});

test("log selection follows the scoped editor's -logFile and ignores import workers", () => {
	const root = path.resolve(os.tmpdir(), "unity-mcp-choose");
	const gameA = path.join(root, "GameA");
	const gameB = path.join(root, "GameB");
	const defaultPath = path.join(root, "Editor.log");
	const procs: EditorProcessInfo[] = [
		{ pid: 1, args: ["Unity", "-projectPath", gameA] },
		{ pid: 2, args: ["Unity", "-projectPath", gameB, "-logFile", "Logs/custom.log"] },
		{ pid: 3, args: ["Unity", "-batchMode", "-name", "AssetImportWorker0", "-projectPath", gameB, "-logFile", "Logs/AssetImportWorker0.log"] },
		{ pid: 4, args: ["C:\\Program Files\\Unity Hub\\resources\\unity.exe", "serve"] },
	];
	const processes = procs.map(parseEditorProcess);

	const b = chooseEditorLog({ processes, scope: { projectPath: gameB }, defaultPath });
	assert.equal(b.source, "process-logFile");
	assert.equal(b.path, path.join(gameB, "Logs", "custom.log"), "relative -logFile resolves against the project");
	assert.equal(b.pid, 2);

	const byPid = chooseEditorLog({ processes, scope: { pid: 2 }, defaultPath });
	assert.equal(byPid.pid, 2);

	const a = chooseEditorLog({ processes, scope: { projectPath: gameA }, defaultPath });
	assert.equal(a.source, "default");
	assert.equal(a.path, defaultPath);
	assert.equal(a.pid, 1);

	const ambiguous = chooseEditorLog({ processes, scope: {}, defaultPath });
	assert.equal(ambiguous.source, "default");
	assert.equal(ambiguous.candidates.length, 2, "workers and the Hub helper are not candidates");
	assert.match(ambiguous.notes.join(" "), /2 editors are running/);

	const single = chooseEditorLog({ processes: [processes[1]], scope: {}, defaultPath });
	assert.equal(single.source, "process-logFile", "a lone editor needs no scope");

	const prev = chooseEditorLog({ processes, scope: { projectPath: gameA }, defaultPath, previous: true });
	assert.equal(prev.path, path.join(root, "Editor-prev.log"));

	const explicit = chooseEditorLog({ processes, scope: { projectPath: gameB }, defaultPath, explicitPath: path.join(root, "x.log") });
	assert.equal(explicit.source, "argument");
});

test("the tool uses the injected process list and scope to find the log", async () => {
	await withTempDir(async (dir) => {
		const project = path.join(dir, "Game");
		fs.mkdirSync(path.join(project, "Logs"), { recursive: true });
		fs.writeFileSync(path.join(project, "Logs", "editor.log"), "from the custom log\n");
		fs.writeFileSync(path.join(dir, "Editor.log"), "from the default log\n");
		const context = {
			resolveScope: () => ({ projectPath: project }),
			listProcesses: async () => [{ pid: 42, args: ["Unity", "-projectPath", project, "-logFile", "Logs/editor.log"] }],
			defaultLogPath: path.join(dir, "Editor.log"),
		};
		const r = await runEditorLogTool({ lines: 5 }, context) as Result;
		assert.equal(r.text, "from the custom log");
		assert.deepEqual({ source: (r.log as Result).source, pid: (r.log as Result).pid }, { source: "process-logFile", pid: 42 });

		const paths = await runEditorLogTool({ action: "paths" }, context) as Result;
		assert.equal((paths.current as Result).exists, true);
		assert.equal((paths.previous as Result).exists, false);
	});
});

test("default Editor.log locations per platform", () => {
	assert.equal(defaultEditorLogPath("win32", { LOCALAPPDATA: "C:\\Users\\me\\AppData\\Local" }, "C:\\Users\\me"), "C:\\Users\\me\\AppData\\Local\\Unity\\Editor\\Editor.log");
	assert.equal(defaultEditorLogPath("win32", {}, "C:\\Users\\me"), "C:\\Users\\me\\AppData\\Local\\Unity\\Editor\\Editor.log");
	assert.equal(defaultEditorLogPath("darwin", {}, "/Users/me"), "/Users/me/Library/Logs/Unity/Editor.log");
	assert.equal(defaultEditorLogPath("linux", {}, "/home/me"), "/home/me/.config/unity3d/Editor.log");
	assert.equal(path.basename(previousLogPath("/x/Editor.log")), "Editor-prev.log");
});

test("line heuristics: severity and stack frames", () => {
	assert.equal(classifyLogLine("NullReferenceException: Object reference not set"), "exception");
	assert.equal(classifyLogLine("System.InvalidOperationException: nope"), "exception");
	assert.equal(classifyLogLine("Assets/A.cs(1,1): error CS0103: x"), "error");
	assert.equal(classifyLogLine("Failed to load window layout"), "error");
	assert.equal(classifyLogLine("Assets/A.cs(1,1): warning CS0168: y"), "warning");
	assert.equal(classifyLogLine("Refresh completed in 0.1 seconds"), null);
	assert.equal(classifyLogLine("0 errors"), null);
	assert.equal(classifyLogLine("ExceptionHandlerInstalled"), null);
	// Regression: a file or folder name containing "Exception" is not one.
	for (const benign of [
		"Start importing Assets/Scripts/Net/NetworkException.cs using Guid(abc) Importer(-1,00000000000000000000000000000000)",
		"Loaded 'C:\\Proj\\Assets\\Plugins\\MyException.dll'",
		"Refreshing native plugins compatible for Editor in 1.2 ms, found 3 plugins. Assets/Exceptions/Readme.txt",
		"Asset Pipeline Refresh: Assets/Exception/Handlers.asset",
	]) {
		assert.equal(classifyLogLine(benign), null, benign);
		assert.equal(lineMeetsLevel(benign, "error"), false, benign);
	}
	assert.equal(classifyLogLine("Unhandled exception. System.IO.IOException: disk full"), "exception");
	assert.equal(classifyLogLine("Exception: thrown from Assets/Scripts/Foo.cs"), "exception");
	assert.equal(classifyLogLine("Caught FooException while loading"), "exception");
	for (const frame of [
		"UnityEngine.Debug:LogError (object)",
		"Game.Player:Update () (at Assets/Scripts/Player.cs:42)",
		"Game.Player.Update () (at Assets/Scripts/Player.cs:42)",
		"(wrapper managed-to-native) System.Reflection.RuntimeMethodInfo:InternalInvoke (object,object[],System.Exception&)",
		"  at Game.Player.Update () [0x00001] in <abc>:0",
		"(Filename: Assets/Scripts/Player.cs Line: 42)",
		"0x00007FF6A1B2C3D4 (Unity) StackWalker::GetCurrentCallstack",
	]) assert.equal(isStackTraceLine(frame), true, frame);
	for (const plain of ["Refresh: detecting if any assets need to be imported (took 0.1s)", "Loading scene took 12ms", "Assets/A.cs(1,1): error CS0103: x"]) {
		assert.equal(isStackTraceLine(plain), false, plain);
	}
});

// ─── Unity 6.6+ project-relative logs ────────────────────────

/** The per-user Editor.log a 6.6 editor leaves behind: header, then the redirect. */
function startupStub(project: string, opts: { shutDown?: boolean; crlf?: boolean } = {}): string {
	const nl = opts.crlf ? "\r\n" : "\n";
	const target = `${project.replace(/\\/g, "/")}/Logs/Editor.log`;
	return [
		"Built from '6000.6/staging' branch; Version is '6000.6.4f1 (12bfff696524)'",
		"COMMAND LINE ARGUMENTS:",
		"C:\\Program Files\\Unity\\Hub\\Editor\\6000.6.4f1\\Editor\\Unity.exe",
		"-projectPath",
		project,
		`Successfully changed project path to: ${project}`,
		"*********************************",
		"Logs moved to project-relative Editor.log file, and subsequent logs will only be written to this file. See:",
		`${target}${opts.shutDown ? "Shut down." : ""}`,
	].join(nl) + (opts.shutDown ? "" : nl);
}

test("redirect stubs: the target follows the marker, even with 'Shut down.' glued on", () => {
	const project = path.join(os.tmpdir(), "My Game");
	for (const stub of [startupStub(project), startupStub(project, { shutDown: true }), startupStub(project, { crlf: true })]) {
		const r = parseLogRedirect(stub);
		assert.ok(r, "stub recognised");
		assert.equal(r.target, path.normalize(`${project}/Logs/Editor.log`));
		assert.equal(path.resolve(r.project!), path.resolve(project));
	}
	assert.equal(parseLogRedirect("Unity Editor version: 6000.0\nall fine\n"), null, "a full log is not a stub");
	assert.equal(parseLogProject(startupStub(project)), project);
	assert.equal(parseLogProject("COMMAND LINE ARGUMENTS:\nUnity.exe\n-projectPath\nD:\\G\n"), "D:\\G");
});

test("log selection follows a 6.6 redirect for the scoped project and keeps the precedence", () => {
	const root = path.resolve(os.tmpdir(), "unity-mcp-redirect");
	const gameA = path.join(root, "GameA");
	const gameB = path.join(root, "GameB");
	const defaultPath = path.join(root, "Editor.log");
	const logA = path.join(gameA, "Logs", "Editor.log");
	const logB = path.join(gameB, "Logs", "Editor.log");
	const files = new Map<string, LogProbe>();
	const probe = (p: string) => files.get(path.resolve(p)) ?? { exists: false };
	const set = (p: string, v: LogProbe) => files.set(path.resolve(p), v);
	const processes = [
		{ pid: 1, args: ["Unity", "-projectPath", gameA] },
		{ pid: 2, args: ["Unity", "-projectPath", gameB] },
	].map(parseEditorProcess);

	// The stub names A: A follows it.
	set(defaultPath, { exists: true, mtimeMs: 100, redirect: { target: logA, project: gameA }, project: gameA });
	set(logA, { exists: true, mtimeMs: 500 });
	const a = chooseEditorLog({ processes, scope: { projectPath: gameA }, defaultPath, probe });
	assert.deepEqual([a.source, a.path, a.redirectedFrom], ["redirect", logA, defaultPath]);
	assert.match(a.resolution, /startup stub/);
	assert.equal(chooseEditorLog({ processes, scope: { projectPath: gameA }, defaultPath, probe, previous: true }).path, path.join(gameA, "Logs", "Editor-prev.log"));

	// The shared stub belongs to A; B reads its own Logs/Editor.log.
	set(logB, { exists: true, mtimeMs: 50 });
	const b = chooseEditorLog({ processes, scope: { projectPath: gameB }, defaultPath, probe });
	assert.deepEqual([b.source, b.path], ["project-log", logB]);
	assert.match(b.resolution, /another editor/);
	assert.equal(b.candidates.find((c) => c.pid === 2)?.log, logB, "candidates show each project's own log");

	// Precedence: an explicit path and a -logFile both beat the redirect.
	assert.equal(chooseEditorLog({ processes, scope: { projectPath: gameA }, defaultPath, probe, explicitPath: path.join(root, "x.log") }).source, "argument");
	const withLogFile = [parseEditorProcess({ pid: 3, args: ["Unity", "-projectPath", gameA, "-logFile", "custom.log"] })];
	assert.equal(chooseEditorLog({ processes: withLogFile, scope: { projectPath: gameA }, defaultPath, probe }).source, "process-logFile");

	// A stub whose target does not exist (yet): stay on the stub and say so.
	files.delete(path.resolve(logA));
	const missing = chooseEditorLog({ processes, scope: { projectPath: gameA }, defaultPath, probe });
	assert.equal(missing.source, "default");
	assert.match(missing.notes.join(" "), /does not exist/);
});

test("without a stub, a project log wins only when it is fresher or the default belongs to another project", () => {
	const root = path.resolve(os.tmpdir(), "unity-mcp-redirect-fresh");
	const game = path.join(root, "Game");
	const defaultPath = path.join(root, "Editor.log");
	const own = path.join(game, "Logs", "Editor.log");
	const processes = [parseEditorProcess({ pid: 1, args: ["Unity", "-projectPath", game] })];
	const run = (def: LogProbe, ownLog: LogProbe) => chooseEditorLog({ processes, scope: { projectPath: game }, defaultPath, probe: (p) => (path.resolve(p) === path.resolve(defaultPath) ? def : path.resolve(p) === path.resolve(own) ? ownLog : { exists: false }) });
	// A pre-6.6 editor writing the default log, next to a stale 6.6-era project log.
	assert.equal(run({ exists: true, mtimeMs: 900, project: game }, { exists: true, mtimeMs: 100 }).source, "default");
	// The project log is the active one.
	assert.equal(run({ exists: true, mtimeMs: 100, project: game }, { exists: true, mtimeMs: 900 }).source, "project-log");
	// The default log is another project's full log, however fresh.
	assert.equal(run({ exists: true, mtimeMs: 900, project: path.join(root, "Other") }, { exists: true, mtimeMs: 100 }).source, "project-log");
	// No per-user log at all.
	assert.equal(run({ exists: false }, { exists: true, mtimeMs: 1 }).source, "project-log");
	// No project log: the default stays.
	assert.equal(run({ exists: true, mtimeMs: 1 }, { exists: false }).source, "default");
});

test("the tool reads the redirected log, reports resolvedPath/resolution, and paths shows the stub", async () => {
	await withTempDir(async (dir) => {
		const project = path.join(dir, "Game");
		fs.mkdirSync(path.join(project, "Logs"), { recursive: true });
		const defaultLog = path.join(dir, "Editor.log");
		fs.writeFileSync(defaultLog, startupStub(project));
		fs.writeFileSync(path.join(project, "Logs", "Editor.log"), "build output\nTest run finished\n");
		const probed = probeLogFile(defaultLog);
		assert.equal(path.resolve(probed.redirect!.project!), path.resolve(project));
		const context = {
			resolveScope: () => ({ projectPath: project }),
			listProcesses: async () => [{ pid: 7, args: ["Unity", "-projectPath", project] }],
			defaultLogPath: defaultLog,
		};
		const r = await runEditorLogTool({ lines: 1 }, context) as Result;
		assert.equal(r.text, "Test run finished", "the active log, not the stub");
		assert.equal(path.resolve(String(r.resolvedPath)), path.resolve(project, "Logs", "Editor.log"));
		assert.match(String(r.resolution), /startup stub/);
		assert.equal((r.log as Result).source, "redirect");

		const explicit = await runEditorLogTool({ lines: 1, path: defaultLog }, context) as Result;
		assert.equal(explicit.resolvedPath, defaultLog, "an explicit path is read as given");
		assert.match(String(explicit.text), /Editor\.log/);

		const paths = await runEditorLogTool({ action: "paths" }, context) as Result;
		assert.equal((paths.perUserLog as Result).startupStub, true);
		assert.equal(path.resolve(String((paths.previous as Result).path)), path.resolve(project, "Logs", "Editor-prev.log"));
	});
});

/** Shape of Unity 6000.6's native crash report in Editor.log (module list shortened). */
const NATIVE_CRASH = [
	"Reloading assemblies for play mode.",
	"Begin MonoManager ReloadAssembly",
	"(Filename: ./Packages/com.mcp.unity-mcp/Editor/MCPServer.cs Line: 491)",
	"",
	"Native extension for WindowsStandalone target not found",
	"",
	"=================================================================",
	"\tNative Crash Reporting",
	"=================================================================",
	"Got a UNKNOWN while executing native code. This usually indicates",
	"a fatal error in the mono runtime or one of the native libraries ",
	"used by your application.",
	"=================================================================",
	"",
	"=================================================================",
	"\tManaged Stacktrace:",
	"=================================================================",
	"\t  at <unknown> <0xffffffff>",
	"\t  at UnityEngineInternal.Input.NativeInputSystem:IOCTL <0x000dd>",
	"\t  at UnityEngine.InputSystem.InputDevice:RequestSync <0x0016a>",
	"=================================================================",
	"Crash!!!",
	"SymInit: Symbol-SearchPath: '.'",
	...Array.from({ length: 40 }, (_, i) => `C:\\WINDOWS\\System32\\mod${i}.dll:mod${i}.dll (00007FF910F60000), size: 794624 (result: 0), SymType: '-deferred-', PDB: ''`),
	"",
	"========== OUTPUTTING STACK TRACE ==================",
	"",
	"0x00007FF85B9243D8 (Unity) memcpy",
	"0x00007FF859CE1701 (Unity) InputEventState::PushBack",
	"",
	"========== END OF STACKTRACE ===========",
	"",
	"A crash has been intercepted by the crash handler. For call stack and other details, see the latest crash report generated in:",
	" * C:/Users/me/AppData/Local/Temp/Unity/Editor/Crashes",
];

test("crash summary: headline, managed and native top frames, what ran before", () => {
	const lines = ["Unity Editor version: 6000.6.4f1", "working", ...NATIVE_CRASH];
	const s = summarizeCrash(lines);
	assert.ok(s);
	assert.equal(s.marker, "Native Crash Reporting");
	assert.match(s.headline!, /^Got a UNKNOWN while executing native code\. .* used by your application\.$/);
	assert.deepEqual(s.managedFrames, ["UnityEngineInternal.Input.NativeInputSystem:IOCTL", "UnityEngine.InputSystem.InputDevice:RequestSync"]);
	assert.deepEqual(s.nativeFrames, ["(Unity) memcpy", "(Unity) InputEventState::PushBack"]);
	assert.deepEqual(s.before.slice(-3), ["Reloading assemblies for play mode.", "Begin MonoManager ReloadAssembly", "Native extension for WindowsStandalone target not found"]);
	assert.equal(summarizeCrash(["all fine"]), null);

	// The section starts at the first marker of the report and drops module-load noise.
	const section = crashSection(lines, { stripStackTraces: false, maxChars: 20_000 });
	assert.equal(section.marker, "Native Crash Reporting");
	assert.equal(section.omittedModuleLines, 40);
	assert.doesNotMatch(String(section.text), /SymType/);
	assert.match(String(section.text), /Managed Stacktrace/);
	assert.ok((section.summary as Result).headline);
});

test("macOS process listing: each Unity editor with its start time and its unquoted arguments; other processes and helpers' lines are left out", () => {
	const out = [
		"  301 Thu Dec  3 11:53:58 2026     /sbin/launchd",
		"53690 Wed Dec  9 15:47:02 2026     /Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/MacOS/Unity -projectPath /private/tmp/Mac Check/MacCheck Project",
		"53714 Wed Dec  9 15:47:02 2026     /Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/Frameworks/UnityLicensingClient.app/Contents/MacOS/Unity.Licensing.Client",
		"45870 Wed Dec 10 09:05:11 2026     /Applications/Unity/Hub/Editor/6000.6.4f1/Unity.app/Contents/MacOS/Unity -adb2 -batchMode -name AssetImportWorkerHW0 -projectPath /p",
	].join("\n");
	const editors = parseMacUnityProcesses(out);
	assert.deepEqual(editors.map((e) => e.pid), [53690, 45870]);
	assert.equal(editors[0].startTimeMs, new Date(2026, 11, 9, 15, 47, 2).getTime(), "lstart is local time");
	const parsed = parseEditorProcess(editors[0]);
	assert.equal(parsed.projectPath, "/private/tmp/Mac Check/MacCheck Project");
	assert.equal(parsed.startTimeMs, editors[0].startTimeMs);
	assert.equal(parseEditorProcess(editors[1]).isWorker, true);
});
