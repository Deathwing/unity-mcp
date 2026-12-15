import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	boundNudgeTargets,
	CompileNudgePolicy,
	MAX_NUDGES_PER_OUTAGE,
	MIN_OUTAGE_BEFORE_NUDGE_MS,
	NUDGE_INTERVAL_MS,
	NUDGE_SCHEDULE_MS,
} from "./compile-nudge.js";

const s = (seconds: number): number => seconds * 1000;

/** A policy that is connected at t=0 and drops at `dropAt`. */
function downSince(dropAt: number): CompileNudgePolicy {
	const policy = new CompileNudgePolicy(0);
	policy.onConnected();
	policy.onDisconnected(dropAt);
	return policy;
}

test("no nudge is due inside a normal domain reload", () => {
	// Reconnect attempts land at ~1s, 3s and 7s after the drop.
	const policy = downSince(0);
	for (const t of [s(1), s(3), s(7)]) {
		assert.deepEqual(policy.decide(t), { action: "skip", reason: "too_early" }, `at ${t}ms`);
	}
});

test("the first nudge is due once the outage is older than the minimum age", () => {
	const policy = downSince(0);
	assert.deepEqual(policy.decide(MIN_OUTAGE_BEFORE_NUDGE_MS - 1), { action: "skip", reason: "too_early" });
	assert.deepEqual(policy.decide(s(15)), { action: "due", attempt: 1 });
});

test("server start counts as the outage start", () => {
	// No `disconnected` is ever emitted for "Unity not up yet".
	const policy = new CompileNudgePolicy(0);
	assert.deepEqual(policy.decide(s(1)), { action: "skip", reason: "too_early" });
	assert.deepEqual(policy.decide(s(15)), { action: "due", attempt: 1 });
});

test("later nudges wait for their slot in the schedule", () => {
	const policy = downSince(0);
	assert.equal(policy.decide(s(15)).action, "due");
	policy.markNudged(s(15));
	assert.deepEqual(policy.decide(s(20)), { action: "skip", reason: "throttled" });
	// The old 8 s spacing alone no longer suffices: nudge 2 belongs to the 30 s slot.
	assert.deepEqual(policy.decide(s(15) + NUDGE_INTERVAL_MS), { action: "skip", reason: "throttled" });
	assert.deepEqual(policy.decide(s(31)), { action: "due", attempt: 2 });
});

// The bridge now redials on demand (about once a second while a call waits and
// a port file is advertised), so reconnect_failed can fire far more often than
// the old 1/3/7/15/31/61/91/121 s backoff. The nudges must keep their timing.
test("nudge timing does not depend on how often reconnect attempts fail", () => {
	const run = (attemptTimes: number[]) => {
		const policy = downSince(0);
		const nudges: number[] = [];
		let gaveUpAt: number | null = null;
		for (const t of attemptTimes) {
			const d = policy.decide(t);
			if (d.action === "due") {
				policy.markNudged(t);
				nudges.push(t / 1000);
			} else if (d.action === "gave_up") gaveUpAt = t / 1000;
		}
		return { nudges, gaveUpAt };
	};
	const everySecond = Array.from({ length: 150 }, (_, i) => s(i + 1));
	assert.deepEqual(run(everySecond), { nudges: [12, 30, 60, 90], gaveUpAt: 120 });
	const oldBackoff = [1, 3, 7, 15, 31, 61, 91, 121, 151].map(s);
	assert.deepEqual(run(oldBackoff), { nudges: [15, 31, 61, 91], gaveUpAt: 121 });
	assert.equal(NUDGE_SCHEDULE_MS.length, MAX_NUDGES_PER_OUTAGE + 1, "one slot per nudge plus the give-up report");
});

test("attempt numbers increment within an outage", () => {
	const policy = downSince(0);
	policy.markNudged(s(15));
	policy.markNudged(s(31));
	assert.deepEqual(policy.decide(s(61)), { action: "due", attempt: 3 });
	assert.equal(policy.attempts, 2);
});

test("the per-outage cap reports gave_up exactly once", () => {
	const policy = downSince(0);
	let t = s(15);
	for (let i = 0; i < MAX_NUDGES_PER_OUTAGE; i++, t += s(30)) policy.markNudged(t);
	assert.deepEqual(policy.decide(t), { action: "gave_up", attempts: MAX_NUDGES_PER_OUTAGE });
	assert.deepEqual(policy.decide(t + s(30)), { action: "skip", reason: "gave_up" });
	assert.deepEqual(policy.decide(t + s(60)), { action: "skip", reason: "gave_up" });
});

test("a successful connection re-arms everything", () => {
	const policy = downSince(0);
	let t = s(15);
	for (let i = 0; i < MAX_NUDGES_PER_OUTAGE; i++, t += s(30)) policy.markNudged(t);
	assert.equal(policy.decide(t).action, "gave_up");

	policy.onConnected();
	assert.deepEqual(policy.decide(t + s(1)), { action: "skip", reason: "connected" });
	assert.equal(policy.attempts, 0);

	policy.onDisconnected(t + s(10));
	assert.deepEqual(policy.decide(t + s(11)), { action: "skip", reason: "too_early" });
	assert.deepEqual(policy.decide(t + s(25)), { action: "due", attempt: 1 });
});

test("a fresh disconnect restarts the outage clock", () => {
	const policy = downSince(0);
	policy.markNudged(s(15));
	policy.onConnected();
	policy.onDisconnected(s(40));
	assert.deepEqual(policy.decide(s(45)), { action: "skip", reason: "too_early" });
	assert.deepEqual(policy.decide(s(53)), { action: "due", attempt: 1 });
});

test("onDisconnected is idempotent while already down", () => {
	const policy = downSince(0);
	// A second `disconnected` (e.g. a handshake that failed) must not push
	// the first nudge out again.
	policy.onDisconnected(s(10));
	assert.deepEqual(policy.decide(s(15)), { action: "due", attempt: 1 });
});

test("suspension skips until the next connection", () => {
	const policy = downSince(0);
	policy.suspend();
	assert.deepEqual(policy.decide(s(60)), { action: "skip", reason: "suspended" });
	policy.onConnected();
	policy.onDisconnected(s(100));
	assert.deepEqual(policy.decide(s(115)), { action: "due", attempt: 1 });
});

test("options override the defaults", () => {
	const policy = new CompileNudgePolicy(0, { minOutageMs: 100, intervalMs: 50, maxAttempts: 1 });
	assert.deepEqual(policy.decide(99), { action: "skip", reason: "too_early" });
	assert.deepEqual(policy.decide(100), { action: "due", attempt: 1 });
	policy.markNudged(100);
	assert.deepEqual(policy.decide(200), { action: "gave_up", attempts: 1 });
});

test("a bound nudge targets this project's editors only: by command line, or by a known pid unless it names another project", () => {
	const ours = (project: string) => project === "C:/Game";
	const editors = [
		{ pid: 1, project: "C:/Game" },
		{ pid: 2, project: "C:/SpaceGame" },
		{ pid: 3, project: null },
		{ pid: 4, project: null },
	];
	assert.deepEqual(boundNudgeTargets(editors, [], ours), [1]);
	assert.deepEqual(boundNudgeTargets(editors, [3, 2], ours), [1, 3], "a known pid of unknown project is ours; one naming another project never");
	assert.deepEqual(boundNudgeTargets(editors.slice(1), [], ours), [], "other projects' editors and unknown ones: nothing to nudge");
	assert.deepEqual(boundNudgeTargets([], [9], ours), [9], "no listing (presence unknown): the known pid still counts");
});
