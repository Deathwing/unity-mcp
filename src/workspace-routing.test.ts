// Editor calls from a task in SpaceGame went to a deleted
// Temp/unity-bridge-test project. Routing follows the calling task's
// workspace (the launcher hands the host's directory to the server), a
// binding whose folder is gone is dropped and said so, an unbound server
// never adopts an editor whose project is no folder on this machine, and
// every Unity answer names the editor it was routed to (routedTo).

import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { CompileNudgePolicy } from "./compile-nudge.js";
import { presenceVerdict, type UnityPresence } from "./editor-presence.js";
import { jobStatusFilePath } from "./job-fallback.js";
import { createLocalToolRegistry, disconnectedPortFileStatus, pipelineDepsFor, statusProjectMismatch } from "./local-tools.js";
import { createUnityMcpCore } from "./server-core.js";
import { hostWorkingDirectory, projectFolderState, scanPortFiles, UnityBridge, withRoutedTo, type ProjectFolderState, type UnityBridgeOptions } from "./unity-bridge.js";
import type { UnityWindowTarget } from "./unity-window.js";

type Frame = Record<string, unknown>;

const NO_EDITOR: UnityPresence = { state: "none", editors: [], helpers: [], workers: [] };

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

function plainDir(): string {
	const dir = path.join(os.tmpdir(), `plain-${crypto.randomUUID()}`);
	fs.mkdirSync(dir, { recursive: true });
	return dir;
}

/** A path in the test temp dir that does not exist (a deleted project, or a synthetic editor's). */
function missingDir(name: string): string {
	return path.join(os.tmpdir(), `${name}-${crypto.randomUUID()}`);
}

async function closedPort(): Promise<number> {
	const server = net.createServer();
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	const port = (server.address() as net.AddressInfo).port;
	await new Promise<void>((resolve) => server.close(() => resolve()));
	return port;
}

/** Never the default 52719: an unscoped bridge without a port file dials its port, and a real editor may hold it. */
const CLOSED_PORT = await closedPort();

interface FakeOptions {
	/** What the welcome says the project is (undefined: the port file's; null: none). */
	welcomeProject?: string | null;
	/** The port file's JSON (without port); default {token, project, pid, state}. */
	portFile?: Frame;
	/** Holds the welcome back this long: a handshake still in flight. */
	welcomeDelayMs?: number;
	onFrame?: (frame: Frame, reply: (msg: Frame) => void) => void;
}

class FakeEditor {
	readonly portFile: string;
	readonly frames: Frame[] = [];
	port = 0;
	private server: net.Server | null = null;
	private readonly sockets = new Set<net.Socket>();

	constructor(readonly projectPath: string, private readonly options: FakeOptions = {}) {
		this.portFile = portFileFor(projectPath);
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
						const named = this.options.welcomeProject === undefined ? this.projectPath : this.options.welcomeProject;
						const welcome = () => reply({ type: "welcome", toolsHash: "t", tools: [], ...(named !== null && { project: named }) });
						if (this.options.welcomeDelayMs) setTimeout(welcome, this.options.welcomeDelayMs);
						else welcome();
					} else if (this.options.onFrame) {
						this.options.onFrame(frame, reply);
					} else if (frame.type === "tool_call") {
						reply({ id: frame.id, result: { answeredBy: path.basename(this.projectPath) } });
					}
				}
			});
		});
		await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
		this.server = server;
		this.port = (server.address() as net.AddressInfo).port;
		fs.writeFileSync(this.portFile, JSON.stringify({ port: this.port, ...(this.options.portFile ?? { token: "t", project: this.projectPath, pid: process.pid, state: "ready" }) }));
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

	toolCalls(tool: string): number {
		return this.frames.filter((f) => f.type === "tool_call" && f.tool === tool).length;
	}
}

function bridgeWith(options: UnityBridgeOptions): UnityBridge {
	const bridge = new UnityBridge({ heartbeatInterval: 60_000, maxReconnectDelay: 50, isProcessAlive: () => true, port: CLOSED_PORT, ...options });
	bridge.on("error", () => undefined);
	return bridge;
}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

// ─── (a) the calling task's workspace ──────────────────────────

test("the host's directory from the launcher (UNITY_MCP_LAUNCH_CWD) is the working directory; anything unusable falls back to process.cwd()", () => {
	const project = unityProjectDir("SpaceGame");
	const cwd = () => "C:\\fallback";
	assert.equal(hostWorkingDirectory({ UNITY_MCP_LAUNCH_CWD: project }, cwd), project);
	assert.equal(hostWorkingDirectory({ UNITY_MCP_LAUNCH_CWD: `  ${project}  ` }, cwd), project);
	assert.equal(hostWorkingDirectory({ UNITY_MCP_LAUNCH_CWD: "SpaceGame" }, cwd), "C:\\fallback", "a relative path says nothing");
	assert.equal(hostWorkingDirectory({ UNITY_MCP_LAUNCH_CWD: missingDir("gone") }, cwd), "C:\\fallback");
	assert.equal(hostWorkingDirectory({}, cwd), "C:\\fallback");
});

test("a server the launcher started in a Unity project's folder is bound to it before any handshake, and never adopts another project's editor first", async () => {
	const project = unityProjectDir("SpaceGame");
	const other = new FakeEditor(unityProjectDir("unity-bridge-test"));
	const ours = new FakeEditor(project);
	// Codex: the server runs in the chat's project folder and gets no MCP roots; the launcher passes
	// that folder on and server.ts hands it to the bridge, as here.
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: hostWorkingDirectory({ UNITY_MCP_LAUNCH_CWD: path.join(project, "Assets") }) });
	try {
		assert.deepEqual(bridge.projectScope, { project, source: "cwd" });
		await other.start();
		await assert.rejects(bridge.waitForConnection(400));
		assert.equal(other.hellos, 0, "the only live editor is another project's: never dialled");
		await ours.start();
		await bridge.waitForConnection(3_000);
		assert.deepEqual(await bridge.callTool("manage_scene", {}), { answeredBy: path.basename(project) });
		assert.deepEqual(bridge.routedTo, { project, port: ours.port, pid: process.pid });
	} finally {
		bridge.destroy();
		await other.stop();
		await ours.stop();
	}
});

test("an inherited UNITY_MCP_LAUNCH_CWD binds nothing: only server.ts reads it, under the launcher, and removes it from its environment", () => {
	const elsewhere = unityProjectDir("HostOfAnotherServer");
	const saved = process.env.UNITY_MCP_LAUNCH_CWD;
	// What a CLI, a direct-start server or an editor's IDE would see if a launcher-started server leaked it.
	process.env.UNITY_MCP_LAUNCH_CWD = elsewhere;
	try {
		const bridge = new UnityBridge({ projectPath: undefined, heartbeatInterval: 60_000, port: CLOSED_PORT });
		try {
			assert.equal(bridge.projectScope, null, "the bridge uses its own cwd (this package folder, no Unity project), not the variable");
		} finally {
			bridge.destroy();
		}
	} finally {
		if (saved === undefined) delete process.env.UNITY_MCP_LAUNCH_CWD;
		else process.env.UNITY_MCP_LAUNCH_CWD = saved;
	}
	// server.ts: read only together with the launcher's pid marker, deleted before anything starts.
	const server = fs.readFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), "server.ts"), "utf8");
	assert.match(server, /const launchCwd = underLauncher \? process\.env\[LAUNCH_CWD_ENV\] : undefined;\s*delete process\.env\[LAUNCH_CWD_ENV\];/);
	assert.match(server, /currentDirectory: hostWorkingDirectory\(\{ \[LAUNCH_CWD_ENV\]: launchCwd \}\)/);
});

// ─── (b) stale / deleted projects ──────────────────────────────

test("an unbound server never dials an editor whose port file names a missing project, and refuses one whose welcome does", async () => {
	const ghost = new FakeEditor(missingDir("unity-bridge-test"));
	const anonymous = new FakeEditor(missingDir("anonymous"), { welcomeProject: missingDir("unity-bridge-test"), portFile: { token: "t", pid: process.pid } });
	const real = new FakeEditor(unityProjectDir("SpaceGame"));
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		await ghost.start();
		await assert.rejects(bridge.waitForConnection(400));
		assert.equal(ghost.hellos, 0, "its project folder does not exist: not a candidate");
		assert.equal(bridge.hasSelectableEditor(), false);
		await ghost.stop();

		// A port file naming no project, whose welcome names a folder that does not exist.
		await anonymous.start();
		await assert.rejects(bridge.waitForConnection(400));
		assert.equal(anonymous.hellos, 1, "dialled once, refused at its welcome, then skipped");
		assert.equal(bridge.refusedEditor?.kind, "missing_project");
		assert.match(String(bridge.refusedEditor?.message), /not a Unity project folder on this machine/);
		assert.equal(bridge.projectScope, null, "nothing adopted");

		await real.start();
		await bridge.waitForConnection(3_000);
		assert.deepEqual(bridge.projectScope, { project: real.projectPath, source: "first-editor" });
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.deepEqual((status.connectedEditor as Frame).project, real.projectPath);
		assert.equal(anonymous.hellos, 1);
	} finally {
		bridge.destroy();
		await ghost.stop();
		await anonymous.stop();
		await real.stop();
	}
});

test("a first-editor binding whose folder is deleted is dropped and NOT replaced by whichever editor is live: calls fail unsent until the scope is set again", async () => {
	const first = new FakeEditor(unityProjectDir("unity-bridge-test"));
	const ours = new FakeEditor(unityProjectDir("SpaceGame"));
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		await first.start();
		await bridge.connect();
		assert.deepEqual(bridge.projectScope, { project: first.projectPath, source: "first-editor" });
		await ours.start();
		// The disposable project is removed while its (fake) editor still answers; the user's editor is live.
		fs.rmSync(first.projectPath, { recursive: true, force: true });
		await assert.rejects(bridge.callTool("manage_scene", {}), (err: Error & { code?: string; retriable?: boolean; released?: Frame; candidates?: Frame[] }) => {
			assert.equal(err.code, "PROJECT_SCOPE_RELEASED");
			assert.equal(err.retriable, true, "nothing was sent");
			assert.deepEqual(err.released, { project: first.projectPath, reason: "project_missing" });
			assert.deepEqual(err.candidates?.map((c) => c.project), [ours.projectPath], "the live editors are named, not used");
			return true;
		});
		await assert.rejects(bridge.callTool("manage_scene", {}), /NOT sent/, "it keeps refusing: no adoption on a later call either");
		await assert.rejects(bridge.waitForConnection(300), /PROJECT_SCOPE_RELEASED|NOT sent/);
		assert.equal(first.toolCalls("manage_scene"), 0, "no call went to the deleted project's editor");
		assert.equal(ours.toolCalls("manage_scene"), 0, "nor to the other project's editor");
		assert.equal(ours.hellos, 0, "the other project's editor was never even dialled");
		assert.equal(first.hellos, 1, "the deleted project's editor is never dialled again");
		const release = bridge.scopeRelease;
		assert.deepEqual([release?.project, release?.source, release?.reason, release?.replacedBy], [first.projectPath, "first-editor", "project_missing", undefined]);
		assert.deepEqual(bridge.routedTo, { project: null, port: null, pid: null, released: { project: first.projectPath, reason: "project_missing" } });
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal((status.scopeReleased as Frame).reason, "project_missing");
		assert.equal(status.scopeHeld, true);
		assert.match(String(status.projectScopeProblem), /PROJECT_SCOPE_RELEASED/);
		assert.equal(status.projectScope, undefined);
		// A job status while held: not terminal (it may run on), but it needs action, not waiting.
		const job = await tools.callTool("unity_job", { action: "status", jobId: "j-1" }) as Frame;
		assert.deepEqual([job.state, job.terminal, job.code, job.actionRequired], ["unreachable", false, "PROJECT_SCOPE_RELEASED", true]);
		assert.match(String(job.hint), /UNITY_PROJECT_PATH/);

		// The workspace root names the user's project: the hold ends, the move is reported once.
		bridge.setWorkspaceRoots([ours.projectPath]);
		const answer = await bridge.callTool("manage_scene", {}) as Frame;
		assert.equal(answer.answeredBy, path.basename(ours.projectPath));
		assert.deepEqual([(answer.projectChanged as Frame).from, (answer.projectChanged as Frame).to], [first.projectPath, ours.projectPath]);
		assert.deepEqual(bridge.scopeRelease?.replacedBy, { project: ours.projectPath, source: "workspace-root" });
		const after = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(after.scopeHeld, undefined);
		assert.deepEqual(after.projectScope, { project: ours.projectPath, source: "workspace-root" });
	} finally {
		bridge.destroy();
		await first.stop();
		await ours.stop();
	}
});

test("when the bound project goes, the workspace root's Unity project takes over at once, and the move is reported", async () => {
	const first = new FakeEditor(unityProjectDir("Scratch"));
	const rootProject = unityProjectDir("SpaceGame");
	const ours = new FakeEditor(rootProject);
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	try {
		await first.start();
		await bridge.connect();
		await ours.start();
		// Two Unity projects in the workspace: neither replaces the first-editor guess.
		bridge.setWorkspaceRoots([first.projectPath, rootProject]);
		assert.equal(bridge.projectScope?.source, "first-editor");
		fs.rmSync(path.join(first.projectPath, "ProjectSettings"), { recursive: true, force: true });
		const release = bridge.checkBoundProject();
		assert.equal(release?.reason, "not_unity_project", "the folder is there, but no Unity project any more");
		assert.deepEqual(release?.replacedBy, { project: rootProject, source: "workspace-root" });
		assert.deepEqual(bridge.projectScope, { project: rootProject, source: "workspace-root" });
		assert.equal(bridge.checkBoundProject(), null, "released once");
		const answer = await bridge.callTool("manage_scene", {}) as Frame;
		assert.equal(answer.answeredBy, path.basename(rootProject));
		assert.deepEqual([(answer.projectChanged as Frame).from, (answer.projectChanged as Frame).to], [first.projectPath, rootProject]);
		assert.equal(first.toolCalls("manage_scene"), 0);
	} finally {
		bridge.destroy();
		await first.stop();
		await ours.stop();
	}
});

test("a cwd binding whose folder is gone leaves the server unbound, and Unity answers say where calls go (routedTo.released)", async () => {
	const project = unityProjectDir("SpaceGame");
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project, reconnectGrace: 300, editorPresence: async () => NO_EDITOR });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		assert.deepEqual(bridge.routedTo, { project, port: null, pid: null });
		fs.rmSync(project, { recursive: true, force: true });
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(status.projectScope, undefined, "no binding is reported once its folder is gone");
		const released = status.scopeReleased as Frame;
		assert.deepEqual([released.project, released.source, released.reason], [project, "cwd", "project_missing"]);
		assert.deepEqual(bridge.routedTo, { project: null, port: null, pid: null, released: { project, reason: "project_missing" } });
		await assert.rejects(bridge.callTool("manage_scene", {}), (err: Error & { code?: string }) => err.code === "PROJECT_SCOPE_RELEASED");

		// The folder comes back (a remount, a rename undone): the cwd binds again before anything else could be adopted.
		fs.mkdirSync(path.join(project, "Assets"), { recursive: true });
		fs.mkdirSync(path.join(project, "ProjectSettings"), { recursive: true });
		const back = await tools.callTool("unity_get_status", {}) as Frame;
		assert.deepEqual(back.projectScope, { project, source: "cwd" });
		assert.equal(back.scopeHeld, undefined);
		assert.equal(back.scopeReleased, undefined, "back on the released project: no release left to report");
		assert.equal(bridge.scopeRelease, null);
		assert.deepEqual(bridge.routedTo, { project, port: null, pid: null });
		assert.equal(bridge.lastProjectChange, null, "the same project again is no move");
	} finally {
		bridge.destroy();
	}
});

test("a bound folder that only cannot be checked (EACCES / EPERM) keeps its binding, and status says so", async () => {
	const project = unityProjectDir("Sandboxed");
	let state: ProjectFolderState = "unity_project";
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project, projectFolder: () => state });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		state = "unverifiable";
		assert.equal(bridge.checkBoundProject(), null);
		assert.deepEqual(bridge.projectScope, { project, source: "cwd" });
		assert.equal(bridge.boundProjectOnDisk, null);
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.match(String(status.projectScopeProblem), /could not be checked .*stays bound/);
		assert.equal(status.scopeReleased, undefined);
		state = "missing";
		assert.equal(bridge.checkBoundProject()?.reason, "project_missing", "a real ENOENT still releases it");
	} finally {
		bridge.destroy();
	}
});

test("projectFolderState tells a missing folder from one that is no Unity project", () => {
	const project = unityProjectDir("States");
	assert.equal(projectFolderState(project), "unity_project");
	assert.equal(projectFolderState(missingDir("gone")), "missing");
	assert.equal(projectFolderState(path.join(project, "Assets", "nested", "deeper")), "missing", "ENOENT below an existing folder");
	const file = path.join(project, "Assets", "file.txt");
	fs.writeFileSync(file, "x");
	assert.equal(projectFolderState(path.join(file, "below")), "missing", "ENOTDIR");
	assert.equal(projectFolderState(file), "not_unity_project");
	assert.equal(projectFolderState(plainDir()), "not_unity_project");
});

test("an explicit UNITY_PROJECT_PATH is never dropped for a missing folder; unity_get_status names the problem", async () => {
	const missing = missingDir("Typo");
	const bridge = bridgeWith({ projectPath: missing });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		assert.equal(bridge.checkBoundProject(), null);
		assert.deepEqual(bridge.projectScope, { project: missing, source: "explicit" });
		assert.equal(bridge.boundProjectOnDisk, false);
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.match(String(status.projectScopeProblem), /UNITY_PROJECT_PATH names .*Typo-.*not a Unity project folder on this machine/);
		assert.equal(status.scopeReleased, undefined);
	} finally {
		bridge.destroy();
	}
});

test("a remote editor's paths are not checked on this machine", () => {
	const bridge = new UnityBridge({ host: "10.0.0.7", projectPath: undefined, currentDirectory: plainDir(), heartbeatInterval: 60_000 });
	try {
		assert.equal(bridge.boundProjectOnDisk, null);
		assert.equal(bridge.isUnusablePortFile({ port: 1, pid: process.pid, project: missingDir("remote") }), false);
	} finally {
		bridge.destroy();
	}
});

test("over MCP: a held server's refusal is an unsent PROJECT_SCOPE_RELEASED envelope with released and routedTo; unity_job errors name the editor too", async () => {
	const project = unityProjectDir("Scratch");
	const other = new FakeEditor(unityProjectDir("SpaceGame"));
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project, reconnectGrace: 300, editorPresence: async () => NO_EDITOR });
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined, editorPresence: async () => NO_EDITOR });
	const session = core.createSession({ id: "held", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "codex-mcp-client", version: "1" });
	const call = async (name: string, args: Frame) => {
		const result = await client.callTool({ name, arguments: args }) as { content: Array<{ text: string }>; isError?: boolean };
		return { body: JSON.parse(result.content[0].text) as Frame, isError: result.isError === true };
	};
	try {
		await other.start();
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		fs.rmSync(project, { recursive: true, force: true });
		const refused = await call("unity_call", { tool: "manage_scene", params: {} });
		assert.equal(refused.isError, true);
		assert.deepEqual([refused.body.code, refused.body.transmitted, refused.body.resultKnown], ["PROJECT_SCOPE_RELEASED", false, true]);
		assert.deepEqual(refused.body.released, { project, reason: "project_missing" });
		assert.deepEqual(refused.body.routedTo, { project: null, port: null, pid: null, released: { project, reason: "project_missing" } });
		assert.match(String(refused.body.hint), /Nothing was sent/);
		assert.equal(other.toolCalls("manage_scene"), 0);
		assert.equal(other.hellos, 0);

		const noJobId = await call("unity_job", { action: "status" });
		assert.equal(noJobId.isError, true);
		assert.equal(noJobId.body.code, "LOCAL_TOOL_ERROR");
		assert.deepEqual(noJobId.body.routedTo, { project: null, port: null, pid: null, released: { project, reason: "project_missing" } });
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
		await other.stop();
	}
});

test("over MCP: a cut run_command result keeps its report ahead of `result`, and a job answer about it repeats it at its own top", async () => {
	const project = unityProjectDir("SpaceGame");
	const cut = {
		success: true,
		resultTruncated: true,
		resultNote: "PARTIAL result: the inline copy was cut to fit the response ($: 1000 of 1852 entries kept (max elements)).",
		resultTruncations: [{ path: "$", reason: "max elements", kept: 1000, originalCount: 1852, omitted: 852 }],
		resultPath: "C:/p/Library/UnityMCP/run-command-results/x.json",
		result: [...Array.from({ length: 1000 }, (_, i) => `Assets/A${i}.prefab`), { $truncated: "max elements", kept: 1000, originalCount: 1852, omitted: 852 }],
	};
	const editor = new FakeEditor(project, {
		onFrame: (frame, reply) => {
			if (frame.type === "tool_call") reply({ id: frame.id, result: cut });
			else if (frame.type === "job_status") reply({ id: frame.id, result: { jobId: frame.jobId, tool: "run_command", state: "completed", terminal: true, result: cut } });
		},
	});
	await editor.start();
	const bridge = bridgeWith({ projectPath: project, reconnectGrace: 300, editorPresence: async () => NO_EDITOR });
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => project, editorPresence: async () => NO_EDITOR });
	const session = core.createSession({ id: "report", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "codex-mcp-client", version: "1" });
	const text = async (name: string, args: Frame) => ((await client.callTool({ name, arguments: args })) as { content: Array<{ text: string }> }).content[0].text;
	try {
		await bridge.connect();
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const direct = await text("unity_call", { tool: "run_command", params: { code: "x" } });
		for (const key of ["resultTruncated", "resultNote", "resultTruncations"]) {
			assert.ok(direct.indexOf(`"${key}"`) < direct.indexOf("\"result\":"), `${key} comes before the data in the text an agent reads`);
		}
		for (const action of ["status", "wait"]) {
			const job = await text("unity_job", { action, jobId: "j-cut" });
			const parsed = JSON.parse(job) as Frame;
			assert.deepEqual([parsed.state, parsed.terminal, parsed.resultTruncated, parsed.resultPath], ["completed", true, true, cut.resultPath], action);
			assert.equal(parsed.resultNote, cut.resultNote);
			assert.ok(job.indexOf("\"resultTruncated\"") < job.indexOf("\"result\":"), `${action}: the envelope says it before the nested result`);
			assert.equal(((parsed.result as Frame).result as unknown[]).length, 1001, "the nested response is unchanged");
		}
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
		await editor.stop();
	}
});

// ─── (c) every Unity answer names its editor ──────────────────

test("routedTo goes on JSON object answers only", () => {
	const routedTo = { project: "D:/work/Game", port: 52719, pid: 33416 };
	assert.deepEqual(withRoutedTo({ ok: true }, routedTo), { ok: true, routedTo });
	// First, ahead of a long `result` (like the truncation report), and never the answer's own.
	assert.deepEqual(Object.keys(withRoutedTo({ ok: true, result: [1], routedTo: "not ours" }, routedTo)), ["routedTo", "ok", "result"]);
	assert.deepEqual(withRoutedTo({ routedTo: "not ours" }, routedTo), { routedTo });
	assert.equal(withRoutedTo("plain", routedTo), "plain");
	assert.deepEqual(withRoutedTo([1, 2], routedTo), [1, 2]);
	assert.equal(withRoutedTo(null, routedTo), null);
	assert.equal(withRoutedTo(7, routedTo), 7);
});

test("over MCP every Unity tool answer — result, failed result, error frame, bridge error — carries routedTo; detached submissions are job answers", async () => {
	const project = unityProjectDir("SpaceGame");
	const editor = new FakeEditor(project, {
		onFrame: (frame, reply) => {
			if (frame.type === "job_status") reply({ id: frame.id, error: "job registry threw", code: "TOOL_EXCEPTION" });
			if (frame.type !== "tool_call") return;
			const params = (frame.params ?? {}) as Frame;
			if (frame.detach === true || params.detach === true) reply({ id: frame.id, result: { jobId: frame.id, tool: frame.tool, state: "queued" } });
			else if (frame.tool === "obj") reply({ id: frame.id, result: { ok: true } });
			else if (frame.tool === "str") reply({ id: frame.id, result: "plain text" });
			else if (frame.tool === "arr") reply({ id: frame.id, result: [1, 2] });
			else if (frame.tool === "failed") reply({ id: frame.id, result: { success: false, error: "boom", code: "TOOL_X" } });
			else reply({ id: frame.id, error: "bad args", code: "INVALID_ARGS", retryable: false });
		},
	});
	await editor.start();
	const bridge = bridgeWith({ projectPath: project, reconnectGrace: 300, editorPresence: async () => NO_EDITOR });
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => project, editorPresence: async () => NO_EDITOR });
	const session = core.createSession({ id: "routed", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "codex-mcp-client", version: "1" });
	const call = async (tool: string, extra: Frame = {}) => {
		const result = await client.callTool({ name: "unity_call", arguments: { tool, ...extra } }) as { content: Array<{ text: string }>; isError?: boolean };
		return { text: result.content[0].text, isError: result.isError === true };
	};
	try {
		await bridge.connect();
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const where = { project, port: editor.port, pid: process.pid };

		const obj = await call("obj");
		assert.deepEqual(JSON.parse(obj.text), { ok: true, routedTo: where });
		assert.equal((await call("str")).text, "plain text", "a non-object answer is unchanged");
		assert.deepEqual(JSON.parse((await call("arr")).text), [1, 2]);
		const failed = await call("failed");
		assert.equal(failed.isError, true);
		assert.deepEqual(JSON.parse(failed.text).routedTo, where);
		const thrown = await call("bad");
		assert.equal(thrown.isError, true);
		assert.deepEqual([JSON.parse(thrown.text).code, JSON.parse(thrown.text).routedTo], ["INVALID_ARGS", where]);

		// A detached submission — frame or params — is a job answer with next.
		for (const extra of [{ detach: true }, { params: { detach: true } }]) {
			const ack = JSON.parse((await call("obj", extra)).text);
			assert.deepEqual([ack.state, ack.terminal, ack.next?.tool, ack.next?.action, ack.next?.jobId], ["queued", false, "unity_job", "wait", ack.jobId]);
			assert.deepEqual(ack.routedTo, where);
			assert.equal(bridge.knownJob(ack.jobId)?.lastState, "queued", "the server's job ledger saw the submission");
		}

		// A plugin error frame to unity_job names the editor too.
		const jobError = await client.callTool({ name: "unity_job", arguments: { action: "status", jobId: "j-x" } }) as { content: Array<{ text: string }>; isError?: boolean };
		assert.equal(jobError.isError, true);
		assert.deepEqual([JSON.parse(jobError.content[0].text).code, JSON.parse(jobError.content[0].text).routedTo], ["TOOL_EXCEPTION", where]);

		// Nothing reachable: the envelope still names the project the call was for.
		await editor.stop();
		await sleep(50);
		const down = await call("obj");
		assert.equal(down.isError, true);
		assert.deepEqual(JSON.parse(down.text).routedTo, { project, port: null, pid: null });
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
		await editor.stop();
	}
});

// ─── (d) second review round ───────────────────────────────────

const RUNNING = (pids: number[]): UnityPresence => ({ state: "running", editors: pids.map((pid) => ({ pid, project: null })), helpers: [], workers: [] });

test("while held, unity_get_status borrows no other project's editor state, dialog or log, and says nothing will connect", async () => {
	const first = new FakeEditor(unityProjectDir("unity-bridge-test"));
	const otherProject = unityProjectDir("SpaceGame");
	const other = new FakeEditor(otherProject, {
		portFile: { token: "t", project: otherProject, pid: process.pid, state: "blocked_by_dialog", blocked: "Scene(s) Have Been Modified: Save?", blockedAnswerable: true },
	});
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => RUNNING([process.pid]) });
	try {
		await first.start();
		await bridge.connect();
		await other.start();
		fs.rmSync(first.projectPath, { recursive: true, force: true });
		await assert.rejects(bridge.callTool("manage_scene", {}), (err: Error & { code?: string }) => err.code === "PROJECT_SCOPE_RELEASED");
		const status = await tools.callTool("unity_get_status", {}) as Frame;
		assert.equal(status.scopeHeld, true);
		assert.equal(status.editorState, undefined, "the other project's state is not this server's");
		assert.equal(status.editorBlocked, undefined, "nor its dialog");
		assert.match(String(status.status), /^Held: .*uses NO editor/);
		assert.ok(!/connect within seconds|BLOCKED/.test(String(status.status)), String(status.status));
		assert.ok((status.livePortFiles as Frame[]).some((f) => f.project === other.projectPath), "the live editors are listed, not used");
		assert.equal(other.hellos, 0);
	} finally {
		bridge.destroy();
		await first.stop();
		await other.stop();
	}
});

test("pipeline:* never resolves another project while held (it bypasses the bridge, so the hold is checked there too)", async () => {
	const first = new FakeEditor(unityProjectDir("unity-bridge-test"));
	const other = new FakeEditor(unityProjectDir("OtherWithPipeline"));
	const ghost = new FakeEditor(missingDir("ghost"));
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const deps = pipelineDepsFor(bridge);
	try {
		await ghost.start();
		await other.start();
		assert.equal(deps.resolveProjectPath(), other.projectPath, "unbound: the sole usable live editor's project (a missing project's file does not count)");
		await other.stop();
		await first.start();
		await bridge.connect();
		await other.start();
		assert.equal(deps.resolveProjectPath(), first.projectPath, "bound: its own project");
		fs.rmSync(first.projectPath, { recursive: true, force: true });
		assert.equal(deps.resolveProjectPath(), undefined, "the release is noticed here, and while held no project is used");
		assert.ok(bridge.scopeReleasedHold);
	} finally {
		bridge.destroy();
		await first.stop();
		await other.stop();
		await ghost.stop();
	}
});

test("the PROJECT_SCOPE_RELEASED hint promises a comeback only for a cwd / root binding (nothing names a first editor's folder)", async () => {
	const first = new FakeEditor(unityProjectDir("FirstEd"));
	const firstBridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const cwdProject = unityProjectDir("CwdProject");
	const cwdBridge = bridgeWith({ projectPath: undefined, currentDirectory: cwdProject });
	try {
		await first.start();
		await firstBridge.connect();
		const away = `${first.projectPath}-away`;
		fs.renameSync(first.projectPath, away);
		await assert.rejects(firstBridge.callTool("manage_scene", {}), (err: Error & { hint?: string }) => {
			assert.ok(!String(err.hint).includes("if it comes back"), String(err.hint));
			return true;
		});
		fs.renameSync(away, first.projectPath);
		await assert.rejects(firstBridge.callTool("manage_scene", {}), (err: Error & { code?: string }) => err.code === "PROJECT_SCOPE_RELEASED", "and indeed it stays held");

		fs.rmSync(cwdProject, { recursive: true, force: true });
		await assert.rejects(cwdBridge.callTool("manage_scene", {}), (err: Error & { hint?: string }) => {
			assert.match(String(err.hint), new RegExp(`so does ${cwdProject.replace(/[\\^$.*+?()[\]{}|]/g, "\\$&")} if it comes back`));
			return true;
		});
	} finally {
		firstBridge.destroy();
		cwdBridge.destroy();
		await first.stop();
	}
});

test("a cwd binding the workspace root replaced while its folder was gone takes the binding back once the folder returns", async () => {
	const cwdProject = unityProjectDir("CwdA");
	const rootProject = unityProjectDir("RootR");
	const a = new FakeEditor(cwdProject);
	const r = new FakeEditor(rootProject);
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: cwdProject });
	try {
		await a.start();
		await r.start();
		bridge.setWorkspaceRoots([rootProject]);
		assert.deepEqual(bridge.projectScope, { project: cwdProject, source: "cwd" });
		await bridge.connect();
		const away = `${cwdProject}-away`;
		fs.renameSync(cwdProject, away);
		const moved = await bridge.callTool("manage_scene", {}) as Frame;
		assert.equal(moved.answeredBy, path.basename(rootProject));
		assert.deepEqual(bridge.projectScope, { project: rootProject, source: "workspace-root" });
		fs.renameSync(away, cwdProject);
		const back = await bridge.callTool("manage_scene", {}) as Frame;
		assert.equal(back.answeredBy, path.basename(cwdProject), "the next call goes to the cwd's project again");
		assert.deepEqual([(back.projectChanged as Frame).from, (back.projectChanged as Frame).to], [rootProject, cwdProject]);
		assert.deepEqual(bridge.projectScope, { project: cwdProject, source: "cwd" });
		assert.equal(bridge.scopeRelease, null, "the binding is back on the released project: projectChanged reports the move, no release is left");
		assert.ok(Object.keys(back).indexOf("projectChanged") < Object.keys(back).indexOf("answeredBy"), "projectChanged leads the answer");
	} finally {
		bridge.destroy();
		await a.stop();
		await r.stop();
	}
});

test("a cwd reached through a junction / symlink finds the editor that names the real folder", async (t) => {
	const real = unityProjectDir("RealProj");
	const link = path.join(os.tmpdir(), `link-${crypto.randomUUID()}`);
	try {
		fs.symlinkSync(real, link, process.platform === "win32" ? "junction" : "dir");
	} catch (err) {
		t.skip(`cannot create a link here: ${(err as Error).message}`);
		return;
	}
	const editor = new FakeEditor(real);
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: hostWorkingDirectory({ UNITY_MCP_LAUNCH_CWD: link }) });
	try {
		await editor.start();
		assert.deepEqual(bridge.projectScope, { project: link, source: "cwd" });
		assert.deepEqual(await bridge.callTool("manage_scene", {}), { answeredBy: path.basename(real) });
		assert.equal(editor.hellos, 1);
	} finally {
		bridge.destroy();
		await editor.stop();
		fs.rmSync(link, { recursive: true, force: true });
	}
});

test("a call cut off because the binding moved on names the editor it ran in (routedTo), not the new scope", async () => {
	const firstProject = unityProjectDir("FirstA");
	const rootProject = unityProjectDir("RootR");
	const first = new FakeEditor(firstProject, {
		onFrame: (frame, reply) => {
			// "slow" never answers: it is still running when the binding moves.
			if (frame.type === "tool_call" && frame.tool !== "slow") reply({ id: frame.id, result: { answeredBy: "FirstA" } });
		},
	});
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), reconnectGrace: 300 });
	const core = createUnityMcpCore({ bridge, version: "t", disabledTools: new Set(), log: () => {}, explicitProjectPath: () => undefined, editorPresence: async () => NO_EDITOR });
	const session = core.createSession({ id: "cut", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "codex-mcp-client", version: "1" });
	try {
		await first.start();
		await bridge.connect();
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		const pending = client.callTool({ name: "unity_call", arguments: { tool: "slow", params: {} } }) as Promise<{ content: Array<{ text: string }>; isError?: boolean }>;
		for (let i = 0; i < 100 && first.toolCalls("slow") === 0; i++) await sleep(10);
		assert.equal(first.toolCalls("slow"), 1);
		const port = first.port;
		bridge.setWorkspaceRoots([rootProject]);
		const answer = await pending;
		assert.equal(answer.isError, true);
		const envelope = JSON.parse(answer.content[0].text) as Frame;
		assert.equal(envelope.code, "CONNECTION_LOST");
		assert.deepEqual(envelope.routedTo, { project: firstProject, port, pid: process.pid });
		assert.deepEqual(bridge.routedTo, { project: rootProject, port: null, pid: null }, "the bridge itself is on the root now");
	} finally {
		await client.close();
		core.dispose();
		bridge.destroy();
		await first.stop();
	}
});

test("a job query while the editors are ambiguous answers at once (no reconnect grace per poll), as AMBIGUOUS_EDITOR", async () => {
	const a = new FakeEditor(unityProjectDir("GameA"));
	const b = new FakeEditor(unityProjectDir("GameB"));
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 30_000 });
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
	try {
		await a.start();
		await b.start();
		bridge.connectInBackground();
		for (let i = 0; i < 100 && bridge.outage.lastFailure?.kind !== "ambiguous"; i++) await sleep(10);
		assert.equal(bridge.outage.lastFailure?.kind, "ambiguous");
		const started = Date.now();
		const job = await tools.callTool("unity_job", { action: "status", jobId: "j-amb" }) as Frame;
		assert.ok(Date.now() - started < 500, `answered after ${Date.now() - started} ms`);
		assert.deepEqual([job.state, job.terminal, job.code, job.actionRequired], ["unreachable", false, "AMBIGUOUS_EDITOR", true]);
		assert.equal(a.hellos + b.hellos, 0);
	} finally {
		bridge.destroy();
		await a.stop();
		await b.stop();
	}
});

test("hazard: a compile nudge never outlives the binding it was decided for, never runs unscoped, and never fires while held", async () => {
	const project = unityProjectDir("Scratch");
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project });
	const wakes: UnityWindowTarget[] = [];
	const recompiles: string[] = [];
	let probes = 0;
	let duringProbe: (() => void) | null = null;
	let editors = [101, 102];
	const core = createUnityMcpCore({
		bridge,
		version: "t",
		disabledTools: new Set(),
		log: () => {},
		explicitProjectPath: () => undefined,
		compileNudge: {
			// Every reconnect_failed is a due nudge.
			policy: new CompileNudgePolicy(Date.now(), { scheduleMs: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0], intervalMs: 0, maxAttempts: 10 }),
			probePresence: async () => {
				probes++;
				duringProbe?.();
				// 101 runs this project, 102 another one.
				return { state: "running", editors: [{ pid: 101, project }, { pid: 102, project: unityProjectDir("Other") }], helpers: [], workers: [] };
			},
			wake: (target) => {
				wakes.push(target);
				return { woke: true };
			},
			recompile: async (projectPath) => {
				recompiles.push(projectPath);
				return { requested: true };
			},
		},
	});
	const nudge = async () => {
		bridge.emit("reconnect_failed", "test");
		await sleep(30);
	};
	try {
		core.attachBridgeEvents();
		await nudge();
		await nudge();
		assert.deepEqual(recompiles, [project], "bound: the second nudge recompiles that project");
		if (process.platform === "win32") assert.deepEqual(wakes, [{ processIds: [101] }, { processIds: [101] }], "only this project's editor is woken");
		wakes.length = 0;
		recompiles.length = 0;

		// The binding is released while the presence probe runs: nothing is nudged, scoped or not.
		duringProbe = () => {
			fs.rmSync(project, { recursive: true, force: true });
			bridge.checkBoundProject();
		};
		await nudge();
		duringProbe = null;
		assert.ok(bridge.scopeReleasedHold);
		assert.deepEqual([wakes, recompiles], [[], []]);

		// Held: not even probed.
		const before = probes;
		await nudge();
		assert.equal(probes, before);
		assert.deepEqual([wakes, recompiles], [[], []]);
	} finally {
		core.dispose();
		bridge.destroy();
	}

	// Unbound (never bound): several editors, none known to be ours — none is woken; a sole one is, never recompiled.
	const unbound = bridgeWith({ projectPath: undefined, currentDirectory: plainDir() });
	const core2 = createUnityMcpCore({
		bridge: unbound,
		version: "t",
		disabledTools: new Set(),
		log: () => {},
		explicitProjectPath: () => undefined,
		compileNudge: {
			policy: new CompileNudgePolicy(Date.now(), { scheduleMs: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0], intervalMs: 0, maxAttempts: 10 }),
			probePresence: async () => RUNNING(editors),
			wake: (target) => {
				wakes.push(target);
				return { woke: true };
			},
			recompile: async (projectPath) => {
				recompiles.push(projectPath);
				return { requested: true };
			},
		},
	});
	try {
		core2.attachBridgeEvents();
		editors = [101, 102];
		unbound.emit("reconnect_failed", "test");
		await sleep(30);
		unbound.emit("reconnect_failed", "test");
		await sleep(30);
		assert.deepEqual([wakes, recompiles], [[], []]);
		editors = [101];
		unbound.emit("reconnect_failed", "test");
		await sleep(30);
		assert.deepEqual(recompiles, [], "never a CLI recompile without --project-path");
		if (process.platform === "win32") assert.deepEqual(wakes, [{ processId: 101 }]);
	} finally {
		core2.dispose();
		unbound.destroy();
	}
});

/** A core whose compile nudge is due on every reconnect_failed, with the wake and the CLI recompile replaced by spies. */
function nudgeSpies(bridge: UnityBridge, presence: () => UnityPresence) {
	const spies = { wakes: [] as UnityWindowTarget[], recompiles: [] as string[], probes: 0 };
	const core = createUnityMcpCore({
		bridge,
		version: "t",
		disabledTools: new Set(),
		log: () => {},
		explicitProjectPath: () => undefined,
		compileNudge: {
			policy: new CompileNudgePolicy(Date.now(), { scheduleMs: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0], intervalMs: 0, maxAttempts: 10 }),
			probePresence: async () => {
				spies.probes++;
				return presence();
			},
			wake: (target) => {
				spies.wakes.push(target);
				return { woke: true };
			},
			recompile: async (projectPath) => {
				spies.recompiles.push(projectPath);
				return { requested: true };
			},
		},
	});
	core.attachBridgeEvents();
	return { core, spies };
}

test("live acceptance: a bound server with no editor of its own never wakes or recompiles another project's editor (nor wakes one of unknown project), and looks again at each due nudge", async () => {
	const nudges = async (bridge: UnityBridge) => {
		for (let i = 0; i < 3; i++) {
			bridge.emit("reconnect_failed", "test");
			await sleep(30);
		}
	};
	const projC = unityProjectDir("projC");
	const running = (editors: UnityPresence["editors"]): UnityPresence => ({ state: "running", editors, helpers: [], workers: [] });
	const cases: Array<[UnityPresence, string[]]> = [
		// The user's editor and a scratch editor, both serving other, known projects: nothing at all.
		[running([{ pid: 41208, project: unityProjectDir("SpaceGame") }, { pid: 60816, project: unityProjectDir("proj") }]), []],
		// No -projectPath on its command line: not woken on a guess. The CLI recompile is pinned to
		// projC's path (it cannot reach another project's editor): from the second nudge on.
		[running([{ pid: 7, project: null }]), [projC, projC]],
		// The process listing failed: the same.
		[{ state: "unknown", editors: [], helpers: [], workers: [], reason: "listing failed" }, [projC, projC]],
	];
	for (const [presence, recompiled] of cases) {
		const bridge = bridgeWith({ projectPath: undefined, currentDirectory: projC });
		const { core, spies } = nudgeSpies(bridge, () => presence);
		try {
			await nudges(bridge);
			assert.deepEqual([spies.wakes, spies.recompiles], [[], recompiled], JSON.stringify(presence));
			assert.equal(spies.probes, 3, "never suspended: each due nudge looks again (the per-outage cap still ends them)");
		} finally {
			core.dispose();
			bridge.destroy();
		}
	}

	// This project's editor starts after the first nudge found none of its own: the next nudge wakes it.
	{
		const listed: UnityPresence["editors"] = [{ pid: 41208, project: unityProjectDir("SpaceGame") }];
		const bridge = bridgeWith({ projectPath: undefined, currentDirectory: projC });
		const { core, spies } = nudgeSpies(bridge, () => {
			const now = running([...listed]);
			if (listed.length === 1) listed.push({ pid: 101, project: projC });
			return now;
		});
		try {
			await nudges(bridge);
			assert.equal(spies.probes, 3);
			if (process.platform === "win32") assert.deepEqual(spies.wakes, [{ processIds: [101] }, { processIds: [101] }], "only its own editor, once it runs");
			assert.deepEqual(spies.recompiles, [projC, projC]);
		} finally {
			core.dispose();
			bridge.destroy();
		}
	}

	// An editor of unknown project IS this project's when its port file says so (pid): only that one is woken.
	const project = unityProjectDir("Ours");
	const ours = new FakeEditor(project);
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: project });
	const { core, spies } = nudgeSpies(bridge, () => ({ state: "running", editors: [{ pid: process.pid, project: null }, { pid: 7, project: null }], helpers: [], workers: [] }));
	try {
		await ours.start();
		await nudges(bridge);
		if (process.platform === "win32") assert.deepEqual(spies.wakes[0], { processIds: [process.pid] });
		assert.deepEqual(spies.recompiles[0], project);
	} finally {
		core.dispose();
		bridge.destroy();
		await ours.stop();
	}
});

test("live acceptance: a junction-bound server wakes and recompiles its own editor (listed under the real path), not the others, and sees its compiling state", async () => {
	const real = unityProjectDir("projR");
	const junction = path.join(os.tmpdir(), `projJ-${crypto.randomUUID()}`);
	fs.symlinkSync(real, junction, process.platform === "win32" ? "junction" : "dir");
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: junction });
	const { core, spies } = nudgeSpies(bridge, () => ({ state: "running", editors: [{ pid: 41208, project: unityProjectDir("SpaceGame") }, { pid: 101, project: real }], helpers: [], workers: [] }));
	const nudges = async (n: number) => {
		for (let i = 0; i < n; i++) {
			bridge.emit("reconnect_failed", "test");
			await sleep(30);
		}
	};
	try {
		assert.equal(bridge.scopeProject, junction);
		await nudges(2);
		if (process.platform === "win32") assert.deepEqual(spies.wakes, [{ processIds: [101] }, { processIds: [101] }]);
		assert.deepEqual(spies.recompiles, [real], "the CLI gets the editor's own spelling of the project");

		// Its editor's port file (the real path) says it is compiling: it is doing the work already.
		spies.wakes.length = 0;
		spies.recompiles.length = 0;
		fs.writeFileSync(portFileFor(real), JSON.stringify({ port: CLOSED_PORT, token: "t", project: real, pid: process.pid, state: "compiling" }));
		await nudges(2);
		assert.deepEqual([spies.wakes, spies.recompiles], [[], []]);
	} finally {
		core.dispose();
		bridge.destroy();
		fs.rmSync(portFileFor(real), { force: true });
	}
});

test("live acceptance: the workspace root arriving while the first connect is in flight answers like a cwd binding (fast, AMBIGUOUS_EDITOR without a process check) and nudges nothing", async () => {
	const otherProject = unityProjectDir("proj");
	const other = new FakeEditor(otherProject, { onFrame: () => undefined });
	const target = unityProjectDir("projC");
	await other.start();
	// No editorPresence: UNITY_MCP_PORT set (as in the acceptance run) or a remote host.
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 2_000, reconnectGrace: 5_000 });
	const { core, spies } = nudgeSpies(bridge, () => ({ state: "running", editors: [{ pid: process.pid, project: otherProject }, { pid: 41208, project: unityProjectDir("SpaceGame") }], helpers: [], workers: [] }));
	try {
		bridge.connectInBackground();
		bridge.setWorkspaceRoots([target]);
		for (let i = 0; i < 100 && bridge.outage.lastFailure === null; i++) await sleep(10);
		await sleep(300);
		assert.equal(other.hellos, 1, "dialled before the root arrived, then refused at its welcome");
		const started = Date.now();
		await assert.rejects(bridge.callTool("manage_scene", {}), (err: Error & { code?: string; candidates?: Frame[] }) => {
			assert.equal(err.code, "AMBIGUOUS_EDITOR");
			assert.deepEqual(err.candidates?.map((c) => c.project), [otherProject]);
			return true;
		});
		assert.ok(Date.now() - started < 1_000, `answered after ${Date.now() - started} ms`);
		assert.equal(bridge.outage.lastFailure?.kind, "ambiguous");
		assert.deepEqual([spies.wakes, spies.recompiles], [[], []]);
		assert.equal(other.hellos, 1, "never dialled again");
	} finally {
		core.dispose();
		bridge.destroy();
		await other.stop();
	}
});

test("live acceptance: a call made while the workspace root arrives answers by the bound project's process check (EDITOR_NOT_RUNNING), as the same call a moment later does", async () => {
	const otherProject = unityProjectDir("proj");
	// The welcome is still on its way when the root arrives: the call waits on that first handshake.
	const other = new FakeEditor(otherProject, { welcomeDelayMs: 150 });
	const target = unityProjectDir("projC");
	await other.start();
	const presence: UnityPresence = { state: "running", editors: [{ pid: process.pid, project: otherProject }, { pid: 41208, project: unityProjectDir("SpaceGame") }], helpers: [], workers: [] };
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), maxReconnectDelay: 2_000, reconnectGrace: 5_000, editorPresence: async () => presence });
	try {
		const call = bridge.callTool("manage_scene", {}).then(() => null, (e: unknown) => e as Error & { code?: string; candidates?: unknown });
		for (let i = 0; i < 200 && other.hellos === 0; i++) await sleep(5);
		assert.equal(other.hellos, 1, "dialled while nothing was bound (its port file is the only live one)");
		bridge.setWorkspaceRoots([target]);
		const err = await call;
		assert.ok(err, "the call is never sent to the other project's editor");
		assert.equal(err.code, "EDITOR_NOT_RUNNING", err.message);
		assert.equal(err.candidates, undefined);
		assert.match(err.message, new RegExp(`Unity is not running for ${target.replace(/[\\^$.*+?()[\]{}|]/g, "\\$&")}`));
		assert.equal(bridge.refusedEditor?.kind, "ambiguous", "the other project's editor was refused at its welcome");
		assert.equal(other.toolCalls("manage_scene"), 0);

		// A moment later: the same answer.
		await assert.rejects(bridge.callTool("manage_scene", {}), (later: Error & { code?: string }) => later.code === "EDITOR_NOT_RUNNING");
	} finally {
		bridge.destroy();
		await other.stop();
	}
});

test("the skill's AMBIGUOUS_EDITOR row (references/errors.md): a bound project with no editor of its own while another project's runs, by what the process check can tell", async () => {
	const otherProject = unityProjectDir("proj");
	const other = new FakeEditor(otherProject);
	await other.start();
	const known = { pid: process.pid, project: otherProject };
	const cases: Array<[string, UnityBridgeOptions["editorPresence"], string, number]> = [
		["only other projects' editors run", async () => ({ state: "running", editors: [known], helpers: [], workers: [] }), "EDITOR_NOT_RUNNING", 0],
		["no process check (UNITY_MCP_PORT, a remote host)", undefined, "AMBIGUOUS_EDITOR", 0],
		["the process listing fails", async () => ({ state: "unknown", editors: [], helpers: [], workers: [], reason: "listing failed" }), "AMBIGUOUS_EDITOR", 0],
		// May be this project's editor, still loading: it gets the reload grace.
		["an editor whose project is unknown runs", async () => ({ state: "running", editors: [known, { pid: 4242, project: null }], helpers: [], workers: [] }), "EDITOR_STARTING", 600],
	];
	try {
		for (const [label, editorPresence, code, waited] of cases) {
			const bridge = bridgeWith({ projectPath: undefined, currentDirectory: unityProjectDir("projC"), reconnectGrace: 600, ...(editorPresence && { editorPresence }) });
			try {
				const started = Date.now();
				await assert.rejects(bridge.callTool("manage_scene", {}), (err: Error & { code?: string }) => {
					assert.equal(err.code, code, label);
					return true;
				});
				const took = Date.now() - started;
				assert.ok(waited === 0 ? took < 400 : took >= waited - 50, `${label}: answered after ${took} ms`);
				assert.equal(other.hellos, 0, `${label}: another project's editor is never dialled`);
			} finally {
				bridge.destroy();
			}
		}
	} finally {
		await other.stop();
	}
});

test("the heartbeat's pings never stat the bound folder (on an unreachable share each stat blocks for seconds); calls still do", async () => {
	const project = unityProjectDir("Pinged");
	const editor = new FakeEditor(project);
	let checks = 0;
	const bridge = bridgeWith({
		projectPath: undefined,
		currentDirectory: project,
		heartbeatInterval: 20,
		projectFolder: (p) => {
			checks++;
			return projectFolderState(p);
		},
	});
	try {
		await editor.start();
		await bridge.connect();
		checks = 0;
		await sleep(250);
		assert.ok(editor.frames.filter((f) => f.type === "ping").length >= 3, "pings went out");
		assert.equal(checks, 0, "no folder check per ping");
		await bridge.callTool("manage_scene", {});
		assert.ok(checks > 0, "a call checks its project folder");
	} finally {
		bridge.destroy();
		await editor.stop();
	}
});

test("after a first-editor binding is released by its editor's exit, the adopted editor is named in scopeReleased.replacedBy", async () => {
	const firstProject = unityProjectDir("FirstGone");
	const nextProject = unityProjectDir("NextOne");
	const first = new FakeEditor(firstProject);
	const next = new FakeEditor(nextProject);
	let alive = true;
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), isProcessAlive: () => alive });
	try {
		await first.start();
		await bridge.connect();
		assert.deepEqual(bridge.projectScope, { project: firstProject, source: "first-editor" });
		alive = false;
		await first.stop();
		for (let i = 0; i < 200 && bridge.scopeRelease?.reason !== "editor_exited"; i++) await sleep(10);
		assert.equal(bridge.scopeRelease?.reason, "editor_exited");
		assert.equal(bridge.scopeRelease?.replacedBy, undefined, "nothing adopted yet");
		alive = true;
		await next.start();
		await bridge.waitForConnection(3_000);
		assert.deepEqual(bridge.scopeRelease?.replacedBy, { project: nextProject, source: "first-editor" });
	} finally {
		bridge.destroy();
		await first.stop();
		await next.stop();
	}
});

test("live acceptance: a released first-editor binding leaves no scopeReleased behind once it is back on that project (its editor restarts, or the roots name it after another editor was adopted)", async () => {
	const project = unityProjectDir("Restarted");
	const editor = new FakeEditor(project);
	let alive = true;
	const bridge = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), isProcessAlive: () => alive });
	try {
		await editor.start();
		await bridge.connect();
		alive = false;
		await editor.stop();
		for (let i = 0; i < 200 && bridge.scopeRelease?.reason !== "editor_exited"; i++) await sleep(10);
		assert.equal(bridge.scopeRelease?.reason, "editor_exited");
		alive = true;
		await editor.start();
		await bridge.waitForConnection(3_000);
		assert.deepEqual(bridge.projectScope, { project, source: "first-editor" });
		assert.equal(bridge.scopeRelease, null, "its own project again: nothing replaced it");
		assert.equal(bridge.lastProjectChange, null, "and no move");
	} finally {
		bridge.destroy();
		await editor.stop();
	}

	// Released, another project's editor adopted, then the host's roots name the released project:
	// bound to it again, so nothing replaced it any more.
	const first = unityProjectDir("FirstAgain");
	const next = unityProjectDir("Adopted");
	const p = new FakeEditor(first);
	const q = new FakeEditor(next);
	alive = true;
	const rebound = bridgeWith({ projectPath: undefined, currentDirectory: plainDir(), isProcessAlive: () => alive });
	try {
		await p.start();
		await rebound.connect();
		alive = false;
		await p.stop();
		for (let i = 0; i < 200 && rebound.scopeRelease?.reason !== "editor_exited"; i++) await sleep(10);
		alive = true;
		await q.start();
		await rebound.waitForConnection(3_000);
		assert.deepEqual(rebound.scopeRelease?.replacedBy, { project: next, source: "first-editor" });
		rebound.setWorkspaceRoots([first]);
		assert.deepEqual(rebound.projectScope, { project: first, source: "workspace-root" });
		assert.deepEqual([rebound.lastProjectChange?.from, rebound.lastProjectChange?.to], [next, first]);
		assert.equal(rebound.scopeRelease, null, "back on the released project: no scopeReleased next to it");
	} finally {
		rebound.destroy();
		await p.stop();
		await q.stop();
	}
});

test("live acceptance: a junction-bound server's status, doctor and job answers count its editor (named by the real folder) as its own", async (t) => {
	const real = unityProjectDir("projR");
	const link = path.join(os.tmpdir(), `projJ-${crypto.randomUUID()}`);
	try {
		fs.symlinkSync(real, link, process.platform === "win32" ? "junction" : "dir");
	} catch (err) {
		t.skip(`cannot create a link here: ${(err as Error).message}`);
		return;
	}
	const jobId = "j-junction-1";
	const editor = new FakeEditor(real, {
		onFrame: (frame, reply) => {
			if (frame.type === "job_status") reply({ id: frame.id, result: { error: `No job with id '${String(frame.jobId)}'.`, code: "JOB_NOT_FOUND", retryable: false } });
			else if (frame.type === "tool_call") reply({ id: frame.id, result: { answeredBy: "projR" } });
		},
	});
	// The editor's own (finished) job file: through the junction it is the same file.
	fs.mkdirSync(path.dirname(jobStatusFilePath(real, jobId)), { recursive: true });
	fs.writeFileSync(jobStatusFilePath(real, jobId), JSON.stringify({ jobId, state: "succeeded" }));
	const presence: UnityPresence = { state: "running", editors: [{ pid: process.pid, project: real }], helpers: [], workers: [] };
	const quiet = { everConnected: false, editorAlive: null, editorExit: null, editorPid: null };
	assert.equal(presenceVerdict(presence, link).verdict, "present", "the editor under the real path can be this project's");
	try {
		await editor.start();
		for (const explicit of [false, true]) {
			const bridge = bridgeWith(explicit ? { projectPath: link } : { projectPath: undefined, currentDirectory: link });
			const tools = createLocalToolRegistry(bridge, { editorPresence: async () => presence });
			try {
				assert.match(disconnectedPortFileStatus(scanPortFiles(), [], bridge.projectScope, quiet), /should connect within seconds/, "not a project mismatch");
				assert.deepEqual(await bridge.callTool("manage_scene", {}), { answeredBy: "projR" });
				assert.equal(statusProjectMismatch(link, bridge, scanPortFiles()), null);
				const doctor = await tools.callTool("unity_doctor", {}) as { checks: Array<{ name: string; status: string; detail: string }> };
				const scope = doctor.checks.find((c) => c.name === "project-scope");
				assert.equal(scope?.status, "ok", JSON.stringify(scope));
				assert.doesNotMatch(scope.detail, /No live port file serves it|no live port file matches it/);
				if (explicit) assert.match(scope.detail, /matches a live editor/);
				const job = await tools.callTool("unity_job", { action: "status", jobId }) as Frame;
				assert.equal(job.code, "JOB_NOT_FOUND", "its own editor's job is no other project's (JOB_PROJECT_MISMATCH)");
			} finally {
				bridge.destroy();
			}
		}
	} finally {
		await editor.stop();
		fs.rmSync(link, { recursive: true, force: true });
	}
});

test("unity_get_status projectScope names an explicit UNITY_PROJECT_PATH as the folder it resolves to (absolute, no 8.3 name), as connectedEditor does; connectedProject keeps the setting as written", async (t) => {
	const project = unityProjectDir("projRel");
	// Windows: the long on-disk path, also when the temp dir itself is an 8.3 name (a CI runner's).
	const shown = process.platform === "win32" ? fs.realpathSync.native(project) : project;
	const spellings: Array<[string, string]> = [["relative", path.relative(process.cwd(), project)]];
	if (process.platform === "win32") {
		const short = child_process.execSync(`for %I in ("${project}") do @echo %~sI`, { shell: "cmd.exe", encoding: "utf8" }).trim();
		if (short.toLowerCase() !== project.toLowerCase()) spellings.push(["8.3", short]);
		else t.diagnostic("this volume makes no 8.3 names: only the relative spelling is checked");
	}
	for (const [label, configured] of spellings) {
		const bridge = bridgeWith({ projectPath: configured });
		const tools = createLocalToolRegistry(bridge, { editorPresence: async () => NO_EDITOR });
		try {
			const status = await tools.callTool("unity_get_status", {}) as Frame;
			assert.deepEqual(status.projectScope, { project: shown, source: "explicit" }, label);
			assert.equal(status.connectedProject, configured, `${label}: the setting as written`);
			assert.equal(bridge.scopeProject, configured, `${label}: routing reads the setting itself`);
		} finally {
			bridge.destroy();
		}
	}
});
