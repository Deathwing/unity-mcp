import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
	BACKUP_SUFFIX,
	backupOnce,
	codexNetworkAccessEnabled,
	enabledOwnClaudePluginId,
	readClaudeSettingsLayers,
	readHostStatus,
	scanHostCoexistence,
	writeFileAtomic,
	writeHostServerEntry,
	type WriteEntryOptions,
} from "./host-config.js";
import { getHostTarget, HOST_IDS, hostConfigPath, parseJsonc, type HostEnv, type HostId } from "./hosts.js";
import { createLocalToolRegistry } from "./local-tools.js";
import { readTomlMcpServers } from "./toml-lite.js";
import { UnityBridge } from "./unity-bridge.js";

const SERVER_ROOT = "/srv/tools/unity-mcp";

interface Sandbox {
	root: string;
	project: string;
	env: HostEnv;
	cleanup(): void;
}

/** A host root, a Unity project inside it, and an empty fake home with Windows-style app-data dirs. */
function sandbox(platform: NodeJS.Platform = "linux"): Sandbox {
	const base = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-hostcfg-"));
	const root = path.join(base, "repo");
	const project = path.join(root, "Game");
	const home = path.join(base, "home");
	fs.mkdirSync(project, { recursive: true });
	fs.mkdirSync(home, { recursive: true });
	return {
		root,
		project,
		env: { homeDir: home, platform, vars: { APPDATA: path.join(home, "Roaming"), LOCALAPPDATA: path.join(home, "Local") } },
		cleanup: () => fs.rmSync(base, { recursive: true, force: true }),
	};
}

function write(sb: Sandbox, id: HostId, extra: Partial<WriteEntryOptions> = {}) {
	return writeHostServerEntry({
		hostRoot: sb.root,
		host: getHostTarget(id),
		env: sb.env,
		serverRoot: SERVER_ROOT,
		projectPath: sb.project,
		force: false,
		...extra,
	});
}

function readJson(file: string): Record<string, any> {
	return parseJsonc(fs.readFileSync(file, "utf8")).value as Record<string, any>;
}

function seed(file: string, content: string): void {
	fs.mkdirSync(path.dirname(file), { recursive: true });
	fs.writeFileSync(file, content);
}

function leftoverTempFiles(dir: string): string[] {
	return fs.existsSync(dir) ? fs.readdirSync(dir).filter((name) => name.endsWith(".tmp")) : [];
}

// ─── Primitives ───────────────────────────────────────────────

test("writeFileAtomic replaces the file and leaves no temp file", () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.root, "nested", "x.json");
		writeFileAtomic(file, "one");
		writeFileAtomic(file, "two");
		assert.equal(fs.readFileSync(file, "utf8"), "two");
		assert.deepEqual(leftoverTempFiles(path.dirname(file)), []);
	} finally {
		sb.cleanup();
	}
});

// Regression: renaming over a symlinked config replaced the link with a
// regular file, forking a dotfiles-managed config.
test("writeFileAtomic writes through a symlink and keeps the link", (t) => {
	const sb = sandbox();
	try {
		const real = path.join(sb.root, "dotfiles", "mcp.json");
		const link = path.join(sb.root, "mcp.json");
		seed(real, "old");
		try {
			fs.symlinkSync(real, link, "file");
		} catch (error) {
			t.skip(`symlinks unavailable here: ${(error as NodeJS.ErrnoException).code}`);
			return;
		}
		writeFileAtomic(link, "new");
		assert.equal(fs.lstatSync(link).isSymbolicLink(), true, "still a link");
		assert.equal(fs.readFileSync(real, "utf8"), "new");
		assert.deepEqual(leftoverTempFiles(path.dirname(real)), []);
	} finally {
		sb.cleanup();
	}
});

test("writeFileAtomic preserves the file mode on POSIX", { skip: process.platform === "win32" && "no POSIX modes on Windows" }, () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.root, "secret.json");
		seed(file, "x");
		fs.chmodSync(file, 0o600);
		writeFileAtomic(file, "y");
		assert.equal(fs.statSync(file).mode & 0o777, 0o600);
	} finally {
		sb.cleanup();
	}
});

// Regression: the JSONC comment backup went to <file>.bak and clobbered
// a backup the user kept there.
test("a JSONC comment backup never overwrites the user's own .bak or an older unity-mcp backup", () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.root, ".cursor", "mcp.json");
		seed(`${file}.bak`, "user's own backup");
		seed(`${file}${BACKUP_SUFFIX}`, "older unity-mcp backup");
		const original = '// mine\n{ "mcpServers": {} }\n';
		seed(file, original);
		const result = write(sb, "cursor");
		assert.match(result.warning ?? "", /comments were dropped/);
		assert.equal(fs.readFileSync(`${file}.bak`, "utf8"), "user's own backup");
		assert.equal(fs.readFileSync(`${file}${BACKUP_SUFFIX}`, "utf8"), "older unity-mcp backup");
		assert.match(String(result.backupPath), /\.unity-mcp\..+\.bak$/);
		assert.equal(fs.readFileSync(String(result.backupPath), "utf8"), original);
	} finally {
		sb.cleanup();
	}
});

test("backupOnce keeps the very first state only", () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.root, "c.json");
		assert.equal(backupOnce(file), null, "nothing to back up yet");
		fs.writeFileSync(file, "original");
		assert.equal(backupOnce(file), `${file}${BACKUP_SUFFIX}`);
		fs.writeFileSync(file, "changed");
		assert.equal(backupOnce(file), null);
		assert.equal(fs.readFileSync(`${file}${BACKUP_SUFFIX}`, "utf8"), "original");
	} finally {
		sb.cleanup();
	}
});

// ─── JSON hosts, user level ───────────────────────────────────

for (const id of ["claude-desktop", "windsurf", "cline", "copilot-cli"] as const) {
	test(`${id}: merges into the user file, preserves unrelated entries, backs up once, re-runs clean`, () => {
		const sb = sandbox(id === "claude-desktop" ? "win32" : "linux");
		try {
			const host = getHostTarget(id);
			const file = hostConfigPath(sb.root, host, sb.env);
			assert.ok(file.startsWith(sb.env.homeDir), `${file} is under the fake home`);
			seed(file, JSON.stringify({ keep: { a: 1 }, mcpServers: { github: { command: "gh", args: ["mcp"] } } }, null, 2));

			const first = write(sb, id);
			assert.equal(first.changed, true);
			// Claude Desktop always gets a per-project name (its Code tab would let a
			// pinned "unity-mcp" shadow a project's .mcp.json entry).
			if (id === "claude-desktop") assert.match(String(first.entryName), /^unity-mcp-/);
			else assert.equal(first.entryName, "unity-mcp");
			assert.equal(first.backupPath, `${file}${BACKUP_SUFFIX}`);
			const written = readJson(file);
			assert.deepEqual(written.keep, { a: 1 });
			assert.deepEqual(written.mcpServers.github, { command: "gh", args: ["mcp"] });
			const entry = written.mcpServers[String(first.entryName)];
			assert.deepEqual([entry.command, entry.args], ["node", [`${SERVER_ROOT}/bin/launch.cjs`]]);
			assert.equal(entry.env.UNITY_PROJECT_PATH.toLowerCase(), path.resolve(sb.project).split(path.sep).join("/").toLowerCase());
			if (id === "copilot-cli") {
				assert.equal(entry.type, "local");
				assert.deepEqual(entry.tools, ["*"]);
			} else {
				assert.equal("type" in entry, false);
			}

			const backupBytes = fs.readFileSync(`${file}${BACKUP_SUFFIX}`, "utf8");
			const second = write(sb, id);
			assert.equal(second.changed, false, "idempotent");
			assert.equal(second.backupPath, undefined, "no second backup");
			assert.equal(fs.readFileSync(`${file}${BACKUP_SUFFIX}`, "utf8"), backupBytes);
			assert.deepEqual(leftoverTempFiles(path.dirname(file)), []);
		} finally {
			sb.cleanup();
		}
	});
}

test("a user-level file that does not exist yet is created without a backup", () => {
	const sb = sandbox();
	try {
		const result = write(sb, "cline");
		assert.equal(result.changed, true);
		assert.equal(result.backupPath, undefined);
		assert.ok(fs.existsSync(result.path));
	} finally {
		sb.cleanup();
	}
});

test("a second project gets its own entry in a user-level file", () => {
	const sb = sandbox();
	try {
		const other = path.join(sb.root, "Other Game");
		fs.mkdirSync(other);
		write(sb, "windsurf", { projectPath: other });
		const second = write(sb, "windsurf");
		assert.equal(second.entryName, "unity-mcp-game");
		assert.equal(second.entryNameReason, "per-project");

		const servers = readJson(second.path).mcpServers;
		assert.ok(servers["unity-mcp"].env.UNITY_PROJECT_PATH.endsWith("Other Game"), "the first project keeps its entry");
		assert.ok(servers["unity-mcp-game"].env.UNITY_PROJECT_PATH.endsWith("Game"));

		assert.equal(write(sb, "windsurf").changed, false, "re-running for either project is a no-op");
		assert.equal(write(sb, "windsurf", { projectPath: other }).changed, false);

		const status = readHostStatus(sb.root, getHostTarget("windsurf"), sb.env, SERVER_ROOT, sb.project);
		assert.equal(status.configured, true);
		assert.equal(status.entryName, "unity-mcp-game");
		assert.deepEqual(scanHostCoexistence(sb.root, getHostTarget("windsurf"), sb.env, { serverRoot: SERVER_ROOT, projectPath: sb.project }), [], "per-project entries are not duplicates");
	} finally {
		sb.cleanup();
	}
});

test("a foreign unity-mcp entry: project files refuse unless forced, user files add a per-project entry", () => {
	const sb = sandbox();
	try {
		const foreign = { command: "node", args: ["/opt/someone/unity-mcp/dist/index.js"] };

		const projectFile = path.join(sb.root, ".cursor", "mcp.json");
		seed(projectFile, JSON.stringify({ mcpServers: { "unity-mcp": foreign } }));
		const blocked = write(sb, "cursor");
		assert.equal(blocked.updated, false);
		assert.match(blocked.warning ?? "", /different install/);
		assert.deepEqual(readJson(projectFile).mcpServers["unity-mcp"], foreign);
		assert.equal(write(sb, "cursor", { force: true }).changed, true);

		// A machine-wide file is never overwritten: ours goes next to it.
		const userFile = hostConfigPath(sb.root, getHostTarget("claude-desktop"), sb.env);
		seed(userFile, JSON.stringify({ mcpServers: { "unity-mcp": foreign } }));
		const added = write(sb, "claude-desktop");
		assert.equal(added.entryName, "unity-mcp-game");
		const servers = readJson(userFile).mcpServers;
		assert.deepEqual(servers["unity-mcp"], foreign);
		assert.ok(servers["unity-mcp-game"]);
	} finally {
		sb.cleanup();
	}
});

test("an entry written from the Claude Code plugin is repointed in place after a plugin update, in a project file and in a user file", () => {
	const sb = sandbox();
	try {
		const cache = path.join(sb.env.homeDir, ".claude", "plugins", "cache", "unity-mcp", "unity-mcp");
		const previous = path.join(cache, "0.9.0");
		const current = path.join(cache, "1.0.0");
		const launcherIn = (root: string) => `${root.split(path.sep).join("/")}/bin/launch.cjs`;
		for (const id of ["cursor", "windsurf"] as const) {
			const host = getHostTarget(id);
			const first = write(sb, id, { serverRoot: previous });
			assert.equal(first.changed, true, id);
			const stale = readHostStatus(sb.root, host, sb.env, current, sb.project);
			assert.deepEqual([stale.configured, stale.otherPluginVersion, stale.entryName, stale.foreignEntry], [true, true, first.entryName, undefined], `${id}: the previous version's entry is ours, and reported as such`);

			const rerun = write(sb, id, { serverRoot: current });
			assert.deepEqual([rerun.entryName, rerun.updated, rerun.changed, rerun.warning], [first.entryName, true, true, undefined], `${id}: repointed in place, not left as another install's`);
			const servers = readJson(rerun.path)[host.serversKey];
			assert.deepEqual(Object.keys(servers), [first.entryName], `${id}: no second entry next to it`);
			assert.deepEqual(servers[first.entryName].args, [launcherIn(current)], id);
			assert.equal(readHostStatus(sb.root, host, sb.env, current, sb.project).otherPluginVersion, undefined, id);
			assert.deepEqual(scanHostCoexistence(sb.root, host, sb.env, { serverRoot: current, projectPath: sb.project }), [], `${id}: not a duplicate`);
		}
	} finally {
		sb.cleanup();
	}
});

test("every host: an entry in the old npx + tsx form is ours, and an install upgrades it in place to the launcher (user keys kept, dryRun previews it)", () => {
	const oldArgs = ["--prefix", SERVER_ROOT, "tsx", `${SERVER_ROOT}/src/server.ts`];
	const launcher = ["node", [`${SERVER_ROOT}/bin/launch.cjs`]];
	for (const id of HOST_IDS) {
		const sb = sandbox(id === "claude-desktop" ? "win32" : "linux");
		try {
			const host = getHostTarget(id);
			// What an earlier release wrote, plus a key of the user's.
			const first = write(sb, id);
			const name = String(first.entryName);
			if (host.format === "toml") {
				const text = fs.readFileSync(first.path, "utf8");
				seed(first.path, text.replace('command = "node"', 'command = "npx"').replace(/args = \[[^\]]*\]/, `args = ${JSON.stringify(oldArgs)}\nstartup_timeout_sec = 45`));
			} else {
				const config = readJson(first.path);
				Object.assign(config[host.serversKey][name], { command: "npx", args: oldArgs, userKey: "kept" });
				seed(first.path, JSON.stringify(config, null, 2));
			}
			const before = fs.readFileSync(first.path, "utf8");
			const old = readHostStatus(sb.root, host, sb.env, SERVER_ROOT, sb.project);
			assert.deepEqual([old.configured, old.outdatedEntry], [true, true], `${id}: the old form counts as configured, and is reported as the older form`);

			const preview = write(sb, id, { dryRun: true });
			assert.deepEqual([preview.entryName, preview.changed], [name, true], id);
			const previewed = preview.preview as Record<string, unknown>;
			assert.deepEqual([previewed.command, previewed.args], launcher, `${id}: dryRun shows the launcher`);
			assert.equal(fs.readFileSync(first.path, "utf8"), before, `${id}: dryRun writes nothing`);

			const upgraded = write(sb, id);
			assert.deepEqual([upgraded.entryName, upgraded.changed, upgraded.warning], [name, true, undefined], `${id}: upgraded in place, not a foreign entry`);
			const entry = host.format === "toml"
				? readTomlMcpServers(fs.readFileSync(first.path, "utf8")).servers[name] as Record<string, unknown>
				: readJson(first.path)[host.serversKey][name] as Record<string, unknown>;
			assert.deepEqual([entry.command, entry.args], launcher, id);
			if (host.format === "toml") assert.equal(entry.startup_timeout_sec, 45, `${id}: the user's key survives`);
			else assert.equal(entry.userKey, "kept", `${id}: the user's key survives`);
			assert.ok(String((entry.env as Record<string, string>).UNITY_PROJECT_PATH).endsWith("Game"), id);
			assert.equal(readHostStatus(sb.root, host, sb.env, SERVER_ROOT, sb.project).outdatedEntry, undefined, `${id}: the launcher form is current`);
			assert.equal(write(sb, id).changed, false, `${id}: re-runs clean`);
		} finally {
			sb.cleanup();
		}
	}
});

test("dryRun computes the entry and writes nothing", () => {
	const sb = sandbox();
	try {
		const result = write(sb, "copilot-cli", { dryRun: true });
		assert.equal(result.changed, true);
		assert.equal(result.updated, false);
		assert.equal((result.preview as Record<string, unknown>).type, "local");
		assert.equal(fs.existsSync(result.path), false);
	} finally {
		sb.cleanup();
	}
});

test("an unparseable user file is skipped, not overwritten", () => {
	const sb = sandbox();
	try {
		const file = hostConfigPath(sb.root, getHostTarget("cline"), sb.env);
		seed(file, "{ broken");
		const result = write(sb, "cline");
		assert.equal(result.updated, false);
		assert.match(result.warning ?? "", /not valid JSON/);
		assert.equal(fs.readFileSync(file, "utf8"), "{ broken");
	} finally {
		sb.cleanup();
	}
});

// ─── Project-level JSON hosts ─────────────────────────────────

test("zed: context_servers in .zed/settings.json, JSONC comments backed up, other settings kept", () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.root, ".zed", "settings.json");
		seed(file, '// project settings\n{\n  "tab_size": 2,\n  "context_servers": { "docs": { "command": "docs-mcp", "args": [] } },\n}\n');
		const result = write(sb, "zed");
		assert.equal(result.path, file);
		assert.match(result.warning ?? "", /comments were dropped/);
		assert.ok(fs.existsSync(`${file}${BACKUP_SUFFIX}`));
		assert.equal(fs.existsSync(`${file}.bak`), false, "never a bare .bak");
		const written = readJson(file);
		assert.equal(written.tab_size, 2);
		assert.deepEqual(written.context_servers.docs, { command: "docs-mcp", args: [] });
		assert.deepEqual(Object.keys(written.context_servers["unity-mcp"]).sort(), ["args", "command", "env"], "Zed's flat stdio shape");
		assert.equal(write(sb, "zed").changed, false);
	} finally {
		sb.cleanup();
	}
});

for (const [id, rel] of [["gemini", [".gemini", "settings.json"]], ["antigravity", [".agents", "mcp_config.json"]]] as const) {
	test(`${id}: writes mcpServers into ${rel.join("/")} and keeps other settings`, () => {
		const sb = sandbox();
		try {
			const file = path.join(sb.root, ...rel);
			seed(file, JSON.stringify({ theme: "dark", mcpServers: { other: { command: "o" } } }));
			const result = write(sb, id);
			assert.equal(result.path, file);
			assert.equal(result.backupPath, undefined, "project files are git-tracked; no backup needed");
			const written = readJson(file);
			assert.equal(written.theme, "dark");
			assert.deepEqual(written.mcpServers.other, { command: "o" });
			assert.equal(written.mcpServers["unity-mcp"].command, "node");
			assert.equal(write(sb, id).changed, false);
		} finally {
			sb.cleanup();
		}
	});
}

// ─── Codex (TOML) ─────────────────────────────────────────────

test("codex: inserts [mcp_servers.unity-mcp] into .codex/config.toml, keeping comments and other tables", () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.root, ".codex", "config.toml");
		const original = '# project codex config\nmodel = "gpt-5-codex"\n\n[mcp_servers.docs] # docs\ncommand = "docs-mcp"\n';
		seed(file, original);
		const result = write(sb, "codex");
		assert.equal(result.changed, true);
		const text = fs.readFileSync(file, "utf8");
		assert.ok(text.startsWith(original), "the user's file is a verbatim prefix");
		const servers = readTomlMcpServers(text).servers;
		assert.deepEqual([servers["unity-mcp"].command, servers["unity-mcp"].args], ["node", [`${SERVER_ROOT}/bin/launch.cjs`]]);
		assert.ok(String((servers["unity-mcp"].env as Record<string, string>).UNITY_PROJECT_PATH).endsWith("Game"));
		assert.deepEqual(servers.docs, { command: "docs-mcp" });

		const again = write(sb, "codex");
		assert.equal(again.changed, false);
		assert.equal(fs.readFileSync(file, "utf8"), text);
	} finally {
		sb.cleanup();
	}
});

test("codex: refuses an inline mcp_servers table instead of rewriting it", () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.root, ".codex", "config.toml");
		const original = 'mcp_servers = { "unity-mcp" = { command = "npx", args = [] } }\n';
		seed(file, original);
		const result = write(sb, "codex", { force: true });
		assert.equal(result.updated, false);
		assert.match(result.warning ?? "", /edit it by hand/);
		assert.equal(fs.readFileSync(file, "utf8"), original);
	} finally {
		sb.cleanup();
	}
});

test("codexNetworkAccessEnabled reads the sandbox setting; later files win", () => {
	const sb = sandbox();
	try {
		const user = path.join(sb.env.homeDir, ".codex", "config.toml");
		const project = path.join(sb.root, ".codex", "config.toml");
		assert.equal(codexNetworkAccessEnabled([user, project]), null);
		seed(user, "[sandbox_workspace_write]\nnetwork_access = true\n");
		assert.equal(codexNetworkAccessEnabled([user, project]), true);
		seed(project, "[sandbox_workspace_write]\nnetwork_access = false\n");
		assert.equal(codexNetworkAccessEnabled([user, project]), false);
	} finally {
		sb.cleanup();
	}
});

// ─── Claude Code plugin + coexistence ─────────────────────────

test("claude: skips .mcp.json while the unity-mcp plugin is enabled, unless allowDuplicate", () => {
	const pluginId = "unity-mcp@unity-mcp";
	const sb = sandbox();
	try {
		seed(path.join(sb.env.homeDir, ".claude", "settings.json"), JSON.stringify({ enabledPlugins: { [pluginId]: true } }));
		const skipped = write(sb, "claude");
		assert.equal(skipped.updated, false);
		assert.match(skipped.skipped ?? "", /plugin/);
		assert.equal(fs.existsSync(path.join(sb.root, ".mcp.json")), false);

		// A project can switch the plugin off for itself.
		seed(path.join(sb.root, ".claude", "settings.json"), JSON.stringify({ enabledPlugins: { [pluginId]: false } }));
		assert.equal(write(sb, "claude").changed, true);
	} finally {
		sb.cleanup();
	}
});

test("claude: with CLAUDE_CONFIG_DIR set, the user settings come from that folder, not ~/.claude", () => {
	const sb = sandbox();
	try {
		const configDir = path.join(sb.env.homeDir, "claude-config");
		sb.env.vars.CLAUDE_CONFIG_DIR = configDir;
		assert.equal(readClaudeSettingsLayers(sb.root, sb.env)[0].path, path.join(configDir, "settings.json"));

		// ~/.claude is not what Claude Code reads now: the plugin enabled there does not count.
		seed(path.join(sb.env.homeDir, ".claude", "settings.json"), JSON.stringify({ enabledPlugins: { "unity-mcp@unity-mcp": true } }));
		assert.equal(enabledOwnClaudePluginId(sb.root, sb.env), null);

		// Enabled in $CLAUDE_CONFIG_DIR/settings.json: no duplicate .mcp.json entry.
		seed(path.join(configDir, "settings.json"), JSON.stringify({ enabledPlugins: { "unity-mcp@unity-mcp": true } }));
		assert.equal(enabledOwnClaudePluginId(sb.root, sb.env), "unity-mcp@unity-mcp");
		const skipped = write(sb, "claude");
		assert.equal(skipped.updated, false);
		assert.match(skipped.skipped ?? "", /plugin/);
		assert.equal(fs.existsSync(path.join(sb.root, ".mcp.json")), false);

		// User and local MCP servers: $CLAUDE_CONFIG_DIR/.claude.json, not ~/.claude.json.
		const coplay = { mcpServers: { unityMCP: { command: "uvx", args: ["mcpforunityserver"] } } };
		seed(path.join(sb.env.homeDir, ".claude.json"), JSON.stringify(coplay));
		// The enabled unity-mcp plugin is reported as well; only the CoplayDev entry is under test.
		const scan = () => scanHostCoexistence(sb.root, getHostTarget("claude"), sb.env, { serverRoot: SERVER_ROOT, projectPath: sb.project })
			.map((f) => f.kind).filter((kind) => kind !== "unity-mcp-claude-plugin");
		assert.deepEqual(scan(), [], "~/.claude.json is not what Claude Code reads now");
		seed(path.join(configDir, ".claude.json"), JSON.stringify(coplay));
		assert.deepEqual(scan(), ["coplay-mcp-for-unity"]);
	} finally {
		sb.cleanup();
	}
});

test("a repointed entry loses a working folder in the replaced plugin version, in JSON and in TOML; one of the user's own is kept", () => {
	const sb = sandbox();
	try {
		const cache = path.join(sb.env.homeDir, ".claude", "plugins", "cache", "unity-mcp", "unity-mcp");
		const previous = path.join(cache, "0.9.0");
		const current = path.join(cache, "1.0.0");
		// The cwd + relative args form docs/install.md documents, written from the previous version.
		const cursorFile = hostConfigPath(sb.root, getHostTarget("cursor"), sb.env);
		seed(cursorFile, JSON.stringify({ mcpServers: { "unity-mcp": { command: "node", args: ["bin/launch.cjs"], cwd: previous, startup: 5 } } }));
		assert.equal(readHostStatus(sb.root, getHostTarget("cursor"), sb.env, current, sb.project).otherPluginVersion, true);
		const repointed = write(sb, "cursor", { serverRoot: current });
		assert.deepEqual([repointed.updated, repointed.changed], [true, true]);
		const entry = readJson(cursorFile).mcpServers["unity-mcp"];
		assert.equal(entry.cwd, undefined, "no working folder in a folder Claude Code removes");
		assert.equal(entry.startup, 5, "the user's other keys stay");
		assert.equal(readHostStatus(sb.root, getHostTarget("cursor"), sb.env, current, sb.project).otherPluginVersion, undefined);
		assert.equal(write(sb, "cursor", { serverRoot: current }).changed, false, "a second run changes nothing");

		// A working folder of the user's own, next to args in the previous version, is kept.
		seed(cursorFile, JSON.stringify({ mcpServers: { "unity-mcp": { command: "node", args: [`${previous}/bin/launch.cjs`], cwd: sb.project } } }));
		write(sb, "cursor", { serverRoot: current });
		assert.equal(readJson(cursorFile).mcpServers["unity-mcp"].cwd, sb.project);

		const codexFile = hostConfigPath(sb.root, getHostTarget("codex"), sb.env);
		const tomlPath = (p: string) => p.split(path.sep).join("/");
		seed(codexFile, `[mcp_servers.unity-mcp]\ncommand = "node"\nargs = ["bin/launch.cjs"]\ncwd = "${tomlPath(previous)}"\nstartup_timeout_sec = 45\n`);
		const toml = write(sb, "codex", { serverRoot: current });
		assert.deepEqual([toml.updated, toml.changed, toml.warning], [true, true, undefined]);
		const server = readTomlMcpServers(fs.readFileSync(codexFile, "utf8")).servers["unity-mcp"];
		assert.equal(server.cwd, undefined);
		assert.equal(server.startup_timeout_sec, 45);
		assert.deepEqual(server.args, [`${tomlPath(current)}/bin/launch.cjs`]);
	} finally {
		sb.cleanup();
	}
});

test("a session that still runs a replaced plugin version leaves entries of the current version alone, and its doctor does not flag them", () => {
	const sb = sandbox();
	try {
		const cache = path.join(sb.env.homeDir, ".claude", "plugins", "cache", "unity-mcp", "unity-mcp");
		const replaced = path.join(cache, "0.9.0");
		const current = path.join(cache, "1.0.0");
		fs.mkdirSync(replaced, { recursive: true });
		fs.mkdirSync(current, { recursive: true });
		const host = getHostTarget("cursor");
		const file = hostConfigPath(sb.root, host, sb.env);
		write(sb, "cursor", { serverRoot: current });
		const written = fs.readFileSync(file, "utf8");

		// Before Claude Code marks the folder, the entry counts as another version's, as after a downgrade.
		assert.equal(readHostStatus(sb.root, host, sb.env, replaced, sb.project).otherPluginVersion, true);

		fs.writeFileSync(path.join(replaced, ".orphaned_at"), String(Date.now()));
		assert.equal(readHostStatus(sb.root, host, sb.env, replaced, sb.project).otherPluginVersion, undefined);
		const left = write(sb, "cursor", { serverRoot: replaced });
		assert.deepEqual([left.updated, left.changed, left.warning], [false, false, undefined]);
		assert.match(left.skipped ?? "", /Restart Claude Code/);
		assert.equal(fs.readFileSync(file, "utf8"), written, "unchanged");

		// The other way round (a downgrade to a version Claude Code keeps): repointed.
		fs.rmSync(path.join(replaced, ".orphaned_at"));
		fs.writeFileSync(path.join(current, ".orphaned_at"), String(Date.now()));
		const moved = write(sb, "cursor", { serverRoot: replaced });
		assert.deepEqual([moved.updated, moved.changed], [true, true]);
	} finally {
		sb.cleanup();
	}
});

test("claude: allowDuplicate writes .mcp.json next to the plugin", () => {
	const sb = sandbox();
	try {
		seed(path.join(sb.root, ".claude", "settings.local.json"), JSON.stringify({ enabledPlugins: { "unity-mcp@unity-mcp": true } }));
		assert.equal(write(sb, "claude", { allowDuplicate: true }).changed, true);
	} finally {
		sb.cleanup();
	}
});

test("scanHostCoexistence reads every layer the host merges", () => {
	const sb = sandbox();
	try {
		// Claude Code: project .mcp.json, user ~/.claude.json (user + per-project scope), plugins.
		seed(path.join(sb.root, ".mcp.json"), JSON.stringify({ mcpServers: { "mcp-unity": { command: "node", args: ["x/Server~/build/index.js"] } } }));
		seed(path.join(sb.env.homeDir, ".claude.json"), JSON.stringify({
			mcpServers: { unity: { command: "unity", args: ["mcp"] } },
			projects: { [sb.root.split(path.sep).join("/")]: { mcpServers: { unityMCP: { command: "uvx", args: ["mcpforunityserver"] } } } },
		}));
		seed(path.join(sb.env.homeDir, ".claude", "settings.json"), JSON.stringify({ enabledPlugins: { "unity@unity-agent-plugin": true } }));

		const findings = scanHostCoexistence(sb.root, getHostTarget("claude"), sb.env, { serverRoot: SERVER_ROOT, projectPath: sb.project });
		assert.deepEqual(
			findings.map((f) => f.kind).sort(),
			["codergamester-mcp-unity", "coplay-mcp-for-unity", "unity-official-claude-plugin", "unity-official-cli"],
		);
		assert.ok(findings.every((f) => f.host === "claude"));

		// Codex: user-level config.toml.
		seed(path.join(sb.env.homeDir, ".codex", "config.toml"), '[mcp_servers.ai-game-developer]\ncommand = "gamedev-mcp-server"\n');
		const codex = scanHostCoexistence(sb.root, getHostTarget("codex"), sb.env, { serverRoot: SERVER_ROOT });
		assert.deepEqual(codex.map((f) => [f.server, f.kind]), [["ai-game-developer", "ivanmurzak-ai-game-developer"]]);
	} finally {
		sb.cleanup();
	}
});

test("unity_doctor names an entry of ours still in the older npx/tsx form (an info line with the fix), and nothing once it uses the launcher", async () => {
	const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..").split(path.sep).join("/");
	const project = fs.mkdtempSync(path.join(os.tmpdir(), "doctor-entry-"));
	for (const dir of ["Assets", "ProjectSettings", "Packages", ".vscode"]) fs.mkdirSync(path.join(project, dir), { recursive: true });
	fs.writeFileSync(path.join(project, "Packages", "manifest.json"), JSON.stringify({ dependencies: {} }));
	const entry = (command: string, args: string[]) =>
		fs.writeFileSync(path.join(project, ".vscode", "mcp.json"), JSON.stringify({ servers: { "unity-mcp": { type: "stdio", command, args, env: { UNITY_PROJECT_PATH: project } } } }));
	const bridge = new UnityBridge({ projectPath: project, heartbeatInterval: 60_000, port: 1 });
	bridge.on("error", () => undefined);
	const tools = createLocalToolRegistry(bridge, { editorPresence: async () => ({ state: "none", editors: [], helpers: [], workers: [] }) });
	const doctor = async () => ((await tools.callTool("unity_doctor", { projectPath: project })) as { checks: Array<{ name: string; status: string; detail: string; fix?: string }> }).checks;
	try {
		entry("npx", ["--prefix", packageRoot, "tsx", `${packageRoot}/src/server.ts`]);
		let checks = await doctor();
		assert.equal(checks.find((c) => c.name === "workspace-mcp")?.status, "ok", "it still serves this project");
		const line = checks.find((c) => c.name === "workspace-mcp:launcher");
		assert.equal(line?.status, "info", JSON.stringify(checks.map((c) => c.name)));
		assert.match(line.detail, /npx\/tsx \+ src\/server\.ts/);
		assert.match(String(line.fix), /unity_install_package with hosts:\["vscode"\]/);

		entry("node", [`${packageRoot}/bin/launch.cjs`]);
		checks = await doctor();
		assert.equal(checks.find((c) => c.name === "workspace-mcp")?.status, "ok");
		assert.equal(checks.find((c) => c.name === "workspace-mcp:launcher"), undefined);

		// The entry named unity-mcp starts another install (hosts[].foreignEntry).
		entry("node", ["/srv/elsewhere/unity-mcp/bin/launch.cjs"]);
		checks = await doctor();
		const foreign = checks.find((c) => c.name === "workspace-mcp");
		assert.equal(foreign?.status, "warn", JSON.stringify(checks.map((c) => c.name)));
		assert.match(String(foreign?.detail), /pointing at a different install/);
	} finally {
		bridge.destroy();
		fs.rmSync(project, { recursive: true, force: true });
	}
});

test("readHostStatus understands TOML and reports a foreign default entry", () => {
	const sb = sandbox();
	try {
		const codex = getHostTarget("codex");
		assert.equal(readHostStatus(sb.root, codex, sb.env, SERVER_ROOT).exists, false);
		write(sb, "codex");
		const status = readHostStatus(sb.root, codex, sb.env, SERVER_ROOT);
		assert.equal(status.configured, true);
		assert.equal(status.entryName, "unity-mcp");
		// An entry named unity-mcp that starts this server is no foreign one, and false is not emitted.
		assert.ok(!("foreignEntry" in status), JSON.stringify(status));
		assert.ok(!("entryPresent" in status), "the old field name is gone");

		seed(path.join(sb.root, ".cursor", "mcp.json"), JSON.stringify({ mcpServers: { "unity-mcp": { command: "node", args: ["/else/server.js"] } } }));
		const cursor = readHostStatus(sb.root, getHostTarget("cursor"), sb.env, SERVER_ROOT);
		assert.equal(cursor.configured, false);
		assert.equal(cursor.foreignEntry, true);
	} finally {
		sb.cleanup();
	}
});

test("read-only Codex scan never invents a per-project duplicate of one unscoped bridge", () => {
	const sb = sandbox();
	try {
		const file = path.join(sb.env.homeDir, ".codex", "config.toml");
		const entry = `[mcp_servers.unity-mcp]\ncommand = "node"\nargs = ["${SERVER_ROOT}/bin/launch.cjs"]\n`;
		seed(file, entry);
		const options = { serverRoot: SERVER_ROOT, projectPath: sb.project };
		assert.deepEqual(scanHostCoexistence(sb.root, getHostTarget("codex"), sb.env, options), []);
		assert.equal(fs.readFileSync(file, "utf8"), entry, "the scan never changes configuration");
		seed(file, entry + `[mcp_servers.unity-mcp-other]\ncommand = "node"\nargs = ["${SERVER_ROOT}/bin/launch.cjs"]\n`);
		const actual = scanHostCoexistence(sb.root, getHostTarget("codex"), sb.env, options);
		assert.deepEqual(actual.map(f => f.server), ["unity-mcp-other"], "two actual bridges still report a duplicate");
	} finally { sb.cleanup(); }
});
