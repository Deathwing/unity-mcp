// job-state.ts — the one contract for every answer about a detached job.
//
// Every answer that carries a jobId and describes that job's state also
// carries `terminal` (boolean) and, while terminal is false, `next`: the call
// that waits for it. `terminal` is the authoritative flag; `state` is one of
// JOB_STATES:
//
//   pending (terminal:false — the work may still execute: never resubmit)
//     queued       accepted, waiting for the editor's main thread
//     running      executing (also a run_command Task tracked past its await budget)
//     reloading    a domain reload cut it off; the new domain picks it up under the same jobId
//     unreachable  host-side: the editor cannot be reached right now; the job is unaffected if it still runs
//   terminal (terminal:true — it will not change any more)
//     completed    finished (result)
//     failed       finished with an error (error, code; executed:false = never ran)
//     canceled     canceled before or while it ran
//     interrupted  a reload cut it off and it could not be picked up again: check the state it changes
//     unknown      host-side: no editor runs it (EDITOR_EXITED / EDITOR_NOT_RUNNING) or the editor
//                  has no record of it (JOB_NOT_FOUND): outcome unknown, check the state
//
// Words that are NOT job states, though they share answers with a jobId:
// EDITOR_BUSY's `state` is the EDITOR's state (ready, compiling, reloading,
// playing, settling, blocked_by_dialog, stalled; the job's own is `jobState`);
// activeWork[].state is `executing` (a call holding the main thread) or
// `resuming` (a detached job waiting to be picked up after a reload). A state
// string outside JOB_STATES (a newer plugin) counts as pending: keep waiting.

/** Job states while the work may still execute (terminal:false). */
export const PENDING_JOB_STATES = ["queued", "running", "reloading", "unreachable"] as const;
/** Job states that never change again (terminal:true). */
export const TERMINAL_JOB_STATES = ["completed", "failed", "canceled", "interrupted", "unknown"] as const;
/** Every job state any answer can carry, editor-side and host-side. */
export const JOB_STATES = [...PENDING_JOB_STATES, ...TERMINAL_JOB_STATES] as const;
export type JobState = (typeof JOB_STATES)[number];

const TERMINAL: ReadonlySet<string> = new Set(TERMINAL_JOB_STATES);

/** True only for a state that never changes again; unknown words are pending (keep waiting, never resubmit). */
export function isTerminalJobState(state: unknown): boolean {
	return typeof state === "string" && TERMINAL.has(state);
}

/** The call that waits for an unfinished job (`next` on every answer with terminal:false). */
export interface JobPollAction {
	tool: "unity_job";
	action: "wait";
	jobId: string;
}

export function jobPollAction(jobId: string): JobPollAction {
	return { tool: "unity_job", action: "wait", jobId };
}

/** The contract in one line, for tool descriptions. */
export const JOB_STATE_SUMMARY =
	`state is one of ${PENDING_JOB_STATES.join(" | ")} (terminal:false — the work may still execute: never resubmit; next names the call that waits for it) ` +
	`or ${TERMINAL_JOB_STATES.join(" | ")} (terminal:true). terminal is authoritative: keep waiting while it is false, whatever the state word (an unrecognised one included).`;

/**
 * A job answer (an object with a jobId and a state or terminal flag) with
 * `terminal` always a boolean — the plugin's own flag, else derived from the
 * state — and `next` while it is false. Anything else is returned unchanged.
 */
export function withJobContract<T>(answer: T): T {
	if (!answer || typeof answer !== "object" || Array.isArray(answer)) return answer;
	const record = answer as Record<string, unknown>;
	if (typeof record.jobId !== "string" || record.jobId.length === 0) return answer;
	if (typeof record.state !== "string" && typeof record.terminal !== "boolean") return answer;
	const terminal = typeof record.terminal === "boolean" ? record.terminal : isTerminalJobState(record.state);
	const { next: _next, ...rest } = record;
	return (terminal
		? { ...rest, terminal }
		: { ...rest, terminal, next: jobPollAction(record.jobId) }) as T;
}

/**
 * A job answer whose `result` is a cut run_command response (resultTruncated)
 * says so at its own top, ahead of `result`: a client that
 * reads only the envelope (state completed, success) must not take the data
 * for complete. Copies resultTruncated, resultNote and resultPath, plus
 * resultPathComplete (whether the saved file is complete) and resultPathUnavailable
 * (why there is none); anything else is returned unchanged.
 */
export function withResultReport<T>(answer: T): T {
	if (!answer || typeof answer !== "object" || Array.isArray(answer)) return answer;
	const record = answer as Record<string, unknown>;
	const inner = record.result;
	if (!inner || typeof inner !== "object" || Array.isArray(inner)) return answer;
	const report = inner as Record<string, unknown>;
	if (report.resultTruncated !== true) return answer;
	const { result, ...rest } = record;
	return {
		...rest,
		resultTruncated: true,
		...(typeof report.resultNote === "string" && { resultNote: report.resultNote }),
		...(typeof report.resultPath === "string" && { resultPath: report.resultPath }),
		...(typeof report.resultPathComplete === "boolean" && { resultPathComplete: report.resultPathComplete }),
		...(typeof report.resultPathUnavailable === "string" && { resultPathUnavailable: report.resultPathUnavailable }),
		result,
	} as T;
}

/** A job list answer ({jobs:[…]}) with every row under the contract. */
export function withJobListContract<T>(answer: T): T {
	if (!answer || typeof answer !== "object" || Array.isArray(answer)) return answer;
	const jobs = (answer as Record<string, unknown>).jobs;
	if (!Array.isArray(jobs)) return answer;
	return { ...(answer as Record<string, unknown>), jobs: jobs.map((row) => withJobContract(row)) } as T;
}

/**
 * Fields that put a failed call still held by Unity under the contract: an
 * EDITOR_BUSY with a jobId (queued or executing, now a job) or a TIMEOUT whose
 * Task keeps running (continuationJobId). Null for any other failure.
 */
export function heldCallJobFields(data: Record<string, unknown>): { jobState: "queued" | "running"; terminal: false; next: JobPollAction } | null {
	if (data.taskStillRunning === true && typeof data.continuationJobId === "string" && data.continuationJobId.length > 0) {
		return { jobState: "running", terminal: false, next: jobPollAction(data.continuationJobId) };
	}
	if (typeof data.jobId === "string" && data.jobId.length > 0 && (data.queued === true || data.executing === true)) {
		return { jobState: data.executing === true ? "running" : "queued", terminal: false, next: jobPollAction(data.jobId) };
	}
	return null;
}
