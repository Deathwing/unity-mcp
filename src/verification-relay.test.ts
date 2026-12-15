import "./test-temp.js";
import assert from "node:assert/strict";
import { execFile, execFileSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import { once } from "node:events";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import * as readline from "node:readline";
import test, { type TestContext } from "node:test";
import * as tls from "node:tls";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { portFilePath, UnityBridge } from "./unity-bridge.js";
import { serveVerification, verificationKey, verificationProbe } from "./verification-relay.js";

const root = fileURLToPath(new URL("../", import.meta.url));

function credential() {
	const file = path.join(os.tmpdir(), randomBytes(8).toString("hex"));
	if (process.platform === "win32") {
		const exe = path.join(process.env.SystemRoot!, "System32/WindowsPowerShell/v1.0/powershell.exe");
		const script = "Add-Type -AssemblyName System.Security; [IO.File]::WriteAllBytes($env:KEY_FILE, [Security.Cryptography.ProtectedData]::Protect([Convert]::FromBase64String($env:KEY_BYTES), $null, 'CurrentUser'))";
		execFileSync(exe, ["-NoProfile", "-NonInteractive", "-Command", script], {
			env: { ...process.env, KEY_FILE: file, KEY_BYTES: randomBytes(32).toString("base64") }, windowsHide: true,
		});
	} else fs.writeFileSync(file, randomBytes(32), { mode: 0o600 });
	return file;
}

async function startRelays(t: TestContext, bridge: UnityBridge, disabled: Set<string>, heartbeat: () => void) {
	let standalone: (() => void) | undefined;
	let combined: (() => void) | undefined;
	const stop = () => { combined?.(); standalone?.(); };
	t.after(stop);

	// The hosts share a verification port. The second bind is expected to
	// lose, but the first can also lose to an unrelated ephemeral socket.
	// Observe the first real bind per port before making any CLI requests.
	const binds = new Map<number, Promise<NodeJS.ErrnoException | undefined>>();
	const listen = tls.Server.prototype.listen;
	const observer = t.mock.method(tls.Server.prototype, "listen", function (this: tls.Server, port: number, ...args: unknown[]) {
		if (!binds.has(port)) {
			const ready = once(this, "listening", { signal: AbortSignal.timeout(10_000) });
			binds.set(port, ready.then(() => undefined, error => error));
		}
		return Reflect.apply(listen, this, [port, ...args]);
	});
	try {
		for (let attempt = 1; ; attempt++) {
			binds.clear();
			const file = credential();
			const wrongKey = credential();
			const key = verificationKey(file);
			heartbeat();
			standalone = await serveVerification(bridge, disabled, key, false, false);
			combined = await serveVerification(bridge, disabled, key, true, true, verificationKey(wrongKey));
			bridge.connectInBackground();
			await bridge.waitForConnection(10_000);
			assert.equal(binds.size, 3, "expected verification, team and execution listeners");
			const results = await Promise.all(binds.values());
			for (const error of results) if (error && error.code !== "EADDRINUSE") throw error;
			const collision = results.find(Boolean);
			if (!collision) return { file, wrongKey };
			if (attempt >= 3) throw collision;
			t.diagnostic("Relay fixture port occupied, choosing fresh endpoints before starting the CLI");
			stop();
		}
	} finally {
		observer.mock.restore();
	}
}

test("verification accepts only parameter-free status or the exact get_state action", () => {
	const project = os.tmpdir();
	assert.equal(verificationProbe("unity_get_status", { projectPath: project }, project), "status");
	assert.equal(verificationProbe("unity_get_status", { projectPath: project + "-other" }, project), undefined);
	for (const params of [{ action: "play" }, { action: "get_state", detach: true }, { action: "get_state", other: 1 }]) {
		assert.equal(verificationProbe("unity_manage_editor", params, project), undefined);
	}
	assert.equal(verificationProbe("unity_run_command", {}, project), undefined);
});

test("credentials reject plain Windows key bytes, public POSIX files and missing credentials", async () => {
	const file = path.join(os.tmpdir(), "bad-key");
	assert.equal(await verificationKey(file), undefined);
	fs.writeFileSync(file, randomBytes(32));
	if (process.platform !== "win32") fs.chmodSync(file, 0o644);
	assert.equal(await verificationKey(file), undefined);
});

test("project-scoped CLI verifies compilation and runs only get_state through the existing connection at capacity", async t => {
	const project = path.join(os.tmpdir(), "Project");
	for (const name of ["Assets", "ProjectSettings"]) fs.mkdirSync(path.join(project, name), { recursive: true });
	const calls: unknown[] = [];
	let replaceDuringProbe = false;
	let handshakes = 0;
	let existing: net.Socket | undefined;
	const sockets = new Set<net.Socket>();
	const editor = net.createServer(socket => {
		sockets.add(socket);
		socket.on("error", () => {});
		socket.on("close", () => sockets.delete(socket));
		const send = (frame: unknown) => socket.write(JSON.stringify(frame) + "\n");
		readline.createInterface({ input: socket }).on("line", line => {
			const msg = JSON.parse(line);
			if (msg.type === "hello") {
				handshakes++;
				if (existing) { send({ type: "rejected", code: "EDITOR_CLIENT_LIMIT", error: "Editor client limit reached" }); return; }
				existing = socket;
				send({ type: "welcome", project, state: "ready", pluginVersion: "1.3.0", tools: [],
					editorSession: { pid: process.pid, startedAtMs: Date.now() - 5000 } });
			} else if (msg.type === "tool_call") {
				calls.push([msg.tool, msg.params]);
				if (replaceDuringProbe) heartbeat("replacement-after-dispatch");
				send({ id: msg.id, result: { state: "ready", compilationFailed: false, sourceFresh: true } });
			} else if (msg.type === "ping") send({ type: "pong", id: msg.id });
		});
	});
	editor.listen(0, "127.0.0.1");
	await once(editor, "listening");
	const port = (editor.address() as net.AddressInfo).port;
	const token = randomBytes(24).toString("hex");
	const heartbeat = (sessionToken = token, writtenAt = Date.now()) => fs.writeFileSync(portFilePath(project),
		JSON.stringify({ project, pid: process.pid, port, token: sessionToken, writtenAt, state: "ready", compilationFailed: false, sources: { fresh: true } }));
	const bridge = new UnityBridge({ projectPath: project, port, host: "127.0.0.1" });
	const disabled = new Set<string>();
	t.after(() => {
		bridge.destroy();
		for (const socket of sockets) socket.destroy();
		editor.close();
	});
	const { file, wrongKey } = await startRelays(t, bridge, disabled, heartbeat);
	heartbeat();
	async function cli(tool: string, params: object, key = file) {
		try {
			const { stdout } = await promisify(execFile)(process.execPath, [path.join(root, "bin/cli.cjs"), "--project", project, "call", tool, JSON.stringify(params)], {
				env: { ...process.env, UNITY_MCP_PORT: "", UNITY_MCP_HOST: "127.0.0.1", UNITY_MCP_VERIFICATION_KEY_FILE: key,
					UNITY_MCP_DISABLED_TOOLS: "", UNITY_MCP_CLI_TIMEOUT: "10000" }, windowsHide: true, timeout: 40_000,
			});
			return JSON.parse(stdout);
		} catch (error) {
			const stderr = (error as { stderr?: string }).stderr ?? "";
			if (stderr.includes("EDITOR_CLIENT_LIMIT")) return { capacity: true };
			throw error;
		}
	}
	// An explicit team request must never compete for the last Editor slot.
	const { stdout } = await promisify(execFile)(process.execPath, [path.join(root, "bin/cli.cjs"), "--project", project,
		"team", JSON.stringify({ action: "check", actor: "runner" })], {
		env: { ...process.env, UNITY_MCP_PORT: "", UNITY_MCP_HOST: "127.0.0.1", UNITY_MCP_VERIFICATION_KEY_FILE: file,
			UNITY_MCP_DISABLED_TOOLS: "" }, windowsHide: true, timeout: 40_000,
	});
	assert.equal(JSON.parse(stdout).routedTo.pid, process.pid);
	assert.equal(handshakes, 1);
	assert.deepEqual(calls.splice(0), [["team", { action: "check", actor: "runner" }]]);
	async function execution(args: object) {
		heartbeat();
		const result = await promisify(execFile)(process.execPath, [path.join(root, "bin/cli.cjs"), "--project", project,
			"execution", JSON.stringify(args)], {
			env: { ...process.env, UNITY_MCP_PORT: "", UNITY_MCP_HOST: "127.0.0.1",
				UNITY_MCP_EXECUTION_KEY_FILE: wrongKey, UNITY_MCP_DISABLED_TOOLS: "" }, windowsHide: true, timeout: 40_000,
		});
		return JSON.parse(result.stdout);
	}
	const { epoch } = await execution({ action: "info" });
	const job = { actor: "tester", epoch, requestId: "check-one" };
	await execution({ ...job, action: "submit", operation: { kind: "check" } });
	const finished = await execution({ ...job, action: "status" });
	assert.equal(finished.state, "completed");
	assert.equal(finished.result.sourceFresh, true);
	assert.equal(finished.routedTo.pid, process.pid);
	assert.equal(handshakes, 1);
	assert.deepEqual(calls.splice(0), [["team", { action: "check", actor: "tester" }]]);
	heartbeat();
	const status = await cli("get_status", {});
	assert.equal(status.bridgeConnected, false);
	assert.ok(bridge.isConnected && existing && !existing.destroyed, "the original Editor connection must still be live");
	assert.ok(handshakes > 1, "the status CLI never reached the mock Editor's connection limit");
	assert.ok(status.sharedVerification, `missing relay status after ${handshakes} Editor handshakes`);
	assert.equal(status.sharedVerification.connectedEditor.pid, process.pid);
	assert.equal(status.sharedVerification.sourceFresh, true);
	assert.equal(status.sharedVerification.compilationFailed, false);
	heartbeat();
	const state = await cli("manage_editor", { action: "get_state" });
	assert.equal(state.sourceFresh, true);
	assert.equal(state.routedTo.pid, process.pid);
	assert.deepEqual(calls, [["manage_editor", { action: "get_state" }]]);
	heartbeat();
	assert.equal((await cli("manage_editor", { action: "get_state" }, wrongKey)).capacity, true);
	disabled.add("unity_manage_editor");
	heartbeat();
	assert.equal((await cli("manage_editor", { action: "get_state" })).capacity, true);
	disabled.clear();
	heartbeat();
	assert.equal((await cli("manage_editor", { action: "refresh_assets" })).capacity, true);
	heartbeat(token, Date.now() - 60_000);
	assert.equal((await cli("manage_editor", { action: "get_state" })).capacity, true);
	heartbeat("replaced-session");
	assert.equal((await cli("manage_editor", { action: "get_state" })).capacity, true);
	assert.equal(calls.length, 1);
	heartbeat();
	replaceDuringProbe = true;
	assert.equal((await cli("manage_editor", { action: "get_state" })).capacity, true);
	assert.deepEqual(calls, Array.from({ length: 2 }, () => ["manage_editor", { action: "get_state" }]));
});
