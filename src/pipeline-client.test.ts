import "./test-temp.js";
import assert from "node:assert/strict";
import * as path from "node:path";
import test from "node:test";
import {
	classifyPipelineResponse,
	parsePipelineDescriptor,
	PipelineClient,
	PipelineError,
	pipelineDescriptorPath,
	readPipelineDescriptor,
	type PipelineDescriptor,
} from "./pipeline-client.js";

const DESCRIPTOR: PipelineDescriptor = {
	pid: 4242,
	port: 7801,
	projectPath: "D:/Projects/Game",
	projectName: "Game",
	unityVersion: "6000.0.23f1",
	mode: "editor",
	startedAt: "2026-09-13T10:00:00Z",
	lastHeartbeat: "2026-09-13T10:05:00Z",
	evalToken: "dG9rZW4=",
	capabilities: ["exec.argv"],
};

const HEARTBEAT_MS = Date.parse(DESCRIPTOR.lastHeartbeat!);

function descriptorJson(overrides: Record<string, unknown> = {}): string {
	return JSON.stringify({ ...DESCRIPTOR, ...overrides });
}

// ---------------------------------------------------------------------------
// descriptor

test("pipelineDescriptorPath points into Library/Pipeline", () => {
	assert.equal(
		pipelineDescriptorPath("D:/Projects/Game"),
		path.join("D:/Projects/Game", "Library", "Pipeline", ".unity-pipeline-port"),
	);
});

test("parsePipelineDescriptor keeps every known field and drops junk", () => {
	const parsed = parsePipelineDescriptor(descriptorJson({ extra: 1, capabilities: ["exec.argv", 7, "exec.commandLine"] }));
	assert.ok(parsed);
	assert.deepEqual(parsed, { ...DESCRIPTOR, capabilities: ["exec.argv", "exec.commandLine"] });
});

test("parsePipelineDescriptor rejects payloads missing the fields we need", () => {
	assert.equal(parsePipelineDescriptor("not json"), null);
	assert.equal(parsePipelineDescriptor("[]"), null);
	assert.equal(parsePipelineDescriptor(descriptorJson({ evalToken: undefined })), null);
	assert.equal(parsePipelineDescriptor(descriptorJson({ port: "abc" })), null);
	assert.equal(parsePipelineDescriptor(descriptorJson({ pid: 0 })), null);
	assert.equal(parsePipelineDescriptor(descriptorJson({ projectPath: "" })), null);
});

test("parsePipelineDescriptor tolerates numeric strings for pid/port", () => {
	const parsed = parsePipelineDescriptor(descriptorJson({ pid: "4242", port: "7801" }));
	assert.equal(parsed?.pid, 4242);
	assert.equal(parsed?.port, 7801);
});

test("readPipelineDescriptor: ok when the pid is alive and the heartbeat is fresh", () => {
	const state = readPipelineDescriptor("D:/Projects/Game", {
		readFile: () => descriptorJson(),
		pidAlive: () => true,
		now: () => HEARTBEAT_MS + 30_000,
	});
	assert.equal(state.kind, "ok");
	if (state.kind === "ok") assert.equal(state.descriptor.port, 7801);
});

test("readPipelineDescriptor: absent when the file does not exist", () => {
	const state = readPipelineDescriptor("D:/Projects/Game", {
		readFile: () => {
			throw Object.assign(new Error("ENOENT: no such file"), { code: "ENOENT" });
		},
	});
	assert.deepEqual(state, { kind: "absent" });
});

test("readPipelineDescriptor: unreadable when the read fails for another reason", () => {
	const state = readPipelineDescriptor("D:/Projects/Game", {
		readFile: () => {
			throw Object.assign(new Error("EACCES: permission denied"), { code: "EACCES" });
		},
	});
	assert.equal(state.kind, "unreadable");
	if (state.kind === "unreadable") assert.match(state.error, /EACCES/);
});

test("readPipelineDescriptor: malformed when the JSON is unusable", () => {
	assert.deepEqual(readPipelineDescriptor("p", { readFile: () => "{" }), { kind: "malformed" });
	assert.deepEqual(readPipelineDescriptor("p", { readFile: () => descriptorJson({ evalToken: null }) }), { kind: "malformed" });
});

test("readPipelineDescriptor: stale when the pid is dead", () => {
	const state = readPipelineDescriptor("p", {
		readFile: () => descriptorJson(),
		pidAlive: () => false,
		now: () => HEARTBEAT_MS,
	});
	assert.equal(state.kind, "stale");
	if (state.kind === "stale") {
		assert.equal(state.reason, "pid_dead");
		assert.equal(state.descriptor.pid, 4242);
	}
});

test("readPipelineDescriptor: stale when the heartbeat is older than 120 s", () => {
	const state = readPipelineDescriptor("p", {
		readFile: () => descriptorJson(),
		pidAlive: () => true,
		now: () => HEARTBEAT_MS + 120_001,
	});
	assert.equal(state.kind, "stale");
	if (state.kind === "stale") assert.equal(state.reason, "heartbeat_old");

	const fresh = readPipelineDescriptor("p", {
		readFile: () => descriptorJson(),
		pidAlive: () => true,
		now: () => HEARTBEAT_MS + 120_000,
	});
	assert.equal(fresh.kind, "ok");
});

test("readPipelineDescriptor: without a heartbeat only the pid decides", () => {
	const alive = readPipelineDescriptor("p", {
		readFile: () => descriptorJson({ lastHeartbeat: undefined }),
		pidAlive: () => true,
		now: () => HEARTBEAT_MS + 10_000_000,
	});
	assert.equal(alive.kind, "ok");
	const dead = readPipelineDescriptor("p", {
		readFile: () => descriptorJson({ lastHeartbeat: undefined }),
		pidAlive: () => false,
	});
	assert.equal(dead.kind, "stale");
});

// ---------------------------------------------------------------------------
// classifyPipelineResponse

test("classifyPipelineResponse: 200 passes the body through", () => {
	const outcome = classifyPipelineResponse(200, { success: true, result: { ok: 1 } });
	assert.deepEqual(outcome, { ok: true, body: { success: true, result: { ok: 1 } } });
});

test("classifyPipelineResponse: 200 with success:false is still a command failure", () => {
	const outcome = classifyPipelineResponse(200, { success: false, error: "boom" });
	assert.equal(outcome.ok, false);
	if (!outcome.ok) assert.equal(outcome.error.code, "PIPELINE_COMMAND_FAILED");
});

test("classifyPipelineResponse: 400 with INVALID_COMMAND_ARGS is PIPELINE_ARGS", () => {
	const body = {
		success: false,
		error: "bad args",
		errorCode: "INVALID_COMMAND_ARGS",
		argProblems: [{ name: "path", problem: "required" }],
		commandSchema: { path: "string" },
	};
	const outcome = classifyPipelineResponse(400, body);
	assert.equal(outcome.ok, false);
	if (!outcome.ok) {
		assert.equal(outcome.error.code, "PIPELINE_ARGS");
		assert.equal(outcome.error.message, "bad args");
		assert.equal(outcome.error.retryable, false);
		assert.deepEqual(outcome.error.details, body);
	}
});

test("classifyPipelineResponse: 400 without an errorCode is PIPELINE_COMMAND_FAILED", () => {
	const outcome = classifyPipelineResponse(400, { success: false, error: "bake failed", errorDetails: "stack" });
	assert.equal(outcome.ok, false);
	if (!outcome.ok) {
		assert.equal(outcome.error.code, "PIPELINE_COMMAND_FAILED");
		assert.equal(outcome.error.message, "bake failed");
		assert.equal(outcome.error.retryable, false);
	}
});

test("classifyPipelineResponse: 401 is PIPELINE_AUTH", () => {
	const outcome = classifyPipelineResponse(401, "Unauthorized");
	assert.equal(outcome.ok, false);
	if (!outcome.ok) {
		assert.equal(outcome.error.code, "PIPELINE_AUTH");
		assert.equal(outcome.error.retryable, false);
	}
});

test("classifyPipelineResponse: 429 is PIPELINE_TOO_MANY_JOBS and retryable", () => {
	const outcome = classifyPipelineResponse(429, { error: "Too many jobs" });
	assert.equal(outcome.ok, false);
	if (!outcome.ok) {
		assert.equal(outcome.error.code, "PIPELINE_TOO_MANY_JOBS");
		assert.equal(outcome.error.retryable, true);
	}
});

test("classifyPipelineResponse: 503 busy carries busyReason and stays retryable", () => {
	const body = { success: false, error: "Server Busy", status: "busy", busyReason: "blocked_by_dialog", retryable: true, dialogs: [{ title: "Save?" }] };
	const outcome = classifyPipelineResponse(503, body);
	assert.equal(outcome.ok, false);
	if (!outcome.ok) {
		assert.equal(outcome.error.code, "PIPELINE_BUSY");
		assert.equal(outcome.error.busyReason, "blocked_by_dialog");
		assert.equal(outcome.error.retryable, true);
		assert.match(outcome.error.message, /modal dialog/);
		assert.deepEqual(outcome.error.details, body);
	}
	const settling = classifyPipelineResponse(503, { busyReason: "settling" });
	if (!settling.ok) assert.match(settling.error.message, /settling/);
});

test("classifyPipelineResponse: unknown statuses are PIPELINE_BAD_RESPONSE", () => {
	const outcome = classifyPipelineResponse(500, "Internal Server Error");
	assert.equal(outcome.ok, false);
	if (!outcome.ok) {
		assert.equal(outcome.error.code, "PIPELINE_BAD_RESPONSE");
		assert.equal(outcome.error.retryable, true);
		assert.match(outcome.error.message, /HTTP 500/);
	}
	const notFound = classifyPipelineResponse(404, undefined);
	if (!notFound.ok) assert.equal(notFound.error.retryable, false);
});

// ---------------------------------------------------------------------------
// PipelineClient

interface Captured {
	url: string;
	init: RequestInit;
}

function jsonResponse(status: number, body: unknown): Response {
	return new Response(body === undefined ? "" : JSON.stringify(body), {
		status,
		headers: { "Content-Type": "application/json" },
	});
}

function stubFetch(
	respond: (url: string, init: RequestInit) => Response | Promise<Response>,
): { calls: Captured[]; fetchImpl: typeof fetch } {
	const calls: Captured[] = [];
	const fetchImpl = (async (input: string | URL | Request, init?: RequestInit) => {
		const url = typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
		calls.push({ url, init: init ?? {} });
		return respond(url, init ?? {});
	}) as typeof fetch;
	return { calls, fetchImpl };
}

test("PipelineClient exposes port and unityVersion from the descriptor", () => {
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl: stubFetch(() => jsonResponse(200, {})).fetchImpl });
	assert.equal(client.port, 7801);
	assert.equal(client.unityVersion, "6000.0.23f1");
	assert.equal(client.baseUrl, "http://127.0.0.1:7801");
});

test("exec posts the lean body, bearer header and dials 127.0.0.1", async () => {
	const { calls, fetchImpl } = stubFetch(() => jsonResponse(200, { success: true, result: { done: true } }));
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });

	const result = await client.exec({ command: "lighting.bake", parameters: { scene: "Main" } });
	assert.deepEqual(result, { success: true, result: { done: true } });

	assert.equal(calls.length, 1);
	assert.equal(calls[0].url, "http://127.0.0.1:7801/api/exec");
	assert.equal(calls[0].init.method, "POST");
	const headers = calls[0].init.headers as Record<string, string>;
	assert.equal(headers.Authorization, "Bearer dG9rZW4=");
	assert.equal(headers["Content-Type"], "application/json");
	assert.deepEqual(JSON.parse(String(calls[0].init.body)), { command: "lighting.bake", parameters: { scene: "Main" } });
	assert.ok(calls[0].init.signal instanceof AbortSignal);
});

test("exec includes job/verbose only when true", async () => {
	const { calls, fetchImpl } = stubFetch(() => jsonResponse(200, { success: true, result: { jobId: "j1", state: "queued" } }));
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });

	await client.exec({ command: "a", job: false, verbose: false });
	assert.deepEqual(JSON.parse(String(calls[0].init.body)), { command: "a" });

	await client.exec({ command: "b", job: true, verbose: true, parameters: {} });
	assert.deepEqual(JSON.parse(String(calls[1].init.body)), { command: "b", parameters: {}, job: true, verbose: true });
});

test("exec maps HTTP errors through classifyPipelineResponse", async () => {
	const { fetchImpl } = stubFetch(() => jsonResponse(503, { success: false, error: "Server Busy", busyReason: "settling", retryable: true }));
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });
	await assert.rejects(client.exec({ command: "x" }), (error: unknown) => {
		assert.ok(error instanceof PipelineError);
		assert.equal(error.code, "PIPELINE_BUSY");
		assert.equal(error.busyReason, "settling");
		return true;
	});
});

test("network failures become PIPELINE_UNREACHABLE (retryable)", async () => {
	const { fetchImpl } = stubFetch(() => {
		throw new TypeError("fetch failed: ECONNREFUSED");
	});
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });
	await assert.rejects(client.status(), (error: unknown) => {
		assert.ok(error instanceof PipelineError);
		assert.equal(error.code, "PIPELINE_UNREACHABLE");
		assert.equal(error.retryable, true);
		assert.match(error.message, /ECONNREFUSED/);
		return true;
	});
});

test("exec aborts through the AbortController when the timeout elapses", async () => {
	let observedSignal: AbortSignal | undefined;
	const { fetchImpl } = stubFetch((_url, init) => {
		observedSignal = init.signal ?? undefined;
		return new Promise<Response>((_resolve, reject) => {
			init.signal?.addEventListener("abort", () => {
				reject(Object.assign(new Error("This operation was aborted"), { name: "AbortError" }));
			});
		});
	});
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });
	await assert.rejects(client.exec({ command: "slow", timeoutMs: 20 }), (error: unknown) => {
		assert.ok(error instanceof PipelineError);
		assert.equal(error.code, "PIPELINE_UNREACHABLE");
		assert.match(error.message, /did not answer within 20 ms/);
		return true;
	});
	assert.equal(observedSignal?.aborted, true);
});

test("non-JSON success bodies are PIPELINE_BAD_RESPONSE; non-JSON error bodies keep the text", async () => {
	const okHtml = stubFetch(() => new Response("<html>oops</html>", { status: 200 }));
	await assert.rejects(new PipelineClient(DESCRIPTOR, { fetchImpl: okHtml.fetchImpl }).status(), (error: unknown) => {
		assert.ok(error instanceof PipelineError);
		assert.equal(error.code, "PIPELINE_BAD_RESPONSE");
		return true;
	});

	const unauthorized = stubFetch(() => new Response("Unauthorized", { status: 401 }));
	await assert.rejects(new PipelineClient(DESCRIPTOR, { fetchImpl: unauthorized.fetchImpl }).status(), (error: unknown) => {
		assert.ok(error instanceof PipelineError);
		assert.equal(error.code, "PIPELINE_AUTH");
		assert.equal(error.message, "Unauthorized");
		return true;
	});
});

test("listCommands builds the query string from the provided fields only", async () => {
	const { calls, fetchImpl } = stubFetch(() => jsonResponse(200, { commands: [], count: 0, total: 0 }));
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });

	await client.listCommands();
	assert.equal(calls[0].url, "http://127.0.0.1:7801/api/commands");
	assert.equal(calls[0].init.method, "GET");
	assert.equal(calls[0].init.body, undefined);

	await client.listCommands({ detail: "full", query: "bake light", tag: "lighting", group_by: "flat", offset: 10, limit: 25, sort: "name", order: "asc" });
	const url = new URL(calls[1].url);
	assert.equal(url.pathname, "/api/commands");
	assert.equal(url.searchParams.get("detail"), "full");
	assert.equal(url.searchParams.get("query"), "bake light");
	assert.equal(url.searchParams.get("tag"), "lighting");
	assert.equal(url.searchParams.get("group_by"), "flat");
	assert.equal(url.searchParams.get("offset"), "10");
	assert.equal(url.searchParams.get("limit"), "25");
	assert.equal(url.searchParams.get("sort"), "name");
	assert.equal(url.searchParams.get("order"), "asc");

	await client.listCommands({ query: "", tag: undefined, limit: 0 });
	const url3 = new URL(calls[2].url);
	assert.equal(url3.searchParams.has("query"), false);
	assert.equal(url3.searchParams.has("tag"), false);
	assert.equal(url3.searchParams.get("limit"), "0");
});

test("job, cancelJob, progress, dialog and status hit their endpoints", async () => {
	const { calls, fetchImpl } = stubFetch(() => jsonResponse(200, { fine: true }));
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });

	await client.status();
	await client.job("job 1/a");
	await client.cancelJob("j2");
	await client.progress();
	await client.dialog();

	assert.deepEqual(calls.map((c) => [c.init.method, c.url]), [
		["GET", "http://127.0.0.1:7801/api/status"],
		["GET", "http://127.0.0.1:7801/api/job?id=job%201%2Fa"],
		["POST", "http://127.0.0.1:7801/api/job/cancel"],
		["GET", "http://127.0.0.1:7801/api/progress"],
		["GET", "http://127.0.0.1:7801/api/dialog"],
	]);
	assert.deepEqual(JSON.parse(String(calls[2].init.body)), { id: "j2" });
	for (const call of calls) {
		assert.equal((call.init.headers as Record<string, string>).Authorization, "Bearer dG9rZW4=");
	}
});

test("empty response bodies resolve to undefined", async () => {
	const { fetchImpl } = stubFetch(() => new Response("", { status: 200 }));
	const client = new PipelineClient(DESCRIPTOR, { fetchImpl });
	assert.equal(await client.cancelJob("j"), undefined);
});
