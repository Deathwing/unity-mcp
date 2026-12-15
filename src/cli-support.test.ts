import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as fs from "node:fs";
import * as net from "node:net";
import { createInterface } from "node:readline";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
	callParamsSource,
	CLI_COMMAND,
	CLI_JOB_WAIT_DEFAULT_MS,
	CLI_LAUNCHER_PATH,
	cliCommandFor,
	cliExitCode,
	cliHint,
	cliVerificationParams,
	ctrlZLineOffset,
	decodeParamsText,
	disabledToolText,
	expandHomePath,
	followableHeldJob,
	followStartLine,
	isPendingJobEnvelope,
	jobStateOfProgress,
	LOCAL_TOOL_BRIDGE_WAIT_MS,
	localToolBridgeWaitMs,
	mcpOnlyToolMessage,
	misplacedPreflightMessage,
	POWERSHELL_UTF8_LINE,
	preserveSymlinksActive,
	renderCliResult,
	renderFollowedJob,
	resolveCallRequest,
	shellQuoteDamage,
	takeJobWaitFlag,
	takeProjectFlag,
	UNITY_BUSY_CHECK_MS,
	UNITY_QUEUED_JOB_AFTER_MS,
	withCliJobHint,
	type CallParamsIo,
	type CallRequest,
} from "./cli-support.js";
import { errorEnvelope, LocalToolError } from "./error-envelope.js";
import { JOB_WAIT_MAX_MS } from "./job-wait.js";
import { errorFromFrame, portFilePath, resolvedProjectPath } from "./unity-bridge.js";
import { summaryOmitsText } from "./tool-catalog.js";
import { staticToolSurfaceManage } from "./tool-surface.js";

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const escapeRegExp = (text: string): string => text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
/** The CLI's full command as a pattern. */
const CLI = escapeRegExp(CLI_COMMAND);

test("hints name the CLI by its launcher's full path: forward slashes on Windows, quoted only when a shell would read the path otherwise", () => {
	assert.equal(cliCommandFor("C:\\Users\\dev\\unity-mcp\\bin\\cli.cjs", { platform: "win32" }), "node C:/Users/dev/unity-mcp/bin/cli.cjs");
	assert.equal(cliCommandFor("C:\\Program Files\\unity-mcp\\bin\\cli.cjs", { platform: "win32" }), 'node "C:/Program Files/unity-mcp/bin/cli.cjs"');
	assert.equal(cliCommandFor("C:\\Tools\\a,b\\unity-mcp\\bin\\cli.cjs", { platform: "win32" }), 'node "C:/Tools/a,b/unity-mcp/bin/cli.cjs"', "PowerShell splits at a comma");
	assert.equal(cliCommandFor("C:\\Users\\Jürgen\\unity-mcp\\bin\\cli.cjs", { platform: "win32" }), 'node "C:/Users/Jürgen/unity-mcp/bin/cli.cjs"');
	assert.equal(cliCommandFor("C:\\Users\\RUNNER~1\\unity-mcp\\bin\\cli.cjs", { platform: "win32" }), "node C:/Users/RUNNER~1/unity-mcp/bin/cli.cjs", "an 8.3 short name needs no quotes");
	assert.equal(cliCommandFor("\\\\server\\share\\unity-mcp\\bin\\cli.cjs", { platform: "win32" }), "node //server/share/unity-mcp/bin/cli.cjs");
	assert.equal(cliCommandFor("/opt/unity-mcp/bin/cli.cjs", { platform: "linux" }), "node /opt/unity-mcp/bin/cli.cjs");
	// Off Windows in single quotes: in double quotes a POSIX shell would still expand $, ` and !.
	assert.equal(cliCommandFor("/Users/me/My Tools/unity-mcp/bin/cli.cjs", { platform: "darwin" }), "node '/Users/me/My Tools/unity-mcp/bin/cli.cjs'");
	assert.equal(cliCommandFor("/opt/tools$v2/unity-mcp/bin/cli.cjs", { platform: "linux" }), "node '/opt/tools$v2/unity-mcp/bin/cli.cjs'");
	assert.equal(cliCommandFor("/home/o'brien/unity-mcp/bin/cli.cjs", { platform: "linux" }), "node '/home/o'\\''brien/unity-mcp/bin/cli.cjs'");
	// On Windows in double quotes, the quoting PowerShell and cmd.exe share.
	assert.equal(cliCommandFor("C:\\Tools$v2\\unity-mcp\\bin\\cli.cjs", { platform: "win32" }), 'node "C:/Tools$v2/unity-mcp/bin/cli.cjs"');
	assert.equal(cliCommandFor("/opt/unity-mcp/bin/cli.cjs", { platform: "linux", preserveSymlinks: true }), "node --preserve-symlinks --preserve-symlinks-main /opt/unity-mcp/bin/cli.cjs");

	// Both flags, as arguments or in NODE_OPTIONS; one is not enough.
	assert.equal(preserveSymlinksActive(["--preserve-symlinks", "--preserve-symlinks-main"], undefined), true);
	assert.equal(preserveSymlinksActive([], "--require x.cjs --preserve-symlinks --preserve-symlinks-main"), true);
	assert.equal(preserveSymlinksActive(["--preserve-symlinks-main"], "--preserve-symlinks"), true);
	assert.equal(preserveSymlinksActive(["--preserve-symlinks-main"], undefined), false);
	assert.equal(preserveSymlinksActive([], "--preserve-symlinks-mainx --preserve-symlinks"), false);

	// This package's launcher, absolute.
	assert.ok(path.isAbsolute(CLI_LAUNCHER_PATH), CLI_LAUNCHER_PATH);
	assert.equal(path.relative(packageRoot, CLI_LAUNCHER_PATH), path.join("bin", "cli.cjs"));
	assert.ok(CLI_COMMAND.startsWith("node ") && /bin\/cli\.cjs["']?$/.test(CLI_COMMAND), CLI_COMMAND);
	if (process.platform === "win32") assert.ok(!CLI_COMMAND.includes("\\"), CLI_COMMAND);
});

// Regression: off Windows a launcher path that needs quotes got double quotes, inside which bash and zsh
// still expand $ and backticks, so `node "/opt/tools$v2/…/cli.cjs"` named /opt/tools/…/cli.cjs.
test("a POSIX shell reads the quoted launcher path as written", { skip: process.platform === "win32" && "POSIX shells; the Windows form is double-quoted for PowerShell and cmd.exe" }, () => {
	for (const launcher of ["/opt/tools$v2/unity-mcp/bin/cli.cjs", "/opt/x`id`/My Tools/unity-mcp/bin/cli.cjs", "/home/o'brien/a!b/unity-mcp/bin/cli.cjs", "/srv/a\\b \"c\"/unity-mcp/bin/cli.cjs"]) {
		const command = cliCommandFor(launcher, { platform: process.platform });
		assert.ok(command.startsWith("node "), command);
		// The shell prints the argument it would pass to node; v2 is set to show it stays unexpanded.
		const r = child_process.spawnSync("sh", ["-c", `printf '%s' ${command.slice("node ".length)}`], { encoding: "utf8", env: { ...process.env, v2: "EXPANDED" }, timeout: 30_000 });
		assert.equal(r.status, 0, r.stderr);
		assert.equal(r.stdout, launcher, command);
	}
});

test("a leading ~ or home variable in a CLI path is the home folder; a ~ anywhere else, ~user and a failed lookup leave the path as written", () => {
	for (const [label, resolve, home, cwd] of [
		["win32", path.win32.resolve, "C:\\Users\\me", "C:\\work"],
		["posix", path.posix.resolve, "/home/me", "/work"],
	] as const) {
		const project = (value: string, homeDir: () => string = () => home) => takeProjectFlag(["--project", value, "editors"], { homeDir, cwd, resolve }).projectPath;
		const sep = label === "win32" ? "\\" : "/";
		assert.equal(project("~/Game"), resolve(home, "Game"), label);
		assert.equal(project("~"), resolve(home), label);
		assert.equal(project("%USERPROFILE%/Game"), resolve(home, "Game"), label);
		assert.equal(project("$HOME/Game"), resolve(home, "Game"), label);
		assert.equal(project("${userHome}/Game"), resolve(home, "Game"), label);
		for (const asWritten of ["~user/Game", `.${sep}~${sep}Game`, "Game~", "Game/~/x"]) assert.equal(project(asWritten), resolve(cwd, asWritten), `${label}: ${asWritten}`);
		assert.equal(project("~/Game", () => {
			throw new Error("no account lookup here");
		}), resolve(cwd, "~/Game"), `${label}: the lookup failed`);
		// The flag anywhere, and taken out of the arguments.
		assert.deepEqual(takeProjectFlag(["call", "run_command", "--project", "~/Game", "{}"], { homeDir: () => home, cwd, resolve }), { projectPath: resolve(home, "Game"), rest: ["call", "run_command", "{}"] });
		assert.deepEqual(takeProjectFlag(["editors"], { homeDir: () => home, cwd, resolve }), { rest: ["editors"] });
		assert.throws(() => takeProjectFlag(["editors", "--project"], { homeDir: () => home, cwd, resolve }), /--project requires a path\./);
	}
	// A backslash after ~ is a separator on Windows.
	assert.equal(takeProjectFlag(["--project", "~\\Game"], { homeDir: () => "C:\\Users\\me", cwd: "C:\\work", resolve: path.win32.resolve }).projectPath, "C:\\Users\\me\\Game");
	assert.equal(expandHomePath("/abs/Game", () => {
		throw new Error("never asked: no home variable");
	}), "/abs/Game");
	assert.equal(expandHomePath("~/Game", () => ""), "~/Game", "no home folder to put there");
});

// Regression: every CLI local tool waited ~15 s for the bridge when no
// editor was up.
test("only bridge-reporting local tools wait, and only for a live editor", () => {
	assert.equal(localToolBridgeWaitMs("unity_get_status", 1), LOCAL_TOOL_BRIDGE_WAIT_MS);
	assert.equal(localToolBridgeWaitMs("unity_doctor", 2), LOCAL_TOOL_BRIDGE_WAIT_MS);
	assert.equal(localToolBridgeWaitMs("unity_job", 1), LOCAL_TOOL_BRIDGE_WAIT_MS, "job status talks through the bridge");
	assert.equal(localToolBridgeWaitMs("unity_profile_player", 1), LOCAL_TOOL_BRIDGE_WAIT_MS);
	assert.equal(localToolBridgeWaitMs("unity_profile_player", 0), 0);
	assert.ok(LOCAL_TOOL_BRIDGE_WAIT_MS <= 5_000);
	assert.equal(localToolBridgeWaitMs("unity_get_status", 0), 0, "no editor up: nothing to wait for");
	for (const tool of ["unity_list_editors", "unity_docs", "unity_editor_log", "unity_install_package", "unity_manage_tools"]) {
		assert.equal(localToolBridgeWaitMs(tool, 1), 0, tool);
	}
});

// Regression: unity_call / unity_list_tools / pipeline:* are MCP-only, and
// the CLI's error pointed at unity_list_tools.
test("MCP-only names get the CLI's own spelling", () => {
	assert.match(String(mcpOnlyToolMessage("unity_call")), new RegExp(`${CLI} call <tool>`));
	assert.match(String(mcpOnlyToolMessage("call")), new RegExp(`${CLI} call <tool>`));
	assert.match(String(mcpOnlyToolMessage("list_tools")), new RegExp(`${CLI} list`));
	assert.match(String(mcpOnlyToolMessage("pipeline:lighting.bake")), new RegExp(`${CLI} call unity_pipeline '\\{"action":"call","command":"lighting\\.bake"`));
	for (const name of ["unity_call", "list_tools", "pipeline:lighting.bake"]) assert.doesNotMatch(String(mcpOnlyToolMessage(name)), /cli\.ts/, name);
	assert.equal(mcpOnlyToolMessage("run_command"), null);
	assert.equal(mcpOnlyToolMessage("unity_pipeline"), null, "the local pipeline tool works from the CLI");
});

test("cliHint rewrites unity_list_tools hints in JSON text to the CLI's list command", () => {
	const hintOf = (json: string, command?: string) => (JSON.parse(cliHint(json, command)) as { hint: string }).hint;
	assert.equal(hintOf(JSON.stringify({ hint: "Did you mean 'manage_scene'? Use unity_list_tools for the live catalog." })), `Did you mean 'manage_scene'? Use ${CLI_COMMAND} list for the live catalog.`);
	const json = JSON.stringify({ hint: 'Fix the listed argProblems and retry; unity_list_tools {includeSchemas:true, filter:"manage_scene"} shows the schema.' }, null, 2);
	assert.ok(hintOf(json).endsWith(`retry; ${CLI_COMMAND} list --schemas --tools manage_scene shows the schema.`), "the plugin's schema-of-one-tool hint becomes an exact-name listing");
	assert.doesNotMatch(cliHint(json), /unity_list_tools/);
	const exact = JSON.stringify({ hint: 'unity_list_tools {includeSchemas:true, tools:["manage_build"]} shows the schema.' });
	assert.equal(hintOf(exact), `${CLI_COMMAND} list --schemas --tools manage_build shows the schema.`);
	// A quoted path, a backslash and $ patterns: the text stays JSON and holds the command as written.
	const odd = 'node "C:/Program Files/$&x/$1/bin/cli.cjs"';
	for (const text of [json, exact, JSON.stringify({ hint: "Use unity_list_tools." })]) {
		assert.ok(hintOf(text, odd).includes(`${odd} list`), hintOf(text, odd));
	}
	assert.equal(hintOf(JSON.stringify({ hint: "Use unity_list_tools." }), "node C:\\x\\bin\\cli.cjs"), "Use node C:\\x\\bin\\cli.cjs list.");
});

test("CLI results: a failed result is the MCP envelope with CLI hints; exit codes follow retryable", () => {
	// The plugin's INVALID_ARGS is a RESULT: its substring schema hint becomes an exact-name CLI listing.
	const invalid = renderCliResult({
		error: "Invalid arguments for manage_scene.", code: "INVALID_ARGS", retryable: false,
		suggestion: 'Fix the listed argProblems and retry; unity_list_tools {includeSchemas:true, filter:"manage_scene"} shows the schema.',
	}, { local: false, unityTool: "manage_scene", localNames: [] });
	assert.equal(invalid.exitCode, 1);
	const env = JSON.parse(invalid.text) as Record<string, unknown>;
	assert.equal(env.code, "INVALID_ARGS");
	assert.equal(env.resultKnown, true);
	assert.equal(env.transmitted, true);
	assert.ok(String(env.hint).includes(`${CLI_COMMAND} list --schemas --tools manage_scene`), String(env.hint));
	assert.doesNotMatch(invalid.text, /unity_list_tools|filter:/);

	// A code-less error result gets TOOL_ERROR; an unknown tool gets the matching local tools.
	const unknown = JSON.parse(renderCliResult({ error: "Unknown tool: status", code: "UNKNOWN_TOOL", retryable: false }, { local: false, unityTool: "status", localNames: ["unity_get_status", "unity_doctor"] }).text) as Record<string, unknown>;
	assert.deepEqual(unknown.candidates, [{ tool: "unity_get_status", source: "local" }]);
	assert.equal(JSON.parse(renderCliResult({ error: "odd" }, { local: false }).text).code, "TOOL_ERROR");

	// A still-running result: not retryable, outcome open.
	const running = renderCliResult({ success: false, code: "TIMEOUT", retryable: false, taskStillRunning: true, continuationJobId: "c-2", error: "t" }, { local: false });
	assert.equal(JSON.parse(running.text).resultKnown, false);
	assert.equal(renderCliResult({ error: "busy", code: "EDITOR_BUSY", retryable: true }, { local: false }).exitCode, 3);

	// Local tools: success:false is normalized; an answer that only reports an error keeps its shape and exit code.
	const player = renderCliResult({ success: false, code: "PLAYER_UNREACHABLE", error: "no answer", retryable: true, commandSent: false }, { local: true });
	assert.equal(player.exitCode, 3);
	assert.equal(JSON.parse(player.text).resultKnown, true);
	const failedJob = renderCliResult({ jobId: "j", state: "failed", terminal: true, error: "boom", code: "TOOL_EXCEPTION" }, { local: true });
	assert.equal(failedJob.exitCode, 1);
	assert.equal(JSON.parse(failedJob.text).resultKnown, undefined, "a job description is printed as it is");
	assert.deepEqual(renderCliResult({ ok: true }, { local: false }), { text: JSON.stringify({ ok: true }, null, 2), exitCode: 0 });

	const disabled = JSON.parse(disabledToolText("unity_manage_build")) as Record<string, unknown>;
	assert.equal(disabled.code, "TOOL_DISABLED");
	assert.equal(disabled.retryable, false);
	assert.equal(disabled.resultKnown, true);
});

const routedTo = { project: "/work/SpaceGame", port: 52719, pid: 4242 };
const waitCommand = (jobId: string) => `${CLI_COMMAND} --project "/work/SpaceGame" call unity_job '{"action":"wait","jobId":"${jobId}"}'`;
// The same wait with its params on standard input, which works in Windows PowerShell 5.1.
const waitStdinCommand = (jobId: string) => `'{"action":"wait","jobId":"${jobId}"}' | ${CLI_COMMAND} --project "/work/SpaceGame" call unity_job -`;
// And for cmd.exe, which keeps the double quotes echo prints (measured).
const waitCmdCommand = (jobId: string) => `echo {"action":"wait","jobId":"${jobId}"}| ${CLI_COMMAND} --project "/work/SpaceGame" call unity_job -`;
const waitCommands = (jobId: string) => `${waitCommand(jobId)} (in Windows PowerShell 5.1: ${waitStdinCommand(jobId)}; in cmd.exe: ${waitCmdCommand(jobId)})`;

/** The envelope the CLI builds from the editor's give-up frame for a call queued behind known work. */
function heldEnvelope(frame: Record<string, unknown> = {}): Record<string, unknown> {
	const err = errorFromFrame({
		id: "a1-b2-1", code: "EDITOR_BUSY", retryable: false, busyReason: "busy", queued: true, executing: false, state: "ready",
		jobId: "a1-b2-1", jobState: "queued", terminal: false,
		error: "Unity's main thread is busy with known work. This call stays queued and runs once the editor gets to it; it is now tracked as job 'a1-b2-1'. Do NOT re-send the call.",
		...frame,
	});
	return { ...errorEnvelope(err), routedTo };
}

// Regression: a call Unity held as a job exited 1, like any hard failure,
// with a hint in MCP syntax.
test("CLI exit codes: a pending job is 4, never 3", () => {
	const timeout = renderCliResult({
		success: false, error: "The 30000 ms await budget ran out; the Task is still running.", code: "TIMEOUT", retryable: false,
		taskStillRunning: true, continuationJobId: "c-2", routedTo,
	}, { local: false, unityTool: "run_command", localNames: [] });
	assert.equal(timeout.exitCode, 4);
	const timeoutEnvelope = JSON.parse(timeout.text) as Record<string, unknown>;
	assert.equal(timeoutEnvelope.resultKnown, false);
	assert.equal(timeoutEnvelope.hint, `Job c-2 is still pending in Unity: do NOT re-send the call. Wait for its result: ${waitCommands("c-2")}`);

	const held = heldEnvelope();
	assert.equal(isPendingJobEnvelope(held), true);
	assert.equal(cliExitCode(held), 4);
	assert.equal(cliExitCode({ ...held, retryable: true }), 4, "a pending job is never 3: a retry would run it twice");
	const hinted = withCliJobHint(held);
	assert.match(String(hinted.hint), /^Job a1-b2-1 is still pending in Unity: do NOT re-send the call\./);
	assert.ok(String(hinted.hint).endsWith(waitCommands("a1-b2-1")), String(hinted.hint));
	assert.doesNotMatch(String(hinted.hint), /unity_job \{action/, "the CLI form, not the MCP one");
	const unscoped: Record<string, unknown> = { ...held, routedTo: { project: null, port: null, pid: null } };
	assert.equal(withCliJobHint(unscoped).hint,
		`Job a1-b2-1 is still pending in Unity: do NOT re-send the call. Wait for its result: ${CLI_COMMAND} call unity_job '{"action":"wait","jobId":"a1-b2-1"}'` +
		` (in Windows PowerShell 5.1: '{"action":"wait","jobId":"a1-b2-1"}' | ${CLI_COMMAND} call unity_job -;` +
		` in cmd.exe: echo {"action":"wait","jobId":"a1-b2-1"}| ${CLI_COMMAND} call unity_job -)`);
	// Through the printed envelope (JSON), a quoted launcher path stays one string.
	const printed = JSON.parse(cliHint(JSON.stringify(withCliJobHint(held), null, 2))) as Record<string, unknown>;
	assert.equal(printed.hint, withCliJobHint(held).hint);

	// An older package queues the call without a job handle: nothing to wait for, so 1 as before.
	const untracked = heldEnvelope({ jobId: undefined, jobState: undefined, terminal: undefined });
	assert.equal(isPendingJobEnvelope(untracked), false);
	assert.equal(cliExitCode(untracked), 1);
	assert.equal(withCliJobHint(untracked), untracked);
	assert.equal(cliExitCode(errorEnvelope(errorFromFrame({ id: "x", code: "EDITOR_BUSY", retryable: true, busyReason: "settling", error: "Unity is settling." }))), 3);
	assert.equal(cliExitCode({ jobId: "j", state: "failed", terminal: true, error: "boom", code: "TOOL_EXCEPTION", retryable: false }), 1);
});

test("strict CLI runs can spend the wait budget in a single supported request", async () => {
	const ready = async () => ({tools: [{name:"run_command",inputSchema:{properties:{verificationBudgetMs:{type:"number"}}}}]});
	const params = { ensureFresh:true, code:"return 1;", timeoutMs:5000 };
	assert.deepEqual(await cliVerificationParams("run_command",params,600000,ready),
		{...params,verificationBudgetMs:600000});
	assert.deepEqual(await cliVerificationParams("run_command",{ensureFresh:true,action:"replay",id:"a"},90000,ready),
		{ensureFresh:true,action:"replay",id:"a",verificationBudgetMs:90000});
	assert.deepEqual(Object.keys(params),["ensureFresh","code","timeoutMs"]);
	for(const old of [null,{}, {tools:[{name:"run_command",inputSchema:{properties:{}}}]}])
		assert.equal(await cliVerificationParams("run_command",params,600000,async()=>old),params);
	const unexpected = async () => { throw Error("unnecessary handshake"); };
	for (const values of [{ensureFresh:false},{ensureFresh:true,report:true},{...params,detach:true},
		{...params,verificationBudgetMs:9000},{...params,action:"get"}])
		assert.equal(await cliVerificationParams("run_command",values,600000,unexpected),values);
	for(const budget of [0,1,5000])
		assert.equal(await cliVerificationParams("run_command",params,budget,unexpected),params);
	assert.equal(await cliVerificationParams("other",params,600000,unexpected),params);
});

test("--job-wait parsing", () => {
	assert.equal(CLI_JOB_WAIT_DEFAULT_MS, JOB_WAIT_MAX_MS);
	assert.equal(CLI_JOB_WAIT_DEFAULT_MS, 600_000);
	assert.deepEqual(takeJobWaitFlag(["call", "run_command", "{}"]), { jobWaitMs: 600_000, rest: ["call", "run_command", "{}"] });
	assert.deepEqual(takeJobWaitFlag(["--job-wait", "0", "call", "run_command"]), { jobWaitMs: 0, rest: ["call", "run_command"] });
	assert.deepEqual(takeJobWaitFlag(["call", "run_command", "--job-wait", "0", "{}"]), { jobWaitMs: 0, rest: ["call", "run_command", "{}"] });
	assert.deepEqual(takeJobWaitFlag(["call", "run_command", "{}", "--job-wait", "2500"]), { jobWaitMs: 2500, rest: ["call", "run_command", "{}"] });
	for (const bad of [["--job-wait", "-1"], ["--job-wait", "abc"], ["--job-wait", "1.5"], ["--job-wait", ""], ["--job-wait"]]) {
		assert.throws(() => takeJobWaitFlag(["call", "run_command", ...bad]), /--job-wait takes a whole number of milliseconds \(0 does not follow a job: call exits 4 once Unity makes the call one\).*Nothing was sent\./, bad.join(" "));
	}
});

test("only a call queued behind known work is followed", () => {
	assert.equal(followableHeldJob(heldEnvelope(), { code: "return 1;" }), "a1-b2-1");
	assert.equal(followableHeldJob(heldEnvelope(), { code: "return 1;", detach: true }), null, "a detached submission is the caller's job");
	assert.equal(followableHeldJob(heldEnvelope({ busyReason: "blocked_by_dialog", state: "blocked_by_dialog" }), {}), null, "a dialog needs an answer, not a wait");
	assert.equal(followableHeldJob(heldEnvelope({ busyReason: "stalled", state: "stalled" }), {}), null);
	assert.equal(followableHeldJob(heldEnvelope({ queued: false, executing: true, jobState: "running" }), {}), null, "an executing call is the work itself");
	assert.equal(followableHeldJob(heldEnvelope({ jobId: undefined, jobState: undefined, terminal: undefined }), {}), null);
	const timeout = errorEnvelope(errorFromFrame({ id: "c-2", code: "TIMEOUT", retryable: false, taskStillRunning: true, continuationJobId: "c-2", error: "t" }));
	assert.equal(isPendingJobEnvelope(timeout), true);
	assert.equal(followableHeldJob(timeout, {}), null, "the caller chose timeoutMs");

	// A unity_job wait that ends before the job does keeps the exit code it had before held calls were followed.
	assert.equal(renderCliResult({ jobId: "j", state: "running", terminal: false, waitTimedOut: true, next: { tool: "unity_job", action: "wait", jobId: "j" } }, { local: true }).exitCode, 0);
	assert.equal(renderCliResult({ jobId: "j", state: "unreachable", terminal: false, code: "EDITOR_NOT_RUNNING", error: "No editor.", next: { tool: "unity_job", action: "wait", jobId: "j" } }, { local: true }).exitCode, 1);

	assert.equal(jobStateOfProgress("j-1", "Job j-1 running: Building — Compiling scripts 40% (waited 12s)"), "running");
	assert.equal(jobStateOfProgress("j-1", "Job j-1 queued (waited 5s)"), "queued");
	assert.equal(jobStateOfProgress("j-1", "Job j-10 queued (waited 5s)"), null);
	assert.equal(jobStateOfProgress("j-1", undefined), null);

	const line = followStartLine("run_command", "a1-b2-1", 600_000, "/work/SpaceGame");
	assert.ok(!line.startsWith("{") && line.endsWith("\n") && line.split("\n").length === 2, line);
	assert.match(line, /job a1-b2-1/);
	assert.match(line, /up to 10 min/);
	assert.match(line, /--job-wait <ms> sets this; with --job-wait 0 call exits 4 here/);
	assert.doesNotMatch(line, /returns at once/);
	assert.match(line, /Do not re-send it/);
	assert.ok(line.includes(waitCommands("a1-b2-1")), line);
	assert.match(followStartLine("run_command", "j", 2_500), /up to 3 s/);
});

test("a followed job renders as the synchronous call would", () => {
	const held = withCliJobHint(heldEnvelope());
	const job = { jobId: "a1-b2-1", tool: "run_command", submittedAt: "2026-12-03T19:56:08.712Z", routedTo };
	const follow = (answer: unknown, extra: { followError?: unknown } = {}) =>
		renderFollowedJob(answer, held, { unityTool: "run_command", localNames: ["unity_get_status"], waitedMs: 2_500, ...extra });
	const parse = (rendered: { text: string }) => JSON.parse(rendered.text) as Record<string, unknown>;
	const followedJob = (jobState: string) => ({ jobId: "a1-b2-1", jobState, waitedMs: 2_500 });

	// The tool's own failure: printed as a synchronous answer, plus followedJob.
	const stale = follow({
		...job, state: "failed", terminal: true, waitedMs: 2_100, waitTimedOut: false,
		result: { error: "Script sources changed after the last compile. It was NOT run.", code: "STALE_ASSEMBLIES", retryable: true, invoked: false, compileRequested: true },
	});
	assert.deepEqual([stale.exitCode, stale.stream], [3, "stdout"]);
	const staleEnvelope = parse(stale);
	assert.equal(staleEnvelope.code, "STALE_ASSEMBLIES");
	assert.equal(staleEnvelope.resultKnown, true);
	assert.equal(staleEnvelope.retryable, true);
	assert.equal(staleEnvelope.invoked, false);
	assert.equal(staleEnvelope.compileRequested, true);
	assert.deepEqual(staleEnvelope.followedJob, followedJob("failed"));
	assert.deepEqual(staleEnvelope.routedTo, routedTo);
	for (const key of ["jobId", "queued", "terminal", "next", "jobState"]) assert.equal(staleEnvelope[key], undefined, `no top-level ${key}: it is not pending`);

	const completed = follow({ ...job, state: "completed", terminal: true, result: { success: true, value: 2 } });
	assert.deepEqual([completed.exitCode, completed.stream], [0, "stdout"]);
	assert.deepEqual(parse(completed), { routedTo, success: true, value: 2, followedJob: followedJob("completed") });

	// A failure the editor recorded instead of a result.
	const exception = follow({ ...job, state: "failed", terminal: true, error: "NullReferenceException in ShipController.Start", code: "TOOL_EXCEPTION" });
	assert.deepEqual([exception.exitCode, exception.stream], [1, "stderr"]);
	const exceptionEnvelope = parse(exception);
	assert.deepEqual([exceptionEnvelope.code, exceptionEnvelope.resultKnown, exceptionEnvelope.retryable], ["TOOL_EXCEPTION", true, false]);
	assert.deepEqual(exceptionEnvelope.followedJob, followedJob("failed"));
	assert.equal(exceptionEnvelope.jobId, undefined);

	const dropped = follow({ ...job, state: "failed", terminal: true, error: "The server stopped before the call ran.", code: "SERVER_STOPPING", executed: false });
	assert.deepEqual([dropped.exitCode, dropped.stream], [3, "stderr"]);
	const droppedEnvelope = parse(dropped);
	assert.deepEqual([droppedEnvelope.code, droppedEnvelope.retryable, droppedEnvelope.resultKnown, droppedEnvelope.executed], ["SERVER_STOPPING", true, true, false]);

	const canceledQueued = parse(follow({ ...job, state: "canceled", terminal: true, cancelRequested: true, executed: false }));
	assert.deepEqual([canceledQueued.code, canceledQueued.resultKnown, canceledQueued.retryable], ["CANCELED", true, false]);
	// Canceled while still queued (JobRegistry.MarkCanceled): no result and no executed:false, but it never ran.
	const canceledWhileQueued = follow({ ...job, state: "canceled", terminal: true, cancelRequested: true, finishedAt: "2026-12-03T19:56:20.000Z" });
	assert.deepEqual([canceledWhileQueued.exitCode, canceledWhileQueued.stream], [1, "stderr"]);
	const canceledWhileQueuedEnvelope = parse(canceledWhileQueued);
	assert.deepEqual([canceledWhileQueuedEnvelope.code, canceledWhileQueuedEnvelope.resultKnown, canceledWhileQueuedEnvelope.retryable], ["CANCELED", true, false]);
	assert.equal(canceledWhileQueuedEnvelope.error, "Job a1-b2-1 was canceled before it ran.");
	assert.match(String(canceledWhileQueuedEnvelope.hint), /^It was canceled on request/);
	assert.doesNotMatch(String(canceledWhileQueuedEnvelope.hint), /partly/);
	// Picked up again after a domain reload, then canceled (JobRegistry.CancelAdopted): it may have run before the reload.
	const canceledAfterReload = parse(follow({
		...job, state: "canceled", terminal: true, cancelRequested: true, resumedAfterDomainReload: true,
		note: "Canceled before the new domain picked it up again: it did NOT run again after the reload. It may have partly run before the reload: check the state it changes.",
	}));
	assert.deepEqual([canceledAfterReload.code, canceledAfterReload.resultKnown], ["CANCELED", false]);
	assert.match(String(canceledAfterReload.hint), /may have partly run/);
	const canceledAfterReloadNeverRan = parse(follow({
		...job, state: "canceled", terminal: true, cancelRequested: true, resumedAfterDomainReload: true, executed: false,
		note: "Canceled before the new domain picked it up again: it did NOT run again after the reload (and it never started before it).",
	}));
	assert.deepEqual([canceledAfterReloadNeverRan.resultKnown, canceledAfterReloadNeverRan.executed], [true, false]);

	// The job stopped tracking a timed-out run_command Task (JobRegistry.ExpireContinuations): it may still be running.
	const expired = follow({
		...job, state: "failed", terminal: true, awaitTimedOut: true, timedOutAfterMs: 30_000, code: "TIMEOUT",
		error: "The Task was still running 30 min after its 30000 ms await budget ran out; the job stopped tracking it. It may still be running: check the state it changes before sending a new call.",
		note: "Tracking of the timed-out Task stopped; its eventual result is not recorded.",
	});
	assert.deepEqual([expired.exitCode, expired.stream], [1, "stderr"]);
	const expiredEnvelope = parse(expired);
	assert.deepEqual([expiredEnvelope.code, expiredEnvelope.resultKnown, expiredEnvelope.retryable], ["TIMEOUT", false, false]);
	assert.match(String(expiredEnvelope.hint), /may still be running/);
	assert.doesNotMatch(String(expiredEnvelope.hint), /change the call/);
	// A timed-out Task that settled later recorded its real outcome: that is known.
	const settled = parse(follow({ ...job, state: "failed", terminal: true, awaitTimedOut: true, settledAfterTimeout: true, code: "TOOL_EXCEPTION", error: "NullReferenceException in ShipController.Start" }));
	assert.deepEqual([settled.code, settled.resultKnown], ["TOOL_EXCEPTION", true]);

	// Outcome unknown: it may have run.
	const outcomes: Array<[Record<string, unknown>, string]> = [
		[{ ...job, state: "interrupted", terminal: true, note: "A domain reload cut it off." }, "INTERRUPTED"],
		[{ jobId: "a1-b2-1", state: "unknown", terminal: true, success: false, code: "EDITOR_EXITED", error: "The job's outcome is unknown: the editor process exited.", resultKnown: false, routedTo }, "EDITOR_EXITED"],
		[{ success: false, code: "JOB_NOT_FOUND", error: "No job with id 'a1-b2-1'.", jobId: "a1-b2-1", state: "unknown", terminal: true, routedTo }, "JOB_NOT_FOUND"],
		[{ ...job, state: "completed", terminal: true }, "JOB_OUTCOME_UNKNOWN"],
	];
	for (const [answer, code] of outcomes) {
		const rendered = follow(answer);
		assert.deepEqual([rendered.exitCode, rendered.stream], [1, "stderr"], code);
		const envelope = parse(rendered);
		assert.deepEqual([envelope.code, envelope.resultKnown, envelope.retryable, envelope.jobId, envelope.terminal], [code, false, false, "a1-b2-1", true], code);
		assert.equal(cliExitCode(envelope), 1, code);
	}

	// Still pending at the bound: the EDITOR_BUSY envelope with the job's latest state, exit 4.
	const pending = follow({
		...job, state: "running", terminal: false, next: { tool: "unity_job", action: "wait", jobId: "a1-b2-1" },
		progress: { title: "Building", pct: 0.4 }, waitedMs: 600_000, waitTimedOut: true,
	});
	assert.deepEqual([pending.exitCode, pending.stream], [4, "stderr"]);
	const pendingEnvelope = parse(pending);
	assert.equal(pendingEnvelope.code, "EDITOR_BUSY");
	assert.equal(pendingEnvelope.resultKnown, false);
	assert.equal(pendingEnvelope.jobState, "running");
	assert.equal(pendingEnvelope.terminal, false);
	assert.deepEqual(pendingEnvelope.next, { tool: "unity_job", action: "wait", jobId: "a1-b2-1" });
	assert.equal(pendingEnvelope.waitTimedOut, true);
	assert.equal(pendingEnvelope.waitedMs, 2_500);
	assert.deepEqual(pendingEnvelope.progress, { title: "Building", pct: 0.4 });
	assert.ok(String(pendingEnvelope.hint).endsWith(waitCommands("a1-b2-1")));
	assert.equal(pendingEnvelope.followedJob, undefined);
	// The job has moved on from queued: the give-up's queued flag, editor state and "stays queued" text are gone.
	assert.deepEqual([pendingEnvelope.queued, pendingEnvelope.executing, pendingEnvelope.state], [false, true, undefined]);
	assert.equal(pendingEnvelope.error, "run_command is still pending in Unity as job a1-b2-1 (jobState running); the CLI stopped waiting for it after 3 s.");
	assert.equal(pendingEnvelope.busyReason, "busy");
	const reloading = parse(follow({ ...job, state: "reloading", terminal: false, waitTimedOut: true }));
	assert.deepEqual([reloading.jobState, reloading.queued, reloading.executing, reloading.state], ["reloading", undefined, undefined, undefined]);
	assert.match(String(reloading.error), /\(jobState reloading\)/);
	// Still queued: the give-up still describes it.
	const stillQueued = parse(follow({ ...job, state: "queued", terminal: false, waitTimedOut: true }));
	assert.deepEqual([stillQueued.jobState, stillQueued.queued, stillQueued.executing, stillQueued.state], ["queued", true, false, "ready"]);
	assert.match(String(stillQueued.error), /stays queued/);

	// The wait threw: the job may still be queued.
	const mismatch = follow(undefined, { followError: new LocalToolError("JOB_PROJECT_MISMATCH", "Job 'a1-b2-1' belongs to the editor for /work/Other.") });
	assert.deepEqual([mismatch.exitCode, mismatch.stream], [4, "stderr"]);
	const mismatchEnvelope = parse(mismatch);
	assert.deepEqual(mismatchEnvelope.followError, { code: "JOB_PROJECT_MISMATCH", error: "Job 'a1-b2-1' belongs to the editor for /work/Other." });
	assert.deepEqual([mismatchEnvelope.jobState, mismatchEnvelope.queued], ["queued", true]);

	// Stopped early because the scope needs fixing: that hint first, then the CLI follow-up.
	const stopped = parse(follow({
		jobId: "a1-b2-1", state: "unreachable", terminal: false, actionRequired: true, code: "PROJECT_SCOPE_RELEASED",
		hint: "Set UNITY_PROJECT_PATH to the project you work on.", error: "The bound project is gone.", waitStopped: "action_required", waitTimedOut: false, routedTo,
	}));
	assert.match(String(stopped.hint), /^Set UNITY_PROJECT_PATH to the project you work on\. Job a1-b2-1 is still pending/);
	assert.deepEqual([stopped.jobState, stopped.waitStopped, stopped.actionRequired], ["unreachable", "action_required", true]);
	assert.deepEqual(stopped.followError, { code: "PROJECT_SCOPE_RELEASED", error: "The bound project is gone." });
});

test("static manage_tools warns about unknown tags instead of accepting them silently", async () => {
	const offline = await staticToolSurfaceManage({ action: "activate", tags: ["bogus", "setup"] }) as Record<string, unknown>;
	const warnings = offline.warnings as string[];
	assert.equal(warnings.length, 1);
	assert.match(warnings[0], /Unknown tag\(s\): bogus/);
	assert.match(warnings[0], /not connected/);
	assert.doesNotMatch(warnings[0], /Unknown tag\(s\):[^—]*setup/);

	const online = await staticToolSurfaceManage({ action: "activate", tags: ["prefabs", "scripts", "nope"] }, { unityTags: async () => ["prefabs", "scripts/eval"] }) as Record<string, unknown>;
	assert.match((online.warnings as string[])[0], /Unknown tag\(s\): nope — no local or Unity tool/);
	const clean = await staticToolSurfaceManage({ action: "activate", tags: ["prefabs"] }, { unityTags: async () => ["prefabs"] }) as Record<string, unknown>;
	assert.equal(clean.warnings, undefined);
	assert.equal((await staticToolSurfaceManage({ action: "status" }) as Record<string, unknown>).warnings, undefined);
});

test("call params: @file, - and @- choose the source; anything else is inline", () => {
	assert.deepEqual(callParamsSource(undefined), { kind: "none" });
	assert.deepEqual(callParamsSource(""), { kind: "none" });
	assert.deepEqual(callParamsSource("-"), { kind: "stdin" });
	assert.deepEqual(callParamsSource("@-"), { kind: "stdin" });
	assert.deepEqual(callParamsSource("@params.json"), { kind: "file", path: "params.json" });
	assert.deepEqual(callParamsSource("@./-"), { kind: "file", path: "./-" }, "a file called - is @./-");
	assert.deepEqual(callParamsSource("@"), { kind: "file", path: "" }, "refused when read");
	assert.deepEqual(callParamsSource('{"a":1}'), { kind: "inline", text: '{"a":1}' });
	// cmd.exe passes single quotes on.
	assert.deepEqual(callParamsSource("'@params.json'"), { kind: "file", path: "params.json" });
	assert.deepEqual(callParamsSource("'-'"), { kind: "stdin" });
	assert.deepEqual(callParamsSource("'@-'"), { kind: "stdin" });
	assert.deepEqual(callParamsSource("'{a:1}'"), { kind: "inline", text: "'{a:1}'" });
	assert.deepEqual(callParamsSource("'@params.json"), { kind: "inline", text: "'@params.json" }, "only a whole pair");
});

test("params text: UTF-8 with or without a byte-order mark and UTF-16 with one; other bytes are refused", () => {
	assert.equal(decodeParamsText(Buffer.from('{"a":"ü"}')), '{"a":"ü"}');
	assert.equal(decodeParamsText(Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from('{"a":1}')])), '{"a":1}', "the UTF-8 mark is dropped");
	// What `>` and Out-File write in Windows PowerShell 5.1.
	assert.equal(decodeParamsText(Buffer.from('﻿{"a":"ü"}', "utf16le")), '{"a":"ü"}');
	// UTF-16BE with FE FF, what Out-File -Encoding BigEndianUnicode writes.
	const bigEndian = Buffer.from('﻿{"a":"ü → ok"}', "utf16le").swap16();
	assert.deepEqual([...bigEndian.subarray(0, 4)], [0xfe, 0xff, 0x00, 0x7b]);
	assert.equal(decodeParamsText(bigEndian), '{"a":"ü → ok"}');
	assert.equal(decodeParamsText(Buffer.from([0xfe, 0xff, 0x00, 0x7b, 0x00])), null, "half a UTF-16 unit");
	assert.equal(decodeParamsText(Buffer.from([0xff, 0xfe, 0x7b, 0x00, 0x7d])), null, "half a UTF-16 unit");
	// Windows-1252 {"a":"ü"}: refused rather than read with a replacement character.
	assert.equal(decodeParamsText(Buffer.from([0x7b, 0x22, 0x61, 0x22, 0x3a, 0x22, 0xfc, 0x22, 0x7d])), null);
});

/** A CallParamsIo over in-memory files (keyed by absolute path) and standard input. */
function fakeParamsIo(files: Record<string, string | Uint8Array> = {}, stdin?: string | Uint8Array): CallParamsIo & { reads: string[] } {
	const reads: string[] = [];
	return {
		cwd: path.resolve("/work/SpaceGame"),
		reads,
		readFile(file) {
			reads.push(file);
			const content = files[file];
			if (content === undefined) throw Object.assign(new Error(`ENOENT: no such file or directory, open '${file}'`), { code: "ENOENT" });
			return typeof content === "string" ? Buffer.from(content) : content;
		},
		async readStdin() {
			if (stdin === undefined) throw new Error("standard input was read without '-'");
			return typeof stdin === "string" ? Buffer.from(stdin) : stdin;
		},
	};
}

function refusalOf(request: CallRequest): string {
	assert.equal(request.ok, false, JSON.stringify(request));
	return (request as { message: string }).message;
}

// Regression: Windows PowerShell 5.1 passed '{"code":"return 1;"}' to the CLI
// as {code:return 1;}, and the CLI only said the JSON was invalid.
test("inline JSON without its double quotes names Windows PowerShell 5.1 and the @file and - forms", async () => {
	// What 5.1 delivers: escaped quotes inside a value arrive as plain ones, so a quote can be left
	// ('{"code":"Debug.Log(\"hi\");"}' arrives as {code:Debug.Log("hi");}). The last one is
	// ConvertTo-Json's indented output.
	const delivered = [
		"{code:return 1;}", "{name:,x:1}", "{hosts:[codex],dryRun:true}",
		'{code:return "hi";}', '{code:Debug.Log("hi");}', "{0:1}", "{my key:1}", "{\r\n    code:  return\r\n}",
	];
	for (const stripped of delivered) {
		assert.equal(shellQuoteDamage(stripped), "stripped", stripped);
		const message = refusalOf(await resolveCallRequest(["run_command", stripped], fakeParamsIo()));
		assert.match(message, /not valid JSON/, stripped);
		assert.match(message, /Windows PowerShell 5\.1/, stripped);
		assert.match(message, /'@params\.json'/, stripped);
		assert.ok(message.includes(`\n  '<json>' | ${CLI_COMMAND} call run_command -\n`), stripped);
		assert.ok(message.includes(`\n  ${CLI_COMMAND} call run_command '@params.json'\n`), stripped);
		// 5.1 pipes ASCII by default, and PowerShell 5.1 and 7 read the answer in the console's code page:
		// one line sets both, above the forms it is for.
		assert.ok(message.includes(`sets both for the session:\n  ${POWERSHELL_UTF8_LINE}\n  ${CLI_COMMAND} call run_command '@params.json'`), stripped);
		assert.match(message, /\[Console\]::OutputEncoding is UTF-8/, stripped);
		assert.match(message, /5\.1 and 7 alike/, stripped);
		// cmd.exe with {"a":"b"} delivers the same, and its own forms differ.
		assert.match(message, /cmd\.exe/, stripped);
		assert.match(message, /call run_command @params\.json\n/, stripped);
		assert.match(message, /call run_command - < params\.json/, stripped);
		assert.match(message, /Nothing was sent\.$/, stripped);
	}
	// JSON that parses, or whose first key is quoted, is never blamed on a shell.
	for (const notDamaged of ['{"a":1}', '{"a":}', '{"a":1,b:2}', "{}", "{", ' { "code": "return', "[1,2]", "null", "'{}'"]) {
		assert.equal(shellQuoteDamage(notDamaged), null, notDamaged);
	}
	const cmd = refusalOf(await resolveCallRequest(["run_command", "'{code:return 1;}'"], fakeParamsIo()));
	assert.match(cmd, /cmd\.exe keeps the single quotes/);
	assert.match(cmd, /call run_command @params\.json/);
	assert.doesNotMatch(cmd, /PowerShell/, "a single-quoted argument came through cmd.exe");
	const escaped = refusalOf(await resolveCallRequest(["run_command", '{\\"a\\":\\"b\\"}'], fakeParamsIo()));
	assert.match(escaped, /PowerShell 7\.3 and later/);
	assert.match(escaped, /drop the backslashes/);

	const broken = refusalOf(await resolveCallRequest(["run_command", '{"a":}'], fakeParamsIo()));
	assert.match(broken, /params argument is not valid JSON/);
	assert.doesNotMatch(broken, /PowerShell|cmd\.exe/, "a JSON typo is not blamed on the shell");
	const quotedFirstKey = refusalOf(await resolveCallRequest(["run_command", '{"code":"return 1;", x}'], fakeParamsIo()));
	assert.doesNotMatch(quotedFirstKey, /PowerShell|cmd\.exe/, "its first key kept its quotes");
	const file = path.resolve("/work/SpaceGame", "params.json");
	const fromFile = refusalOf(await resolveCallRequest(["run_command", "@params.json"], fakeParamsIo({ [file]: "{a:1}" })));
	assert.ok(fromFile.includes(`params file ${file} is not valid JSON`), fromFile);
	assert.doesNotMatch(fromFile, /PowerShell/, "a file's content went through no shell");
});

test("split JSON and stray arguments are refused", async () => {
	const split = refusalOf(await resolveCallRequest(["run_command", '{"code":"return', '1;"}'], fakeParamsIo()));
	assert.match(split, /2 arguments followed run_command/);
	assert.match(split, /the shell split the argument at a space/);
	assert.match(split, /Windows PowerShell 5\.1 and cmd\.exe do this to JSON that contains spaces, ConvertTo-Json output and JSON written with \\" escapes included/);
	assert.match(split, /call run_command - < params\.json/);
	assert.match(split, /Nothing was sent\.$/);
	// Measured in 5.1: '{"a": 1, "b": "x y"}', and ConvertTo-Json's default output passed as an argument.
	for (const args of [["{a: 1, b: x", "y}"], ["{\r\n    code:  return", "1;\r\n}"]]) {
		assert.match(refusalOf(await resolveCallRequest(["run_command", ...args], fakeParamsIo())), /the shell split the argument at a space/, args.join(" "));
	}
	// Measured in cmd.exe: '{"a": 1, "b": 2}' arrives split, with its single quotes kept.
	const cmdSplit = refusalOf(await resolveCallRequest(["run_command", "'{a:", "1,", "b:", "2}'"], fakeParamsIo()));
	assert.match(cmdSplit, /4 arguments followed run_command/);
	assert.match(cmdSplit, /the shell split the argument at a space\. cmd\.exe keeps single quotes/);
	assert.match(cmdSplit, /call run_command - < params\.json/);
	assert.doesNotMatch(cmdSplit, /PowerShell/, "the kept single quote came through cmd.exe");
	assert.match(cmdSplit, /Nothing was sent\.$/);
	const extra = refusalOf(await resolveCallRequest(["run_command", '{"a":1}', "extra"], fakeParamsIo()));
	assert.match(extra, /Unexpected argument after the params of run_command: extra/);
	assert.doesNotMatch(extra, /PowerShell/);
	assert.match(refusalOf(await resolveCallRequest(["run_command", "-", "extra"], fakeParamsIo({}, "{}"))), /Unexpected argument/);
});

test("params from a file are read relative to the current folder; a missing file, an empty path, empty stdin and non-objects are refused", async () => {
	const io = fakeParamsIo();
	const missing = refusalOf(await resolveCallRequest(["run_command", "@params.json"], io));
	const file = path.resolve(io.cwd, "params.json");
	assert.deepEqual(io.reads, [file]);
	assert.ok(missing.includes(`params file not found: ${file}`), missing);
	assert.match(missing, /read relative to/);
	assert.match(refusalOf(await resolveCallRequest(["run_command", "@"], io)), /needs a file path/);
	assert.match(refusalOf(await resolveCallRequest(["run_command", "-"], fakeParamsIo({}, " \r\n"))), /No params on standard input/);
	assert.match(refusalOf(await resolveCallRequest(["run_command", "[1]"], io)), /params argument must be a JSON object.*not an array/);
	assert.match(refusalOf(await resolveCallRequest(["run_command", "-"], fakeParamsIo({}, "null"))), /params from standard input must be a JSON object/);
	assert.match(refusalOf(await resolveCallRequest([], io)), /call requires a tool name/);

	assert.deepEqual(await resolveCallRequest(["run_command", "-"], fakeParamsIo({}, '{"a":1}\r\n')), { ok: true, tool: "run_command", params: { a: 1 } });
	assert.deepEqual(await resolveCallRequest(["run_command", "@-"], fakeParamsIo({}, '{"a":2}')), { ok: true, tool: "run_command", params: { a: 2 } });
	assert.deepEqual(await resolveCallRequest(["run_command", "@params.json"], fakeParamsIo({ [file]: '{"b":true}' })), { ok: true, tool: "run_command", params: { b: true } });
	// What cmd.exe passes for '@params.json' and '-'.
	assert.deepEqual(await resolveCallRequest(["run_command", "'@params.json'"], fakeParamsIo({ [file]: '{"b":true}' })), { ok: true, tool: "run_command", params: { b: true } });
	assert.deepEqual(await resolveCallRequest(["run_command", "'-'"], fakeParamsIo({}, '{"a":3}\r\n')), { ok: true, tool: "run_command", params: { a: 3 } });
	assert.match(refusalOf(await resolveCallRequest(["run_command", "@params.json"], fakeParamsIo({ [file]: Buffer.from([0x7b, 0xfc, 0x7d]) }))), /is not UTF-8 text \(UTF-16 with a byte-order mark is read too\)/);
	// Standard input is never read unless asked for (fakeParamsIo throws when it is).
	assert.deepEqual(await resolveCallRequest(["unity_doctor"], fakeParamsIo()), { ok: true, tool: "unity_doctor", params: {} });
	assert.deepEqual(await resolveCallRequest(["unity_doctor", ""], fakeParamsIo()), { ok: true, tool: "unity_doctor", params: {} });
});

// Regression: Node 22's libuv passes Ctrl+Z, Enter on as bytes at a Windows
// console and keeps reading, so `call <tool> -` typed there never ended.
test("params typed at a Windows console end at a line that holds only Ctrl+Z", () => {
	const at = (text: string) => ctrlZLineOffset(Buffer.from(text, "latin1"));
	// What the console delivered for {}, Enter, Ctrl+Z, Enter (measured: 7b 7d 0d 0a 1a 0d 0a).
	const typed = Buffer.from([0x7b, 0x7d, 0x0d, 0x0a, 0x1a, 0x0d, 0x0a]);
	assert.equal(ctrlZLineOffset(typed), 4);
	assert.equal(typed.subarray(0, ctrlZLineOffset(typed)).toString(), "{}\r\n");
	assert.equal(at("\x1a\r\n"), 0, "nothing typed before it");
	assert.equal(at("{}\n\x1a\n"), 3);
	assert.equal(at("{}\r\n\x1a"), 4, "the line's end has not arrived yet");
	assert.equal(at("{}\r\n\x1a\r"), 4);
	assert.equal(at('{"a":1}\r\n{"b":2}\r\n\x1a\r\nmore\r\n'), 18, "the first such line, with what follows it dropped");
	// Not the end: no Ctrl+Z line yet, Ctrl+Z after text on its line, or Ctrl+Z followed by more text.
	assert.equal(at("{}\r\n"), -1);
	assert.equal(at("{}\x1a\r\n"), -1);
	assert.equal(at('{"a":"\x1a"}\r\n'), -1);
	assert.equal(at("{}\r\n\x1ax\r\n"), -1);
	assert.equal(at("{}\r\n\x1a\rx"), -1);
	assert.equal(at(""), -1);
});

function runCli(
	args: string[],
	env: NodeJS.ProcessEnv,
	options: { cwd?: string; input?: string | Buffer } = {},
): { status: number | null; stdout: string; stderr: string; ms: number } {
	const started = Date.now();
	const tsxCli = path.join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs");
	const r = child_process.spawnSync(process.execPath, [tsxCli, path.join(packageRoot, "src", "cli.ts"), ...args], {
		cwd: options.cwd ?? packageRoot,
		env: { ...process.env, ...env },
		encoding: "utf8",
		...(options.input !== undefined && { input: options.input }),
		timeout: 60_000,
		windowsHide: true,
	});
	return { status: r.status, stdout: r.stdout, stderr: r.stderr, ms: Date.now() - started };
}

test("CLI negotiates the cold-import budget on the wire and never reissues a refused run", async () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-fresh-"));
	const file = portFilePath(project);
	const calls: Record<string, unknown>[] = [];
	const server = net.createServer((socket) => {
		const send = (frame: unknown) => socket.write(JSON.stringify(frame) + "\n");
		createInterface({ input: socket }).on("line", (line) => {
			const frame = JSON.parse(line);
			if (frame.type === "hello") {
				send({ type: "welcome", tools: { tools: [
					{ name: "run_command", inputSchema: { properties: { verificationBudgetMs: { type: "number" } } } },
				] } });
			} else if (frame.tool) {
				calls.push(frame);
				send({ id: frame.id, result: { success: false, code: "FRESHNESS_CHECK_INCOMPLETE",
					error: "Source check paused", retryable: true, checkpointRetained: true, invoked: false } });
			}
		});
	});
	try {
		await new Promise<void>((resolve, reject) => {
			server.once("error", reject);
			server.listen(0, "127.0.0.1", resolve);
		});
		const address = server.address();
		assert.ok(address && typeof address !== "string");
		fs.writeFileSync(file, JSON.stringify({ project, pid: process.pid, port: address.port, token: "test-token" }), {mode:0o600});
		const params = { code: "return 5;", ensureFresh: true, timeoutMs: 12000 };
		const cli = path.join(packageRoot, "src", "cli.ts");
		const child = child_process.spawn(process.execPath, ["--import", "tsx", cli, "call", "run_command",
			JSON.stringify(params), "--job-wait", "84000"], { cwd: packageRoot, windowsHide: true, timeout: 30000,
			env: { ...process.env, UNITY_PROJECT_PATH: project, UNITY_MCP_PORT: "", UNITY_MCP_HOST: "127.0.0.1" } });
		let stdout = "", stderr = "";
		child.stdout.on("data", data => { stdout += data; });
		child.stderr.on("data", data => { stderr += data; });
		const status = await new Promise<number | null>((resolve, reject) => {
			child.once("error", reject);
			child.once("close", resolve);
		});
		assert.equal(status, 3, stderr + stdout);
		assert.equal(JSON.parse(stdout).invoked, false);
		assert.deepEqual(calls.map(c => c.tool), ["run_command"]);
		assert.deepEqual(calls[0].params, { ...params, verificationBudgetMs: 84000 });
	} finally {
		server.close();
		fs.rmSync(file, {force:true});
		fs.rmdirSync(project);
	}
});

test("CLI call reads params from @file and from standard input", () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-params-"));
	try {
		const env = { UNITY_PROJECT_PATH: project, UNITY_MCP_CLI_TIMEOUT: "20000" };
		const json = '{"action":"activate","tags":["bogus"]}';
		fs.writeFileSync(path.join(project, "params.json"), Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from(json)]));
		const utf16 = path.join(project, "params-utf16.json");
		fs.writeFileSync(utf16, Buffer.from(`﻿${json}`, "utf16le"));
		const runs: Array<[string, string, string | undefined]> = [
			["a UTF-8 file with a byte-order mark, relative to the current folder", "@params.json", undefined],
			["a UTF-16LE file by absolute path", `@${utf16}`, undefined],
			["standard input", "-", `${json}\r\n`],
		];
		for (const [label, arg, input] of runs) {
			const r = runCli(["call", "unity_manage_tools", arg], env, { cwd: project, input });
			assert.equal(r.status, 0, `${label}: ${r.stderr}`);
			assert.match(r.stdout, /Unknown tag\(s\): bogus/, label);
		}
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

// Regression: bad params were parsed only after the bridge was built, so the
// CLI printed that it was waiting for an editor (or dialled one) first.
test("CLI call refuses bad params before it looks for an editor", () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-badparams-"));
	try {
		const env = { UNITY_PROJECT_PATH: project, UNITY_MCP_CLI_TIMEOUT: "20000" };
		// The bridge's first look for this project's port file logs this line.
		const control = runCli(["call", "unity_manage_tools", '{"action":"status"}'], env);
		assert.equal(control.status, 0, control.stderr);
		assert.match(control.stderr, /No port file for/, "good params reach the bridge");

		const stripped = runCli(["call", "run_command", "{code:return 1;}"], env);
		assert.equal(stripped.status, 1, stripped.stderr);
		assert.match(stripped.stderr, /Windows PowerShell 5\.1/);
		assert.match(stripped.stderr, /Nothing was sent\./);
		assert.doesNotMatch(stripped.stderr, /No port file for/, "no bridge was built");

		const missing = runCli(["call", "run_command", "@missing.json"], env, { cwd: project });
		assert.equal(missing.status, 1, missing.stderr);
		assert.match(missing.stderr, /params file not found: .*missing\.json/);
		assert.doesNotMatch(missing.stderr, /No port file for/, "no bridge was built");

		const jobWait = runCli(["call", "run_command", '{"code":"return 1;"}', "--job-wait", "soon"], env);
		assert.equal(jobWait.status, 1, jobWait.stderr);
		assert.match(jobWait.stderr, /--job-wait takes a whole number of milliseconds/);
		assert.doesNotMatch(jobWait.stderr, /No port file for/, "no bridge was built");
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

// The CLI's listing is read by people: indented, with whole descriptions, whatever the listing is filtered by
// and whatever UNITY_MCP_PRETTY_RESULTS says about MCP results.
test("CLI list: indented JSON with whole descriptions, filtered or by name", () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-list-"));
	try {
		const list = (args: string[], pretty: string) => {
			const r = runCli(["list", ...args], { UNITY_PROJECT_PATH: project, UNITY_MCP_CLI_TIMEOUT: "300", UNITY_MCP_PRETTY_RESULTS: pretty });
			assert.equal(r.status, 0, r.stderr);
			const parsed = JSON.parse(r.stdout) as { count: number; tools: Array<{ name: string; description?: string; inputSchema?: unknown }>; hint?: string; fullDescription?: string };
			assert.equal(r.stdout.trimEnd(), JSON.stringify(parsed, null, 2), `list ${args.join(" ")}: indented`);
			return parsed;
		};
		const whole = (listed: ReturnType<typeof list>) => {
			const doctor = listed.tools.find((t) => t.name === "unity_doctor");
			assert.ok(doctor?.description && summaryOmitsText(doctor.description), "unity_doctor is listed with more than its first sentence");
			return doctor.description;
		};

		const filtered = list(["--filter", "doctor"], "");
		const named = list(["--tools", "unity_doctor", "--schemas"], "0");
		assert.equal(whole(filtered), whole(named));
		assert.equal(filtered.tools[0].inputSchema, undefined);
		assert.ok(named.tools[0].inputSchema);
		assert.deepEqual([filtered.fullDescription, filtered.hint], [undefined, undefined], "the MCP listing's notes are not part of the CLI's output");
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("CLI: a local tool runs without waiting for an absent editor; MCP-only names are explained", () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-noeditor-"));
	try {
		const env = { UNITY_PROJECT_PATH: project, UNITY_MCP_CLI_TIMEOUT: "20000" };
		const manage = runCli(["call", "unity_manage_tools", '{"action":"activate","tags":["bogus"]}'], env);
		assert.equal(manage.status, 0, manage.stderr);
		assert.match(manage.stdout, /Unknown tag\(s\): bogus/);
		assert.ok(manage.ms < 15_000, `took ${manage.ms} ms — it must not wait out the 20 s connect timeout`);

		const pipeline = runCli(["call", "pipeline:lighting.bake"], env);
		assert.equal(pipeline.status, 1);
		assert.ok(pipeline.stderr.includes(`${CLI_COMMAND} call unity_pipeline`), pipeline.stderr);
		assert.doesNotMatch(pipeline.stderr, /unity_list_tools/);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("CLI --help names the launcher, not the TypeScript source", () => {
	const help = runCli(["--help"], {});
	assert.equal(help.status, 0, help.stderr);
	assert.match(help.stdout, /^ {2}node bin\/cli\.cjs list /m);
	assert.match(help.stdout, /^ {2}node bin\/cli\.cjs call <tool> /m);
	assert.match(help.stdout, /call <tool> \['<json>' \| @<file> \| -\]/);
	assert.match(help.stdout, /Windows PowerShell 5\.1/);
	assert.match(help.stdout, /'@params\.json'/);
	assert.match(help.stdout, /call <tool> .*\[--job-wait <ms>\]/);
	assert.match(help.stdout, /up to 10 min/);
	assert.match(help.stdout, /4 still pending as a job \(never re-send it\)/);
	// Each shell's form on a line of its own, below its label, so the whole line can be copied.
	assert.match(help.stdout, /^In Windows PowerShell 5\.1:\r?\n {2}'\{"action":"wait","jobId":"<id>"\}' \| node bin\/cli\.cjs call unity_job -$/m);
	assert.match(help.stdout, /^In cmd\.exe:\r?\n {2}echo \{"action":"wait","jobId":"<id>"\}\| node bin\/cli\.cjs call unity_job -$/m);
	assert.ok(help.stdout.includes(`\n  ${POWERSHELL_UTF8_LINE}\n  node bin/cli.cjs call run_command '@params.json'\n  '{"code":"return 1;"}' | node bin/cli.cjs call run_command -\n`), help.stdout);
	assert.match(help.stdout, /PowerShell on Windows, 5\.1 and 7 alike, reads/);
	// Where the examples run, and the full command for anywhere else.
	assert.ok(help.stdout.includes(`From any other folder, start the CLI by its full path, as its hints do:\n  ${CLI_COMMAND}\n`), help.stdout);
	const flat = help.stdout.replace(/\s+/g, " ");
	// Startup failures: the line, every class with its exit, and the preflight.
	assert.match(flat, /4 still pending as a job \(never re-send it\), 80-90 the CLI did not start \(see Startup failures\)/);
	assert.match(help.stdout, /^ {2}\[unity-mcp\] startup failed before RPC: class=<class> code=<code> exit=<n> transmitted=false /m);
	assert.match(help.stdout, /^ {2}node bin\/cli\.cjs --preflight$/m);
	assert.match(help.stdout, /^ {2}--preserve-symlinks --preserve-symlinks-main$/m);
	assert.match(flat, /in NODE_OPTIONS for that process only/);
	// When Unity makes a queued call a job, and what --job-wait 0 still waits for.
	assert.match(flat, /after about 15 s behind other known work/);
	assert.match(flat, /Unity checks every 1\.5 s/);
	assert.match(flat, /--job-wait 0 skips only that wait: call exits 4 as soon as Unity answers EDITOR_BUSY/);
	assert.match(flat, /for the handshake and for roughly 15 to 17 s in Unity's queue/);
	assert.match(flat, /tool catalog independently of main-thread progress/);
	assert.match(flat, /overdue Editor heartbeat and time left under its explicit timeoutMs is followed by jobId/);
	assert.match(flat, /Behind a dialog or an idle stall, Unity answers EDITOR_BUSY/);
	assert.doesNotMatch(flat, /returns at once/);
	assert.match(flat, /A leading ~ in --project or UNITY_PROJECT_PATH is your home folder/);
	assert.match(help.stdout, /jobId, jobState, terminal:true and\s+resultKnown:false, and exits 1/);
	assert.match(help.stdout, /A wait that ends before the job does exits 0/);
	assert.match(help.stdout, /^ {2}node bin\/cli\.cjs call run_command - < params\.json$/m, "the cmd.exe form");
	assert.match(help.stdout, /a line that holds only Ctrl\+Z/);
	assert.doesNotMatch(help.stdout, /cli\.ts/);
	// The descriptions still line up in one column, on the command's line or below it.
	const lines = help.stdout.split(/\r?\n/);
	const columns = [
		...lines.map((line) => /^( {2}node bin\/cli\.cjs \S.*?\S {2,})[A-Z]/.exec(line)?.[1].length),
		...lines.map((line) => /^( {20,})[A-Z]/.exec(line)?.[1].length),
	].filter((column): column is number => column !== undefined);
	assert.ok(columns.length >= 7, help.stdout);
	assert.equal(new Set(columns).size, 1, help.stdout);
});

// Regression: from Windows PowerShell 5.1, cmd.exe or in quotes, `--project ~/Game` reached node as typed and
// named <cwd>/~/Game, so the CLI reported that the running editor serves another project.
test("CLI: a leading ~ in --project and in UNITY_PROJECT_PATH is the home folder", () => {
	const home = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-home-"));
	// test-temp already isolates this process. Leave space for tsx's Unix
	// socket below macOS's long per-user TMPDIR.
	const temp = path.join(os.tmpdir(), "h");
	fs.mkdirSync(temp);
	const elsewhere = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-cwd-"));
	try {
		const game = path.join(home, "Game");
		for (const folder of ["Assets", "ProjectSettings"]) fs.mkdirSync(path.join(game, folder), { recursive: true });
		// No editor is found from an empty TEMP, and the default port is not probed.
		const env = { USERPROFILE: home, HOME: home, TEMP: temp, TMP: temp, TMPDIR: temp, UNITY_MCP_PORT: undefined, UNITY_PROJECT_PATH: undefined, UNITY_MCP_CLI_TIMEOUT: "20000" };
		for (const [label, args, extra] of [
			["--project", ["--project", "~/Game", "call", "unity_get_status"], {}],
			["UNITY_PROJECT_PATH", ["call", "unity_get_status"], { UNITY_PROJECT_PATH: "~/Game" }],
		] as const) {
			const r = runCli([...args], { ...env, ...extra }, { cwd: elsewhere });
			assert.equal(r.status, 0, `${label}: ${r.stderr}`);
			const status = JSON.parse(r.stdout) as { projectScope?: { project: string; source: string }; projectScopeProblem?: string };
			// As the bridge spells it: on Windows without an 8.3 short name.
			assert.deepEqual(status.projectScope, { project: resolvedProjectPath(game), source: "explicit" }, label);
			assert.equal(status.projectScopeProblem, undefined, label);
		}
	} finally {
		for (const dir of [home, temp, elsewhere]) fs.rmSync(dir, { recursive: true, force: true });
	}
});

// Regression: hints said `node bin/cli.cjs call <tool> '@params.json'`, which resolves only in the unity-mcp
// folder, while @params.json is read from the current one.
test("CLI: the refusal's '@params.json' command works from the folder that holds the file", () => {
	const folder = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-hintcwd-"));
	try {
		const env = { UNITY_PROJECT_PATH: folder, UNITY_MCP_CLI_TIMEOUT: "20000" };
		const refused = runCli(["call", "unity_manage_tools", "{action:activate,tags:[bogus]}"], env, { cwd: folder });
		assert.equal(refused.status, 1, refused.stderr);
		const suggested = refused.stderr.split(/\r?\n/).find((line) => line.endsWith("call unity_manage_tools '@params.json'"));
		assert.equal(suggested, `  ${CLI_COMMAND} call unity_manage_tools '@params.json'`, refused.stderr);
		// Run as printed (this test process has no preserve flags): node, the launcher's path, the arguments.
		assert.equal(CLI_COMMAND, cliCommandFor(CLI_LAUNCHER_PATH));
		fs.writeFileSync(path.join(folder, "params.json"), '{"action":"activate","tags":["bogus"]}');
		const copied = child_process.spawnSync(process.execPath, [CLI_LAUNCHER_PATH, "call", "unity_manage_tools", "@params.json"], { cwd: folder, env: { ...process.env, ...env }, encoding: "utf8", timeout: 60_000, windowsHide: true });
		assert.equal(copied.status, 0, copied.stderr);
		assert.match(copied.stdout, /Unknown tag\(s\): bogus/);
		const help = child_process.spawnSync(process.execPath, [CLI_LAUNCHER_PATH, "--help"], { cwd: folder, encoding: "utf8", timeout: 60_000, windowsHide: true });
		assert.equal(help.status, 0, help.stderr);
	} finally {
		fs.rmSync(folder, { recursive: true, force: true });
	}
});

// Regression: `--preflight` and any unknown word built a bridge and dialled an editor before the CLI said
// "Unknown command". bin/cli.cjs answers --preflight itself; direct tsx is told so.
// Regression: after a command word, `editors`, `list` and `doctor` ignored --preflight and ran (exit 0),
// so a misplaced preflight ran the command instead.
test("CLI: an unknown command and --preflight anywhere are refused before it looks for an editor", () => {
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-unknown-"));
	try {
		const env = { UNITY_PROJECT_PATH: project, UNITY_MCP_CLI_TIMEOUT: "20000" };
		const unknown = runCli(["frobnicate"], env);
		assert.equal(unknown.status, 1, unknown.stderr);
		assert.match(unknown.stderr, /^Unknown command: frobnicate/);
		assert.doesNotMatch(unknown.stderr, /No port file for/, "no bridge was built");
		const refusal = `--preflight is answered by bin/cli.cjs before tsx starts, as its first argument: ${CLI_COMMAND} --preflight. Nothing was sent.`;
		for (const args of [
			["--preflight"],
			["--project", project, "--preflight"],
			["editors", "--preflight"],
			["list", "--preflight"],
			["doctor", "--preflight"],
			["call", "unity_doctor", "--preflight"],
			["call", "run_command", "{}", "--preflight"],
			["skill", "show", "--preflight"],
			["help", "--preflight"],
		]) {
			const r = runCli(args, env);
			assert.equal(r.status, 1, `${args.join(" ")}: ${r.stderr}`);
			assert.equal(r.stderr.trim(), refusal, args.join(" "));
			assert.equal(r.stdout, "", `${args.join(" ")}: no command ran`);
		}
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("misplacedPreflightMessage: only an argument that is exactly --preflight", () => {
	assert.equal(misplacedPreflightMessage(["editors"]), null);
	assert.equal(misplacedPreflightMessage(["call", "run_command", '{"code":"--preflight"}']), null);
	assert.equal(misplacedPreflightMessage(["list", "--preflights"]), null);
	assert.ok(misplacedPreflightMessage(["list", "--filter", "x", "--preflight"])?.endsWith(`${CLI_COMMAND} --preflight. Nothing was sent.`));
});

test("the busy thresholds the CLI help names are the Unity package's", () => {
	const server = fs.readFileSync(path.join(packageRoot, "unity-plugin", "Editor", "MCPServer.cs"), "utf8");
	const constant = (name: string): number => {
		const value = new RegExp(`private const int ${name} = ([\\d_]+);`).exec(server)?.[1];
		assert.ok(value, `MCPServer.cs declares ${name}`);
		return Number(value.replace(/_/g, ""));
	};
	assert.equal(UNITY_QUEUED_JOB_AFTER_MS, constant("BlockedFailAfterMs"));
	assert.equal(UNITY_BUSY_CHECK_MS, constant("HeartbeatIntervalMs"));
});

// Measured: with only $OutputEncoding set, Windows PowerShell 5.1 and PowerShell 7 read the CLI's UTF-8 answer
// in the console's code page (ibm850: "Grün" arrived as "Gr├╝n").
test("Windows: the help's PowerShell line makes non-ASCII output of node arrive intact, in 5.1 and in 7", { skip: process.platform !== "win32" && "PowerShell's console code page is a Windows matter", timeout: 120_000 }, (t) => {
	const help = runCli(["--help"], {});
	assert.equal(help.status, 0, help.stderr);
	const line = help.stdout.split(/\r?\n/).map((l) => l.trim()).find((l) => l.startsWith("$OutputEncoding = "));
	assert.equal(line, POWERSHELL_UTF8_LINE);
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-cli-encoding-"));
	try {
		const printer = path.join(dir, "print.cjs");
		fs.writeFileSync(printer, 'process.stdout.write(JSON.stringify({ r: "Gr\\u00fcn" }));\n');
		const literal = (text: string) => `'${text.replace(/'/g, "''")}'`;
		// Compared inside PowerShell, so the encoding of the pipe back to this process does not matter.
		const script = [
			`$expected = '{"r":"Gr' + [char]252 + 'n"}'`,
			"$before = [Console]::OutputEncoding.CodePage",
			"$OutputEncoding = [System.Text.UTF8Encoding]::new($false)",
			`$inputOnly = & ${literal(process.execPath)} ${literal(printer)}`,
			String(line),
			`$both = & ${literal(process.execPath)} ${literal(printer)}`,
			'[Console]::Out.Write("$before " + [int]($inputOnly -ceq $expected) + " " + [int]($both -ceq $expected))',
		].join("\n");
		const encoded = Buffer.from(script, "utf16le").toString("base64");
		const shells = [path.join(process.env.SystemRoot ?? "C:\\Windows", "System32", "WindowsPowerShell", "v1.0", "powershell.exe"), "pwsh.exe"];
		let ran = 0;
		for (const shell of shells) {
			const r = child_process.spawnSync(shell, ["-NoProfile", "-NonInteractive", "-EncodedCommand", encoded], { encoding: "utf8", timeout: 60_000, windowsHide: true });
			if ((r.error as NodeJS.ErrnoException | undefined)?.code === "ENOENT") {
				t.diagnostic(`${shell} is not installed`);
				continue;
			}
			assert.equal(r.status, 0, `${shell}: ${r.stderr}`);
			const [before, inputOnly, both] = r.stdout.trim().split(" ");
			assert.equal(both, "1", `${shell}: the help's line (console code page ${before})`);
			// Where the console already uses UTF-8 (65001), $OutputEncoding alone is enough.
			if (before !== "65001") assert.equal(inputOnly, "0", `${shell}: $OutputEncoding alone leaves code page ${before}`);
			ran++;
		}
		assert.ok(ran >= 1, "Windows PowerShell 5.1 ships with Windows");
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});
