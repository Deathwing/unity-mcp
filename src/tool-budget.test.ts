// A client receives the advertised tool list before its first call, in every
// session. These ceilings fail the build when that list grows.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { ALWAYS_ADVERTISED, CORE_TOOLS } from "./tool-surface.js";

// scripts/ sits outside tsconfig's rootDir, so load the modules through
// computed specifiers: tsx resolves them, tsc leaves them alone.
interface ToolSize {
	name: string;
	bytes: number;
}
interface ToolListSize {
	profile: string;
	tools: Array<{ name: string }>;
	count: number;
	bytes: number;
	perTool: ToolSize[];
}
interface UnityToolMetadata {
	name: string;
	description: string;
	inputSchema: Record<string, unknown>;
	tags?: string[];
	annotations?: Record<string, unknown>;
}
interface SizeModule {
	measureToolList(profile?: string): Promise<ToolListSize>;
	measureSummaryListing(): Promise<{ count: number; bytes: number; perTool: ToolSize[] }>;
	reconstructUnityTools(editorDir?: string): { tools: UnityToolMetadata[]; ambiguous: string[] };
}
interface ToolRows {
	local: Array<{ name: string }>;
	unity: Array<{ name: string }>;
}
interface Generator {
	collectRows(): ToolRows;
	renderSection(rows: ToolRows, sizes: Array<{ profile: string; count: number; bytes: number }>): string;
	renderToolsMarkdown(): Promise<string>;
}

const size = (await import(new URL("../scripts/tool-size.ts", import.meta.url).href)) as SizeModule;
const gen = (await import(new URL("../scripts/gen-readme-tools.ts", import.meta.url).href)) as Generator;

// Ceilings in UTF-8 bytes of compact JSON, each a little above the measured
// size. Lower them when descriptions shrink. Raise one only as a deliberate
// decision, with the reason in the commit.
// Seven new opt-in tools for multiplayer, exploration, context and art bring
// the full catalog to about 344 KB. Keep the default and single-tool limits.
const FULL_PROFILE_MAX_BYTES = 345_000;
const CORE_PROFILE_MAX_BYTES = 36_500;
const LARGEST_TOOL_MAX_BYTES = 9_800;
// Measured under the default core profile. Hidden entries carry advertised:false and the answer a hint.
// The on-demand summary enumerates the expanded catalog in a single call.
const SUMMARY_LISTING_MAX_BYTES = 25_000;

/** Names what is over, by how much, and the entries that weigh most. */
function overCeiling(what: string, bytes: number, ceiling: number, entries: ToolSize[]): string {
	const largest = entries.slice(0, 5).map((entry) => `${entry.name} ${entry.bytes}`).join(", ");
	return `${what} is ${bytes} bytes, over its ceiling of ${ceiling}. The five largest: ${largest}. ` +
		"Shorten the descriptions, or raise the ceiling as a deliberate decision (npx tsx scripts/tool-size.ts prints every size).";
}

test("tools/list under the full profile stays within its ceiling", async () => {
	const full = await size.measureToolList("full");
	assert.ok(full.bytes <= FULL_PROFILE_MAX_BYTES, overCeiling("The tool list of the `full` profile", full.bytes, FULL_PROFILE_MAX_BYTES, full.perTool));
});

test("tools/list under the core profile stays within its ceiling", async () => {
	const core = await size.measureToolList("core");
	assert.ok(core.bytes <= CORE_PROFILE_MAX_BYTES, overCeiling("The tool list of the `core` profile", core.bytes, CORE_PROFILE_MAX_BYTES, core.perTool));
	// A misspelt or renamed CORE_TOOLS entry would shrink the default list without failing a ceiling.
	const listed = core.tools.map((tool) => tool.name);
	for (const name of [...CORE_TOOLS, ...ALWAYS_ADVERTISED]) assert.ok(listed.includes(name), `${name} is in the measured core list`);
	assert.equal(core.count, CORE_TOOLS.length + ALWAYS_ADVERTISED.size);
});

test("concise core preserves every constraint and annotation in the full contract", async () => {
	const full = await size.measureToolList("full");
	const core = await size.measureToolList("core");
	const contract = (t: unknown) => JSON.parse(JSON.stringify(t, (key, value) =>
		key === "description" && typeof value === "string" ? undefined : value));
	for (const item of core.tools) {
		const original = full.tools.find(other => other.name === item.name);
		assert.ok(original, item.name);
		assert.deepEqual(contract(item), contract(original), item.name);
	}
	const command = core.tools.find(t => t.name === "unity_run_command");
	assert.ok(command && JSON.stringify(command).length < 3400);
	assert.match(JSON.stringify(command), /continuationJobId/);
	assert.match(JSON.stringify(command), /resultTruncated/);
	assert.match(JSON.stringify(command), /unity_list_tools/);
});

test("the largest single tool stays within its ceiling", async () => {
	const full = await size.measureToolList("full");
	const [largest] = full.perTool;
	assert.ok(largest.bytes <= LARGEST_TOOL_MAX_BYTES, overCeiling(`The definition of ${largest.name}`, largest.bytes, LARGEST_TOOL_MAX_BYTES, full.perTool));
});

test("unity_list_tools with no filter stays within its ceiling", async () => {
	const listing = await size.measureSummaryListing();
	assert.ok(listing.bytes <= SUMMARY_LISTING_MAX_BYTES, overCeiling("The summary listing of unity_list_tools", listing.bytes, SUMMARY_LISTING_MAX_BYTES, listing.perTool));
});

// A reconstruction that lost tools would pass every ceiling.
test("the measured list is the documented one: the tools of the generated tables, each declared once", async () => {
	const full = await size.measureToolList("full");
	const rows = gen.collectRows();
	const documented = [...rows.local, ...rows.unity].map((row) => row.name).sort();
	assert.deepEqual(full.tools.map((tool) => tool.name).sort(), documented);
	assert.equal(full.count, documented.length);
	assert.equal((await size.measureSummaryListing()).count, documented.length);
	assert.deepEqual(size.reconstructUnityTools().ambiguous, []);
	const sum = full.perTool.reduce((total, tool) => total + tool.bytes, 0);
	assert.equal(full.bytes, sum + full.count - 1 + '{"tools":[]}'.length, "the list is its tools, the commas between them and the wrapper");
});

test("the generated tables quote the sizes in whole KB and tokens to the nearest hundred, after the count sentence", async () => {
	const rendered = gen.renderSection({ local: [], unity: [] }, [
		{ profile: "core", count: 25, bytes: 63_915 },
		{ profile: "full", count: 91, bytes: 314_987 },
	]);
	const [counts, blank, sizes] = rendered.split("\n");
	assert.match(counts, /^0 tools\. Local tools are registered by the MCP server/);
	assert.equal(blank, "");
	assert.equal(sizes, "Advertised size: `core` (default) 25 tools, 64 KB (about 16,000 tokens); `full` 91 tools, 315 KB (about 78,700 tokens), estimating a token as 4 bytes.");

	const full = await size.measureToolList("full");
	const core = await size.measureToolList("core");
	const section = await gen.renderToolsMarkdown();
	assert.match(section, new RegExp(`^${full.count} tools\\. `), "the first sentence carries the count other code reads");
	assert.ok(section.includes(`\n\nAdvertised size: \`core\` (default) ${core.count} tools, ${Math.round(core.bytes / 1000)} KB (`), "core profile, the default, as measured");
	assert.ok(section.includes(`; \`full\` ${full.count} tools, ${Math.round(full.bytes / 1000)} KB (`), "full profile, as measured");
});

// The plugin's C# attributes, read the way ToolRegistry.GetToolsMetadata reports them.
const SAMPLE_TOOLS = String.raw`#if UNITY_EDITOR
namespace UnityMCP
{
    internal static class SampleTools
    {
        internal const string Vec3Schema = @"{""type"":""array"",""items"":{""type"":""number""},""minItems"":3}";
        private const string Shared = "Shared " + "text.";

        [MCPTool("sample", Title = "Sample", ReadOnly = true, Tags = new[] { "scene", "scene/sample" },
            Description = @"Line one
line two. " + Shared)]
        [MCPParam("action", Required = true, EnumValues = new[] { "get", "set" }, Description = "get | set")]
        [MCPParam("position", JsonSchema = Vec3Schema, Description = "World position.")]
        [MCPParam("names", Type = "array", ItemType = "string")]
        [MCPParam("limit", Type = "number", Description = "At most \"this\" many.")]
        [Obsolete]
        [MCPParam("path")]
        internal static object Sample(Dictionary<string, object> args)
        {
            // A directive inside a string is text.
            return @"
#if !UNITY_EDITOR
[MCPTool(""inside_a_string"")]";
        }

        [MCPTool("after_the_string")]
        internal static object AfterTheString(Dictionary<string, object> args) { return null; }

        [MCPTool("with_details", Description = "Short.", Details = "Long " + Shared, ReadOnly = true)]
        internal static object WithDetails(Dictionary<string, object> args) { return null; }

#if !UNITY_MCP_HAS_TESTFRAMEWORK
        [MCPTool("run_tests", Description = "Fallback when the Test Framework is missing.")]
        internal static object RunTests(Dictionary<string, object> args) { return null; }
#endif

        [MCPTool("twice", Description = "First declaration.")]
        internal static object Twice(Dictionary<string, object> args) { return null; }
    }
}
#endif
`;
const TEST_RUN_TOOLS = String.raw`
namespace UnityMCP
{
    internal static class TestRunTools
    {
        private const string Vec3Schema = @"{""type"":""object""}";

        [MCPTool("run_tests", Description = "Structured results.", Destructive = false)]
        [MCPParam("origin", JsonSchema = SampleTools.Vec3Schema)]
        [MCPParam("size", JsonSchema = Vec3Schema)]
        internal static object RunTests(Dictionary<string, object> args) { return null; }

        [MCPTool("twice", Description = "Second declaration.")]
        internal static object Twice(Dictionary<string, object> args) { return null; }
    }
}
`;

test("reconstruction: schemas, constants, annotations and conditional compilation follow the plugin's registry", () => {
	const editor = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-size-"));
	try {
		fs.mkdirSync(path.join(editor, "Tools"));
		fs.mkdirSync(path.join(editor, "TestBridge"));
		// CRLF, as a Windows checkout has it: the result is the same as with LF.
		fs.writeFileSync(path.join(editor, "Tools", "SampleTools.cs"), SAMPLE_TOOLS.replace(/\r?\n/g, "\r\n"));
		fs.writeFileSync(path.join(editor, "TestBridge", "TestRunTools.cs"), TEST_RUN_TOOLS.replace(/\r\n/g, "\n"));
		const { tools, ambiguous } = size.reconstructUnityTools(editor);

		assert.deepEqual(tools.map((tool) => tool.name).sort(), ["after_the_string", "run_tests", "sample", "with_details"]);
		assert.deepEqual(ambiguous, ["twice"], "a name two methods declare in one build is in no list, as in ToolRegistry");
		assert.deepEqual(tools.find((tool) => tool.name === "sample"), {
			name: "sample",
			description: "Line one\nline two. Shared text.",
			inputSchema: {
				type: "object",
				properties: {
					action: { type: "string", enum: ["get", "set"], description: "get | set" },
					position: { type: "array", items: { type: "number" }, minItems: 3, description: "World position." },
					names: { type: "array", items: { type: "string" } },
					limit: { type: "number", description: 'At most "this" many.' },
					path: { type: "string" },
				},
				required: ["action"],
			},
			tags: ["scene", "scene/sample"],
			annotations: { title: "Sample", readOnlyHint: true },
		});
		assert.deepEqual(tools.find((tool) => tool.name === "run_tests"), {
			name: "run_tests",
			description: "Structured results.",
			inputSchema: {
				type: "object",
				properties: {
					origin: { type: "array", items: { type: "number" }, minItems: 3 },
					size: { type: "object" },
				},
			},
			annotations: { destructiveHint: false },
		});
		assert.deepEqual(tools.find((tool) => tool.name === "after_the_string"), {
			name: "after_the_string",
			description: "",
			inputSchema: { type: "object", properties: {} },
		});
		assert.deepEqual(tools.find((tool) => tool.name === "with_details"), {
			name: "with_details",
			description: "Short.",
			inputSchema: { type: "object", properties: {} },
			annotations: { readOnlyHint: true },
			details: "Long Shared text.",
		});
	} finally {
		fs.rmSync(editor, { recursive: true, force: true });
	}
});
