import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	formatTomlString,
	readTomlKey,
	readTomlMcpServers,
	scanTomlStatements,
	upsertTomlMcpServer,
} from "./toml-lite.js";

const SPEC = {
	command: "npx",
	args: ["--prefix", "C:/mcp/unity-mcp", "tsx", "C:/mcp/unity-mcp/src/server.ts"],
	env: { UNITY_PROJECT_PATH: "C:/work/Game" },
};

function upsertOk(text: string, name = "unity-mcp", spec = SPEC): { text: string; changed: boolean } {
	const result = upsertTomlMcpServer(text, name, spec);
	if (!result.ok) assert.fail(result.reason);
	return result;
}

// ─── Reading ──────────────────────────────────────────────────

test("scanTomlStatements handles multi-line arrays, strings and comments", () => {
	const text = [
		"# top comment",
		'model = "o3" # trailing',
		"[mcp_servers.docs]",
		'command = "node"',
		"args = [",
		'  "a", # inline comment',
		"  'b',",
		"]",
		'notes = """',
		"multi",
		'line"""',
		"",
	].join("\n");
	const statements = scanTomlStatements(text);
	const kvs = statements.filter((s) => s.kind === "kv");
	assert.equal(kvs.length, 4);
	const servers = readTomlMcpServers(text).servers;
	assert.deepEqual(servers.docs.args, ["a", "b"]);
	assert.equal(servers.docs.notes, "multi\nline");
});

test("readTomlMcpServers sees every spelling of a server and records its form", () => {
	const text = [
		"mcp_servers.dotted.command = \"a\"",
		"[mcp_servers]",
		'inline = { command = "b", args = ["x"] }',
		"[mcp_servers.tabled]",
		'command = "c"',
		"[mcp_servers.tabled.env]",
		'K = "v"',
		"",
	].join("\n");
	const { servers, forms } = readTomlMcpServers(text);
	assert.equal(servers.dotted.command, "a");
	assert.equal(servers.inline.command, "b");
	assert.equal(servers.tabled.command, "c");
	assert.deepEqual(servers.tabled.env, { K: "v" });
	assert.deepEqual([...forms.dotted], ["dotted"]);
	assert.deepEqual([...forms.inline], ["inline"]);
	assert.deepEqual([...forms.tabled].sort(), ["subtable", "table"]);
});

test("quoted table keys resolve to the same server name", () => {
	const { servers } = readTomlMcpServers('[mcp_servers."unity-mcp"]\ncommand = "npx"\n');
	assert.equal(servers["unity-mcp"].command, "npx");
});

test("scanTomlStatements rejects broken TOML", () => {
	assert.throws(() => scanTomlStatements('[mcp_servers.x\ncommand = "a"\n'));
	assert.throws(() => scanTomlStatements('command = "unterminated\n'));
	assert.throws(() => scanTomlStatements("args = [1, 2\n"));
});

test("readTomlKey finds a key in a table or an inline table", () => {
	assert.equal(readTomlKey("[sandbox_workspace_write]\nnetwork_access = true\n", ["sandbox_workspace_write"], "network_access"), true);
	assert.equal(readTomlKey("sandbox_workspace_write = { network_access = false }\n", ["sandbox_workspace_write"], "network_access"), false);
	assert.equal(readTomlKey("sandbox_workspace_write.network_access = true\n", ["sandbox_workspace_write"], "network_access"), true);
	assert.equal(readTomlKey('model = "x"\n', ["sandbox_workspace_write"], "network_access"), undefined);
});

// ─── Writing ──────────────────────────────────────────────────

test("upsert into an empty file writes a table plus an env sub-table", () => {
	const { text, changed } = upsertOk("");
	assert.equal(changed, true);
	assert.equal(text, [
		"[mcp_servers.unity-mcp]",
		'command = "npx"',
		'args = ["--prefix", "C:/mcp/unity-mcp", "tsx", "C:/mcp/unity-mcp/src/server.ts"]',
		"",
		"[mcp_servers.unity-mcp.env]",
		'UNITY_PROJECT_PATH = "C:/work/Game"',
		"",
	].join("\n"));
	const { servers } = readTomlMcpServers(text);
	assert.deepEqual(servers["unity-mcp"].env, { UNITY_PROJECT_PATH: "C:/work/Game" });
});

test("upsert appends after existing content and keeps every other byte", () => {
	const original = [
		"# My Codex config — keep this comment",
		'model = "gpt-5-codex"',
		"",
		"[mcp_servers.docs]  # docs server",
		'command = "node"',
		"args = [",
		'  "/opt/docs/index.js", # path',
		"]",
		"",
	].join("\n");
	const { text } = upsertOk(original);
	assert.ok(text.startsWith(original), "the original file is a verbatim prefix");
	const { servers } = readTomlMcpServers(text);
	assert.deepEqual(servers.docs.args, ["/opt/docs/index.js"]);
	assert.equal(servers["unity-mcp"].command, "npx");
});

test("re-running the upsert is a byte-for-byte no-op", () => {
	const first = upsertOk('model = "x"\n').text;
	const second = upsertOk(first);
	assert.equal(second.changed, false);
	assert.equal(second.text, first);
});

test("upsert updates our keys in place and keeps the user's extra keys and comments", () => {
	const original = [
		"[mcp_servers.unity-mcp]",
		"# launched via npx",
		'command = "node" # old launcher',
		'args = ["old.js"]',
		"startup_timeout_sec = 30",
		"",
		"[mcp_servers.unity-mcp.env]",
		'UNITY_MCP_DISABLED_TOOLS = "build"',
		'UNITY_PROJECT_PATH = "C:/old"',
		"",
		"[profiles.fast]",
		'model = "o4-mini"',
		"",
	].join("\n");
	const { text } = upsertOk(original);
	assert.ok(text.includes("# launched via npx"));
	assert.ok(text.includes('command = "npx" # old launcher'), "trailing comment survives a value replacement");
	assert.ok(text.includes("startup_timeout_sec = 30"));
	assert.ok(text.includes('[profiles.fast]\nmodel = "o4-mini"'));
	const entry = readTomlMcpServers(text).servers["unity-mcp"];
	assert.deepEqual(entry.args, SPEC.args);
	assert.deepEqual(entry.env, { UNITY_MCP_DISABLED_TOOLS: "build", UNITY_PROJECT_PATH: "C:/work/Game" });
});

test("upsert replaces a multi-line args array whole", () => {
	const original = '[mcp_servers.unity-mcp]\ncommand = "npx"\nargs = [\n  "a",\n  "b",\n]\n';
	const { text } = upsertOk(original);
	assert.equal(readTomlMcpServers(text).servers["unity-mcp"].args instanceof Array, true);
	assert.deepEqual(readTomlMcpServers(text).servers["unity-mcp"].args, SPEC.args);
	assert.equal(text.includes('"b"'), false);
});

test("upsert merges into an inline env table", () => {
	const original = '[mcp_servers.unity-mcp]\ncommand = "npx"\nargs = []\nenv = { KEEP = "1" }\n';
	const { text } = upsertOk(original);
	assert.deepEqual(readTomlMcpServers(text).servers["unity-mcp"].env, { KEEP: "1", UNITY_PROJECT_PATH: "C:/work/Game" });
	assert.equal(text.includes("[mcp_servers.unity-mcp.env]"), false, "no conflicting env sub-table is added");
});

test("upsert adds missing keys to an existing table before the next table", () => {
	const original = '[mcp_servers.unity-mcp]\nenabled = true\n\n[mcp_servers.other]\ncommand = "x"\n';
	const { text } = upsertOk(original);
	const { servers } = readTomlMcpServers(text);
	assert.equal(servers["unity-mcp"].enabled, true);
	assert.equal(servers["unity-mcp"].command, "npx");
	assert.deepEqual(servers.other, { command: "x" });
});

// Regression: a header at EOF without a newline got a newline per insert,
// i.e. blank lines between command, args and the env table.
test("upsert into a header at EOF without a newline adds no stray blank lines", () => {
	const original = 'model = "x"\n\n[mcp_servers.unity-mcp]';
	const spec = { command: "npx", args: ["a"], env: { UNITY_PROJECT_PATH: "b" } };
	const { text } = upsertOk(original, "unity-mcp", spec);
	assert.equal(text, `${original}\ncommand = "npx"\nargs = ["a"]\n\n[mcp_servers.unity-mcp.env]\nUNITY_PROJECT_PATH = "b"\n`);
	assert.equal(upsertOk(text, "unity-mcp", spec).changed, false, "and re-running is a no-op");
});

test("upsert keeps CRLF line endings", () => {
	const { text } = upsertOk('model = "x"\r\n');
	assert.equal(text.replace(/\r\n/g, "").includes("\n"), false, "no bare LF introduced");
});

test("upsert refuses forms it cannot edit safely", () => {
	for (const original of [
		'[mcp_servers]\nunity-mcp = { command = "x" }\n',
		'mcp_servers.unity-mcp.command = "x"\n',
		'[[mcp_servers.unity-mcp]]\ncommand = "x"\n',
		'[mcp_servers.unity-mcp.env]\nA = "1"\n',
	]) {
		const result = upsertTomlMcpServer(original, "unity-mcp", SPEC);
		assert.equal(result.ok, false, original);
	}
});

test("upsert refuses a file that does not parse", () => {
	const result = upsertTomlMcpServer('model = "unterminated\n', "unity-mcp", SPEC);
	assert.equal(result.ok, false);
	if (!result.ok) assert.match(result.reason, /could not be parsed/);
});

test("server names that are not bare keys are quoted", () => {
	const { text } = upsertOk("", "unity mcp (game)");
	assert.ok(text.includes('[mcp_servers."unity mcp (game)"]'));
	assert.equal(readTomlMcpServers(text).servers["unity mcp (game)"].command, "npx");
});

test("formatTomlString escapes what TOML forbids", () => {
	assert.equal(formatTomlString('a"b\\c'), '"a\\"b\\\\c"');
	assert.equal(formatTomlString("\u007f"), '"\\u007F"');
	assert.equal(readTomlMcpServers(`[mcp_servers.x]\ncommand = ${formatTomlString("q\"\\\u007f\n")}\n`).servers.x.command, "q\"\\\u007f\n");
});
