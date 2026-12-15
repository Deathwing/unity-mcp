import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	advertisedDescription,
	type CatalogEntry,
	defaultDescriptions,
	exactSchemaHint,
	fullToolDescription,
	listedTools,
	LOCAL_TOOL_TAGS,
	queryCatalog,
	validateListToolsArgs,
	SUMMARY_MAX_CHARS,
	summarizeToolDescription,
	summaryOmitsText,
	type SourceGroup,
	type TagGroup,
	tagMatches,
	tagsForLocalTool,
} from "./tool-catalog.js";

const entries: CatalogEntry[] = [
	{ name: "unity_manage_asset", source: "unity", description: "Import or delete assets", tags: ["assets"], inputSchema: { type: "object" }, annotations: { destructiveHint: true } },
	{ name: "unity_import_texture", source: "unity", description: "Import a texture", tags: ["assets/import"] },
	{ name: "unity_run_command", source: "unity", description: "Compile and execute C# code", tags: ["scripts/eval"] },
	{ name: "unity_doctor", source: "local", description: "Diagnose the environment", tags: ["setup"] },
	{ name: "unity_docs", source: "local", description: "Fetch Unity docs", tags: ["docs"] },
	{ name: "unity_legacy", source: "unity", description: "No tags at all" },
	{ name: "unity_pipeline", source: "pipeline", description: "Run a pipeline", tags: ["pipeline"] },
];

test("UI point actions suggest one valid selector without requiring it over another target", () => {
	const catalog: CatalogEntry[] = [
		{ name: "unity_ui_interact", source: "unity", inputSchema: { properties: {
			action: { enum: ["hit_test", "click"] }, element: {}, target: {}, x: {}, y: {}, text: {},
		} } },
		{ name: "unity_manage_prefab", source: "unity", inputSchema: { properties: {
			action: { enum: ["status", "apply", "revert"] }, target: {},
		} } },
	];
	for (const query of ["click button", "hit test"]) {
		const action = queryCatalog(catalog, { query, compact: true }).tools![0].matchingActions![0];
		assert.equal(action.callTemplate.element, "<element selector>");
		assert.equal(action.required, undefined);
		assert.deepEqual(action.parameters, ["element", "target", "x", "y"]);
	}
	const owners = queryCatalog(catalog, { query: "prefab override" }).tools!;
	assert.deepEqual(owners[0].matchingActions!.map(a => a.action).sort(), ["apply", "revert", "status"]);
});

test("recovery, budgets and rollback surface the action-specific fields in compact search", () => {
	for (const [name, query, action, required] of [
		["unity_change_review", "restore", "rollback", ["approve", "checkpoint", "paths"]],
		["unity_workflow", "recover workflow", "resume", ["planHash", "revision", "steps", "token", "workflow"]],
		["unity_activity_history", "response budget", "configure", ["budget"]],
	] as const) {
		const inputSchema = { required: name === "unity_workflow" ? ["action", "workflow"] : ["action"],
			properties: { action: { enum: [action] }, workflow: {} } };
		const [tool] = queryCatalog([{ name, source: "local", inputSchema }], { query, compact: true }).tools!;
		const help = tool.matchingActions![0];
		assert.equal(help.action, action);
		assert.deepEqual(Object.keys(help.callTemplate).sort(), ["action", ...required].sort());
	}
});

test("tagMatches is a segment-aware prefix match", () => {
	const table: Array<[string[] | undefined, string, boolean]> = [
		[["assets"], "assets", true],
		[["assets/import"], "assets", true],
		[["assets/import/png"], "assets/import", true],
		[["assetsx"], "assets", false],
		[["assets"], "assets/import", false],
		[["scripts", "assets/import"], "assets", true],
		[["Assets/Import"], "assets", true],
		[["assets/import"], "/assets/", true],
		[undefined, "assets", false],
		[[], "assets", false],
		[undefined, "", true],
		[["x"], "", true],
	];
	for (const [tags, wanted, expected] of table) {
		assert.equal(tagMatches(tags, wanted), expected, `tags=${JSON.stringify(tags)} wanted=${JSON.stringify(wanted)}`);
	}
});

test("local tool tags cover every documented local tool", () => {
	assert.deepEqual(tagsForLocalTool("unity_doctor"), ["setup"]);
	assert.deepEqual(tagsForLocalTool("unity_docs"), ["docs"]);
	assert.deepEqual(tagsForLocalTool("unity_player_command"), ["player"]);
	assert.deepEqual(tagsForLocalTool("unity_call"), ["control"]);
	assert.deepEqual(tagsForLocalTool("unity_pipeline"), ["pipeline"]);
	assert.deepEqual(tagsForLocalTool("unity_not_a_tool"), []);
	for (const [name, tags] of Object.entries(LOCAL_TOOL_TAGS)) {
		assert.ok(name.startsWith("unity_"), name);
		assert.ok(tags.length > 0, name);
	}
});

test("default shape carries description but no schemas, sorted by name", () => {
	const result = queryCatalog(entries, {});
	assert.equal(result.total, entries.length);
	assert.equal(result.count, entries.length);
	assert.equal(result.offset, 0);
	assert.equal(result.limit, null);
	assert.equal(result.groups, undefined);
	const names = result.tools!.map((t) => t.name);
	assert.deepEqual(names, [...names].sort());
	const asset = result.tools!.find((t) => t.name === "unity_manage_asset")!;
	assert.deepEqual(asset, {
		name: "unity_manage_asset",
		source: "unity",
		tags: ["assets"],
		description: "Import or delete assets",
	});
	const legacy = result.tools!.find((t) => t.name === "unity_legacy")!;
	assert.equal("tags" in legacy, false);
});

test("compact drops descriptions, includeSchemas adds schema and annotations", () => {
	const compact = queryCatalog(entries, { compact: true, query: "manage_asset" });
	assert.deepEqual(compact.tools, [{ name: "unity_manage_asset", source: "unity", tags: ["assets"] }]);

	const full = queryCatalog(entries, { includeSchemas: true, query: "manage_asset" });
	assert.deepEqual(full.tools, [
		{
			name: "unity_manage_asset",
			source: "unity",
			tags: ["assets"],
			description: "Import or delete assets",
			inputSchema: { type: "object" },
			annotations: { destructiveHint: true },
		},
	]);

	// compact + includeSchemas: schemas win over compactness, description stays out.
	const both = queryCatalog(entries, { compact: true, includeSchemas: true, query: "manage_asset" });
	assert.equal(both.tools![0].description, undefined);
	assert.deepEqual(both.tools![0].inputSchema, { type: "object" });
});

test("query matches name, description and tags case-insensitively", () => {
	assert.deepEqual(queryCatalog(entries, { query: "DOCTOR" }).tools!.map((t) => t.name), ["unity_doctor"]);
	assert.deepEqual(queryCatalog(entries, { query: "c# code" }).tools!.map((t) => t.name), ["unity_run_command"]);
	assert.deepEqual(queryCatalog(entries, { query: "eval" }).tools!.map((t) => t.name), ["unity_run_command"]);
	assert.equal(queryCatalog(entries, { query: "nothing-matches" }).total, 0);
	assert.equal(queryCatalog(entries, { query: "constructor" }).total, 0);
	assert.equal(queryCatalog([{ name: "unity_tool", source: "unity", description: "At first, this matches all entries. No extra tool needed." }], { query: "matches-no-tool-at-all" }).total, 0);
});

test("intent search ranks matching actions, keeps ambiguous owners and projects their parameters", () => {
	const catalog: CatalogEntry[] = ["unity_manage_build", "unity_manage_addressables"].map((name) => ({
		name, source: "unity", inputSchema: { properties: {
			action: { enum: ["build", "build_status"] },
			buildId: { type: "string", description: "build_status: only report this build." },
			detail: { type: "string", description: "build / build_status: report detail." },
			outputPath: { type: "string", description: "build (required): output." },
		} },
	}));
	catalog.push({ name: "unity_notes", source: "unity", description: "A build status mention." });
	for (const query of ["build status", "buildStatus", "build_status", "status of the build"]) {
		const result = queryCatalog(catalog, { query, compact: true });
		const hit = result.tools![0]!;
		assert.ok(hit.name.startsWith("unity_manage_"));
		assert.deepEqual(hit.matchingActions![0], {
			action: "build_status", callTemplate: { action: "build_status" }, parameters: ["buildId", "detail"], required: ["action"],
		});
		assert.equal(result.tools![1]?.matchingActions?.[0]?.action, "build_status");
		assert.equal(result.tools![2]?.name, "unity_notes");
	}
	const [build] = queryCatalog(catalog, { query: "build", tools: ["manage_build"], includeSchemas: true }).tools!;
	assert.deepEqual(build.matchingActions![0]?.callTemplate, { action: "build", outputPath: "<outputPath>" });
	assert.equal(build.matchingActions![0]?.parameterSchemas?.buildId, undefined);
	assert.deepEqual(queryCatalog(catalog, { query: "build status", limit: 1, offset: 1 }).tools![0].name, "unity_manage_build");
});

test("intent terms can span metadata and use a discoverable synonym", () => {
	const result = queryCatalog([{ name: "unity_inspect_references", source: "unity", tags: ["assets"] }], { query: "asset usages" });
	assert.equal(result.tools?.[0]?.name, "unity_inspect_references");
});

test("tag filter is segment-aware and combines with query", () => {
	assert.deepEqual(queryCatalog(entries, { tag: "assets" }).tools!.map((t) => t.name), [
		"unity_import_texture",
		"unity_manage_asset",
	]);
	assert.deepEqual(queryCatalog(entries, { tag: "assets", query: "texture" }).tools!.map((t) => t.name), [
		"unity_import_texture",
	]);
	assert.equal(queryCatalog(entries, { tag: "asset" }).total, 0);
});

test("paging slices the sorted flat list and reports count vs total", () => {
	const sorted = entries.map((e) => e.name).sort();
	const page1 = queryCatalog(entries, { limit: 3 });
	assert.equal(page1.total, entries.length);
	assert.equal(page1.count, 3);
	assert.equal(page1.limit, 3);
	assert.deepEqual(page1.tools!.map((t) => t.name), sorted.slice(0, 3));

	const page2 = queryCatalog(entries, { limit: 3, offset: 3 });
	assert.deepEqual(page2.tools!.map((t) => t.name), sorted.slice(3, 6));
	assert.equal(page2.offset, 3);

	const page3 = queryCatalog(entries, { limit: 3, offset: 6 });
	assert.equal(page3.count, 1);
	assert.equal(page3.total, entries.length);

	const beyond = queryCatalog(entries, { limit: 3, offset: 99 });
	assert.equal(beyond.count, 0);
	assert.equal(beyond.total, entries.length);

	// Nonsense paging values fall back to sane defaults.
	const odd = queryCatalog(entries, { limit: -5, offset: -1 });
	assert.equal(odd.limit, null);
	assert.equal(odd.offset, 0);
	assert.equal(odd.count, entries.length);
});

test("paging happens before grouping: a page never spans more tools than its limit", () => {
	const sorted = entries.map((e) => e.name).sort();
	const result = queryCatalog(entries, { groupBy: "source", limit: 2, offset: 1 });
	assert.equal(result.count, 2);
	assert.equal(result.total, entries.length);
	const groups = result.groups as SourceGroup[];
	const names = groups.flatMap((g) => g.tools.map((t) => t.name)).sort();
	assert.deepEqual(names, sorted.slice(1, 3));
	assert.equal(
		groups.reduce((n, g) => n + g.count, 0),
		2,
	);
});

test("groupBy source yields one bucket per source in fixed order", () => {
	const groups = queryCatalog(entries, { groupBy: "source", compact: true }).groups as SourceGroup[];
	assert.deepEqual(groups.map((g) => g.source), ["local", "unity", "pipeline"]);
	assert.deepEqual(groups.map((g) => g.count), [2, 4, 1]);
	assert.deepEqual(groups[0].tools.map((t) => t.name), ["unity_docs", "unity_doctor"]);
	assert.equal(groups[0].tools[0].description, undefined);

	const onlyLocal = queryCatalog(entries, { groupBy: "source", query: "doc" }).groups as SourceGroup[];
	assert.deepEqual(onlyLocal.map((g) => g.source), ["local"]);
});

test("groupBy tag builds a tree with subtree counts and an untagged bucket", () => {
	const result = queryCatalog(entries, { groupBy: "tag", compact: true });
	assert.equal(result.tools, undefined);
	const groups = result.groups as TagGroup[];
	assert.deepEqual(groups.map((g) => g.tag), ["", "assets", "docs", "pipeline", "scripts", "setup"]);

	const untagged = groups[0];
	assert.equal(untagged.count, 1);
	assert.deepEqual(untagged.tools.map((t) => t.name), ["unity_legacy"]);
	assert.deepEqual(untagged.children, []);

	const assets = groups[1];
	assert.equal(assets.count, 2, "subtree count includes assets/import");
	assert.deepEqual(assets.tools.map((t) => t.name), ["unity_manage_asset"]);
	assert.deepEqual(assets.children.map((c) => c.tag), ["assets/import"]);
	assert.equal(assets.children[0].count, 1);
	assert.deepEqual(assets.children[0].tools.map((t) => t.name), ["unity_import_texture"]);

	// "scripts" has no direct tools: it exists only to hold "scripts/eval".
	const scripts = groups[4];
	assert.deepEqual(scripts.tools, []);
	assert.equal(scripts.count, 1);
	assert.deepEqual(scripts.children.map((c) => c.tag), ["scripts/eval"]);
});

test("a tool with several tags appears under each, counted once per subtree", () => {
	const multi: CatalogEntry[] = [
		{ name: "t", source: "unity", tags: ["a", "a/b", "c"] },
	];
	const groups = queryCatalog(multi, { groupBy: "tag" }).groups as TagGroup[];
	assert.deepEqual(groups.map((g) => g.tag), ["a", "c"]);
	assert.equal(groups[0].count, 1);
	assert.deepEqual(groups[0].tools.map((t) => t.name), ["t"]);
	assert.deepEqual(groups[0].children[0].tools.map((t) => t.name), ["t"]);
	assert.equal(groups[1].count, 1);
});

test("advertised:false is shown only for hidden tools and can be filtered on", () => {
	const withProfile: CatalogEntry[] = [
		{ name: "unity_doctor", source: "local", tags: ["setup"], advertised: true },
		{ name: "unity_manage_build", source: "unity", tags: ["build"], advertised: false },
		{ name: "unity_legacy", source: "unity" },
	];
	const all = queryCatalog(withProfile, { compact: true });
	assert.deepEqual(all.tools, [
		{ name: "unity_doctor", source: "local", tags: ["setup"] },
		{ name: "unity_legacy", source: "unity" },
		{ name: "unity_manage_build", source: "unity", tags: ["build"], advertised: false },
	]);
	assert.deepEqual(queryCatalog(withProfile, { advertised: false }).tools?.map((t) => t.name), ["unity_manage_build"]);
	assert.deepEqual(queryCatalog(withProfile, { advertised: true }).tools?.map((t) => t.name), ["unity_doctor", "unity_legacy"]);
});

// Regression: the catalog resource needed a compact form with one-line summaries.
test("action discovery carries the preview guard into migration and identifies the trace to stop", () => {
	const search = (name: string, action: string) => queryCatalog([{
		name, source: "unity", inputSchema: { properties: { action: { enum: [action] } } },
	}], { query: action }).tools?.[0]?.matchingActions?.[0];
	assert.equal(search("unity_navigation", "apply_link")?.callTemplate.expectedPlanHash, "<preview_link planHash>");
	assert.equal(search("unity_navigation", "apply_surface")?.callTemplate.expectedPlanHash, "<preview_surface planHash>");
	assert.equal(search("unity_manage_input_actions", "apply")?.callTemplate.expectedPlanHash, "<preview planHash>");
	assert.equal(search("unity_asset_migrate", "apply")?.callTemplate.expectedPlanHash, "<preview planHash>");
	for (const name of ["unity_model_revision", "unity_design_sync"])
		assert.equal(search(name, "apply")?.callTemplate.expectedPlanHash, "<preview planHash>");
	assert.equal(search("unity_design_sync","apply_sprites")?.callTemplate.expectedPlanHash, "<preview_sprites planHash>");
	assert.deepEqual(search("unity_project_memory", "plan_checks")?.callTemplate.sources, ["<changed project path>"]);
	assert.equal(search("unity_studio_review", "revert")?.callTemplate.reviewId, "<review ID>");
	assert.equal(search("unity_trace_writes", "stop")?.callTemplate.traceId, "<trace ID>");
	assert.equal(search("unity_audio_engineering", "add_group")?.callTemplate.newGroupName, "<new group>");
});

test("intent searches surface safe starting actions for coverage, controls and navigation", () => {
	const catalog = [
		{ name: "unity_project_memory", actions: ["plan_checks", "search"] },
		{ name: "unity_manage_input_actions", actions: ["apply", "preview", "validate"] },
		{ name: "unity_navigation", actions: ["apply_surface", "preview_surface", "route", "apply_link", "preview_link"] },
	].map(({ name, actions }) => ({ name, source: "unity" as const, inputSchema: { properties: { action: { enum: actions } } } }));
	for (const [query, name, action] of [
		["code coverage", "unity_project_memory", "plan_checks"],
		["rebind controls", "unity_manage_input_actions", "preview"],
		["binding conflicts", "unity_manage_input_actions", "validate"],
		["bake navmesh", "unity_navigation", "preview_surface"],
		["one way link", "unity_navigation", "preview_link"],
		["navmesh path", "unity_navigation", "route"],
	]) {
		const match = queryCatalog(catalog, { query }).tools?.[0];
		assert.equal(match?.name, name, query);
		assert.equal(match?.matchingActions?.[0]?.action, action, query);
	}
	for (const query of ["code", "tests", "one", "way"]) {
		assert.equal(queryCatalog(catalog, { query }).tools?.length, 0, query);
	}
});

test("summaries keep the first sentence only, capped", () => {
	assert.equal(summarizeToolDescription("Manage scenes. Loads and saves them."), "Manage scenes.");
	assert.equal(summarizeToolDescription("Run code, e.g. Debug.Log. Then more."), "Run code, e.g. Debug.Log.");
	assert.equal(summarizeToolDescription("No period here"), "No period here");
	const long = summarizeToolDescription("x".repeat(SUMMARY_MAX_CHARS + 1));
	assert.equal(long.length, SUMMARY_MAX_CHARS);
	assert.ok(long.endsWith("…"));
	const spaced = summarizeToolDescription("word ".repeat(100));
	assert.equal(spaced, "word ".repeat(100).slice(0, SUMMARY_MAX_CHARS - 1).trimEnd() + "…");
	const page = queryCatalog([{ name: "a", source: "local", description: "First. Second." }], { descriptions: "summary" });
	assert.equal(page.tools?.[0].description, "First.");
});

test("summaryOmitsText: true when the summary leaves text out, false for a description that is one sentence", () => {
	for (const cut of ["Manage scenes. Loads and saves them.", "First! Second.", "word ".repeat(100)]) assert.equal(summaryOmitsText(cut), true, cut);
	// One sentence is its own summary, however it is spaced; no description has nothing to leave out.
	for (const whole of ["Manage scenes.", "No period here", "Run code, e.g. Debug.Log.", "  Two   spaces\nand a line break.  ", ""]) {
		assert.equal(summaryOmitsText(whole), false, JSON.stringify(whole));
	}
	assert.equal(summaryOmitsText(undefined), false);
});

test("descriptions: summary or full per query, independent of includeSchemas; compact drops them either way", () => {
	const one: CatalogEntry[] = [{ name: "unity_a", source: "unity", description: "First. Second.", inputSchema: { type: "object" } }];
	const described = (q: Parameters<typeof queryCatalog>[1]) => queryCatalog(one, q).tools![0];
	// The pure catalog keeps the whole text unless asked; the listing's own default is defaultDescriptions.
	assert.equal(described({}).description, "First. Second.");
	assert.equal(described({ descriptions: "full" }).description, "First. Second.");
	assert.equal(described({ descriptions: "summary" }).description, "First.");
	assert.deepEqual(described({ descriptions: "summary", includeSchemas: true }), { name: "unity_a", source: "unity", description: "First.", inputSchema: { type: "object" } });
	assert.deepEqual(described({ descriptions: "full", includeSchemas: true }), { name: "unity_a", source: "unity", description: "First. Second.", inputSchema: { type: "object" } });
	for (const descriptions of ["summary", "full"] as const) assert.equal("description" in described({ descriptions, compact: true }), false, descriptions);
});

test("details: tools/list gets a pointer to them, full descriptions append them, summaries leave them out", () => {
	assert.equal(advertisedDescription("unity_a", "Short.", undefined), "Short.");
	assert.equal(advertisedDescription("unity_a", "Short. ", "Long."), 'Short. See unity_list_tools {"tools":["a"]}.');
	assert.equal(advertisedDescription("unity_a", undefined, "Long."), 'See unity_list_tools {"tools":["a"]}.');
	for (const name of ["unity_a", "unity_unity_a", "pipeline:a", "unity_pipeline:a"]) {
		const pointer = advertisedDescription(name, undefined, "Long.")!;
		const query = JSON.parse(pointer.slice("See unity_list_tools ".length, -1));
		const row = { name, source: "unity" as const, description: "Short.", details: "Long." };
		assert.equal(queryCatalog([row], query).tools?.[0]?.description, "Short.\n\nLong.", name);
	}
	assert.equal(fullToolDescription("Short.", undefined), "Short.");
	assert.equal(fullToolDescription("Short.", "Long."), "Short.\n\nLong.");
	assert.equal(fullToolDescription(undefined, "Long."), "Long.");

	const one: CatalogEntry[] = [{ name: "unity_a", source: "unity", description: "Short one. Still short.", details: "Reference about frobnication." }];
	const described = (q: Parameters<typeof queryCatalog>[1]) => queryCatalog(one, q).tools![0];
	assert.deepEqual(described({ descriptions: "full" }), { name: "unity_a", source: "unity", description: "Short one. Still short.\n\nReference about frobnication." });
	assert.equal(described({ descriptions: "summary" }).description, "Short one.");
	assert.equal(queryCatalog(one, { query: "frobnication" }).tools!.length, 1, "query searches the details too");
});

test("defaultDescriptions: full for named tools, summary for every other listing", () => {
	assert.equal(defaultDescriptions({}), "summary");
	assert.equal(defaultDescriptions({ tools: [] }), "summary");
	assert.equal(defaultDescriptions({ tools: ["manage_build"] }), "full");
	// What validation hands over for each listing form.
	const of = (raw: Record<string, unknown>) => {
		const checked = validateListToolsArgs(raw);
		assert.ok(checked.ok, JSON.stringify(raw));
		return checked.args.descriptions ?? defaultDescriptions(checked.args);
	};
	for (const listing of [{}, { query: "scene" }, { filter: "scene" }, { tag: "scenes" }, { limit: 5 }, { offset: 5, limit: 5 }, { groupBy: "tag" }, { includeSchemas: true }, { tools: [] }, { tools: "" }]) {
		assert.equal(of(listing), "summary", JSON.stringify(listing));
	}
	for (const lookup of [{ tools: ["manage_build"] }, { names: ["manage_build"] }, { tools: "manage_build,run_command" }, { tools: ["manage_build"], includeSchemas: true }, { tools: ["manage_build"], tag: "build" }]) {
		assert.equal(of(lookup), "full", JSON.stringify(lookup));
	}
	// An explicit choice wins in both directions.
	assert.equal(of({ descriptions: "full" }), "full");
	assert.equal(of({ query: "scene", descriptions: "full" }), "full");
	assert.equal(of({ tools: ["manage_build"], descriptions: "summary" }), "summary");
});

test("listedTools flattens a flat page, a source grouping and a tag tree", () => {
	const names = (q: Parameters<typeof queryCatalog>[1]) => [...new Set(listedTools(queryCatalog(entries, q)).map((t) => t.name))].sort();
	const all = entries.map((e) => e.name).sort();
	assert.deepEqual(names({}), all);
	assert.deepEqual(names({ groupBy: "source" }), all);
	assert.deepEqual(names({ groupBy: "tag" }), all, "tools of nested tags (assets/import, scripts/eval) are included");
	assert.deepEqual(listedTools(queryCatalog(entries, { query: "nothing-matches", groupBy: "tag" })), []);
});

// ─── Exact names (tools / names) and argument validation ─────────

const actionSchema = (...actions: string[]) => ({ type: "object", properties: { action: { type: "string", enum: actions } } });
const catalog: CatalogEntry[] = [
	{ name: "unity_manage_editor", source: "unity", description: "Editor state", tags: ["editor"], inputSchema: actionSchema("get_state", "play", "refresh_assets") },
	{ name: "unity_manage_build", source: "unity", description: "Builds. Mentions unity_run_command.", tags: ["build"], inputSchema: actionSchema("build", "build_status") },
	{ name: "unity_manage_addressables", source: "unity", description: "Addressables", tags: ["assets/addressables"], inputSchema: actionSchema("build", "build_status") },
	{ name: "unity_run_command", source: "unity", description: "C#", tags: ["scripts/eval"], inputSchema: { type: "object" } },
	{ name: "unity_doctor", source: "local", description: "Diagnose", tags: ["setup"], inputSchema: { type: "object" } },
	{ name: "pipeline:lighting.bake", source: "pipeline", description: "Bake", tags: ["lighting"] },
];

test("tools: exact names (bare, prefixed, pipeline:), schemas only on request, and action names explained in notFound", () => {
	// The reported call: two tools and two ACTIONS.
	const reported = queryCatalog(catalog, { tools: ["get_state", "run_command", "manage_build", "build_status"], includeSchemas: true });
	assert.deepEqual(reported.tools!.map((t) => t.name), ["unity_manage_build", "unity_run_command"]);
	assert.ok(reported.tools!.every((t) => t.inputSchema !== undefined));
	assert.deepEqual(reported.notFound, [
		{ name: "get_state", actionOf: ["unity_manage_editor"], call: "unity_manage_editor {action:\"get_state\"}" },
		{ name: "build_status", actionOf: ["unity_manage_addressables", "unity_manage_build"], call: "unity_manage_addressables {action:\"build_status\"}" },
	]);

	const mixed = queryCatalog(catalog, { tools: ["UNITY_DOCTOR", "pipeline:lighting.bake", "unity_run_command", "manage_bild", "nothing_like_it_at_all"] });
	assert.deepEqual(mixed.tools!.map((t) => t.name), ["pipeline:lighting.bake", "unity_doctor", "unity_run_command"]);
	assert.ok(mixed.tools!.every((t) => t.inputSchema === undefined), "no schemas unless includeSchemas");
	assert.deepEqual(mixed.notFound, [{ name: "manage_bild", didYouMean: ["unity_manage_build"] }, { name: "nothing_like_it_at_all" }]);

	// A substring filter matches descriptions too; exact names do not.
	assert.equal(queryCatalog(catalog, { query: "run_command" }).total, 2);
	assert.equal(queryCatalog(catalog, { tools: ["run_command"] }).total, 1);
	// Combined with other filters (AND).
	assert.equal(queryCatalog(catalog, { tools: ["run_command", "doctor"], tag: "setup" }).total, 1);
});

test("validateListToolsArgs refuses unknown keys and uncoercible values, coerces strict-mode shapes", () => {
	const bad = validateListToolsArgs({ includeSchemas: true, toolNames: ["a"], bogus: 1, filter: ["get_state"] });
	assert.equal(bad.ok, false);
	if (bad.ok) return;
	assert.equal(bad.error.code, "INVALID_ARGS");
	assert.deepEqual(bad.error.unsupported, ["toolNames", "bogus"]);
	assert.deepEqual(bad.error.didYouMean, { toolNames: "tools" });
	assert.deepEqual(bad.error.invalid, [{ key: "filter", expected: "string (a substring; exact names go in tools:[...])", got: "array" }]);
	assert.ok(bad.error.supported.includes("tools") && bad.error.supported.includes("descriptions"));
	assert.match(bad.error.error, /Nothing was listed/);

	const caseTypo = validateListToolsArgs({ includeschemas: true });
	assert.ok(!caseTypo.ok && caseTypo.error.didYouMean?.includeschemas === "includeSchemas", "a wrong-case key is refused with the right spelling");

	const ok = validateListToolsArgs({ includeSchemas: "true", limit: "10", offset: null, tag: "", filter: null, names: "manage_build, run_command", tools: ["manage_build", "doctor"], groupBy: "TAG", descriptions: "Summary", advertised: "false" });
	assert.deepEqual(ok, {
		ok: true,
		args: { includeSchemas: true, descriptions: "summary", tools: ["manage_build", "doctor", "run_command"], groupBy: "tag", limit: 10, advertised: false },
	});
	assert.deepEqual(validateListToolsArgs({ descriptions: "full" }), { ok: true, args: { descriptions: "full" } });
	const brief = validateListToolsArgs({ descriptions: "brief" });
	assert.ok(!brief.ok && brief.error.invalid?.[0].expected === "summary | full");
	assert.equal(validateListToolsArgs({ descriptions: true }).ok, false);
	// `summaries` is no parameter: descriptions is the one switch.
	const old = validateListToolsArgs({ summaries: true });
	assert.ok(!old.ok && old.error.didYouMean?.summaries === "descriptions");

	// compact lists no descriptions: a description detail beside it is a contradiction, refused like a typo.
	for (const descriptions of ["full", "summary", "FULL"]) {
		const both = validateListToolsArgs({ compact: true, descriptions, tag: "scenes" });
		assert.ok(!both.ok, descriptions);
		assert.deepEqual(both.error.conflict, ["compact", "descriptions"]);
		assert.equal(both.error.error, `unity_list_tools takes compact:true (name, source and tags, no descriptions) or descriptions:"${descriptions.toLowerCase()}", not both. Nothing was listed.`);
		assert.deepEqual([both.error.unsupported, both.error.invalid], [undefined, undefined]);
	}
	assert.equal(validateListToolsArgs({ compact: "true", descriptions: "full" }).ok, false, "a coerced compact conflicts too");
	const typoAndConflict = validateListToolsArgs({ compact: true, descriptions: "full", bogus: 1 });
	assert.ok(!typoAndConflict.ok && typoAndConflict.error.conflict && typoAndConflict.error.unsupported?.[0] === "bogus");
	assert.match(typoAndConflict.ok ? "" : typoAndConflict.error.error, /does not take bogus and takes compact:true .* not both\. Nothing was listed\. Exact names go in tools:/);
	// No conflict: compact off, or a description detail that is not given (null / "" from a strict-mode client).
	assert.deepEqual(validateListToolsArgs({ compact: false, descriptions: "full" }), { ok: true, args: { descriptions: "full", compact: false } });
	assert.deepEqual(validateListToolsArgs({ compact: true, descriptions: null }), { ok: true, args: { compact: true } });
	assert.deepEqual(validateListToolsArgs({ compact: true, descriptions: "" }), { ok: true, args: { compact: true } });
	assert.deepEqual(validateListToolsArgs({ compact: true, includeSchemas: true }), { ok: true, args: { includeSchemas: true, compact: true } });
	// An invalid detail beside compact is reported as invalid, not as a conflict.
	const invalidBesideCompact = validateListToolsArgs({ compact: true, descriptions: "brief" });
	assert.ok(!invalidBesideCompact.ok && invalidBesideCompact.error.invalid?.[0].key === "descriptions" && invalidBesideCompact.error.conflict === undefined);
	assert.deepEqual(validateListToolsArgs({ query: "x", compact: false }), { ok: true, args: { query: "x", compact: false } });
	assert.equal(validateListToolsArgs({ limit: "ten" }).ok, false);
	assert.equal(validateListToolsArgs({ groupBy: "owner" }).ok, false);
	assert.equal(validateListToolsArgs({ tools: [1, 2] }).ok, false);
	assert.deepEqual(validateListToolsArgs(undefined), { ok: true, args: {} });
});

test("exactSchemaHint turns the plugin's substring hint into an exact-name one, plain or JSON-escaped", () => {
	assert.equal(exactSchemaHint('retry; unity_list_tools {includeSchemas:true, filter:"manage_scene"} shows the schema.'),
		'retry; unity_list_tools {includeSchemas:true, tools:["manage_scene"]} shows the schema.');
	const escaped = JSON.stringify({ hint: 'unity_list_tools {includeSchemas:true, filter:"manage_scene"} shows it' });
	assert.equal(JSON.parse(exactSchemaHint(escaped)).hint, 'unity_list_tools {includeSchemas:true, tools:["manage_scene"]} shows it');
	assert.equal(exactSchemaHint("unity_list_tools {compact:true}"), "unity_list_tools {compact:true}");
});
