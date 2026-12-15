// job-wait.ts — unity_job {action:"wait"}: one call that blocks until a
// detached job ends, instead of an agent polling status in a loop.
//
// It asks for the same answer unity_job status gives (the editor's
// job_status, or the host-side fallback while the bridge is down) about once
// a second:
//
//   terminal:true    completed, failed, canceled, interrupted — or the
//                    fallback's "unknown" (EDITOR_EXITED / EDITOR_NOT_RUNNING)
//                    — ends the wait
//   terminal:false   queued, running, reloading, unreachable — and any state
//                    word this server does not know: keep waiting; except
//                    an answer with actionRequired:true (unreachable until the
//                    scope is fixed: PROJECT_SCOPE_RELEASED, ambiguous or
//                    refused editors), which ends the wait after a few seconds
//                    (JOB_WAIT_ACTION_DWELL_MS: a wrapper that loops on
//                    terminal:false still cannot spin) with waitStopped
//   JOB_NOT_FOUND    returned exactly as status returns it (and
//                    JOB_PROJECT_MISMATCH is thrown by the poll, as for status)
//
// The states are job-state.ts's enum; terminal, when present, decides.
//
// Every other return is the last answer plus waitedMs and waitTimedOut. The
// client canceling the request (Esc) ends the wait at once with
// canceledWait:true; the job itself keeps running.

import { isJobNotFound } from "./job-fallback.js";
import { isTerminalJobState } from "./job-state.js";
import { abortableDelay } from "./unity-bridge.js";

/**
 * Under the 60 s tool timeout of MCP SDK clients and Codex (its default
 * tool_timeout_sec; progress does not extend it), poll overhead included: a
 * default wait answers waitTimedOut instead of dying as a client timeout —
 * which is itself a client cancel. Longer waits pass timeoutMs.
 */
export const JOB_WAIT_DEFAULT_MS = 50_000;
export const JOB_WAIT_MIN_MS = 1_000;
export const JOB_WAIT_MAX_MS = 600_000;
/** job_status is answered on the editor's request thread: cheap, but not worth asking more often. */
export const JOB_WAIT_POLL_MS = 1_000;
/** At most one progress notification per this many ms. */
export const JOB_WAIT_PROGRESS_MS = 5_000;
/** How long a wait rides out an answer that needs action (actionRequired) before it returns it. */
export const JOB_WAIT_ACTION_DWELL_MS = 5_000;

/** unity_job wait's timeoutMs: 50 s by default, clamped to 1 s – 10 min. */
export function jobWaitTimeoutMs(value: unknown): number {
	if (value === undefined || value === null || value === "") return JOB_WAIT_DEFAULT_MS;
	const ms = typeof value === "number" ? value : typeof value === "string" ? Number(value) : Number.NaN;
	if (!Number.isFinite(ms)) throw new Error(`timeoutMs must be a number of milliseconds (${JOB_WAIT_MIN_MS}–${JOB_WAIT_MAX_MS}).`);
	return Math.min(JOB_WAIT_MAX_MS, Math.max(JOB_WAIT_MIN_MS, Math.round(ms)));
}

/** A job answer that will not change any more: its terminal flag, else (plugins older than the flag) its state. */
export function isTerminalJobAnswer(answer: Record<string, unknown>): boolean {
	if (typeof answer.terminal === "boolean") return answer.terminal;
	return isTerminalJobState(answer.state);
}

/** An MCP progress notification's payload (the caller adds the progressToken). */
export interface JobWaitProgress {
	progress: number;
	total?: number;
	message?: string;
}

export interface JobWaitOptions {
	timeoutMs: number;
	/** One unity_job status answer. `reconnectWaitMs` is the time left: a reload wait must not run past it. */
	poll: (signal: AbortSignal | undefined, reconnectWaitMs: number) => Promise<unknown>;
	/** The MCP request's cancellation. */
	signal?: AbortSignal;
	onProgress?: (progress: JobWaitProgress) => void;
	/** Tests only. */
	pollMs?: number;
	/** Tests only. */
	progressMs?: number;
	/** Tests only. */
	actionDwellMs?: number;
}

/** "Job abc running: Building — Compiling scripts 40% (waited 12s)" */
function describeWait(jobId: string, answer: Record<string, unknown>, waitedMs: number): string {
	const state = typeof answer.state === "string" ? answer.state : "pending";
	let detail = "";
	const progress = answer.progress;
	if (progress && typeof progress === "object" && !Array.isArray(progress)) {
		const p = progress as Record<string, unknown>;
		const text = [p.title, p.info].filter((s): s is string => typeof s === "string" && s.length > 0).join(" — ");
		const pct = typeof p.pct === "number" ? `${Math.round(p.pct * 100)}%` : "";
		detail = [text, pct, p.status === "stale" ? "(last reported)" : ""].filter(Boolean).join(" ");
	}
	return `Job ${jobId} ${state}${detail ? `: ${detail}` : ""} (waited ${Math.round(waitedMs / 1000)}s)`;
}

/** Polls until the job's answer is terminal, the timeout passes or the signal aborts. */
export async function waitForJob(jobId: string, options: JobWaitOptions): Promise<unknown> {
	const { timeoutMs, poll, signal, onProgress } = options;
	const pollMs = options.pollMs ?? JOB_WAIT_POLL_MS;
	const progressMs = options.progressMs ?? JOB_WAIT_PROGRESS_MS;
	const actionDwellMs = options.actionDwellMs ?? JOB_WAIT_ACTION_DWELL_MS;
	const started = Date.now();
	let last: Record<string, unknown> | null = null;
	let lastProgressAt: number | null = null;
	const finish = (extra: Record<string, unknown>) => ({ ...(last ?? { jobId }), waitedMs: Date.now() - started, ...extra });
	const canceled = () => finish({
		waitTimedOut: false,
		canceledWait: true,
		waitNote: `Only the wait was canceled: the job keeps running. unity_job {action:"cancel", jobId:"${jobId}"} cancels the job.`,
	});

	for (;;) {
		if (signal?.aborted) return canceled();
		let answer: unknown;
		try {
			answer = await poll(signal, Math.max(0, timeoutMs - (Date.now() - started)));
		} catch (error) {
			if (signal?.aborted) return canceled();
			throw error;
		}
		// Not found, or not a job answer at all: exactly what status gives.
		if (!answer || typeof answer !== "object" || Array.isArray(answer) || isJobNotFound(answer)) return answer;
		const record = answer as Record<string, unknown>;
		// An error about the request itself (no job state): nothing to wait for.
		if (typeof record.error === "string" && record.state === undefined && record.terminal === undefined) return answer;
		last = record;
		if (isTerminalJobAnswer(record)) return finish({ waitTimedOut: false });
		if (signal?.aborted) return canceled();
		const waitedMs = Date.now() - started;
		if (record.actionRequired === true && waitedMs >= Math.min(actionDwellMs, timeoutMs)) {
			return finish({
				waitTimedOut: false,
				waitStopped: "action_required",
				waitNote: "Stopped early: the job cannot be reached until what hint names is fixed, and waiting longer would not change that. It is not terminal (it may still run in its editor): never resubmit it; wait again once the scope is fixed.",
			});
		}
		if (waitedMs >= timeoutMs) return finish({ waitTimedOut: true });
		if (onProgress && (lastProgressAt === null || Date.now() - lastProgressAt >= progressMs)) {
			lastProgressAt = Date.now();
			try {
				// Seconds waited (0.1 s steps) keep rising, as MCP progress must.
				onProgress({ progress: Math.round(waitedMs / 100) / 10, message: describeWait(jobId, record, waitedMs) });
			} catch {
				// a progress observer never breaks the wait
			}
		}
		await abortableDelay(Math.min(pollMs, timeoutMs - waitedMs), signal);
	}
}
