// claude-ui-setup.ts — load the unity-mcp-ui mod (claude-ui/) in every Claude Code session.
//
// `npm run setup:claude-ui` adds <package>/claude-ui to CLAUDE_CODE_PLUGIN_DIRS
// in the "env" block of ~/.claude/settings.json ($CLAUDE_CONFIG_DIR/settings.json
// when that is set): the way the Desktop app and VS Code load a plugin folder,
// since neither takes --plugin-dir. Entries already there stay, in order (';'
// separates them on Windows, ':' elsewhere); a second run changes nothing;
// `--uninstall` removes this entry alone; `--dry-run` prints the result.
//
// The file is replaced atomically (temp file + rename), refused if it changed
// while being edited, and the first install keeps the original as
// settings.json.unity-mcp-ui.bak.
//
// Never the package root itself: its plugin manifest declares the unity-mcp
// server, so loading it would start a second one, with every tool, in every
// session that loads it.

import { randomUUID } from "node:crypto";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { fileURLToPath } from "node:url";

export const PLUGIN_DIRS_VAR = "CLAUDE_CODE_PLUGIN_DIRS";
export const BACKUP_SUFFIX = ".unity-mcp-ui.bak";
const USAGE = "usage: npm run setup:claude-ui [-- --uninstall] [-- --dry-run]";

/** This package's folder (src/..). */
export const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

/** $CLAUDE_CONFIG_DIR/settings.json when set, else ~/.claude/settings.json. */
export function settingsPath(env: NodeJS.ProcessEnv = process.env, home: string = os.homedir()): string {
	const explicit = env.CLAUDE_CONFIG_DIR?.trim();
	return explicit ? path.join(path.resolve(explicit), "settings.json") : path.join(home, ".claude", "settings.json");
}

/** Compare form of a folder: forward slashes, no trailing slash, lower case. */
function folderKey(p: string): string {
	return p.trim().replace(/\\/g, "/").replace(/\/+$/, "").toLowerCase();
}

/**
 * The mod folder this package ships: `<root>/claude-ui`, which must hold the
 * unity-mcp-ui manifest. Refuses anything that resolves to the package root.
 */
export function uiPluginDir(root: string = packageRoot): string {
	const dir = path.join(root, "claude-ui");
	if (folderKey(path.resolve(dir)) === folderKey(path.resolve(root))) throw new Error(`refusing to load the unity-mcp package root (${root}) as a plugin folder: its plugin manifest would start a second unity-mcp server.`);
	let name: unknown;
	try {
		name = (JSON.parse(fs.readFileSync(path.join(dir, ".claude-plugin", "plugin.json"), "utf8")) as { name?: unknown }).name;
	} catch {
		name = undefined;
	}
	if (name !== "unity-mcp-ui") throw new Error(`${dir} does not hold the unity-mcp-ui mod (.claude-plugin/plugin.json named "unity-mcp-ui").`);
	return dir;
}

/** CLAUDE_CODE_PLUGIN_DIRS with `dir` appended (or removed); every other entry kept in order, undefined when none is left. */
export function pluginDirs(current: string | undefined, dir: string, remove: boolean, delimiter: string): string | undefined {
	const others = (current ?? "")
		.split(delimiter)
		.map((p) => p.trim())
		.filter((p) => p && folderKey(p) !== folderKey(dir));
	const dirs = remove ? others : [...others, dir];
	return dirs.length ? dirs.join(delimiter) : undefined;
}

/**
 * settings.json's new text: `before` itself when the entry is already as
 * wanted (nothing to write), null when there is no file and nothing to add.
 */
export function planSettings(before: string | null, dir: string, uninstall: boolean, delimiter: string): string | null {
	if (before === null && uninstall) return null;
	const json: unknown = before === null || !before.trim() ? {} : JSON.parse(before);
	if (!json || typeof json !== "object" || Array.isArray(json)) throw new Error("settings.json must contain a JSON object.");
	const settings = json as Record<string, unknown>;
	if (settings.env !== undefined && (!settings.env || typeof settings.env !== "object" || Array.isArray(settings.env))) throw new Error("settings.json: env must be an object.");
	const env = { ...(settings.env as Record<string, unknown> | undefined) };
	const current = env[PLUGIN_DIRS_VAR];
	if (current !== undefined && typeof current !== "string") throw new Error(`settings.json: env.${PLUGIN_DIRS_VAR} must be a string.`);
	const dirs = pluginDirs(current, dir, uninstall, delimiter);
	const present = (current ?? "").split(delimiter).some((p) => folderKey(p) === folderKey(dir));
	if (before !== null && present !== uninstall) return before;
	if (dirs === undefined) delete env[PLUGIN_DIRS_VAR];
	else env[PLUGIN_DIRS_VAR] = dirs;
	if (Object.keys(env).length) settings.env = env;
	else delete settings.env;
	return `${JSON.stringify(settings, null, 2)}\n`;
}

function read(file: string): string | null {
	try {
		return fs.readFileSync(file, "utf8");
	} catch (err) {
		if ((err as NodeJS.ErrnoException).code === "ENOENT") return null;
		throw err;
	}
}

/** Write via a temp file and a rename, so a reader never sees half a file. */
function writeAtomic(file: string, content: string): void {
	fs.mkdirSync(path.dirname(file), { recursive: true });
	const tmp = `${file}.${randomUUID()}.tmp`;
	try {
		fs.writeFileSync(tmp, content, { flag: "wx", mode: 0o600 });
		fs.renameSync(tmp, file);
	} finally {
		fs.rmSync(tmp, { force: true });
	}
}

export interface SetupOptions {
	env?: NodeJS.ProcessEnv;
	home?: string;
	root?: string;
	delimiter?: string;
	log?: (line: string) => void;
}

/** One run of the setup; returns the exit code. Throws on a broken settings.json or a bad argument. */
export function runSetup(args: readonly string[], options: SetupOptions = {}): number {
	const env = options.env ?? process.env;
	const log = options.log ?? ((line: string) => console.log(line));
	const unknown = args.filter((a) => !["--uninstall", "--dry-run"].includes(a));
	if (unknown.length) throw new Error(`unknown argument ${unknown.join(" ")}\n${USAGE}`);
	// npm can take --uninstall / --dry-run as its own options before forwarding.
	const uninstall = args.includes("--uninstall") || env.npm_config_uninstall === "true";
	const dryRun = args.includes("--dry-run") || ["true", "1"].includes(env.npm_config_dry_run ?? "");
	const root = options.root ?? packageRoot;
	const delimiter = options.delimiter ?? path.delimiter;
	const dir = uiPluginDir(root);
	const file = settingsPath(env, options.home);

	const before = read(file);
	const next = planSettings(before, dir, uninstall, delimiter);
	if (next === before) {
		log(`${file}: ${PLUGIN_DIRS_VAR} ${uninstall ? "does not name" : "already names"} ${dir}; nothing to change.`);
		return 0;
	}
	if (dryRun) {
		log(`--- ${file} (dry run) ---\n${next}`);
		return 0;
	}
	if (before !== null && !uninstall) {
		try {
			fs.copyFileSync(file, `${file}${BACKUP_SUFFIX}`, fs.constants.COPYFILE_EXCL);
		} catch (err) {
			if ((err as NodeJS.ErrnoException).code !== "EEXIST") throw err;
		}
	}
	if (read(file) !== before) throw new Error(`${file} changed during setup; run it again.`);
	writeAtomic(file, next ?? "");
	log(`updated ${file}: ${uninstall ? "removed" : "added"} ${dir} ${uninstall ? "from" : "to"} ${PLUGIN_DIRS_VAR}.`);

	const left = (JSON.parse(next ?? "{}") as { env?: Record<string, string> }).env?.[PLUGIN_DIRS_VAR] ?? "";
	if (left.split(delimiter).some((p) => p.trim() && folderKey(path.resolve(p.trim())) === folderKey(path.resolve(root))))
		log(`warning: ${PLUGIN_DIRS_VAR} also names ${root} itself; its plugin manifest starts a second unity-mcp server in every session. Remove that entry.`);
	log(
		uninstall
			? "Restart Claude Code (terminal, Desktop app, VS Code) to unload unity-mcp-ui."
			: "Restart Claude Code (terminal, Desktop app, VS Code) to load unity-mcp-ui: a band above the prompt, /unity-pane, toasts and a state hint per prompt.",
	);
	return 0;
}

const invokedDirectly = (() => {
	const entry = process.argv[1];
	if (!entry) return false;
	try {
		const a = path.resolve(entry);
		const b = fileURLToPath(import.meta.url);
		return process.platform === "win32" ? a.toLowerCase() === b.toLowerCase() : a === b;
	} catch {
		return false;
	}
})();

if (invokedDirectly) {
	try {
		process.exitCode = runSetup(process.argv.slice(2));
	} catch (err) {
		console.error(err instanceof Error ? err.message : String(err));
		process.exit(1);
	}
}
