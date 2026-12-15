import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import { PassThrough } from "node:stream";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { shutdownWhenInputEnds, type ShutdownTransport } from "./stdio-shutdown.js";

// The MCP stdio shutdown is the client closing the server's stdin. The SDK's
// transport ignores EOF and the bridge keeps the event loop alive, so a server
// whose client only closed stdin lived on as an orphan that kept dialling and
// nudging Unity editors.

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

function fakeTransport(): ShutdownTransport & { sent: unknown[] } {
	const sent: unknown[] = [];
	return {
		sent,
		onmessage: () => undefined,
		send: async (message) => {
			sent.push(message);
		},
	};
}

const tick = () => new Promise((resolve) => setImmediate(resolve));

test("stdin EOF with nothing in flight shuts down at once", async () => {
	const input = new PassThrough();
	const transport = fakeTransport();
	let shutdowns = 0;
	shutdownWhenInputEnds(input, transport, () => shutdowns++);
	input.resume();
	input.end();
	await tick();
	assert.equal(shutdowns, 1);
});

test("a request read before EOF is answered first; a canceled one does not hold the shutdown", async () => {
	const input = new PassThrough();
	const transport = fakeTransport();
	const seen: unknown[] = [];
	transport.onmessage = (message) => seen.push(message);
	let shutdowns = 0;
	shutdownWhenInputEnds(input, transport, () => shutdowns++);
	input.resume();
	transport.onmessage!({ jsonrpc: "2.0", id: 1, method: "tools/call", params: { name: "slow" } });
	transport.onmessage!({ jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "canceled" } });
	transport.onmessage!({ jsonrpc: "2.0", method: "notifications/initialized" });
	assert.equal(seen.length, 3, "messages still reach the server");
	input.end();
	await tick();
	assert.equal(shutdowns, 0, "requests 1 and 2 are open");
	transport.onmessage!({ jsonrpc: "2.0", method: "notifications/cancelled", params: { requestId: 2 } });
	// Our own request to the client (roots/list) is no reason to stay.
	await transport.send({ jsonrpc: "2.0", id: 0, method: "roots/list" });
	assert.equal(shutdowns, 0, "request 1 is still open");
	await transport.send({ jsonrpc: "2.0", id: 1, result: { content: [] } });
	assert.equal(shutdowns, 1);
	assert.equal(transport.sent.length, 2, "the answer was sent before the shutdown");
});

test("requests that never get an answer keep the process at most maxWaitMs after EOF", async () => {
	const input = new PassThrough();
	const transport = fakeTransport();
	let shutdowns = 0;
	shutdownWhenInputEnds(input, transport, () => shutdowns++, 50);
	input.resume();
	transport.onmessage!({ jsonrpc: "2.0", id: "a", method: "tools/call", params: {} });
	input.end();
	await tick();
	assert.equal(shutdowns, 0);
	await new Promise((resolve) => setTimeout(resolve, 120));
	assert.equal(shutdowns, 1);
	await transport.send({ jsonrpc: "2.0", id: "a", result: {} });
	assert.equal(shutdowns, 1, "once");
});

async function closedPort(): Promise<number> {
	const server = net.createServer();
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	const port = (server.address() as net.AddressInfo).port;
	await new Promise<void>((resolve) => server.close(() => resolve()));
	return port;
}

test("server.ts (stdio): answers what it read, then exits 0 once the client closes stdin", { timeout: 60_000 }, async () => {
	// Scoped to a scratch project in the private temp dir and a closed port: it dials nothing
	// (no port file), and it exits long before the compile nudge's first slot (12 s of outage).
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "eof-project-"));
	fs.mkdirSync(path.join(project, "Assets"));
	fs.mkdirSync(path.join(project, "ProjectSettings"));
	const port = await closedPort();
	const child = child_process.spawn(
		process.execPath,
		[path.join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs"), path.join(packageRoot, "src", "server.ts")],
		{ env: { ...process.env, UNITY_PROJECT_PATH: project, UNITY_MCP_PORT: String(port) }, windowsHide: true, stdio: ["pipe", "pipe", "pipe"] },
	);
	let stdout = "";
	let stderr = "";
	child.stdout.on("data", (d) => (stdout += d));
	child.stderr.on("data", (d) => (stderr += d));
	child.stdin.on("error", () => undefined);
	const exited = new Promise<number | null>((resolve) => child.on("close", (code) => resolve(code)));
	const kill = setTimeout(() => child.kill(), 10_000);
	try {
		const init = { jsonrpc: "2.0", id: 1, method: "initialize", params: { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "eof-test", version: "1" } } };
		child.stdin.write(`${JSON.stringify(init)}\n`);
		// Closed right after the request: its answer still comes, then the process ends by itself.
		child.stdin.end();
		const code = await exited;
		assert.equal(code, 0, `the server did not exit by itself after stdin EOF; stderr: ${stderr}`);
		const answer = JSON.parse(stdout.trim().split("\n")[0]) as { id?: number; result?: { serverInfo?: { name?: string } } };
		assert.deepEqual([answer.id, answer.result?.serverInfo?.name], [1, "unity-mcp"], "the request read before EOF was answered");
		assert.match(stderr, /stdin closed by the client: shutting down/);
	} finally {
		clearTimeout(kill);
		child.kill();
	}
});
