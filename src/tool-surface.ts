// tool-surface — which tools this server ADVERTISES in tools/list, and how a
// call is routed. Advertising is a token-economy concern only: every tool
// stays callable (directly by name or through unity_call) whatever the
// profile says. The one hard block is UNITY_MCP_DISABLED_TOOLS, which wins
// everywhere — it hides a tool from every list and refuses every call.
//
//   UNITY_MCP_PROFILE = core (default)  a curated golden-path set (CORE_TOOLS)
//                     = full            every tool
//                     = core,prefabs,unity_manage_build, …
//                                       any mix of "core"/"full", tags (segment-
//                                       aware: "scripts" covers "scripts/eval")
//                                       and tool names (bare or unity_-prefixed)
//
// unity_manage_tools activates/deactivates tags or tools for the session; the
// advertised set is recomputed and notifications/tools/list_changed is sent
// only when it actually changed.

import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { canonicalUnityToolName, isUnityToolDisabled, UNITY_TOOL_PREFIX } from "./disabled-tools.js";
import { LOCAL_TOOL_TAGS, tagMatches } from "./tool-catalog.js";
import { toolMetadataSignature } from "./tool-signature.js";
import { coreDescription } from "./core-descriptions.js";

type JsonObject = Record<string, unknown>;

export const MANAGE_TOOLS_NAME = "unity_manage_tools";

/** Advertised in every profile: the way back to everything that is hidden. */
export const ALWAYS_ADVERTISED: ReadonlySet<string> = new Set(["unity_list_tools", "unity_call", MANAGE_TOOLS_NAME]);

/**
 * The `core` profile, and the default: SKILL.md's golden path. State and
 * diagnosis first (get_status, doctor, editor_log — the last works while the
 * editor is frozen — and open_project, which the EDITOR_NOT_RUNNING and
 * EDITOR_EXITED hints name), the long-call controls (job, cancel), the
 * frozen-editor escape (manage_dialog), the compile loop (manage_script,
 * edit_script, apply_text_edits, find_in_file, read_console, manage_editor),
 * "verify the API before writing code" (reflect, run_command), "never guess
 * property names" plus the scene basics (get_object_data, manage_scene,
 * manage_gameobject, manage_transform, find_scene_objects), finding assets
 * (find_project_assets) and looking at the result (camera_capture). Together
 * with ALWAYS_ADVERTISED: 25 tools.
 */
export const CORE_TOOLS: readonly string[] = [
	"unity_get_status",
	"unity_doctor",
	"unity_editor_log",
	"unity_open_project",
	"unity_job",
	"unity_cancel",
	"unity_manage_editor",
	"unity_manage_dialog",
	"unity_read_console",
	"unity_manage_script",
	"unity_edit_script",
	"unity_apply_text_edits",
	"unity_find_in_file",
	"unity_reflect",
	"unity_run_command",
	"unity_get_object_data",
	"unity_manage_scene",
	"unity_manage_gameobject",
	"unity_manage_transform",
	"unity_find_scene_objects",
	"unity_find_project_assets",
	"unity_camera_capture",
];
const CORE_SET: ReadonlySet<string> = new Set(CORE_TOOLS);

export type Selector =
	| { kind: "all" }
	| { kind: "core" }
	| { kind: "tag"; value: string }
	| { kind: "tool"; value: string }
	/** A profile-string item: matches a tag OR a tool name. */
	| { kind: "any"; value: string };

export interface ParsedProfile {
	/** Normalized profile string, e.g. "full", "core" or "core,prefabs". */
	name: string;
	selectors: Selector[];
}

function keywordSelector(item: string): Selector | null {
	if (item === "full" || item === "all") return { kind: "all" };
	if (item === "core") return { kind: "core" };
	return null;
}

function selectorKey(selector: Selector): string {
	switch (selector.kind) {
		case "all": return "full";
		case "core": return "core";
		case "tag": return `tag:${selector.value}`;
		case "tool": return selector.value;
		case "any": return selector.value;
	}
}

function selectorLabel(selector: Selector): string {
	return selector.kind === "tag" ? selector.value : selectorKey(selector);
}

function normalizeTag(value: string): string {
	return value.trim().toLowerCase().replace(/^\/+|\/+$/g, "");
}

/** The profile a blank or unset UNITY_MCP_PROFILE stands for. */
export const DEFAULT_PROFILE = "core";

/** Parses UNITY_MCP_PROFILE. Blank/unset = core (DEFAULT_PROFILE); "full" advertises every tool. */
export function parseToolProfile(value: string | undefined): ParsedProfile {
	const items = (value ?? "")
		.split(",")
		.map((s) => s.trim().toLowerCase())
		.filter((s) => s.length > 0);
	if (items.length === 0) return { name: DEFAULT_PROFILE, selectors: [{ kind: "core" }] };
	const selectors: Selector[] = [];
	const seen = new Set<string>();
	for (const item of items) {
		const selector = keywordSelector(item) ?? { kind: "any" as const, value: normalizeTag(item) };
		const key = selectorKey(selector);
		if (seen.has(key)) continue;
		seen.add(key);
		selectors.push(selector);
	}
	return { name: selectors.map(selectorLabel).join(","), selectors };
}

export function selectorMatches(selector: Selector, name: string, tags: readonly string[]): boolean {
	switch (selector.kind) {
		case "all": return true;
		case "core": return CORE_SET.has(name);
		case "tag": return tagMatches([...tags], selector.value);
		case "tool": return name === selector.value;
		case "any": return name === canonicalUnityToolName(selector.value) || tagMatches([...tags], selector.value);
	}
}

/** Selectors from unity_manage_tools {tags, tools}. "core"/"full"/"all" work in either list. */
export function selectorsFromArgs(args: JsonObject): Selector[] {
	const list = (key: string): string[] => {
		const raw = args[key];
		const values = Array.isArray(raw) ? raw : typeof raw === "string" ? raw.split(",") : [];
		return values.filter((v): v is string => typeof v === "string").map((v) => v.trim()).filter((v) => v.length > 0);
	};
	const selectors: Selector[] = [];
	for (const tag of list("tags")) selectors.push(keywordSelector(tag.toLowerCase()) ?? { kind: "tag", value: normalizeTag(tag) });
	for (const tool of list("tools")) selectors.push(keywordSelector(tool.toLowerCase()) ?? { kind: "tool", value: canonicalUnityToolName(tool) });
	return selectors;
}

interface ProfileOp {
	op: "activate" | "deactivate";
	selector: Selector;
}

/**
 * The startup profile plus this session's activate/deactivate operations.
 * The LAST operation that matches a tool decides; with none, the profile does.
 */
export class ToolProfile {
	private ops: ProfileOp[] = [];

	constructor(readonly base: ParsedProfile) {}

	isAdvertised(name: string, tags: readonly string[]): boolean {
		if (ALWAYS_ADVERTISED.has(name)) return true;
		for (let i = this.ops.length - 1; i >= 0; i -= 1) {
			if (selectorMatches(this.ops[i].selector, name, tags)) return this.ops[i].op === "activate";
		}
		return this.base.selectors.some((s) => selectorMatches(s, name, tags));
	}

	apply(op: ProfileOp["op"], selectors: Selector[]): void {
		for (const selector of selectors) {
			const key = selectorKey(selector);
			this.ops = this.ops.filter((existing) => selectorKey(existing.selector) !== key);
			this.ops.push({ op, selector });
		}
	}

	reset(): void {
		this.ops = [];
	}

	/** "+prefabs", "-unity_manage_scene", … in the order they were applied. */
	get sessionChanges(): string[] {
		return this.ops.map((o) => `${o.op === "activate" ? "+" : "-"}${selectorLabel(o.selector)}`);
	}
}

export interface SurfaceTool {
	tool: Tool;
	tags: readonly string[];
}

/** tools/list: drop UNITY_MCP_DISABLED_TOOLS entries first (denylist wins), then apply the profile. */
export function advertisedTools(tools: readonly SurfaceTool[], profile: ToolProfile, disabled: ReadonlySet<string>): Tool[] {
	const concise = profile.base.name === DEFAULT_PROFILE;
	return tools
		.filter((t) => !isUnityToolDisabled(t.tool.name, disabled))
		.filter((t) => profile.isAdvertised(t.tool.name, t.tags))
		.map((t) => concise ? coreDescription(t.tool) : t.tool);
}

export interface ToolSurfaceDeps {
	profile: ToolProfile;
	disabled: ReadonlySet<string>;
	/** Every tool the server could advertise right now (local, passthrough, known Unity tools) with its tags. */
	catalog: () => SurfaceTool[];
	/** Sends notifications/tools/list_changed. */
	notifyListChanged: () => void;
}

export interface ToolSurface {
	/** unity_manage_tools handler. */
	manage(args: JsonObject): Promise<unknown>;
	/** Short summary for unity_get_status. */
	describe(): JsonObject;
	/** The advertised tools/list right now. */
	advertised(): Tool[];
}

const LIST_CHANGED_HINT =
	"Hosts that ignore notifications/tools/list_changed keep their old list: call any tool — advertised or not — through unity_call {tool, params}.";

export function createToolSurface(deps: ToolSurfaceDeps): ToolSurface {
	const advertised = () => advertisedTools(deps.catalog(), deps.profile, deps.disabled);

	const counts = () => {
		const all = deps.catalog().filter((t) => !isUnityToolDisabled(t.tool.name, deps.disabled));
		const shown = all.filter((t) => deps.profile.isAdvertised(t.tool.name, t.tags));
		const hidden = all.filter((t) => !deps.profile.isAdvertised(t.tool.name, t.tags));
		return { all, shown, hidden };
	};

	const describe = (): JsonObject => {
		const { shown, hidden } = counts();
		return {
			profile: deps.profile.base.name,
			...(deps.profile.sessionChanges.length > 0 && { sessionChanges: deps.profile.sessionChanges }),
			advertised: shown.length,
			hidden: hidden.length,
			...(hidden.length > 0 && { note: `Hidden tools are still callable via unity_call; ${MANAGE_TOOLS_NAME} {action:"activate", tags:[…]} advertises them.` }),
		};
	};

	const status = (): JsonObject => {
		const { shown, hidden } = counts();
		const hiddenByTag: Record<string, number> = {};
		for (const t of hidden) {
			const top = (t.tags[0] ?? "untagged").split("/")[0];
			hiddenByTag[top] = (hiddenByTag[top] ?? 0) + 1;
		}
		return {
			action: "status",
			...describe(),
			advertisedTools: shown.map((t) => t.tool.name).sort(),
			...(hidden.length > 0 && { hiddenByTag, hiddenTools: hidden.map((t) => t.tool.name).sort() }),
			...(deps.disabled.size > 0 && { disabledByEnv: [...deps.disabled].sort() }),
		};
	};

	const manage = async (args: JsonObject): Promise<unknown> => {
		const action = typeof args.action === "string" ? args.action.trim().toLowerCase() : "status";
		if (action === "status") return status();
		if (action !== "activate" && action !== "deactivate" && action !== "reset") {
			throw new Error(`Unknown action '${action}'. Use status | activate | deactivate | reset.`);
		}

		const before = advertised();
		const notes: string[] = [];
		let applied: string[] = [];
		if (action === "reset") {
			deps.profile.reset();
		} else {
			const selectors = selectorsFromArgs(args);
			if (selectors.length === 0) throw new Error(`${action} requires tags and/or tools (e.g. {tags:["prefabs","capture"]} or {tools:["manage_build"]}).`);
			const catalog = deps.catalog();
			for (const selector of selectors) {
				const matched = catalog.filter((t) => selectorMatches(selector, t.tool.name, t.tags));
				// Denylisted Unity tools never reach the catalog, so name them from the selector.
				const deniedByName = selector.kind === "tool" && isUnityToolDisabled(selector.value, deps.disabled);
				if (matched.length === 0 && !deniedByName) {
					notes.push(`'${selectorLabel(selector)}' matches no known tool yet (kept: it applies when such a tool appears, e.g. once Unity connects).`);
				}
				const blocked = [...new Set([
					...matched.filter((t) => isUnityToolDisabled(t.tool.name, deps.disabled)).map((t) => t.tool.name),
					...(deniedByName && selector.kind === "tool" ? [selector.value] : []),
				])];
				if (action === "activate" && blocked.length > 0) {
					notes.push(`Disabled by UNITY_MCP_DISABLED_TOOLS, so they stay hidden and refused: ${blocked.join(", ")}.`);
				}
				const pinned = matched.filter((t) => ALWAYS_ADVERTISED.has(t.tool.name)).map((t) => t.tool.name);
				if (action === "deactivate" && pinned.length > 0) {
					notes.push(`Always advertised (the way back to hidden tools): ${pinned.join(", ")}.`);
				}
			}
			deps.profile.apply(action, selectors);
			applied = selectors.map(selectorLabel);
		}
		const after = advertised();
		const changed = toolMetadataSignature(before) !== toolMetadataSignature(after);
		if (changed) deps.notifyListChanged();

		const beforeNames = new Set(before.map((t) => t.name));
		const afterNames = new Set(after.map((t) => t.name));
		const added = [...afterNames].filter((n) => !beforeNames.has(n)).sort();
		const removed = [...beforeNames].filter((n) => !afterNames.has(n)).sort();
		return {
			action,
			...(applied.length > 0 && { applied }),
			changed,
			listChangedSent: changed,
			...(added.length > 0 && { added }),
			...(removed.length > 0 && { removed }),
			...describe(),
			...(notes.length > 0 && { notes }),
			...(changed && { hint: LIST_CHANGED_HINT }),
		};
	};

	return { manage, describe, advertised };
}

/**
 * Fallback for processes without an MCP tool list (the out-of-band CLI, the
 * README generator): there is nothing to advertise, every tool is callable.
 */
export interface StaticManageOptions {
	/** Tags of the connected editor's tools, or null when they cannot be known (editor not connected). */
	unityTags?: () => Promise<string[] | null>;
}

export async function staticToolSurfaceManage(args: JsonObject, options: StaticManageOptions = {}): Promise<unknown> {
	const action = typeof args.action === "string" ? args.action : "status";
	const warnings: string[] = [];
	if (action === "activate" || action === "deactivate") {
		// Nothing is advertised here, so nothing changes — but a typo'd tag
		// must not be accepted silently either.
		const requested = selectorsFromArgs(args).filter((s): s is Extract<Selector, { kind: "tag" }> => s.kind === "tag").map((s) => s.value);
		if (requested.length > 0) {
			const unityTags = options.unityTags ? await options.unityTags().catch(() => null) : null;
			const known = [...new Set([...Object.values(LOCAL_TOOL_TAGS).flat(), ...(unityTags ?? [])])].sort();
			const unknown = requested.filter((tag) => !tagMatches(known, tag));
			if (unknown.length > 0) {
				warnings.push(
					`Unknown tag(s): ${unknown.join(", ")} — no ${unityTags ? "local or Unity" : "local"} tool carries them` +
					`${unityTags ? "" : " (the editor is not connected, so Unity tool tags could not be checked)"}. Known tags: ${known.join(", ")}.`,
				);
			}
		}
	}
	return {
		action,
		profile: "full",
		changed: false,
		note: "Tool profiles shape the tools/list of an MCP session (UNITY_MCP_PROFILE, unity_manage_tools in that session). This process has no advertised list: every tool is callable by name.",
		...(warnings.length > 0 && { warnings }),
	};
}

export const MANAGE_TOOLS_TOOL: Tool = {
	name: MANAGE_TOOLS_NAME,
	description:
		"Choose which unity-mcp tools your client's tool list ADVERTISES this session (token economy; nothing is ever made uncallable). The startup profile comes from UNITY_MCP_PROFILE: core (default; 25-tool golden path: status, doctor, editor_log, open_project, job, cancel, editor, dialog, console, scripts, text edits, find_in_file, reflect, run_command, object data, scene, gameobject, transform, find scene objects and project assets, camera capture + list_tools/call/manage_tools), full (every tool) or a comma list of core/full, tags and tool names. " +
		"Actions: status (current profile, advertised/hidden tools, hidden counts per tag), activate / deactivate (tags and/or tools; 'core' and 'full' work as tags), reset (back to the startup profile). A change that alters the advertised list emits notifications/tools/list_changed. Hidden tools stay callable via unity_call: find them with unity_list_tools {advertised:false} (one-line summaries), read their parameters with unity_list_tools {tools:[…], includeSchemas:true}. UNITY_MCP_DISABLED_TOOLS always wins.",
	inputSchema: {
		type: "object",
		properties: {
			action: { type: "string", enum: ["status", "activate", "deactivate", "reset"], description: "status (default) | activate | deactivate | reset." },
			tags: {
				type: "array",
				items: { type: "string" },
				description: "Tags to (de)activate, segment-aware ('scripts' covers 'scripts/eval'), e.g. [\"prefabs\",\"capture\",\"build\"]; also 'core' or 'full'. unity_list_tools {groupBy:\"tag\", compact:true} shows the live tag tree.",
			},
			tools: {
				type: "array",
				items: { type: "string" },
				description: "Tool names to (de)activate, bare or unity_-prefixed, e.g. [\"manage_build\",\"unity_run_tests\"].",
			},
		},
	},
};

// ─── Call routing ────────────────────────────────────────────

export const PIPELINE_TOOL_PREFIX = "pipeline:";
/** The local tool that fronts com.unity.pipeline; denylisting it hides every pipeline:* command too. */
export const PIPELINE_TOOL_NAME = "unity_pipeline";

export type CallRoute =
	| { kind: "invalid"; message: string }
	| { kind: "pipeline"; command: string }
	| { kind: "disabled"; tool: string }
	| { kind: "local"; tool: string }
	| { kind: "list_tools" }
	| { kind: "self" }
	/** A Unity Editor tool, by its bare (unprefixed) name. */
	| { kind: "unity"; tool: string };

/**
 * Where unity_call {tool} goes. Deliberately profile-blind: an unadvertised
 * tool routes exactly like an advertised one; only the denylist refuses.
 */
export function routeUnityCall(toolArg: unknown, ctx: { disabled: ReadonlySet<string>; isLocal: (name: string) => boolean }): CallRoute {
	if (typeof toolArg !== "string" || toolArg.trim().length === 0) {
		return { kind: "invalid", message: "unity_call requires a 'tool' string parameter. Use unity_list_tools to see available names." };
	}
	if (toolArg.startsWith(PIPELINE_TOOL_PREFIX)) {
		// The denylist first: disabling unity_pipeline must also close this
		// side door, or pipeline:* commands stay reachable through unity_call.
		if (isUnityToolDisabled(PIPELINE_TOOL_NAME, ctx.disabled)) return { kind: "disabled", tool: PIPELINE_TOOL_NAME };
		return { kind: "pipeline", command: toolArg.slice(PIPELINE_TOOL_PREFIX.length).trim() };
	}
	const canonical = canonicalUnityToolName(toolArg);
	if (isUnityToolDisabled(canonical, ctx.disabled)) return { kind: "disabled", tool: canonical };
	if (ctx.isLocal(canonical)) return { kind: "local", tool: canonical };
	if (canonical === "unity_list_tools") return { kind: "list_tools" };
	if (canonical === "unity_call") return { kind: "self" };
	return { kind: "unity", tool: canonical.slice(UNITY_TOOL_PREFIX.length) };
}

/**
 * The editor answers UNKNOWN_TOOL knowing only its own tools; this server's
 * local tools are added to `candidates` ({tool, source:"local"}) when the
 * requested name is one of their '_' segments or part of their name
 * (status → unity_get_status). Other results pass through unchanged.
 */
export function withLocalToolCandidates(result: unknown, requested: string, localNames: Iterable<string>): unknown {
	if (!result || typeof result !== "object" || Array.isArray(result)) return result;
	const r = result as Record<string, unknown>;
	if (r.code !== "UNKNOWN_TOOL") return result;
	const wanted = requested.trim().toLowerCase().replace(/^unity_/, "");
	if (wanted.length < 3) return result;
	const local = [...localNames].filter((name) => {
		const bare = name.toLowerCase().replace(/^unity_/, "");
		return bare.split("_").includes(wanted) || bare.includes(wanted);
	}).sort();
	if (local.length === 0) return result;
	const existing = Array.isArray(r.candidates) ? r.candidates : [];
	return { ...r, candidates: [...existing, ...local.slice(0, 5).map((tool) => ({ tool, source: "local" }))] };
}
