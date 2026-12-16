// tool-catalog — pure filtering, paging, shaping and grouping of the tool
// list served by unity_list_tools. No I/O: the server feeds it the merged
// local + Unity entries, the README generator feeds it static metadata.

import { canonicalUnityToolName } from "./disabled-tools.js";
import { EXPERIMENTAL_TOOLS } from "./tool-stability.js";

export interface CatalogEntry {
	name: string;
	source: "local" | "unity" | "pipeline";
	/** The short description tools/list advertises (without the details pointer). */
	description?: string;
	/** Reference text kept out of tools/list; full descriptions append it (fullToolDescription). */
	details?: string;
	/** Hierarchical, lowercase, "/"-separated tags such as "scripts/eval". */
	tags?: string[];
	inputSchema?: unknown;
	annotations?: unknown;
	/** False when the session's tool profile keeps it out of tools/list (still callable via unity_call). */
	advertised?: boolean;
}

/** How much of each tool description a listing carries. */
export type DescriptionDetail = "summary" | "full";

export interface CatalogQuery {
	/** Exact tool names: bare, unity_-prefixed or pipeline:<command>, case-insensitive. */
	tools?: string[];
	/** Search names, actions, tags and descriptions with normalized words. */
	query?: string;
	/** Segment-aware tag prefix filter (see tagMatches). */
	tag?: string;
	/** Drop descriptions: {name, source, tags} only. */
	compact?: boolean;
	/** "summary": each description's first sentence (see summarizeToolDescription). "full" (the default here): the whole text. */
	descriptions?: DescriptionDetail;
	/** Add inputSchema / annotations to every tool. */
	includeSchemas?: boolean;
	groupBy?: "tag" | "source";
	offset?: number;
	limit?: number;
	/** true: only tools in the client's advertised list; false: only the hidden ones. */
	advertised?: boolean;
}

export interface ShapedTool {
	name: string;
	source: CatalogEntry["source"];
	tags?: string[];
	description?: string;
	inputSchema?: unknown;
	annotations?: unknown;
	advertised?: false;
	/** Set only on experimental tools, and only where the listing carries whole descriptions. */
	stability?: "experimental";
	matchingActions?: ActionHelp[];
	moreMatchingActions?: number;
}

interface ActionHelp {
	action: string;
	callTemplate: Record<string, unknown>;
	parameters: string[];
	/** Present for actions with a documented, complete required-argument contract. */
	required?: string[];
	parameterSchemas?: Record<string, unknown>;
}

export interface TagGroup {
	tag: string;
	/** Distinct tools in this node and every node below it. */
	count: number;
	tools: ShapedTool[];
	children: TagGroup[];
}

export interface SourceGroup {
	source: CatalogEntry["source"];
	count: number;
	tools: ShapedTool[];
}

export interface CatalogResult {
	/** Tools on this page. */
	count: number;
	/** Tools matching the filters before paging. */
	total: number;
	offset: number;
	limit: number | null;
	tools?: ShapedTool[];
	groups?: TagGroup[] | SourceGroup[];
	/** Requested `tools` names that are no tool; an action name says which tool has it. */
	notFound?: NotFoundTool[];
	unresolved?: string[];
}

export interface NotFoundTool {
	name: string;
	/** Tools that take this name as an `action` (get_state → unity_manage_editor). */
	actionOf?: string[];
	/** How to call it, e.g. unity_manage_editor {action:"get_state"}. */
	call?: string;
	didYouMean?: string[];
}

/** Static tags for the tools implemented in the TypeScript server. */
export const LOCAL_TOOL_TAGS: Record<string, string[]> = {
	unity_preview_asset: ["capture"],
	unity_asset_transaction: ["assets"],
	unity_manage_dialog: ["editor"],
	unity_get_status: ["setup"],
	unity_doctor: ["setup"],
	unity_install_package: ["setup"],
	unity_open_project: ["setup"],
	unity_observe_editor_exit: ["setup"],
	unity_list_editors: ["setup"],
	unity_cli: ["setup"],
	unity_focus_editor: ["setup"],
	unity_docs: ["docs"],
	unity_list_players: ["player"],
	unity_player_firewall: ["player", "diagnostics"],
	unity_player_command: ["player"],
	unity_player_journey: ["player", "testing"],
	unity_play_agent: ["player", "testing", "simulation"],
	unity_replay: ["player", "diagnostics", "testing"],
	unity_workflow: ["control", "testing"],
	unity_change_review: ["project", "assets", "workflow"],
	unity_recommend: ["control","docs"],
	unity_build_matrix: ["build","testing"],
	unity_soak: ["player", "testing", "multiplayer", "accessibility"],
	unity_quest_graph: ["testing", "level-design", "accessibility"],
	unity_save_lab: ["testing", "player"],
	unity_economy: ["testing", "simulation"],
	unity_gameplay_scenario: ["player", "testing"],
	unity_multiplayer_scenario: ["player", "testing", "multiplayer"],
	unity_explore: ["player", "testing", "ui"],
	unity_game_explorer: ["player", "testing", "simulation"],
	unity_project_context: ["assets", "diagnostics", "scripting"],
	unity_blender: ["assets", "animation", "authoring"],
	unity_editor_peers: ["multiplayer", "testing", "editor"],
	unity_activity_history: ["diagnostics", "workflow"],
	unity_asset_provider: ["assets", "authoring"],
	unity_debug_session: ["editor", "diagnostics"],
	unity_network_simulation: ["player", "testing", "multiplayer"],
	unity_balance: ["testing", "simulation"],
	unity_android_device: ["player", "testing", "android"],
	unity_runtime_inspect: ["player", "diagnostics"],
	unity_playtest_lab: ["player", "testing"],
	unity_bisect: ["testing", "diagnostics"],
	unity_investigate: ["player", "testing", "diagnostics"],
	unity_semantic_diff: ["assets", "diagnostics"],
	unity_semantic_merge: ["assets", "diagnostics"],
	unity_regression_test: ["testing"],
	unity_upgrade_rehearsal: ["setup", "testing"],
	unity_flight_recorder: ["player", "diagnostics", "testing"],
	unity_project_memory: ["assets", "diagnostics", "testing"],
	unity_demonstration: ["player", "testing"],
	unity_design_import: ["ui/ugui", "assets"],
	unity_performance_regression: ["profiling", "testing"],
	unity_pixel_history: ["profiling", "rendering"],
	unity_quality_audit: ["assets", "testing", "diagnostics"],
	unity_profile_player: ["player", "profiling"],
	unity_cancel: ["control"],
	unity_list_tools: ["control"],
	unity_call: ["control"],
	unity_job: ["control"],
	unity_manage_tools: ["control"],
	unity_editor_log: ["observability"],
	unity_pipeline: ["pipeline"],
};

export function tagsForLocalTool(name: string): string[] {
	return LOCAL_TOOL_TAGS[name] ?? [];
}

function normalizeTag(tag: string): string {
	return tag.trim().toLowerCase().replace(/^\/+|\/+$/g, "");
}

/**
 * Segment-aware prefix match: "assets" matches "assets" and "assets/import"
 * but not "assetsx". An empty wanted tag matches everything.
 */
export function tagMatches(tags: string[] | undefined, wanted: string): boolean {
	const want = normalizeTag(wanted);
	if (want === "") return true;
	if (!tags) return false;
	return tags.some((raw) => {
		const tag = normalizeTag(raw);
		return tag === want || tag.startsWith(`${want}/`);
	});
}

function compareStrings(a: string, b: string): number {
	return a < b ? -1 : a > b ? 1 : 0;
}

/**
 * Where an advertised description sends an agent for the rest. tools/list
 * carries it in place of a tool's details (advertisedDescription).
 */
export function detailsPointer(name: string): string {
	const bare = name.replace(/^unity_/, "");
	const key = canonicalUnityToolName(bare) === name && !bare.startsWith("pipeline:") ? bare : name;
	return `See unity_list_tools ${JSON.stringify({ tools: [key] })}.`;
}

/** A description as tools/list advertises it: the short form, then the details pointer when the tool has details. */
export function advertisedDescription(name: string, description: string | undefined, details: string | undefined): string | undefined {
	if (!details) return description;
	const text = (description ?? "").trimEnd();
	return text ? `${text} ${detailsPointer(name)}` : detailsPointer(name);
}

/** A tool's whole text: the description, then its details as a paragraph of their own. */
export function fullToolDescription(description: string | undefined, details: string | undefined): string | undefined {
	if (!details) return description;
	return description ? `${description}\n\n${details}` : details;
}

function searchWords(value: string): string[] {
	return value.replace(/([a-z0-9])([A-Z])/g, "$1 $2").toLowerCase().match(/[a-z0-9+#]+/g) ?? [];
}

const filler = new Set(["a", "an", "the", "of", "for", "to", "how", "do", "i", "can", "which", "please"]);
const intentAliases = new Map([
	["screenshot", "capture"], ["screenshots", "capture"], ["usage", "references"], ["usages", "references"],
	["referrers", "references"], ["impact", "references"], ["compile", "compilation"], ["tests", "test"],
]);

function termScore(term: string, words: string[]): number {
	if (words.includes(term)) return 3;
	if (words.some((w) => w.startsWith(term))) return 2;
	const alias = intentAliases.get(term);
	return alias && words.includes(alias) ? 1 : 0;
}

/** Contracts for common actions whose conditional requirements aren't expressible in their shared schema. */
const contracts: Record<string, Record<string, Record<string, unknown>>> = {
	unity_manage_scene: { get_hierarchy: {} },
	unity_manage_profiler: { status: {} },
	unity_analyze_profiler: { top_markers: {} },
	unity_ui_interact: { find_elements: {} },
	unity_change_review: {
		start: {}, review: { checkpoint: "<checkpoint ID>" }, close: { checkpoint: "<checkpoint ID>" },
		preview: { checkpoint: "<checkpoint ID>", paths: ["<changed file>"] },
		rollback: { checkpoint: "<checkpoint ID>", paths: ["<changed file>"], approve: "<preview approve>" },
	},
	unity_workflow: {
		claim: { owner: "<owner>" }, release: { token: "<claim token>" },
		preview: { steps: [{ name: "inspect", tool: "manage_editor", params: { action: "get_state" } }] },
		run: { steps: ["<reviewed step>"], token: "<claim token>", revision: "<current revision>", planHash: "<preview planHash>" },
		resume: { steps: ["<reviewed step>"], token: "<claim token>", revision: "<current revision>", planHash: "<preview planHash>" },
	},
	unity_activity_history: {
		configure: { budget: { maxMs: 2000, maxBytes: 8192 } }, baseline: {}, compare: {},
	},
	unity_project_context: {
		search: { query: "<symbol, GUID or literal>" }, references: { path: "<indexed file>" },
		history: { path: "<project file>" }, watch: {}, status: {}, stop: {}, refresh: {},
	},
	unity_multiplayer_playmode: {
		status: {}, list: {}, inspect: { path: "<scenario asset>" },
		create: { path: "<new scenario asset>", clients: 1 }, start: { path: "<scenario asset>" },
	},
	unity_editor_peers: {
		list: {}, call: { pid: "<Editor PID>", session: "<Play session>", command: "<advertised command>" },
	},
	unity_project_memory: {
		visual_search: { query: "<appearance>", visual: { folder: "Assets" } },
		standard: { standard: { op: "check" } },
		plan_checks: { sources: ["<changed project path>"] }, context: { target: "<path, GUID or memory ID>" },
		impacted_by: { target: "<path or GUID>" }, search: { query: "<terms>" }, refresh: {},
	},
	unity_studio_review: {
		contrast: { target: "Assets/UI" },
		inspect: {}, history: {}, prepare: { alternatives: ["<proposed alternative>"] },
		accept: { reviewId: "<review ID>", confirm: true }, revert: { reviewId: "<review ID>", confirm: true },
		reject: { reviewId: "<review ID>", confirm: true }, close: { reviewId: "<review ID>", confirm: true },
	},
	unity_model_revision: {
		preview: { target: "<scene model>", sourceAsset: "<staged export>" },
		apply: { target: "<scene model>", sourceAsset: "<staged export>", expectedPlanHash: "<preview planHash>" },
	},
	unity_design_sync: {
		preview_sprites: { design: { layers: ["<layer>"], rasters: ["<raster>"] }, spriteFolder: "Assets/<existing folder>" },
		apply_sprites: { design: { layers: ["<layer>"], rasters: ["<raster>"] }, spriteFolder: "Assets/<existing folder>", expectedPlanHash: "<preview_sprites planHash>" },
		preview: { target: { globalId: "<panel ID>" }, design: { layers: ["<layer>"] } },
		apply: { target: { globalId: "<panel ID>" }, design: { layers: ["<layer>"] }, expectedPlanHash: "<preview planHash>" },
	},
	unity_trace_writes: {
		sites: { ownerType: "<type>", member: "<field>" }, start: { member: "<field>" }, status: {},
		read: { traceId: "<trace ID>" }, stop: { traceId: "<trace ID>" }, clear: { traceId: "<trace ID>" },
	},
	unity_navigation: {
		agents: {}, route: { start: "<world position>", end: "<world position>" },
		preview_surface: { instanceId: "<root ID>", assetPath: "<new bake asset>" },
		apply_surface: { instanceId: "<root ID>", assetPath: "<new bake asset>", expectedPlanHash: "<preview_surface planHash>" },
		preview_link: { instanceId: "<anchor ID>", start: "<world position>", end: "<world position>" },
		apply_link: { instanceId: "<anchor ID>", start: "<world position>", end: "<world position>", expectedPlanHash: "<preview_link planHash>" },
	},
	unity_manage_input_actions: {
		query: { path: "<inputactions asset>" }, validate: { path: "<inputactions asset>" },
		preview: { path: "<inputactions asset>", edits: ["<edit>"] },
		apply: { path: "<inputactions asset>", edits: ["<edit>"], expectedPlanHash: "<preview planHash>" },
	},
	unity_audio_engineering: {
		audit_scene: {}, analyze_clip: { assetPath: "<clip asset>" }, inspect_mixer: { assetPath: "<mixer asset>" },
		create_mixer: { assetPath: "<new mixer asset>" },
		add_group: { assetPath: "<mixer asset>", groupName: "<parent group>", newGroupName: "<new group>" },
		route_source: { assetPath: "<mixer asset>", groupName: "<group>", target: "<AudioSource>" },
	},
	unity_asset_migrate: {
		preview: { target: "<scene model>", sourceAsset: "<donor asset>" },
		apply: { target: "<scene model>", sourceAsset: "<donor asset>", expectedPlanHash: "<preview planHash>" },
	},
	unity_manage_prefab: { status: { target: "<instance>" }, apply: { target: "<instance>" }, revert: { target: "<instance>" } },
	unity_manage_build: { build_status: {}, build: { outputPath: "<outputPath>" }, set_scenes: { scenes: ["<scene path>"] }, get_settings: {}, get_scenes: {} },
	unity_manage_addressables: { build_status: {}, set_address: { asset: "<asset path or GUID>", address: "<address>" }, create_group: { group: "<group>" } },
	unity_manage_asset: { get_info: { path: "<asset path>" }, get_dependencies: { path: "<asset path>" }, move: { path: "<asset path>", destination: "<destination path>" }, copy: { path: "<asset path>", destination: "<destination path>" } },
	unity_manage_editor: { get_state: {} },
};

// An example selector is one option. A uGUI handle or a screen point is valid too.
const pointParameters = new Set(["target", "element", "x", "y", "space"]);
const actionKeywords = new Map([
	["unity_change_review.rollback", ["restore", "revert", "undo"]],
	["unity_workflow.resume", ["recover", "recovery", "interrupted"]],
	["unity_activity_history.configure", ["response", "budget", "budgets"]],
	["unity_project_memory.plan_checks", ["coverage", "opencover"]],
	["unity_manage_input_actions.preview", ["inputactions", "rebind", "binding", "bindings", "composite", "controls"]],
	["unity_manage_input_actions.validate", ["collision", "collisions", "conflict", "conflicts", "binding", "bindings"]],
	["unity_navigation.preview_surface", ["navmesh", "bake", "colliders"]],
	["unity_navigation.preview_link", ["navmesh", "link"]],
	["unity_navigation.route", ["navmesh", "path", "pathfinding"]],
	["unity_ui_interact.click", ["button", "press"]],
	["unity_manage_prefab.status", ["override", "overrides"]],
	["unity_manage_prefab.apply", ["override", "overrides"]],
	["unity_manage_prefab.revert", ["override", "overrides"]],
]);

// Match the entire phrase so generic searches like "code" and "tests"
// still prefer tools named for that task.
const actionPhrases = new Map([
	["unity_project_memory.plan_checks", ["code coverage", "test coverage", "changed lines"]],
	["unity_navigation.preview_link", ["one way link", "one way navmesh link"]],
]);

// Exact, short discovery requests. A plain "profil" used to put rendering
// profiles ahead of the actual profiler. Never synthesize absent tools or
// actions, and leave compound searches such as "code coverage" untouched.
const intents = new Map<string, readonly string[]>([
	["hierarchy", ["unity_manage_scene.get_hierarchy", "unity_find_scene_objects"]],
	["scene hierarchy", ["unity_manage_scene.get_hierarchy", "unity_find_scene_objects"]],
	["ui", ["unity_ui_interact.find_elements", "unity_manage_ugui", "unity_manage_uitk"]],
	["inspect", ["unity_get_object_data", "unity_reflect", "unity_find_scene_objects"]],
	["inspect object", ["unity_get_object_data", "unity_reflect"]],
	["execute", ["unity_run_command.run"]],
	["execute code", ["unity_run_command.run"]],
	["run code", ["unity_run_command.run"]],
	["code", ["unity_run_command.run"]],
	...["profil", "profile", "profiler", "profiling"].map(term =>
		[term, ["unity_manage_profiler.status", "unity_analyze_profiler.top_markers"]] as const),
]);

export function discoveryIntent(terms: readonly string[], name: string) {
	const options = intents.get(terms.join(" "));
	const index = options?.findIndex(key => key.split(".")[0] === name) ?? -1;
	if (!options || index < 0) return undefined;
	return { rank: index, action: options[index].split(".")[1] };
}

function actionHelp(entry: CatalogEntry, action: string, schemas: boolean): ActionHelp {
	const schema = entry.inputSchema as { properties?: Record<string, { description?: string }>; required?: string[] } | undefined;
	const toolContracts = Object.hasOwn(contracts, entry.name) ? contracts[entry.name] : undefined;
	const contract = toolContracts && Object.hasOwn(toolContracts, action) ? toolContracts[action] : undefined;
	const callTemplate: Record<string, unknown> = { action, ...contract };
	if (entry.name === "unity_run_command" && action === "run" && schema?.properties?.code) {
		// codePath is a valid alternative, so this is an example, not a required field.
		callTemplate.code = "return Application.isPlaying;";
	}
	const point = entry.name === "unity_ui_interact" && (action === "click" || action === "hit_test");
	if (point && schema?.properties?.element) callTemplate.element = "<element selector>";
	const parameterSchemas: Record<string, unknown> = {};
	const escaped = action.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
	const label = new RegExp(`(?:^|[.!?]\\s+)(?:[\\w]+(?:\\s*\\([^)]*\\))?\\s*[/,]\\s*)*${escaped}(?=\\s*(?:[:(/,]|$))`, "i");
	for (const [key, property] of Object.entries(schema?.properties ?? {})) {
		if (key === "action") continue;
		const required = schema?.required?.includes(key);
		if (required && !Object.hasOwn(callTemplate, key)) callTemplate[key] = `<${key}>`;
		if (required || Object.hasOwn(callTemplate, key) || (point && pointParameters.has(key)) || label.test(property?.description ?? "")) parameterSchemas[key] = property;
	}
	const parameters = Object.keys(parameterSchemas);
	return { action, callTemplate, parameters, ...(contract && { required: Object.keys(callTemplate) }), ...(schemas && { parameterSchemas }) };
}

function evaluateSearch(entry: CatalogEntry, query: string, terms: string[]) {
	const name = searchWords(entry.name).filter((w) => w !== "unity");
	const tags = searchWords((entry.tags ?? []).join(" "));
	const text = fullToolDescription(entry.description, entry.details) ?? "";
	const body = searchWords(text);
	const allActions = actionsOf(entry);
	const intent = discoveryIntent(terms, entry.name);
	if (intent && (!intent.action || allActions.includes(intent.action))) {
		// Prefer a direct route over unrelated exact actions such as asset_pipeline.inspect.
		const score = 240 - intent.rank;
		return { score, actions: intent.action ? [{ action: intent.action, score, exact: false }] : [] };
	}
	const matches = allActions.map((action) => {
		const words = searchWords(action);
		const key = entry.name + "." + action;
		const keywords = actionKeywords.get(key);
		const phrase = actionPhrases.get(key)?.includes(terms.join(" "));
		const scores = terms.map((term) => termScore(term, words) || (phrase || keywords?.includes(term) ? 1 : 0));
		const relevant = scores.some((n) => n > 0) && terms.every((term, i) => scores[i] || termScore(term, name) || termScore(term, tags));
		const exact = words.length === terms.length && words.every((word) => terms.includes(word));
		return { action, exact, score: relevant ? (exact ? 200 : 80) + scores.reduce((a, b) => a + b, 0) : 0 };
	}).filter((x) => x.score).sort((a, b) => b.score - a.score || compareStrings(a.action, b.action));
	const actions = matches[0]?.exact ? matches.filter((match) => match.exact) : matches;
	const scores = terms.map((term) => Math.max(termScore(term, name) * 8, termScore(term, tags) * 4));
	// Reference descriptions can be several pages long. Co-occurrence of
	// disconnected common words in that text is not an intent match.
	const bodyText = " " + body.join(" ") + " ";
	const phraseMatch = terms.length > 1 && (bodyText.includes(" " + terms.join(" ") + " ") ||
		(terms.length === 2 && bodyText.includes(` ${terms[1]} ${terms[0]} `)));
	const phrase = terms.length === 1 ? termScore(terms[0], body) : phraseMatch ? 2 : 0;
	const literal = [entry.name, text, ...(entry.tags ?? [])].some((s) => s.toLowerCase().includes(query));
	const score = Math.max(actions[0]?.score ?? 0, terms.length && scores.every(Boolean) ? scores.reduce((a, b) => a + b, 0) : 0, phrase, literal ? 1 : 0);
	return { score, actions };
}

export const SUMMARY_MAX_CHARS = 31;
export const LIST_TOOLS_SUMMARY = "List visible and hidden tools.";

function singleSpaced(description: string): string {
	return description.replace(/\s+/g, " ").trim();
}

/** The first sentence of a tool description, capped at SUMMARY_MAX_CHARS. */
export function summarizeToolDescription(description: string): string {
	const text = singleSpaced(description);
	// A sentence ends at ". " / "! " / "? " (not inside "e.g. " or a dotted name).
	const end = /(?<!\be\.g|\bi\.e|\betc|\bvs)[.!?](?=\s+[A-Z(\["'`])/.exec(text);
	let summary = end ? text.slice(0, end.index + 1) : text;
	if (summary.length > SUMMARY_MAX_CHARS) {
		const prefix = summary.slice(0, SUMMARY_MAX_CHARS - 1);
		const space = prefix.lastIndexOf(" ");
		const cut = space > SUMMARY_MAX_CHARS / 2 && summary[SUMMARY_MAX_CHARS - 1] !== " " ? prefix.slice(0, space) : prefix;
		summary = cut.trimEnd() + "…";
	}
	return summary;
}

/** Whether the summary of a description leaves text out (a one-sentence description is its own summary). */
export function summaryOmitsText(description: string | undefined): boolean {
	return description !== undefined && summarizeToolDescription(description) !== singleSpaced(description);
}

function shapeEntry(entry: CatalogEntry, q: CatalogQuery): ShapedTool {
	const tags = (entry.tags ?? []).map(normalizeTag).filter((tag) => tag !== "");
	const shaped: ShapedTool = { name: entry.name, source: entry.source };
	if (tags.length > 0) shaped.tags = tags;
	if (entry.advertised === false) shaped.advertised = false;
	if (!q.compact && entry.description !== undefined) {
		shaped.description = q.descriptions === "summary" ? summarizeToolDescription(entry.description) : fullToolDescription(entry.description, entry.details);
	}
	if (!q.compact && q.descriptions !== "summary" && EXPERIMENTAL_TOOLS.has(entry.name)) shaped.stability = "experimental";
	if (q.includeSchemas) {
		if (entry.inputSchema !== undefined) shaped.inputSchema = entry.inputSchema;
		if (entry.annotations !== undefined) shaped.annotations = entry.annotations;
	}
	return shaped;
}

function toNonNegativeInt(value: number | undefined): number | null {
	if (value === undefined || value === null || !Number.isFinite(value)) return null;
	return Math.max(0, Math.floor(value));
}

interface TagNode {
	tag: string;
	tools: ShapedTool[];
	names: Set<string>;
	children: Map<string, TagNode>;
}

function groupByTag(tools: ShapedTool[]): TagGroup[] {
	const roots = new Map<string, TagNode>();
	const node = (parent: Map<string, TagNode>, tag: string): TagNode => {
		let existing = parent.get(tag);
		if (!existing) {
			existing = { tag, tools: [], names: new Set(), children: new Map() };
			parent.set(tag, existing);
		}
		return existing;
	};

	for (const tool of tools) {
		const tags = tool.tags && tool.tags.length > 0 ? tool.tags : [""];
		for (const tag of tags) {
			// Walk (and create) the path "a" → "a/b" → "a/b/c", marking the
			// tool as present on every node so subtree counts are distinct.
			const segments = tag === "" ? [""] : tag.split("/");
			let level = roots;
			let current: TagNode | null = null;
			let pathSoFar = "";
			for (const segment of segments) {
				pathSoFar = pathSoFar === "" ? segment : `${pathSoFar}/${segment}`;
				current = node(level, pathSoFar);
				current.names.add(tool.name);
				level = current.children;
			}
			if (current && !current.tools.some((t) => t.name === tool.name)) current.tools.push(tool);
		}
	}

	const finish = (level: Map<string, TagNode>): TagGroup[] =>
		[...level.values()]
			.sort((a, b) => compareStrings(a.tag, b.tag))
			.map((n) => ({
				tag: n.tag,
				count: n.names.size,
				tools: n.tools,
				children: finish(n.children),
			}));
	return finish(roots);
}

const SOURCE_ORDER: CatalogEntry["source"][] = ["local", "unity", "pipeline"];

function groupBySource(tools: ShapedTool[]): SourceGroup[] {
	return SOURCE_ORDER.map((source) => {
		const members = tools.filter((t) => t.source === source);
		return { source, count: members.length, tools: members };
	}).filter((group) => group.count > 0);
}

/**
 * Filter → rank (ties by name) → page the flat list → shape → group. Paging happens
 * before grouping so successive offsets yield disjoint, deterministic pages.
 */
export function queryCatalog(entries: CatalogEntry[], q: CatalogQuery = {}, available = { editor: true, pipeline: true }): CatalogResult {
	const query = (q.query ?? "").trim().toLowerCase();
	const tag = (q.tag ?? "").trim();
	const wanted = q.tools && q.tools.length > 0 ? new Map(q.tools.map((n) => [canonicalCatalogName(n), n])) : null;
	const words = searchWords(q.query ?? "");
	const keywords = words.filter((w) => !filler.has(w));
	const terms = keywords.length ? keywords : words;

	const filtered = entries
		.filter((entry) => (wanted === null ? true : wanted.has(entry.name.toLowerCase())))
		.filter((entry) => (tag === "" ? true : tagMatches(entry.tags, tag)))
		.filter((entry) => (q.advertised === undefined ? true : (entry.advertised !== false) === q.advertised))
		.map((entry) => ({ entry, ...(query ? evaluateSearch(entry, query, terms) : { score: 1, actions: [] }) }))
		.filter((match) => match.score > 0)
		.sort((a, b) => b.score - a.score || compareStrings(a.entry.name, b.entry.name));

	const offset = toNonNegativeInt(q.offset) ?? 0;
	const rawLimit = toNonNegativeInt(q.limit);
	const limit = rawLimit !== null && rawLimit > 0 ? rawLimit : null;
	const page = limit === null ? filtered.slice(offset) : filtered.slice(offset, offset + limit);
	const tools = page.map(({ entry, actions }) => {
		const tool = shapeEntry(entry, q);
		if (actions.length) {
			tool.matchingActions = actions.slice(0, 3).map(({ action }) => actionHelp(entry, action, q.includeSchemas === true));
			if (actions.length > 3) tool.moreMatchingActions = actions.length - 3;
		}
		return tool;
	});

	const result: CatalogResult = {
		count: tools.length,
		total: filtered.length,
		offset,
		limit,
	};
	if (q.groupBy === "tag") result.groups = groupByTag(tools);
	else if (q.groupBy === "source") result.groups = groupBySource(tools);
	else result.tools = tools;
	if (wanted) {
		const known = new Set(entries.map((e) => e.name.toLowerCase()));
		for (const [canonical, raw] of wanted) {
			if (known.has(canonical)) continue;
			if (!(canonical.startsWith(PIPELINE_PREFIX) ? available.pipeline : available.editor)) (result.unresolved ??= []).push(raw);
			else (result.notFound ??= []).push(explainMissingTool(raw, entries));
		}
	}
	return result;
}

/** Every tool on a page, flat or grouped. A tool with several tags appears once per tag group. */
export function listedTools(page: CatalogResult): ShapedTool[] {
	if (page.tools) return page.tools;
	const walk = (group: TagGroup | SourceGroup): ShapedTool[] =>
		"children" in group ? [...group.tools, ...group.children.flatMap(walk)] : group.tools;
	return (page.groups ?? []).flatMap(walk);
}

// ─── Exact names ─────────────────────────────────────────────

const PIPELINE_PREFIX = "pipeline:";

/** Catalog key of a requested name: pipeline:<command> as is, anything else unity_-prefixed; lower case. */
export function canonicalCatalogName(name: string): string {
	const trimmed = name.trim().toLowerCase();
	return trimmed.startsWith(PIPELINE_PREFIX) ? `${PIPELINE_PREFIX}${trimmed.slice(PIPELINE_PREFIX.length).trim()}` : canonicalUnityToolName(trimmed);
}

function editDistance(a: string, b: string): number {
	const row = Array.from({ length: b.length + 1 }, (_, i) => i);
	for (let i = 1; i <= a.length; i += 1) {
		let diagonal = row[0];
		row[0] = i;
		for (let j = 1; j <= b.length; j += 1) {
			const above = row[j];
			row[j] = Math.min(row[j] + 1, row[j - 1] + 1, diagonal + (a[i - 1] === b[j - 1] ? 0 : 1));
			diagonal = above;
		}
	}
	return row[b.length];
}

function closest(word: string, candidates: string[], maxDistance: number, max = 3): string[] {
	return candidates
		.map((c) => ({ c, d: editDistance(word, c.toLowerCase()) }))
		.filter((x) => x.d <= maxDistance)
		.sort((a, b) => a.d - b.d || compareStrings(a.c, b.c))
		.slice(0, max)
		.map((x) => x.c);
}

function actionsOf(entry: CatalogEntry): string[] {
	const schema = entry.inputSchema as { properties?: { action?: { enum?: unknown } } } | undefined;
	const values = schema?.properties?.action?.enum;
	return Array.isArray(values) ? values.filter((v): v is string => typeof v === "string") : [];
}

/**
 * Why a requested name is no tool. Agents often ask for an action as if it
 * were a tool (get_state, build_status): say whose action it is and how to
 * call it; otherwise suggest close tool names.
 */
function explainMissingTool(raw: string, entries: CatalogEntry[]): NotFoundTool {
	const bare = raw.trim().replace(/^unity_/i, "").toLowerCase();
	const owners = entries.filter((e) => actionsOf(e).some((a) => a.toLowerCase() === bare)).map((e) => e.name).sort(compareStrings);
	if (owners.length > 0) {
		return { name: raw, actionOf: owners, call: `${owners[0]} {action:"${bare}"}` };
	}
	const names = entries.map((e) => e.name);
	const suggestions = closest(canonicalCatalogName(raw), names, 3);
	return { name: raw, ...(suggestions.length > 0 && { didYouMean: suggestions }) };
}

// ─── unity_list_tools arguments ──────────────────────────────

type ArgKind = "boolean" | "string" | "number" | "names" | readonly string[];

/** Every parameter unity_list_tools takes. */
const LIST_TOOLS_ARGS: Readonly<Record<string, ArgKind>> = {
	includeSchemas: "boolean",
	descriptions: ["summary", "full"],
	tools: "names",
	names: "names",
	filter: "string",
	query: "string",
	tag: "string",
	compact: "boolean",
	groupBy: ["tag", "source"],
	offset: "number",
	limit: "number",
	includePipeline: "boolean",
	advertised: "boolean",
};
/** Words callers reach for, mapped to the parameter that does it. */
const LIST_TOOLS_SYNONYMS: Readonly<Record<string, string>> = {
	name: "tools", tool: "tools", toolnames: "tools", only: "tools", include: "tools",
	search: "filter", text: "filter", match: "filter", tags: "tag",
	schemas: "includeSchemas", schema: "includeSchemas", withschemas: "includeSchemas", full: "includeSchemas",
	summaries: "descriptions", summary: "descriptions", detail: "descriptions", verbose: "descriptions",
	pipeline: "includePipeline", skip: "offset", page: "offset", max: "limit", count: "limit", group: "groupBy",
};

export interface ListToolsArgs {
	includeSchemas?: boolean;
	/** Absent: the caller did not say (see defaultDescriptions). Never set beside compact:true. */
	descriptions?: DescriptionDetail;
	tools?: string[];
	query?: string;
	tag?: string;
	compact?: boolean;
	groupBy?: "tag" | "source";
	offset?: number;
	limit?: number;
	includePipeline?: boolean;
	advertised?: boolean;
}

/**
 * The description detail of a unity_list_tools answer whose caller did not
 * choose one. Naming tools is the lookup of a tool about to be called, so it
 * gets the whole text. Every other listing (unfiltered, query, tag, a page)
 * is a search over many tools and gets each tool's first sentence.
 */
export function defaultDescriptions(args: Pick<ListToolsArgs, "tools">): DescriptionDetail {
	return args.tools && args.tools.length > 0 ? "full" : "summary";
}

export interface ListToolsArgsError {
	code: "INVALID_ARGS";
	error: string;
	unsupported?: string[];
	invalid?: Array<{ key: string; expected: string; got: string }>;
	/** Parameters that cannot be combined (compact with descriptions). */
	conflict?: string[];
	didYouMean?: Record<string, string>;
	supported: string[];
}

function describeValue(v: unknown): string {
	if (Array.isArray(v)) return "array";
	return v === null ? "null" : typeof v;
}

/**
 * Checks unity_list_tools arguments. Unknown keys and values that cannot be
 * coerced are refused — silently ignoring a filter turned a request for four
 * schemas into all of them (~100k tokens). Strict-mode clients' null / ""
 * mean "not given"; "true" / "10" strings are coerced. compact:true beside a
 * `descriptions` value is refused too: compact lists no descriptions.
 */
export function validateListToolsArgs(raw: Record<string, unknown> | undefined): { ok: true; args: ListToolsArgs } | { ok: false; error: ListToolsArgsError } {
	const values: Record<string, unknown> = {};
	const unsupported: string[] = [];
	const invalid: Array<{ key: string; expected: string; got: string }> = [];
	for (const [key, value] of Object.entries(raw ?? {})) {
		const kind = LIST_TOOLS_ARGS[key];
		if (kind === undefined) {
			unsupported.push(key);
			continue;
		}
		if (value === undefined || value === null || value === "") continue;
		const bad = (expected: string) => invalid.push({ key, expected, got: describeValue(value) });
		if (kind === "boolean") {
			if (typeof value === "boolean") values[key] = value;
			else if (typeof value === "string" && /^(true|false)$/i.test(value.trim())) values[key] = value.trim().toLowerCase() === "true";
			else bad("boolean");
		} else if (kind === "number") {
			const n = typeof value === "number" ? value : typeof value === "string" && value.trim() !== "" ? Number(value) : Number.NaN;
			if (Number.isFinite(n)) values[key] = n;
			else bad("number");
		} else if (kind === "string") {
			if (typeof value === "string") values[key] = value;
			else bad(Array.isArray(value) && (key === "filter" || key === "query") ? "string (a substring; exact names go in tools:[...])" : "string");
		} else if (kind === "names") {
			const list = Array.isArray(value) ? value : typeof value === "string" ? value.split(",") : null;
			if (!list || list.some((v) => typeof v !== "string")) bad("array of tool names (or a comma-separated string)");
			else values[key] = (list as string[]).map((v) => v.trim()).filter((v) => v.length > 0);
		} else {
			const match = typeof value === "string" ? kind.find((k) => k === value.trim().toLowerCase()) : undefined;
			if (match) values[key] = match;
			else bad(kind.join(" | "));
		}
	}
	const supported = Object.keys(LIST_TOOLS_ARGS);
	// compact lists no descriptions, so a description detail beside it asks for two different answers.
	const conflict = values.compact === true && values.descriptions !== undefined;
	if (unsupported.length > 0 || invalid.length > 0 || conflict) {
		const didYouMean: Record<string, string> = {};
		for (const key of unsupported) {
			const lower = key.toLowerCase();
			const guess = LIST_TOOLS_SYNONYMS[lower] ?? supported.find((s) => s.toLowerCase() === lower) ?? closest(lower, supported, 2, 1)[0];
			if (guess) didYouMean[key] = guess;
		}
		const parts = [
			...(unsupported.length > 0 ? [`does not take ${unsupported.map((k) => (didYouMean[k] ? `${k} (did you mean ${didYouMean[k]}?)` : k)).join(", ")}`] : []),
			...(invalid.length > 0 ? [`got ${invalid.map((i) => `${i.key}: ${i.got}, expected ${i.expected}`).join("; ")}`] : []),
			...(conflict ? [`takes compact:true (name, source and tags, no descriptions) or descriptions:"${String(values.descriptions)}", not both`] : []),
		];
		const namesNote = unsupported.length > 0 || invalid.length > 0
			? ' Exact names go in tools:["manage_build", …] (with includeSchemas:true for their schemas); filter is a substring match.'
			: "";
		return {
			ok: false,
			error: {
				code: "INVALID_ARGS",
				error: `unity_list_tools ${parts.join(" and ")}. Nothing was listed.${namesNote}`,
				...(unsupported.length > 0 && { unsupported }),
				...(invalid.length > 0 && { invalid }),
				...(conflict && { conflict: ["compact", "descriptions"] }),
				...(Object.keys(didYouMean).length > 0 && { didYouMean }),
				supported,
			},
		};
	}
	const names = [...((values.tools as string[] | undefined) ?? []), ...((values.names as string[] | undefined) ?? [])];
	return {
		ok: true,
		args: {
			...(values.includeSchemas !== undefined && { includeSchemas: values.includeSchemas as boolean }),
			...(values.descriptions !== undefined && { descriptions: values.descriptions as DescriptionDetail }),
			...(names.length > 0 && { tools: [...new Set(names)] }),
			...((values.filter ?? values.query) !== undefined && { query: (values.filter ?? values.query) as string }),
			...(values.tag !== undefined && { tag: values.tag as string }),
			...(values.compact !== undefined && { compact: values.compact as boolean }),
			...(values.groupBy !== undefined && { groupBy: values.groupBy as "tag" | "source" }),
			...(values.offset !== undefined && { offset: values.offset as number }),
			...(values.limit !== undefined && { limit: values.limit as number }),
			...(values.includePipeline !== undefined && { includePipeline: values.includePipeline as boolean }),
			...(values.advertised !== undefined && { advertised: values.advertised as boolean }),
		},
	};
}

const LIST_TOOLS_FILTER_HINT_RE = /unity_list_tools\s*\{\s*includeSchemas\s*:\s*true\s*,\s*filter\s*:\s*(\\?")([^"\\]*)\\?"\s*\}/g;

/**
 * The plugin's INVALID_ARGS hint says `unity_list_tools {includeSchemas:true,
 * filter:"<tool>"}`, a substring match that also returns every tool whose
 * description mentions <tool>. Point it at the exact-name form this server
 * supports. The plugin keeps its server-agnostic text, so an older server
 * never sees a parameter it does not know.
 */
export function exactSchemaHint(text: string): string {
	return text.replace(LIST_TOOLS_FILTER_HINT_RE, "unity_list_tools {includeSchemas:true, tools:[$1$2$1]}");
}
