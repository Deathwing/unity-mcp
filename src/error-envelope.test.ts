// Every failed call renders as one JSON envelope.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { errorEnvelope, LocalToolError, prettyResults, resultJson } from "./error-envelope.js";
import { createUnityMcpCore, formatLocalToolError, formatUnityError, resultErrorContent, unityResultToContent } from "./server-core.js";
import {
	BridgeDisconnectedError,
	BridgeProtocolError,
	BridgeRequestError,
	errorFromFrame,
	RequestDeadlineError,
	UnityBridge,
	UnityToolError,
} from "./unity-bridge.js";

function parsed(result: { content: Array<{ type: string; text?: string }>; isError?: boolean }): Record<string, unknown> {
	assert.equal(result.isError, true);
	const text = result.content[0]?.text ?? "";
	assert.doesNotMatch(text, /^(Unity error|Unity bridge reconnecting|unity-mcp error)/, "no prefixed text");
	const json = JSON.parse(text) as Record<string, unknown>;
	for (const key of ["error", "code", "retryable", "resultKnown"]) assert.ok(key in json, `${key} present in ${text}`);
	return json;
}

test("every bridge, plugin and plain error renders as a parseable envelope", () => {
	const cases: Array<[unknown, Record<string, unknown>]> = [
		[new BridgeDisconnectedError("not sent", true), { code: "NOT_CONNECTED", retryable: true, resultKnown: true, transmitted: false }],
		[new BridgeDisconnectedError("dropped mid-request", false), { code: "CONNECTION_LOST", retryable: false, resultKnown: false, transmitted: true }],
		[new BridgeDisconnectedError("two editors", true, { code: "AMBIGUOUS_EDITOR", candidates: [{ project: "/a", port: 1, pid: 2, state: "ready" }] }), { code: "AMBIGUOUS_EDITOR", retryable: true }],
		[new BridgeDisconnectedError("editor gone mid-call", false, { code: "EDITOR_EXITED" }), { code: "EDITOR_EXITED", resultKnown: false }],
		[new BridgeDisconnectedError("editor gone", true, { code: "EDITOR_EXITED" }), { code: "EDITOR_EXITED", resultKnown: true }],
		[new UnityToolError("busy", "EDITOR_BUSY", { retryable: true, busyReason: "settling", data: { state: "settling" } }), { code: "EDITOR_BUSY", retryable: true, busyReason: "settling", state: "settling", resultKnown: true }],
		[new UnityToolError("queued behind a dialog", "EDITOR_BUSY", { data: { queued: true } }), { resultKnown: false }],
		[new RequestDeadlineError(600_000), { code: "DEADLINE_EXCEEDED", retryable: false, resultKnown: false, transmitted: true }],
		[new RequestDeadlineError(600_000, false), { code: "DEADLINE_EXCEEDED", resultKnown: true, transmitted: false }],
		[new BridgeRequestError("RESULT_UNKNOWN", "silent", { retriable: false, transmitted: true }), { code: "RESULT_UNKNOWN", retryable: false, resultKnown: false }],
		[new BridgeRequestError("SEND_FAILED", "write failed", { retriable: true, transmitted: false }), { code: "SEND_FAILED", retryable: true, resultKnown: true }],
		[new BridgeProtocolError("too large", false), { code: "PROTOCOL_ERROR", transmitted: false }],
		[new Error("something odd"), { code: "UNEXPECTED_ERROR", retryable: false, resultKnown: false }],
	];
	for (const [err, expected] of cases) {
		const json = parsed(formatUnityError(err));
		assert.equal(json.error, (err as Error).message, "the human message is kept");
		for (const [key, value] of Object.entries(expected)) assert.deepEqual(json[key], value, `${(err as Error).message}: ${key}`);
		assert.equal(typeof json.hint === "string" || json.hint === undefined, true);
	}
});

test("only a mid-request drop or a timed-out reconnect of a live editor is described as a reload", () => {
	for (const code of ["EDITOR_NOT_RUNNING", "EDITOR_STARTING", "EDITOR_EXITED", "NOT_CONNECTED"]) {
		const json = parsed(formatUnityError(new BridgeDisconnectedError(`message for ${code}`, true, { code })));
		assert.equal(json.code, code);
		assert.equal(json.error, `message for ${code}`, "err.message is always kept");
		assert.doesNotMatch(`${json.error} ${json.hint}`, /recompile|domain reload/, code);
	}
	assert.match(String(parsed(formatUnityError(new BridgeDisconnectedError("t", true, { code: "RECONNECT_TIMEOUT" }))).hint), /domain reload/);
	assert.match(String(parsed(formatUnityError(new BridgeDisconnectedError("t", false))).hint), /result is unknown/);
});

test("a result that carries an error string is an envelope too", () => {
	const json = parsed(unityResultToContent({ error: "Canceled by client request before execution — the tool did NOT run.", canceled: true }));
	assert.equal(json.code, "TOOL_ERROR");
	assert.equal(json.canceled, true);
	assert.equal(json.resultKnown, true);
	const coded = parsed(unityResultToContent({ error: "bad", code: "INVALID_ARGS", retryable: false, argProblems: [] }));
	assert.equal(coded.code, "INVALID_ARGS");
	assert.deepEqual(coded.argProblems, []);
	// A successful result stays as it was.
	const ok = unityResultToContent({ ok: true });
	assert.equal(ok.isError, undefined);
	assert.deepEqual(JSON.parse((ok.content[0] as { text: string }).text), { ok: true });
});

test("local tool errors: LOCAL_TOOL_ERROR for plain throws, bridge codes kept, structured data spread", () => {
	assert.equal(parsed(formatLocalToolError(new Error("jobId is required"))).code, "LOCAL_TOOL_ERROR");
	assert.equal(parsed(formatLocalToolError(new BridgeDisconnectedError("x", true, { code: "EDITOR_NOT_RUNNING" }))).code, "EDITOR_NOT_RUNNING");
	const stale = parsed(formatLocalToolError(new LocalToolError("DIALOG_CHANGED", "stale", { currentDialogId: "win32-host:1:2:x", changed: ["message"] })));
	assert.equal(stale.currentDialogId, "win32-host:1:2:x");
	assert.deepEqual(stale.changed, ["message"]);
	assert.equal(errorEnvelope({ code: "AMBIGUOUS_PLAYER", message: "x", candidates: [1] }).code, "AMBIGUOUS_PLAYER");
});

test("through the MCP server: a bridge that cannot connect gives JSON for Unity tools, unity_job and local errors", async () => {
	const projectPath = path.join(os.tmpdir(), `unity-envelope-${crypto.randomUUID()}`);
	const bridge = new UnityBridge({ projectPath, heartbeatInterval: 60_000, reconnectGrace: 200, jobReconnectGrace: 200 });
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(["unity_manage_build"]), log: () => {}, explicitProjectPath: () => projectPath });
	const session = core.createSession({ id: "envelope", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "envelope", version: "1" });
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const text = (r: unknown) => ((r as { content: Array<{ text: string }> }).content[0].text);

		const unityCall = await client.callTool({ name: "unity_manage_scene", arguments: { action: "get_active" } });
		assert.equal(JSON.parse(text(unityCall)).code, "NOT_CONNECTED");

		const job = await client.callTool({ name: "unity_job", arguments: { action: "status", jobId: "abc-1" } });
		assert.notEqual(job.isError, true, "a job poll while unreachable is an answer, not an error");
		const jobJson = JSON.parse(text(job));
		assert.equal(jobJson.state, "unreachable");
		assert.equal(jobJson.terminal, false);
		assert.equal(jobJson.jobId, "abc-1");

		const local = await client.callTool({ name: "unity_job", arguments: { action: "status" } });
		assert.equal(local.isError, true);
		assert.equal(JSON.parse(text(local)).code, "LOCAL_TOOL_ERROR");

		const disabled = await client.callTool({ name: "unity_manage_build", arguments: {} });
		assert.equal(JSON.parse(text(disabled)).code, "TOOL_DISABLED");
		const unknown = await client.callTool({ name: "not_a_tool", arguments: {} });
		assert.equal(JSON.parse(text(unknown)).code, "UNKNOWN_TOOL");
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
	}
});

// ─── Result-shaped failures: the plugin answers most errors as RESULTS ──

test("a call whose work may still run reads resultKnown:false on the result path too, with do-not-re-send advice", () => {
	// ExecutionLedger.Interrupted: a reload cut a mutating call off; the bridge's re-send was not run again.
	const interrupted = parsed(unityResultToContent({
		error: "'manage_gameobject' started 3s ago but a domain reload interrupted it before it answered, so it may have partly or fully applied.",
		code: "INTERRUPTED", retryable: false, finished: false, tool: "manage_gameobject",
		suggestion: "Check the current state (read_console, manage_editor get_state, the affected objects or files) before deciding.",
	}, { transmitted: true }));
	assert.equal(interrupted.resultKnown, false);
	assert.equal(interrupted.transmitted, true);
	assert.match(String(interrupted.hint), /Check the current state/, "the plugin's suggestion is the hint");

	// run_command's await budget ran out: the Task keeps running under continuationJobId.
	const timeout = parsed(unityResultToContent({
		success: false, code: "TIMEOUT", retryable: false, taskStillRunning: true, continuationJobId: "req-7",
		error: "The Task returned by Run did not complete within 30000 ms. It keeps running and is still tracked.",
		suggestion: "Poll the continuation job for the real result. Next time pass a larger timeoutMs, or detach:true.",
	}, { transmitted: true }));
	assert.equal(timeout.code, "TIMEOUT");
	assert.equal(timeout.resultKnown, false);
	assert.match(String(timeout.hint), /do NOT re-send it; wait for its result with unity_job \{action:"wait", jobId:"req-7"\}/);
	assert.equal(timeout.suggestion, "Poll the continuation job for the real result. Next time pass a larger timeoutMs, or detach:true.", "the plugin's own fields stay");

	// A run_command await canceled by the client: the Task may still run.
	const canceledAwait = parsed(unityResultToContent({ success: false, canceled: true, code: "CANCELED", taskMayStillRun: true, error: "Canceled by client request while awaiting the Task." }));
	assert.equal(canceledAwait.resultKnown, false);
	assert.match(String(canceledAwait.hint), /may still be running/);

	// A TIMEOUT with nothing applied (Asset Store, record) is a plain failure: the outcome is known.
	const nothingApplied = parsed(unityResultToContent({ error: "The Asset Store did not answer within 20 s.", code: "TIMEOUT", retryable: true }));
	assert.equal(nothingApplied.resultKnown, true);
	assert.equal(nothingApplied.retryable, true);
	assert.match(String(nothingApplied.hint), /retryable/);

	// A held call answered as a result (queued / executing with a jobId) never reads as settled.
	const held = parsed(unityResultToContent({ error: "busy", code: "EDITOR_BUSY", executing: true, queued: false, jobId: "j-1", retryable: false }));
	assert.equal(held.resultKnown, false);
	assert.match(String(held.hint), /still executing — do NOT re-send it/);

	// An explicit resultKnown from the plugin wins.
	assert.equal(parsed(unityResultToContent({ error: "x", code: "INTERRUPTED", resultKnown: true })).resultKnown, true);
});

test("a give-up frame for a call that is still executing reads resultKnown:false, like its hint", () => {
	const frame = errorFromFrame({ id: "abc", error: "The editor is blocked by a modal dialog.", code: "EDITOR_BUSY", retryable: false, busyReason: "blocked_by_dialog", queued: false, executing: true, jobId: "abc" });
	const json = parsed(formatUnityError(frame));
	assert.equal(json.resultKnown, false);
	assert.equal(json.transmitted, true);
	assert.match(String(json.hint), /still executing — do NOT re-send it; wait for its result with unity_job/);
	// A refused call (nothing held) keeps its settled outcome.
	const refused = parsed(formatUnityError(errorFromFrame({ id: "r", error: "dialog", code: "EDITOR_BUSY", retryable: true, busyReason: "blocked_by_dialog" })));
	assert.equal(refused.resultKnown, true);
});

test("the plugin's substring schema hint is pointed at exact names on the result path (INVALID_ARGS is a result)", () => {
	const json = parsed(unityResultToContent({
		error: "Invalid arguments for manage_scene.", code: "INVALID_ARGS", retryable: false, argProblems: [{ kind: "unknown", name: "scenePath" }],
		suggestion: 'Fix the listed argProblems and retry; unity_list_tools {includeSchemas:true, filter:"manage_scene"} shows the schema.',
	}));
	assert.match(String(json.suggestion), /unity_list_tools \{includeSchemas:true, tools:\["manage_scene"\]\} shows the schema/);
	assert.match(String(json.hint), /tools:\["manage_scene"\]/);
	assert.doesNotMatch(JSON.stringify(json), /filter:\\?"manage_scene/);
});

test("through the MCP server: a ToolRegistry INVALID_ARGS result, a still-running result, list_tools and local failures are envelopes", async () => {
	const projectPath = path.join(os.tmpdir(), `unity-envelope-${crypto.randomUUID()}`);
	const bridge = new UnityBridge({ projectPath, heartbeatInterval: 60_000, reconnectGrace: 200, jobReconnectGrace: 200 });
	bridge.callTool = async (tool) => tool === "manage_scene"
		? { error: "Invalid arguments for manage_scene.", code: "INVALID_ARGS", retryable: false, suggestion: 'Fix the listed argProblems and retry; unity_list_tools {includeSchemas:true, filter:"manage_scene"} shows the schema.' }
		: { success: false, code: "TIMEOUT", retryable: false, taskStillRunning: true, continuationJobId: "c-1", error: "The Task did not complete within 30000 ms." };
	bridge.jobStatus = async (jobId) => ({ error: `No job with id '${jobId}'.`, code: "JOB_NOT_FOUND", retryable: false, suggestion: "Jobs are kept for one hour; unity_job {action:'list'} shows the known ones." });
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => projectPath });
	const session = core.createSession({ id: "envelope-results", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "envelope-results", version: "1" });
	const call = async (name: string, args: Record<string, unknown>) =>
		parsed(await client.callTool({ name, arguments: args }) as { content: Array<{ type: string; text?: string }>; isError?: boolean });
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);

		const invalid = await call("unity_manage_scene", { scenePath: "x" });
		assert.equal(invalid.code, "INVALID_ARGS");
		assert.equal(invalid.transmitted, true);
		assert.match(String(invalid.suggestion), /tools:\["manage_scene"\]/);

		const timedOut = await call("unity_run_command", { code: "return 1;" });
		assert.equal(timedOut.resultKnown, false);
		assert.match(String(timedOut.hint), /jobId:"c-1"/);

		const listing = await call("unity_list_tools", { bogus: true });
		assert.equal(listing.code, "INVALID_ARGS");
		assert.equal(listing.retryable, false);
		assert.equal(listing.resultKnown, true);

		const notFound = await call("unity_job", { action: "status", jobId: "gone-1" });
		assert.equal(notFound.code, "JOB_NOT_FOUND");
		assert.equal(notFound.success, false);
		assert.match(String(notFound.hint), /one hour/);

		// A local tool's success:false (no player runs here) gets the defaulted fields.
		const player = await call("unity_player_command", { command: "player_info" });
		assert.equal(player.success, false);
		assert.equal(typeof player.code, "string");
		assert.equal(typeof player.retryable, "boolean");
		assert.equal(player.resultKnown, true);
		assert.equal(typeof player.hint, "string");
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
	}
});

// ─── Result text: one line, or indented under UNITY_MCP_PRETTY_RESULTS ──

/** Runs `fn` with UNITY_MCP_PRETTY_RESULTS set to `value` (undefined: unset), then restores it. */
async function withPrettyResults<T>(value: string | undefined, fn: () => T | Promise<T>): Promise<T> {
	const before = process.env.UNITY_MCP_PRETTY_RESULTS;
	if (value === undefined) delete process.env.UNITY_MCP_PRETTY_RESULTS;
	else process.env.UNITY_MCP_PRETTY_RESULTS = value;
	try {
		return await fn();
	} finally {
		if (before === undefined) delete process.env.UNITY_MCP_PRETTY_RESULTS;
		else process.env.UNITY_MCP_PRETTY_RESULTS = before;
	}
}

test("UNITY_MCP_PRETTY_RESULTS: 1 or true turns indentation on, anything else leaves results on one line", () => {
	for (const on of ["1", "true", "TRUE", " true "]) assert.equal(prettyResults({ UNITY_MCP_PRETTY_RESULTS: on }), true, on);
	for (const off of [undefined, "", "0", "false", "yes", "on", "2", "pretty"]) assert.equal(prettyResults({ UNITY_MCP_PRETTY_RESULTS: off }), false, String(off));
});

test("a success result and an error result are compact JSON by default and indented under UNITY_MCP_PRETTY_RESULTS", async () => {
	const success = { scene: "Assets/Scenes/Main.unity", roots: [{ name: "Player", components: ["Transform", "Rigidbody"] }], isDirty: false };
	const failure = { error: "Invalid arguments for manage_scene.", code: "INVALID_ARGS", retryable: false, argProblems: [{ kind: "unknown", name: "scenePath" }] };
	const thrown = new BridgeDisconnectedError("dropped mid-request", false);
	const textOf = (r: { content: Array<{ type: string; text?: string }> }) => r.content[0]?.text ?? "";
	const render = () => ({
		success: textOf(unityResultToContent(success, { transmitted: true })),
		resultError: textOf(unityResultToContent(failure, { transmitted: true })),
		localError: textOf(resultErrorContent({ success: false, error: "No player answered." })),
		thrownError: textOf(formatUnityError(thrown, { routedTo: { port: 52719 } })),
		localThrown: textOf(formatLocalToolError(new Error("jobId is required"))),
	});

	const compact = await withPrettyResults(undefined, render);
	assert.equal(compact.success, JSON.stringify(success));
	for (const [name, text] of Object.entries(compact)) {
		assert.doesNotMatch(text, /\n/, `${name}: one line`);
		assert.equal(text, JSON.stringify(JSON.parse(text)), `${name}: no indentation or padding`);
	}
	assert.equal(JSON.parse(compact.resultError).code, "INVALID_ARGS");
	assert.equal(JSON.parse(compact.thrownError).code, "CONNECTION_LOST");

	for (const value of ["1", "true"]) {
		const pretty = await withPrettyResults(value, render);
		assert.equal(pretty.success, JSON.stringify(success, null, 2));
		for (const [name, text] of Object.entries(pretty)) {
			assert.equal(text, JSON.stringify(JSON.parse(text), null, 2), `${name}: two-space indentation`);
			assert.deepEqual(JSON.parse(text), JSON.parse(compact[name as keyof typeof compact]), `${name}: same content either way`);
		}
		assert.ok(pretty.thrownError.length > compact.thrownError.length);
	}
	const off = await withPrettyResults("0", render);
	assert.deepEqual(off, compact);

	// A string result is passed through untouched in both states.
	for (const value of [undefined, "1"]) {
		assert.equal(await withPrettyResults(value, () => textOf(unityResultToContent("plain text"))), "plain text");
	}
	assert.equal(await withPrettyResults("1", () => resultJson({ a: [1] })), '{\n  "a": [\n    1\n  ]\n}');
	assert.equal(await withPrettyResults(undefined, () => resultJson({ a: [1] })), '{"a":[1]}');

	// A tool that returns nothing still yields JSON text: undefined has no JSON form.
	for (const value of [undefined, "1"]) {
		assert.equal(await withPrettyResults(value, () => resultJson(undefined)), "null");
		assert.equal(await withPrettyResults(value, () => textOf(unityResultToContent(undefined))), "null");
	}
});

test("a capture's context text is one line behind its prefix by default and indented under UNITY_MCP_PRETTY_RESULTS", async () => {
	const shot = { image: "aGVsbG8=", format: "png", encoding: "base64", width: 640, height: 360 };
	const pipelineShot = { success: true, result: { base64: "x".repeat(80), width: 2, height: 2 } };
	const render = () => [shot, pipelineShot].map((result) => {
		const content = unityResultToContent(result).content;
		assert.equal(content[0].type, "image");
		return content[1].type === "text" ? content[1].text : "";
	});
	const [shotContext, pipelineContext] = [{ format: "png", encoding: "base64", width: 640, height: 360 }, { success: true, result: { width: 2, height: 2 } }];

	assert.deepEqual(await withPrettyResults(undefined, render), [
		`Screenshot captured: ${JSON.stringify(shotContext)}`,
		`Capture: ${JSON.stringify(pipelineContext)}`,
	]);
	assert.deepEqual(await withPrettyResults("1", render), [
		`Screenshot captured: ${JSON.stringify(shotContext, null, 2)}`,
		`Capture: ${JSON.stringify(pipelineContext, null, 2)}`,
	]);
});

test("through the MCP server: local results, listings and error envelopes follow UNITY_MCP_PRETTY_RESULTS", async () => {
	const projectPath = path.join(os.tmpdir(), `unity-envelope-${crypto.randomUUID()}`);
	const bridge = new UnityBridge({ projectPath, heartbeatInterval: 60_000, reconnectGrace: 200, jobReconnectGrace: 200 });
	bridge.callTool = async (tool) => tool === "manage_scene"
		? { scene: "Assets/Scenes/Main.unity", roots: [{ name: "Player" }] }
		: { error: `Unknown tool: ${tool}`, code: "UNKNOWN_TOOL", retryable: false };
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(["unity_manage_build"]), log: () => {}, explicitProjectPath: () => projectPath });
	const session = core.createSession({ id: "pretty-results", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "pretty-results", version: "1" });
	const calls: Array<[string, Record<string, unknown>, boolean]> = [
		["unity_manage_scene", { action: "get_hierarchy" }, false],
		["unity_manage_tools", { action: "status" }, false],
		["unity_list_tools", { compact: true, includePipeline: false }, false],
		["unity_call", { tool: "list_tools", params: { tools: ["doctor"], includePipeline: false } }, false],
		["unity_no_such_tool", {}, true],
		["unity_manage_build", {}, true],
		["unity_job", { action: "status" }, true],
		["unity_list_tools", { bogus: true }, true],
	];
	const run = async () => {
		const texts: string[] = [];
		for (const [name, args, isError] of calls) {
			const result = await client.callTool({ name, arguments: args }) as { content: Array<{ text: string }>; isError?: boolean };
			assert.equal(result.isError === true, isError, name);
			texts.push(result.content[0].text);
		}
		return texts;
	};
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const compact = await withPrettyResults(undefined, run);
		const pretty = await withPrettyResults("true", run);
		calls.forEach(([name], i) => {
			assert.doesNotMatch(compact[i], /\n/, `${name}: one line by default`);
			assert.equal(compact[i], JSON.stringify(JSON.parse(compact[i])), `${name}: compact`);
			assert.equal(pretty[i], JSON.stringify(JSON.parse(pretty[i]), null, 2), `${name}: indented when asked`);
			assert.ok(pretty[i].length > compact[i].length, name);
		});
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
	}
});
