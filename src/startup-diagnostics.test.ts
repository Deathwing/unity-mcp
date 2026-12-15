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
import ts from "typescript";

// A sandboxed client started tsx + src/server.ts and
// got only "exit 1" before initialize. bin/startup-diagnostics.cjs names what
// the start needs, checks it (--preflight) and classifies a failed start into
// one bounded, redacted line with a per-class exit code.

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const require = createRequire(import.meta.url);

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
	detail: string;
	hint?: string;
}
interface PreflightReport {
	ok: boolean;
	exit: number;
	node: string;
	platform: string;
	package: string;
	tempDir: string;
	checks: Check[];
	durationMs: number;
}
type SpawnSyncLike = (cmd: string, args: string[], options: object) => { error?: NodeJS.ErrnoException; status: number | null; stdout?: string; signal?: string | null };
interface PreflightOptions {
	packageRoot?: string;
	tmpDir?: string;
	homeDir?: string;
	nodeVersion?: string;
	env?: Record<string, string | undefined>;
	platform?: string;
	arch?: string;
	timeoutMs?: number;
	spawnSync?: SpawnSyncLike;
	listenPipe?: (pipePath: string, timeoutMs: number, done: (err: NodeJS.ErrnoException | null) => void) => void;
	loopback?: (timeoutMs: number, done: (err: NodeJS.ErrnoException | null) => void) => void;
	realpathSync?: (p: string) => string;
	execArgv?: string[];
	entry?: string;
}
interface Watch {
	ready: boolean;
	requests: number;
	toolCalls: number;
	tail: string;
	readonly transmitted: boolean;
	noteStdin(chunk: Buffer | string): void;
	noteStdout(chunk: Buffer | string): void;
	noteStderr(chunk: Buffer | string): void;
}
interface Diagnostics {
	STARTUP_CLASSES: Record<string, { exit: number; hint: string }>;
	STARTUP_FAILURE_PREFIX: string;
	READY_MARKER: string;
	LAUNCHER_ENV: string;
	StartupWatch: new (options?: { readyOnStderr?: boolean }) => Watch;
	classForExit(code: number): string | null;
	classifyStartupFailure(input: {
		stderr?: string;
		error?: unknown;
		exitCode?: number;
		nodeVersion?: string;
		packageRoot?: string;
		tmpDir?: string;
		homeDir?: string;
		env?: Record<string, string | undefined>;
		platform?: string;
		entry?: string;
		realpathSync?: (p: string) => string;
	}): Verdict;
	preservedSymlinkFlags(execArgv: string[]): string[];
	formatStartupFailureLine(verdict: Verdict, traffic: { transmitted: boolean; requests?: number; toolCalls?: number }): string;
	redact(text: string, options?: { packageRoot?: string; tmpDir?: string; homeDir?: string; env?: Record<string, string | undefined>; platform?: string }, maxLength?: number): string;
	runPreflight(options?: PreflightOptions): Promise<PreflightReport>;
	esbuildBinaryPath(options?: { packageRoot?: string; env?: Record<string, string | undefined>; platform?: string; arch?: string }): string;
}
const diag = require(path.join(packageRoot, "bin", "startup-diagnostics.cjs")) as Diagnostics;

// ─── Classifier: real stderr shapes (paths swapped for fakes) ──────────────

const WIN = { platform: "win32", packageRoot: "C:\\fake\\unity-mcp", tmpDir: "C:\\Users\\u\\AppData\\Local\\Temp", homeDir: "C:\\Users\\u", env: {} };
const classify = (stderr: string, extra: Partial<Parameters<Diagnostics["classifyStartupFailure"]>[0]> = {}) =>
	diag.classifyStartupFailure({ ...WIN, nodeVersion: "v22.14.0", stderr, ...extra });

const STDERR = {
	// tsx's CLI creating %TEMP%/tsx-<user> for its IPC pipe (reproduced with TEMP under C:\Windows\System32).
	tempEperm: [
		"node:internal/fs/promises:857",
		"  return await PromisePrototypeThen(",
		"         ^",
		"",
		"Error: EPERM: operation not permitted, mkdir 'C:\\Users\\u\\AppData\\Local\\Temp\\tsx-u'",
		"    at async Object.mkdir (node:internal/fs/promises:857:10)",
		"    at async createIpcServer (file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:53:31431)",
		"    at async file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:55:459 {",
		"  errno: -4048,",
		"  code: 'EPERM',",
		"  syscall: 'mkdir',",
		"  path: 'C:\\\\Users\\\\u\\\\AppData\\\\Local\\\\Temp\\\\tsx-u'",
		"}",
		"",
		"Node.js v22.14.0",
	].join("\n"),
	// TEMP on a drive that does not exist.
	tempNoDrive: "Error: ENOENT: no such file or directory, mkdir '\\\\?'\n    at async Object.mkdir (node:internal/fs/promises:857:10)\n    at async createIpcServer (file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:53:31431)",
	// tsx's loader opening its transform cache.
	cacheEacces: "Error: EACCES: permission denied, mkdir 'C:\\Users\\u\\AppData\\Local\\Temp\\tsx-u'\n    at Object.mkdirSync (node:fs:1372:26)\n    at new vr (file:///C:/fake/unity-mcp/node_modules/tsx/dist/index-XurvG3JN.mjs:14:7)",
	pipeEacces: "Error: listen EACCES: permission denied \\\\?\\pipe\\C:\\Users\\u\\AppData\\Local\\Temp\\tsx-u\\4242.pipe\n    at Server.setupListenHandle [as _listen2] (node:net:1915:21)\n    at createIpcServer (file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:53:31431)",
	// esbuild.exe that cannot be executed (reproduced with ESBUILD_BINARY_PATH at a text file).
	esbuildEftype: "Error [TransformError]: spawn EFTYPE\n    at ChildProcess.spawn (node:internal/child_process:420:11)\n    at ensureServiceIsRunning (C:\\fake\\unity-mcp\\node_modules\\esbuild\\lib\\main.js:2268:29) {\n  errno: -4028,\n  code: 'EFTYPE',\n  syscall: 'spawn'\n}",
	esbuildEperm: "Error [TransformError]: spawn EPERM\n    at ChildProcess.spawn (node:internal/child_process:420:11)\n    at ensureServiceIsRunning (C:\\fake\\unity-mcp\\node_modules\\esbuild\\lib\\main.js:2268:29)",
	esbuildEacces: "Error [TransformError]: The service was stopped: spawn C:\\fake\\unity-mcp\\node_modules\\@esbuild\\win32-x64\\esbuild.exe EACCES\n    at C:\\fake\\unity-mcp\\node_modules\\esbuild\\lib\\main.js:999:38",
	esbuildEnoent: "Error [TransformError]: The service was stopped: spawn C:\\fake\\unity-mcp\\node_modules\\@esbuild\\win32-x64\\esbuild.exe ENOENT\n    at C:\\fake\\unity-mcp\\node_modules\\esbuild\\lib\\main.js:999:38",
	// esbuild.exe renamed away (esbuild's own, misleading, wording).
	esbuildGone: "Error [TransformError]: \nYou installed esbuild for another platform than the one you're currently using.\nThis won't work because esbuild is written with native code and needs to\n    at generateBinPath (C:\\fake\\unity-mcp\\node_modules\\esbuild\\lib\\main.js:2029:17)",
	sdkMissing: "Error [ERR_MODULE_NOT_FOUND]: Cannot find package '@modelcontextprotocol/sdk' imported from C:\\fake\\unity-mcp\\src\\server.ts\n    at Object.getPackageJSONURL (node:internal/modules/package_json_reader:268:9) {\n  code: 'ERR_MODULE_NOT_FOUND'\n}",
	tsxMissing: "Error: Cannot find module 'C:\\fake\\unity-mcp\\node_modules\\tsx\\dist\\cli.mjs'\n    at Function._resolveFilename (node:internal/modules/cjs/loader:1225:15) {\n  code: 'MODULE_NOT_FOUND',\n  requireStack: []\n}",
	ownSrcMissing: "Error [ERR_MODULE_NOT_FOUND]: Cannot find module 'C:\\fake\\unity-mcp\\src\\server-core.ts' imported from C:\\fake\\unity-mcp\\src\\server.ts",
	srcUnreadable: "Error: EPERM: operation not permitted, open 'C:\\fake\\unity-mcp\\src\\server-core.ts'\n    at async open (node:internal/fs/promises:639:25)",
	nodeSpawnEperm: "Error: spawn EPERM\n    at ChildProcess.spawn (node:internal/child_process:420:11)\n    at file:///C:/fake/unity-mcp/node_modules/tsx/dist/cli.mjs:53:2000",
	crash: "TypeError: Cannot read properties of undefined (reading 'x')\n    at main (C:\\fake\\unity-mcp\\src\\server.ts:10:5)",
};

test("each reproduced startup failure gets its class, code and exit", () => {
	const expect: Array<[keyof typeof STDERR, string, string, number]> = [
		["tempEperm", "temp-not-writable", "EPERM", 86],
		["tempNoDrive", "temp-not-writable", "ENOENT", 86],
		["cacheEacces", "temp-not-writable", "EACCES", 86],
		["pipeEacces", "ipc-pipe-denied", "EACCES", 87],
		["esbuildEftype", "esbuild-spawn-denied", "EFTYPE", 85],
		["esbuildEperm", "esbuild-spawn-denied", "EPERM", 85],
		["esbuildEacces", "esbuild-spawn-denied", "EACCES", 85],
		["esbuildEnoent", "esbuild-missing", "ENOENT", 84],
		["esbuildGone", "esbuild-missing", "-", 84],
		["sdkMissing", "dependencies-missing", "ERR_MODULE_NOT_FOUND", 82],
		["tsxMissing", "dependencies-missing", "MODULE_NOT_FOUND", 82],
		["ownSrcMissing", "package-unreadable", "ERR_MODULE_NOT_FOUND", 83],
		["srcUnreadable", "package-unreadable", "EPERM", 83],
		["nodeSpawnEperm", "node-spawn-denied", "EPERM", 88],
		["crash", "server-crash", "-", 80],
	];
	for (const [key, cls, code, exit] of expect) {
		const v = classify(STDERR[key]);
		assert.deepEqual([v.class, v.code, v.exit], [cls, code, exit], key);
		assert.ok(v.hint.length > 0 && v.detail.length > 0, key);
	}
});

test("a package that lives under %TEMP% (a scratch or install-style copy): its own files are the package, not tsx's temp folder", () => {
	const inTemp = { ...WIN, packageRoot: "C:\\Users\\u\\AppData\\Local\\Temp\\pkg\\unity-mcp" };
	const unreadable = classify("Error: EPERM: operation not permitted, open 'C:\\Users\\u\\AppData\\Local\\Temp\\pkg\\unity-mcp\\src\\server-core.ts'\n    at async open (node:internal/fs/promises:639:25)", inTemp);
	assert.deepEqual([unreadable.class, unreadable.code, unreadable.exit], ["package-unreadable", "EPERM", 83]);
	assert.match(unreadable.hint, /read access to <pkg>/);
	// tsx's own folder next to it is still the temp folder.
	assert.equal(classify(STDERR.tempEperm, inTemp).class, "temp-not-writable");
});

/**
 * Node 22 looking up the real path of the file it runs: it reads every folder
 * from the drive root (reproduced with a folder whose attributes were denied).
 */
const realPathDenied = (code: string, message: string, folder: string): string =>
	[
		"node:fs:2787",
		"      const stats = binding.lstat(base, true, undefined, true /* throwIfNoEntry */);",
		"                            ^",
		"",
		`Error: ${code}: ${message}, lstat '${folder}'`,
		"    at Object.realpathSync (node:fs:2787:29)",
		"    at toRealPath (node:internal/modules/helpers:61:13)",
		"    at Function._findPath (node:internal/modules/cjs/loader:757:22)",
		"    at resolveMainPath (node:internal/modules/run_main:39:23)",
		"    at Function.executeUserEntryPoint [as runMain] (node:internal/modules/run_main:162:20)",
		"    at node:internal/main/run_main_module:36:49 {",
		"  errno: -4048,",
		`  code: '${code}',`,
		"  syscall: 'lstat',",
		`  path: '${folder.replace(/\\/g, "\\\\")}'`,
		"}",
		"",
		"Node.js v22.14.0",
	].join("\n");

test("a folder on the path to the package that Node may not lstat is package-path-denied (90), not server-crash or temp-not-writable", () => {
	const underProfile = { ...WIN, packageRoot: "C:\\Users\\u\\tools\\unity-mcp" };
	const v = classify(realPathDenied("EPERM", "operation not permitted", "C:\\Users\\u"), underProfile);
	assert.deepEqual([v.class, v.code, v.exit], ["package-path-denied", "EPERM", 90]);
	assert.equal(v.detail, "Error: EPERM: operation not permitted, lstat '~'");
	assert.ok(v.hint.includes("--preserve-symlinks --preserve-symlinks-main <pkg>/bin/launch.cjs"), v.hint);
	const cli = classify(realPathDenied("EPERM", "operation not permitted", "C:\\Users\\u"), { ...underProfile, entry: "cli" });
	assert.ok(cli.hint.includes("--preserve-symlinks --preserve-symlinks-main <pkg>/bin/cli.cjs <args>"), cli.hint);
	assert.ok(!/server/i.test(cli.hint), cli.hint);
	// A wrapper that builds its own node command line puts both flags in NODE_OPTIONS, scoped to that child.
	for (const hint of [v.hint, cli.hint]) {
		assert.ok(!hint.endsWith("…") && hint.length <= 260, hint);
		assert.ok(hint.includes(" (or both flags in NODE_OPTIONS for that process only), or allow reading those folders."), hint);
		assert.ok(!hint.includes("passed on to tsx"), hint);
	}
	const eacces = classify(realPathDenied("EACCES", "permission denied", "C:\\Users\\u"), underProfile);
	assert.deepEqual([eacces.class, eacces.code, eacces.exit], ["package-path-denied", "EACCES", 90]);
	// The package folder itself, and the case of the path as Windows reports it.
	assert.equal(classify(realPathDenied("EPERM", "operation not permitted", "c:\\users\\U\\Tools\\unity-mcp"), underProfile).class, "package-path-denied");
	// A package under %TEMP%: the denied folder between %TEMP% and the package is the package's path, not tsx's folder.
	const inTemp = { ...WIN, packageRoot: "C:\\Users\\u\\AppData\\Local\\Temp\\scratch\\unity-mcp" };
	const temp = classify(realPathDenied("EPERM", "operation not permitted", "C:\\Users\\u\\AppData\\Local\\Temp\\scratch"), inTemp);
	assert.deepEqual([temp.class, temp.exit], ["package-path-denied", 90]);
	// Inside the package it stays package-unreadable; tsx's own folder stays temp-not-writable.
	const inside = classify(realPathDenied("EPERM", "operation not permitted", "C:\\Users\\u\\tools\\unity-mcp\\node_modules"), underProfile);
	assert.deepEqual([inside.class, inside.exit], ["package-unreadable", 83]);
	const tsxFolder = classify(STDERR.tempEperm, underProfile);
	assert.deepEqual([tsxFolder.class, tsxFolder.exit], ["temp-not-writable", 86]);
	// A folder beside the package is not on its path.
	assert.notEqual(classify(realPathDenied("EPERM", "operation not permitted", "C:\\Users\\u\\tools\\unity-mcp-old"), underProfile).class, "package-path-denied");
	// POSIX paths.
	const posix = diag.classifyStartupFailure({ platform: "linux", packageRoot: "/home/u/tools/unity-mcp", tmpDir: "/tmp", homeDir: "/home/u", env: {}, nodeVersion: "v22.14.0", stderr: "Error: EACCES: permission denied, lstat '/home/u'" });
	assert.deepEqual([posix.class, posix.code, posix.exit], ["package-path-denied", "EACCES", 90]);
});

test("past a link above the denied folder, Node names that folder under the link's target: package-path-denied when looking the package up is refused there too", () => {
	// C:\Users\u\Links\tools is a junction to D:\shared\tools, and D:\shared may not be read.
	const linked = { packageRoot: "C:\\Users\\u\\Links\\tools\\unity-mcp" };
	const refusedAt = (folder: string, code = "EPERM") => (): string => {
		throw Object.assign(new Error(`${code}: operation not permitted, lstat '${folder}'`), { code, syscall: "lstat", path: folder });
	};
	const looked: string[] = [];
	const lookup = (p: string): string => {
		looked.push(p);
		return refusedAt("D:\\shared")();
	};
	const v = classify(realPathDenied("EPERM", "operation not permitted", "D:\\shared"), { ...linked, realpathSync: lookup });
	assert.deepEqual([v.class, v.code, v.exit], ["package-path-denied", "EPERM", 90]);
	assert.deepEqual(looked, [linked.packageRoot], "the package folder itself is looked up");
	assert.ok(v.hint.includes("--preserve-symlinks --preserve-symlinks-main <pkg>/bin/launch.cjs"), v.hint);
	assert.equal(classify(realPathDenied("EPERM", "operation not permitted", "d:\\SHARED"), { ...linked, realpathSync: refusedAt("D:\\shared") }).class, "package-path-denied", "the case as Windows reports it");
	assert.equal(classify(realPathDenied("EACCES", "permission denied", "D:\\shared"), { ...linked, realpathSync: refusedAt("D:\\shared", "EACCES") }).class, "package-path-denied");

	// The lookup works, is refused at another folder, or fails for another reason: not on the package's way.
	const missing = (): string => {
		throw Object.assign(new Error("ENOENT: no such file or directory, lstat 'D:\\shared'"), { code: "ENOENT", syscall: "lstat", path: "D:\\shared" });
	};
	for (const realpathSync of [(p: string) => p, refusedAt("D:\\other"), refusedAt("D:\\shared\\tools\\unity-mcp-old"), missing]) {
		assert.notEqual(classify(realPathDenied("EPERM", "operation not permitted", "D:\\shared"), { ...linked, realpathSync }).class, "package-path-denied", String(realpathSync));
	}
	// A folder inside the package stays package-unreadable, and is never looked up as a way there (a lookup
	// refused at that same folder would make it package-path-denied). A folder above it as written needs no lookup.
	const inside = "C:\\Users\\u\\Links\\tools\\unity-mcp\\node_modules";
	const lookups: string[] = [];
	const refusingAt = (folder: string) => (p: string): string => {
		lookups.push(p);
		return refusedAt(folder)();
	};
	assert.equal(classify(realPathDenied("EPERM", "operation not permitted", inside), { ...linked, realpathSync: refusingAt(inside) }).class, "package-unreadable");
	assert.equal(classify(realPathDenied("EPERM", "operation not permitted", "C:\\Users\\u\\Links"), { ...linked, realpathSync: refusingAt("C:\\Users\\u\\Links") }).class, "package-path-denied");
	assert.deepEqual(lookups, []);

	// POSIX: /home/u/tools links to /srv/tools, and /srv may not be read.
	const posix = diag.classifyStartupFailure({ platform: "linux", packageRoot: "/home/u/tools/unity-mcp", tmpDir: "/tmp", homeDir: "/home/u", env: {}, nodeVersion: "v22.14.0", stderr: "Error: EACCES: permission denied, lstat '/srv'", realpathSync: refusedAt("/srv", "EACCES") });
	assert.deepEqual([posix.class, posix.code, posix.exit], ["package-path-denied", "EACCES", 90]);
	assert.notEqual(diag.classifyStartupFailure({ platform: "linux", packageRoot: "/home/u/tools/unity-mcp", tmpDir: "/tmp", homeDir: "/home/u", env: {}, nodeVersion: "v22.14.0", stderr: "Error: EACCES: permission denied, lstat '/SRV'", realpathSync: refusedAt("/srv", "EACCES") }).class, "package-path-denied", "POSIX paths keep their case");
});

test("past a link above the package, Node names its files under the link's target: they are still the package's own, not tsx's temp folder", () => {
	// %TEMP%\outer is a junction to %TEMP%\root; the package is at %TEMP%\outer\A\B\pkg.
	const temp = "C:\\Users\\u\\AppData\\Local\\Temp";
	const real = `${temp}\\root\\A\\B\\pkg`;
	const linked = { packageRoot: `${temp}\\outer\\A\\B\\pkg`, realpathSync: (p: string): string => (p === `${temp}\\outer\\A\\B\\pkg` ? real : p) };
	const ownFolder = classify(realPathDenied("EPERM", "operation not permitted", `${real}\\node_modules`), linked);
	assert.deepEqual([ownFolder.class, ownFolder.exit], ["package-unreadable", 83]);
	const ownFile = classify(`Error: EACCES: permission denied, open '${real}\\src\\server.ts'`, linked);
	assert.deepEqual([ownFile.class, ownFile.exit], ["package-unreadable", 83]);
	const ownModule = classify(`Error: Cannot find module '${real}\\src\\server-core.ts'\n  code: 'MODULE_NOT_FOUND'`, linked);
	assert.deepEqual([ownModule.class, ownModule.code], ["package-unreadable", "MODULE_NOT_FOUND"]);
	const dependency = classify(`Error: Cannot find module '${real}\\node_modules\\zod\\index.js'\n  code: 'MODULE_NOT_FOUND'`, linked);
	assert.equal(dependency.class, "dependencies-missing");
	// tsx's own folder is still tsx's, and without a lookup the real path is not known.
	const tsxFolder = classify(`Error: EPERM: operation not permitted, mkdir '${temp}\\tsx-u'`, linked);
	assert.deepEqual([tsxFolder.class, tsxFolder.exit], ["temp-not-writable", 86]);
	const unknown = classify(realPathDenied("EPERM", "operation not permitted", `${real}\\node_modules`), { packageRoot: linked.packageRoot, realpathSync: (): string => {
		throw Object.assign(new Error("ENOENT"), { code: "ENOENT" });
	} });
	assert.equal(unknown.class, "temp-not-writable");
});

test("a path with a quote in it (C:\\Users\\O'Brien) is read whole from Node's error, which does not escape it", () => {
	const user = "C:\\Users\\O'Brien";
	const obrien = { packageRoot: `${user}\\tools\\unity-mcp`, homeDir: user, tmpDir: `${user}\\AppData\\Local\\Temp` };
	const above = classify(realPathDenied("EPERM", "operation not permitted", user), obrien);
	assert.deepEqual([above.class, above.exit], ["package-path-denied", 90]);
	const own = classify(`Error: EACCES: permission denied, open '${user}\\tools\\unity-mcp\\src\\server.ts'`, obrien);
	assert.deepEqual([own.class, own.exit], ["package-unreadable", 83]);
	const tsxFolder = classify(`Error: EPERM: operation not permitted, mkdir '${user}\\AppData\\Local\\Temp\\tsx-O'Brien'`, obrien);
	assert.deepEqual([tsxFolder.class, tsxFolder.exit], ["temp-not-writable", 86]);
	assert.equal(tsxFolder.detail, "Error: EPERM: operation not permitted, mkdir '%TEMP%\\tsx-<user>'", "the user's name is hidden whole");
	const ownModule = classify(`Error [ERR_MODULE_NOT_FOUND]: Cannot find module '${user}\\tools\\unity-mcp\\src\\server-core.ts' imported from ${user}\\tools\\unity-mcp\\src\\server.ts`, obrien);
	assert.deepEqual([ownModule.class, ownModule.code], ["package-unreadable", "ERR_MODULE_NOT_FOUND"]);
	// The closing quote: the end of the line, a space, or ] " , ; ) } after it.
	for (const tail of ["", "\r", "] {", "\" hint=\"x\"", ", errno", "; then", ") at", "} x", " at x"]) {
		const v = classify(`Error: EPERM: operation not permitted, lstat '${user}'${tail}`, obrien);
		assert.equal(v.class, "package-path-denied", JSON.stringify(tail));
	}
	assert.equal(classify(`Error: EPERM: operation not permitted, lstat '${user}\\tools'`, obrien).class, "package-path-denied");
	assert.equal(classify(`Error: EPERM: operation not permitted, lstat '${user}\\Bob's files'`, obrien).class, "server-crash", "a folder beside the package");
});

test("tsx's temp folder is named after the Windows account, which may hold a space, a ) or a `: the account's own name is hidden whole", () => {
	for (const name of ["John Smith", "a)b", "a`b", "Jo (admin) Smith"]) {
		const tmpDir = "D:\\Temp";
		const opts = { tmpDir, env: { USERNAME: name } };
		const mkdir = classify(`Error: EPERM: operation not permitted, mkdir '${tmpDir}\\tsx-${name}'`, opts);
		assert.deepEqual([mkdir.class, mkdir.detail], ["temp-not-writable", "Error: EPERM: operation not permitted, mkdir '%TEMP%\\tsx-<user>'"], name);
		const pipe = classify(`Error: listen EACCES: permission denied \\\\?\\pipe\\${tmpDir}\\tsx-${name}\\1234.pipe`, opts);
		assert.equal(pipe.detail, "Error: listen EACCES: permission denied \\\\?\\pipe\\%TEMP%\\tsx-<user>\\1234.pipe", name);
		const cased = classify(`Error: EPERM: operation not permitted, mkdir '${tmpDir}\\tsx-${name.toUpperCase()}'`, opts);
		assert.equal(cased.detail, "Error: EPERM: operation not permitted, mkdir '%TEMP%\\tsx-<user>'", `${name}, in another case`);
	}
	// Only a whole name: a longer folder name is left to the pattern, as is any name on POSIX (tsx-<euid> there).
	const longer = diag.redact("mkdir 'D:\\Temp\\tsx-John Smithers'", { platform: "win32", tmpDir: "C:\\T", homeDir: "C:\\H", packageRoot: "C:\\P", env: { USERNAME: "John Smith" } });
	assert.equal(longer, "mkdir 'D:\\Temp\\tsx-<user> Smithers'");
	const posix = diag.redact("mkdir '/tmp/tsx-John Smith'", { platform: "linux", tmpDir: "/t", homeDir: "/h", packageRoot: "/p", env: { USER: "John Smith" } });
	assert.equal(posix, "mkdir '/tmp/tsx-<user> Smith'");
});

test("preservedSymlinkFlags: the two flags this process was started with, in a fixed order, and nothing else", () => {
	assert.deepEqual(diag.preservedSymlinkFlags([]), []);
	assert.deepEqual(diag.preservedSymlinkFlags(["--preserve-symlinks-main", "--no-warnings", "--preserve-symlinks"]), ["--preserve-symlinks", "--preserve-symlinks-main"]);
	assert.deepEqual(diag.preservedSymlinkFlags(["--preserve-symlinks-main"]), ["--preserve-symlinks-main"]);
	assert.deepEqual(diag.preservedSymlinkFlags(["--preserve-symlinks=1", "--require", "x.cjs"]), []);
});

test("the 'without tsx's CLI' hints (87, 88) give a loader Node accepts on Windows too: a file:/// URL", () => {
	const form = "node --import file:///<pkg>/node_modules/tsx/dist/loader.mjs <pkg>/src/server.ts";
	for (const cls of ["ipc-pipe-denied", "node-spawn-denied"]) {
		const hint = diag.STARTUP_CLASSES[cls].hint;
		assert.ok(hint.includes(form), hint);
		assert.ok(!/--import <pkg>/.test(hint), "a bare absolute path fails with ERR_UNSUPPORTED_ESM_URL_SCHEME on Windows");
		assert.ok(diag.redact(hint, WIN, 260).endsWith("server.ts."), "not cut by the hint's length bound");
	}
	// The form as a user fills it in loads TypeScript through tsx's loader alone (no IPC pipe, no second node).
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "loader-form-"));
	const file = path.join(dir, "probe.ts");
	fs.writeFileSync(file, "const n: number = 41;\nconsole.log(`loaded ${n + 1}`);\n");
	const loader = pathToFileURL(path.join(packageRoot, "node_modules", "tsx", "dist", "loader.mjs")).href;
	assert.ok(loader.startsWith("file:///"), loader);
	const run = child_process.spawnSync(process.execPath, ["--import", loader, file], { encoding: "utf8", windowsHide: true, timeout: 60_000 });
	assert.equal(run.status, 0, run.stderr);
	assert.equal(run.stdout.trim(), "loaded 42");
});

test("the detail names the error with package, temp and home paths shortened", () => {
	assert.equal(classify(STDERR.tempEperm).detail, "Error: EPERM: operation not permitted, mkdir '%TEMP%\\tsx-<user>'");
	assert.equal(classify(STDERR.pipeEacces).detail, "Error: listen EACCES: permission denied \\\\?\\pipe\\%TEMP%\\tsx-<user>\\4242.pipe");
	assert.equal(classify(STDERR.sdkMissing).detail, "Error [ERR_MODULE_NOT_FOUND]: Cannot find package '@modelcontextprotocol/sdk' imported from <pkg>\\src\\server.ts");
	assert.match(classify(STDERR.esbuildGone).detail, /^Error \[TransformError\]: You installed esbuild for another platform/);
	assert.equal(classify("[unity-mcp] Fatal error: Error: boom at C:\\Users\\u\\x").detail, "Error: boom at ~\\x");
	assert.equal(classify("").detail, "no error output");
});

test("POSIX shapes: a unix-socket IPC endpoint and package paths", () => {
	const posix = { platform: "linux", packageRoot: "/srv/unity-mcp", tmpDir: "/tmp", homeDir: "/home/u", env: {} };
	const pipe = diag.classifyStartupFailure({ ...posix, stderr: "Error: listen EACCES: permission denied /tmp/tsx-1000/4242.pipe" });
	assert.deepEqual([pipe.class, pipe.code], ["ipc-pipe-denied", "EACCES"]);
	assert.equal(pipe.detail, "Error: listen EACCES: permission denied %TEMP%/tsx-<user>/4242.pipe");
	const bin = diag.classifyStartupFailure({ ...posix, stderr: "Error [TransformError]: The service was stopped: spawn /srv/unity-mcp/node_modules/@esbuild/linux-x64/bin/esbuild EACCES" });
	assert.deepEqual([bin.class, bin.code], ["esbuild-spawn-denied", "EACCES"]);
	const unreadable = diag.classifyStartupFailure({ ...posix, stderr: "Error: EACCES: permission denied, open '/srv/unity-mcp/node_modules/zod/package.json'" });
	assert.deepEqual([unreadable.class, unreadable.code], ["package-unreadable", "EACCES"]);
});

test("an error object (server.ts' own handler) and an old Node.js", () => {
	const err = Object.assign(new Error("Cannot find package 'zod' imported from C:\\fake\\unity-mcp\\node_modules\\@modelcontextprotocol\\sdk\\dist\\esm\\types.js"), {
		code: "ERR_MODULE_NOT_FOUND",
	});
	const v = diag.classifyStartupFailure({ ...WIN, nodeVersion: "v22.14.0", error: err });
	assert.deepEqual([v.class, v.code, v.exit], ["dependencies-missing", "ERR_MODULE_NOT_FOUND", 82]);
	assert.match(v.detail, /^Error: Cannot find package 'zod' imported from <pkg>\\node_modules/);
	const old = diag.classifyStartupFailure({ ...WIN, nodeVersion: "v18.20.4", stderr: "SyntaxError: Unexpected token" });
	assert.deepEqual([old.class, old.exit], ["node-too-old", 81]);
});

test("the code is the detail's own error's: never an earlier log line's errno, esbuild's ERROR: marker or a path segment", () => {
	// An unscoped --http start: the bridge's refused connect is logged before the fatal listen error.
	const tail = "[unity-mcp] Connection failed: connect ECONNREFUSED 127.0.0.1:52719\n[unity-mcp] Fatal error: Error: listen EADDRINUSE: address already in use 127.0.0.1:8765";
	assert.equal(classify(tail, { exitCode: 80 }).code, "EADDRINUSE");
	assert.equal(classify(tail).code, "EADDRINUSE");
	const syntax = classify("[unity-mcp] Fatal error: TransformError: Transform failed with 1 error: C:\\fake\\unity-mcp\\src\\editor-presence.ts:161:14: ERROR: Unexpected '='", { exitCode: 80 });
	assert.deepEqual([syntax.class, syntax.code], ["server-crash", "-"]);
	assert.equal(classify("TypeError: boom\n    at f (C:\\work\\E2E\\x.js:1:1)").code, "-");
	assert.equal(classify("[unity-mcp] Connection failed: connect ECONNREFUSED 127.0.0.1:1\nTypeError: boom").code, "-", "the crash names no code");
	assert.equal(classify(STDERR.tsxMissing).code, "MODULE_NOT_FOUND", "a code only in the error's property dump still counts");
});

test("a busy or forbidden --http port is a server-crash (80) whose hint names the port, not a bug to report", () => {
	for (const text of ["[unity-mcp] Fatal error: Error: listen EADDRINUSE: address already in use 127.0.0.1:8765", "Error: listen EACCES: permission denied 127.0.0.1:8765"]) {
		for (const v of [classify(text, { exitCode: 80 }), classify(text)]) {
			assert.equal(v.class, "server-crash", text);
			assert.match(v.hint, /--http <port>.*UNITY_MCP_HTTP_PORT/);
			assert.ok(!/report the error/.test(v.hint), v.hint);
		}
	}
	// tsx's own pipe is not the HTTP port.
	assert.equal(classify(STDERR.pipeEacces).class, "ipc-pipe-denied");
	assert.match(classify(STDERR.crash).hint, /node <pkg>\/bin\/launch\.cjs --preflight/, "the server-crash hint names the launcher wherever the host runs");
	// The CLI's own preflight for the CLI: its package-path check resolves src/cli.ts.
	const cliCrash = classify(STDERR.crash, { entry: "cli" }).hint;
	assert.equal(cliCrash, "Run `node <pkg>/bin/cli.cjs --preflight`; if every check passes, report the error above.");
	assert.equal(diag.STARTUP_CLASSES["server-crash"]?.hint, "Run `node <pkg>/bin/launch.cjs --preflight`; if every check passes, report the error above.", "the server's text is unchanged");
});

test("temp-not-writable (86) never sends the server to another TEMP (the editor's port files and token live in its own); the loader form it offers starts with an unusable TEMP", () => {
	const hint = diag.redact(diag.STARTUP_CLASSES["temp-not-writable"].hint, WIN, 260);
	assert.ok(!/point TEMP|writable folder/i.test(hint), hint);
	assert.match(hint, /TSX_DISABLE_CACHE=1 and node --import file:\/\/\/<pkg>\/node_modules\/tsx\/dist\/loader\.mjs <pkg>\/src\/server\.ts/);
	assert.match(hint, /Keep TEMP the editor's/);
	assert.ok(hint.endsWith("are there."), "not cut by the hint's length bound");
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "loader-badtemp-"));
	const blocker = path.join(dir, "not-a-dir");
	fs.writeFileSync(blocker, "");
	const file = path.join(dir, "probe.ts");
	fs.writeFileSync(file, "const n: number = 41;\nconsole.log(`loaded ${n + 1}`);\n");
	const loader = pathToFileURL(path.join(packageRoot, "node_modules", "tsx", "dist", "loader.mjs")).href;
	const badTemp = path.join(blocker, "temp");
	const env = { ...process.env, TEMP: badTemp, TMP: badTemp, TMPDIR: badTemp, TSX_DISABLE_CACHE: "1" };
	const run = child_process.spawnSync(process.execPath, ["--import", loader, file], { encoding: "utf8", windowsHide: true, timeout: 60_000, env });
	assert.equal(run.status, 0, run.stderr);
	assert.equal(run.stdout.trim(), "loaded 42");
});

test("an exit code from the table wins over the text: server.ts already classified it", () => {
	const v = classify("[unity-mcp] Fatal error: something unrecognisable", { exitCode: 85 });
	assert.deepEqual([v.class, v.exit, v.detail], ["esbuild-spawn-denied", 85, "something unrecognisable"]);
	assert.equal(classify(STDERR.crash, { exitCode: 1 }).class, "server-crash");
});

test("exit codes are distinct, outside Node's own (0-14) and --http's 2, and documented in launch.cjs and the CLI's help", () => {
	const codes = Object.values(diag.STARTUP_CLASSES).map((c) => c.exit);
	assert.equal(new Set(codes).size, codes.length);
	for (const code of codes) assert.ok(code >= 80 && code <= 90, String(code));
	assert.equal(diag.STARTUP_CLASSES["user-info-unavailable"]?.exit, 89, "user-info-unavailable exits 89");
	assert.equal(diag.STARTUP_CLASSES["package-path-denied"]?.exit, 90, "package-path-denied exits 90");
	for (const [name, { exit }] of Object.entries(diag.STARTUP_CLASSES)) assert.equal(diag.classForExit(exit), name);
	assert.equal(diag.classForExit(1), null);
	const launcher = fs.readFileSync(path.join(packageRoot, "bin", "launch.cjs"), "utf8");
	const cliHelp = fs.readFileSync(path.join(packageRoot, "src", "cli.ts"), "utf8");
	for (const [name, { exit }] of Object.entries(diag.STARTUP_CLASSES)) {
		assert.match(launcher, new RegExp(`\\b${exit} ${name}\\b`), `${exit} ${name}`);
		assert.match(cliHelp, new RegExp(`\\b${exit} ${name}\\b`), `src/cli.ts's usage: ${exit} ${name}`);
	}
});

// ─── Redaction and the line ───────────────────────────────────

test("redaction removes tokens and secrets, shortens paths and bounds the length", () => {
	const hex = "0123456789abcdef0123456789abcdef";
	const text = [
		`{"port":52719,"token":"${hex}","project":"C:/Users/u/proj"}`,
		"token=s3cr3t-value-1234",
		"Authorization: Bearer abc.def.ghi",
		"UNITY_MCP_HTTP_TOKEN in use: hunter2hunter2",
		"file:///C:/fake/unity-mcp/src/server.ts c:\\FAKE\\Unity-MCP\\bin C:/fake/unity-mcp/node_modules",
		"a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6",
	].join("\n");
	const out = diag.redact(text, { ...WIN, env: { UNITY_MCP_HTTP_TOKEN: "hunter2hunter2" } }, 1000);
	for (const secret of [hex, "s3cr3t", "abc.def.ghi", "hunter2", "a1b2c3d4e5f6"]) assert.ok(!out.includes(secret), `${secret} in ${out}`);
	assert.ok(!/fake/i.test(out), out);
	assert.ok(out.includes("<pkg>/src/server.ts") && out.includes("<pkg>\\bin") && out.includes("<pkg>/node_modules"), out);
	assert.ok(out.includes('"project":"~/proj"'), out);
	assert.ok(!out.includes("\n"));
	// The account name in tsx's folder never shows: only the folder's shape.
	const named = diag.redact("mkdir 'C:\\Users\\u\\AppData\\Local\\Temp\\tsx-jane.doe' | listen on \\\\?\\pipe\\C:\\Users\\u\\AppData\\Local\\Temp\\tsx-jane.doe\\7.pipe | preflight tsx-ipc-pipe: ok", WIN, 1000);
	assert.ok(!named.includes("jane"), named);
	assert.ok(named.includes("%TEMP%\\tsx-<user>'") && named.includes("%TEMP%\\tsx-<user>\\7.pipe") && named.includes("preflight tsx-ipc-pipe"), named);
	const long = diag.redact("x ".repeat(5000), WIN);
	assert.ok(long.length <= 240, String(long.length));
});

test("the line: one bounded line with class, code, exit, traffic, detail and hint", () => {
	const v = classify(STDERR.esbuildEperm);
	const line = diag.formatStartupFailureLine(v, { transmitted: true, requests: 1, toolCalls: 0 });
	assert.ok(line.startsWith(`${diag.STARTUP_FAILURE_PREFIX} class=esbuild-spawn-denied code=EPERM exit=85 transmitted=true requests=1 toolCalls=0 detail="`), line);
	assert.ok(!line.includes("\n"));
	const server = diag.formatStartupFailureLine(v, { transmitted: false });
	assert.match(server, /transmitted=false detail="/);
	assert.ok(!server.includes("requests="));
	const huge = diag.formatStartupFailureLine({ ...v, detail: `say "${"y".repeat(2000)}"`, hint: "h".repeat(2000) }, { transmitted: false });
	assert.ok(huge.length <= 720, String(huge.length));
	assert.ok(!huge.slice(huge.indexOf('detail="') + 8).startsWith('say "'), "quotes inside the detail cannot end the field");
});

// ─── StartupWatch ─────────────────────────────────────────────

const rpc = (o: object) => `${JSON.stringify({ jsonrpc: "2.0", ...o })}\n`;

test("the watch counts requests and tool calls forwarded before the first response, split across chunks", () => {
	const w = new diag.StartupWatch();
	assert.equal(w.transmitted, false);
	const init = rpc({ id: 1, method: "initialize", params: { clientInfo: { name: "é" } } });
	const buf = Buffer.from(init);
	const cut = buf.indexOf(Buffer.from("é")) + 1; // inside the two-byte character
	w.noteStdin(buf.subarray(0, cut));
	assert.equal(w.requests, 0, "half a line is not a request yet");
	w.noteStdin(buf.subarray(cut));
	w.noteStdin(rpc({ method: "notifications/initialized" }) + rpc({ id: 2, result: {} }) + "not json\n\n");
	w.noteStdin(JSON.stringify([{ jsonrpc: "2.0", id: 3, method: "tools/call", params: {} }, { jsonrpc: "2.0", id: 4, method: "tools/list" }]) + "\n");
	assert.deepEqual([w.requests, w.toolCalls, w.transmitted], [3, 1, true]);
	w.noteStdout(Buffer.from("{"));
	assert.equal(w.ready, true);
	w.noteStdin(rpc({ id: 5, method: "tools/call" }));
	assert.deepEqual([w.requests, w.toolCalls], [3, 1], "nothing is counted once the server answers");
});

test("the watch keeps a bounded stderr tail until ready, and an over-long line counts as a possible tool call", () => {
	const w = new diag.StartupWatch();
	for (let i = 0; i < 100; i++) w.noteStderr("x".repeat(1000));
	w.noteStderr("Error: last words");
	assert.ok(w.tail.length <= 16 * 1024 && w.tail.endsWith("Error: last words"));
	w.noteStdin(`{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"blob":"${"a".repeat(1100 * 1024)}`);
	w.noteStdin('"}}\n');
	assert.deepEqual([w.requests, w.toolCalls], [1, 1]);
	w.noteStdout("x");
	assert.equal(w.tail, "");
});

test("with readyOnStderr (--http) the server's start line marks readiness, even split across chunks", () => {
	const w = new diag.StartupWatch({ readyOnStderr: true });
	w.noteStderr("[unity-mcp] MCP server sta");
	assert.equal(w.ready, false);
	w.noteStderr("rted over HTTP (Unity bridge: 127.0.0.1:52719)\n");
	assert.equal(w.ready, true);
});

test("server.ts still logs the READY_MARKER and imports nothing statically that could fail before its handler", () => {
	const source = fs.readFileSync(path.join(packageRoot, "src", "server.ts"), "utf8");
	assert.equal(diag.READY_MARKER, "[unity-mcp] MCP server started");
	assert.match(source, /process\.stderr\.write\(`\[unity-mcp\] \$\{msg\}\\n`\)/);
	assert.match(source, /log\(`MCP server started over HTTP /);
	assert.match(source, /log\(`MCP server started \(Unity bridge/);
	const staticImports = [...source.matchAll(/^(?:import|export)\s+(?!type\b)[^;]*?from\s+"([^"]+)"/gm)].map((m) => m[1]);
	assert.deepEqual(staticImports, ["node:module"]);
	assert.ok(source.includes(`"${diag.LAUNCHER_ENV}"`));
});

// ─── Preflight ────────────────────────────────────────────────

const REQUIRED = ["node-version", "package-files", "dependencies", "package-path", "esbuild-binary", "esbuild-spawn", "temp-writable", "tsx-ipc-pipe", "node-spawn"];

function assertRedacted(report: PreflightReport, roots: string[]): void {
	const text = JSON.stringify(report);
	for (const root of roots) {
		for (const variant of [root, root.replace(/\\/g, "/"), JSON.stringify(root).slice(1, -1)]) assert.ok(!text.includes(variant), `${variant} leaked: ${text}`);
	}
}

test("preflight of this package: every startup requirement holds, details are redacted", async () => {
	const report = await diag.runPreflight();
	const failed = report.checks.filter((c) => !c.ok);
	assert.equal(report.ok, true, JSON.stringify(failed));
	assert.equal(report.exit, 0);
	assert.equal(report.node, process.version);
	// user-info is required only where the launchers' fallback cannot stand in for it (userinfo-fallback.test.ts).
	assert.deepEqual(report.checks.filter((c) => c.required && c.name !== "user-info").map((c) => c.name), REQUIRED);
	assert.deepEqual(report.checks.filter((c) => !c.required && c.name !== "user-info").map((c) => c.name), ["loopback-tcp", "port-files"]);
	assert.equal(report.checks.find((c) => c.name === "user-info")?.ok, true);
	assert.equal(report.package, "<pkg>");
	assert.equal(report.tempDir, "%TEMP%");
	assertRedacted(report, [packageRoot, os.tmpdir(), os.homedir()]);
});

/** A package folder with the given files (relative paths), in the private temp dir. */
function fakePackage(files: Record<string, string>): string {
	const root = fs.mkdtempSync(path.join(os.tmpdir(), "fake-umcp-"));
	for (const [rel, content] of Object.entries(files)) {
		fs.mkdirSync(path.dirname(path.join(root, rel)), { recursive: true });
		fs.writeFileSync(path.join(root, rel), content);
	}
	return root;
}

const realEsbuildPackage = fs.readFileSync(path.join(packageRoot, "node_modules", "esbuild", "package.json"), "utf8");
const OWN_FILES = { "package.json": "{}", "src/server.ts": "", "src/server-core.ts": "" };
const DEP_FILES = {
	"node_modules/tsx/dist/cli.mjs": "",
	"node_modules/tsx/dist/loader.mjs": "",
	"node_modules/@modelcontextprotocol/sdk/package.json": "{}",
	"node_modules/zod/package.json": "{}",
	"node_modules/esbuild/package.json": realEsbuildPackage,
	"node_modules/esbuild/lib/main.js": "",
};
const failure = (report: PreflightReport, name: string) => report.checks.find((c) => c.name === name && !c.ok);

test("preflight: no node_modules -> dependencies-missing first (82), esbuild missing too", async () => {
	const root = fakePackage(OWN_FILES);
	const report = await diag.runPreflight({ packageRoot: root, env: {} });
	assert.deepEqual([report.ok, report.exit], [false, 82]);
	assert.deepEqual([failure(report, "dependencies")?.class, failure(report, "dependencies")?.code], ["dependencies-missing", "ENOENT"]);
	assert.equal(failure(report, "dependencies")?.detail, "ENOENT reading <pkg>/node_modules/tsx/dist/cli.mjs");
	assert.equal(failure(report, "esbuild-binary")?.class, "esbuild-missing");
	assert.ok(failure(report, "dependencies")?.hint?.includes("npm install --include=dev"), "the command the launcher itself runs and prints");
	assertRedacted(report, [root]);
});

// Regression: the CLI's preflight read the server's files only, so it passed without src/cli.ts.
test("preflight: package-files reads the entry's own files, src/server.ts and src/server-core.ts or src/cli.ts and src/cli-support.ts", async () => {
	const files = (report: PreflightReport) => {
		const check = report.checks.find((c) => c.name === "package-files");
		assert.ok(check, JSON.stringify(report.checks));
		return [check.ok, check.class, check.detail];
	};
	const serverOnly = fakePackage({ ...OWN_FILES, ...DEP_FILES });
	assert.deepEqual(files(await diag.runPreflight({ packageRoot: serverOnly, env: {} })), [true, null, "package.json and src/ are readable"]);
	const noCli = await diag.runPreflight({ packageRoot: serverOnly, env: {}, entry: "cli" });
	assert.deepEqual(files(noCli), [false, "package-unreadable", "ENOENT reading <pkg>/src/cli.ts"]);
	assert.equal(noCli.exit, 83, "the class a start without src/cli.ts fails with");

	const cliOnly = fakePackage({ "package.json": "{}", "src/cli.ts": "", "src/cli-support.ts": "", ...DEP_FILES });
	assert.deepEqual(files(await diag.runPreflight({ packageRoot: cliOnly, env: {}, entry: "cli" })), [true, null, "package.json and src/ are readable"]);
	assert.deepEqual(files(await diag.runPreflight({ packageRoot: cliOnly, env: {} })), [false, "package-unreadable", "ENOENT reading <pkg>/src/server.ts"]);
	fs.rmSync(path.join(cliOnly, "src", "cli-support.ts"));
	assert.deepEqual(files(await diag.runPreflight({ packageRoot: cliOnly, env: {}, entry: "cli" })), [false, "package-unreadable", "ENOENT reading <pkg>/src/cli-support.ts"]);
});

test("preflight: an esbuild binary that cannot be executed -> esbuild-spawn-denied (85)", async () => {
	const bin = process.platform === "win32" ? "esbuild.exe" : "bin/esbuild";
	const root = fakePackage({ ...OWN_FILES, ...DEP_FILES, [`node_modules/@esbuild/${process.platform}-${process.arch}/${bin}`]: "not a program\n" });
	const report = await diag.runPreflight({ packageRoot: root, env: {} });
	const spawnCheck = failure(report, "esbuild-spawn");
	assert.equal(spawnCheck?.class, "esbuild-spawn-denied", JSON.stringify(report.checks));
	assert.ok(["EFTYPE", "EACCES", "UNKNOWN", "ENOEXEC"].includes(String(spawnCheck?.code)), String(spawnCheck?.code));
	assert.equal(report.exit, 85);
	assertRedacted(report, [root]);
});

test("preflight: injected spawn and pipe denials, and ESBUILD_BINARY_PATH", async () => {
	const denied = (code: string) => Object.assign(new Error(`spawn ${code}`), { code });
	const realSpawnSync = child_process.spawnSync as unknown as SpawnSyncLike;
	const esbuildDenied = await diag.runPreflight({
		spawnSync: (cmd, args, options) => (cmd === process.execPath ? realSpawnSync(cmd, args, options) : { error: denied("EPERM"), status: null }),
	});
	assert.deepEqual([failure(esbuildDenied, "esbuild-spawn")?.class, failure(esbuildDenied, "esbuild-spawn")?.code, esbuildDenied.exit], ["esbuild-spawn-denied", "EPERM", 85]);

	const nodeDenied = await diag.runPreflight({
		spawnSync: (cmd, args, options) => (cmd === process.execPath ? { error: denied("EACCES"), status: null } : realSpawnSync(cmd, args, options)),
	});
	assert.deepEqual([failure(nodeDenied, "node-spawn")?.class, nodeDenied.exit], ["node-spawn-denied", 88]);

	const pipeDenied = await diag.runPreflight({ listenPipe: (_p, _t, done) => done(denied("EACCES")) });
	const pipe = failure(pipeDenied, "tsx-ipc-pipe");
	assert.deepEqual([pipe?.class, pipe?.code, pipeDenied.exit], ["ipc-pipe-denied", "EACCES", 87]);
	assert.match(String(pipe?.detail), /listen EACCES on .*%TEMP%.tsx-[^\\/]+.\d+\.pipe/);

	const loopbackDenied = await diag.runPreflight({ loopback: (_t, done) => done(denied("EACCES")) });
	assert.equal(loopbackDenied.ok, true, "loopback is not needed to start");
	assert.deepEqual([failure(loopbackDenied, "loopback-tcp")?.required, failure(loopbackDenied, "loopback-tcp")?.class], [false, "loopback-denied"]);

	const missingOverride = await diag.runPreflight({ env: { ESBUILD_BINARY_PATH: path.join(os.tmpdir(), "no-such-esbuild") } });
	assert.deepEqual([failure(missingOverride, "esbuild-binary")?.class, missingOverride.exit], ["esbuild-missing", 84]);
});

test("preflight: a folder on the path to the package that Node may not lstat → package-path, required unless this process has both preserve flags", async () => {
	const above = path.dirname(packageRoot);
	const deniedAt = (folder: string, code = "EPERM") => (): string => {
		throw Object.assign(new Error(`${code}: operation not permitted, lstat '${folder}'`), { code, syscall: "lstat", path: folder });
	};
	// This process's own NODE_OPTIONS and NODE_PRESERVE_SYMLINKS stay out of it.
	const env: Record<string, string | undefined> = { ...process.env };
	for (const key of Object.keys(env)) if (/^(NODE_OPTIONS|NODE_PRESERVE_SYMLINKS)$/i.test(key)) delete env[key];
	const check = (report: PreflightReport) => {
		const found = report.checks.find((c) => c.name === "package-path");
		assert.ok(found, JSON.stringify(report.checks));
		return found;
	};

	const plain = await diag.runPreflight({ realpathSync: deniedAt(above), execArgv: [], env });
	const denied = check(plain);
	assert.deepEqual([denied.ok, denied.required, denied.class, denied.code, plain.ok, plain.exit], [false, true, "package-path-denied", "EPERM", false, 90]);
	assert.match(denied.detail, /^EPERM lstat '[^']+': Node stops before it runs a file in <pkg> unless started with --preserve-symlinks --preserve-symlinks-main$/);
	assert.ok(String(denied.hint).includes("--preserve-symlinks --preserve-symlinks-main <pkg>/bin/launch.cjs (or both flags in NODE_OPTIONS for that process only)"), String(denied.hint));
	const cli = check(await diag.runPreflight({ realpathSync: deniedAt(above), execArgv: [], env, entry: "cli" }));
	assert.ok(String(cli.hint).includes("<pkg>/bin/cli.cjs <args> (or both flags in NODE_OPTIONS for that process only), or allow reading those folders."), String(cli.hint));
	// One flag is not enough: the files the entry loads still look up their real path.
	assert.equal(check(await diag.runPreflight({ realpathSync: deniedAt(above), execArgv: ["--preserve-symlinks-main"], env })).required, true);

	// Both flags in this process (as arguments, in NODE_OPTIONS, or --preserve-symlinks as NODE_PRESERVE_SYMLINKS=1): a warning.
	for (const options of [
		{ execArgv: ["--preserve-symlinks", "--preserve-symlinks-main"], env },
		{ execArgv: [], env: { ...env, NODE_OPTIONS: "--no-warnings --preserve-symlinks --preserve-symlinks-main" } },
		{ execArgv: ["--preserve-symlinks-main"], env: { ...env, NODE_PRESERVE_SYMLINKS: "1" } },
	]) {
		const report = await diag.runPreflight({ realpathSync: deniedAt(above), ...options });
		const warned = check(report);
		assert.deepEqual([warned.ok, warned.required, warned.class, report.ok, report.exit], [false, false, "package-path-denied", true, 0], JSON.stringify(options));
		assert.match(warned.detail, /\(this process was; the launchers pass them on\)$/);
	}

	// Past a link above the denied folder Node names that folder under the link's target: still the package's
	// path when looking <pkg> itself up is refused there too, but not when <pkg> resolves (a link inside it).
	const target = path.join(path.parse(packageRoot).root, "link-target-of-a-folder-above");
	const viaLink = await diag.runPreflight({ realpathSync: deniedAt(target), execArgv: [], env });
	assert.deepEqual([check(viaLink).class, check(viaLink).required, viaLink.ok, viaLink.exit], ["package-path-denied", true, false, 90]);
	const viaLinkFlagged = await diag.runPreflight({ realpathSync: deniedAt(target), execArgv: ["--preserve-symlinks", "--preserve-symlinks-main"], env });
	assert.deepEqual([check(viaLinkFlagged).class, check(viaLinkFlagged).required, viaLinkFlagged.ok, viaLinkFlagged.exit], ["package-path-denied", false, true, 0]);
	const deep = path.join(target, ...Array(18).fill("a-long-directory"));
	for (const flagged of [false, true]) {
		const execArgv = flagged ? ["--preserve-symlinks", "--preserve-symlinks-main"] : [];
		const report = await diag.runPreflight({ realpathSync: deniedAt(deep), execArgv, env });
		const { detail, required } = check(report);
		assert.ok(detail.length <= 240);
		assert.match(detail, /^EPERM lstat '[^']+…': Node stops/);
		assert.ok(detail.endsWith("--preserve-symlinks --preserve-symlinks-main" + (flagged ? " (this process was; the launchers pass them on)" : "")));
		assert.equal(required, !flagged);
	}
	const resolvesItself = (p: string): string => (path.resolve(p) === path.resolve(packageRoot) ? p : deniedAt(target)());
	const linkInside = await diag.runPreflight({ realpathSync: resolvesItself, execArgv: [], env });
	assert.deepEqual([check(linkInside).class, check(linkInside).required, linkInside.exit], ["package-unreadable", true, 83]);

	// A file inside the package that Node may not lstat: the package is unreadable, flags or not.
	const inside = path.join(packageRoot, "node_modules");
	const unreadable = await diag.runPreflight({ realpathSync: deniedAt(inside, "EACCES"), execArgv: ["--preserve-symlinks", "--preserve-symlinks-main"], env });
	assert.deepEqual([check(unreadable).class, check(unreadable).required, unreadable.exit], ["package-unreadable", true, 83]);
	// Anything else (a missing file) is the dependencies check's.
	const missing = (p: string): string => {
		throw Object.assign(new Error(`ENOENT: no such file or directory, lstat '${p}'`), { code: "ENOENT", syscall: "lstat", path: p });
	};
	assert.equal(check(await diag.runPreflight({ realpathSync: missing, execArgv: [], env })).ok, true);
});

test("preflight: an unwritable temp dir -> temp-not-writable (86); an old Node.js -> node-too-old (81)", async () => {
	const blocker = path.join(os.tmpdir(), "not-a-dir");
	fs.writeFileSync(blocker, "");
	const temp = await diag.runPreflight({ tmpDir: path.join(blocker, "temp") });
	assert.equal(failure(temp, "temp-writable")?.class, "temp-not-writable");
	assert.equal(temp.exit, 86);
	assert.ok(!JSON.stringify(temp).includes(os.tmpdir()), "the temp dir is shown as %TEMP%");
	// No editor is found from here, and UNITY_MCP_PORT would not help: the handshake token is in the port file.
	const discovery = failure(temp, "port-files");
	assert.equal(discovery?.class, "discovery-unavailable");
	assert.ok(!/UNITY_MCP_PORT/.test(String(discovery?.detail)), String(discovery?.detail));
	assert.match(String(discovery?.detail), /handshake tokens are in the editor's TEMP/);

	const old = await diag.runPreflight({ nodeVersion: "v18.20.4" });
	assert.deepEqual([failure(old, "node-version")?.class, old.exit, old.ok], ["node-too-old", 81, false]);
});

test("the launcher scripts parse on Node 12: no ??, ?., logical assignment or node: prefix outside comments and strings", () => {
	const newer = new Set([ts.SyntaxKind.QuestionQuestionToken, ts.SyntaxKind.QuestionQuestionEqualsToken, ts.SyntaxKind.BarBarEqualsToken, ts.SyntaxKind.AmpersandAmpersandEqualsToken]);
	for (const name of ["launch.cjs", "cli.cjs", "userinfo-fallback.cjs", "startup-diagnostics.cjs"]) {
		const file = path.join(packageRoot, "bin", name);
		const source = ts.createSourceFile(file, fs.readFileSync(file, "utf-8"), ts.ScriptTarget.Latest, true, ts.ScriptKind.JS);
		const found: string[] = [];
		const visit = (node: ts.Node): void => {
			const line = () => source.getLineAndCharacterOfPosition(node.getStart(source)).line + 1;
			if (ts.isBinaryExpression(node) && newer.has(node.operatorToken.kind)) found.push(`${name}:${line()} ${node.operatorToken.getText(source)}`);
			if ((node as { questionDotToken?: ts.Node }).questionDotToken) found.push(`${name}:${line()} ?.`);
			if (ts.isCallExpression(node) && node.expression.getText(source) === "require" && ts.isStringLiteral(node.arguments[0] ?? node) && (node.arguments[0] as ts.StringLiteral).text.startsWith("node:"))
				found.push(`${name}:${line()} require("node:…")`);
			ts.forEachChild(node, visit);
		};
		visit(source);
		assert.deepEqual(found, [], "these scripts must parse on Node too old to run the server, so it can be told so");
	}
});

test("preflight: player port files, links and other accounts' port files do not fail editor discovery", async () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "preflight-ports-"));
	try {
		fs.writeFileSync(path.join(dir, "unity-mcp.0123abcd.port"), "{}");
		fs.writeFileSync(path.join(dir, "unity-mcp-player.0123abcd.port"), "{}");
		if (process.platform !== "win32") fs.symlinkSync(path.join(dir, "unity-mcp.0123abcd.port"), path.join(dir, "unity-mcp.89abcdef.port"));
		const report = await diag.runPreflight({ tmpDir: dir });
		const check = report.checks.find((c) => c.name === "port-files");
		assert.equal(check?.ok, true, JSON.stringify(check));
		assert.match(String(check?.detail), process.platform === "win32"
			? /^1 unity-mcp port file\(s\) in %TEMP%, readable$/
			: /^2 unity-mcp port file\(s\) in %TEMP%, readable; 1 of another account or not a regular file, skipped$/);
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

// ─── The launcher end to end, against a fake server ───────────

const FAKE_CLI = `import * as os from "node:os";
const mode = process.env.FAKE_MODE;
const launcherEnv = process.env.UNITY_MCP_LAUNCHER_PID;
const fail = (text, code) => { process.stderr.write(text + "\\n"); process.exit(code); };
let buffered = "";
const onLine = (handler) => process.stdin.on("data", (d) => {
	buffered += d;
	let i;
	while ((i = buffered.indexOf("\\n")) >= 0) { const line = buffered.slice(0, i); buffered = buffered.slice(i + 1); handler(JSON.parse(line)); }
});
if (mode === "esbuild-eperm-after-request") {
	onLine(() => fail("Error [TransformError]: spawn EPERM\\n    at ensureServiceIsRunning (" + process.cwd() + "/node_modules/esbuild/lib/main.js:2268:29)", 1));
} else if (mode === "pipe-denied-at-once") {
	fail("Error: listen EACCES: permission denied \\\\\\\\?\\\\pipe\\\\" + os.tmpdir() + "\\\\tsx-u\\\\1.pipe", 1);
} else if (mode === "healthy" || mode === "crash-after-ready") {
	process.stderr.write("[unity-mcp] MCP server started (fake)\\n");
	onLine((m) => {
		if (m.method === "initialize") {
			process.stdout.write(JSON.stringify({ jsonrpc: "2.0", id: m.id, result: { serverInfo: { name: "fake" } } }) + "\\n");
			if (mode === "crash-after-ready") setTimeout(() => fail("TypeError: later", 3), 20);
		}
	});
	process.stdin.on("end", () => process.exit(0));
} else if (mode === "classified-exit") {
	fail("launcher-env=" + (launcherEnv ? "set" : "unset") + "\\n[unity-mcp] Fatal error: Error [ERR_MODULE_NOT_FOUND]: Cannot find package 'zod' imported from " + process.cwd(), 82);
} else if (mode === "silent-crash" || mode === "generic-crash") {
	fail(mode === "generic-crash" ? "TypeError: boom" : "", 1);
} else if (mode === "http-ready-then-crash") {
	process.stderr.write("[unity-mcp] MCP server started over HTTP (fake)\\n");
	setTimeout(() => process.exit(1), 50);
} else if (mode === "stopped-by-signal") {
	// What tsx's CLI exits with when a signal stopped its child (128 + signal) before any response.
	process.exit(Number(process.env.FAKE_EXIT));
} else if (mode === "launch-cwd") {
	onLine((m) => process.stdout.write(JSON.stringify({ jsonrpc: "2.0", id: m.id, result: { launchCwd: process.env.UNITY_MCP_LAUNCH_CWD ?? null, cwd: process.cwd() } }) + "\\n"));
	process.stdin.on("end", () => process.exit(0));
}
`;

/** A package that passes preflight except for `omit`, with a fake tsx CLI as the "server". */
function launcherPackage(omit: string[] = []): string {
	const files: Record<string, string> = { ...OWN_FILES, ...DEP_FILES, "node_modules/tsx/package.json": "{}", "node_modules/tsx/dist/cli.mjs": FAKE_CLI };
	for (const rel of omit) delete files[rel];
	const root = fakePackage(files);
	fs.mkdirSync(path.join(root, "bin"));
	for (const name of fs.readdirSync(path.join(packageRoot, "bin")).filter((n) => n.endsWith(".cjs"))) fs.copyFileSync(path.join(packageRoot, "bin", name), path.join(root, "bin", name));
	return root;
}

interface LaunchResult {
	code: number | null;
	stdout: string;
	stderr: string;
	lines: string[];
}

function launch(root: string, mode: string, options: { entry?: "launch.cjs" | "cli.cjs"; preload?: string; args?: string[]; send?: string; endStdin?: boolean; cwd?: string; env?: Record<string, string> } = {}): Promise<LaunchResult> {
	return new Promise((resolve, reject) => {
		const child = child_process.spawn(process.execPath, [...(options.preload ? ["--require", options.preload] : []), path.join(root, "bin", options.entry ?? "launch.cjs"), ...(options.args ?? [])], {
			env: { ...process.env, FAKE_MODE: mode, ESBUILD_BINARY_PATH: diag.esbuildBinaryPath({ packageRoot }), ...options.env },
			...(options.cwd && { cwd: options.cwd }),
			windowsHide: true,
		});
		let stdout = "";
		let stderr = "";
		child.stdout.on("data", (d) => {
			stdout += d;
			if (options.endStdin && stdout.includes("\n")) child.stdin.end();
		});
		child.stderr.on("data", (d) => (stderr += d));
		child.stdin.on("error", () => {});
		if (options.send) child.stdin.write(options.send);
		const timer = setTimeout(() => {
			child.kill();
			reject(new Error(`launcher did not exit; stderr: ${stderr}`));
		}, 20_000);
		child.on("close", (code) => {
			clearTimeout(timer);
			resolve({ code, stdout, stderr, lines: stderr.split(/\r?\n/).filter((l) => l.startsWith(diag.STARTUP_FAILURE_PREFIX)) });
		});
	});
}

const INIT = rpc({ id: 1, method: "initialize", params: { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "t", version: "1" } } });

test("launcher: --http detection mirrors resolveHttpConfig, so stdio is relayed exactly when it is the transport", () => {
	const { isHttpMode } = require(path.join(packageRoot, "bin", "launch.cjs")) as { isHttpMode(args: string[], env: Record<string, string | undefined>): boolean };
	assert.equal(isHttpMode([], {}), false);
	assert.equal(isHttpMode(["--http"], {}), true);
	assert.equal(isHttpMode(["--http=9000"], {}), true);
	assert.equal(isHttpMode([], { UNITY_MCP_HTTP: " Yes " }), true);
	assert.equal(isHttpMode([], { UNITY_MCP_HTTP: "0" }), false);
	assert.equal(isHttpMode(["--http", "--stdio"], { UNITY_MCP_HTTP: "1" }), false);
});

test("launcher: a server dying before its first response -> one line, the class's exit, what was forwarded", async () => {
	const root = launcherPackage();
	const sent = await launch(root, "esbuild-eperm-after-request", { send: INIT });
	assert.equal(sent.code, 85, sent.stderr);
	assert.equal(sent.stdout, "", "stdout stays JSON-RPC only");
	assert.equal(sent.lines.length, 1, sent.stderr);
	assert.match(sent.lines[0], /class=esbuild-spawn-denied code=EPERM exit=85 transmitted=true requests=1 toolCalls=0 detail="Error \[TransformError\]: spawn EPERM"/);
	assert.ok(!sent.lines[0].includes(root) && !sent.lines[0].includes(root.replace(/\\/g, "/")), sent.lines[0]);

	const nothing = await launch(root, "pipe-denied-at-once");
	assert.equal(nothing.code, 87, nothing.stderr);
	assert.equal(nothing.lines.length, 1);
	assert.match(nothing.lines[0], /class=ipc-pipe-denied code=EACCES exit=87 transmitted=false requests=0 toolCalls=0 /);
	assert.ok(nothing.stderr.includes("Error: listen EACCES"), "the server's own stderr is still relayed");
});

test("launcher: a healthy server is relayed byte for byte; later exits pass through unclassified", async () => {
	const root = launcherPackage();
	const healthy = await launch(root, "healthy", { send: INIT, endStdin: true });
	assert.equal(healthy.code, 0, healthy.stderr);
	assert.equal(healthy.stdout, `${JSON.stringify({ jsonrpc: "2.0", id: 1, result: { serverInfo: { name: "fake" } } })}\n`);
	assert.deepEqual(healthy.lines, []);
	assert.ok(healthy.stderr.includes("[unity-mcp] MCP server started (fake)"));

	const later = await launch(root, "crash-after-ready", { send: INIT });
	assert.equal(later.code, 3);
	assert.deepEqual(later.lines, []);

	const http = await launch(root, "http-ready-then-crash", { args: ["--http", "0"] });
	assert.equal(http.code, 1, "after the HTTP start line it is no longer a startup failure");
	assert.deepEqual(http.lines, []);
});

test("launcher: a server stopped by SIGHUP / SIGINT / SIGTERM before its first response (exit 129 / 130 / 143) is a stop; any other signal is a failed start", async () => {
	const { isStartupFailureExit, signalOfExit } = require(path.join(packageRoot, "bin", "launch.cjs")) as { isStartupFailureExit(code: number | null): boolean; signalOfExit(code: number): string | null };
	for (const code of [130, 143, 129, 0, 2, null]) assert.equal(isStartupFailureExit(code), false, String(code));
	// SIGABRT 134 (also Node's fatal-error exit, a heap OOM, on Windows), SIGKILL 137 (OOM killer, sandbox), SIGSEGV 139, SIGSYS 159.
	for (const code of [1, 3, 80, 85, 88, 128, 134, 137, 139, 159, 160, 3221225477]) assert.equal(isStartupFailureExit(code), true, String(code));
	assert.deepEqual([signalOfExit(137), signalOfExit(134), signalOfExit(80), signalOfExit(160)], ["SIGKILL", "SIGABRT", null, null]);

	const root = launcherPackage();
	for (const exit of [143, 130]) {
		const started = Date.now();
		const r = await launch(root, "stopped-by-signal", { send: INIT, env: { FAKE_EXIT: String(exit) } });
		assert.equal(r.code, exit, r.stderr);
		assert.deepEqual(r.lines, [], "no 'startup failed' line for a stop");
		assert.ok(!r.stderr.includes("preflight"), "no preflight runs during a shutdown");
		assert.ok(Date.now() - started < 10_000);
	}
	const killed = await launch(root, "stopped-by-signal", { send: INIT, env: { FAKE_EXIT: "137" } });
	assert.equal(killed.code, 80, killed.stderr);
	assert.equal(killed.lines.length, 1, killed.stderr);
	assert.match(killed.lines[0], /class=server-crash code=SIGKILL exit=80 transmitted=true requests=1 /);
});

test("launcher: --http passes no UNITY_MCP_LAUNCH_CWD (a shared endpoint serves its sessions' roots), and a host cwd that is gone is no failed start", async () => {
	const root = launcherPackage();
	const host = fs.mkdtempSync(path.join(os.tmpdir(), "host-project-"));
	const http = await launch(root, "launch-cwd", { args: ["--http", "0"], send: INIT, endStdin: true, cwd: host });
	assert.equal(http.code, 0, http.stderr);
	assert.equal((JSON.parse(http.stdout) as { result: { launchCwd: string | null } }).result.launchCwd, null);

	// POSIX: process.cwd() throws once the host's folder was deleted (Windows cannot delete a process's cwd).
	const preload = path.join(fs.mkdtempSync(path.join(os.tmpdir(), "gone-cwd-")), "gone-cwd.cjs");
	fs.writeFileSync(preload, "process.cwd = () => { throw Object.assign(new Error('ENOENT: no such file or directory, uv_cwd'), { code: 'ENOENT', syscall: 'uv_cwd' }); };\n");
	const gone = await new Promise<{ code: number | null; stdout: string; stderr: string }>((resolve, reject) => {
		const child = child_process.spawn(process.execPath, ["--require", preload, path.join(root, "bin", "launch.cjs")], {
			env: { ...process.env, FAKE_MODE: "launch-cwd", ESBUILD_BINARY_PATH: diag.esbuildBinaryPath({ packageRoot }) },
			windowsHide: true,
		});
		let stdout = "";
		let stderr = "";
		child.stdout.on("data", (d) => {
			stdout += d;
			if (stdout.includes("\n")) child.stdin.end();
		});
		child.stderr.on("data", (d) => (stderr += d));
		child.stdin.on("error", () => {});
		child.stdin.write(INIT);
		const timer = setTimeout(() => {
			child.kill();
			reject(new Error(`launcher did not exit; stderr: ${stderr}`));
		}, 20_000);
		child.on("close", (code) => {
			clearTimeout(timer);
			resolve({ code, stdout, stderr });
		});
	});
	assert.equal(gone.code, 0, gone.stderr);
	assert.ok(!gone.stderr.includes(diag.STARTUP_FAILURE_PREFIX), gone.stderr);
	assert.equal((JSON.parse(gone.stdout) as { result: { launchCwd: string | null } }).result.launchCwd, null);
});

test("launcher: the server runs in the package folder and gets the host's folder as UNITY_MCP_LAUNCH_CWD", async () => {
	const root = launcherPackage();
	const host = fs.mkdtempSync(path.join(os.tmpdir(), "host-project-"));
	const r = await launch(root, "launch-cwd", { send: INIT, endStdin: true, cwd: host });
	assert.equal(r.code, 0, r.stderr);
	const answer = JSON.parse(r.stdout) as { result: { launchCwd: string | null; cwd: string } };
	assert.ok(answer.result.launchCwd, "the launcher passes the host's folder on");
	assert.equal(fs.realpathSync.native(answer.result.launchCwd), fs.realpathSync.native(host));
	assert.equal(fs.realpathSync.native(answer.result.cwd), fs.realpathSync.native(root), "the server itself still runs in the package folder");
});

test("launcher: the real server resolves relative paths (a tool's projectPath, UNITY_PROJECT_PATH) against the host's folder, as when hosts started tsx in it", { timeout: 60_000 }, async () => {
	const host = fs.mkdtempSync(path.join(os.tmpdir(), "host-folder-"));
	const game = path.join(host, "Game");
	for (const dir of ["Assets", "ProjectSettings", "Packages"]) fs.mkdirSync(path.join(game, dir), { recursive: true });
	fs.writeFileSync(path.join(game, "Packages", "manifest.json"), JSON.stringify({ dependencies: {} }));
	// A port nothing listens on: an explicit scope never probes it, and no editor is reached.
	const blocker = net.createServer();
	await new Promise<void>((resolve) => blocker.listen(0, "127.0.0.1", resolve));
	const closed = (blocker.address() as net.AddressInfo).port;
	await new Promise<void>((resolve) => blocker.close(() => resolve()));

	type Answer = { id?: number; result?: { content?: Array<{ text?: string }> } };
	const answers = new Map<number, Answer>();
	const child = child_process.spawn(process.execPath, [path.join(packageRoot, "bin", "launch.cjs")], {
		cwd: host,
		env: { ...process.env, UNITY_MCP_PORT: String(closed), UNITY_PROJECT_PATH: "Game" },
		windowsHide: true,
	});
	let stdout = "";
	let stderr = "";
	child.stderr.on("data", (d) => (stderr += d));
	child.stdin.on("error", () => {});
	const exited = new Promise<number | null>((resolve) => child.on("close", (code) => resolve(code)));
	const killer = setTimeout(() => child.kill(), 45_000);
	try {
		await new Promise<void>((resolve) => {
			child.stdout.on("data", (d) => {
				stdout += d;
				for (const line of stdout.split("\n").slice(0, -1)) {
					const message = JSON.parse(line) as Answer;
					if (typeof message.id === "number") answers.set(message.id, message);
				}
				stdout = stdout.slice(stdout.lastIndexOf("\n") + 1);
				if (answers.has(2) && answers.has(3)) resolve();
			});
			child.stdin.write(rpc({ id: 1, method: "initialize", params: { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: "t", version: "1" } } }));
			child.stdin.write(rpc({ method: "notifications/initialized" }));
			child.stdin.write(rpc({ id: 2, method: "tools/call", params: { name: "unity_get_status", arguments: {} } }));
			child.stdin.write(rpc({ id: 3, method: "tools/call", params: { name: "unity_get_status", arguments: { projectPath: "Game" } } }));
		});
		child.stdin.end();
		assert.equal(await exited, 0, stderr);
	} finally {
		clearTimeout(killer);
		child.kill();
	}
	const status = (id: number) => JSON.parse(answers.get(id)?.result?.content?.[0]?.text ?? "{}") as Record<string, unknown>;
	const pinned = status(2);
	assert.equal(pinned.projectScopeProblem, undefined, "UNITY_PROJECT_PATH=Game is the host's Game folder");
	const requested = status(3);
	assert.equal(requested.error, undefined, JSON.stringify(requested));
	assert.equal(fs.realpathSync.native(String((requested.requestedProject as { project: string }).project)), fs.realpathSync.native(game));
	assert.equal(fs.realpathSync.native(String(requested.projectPath)), fs.realpathSync.native(game));
	assert.equal(requested.projectMismatch, undefined, "the pinned project and the requested one are the same folder");
});

test("launcher: server.ts' class exit is kept, LAUNCHER_ENV reaches it, and the launcher writes the only line", async () => {
	const root = launcherPackage();
	const r = await launch(root, "classified-exit", { send: INIT });
	assert.equal(r.code, 82, r.stderr);
	assert.ok(r.stderr.includes("launcher-env=set"));
	assert.equal(r.lines.length, 1, r.stderr);
	assert.match(r.lines[0], /class=dependencies-missing code=ERR_MODULE_NOT_FOUND exit=82 /);
	assert.match(r.lines[0], /detail="Error \[ERR_MODULE_NOT_FOUND\]: Cannot find package 'zod' imported from <pkg>"/);
});

test("launcher: an unrecognised crash stays server-crash (80) when preflight passes, and takes preflight's class when not", async () => {
	const generic = await launch(launcherPackage(), "generic-crash", { send: INIT });
	assert.equal(generic.code, 80, generic.stderr);
	assert.match(generic.lines[0] ?? "", /class=server-crash code=- exit=80 transmitted=(true|false) .*detail="TypeError: boom"/);

	const silent = await launch(launcherPackage(["node_modules/zod/package.json"]), "silent-crash");
	assert.equal(silent.code, 82, silent.stderr);
	assert.match(silent.lines[0] ?? "", /class=dependencies-missing code=ENOENT exit=82 transmitted=false .*preflight dependencies: ENOENT reading <pkg>\/node_modules\/zod\/package\.json/);
});

test("in-place upgrade: both entrypoints detect a newly declared package in an existing dependency tree", async () => {
	const root = launcherPackage();
	fs.writeFileSync(path.join(root, "package.json"), JSON.stringify({ dependencies: { "@modelcontextprotocol/sdk": "*", saxes: "6.0.0" } }));
	for (const name of ["cli.ts", "cli-support.ts"]) fs.writeFileSync(path.join(root, "src", name), "");
	for (const entry of ["launch.cjs", "cli.cjs"] as const) {
		const check = await launch(root, "healthy", { entry, args: ["--preflight"] });
		assert.equal(check.code, 82, check.stderr);
		assert.equal(failure(JSON.parse(check.stdout), "dependencies")?.detail, "ENOENT reading <pkg>/node_modules/saxes/package.json");
	}
	const cli = await launch(root, "healthy", { entry: "cli.cjs", args: ["list"] });
	assert.equal(cli.code, 82, cli.stderr);
	assert.equal(cli.stdout, "");
	assert.match(cli.stderr, /saxes.*npm install --include=dev/);

	// Intercept only npm. The public launcher still verifies the repair and starts its child.
	const hook = path.join(root, "install.cjs");
	fs.writeFileSync(hook, `
		const cp = require("child_process"), fs = require("fs"), path = require("path");
		const original = cp.spawnSync;
		cp.spawnSync = function (cmd, args, opts) {
			if (cmd !== "npm") return original.apply(this, arguments);
			require("assert").strictEqual(opts.cwd, __dirname);
			require("assert").ok(args.includes("--include=dev"));
			const dir = path.join(__dirname, "node_modules", "saxes");
			fs.mkdirSync(dir);
			fs.writeFileSync(path.join(dir, "package.json"), "{}");
			return { status: 0 };
		};
	`);
	const repaired = await launch(root, "healthy", { send: INIT, endStdin: true, preload: hook });
	assert.equal(repaired.code, 0, repaired.stderr);
	assert.match(repaired.stderr, /dependencies installed/);
	assert.doesNotMatch(repaired.stdout, /installing dependencies/);
});

test("launcher --preflight: JSON on stdout, the first failure's exit code, nothing started", async () => {
	const root = launcherPackage(["node_modules/@modelcontextprotocol/sdk/package.json"]);
	const r = await launch(root, "healthy", { args: ["--preflight"] });
	assert.equal(r.code, 82, r.stderr);
	const report = JSON.parse(r.stdout) as PreflightReport;
	assert.equal(report.ok, false);
	assert.equal(report.checks.find((c) => c.name === "dependencies")?.detail, "ENOENT reading <pkg>/node_modules/@modelcontextprotocol/sdk/package.json");
	assert.match(r.stderr, /\[unity-mcp launcher\] preflight: FAILED \(dependencies\)/);
	assert.ok(!r.stderr.includes("MCP server started"), "--preflight never starts the server");
	assert.ok(!r.stderr.includes("installing dependencies"), "--preflight never installs");
});

// ─── server.ts' own handler (clients that start tsx + server.ts directly) ──

test("server.ts: a failed start writes one classified line, or leaves it to the launcher", { timeout: 60_000 }, async () => {
	const blocker = net.createServer();
	await new Promise<void>((resolve) => blocker.listen(0, "127.0.0.1", resolve));
	const port = (blocker.address() as net.AddressInfo).port;
	const run = (extraEnv: Record<string, string>) =>
		new Promise<{ code: number | null; stderr: string }>((resolve) => {
			const child = child_process.spawn(
				process.execPath,
				[path.join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs"), path.join(packageRoot, "src", "server.ts"), "--http", String(port)],
				{ env: { ...process.env, UNITY_MCP_PORT: "1", UNITY_MCP_HTTP_HOST: "127.0.0.1", ...extraEnv }, windowsHide: true, stdio: ["ignore", "pipe", "pipe"] },
			);
			let stderr = "";
			child.stderr.on("data", (d) => (stderr += d));
			child.on("close", (code) => resolve({ code, stderr }));
		});
	try {
		const direct = await run({});
		const lines = direct.stderr.split(/\r?\n/).filter((l) => l.startsWith(diag.STARTUP_FAILURE_PREFIX));
		assert.equal(direct.code, 80, direct.stderr);
		assert.equal(lines.length, 1, direct.stderr);
		assert.match(lines[0], new RegExp(`class=server-crash code=EADDRINUSE exit=80 transmitted=false detail="[^"]*EADDRINUSE[^"]*127\\.0\\.0\\.1:${port}`));

		const underLauncher = await run({ [diag.LAUNCHER_ENV]: "12345" });
		assert.equal(underLauncher.code, 80, underLauncher.stderr);
		assert.ok(!underLauncher.stderr.includes(diag.STARTUP_FAILURE_PREFIX), "the launcher writes the line");
		assert.match(underLauncher.stderr, /\[unity-mcp\] Fatal error: .*EADDRINUSE/);
	} finally {
		blocker.close();
	}
});
