import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as fs from "node:fs";
import { createRequire } from "node:module";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { removeTreeNoFollow } from "./test-temp.js";

// Inside Codex's restricted Windows process sandbox the
// direct-tsx CLI exited 1 before it ran: os.userInfo(), the user-account lookup tsx
// names %TEMP%/tsx-<user> with as its modules load, threw "uv_os_get_passwd returned
// ENOMEM". Here the sandbox is a --require preload that makes os.userInfo() throw
// Node's own SystemError for that failure, injected through NODE_OPTIONS so tsx's
// CLI, its node child and that child's loader thread all get it, as in the sandbox.

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const require = createRequire(import.meta.url);
const windows = process.platform === "win32";
const offWindows = windows ? false : "tsx names its folder by the effective uid off Windows: os.userInfo() is not on its path";

type Env = Record<string, string | undefined>;
interface Verdict {
	class: string;
	code: string;
	exit: number;
	detail: string;
	hint: string;
}
interface Check {
	name: string;
	ok: boolean;
	required: boolean;
	class: string | null;
	code?: string;
	syscall?: string;
	detail: string;
	hint?: string;
}
interface PreflightReport {
	ok: boolean;
	exit: number;
	checks: Check[];
}
interface Probe {
	ok: boolean;
	username?: string;
	code?: string;
	syscall?: string;
	message?: string;
}
interface Diagnostics {
	STARTUP_CLASSES: Record<string, { exit: number; hint: string }>;
	STARTUP_FAILURE_PREFIX: string;
	classifyStartupFailure(input: { stderr?: string; packageRoot?: string; tmpDir?: string; homeDir?: string; env?: Env; platform?: string; nodeVersion?: string; entry?: string; userInfoRefused?: boolean }): Verdict;
	formatStartupFailureLine(verdict: Verdict, traffic: { transmitted: boolean; requests?: number; toolCalls?: number }): string;
	startupHint(className: string, options?: { entry?: string; userInfoRefused?: boolean }): string;
	redact(text: string, options?: { packageRoot?: string; tmpDir?: string; homeDir?: string; env?: Env; platform?: string }, maxLength?: number): string;
	esbuildBinaryPath(options?: { packageRoot?: string }): string;
	probeUserInfo(options?: { userInfo?: () => os.UserInfo<string> }): Probe;
	userInfoLaunchPlan(options?: { env?: Env; platform?: string; geteuid?: (() => number) | null; userInfo?: () => os.UserInfo<string> }): { state: string; env?: Env; notice?: string; verdict?: Verdict };
	runPreflight(options?: { env?: Env; tmpDir?: string; geteuid?: (() => number) | null; userInfo?: () => os.UserInfo<string>; entry?: string }): Promise<PreflightReport>;
}
interface Fallback {
	HOST_NODE_OPTIONS_ENV: string;
	fallbackUserName(env: Env, platform?: string): { name: string; from: string } | null;
	fallbackUserInfo(env: Env, platform?: string, options?: { encoding?: string }): { uid: number; gid: number; username: string | Buffer; homedir: string | Buffer; shell: string | Buffer | null } | null;
	installUserInfoFallback(target?: { userInfo: (...args: unknown[]) => unknown }): boolean;
	withFallbackPreload(env: Env): Env;
}
interface CliLauncher {
	CLI_LAUNCHER_ENV: string;
	CLI_STARTED_LINE: string;
	LineDropper: new (line: string, write: (bytes: Buffer) => void) => { seen: boolean; push(chunk: Buffer): void; end(): void };
}
const diag = require(path.join(packageRoot, "bin", "startup-diagnostics.cjs")) as Diagnostics;
const fallback = require(path.join(packageRoot, "bin", "userinfo-fallback.cjs")) as Fallback;
const cliLauncher = require(path.join(packageRoot, "bin", "cli.cjs")) as CliLauncher;

// ─── Fixtures: the simulated sandbox ──────────────────────────

const fixtures = fs.mkdtempSync(path.join(os.tmpdir(), "userinfo-fixtures-"));
const fixture = (name: string, source: string): string => {
	const file = path.join(fixtures, name);
	fs.writeFileSync(file, source);
	return file;
};

/** os.userInfo() throws what Node throws when the lookup is refused: a genuine SystemError. */
const FAIL_USERINFO = fixture(
	"fail-userinfo.cjs",
	`"use strict";
const os = require("os");
let SystemError = null;
try {
	os.setPriority(2147483647, 0);
} catch (e) {
	SystemError = e.constructor;
}
const context = { errno: -4057, code: "ENOMEM", message: "not enough memory", syscall: "uv_os_get_passwd" };
os.userInfo = function userInfo() {
	throw new SystemError(context);
};
require("module").syncBuiltinESMExports();
`,
);
/** The same, except in the launchers' own process: their probe passes, tsx's processes fail. */
const FAIL_IN_TSX_ONLY = fixture(
	"fail-userinfo-in-tsx.cjs",
	`"use strict";
if (!/[\\\\/]bin[\\\\/](cli|launch)\\.cjs$/.test(process.argv[1] || "")) require(${JSON.stringify(FAIL_USERINFO)});
`,
);
/** In the server's or the CLI's own process: what a child it starts inherits, written at exit. */
const ENV_PROBE = fixture(
	"env-probe.cjs",
	`"use strict";
const path = require("path");
const entry = path.basename(process.argv[1] || "");
if (require("worker_threads").isMainThread && (entry === "server.ts" || entry === "cli.ts") && process.env.ENV_PROBE_OUT) {
	process.on("exit", () => {
		const script = "const e = process.env; process.stdout.write(JSON.stringify({ nodeOptions: e.NODE_OPTIONS === undefined ? null : e.NODE_OPTIONS, hostNodeOptions: e.UNITY_MCP_HOST_NODE_OPTIONS === undefined ? null : e.UNITY_MCP_HOST_NODE_OPTIONS, cliLauncher: e.UNITY_MCP_CLI_LAUNCHER_PID === undefined ? null : e.UNITY_MCP_CLI_LAUNCHER_PID, fallbackInstalled: require('os').userInfo.__unityMcpUserInfoFallback === true }));";
		const r = require("child_process").spawnSync(process.execPath, ["-e", script], { encoding: "utf8", windowsHide: true });
		require("fs").writeFileSync(path.join(process.env.ENV_PROBE_OUT, entry + ".json"), r.stdout || JSON.stringify({ error: String(r.error || r.stderr) }));
	});
}
`,
);

/**
 * In every node process (main thread) it is preloaded into: the script, its node flags and its NODE_OPTIONS (flags
 * given there never show in execArgv), appended to FLAGS_PROBE_OUT.
 */
const FLAGS_PROBE = fixture(
	"flags-probe.cjs",
	`"use strict";
if (require("worker_threads").isMainThread && process.env.FLAGS_PROBE_OUT) {
	const nodeOptions = process.env.NODE_OPTIONS === undefined ? null : process.env.NODE_OPTIONS;
	require("fs").appendFileSync(process.env.FLAGS_PROBE_OUT, JSON.stringify({ argv1: process.argv[1] || "", execArgv: process.execArgv, nodeOptions }) + "\\n");
}
`,
);

/**
 * fs.realpathSync of exactly REFUSE_LOOKUP_ROOT throws the EPERM a refused lstat at REFUSE_LOOKUP_AT gives, as when
 * a folder past a link above the package may not be read. Node's loaders never look up a folder, only files.
 */
const REFUSE_ROOT_LOOKUP = fixture(
	"refuse-root-lookup.cjs",
	`"use strict";
const fs = require("fs");
const path = require("path");
const root = process.env.REFUSE_LOOKUP_ROOT;
const at = process.env.REFUSE_LOOKUP_AT;
if (root && at) {
	const key = (p) => (process.platform === "win32" ? path.resolve(p).toLowerCase() : path.resolve(p));
	const original = fs.realpathSync;
	const refusing = function realpathSync(p, options) {
		if (typeof p === "string" && key(p) === key(root)) {
			throw Object.assign(new Error("EPERM: operation not permitted, lstat '" + at + "'"), { code: "EPERM", errno: -4048, syscall: "lstat", path: at });
		}
		return original.call(this, p, options);
	};
	refusing.native = original.native;
	fs.realpathSync = refusing;
}
`,
);

/** In the process it is --require'd into (never a child): a console Ctrl+C reaching its SIGINT handler, after a moment. */
const EMIT_SIGINT = fixture("emit-sigint.cjs", `"use strict";\nsetTimeout(() => process.emit("SIGINT", "SIGINT"), 1000);\n`);

/** NODE_OPTIONS preloading these files, quoted the way Node parses it. */
const preloads = (...files: string[]): string => files.map((f) => `--require ${JSON.stringify(f)}`).join(" ");

/** A genuine Node SystemError for a refused user-account lookup. */
function refusedLookup(): Error {
	let SystemError: (new (context: object) => Error) | null = null;
	try {
		os.setPriority(2147483647, 0);
	} catch (e) {
		SystemError = (e as Error).constructor as new (context: object) => Error;
	}
	assert.ok(SystemError);
	return new SystemError({ errno: -4057, code: "ENOMEM", message: "not enough memory", syscall: "uv_os_get_passwd" });
}
const failingUserInfo = (): os.UserInfo<string> => {
	throw refusedLookup();
};

/** A loopback port nothing listens on, so no server here ever reaches an editor. */
async function closedPort(): Promise<number> {
	const blocker = net.createServer();
	await new Promise<void>((resolve) => blocker.listen(0, "127.0.0.1", resolve));
	const port = (blocker.address() as net.AddressInfo).port;
	await new Promise<void>((resolve) => blocker.close(() => resolve()));
	return port;
}

const emptyProject = fs.mkdtempSync(path.join(os.tmpdir(), "userinfo-project-"));

/**
 * The environment of a CLI or server run: a fresh private TEMP (no editor or
 * player is ever found from it), an empty project scope and a closed port.
 * withoutUser drops USER and LOGNAME and empties USERNAME (keys matched
 * case-insensitively, as Windows does): libuv gives a Windows child its
 * parent's USERNAME whenever the child's environment has none.
 */
function runEnv(options: { temp: string; port: number; nodeOptions?: string; withoutUser?: boolean; extra?: Env }): Env {
	const env: Env = { ...process.env };
	for (const key of Object.keys(env)) {
		if (/^(NODE_OPTIONS|UNITY_MCP_HOST_NODE_OPTIONS|UNITY_MCP_CLI_LAUNCHER_PID|ENV_PROBE_OUT)$/i.test(key)) delete env[key];
		if (options.withoutUser && /^(USERNAME|USER|LOGNAME)$/i.test(key)) delete env[key];
	}
	return {
		...env,
		...(options.withoutUser && { USERNAME: "" }),
		TEMP: options.temp,
		TMP: options.temp,
		TMPDIR: options.temp,
		UNITY_PROJECT_PATH: emptyProject,
		UNITY_MCP_PORT: String(options.port),
		...(options.nodeOptions && { NODE_OPTIONS: options.nodeOptions }),
		...options.extra,
	};
}

const freshTemp = (label: string): string => fs.mkdtempSync(path.join(os.tmpdir(), `${label}-`));
const tsxFolders = (temp: string): string[] => fs.readdirSync(temp).filter((n) => n.startsWith("tsx-"));

interface Run {
	code: number | null;
	stdout: Buffer;
	stderr: string;
	lines: string[];
}

/** Runs node with args; sends `send` on stdin (then ends it when the first stdout line arrives), else ends stdin at once. */
function runNode(args: string[], env: Env, options: { send?: string; cwd?: string } = {}): Promise<Run> {
	return new Promise((resolve, reject) => {
		const child = child_process.spawn(process.execPath, args, { env, cwd: options.cwd ?? emptyProject, windowsHide: true });
		const out: Buffer[] = [];
		let stderr = "";
		child.stdout.on("data", (d: Buffer) => {
			out.push(d);
			if (options.send && Buffer.concat(out).includes("\n")) child.stdin.end();
		});
		child.stderr.on("data", (d) => (stderr += d));
		child.stdin.on("error", () => {});
		if (options.send) child.stdin.write(options.send);
		else child.stdin.end();
		const timer = setTimeout(() => {
			child.kill();
			reject(new Error(`node ${args.join(" ")} did not exit; stderr: ${stderr}`));
		}, 45_000);
		child.on("close", (code) => {
			clearTimeout(timer);
			resolve({ code, stdout: Buffer.concat(out), stderr, lines: stderr.split(/\r?\n/).filter((l) => l.startsWith(diag.STARTUP_FAILURE_PREFIX)) });
		});
	});
}

const tsxCli = path.join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs");
const cliEntry = path.join(packageRoot, "src", "cli.ts");
const launchCjs = path.join(packageRoot, "bin", "launch.cjs");
const cliCjs = path.join(packageRoot, "bin", "cli.cjs");
const direct = (args: string[], env: Env) => runNode([tsxCli, cliEntry, ...args], env);
const viaLauncher = (args: string[], env: Env) => runNode([cliCjs, ...args], env);
const INIT = `${JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize", params: { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "t", version: "1" } } })}\n`;
const NOTICE = /os\.userInfo\(\) fails in this process \(uv_os_get_passwd ENOMEM\): tsx gets the user name from USERNAME instead/;
/** The notice for this machine's simulated sandbox; it names the variable, never the user. */
const expectedNotice = (): string => String(diag.userInfoLaunchPlan({ geteuid: null, userInfo: failingUserInfo, env: { USERNAME: "x" }, platform: "win32" }).notice);
const realUser = (() => {
	try {
		return os.userInfo().username;
	} catch {
		return null;
	}
})();

// ─── Classifier: the refused lookup in tsx's own stderr ───────

const WIN = { platform: "win32", packageRoot: "C:\\fake\\unity-mcp", tmpDir: "C:\\Users\\u\\AppData\\Local\\Temp", homeDir: "C:\\Users\\u", env: {}, nodeVersion: "v22.14.0" };

// Captured from direct-tsx runs of src/cli.ts with the preload (Node 22.14.0, tsx 4.22.4), paths swapped for fakes.
const STDERR = {
	// tsx's CLI process, as its ESM modules load (dist/temporary-directory-*.mjs).
	tsxCli: [
		"C:\\fake\\sandbox\\fail-userinfo.cjs:14",
		"\tthrow new SystemError(context);",
		"\t      ^",
		"",
		"SystemError [ERR_SYSTEM_ERROR]: A system error occurred: uv_os_get_passwd returned ENOMEM (not enough memory)",
		"    at Object.userInfo (C:\\fake\\sandbox\\fail-userinfo.cjs:14:8)",
		"    at file:///C:/fake/unity-mcp/node_modules/tsx/dist/temporary-directory-BDDVQOvU.mjs:1:84",
		"    at ModuleJob.run (node:internal/modules/esm/module_job:271:25)",
		"    at async onImport.tracePromise.__proto__ (node:internal/modules/esm/loader:578:26)",
		"    at async asyncRunEntryPointWithESMLoader (node:internal/modules/run_main:116:5) {",
		"  code: 'ERR_SYSTEM_ERROR',",
		"  info: {",
		"    errno: -4057,",
		"    code: 'ENOMEM',",
		"    message: 'not enough memory',",
		"    syscall: 'uv_os_get_passwd'",
		"  },",
		"  errno: [Getter/Setter],",
		"  syscall: [Getter/Setter]",
		"}",
		"",
		"Node.js v22.14.0",
	].join("\n"),
	// The node process tsx's CLI starts, in tsx's --require preflight.cjs (dist/temporary-directory-*.cjs).
	tsxChild: [
		"SystemError [ERR_SYSTEM_ERROR]: A system error occurred: uv_os_get_passwd returned ENOMEM (not enough memory)",
		"    at Object.userInfo (C:\\fake\\sandbox\\fail-userinfo.cjs:14:8)",
		"    at Object.<anonymous> (C:\\fake\\unity-mcp\\node_modules\\tsx\\dist\\temporary-directory-B83uKxJF.cjs:1:97)",
		"    at Module._compile (node:internal/modules/cjs/loader:1554:14)",
		"    at require (node:internal/modules/helpers:136:16) {",
		"  code: 'ERR_SYSTEM_ERROR',",
		"  info: { errno: -4057, code: 'ENOMEM', message: 'not enough memory', syscall: 'uv_os_get_passwd' }",
		"}",
		"",
		"Node.js v22.14.0",
	].join("\n"),
	// Node's own frame, and another libuv code (a POSIX uid without a passwd entry).
	nodeFrame: "SystemError [ERR_SYSTEM_ERROR]: A system error occurred: uv_os_get_passwd returned ENOENT (no such file or directory)\n    at Object.userInfo (node:os:365:11)\n    at file:///C:/fake/unity-mcp/node_modules/tsx/dist/temporary-directory-BDDVQOvU.mjs:1:84",
};

test("classifier: the refused user-account lookup in tsx's stderr is user-info-unavailable (89), with libuv's code", () => {
	for (const [key, code] of [["tsxCli", "ENOMEM"], ["tsxChild", "ENOMEM"], ["nodeFrame", "ENOENT"]] as const) {
		const v = diag.classifyStartupFailure({ ...WIN, stderr: STDERR[key] });
		assert.deepEqual([v.class, v.code, v.exit], ["user-info-unavailable", code, 89], key);
	}
	const v = diag.classifyStartupFailure({ ...WIN, stderr: STDERR.tsxCli });
	assert.equal(v.detail, "SystemError [ERR_SYSTEM_ERROR]: A system error occurred: uv_os_get_passwd returned ENOMEM (not enough memory)");
	const line = diag.formatStartupFailureLine(v, { transmitted: false });
	assert.ok(line.startsWith(`${diag.STARTUP_FAILURE_PREFIX} class=user-info-unavailable code=ENOMEM exit=89 transmitted=false detail="SystemError`), line);
	assert.ok(!line.includes("\n") && line.length <= 720);
	assert.ok(!/fake|C:\\Users\\u/i.test(line), line);
});

test("user-info-unavailable's hint: the process scope to request and what the launchers do instead; never edit tsx or the profile", () => {
	const hint = diag.redact(diag.STARTUP_CLASSES["user-info-unavailable"].hint, WIN, 260);
	assert.ok(hint.endsWith("they answer it from there."), "not cut by the hint's length bound");
	assert.match(hint, /os\.userInfo\(\), the Windows user-account lookup this process may not make: request a process scope that allows it/);
	assert.match(hint, /<pkg>\/bin\/launch\.cjs or <pkg>\/bin\/cli\.cjs with USERNAME set/);
	assert.ok(!/edit|profile|TEMP elsewhere/i.test(hint), hint);
});

test("the classifier needs the refused lookup itself: any other error thrown from inside os.userInfo() is no 89", () => {
	const typeError = diag.classifyStartupFailure({ ...WIN, stderr: "TypeError [ERR_INVALID_ARG_TYPE]: The \"options\" argument must be of type object\n    at Object.userInfo (node:os:365:11)" });
	assert.equal(typeError.class, "server-crash", "an argument error is a crash to report, not a sandbox scope to request");
	const frameOnly = diag.classifyStartupFailure({ ...WIN, stderr: "SystemError [ERR_SYSTEM_ERROR]: A system error occurred\n    at Object.userInfo (node:os:365:11)" });
	assert.deepEqual([frameOnly.class, frameOnly.exit], ["user-info-unavailable", 89], "Node's SystemError from its own frame still is");
});

// tsx's own steps, as tsx's CLI reports them (temp folder, IPC pipe, second node process).
const TSX_STEPS: Record<string, string> = {
	"temp-not-writable": "Error: EPERM: operation not permitted, mkdir 'C:\\Users\\u\\AppData\\Local\\Temp\\tsx-u'\n    at async createIpcServer (file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:53:31431)",
	"ipc-pipe-denied": "Error: listen EACCES: permission denied \\\\?\\pipe\\C:\\Users\\u\\AppData\\Local\\Temp\\tsx-u\\4242.pipe\n    at createIpcServer (file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:53:31431)",
	"node-spawn-denied": "Error: spawn EPERM\n    at ChildProcess.spawn (node:internal/child_process:420:11)\n    at file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:53:2000",
};
const LOADER_ROUTE = "node --import file:///<pkg>/node_modules/tsx/dist/loader.mjs";

test("86/87/88 hints follow what was started: under bin/cli.cjs the route without tsx's CLI runs src/cli.ts with its arguments, never the stdio server", () => {
	for (const [cls, stderr] of Object.entries(TSX_STEPS)) {
		const server = diag.classifyStartupFailure({ ...WIN, stderr });
		const cli = diag.classifyStartupFailure({ ...WIN, stderr, entry: "cli" });
		assert.deepEqual([server.class, cli.class], [cls, cls]);
		assert.equal(server.hint, diag.redact(diag.STARTUP_CLASSES[cls].hint, WIN, 300), `${cls}: the server's hint is the table's`);
		assert.ok(server.hint.includes(`${LOADER_ROUTE} <pkg>/src/server.ts`), server.hint);
		assert.ok(cli.hint.includes(`${LOADER_ROUTE} <pkg>/src/cli.ts <args>`), cli.hint);
		assert.ok(!/server/i.test(cli.hint), `${cls}: ${cli.hint}`);
		assert.ok(!cli.hint.endsWith("…"), "not cut by the hint's length bound");
	}
});

test("86/87/88 hints where this process's user-account lookup is refused: no route through tsx's loader, which needs that lookup too", () => {
	for (const [cls, stderr] of Object.entries(TSX_STEPS)) {
		for (const entry of ["server", "cli"]) {
			const v = diag.classifyStartupFailure({ ...WIN, stderr, entry, userInfoRefused: true });
			assert.equal(v.class, cls);
			assert.ok(!/--import|loader\.mjs|TSX_DISABLE_CACHE/.test(v.hint), `${cls}/${entry}: ${v.hint}`);
			assert.match(v.hint, /Not through tsx's loader alone: it needs the Windows user-account lookup this process may not make\./, `${cls}/${entry}`);
			assert.ok(!v.hint.endsWith("…"), "not cut by the hint's length bound");
		}
	}
	// Where the lookup works (or tsx does not need it) the route stays.
	assert.ok(diag.classifyStartupFailure({ ...WIN, stderr: TSX_STEPS["ipc-pipe-denied"], userInfoRefused: false }).hint.includes(LOADER_ROUTE));
});


test("simulated sandbox: direct tsx dies in os.userInfo() before src/cli.ts runs, with a plain exit 1; its real stderr classifies as 89", { skip: offWindows, timeout: 60_000 }, async () => {
	const temp = freshTemp("direct-tsx");
	const r = await direct(["editors"], runEnv({ temp, port: await closedPort(), nodeOptions: preloads(FAIL_USERINFO) }));
	assert.equal(r.code, 1, r.stderr);
	assert.equal(r.stdout.length, 0);
	assert.match(r.stderr, /uv_os_get_passwd returned ENOMEM \(not enough memory\)/);
	assert.match(r.stderr, /tsx[\\/]dist[\\/]temporary-directory-/, "it is tsx's folder name");
	assert.deepEqual(r.lines, [], "direct tsx has no classified line: only the launchers write it");
	const v = diag.classifyStartupFailure({ stderr: r.stderr, packageRoot });
	assert.deepEqual([v.class, v.code, v.exit], ["user-info-unavailable", "ENOMEM", 89]);
	assert.deepEqual(tsxFolders(temp), [], "tsx died before it made its folder");
});

// ─── The probe and preflight ──────────────────────────────────

test("probe: os.userInfo() answers here; a refused lookup gives libuv's code and syscall, never a name, home or uid", () => {
	assert.equal(diag.probeUserInfo().ok, true);
	const probe = diag.probeUserInfo({ userInfo: failingUserInfo });
	assert.deepEqual(probe, { ok: false, code: "ENOMEM", syscall: "uv_os_get_passwd", message: "uv_os_get_passwd returned ENOMEM (not enough memory)" });
});

const NAME = "probe-user-1138";
const withFallbackName = (): Env => ({ ...process.env, USERNAME: NAME, USER: NAME, USERPROFILE: path.join(os.tmpdir(), NAME), HOME: path.join(os.tmpdir(), NAME) });
const withoutNames = (): Env => {
	const env: Env = { ...process.env };
	for (const key of Object.keys(env)) if (/^(USERNAME|USER|LOGNAME)$/i.test(key)) delete env[key];
	return env;
};
const userCheck = (report: PreflightReport): Check => {
	const check = report.checks.find((c) => c.name === "user-info");
	assert.ok(check, JSON.stringify(report.checks));
	return check;
};

test("preflight lists user-info before tsx's folder; refused with a user name in the environment it is a warning, and tsx's folder is tsx-<that name>", async () => {
	const tmpDir = freshTemp("preflight-fallback");
	const report = await diag.runPreflight({ geteuid: null, userInfo: failingUserInfo, env: withFallbackName(), tmpDir });
	const names = report.checks.map((c) => c.name);
	assert.ok(names.indexOf("esbuild-spawn") < names.indexOf("user-info") && names.indexOf("user-info") < names.indexOf("temp-writable"), names.join());
	const check = userCheck(report);
	assert.deepEqual([check.ok, check.required, check.class, check.code, check.syscall], [false, false, "user-info-unavailable", "ENOMEM", "uv_os_get_passwd"]);
	assert.match(check.detail, /^os\.userInfo\(\) failed: uv_os_get_passwd returned ENOMEM \(not enough memory\)\. bin\/launch\.cjs and bin\/cli\.cjs answer it for tsx from (USERNAME|USER); tsx started directly fails$/);
	assert.ok(!JSON.stringify(check).includes(NAME), "the check never names the user");
	assert.equal(report.ok, true, JSON.stringify(report.checks.filter((c) => !c.ok)));
	assert.equal(report.exit, 0);
	assert.ok(fs.existsSync(path.join(tmpDir, `tsx-${NAME}`)), "the folder tsx gets under the fallback");
	assert.equal(report.checks.find((c) => c.name === "tsx-ipc-pipe")?.ok, true);
});

test("preflight: refused with no user name in the environment -> required, exit 89; tsx's folder and pipe are skipped under the same class", async () => {
	const tmpDir = freshTemp("preflight-nouser");
	const report = await diag.runPreflight({ geteuid: null, userInfo: failingUserInfo, env: withoutNames(), tmpDir });
	const check = userCheck(report);
	assert.deepEqual([check.ok, check.required, check.code, report.ok, report.exit], [false, true, "ENOMEM", false, 89]);
	assert.match(check.detail, /; neither (USERNAME nor USER|USER nor LOGNAME) holds an account name for the launchers' fallback either$/);
	for (const name of ["temp-writable", "tsx-ipc-pipe"]) {
		const skipped = report.checks.find((c) => c.name === name);
		assert.deepEqual([skipped?.ok, skipped?.class], [false, "user-info-unavailable"], name);
		assert.match(String(skipped?.detail), /^skipped: /);
	}
	assert.deepEqual(tsxFolders(tmpDir), []);
});

test("preflight where tsx names its folder by the effective uid: a refused lookup is only informational", async () => {
	const tmpDir = freshTemp("preflight-uid");
	const report = await diag.runPreflight({ geteuid: () => 4242, userInfo: failingUserInfo, env: withoutNames(), tmpDir });
	const check = userCheck(report);
	assert.deepEqual([check.ok, check.required], [false, false]);
	assert.match(check.detail, /tsx does not use it here/);
	assert.ok(fs.existsSync(path.join(tmpDir, "tsx-4242")));
	const healthy = userCheck(await diag.runPreflight({ geteuid: () => 4242, tmpDir }));
	assert.deepEqual([healthy.ok, healthy.required, healthy.detail], [true, false, "os.userInfo() answers"]);
});

test("preflight under a refused lookup: a blocked tsx folder's hint leaves the loader route out; with a working lookup it keeps it, for the entry asked", async () => {
	const blocked = (): string => {
		const tmpDir = freshTemp("preflight-blocked");
		fs.writeFileSync(path.join(tmpDir, `tsx-${NAME}`), "");
		return tmpDir;
	};
	const tempCheck = (report: PreflightReport): Check => {
		const check = report.checks.find((c) => c.name === "temp-writable");
		assert.ok(check && !check.ok && check.class === "temp-not-writable", JSON.stringify(check));
		return check;
	};
	const refused = tempCheck(await diag.runPreflight({ geteuid: null, userInfo: failingUserInfo, env: withFallbackName(), tmpDir: blocked() }));
	assert.ok(!/--import|loader\.mjs/.test(String(refused.hint)), String(refused.hint));
	assert.match(String(refused.hint), /Not through tsx's loader alone/);
	const working = (): os.UserInfo<string> => ({ username: NAME, uid: -1, gid: -1, shell: null, homedir: "" });
	const server = tempCheck(await diag.runPreflight({ geteuid: null, userInfo: working, env: withFallbackName(), tmpDir: blocked() }));
	assert.ok(String(server.hint).includes(`${LOADER_ROUTE} <pkg>/src/server.ts`), String(server.hint));
	const cli = tempCheck(await diag.runPreflight({ geteuid: null, userInfo: working, env: withFallbackName(), tmpDir: blocked(), entry: "cli" }));
	assert.ok(String(cli.hint).includes(`${LOADER_ROUTE} <pkg>/src/cli.ts <args>`), String(cli.hint));
});

test("launch plan: nothing to do while os.userInfo() works or tsx uses the uid; the fallback with a user name; a verdict without one", () => {
	assert.deepEqual(diag.userInfoLaunchPlan({ geteuid: null }), { state: "ok" });
	assert.deepEqual(diag.userInfoLaunchPlan({ geteuid: () => 1, userInfo: failingUserInfo }), { state: "ok" });
	const plan = diag.userInfoLaunchPlan({ geteuid: null, userInfo: failingUserInfo, env: { USERNAME: NAME, USER: NAME, NODE_OPTIONS: "--max-old-space-size=512" } });
	assert.equal(plan.state, "fallback");
	assert.ok(!String(plan.notice).includes(NAME), "the notice names the variable, not the user");
	assert.match(String(plan.env?.NODE_OPTIONS), /^--max-old-space-size=512 --require ".*userinfo-fallback\.cjs"$/);
	assert.equal(plan.env?.[fallback.HOST_NODE_OPTIONS_ENV], JSON.stringify("--max-old-space-size=512"));
	const none = diag.userInfoLaunchPlan({ geteuid: null, userInfo: failingUserInfo, env: {}, platform: "win32" });
	assert.equal(none.state, "unavailable");
	assert.deepEqual([none.verdict?.class, none.verdict?.code, none.verdict?.exit], ["user-info-unavailable", "ENOMEM", 89]);
	assert.equal(none.verdict?.detail, "os.userInfo() failed: uv_os_get_passwd returned ENOMEM (not enough memory); neither USERNAME nor USER holds an account name for the launchers' fallback either");
	// Set, but to nothing an account name can be: the detail must not send the reader looking for an unset variable.
	const rejected = diag.userInfoLaunchPlan({ geteuid: null, userInfo: failingUserInfo, env: { USERNAME: "..\\x", USER: "a/b" }, platform: "win32" });
	assert.equal(rejected.state, "unavailable");
	assert.match(String(rejected.verdict?.detail), /neither USERNAME nor USER holds an account name/);
	assert.ok(!/not set/.test(String(rejected.verdict?.detail)));
	assert.match(String(diag.userInfoLaunchPlan({ geteuid: null, userInfo: failingUserInfo, env: {}, platform: "linux" }).verdict?.detail), /neither USER nor LOGNAME holds an account name/);
});

// ─── The fallback itself ──────────────────────────────────────

/** Runs fn with process.env changed as given (undefined deletes), restoring it afterwards. */
function withProcessEnv<T>(changes: Env, fn: () => T): T {
	const before: Env = {};
	for (const key of Object.keys(changes)) before[key] = process.env[key];
	const apply = (values: Env) => {
		for (const [key, value] of Object.entries(values)) {
			if (value === undefined) delete process.env[key];
			else process.env[key] = value;
		}
	};
	apply(changes);
	try {
		return fn();
	} finally {
		apply(before);
	}
}

test("the fallback answers os.userInfo() only when the real call throws, as Node would from the environment; with no name it rethrows the real error", () => {
	const real = os.userInfo();
	const working = { userInfo: () => real };
	assert.equal(fallback.installUserInfoFallback(working), true);
	assert.equal(working.userInfo(), real, "a working lookup's own answer, untouched");
	assert.equal(fallback.installUserInfoFallback(working), false, "never wrapped twice");

	const error = refusedLookup();
	const refused = {
		userInfo: () => {
			throw error;
		},
	};
	fallback.installUserInfoFallback(refused);
	const home = path.join(os.tmpdir(), NAME);
	const answer = withProcessEnv({ USERNAME: NAME, USER: NAME, USERPROFILE: home, HOME: home }, () => refused.userInfo()) as os.UserInfo<string>;
	assert.equal(answer.username, NAME);
	assert.equal(answer.homedir, home);
	if (windows) assert.deepEqual([answer.uid, answer.gid, answer.shell], [-1, -1, null], "Windows' own uid, gid and shell");
	assert.throws(() => withProcessEnv({ USERNAME: undefined, USER: undefined, LOGNAME: undefined }, () => refused.userInfo()), (e) => e === error);

	const buffers = fallback.fallbackUserInfo({ USERNAME: NAME, USERPROFILE: home }, "win32", { encoding: "buffer" });
	assert.ok(Buffer.isBuffer(buffers?.username) && buffers?.username.toString() === NAME);
	const plain = fallback.fallbackUserInfo({ USERNAME: NAME }, "win32");
	assert.equal(Object.getPrototypeOf(plain), Object.getPrototypeOf(os.userInfo()), "a null-prototype object, like Node's");
	assert.deepEqual({ ...plain }, { uid: -1, gid: -1, username: NAME, homedir: "", shell: null });
});

test("the fallback stands in only for a refused lookup (Node's SystemError): an argument error from the real call is rethrown as is", () => {
	const argError = Object.assign(new TypeError('The "options" argument must be of type object'), { code: "ERR_INVALID_ARG_TYPE" });
	const strict = {
		userInfo: () => {
			throw argError;
		},
	};
	fallback.installUserInfoFallback(strict);
	assert.throws(() => withProcessEnv({ USERNAME: NAME, USER: NAME }, () => strict.userInfo()), (e) => e === argError);
	const refused = {
		userInfo: () => {
			throw refusedLookup();
		},
	};
	fallback.installUserInfoFallback(refused);
	assert.equal((withProcessEnv({ USERNAME: NAME, USER: NAME }, () => refused.userInfo()) as os.UserInfo<string>).username, NAME);
});

test("the fallback's user name: USERNAME then USER on Windows, USER then LOGNAME elsewhere; nothing that is no account name", () => {
	assert.deepEqual(fallback.fallbackUserName({ USERNAME: "a", USER: "b" }, "win32"), { name: "a", from: "USERNAME" });
	assert.deepEqual(fallback.fallbackUserName({ USER: "b" }, "win32"), { name: "b", from: "USER" });
	assert.deepEqual(fallback.fallbackUserName({ USERNAME: "a", USER: "b", LOGNAME: "c" }, "linux"), { name: "b", from: "USER" });
	assert.deepEqual(fallback.fallbackUserName({ LOGNAME: "c" }, "darwin"), { name: "c", from: "LOGNAME" });
	assert.equal(fallback.fallbackUserName({ USERNAME: "John Smith" }, "win32")?.name, "John Smith", "spaces are fine in account names");
	for (const bad of ["", "  ", "..\\x", "a/b", "a\nb"]) assert.equal(fallback.fallbackUserName({ USERNAME: bad }, "win32"), null, JSON.stringify(bad));
	assert.equal(fallback.fallbackUserName({}, "win32"), null);
});

test("the preload: Node parses it from NODE_OPTIONS (a path with spaces too), installs it only beside the host's NODE_OPTIONS, and it changes nothing while the lookup works", () => {
	const dir = path.join(fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), "preload-"))), "a dir with spaces & 'quotes'");
	fs.mkdirSync(dir);
	const copy = path.join(dir, "userinfo-fallback.cjs");
	fs.copyFileSync(path.join(packageRoot, "bin", "userinfo-fallback.cjs"), copy);
	const shim = require(copy) as Fallback;
	const script = "const os = require('os'); process.stdout.write(JSON.stringify({ installed: os.userInfo.__unityMcpUserInfoFallback === true, info: os.userInfo() }))";
	const runWith = (env: Env) => {
		const r = child_process.spawnSync(process.execPath, ["-e", script], { env, encoding: "utf8", windowsHide: true });
		assert.equal(r.status, 0, r.stderr);
		return JSON.parse(r.stdout) as { installed: boolean; info: os.UserInfo<string> };
	};
	const base = runEnv({ temp: os.tmpdir(), port: 1 });
	const env = shim.withFallbackPreload({ ...base, NODE_OPTIONS: "--no-deprecation" });
	assert.equal(env.NODE_OPTIONS, `--no-deprecation --require ${JSON.stringify(copy)}`);
	assert.equal(env[shim.HOST_NODE_OPTIONS_ENV], JSON.stringify("--no-deprecation"));
	const preloaded = runWith(env);
	assert.equal(preloaded.installed, true);
	assert.deepEqual(preloaded.info, { ...os.userInfo() }, "the real answer while the lookup works");
	assert.equal(shim.withFallbackPreload(base)[shim.HOST_NODE_OPTIONS_ENV], "null", "no NODE_OPTIONS on the host: null to put back");
	// The same preload without the launchers' variable beside it does nothing.
	assert.equal(runWith({ ...env, [shim.HOST_NODE_OPTIONS_ENV]: undefined }).installed, false);
	// Under the simulated sandbox it answers from the environment.
	const sandboxed = runWith(shim.withFallbackPreload({ ...base, NODE_OPTIONS: preloads(FAIL_USERINFO), USERNAME: NAME, USER: NAME }));
	assert.equal(sandboxed.info.username, NAME);
});

// ─── The server launcher under the simulated sandbox ──────────

interface ProbedEnv {
	nodeOptions: string | null;
	hostNodeOptions: string | null;
	cliLauncher: string | null;
	fallbackInstalled: boolean;
}
const probed = (dir: string, entry: string): ProbedEnv => JSON.parse(fs.readFileSync(path.join(dir, `${entry}.json`), "utf8")) as ProbedEnv;

test("launch.cjs: with the lookup refused the real server starts through the fallback: one notice, tsx's own folder name, and its children get the host's NODE_OPTIONS back", { skip: offWindows, timeout: 90_000 }, async () => {
	assert.ok(realUser, "this machine's own lookup works");
	const port = await closedPort();
	const host = preloads(FAIL_USERINFO, ENV_PROBE);
	const sandboxed = { temp: freshTemp("launch-sandboxed"), out: freshTemp("launch-probe") };
	const r = await runNode([launchCjs], runEnv({ temp: sandboxed.temp, port, nodeOptions: host, extra: { ENV_PROBE_OUT: sandboxed.out } }), { send: INIT });
	assert.equal(r.code, 0, r.stderr);
	assert.equal((JSON.parse(r.stdout.toString().split("\n")[0]) as { id: number }).id, 1, "initialize answered");
	assert.deepEqual(r.lines, []);
	assert.deepEqual(r.stderr.split(/\r?\n/).filter((l) => NOTICE.test(l)), [`[unity-mcp launcher] ${expectedNotice()}`], "once, naming the variable, not the user");
	assert.deepEqual(tsxFolders(sandboxed.temp), [`tsx-${realUser}`], "the folder tsx names itself when the lookup works");
	assert.deepEqual(probed(sandboxed.out, "server.ts"), { nodeOptions: host, hostNodeOptions: null, cliLauncher: null, fallbackInstalled: false }, "what the server starts inherits the host's NODE_OPTIONS, not the preload");

	// The same start with a working lookup: no notice, no preload, the same folder.
	const healthy = { temp: freshTemp("launch-healthy"), out: freshTemp("launch-probe") };
	const ok = await runNode([launchCjs], runEnv({ temp: healthy.temp, port, nodeOptions: preloads(ENV_PROBE), extra: { ENV_PROBE_OUT: healthy.out } }), { send: INIT });
	assert.equal(ok.code, 0, ok.stderr);
	assert.ok(!NOTICE.test(ok.stderr) && !ok.stderr.includes("userinfo-fallback"), ok.stderr);
	assert.deepEqual(tsxFolders(healthy.temp), tsxFolders(sandboxed.temp));
	assert.deepEqual(probed(healthy.out, "server.ts"), { nodeOptions: preloads(ENV_PROBE), hostNodeOptions: null, cliLauncher: null, fallbackInstalled: false });
});

test("launch.cjs: refused with no user name to fall back on -> one line before anything starts: user-info-unavailable, exit 89, transmitted=false", { skip: offWindows, timeout: 60_000 }, async () => {
	const temp = freshTemp("launch-nouser");
	const r = await runNode([launchCjs], runEnv({ temp, port: await closedPort(), nodeOptions: preloads(FAIL_USERINFO), withoutUser: true }), { send: INIT });
	assert.equal(r.code, 89, r.stderr);
	assert.equal(r.stdout.length, 0);
	assert.equal(r.lines.length, 1, r.stderr);
	assert.match(r.lines[0], /class=user-info-unavailable code=ENOMEM exit=89 transmitted=false requests=0 toolCalls=0 detail="os\.userInfo\(\) failed: uv_os_get_passwd returned ENOMEM \(not enough memory\); neither USERNAME nor USER holds an account name/);
	assert.deepEqual(tsxFolders(temp), [], "nothing was started");
});

test("launch.cjs: the lookup works here but not in tsx's processes -> classified from tsx's stderr as 89", { skip: offWindows, timeout: 60_000 }, async () => {
	const r = await runNode([launchCjs], runEnv({ temp: freshTemp("launch-tsxonly"), port: await closedPort(), nodeOptions: preloads(FAIL_IN_TSX_ONLY) }));
	assert.equal(r.code, 89, r.stderr);
	assert.equal(r.lines.length, 1, r.stderr);
	assert.match(r.lines[0], /class=user-info-unavailable code=ENOMEM exit=89 transmitted=false requests=0 toolCalls=0 detail="SystemError \[ERR_SYSTEM_ERROR\]: A system error occurred: uv_os_get_passwd returned ENOMEM/);
	assert.ok(r.stderr.indexOf("uv_os_get_passwd") < r.stderr.indexOf(diag.STARTUP_FAILURE_PREFIX), "tsx's own stderr is relayed above the line");
});

test("launch.cjs --preflight under the refused lookup: user-info with code and syscall, a warning while USERNAME can stand in, exit 89 when nothing can", { skip: offWindows, timeout: 60_000 }, async () => {
	const port = await closedPort();
	const warned = await runNode([launchCjs, "--preflight"], runEnv({ temp: freshTemp("preflight-cli"), port, nodeOptions: preloads(FAIL_USERINFO) }));
	assert.equal(warned.code, 0, warned.stderr);
	assert.match(warned.stderr, /preflight: ok; warnings: user-info/);
	const check = userCheck(JSON.parse(warned.stdout.toString()) as PreflightReport);
	assert.deepEqual([check.ok, check.required, check.code, check.syscall], [false, false, "ENOMEM", "uv_os_get_passwd"]);
	assert.ok(realUser && !JSON.stringify(check).includes(realUser));

	const failed = await runNode([launchCjs, "--preflight"], runEnv({ temp: freshTemp("preflight-cli"), port, nodeOptions: preloads(FAIL_USERINFO), withoutUser: true }));
	assert.equal(failed.code, 89, failed.stderr);
	assert.match(failed.stderr, /preflight: FAILED \(user-info, temp-writable, tsx-ipc-pipe\)/);
});

test("refused lookup, then a blocked tsx folder: both launchers end with 86 and leave out the loader route, which dies in that same lookup", { skip: offWindows, timeout: 90_000 }, async () => {
	const port = await closedPort();
	const blockedEnv = (): Env => {
		const temp = freshTemp("blocked-tsx");
		fs.writeFileSync(path.join(temp, `tsx-${NAME}`), "");
		return runEnv({ temp, port, nodeOptions: preloads(FAIL_USERINFO), extra: { USERNAME: NAME } });
	};
	for (const [label, args, prefix] of [
		["cli.cjs", [cliCjs, "editors"], "[unity-mcp cli launcher]"],
		["launch.cjs", [launchCjs], "[unity-mcp launcher]"],
	] as const) {
		const r = await runNode([...args], blockedEnv());
		assert.equal(r.code, 86, `${label}: ${r.stderr}`);
		assert.ok(r.stderr.includes(`${prefix} ${expectedNotice()}`), `${label} ran tsx through the fallback: ${r.stderr}`);
		assert.equal(r.lines.length, 1, r.stderr);
		assert.match(r.lines[0], /class=temp-not-writable code=EEXIST exit=86 transmitted=false /);
		assert.ok(!/--import|loader\.mjs/.test(r.lines[0]), `${label}: ${r.lines[0]}`);
		assert.match(r.lines[0], /Not through tsx's loader alone: it needs the Windows user-account lookup this process may not make\./);
	}
	// The route left out: tsx's loader alone, in the same process scope, dies in the lookup before anything runs.
	const loader = pathToFileURL(path.join(packageRoot, "node_modules", "tsx", "dist", "loader.mjs")).href;
	const viaLoader = await runNode(["--import", loader, cliEntry, "editors"], { ...blockedEnv(), TSX_DISABLE_CACHE: "1" });
	assert.equal(viaLoader.code, 1, viaLoader.stderr);
	assert.equal(viaLoader.stdout.length, 0);
	assert.match(viaLoader.stderr, /uv_os_get_passwd returned ENOMEM/);
});

// ─── The CLI launcher ─────────────────────────────────────────

test("cli.cjs: a healthy run gives exactly what direct tsx gives: stdout byte for byte, stderr and the exit code", { timeout: 120_000 }, async () => {
	const env = runEnv({ temp: freshTemp("cli-healthy"), port: await closedPort() });
	const skill = fs.readFileSync(path.join(packageRoot, "skills", "unity-mcp", "SKILL.md"));
	// Arguments as an agent's harness quotes them: a project path with spaces, JSON with quotes, a backslash and an empty string.
	const spaced = fs.mkdtempSync(path.join(os.tmpdir(), "cli project with spaces "));
	// Status now contains actual connection timestamps. A dry run against a known
	// missing project gives a deterministic response that echoes the quoted path.
	const missingProject = path.join(spaced, 'missing "quoted" directory');
	const quoted = ["--project", spaced, "call", "unity_install_package", JSON.stringify({ projectPath: missingProject, dryRun: true, extra: "" })];
	for (const args of [["skill", "show"], ["editors"], ["call", "unity_get_status", "{not json"], ["--help"], quoted]) {
		const [a, b] = [await direct(args, env), await viaLauncher(args, env)];
		assert.equal(b.code, a.code, `${args.join(" ")}: ${b.stderr}`);
		assert.ok(b.stdout.equals(a.stdout), `${args.join(" ")}: stdout differs`);
		assert.equal(b.stderr, a.stderr, args.join(" "));
		if (args === quoted) {
			assert.equal(b.code, 1);
			assert.ok(b.stderr.includes(JSON.stringify(missingProject).slice(1, -1)), "the parsed project path survives both launchers");
		}
		assert.deepEqual(b.lines, []);
	}
	const shown = await viaLauncher(["skill", "show"], env);
	assert.ok(shown.stdout.equals(skill), "the CLI's own bytes, nothing added");
	assert.equal(shown.code, 0);
	const editors = await viaLauncher(["editors"], env);
	assert.equal(editors.code, 1, "no editor: the CLI's own exit 1, passed through");
	assert.equal((JSON.parse(editors.stdout.toString()) as { count: number }).count, 0);
	const badJson = await viaLauncher(["call", "unity_get_status", "{not json"], env);
	assert.equal(badJson.code, 1);
	assert.match(badJson.stderr, /^params (argument )?is not valid JSON/m);
});

test("cli.cjs: with the lookup refused the CLI runs through the fallback, gives the healthy output, and what it starts gets the host's NODE_OPTIONS", { skip: offWindows, timeout: 90_000 }, async () => {
	const port = await closedPort();
	const out = freshTemp("cli-probe");
	const host = preloads(FAIL_USERINFO, ENV_PROBE);
	const temp = freshTemp("cli-sandboxed");
	const r = await viaLauncher(["editors"], runEnv({ temp, port, nodeOptions: host, extra: { ENV_PROBE_OUT: out } }));
	const healthy = await viaLauncher(["editors"], runEnv({ temp: freshTemp("cli-healthy"), port }));
	assert.equal(r.code, 1, r.stderr);
	assert.ok(r.stdout.equals(healthy.stdout), "the same JSON");
	assert.deepEqual(r.stderr.split(/\r?\n/).filter((l) => l !== ""), [`[unity-mcp cli launcher] ${expectedNotice()}`], "the notice is all the launcher adds");
	assert.deepEqual(tsxFolders(temp), [`tsx-${realUser}`]);
	assert.deepEqual(probed(out, "cli.ts"), { nodeOptions: host, hostNodeOptions: null, cliLauncher: null, fallbackInstalled: false });
});

test("cli.cjs: dying before src/cli.ts runs with no fallback possible -> one classified line, transmitted=false, exit 89", { skip: offWindows, timeout: 60_000 }, async () => {
	const port = await closedPort();
	const noUser = await viaLauncher(["editors"], runEnv({ temp: freshTemp("cli-nouser"), port, nodeOptions: preloads(FAIL_USERINFO), withoutUser: true }));
	assert.equal(noUser.code, 89, noUser.stderr);
	assert.equal(noUser.stdout.length, 0);
	assert.deepEqual(noUser.stderr.trim().split(/\r?\n/), noUser.lines, "the line is all: nothing was started");
	assert.match(noUser.lines[0], /^\[unity-mcp\] startup failed before RPC: class=user-info-unavailable code=ENOMEM exit=89 transmitted=false detail="os\.userInfo\(\) failed: /);

	const tsxOnly = await viaLauncher(["editors"], runEnv({ temp: freshTemp("cli-tsxonly"), port, nodeOptions: preloads(FAIL_IN_TSX_ONLY) }));
	assert.equal(tsxOnly.code, 89, tsxOnly.stderr);
	assert.equal(tsxOnly.stdout.length, 0);
	assert.equal(tsxOnly.lines.length, 1, tsxOnly.stderr);
	assert.match(tsxOnly.lines[0], /class=user-info-unavailable code=ENOMEM exit=89 transmitted=false detail="SystemError \[ERR_SYSTEM_ERROR\]: A system error occurred: uv_os_get_passwd returned ENOMEM \(not enough memory\)"/);
	assert.ok(tsxOnly.stderr.indexOf("Node.js v") < tsxOnly.stderr.indexOf(diag.STARTUP_FAILURE_PREFIX), "tsx's own stderr is relayed above the line");
});

/**
 * A package whose "tsx" is a script: it writes what FAKE_MODE says, so the
 * launcher's side can be tested anywhere. With installed false it has no
 * node_modules at all (a first run).
 */
function fakeCliPackage(installed = true): string {
	const root = fs.mkdtempSync(path.join(os.tmpdir(), "fake-cli-"));
	const fakeTsx = `const started = process.env.${cliLauncher.CLI_LAUNCHER_ENV} ? ${JSON.stringify(cliLauncher.CLI_STARTED_LINE)} : "";
const mode = process.env.FAKE_MODE;
const fail = (text) => {
	process.stderr.write(text + "\\n");
	process.exit(1);
};
if (mode === "temp-denied") {
	fail(${JSON.stringify(TSX_STEPS["temp-not-writable"])});
} else if (mode === "spawn-denied") {
	fail(${JSON.stringify(TSX_STEPS["node-spawn-denied"])});
} else if (mode === "wait") {
	process.stderr.write(started);
	setInterval(() => {}, 1000);
} else if (mode === "pipe-denied") {
	process.stderr.write("Error: listen EACCES: permission denied \\\\\\\\?\\\\pipe\\\\C:\\\\Temp\\\\tsx-u\\\\1.pipe\\n");
	process.exit(1);
} else if (mode === "cli-error") {
	process.stderr.write("(node:1) Warning: before the CLI\\n");
	process.stderr.write(started.slice(0, 9));
	setTimeout(() => {
		process.stderr.write(started.slice(9) + "unity-mcp cli: boom\\n");
		process.stdout.write('{"partial":true}\\n');
		process.exit(1);
	}, 50);
} else if (mode === "retryable") {
	process.stderr.write(started + "{\\"retryable\\":true}\\n");
	process.exit(3);
}
`;
	for (const [rel, content] of Object.entries({ "package.json": "{}", "src/cli.ts": "", "src/cli-support.ts": "", "src/server.ts": "", "src/server-core.ts": "", ...(installed && { "node_modules/tsx/dist/cli.mjs": fakeTsx }) })) {
		fs.mkdirSync(path.dirname(path.join(root, rel)), { recursive: true });
		fs.writeFileSync(path.join(root, rel), content);
	}
	fs.mkdirSync(path.join(root, "bin"));
	for (const name of fs.readdirSync(path.join(packageRoot, "bin")).filter((n) => n.endsWith(".cjs"))) fs.copyFileSync(path.join(packageRoot, "bin", name), path.join(root, "bin", name));
	return root;
}

test("cli.cjs: before the CLI's started line a failure is classified (transmitted=false); after it, output and exit code pass through, minus that line", { timeout: 60_000 }, async () => {
	const root = fakeCliPackage();
	const env = (mode: string): Env => ({ ...runEnv({ temp: freshTemp("cli-fake"), port: 1 }), FAKE_MODE: mode, ESBUILD_BINARY_PATH: diag.esbuildBinaryPath({ packageRoot }) });
	const run = (mode: string) => runNode([path.join(root, "bin", "cli.cjs"), "editors"], env(mode));

	const denied = await run("pipe-denied");
	assert.equal(denied.code, 87, denied.stderr);
	assert.equal(denied.lines.length, 1, denied.stderr);
	assert.match(denied.lines[0], /class=ipc-pipe-denied code=EACCES exit=87 transmitted=false detail=/);
	assert.ok(!denied.lines[0].includes("requests="), "the CLI forwards no JSON-RPC: no request counts");
	// Every hint that offers a way around tsx's CLI names the CLI's entry and its arguments, not the stdio server.
	for (const [mode, cls, exit] of [["pipe-denied", "ipc-pipe-denied", 87], ["temp-denied", "temp-not-writable", 86], ["spawn-denied", "node-spawn-denied", 88]] as const) {
		const r = mode === "pipe-denied" ? denied : await run(mode);
		assert.equal(r.code, exit, `${mode}: ${r.stderr}`);
		assert.equal(r.lines.length, 1, r.stderr);
		assert.match(r.lines[0], new RegExp(`class=${cls} `));
		const hint = r.lines[0].slice(r.lines[0].indexOf(" hint="));
		assert.ok(hint.includes(`${LOADER_ROUTE} <pkg>/src/cli.ts <args>`), `${mode}: ${r.lines[0]}`);
		assert.ok(!/server/i.test(hint), `${mode}: ${hint}`);
	}

	const failedAfter = await run("cli-error");
	assert.equal(failedAfter.code, 1, "the CLI's own exit");
	assert.deepEqual(failedAfter.lines, []);
	assert.equal(failedAfter.stderr, "(node:1) Warning: before the CLI\nunity-mcp cli: boom\n", "the started line is dropped, even split across writes");
	assert.equal(failedAfter.stdout.toString(), '{"partial":true}\n');

	const retryable = await run("retryable");
	assert.equal(retryable.code, 3);
	assert.equal(retryable.stderr, '{"retryable":true}\n');
});

test("cli.cjs: a stop it forwards (Ctrl+C) ends with 128 + the signal, as direct tsx does (130), not a re-raise that Windows turns into exit 1", { timeout: 60_000 }, async () => {
	const root = fakeCliPackage();
	const r = await runNode(["--require", EMIT_SIGINT, path.join(root, "bin", "cli.cjs"), "editors"], { ...runEnv({ temp: freshTemp("cli-sigint"), port: 1 }), FAKE_MODE: "wait" });
	assert.equal(r.code, 130, r.stderr);
	assert.deepEqual(r.lines, [], "a requested stop is no failed start");
});

test("launch.cjs: refused lookup and no user name on a first run (no node_modules) -> 89 at once, before npm install", { skip: offWindows, timeout: 60_000 }, async () => {
	const root = fakeCliPackage(false);
	const r = await runNode([path.join(root, "bin", "launch.cjs")], runEnv({ temp: freshTemp("launch-firstrun"), port: 1, nodeOptions: preloads(FAIL_USERINFO), withoutUser: true }));
	assert.equal(r.code, 89, r.stderr);
	assert.ok(!/installing dependencies/.test(r.stderr), r.stderr);
	assert.equal(r.lines.length, 1, r.stderr);
	assert.ok(!fs.existsSync(path.join(root, "node_modules")), "npm never ran");
});

// ─── A folder above the package that Node may not read ────────

/** Node uses paths as given with these: no real-path lookup, which reads every folder above a file. */
const PRESERVE_FLAGS = ["--preserve-symlinks", "--preserve-symlinks-main"];

test("cli.cjs and launch.cjs pass --preserve-symlinks and --preserve-symlinks-main on to tsx and to the node process tsx starts; in NODE_OPTIONS both reach them too", { timeout: 180_000 }, async () => {
	const port = await closedPort();
	type Seen = { argv1: string; execArgv: string[]; nodeOptions: string | null };
	const run = async (args: string[], send?: string, nodeOptions = ""): Promise<{ r: Run; seen: Seen[] }> => {
		const out = path.join(freshTemp("flags-probe"), "seen.ndjson");
		const r = await runNode(args, runEnv({ temp: freshTemp("flags-temp"), port, nodeOptions: `${preloads(FLAGS_PROBE)}${nodeOptions}`, extra: { FLAGS_PROBE_OUT: out } }), send ? { send } : {});
		const seen = fs.readFileSync(out, "utf8").split("\n").filter((l) => l !== "").map((l) => JSON.parse(l) as Seen);
		return { r, seen };
	};
	const withScript = (seen: Seen[], script: RegExp): Seen[] => seen.filter((s) => script.test(s.argv1.replace(/\\/g, "/")));
	const tsxScript = /\/node_modules\/tsx\/dist\/cli\.mjs$/;
	const optionFlags = (seen: Seen): string[] => PRESERVE_FLAGS.filter((flag) => (seen.nodeOptions ?? "").split(/\s+/).includes(flag));
	for (const [launcher, args, entry, send] of [
		[cliCjs, ["editors"], /\/src\/cli\.ts$/, undefined],
		[launchCjs, [], /\/src\/server\.ts$/, INIT],
	] as const) {
		const flagged = await run([...PRESERVE_FLAGS, launcher, ...args], send);
		const plain = await run([launcher, ...args], send);
		// What a wrapper that builds its own node command line does: both flags in the child's NODE_OPTIONS.
		const optioned = await run([launcher, ...args], send, ` ${PRESERVE_FLAGS.join(" ")}`);
		for (const script of [tsxScript, entry]) {
			const given = withScript(flagged.seen, script);
			assert.equal(given.length, 1, `${script}: ${JSON.stringify(flagged.seen)}`);
			for (const flag of PRESERVE_FLAGS) assert.ok(given[0].execArgv.includes(flag), `${script} lacks ${flag}: ${JSON.stringify(given[0])}`);
			const none = withScript(plain.seen, script);
			assert.equal(none.length, 1, `${script}: ${JSON.stringify(plain.seen)}`);
			assert.ok(!none[0].execArgv.some((a) => PRESERVE_FLAGS.includes(a)), `only flags the caller gave: ${JSON.stringify(none[0])}`);
			assert.deepEqual(optionFlags(none[0]), [], JSON.stringify(none[0]));
			// Flags from NODE_OPTIONS never show in execArgv: the environment carries them to every child.
			const inherited = withScript(optioned.seen, script);
			assert.equal(inherited.length, 1, `${script}: ${JSON.stringify(optioned.seen)}`);
			assert.deepEqual(optionFlags(inherited[0]), PRESERVE_FLAGS, `${script}: ${JSON.stringify(inherited[0])}`);
		}
		for (const other of [flagged, optioned]) {
			assert.equal(other.r.code, plain.r.code, other.r.stderr);
			assert.ok(other.r.stdout.equals(plain.r.stdout), `${path.basename(launcher)}: the same output`);
			assert.deepEqual(other.r.lines, []);
		}
	}
});

test("cli.cjs: with the lookup refused and both preserve flags in NODE_OPTIONS, the flags reach tsx and src/cli.ts beside the fallback's preload, and what the CLI starts gets them back with the host's NODE_OPTIONS", { skip: offWindows, timeout: 90_000 }, async () => {
	const port = await closedPort();
	const out = freshTemp("cli-preserve-probe");
	const seenFile = path.join(freshTemp("cli-preserve-flags"), "seen.ndjson");
	const host = `${preloads(FAIL_USERINFO, ENV_PROBE, FLAGS_PROBE)} ${PRESERVE_FLAGS.join(" ")}`;
	const r = await viaLauncher(["editors"], runEnv({ temp: freshTemp("cli-preserve-sandboxed"), port, nodeOptions: host, extra: { ENV_PROBE_OUT: out, FLAGS_PROBE_OUT: seenFile } }));
	const healthy = await viaLauncher(["editors"], runEnv({ temp: freshTemp("cli-healthy"), port }));
	assert.equal(r.code, 1, r.stderr);
	assert.ok(r.stdout.equals(healthy.stdout), "the same JSON");
	assert.deepEqual(r.stderr.split(/\r?\n/).filter((l) => l !== ""), [`[unity-mcp cli launcher] ${expectedNotice()}`], "the notice is all the launcher adds");
	const seen = fs.readFileSync(seenFile, "utf8").split("\n").filter((l) => l !== "").map((l) => JSON.parse(l) as { argv1: string; nodeOptions: string | null });
	for (const script of [/\/node_modules\/tsx\/dist\/cli\.mjs$/, /\/src\/cli\.ts$/]) {
		const found = seen.filter((s) => script.test(s.argv1.replace(/\\/g, "/")));
		assert.equal(found.length, 1, `${script}: ${JSON.stringify(seen)}`);
		const options = String(found[0].nodeOptions);
		assert.ok(options.startsWith(`${host} --require `) && options.includes("userinfo-fallback.cjs"), `${script}: the host's NODE_OPTIONS, flags included, then the preload: ${options}`);
	}
	// cli.ts puts the host's own NODE_OPTIONS back, flags included, for what it starts.
	assert.deepEqual(probed(out, "cli.ts"), { nodeOptions: host, hostNodeOptions: null, cliLauncher: null, fallbackInstalled: false });
});

test("cli.cjs --preflight: the CLI's own report on stdout and the first failure's exit, and nothing started; after a command word it is passed on to src/cli.ts", { timeout: 60_000 }, async () => {
	const root = fakeCliPackage();
	// "retryable": had tsx run, it would print its started line and a result and exit 3.
	const env = { ...runEnv({ temp: freshTemp("cli-preflight"), port: 1 }), FAKE_MODE: "retryable", ESBUILD_BINARY_PATH: diag.esbuildBinaryPath({ packageRoot }) };
	const r = await runNode([path.join(root, "bin", "cli.cjs"), "--preflight"], env);
	assert.equal(r.code, 82, r.stderr);
	const report = JSON.parse(r.stdout.toString()) as PreflightReport;
	assert.deepEqual([report.ok, report.exit], [false, 82]);
	const dependencies = report.checks.find((c) => c.name === "dependencies");
	assert.deepEqual([dependencies?.ok, dependencies?.class], [false, "dependencies-missing"], JSON.stringify(report.checks));
	assert.equal(report.checks.find((c) => c.name === "package-files")?.ok, true, JSON.stringify(report.checks));
	assert.ok(report.checks.some((c) => c.name === "package-path"), "the path to the CLI's entry is checked");
	assert.match(r.stderr, /^\[unity-mcp cli launcher\] preflight: FAILED \(dependencies/m);
	assert.doesNotMatch(r.stderr, /retryable/, "tsx never ran");
	assert.deepEqual(r.lines, [], "a report, not a startup line");

	// Regression: the CLI's preflight read only the server's files, so without src/cli.ts it passed
	// package-files while every CLI start failed with ERR_MODULE_NOT_FOUND (83).
	fs.rmSync(path.join(root, "src", "cli.ts"));
	const noEntry = await runNode([path.join(root, "bin", "cli.cjs"), "--preflight"], env);
	assert.equal(noEntry.code, 83, noEntry.stderr);
	const files = (JSON.parse(noEntry.stdout.toString()) as PreflightReport).checks.find((c) => c.name === "package-files");
	assert.deepEqual([files?.ok, files?.class, files?.code, files?.detail], [false, "package-unreadable", "ENOENT", "ENOENT reading <pkg>/src/cli.ts"]);
	assert.match(noEntry.stderr, /^\[unity-mcp cli launcher\] preflight: FAILED \(package-files, dependencies/m);
	fs.writeFileSync(path.join(root, "src", "cli.ts"), "");

	// Not the first argument: passed on to tsx (the fake one runs and exits 3). The real src/cli.ts
	// refuses it there, whatever the command (cli-support.test.ts).
	const passed = await runNode([path.join(root, "bin", "cli.cjs"), "editors", "--preflight"], env);
	assert.equal(passed.code, 3, passed.stderr);

	// This package: every requirement holds here, as the server's preflight finds.
	const real = await runNode([cliCjs, "--preflight"], runEnv({ temp: freshTemp("cli-preflight-real"), port: 1 }));
	assert.equal(real.code, 0, real.stderr);
	const realReport = JSON.parse(real.stdout.toString()) as PreflightReport;
	assert.equal(realReport.ok, true, JSON.stringify(realReport.checks));
	assert.ok(realReport.checks.some((c) => c.name === "package-path" && c.ok), JSON.stringify(realReport.checks));
	assert.match(real.stderr, /^\[unity-mcp cli launcher\] preflight: ok/m);
});

test("a launcher whose own modules cannot be loaded writes one classified line, not Node's stack", { timeout: 60_000 }, async () => {
	// The real path, as Node runs the launcher without --preserve-symlinks-main and reports the errors
	// of its lookups: on macOS the temp folder lies behind the /var link.
	const root = fs.realpathSync(fakeCliPackage());
	const temp = freshTemp("own-modules");
	const env = runEnv({ temp, port: 1 });
	const sibling = path.join(root, "bin", "startup-diagnostics.cjs");
	const failWith = (message: string, syscall: string, at: string): void =>
		fs.writeFileSync(sibling, `throw Object.assign(new Error(${JSON.stringify(message)}), { code: "EPERM", errno: -4048, syscall: ${JSON.stringify(syscall)}, path: ${JSON.stringify(at)} });\n`);
	/** The line startup-diagnostics.cjs itself would write: the launchers' copy must not drift from it. */
	const expected = (cls: string, entry: string, message: string, traffic: { transmitted: boolean; requests?: number; toolCalls?: number }): string => {
		const where = { packageRoot: root, tmpDir: temp };
		const verdict = { class: cls, code: "EPERM", exit: diag.STARTUP_CLASSES[cls].exit, detail: diag.redact(`Error: ${message}`, where), hint: diag.redact(diag.startupHint(cls, { entry }), where, 260) };
		return diag.formatStartupFailureLine(verdict, traffic);
	};
	const stderrLines = (r: Run): string[] => r.stderr.split(/\r?\n/).filter((l) => l !== "");

	// Node's real-path lookup refused on the folder above the package.
	const above = path.dirname(root);
	const denied = `EPERM: operation not permitted, lstat '${above}'`;
	failWith(denied, "lstat", above);
	const cli = await runNode([path.join(root, "bin", "cli.cjs"), "editors"], env);
	assert.equal(cli.code, 90, cli.stderr);
	assert.equal(cli.stdout.length, 0);
	assert.deepEqual(stderrLines(cli), [expected("package-path-denied", "cli", denied, { transmitted: false })]);
	assert.match(cli.lines[0], /class=package-path-denied code=EPERM exit=90 transmitted=false detail="Error: EPERM: operation not permitted, lstat '[^"]*'" hint="[^"]*--preserve-symlinks --preserve-symlinks-main <pkg>\/bin\/cli\.cjs <args> \(or both flags in NODE_OPTIONS for that process only\), or allow reading those folders\."$/);
	assert.ok(!/^\s*at /m.test(cli.stderr), cli.stderr);

	const preflight = await runNode([path.join(root, "bin", "launch.cjs"), "--preflight"], env);
	assert.equal(preflight.code, 90, preflight.stderr);
	assert.equal(preflight.stdout.length, 0, "no report: the preflight could not run");
	assert.deepEqual(stderrLines(preflight), [expected("package-path-denied", "server", denied, { transmitted: false, requests: 0, toolCalls: 0 })]);
	assert.match(preflight.lines[0], /exit=90 transmitted=false requests=0 toolCalls=0 .*<pkg>\/bin\/launch\.cjs \(or both flags in NODE_OPTIONS for that process only\), or allow reading those folders\."$/);

	// Required (tests, bin/cli.cjs requiring launch.cjs) the error still reaches the caller.
	assert.throws(() => require(path.join(root, "bin", "cli.cjs")), (e: unknown) => (e as NodeJS.ErrnoException).code === "EPERM" && (e as NodeJS.ErrnoException).path === above);
	assert.throws(() => require(path.join(root, "bin", "launch.cjs")), (e: unknown) => (e as NodeJS.ErrnoException).code === "EPERM");

	// Past a link above the package Node names the refused folder under the link's target. The launchers then look
	// the package folder up the same way: only a lookup refused at that same folder makes it the package's path.
	const target = path.join(path.dirname(above), "link-target");
	const pastLink = `EPERM: operation not permitted, lstat '${target}'`;
	failWith(pastLink, "lstat", target);
	for (const [refusedAt, cls] of [
		[target, "package-path-denied"],
		[`${target}-other`, "package-unreadable"],
		[null, "package-unreadable"],
	] as const) {
		const lookupEnv = refusedAt ? runEnv({ temp, port: 1, nodeOptions: preloads(REFUSE_ROOT_LOOKUP), extra: { REFUSE_LOOKUP_ROOT: root, REFUSE_LOOKUP_AT: refusedAt } }) : env;
		const viaCli = await runNode([path.join(root, "bin", "cli.cjs"), "editors"], lookupEnv);
		assert.equal(viaCli.code, diag.STARTUP_CLASSES[cls].exit, `cli.cjs, lookup refused at ${refusedAt}: ${viaCli.stderr}`);
		assert.deepEqual(stderrLines(viaCli), [expected(cls, "cli", pastLink, { transmitted: false })]);
		const viaServer = await runNode([path.join(root, "bin", "launch.cjs"), "--preflight"], lookupEnv);
		assert.equal(viaServer.code, diag.STARTUP_CLASSES[cls].exit, `launch.cjs, lookup refused at ${refusedAt}: ${viaServer.stderr}`);
		assert.deepEqual(stderrLines(viaServer), [expected(cls, "server", pastLink, { transmitted: false, requests: 0, toolCalls: 0 })]);
	}

	// A file inside the package: the package is unreadable.
	const inside = `EPERM: operation not permitted, open '${sibling}'`;
	failWith(inside, "open", sibling);
	const cliUnreadable = await runNode([path.join(root, "bin", "cli.cjs"), "editors"], env);
	assert.equal(cliUnreadable.code, 83, cliUnreadable.stderr);
	assert.deepEqual(stderrLines(cliUnreadable), [expected("package-unreadable", "cli", inside, { transmitted: false })]);
	const serverUnreadable = await runNode([path.join(root, "bin", "launch.cjs")], env);
	assert.equal(serverUnreadable.code, 83, serverUnreadable.stderr);
	assert.deepEqual(stderrLines(serverUnreadable), [expected("package-unreadable", "server", inside, { transmitted: false, requests: 0, toolCalls: 0 })]);

	// startup-diagnostics.cjs loads but launch.cjs does not: the CLI stops at the classified line and never starts tsx
	// (the fake tsx in "retryable" mode would print its started line and a result, and exit 3).
	fs.copyFileSync(path.join(packageRoot, "bin", "startup-diagnostics.cjs"), sibling);
	const launcherFile = path.join(root, "bin", "launch.cjs");
	const launcherDenied = `EPERM: operation not permitted, open '${launcherFile}'`;
	fs.writeFileSync(launcherFile, `throw Object.assign(new Error(${JSON.stringify(launcherDenied)}), { code: "EPERM", errno: -4048, syscall: "open", path: ${JSON.stringify(launcherFile)} });\n`);
	const noLauncher = await runNode([path.join(root, "bin", "cli.cjs"), "editors"], { ...env, FAKE_MODE: "retryable" });
	assert.equal(noLauncher.code, 83, noLauncher.stderr);
	assert.equal(noLauncher.stdout.length, 0, String(noLauncher.stdout));
	assert.deepEqual(stderrLines(noLauncher), [expected("package-unreadable", "cli", launcherDenied, { transmitted: false })]);
});

test("Windows: a folder above the package that this process may not read stops Node itself; with both flags the CLI runs, with one the launchers name the command; the same past a junction above that folder", { skip: offWindows, timeout: 360_000 }, async (t) => {
	const system32 = path.join(process.env.SystemRoot ?? "C:\\Windows", "System32");
	const icacls = (...args: string[]) => child_process.spawnSync(path.join(system32, "icacls.exe"), args, { encoding: "latin1", windowsHide: true });
	const whoami = child_process.spawnSync(path.join(system32, "whoami.exe"), ["/user", "/fo", "csv", "/nh"], { encoding: "utf8", windowsHide: true });
	const sid = /"(S-1-[0-9-]+)"/.exec(whoami.stdout ?? "")?.[1];
	if (!sid) {
		t.skip("whoami.exe named no SID for this account");
		return;
	}
	const env = runEnv({ temp: freshTemp("denied-path-temp"), port: await closedPort() });
	// A/B/pkg, pkg a junction to this package; B's attributes are denied, and A's listing, which would grant them implicitly.
	const root = fs.mkdtempSync(path.join(os.tmpdir(), "denied-path-"));
	const a = path.join(root, "A");
	const b = path.join(a, "B");
	const link = path.join(b, "pkg");
	// The same folders through a junction to root, beside it: past that junction Node names B under root.
	const outer = `${root}-link`;
	fs.mkdirSync(b, { recursive: true });
	let deniedA = false;
	let deniedB = false;
	const removeJunction = (at: string): void => {
		try {
			fs.rmdirSync(at);
		} catch {
			try {
				fs.unlinkSync(at);
			} catch {
				// gone, or never made
			}
		}
	};
	const junctionLeft = (at: string): boolean => {
		try {
			fs.lstatSync(at);
			return true;
		} catch (e) {
			return (e as NodeJS.ErrnoException).code !== "ENOENT";
		}
	};
	try {
		deniedB = icacls(b, "/deny", `*${sid}:(RA)`).status === 0;
		deniedA = icacls(a, "/deny", `*${sid}:(RD)`).status === 0;
		// The junctions are made after the ACL changes and removed before they are undone, so no ACL change can reach the checkout through them.
		fs.symlinkSync(packageRoot, link, "junction");
		fs.symlinkSync(root, outer, "junction");
		let effective = deniedA && deniedB;
		try {
			fs.lstatSync(b);
			effective = false;
		} catch {
			// denied, as intended
		}
		if (!effective) {
			t.skip("the deny takes no effect for this account (an elevated runner with backup privilege?)");
			return;
		}
		const healthy = await viaLauncher(["editors"], env);

		for (const [way, base] of [
			["as written", link],
			["past a junction above B", path.join(outer, "A", "B", "pkg")],
		] as const) {
			const pkg = (...rel: string[]): string => path.join(base, ...rel);

			// (a) Node's own error, before any launcher code runs: no classified line, no preflight report.
			const raw = await runNode([pkg("bin", "cli.cjs"), "editors"], env);
			assert.equal(raw.code, 1, `${way}: ${raw.stderr}`);
			assert.match(raw.stderr, /EPERM: operation not permitted, lstat/);
			assert.match(raw.stderr, /\bresolveMainPath\b/);
			assert.ok(!raw.stderr.includes("[unity-mcp"), `${way}: ${raw.stderr}`);
			const rawPreflight = await runNode([pkg("bin", "launch.cjs"), "--preflight"], env);
			assert.equal(rawPreflight.code, 1, `${way}: ${rawPreflight.stderr}`);
			assert.equal(rawPreflight.stdout.length, 0);

			// (b) Both flags: the CLI gives what it gives from a readable path.
			const flagged = await runNode([...PRESERVE_FLAGS, pkg("bin", "cli.cjs"), "editors"], env);
			assert.equal(flagged.code, healthy.code, `${way}: ${flagged.stderr}`);
			assert.ok(flagged.stdout.equals(healthy.stdout), `${way}: ${flagged.stdout.toString()} vs ${healthy.stdout.toString()}`);
			assert.deepEqual(flagged.lines, []);

			// (c) --preserve-symlinks-main alone: one classified line that names the full command.
			for (const [launcher, args, traffic, named] of [
				["cli.cjs", ["editors"], "transmitted=false", "<pkg>/bin/cli.cjs <args>"],
				["launch.cjs", ["--preflight"], "transmitted=false requests=0 toolCalls=0", "<pkg>/bin/launch.cjs"],
			] as const) {
				const r = await runNode(["--preserve-symlinks-main", pkg("bin", launcher), ...args], env);
				assert.equal(r.code, 90, `${way}, ${launcher}: ${r.stderr}`);
				assert.equal(r.lines.length, 1, r.stderr);
				assert.deepEqual(r.stderr.split(/\r?\n/).filter((l) => l !== ""), r.lines, "the line is all");
				assert.ok(r.lines[0].includes(`class=package-path-denied code=EPERM exit=90 ${traffic} detail="Error: EPERM: operation not permitted, lstat `), r.lines[0]);
				assert.ok(r.lines[0].includes(`--preserve-symlinks --preserve-symlinks-main ${named} (or both flags in NODE_OPTIONS for that process only)`), r.lines[0]);
			}

			// (d) The preflight with both flags passes, and warns that a start without them stops.
			const preflight = await runNode([...PRESERVE_FLAGS, pkg("bin", "launch.cjs"), "--preflight"], env);
			assert.equal(preflight.code, 0, `${way}: ${preflight.stderr}`);
			assert.match(preflight.stderr, /preflight: ok; warnings: package-path\b/);
			const check = (JSON.parse(preflight.stdout.toString()) as PreflightReport).checks.find((c) => c.name === "package-path");
			assert.deepEqual([check?.ok, check?.required, check?.class, check?.code], [false, false, "package-path-denied", "EPERM"], way);

			// (e) Both flags in NODE_OPTIONS instead, as a wrapper that builds its own node command line sets them for
			// the process it starts: the CLI runs, and both preflights pass with the same warning.
			const viaOptions = { ...env, NODE_OPTIONS: PRESERVE_FLAGS.join(" ") };
			const optioned = await runNode([pkg("bin", "cli.cjs"), "editors"], viaOptions);
			assert.equal(optioned.code, healthy.code, `${way}, NODE_OPTIONS: ${optioned.stderr}`);
			assert.ok(optioned.stdout.equals(healthy.stdout), `${way}, NODE_OPTIONS: ${optioned.stdout.toString()}`);
			assert.deepEqual(optioned.lines, []);
			for (const launcher of ["launch.cjs", "cli.cjs"]) {
				const optionedPreflight = await runNode([pkg("bin", launcher), "--preflight"], viaOptions);
				assert.equal(optionedPreflight.code, 0, `${way}, ${launcher} --preflight with NODE_OPTIONS: ${optionedPreflight.stderr}`);
				assert.match(optionedPreflight.stderr, /preflight: ok; warnings: package-path\b/);
				const warned = (JSON.parse(optionedPreflight.stdout.toString()) as PreflightReport).checks.find((c) => c.name === "package-path");
				assert.deepEqual([warned?.ok, warned?.required, warned?.class, warned?.code], [false, false, "package-path-denied", "EPERM"], `${way}, ${launcher}`);
			}
		}
	} finally {
		// The junctions first; then each folder's own ACL (never /T, which would follow the junction into the checkout).
		removeJunction(outer);
		removeJunction(link);
		if (deniedA) icacls(a, "/reset");
		if (deniedB) icacls(b, "/reset");
		removeJunction(outer);
		removeJunction(link);
		// Never a recursive delete that follows links (fs.rmSync's does when it cannot remove a junction): it would reach into the checkout.
		for (const at of [outer, link]) if (junctionLeft(at)) throw new Error(`the junction ${at} is still there: remove it with rmdir`);
		removeTreeNoFollow(root);
	}
});

test("cli.cjs's line dropper: only the first started line goes, wherever the chunks split it", () => {
	const line = cliLauncher.CLI_STARTED_LINE;
	const text = `before\n${line}after ${line}end`;
	for (let cut = 0; cut <= text.length; cut++) {
		for (let cut2 = cut; cut2 <= text.length; cut2 += 7) {
			const written: Buffer[] = [];
			const dropper = new cliLauncher.LineDropper(line, (b) => written.push(Buffer.from(b)));
			for (const part of [text.slice(0, cut), text.slice(cut, cut2), text.slice(cut2)]) if (part) dropper.push(Buffer.from(part));
			dropper.end();
			assert.equal(Buffer.concat(written).toString(), `before\nafter ${line}end`, `${cut}/${cut2}`);
			assert.equal(dropper.seen, true);
		}
	}
	const never: Buffer[] = [];
	const dropper = new cliLauncher.LineDropper(line, (b) => never.push(Buffer.from(b)));
	dropper.push(Buffer.from("[unity-mcp cli] sta"));
	dropper.end();
	assert.equal(Buffer.concat(never).toString(), "[unity-mcp cli] sta", "a partial line is relayed at the end");
});

test("cli.ts and server.ts: the started line and env names match the launchers, and both put NODE_OPTIONS back before anything runs", () => {
	const cli = fs.readFileSync(path.join(packageRoot, "src", "cli.ts"), "utf8");
	const server = fs.readFileSync(path.join(packageRoot, "src", "server.ts"), "utf8");
	assert.ok(cli.includes(`const CLI_STARTED_LINE = ${JSON.stringify(cliLauncher.CLI_STARTED_LINE)};`));
	assert.ok(cli.includes(`const CLI_LAUNCHER_ENV = "${cliLauncher.CLI_LAUNCHER_ENV}";`));
	assert.match(cli, /delete process\.env\[CLI_LAUNCHER_ENV\];/);
	for (const source of [cli, server]) {
		assert.ok(source.includes(`const HOST_NODE_OPTIONS_ENV = "${fallback.HOST_NODE_OPTIONS_ENV}";`));
		assert.match(source, /if \(typeof original === "string"\) process\.env\.NODE_OPTIONS = original;\r?\n\telse delete process\.env\.NODE_OPTIONS;\r?\n\tdelete process\.env\[HOST_NODE_OPTIONS_ENV\];/);
	}
	// In cli.ts before main() runs; in server.ts before main() too.
	assert.ok(cli.indexOf("delete process.env[HOST_NODE_OPTIONS_ENV]") < cli.indexOf("async function main()"));
	assert.ok(server.indexOf("delete process.env[HOST_NODE_OPTIONS_ENV]") < server.indexOf("async function main()"));
});
