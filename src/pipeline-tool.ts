// pipeline-tool.ts — the unity_pipeline local tool plus the helpers server.ts
// uses to surface com.unity.pipeline commands next to the native ones
// (catalog for list_tools, `pipeline:<command>` dispatch for unity_call, and
// the doctor check).
//
// Everything reaches the editor through PipelineClient; the descriptor is
// re-read on every call because the token rotates whenever the editor
// restarts and the port can move with it.

import * as fs from "node:fs";
import * as path from "node:path";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import {
	PipelineClient,
	PipelineError,
	PIPELINE_HEARTBEAT_STALE_MS,
	readPipelineDescriptor,
	type DescriptorState,
	type PipelineDescriptor,
	type PipelineListCommandsQuery,
} from "./pipeline-client.js";
import { readProjectVersion } from "./unity-docs.js";

type JsonObject = Record<string, unknown>;

export interface PipelineToolDeps {
	/** The project the bridge is scoped to (or the one it detected). */
	resolveProjectPath: () => string | undefined;
	readDescriptor?: typeof readPipelineDescriptor;
	createClient?: (d: PipelineDescriptor) => PipelineClient;
	now?: () => number;
}

/** Descriptor fields safe to show a caller — everything except the token. */
export interface PipelineDescriptorSummary {
	pid: number;
	port: number;
	projectPath: string;
	projectName?: string;
	unityVersion?: string;
	mode?: string;
	startedAt?: string;
	lastHeartbeat?: string;
	capabilities?: string[];
	info?: string;
}

export interface PipelineUnavailable {
	available: false;
	reason: string;
	fix: string;
}

export interface PipelineCallFailure {
	error: string;
	code: PipelineError["code"];
	retryable: boolean;
	busyReason?: string;
	details?: unknown;
}

export interface PipelineCatalogEntry {
	name: string;
	description?: string;
	tags?: string[];
	package?: string;
}

const CATALOG_DEFAULT_TTL_MS = 60_000;
const CATALOG_PAGE_SIZE = 500;

export const PIPELINE_INSTALL_HINT =
	'unity_cli {args:["pipeline","install","--project-path","<projectPath>"]}';

function isRecord(value: unknown): value is JsonObject {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

export function summarizeDescriptor(d: PipelineDescriptor): PipelineDescriptorSummary {
	const summary: PipelineDescriptorSummary = { pid: d.pid, port: d.port, projectPath: d.projectPath };
	if (d.projectName !== undefined) summary.projectName = d.projectName;
	if (d.unityVersion !== undefined) summary.unityVersion = d.unityVersion;
	if (d.mode !== undefined) summary.mode = d.mode;
	if (d.startedAt !== undefined) summary.startedAt = d.startedAt;
	if (d.lastHeartbeat !== undefined) summary.lastHeartbeat = d.lastHeartbeat;
	if (d.capabilities !== undefined) summary.capabilities = [...d.capabilities];
	if (d.info !== undefined) summary.info = d.info;
	return summary;
}

function installFix(projectPath: string | undefined): string {
	return `Add the package with ${PIPELINE_INSTALL_HINT.replace("<projectPath>", projectPath ?? "<projectPath>")} ` +
		"(Unity 6.0+ only), then open the project in the editor. Native unity-mcp tools do not need it.";
}

/** Turn a non-ok descriptor state into the {available:false} tool answer. */
export function describeUnavailable(state: Exclude<DescriptorState, { kind: "ok" }>, projectPath: string | undefined): PipelineUnavailable {
	switch (state.kind) {
		case "absent":
			return {
				available: false,
				reason: `No com.unity.pipeline server descriptor for ${projectPath ?? "the project"} ` +
					"(Library/Pipeline/.unity-pipeline-port is missing): the package is not installed or the editor is not running.",
				fix: `Open the project in Unity 6.0+ with com.unity.pipeline installed. Not installed? ${installFix(projectPath)}`,
			};
		case "stale":
			return {
				available: false,
				reason: state.reason === "pid_dead"
					? `The pipeline descriptor on port ${state.descriptor.port} belongs to editor pid ${state.descriptor.pid}, which is no longer running.`
					: `The pipeline descriptor on port ${state.descriptor.port} has not been heartbeated for over ${PIPELINE_HEARTBEAT_STALE_MS / 1000} s (editor hung, or exited without cleaning up).`,
				fix: "Open (or restart) the project in the Unity editor; the package rewrites the descriptor on start. If the editor is open, check whether it is frozen or in Safe Mode.",
			};
		case "malformed":
			return {
				available: false,
				reason: "The pipeline descriptor (Library/Pipeline/.unity-pipeline-port) could not be parsed — it may be half-written or from an incompatible package version.",
				fix: "Retry in a moment; if it persists, restart the editor or update com.unity.pipeline.",
			};
		case "unreadable":
			return {
				available: false,
				reason: `The pipeline descriptor could not be read: ${state.error}`,
				fix: "Check file permissions on Library/Pipeline/.unity-pipeline-port and retry.",
			};
	}
}

const NO_PROJECT: PipelineUnavailable = {
	available: false,
	reason: "No Unity project is resolved, so there is no pipeline descriptor to look for.",
	fix: "Set UNITY_PROJECT_PATH (or connect the bridge to an editor) so the server knows which project's Library/Pipeline to read.",
};

/** Make a caller-facing failure object from a PipelineError (never throws). */
export function describePipelineError(error: PipelineError): PipelineCallFailure {
	const failure: PipelineCallFailure = { error: error.message, code: error.code, retryable: error.retryable };
	if (error.busyReason !== undefined) failure.busyReason = error.busyReason;
	if (error.details !== undefined) failure.details = error.details;
	return failure;
}

interface ResolvedClient {
	descriptor: PipelineDescriptor;
	client: PipelineClient;
}

type DescriptorResolution = { ok: true; descriptor: PipelineDescriptor } | { ok: false; unavailable: PipelineUnavailable };
type Resolution = { ok: true; resolved: ResolvedClient } | { ok: false; unavailable: PipelineUnavailable };

function resolveDescriptor(deps: PipelineToolDeps): DescriptorResolution {
	const projectPath = deps.resolveProjectPath();
	if (!projectPath) return { ok: false, unavailable: NO_PROJECT };
	const readDescriptor = deps.readDescriptor ?? readPipelineDescriptor;
	const state = readDescriptor(projectPath, { now: deps.now });
	if (state.kind !== "ok") return { ok: false, unavailable: describeUnavailable(state, projectPath) };
	return { ok: true, descriptor: state.descriptor };
}

function makeClient(deps: PipelineToolDeps, descriptor: PipelineDescriptor): ResolvedClient {
	const createClient = deps.createClient ?? ((d: PipelineDescriptor) => new PipelineClient(d));
	return { descriptor, client: createClient(descriptor) };
}

function resolve(deps: PipelineToolDeps): Resolution {
	const read = resolveDescriptor(deps);
	if (!read.ok) return read;
	return { ok: true, resolved: makeClient(deps, read.descriptor) };
}

/**
 * Run `fn` against the current client. On PIPELINE_AUTH the descriptor is
 * re-read once — the token rotates with every editor restart, and a stale
 * read from a moment ago is the usual cause — and the call retried when the
 * re-read yields a different token.
 */
async function withClient<T>(
	deps: PipelineToolDeps,
	fn: (resolved: ResolvedClient) => Promise<T>,
): Promise<{ ok: true; value: T; resolved: ResolvedClient } | { ok: false; unavailable: PipelineUnavailable } | { ok: false; error: PipelineError; resolved: ResolvedClient }> {
	const first = resolve(deps);
	if (!first.ok) return { ok: false, unavailable: first.unavailable };
	try {
		return { ok: true, value: await fn(first.resolved), resolved: first.resolved };
	} catch (error) {
		if (!(error instanceof PipelineError)) throw error;
		if (error.code !== "PIPELINE_AUTH") return { ok: false, error, resolved: first.resolved };

		const reread = resolveDescriptor(deps);
		if (!reread.ok) return { ok: false, unavailable: reread.unavailable };
		if (reread.descriptor.evalToken === first.resolved.descriptor.evalToken
			&& reread.descriptor.port === first.resolved.descriptor.port) {
			return { ok: false, error, resolved: first.resolved };
		}
		const second = makeClient(deps, reread.descriptor);
		try {
			return { ok: true, value: await fn(second), resolved: second };
		} catch (retryError) {
			if (!(retryError instanceof PipelineError)) throw retryError;
			return { ok: false, error: retryError, resolved: second };
		}
	}
}

/** Which editor answered: its pipeline port, Unity version and project (where a pipeline:* command ran). */
function pipelineMeta(resolved: ResolvedClient): { port: number; unityVersion?: string; project: string } {
	const meta: { port: number; unityVersion?: string; project: string } = { port: resolved.client.port, project: resolved.descriptor.projectPath };
	if (resolved.client.unityVersion !== undefined) meta.unityVersion = resolved.client.unityVersion;
	return meta;
}

function attachMeta(value: unknown, resolved: ResolvedClient): unknown {
	const meta = pipelineMeta(resolved);
	if (isRecord(value)) return { ...value, pipeline: meta };
	return { result: value, pipeline: meta };
}

/**
 * Invoke one pipeline command. Returns the server's envelope plus
 * {pipeline:{port, unityVersion, project}}; a PipelineError becomes a plain failure
 * object and a missing descriptor becomes {available:false}. Never throws
 * for anything the pipeline server did.
 */
export async function callPipelineCommand(
	deps: PipelineToolDeps,
	command: string,
	params: JsonObject,
	opts: { detach?: boolean; timeoutMs?: number } = {},
): Promise<unknown> {
	const outcome = await withClient(deps, ({ client }) => client.exec({
		command,
		parameters: params,
		job: opts.detach === true,
		timeoutMs: opts.timeoutMs,
	}));
	if (!outcome.ok) {
		return "unavailable" in outcome ? outcome.unavailable : { ...describePipelineError(outcome.error), pipeline: pipelineMeta(outcome.resolved) };
	}
	return attachMeta(outcome.value, outcome.resolved);
}

interface CatalogCacheEntry {
	at: number;
	catalog: PipelineCatalog;
}

interface PipelineCatalog {
	available: boolean;
	entries: PipelineCatalogEntry[];
	reason?: string;
}

const catalogCache = new Map<string, CatalogCacheEntry>();

/** Drop the cached catalogs (used by tests and after an editor restart). */
export function resetPipelineCatalogCache(): void {
	catalogCache.clear();
}

function toCatalogEntry(value: unknown): PipelineCatalogEntry | null {
	if (!isRecord(value) || typeof value.name !== "string" || value.name.length === 0) return null;
	const entry: PipelineCatalogEntry = { name: value.name };
	if (typeof value.description === "string") entry.description = value.description;
	if (Array.isArray(value.tags)) entry.tags = value.tags.filter((t): t is string => typeof t === "string");
	if (typeof value.package === "string") entry.package = value.package;
	return entry;
}

/**
 * The compact command index for list_tools. Only a complete catalog can
 * establish that an exact command is missing. A failed lookup leaves the
 * native and local catalogs usable.
 */
export async function listPipelineCatalog(
	deps: PipelineToolDeps,
	opts: { ttlMs?: number } = {},
): Promise<PipelineCatalog> {
	const ttlMs = opts.ttlMs ?? CATALOG_DEFAULT_TTL_MS;
	const now = deps.now ?? Date.now;
	let read: DescriptorResolution;
	try {
		read = resolveDescriptor(deps);
	} catch {
		return { available: false, entries: [], reason: "Could not read the pipeline descriptor." };
	}
	if (!read.ok) return { available: false, entries: [], reason: read.unavailable.reason };

	const key = JSON.stringify([read.descriptor.projectPath, read.descriptor.pid, read.descriptor.port, read.descriptor.startedAt]);
	const cached = catalogCache.get(key);
	if (cached && now() - cached.at <= ttlMs) return cached.catalog;

	try {
		const { client } = makeClient(deps, read.descriptor);
		const entries: PipelineCatalogEntry[] = [];
		let offset = 0;
		for (let page = 0; page < 20; page++) {
			const body = await client.listCommands({
				detail: "compact",
				group_by: "flat",
				offset,
				limit: CATALOG_PAGE_SIZE,
			});
			if (!isRecord(body) || !Array.isArray(body.commands)) return { available: false, entries, reason: "Invalid pipeline command index." };
			const pageEntries = body.commands.map(toCatalogEntry).filter((e): e is PipelineCatalogEntry => e !== null);
			entries.push(...pageEntries);
			if (pageEntries.length !== body.commands.length) {
				return { available: false, entries, reason: "The pipeline command index included a row without a valid command name." };
			}
			offset += body.commands.length;
			if (typeof body.total === "number" ? offset >= body.total : body.commands.length < CATALOG_PAGE_SIZE) {
				const catalog = { available: true, entries };
				catalogCache.set(key, { at: now(), catalog });
				return catalog;
			}
			if (!body.commands.length) break;
		}
		return { available: false, entries, reason: "The pipeline command index was incomplete." };
	} catch {
		return { available: false, entries: [], reason: "Could not retrieve the pipeline command index." };
	}
}

export interface PipelineDoctorDeps extends PipelineToolDeps {
	readManifest?: (projectPath: string) => JsonObject | null;
	readEditorVersion?: (projectPath: string) => string | null;
}

export interface PipelineDoctorResult {
	name: "pipeline-package";
	status: "ok" | "warn" | "info" | "fail";
	detail: string;
	fix?: string;
}

function defaultReadManifest(projectPath: string): JsonObject | null {
	try {
		const raw = fs.readFileSync(path.join(projectPath, "Packages", "manifest.json"), "utf8");
		const parsed = JSON.parse(raw) as unknown;
		return isRecord(parsed) ? parsed : null;
	} catch {
		return null;
	}
}

/** True when a Unity editor version string (e.g. "6000.0.23f1") is 6.0 or newer. */
export function supportsPipelinePackage(editorVersion: string | null | undefined): boolean {
	if (!editorVersion) return false;
	const major = Number.parseInt(editorVersion, 10);
	return Number.isFinite(major) && major >= 6000;
}

function manifestHasPipeline(manifest: JsonObject | null): boolean {
	if (!manifest) return false;
	const deps = manifest.dependencies;
	return isRecord(deps) && typeof deps["com.unity.pipeline"] === "string";
}

/**
 * The unity_doctor entry for the pipeline package. Status semantics:
 *   ok   — fresh descriptor and /api/status says ready
 *   warn — server present but settling/blocked, stale, or not answering
 *   info — package absent (with an install hint on Unity 6.0+)
 */
export async function pipelineDoctorCheck(deps: PipelineDoctorDeps): Promise<PipelineDoctorResult> {
	const name = "pipeline-package" as const;
	const projectPath = deps.resolveProjectPath();
	if (!projectPath) {
		return {
			name,
			status: "info",
			detail: "No Unity project resolved; skipped the com.unity.pipeline check.",
			fix: "Set UNITY_PROJECT_PATH or connect the bridge to an editor.",
		};
	}

	const readDescriptor = deps.readDescriptor ?? readPipelineDescriptor;
	let state: DescriptorState;
	try {
		state = readDescriptor(projectPath, { now: deps.now });
	} catch (error) {
		state = { kind: "unreadable", error: error instanceof Error ? error.message : String(error) };
	}

	if (state.kind === "ok") {
		const createClient = deps.createClient ?? ((d: PipelineDescriptor) => new PipelineClient(d));
		const descriptor = state.descriptor;
		const where = `port ${descriptor.port}` + (descriptor.unityVersion ? `, Unity ${descriptor.unityVersion}` : "");
		try {
			const status = await createClient(descriptor).status();
			const serverStatus = isRecord(status) && typeof status.status === "string" ? status.status : "unknown";
			if (serverStatus === "ready") {
				return { name, status: "ok", detail: `com.unity.pipeline server ready on ${where}.` };
			}
			if (serverStatus === "blocked_by_dialog") {
				const dialog = isRecord(status) && status.dialog !== undefined ? ` (${JSON.stringify(status.dialog)})` : "";
				return {
					name,
					status: "warn",
					detail: `com.unity.pipeline server on ${where} is blocked by a modal dialog${dialog}.`,
					fix: "Dismiss the dialog in the editor (or answer it via the bridge's dialog tool) and retry.",
				};
			}
			if (serverStatus === "settling") {
				return {
					name,
					status: "warn",
					detail: `com.unity.pipeline server on ${where} is settling (compiling or reloading domain).`,
					fix: "Wait for the editor to finish compiling; commands answer 503 busy until then.",
				};
			}
			return {
				name,
				status: "warn",
				detail: `com.unity.pipeline server on ${where} reports status "${serverStatus}".`,
			};
		} catch (error) {
			const message = error instanceof Error ? error.message : String(error);
			const code = error instanceof PipelineError ? error.code : undefined;
			return {
				name,
				status: "warn",
				detail: `com.unity.pipeline descriptor is fresh (${where}) but /api/status failed: ${message}`,
				fix: code === "PIPELINE_AUTH"
					? "The eval token no longer matches; restart the editor so the package rewrites Library/Pipeline/.unity-pipeline-port."
					: "Check that the editor is responsive (not frozen or in Safe Mode) and that nothing else is bound to the port; restart the editor if needed.",
			};
		}
	}

	if (state.kind === "stale") {
		const unavailable = describeUnavailable(state, projectPath);
		return { name, status: "warn", detail: unavailable.reason, fix: unavailable.fix };
	}
	if (state.kind === "malformed" || state.kind === "unreadable") {
		const unavailable = describeUnavailable(state, projectPath);
		return { name, status: "warn", detail: unavailable.reason, fix: unavailable.fix };
	}

	// absent
	const readManifest = deps.readManifest ?? defaultReadManifest;
	const readEditorVersion = deps.readEditorVersion ?? readProjectVersion;
	const installed = manifestHasPipeline(readManifest(projectPath));
	if (installed) {
		return {
			name,
			status: "info",
			detail: "com.unity.pipeline is in Packages/manifest.json but its server is not running (no Library/Pipeline/.unity-pipeline-port).",
			fix: "Open the project in the editor. If it is already open, the editor may be in Safe Mode (compile errors) or still importing — fix the errors and let it finish.",
		};
	}

	const editorVersion = readEditorVersion(projectPath);
	if (supportsPipelinePackage(editorVersion)) {
		return {
			name,
			status: "info",
			detail: `com.unity.pipeline is not installed (optional; adds occlusion baking, NavMesh bakes beyond unity_navigation, package search/add, runtime code reload and audit commands). Project uses Unity ${editorVersion}.`,
			fix: `Install it with ${PIPELINE_INSTALL_HINT.replace("<projectPath>", projectPath)}, then open the project.`,
		};
	}
	return {
		name,
		status: "info",
		detail: `com.unity.pipeline is not installed and requires Unity 6.0+ (project uses ${editorVersion ?? "an unknown version"}). Native unity-mcp tools work without it.`,
	};
}

type PipelineAction = "status" | "list" | "call" | "job" | "cancel_job" | "progress";
const PIPELINE_ACTIONS: readonly PipelineAction[] = ["status", "list", "call", "job", "cancel_job", "progress"];

function optionalString(args: JsonObject, key: string): string | undefined {
	const value = args[key];
	if (value === undefined || value === null) return undefined;
	if (typeof value !== "string") throw new Error(`Argument "${key}" must be a string.`);
	return value.length > 0 ? value : undefined;
}

function requiredString(args: JsonObject, key: string, action: string): string {
	const value = optionalString(args, key);
	if (!value) throw new Error(`Argument "${key}" is required for action "${action}".`);
	return value;
}

function optionalNumber(args: JsonObject, key: string): number | undefined {
	const value = args[key];
	if (value === undefined || value === null) return undefined;
	if (typeof value !== "number" || !Number.isFinite(value)) throw new Error(`Argument "${key}" must be a number.`);
	return value;
}

function optionalBoolean(args: JsonObject, key: string): boolean | undefined {
	const value = args[key];
	if (value === undefined || value === null) return undefined;
	if (typeof value !== "boolean") throw new Error(`Argument "${key}" must be a boolean.`);
	return value;
}

function optionalObject(args: JsonObject, key: string): JsonObject | undefined {
	const value = args[key];
	if (value === undefined || value === null) return undefined;
	if (!isRecord(value)) throw new Error(`Argument "${key}" must be an object.`);
	return value;
}

const PIPELINE_TOOL: Tool = {
	name: "unity_pipeline",
	description:
		"Drive Unity's official com.unity.pipeline command server (Unity 6.0+; an OPTIONAL package in the user's project) for command families unity-mcp does not implement natively, such as occlusion baking, NavMesh bakes beyond unity_navigation, package_search / package_add, reload_file and project audits. Actions: status, list (query/tag/detail/offset/limit), call (command + params; detach=true returns a jobId), job / cancel_job, progress. The same commands are reachable through unity_call {tool:\"pipeline:<command>\"}. A missing package or editor answers {available:false, reason, fix}, not an error. Prefer the native unity_* tools where one exists.",
	inputSchema: {
		type: "object",
		properties: {
			action: {
				type: "string",
				enum: [...PIPELINE_ACTIONS],
				description: "What to do (default status).",
			},
			command: { type: "string", description: "Pipeline command name for action=call (see action=list)." },
			params: { type: "object", description: "Parameters object for action=call." },
			detach: {
				type: "boolean",
				description: "For action=call: queue the command as a job and return {jobId} immediately instead of waiting for the result. Poll with action=job.",
			},
			jobId: { type: "string", description: "Job id for action=job / cancel_job." },
			query: { type: "string", description: "For action=list: free-text filter on command names/descriptions." },
			tag: { type: "string", description: "For action=list: only commands carrying this tag." },
			detail: {
				type: "string",
				enum: ["compact", "full"],
				description: "For action=list: compact (default) returns name/description/tags/package; full adds parameter schemas.",
			},
			offset: { type: "number", description: "For action=list: pagination offset." },
			limit: { type: "number", description: "For action=list: page size." },
			timeoutMs: { type: "number", description: "For action=call: how long to wait for the command (default 120000)." },
		},
	},
};

/** unity_pipeline's reference text, appended to its full description by unity_list_tools. */
export const PIPELINE_TOOL_DETAILS =
	"Native instead of pipeline: lighting bakes (unity_manage_rendering bake_lighting), project settings (unity_manage_project_settings), animation and Timeline authoring (unity_manage_animation / unity_manage_timeline), editor-window/UI capture (unity_capture_editor_window / unity_ui_interact), input simulation (unity_simulate_input). " +
	"action=status reports whether the server is up (descriptor + /api/status); list browses the command catalog; call runs one command and waits up to timeoutMs; job / cancel_job poll or cancel a queued job; progress reads the editor's progress bar. " +
	"Pipeline commands show up in list_tools when the package is present. Busy editors (compiling, modal dialog) answer {code:\"PIPELINE_BUSY\", retryable:true}; wait and retry.";

/** Build the unity_pipeline LocalToolDefinition. */
export function createPipelineToolDefinition(deps: PipelineToolDeps): {
	tool: Tool;
	details: string;
	handler: (args: JsonObject) => Promise<unknown>;
} {
	const handler = async (args: JsonObject): Promise<unknown> => {
		const action = (optionalString(args, "action") ?? "status") as PipelineAction;
		if (!PIPELINE_ACTIONS.includes(action)) {
			throw new Error(`Unknown action "${action}". Expected one of: ${PIPELINE_ACTIONS.join(", ")}.`);
		}

		switch (action) {
			case "status": {
				const outcome = await withClient(deps, ({ client }) => client.status());
				if (!outcome.ok) {
					if ("unavailable" in outcome) return outcome.unavailable;
					return {
						available: false,
						descriptor: summarizeDescriptor(outcome.resolved.descriptor),
						...describePipelineError(outcome.error),
					};
				}
				return {
					available: true,
					descriptor: summarizeDescriptor(outcome.resolved.descriptor),
					status: outcome.value,
				};
			}
			case "list": {
				const detail = optionalString(args, "detail");
				if (detail !== undefined && detail !== "compact" && detail !== "full") {
					throw new Error('Argument "detail" must be "compact" or "full".');
				}
				const query: PipelineListCommandsQuery = {
					detail: (detail as "compact" | "full" | undefined) ?? "compact",
					query: optionalString(args, "query"),
					tag: optionalString(args, "tag"),
					offset: optionalNumber(args, "offset"),
					limit: optionalNumber(args, "limit"),
				};
				return finish(await withClient(deps, ({ client }) => client.listCommands(query)));
			}
			case "call": {
				const command = requiredString(args, "command", action);
				const params = optionalObject(args, "params") ?? {};
				return callPipelineCommand(deps, command, params, {
					detach: optionalBoolean(args, "detach"),
					timeoutMs: optionalNumber(args, "timeoutMs"),
				});
			}
			case "job": {
				const jobId = requiredString(args, "jobId", action);
				return finish(await withClient(deps, ({ client }) => client.job(jobId)));
			}
			case "cancel_job": {
				const jobId = requiredString(args, "jobId", action);
				return finish(await withClient(deps, ({ client }) => client.cancelJob(jobId)));
			}
			case "progress":
				return finish(await withClient(deps, ({ client }) => client.progress()));
		}
	};

	return { tool: PIPELINE_TOOL, details: PIPELINE_TOOL_DETAILS, handler };
}

function finish(outcome: Awaited<ReturnType<typeof withClient<unknown>>>): unknown {
	if (!outcome.ok) {
		return "unavailable" in outcome
			? outcome.unavailable
			: { ...describePipelineError(outcome.error), pipeline: pipelineMeta(outcome.resolved) };
	}
	return attachMeta(outcome.value, outcome.resolved);
}
