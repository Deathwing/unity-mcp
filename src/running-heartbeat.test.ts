import "./test-temp.js";
import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import { createInterface } from "node:readline";
import test, { type TestContext } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { followableHeldJob } from "./cli-support.js";
import { errorEnvelope } from "./error-envelope.js";
import { portFilePath, UnityBridge } from "./unity-bridge.js";

type Frame = Record<string, unknown>;

const elapsedMs = 52_000;
const command = { code: "return 42;", timeoutMs: 240_000 };

function stalledFrame(id: unknown): Frame {
	return {
		id,
		error: "Unity's main thread appears stalled.",
		code: "EDITOR_BUSY",
		retryable: false,
		busyReason: "stalled",
		state: "stalled",
		executing: true,
		queued: false,
		jobId: id,
		jobState: "running",
		terminal: false,
	};
}

async function fakeEditor(t: TestContext, onCall: (frame: Frame, send: (frame: Frame) => void) => void) {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "running-heartbeat-"));
	const file = portFilePath(project);
	const sockets = new Set<net.Socket>();
	const frames: Frame[] = [];
	const server = net.createServer((socket) => {
		sockets.add(socket);
		socket.on("error", () => undefined);
		socket.once("close", () => sockets.delete(socket));
		const send = (frame: Frame) => socket.write(JSON.stringify(frame) + "\n");
		createInterface({ input: socket, crlfDelay: Infinity }).on("line", (line) => {
			const frame = JSON.parse(line) as Frame;
			if (frame.type === "hello") {
				send({ type: "welcome", toolsHash: "test", tools: [], project, pid: process.pid, pluginVersion: "1.3.0" });
			} else if (frame.type === "tool_call") {
				frames.push(frame);
				onCall(frame, send);
			} else if (frame.type === "job_status") {
				frames.push(frame);
				send({
					id: frame.id,
					result: { jobId: frame.jobId, tool: "run_command", state: "completed", terminal: true, result: { success: true, value: 42 } },
				});
			} else if (frame.id !== undefined) {
				send({ id: frame.id, result: {} });
			}
		});
	});

	t.after(async () => {
		for (const socket of sockets) socket.destroy();
		if (server.listening) await new Promise<void>((resolve) => server.close(() => resolve()));
		fs.rmSync(file, { force: true });
		fs.rmdirSync(project);
	});
	await new Promise<void>((resolve, reject) => {
		server.once("error", reject);
		server.listen(0, "127.0.0.1", resolve);
	});
	const address = server.address();
	assert(address && typeof address === "object");
	fs.writeFileSync(file, JSON.stringify({ port: address.port, project, pid: process.pid, token: "test-token", pluginVersion: "1.3.0" }));
	return { project, frames };
}

test("the bridge retains an executing command within its budget as a running job", async (t) => {
	const controls: Array<{ name: string; args?: Frame; tool?: string; skipWorking?: boolean; reply?: Frame; reason?: string }> = [
		{ name: "no requested timeout", args: { code: command.code } },
		{ name: "nonpositive timeout", args: { ...command, timeoutMs: 0 } },
		{ name: "elapsed reaches timeout", args: { ...command, timeoutMs: elapsedMs } },
		{ name: "elapsed exceeds timeout", args: { ...command, timeoutMs: elapsedMs - 1 } },
		{ name: "no elapsed evidence", skipWorking: true },
		{ name: "different tool", tool: "run_tests" },
		{ name: "other job", reply: { jobId: "another-job" } },
		{ name: "missing job", reply: { jobId: undefined } },
		{ name: "execution unconfirmed", reply: { executing: false } },
		{ name: "queued work", reply: { queued: true } },
		{ name: "terminal job", reply: { terminal: true } },
		{ name: "modal state despite legacy reason", reply: { state: "blocked_by_dialog" } },
		{ name: "dialog metadata despite legacy state", reply: { blockedKind: "dialog" } },
		{ name: "modal dialog", reply: { busyReason: "blocked_by_dialog", state: "blocked_by_dialog" }, reason: "blocked_by_dialog" },
	];
	const byName = new Map(controls.map((control) => [control.name, control]));
	const { project, frames } = await fakeEditor(t, (frame, send) => {
		const control = byName.get((frame.params as Frame).testCase as string);
		if (!control?.skipWorking) send({ id: frame.id, type: "working", elapsedMs });
		send({ ...stalledFrame(frame.id), ...control?.reply });
	});
	const bridge = new UnityBridge({ projectPath: project, heartbeatInterval: 60_000 });
	bridge.on("error", () => undefined);
	const call = async (tool: string, args: Frame) => {
		let envelope: Frame = {};
		await assert.rejects(bridge.callTool(tool, args), (error: unknown) => {
			envelope = errorEnvelope(error);
			return true;
		});
		return envelope;
	};
	try {
		await bridge.waitForConnection(5_000);
		const envelope = await call("run_command", command);
		const id = String(frames[0]?.id);
		assert.ok(frames[0]?.id);
		assert.deepEqual(
			[envelope.code, envelope.busyReason, envelope.state, envelope.retryable, envelope.jobId, envelope.jobState, envelope.terminal, envelope.elapsedMs, envelope.heartbeatOverdue],
			["EDITOR_BUSY", "busy", "stalled", false, id, "running", false, elapsedMs, true],
		);
		assert.deepEqual(envelope.next, { tool: "unity_job", action: "wait", jobId: id });
		assert.equal(envelope.resultKnown, false);
		assert.equal(bridge.knownJob(id)?.lastState, "running");
		assert.deepEqual(await bridge.jobStatus(id), {
			jobId: id, tool: "run_command", state: "completed", terminal: true, result: { success: true, value: 42 },
		});
		assert.deepEqual(frames.map((frame) => [frame.type, frame.jobId ?? frame.id]), [["tool_call", id], ["job_status", id]]);

		for (const control of controls) {
			await t.test(control.name, async () => {
				const result = await call(control.tool ?? "run_command", { ...(control.args ?? command), testCase: control.name });
				assert.equal(result.code, "EDITOR_BUSY");
				assert.equal(result.busyReason, control.reason ?? "stalled");
				assert.notEqual(result.heartbeatOverdue, true);
			});
		}
	} finally {
		bridge.destroy();
	}
});

test("the CLI only follows running EDITOR_BUSY when an overdue heartbeat is classified as known work", () => {
	const envelope = {
		...stalledFrame("job-id"), busyReason: "busy", heartbeatOverdue: true, elapsedMs,
		next: { tool: "unity_job", action: "wait", jobId: "job-id" },
	};
	assert.equal(followableHeldJob(envelope, command), "job-id");
	assert.equal(followableHeldJob(envelope, { ...command, detach: true }), null);
	assert.equal(followableHeldJob(stalledFrame("job-id"), command), null);
	assert.equal(followableHeldJob({ ...envelope, busyReason: "blocked_by_dialog" }, command), null);
	assert.equal(followableHeldJob({ ...envelope, heartbeatOverdue: undefined }, command), null);
	assert.equal(followableHeldJob({ ...envelope, jobId: undefined }, command), null);
	assert.equal(followableHeldJob({ ...envelope, terminal: true }, command), null);
	assert.equal(followableHeldJob({ ...envelope, elapsedMs: undefined }, command), null);
	assert.equal(followableHeldJob(envelope, { ...command, timeoutMs: elapsedMs }), null);
	assert.equal(followableHeldJob({ ...envelope, blockedKind: "dialog" }, command), null);
	assert.equal(followableHeldJob({ ...envelope, next: { ...envelope.next, jobId: "another-job" } }, command), null);
});

test("the standalone CLI returns the original job result without submitting the command again", async (t) => {
	const { project, frames } = await fakeEditor(t, (frame, send) => {
		send({ id: frame.id, type: "working", elapsedMs });
		send(stalledFrame(frame.id));
	});
	const cli = fileURLToPath(new URL("../bin/cli.cjs", import.meta.url));
	// Starting the launcher and loading TypeScript can take longer than the
	// connection itself on a busy runner. Bound each wait and the whole process.
	const args = [cli, "--project", project, "--job-wait", "15000", "call", "run_command", JSON.stringify(command)];
	const { stdout } = await promisify(execFile)(process.execPath, args, {
		env: { ...process.env, UNITY_MCP_CLI_TIMEOUT: "30000" },
		timeout: 90_000,
		windowsHide: true,
	}).catch((error) => {
		const seen = frames.map((frame) => frame.type).join(", ") || "none";
		throw new Error(`CLI failed (code=${error.code}, signal=${error.signal}, killed=${error.killed}, frames=${seen})\n${error.stderr}`, { cause: error });
	});
	const result = JSON.parse(stdout);
	assert.equal(result.value, 42);
	const id = frames[0]?.id;
	assert.ok(id);
	assert.equal(result.followedJob?.jobId, id);
	assert.deepEqual(frames.map((frame) => [frame.type, frame.jobId ?? frame.id]), [["tool_call", id], ["job_status", id]]);
});
