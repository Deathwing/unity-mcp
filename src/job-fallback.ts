// job-fallback.ts — what unity_job answers while the bridge cannot reach the editor.
//
// A detached job lives in the EDITOR: a domain reload keeps it (the new
// domain picks it up under the same jobId), so "Not connected to Unity" is the
// wrong answer to "how is my job doing?" during a reload — it reads like the
// editor is gone and invites resubmitting the mutation. Instead unity_job
// answers with a normal JSON result built here from what the bridge knows:
//
//   reloading    the editor this server was connected to is alive and the
//                drop is recent: ask for the same jobId again, do not resubmit
//   unknown      terminal — the editor exited (EDITOR_EXITED) or no editor
//                runs for the project (EDITOR_NOT_RUNNING): the job is not
//                running anywhere, its outcome is unknown
//   unreachable  anything else (never connected, ambiguous editors, a failed
//                handshake, a long outage): not terminal, not called a reload.
//                When waiting cannot help (PROJECT_SCOPE_RELEASED, ambiguous
//                editors, a refused editor) it also says actionRequired:true
//                with the fix in hint, and unity_job wait stops early.
//
// lastKnown is this server process's own record of the job (detach ack,
// earlier polls); a fresh CLI process has none. These states are part of the
// one job state enum (job-state.ts); unity_job adds next to every answer that
// is not terminal.

import * as fs from "node:fs";
import * as path from "node:path";
import { LocalToolError } from "./error-envelope.js";
import { isTerminalJobState } from "./job-state.js";
import { BridgeDisconnectedError, sameProjectPath, type BridgeOutage, type JobLedgerEntry } from "./unity-bridge.js";

/** A drop older than this is not presented as a reload any more. */
export const RELOAD_OUTAGE_LIMIT_MS = 120_000;

export type JobOutageState = "reloading" | "unknown" | "unreachable";

export interface JobOutageInput {
	error: unknown;
	outage: BridgeOutage;
	/** The scoped editor's port-file state, when a port file exists. */
	editorState?: string | null;
}

function errorCode(error: unknown): string | undefined {
	return error instanceof BridgeDisconnectedError ? error.code : undefined;
}

/**
 * Classifies an unreachable bridge for a job answer. `action` is set when
 * waiting cannot help — the scope or the editors must change first (a
 * released binding, ambiguous editors, a refused editor): the job is still
 * not terminal (it may run on in its editor), but the answer says
 * actionRequired and unity_job wait stops early (job-wait.ts).
 */
export function classifyJobOutage(input: JobOutageInput): { state: JobOutageState; code: string; reason: string; action?: string } {
	const code = errorCode(input.error);
	const { outage } = input;
	if (outage.editorExit || code === "EDITOR_EXITED") {
		return { state: "unknown", code: "EDITOR_EXITED", reason: `the editor process${outage.editorExit ? ` (pid ${outage.editorExit.pid})` : ""} exited (crash or quit)` };
	}
	if (code === "EDITOR_NOT_RUNNING") {
		return { state: "unknown", code, reason: "no Unity editor is running for the project" };
	}
	const handshake = outage.lastFailure?.kind === "handshake";
	if (outage.lastFailure?.kind === "capacity") {
		return { state: "unreachable", code: "EDITOR_CLIENT_LIMIT", reason: outage.lastFailure.message };
	}
	if (outage.lastFailure?.kind === "refused" && code === "EDITOR_TRANSPORT_REFUSED") {
		return { state: "unreachable", code, reason: outage.lastFailure.message };
	}
	// An editor whose welcome contradicted its port file was refused: it is not ours, not reloading.
	const identity = outage.lastFailure?.kind === "identity";
	// An editor whose project is no Unity project folder here was refused: never this server's.
	const missingProject = outage.lastFailure?.kind === "missing_project";
	// The binding's folder is gone and nothing replaced it: no editor is dialled at all.
	const released = code === "PROJECT_SCOPE_RELEASED" || outage.lastFailure?.kind === "scope_released";
	const ambiguous = code === "AMBIGUOUS_EDITOR" || outage.lastFailure?.kind === "ambiguous";
	const recent = (outage.disconnectedForMs ?? 0) < RELOAD_OUTAGE_LIMIT_MS;
	if (outage.editorPid !== null && outage.editorAlive === true && recent && !handshake && !identity && !missingProject && !released && !ambiguous) {
		return { state: "reloading", code: "RELOADING", reason: `the editor (pid ${outage.editorPid}) is alive and the bridge dropped ${Math.round((outage.disconnectedForMs ?? 0) / 1000)}s ago` };
	}
	const scopeFix = "set UNITY_PROJECT_PATH (CLI: --project) to the job's project and restart the server, then ask for the same jobId again — never resubmit";
	if (released) {
		const project = input.error instanceof BridgeDisconnectedError ? input.error.released?.project : undefined;
		return {
			state: "unreachable",
			code: "PROJECT_SCOPE_RELEASED",
			reason: `this server's project binding was dropped${project ? ` (${project} is gone)` : ""} and nothing replaced it, so no editor is used`,
			action: `Waiting does not change this: ${scopeFix}. unity_get_status shows scopeReleased.`,
		};
	}
	const why = ambiguous ? "several editors are live and none matches this server's project"
		: identity ? `the editor found through the port file answered as another project and was not used (${outage.lastFailure?.message ?? "identity mismatch"})`
		: missingProject ? `the only editor found serves a project that is no Unity project folder on this machine and was not used (${outage.lastFailure?.message ?? "missing project"})`
		: handshake ? `the editor's bridge refused the handshake (${outage.lastFailure?.message ?? "no welcome"})`
		: !outage.everConnected ? "this server process has not connected to the editor yet"
		: outage.editorPid === null ? "the editor's pid is unknown"
		: !recent ? `the bridge has been down for ${Math.round((outage.disconnectedForMs ?? 0) / 1000)}s`
		: "the editor's state is unknown";
	const action = ambiguous ? `Waiting rarely changes this: ${scopeFix}; candidates in unity_get_status / unity_doctor list the live editors.`
		: identity || missingProject ? `Waiting rarely changes this: unity_get_status (refusedEditor) says which editor was refused and why; if the job ran in another project's editor, ${scopeFix}.`
		: undefined;
	// A connect timeout or an unsent query says only "not connected"; the last attempt says why.
	const generic = code === undefined || code === "NOT_CONNECTED";
	return { state: "unreachable", code: generic && ambiguous ? "AMBIGUOUS_EDITOR" : code ?? "NOT_CONNECTED", reason: why, ...(action && { action }) };
}

function describeLastKnown(entry: JobLedgerEntry | null): Record<string, unknown> | null {
	if (!entry) return null;
	return {
		jobId: entry.jobId,
		...(entry.tool && { tool: entry.tool }),
		state: entry.lastState,
		...(entry.lastProgress !== undefined && { progress: entry.lastProgress }),
		submittedAt: new Date(entry.submittedAt).toISOString(),
		lastSeenAt: new Date(entry.lastSeenAt).toISOString(),
		...(entry.editorPid !== null && { editorPid: entry.editorPid }),
		...(entry.project && { project: entry.project }),
	};
}

const LEDGER_NOTE = "lastKnown comes from this server process (the detach answer and earlier polls); a fresh CLI process has none.";

/** unity_job {action:"status"} while unreachable. */
export function jobStatusFallback(jobId: string, input: JobOutageInput, lastKnown: JobLedgerEntry | null): Record<string, unknown> {
	const c = classifyJobOutage(input);
	const base = {
		jobId,
		reachable: false,
		...(input.outage.editorPid !== null && { editorPid: input.outage.editorPid }),
		...(input.outage.disconnectedForMs !== null && { disconnectedForMs: input.outage.disconnectedForMs }),
		...(input.editorState && { editorState: input.editorState }),
		lastKnown: describeLastKnown(lastKnown),
	};
	if (c.state === "reloading") {
		return {
			...base,
			state: "reloading",
			terminal: false,
			willResume: true,
			editorAlive: true,
			retryAfterMs: 2_000,
			note: "Unity is reloading its script domain (the editor process is alive and re-advertises its bridge). The job stays in the editor under this jobId and the new domain picks it up: ask for the same jobId again (unity_job wait keeps waiting by itself); do not resubmit. " + LEDGER_NOTE,
		};
	}
	if (c.state === "unknown") {
		return {
			...base,
			state: "unknown",
			terminal: true,
			success: false,
			code: c.code,
			error: `The job's outcome is unknown: ${c.reason}, so it is not running anywhere.`,
			retryable: false,
			resultKnown: false,
			hint: "Do not assume it ran or did not run: check the project state before sending it again. unity_get_status shows crash context; unity_open_project relaunches.",
			note: `The job's outcome is unknown: ${c.reason}, so it is not running anywhere. Do not assume it ran or did not run — check the project state. unity_get_status shows crash context; unity_open_project relaunches. ${LEDGER_NOTE}`,
		};
	}
	return {
		...base,
		state: "unreachable",
		terminal: false,
		code: c.code,
		// Not terminal (the job may run on in its editor), but no wait resolves it: fix what hint says first.
		...(c.action && { actionRequired: true, hint: c.action }),
		retryAfterMs: 5_000,
		error: input.error instanceof Error ? input.error.message : String(input.error),
		note: `Unity cannot be reached (${c.reason}); this is not reported as a reload. If the editor still runs, the job is unaffected: ask for the same jobId again once ${c.action ? "the scope is fixed (hint)" : "unity_get_status shows the bridge up"}. Do not resubmit. ${LEDGER_NOTE}`,
	};
}

/** unity_job {action:"list"} while unreachable: the host-side ledger. */
export function jobListFallback(input: JobOutageInput, jobs: JobLedgerEntry[]): Record<string, unknown> {
	const c = classifyJobOutage(input);
	return {
		reachable: false,
		state: c.state,
		...(c.state !== "reloading" && { code: c.code }),
		...(c.action && { actionRequired: true, hint: c.action }),
		source: "host-ledger",
		...(c.code === "EDITOR_CLIENT_LIMIT" && {
			retryAfterMs: 5_000,
			hint: "Retry when a slot is free, or use an already-authorized shared HTTP endpoint for this project.",
		}),
		// Each row is a job answer: terminal from its last known state (none known: not terminal).
		jobs: jobs.map((j) => ({ ...describeLastKnown(j), terminal: isTerminalJobState(j.lastState) })),
		note: `Unity cannot be reached (${c.reason}). These are the jobs this server process submitted or polled, with their last known state; the editor's own list is authoritative once it answers. ${c.state === "reloading" ? "Poll again shortly." : ""}`.trim(),
	};
}

/** unity_job {action:"cancel"} while unreachable: the cancel was NOT delivered. */
export function jobCancelFallback(jobId: string, input: JobOutageInput, lastKnown: JobLedgerEntry | null): Record<string, unknown> {
	const c = classifyJobOutage(input);
	const lost = input.error instanceof BridgeDisconnectedError && !input.error.retriable && input.error.code === "CONNECTION_LOST";
	return {
		jobId,
		cancel: lost ? "unknown" : "not_sent",
		state: c.state,
		reachable: false,
		...(c.state === "reloading" && { jobWillResume: true }),
		...(c.state !== "reloading" && { code: c.code }),
		...(c.action && { actionRequired: true, hint: c.action }),
		lastKnown: describeLastKnown(lastKnown),
		note: lost
			? "The bridge dropped while the cancel was in flight, so it may or may not have reached Unity. Check unity_job status once it answers and cancel again if the job still runs."
			: c.state === "reloading"
				? "The cancel was NOT delivered: Unity is reloading. The job resumes after the reload — send the cancel again once unity_job status answers."
				: `The cancel was NOT delivered: ${c.reason}.`,
	};
}

// ─── Jobs of another project's editor ─────────────────────────
//
// A detached job lives in the editor that ran it, which mirrors it to
// <project>/Temp/UnityMCP/job-<id>.json (JobRegistry/StatusFileStore). Asking
// another project's editor about it can only answer JOB_NOT_FOUND, which reads
// like "the job is gone". These helpers say which project holds it instead.

/** The plugin's status file for a job (StatusFileStore.PathFor("job-" + id); SafeName maps both separators and Windows' invalid file-name chars to '_'). */
export function jobStatusFilePath(project: string, jobId: string): string {
	return path.join(project, "Temp", "UnityMCP", `job-${jobId.replace(/[<>:"/\\|?*\u0000-\u001f]/g, "_")}.json`);
}

/** The first of `projects` whose editor holds (or held) the job, by its status file; null when none does. */
export function locateJobProject(jobId: string, projects: ReadonlyArray<string | null | undefined>, exists: (file: string) => boolean = fs.existsSync): string | null {
	const seen: string[] = [];
	for (const project of projects) {
		if (!project || seen.some((p) => sameProjectPath(p, project))) continue;
		seen.push(project);
		try {
			if (exists(jobStatusFilePath(project, jobId))) return project;
		} catch {
			// unreadable project folder: not this one
		}
	}
	return null;
}

/** JOB_PROJECT_MISMATCH: the job belongs to another project's editor than the one this server talks to. */
export function jobProjectMismatchError(jobId: string, jobProject: string, editorProject: string, lastKnown: JobLedgerEntry | null): LocalToolError {
	return new LocalToolError(
		"JOB_PROJECT_MISMATCH",
		`Job '${jobId}' belongs to the editor for ${jobProject}, but this server talks to the editor for ${editorProject}. A job lives in the editor that ran it, so this editor cannot report on it (it would answer JOB_NOT_FOUND).`,
		{
			jobId,
			jobProject,
			editorProject,
			...(lastKnown && { lastKnown: describeLastKnown(lastKnown) }),
			hint: `Query it through a server scoped to ${jobProject}: UNITY_PROJECT_PATH=${jobProject} (CLI: --project ${JSON.stringify(jobProject)}). Do not resubmit the job: it may have run.`,
		},
	);
}

/**
 * A JOB_NOT_FOUND answer from the connected editor, marked as a failed call
 * (success:false, like the same answer from a Unity tool), with the editor's
 * project named so it is not read as "the job is gone". It is a job answer
 * too: state unknown, terminal:true — this editor will never report on it, so
 * there is nothing to wait for (and the outcome is unknown: check the state).
 */
export function annotateJobNotFound(answer: Record<string, unknown>, editorProject: string | null, jobId?: string): Record<string, unknown> {
	const job = { ...(jobId && { jobId }), state: "unknown", terminal: true };
	if (!editorProject) return { success: false, ...answer, ...job };
	return {
		success: false,
		...answer,
		...job,
		editorProject,
		note: `Answered by the editor for ${editorProject}. Jobs live in the editor that ran them: a job submitted to another project's editor is only known there.`,
	};
}

/** True for the plugin's job_status / job_cancel answer about an unknown jobId. */
export function isJobNotFound(answer: unknown): answer is Record<string, unknown> {
	return !!answer && typeof answer === "object" && (answer as Record<string, unknown>).code === "JOB_NOT_FOUND";
}
