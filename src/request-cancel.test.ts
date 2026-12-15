// A client cancel (MCP notifications/cancelled — Esc in Claude Code) reaches
// Unity: the request's AbortSignal drops a queued call or cooperatively
// cancels a running one with unity_cancel's frame, the call settles at once,
// and it is never re-sent after a reload. A detached job outlives its
// submitting request.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import type { JSONRPCMessage } from "@modelcontextprotocol/sdk/types.js";
import { startHttpServer } from "./http-server.js";
import { createUnityMcpCore } from "./server-core.js";
import { isClientCanceled, UnityBridge, type UnityBridgeOptions, type WorkingFrame } from "./unity-bridge.js";

type Frame = Record<string, unknown>;

function portFileFor(projectPath: string): string {
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	return path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
}

/** Like the plugin across a domain reload: stop() drops sockets and deletes the port file, start() rewrites it. */
class FakeEditor {
	readonly projectPath = path.join(os.tmpdir(), `unity-request-cancel-${crypto.randomUUID()}`);
	readonly portFile = portFileFor(this.projectPath);
	readonly frames: Frame[] = [];
	/** Heartbeat timers of the calls it runs: a domain reload (stop) ends them. */
	readonly timers = new Set<ReturnType<typeof setInterval>>();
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
					if (frame.type === "hello") reply({ type: "welcome", toolsHash: "t", tools: [] });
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
		for (const timer of this.timers) clearInterval(timer);
		this.timers.clear();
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

async function until(predicate: () => boolean, timeoutMs = 3_000, what = "condition"): Promise<void> {
	const deadline = Date.now() + timeoutMs;
	while (!predicate()) {
		if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}`);
		await sleep(20);
	}
}

/** An editor running long tools; `heartbeatsSent` counts the working frames it wrote per request id. */
type ToolEditor = FakeEditor & { heartbeatsSent: Map<string, number> };

/**
 * A long-running tool: heartbeats (with progress) until a cancel arrives,
 * which it answers cancel_requested and then ends the call canceled, as the
 * plugin's cooperative tools do. `cooperative:false` is a tool without a
 * cooperative check: it answers cancel_requested but keeps running (and
 * heartbeating) to completion. Detached calls are acked with their jobId.
 */
function cooperativeEditor({ cooperative = true }: { cooperative?: boolean } = {}): ToolEditor {
	const running = new Map<string, ReturnType<typeof setInterval>>();
	const heartbeatsSent = new Map<string, number>();
	const editor = new FakeEditor((frame, reply, ed) => {
		if (frame.type === "tool_call" && frame.detach === true) {
			reply({ id: frame.id, result: { jobId: frame.id, state: "queued" } });
		} else if (frame.type === "tool_call") {
			const id = String(frame.id);
			let elapsedMs = 0;
			const timer = setInterval(() => {
				elapsedMs += 50;
				heartbeatsSent.set(id, (heartbeatsSent.get(id) ?? 0) + 1);
				reply({ type: "working", id, elapsedMs, progress: { title: "Working", info: `${elapsedMs} ms`, pct: Math.min(0.99, elapsedMs / 10_000) } });
			}, 50);
			running.set(id, timer);
			ed.timers.add(timer);
		} else if (frame.type === "cancel") {
			const target = String(frame.targetId);
			const timer = running.get(target);
			reply({ id: frame.id, result: { targetId: target, status: timer ? "cancel_requested" : "not_found" } });
			if (timer && cooperative) {
				clearInterval(timer);
				running.delete(target);
				setTimeout(() => reply({ id: target, result: { canceled: true, code: "CANCELED", error: "Canceled by client request while executing." } }), 50);
			}
		}
	});
	return Object.assign(editor, { heartbeatsSent });
}

// ─── The bridge ────────────────────────────────────────────────

test("a signal aborted before the call never sends it: CANCELED, transmitted:false", async () => {
	const editor = cooperativeEditor();
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const error = await bridge.callTool("manage_scene", { action: "get_active" }, { signal: AbortSignal.abort() }).then(() => null, (e: unknown) => e);
		assert(isClientCanceled(error), String(error));
		assert.equal(error.transmitted, false);
		await sleep(100);
		assert.equal(editor.framesOf("tool_call").length, 0);
		assert.equal(editor.framesOf("cancel").length, 0);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("aborting a running call sends unity_cancel's frame for its id, settles at once and stops its heartbeats", async () => {
	// A tool without a cooperative check keeps heartbeating after the cancel: the bridge must drop those frames.
	const editor = cooperativeEditor({ cooperative: false });
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const controller = new AbortController();
		const heartbeats: WorkingFrame[] = [];
		const call = bridge.callTool("wait_for", { timeoutSeconds: 60 }, { signal: controller.signal, onWorking: (f) => heartbeats.push(f) }).then(() => null, (e: unknown) => e);
		await until(() => heartbeats.length >= 2, 3_000, "heartbeats");
		const [pending] = bridge.listPendingToolCalls();
		const abortedAt = Date.now();
		controller.abort();
		const seen = heartbeats.length;
		const error = await call;
		assert.ok(Date.now() - abortedAt < 100, `settled ${Date.now() - abortedAt} ms after the abort`);
		assert(isClientCanceled(error), String(error));
		assert.equal(error.transmitted, true);
		assert.equal(bridge.listPendingToolCalls().length, 0, "no longer pending");
		await until(() => editor.framesOf("cancel").length === 1, 2_000, "cancel frame");
		assert.equal(editor.framesOf("cancel")[0].targetId, pending.id, "the in-flight request id, as unity_cancel sends it");
		const sentAtCancel = editor.heartbeatsSent.get(pending.id) ?? 0;
		await sleep(250);
		assert.ok((editor.heartbeatsSent.get(pending.id) ?? 0) >= sentAtCancel + 3, "Unity kept sending heartbeats for the call");
		assert.equal(heartbeats.length, seen, "none of them reached the caller after the abort");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("an abort while waiting for a reload settles at once, and nothing is sent once the editor is back", async () => {
	const editor = cooperativeEditor();
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const dropped = new Promise((resolve) => bridge.once("disconnected", resolve));
		await editor.stop();
		await dropped;
		const controller = new AbortController();
		const call = bridge.callTool("manage_scene", { action: "get_active" }, { signal: controller.signal }).then(() => null, (e: unknown) => e);
		await sleep(200);
		const abortedAt = Date.now();
		controller.abort();
		const error = await call;
		assert.ok(Date.now() - abortedAt < 100);
		assert(isClientCanceled(error), String(error));
		assert.equal(error.transmitted, false);
		await editor.start();
		await bridge.waitForConnection(5_000);
		await sleep(200);
		assert.equal(editor.framesOf("tool_call").length, 0);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("a sent call aborted while a reload holds the socket down is not re-sent; its cancel goes out on reconnect", async () => {
	const editor = new FakeEditor((frame, reply, ed) => {
		// The call starts a compile: the domain reload drops the socket before any answer.
		if (frame.type === "tool_call") void ed.stop();
		else if (frame.type === "cancel") reply({ id: frame.id, result: { targetId: frame.targetId, status: "not_found" } });
	});
	await editor.start();
	const bridge = bridgeFor(editor, { maxReconnectDelay: 100 });
	try {
		await bridge.connect();
		const controller = new AbortController();
		const dropped = new Promise((resolve) => bridge.once("disconnected", resolve));
		const call = bridge.callTool("manage_editor", { action: "refresh_assets" }, { signal: controller.signal }).then(() => null, (e: unknown) => e);
		await dropped;
		const [pending] = bridge.listPendingToolCalls();
		assert.ok(pending, "pending, waiting to be re-sent");
		controller.abort();
		const error = await call;
		assert(isClientCanceled(error), String(error));
		assert.equal(error.transmitted, true);
		await editor.start();
		await bridge.waitForConnection(5_000);
		await until(() => editor.framesOf("cancel").length === 1, 3_000, "deferred cancel");
		assert.equal(editor.framesOf("cancel")[0].targetId, pending.id);
		await sleep(200);
		assert.equal(editor.framesOf("tool_call").length, 1, "the canceled call is never re-sent after the reload");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("a cancel whose own write fails (the socket dying under it) goes out once the editor is back", async () => {
	const editor = cooperativeEditor();
	await editor.start();
	const bridge = bridgeFor(editor, { maxReconnectDelay: 100 });
	try {
		await bridge.connect();
		const controller = new AbortController();
		const heartbeats: WorkingFrame[] = [];
		const call = bridge.callTool("wait_for", { timeoutSeconds: 60 }, { signal: controller.signal, onWorking: (f) => heartbeats.push(f) }).then(() => null, (e: unknown) => e);
		await until(() => heartbeats.length >= 1, 3_000, "heartbeats");
		const [pending] = bridge.listPendingToolCalls();
		// Like EPIPE: the cancel's write callback fails first (SEND_FAILED), then the socket closes.
		const socket = (bridge as unknown as { socket: net.Socket }).socket;
		const write = socket.write.bind(socket) as (data: unknown, encoding: unknown, cb?: (err?: Error | null) => void) => boolean;
		Object.assign(socket, {
			write: (data: unknown, encoding: unknown, cb?: (err?: Error | null) => void) => {
				if (!String(data).includes('"type":"cancel"')) return write(data, encoding, cb);
				process.nextTick(() => {
					cb?.(Object.assign(new Error("write EPIPE"), { code: "EPIPE" }));
					socket.destroy();
				});
				return false;
			},
		});
		controller.abort();
		assert(isClientCanceled(await call));
		await until(() => editor.framesOf("cancel").length === 1, 5_000, "the cancel, after the reconnect");
		assert.equal(editor.framesOf("hello").length, 2, "it went out on the new connection");
		assert.equal(editor.framesOf("cancel")[0].targetId, pending.id);
		assert.equal(editor.framesOf("tool_call").length, 1, "the call itself is not re-sent");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("aborting a call still queued in Unity drops it there (canceled); a reload right after never re-sends it", async () => {
	// Unity holds the call in its main-thread queue: no heartbeat yet, and a cancel answers canceled.
	const queued = new Set<string>();
	const editor = new FakeEditor((frame, reply) => {
		if (frame.type === "tool_call") queued.add(String(frame.id));
		else if (frame.type === "cancel") {
			const target = String(frame.targetId);
			const status = queued.delete(target) ? "canceled" : "not_found";
			reply({ id: frame.id, result: { targetId: target, status } });
			// The plugin then ends the dropped call itself; that late answer is ignored.
			if (status === "canceled") reply({ id: target, error: "Canceled by client request before execution — the tool did NOT run.", code: "CANCELED", canceled: true });
		}
	});
	await editor.start();
	const bridge = bridgeFor(editor, { maxReconnectDelay: 100 });
	try {
		await bridge.connect();
		const controller = new AbortController();
		const call = bridge.callTool("manage_scene", { action: "save" }, { signal: controller.signal }).then(() => null, (e: unknown) => e);
		await until(() => queued.size === 1, 2_000, "queued in Unity");
		const [pending] = bridge.listPendingToolCalls();
		const abortedAt = Date.now();
		controller.abort();
		const error = await call;
		assert.ok(Date.now() - abortedAt < 100);
		assert(isClientCanceled(error), String(error));
		assert.equal(error.transmitted, true);
		await until(() => editor.framesOf("cancel").length === 1, 2_000, "cancel frame");
		assert.equal(editor.framesOf("cancel")[0].targetId, pending.id);
		await until(() => queued.size === 0, 1_000, "dropped from Unity's queue");
		const dropped = new Promise((resolve) => bridge.once("disconnected", resolve));
		await editor.stop();
		await dropped;
		await editor.start();
		await bridge.waitForConnection(5_000);
		await sleep(200);
		assert.equal(editor.framesOf("tool_call").length, 1, "never re-sent after the reload");
		assert.equal(bridge.listPendingToolCalls().length, 0);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("an abort during the settling retries ends the wait at once and sends nothing more", async () => {
	const editor = new FakeEditor((frame, reply) => {
		if (frame.type === "tool_call") reply({ id: frame.id, error: "Unity is still importing.", code: "EDITOR_BUSY", retryable: true, busyReason: "settling" });
	});
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const controller = new AbortController();
		const call = bridge.callTool("manage_scene", {}, { signal: controller.signal }).then(() => null, (e: unknown) => e);
		await until(() => editor.framesOf("tool_call").length === 1, 2_000, "first attempt");
		await sleep(100);
		const abortedAt = Date.now();
		controller.abort();
		const error = await call;
		assert.ok(Date.now() - abortedAt < 100, "not after the 1 s retry delay");
		assert(isClientCanceled(error), String(error));
		assert.equal(error.transmitted, false, "Unity refused the attempt: it did not run");
		await sleep(1_200);
		assert.equal(editor.framesOf("tool_call").length, 1);
		assert.equal(editor.framesOf("cancel").length, 0, "nothing to cancel");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("a detached job is not canceled when its submitting request is aborted after the jobId came back", async () => {
	const editor = cooperativeEditor();
	await editor.start();
	const bridge = bridgeFor(editor);
	try {
		await bridge.connect();
		const controller = new AbortController();
		const ack = await bridge.callTool("run_tests", { action: "run" }, { detach: true, signal: controller.signal }) as Frame;
		controller.abort();
		await sleep(150);
		assert.equal(editor.framesOf("cancel").length, 0);
		assert.equal(bridge.knownJob(String(ack.jobId))?.lastState, "queued");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

// ─── Through the MCP server ────────────────────────────────────

test("over MCP: the client's cancel of a Unity call (direct and via unity_call) cancels it in Unity and stops its progress", async () => {
	// Non-cooperative: Unity keeps heartbeating both calls after their cancels.
	const editor = cooperativeEditor({ cooperative: false });
	await editor.start();
	const bridge = bridgeFor(editor);
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => editor.projectPath });
	const session = core.createSession({ id: "cancel", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "cancel-test", version: "1" });
	try {
		await bridge.connect();
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		// Every progress notification that reaches the client, whoever handles it.
		const progressTokens: unknown[] = [];
		const onmessage = clientSide.onmessage!;
		clientSide.onmessage = (message: JSONRPCMessage) => {
			if ("method" in message && message.method === "notifications/progress") progressTokens.push(message.params?.progressToken);
			onmessage(message);
		};
		const requests = [
			{ name: "unity_wait_for", arguments: { timeoutSeconds: 60 } },
			{ name: "unity_call", arguments: { tool: "wait_for", params: { timeoutSeconds: 60 } } },
		];
		for (const [index, request] of requests.entries()) {
			const controller = new AbortController();
			let progress = 0;
			const call = client.callTool(request, undefined, { signal: controller.signal, onprogress: () => progress++ }).then(() => null, (e: unknown) => e);
			await until(() => progress >= 2, 3_000, "progress");
			const [pending] = bridge.listPendingToolCalls();
			controller.abort();
			const seen = progressTokens.length;
			assert.ok(await call instanceof Error, "the client's call ends with its abort");
			await until(() => editor.framesOf("cancel").length === index + 1, 2_000, "cancel frame");
			assert.equal(editor.framesOf("cancel")[index].targetId, pending.id);
			await until(() => bridge.listPendingToolCalls().length === 0, 1_000, "nothing pending");
			const sentAtCancel = editor.heartbeatsSent.get(pending.id) ?? 0;
			await sleep(250);
			assert.ok((editor.heartbeatsSent.get(pending.id) ?? 0) >= sentAtCancel + 3, "Unity kept sending heartbeats for the call");
			// At most one notification already in flight when the abort fired.
			assert.ok(progressTokens.length <= seen + 1, `no progress notification after the cancel (${progressTokens.length - seen} more)`);
		}
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
		await editor.stop();
	}
});

test("over HTTP: a client cancel reaches the Unity call of that session", async () => {
	const editor = cooperativeEditor();
	await editor.start();
	const bridge = bridgeFor(editor);
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => editor.projectPath });
	core.attachBridgeEvents();
	const server = await startHttpServer(core, {
		host: "127.0.0.1", port: 0, allowedHosts: [], allowedOrigins: [], maxBodyBytes: 64 * 1024, idleTimeoutMs: 0, maxSessions: 4,
	}, { log: () => {} });
	const client = new Client({ name: "http-cancel", version: "1" });
	try {
		await bridge.connect();
		await client.connect(new StreamableHTTPClientTransport(new URL(server.url)));
		const controller = new AbortController();
		let progress = 0;
		const call = client.callTool({ name: "unity_wait_for", arguments: { timeoutSeconds: 60 } }, undefined, { signal: controller.signal, onprogress: () => progress++ }).then(() => null, (e: unknown) => e);
		await until(() => progress >= 1, 3_000, "progress");
		const [pending] = bridge.listPendingToolCalls();
		controller.abort();
		assert.ok(await call instanceof Error);
		await until(() => editor.framesOf("cancel").length === 1, 3_000, "cancel frame over HTTP");
		assert.equal(editor.framesOf("cancel")[0].targetId, pending.id);
		await until(() => bridge.listPendingToolCalls().length === 0, 1_000, "nothing pending");
	} finally {
		await client.close();
		await server.close();
		core.dispose();
		bridge.destroy();
		await editor.stop();
	}
});
