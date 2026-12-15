#!/usr/bin/env node
/**
 * Dependency-free launcher for unity-mcp's out-of-band CLI (src/cli.ts).
 *
 *   node <pkg>/bin/cli.cjs <cli args>     e.g. node <pkg>/bin/cli.cjs editors
 *   node <pkg>/bin/cli.cjs --preflight    the CLI's startup requirements, as
 *                                         bin/launch.cjs --preflight checks the
 *                                         server's (JSON on stdout, nothing started)
 *
 * It runs `node <pkg>/node_modules/tsx/dist/cli.mjs <pkg>/src/cli.ts <args>`,
 * the direct-tsx form, in the caller's folder with stdin and stdout inherited:
 * the CLI's JSON on stdout, its stderr and its exit code (0 ok, 1 error,
 * 3 retryable, 4 accepted and still pending as a job: never re-send it) are
 * what the direct form gives. On top of that:
 *   - When this process cannot look up its Windows user account (os.userInfo(),
 *     which tsx names its temp folder with), tsx gets
 *     bin/userinfo-fallback.cjs preloaded and the CLI runs anyway; one stderr
 *     line says so. With no USERNAME to answer from, nothing is started and it
 *     ends with class user-info-unavailable (exit 89).
 *   - When the CLI dies before src/cli.ts runs (tsx's temp folder, IPC pipe or
 *     second node process, esbuild, a missing dependency), it ends with the
 *     same one stderr line as bin/launch.cjs, transmitted=false: nothing reached
 *     an editor or player. The exit code is the class's (80-90 for classified
 *     launcher failures, see launch.cjs); a hint's way around tsx's CLI runs
 *     src/cli.ts <args>, not the server.
 *   - Started as `node --preserve-symlinks --preserve-symlinks-main <pkg>/bin/cli.cjs`
 *     (for a process that may read the package but not a folder above it),
 *     it passes both flags on to tsx's process and, through tsx, to the node
 *     process that runs src/cli.ts. When it cannot load its own modules, it
 *     writes the same line itself: package-path-denied (90) for such a
 *     folder, else package-unreadable (83).
 *   - A stop it forwards (Ctrl+C) ends with 128 + the signal (130), as tsx's
 *     CLI does.
 * src/cli.ts writes CLI_STARTED_LINE first on stderr when CLI_LAUNCHER_ENV is
 * set; this launcher drops that line and from then on only relays.
 *
 * No `npm install` here, unlike launch.cjs: a missing dependency is reported.
 * Dependency-free CommonJS, like launch.cjs: no `??`, `?.` or "node:" prefix.
 */
"use strict";

const { spawn } = require("child_process");
const fs = require("fs");
const os = require("os");
const path = require("path");

const packageRoot = path.resolve(__dirname, "..");

/**
 * The startup-failure line for when this launcher cannot load its own modules,
 * so it cannot use startup-diagnostics.cjs: a short copy of its redact() and
 * formatStartupFailureLine() (a test keeps them equal). A permission error on
 * a folder on the path to the package means Node's real-path lookup was
 * refused there: package-path-denied. Anything else is package-unreadable.
 * The folder is on that path when it is above the package as written, or when
 * looking the package folder up the same way is refused there too: past a
 * link above it, Node names it under the link's target (startup-diagnostics.cjs's
 * onPackagePath()).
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
		? "Node must read every folder on the path to <pkg>, and this process may not read one: start with node --preserve-symlinks --preserve-symlinks-main <pkg>/bin/cli.cjs <args> (or both flags in NODE_OPTIONS for that process only), or allow reading those folders."
		: "The process cannot read the package folder: grant it read access to <pkg> (src and node_modules) or reinstall the package.";
	const exit = denied ? 90 : 83;
	const quote = (s) => `"${s.replace(/"/g, "'")}"`;
	const line = `[unity-mcp] startup failed before RPC: class=${denied ? "package-path-denied" : "package-unreadable"} code=${code} exit=${exit} transmitted=false detail=${quote(detail)} hint=${quote(hint)}`;
	process.stderr.write(`${line.length > 720 ? `${line.slice(0, 718)}…"` : line}\n`);
	process.exitCode = exit;
}

// Loading the siblings looks up their real path (each folder above them) unless node got --preserve-symlinks.
let diagnostics = null;
let launcher = null;
try {
	diagnostics = require("./startup-diagnostics.cjs");
	launcher = require("./launch.cjs");
} catch (err) {
	// Required by a test or another module: its own error, as before.
	if (require.main !== module) throw err;
	failLoadingSiblings(err);
}

const tsxCli = path.join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs");
const cliEntry = path.join(packageRoot, "src", "cli.ts");

/** Set for src/cli.ts, which removes it: write CLI_STARTED_LINE first on stderr. */
const CLI_LAUNCHER_ENV = "UNITY_MCP_CLI_LAUNCHER_PID";
/** What src/cli.ts writes first under this launcher; dropped from the relayed stderr. */
const CLI_STARTED_LINE = "[unity-mcp cli] started\n";

function log(message) {
	process.stderr.write(`[unity-mcp cli launcher] ${message}\n`);
}

/** A failure found before anything was started. */
function failBeforeStart(className, detail) {
	const cls = diagnostics.STARTUP_CLASSES[className];
	launcher.failStartup(
		{ class: className, code: "-", exit: cls.exit, detail: diagnostics.redact(detail, { packageRoot }), hint: diagnostics.redact(cls.hint, { packageRoot }, 260) },
		{ transmitted: false },
	);
}

/**
 * Relays a byte stream minus the first occurrence of `line`. Until that has
 * passed, everything but the last (line length - 1) bytes goes through at once,
 * so a line split across chunks is still found and other output never waits.
 */
class LineDropper {
	constructor(line, write) {
		this.line = Buffer.from(line);
		this.write = write;
		this.seen = false;
		this.held = Buffer.alloc(0);
	}

	push(chunk) {
		if (this.seen) {
			this.write(chunk);
			return;
		}
		const data = Buffer.concat([this.held, chunk]);
		const at = data.indexOf(this.line);
		if (at >= 0) {
			this.seen = true;
			this.held = Buffer.alloc(0);
			const rest = Buffer.concat([data.subarray(0, at), data.subarray(at + this.line.length)]);
			if (rest.length > 0) this.write(rest);
			return;
		}
		const keep = Math.min(data.length, this.line.length - 1);
		if (data.length > keep) this.write(data.subarray(0, data.length - keep));
		this.held = data.subarray(data.length - keep);
	}

	end() {
		if (this.held.length > 0) this.write(this.held);
		this.held = Buffer.alloc(0);
	}
}

function main() {
	const args = process.argv.slice(2);
	// Only as the first argument. Anywhere else it is passed on, and src/cli.ts refuses it before any command runs.
	if (args[0] === "--preflight") {
		launcher.preflightMain({ entry: "cli", log });
		return;
	}
	const versionProblem = diagnostics.nodeVersionProblem(process.version);
	if (versionProblem) {
		log(versionProblem);
		failBeforeStart("node-too-old", versionProblem);
		return;
	}
	// tsx dies as it loads when it cannot look up the Windows user account: preload the fallback, or stop here.
	const userInfo = diagnostics.userInfoLaunchPlan({ packageRoot });
	if (userInfo.state === "unavailable") {
		launcher.failStartup(userInfo.verdict, { transmitted: false });
		return;
	}
	if (userInfo.state === "fallback") log(userInfo.notice);
	// The hints' way around tsx's CLI runs src/cli.ts, and none is offered where tsx's loader would die in the lookup too.
	const hintContext = { entry: "cli", userInfoRefused: userInfo.state === "fallback" };

	const problem = diagnostics.runtimeDependencyProblem(packageRoot);
	if (problem) {
		failBeforeStart(problem.class, problem.detail);
		return;
	}

	// Until src/cli.ts runs, a bounded stderr tail is kept for the classifier.
	const watch = new diagnostics.StartupWatch();
	const relay = new LineDropper(CLI_STARTED_LINE, (bytes) => process.stderr.write(bytes));
	// --preserve-symlinks(-main) given to this process: once for tsx's own process, and once after
	// tsx's CLI, which passes node flags before the script on to the node process it starts.
	const flags = diagnostics.preservedSymlinkFlags(process.execArgv);
	let child;
	try {
		// The caller's folder, like the direct form: --project ., the project around it, skill install.
		child = spawn(process.execPath, flags.concat([tsxCli], flags, [cliEntry], args), {
			env: Object.assign({}, userInfo.state === "fallback" ? userInfo.env : process.env, { [CLI_LAUNCHER_ENV]: String(process.pid) }),
			stdio: ["inherit", "inherit", "pipe"],
			windowsHide: true,
		});
	} catch (err) {
		// EPERM and friends are thrown, not emitted.
		launcher.failStartup(
			diagnostics.classifyStartupFailure({ stderr: `spawn node ${err && err.code}\n${err && err.stack}`, packageRoot, entry: hintContext.entry, userInfoRefused: hintContext.userInfoRefused }),
			{ transmitted: false },
		);
		return;
	}

	process.stderr.on("error", () => {
		// Our stderr is gone: writes are dropped, the child's stderr is still drained.
	});
	child.stderr.on("data", (chunk) => {
		if (!relay.seen) watch.noteStderr(chunk);
		relay.push(chunk);
		if (relay.seen && !watch.ready) watch.markReady();
	});

	// Forward termination; whatever the CLI exits with after that is a requested stop.
	let stopRequested = false;
	const forward = (signal) => {
		stopRequested = true;
		if (!child.killed) child.kill(signal);
	};
	for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"]) {
		try {
			process.on(signal, () => forward(signal));
		} catch (e) {
			// Not every signal exists on every platform.
		}
	}

	let finished = false;
	const finish = (code, signal) => {
		if (finished) return;
		finished = true;
		relay.end();
		if (signal && stopRequested) {
			// A stop this launcher forwarded (Ctrl+C): 128 + the signal, what tsx's CLI exits with
			// (130). A re-raise would reach our own handler (POSIX) or end in exit 1 (Windows).
			launcher.exitWhenFlushed(128 + (os.constants.signals[signal] || 0));
			return;
		}
		if (signal) {
			// Re-raise so the caller sees the same termination reason.
			try {
				process.kill(process.pid, signal);
				return;
			} catch (e) {
				// Fall through to a plain exit code.
			}
		}
		if (!relay.seen && !stopRequested && launcher.isStartupFailureExit(code)) {
			launcher.classifyEarlyExit(watch, code, (verdict) => launcher.failStartup(verdict, { transmitted: false }), hintContext);
			return;
		}
		launcher.exitWhenFlushed(code === null ? 1 : code);
	};

	child.on("error", (err) => {
		if (child.pid !== undefined) {
			log(`CLI process error: ${err.message}`);
			return;
		}
		// The CLI's node process could not be started at all (spawn EACCES/ENOENT...).
		finished = true;
		const verdict = diagnostics.classifyStartupFailure({ stderr: `spawn ${process.execPath} ${err.code}\n${err.message}`, packageRoot, entry: hintContext.entry, userInfoRefused: hintContext.userInfoRefused });
		const denied = diagnostics.STARTUP_CLASSES["node-spawn-denied"];
		launcher.failStartup(
			verdict.class === "server-crash"
				? Object.assign({}, verdict, { class: "node-spawn-denied", exit: denied.exit, hint: diagnostics.redact(diagnostics.startupHint("node-spawn-denied", hintContext), { packageRoot }, 260) })
				: verdict,
			{ transmitted: false },
		);
	});
	// Exit once the CLI's stderr is fully relayed ("close"), but never hang on a
	// process it started that kept a copy of that stderr open.
	let exitTimer = null;
	child.on("exit", (code, signal) => {
		exitTimer = setTimeout(() => finish(code, signal), 2000);
	});
	child.on("close", (code, signal) => {
		if (exitTimer) clearTimeout(exitTimer);
		finish(code, signal);
	});
}

module.exports = { CLI_LAUNCHER_ENV, CLI_STARTED_LINE, LineDropper };

// Only when run as the entry point, and only with both modules loaded; tests require() this file for the helpers.
if (require.main === module && diagnostics && launcher) main();
