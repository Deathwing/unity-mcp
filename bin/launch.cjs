#!/usr/bin/env node
/**
 * Dependency-free launcher for unity-mcp.
 *
 * Claude Code's plugin system clones this package straight out of git, so
 * node_modules does not exist on first run. This script installs the
 * dependencies once, then starts the real server (tsx + src/server.ts) and
 * relays its stdio, so stdin/stdout stay the MCP transport.
 *
 * Invariants:
 *   - NEVER write anything of our own to stdout while a server runs. It is the
 *     MCP channel; a single stray byte breaks the JSON-RPC framing. Only the
 *     server's bytes go there; everything human-facing goes to stderr.
 *     (--preflight starts no server and prints its JSON report on stdout.)
 *   - No dependencies. This file runs before `npm install` has happened.
 *   - CommonJS, because package.json says "type": "module" and .cjs is the
 *     only extension that opts out without needing a loader.
 *
 * Invoked as: node ${CLAUDE_PLUGIN_ROOT}/bin/launch.cjs   (see ../.claude-plugin/plugin.json)
 * Also works by hand from any cwd: node path/to/unity-mcp/bin/launch.cjs
 * Shared HTTP endpoint instead of stdio: node path/to/unity-mcp/bin/launch.cjs --http [port]
 * Startup requirements check (JSON on stdout, nothing started or installed):
 *   node path/to/unity-mcp/bin/launch.cjs --preflight
 *
 * When the server process stops before its first JSON-RPC response, the
 * launcher writes ONE classified line to stderr (the server's own stderr, not
 * redacted, is still relayed above it; grep for the prefix),
 *   [unity-mcp] startup failed before RPC: class=<class> code=<code> exit=<n> transmitted=<bool> requests=<n> toolCalls=<n> detail="…" hint="…"
 * — unless it was stopped: after a signal the launcher forwarded, or with exit
 * 129, 130 or 143 (128 + SIGHUP, SIGINT, SIGTERM sent to tsx or the server
 * directly), the exit code passes through unclassified; any other 128+signal
 * (SIGKILL from an OOM killer or sandbox, SIGSEGV, SIGABRT…) is a failed start,
 * with code=SIG<name> —
 * and exits with that class's code (startup-diagnostics.cjs: 80 server-crash,
 * 81 node-too-old, 82 dependencies-missing, 83 package-unreadable,
 * 84 esbuild-missing, 85 esbuild-spawn-denied, 86 temp-not-writable,
 * 87 ipc-pipe-denied, 88 node-spawn-denied, 89 user-info-unavailable,
 * 90 package-path-denied).
 * transmitted says whether any JSON-RPC request had been forwarded to the
 * server process. To know that, and when the first response came, stdio mode
 * relays stdin/stdout through this process (stdout carries only the server's
 * own bytes); the watching stops at the first response.
 *
 * On Windows tsx names its temp folder with os.userInfo(), a user-account
 * lookup a restricted sandbox may refuse. When it fails here,
 * tsx's processes get bin/userinfo-fallback.cjs preloaded through NODE_OPTIONS
 * (it answers from USERNAME; server.ts puts NODE_OPTIONS back for what it
 * starts) and one stderr line says so; with no USERNAME either, the start ends
 * at once with class user-info-unavailable. bin/cli.cjs does the same for the
 * out-of-band CLI.
 *
 * Node looks up the real path of every file it loads, reading the attributes
 * of each folder above it. A sandbox that may read the package but not a
 * folder above it stops Node before this file runs, unless node gets
 * --preserve-symlinks --preserve-symlinks-main. This launcher passes the flags
 * it got on to tsx's process and, through tsx, to the server's node process.
 * When it cannot load its own modules, it writes the line itself with
 * requests=0 toolCalls=0: package-path-denied for such a folder, else
 * package-unreadable. bin/cli.cjs does the same.
 */
"use strict";

const { spawn, spawnSync } = require("child_process");
const fs = require("fs");
const os = require("os");
const path = require("path");

const packageRoot = path.resolve(__dirname, "..");

/**
 * The startup-failure line for when this launcher cannot load
 * startup-diagnostics.cjs: a short copy of its redact() and
 * formatStartupFailureLine() (a test keeps them equal), as bin/cli.cjs has. A
 * permission error on a folder on the path to the package means Node's
 * real-path lookup was refused there: package-path-denied. Anything else is
 * package-unreadable. The folder is on that path when it is above the package
 * as written, or when looking the package folder up the same way is refused
 * there too: past a link above it, Node names it under the link's target
 * (startup-diagnostics.cjs's onPackagePath()).
 */
function failLoadingSiblings(err) {
	const win = process.platform === "win32";
	const norm = (p) => (win ? p.toLowerCase() : p).replace(/^\\\\\?\\/, "").replace(/\\/g, "/").replace(/\/+$/, "");
	const code = err && /^[A-Z][A-Z0-9_]*$/.test(String(err.code)) ? String(err.code) : "-";
	const onPackagePath = (at) => {
		const root = `${norm(packageRoot)}/`;
		if (root.indexOf(`${norm(at)}/`) === 0) return true;
		if (`${norm(at)}/`.indexOf(root) === 0) return false;
		try {
			fs.realpathSync(packageRoot);
			return false;
		} catch (e) {
			return Boolean(e) && (e.code === "EPERM" || e.code === "EACCES") && typeof e.path === "string" && norm(e.path) === norm(at);
		}
	};
	const onPath = err && typeof err.path === "string" && err.path !== "" && onPackagePath(err.path);
	const denied = onPath && (code === "EPERM" || code === "EACCES");
	let home = "";
	try {
		home = os.homedir();
	} catch (e) {
		// no home folder to shorten
	}
	const pairs = [];
	for (const [p, label] of [[packageRoot, "<pkg>"], [os.tmpdir(), "%TEMP%"], [home, "~"]]) {
		if (p && p.length > 2) for (const v of [p, p.replace(/\\/g, "/"), p.replace(/\//g, "\\")]) pairs.push([v, label]);
	}
	pairs.sort((a, b) => b[0].length - a[0].length);
	let detail = `${(err && err.name) || "Error"}: ${err && err.message !== undefined ? err.message : String(err)}`;
	for (const [v, label] of pairs) detail = detail.replace(new RegExp(v.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"), win ? "gi" : "g"), label);
	// eslint-disable-next-line no-control-regex
	detail = detail.replace(/[\u0000-\u001f\u007f]+/g, " ").replace(/\s+/g, " ").trim();
	if (detail.length > 240) detail = `${detail.slice(0, 239)}…`;
	const hint = denied
		? "Node must read every folder on the path to <pkg>, and this process may not read one: start with node --preserve-symlinks --preserve-symlinks-main <pkg>/bin/launch.cjs (or both flags in NODE_OPTIONS for that process only), or allow reading those folders."
		: "The process cannot read the package folder: grant it read access to <pkg> (src and node_modules) or reinstall the package.";
	const exit = denied ? 90 : 83;
	const quote = (s) => `"${s.replace(/"/g, "'")}"`;
	const line = `[unity-mcp] startup failed before RPC: class=${denied ? "package-path-denied" : "package-unreadable"} code=${code} exit=${exit} transmitted=false requests=0 toolCalls=0 detail=${quote(detail)} hint=${quote(hint)}`;
	process.stderr.write(`${line.length > 720 ? `${line.slice(0, 718)}…"` : line}\n`);
	process.exitCode = exit;
}

// Loading it looks up its real path (each folder above it) unless node got --preserve-symlinks.
let diagnostics = null;
try {
	diagnostics = require("./startup-diagnostics.cjs");
} catch (err) {
	// Required by bin/cli.cjs or a test: the caller reports it.
	if (require.main !== module) throw err;
	failLoadingSiblings(err);
}

const tsxCli = path.join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs");
const serverEntry = path.join(packageRoot, "src", "server.ts");

function log(message) {
	process.stderr.write(`[unity-mcp launcher] ${message}\n`);
}

/** Exits once stdout and stderr have taken everything written so far (pipes are async on macOS). */
function exitWhenFlushed(code) {
	let pending = 2;
	const exit = () => process.exit(code);
	const flushed = () => {
		if (--pending === 0) exit();
	};
	setTimeout(exit, 1000);
	for (const stream of [process.stdout, process.stderr]) {
		try {
			stream.write("", flushed);
		} catch {
			flushed();
		}
	}
}

/** Writes the one startup-failure line for `verdict` and exits with its code. */
function failStartup(verdict, traffic) {
	process.stderr.write(`${diagnostics.formatStartupFailureLine(verdict, traffic)}\n`);
	exitWhenFlushed(verdict.exit);
}

/** Mirrors resolveHttpConfig (src/http-server.ts): --stdio wins, else --http[=port] or UNITY_MCP_HTTP. */
function isHttpMode(args, env) {
	if (args.includes("--stdio")) return false;
	if (args.some((arg) => arg === "--http" || arg.startsWith("--http="))) return true;
	return env.UNITY_MCP_HTTP !== undefined && /^(1|true|yes|on)$/i.test(env.UNITY_MCP_HTTP.trim());
}

/** A failure the launcher found itself, before any request was read. */
function failBeforeServer(className, detail) {
	const cls = diagnostics.STARTUP_CLASSES[className];
	failStartup(
		{ class: className, code: "-", exit: cls.exit, detail: diagnostics.redact(detail, { packageRoot }), hint: diagnostics.redact(cls.hint, { packageRoot }, 260) },
		{ transmitted: false, requests: 0, toolCalls: 0 },
	);
}

function installDependencies() {
	log(`installing dependencies in ${packageRoot} (output on stderr)...`);

	// `--include=dev` on purpose: tsx is a devDependency in package.json but it
	// is the runtime here (there is no build step; the server runs from .ts).
	// Installing from the committed package-lock.json with dev included keeps
	// the exact pinned versions, whereas `npm install tsx` after an
	// `--omit=dev` install would rewrite package.json and drift from the lock.
	// NODE_ENV=production or npm_config_production in the user's shell would
	// otherwise silently drop dev deps, hence the explicit flag.
	const args = ["install", "--include=dev", "--no-audit", "--no-fund", "--loglevel=error"];
	const result = spawnSync("npm", args, {
		cwd: packageRoot,
		env: process.env,
		// stdout is the MCP channel: npm must never touch it.
		stdio: ["ignore", process.stderr, process.stderr],
		// npm is npm.cmd on Windows, which Node refuses to spawn without a shell.
		shell: process.platform === "win32",
	});

	if (result.error) {
		log(`could not run npm: ${result.error.message}`);
		return false;
	}
	if (result.status !== 0) {
		log(`npm install exited with code ${result.status}`);
		return false;
	}
	const remaining = diagnostics.runtimeDependencyProblem(packageRoot);
	if (remaining) {
		log(`npm install finished but the dependency check failed: ${remaining.detail}`);
		return false;
	}
	log("dependencies installed");
	return true;
}

const { MIN_NODE_MAJOR, nodeVersionProblem } = diagnostics || {};

/**
 * Stop signals: tsx's CLI exits with 128 + the signal when one stopped the
 * server — SIGHUP 129, SIGINT 130 (Ctrl+C), SIGTERM 143 — a stop, not a failed
 * start. Other signals (SIGKILL 137, SIGSEGV 139, SIGABRT 134 — also Node's
 * own fatal-error exit, a heap OOM, on Windows —, SIGSYS 159) kill a start.
 */
const STOP_EXITS = [129, 130, 143];

/** Exit codes passed through untouched: 0, 2 (invalid --http settings, already explained) and the stop signals' 128+n. */
function isStartupFailureExit(code) {
	return typeof code === "number" && code !== 0 && code !== 2 && STOP_EXITS.indexOf(code) < 0;
}

/** The POSIX numbers, the same everywhere (Node exits 134 for its own abort on Windows too, where SIGABRT is 22). */
const PORTABLE_SIGNALS = { 1: "SIGHUP", 2: "SIGINT", 3: "SIGQUIT", 6: "SIGABRT", 9: "SIGKILL", 11: "SIGSEGV", 13: "SIGPIPE", 14: "SIGALRM", 15: "SIGTERM" };

/** SIG<name> for an exit of 128 + a signal number, else null. */
function signalOfExit(code) {
	if (typeof code !== "number" || code <= 128 || code >= 160) return null;
	const n = code - 128;
	if (PORTABLE_SIGNALS[n]) return PORTABLE_SIGNALS[n];
	const signals = os.constants.signals;
	for (const name of Object.keys(signals)) {
		if (signals[name] === n) return name;
	}
	return null;
}

/**
 * Classifies a server child that stopped before its first response: from the
 * exit code when server.ts already classified it, else from its stderr tail,
 * and when that names nothing specific, from a preflight of this machine.
 * hintContext: { entry?: "server" | "cli", userInfoRefused?: boolean }, what
 * the hints' way around tsx's CLI runs and whether it can (startupHint).
 */
function classifyEarlyExit(watch, exitCode, finished, hintContext) {
	const context = hintContext || {};
	const verdict = diagnostics.classifyStartupFailure({ stderr: watch.tail, exitCode, packageRoot, entry: context.entry, userInfoRefused: context.userInfoRefused });
	// Killed by a signal: the code names it when the output names nothing more specific.
	const signal = signalOfExit(exitCode);
	const done = (v) => finished(signal && v.code === "-" ? Object.assign({}, v, { code: signal }) : v);
	if (verdict.class !== "server-crash" || diagnostics.classForExit(exitCode)) {
		done(verdict);
		return;
	}
	diagnostics.runPreflight({ packageRoot, timeoutMs: 3000, entry: context.entry }).then(
		(report) => {
			const failed = report.checks.filter((c) => c.required && !c.ok)[0];
			if (!failed) return done(verdict);
			done(Object.assign({}, verdict, {
				class: failed.class,
				code: failed.code || verdict.code,
				exit: diagnostics.STARTUP_CLASSES[failed.class].exit,
				detail: diagnostics.redact(`${verdict.detail === "no error output" ? "" : `${verdict.detail} | `}preflight ${failed.name}: ${failed.detail}`, { packageRoot }),
				hint: failed.hint || verdict.hint,
			}));
		},
		() => done(verdict),
	);
}

/**
 * --preflight: the JSON report on stdout, one summary line on stderr, and the
 * first failure's exit code. options: { entry?: "server" (default) | "cli",
 * the entry whose start it checks; log?: the stderr writer }. bin/cli.cjs
 * runs it with entry "cli".
 */
function preflightMain(options) {
	const o = options || {};
	const write = o.log || log;
	diagnostics.runPreflight({ packageRoot, entry: o.entry }).then((report) => {
		const failed = report.checks.filter((c) => !c.ok);
		write(`preflight: ${report.ok ? "ok" : `FAILED (${failed.filter((c) => c.required).map((c) => c.name).join(", ")})`}` +
			`${failed.some((c) => !c.required) ? `; warnings: ${failed.filter((c) => !c.required).map((c) => c.name).join(", ")}` : ""}`);
		process.stdout.write(`${JSON.stringify(report, null, 2)}\n`, () => process.exit(report.exit));
	});
}

function main() {
	const args = process.argv.slice(2);
	if (args.includes("--preflight")) {
		preflightMain();
		return;
	}

	// Fail with one clear line instead of an obscure module error deep in a
	// dependency (or a half-working server) on an unsupported Node.
	const versionProblem = nodeVersionProblem(process.version);
	if (versionProblem) {
		log(versionProblem);
		failBeforeServer("node-too-old", versionProblem);
		return;
	}
	// tsx dies as it loads when it cannot look up the Windows user account: preload the fallback, or stop
	// here, before a first run's npm install (npm gets the untouched environment; only tsx gets the plan's).
	const userInfo = diagnostics.userInfoLaunchPlan({ packageRoot });
	if (userInfo.state === "unavailable") {
		failStartup(userInfo.verdict, { transmitted: false, requests: 0, toolCalls: 0 });
		return;
	}
	if (userInfo.state === "fallback") log(userInfo.notice);
	const hintContext = { entry: "server", userInfoRefused: userInfo.state === "fallback" };
	const problem = diagnostics.runtimeDependencyProblem(packageRoot);
	if (problem && problem.class !== "dependencies-missing") {
		failBeforeServer(problem.class, problem.detail);
		return;
	}
	if (problem && !installDependencies()) {
		log(`fix: cd "${packageRoot}" && npm install --include=dev`);
		failBeforeServer("dependencies-missing", `${problem.detail}, and npm install did not succeed`);
		return;
	}

	// --http serves over its own socket: stdin/stdout stay the host's, as before,
	// and readiness is the server's "MCP server started" line on stderr.
	const httpMode = isHttpMode(args, process.env);
	const watch = new diagnostics.StartupWatch({ readyOnStderr: httpMode });

	// process.execPath + tsx's own CLI entry: no shell, no .cmd shim, no PATH
	// lookup, identical on every platform. process.env passes through (plus
	// LAUNCHER_ENV, which tells server.ts the launcher reports startup failures)
	// so UNITY_PROJECT_PATH, UNITY_MCP_DISABLED_TOOLS etc. reach the server.
	// The server starts in packageRoot (tsx reads its tsconfig there), so the
	// host's folder goes along as UNITY_MCP_LAUNCH_CWD: the Unity project a
	// Codex chat runs in, which offers no MCP roots. server.ts
	// then changes into it, so relative paths mean the host's folder again.
	// Arguments pass through, so `node bin/launch.cjs --http [port]` starts the
	// shared HTTP endpoint instead of stdio (see src/http-server.ts).
	// Read before the spawn's try: a deleted cwd makes process.cwd() throw (POSIX), and that is no failed spawn.
	// Not over --http: a shared endpoint serves every session's own roots, not the launching terminal's folder.
	let hostCwd;
	if (!httpMode) {
		try {
			hostCwd = process.cwd();
		} catch (e) {
			// the host's folder is gone: the server is bound by roots or the first editor instead
		}
	}
	// --preserve-symlinks(-main) given to this process: once for tsx's own process, and once after
	// tsx's CLI, which passes node flags before the script on to the node process it starts.
	const flags = diagnostics.preservedSymlinkFlags(process.execArgv);
	let child;
	try {
		child = spawn(process.execPath, [...flags, tsxCli, ...flags, serverEntry, ...args], {
			cwd: packageRoot,
			env: Object.assign({}, userInfo.state === "fallback" ? userInfo.env : process.env, { [diagnostics.LAUNCHER_ENV]: String(process.pid) }, hostCwd ? { UNITY_MCP_LAUNCH_CWD: hostCwd } : {}),
			stdio: httpMode ? ["inherit", "inherit", "pipe"] : ["pipe", "pipe", "pipe"],
			windowsHide: true,
		});
	} catch (err) {
		// EPERM and friends are thrown, not emitted.
		failStartup(diagnostics.classifyStartupFailure({ stderr: `spawn node ${err && err.code}\n${err && err.stack}`, packageRoot, entry: hintContext.entry, userInfoRefused: hintContext.userInfoRefused }), {
			transmitted: false,
			requests: 0,
			toolCalls: 0,
		});
		return;
	}

	// stderr: relayed as is; a bounded tail is kept until the server is ready.
	// If our stderr breaks, keep draining the child's so it never blocks on it.
	process.stderr.on("error", () => {
		child.stderr.unpipe(process.stderr);
		child.stderr.resume();
	});
	child.stderr.pipe(process.stderr);
	const onStderr = (chunk) => {
		watch.noteStderr(chunk);
		if (watch.ready) child.stderr.removeListener("data", onStderr);
	};
	child.stderr.on("data", onStderr);

	if (!httpMode) {
		// stdout: only the server's bytes, relayed. Its first byte is the first
		// JSON-RPC response — the end of "startup".
		child.stdout.once("data", (chunk) => watch.noteStdout(chunk));
		child.stdout.pipe(process.stdout);
		// A client that went away: let the server see the broken pipe as before.
		process.stdout.on("error", () => {
			child.stdout.unpipe(process.stdout);
			child.stdout.destroy();
		});
		// stdin: relayed; requests are counted until the first response.
		const onStdin = (chunk) => {
			watch.noteStdin(chunk);
			if (watch.ready) process.stdin.removeListener("data", onStdin);
		};
		process.stdin.on("data", onStdin);
		process.stdin.pipe(child.stdin);
		child.stdin.on("error", () => {
			// The server is gone; its exit is reported below.
		});
	}

	// Forward termination so the host closing us also closes the server. Whatever
	// the server exits with after that is a requested stop, never classified as a
	// failed start (and no preflight runs during a shutdown).
	let stopRequested = false;
	const forward = (signal) => {
		stopRequested = true;
		if (!child.killed) child.kill(signal);
	};
	for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) {
		try {
			process.on(signal, () => forward(signal));
		} catch {
			// Not every signal exists on every platform.
		}
	}

	let finished = false;
	const finish = (code, signal) => {
		if (finished) return;
		finished = true;
		if (signal) {
			// Re-raise so the parent sees the same termination reason.
			try {
				process.kill(process.pid, signal);
				return;
			} catch {
				// Fall through to a plain exit code.
			}
		}
		if (!watch.ready && !stopRequested && isStartupFailureExit(code)) {
			classifyEarlyExit(watch, code, (verdict) => {
				// server.ts may have written its own line when it did not see LAUNCHER_ENV.
				if (watch.tail.indexOf(diagnostics.STARTUP_FAILURE_PREFIX) >= 0) exitWhenFlushed(verdict.exit);
				else failStartup(verdict, { transmitted: watch.transmitted, requests: watch.requests, toolCalls: watch.toolCalls });
			}, hintContext);
			return;
		}
		exitWhenFlushed(code === null ? 1 : code);
	};

	child.on("error", (err) => {
		if (child.pid !== undefined) {
			// A running server (a failed kill, say): its exit is reported as usual.
			log(`server process error: ${err.message}`);
			return;
		}
		// The server process could not be started at all (spawn EACCES/ENOENT...):
		// no request can have reached it.
		finished = true;
		const verdict = diagnostics.classifyStartupFailure({ stderr: `spawn ${process.execPath} ${err.code}\n${err.message}`, packageRoot, entry: hintContext.entry, userInfoRefused: hintContext.userInfoRefused });
		const denied = diagnostics.STARTUP_CLASSES["node-spawn-denied"];
		failStartup(
			verdict.class === "server-crash"
				? Object.assign({}, verdict, { class: "node-spawn-denied", exit: denied.exit, hint: diagnostics.redact(diagnostics.startupHint("node-spawn-denied", hintContext), { packageRoot }, 260) })
				: verdict,
			{ transmitted: false, requests: 0, toolCalls: 0 },
		);
	});
	// Exit once the server's output is fully relayed ("close"), but never hang
	// on a grandchild that kept a copy of its stdio open.
	let exitTimer = null;
	child.on("exit", (code, signal) => {
		exitTimer = setTimeout(() => finish(code, signal), 2000);
	});
	child.on("close", (code, signal) => {
		if (exitTimer) clearTimeout(exitTimer);
		finish(code, signal);
	});
}

// bin/cli.cjs reuses the exit and classification helpers.
module.exports = { nodeVersionProblem, MIN_NODE_MAJOR, isHttpMode, isStartupFailureExit, signalOfExit, classifyEarlyExit, exitWhenFlushed, failStartup, preflightMain };

// Only when run as the entry point, and only with its modules loaded; tests require() this file for the helpers.
if (require.main === module && diagnostics) main();
