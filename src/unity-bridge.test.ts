import "./test-temp.js";
import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { CLI_COMMAND } from "./cli-support.js";
import { errorEnvelope } from "./error-envelope.js";
import {
	BridgeDisconnectedError,
	BridgeProtocolError,
	RequestDeadlineError,
	selectPortFileCandidate,
	type PortFileInfo,
	UnityBridge,
} from "./unity-bridge.js";

const candidates: PortFileInfo[] = [
	{ port: 52719, project: "/work/alpha", pid: 101 },
	{ port: 52720, project: "/work/beta", pid: 102 },
];

test("candidate selection chooses the sole fresh instance", () => {
	assert.deepEqual(selectPortFileCandidate([candidates[0]], undefined, "/work/other"), {
		kind: "selected",
		candidate: candidates[0],
	});
});

test("candidate selection matches an explicit project among multiple instances", () => {
	assert.deepEqual(selectPortFileCandidate(candidates, "/work/beta", "/work/other"), {
		kind: "selected",
		candidate: candidates[1],
	});
});

test("candidate selection reports ambiguity instead of choosing an arbitrary instance", () => {
	assert.deepEqual(selectPortFileCandidate(candidates, undefined, "/work/other"), {
		kind: "ambiguous",
		candidates,
		wantedProject: "/work/other",
	});
});

test("an explicit project never attaches to a sole instance serving a different project", () => {
	// Regression: the "sole fresh instance" zero-config shortcut used to win
	// even when UNITY_PROJECT_PATH named a DIFFERENT project, silently driving
	// the wrong editor.
	assert.deepEqual(selectPortFileCandidate([candidates[0]], "/work/beta", "/work/other"), {
		kind: "ambiguous",
		candidates: [candidates[0]],
		wantedProject: "/work/beta",
	});
	// Without an explicit scope the shortcut still applies.
	assert.deepEqual(selectPortFileCandidate([candidates[0]], undefined, "/work/other"), {
		kind: "selected",
		candidate: candidates[0],
	});
});

test("a dead editor's port file is ignored so its token is never reused", async () => {
	// Regression: the project-specific port file was read without any freshness
	// check. When that editor died and another one took over its port (the
	// plugin falls back 52719 -> 52720 ...), the bridge sent the dead session's
	// token to the live editor, which answered "handshake: token mismatch".
	const project = path.join(os.tmpdir(), `unity-mcp-stale-${crypto.randomUUID()}`);
	const hash = crypto.createHash("md5").update(project).digest("hex").slice(0, 8);
	const portFile = path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
	// A pid that cannot be alive: the file names a dead editor.
	fs.writeFileSync(portFile, JSON.stringify({ port: 65535, token: "deadbeef", pid: 0x7fffffff, project }));

	try {
		const bridge = new UnityBridge({ projectPath: project, port: 65534 });
		bridge.on("error", () => undefined);
		await assert.rejects(bridge.waitForConnection(300));
		bridge.destroy();
	} finally {
		fs.rmSync(portFile, { force: true });
	}
});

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
 * A fake Unity editor. Every connection gets an 'error' listener: a bridge
 * destroyed between reconnects closes a socket whose welcome it has not read
 * yet, which resets the connection, and an unhandled ECONNRESET on this side
 * fails whichever test is running. Connections are tracked so closeServer
 * reports one that outlives its bridge instead of waiting on it forever.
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

function bridgeForPort(port: number, options: ConstructorParameters<typeof UnityBridge>[0] = {}) {
	const projectPath = path.join(os.tmpdir(), `unity-bridge-test-${crypto.randomUUID()}`);
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	const portFile = path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
	// A live pid: discovery ignores port files that name none.
	fs.writeFileSync(portFile, JSON.stringify({ port, token: "test-token", project: projectPath, pid: process.pid }));
	const bridge = new UnityBridge({
		projectPath,
		heartbeatInterval: 60_000,
		maxReconnectDelay: 10,
		...options,
	});
	return {
		bridge,
		portFile,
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

function welcome(socket: net.Socket): void {
	socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "test", tools: [] })}\n`);
}

test("a new client reports a recent reload heartbeat but ignores an old reload sample", async () => {
	const server = fakeEditor((socket) => socket.resume());
	const port = await listen(server);
	const { bridge, portFile, cleanup } = bridgeForPort(port);
	try {
		const advert = JSON.parse(fs.readFileSync(portFile, "utf8"));
		for (const [age, code] of [[0, "EDITOR_RELOADING"], [60_000, "NOT_CONNECTED"]] as const) {
			fs.writeFileSync(portFile, JSON.stringify({ ...advert, state: "reloading", writtenAt: Date.now() - age }));
			await assert.rejects(bridge.waitForConnection(60), (err: unknown) =>
				err instanceof BridgeDisconnectedError && err.code === code && err.retriable);
		}
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("a failed welcome only diagnoses the port and PID that advertised it", async () => {
	const first = fakeEditor((socket) => readLines(socket, () => socket.end()));
	const replacement = fakeEditor((socket) => socket.resume());
	const oldPort = await listen(first);
	const newPort = await listen(replacement);
	const { bridge, portFile, cleanup } = bridgeForPort(oldPort);
	try {
		const advert = JSON.parse(fs.readFileSync(portFile, "utf8"));
		const disconnected = new Promise<void>((resolve) => bridge.once("disconnected", () => resolve()));
		bridge.connectInBackground();
		await disconnected;
		assert.equal(bridge.outage.lastFailure?.kind, "handshake");
		fs.writeFileSync(portFile, JSON.stringify({ ...advert, port: newPort }));
		await assert.rejects(bridge.waitForConnection(50), (err: unknown) => {
			const envelope = errorEnvelope(err);
			const attempt = envelope.lastSocketAttempt as { port: number } | undefined;
			assert.equal(envelope.lastSocketFailure, undefined);
			assert.notEqual(attempt?.port, oldPort);
			return err instanceof BridgeDisconnectedError && err.code === "NOT_CONNECTED";
		});
		assert.equal(bridge.outage.lastSocketFailure?.port, oldPort);
		assert.equal(bridge.outage.lastSocketFailure?.pid, process.pid);
		fs.rmSync(portFile);
		await assert.rejects(bridge.waitForConnection(50), (err: unknown) =>
			err instanceof BridgeDisconnectedError && err.code === "NOT_CONNECTED");
		assert.notEqual(bridge.outage.lastFailure?.kind, "handshake");
	} finally {
		cleanup();
		await closeServer(first);
		await closeServer(replacement);
	}
});

test("simultaneous connection waiters share one connecting socket", async () => {
	let connections = 0;
	const server = fakeEditor((socket) => {
		connections++;
		readLines(socket, (message) => {
			if (message.type === "hello") welcome(socket);
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await Promise.all([
			bridge.waitForConnection(1_000),
			bridge.waitForConnection(1_000),
			bridge.connect(),
		]);
		assert.equal(connections, 1);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("an unsent command reports the client's incomplete welcome despite the same Editor's ready heartbeat", async () => {
	let first: net.Socket | undefined;
	let pendingHello!: () => void;
	const handshake = new Promise<void>((resolve) => { pendingHello = resolve; });
	const server = fakeEditor((socket) => readLines(socket, (frame) => {
		if (frame.type !== "hello") return;
		if (first) pendingHello();
		else { first = socket; welcome(socket); }
	}));
	const port = await listen(server);
	const { bridge, portFile, cleanup } = bridgeForPort(port, { reconnectGrace: 100 });
	try {
		await bridge.waitForConnection(5000);
		const advert = JSON.parse(fs.readFileSync(portFile, "utf8"));
		fs.writeFileSync(portFile, JSON.stringify({ ...advert, state: "ready", writtenAt: Date.now() }));
		first!.destroy();
		await handshake;
		const err = await bridge.callTool("run_command", { code: "return 1;" }).catch((failure) => failure);
		const envelope = errorEnvelope(err);
		assert.equal(envelope.code, "RECONNECT_TIMEOUT");
		assert.equal(envelope.transmitted, false);
		assert.deepEqual(envelope.lastSocketAttempt, bridge.outage.lastSocketAttempt);
		assert.equal(bridge.outage.lastSocketAttempt?.port, port);
		assert.ok(bridge.outage.lastSocketAttempt?.helloSentAt);
		assert.equal(bridge.outage.lastSocketAttempt?.welcomeAt, null);
		assert.equal((envelope.connectionRetry as { connecting: boolean }).connecting, true);
		assert.doesNotMatch(JSON.stringify(envelope), /test-token|reconnectKey/);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("Editor capacity rejection explains the outage and reconnects after a slot frees", async () => {
	let atCapacity = true;
	const reason = "Unity Editor client limit (8) reached. Close an unused connection or retry when a slot is free.";
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type !== "hello") return;
			if (atCapacity) {
				socket.end(JSON.stringify({ type: "rejected", code: "EDITOR_CLIENT_LIMIT", error: reason }) + "\n");
			} else {
				welcome(socket);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		const rejected = new Promise<string>((resolve) => bridge.once("disconnected", resolve));
		const connected = bridge.waitForConnection(5_000);
		assert.equal(await Promise.race([rejected, connected.then(() => "connected")]), reason);
		assert.equal(bridge.outage.lastFailure?.message, reason);
		assert.equal(bridge.outage.lastFailure?.kind, "capacity");
		const attempt = bridge.outage.lastSocketAttempt;
		assert.ok(attempt && attempt.port === port && attempt.helloSentAt !== null);
		assert.equal(attempt.welcomeAt, null);
		assert.ok(bridge.outage.retry?.scheduledAt);
		await assert.rejects(bridge.waitForConnection(20), (err: unknown) => err instanceof BridgeDisconnectedError &&
			err.code === "EDITOR_CLIENT_LIMIT" && err.retriable && err.message.includes("(8)") && !!err.hint);
		atCapacity = false;
		await connected;
		assert.ok(bridge.outage.lastSocketAttempt?.welcomeAt);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("unsent calls fail on the first target-bound capacity rejection while the bridge can reconnect", async () => {
	let attempts = 0;
	let calls = 0;
	const capacity = { limit: 8, occupied: 7, source: "project" };
	const server = fakeEditor((socket) => readLines(socket, (frame) => {
		if (frame.type === "hello") {
			if (++attempts === 1) {
				socket.end(JSON.stringify({ type: "rejected", code: "EDITOR_CLIENT_LIMIT", error: "Reserved for reconnect.",
					clientCapacity: { ...capacity, extra: "ignored" }, reservedSlot: true }) + "\n");
			} else welcome(socket);
		} else if (frame.type === "tool_call") {
			calls++;
			socket.write(JSON.stringify({ id: frame.id, result: { admitted: true } }) + "\n");
		}
	}));
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port, { maxReconnectDelay: 200 });
	try {
		const before = bridge.listenerCount("error");
		await assert.rejects(bridge.callTool("first"), (error: unknown) => {
			assert.ok(error instanceof BridgeDisconnectedError && error.retriable);
			const envelope = errorEnvelope(error);
			assert.equal(envelope.code, "EDITOR_CLIENT_LIMIT");
			assert.deepEqual(envelope.clientCapacity, capacity);
			assert.equal(error.connectionDiagnostics?.lastSocketFailure?.reservedSlot, true);
			return true;
		});
		assert.equal(attempts, 1);
		assert.equal(calls, 0);
		assert.deepEqual(bridge.clientCapacity, capacity);
		assert.equal(bridge.listenerCount("error"), before);
		assert.equal(bridge.listenerCount("capacity"), 0);
		await bridge.waitForConnection(5_000);
		assert.equal(bridge.outage.lastFailure, null);
		assert.equal(bridge.clientCapacity, undefined);
		assert.deepEqual(await bridge.callTool("next"), { admitted: true });
		assert.equal(calls, 1);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("closing an idle client at eight connections admits a waiting collaborator while an active call continues", async () => {
	const admitted = new Set<net.Socket>();
	let finishWork: (() => void) | undefined;
	let signalStarted!: () => void;
	const started = new Promise<void>((resolve) => { signalStarted = resolve; });
	const server = fakeEditor((socket) => {
		socket.once("close", () => admitted.delete(socket));
		readLines(socket, (frame) => {
			const reply = (result: unknown) => socket.write(JSON.stringify({ id: frame.id, result }) + "\n");
			if (frame.type === "hello") {
				if (admitted.size === 8) {
					socket.end('{"type":"rejected","code":"EDITOR_CLIENT_LIMIT","error":"Eight clients are connected"}\n');
					return;
				}
				admitted.add(socket);
				welcome(socket);
			} else if (frame.type === "tool_call") {
				finishWork = () => reply({ complete: true });
				signalStarted();
			} else if (frame.type === "job_list") {
				reply({ jobs: [{ id: "fixture", status: "running" }] });
			}
		});
	});
	const port = await listen(server);
	const owner = bridgeForPort(port);
	const projectPath = JSON.parse(fs.readFileSync(owner.portFile, "utf8")).project;
	const peers = Array.from({ length: 8 }, () => new UnityBridge({ projectPath, maxReconnectDelay: 20 }));
	try {
		await Promise.all([owner.bridge, ...peers.slice(0, 7)].map((bridge) => bridge.waitForConnection(5000)));
		const work = owner.bridge.callTool("fixture_work");
		await started;
		const waiting = peers[7];
		const refusal = new Promise<void>((resolve) => waiting.once("disconnected", resolve));
		const ready = waiting.waitForConnection(5000);
		await refusal;
		assert.equal(waiting.outage.lastFailure?.kind, "capacity");
		peers[0].destroy();
		await ready;
		assert.deepEqual(await waiting.send({ type: "job_list" }), { jobs: [{ id: "fixture", status: "running" }] });
		finishWork!();
		assert.deepEqual(await work, { complete: true });
		assert.equal(admitted.size, 8);
	} finally {
		for (const peer of peers) peer.destroy();
		owner.cleanup();
		await closeServer(server);
	}
});

test("standalone CLI returns an unsent capacity error on the first handshake", async () => {
	const frames: unknown[] = [];
	const server = fakeEditor((socket) => readLines(socket, (message) => {
		frames.push(message.type);
		socket.end(JSON.stringify({ type: "rejected", code: "EDITOR_CLIENT_LIMIT", error: "Editor client limit (8) reached." }) + "\n");
	}));
	const port = await listen(server);
	const { portFile, cleanup } = bridgeForPort(port);
	const { project } = JSON.parse(fs.readFileSync(portFile, "utf8"));
	fs.mkdirSync(project);
	try {
		const cli = fileURLToPath(new URL("../bin/cli.cjs", import.meta.url));
		const result = await new Promise<{ code: unknown; stderr: string }>((resolve) => {
			execFile(process.execPath, [cli, "--project", project, "call", "run_command", '{"code":"return 1;"}'], {
				env: { ...process.env, UNITY_MCP_CLI_TIMEOUT: "60000" }, timeout: 30_000, windowsHide: true,
			}, (error, _stdout, stderr) => resolve({ code: error?.code, stderr }));
		});
		assert.equal(result.code, 3, result.stderr);
		const envelope = JSON.parse(result.stderr.slice(result.stderr.indexOf("{\n")));
		assert.equal(envelope.code, "EDITOR_CLIENT_LIMIT");
		assert.equal(envelope.retryable, true);
		assert.equal(envelope.resultKnown, true);
		assert.equal(envelope.transmitted, false);
		assert.equal(envelope.lastSocketFailure.kind, "capacity");
		assert.equal(envelope.lastSocketAttempt.port, port);
		assert.ok(envelope.lastSocketAttempt.helloSentAt);
		assert.equal(envelope.lastSocketAttempt.welcomeAt, null);
		assert.ok(envelope.connectionRetry);
		assert.deepEqual(envelope.routedTo, { project, port: null, pid: null });
		assert.deepEqual(frames, ["hello"]);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

// Windows PowerShell 5.1 strips the double quotes inside an inline JSON
// argument; a file or a pipe carries the params through the launcher intact.
test("CLI params from a UTF-16LE @file and from standard input reach the editor unchanged", async () => {
	const server = fakeEditor((socket) => readLines(socket, (frame) => {
		if (frame.type === "hello") welcome(socket);
		else if (frame.type === "tool_call") socket.write(JSON.stringify({ id: frame.id, result: { received: frame.params } }) + "\n");
	}));
	const port = await listen(server);
	const { portFile, cleanup } = bridgeForPort(port);
	const { project } = JSON.parse(fs.readFileSync(portFile, "utf8"));
	fs.mkdirSync(project);
	const params = { code: 'return "Grüße → ok";' };
	const file = path.join(project, "params.json");
	// What `>` writes in Windows PowerShell 5.1: UTF-16LE with a byte-order mark.
	fs.writeFileSync(file, Buffer.from(`﻿${JSON.stringify(params)}`, "utf16le"));
	const cli = fileURLToPath(new URL("../bin/cli.cjs", import.meta.url));
	const run = (paramsArg: string, input?: string) => new Promise<{ code: unknown; stdout: string; stderr: string }>((resolve) => {
		const child = execFile(process.execPath, [cli, "--project", project, "call", "run_command", paramsArg], {
			env: { ...process.env, UNITY_MCP_CLI_TIMEOUT: "60000" }, timeout: 30_000, windowsHide: true,
		}, (error, stdout, stderr) => resolve({ code: error ? error.code : 0, stdout, stderr }));
		child.stdin?.end(input === undefined ? undefined : Buffer.from(input, "utf8"));
	});
	try {
		for (const [arg, input] of [[`@${file}`, undefined], ["-", `${JSON.stringify(params)}\r\n`]] as const) {
			const result = await run(arg, input);
			assert.equal(result.code, 0, result.stderr);
			assert.deepEqual(JSON.parse(result.stdout).received, params, arg);
		}
	} finally {
		cleanup();
		await closeServer(server);
	}
});

/**
 * The editor's answer when a call has waited about 15 s behind other work
 * (MCPServer.BuildGiveUpFrame): an EDITOR_BUSY error frame. The call stays
 * queued and is now tracked as a job under its own request id.
 */
function giveUpFrame(id: unknown, busyReason = "busy"): Record<string, unknown> {
	return {
		id, code: "EDITOR_BUSY", retryable: false, busyReason, queued: true, executing: false,
		state: busyReason === "busy" ? "ready" : busyReason, jobId: id, jobState: "queued", terminal: false,
		error: `Unity's main thread is busy. This call stays queued and runs once the editor gets to it; it is now tracked as job '${String(id)}'. Do NOT re-send the call.`,
	};
}

// Regression: a call Unity held as a job because the editor was busy exited 1
// (EDITOR_BUSY, resultKnown:false); the job ran later and its answer was lost.
test("standalone CLI waits for a call Unity queued as a job and prints its terminal answer", async () => {
	const frames: Array<Record<string, unknown>> = [];
	let busyReason = "busy";
	let queuedPolls = 2;
	let statusPolls = 0;
	const server = fakeEditor((socket) => readLines(socket, (frame) => {
		const send = (message: Record<string, unknown>) => socket.write(JSON.stringify(message) + "\n");
		if (frame.type === "hello") return welcome(socket);
		if (frame.type === "tool_call" || frame.type === "job_status") frames.push(frame);
		if (frame.type === "tool_call") {
			send(giveUpFrame(frame.id, busyReason));
		} else if (frame.type === "job_status") {
			statusPolls++;
			send({
				id: frame.id,
				result: statusPolls <= queuedPolls
					? { jobId: frame.jobId, tool: "run_command", state: "queued", terminal: false }
					: {
						jobId: frame.jobId, tool: "run_command", state: "failed", terminal: true,
						result: { error: "Script sources changed after the last compile. It was NOT run.", code: "STALE_ASSEMBLIES", retryable: true, invoked: false, compileRequested: true },
					},
			});
		} else if (frame.id !== undefined) {
			send({ id: frame.id, result: {} });
		}
	}));
	const port = await listen(server);
	const { portFile, cleanup } = bridgeForPort(port);
	const { project } = JSON.parse(fs.readFileSync(portFile, "utf8"));
	fs.mkdirSync(project);
	const cli = fileURLToPath(new URL("../bin/cli.cjs", import.meta.url));
	const run = (args: string[]) => new Promise<{ code: unknown; stdout: string; stderr: string }>((resolve) => {
		execFile(process.execPath, [cli, "--project", project, ...args], {
			env: { ...process.env, UNITY_MCP_CLI_TIMEOUT: "60000" }, timeout: 60_000, windowsHide: true,
		}, (error, stdout, stderr) => resolve({ code: error ? error.code : 0, stdout, stderr }));
	});
	const reset = (reason: string, polls: number) => {
		frames.length = 0;
		busyReason = reason;
		queuedPolls = polls;
		statusPolls = 0;
	};
	const stderrEnvelope = (stderr: string) => JSON.parse(stderr.slice(stderr.indexOf("{\n"))) as Record<string, unknown>;
	const code = JSON.stringify({ code: "return 1;" });
	try {
		// Followed: the tool's own answer on stdout, with its exit code (STALE_ASSEMBLIES is retryable: 3).
		const followed = await run(["call", "run_command", code]);
		assert.equal(followed.code, 3, followed.stderr);
		const [call, ...polls] = frames;
		assert.equal(call?.type, "tool_call");
		assert.deepEqual(polls.map((f) => [f.type, f.jobId]), [["job_status", call.id], ["job_status", call.id], ["job_status", call.id]], "the call is never sent again");
		const answer = JSON.parse(followed.stdout) as Record<string, unknown>;
		assert.equal(answer.code, "STALE_ASSEMBLIES");
		assert.equal(answer.resultKnown, true);
		assert.equal(answer.compileRequested, true);
		assert.deepEqual(answer.followedJob && { ...(answer.followedJob as Record<string, unknown>), waitedMs: 0 }, { jobId: call.id, jobState: "failed", waitedMs: 0 });
		assert.equal(answer.jobId, undefined);
		assert.equal((answer.routedTo as { port: number }).port, port);
		const lines = followed.stderr.split(/\r?\n/);
		assert.ok(lines.some((line) => line.includes(`job ${String(call.id)}`) && line.includes("--job-wait")), followed.stderr);
		assert.ok(!lines.some((line) => line.startsWith("{")), followed.stderr);

		// --job-wait 0: the old early return, now exit 4 with the CLI's follow-up.
		reset("busy", 2);
		const early = await run(["call", "run_command", code, "--job-wait", "0"]);
		assert.equal(early.code, 4, early.stderr);
		assert.equal(early.stdout, "");
		const pending = stderrEnvelope(early.stderr);
		assert.equal(pending.code, "EDITOR_BUSY");
		assert.equal(pending.resultKnown, false);
		assert.deepEqual(pending.next, { tool: "unity_job", action: "wait", jobId: frames[0]?.id });
		const waitParams = JSON.stringify({ action: "wait", jobId: frames[0]?.id });
		assert.ok(String(pending.hint).includes(`call unity_job '${waitParams}'`), String(pending.hint));
		// The launcher by its full path, so the hint also works from another folder.
		assert.ok(String(pending.hint).includes(`Wait for its result: ${CLI_COMMAND} --project "`), String(pending.hint));
		// The same wait on standard input, for Windows PowerShell 5.1.
		const hint = String(pending.hint);
		assert.ok(hint.includes(`(in Windows PowerShell 5.1: '${waitParams}' | ${CLI_COMMAND} --project "`) && hint.endsWith(`" call unity_job -)`), hint);
		assert.deepEqual(frames.map((f) => f.type), ["tool_call"]);

		// A dialog needs an answer, not a wait: exit 4 at once.
		reset("blocked_by_dialog", 2);
		const dialog = await run(["call", "run_command", code]);
		assert.equal(dialog.code, 4, dialog.stderr);
		assert.equal(stderrEnvelope(dialog.stderr).busyReason, "blocked_by_dialog");
		assert.deepEqual(frames.map((f) => f.type), ["tool_call"]);

		// A unity_job wait that ends before the job does keeps its 1.0.1 exit code, 0: scripts that poll read terminal.
		reset("busy", Number.POSITIVE_INFINITY);
		const wait = await run(["call", "unity_job", JSON.stringify({ action: "wait", jobId: "a1-b2-1", timeoutMs: 1000 })]);
		assert.equal(wait.code, 0, wait.stderr);
		const waited = JSON.parse(wait.stdout) as Record<string, unknown>;
		assert.deepEqual([waited.state, waited.terminal, waited.waitTimedOut], ["queued", false, true]);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("a held call's EDITOR_BUSY is recorded in the job ledger", async () => {
	const server = fakeEditor((socket) => readLines(socket, (frame) => {
		const send = (message: Record<string, unknown>) => socket.write(JSON.stringify(message) + "\n");
		if (frame.type === "hello") welcome(socket);
		else if (frame.type === "tool_call" && (frame.params as { code?: string }).code === "held") send(giveUpFrame(frame.id));
		else if (frame.type === "tool_call") {
			// run_command's await budget ran out; its Task is tracked under continuationJobId.
			send({ id: frame.id, result: { success: false, error: "The await budget ran out.", code: "TIMEOUT", retryable: false, taskStillRunning: true, continuationJobId: `${String(frame.id)}-c` } });
		}
	}));
	const port = await listen(server);
	const { bridge, portFile, cleanup } = bridgeForPort(port);
	const { project } = JSON.parse(fs.readFileSync(portFile, "utf8"));
	try {
		await bridge.waitForConnection(5_000);
		const held = errorEnvelope(await bridge.callTool("run_command", { code: "held" }).then(() => null, (e: unknown) => e));
		assert.equal(held.code, "EDITOR_BUSY");
		const known = bridge.knownJob(String(held.jobId));
		assert.deepEqual(known && [known.tool, known.lastState, known.project, known.editorPid], ["run_command", "queued", project, process.pid]);

		const timedOut = await bridge.callTool("run_command", { code: "slow" }) as Record<string, unknown>;
		assert.equal(bridge.knownJob(String(timedOut.continuationJobId))?.lastState, "running");
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("one-shot bridge still reconnects through capacity after a successful welcome", async () => {
	let hellos = 0;
	const reconnectKeys = new Set<string>();
	let firstSocket: net.Socket | undefined;
	const server = fakeEditor((socket) => readLines(socket, (message) => {
		if (message.type !== "hello") return;
		hellos++;
		assert.match(String(message.reconnectKey), /^[a-f0-9]{64}$/);
		reconnectKeys.add(String(message.reconnectKey));
		if (hellos === 1) firstSocket = socket;
		if (hellos === 2) socket.end('{"type":"rejected","code":"EDITOR_CLIENT_LIMIT","error":"Full."}\n');
		else welcome(socket);
	}));
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port, { failOnInitialClientLimit: true });
	try {
		await bridge.waitForConnection(5_000);
		const disconnected = new Promise<void>((resolve) => bridge.once("disconnected", resolve));
		firstSocket!.destroy();
		await disconnected;
		await bridge.waitForConnection(5_000);
		assert.equal(hellos, 3);
		assert.equal(reconnectKeys.size, 1);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("a stale connecting socket close cannot tear down its replacement", async () => {
	let connections = 0;
	let firstClientSocket: net.Socket | undefined;
	let firstServerSocket: net.Socket | undefined;
	let acceptFirst!: () => void;
	const firstAccepted = new Promise<void>((resolve) => { acceptFirst = resolve; });
	const server = fakeEditor((socket) => {
		connections++;
		if (connections === 1) firstServerSocket = socket;
		readLines(socket, (message) => {
			if (message.type !== "hello") return;
			if (connections === 1) {
				acceptFirst();
			} else {
				welcome(socket);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		bridge.connectInBackground();
		await firstAccepted;
		firstClientSocket = (bridge as unknown as { socket: net.Socket }).socket;
		firstClientSocket.emit("error", new Error("forced pre-handshake failure"));
		await bridge.waitForConnection(1_500);
		assert.equal(connections, 2);
		const staleClosed = new Promise<void>((resolve) => firstClientSocket!.once("close", resolve));
		firstServerSocket!.destroy();
		await staleClosed;
		assert.equal(bridge.isConnected, true);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("oversized handshake data becomes one retained terminal error", async () => {
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") socket.write("x".repeat(65));
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port, { maxInboundFrameBytes: 64 });
	try {
		const connect = bridge.connect();
		const wait = bridge.waitForConnection(1_000);
		const [connectError, waitError] = await Promise.all([
			connect.then(() => null, (error: unknown) => error),
			wait.then(() => null, (error: unknown) => error),
		]);
		assert(connectError instanceof BridgeProtocolError);
		assert.strictEqual(waitError, connectError);
		await assert.rejects(bridge.connect(), (error) => error === connectError);
		await assert.rejects(bridge.waitForConnection(1_000), (error) => error === connectError);
		await assert.rejects(bridge.send({ type: "list_tools" }), (error) => error === connectError);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("oversized response data promptly rejects the request with the terminal error", async () => {
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				welcome(socket);
			} else if (message.type === "list_tools") {
				socket.write("y".repeat(65));
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port, { maxInboundFrameBytes: 64 });
	try {
		await bridge.connect();
		const error = await bridge.listTools().then(() => null, (reason: unknown) => reason);
		assert(error instanceof BridgeProtocolError);
		await assert.rejects(bridge.listTools(), (reason) => reason === error);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("working heartbeats extend inactivity but not the absolute deadline", async () => {
	const server = fakeEditor((socket) => {
		let heartbeat: ReturnType<typeof setInterval> | undefined;
		readLines(socket, (message) => {
			if (message.type === "hello") {
				welcome(socket);
			} else if (message.type === "tool_call") {
				heartbeat = setInterval(() => {
					socket.write(`${JSON.stringify({ type: "working", id: message.id })}\n`);
				}, 15);
			}
		});
		socket.on("close", () => heartbeat && clearInterval(heartbeat));
	});
	const port = await listen(server);
	// Heartbeats every 15 ms against a 300 ms inactivity window. A 60 ms
	// window was not wide enough: with the fake editor in the same process, a
	// loaded machine stalls the loop past it and the call fails as inactive
	// (11 of 240 runs under 16 parallel loops). The 900 ms deadline only
	// fires after three windows' worth of heartbeats re-armed inactivity.
	const requestTimeout = 300;
	const requestDeadline = 900;
	const { bridge, cleanup } = bridgeForPort(port, { requestTimeout, requestDeadline });
	try {
		await bridge.connect();
		const startedAt = Date.now();
		await assert.rejects(bridge.callTool("slow"), RequestDeadlineError);
		assert(Date.now() - startedAt >= requestTimeout * 2);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("reconnect and replay do not extend the absolute request deadline", async () => {
	let connections = 0;
	let resolveSecondConnection!: () => void;
	const secondConnection = new Promise<void>((resolve) => {
		resolveSecondConnection = resolve;
	});
	const server = fakeEditor((socket) => {
		connections++;
		if (connections === 2) resolveSecondConnection();
		readLines(socket, (message) => {
			if (message.type === "hello") {
				welcome(socket);
			} else if (message.type === "tool_call") {
				setTimeout(() => socket.destroy(), 10);
			}
		});
	});
	const port = await listen(server);
	// The deadline must fire well before the per-attempt timeout even though a
	// reconnect + replay happens in between. Under CPU load the reconnect can
	// land after the deadline — that still proves the deadline is absolute, so
	// the test asserts the timing instead of requiring a particular race winner.
	const requestDeadline = 1_000;
	const requestTimeout = 10_000;
	const { bridge, cleanup } = bridgeForPort(port, {
		requestTimeout,
		requestDeadline,
		maxReconnectDelay: 10,
	});
	try {
		await bridge.connect();
		const started = Date.now();
		const request = bridge.callTool("replay");
		const first = await Promise.race([
			secondConnection.then(() => "reconnected" as const),
			request.then(() => "resolved" as const, () => "rejected" as const),
		]);
		assert.notEqual(first, "resolved", "request unexpectedly completed");
		await assert.rejects(request, RequestDeadlineError);
		const elapsed = Date.now() - started;
		assert(elapsed < requestTimeout / 2, `deadline was extended: request took ${elapsed} ms (deadline ${requestDeadline} ms)`);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("a call whose deadline passed while the bridge was down is settled at the welcome, never re-sent", async (t) => {
	// The deadline timer runs in the timers phase; the welcome is read in the
	// poll phase. When the process is busy or suspended across the deadline,
	// the welcome can be handled before the overdue timer: the call used to go
	// back on the wire after its absolute deadline. Moving Date.now() past the
	// deadline at the reconnect's hello, while the real timer is still far
	// off, pins that interleaving.
	const requestDeadline = 3_000;
	let toolCalls = 0;
	let pastDeadline = () => {};
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				if (toolCalls > 0) pastDeadline();
				welcome(socket);
			} else if (message.type === "tool_call") {
				toolCalls++;
				socket.destroy();
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port, { requestDeadline, requestTimeout: 60_000 });
	const realNow = Date.now;
	try {
		await bridge.connect();
		pastDeadline = () => {
			pastDeadline = () => {};
			t.mock.method(Date, "now", () => realNow() + requestDeadline + 1_000);
		};
		const started = realNow();
		await assert.rejects(bridge.callTool("late"), RequestDeadlineError);
		assert.equal(toolCalls, 1, "the call went out again after its deadline");
		assert(realNow() - started < requestDeadline / 2, "settled at the welcome, not by the timer");
	} finally {
		t.mock.restoreAll();
		cleanup();
		await closeServer(server);
	}
});

test("an oversized outbound request rejects without bricking the bridge", async () => {
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				welcome(socket);
			} else if (message.type === "tool_call") {
				socket.write(`${JSON.stringify({ id: message.id, result: "ok" })}\n`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port, { maxOutboundFrameBytes: 256 });
	try {
		await bridge.connect();
		const error = await bridge
			.callTool("echo", { data: "x".repeat(1024) })
			.then(() => null, (reason: unknown) => reason);
		assert(error instanceof BridgeProtocolError);
		assert.match(error.message, /too large/i);
		// The connection stays healthy: no terminal error, and a normal
		// request on the same bridge still succeeds.
		assert.equal(bridge.isConnected, true);
		assert.equal(await bridge.callTool("echo"), "ok");
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("cancelRequest targets a pending tool call listed by listPendingToolCalls", async () => {
	const server = fakeEditor((socket) => {
		readLines(socket, (message) => {
			if (message.type === "hello") {
				welcome(socket);
			} else if (message.type === "tool_call") {
				// Never responds — stays pending until canceled.
			} else if (message.type === "cancel") {
				const targetId = message.targetId as string;
				socket.write(`${JSON.stringify({
					id: message.id,
					result: { targetId, status: "canceled", note: "queued" },
				})}\n`);
				// Unity resolves the canceled call with the guarded error.
				socket.write(`${JSON.stringify({
					id: targetId,
					result: { canceled: true, error: "Canceled by client request before execution — the tool did NOT run." },
				})}\n`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		const call = bridge.callTool("slow_tool", { n: 1 });
		// Let the write land before inspecting pending state.
		await new Promise((resolve) => setTimeout(resolve, 20));
		const pending = bridge.listPendingToolCalls();
		assert.equal(pending.length, 1);
		assert.equal(pending[0].tool, "slow_tool");
		assert(pending[0].elapsedMs >= 0);
		const result = await bridge.cancelRequest(pending[0].id) as Record<string, unknown>;
		assert.equal(result.status, "canceled");
		const callResult = await call as Record<string, unknown>;
		assert.equal(callResult.canceled, true);
		assert.equal(bridge.listPendingToolCalls().length, 0);
	} finally {
		cleanup();
		await closeServer(server);
	}
});

test("ambiguous port files promptly reject waiters with the actionable message", async () => {
	const projectPath = path.join(os.tmpdir(), `unity-bridge-ambiguous-${crypto.randomUUID()}`);
	const otherPortFiles = [52731, 52732].map((port, index) => {
		const otherProject = `${projectPath}-other-${index}`;
		const hash = crypto.createHash("md5").update(otherProject).digest("hex").slice(0, 8);
		const filePath = path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
		fs.writeFileSync(filePath, JSON.stringify({
			port,
			token: "t",
			project: otherProject,
			pid: process.pid,
		}));
		return filePath;
	});
	const bridge = new UnityBridge({
		projectPath,
		heartbeatInterval: 60_000,
		maxReconnectDelay: 10_000,
	});
	try {
		const startedAt = Date.now();
		const error = await bridge
			.waitForConnection(5_000)
			.then(() => null, (reason: unknown) => reason);
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.retriable, true);
		assert.match(error.message, /Multiple fresh Unity instances/);
		assert.match(error.message, /UNITY_PROJECT_PATH/);
		// Rejected promptly, not via the 5s timeout.
		assert(Date.now() - startedAt < 4_000);
	} finally {
		bridge.destroy();
		for (const filePath of otherPortFiles) fs.rmSync(filePath, { force: true });
	}
});

test("a welcome with toolsError keeps the cached hash and is not 'confirmed current'", async () => {
	let connections = 0;
	const hellos: Record<string, unknown>[] = [];
	const sockets: net.Socket[] = [];
	const server = fakeEditor((socket) => {
		connections++;
		const connection = connections;
		sockets.push(socket);
		readLines(socket, (message) => {
			if (message.type !== "hello") return;
			hellos.push(message);
			if (connection === 1) {
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "hash-1", tools: [{ name: "a" }] })}\n`);
			} else {
				// Unity's metadata fetch failed: no tools, empty hash.
				socket.write(`${JSON.stringify({ type: "welcome", toolsHash: "", toolsError: true })}\n`);
			}
		});
	});
	const port = await listen(server);
	const { bridge, cleanup } = bridgeForPort(port);
	try {
		await bridge.connect();
		assert.deepEqual(bridge.takeEagerTools(), [{ name: "a" }]);

		// Drop the connection; the reconnect handshake gets a toolsError welcome.
		sockets[0].destroy();
		const reconnected = new Promise<void>((resolve) => bridge.once("connected", resolve));
		await reconnected;

		assert.equal(hellos[1].toolsHash, "hash-1");
		// Absent tools + toolsError must NOT mean "cache confirmed current".
		assert.equal(bridge.toolsUpToDate, false);
		assert.equal(bridge.takeEagerTools(), null);

		// The empty hash from the failed welcome must not poison future hellos.
		sockets[1].destroy();
		await new Promise<void>((resolve) => bridge.once("connected", resolve));
		assert.equal(hellos[2].toolsHash, "hash-1");
	} finally {
		cleanup();
		await closeServer(server);
	}
});

/** A fake editor whose port file names a pid; `alive` is what the bridge's liveness check sees. */
async function editorWithPid() {
	const sockets: net.Socket[] = [];
	const server = fakeEditor((socket) => {
		sockets.push(socket);
		readLines(socket, (message) => {
			if (message.type === "hello") welcome(socket);
		});
	});
	const port = await listen(server);
	const projectPath = path.join(os.tmpdir(), `unity-bridge-exit-${crypto.randomUUID()}`);
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	const portFile = path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
	// The port file's own freshness check uses the real pid, so it stays "fresh".
	fs.writeFileSync(portFile, JSON.stringify({ port, token: "t", project: projectPath, pid: process.pid }));
	const state = { alive: true };
	const bridge = new UnityBridge({ projectPath, heartbeatInterval: 60_000, maxReconnectDelay: 10, isProcessAlive: () => state.alive });
	const stop = async () => {
		for (const socket of sockets) socket.destroy();
		await closeServer(server);
	};
	return { bridge, state, stop, cleanup: () => { bridge.destroy(); fs.rmSync(portFile, { force: true }); } };
}

test("an editor process that exits is told apart from a domain reload", async () => {
	const { bridge, state, stop, cleanup } = await editorWithPid();
	try {
		await bridge.connect();
		assert.equal(bridge.editorProcessId, process.pid);
		assert.ok(bridge.lastConnectedAt);
		const inFlight = bridge.callTool("slow_tool").then(() => null, (error: unknown) => error);
		await new Promise((resolve) => setTimeout(resolve, 20));

		// Crash: the socket drops, the listener is gone and so is the process.
		state.alive = false;
		const exited = new Promise((resolve) => bridge.once("editor_exited", resolve));
		await stop();
		await exited;
		const error = await inFlight;
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "EDITOR_EXITED");
		assert.equal(error.retriable, false, "the result of an interrupted call is unknown");
		assert.equal(bridge.lastEditorExit?.pid, process.pid);
		assert.ok(bridge.lastDisconnectedAt);

		// New calls fail at once instead of waiting out the reload grace.
		const started = Date.now();
		const next = await bridge.callTool("anything").then(() => null, (e: unknown) => e);
		assert(next instanceof BridgeDisconnectedError);
		assert.equal(next.code, "EDITOR_EXITED");
		assert.equal(next.retriable, true);
		assert.match(next.message, /not a domain reload/);
		assert.ok(Date.now() - started < 1_000, `took ${Date.now() - started}ms`);
	} finally {
		cleanup();
	}
});

test("a live editor pid with a refused advertised socket reports the transport failure", async () => {
	const { bridge, stop, cleanup } = await editorWithPid();
	try {
		await bridge.connect();
		const dropped = new Promise((resolve) => bridge.once("disconnected", resolve));
		await stop();
		await dropped;
		const error = await bridge.waitForConnection(300).then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "EDITOR_TRANSPORT_REFUSED");
		assert.match(error.message, /ECONNREFUSED/);
		assert.match(error.message, /Nothing was sent/);
		assert.equal(bridge.lastEditorExit, null);
	} finally {
		cleanup();
	}
});
