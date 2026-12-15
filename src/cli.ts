#!/usr/bin/env node
/**
 * Unity MCP — Out-of-band CLI
 *
 * A last-resort interface that talks to the Unity Editor WITHOUT going through
 * MCP at all. MCP clients own their tool lists: they cache, truncate, virtualise
 * and disable tools, and when that goes wrong an agent can lose access to every
 * unity_* tool mid-session with no in-protocol way to recover.
 *
 * This CLI shares the exact same bridge and local-tool implementations as the
 * MCP server, so anything the server can do is reachable from a terminal:
 *
 *   node bin/cli.cjs list [--tools <name,name>] [--filter <text>] [--schemas]
 *   node bin/cli.cjs call <tool> ['<json>' | @<file> | -] [--job-wait <ms>]
 *   node bin/cli.cjs doctor
 *
 * bin/cli.cjs runs this file through tsx, as `npx tsx src/cli.ts` does, and
 * adds what tsx alone lacks: a fallback when the process cannot look up its
 * Windows user account, and one classified stderr line with
 * a per-class exit code (80-90) when the CLI dies before this file runs.
 *
 * Exit codes:
 *   0  success
 *   1  error
 *   3  the error is retryable (the editor was busy / reconnecting): the same
 *      call can succeed later, so scripts can retry only what can succeed
 *   4  Unity accepted the call and still holds it as a job: never re-send it;
 *      wait for it with `call unity_job '{"action":"wait","jobId":"<id>"}'`
 *      (in Windows PowerShell 5.1, pipe that JSON to `call unity_job -`)
 *   80-90  bin/cli.cjs: the CLI did not start (one classified stderr line);
 *      `node bin/cli.cjs --preflight` checks the startup requirements
 *
 * When a call has waited about 15 s in Unity's queue behind other work,
 * Unity turns it into a job (EDITOR_BUSY with a jobId). `call` then waits for
 * that job on the same editor, up to --job-wait ms (default 10 min), and
 * prints the tool's own answer with followedJob; it never sends the call
 * again. --job-wait 0 skips only that wait: call exits 4 once Unity answers.
 */

import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import { createLocalToolRegistry, installSkillForHost, pipelineDepsFor } from "./local-tools.js";
import { listPipelineCatalog } from "./pipeline-tool.js";
import {
	CLI_COMMAND,
	CLI_JOB_WAIT_DEFAULT_MS,
	cliExitCode,
	cliHint,
	cliVerificationParams,
	ctrlZLineOffset,
	disabledToolText,
	expandHomePath,
	followableHeldJob,
	followStartLine,
	jobStateOfProgress,
	localToolBridgeWaitMs,
	mcpOnlyToolMessage,
	misplacedPreflightMessage,
	POWERSHELL_UTF8_LINE,
	renderCliResult,
	renderFollowedJob,
	resolveCallRequest,
	takeJobWaitFlag,
	takeProjectFlag,
	UNITY_BUSY_CHECK_MS,
	UNITY_QUEUED_JOB_AFTER_MS,
	withCliJobHint,
} from "./cli-support.js";
import { canonicalUnityToolName, isUnityToolDisabled, parseDisabledUnityTools, UNITY_TOOL_PREFIX, withBatchDenylist } from "./disabled-tools.js";
import { probeUnityPresence } from "./editor-presence.js";
import { errorEnvelope } from "./error-envelope.js";
import { getHostTarget, HOST_IDS, renderHostSkillFile, resolveHostAlias, type HostId } from "./hosts.js";
import { queryCatalog, tagsForLocalTool } from "./tool-catalog.js";
import { withJobContract } from "./job-state.js";
import { JOB_WAIT_MAX_MS, JOB_WAIT_MIN_MS, type JobWaitProgress } from "./job-wait.js";
import { findUnityProjectRoot, isDetachRequest, isLoopbackHost, scanPortFiles, scanPortFilesDetailed, selectPortFileCandidate, UnityBridge, withRoutedTo } from "./unity-bridge.js";

/**
 * Set by bin/cli.cjs for this process only. CLI_STARTED_LINE, written first on
 * stderr, tells it that cli.ts runs (it drops the line): a failure before it is
 * classified as a start that sent nothing (startup-diagnostics.cjs), anything
 * after it passes through as is. Processes this CLI starts must not inherit it.
 */
const CLI_LAUNCHER_ENV = "UNITY_MCP_CLI_LAUNCHER_PID";
const CLI_STARTED_LINE = "[unity-mcp cli] started\n";
if (process.env[CLI_LAUNCHER_ENV]) process.stderr.write(CLI_STARTED_LINE);
delete process.env[CLI_LAUNCHER_ENV];
/**
 * Set by bin/cli.cjs together with NODE_OPTIONS when it preloads
 * bin/userinfo-fallback.cjs for tsx: the host's own
 * NODE_OPTIONS as JSON, null when it had none. Put back before any command
 * runs, so nothing this CLI starts (the Unity editor, PowerShell, git)
 * inherits the preload.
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

const PORT = Number(process.env.UNITY_MCP_PORT) || 52719;
const HOST = process.env.UNITY_MCP_HOST || "127.0.0.1";
const CONNECT_TIMEOUT_DEFAULT_MS = 15_000;
const CONNECT_TIMEOUT_MS = Number(process.env.UNITY_MCP_CLI_TIMEOUT) || CONNECT_TIMEOUT_DEFAULT_MS;

const disabledTools = parseDisabledUnityTools(process.env.UNITY_MCP_DISABLED_TOOLS);

interface ListedTool {
	name: string;
	source: "local" | "unity" | "pipeline";
	description?: string;
	details?: string;
	inputSchema?: unknown;
	tags?: string[];
}

const skillSourceFile = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "skills", "unity-mcp", "SKILL.md");

/** A whole or decimal number of seconds, as the help writes durations. */
const seconds = (ms: number): string => `${ms / 1_000} s`;

const USAGE = `unity-mcp CLI — direct access to the Unity Editor, bypassing MCP.

The examples write node bin/cli.cjs, which works in the unity-mcp folder.
From any other folder, start the CLI by its full path, as its hints do:
  ${CLI_COMMAND}

Usage:
  node bin/cli.cjs list [--tools <name,name>] [--filter <text>] [--tag <tag>] [--compact] [--schemas]
                                                        List every available tool (local + Unity)
  node bin/cli.cjs call <tool> ['<json>' | @<file> | -] [--job-wait <ms>]
                                                        Invoke a tool by name (params below)
  node bin/cli.cjs --project <path> execution '<json>'  Submit or inspect a shared Editor job
  node bin/cli.cjs --project <path> team '<json>'       Use a shared Editor without opening a new slot
  node bin/cli.cjs doctor                               Shortcut for: call unity_doctor
  node bin/cli.cjs editors                              List live editors (port, project, pid, state)
  node bin/cli.cjs skill show [--host <id>]             Print the bundled agent skill (rendered for a host)
  node bin/cli.cjs skill install <host> [--root <dir>]  Install the skill into a host's config dir
  node bin/cli.cjs call unity_install_package '{"projectPath":"<path>","hosts":["codex"],"dryRun":true}'
                                                        Preview wiring a project into a host

Params for call:
  '<json>'       Inline JSON, e.g. '{"code":"return 1+1;"}'.
  @params.json   A file, relative to the current folder (UTF-8, or UTF-16 with a byte-order mark).
  -              Standard input (also '@-'; in PowerShell keep its quotes).
Nothing is sent when the params do not parse or more arguments follow them.
Windows PowerShell 5.1 strips the double quotes inside an inline JSON argument.
There, use a file or a pipe, and keep the quotes around '@params.json' (a bare
@name is splatting). 5.1 also pipes text to node as ASCII (ü arrives as ?)
unless $OutputEncoding is UTF-8. PowerShell on Windows, 5.1 and 7 alike, reads
what the CLI prints in the console's code page (ü arrives as two other
characters) unless [Console]::OutputEncoding is UTF-8. The first line sets
both for the session:
  ${POWERSHELL_UTF8_LINE}
  node bin/cli.cjs call run_command '@params.json'
  '{"code":"return 1;"}' | node bin/cli.cjs call run_command -
cmd.exe drops those double quotes too. There, use one of:
  node bin/cli.cjs call run_command @params.json
  node bin/cli.cjs call run_command - < params.json
Typed at a terminal, - reads until a line that holds only Ctrl+Z (Windows,
then Enter) or until Ctrl+D at the start of a line.

Jobs:
Most tools run on the editor's main thread, one call at a time. A call still
waiting there after about ${seconds(UNITY_QUEUED_JOB_AFTER_MS)} behind other known work (a long run_command,
a build, an import; Unity checks every ${seconds(UNITY_BUSY_CHECK_MS)}) becomes a job: Unity answers
EDITOR_BUSY with a jobId, and the call still runs later. A call whose turn
comes sooner is no job: it runs and answers as usual. call then waits for
that job on the same editor, up to ${CLI_JOB_WAIT_DEFAULT_MS / 60_000} min (--job-wait <ms> sets this), and
never sends the call again. --job-wait 0 skips only that wait: call exits 4
as soon as Unity answers EDITOR_BUSY. Until then it still waits for the
editor connection (up to UNITY_MCP_CLI_TIMEOUT, ${seconds(CONNECT_TIMEOUT_DEFAULT_MS)} by default), for the
handshake and for roughly ${Math.round(UNITY_QUEUED_JOB_AFTER_MS / 1_000)} to ${Math.ceil((UNITY_QUEUED_JOB_AFTER_MS + UNITY_BUSY_CHECK_MS) / 1_000)} s in Unity's queue.
The Editor serves its tool catalog independently of main-thread progress.
An executing run_command with an overdue Editor heartbeat and time left
under its explicit timeoutMs is followed by jobId, too. When supported,
--job-wait also lets run_command with ensureFresh:true continue a retained
source check within the original request. The Editor caps verification to
leave room for execution. An explicit verificationBudgetMs wins. This never
changes timeoutMs or repeats a command. Behind a dialog or an idle stall, Unity answers
EDITOR_BUSY with a jobId after about ${seconds(UNITY_QUEUED_JOB_AFTER_MS)}; call does not wait for that job
and exits 4.
When a job ends, call prints the tool's own answer with followedJob. When its
outcome is unknown (interrupted by a domain reload, the editor exited, the
job is not found, or nothing was recorded), call prints an envelope on stderr
with jobId, jobState, terminal:true and resultKnown:false, and exits 1. A job
still pending when call returns exits 4: do not re-send the call.
Wait for it with:
  node bin/cli.cjs call unity_job '{"action":"wait","jobId":"<id>"}'
In Windows PowerShell 5.1:
  '{"action":"wait","jobId":"<id>"}' | node bin/cli.cjs call unity_job -
In cmd.exe:
  echo {"action":"wait","jobId":"<id>"}| node bin/cli.cjs call unity_job -
A wait that ends before the job does exits 0 (1 or 3 when its answer carries
an error, such as Unity being unreachable) with terminal:false: check terminal.

Exit codes: 0 ok, 1 error, 3 retryable (the same call can succeed later),
4 still pending as a job (never re-send it), 80-90 the CLI did not start
(see Startup failures).

Startup failures:
When the CLI stops before it runs a command (Node too old, a missing
dependency, a sandbox that refuses tsx's temp folder, pipe or second node
process, a folder on the path to the unity-mcp folder it may not read),
bin/cli.cjs writes one line on stderr, nothing reaches an editor, and it
exits with that class's code:
  [unity-mcp] startup failed before RPC: class=<class> code=<code> exit=<n> transmitted=false detail="..." hint="..."
80 server-crash, 81 node-too-old, 82 dependencies-missing,
83 package-unreadable, 84 esbuild-missing, 85 esbuild-spawn-denied,
86 temp-not-writable, 87 ipc-pipe-denied, 88 node-spawn-denied,
89 user-info-unavailable, 90 package-path-denied. Its hint names the fix.
This checks every startup requirement without running a command (a JSON
report on stdout; exit 0, or the first failed check's code):
  node bin/cli.cjs --preflight
Where the process may not read a folder above the unity-mcp folder, Node
itself stops with EPERM or EACCES from lstat before bin/cli.cjs runs, and
writes no such line. Then give node both of these flags, on its command line
or in NODE_OPTIONS for that process only:
  --preserve-symlinks --preserve-symlinks-main

Examples:
  node bin/cli.cjs editors
  node bin/cli.cjs list --filter material
  node bin/cli.cjs list --schemas --tools manage_build,run_command
  node bin/cli.cjs call unity_doctor
  node bin/cli.cjs call run_command '{"code":"return Application.unityVersion;"}'
  node bin/cli.cjs --project ~/work/SpaceGame call run_command '{"code":"return 1+1;"}'

Tool names may be given bare (run_command) or prefixed (unity_run_command).

Hosts: ${HOST_IDS.join(", ")} (aliases such as vscode-insiders, gemini-cli,
devin, claude-ai are accepted). windsurf, cline, claude-desktop and copilot-cli
keep a machine-wide config and are only written when named.

Multiple editors:
  --project <path>   Target a specific Unity project (same as UNITY_PROJECT_PATH).
  editors            List the live editors and the project each one serves.
Every editor gets its own port, so with more than one open you MUST say which
project you mean — otherwise the call is refused as ambiguous rather than
silently hitting the wrong editor. Run from inside a Unity project, that
project is the scope; another project's editor is never used for it.
A leading ~ in --project or UNITY_PROJECT_PATH is your home folder, also
where the shell passes it on as typed (Windows PowerShell 5.1, cmd.exe, or
in quotes).

Environment: UNITY_MCP_PORT, UNITY_MCP_HOST, UNITY_PROJECT_PATH,
UNITY_MCP_DISABLED_TOOLS, UNITY_MCP_CLI_TIMEOUT. Set UNITY_MCP_VERIFICATION_KEY_FILE
for an opted-in local verification server (docs/verification-relay.md).`;

/** The commands that need the bridge; anything else is refused before one is built. */
const BRIDGE_COMMANDS: ReadonlySet<string> = new Set(["list", "call", "doctor"]);

/** Prints the live editors so the user can pick one for --project. */
function runEditors(projectPath: string | undefined): number {
	const scan = scanPortFilesDetailed();
	const candidates = scan.candidates;
	// The same scope `call` uses: --project / UNITY_PROJECT_PATH, else the Unity project cwd is in.
	const scope = projectPath ?? findUnityProjectRoot(process.cwd()) ?? undefined;
	const selection = selectPortFileCandidate(candidates, scope, process.cwd());
	console.log(
		JSON.stringify(
			{
				count: candidates.length,
				selected: selection.kind === "selected"
					? { port: selection.candidate.port, project: selection.candidate.project ?? null, pid: selection.candidate.pid }
					: null,
				...(selection.kind === "ambiguous" && {
					ambiguous: `${selection.candidates.length === 1 ? "The live editor serves another project than" : "Several editors are live and none matches"} ${selection.wantedProject}. Pass --project <path>.`,
				}),
				editors: candidates.map((c) => ({ port: c.port, project: c.project ?? null, pid: c.pid, ...(c.state && { state: c.state }), ...(c.pluginVersion && { pluginVersion: c.pluginVersion }), ...(c.blocked && { blocked: c.blocked }) })),
				// Port files naming no editor pid (pre-5.0.0 plugins, synthetic editors) are never used.
				...(scan.ignoredWithoutPid && { ignoredWithoutPid: scan.ignoredWithoutPid }),
			},
			null,
			2,
		),
	);
	return candidates.length > 0 ? 0 : 1;
}

/** Collects local + live Unity tools, tolerating an unreachable editor. */
async function collectTools(
	bridge: UnityBridge,
	localTools: ReturnType<typeof createLocalToolRegistry>,
): Promise<{ tools: ListedTool[]; unityError: ReturnType<typeof errorEnvelope> | null }> {
	const tools: ListedTool[] = localTools.entries
		.filter(({ tool: t }) => !isUnityToolDisabled(t.name, disabledTools))
		.map(({ tool: t, details }) => ({
			name: t.name,
			source: "local" as const,
			description: t.description,
			...(details && { details }),
			inputSchema: t.inputSchema,
			tags: tagsForLocalTool(t.name),
		}));

	let unityError: ReturnType<typeof errorEnvelope> | null = null;
	try {
		// No live editor: say so now instead of waiting out the timeout. The
		// port file is deleted during every domain reload, so only give up early
		// when no explicit port is set and no editor process is running either
		// (Hub's "unity.exe serve" helper is not one).
		if (
			!bridge.isConnected &&
			scanPortFiles().length === 0 &&
			!process.env.UNITY_MCP_PORT &&
			(await probeUnityPresence()).state === "none"
		) {
			throw new Error("no running Unity editor (no live unity-mcp port file)");
		}
		await bridge.waitForConnection(CONNECT_TIMEOUT_MS);
		const raw = (await bridge.send({ type: "_get_tools_metadata" })) as {
			tools?: Array<{ name: string; description?: string; details?: unknown; inputSchema?: unknown; tags?: string[] }>;
		} | null;
		if (!Array.isArray(raw?.tools)) throw new Error("The Editor did not return a tool registry");
		for (const t of raw.tools) {
			if (isUnityToolDisabled(t.name, disabledTools)) continue;
			tools.push({
				name: `${UNITY_TOOL_PREFIX}${t.name}`,
				source: "unity",
				description: t.description,
				...(typeof t.details === "string" && t.details !== "" && { details: t.details }),
				inputSchema: t.inputSchema,
				tags: Array.isArray(t.tags) ? t.tags : [],
			});
		}
	} catch (err) {
		unityError = errorEnvelope(err, { fallbackCode: "EDITOR_REGISTRY_UNAVAILABLE" });
	}

	return { tools, unityError };
}

async function runList(
	bridge: UnityBridge,
	localTools: ReturnType<typeof createLocalToolRegistry>,
	argv: string[],
): Promise<number> {
	const option = (...flags: string[]) => {
		for (const flag of flags) {
			const i = argv.indexOf(flag);
			if (i >= 0) return argv[i + 1] ?? "";
		}
		return undefined;
	};
	const names = option("--tools", "--names");
	// Same rules as unity_list_tools: exact names, substring filter, tag (one implementation, tool-catalog.ts).
	const query = {
		...(names !== undefined && { tools: names.split(",").map((n) => n.trim()).filter((n) => n.length > 0) }),
		query: option("--filter"),
		tag: option("--tag"),
		includeSchemas: argv.includes("--schemas"),
		compact: argv.includes("--compact"),
	};

	const { tools, unityError } = await collectTools(bridge, localTools);
	const pipeline = query.tools?.some((name) => name.toLowerCase().startsWith("pipeline:")) && !isUnityToolDisabled("unity_pipeline", disabledTools)
		? await listPipelineCatalog(pipelineDepsFor(bridge)) : null;
	for (const entry of pipeline?.entries ?? []) tools.push({ ...entry, source: "pipeline", name: `pipeline:${entry.name}` });
	const page = queryCatalog(tools, query, { editor: unityError === null, pipeline: pipeline?.available === true });

	console.log(
		JSON.stringify(
			{
				count: page.count,
				...(pipeline && !pipeline.available && { pipelineToolsUnavailable: pipeline.reason }),
				...(unityError
					? { unityToolsUnavailable: unityError.error, editorRegistry: { available: false, ...unityError } }
					: {}),
				tools: page.tools,
				...(page.notFound && { notFound: page.notFound }),
				...(page.unresolved && { unresolved: page.unresolved }),
			},
			null,
			2,
		),
	);
	return 0;
}

/** A call whose name and params passed every check that needs no editor. */
interface PreparedCall {
	canonical: string;
	params: Record<string, unknown>;
}

/**
 * Reads standard input to its end, for `call <tool> -`. Typed at a Windows
 * console, the params end at a line that holds only Ctrl+Z: the libuv in
 * Node 22 passes Ctrl+Z, Enter on as bytes and does not end the stream, so
 * that line ends the read here (ctrlZLineOffset). A libuv that reports it as
 * the end of the stream ends the read too.
 */
async function readStdin(): Promise<Uint8Array> {
	const stdin = process.stdin;
	const terminal = stdin.isTTY === true;
	const windowsConsole = terminal && process.platform === "win32";
	if (terminal) {
		const end = windowsConsole ? "Ctrl+Z on a line of its own, then Enter" : "Ctrl+D at the start of a line";
		process.stderr.write(`Reading the params from standard input; end them with ${end}.\n`);
	}
	const chunks: Buffer[] = [];
	if (!windowsConsole) {
		for await (const chunk of stdin) chunks.push(typeof chunk === "string" ? Buffer.from(chunk) : chunk);
		return Buffer.concat(chunks);
	}
	return new Promise<Uint8Array>((resolve, reject) => {
		const settle = (finish: () => void) => {
			stdin.off("data", onData).off("end", onEnd).off("error", onError);
			// Stops reading the console, so the process can exit after the call.
			stdin.pause();
			finish();
		};
		const onData = (chunk: Buffer | string) => {
			chunks.push(typeof chunk === "string" ? Buffer.from(chunk) : chunk);
			const typed = Buffer.concat(chunks);
			const end = ctrlZLineOffset(typed);
			if (end >= 0) settle(() => resolve(typed.subarray(0, end)));
		};
		const onEnd = () => settle(() => resolve(Buffer.concat(chunks)));
		const onError = (err: Error) => settle(() => reject(err));
		stdin.on("data", onData).on("end", onEnd).on("error", onError);
	});
}

/**
 * The tool name and params of a call (inline, @file or standard input) and
 * the tool's MCP-only and disabled checks, in that order. It all runs before
 * the bridge exists: a refusal neither looks for an editor nor sends anything.
 */
async function prepareCall(argv: string[]): Promise<{ ok: true; call: PreparedCall } | { ok: false; message: string }> {
	const request = await resolveCallRequest(argv, { cwd: process.cwd(), readFile: (file) => fs.readFileSync(file), readStdin });
	if (!request.ok) return request;
	const mcpOnly = mcpOnlyToolMessage(request.tool);
	if (mcpOnly) return { ok: false, message: mcpOnly };
	const canonical = canonicalUnityToolName(request.tool);
	if (isUnityToolDisabled(canonical, disabledTools)) return { ok: false, message: disabledToolText(canonical) };
	return { ok: true, call: { canonical, params: request.params } };
}

/**
 * Waits for a call Unity holds as a job (`held`, its EDITOR_BUSY envelope)
 * through unity_job wait on the same bridge, for up to jobWaitMs, and prints
 * the outcome (renderFollowedJob). It never sends the call again. Each wait
 * rides out a domain reload and reports an editor that exits.
 */
async function followHeldJob(
	localTools: ReturnType<typeof createLocalToolRegistry>,
	unityTool: string,
	held: Record<string, unknown>,
	jobId: string,
	jobWaitMs: number,
): Promise<number> {
	const project = (held.routedTo as { project?: string | null } | undefined)?.project ?? null;
	const runningMs = held.jobState === "running" && typeof held.elapsedMs === "number" ? held.elapsedMs : undefined;
	process.stderr.write(followStartLine(unityTool, jobId, jobWaitMs, project, runningMs));
	const started = Date.now();
	let lastState = typeof held.jobState === "string" ? held.jobState : "queued";
	// One line when the job's state changes (queued → running, reloading …), not one per progress tick.
	const onProgress = ({ message }: JobWaitProgress) => {
		const state = jobStateOfProgress(jobId, message);
		if (!state || state === lastState) return;
		lastState = state;
		process.stderr.write(`[unity-mcp cli] ${message}\n`);
	};
	let answer: unknown;
	let followError: unknown;
	for (;;) {
		const remainingMs = jobWaitMs - (Date.now() - started);
		try {
			answer = await localTools.callTool(
				"unity_job",
				{ action: "wait", jobId, timeoutMs: Math.min(JOB_WAIT_MAX_MS, Math.max(JOB_WAIT_MIN_MS, remainingMs)) },
				{ onProgress },
			);
		} catch (err) {
			followError = err;
			break;
		}
		const timedOut = !!answer && typeof answer === "object" && (answer as Record<string, unknown>).waitTimedOut === true;
		if (!timedOut || Date.now() - started >= jobWaitMs) break;
	}
	const rendered = renderFollowedJob(answer, held, {
		unityTool,
		localNames: localTools.tools.map((t) => t.name),
		waitedMs: Date.now() - started,
		...(followError !== undefined && { followError }),
	});
	if (rendered.stream === "stdout") console.log(rendered.text);
	else console.error(rendered.text);
	return rendered.exitCode;
}

async function runCall(
	bridge: UnityBridge,
	localTools: ReturnType<typeof createLocalToolRegistry>,
	{ canonical, params }: PreparedCall,
	jobWaitMs: number,
	project?: string,
): Promise<number> {
	try {
		let shared: unknown;
		if (project && process.env.UNITY_MCP_VERIFICATION_KEY_FILE && !process.env.UNITY_MCP_PORT && isLoopbackHost(HOST)) {
			const { requestVerification, verificationProbe } = await import("./verification-relay.js");
			const probe = verificationProbe(canonical, params, project);
			if (probe && bridge.hasSelectableEditor()) {
				try {
					await bridge.waitForConnection(CONNECT_TIMEOUT_MS);
				} catch (error) {
					if (bridge.outage.lastFailure?.kind === "capacity") shared = await requestVerification(bridge, project, probe);
					if (probe === "state" && shared === undefined) throw error;
				}
			}
		}
		if (localTools.hasTool(canonical)) {
			// unity_get_status / unity_doctor report on the bridge, so give a live
			// editor's background connect a moment to land. Nothing else waits:
			// with no editor up this used to cost every local tool ~15 s.
			// Only an editor the bridge would dial counts: another project's never connects.
			const waitMs = localToolBridgeWaitMs(canonical, bridge.hasSelectableEditor() ? 1 : 0);
			if (waitMs > 0) await bridge.waitForConnection(waitMs).catch(() => undefined);
		}
		// callTool waits for the connection itself (reconnectGrace = the CLI timeout),
		// and fails at once with EDITOR_NOT_RUNNING when no editor runs.
		const unityTool = canonical.slice(UNITY_TOOL_PREFIX.length);
		const local = localTools.hasTool(canonical);
		let result: unknown;
		if (local) {
			result = await localTools.callTool(canonical, params);
			if (shared !== undefined && result && typeof result === "object") result = { ...result, sharedVerification: shared };
		} else if (shared !== undefined) {
			result = shared;
		} else {
			// A Unity answer names the editor it came from (routedTo); a detached submission is a job answer.
			const prepared = await cliVerificationParams(unityTool, params, jobWaitMs, async () => {
				// Negotiate only with the chosen Editor. Older packages and servers
				// without eager metadata keep the previous parameter shape.
				if (!bridge.isConnected && !bridge.hasSelectableEditor()) return null;
				await bridge.waitForConnection(CONNECT_TIMEOUT_MS);
				return bridge.takeEagerTools();
			});
			const answer = await bridge.callTool(unityTool, withBatchDenylist(unityTool, prepared, disabledTools));
			result = withRoutedTo(isDetachRequest(params) ? withJobContract(answer) : answer, bridge.routedTo);
		}
		// A failed result is the same JSON envelope as on the MCP side, with CLI hints.
		const rendered = renderCliResult(result, { local, unityTool, localNames: localTools.tools.map((t) => t.name) });
		console.log(rendered.text);
		return rendered.exitCode;
	} catch (err) {
		// Error hints are written for MCP clients (unity_list_tools …); rewrite
		// them to the CLI's own commands.
		// The same JSON envelope as the MCP side (error-envelope.ts).
		const local = localTools.hasTool(canonical);
		const raw = errorEnvelope(err, { fallbackCode: local ? "LOCAL_TOOL_ERROR" : "UNEXPECTED_ERROR", fallbackResultKnown: local });
		// A call Unity still holds as a job gets the CLI's follow-up (call unity_job) as its hint.
		const envelope = local ? raw : withCliJobHint({ ...raw, routedTo: bridge.routedToOf(err) });
		// Follow the exact job. A second submission could execute the command twice.
		const jobId = !local && jobWaitMs > 0 && !isUnityToolDisabled("unity_job", disabledTools)
			? followableHeldJob(envelope, params) : null;
		if (jobId) return followHeldJob(localTools, canonical.slice(UNITY_TOOL_PREFIX.length), envelope, jobId, jobWaitMs);
		console.error(cliHint(JSON.stringify(envelope, null, 2)));
		return cliExitCode(envelope);
	}
}

/** `skill show [--host <id>]` / `skill install <host> [--root <dir>]`. */
function runSkill(argv: string[]): number {
	const [sub, ...rest] = argv;
	const hostArg = (flag: string): string | undefined => {
		const i = rest.indexOf(flag);
		return i >= 0 ? rest[i + 1] : undefined;
	};
	const parseHost = (raw: string | undefined): HostId | null => (raw ? resolveHostAlias(raw) : null);

	if (!fs.existsSync(skillSourceFile)) {
		console.error(`Bundled skill not found at ${skillSourceFile}`);
		return 1;
	}
	if (sub === "show") {
		const raw = hostArg("--host");
		const markdown = fs.readFileSync(skillSourceFile, "utf8");
		if (!raw) {
			process.stdout.write(markdown);
			return 0;
		}
		const host = parseHost(raw);
		if (!host) {
			console.error(`Unknown host '${raw}'. Known hosts: ${HOST_IDS.join(", ")}`);
			return 1;
		}
		process.stdout.write(renderHostSkillFile(getHostTarget(host), markdown) ?? markdown);
		return 0;
	}
	if (sub === "install") {
		const host = parseHost(rest[0]);
		if (!host) {
			console.error(`skill install needs a host: ${HOST_IDS.join(", ")}`);
			return 1;
		}
		const root = hostArg("--root") ?? process.cwd();
		const result = installSkillForHost(path.resolve(expandHomePath(root, os.homedir)), getHostTarget(host));
		console.log(JSON.stringify(result, null, 2));
		return result.installed ? 0 : 1;
	}
	console.error(`skill needs 'show' or 'install'.\n\n${USAGE}`);
	return 1;
}

/** Exits once stdout and stderr have taken everything written: off Windows a pipe is asynchronous, and process.exit() drops what it still holds (macOS: all past 64 KiB). */
function exitWhenFlushed(code: number): Promise<never> {
	return new Promise<never>(() => {
		let pending = 2;
		const flushed = () => {
			if (--pending === 0) process.exit(code);
		};
		for (const stream of [process.stdout, process.stderr]) {
			try {
				stream.write("", flushed);
			} catch {
				flushed();
			}
		}
	});
}

async function main(): Promise<void> {
	// --project and --job-wait are global, so they are stripped BEFORE the
	// command is read and may appear on either side of it.
	let projectPath: string | undefined;
	let jobWaitMs: number;
	let rest: string[];
	try {
		({ projectPath, rest } = takeProjectFlag(process.argv.slice(2), { homeDir: os.homedir }));
		({ jobWaitMs, rest } = takeJobWaitFlag(rest));
	} catch (err) {
		console.error(err instanceof Error ? err.message : String(err));
		return exitWhenFlushed(1);
	}
	// bin/cli.cjs answers --preflight as its first argument. Anywhere else it is refused before any
	// command runs: editors, list and doctor ignore an argument they do not know and would run instead.
	const misplacedPreflight = misplacedPreflightMessage(rest);
	if (misplacedPreflight) {
		console.error(misplacedPreflight);
		return exitWhenFlushed(1);
	}
	// A leading ~ the shell passed on as typed is the home folder here too. Rewritten in this process's
	// environment, so the local tools that read UNITY_PROJECT_PATH themselves see the same path.
	const envProject = process.env.UNITY_PROJECT_PATH?.trim();
	if (envProject) {
		const expanded = expandHomePath(envProject, os.homedir);
		if (expanded !== envProject) process.env.UNITY_PROJECT_PATH = path.resolve(expanded);
	}
	// A blank UNITY_PROJECT_PATH is no scope, as in the bridge.
	projectPath = (projectPath ?? process.env.UNITY_PROJECT_PATH)?.trim() || undefined;

	const [command, ...argv] = rest;
	if (!command || command === "--help" || command === "-h" || command === "help") {
		console.log(USAGE);
		return exitWhenFlushed(command ? 0 : 1);
	}

	if (command === "editors") {
		return exitWhenFlushed(runEditors(projectPath));
	}
	if (command === "skill") {
		return exitWhenFlushed(runSkill(argv));
	}
	if (command === "execution") {
		if (!projectPath || process.env.UNITY_MCP_PORT || !isLoopbackHost(HOST)) {
			console.error("Use --project with a local Editor and no port override.");
			return exitWhenFlushed(1);
		}
		const prepared = await prepareCall(["unity_execution_queue", ...argv]);
		if (!prepared.ok) { console.error(prepared.message); return exitWhenFlushed(1); }
		const { executionRequest, executionTool } = await import("./execution-queue.js");
		const parsed = executionRequest.safeParse(prepared.call.params);
		if (Buffer.byteLength(JSON.stringify(prepared.call.params)) + 11 > 8192 || !parsed.success || (parsed.data.action === "submit" && isUnityToolDisabled(executionTool(parsed.data.operation), disabledTools))) {
			console.error("Unsupported or disabled execution request. See docs/execution-queue.md.");
			return exitWhenFlushed(1);
		}
		try {
			const { requestExecution } = await import("./verification-relay.js");
			const answer = await requestExecution(projectPath, parsed.data);
			console.log(JSON.stringify(answer));
			return exitWhenFlushed(answer?.error || ["failed", "unknown", "skipped"].includes(answer?.state) ? 1 : 0);
		} catch {
			console.error(JSON.stringify({ code: "EXECUTION_UNCONFIRMED", error: "Inspect status with the original epoch, actor and requestId. Check the project and host credential." }));
			return exitWhenFlushed(3);
		}
	}
	if (command === "team") {
		if (!projectPath || process.env.UNITY_MCP_PORT || !isLoopbackHost(HOST)) {
			console.error("Use --project with a local Editor and no port override.");
			return exitWhenFlushed(1);
		}
		const prepared = await prepareCall(["unity_team", ...argv]);
		if (!prepared.ok) { console.error(prepared.message); return exitWhenFlushed(1); }
		const { teamParams } = await import("./team-relay.js");
		if (!teamParams(prepared.call.params) || Buffer.byteLength(JSON.stringify(prepared.call.params)) + 6 > 8192) {
			console.error(JSON.stringify({ code: "INVALID_ARGS", error: "Unsupported or oversized team request. Specify an action and actor. Nothing was sent." }));
			return exitWhenFlushed(1);
		}
		try {
			const { requestTeam } = await import("./verification-relay.js");
			const answer = await requestTeam(projectPath, prepared.call.params);
			const rendered = renderCliResult(answer, { local: false, unityTool: "team", localNames: [] });
			console.log(rendered.text);
			return exitWhenFlushed(rendered.exitCode);
		} catch {
			console.error(JSON.stringify({ code: "TEAM_UNCONFIRMED", error: "No confirmed team reply. Check status before repeating a claim. Verify project, credential, parameters and UNITY_MCP_TEAM_RELAY=1 on the host." }));
			return exitWhenFlushed(3);
		}
	}
	// Refused before the bridge exists, so an unknown word never dials an editor.
	if (!BRIDGE_COMMANDS.has(command)) {
		console.error(`Unknown command: ${command}\n\n${USAGE}`);
		return exitWhenFlushed(1);
	}

	// A call's params are read and checked before the bridge exists, so bad
	// params never dial an editor or print that the bridge is waiting for one.
	let call: PreparedCall | undefined;
	if (command === "call" || command === "doctor") {
		const prepared = await prepareCall(command === "doctor" ? ["unity_doctor"] : argv);
		if (!prepared.ok) {
			console.error(prepared.message);
			return exitWhenFlushed(1);
		}
		call = prepared.call;
	}

	// projectPath decides WHICH editor we talk to; without it the bridge
	// refuses to guess when several are live.
	const bridge = new UnityBridge({
		host: HOST,
		port: PORT,
		projectPath,
		reconnectGrace: CONNECT_TIMEOUT_MS,
		failOnInitialClientLimit: true,
		// "No editor running" is only decidable for a local editor found through its port file.
		...(!process.env.UNITY_MCP_PORT && isLoopbackHost(HOST) && { editorPresence: () => probeUnityPresence() }),
	});
	const localTools = createLocalToolRegistry(bridge, { awaitPlayerFirewallOnStatus: true });
	bridge.connectInBackground();

	let code: number;
	try {
		code = call ? await runCall(bridge, localTools, call, jobWaitMs, projectPath) : await runList(bridge, localTools, argv);
	} finally {
		bridge.destroy();
	}
	return exitWhenFlushed(code);
}

main().catch((err) => {
	console.error(`unity-mcp cli: ${err instanceof Error ? err.message : String(err)}`);
	void exitWhenFlushed(1);
});
