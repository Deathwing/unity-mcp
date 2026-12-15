import "./test-temp.js";
import assert from "node:assert/strict";
import * as crypto from "node:crypto";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import {
	rootUriToPath,
	selectPortFileCandidate,
	UnityBridge,
	type PortFileInfo,
} from "./unity-bridge.js";

const alpha: PortFileInfo = { port: 52719, project: "D:\\work\\Alpha", pid: 101, state: "ready" };
const beta: PortFileInfo = { port: 52720, project: "D:\\work\\Beta", pid: 102, state: "compiling" };
const alphaBeta: PortFileInfo = { port: 52721, project: "D:\\work\\AlphaBeta", pid: 103 };
const nested: PortFileInfo = { port: 52722, project: "D:\\work\\Alpha\\Game", pid: 104 };
const legacy: PortFileInfo = { port: 52723, pid: 105 };

// ─── containment scoping ──────────────────────────────────────

test("scoping: the editor whose project contains the current directory wins", () => {
	assert.deepEqual(selectPortFileCandidate([alpha, beta], undefined, "D:\\work\\Alpha\\Assets\\Scripts"), {
		kind: "selected",
		candidate: alpha,
	});
});

test("scoping: a workspace root inside a project selects that project when cwd is elsewhere", () => {
	assert.deepEqual(selectPortFileCandidate([alpha, beta], undefined, "C:\\Users\\me", ["D:\\work\\Beta\\Packages"]), {
		kind: "selected",
		candidate: beta,
	});
});

test("scoping: a Unity project nested under the repo root is NOT selected by the root alone", () => {
	// The project must contain the workspace, not the other way round: a repo
	// root that holds two Unity projects says nothing about which one is meant.
	assert.deepEqual(selectPortFileCandidate([alpha, beta], undefined, "D:\\work"), {
		kind: "ambiguous",
		candidates: [alpha, beta],
		wantedProject: "D:\\work",
	});
});

test("scoping: sibling projects that contain nothing of the workspace stay ambiguous", () => {
	const selection = selectPortFileCandidate([alpha, beta], undefined, "D:\\elsewhere", ["E:\\repo"]);
	assert.equal(selection.kind, "ambiguous");
});

test("scoping: the deepest containing project wins over its ancestor", () => {
	assert.deepEqual(selectPortFileCandidate([alpha, nested, beta], undefined, "D:\\work\\Alpha\\Game\\Assets"), {
		kind: "selected",
		candidate: nested,
	});
	// Working in the outer project, only the outer one contains cwd.
	assert.deepEqual(selectPortFileCandidate([alpha, nested, beta], undefined, "D:\\work\\Alpha\\Docs"), {
		kind: "selected",
		candidate: alpha,
	});
});

test("scoping: two editors on the same project (a tie) are ambiguous, never guessed", () => {
	const twin: PortFileInfo = { ...alpha, port: 52799, pid: 999 };
	const selection = selectPortFileCandidate([alpha, twin, beta], undefined, "D:\\work\\Alpha\\Assets");
	assert.equal(selection.kind, "ambiguous");
});

test("scoping: an explicit project still wins over containment", () => {
	assert.deepEqual(selectPortFileCandidate([alpha, beta], "D:\\work\\Beta", "D:\\work\\Alpha\\Assets", ["D:\\work\\Alpha"]), {
		kind: "selected",
		candidate: beta,
	});
	// And an explicit project that matches nobody is not rescued by containment.
	const selection = selectPortFileCandidate([alpha, beta], "D:\\work\\Gamma", "D:\\work\\Alpha\\Assets");
	assert.equal(selection.kind, "ambiguous");
	assert.equal(selection.kind === "ambiguous" && selection.wantedProject, "D:\\work\\Gamma");
});

test("scoping: case and separator differences do not matter", () => {
	assert.deepEqual(selectPortFileCandidate([alpha, beta], undefined, "d:/WORK/alpha/assets"), {
		kind: "selected",
		candidate: alpha,
	});
	assert.deepEqual(selectPortFileCandidate([alpha, beta], undefined, "/nowhere", ["D:/Work/BETA/"]), {
		kind: "selected",
		candidate: beta,
	});
});

test("scoping: containment matches on a path-segment boundary (Alpha vs AlphaBeta)", () => {
	assert.deepEqual(selectPortFileCandidate([alpha, alphaBeta], undefined, "D:\\work\\AlphaBeta\\Assets"), {
		kind: "selected",
		candidate: alphaBeta,
	});
	assert.deepEqual(selectPortFileCandidate([alpha, alphaBeta], undefined, "D:\\work\\Alpha\\Assets"), {
		kind: "selected",
		candidate: alpha,
	});
});

test("scoping: POSIX paths work the same way", () => {
	const home: PortFileInfo = { port: 1, project: "/home/me/game", pid: 1 };
	const other: PortFileInfo = { port: 2, project: "/home/me/other", pid: 2 };
	assert.deepEqual(selectPortFileCandidate([home, other], undefined, "/home/me/game/Assets"), { kind: "selected", candidate: home });
	assert.equal(selectPortFileCandidate([home, other], undefined, "/home/me/game-2").kind, "ambiguous");
});

test("scoping: legacy port files without a project never win by containment", () => {
	const selection = selectPortFileCandidate([legacy, beta], undefined, "D:\\work\\Alpha");
	assert.equal(selection.kind, "ambiguous");
});

test("scoping: the single-candidate and exact-match behaviour is unchanged", () => {
	assert.deepEqual(selectPortFileCandidate([alpha], undefined, "/work/other"), { kind: "selected", candidate: alpha });
	assert.deepEqual(selectPortFileCandidate([alpha], "D:\\work\\Beta", "/work/other"), {
		kind: "ambiguous",
		candidates: [alpha],
		wantedProject: "D:\\work\\Beta",
	});
	assert.deepEqual(selectPortFileCandidate([alpha, beta], undefined, "D:\\work\\Beta"), { kind: "selected", candidate: beta });
});

test("UnityBridge stores workspace roots and drops empty entries", () => {
	const bridge = new UnityBridge({ port: 1, projectPath: undefined });
	try {
		assert.deepEqual(bridge.workspaceRootPaths, []);
		bridge.setWorkspaceRoots(["D:\\work\\Alpha", "", "/home/me/game"]);
		assert.deepEqual(bridge.workspaceRootPaths, ["D:\\work\\Alpha", "/home/me/game"]);
	} finally {
		bridge.destroy();
	}
});

// Regression: with a project scope but no port file yet (every domain
// reload), the bridge dialed the default port 52719 with an empty token.
test("a scoped bridge without its port file never dials the configured default port", async () => {
	let connections = 0;
	const server = net.createServer((socket) => {
		connections++;
		socket.destroy();
	});
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	const port = (server.address() as net.AddressInfo).port;
	const project = path.join(os.tmpdir(), `unity-mcp-no-portfile-${crypto.randomUUID()}`);
	const bridge = new UnityBridge({ port, projectPath: project, maxReconnectDelay: 20, heartbeatInterval: 60_000 });
	const failures: string[] = [];
	bridge.on("reconnect_failed", (m: string) => failures.push(m));
	bridge.on("error", () => undefined);
	try {
		await assert.rejects(bridge.waitForConnection(300));
		assert.equal(connections, 0, "the default port was never probed");
		// Normally "No port file for <project>"; when other test files' port
		// files are live in the shared temp dir it is the "different project"
		// message instead. Either way: reported, never dialed.
		assert.ok(failures.length > 0, "it reports the wait");
		assert.ok(failures.every((m) => m.includes(project) || m.includes("different project")), failures.join(" | "));
	} finally {
		bridge.destroy();
		await new Promise<void>((resolve) => server.close(() => resolve()));
	}
});

// ─── rootUriToPath ────────────────────────────────────────────

test("rootUriToPath converts Windows drive URIs", () => {
	assert.equal(rootUriToPath("file:///D:/work/Alpha"), "D:\\work\\Alpha");
	assert.equal(rootUriToPath("file:///c%3A/Users/me/My%20Game"), "c:\\Users\\me\\My Game");
	assert.equal(rootUriToPath("file:///D:/"), "D:\\");
	assert.equal(rootUriToPath("file:///D:"), "D:\\");
});

test("rootUriToPath converts POSIX URIs", () => {
	assert.equal(rootUriToPath("file:///home/me/game"), "/home/me/game");
	assert.equal(rootUriToPath("file://localhost/home/me/game"), "/home/me/game");
	assert.equal(rootUriToPath("file:///home/me/my%20game"), "/home/me/my game");
});

test("rootUriToPath converts UNC shares and rejects non-file URIs", () => {
	assert.equal(rootUriToPath("file://server/share/game"), "\\\\server\\share\\game");
	assert.equal(rootUriToPath("https://example.com/x"), null);
	assert.equal(rootUriToPath("not a uri"), null);
	assert.equal(rootUriToPath("vscode-vfs://github/org/repo"), null);
});
