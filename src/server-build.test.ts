import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { createLocalToolRegistry } from "./local-tools.js";
import {
	captureRunningBuild,
	describeServerProcess,
	hashRunningBuild,
	recordedRunningBuild,
	serverSourceFiles,
	type RunningBuild,
} from "./server-build.js";
import { UnityBridge } from "./unity-bridge.js";

/** A fake server folder: what a deploy of 1.0.0 holds, plus files the fingerprint leaves out. */
function fakeServer(parent: string = os.tmpdir(), eol = "\n"): string {
	const root = fs.mkdtempSync(path.join(parent, "unity-mcp-build-"));
	const files: Record<string, string> = {
		"package.json": JSON.stringify({ name: "unity-mcp", version: "1.0.0" }),
		"package-lock.json": "{}",
		"bin/x.cjs": `module.exports = 1;${eol}`,
		"bin/notes.md": "not code",
		"src/a.ts": `export const a = 1;${eol}export const b = 2;${eol}`,
		"src/sub/c.ts": `export const c = 3;${eol}`,
		"src/a.test.ts": "test",
		"src/test-temp.ts": "temp",
		"src/x.ps1": "Write-Host",
		"scripts/gen.ts": "gen",
	};
	for (const [rel, text] of Object.entries(files)) {
		fs.mkdirSync(path.dirname(path.join(root, rel)), { recursive: true });
		fs.writeFileSync(path.join(root, rel), text);
	}
	return root;
}

async function hashedBuild(root: string): Promise<RunningBuild> {
	const build = captureRunningBuild(root);
	await hashRunningBuild(build);
	return build;
}

const later = (seconds: number) => new Date(Date.now() + seconds * 1000);

test("the fingerprint covers package.json, the lock, bin/*.cjs and src/**/*.ts, not tests or scripts read at each use", () => {
	const root = fakeServer();
	try {
		assert.deepEqual(serverSourceFiles(root), ["bin/x.cjs", "package-lock.json", "package.json", "src/a.ts", "src/sub/c.ts"]);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("a build records its version and a hash that names the text, whatever the line endings", async () => {
	const lf = fakeServer();
	const crlf = fakeServer(os.tmpdir(), "\r\n");
	try {
		const a = await hashedBuild(lf);
		const b = await hashedBuild(crlf);
		assert.equal(a.version, "1.0.0");
		assert.equal(a.pid, process.pid);
		assert.ok(Date.parse(a.startedAt) <= Date.now());
		assert.match(String(a.sourceHash), /^sha256:[0-9a-f]{64}$/);
		assert.equal(a.sourceHash, b.sourceHash, "a CRLF checkout of the same release has the same hash");
		assert.deepEqual([...a.fileHashes!.keys()].sort(), serverSourceFiles(lf));
	} finally {
		fs.rmSync(lf, { recursive: true, force: true });
		fs.rmSync(crlf, { recursive: true, force: true });
	}
});

test("a server process runs the files on disk until their content changes, and a new file time alone is no change", async () => {
	const root = fakeServer();
	try {
		const build = await hashedBuild(root);
		const fresh = describeServerProcess(build);
		assert.deepEqual([fresh.runsFilesOnDisk, fresh.restartNeeded, fresh.note], [true, false, undefined]);
		assert.deepEqual(fresh.onDisk, { version: "1.0.0", sourceHash: build.sourceHash });

		// A deploy that re-stamps files without changing them, or rewrites them with CRLF.
		fs.utimesSync(path.join(root, "src", "a.ts"), later(60), later(60));
		fs.writeFileSync(path.join(root, "bin", "x.cjs"), "module.exports = 1;\r\n");
		const restamped = describeServerProcess(build);
		assert.equal(restamped.runsFilesOnDisk, true, JSON.stringify(restamped));
		assert.equal(restamped.onDisk.sourceHash, build.sourceHash);

		// An update: new code and a new version. The new package.json has the old one's size, so its
		// time is moved on as a deploy's would be (NTFS times only advance at the clock tick).
		fs.writeFileSync(path.join(root, "src", "a.ts"), "export const a = 10;\n");
		fs.writeFileSync(path.join(root, "package.json"), JSON.stringify({ name: "unity-mcp", version: "1.0.1" }));
		fs.utimesSync(path.join(root, "package.json"), later(120), later(120));
		const stale = describeServerProcess(build);
		assert.deepEqual([stale.runsFilesOnDisk, stale.restartNeeded, stale.version, stale.sourceHash], [false, true, "1.0.0", build.sourceHash]);
		assert.equal(stale.onDisk.version, "1.0.1");
		assert.deepEqual(stale.onDisk.changedFiles, ["package.json", "src/a.ts"]);
		assert.equal(stale.onDisk.changedFileCount, 2);
		assert.match(String(stale.onDisk.sourceHash), /^sha256:/);
		assert.notEqual(stale.onDisk.sourceHash, build.sourceHash);
		assert.match(String(stale.note), /started .* with unity-mcp 1\.0\.0; 2 of its files in .* changed since \(on disk now: unity-mcp 1\.0\.1\)\. .*restart the MCP host/);

		// Files added and removed count too.
		fs.writeFileSync(path.join(root, "src", "b.ts"), "export const b = 1;\n");
		fs.rmSync(path.join(root, "bin", "x.cjs"));
		assert.deepEqual(describeServerProcess(build).onDisk.changedFiles, ["bin/x.cjs", "package.json", "src/a.ts", "src/b.ts"]);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("without the hash of the start, any stat change counts", () => {
	const root = fakeServer();
	try {
		const build = captureRunningBuild(root);
		assert.equal(build.sourceHash, null);
		assert.equal(describeServerProcess(build).runsFilesOnDisk, true);
		fs.utimesSync(path.join(root, "src", "a.ts"), later(60), later(60));
		const report = describeServerProcess(build);
		assert.deepEqual([report.runsFilesOnDisk, report.onDisk.changedFiles, report.onDisk.sourceHash], [false, ["src/a.ts"], null]);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("a file changed before the start could be hashed leaves the hash unknown", async () => {
	const root = fakeServer();
	try {
		const build = captureRunningBuild(root);
		fs.writeFileSync(path.join(root, "src", "a.ts"), "export const a = 10;\n");
		await hashRunningBuild(build);
		assert.deepEqual([build.fileHashes, build.sourceHash], [null, null]);
		assert.equal(describeServerProcess(build).runsFilesOnDisk, false);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("a Claude Code plugin folder that an update replaced needs a restart although its files did not change", async () => {
	const root = fakeServer();
	try {
		const build = await hashedBuild(root);
		const report = describeServerProcess(build, { replacedPluginFolder: root });
		assert.deepEqual([report.runsFilesOnDisk, report.restartNeeded, report.replacedByPluginUpdate], [true, true, true]);
		assert.match(String(report.note), /a plugin update replaced .*Restart Claude Code/);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("nothing is recorded outside the server's own start", () => {
	assert.equal(recordedRunningBuild(), null);
});

// ─── unity_get_status and unity_doctor ───────────────────────

function makeProject(): string {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-build-project-"));
	for (const sub of ["Assets", "ProjectSettings", "Packages"]) fs.mkdirSync(path.join(dir, sub), { recursive: true });
	fs.writeFileSync(path.join(dir, "Packages", "manifest.json"), JSON.stringify({ dependencies: {} }));
	return dir;
}

type DoctorChecks = Array<{ name: string; status: string; detail: string; fix?: string }>;

async function statusAndDoctor(build: RunningBuild | null): Promise<{ status: Record<string, unknown>; checks: DoctorChecks }> {
	const project = makeProject();
	const bridge = new UnityBridge({ projectPath: project, heartbeatInterval: 60_000, port: 1 });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { runningBuild: build, editorPresence: async () => ({ state: "none", editors: [], helpers: [], workers: [] }) });
	try {
		const status = await tools.callTool("unity_get_status", {}) as Record<string, unknown>;
		const checks = ((await tools.callTool("unity_doctor", {})) as { checks: DoctorChecks }).checks;
		return { status, checks };
	} finally {
		bridge.destroy();
		fs.rmSync(project, { recursive: true, force: true });
	}
}

test("unity_get_status reports serverProcess beside the package version on disk, and says to restart once the files changed", async () => {
	const root = fakeServer();
	try {
		const build = await hashedBuild(root);
		const current = await statusAndDoctor(build);
		const keys = Object.keys(current.status);
		assert.equal(keys[keys.indexOf("unityPackagePath") + 1], "serverProcess", keys.join(", "));
		const report = current.status.serverProcess as Record<string, unknown>;
		assert.deepEqual([report.runsFilesOnDisk, report.restartNeeded, report.version], [true, false, "1.0.0"]);
		assert.doesNotMatch(String(current.status.status), /serverProcess/);
		const ok = current.checks.find((c) => c.name === "server-process");
		assert.equal(ok?.status, "ok");
		assert.equal(current.checks[0].name, "server-process", "checked first");

		fs.writeFileSync(path.join(root, "src", "a.ts"), "export const a = 10;\n");
		fs.writeFileSync(path.join(root, "package.json"), JSON.stringify({ name: "unity-mcp", version: "1.0.1" }));
		fs.utimesSync(path.join(root, "package.json"), later(120), later(120));
		const stale = await statusAndDoctor(build);
		const staleReport = stale.status.serverProcess as Record<string, unknown>;
		assert.deepEqual([staleReport.runsFilesOnDisk, staleReport.restartNeeded], [false, true]);
		assert.match(String(stale.status.status), /. This MCP server still runs the code it loaded at start, not the files on disk now \(unity-mcp 1\.0\.0 loaded, 1\.0\.1 on disk\): restart the MCP host to load them \(serverProcess\)\.$/);
		const warn = stale.checks.find((c) => c.name === "server-process");
		assert.equal(warn?.status, "warn");
		assert.match(String(warn?.detail), /Changed: package\.json, src\/a\.ts\./);
		assert.match(String(warn?.fix), /^Restart the MCP host/);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("a server running from a replaced Claude Code plugin folder is told to restart Claude Code", async () => {
	const home = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-build-home-"));
	try {
		const cache = path.join(home, ".claude", "plugins", "cache", "unity-mcp", "unity-mcp");
		fs.mkdirSync(cache, { recursive: true });
		const root = fakeServer(cache);
		const build = await hashedBuild(root);
		assert.equal((await statusAndDoctor(build)).checks.find((c) => c.name === "server-process")?.status, "ok");

		fs.writeFileSync(path.join(root, ".orphaned_at"), String(Date.now()));
		const { status, checks } = await statusAndDoctor(build);
		const report = status.serverProcess as Record<string, unknown>;
		assert.deepEqual([report.runsFilesOnDisk, report.restartNeeded, report.replacedByPluginUpdate], [true, true, true]);
		assert.match(String(status.status), /restart Claude Code to load the new one \(serverProcess\)\.$/);
		const check = checks.find((c) => c.name === "server-process");
		assert.equal(check?.status, "warn");
		assert.match(String(check?.fix), /^Restart Claude Code/);
	} finally {
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("without a recorded build (the CLI) neither serverProcess nor the check appears", async () => {
	const { status, checks } = await statusAndDoctor(null);
	assert.equal("serverProcess" in status, false);
	assert.equal(checks.some((c) => c.name === "server-process"), false);
});
