import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
	classifyPackageSource,
	compareVersions,
	computePackageReference,
	createLocalToolRegistry,
	crossDriveReferenceWarning,
	describeProjectOpenState,
	detectProjectPathFromLog,
	fileReferenceRequiredFile,
	getHostMcpStatus,
	installPackage,
	installSkillForHost,
	installWorkerAgentForHost,
	isAbsoluteFileReference,
	otherUnityServersCheck,
	openProjectMode,
	parseCompileErrors,
	pluginVersionCheck,
	readEditorLogTail,
	resolveOpenProjectPath,
	resolveProjectContext,
	selectDetectedProjectPath,
	updateEmbeddedPackage,
	updateHostMcpConfig,
	type EmbeddedPackageFiles,
	type PackageSource,
	type ProjectPackageInstall,
} from "./local-tools.js";
import { getHostTarget, parseJsonc, type HostEnv } from "./hosts.js";
import { REPO_IDENTITY, UNITY_PACKAGE_GIT_URL, unityPackageGitUrlForVersion } from "./repo-identity.js";
import { fullToolDescription } from "./tool-catalog.js";
import { portFilePath, UnityBridge } from "./unity-bridge.js";

test("maxClients accepts whole limits on a plain project launch only", () => {
	for (const maxClients of [1, 16, 64]) assert.equal(openProjectMode({ maxClients }), "open");
	for (const maxClients of [0, 65, 1.5, "12", null]) assert.throws(() => openProjectMode({ maxClients }), /integer from 1 to 64/);
	for (const option of ["refresh", "restart"]) assert.throws(() => openProjectMode({ [option]: true, maxClients: 16 }), /only when opening/);
});

test("readEditorLogTail reads only the requested suffix", () => {
	const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-local-tools-"));
	try {
		const logPath = path.join(tempDir, "Editor.log");
		fs.writeFileSync(logPath, "0123456789");
		assert.equal(readEditorLogTail(logPath, 4), "6789");
	} finally {
		fs.rmSync(tempDir, { recursive: true, force: true });
	}
});

test("parseCompileErrors only returns errors from the latest compilation", () => {
	const snapshot = [
		"[ScriptCompilation] Requested script compilation",
		"Assets/Old.cs(1,1): error CS1000: old error",
		"[ScriptCompilation] Requested script compilation",
		"Assets/New.cs(2,3): error CS2000: new error",
		"Assets/New.cs(2,3): error CS2000: new error",
	].join("\n");

	assert.deepEqual(parseCompileErrors(snapshot), ["Assets/New.cs(2,3): error CS2000: new error"]);
});

test("parseCompileErrors ignores non-compiler 'Error:' lines (licensing, network)", () => {
	const snapshot = [
		"[ScriptCompilation] Requested script compilation",
		"[Licensing::Module] Error: Access token is unavailable; failed to update",
		"Curl error 6: Could not resolve host",
		"Library\\PackageCache\\com.unity.inputsystem@be6c4fd0abf5\\InputSystem\\InputSystem.cs(3595,59): error CS0619: 'Object.GetInstanceID()' is obsolete",
		"Assets/Shaders/X.shader(4,1): error UNITY123: shader diagnostic",
	].join("\n");
	assert.deepEqual(parseCompileErrors(snapshot), [
		"Library\\PackageCache\\com.unity.inputsystem@be6c4fd0abf5\\InputSystem\\InputSystem.cs(3595,59): error CS0619: 'Object.GetInstanceID()' is obsolete",
		"Assets/Shaders/X.shader(4,1): error UNITY123: shader diagnostic",
	]);
});

// Unity 6 writes "[Project] Loading completed in 51.176 seconds" — not a path.
const LOADING_LINE = "[Project] Loading completed in 51.176 seconds";

/** A session header as Unity writes it (command-line dump, then the project switch). */
function sessionHeader(project: string): string {
	return ["COMMAND LINE ARGUMENTS:", "C:\\Program Files\\Unity\\Hub\\Editor\\6000.6.4f1\\Editor\\Unity.exe", "-projectPath", project, `Successfully changed project path to: ${project}`].join("\r\n");
}

function unityProject(root: string, name: string): string {
	const dir = path.join(root, name);
	fs.mkdirSync(path.join(dir, "Assets"), { recursive: true });
	fs.mkdirSync(path.join(dir, "ProjectSettings"));
	return dir;
}

test("detectProjectPathFromLog reads session headers, never the '[Project] Loading completed' line", () => {
	assert.equal(detectProjectPathFromLog(`${LOADING_LINE}\n`), null);
	assert.equal(detectProjectPathFromLog([sessionHeader("/work/old"), "noise", sessionHeader("/work/current"), LOADING_LINE].join("\r\n")), "/work/current", "the later session wins");
	assert.equal(detectProjectPathFromLog("-projectPath\n/work/only-arg\n"), "/work/only-arg");
});

test("project detection validates every log candidate as a Unity project folder", () => {
	const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-detect-"));
	try {
		const real = unityProject(tempDir, "Real");
		const notAProject = path.join(tempDir, "Plain");
		fs.mkdirSync(notAProject);
		// The reported case: only the loading line, nothing configured, no port file.
		assert.equal(selectDetectedProjectPath(`${LOADING_LINE}\n`, undefined, null, []), null);
		assert.equal(selectDetectedProjectPath([sessionHeader(real), LOADING_LINE].join("\n"), undefined, null, []), real);
		assert.equal(selectDetectedProjectPath([sessionHeader(notAProject), LOADING_LINE].join("\n"), undefined, null, []), null, "a header naming a non-project folder is not a project");
		// A long session's tail no longer holds the header: the log head (probeLogFile) supplies it.
		assert.equal(selectDetectedProjectPath(LOADING_LINE, undefined, null, [], { logHeadProject: real }), real);
		// The sole running editor's -projectPath comes before the log, and must be absolute.
		const other = unityProject(tempDir, "Other");
		assert.equal(selectDetectedProjectPath(sessionHeader(real), undefined, null, [], { soleEditorProject: other }), other);
		assert.equal(selectDetectedProjectPath(LOADING_LINE, undefined, null, [], { soleEditorProject: "Other" }), null, "a relative -projectPath is not trusted");
	} finally {
		fs.rmSync(tempDir, { recursive: true, force: true });
	}
});

test("unity_open_project without projectPath never resolves log text against the working directory", () => {
	const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-open-"));
	try {
		const real = unityProject(tempDir, "Real");
		const none = { env: {}, logTail: () => `${LOADING_LINE}\n`, logHeadProject: () => undefined };
		assert.throws(() => resolveOpenProjectPath({}, none), (err: Error) => /none could be detected/.test(err.message) && /Pass projectPath/.test(err.message) && !/does not exist/.test(err.message));
		assert.equal(resolveOpenProjectPath({}, { ...none, logHeadProject: () => real }), real);
		assert.equal(resolveOpenProjectPath({}, { ...none, env: { UNITY_PROJECT_PATH: real } }), real, "UNITY_PROJECT_PATH comes first");
		assert.equal(resolveOpenProjectPath({ projectPath: "rel/Game" }, none), path.resolve("rel/Game"), "an explicit path is the caller's choice");
	} finally {
		fs.rmSync(tempDir, { recursive: true, force: true });
	}
});

test("project detection prefers the project selected by the connected port", () => {
	const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-projects-"));
	try {
		const configuredProject = path.join(tempDir, "configured");
		const connectedProject = path.join(tempDir, "connected");
		for (const projectPath of [configuredProject, connectedProject]) {
			fs.mkdirSync(path.join(projectPath, "Assets"), { recursive: true });
			fs.mkdirSync(path.join(projectPath, "ProjectSettings"));
		}

		assert.equal(selectDetectedProjectPath(
			"[Project] /work/log-project",
			configuredProject,
			52720,
			[{ port: 52720, project: connectedProject }],
		), connectedProject);
	} finally {
		fs.rmSync(tempDir, { recursive: true, force: true });
	}
});

test("a running editor for another project does not block opening this one", () => {
	// Regression: openProject used to bail on ANY live Unity process, so the
	// second of several parallel projects could never be launched.
	assert.equal(describeProjectOpenState(
		"/work/wanted",
		[{ port: 52719, project: "/work/other" }],
		true,
		() => false,
	), null);
});

test("a project already open in Unity is not launched twice", () => {
	const state = describeProjectOpenState(
		"/work/wanted",
		[{ port: 52719, project: "/work/other" }, { port: 52720, project: "/work/wanted" }],
		true,
		() => false,
	);
	assert.match(String(state), /already open/);
	assert.match(String(state), /52720/);
});

test("project open state matches port files case-insensitively and ignores trailing slashes", () => {
	assert.notEqual(describeProjectOpenState(
		"/work/Wanted/",
		[{ port: 52719, project: "/work/wanted" }],
		true,
		() => false,
		"win32",
	), null);
});

test("a stale lockfile only counts with evidence for this project's process", () => {
	const lockfileOnly = () => true;
	assert.match(String(describeProjectOpenState("/work/wanted", [], true, lockfileOnly)), /UnityLockfile/);
	// Unity not running => leftover lockfile from a crash must not block launching.
	assert.equal(describeProjectOpenState("/work/wanted", [], false, lockfileOnly), null);
	assert.equal(describeProjectOpenState("/work/Wanted", [{port:52719,project:"/work/wanted"}], false, lockfileOnly,"linux"), null);
});
// ─── Host config writing ──────────────────────────────────────

function hostRootDir(): string {
	return fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-hostroot-"));
}

/** Minimal but valid Unity project. A .git dir makes it its own host root. */
function makeUnityProject(options: { markers?: string[] } = {}): string {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-project-"));
	fs.mkdirSync(path.join(dir, "Assets"), { recursive: true });
	fs.mkdirSync(path.join(dir, "ProjectSettings"), { recursive: true });
	fs.mkdirSync(path.join(dir, "Packages"), { recursive: true });
	fs.writeFileSync(path.join(dir, "Packages", "manifest.json"), JSON.stringify({ dependencies: {} }, null, 2));
	fs.mkdirSync(path.join(dir, ".git"), { recursive: true });
	for (const marker of options.markers ?? []) {
		const full = path.join(dir, marker);
		fs.mkdirSync(path.dirname(full), { recursive: true });
		fs.writeFileSync(full, "{}");
	}
	return dir;
}

// The headline regression: VS Code documents mcp.json as JSONC, so users write commented blocks,
// which the old strict JSON.parse rejected outright.
test("updateHostMcpConfig accepts a JSONC file with comments and backs it up", () => {
	const root = hostRootDir();
	try {
		const mcpPath = path.join(root, ".vscode", "mcp.json");
		fs.mkdirSync(path.dirname(mcpPath), { recursive: true });
		fs.writeFileSync(mcpPath, [
			"{",
			"  // NOTE: VS Code substitutes ${userHome} in cwd but not in args.",
			'  "servers": {',
			'    "other-server": { "command": "node", "args": ["server.js"] }',
			"  }",
			"}",
		].join("\n"));

		const result = updateHostMcpConfig(root, getHostTarget("vscode"), undefined, false);
		assert.equal(result.updated, true);
		assert.equal(result.changed, true);
		assert.ok(result.backupPath, "the annotated original must be preserved");
		assert.ok(fs.existsSync(result.backupPath!));
		assert.match(result.warning ?? "", /comments were dropped/);

		const written = parseJsonc(fs.readFileSync(mcpPath, "utf8")).value;
		const servers = written.servers as Record<string, unknown>;
		assert.ok(servers["unity-mcp"], "our entry is added");
		assert.ok(servers["other-server"], "an unrelated server survives");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("updateHostMcpConfig preserves unrelated top-level keys", () => {
	const root = hostRootDir();
	try {
		const mcpPath = path.join(root, ".vscode", "mcp.json");
		fs.mkdirSync(path.dirname(mcpPath), { recursive: true });
		fs.writeFileSync(mcpPath, JSON.stringify({
			servers: {},
			inputs: [{ type: "promptString", id: "openaiKey" }],
			$schema: "https://example.com/schema.json",
		}, null, 2));

		updateHostMcpConfig(root, getHostTarget("vscode"), undefined, false);

		const written = parseJsonc(fs.readFileSync(mcpPath, "utf8")).value;
		assert.deepEqual(written.inputs, [{ type: "promptString", id: "openaiKey" }]);
		assert.equal(written.$schema, "https://example.com/schema.json");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("updateHostMcpConfig writes the right key and file per host", () => {
	const root = hostRootDir();
	const env = tempHostEnv();
	try {
		for (const id of ["vscode", "cursor", "claude", "kiro"] as const) {
			const host = getHostTarget(id);
			const result = updateHostMcpConfig(root, host, undefined, false, { env });
			const written = parseJsonc(fs.readFileSync(result.path, "utf8")).value;
			const servers = written[host.serversKey] as Record<string, Record<string, unknown>>;
			assert.ok(servers?.["unity-mcp"], `${id} uses the ${host.serversKey} key`);
			assert.equal("type" in servers["unity-mcp"], host.emitType, `${id} type field`);
		}

		assert.ok(fs.existsSync(path.join(root, ".vscode", "mcp.json")));
		assert.ok(fs.existsSync(path.join(root, ".cursor", "mcp.json")));
		assert.ok(fs.existsSync(path.join(root, ".mcp.json")));
	} finally {
		env.cleanup();
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("re-running updateHostMcpConfig is a true no-op", () => {
	const root = hostRootDir();
	try {
		const host = getHostTarget("cursor");
		const first = updateHostMcpConfig(root, host, undefined, false);
		const bytes = fs.readFileSync(first.path);

		const second = updateHostMcpConfig(root, host, undefined, false);
		assert.equal(second.updated, true);
		assert.equal(second.changed, false, "nothing changed, so nothing should be written");
		assert.deepEqual(fs.readFileSync(first.path), bytes);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("updateHostMcpConfig leaves a foreign unity-mcp entry alone unless forced", () => {
	const root = hostRootDir();
	const env = tempHostEnv();
	try {
		const mcpPath = path.join(root, ".mcp.json");
		const foreign = { command: "node", args: ["/opt/someone-elses/unity-mcp/server.js"] };
		fs.writeFileSync(mcpPath, JSON.stringify({ mcpServers: { "unity-mcp": foreign } }, null, 2));

		const blocked = updateHostMcpConfig(root, getHostTarget("claude"), undefined, false, { env });
		assert.equal(blocked.updated, false);
		assert.match(blocked.warning ?? "", /different install/);
		const untouched = parseJsonc(fs.readFileSync(mcpPath, "utf8")).value as Record<string, Record<string, unknown>>;
		assert.deepEqual(untouched.mcpServers["unity-mcp"], foreign);

		const forced = updateHostMcpConfig(root, getHostTarget("claude"), undefined, true, { env });
		assert.equal(forced.updated, true);
		assert.equal(forced.changed, true);
	} finally {
		env.cleanup();
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("updateHostMcpConfig keeps a user's extra env keys across a re-install", () => {
	const root = hostRootDir();
	try {
		const host = getHostTarget("cursor");
		const first = updateHostMcpConfig(root, host, undefined, false);

		const config = parseJsonc(fs.readFileSync(first.path, "utf8")).value as Record<string, Record<string, Record<string, unknown>>>;
		config.mcpServers["unity-mcp"].env = { UNITY_MCP_DISABLED_TOOLS: "build" };
		fs.writeFileSync(first.path, `${JSON.stringify(config, null, 2)}\n`);

		updateHostMcpConfig(root, host, "/some/project", false);

		const after = parseJsonc(fs.readFileSync(first.path, "utf8")).value as Record<string, Record<string, Record<string, unknown>>>;
		const env = after.mcpServers["unity-mcp"].env as Record<string, string>;
		assert.equal(env.UNITY_MCP_DISABLED_TOOLS, "build", "user's setting must survive");
		assert.ok(env.UNITY_PROJECT_PATH, "ours is still applied");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("getHostMcpStatus reports a parse error only for genuinely broken JSON", () => {
	const root = hostRootDir();
	try {
		const mcpPath = path.join(root, ".mcp.json");
		fs.writeFileSync(mcpPath, '{ "mcpServers": ');
		const broken = getHostMcpStatus(root, getHostTarget("claude"));
		assert.ok(broken.parseError, "malformed JSON surfaces an error");

		fs.writeFileSync(mcpPath, '{ /* fine */ "mcpServers": {} }');
		const jsonc = getHostMcpStatus(root, getHostTarget("claude"));
		assert.equal(jsonc.parseError, undefined, "JSONC is not an error");
		assert.equal(jsonc.configured, false);
		assert.ok(!("foreignEntry" in jsonc), "no entry at all is not a foreign one");
		assert.ok(!("entryPresent" in jsonc), "the old field name is gone");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

// ─── Skill and agent delivery ─────────────────────────────────

test("installSkillForHost copies a skill directory recursively", () => {
	const root = hostRootDir();
	try {
		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true);
		const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
		assert.ok(fs.existsSync(path.join(skillDir, "SKILL.md")));
		assert.ok(fs.existsSync(path.join(skillDir, "references", "tools.md")), "references/ travels with the skill");
		assert.ok(fs.existsSync(path.join(skillDir, "references", "domains", "README.md")), "nested domain guides too");
		assert.equal(result.referencesPath, undefined, "directory hosts need no sidecar");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

const bundledSkillDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "skills", "unity-mcp");

/** Every file below `dir`, as sorted forward-slash paths relative to it. */
function filesBelow(dir: string): string[] {
	return fs.readdirSync(dir, { recursive: true, withFileTypes: true })
		.filter((entry) => entry.isFile())
		.map((entry) => path.relative(dir, path.join(entry.parentPath, entry.name)).split(path.sep).join("/"))
		.sort();
}

test("installSkillForHost brings a directory host's references/ in line, so a guide removed upstream does not linger", () => {
	const root = hostRootDir();
	try {
		for (const id of ["claude", "vscode", "codex"] as const) {
			const skillDir = path.join(root, ...getHostTarget(id).skillTargetRelPath);
			// What an earlier release left: an older SKILL.md and reference files this one no longer ships.
			fs.mkdirSync(path.join(skillDir, "references", "domains"), { recursive: true });
			fs.writeFileSync(path.join(skillDir, "SKILL.md"), "old");
			fs.writeFileSync(path.join(skillDir, "references", "domains", "stale-guide.md"), "old");
			fs.writeFileSync(path.join(skillDir, "references", "stale-reference.md"), "old");
			// A file the user keeps beside the skill is not ours to remove.
			fs.writeFileSync(path.join(skillDir, "NOTES.md"), "mine");

			const result = installSkillForHost(root, getHostTarget(id));
			assert.equal(result.installed, true, id);
			assert.equal(result.warning, undefined, id);
			assert.deepEqual(filesBelow(path.join(skillDir, "references")), filesBelow(path.join(bundledSkillDir, "references")), `${id}: references/ is exactly the bundled one`);
			assert.equal(fs.readFileSync(path.join(skillDir, "SKILL.md"), "utf8"), fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8"), `${id}: SKILL.md replaced`);
			assert.equal(fs.readFileSync(path.join(skillDir, "NOTES.md"), "utf8"), "mine", `${id}: the user's file stays`);
			assert.deepEqual(fs.readdirSync(skillDir).sort(), ["NOTES.md", "SKILL.md", "references"], `${id}: nothing else left in the skill folder`);
			assert.equal(result.note, undefined, `${id}: nothing to report`);
		}
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost leaves skill files that already match untouched, file times included, and rewrites a changed one", () => {
	const root = hostRootDir();
	try {
		assert.equal(installSkillForHost(root, getHostTarget("claude")).installed, true);
		const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
		const old = new Date("2020-01-01T00:00:00Z");
		const unchanged = path.join(skillDir, "references", "tools.md");
		const edited = path.join(skillDir, "SKILL.md");
		fs.utimesSync(unchanged, old, old);
		fs.writeFileSync(edited, "edited");
		fs.utimesSync(edited, old, old);

		assert.equal(installSkillForHost(root, getHostTarget("claude")).installed, true);
		assert.ok(Math.abs(fs.statSync(unchanged).mtimeMs - old.getTime()) < 2_000, "a matching file is not rewritten");
		assert.equal(fs.readFileSync(edited, "utf8"), fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8"));
		assert.ok(fs.statSync(edited).mtimeMs > old.getTime() + 60_000, "a rewritten file gets the time of the install");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost replaces read-only skill files, as a Perforce workspace leaves them", () => {
	const root = hostRootDir();
	try {
		const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
		fs.mkdirSync(path.join(skillDir, "references"), { recursive: true });
		for (const rel of ["SKILL.md", "references/tools.md", "references/stale-reference.md"]) {
			fs.writeFileSync(path.join(skillDir, rel), "old");
			fs.chmodSync(path.join(skillDir, rel), 0o444);
		}

		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true, result.warning);
		assert.equal(fs.readFileSync(path.join(skillDir, "SKILL.md"), "utf8"), fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8"));
		assert.deepEqual(filesBelow(path.join(skillDir, "references")), filesBelow(path.join(bundledSkillDir, "references")));
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

/** A child process whose working directory is `dir`: on Windows that folder cannot be removed or renamed while it runs. */
function processWorkingIn(dir: string): child_process.ChildProcess {
	return child_process.spawn(process.execPath, ["-e", "process.stdout.write(\"ready\"); setInterval(() => {}, 1000)"], { cwd: dir, stdio: ["ignore", "pipe", "ignore"] });
}

/** Resolves once the child runs its script, so its working directory is surely held; "spawn" fires before that. */
function shellReady(shell: child_process.ChildProcess): Promise<void> {
	return new Promise<void>((resolve, reject) => {
		shell.stdout?.once("data", () => resolve());
		shell.once("error", reject);
		shell.once("exit", (code) => reject(new Error(`the child exited early (${code})`)));
	});
}

async function stopProcess(shell: child_process.ChildProcess): Promise<void> {
	if (shell.exitCode !== null || shell.signalCode !== null) return;
	const exited = new Promise((resolve) => shell.once("exit", resolve));
	shell.kill();
	await exited;
}

/** A folder link that needs no admin rights: a junction on Windows. */
function linkFolder(target: string, linkPath: string): void {
	fs.mkdirSync(path.dirname(linkPath), { recursive: true });
	fs.symlinkSync(target, linkPath, process.platform === "win32" ? "junction" : "dir");
}

/** Somebody else's copy of the skill: a tracked guide they edited and one they have not committed. */
function otherSkillCopy(dir: string): Record<string, string> {
	const files = { "SKILL.md": "their SKILL.md", "references/tools.md": "their edited tools.md", "references/domains/wip-guide.md": "not committed yet" };
	for (const [rel, text] of Object.entries(files)) {
		fs.mkdirSync(path.dirname(path.join(dir, rel)), { recursive: true });
		fs.writeFileSync(path.join(dir, rel), text);
	}
	return files;
}

function readFilesBelow(dir: string): Record<string, string> {
	return Object.fromEntries(filesBelow(dir).map((rel) => [rel, fs.readFileSync(path.join(dir, rel), "utf8")]));
}

test("installSkillForHost leaves a skill folder that links to another copy of the skill as it is", () => {
	const root = hostRootDir();
	const other = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-other-copy-"));
	try {
		const files = otherSkillCopy(other);
		const skillDir = path.join(root, ".agents", "skills", "unity-mcp");
		linkFolder(other, skillDir);

		const result = installSkillForHost(root, getHostTarget("codex"));
		assert.equal(result.installed, false);
		assert.equal(result.skipped, true);
		assert.equal(result.warning, undefined);
		assert.match(result.note ?? "", /is a link to .*left as it is/);
		assert.deepEqual(readFilesBelow(other), files, "the other copy is untouched");

		// A second host linked to the same copy does not make it the installer's.
		linkFolder(other, path.join(root, ".claude", "skills", "unity-mcp"));
		assert.equal(installSkillForHost(root, getHostTarget("claude")).skipped, true);
		assert.equal(installSkillForHost(root, getHostTarget("codex")).skipped, true);
		assert.deepEqual(readFilesBelow(other), files, "still untouched");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(other, { recursive: true, force: true });
	}
});

test("installSkillForHost leaves a skill folder that a link higher up leads into a unity-mcp checkout", () => {
	const root = hostRootDir();
	const checkout = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-checkout-"));
	try {
		fs.writeFileSync(path.join(checkout, "package.json"), JSON.stringify({ name: "unity-mcp" }));
		const files = otherSkillCopy(path.join(checkout, "skills", "unity-mcp"));
		// .claude/skills links to the checkout's skills folder, so .claude/skills/unity-mcp is its skill source.
		linkFolder(path.join(checkout, "skills"), path.join(root, ".claude", "skills"));

		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.skipped, true);
		assert.match(result.note ?? "", /skill folder of a unity-mcp checkout/);
		assert.deepEqual(readFilesBelow(path.join(checkout, "skills", "unity-mcp")), files);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(checkout, { recursive: true, force: true });
	}
});

test("installSkillForHost updates the skill but leaves a linked references/ inside it as it is", () => {
	const root = hostRootDir();
	const other = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-other-refs-"));
	try {
		const files = otherSkillCopy(other);
		const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
		fs.mkdirSync(skillDir, { recursive: true });
		fs.writeFileSync(path.join(skillDir, "SKILL.md"), "old");
		linkFolder(path.join(other, "references"), path.join(skillDir, "references"));

		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true);
		assert.match(result.note ?? "", /^references in .* is a link, so the installer left it as it is\.$/);
		assert.equal(fs.readFileSync(path.join(skillDir, "SKILL.md"), "utf8"), fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8"));
		assert.ok(fs.lstatSync(path.join(skillDir, "references")).isSymbolicLink(), "the link stays a link");
		assert.deepEqual(readFilesBelow(other), files);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(other, { recursive: true, force: true });
	}
});

test("installSkillForHost does not write through or remove a link deeper in references/", () => {
	const root = hostRootDir();
	const guides = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-own-guides-"));
	try {
		fs.writeFileSync(path.join(guides, "README.md"), "my index");
		fs.writeFileSync(path.join(guides, "my-guide.md"), "mine");
		const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
		fs.mkdirSync(path.join(skillDir, "references"), { recursive: true });
		linkFolder(guides, path.join(skillDir, "references", "domains"));
		// A link the release does not ship is left too.
		linkFolder(guides, path.join(skillDir, "references", "extra-guides"));

		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true, result.warning);
		assert.match(result.note ?? "", /^references\/domains, references\/extra-guides in .* are links, so the installer left them as they are\.$/);
		assert.deepEqual(readFilesBelow(guides), { "README.md": "my index", "my-guide.md": "mine" }, "nothing copied into the linked folder");
		assert.ok(fs.lstatSync(path.join(skillDir, "references", "domains")).isSymbolicLink());
		assert.ok(fs.existsSync(path.join(skillDir, "references", "tools.md")), "the rest of references/ is installed");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(guides, { recursive: true, force: true });
	}
});

test("installSkillForHost updates a skill folder linked to another host's skill folder in the same project", () => {
	const root = hostRootDir();
	try {
		const shared = path.join(root, ".agents", "skills", "unity-mcp");
		fs.mkdirSync(path.join(shared, "references"), { recursive: true });
		fs.writeFileSync(path.join(shared, "SKILL.md"), "old");
		fs.writeFileSync(path.join(shared, "references", "stale-reference.md"), "old");
		linkFolder(shared, path.join(root, ".claude", "skills", "unity-mcp"));

		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true, result.warning);
		assert.equal(result.note, undefined);
		assert.equal(fs.readFileSync(path.join(shared, "SKILL.md"), "utf8"), fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8"));
		assert.deepEqual(filesBelow(path.join(shared, "references")), filesBelow(path.join(bundledSkillDir, "references")));
		assert.ok(fs.lstatSync(path.join(root, ".claude", "skills", "unity-mcp")).isSymbolicLink(), "the link stays");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost creates the other host's skill folder a link names when it does not exist yet", async () => {
	const root = hostRootDir();
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		for (const base of [root, project]) {
			const shared = path.join(base, ".agents", "skills", "unity-mcp");
			fs.mkdirSync(shared, { recursive: true });
			linkFolder(shared, path.join(base, ".claude", "skills", "unity-mcp"));
			fs.rmSync(shared, { recursive: true });
		}

		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true, result.warning ?? result.note);
		assert.equal(result.note, undefined);
		assert.equal(fs.readFileSync(path.join(root, ".agents", "skills", "unity-mcp", "SKILL.md"), "utf8"), fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8"));
		assert.ok(fs.lstatSync(path.join(root, ".claude", "skills", "unity-mcp")).isSymbolicLink(), "the link stays");

		// The same through unity_install_package, where Claude Code comes before Codex.
		const install = await installPackage({ projectPath: project, hosts: ["claude", "codex"] }, { env }) as Record<string, unknown>;
		const hosts = install.hosts as Array<Record<string, unknown>>;
		for (const host of hosts) assert.equal(host.skillSkipped, undefined, String(host.skillSkipped));
		assert.ok(fs.existsSync(path.join(project, ".agents", "skills", "unity-mcp", "references", "tools.md")));
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installSkillForHost reports a dropped folder it cannot remove while a process works inside it", async () => {
	const root = hostRootDir();
	const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
	const dropped = path.join(skillDir, "references", "dropped-topic");
	fs.mkdirSync(dropped, { recursive: true });
	fs.writeFileSync(path.join(dropped, "guide.md"), "old");
	// On Windows the working directory of a running process cannot be removed; elsewhere it can.
	const shell = processWorkingIn(dropped);
	try {
		await shellReady(shell);
		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true, result.warning);
		assert.ok(fs.existsSync(path.join(skillDir, "references", "tools.md")));
		if (process.platform === "win32") {
			assert.match(result.note ?? "", /^references\/dropped-topic in .* is no longer part of the skill but could not be removed while in use; a later reinstall removes it\.$/);
		} else {
			assert.equal(fs.existsSync(dropped), false);
			assert.equal(result.note, undefined);
		}
	} finally {
		await stopProcess(shell);
		fs.rmSync(root, { recursive: true, force: true, maxRetries: 5 });
	}
});

test("installSkillForHost replaces a hard-linked SKILL.md rather than writing through it", () => {
	const root = hostRootDir();
	try {
		const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
		fs.mkdirSync(skillDir, { recursive: true });
		const elsewhere = path.join(root, "my-SKILL.md");
		fs.writeFileSync(elsewhere, "mine");
		fs.linkSync(elsewhere, path.join(skillDir, "SKILL.md"));

		assert.equal(installSkillForHost(root, getHostTarget("claude")).installed, true);
		assert.equal(fs.readFileSync(elsewhere, "utf8"), "mine", "the other name keeps its content");
		assert.equal(fs.readFileSync(path.join(skillDir, "SKILL.md"), "utf8"), fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8"));
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost keeps the domain guides when their folder is spelled in another case", () => {
	const root = hostRootDir();
	try {
		for (const [id, references] of [
			["claude", path.join(root, ".claude", "skills", "unity-mcp", "references")],
			["cursor", path.join(root, ".cursor", "unity-mcp", "references")],
		] as const) {
			assert.equal(installSkillForHost(root, getHostTarget(id)).installed, true, id);
			fs.renameSync(path.join(references, "domains"), path.join(references, "Domains"));

			const result = installSkillForHost(root, getHostTarget(id));
			assert.equal(result.installed, true, `${id}: ${result.warning}`);
			// Case-insensitive volumes (Windows, macOS) rename "Domains" to the shipped spelling; elsewhere "domains" is created and "Domains" removed.
			assert.ok(fs.existsSync(path.join(references, "domains", "README.md")), `${id}: the domain guides are still there`);
			const names = fs.readdirSync(references).filter((name) => name.toLowerCase() === "domains");
			assert.deepEqual(names, ["domains"], `${id}: one domains folder, spelled as shipped`);
			assert.equal(result.note, undefined, id);
		}
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost replaces a file at the Cursor references sidecar", () => {
	const root = hostRootDir();
	try {
		const sidecar = path.join(root, ".cursor", "unity-mcp", "references");
		fs.mkdirSync(path.dirname(sidecar), { recursive: true });
		fs.writeFileSync(sidecar, "a stray file");

		const result = installSkillForHost(root, getHostTarget("cursor"));
		assert.equal(result.installed, true, result.warning);
		assert.deepEqual(filesBelow(sidecar), filesBelow(path.join(bundledSkillDir, "references")));
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost replaces a dangling link at the Cursor references sidecar", () => {
	const root = hostRootDir();
	try {
		const gone = path.join(root, "moved-away");
		fs.mkdirSync(gone);
		const sidecar = path.join(root, ".cursor", "unity-mcp", "references");
		linkFolder(gone, sidecar);
		fs.rmSync(gone, { recursive: true });

		const result = installSkillForHost(root, getHostTarget("cursor"));
		assert.equal(result.installed, true, result.warning);
		assert.equal(fs.lstatSync(sidecar).isSymbolicLink(), false, "a real folder now");
		assert.deepEqual(filesBelow(sidecar), filesBelow(path.join(bundledSkillDir, "references")));
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost still updates references/ while a process works inside it", async () => {
	const root = hostRootDir();
	const skillDir = path.join(root, ".claude", "skills", "unity-mcp");
	const references = path.join(skillDir, "references");
	fs.mkdirSync(path.join(references, "domains"), { recursive: true });
	fs.writeFileSync(path.join(references, "domains", "stale-guide.md"), "old");
	// On Windows a folder that is a process's working directory cannot be renamed.
	const shell = processWorkingIn(references);
	try {
		await shellReady(shell);
		const result = installSkillForHost(root, getHostTarget("claude"));
		assert.equal(result.installed, true, result.warning);
		assert.deepEqual(filesBelow(references), filesBelow(path.join(bundledSkillDir, "references")), "stale guide gone, the rest current");
	} finally {
		await stopProcess(shell);
		fs.rmSync(root, { recursive: true, force: true, maxRetries: 5 });
	}
});

test("installSkillForHost leaves a skill folder that links to the bundled skill as it is", () => {
	const root = hostRootDir();
	// A developer's clone: the host's skill folder is a link to the skill source itself.
	const source = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-skill-source-"));
	try {
		fs.mkdirSync(path.join(source, "references"), { recursive: true });
		fs.writeFileSync(path.join(source, "SKILL.md"), "---\nname: unity-mcp\n---\nbody\n");
		fs.writeFileSync(path.join(source, "references", "tools.md"), "tools");
		fs.writeFileSync(path.join(source, "references", "draft.md"), "work in progress, not committed");
		linkFolder(source, path.join(root, ".claude", "skills", "unity-mcp"));

		const result = installSkillForHost(root, getHostTarget("claude"), source);
		assert.equal(result.installed, true);
		assert.match(result.note ?? "", /links to the bundled skill/);
		assert.deepEqual(filesBelow(source), ["SKILL.md", "references/draft.md", "references/tools.md"], "the source is untouched");
		assert.deepEqual(fs.readdirSync(source).sort(), ["SKILL.md", "references"], "no staging folder in the source");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(source, { recursive: true, force: true });
	}
});

test("installSkillForHost ships references/ as a sidecar for single-file hosts and rewrites the paths", () => {
	const root = hostRootDir();
	try {
		for (const [id, rel] of [["cursor", [".cursor", "unity-mcp", "references"]], ["kiro", [".kiro", "unity-mcp", "references"]]] as const) {
			const sidecar = path.join(root, ...rel);
			// A guide removed upstream must not survive a reinstall.
			fs.mkdirSync(path.join(sidecar, "domains"), { recursive: true });
			fs.writeFileSync(path.join(sidecar, "domains", "stale-guide.md"), "old");

			const result = installSkillForHost(root, getHostTarget(id));
			assert.equal(result.installed, true, id);
			assert.equal(result.referencesPath, sidecar, id);
			assert.ok(fs.existsSync(path.join(sidecar, "tools.md")), `${id}: tools.md copied`);
			assert.ok(fs.existsSync(path.join(sidecar, "domains", "README.md")), `${id}: domain guides copied`);
			assert.equal(fs.existsSync(path.join(sidecar, "domains", "stale-guide.md")), false, `${id}: stale guide removed`);
			assert.deepEqual(fs.readdirSync(path.dirname(sidecar)), ["references"], `${id}: no staging or retired folder beside the sidecar`);

			const rendered = fs.readFileSync(result.skillPath ?? "", "utf8");
			const posix = rel.join("/");
			assert.ok(rendered.includes(`${posix}/tools.md`), `${id}: tool table path rewritten`);
			assert.ok(rendered.includes(`${posix}/domains/`), `${id}: domain guide path rewritten`);
			assert.equal(/(^|[^\w/.-])references\//m.test(rendered), false, `${id}: no dangling skill-relative references/ path`);
		}
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installSkillForHost writes a Cursor rule rather than copying SKILL.md", () => {
	const root = hostRootDir();
	try {
		const result = installSkillForHost(root, getHostTarget("cursor"));
		assert.equal(result.installed, true);

		const rulePath = path.join(root, ".cursor", "rules", "unity-mcp.mdc");
		assert.ok(fs.existsSync(rulePath));
		const rule = fs.readFileSync(rulePath, "utf8");
		assert.ok(rule.startsWith("---\n"), "must start with Cursor frontmatter");
		assert.match(rule, /alwaysApply: false/, "the skill must not be always-on");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installWorkerAgentForHost ships an agent only for Copilot", () => {
	const root = hostRootDir();
	try {
		const copilot = installWorkerAgentForHost(root, getHostTarget("vscode"));
		assert.equal(copilot.installed, true);
		assert.ok(fs.existsSync(path.join(root, ".github", "agents", "UnityWorker.agent.md")));

		for (const id of ["cursor", "claude"] as const) {
			const skipped = installWorkerAgentForHost(root, getHostTarget(id));
			assert.equal(skipped.installed, false);
			assert.equal(skipped.skipped, true);
			assert.equal(skipped.warning, undefined, "a skip is a note, never a warning");
			assert.ok(skipped.note);
		}
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

test("installWorkerAgentForHost never overwrites a tuned agent", () => {
	const root = hostRootDir();
	try {
		const target = path.join(root, ".github", "agents", "UnityWorker.agent.md");
		fs.mkdirSync(path.dirname(target), { recursive: true });
		fs.writeFileSync(target, "# hand-tuned");

		const result = installWorkerAgentForHost(root, getHostTarget("vscode"));
		assert.equal(result.installed, false);
		assert.equal(fs.readFileSync(target, "utf8"), "# hand-tuned");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
	}
});

// ─── Host root ────────────────────────────────────────────────

// The wrong-directory bug: editors read config from the folder they opened,
// which is the repo root, not the Unity project nested inside it.
test("resolveProjectContext puts editor config at the repo root when nested", () => {
	const repo = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-repo-"));
	try {
		fs.mkdirSync(path.join(repo, ".git"), { recursive: true });
		const project = path.join(repo, "UnityGame");
		fs.mkdirSync(path.join(project, "Assets"), { recursive: true });
		fs.mkdirSync(path.join(project, "ProjectSettings"), { recursive: true });
		fs.mkdirSync(path.join(project, "Packages"), { recursive: true });
		fs.writeFileSync(path.join(project, "Packages", "manifest.json"), "{}");

		const context = resolveProjectContext(project);
		assert.equal(context.hostRootIsRepoRoot, true);
		assert.equal(path.basename(context.hostRoot), path.basename(repo));
		assert.equal(context.projectPath, path.resolve(project));
	} finally {
		fs.rmSync(repo, { recursive: true, force: true });
	}
});

// ─── Backward compatibility ───────────────────────────────────

test("installPackage with no hosts arg still configures VS Code only", async () => {
	const project = makeUnityProject({ markers: [".vscode/settings.json"] });
	const env = tempHostEnv();
	try {
		const result = await installPackage({ projectPath: project }, { env }) as Record<string, unknown>;

		assert.deepEqual(result.selectedHosts, ["vscode"]);
		assert.equal(result.workspaceMcpUpdated, true);
		assert.ok(String(result.workspaceMcpPath).endsWith(path.join(".vscode", "mcp.json")));
		assert.ok(fs.existsSync(path.join(project, ".vscode", "mcp.json")));
		assert.ok(fs.existsSync(path.join(project, ".github", "skills", "unity-mcp", "SKILL.md")));

		// Nothing for editors the user has given no sign of using.
		assert.equal(fs.existsSync(path.join(project, ".cursor")), false);
		assert.equal(fs.existsSync(path.join(project, ".mcp.json")), false);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

/** A hermetic HostEnv: an empty temp home, so the real ~/.claude, %APPDATA%… are never read or written. */
function tempHostEnv(platform: NodeJS.Platform = process.platform): HostEnv & { cleanup: () => void } {
	const home = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-home-"));
	return {
		homeDir: home,
		platform,
		vars: { APPDATA: path.join(home, "AppData", "Roaming"), LOCALAPPDATA: path.join(home, "AppData", "Local") },
		cleanup: () => fs.rmSync(home, { recursive: true, force: true }),
	};
}

/**
 * Install warnings, less the one a source:"local" install gives when the temp
 * folder and this checkout are on different drives (the file: path is then
 * absolute): that depends on the machine, not on the code under test.
 */
function warningsBesidesCrossDrive(result: Record<string, unknown>): string[] {
	return (result.warnings as string[]).filter((w) => !w.includes("on different drives"));
}

function listFilesRecursive(dir: string): string[] {
	if (!fs.existsSync(dir)) return [];
	return fs.readdirSync(dir, { recursive: true, withFileTypes: true })
		.filter((d) => d.isFile())
		.map((d) => path.join(d.parentPath, d.name));
}

test("installPackage with hosts:all wires every project-level editor, touches no global file, and re-runs clean", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const result = await installPackage({ projectPath: project, hosts: "all" }, { env }) as Record<string, unknown>;
		assert.deepEqual(result.selectedHosts, ["vscode", "cursor", "claude", "kiro", "codex", "gemini", "antigravity", "zed"]);
		assert.deepEqual(warningsBesidesCrossDrive(result), []);
		assert.deepEqual(result.coexistence, []);

		assert.ok(fs.existsSync(path.join(project, ".vscode", "mcp.json")));
		assert.ok(fs.existsSync(path.join(project, ".cursor", "mcp.json")));
		assert.ok(fs.existsSync(path.join(project, ".mcp.json")));
		assert.ok(fs.existsSync(path.join(project, ".codex", "config.toml")));
		assert.ok(fs.existsSync(path.join(project, ".gemini", "settings.json")));
		assert.ok(fs.existsSync(path.join(project, ".agents", "mcp_config.json")));
		assert.ok(fs.existsSync(path.join(project, ".zed", "settings.json")));
		assert.ok(fs.existsSync(path.join(project, ".cursor", "rules", "unity-mcp.mdc")));
		assert.ok(fs.existsSync(path.join(project, ".claude", "skills", "unity-mcp", "SKILL.md")));
		assert.ok(fs.existsSync(path.join(project, ".agents", "skills", "unity-mcp", "SKILL.md")), "the shared .agents/skills copy");
		// Only Copilot needs the allowlist subagent.
		assert.equal(fs.existsSync(path.join(project, ".claude", "agents")), false);
		// "all" is not consent to edit machine-wide files.
		assert.deepEqual(listFilesRecursive(env.homeDir), []);

		const again = await installPackage({ projectPath: project, hosts: "all" }, { env }) as Record<string, unknown>;
		const changed = (again.hosts as Array<Record<string, unknown>>).filter((h) => h.mcpChanged);
		assert.deepEqual(changed, [], "a second run must not rewrite any config");
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage writes a user-level host only when it is named, pinning the project", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv("win32");
	try {
		const configPath = path.join(env.homeDir, "AppData", "Roaming", "Claude", "claude_desktop_config.json");
		fs.mkdirSync(path.dirname(configPath), { recursive: true });
		fs.writeFileSync(configPath, JSON.stringify({ preferences: { x: 1 }, mcpServers: { other: { command: "x" } } }, null, 2));

		const result = await installPackage({ projectPath: project, hosts: ["claude-desktop"] }, { env }) as Record<string, unknown>;
		const host = (result.hosts as Array<Record<string, unknown>>)[0];
		assert.equal(host.mcpConfigPath, configPath);
		assert.match(String(host.entryName), /^unity-mcp-/, "Claude Desktop entries are always per-project");
		assert.ok(String(host.mcpBackupPath).endsWith(".unity-mcp.bak"));
		assert.ok(fs.existsSync(`${configPath}.unity-mcp.bak`));

		const written = JSON.parse(fs.readFileSync(configPath, "utf8"));
		assert.deepEqual(written.preferences, { x: 1 });
		assert.deepEqual(written.mcpServers.other, { command: "x" });
		assert.equal(
			written.mcpServers[String(host.entryName)].env.UNITY_PROJECT_PATH.toLowerCase(),
			path.resolve(project).split(path.sep).join("/").toLowerCase(),
		);
		assert.match(String(host.skillSkipped), /no on-disk skills folder/);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage dryRun writes nothing and previews the entries", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const manifestBefore = fs.readFileSync(path.join(project, "Packages", "manifest.json"), "utf8");
		const result = await installPackage({ projectPath: project, hosts: ["codex", "cline"], dryRun: true }, { env }) as Record<string, unknown>;
		assert.equal(result.dryRun, true);
		assert.equal(fs.readFileSync(path.join(project, "Packages", "manifest.json"), "utf8"), manifestBefore);
		assert.equal(fs.existsSync(path.join(project, ".codex")), false);
		assert.equal(fs.existsSync(path.join(project, ".agents")), false);
		assert.deepEqual(listFilesRecursive(env.homeDir), []);
		const hosts = result.hosts as Array<Record<string, unknown>>;
		assert.ok(hosts.every((h) => h.mcpPreview !== undefined && h.mcpChanged === true));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage defers to the unity-mcp Claude Code plugin instead of duplicating it", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		fs.mkdirSync(path.join(env.homeDir, ".claude"), { recursive: true });
		fs.writeFileSync(path.join(env.homeDir, ".claude", "settings.json"), JSON.stringify({
			enabledPlugins: { "unity-mcp@unity-mcp": true, "unity@unity-agent-plugin": true },
		}));

		const result = await installPackage({ projectPath: project, hosts: ["claude"] }, { env }) as Record<string, unknown>;
		assert.equal(fs.existsSync(path.join(project, ".mcp.json")), false);
		assert.equal(fs.existsSync(path.join(project, ".claude", "skills")), false);
		const host = (result.hosts as Array<Record<string, unknown>>)[0];
		assert.match(String(host.mcpSkipped), /plugin/);
		assert.match(String(host.skillSkipped), /plugin/);
		const kinds = (result.coexistence as Array<Record<string, unknown>>).map((f) => f.kind).sort();
		assert.deepEqual(kinds, ["unity-mcp-claude-plugin", "unity-official-claude-plugin"]);
		assert.deepEqual(warningsBesidesCrossDrive(result), [], "coexisting plugins are notes, not warnings");

		await installPackage({ projectPath: project, hosts: ["claude"], allowDuplicate: true }, { env });
		assert.ok(fs.existsSync(path.join(project, ".mcp.json")), "allowDuplicate writes it anyway");
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage reports a skill folder it left alone because it is a link", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	const other = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-other-copy-"));
	try {
		const files = otherSkillCopy(other);
		linkFolder(other, path.join(project, ".agents", "skills", "unity-mcp"));

		const result = await installPackage({ projectPath: project, hosts: ["codex"] }, { env }) as Record<string, unknown>;
		const host = (result.hosts as Array<Record<string, unknown>>)[0];
		assert.match(String(host.skillSkipped), /is a link to .*left as it is/);
		assert.equal(host.skillPath, undefined);
		assert.equal((result.notes as string[]).filter((note) => note === host.skillSkipped).length, 1, "the reason reaches the notes once");
		assert.deepEqual(readFilesBelow(other), files);

		const preview = await installPackage({ projectPath: project, hosts: ["codex"], dryRun: true }, { env }) as Record<string, unknown>;
		const previewHost = (preview.hosts as Array<Record<string, unknown>>)[0];
		assert.equal(previewHost.skillSkipped, host.skillSkipped, "dryRun previews the same skip");
		assert.equal(previewHost.skillPath, undefined);
	} finally {
		fs.rmSync(other, { recursive: true, force: true });
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage reports a competing Unity server without removing it", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const coplay = { command: "uvx", args: ["--from", "mcpforunityserver", "mcp-for-unity", "--transport", "stdio"] };
		fs.mkdirSync(path.join(project, ".cursor"), { recursive: true });
		fs.writeFileSync(path.join(project, ".cursor", "mcp.json"), JSON.stringify({ mcpServers: { unityMCP: coplay } }));

		const result = await installPackage({ projectPath: project, hosts: ["cursor"] }, { env }) as Record<string, unknown>;
		const findings = result.coexistence as Array<Record<string, unknown>>;
		assert.equal(findings.length, 1);
		assert.equal(findings[0].kind, "coplay-mcp-for-unity");
		assert.equal(findings[0].server, "unityMCP");
		assert.ok((result.warnings as string[]).some((w) => w.includes("unityMCP")));
		const written = JSON.parse(fs.readFileSync(path.join(project, ".cursor", "mcp.json"), "utf8"));
		assert.deepEqual(written.mcpServers.unityMCP, coplay, "the competitor stays");
		assert.ok(written.mcpServers["unity-mcp"]);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("otherUnityServersCheck grades findings", () => {
	assert.equal(otherUnityServersCheck([], { claudeProjectEntry: false }).status, "ok");
	const plugin = { host: "claude" as const, server: "unity-mcp@unity-mcp", kind: "unity-mcp-claude-plugin" as const, configPath: "s.json", advice: "a" };
	assert.equal(otherUnityServersCheck([plugin], { claudeProjectEntry: false }).status, "info");
	assert.equal(otherUnityServersCheck([plugin], { claudeProjectEntry: true }).status, "warn", "plugin + .mcp.json = two bridges");
	const unityCli = { host: "cursor" as const, server: "unity", kind: "unity-official-cli" as const, configPath: "m.json", advice: "b" };
	const check = otherUnityServersCheck([unityCli], { claudeProjectEntry: false });
	assert.equal(check.status, "warn");
	assert.equal(check.name, "other-unity-servers");
	assert.equal(check.fix, "b");
});

// ─── Shared installs (registry pin, embedded copy) ────────────

function readManifestDependency(project: string): unknown {
	const manifest = JSON.parse(fs.readFileSync(path.join(project, "Packages", "manifest.json"), "utf8"));
	return manifest.dependencies["com.mcp.unity-mcp"];
}

function pinFromRegistry(project: string, version: string): void {
	fs.writeFileSync(
		path.join(project, "Packages", "manifest.json"),
		JSON.stringify({ dependencies: { "com.mcp.unity-mcp": version } }, null, 2),
	);
}

test("classifyPackageSource tells the install kinds apart", () => {
	const project = makeUnityProject();
	const packagesDir = path.join(project, "Packages");
	try {
		assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", null, "file:../x"), null);
		assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", "file:../x", "file:../x"), "local");
		assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", "0.10.1", "file:../x"), "registry");
		assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", "1.0.0-exp.2", "file:../x"), "registry");
		assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", "file:../elsewhere", "file:../x"), "other");

		fs.mkdirSync(path.join(packagesDir, "com.mcp.unity-mcp"));
		fs.writeFileSync(path.join(packagesDir, "com.mcp.unity-mcp", "package.json"), "{}");
		assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", "0.10.1", "file:../x"), "embedded");
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("installPackage keeps a registry pin unless a source is named", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		pinFromRegistry(project, "0.10.1");
		const kept = await installPackage({ projectPath: project }, { env }) as Record<string, unknown>;
		assert.equal(readManifestDependency(project), "0.10.1");
		assert.equal(kept.installedPackageReference, "0.10.1");
		assert.ok((kept.notes as string[]).some((n) => n.includes("Kept the registry install")));

		const replaced = await installPackage({ projectPath: project, source: "github" }, { env }) as Record<string, unknown>;
		assert.match(String(readManifestDependency(project)), /^https:\/\/github\.com\//);
		assert.ok((replaced.warnings as string[]).some((w) => w.includes("Replaced the registry install")));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage leaves the manifest alone for an embedded package", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		fs.mkdirSync(path.join(project, "Packages", "com.mcp.unity-mcp"));
		fs.writeFileSync(path.join(project, "Packages", "com.mcp.unity-mcp", "package.json"), "{}");
		await installPackage({ projectPath: project }, { env });
		assert.equal(readManifestDependency(project), undefined);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

// Regression: one host's failure (EPERM, EISDIR…) aborted every host after it.
test("installPackage reports a per-host error and still configures the remaining hosts", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		// A directory where cursor's config file should be: reading it throws.
		fs.mkdirSync(path.join(project, ".cursor", "mcp.json"), { recursive: true });
		const result = await installPackage({ projectPath: project, hosts: ["cursor", "vscode"] }, { env }) as Record<string, unknown>;
		const hosts = result.hosts as Array<Record<string, unknown>>;
		const cursor = hosts.find((h) => h.host === "cursor");
		const vscode = hosts.find((h) => h.host === "vscode");
		assert.ok(typeof cursor?.error === "string" && cursor.error.length > 0, "cursor reports its error");
		assert.ok((result.warnings as string[]).some((w) => w.startsWith("Cursor")));
		assert.equal(vscode?.mcpUpdated, true, "vscode still configured");
		assert.ok(fs.existsSync(path.join(project, ".vscode", "mcp.json")));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

const bundledPluginVersion: string = JSON.parse(
	fs.readFileSync(path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "unity-plugin", "package.json"), "utf8"),
).version;

function embedOldPlugin(project: string): string {
	const dir = path.join(project, "Packages", "com.mcp.unity-mcp");
	fs.mkdirSync(path.join(dir, "Editor"), { recursive: true });
	fs.writeFileSync(path.join(dir, "package.json"), JSON.stringify({ name: "com.mcp.unity-mcp", version: "0.0.1" }));
	fs.writeFileSync(path.join(dir, "Editor", "DroppedUpstream.cs"), "// gone in later versions");
	return dir;
}

test("compareVersions orders numerically and ignores prerelease tags", () => {
	assert.equal(compareVersions("0.6.1", "0.10.1"), -1);
	assert.equal(compareVersions("0.10.1", "0.6.1"), 1);
	assert.equal(compareVersions("1.2.0", "1.2"), 0);
	assert.equal(compareVersions("1.0.0-exp.2", "1.0.0"), 0);
});

const gitAvailable = (() => {
	try {
		child_process.execFileSync("git", ["--version"], { stdio: "ignore", windowsHide: true });
		return true;
	} catch {
		return false;
	}
})();

/** Replaces makeUnityProject's placeholder .git with a real repository holding one commit of everything. */
function commitAll(project: string): void {
	fs.rmSync(path.join(project, ".git"), { recursive: true, force: true });
	const git = (...args: string[]) => child_process.execFileSync("git", args, { cwd: project, stdio: "ignore", windowsHide: true });
	git("init", "-q");
	git("-c", "user.name=t", "-c", "user.email=t@t", "-c", "core.autocrlf=false", "add", "-A");
	git("-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "init");
}

test("installPackage warns about an outdated embedded package but leaves it alone", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const dir = embedOldPlugin(project);
		const result = await installPackage({ projectPath: project }, { env }) as Record<string, unknown>;
		assert.ok((result.warnings as string[]).some((w) => w.includes("updateEmbedded:true")));
		assert.equal(JSON.parse(fs.readFileSync(path.join(dir, "package.json"), "utf8")).version, "0.0.1");
		assert.deepEqual(result.embeddedPackage, { previousVersion: "0.0.1", version: "0.0.1", updated: false });
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage updateEmbedded replaces a tracked, clean copy in place and drops removed files", { skip: !gitAvailable && "git not installed" }, async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const dir = embedOldPlugin(project);
		commitAll(project);
		const result = await installPackage({ projectPath: project, updateEmbedded: true }, { env }) as Record<string, unknown>;
		const embedded = result.embeddedPackage as Record<string, unknown>;
		assert.equal(embedded.updated, true);
		assert.equal(embedded.version, bundledPluginVersion);
		assert.equal(embedded.gitState, "clean");
		assert.equal(embedded.backupDir, undefined, "a tracked, clean copy needs no backup");
		assert.equal(fs.existsSync(path.join(dir, "Editor", "DroppedUpstream.cs")), false);
		const files = embedded.files as EmbeddedPackageFiles;
		assert.deepEqual([files.removed, files.removedPaths, files.unchanged], [1, ["Editor/DroppedUpstream.cs"], 0]);
		assert.equal(files.written, filesBelow(path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "unity-plugin")).length, "every bundled file differs from the old copy");
		assert.equal(files.writtenPaths!.length, 20, "the first 20 are named");
		assert.ok((result.notes as string[]).some((n) => n.includes(`Updated the embedded package 0.0.1 to ${bundledPluginVersion}: wrote ${files.written} files, removed 1, left 0 unchanged.`)), JSON.stringify(result.notes));
		assert.equal(readManifestDependency(project), undefined);
		assert.ok(!(result.warnings as string[]).some((w) => w.includes("older than the bundled")));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

// Regression: a .git ancestor was taken as "history is the backup", so
// uncommitted local files in the embedded package were deleted for good.
test("installPackage updateEmbedded backs up a copy with uncommitted changes even under git", { skip: !gitAvailable && "git not installed" }, async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const dir = embedOldPlugin(project);
		commitAll(project);
		fs.writeFileSync(path.join(dir, "Editor", "LocalOnly.cs"), "// not committed");
		const result = await installPackage({ projectPath: project, updateEmbedded: true }, { env }) as Record<string, unknown>;
		const embedded = result.embeddedPackage as Record<string, unknown>;
		assert.equal(embedded.updated, true);
		assert.equal(embedded.gitState, "dirty");
		const backupDir = String(embedded.backupDir);
		assert.equal(fs.readFileSync(path.join(backupDir, "Editor", "LocalOnly.cs"), "utf8"), "// not committed");
		assert.ok((result.notes as string[]).some((n) => n.includes(backupDir) && n.includes("uncommitted")));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage updateEmbedded backs up a copy that a repository does not track", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		// makeUnityProject's placeholder .git is not a real repository.
		embedOldPlugin(project);
		const result = await installPackage({ projectPath: project, updateEmbedded: true }, { env }) as Record<string, unknown>;
		const embedded = result.embeddedPackage as Record<string, unknown>;
		assert.notEqual(embedded.gitState, "clean");
		assert.ok(fs.existsSync(path.join(String(embedded.backupDir), "Editor", "DroppedUpstream.cs")));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

// Regression: updateEmbedded downgraded 9.9.9 to the bundled version.
test("installPackage updateEmbedded refuses to downgrade a newer embedded copy unless forced", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const dir = embedOldPlugin(project);
		fs.writeFileSync(path.join(dir, "package.json"), JSON.stringify({ name: "com.mcp.unity-mcp", version: "9.9.9" }));
		const refused = await installPackage({ projectPath: project, updateEmbedded: true }, { env }) as Record<string, unknown>;
		assert.equal((refused.embeddedPackage as Record<string, unknown>).updated, false);
		assert.ok((refused.warnings as string[]).some((w) => w.includes("newer than the bundled") && w.includes("force:true")));
		assert.equal(JSON.parse(fs.readFileSync(path.join(dir, "package.json"), "utf8")).version, "9.9.9");
		assert.ok(fs.existsSync(path.join(dir, "Editor", "DroppedUpstream.cs")));

		const forced = await installPackage({ projectPath: project, updateEmbedded: true, force: true }, { env }) as Record<string, unknown>;
		const embedded = forced.embeddedPackage as Record<string, unknown>;
		assert.equal(embedded.updated, true);
		assert.equal(embedded.version, bundledPluginVersion);
		assert.ok(fs.existsSync(path.join(String(embedded.backupDir), "package.json")), "the downgraded copy is backed up");
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage updateEmbedded backs up the old copy outside version control", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		fs.rmSync(path.join(project, ".git"), { recursive: true, force: true });
		embedOldPlugin(project);
		const result = await installPackage({ projectPath: project, updateEmbedded: true }, { env }) as Record<string, unknown>;
		const backupDir = (result.embeddedPackage as Record<string, unknown>).backupDir as string;
		assert.match(path.basename(backupDir), /^com\.mcp\.unity-mcp-0\.0\.1-/);
		assert.equal(fs.existsSync(path.join(backupDir, "Editor", "DroppedUpstream.cs")), true);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

// ─── Embedded package updates: only what changed is written ───

const OLD_TIME = new Date("2020-01-01T00:00:00Z");
const BUNDLE_TIME = new Date("2021-01-01T00:00:00Z");

/** Sets the file times of every file below `dir`. */
function backDate(dir: string, time: Date): void {
	for (const rel of filesBelow(dir)) fs.utimesSync(path.join(dir, rel), time, time);
}

function writeFiles(dir: string, files: Record<string, string>): void {
	for (const [rel, text] of Object.entries(files)) {
		fs.mkdirSync(path.dirname(path.join(dir, rel)), { recursive: true });
		fs.writeFileSync(path.join(dir, rel), text);
	}
}

/**
 * A bundled package for updateEmbeddedPackage, its files dated 2021: a copy
 * that kept the bundle's file times (as a plain copy does on Windows and
 * macOS) would look older than a compile run after the install.
 */
function makeBundle(files: Record<string, string>): { dir: string; info: { name: string; version: string | null; packageDir: string; manifestPath: string } } {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-bundle-"));
	writeFiles(dir, files);
	backDate(dir, BUNDLE_TIME);
	const version = JSON.parse(files["package.json"]).version as string;
	return { dir, info: { name: "com.mcp.unity-mcp", version, packageDir: dir, manifestPath: path.join(dir, "package.json") } };
}

const BUNDLE_FILES: Record<string, string> = {
	"package.json": JSON.stringify({ name: "com.mcp.unity-mcp", version: "2.0.0" }),
	"Editor/Changed.cs": "class Changed { int v = 2; }\n",
	"Editor/Same.cs": "class Same {}\n",
	"Editor/Same.cs.meta": "fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n",
	"Runtime/Player.cs": "class Player {}\n",
	"Runtime/UnityMCP.Runtime.asmdef": "{ \"name\": \"UnityMCP.Runtime\" }\n",
};

/** Whether this temp folder's volume ignores case (Windows, macOS by default). */
function caseInsensitiveTemp(): boolean {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-case-"));
	try {
		fs.writeFileSync(path.join(dir, "a"), "");
		return fs.existsSync(path.join(dir, "A"));
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
}

const sameTime = (file: string, time: Date) => Math.abs(fs.statSync(file).mtimeMs - time.getTime()) < 2_000;

test("updateEmbeddedPackage writes only the files that changed, gives them the time of the install and keeps the times of the rest", { skip: !gitAvailable && "git not installed" }, () => {
	const project = makeUnityProject();
	const bundle = makeBundle(BUNDLE_FILES);
	try {
		const dir = path.join(project, "Packages", "com.mcp.unity-mcp");
		writeFiles(dir, {
			...BUNDLE_FILES,
			"package.json": JSON.stringify({ name: "com.mcp.unity-mcp", version: "1.0.0" }),
			"Editor/Changed.cs": "class Changed { int v = 1; }\n",
			"Editor/Dropped.cs": "class Dropped {}\n",
		});
		commitAll(project);
		backDate(dir, OLD_TIME);
		const started = Date.now();

		const result = updateEmbeddedPackage(resolveProjectContext(project), bundle.info);
		assert.equal(result.updated, true);
		assert.equal(result.version, "2.0.0");
		assert.equal(result.gitState, "clean");
		assert.equal(result.backupDir, undefined);
		assert.equal(result.warning, undefined);
		const files = result.files!;
		assert.deepEqual([files.written, files.removed, files.unchanged, files.renamed], [2, 1, 4, undefined]);
		assert.deepEqual([...files.writtenPaths!].sort(), ["Editor/Changed.cs", "package.json"]);
		assert.deepEqual(files.removedPaths, ["Editor/Dropped.cs"]);
		assert.deepEqual(readFilesBelow(dir), readFilesBelow(bundle.dir), "the copy is the bundle, byte for byte");
		for (const rel of ["Editor/Same.cs", "Editor/Same.cs.meta", "Runtime/Player.cs", "Runtime/UnityMCP.Runtime.asmdef"]) {
			assert.ok(sameTime(path.join(dir, rel), OLD_TIME), `${rel} is untouched and keeps its time`);
		}
		for (const rel of ["Editor/Changed.cs", "package.json"]) {
			const mtime = fs.statSync(path.join(dir, rel)).mtimeMs;
			// Not the bundle's 2021 time: a written file is newer than any compile before the install.
			assert.ok(mtime >= started - 2_000, `${rel} carries the time of the install, not ${new Date(mtime).toISOString()}`);
		}
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		fs.rmSync(bundle.dir, { recursive: true, force: true });
	}
});

test("updateEmbedded leaves a copy that already matches alone: no write, no backup, and the note says so", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		// makeUnityProject's placeholder .git is no repository: a copy that changed would be backed up.
		const dir = path.join(project, "Packages", "com.mcp.unity-mcp");
		fs.cpSync(path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "unity-plugin"), dir, { recursive: true });
		backDate(dir, OLD_TIME);

		const result = await installPackage({ projectPath: project, updateEmbedded: true }, { env }) as Record<string, unknown>;
		const embedded = result.embeddedPackage as Record<string, unknown>;
		assert.equal(embedded.updated, false);
		assert.equal(embedded.backupDir, undefined);
		assert.equal(fs.existsSync(path.join(project, ".unity-mcp-backups")), false, "nothing to back up");
		const files = embedded.files as EmbeddedPackageFiles;
		assert.deepEqual([files.written, files.removed, files.writtenPaths], [0, 0, undefined]);
		assert.equal(files.unchanged, filesBelow(dir).length);
		assert.ok(filesBelow(dir).every((rel) => sameTime(path.join(dir, rel), OLD_TIME)), "every file keeps its time");
		assert.ok((result.notes as string[]).includes(`The embedded package already matches the bundled ${bundledPluginVersion}; nothing was written.`), JSON.stringify(result.notes));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("updateEmbedded with dryRun counts what it would write and remove, and changes nothing", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		const dir = embedOldPlugin(project);
		const before = readFilesBelow(dir);
		const result = await installPackage({ projectPath: project, updateEmbedded: true, dryRun: true }, { env }) as Record<string, unknown>;
		const embedded = result.embeddedPackage as Record<string, unknown>;
		const files = embedded.files as EmbeddedPackageFiles;
		assert.equal(embedded.updated, false);
		assert.deepEqual([files.removed, files.removedPaths, files.unchanged], [1, ["Editor/DroppedUpstream.cs"], 0]);
		assert.ok((result.notes as string[]).includes(`dryRun: would update the embedded package 0.0.1 to ${bundledPluginVersion}: write ${files.written} files, remove 1, leave 0 unchanged.`), JSON.stringify(result.notes));
		assert.deepEqual(readFilesBelow(dir), before, "nothing written");
		assert.equal(fs.existsSync(path.join(project, ".unity-mcp-backups")), false);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("updateEmbeddedPackage rewrites a CRLF copy of LF files once: same text, other bytes", () => {
	const project = makeUnityProject();
	const bundle = makeBundle(BUNDLE_FILES);
	try {
		const dir = path.join(project, "Packages", "com.mcp.unity-mcp");
		writeFiles(dir, Object.fromEntries(Object.entries(BUNDLE_FILES).map(([rel, text]) => [rel, text.replace(/\n/g, "\r\n")])));
		const preview = updateEmbeddedPackage(resolveProjectContext(project), bundle.info, { dryRun: true });
		const changed = Object.keys(BUNDLE_FILES).filter(key => BUNDLE_FILES[key].includes("\n"));
		assert.equal(preview.files!.lineEndingOnly, changed.length);
		assert.deepEqual(preview.files!.lineEndingOnlyPaths?.slice().sort(), changed.sort());
		const first = updateEmbeddedPackage(resolveProjectContext(project), bundle.info);
		assert.equal(first.files!.lineEndingOnly, preview.files!.lineEndingOnly);
		assert.deepEqual([first.files!.written, first.files!.unchanged], [Object.values(BUNDLE_FILES).filter((text) => text.includes("\n")).length, 1]);
		assert.deepEqual(readFilesBelow(dir), readFilesBelow(bundle.dir));
		const second = updateEmbeddedPackage(resolveProjectContext(project), bundle.info);
		assert.deepEqual([second.updated, second.files!.written, second.backupDir], [false, 0, undefined]);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		fs.rmSync(bundle.dir, { recursive: true, force: true });
	}
});

test("updateEmbeddedPackage restores the shipped spelling of a file and a folder on a case-insensitive volume", { skip: !caseInsensitiveTemp() && "the temp folder's volume is case-sensitive" }, () => {
	const project = makeUnityProject();
	const bundle = makeBundle(BUNDLE_FILES);
	try {
		const dir = path.join(project, "Packages", "com.mcp.unity-mcp");
		writeFiles(dir, BUNDLE_FILES);
		fs.renameSync(path.join(dir, "Editor", "Same.cs"), path.join(dir, "Editor", "same.cs"));
		fs.renameSync(path.join(dir, "Runtime"), path.join(dir, "runtime"));
		fs.writeFileSync(path.join(dir, "package.json"), JSON.stringify({ name: "com.mcp.unity-mcp", version: "1.0.0" }));
		backDate(dir, OLD_TIME);

		const result = updateEmbeddedPackage(resolveProjectContext(project), bundle.info);
		assert.equal(result.warning, undefined);
		assert.deepEqual([result.files!.written, result.files!.removed, result.files!.renamed], [2, 0, 1]);
		assert.deepEqual([...result.files!.writtenPaths!].sort(), ["Editor/Same.cs", "package.json"]);
		assert.deepEqual(fs.readdirSync(dir).sort(), ["Editor", "Runtime", "package.json"]);
		assert.deepEqual(fs.readdirSync(path.join(dir, "Editor")).sort(), ["Changed.cs", "Same.cs", "Same.cs.meta"]);
		assert.ok(sameTime(path.join(dir, "Runtime", "Player.cs"), OLD_TIME), "a renamed folder's matching files keep their times");
		assert.deepEqual(readFilesBelow(dir), readFilesBelow(bundle.dir));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		fs.rmSync(bundle.dir, { recursive: true, force: true });
	}
});

test("updateEmbeddedPackage replaces a changed read-only file and does not copy the bundle's read-only attribute", () => {
	const project = makeUnityProject();
	const bundle = makeBundle(BUNDLE_FILES);
	try {
		const dir = path.join(project, "Packages", "com.mcp.unity-mcp");
		writeFiles(dir, { ...BUNDLE_FILES, "Editor/Changed.cs": "class Changed { int v = 1; }\n" });
		fs.chmodSync(path.join(dir, "Editor", "Changed.cs"), 0o444);
		// A read-only source, as a Perforce workspace leaves it.
		fs.rmSync(path.join(dir, "Runtime", "Player.cs"));
		fs.chmodSync(path.join(bundle.dir, "Runtime", "Player.cs"), 0o444);

		const result = updateEmbeddedPackage(resolveProjectContext(project), bundle.info);
		assert.deepEqual([...result.files!.writtenPaths!].sort(), ["Editor/Changed.cs", "Runtime/Player.cs"]);
		assert.deepEqual(readFilesBelow(dir), readFilesBelow(bundle.dir));
		fs.accessSync(path.join(dir, "Runtime", "Player.cs"), fs.constants.W_OK);
	} finally {
		fs.chmodSync(path.join(bundle.dir, "Runtime", "Player.cs"), 0o644);
		fs.rmSync(project, { recursive: true, force: true });
		fs.rmSync(bundle.dir, { recursive: true, force: true });
	}
});

test("updateEmbeddedPackage leaves a link inside the copy as it is and says so", () => {
	const project = makeUnityProject();
	const bundle = makeBundle(BUNDLE_FILES);
	const elsewhere = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-linked-runtime-"));
	try {
		const dir = path.join(project, "Packages", "com.mcp.unity-mcp");
		writeFiles(dir, { ...BUNDLE_FILES, "package.json": JSON.stringify({ name: "com.mcp.unity-mcp", version: "1.0.0" }) });
		fs.rmSync(path.join(dir, "Runtime"), { recursive: true });
		writeFiles(elsewhere, { "Player.cs": "class TheirPlayer {}\n" });
		linkFolder(elsewhere, path.join(dir, "Runtime"));

		const result = updateEmbeddedPackage(resolveProjectContext(project), bundle.info);
		assert.equal(result.updated, true);
		assert.match(result.warning ?? "", /^Runtime in .* is a link, so the installer left it as it is\.$/);
		assert.deepEqual(readFilesBelow(elsewhere), { "Player.cs": "class TheirPlayer {}\n" }, "nothing written through the link");
		// The placeholder .git is no repository: backed up, without the link it leaves alone.
		assert.ok(result.backupDir && fs.existsSync(path.join(result.backupDir, "package.json")), JSON.stringify(result));
		assert.equal(fs.existsSync(path.join(result.backupDir, "Runtime")), false);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		fs.rmSync(bundle.dir, { recursive: true, force: true });
		fs.rmSync(elsewhere, { recursive: true, force: true });
	}
});

test("installPackage rejects an unknown host by name", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		await assert.rejects(
			() => installPackage({ projectPath: project, hosts: ["emacs"] }, { env }) as Promise<unknown>,
			/Unknown host "emacs"/,
		);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

// ─── Package references: other drives, git URLs, Claude Code's plugin cache ──

const SERVER_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
/** What source:"github" writes: the git URL pinned to the bundled release. */
const pinnedGitUrl = `${UNITY_PACKAGE_GIT_URL}#v${bundledPluginVersion}`;
const gitPackagePath = /\?path=([^#]+)$/.exec(UNITY_PACKAGE_GIT_URL)?.[1] ?? "";

function setDependency(project: string, reference: string): void {
	fs.writeFileSync(
		path.join(project, "Packages", "manifest.json"),
		JSON.stringify({ dependencies: { "com.mcp.unity-mcp": reference } }, null, 2),
	);
}

test("computePackageReference writes an absolute file: path when the project and the server are on different drives", () => {
	const win = path.win32;
	const packages = win.normalize("C:/Projects/SpaceGame/Packages");
	assert.equal(computePackageReference(packages, win.normalize("C:/Tools/unity-mcp/unity-plugin"), win), "file:../../../Tools/unity-mcp/unity-plugin");
	assert.equal(computePackageReference(packages, win.normalize("D:/Tools/unity-mcp/unity-plugin"), win), "file:D:/Tools/unity-mcp/unity-plugin");
	assert.equal(computePackageReference(win.normalize("c:/Projects/SpaceGame/Packages"), win.normalize("C:/Projects/unity-mcp/unity-plugin"), win), "file:../../unity-mcp/unity-plugin", "the drive letter's case names the same drive");
	assert.equal(computePackageReference("/home/me/SpaceGame/Packages", "/opt/unity-mcp/unity-plugin", path.posix), "file:../../../../opt/unity-mcp/unity-plugin");

	assert.equal(isAbsoluteFileReference("file:D:/Tools/unity-mcp/unity-plugin"), true);
	assert.equal(isAbsoluteFileReference("file:/opt/unity-mcp/unity-plugin"), true);
	assert.equal(isAbsoluteFileReference("file:../../unity-mcp/unity-plugin"), false);
	assert.equal(isAbsoluteFileReference(UNITY_PACKAGE_GIT_URL), false);

	// What unity_install_package warns about the reference it writes.
	const crossDrive = crossDriveReferenceWarning(computePackageReference(packages, win.normalize("D:/Tools/unity-mcp/unity-plugin"), win));
	assert.match(crossDrive ?? "", /^The project and this server are on different drives, so file:D:\/Tools\/unity-mcp\/unity-plugin is an absolute path that works only on this machine\./);
	assert.match(crossDrive ?? "", /source:"github"/);
	assert.equal(crossDriveReferenceWarning(computePackageReference(packages, win.normalize("C:/Tools/unity-mcp/unity-plugin"), win)), null, "same drive: a relative path, no warning");
});

test("fileReferenceRequiredFile resolves a file: path against Packages/ to the package.json Unity needs", () => {
	const packages = path.resolve("/work/SpaceGame/Packages");
	assert.equal(fileReferenceRequiredFile(packages, "file:../../unity-mcp/unity-plugin"), path.resolve("/work/unity-mcp/unity-plugin/package.json"));
	assert.equal(fileReferenceRequiredFile(packages, "file:../Tarballs/com.mcp.unity-mcp-1.0.0.tgz"), path.resolve("/work/SpaceGame/Tarballs/com.mcp.unity-mcp-1.0.0.tgz"), "a tarball is the file itself");
	assert.equal(fileReferenceRequiredFile(packages, UNITY_PACKAGE_GIT_URL), null);
	assert.equal(fileReferenceRequiredFile(packages, "1.0.0"), null);
});

test("classifyPackageSource counts every spelling of the package's git URL, pinned or not, as a GitHub install", () => {
	const project = makeUnityProject();
	const packagesDir = path.join(project, "Packages");
	try {
		const base = REPO_IDENTITY.repositoryUrl;
		for (const reference of [
			UNITY_PACKAGE_GIT_URL,
			pinnedGitUrl,
			`${base}?path=/${gitPackagePath}/#main`,
			`${base.replace("https://github.com", "HTTPS://GITHUB.COM")}.git/?path=${gitPackagePath}#v0.0.1`,
		]) {
			assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", reference, "file:../x"), "github", reference);
		}
		assert.equal(classifyPackageSource(packagesDir, "com.mcp.unity-mcp", "https://github.com/someone/else.git?path=unity-plugin#v1.0.0", "file:../x"), "other");
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("installPackage source:\"github\" pins the git URL to this release, and keeps an equivalent URL with that tag unchanged", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		assert.equal(pinnedGitUrl, unityPackageGitUrlForVersion(bundledPluginVersion));
		assert.match(pinnedGitUrl, /\?path=[^#]+#v\d/, "the path comes before the revision");
		const first = await installPackage({ projectPath: project, source: "github" }, { env }) as Record<string, unknown>;
		assert.equal(readManifestDependency(project), pinnedGitUrl);
		assert.equal(first.installedPackageReference, pinnedGitUrl);
		assert.deepEqual(first.warnings, []);

		// Another spelling of the same URL with exactly this tag: left as it is written.
		const spelled = pinnedGitUrl.replace(".git?path=", "?path=/");
		setDependency(project, spelled);
		const manifestPath = path.join(project, "Packages", "manifest.json");
		const before = fs.readFileSync(manifestPath, "utf8");
		const again = await installPackage({ projectPath: project, source: "github" }, { env }) as Record<string, unknown>;
		assert.equal(again.installedPackageReference, spelled);
		assert.equal(fs.readFileSync(manifestPath, "utf8"), before, "the manifest is not rewritten");
		assert.ok((again.notes as string[]).some((n) => n.includes("already installs this release") && n.includes("left unchanged")));
		assert.deepEqual(again.warnings, []);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage keeps a git URL install unless a source is named, and says how to move it to this release", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	try {
		for (const [reference, pinNote] of [
			[UNITY_PACKAGE_GIT_URL, /not pinned to a release/],
			[`${UNITY_PACKAGE_GIT_URL}#v0.0.1`, /pinned to #v0\.0\.1/],
			[pinnedGitUrl, null],
		] as const) {
			setDependency(project, reference);
			const kept = await installPackage({ projectPath: project }, { env }) as Record<string, unknown>;
			assert.equal(readManifestDependency(project), reference, "a re-run never turns a git URL install into a file: path");
			assert.equal(kept.installedPackageReference, reference);
			const notes = kept.notes as string[];
			assert.ok(notes.some((n) => n.startsWith("Kept the git URL install") && n.includes('source:"local"')), reference);
			const moveNotes = notes.filter((n) => n.includes('source:"github"'));
			if (pinNote) {
				assert.ok(moveNotes.some((n) => pinNote.test(n) && n.includes(pinnedGitUrl)), `${reference}: ${JSON.stringify(notes)}`);
			} else {
				assert.deepEqual(moveNotes, [], "already on this release");
			}
			assert.deepEqual(kept.warnings, [], reference);
		}

		setDependency(project, `${UNITY_PACKAGE_GIT_URL}#v0.0.1`);
		const moved = await installPackage({ projectPath: project, source: "github" }, { env }) as Record<string, unknown>;
		assert.equal(readManifestDependency(project), pinnedGitUrl);
		assert.ok((moved.notes as string[]).some((n) => n.startsWith("Moved the git URL install")));
		assert.deepEqual(moved.warnings, []);

		const replaced = await installPackage({ projectPath: project, source: "local" }, { env }) as Record<string, unknown>;
		assert.match(String(readManifestDependency(project)), /^file:/);
		assert.ok((replaced.warnings as string[]).some((w) => w.startsWith(`Replaced the git URL install (${pinnedGitUrl})`)));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage from Claude Code's plugin cache installs this release's git URL by default and warns about references into the cache", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	// The server running from a version folder of Claude Code's plugin cache.
	const cache = { env, pluginCache: SERVER_ROOT };
	try {
		const result = await installPackage({ projectPath: project, hosts: ["cursor"] }, cache) as Record<string, unknown>;
		assert.equal(readManifestDependency(project), pinnedGitUrl);
		assert.ok((result.notes as string[]).some((n) => n.includes("Claude Code's plugin cache") && n.includes(pinnedGitUrl) && n.includes('source:"local"')));
		// The Cursor entry starts the server from the same folder.
		const warnings = result.warnings as string[];
		assert.ok(warnings.some((w) => w.includes("Cursor") && w.includes("plugin cache") && w.includes("Run unity_install_package again with the same hosts") && w.includes("repoints")), JSON.stringify(warnings));

		// Once installed, the git URL is kept like any other.
		const rerun = await installPackage({ projectPath: project, configureWorkspaceMcp: false }, cache) as Record<string, unknown>;
		assert.equal(readManifestDependency(project), pinnedGitUrl);
		assert.deepEqual(rerun.warnings, []);

		// An explicit source:"local" is written, with a warning that the next plugin update breaks it.
		const local = await installPackage({ projectPath: project, source: "local", configureWorkspaceMcp: false }, cache) as Record<string, unknown>;
		assert.match(String(readManifestDependency(project)), /^file:/);
		assert.ok((local.warnings as string[]).some((w) => w.includes("points into Claude Code's plugin cache") && w.includes('source:"github"')));

		// A file: path into a version folder a plugin update removed is replaced by this release's git URL.
		setDependency(project, "file:../../.claude/plugins/cache/unity-mcp/unity-mcp/0.0.1/unity-plugin");
		await installPackage({ projectPath: project, configureWorkspaceMcp: false }, cache);
		assert.equal(readManifestDependency(project), pinnedGitUrl);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		env.cleanup();
	}
});

test("installPackage from a plugin version an update replaced says to restart Claude Code instead of re-running after updates", async () => {
	const project = makeUnityProject();
	const env = tempHostEnv();
	const replaced = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-replaced-"));
	const versionFolder = path.join(replaced, "plugins", "cache", "unity-mcp", "unity-mcp", "0.9.0");
	fs.mkdirSync(versionFolder, { recursive: true });
	fs.writeFileSync(path.join(versionFolder, ".orphaned_at"), String(Date.now()));
	try {
		const result = await installPackage({ projectPath: project, hosts: ["cursor"] }, { env, pluginCache: versionFolder }) as Record<string, unknown>;
		const warnings = result.warnings as string[];
		const replacedWarning = warnings.find((w) => w.includes("an update replaced"));
		assert.ok(replacedWarning, JSON.stringify(warnings));
		assert.ok(replacedWarning.includes(versionFolder) && replacedWarning.includes("Cursor") && replacedWarning.includes("Packages/manifest.json now pins this older release") && replacedWarning.includes("Restart Claude Code"), replacedWarning);
		assert.ok(!warnings.some((w) => w.includes("after each plugin update (it repoints")), "not the advice that only works from the current version");

		// Nothing written this time: no warning.
		const rerun = await installPackage({ projectPath: project, configureWorkspaceMcp: false }, { env, pluginCache: versionFolder }) as Record<string, unknown>;
		assert.deepEqual(rerun.warnings, []);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		fs.rmSync(replaced, { recursive: true, force: true });
		env.cleanup();
	}
});

test("pluginVersionCheck warns when the editor runs another package version, with a fix for the install kind", () => {
	const projectPath = "C:/Projects/SpaceGame";
	const install = (source: PackageSource | null, reference: string | null = null, embeddedVersion: string | null = null): ProjectPackageInstall =>
		({ source, reference, projectPath, embeddedVersion });
	const base = { packageName: "com.mcp.unity-mcp", bundledVersion: "1.0.0", editorProject: projectPath };
	assert.equal(pluginVersionCheck({ ...base, editorVersion: null, install: install("local") }), null, "an unknown version is not a skew");
	assert.equal(pluginVersionCheck({ ...base, editorVersion: undefined, install: install("github") }), null);
	assert.equal(pluginVersionCheck({ ...base, editorVersion: "1.0.0", install: install("github") }), null);
	assert.equal(pluginVersionCheck({ ...base, bundledVersion: null, editorVersion: "0.22.0", install: install("local") }), null);

	const check = (projectInstall: ProjectPackageInstall | null, editorVersion = "0.22.0") =>
		pluginVersionCheck({ ...base, editorVersion, install: projectInstall });
	const embedded = check(install("embedded", null, "0.22.0"));
	assert.equal(embedded?.name, "plugin-version");
	assert.equal(embedded?.status, "warn");
	assert.match(embedded?.detail ?? "", /The editor for C:\/Projects\/SpaceGame runs com\.mcp\.unity-mcp 0\.22\.0; this server bundles 1\.0\.0/);
	assert.match(embedded?.fix ?? "", /projectPath=C:\/Projects\/SpaceGame and updateEmbedded=true/);
	const github = check(install("github", `${UNITY_PACKAGE_GIT_URL}#v0.22.0`))?.fix ?? "";
	assert.ok(github.includes('source:"github"') && github.includes(unityPackageGitUrlForVersion("1.0.0")) && github.includes("#v1.0.0"), github);
	assert.match(check(install("local"))?.fix ?? "", /refresh_assets.*restart the editor/);
	assert.match(check(install("registry", "0.22.0"))?.fix ?? "", /pins 0\.22\.0 .*to 1\.0\.0/);
	assert.match(check(install(null))?.fix ?? "", /unity_install_package with projectPath=C:\/Projects\/SpaceGame/);
	assert.match(check(install("github", UNITY_PACKAGE_GIT_URL), "1.1.0")?.fix ?? "", /update this server/, "a newer editor package points at the server");

	// The project already asks for the bundled version: Unity has not resolved or imported it yet.
	for (const [projectInstall, editorVersion] of [
		[install("github", unityPackageGitUrlForVersion("1.0.0")), "0.22.0"],
		[install("github", unityPackageGitUrlForVersion("1.0.0").replace(".git?path=", "?path=/")), "1.1.0"],
		[install("embedded", null, "1.0.0"), "0.22.0"],
		[install("registry", "1.0.0"), "1.1.0"],
	] as const) {
		const fix = check(projectInstall, editorVersion)?.fix ?? "";
		assert.match(fix, /already .*1\.0\.0.* has not (?:resolved|imported) it yet\. .*refresh_assets.*restart the editor/, fix);
		assert.doesNotMatch(fix, /unity_install_package|updateEmbedded|update this server/, fix);
	}
	assert.doesNotMatch(check(install("local"), "1.1.0")?.fix ?? "", /update this server/, "the editor loads this server's own folder");

	// The editor's project is not readable: a fix without a source, naming that project.
	const unknown = pluginVersionCheck({ ...base, editorProject: "D:/Projects/Other", editorVersion: "0.22.0", install: null });
	assert.match(unknown?.detail ?? "", /^The editor for D:\/Projects\/Other runs/);
	assert.match(unknown?.fix ?? "", /unity_install_package with projectPath=D:\/Projects\/Other/);
});

test("unity_doctor fails package-installed for a file: path whose folder is gone, and passes a git URL install", async () => {
	const project = makeUnityProject();
	const bridge = new UnityBridge({ projectPath: project, heartbeatInterval: 60_000, port: 1 });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => ({ state: "none", editors: [], helpers: [], workers: [] }) });
	const packageCheck = async () => {
		const result = await tools.callTool("unity_doctor", { projectPath: project }) as { checks: Array<{ name: string; status: string; detail: string; fix?: string }> };
		return result.checks.find((c) => c.name === "package-installed");
	};
	try {
		setDependency(project, "file:../../moved-away/unity-mcp/unity-plugin");
		const missing = await packageCheck();
		assert.equal(missing?.status, "fail");
		assert.match(missing?.detail ?? "", /package\.json does not exist/);
		assert.match(missing?.fix ?? "", /^Run unity_install_package again with projectPath=/);
		assert.doesNotMatch(missing?.fix ?? "", /source:"github"/);

		// Claude Code removed the plugin's old version folder.
		setDependency(project, "file:../../.claude/plugins/cache/unity-mcp/unity-mcp/0.0.1/unity-plugin");
		assert.match((await packageCheck())?.fix ?? "", /Run unity_install_package again .*source:"github"/);

		// A file: path to a folder that has the package is fine, wherever it is.
		const elsewhere = path.join(project, "Vendor", "unity-plugin");
		fs.mkdirSync(elsewhere, { recursive: true });
		fs.writeFileSync(path.join(elsewhere, "package.json"), JSON.stringify({ name: "com.mcp.unity-mcp", version: "0.0.1" }));
		setDependency(project, "file:../Vendor/unity-plugin");
		assert.equal((await packageCheck())?.status, "ok");

		setDependency(project, `${REPO_IDENTITY.repositoryUrl}?path=/${gitPackagePath}/#v0.0.1`);
		const git = await packageCheck();
		assert.equal(git?.status, "ok");
		assert.match(git?.detail ?? "", /from its git URL/);
	} finally {
		bridge.destroy();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

// ─── unity_doctor plugin-version: the editor's package against the bundled one ──

type DoctorChecks = Array<{ name: string; status: string; detail: string; fix?: string }>;

/** A port nothing listens on: never the default 52719, which a real editor may hold. */
async function closedPort(): Promise<number> {
	const server = net.createServer();
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	const port = (server.address() as net.AddressInfo).port;
	await new Promise<void>((resolve) => server.close(() => resolve()));
	return port;
}

/** A live editor's port file (this process's pid) in the test's private temp dir. */
function writeEditorPortFile(project: string, port: number, extra: Record<string, unknown> = {}): string {
	const file = portFilePath(project);
	fs.writeFileSync(file, JSON.stringify({ port, token: "t", project, pid: process.pid, state: "ready", ...extra }));
	return file;
}

/** A minimal editor for the bridge: a welcome for hello, an empty result for every request. */
async function startWelcomingEditor(project: string, welcome: Record<string, unknown>): Promise<{ port: number; stop: () => Promise<void> }> {
	const sockets = new Set<net.Socket>();
	const server = net.createServer((socket) => {
		sockets.add(socket);
		socket.on("error", () => undefined);
		socket.on("close", () => sockets.delete(socket));
		socket.setEncoding("utf8");
		let buffer = "";
		socket.on("data", (chunk: string) => {
			buffer += chunk;
			const lines = buffer.split("\n");
			buffer = lines.pop() ?? "";
			for (const line of lines) {
				if (!line) continue;
				const frame = JSON.parse(line) as Record<string, unknown>;
				const reply = (msg: Record<string, unknown>) => {
					if (!socket.destroyed) socket.write(`${JSON.stringify(msg)}\n`);
				};
				if (frame.type === "hello") reply({ type: "welcome", toolsHash: "t", tools: [], project, ...welcome });
				else if (frame.id !== undefined) reply({ id: frame.id, result: {} });
			}
		});
	});
	await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
	return {
		port: (server.address() as net.AddressInfo).port,
		stop: async () => {
			for (const socket of sockets) socket.destroy();
			await new Promise<void>((resolve) => server.close(() => resolve()));
		},
	};
}

function runningEditor(project: string): () => Promise<{ state: "running"; editors: Array<{ pid: number; project: string }>; helpers: never[]; workers: never[] }> {
	return async () => ({ state: "running", editors: [{ pid: process.pid, project }], helpers: [], workers: [] });
}

test("ready Editor and requesting-client admission report distinct outcomes in both diagnostics", async () => {
	const project = makeUnityProject(), port = await closedPort();
	const bridge = new UnityBridge({ projectPath: project, port, heartbeatInterval: 60_000 });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { editorPresence: runningEditor(project) });
	const advertised = { limit: 8, occupied: 8, source: "project" };
	const sample = { ...advertised, occupied: 7 };
	const refusal = { kind: "capacity", port, pid: process.pid, project, message: "Client limit (8) reached.", at: 123,
		clientCapacity: sample, reservedSlot: true };
	let current = true;
	Object.defineProperty(bridge, "outage", { get: () => ({ lastFailure: current ? refusal : null, lastSocketFailure: refusal }) });
	const file = writeEditorPortFile(project, port, { clientCapacity: advertised });
	type Result = { healthy: boolean; editorState: string; clientAdmission: { state: string; code?: string; cause?: string; capacity?: unknown; reservedSlot?: boolean }; checks: DoctorChecks };
	try {
		const status = await tools.callTool("unity_get_status", {}) as Result;
		assert.equal(status.editorState, "ready");
		assert.equal(status.clientAdmission.state, "refused");
		assert.equal(status.clientAdmission.code, "EDITOR_CLIENT_LIMIT");
		assert.equal(status.clientAdmission.reservedSlot, true);
		assert.deepEqual(status.clientAdmission.capacity, sample);
		const doctor = await tools.callTool("unity_doctor", {projectPath: project}) as Result;
		assert.equal(doctor.healthy, false);
		assert.deepEqual(doctor.clientAdmission, status.clientAdmission);
		assert.equal(doctor.checks.find(c => c.name === "editor-state")?.status, "ok");
		assert.equal(doctor.checks.find(c => c.name === "client-admission")?.status, "fail");
		assert.equal(doctor.checks.some(c => c.name === "loopback"), false);
		current = false;
		const sampled = await tools.callTool("unity_get_status", {}) as Result;
		assert.equal(sampled.clientAdmission.state, "not_connected");
		assert.equal(sampled.clientAdmission.cause, "sampled_full");
		assert.equal(sampled.clientAdmission.code, undefined);
		assert.equal(sampled.clientAdmission.reservedSlot, undefined);
		assert.deepEqual(sampled.clientAdmission.capacity, advertised);
		Object.defineProperty(bridge, "isConnected", { get: () => true });
		Object.defineProperty(bridge, "clientCapacity", { get: () => advertised });
		const connected = await tools.callTool("unity_get_status", {}) as Result;
		assert.equal(connected.clientAdmission.state, "admitted");
		assert.equal(connected.clientAdmission.cause, undefined);
	} finally {
		bridge.destroy();
		fs.rmSync(file, {force:true});
		fs.rmSync(project, {recursive:true,force:true});
	}
});

test("unity_doctor plugin-version: the scoped editor's port file version, the fix for its install, and an embedded copy reported once", async () => {
	const project = makeUnityProject();
	const port = await closedPort();
	const bridge = new UnityBridge({ projectPath: project, heartbeatInterval: 60_000, maxReconnectDelay: 50, port });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { editorPresence: runningEditor(project) });
	const doctor = async () => ((await tools.callTool("unity_doctor", { projectPath: project })) as { checks: DoctorChecks }).checks;
	const portFile = writeEditorPortFile(project, port, { pluginVersion: "0.0.1" });
	try {
		setDependency(project, `${UNITY_PACKAGE_GIT_URL}#v0.0.1`);
		let checks = await doctor();
		assert.equal(bridge.isConnected, false, "the version comes from the port file");
		const skew = checks.find((c) => c.name === "plugin-version");
		assert.equal(skew?.status, "warn", JSON.stringify(checks.map((c) => c.name)));
		assert.ok(skew.detail.includes(`An unverified record for the editor for ${project} reports com.mcp.unity-mcp 0.0.1; this server bundles ${bundledPluginVersion}`), skew.detail);
		assert.ok(String(skew.fix).includes(`projectPath=${project} and source:"github"`) && String(skew.fix).includes(pinnedGitUrl), skew.fix);

		// Already pinned to this release: Unity has not resolved it yet, so no install is suggested.
		setDependency(project, pinnedGitUrl);
		const pending = (await doctor()).find((c) => c.name === "plugin-version");
		assert.match(String(pending?.fix), /already asks for .* has not resolved it yet/);
		assert.doesNotMatch(String(pending?.fix), /unity_install_package/);

		// An embedded copy behind the bundled one, at the version the editor runs: package-installed says it, once.
		embedOldPlugin(project);
		checks = await doctor();
		assert.equal(checks.find((c) => c.name === "package-installed")?.status, "warn");
		assert.equal(checks.find((c) => c.name === "plugin-version"), undefined, "not reported twice");
		fs.rmSync(path.join(project, "Packages", "com.mcp.unity-mcp"), { recursive: true, force: true });

		writeEditorPortFile(project, port, { pluginVersion: bundledPluginVersion });
		assert.equal((await doctor()).find((c) => c.name === "plugin-version"), undefined, "the same version is no skew");
		writeEditorPortFile(project, port);
		assert.equal((await doctor()).find((c) => c.name === "plugin-version"), undefined, "an unknown version is no skew");
	} finally {
		bridge.destroy();
		fs.rmSync(portFile, { force: true });
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("unity_doctor plugin-version: projectPath naming another project than the editor's gets the fix for the editor's own install", async () => {
	const requested = makeUnityProject();
	const editorProject = makeUnityProject();
	const port = await closedPort();
	const bridge = new UnityBridge({ projectPath: editorProject, heartbeatInterval: 60_000, maxReconnectDelay: 50, port });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { editorPresence: runningEditor(editorProject) });
	const portFile = writeEditorPortFile(editorProject, port, { pluginVersion: "0.0.1" });
	try {
		// The requested project has an old embedded copy; the editor's project a git URL.
		embedOldPlugin(requested);
		setDependency(editorProject, `${UNITY_PACKAGE_GIT_URL}#v0.0.1`);
		const { checks, releaseChain } = await tools.callTool("unity_doctor", { projectPath: requested }) as {
			checks: DoctorChecks;
			releaseChain: { editor: { project: string; version: string | null; verified: boolean; lastReported?: unknown; packageConfiguration: ProjectPackageInstall } };
		};
		assert.equal(releaseChain.editor.project, requested);
		assert.equal(releaseChain.editor.version, null);
		assert.equal(releaseChain.editor.verified, false);
		assert.equal(releaseChain.editor.lastReported, undefined, "another project's port file is never chain evidence");
		assert.equal(releaseChain.editor.packageConfiguration.source, "embedded");
		assert.equal(checks.find((c) => c.name === "package-installed")?.status, "warn", "the requested project's own check");
		const skew = checks.find((c) => c.name === "plugin-version");
		assert.equal(skew?.status, "warn", JSON.stringify(checks.map((c) => c.name)));
		assert.ok(skew.detail.startsWith(`An unverified record for the editor for ${editorProject} reports`), skew.detail);
		assert.ok(String(skew.fix).includes(`projectPath=${editorProject} and source:"github"`), skew.fix);
		assert.doesNotMatch(String(skew.fix), /updateEmbedded/, "the requested project's embedded copy is not the editor's install");
		assert.ok(!String(skew.fix).includes(requested), String(skew.fix));
	} finally {
		bridge.destroy();
		fs.rmSync(portFile, { force: true });
		fs.rmSync(requested, { recursive: true, force: true });
		fs.rmSync(editorProject, { recursive: true, force: true });
	}
});

test("unity_doctor plugin-version: the connected editor's welcome version", async () => {
	const project = makeUnityProject();
	const editor = await startWelcomingEditor(project, { pluginVersion: "0.0.1", unityVersion: "6000.0.0f1" });
	// The port file names no version: the one compared comes from the welcome.
	const portFile = writeEditorPortFile(project, editor.port);
	const bridge = new UnityBridge({ projectPath: project, heartbeatInterval: 60_000, maxReconnectDelay: 50, port: await closedPort() });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { editorPresence: runningEditor(project) });
	try {
		pinFromRegistry(project, "0.0.1");
		await bridge.waitForConnection(5_000);
		assert.equal(bridge.pluginVersion, "0.0.1");
		const { checks, releaseChain } = await tools.callTool("unity_doctor", { projectPath: project }) as {
			checks: DoctorChecks;
			releaseChain: { editor: { project: string; version: string; verified: boolean; source: string }; player: { state: string } };
		};
		assert.equal(releaseChain.editor.project, project);
		assert.equal(releaseChain.editor.version, "0.0.1");
		assert.equal(releaseChain.editor.verified, true);
		assert.equal(releaseChain.editor.source, "editorWelcome");
		assert.equal(releaseChain.player.state, "notRequested");
		assert.equal(checks.find((c) => c.name === "bridge")?.status, "ok");
		const skew = checks.find((c) => c.name === "plugin-version");
		assert.equal(skew?.status, "warn", JSON.stringify(checks.map((c) => c.name)));
		assert.ok(skew.detail.includes(`The editor for ${project} runs com.mcp.unity-mcp 0.0.1`), skew.detail);
		assert.match(String(skew.fix), /pins 0\.0\.1 from a package registry/);
	} finally {
		bridge.destroy();
		await editor.stop();
		fs.rmSync(portFile, { force: true });
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("unity_get_status counts a git URL in any spelling as installed from GitHub and offers the pinned URL", async () => {
	const project = makeUnityProject();
	const bridge = new UnityBridge({ projectPath: project, heartbeatInterval: 60_000, port: 1 });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => ({ state: "none", editors: [], helpers: [], workers: [] }) });
	try {
		setDependency(project, `${REPO_IDENTITY.repositoryUrl}?path=/${gitPackagePath}/#v0.0.1`);
		const status = await tools.callTool("unity_get_status", { projectPath: project }) as Record<string, unknown>;
		assert.equal(status.installedPackageSource, "github");
		assert.equal(status.packageInstalled, true);
		assert.equal(status.githubPackageReference, pinnedGitUrl);
		assert.match(String(status.recommendedAction), /keeps that install/);
		assert.match(String(status.recommendedAction), /pinned to #v0\.0\.1/);
	} finally {
		bridge.destroy();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("unity_cancel's in-flight list tells the agent an executing call can be canceled too", async () => {
	const bridge = new UnityBridge({ projectPath: path.join(os.tmpdir(), "unity-mcp-cancel-note-test-nonexistent"), heartbeatInterval: 60_000 });
	try {
		bridge.listPendingToolCalls = () => [{ id: "r1", tool: "execute_menu_item", elapsedMs: 5_000 }];
		const tools = createLocalToolRegistry(bridge, { editorPresence: async () => ({ state: "none", editors: [], helpers: [], workers: [] }) });
		const listed = await tools.callTool("unity_cancel", {}) as { pending: unknown[]; note: string };
		assert.equal(listed.pending.length, 1);
		assert.doesNotMatch(listed.note, /Only still-queued/, "the description promises a cooperative cancel for executing calls");
		assert.match(listed.note, /cancel_requested/);
		assert.match(listed.note, /queued is dropped/);
		assert.match(listed.note, /domain reload/);
	} finally {
		bridge.destroy();
	}
});

test("uGUI wheel docs: a tick is the input module's scrollDeltaPerTick, and uGUI targets need a build with features.ugui", () => {
	const domains = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "skills", "unity-mcp", "references", "domains");
	const flat = (file: string) => fs.readFileSync(path.join(domains, file), "utf8").replace(/\s+/g, " ");
	for (const file of ["ugui.md", "playtesting.md"]) {
		const doc = flat(file);
		assert.doesNotMatch(doc, /`scrollSensitivity` units per (?:wheel )?tick \(1 by default/, `${file}: 1 per tick holds only under StandaloneInputModule`);
		assert.match(doc, /`scrollDeltaPerTick` × `scrollSensitivity`/, file);
		assert.match(doc, /6 by default under `InputSystemUIInputModule`/, file);
		assert.match(doc, /features\.ugui` is true/, `${file}: an older build cannot scroll uGUI and must be rebuilt`);
	}
	const bridge = new UnityBridge({ projectPath: path.join(os.tmpdir(), "unity-mcp-ugui-doc-test-nonexistent"), heartbeatInterval: 60_000 });
	try {
		// The full reference (unity_list_tools {tools:["unity_player_command"]}) carries it.
		const entry = createLocalToolRegistry(bridge).entries.find((e) => e.tool.name === "unity_player_command");
		const description = fullToolDescription(entry?.tool.description, entry?.details) ?? "";
		assert.match(description, /uGUI targets need a build whose player_info features\.ugui is true/);
		assert.match(description, /rebuild it/);
	} finally {
		bridge.destroy();
	}
});

test("local tools with details: tools/list carries the short text and a pointer, entries keep the details apart", () => {
	const bridge = new UnityBridge({ projectPath: path.join(os.tmpdir(), "unity-mcp-details-test-nonexistent"), heartbeatInterval: 60_000 });
	try {
		const registry = createLocalToolRegistry(bridge);
		const advertised = new Map(registry.tools.map((t) => [t.name, t.description]));
		assert.deepEqual([...advertised.keys()], registry.entries.map((e) => e.tool.name), "one entry per advertised tool, in the same order");
		const withDetails = registry.entries.filter((e) => e.details);
		for (const name of ["unity_editor_log", "unity_get_status", "unity_pipeline", "unity_player_command"]) {
			assert.ok(withDetails.some((e) => e.tool.name === name), `${name} keeps its reference text apart`);
		}
		for (const { tool, details } of withDetails) {
			assert.equal(advertised.get(tool.name), `${tool.description} See unity_list_tools {"tools":["${tool.name.replace(/^unity_/, "")}"]}.`, tool.name);
			assert.ok(!advertised.get(tool.name)?.includes(details ?? ""), `${tool.name}: tools/list leaves the details out`);
		}
		for (const { tool } of registry.entries.filter((e) => !e.details)) assert.equal(advertised.get(tool.name), tool.description, tool.name);
	} finally {
		bridge.destroy();
	}
});
