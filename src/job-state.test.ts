// One authoritative terminal flag and one documented,
// exhaustive job state enum on every answer about a detached job, plus the
// call that waits for it on every answer that is not terminal.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { errorEnvelope, resultErrorEnvelope } from "./error-envelope.js";
import { annotateJobNotFound, jobCancelFallback, jobListFallback, jobStatusFallback } from "./job-fallback.js";
import {
	heldCallJobFields,
	isTerminalJobState,
	JOB_STATES,
	jobPollAction,
	PENDING_JOB_STATES,
	TERMINAL_JOB_STATES,
	withJobContract,
	withJobListContract,
	withResultReport,
} from "./job-state.js";
import { isTerminalJobAnswer } from "./job-wait.js";
import { BridgeDisconnectedError, UnityToolError, type BridgeOutage, type JobLedgerEntry } from "./unity-bridge.js";

type Frame = Record<string, unknown>;

const pluginEditor = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "unity-plugin", "Editor");

test("the job state enum is exhaustive and split into pending and terminal", () => {
	assert.deepEqual([...JOB_STATES], ["queued", "running", "reloading", "unreachable", "completed", "failed", "canceled", "interrupted", "unknown"]);
	for (const state of PENDING_JOB_STATES) assert.equal(isTerminalJobState(state), false, state);
	for (const state of TERMINAL_JOB_STATES) assert.equal(isTerminalJobState(state), true, state);
	assert.equal(new Set(JOB_STATES).size, PENDING_JOB_STATES.length + TERMINAL_JOB_STATES.length, "no state is both");
	// What a client's wrapper saw beside a jobId: editor / activity words, never terminal.
	for (const word of ["stalled", "executing", "resuming", "busy", "", undefined, null, 3]) assert.equal(isTerminalJobState(word), false, String(word));
});

test("every state the plugin's JobRegistry can report is in the enum, with the same terminal split", () => {
	const source = fs.readFileSync(path.join(pluginEditor, "JobRegistry.cs"), "utf8");
	// The C# enum: JobStates' constants and its Pending / Terminal arrays.
	const constants = new Map([...source.matchAll(/public const string (\w+) = "([a-z_]+)";/g)].map((m) => [m[1], m[2]]));
	const array = (name: string) => {
		const body = new RegExp(`public static readonly string\\[\\] ${name} = \\{([^}]*)\\}`).exec(source)?.[1] ?? "";
		return body.split(",").map((s) => constants.get(s.trim())).filter((s): s is string => !!s);
	};
	const pluginPending = array("Pending");
	const pluginTerminal = array("Terminal");
	assert.deepEqual(pluginPending, ["queued", "running", "reloading"]);
	assert.deepEqual(pluginTerminal, ["completed", "failed", "canceled", "interrupted"]);
	// The server adds two host-side states: unreachable (pending) and unknown (terminal).
	assert.deepEqual([...pluginPending, "unreachable"], [...PENDING_JOB_STATES]);
	assert.deepEqual([...pluginTerminal, "unknown"], [...TERMINAL_JOB_STATES]);
	// Every literal the registry assigns or compares as a job state. "resuming" is ActiveWork's
	// state and a 0.15.x status-file value read as cut off; it is never reported as a job's state.
	const literals = new Set([...source.matchAll(/(?:\bState\s*=|state\s*==|\["state"\]\s*=)\s*"([a-z_]+)"/g)].map((m) => m[1]));
	literals.delete("resuming");
	assert.ok(literals.size >= 5, `found ${[...literals].join(", ")}`);
	for (const literal of literals) assert.ok((JOB_STATES as readonly string[]).includes(literal), `JobRegistry.cs uses '${literal}', which is not in JOB_STATES`);
	// The detach acknowledgement and an EDITOR_BUSY that tracks a job carry the flag at the source.
	const server = fs.readFileSync(path.join(pluginEditor, "MCPServer.cs"), "utf8");
	assert.match(server, /DetachAck[\s\S]{0,400}\{ "terminal", false \}/);
	assert.match(server, /data\["jobState"\] = executing \? JobStates\.Running : JobStates\.Queued;\s*data\["terminal"\] = false;/);
});

test("withJobContract makes terminal a boolean and names the next call while it is false", () => {
	assert.deepEqual(withJobContract({ jobId: "j1", state: "queued", tool: "run_command" }), {
		jobId: "j1", state: "queued", tool: "run_command", terminal: false, next: { tool: "unity_job", action: "wait", jobId: "j1" },
	});
	assert.deepEqual(withJobContract({ jobId: "j1", state: "completed", result: 7 }), { jobId: "j1", state: "completed", result: 7, terminal: true });
	// The plugin's own flag wins over the word; a word this server does not know is pending.
	assert.equal((withJobContract({ jobId: "j1", state: "completed", terminal: false }) as Frame).terminal, false);
	assert.deepEqual((withJobContract({ jobId: "j1", state: "stalled" }) as Frame).next, jobPollAction("j1"));
	assert.equal((withJobContract({ jobId: "j1", state: "executing" }) as Frame).terminal, false);
	// A terminal answer never keeps a stale next.
	assert.equal("next" in (withJobContract({ jobId: "j1", state: "failed", next: jobPollAction("j1") }) as Frame), false);
	// Not job answers: unchanged.
	for (const other of [{ state: "queued" }, { jobId: "j1" }, { jobId: "", state: "queued" }, [1, 2], "text", null, 3]) {
		assert.deepEqual(withJobContract(other), other);
	}
	const listed = withJobListContract({ jobs: [{ jobId: "a", state: "running", terminal: false }, { jobId: "b", state: "canceled", terminal: true }], editorProject: "P" }) as { jobs: Frame[] };
	assert.deepEqual(listed.jobs.map((j) => [j.jobId, j.terminal, (j.next as Frame | undefined)?.jobId ?? null]), [["a", false, "a"], ["b", true, null]]);
});

test("an EDITOR_BUSY that turned a call into a job carries jobState, terminal:false and next; its state stays the editor's", () => {
	const queued = errorEnvelope(new UnityToolError("Unity's main thread is busy…", "EDITOR_BUSY", {
		busyReason: "busy",
		data: { queued: true, executing: false, state: "stalled", jobId: "req-7" },
	}));
	assert.deepEqual([queued.state, queued.jobState, queued.terminal, queued.next], ["stalled", "queued", false, jobPollAction("req-7")]);
	assert.equal(queued.resultKnown, false);
	const executing = errorEnvelope(new UnityToolError("A modal dialog…", "EDITOR_BUSY", {
		busyReason: "blocked_by_dialog",
		data: { queued: false, executing: true, state: "blocked_by_dialog", jobId: "req-8", jobState: "running", terminal: false },
	}));
	assert.deepEqual([executing.jobState, executing.terminal, (executing.next as Frame).jobId], ["running", false, "req-8"]);
	// Held but not tracked: no job to describe — the call stays queued and still runs.
	const untracked = errorEnvelope(new UnityToolError("Stalled.", "EDITOR_BUSY", { busyReason: "stalled", data: { queued: true, executing: false, state: "stalled" } }));
	assert.equal("terminal" in untracked, false);
	assert.equal("next" in untracked, false);
	// QUEUE_FULL never queued anything: retry it, nothing to poll.
	const full = errorEnvelope(new UnityToolError("Unity main-thread queue is full", "QUEUE_FULL", { retryable: true }));
	assert.equal("terminal" in full, false);
	assert.equal(full.retryable, true);
});

test("run_command's TIMEOUT whose Task keeps running points next at its continuation job", () => {
	const timeout = resultErrorEnvelope({
		success: false, code: "TIMEOUT", retryable: false, taskStillRunning: true, continuationJobId: "req-3",
		error: "The Task returned by Run did not complete within 30000 ms…",
	}, { transmitted: true });
	assert.deepEqual([timeout.jobState, timeout.terminal, timeout.next], ["running", false, jobPollAction("req-3")]);
	assert.equal(timeout.resultKnown, false);
	assert.match(String(timeout.hint), /unity_job \{action:"wait", jobId:"req-3"\}/);
	// A TIMEOUT that left nothing running is no job answer.
	const plain = resultErrorEnvelope({ success: false, code: "TIMEOUT", retryable: true, error: "wait_for timed out" });
	assert.equal("terminal" in plain, false);
});

const reloadingOutage: BridgeOutage = { connected: false, editorPid: 2884, editorAlive: true, editorExit: null, everConnected: true, disconnectedForMs: 4_000, lastFailure: null };
const notSent = new BridgeDisconnectedError("not connected", true, { code: "RECONNECT_TIMEOUT" });

test("the host-side answers (bridge down) follow the same contract: reloading and unreachable poll on, unknown ends", () => {
	const reloading = withJobContract(jobStatusFallback("j1", { error: notSent, outage: reloadingOutage }, null));
	assert.deepEqual([reloading.state, reloading.terminal, reloading.next], ["reloading", false, jobPollAction("j1")]);
	const unreachable = withJobContract(jobStatusFallback("j1", { error: notSent, outage: { ...reloadingOutage, editorPid: null, everConnected: false } }, null));
	assert.deepEqual([unreachable.state, unreachable.terminal, unreachable.next], ["unreachable", false, jobPollAction("j1")]);
	const exited = withJobContract(jobStatusFallback("j1", {
		error: notSent,
		outage: { ...reloadingOutage, editorAlive: false, editorExit: { pid: 2884, project: null, detectedAt: 0, disconnectedAt: 0 } },
	}, null));
	assert.deepEqual([exited.state, exited.terminal, "next" in exited], ["unknown", true, false]);
	// cancel while down: the job's state as far as the host knows, under the contract too.
	const cancel = withJobContract(jobCancelFallback("j1", { error: notSent, outage: reloadingOutage }, null));
	assert.deepEqual([cancel.cancel, cancel.state, cancel.terminal, (cancel.next as Frame).action], ["not_sent", "reloading", false, "wait"]);
	// list while down: every row carries terminal (a row with no known state is not terminal).
	const ledger = (jobId: string, lastState: string | null): JobLedgerEntry => ({ jobId, tool: "run_tests", submittedAt: 0, editorPid: 2884, project: null, lastState, lastSeenAt: 0 });
	const listed = withJobListContract(jobListFallback({ error: notSent, outage: reloadingOutage }, [ledger("a", "running"), ledger("b", "completed"), ledger("c", null)])) as { jobs: Frame[] };
	assert.deepEqual(listed.jobs.map((j) => [j.jobId, j.terminal, "next" in j]), [["a", false, true], ["b", true, false], ["c", false, true]]);
});

test("JOB_NOT_FOUND is a job answer too: state unknown, terminal:true, nothing to wait for", () => {
	const answer = annotateJobNotFound({ error: "No job with id 'j9'.", code: "JOB_NOT_FOUND", retryable: false }, "D:/work/Game", "j9");
	assert.deepEqual([answer.jobId, answer.state, answer.terminal, answer.success, answer.code], ["j9", "unknown", true, false, "JOB_NOT_FOUND"]);
	assert.equal(isTerminalJobAnswer(answer), true);
	assert.equal("next" in withJobContract(answer), false);
	assert.deepEqual([annotateJobNotFound({ code: "JOB_NOT_FOUND" }, null, "j9").terminal], [true]);
});

test("the unity_job description documents the whole enum, the flag and next", async () => {
	const { createLocalToolRegistry } = await import("./local-tools.js");
	const { UnityBridge } = await import("./unity-bridge.js");
	const bridge = new UnityBridge({ projectPath: path.join(process.env.TEMP ?? ".", "job-doc-nonexistent"), heartbeatInterval: 60_000, port: 1 });
	try {
		const tool = createLocalToolRegistry(bridge).tools.find((t) => t.name === "unity_job");
		const text = String(tool?.description);
		for (const state of JOB_STATES) assert.ok(text.includes(state), `unity_job's description names '${state}'`);
		assert.match(text, /terminal is authoritative/);
		assert.match(text, /next \{tool:"unity_job", action:"wait", jobId\}/);
		assert.match(text, /EDITOR's state/);
	} finally {
		bridge.destroy();
	}
});

test("a job answer about a cut run_command result says so at its top, ahead of result; others are unchanged", () => {
	const cut = { success: true, resultTruncated: true, resultNote: "PARTIAL result: …", resultPath: "C:/p/x.json", resultTruncations: [], result: [1] };
	const job = withResultReport({ jobId: "j", state: "completed", terminal: true, result: cut, routedNote: "x" }) as Frame;
	assert.deepEqual(Object.keys(job), ["jobId", "state", "terminal", "routedNote", "resultTruncated", "resultNote", "resultPath", "result"]);
	assert.equal(job.result, cut, "the nested response itself is untouched");
	const whole = { jobId: "j", state: "completed", terminal: true, result: { success: true, result: [1] } };
	assert.equal(withResultReport(whole), whole);
	assert.equal(withResultReport("text"), "text");
	assert.deepEqual(withResultReport({ jobId: "j", state: "running" }), { jobId: "j", state: "running" });
	assert.deepEqual(Object.keys(withResultReport({ jobId: "j", result: { resultTruncated: true } }) as Frame), ["jobId", "resultTruncated", "result"]);
	// The file is cut too, or there is none (record:false): said at the top as well.
	const incomplete = withResultReport({ jobId: "j", result: { resultTruncated: true, resultPath: "C:/p/x.json", resultPathComplete: false } }) as Frame;
	assert.deepEqual(Object.keys(incomplete), ["jobId", "resultTruncated", "resultPath", "resultPathComplete", "result"]);
	const complete = withResultReport({ jobId: "j", result: { resultTruncated: true, resultPath: "C:/p/x.json", resultPathComplete: true } }) as Frame;
	assert.equal(complete.resultPathComplete, true);
	const unavailable = withResultReport({ jobId: "j", result: { resultTruncated: true, resultPathUnavailable: "record:false: …" } }) as Frame;
	assert.equal(unavailable.resultPathUnavailable, "record:false: …");
});
