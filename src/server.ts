#!/usr/bin/env node
/**
 * Unity MCP Server — entry point.
 *
 *   node bin/launch.cjs                 stdio (default): one client per process
 *   node bin/launch.cjs --http [port]   shared Streamable HTTP endpoint at
 *                                       http://127.0.0.1:<port>/mcp (default 8765)
 *
 * Both transports serve the same server core (server-core.ts): tools,
 * prompts, resources and the Unity bridge. Over HTTP every client gets its own
 * MCP session while all of them share ONE bridge connection to the editor.
 * HTTP settings (env): UNITY_MCP_HTTP=1, UNITY_MCP_HTTP_PORT, UNITY_MCP_HTTP_HOST,
 * UNITY_MCP_HTTP_TOKEN, UNITY_MCP_HTTP_ALLOWED_HOSTS, UNITY_MCP_HTTP_ALLOWED_ORIGINS,
 * UNITY_MCP_HTTP_MAX_SESSIONS, UNITY_MCP_HTTP_IDLE_TIMEOUT_MS,
 * UNITY_MCP_HTTP_MAX_BODY_BYTES — see http-server.ts.
 *
 * A start that fails before the transport is up ends in ONE bounded, redacted
 * stderr line and a per-class exit code (bin/startup-diagnostics.cjs):
 *   [unity-mcp] startup failed before RPC: class=dependencies-missing code=ERR_MODULE_NOT_FOUND exit=82 transmitted=false detail="…" hint="…"
 * Under bin/launch.cjs the launcher writes that line (it also knows what it
 * forwarded); this file then logs the error and exits with the class's code.
 * The server's modules are loaded with import() inside main() so a missing
 * or unreadable dependency reaches that handler instead of failing module
 * linking before any line here runs.
 *
 * Started directly (tsx's CLI + this file, no launcher), only failures from
 * here on are classified: tsx's own steps before this file runs — its temp
 * folder (86), IPC pipe (87), second node process (88), esbuild compiling
 * this file (84/85), the user-account lookup it names its folder with (89) —
 * still end in tsx's plain exit 1. bin/launch.cjs (or
 * `node bin/launch.cjs --preflight` first) covers those.
 */

import { createRequire } from "node:module";

const PORT = Number(process.env.UNITY_MCP_PORT) || 52719;
const HOST = process.env.UNITY_MCP_HOST || "127.0.0.1";

/** Set by bin/launch.cjs for this process only: processes this server starts must not inherit it. */
const LAUNCHER_ENV = "UNITY_MCP_LAUNCHER_PID";
const underLauncher = Boolean(process.env[LAUNCHER_ENV]);
delete process.env[LAUNCHER_ENV];
/**
 * The host's folder, which bin/launch.cjs hands over (it runs this server in
 * the package folder). Honoured only together with LAUNCHER_ENV, and removed
 * like it: an editor started by unity_open_project, its IDE and their MCP
 * servers or CLIs would otherwise inherit it and bind to this host's project.
 */
const LAUNCH_CWD_ENV = "UNITY_MCP_LAUNCH_CWD";
const launchCwd = underLauncher ? process.env[LAUNCH_CWD_ENV] : undefined;
delete process.env[LAUNCH_CWD_ENV];
/**
 * Set by bin/launch.cjs together with NODE_OPTIONS when it preloads
 * bin/userinfo-fallback.cjs for tsx (this process cannot look up its Windows
 * user account): the host's own NODE_OPTIONS as JSON, null
 * when it had none. Put back before anything runs, so nothing this server
 * starts (the Unity editor and its Package Manager, PowerShell, git) inherits
 * the preload.
 */
const HOST_NODE_OPTIONS_ENV = "UNITY_MCP_HOST_NODE_OPTIONS";
const hostNodeOptions = process.env[HOST_NODE_OPTIONS_ENV];
if (hostNodeOptions !== undefined) {
	let original: unknown = null;
	try {
		original = JSON.parse(hostNodeOptions);
	} catch {
		// not the launcher's: drop the preload all the same
	}
	if (typeof original === "string") process.env.NODE_OPTIONS = original;
	else delete process.env.NODE_OPTIONS;
	delete process.env[HOST_NODE_OPTIONS_ENV];
}

function log(msg: string): void {
	process.stderr.write(`[unity-mcp] ${msg}\n`);
}

interface StartupVerdict {
	class: string;
	code: string;
	exit: number;
	detail: string;
	hint: string;
}

interface StartupDiagnostics {
	classifyStartupFailure(input: { error?: unknown; stderr?: string }): StartupVerdict;
	formatStartupFailureLine(verdict: StartupVerdict, traffic: { transmitted: boolean }): string;
}

/** True once the transport accepts requests; a failure before that is a startup failure. */
let serving = false;

/** Reports a failed start (see the header) and exits; never returns. */
function failStartup(err: unknown): never {
	let diagnostics: StartupDiagnostics | null = null;
	try {
		diagnostics = createRequire(import.meta.url)("../bin/startup-diagnostics.cjs") as StartupDiagnostics;
	} catch {
		// the package itself is damaged; fall back to the plain error
	}
	if (!diagnostics) {
		log(`Fatal error: ${String(err)}`);
		process.exit(1);
	}
	const verdict = diagnostics.classifyStartupFailure({ error: err });
	if (underLauncher) log(`Fatal error: ${verdict.detail}`);
	// Nothing read a request yet: the stdio transport starts last.
	else process.stderr.write(`${diagnostics.formatStartupFailureLine(verdict, { transmitted: false })}\n`);
	process.exit(verdict.exit);
}

// Until the transport is up, an error thrown anywhere (a listener, a timer) is
// a startup failure too; afterwards Node's default handling applies again.
const onStartupError = (err: unknown): void => failStartup(err);
process.on("uncaughtException", onStartupError);
process.on("unhandledRejection", onStartupError);

function startupDone(): void {
	serving = true;
	process.off("uncaughtException", onStartupError);
	process.off("unhandledRejection", onStartupError);
}

async function main(): Promise<void> {
	// The static imports this replaces, loaded together: one after the other
	// measured ~70 ms slower to the first response (none of them has top-level
	// side effects, so the evaluation order does not matter).
	const [
		{ StdioServerTransport },
		{ parseDisabledUnityTools },
		{ describeHttpEndpoint, resolveHttpConfig, startHttpServer },
		{ probeUnityPresence },
		{ createUnityMcpCore },
		{ hostWorkingDirectory, isLoopbackHost, UnityBridge },
		{ shutdownWhenInputEnds },
		runningBuild,
	] = await Promise.all([
		import("@modelcontextprotocol/sdk/server/stdio.js"),
		import("./disabled-tools.js"),
		import("./http-server.js"),
		import("./editor-presence.js"),
		import("./server-core.js"),
		import("./unity-bridge.js"),
		import("./stdio-shutdown.js"),
		// What this process loads, recorded while the rest loads: unity_get_status and
		// unity_doctor compare it with the files on disk (an update needs a restart).
		import("./server-build.js").then(({ captureRunningBuild, recordRunningBuild }) => recordRunningBuild(captureRunningBuild())),
	]);
	// Hashed in the background; a rejection here must not count as a failed start.
	void import("./server-build.js").then(({ hashRunningBuild }) => hashRunningBuild(runningBuild)).catch(() => undefined);

	const http = resolveHttpConfig(process.argv.slice(2), process.env);
	if (http.enabled && "error" in http) {
		log(`HTTP transport not started: ${http.error}`);
		process.exit(2);
	}

	// bin/launch.cjs starts this server in its package folder only so that tsx reads the
	// package's own tsconfig, which it has done by now (once, when its loader started).
	// Everything else means the host's folder, as when hosts started tsx in it: a relative
	// projectPath ("." in a Codex chat), a relative UNITY_PROJECT_PATH or outputPath, and
	// the working directory of what this server starts.
	if (launchCwd) {
		const hostDirectory = hostWorkingDirectory({ [LAUNCH_CWD_ENV]: launchCwd });
		try {
			process.chdir(hostDirectory);
		} catch (err) {
			log(`Relative paths resolve against ${process.cwd()}: could not change to the host's folder ${hostDirectory} (${err instanceof Error ? err.message : String(err)}).`);
		}
	}

	const bridge = new UnityBridge({
		host: HOST,
		port: PORT,
		// The folder the host started us in (Codex: the chat's project, no roots), else our cwd.
		currentDirectory: hostWorkingDirectory({ [LAUNCH_CWD_ENV]: launchCwd }),
		// Lets a call fail at once with EDITOR_NOT_RUNNING instead of waiting out the
		// reload grace — only for a local editor found through its port file.
		...(!process.env.UNITY_MCP_PORT && isLoopbackHost(HOST) && { editorPresence: () => probeUnityPresence() }),
	});
	const core = createUnityMcpCore({
		bridge,
		version: runningBuild.version ?? createRequire(import.meta.url)("../package.json").version,
		disabledTools: parseDisabledUnityTools(process.env.UNITY_MCP_DISABLED_TOOLS),
		// Which tools tools/list advertises (core by default). Advertising only —
		// every tool stays callable; the denylist above is the only hard block.
		profileSpec: process.env.UNITY_MCP_PROFILE,
		log,
	});
	core.attachBridgeEvents();
	const executionRelay = process.env.UNITY_MCP_EXECUTION_RELAY === "1" && process.env.UNITY_MCP_EXECUTION_KEY_FILE;
	if ((process.env.UNITY_MCP_VERIFICATION_KEY_FILE || executionRelay) && !process.env.UNITY_MCP_PORT && isLoopbackHost(HOST)) {
		void import("./verification-relay.js").then(({ serveVerification }) =>
			serveVerification(bridge, parseDisabledUnityTools(process.env.UNITY_MCP_DISABLED_TOOLS))).catch(() => log("Local verification endpoint unavailable."));
	}
	bridge.connectInBackground();

	if (http.enabled) {
		const running = await startHttpServer(core, http.config, { log });
		startupDone();
		for (const line of describeHttpEndpoint(running.url, http.config)) log(line);
		log(`MCP server started over HTTP (Unity bridge: ${HOST}:${PORT}, tool profile: ${core.baseProfileName})`);
		let stopping = false;
		const stop = (signal: string) => {
			if (stopping) return;
			stopping = true;
			log(`${signal}: closing ${running.sessionCount()} HTTP session(s)…`);
			void running.close().finally(() => process.exit(0));
			setTimeout(() => process.exit(0), 3_000).unref();
		};
		for (const signal of ["SIGINT", "SIGTERM", "SIGHUP"] as const) {
			try {
				process.on(signal, () => stop(signal));
			} catch {
				// Not every signal exists on every platform.
			}
		}
		return;
	}

	const session = core.createSession({ id: "stdio", rootsOnInitialize: true, setProcessClientName: true });
	const transport = new StdioServerTransport();
	await session.server.connect(transport);
	// The client closing stdin is the stdio shutdown: exit once what it asked is answered,
	// instead of living on as an orphan that keeps dialling editors (stdio-shutdown.ts).
	shutdownWhenInputEnds(process.stdin, transport, () => {
		log("stdin closed by the client: shutting down.");
		setTimeout(() => process.exit(0), 2_000).unref();
		// The last answers may still sit in stdout's buffer (pipes are async on macOS).
		void session.server.close().catch(() => undefined).finally(() => process.stdout.write("", () => process.exit(0)));
	});
	startupDone();
	log(`MCP server started (Unity bridge: ${HOST}:${PORT}, tool profile: ${core.baseProfileName})`);
}

main().catch((err: unknown) => {
	if (!serving) failStartup(err);
	log(`Fatal error: ${String(err)}`);
	process.exit(1);
});
