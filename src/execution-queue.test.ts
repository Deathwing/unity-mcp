import "./test-temp.js";
import assert from "node:assert/strict";
import { randomBytes } from "node:crypto";
import { EventEmitter } from "node:events";
import { mkdtempSync, mkdirSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setImmediate } from "node:timers/promises";
import test from "node:test";
import { ExecutionQueue, executeOperation, executionRequest } from "./execution-queue.js";
import { ExecutionReceipts } from "./execution-receipts.js";
import { portFilePath, type UnityBridge } from "./unity-bridge.js";
import { requestExecution, serveVerification } from "./verification-relay.js";

test("closed schema rejects write paths, generic tools and test overrides", () => {
	const epoch = "9e6210b4-5262-44bc-9348-73768be063c4";
	for (const operation of [{ kind: "build", outputPath: "Assets" }, { kind: "tests", exactNames: [] },
		{ kind: "tests", exactNames: ["test"], saveScenes: true }, { kind: "script", code: "x" }]) {
		assert.equal(executionRequest.safeParse({ action: "submit", epoch, requestId: "id", actor: "a", operation }).success, false);
	}
});

test("idempotent submissions serialize and an uncertain operation blocks later work", async () => {
	let attempts = 0;
	const queue = new ExecutionQueue(async () => { attempts++; throw new Error("lost"); }, new Set(["unity_manage_build"]));
	const args = { epoch: queue.epoch, actor: "a", requestId: "r", action: "submit", operation: { kind: "check" } } as const;
	assert.equal(queue.handle({ ...args, operation: { kind: "build" } }).code, "TOOL_DISABLED");
	assert.equal(queue.handle(args).state, "queued");
	assert.equal(queue.handle(args).state, "queued");
	assert.equal(queue.handle({ ...args, operation: { kind: "build" } }).code, "REQUEST_CONFLICT");
	queue.handle({ ...args, requestId: "second" });
	await setImmediate();
	assert.equal(queue.handle(args).state, "unknown");
	assert.equal(queue.handle({ ...args, requestId: "second" }).state, "skipped");
	assert.equal(queue.handle({ ...args, epoch: "stale" }).code, "EXECUTION_EPOCH_CHANGED");
	assert.equal(attempts, 1);
});

const noClaims = { universalReservations: true, total: 0, claims: [], more: false };

test("tests and builds require the enforcing Editor and an empty unfiltered reservation list", async () => {
	for (const op of [{ kind: "tests", exactNames: ["T"] }, { kind: "build" }] as const) {
		for (const reservations of [{ total: 0, claims: [] }, { ...noClaims, total: 1 }, { ...noClaims, more: true }]) {
			let calls = 0;
			const result = await executeOperation(op.kind === "build" ? op : { kind: "tests", exactNames: ["T"] }, "runner", async (tool, args) => {
				calls++;
				assert.equal(tool, "team");
				assert.deepEqual(args, { action: "status", actor: "runner" });
				return reservations;
			}, new AbortController().signal);
			assert.ok((result as { error: string }).error);
			assert.equal(calls, 1);
		}
	}
	const queue = new ExecutionQueue(async () => assert.fail(), new Set(["unity_team"]));
	assert.equal(queue.handle({ action: "submit", epoch: queue.epoch, actor: "test", requestId: "a", operation: { kind: "build" } }).code, "TOOL_DISABLED");
});

test("queue keeps preflight errors and never starts the build after a refused settings read", async () => {
	const error = { code: "EDITOR_BUSY", error: "Editor is busy", activeBuildTarget: "StandaloneWindows64" };
	const calls: unknown[] = [];
	const result = await executeOperation({ kind: "build" }, "runner", async (_tool, args) => {
		calls.push(args.action);
		return args.action === "status" ? { universalReservations: true, total: 0, claims: [], more: false } : error;
	}, new AbortController().signal);
	assert.deepEqual(result, error);
	assert.deepEqual(calls, ["status", "get_settings"]);
});

test("an interrupted desktop build retains its receipt and pauses the next assignment", async () => {
	const result = { status: "completed", buildId: "b", interrupted: true, succeeded: false, result: "Unknown" };
	const queue = new ExecutionQueue(async () => result, new Set());
	const args = executionRequest.parse({ action: "submit", epoch: queue.epoch, actor: "a", requestId: "one", operation: {kind: "build"} });
	const next = executionRequest.parse({ ...args, requestId: "two" });
	queue.handle(args);
	queue.handle(next);
	await setImmediate();
	assert.equal(queue.handle(args).state, "unknown");
	assert.deepEqual(queue.handle(args).result, result);
	assert.equal(queue.handle(next).state, "skipped");
});

test("test and build receipts require affirmative terminal evidence", async () => {
	const passed = { status: "completed", runId: "one", summary: { total: 1, passed: 1, failed: 0, skipped: 0, inconclusive: 0 },
		results: [{ fullName: "T", status: "Passed" }] };
	const testOp = { kind: "tests" as const, exactNames: ["T"] };
	for (const [result, operation, state] of [
		[passed, testOp, "completed"],
		[{ ...passed, results: [] }, testOp, "failed"],
		[{ ...passed, summary: { ...passed.summary, failed: 1 } }, testOp, "failed"],
		[{ ...passed, summary: { ...passed.summary, skipped: 1 } }, testOp, "failed"],
		[{ ...passed, results: [{ fullName: "Another", status: "Passed" }] }, testOp, "failed"],
		[passed, { kind: "tests", exactNames: ["T", "Missing"] }, "failed"],
		[{ status: "completed", buildId: "b", succeeded: false, result: "Failed" }, { kind: "build" }, "failed"],
		[{ status: "completed", buildId: "b", succeeded: true, result: "Succeeded" }, { kind: "build" }, "completed"],
	] as const) {
		const queue = new ExecutionQueue(async () => result, new Set());
		const args = executionRequest.parse({ action: "submit", epoch: queue.epoch, actor: "a", requestId: "one", operation });
		queue.handle(args);
		await setImmediate();
		assert.equal(queue.handle(args).state, state);
	}
});

test("edit tests start once and collect only their matching status", async () => {
	const calls: unknown[] = [];
	const result = await executeOperation({ kind: "tests", exactNames: ["Scene.Check"] }, "a", async (tool, args) => {
		calls.push([tool, args]);
		if (tool === "team") return noClaims;
		return { status: args.action === "run" ? "queued" : "completed", runId: "one" };
	}, new AbortController().signal);
	assert.deepEqual(result, { status: "completed", runId: "one" });
	assert.deepEqual(calls, [["team", { action: "status", actor: "a" }], ["run_tests", { action: "run", mode: "edit", exactNames: ["Scene.Check"], wait: false, failuresOnly: false }],
		["run_tests", { action: "status", runId: "one", failuresOnly: false }]]);
});

test("queue refuses an unclean, absent or changed build preflight before dispatch", async () => {
	for (const snapshot of [undefined, { clean: false, platform: "StandaloneWindows64", missingCount: 1 },
		{ clean: true, platform: "StandaloneLinux64" }]) {
		const result = await executeOperation({ kind: "build" }, "b", async (tool, args) => {
			if (tool === "team") return args.action === "status" ? noClaims : { snapshot };
			assert.equal(args.action, "get_settings");
			return { activeBuildTarget: "StandaloneWindows64" };
		}, new AbortController().signal);
		assert.equal((result as { code: string }).code, "BUILD_PREFLIGHT_FAILED");
	}
});

test("desktop build receives a fresh host-owned destination and no user switches", async () => {
	const paths: string[] = [];
	for (let i = 0; i < 2; i++) await executeOperation({ kind: "build" }, "b", async (tool, args) => {
		if (tool === "team" && args.action === "check") return { snapshot: { clean: true, platform: "StandaloneWindows64" } };
		if (tool === "team") return noClaims;
		assert.equal(tool, "manage_build");
		if (args.action === "get_settings") return { activeBuildTarget: "StandaloneWindows64" };
		assert.deepEqual(Object.keys(args).sort(), ["action", "async", "outputPath", "platform"]);
		const output = String(args.outputPath);
		assert.ok(output.startsWith(join(tmpdir(), "unity-mcp-build-")) && output.endsWith("Player.exe"));
		paths.push(output);
		return { status: "completed", buildId: "one" };
	}, new AbortController().signal);
	assert.notEqual(paths[0], paths[1]);
});

test("execution endpoint requires its own opt-in and credential, reuses host and binds replies to the Editor", async t => {
	const root = mkdtempSync(join(tmpdir(), "queue-"));
	const project = join(root, "Project");
	mkdirSync(join(project, "Temp"), { recursive: true });
	const key = randomBytes(32);
	const verification = randomBytes(32);
	const file = { project, token: randomBytes(32).toString("hex"), port: 42035, pid: process.pid, writtenAt: Date.now() };
	writeFileSync(portFilePath(project), JSON.stringify(file));
	let calls = 0;
	const bridge = Object.assign(new EventEmitter(), { isConnected: true, connectedEditor: { project }, editorConnectionGeneration: 1,
		routedTo: { project, pid: process.pid }, verificationSession: () => ({ file, project, token: file.token }),
		callTool: async () => { calls++; return { checked: true }; } }) as unknown as UnityBridge;
	const send = (args: Record<string, unknown>, secret = key) => requestExecution(project, args, Promise.resolve(secret));
	const close = await serveVerification(bridge, new Set(), Promise.resolve(verification), false, false);
	t.after(() => close?.());
	await assert.rejects(send({ action: "info" }));
	const host = await serveVerification(bridge, new Set(), Promise.resolve(undefined), false, true, Promise.resolve(key));
	t.after(() => host?.());
	await assert.rejects(send({ action: "info" }, verification));
	const { epoch } = await send({ action: "info" });
	const args = { epoch, actor: "alice", requestId: "one" };
	await send({ ...args, action: "submit", operation: { kind: "check" } });
	const status = await send({ ...args, action: "status" });
	assert.deepEqual(status.result, { checked: true });
	assert.equal(status.routedTo.project, project);
	writeFileSync(portFilePath(project), JSON.stringify({ ...file, token: "replacement" }));
	await assert.rejects(send({ ...args, action: "status" }));
	host?.();
	file.token = "replacement";
	file.writtenAt = Date.now();
	writeFileSync(portFilePath(project), JSON.stringify(file));
	const replacement = await serveVerification(bridge, new Set(), Promise.resolve(undefined), false, true, Promise.resolve(key));
	t.after(() => replacement?.());
	const newHost = await send({ action: "info" });
	assert.notEqual(newHost.epoch, epoch);
	assert.deepEqual((await send({ ...args, action: "status" })).result, { checked: true });
	assert.equal((await send({ ...args, action: "submit", operation: { kind: "check" } })).code, "EXECUTION_EPOCH_CHANGED");
	await assert.rejects(send({ ...args, action: "status" }, verification));
	assert.equal(calls, 1);
});

test("protected result pages preserve the original outcome and bytes across a new authenticated host", async () => {
	const secret = randomBytes(32);
	const project = join(tmpdir(), "retained");
	const receipts = new ExecutionReceipts(secret, project);
	const response = { status: "completed", buildId: "original-build", succeeded: false, result: "Failed", log: "雪🚢".repeat(22000) };
	let runs = 0;
	const queue = new ExecutionQueue(async () => { runs++; return response; }, new Set(), receipts);
	const request = { epoch: queue.epoch, actor: "worker", requestId: "large" };
	queue.handle({ ...request, action: "submit", operation: { kind: "build" } });
	await setImmediate();
	const status = await queue.retrieve({ ...request, action: "status" });
	assert.equal(status.state, "failed");
	assert.equal(status.buildId, response.buildId);
	assert.equal(status.result, undefined);
	const { pages, bytes } = status.resultArtifact as { pages: number; bytes: number };
	assert.ok(pages > 1);
	const fresh = new ExecutionQueue(async () => assert.fail(), new Set(), new ExecutionReceipts(secret, project));
	assert.deepEqual(await fresh.retrieve({ ...request, action: "status" }), status);
	const content: Buffer[] = [];
	for (let page = 0; page < pages; page++) {
		const part = await fresh.retrieve({ ...request, action: "result", page });
		assert.ok(Buffer.byteLength(JSON.stringify(part)) < 56 * 1024);
		content.push(Buffer.from(String(part.data), "base64"));
	}
	assert.equal(Buffer.concat(content).length, bytes);
	assert.equal(Buffer.concat(content).toString(), JSON.stringify(response));
	assert.equal((await fresh.retrieve({ ...request, action: "result", page: pages })).code, "NO_RESULT_PAGE");
	assert.equal(fresh.handle({ ...request, action: "submit", operation: { kind: "build" } }).code, "EXECUTION_EPOCH_CHANGED");
	for (const store of [new ExecutionReceipts(randomBytes(32), project), new ExecutionReceipts(secret, project + "2")]) {
		const isolated = new ExecutionQueue(async () => assert.fail(), new Set(), store);
		assert.equal((await isolated.retrieve({ ...request, action: "status" })).code, "UNKNOWN_REQUEST");
	}
	assert.equal(runs, 1);
});

test("recovery polls only the acknowledged ID and keeps a missing or mismatched response uncertain", async () => {
	const store = new ExecutionReceipts(randomBytes(32), join(tmpdir(), "orphan"));
	let starts = 0;
	const queue = new ExecutionQueue(async (_op, _actor, ack) => {
		starts++;
		ack("original");
		throw new Error("Editor disconnected during poll");
	}, new Set(), store);
	const request = { epoch: queue.epoch, actor: "worker", requestId: "recover" };
	queue.handle({ ...request, action: "submit", operation: { kind: "build" } });
	await setImmediate();
	let answer: unknown;
	const recovered = new ExecutionQueue(async () => assert.fail(), new Set(), store, async (tool, args) => {
		assert.equal(tool, "manage_build");
		assert.deepEqual(args, { action: "build_status", buildId: "original" });
		return answer;
	});
	for (const candidate of [{ error: "Unknown build" }, { buildId: "original", status: "completed" }, { buildId: "other", status: "completed", succeeded: true }]) {
		answer = candidate;
		const receipt = await recovered.retrieve({ ...request, action: "status" });
		assert.equal(receipt.state, "unknown");
		assert.equal(receipt.buildId, "original");
	}
	answer = { buildId: "original", status: "completed", succeeded: true, result: "Succeeded" };
	assert.equal((await recovered.retrieve({ ...request, action: "status" })).state, "completed");
	answer = {};
	assert.deepEqual((await recovered.retrieve({ ...request, action: "status" })).result,
		{ buildId: "original", status: "completed", succeeded: true, result: "Succeeded" });
	assert.equal(starts, 1);
});
