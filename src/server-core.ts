/**
 * Unity MCP Server core — everything except the transport.
 *
 * A thin MCP server that dynamically discovers tools from the Unity Editor
 * via C# reflection, while also exposing a small set of local bootstrap tools
 * for package installation and status checks before Unity is connected.
 *
 * Architecture:
 *   MCP host ──stdio──────────────┐
 *   MCP host ──HTTP /mcp (session)─┼─> UnityMcpCore ──TCP:52719──> Unity Editor
 *   MCP host ──HTTP /mcp (session)─┘    (ONE bridge)
 *
 * On tools/list: fetches metadata from Unity (_get_tools_metadata), caches it,
 * prefixes tool names with "unity_", and returns the MCP-compatible schema.
 * On tools/call: strips "unity_" prefix and forwards to Unity.
 *
 * One core owns the Unity bridge and everything derived from it. Each MCP
 * session (the single stdio client, or one Mcp-Session-Id of the HTTP
 * endpoint) gets its own SDK `Server` from createSession(), bound to that
 * shared state.
 *
 * GLOBAL (one per process, shared by every session):
 *   - the Unity bridge connection, its editor selection and reconnect/nudge logic;
 *   - the Unity tool metadata cache (and the disconnect grace window);
 *   - UNITY_MCP_DISABLED_TOOLS (a hard denylist is a property of the server);
 *   - the local tool registry, com.unity.pipeline access, project prompts;
 *   - the workspace roots handed to the bridge: the UNION of every live
 *     session's roots (the bridge talks to one editor; pin UNITY_PROJECT_PATH
 *     when several clients work on different projects).
 * PER SESSION:
 *   - the SDK Server / transport, client capabilities and clientInfo (host
 *     detection for unity_install_package);
 *   - roots/list results (feeding the union above);
 *   - the tool profile: UNITY_MCP_PROFILE is every session's starting point,
 *     unity_manage_tools activations change only the calling session's list;
 *   - progress notifications (routed to the request that asked for them);
 *   - cancellation: a request's notifications/cancelled cancels only that
 *     request's Unity call (bridge.send) or unity_job wait.
 * list_changed notifications fan out to every session whose view changed.
 */

import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import {
	CallToolRequestSchema,
	GetPromptRequestSchema,
	ListPromptsRequestSchema,
	ListResourcesRequestSchema,
	ListResourceTemplatesRequestSchema,
	ListToolsRequestSchema,
	ReadResourceRequestSchema,
	SubscribeRequestSchema,
	UnsubscribeRequestSchema,
	RootsListChangedNotificationSchema,
	type Resource,
	type ResourceTemplate,
	type ServerNotification,
	type Tool,
} from "@modelcontextprotocol/sdk/types.js";
import {
	createLocalToolRegistry,
	pipelineDepsFor,
	type LocalToolContext,
} from "./local-tools.js";
import { disposeProjectContexts } from "./project-context.js";
import { PROJECT_RESOURCE_PREFIX, editorTemplates, projectResourceContents, resourceOwner, ResourceSubscriptions } from "./resource-subscriptions.js";
import { ACTIVITY_HISTORY_TOOL, recordActivity } from "./activity-history.js";
import { compactRows } from "./compact-rows.js";
import { editorInventory, instancesUri } from "./editor-inventory.js";
import type { JobWaitProgress } from "./job-wait.js";
import { probeUnityPresence, type UnityPresence } from "./editor-presence.js";
import { errorEnvelope, errorToContent, isFailedLocalResult, LocalToolError, resultErrorEnvelope, resultJson } from "./error-envelope.js";
export { unityErrorAdvice } from "./error-envelope.js";
import { callPipelineCommand, listPipelineCatalog } from "./pipeline-tool.js";
import { PromptRegistry, resolvePromptProjectRoot } from "./prompts.js";
import { advertisedDescription, defaultDescriptions, exactSchemaHint, fullToolDescription, listedTools, LIST_TOOLS_SUMMARY, LOCAL_TOOL_TAGS, queryCatalog, summaryOmitsText, tagsForLocalTool, validateListToolsArgs, type CatalogEntry } from "./tool-catalog.js";
import {
	advertisedTools,
	createToolSurface,
	parseToolProfile,
	PIPELINE_TOOL_NAME,
	PIPELINE_TOOL_PREFIX,
	routeUnityCall,
	staticToolSurfaceManage,
	ToolProfile,
	withLocalToolCandidates,
	type SurfaceTool,
	type ToolSurface,
} from "./tool-surface.js";
import {
	canonicalUnityToolName,
	isUnityToolDisabled,
	UNITY_TOOL_PREFIX,
	withBatchDenylist,
} from "./disabled-tools.js";
import { setMcpClientName } from "./hosts.js";
import { toolMetadataSignature } from "./tool-signature.js";
import { boundNudgeTargets, CompileNudgePolicy, MAX_NUDGES_PER_OUTAGE } from "./compile-nudge.js";
import { localToolBridgeWaitMs } from "./cli-support.js";
import { forgetRecompileUnsupported, requestRecompileViaCli } from "./unity-cli.js";
import { wakeEditorWindows, type UnityWindowTarget } from "./unity-window.js";
import { runInSessionScope, currentSessionScope, type SessionScope } from "./session-scope.js";
import { withJobContract } from "./job-state.js";
import { EDITOR_STATES, isDetachRequest, rootUriToPath, sameProjectFolder, scanPortFiles, UnityBridge, withRoutedTo, type WorkingFrame } from "./unity-bridge.js";

// ─── Result rendering (pure) ──────────────────────────────────

/**
 * A failed result as MCP error content: the envelope (error-envelope.ts), never
 * a prefixed string, with the plugin's substring schema hint pointed at the
 * exact-name form (the plugin's INVALID_ARGS arrives as a result, not a frame).
 */
export function resultErrorContent(result: Record<string, unknown>, options: { transmitted?: boolean } = {}): { content: Array<{ type: "text"; text: string }>; isError: true } {
	return { content: [{ type: "text", text: exactSchemaHint(resultJson(resultErrorEnvelope(result, options))) }], isError: true };
}

/**
 * Converts a raw Unity (or pipeline) tool result into MCP content: images
 * become image blocks, and a result carrying a top-level string `error` is
 * flagged isError so the model treats it as a failed call — with `code`
 * (plugin 0.8+) telling it whether a retry can help. `transmitted:true` for a
 * Unity tool's own answer.
 */
export function unityResultToContent(result: unknown, options: { transmitted?: boolean } = {}): {
	content: Array<
		| { type: "text"; text: string }
		| { type: "image"; data: string; mimeType: string }
	>;
	isError?: true;
} {
	if (
		result &&
		typeof result === "object" &&
		"image" in result &&
		"format" in result &&
		"encoding" in result
	) {
		const r = result as Record<string, unknown>;
		// Everything except the base64 payload is still useful text context
		// (dimensions, layout, framing info, …).
		const { image: _image, ...rest } = r;
		return {
			content: [
				{
					type: "image" as const,
					data: r.image as string,
					mimeType: `image/${r.format}`,
				},
				{
					type: "text" as const,
					text: `Screenshot captured: ${resultJson(rest)}`,
				},
			],
		};
	}

	// com.unity.pipeline capture commands: {success, result:{base64|image, …}}.
	if (result && typeof result === "object" && "result" in result) {
		const inner = (result as Record<string, unknown>).result;
		if (inner && typeof inner === "object") {
			const r = inner as Record<string, unknown>;
			const data = typeof r.base64 === "string" ? r.base64 : typeof r.image === "string" ? r.image : null;
			if (data && data.length > 64) {
				const { base64: _b, image: _i, ...rest } = r;
				const outer = { ...(result as Record<string, unknown>), result: rest };
				return {
					content: [
						{ type: "image" as const, data, mimeType: "image/png" },
						{ type: "text" as const, text: `Capture: ${resultJson(outer)}` },
					],
				};
			}
		}
	}

	if (result && typeof result === "object" && !Array.isArray(result) && typeof (result as Record<string, unknown>).error === "string") {
		return resultErrorContent(result as Record<string, unknown>, options);
	}
	const text = typeof result === "string" ? result : resultJson(result);
	return { content: [{ type: "text", text }] };
}

/** A local tool result that nests a base64 image under `result` (player_capture). */
export function carriesInlineImage(result: unknown): boolean {
	if (!result || typeof result !== "object") return false;
	const inner = (result as Record<string, unknown>).result;
	return !!inner && typeof inner === "object" && typeof (inner as Record<string, unknown>).image === "string";
}

/**
 * Renders a thrown bridge/plugin error as an MCP error result: a JSON
 * envelope {error, code, retryable, resultKnown, transmitted?, hint, …},
 * plus `extra` (routedTo) last.
 */
export function formatUnityError(err: unknown, extra?: Record<string, unknown>): { content: Array<{ type: "text"; text: string }>; isError: true } {
	const result = errorToContent(err, { fallbackCode: "UNEXPECTED_ERROR", fallbackResultKnown: false, ...(extra && { extra }) });
	// The plugin's schema hint names a substring filter; point it at the exact-name form.
	result.content[0].text = exactSchemaHint(result.content[0].text);
	return result;
}

/** Renders an error thrown by a local tool; plain Errors get LOCAL_TOOL_ERROR. */
export function formatLocalToolError(err: unknown): { content: Array<{ type: "text"; text: string }>; isError: true } {
	return errorToContent(err, { fallbackCode: "LOCAL_TOOL_ERROR" });
}

// ─── Passthrough Tools ────────────────────────────────────────
//
// Always-registered escape hatch: MCP clients snapshot the tool list per
// session, so Unity tools added mid-session (plugin recompile/update) may be
// invisible to the agent even though Unity has them. These two static tools
// make every Unity tool reachable regardless of what the client has cached.

/** Tags of this server's own tools, from the catalog rather than a hand-kept list. */
const LOCAL_TAG_NAMES = [...new Set(Object.values(LOCAL_TOOL_TAGS).flat())].sort();

/**
 * unity_list_tools `tag`. Unity tool tags come from the connected editor's
 * plugin and grow every release, so they are not enumerated here (a fixed
 * list went stale); the examples are checked against the plugin's tools.
 */
export const LIST_TOOLS_TAG_DESCRIPTION =
	"Only tools carrying this tag or a sub-tag — segment-aware: 'scripts' also matches 'scripts/eval', 'ui' matches 'ui/ugui' and 'ui/uitk', but 'ui' never matches 'uix'. " +
	"Unity tool tags come from the connected editor and change between versions: call unity_list_tools {groupBy:\"tag\", compact:true} for the live tag tree. " +
	`Local tool tags: ${LOCAL_TAG_NAMES.join(", ")}.`;

export const passthroughTools: Tool[] = [
	{
		name: "unity_list_tools",
		// The first sentence is the tool's one-line summary in listings and in the generated tool tables.
		// The second is for a client whose list is a subset (the core profile): it says that more tools exist.
		description:
			LIST_TOOLS_SUMMARY + " " +
			"Your client's list can be a subset (UNITY_MCP_PROFILE) or stale: look here before deciding that a tool does not exist. " +
			"(1) Find: {query:\"build status\"} or {tag:\"<tag>\"} returns a one-line summary per tool. matchingActions gives call templates and parameter hints. " +
			"(2) Look up: {tools:[\"manage_build\"], includeSchemas:true} returns the named tools' full descriptions and input schemas (exact names; an action name comes back in notFound with its tool). " +
			"(3) Call: the tool itself, or unity_call {tool, params} when your client does not list it (advertised:false marks tools the profile hides) or refuses it as 'disabled'. " +
			"com.unity.pipeline commands are listed as pipeline:<name>. Unknown parameters fail with INVALID_ARGS.",
		inputSchema: {
			type: "object",
			properties: {
				includeSchemas: {
					type: "boolean",
					description: "Add each tool's JSON input schema (default: false). Combine with tools:[…] — all schemas at once are ~100k tokens.",
				},
				descriptions: {
					type: "string",
					enum: ["summary", "full"],
					description: "summary: each tool's first sentence. full: the whole text. Default: full for tools:[…], summary for every other listing. Not with compact:true, which lists no descriptions.",
				},
				tools: {
					type: "array",
					items: { type: "string" },
					description: "Exact tool names to return: bare ('manage_build'), unity_-prefixed or 'pipeline:<command>' (alias: names; a comma-separated string works too). Names that are no tool are listed in notFound — for an action name (get_state, build_status) with actionOf and the call to use.",
				},
				names: { type: "array", items: { type: "string" }, description: "Alias of tools." },
				filter: {
					type: "string",
					description: "Case-insensitive search (alias: query). Try 'hit test' or 'build status'. Use tools:[…] for exact tool names.",
				},
				query: { type: "string", description: "Alias of filter." },
				tag: {
					type: "string",
					description: LIST_TOOLS_TAG_DESCRIPTION,
				},
				compact: {
					type: "boolean",
					description: "Omit descriptions. Keep name, source, tags and matching action hints when searching (default false). Refused together with descriptions."
				},
				groupBy: {
					type: "string",
					enum: ["tag", "source"],
					description: "Group the page into a tag tree or by source (local | unity | pipeline).",
				},
				offset: { type: "number", description: "Skip this many matches (paging happens before grouping)." },
				limit: { type: "number", description: "Return at most this many matches." },
				includePipeline: {
					type: "boolean",
					description: "Also list the connected editor's com.unity.pipeline commands as pipeline:<name> (default true; costs one local HTTP call when the package is present).",
				},
				advertised: {
					type: "boolean",
					description: "Filter by the session's tool profile (UNITY_MCP_PROFILE / unity_manage_tools): true = only tools in your client's list, false = only the hidden ones (marked advertised:false, callable via unity_call).",
				},
			},
		},
		annotations: { readOnlyHint: true },
	},
	{
		name: "unity_call",
		description:
			"Invoke ANY tool of this server by name — local, Unity Editor, or a com.unity.pipeline command as 'pipeline:<command>' — even when it is absent from your cached tool list or your client refuses it as 'disabled'. Prefer the dedicated unity_* tool when it is listed and callable; otherwise use this. Find a tool with unity_list_tools {query:\"…\"} (one-line summaries), read its parameters with unity_list_tools {tools:[\"<name>\"], includeSchemas:true}, then call it here.",
		inputSchema: {
			type: "object",
			properties: {
				tool: {
					type: "string",
					description: "Tool name, with or without the unity_ prefix (e.g. 'run_command', 'unity_doctor', 'list_tools'), or 'pipeline:<command>' for a com.unity.pipeline command.",
				},
				params: {
					type: "object",
					description: "Parameters object passed to the tool.",
				},
				compactRows: {
					type: "boolean",
					description: "Pack repeated JSON rows as {format:'unity-mcp/rows-v1', tables:[{path,columns}], data} when it saves at least 10%. Errors and images stay unchanged.",
				},
				detach: {
					type: "boolean",
					description: "Submit as a detached job and return {jobId} immediately instead of waiting: Unity tools are then awaited with unity_job {action:'wait', jobId}, pipeline:* commands with unity_pipeline {action:'job', jobId}. Use for builds, test runs, batches and long run_command loops.",
				},
			},
			required: ["tool"],
		},
	},
];

/** The `fullDescription` field of a listing that shortened a description to its first sentence: how to read one tool in full. */
export const LIST_TOOLS_FULL_DESCRIPTION_NOTE = "unity_list_tools {tools:[\"<name>\"]} returns a tool's full description; add includeSchemas:true for its input schema.";

/**
 * Listing hints. Each is sent only when its condition holds for the answer:
 * a tool the profile hides is on the page, a pipeline command is on the page,
 * the editor's registry is unreachable, or the catalog is read as a resource
 * (by a client that may not show the tools at all).
 */
export const LIST_TOOLS_HINTS = {
	resource: "Every tool listed here runs through unity_call {tool, params}, also when your client's tool list lacks it or shows it as disabled.",
	hidden: "advertised:false marks tools the tool profile keeps out of your client's list: call them through unity_call {tool, params}, or advertise them with unity_manage_tools {action:\"activate\", tools:[…]}.",
	pipeline: "pipeline:<name> entries are com.unity.pipeline commands, not MCP tools: call them through unity_call {tool:\"pipeline:<name>\", params}; unity_pipeline {action:\"list\", query:\"<name>\", detail:\"full\"} returns their parameters.",
	editorUnavailable: "The live Editor registry is unavailable. Retry discovery when the Editor reconnects.",
} as const;

// Names reserved by the static passthrough tools — a Unity tool that would
// map onto one of these is reachable via unity_call instead.
const RESERVED_TOOL_NAMES = new Set(["unity_list_tools", "unity_call"]);

// A catalog of every callable tool, exposed as a RESOURCE as well as a tool.
// Resources are a separate MCP capability from tools, so a client that has
// hidden, truncated or disabled the tool list can still read this and learn
// what is actually available (and that unity_call can reach it).
const TOOL_CATALOG_URI = "unity://server/tools";

/**
 * unity_list_tools arguments for a read of the catalog resource, or null when
 * `uri` is something else. Compact by default: with every schema (and the
 * pipeline commands) the full catalog ran to ~380 KB, more than a client
 * should pull just to see what exists. `?schemas=true` (optionally with
 * `tools`/`filter`/`query`/`tag`) returns the full form: whole descriptions
 * and input schemas.
 */
export function toolCatalogResourceArgs(uri: string): Record<string, unknown> | null {
	if (uri !== TOOL_CATALOG_URI && !uri.startsWith(`${TOOL_CATALOG_URI}?`)) return null;
	const params = new URLSearchParams(uri.slice(TOOL_CATALOG_URI.length + 1));
	const flag = (name: string) => /^(1|true|yes)$/i.test(params.get(name) ?? "");
	const schemas = flag("schemas") || flag("includeSchemas");
	const filter = params.get("filter") ?? params.get("query") ?? undefined;
	const tag = params.get("tag") ?? undefined;
	const tools = params.get("tools") ?? params.get("names") ?? undefined;
	return {
		...(schemas ? { includeSchemas: true, descriptions: "full" } : { descriptions: "summary" }),
		...(tools && { tools }),
		...(filter && { filter }),
		...(tag && { tag }),
	};
}

// How long after a disconnect we keep serving the last-known Unity tools,
// assuming the drop is a transient domain reload rather than Unity quitting.
const DISCONNECT_GRACE_MS = 20_000;

const ROOTS_TIMEOUT_MS = 3_000;

/** Raw Unity tool metadata shape (pre-prefixing). */
interface RawUnityToolMetadata {
	tools?: Array<{
		name: string;
		description?: string;
		/** [MCPTool(Details = …)]: kept out of tools/list, appended to unity_list_tools' full descriptions. */
		details?: string;
		inputSchema: Record<string, unknown>;
		annotations?: Record<string, unknown>;
		tags?: string[];
		package?: string;
	}>;
}

/** A tool's details when the metadata carries them as a non-empty string. */
function rawDetails(t: { details?: unknown }): string | undefined {
	return typeof t.details === "string" && t.details.trim() !== "" ? t.details : undefined;
}

type ToolResult = {
	content: Array<
		| { type: "text"; text: string }
		| { type: "image"; data: string; mimeType: string }
	>;
	isError?: true;
};

type SendNotification = (notification: ServerNotification) => Promise<void>;

/** One tools/call request's channel back to its client. */
interface CallContext {
	/** Aborted when the client cancels the request (notifications/cancelled — Esc in Claude Code) or its session closes. */
	signal?: AbortSignal;
	/** MCP progress: set when the client asked for progress notifications. */
	progressToken?: string | number;
	sendNotification: SendNotification;
}

// ─── Core ─────────────────────────────────────────────────────

export interface UnityMcpCoreOptions {
	bridge: UnityBridge;
	/** Advertised in initialize (serverInfo.version) and /health. */
	version: string;
	/** UNITY_MCP_DISABLED_TOOLS, parsed. */
	disabledTools: ReadonlySet<string>;
	/** UNITY_MCP_PROFILE (raw): every session's starting tool profile. */
	profileSpec?: string;
	/** stderr logger. */
	log?: (msg: string) => void;
	/** Read once per roots refresh; when set, roots are irrelevant (default: process.env.UNITY_PROJECT_PATH). */
	explicitProjectPath?: () => string | undefined;
	/** Host-side editor presence for status/doctor (tests inject one; default probeUnityPresence). */
	editorPresence?: () => Promise<UnityPresence>;
	/** The compile nudge's timing and actions (tests inject them; defaults: the real policy, probe, wake and CLI). */
	compileNudge?: {
		policy?: CompileNudgePolicy;
		probePresence?: () => Promise<UnityPresence>;
		wake?: (target: UnityWindowTarget) => Record<string, unknown>;
		recompile?: (projectPath: string) => Promise<{ requested: boolean; pending?: boolean; reason?: string }>;
	};
}

export interface CreateSessionOptions {
	/** Transport-level id ("stdio", or the HTTP Mcp-Session-Id). */
	id: string;
	/**
	 * Ask the client for roots/list right after initialize. True for stdio.
	 * Over HTTP a server→client request without a related client request
	 * travels on the GET SSE stream, which the client opens only after
	 * initialize — so the HTTP host calls refreshRoots() once that stream is up.
	 */
	rootsOnInitialize: boolean;
	/** Also record clientInfo process-wide (stdio: one client per process). */
	setProcessClientName?: boolean;
	/** Called once when the session ends (closed by either side). */
	onClosed?: () => void;
}

export interface McpSession extends SessionScope {
	readonly id: string;
	readonly server: Server;
	readonly profile: ToolProfile;
	readonly surface: ToolSurface;
	/** Native paths from the client's last roots/list answer. */
	readonly roots: readonly string[];
	readonly rootsFetched: boolean;
	readonly initialized: boolean;
	/** Re-reads roots/list (no-op when the client lacks the roots capability or UNITY_PROJECT_PATH is set). */
	refreshRoots(reason: string): Promise<void>;
	/** Closes the Server (and its transport) and drops the session from the core. */
	close(): Promise<void>;
}

export interface UnityMcpCore {
	readonly bridge: UnityBridge;
	readonly version: string;
	/** Live sessions, keyed by id. */
	readonly sessions: ReadonlyMap<string, McpSession>;
	createSession(options: CreateSessionOptions): McpSession;
	/** Wires bridge events (connect/disconnect/tools_changed/nudges). Call once, before connecting. */
	attachBridgeEvents(): void;
	/** Re-fetch Unity tools; notify each session whose ADVERTISED list changed. */
	refreshToolsAndNotifyIfChanged(): Promise<void>;
	/** Emits prompts/list_changed to every session when the prompt set changed. */
	notifyPromptsIfChanged(): void;
	/** Description of the tool profile for the startup log. */
	readonly baseProfileName: string;
	/** Stops timers. Does not close the bridge or sessions. */
	dispose(): void;
}

export function createUnityMcpCore(options: UnityMcpCoreOptions): UnityMcpCore {
	const { bridge, disabledTools, version } = options;
	const log = options.log ?? ((msg: string) => process.stderr.write(`[unity-mcp] ${msg}\n`));
	const explicitProjectPath = options.explicitProjectPath ?? (() => process.env.UNITY_PROJECT_PATH?.trim() || undefined);
	const baseProfile = parseToolProfile(options.profileSpec);
	const sessions = new Map<string, McpSession>();
	const resourceDisabled = (uri: string) => {
		if (uri.startsWith("unity://scene/component/") && isUnityToolDisabled("scene_query", disabledTools)) return true;
		if (uri === "unity://server/instances" && isUnityToolDisabled("get_status", disabledTools)) return true;
		if (uri === "unity://rendering/stats" && isUnityToolDisabled("manage_profiler", disabledTools)) return true;
		const owner = resourceOwner(uri);
		return !!owner && isUnityToolDisabled(owner, disabledTools);
	};
	const subscriptions = new Map<McpSession, ResourceSubscriptions>();

	function notifyResourceListChanged(): void {
		for (const session of sessions.values()) {
			if (session.initialized) session.server.sendResourceListChanged().catch(() => {});
		}
	}

	// No cross-session cache. Read both lists from the currently bound Editor.
	// Older packages return resources only.
	async function editorResources(): Promise<{ resources?: Resource[]; resourceTemplates?: ResourceTemplate[] }> {
		if (!bridge.isConnected) return {};
		try {
			const result = await bridge.send({ type: "list_resources" }) as {
				resources?: Resource[]; resourceTemplates?: ResourceTemplate[];
			};
			return {
				resources: Array.isArray(result?.resources) ? result.resources.filter(r =>
					typeof r?.uri === "string" && r.uri !== instancesUri && !toolCatalogResourceArgs(r.uri) &&
					!resourceDisabled(r.uri)) : [],
				resourceTemplates: Array.isArray(result?.resourceTemplates) ? result.resourceTemplates.filter(t =>
					typeof t?.uriTemplate === "string" && !resourceDisabled(t.uriTemplate) &&
					(editorTemplates.has(t.uriTemplate) || t.uriTemplate.startsWith(PROJECT_RESOURCE_PREFIX))) : [],
			};
		} catch (err) {
			log(`Failed to list resources: ${err instanceof Error ? err.message : String(err)}`);
			return {};
		}
	}

	// The registry reaches the CALLING session's tool surface lazily, at call
	// time, through the session scope every request handler runs in.
	const localTools = createLocalToolRegistry(bridge, {
		disabledTools,
		...(options.editorPresence && { editorPresence: options.editorPresence }),
		toolSurface: {
			manage: (args) => {
				const surface = currentSessionScope()?.toolSurface;
				return surface ? surface.manage(args) : staticToolSurfaceManage(args);
			},
			describe: () => currentSessionScope()?.toolSurface?.describe(),
		},
	});
	const pipelineDeps = pipelineDepsFor(bridge);

	// ─── Tool Metadata Cache ──────────────────────────────────

	// `cachedTools` is the freshest known list. `lastKnownTools` is retained even
	// across disconnects so we can keep advertising Unity's tools during a domain
	// reload (the socket briefly drops while Unity recompiles). This prevents the
	// tool list from flapping empty→full, which otherwise makes VS Code (and
	// other hosts that snapshot tool lists) disable the dynamic tools and
	// re-prompt the user on every recompile.
	let cachedTools: Tool[] | null = null;
	let lastKnownTools: Tool[] = [];
	let toolsClearTimer: ReturnType<typeof setTimeout> | null = null;

	// When the server may poke an editor whose bridge stays down — see
	// compile-nudge.ts for the timing rules. Server start counts as an outage.
	const nudgePolicy = options.compileNudge?.policy ?? new CompileNudgePolicy(Date.now());
	const nudgeProbe = options.compileNudge?.probePresence ?? probeUnityPresence;
	const nudgeWake = options.compileNudge?.wake ?? wakeEditorWindows;
	const nudgeRecompile = options.compileNudge?.recompile ?? requestRecompileViaCli;

	// Catalog tags per Unity tool (plugin 0.8+ sends them beside the schema);
	// kept out of the MCP Tool object, used by unity_list_tools filters.
	const unityToolTags = new Map<string, string[]>();

	/** Converts Unity's raw tool metadata into prefixed MCP Tool entries. */
	function mapUnityTools(raw: RawUnityToolMetadata | null): Tool[] | null {
		if (!raw?.tools || !Array.isArray(raw.tools)) return null;
		return raw.tools
			.map((t) => {
				const name = canonicalUnityToolName(t.name);
				if (Array.isArray(t.tags)) unityToolTags.set(name, t.tags.filter((x): x is string => typeof x === "string"));
				return {
					name,
					description: advertisedDescription(name, t.description, rawDetails(t)),
					inputSchema: t.inputSchema as Tool["inputSchema"],
					...(t.annotations ? { annotations: t.annotations as Tool["annotations"] } : {}),
				};
			})
			.filter(
				(tool) =>
					!localTools.names.has(tool.name) &&
					!RESERVED_TOOL_NAMES.has(tool.name) &&
					!isUnityToolDisabled(tool.name, disabledTools),
			);
	}

	async function fetchToolsFromUnity(): Promise<Tool[]> {
		if (cachedTools) return cachedTools;

		if (!bridge.isConnected) {
			// Mid reconnect (e.g. domain reload): keep serving the last-known tools
			// so the agent still sees them and calls wait-and-retry rather than
			// failing with "unknown tool".
			return lastKnownTools;
		}

		// Eager path: the welcome handshake already delivered the metadata —
		// no discovery round-trip needed.
		const eager = mapUnityTools(bridge.takeEagerTools() as RawUnityToolMetadata | null);
		if (eager) {
			cachedTools = eager;
			lastKnownTools = eager;
			log(`Using ${eager.length} tools from welcome handshake`);
			return eager;
		}

		// Welcome confirmed our cached set is current (hash match) — reuse it.
		if (bridge.toolsUpToDate && lastKnownTools.length > 0) {
			cachedTools = lastKnownTools;
			return lastKnownTools;
		}

		try {
			const result = (await bridge.send({ type: "_get_tools_metadata" })) as RawUnityToolMetadata;
			const tools = mapUnityTools(result);
			if (!tools) {
				log("Invalid metadata response from Unity");
				return [];
			}
			cachedTools = tools;
			lastKnownTools = tools;
			log(`Discovered ${tools.length} tools from Unity`);
			return tools;
		} catch (err) {
			const msg = err instanceof Error ? err.message : String(err);
			log(`Failed to fetch tools metadata: ${msg}`);
			// Fall back to last-known tools rather than wiping the list on a
			// transient fetch failure.
			return lastKnownTools;
		}
	}

	function invalidateCache(): void {
		cachedTools = null;
	}

	/** Catalog tags of any tool this server serves (Unity tags from the plugin, local ones static). */
	function tagsForTool(name: string): string[] {
		return unityToolTags.get(name) ?? tagsForLocalTool(name);
	}

	function withTags(tools: readonly Tool[]): SurfaceTool[] {
		return tools.map((tool) => ({ tool, tags: tagsForTool(tool.name) }));
	}

	/** The Unity tools a session's tools/list would advertise from `tools` under its profile. */
	function advertisedUnityTools(tools: readonly Tool[], profile: ToolProfile): Tool[] {
		return advertisedTools(withTags(tools), profile, disabledTools);
	}

	function sendToolListChanged(session: McpSession): void {
		if (!session.initialized) return;
		session.server.sendToolListChanged().catch(() => {});
	}

	/**
	 * Refresh the Unity tool list and only notify sessions whose ADVERTISED set
	 * actually changed. Debouncing the `listChanged` notification stops VS Code
	 * (and other hosts that snapshot tool lists) from disabling/re-prompting the
	 * dynamic tools every time Unity recompiles — and a change confined to tools
	 * a session's profile hides is no change for that client at all.
	 */
	async function refreshToolsAndNotifyIfChanged(): Promise<void> {
		const before = new Map<McpSession, string>();
		for (const session of sessions.values()) {
			before.set(session, toolMetadataSignature(advertisedUnityTools(lastKnownTools, session.profile)));
		}
		invalidateCache();
		const fresh = await fetchToolsFromUnity();
		for (const session of sessions.values()) {
			const after = toolMetadataSignature(advertisedUnityTools(fresh, session.profile));
			// A session created mid-refresh has no "before": its first tools/list sees the fresh set anyway.
			if (before.has(session) && before.get(session) !== after) sendToolListChanged(session);
		}
	}

	/** Fetches the CURRENT tool metadata from Unity, bypassing all caches. */
	async function fetchLiveToolMetadata(): Promise<RawUnityToolMetadata | null> {
		const result = (await bridge.send({ type: "_get_tools_metadata" })) as RawUnityToolMetadata;
		return result ?? null;
	}

	// ─── Prompts ──────────────────────────────────────────────

	// Built-in workflow prompts plus <project>/.unity-mcp/prompts/*.md. The
	// project is the one the bridge is scoped to: UNITY_PROJECT_PATH, else the
	// connected editor's welcome, else a Unity-project workspace root.
	const prompts = new PromptRegistry(
		() => resolvePromptProjectRoot({
			explicitProject: bridge.unityProjectPath,
			welcomeProject: bridge.projectFromWelcome,
			workspaceRoots: bridge.workspaceRootPaths,
		}),
		log,
	);
	let lastPromptSignature = prompts.signature();

	/** Emits prompts/list_changed when the project prompt set changed (new project root, edited files). */
	function notifyPromptsIfChanged(): void {
		const next = prompts.signature();
		if (next === lastPromptSignature) return;
		lastPromptSignature = next;
		for (const session of sessions.values()) {
			if (session.initialized) session.server.sendPromptListChanged().catch(() => {});
		}
	}

	// ─── Workspace roots (union over sessions) ────────────────

	function syncBridgeRoots(): void {
		const seen = new Set<string>();
		const union: string[] = [];
		for (const session of sessions.values()) {
			for (const root of session.roots) {
				const key = root.toLowerCase();
				if (seen.has(key)) continue;
				seen.add(key);
				union.push(root);
			}
		}
		bridge.setWorkspaceRoots(union);
	}

	// ─── Dispatch ─────────────────────────────────────────────

	function disabledToolResponse(name: string): { content: Array<{ type: "text"; text: string }>; isError: true } {
		return errorToContent(new LocalToolError("TOOL_DISABLED", `Tool ${canonicalUnityToolName(name)} is disabled by UNITY_MCP_DISABLED_TOOLS.`));
	}

	/** Builds the working-heartbeat observer that emits MCP progress notifications. */
	function progressReporter(
		progressToken: string | number | undefined,
		sendNotification: SendNotification,
	): ((frame: WorkingFrame) => void) | undefined {
		if (progressToken === undefined) return undefined;
		return (frame) => {
			const pct = frame.progress?.pct;
			const seconds = Math.round((frame.elapsedMs ?? 0) / 1000);
			const message = frame.progress
				? `${frame.progress.title}${frame.progress.info ? ` — ${frame.progress.info}` : ""}`
				: `Unity is still working (${seconds}s)`;
			const params = typeof pct === "number"
				? { progressToken, progress: Math.round(pct * 100), total: 100, message }
				: { progressToken, progress: seconds, message };
			sendNotification({ method: "notifications/progress", params }).catch(() => {});
		};
	}

	/**
	 * What a local tool gets from the request: the cancel signal, and progress
	 * when the client asked for it. Only tools that wait on their own honour it
	 * (unity_job wait). Multi-step tools ignore it on purpose and finish:
	 * unity_asset_transaction must reach its rollback and unity_preview_asset
	 * its cleanup (play mode, preview scene, auto-tick). unity_manage_dialog
	 * answers at once, and pipeline:* calls run outside the Unity bridge.
	 */
	function localToolContext(call: CallContext | undefined): LocalToolContext | undefined {
		if (!call) return undefined;
		const { progressToken, sendNotification } = call;
		return {
			...(call.signal && { signal: call.signal }),
			...(progressToken !== undefined && {
				onProgress: (progress: JobWaitProgress) => {
					sendNotification({ method: "notifications/progress", params: { progressToken, ...progress } }).catch(() => {});
				},
			}),
		};
	}

	/**
	 * The background connect starts with the process, but a client may call
	 * right after initialize. unity_get_status / unity_doctor / unity_job
	 * would then report (or ask) a bridge whose first handshake is a moment
	 * away, so they wait for it briefly while an editor the bridge would dial
	 * advertises a port file — the CLI's rule (localToolBridgeWaitMs). Another
	 * project's editor is never dialled, so it is no reason to wait. Once this
	 * process has connected, an outage is reported as it is (unity_job waits
	 * out a reload itself). A client cancel ends the wait at once; the tool
	 * then sees the aborted signal itself.
	 */
	async function awaitFirstHandshake(name: string, signal?: AbortSignal): Promise<void> {
		if (bridge.isConnected || bridge.lastConnectedAt !== null) return;
		const waitMs = localToolBridgeWaitMs(canonicalUnityToolName(name), bridge.hasSelectableEditor() ? 1 : 0);
		if (waitMs > 0) await bridge.waitForConnection(waitMs, signal, true).catch(() => undefined);
	}

	async function callLocal(name: string, args: Record<string, unknown>, call?: CallContext): Promise<ToolResult> {
		try {
			await awaitFirstHandshake(name, call?.signal);
			const result = await localTools.callTool(name, args, localToolContext(call));
			// unity_player_command player_capture: {…, result:{image, …}} → an image block, like Unity captures.
			if (carriesInlineImage(result)) return unityResultToContent(result);
			// A failure (success:false) keeps its recovery details, as the same envelope as every other failed call.
			if (isFailedLocalResult(result)) return resultErrorContent(result);
			const text = typeof result === "string" ? result : resultJson(result);
			return { content: [{ type: "text", text }] };
		} catch (err) {
			return formatLocalToolError(err);
		}
	}

	/**
	 * Live, authoritative tool listing (local + passthrough + Unity + pipeline).
	 * Serves unity_list_tools, unity_call {tool:"list_tools"} and the catalog
	 * resource (`origin`). Descriptions are first sentences unless the call
	 * names tools or asks for descriptions:"full" (defaultDescriptions).
	 */
	async function dispatchListTools(
		normalizedArgs: Record<string, unknown>,
		profile: ToolProfile,
		origin: "tool" | "resource" = "tool",
	): Promise<{ content: Array<{ type: "text"; text: string }>; isError?: true }> {
		// Unknown or mistyped arguments are refused: ignoring them turned a request for a few schemas into all of them.
		const validation = validateListToolsArgs(normalizedArgs);
		if (!validation.ok) return resultErrorContent({ ...validation.error, retryable: false, resultKnown: true });
		const { includeSchemas = false, tools, query, tag, compact = false, groupBy, offset, limit, advertised } = validation.args;
		const descriptions = validation.args.descriptions ?? defaultDescriptions(validation.args);
		const includePipeline = validation.args.includePipeline !== false;

		const entries: CatalogEntry[] = [];

		// Local + passthrough tools are always available: they do not depend on
		// the bridge, so they are reported even when Unity is unreachable.
		for (const { tool: t, details } of [...localTools.entries, ...passthroughTools.map((tool) => ({ tool, details: undefined }))]) {
			if (isUnityToolDisabled(t.name, disabledTools)) continue;
			const tags = tagsForLocalTool(t.name);
			entries.push({ name: t.name, source: "local", description: t.description, ...(details && { details }), tags, inputSchema: t.inputSchema, annotations: t.annotations, advertised: profile.isAdvertised(t.name, tags) });
		}

		let unityError: ReturnType<typeof errorEnvelope> | null = null;
		try {
			const raw = await fetchLiveToolMetadata();
			if (!Array.isArray(raw?.tools)) throw new Error("The Editor did not return a tool registry");
			for (const t of raw.tools) {
				if (isUnityToolDisabled(t.name, disabledTools)) continue;
				const canonical = canonicalUnityToolName(t.name);
				if (localTools.names.has(canonical) || RESERVED_TOOL_NAMES.has(canonical)) continue;
				const tags = Array.isArray(t.tags)
					? t.tags.filter((x): x is string => typeof x === "string")
					: unityToolTags.get(canonicalUnityToolName(t.name)) ?? [];
				const name = canonicalUnityToolName(t.name);
				const details = rawDetails(t);
				entries.push({ name, source: "unity", description: t.description, ...(details && { details }), tags, inputSchema: t.inputSchema, annotations: t.annotations, advertised: profile.isAdvertised(name, tags) });
			}
		} catch (err) {
			unityError = errorEnvelope(err, { fallbackCode: "EDITOR_REGISTRY_UNAVAILABLE" });
		}

		const pipelineCatalog = includePipeline && !isUnityToolDisabled(PIPELINE_TOOL_NAME, disabledTools)
			? await listPipelineCatalog(pipelineDeps) : null;
		if (pipelineCatalog) {
			for (const c of pipelineCatalog.entries) {
				entries.push({ name: `${PIPELINE_TOOL_PREFIX}${c.name}`, source: "pipeline", description: c.description, tags: c.tags ?? [] });
			}
		}

		const page = queryCatalog(entries, { tools, query, tag, compact, descriptions, includeSchemas, groupBy, offset, limit, advertised },
			{ editor: unityError === null, pipeline: pipelineCatalog?.available === true });
		const listed = listedTools(page);
		const hints = [
			...(origin === "resource" ? [LIST_TOOLS_HINTS.resource] : []),
			...(listed.some((t) => t.advertised === false) ? [LIST_TOOLS_HINTS.hidden] : []),
			...(listed.some((t) => t.source === "pipeline") ? [LIST_TOOLS_HINTS.pipeline] : []),
			...(unityError ? [LIST_TOOLS_HINTS.editorUnavailable] : []),
		];
		// The note on reading a tool in full goes out when this page cut a description short, and only then.
		const wholeText = new Map(entries.map((e) => [e.name, fullToolDescription(e.description, e.details)]));
		const shortened = descriptions === "summary" && listed.some((t) => t.description !== undefined && summaryOmitsText(wholeText.get(t.name)));
		const listing = {
			...page,
			...(pipelineCatalog && !pipelineCatalog.available && { pipelineToolsUnavailable: pipelineCatalog.reason }),
			profile: profile.base.name,
			...(profile.sessionChanges.length > 0 && { profileSessionChanges: profile.sessionChanges }),
			...(shortened && { fullDescription: LIST_TOOLS_FULL_DESCRIPTION_NOTE }),
			...(unityError && { unityToolsUnavailable: unityError.error, editorRegistry: { available: false, ...unityError } }),
			...(hints.length > 0 && { hint: hints.join(" ") }),
		};
		let text = resultJson(listing);
		if (includeSchemas && !tools && !query && !tag && limit === undefined) {
			// Every schema at once is ~100k tokens: say so, and how to ask for less next time.
			text = resultJson({
				...listing,
				approxTokens: Math.round(text.length / 4),
				schemaNote: "This is every schema. Pass tools:[\"manage_build\", …] (exact names) with includeSchemas:true for just the tools you will call.",
			});
		}
		return { content: [{ type: "text", text }] };
	}

	/**
	 * Dispatches a tool call, resolving unity_call indirection first. The
	 * request's signal reaches the bridge: a client cancel drops a queued Unity
	 * call or cooperatively cancels a running one (bridge.send), and it is never
	 * re-sent after a reload. A detached call is canceled only while its
	 * submission is unanswered — once the jobId is back, the job runs on.
	 */
	async function dispatchCall(
		name: string,
		normalizedArgs: Record<string, unknown>,
		profile: ToolProfile,
		call: CallContext,
	): Promise<ToolResult> {
		let unityTool: string;
		let detach = false;
		if (name === "unity_call") {
			// Bare and unity_-prefixed names; pipeline:<command> for com.unity.pipeline.
			// Routing ignores the tool profile: hidden tools are reached like any other.
			const route = routeUnityCall(normalizedArgs.tool, { disabled: disabledTools, isLocal: (n) => localTools.hasTool(n) });
			const params = (normalizedArgs.params as Record<string, unknown>) ?? {};
			if (route.kind === "invalid") {
				return errorToContent(new LocalToolError("INVALID_ARGS", route.message));
			}
			if (route.kind === "pipeline") {
				const result = await callPipelineCommand(pipelineDeps, route.command, params, { detach: normalizedArgs.detach === true });
				return unityResultToContent(result);
			}
			if (route.kind === "disabled") {
				return disabledToolResponse(route.tool);
			}
			// Local tools are reachable through unity_call too, so a client that has
			// dropped or limited them can still run them.
			if (route.kind === "local") {
				return await callLocal(route.tool, params, call);
			}
			// Self-referential escape hatch: unity_call{tool:"list_tools"} still works
			// when the client has dropped unity_list_tools from its list.
			if (route.kind === "list_tools") {
				return await dispatchListTools(params, profile);
			}
			if (route.kind === "self") {
				return errorToContent(new LocalToolError("INVALID_ARGS", "unity_call cannot invoke itself. Pass the target tool name in 'tool'."));
			}

			unityTool = route.tool;
			detach = normalizedArgs.detach === true;
			normalizedArgs = params;
		} else if (name.startsWith(UNITY_TOOL_PREFIX)) {
			unityTool = name.slice(UNITY_TOOL_PREFIX.length);
		} else {
			return errorToContent(new LocalToolError("UNKNOWN_TOOL", `Unknown tool: ${name}. unity_list_tools lists every tool this server can run.`));
		}

		try {
			const result = await bridge.callTool(unityTool, withBatchDenylist(unityTool, normalizedArgs, disabledTools), {
				onWorking: progressReporter(call.progressToken, call.sendNotification),
				detach,
				...(call.signal && { signal: call.signal }),
			});
			// A detached submission ({jobId, state:"queued"}) is a job answer: terminal:false and next.
			const answer = detach || isDetachRequest(normalizedArgs) ? withJobContract(result) : result;
			// Every Unity answer names the editor it came from.
			return unityResultToContent(withRoutedTo(withLocalToolCandidates(answer, unityTool, localTools.names), bridge.routedTo), { transmitted: true });
		} catch (err) {
			// Distinguish a transient bridge drop (Unity recompiling / domain reload)
			// from a structured plugin error (code/retryable) from anything else.
			return formatUnityError(err, { routedTo: bridge.routedToOf(err) });
		}
	}

	// ─── Sessions ─────────────────────────────────────────────

	function createSession(sessionOptions: CreateSessionOptions): McpSession {
		const server = new Server(
			{ name: "unity-mcp", version },
			{ capabilities: { tools: { listChanged: true }, resources: { listChanged: true, subscribe: true }, prompts: { listChanged: true } } },
		);
		// Which tools tools/list advertises (core by default, see DEFAULT_PROFILE). Advertising only —
		// every tool stays callable; the denylist is the only hard block.
		const profile = new ToolProfile(baseProfile);
		let clientName: string | undefined;
		let roots: string[] = [];
		let rootsFetched = false;
		let initialized = false;
		let closed = false;

		const session: McpSession = {
			id: sessionOptions.id,
			sessionId: sessionOptions.id,
			server,
			profile,
			get surface() {
				return surface;
			},
			get toolSurface() {
				return surface;
			},
			get clientName() {
				return clientName;
			},
			get roots() {
				return roots;
			},
			get rootsFetched() {
				return rootsFetched;
			},
			get initialized() {
				return initialized;
			},
			refreshRoots,
			close,
		};

		/**
		 * Advertised-set bookkeeping for UNITY_MCP_PROFILE and unity_manage_tools.
		 * Its catalog is what tools/list would draw from right now: the Unity part
		 * is the last-known list, so a domain reload (bridge briefly down) does not
		 * make activated tools vanish — the same anti-flap rule as tools/list.
		 */
		const surface = createToolSurface({
			profile,
			disabled: disabledTools,
			catalog: () => withTags([...localTools.tools, ...passthroughTools, ...(cachedTools ?? lastKnownTools)]),
			notifyListChanged: () => sendToolListChanged(session),
		});

		const scoped = <T>(fn: () => T): T => runInSessionScope(session, fn);

		server.setRequestHandler(ListToolsRequestSchema, () => scoped(async () => {
			const unityTools = await fetchToolsFromUnity();
			const tools = advertisedTools(
				withTags([...localTools.tools, ...passthroughTools, ...unityTools]),
				profile,
				disabledTools,
			);
			return { tools };
		}));

		server.setRequestHandler(CallToolRequestSchema, (request, extra) => scoped(async () => {
			const { name, arguments: args } = request.params;
			const normalizedArgs = (args as Record<string, unknown>) ?? {};
			// MCP progress: when the client passed a progressToken, forward Unity's
			// working heartbeats (elapsed + plugin progress) as progress
			// notifications — on THIS request's stream (relatedRequestId), so over
			// HTTP they reach the session that asked and no other.
			// extra.signal aborts on the client's notifications/cancelled (Esc) and when the session closes;
			// once aborted the SDK sends no answer, and extra.sendNotification sends nothing more.
			const call: CallContext = { signal: extra.signal, progressToken: request.params._meta?.progressToken, sendNotification: extra.sendNotification };
			const dispatch = async () => {
				if (isUnityToolDisabled(name, disabledTools)) return disabledToolResponse(name);
				if (localTools.hasTool(name)) return callLocal(name, normalizedArgs, call);
				if (name === "unity_list_tools") return dispatchListTools(normalizedArgs, profile);
				if (name !== "unity_call" || normalizedArgs.compactRows === undefined)
					return dispatchCall(name, normalizedArgs, profile, call);
				if (typeof normalizedArgs.compactRows !== "boolean")
					return errorToContent(new LocalToolError("INVALID_ARGS", "compactRows must be boolean."));
				const result = await dispatchCall(name, normalizedArgs, profile, call);
				const block = result.content[0];
				if (!normalizedArgs.compactRows || result.isError || result.content.length !== 1 || block?.type !== "text")
					return result;
				return { ...result, content: [{ ...block, text: compactRows(block.text) }] };
			};
			if (isUnityToolDisabled(ACTIVITY_HISTORY_TOOL.name, disabledTools)) return dispatch();
			// Record a catalog key only. A mistyped name or pipeline command can contain arbitrary input.
			const indirect = name === "unity_call" && !disabledTools.has(name);
			const target = indirect && typeof normalizedArgs.tool === "string"
				? normalizedArgs.tool.startsWith(PIPELINE_TOOL_PREFIX) ? PIPELINE_TOOL_NAME : canonicalUnityToolName(normalizedArgs.tool)
				: canonicalUnityToolName(name);
			const known = localTools.names.has(target) || RESERVED_TOOL_NAMES.has(target) || disabledTools.has(target)
				|| lastKnownTools.some(t => t.name === target);
			return recordActivity(known && /^[a-zA-Z0-9_-]{1,128}$/.test(target) ? target : "unknown",
				indirect ? "unity_call" : "direct", () => bridge.scopeProject, extra.signal, dispatch,
				!indirect || normalizedArgs.compactRows === undefined);
		}));

		server.setRequestHandler(ListResourcesRequestSchema, () => scoped(async () => {
			const catalog: Resource = {
				uri: TOOL_CATALOG_URI,
				name: "unity-mcp tool catalog",
				description:
					"Authoritative live list of every tool this server can run (local + Unity Editor + pipeline:*). Read this if tools appear missing or disabled in your client — they can still be invoked via unity_call. Compact: name, source, tags and a one-line summary per tool. Full descriptions and input schemas: read unity://server/tools?schemas=true (narrow with &tools=<name,name>, &filter=<text> or &tag=<tag>), or call unity_list_tools {includeSchemas:true, tools:[…]}.",
				mimeType: "application/json",
			};

			const { resources = [] } = await editorResources();
			const local = [catalog];
			if (!resourceDisabled(instancesUri)) local.push({uri:instancesUri, name:"Running Unity Editors",
				description:"Local Editor process IDs and project scope matches. No project paths or connection secrets.", mimeType:"application/json"});
			return { resources: [...local, ...resources] };
		}));

		const watches = new ResourceSubscriptions(bridge, resourceDisabled, uri => server.sendResourceUpdated({ uri }));
		subscriptions.set(session, watches);
		server.setRequestHandler(SubscribeRequestSchema, request => scoped(async () => {
			await watches.subscribe(request.params.uri);
			return {};
		}));
		server.setRequestHandler(UnsubscribeRequestSchema, request => scoped(async () => {
			watches.unsubscribe(request.params.uri);
			return {};
		}));

		server.setRequestHandler(ListResourceTemplatesRequestSchema, () => scoped(async () => {
			const { resourceTemplates = [] } = await editorResources();
			return { resourceTemplates };
		}));

		server.setRequestHandler(ReadResourceRequestSchema, (request) => scoped(async () => {
			const { uri } = request.params;
			const catalogArgs = toolCatalogResourceArgs(uri);
			if (catalogArgs) {
				const listing = await dispatchListTools(catalogArgs, profile, "resource");
				return { contents: [{ uri, mimeType: "application/json", text: listing.content[0]?.text ?? "{}" }] };
			}
			const custom = uri.startsWith(PROJECT_RESOURCE_PREFIX);
			if (resourceDisabled(uri)) throw new Error("This resource is disabled by UNITY_MCP_DISABLED_TOOLS.");
			if (uri === instancesUri) {
				const inventory = await editorInventory(bridge.scopeProject);
				return { contents:[{uri, mimeType:"application/json", text:JSON.stringify(inventory)}] };
			}
			if (custom && uri.length > 512) throw new Error("Project resource URI exceeds 512 characters.");
			try {
				const result = (await bridge.send({ type: "read_resource", uri })) as { uri: string; mimeType: string; text: string };
				if (custom) return { contents: [projectResourceContents(uri, result)] };
				return { contents: [{ uri: result.uri, mimeType: result.mimeType, text: result.text }] };
			} catch (err) {
				const msg = err instanceof Error ? err.message : String(err);
				throw new Error(`Failed to read resource ${uri}: ${msg}`);
			}
		}));

		server.setRequestHandler(ListPromptsRequestSchema, () => scoped(async () => {
			const list = prompts.list();
			lastPromptSignature = prompts.signature();
			return { prompts: list };
		}));

		server.setRequestHandler(GetPromptRequestSchema, (request) => scoped(async () => {
			return prompts.get(request.params.name, request.params.arguments ?? {});
		}));

		// The folders the host has open decide WHICH editor the bridge talks to
		// when several are live and no project is pinned: an editor whose project
		// contains a workspace root is ours; anything else stays ambiguous rather
		// than guessed. UNITY_PROJECT_PATH, when set, is the explicit answer and
		// makes the roots irrelevant.
		async function refreshRoots(reason: string): Promise<void> {
			if (closed || explicitProjectPath()) return;
			if (!server.getClientCapabilities()?.roots) return;
			let timer: ReturnType<typeof setTimeout> | undefined;
			try {
				const timeout = new Promise<null>((resolve) => {
					timer = setTimeout(() => resolve(null), ROOTS_TIMEOUT_MS);
				});
				const listed = await Promise.race([server.listRoots(), timeout]);
				if (!listed) {
					log(`Workspace roots: host did not answer roots/list within ${ROOTS_TIMEOUT_MS}ms (${reason}${sessions.size > 1 ? `, session ${session.id}` : ""}).`);
					return;
				}
				if (closed) return;
				roots = listed.roots
					.map((root) => rootUriToPath(root.uri))
					.filter((p): p is string => p !== null);
				rootsFetched = true;
				syncBridgeRoots();
				log(`Workspace roots (${reason}${sessions.size > 1 ? `, session ${session.id}` : ""}): ${roots.length > 0 ? roots.join(", ") : "none"}`);
				notifyPromptsIfChanged();
			} catch (err) {
				log(`Workspace roots unavailable (${reason}): ${err instanceof Error ? err.message : String(err)}`);
			} finally {
				if (timer) clearTimeout(timer);
			}
		}

		server.setNotificationHandler(RootsListChangedNotificationSchema, async () => {
			await refreshRoots("roots changed");
		});

		// The initialize handshake names the client that launched us, which is a
		// far better signal for "which editor am I configuring" than sniffing for
		// .vscode/ (present in most repos regardless of Copilot). Logged as well as
		// stored, because the exact names hosts report are worth being able to read
		// off a real session rather than guessed at.
		server.oninitialized = () => {
			initialized = true;
			const client = server.getClientVersion();
			clientName = client?.name;
			if (sessionOptions.setProcessClientName) setMcpClientName(client?.name);
			log(`MCP client: ${client?.name ?? "unknown"} ${client?.version ?? ""}`.trim() + (sessionOptions.id === "stdio" ? "" : ` (session ${sessionOptions.id})`));
			if (sessionOptions.rootsOnInitialize) void refreshRoots("initialize");
		};

		async function close(): Promise<void> {
			if (closed) return;
			closed = true;
			forget();
			await server.close().catch(() => {});
		}

		function forget(): void {
			watches.dispose();
			subscriptions.delete(session);
			disposeProjectContexts(session);
			if (sessions.get(session.id) !== session) return;
			sessions.delete(session.id);
			if (roots.length > 0) syncBridgeRoots();
			sessionOptions.onClosed?.();
		}

		// Transport closed: the other side (DELETE, idle expiry) or our own close (stdio: the client closed stdin).
		server.onclose = () => {
			closed = true;
			forget();
		};

		sessions.set(session.id, session);
		return session;
	}

	// ─── Bridge events ────────────────────────────────────────

	/**
	 * Get an editor whose bridge stays down to run again — without ever touching
	 * its window's focus, size or z-order.
	 *
	 *  1. Wake its message loop. On Windows an unfocused editor can stop ticking
	 *     entirely, and the plugin's own EditorWaker (which normally handles
	 *     that) is unloaded during a domain reload. PostMessage(WM_NULL) forces a
	 *     tick and cannot activate a window. Every attempt.
	 *  2. From the second attempt on, `unity cmd recompile` — Unity's CLI talking
	 *     to the running editor over the com.unity.pipeline channel, documented
	 *     as working "while unfocused/minimized" with `focus` defaulting to
	 *     false. It forces a full script rebuild plus another reload, so the wake
	 *     gets one backoff interval to itself first. Needs the CLI and the
	 *     Pipeline package; without them it reports why and nothing else happens.
	 *
	 * The historical fallback — focusing the editor window — is gone. It was a
	 * foreground steal that minimized whatever fullscreen app the user was in,
	 * and it fired on nearly every compile.
	 */
	async function nudgeUnityToCompile(attempt: number, projectPath: string | undefined, presence: UnityPresence): Promise<void> {
		// projectPath: the bridge's own project (explicit or affinity) when the nudge was
		// decided — never poke another project's editor. Unbound, no editor is known to be
		// ours: only a sole running editor is woken, and nothing is recompiled.
		const soleEditor = presence.editors.length === 1 ? presence.editors[0].pid : undefined;
		if (!projectPath && soleEditor === undefined) {
			log("Bridge down and this server is bound to no project: with several (or unknown) editors running, none is nudged.");
			return;
		}

		// A fresh port file that says the editor is compiling or reloading means
		// the editor is already doing the work — poking it adds nothing.
		const portFiles = scanPortFiles();
		const live = portFiles.find((f) =>
			!projectPath || !f.project || sameProjectFolder(f.project, projectPath),
		);
		if (live?.state === EDITOR_STATES.compiling || live?.state === EDITOR_STATES.reloading) {
			log(`Bridge down but the editor reports state '${live.state}' — skipping the nudge.`);
			return;
		}

		// Bound: only editors known to serve this project — by their command line (the same
		// folder under any spelling), as the editor this server was connected to, or through its
		// project's port file. None of them: no editor is woken, the other projects' editors are
		// not stuck. Not suspended either: this project's editor may start later in the outage,
		// and the next due nudge looks again (the per-outage cap still ends it).
		let targets: number[] = [];
		if (projectPath) {
			const connectedPid = bridge.lastEditorExit ? null : bridge.editorProcessId;
			const known = [
				...(connectedPid !== null ? [connectedPid] : []),
				...portFiles.filter((f) => f.project && sameProjectFolder(f.project, projectPath)).map((f) => f.pid),
			];
			targets = boundNudgeTargets(presence.editors, known, (project) => sameProjectFolder(project, projectPath));
			if (targets.length === 0) {
				// An editor that may be this project's but cannot be told apart (the process listing
				// failed, or its command line names no project) is never woken on a guess; the CLI
				// recompile, pinned to the project's path, cannot reach another project's editor.
				const unidentified = presence.state === "unknown" || presence.editors.some((e) => e.project === null);
				if (!unidentified || attempt < 2) {
					log(`Bridge down, but no running editor is known to serve ${projectPath} (other projects' editors are never nudged): nothing nudged this time.`);
					return;
				}
				log(`Bridge down, and no running editor is known to serve ${projectPath}: no editor woken; asking the Unity CLI to recompile that project only.`);
			}
		}

		if (process.platform === "win32" && (!projectPath || targets.length > 0)) {
			try {
				const wake = nudgeWake(projectPath ? { processIds: targets } : { processId: soleEditor });
				if (wake.woke) {
					log(
						`Bridge down but Unity is running — woke the editor message loop without activating its window ` +
						`(pid ${String(wake.processId)}, "${String(wake.windowTitle)}").`,
					);
				} else {
					log(`Bridge down but Unity is running — wake found no editor window to post to (${String(wake.reason ?? wake.error ?? "unknown")}).`);
				}
			} catch (err) {
				const msg = err instanceof Error ? err.message : String(err);
				log(`Wake nudge failed: ${msg}`);
			}
		}

		if (attempt < 2) return;
		// Without --project-path the CLI picks an editor itself, possibly another project's: a
		// recompile (and domain reload) is never requested for an editor not known to be ours.
		if (!projectPath) {
			log("Not requesting a recompile via the Unity CLI: this server is bound to no project — relying on the wake.");
			return;
		}

		// The CLI finds the editor by its project path: the editor's own spelling when its command line names it.
		const viaCli = await nudgeRecompile(presence.editors.find((e) => e.project !== null && targets.includes(e.pid))?.project ?? projectPath);
		// An earlier request is still working — say nothing, do nothing.
		if (viaCli.pending) return;
		if (viaCli.requested) {
			log("Bridge down but Unity is running — requested a recompile via the Unity CLI (no window focus).");
			return;
		}
		log(`Could not request a recompile via the Unity CLI (${viaCli.reason}) — relying on the wake.`);
	}

	let bridgeEventsAttached = false;

	function attachBridgeEvents(): void {
		if (bridgeEventsAttached) return;
		bridgeEventsAttached = true;

		bridge.on("connected", () => {
			log("Connected to Unity Editor");
			// A successful connection ends the outage: re-arm the compile nudge and
			// give the CLI path a fresh chance next time.
			nudgePolicy.onConnected();
			forgetRecompileUnsupported();
			// Reconnected in time — cancel any pending "drop the tools" timer so the
			// list never flapped from the client's perspective.
			if (toolsClearTimer) {
				clearTimeout(toolsClearTimer);
				toolsClearTimer = null;
			}
			// Refresh metadata but only notify if the tool set genuinely changed.
			refreshToolsAndNotifyIfChanged().catch(() => {});
			// The welcome may name a (new) project — its prompts become available.
			notifyPromptsIfChanged();
			notifyResourceListChanged();
		});

		bridge.on("disconnected", (reason: string) => {
			log(`Disconnected from Unity: ${reason}. Reconnecting...`);
			notifyResourceListChanged();
			nudgePolicy.onDisconnected(Date.now());
			// Keep serving the last-known tools through the grace window — most
			// disconnects are transient domain reloads. Only clear (and notify) if
			// Unity stays gone, which means it really quit.
			invalidateCache();
			if (!toolsClearTimer && lastKnownTools.length > 0) {
				toolsClearTimer = setTimeout(() => {
					toolsClearTimer = null;
					if (!bridge.isConnected) {
						log("Unity still gone after grace period — clearing tool list.");
						const hadAdvertised = [...sessions.values()].filter((s) => advertisedUnityTools(lastKnownTools, s.profile).length > 0);
						lastKnownTools = [];
						for (const session of hadAdvertised) sendToolListChanged(session);
					}
				}, DISCONNECT_GRACE_MS);
			}
		});

		bridge.on("message", (msg: Record<string, unknown>) => {
			if (msg.type === "tools_changed") {
				log("Unity tools changed (assembly reload). Refreshing...");
				notifyResourceListChanged();
				refreshToolsAndNotifyIfChanged().catch(() => {});
			}
		});

		// An editor that serves a different project is not stuck — nothing to
		// nudge until the selection resolves (or a connection succeeds).
		bridge.on("selection_ambiguous", () => nudgePolicy.suspend());

		// When the socket can't (re)connect but the Unity process is still alive,
		// the editor may have stopped ticking (Windows throttles an unfocused
		// editor, sometimes to a standstill) or be waiting for a compile that
		// never started. Nudge it — but only once the outage is clearly not a
		// normal domain reload, and never by touching its window.
		let nudgeProbeInFlight = false;
		bridge.on("reconnect_failed", () => {
			if (bridge.isConnected || nudgeProbeInFlight) return;
			// Held (PROJECT_SCOPE_RELEASED): no editor is this server's, so none is nudged.
			if (bridge.scopeReleasedHold) return;
			const decision = nudgePolicy.decide(Date.now());
			if (decision.action === "skip") return;

			// Reconnect backoff tops out at 30s and retries forever, so without a
			// cap this fires for as long as the bridge stays down. Past a couple of
			// tries the cause is structural (plugin not installed in the project
			// that is actually open, stale port file, dead plugin server) and no
			// amount of poking the editor fixes it — so stop, and say so once.
			if (decision.action === "gave_up") {
				log(
					`Gave up nudging Unity to compile after ${MAX_NUDGES_PER_OUTAGE} attempts — the bridge is down for a reason a recompile will not fix ` +
					`(is the unity-mcp plugin installed in the project that is currently open?). Run unity_doctor. Nudging resumes on the next successful connection.`,
				);
				return;
			}

			// Only reached once a nudge is actually due — never during a normal
			// reload, so the process check no longer runs on every reconnect.
			// Hub's "unity.exe serve" helper is not an editor: nothing to nudge.
			// The editor to nudge is decided now: a binding dropped (or moved) during the probe
			// must not turn this into a nudge of no project, or of another one.
			const scope = bridge.scopeProject;
			nudgeProbeInFlight = true;
			void nudgeProbe()
				.then((presence) => {
					if (presence.state === "none" || bridge.isConnected) return;
					if (bridge.scopeReleasedHold || bridge.scopeProject !== scope) return;
					nudgePolicy.markNudged(Date.now());
					return nudgeUnityToCompile(decision.attempt, scope, presence);
				})
				.catch(() => undefined)
				.finally(() => {
					nudgeProbeInFlight = false;
				});
		});
	}

	return {
		bridge,
		version,
		sessions,
		createSession,
		attachBridgeEvents,
		refreshToolsAndNotifyIfChanged,
		notifyPromptsIfChanged,
		baseProfileName: baseProfile.name,
		dispose() {
			for (const watches of subscriptions.values()) watches.dispose();
			subscriptions.clear();
			for (const session of sessions.values()) disposeProjectContexts(session);
			if (toolsClearTimer) clearTimeout(toolsClearTimer);
			toolsClearTimer = null;
		},
	};
}
