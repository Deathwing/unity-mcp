/**
 * Pure decisions behind the out-of-band CLI (src/cli.ts), kept apart so they
 * can be unit-tested: cli.ts runs main() on import.
 */

import * as path from "node:path";
import { fileURLToPath } from "node:url";
import { canonicalUnityToolName } from "./disabled-tools.js";
import { errorEnvelope, isFailedLocalResult, LocalToolError, resultErrorEnvelope } from "./error-envelope.js";
import { expandHomeVariable } from "./hosts.js";
import { jobPollAction } from "./job-state.js";
import { JOB_WAIT_MAX_MS } from "./job-wait.js";
import { exactSchemaHint } from "./tool-catalog.js";
import { PIPELINE_TOOL_PREFIX, withLocalToolCandidates } from "./tool-surface.js";
import { BUSY_REASON_KNOWN_WORK, isDetachRequest, withRoutedTo, type RoutedTo } from "./unity-bridge.js";

/**
 * Local tools that REPORT on the bridge or talk through it. Only these are
 * worth a short wait for the background connect, and only when an editor is
 * actually up; every other local tool (list_editors, docs, editor_log,
 * install_package, …) runs at once. With no port file at all (a domain reload
 * deletes it) unity_job still waits: the bridge's job frames wait out a reload
 * themselves when an editor process is alive, and answer from the host side
 * when it is not.
 */
const BRIDGE_REPORTING_TOOLS: ReadonlySet<string> = new Set(["unity_get_status", "unity_doctor", "unity_job", "unity_profile_player", "unity_debug_session"]);

/** How long a bridge-reporting local tool waits for a live editor's connect to land. */
export const LOCAL_TOOL_BRIDGE_WAIT_MS = 3_000;

/**
 * Milliseconds a local tool should wait for the bridge before running: 0 for
 * tools that do not report on it, and 0 when no live editor advertises a port
 * file — then there is nothing to wait for and the wait was a flat ~15 s.
 */
export function localToolBridgeWaitMs(canonicalTool: string, liveEditors: number): number {
	return BRIDGE_REPORTING_TOOLS.has(canonicalTool) && liveEditors > 0 ? LOCAL_TOOL_BRIDGE_WAIT_MS : 0;
}

/** The node flags that make Node use a path as given instead of reading every folder above it. */
const PRESERVE_SYMLINK_FLAGS = ["--preserve-symlinks", "--preserve-symlinks-main"] as const;

/**
 * Whether both preserve-symlinks flags reach this process, as arguments
 * (bin/cli.cjs passes its own on) or in NODE_OPTIONS.
 */
export function preserveSymlinksActive(execArgv: readonly string[], nodeOptions: string | undefined): boolean {
	const options = (nodeOptions ?? "").split(/\s+/);
	return PRESERVE_SYMLINK_FLAGS.every((flag) => execArgv.includes(flag) || options.includes(flag));
}

/** A path that PowerShell, cmd.exe and POSIX shells all read as one literal argument without quotes. */
const PLAIN_SHELL_PATH = /^[A-Za-z0-9_./:~@+-]+$/;

/**
 * The command that starts the CLI through `launcherPath` (bin/cli.cjs) from
 * any folder. On Windows the path takes forward slashes, which node,
 * PowerShell, cmd.exe and Git Bash all read, while bash would eat unquoted
 * backslashes. It is quoted only when it holds a character a shell reads
 * otherwise (a space, a comma that PowerShell splits at, $, non-ASCII):
 * off Windows in single quotes, inside which POSIX shells take $, ` and !
 * as written (a ' in the path becomes '\''); on Windows in double quotes,
 * the one quoting PowerShell and cmd.exe share, so there a $ (PowerShell)
 * or %NAME% (cmd.exe) in the path is still expanded. With preserveSymlinks
 * the command keeps the flags this process needed.
 */
export function cliCommandFor(launcherPath: string, options: { platform?: NodeJS.Platform; preserveSymlinks?: boolean } = {}): string {
	const windows = (options.platform ?? process.platform) === "win32";
	const written = windows ? launcherPath.replace(/\\/g, "/") : launcherPath;
	const quoted = PLAIN_SHELL_PATH.test(written) ? written : windows ? shellArg(written) : `'${written.replace(/'/g, "'\\''")}'`;
	return ["node", ...(options.preserveSymlinks ? PRESERVE_SYMLINK_FLAGS : []), quoted].join(" ");
}

/** This package's CLI launcher. */
export const CLI_LAUNCHER_PATH = fileURLToPath(new URL("../bin/cli.cjs", import.meta.url));

/**
 * How hints and refusals name the CLI: its launcher's full path, so a copied
 * hint also works from the folder that holds a params file. The usage text
 * writes `node bin/cli.cjs`, the form that works in the package folder.
 * Read before cli.ts puts the host's NODE_OPTIONS back, as cli.ts imports this module first.
 */
export const CLI_COMMAND = cliCommandFor(CLI_LAUNCHER_PATH, { preserveSymlinks: preserveSymlinksActive(process.execArgv, process.env.NODE_OPTIONS) });

/**
 * A path given to the CLI (--project, UNITY_PROJECT_PATH, skill install
 * --root) with a leading ~ or another home-folder variable hosts.ts knows
 * ($HOME, %USERPROFILE%, ${userHome}…) replaced by the home folder. POSIX
 * shells expand an unquoted ~ themselves; Windows PowerShell 5.1 (for
 * programs such as node), cmd.exe and a quoted '~/…' pass it on as typed.
 * ~user and a ~ inside the path stay as written, and so does the value when
 * the home folder cannot be looked up.
 */
export function expandHomePath(value: string, homeDir: () => string): string {
	// expandHomeVariable replaces only a leading home variable: with "" it shows whether there is one.
	if (expandHomeVariable(value, "") === value) return value;
	let home: string;
	try {
		home = homeDir();
	} catch {
		return value;
	}
	return home ? expandHomeVariable(value, home) : value;
}

/**
 * Extracts `--project <path>`, leaving the remaining args untouched. The
 * path is made absolute against cwd (`--project .`, `--project ../Game`), so
 * the port-file hash and the containment check see the same absolute path
 * the editor wrote, after a leading ~ became the home folder (expandHomePath).
 * resolve replaces path.resolve in tests.
 */
export function takeProjectFlag(
	argv: readonly string[],
	options: { homeDir: () => string; cwd?: string; resolve?: (...paths: string[]) => string },
): { projectPath?: string; rest: string[] } {
	const index = argv.indexOf("--project");
	if (index < 0) return { rest: [...argv] };
	const value = argv[index + 1];
	if (!value) {
		throw new Error("--project requires a path.");
	}
	const resolve = options.resolve ?? path.resolve;
	return { projectPath: resolve(options.cwd ?? process.cwd(), expandHomePath(value, options.homeDir)), rest: [...argv.slice(0, index), ...argv.slice(index + 2)] };
}

/**
 * The refusal for a `--preflight` anywhere in the CLI's arguments, else null.
 * bin/cli.cjs answers it before tsx starts, and only as its first argument.
 * Anywhere else it reaches the CLI, where editors, list and doctor ignore an
 * argument they do not know and would run in place of the preflight.
 */
export function misplacedPreflightMessage(args: readonly string[]): string | null {
	return args.includes("--preflight")
		? `--preflight is answered by bin/cli.cjs before tsx starts, as its first argument: ${CLI_COMMAND} --preflight. Nothing was sent.`
		: null;
}

/**
 * One PowerShell line that makes text to and from node UTF-8 (without a
 * byte-order mark) for the session: $OutputEncoding is what PowerShell pipes
 * to a program (Windows PowerShell 5.1 pipes ASCII otherwise), and
 * [Console]::OutputEncoding what it reads a program's output with (the
 * console's code page otherwise, in 5.1 and 7 alike). Two statements, so the
 * first still holds where a host without a console refuses the second.
 */
export const POWERSHELL_UTF8_LINE = "$OutputEncoding = [System.Text.UTF8Encoding]::new($false); [Console]::OutputEncoding = $OutputEncoding";

/** The params forms `call <tool>` takes after the tool name. */
export const CALL_PARAMS_SYNOPSIS = "['<json>' | @<file> | -]";

/**
 * unity_call, unity_list_tools and pipeline:<command> exist only on the MCP
 * side (server-core.ts). The CLI has its own spelling for each; say which,
 * instead of letting Unity answer "unknown tool — use unity_list_tools".
 */
export function mcpOnlyToolMessage(rawName: string): string | null {
	const name = rawName.trim();
	if (name.startsWith(PIPELINE_TOOL_PREFIX)) {
		const command = name.slice(PIPELINE_TOOL_PREFIX.length).trim() || "<command>";
		return `${name} is MCP-only (unity_call routing). From the CLI, run it through unity_pipeline: ` +
			`${CLI_COMMAND} call unity_pipeline '{"action":"call","command":"${command}","params":{}}' — list the commands with ${CLI_COMMAND} call unity_pipeline '{"action":"list"}'.`;
	}
	const canonical = canonicalUnityToolName(name);
	if (canonical === "unity_call") {
		return `unity_call is the MCP-side escape hatch. The CLI already calls any tool by name: ${CLI_COMMAND} call <tool> ${CALL_PARAMS_SYNOPSIS}.`;
	}
	if (canonical === "unity_list_tools") {
		return `unity_list_tools is MCP-only. From the CLI: ${CLI_COMMAND} list [--tools <name,name>] [--filter <text>] [--tag <tag>] [--compact] [--schemas].`;
	}
	return null;
}

/**
 * Error text written for MCP clients points at unity_list_tools; in a
 * terminal the equivalent is `<CLI_COMMAND> list`. Rewrites those hints,
 * including the schema-of-one-tool forms `unity_list_tools {includeSchemas:true,
 * filter:"x"}` (the plugin's) and `{includeSchemas:true, tools:["x"]}` —
 * both become an exact-name listing. It takes JSON text, as every caller
 * passes: the command goes in JSON-escaped (a quoted path, a backslash), and
 * through replacer functions, so a `$` in the path is no replacement pattern.
 */
export function cliHint(jsonText: string, command: string = CLI_COMMAND): string {
	const cli = JSON.stringify(command).slice(1, -1);
	return jsonText
		.replace(/unity_list_tools\s*\{\s*includeSchemas\s*:\s*true\s*,\s*filter\s*:\s*\\?"([^"\\]*)\\?"\s*\}/g, (_match, name: string) => `${cli} list --schemas --tools ${name}`)
		.replace(/unity_list_tools\s*\{\s*includeSchemas\s*:\s*true\s*,\s*tools\s*:\s*\[\s*\\?"([^"\\]*)\\?"\s*\]\s*\}/g, (_match, name: string) => `${cli} list --schemas --tools ${name}`)
		.replace(/\bunity_list_tools\b/g, () => `${cli} list`);
}

/**
 * How the CLI's `call` prints a tool result. A failure — a Unity tool's result
 * with a string `error`, or a local tool's success:false — is the same JSON
 * envelope the MCP side returns (error-envelope.ts: code, retryable,
 * resultKnown, hint, and for an unknown Unity tool the matching local tools
 * as candidates), with its hints rewritten to CLI commands. Exit code
 * (cliExitCode): 0 on success, 4 when Unity still holds the work as a job
 * (run_command's TIMEOUT with continuationJobId), 3 when the failure is
 * retryable, 1 otherwise; a local answer that merely reports an error (a
 * failed job's status) prints as it is.
 */
export function renderCliResult(
	result: unknown,
	options: { local: boolean; unityTool?: string; localNames?: Iterable<string> },
): { text: string; exitCode: number } {
	const record = result && typeof result === "object" && !Array.isArray(result) ? result as Record<string, unknown> : null;
	const failed = options.local ? isFailedLocalResult(result) : typeof record?.error === "string";
	if (!failed) {
		const text = typeof result === "string" ? result : JSON.stringify(result, null, 2);
		const exitCode = typeof record?.error === "string" ? (record.retryable === true ? 3 : 1) : 0;
		return { text, exitCode };
	}
	const shaped = !options.local && options.unityTool
		? withLocalToolCandidates(record, options.unityTool, options.localNames ?? []) as Record<string, unknown>
		: record!;
	const envelope = withCliJobHint(resultErrorEnvelope(shaped, options.local ? {} : { transmitted: true }));
	return { text: cliHint(exactSchemaHint(JSON.stringify(envelope, null, 2))), exitCode: cliExitCode(envelope) };
}

/** The TOOL_DISABLED envelope for a tool UNITY_MCP_DISABLED_TOOLS blocks (as on the MCP side). */
export function disabledToolText(canonicalTool: string): string {
	return JSON.stringify(errorEnvelope(new LocalToolError("TOOL_DISABLED", `Tool ${canonicalTool} is disabled by UNITY_MCP_DISABLED_TOOLS.`)), null, 2);
}

// ─── Calls Unity holds as a job ───────────────────────────────
//
// When the editor is busy with other work, Unity turns a queued call into a
// job after about 15 s (UNITY_QUEUED_JOB_AFTER_MS) and answers EDITOR_BUSY
// with a jobId (job-state.ts: jobState, terminal:false, next). The call still
// runs later. `call` waits for such a job on the same editor and prints the
// tool's own answer; a job that is still pending when the CLI returns exits 4,
// which means: never re-send.

/** Exit code of a call whose work Unity accepted and still holds as a job. */
export const CLI_EXIT_JOB_PENDING = 4;

/** How long `call` follows a call Unity holds as a job, unless --job-wait says otherwise. */
export const CLI_JOB_WAIT_DEFAULT_MS = JOB_WAIT_MAX_MS;

/** Extend the initial strict source check inside Unity. The CLI must never
 * repeat the tool call or change the execution timeout of the snippet. */
export async function cliVerificationParams(
	tool: string, params: Record<string, unknown>, jobWaitMs: number,
	welcome: () => Promise<unknown>,
): Promise<Record<string, unknown>> {
	if (tool !== "run_command" || params.ensureFresh !== true || params.report ||
		isDetachRequest(params) || Object.hasOwn(params, "verificationBudgetMs") ||
		!["run","replay"].includes(String(params.action ?? "run").trim().toLowerCase())) return params;
	const ownWait = typeof params.timeoutMs === "number" && params.timeoutMs > 0 ? params.timeoutMs : 30_000;
	if (!Number.isSafeInteger(jobWaitMs) || jobWaitMs <= ownWait) return params;
	const metadata = await welcome() as {tools?: Array<{name?: string; inputSchema?: {properties?: Record<string,unknown>}}> } | null;
	if (!Array.isArray(metadata?.tools)) return params;
	const run = metadata.tools.find(t => t?.name === "run_command" || t?.name === "unity_run_command");
	if (!Object.hasOwn(run?.inputSchema?.properties ?? {}, "verificationBudgetMs")) return params;
	return { ...params, verificationBudgetMs: jobWaitMs };
}

/**
 * Unity's side of a queued call, as the CLI help describes it. They mirror
 * the package's MCPServer constants (a test reads them there):
 * BlockedFailAfterMs, how long a call may wait behind known work before
 * Unity makes it a job and HeartbeatIntervalMs, how often it checks.
 */
export const UNITY_QUEUED_JOB_AFTER_MS = 15_000;
export const UNITY_BUSY_CHECK_MS = 1_500;

/**
 * Strips `--job-wait <ms>` from argv, wherever it is. The value is a whole
 * number of milliseconds; 0 does not follow a job: `call` exits 4 once Unity
 * makes the call one. Anything else throws a usage error.
 */
export function takeJobWaitFlag(argv: readonly string[]): { jobWaitMs: number; rest: string[] } {
	const index = argv.indexOf("--job-wait");
	if (index < 0) return { jobWaitMs: CLI_JOB_WAIT_DEFAULT_MS, rest: [...argv] };
	const value = argv[index + 1];
	const ms = value !== undefined && /^\d+$/.test(value.trim()) ? Number(value.trim()) : Number.NaN;
	if (!Number.isSafeInteger(ms)) {
		throw new Error(`--job-wait takes a whole number of milliseconds (0 does not follow a job: call exits 4 once Unity makes the call one), not ${value === undefined ? "nothing" : JSON.stringify(value)}. Nothing was sent.`);
	}
	return { jobWaitMs: ms, rest: [...argv.slice(0, index), ...argv.slice(index + 2)] };
}

function asRecord(value: unknown): Record<string, unknown> | null {
	return value && typeof value === "object" && !Array.isArray(value) ? value as Record<string, unknown> : null;
}

/** The jobId of an answer that leaves its work pending as a job: terminal:false and a `next` that names the job. */
function pendingJobId(envelope: Record<string, unknown>): string | null {
	if (envelope.terminal !== false) return null;
	const jobId = asRecord(envelope.next)?.jobId;
	return typeof jobId === "string" && jobId.length > 0 ? jobId : null;
}

/**
 * An envelope whose work Unity still holds as a job (an EDITOR_BUSY with a
 * jobId, run_command's TIMEOUT with continuationJobId): sending it again
 * would run the work twice.
 */
export function isPendingJobEnvelope(envelope: Record<string, unknown>): boolean {
	return pendingJobId(envelope) !== null;
}

/**
 * The exit code of a failure envelope: 4 while Unity still holds the work as
 * a job, 3 when the same call can succeed later, 1 otherwise. A pending job
 * is never 3, even if marked retryable: a script that retries on 3 would run
 * the work twice.
 */
export function cliExitCode(envelope: Record<string, unknown>): number {
	if (isPendingJobEnvelope(envelope)) return CLI_EXIT_JOB_PENDING;
	return envelope.retryable === true ? 3 : 1;
}

/**
 * A path as one shell argument: in double quotes, which PowerShell, cmd.exe
 * and POSIX shells all read with spaces and backslashes intact (JSON quoting
 * would double a Windows path's backslashes). JSON-quoted only if it holds a
 * double quote.
 */
function shellArg(value: string): string {
	return value.includes('"') ? JSON.stringify(value) : `"${value}"`;
}

function projectScope(project?: string | null): string {
	return project ? ` --project ${shellArg(project)}` : "";
}

/** The CLI command that waits for a job; `project` is the editor's project (--project keeps it on that editor). */
export function cliJobWaitCommand(jobId: string, project?: string | null): string {
	return `${CLI_COMMAND}${projectScope(project)} call unity_job '${JSON.stringify({ action: "wait", jobId })}'`;
}

/**
 * The same wait with its params on standard input. This form works in
 * Windows PowerShell 5.1, which strips the double quotes inside an inline
 * JSON argument.
 */
export function cliJobWaitStdinCommand(jobId: string, project?: string | null): string {
	return `'${JSON.stringify({ action: "wait", jobId })}' | ${CLI_COMMAND}${projectScope(project)} call unity_job -`;
}

/**
 * The wait for cmd.exe, which drops the double quotes of an argument but keeps
 * those echo prints. Job ids hold only letters, digits, '.', '_' and '-', so
 * echo passes them unchanged.
 */
export function cliJobWaitCmdCommand(jobId: string, project?: string | null): string {
	return `echo ${JSON.stringify({ action: "wait", jobId })}| ${CLI_COMMAND}${projectScope(project)} call unity_job -`;
}

/** Every form of the wait, as the hints and the follow's first line print them. */
function cliJobWaitCommands(jobId: string, project?: string | null): string {
	return `${cliJobWaitCommand(jobId, project)} (in Windows PowerShell 5.1: ${cliJobWaitStdinCommand(jobId, project)}; in cmd.exe: ${cliJobWaitCmdCommand(jobId, project)})`;
}

/** The hint of a pending job envelope the CLI prints: the CLI's own follow-up instead of the MCP call. */
export function cliJobWaitHint(jobId: string, project?: string | null): string {
	return `Job ${jobId} is still pending in Unity: do NOT re-send the call. Wait for its result: ${cliJobWaitCommands(jobId, project)}`;
}

/** A pending job envelope with the CLI's hint (project from its routedTo); any other envelope unchanged. */
export function withCliJobHint<T extends Record<string, unknown>>(envelope: T): T {
	const jobId = pendingJobId(envelope);
	if (!jobId) return envelope;
	const project = (asRecord(envelope.routedTo) as Partial<RoutedTo> | null)?.project;
	return { ...envelope, hint: cliJobWaitHint(jobId, typeof project === "string" ? project : null) };
}

/**
 * Follow known work, including a running command with an explicit budget
 * whose Editor heartbeat fell behind. Dialogs, unknown stalls, detached
 * submissions and TIMEOUT continuations still exit 4 immediately.
 */
export function followableHeldJob(envelope: Record<string, unknown>, params: Record<string, unknown>): string | null {
	if (envelope.code !== "EDITOR_BUSY" || envelope.busyReason !== BUSY_REASON_KNOWN_WORK) return null;
	if (isDetachRequest(params)) return null;
	const jobId = pendingJobId(envelope);
	if (envelope.jobState === "queued") return jobId;
	const elapsed = envelope.elapsedMs;
	const budget = params.timeoutMs;
	if (envelope.jobState !== "running" || envelope.executing !== true || envelope.queued !== false ||
		envelope.heartbeatOverdue !== true || envelope.jobId !== jobId || envelope.blockedKind !== undefined ||
		envelope.state === "blocked_by_dialog" || envelope.securityPrompt || envelope.userActionRequired ||
		typeof elapsed !== "number" || !Number.isSafeInteger(elapsed) || elapsed < 0 ||
		typeof budget !== "number" || !Number.isSafeInteger(budget) || elapsed >= budget) return null;
	return jobId;
}

function describeMs(ms: number): string {
	if (ms >= 60_000 && ms % 60_000 === 0) return `${ms / 60_000} min`;
	return ms >= 1_000 ? `${Math.round(ms / 1_000)} s` : `${ms} ms`;
}

/** The stderr line written before `call` follows a job. It never starts with "{", so a parser that reads stderr's JSON skips it. */
export function followStartLine(unityTool: string, jobId: string, jobWaitMs: number, project?: string | null, runningMs?: number): string {
	const status = runningMs === undefined ? "is queued in Unity behind other work" :
		`is still running after ${describeMs(runningMs)} with an overdue Editor heartbeat`;
	return `[unity-mcp cli] ${unityTool} ${status} as job ${jobId}. ` +
		`Waiting up to ${describeMs(jobWaitMs)} for its result (--job-wait <ms> sets this; with --job-wait 0 call exits 4 here). ` +
		`Do not re-send it; if this wait is cut short, wait for it with: ${cliJobWaitCommands(jobId, project)}\n`;
}

/** The job state a unity_job wait progress message names ("Job <id> running: …"), or null. */
export function jobStateOfProgress(jobId: string, message: string | undefined): string | null {
	const prefix = `Job ${jobId} `;
	if (!message?.startsWith(prefix)) return null;
	return /^[^\s:]+/.exec(message.slice(prefix.length))?.[0] ?? null;
}

export interface FollowedJobOptions {
	unityTool: string;
	localNames?: Iterable<string>;
	/** How long the CLI followed the job, all waits together. */
	waitedMs: number;
	/** What the wait threw (JOB_PROJECT_MISMATCH, an unknown result): the job may still be pending. */
	followError?: unknown;
}

function errorFields(error: unknown): { code: string; error: string } {
	const record = asRecord(error);
	const code = typeof record?.code === "string" && record.code.length > 0 ? record.code : "FOLLOW_FAILED";
	return { code, error: error instanceof Error ? error.message : typeof record?.error === "string" ? record.error : String(error) };
}

/**
 * How `call` prints a job it followed (`held` is the EDITOR_BUSY envelope it
 * followed, `answer` the last unity_job wait answer):
 * - still pending (the wait timed out, stopped or threw): `held` with the
 *   job's latest state and the CLI hint, on stderr, exit 4. Once the job has
 *   moved on from the state `held` names, queued / executing follow the new
 *   state, and the give-up's editor state and "stays queued" error are gone;
 * - finished with the tool's answer: that answer as a synchronous call prints
 *   it, plus followedJob {jobId, jobState, waitedMs}, on stdout, exit 0/1/3;
 * - finished with an error the editor recorded instead: an envelope with
 *   followedJob on stderr. Dropped before it ran (executed:false) exits 3; a
 *   recorded failure (TOOL_EXCEPTION) or a cancel exits 1. A cancel with no
 *   result never ran (resultKnown:true) unless the record says it ran before
 *   a domain reload; a TIMEOUT frame (a run_command Task the job stopped
 *   tracking) may still be running (resultKnown:false);
 * - interrupted or unknown (the editor exited, JOB_NOT_FOUND, nothing
 *   recorded): an envelope on stderr with a top-level jobId and jobState,
 *   terminal:true and resultKnown:false, exit 1.
 * A finished answer has no top-level queued, and a top-level jobId only next
 * to terminal:true, so a caller does not read it as still pending.
 */
export function renderFollowedJob(
	answer: unknown,
	held: Record<string, unknown>,
	options: FollowedJobOptions,
): { text: string; exitCode: number; stream: "stdout" | "stderr" } {
	const jobId = pendingJobId(held) ?? String(held.jobId);
	const record = asRecord(answer);
	const routedTo = record?.routedTo ?? held.routedTo;
	const project = (asRecord(routedTo) as Partial<RoutedTo> | null)?.project ?? null;
	const state = typeof record?.state === "string" ? record.state : null;
	const json = (value: unknown) => JSON.stringify(value, null, 2);

	if (options.followError !== undefined || !record || record.terminal !== true) {
		const followError = options.followError !== undefined
			? errorFields(options.followError)
			: record && typeof record.error === "string" ? errorFields(record) : null;
		const actionHint = record?.actionRequired === true && typeof record.hint === "string" ? `${record.hint} ` : "";
		// `held` describes the call when Unity gave up on it (queued). Once the job has moved on
		// (running, reloading …), its queued / executing flags, the editor state it named and its
		// "stays queued" text are stale: say what the job is doing now instead.
		const moved = state !== null && state !== held.jobState;
		const { queued: _queued, executing: _executing, state: _editorState, ...heldRest } = held;
		const base = moved
			? {
				...heldRest,
				error: `${options.unityTool} is still pending in Unity as job ${jobId} (jobState ${state}); the CLI stopped waiting for it after ${describeMs(options.waitedMs)}.`,
				...((state === "queued" || state === "running") && { queued: state === "queued", executing: state === "running" }),
			}
			: held;
		const pending = {
			...base,
			...(state && { jobState: state }),
			...(record?.progress !== undefined && { progress: record.progress }),
			terminal: false,
			next: jobPollAction(jobId),
			waitedMs: options.waitedMs,
			...(typeof record?.waitTimedOut === "boolean" && { waitTimedOut: record.waitTimedOut }),
			...(typeof record?.waitStopped === "string" && { waitStopped: record.waitStopped }),
			...(record?.actionRequired === true && { actionRequired: true }),
			...(followError && { followError }),
			routedTo,
			hint: actionHint + cliJobWaitHint(jobId, project),
		};
		return { text: json(pending), exitCode: CLI_EXIT_JOB_PENDING, stream: "stderr" };
	}

	const followedJob = { jobId, jobState: state, waitedMs: options.waitedMs };
	if (record.result !== undefined) {
		// The tool's own answer, exactly as a call that was not held prints it.
		const result = asRecord(record.result) ? withRoutedTo({ ...(record.result as Record<string, unknown>), followedJob }, routedTo as RoutedTo) : record.result;
		return { ...renderCliResult(result, { local: false, unityTool: options.unityTool, localNames: options.localNames }), stream: "stdout" };
	}

	const note = typeof record.note === "string" ? record.note : undefined;
	const message = typeof record.error === "string" ? record.error : note;
	const recordedCode = typeof record.code === "string" && record.code.length > 0 ? record.code : null;
	// Never ran: dropped from the queue (SERVER_STOPPING, QUEUE_FULL) or canceled before it started.
	const neverRan = record.executed === false;
	if (state === "canceled" || neverRan || (state === "failed" && typeof record.error === "string")) {
		const canceled = state === "canceled";
		// Unity records no result for a call canceled while it was still queued: it never ran. Only a
		// job picked up again after a domain reload may have run before it was canceled; its record
		// says so (resumedAfterDomainReload, and a note that it may have partly run).
		const partlyRan = canceled && !neverRan && (record.resumedAfterDomainReload === true || /may have partly run/i.test(note ?? ""));
		// A TIMEOUT frame: the job stopped tracking a run_command Task that may still be running,
		// so the outcome stays open, as errorEnvelope reads such a frame.
		const mayStillRun = !canceled && !neverRan && (recordedCode === "TIMEOUT" || (record.awaitTimedOut === true && record.settledAfterTimeout !== true));
		const envelope = resultErrorEnvelope({
			error: message ?? (canceled ? `Job ${jobId} was canceled${partlyRan ? "" : " before it ran"}.` : `Job ${jobId} failed.`),
			code: canceled ? "CANCELED" : recordedCode ?? "TOOL_ERROR",
			// A drop before the call ran can be sent again as is; a cancel was asked for.
			retryable: neverRan && !canceled,
			resultKnown: !partlyRan && !mayStillRun,
			...(neverRan && { executed: false }),
			...(note && note !== message && { note }),
			...(partlyRan && { hint: "It may have partly run before it was canceled: check the state it changes before sending it again." }),
			...(mayStillRun && { hint: "Its work may still be running in Unity: the job stopped tracking it. Do NOT re-send it blindly; check the state it changes (read_console, the affected objects or files) first." }),
			followedJob,
			routedTo,
		}, { transmitted: true });
		return { text: cliHint(json(envelope)), exitCode: cliExitCode(envelope), stream: "stderr" };
	}

	// interrupted, unknown (EDITOR_EXITED, EDITOR_NOT_RUNNING, JOB_NOT_FOUND), or finished with nothing recorded.
	const envelope = {
		error: message ?? `Job ${jobId} ended ${state ?? "without a state"} and recorded no result.`,
		code: recordedCode ?? (state === "interrupted" ? "INTERRUPTED" : "JOB_OUTCOME_UNKNOWN"),
		retryable: false,
		resultKnown: false,
		transmitted: true,
		jobId,
		jobState: state,
		terminal: true,
		...(note && note !== message && { note }),
		hint: "Its outcome is unknown: it may have run in full, in part or not at all. Check the state it would have changed before you send it again.",
		routedTo,
	};
	return { text: json(envelope), exitCode: 1, stream: "stderr" };
}

/** Where `call <tool> [<params>]` takes its params from. */
export type CallParamsSource =
	| { kind: "none" }
	| { kind: "inline"; text: string }
	| { kind: "file"; path: string }
	| { kind: "stdin" };

/**
 * `-` and `@-` read standard input, `@<path>` reads a file, anything else is
 * inline JSON, and no argument (or an empty one) is `{}`. JSON never starts
 * with `@`, so a leading `@` always names a file; a file called `-` is `@./-`.
 * cmd.exe passes single quotes on, so '@params.json' and '-' inside one pair
 * of them mean the same as without.
 * Standard input is only read when asked for: the stdin of an agent's shell
 * or of CI is often a pipe that stays open and carries nothing.
 */
export function callParamsSource(arg: string | undefined): CallParamsSource {
	if (arg === undefined || arg === "") return { kind: "none" };
	const value = /^'(@[\s\S]*|-)'$/.exec(arg)?.[1] ?? arg;
	if (value === "-" || value === "@-") return { kind: "stdin" };
	if (value.startsWith("@")) return { kind: "file", path: value.slice(1) };
	return { kind: "inline", text: arg };
}

/**
 * Params bytes from a file or standard input as text: UTF-8 with or without
 * a byte-order mark, or UTF-16 with one: FF FE (little-endian, what `>` and
 * Out-File write in Windows PowerShell 5.1) or FE FF (big-endian). Other
 * bytes, an odd number of UTF-16 bytes among them, give null, not text with
 * U+FFFD in it that would change the code a tool runs.
 */
export function decodeParamsText(bytes: Uint8Array): string | null {
	const littleEndian = bytes.length >= 2 && bytes[0] === 0xff && bytes[1] === 0xfe;
	const bigEndian = bytes.length >= 2 && bytes[0] === 0xfe && bytes[1] === 0xff;
	if (littleEndian || bigEndian) {
		if (bytes.length % 2 !== 0) return null;
		// A copy: swap16 works in place.
		const units = Buffer.from(bytes.subarray(2));
		return (bigEndian ? units.swap16() : units).toString("utf16le");
	}
	try {
		// Drops a UTF-8 byte-order mark.
		return new TextDecoder("utf-8", { fatal: true }).decode(bytes);
	} catch {
		return null;
	}
}

/**
 * How a shell likely mangled an inline params argument that is not valid
 * JSON, or null. It looks at the first key only: the quotes of a JSON key are
 * never escaped, while escaped quotes inside a value survive as plain ones
 * ('{"code":"Debug.Log(\"hi\");"}' reaches node as {code:Debug.Log("hi");}).
 * - "stripped": an object whose first key has no double quote in front of it
 *   ({a:b}, {0:1}, {my key:1}). Windows PowerShell 5.1 (and 7.0 to 7.2) pass
 *   '{"a":"b"}' to node that way, and so does cmd.exe with {"a":"b"}.
 * - "cmd-quoted": the same inside single quotes, as cmd.exe passes '{"a":"b"}'.
 * - "backslashes": \" escapes that arrived as written (PowerShell 7.3 and
 *   later, or single quotes in a POSIX shell).
 * JSON that parses, and an object whose first key is quoted, are never blamed
 * on a shell. Only the wording of the error depends on this: such input is
 * never repaired.
 */
export function shellQuoteDamage(text: string): "stripped" | "cmd-quoted" | "backslashes" | null {
	if (parsesAsJson(text)) return null;
	let t = text.trim();
	const singleQuoted = t.length >= 2 && t.startsWith("'") && t.endsWith("'");
	if (singleQuoted) t = t.slice(1, -1).trim();
	if (/^\{\s*\\"/.test(t)) return "backslashes";
	// The first character after "{" that is not white space: a first key's quote, or the "}" of {}.
	const first = /^\{\s*(\S)/.exec(t)?.[1];
	if (first === undefined || first === '"' || first === "}") return null;
	return singleQuoted ? "cmd-quoted" : "stripped";
}

/** Ways to pass params that no shell quoting can damage: for PowerShell and cmd.exe, or for cmd.exe alone. */
function paramsAlternatives(tool: string, shells: "powershell-and-cmd" | "cmd"): string {
	const cmd = [
		`  ${CLI_COMMAND} call ${tool} @params.json`,
		`  ${CLI_COMMAND} call ${tool} - < params.json`,
	];
	if (shells === "cmd") return ["Pass the params in a file instead:", ...cmd].join("\n");
	return [
		"Pass the params in a file or on standard input instead. In PowerShell, keep the quotes around '@params.json' (a bare @name is splatting). " +
			"Windows PowerShell 5.1 pipes text to node as ASCII (ü arrives as ?) unless $OutputEncoding is UTF-8, and PowerShell on Windows, 5.1 and 7 alike, " +
			"reads what the CLI prints in the console's code page (ü arrives as two other characters) unless [Console]::OutputEncoding is UTF-8. " +
			"The first line sets both for the session:",
		`  ${POWERSHELL_UTF8_LINE}`,
		`  ${CLI_COMMAND} call ${tool} '@params.json'`,
		`  '<json>' | ${CLI_COMMAND} call ${tool} -`,
		"In cmd.exe:",
		...cmd,
	].join("\n");
}

/**
 * Where params typed at a Windows console end: the offset of the first line
 * that holds only Ctrl+Z (0x1A), or -1 while no such line has arrived. libuv
 * versions that Node 22 ships pass Ctrl+Z, Enter on as the bytes 1A 0D 0A in
 * console line mode and keep reading, so `call <tool> -` stops at that line
 * itself and drops it, with anything after it.
 */
export function ctrlZLineOffset(bytes: Uint8Array): number {
	for (let i = bytes.indexOf(0x1a); i >= 0; i = bytes.indexOf(0x1a, i + 1)) {
		if (i > 0 && bytes[i - 1] !== 0x0a) continue;
		const next = bytes[i + 1];
		// Ctrl+Z, then the line's end (CR LF or LF), or the end of what has arrived so far.
		if (next === undefined || next === 0x0a || (next === 0x0d && (i + 2 === bytes.length || bytes[i + 2] === 0x0a))) return i;
	}
	return -1;
}

/** What the files and standard input behind `call` are read through; tests pass fakes. */
export interface CallParamsIo {
	/** The caller's folder: an @<path> is relative to it. */
	cwd: string;
	readFile(absolutePath: string): Uint8Array;
	readStdin(): Promise<Uint8Array>;
}

export type CallRequest = { ok: true; tool: string; params: Record<string, unknown> } | { ok: false; message: string };

/** A refusal for stderr. It always ends in "Nothing was sent.": no editor was contacted. */
function refusal(lines: string[]): { ok: false; message: string } {
	return { ok: false, message: lines.length === 1 ? `${lines[0]} Nothing was sent.` : [...lines, "Nothing was sent."].join("\n") };
}

function preview(text: string, max = 80): string {
	const flat = text.replace(/\s+/g, " ").trim();
	return flat.length > max ? `${flat.slice(0, max)}…` : flat;
}

function reason(err: unknown): string {
	return (err instanceof Error ? err.message : String(err)).replace(/\.$/, "");
}

/**
 * The tool name and params of `call <tool> [<params>]`, from the argument,
 * a file or standard input. Every check here runs before the CLI looks for
 * an editor, so a refusal neither dials one nor sends anything.
 */
export async function resolveCallRequest(argv: readonly string[], io: CallParamsIo): Promise<CallRequest> {
	const [tool, rawParams, ...extra] = argv;
	if (!tool) return { ok: false, message: "call requires a tool name. Run 'list' to see available tools." };
	const source = callParamsSource(rawParams);

	if (extra.length > 0) {
		// An object that does not parse, followed by more words: the shell cut it at a space.
		// A leading single quote that survived came through cmd.exe, which also splits '{"a": 1}'.
		const head = source.kind === "inline" ? source.text.trimStart() : "";
		const cmdQuoted = head.startsWith("'{");
		const split = source.kind === "inline" && (head.startsWith("{") || cmdQuoted) && !parsesAsJson(source.text);
		if (!split) {
			const noun = extra.length === 1 ? "argument" : "arguments";
			return refusal([`Unexpected ${noun} after the params of ${tool}: ${preview(extra.join(" "))}. call takes ${tool} ${CALL_PARAMS_SYNOPSIS}.`]);
		}
		if (cmdQuoted) {
			return refusal([
				`call takes the params as one argument, but ${argv.length - 1} arguments followed ${tool} (${preview(argv.slice(1).join(" "))}): ` +
					"the shell split the argument at a space. cmd.exe keeps single quotes and splits at the spaces inside them.",
				paramsAlternatives(tool, "cmd"),
			]);
		}
		return refusal([
			`call takes the params as one argument, but ${argv.length - 1} arguments followed ${tool} (${preview(argv.slice(1).join(" "))}): ` +
				"the shell split the argument at a space. Windows PowerShell 5.1 and cmd.exe do this to JSON that contains spaces, " +
				`ConvertTo-Json output and JSON written with \\" escapes included.`,
			paramsAlternatives(tool, "powershell-and-cmd"),
		]);
	}

	let text: string;
	let origin: string;
	if (source.kind === "none") {
		return { ok: true, tool, params: {} };
	} else if (source.kind === "inline") {
		text = source.text;
		origin = "argument";
	} else if (source.kind === "file") {
		if (source.path === "") return refusal(["'@' needs a file path, e.g. @params.json."]);
		const file = path.resolve(io.cwd, source.path);
		let bytes: Uint8Array;
		try {
			bytes = io.readFile(file);
		} catch (err) {
			const code = (err as NodeJS.ErrnoException | undefined)?.code;
			if (code === "ENOENT") {
				const relative = path.isAbsolute(source.path) ? "" : ` (@${source.path} is read relative to ${io.cwd})`;
				return refusal([`params file not found: ${file}${relative}.`]);
			}
			return refusal([`cannot read params file ${file}: ${code ?? reason(err)}.`]);
		}
		const decoded = decodeParamsText(bytes);
		if (decoded === null) return refusal([`params file ${file} is not UTF-8 text (UTF-16 with a byte-order mark is read too).`]);
		text = decoded;
		origin = `file ${file}`;
	} else {
		let bytes: Uint8Array;
		try {
			bytes = await io.readStdin();
		} catch (err) {
			return refusal([`cannot read the params from standard input: ${reason(err)}.`]);
		}
		const decoded = decodeParamsText(bytes);
		if (decoded === null) return refusal(["The params on standard input are not UTF-8 text (UTF-16 with a byte-order mark is read too)."]);
		// An empty pipe usually means the command feeding it failed.
		if (decoded.trim() === "") return refusal(["No params on standard input: '-' reads a JSON object from it."]);
		text = decoded;
		origin = "from standard input";
	}

	let parsed: unknown;
	try {
		parsed = JSON.parse(text);
	} catch (err) {
		const lines = [`params ${origin} is not valid JSON: ${reason(err)}.`];
		const damage = source.kind === "inline" ? shellQuoteDamage(text) : null;
		if (damage === "backslashes") {
			lines.push(`The double quotes arrived with backslashes in front of them: ${preview(text)}. PowerShell 7.3 and later pass double quotes to programs as written, so drop the backslashes.`);
		} else if (damage) {
			lines.push(
				`The JSON arrived without its double quotes: ${preview(text)}. ` +
					(damage === "cmd-quoted"
						? "cmd.exe keeps the single quotes and drops the double ones."
						: "Windows PowerShell 5.1 (and PowerShell 7.0 to 7.2) remove them from arguments passed to programs such as node, and so does cmd.exe."),
				paramsAlternatives(tool, damage === "cmd-quoted" ? "cmd" : "powershell-and-cmd"),
			);
		}
		return refusal(lines);
	}
	if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) {
		const got = parsed === null ? "null" : Array.isArray(parsed) ? "an array" : `a ${typeof parsed}`;
		return refusal([`params ${origin} must be a JSON object, e.g. '{"action":"list"}', not ${got}.`]);
	}
	return { ok: true, tool, params: parsed as Record<string, unknown> };
}

function parsesAsJson(text: string): boolean {
	try {
		JSON.parse(text);
		return true;
	} catch {
		return false;
	}
}
