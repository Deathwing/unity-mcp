import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { recordActivity, runActivityHistory } from "./activity-history.js";
import { parseDisabledUnityTools } from "./disabled-tools.js";
import { createUnityMcpCore } from "./server-core.js";
import { runInSessionScope } from "./session-scope.js";
import { UnityBridge } from "./unity-bridge.js";

const owner = { sessionId: "private-token", clientName: "private-client" };
const signal = new AbortController().signal;
const success = async () => ({ content: [{ type: "text", text: "private-result" }] });

function list(args: Record<string, unknown>, project?: string) {
	const result = runActivityHistory(args, project);
	assert.ok("entries" in result && result.entries);
	return result;
}

test("activity history evicts oldest, uses completion order and isolates identical transport IDs", async () => {
	assert.throws(() => runActivityHistory({}), /session/);
	await runInSessionScope({ ...owner }, async () => {
		for (let i = 0; i < 258; i++) await recordActivity("unity_job", "direct", () => "A", signal, success);
		const page = list({ limit: 1 }, "A");
		assert.equal(page.evicted, 2);
		assert.equal(page.retained, 256);
		assert.equal(page.entries?.[0].sequence, 258);
		assert.equal(page.truncated, true);
		assert.equal(list({ action: "export" }, "A").entries?.[0].sequence, 3);
		assert.equal(list({ since: "2999-01-01T00:00:00Z" }, "A").matched, 0);
		assert.equal(runInSessionScope({ ...owner }, () => list({}, "A").retained), 0);
		assert.equal(list({}, "B").retained, 0);
		assert.equal(list({}, "A").retained, 0);
	});
});

test("clear requires confirmation, invalidates pending writes and leaves dispatch results unchanged", () =>
	runInSessionScope({ ...owner }, async () => {
		const pending = recordActivity("unity_job", "direct", () => undefined, signal, success);
		for (const args of [{ action: "clear" }, { action: "clear", confirm: true, tool: "unity_job" }, { limit: 0 }, { path: "file" }])
			assert.throws(() => runActivityHistory(args));
		runActivityHistory({ action: "clear", confirm: true });
		assert.deepEqual(await pending, await success());
		assert.equal(list({}).retained, 0);
		const controller = new AbortController();
		controller.abort();
		await assert.rejects(recordActivity("unity_job", "direct", () => undefined, controller.signal,
			async () => { throw new Error("private-exception"); }), /private-exception/);
		assert.equal(list({ outcome: "canceled" }).matched, 1);
		assert.doesNotMatch(JSON.stringify(runActivityHistory({})), /private/);
	}));

test("metadata ignores images, oversized bodies and unrecognized error details", () =>
	runInSessionScope({ ...owner }, async () => {
		const text = JSON.stringify({ code: "PRIVATE_CUSTOM_CODE", error: "private-message", jobId: "private-job", state: "private-state" });
		for (const content of [
			[{ type: "image", data: "private-image" }, { type: "text", text }],
			[{ type: "text", text: text.padEnd(65537) }],
			[{ type: "text", text }],
		]) {
			await recordActivity("unity_job", "direct", () => undefined, signal, async () => ({ isError: true, content }));
		}
		const report = list({ action: "export" });
		assert.equal(report.entries?.filter(e => e.jobRef).length, 1);
		assert.doesNotMatch(JSON.stringify(report), /private/i);
	}));

class HistoryBridge extends UnityBridge {
	override get isConnected() { return true; }
	override async send() { return { tools: [{ name: "test_action", description: "Test", inputSchema: { type: "object" } }] }; }
	override async callTool(tool: string) {
		return tool === "test_action" ? { jobId: "private-job", state: "queued", result: "private-result" }
			: { success: false, code: "CUSTOM_PRIVATE_CODE", error: "private-error" };
	}
}

async function exercise(disabled: string, run: (client: Client) => Promise<void>) {
	const bridge = new HistoryBridge({ host: "127.0.0.1", port: 1 });
	const core = createUnityMcpCore({ bridge, version: "test", disabledTools: parseDisabledUnityTools(disabled), log: () => {} });
	const session = core.createSession({ id: owner.sessionId, rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: owner.clientName, version: "1" });
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		await client.listTools();
		await run(client);
	} finally {
		await client.close();
		core.dispose();
	}
}

test("MCP logs direct, wrapped, local, unknown and blocked calls without retaining payloads", () => exercise("manage_scene", async client => {
	async function read(args: Record<string, unknown> = {}) {
		const result = await client.callTool({ name: "unity_activity_history", arguments: args });
		assert.ok(!result.isError, JSON.stringify(result.content));
		const text = (result.content as Array<{ text: string }>)[0].text;
		assert.doesNotMatch(text, /private/i);
		return JSON.parse(text);
	}
	await client.callTool({ name: "unity_test_action", arguments: { secret: "private-arg" } });
	await client.callTool({ name: "unity_call", arguments: { tool: "test_action", detach: true } });
	await client.callTool({ name: "unity_call", arguments: { tool: "manage_scene" } });
	await client.callTool({ name: "unity_call", arguments: { tool: "private-name" } });
	await client.callTool({ name: "unity_manage_tools", arguments: { action: "private-invalid" } });
	await client.callTool({ name: "unity_call", arguments: { tool: "activity_history" } });
	const report = await read({ action: "export" });
	assert.equal(report.retained, 5);
	const [first, second, blocked, unknown, local] = report.entries;
	assert.equal(first.tool, "unity_test_action");
	assert.equal(first.via, "direct");
	assert.equal(second.via, "unity_call");
	assert.ok(first.durationMs >= 0);
	assert.equal(first.jobState, "queued");
	assert.match(first.jobRef, /^[a-f0-9]{24}$/);
	assert.equal((await read({ jobRef: first.jobRef })).matched, 2);
	assert.equal(blocked.outcome, "blocked");
	assert.equal(blocked.code, "TOOL_DISABLED");
	assert.equal(unknown.tool, "unknown");
	assert.equal(local.tool, "unity_manage_tools");
	assert.equal(local.outcome, "error");
	const summary = await read({ action: "summary", tool: "unity_test_action", outcome: "success" });
	assert.equal(summary.tools[0].success, 2);
	assert.equal((await read({ action: "clear", confirm: true })).cleared, 5);
	assert.equal((await read()).retained, 0);
}));

test("denylist closes both history routes", () => exercise("activity_history", async client => {
	for (const request of [{ name: "unity_activity_history" }, { name: "unity_call", arguments: { tool: "activity_history" } }]) {
		const result = await client.callTool(request);
		assert.equal(result.isError, true);
		assert.match(JSON.stringify(result.content), /TOOL_DISABLED/);
	}
}));
