import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	PipelineClient,
	PipelineError,
	type DescriptorState,
	type PipelineDescriptor,
} from "./pipeline-client.js";
import {
	callPipelineCommand,
	createPipelineToolDefinition,
	listPipelineCatalog,
	pipelineDoctorCheck,
	PIPELINE_INSTALL_HINT,
	resetPipelineCatalogCache,
	supportsPipelinePackage,
	type PipelineToolDeps,
} from "./pipeline-tool.js";
import { queryCatalog } from "./tool-catalog.js";

const PROJECT = "D:/Projects/Game";

const DESCRIPTOR: PipelineDescriptor = {
	pid: 4242,
	port: 7801,
	projectPath: PROJECT,
	projectName: "Game",
	unityVersion: "6000.0.23f1",
	mode: "editor",
	startedAt: "2026-09-13T10:00:00Z",
	lastHeartbeat: "2026-09-13T10:05:00Z",
	evalToken: "secret-token",
	capabilities: ["exec.argv"],
};

/** A PipelineClient whose HTTP methods are scripted per call. */
class FakeClient extends PipelineClient {
	calls: Array<{ method: string; args: unknown[] }> = [];
	/** The token this client was built with (PipelineClient keeps its own private). */
	readonly tokenForTest: string;
	responses: Partial<Record<"status" | "listCommands" | "exec" | "job" | "cancelJob" | "progress" | "dialog", (...args: unknown[]) => unknown>> = {};

	constructor(descriptor: PipelineDescriptor) {
		super(descriptor, {
			fetchImpl: (() => {
				throw new Error("FakeClient must not touch the network");
			}) as unknown as typeof fetch,
		});
		this.tokenForTest = descriptor.evalToken;
	}

	private invoke(method: keyof FakeClient["responses"], args: unknown[]): Promise<unknown> {
		this.calls.push({ method, args });
		const responder = this.responses[method];
		if (!responder) return Promise.resolve({ fake: method });
		try {
			return Promise.resolve(responder(...args));
		} catch (error) {
			return Promise.reject(error);
		}
	}

	override status(): Promise<unknown> { return this.invoke("status", []); }
	override listCommands(q?: unknown): Promise<unknown> { return this.invoke("listCommands", [q]); }
	override exec(req: unknown): Promise<unknown> { return this.invoke("exec", [req]); }
	override job(id: string): Promise<unknown> { return this.invoke("job", [id]); }
	override cancelJob(id: string): Promise<unknown> { return this.invoke("cancelJob", [id]); }
	override progress(): Promise<unknown> { return this.invoke("progress", []); }
	override dialog(): Promise<unknown> { return this.invoke("dialog", []); }
}

interface Harness {
	deps: PipelineToolDeps;
	clients: FakeClient[];
	/** Swap what the next descriptor reads return. */
	setState: (state: DescriptorState) => void;
	descriptorReads: number;
}

function harness(initial: DescriptorState = { kind: "ok", descriptor: DESCRIPTOR }, script?: (client: FakeClient) => void): Harness {
	let state = initial;
	const clients: FakeClient[] = [];
	const h: Harness = {
		clients,
		descriptorReads: 0,
		setState: (next) => { state = next; },
		deps: {
			resolveProjectPath: () => PROJECT,
			readDescriptor: () => {
				h.descriptorReads++;
				return state;
			},
			createClient: (d) => {
				const client = new FakeClient(d);
				script?.(client);
				clients.push(client);
				return client;
			},
			now: () => 1_000_000,
		},
	};
	return h;
}

function assertNoToken(value: unknown): void {
	assert.doesNotMatch(JSON.stringify(value), /secret-token|evalToken/);
}

// ---------------------------------------------------------------------------
// tool definition + handler

test("tool definition describes the pipeline package and its actions", () => {
	const { tool } = createPipelineToolDefinition(harness().deps);
	assert.equal(tool.name, "unity_pipeline");
	assert.match(tool.description ?? "", /com\.unity\.pipeline/);
	assert.match(tool.description ?? "", /unity_call \{tool:"pipeline:<command>"\}/);
	assert.match(tool.description ?? "", /\{available:false/);
	const props = tool.inputSchema.properties as Record<string, { enum?: string[] }>;
	assert.deepEqual(props.action.enum, ["status", "list", "call", "job", "cancel_job", "progress"]);
	for (const key of ["command", "params", "detach", "jobId", "query", "tag", "detail", "offset", "limit", "timeoutMs"]) {
		assert.ok(key in props, `missing param ${key}`);
	}
});

test("status (default action) returns the descriptor summary without the token plus the status body", async () => {
	const h = harness(undefined, (client) => {
		client.responses.status = () => ({ status: "ready", capabilities: ["exec.argv"] });
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({}) as Record<string, unknown>;
	assert.equal(result.available, true);
	assert.deepEqual(result.descriptor, {
		pid: 4242,
		port: 7801,
		projectPath: PROJECT,
		projectName: "Game",
		unityVersion: "6000.0.23f1",
		mode: "editor",
		startedAt: "2026-09-13T10:00:00Z",
		lastHeartbeat: "2026-09-13T10:05:00Z",
		capabilities: ["exec.argv"],
	});
	assert.deepEqual(result.status, { status: "ready", capabilities: ["exec.argv"] });
	assertNoToken(result);
});

test("status returns {available:false} with reason/fix when the descriptor is absent", async () => {
	const h = harness({ kind: "absent" });
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({ action: "status" }) as Record<string, unknown>;
	assert.equal(result.available, false);
	assert.match(String(result.reason), /not installed or the editor is not running/);
	assert.match(String(result.fix), /pipeline","install"/);
	assert.equal(h.clients.length, 0);
});

test("status surfaces stale / malformed / unreadable descriptors as unavailable", async () => {
	for (const [state, pattern] of [
		[{ kind: "stale", reason: "pid_dead", descriptor: DESCRIPTOR }, /pid 4242, which is no longer running/],
		[{ kind: "stale", reason: "heartbeat_old", descriptor: DESCRIPTOR }, /not been heartbeated/],
		[{ kind: "malformed" }, /could not be parsed/],
		[{ kind: "unreadable", error: "EACCES" }, /EACCES/],
	] as Array<[DescriptorState, RegExp]>) {
		const { handler } = createPipelineToolDefinition(harness(state).deps);
		const result = await handler({}) as Record<string, unknown>;
		assert.equal(result.available, false);
		assert.match(String(result.reason), pattern);
		assert.equal(typeof result.fix, "string");
		assertNoToken(result);
	}
});

test("status without a project explains what to configure", async () => {
	const { handler } = createPipelineToolDefinition({ resolveProjectPath: () => undefined });
	const result = await handler({}) as Record<string, unknown>;
	assert.equal(result.available, false);
	assert.match(String(result.fix), /UNITY_PROJECT_PATH/);
});

test("status re-reads the descriptor once on 401 and retries with the new token", async () => {
	const rotated: PipelineDescriptor = { ...DESCRIPTOR, evalToken: "fresh-token" };
	const h = harness(undefined, (client) => {
		client.responses.status = () => {
			if (client.tokenForTest === "secret-token") {
				throw new PipelineError("PIPELINE_AUTH", "Unauthorized");
			}
			return { status: "ready" };
		};
	});
	// The first read hands out the old descriptor; the retry sees the rotated one.
	h.deps.readDescriptor = () => {
		h.descriptorReads++;
		return { kind: "ok", descriptor: h.descriptorReads === 1 ? DESCRIPTOR : rotated };
	};
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({}) as Record<string, unknown>;
	assert.equal(result.available, true);
	assert.deepEqual(result.status, { status: "ready" });
	assert.equal(h.descriptorReads, 2);
	assert.equal(h.clients.length, 2);
	assertNoToken(result);
});

test("status reports the auth failure when the re-read yields the same token", async () => {
	const h = harness(undefined, (client) => {
		client.responses.status = () => {
			throw new PipelineError("PIPELINE_AUTH", "Unauthorized");
		};
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({}) as Record<string, unknown>;
	assert.equal(result.available, false);
	assert.equal(result.code, "PIPELINE_AUTH");
	assert.equal(result.retryable, false);
	assert.equal(h.descriptorReads, 2);
	assert.equal(h.clients.length, 1);
	assertNoToken(result);
});

test("status reports unreachable servers without throwing", async () => {
	const h = harness(undefined, (client) => {
		client.responses.status = () => {
			throw new PipelineError("PIPELINE_UNREACHABLE", "ECONNREFUSED", { retryable: true });
		};
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({}) as Record<string, unknown>;
	assert.equal(result.available, false);
	assert.equal(result.code, "PIPELINE_UNREACHABLE");
	assert.equal(result.retryable, true);
	assert.ok(result.descriptor);
	assertNoToken(result);
});

test("list forwards the query to listCommands with detail defaulting to compact", async () => {
	const h = harness(undefined, (client) => {
		client.responses.listCommands = () => ({ commands: [{ name: "lighting.bake" }], count: 1, total: 1, offset: 0, limit: 50 });
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({ action: "list", query: "bake", tag: "lighting", offset: 5, limit: 50 }) as Record<string, unknown>;
	assert.deepEqual(h.clients[0].calls[0], {
		method: "listCommands",
		args: [{ detail: "compact", query: "bake", tag: "lighting", offset: 5, limit: 50 }],
	});
	assert.deepEqual(result.commands, [{ name: "lighting.bake" }]);
	assert.deepEqual(result.pipeline, { port: 7801, project: PROJECT, unityVersion: "6000.0.23f1" });

	await handler({ action: "list", detail: "full" });
	assert.equal((h.clients[1].calls[0].args[0] as { detail: string }).detail, "full");
	await assert.rejects(handler({ action: "list", detail: "verbose" }), /"detail" must be/);
});

test("call runs the command and attaches the pipeline meta", async () => {
	const h = harness(undefined, (client) => {
		client.responses.exec = () => ({ success: true, result: { baked: true } });
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({ action: "call", command: "lighting.bake", params: { scene: "Main" }, timeoutMs: 5000 });
	assert.deepEqual(h.clients[0].calls[0], {
		method: "exec",
		args: [{ command: "lighting.bake", parameters: { scene: "Main" }, job: false, timeoutMs: 5000 }],
	});
	assert.deepEqual(result, { success: true, result: { baked: true }, pipeline: { port: 7801, project: PROJECT, unityVersion: "6000.0.23f1" } });
});

test("call with detach queues a job", async () => {
	const h = harness(undefined, (client) => {
		client.responses.exec = () => ({ success: true, result: { jobId: "j1", state: "queued" } });
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({ action: "call", command: "audit.project", detach: true }) as Record<string, unknown>;
	const req = h.clients[0].calls[0].args[0] as Record<string, unknown>;
	assert.equal(req.job, true);
	assert.deepEqual(req.parameters, {});
	assert.deepEqual(result.result, { jobId: "j1", state: "queued" });
});

test("call requires a command and validates params/detach types", async () => {
	const { handler } = createPipelineToolDefinition(harness().deps);
	await assert.rejects(handler({ action: "call" }), /"command" is required/);
	await assert.rejects(handler({ action: "call", command: "x", params: "nope" }), /"params" must be an object/);
	await assert.rejects(handler({ action: "call", command: "x", detach: "yes" }), /"detach" must be a boolean/);
	await assert.rejects(handler({ action: "explode" }), /Unknown action/);
});

test("call turns PipelineErrors into failure objects instead of throwing", async () => {
	const h = harness(undefined, (client) => {
		client.responses.exec = () => {
			throw new PipelineError("PIPELINE_BUSY", "busy", { retryable: true, busyReason: "settling", details: { dialogs: [] } });
		};
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	const result = await handler({ action: "call", command: "x" });
	assert.deepEqual(result, {
		error: "busy",
		code: "PIPELINE_BUSY",
		retryable: true,
		busyReason: "settling",
		details: { dialogs: [] },
		pipeline: { port: 7801, project: PROJECT, unityVersion: "6000.0.23f1" },
	});
});

test("call passes non-pipeline errors through", async () => {
	const h = harness(undefined, (client) => {
		client.responses.exec = () => {
			throw new TypeError("programming error");
		};
	});
	const { handler } = createPipelineToolDefinition(h.deps);
	await assert.rejects(handler({ action: "call", command: "x" }), TypeError);
});

test("job / cancel_job / progress reach the matching client methods", async () => {
	const h = harness(undefined, (client) => {
		client.responses.job = (id) => ({ jobId: id, state: "running", progress: { pct: 50 } });
		client.responses.cancelJob = (id) => ({ jobId: id, state: "canceled" });
		client.responses.progress = () => ({ active: false });
	});
	const { handler } = createPipelineToolDefinition(h.deps);

	const job = await handler({ action: "job", jobId: "j1" }) as Record<string, unknown>;
	assert.equal(job.state, "running");
	assert.deepEqual(job.pipeline, { port: 7801, project: PROJECT, unityVersion: "6000.0.23f1" });

	const canceled = await handler({ action: "cancel_job", jobId: "j1" }) as Record<string, unknown>;
	assert.equal(canceled.state, "canceled");

	const progress = await handler({ action: "progress" }) as Record<string, unknown>;
	assert.equal(progress.active, false);

	assert.deepEqual(h.clients.map((c) => c.calls[0].method), ["job", "cancelJob", "progress"]);
	await assert.rejects(handler({ action: "job" }), /"jobId" is required/);
	await assert.rejects(handler({ action: "cancel_job" }), /"jobId" is required/);
});

test("every action answers {available:false} when the descriptor is missing", async () => {
	const { handler } = createPipelineToolDefinition(harness({ kind: "absent" }).deps);
	for (const args of [
		{ action: "list" },
		{ action: "call", command: "x" },
		{ action: "job", jobId: "j" },
		{ action: "cancel_job", jobId: "j" },
		{ action: "progress" },
	]) {
		const result = await handler(args) as Record<string, unknown>;
		assert.equal(result.available, false, JSON.stringify(args));
	}
});

// ---------------------------------------------------------------------------
// callPipelineCommand (the unity_call pipeline: dispatch)

test("callPipelineCommand wraps non-object results and honors detach", async () => {
	const h = harness(undefined, (client) => {
		client.responses.exec = (req) => (req as { job?: boolean }).job ? { success: true, result: { jobId: "j9", state: "queued" } } : "plain";
	});
	assert.deepEqual(await callPipelineCommand(h.deps, "cmd", { a: 1 }), {
		result: "plain",
		pipeline: { port: 7801, project: PROJECT, unityVersion: "6000.0.23f1" },
	});
	assert.deepEqual(h.clients[0].calls[0].args[0], { command: "cmd", parameters: { a: 1 }, job: false, timeoutMs: undefined });

	const queued = await callPipelineCommand(h.deps, "cmd", {}, { detach: true, timeoutMs: 1 }) as Record<string, unknown>;
	assert.deepEqual(queued.result, { jobId: "j9", state: "queued" });
	assert.deepEqual(h.clients[1].calls[0].args[0], { command: "cmd", parameters: {}, job: true, timeoutMs: 1 });
});

test("callPipelineCommand returns {available:false} without a descriptor", async () => {
	const result = await callPipelineCommand(harness({ kind: "absent" }).deps, "cmd", {}) as Record<string, unknown>;
	assert.equal(result.available, false);
	assert.match(String(result.reason), /descriptor/);
});

test("callPipelineCommand leaves capture-style results verbatim", async () => {
	const h = harness(undefined, (client) => {
		client.responses.exec = () => ({ success: true, result: { base64: "iVBORw0KGgo=", width: 2, height: 2 } });
	});
	const result = await callPipelineCommand(h.deps, "ui.capture", {}) as Record<string, unknown>;
	assert.deepEqual(result.result, { base64: "iVBORw0KGgo=", width: 2, height: 2 });
});

// ---------------------------------------------------------------------------
// listPipelineCatalog

test("listPipelineCatalog returns the compact index and caches it per port", async () => {
	resetPipelineCatalogCache();
	let now = 1_000_000;
	const h = harness(undefined, (client) => {
		client.responses.listCommands = () => ({
			commands: [
				{ name: "lighting.bake", description: "Bake", tags: ["lighting", 3], package: "com.unity.pipeline", schema: { big: true } },
				{ name: "audit.project" },
			],
			count: 2,
			total: 2,
		});
	});
	h.deps.now = () => now;

	const first = await listPipelineCatalog(h.deps);
	assert.equal(first.available, true);
	assert.deepEqual(first.entries, [
		{ name: "lighting.bake", description: "Bake", tags: ["lighting"], package: "com.unity.pipeline" },
		{ name: "audit.project" },
	]);
	assert.equal(h.clients.length, 1);
	assert.deepEqual(h.clients[0].calls[0].args[0], { detail: "compact", group_by: "flat", offset: 0, limit: 500 });

	now += 59_000;
	const second = await listPipelineCatalog(h.deps);
	assert.equal(second, first, "served from cache");
	assert.equal(h.clients.length, 1, "no client is built for a cache hit");

	now += 2_000;
	const third = await listPipelineCatalog(h.deps);
	assert.notEqual(third, first, "refetched after the TTL");
	assert.deepEqual(third, first);
	assert.equal(h.clients[1].calls.length, 1);

	// A custom TTL applies immediately: age 0 still hits, one tick later misses.
	await listPipelineCatalog(h.deps, { ttlMs: 0 });
	assert.equal(h.clients.length, 2);
	now += 1;
	await listPipelineCatalog(h.deps, { ttlMs: 0 });
	assert.equal(h.clients.length, 3);
	resetPipelineCatalogCache();
});

test("malformed pipeline rows preserve valid names and leave missing names unresolved until a successful retry", async () => {
	resetPipelineCatalogCache();
	let malformed = true;
	const h = harness(undefined, (client) => {
		client.responses.listCommands = () => ({ commands: [{ name: "known" }, malformed ? {} : { name: "recovered" }], total: 2 });
	});
	const partial = await listPipelineCatalog(h.deps);
	assert.equal(partial.available, false);
	assert.deepEqual(partial.entries, [{ name: "known" }]);
	const catalog = queryCatalog(partial.entries.map(e => ({ name: `pipeline:${e.name}`, source: "pipeline" })),
		{ tools: ["pipeline:known", "pipeline:recovered"] }, { editor: true, pipeline: partial.available });
	assert.deepEqual(catalog.unresolved, ["pipeline:recovered"]);
	assert.equal(catalog.notFound, undefined);
	malformed = false;
	const recovered = await listPipelineCatalog(h.deps);
	assert.equal(recovered.available, true);
	assert.deepEqual(recovered.entries.map(e => e.name), ["known", "recovered"]);
	resetPipelineCatalogCache();
});

test("listPipelineCatalog pages through a large catalog", async () => {
	resetPipelineCatalogCache();
	const h = harness(undefined, (client) => {
		client.responses.listCommands = (q) => {
			const offset = (q as { offset: number }).offset;
			return offset === 0
				? { commands: Array.from({ length: 500 }, (_, i) => ({ name: `c${i}` })), count: 500, total: 501 }
				: { commands: [{ name: "c500" }], count: 1, total: 501 };
		};
	});
	const { entries, available } = await listPipelineCatalog(h.deps);
	assert.equal(available, true);
	assert.equal(entries.length, 501);
	assert.equal(entries[500].name, "c500");
	assert.equal(h.clients[0].calls.length, 2);
	resetPipelineCatalogCache();
});

test("an empty successful pipeline lookup confirms a missing command, a failed lookup leaves it unresolved", async () => {
	resetPipelineCatalogCache();
	const empty = harness(undefined, (client) => {
		client.responses.listCommands = () => ({ commands: [], total: 0 });
	});
	const query = { tools: ["pipeline:missing"] };
	const complete = await listPipelineCatalog(empty.deps);
	assert.deepEqual(queryCatalog([], query, { editor: false, pipeline: complete.available }).notFound, [{ name: "pipeline:missing" }]);
	const unavailable = await listPipelineCatalog(harness({ kind: "absent" }).deps);
	assert.deepEqual(queryCatalog([], query, { editor: true, pipeline: unavailable.available }).unresolved, ["pipeline:missing"]);
	resetPipelineCatalogCache();
});

test("listPipelineCatalog records unavailable descriptors and transport failures", async () => {
	resetPipelineCatalogCache();
	assert.equal((await listPipelineCatalog(harness({ kind: "absent" }).deps)).available, false);
	assert.equal((await listPipelineCatalog({ resolveProjectPath: () => undefined })).available, false);

	const failing = harness(undefined, (client) => {
		client.responses.listCommands = () => {
			throw new PipelineError("PIPELINE_UNREACHABLE", "down", { retryable: true });
		};
	});
	assert.equal((await listPipelineCatalog(failing.deps)).available, false);

	const throwingRead = harness();
	throwingRead.deps.readDescriptor = () => {
		throw new Error("disk on fire");
	};
	assert.equal((await listPipelineCatalog(throwingRead.deps)).available, false);

	const odd = harness(undefined, (client) => {
		client.responses.listCommands = () => ({ groups: {} });
	});
	assert.equal((await listPipelineCatalog(odd.deps)).available, false);
	resetPipelineCatalogCache();
});

// ---------------------------------------------------------------------------
// doctor check

test("supportsPipelinePackage gates on Unity 6000+", () => {
	assert.equal(supportsPipelinePackage("6000.0.23f1"), true);
	assert.equal(supportsPipelinePackage("6000.2.10f1"), true);
	assert.equal(supportsPipelinePackage("2022.3.10f1"), false);
	assert.equal(supportsPipelinePackage("2023.2.1f1"), false);
	assert.equal(supportsPipelinePackage(null), false);
	assert.equal(supportsPipelinePackage("garbage"), false);
});

test("doctor: ok when the descriptor is fresh and the server is ready", async () => {
	const h = harness(undefined, (client) => {
		client.responses.status = () => ({ status: "ready" });
	});
	const check = await pipelineDoctorCheck(h.deps);
	assert.equal(check.name, "pipeline-package");
	assert.equal(check.status, "ok");
	assert.match(check.detail, /ready on port 7801, Unity 6000\.0\.23f1/);
	assert.equal(check.fix, undefined);
});

test("doctor: warn when settling or blocked by a dialog", async () => {
	const settling = harness(undefined, (client) => {
		client.responses.status = () => ({ status: "settling" });
	});
	const settlingCheck = await pipelineDoctorCheck(settling.deps);
	assert.equal(settlingCheck.status, "warn");
	assert.match(settlingCheck.detail, /settling/);

	const blocked = harness(undefined, (client) => {
		client.responses.status = () => ({ status: "blocked_by_dialog", dialog: { title: "Save?" } });
	});
	const blockedCheck = await pipelineDoctorCheck(blocked.deps);
	assert.equal(blockedCheck.status, "warn");
	assert.match(blockedCheck.detail, /modal dialog/);
	assert.match(blockedCheck.detail, /Save\?/);
	assert.ok(blockedCheck.fix);
});

test("doctor: warn when the descriptor is fresh but the server does not answer", async () => {
	const down = harness(undefined, (client) => {
		client.responses.status = () => {
			throw new PipelineError("PIPELINE_UNREACHABLE", "ECONNREFUSED", { retryable: true });
		};
	});
	const downCheck = await pipelineDoctorCheck(down.deps);
	assert.equal(downCheck.status, "warn");
	assert.match(downCheck.detail, /ECONNREFUSED/);
	assert.match(String(downCheck.fix), /Safe Mode/);

	const auth = harness(undefined, (client) => {
		client.responses.status = () => {
			throw new PipelineError("PIPELINE_AUTH", "Unauthorized");
		};
	});
	const authCheck = await pipelineDoctorCheck(auth.deps);
	assert.equal(authCheck.status, "warn");
	assert.match(String(authCheck.fix), /token/);
});

test("doctor: warn for stale, malformed and unreadable descriptors", async () => {
	for (const state of [
		{ kind: "stale", reason: "pid_dead", descriptor: DESCRIPTOR },
		{ kind: "stale", reason: "heartbeat_old", descriptor: DESCRIPTOR },
		{ kind: "malformed" },
		{ kind: "unreadable", error: "EACCES" },
	] as DescriptorState[]) {
		const h = harness(state);
		const check = await pipelineDoctorCheck(h.deps);
		assert.equal(check.status, "warn", state.kind);
		assert.ok(check.fix, state.kind);
		assert.equal(h.clients.length, 0);
	}
});

test("doctor: info with install hint when absent on Unity 6+", async () => {
	const h = harness({ kind: "absent" });
	const check = await pipelineDoctorCheck({
		...h.deps,
		readManifest: () => ({ dependencies: { "com.unity.textmeshpro": "3.0.0" } }),
		readEditorVersion: () => "6000.1.5f1",
	});
	assert.equal(check.status, "info");
	assert.match(check.detail, /not installed/);
	assert.match(check.detail, /6000\.1\.5f1/);
	assert.equal(check.fix, `Install it with unity_cli {args:["pipeline","install","--project-path","${PROJECT}"]}, then open the project.`);
	assert.match(PIPELINE_INSTALL_HINT, /"pipeline","install"/);
});

test("doctor: info without install hint on pre-6 editors", async () => {
	const h = harness({ kind: "absent" });
	const check = await pipelineDoctorCheck({
		...h.deps,
		readManifest: () => ({ dependencies: {} }),
		readEditorVersion: () => "2022.3.10f1",
	});
	assert.equal(check.status, "info");
	assert.match(check.detail, /requires Unity 6\.0\+/);
	assert.match(check.detail, /2022\.3\.10f1/);
	assert.equal(check.fix, undefined);

	const unknown = await pipelineDoctorCheck({
		...h.deps,
		readManifest: () => null,
		readEditorVersion: () => null,
	});
	assert.equal(unknown.status, "info");
	assert.match(unknown.detail, /unknown version/);
});

test("doctor: distinguishes installed-but-down from not installed", async () => {
	const h = harness({ kind: "absent" });
	const check = await pipelineDoctorCheck({
		...h.deps,
		readManifest: () => ({ dependencies: { "com.unity.pipeline": "1.0.0" } }),
		readEditorVersion: () => "6000.0.23f1",
	});
	assert.equal(check.status, "info");
	assert.match(check.detail, /in Packages\/manifest\.json but its server is not running/);
	assert.match(String(check.fix), /Open the project/);
	assert.match(String(check.fix), /Safe Mode/);
	assert.doesNotMatch(String(check.fix), /pipeline","install"/);
});

test("doctor: info when no project is resolved", async () => {
	const check = await pipelineDoctorCheck({ resolveProjectPath: () => undefined });
	assert.equal(check.status, "info");
	assert.match(check.detail, /No Unity project resolved/);
});

test("doctor: a throwing descriptor reader is reported, not propagated", async () => {
	const h = harness();
	h.deps.readDescriptor = () => {
		throw new Error("disk on fire");
	};
	const check = await pipelineDoctorCheck(h.deps);
	assert.equal(check.status, "warn");
	assert.match(check.detail, /disk on fire/);
});
