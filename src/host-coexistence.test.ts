import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import {
	claudePluginFindings,
	classifyUnityServer,
	effectiveEnabledPlugins,
	scanServersForCoexistence,
} from "./host-coexistence.js";
import { buildUnityServerConfig, getHostTarget } from "./hosts.js";

const ROOT = "/srv/tools/unity-mcp";

test("classifyUnityServer recognises Unity's official CLI server", () => {
	assert.equal(classifyUnityServer("unity", { command: "unity", args: ["mcp"] }, ROOT), "unity-official-cli");
	assert.equal(classifyUnityServer("u", { command: "C:\\Program Files\\Unity CLI\\unity.exe", args: ["mcp", "--server", "editor"] }, ROOT), "unity-official-cli");
	assert.equal(classifyUnityServer("u", { command: "unity", args: ["editors"] }, ROOT), null, "only the mcp subcommand");
});

test("classifyUnityServer recognises CoplayDev MCP for Unity in all its spellings", () => {
	assert.equal(classifyUnityServer("unityMCP", { command: "uvx", args: ["--from", "mcpforunityserver", "mcp-for-unity", "--transport", "stdio"] }, ROOT), "coplay-mcp-for-unity");
	assert.equal(classifyUnityServer("UnityMCP", { url: "http://localhost:8080/mcp" }, ROOT), "coplay-mcp-for-unity");
	assert.equal(classifyUnityServer("mcp-for-unity", { url: "http://remote:8080/mcp" }, ROOT), "coplay-mcp-for-unity");
	assert.equal(classifyUnityServer("x", { command: "uv", args: ["run", "--directory", "C:/Users/u/AppData/Local/UnityMCP/UnityMcpServer/src", "server.py"] }, ROOT), "coplay-mcp-for-unity");
});

test("classifyUnityServer recognises IvanMurzak AI Game Developer", () => {
	assert.equal(classifyUnityServer("ai-game-developer", { url: "http://localhost:8080" }, ROOT), "ivanmurzak-ai-game-developer");
	assert.equal(classifyUnityServer("x", { command: "<project>/Library/mcp-server/win-x64/gamedev-mcp-server.exe", args: ["--port=8080"] }, ROOT), "ivanmurzak-ai-game-developer");
	assert.equal(classifyUnityServer("x", { command: "docker", args: ["run", "-t", "aigamedeveloper/mcp-server"] }, ROOT), "ivanmurzak-ai-game-developer");
	assert.equal(classifyUnityServer("x", { command: "npx", args: ["unity-mcp-cli", "run"] }, ROOT), "ivanmurzak-ai-game-developer");
});

test("classifyUnityServer recognises CoderGamester mcp-unity", () => {
	assert.equal(classifyUnityServer("mcp-unity", { command: "node", args: ["/x/build/index.js"] }, ROOT), "codergamester-mcp-unity");
	assert.equal(classifyUnityServer("u", { command: "node", args: ["Library/PackageCache/com.gamelovers.mcp-unity@abc/Server~/build/index.js"] }, ROOT), "codergamester-mcp-unity");
});

test("classifyUnityServer tells our install, another clone of us, and unrelated servers apart", () => {
	const ours = buildUnityServerConfig(getHostTarget("cursor"), ROOT, "/work/Game");
	assert.equal(classifyUnityServer("unity-copy", ours, ROOT), "unity-mcp-duplicate");
	assert.equal(classifyUnityServer("old", { command: "npx", args: ["tsx", "/old/clone/unity-mcp/src/server.ts"] }, ROOT), "unity-mcp-other-install");
	assert.equal(classifyUnityServer("old", { command: "node", args: ["/plugins/cache/unity-mcp/bin/launch.cjs"] }, ROOT), "unity-mcp-other-install");
	assert.equal(classifyUnityServer("old", { command: "node", args: ["C:\\Users\\u\\.claude\\plugins\\cache\\unity-mcp\\unity-mcp\\0.9.0\\bin\\launch.cjs"] }, ROOT), "unity-mcp-other-install", "a Claude Code plugin cache folder");
	assert.equal(classifyUnityServer("github", { command: "npx", args: ["-y", "@modelcontextprotocol/server-github"] }, ROOT), null);
	assert.equal(classifyUnityServer("unity-docs", { command: "node", args: ["/tools/unity-docs/index.js"] }, ROOT), null, "mentioning Unity is not enough");
	assert.equal(classifyUnityServer("x", "not an object", ROOT), null);
});

// Regression: a different clone sharing the "tools/unity-mcp"
// tail was reported as a duplicate of this install (and overwritten unforced).
test("classifyUnityServer: another clone sharing the path tail is another install, not a duplicate", () => {
	const otherClone = buildUnityServerConfig(getHostTarget("cursor"), "/home/someone/forks/tools/unity-mcp", "/work/Game");
	assert.equal(classifyUnityServer("unity-mcp", otherClone, ROOT), "unity-mcp-other-install");
});

test("classifyUnityServer reads Zed's legacy nested command shape", () => {
	assert.equal(classifyUnityServer("u", { command: { path: "unity", args: ["mcp"] } }, ROOT), "unity-official-cli");
});

test("scanServersForCoexistence skips our own entry and reports the rest with advice", () => {
	const ours = buildUnityServerConfig(getHostTarget("vscode"), ROOT);
	const findings = scanServersForCoexistence(
		{ "unity-mcp": ours, "unity-mcp-2": ours, unity: { command: "unity", args: ["mcp"] }, github: { command: "gh" } },
		{ host: "vscode", configPath: "/repo/.vscode/mcp.json", serverRoot: ROOT },
	);
	assert.deepEqual(findings.map((f) => [f.server, f.kind]), [["unity-mcp-2", "unity-mcp-duplicate"], ["unity", "unity-official-cli"]]);
	for (const finding of findings) {
		assert.equal(finding.host, "vscode");
		assert.equal(finding.configPath, "/repo/.vscode/mcp.json");
		assert.ok(finding.advice.includes(finding.server));
	}
});

test("scanServersForCoexistence: in a user config, our entries for OTHER projects are not duplicates", () => {
	const host = getHostTarget("claude-desktop");
	const servers = {
		"unity-mcp": buildUnityServerConfig(host, ROOT, "/work/Other"),
		"unity-mcp-game": buildUnityServerConfig(host, ROOT, "/work/Game"),
		"unity-mcp-dup": buildUnityServerConfig(host, ROOT, "/work/Game"),
	};
	const findings = scanServersForCoexistence(servers, {
		host: "claude-desktop",
		configPath: "c.json",
		serverRoot: ROOT,
		ownName: "unity-mcp-game",
		projectPath: "/work/Game",
	});
	assert.deepEqual(findings.map((f) => f.server), ["unity-mcp-dup"]);
});

test("effectiveEnabledPlugins applies user < project < local precedence", () => {
	const layers = [
		{ path: "user.json", settings: { enabledPlugins: { "unity-mcp@unity-mcp": true, "unity@unity-agent-plugin": true } } },
		{ path: "project.json", settings: { enabledPlugins: { "unity@unity-agent-plugin": false } } },
		{ path: "local.json", settings: null },
	];
	const effective = effectiveEnabledPlugins(layers);
	assert.deepEqual(effective.get("unity-mcp@unity-mcp"), { enabled: true, path: "user.json" });
	assert.deepEqual(effective.get("unity@unity-agent-plugin"), { enabled: false, path: "project.json" });

	const findings = claudePluginFindings(layers);
	assert.deepEqual(findings.map((f) => f.kind), ["unity-mcp-claude-plugin"], "a project-disabled plugin is not reported");
});

test("claudePluginFindings reports Unity's skills-only plugin as coexisting, with advice about its skill", () => {
	const findings = claudePluginFindings([{ path: "s.json", settings: { enabledPlugins: { "unity@unity-agent-plugin": true, "other@x": true } } }]);
	assert.equal(findings.length, 1);
	assert.equal(findings[0].kind, "unity-official-claude-plugin");
	assert.equal(findings[0].host, "claude");
	assert.match(findings[0].advice, /skills only/);
	assert.match(findings[0].advice, /unity-cli skill/);
});
