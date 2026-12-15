// The bridge across a domain reload, a closed editor and a never-started one:
// job polling, awaited calls that outlive the inactivity
// window and "no editor" vs "reload" errors.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import type { UnityPresence } from "./editor-presence.js";
import { errorEnvelope } from "./error-envelope.js";
import { createLocalToolRegistry } from "./local-tools.js";
import {
	BridgeDisconnectedError,
	BridgeRequestError,
	isLoopbackHost,
	UnityBridge,
	UnityToolError,
	type UnityBridgeOptions,
} from "./unity-bridge.js";

type Frame = Record<string, unknown>;

function portFileFor(projectPath: string): string {
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	return path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
}

/**
 * A fake editor that behaves like the plugin across a domain reload: stop()
 * drops every socket, closes the listener and deletes the port file;
 * start() listens again (on a new port) and rewrites the file.
 */
class FakeEditor {
	readonly projectPath = path.join(os.tmpdir(), `unity-bridge-reload-${crypto.randomUUID()}`);
	readonly portFile = portFileFor(this.projectPath);
	readonly frames: Frame[] = [];
	welcome: Frame = {};
	withholdWelcome = false;
	private server: net.Server | null = null;
	private sockets = new Set<net.Socket>();
	publish(frame: Frame) { for (const socket of this.sockets) socket.write(JSON.stringify(frame) + "\n"); }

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
					if (frame.type === "hello" && !this.withholdWelcome) reply({ type: "welcome", toolsHash: "t", tools: [], ...this.welcome });
					else this.onFrame(frame, reply, this);
				}
			});
		});
		await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
		this.server = server;
		const port = (server.address() as net.AddressInfo).port;
		// The real pid keeps the port file "fresh"; liveness for exit detection is injected separately.
		fs.writeFileSync(this.portFile, JSON.stringify({ port, token: "t", project: this.projectPath, pid: process.pid }));
	}

	/** What the plugin's Stop() does at the start of every domain reload. */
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

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

const jobAnswers = (frame: Frame, reply: (msg: Frame) => void) => {
	if (frame.type === "tool_call") reply({ id: frame.id, result: { jobId: `job-${String(frame.id)}`, state: "queued" } });
	else if (frame.type === "job_status") reply({ id: frame.id, result: { jobId: frame.jobId, state: "completed", resumedAfterDomainReload: true, result: { ok: true } } });
	else if (frame.type === "job_list") reply({ id: frame.id, result: { jobs: [] } });
};

// ─── Job status across a reload ─────────────────────────────────

test("a job poll during a reload waits for the editor instead of failing with Not connected", async () => {
	const editor = new FakeEditor(jobAnswers);
	await editor.start();
	// Default backoff (1 s doubling to 30 s): the redial must come from the re-advertised port file.
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		await editor.stop();
		await sleep(100);
		const started = Date.now();
		const poll = bridge.jobStatus("job-1");
		setTimeout(() => void editor.start(), 1_500);
		const status = await poll as Frame;
		assert.equal(status.state, "completed");
		assert.equal(status.resumedAfterDomainReload, true);
		assert.ok(Date.now() - started < 4_000, `took ${Date.now() - started} ms`);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("another project's open editor does not turn this project's reload into AMBIGUOUS_EDITOR", async () => {
	// Two editors (e.g. the user's game and a test project): while ours reloads,
	// the only port file left belongs to the other one.
	const otherProject = path.join(os.tmpdir(), `unity-bridge-other-${crypto.randomUUID()}`);
	fs.writeFileSync(portFileFor(otherProject), JSON.stringify({ port: 1, token: "o", project: otherProject, pid: process.pid, state: "ready" }));
	const editor = new FakeEditor(jobAnswers);
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		await editor.stop();
		const poll = bridge.jobStatus("job-4");
		setTimeout(() => void editor.start(), 800);
		assert.equal((await poll as Frame).state, "completed");
		assert.notEqual(bridge.outage.lastFailure?.kind, "ambiguous");
	} finally {
		bridge.destroy();
		await editor.stop();
		fs.rmSync(portFileFor(otherProject), { force: true });
	}
});

test("a job_status frame in flight when the socket drops is re-sent with the same id and answered", async () => {
	let dropped = false;
	const editor = new FakeEditor((frame, reply, ed) => {
		if (frame.type === "job_status" && !dropped) {
			dropped = true;
			// The reload starts before the answer: drop, come back a moment later.
			void ed.stop().then(() => sleep(300)).then(() => ed.start());
			return;
		}
		jobAnswers(frame, reply);
	});
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const status = await bridge.jobStatus("job-2") as Frame;
		assert.equal(status.state, "completed");
		const sent = editor.framesOf("job_status");
		assert.equal(sent.length, 2, "sent once before the drop, once after the reconnect");
		assert.equal(sent[0].id, sent[1].id, "same request id");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("past the job grace unity_job answers 'reloading' as JSON with the job's last known state", async () => {
	const editor = new FakeEditor(jobAnswers);
	await editor.start();
	const bridge = bridgeFor(editor, { jobReconnectGrace: 300 });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => ({ state: "running", editors: [], helpers: [], workers: [] }) });
	try {
		await bridge.connect();
		const ack = await bridge.callTool("manage_editor", { action: "refresh_assets" }, { detach: true }) as Frame;
		const jobId = String(ack.jobId);
		await editor.stop();
		await sleep(50);

		const status = await tools.callTool("unity_job", { action: "status", jobId }) as Frame;
		assert.equal(status.jobId, jobId);
		assert.equal(status.state, "reloading");
		assert.equal(status.terminal, false);
		assert.equal(status.reachable, false);
		assert.equal(status.editorAlive, true);
		assert.equal(status.success, undefined, "not an error result");
		assert.equal((status.lastKnown as Frame).state, "queued", "from the detach answer");
		assert.equal((status.lastKnown as Frame).tool, "manage_editor");
		assert.match(String(status.note), /do not resubmit/);

		const cancel = await tools.callTool("unity_job", { action: "cancel", jobId }) as Frame;
		assert.equal(cancel.cancel, "not_sent");
		assert.equal(cancel.jobWillResume, true);
		assert.equal(editor.framesOf("job_cancel").length, 0, "the cancel never reached the editor");

		const list = await tools.callTool("unity_job", { action: "list" }) as Frame;
		assert.equal(list.reachable, false);
		assert.equal(list.source, "host-ledger");
		assert.deepEqual((list.jobs as Frame[]).map((j) => j.jobId), [jobId]);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("when the editor process is gone the job answer is terminal EDITOR_EXITED, never 'reloading'", async () => {
	const editor = new FakeEditor(jobAnswers);
	const logPath = path.join(editor.projectPath, "Logs", "session.log");
	editor.welcome = { editorSession: { pid: process.pid, logPath, commandLine: "private-launch-token" } };
	await editor.start();
	const alive = { value: true };
	const bridge = bridgeFor(editor, { jobReconnectGrace: 300, isProcessAlive: () => alive.value, maxReconnectDelay: 50 });
	const tools = createLocalToolRegistry(bridge);
	try {
		await bridge.connect();
		const ack = await bridge.callTool("run_tests", { action: "run" }, { detach: true }) as Frame;
		alive.value = false;
		const exited = new Promise((resolve) => bridge.once("editor_exited", resolve));
		await editor.stop();
		await exited;
		const status = await tools.callTool("unity_job", { action: "status", jobId: ack.jobId }) as Frame;
		assert.equal(status.state, "unknown");
		assert.equal(status.terminal, true);
		assert.equal(status.code, "EDITOR_EXITED");
		assert.equal(status.success, false);
		assert.equal(bridge.lastEditorExit?.process?.logPath, logPath);
		assert.equal(bridge.lastEditorExit?.process?.processSource, "attached_or_unobserved");
		assert.equal(bridge.lastEditorExit?.process?.exitCode, undefined);
		assert.ok(!JSON.stringify(bridge.lastEditorExit).includes("private-launch-token"));
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("exit observer requires exact identity and separates a quit event from process exit", async () => {
	const editor = new FakeEditor();
	const pid = process.pid;
	editor.welcome = { project: editor.projectPath, capabilities: ["editor_quitting_event"], editorSession: { pid } };
	await editor.start();
	let alive = true;
	const bridge = bridgeFor(editor, { isProcessAlive: () => alive });
	const tools = createLocalToolRegistry(bridge);
	const observe = (args: Frame) => tools.callTool("unity_observe_editor_exit", args) as Promise<Frame>;
	try {
		await bridge.connect();
		await assert.rejects(observe({ action: "arm", processId: pid + 1, projectPath: editor.projectPath }));
		await assert.rejects(observe({ action: "arm", processId: pid, projectPath: path.dirname(editor.projectPath) }));
		const arm = await observe({ action: "arm", processId: pid, projectPath: editor.projectPath });
		const wait = () => observe({ action: "wait", watchId: arm.watchId, waitMs: 0 });
		assert.equal(arm.closeRequested, false);
		editor.publish({ type: "editor_quitting", pid: pid + 1 });
		await sleep(20);
		assert.equal((await wait()).quittingEventObserved, false);
		editor.publish({ type: "editor_quitting", pid });
		for (let attempt = 0; !(await wait()).quittingEventObserved && attempt < 100; attempt++) await sleep(10);
		assert.equal((await wait()).outcome, "pending");
		assert.equal((await wait()).quittingEventObserved, true);
		await editor.stop();
		alive = false;
		assert.equal((await wait()).outcome, "quit_observed_then_exited");
		assert.deepEqual(editor.frames.map(frame => frame.type), ["hello"], "arming and waiting send no Editor commands");
	} finally { bridge.destroy(); await editor.stop(); }
});

test("a handshake failure is not reported as a reload", async () => {
	// The editor answers TCP but never welcomes (token mismatch / old plugin).
	const server = net.createServer((socket) => {
		socket.on("error", () => undefined);
		socket.on("data", () => socket.destroy());
	});
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	const projectPath = path.join(os.tmpdir(), `unity-bridge-reload-${crypto.randomUUID()}`);
	const portFile = portFileFor(projectPath);
	fs.writeFileSync(portFile, JSON.stringify({ port: (server.address() as net.AddressInfo).port, token: "x", project: projectPath, pid: process.pid }));
	const bridge = new UnityBridge({ projectPath, heartbeatInterval: 60_000, jobReconnectGrace: 400, maxReconnectDelay: 50, isProcessAlive: () => true });
	const tools = createLocalToolRegistry(bridge);
	try {
		const status = await tools.callTool("unity_job", { action: "status", jobId: "j" }) as Frame;
		assert.equal(status.state, "unreachable");
		assert.equal(status.terminal, false);
		assert.match(String(status.note), /not reported as a reload/);
		assert.equal(bridge.outage.lastFailure?.kind, "handshake");
	} finally {
		bridge.destroy();
		fs.rmSync(portFile, { force: true });
		await new Promise<void>((resolve) => server.close(() => resolve()));
	}
});

test("after several failed attempts a re-advertised port file is dialled within about a second", async () => {
	const editor = new FakeEditor(jobAnswers);
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		await editor.stop();
		// Attempts at ~1 s and ~3 s fail; the backoff puts the next one at ~7 s.
		await sleep(3_500);
		await editor.start();
		const started = Date.now();
		const answer = await bridge.callTool("manage_scene", { action: "get_active" }) as Frame;
		assert.ok(answer.jobId, "the call went through");
		assert.ok(Date.now() - started < 1_500, `redial took ${Date.now() - started} ms; the backoff alone would have waited ~3.5 s`);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

// ─── Awaited calls across a reload ─────────────────────────────

test("an awaited call survives a drop longer than the inactivity window, under the default backoff", async () => {
	let answered = 0;
	const editor = new FakeEditor((frame, reply, ed) => {
		if (frame.type !== "tool_call") return;
		if (editor.framesOf("tool_call").length === 1) {
			// Compile + domain reload: the plugin stops before answering.
			void ed.stop().then(() => sleep(4_000)).then(() => ed.start());
			return;
		}
		answered++;
		reply({ id: frame.id, result: { refreshed: true, compiled: true } });
	});
	await editor.start();
	// 2 s inactivity against a 4 s outage: the old behaviour rejected with "Request inactive"
	// at 2 s; the backoff alone would only redial at ~7 s.
	const bridge = bridgeFor(editor, { requestTimeout: 2_000 });
	try {
		await bridge.connect();
		const result = await bridge.callTool("manage_editor", { action: "refresh_assets" }) as Frame;
		assert.deepEqual(result, { refreshed: true, compiled: true });
		assert.equal(answered, 1);
		const calls = editor.framesOf("tool_call");
		assert.equal(calls[0].id, calls[1].id, "the re-send carries the same id (Unity's replay cache)");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("a queued call Unity canceled is never re-sent when a reload drops its answer", async () => {
	const editor = new FakeEditor((frame, reply, ed) => {
		// The call stays queued behind a play-mode entry; the cancel drops it, then the reload discards the queue.
		if (frame.type === "cancel") {
			reply({ id: frame.id, result: { targetId: frame.targetId, status: "canceled", note: "The request was still queued and will NOT execute." } });
			setTimeout(() => void ed.stop().then(() => sleep(200)).then(() => ed.start()), 50);
		}
	});
	await editor.start();
	const bridge = bridgeFor(editor, { maxReconnectDelay: 100 });
	try {
		await bridge.connect();
		const call = bridge.callTool("manage_gameobject", { action: "create", name: "Once" }).then(() => null, (e: unknown) => e);
		await sleep(100);
		const [pending] = bridge.listPendingToolCalls();
		assert.equal((await bridge.cancelRequest(pending.id) as Frame).status, "canceled");
		const error = await call;
		assert(error instanceof UnityToolError, String(error));
		assert.equal(error.code, "CANCELED");
		assert.equal(error.data.canceled, true);
		await bridge.waitForConnection(5_000);
		await sleep(200);
		assert.equal(editor.framesOf("tool_call").length, 1, "the canceled call is not re-sent after the reconnect");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("a call that goes silent while connected is RESULT_UNKNOWN, not a plain Error", async () => {
	const editor = new FakeEditor(() => undefined);
	await editor.start();
	const bridge = bridgeFor(editor, { requestTimeout: 200 });
	try {
		await bridge.connect();
		const error = await bridge.callTool("slow").then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeRequestError);
		assert.equal(error.code, "RESULT_UNKNOWN");
		assert.equal(error.transmitted, true);
		assert.equal(error.retriable, false);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("the disconnected budget bounds a call whose editor never comes back", async () => {
	const editor = new FakeEditor((frame, _reply, ed) => {
		if (frame.type === "tool_call") void ed.stop();
	});
	await editor.start();
	const bridge = bridgeFor(editor, { disconnectedBudget: 400 });
	try {
		await bridge.connect();
		const started = Date.now();
		const error = await bridge.callTool("manage_editor").then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeRequestError);
		assert.equal(error.code, "RESULT_UNKNOWN");
		assert.match(error.message, /may still complete in Unity/);
		assert.match(error.message, /detach:true/);
		assert.ok(Date.now() - started < 3_000);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

// ─── No editor is not a reload ─────────────────────────────────

const none: UnityPresence = { state: "none", editors: [], helpers: [{ pid: 7560, kind: "unity-hub-helper" }], workers: [] };

function scopedBridge(options: UnityBridgeOptions): { bridge: UnityBridge; projectPath: string } {
	const projectPath = path.join(os.tmpdir(), `unity-bridge-absent-${crypto.randomUUID()}`);
	return { bridge: new UnityBridge({ projectPath, heartbeatInterval: 60_000, ...options }), projectPath };
}

test("no editor and no port file: a call fails at once with EDITOR_NOT_RUNNING, writes nothing and creates no job", async () => {
	let probes = 0;
	const { bridge, projectPath } = scopedBridge({ editorPresence: async () => (probes++, none) });
	try {
		for (const detach of [false, true]) {
			const started = Date.now();
			const error = await bridge.callTool("manage_editor", { action: "get_state" }, { detach }).then(() => null, (e: unknown) => e);
			assert(error instanceof BridgeDisconnectedError);
			assert.equal(error.code, "EDITOR_NOT_RUNNING");
			assert.equal(error.retriable, true);
			assert.match(error.message, /unity_open_project/);
			assert.ok(error.message.includes(projectPath), "names the project");
			assert.match(error.message, /Nothing was sent/);
			assert.doesNotMatch(error.message, /recompile|domain reload\)/);
			assert.ok(Date.now() - started < 1_000, `took ${Date.now() - started} ms`);
			assert.equal(bridge.listPendingToolCalls().length, 0);
			assert.equal(bridge.knownJobs().length, 0, "no job");
		}
		assert.equal(probes, 2);
	} finally {
		bridge.destroy();
	}
});

test("an editor that runs but never brings its bridge up is EDITOR_STARTING, not a reload", async () => {
	const running: UnityPresence = { state: "running", editors: [{ pid: 4242, project: null }], helpers: [], workers: [] };
	const { bridge } = scopedBridge({ reconnectGrace: 300, editorPresence: async () => running });
	try {
		const error = await bridge.callTool("manage_editor").then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "EDITOR_STARTING", "an editor whose project is unknown may be this one: wait, then say starting");
		assert.match(error.message, /pid 4242/);
		assert.doesNotMatch(error.message, /recompile|domain reload/);
	} finally {
		bridge.destroy();
	}
});

test("only editors of other, known projects: EDITOR_NOT_RUNNING names them", async () => {
	const others: UnityPresence = { state: "running", editors: [{ pid: 41040, project: "C:\\Work\\SpaceGame" }], helpers: [], workers: [] };
	const { bridge } = scopedBridge({ editorPresence: async () => others });
	try {
		const error = await bridge.callTool("manage_editor").then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "EDITOR_NOT_RUNNING");
		assert.match(error.message, /SpaceGame \(pid 41040\)/);
	} finally {
		bridge.destroy();
	}
});

test("a remote host never fails fast on the local process list", async () => {
	assert.equal(isLoopbackHost("127.0.0.1"), true);
	assert.equal(isLoopbackHost("localhost"), true);
	assert.equal(isLoopbackHost("[::1]"), true);
	assert.equal(isLoopbackHost("10.0.0.5"), false);
	let probes = 0;
	const { bridge } = scopedBridge({ host: "10.0.0.5", reconnectGrace: 300, editorPresence: async () => (probes++, none) });
	try {
		const error = await bridge.callTool("manage_editor").then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "NOT_CONNECTED");
		assert.equal(probes, 0, "the probe is ignored for a non-loopback host");
	} finally {
		bridge.destroy();
	}
});

test("a reload of the editor this server was connected to keeps the reload wording and never probes", async () => {
	const editor = new FakeEditor(jobAnswers);
	await editor.start();
	let probes = 0;
	const bridge = bridgeFor(editor, { reconnectGrace: 400, editorPresence: async () => (probes++, none) });
	try {
		await bridge.connect();
		await bridge.callTool("manage_scene");
		assert.equal(probes, 0, "never while connected");
		const dropped = new Promise((resolve) => bridge.once("disconnected", resolve));
		await editor.stop();
		await dropped;
		const error = await bridge.callTool("manage_scene").then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "RECONNECT_TIMEOUT");
		assert.equal(probes, 0, "pid alive: a reload, no presence probe");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("a fresh process polling a job while the port file is missing waits when an editor process runs", async () => {
	// The CLI case: no connection yet, no port file (reload), editor process alive.
	const editor = new FakeEditor(jobAnswers);
	const running: UnityPresence = { state: "running", editors: [{ pid: process.pid, project: editor.projectPath }], helpers: [], workers: [] };
	const bridge = bridgeFor(editor, { editorPresence: async () => running });
	try {
		const poll = bridge.jobStatus("job-3");
		setTimeout(() => void editor.start(), 800);
		assert.equal((await poll as Frame).state, "completed");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("a readiness probe reports the scoped initial refresh before any bridge request is sent", async () => {
	const started = Date.now() - 1000;
	const { bridge, projectPath } = scopedBridge({ reconnectGrace: 100, editorPresence: async () => ({
		state: "running", editors: [{ pid: 4242, project: projectPath, startTimeMs: started }], workers: [], helpers: [],
	}) });
	const logs = path.join(projectPath, "Logs");
	fs.mkdirSync(logs, { recursive: true });
	const file = path.join(logs, "Editor.log");
	const header = `Date: ${new Date(started).toISOString()}\n-projectPath\n${projectPath}\n`;
	const importing = header + "Application.AssetDatabase Initial Refresh Start\n";
	const probe = () => bridge.callTool("evaluate_expression", { expression: "Application.dataPath" }).then(() => null, (e: unknown) => e);
	try {
		fs.writeFileSync(file, importing);
		const error = await probe();
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "EDITOR_IMPORTING");
		assert.equal(error.retriable, true);
		assert.deepEqual(error.routedTo, { project: projectPath, pid: 4242, port: null });
		assert.match(error.hint!, /5 seconds/);
		assert.equal(bridge.listPendingToolCalls().length, 0);
		for (const text of [
			importing + "Application.AssetDatabase Initial Refresh End\n",
			importing.replace(projectPath, projectPath + "-other"),
			importing.replace(new Date(started).toISOString(), new Date(started - 60_000).toISOString()),
			header + "Some other import or compile error\n",
			importing + "Application.AssetDatabase Initial Refresh En",
			importing + "x".repeat(2 * 1024 * 1024) + "\n",
		]) {
			fs.writeFileSync(file, text);
			const unconfirmed = await probe();
			assert(unconfirmed instanceof BridgeDisconnectedError);
			assert.equal(unconfirmed.code, "EDITOR_STARTING");
			assert.deepEqual(unconfirmed.routedTo, { project: projectPath, pid: 4242, port: null });
		}
		fs.writeFileSync(file, importing);
		const old = new Date(started - 35_000);
		fs.utimesSync(file, old, old);
		const stale = await probe();
		assert(stale instanceof BridgeDisconnectedError);
		assert.equal(stale.code, "EDITOR_STARTING");
		fs.unlinkSync(file);
		const missing = await probe();
		assert(missing instanceof BridgeDisconnectedError);
		assert.equal(missing.code, "EDITOR_STARTING");
	} finally {
		bridge.destroy();
		fs.rmSync(projectPath, { recursive: true, force: true });
	}
});

test("the connected data-path readiness probe surfaces startup refusal once, preserving its route and phase", async () => {
	let failure = "EDITOR_BUSY";
	const editor = new FakeEditor((frame, reply) => {
		if (frame.type === "tool_call") reply({ id: frame.id, error: "Unity is importing", code: failure,
			retryable: true, busyReason: "settling", startupPhase: "importing" });
	});
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const probe = () => bridge.callTool("evaluate_expression", { expression: "Application.dataPath" })
			.then(() => null, (e: unknown) => e);
		const error = await probe();
		assert(error instanceof UnityToolError);
		assert.equal(error.code, "EDITOR_BUSY");
		assert.equal(error.data.startupPhase, "importing");
		assert.equal(error.data.retryAfterMs, 5000);
		assert.equal(bridge.routedToOf(error).pid, process.pid);
		assert.equal(bridge.routedToOf(error).project, editor.projectPath);
		assert.equal(editor.framesOf("tool_call").length, 1);
		failure = "TIMEOUT";
		const other = await probe();
		assert(other instanceof UnityToolError);
		assert.equal(other.code, "TIMEOUT");
		assert.equal(other.data.retryAfterMs, undefined);
		assert.equal(editor.framesOf("tool_call").length, 2);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

for (const authenticated of [false, true]) {
	test(`a silent ${authenticated ? "authenticated" : "advertised"} editor reports exact import evidence and bounded read-only retry advice`, async () => {
		const started = Date.now() - 1000;
		const editor = new FakeEditor();
		editor.withholdWelcome = !authenticated;
		await editor.start();
		const bridge = bridgeFor(editor, { reconnectGrace: 150, requestDeadline: 550, editorPresence: async () => ({
			state: "running", editors: [{ pid: process.pid, project: editor.projectPath, startTimeMs: started }], helpers: [], workers: [],
		}) });
		const file = path.join(editor.projectPath, "Logs", "Editor.log");
		fs.mkdirSync(path.dirname(file), { recursive: true });
		const port = JSON.parse(fs.readFileSync(editor.portFile, "utf8")).port;
		try {
			if (authenticated) await bridge.connect();
			for (const active of [true, false]) {
				const phase = "Application.AssetDatabase Initial Refresh ";
				fs.writeFileSync(file, `Date: ${new Date(started).toISOString()}\n-projectPath\n${editor.projectPath}\n${phase}Start\n${active ? "" : phase + "End\n"}`);
				const error = await bridge.callTool("evaluate_expression", { expression: "Application.dataPath" })
					.then(() => null, (e: unknown) => e);
				const envelope = errorEnvelope(error);
				assert.equal(envelope.code === "EDITOR_IMPORTING", active);
				assert.equal(envelope.retryable, true);
				assert.equal(envelope.transmitted, authenticated);
				assert.equal(envelope.resultKnown, !authenticated);
				assert.equal(envelope.retryAfterMs, 5000);
				assert.deepEqual(envelope.routedTo, { project: editor.projectPath, pid: process.pid, port });
				assert.match(envelope.hint!, /readiness probe/);
				assert.equal(bridge.listPendingToolCalls().length, 0);
			}
			assert.equal(editor.framesOf("tool_call").length, authenticated ? 2 : 0);
		} finally {
			bridge.destroy();
			await editor.stop();
			fs.rmSync(editor.projectPath, { recursive: true, force: true });
		}
	});
}

test("readiness discovery obeys its original budget and cancellation while the host process listing hangs", async () => {
	const { bridge } = scopedBridge({ requestDeadline: 300, editorPresence: () => new Promise(() => {}) });
	try {
		const read = (signal?: AbortSignal) => bridge.callTool("evaluate_expression", { expression: "Application.dataPath" }, { signal })
			.then(() => null, (e: unknown) => e);
		const start = Date.now();
		const first = errorEnvelope(await read());
		assert.equal(first.transmitted, false);
		assert.ok(Date.now() - start < 1000);
		const controller = new AbortController();
		const waiting = read(controller.signal);
		controller.abort();
		assert.equal(errorEnvelope(await waiting).code, "CANCELED");
	} finally { bridge.destroy(); }
});

test("a dropped data-path probe retains its original authenticated route and read-only retry advice", async () => {
	const editor = new FakeEditor((frame, _reply, owner) => {
		if (frame.type === "tool_call") void owner.stop();
	});
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const route = bridge.routedTo;
		const error = await bridge.callTool("evaluate_expression", { expression: "Application.dataPath" })
			.then(() => null, (e: unknown) => e);
		const envelope = errorEnvelope(error);
		assert.equal(envelope.code, "CONNECTION_LOST");
		assert.equal(envelope.transmitted, true);
		assert.equal(envelope.resultKnown, false);
		assert.equal(envelope.retryable, true);
		assert.deepEqual(envelope.routedTo, route);
		assert.deepEqual(bridge.routedToOf(error), route);
		assert.match(envelope.hint!, /readiness probe/);
		assert.equal(bridge.listPendingToolCalls().length, 0);
		assert.equal(editor.framesOf("tool_call").length, 1);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});
