// unity-cli.ts — integration with the official Unity CLI (`unity` binary).
//
// Unity ships a standalone CLI (https://unity.com/blog/meet-the-unity-cli)
// that manages editor installs, modules and auth with structured JSON output.
// When it is installed we prefer it as a data source (unity editors --format
// json) and expose a thin wrapper tool; everything degrades gracefully to the
// Unity Hub directory scan when the CLI is absent.

import * as child_process from "node:child_process";
import * as fs from "node:fs";
import {unityLaunchEnvironment} from "./unity-launch.js";

export interface UnityCliRunResult {
	exitCode: number | null;
	stdout: string;
	stderr: string;
	/** Present when stdout parsed as JSON (e.g. with --format json). */
	json?: unknown;
	timedOut: boolean;
}

let cachedCliPath: string | null | undefined;

/**
 * Locate the `unity` CLI binary. Honors UNITY_CLI_PATH, then falls back to
 * a PATH lookup (where/which). Result is cached for the process lifetime.
 */
export function findUnityCli(): string | null {
	if (cachedCliPath !== undefined) return cachedCliPath;

	const envPath = process.env.UNITY_CLI_PATH;
	if (envPath && fs.existsSync(envPath)) {
		cachedCliPath = envPath;
		return cachedCliPath;
	}

	const lookup = process.platform === "win32" ? "where" : "which";
	try {
		const output = child_process.execFileSync(lookup, ["unity"], {
			encoding: "utf8",
			stdio: ["ignore", "pipe", "ignore"],
			windowsHide: true,
		});
		const first = output.split(/\r?\n/).map((l) => l.trim()).find((l) => l.length > 0);
		// Guard against `where` matching Unity.exe editor binaries on PATH —
		// the CLI is a standalone binary named exactly `unity`/`unity.exe`.
		if (first && /[\\/]unity(\.exe|\.cmd|\.bat)?$/i.test(first)) {
			cachedCliPath = first;
			return cachedCliPath;
		}
	} catch {
		// not on PATH
	}
	cachedCliPath = null;
	return cachedCliPath;
}

/** Reset the cached CLI path (used by tests). */
export function resetUnityCliCache(): void {
	cachedCliPath = undefined;
}

/**
 * How the CLI is actually launched. The indirection exists so tests can stand
 * in for the child process: a fake `unity` binary is not portable (Node
 * refuses to execFile a .cmd shim on Windows), and what matters here — whether
 * the child is signalled — is only observable from the child's side.
 */
export type UnityCliLauncher = (
	file: string,
	args: string[],
	options: child_process.ExecFileOptions & { encoding: "utf8" },
	callback: (error: child_process.ExecFileException | null, stdout: string, stderr: string) => void,
) => child_process.ChildProcess;

const defaultLauncher = child_process.execFile as unknown as UnityCliLauncher;
let launcher: UnityCliLauncher = defaultLauncher;
let environmentLoader: typeof unityLaunchEnvironment=unityLaunchEnvironment;
/** Replace OS environment discovery in unit tests; null restores production. */
export function setUnityCliEnvironmentLoader(next:typeof unityLaunchEnvironment|null):void{environmentLoader=next??unityLaunchEnvironment;}

/** Swap the child-process launcher; pass null to restore it (used by tests). */
export function setUnityCliLauncher(next: UnityCliLauncher | null): void {
	launcher = next ?? defaultLauncher;
}

function log(message: string): void {
	process.stderr.write(`[unity-mcp] ${message}\n`);
}

/**
 * Run the Unity CLI with the given args (no shell — args are passed verbatim
 * to execFile, so there is no injection surface). Never throws on non-zero
 * exit; the exit code contract (0 ok, 1 error, 130 cancelled) is part of the
 * result.
 *
 * `timeoutMs: null` means "never signal the child". execFile's timeout option
 * SIGTERMs the process, and for a call the editor is still servicing that
 * tears down the connection underneath Unity — which then logs "Unable to
 * write data to the transport connection" once it finally has an answer.
 */
export async function runUnityCli(args: string[], timeoutMs: number | null = 60_000): Promise<UnityCliRunResult> {
	const launch=launcher;
	const cli = findUnityCli();
	if (!cli) {
		return Promise.reject(new Error(
			"Unity CLI not found. Install it (https://docs.unity.com/en-us/unity-cli) " +
			"or set UNITY_CLI_PATH to the unity binary.",
		));
	}

	const options: child_process.ExecFileOptions & { encoding: "utf8" } = {
		encoding: "utf8",
		windowsHide: true,
		maxBuffer: 16 * 1024 * 1024,
		env:await environmentLoader(),
	};
	if (timeoutMs !== null) options.timeout = timeoutMs;

	return new Promise((resolve) => {
		launch(cli, args, options, (error, stdout, stderr) => {
			const err = error as (child_process.ExecFileException & { killed?: boolean }) | null;
			const timedOut = Boolean(err?.killed && err?.signal === "SIGTERM");
			const exitCode = err ? (typeof err.code === "number" ? err.code : null) : 0;
			const result: UnityCliRunResult = { exitCode, stdout, stderr, timedOut };
			const trimmed = stdout.trim();
			if (trimmed.startsWith("{") || trimmed.startsWith("[")) {
				try {
					result.json = JSON.parse(trimmed);
				} catch {
					// stdout looked like JSON but wasn't — leave raw
				}
			}
			resolve(result);
		});
	});
}

/**
 * The editor list out of `unity editors --format json`, whichever shape the
 * CLI version prints: a bare array, `{editors:[…]}`, or the current command
 * envelope `{success, command:"editors", data:[…], errors, warnings}`.
 * null when there is no list (or the envelope reports failure).
 */
export function parseEditorsJson(json: unknown): Array<Record<string, unknown>> | null {
	const records = (list: unknown[]) => list.filter((e): e is Record<string, unknown> => typeof e === "object" && e !== null && !Array.isArray(e));
	if (Array.isArray(json)) return records(json);
	if (typeof json !== "object" || json === null) return null;
	const envelope = json as Record<string, unknown>;
	if (envelope.success === false) return null;
	for (const key of ["data", "editors"]) {
		const value = envelope[key];
		if (Array.isArray(value)) return records(value);
		// {data:{editors:[…]}} — tolerate one more level of wrapping.
		if (typeof value === "object" && value !== null && Array.isArray((value as Record<string, unknown>).editors)) {
			return records((value as Record<string, unknown>).editors as unknown[]);
		}
	}
	return null;
}

/**
 * List installed editors via `unity editors --format json`.
 * Returns null when the CLI is missing or the command fails — callers fall
 * back to the Unity Hub directory scan.
 */
export async function listEditorsViaCli(timeoutMs = 30_000): Promise<Array<Record<string, unknown>> | null> {
	if (!findUnityCli()) return null;
	try {
		// Killing this one on a deadline is safe: `unity editors` reads local
		// install metadata and never reaches a running editor.
		const result = await runUnityCli(["editors", "--format", "json"], timeoutMs);
		if (result.exitCode !== 0 || result.json === undefined) return null;
		return parseEditorsJson(result.json);
	} catch {
		return null;
	}
}

/** Outcome of asking the running editor to recompile via the Unity CLI. */
export interface RecompileRequestResult {
	requested: boolean;
	/** Why it could not be requested — for logs only. */
	reason?: string;
	/**
	 * An earlier request is still outstanding. Kept distinct from a plain
	 * requested:false so callers wait for it instead of escalating to the
	 * focus fallback.
	 */
	pending?: boolean;
}

/**
 * How long we wait for `unity cmd recompile` before answering the caller
 * anyway. Unity documents the command as trigger-and-poll ("call recompile to
 * trigger, then poll recompile_status"), so its completion was never something
 * we needed — and mid-reload it runs on the editor's main thread behind the
 * pipeline server's global semaphore, where it routinely outlives any deadline
 * worth blocking a reconnect on.
 */
const RECOMPILE_SOFT_DEADLINE_MS = 10_000;

// The nudge loop retries every 8s; a request that is still running is already
// doing the job, so a second one only stacks another call on the same
// semaphore behind the first.
let recompileInFlight = false;
// Sticky for the rest of the OUTAGE: a project without the Pipeline package
// does not start working later within the same reconnect loop, so after one
// genuine failure the remaining attempts skip the CLI. The server clears it
// on every successful connection (forgetRecompileUnsupported) — a transient
// "editor not answering" mid-reload must not disable the CLI path for the
// lifetime of the host, and a user who adds the package mid-session should
// benefit without a restart.
let recompileUnsupportedReason: string | null = null;

/** Clear the recompile guard and capability flag (used by tests). */
export function resetRecompileState(): void {
	recompileInFlight = false;
	recompileUnsupportedReason = null;
}

/**
 * Forget a remembered command-level failure so the next outage tries the CLI
 * again. Leaves the in-flight guard alone: a request that is still running
 * is still running.
 */
export function forgetRecompileUnsupported(): void {
	recompileUnsupportedReason = null;
}

/** Turn a finished (or failed) CLI run into a caller-facing outcome. */
function classifyRecompile(result: UnityCliRunResult | null, error: unknown): RecompileRequestResult {
	if (!result) {
		return { requested: false, reason: error instanceof Error ? error.message : String(error) };
	}
	if (result.timedOut) return { requested: false, reason: "unity cmd recompile timed out" };

	// The CLI reports command-level failure in the JSON envelope, not only
	// via the exit code (e.g. no Pipeline package in the project).
	const envelope = result.json as { success?: unknown; errors?: unknown } | undefined;
	if (envelope && typeof envelope === "object" && envelope.success === true) {
		return { requested: true };
	}

	const errors = envelope?.errors;
	const firstError = Array.isArray(errors) && errors.length > 0
		? String((errors[0] as { message?: unknown })?.message ?? errors[0])
		: (result.stderr.trim() || `exit code ${result.exitCode}`);
	return { requested: false, reason: firstError };
}

/**
 * Ask the RUNNING editor to recompile, without touching its window.
 *
 * `unity cmd recompile` reaches the live editor over the com.unity.pipeline
 * package's own local channel. Unity documents it as working "while
 * unfocused/minimized" and its `focus` parameter defaults to false, which is
 * exactly what we want: the legacy way to get an idle editor to compile was to
 * steal foreground focus, and that visibly disrupts whoever is using it.
 *
 * Answers on a soft deadline — once the request has had time to reach the
 * editor we report it as made and let the child finish on its own — because
 * the alternative, killing it, is what produced the editor-side "Unable to
 * write data to the transport connection" spam.
 *
 * Returns requested:false (never throws) when the CLI is absent, the project
 * has no Pipeline package, or the editor does not answer — callers carry on
 * with whatever else they have (nothing here ever touches the editor window).
 */
export function requestRecompileViaCli(
	projectPath?: string,
	softDeadlineMs = RECOMPILE_SOFT_DEADLINE_MS,
): Promise<RecompileRequestResult> {
	if (!findUnityCli()) return Promise.resolve({ requested: false, reason: "unity CLI not installed" });
	if (recompileUnsupportedReason) {
		return Promise.resolve({ requested: false, reason: recompileUnsupportedReason });
	}
	if (recompileInFlight) {
		return Promise.resolve({ requested: false, pending: true, reason: "a recompile request is already in flight" });
	}

	const args = ["cmd", "recompile", "--format", "json", "--no-banner"];
	// Pin the instance when we know it; otherwise the CLI auto-detects, which
	// is wrong with several editors open.
	if (projectPath) args.push("--project-path", projectPath);

	recompileInFlight = true;
	const run = runUnityCli(args, null).then(
		(result) => ({ result, error: null as unknown }),
		(error: unknown) => ({ result: null, error }),
	);

	return new Promise((resolve) => {
		let answered = false;
		const deadline = setTimeout(() => {
			answered = true;
			resolve({ requested: true });
		}, softDeadlineMs);

		void run.then(({ result, error }) => {
			clearTimeout(deadline);
			recompileInFlight = false;
			const outcome = classifyRecompile(result, error);
			if (answered) {
				// The caller already moved on, so this is only worth a log line.
				// It deliberately does not set the sticky flag either: a compile
				// slow enough to pass the deadline says nothing about whether the
				// command is supported at all.
				log(outcome.requested
					? "The recompile requested earlier finished."
					: `The recompile requested earlier ended with: ${outcome.reason}`);
				return;
			}
			if (!outcome.requested && outcome.reason) recompileUnsupportedReason = outcome.reason;
			resolve(outcome);
		});
	});
}

/** One running editor as reported by `unity pipeline list`. */
export interface PipelineInstance {
	project?: string;
	pid?: number;
	/** The editor opened in Safe Mode (compile errors at startup; packages not loaded). */
	safeMode?: boolean;
	/** Whether the CLI could reach the instance's pipeline server. */
	reachable?: boolean;
}

export interface PipelineInstanceList {
	instances: PipelineInstance[];
	/** Set when the CLI ran but did not produce a usable list. */
	error?: string;
}

function readString(record: Record<string, unknown>, ...keys: string[]): string | undefined {
	for (const key of keys) {
		const value = record[key];
		if (typeof value === "string" && value.length > 0) return value;
	}
	return undefined;
}

function readNumber(record: Record<string, unknown>, ...keys: string[]): number | undefined {
	for (const key of keys) {
		const value = record[key];
		if (typeof value === "number" && Number.isFinite(value)) return value;
		if (typeof value === "string" && /^\d+$/.test(value)) return Number(value);
	}
	return undefined;
}

/** `safeMode` arrives either as a bare boolean or as `{ detected: boolean }`. */
function readSafeMode(value: unknown): boolean | undefined {
	if (typeof value === "boolean") return value;
	if (value && typeof value === "object") {
		const detected = (value as Record<string, unknown>).detected;
		if (typeof detected === "boolean") return detected;
	}
	return undefined;
}

function mapPipelineInstance(raw: unknown): PipelineInstance | undefined {
	if (!raw || typeof raw !== "object") return undefined;
	const record = raw as Record<string, unknown>;
	const instance: PipelineInstance = {};
	const project = readString(record, "projectPath", "project", "path");
	if (project) instance.project = project;
	const pid = readNumber(record, "pid", "processId");
	if (pid !== undefined) instance.pid = pid;
	const safeMode = readSafeMode(record.safeMode);
	if (safeMode !== undefined) instance.safeMode = safeMode;
	if (typeof record.reachable === "boolean") instance.reachable = record.reachable;
	return instance;
}

/**
 * List the editors the official CLI can see via `unity pipeline list`.
 *
 * Unity's own diagnosis for "the bridge cannot connect" starts here: the list
 * says which editors are up, whether each one answers, and whether it opened
 * in Safe Mode — the state in which packages (ours included) are not loaded at
 * all. Returns null when the CLI is absent, so callers fall back to Editor.log
 * heuristics; a CLI that is present but fails still returns a list (empty,
 * with `error`) so the caller can say what was tried.
 */
export async function listPipelineInstancesViaCli(timeoutMs = 10_000): Promise<PipelineInstanceList | null> {
	if (!findUnityCli()) return null;
	let result: UnityCliRunResult;
	try {
		// Safe to kill on a deadline: `pipeline list` only probes local
		// descriptors and never runs work on the editor's main thread.
		result = await runUnityCli(["pipeline", "list", "--format", "json", "--no-banner"], timeoutMs);
	} catch (err) {
		return { instances: [], error: err instanceof Error ? err.message : String(err) };
	}
	if (result.timedOut) return { instances: [], error: "unity pipeline list timed out" };
	const json = result.json;
	const envelope = json && typeof json === "object" && !Array.isArray(json) ? json as Record<string, unknown> : undefined;
	const data = envelope && envelope.data && typeof envelope.data === "object"
		? envelope.data as Record<string, unknown>
		: envelope;
	const rawList = Array.isArray(json)
		? json
		: data && Array.isArray(data.instances)
			? data.instances
			: undefined;
	if (!rawList) {
		const errors = envelope?.errors;
		const firstError = Array.isArray(errors) && errors.length > 0
			? String((errors[0] as { message?: unknown })?.message ?? errors[0])
			: (result.stderr.trim() || `exit code ${result.exitCode}`);
		return { instances: [], error: firstError };
	}
	const instances = rawList
		.map(mapPipelineInstance)
		.filter((instance): instance is PipelineInstance => instance !== undefined);
	return { instances };
}
