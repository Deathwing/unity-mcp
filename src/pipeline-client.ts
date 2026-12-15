// pipeline-client.ts — HTTP client for Unity's official com.unity.pipeline
// command server (Unity 6.0+, optional in a project).
//
// The package's editor HTTP server binds 127.0.0.1 on 7800-7849 and leaves a
// descriptor at <project>/Library/Pipeline/.unity-pipeline-port that carries
// the port, the owning editor's pid, a heartbeat and the bearer token every
// request must present. Everything in here is pure or injectable (fetch,
// readFile, pidAlive, now) so it can be tested without a network or an editor.

import * as path from "node:path";
import * as fs from "node:fs";

export interface PipelineDescriptor {
	pid: number;
	port: number;
	projectPath: string;
	projectName?: string;
	unityVersion?: string;
	/** "editor" | "batchmode" */
	mode?: string;
	startedAt?: string;
	/** ISO UTC, rewritten on every heartbeat. */
	lastHeartbeat?: string;
	/** Bearer token — never surface this to tool callers. */
	evalToken: string;
	capabilities?: string[];
	info?: string;
}

/** Heartbeats older than this mark the descriptor as stale. */
export const PIPELINE_HEARTBEAT_STALE_MS = 120_000;

/** Where com.unity.pipeline writes its descriptor for a project. */
export function pipelineDescriptorPath(projectPath: string): string {
	return path.join(projectPath, "Library", "Pipeline", ".unity-pipeline-port");
}

function optionalString(value: unknown): string | undefined {
	return typeof value === "string" && value.length > 0 ? value : undefined;
}

/**
 * Parse the descriptor JSON. Returns null when the payload is not an object
 * or lacks any of the fields we cannot work without (pid, port, projectPath,
 * evalToken).
 */
export function parsePipelineDescriptor(raw: string): PipelineDescriptor | null {
	let parsed: unknown;
	try {
		parsed = JSON.parse(raw);
	} catch {
		return null;
	}
	if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) return null;
	const record = parsed as Record<string, unknown>;

	const pid = typeof record.pid === "number" ? record.pid : Number(record.pid);
	const port = typeof record.port === "number" ? record.port : Number(record.port);
	const projectPath = optionalString(record.projectPath);
	const evalToken = optionalString(record.evalToken);
	if (!Number.isInteger(pid) || pid <= 0) return null;
	if (!Number.isInteger(port) || port <= 0 || port > 65535) return null;
	if (!projectPath || !evalToken) return null;

	const descriptor: PipelineDescriptor = { pid, port, projectPath, evalToken };
	const projectName = optionalString(record.projectName);
	if (projectName) descriptor.projectName = projectName;
	const unityVersion = optionalString(record.unityVersion);
	if (unityVersion) descriptor.unityVersion = unityVersion;
	const mode = optionalString(record.mode);
	if (mode) descriptor.mode = mode;
	const startedAt = optionalString(record.startedAt);
	if (startedAt) descriptor.startedAt = startedAt;
	const lastHeartbeat = optionalString(record.lastHeartbeat);
	if (lastHeartbeat) descriptor.lastHeartbeat = lastHeartbeat;
	if (Array.isArray(record.capabilities)) {
		descriptor.capabilities = record.capabilities.filter((c): c is string => typeof c === "string");
	}
	const info = optionalString(record.info);
	if (info) descriptor.info = info;
	return descriptor;
}

export interface DescriptorDeps {
	/** Read the descriptor file; must throw when it does not exist. */
	readFile?: (p: string) => string;
	pidAlive?: (pid: number) => boolean;
	now?: () => number;
}

export type DescriptorState =
	| { kind: "ok"; descriptor: PipelineDescriptor }
	| { kind: "absent" }
	| { kind: "malformed" }
	| { kind: "stale"; reason: "pid_dead" | "heartbeat_old"; descriptor: PipelineDescriptor }
	| { kind: "unreadable"; error: string };

function defaultReadFile(p: string): string {
	return fs.readFileSync(p, "utf8");
}

function defaultPidAlive(pid: number): boolean {
	try {
		process.kill(pid, 0);
		return true;
	} catch (error) {
		// EPERM means the process exists but belongs to someone else.
		return (error as NodeJS.ErrnoException).code === "EPERM";
	}
}

function isMissingFileError(error: unknown): boolean {
	const code = (error as NodeJS.ErrnoException | null)?.code;
	return code === "ENOENT" || code === "ENOTDIR";
}

/**
 * Read and validate a project's pipeline descriptor. A dead pid or a heartbeat
 * older than PIPELINE_HEARTBEAT_STALE_MS means the server that wrote it is
 * gone (or hung); a descriptor without a heartbeat is judged by pid alone.
 */
export function readPipelineDescriptor(projectPath: string, deps: DescriptorDeps = {}): DescriptorState {
	const readFile = deps.readFile ?? defaultReadFile;
	const pidAlive = deps.pidAlive ?? defaultPidAlive;
	const now = deps.now ?? Date.now;

	let raw: string;
	try {
		raw = readFile(pipelineDescriptorPath(projectPath));
	} catch (error) {
		if (isMissingFileError(error)) return { kind: "absent" };
		return { kind: "unreadable", error: error instanceof Error ? error.message : String(error) };
	}

	const descriptor = parsePipelineDescriptor(raw);
	if (!descriptor) return { kind: "malformed" };

	if (!pidAlive(descriptor.pid)) return { kind: "stale", reason: "pid_dead", descriptor };

	if (descriptor.lastHeartbeat) {
		const heartbeat = Date.parse(descriptor.lastHeartbeat);
		if (Number.isFinite(heartbeat) && now() - heartbeat > PIPELINE_HEARTBEAT_STALE_MS) {
			return { kind: "stale", reason: "heartbeat_old", descriptor };
		}
	}

	return { kind: "ok", descriptor };
}

export type PipelineErrorCode =
	| "PIPELINE_AUTH"
	| "PIPELINE_BUSY"
	| "PIPELINE_ARGS"
	| "PIPELINE_COMMAND_FAILED"
	| "PIPELINE_TOO_MANY_JOBS"
	| "PIPELINE_UNREACHABLE"
	| "PIPELINE_BAD_RESPONSE";

export class PipelineError extends Error {
	code: PipelineErrorCode;
	retryable: boolean;
	/** "settling" | "blocked_by_dialog" when the server answered 503. */
	busyReason?: string;
	/** The server's error body (argProblems, commandSchema, dialogs, …). */
	details?: unknown;

	constructor(
		code: PipelineErrorCode,
		message: string,
		options: { retryable?: boolean; busyReason?: string; details?: unknown } = {},
	) {
		super(message);
		this.name = "PipelineError";
		this.code = code;
		this.retryable = options.retryable ?? false;
		if (options.busyReason !== undefined) this.busyReason = options.busyReason;
		if (options.details !== undefined) this.details = options.details;
	}
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function bodyErrorMessage(body: unknown, fallback: string): string {
	if (isRecord(body)) {
		if (typeof body.error === "string" && body.error.length > 0) return body.error;
		if (typeof body.message === "string" && body.message.length > 0) return body.message;
	}
	if (typeof body === "string" && body.trim().length > 0) return body.trim();
	return fallback;
}

/**
 * Map an HTTP status + parsed body onto the client's error taxonomy. Pure so
 * the whole table is unit-testable.
 */
export function classifyPipelineResponse(
	status: number,
	body: unknown,
): { ok: true; body: unknown } | { ok: false; error: PipelineError } {
	if (status >= 200 && status < 300) {
		// Some endpoints signal failure with success:false inside a 200.
		if (isRecord(body) && body.success === false) {
			return { ok: false, error: commandFailure(body) };
		}
		return { ok: true, body };
	}

	switch (status) {
		case 400:
			return { ok: false, error: commandFailure(body) };
		case 401:
		case 403:
			return {
				ok: false,
				error: new PipelineError(
					"PIPELINE_AUTH",
					bodyErrorMessage(body, "Pipeline server rejected the eval token (it rotates when the editor restarts)."),
					{ retryable: false, details: body },
				),
			};
		case 429:
			return {
				ok: false,
				error: new PipelineError(
					"PIPELINE_TOO_MANY_JOBS",
					bodyErrorMessage(body, "Pipeline server has too many queued jobs (limit 100)."),
					{ retryable: true, details: body },
				),
			};
		case 503: {
			const busyReason = isRecord(body) && typeof body.busyReason === "string" ? body.busyReason : undefined;
			const busyDetail = busyReason === "blocked_by_dialog"
				? "the editor is blocked by a modal dialog"
				: busyReason === "settling"
					? "the editor is settling (compiling / reloading)"
					: "the editor is busy";
			return {
				ok: false,
				error: new PipelineError(
					"PIPELINE_BUSY",
					`Pipeline server is busy: ${busyDetail}.`,
					{ retryable: true, busyReason, details: body },
				),
			};
		}
		default:
			return {
				ok: false,
				error: new PipelineError(
					"PIPELINE_BAD_RESPONSE",
					`Pipeline server answered HTTP ${status}: ${bodyErrorMessage(body, "no error message")}`,
					{ retryable: status >= 500, details: body },
				),
			};
	}
}

function commandFailure(body: unknown): PipelineError {
	const errorCode = isRecord(body) && typeof body.errorCode === "string" ? body.errorCode : undefined;
	const hasArgProblems = isRecord(body) && body.argProblems !== undefined;
	if (errorCode === "INVALID_COMMAND_ARGS" || hasArgProblems) {
		return new PipelineError(
			"PIPELINE_ARGS",
			bodyErrorMessage(body, "Invalid command arguments."),
			{ retryable: false, details: body },
		);
	}
	return new PipelineError(
		"PIPELINE_COMMAND_FAILED",
		bodyErrorMessage(body, "Pipeline command failed."),
		{ retryable: false, details: body },
	);
}

export interface PipelineExecRequest {
	command: string;
	parameters?: Record<string, unknown>;
	/** Queue as a job and return {jobId, state:"queued"} immediately. */
	job?: boolean;
	verbose?: boolean;
	timeoutMs?: number;
}

export interface PipelineListCommandsQuery {
	detail?: "compact" | "full";
	query?: string;
	tag?: string;
	group_by?: "flat" | "package" | "tag";
	sort?: string;
	order?: string;
	offset?: number;
	limit?: number;
}

export interface PipelineClientOptions {
	fetchImpl?: typeof fetch;
	/** Applies to reads; exec defaults to 120 s unless the request says otherwise. */
	defaultTimeoutMs?: number;
}

export const PIPELINE_DEFAULT_READ_TIMEOUT_MS = 10_000;
export const PIPELINE_DEFAULT_EXEC_TIMEOUT_MS = 120_000;

/**
 * Thin typed wrapper over the pipeline server's HTTP API. Always dials
 * 127.0.0.1 — the Mono HttpListener behind it answers ::1 with 400, so
 * "localhost" is never used.
 */
export class PipelineClient {
	readonly port: number;
	readonly unityVersion: string | undefined;
	readonly projectPath: string;
	readonly capabilities: string[] | undefined;
	private readonly token: string;
	private readonly fetchImpl: typeof fetch;
	private readonly readTimeoutMs: number;

	constructor(descriptor: PipelineDescriptor, opts: PipelineClientOptions = {}) {
		this.port = descriptor.port;
		this.unityVersion = descriptor.unityVersion;
		this.projectPath = descriptor.projectPath;
		this.capabilities = descriptor.capabilities;
		this.token = descriptor.evalToken;
		this.fetchImpl = opts.fetchImpl ?? globalThis.fetch;
		this.readTimeoutMs = opts.defaultTimeoutMs ?? PIPELINE_DEFAULT_READ_TIMEOUT_MS;
	}

	get baseUrl(): string {
		return `http://127.0.0.1:${this.port}`;
	}

	status(): Promise<unknown> {
		return this.request("GET", "/api/status");
	}

	listCommands(q: PipelineListCommandsQuery = {}): Promise<unknown> {
		const params = new URLSearchParams();
		const set = (key: string, value: unknown) => {
			if (value === undefined || value === null || value === "") return;
			params.set(key, String(value));
		};
		set("detail", q.detail);
		set("query", q.query);
		set("tag", q.tag);
		set("group_by", q.group_by);
		set("sort", q.sort);
		set("order", q.order);
		set("offset", q.offset);
		set("limit", q.limit);
		const qs = params.toString();
		return this.request("GET", qs ? `/api/commands?${qs}` : "/api/commands");
	}

	exec(req: PipelineExecRequest): Promise<unknown> {
		const body: Record<string, unknown> = { command: req.command };
		if (req.parameters !== undefined) body.parameters = req.parameters;
		if (req.job === true) body.job = true;
		if (req.verbose === true) body.verbose = true;
		return this.request("POST", "/api/exec", body, req.timeoutMs ?? PIPELINE_DEFAULT_EXEC_TIMEOUT_MS);
	}

	job(id: string): Promise<unknown> {
		return this.request("GET", `/api/job?id=${encodeURIComponent(id)}`);
	}

	cancelJob(id: string): Promise<unknown> {
		return this.request("POST", "/api/job/cancel", { id });
	}

	progress(): Promise<unknown> {
		return this.request("GET", "/api/progress");
	}

	dialog(): Promise<unknown> {
		return this.request("GET", "/api/dialog");
	}

	private async request(
		method: "GET" | "POST",
		pathname: string,
		body?: Record<string, unknown>,
		timeoutMs: number = this.readTimeoutMs,
	): Promise<unknown> {
		const controller = new AbortController();
		const timer = setTimeout(() => controller.abort(), timeoutMs);
		const headers: Record<string, string> = {
			Authorization: `Bearer ${this.token}`,
			Accept: "application/json",
		};
		const init: RequestInit = { method, headers, signal: controller.signal };
		if (body !== undefined) {
			headers["Content-Type"] = "application/json";
			init.body = JSON.stringify(body);
		}

		let response: Response;
		try {
			response = await this.fetchImpl(`${this.baseUrl}${pathname}`, init);
		} catch (error) {
			const aborted = controller.signal.aborted || (error as Error | null)?.name === "AbortError";
			throw new PipelineError(
				"PIPELINE_UNREACHABLE",
				aborted
					? `Pipeline server on port ${this.port} did not answer within ${timeoutMs} ms.`
					: `Pipeline server on port ${this.port} is unreachable: ${error instanceof Error ? error.message : String(error)}`,
				{ retryable: true },
			);
		} finally {
			clearTimeout(timer);
		}

		let parsed: unknown;
		let text: string;
		try {
			text = await response.text();
		} catch (error) {
			throw new PipelineError(
				"PIPELINE_UNREACHABLE",
				`Pipeline server on port ${this.port} dropped the response: ${error instanceof Error ? error.message : String(error)}`,
				{ retryable: true },
			);
		}
		if (text.trim().length === 0) {
			parsed = undefined;
		} else {
			try {
				parsed = JSON.parse(text);
			} catch {
				if (response.ok) {
					throw new PipelineError(
						"PIPELINE_BAD_RESPONSE",
						`Pipeline server returned non-JSON for ${method} ${pathname}.`,
						{ retryable: false, details: text.slice(0, 500) },
					);
				}
				parsed = text;
			}
		}

		const outcome = classifyPipelineResponse(response.status, parsed);
		if (!outcome.ok) throw outcome.error;
		return outcome.body;
	}
}
