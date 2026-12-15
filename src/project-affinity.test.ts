// Project affinity: once a server knows its project — explicit scope,
// the Unity project it runs in, a workspace root that is one, or the first
// editor it connected to — a reload or exit of that editor never hands the
// bridge to another project's editor. Plus the answers that name the project:
// unity_job for another project's job, unity_get_status {projectPath} for
// another project, and MCP local tools waiting for the first handshake.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import type { UnityPresence } from "./editor-presence.js";
import { LocalToolError } from "./error-envelope.js";
import { jobStatusFilePath, locateJobProject } from "./job-fallback.js";
import { createLocalToolRegistry, statusProjectMismatch } from "./local-tools.js";
import { createUnityMcpCore } from "./server-core.js";
import { BridgeDisconnectedError, findUnityProjectRoot, resolvedProjectPath, scanPortFiles, UnityBridge, type UnityBridgeOptions } from "./unity-bridge.js";

type Frame = Record<string, unknown>;

function portFileFor(projectPath: string): string {
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	return path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
}

/** A folder Unity would open: Assets/ and ProjectSettings/. */
function unityProjectDir(name: string): string {
	const dir = path.join(os.tmpdir(), `${name}-${crypto.randomUUID()}`);
	fs.mkdirSync(path.join(dir, "Assets"), { recursive: true });
	fs.mkdirSync(path.join(dir, "ProjectSettings"), { recursive: true });
	return dir;
}

/** A plain folder, so cwd-based scoping does not kick in. */
function plainDir(): string {
	const dir = path.join(os.tmpdir(), `plain-${crypto.randomUUID()}`);
	fs.mkdirSync(dir, { recursive: true });
	return dir;
}

/** Like the plugin across a domain reload: stop() drops sockets and deletes the port file, start() rewrites it. */
class FakeEditor {
	readonly portFile: string;
	readonly frames: Frame[] = [];
	private server: net.Server | null = null;
	private sockets = new Set<net.Socket>();

	constructor(
		readonly projectPath: string,
		private readonly onFrame: (frame: Frame, reply: (msg: Frame) => void) => void = () => undefined,
		private readonly welcomeDelayMs = 0,
		private readonly pid = process.pid,
		onDisk = true,
	) {
		this.portFile = portFileFor(projectPath);
		// A real editor serves a folder on this machine: an unscoped server adopts no other.
		if (onDisk && path.resolve(projectPath).startsWith(path.resolve(os.tmpdir()))) {
			fs.mkdirSync(path.join(projectPath, "Assets"), { recursive: true });
			fs.mkdirSync(path.join(projectPath, "ProjectSettings"), { recursive: true });
		}
	}

	async start(): Promise<void> {
		const server = net.createServer((socket) => {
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
						const welcome = () => reply({ type: "welcome", toolsHash: "t", tools: [], project: this.projectPath });
						if (this.welcomeDelayMs > 0) setTimeout(welcome, this.welcomeDelayMs);
						else welcome();
					} else this.onFrame(frame, reply);
				}
			});
		});
		await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
		this.server = server;
		const port = (server.address() as net.AddressInfo).port;
		fs.writeFileSync(this.portFile, JSON.stringify({ port, token: "t", project: this.projectPath, pid: this.pid, state: "ready" }));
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

const answerAll = (name: string) => (frame: Frame, reply: (msg: Frame) => void) => {
	if (frame.type === "tool_call") reply({ id: frame.id, result: { answeredBy: name } });
	else if (frame.type === "job_status") reply({ id: frame.id, result: { jobId: frame.jobId, state: "completed", answeredBy: name } });
};

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

/** A port nothing listens on: an unscoped bridge without a port file dials its port, never the default 52719 a real editor may hold. */
async function closedPort(): Promise<number> {
	const server = net.createServer();
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	const port = (server.address() as net.AddressInfo).port;
	await new Promise<void>((resolve) => server.close(() => resolve()));
	return port;
}

const CLOSED_PORT = await closedPort();

function bridgeWith(options: UnityBridgeOptions): UnityBridge {
	return new UnityBridge({ heartbeatInterval: 60_000, isProcessAlive: () => true, port: CLOSED_PORT, ...options });
}

// ─── scope sources ─────────────────────────────────────────────

test("findUnityProjectRoot: the project itself or the one a folder lies in; null elsewhere", () => {
	const project = unityProjectDir("root");
	fs.mkdirSync(path.join(project, "Assets", "Scripts"), { recursive: true });
	assert.equal(findUnityProjectRoot(project), project);
	assert.equal(findUnityProjectRoot(path.join(project, "Assets", "Scripts")), project);
	assert.equal(findUnityProjectRoot(plainDir()), null);
});

test("a server started inside a Unity project is scoped to it before any handshake; an explicit scope wins", () => {
	const project = unityProjectDir("cwd");
	const implicit = bridgeWith({ projectPath: undefined, currentDirectory: path.join(project, "Assets") });
	const explicit = bridgeWith({ projectPath: "D:\\work\\Other", currentDirectory: project });
	const unscoped = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	try {
		assert.deepEqual(implicit.projectScope, { project, source: "cwd" });
		assert.equal(implicit.unityProjectPath, undefined, "unityProjectPath stays the EXPLICIT scope");
		assert.deepEqual(explicit.projectScope, { project: "D:\\work\\Other", source: "explicit" });
		assert.equal(unscoped.projectScope, null);
	} finally {
		implicit.destroy();
		explicit.destroy();
		unscoped.destroy();
	}
});

test("a workspace root that is (inside) exactly one Unity project scopes an unscoped server; two such roots do not", () => {
	const alpha = unityProjectDir("alpha");
	const beta = unityProjectDir("beta");
	const one = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const two = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	try {
		one.setWorkspaceRoots([plainDir(), path.join(alpha, "Assets")]);
		assert.deepEqual(one.projectScope, { project: alpha, source: "workspace-root" });
		// Later roots never move a workspace-root binding; the conflict is reported.
		one.setWorkspaceRoots([beta]);
		assert.deepEqual(one.projectScope, { project: alpha, source: "workspace-root" });
		assert.deepEqual(one.workspaceRootConflict, { workspaceRootProject: beta, boundProject: alpha, boundSource: "workspace-root" });
		two.setWorkspaceRoots([alpha, beta]);
		assert.equal(two.projectScope, null);
	} finally {
		one.destroy();
		two.destroy();
	}
});

test("a blank UNITY_PROJECT_PATH is no scope: the cwd's Unity project still binds", () => {
	const project = unityProjectDir("cwd-blank");
	const saved = process.env.UNITY_PROJECT_PATH;
	process.env.UNITY_PROJECT_PATH = "  ";
	const bridge = bridgeWith({ currentDirectory: project });
	try {
		assert.equal(bridge.unityProjectPath, undefined);
		assert.deepEqual(bridge.projectScope, { project, source: "cwd" });
		assert.equal(bridge.scopeProject, project);
	} finally {
		bridge.destroy();
		if (saved === undefined) delete process.env.UNITY_PROJECT_PATH;
		else process.env.UNITY_PROJECT_PATH = saved;
	}
});

// ─── reconnects stay on the project ────────────────────────────

for (const explicit of [undefined, "", "   "]) test(`while the first editor reloads, the sole other-project editor is never dialled; the bridge waits and returns to its own (projectPath ${JSON.stringify(explicit)})`, async () => {
	const ours = new FakeEditor(path.join(os.tmpdir(), `SpaceGame-${crypto.randomUUID()}`), answerAll("ours"));
	const lane = new FakeEditor(path.join(os.tmpdir(), `unity-mcp-lane-${crypto.randomUUID()}`), answerAll("lane"));
	await ours.start();
	// Zero-config: no (or a blank) UNITY_PROJECT_PATH, cwd not a Unity project — the only editor is used and binds.
	const bridge = bridgeWith({ projectPath: explicit, currentDirectory: plainDir(), maxReconnectDelay: 100 });
	try {
		await bridge.connect();
		assert.deepEqual(bridge.projectScope, { project: ours.projectPath, source: "first-editor" });
		assert.equal(bridge.scopeProject, ours.projectPath, "the binding status reports is the one selection uses");
		await lane.start();
		const dropped = new Promise((resolve) => bridge.once("disconnected", resolve));
		await ours.stop(); // compile → domain reload: our port file is gone, the lane's is the only one
		await dropped;
		const call = bridge.callTool("manage_scene", { action: "get_active" });
		await sleep(1_200); // several reconnect attempts with only the lane editor advertising
		assert.equal(lane.hellos, 0, "the other project's editor was never dialled");
		await ours.start();
		assert.deepEqual(await call, { answeredBy: "ours" });
		assert.equal(bridge.editorProject, ours.projectPath);
		assert.equal(lane.hellos, 0);
	} finally {
		bridge.destroy();
		await ours.stop();
		await lane.stop();
	}
});

test("a job poll during the reload is answered by the job's own editor, never JOB_NOT_FOUND from another project", async () => {
	const ours = new FakeEditor(path.join(os.tmpdir(), `SpaceGame-${crypto.randomUUID()}`), answerAll("ours"));
	const lane = new FakeEditor(path.join(os.tmpdir(), `lane-${crypto.randomUUID()}`), (frame, reply) => {
		if (frame.type === "job_status") reply({ id: frame.id, result: { error: `No job with id '${String(frame.jobId)}'.`, code: "JOB_NOT_FOUND", retryable: false } });
	});
	await ours.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 100 });
	try {
		await bridge.connect();
		await lane.start();
		await ours.stop();
		const poll = bridge.jobStatus("xrk-mvr7h32t-22549");
		setTimeout(() => void ours.start(), 800);
		const status = await poll as Frame;
		assert.equal(status.answeredBy, "ours");
		assert.equal(lane.hellos, 0);
	} finally {
		bridge.destroy();
		await ours.stop();
		await lane.stop();
	}
});

test("a server whose cwd is a Unity project never attaches to another project's editor, even before its first handshake", async () => {
	const project = unityProjectDir("SpaceGame");
	const ours = new FakeEditor(project, answerAll("ours"));
	const lane = new FakeEditor(path.join(os.tmpdir(), `lane-${crypto.randomUUID()}`), answerAll("lane"));
	await lane.start();
	// Our editor is still loading (process up, no port file yet).
	const running: UnityPresence = { state: "running", editors: [{ pid: process.pid, project }, { pid: process.pid + 1, project: lane.projectPath }], helpers: [], workers: [] };
	const waiting = bridgeWith({ projectPath: undefined, currentDirectory: project, maxReconnectDelay: 100, editorPresence: async () => running });
	const noProbe = bridgeWith({ projectPath: undefined, currentDirectory: project, maxReconnectDelay: 100, reconnectGrace: 400 });
	try {
		// Without a presence probe nothing says our editor is coming: a clear AMBIGUOUS_EDITOR naming the binding, nothing sent.
		const refused = await noProbe.callTool("manage_scene").then(() => null, (e: unknown) => e);
		assert(refused instanceof BridgeDisconnectedError);
		assert.equal(refused.code, "AMBIGUOUS_EDITOR");
		assert.ok(refused.message.includes(project), refused.message);
		assert.match(refused.message, /never switches projects/);
		noProbe.destroy();

		const call = waiting.callTool("manage_scene");
		await sleep(500);
		await ours.start();
		assert.deepEqual(await call, { answeredBy: "ours" });
		assert.equal(lane.hellos, 0, "the lane editor was never dialled");
	} finally {
		noProbe.destroy();
		waiting.destroy();
		await ours.stop();
		await lane.stop();
	}
});

test("when the bound editor exits, calls fail with EDITOR_EXITED instead of moving to another project's editor", async () => {
	const project = unityProjectDir("SpaceGame");
	const ours = new FakeEditor(project, answerAll("ours"));
	const lane = new FakeEditor(path.join(os.tmpdir(), `lane-${crypto.randomUUID()}`), answerAll("lane"));
	await ours.start();
	const alive = { value: true };
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project, maxReconnectDelay: 50, isProcessAlive: () => alive.value });
	try {
		await bridge.connect();
		await lane.start();
		alive.value = false;
		const exited = new Promise((resolve) => bridge.once("editor_exited", resolve));
		await ours.stop();
		await exited;
		const error = await bridge.callTool("manage_scene").then(() => null, (e: unknown) => e);
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "EDITOR_EXITED");
		assert.ok(error.message.includes(`stays on ${ours.projectPath}`), error.message);
		await sleep(300);
		assert.equal(lane.hellos, 0);
	} finally {
		bridge.destroy();
		await ours.stop();
		await lane.stop();
	}
});

test("a first-editor binding holds through a reload but is released once its editor exits: the next editor is adopted", async () => {
	const first = new FakeEditor(path.join(os.tmpdir(), `first-${crypto.randomUUID()}`), answerAll("first"));
	const next = new FakeEditor(path.join(os.tmpdir(), `next-${crypto.randomUUID()}`), answerAll("next"), 0, process.ppid);
	await first.start();
	const alive = { value: true };
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 50, isProcessAlive: () => alive.value });
	try {
		await bridge.connect();
		assert.deepEqual(bridge.projectScope, { project: first.projectPath, source: "first-editor" });
		await next.start();
		// A reload: the port file is gone but the process lives — the other project's editor is not dialled.
		await first.stop();
		await sleep(300);
		assert.equal(next.hellos, 0, "no switch while the first editor's process is alive");
		// The process exits: in-flight calls fail (never replayed), the guess is dropped, the next editor is adopted.
		alive.value = false;
		const exited = new Promise((resolve) => bridge.once("editor_exited", resolve));
		await exited;
		assert.equal(bridge.projectScope, null);
		// The move to another project is never silent: the first answer after it says so.
		const answer = await bridge.callTool("manage_scene") as Frame;
		assert.equal(answer.answeredBy, "next");
		const changed = answer.projectChanged as Frame;
		assert.equal(changed.from, first.projectPath);
		assert.equal(changed.to, next.projectPath);
		assert.deepEqual(await bridge.callTool("manage_scene"), { answeredBy: "next" }, "only the first answer carries it");
		assert.deepEqual(bridge.projectScope, { project: next.projectPath, source: "first-editor" });
		assert.equal(bridge.lastProjectChange?.to, next.projectPath, "unity_get_status keeps reporting it");
	} finally {
		bridge.destroy();
		await first.stop();
		await next.stop();
	}
});

test("a call cut off by the exit of a first-editor-bound editor is not told to relaunch it as if the bridge stayed", async () => {
	const first = new FakeEditor(path.join(os.tmpdir(), `first-${crypto.randomUUID()}`), (frame, reply) => {
		if (frame.type === "tool_call" && frame.tool !== "slow") reply({ id: frame.id, result: { answeredBy: "first" } });
	});
	await first.start();
	const alive = { value: true };
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 50, isProcessAlive: () => alive.value });
	try {
		await bridge.connect();
		const slow = bridge.callTool("slow").then(() => null, (e: unknown) => e);
		await sleep(100);
		alive.value = false;
		await first.stop();
		const error = await slow;
		assert(error instanceof BridgeDisconnectedError);
		assert.equal(error.code, "EDITOR_EXITED");
		assert.equal(error.retriable, false);
		assert.doesNotMatch(error.message, /relaunch with unity_open_project/);
		assert.match(error.message, /first editor it reached/);
		assert.match(String(error.hint), /projectChanged/);
		assert.match(String(error.hint), new RegExp(`UNITY_PROJECT_PATH=${first.projectPath.replace(/[\\^$.*+?()[\]{}|]/g, "\\$&")}`));
		const after = await bridge.callTool("manage_scene").then(() => null, (e: unknown) => e);
		assert(after instanceof BridgeDisconnectedError);
		assert.equal(after.code, "EDITOR_EXITED");
		assert.match(String(after.hint), /adopted/);
	} finally {
		bridge.destroy();
		await first.stop();
	}
});

test("a wait that runs out names the project the bridge waits for", async () => {
	const ours = new FakeEditor(path.join(os.tmpdir(), `SpaceGame-${crypto.randomUUID()}`), answerAll("ours"));
	await ours.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 100 });
	const absent = unityProjectDir("Absent");
	const fresh = bridgeWith({ projectPath: undefined, currentDirectory: absent, maxReconnectDelay: 100 });
	try {
		await bridge.connect();
		const dropped = new Promise((resolve) => bridge.once("disconnected", resolve));
		await ours.stop(); // a long reload: the process lives, no port file
		await dropped;
		const reload = await bridge.waitForConnection(300).then(() => null, (e: unknown) => e);
		assert(reload instanceof BridgeDisconnectedError);
		assert.equal(reload.code, "RECONNECT_TIMEOUT");
		assert.ok(reload.message.includes(`waiting for the editor for ${ours.projectPath}; other projects' editors are not used`), reload.message);
		const never = await fresh.waitForConnection(300).then(() => null, (e: unknown) => e);
		assert(never instanceof BridgeDisconnectedError);
		assert.equal(never.code, "NOT_CONNECTED");
		assert.ok(never.message.includes(`waiting for the editor for ${absent}`), never.message);
	} finally {
		bridge.destroy();
		fresh.destroy();
		await ours.stop();
	}
});

// ─── the host's workspace root over the first editor ───────────

test("a workspace root arriving after the first connect replaces the first-editor binding; the other project's editor is dropped, its in-flight call fails and is never re-sent", async () => {
	const other = new FakeEditor(path.join(os.tmpdir(), `Other-${crypto.randomUUID()}`), (frame, reply) => {
		if (frame.type === "tool_call" && frame.tool !== "slow") reply({ id: frame.id, result: { answeredBy: "other" } });
	});
	const rootProject = unityProjectDir("SpaceGame");
	const ours = new FakeEditor(rootProject, answerAll("ours"));
	await other.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 100 });
	try {
		// The background connect runs before initialize; the only live editor is another project's.
		await bridge.connect();
		assert.deepEqual(bridge.projectScope, { project: other.projectPath, source: "first-editor" });
		const inFlight = bridge.callTool("slow", {}).then(() => null, (e: unknown) => e);
		await sleep(100);
		await ours.start();
		// roots/list answers after initialize: the workspace is SpaceGame.
		bridge.setWorkspaceRoots([path.join(rootProject, "Assets")]);
		assert.deepEqual(bridge.projectScope, { project: rootProject, source: "workspace-root" });
		assert.equal(bridge.workspaceRootConflict, null);
		const lost = await inFlight;
		assert(lost instanceof BridgeDisconnectedError);
		assert.equal(lost.code, "CONNECTION_LOST");
		assert.ok(lost.message.includes(rootProject) && lost.message.includes(other.projectPath), lost.message);
		// The move is said once, on the first answer from the new project's editor.
		const first = await bridge.callTool("manage_scene", {}) as Frame;
		assert.equal(first.answeredBy, "ours");
		assert.deepEqual({ from: (first.projectChanged as Frame).from, to: (first.projectChanged as Frame).to }, { from: other.projectPath, to: rootProject });
		assert.match(String((first.projectChanged as Frame).reason), /workspace root/);
		assert.deepEqual(await bridge.callTool("manage_scene", {}), { answeredBy: "ours" });
		assert.equal(bridge.lastProjectChange?.to, rootProject);
		assert.equal(bridge.editorProject, rootProject);
		assert.equal(other.hellos, 1, "the other project's editor is not dialled again");
		assert.equal(ours.frames.filter((f) => f.tool === "slow").length, 0, "the in-flight call was not re-sent to the new project's editor");
		// A reload of the bound editor never falls back to the other one.
		await ours.stop();
		const call = bridge.callTool("manage_scene", {});
		await sleep(600);
		await ours.start();
		assert.deepEqual(await call, { answeredBy: "ours" });
		assert.equal(other.hellos, 1);
	} finally {
		bridge.destroy();
		await ours.stop();
		await other.stop();
	}
});

test("a workspace root naming the first editor's own project keeps the connection and only strengthens the binding", async () => {
	const project = unityProjectDir("SpaceGame");
	const ours = new FakeEditor(project, answerAll("ours"));
	await ours.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	try {
		await bridge.connect();
		bridge.setWorkspaceRoots([project]);
		assert.deepEqual(bridge.projectScope, { project, source: "workspace-root" });
		assert.equal(bridge.isConnected, true);
		assert.deepEqual(await bridge.callTool("manage_scene", {}), { answeredBy: "ours" });
		assert.equal(ours.hellos, 1);
	} finally {
		bridge.destroy();
		await ours.stop();
	}
});

test("a handshake to another project's editor still in flight when the workspace root binds is refused at its welcome", async () => {
	const other = new FakeEditor(path.join(os.tmpdir(), `Other-${crypto.randomUUID()}`), answerAll("other"), 400);
	const rootProject = unityProjectDir("SpaceGame");
	const ours = new FakeEditor(rootProject, answerAll("ours"));
	await other.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 100 });
	let connects = 0;
	bridge.on("connected", () => connects++);
	try {
		bridge.connectInBackground();
		await sleep(150);
		assert.equal(other.hellos, 1, "dialled before the roots arrived");
		bridge.setWorkspaceRoots([rootProject]);
		await ours.start();
		assert.deepEqual(await bridge.callTool("manage_scene", {}), { answeredBy: "ours" });
		assert.equal(connects, 1, "never counted as connected to the other project's editor");
		assert.equal(other.frames.filter((f) => f.type === "tool_call").length, 0);
		assert.deepEqual(bridge.projectScope, { project: rootProject, source: "workspace-root" });
	} finally {
		bridge.destroy();
		await ours.stop();
		await other.stop();
	}
});

test("a cwd binding outranks a workspace root of another project; status and doctor report the conflict", async () => {
	const cwdProject = unityProjectDir("SpaceGame");
	const rootProject = unityProjectDir("Other");
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: cwdProject });
	const none: UnityPresence = { state: "none", editors: [], helpers: [], workers: [] };
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => none });
	try {
		bridge.setWorkspaceRoots([rootProject]);
		assert.deepEqual(bridge.projectScope, { project: cwdProject, source: "cwd" });
		assert.deepEqual(bridge.workspaceRootConflict, { workspaceRootProject: rootProject, boundProject: cwdProject, boundSource: "cwd" });
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		const conflict = status.workspaceRootConflict as Frame;
		assert.equal(conflict.workspaceRootProject, rootProject);
		assert.equal(conflict.boundProject, cwdProject);
		assert.match(String(conflict.note), /UNITY_PROJECT_PATH/);
		const doctor = await tools.callTool("unity_doctor", {}) as { checks: Array<{ name: string; status: string; detail: string; fix?: string }> };
		const scope = doctor.checks.find((c) => c.name === "project-scope");
		assert.equal(scope?.status, "warn");
		assert.ok(scope.detail.includes(rootProject), scope.detail);
	} finally {
		bridge.destroy();
	}
});

test("zero-config is unchanged: with nothing identified yet, the only live editor is used", async () => {
	const only = new FakeEditor(path.join(os.tmpdir(), `only-${crypto.randomUUID()}`), answerAll("only"));
	await only.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	try {
		assert.equal(bridge.projectScope, null);
		assert.deepEqual(await bridge.callTool("manage_scene"), { answeredBy: "only" });
		assert.deepEqual(bridge.projectScope, { project: only.projectPath, source: "first-editor" });
	} finally {
		bridge.destroy();
		await only.stop();
	}
});

// ─── unity_job for another project's job ───────────────────────

test("unity_job for a job of another live project answers JOB_PROJECT_MISMATCH naming both projects", async () => {
	const lane = new FakeEditor(path.join(os.tmpdir(), `lane-${crypto.randomUUID()}`), (frame, reply) => {
		if (frame.type === "job_status" || frame.type === "job_cancel") reply({ id: frame.id, result: { error: `No job with id '${String(frame.jobId)}'.`, code: "JOB_NOT_FOUND", retryable: false } });
	});
	await lane.start();
	// SpaceGame's editor is live too (its port file) and holds the job (its Temp/UnityMCP status file).
	const spaceGame = path.join(os.tmpdir(), `SpaceGame-${crypto.randomUUID()}`);
	const jobId = "xrk-mvr7h32t-22549";
	fs.mkdirSync(path.dirname(jobStatusFilePath(spaceGame, jobId)), { recursive: true });
	fs.writeFileSync(jobStatusFilePath(spaceGame, jobId), JSON.stringify({ jobId, state: "running" }));
	fs.writeFileSync(portFileFor(spaceGame), JSON.stringify({ port: 1, token: "x", project: spaceGame, pid: process.pid }));
	const bridge = bridgeWith({ projectPath: lane.projectPath });
	const tools = createLocalToolRegistry(bridge);
	try {
		await bridge.connect();
		for (const action of ["status", "cancel"]) {
			const error = await tools.callTool("unity_job", { action, jobId }).then(() => null, (e: unknown) => e);
			assert(error instanceof LocalToolError, `${action}: ${String(error)}`);
			assert.equal(error.code, "JOB_PROJECT_MISMATCH");
			assert.equal(error.data.jobProject, spaceGame);
			assert.equal(error.data.editorProject, lane.projectPath);
			assert.ok(error.message.includes(spaceGame) && error.message.includes(lane.projectPath), error.message);
			assert.match(String(error.data.hint), /UNITY_PROJECT_PATH/);
		}
		// A job nobody holds stays JOB_NOT_FOUND, but says which editor answered.
		const missing = await tools.callTool("unity_job", { action: "status", jobId: "nobody-1" }) as Frame;
		assert.equal(missing.code, "JOB_NOT_FOUND");
		assert.equal(missing.editorProject, lane.projectPath);
	} finally {
		bridge.destroy();
		await lane.stop();
		fs.rmSync(portFileFor(spaceGame), { force: true });
	}
});

test("locateJobProject checks each project's Temp/UnityMCP status file once", () => {
	const seen: string[] = [];
	const found = locateJobProject("j-1", ["D:\\a", null, "D:\\A\\", "D:\\b"], (file) => (seen.push(file), file.includes(`${path.sep}b${path.sep}`) || file.startsWith("D:\\b")));
	assert.equal(found, "D:\\b");
	assert.equal(seen.length, 2, "D:\\a and its other spelling are one project");
});

test("jobStatusFilePath maps both path separators like the plugin's SafeName, so an id cannot leave Temp/UnityMCP", () => {
	const project = unityProjectDir("jobs");
	const jobId = "a\\..\\b/c:d";
	const file = jobStatusFilePath(project, jobId);
	assert.equal(path.basename(file), "job-a_.._b_c_d.json");
	assert.equal(path.dirname(file), path.join(project, "Temp", "UnityMCP"));
	fs.mkdirSync(path.dirname(file), { recursive: true });
	fs.writeFileSync(file, "{}");
	assert.equal(locateJobProject(jobId, [plainDir(), project]), project);
});

// ─── unity_get_status {projectPath} for another project ────────

test("unity_get_status {projectPath} of another project says the bridge still serves its own", async () => {
	const lane = new FakeEditor(path.join(os.tmpdir(), `lane-${crypto.randomUUID()}`), answerAll("lane"));
	await lane.start();
	const spaceGame = unityProjectDir("SpaceGame");
	fs.writeFileSync(portFileFor(spaceGame), JSON.stringify({ port: 52719, token: "x", project: spaceGame, pid: process.pid, state: "compiling" }));
	const bridge = bridgeWith({ projectPath: lane.projectPath });
	const none: UnityPresence = { state: "none", editors: [], helpers: [], workers: [] };
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => none });
	try {
		await bridge.connect();
		const mismatch = statusProjectMismatch(spaceGame, bridge, scanPortFiles());
		assert.ok(mismatch);
		assert.equal(mismatch.requestedProject, spaceGame);
		assert.equal(mismatch.bridgeProject, lane.projectPath);
		assert.equal(mismatch.bridgeProjectSource, "explicit");
		assert.equal(mismatch.bridgeConnected, true);
		assert.deepEqual(mismatch.requestedProjectEditor, { port: 52719, pid: process.pid, state: "compiling" });
		assert.match(String(mismatch.note), /only selects which install/);
		assert.equal(statusProjectMismatch(lane.projectPath, bridge, scanPortFiles()), null, "same project: nothing to report");

		const status = await tools.callTool("unity_get_status", { projectPath: spaceGame }) as Frame;
		assert.equal((status.projectMismatch as Frame).bridgeProject, lane.projectPath);
		// projectScope names the folder as it is on disk: an 8.3 temp path (CI runners) shows its long form.
		assert.deepEqual(status.projectScope, { project: resolvedProjectPath(lane.projectPath), source: "explicit" });
		const own = await tools.callTool("unity_get_status", { projectPath: lane.projectPath }) as Frame;
		assert.equal(own.projectMismatch, undefined);
	} finally {
		bridge.destroy();
		await lane.stop();
		fs.rmSync(portFileFor(spaceGame), { force: true });
	}
});

test("unity_get_status of a bound but disconnected server names its own project, not whichever editor is live", async () => {
	const project = unityProjectDir("SpaceGame");
	const lane = new FakeEditor(path.join(os.tmpdir(), `lane-${crypto.randomUUID()}`), answerAll("lane"));
	await lane.start();
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project });
	const none: UnityPresence = { state: "none", editors: [], helpers: [], workers: [] };
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => none });
	try {
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(status.bridgeConnected, false);
		assert.deepEqual(status.projectScope, { project, source: "cwd" });
		assert.equal(status.detectedProjectPath, project);
		assert.equal(lane.hellos, 0);
	} finally {
		bridge.destroy();
		await lane.stop();
	}
});

test("unity_get_status of a cwd-bound server with no port file still scans the bound project's sources", async () => {
	const project = unityProjectDir("SpaceGame");
	const stamp = (rel: string, ageSeconds: number) => {
		const full = path.join(project, rel);
		fs.mkdirSync(path.dirname(full), { recursive: true });
		fs.writeFileSync(full, "// x");
		const t = new Date(Date.now() - ageSeconds * 1000);
		fs.utimesSync(full, t, t);
	};
	stamp("Library/ScriptAssemblies/Assembly-CSharp.dll", 600);
	stamp("Assets/Game.cs", 5);
	// Safe Mode / startup: the editor process runs, but no port file and no bridge.
	const running: UnityPresence = { state: "running", editors: [{ pid: 4242, project }], helpers: [], workers: [] };
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => running });
	try {
		assert.equal(bridge.unityProjectPath, undefined, "no explicit scope: bound by its cwd only");
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		const freshness = status.sourceFreshness as Frame | undefined;
		assert.ok(freshness, "sourceFreshness is reported for the cwd-bound project");
		assert.equal(freshness.heuristic, true);
		assert.equal(freshness.possiblyStale, true);
	} finally {
		bridge.destroy();
	}
});

// ─── MCP: local tools right after initialize ───────────────────

test("the first-handshake wait counts only editors the bridge would dial, not another project's", async () => {
	const lane = new FakeEditor(path.join(os.tmpdir(), `lane-${crypto.randomUUID()}`), answerAll("lane"));
	await lane.start();
	const project = unityProjectDir("SpaceGame");
	const bound = bridgeWith({ projectPath: undefined, currentDirectory: project, maxReconnectDelay: 100 });
	const unscoped = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	let waits = 0;
	const wait = bound.waitForConnection.bind(bound);
	bound.waitForConnection = (ms: number) => (waits++, wait(ms));
	const none: UnityPresence = { state: "none", editors: [], helpers: [], workers: [] };
	const core = createUnityMcpCore({ bridge: bound, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined, editorPresence: async () => none });
	const session = core.createSession({ id: "no-wait", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "unity-call", version: "1" });
	try {
		assert.equal(bound.hasSelectableEditor(), false, "only another project's editor is live");
		assert.equal(unscoped.hasSelectableEditor(), true, "zero-config: the only live editor");
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const result = await client.callTool({ name: "unity_get_status", arguments: {} }) as { content: Array<{ text: string }> };
		const status = JSON.parse(result.content[0].text);
		assert.equal(status.bridgeConnected, false);
		assert.equal(waits, 0, "no first-handshake wait for an editor that is never dialled");
		assert.equal(lane.hellos, 0);
	} finally {
		await client.close();
		core.dispose();
		bound.destroy();
		unscoped.destroy();
		await lane.stop();
	}
});

test("over MCP, unity_get_status and unity_call {tool:'unity_job'} right after initialize wait for the first handshake", async () => {
	// The welcome lands well after the client's first call (the team's tools/unity-call.mjs calls at once).
	const editor = new FakeEditor(path.join(os.tmpdir(), `SpaceGame-${crypto.randomUUID()}`), answerAll("editor"), 700);
	await editor.start();
	const bridge = bridgeWith({ projectPath: editor.projectPath });
	const none: UnityPresence = { state: "none", editors: [], helpers: [], workers: [] };
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => editor.projectPath, editorPresence: async () => none });
	const session = core.createSession({ id: "first-handshake", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "unity-call", version: "1" });
	try {
		bridge.connectInBackground();
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const text = (r: unknown) => ((r as { content: Array<{ text: string }> }).content[0].text);
		const status = JSON.parse(text(await client.callTool({ name: "unity_get_status", arguments: {} })));
		assert.equal(status.bridgeConnected, true, "the status waited for the handshake instead of reporting a bridge that is a moment away");
		const job = JSON.parse(text(await client.callTool({ name: "unity_call", arguments: { tool: "unity_job", params: { action: "status", jobId: "j-1" } } })));
		assert.equal(job.state, "completed");
		assert.equal(job.answeredBy, "editor");
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
		await editor.stop();
	}
});
