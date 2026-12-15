import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { formatUnityError, unityErrorAdvice } from "./server-core.js";
import {
	BridgeDisconnectedError,
	BUSY_REASON_KNOWN_WORK,
	EDITOR_STATES,
	errorFromFrame,
	UnityBridge,
	UnityToolError,
} from "./unity-bridge.js";

// ─── Pure: error frames ────────────────────────────────────────

// Deliberate change: a code-less frame used to stay a plain Error, which then
// rendered as unparseable "Unity error: boom" text with no code.
test("errorFromFrame gives a bare string error the TOOL_ERROR code", () => {
	const err = errorFromFrame({ id: "1", error: "boom" });
	assert.ok(err instanceof UnityToolError);
	assert.equal(err.message, "boom");
	assert.equal(err.code, "TOOL_ERROR");
	assert.equal(err.retryable, false);
	assert.deepEqual(err.data, {});
});

test("errorFromFrame builds a UnityToolError from a coded frame and keeps the extra data", () => {
	const err = errorFromFrame({
		id: "1",
		error: "still settling",
		code: "EDITOR_BUSY",
		retryable: true,
		busyReason: "settling",
		state: "settling",
	});
	assert.ok(err instanceof UnityToolError);
	assert.equal(err.code, "EDITOR_BUSY");
	assert.equal(err.retryable, true);
	assert.equal(err.busyReason, "settling");
	assert.deepEqual(err.data, { state: "settling" });
	assert.deepEqual(err.toJSON(), {
		error: "still settling",
		code: "EDITOR_BUSY",
		retryable: true,
		busyReason: "settling",
		state: "settling",
	});
});

test("a call queued behind known work keeps its job handle and is not retryable", () => {
	// The plugin turned the queued call into a job before answering.
	const err = errorFromFrame({
		id: "req-7",
		error: "Unity's main thread is busy with known work: run_command (detached job oig-1350, 2m10s).",
		code: "EDITOR_BUSY",
		retryable: false,
		busyReason: BUSY_REASON_KNOWN_WORK,
		queued: true,
		executing: false,
		jobId: "req-7",
		activeWork: [{ kind: "mcp_tool", tool: "run_command", jobId: "oig-1350" }],
	});
	assert.ok(err instanceof UnityToolError);
	assert.equal(err.retryable, false);
	assert.equal(err.busyReason, "busy");
	assert.equal(err.data.jobId, "req-7");
	assert.deepEqual(err.data.activeWork, [{ kind: "mcp_tool", tool: "run_command", jobId: "oig-1350" }]);
	const advice = unityErrorAdvice(err);
	assert.match(advice, /do NOT re-send/);
	assert.match(advice, /unity_job \{action:"wait", jobId:"req-7"\}/);
	assert.doesNotMatch(advice, /change the call/);
	assert.equal(JSON.parse(formatUnityError(err).content[0].text).jobId, "req-7");
});

test("formatUnityError keeps the retry advice for ordinary errors and never says 'change the call' for a held call", () => {
	assert.match(unityErrorAdvice(new UnityToolError("x", "EDITOR_BUSY", { retryable: true, busyReason: "settling" })), /retryable/);
	assert.match(unityErrorAdvice(new UnityToolError("x", "INVALID_ARGS")), /change the call/);
	// A resource read cannot become a job: still queued, still no re-send.
	const queued = unityErrorAdvice(new UnityToolError("x", "EDITOR_BUSY", { busyReason: "stalled", data: { queued: true } }));
	assert.match(queued, /do NOT re-send/);
	const executing = unityErrorAdvice(new UnityToolError("x", "EDITOR_BUSY", { busyReason: "blocked_by_dialog", data: { executing: true, queued: false, jobId: "j" } }));
	assert.match(executing, /is still executing/);
});

test("errorFromFrame treats a missing retryable flag as not retryable", () => {
	const err = errorFromFrame({ id: "1", error: "bad", code: "INVALID_ARGS", argProblems: [{ kind: "invalidEnum" }] });
	assert.ok(err instanceof UnityToolError);
	assert.equal(err.retryable, false);
	assert.deepEqual(err.data.argProblems, [{ kind: "invalidEnum" }]);
});

// ─── Live: welcome metadata + settle retry ──────────────────────

async function listen(server: net.Server): Promise<number> {
	await new Promise<void>((resolve, reject) => {
		server.once("error", reject);
		server.listen(0, "127.0.0.1", () => {
			server.removeListener("error", reject);
			resolve();
		});
	});
	const address = server.address();
	assert(address && typeof address === "object");
	return address.port;
}

const fakeEditorSockets = new WeakMap<net.Server, Set<net.Socket>>();

/**
 * A fake Unity editor. Every connection gets an 'error' listener (a bridge
 * torn down before reading what was written resets the connection) and is
 * tracked so closeServer reports one that outlives its bridge instead of
 * waiting on it forever.
 */
function fakeEditor(onConnection: (socket: net.Socket) => void): net.Server {
	const sockets = new Set<net.Socket>();
	const server = net.createServer((socket) => {
		sockets.add(socket);
		socket.on("error", () => undefined);
		socket.on("close", () => sockets.delete(socket));
		onConnection(socket);
	});
	fakeEditorSockets.set(server, sockets);
	return server;
}

/** Closes a fake editor; a connection still open 5 s later is destroyed and fails the test rather than hanging it. */
async function closeServer(server: net.Server): Promise<void> {
	const closed = new Promise<void>((resolve, reject) => {
		server.close((error) => error ? reject(error) : resolve());
	});
	let timer: ReturnType<typeof setTimeout> | undefined;
	const lingering = await Promise.race([
		closed.then(() => null),
		new Promise<net.Socket[]>((resolve) => {
			timer = setTimeout(() => resolve([...(fakeEditorSockets.get(server) ?? [])]), 5_000);
		}),
	]);
	clearTimeout(timer);
	if (!lingering) return;
	const peers = lingering.map((socket) => `${socket.remoteAddress}:${socket.remotePort}`).join(", ");
	for (const socket of lingering) socket.destroy();
	await closed;
	assert.fail(`${lingering.length} connection(s) to the fake editor were still open 5 s after the test destroyed its bridge (peers: ${peers})`);
}

function bridgeForPort(port: number) {
	const projectPath = path.join(os.tmpdir(), `unity-bridge-errors-test-${crypto.randomUUID()}`);
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	const portFile = path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
	// A live pid: discovery ignores port files that name none.
	fs.writeFileSync(portFile, JSON.stringify({ port, token: "test-token", project: projectPath, pid: process.pid }));
	const bridge = new UnityBridge({ projectPath, heartbeatInterval: 60_000, maxReconnectDelay: 10 });
	return {
		bridge,
		projectPath,
		cleanup: () => {
			bridge.destroy();
			fs.rmSync(portFile, { force: true });
		},
	};
}

function readLines(socket: net.Socket, onLine: (message: Record<string, unknown>) => void): void {
	let buffer = "";
	socket.setEncoding("utf8");
	socket.on("data", (chunk: string) => {
		buffer += chunk;
		const lines = buffer.split("\n");
		buffer = lines.pop() ?? "";
		for (const line of lines) {
			if (line) onLine(JSON.parse(line) as Record<string, unknown>);
		}
	});
}

test("the welcome's state, capabilities, plugin version, project and info are exposed", async () => {
	// The welcome names the project its port file names (another one is refused).
	let project = "";
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({
					type: "welcome",
					toolsHash: "t",
					tools: [],
					project,
					state: "settling",
					capabilities: ["editor_state", 7, "structured_errors"],
					pluginVersion: "0.8.0",
					info: "interactive editor",
					dialog: { title: "Save?" },
				})}\n`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup, projectPath } = bridgeForPort(port);
	project = projectPath;
	try {
		await bridge.connect();
		assert.equal(bridge.projectFromWelcome, projectPath);
		assert.equal(bridge.editorState, "settling");
		assert.deepEqual([...bridge.capabilities], ["editor_state", "structured_errors"]);
		assert.equal(bridge.pluginVersion, "0.8.0");
		assert.equal(bridge.editorInfo, "interactive editor");
		assert.deepEqual(bridge.dialogAtHandshake, { title: "Save?" });
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("an old plugin's welcome leaves state/capabilities empty", async () => {
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "t", tools: [] })}\n`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		assert.equal(bridge.editorState, null);
		assert.deepEqual([...bridge.capabilities], []);
		assert.equal(bridge.pluginVersion, null);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("callTool retries a settling EDITOR_BUSY answer until the editor is ready", async () => {
	let attempts = 0;
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "t", tools: [], state: "settling" })}\n`);
			} else if (message.type === "tool_call") {
				attempts += 1;
				if (attempts < 3) {
					socket.write(`${JSON.stringify({
						id: message.id,
						error: "still settling",
						code: "EDITOR_BUSY",
						retryable: true,
						busyReason: EDITOR_STATES.settling,
					})}\n`);
				} else {
					socket.write(`${JSON.stringify({ id: message.id, result: { ok: true, attempts } })}\n`);
				}
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		const result = await bridge.callTool("manage_scene", { action: "get_open_scenes" }, { settleRetryMs: 30_000 }) as Record<string, unknown>;
		assert.deepEqual(result, { ok: true, attempts: 3 });
		assert.equal(attempts, 3);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("callTool surfaces a non-settling EDITOR_BUSY error immediately", async () => {
	let attempts = 0;
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "t", tools: [] })}\n`);
			} else if (message.type === "tool_call") {
				attempts += 1;
				socket.write(`${JSON.stringify({
					id: message.id,
					error: "blocked",
					code: "EDITOR_BUSY",
					retryable: false,
					busyReason: EDITOR_STATES.blockedByDialog,
					queued: true,
				})}\n`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		await assert.rejects(
			bridge.callTool("manage_scene", { action: "save" }),
			(err: unknown) => err instanceof UnityToolError && err.code === "EDITOR_BUSY" && err.busyReason === "blocked_by_dialog" && err.data.queued === true,
		);
		assert.equal(attempts, 1);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("callTool gives up retrying settling once the retry budget is exhausted", async () => {
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "t", tools: [] })}\n`);
			} else if (message.type === "tool_call") {
				socket.write(`${JSON.stringify({
					id: message.id,
					error: "still settling",
					code: "EDITOR_BUSY",
					retryable: true,
					busyReason: EDITOR_STATES.settling,
				})}\n`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		await assert.rejects(
			bridge.callTool("manage_scene", {}, { settleRetryMs: 500 }),
			(err: unknown) => err instanceof UnityToolError && err.busyReason === "settling",
		);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("BridgeDisconnectedError carries the AMBIGUOUS_EDITOR code and candidates", () => {
	const err = new BridgeDisconnectedError("several", true, {
		code: "AMBIGUOUS_EDITOR",
		candidates: [{ project: "/a", port: 1, pid: 2, state: "ready" }],
	});
	assert.equal(err.code, "AMBIGUOUS_EDITOR");
	assert.equal(err.candidates?.[0].state, "ready");
	assert.equal(new BridgeDisconnectedError("plain", false).code, undefined);
});

test("working heartbeats carry progress to the per-call observer and the pending list", async () => {
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "t", tools: [] })}
`);
			} else if (message.type === "tool_call") {
				socket.write(`${JSON.stringify({ id: message.id, type: "working", elapsedMs: 1500, progress: { title: "batch", info: "op 1/3", pct: 0.33 } })}
`);
				setTimeout(() => {
					socket.write(`${JSON.stringify({ id: message.id, result: { done: true } })}
`);
				}, 60);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		const frames: unknown[] = [];
		const pendingDuring: unknown[] = [];
		const call = bridge.callTool("batch", {}, {
			onWorking: (frame) => {
				frames.push(frame);
				pendingDuring.push(bridge.listPendingToolCalls()[0]?.progress);
			},
		});
		const result = await call as Record<string, unknown>;
		assert.deepEqual(result, { done: true });
		assert.equal(frames.length, 1);
		assert.deepEqual((frames[0] as { progress?: unknown }).progress, { title: "batch", info: "op 1/3", pct: 0.33 });
		assert.deepEqual(pendingDuring[0], { title: "batch", info: "op 1/3", pct: 0.33 });
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("callTool retries a blocked_by_dialog answer briefly, then surfaces it", async () => {
	let attempts = 0;
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "t", tools: [] })}
`);
			} else if (message.type === "tool_call") {
				attempts += 1;
				socket.write(`${JSON.stringify({ id: message.id, error: "blocked", code: "EDITOR_BUSY", retryable: true, busyReason: EDITOR_STATES.blockedByDialog, dialog: { title: "Save?" } })}
`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		await assert.rejects(
			bridge.callTool("manage_scene", {}, { dialogRetryMs: 1500 }),
			(err: unknown) => err instanceof UnityToolError && err.busyReason === "blocked_by_dialog" && (err.data.dialog as { title: string }).title === "Save?",
		);
		assert.ok(attempts >= 2, `expected at least one retry, got ${attempts}`);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("detach rides the tool_call frame and job frames are answered without queueing", async () => {
	const frames: Record<string, unknown>[] = [];
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			frames.push(message);
			if (message.type === "hello") {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "t", tools: [] })}
`);
			} else if (message.type === "tool_call") {
				socket.write(`${JSON.stringify({ id: message.id, result: { jobId: message.id, state: "queued" } })}
`);
			} else if (message.type === "job_status") {
				socket.write(`${JSON.stringify({ id: message.id, result: { jobId: message.jobId, state: "completed", result: { ok: true } } })}
`);
			} else if (message.type === "job_cancel") {
				socket.write(`${JSON.stringify({ id: message.id, result: { jobId: message.jobId, state: "canceled", cancel: "canceled" } })}
`);
			} else if (message.type === "job_list") {
				socket.write(`${JSON.stringify({ id: message.id, result: { jobs: [] } })}
`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		const submitted = await bridge.callTool("manage_build", { action: "build" }, { detach: true }) as Record<string, unknown>;
		assert.equal(submitted.state, "queued");
		const call = frames.find((f) => f.type === "tool_call")!;
		assert.equal(call.detach, true);
		assert.deepEqual(call.params, { action: "build" });
		const status = await bridge.jobStatus(String(submitted.jobId)) as Record<string, unknown>;
		assert.equal(status.state, "completed");
		const cancel = await bridge.jobCancel("x") as Record<string, unknown>;
		assert.equal(cancel.cancel, "canceled");
		assert.deepEqual(await bridge.jobList(), { jobs: [] });
		// a normal call never carries detach
		await bridge.callTool("manage_scene", {});
		const plain = frames.filter((f) => f.type === "tool_call")[1];
		assert.equal("detach" in plain, false);
	} finally {
		cleanup();
		await closeServer(server);
	}
});
