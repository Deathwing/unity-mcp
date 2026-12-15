// A connected server reported a ready synthetic bridge (a
// test's fake editor) while the project's real editor stayed out of reach.
// Discovery now trusts only port files that name a live editor pid, a welcome
// must agree with the port file it was found through, and unity_get_status
// names the editor it is connected to without passing another project's
// bridge off as the requested project's.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import type { UnityPresence } from "./editor-presence.js";
import { classifyJobOutage } from "./job-fallback.js";
import { createLocalToolRegistry, disconnectedPortFileStatus } from "./local-tools.js";
import { BridgeDisconnectedError, scanPortFiles, scanPortFilesDetailed, UnityBridge, type BridgeOutage, type UnityBridgeOptions } from "./unity-bridge.js";

type Frame = Record<string, unknown>;

const NO_EDITOR: UnityPresence = { state: "none", editors: [], helpers: [], workers: [] };

function portFileFor(projectPath: string): string {
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	return path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
}

/** A plain folder, so cwd-based scoping does not kick in. */
function plainDir(): string {
	const dir = path.join(os.tmpdir(), `plain-${crypto.randomUUID()}`);
	fs.mkdirSync(dir, { recursive: true });
	return dir;
}

/** A folder Unity would open: Assets/ and ProjectSettings/. */
function unityProjectDir(name: string): string {
	const dir = path.join(os.tmpdir(), `${name}-${crypto.randomUUID()}`);
	fs.mkdirSync(path.join(dir, "Assets"), { recursive: true });
	fs.mkdirSync(path.join(dir, "ProjectSettings"), { recursive: true });
	return dir;
}

/** A port nothing listens on: the bridge's default-port dial is refused, never answered. */
async function closedPort(): Promise<number> {
	const server = net.createServer();
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	const port = (server.address() as net.AddressInfo).port;
	await new Promise<void>((resolve) => server.close(() => resolve()));
	return port;
}

interface FakeOptions {
	/** What the welcome says the project is (undefined: the port file's; null: no project, like an old plugin). */
	welcomeProject?: string | null;
	welcome?: Frame;
	/** The port file's JSON (without port); default {token, project, pid: this process, state}. */
	portFile?: Frame;
	/** false: the project folder does not exist (a synthetic editor's, or one deleted under it). Default: an empty Unity project in the test temp dir. */
	onDisk?: boolean;
}

/** A fake editor on an ephemeral port that writes a port file and answers tool calls with its name. */
class FakeEditor {
	readonly portFile: string;
	readonly frames: Frame[] = [];
	connections = 0;
	port = 0;
	private server: net.Server | null = null;
	private readonly sockets = new Set<net.Socket>();

	constructor(readonly projectPath: string, private readonly options: FakeOptions = {}) {
		this.portFile = portFileFor(projectPath);
		// A real editor serves a folder on this machine: an unscoped server adopts no other.
		if (options.onDisk !== false && path.resolve(projectPath).startsWith(path.resolve(os.tmpdir()))) {
			fs.mkdirSync(path.join(projectPath, "Assets"), { recursive: true });
			fs.mkdirSync(path.join(projectPath, "ProjectSettings"), { recursive: true });
		}
	}

	async start(): Promise<void> {
		const server = net.createServer((socket) => {
			this.connections++;
			this.sockets.add(socket);
			socket.on("error", () => undefined);
			socket.on("close", () => this.sockets.delete(socket));
			let buffer = "";
			socket.setEncoding("utf8");
			socket.on("data", (chunk: string) => {
				buffer += chunk;
				const lines = buffer.split("\n");
				buffer = lines.pop() ?? "";
				for (const line of lines) {
					if (!line) continue;
					const frame = JSON.parse(line) as Frame;
					this.frames.push(frame);
					const reply = (msg: Frame) => {
						if (!socket.destroyed) socket.write(`${JSON.stringify(msg)}\n`);
					};
					if (frame.type === "hello") {
						const named = this.options.welcomeProject === undefined ? this.projectPath : this.options.welcomeProject;
						reply({ type: "welcome", toolsHash: "t", tools: [], ...(named !== null && { project: named }), ...this.options.welcome });
					} else if (frame.type === "tool_call") {
						reply({ id: frame.id, result: { answeredBy: path.basename(this.projectPath) } });
					}
				}
			});
		});
		await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
		this.server = server;
		this.port = (server.address() as net.AddressInfo).port;
		this.writePortFile(this.options.portFile ?? { token: "t", project: this.projectPath, pid: process.pid, state: "ready" });
	}

	writePortFile(content: Frame): void {
		fs.writeFileSync(this.portFile, JSON.stringify({ port: this.port, ...content }));
	}

	async stop(): Promise<void> {
		fs.rmSync(this.portFile, { force: true });
		for (const socket of this.sockets) socket.destroy();
		const server = this.server;
		this.server = null;
		if (server) await new Promise<void>((resolve) => server.close(() => resolve()));
	}

	get hellos(): number {
		return this.frames.filter((f) => f.type === "hello").length;
	}
}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

/** Never the default 52719: an unscoped bridge without a port file dials its port, and a real editor may hold it. */
const CLOSED_PORT = await closedPort();

function bridgeWith(options: UnityBridgeOptions): UnityBridge {
	const bridge = new UnityBridge({ heartbeatInterval: 60_000, maxReconnectDelay: 50, port: CLOSED_PORT, ...options });
	bridge.on("error", () => undefined);
	return bridge;
}

// ─── discovery: a live editor pid or nothing ─────────────────

test("a port file without a pid is never a candidate, however fresh; with a live pid it is", async () => {
	// What the old suites wrote into the real temp dir: a realistic port file without a pid.
	const project = path.join(os.tmpdir(), `unity-bridge-test-${crypto.randomUUID()}`);
	const fake = new FakeEditor(project, { portFile: { token: "t", project, state: "ready" } });
	await fake.start();
	// The bare port number of pre-5.0.0 plugins names no pid either.
	const bare = path.join(os.tmpdir(), "unity-mcp.0badf00d.port");
	fs.writeFileSync(bare, String(fake.port));
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), port: await closedPort() });
	try {
		const scan = scanPortFilesDetailed();
		assert.deepEqual(scan.candidates, [], "neither file is a candidate");
		assert.equal(scan.ignoredWithoutPid, 1, "the pid-less JSON file is counted as ignored (the bare number is not a port file at all)");
		await assert.rejects(bridge.waitForConnection(400));
		assert.equal(fake.connections, 0, "the synthetic editor was never dialled");
		assert.equal(bridge.projectScope, null, "nothing was adopted");

		fake.writePortFile({ token: "t", project: fake.projectPath, pid: process.pid, state: "ready" });
		assert.deepEqual(scanPortFiles().map((f) => [f.port, f.pid]), [[fake.port, process.pid]]);
		await bridge.waitForConnection(3_000);
		assert.deepEqual(bridge.projectScope, { project: fake.projectPath, source: "first-editor" });
	} finally {
		bridge.destroy();
		await fake.stop();
		fs.rmSync(bare, { force: true });
	}
});

test("a port file whose pid is dead is deleted, not used", () => {
	const project = path.join(os.tmpdir(), `dead-${crypto.randomUUID()}`);
	const file = portFileFor(project);
	fs.writeFileSync(file, JSON.stringify({ port: 65535, token: "t", project, pid: 0x7ffffffe }));
	assert.deepEqual(scanPortFiles().filter((f) => f.project === project), []);
	assert.equal(fs.existsSync(file), false);
});

// ─── handshake identity ──────────────────────────────────────

test("disconnected capacity comes from a live port file identifying the scoped project", () => {
	const project = unityProjectDir("Capacity");
	const other = unityProjectDir("Other");
	const file = portFileFor(project);
	const bridge = bridgeWith({ projectPath: project });
	const write = (project: string, clientCapacity?: unknown) =>
		fs.writeFileSync(file, JSON.stringify({ project, clientCapacity, port: 52719, pid: process.pid }));
	try {
		const capacity = { limit: 64, source: "environment" };
		write(project, { ...capacity, unexpected: true });
		assert.deepEqual(bridge.clientCapacity, capacity);
		write(project, { ...capacity, occupied: 64 });
		assert.deepEqual(bridge.clientCapacity, { ...capacity, occupied: 64 });
		for (const occupied of [-1, 0.5, 65, "1"]) {
			write(project, { ...capacity, occupied });
			assert.deepEqual(bridge.clientCapacity, capacity);
		}
		write(other, capacity);
		assert.equal(bridge.clientCapacity, undefined);
		for (const bad of [undefined, null, { limit: 65, source: "default" }, { limit: 1.5, source: "project" }, { limit: 8, source: "unknown" }]) {
			write(project, bad);
			assert.equal(bridge.clientCapacity, undefined);
		}
	} finally {
		bridge.destroy();
		fs.rmSync(file, { force: true });
	}
});

test("capacity status reports only matching unverified port metadata and advises client reuse", async () => {
	const project = unityProjectDir("Full");
	const file = portFileFor(project);
	const bridge = bridgeWith({ projectPath: project });
	const capacity = { limit: 8, source: "default", occupied: 8 };
	const failure = { kind: "capacity", port: 52719, pid: process.pid, project, at: Date.now(), message: "Client limit (8) reached." };
	Object.defineProperty(bridge, "outage", { get: () => ({ lastFailure: failure, lastSocketFailure: failure }) });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => ({...NO_EDITOR, state: "running", editors: [{project, pid: process.pid}]}) });
	try {
		fs.writeFileSync(file, JSON.stringify({ project, port: 52719, pid: process.pid, clientCapacity: capacity, pluginVersion: "1.2.0", writtenAt: 123 }));
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(status.pluginVersion, undefined);
		assert.deepEqual(status.clientCapacity, capacity);
		assert.deepEqual(status.lastReportedPlugin, {version: "1.2.0", verified: false, source: "portFile", pid: process.pid, port: 52719, writtenAt: 123});
		assert.match(String(status.status), /reuse a connected client/i);
		failure.port++;
		const other = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(other.lastReportedPlugin, undefined);
		assert.equal(other.clientCapacity, undefined);
	} finally {
		bridge.destroy();
		fs.rmSync(file, {force:true});
	}
});

test("a welcome naming another project than its port file is refused: never adopted, skipped, and discovery goes on", async () => {
	const synthetic = new FakeEditor(path.join(os.tmpdir(), `synthetic-${crypto.randomUUID()}`), { welcomeProject: "C:\\work\\SomethingElse" });
	const real = new FakeEditor(unityProjectDir("Real"), { welcome: { pluginVersion: "0.17.0", unityVersion: "6000.6.4f1" } });
	await synthetic.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), port: await closedPort() });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		await assert.rejects(bridge.waitForConnection(600));
		assert.equal(bridge.isConnected, false);
		assert.equal(bridge.projectScope, null, "the refused editor's project is not bound");
		assert.equal(synthetic.hellos, 1, "a refused editor is not dialled again while it is skipped");
		const refused = bridge.refusedEditor;
		assert.equal(refused?.kind, "identity");
		assert.ok(refused.message.includes(synthetic.projectPath) && refused.message.includes("SomethingElse"), refused.message);
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(status.bridgeConnected, false);
		assert.equal(status.connectedEditor, undefined);
		assert.match(String((status.refusedEditor as Frame).reason), /answered as C:\\work\\SomethingElse/);
		// The editor that agrees with its port file is used; the refused one is still skipped.
		await real.start();
		await bridge.waitForConnection(3_000);
		assert.deepEqual(await bridge.callTool("manage_scene"), { answeredBy: path.basename(real.projectPath) });
		assert.deepEqual(bridge.projectScope, { project: real.projectPath, source: "first-editor" });
		assert.equal(synthetic.hellos, 1);
	} finally {
		bridge.destroy();
		await synthetic.stop();
		await real.stop();
	}
});

test("an explicit scope refuses a welcome from another project, through its own port file or one without a project", async () => {
	const scoped = path.join(os.tmpdir(), `Scoped-${crypto.randomUUID()}`);
	const impostor = new FakeEditor(scoped, { welcomeProject: "/elsewhere/Other" });
	await impostor.start();
	const bridge = bridgeWith({ projectPath: scoped });
	try {
		await assert.rejects(bridge.waitForConnection(500));
		assert.equal(bridge.isConnected, false);
		assert.equal(bridge.outage.lastFailure?.kind, "identity", "kept while the scoped bridge waits for its port file");
		assert.equal(bridge.refusedEditor?.kind, "identity");
		assert.equal(impostor.hellos, 1);
	} finally {
		bridge.destroy();
		await impostor.stop();
	}

	// A port file that names no project gets the benefit of the doubt only until its welcome names another one.
	const anonymous = new FakeEditor(path.join(os.tmpdir(), `anonymous-${crypto.randomUUID()}`), {
		welcomeProject: "/elsewhere/Other",
		portFile: { token: "t", pid: process.pid },
	});
	await anonymous.start();
	const explicit = bridgeWith({ projectPath: path.join(os.tmpdir(), `Wanted-${crypto.randomUUID()}`) });
	try {
		await assert.rejects(explicit.waitForConnection(500));
		assert.equal(explicit.isConnected, false);
		assert.equal(anonymous.hellos, 1);
		assert.equal(explicit.refusedEditor?.kind, "ambiguous");
		assert.match(explicit.refusedEditor.message, /serves \/elsewhere\/Other, but this server is bound to .*Wanted-/);
	} finally {
		explicit.destroy();
		await anonymous.stop();
	}
});

test("an old plugin's welcome without a project still connects; the project then rests on its port file", async () => {
	const old = new FakeEditor(path.join(os.tmpdir(), `old-${crypto.randomUUID()}`), { welcomeProject: null });
	await old.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	try {
		await bridge.waitForConnection(3_000);
		assert.deepEqual(bridge.connectedEditor, {
			project: old.projectPath,
			port: old.port,
			pid: process.pid,
			pluginVersion: null,
			unityVersion: null,
			scopeSource: "first-editor",
			discoveredVia: "port-file",
			projectConfirmedByWelcome: false,
		});
	} finally {
		bridge.destroy();
		await old.stop();
	}
});

// ─── unity_get_status: the connected instance ───────────────

test("unity_get_status reports the connected editor: project, port, pid, versions, how it was chosen", async () => {
	const editor = new FakeEditor(unityProjectDir("Game"), { welcome: { pluginVersion: "0.17.0", unityVersion: "6000.6.4f1" } });
	await editor.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		await bridge.waitForConnection(3_000);
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.deepEqual(status.connectedEditor, {
			project: editor.projectPath,
			port: editor.port,
			pid: process.pid,
			pluginVersion: "0.17.0",
			unityVersion: "6000.6.4f1",
			scopeSource: "first-editor",
			discoveredVia: "port-file",
			projectConfirmedByWelcome: true,
		});
		assert.equal(JSON.stringify(status).includes('"token"'), false, "the session token never appears");
		const own = await tools.callTool("unity_get_status", { projectPath: editor.projectPath }) as Frame;
		assert.deepEqual(own.requestedProject, {
			project: editor.projectPath,
			servedByThisServer: true,
			editor: { port: editor.port, pid: process.pid, state: "ready" },
		});
		assert.equal(own.boundProject, undefined);
		assert.equal((own.connectedEditor as Frame).project, editor.projectPath);
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("unity_get_status {projectPath} of another project reports that project's own editor, and the bound one apart", async () => {
	const laneCapacity = { limit: 16, source: "argument" };
	const requestedCapacity = { limit: 32, source: "project" };
	const lane = new FakeEditor(unityProjectDir("lane"), { welcome: { clientCapacity: laneCapacity } });
	await lane.start();
	const spaceGame = unityProjectDir("SpaceGame");
	fs.writeFileSync(portFileFor(spaceGame), JSON.stringify({ port: 52719, token: "x", project: spaceGame, pid: process.pid, state: "playing", pluginVersion: "0.17.0", clientCapacity: requestedCapacity }));
	const closed = unityProjectDir("Closed");
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		bridge.setWorkspaceRoots([lane.projectPath]);
		await bridge.waitForConnection(3_000);
		const status = await tools.callTool("unity_get_status", { projectPath: spaceGame }) as Frame;
		assert.deepEqual(status.requestedProject, {
			project: spaceGame,
			servedByThisServer: false,
			editor: { port: 52719, pid: process.pid, state: "playing", pluginVersion: "0.17.0", clientCapacity: requestedCapacity },
		});
		const text = String(status.status);
		assert.ok(text.startsWith(`${spaceGame} is not the project this server serves`), text);
		assert.ok(text.includes(lane.projectPath) && text.includes("port 52719") && text.includes("UNITY_PROJECT_PATH"), text);
		// Nothing at the top level describes the lane editor as if it were SpaceGame's.
		assert.equal(status.connectedPort, undefined);
		assert.equal(status.connectedEditor, undefined);
		const bound = status.boundProject as Frame;
		assert.deepEqual(bound.clientCapacity, laneCapacity);
		assert.deepEqual(status.clientCapacity, requestedCapacity);
		assert.equal(bound.project, lane.projectPath);
		assert.equal(bound.source, "workspace-root");
		assert.equal(bound.bridgeConnected, true);
		assert.equal(bound.connectedPort, lane.port);
		assert.equal((bound.connectedEditor as Frame).project, lane.projectPath);
		assert.equal(typeof bound.status, "string");
		assert.equal((status.projectMismatch as Frame).bridgeProject, lane.projectPath);

		const none = await tools.callTool("unity_get_status", { projectPath: closed }) as Frame;
		assert.deepEqual(none.requestedProject, { project: closed, servedByThisServer: false, editor: null });
		assert.equal(none.clientCapacity, undefined);
		assert.match(String(none.status), /it has no live unity-mcp port file/);
		assert.equal((none.boundProject as Frame).project, lane.projectPath);
	} finally {
		bridge.destroy();
		await lane.stop();
		fs.rmSync(portFileFor(spaceGame), { force: true });
	}
});

// ─── unity_get_status: a refused editor is not ours ─────────

test("a refused editor's port file never supplies this server's state, dialog or 'connecting soon'", async () => {
	// The impostor's port file names the cwd-bound project and a live pid; its welcome names another project.
	const project = unityProjectDir("Bound");
	const impostor = new FakeEditor(project, {
		welcomeProject: "C:\\work\\SomethingElse",
		portFile: { token: "t", project, pid: process.pid, state: "compiling", blocked: "Fake modal dialog" },
	});
	await impostor.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project, port: await closedPort() });
	// An editor process for the project is up, so status reads the port files.
	const running: UnityPresence = { state: "running", editors: [{ pid: process.pid, project }], helpers: [], workers: [] };
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => running });
	try {
		await assert.rejects(bridge.waitForConnection(600));
		assert.equal(impostor.hellos, 1);
		const refusal = bridge.refusedEditor;
		assert.equal(refusal?.kind, "identity");
		assert.equal(refusal.port, impostor.port);
		assert.equal(refusal.pid, process.pid);
		assert.equal(bridge.isRefusedPortFile({ port: impostor.port, pid: process.pid }), true);
		assert.equal(bridge.isRefusedPortFile({ port: impostor.port, pid: process.pid + 1 }), false, "another pid on that port is another editor");

		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(status.bridgeConnected, false);
		assert.equal(status.editorState, undefined, "the refused file's state is not this server's editor state");
		assert.equal(status.editorBlocked, undefined, "nor is its dialog");
		assert.deepEqual({ ...(status.refusedEditor as Frame), reason: undefined, at: undefined }, { reason: undefined, at: undefined, port: impostor.port, pid: process.pid });
		const text = String(status.status);
		assert.doesNotMatch(text, /compiling|should connect within seconds|BLOCKED/, text);
		// The host's own Editor.log can carry compile errors; without them the live files are listed.
		if (status.compileErrors === undefined) {
			assert.deepEqual(status.livePortFiles, [{ port: impostor.port, project, pid: process.pid, refused: true }]);
			// A real process listing may add "no Unity editor is running for <project>" (true here) instead.
			assert.match(text, /refused at its welcome|No Unity editor is running for/, text);
		}

		const own = await tools.callTool("unity_get_status", { projectPath: project }) as Frame;
		assert.deepEqual(own.requestedProject, {
			project,
			servedByThisServer: true,
			editor: { port: impostor.port, pid: process.pid, state: "compiling", refused: true },
		});
		// unity_doctor applies the same rule; it is not called here because with Unity running
		// it shells out to the host's Unity CLI (unity pipeline list), which a unit test must not.
	} finally {
		bridge.destroy();
		await impostor.stop();
	}
});

test("disconnected status with live port files: refused editors are never 'about to connect'", () => {
	const refused = [{ port: 1371, pid: 4242, project: "/tmp/unity-bridge-test-x" }];
	const quiet = { everConnected: false, editorAlive: null, editorExit: null, editorPid: null };
	const unscoped = disconnectedPortFileStatus([], refused, null, quiet);
	assert.match(unscoped, /refused at its welcome/);
	assert.match(unscoped, /port 1371 \(pid 4242, port file names \/tmp\/unity-bridge-test-x\)/);
	assert.match(unscoped, /scope this server with UNITY_PROJECT_PATH/);
	assert.doesNotMatch(unscoped, /should connect within seconds/);

	const explicit = disconnectedPortFileStatus([], refused, { project: "/work/Game", source: "explicit" }, quiet);
	assert.match(explicit, /than its port file or \/work\/Game/);
	assert.match(explicit, /Open \/work\/Game in Unity \(unity_open_project\), or fix UNITY_PROJECT_PATH/);

	// Our own editor mid-reload (alive, no port file) is still "waiting", refused file or not.
	const reloading = disconnectedPortFileStatus([], refused, { project: "/work/Game", source: "first-editor" }, { everConnected: true, editorAlive: true, editorExit: null, editorPid: 40320 });
	assert.equal(reloading, "Waiting for the editor for /work/Game (pid 40320): it is alive but advertises no port file, so a compile or domain reload is in progress. The bridge stays on that project.");

	// Unchanged without a refusal.
	assert.match(disconnectedPortFileStatus([{ port: 52719, pid: 1, project: "/work/Game" }], [], null, quiet), /should connect within seconds/);
	assert.match(disconnectedPortFileStatus([{ port: 52719, pid: 1, project: "/work/Game" }], refused, { project: "/work/Game", source: "explicit" }, quiet), /should connect within seconds/);
	assert.match(disconnectedPortFileStatus([{ port: 52720, pid: 1, project: "/work/Other" }], refused, { project: "/work/Game", source: "cwd" }, quiet), /Unity plugin is up for \/work\/Other but the bridge is scoped to \/work\/Game .* project mismatch/);
});

test("unity_job reads a refused editor as unreachable, never as a reload", () => {
	const outage: BridgeOutage = {
		connected: false, editorPid: 4242, editorAlive: true, editorExit: null, everConnected: true, disconnectedForMs: 2_000,
		lastFailure: { kind: "identity", message: "The editor on port 1 answered as B, but the port file it was found through names A", at: 0 },
	};
	const notSent = new BridgeDisconnectedError("x", true, { code: "NOT_CONNECTED" });
	const verdict = classifyJobOutage({ error: notSent, outage });
	assert.equal(verdict.state, "unreachable");
	assert.match(verdict.reason, /answered as another project/);
});
