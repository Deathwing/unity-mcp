// unity_job {action:"wait"}: blocks until a detached job ends or timeoutMs
// passes, rides out a domain reload, ends on an editor that exited, never
// cancels the job when the wait itself is canceled, and reports progress.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { jobStatusFilePath } from "./job-fallback.js";
import { JOB_WAIT_DEFAULT_MS, JOB_WAIT_MAX_MS, JOB_WAIT_MIN_MS, jobWaitTimeoutMs, waitForJob, type JobWaitProgress } from "./job-wait.js";
import { createLocalToolRegistry } from "./local-tools.js";
import { createUnityMcpCore } from "./server-core.js";
import { clientCanceledError, UnityBridge, type UnityBridgeOptions } from "./unity-bridge.js";

type Frame = Record<string, unknown>;

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

const running = (jobId: string, extra: Frame = {}): Frame => ({ jobId, state: "running", terminal: false, ...extra });
const completed = (jobId: string): Frame => ({ jobId, state: "completed", terminal: true, result: { ok: true } });

// ─── The wait loop ─────────────────────────────────────────────

test("timeoutMs: 50 s by default (under a 60 s client tool timeout), clamped to 1 s – 10 min", () => {
	assert.equal(jobWaitTimeoutMs(undefined), JOB_WAIT_DEFAULT_MS);
	assert.equal(JOB_WAIT_DEFAULT_MS, 50_000);
	assert.equal(jobWaitTimeoutMs(0), JOB_WAIT_MIN_MS);
	assert.equal(jobWaitTimeoutMs(-5), 1_000);
	assert.equal(jobWaitTimeoutMs(5_000_000), JOB_WAIT_MAX_MS);
	assert.equal(JOB_WAIT_MAX_MS, 600_000);
	assert.equal(jobWaitTimeoutMs("2500"), 2_500);
	assert.throws(() => jobWaitTimeoutMs("soon"), /timeoutMs must be a number/);
});

test("a job that is already terminal answers after one poll", async () => {
	let polls = 0;
	const answer = await waitForJob("j1", { timeoutMs: 5_000, poll: async () => (polls++, completed("j1")) }) as Frame;
	assert.equal(polls, 1);
	assert.equal(answer.state, "completed");
	assert.deepEqual(answer.result, { ok: true });
	assert.equal(answer.waitTimedOut, false);
	assert.equal(typeof answer.waitedMs, "number");
	assert.ok((answer.waitedMs as number) < 500);
});

test("a job that ends after a few polls: the terminal answer, polled no tighter than pollMs", async () => {
	let polls = 0;
	const started = Date.now();
	const answer = await waitForJob("j2", {
		timeoutMs: 5_000,
		pollMs: 50,
		poll: async () => (++polls < 4 ? running("j2") : completed("j2")),
	}) as Frame;
	assert.equal(polls, 4);
	assert.equal(answer.state, "completed");
	assert.equal(answer.waitTimedOut, false);
	assert.ok(Date.now() - started >= 150, "three intervals between four polls");
});

test("an answer without the terminal flag (older plugin) still ends the wait by its state", async () => {
	let polls = 0;
	const answer = await waitForJob("j3", {
		timeoutMs: 5_000,
		pollMs: 10,
		poll: async () => (++polls < 2 ? { jobId: "j3", state: "running" } : { jobId: "j3", state: "failed", error: "boom" }),
	}) as Frame;
	assert.equal(answer.state, "failed");
	assert.equal(answer.waitTimedOut, false);
});

test("past timeoutMs the last answer comes back with waitTimedOut:true; each poll's reload wait is bounded by the time left", async () => {
	const budgets: number[] = [];
	const answer = await waitForJob("j4", {
		timeoutMs: 300,
		pollMs: 50,
		poll: async (_signal, reconnectWaitMs) => (budgets.push(reconnectWaitMs), running("j4", { progress: { title: "Baking", pct: 0.5 } })),
	}) as Frame;
	assert.equal(answer.state, "running");
	assert.equal(answer.waitTimedOut, true);
	assert.ok((answer.waitedMs as number) >= 300);
	assert.ok((answer.waitedMs as number) < 1_000);
	assert.ok(budgets[0] <= 300 && budgets[0] > 250);
	assert.ok(budgets.every((b, i) => i === 0 || b <= budgets[i - 1]), "the time left only shrinks");
});

test("an answer that needs action (actionRequired) ends the wait after the dwell, not the timeout; not terminal, with the fix kept", async () => {
	let polls = 0;
	const started = Date.now();
	const needsAction = (): Frame => ({ jobId: "j5", state: "unreachable", terminal: false, code: "PROJECT_SCOPE_RELEASED", actionRequired: true, hint: "set UNITY_PROJECT_PATH" });
	const answer = await waitForJob("j5", { timeoutMs: 30_000, pollMs: 20, actionDwellMs: 150, poll: async () => (polls++, needsAction()) }) as Frame;
	const took = Date.now() - started;
	assert.ok(took >= 150 && took < 2_000, `stopped after the dwell (${took} ms)`);
	assert.ok(polls >= 2, "a wrapper looping on terminal:false gets at most one answer per dwell");
	assert.deepEqual([answer.state, answer.terminal, answer.waitTimedOut, answer.waitStopped, answer.hint], ["unreachable", false, false, "action_required", "set UNITY_PROJECT_PATH"]);
	assert.match(String(answer.waitNote), /never resubmit/);

	// The scope fixed during the dwell: the wait goes on to the real result.
	let fixedPolls = 0;
	const resumed = await waitForJob("j6", {
		timeoutMs: 5_000,
		pollMs: 20,
		actionDwellMs: 500,
		poll: async () => (++fixedPolls < 3 ? { ...needsAction(), jobId: "j6" } : completed("j6")),
	}) as Frame;
	assert.deepEqual([resumed.state, resumed.waitStopped], ["completed", undefined]);
});

test("JOB_NOT_FOUND comes back exactly as status gives it; a JOB_PROJECT_MISMATCH thrown by the poll propagates", async () => {
	const notFound = { success: false, error: "No job with id 'gone'.", code: "JOB_NOT_FOUND", editorProject: "C:/P" };
	assert.deepEqual(await waitForJob("gone", { timeoutMs: 5_000, poll: async () => notFound }), notFound);
	const mismatch = new Error("belongs to another project");
	await assert.rejects(waitForJob("x", { timeoutMs: 5_000, poll: async () => { throw mismatch; } }), (e) => e === mismatch);
});

test("canceling the wait returns at once with canceledWait:true, during a poll or between polls", async () => {
	// Between polls: the 1 s interval is cut short.
	const between = new AbortController();
	let polls = 0;
	setTimeout(() => between.abort(), 150);
	const started = Date.now();
	const first = await waitForJob("j5", { timeoutMs: 10_000, signal: between.signal, poll: async () => (polls++, running("j5")) }) as Frame;
	assert.ok(Date.now() - started < 600, `returned after ${Date.now() - started} ms`);
	assert.equal(polls, 1);
	assert.equal(first.canceledWait, true);
	assert.equal(first.waitTimedOut, false);
	assert.equal(first.state, "running", "the last answer");
	assert.match(String(first.waitNote), /job keeps running/);

	// During a poll: the bridge rejects the job_status with CANCELED.
	const during = new AbortController();
	const second = waitForJob("j6", {
		timeoutMs: 10_000,
		signal: during.signal,
		poll: (signal) => new Promise((_resolve, reject) => signal!.addEventListener("abort", () => reject(clientCanceledError(true, false)))),
	});
	setTimeout(() => during.abort(), 50);
	const answer = await second as Frame;
	assert.equal(answer.canceledWait, true);
	assert.equal(answer.jobId, "j6", "no answer yet: just the jobId");
});

test("progress: elapsed seconds that keep rising, the job's state and progress, at most once per progressMs", async () => {
	const sent: JobWaitProgress[] = [];
	await waitForJob("j7", {
		timeoutMs: 450,
		pollMs: 20,
		progressMs: 200,
		poll: async () => running("j7", { progress: { title: "Building", info: "Compiling scripts", pct: 0.4, status: sent.length ? "stale" : "current" } }),
		onProgress: (p) => sent.push(p),
	});
	assert.ok(sent.length >= 2 && sent.length <= 3, `${sent.length} notifications`);
	assert.match(String(sent[0].message), /^Job j7 running: Building — Compiling scripts 40% \(waited \d+s\)$/);
	assert.match(String(sent[1].message), /40% \(last reported\)/);
	assert.ok(sent.every((p, i) => i === 0 || p.progress > sent[i - 1].progress), "strictly increasing");
});

// ─── Through unity_job, against a fake editor ──────────────────

function portFileFor(projectPath: string): string {
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	return path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
}

/** Like the plugin across a domain reload: stop() drops sockets and deletes the port file, start() rewrites it. */
class FakeEditor {
	readonly projectPath = path.join(os.tmpdir(), `unity-job-wait-${crypto.randomUUID()}`);
	readonly portFile = portFileFor(this.projectPath);
	readonly frames: Frame[] = [];
	private server: net.Server | null = null;
	private sockets = new Set<net.Socket>();

	constructor(private readonly onFrame: (frame: Frame, reply: (msg: Frame) => void, editor: FakeEditor) => void = () => undefined) {}

	async start(): Promise<void> {
		const server = net.createServer((socket) => {
			this.sockets.add(socket);
			socket.on("error", () => undefined);
			socket.on("close", () => this.sockets.delete(socket));
			let buffer = "";
			socket.setEncoding("utf8");
			socket.on("data", (chunk: string) => {
				buffer += chunk;
				const lines = buffer.split("\n");
				buffer = lines.pop() ?? "";
				for (const line of lines) {
					if (!line) continue;
					const frame = JSON.parse(line) as Frame;
					this.frames.push(frame);
					const reply = (msg: Frame) => {
						if (!socket.destroyed) socket.write(`${JSON.stringify(msg)}\n`);
					};
					if (frame.type === "hello") reply({ type: "welcome", toolsHash: "t", tools: [], project: this.projectPath });
					else this.onFrame(frame, reply, this);
				}
			});
		});
		await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
		this.server = server;
		const port = (server.address() as net.AddressInfo).port;
		fs.writeFileSync(this.portFile, JSON.stringify({ port, token: "t", project: this.projectPath, pid: process.pid }));
	}

	async stop(): Promise<void> {
		fs.rmSync(this.portFile, { force: true });
		for (const socket of this.sockets) socket.destroy();
		const server = this.server;
		this.server = null;
		if (server) await new Promise<void>((resolve) => server.close(() => resolve()));
	}

	framesOf(type: string): Frame[] {
		return this.frames.filter((f) => f.type === type);
	}
}

function bridgeFor(editor: FakeEditor, options: UnityBridgeOptions = {}): UnityBridge {
	return new UnityBridge({ projectPath: editor.projectPath, heartbeatInterval: 60_000, isProcessAlive: () => true, ...options });
}

/** Detach acks, then job_status answers from `states` in order (the last one repeats). */
function jobEditor(states: string[], onStatus?: (polls: number, editor: FakeEditor) => void): FakeEditor {
	let polls = 0;
	return new FakeEditor((frame, reply, editor) => {
		if (frame.type === "tool_call") {
			reply({ id: frame.id, result: { jobId: frame.id, state: "queued" } });
		} else if (frame.type === "job_status") {
			const state = states[Math.min(polls, states.length - 1)];
			polls++;
			const terminal = ["completed", "failed", "canceled", "interrupted"].includes(state);
			reply({ id: frame.id, result: { jobId: frame.jobId, state, terminal, ...(state === "completed" && { result: { built: true } }), ...(state === "running" && { progress: { title: "Building", pct: 0.5 } }) } });
			onStatus?.(polls, editor);
		} else if (frame.type === "job_cancel") {
			reply({ id: frame.id, result: { jobId: frame.jobId, status: "cancel_requested" } });
		}
	});
}

test("unity_job wait rides out a domain reload in the middle of the job", async () => {
	const editor = jobEditor(["running", "running", "completed"], (polls, ed) => {
		// After the second poll the job's compile reloads the domain for a moment.
		if (polls === 2) void ed.stop().then(() => sleep(1_500)).then(() => ed.start());
	});
	await editor.start();
	const bridge = bridgeFor(editor);
	const tools = createLocalToolRegistry(bridge);
	try {
		await bridge.connect();
		const ack = await bridge.callTool("manage_build", { action: "build" }, { detach: true }) as Frame;
		const answer = await tools.callTool("unity_job", { action: "wait", jobId: ack.jobId, timeoutMs: 20_000 }) as Frame;
		assert.equal(answer.state, "completed");
		assert.equal(answer.terminal, true);
		assert.deepEqual(answer.result, { built: true });
		assert.equal(answer.waitTimedOut, false);
		assert.ok((answer.waitedMs as number) >= 1_500, "it waited for the reload");
		assert.equal(editor.framesOf("job_status").length, 3);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("unity_job wait ends with the terminal 'unknown' answer when the editor exits", async () => {
	const alive = { value: true };
	const editor = jobEditor(["running"], (polls, ed) => {
		if (polls === 1) {
			alive.value = false;
			void ed.stop();
		}
	});
	await editor.start();
	const bridge = bridgeFor(editor, { isProcessAlive: () => alive.value, maxReconnectDelay: 50 });
	const tools = createLocalToolRegistry(bridge);
	try {
		await bridge.connect();
		const ack = await bridge.callTool("run_tests", { action: "run" }, { detach: true }) as Frame;
		const answer = await tools.callTool("unity_job", { action: "wait", jobId: ack.jobId, timeoutMs: 20_000 }) as Frame;
		assert.equal(answer.state, "unknown");
		assert.equal(answer.terminal, true);
		assert.equal(answer.code, "EDITOR_EXITED");
		assert.equal(answer.waitTimedOut, false);
		assert.ok((answer.waitedMs as number) < 10_000, "not the whole timeout");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("unity_job wait with timeoutMs below the minimum waits 1 s, then answers waitTimedOut:true", async () => {
	const editor = jobEditor(["running"]);
	await editor.start();
	const bridge = bridgeFor(editor);
	const tools = createLocalToolRegistry(bridge);
	try {
		await bridge.connect();
		const answer = await tools.callTool("unity_job", { action: "wait", jobId: "j-slow", timeoutMs: 10 }) as Frame;
		assert.equal(answer.state, "running");
		assert.equal(answer.waitTimedOut, true);
		assert.ok((answer.waitedMs as number) >= 1_000 && (answer.waitedMs as number) < 2_500, `${String(answer.waitedMs)} ms`);
		const polls = editor.framesOf("job_status").length;
		assert.ok(polls >= 2 && polls <= 3, `polled about once a second (${polls} polls)`);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("unity_job wait answers a job that is not found, or another project's, exactly like status", async () => {
	const editor = new FakeEditor((frame, reply) => {
		if (frame.type === "job_status") reply({ id: frame.id, result: { error: `No job with id '${String(frame.jobId)}'.`, code: "JOB_NOT_FOUND", retryable: false } });
	});
	await editor.start();
	// Another live project whose Temp/UnityMCP holds the job.
	const other = path.join(os.tmpdir(), `unity-job-wait-other-${crypto.randomUUID()}`);
	fs.mkdirSync(path.dirname(jobStatusFilePath(other, "theirs-1")), { recursive: true });
	fs.writeFileSync(jobStatusFilePath(other, "theirs-1"), "{}");
	fs.writeFileSync(portFileFor(other), JSON.stringify({ port: 1, token: "o", project: other, pid: process.pid }));
	const bridge = bridgeFor(editor);
	const tools = createLocalToolRegistry(bridge);
	try {
		await bridge.connect();
		const status = await tools.callTool("unity_job", { action: "status", jobId: "gone-1" });
		const waited = await tools.callTool("unity_job", { action: "wait", jobId: "gone-1" });
		assert.deepEqual(waited, status);
		assert.equal((waited as Frame).code, "JOB_NOT_FOUND");
		assert.equal((waited as Frame).waitedMs, undefined);

		const statusError = await tools.callTool("unity_job", { action: "status", jobId: "theirs-1" }).then(() => null, (e: unknown) => e);
		const waitError = await tools.callTool("unity_job", { action: "wait", jobId: "theirs-1" }).then(() => null, (e: unknown) => e);
		assert.equal((statusError as { code?: string }).code, "JOB_PROJECT_MISMATCH");
		assert.equal((waitError as { code?: string }).code, "JOB_PROJECT_MISMATCH");
		assert.equal((waitError as Error).message, (statusError as Error).message);
	} finally {
		bridge.destroy();
		await editor.stop();
		fs.rmSync(portFileFor(other), { force: true });
		fs.rmSync(other, { recursive: true, force: true });
	}
});

test("over MCP: unity_job wait reports progress, and the client's cancel ends the wait but not the job", async () => {
	const editor = jobEditor(["running"]);
	await editor.start();
	const bridge = bridgeFor(editor);
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => editor.projectPath });
	const session = core.createSession({ id: "wait", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "wait-test", version: "1" });
	try {
		await bridge.connect();
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const controller = new AbortController();
		const progress: Array<{ progress: number; message?: string }> = [];
		const call = client.callTool(
			{ name: "unity_job", arguments: { action: "wait", jobId: "j-long", timeoutMs: 60_000 } },
			undefined,
			{ signal: controller.signal, onprogress: (p) => progress.push(p), timeout: 120_000 },
		).then(() => null, (e: unknown) => e);
		await sleep(1_300);
		assert.equal(progress.length, 1, "the first answer at once, the next only after ~5 s");
		assert.match(String(progress[0].message), /^Job j-long running: Building 50%/);
		controller.abort();
		assert.ok(await call instanceof Error);
		const polls = editor.framesOf("job_status").length;
		await sleep(1_300);
		assert.equal(editor.framesOf("job_status").length, polls, "no poll after the cancel");
		assert.equal(editor.framesOf("job_cancel").length, 0, "the job itself is not canceled");
		assert.equal(editor.framesOf("cancel").length, 0);
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
		await editor.stop();
	}
});
