// error-envelope.ts — one JSON shape for every failed tool call.
//
// Failures used to render as prefixed text ("Unity error [CODE]: …",
// "Unity bridge reconnecting: …", "unity-mcp error: …"), so a caller that
// parses the content as JSON broke exactly when it most needed the details.
// Every failure is now a JSON object in content[0].text (isError stays true):
//
//   error        the human message
//   code         a stable code (UnityToolError codes, bridge codes, LOCAL_TOOL_ERROR …)
//   retryable    the SAME call can succeed later as is
//   resultKnown  false = it may have run (or still be running): check the state before sending it again
//   transmitted  whether the request reached Unity (absent when it does not apply)
//   hint         what to do next
//   …            the plugin's extra data (argProblems, busyReason, candidates, …)
//
// A call Unity still holds as a job (EDITOR_BUSY with a jobId, run_command's
// TIMEOUT with continuationJobId) also gets the job contract (job-state.ts):
// jobState (queued | running), terminal:false and next {tool:"unity_job",
// action:"wait", jobId}. Its `state`, when present, is the EDITOR's state.

import { heldCallJobFields } from "./job-state.js";
import {
	BridgeDisconnectedError,
	BridgeProtocolError,
	BridgeRequestError,
	ReadinessUnavailableError,
	RequestDeadlineError,
	UnityToolError,
} from "./unity-bridge.js";

export interface ErrorEnvelope {
	error: string;
	code: string;
	retryable: boolean;
	resultKnown: boolean;
	transmitted?: boolean;
	hint?: string;
	[key: string]: unknown;
}

/** A local tool failure that carries a code and structured data (e.g. a stale dialog id with the current one). */
export class LocalToolError extends Error {
	readonly code: string;
	readonly retryable: boolean;
	readonly data: Record<string, unknown>;

	constructor(code: string, message: string, data: Record<string, unknown> = {}, options: { retryable?: boolean } = {}) {
		super(message);
		this.name = "LocalToolError";
		this.code = code;
		this.retryable = options.retryable === true;
		this.data = data;
	}
}

const NOT_SENT = "Nothing was sent to Unity, so retrying is safe.";

/** Next step per bridge code. Only RECONNECT_TIMEOUT and a mid-request drop are described as a reload. */
const BRIDGE_HINTS: Record<string, string> = {
	EDITOR_NOT_RUNNING: `${NOT_SENT} Open the project with unity_open_project; calls work once its bridge is up.`,
	EDITOR_STARTING: `${NOT_SENT} unity_get_status shows why the bridge is not up (loading, Safe Mode, a startup dialog — answer it with unity_manage_dialog — or a missing package).`,
	EDITOR_EXITED: "unity_get_status shows crash context and any recovery dialog; relaunch with unity_open_project.",
	RECONNECT_TIMEOUT: `${NOT_SENT} Check this client's socket attempt and retry state. A domain reload can interrupt the connection. unity_get_status reports the Editor's heartbeat separately.`,
	NOT_CONNECTED: `${NOT_SENT} unity_get_status shows whether the editor is running, reloading or blocked.`,
	AMBIGUOUS_EDITOR: "Scope this server to one editor with UNITY_PROJECT_PATH (CLI: --project); candidates lists them.",
	PROJECT_SCOPE_RELEASED: `${NOT_SENT} The project this server was bound to is gone and nothing replaced it: set UNITY_PROJECT_PATH (CLI: --project) to the project you work on and restart the server, or open that Unity project as the workspace.`,
	CONNECTION_LOST: "The Unity bridge dropped mid-request (likely a recompile/domain reload), so the result is unknown. Check the state it would have changed before retrying: a retry is a new call and can apply a change twice.",
};

/** A call Unity still holds: queued for the main thread, or executing (behind a dialog, or turned into a job). */
function isHeld(data: Record<string, unknown>): boolean {
	return data.queued === true || data.executing === true;
}

/**
 * Advice for a call whose work Unity still holds or still runs (null when it
 * does not): never "change the call", since re-sending it would run the work
 * twice. Covers a held call (queued / executing, maybe with a jobId) and
 * run_command's timed-out or canceled await, whose Task keeps running
 * (taskStillRunning with continuationJobId, taskMayStillRun).
 */
function stillRunningAdvice(data: Record<string, unknown>): string | null {
	const poll = (jobId: string) => `wait for its result with unity_job {action:"wait", jobId:"${jobId}"}`;
	if (data.taskStillRunning === true) {
		const jobId = typeof data.continuationJobId === "string" ? data.continuationJobId : undefined;
		return jobId
			? `Its work is still running in Unity and is tracked — do NOT re-send it; ${poll(jobId)}.`
			: "Its work keeps running in Unity — do NOT re-send it; check the state it changes (read_console, the affected objects or files) before sending a new call.";
	}
	if (data.taskMayStillRun === true) {
		return "Its work may still be running in Unity (it stops only where it checks McpCancellation.Token) — do NOT re-send it blindly; check the state it changes first.";
	}
	if (!isHeld(data)) return null;
	const jobId = typeof data.jobId === "string" ? data.jobId : undefined;
	if (jobId) {
		const where = data.executing === true ? "is still executing" : "stays queued and runs once the editor gets to it";
		return `This call ${where} — do NOT re-send it; ${poll(jobId)}.`;
	}
	return "This call stays queued in Unity and still runs once the editor is unblocked — do NOT re-send it.";
}

/** The retry note for a failure whose work is not running any more. */
function retryAdvice(code: string, retryable: boolean): string {
	if (code === "CANCELED") return "It was canceled on request: check the state, and send a new call only if you still want it.";
	if (code === "INTERRUPTED") return "It may have partly or fully run and was NOT run again: check the state it changes before sending it as a new call.";
	return retryable
		? "The same call is retryable: it can succeed later."
		: "Not retryable as is: change the call or the editor state first.";
}

/**
 * The advice for a structured plugin error. A call Unity still holds
 * (queued:true, or executing behind a dialog) must never read as "change the
 * call": re-sending it would run the work twice.
 */
export function unityErrorAdvice(err: UnityToolError): string {
	return stillRunningAdvice(err.data) ?? retryAdvice(err.code, err.retryable);
}

/**
 * Whether an answer leaves the outcome open: the call may have run or may
 * still be running (a held call, a Task that keeps running, a call a reload
 * cut off: INTERRUPTED). A plain TIMEOUT result is not enough: several tools
 * time out with nothing applied (retryable:true).
 */
function outcomeOpen(data: Record<string, unknown>, code: string): boolean {
	return isHeld(data) || data.taskStillRunning === true || data.taskMayStillRun === true || code === "INTERRUPTED";
}

/** The envelope for any thrown error. `fallbackCode` names plain Errors (LOCAL_TOOL_ERROR for local tools). */
export function errorEnvelope(err: unknown, options: { fallbackCode?: string; fallbackResultKnown?: boolean } = {}): ErrorEnvelope {
	if (err instanceof ReadinessUnavailableError) {
		return { error: err.message, code: err.code, retryable: true, resultKnown: !err.transmitted,
			transmitted: err.transmitted, hint: err.hint, retryAfterMs: 5000, routedTo: err.routedTo };
	}
	if (err instanceof BridgeDisconnectedError) {
		const code = err.code ?? (err.retriable ? "NOT_CONNECTED" : "CONNECTION_LOST");
		// retriable means "never transmitted"; an EDITOR_EXITED of a running call is the one sent-and-lost case with a code.
		const transmitted = !err.retriable;
		return {
			error: err.message,
			code,
			retryable: err.retriable,
			resultKnown: !transmitted,
			transmitted,
			hint: err.hint ?? BRIDGE_HINTS[code] ?? (err.retriable ? BRIDGE_HINTS.NOT_CONNECTED : BRIDGE_HINTS.CONNECTION_LOST),
			...(err.released && { released: err.released }),
			...(err.candidates && { candidates: err.candidates }),
			...err.connectionDiagnostics,
			...(err.routedTo && { routedTo: err.routedTo }),
		};
	}
	if (err instanceof BridgeRequestError) {
		return {
			error: err.message,
			code: err.code,
			retryable: err.retriable,
			resultKnown: !err.transmitted,
			transmitted: err.transmitted,
			hint: err.transmitted
				? "The result is unknown: check the state the call would have changed before sending it again. For work that crosses a compile or domain reload use detach:true and unity_job."
				: NOT_SENT,
		};
	}
	if (err instanceof RequestDeadlineError) {
		return {
			error: err.message,
			code: err.code,
			retryable: false,
			resultKnown: !err.transmitted,
			transmitted: err.transmitted,
			hint: err.transmitted
				? "The call may still complete in Unity. Check its effect before re-running it; long work belongs in detach:true + unity_job."
				: "The call was never sent.",
		};
	}
	if (err instanceof BridgeProtocolError) {
		return {
			error: err.message,
			code: err.code,
			retryable: false,
			resultKnown: err.transmitted === false,
			...(err.transmitted !== undefined && { transmitted: err.transmitted }),
			hint: err.transmitted === false
				? "The request was refused before sending; shrink it."
				: "The bridge connection is broken for good in this server process; restart the MCP server.",
		};
	}
	if (err instanceof UnityToolError) {
		const data = err.data;
		// A TIMEOUT frame stays open too: the only one is a job's tracked Task that outlived the job's budget.
		const resultKnown = typeof data.resultKnown === "boolean"
			? data.resultKnown
			: !(outcomeOpen(data, err.code) || err.code === "TIMEOUT");
		// The plugin's own hint is specific (the schema to look up, the action to call); the retry note is the
		// fallback. A call Unity still holds always gets the do-not-re-send advice.
		const hint = stillRunningAdvice(data)
			?? (typeof data.hint === "string" && data.hint.length > 0 ? data.hint : retryAdvice(err.code, err.retryable));
		return { ...err.toJSON(), error: err.message, code: err.code, retryable: err.retryable, resultKnown, transmitted: true, hint, ...heldCallJobFields(data) };
	}
	if (err instanceof LocalToolError) {
		return { error: err.message, code: err.code, retryable: err.retryable, resultKnown: true, ...err.data };
	}
	const message = err instanceof Error ? err.message : String(err);
	const rec = (err && typeof err === "object" ? err : {}) as Record<string, unknown>;
	const code = typeof rec.code === "string" && rec.code.length > 0 ? rec.code : options.fallbackCode ?? "ERROR";
	const retryable = rec.retryable === true || rec.retriable === true;
	return {
		error: message,
		code,
		retryable,
		resultKnown: options.fallbackResultKnown ?? true,
		...(Array.isArray(rec.candidates) && { candidates: rec.candidates }),
		...(rec.details !== undefined && { details: rec.details }),
		...(typeof rec.busyReason === "string" && { busyReason: rec.busyReason }),
	};
}

/**
 * A result that reports a failure (a string `error`: plugin answers, pipeline
 * failures, local tools' success:false) as an envelope: the result's own
 * fields plus code / retryable / resultKnown / hint where they were missing,
 * by the same rules as a thrown plugin error. Unity answered, so resultKnown
 * defaults to true, except when the work may have run or may still be running
 * (queued / executing, taskStillRunning / taskMayStillRun, INTERRUPTED): then
 * it is false and the hint says not to re-send. Otherwise the result's own
 * hint, else the plugin's `suggestion`, is the hint. `transmitted` is set when
 * the caller knows (a Unity tool result: true).
 */
export function resultErrorEnvelope(result: Record<string, unknown>, options: { transmitted?: boolean } = {}): ErrorEnvelope {
	const { error, code, retryable, resultKnown, hint, ...rest } = result;
	const codeText = typeof code === "string" && code.length > 0 ? code : "TOOL_ERROR";
	const own = typeof hint === "string" && hint.length > 0 ? hint
		: typeof result.suggestion === "string" && result.suggestion.length > 0 ? result.suggestion
		: null;
	return {
		error: typeof error === "string" ? error : typeof result.note === "string" ? result.note : "The call failed.",
		code: codeText,
		retryable: retryable === true,
		resultKnown: typeof resultKnown === "boolean" ? resultKnown : !outcomeOpen(result, codeText),
		...(options.transmitted !== undefined && typeof rest.transmitted !== "boolean" && { transmitted: options.transmitted }),
		...rest,
		hint: stillRunningAdvice(result) ?? own ?? retryAdvice(codeText, retryable === true),
		...heldCallJobFields(result),
	};
}

/** A local tool's answer that reports a failure (success:false: player commands, host-side job answers, asset transactions). */
export function isFailedLocalResult(result: unknown): result is Record<string, unknown> {
	return !!result && typeof result === "object" && !Array.isArray(result) && (result as Record<string, unknown>).success === false;
}

/**
 * UNITY_MCP_PRETTY_RESULTS=1 (or true) indents the JSON of every tool result,
 * for a person reading raw MCP traffic. Unset, results are one line: the
 * indentation is about half of a result's bytes and tells a model nothing.
 */
export function prettyResults(env: NodeJS.ProcessEnv = process.env): boolean {
	return /^(1|true)$/i.test(env.UNITY_MCP_PRETTY_RESULTS?.trim() ?? "");
}

/**
 * The JSON text of a tool result, successful or failed (see prettyResults).
 * A tool that returns nothing (undefined has no JSON form) reads as null.
 */
export function resultJson(value: unknown): string {
	return (prettyResults() ? JSON.stringify(value, null, 2) : JSON.stringify(value)) ?? "null";
}

/** MCP error content for a thrown error; `extra` fields (routedTo) go last. */
export function errorToContent(
	err: unknown,
	options?: { fallbackCode?: string; fallbackResultKnown?: boolean; extra?: Record<string, unknown> },
): { content: Array<{ type: "text"; text: string }>; isError: true } {
	return { content: [{ type: "text", text: resultJson({ ...errorEnvelope(err, options), ...options?.extra }) }], isError: true };
}
