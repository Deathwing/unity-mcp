import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
	buildUnityServerConfig,
	claudeConfigDir,
	claudeGlobalConfigPath,
	entryPluginVersion,
	isOtherPluginVersionRoot,
	claudePluginCacheFolder,
	claudePluginCacheVersionFolder,
	chooseServerEntryName,
	detectHosts,
	entryTargetsOtherPluginVersion,
	entryTargetsServerRoot,
	expandHomeVariable,
	getHostTarget,
	getServersAtPath,
	hostConfigLocations,
	hostConfigPath,
	hostFromClientName,
	hostSkillReferencesPath,
	HOST_TARGETS,
	mergeServerEntry,
	parseFrontmatter,
	parseHostSelection,
	parseJsonc,
	projectEntrySlug,
	renderCursorRule,
	renderHostSkillFile,
	renderKiroSteering,
	resolveHostAlias,
	resolveHostRoot,
	rewriteSkillReferencePaths,
	stripJsoncComments,
	type HostDetection,
	type HostEnv,
} from "./hosts.js";

function tempDir(): string {
	return fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-hosts-"));
}

// ─── JSONC ────────────────────────────────────────────────────

test("parseJsonc strips line and block comments", () => {
	const input = `{
		// a line comment
		"servers": {
			/* a block
			   comment */
			"unity-mcp": { "command": "npx" }
		}
	}`;
	const result = parseJsonc(input);
	assert.equal(result.hadComments, true);
	assert.deepEqual(result.value, { servers: { "unity-mcp": { command: "npx" } } });
});

test("parseJsonc does not treat // inside a string as a comment", () => {
	const result = parseJsonc('{"url":"https://example.com/x","note":"a /* b */ c"}');
	assert.equal(result.hadComments, false);
	assert.deepEqual(result.value, { url: "https://example.com/x", note: "a /* b */ c" });
});

test("parseJsonc honours backslash escapes inside strings", () => {
	// The escaped quote must not end the string, or the trailing // would be
	// mistaken for a comment and the rest of the value eaten.
	const result = parseJsonc('{"a":"say \\" // not a comment"}');
	assert.equal(result.value.a, 'say " // not a comment');
	assert.equal(result.hadComments, false);
});

test("parseJsonc strips trailing commas in objects and arrays", () => {
	const result = parseJsonc('{"a":[1,2,],"b":{"c":1,},}');
	assert.deepEqual(result.value, { a: [1, 2], b: { c: 1 } });
});

// Regression: a regex over the output stripped commas inside strings,
// silently rewriting other servers' args in the user's config.
test("parseJsonc keeps commas inside strings that look like trailing commas", () => {
	const result = parseJsonc('{"args":["[a, ]", "{b,}", "c,\\n]"],}');
	assert.deepEqual(result.value, { args: ["[a, ]", "{b,}", "c,\n]"] });
	// Trailing comma separated from the bracket by a comment is still dropped.
	assert.deepEqual(parseJsonc('{"a":[1, /* x */ ], // y\n}').value, { a: [1] });
});

test("parseJsonc reports hadComments as false for plain JSON", () => {
	assert.equal(parseJsonc('{"a":1}').hadComments, false);
});

test("parseJsonc tolerates a BOM", () => {
	assert.deepEqual(parseJsonc('\uFEFF{"a":1}').value, { a: 1 });
});

test("stripJsoncComments preserves newlines so line numbers stay meaningful", () => {
	const { text } = stripJsoncComments("{\n// x\n\"a\":1\n}");
	assert.equal(text.split("\n").length, 4);
});

test("parseJsonc still throws on genuinely malformed JSON", () => {
	assert.throws(() => parseJsonc('{ "servers": '));
});

// Regression: a hand-written block with comments, as an earlier install guide
// showed it, was rejected by the old plain JSON.parse.
test("parseJsonc accepts a hand-written JSONC block with comments", () => {
	const installMdBlock = `// NOTE: VS Code substitutes \`\${userHome}\` in the \`cwd\` field, but NOT inside
// the \`args\` array — putting the path in args makes npx fail with ENOENT.
{
  "servers": {
    // ── Unity MCP ──
    "unity-mcp": {
      "type": "stdio",
      "command": "npx",
      "args": ["tsx", "src/server.ts"],
      "cwd": "\${userHome}/servers/unity-mcp"
    }
  }
}`;
	const result = parseJsonc(installMdBlock);
	assert.equal(result.hadComments, true);
	const servers = result.value.servers as Record<string, unknown>;
	assert.ok(servers["unity-mcp"]);
});

// ─── Server entry ─────────────────────────────────────────────

test("buildUnityServerConfig emits type only where the host wants it", () => {
	const root = "/home/u/servers/unity-mcp";
	const vscode = buildUnityServerConfig(getHostTarget("vscode"), root);
	const cursor = buildUnityServerConfig(getHostTarget("cursor"), root);
	const claude = buildUnityServerConfig(getHostTarget("claude"), root);
	const kiro = buildUnityServerConfig(getHostTarget("kiro"), root);

	assert.equal(vscode.type, "stdio");
	assert.equal("type" in cursor, false);
	assert.equal(claude.type, "stdio");
	assert.equal("type" in kiro, false);

	// The launch command itself must be identical across hosts.
	assert.deepEqual(vscode.command, cursor.command);
	assert.deepEqual(vscode.args, cursor.args);
	assert.deepEqual(vscode.args, claude.args);
	assert.deepEqual(vscode.args, kiro.args);
});

// ─── Kiro ─────────────────────────────────────────────────────

test("kiro host writes .kiro/settings/mcp.json keyed by mcpServers", () => {
	const kiro = getHostTarget("kiro");
	assert.deepEqual(kiro.mcpConfigRelPath, [".kiro", "settings", "mcp.json"]);
	assert.equal(kiro.serversKey, "mcpServers");
	assert.equal(kiro.skillDelivery, "kiro-steering");
	assert.deepEqual(kiro.skillTargetRelPath, [".kiro", "steering", "unity-mcp.md"]);
	assert.equal(kiro.agentSourceFile, undefined, "Kiro ships no worker agent");
	assert.ok(kiro.noAgentReason);
});

test("kiro server entry is the minimal command/args/env shape", () => {
	const entry = buildUnityServerConfig(getHostTarget("kiro"), "/home/u/servers/unity-mcp", "/home/u/game");
	assert.deepEqual(Object.keys(entry).sort(), ["args", "command", "env"]);
	assert.equal("disabled" in entry, false);
	assert.equal("autoApprove" in entry, false);
});

test("mergeServerEntry keeps Kiro's disabled and autoApprove keys the user set", () => {
	const existing = {
		command: "npx",
		args: ["old"],
		disabled: false,
		autoApprove: ["unity_get_status"],
		env: { UNITY_MCP_DISABLED_TOOLS: "foo" },
	};
	const next = buildUnityServerConfig(getHostTarget("kiro"), "/root", "/proj");
	const merged = mergeServerEntry(existing, next);

	assert.equal(merged.disabled, false);
	assert.deepEqual(merged.autoApprove, ["unity_get_status"]);
	assert.deepEqual(merged.args, next.args, "our args win");
	const env = merged.env as Record<string, string>;
	assert.equal(env.UNITY_MCP_DISABLED_TOOLS, "foo");
	// path.resolve prefixes a drive letter on Windows; compare the resolved form.
	assert.equal(env.UNITY_PROJECT_PATH, path.resolve("/proj").split(path.sep).join("/"));
	assert.equal("type" in merged, false);
});

test("renderKiroSteering puts inclusion frontmatter first and drops the source frontmatter", () => {
	const steering = renderKiroSteering('---\nname: unity-mcp\ndescription: Drive the Unity Editor\n---\n# Unity MCP\n\nBody text.\n');

	// Kiro requires the frontmatter to be the very first content in the file.
	assert.ok(steering.startsWith("---\ninclusion: manual\n---\n"));
	assert.ok(steering.includes("# Unity MCP"), "body must survive");
	assert.equal(steering.includes("name: unity-mcp"), false, "source frontmatter must not leak through");
	assert.equal(steering.includes("description:"), false, "SKILL.md keys mean nothing to Kiro");
});

test("renderKiroSteering copes with a skill that has no frontmatter", () => {
	const steering = renderKiroSteering("# Bare\n");
	assert.ok(steering.startsWith("---\ninclusion: manual\n---\n"));
	assert.ok(steering.endsWith("# Bare\n"));
});

test("renderHostSkillFile dispatches per delivery and returns null for skills-dir hosts", () => {
	const skill = "---\ndescription: D\n---\n# S\n";
	assert.match(renderHostSkillFile(getHostTarget("cursor"), skill) ?? "", /alwaysApply: false/);
	assert.match(renderHostSkillFile(getHostTarget("kiro"), skill) ?? "", /inclusion: manual/);
	assert.equal(renderHostSkillFile(getHostTarget("vscode"), skill), null);
	assert.equal(renderHostSkillFile(getHostTarget("claude"), skill), null);
});

test("parseHostSelection accepts kiro and its alias", () => {
	assert.deepEqual(parseHostSelection("kiro", NO_DETECTION).hosts, ["kiro"]);
	assert.deepEqual(parseHostSelection(["Kiro-IDE"], NO_DETECTION).hosts, ["kiro"]);
	assert.deepEqual(parseHostSelection("kiro,cursor", NO_DETECTION).hosts, ["cursor", "kiro"]);
});

test("detectHosts recognises a .kiro workspace folder", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		fs.mkdirSync(path.join(root, ".kiro", "specs"), { recursive: true });
		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(detection.hosts, ["kiro"]);
		assert.equal(detection.source, "project-markers");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("detectHosts orders kiro after cursor and claude when several are present", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		fs.mkdirSync(path.join(root, ".kiro"), { recursive: true });
		fs.mkdirSync(path.join(root, ".cursor"), { recursive: true });
		fs.writeFileSync(path.join(root, ".cursor", "environment.json"), "{}");
		fs.writeFileSync(path.join(root, "CLAUDE.md"), "# hi");
		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(detection.hosts, ["cursor", "claude", "kiro"]);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("detectHosts finds kiro from a home marker and from the connected client", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		fs.mkdirSync(path.join(home, ".kiro"), { recursive: true });
		const fromHome = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(fromHome.hosts, ["kiro"]);
		assert.equal(fromHome.source, "home-markers");

		const fromClient = detectHosts({ hostRoot: root, homeDir: home, clientName: "Kiro" });
		assert.deepEqual(fromClient.hosts, ["kiro"]);
		assert.equal(fromClient.source, "client-info");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("mergeServerEntry keeps user env keys while updating ours", () => {
	const existing = {
		command: "npx",
		cwd: "/somewhere/custom",
		env: { UNITY_MCP_DISABLED_TOOLS: "foo", UNITY_PROJECT_PATH: "/old/project" },
	};
	const next = {
		command: "npx",
		args: ["--prefix", "/root", "tsx", "/root/src/server.ts"],
		env: { UNITY_PROJECT_PATH: "/new/project" },
	};

	const merged = mergeServerEntry(existing, next);
	const env = merged.env as Record<string, string>;
	assert.equal(env.UNITY_MCP_DISABLED_TOOLS, "foo", "user's extra env key must survive");
	assert.equal(env.UNITY_PROJECT_PATH, "/new/project", "our key wins");
	assert.equal(merged.cwd, "/somewhere/custom", "unknown user keys survive");
	assert.deepEqual(merged.args, next.args);
});

test("mergeServerEntry drops a stale type when the host does not emit one", () => {
	const merged = mergeServerEntry({ type: "stdio", command: "npx" }, { command: "npx" });
	assert.equal("type" in merged, false);
});

test("entryTargetsServerRoot matches the absolute-args form we write", () => {
	const root = "/home/u/servers/unity-mcp";
	const entry = buildUnityServerConfig(getHostTarget("vscode"), root);
	assert.deepEqual([entry.command, entry.args], ["node", [`${root}/bin/launch.cjs`]], "the launcher, like the Claude plugin's .mcp.json");
	assert.equal(entryTargetsServerRoot(entry, root), true);
});

test("entryTargetsServerRoot still owns the npx + tsx form earlier releases wrote, and the launcher in every spelling", () => {
	const root = "C:/Users/u/servers/unity-mcp";
	assert.equal(entryTargetsServerRoot({ command: "npx", args: ["--prefix", root, "tsx", `${root}/src/server.ts`] }, root), true);
	assert.equal(entryTargetsServerRoot({ command: "node", args: ["C:\\Users\\U\\servers\\unity-mcp\\bin\\launch.cjs"] }, root), true, "backslashes and case, as Codex's config.toml has it");
	assert.equal(entryTargetsServerRoot({ command: "node", args: ["bin/launch.cjs"], cwd: root }, root), true);
	assert.equal(entryTargetsServerRoot({ command: "node", args: ["${userHome}/servers/unity-mcp/bin/launch.cjs"] }, root), true);
	assert.equal(entryTargetsServerRoot({ command: "node", args: ["D:/forks/servers/unity-mcp/bin/launch.cjs"] }, root), false, "another clone's launcher is not ours");
	assert.equal(entryTargetsServerRoot({ command: "node", args: ["${CLAUDE_PLUGIN_ROOT}/bin/launch.cjs"] }, root), false, "the Claude plugin's own entry is not this install");
});

// Regression: the documented cwd-style entry used to read as unconfigured and
// then get silently overwritten on every install.
test("entryTargetsServerRoot matches the cwd-style form the install guide documents", () => {
	const root = "/home/u/servers/unity-mcp";
	const entry = { type: "stdio", command: "npx", args: ["tsx", "src/server.ts"], cwd: root };
	assert.equal(entryTargetsServerRoot(entry, root), true);
});

test("entryTargetsServerRoot is case-insensitive on Windows-style paths", () => {
	const root = "C:\\Users\\Someone\\servers\\unity-mcp";
	const entry = { command: "npx", args: ["tsx", "c:/users/someone/servers/unity-mcp/src/server.ts"] };
	assert.equal(entryTargetsServerRoot(entry, root), true);
});

test("entryTargetsServerRoot tolerates an unexpanded ${userHome} variable", () => {
	const root = "/home/u/servers/unity-mcp";
	const entry = { command: "npx", args: ["tsx", "${userHome}/servers/unity-mcp/src/server.ts"] };
	assert.equal(entryTargetsServerRoot(entry, root), true);
});

// Regression: the last-two-segments fallback matched ANY clone sharing
// the tail, so another checkout's entry was overwritten without force.
test("entryTargetsServerRoot rejects a different clone sharing the path tail", () => {
	const root = "C:/Users/u/workspace/servers/unity-mcp";
	const otherArgs = { command: "npx", args: ["--prefix", "D:/forks/servers/unity-mcp", "tsx", "D:/forks/servers/unity-mcp/src/server.ts"] };
	assert.equal(entryTargetsServerRoot(otherArgs, root), false);
	const otherCwd = { command: "npx", args: ["tsx", "src/server.ts"], cwd: "/srv/x/servers/unity-mcp" };
	assert.equal(entryTargetsServerRoot(otherCwd, root), false);
	// The variable forms still match.
	assert.equal(entryTargetsServerRoot({ args: ["tsx", "src/server.ts"], cwd: "${userHome}/servers/unity-mcp" }, root), true);
	assert.equal(entryTargetsServerRoot({ args: ["tsx", "~/servers/unity-mcp/src/server.ts"] }, root), true);
	assert.equal(entryTargetsServerRoot({ args: ["tsx", "%USERPROFILE%\\servers\\unity-mcp\\src\\server.ts"] }, root), true);
});

test("entryTargetsServerRoot expands a home-folder variable, so a clone directly in the home folder is ours", () => {
	// Here the trailing two segments are the home folder's own name, which a variable hides.
	for (const [root, home] of [["/home/u/unity-mcp", "/home/u"], ["C:/Users/u/unity-mcp", "C:\\Users\\u"]]) {
		assert.equal(entryTargetsServerRoot({ command: "node", args: ["bin/launch.cjs"], cwd: "${userHome}/unity-mcp" }, root, home), true, `cwd form under ${home}`);
		for (const arg of ["${userHome}/unity-mcp/bin/launch.cjs", "~/unity-mcp/bin/launch.cjs", "%USERPROFILE%\\unity-mcp\\bin\\launch.cjs", "$HOME/unity-mcp/bin/launch.cjs", "${env:USERPROFILE}/unity-mcp/bin/launch.cjs"]) {
			assert.equal(entryTargetsServerRoot({ command: "node", args: [arg] }, root, home), true, `${arg} under ${home}`);
		}
		// Another clone in the same home folder is still not ours.
		assert.equal(entryTargetsServerRoot({ command: "node", args: ["~/forks/unity-mcp/bin/launch.cjs"] }, root, home), false);
	}
	// A variable in the middle of a path is not a home folder.
	assert.equal(expandHomeVariable("/opt/${userHome}/x", "/home/u"), "/opt/${userHome}/x");
	assert.equal(expandHomeVariable("~user/x", "/home/u"), "~user/x");
});

test("entryTargetsServerRoot rejects a different server root", () => {
	const entry = { command: "npx", args: ["tsx", "/opt/other-tool/src/server.ts"] };
	assert.equal(entryTargetsServerRoot(entry, "/home/u/servers/unity-mcp"), false);
	assert.equal(entryTargetsServerRoot(null, "/home/u/servers/unity-mcp"), false);
});

// ─── Host selection ───────────────────────────────────────────

const NO_DETECTION = (): HostDetection => ({ hosts: ["vscode"], source: "default", evidence: [] });

test("parseHostSelection defaults to auto", () => {
	const selection = parseHostSelection(undefined, () => ({
		hosts: ["cursor"],
		source: "client-info",
		evidence: ["x"],
	}));
	assert.deepEqual(selection.hosts, ["cursor"]);
	assert.equal(selection.detection?.source, "client-info");
});

test("parseHostSelection normalizes aliases and casing", () => {
	assert.deepEqual(parseHostSelection(["Claude-Code"], NO_DETECTION).hosts, ["claude"]);
	assert.deepEqual(parseHostSelection("COPILOT", NO_DETECTION).hosts, ["vscode"]);
	assert.deepEqual(parseHostSelection(" cursor ", NO_DETECTION).hosts, ["cursor"]);
});

test("parseHostSelection accepts a bare string and a comma-separated string", () => {
	// MCP clients coerce array-typed args inconsistently.
	assert.deepEqual(parseHostSelection("cursor,claude", NO_DETECTION).hosts, ["cursor", "claude"]);
});

test("parseHostSelection expands all to every project-level host, in table order", () => {
	assert.deepEqual(parseHostSelection(["all"], NO_DETECTION).hosts, ["vscode", "cursor", "claude", "kiro", "codex", "gemini", "antigravity", "zed"]);
});

test("parseHostSelection returns a stable order regardless of input order", () => {
	assert.deepEqual(parseHostSelection(["claude", "vscode"], NO_DETECTION).hosts, ["vscode", "claude"]);
});

test("parseHostSelection throws on an unknown host, naming the valid values", () => {
	assert.throws(() => parseHostSelection(["nope"], NO_DETECTION), /Unknown host "nope"/);
});

// ─── Detection ────────────────────────────────────────────────

test("detectHosts falls back to vscode when there is no evidence at all", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(detection.hosts, ["vscode"]);
		assert.equal(detection.source, "default");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("detectHosts reads project markers", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		fs.writeFileSync(path.join(root, "CLAUDE.md"), "# hi");
		fs.mkdirSync(path.join(root, ".cursor"), { recursive: true });
		fs.writeFileSync(path.join(root, ".cursor", "environment.json"), "{}");

		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(detection.hosts, ["cursor", "claude"]);
		assert.equal(detection.source, "project-markers");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("detectHosts prefers the connected client over disk markers", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		// A .vscode marker present, but Cursor is the client actually connected.
		fs.mkdirSync(path.join(root, ".vscode"), { recursive: true });
		fs.writeFileSync(path.join(root, ".vscode", "settings.json"), "{}");

		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: "Cursor" });
		assert.deepEqual(detection.hosts, ["cursor"]);
		assert.equal(detection.source, "client-info");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("detectHosts uses home markers only when the project has none", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		fs.mkdirSync(path.join(home, ".claude"), { recursive: true });
		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(detection.hosts, ["claude"]);
		assert.equal(detection.source, "home-markers");
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("detectHosts honours markers a previous install wrote", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		fs.mkdirSync(path.join(root, ".claude", "skills", "unity-mcp"), { recursive: true });
		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(detection.hosts, ["claude"]);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("hostFromClientName recognises every host and rejects the unknown", () => {
	assert.equal(hostFromClientName("Visual Studio Code"), "vscode");
	assert.equal(hostFromClientName("cursor-vscode"), "cursor");
	assert.equal(hostFromClientName("claude-code"), "claude");
	assert.equal(hostFromClientName("kiro"), "kiro");
	assert.equal(hostFromClientName("some-other-client"), null);
	assert.equal(hostFromClientName(undefined), null);
});

// ─── Host root ────────────────────────────────────────────────

// Regression for the wrong-directory bug: editors read config from the folder
// they opened, which is the repo root, not the nested Unity project.
test("resolveHostRoot walks up to the git root when the Unity project is nested", () => {
	const repo = tempDir();
	try {
		fs.mkdirSync(path.join(repo, ".git"), { recursive: true });
		const project = path.join(repo, "UnityGame");
		fs.mkdirSync(project, { recursive: true });

		const resolved = resolveHostRoot(project);
		assert.equal(resolved.hostRoot, fs.realpathSync(repo) === repo ? repo : resolved.hostRoot);
		assert.equal(path.basename(resolved.hostRoot), path.basename(repo));
		assert.equal(resolved.isRepoRoot, true);
	} finally {
		fs.rmSync(repo, { recursive: true, force: true });
	}
});

test("resolveHostRoot returns the project itself when it is the git root", () => {
	const project = tempDir();
	try {
		fs.mkdirSync(path.join(project, ".git"), { recursive: true });
		const resolved = resolveHostRoot(project);
		assert.equal(resolved.hostRoot, path.resolve(project));
		assert.equal(resolved.isRepoRoot, false);
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("resolveHostRoot honours an explicit override", () => {
	const project = tempDir();
	const override = tempDir();
	try {
		const resolved = resolveHostRoot(project, override);
		assert.equal(resolved.hostRoot, path.resolve(override));
	} finally {
		fs.rmSync(project, { recursive: true, force: true });
		fs.rmSync(override, { recursive: true, force: true });
	}
});

// ─── Cursor rules ─────────────────────────────────────────────

test("parseFrontmatter lifts flat keys and strips the block from the body", () => {
	const parsed = parseFrontmatter('---\nname: unity-mcp\ndescription: "Drive Unity"\n---\n# Body\n');
	assert.equal(parsed.data.name, "unity-mcp");
	assert.equal(parsed.data.description, "Drive Unity");
	assert.equal(parsed.body, "# Body\n");
});

test("parseFrontmatter passes through a file with no frontmatter", () => {
	const parsed = parseFrontmatter("# Just a heading\n");
	assert.deepEqual(parsed.data, {});
	assert.equal(parsed.body, "# Just a heading\n");
});

test("renderCursorRule emits Cursor frontmatter and drops the source frontmatter", () => {
	const rule = renderCursorRule('---\nname: unity-mcp\ndescription: Drive the Unity Editor\n---\n# Unity MCP\n\nBody text.\n');

	assert.ok(rule.startsWith("---\n"));
	assert.match(rule, /description: "Drive the Unity Editor"/);
	assert.match(rule, /alwaysApply: false/);
	assert.match(rule, /"\*\*\/\*\.cs"/);
	assert.ok(rule.includes("# Unity MCP"), "body must survive");
	assert.equal(rule.includes("name: unity-mcp"), false, "source frontmatter must not leak through");
});

test("renderCursorRule falls back to a default description", () => {
	const rule = renderCursorRule("# No frontmatter here\n");
	assert.match(rule, /description: "Unity Editor workflows/);
});

test("rewriteSkillReferencePaths rewrites only path-shaped references/ mentions", () => {
	const body = [
		"Table in `references/tools.md`.",
		"references/domains/README.md at line start",
		"(see references/domains/ui-toolkit.md)",
		"cross-op references, references by asset path",
		"src/references/x.md and my-references/y.md and .references/z stay",
		"| `references/errors.md` | An error code |",
		"Details: `references/jobs-and-waiting.md` (read before a long call).",
		"[player commands](references/dev-players.md)",
	].join("\n");
	const out = rewriteSkillReferencePaths(body, ".cursor\\unity-mcp\\references\\");
	assert.ok(out.includes("`.cursor/unity-mcp/references/tools.md`"));
	assert.ok(out.includes(".cursor/unity-mcp/references/domains/README.md at line start"));
	assert.ok(out.includes("(see .cursor/unity-mcp/references/domains/ui-toolkit.md)"));
	assert.ok(out.includes("cross-op references, references by asset path"), "prose is untouched");
	assert.ok(out.includes("src/references/x.md and my-references/y.md and .references/z stay"));
	assert.ok(out.includes("| `.cursor/unity-mcp/references/errors.md` | An error code |"), "an index row");
	assert.ok(out.includes("Details: `.cursor/unity-mcp/references/jobs-and-waiting.md` (read before a long call)."), "a section pointer");
	assert.ok(out.includes("[player commands](.cursor/unity-mcp/references/dev-players.md)"), "a link target");
});

test("single-file skill hosts point their references at a sidecar folder outside rules/steering", () => {
	const skill = "---\ndescription: D\n---\n# S\nSee `references/domains/README.md`.\n";
	const cursor = getHostTarget("cursor");
	const kiro = getHostTarget("kiro");
	assert.deepEqual(cursor.skillReferencesRelPath, [".cursor", "unity-mcp", "references"]);
	assert.deepEqual(kiro.skillReferencesRelPath, [".kiro", "unity-mcp", "references"]);
	assert.ok((renderHostSkillFile(cursor, skill) ?? "").includes("`.cursor/unity-mcp/references/domains/README.md`"));
	assert.ok((renderHostSkillFile(kiro, skill) ?? "").includes("`.kiro/unity-mcp/references/domains/README.md`"));
	assert.equal(hostSkillReferencesPath("/root", getHostTarget("claude")), null, "directory hosts copy references in place");
	assert.equal(hostSkillReferencesPath("/root", cursor), path.join("/root", ".cursor", "unity-mcp", "references"));
	for (const host of HOST_TARGETS) {
		const rendered = host.skillDelivery === "cursor-rules" || host.skillDelivery === "kiro-steering";
		assert.equal(Boolean(host.skillReferencesRelPath), rendered, `${host.id}: sidecar iff the skill is rendered to one file`);
	}
});

// The bundled skill: SKILL.md loads whole, references/ is read on demand.
const bundledSkillDir = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "skills", "unity-mcp");
const markdownIn = (dir: string): string[] => fs.readdirSync(dir).filter((name) => name.endsWith(".md")).sort();

test("the bundled SKILL.md names every reference file, and the Cursor and Kiro files point each one at the sidecar", () => {
	const skill = fs.readFileSync(path.join(bundledSkillDir, "SKILL.md"), "utf8");
	const references = markdownIn(path.join(bundledSkillDir, "references"));
	const guides = markdownIn(path.join(bundledSkillDir, "references", "domains")).filter((name) => name !== "README.md");
	for (const name of ["errors.md", "jobs-and-waiting.md", "troubleshooting.md", "tools.md"]) {
		assert.ok(references.includes(name), `references/${name} ships with the skill`);
	}

	// A reference that SKILL.md does not name is never read.
	for (const name of references) assert.ok(skill.includes(`\`references/${name}\``), `SKILL.md names references/${name}`);
	assert.ok(skill.includes("`references/domains/`"), "SKILL.md names the guide folder");
	assert.ok(skill.includes("`references/domains/README.md`"), "SKILL.md names the guide index");
	for (const name of guides) assert.ok(skill.includes(`\`${name}\``), `SKILL.md's guide table names ${name}`);

	for (const id of ["cursor", "kiro"] as const) {
		const host = getHostTarget(id);
		const sidecar = (host.skillReferencesRelPath ?? []).join("/");
		const rendered = renderHostSkillFile(host, skill) ?? "";
		for (const name of references) assert.ok(rendered.includes(`\`${sidecar}/${name}\``), `${id}: ${name} points at the sidecar`);
		assert.ok(rendered.includes(`\`${sidecar}/domains/\``), `${id}: the guide folder points at the sidecar`);
		assert.equal(/(^|[^\w/.-])references\//.test(rendered), false, `${id}: no path relative to the skill folder is left`);
	}
});

test("reference files name each other relative to their own folder, so the sidecar copy keeps every link", () => {
	const referencesDir = path.join(bundledSkillDir, "references");
	const files = [
		...markdownIn(referencesDir).map((name) => path.join(referencesDir, name)),
		...markdownIn(path.join(referencesDir, "domains")).map((name) => path.join(referencesDir, "domains", name)),
	];
	const shippedNames = new Set(files.map((file) => path.basename(file)));
	for (const file of files) {
		const label = path.relative(bundledSkillDir, file).split(path.sep).join("/");
		const text = fs.readFileSync(file, "utf8");
		// Only SKILL.md is rewritten for Cursor and Kiro: a `references/…` path here would point nowhere in the copy.
		assert.equal(/(^|[^\w/.-])references\//.test(text), false, `${label}: uses a path relative to the skill folder`);
		for (const match of text.matchAll(/\]\(([^)\s#]+\.md)(?:#[^)\s]*)?\)/g)) {
			if (/^[a-z][a-z0-9+.-]*:/i.test(match[1])) continue;
			assert.ok(fs.existsSync(path.resolve(path.dirname(file), match[1])), `${label}: the link to ${match[1]} resolves`);
		}
		// A file named in backticks is a pointer too: `tools.md` inside domains/ names nothing, `../tools.md` does.
		for (const match of text.matchAll(/`((?:\.\.\/|[\w-]+\/)*[\w-]+\.md)`/g)) {
			if (!shippedNames.has(path.basename(match[1]))) continue;
			assert.ok(fs.existsSync(path.resolve(path.dirname(file), match[1])), `${label}: \`${match[1]}\` resolves from the file's own folder`);
		}
	}
});

test("every hand-written reference opens with a title and says when to read it", () => {
	const referencesDir = path.join(bundledSkillDir, "references");
	// tools.md is generated (scripts/gen-readme-tools.ts) and opens with its own notice.
	for (const name of markdownIn(referencesDir).filter((file) => file !== "tools.md")) {
		const lines = fs.readFileSync(path.join(referencesDir, name), "utf8").split(/\r?\n/);
		assert.match(lines[0], /^# \S/, `${name}: the first line is its title`);
		assert.match(lines.slice(1, 12).join(" "), /\bRead (this|a rule here) (when|before|on)\b/, `${name}: the opening says when to read it`);
	}
});

// ─── Added hosts ──────────────────────────────────────────────

function fakeEnv(platform: NodeJS.Platform, home: string, vars: Record<string, string> = {}): HostEnv {
	return { homeDir: home, platform, vars };
}

test("hostFromClientName maps the clientInfo names the new hosts send", () => {
	assert.equal(hostFromClientName("codex-mcp-client"), "codex");
	assert.equal(hostFromClientName("gemini-cli-mcp-client"), "gemini");
	assert.equal(hostFromClientName("Zed"), "zed");
	assert.equal(hostFromClientName("Cline"), "cline");
	assert.equal(hostFromClientName("@cline/core"), "cline");
	assert.equal(hostFromClientName("claude-ai"), "claude-desktop");
	assert.equal(hostFromClientName("copilot-cli"), "copilot-cli");
	assert.equal(hostFromClientName("Windsurf"), "windsurf");
	assert.equal(hostFromClientName("windsurf-client"), "windsurf");
	assert.equal(hostFromClientName("antigravity"), "antigravity");
	// Insiders, OSS builds and the hyphenated name are the vscode host; Claude Code stays claude.
	assert.equal(hostFromClientName("Visual Studio Code - Insiders"), "vscode");
	assert.equal(hostFromClientName("Visual-Studio-Code"), "vscode");
	assert.equal(hostFromClientName("Code - OSS"), "vscode");
	// Older Copilot CLI builds sent "github-copilot-developer"; other Copilot plugins are not VS Code.
	assert.equal(hostFromClientName("github-copilot-developer"), "copilot-cli");
	assert.notEqual(hostFromClientName("JetBrains-IU-copilot-intellij"), "vscode");
	assert.equal(hostFromClientName("antigravity-client"), "antigravity");
	assert.equal(hostFromClientName("claude-code"), "claude");
	assert.equal(hostFromClientName("zedd-thing"), null, "zed needs a word boundary");
});

test("parseHostSelection: all excludes machine-wide hosts; naming one makes it explicit", () => {
	const all = parseHostSelection("all", NO_DETECTION);
	for (const id of ["windsurf", "cline", "claude-desktop", "copilot-cli"] as const) {
		assert.equal(all.hosts.includes(id), false, id);
	}
	assert.deepEqual(all.explicit, []);

	const named = parseHostSelection(["all", "claude-desktop"], NO_DETECTION);
	assert.ok(named.hosts.includes("claude-desktop"));
	assert.deepEqual(named.explicit, ["claude-desktop"]);

	const detected = parseHostSelection("auto", () => ({ hosts: ["windsurf"], source: "client-info", evidence: [] }));
	assert.deepEqual(detected.hosts, ["windsurf"]);
	assert.deepEqual(detected.explicit, [], "a detected client is not an explicit request");
});

test("parseHostSelection accepts the new aliases", () => {
	assert.deepEqual(parseHostSelection("vscode-insiders", NO_DETECTION).hosts, ["vscode"]);
	assert.deepEqual(parseHostSelection("gemini-cli", NO_DETECTION).hosts, ["gemini"]);
	assert.deepEqual(parseHostSelection("devin", NO_DETECTION).hosts, ["windsurf"]);
	assert.deepEqual(parseHostSelection("claude-ai", NO_DETECTION).hosts, ["claude-desktop"]);
	assert.deepEqual(parseHostSelection("github-copilot-cli", NO_DETECTION).hosts, ["copilot-cli"]);
	assert.equal(resolveHostAlias(" Codex-CLI "), "codex");
	assert.equal(resolveHostAlias("emacs"), null);
});

test("project-level hosts resolve under the host root", () => {
	const env = fakeEnv("linux", "/home/u");
	assert.equal(hostConfigPath("/repo", getHostTarget("codex"), env), path.join("/repo", ".codex", "config.toml"));
	assert.equal(hostConfigPath("/repo", getHostTarget("gemini"), env), path.join("/repo", ".gemini", "settings.json"));
	assert.equal(hostConfigPath("/repo", getHostTarget("antigravity"), env), path.join("/repo", ".agents", "mcp_config.json"));
	assert.equal(hostConfigPath("/repo", getHostTarget("zed"), env), path.join("/repo", ".zed", "settings.json"));
	assert.equal(getHostTarget("codex").format, "toml");
	assert.equal(getHostTarget("zed").serversKey, "context_servers");
});

test("claude-desktop config path per OS, including the Store (MSIX) build", () => {
	const home = tempDir();
	try {
		const host = getHostTarget("claude-desktop");
		const win = fakeEnv("win32", home, { APPDATA: path.join(home, "Roaming"), LOCALAPPDATA: path.join(home, "Local") });
		assert.equal(hostConfigPath("/ignored", host, win), path.join(home, "Roaming", "Claude", "claude_desktop_config.json"));
		assert.equal(hostConfigPath("/ignored", host, fakeEnv("darwin", "/Users/u")), path.join("/Users/u", "Library", "Application Support", "Claude", "claude_desktop_config.json"));
		assert.equal(hostConfigPath("/ignored", host, fakeEnv("linux", "/home/u", { XDG_CONFIG_HOME: "/xdg" })), path.join("/xdg", "Claude", "claude_desktop_config.json"));

		fs.mkdirSync(path.join(home, "Local", "Packages", "Claude_pzs8sxrjxfjjc"), { recursive: true });
		assert.equal(
			hostConfigPath("/ignored", host, win),
			path.join(home, "Local", "Packages", "Claude_pzs8sxrjxfjjc", "LocalCache", "Roaming", "Claude", "claude_desktop_config.json"),
		);
	} finally {
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("windsurf writes the Devin path, or the legacy Codeium file when that is all there is", () => {
	const home = tempDir();
	try {
		const host = getHostTarget("windsurf");
		const linux = fakeEnv("linux", home);
		assert.equal(hostConfigPath("/r", host, linux), path.join(home, ".config", "devin", "mcp_config.json"));
		const win = fakeEnv("win32", home, { APPDATA: path.join(home, "Roaming") });
		assert.equal(hostConfigPath("/r", host, win), path.join(home, "Roaming", "devin", "mcp_config.json"));

		const legacy = path.join(home, ".codeium", "windsurf", "mcp_config.json");
		fs.mkdirSync(path.dirname(legacy), { recursive: true });
		fs.writeFileSync(legacy, "{}");
		assert.equal(hostConfigPath("/r", host, linux), legacy, "un-updated Windsurf");

		fs.mkdirSync(path.join(home, ".config", "devin"), { recursive: true });
		assert.equal(hostConfigPath("/r", host, linux), path.join(home, ".config", "devin", "mcp_config.json"), "Devin wins once it exists");
	} finally {
		fs.rmSync(home, { recursive: true, force: true });
	}
});

test("cline and copilot-cli honour their override variables", () => {
	const cline = getHostTarget("cline");
	assert.equal(hostConfigPath("/r", cline, fakeEnv("linux", "/home/u")), path.join("/home/u", ".cline", "data", "settings", "cline_mcp_settings.json"));
	assert.equal(hostConfigPath("/r", cline, fakeEnv("linux", "/home/u", { CLINE_DIR: "/c" })), path.join("/c", "data", "settings", "cline_mcp_settings.json"));
	assert.equal(hostConfigPath("/r", cline, fakeEnv("linux", "/home/u", { CLINE_DATA_DIR: "/d" })), path.join("/d", "settings", "cline_mcp_settings.json"));
	assert.equal(hostConfigPath("/r", cline, fakeEnv("linux", "/home/u", { CLINE_MCP_SETTINGS_PATH: "/x.json" })), "/x.json");

	const copilot = getHostTarget("copilot-cli");
	assert.equal(hostConfigPath("/r", copilot, fakeEnv("linux", "/home/u")), path.join("/home/u", ".copilot", "mcp-config.json"));
	assert.equal(hostConfigPath("/r", copilot, fakeEnv("linux", "/home/u", { COPILOT_HOME: "/ch" })), path.join("/ch", "mcp-config.json"));
});

test("codex user config follows CODEX_HOME", () => {
	const locations = hostConfigLocations("/repo", getHostTarget("codex"), fakeEnv("linux", "/home/u", { CODEX_HOME: "/codex" }));
	assert.deepEqual(locations.map((l) => l.path), [path.join("/repo", ".codex", "config.toml"), path.join("/codex", "config.toml")]);
	assert.ok(locations.every((l) => l.format === "toml"));
});

test("copilot-cli entries are type local and get tools:[\"*\"] only when unset", () => {
	const host = getHostTarget("copilot-cli");
	const next = buildUnityServerConfig(host, "/root", "/proj");
	assert.equal(next.type, "local");
	assert.deepEqual(mergeServerEntry(undefined, next, host.entryDefaults).tools, ["*"]);
	const narrowed = mergeServerEntry({ command: "npx", tools: ["unity_get_status"] }, next, host.entryDefaults);
	assert.deepEqual(narrowed.tools, ["unity_get_status"], "a user's narrowed allowlist survives");
});

test("every host cites a source and new hosts deliver the skill to the shared .agents folder", () => {
	for (const host of HOST_TARGETS) {
		assert.ok(host.sources.length > 0, host.id);
		assert.equal(host.scope === "user", typeof host.userConfigPath === "function", `${host.id} scope/path`);
		assert.equal(host.skillDelivery === "none", Boolean(host.noSkillReason), `${host.id} noSkillReason`);
	}
	for (const id of ["codex", "gemini", "antigravity", "zed", "windsurf", "cline"] as const) {
		assert.deepEqual(getHostTarget(id).skillTargetRelPath, [".agents", "skills", "unity-mcp"], id);
	}
	assert.equal(renderHostSkillFile(getHostTarget("claude-desktop"), "# S\n"), null);
});

test("chooseServerEntryName: project configs always use unity-mcp", () => {
	const servers = { "unity-mcp": { command: "npx", args: ["/elsewhere/src/server.ts"] } };
	assert.deepEqual(chooseServerEntryName(servers, "project", "/srv/unity-mcp", "/work/Game"), { name: "unity-mcp", reason: "default" });
});

test("chooseServerEntryName: user configs get one entry per project", () => {
	const root = "/srv/unity-mcp";
	const ours = (project: string) => ({ ...buildUnityServerConfig(getHostTarget("claude-desktop"), root, project) });

	assert.equal(chooseServerEntryName({}, "user", root, "/work/Game").name, "unity-mcp");
	// Re-run for the same project reuses its entry, whatever it is called.
	assert.deepEqual(
		chooseServerEntryName({ "unity-mcp": ours("/work/Other"), "unity-mcp-game": ours("/work/Game") }, "user", root, "/work/Game"),
		{ name: "unity-mcp-game", reason: "existing-entry" },
	);
	// "unity-mcp" serves another project: add a per-project entry, leave it alone.
	assert.deepEqual(
		chooseServerEntryName({ "unity-mcp": ours("/work/Other") }, "user", root, "/work/My Game!"),
		{ name: "unity-mcp-my-game", reason: "per-project" },
	);
	// Per-project name taken too: disambiguate with a stable hash.
	const crowded = { "unity-mcp": ours("/work/Other"), "unity-mcp-game": ours("/elsewhere/Game") };
	const taken = chooseServerEntryName(crowded, "user", root, "/work/Game");
	assert.match(taken.name, /^unity-mcp-game-[0-9a-f]{6}$/);
	assert.equal(taken.name, chooseServerEntryName(crowded, "user", root, "/work/Game").name);
	assert.equal(projectEntrySlug("/x/Ünïty_Proj 2"), "unity-proj-2");
});

test("getServersAtPath matches per-project keys spelled differently", () => {
	const root = path.resolve("/work/Game");
	const config = { projects: { [root.split(path.sep).join("/").toUpperCase()]: { mcpServers: { a: { command: "x" } } } } };
	assert.deepEqual(getServersAtPath(config, ["projects", root, "mcpServers"]), { a: { command: "x" } });
	assert.equal(getServersAtPath(config, ["projects", path.resolve("/work/Other"), "mcpServers"]), null);
	assert.equal(getServersAtPath({ mcpServers: [] }, ["mcpServers"]), null);
});

test("detectHosts recognises codex, zed and gemini workspaces", () => {
	const root = tempDir();
	const home = tempDir();
	try {
		fs.mkdirSync(path.join(root, ".codex"));
		fs.mkdirSync(path.join(root, ".zed"));
		fs.writeFileSync(path.join(root, "GEMINI.md"), "# g");
		const detection = detectHosts({ hostRoot: root, homeDir: home, clientName: undefined });
		assert.deepEqual(detection.hosts, ["codex", "gemini", "zed"]);
	} finally {
		fs.rmSync(root, { recursive: true, force: true });
		fs.rmSync(home, { recursive: true, force: true });
	}
});

// ─── Claude Code config folder and plugin cache ───────────────

test("Claude Code's config folder is $CLAUDE_CONFIG_DIR when set, else ~/.claude", () => {
	const home = path.resolve("/home/me");
	assert.equal(claudeConfigDir(fakeEnv("linux", home)), path.join(home, ".claude"));
	assert.equal(claudeConfigDir(fakeEnv("linux", home, { CLAUDE_CONFIG_DIR: "  " })), path.join(home, ".claude"), "a blank value is unset");
	assert.equal(claudeConfigDir(fakeEnv("linux", home, { CLAUDE_CONFIG_DIR: path.resolve("/cfg/claude") })), path.resolve("/cfg/claude"));
});

test("the plugin cache is recognised by its plugins/cache/<marketplace>/<plugin>/<version> segments under any config folder", () => {
	const win = path.win32;
	// Written with forward slashes; path.win32.normalize turns them into backslashes.
	for (const root of [
		"C:/Users/me/.claude/plugins/cache/unity-mcp/unity-mcp/1.0.0",
		"D:/ClaudeConfig/plugins/cache/unity-mcp/unity-mcp/1.0.0",
		"C:/users/me/.claude/Plugins/Cache/unity-mcp/unity-mcp/1.0.0",
	].map((p) => win.normalize(p))) {
		assert.equal(claudePluginCacheVersionFolder(root, win), root, root);
		assert.equal(claudePluginCacheVersionFolder(win.join(root, "unity-plugin"), win), root, "a folder inside a version folder");
		assert.equal(claudePluginCacheFolder(root, {}, win), root, "no CLAUDE_PLUGIN_ROOT needed");
	}
	const posix = path.posix;
	assert.equal(claudePluginCacheVersionFolder("/home/me/.config/claude/plugins/cache/m/p/1.0.0", posix), "/home/me/.config/claude/plugins/cache/m/p/1.0.0");
	for (const root of [
		"C:/work/unity-mcp",
		"C:/Users/me/.claude/plugins/cache/unity-mcp",
		"C:/Users/me/.claude/plugins/cache/unity-mcp/unity-mcp",
		"C:/Users/me/.claude/plugins/marketplaces/unity-mcp/unity-mcp/1.0.0",
	].map((p) => win.normalize(p))) {
		assert.equal(claudePluginCacheVersionFolder(root, win), null, root);
		assert.equal(claudePluginCacheFolder(root, {}, win), null, root);
	}
});

test("CLAUDE_PLUGIN_ROOT marks a plugin install only for a folder in the plugin cache that holds the server root", () => {
	const win = path.win32;
	const pluginRoot = win.normalize("E:/cfg/plugins/cache/m/unity-mcp/1.0.0");
	assert.equal(claudePluginCacheFolder(pluginRoot, { CLAUDE_PLUGIN_ROOT: pluginRoot }, win), pluginRoot);
	const otherSpelling = win.normalize("e:/CFG/plugins/cache/m/unity-mcp/1.0.0/");
	assert.equal(claudePluginCacheFolder(pluginRoot, { CLAUDE_PLUGIN_ROOT: otherSpelling }, win), win.resolve(otherSpelling), "case and a trailing separator do not matter");
	assert.equal(claudePluginCacheFolder(win.join(pluginRoot, "inner"), { CLAUDE_PLUGIN_ROOT: pluginRoot }, win), pluginRoot);
	assert.equal(claudePluginCacheFolder(win.normalize("C:/work/unity-mcp"), { CLAUDE_PLUGIN_ROOT: pluginRoot }, win), null, "another plugin's root says nothing about this server");
	assert.equal(claudePluginCacheFolder(win.normalize("E:/cfg/plugins/cache/m/unity-mcp-other"), { CLAUDE_PLUGIN_ROOT: win.normalize("E:/cfg/plugins/cache/m/unity-mcp") }, win), null, "a sibling with the same prefix is not inside");
	// `claude --plugin-dir <clone>` sets CLAUDE_PLUGIN_ROOT for a working copy, which no plugin update removes.
	const clone = win.normalize("C:/work/unity-mcp");
	assert.equal(claudePluginCacheFolder(clone, { CLAUDE_PLUGIN_ROOT: clone }, win), null, "a --plugin-dir working copy is not the plugin cache");
});

test("an entry that starts the server from another version folder of the same Claude Code plugin is ours, nothing else in the cache is", () => {
	const cache = "C:/Users/u/.claude/plugins/cache/unity-mcp/unity-mcp";
	const root = `${cache}/1.0.0`;
	const ours = (entry: unknown, serverRoot = root) => [entryTargetsOtherPluginVersion(entry, serverRoot, "C:/Users/u"), entryTargetsServerRoot(entry, serverRoot, "C:/Users/u")];
	// What a re-run finds after a plugin update: the entry written from the previous version.
	for (const entry of [
		{ command: "node", args: [`${cache}/0.9.0/bin/launch.cjs`] },
		{ command: "node", args: ["C:\\Users\\U\\.claude\\plugins\\cache\\unity-mcp\\unity-mcp\\0.9.0\\bin\\launch.cjs"] },
		{ command: "node", args: ["${userHome}/.claude/plugins/cache/unity-mcp/unity-mcp/0.9.0/bin/launch.cjs"] },
		{ command: "node", args: ["bin/launch.cjs"], cwd: `${cache}/0.9.0` },
		{ command: "npx", args: ["--prefix", `${cache}/0.9.0`, "tsx", `${cache}/0.9.0/src/server.ts`] },
	]) {
		assert.deepEqual(ours(entry), [true, true], JSON.stringify(entry));
	}
	// Under $CLAUDE_CONFIG_DIR the config folder has another name.
	assert.deepEqual(ours({ command: "node", args: ["D:/cfg/plugins/cache/m/unity-mcp/0.9.0/bin/launch.cjs"] }, "D:/cfg/plugins/cache/m/unity-mcp/1.0.0"), [true, true]);

	assert.deepEqual(ours({ command: "node", args: [`${root}/bin/launch.cjs`] }), [false, true], "the same version is this install, not another version");
	for (const other of [
		"C:/Users/u/.claude/plugins/cache/unity-mcp/other-plugin/0.9.0/bin/launch.cjs",
		"C:/Users/u/.claude/plugins/cache/someone/unity-mcp/0.9.0/bin/launch.cjs",
		"D:/cfg/plugins/cache/unity-mcp/unity-mcp/0.9.0/bin/launch.cjs",
		`${cache}/0.9.0/unity-plugin/bin/launch.cjs`,
		"C:/Users/u/servers/unity-mcp/bin/launch.cjs",
	]) {
		assert.deepEqual(ours({ command: "node", args: [other] }), [false, false], other);
	}
	assert.deepEqual(ours({ command: "node", args: [`${cache}/0.9.0/bin/launch.cjs`] }, "C:/Users/u/servers/unity-mcp"), [false, false], "a clone does not own the plugin's entries");

	// The version folder's name as written, so a case-sensitive file system finds it.
	assert.equal(entryPluginVersion({ command: "node", args: [`${cache}/0.9.0-Beta/bin/launch.cjs`] }, root, "C:/Users/u"), "0.9.0-Beta");
	assert.equal(entryPluginVersion({ command: "node", args: [`${cache}/1.0.0/bin/launch.cjs`] }, `${cache}/1.0.0`, "C:/Users/u"), null);
	assert.equal(isOtherPluginVersionRoot(`${cache}/0.9.0/`, root, "C:/Users/u"), true);
	assert.equal(isOtherPluginVersionRoot(`${cache}/0.9.0/bin`, root, "C:/Users/u"), false, "a folder inside it is not its root");
	assert.equal(isOtherPluginVersionRoot("C:/Users/u/project", root, "C:/Users/u"), false);
});

test("claudeGlobalConfigPath: $CLAUDE_CONFIG_DIR/.claude.json when that is set, else ~/.claude.json", () => {
	const homeDir = path.resolve("/home/u");
	assert.equal(claudeGlobalConfigPath({ homeDir, platform: "linux", vars: {} }), path.join(homeDir, ".claude.json"));
	const configDir = path.resolve("/cfg/claude");
	assert.equal(claudeGlobalConfigPath({ homeDir, platform: "linux", vars: { CLAUDE_CONFIG_DIR: `  ${configDir}  ` } }), path.join(configDir, ".claude.json"));
	assert.equal(path.dirname(claudeGlobalConfigPath({ homeDir, platform: "linux", vars: { CLAUDE_CONFIG_DIR: configDir } })), claudeConfigDir({ homeDir, platform: "linux", vars: { CLAUDE_CONFIG_DIR: configDir } }));
});

test("Copilot's worker agent ships from host-assets/copilot, and the package has no agents/ folder for Claude Code to load", () => {
	const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
	assert.equal(fs.existsSync(path.join(packageRoot, "agents")), false, "Claude Code loads every file in a plugin's agents/ folder as a subagent");
	const withAgent = HOST_TARGETS.filter((h) => h.agentSourceFile);
	assert.deepEqual(withAgent.map((h) => h.id), ["vscode", "copilot-cli"]);
	for (const host of withAgent) {
		assert.ok(fs.existsSync(path.join(packageRoot, "host-assets", "copilot", host.agentSourceFile ?? "")), host.id);
	}
});
