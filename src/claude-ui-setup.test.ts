import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { BACKUP_SUFFIX, PLUGIN_DIRS_VAR, packageRoot, planSettings, pluginDirs, runSetup, settingsPath, uiPluginDir } from "./claude-ui-setup.js";

/** A throwaway config dir and home: the real ~/.claude is never touched. */
function sandbox(): { dir: string; env: NodeJS.ProcessEnv; file: string; lines: string[]; log: (line: string) => void; cleanup: () => void } {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-claude-ui-setup-"));
	const config = path.join(dir, "claude");
	const lines: string[] = [];
	return {
		dir,
		env: { CLAUDE_CONFIG_DIR: config, HOME: dir, USERPROFILE: dir },
		file: path.join(config, "settings.json"),
		lines,
		log: (line) => lines.push(line),
		cleanup: () => fs.rmSync(dir, { recursive: true, force: true }),
	};
}

const entries = (file: string): string[] => {
	const value = (JSON.parse(fs.readFileSync(file, "utf8")) as { env?: Record<string, string> }).env?.[PLUGIN_DIRS_VAR];
	return value === undefined ? [] : value.split(path.delimiter);
};

test("pluginDirs appends once, keeps the others in order, and removes only its own entry", () => {
	assert.equal(pluginDirs(undefined, "C:\\pack\\unity-mcp\\claude-ui", false, ";"), "C:\\pack\\unity-mcp\\claude-ui");
	assert.equal(pluginDirs("C:\\a;C:\\b", "C:\\ui", false, ";"), "C:\\a;C:\\b;C:\\ui");
	assert.equal(pluginDirs("/a:/b", "/ui", false, ":"), "/a:/b:/ui");
	// Same folder spelled another way: still one entry, moved to the end.
	assert.equal(pluginDirs("c:/UI/;C:\\a", "C:\\ui", false, ";"), "C:\\a;C:\\ui");
	assert.equal(pluginDirs("C:\\a;C:\\ui;C:\\b", "C:\\ui", true, ";"), "C:\\a;C:\\b");
	assert.equal(pluginDirs("C:\\ui", "C:\\ui", true, ";"), undefined);
});

test("settings.json lives in CLAUDE_CONFIG_DIR when set, else ~/.claude", () => {
	assert.equal(settingsPath({ CLAUDE_CONFIG_DIR: path.join(os.tmpdir(), "cfg") }, "/home/me"), path.join(path.resolve(os.tmpdir(), "cfg"), "settings.json"));
	assert.equal(settingsPath({}, path.join("/home", "me")), path.join("/home", "me", ".claude", "settings.json"));
});

test("planSettings leaves an up-to-date file alone and refuses broken shapes", () => {
	const dir = path.join(packageRoot, "claude-ui");
	const once = planSettings('{"model":"opus"}', dir, false, ";");
	assert.ok(once);
	assert.equal(planSettings(once, dir, false, ";"), once);
	assert.equal(planSettings('{"model":"opus"}', dir, true, ";"), '{"model":"opus"}');
	assert.equal(planSettings(null, dir, true, ";"), null);
	assert.throws(() => planSettings("[]", dir, false, ";"), /JSON object/);
	assert.throws(() => planSettings('{"env":[]}', dir, false, ";"), /env must be an object/);
	assert.throws(() => planSettings(`{"env":{"${PLUGIN_DIRS_VAR}":3}}`, dir, false, ";"), /must be a string/);
});

test("install keeps every other setting and plugin folder, backs up once, and is idempotent; uninstall removes only its entry", () => {
	const s = sandbox();
	try {
		const other = path.join(s.dir, "other-tool", "claude-ui");
		const original = `${JSON.stringify({ model: "opus", env: { FOO: "1", [PLUGIN_DIRS_VAR]: other }, permissions: { allow: ["Bash(ls)"] } }, null, 2)}\n`;
		fs.mkdirSync(path.dirname(s.file), { recursive: true });
		fs.writeFileSync(s.file, original);

		assert.equal(runSetup([], { env: s.env, log: s.log }), 0);
		const ui = path.join(packageRoot, "claude-ui");
		assert.deepEqual(entries(s.file), [other, ui]);
		const installed = JSON.parse(fs.readFileSync(s.file, "utf8"));
		assert.equal(installed.model, "opus");
		assert.equal(installed.env.FOO, "1");
		assert.deepEqual(installed.permissions, { allow: ["Bash(ls)"] });
		assert.equal(fs.readFileSync(`${s.file}${BACKUP_SUFFIX}`, "utf8"), original);
		// No temp file left beside it.
		assert.deepEqual(fs.readdirSync(path.dirname(s.file)).sort(), ["settings.json", `settings.json${BACKUP_SUFFIX}`]);

		const text = fs.readFileSync(s.file, "utf8");
		assert.equal(runSetup([], { env: s.env, log: s.log }), 0);
		assert.equal(fs.readFileSync(s.file, "utf8"), text);
		assert.match(s.lines.at(-1) ?? "", /nothing to change/);

		assert.equal(runSetup(["--uninstall"], { env: s.env, log: s.log }), 0);
		assert.deepEqual(entries(s.file), [other]);
		assert.equal(JSON.parse(fs.readFileSync(s.file, "utf8")).env.FOO, "1");
		// The backup still holds the first original.
		assert.equal(fs.readFileSync(`${s.file}${BACKUP_SUFFIX}`, "utf8"), original);
		const after = fs.readFileSync(s.file, "utf8");
		assert.equal(runSetup(["--uninstall"], { env: s.env, log: s.log }), 0);
		assert.equal(fs.readFileSync(s.file, "utf8"), after);
	} finally {
		s.cleanup();
	}
});

test("a missing settings.json is created on install; an uninstall removes an emptied env block", () => {
	const s = sandbox();
	try {
		assert.equal(runSetup(["--uninstall"], { env: s.env, log: s.log }), 0);
		assert.equal(fs.existsSync(s.file), false);
		assert.equal(runSetup([], { env: s.env, log: s.log }), 0);
		assert.deepEqual(entries(s.file), [path.join(packageRoot, "claude-ui")]);
		assert.equal(fs.existsSync(`${s.file}${BACKUP_SUFFIX}`), false);
		assert.equal(runSetup(["--uninstall"], { env: s.env, log: s.log }), 0);
		assert.deepEqual(JSON.parse(fs.readFileSync(s.file, "utf8")), {});
	} finally {
		s.cleanup();
	}
});

test("--dry-run prints and writes nothing; a broken file or argument changes nothing", () => {
	const s = sandbox();
	try {
		fs.mkdirSync(path.dirname(s.file), { recursive: true });
		fs.writeFileSync(s.file, "{}\n");
		assert.equal(runSetup(["--dry-run"], { env: s.env, log: s.log }), 0);
		assert.equal(fs.readFileSync(s.file, "utf8"), "{}\n");
		assert.match(s.lines.join("\n"), new RegExp(`dry run[\\s\\S]*${PLUGIN_DIRS_VAR}`));

		fs.writeFileSync(s.file, "{ broken");
		assert.throws(() => runSetup([], { env: s.env, log: s.log }));
		assert.equal(fs.readFileSync(s.file, "utf8"), "{ broken");
		assert.equal(fs.existsSync(`${s.file}${BACKUP_SUFFIX}`), false);
		assert.throws(() => runSetup(["--everything"], { env: s.env, log: s.log }), /usage/);
	} finally {
		s.cleanup();
	}
});

test("never the unity-mcp package root: its plugin manifest would start a second unity-mcp server", () => {
	const s = sandbox();
	try {
		// The root is a plugin with an MCP server; the mod folder has none.
		const manifest = (dir: string) => JSON.parse(fs.readFileSync(path.join(dir, ".claude-plugin", "plugin.json"), "utf8")) as { mcpServers?: Record<string, unknown> };
		assert.ok(manifest(packageRoot).mcpServers?.["unity-mcp"]);
		assert.equal(uiPluginDir(), path.join(packageRoot, "claude-ui"));
		assert.equal(manifest(uiPluginDir()).mcpServers, undefined);
		assert.equal(fs.existsSync(path.join(uiPluginDir(), ".mcp.json")), false);

		assert.equal(runSetup([], { env: s.env, log: s.log }), 0);
		const listed = entries(s.file).map((p) => path.resolve(p).toLowerCase());
		assert.ok(!listed.includes(path.resolve(packageRoot).toLowerCase()), `${PLUGIN_DIRS_VAR} must not name ${packageRoot}`);
		assert.deepEqual(listed, [path.resolve(packageRoot, "claude-ui").toLowerCase()]);

		// A copy of the package without the mod folder is refused, not "fixed" by pointing at the root.
		const bare = path.join(s.dir, "bare-package");
		fs.mkdirSync(bare);
		fs.writeFileSync(path.join(bare, ".mcp.json"), "{}");
		assert.throws(() => runSetup([], { env: s.env, log: s.log, root: bare }), /does not hold the unity-mcp-ui mod/);

		// A root someone added by hand is kept (not ours to remove) but called out.
		fs.writeFileSync(s.file, JSON.stringify({ env: { [PLUGIN_DIRS_VAR]: packageRoot } }));
		assert.equal(runSetup([], { env: s.env, log: s.log }), 0);
		assert.match(s.lines.join("\n"), /warning: .*second unity-mcp server/);
	} finally {
		s.cleanup();
	}
});

test("npm run setup:claude-ui runs the script against CLAUDE_CONFIG_DIR", () => {
	const s = sandbox();
	try {
		const tsxCli = path.join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs");
		const run = (...args: string[]) =>
			child_process.spawnSync(process.execPath, [tsxCli, path.join(packageRoot, "src", "claude-ui-setup.ts"), ...args], {
				cwd: packageRoot,
				env: { ...process.env, ...s.env, npm_config_uninstall: "", npm_config_dry_run: "" },
				encoding: "utf8",
				timeout: 60_000,
				windowsHide: true,
			});
		const installed = run();
		assert.equal(installed.status, 0, installed.stderr);
		assert.match(installed.stdout, /updated .*settings\.json/);
		assert.deepEqual(entries(s.file), [path.join(packageRoot, "claude-ui")]);
		const bad = run("--nope");
		assert.equal(bad.status, 1);
		assert.match(bad.stderr, /usage/);
		const pkg = JSON.parse(fs.readFileSync(path.join(packageRoot, "package.json"), "utf8")) as { scripts: Record<string, string> };
		assert.equal(pkg.scripts["setup:claude-ui"], "tsx src/claude-ui-setup.ts");
	} finally {
		s.cleanup();
	}
});
