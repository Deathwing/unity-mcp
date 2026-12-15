import "./test-temp.js";
import assert from "node:assert/strict";
import { test } from "node:test";
import { resolve } from "node:path";
import { profilePlayer } from "./player-profiler.js";
import type { PlayerPortInfo } from "./player-bridge.js";

const birth = "2026-11-24T03:04:05.0000000Z";
const args = { projectPath: resolve("."), pid: 42, processStartedAt: birth };
function fixture() {
	const record: PlayerPortInfo = { pid: 42, token: "one", port: 12345, processStartedAt: birth };
	const events: string[] = [];
	const bridge = { editorProcessId: 101, editorConnectionGeneration: 1, editorProject: args.projectPath, isConnected: true,
		async send(message: Record<string, unknown>) {
			events.push("editor");
			return message.params;
		} };
	const deps = {
		scan: () => [record],
		identity: async () => new Map([[42, { createdAtMs: Date.parse(birth) }]]),
		call: async (endpoint: PlayerPortInfo, tool: string | null, params: Record<string, unknown> = {}) => {
			assert.equal(endpoint, record);
			assert.equal(tool, "player_profiler_proof");
			events.push(params.action === "stop" ? "stop" : "arm");
			return { welcome: {}, result: { ...params } };
		},
	};
	return { record, events, bridge, deps };
}

test("exact authenticated player receives a fresh challenge for each bounded Editor window", async () => {
	const f = fixture();
	const capture = async () => await profilePlayer({ ...args, frames: 4, marker: "Gameplay", snapshotPath: "ProfilerCaptures/solo.json" }, f.bridge, undefined, f.deps) as Record<string, unknown>;
	const a = await capture(), b = await capture();
	assert.match(String(a.proof), /^[a-f0-9]{64}$/);
	assert.notEqual(a.proof, b.proof);
	assert.equal(a.playerPid, 42);
	assert.equal(a.processStartedAt, birth);
	assert.equal(a.frames, 4);
	assert.equal(a.marker, "Gameplay");
	assert.equal(a.snapshotPath, "ProfilerCaptures/solo.json");
	assert.deepEqual(f.events, ["arm", "editor", "stop", "arm", "editor", "stop"]);
});

test("an Editor error, such as TOOL_DISABLED for manage_profiler, comes back as a failed call", async () => {
	const f = fixture();
	const disabled = { error: "Tool unity_manage_profiler is disabled for this project by disabledTools in ProjectSettings/UnityMCP.json.", code: "TOOL_DISABLED", retryable: false, tool: "manage_profiler" };
	const bridge = { ...f.bridge, async send() { f.events.push("editor"); return disabled; } };
	assert.deepEqual(await profilePlayer(args, bridge, undefined, f.deps), { success: false, ...disabled });
	assert.deepEqual(f.events, ["arm", "editor", "stop"], "the challenge is still released");
});

test("reused PID, unknown OS birth, other Editor and ambiguous endpoints never arm the player", async () => {
	for (const cause of ["stale", "missing", "editor", "ambiguous"]) {
		const f = fixture();
		if (cause === "stale") f.record.processStartedAt = "2026-11-24T03:04:08.0000000Z";
		if (cause === "missing") f.deps.identity = async () => new Map();
		if (cause === "editor") f.bridge.editorProject = resolve("elsewhere");
		if (cause === "ambiguous") f.deps.scan = () => [f.record, { ...f.record, port: 12346 }];
		const result = await profilePlayer(args, f.bridge, undefined, f.deps) as { success?: boolean };
		assert.equal(result.success, false, cause);
		assert.deepEqual(f.events, [], cause);
	}
});

test("a mismatched authenticated receipt or changed Editor cannot start recording", async () => {
	for (const changeEditor of [false, true]) {
		const f = fixture();
		const original = f.deps.call;
		f.deps.call = async (...a) => {
			const response = await original(...a);
			if (changeEditor) f.bridge.editorConnectionGeneration++;
			else response.result.playerPid = 7;
			return response;
		};
		const result = await profilePlayer(args, f.bridge, undefined, f.deps) as { success?: boolean };
		assert.equal(result.success, false);
		assert.deepEqual(f.events, ["arm", "stop"]);
	}
});

test("an unsupported option or a changed connection during OS verification sends no challenge", async () => {
	const f = fixture();
	const typo = await profilePlayer({ ...args, framse: 5 }, f.bridge, undefined, f.deps) as { code: string };
	assert.equal(typo.code, "INVALID_ARGS");
	const identity = f.deps.identity;
	f.deps.identity = () => { f.bridge.editorConnectionGeneration++; return identity(); };
	const changed = await profilePlayer(args, f.bridge, undefined, f.deps) as { code: string };
	assert.equal(changed.code, "EDITOR_IDENTITY_MISMATCH");
	assert.deepEqual(f.events, []);
});

test("cancellation after arming releases the original challenge before dispatching to the Editor", async () => {
	const f = fixture();
	const controller = new AbortController();
	const original = f.deps.call;
	f.deps.call = async (...a) => { const result = await original(...a); controller.abort(); return result; };
	await assert.rejects(profilePlayer(args, f.bridge, controller.signal, f.deps), { name: "AbortError" });
	assert.deepEqual(f.events, ["arm", "stop"]);
});
