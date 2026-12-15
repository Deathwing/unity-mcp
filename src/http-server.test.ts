import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as http from "node:http";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import {
	ListRootsRequestSchema,
	PromptListChangedNotificationSchema,
	ToolListChangedNotificationSchema,
} from "@modelcontextprotocol/sdk/types.js";
import {
	allowedHostnames,
	bearerMatches,
	boundAddressError,
	DEFAULT_HTTP_PORT,
	DEFAULT_IDLE_TIMEOUT_MS,
	describeHttpEndpoint,
	isHostHeaderAllowed,
	isLoopbackAddress,
	isLoopbackHost,
	isOriginAllowed,
	parseHostHeader,
	resolveHttpConfig,
	startHttpServer,
	type HttpServerConfig,
	type RunningHttpServer,
} from "./http-server.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { getMcpClientName } from "./hosts.js";
import { createUnityMcpCore, formatUnityError, LIST_TOOLS_FULL_DESCRIPTION_NOTE, LIST_TOOLS_HINTS, passthroughTools, type UnityMcpCore } from "./server-core.js";
import { runInSessionScope } from "./session-scope.js";
import { summarizeToolDescription, validateListToolsArgs } from "./tool-catalog.js";
import { BridgeDisconnectedError, UnityBridge, UnityToolError, type WorkingFrame } from "./unity-bridge.js";

// ─── Config resolution ────────────────────────────────────────

test("resolveHttpConfig: stdio unless --http or UNITY_MCP_HTTP", () => {
	assert.deepEqual(resolveHttpConfig([], {}), { enabled: false });
	assert.deepEqual(resolveHttpConfig(["--http"], { UNITY_MCP_HTTP: "1" }).enabled, true);
	assert.deepEqual(resolveHttpConfig(["--stdio"], { UNITY_MCP_HTTP: "1" }), { enabled: false });
	const viaEnv = resolveHttpConfig([], { UNITY_MCP_HTTP: "true", UNITY_MCP_HTTP_PORT: "9100" });
	assert.ok(viaEnv.enabled && "config" in viaEnv);
	assert.equal(viaEnv.config.port, 9100);
});

test("resolveHttpConfig: --http [port], --http=port, safe defaults", () => {
	const plain = resolveHttpConfig(["--http"], {});
	assert.ok(plain.enabled && "config" in plain);
	assert.equal(plain.config.port, DEFAULT_HTTP_PORT);
	assert.equal(plain.config.host, "127.0.0.1");
	assert.equal(plain.config.token, undefined);
	assert.equal(plain.config.idleTimeoutMs, DEFAULT_IDLE_TIMEOUT_MS);

	const spaced = resolveHttpConfig(["--http", "9001"], { UNITY_MCP_HTTP_PORT: "1" });
	assert.ok(spaced.enabled && "config" in spaced);
	assert.equal(spaced.config.port, 9001);
	const eq = resolveHttpConfig(["--http=9002"], {});
	assert.ok(eq.enabled && "config" in eq);
	assert.equal(eq.config.port, 9002);
	// A following non-numeric argument is not swallowed as the port.
	const other = resolveHttpConfig(["--http", "--verbose"], {});
	assert.ok(other.enabled && "config" in other);
	assert.equal(other.config.port, DEFAULT_HTTP_PORT);

	const bad = resolveHttpConfig(["--http=abc"], {});
	assert.ok(bad.enabled && "error" in bad);
	const big = resolveHttpConfig(["--http=70000"], {});
	assert.ok(big.enabled && "error" in big);
});

test("resolveHttpConfig: a non-loopback bind is refused without a token", () => {
	for (const host of ["0.0.0.0", "::", "192.168.1.20", "my-pc.lan"]) {
		const refused = resolveHttpConfig(["--http"], { UNITY_MCP_HTTP_HOST: host });
		assert.ok(refused.enabled && "error" in refused, host);
		assert.match(refused.error, /UNITY_MCP_HTTP_TOKEN/);
	}
	const withToken = resolveHttpConfig(["--http"], { UNITY_MCP_HTTP_HOST: "0.0.0.0", UNITY_MCP_HTTP_TOKEN: "x".repeat(32) });
	assert.ok(withToken.enabled && "config" in withToken);
	assert.equal(withToken.config.host, "0.0.0.0");
	// Loopback spellings stay token-free.
	for (const host of ["127.0.0.1", "localhost", "::1", "[::1]", "127.0.0.2"]) {
		const ok = resolveHttpConfig(["--http"], { UNITY_MCP_HTTP_HOST: host });
		assert.ok(ok.enabled && "config" in ok, host);
	}
	const shortToken = resolveHttpConfig(["--http"], { UNITY_MCP_HTTP_TOKEN: "short" });
	assert.ok(shortToken.enabled && "error" in shortToken);
	assert.match(shortToken.error, /at least 16/);
});

test("resolveHttpConfig: limits and allow-lists from env", () => {
	const r = resolveHttpConfig(["--http"], {
		UNITY_MCP_HTTP_MAX_SESSIONS: "3",
		UNITY_MCP_HTTP_IDLE_TIMEOUT_MS: "0",
		UNITY_MCP_HTTP_MAX_BODY_BYTES: "2048",
		UNITY_MCP_HTTP_ALLOWED_ORIGINS: "https://inspector.example, http://tool.local:6274",
		UNITY_MCP_HTTP_ALLOWED_HOSTS: "unity-box",
	});
	assert.ok(r.enabled && "config" in r);
	assert.equal(r.config.maxSessions, 3);
	assert.equal(r.config.idleTimeoutMs, 0);
	assert.equal(r.config.maxBodyBytes, 2048);
	assert.deepEqual(r.config.allowedOrigins, ["https://inspector.example", "http://tool.local:6274"]);
	assert.deepEqual(r.config.allowedHosts, ["unity-box"]);
	const zeroSessions = resolveHttpConfig(["--http"], { UNITY_MCP_HTTP_MAX_SESSIONS: "0" });
	assert.ok(zeroSessions.enabled && "error" in zeroSessions);
});

// ─── Header policy ────────────────────────────────────────────

test("isLoopbackHost", () => {
	for (const h of ["127.0.0.1", "127.9.9.9", "localhost", "::1", "[::1]", "::ffff:127.0.0.1", "app.localhost"]) assert.equal(isLoopbackHost(h), true, h);
	for (const h of ["0.0.0.0", "::", "10.0.0.1", "example.com", "localhost.evil.com"]) assert.equal(isLoopbackHost(h), false, h);
});

test("Host header validation: loopback names on the bound port only", () => {
	const names = allowedHostnames({ host: "127.0.0.1", allowedHosts: [] });
	assert.deepEqual(parseHostHeader("[::1]:8765"), { hostname: "::1", port: 8765 });
	assert.equal(isHostHeaderAllowed("127.0.0.1:8765", 8765, names), true);
	assert.equal(isHostHeaderAllowed("localhost:8765", 8765, names), true);
	assert.equal(isHostHeaderAllowed("[::1]:8765", 8765, names), true);
	assert.equal(isHostHeaderAllowed("LOCALHOST:8765", 8765, names), true);
	assert.equal(isHostHeaderAllowed("evil.example:8765", 8765, names), false, "DNS rebinding name");
	assert.equal(isHostHeaderAllowed("127.0.0.1:9999", 8765, names), false, "other port");
	assert.equal(isHostHeaderAllowed("127.0.0.1", 8765, names), false, "implicit :80");
	assert.equal(isHostHeaderAllowed(undefined, 8765, names), false);
	const extra = allowedHostnames({ host: "127.0.0.1", allowedHosts: ["unity-box"] });
	assert.equal(isHostHeaderAllowed("unity-box:8765", 8765, extra), true);
	const bound = allowedHostnames({ host: "192.168.1.20", allowedHosts: [] });
	assert.equal(isHostHeaderAllowed("192.168.1.20:8765", 8765, bound), true);
});

// Regression: any loopback Origin (any port, *.localhost) was allowed and
// CORS-echoed without a token, so any local web page could call run_command.
test("Origin validation: absent, allow-listed, or (with a token) any http(s) origin", () => {
	assert.equal(isOriginAllowed(undefined, []), true, "non-browser clients send no Origin");
	for (const o of ["http://localhost:6274", "http://127.0.0.1:3000", "http://[::1]:3000", "http://app.localhost:5173", "https://evil.example", "http://localhost.evil.example", "null", "file://"]) {
		assert.equal(isOriginAllowed(o, []), false, o);
	}
	assert.equal(isOriginAllowed("https://inspector.example", ["https://inspector.example"]), true);
	assert.equal(isOriginAllowed("http://localhost:6274", ["http://localhost:6274"]), true);
	assert.equal(isOriginAllowed("http://localhost:6275", ["http://localhost:6274"]), false, "exact match only");
	// With a token the bearer check gates the request instead.
	assert.equal(isOriginAllowed("http://localhost:6274", [], true), true);
	assert.equal(isOriginAllowed("null", [], true), false);
	assert.equal(isOriginAllowed("file://", [], true), false);
});

// Regression: "foo.localhost" passed isLoopbackHost but can resolve anywhere.
test("boundAddressError checks the socket's real address, not the bind name", () => {
	assert.equal(boundAddressError("127.0.0.1", undefined), null);
	assert.equal(boundAddressError("::1", undefined), null);
	assert.equal(boundAddressError("::ffff:127.0.0.1", undefined), null);
	assert.match(String(boundAddressError("192.168.1.20", undefined)), /non-loopback/);
	assert.match(String(boundAddressError("0.0.0.0", undefined)), /non-loopback/);
	assert.equal(boundAddressError("192.168.1.20", "x".repeat(20)), null, "a token makes it acceptable");
	assert.equal(isLoopbackAddress("localhost"), false, "names do not count");
});

test("bearerMatches", () => {
	const token = "0123456789abcdef0123";
	assert.equal(bearerMatches(`Bearer ${token}`, token), true);
	assert.equal(bearerMatches(`bearer ${token}`, token), true);
	assert.equal(bearerMatches(`Bearer ${token}x`, token), false);
	assert.equal(bearerMatches(token, token), false);
	assert.equal(bearerMatches(undefined, token), false);
	assert.equal(bearerMatches("Bearer ", token), false);
});

test("describeHttpEndpoint prints client snippets for the URL", () => {
	const lines = describeHttpEndpoint("http://127.0.0.1:8765/mcp", baseConfig()).join("\n");
	assert.match(lines, /claude mcp add --transport http unity-mcp http:\/\/127\.0\.0\.1:8765\/mcp/);
	assert.match(lines, /"type": "http", "url": "http:\/\/127\.0\.0\.1:8765\/mcp"/);
	assert.match(lines, /"serverUrl"/);
	assert.match(lines, /health: http:\/\/127\.0\.0\.1:8765\/health/);
	assert.match(lines, /UNITY_MCP_HTTP_ALLOWED_ORIGINS/, "the origin allow-list is documented at startup");
	const listed = describeHttpEndpoint("http://127.0.0.1:8765/mcp", baseConfig({ allowedOrigins: ["http://localhost:6274"] })).join("\n");
	assert.match(listed, /only from UNITY_MCP_HTTP_ALLOWED_ORIGINS: http:\/\/localhost:6274/);
});

// ─── Live endpoint ────────────────────────────────────────────

/**
 * A bridge that never touches a socket: "connected" on demand, serving a
 * scripted Unity tool list. Real UnityBridge otherwise, so the core's event
 * wiring is the production code path.
 */
class FakeBridge extends UnityBridge {
	connectedFlag = false;
	tools: Array<{ name: string; description: string; details?: string; inputSchema: Record<string, unknown>; tags?: string[] }> = [
		{ name: "manage_scene", description: "Scenes", inputSchema: { type: "object" }, tags: ["scenes"] },
	];
	calls: string[] = [];

	constructor(projectPath: string) {
		super({ host: "127.0.0.1", port: 1, projectPath });
	}

	override get isConnected(): boolean {
		return this.connectedFlag;
	}

	override get toolsUpToDate(): boolean {
		return false;
	}

	override takeEagerTools(): unknown {
		return null;
	}

	override connectInBackground(): void {}

	override async send(message: Record<string, unknown>): Promise<unknown> {
		if (message.type === "_get_tools_metadata") return { tools: this.tools };
		throw new Error(`fake bridge: ${String(message.type)} not scripted`);
	}

	override async callTool(
		tool: string,
		params: Record<string, unknown> = {},
		options: { onWorking?: (frame: WorkingFrame) => void } = {},
	): Promise<unknown> {
		this.calls.push(tool);
		// Simulate a slow tool with a working heartbeat so concurrency and
		// progress routing are both exercised.
		await new Promise((r) => setTimeout(r, 30));
		options.onWorking?.({ id: "1", elapsedMs: 1000 });
		await new Promise((r) => setTimeout(r, 30));
		return { tool, params };
	}
}

interface Harness {
	core: UnityMcpCore;
	bridge: FakeBridge;
	server: RunningHttpServer;
	url: URL;
	project: string;
	logs: string[];
	close(): Promise<void>;
}

function baseConfig(overrides: Partial<HttpServerConfig> = {}): HttpServerConfig {
	return {
		host: "127.0.0.1",
		port: 0,
		allowedHosts: [],
		allowedOrigins: [],
		maxBodyBytes: 64 * 1024,
		idleTimeoutMs: 0,
		maxSessions: 8,
		...overrides,
	};
}

async function startHarness(overrides: Partial<HttpServerConfig> = {}, opts: { sweepIntervalMs?: number; profile?: string; neverUsedGraceMs?: number } = {}): Promise<Harness> {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-http-"));
	const bridge = new FakeBridge(project);
	const logs: string[] = [];
	const log = (m: string) => logs.push(m);
	const core = createUnityMcpCore({
		bridge,
		version: "0.0.0-test",
		disabledTools: new Set(),
		profileSpec: opts.profile,
		log,
		explicitProjectPath: () => undefined,
	});
	core.attachBridgeEvents();
	const server = await startHttpServer(core, baseConfig(overrides), { log, sweepIntervalMs: opts.sweepIntervalMs, neverUsedGraceMs: opts.neverUsedGraceMs });
	return {
		core,
		bridge,
		server,
		url: new URL(server.url),
		project,
		logs,
		async close() {
			await server.close();
			core.dispose();
			fs.rmSync(project, { recursive: true, force: true });
		},
	};
}

async function connectClient(
	url: URL,
	opts: { token?: string; name?: string; roots?: string[] } = {},
): Promise<{ client: Client; transport: StreamableHTTPClientTransport }> {
	const client = new Client(
		{ name: opts.name ?? "test-client", version: "1.0.0" },
		{ capabilities: opts.roots ? { roots: { listChanged: true } } : {} },
	);
	if (opts.roots) {
		const roots = opts.roots;
		client.setRequestHandler(ListRootsRequestSchema, async () => ({
			roots: roots.map((p) => ({ uri: `file:///${p.replace(/\\/g, "/").replace(/^\//, "")}` })),
		}));
	}
	const transport = new StreamableHTTPClientTransport(url, {
		...(opts.token ? { requestInit: { headers: { Authorization: `Bearer ${opts.token}` } } } : {}),
	});
	await client.connect(transport);
	return { client, transport };
}

function waitFor<T>(register: (resolve: (value: T) => void) => void, timeoutMs = 3000, what = "event"): Promise<T> {
	return new Promise<T>((resolve, reject) => {
		const timer = setTimeout(() => reject(new Error(`timed out waiting for ${what}`)), timeoutMs);
		register((value) => {
			clearTimeout(timer);
			resolve(value);
		});
	});
}

async function until(predicate: () => boolean, timeoutMs = 3000, what = "condition"): Promise<void> {
	const deadline = Date.now() + timeoutMs;
	while (!predicate()) {
		if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}`);
		await new Promise((r) => setTimeout(r, 20));
	}
}

function toolText(result: unknown): string {
	const content = (result as { content: Array<{ type: string; text?: string }> }).content;
	return content.map((c) => c.text ?? "").join("\n");
}

function rawRequest(
	url: URL,
	options: { method?: string; path?: string; headers?: Record<string, string>; body?: string },
): Promise<{ status: number; headers: http.IncomingHttpHeaders; body: string }> {
	return new Promise((resolve, reject) => {
		const req = http.request(
			{
				host: url.hostname,
				port: url.port,
				method: options.method ?? "GET",
				path: options.path ?? url.pathname,
				headers: options.headers,
			},
			(res) => {
				const chunks: Buffer[] = [];
				res.on("data", (c: Buffer) => chunks.push(c));
				res.on("end", () => resolve({ status: res.statusCode ?? 0, headers: res.headers, body: Buffer.concat(chunks).toString("utf8") }));
			},
		);
		req.on("error", reject);
		if (options.body !== undefined) req.write(options.body);
		req.end();
	});
}

const INIT_BODY = JSON.stringify({
	jsonrpc: "2.0",
	id: 1,
	method: "initialize",
	params: { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "raw", version: "1" } },
});
const MCP_HEADERS = { "content-type": "application/json", accept: "application/json, text/event-stream" };

test("two concurrent HTTP sessions share one core and one bridge", async () => {
	const h = await startHarness();
	try {
		const [a, b] = await Promise.all([
			connectClient(h.url, { name: "Visual Studio Code" }),
			connectClient(h.url, { name: "claude-code" }),
		]);
		assert.notEqual(a.transport.sessionId, undefined);
		assert.notEqual(a.transport.sessionId, b.transport.sessionId);
		assert.equal(h.core.sessions.size, 2);
		assert.equal(h.server.sessionCount(), 2);

		const [listA, listB] = await Promise.all([a.client.listTools(), b.client.listTools()]);
		for (const list of [listA, listB]) {
			const names = list.tools.map((t) => t.name);
			assert.ok(names.includes("unity_list_tools"));
			assert.ok(names.includes("unity_get_status"));
		}

		// Local tools, concurrently, each answered in its own session.
		const [statusA, statusB] = await Promise.all([
			a.client.callTool({ name: "unity_manage_tools", arguments: { action: "status" } }),
			b.client.callTool({ name: "unity_get_status", arguments: {} }),
		]);
		assert.equal(JSON.parse(toolText(statusA)).action, "status");
		assert.equal(JSON.parse(toolText(statusB)).bridgeConnected, false);

		// Unity tools through the shared bridge, concurrently, with progress
		// routed to the session that asked.
		h.bridge.connectedFlag = true;
		const progressA: unknown[] = [];
		const progressB: unknown[] = [];
		const [callA, callB] = await Promise.all([
			a.client.callTool({ name: "unity_manage_scene", arguments: { action: "get_hierarchy" } }, undefined, { onprogress: (p) => progressA.push(p) }),
			b.client.callTool({ name: "unity_call", arguments: { tool: "run_command", params: { code: "1+1" } } }, undefined, { onprogress: (p) => progressB.push(p) }),
		]);
		assert.equal(JSON.parse(toolText(callA)).tool, "manage_scene");
		assert.equal(JSON.parse(toolText(callB)).tool, "run_command");
		assert.deepEqual(h.bridge.calls.sort(), ["manage_scene", "run_command"]);
		assert.equal(progressA.length, 1);
		assert.equal(progressB.length, 1);

		const health = await rawRequest(h.url, { path: "/health" });
		assert.equal(health.status, 200);
		const json = JSON.parse(health.body);
		assert.equal(json.sessions, 2);
		assert.equal(json.unityConnected, true);
		assert.equal(json.version, "0.0.0-test");

		await Promise.all([a.client.close(), b.client.close()]);
	} finally {
		await h.close();
	}
});

test("list_changed fans out to every session's SSE stream", async () => {
	// The full profile advertises the tool the recompile adds; the default core would hide it.
	const h = await startHarness({}, { profile: "full" });
	try {
		const a = await connectClient(h.url);
		const b = await connectClient(h.url);
		h.bridge.connectedFlag = true;
		// Prime the cache so a later change is a change.
		await Promise.all([a.client.listTools(), b.client.listTools()]);

		// prompts/list_changed: a new project prompt appears.
		const promptA = waitFor<void>((r) => a.client.setNotificationHandler(PromptListChangedNotificationSchema, async () => r()), 3000, "prompts A");
		const promptB = waitFor<void>((r) => b.client.setNotificationHandler(PromptListChangedNotificationSchema, async () => r()), 3000, "prompts B");
		// Give both clients time to open their GET SSE streams.
		await new Promise((r) => setTimeout(r, 150));
		const dir = path.join(h.project, ".unity-mcp", "prompts");
		fs.mkdirSync(dir, { recursive: true });
		fs.writeFileSync(path.join(dir, "fanout.md"), "---\nname: fanout\ndescription: Fan-out test\n---\nHello");
		h.core.notifyPromptsIfChanged();
		await Promise.all([promptA, promptB]);
		const prompts = await b.client.listPrompts();
		assert.ok(prompts.prompts.some((p) => p.name === "fanout"));

		// tools/list_changed: Unity reports a recompile that added a tool.
		const toolsA = waitFor<void>((r) => a.client.setNotificationHandler(ToolListChangedNotificationSchema, async () => r()), 3000, "tools A");
		const toolsB = waitFor<void>((r) => b.client.setNotificationHandler(ToolListChangedNotificationSchema, async () => r()), 3000, "tools B");
		h.bridge.tools = [...h.bridge.tools, { name: "manage_prefab", description: "Prefabs", inputSchema: { type: "object" }, tags: ["prefabs"] }];
		h.bridge.emit("message", { type: "tools_changed" });
		await Promise.all([toolsA, toolsB]);
		const list = await a.client.listTools();
		assert.ok(list.tools.some((t) => t.name === "unity_manage_prefab"));

		await Promise.all([a.client.close(), b.client.close()]);
	} finally {
		await h.close();
	}
});

test("unity_manage_tools changes only the calling session's tool list", async () => {
	const h = await startHarness({}, { profile: "core" });
	try {
		h.bridge.connectedFlag = true;
		const a = await connectClient(h.url);
		const b = await connectClient(h.url);
		await new Promise((r) => setTimeout(r, 150));
		const before = (await b.client.listTools()).tools.map((t) => t.name);
		assert.ok(!before.includes("unity_manage_prefab"));
		h.bridge.tools = [...h.bridge.tools, { name: "manage_prefab", description: "Prefabs", inputSchema: { type: "object" }, tags: ["prefabs"] }];
		await h.core.refreshToolsAndNotifyIfChanged();

		let bNotified = false;
		b.client.setNotificationHandler(ToolListChangedNotificationSchema, async () => {
			bNotified = true;
		});
		const aNotified = waitFor<void>((r) => a.client.setNotificationHandler(ToolListChangedNotificationSchema, async () => r()), 3000, "tools A");
		const result = await a.client.callTool({ name: "unity_manage_tools", arguments: { action: "activate", tags: ["prefabs"] } });
		assert.equal(JSON.parse(toolText(result)).changed, true);
		await aNotified;
		await new Promise((r) => setTimeout(r, 100));
		assert.equal(bNotified, false, "the other session's list did not change");
		assert.ok((await a.client.listTools()).tools.some((t) => t.name === "unity_manage_prefab"));
		assert.ok(!(await b.client.listTools()).tools.some((t) => t.name === "unity_manage_prefab"));
		await Promise.all([a.client.close(), b.client.close()]);
	} finally {
		await h.close();
	}
});

test("workspace roots: the bridge sees the union of live sessions' roots", async () => {
	const h = await startHarness();
	const rootA = path.join(h.project, "A");
	const rootB = path.join(h.project, "B");
	try {
		const a = await connectClient(h.url, { roots: [rootA] });
		const b = await connectClient(h.url, { roots: [rootB] });
		await until(() => h.bridge.workspaceRootPaths.length === 2, 3000, "both roots");
		const norm = (p: string) => path.resolve(p).toLowerCase();
		assert.deepEqual(h.bridge.workspaceRootPaths.map(norm).sort(), [norm(rootA), norm(rootB)].sort());
		await b.transport.terminateSession();
		await b.client.close();
		await until(() => h.bridge.workspaceRootPaths.length === 1, 3000, "root of closed session dropped");
		assert.equal(norm(h.bridge.workspaceRootPaths[0]), norm(rootA));
		await a.client.close();
	} finally {
		await h.close();
	}
});

test("bearer token is required on every request when configured", async () => {
	const token = "test-token-0123456789abcdef";
	const h = await startHarness({ token });
	try {
		const noAuth = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: INIT_BODY });
		assert.equal(noAuth.status, 401);
		assert.match(String(noAuth.headers["www-authenticate"]), /Bearer/);
		const wrong = await rawRequest(h.url, { method: "POST", headers: { ...MCP_HEADERS, authorization: "Bearer nope-nope-nope-nope" }, body: INIT_BODY });
		assert.equal(wrong.status, 401);
		const health = await rawRequest(h.url, { path: "/health" });
		assert.equal(health.status, 401);
		assert.equal(h.core.sessions.size, 0);

		await assert.rejects(connectClient(h.url));
		const ok = await connectClient(h.url, { token });
		const tools = await ok.client.listTools();
		assert.ok(tools.tools.length > 0);
		const authedHealth = await rawRequest(h.url, { path: "/health", headers: { authorization: `Bearer ${token}` } });
		assert.equal(authedHealth.status, 200);
		await ok.client.close();
	} finally {
		await h.close();
	}
});

test("non-loopback bind without a token is refused by startHttpServer too", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-http-"));
	try {
		const core = createUnityMcpCore({ bridge: new FakeBridge(project), version: "t", disabledTools: new Set(), log: () => {} });
		await assert.rejects(startHttpServer(core, baseConfig({ host: "0.0.0.0" }), { log: () => {} }), /without UNITY_MCP_HTTP_TOKEN/);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("foreign Origin and Host headers are rejected (DNS rebinding)", async () => {
	const h = await startHarness();
	try {
		const evilOrigin = await rawRequest(h.url, { method: "POST", headers: { ...MCP_HEADERS, origin: "https://evil.example" }, body: INIT_BODY });
		assert.equal(evilOrigin.status, 403);
		assert.match(evilOrigin.body, /Invalid Origin/);
		const evilHost = await rawRequest(h.url, { method: "POST", headers: { ...MCP_HEADERS, host: `evil.example:${h.url.port}` }, body: INIT_BODY });
		assert.equal(evilHost.status, 403);
		assert.match(evilHost.body, /Invalid Host/);
		const evilHealth = await rawRequest(h.url, { path: "/health", headers: { host: "rebind.attacker.test" } });
		assert.equal(evilHealth.status, 403);
		assert.equal(h.core.sessions.size, 0);

		// Regression: a loopback browser origin (any local dev server page)
		// is refused without an allow-list entry, preflight included, and gets
		// no CORS echo.
		const local = await rawRequest(h.url, { method: "POST", headers: { ...MCP_HEADERS, origin: "http://localhost:3000" }, body: INIT_BODY });
		assert.equal(local.status, 403);
		assert.equal(local.headers["access-control-allow-origin"], undefined);
		const preflight = await rawRequest(h.url, { method: "OPTIONS", headers: { origin: "http://127.0.0.1:5173", "access-control-request-method": "POST" } });
		assert.equal(preflight.status, 403);
		assert.equal(h.core.sessions.size, 0);
	} finally {
		await h.close();
	}
});

test("an allow-listed browser origin gets CORS; with a token any origin needs the bearer", async () => {
	const listed = await startHarness({ allowedOrigins: ["http://localhost:6274"] });
	try {
		const ok = await rawRequest(listed.url, { method: "POST", headers: { ...MCP_HEADERS, origin: "http://localhost:6274" }, body: INIT_BODY });
		assert.equal(ok.status, 200);
		assert.equal(ok.headers["access-control-allow-origin"], "http://localhost:6274");
		assert.match(String(ok.headers["access-control-expose-headers"]), /mcp-session-id/);
		const other = await rawRequest(listed.url, { method: "POST", headers: { ...MCP_HEADERS, origin: "http://localhost:6275" }, body: INIT_BODY });
		assert.equal(other.status, 403);
	} finally {
		await listed.close();
	}

	const token = "test-token-0123456789abcdef";
	const tokened = await startHarness({ token });
	try {
		const origin = "http://localhost:3000";
		const preflight = await rawRequest(tokened.url, { method: "OPTIONS", headers: { origin, "access-control-request-method": "POST" } });
		assert.equal(preflight.status, 204);
		const noBearer = await rawRequest(tokened.url, { method: "POST", headers: { ...MCP_HEADERS, origin }, body: INIT_BODY });
		assert.equal(noBearer.status, 401);
		const withBearer = await rawRequest(tokened.url, { method: "POST", headers: { ...MCP_HEADERS, origin, authorization: `Bearer ${token}` }, body: INIT_BODY });
		assert.equal(withBearer.status, 200);
	} finally {
		await tokened.close();
	}
});

// Regression: /health leaked the project path to anything local without a token.
test("/health omits the project path unless a token is configured", async () => {
	const open = await startHarness();
	try {
		const json = JSON.parse((await rawRequest(open.url, { path: "/health" })).body);
		assert.equal("unityProject" in json, false);
		assert.equal(json.unityConnected, false);
		assert.equal(json.sessions, 0);
	} finally {
		await open.close();
	}
	const token = "test-token-0123456789abcdef";
	const authed = await startHarness({ token });
	try {
		const json = JSON.parse((await rawRequest(authed.url, { path: "/health", headers: { authorization: `Bearer ${token}` } })).body);
		assert.equal(typeof json.unityProject, "string");
	} finally {
		await authed.close();
	}
});

// Regression: bare initialize POSTs filled the session cap for the 30-min idle timeout.
test("at the session cap, a never-used session past its grace is evicted; a used one is not", async () => {
	const h = await startHarness({ maxSessions: 1 }, { neverUsedGraceMs: 100 });
	try {
		const squatter = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: INIT_BODY });
		assert.equal(squatter.status, 200);
		const squatterId = String(squatter.headers["mcp-session-id"]);
		const tooSoon = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: INIT_BODY });
		assert.equal(tooSoon.status, 503, "inside the grace period the cap holds");

		await new Promise((r) => setTimeout(r, 150));
		const real = await connectClient(h.url);
		assert.equal(h.server.sessionCount(), 1);
		assert.ok(h.logs.some((l) => l.includes(squatterId) && l.includes("never used")));
		const gone = await rawRequest(h.url, {
			method: "POST",
			headers: { ...MCP_HEADERS, "mcp-session-id": squatterId, "mcp-protocol-version": "2025-06-18" },
			body: JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/list" }),
		});
		assert.equal(gone.status, 404);

		// The SDK client has used its session (initialized notification, SSE): it stays.
		await new Promise((r) => setTimeout(r, 150));
		const blocked = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: INIT_BODY });
		assert.equal(blocked.status, 503);
		assert.ok((await real.client.listTools()).tools.length > 0);
		await real.client.close();
	} finally {
		await h.close();
	}
});

test("DELETE ends the session; its id then answers 404", async () => {
	const h = await startHarness();
	try {
		const a = await connectClient(h.url);
		const id = a.transport.sessionId!;
		assert.equal(h.server.sessionCount(), 1);
		await a.transport.terminateSession();
		await until(() => h.server.sessionCount() === 0 && h.core.sessions.size === 0, 3000, "session gone");
		const after = await rawRequest(h.url, {
			method: "POST",
			headers: { ...MCP_HEADERS, "mcp-session-id": id, "mcp-protocol-version": "2025-06-18" },
			body: JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/list" }),
		});
		assert.equal(after.status, 404);
		await a.client.close();
	} finally {
		await h.close();
	}
});

test("idle sessions expire; a session holding its SSE stream does not", async () => {
	const h = await startHarness({ idleTimeoutMs: 250 }, { sweepIntervalMs: 50 });
	try {
		// SDK client: keeps the GET SSE stream open → alive.
		const live = await connectClient(h.url);
		// Raw client: initialize only, no stream → idle.
		const init = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: INIT_BODY });
		assert.equal(init.status, 200);
		const rawId = String(init.headers["mcp-session-id"]);
		assert.equal(h.server.sessionCount(), 2);

		await until(() => h.server.sessionCount() === 1, 3000, "idle session expired");
		assert.ok(h.logs.some((l) => l.includes(rawId) && l.includes("idle")));
		const expired = await rawRequest(h.url, {
			method: "POST",
			headers: { ...MCP_HEADERS, "mcp-session-id": rawId, "mcp-protocol-version": "2025-06-18" },
			body: JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/list" }),
		});
		assert.equal(expired.status, 404);

		const stillThere = await live.client.listTools();
		assert.ok(stillThere.tools.length > 0);
		await live.client.close();
	} finally {
		await h.close();
	}
});

test("stdio-style session: same core, roots fetched on initialize, clientInfo scoped per session", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-http-"));
	const bridge = new FakeBridge(project);
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined });
	try {
		const session = core.createSession({ id: "stdio", rootsOnInitialize: true });
		const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
		await session.server.connect(serverSide);
		const client = new Client({ name: "Cursor", version: "1" }, { capabilities: { roots: {} } });
		const root = path.join(project, "Game");
		client.setRequestHandler(ListRootsRequestSchema, async () => ({ roots: [{ uri: `file:///${root.replace(/\\/g, "/").replace(/^\//, "")}` }] }));
		await client.connect(clientSide);
		await until(() => bridge.workspaceRootPaths.length === 1, 3000, "roots on initialize");
		assert.equal(session.clientName, "Cursor");
		// Inside the session's scope host detection sees ITS client; outside, the process-wide value.
		assert.equal(runInSessionScope(session, () => getMcpClientName()), "Cursor");
		assert.equal(getMcpClientName(), undefined);
		const tools = await client.listTools();
		assert.ok(tools.tools.some((t) => t.name === "unity_call"));
		await client.close();
		await until(() => core.sessions.size === 0, 3000, "session forgotten on close");
		assert.equal(bridge.workspaceRootPaths.length, 0);
	} finally {
		core.dispose();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("local asset transactions flag failed MCP calls while preserving recovery details", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-transaction-contract-"));
	const bridge = new FakeBridge(project);
	let failOperation = true;
	const nativeCalls: string[] = [];
	bridge.callTool = async (tool, params = {}) => {
		nativeCalls.push(`${tool}:${params.action}`);
		if (tool === "manage_asset_checkpoint" && params.action === "create") return { checkpoint: "recovery-checkpoint" };
		if (tool === "manage_asset_checkpoint" && params.action === "restore") return { restored: "recovery-checkpoint", files: 1 };
		if (tool === "manage_animation") return failOperation ? { error: "Invalid animation curve", code: "INVALID_ARGS" } : { created: "Assets/Test.anim" };
		throw new Error(`Unexpected native call: ${tool}`);
	};
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined });
	const session = core.createSession({ id: "transaction-contract", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "transaction-contract", version: "1" });
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const args = { operations: [{ tool: "manage_animation", params: { action: "create_clip", assetPath: "Assets/Test.anim" } }] };
		for (const indirect of [false, true]) {
			nativeCalls.length = 0;
			const request = indirect ? { name: "unity_call", arguments: { tool: "unity_asset_transaction", params: args } } : { name: "unity_asset_transaction", arguments: args };
			const failed = await client.callTool(request);
			assert.equal(failed.isError, true, "Recovery does not make the authoring operation successful");
			const payload = JSON.parse(toolText(failed));
			assert.equal(payload.success, false);
			assert.match(payload.error, /Invalid animation curve/);
			assert.equal(payload.checkpoint, "recovery-checkpoint");
			assert.equal(payload.rolledBack, true);
			assert.deepEqual(payload.restored, { restored: "recovery-checkpoint", files: 1 });
			assert.deepEqual(nativeCalls, ["manage_asset_checkpoint:create", "manage_animation:create_clip", "manage_asset_checkpoint:restore"]);
		}
		failOperation = false;
		const succeeded = await client.callTool({ name: "unity_asset_transaction", arguments: args });
		assert.notEqual(succeeded.isError, true);
		assert.equal(JSON.parse(toolText(succeeded)).success, true, "A failed call releases the workflow lease");
	} finally {
		await client.close();
		core.dispose();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("unity_call keeps the plugin's UNKNOWN_TOOL envelope (didYouMeanCall) and adds matching local tools to candidates", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-unknown-tool-"));
	const bridge = new FakeBridge(project);
	bridge.callTool = async (tool) => tool === "is_playing"
		? {
			error: "Unknown tool: is_playing", code: "UNKNOWN_TOOL", retryable: false, didYouMean: "manage_editor",
			didYouMeanCall: { tool: "manage_editor", params: { action: "is_playing" } },
			suggestion: "'is_playing' is an action, not a tool: call manage_editor {action:\"is_playing\"}.",
		}
		: { error: `Unknown tool: ${tool}`, code: "UNKNOWN_TOOL", retryable: false, candidates: [{ tool: "run_tests", action: "status" }] };
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined });
	const session = core.createSession({ id: "unknown-tool", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "unknown-tool", version: "1" });
	const payloadOf = (r: Awaited<ReturnType<Client["callTool"]>>) => {
		const text = toolText(r);
		return JSON.parse(text.slice(text.indexOf("{")));
	};
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const action = await client.callTool({ name: "unity_call", arguments: { tool: "is_playing" } });
		assert.equal(action.isError, true);
		const a = payloadOf(action);
		assert.equal(a.code, "UNKNOWN_TOOL");
		assert.deepEqual(a.didYouMeanCall, { tool: "manage_editor", params: { action: "is_playing" } });
		assert.equal(a.didYouMean, "manage_editor");
		assert.equal(a.candidates, undefined, "no local tool is called like is_playing");

		const status = await client.callTool({ name: "unity_call", arguments: { tool: "status" } });
		const s = payloadOf(status);
		assert.deepEqual(s.candidates[0], { tool: "run_tests", action: "status" }, "the plugin's own candidates come first");
		assert.ok(s.candidates.some((c: { tool: string; source?: string }) => c.tool === "unity_get_status" && c.source === "local"));
	} finally {
		await client.close();
		core.dispose();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

// Regression: with UNITY_MCP_DISABLED_TOOLS=unity_pipeline, list_tools
// still listed pipeline:* commands and unity_call still ran them.
test("denylisting unity_pipeline hides pipeline:* from list_tools and refuses them in unity_call", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-pipe-deny-"));
	let execs = 0;
	const pipeline = http.createServer((req, res) => {
		if (req.url?.startsWith("/api/exec")) execs++;
		res.writeHead(200, { "content-type": "application/json" });
		res.end(JSON.stringify(req.url?.startsWith("/api/commands")
			? { commands: [{ name: "lighting.bake", description: "Bake", tags: ["lighting"] }], total: 1, offset: 0, limit: 50 }
			: { success: true, result: "ran" }));
	});
	await new Promise<void>((r) => pipeline.listen(0, "127.0.0.1", () => r()));
	const port = (pipeline.address() as { port: number }).port;
	fs.mkdirSync(path.join(project, "Library", "Pipeline"), { recursive: true });
	fs.writeFileSync(path.join(project, "Library", "Pipeline", ".unity-pipeline-port"), JSON.stringify({
		pid: process.pid, port, projectPath: project, evalToken: "tok", lastHeartbeat: new Date().toISOString(),
	}));

	const listNames = async (disabled: string[]) => {
		const core = createUnityMcpCore({ bridge: new FakeBridge(project), version: "t", disabledTools: new Set(disabled), log: () => {}, explicitProjectPath: () => undefined });
		const session = core.createSession({ id: `deny-${disabled.length}`, rootsOnInitialize: false });
		const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
		await session.server.connect(serverSide);
		const client = new Client({ name: "t", version: "1" });
		await client.connect(clientSide);
		try {
			const listed = JSON.parse(toolText(await client.callTool({ name: "unity_list_tools", arguments: { compact: true, limit: 500 } })));
			const names = JSON.stringify(listed);
			const call = await client.callTool({ name: "unity_call", arguments: { tool: "pipeline:lighting.bake" } });
			return { names, callText: toolText(call), callError: call.isError === true };
		} finally {
			await client.close();
			core.dispose();
		}
	};
	try {
		const open = await listNames([]);
		assert.match(open.names, /pipeline:lighting\.bake/, "control: listed when not denylisted");
		const execsBefore = execs;
		const denied = await listNames(["unity_pipeline"]);
		assert.doesNotMatch(denied.names, /pipeline:lighting\.bake/);
		assert.equal(denied.callError, true);
		assert.match(denied.callText, /disabled|UNITY_MCP_DISABLED_TOOLS/i);
		assert.equal(execs, execsBefore, "the pipeline server was never asked to run it");
	} finally {
		await new Promise<void>((r) => pipeline.close(() => r()));
		fs.rmSync(project, { recursive: true, force: true });
	}
});

// Regression: the catalog resource embedded every schema (~380 KB with
// pipeline installed). It is now compact unless ?schemas=true is asked for.
test("unity://server/tools is compact by default; ?schemas=true returns full schemas", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-catalog-res-"));
	const bridge = new FakeBridge(project);
	bridge.connectedFlag = true;
	bridge.tools = [{
		name: "manage_scene",
		description: "Manage scenes. Loads, saves and creates scenes; a long second sentence that should not be in the summary.",
		inputSchema: { type: "object", properties: { huge: { type: "string", description: "x".repeat(5000) } } },
		tags: ["scenes"],
	}];
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined });
	const session = core.createSession({ id: "catalog", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	await session.server.connect(serverSide);
	const client = new Client({ name: "t", version: "1" });
	await client.connect(clientSide);
	try {
		const read = async (uri: string) => String(((await client.readResource({ uri })).contents[0] as { text?: string }).text);
		const compact = await read("unity://server/tools");
		assert.doesNotMatch(compact, /inputSchema/);
		assert.doesNotMatch(compact, /x{100}/);
		const summarized = JSON.parse(compact).tools as Array<{ name: string; description: string }>;
		assert.equal(summarized.find((t) => t.name === "unity_manage_scene")?.description, "Manage scenes.");
		assert.ok(summarized.some((t) => t.name === "unity_doctor"));

		const full = await read("unity://server/tools?schemas=true&filter=manage_scene");
		const filteredCompact = await read("unity://server/tools?filter=manage_scene");
		assert.match(full, /inputSchema/);
		assert.match(full, /x{100}/);
		assert.ok(full.length > filteredCompact.length);
		assert.doesNotMatch(full, /unity_doctor/, "the filter applies");

		const listed = await client.listResources();
		assert.match(String(listed.resources.find((r) => r.uri === "unity://server/tools")?.description), /schemas=true/);
	} finally {
		await client.close();
		core.dispose();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

// names:[…] was silently ignored and returned all ~100 schemas.
test("unity_list_tools takes exact names (tools / names, also via unity_call) and refuses unknown parameters", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-list-names-"));
	const bridge = new FakeBridge(project);
	bridge.connectedFlag = true;
	const actions = (...a: string[]) => ({ type: "object", properties: { action: { type: "string", enum: a } } });
	bridge.tools = [
		{ name: "manage_editor", description: "Editor", inputSchema: actions("get_state", "play"), tags: ["editor"] },
		{ name: "manage_build", description: "Builds; see run_command", inputSchema: actions("build", "build_status"), tags: ["build"] },
		{ name: "run_command", description: "C#", inputSchema: { type: "object", properties: { code: { type: "string" } } }, tags: ["scripts/eval"] },
	];
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined });
	const session = core.createSession({ id: "names", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	await session.server.connect(serverSide);
	const client = new Client({ name: "t", version: "1" });
	await client.connect(clientSide);
	try {
		const reported = ["get_state", "run_command", "manage_build", "build_status"];
		const direct = await client.callTool({ name: "unity_list_tools", arguments: { includeSchemas: true, names: reported, includePipeline: false } });
		const viaCall = await client.callTool({ name: "unity_call", arguments: { tool: "list_tools", params: { includeSchemas: true, tools: reported, includePipeline: false } } });
		for (const result of [direct, viaCall]) {
			assert.notEqual(result.isError, true);
			const listed = JSON.parse(toolText(result));
			assert.deepEqual(listed.tools.map((t: { name: string }) => t.name), ["unity_manage_build", "unity_run_command"]);
			assert.ok(listed.tools.every((t: { inputSchema?: unknown }) => t.inputSchema));
			assert.deepEqual(listed.notFound.map((n: { name: string; actionOf: string[] }) => [n.name, n.actionOf]), [["get_state", ["unity_manage_editor"]], ["build_status", ["unity_manage_build"]]]);
			assert.equal(listed.schemaNote, undefined);
		}

		const rejected = await client.callTool({ name: "unity_list_tools", arguments: { includeSchemas: true, bogus: 1 } });
		assert.equal(rejected.isError, true);
		const error = JSON.parse(toolText(rejected));
		assert.equal(error.code, "INVALID_ARGS");
		assert.deepEqual(error.unsupported, ["bogus"]);
		assert.equal(error.tools, undefined, "no catalog with a refused argument");

		const everything = JSON.parse(toolText(await client.callTool({ name: "unity_list_tools", arguments: { includeSchemas: true, includePipeline: false } })));
		assert.ok(everything.approxTokens > 0);
		assert.match(everything.schemaNote, /tools:\[/);

		const resource = JSON.parse(String(((await client.readResource({ uri: "unity://server/tools?schemas=true&tools=run_command" })).contents[0] as { text?: string }).text));
		assert.deepEqual(resource.tools.map((t: { name: string }) => t.name), ["unity_run_command"]);
		bridge.send = async () => { throw new BridgeDisconnectedError("The editor reports reloading.", true, { code: "EDITOR_RELOADING" }); };
		const offline = JSON.parse(toolText(await client.callTool({ name: "unity_list_tools", arguments: {
			tools: ["doctor", "run_command", "pipeline:missing"], includePipeline: false,
		} })));
		assert.deepEqual(offline.unresolved, ["run_command", "pipeline:missing"]);
		assert.equal(offline.notFound, undefined);
		assert.deepEqual(offline.tools.map((t: { name: string }) => t.name), ["unity_doctor"]);
		assert.equal(offline.editorRegistry.available, false);
		assert.equal(offline.editorRegistry.code, "EDITOR_RELOADING");
		assert.equal(offline.editorRegistry.retryable, true);
	} finally {
		await client.close();
		core.dispose();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("unity_list_tools' schema and its argument validator list the same parameters", () => {
	const listTools = passthroughTools.find((t) => t.name === "unity_list_tools")!;
	const declared = Object.keys((listTools.inputSchema as { properties: Record<string, unknown> }).properties).sort();
	const check = validateListToolsArgs({ nope: 1 });
	assert.ok(!check.ok);
	assert.deepEqual([...check.error.supported].sort(), declared);
});

// ─── unity_list_tools: description detail and hints ───────────

const SCENE_TEXT = "Manage scenes. Loads, saves and creates scenes; pass path for a scene file.";
const BUILD_TEXT = "Build players. Runs as a job; wait for it with unity_job.";
const PREFAB_TEXT = "Edit prefabs. Opens a prefab stage, applies overrides and saves.";
const PING_TEXT = "Ping the editor.";

interface ListedTool {
	name: string;
	source: string;
	description?: string;
	inputSchema?: unknown;
	advertised?: false;
}
interface ListedGroup {
	tools: ListedTool[];
	children?: ListedGroup[];
}
interface Listed {
	count: number;
	total: number;
	tools: ListedTool[];
	groups?: ListedGroup[];
	hint?: string;
	fullDescription?: string;
	schemaNote?: string;
	unityToolsUnavailable?: string;
}

/** A core over a fake editor with three multi-sentence Unity tools and a one-sentence one, and a client that lists its tools. */
async function withListing(profile: string | undefined, run: (ctx: {
	client: Client;
	bridge: FakeBridge;
	list: (args?: Record<string, unknown>) => Promise<Listed>;
}) => Promise<void>): Promise<void> {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-list-detail-"));
	const bridge = new FakeBridge(project);
	bridge.connectedFlag = true;
	const schema = { type: "object", properties: { action: { type: "string" } } };
	bridge.tools = [
		{ name: "manage_scene", description: SCENE_TEXT, inputSchema: schema, tags: ["scenes"] },
		{ name: "manage_build", description: BUILD_TEXT, inputSchema: schema, tags: ["build"] },
		{ name: "manage_prefab", description: PREFAB_TEXT, inputSchema: schema, tags: ["prefabs"] },
		{ name: "ping", description: PING_TEXT, inputSchema: schema, tags: ["probe"] },
	];
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), profileSpec: profile, log: () => {}, explicitProjectPath: () => undefined });
	const session = core.createSession({ id: "list-detail", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	await session.server.connect(serverSide);
	const client = new Client({ name: "t", version: "1" });
	await client.connect(clientSide);
	try {
		const list = async (args: Record<string, unknown> = {}) =>
			JSON.parse(toolText(await client.callTool({ name: "unity_list_tools", arguments: { includePipeline: false, ...args } }))) as Listed;
		await run({ client, bridge, list });
	} finally {
		await client.close();
		core.dispose();
		fs.rmSync(project, { recursive: true, force: true });
	}
}

const descriptionOf = (listed: Listed, name: string) => listed.tools.find((t) => t.name === name)?.description;

test("unity_list_tools: one-line summaries for a listing, the full text for named tools, descriptions overrides either", async () => {
	await withListing(undefined, async ({ client, list }) => {
		const ownText = passthroughTools.find((t) => t.name === "unity_list_tools")!.description!;
		assert.ok(ownText.length > summarizeToolDescription(ownText).length, "unity_list_tools has more than one sentence");

		// Every listing that names no tool: first sentences, and the note on how to read one tool in full.
		for (const args of [{}, { query: "scene" }, { filter: "scene" }, { tag: "scenes" }, { limit: 200 }, { offset: 0, limit: 200 }, { advertised: true }]) {
			const listed = await list(args);
			assert.equal(descriptionOf(listed, "unity_manage_scene"), "Manage scenes.", JSON.stringify(args));
			assert.ok(listed.tools.every((t) => t.description === summarizeToolDescription(t.description ?? "")), JSON.stringify(args));
			assert.equal(listed.fullDescription, LIST_TOOLS_FULL_DESCRIPTION_NOTE, JSON.stringify(args));
			assert.equal(listed.tools[0].inputSchema, undefined);
		}
		const unfiltered = await list();
		assert.equal(descriptionOf(unfiltered, "unity_list_tools"), summarizeToolDescription(ownText), "local tools are summarized too");
		assert.match(LIST_TOOLS_FULL_DESCRIPTION_NOTE, /tools:\[.*includeSchemas:true/);

		// Naming tools is the lookup before a call: the whole text, and nothing more to fetch.
		const named = await list({ tools: ["manage_scene", "list_tools"] });
		assert.equal(descriptionOf(named, "unity_manage_scene"), SCENE_TEXT);
		assert.equal(descriptionOf(named, "unity_list_tools"), ownText);
		assert.equal(named.fullDescription, undefined);
		assert.equal((await list({ names: ["manage_build"] })).tools[0].description, BUILD_TEXT);
		assert.equal((await list({ tools: ["manage_build"], tag: "build" })).tools[0].description, BUILD_TEXT);

		// descriptions overrides the default in both directions.
		const everythingFull = await list({ descriptions: "full" });
		assert.equal(descriptionOf(everythingFull, "unity_manage_scene"), SCENE_TEXT);
		assert.equal(descriptionOf(everythingFull, "unity_list_tools"), ownText);
		assert.equal(everythingFull.fullDescription, undefined);
		assert.equal(descriptionOf(await list({ query: "scene", descriptions: "full" }), "unity_manage_scene"), SCENE_TEXT);
		const namedSummary = await list({ tools: ["manage_scene"], descriptions: "summary" });
		assert.equal(namedSummary.tools[0].description, "Manage scenes.");
		assert.equal(namedSummary.fullDescription, LIST_TOOLS_FULL_DESCRIPTION_NOTE);

		// includeSchemas adds schemas and leaves the description detail alone.
		const allSchemas = await list({ includeSchemas: true });
		assert.ok(allSchemas.tools.every((t) => t.inputSchema !== undefined));
		assert.equal(descriptionOf(allSchemas, "unity_manage_scene"), "Manage scenes.");
		assert.match(String(allSchemas.schemaNote), /tools:\[/);
		const allSchemasFull = await list({ includeSchemas: true, descriptions: "full" });
		assert.ok(allSchemasFull.tools.every((t) => t.inputSchema !== undefined));
		assert.equal(descriptionOf(allSchemasFull, "unity_manage_scene"), SCENE_TEXT);
		const lookup = await list({ tools: ["manage_scene"], includeSchemas: true });
		assert.deepEqual([lookup.tools[0].description, lookup.tools[0].inputSchema !== undefined, lookup.schemaNote], [SCENE_TEXT, true, undefined]);
		const lookupSummary = await list({ tools: ["manage_scene"], includeSchemas: true, descriptions: "summary" });
		assert.deepEqual([lookupSummary.tools[0].description, lookupSummary.tools[0].inputSchema !== undefined], ["Manage scenes.", true]);

		// compact carries no descriptions, so there is nothing to expand; an empty page neither.
		const compact = await list({ compact: true });
		assert.ok(compact.tools.every((t) => !("description" in t)));
		assert.equal(compact.fullDescription, undefined);
		assert.equal((await list({ query: "matches-no-tool-at-all" })).fullDescription, undefined);
		const grouped = await list({ groupBy: "source" });
		assert.equal(grouped.fullDescription, LIST_TOOLS_FULL_DESCRIPTION_NOTE);
		assert.match(JSON.stringify(grouped.groups), /"description":"Manage scenes\."/);

		// The note goes out when the page cut a description short: a one-sentence description is whole already.
		const oneSentence = await list({ tag: "probe" });
		assert.deepEqual(oneSentence.tools.map((t) => t.description), [PING_TEXT]);
		assert.equal(oneSentence.fullDescription, undefined);
		assert.equal((await list({ tools: ["ping"], descriptions: "summary" })).fullDescription, undefined);
		assert.equal((await list({ tools: ["ping", "manage_scene"], descriptions: "summary" })).fullDescription, LIST_TOOLS_FULL_DESCRIPTION_NOTE);
		assert.equal((await list({ groupBy: "tag", tag: "probe" })).fullDescription, undefined);

		// The same listing code behind unity_call and the catalog resource.
		const viaCall = async (params: Record<string, unknown>) =>
			JSON.parse(toolText(await client.callTool({ name: "unity_call", arguments: { tool: "list_tools", params: { includePipeline: false, ...params } } }))) as Listed;
		assert.equal(descriptionOf(await viaCall({}), "unity_manage_scene"), "Manage scenes.");
		assert.equal((await viaCall({})).fullDescription, LIST_TOOLS_FULL_DESCRIPTION_NOTE);
		assert.equal(descriptionOf(await viaCall({ tools: ["manage_scene"] }), "unity_manage_scene"), SCENE_TEXT);
		assert.equal(descriptionOf(await viaCall({ query: "scene", descriptions: "full" }), "unity_manage_scene"), SCENE_TEXT);
		const resource = async (uri: string) => JSON.parse(String(((await client.readResource({ uri })).contents[0] as { text?: string }).text)) as Listed;
		assert.equal(descriptionOf(await resource("unity://server/tools"), "unity_manage_scene"), "Manage scenes.");
		assert.equal((await resource("unity://server/tools")).fullDescription, LIST_TOOLS_FULL_DESCRIPTION_NOTE);
		assert.equal(descriptionOf(await resource("unity://server/tools?tools=manage_scene"), "unity_manage_scene"), "Manage scenes.", "the resource is summaries unless schemas are asked for");
		const fullResource = await resource("unity://server/tools?schemas=true&tools=manage_scene");
		assert.deepEqual([descriptionOf(fullResource, "unity_manage_scene"), fullResource.tools[0].inputSchema !== undefined, fullResource.fullDescription], [SCENE_TEXT, true, undefined]);

		// A value that is no description detail, and compact beside one, are refused on every way in: nothing is listed.
		const refusals: Array<[Record<string, unknown>, string]> = [
			[{ descriptions: "brief" }, "invalid"],
			[{ descriptions: true }, "invalid"],
			[{ compact: true, descriptions: "full" }, "conflict"],
			[{ compact: true, descriptions: "summary" }, "conflict"],
		];
		for (const [args, field] of refusals) {
			for (const call of [{ name: "unity_list_tools", arguments: args }, { name: "unity_call", arguments: { tool: "unity_list_tools", params: args } }]) {
				const refused = await client.callTool(call);
				const error = JSON.parse(toolText(refused));
				assert.equal(refused.isError, true, JSON.stringify(call));
				assert.equal(error.code, "INVALID_ARGS", JSON.stringify(call));
				assert.ok(error[field], `${JSON.stringify(call)} names the ${field}`);
				assert.match(error.error, /Nothing was listed/);
				assert.equal(error.tools, undefined);
			}
		}
		assert.deepEqual(JSON.parse(toolText(await client.callTool({ name: "unity_list_tools", arguments: { compact: true, descriptions: "full" } }))).conflict, ["compact", "descriptions"]);
		// compact:false, and a description detail a strict-mode client sends as null or "", are no conflict.
		assert.equal(descriptionOf(await list({ compact: false, descriptions: "full" }), "unity_manage_scene"), SCENE_TEXT);
		assert.ok((await list({ compact: true, descriptions: null })).tools.every((t) => !("description" in t)));
		assert.ok((await list({ compact: "true", descriptions: "" })).tools.every((t) => !("description" in t)));
	});
});

/** Names on a page, flat or grouped, in listing order; a tool with several tags is named once. */
function listedNames(listed: Listed): string[] {
	const walk = (group: ListedGroup): ListedTool[] => [...group.tools, ...(group.children ?? []).flatMap(walk)];
	return [...new Set((listed.groups ? listed.groups.flatMap(walk) : listed.tools).map((t) => t.name))];
}

test("unity_list_tools: the description detail changes no page, filter or grouping", async () => {
	await withListing("core", async ({ list }) => {
		// Everything but the description text, the note about it and the stability mark that comes with whole descriptions.
		const shape = (listed: Listed) => JSON.parse(JSON.stringify(listed, (key, value) => (key === "description" || key === "fullDescription" || key === "stability" ? undefined : value)));
		const listings: Record<string, unknown>[] = [
			{}, { query: "scene" }, { filter: "manage" }, { tag: "setup" }, { limit: 3 }, { offset: 2, limit: 3 }, { offset: 999 },
			{ groupBy: "tag" }, { groupBy: "source" }, { groupBy: "tag", offset: 1, limit: 4 }, { groupBy: "source", tag: "control" },
			{ advertised: false }, { advertised: true, groupBy: "tag" }, { includeSchemas: true, limit: 2 }, { includeSchemas: true, tag: "scenes", groupBy: "source" },
			{ tools: ["manage_scene", "doctor", "no_such_tool"] }, { tools: ["manage_prefab"], groupBy: "source" }, { tools: ["manage_build"], query: "build", tag: "build" },
		];
		for (const args of listings) {
			const byDefault = await list(args);
			const summary = await list({ ...args, descriptions: "summary" });
			const full = await list({ ...args, descriptions: "full" });
			assert.deepEqual(shape(summary), shape(full), JSON.stringify(args));
			assert.deepEqual(shape(byDefault), shape(full), JSON.stringify(args));
			if (!("includeSchemas" in args)) {
				const compact = await list({ ...args, compact: true });
				assert.deepEqual([listedNames(compact), compact.count, compact.total], [listedNames(full), full.count, full.total], JSON.stringify(args));
			}
		}

		// Pages of either detail are disjoint and add up to the unpaged list, flat or grouped.
		const everything = listedNames(await list({ compact: true }));
		assert.ok(everything.length > 8);
		for (const extra of [{}, { descriptions: "full" }, { groupBy: "source" }, { groupBy: "tag", descriptions: "summary" }]) {
			const paged: string[] = [];
			for (let offset = 0; offset < everything.length; offset += 4) paged.push(...listedNames(await list({ ...extra, offset, limit: 4 })));
			assert.deepEqual([...paged].sort(), everything, JSON.stringify(extra));
			assert.equal(new Set(paged).size, paged.length, JSON.stringify(extra));
		}
	});
});

test("unity_list_tools sends a hint only for tools the profile hides, an unreachable editor or a resource read", async () => {
	const readCatalog = async (client: Client, uri: string) => JSON.parse(String(((await client.readResource({ uri })).contents[0] as { text?: string }).text)) as Listed;

	// Full profile, editor reachable: nothing to say.
	await withListing("full", async ({ client, bridge, list }) => {
		for (const args of [{}, { query: "scene" }, { tools: ["manage_scene"] }, { compact: true }, { includeSchemas: true, tools: ["manage_build"] }, { groupBy: "tag" }]) {
			const listed = await list(args);
			assert.equal(listed.hint, undefined, JSON.stringify(args));
			assert.equal(listed.unityToolsUnavailable, undefined);
		}
		const viaCall = JSON.parse(toolText(await client.callTool({ name: "unity_call", arguments: { tool: "list_tools", params: { includePipeline: false } } }))) as Listed;
		assert.equal(viaCall.hint, undefined);

		// The catalog resource is read by clients that may show no tool: its text says how every tool is reached.
		for (const uri of ["unity://server/tools", "unity://server/tools?schemas=true&tools=manage_scene", "unity://server/tools?tag=scenes"]) {
			assert.equal((await readCatalog(client, uri)).hint, LIST_TOOLS_HINTS.resource, uri);
		}
		assert.match(LIST_TOOLS_HINTS.resource, /unity_call \{tool, params\}/);

		bridge.send = async () => { throw new BridgeDisconnectedError("The editor reports reloading.", true, { code: "EDITOR_RELOADING" }); };
		const offline = await list();
		assert.equal(offline.hint, LIST_TOOLS_HINTS.editorUnavailable);
		assert.equal(offline.unityToolsUnavailable, "The editor reports reloading.");
		assert.ok(offline.tools.some((t) => t.name === "unity_doctor"), "local tools are still listed");
		// A named Unity tool cannot be looked up now: the answer says so instead of calling it unknown.
		const lookup = await list({ tools: ["manage_scene"], includeSchemas: true }) as Listed & { unresolved?: string[]; notFound?: unknown };
		assert.deepEqual([lookup.count, lookup.unresolved, lookup.notFound, lookup.hint], [0, ["manage_scene"], undefined, LIST_TOOLS_HINTS.editorUnavailable]);
		assert.equal((await readCatalog(client, "unity://server/tools")).hint, `${LIST_TOOLS_HINTS.resource} ${LIST_TOOLS_HINTS.editorUnavailable}`);
	});

	// A reduced profile: the hint explains advertised:false wherever such a tool is on the page.
	await withListing("core", async ({ client, bridge, list }) => {
		const all = await list();
		const hidden = all.tools.filter((t) => t.advertised === false).map((t) => t.name);
		assert.ok(hidden.includes("unity_manage_prefab"), "the core profile hides the prefab tool");
		assert.equal(all.hint, LIST_TOOLS_HINTS.hidden);
		// Each call the hint names is one the server accepts as written.
		assert.match(LIST_TOOLS_HINTS.hidden, /advertised:false.*unity_call \{tool, params\}.*unity_manage_tools \{action:"activate", tools:\[…\]\}/);
		for (const args of [{ tools: ["manage_prefab"] }, { advertised: false, compact: true }, { groupBy: "tag", tag: "prefabs" }, { query: "prefab", includeSchemas: true }, { limit: 1, advertised: false }]) {
			assert.equal((await list(args)).hint, LIST_TOOLS_HINTS.hidden, JSON.stringify(args));
		}
		assert.equal((await readCatalog(client, "unity://server/tools")).hint, `${LIST_TOOLS_HINTS.resource} ${LIST_TOOLS_HINTS.hidden}`);

		// A page without a hidden tool gets no hint.
		assert.equal((await list({ advertised: true })).hint, undefined);
		assert.equal((await list({ tools: ["list_tools"] })).hint, undefined);
		assert.equal((await list({ query: "matches-no-tool-at-all" })).hint, undefined);

		bridge.send = async () => { throw new BridgeDisconnectedError("The editor reports reloading.", true, { code: "EDITOR_RELOADING" }); };
		assert.equal((await list({ advertised: true })).hint, LIST_TOOLS_HINTS.editorUnavailable);
		// Hidden local tools are still on the page while the editor is away: both conditions are named.
		assert.equal((await list()).hint, `${LIST_TOOLS_HINTS.hidden} ${LIST_TOOLS_HINTS.editorUnavailable}`);
	});
});

test("a Unity tool's details: tools/list points to them, unity_list_tools returns them with full descriptions", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-details-"));
	const bridge = new FakeBridge(project);
	bridge.connectedFlag = true;
	bridge.tools = [{ name: "manage_scene", description: "Open, save and list scenes.", details: "Reference: every action explained.", inputSchema: { type: "object" }, tags: ["scenes"] }];
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined });
	const session = core.createSession({ id: "details", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	await session.server.connect(serverSide);
	const client = new Client({ name: "t", version: "1" });
	await client.connect(clientSide);
	const list = async (args: Record<string, unknown>) => JSON.parse(toolText(await client.callTool({ name: "unity_list_tools", arguments: { includePipeline: false, ...args } }))) as Listed;
	try {
		const advertised = (await client.listTools()).tools.find((t) => t.name === "unity_manage_scene");
		assert.equal(advertised?.description, 'Open, save and list scenes. See unity_list_tools {"tools":["manage_scene"]}.');
		assert.equal((await list({ tools: ["manage_scene"] })).tools[0].description, "Open, save and list scenes.\n\nReference: every action explained.");
		assert.equal((await list({ tools: ["unity_manage_scene"] })).tools[0].description, "Open, save and list scenes.\n\nReference: every action explained.");
		assert.equal((await list({ query: "manage_scene", descriptions: "full" })).tools[0].description, "Open, save and list scenes.\n\nReference: every action explained.");
		const summary = await list({ query: "manage_scene" });
		assert.equal(summary.tools[0].description, "Open, save and list scenes.");
		assert.equal((await list({ query: "every action explained" })).tools[0]?.name, "unity_manage_scene", "query searches the details");
		// The local tools' details travel the same way.
		const status = (await list({ tools: ["unity_get_status"] })).tools[0].description ?? "";
		assert.ok(status.includes("\n\n"), "unity_get_status: full description includes its details");
		assert.ok((await client.listTools()).tools.find((t) => t.name === "unity_get_status")?.description?.endsWith('See unity_list_tools {"tools":["get_status"]}.'));
	} finally {
		await client.close();
		core.dispose();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("pipeline commands on a page come with how to call them and where their parameters are", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-pipe-hint-"));
	const pipeline = http.createServer((req, res) => {
		res.writeHead(200, { "content-type": "application/json" });
		res.end(JSON.stringify(req.url?.startsWith("/api/commands")
			? { commands: [{ name: "lighting.bake", description: "Bake lighting. Blocks until the bake ends.", tags: ["lighting"] }], total: 1, offset: 0, limit: 50 }
			: { success: true, result: "ran" }));
	});
	await new Promise<void>((r) => pipeline.listen(0, "127.0.0.1", () => r()));
	fs.mkdirSync(path.join(project, "Library", "Pipeline"), { recursive: true });
	fs.writeFileSync(path.join(project, "Library", "Pipeline", ".unity-pipeline-port"), JSON.stringify({
		pid: process.pid, port: (pipeline.address() as { port: number }).port, projectPath: project, evalToken: "tok", lastHeartbeat: new Date().toISOString(),
	}));
	const bridge = new FakeBridge(project);
	bridge.connectedFlag = true;
	// The full profile hides no tool, so the only hint on a page is the pipeline one.
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), profileSpec: "full", log: () => {}, explicitProjectPath: () => undefined });
	const session = core.createSession({ id: "pipe-hint", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	await session.server.connect(serverSide);
	const client = new Client({ name: "t", version: "1" });
	await client.connect(clientSide);
	const list = async (args: Record<string, unknown>) => JSON.parse(toolText(await client.callTool({ name: "unity_list_tools", arguments: args }))) as Listed;
	try {
		// A pipeline command is no MCP tool and its listing entry has no schema, so the answer says how to go on.
		const all = await list({});
		assert.ok(all.tools.some((t) => t.name === "pipeline:lighting.bake" && t.source === "pipeline" && t.description === "Bake lighting."));
		assert.equal(all.hint, LIST_TOOLS_HINTS.pipeline);
		const lookup = await list({ tools: ["pipeline:lighting.bake"], includeSchemas: true });
		assert.deepEqual([lookup.tools[0].description, lookup.tools[0].inputSchema, lookup.hint], ["Bake lighting. Blocks until the bake ends.", undefined, LIST_TOOLS_HINTS.pipeline]);
		assert.equal((await list({ groupBy: "source", compact: true })).hint, LIST_TOOLS_HINTS.pipeline);
		assert.match(LIST_TOOLS_HINTS.pipeline, /unity_call \{tool:"pipeline:<name>", params\}.*unity_pipeline \{action:"list", query:"<name>", detail:"full"\}/);

		// No pipeline command on the page: no hint.
		assert.equal((await list({ query: "scene" })).hint, undefined);
		assert.equal((await list({ includePipeline: false })).hint, undefined);

		// The calls the hint names work as written.
		const ran = await client.callTool({ name: "unity_call", arguments: { tool: "pipeline:lighting.bake", params: {} } });
		assert.notEqual(ran.isError, true, toolText(ran));
		const commands = await client.callTool({ name: "unity_pipeline", arguments: { action: "list", query: "lighting.bake", detail: "full" } });
		assert.notEqual(commands.isError, true, toolText(commands));
		assert.match(toolText(commands), /lighting\.bake/);
	} finally {
		await client.close();
		core.dispose();
		await new Promise<void>((r) => pipeline.close(() => r()));
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("core profile: a hidden tool is found, looked up and called with what the tool descriptions and the answers say", async () => {
	await withListing("core", async ({ client, bridge, list }) => {
		const advertised = (await client.listTools()).tools;
		assert.ok(!advertised.some((t) => t.name === "unity_manage_prefab"), "the client's list has no prefab tool");
		const text = (name: string) => String(advertised.find((t) => t.name === name)?.description);

		// unity_list_tools says that the client's list can be a subset, then the three steps.
		assert.match(text("unity_list_tools"), /Your client's list can be a subset \(UNITY_MCP_PROFILE\) or stale: look here before deciding that a tool does not exist\./);
		assert.match(text("unity_list_tools"), /\(1\) Find: \{query:.*one-line summary.*\(2\) Look up: \{tools:\[.*includeSchemas:true\}.*full descriptions and input schemas.*\(3\) Call: .*unity_call \{tool, params\} when your client does not list it/);
		// The two other tools of every profile describe the same flow.
		assert.match(text("unity_call"), /absent from your cached tool list.*unity_list_tools \{query:.*one-line summaries.*unity_list_tools \{tools:\[.*includeSchemas:true\}.*then call it here/);
		assert.match(text("unity_manage_tools"), /Hidden tools stay callable via unity_call: .*unity_list_tools \{advertised:false\} \(one-line summaries\).*unity_list_tools \{tools:\[…\], includeSchemas:true\}/);
		const catalog = (await client.listResources()).resources.find((r) => r.uri === "unity://server/tools");
		assert.match(String(catalog?.description), /can still be invoked via unity_call.*one-line summary.*Full descriptions and input schemas: read unity:\/\/server\/tools\?schemas=true/);

		// (1) Find: a one-line summary, marked as hidden, with how to call it and how to read it in full.
		const found = await list({ query: "prefab" });
		const hit = found.tools.find((t) => t.name === "unity_manage_prefab");
		assert.deepEqual([hit?.description, hit?.advertised, hit?.inputSchema], ["Edit prefabs.", false, undefined]);
		assert.equal(found.hint, LIST_TOOLS_HINTS.hidden);
		assert.equal(found.fullDescription, LIST_TOOLS_FULL_DESCRIPTION_NOTE);
		// (2) Look up by name: the whole description and the schema.
		const lookedUp = await list({ tools: ["unity_manage_prefab"], includeSchemas: true });
		assert.deepEqual([lookedUp.tools[0].description, lookedUp.tools[0].inputSchema !== undefined, lookedUp.fullDescription], [PREFAB_TEXT, true, undefined]);
		// (3) Call it through unity_call.
		const called = await client.callTool({ name: "unity_call", arguments: { tool: "unity_manage_prefab", params: { action: "open" } } });
		assert.notEqual(called.isError, true, toolText(called));
		assert.deepEqual(bridge.calls, ["manage_prefab"]);
		// Or advertise it, with the call the hint gives.
		const activated = JSON.parse(toolText(await client.callTool({ name: "unity_manage_tools", arguments: { action: "activate", tools: ["unity_manage_prefab"] } })));
		assert.deepEqual(activated.added, ["unity_manage_prefab"]);
		assert.equal((await list({ tools: ["manage_prefab"] })).hint, undefined);
	});
});

test("a plugin INVALID_ARGS hint is rewritten to the exact-name schema lookup", () => {
	const err = new UnityToolError("bad args", "INVALID_ARGS", { data: { hint: "Fix the listed argProblems and retry; unity_list_tools {includeSchemas:true, filter:\"manage_scene\"} shows the schema." } });
	const text = formatUnityError(err).content[0].text;
	assert.match(text, /unity_list_tools \{includeSchemas:true, tools:\[\\"manage_scene\\"\]\} shows the schema/);
	assert.doesNotMatch(text, /filter:/);
});

test("session cap, body limit, unknown routes, missing session header", async () => {
	const h = await startHarness({ maxSessions: 1, maxBodyBytes: 2048 });
	try {
		const first = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: INIT_BODY });
		assert.equal(first.status, 200);
		const second = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: INIT_BODY });
		assert.equal(second.status, 503);
		assert.match(second.body, /UNITY_MCP_HTTP_MAX_SESSIONS/);

		const big = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: JSON.stringify({ pad: "x".repeat(4096) }) });
		assert.equal(big.status, 413);

		const notInit = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/list" }) });
		assert.equal(notInit.status, 400);

		const badJson = await rawRequest(h.url, { method: "POST", headers: MCP_HEADERS, body: "{nope" });
		assert.equal(badJson.status, 400);

		const nowhere = await rawRequest(h.url, { path: "/elsewhere" });
		assert.equal(nowhere.status, 404);
	} finally {
		await h.close();
	}
});
