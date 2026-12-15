import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

// scripts/ sits outside tsconfig's rootDir, so load the generator through a
// computed specifier: tsx resolves it, tsc leaves it alone.
interface ParsedMcpTool {
	name: string;
	description: string;
	tags: string[];
	actions: string[];
	readOnly?: boolean;
	destructive?: boolean;
	mainThreadFree?: boolean;
	mainThreadFreeActions?: string[];
	file?: string;
	requires?: string[];
	fallbackActions?: string[];
}
interface GeneratedFile {
	path: string;
	before: string | null;
	after: string;
	changed: boolean;
}
interface Generator {
	START_MARKER: string;
	END_MARKER: string;
	REFERENCE_HEADER: string;
	readmePath: string;
	referencePath: string;
	parseMcpToolAttributes(source: string, file?: string): ParsedMcpTool[];
	collectUnityTools(editorDir?: string): ParsedMcpTool[];
	mergeDuplicateTools(tools: ParsedMcpTool[]): ParsedMcpTool[];
	availabilityNote(tool: ParsedMcpTool): string | undefined;
	summarizeDescription(description: string): string;
	renderToolsMarkdown(): Promise<string>;
	generate(options: { write: boolean }): Promise<{
		section: string;
		readme: GeneratedFile;
		reference: GeneratedFile;
		localCount: number;
		unityCount: number;
	}>;
}

const generatorUrl = new URL("../scripts/gen-readme-tools.ts", import.meta.url).href;
const gen = (await import(generatorUrl)) as Generator;

const STALE_HINT = "Generated tool tables are stale — run `npm run gen:readme` (from unity-mcp/) and commit the result.";

// Regression: the tag description listed a pre-2.9 tag set. It now names
// only examples, which must be real tags of the plugin's tools, plus the local
// tags taken from the catalog.
test("unity_list_tools tag description: examples are real plugin tags, local tags come from the catalog", async () => {
	const { LIST_TOOLS_TAG_DESCRIPTION, passthroughTools } = await import("./server-core.js");
	const { LOCAL_TOOL_TAGS } = await import("./tool-catalog.js");
	const listTools = passthroughTools.find((t) => t.name === "unity_list_tools")!;
	const tagProp = (listTools.inputSchema.properties as Record<string, { description: string }>).tag;
	assert.equal(tagProp.description, LIST_TOOLS_TAG_DESCRIPTION);
	assert.match(LIST_TOOLS_TAG_DESCRIPTION, /segment-aware/);
	assert.match(LIST_TOOLS_TAG_DESCRIPTION, /groupBy:"tag"/);
	const pluginTags = new Set(gen.collectUnityTools().flatMap((t) => t.tags));
	for (const example of ["scripts", "scripts/eval", "ui/ugui", "ui/uitk"]) {
		assert.ok(LIST_TOOLS_TAG_DESCRIPTION.includes(`'${example}'`), example);
		assert.ok([...pluginTags].some((t) => t === example || t.startsWith(`${example}/`)), `'${example}' is a tag of some plugin tool`);
	}
	for (const tag of new Set(Object.values(LOCAL_TOOL_TAGS).flat())) assert.ok(LIST_TOOLS_TAG_DESCRIPTION.includes(tag), tag);
});

// A listing shows each tool's first sentence, and the generator keeps its own copy of this one.
test("unity_list_tools: the first sentence of its description is a whole summary and its row in the generated tables", async () => {
	const { passthroughTools } = await import("./server-core.js");
	const { summarizeToolDescription } = await import("./tool-catalog.js");
	const description = passthroughTools.find((t) => t.name === "unity_list_tools")!.description!;
	const first = summarizeToolDescription(description);
	assert.ok(first.length < description.length && first.endsWith("."), first);
	const row = (await gen.renderToolsMarkdown()).split("\n").find((l) => l.startsWith("| `unity_list_tools` |"));
	assert.ok(row?.endsWith(`| ${first} |`), row);
});

test("README.md marker region matches the generated tool tables", async () => {
	const result = await gen.generate({ write: false });
	assert.ok(fs.existsSync(gen.readmePath), `missing ${gen.readmePath}`);
	const readme = fs.readFileSync(gen.readmePath, "utf8").replace(/\r\n/g, "\n");
	const start = readme.indexOf(gen.START_MARKER);
	const end = readme.indexOf(gen.END_MARKER);
	assert.ok(start !== -1 && end > start, `README.md must contain ${gen.START_MARKER} … ${gen.END_MARKER}`);
	const region = readme.slice(start + gen.START_MARKER.length + 1, end);
	assert.equal(region, result.section, STALE_HINT);
	assert.equal(result.readme.changed, false, STALE_HINT);
});

test("skills/unity-mcp/references/tools.md matches the generated reference", async () => {
	const result = await gen.generate({ write: false });
	assert.ok(fs.existsSync(gen.referencePath), `${STALE_HINT} (missing ${gen.referencePath})`);
	const reference = fs.readFileSync(gen.referencePath, "utf8").replace(/\r\n/g, "\n");
	assert.ok(reference.startsWith(gen.REFERENCE_HEADER), "reference doc must start with the generated-file header");
	assert.equal(reference, result.reference.after, STALE_HINT);
	assert.equal(result.reference.changed, false, STALE_HINT);
});

test("generated section lists every local tool and every Unity tool exactly once", async () => {
	const section = await gen.renderToolsMarkdown();
	assert.ok(section.includes("**Local tools**"));
	assert.ok(section.includes("**Unity Editor tools**"));
	for (const name of ["unity_doctor", "unity_list_tools", "unity_call", "unity_manage_tools", "unity_editor_log", "unity_run_command", "unity_manage_scene", "unity_run_tests"]) {
		const occurrences = section.split(`| \`${name}\` |`).length - 1;
		assert.equal(occurrences, 1, `${name} should appear exactly once`);
	}
	assert.ok(!section.includes("\r"), "output must use LF newlines");
	assert.ok(section.endsWith("\n"));
	const again = await gen.renderToolsMarkdown();
	assert.equal(again, section, "rendering must be deterministic");
});

test("scanner: single-line attribute with annotations and an action enum", () => {
	const src = `
        [MCPTool("manage_asset", Description = "Import, move, copy, delete, or search for assets in the project", Destructive = true)]
        [MCPParam("action", Required = true, EnumValues = new[] { "find", "get_info", "move" }, Description = "Action to perform")]
        [MCPParam("path", Description = "Asset path")]
        internal static object ManageAsset(Dictionary<string, object> args)
    `;
	const [tool, ...rest] = gen.parseMcpToolAttributes(src, "Tools/AssetTools.cs");
	assert.equal(rest.length, 0);
	assert.equal(tool.name, "manage_asset");
	assert.equal(tool.description, "Import, move, copy, delete, or search for assets in the project");
	assert.equal(tool.destructive, true);
	assert.equal(tool.readOnly, undefined);
	assert.deepEqual(tool.tags, []);
	assert.deepEqual(tool.actions, ["find", "get_info", "move"]);
});

test("scanner: multi-line attribute with escaped quotes, MainThreadFree and Tags", () => {
	const src = `
        [MCPTool("manage_dialog", MainThreadFree = true, Description =
            "Inspect and answer the native modal dialog (e.g. \\"Scene(s) Have Been Modified — do you want to save?\\"). While open, EVERY other call stalls.",
            Tags = new[] {
                "editor",
                "editor/dialog",
            },
            MainThreadFreeActions = new[] { "get" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "get", "answer" },
            Description = "get: report the blocking dialog. answer: click a button.")]
        internal static object ManageDialog(Dictionary<string, object> args)
    `;
	const [tool] = gen.parseMcpToolAttributes(src);
	assert.equal(tool.name, "manage_dialog");
	assert.equal(
		tool.description,
		'Inspect and answer the native modal dialog (e.g. "Scene(s) Have Been Modified — do you want to save?"). While open, EVERY other call stalls.',
	);
	assert.equal(tool.mainThreadFree, true);
	assert.deepEqual(tool.mainThreadFreeActions, ["get"]);
	assert.deepEqual(tool.tags, ["editor", "editor/dialog"]);
	assert.deepEqual(tool.actions, ["get", "answer"]);
});

test("scanner: Tags absent, no action param, ReadOnly, and several tools per file", () => {
	const src = `
        [MCPTool("get_selection", Description = "Get the currently selected objects", ReadOnly = true)]
        internal static object GetSelection(Dictionary<string, object> args) { return null; }

        // A comment mentioning [MCPTool("not_a_tool")] inside a string:
        private const string Doc = "[MCPTool(\\"nope\\")]";

        [MCPTool("run_tests", Description = "List or run tests. Listing is synchronous; running starts async.")]
        [MCPParam("name", Description = "Test name filter")]
        [MCPParam("action", EnumValues = new string[] { "list", "run" }, Description = "list or run")]
        internal static object RunTests(Dictionary<string, object> args) { return null; }
    `;
	const tools = gen.parseMcpToolAttributes(src);
	assert.deepEqual(tools.map((t) => t.name), ["get_selection", "run_tests"], "attribute text inside a string is skipped");
	assert.equal(tools[0].readOnly, true);
	assert.deepEqual(tools[0].tags, []);
	assert.deepEqual(tools[0].actions, []);
	assert.deepEqual(tools[1].actions, ["list", "run"], "action enum is found even when it is not the first param");
});

test("scanner: string concatenation and verbatim strings", () => {
	const src = `
        [MCPTool("concat", Description = "First half, " + "second half.", Tags = new[] { "a/b" })]
        [MCPTool("verbatim", Description = @"Say ""hi"" \\ no escapes")]
    `;
	const tools = gen.parseMcpToolAttributes(src);
	assert.equal(tools[0].description, "First half, second half.");
	assert.deepEqual(tools[0].tags, ["a/b"]);
	assert.equal(tools[1].description, 'Say "hi" \\ no escapes');
	assert.deepEqual(tools.map((t) => t.name), ["concat", "verbatim"]);
});

const FALLBACK_RUN_TESTS = `
#if !UNITY_MCP_HAS_TESTFRAMEWORK
        [MCPTool("run_tests", Description = "List or run Unity Test Runner tests. Listing is synchronous.", Tags = new[] { "tests" })]
        [MCPParam("action", EnumValues = new[] { "list", "run" }, Description = "list or run")]
        internal static object RunTests(Dictionary<string, object> args) { return null; }
#endif
`;
const TESTBRIDGE_RUN_TESTS = `
        [MCPTool("run_tests",
            Description = "Run Unity Test Framework tests and get structured results. " +
                          "list, run, status, cancel.",
            Tags = new[] { "tests" },
            MainThreadFreeActions = new[] { "status" })]
        [MCPParam("detach", Type = "boolean", Description = "Detached job.")]
        [MCPParam("action", EnumValues = new[] { "list", "run", "status", "cancel" }, Description = "list (default) | run | status | cancel")]
        internal static object RunTests(Dictionary<string, object> args) { return null; }
`;

function writePluginFixture(): string {
	const root = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-gen-"));
	const editor = path.join(root, "Editor");
	fs.mkdirSync(path.join(editor, "Tools"), { recursive: true });
	fs.mkdirSync(path.join(editor, "TestBridge"), { recursive: true });
	fs.writeFileSync(path.join(editor, "UnityMCP.asmdef"), JSON.stringify({ name: "UnityMCP" }));
	fs.writeFileSync(path.join(editor, "Tools", "ViewTools.cs"), FALLBACK_RUN_TESTS);
	fs.writeFileSync(path.join(editor, "Tools", "SceneTools.cs"), `[MCPTool("manage_scene", Description = "Scenes.")]`);
	fs.writeFileSync(path.join(editor, "TestBridge", "UnityMCP.TestBridge.asmdef"), JSON.stringify({
		name: "UnityMCP.TestBridge",
		defineConstraints: ["UNITY_MCP_HAS_TESTFRAMEWORK"],
		versionDefines: [{ name: "com.unity.test-framework", expression: "", define: "UNITY_MCP_HAS_TESTFRAMEWORK" }],
	}));
	fs.writeFileSync(path.join(editor, "TestBridge", "TestRunTools.cs"), TESTBRIDGE_RUN_TESTS);
	return editor;
}

test("scanner: a tool declared twice keeps the package-backed TestBridge declaration and notes the fallback", () => {
	const editor = writePluginFixture();
	try {
		const tools = gen.collectUnityTools(editor);
		assert.deepEqual(tools.map((t) => t.name).sort(), ["manage_scene", "run_tests"], "one row per tool name");
		const runTests = tools.find((t) => t.name === "run_tests")!;
		assert.equal(runTests.file, "TestBridge/TestRunTools.cs");
		assert.deepEqual(runTests.actions, ["list", "run", "status", "cancel"]);
		assert.deepEqual(runTests.requires, ["com.unity.test-framework"], "requirement comes from the asmdef versionDefines");
		assert.deepEqual(runTests.fallbackActions, ["list", "run"]);
		assert.equal(gen.availabilityNote(runTests), "(needs com.unity.test-framework; fallback: `list`/`run`)");
		const scene = tools.find((t) => t.name === "manage_scene")!;
		assert.equal(scene.requires, undefined, "the main assembly has no define constraints");
		assert.equal(gen.availabilityNote(scene), undefined);
	} finally {
		fs.rmSync(path.dirname(editor), { recursive: true, force: true });
	}
});

test("scanner: duplicate resolution does not depend on declaration order", () => {
	const fallback = { ...gen.parseMcpToolAttributes(FALLBACK_RUN_TESTS, "Tools/ViewTools.cs")[0] };
	const rich = { ...gen.parseMcpToolAttributes(TESTBRIDGE_RUN_TESTS, "TestBridge/TestRunTools.cs")[0], requires: ["com.unity.test-framework"] };
	for (const order of [[fallback, rich], [rich, fallback]]) {
		const [merged, ...rest] = gen.mergeDuplicateTools(order);
		assert.equal(rest.length, 0);
		assert.equal(merged.file, "TestBridge/TestRunTools.cs");
		assert.deepEqual(merged.fallbackActions, ["list", "run"]);
	}
	// Without a package requirement the richer action list still wins, with no fallback note.
	const plain = gen.mergeDuplicateTools([fallback, { ...rich, requires: undefined }]);
	assert.deepEqual(plain[0].actions, ["list", "run", "status", "cancel"]);
	assert.equal(plain[0].fallbackActions, undefined);
});

test("generated docs document the TestBridge run_tests (list|run|status|cancel), not the reflection fallback", async () => {
	const real = gen.collectUnityTools().find((t) => t.name === "run_tests");
	assert.ok(real, "run_tests is declared in the plugin");
	assert.deepEqual(real.actions, ["list", "run", "status", "cancel"]);
	const section = await gen.renderToolsMarkdown();
	const row = section.split("\n").find((l) => l.startsWith("| `unity_run_tests` |"));
	assert.ok(row?.includes("needs com.unity.test-framework"), row);
	assert.ok(row?.endsWith("Actions: `list`, `run`, `status`, `cancel` |"), row);
});

// "Poll is_playing" sent a fresh agent to call tool:"is_playing".
// Hints in the plugin must name the tool with the action ("manage_editor {action:\"is_playing\"}").
test("plugin hints never tell an agent to poll or see a bare action without its tool", () => {
	const tools = gen.mergeDuplicateTools(gen.collectUnityTools());
	const toolNames = new Set(tools.map((t) => t.name));
	const actions = new Set(tools.flatMap((t) => t.actions).filter((a) => !toolNames.has(a)));
	const pluginDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "unity-plugin");
	const offenders: string[] = [];
	const walk = (dir: string): void => {
		for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
			const full = path.join(dir, entry.name);
			if (entry.isDirectory()) walk(full);
			else if (entry.name.endsWith(".cs") && !full.includes(`${path.sep}Tests${path.sep}`)) {
				const text = fs.readFileSync(full, "utf8");
				for (const m of text.matchAll(/\b(?:[Pp]oll(?:ing)?|[Ss]ee)\s+`?([a-z][a-z_]+)/g)) {
					if (actions.has(m[1])) offenders.push(`${path.relative(pluginDir, full)}: "${m[0]}"`);
				}
			}
		}
	};
	walk(pluginDir);
	assert.deepEqual(offenders, [], "write the complete call, e.g. Poll manage_editor {action:\"is_playing\"}");
});

test("summarizeDescription cuts at the first real sentence and caps length", () => {
	assert.equal(gen.summarizeDescription("Short. Then more."), "Short. Then more.");
	assert.equal(gen.summarizeDescription("Query, load, save, or create scenes. Second sentence."), "Query, load, save, or create scenes.");
	assert.equal(
		gen.summarizeDescription("Execute a Unity Editor menu item by path (e.g. 'Edit/Play', 'File/Save'). IMPORTANT: more."),
		"Execute a Unity Editor menu item by path (e.g. 'Edit/Play', 'File/Save').",
	);
	assert.equal(
		gen.summarizeDescription("Run a command with the Unity CLI, e.g. install editors, and then more words here. Done."),
		"Run a command with the Unity CLI, e.g. install editors, and then more words here.",
	);
	assert.equal(gen.summarizeDescription('Escaped \\"quotes\\" are unescaped'), 'Escaped "quotes" are unescaped');
	const long = gen.summarizeDescription(`${"word ".repeat(60)}end`);
	assert.ok(long.length <= 141, `too long: ${long.length}`);
	assert.ok(long.endsWith("…"));
	assert.equal(gen.summarizeDescription("Line one\n   continues  here."), "Line one continues here.");
});
