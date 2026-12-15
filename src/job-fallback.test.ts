// What unity_job answers while the editor cannot be reached.

import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { classifyJobOutage, jobCancelFallback, jobListFallback, jobStatusFallback, RELOAD_OUTAGE_LIMIT_MS } from "./job-fallback.js";
import { BridgeDisconnectedError, type BridgeOutage } from "./unity-bridge.js";

const reloading: BridgeOutage = { connected: false, editorPid: 2884, editorAlive: true, editorExit: null, everConnected: true, disconnectedForMs: 4_000, lastFailure: { kind: "no_port_file", message: "waiting", at: 0 } };
const notSent = new BridgeDisconnectedError("not connected", true, { code: "RECONNECT_TIMEOUT" });

test("job listing reports a full Editor even after a recent live-pid disconnect", () => {
	const list = jobListFallback({ error: notSent, outage: {
		...reloading, lastFailure: { kind: "capacity", message: "Unity Editor client limit (8) reached", at: Date.now() },
	} }, []);
	assert.equal(list.code, "EDITOR_CLIENT_LIMIT");
	assert.equal(list.reachable, false);
	assert.match(String(list.note), /limit \(8\)/);
	assert.match(String(list.hint), /Retry/);
});

test("only a recent drop of a live, known editor is a reload", () => {
	assert.equal(classifyJobOutage({ error: notSent, outage: reloading }).state, "reloading");
	assert.equal(classifyJobOutage({ error: notSent, outage: { ...reloading, disconnectedForMs: RELOAD_OUTAGE_LIMIT_MS + 1 } }).state, "unreachable", "a long outage is not called a reload");
	assert.equal(classifyJobOutage({ error: notSent, outage: { ...reloading, editorPid: null, everConnected: false } }).state, "unreachable", "pid unknown: never claim a reload");
	assert.equal(classifyJobOutage({ error: notSent, outage: { ...reloading, lastFailure: { kind: "handshake", message: "token mismatch", at: 0 } } }).state, "unreachable");
	assert.equal(classifyJobOutage({ error: new BridgeDisconnectedError("x", true, { code: "AMBIGUOUS_EDITOR" }), outage: reloading }).state, "unreachable");
	assert.deepEqual(
		{ ...classifyJobOutage({ error: notSent, outage: { ...reloading, editorAlive: false, editorExit: { pid: 2884, project: null, detectedAt: 0, disconnectedAt: 0 } } }), reason: undefined },
		{ state: "unknown", code: "EDITOR_EXITED", reason: undefined },
	);
	assert.equal(classifyJobOutage({ error: new BridgeDisconnectedError("x", true, { code: "EDITOR_NOT_RUNNING" }), outage: { ...reloading, editorPid: null } }).code, "EDITOR_NOT_RUNNING");
});

test("unreachable keeps the port-file state and the code, and is not terminal", () => {
	const r = jobStatusFallback("j1", { error: notSent, outage: { ...reloading, editorPid: null, everConnected: false }, editorState: "compiling" }, null);
	assert.deepEqual([r.state, r.terminal, r.code, r.editorState, r.lastKnown], ["unreachable", false, "RECONNECT_TIMEOUT", "compiling", null]);
	assert.equal(r.success, undefined);
});

test("unreachable answers waiting cannot resolve say actionRequired with the fix; a plain outage does not", () => {
	const down = { ...reloading, editorPid: null, everConnected: true };
	const released = new BridgeDisconnectedError("held", true, { code: "PROJECT_SCOPE_RELEASED", released: { project: "C:/gone/Scratch", reason: "project_missing" } });
	const held = jobStatusFallback("j1", { error: released, outage: { ...down, lastFailure: { kind: "scope_released", message: "gone", at: 0 } } }, null);
	assert.deepEqual([held.state, held.terminal, held.code, held.actionRequired], ["unreachable", false, "PROJECT_SCOPE_RELEASED", true]);
	assert.match(String(held.hint), /UNITY_PROJECT_PATH.*never resubmit/);
	assert.match(String(held.note), /C:\/gone\/Scratch|scope is fixed/);
	// Even with the editor alive and a recent drop: a released scope is not a reload.
	assert.equal(classifyJobOutage({ error: released, outage: reloading }).state, "unreachable");

	for (const outage of [
		{ error: new BridgeDisconnectedError("x", true, { code: "AMBIGUOUS_EDITOR" }), outage: down },
		{ error: notSent, outage: { ...down, lastFailure: { kind: "identity" as const, message: "answered as another project", at: 0 } } },
		{ error: notSent, outage: { ...down, lastFailure: { kind: "missing_project" as const, message: "folder gone", at: 0 } } },
	]) {
		const r = jobStatusFallback("j1", outage, null);
		assert.deepEqual([r.state, r.terminal, r.actionRequired], ["unreachable", false, true], String(r.code));
		assert.equal(typeof r.hint, "string");
		assert.equal(jobCancelFallback("j1", outage, null).actionRequired, true);
	}
	const plain = jobStatusFallback("j1", { error: notSent, outage: down }, null);
	assert.deepEqual([plain.state, plain.actionRequired, plain.hint], ["unreachable", undefined, undefined]);
});

test("a cancel lost mid-flight is 'unknown', one never sent is 'not_sent'", () => {
	const lost = jobCancelFallback("j1", { error: new BridgeDisconnectedError("dropped", false, { code: "CONNECTION_LOST" }), outage: reloading }, null);
	assert.equal(lost.cancel, "unknown");
	const notDelivered = jobCancelFallback("j1", { error: notSent, outage: reloading }, null);
	assert.equal(notDelivered.cancel, "not_sent");
	assert.equal(notDelivered.jobWillResume, true);
	assert.match(String(notDelivered.note), /NOT delivered/);
});
