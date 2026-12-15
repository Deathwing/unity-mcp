/**
 * Host (editor) targets for unity-mcp.
 *
 * unity-mcp is a plain stdio MCP server, so any MCP client can drive it. What
 * differs per host is the wiring *around* the protocol: where the MCP config
 * file lives, which top-level key holds the server list, and where an agent
 * skill has to be dropped for the host to pick it up.
 *
 * This module is deliberately pure — fs/path only, no UnityBridge — so every
 * export is unit-testable without standing up a server. `homeDir` and
 * `serverRoot` are injectable parameters rather than module-level constants so
 * tests stay hermetic.
 */

import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { currentSessionScope } from "./session-scope.js";

export type JsonObject = Record<string, unknown>;

export type HostId =
	| "vscode"
	| "cursor"
	| "claude"
	| "kiro"
	| "codex"
	| "gemini"
	| "antigravity"
	| "zed"
	| "windsurf"
	| "cline"
	| "claude-desktop"
	| "copilot-cli";

/**
 * Where a host's MCP config lives.
 *
 * "project" files sit in the folder the editor opens and are written on any
 * selection, including auto-detection. "user" files are global to the
 * machine: they are written only when the host is named explicitly, always
 * pin UNITY_PROJECT_PATH (there is no workspace cwd to infer it from), are
 * backed up before the first change and replaced atomically.
 */
export type HostScope = "project" | "user";

export type ConfigFormat = "json" | "toml";

/**
 * How a host wants the bundled SKILL.md delivered.
 *
 * "skills-dir" copies the skill folder verbatim; the rendered kinds are single
 * files (see renderHostSkillFile) because those hosts read their own
 * frontmatter dialect and ignore SKILL.md's. "none" means the host has no
 * documented on-disk skill/rules format we can target (see noSkillReason).
 */
export type SkillDelivery = "skills-dir" | "cursor-rules" | "kiro-steering" | "none";

/**
 * Everything machine-specific a user-level path depends on. Injected so tests
 * never touch the real home directory or %APPDATA%.
 */
export interface HostEnv {
	homeDir: string;
	platform: NodeJS.Platform;
	/**
	 * Environment variables the paths depend on: APPDATA, LOCALAPPDATA,
	 * XDG_CONFIG_HOME, CODEX_HOME, COPILOT_HOME, CLINE_MCP_SETTINGS_PATH,
	 * CLINE_DATA_DIR, CLINE_DIR.
	 */
	vars: Record<string, string | undefined>;
}

export function defaultHostEnv(): HostEnv {
	return { homeDir: os.homedir(), platform: process.platform, vars: { ...process.env } };
}

function envVar(env: HostEnv, name: string): string | undefined {
	const value = env.vars[name];
	return value && value.trim().length > 0 ? value : undefined;
}

/** The per-OS "application config" root: %APPDATA%, ~/Library/Application Support, $XDG_CONFIG_HOME. */
export function osConfigDir(env: HostEnv): string {
	if (env.platform === "win32") return envVar(env, "APPDATA") ?? path.join(env.homeDir, "AppData", "Roaming");
	if (env.platform === "darwin") return path.join(env.homeDir, "Library", "Application Support");
	return xdgConfigDir(env);
}

/** $XDG_CONFIG_HOME, else ~/.config — what Linux and several macOS CLIs use. */
export function xdgConfigDir(env: HostEnv): string {
	return envVar(env, "XDG_CONFIG_HOME") ?? path.join(env.homeDir, ".config");
}

export function codexHomeDir(env: HostEnv): string {
	return envVar(env, "CODEX_HOME") ?? path.join(env.homeDir, ".codex");
}

/** Claude Code's user config folder: $CLAUDE_CONFIG_DIR when set, else ~/.claude. */
export function claudeConfigDir(env: HostEnv): string {
	const explicit = envVar(env, "CLAUDE_CONFIG_DIR");
	return explicit ? path.resolve(explicit.trim()) : path.join(env.homeDir, ".claude");
}

/**
 * Claude Code's global config file, which holds user- and local-scope MCP servers:
 * $CLAUDE_CONFIG_DIR/.claude.json when that variable is set, else ~/.claude.json.
 */
export function claudeGlobalConfigPath(env: HostEnv): string {
	const explicit = envVar(env, "CLAUDE_CONFIG_DIR");
	return explicit ? path.join(path.resolve(explicit.trim()), ".claude.json") : path.join(env.homeDir, ".claude.json");
}

// ─── Claude Code plugin cache ─────────────────────────────────

/** node:path, or path.win32 / path.posix in tests that need the other platform's rules. */
export type PathApi = typeof path.win32;

/**
 * The <version> folder of `…/plugins/cache/<marketplace>/<plugin>/<version>`
 * that `folder` is or lies in, else null. Claude Code copies an installed
 * plugin there and removes the folder some days after the plugin is updated.
 * The config folder above it may be ~/.claude or $CLAUDE_CONFIG_DIR, so its
 * name is not checked.
 */
export function claudePluginCacheVersionFolder(folder: string, pathApi: PathApi = path): string | null {
	let current = pathApi.resolve(folder);
	for (;;) {
		const cacheDir = pathApi.dirname(pathApi.dirname(pathApi.dirname(current)));
		if (pathApi.basename(cacheDir).toLowerCase() === "cache" && pathApi.basename(pathApi.dirname(cacheDir)).toLowerCase() === "plugins") {
			return current;
		}
		const parent = pathApi.dirname(current);
		if (parent === current) return null;
		current = parent;
	}
}

function isSameOrInside(child: string, parent: string, pathApi: PathApi): boolean {
	const relative = pathApi.relative(pathApi.resolve(parent), pathApi.resolve(child));
	return relative === "" || (relative !== ".." && !relative.startsWith(`..${pathApi.sep}`) && !pathApi.isAbsolute(relative));
}

/**
 * The Claude Code plugin folder this server runs from, or null when it does
 * not run from Claude Code's plugin cache: CLAUDE_PLUGIN_ROOT is set, holds
 * the server root and lies in the cache, or the server root lies in the cache.
 * A reference into that folder (a Unity file: path, another host's MCP entry)
 * breaks once a plugin update has removed it. CLAUDE_PLUGIN_ROOT alone is not
 * enough: `claude --plugin-dir <clone>` sets it for a working copy, which no
 * plugin update removes.
 */
export function claudePluginCacheFolder(
	serverRoot: string,
	vars: Record<string, string | undefined>,
	pathApi: PathApi = path,
): string | null {
	const pluginRoot = vars.CLAUDE_PLUGIN_ROOT?.trim();
	if (pluginRoot && isSameOrInside(serverRoot, pluginRoot, pathApi) && claudePluginCacheVersionFolder(pluginRoot, pathApi) !== null) {
		return pathApi.resolve(pluginRoot);
	}
	return claudePluginCacheVersionFolder(serverRoot, pathApi);
}

// ─── User-level config paths ──────────────────────────────────

/**
 * Claude Desktop. Official: %APPDATA%\Claude\ and ~/Library/Application
 * Support/Claude/ (modelcontextprotocol.io/docs/develop/connect-local-servers).
 * The Microsoft Store (MSIX) build is virtualised and actually reads
 * %LOCALAPPDATA%\Packages\Claude_<publisher>\LocalCache\Roaming\Claude\ —
 * the in-app "Edit Config" opens the %APPDATA% copy, which that build never
 * reads (github.com/anthropics/claude-code/issues/26073). Linux: official
 * beta since 2026-06-30 (code.claude.com/docs/en/desktop-linux); its config
 * path is still undocumented — the Electron default $XDG_CONFIG_HOME/Claude.
 */
export function claudeDesktopConfigPath(env: HostEnv): string {
	if (env.platform === "win32") {
		const localAppData = envVar(env, "LOCALAPPDATA") ?? path.join(env.homeDir, "AppData", "Local");
		const packagesDir = path.join(localAppData, "Packages");
		try {
			const msix = fs.readdirSync(packagesDir).find((name) => /^Claude_/i.test(name));
			if (msix) return path.join(packagesDir, msix, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json");
		} catch {
			// No Packages folder — regular installer build.
		}
	}
	return path.join(osConfigDir(env), "Claude", "claude_desktop_config.json");
}

/**
 * Windsurf, rebranded Devin Desktop in June 2026. Cascade reads
 * %APPDATA%\devin\mcp_config.json / $XDG_CONFIG_HOME/devin/mcp_config.json
 * (docs.devin.ai/desktop/cascade/mcp). Pre-rebrand Windsurf read
 * ~/.codeium/windsurf/mcp_config.json; only the Devin CLI docs still say it
 * is imported (docs.devin.ai/cli/reference/configuration/read-config-from).
 * The default "Devin Local" agent also reads project .devin/mcp_config.json
 * (+ .local.json). We write the legacy file only when it is the sole one on
 * disk — an un-updated Windsurf.
 */
export function windsurfConfigPath(env: HostEnv): string {
	const devinDir = env.platform === "win32" ? path.join(osConfigDir(env), "devin") : path.join(xdgConfigDir(env), "devin");
	const current = path.join(devinDir, "mcp_config.json");
	const legacy = windsurfLegacyConfigPath(env);
	if (!fs.existsSync(devinDir) && fs.existsSync(legacy)) return legacy;
	return current;
}

export function windsurfLegacyConfigPath(env: HostEnv): string {
	return path.join(env.homeDir, ".codeium", "windsurf", "mcp_config.json");
}

/**
 * Cline 4.x keeps one MCP file for the VS Code extension, CLI and JetBrains:
 * ~/.cline/data/settings/cline_mcp_settings.json, overridable with
 * CLINE_MCP_SETTINGS_PATH / CLINE_DATA_DIR / CLINE_DIR (cline/cline
 * sdk/packages/shared/src/storage/paths.ts, resolveMcpSettingsPath). Older
 * builds used VS Code globalStorage; those servers are migrated once.
 */
export function clineConfigPath(env: HostEnv): string {
	const explicit = envVar(env, "CLINE_MCP_SETTINGS_PATH");
	if (explicit) return explicit;
	const dataDir = envVar(env, "CLINE_DATA_DIR") ?? path.join(envVar(env, "CLINE_DIR") ?? path.join(env.homeDir, ".cline"), "data");
	return path.join(dataDir, "settings", "cline_mcp_settings.json");
}

export function clineLegacyConfigPath(env: HostEnv): string {
	const codeUser = env.platform === "win32" || env.platform === "darwin"
		? path.join(osConfigDir(env), "Code", "User")
		: path.join(xdgConfigDir(env), "Code", "User");
	return path.join(codeUser, "globalStorage", "saoudrizwan.claude-dev", "settings", "cline_mcp_settings.json");
}

/** GitHub Copilot CLI: $COPILOT_HOME/mcp-config.json, default ~/.copilot (docs.github.com cli-config-dir-reference). */
export function copilotCliConfigPath(env: HostEnv): string {
	return path.join(envVar(env, "COPILOT_HOME") ?? path.join(env.homeDir, ".copilot"), "mcp-config.json");
}

/** VS Code's user-profile mcp.json (default profile). */
export function vscodeUserConfigPath(env: HostEnv, product = "Code"): string {
	return path.join(osConfigDir(env), product, "User", "mcp.json");
}

/** A config file to read for coexistence checks, with where the server map sits in it. */
export interface HostConfigLocation {
	path: string;
	format: ConfigFormat;
	serversPath: string[];
	scope: HostScope;
}

export interface HostTarget {
	id: HostId;
	label: string;
	scope: HostScope;
	format: ConfigFormat;
	/** Project scope: MCP config file relative to the host root. Empty for user scope. */
	mcpConfigRelPath: string[];
	/** User scope: absolute MCP config path for this machine. */
	userConfigPath?: (env: HostEnv) => string;
	/** Key holding the server map. VS Code and Zed diverge from everyone else. */
	serversKey: "servers" | "mcpServers" | "context_servers" | "mcp_servers";
	/** Whether the server entry carries a `type` field. */
	emitType: boolean;
	/** Value of `type` when emitted (default "stdio"). */
	typeValue?: string;
	/** Keys set only when the existing entry lacks them (e.g. Copilot CLI's tools allowlist). */
	entryDefaults?: JsonObject;
	/** Other config files this host also reads, scanned for competing Unity servers. */
	extraConfigLocations?: (hostRoot: string, env: HostEnv) => HostConfigLocation[];
	/** One-line host-specific caveat added to the install notes. */
	installNote?: string;
	/** Official docs the paths and schema come from. */
	sources: string[];
	skillDelivery: SkillDelivery;
	/** Directory for "skills-dir", file path for the rendered kinds, empty for "none". */
	skillTargetRelPath: string[];
	/**
	 * Rendered (single-file) kinds only: where the skill's `references/` folder
	 * (tool table, detail references, domain guides) is copied, since a
	 * rule/steering file cannot carry subfolders. The rendered file's
	 * `references/…` mentions are rewritten to point here. Kept outside the
	 * rules/steering folder so the host does not load every guide as a rule of
	 * its own.
	 */
	skillReferencesRelPath?: string[];
	/** Why the host gets no skill file. Set iff skillDelivery is "none". */
	noSkillReason?: string;
	/**
	 * Source file under <serverRoot>/host-assets/copilot (not agents/: Claude
	 * Code loads every file in a plugin's agents/ folder as a subagent).
	 * Undefined = host has no subagent concept.
	 */
	agentSourceFile?: string;
	agentTargetRelPath?: string[];
	/** Why this host ships no worker agent. Set iff agentSourceFile is unset. */
	noAgentReason?: string;
	/**
	 * Files that are real evidence of the host and that we never write
	 * ourselves — so finding one is not self-fulfilling.
	 */
	strongMarkers: string[][];
	/** Artifacts a previous unity-mcp install wrote. Weaker evidence, still useful. */
	ownMarkers: string[][];
	/** Markers relative to the user's home directory. */
	homeMarkers: string[][];
	/** Matched case-insensitively against the initialize handshake's clientInfo.name. */
	clientNamePatterns: RegExp[];
}

const AGENTS_SKILLS_DIR = [".agents", "skills", "unity-mcp"];

function loc(filePath: string, serversPath: string[], scope: HostScope = "user", format: ConfigFormat = "json"): HostConfigLocation {
	return { path: filePath, format, serversPath, scope };
}

export const HOST_TARGETS: readonly HostTarget[] = [
	{
		id: "vscode",
		label: "VS Code + Copilot",
		scope: "project",
		format: "json",
		mcpConfigRelPath: [".vscode", "mcp.json"],
		serversKey: "servers",
		emitType: true,
		// VS Code's Agent Host also reads the "portable" files — a workspace
		// .mcp.json and ~/.copilot/mcp-config.json (code.visualstudio.com/docs/
		// copilot/reference/mcp-configuration) — so duplicates there count too.
		extraConfigLocations: (root, env) => [
			loc(vscodeUserConfigPath(env), ["servers"]),
			loc(vscodeUserConfigPath(env, "Code - Insiders"), ["servers"]),
			loc(path.join(root, ".mcp.json"), ["mcpServers"], "project"),
			loc(copilotCliConfigPath(env), ["mcpServers"]),
		],
		sources: ["https://code.visualstudio.com/docs/copilot/customization/mcp-servers"],
		skillDelivery: "skills-dir",
		skillTargetRelPath: [".github", "skills", "unity-mcp"],
		agentSourceFile: "UnityWorker.agent.md",
		agentTargetRelPath: [".github", "agents", "UnityWorker.agent.md"],
		strongMarkers: [
			[".vscode", "settings.json"],
			[".vscode", "extensions.json"],
			[".github", "copilot-instructions.md"],
		],
		ownMarkers: [
			[".vscode", "mcp.json"],
			[".github", "skills", "unity-mcp"],
			[".github", "agents"],
		],
		homeMarkers: [[".copilot"]],
		// VS Code Insiders identifies as "Visual Studio Code - Insiders" and
		// reads the same .vscode/mcp.json, so it is this host too.
		// VS Code sends its product long name: "Visual Studio Code", "… - Insiders",
		// "Code - OSS" (vs/workbench/contrib/mcp/common/mcpServerRequestHandler.ts);
		// a bare /copilot/ also matched JetBrains/Xcode Copilot and old Copilot CLI.
		clientNamePatterns: [/visual[-_\s]*studio[-_\s]*code/i, /^code - oss$/i, /\bvscode\b/i, /^github[-_\s]?copilot$/i],
	},
	{
		id: "cursor",
		label: "Cursor",
		scope: "project",
		format: "json",
		mcpConfigRelPath: [".cursor", "mcp.json"],
		serversKey: "mcpServers",
		emitType: false,
		extraConfigLocations: (_root, env) => [loc(path.join(env.homeDir, ".cursor", "mcp.json"), ["mcpServers"])],
		sources: ["https://cursor.com/docs/context/mcp"],
		skillDelivery: "cursor-rules",
		skillTargetRelPath: [".cursor", "rules", "unity-mcp.mdc"],
		skillReferencesRelPath: [".cursor", "unity-mcp", "references"],
		noAgentReason: "Cursor has no subagent concept — do Unity work inline.",
		strongMarkers: [
			[".cursorrules"],
			[".cursor", "environment.json"],
			[".cursorignore"],
		],
		ownMarkers: [
			[".cursor", "mcp.json"],
			[".cursor", "rules", "unity-mcp.mdc"],
		],
		homeMarkers: [[".cursor"]],
		clientNamePatterns: [/cursor/i],
	},
	{
		id: "claude",
		label: "Claude Code",
		scope: "project",
		format: "json",
		mcpConfigRelPath: [".mcp.json"],
		serversKey: "mcpServers",
		emitType: true,
		// `claude mcp add` (and Unity's `unity mcp configure claude-code`) write
		// user and local scope into ~/.claude.json ($CLAUDE_CONFIG_DIR/.claude.json when that is set).
		extraConfigLocations: (root, env) => [
			loc(claudeGlobalConfigPath(env), ["mcpServers"]),
			loc(claudeGlobalConfigPath(env), ["projects", root, "mcpServers"]),
		],
		sources: ["https://docs.claude.com/en/docs/claude-code/mcp", "https://docs.claude.com/en/docs/claude-code/settings"],
		skillDelivery: "skills-dir",
		skillTargetRelPath: [".claude", "skills", "unity-mcp"],
		// No subagent: Claude Code subagents inherit the parent session's MCP
		// tools, so the Copilot-style allowlist agent solves a problem that does
		// not exist here.
		noAgentReason: "Claude Code subagents inherit the parent session's MCP tools — no worker agent needed.",
		strongMarkers: [
			["CLAUDE.md"],
			[".claude", "settings.json"],
			[".claude", "settings.local.json"],
		],
		ownMarkers: [
			[".mcp.json"],
			[".claude", "skills", "unity-mcp"],
		],
		homeMarkers: [[".claude"]],
		clientNamePatterns: [/claude[-_\s]?code/i, /^claude$/i],
	},
	{
		id: "kiro",
		label: "Kiro",
		scope: "project",
		format: "json",
		// Kiro merges this with ~/.kiro/settings/mcp.json, workspace winning.
		// Its entries also accept "disabled" and "autoApprove"; we write neither
		// so a user-set value survives mergeServerEntry untouched.
		mcpConfigRelPath: [".kiro", "settings", "mcp.json"],
		serversKey: "mcpServers",
		emitType: false,
		extraConfigLocations: (_root, env) => [loc(path.join(env.homeDir, ".kiro", "settings", "mcp.json"), ["mcpServers"])],
		sources: ["https://kiro.dev/docs/mcp/configuration/", "https://kiro.dev/docs/steering/"],
		skillDelivery: "kiro-steering",
		skillTargetRelPath: [".kiro", "steering", "unity-mcp.md"],
		// Not under steering/: a steering file without frontmatter defaults to
		// always-included, which would inline every guide into every request.
		skillReferencesRelPath: [".kiro", "unity-mcp", "references"],
		noAgentReason: "Kiro has no subagent concept — do Unity work inline.",
		// Unlike .vscode/, a .kiro/ folder is only ever created by Kiro itself,
		// so the directory is real evidence even though we later write into it.
		strongMarkers: [
			[".kiro", "specs"],
			[".kiro", "hooks"],
			[".kiro"],
		],
		ownMarkers: [
			[".kiro", "settings", "mcp.json"],
			[".kiro", "steering", "unity-mcp.md"],
		],
		homeMarkers: [[".kiro"]],
		clientNamePatterns: [/kiro/i],
	},
	{
		id: "codex",
		label: "OpenAI Codex",
		scope: "project",
		format: "toml",
		// Project config is layered over $CODEX_HOME/config.toml for trusted
		// projects only; mcp_servers is allowed there. Entry: [mcp_servers.<name>]
		// command/args + [mcp_servers.<name>.env]. Names match
		// ^[a-zA-Z0-9_:@/.-]+$ (codex-rs/codex-mcp/src/rmcp_client.rs).
		mcpConfigRelPath: [".codex", "config.toml"],
		serversKey: "mcp_servers",
		emitType: false,
		extraConfigLocations: (_root, env) => [loc(path.join(codexHomeDir(env), "config.toml"), ["mcp_servers"], "user", "toml")],
		installNote: "Codex reads .codex/config.toml only in a trusted project — accept the trust prompt the first time you run codex there. Codex hands MCP servers a minimal environment (codex-rs/rmcp-client/src/utils.rs), which is why UNITY_PROJECT_PATH is written into the entry's env table.",
		sources: [
			"https://learn.chatgpt.com/docs/config-file/config-reference",
			"https://learn.chatgpt.com/docs/extend/mcp?surface=cli",
			"https://learn.chatgpt.com/docs/build-skills",
		],
		// Codex discovers repo skills in $REPO_ROOT/.agents/skills.
		skillDelivery: "skills-dir",
		skillTargetRelPath: AGENTS_SKILLS_DIR,
		noAgentReason: "Codex gets no worker agent file — do Unity work in the main session.",
		strongMarkers: [[".codex"]],
		ownMarkers: [[".codex", "config.toml"]],
		homeMarkers: [[".codex"]],
		// clientInfo "codex-mcp-client" (title "Codex").
		clientNamePatterns: [/codex/i],
	},
	{
		id: "gemini",
		label: "Gemini CLI",
		scope: "project",
		format: "json",
		// .gemini/settings.json overrides ~/.gemini/settings.json. Server names
		// must not contain underscores (docs/tools/mcp-server.md).
		mcpConfigRelPath: [".gemini", "settings.json"],
		serversKey: "mcpServers",
		emitType: false,
		extraConfigLocations: (_root, env) => [loc(path.join(env.homeDir, ".gemini", "settings.json"), ["mcpServers"])],
		installNote: "With Gemini CLI's Trusted Folders enabled, project settings (and so this MCP server) load only in a trusted folder.",
		sources: [
			"https://github.com/google-gemini/gemini-cli/blob/main/docs/reference/configuration.md",
			"https://github.com/google-gemini/gemini-cli/blob/main/docs/tools/mcp-server.md",
			"https://github.com/google-gemini/gemini-cli/blob/main/docs/cli/skills.md",
		],
		skillDelivery: "skills-dir",
		skillTargetRelPath: AGENTS_SKILLS_DIR,
		noAgentReason: "Gemini CLI gets no worker agent file — do Unity work in the main session.",
		strongMarkers: [[".gemini"], ["GEMINI.md"]],
		ownMarkers: [[".gemini", "settings.json"]],
		homeMarkers: [[".gemini", "settings.json"]],
		// clientInfo "gemini-cli-mcp-client" (packages/core/src/tools/mcp-client.ts).
		clientNamePatterns: [/gemini[-_\s]?cli/i],
	},
	{
		id: "antigravity",
		label: "Google Antigravity",
		scope: "project",
		format: "json",
		mcpConfigRelPath: [".agents", "mcp_config.json"],
		serversKey: "mcpServers",
		emitType: false,
		extraConfigLocations: (_root, env) => [
			loc(path.join(env.homeDir, ".gemini", "config", "mcp_config.json"), ["mcpServers"]),
			loc(path.join(env.homeDir, ".gemini", "antigravity", "mcp_config.json"), ["mcpServers"]),
		],
		sources: ["https://antigravity.google/docs/mcp", "https://antigravity.google/docs/skills"],
		skillDelivery: "skills-dir",
		skillTargetRelPath: AGENTS_SKILLS_DIR,
		noAgentReason: "Antigravity gets no worker agent file — do Unity work in the main session.",
		// .agents/ is shared by several hosts' skills now, so it is no evidence.
		strongMarkers: [],
		ownMarkers: [[".agents", "mcp_config.json"]],
		homeMarkers: [[".gemini", "antigravity"], [".gemini", "config", "mcp_config.json"], [".gemini", "antigravity-cli"]],
		// clientInfo "antigravity-client" (apify/mcp-client-capabilities, wire logs).
		clientNamePatterns: [/antigravity/i],
	},
	{
		id: "zed",
		label: "Zed",
		scope: "project",
		format: "json",
		// Flat stdio form { command, args, env } (crates/settings_content/src/project.rs,
		// ContextServerSettingsContent). JSONC; project servers start only
		// once the folder is trusted.
		mcpConfigRelPath: [".zed", "settings.json"],
		serversKey: "context_servers",
		emitType: false,
		extraConfigLocations: (_root, env) => [
			loc(env.platform === "win32" ? path.join(osConfigDir(env), "Zed", "settings.json") : path.join(xdgConfigDir(env), "zed", "settings.json"), ["context_servers"]),
		],
		installNote: "Zed starts project MCP servers only after you trust the folder (it opens new folders in Restricted Mode).",
		sources: ["https://zed.dev/docs/ai/mcp", "https://zed.dev/docs/ai/skills"],
		// Zed reads <worktree>/.agents/skills/<name>/SKILL.md.
		skillDelivery: "skills-dir",
		skillTargetRelPath: AGENTS_SKILLS_DIR,
		noAgentReason: "Zed gets no worker agent file — do Unity work in the main thread.",
		strongMarkers: [[".zed"]],
		ownMarkers: [],
		homeMarkers: [[".config", "zed"]],
		// clientInfo "Zed" (crates/context_server/src/context_server.rs).
		clientNamePatterns: [/^zed\b/i],
	},
	{
		id: "windsurf",
		label: "Windsurf / Devin Desktop",
		scope: "user",
		format: "json",
		mcpConfigRelPath: [],
		userConfigPath: windsurfConfigPath,
		serversKey: "mcpServers",
		emitType: false,
		extraConfigLocations: (root, env) => [
			loc(windsurfLegacyConfigPath(env), ["mcpServers"]),
			loc(path.join(root, ".devin", "mcp_config.json"), ["mcpServers"], "project"),
			loc(path.join(root, ".devin", "mcp_config.local.json"), ["mcpServers"], "project"),
		],
		installNote: "Windsurf/Devin Desktop caps an agent at 100 MCP tools in total. unity-mcp advertises its 25-tool core by default and reaches the rest through unity_call; UNITY_MCP_PROFILE=full advertises every tool and leaves little room for other servers.",
		sources: [
			"https://docs.devin.ai/desktop/cascade/mcp",
			"https://docs.devin.ai/cli/reference/configuration/read-config-from",
			"https://docs.devin.ai/desktop/cascade/skills",
		],
		// Cascade reads .devin/skills, legacy .windsurf/skills and .agents/skills.
		// Its rules format caps a file at 12,000 characters — too small for the skill.
		skillDelivery: "skills-dir",
		skillTargetRelPath: AGENTS_SKILLS_DIR,
		noAgentReason: "Windsurf gets no worker agent file — do Unity work in the main session.",
		strongMarkers: [[".windsurf"], [".windsurfrules"], [".devin"]],
		ownMarkers: [],
		homeMarkers: [[".codeium", "windsurf"], [".config", "devin"], ["AppData", "Roaming", "devin"]],
		clientNamePatterns: [/windsurf/i, /devin/i],
	},
	{
		id: "cline",
		label: "Cline",
		scope: "user",
		format: "json",
		mcpConfigRelPath: [],
		userConfigPath: clineConfigPath,
		serversKey: "mcpServers",
		emitType: false,
		// Two legacy files are migrated once by the extension
		// (apps/vscode/src/hosts/vscode/mcp-settings-legacy-migration.ts): VS Code
		// globalStorage and ~/Documents/Cline/MCP — scan both for duplicates.
		extraConfigLocations: (_root, env) => [
			loc(clineLegacyConfigPath(env), ["mcpServers"]),
			loc(path.join(env.homeDir, "Documents", "Cline", "MCP", "cline_mcp_settings.json"), ["mcpServers"]),
		],
		sources: [
			"https://github.com/cline/cline/blob/main/sdk/packages/shared/src/storage/paths.ts",
			"https://docs.cline.bot/customization/skills",
		],
		// Cline reads .clinerules/skills, .cline/skills, .claude/skills and .agents/skills.
		skillDelivery: "skills-dir",
		skillTargetRelPath: AGENTS_SKILLS_DIR,
		noAgentReason: "Cline gets no worker agent file — do Unity work in the main task.",
		strongMarkers: [[".clinerules"], [".cline"]],
		ownMarkers: [],
		homeMarkers: [[".cline"]],
		// clientInfo "Cline" (apps/vscode/src/services/mcp/McpHub.ts); the SDK default is "@cline/core".
		clientNamePatterns: [/^cline\b/i, /@cline\//i],
	},
	{
		id: "claude-desktop",
		label: "Claude Desktop",
		scope: "user",
		format: "json",
		mcpConfigRelPath: [],
		userConfigPath: claudeDesktopConfigPath,
		serversKey: "mcpServers",
		emitType: false,
		installNote: "Claude Desktop launches servers with no useful working directory (/ on macOS), so the entry pins UNITY_PROJECT_PATH. Restart Claude Desktop to load it.",
		sources: [
			"https://modelcontextprotocol.io/docs/develop/connect-local-servers",
			"https://github.com/anthropics/claude-code/issues/26073",
		],
		skillDelivery: "none",
		skillTargetRelPath: [],
		noSkillReason: "Claude Desktop has no on-disk skills folder (skills are uploaded under Settings > Capabilities) — upload skills/unity-mcp as a zip there if you want it.",
		noAgentReason: "Claude Desktop has no subagent files.",
		strongMarkers: [],
		ownMarkers: [],
		homeMarkers: [],
		// clientInfo "claude-ai" (shared with claude.ai on the web).
		clientNamePatterns: [/^claude-ai$/i, /claude[-_\s]?desktop/i],
	},
	{
		id: "copilot-cli",
		label: "GitHub Copilot CLI",
		scope: "user",
		format: "json",
		// Project .mcp.json / .github/mcp.json load since 1.0.85, but only in
		// trusted folders (github/copilot-cli#4832); the user file needs no trust,
		// so stay user-scope. A same-named workspace .mcp.json entry overrides it.
		mcpConfigRelPath: [],
		userConfigPath: copilotCliConfigPath,
		serversKey: "mcpServers",
		emitType: true,
		typeValue: "local",
		entryDefaults: { tools: ["*"] },
		extraConfigLocations: (root) => [
			loc(path.join(root, ".mcp.json"), ["mcpServers"], "project"),
			loc(path.join(root, ".github", "mcp.json"), ["mcpServers"], "project"),
		],
		sources: [
			"https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers",
			"https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-config-dir-reference",
			"https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-skills",
		],
		// Same skill folder and custom-agent format as VS Code's Copilot.
		skillDelivery: "skills-dir",
		skillTargetRelPath: [".github", "skills", "unity-mcp"],
		agentSourceFile: "UnityWorker.agent.md",
		agentTargetRelPath: [".github", "agents", "UnityWorker.agent.md"],
		strongMarkers: [],
		ownMarkers: [],
		homeMarkers: [],
		// "copilot-cli" (1.0.85 wire log, github/copilot-cli#4888); older builds
		// sent "github-copilot-developer".
		clientNamePatterns: [/^copilot[-_\s]?cli$/i, /github[-_\s]?copilot[-_\s]?cli/i, /^github-copilot-developer$/i],
	},
] as const;

export const HOST_IDS: readonly HostId[] = HOST_TARGETS.map((h) => h.id);

export function getHostTarget(id: HostId): HostTarget {
	const target = HOST_TARGETS.find((h) => h.id === id);
	if (!target) throw new Error(`Unknown host: ${id}`);
	return target;
}

export const PROJECT_HOST_IDS: readonly HostId[] = HOST_TARGETS.filter((h) => h.scope === "project").map((h) => h.id);
export const USER_HOST_IDS: readonly HostId[] = HOST_TARGETS.filter((h) => h.scope === "user").map((h) => h.id);

/**
 * The MCP config file this host reads: under the host root for project
 * hosts, the machine-wide file for user hosts (hostRoot is then ignored).
 */
export function hostConfigPath(hostRoot: string, host: HostTarget, env: HostEnv = defaultHostEnv()): string {
	if (host.scope === "user" && host.userConfigPath) return host.userConfigPath(env);
	return path.join(hostRoot, ...host.mcpConfigRelPath);
}

/** The primary config plus every other file the host reads, for coexistence scans. */
export function hostConfigLocations(hostRoot: string, host: HostTarget, env: HostEnv = defaultHostEnv()): HostConfigLocation[] {
	const primary: HostConfigLocation = {
		path: hostConfigPath(hostRoot, host, env),
		format: host.format,
		serversPath: [host.serversKey],
		scope: host.scope,
	};
	const extra = host.extraConfigLocations?.(hostRoot, env) ?? [];
	const seen = new Set<string>();
	return [primary, ...extra].filter((location) => {
		const key = `${path.resolve(location.path).toLowerCase()}|${location.serversPath.join("/").toLowerCase()}`;
		if (seen.has(key)) return false;
		seen.add(key);
		return true;
	});
}

/**
 * Walks `serversPath` into a parsed config. A segment that is an absolute
 * path also matches keys that spell the same path differently (separators,
 * case), which is how ~/.claude.json keys its per-project sections.
 */
export function getServersAtPath(config: JsonObject, serversPath: string[]): JsonObject | null {
	let node: unknown = config;
	for (const segment of serversPath) {
		if (!isRecord(node)) return null;
		if (segment in node) {
			node = node[segment];
			continue;
		}
		if (!path.isAbsolute(segment)) return null;
		const wanted = normalizeForConfig(path.resolve(segment)).toLowerCase().replace(/\/+$/, "");
		const key = Object.keys(node).find((k) => normalizeForConfig(k).toLowerCase().replace(/\/+$/, "") === wanted);
		if (key === undefined) return null;
		node = node[key];
	}
	return isRecord(node) ? node : null;
}

export function hostSkillPath(hostRoot: string, host: HostTarget): string {
	return path.join(hostRoot, ...host.skillTargetRelPath);
}

/** Where a rendered-skill host gets the skill's references/ folder, or null (skills-dir hosts copy it in place). */
export function hostSkillReferencesPath(hostRoot: string, host: HostTarget): string | null {
	return host.skillReferencesRelPath ? path.join(hostRoot, ...host.skillReferencesRelPath) : null;
}

export function hostAgentPath(hostRoot: string, host: HostTarget): string | null {
	return host.agentTargetRelPath ? path.join(hostRoot, ...host.agentTargetRelPath) : null;
}

// ─── Connected-client identity ────────────────────────────────
//
// The initialize handshake tells us exactly which client launched us — far
// more reliable than sniffing for `.vscode/`, which exists in a huge fraction
// of repos regardless of whether Copilot is in play. server.ts feeds this in
// via `oninitialized`; cli.ts never does, so it stays undefined there and
// detection falls through to disk markers. The shared HTTP endpoint serves
// several clients from one process, so inside a request the calling session's
// own clientInfo (session-scope.ts) wins over the process-wide value.

let mcpClientName: string | undefined;

export function setMcpClientName(name: string | undefined): void {
	mcpClientName = normalizeClientName(name);
}

export function getMcpClientName(): string | undefined {
	const scope = currentSessionScope();
	if (scope) return normalizeClientName(scope.clientName);
	return mcpClientName;
}

function normalizeClientName(name: string | undefined): string | undefined {
	return typeof name === "string" && name.trim().length > 0 ? name.trim() : undefined;
}

/**
 * Most-specific-first match order.
 *
 * Cursor and Kiro are VS Code forks and identify themselves as e.g.
 * "cursor-vscode", so testing the vscode patterns first would classify every
 * such session as VS Code; Copilot CLI's name contains "copilot", which the
 * vscode patterns also match. Kept separate from HOST_TARGETS, whose order
 * defines output ordering.
 */
const CLIENT_MATCH_ORDER: readonly HostId[] = [
	"cline",
	"cursor",
	"kiro",
	"windsurf",
	"antigravity",
	"copilot-cli",
	"codex",
	"gemini",
	"zed",
	"claude-desktop",
	"claude",
	"vscode",
];

/** Maps a handshake clientInfo.name to a host, or null when unrecognised. */
export function hostFromClientName(clientName: string | undefined): HostId | null {
	if (!clientName) return null;
	for (const id of CLIENT_MATCH_ORDER) {
		const host = getHostTarget(id);
		if (host.clientNamePatterns.some((pattern) => pattern.test(clientName))) {
			return host.id;
		}
	}
	return null;
}

// ─── Host selection ───────────────────────────────────────────

export type HostDetectionSource = "client-info" | "project-markers" | "home-markers" | "default";

export interface HostDetection {
	hosts: HostId[];
	source: HostDetectionSource;
	evidence: string[];
}

export interface DetectHostsOptions {
	hostRoot: string;
	homeDir?: string;
	clientName?: string;
}

function markerExists(root: string, marker: string[]): boolean {
	return fs.existsSync(path.join(root, ...marker));
}

/**
 * Precedence ladder. The connected client wins outright: configuring the editor
 * you are sitting in is legible, whereas scattering .cursor/ and .claude/ into
 * a shared repo because a folder happened to exist is not.
 */
export function detectHosts(options: DetectHostsOptions): HostDetection {
	const homeDir = options.homeDir ?? os.homedir();
	const clientName = options.clientName ?? getMcpClientName();

	const fromClient = hostFromClientName(clientName);
	if (fromClient) {
		return {
			hosts: [fromClient],
			source: "client-info",
			evidence: [`MCP client identified itself as "${clientName}"`],
		};
	}

	const projectHits: HostId[] = [];
	const projectEvidence: string[] = [];
	for (const host of HOST_TARGETS) {
		const markers = [...host.strongMarkers, ...host.ownMarkers];
		const hit = markers.find((marker) => markerExists(options.hostRoot, marker));
		if (hit) {
			projectHits.push(host.id);
			projectEvidence.push(hit.join("/"));
		}
	}
	if (projectHits.length > 0) {
		return { hosts: projectHits, source: "project-markers", evidence: projectEvidence };
	}

	const homeHits: HostId[] = [];
	const homeEvidence: string[] = [];
	for (const host of HOST_TARGETS) {
		const hit = host.homeMarkers.find((marker) => markerExists(homeDir, marker));
		if (hit) {
			homeHits.push(host.id);
			homeEvidence.push(`~/${hit.join("/")}`);
		}
	}
	if (homeHits.length > 0) {
		return { hosts: homeHits, source: "home-markers", evidence: homeEvidence };
	}

	// Preserves the pre-multi-host behaviour exactly.
	return { hosts: ["vscode"], source: "default", evidence: [] };
}

const HOST_ALIASES: Record<string, HostId> = {
	vscode: "vscode",
	"vs-code": "vscode",
	"visual-studio-code": "vscode",
	code: "vscode",
	copilot: "vscode",
	"github-copilot": "vscode",
	cursor: "cursor",
	claude: "claude",
	"claude-code": "claude",
	claudecode: "claude",
	kiro: "kiro",
	"kiro-ide": "kiro",
	// Insiders reads the same .vscode/mcp.json.
	"vscode-insiders": "vscode",
	"code-insiders": "vscode",
	codex: "codex",
	"codex-cli": "codex",
	"openai-codex": "codex",
	gemini: "gemini",
	"gemini-cli": "gemini",
	antigravity: "antigravity",
	"google-antigravity": "antigravity",
	zed: "zed",
	windsurf: "windsurf",
	devin: "windsurf",
	"devin-desktop": "windsurf",
	cascade: "windsurf",
	cline: "cline",
	"claude-desktop": "claude-desktop",
	"claude-ai": "claude-desktop",
	claudedesktop: "claude-desktop",
	"copilot-cli": "copilot-cli",
	"github-copilot-cli": "copilot-cli",
};

export interface HostSelection {
	hosts: HostId[];
	/** Hosts the caller named. Only these may have user-level (global) config written. */
	explicit: HostId[];
	detection?: HostDetection;
}

/**
 * Accepts "auto" (default), "all", a single host, or an array mixing any of
 * those. An unrecognised value throws rather than silently configuring
 * nothing — a typo'd host that writes no files is worse than an error.
 *
 * "all" means every PROJECT-level host. User-level hosts (Claude Desktop,
 * Windsurf, Cline, Copilot CLI) edit a machine-wide file, so they are only
 * ever configured when named — "all" or a detected client is not consent to
 * rewrite ~/.config or %APPDATA%.
 */
export function parseHostSelection(
	raw: unknown,
	detect: () => HostDetection,
): HostSelection {
	const values: string[] = raw === undefined || raw === null
		? ["auto"]
		: Array.isArray(raw)
			? raw.map((v) => String(v))
			: String(raw).split(",");

	const normalized = values.map((v) => v.trim().toLowerCase()).filter((v) => v.length > 0);
	if (normalized.length === 0) normalized.push("auto");

	const selected = new Set<HostId>();
	const explicit = new Set<HostId>();
	let detection: HostDetection | undefined;

	for (const value of normalized) {
		if (value === "auto") {
			detection = detect();
			for (const id of detection.hosts) selected.add(id);
			continue;
		}
		if (value === "all") {
			for (const id of PROJECT_HOST_IDS) selected.add(id);
			continue;
		}
		const mapped = HOST_ALIASES[value];
		if (!mapped) {
			throw new Error(
				`Unknown host "${value}". Valid values: auto, all, ${HOST_IDS.join(", ")}.`,
			);
		}
		selected.add(mapped);
		explicit.add(mapped);
	}

	// Stable output order, independent of how the caller listed them.
	const hosts = HOST_IDS.filter((id) => selected.has(id));
	return { hosts, explicit: HOST_IDS.filter((id) => explicit.has(id)), detection };
}

/** Resolves a host name or alias, or null. */
export function resolveHostAlias(value: string): HostId | null {
	return HOST_ALIASES[value.trim().toLowerCase()] ?? null;
}

// ─── JSONC ────────────────────────────────────────────────────

/**
 * Strips // and /* *\/ comments plus trailing commas.
 *
 * VS Code documents mcp.json as JSONC and users write commented blocks into it,
 * so plain JSON.parse rejects a file written by following VS Code's own
 * documentation. Hand-rolled rather than pulling in jsonc-parser: this package
 * runs on three runtime dependencies and the scanner is small.
 *
 * Must be string- and escape-aware — `{"url":"https://x"}` has to survive.
 */
export function stripJsoncComments(input: string): { text: string; hadComments: boolean } {
	let out = "";
	let hadComments = false;
	let inString = false;
	let inLineComment = false;
	let inBlockComment = false;
	// Index in `out` of a comma that so far is followed only by whitespace.
	let pendingComma = -1;

	for (let i = 0; i < input.length; i++) {
		const ch = input[i];
		const next = input[i + 1];

		if (inLineComment) {
			if (ch === "\n") {
				inLineComment = false;
				out += ch;
			}
			continue;
		}

		if (inBlockComment) {
			if (ch === "*" && next === "/") {
				inBlockComment = false;
				i++;
			} else if (ch === "\n") {
				// Keep newlines so error line numbers stay meaningful.
				out += ch;
			}
			continue;
		}

		if (inString) {
			out += ch;
			if (ch === "\\") {
				// Copy the escaped character verbatim so \" does not end the string.
				if (next !== undefined) {
					out += next;
					i++;
				}
			} else if (ch === '"') {
				inString = false;
			}
			continue;
		}

		if (ch === '"') {
			inString = true;
			pendingComma = -1;
			out += ch;
			continue;
		}

		if (ch === "/" && next === "/") {
			inLineComment = true;
			hadComments = true;
			i++;
			continue;
		}

		if (ch === "/" && next === "*") {
			inBlockComment = true;
			hadComments = true;
			i++;
			continue;
		}

		// Trailing commas before } or ]. Tracked here, outside strings, rather
		// than with a regex over the output: a regex cannot tell `["[a, ]"]`
		// (a string value) from a real trailing comma, and rewrote other
		// servers' args in the user's config.
		if (ch === ",") {
			pendingComma = out.length;
			out += ch;
			continue;
		}
		if (ch === "}" || ch === "]") {
			if (pendingComma >= 0) {
				// Only whitespace (comments are already dropped) lies between.
				out = out.slice(0, pendingComma) + out.slice(pendingComma + 1);
			}
			pendingComma = -1;
			out += ch;
			continue;
		}
		if (pendingComma >= 0 && !/\s/.test(ch)) pendingComma = -1;

		out += ch;
	}

	return { text: out, hadComments };
}

export interface JsoncParseResult {
	value: JsonObject;
	hadComments: boolean;
}

/** Parses JSON or JSONC into an object. Throws on genuinely malformed input. */
export function parseJsonc(input: string): JsoncParseResult {
	// Strip a BOM: JSON.parse chokes on it.
	const text = input.charCodeAt(0) === 0xfeff ? input.slice(1) : input;
	const stripped = stripJsoncComments(text);
	const trimmed = stripped.text.trim();
	const parsed = trimmed.length === 0 ? {} : JSON.parse(trimmed);
	if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) {
		throw new Error("Expected a JSON object at the top level");
	}
	return { value: parsed as JsonObject, hadComments: stripped.hadComments };
}

// ─── Server entry ─────────────────────────────────────────────

function isRecord(value: unknown): value is JsonObject {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

export function normalizeForConfig(filePath: string): string {
	return filePath.split(path.sep).join("/");
}

/**
 * The launch command is identical for every host — absolute paths, no cwd, so
 * it does not depend on host-specific variable substitution (${userHome} and
 * ${workspaceFolder} are VS Code/Cursor-only and would land as literals in
 * Claude Code's .mcp.json). Only `type` varies.
 *
 * `node <root>/bin/launch.cjs`, like the Claude plugin's manifest: the
 * launcher classifies a failed start (one stderr line, exit 80–88) and hands
 * the host's folder over to the server it runs in its own package folder.
 * Entries in the older `npx --prefix <root> tsx <root>/src/server.ts` form are
 * still ours (entryTargetsServerRoot), so an install rewrites them in place.
 */
export function buildUnityServerConfig(
	host: HostTarget,
	serverRoot: string,
	projectPath?: string,
): JsonObject {
	const normalizedRoot = normalizeForConfig(serverRoot);
	return {
		...(host.emitType && { type: host.typeValue ?? "stdio" }),
		command: "node",
		args: [`${normalizedRoot}/bin/launch.cjs`],
		// UNITY_PROJECT_PATH lets the bridge read the project-hashed port file
		// (unity-mcp.{hash}.port) which carries the per-session handshake token.
		// Load-bearing when the host root differs from the Unity project.
		// Forward slashes to match args: JSON escapes backslashes, which makes a
		// hand-edited config easy to get wrong. path.resolve normalizes either
		// spelling back to native separators when the bridge reads it.
		...(projectPath && { env: { UNITY_PROJECT_PATH: normalizeForConfig(path.resolve(projectPath)) } }),
	};
}

/**
 * Our keys win — that is the point of re-running install — but anything else
 * the user added survives. The previous code assigned the whole entry, silently
 * discarding a hand-set cwd or UNITY_MCP_DISABLED_TOOLS on every install.
 */
export function mergeServerEntry(existing: unknown, next: JsonObject, defaults: JsonObject = {}): JsonObject {
	// Defaults (e.g. Copilot CLI's tools:["*"]) fill gaps but never override a
	// value the user narrowed.
	const withDefaults = (entry: JsonObject): JsonObject => {
		for (const [key, value] of Object.entries(defaults)) {
			if (!(key in entry)) entry[key] = value;
		}
		return entry;
	};
	if (!isRecord(existing)) return withDefaults({ ...next });

	const existingEnv = isRecord(existing.env) ? existing.env : undefined;
	const nextEnv = isRecord(next.env) ? next.env : undefined;
	const merged: JsonObject = withDefaults({ ...existing, ...next });

	if (existingEnv || nextEnv) {
		merged.env = { ...existingEnv, ...nextEnv };
	}

	// `type` is host-dependent: drop a stale one rather than carrying it over.
	if (!("type" in next)) delete merged.type;

	return merged;
}

/**
 * A leading home-folder variable as hand-written configs spell it: ${userHome}
 * (VS Code, Cursor), ${env:USERPROFILE} / ${env:HOME}, ${HOME}, $HOME,
 * %USERPROFILE%, %HOME% or ~, followed by a separator or nothing.
 */
const LEADING_HOME_VARIABLE = /^(?:\$\{userHome\}|\$\{env:(?:USERPROFILE|HOME)\}|\$\{HOME\}|\$HOME|%USERPROFILE%|%HOME%|~)(?=[\\/]|$)/i;

/** The value with a leading home-folder variable replaced by homeDir; other values unchanged. */
export function expandHomeVariable(value: string, homeDir: string): string {
	return value.replace(LEADING_HOME_VARIABLE, () => homeDir);
}

/**
 * Does this server entry point at our install?
 *
 * The old check exact-matched one args element against an absolute path, so the
 * cwd-style entry docs/install.md documents read as "not configured" forever —
 * and then got overwritten. Compares case-insensitively because this repo is
 * Windows-primary and C:\Users vs c:\users would otherwise diverge. A leading
 * home-folder variable is expanded with homeDir first, so `${userHome}/unity-mcp`
 * matches a clone directly in the home folder.
 */
export function entryTargetsServerRoot(entry: unknown, serverRoot: string, homeDir: string = os.homedir()): boolean {
	if (!isRecord(entry)) return false;

	// Config files are often written on another OS: compare with '/' only.
	const slashes = (value: string) => normalizeForConfig(value).replace(/\\/g, "/");
	const root = slashes(serverRoot).toLowerCase().replace(/\/+$/, "");
	const expectedServerPath = `${root}/src/server.ts`;
	const expectedLauncherPath = `${root}/bin/launch.cjs`;
	// The launcher (what we write) or tsx + the server itself (what earlier releases wrote).
	const isEntryScript = (arg: string) => arg.endsWith("src/server.ts") || arg.endsWith("bin/launch.cjs");

	const rawArgs = Array.isArray(entry.args) ? entry.args.filter((a): a is string => typeof a === "string") : [];
	// As written (for the trailing-segment fallback) and with a leading home variable expanded (for exact comparison).
	const writtenArgs = rawArgs.map((a) => slashes(a).toLowerCase());
	const args = rawArgs.map((a) => slashes(expandHomeVariable(a, homeDir)).toLowerCase());
	const writtenCwd = typeof entry.cwd === "string" ? slashes(entry.cwd).toLowerCase().replace(/\/+$/, "") : null;
	const cwd = typeof entry.cwd === "string"
		? slashes(expandHomeVariable(entry.cwd, homeDir)).toLowerCase().replace(/\/+$/, "")
		: null;

	// Absolute-args forms: node <root>/bin/launch.cjs (what we write), npx --prefix <root> tsx <root>/src/server.ts (before).
	if (args.some((arg) => arg === expectedLauncherPath || arg === expectedServerPath)) return true;
	// --prefix <root> form, even if the script path is spelled differently.
	if (args.some((arg) => arg === root)) return true;
	// cwd + relative args form (what docs/install.md documents).
	if (cwd === root && args.some(isEntryScript)) return true;
	// The same Claude Code plugin, started from the folder of another plugin version.
	if (entryTargetsOtherPluginVersion(entry, serverRoot, homeDir)) return true;

	// Fall back to comparing trailing segments, which survives variables this
	// check cannot expand (${workspaceFolder}, a config written on another
	// machine). Only for paths that actually carry such a variable: an absolute
	// path that merely shares the tail is another clone (…/other/servers/unity-mcp),
	// and matching it would overwrite that entry without force.
	const tail = root.split("/").slice(-2).join("/");
	if (tail.length > 0) {
		const expectedTails = [`${tail}/bin/launch.cjs`, `${tail}/src/server.ts`];
		if (writtenArgs.some((arg) => hasUnexpandedVariable(arg) && expectedTails.some((t) => arg.endsWith(t)))) return true;
		if (writtenCwd !== null && hasUnexpandedVariable(writtenCwd) && writtenCwd.endsWith(tail) && writtenArgs.some(isEntryScript)) return true;
	}

	return false;
}

/**
 * For a slash-separated path in Claude Code's plugin cache: the
 * `…/plugins/cache/<marketplace>/<plugin>` folder and the rest of the path
 * below the version folder, both lower-case for comparison, and the version
 * folder's name as written. Null for any other path.
 */
function pluginCacheParts(value: string): { pluginFolder: string; version: string; below: string } | null {
	const segments = value.split("/");
	// The deepest match, as claudePluginCacheVersionFolder finds it.
	for (let i = segments.length - 5; i >= 0; i--) {
		if (segments[i].toLowerCase() === "plugins" && segments[i + 1].toLowerCase() === "cache") {
			return {
				pluginFolder: segments.slice(0, i + 4).join("/").toLowerCase(),
				version: segments[i + 4],
				below: segments.slice(i + 5).join("/").toLowerCase(),
			};
		}
	}
	return null;
}

/** A config path with '/' only and no trailing slash, as written otherwise. */
const slashPath = (value: string) => normalizeForConfig(value).replace(/\\/g, "/").replace(/\/+$/, "");

/**
 * The name of the version folder, as written, when `folder` is the server root
 * in another version folder of the Claude Code plugin serverRoot runs from;
 * else null.
 */
function otherPluginVersionOf(folder: string, serverRoot: string, homeDir: string): string | null {
	const own = pluginCacheParts(slashPath(serverRoot));
	if (own === null) return null;
	const parts = pluginCacheParts(slashPath(expandHomeVariable(folder, homeDir)));
	return parts !== null && parts.pluginFolder === own.pluginFolder && parts.below === own.below
		&& parts.version.toLowerCase() !== own.version.toLowerCase() ? parts.version : null;
}

/** Is `folder` the server root in another version folder of the Claude Code plugin serverRoot runs from? */
export function isOtherPluginVersionRoot(folder: string, serverRoot: string, homeDir: string = os.homedir()): boolean {
	return otherPluginVersionOf(folder, serverRoot, homeDir) !== null;
}

/**
 * The version folder (its name, as written) of the same Claude Code plugin
 * that this entry starts the server from, when that is another version than
 * the one serverRoot runs from; else null. See entryTargetsOtherPluginVersion.
 */
export function entryPluginVersion(entry: unknown, serverRoot: string, homeDir: string = os.homedir()): string | null {
	if (!isRecord(entry)) return null;
	const entryScript = /\/(?:bin\/launch\.cjs|src\/server\.ts)$/i;
	const args = Array.isArray(entry.args)
		? entry.args.filter((a): a is string => typeof a === "string").map((a) => slashPath(expandHomeVariable(a, homeDir)))
		: [];
	// node <root>/bin/launch.cjs, tsx <root>/src/server.ts, or --prefix <root>.
	for (const arg of args) {
		const version = otherPluginVersionOf(entryScript.test(arg) ? arg.replace(entryScript, "") : arg, serverRoot, homeDir);
		if (version !== null) return version;
	}
	// cwd + relative args.
	if (typeof entry.cwd !== "string" || !args.some((arg) => /(?:^|\/)(?:bin\/launch\.cjs|src\/server\.ts)$/i.test(arg))) return null;
	return otherPluginVersionOf(entry.cwd, serverRoot, homeDir);
}

/** What Claude Code writes into a plugin version folder it has replaced, before it removes the folder. */
export const CLAUDE_PLUGIN_ORPHANED_MARKER = ".orphaned_at";

/**
 * Does serverRoot run from a plugin version folder that Claude Code has
 * replaced (it holds `.orphaned_at`) while the entry's version folder is still
 * current? A session started before a plugin update keeps running from the old
 * folder for a while. Its install must not move the newer version's entries
 * back onto a folder that is about to be removed, and its doctor must not call
 * them out of date.
 */
export function runsSupersededPluginCopy(entry: unknown, serverRoot: string, homeDir: string = os.homedir()): boolean {
	const version = entryPluginVersion(entry, serverRoot, homeDir);
	const own = version === null ? null : claudePluginCacheVersionFolder(serverRoot);
	if (version === null || own === null) return false;
	const entryFolder = path.join(path.dirname(own), version);
	return fs.existsSync(path.join(own, CLAUDE_PLUGIN_ORPHANED_MARKER))
		&& fs.existsSync(entryFolder)
		&& !fs.existsSync(path.join(entryFolder, CLAUDE_PLUGIN_ORPHANED_MARKER));
}

/**
 * Does this entry start the server from another version folder of the same
 * Claude Code plugin that serverRoot runs from
 * (`…/plugins/cache/<marketplace>/<plugin>/<version>`)? An entry written from
 * the plugin before a plugin update points at the previous version's folder,
 * which Claude Code removes some days later. It is still this install's
 * entry: a re-run repoints it, rather than leaving it alone as another
 * install's (project files) or adding a second entry next to it (user files).
 */
export function entryTargetsOtherPluginVersion(entry: unknown, serverRoot: string, homeDir: string = os.homedir()): boolean {
	return entryPluginVersion(entry, serverRoot, homeDir) !== null;
}

/**
 * Does an entry of ours (entryTargetsServerRoot) start the server through
 * bin/launch.cjs, as unity_install_package writes it? False for the form of
 * earlier releases (npx/tsx + src/server.ts), which still works but gets no
 * classified startup-failure line: re-running the install rewrites it.
 */
export function entryUsesLauncher(entry: unknown): boolean {
	if (!isRecord(entry) || !Array.isArray(entry.args)) return false;
	return entry.args.some((arg) => typeof arg === "string" && normalizeForConfig(arg).replace(/\\/g, "/").toLowerCase().endsWith("bin/launch.cjs"));
}

/** `${userHome}/…`, `~/…`, `%USERPROFILE%\…`, `$HOME/…` — a path the host expands, not us. */
export function hasUnexpandedVariable(value: string): boolean {
	return /\$\{[^}]*\}/.test(value)
		|| /^~(?:[\\/]|$)/.test(value)
		|| /%[A-Za-z_][A-Za-z0-9_]*%/.test(value)
		|| /\$[A-Za-z_][A-Za-z0-9_]*/.test(value);
}

// ─── Entry naming ─────────────────────────────────────────────

export const DEFAULT_ENTRY_NAME = "unity-mcp";

function pinnedProject(entry: unknown): string | null {
	if (!isRecord(entry) || !isRecord(entry.env)) return null;
	const value = entry.env.UNITY_PROJECT_PATH;
	return typeof value === "string" && value.trim().length > 0 ? value : null;
}

function samePath(a: string, b: string): boolean {
	const norm = (p: string) => normalizeForConfig(path.resolve(p)).toLowerCase().replace(/\/+$/, "");
	return norm(a) === norm(b);
}

/** `unity-mcp-<folder>`: hyphens only, since Gemini rejects underscores and Codex wants a bare-ish key. */
export function projectEntrySlug(projectPath: string): string {
	return path.basename(path.resolve(projectPath))
		.normalize("NFKD")
		.replace(/[\u0300-\u036f]/g, "")
		.toLowerCase()
		.replace(/[^a-z0-9]+/g, "-")
		.replace(/^-+|-+$/g, "")
		.slice(0, 40);
}

function shortHash(text: string): string {
	// FNV-1a: stable, dependency-free, plenty for disambiguating two folders.
	let hash = 0x811c9dc5;
	for (let i = 0; i < text.length; i++) {
		hash ^= text.charCodeAt(i);
		hash = Math.imul(hash, 0x01000193) >>> 0;
	}
	return hash.toString(16).padStart(8, "0").slice(0, 6);
}

export interface EntryNameChoice {
	name: string;
	reason: "default" | "existing-entry" | "per-project";
}

/**
 * Which server name to write.
 *
 * Project-level configs belong to one workspace, so the entry is always
 * "unity-mcp". A USER-level config is shared by every project on the machine
 * and every entry pins UNITY_PROJECT_PATH, so a single "unity-mcp" entry would
 * silently retarget whichever project was installed last. Instead:
 *  1. reuse an entry of ours already pinned to this project (idempotent);
 *  2. else take "unity-mcp" while it is free;
 *  3. else add "unity-mcp-<folder>" (plus a short path hash if that name is
 *     taken by something else), leaving the other project's entry alone.
 * The tradeoff: each project adds one server to the host, so a host with two
 * projects lists two unity-mcp servers. Disable the one you are not using.
 * `alwaysPerProject` skips the plain name: Claude Desktop's Code tab prefers a
 * claude_desktop_config.json entry over a same-named project .mcp.json entry
 * (code.claude.com/docs/en/desktop), so a pinned "unity-mcp" there would
 * silently drive another project's editor.
 */
export function chooseServerEntryName(
	servers: JsonObject,
	scope: HostScope,
	serverRoot: string,
	projectPath: string | undefined,
	alwaysPerProject = false,
): EntryNameChoice {
	if (scope === "project" || !projectPath) return { name: DEFAULT_ENTRY_NAME, reason: "default" };

	const ours = Object.entries(servers).filter(([, entry]) => entryTargetsServerRoot(entry, serverRoot));
	const forThisProject = ours.filter(([name, entry]) => {
		if (alwaysPerProject && name === DEFAULT_ENTRY_NAME) return false;
		const pinned = pinnedProject(entry);
		return pinned !== null && samePath(pinned, projectPath);
	});
	if (forThisProject.length > 0) {
		const preferred = forThisProject.find(([name]) => name === DEFAULT_ENTRY_NAME) ?? forThisProject[0];
		return { name: preferred[0], reason: "existing-entry" };
	}
	if (!alwaysPerProject && !(DEFAULT_ENTRY_NAME in servers)) return { name: DEFAULT_ENTRY_NAME, reason: "default" };

	const slug = projectEntrySlug(projectPath);
	const base = slug.length > 0 ? `${DEFAULT_ENTRY_NAME}-${slug}` : `${DEFAULT_ENTRY_NAME}-${shortHash(path.resolve(projectPath))}`;
	if (!(base in servers)) return { name: base, reason: "per-project" };
	return { name: `${base}-${shortHash(normalizeForConfig(path.resolve(projectPath)).toLowerCase())}`, reason: "per-project" };
}

// ─── Cursor rules ─────────────────────────────────────────────

export interface Frontmatter {
	data: Record<string, string>;
	body: string;
}

/** Flat `key: value` frontmatter only — that is all SKILL.md uses. */
export function parseFrontmatter(text: string): Frontmatter {
	const match = /^---\r?\n([\s\S]*?)\r?\n---\r?\n?/.exec(text);
	if (!match) return { data: {}, body: text };

	const data: Record<string, string> = {};
	for (const line of match[1].split(/\r?\n/)) {
		const kv = /^([A-Za-z0-9_-]+):\s*(.*)$/.exec(line);
		if (!kv) continue;
		let value = kv[2].trim();
		if ((value.startsWith('"') && value.endsWith('"')) || (value.startsWith("'") && value.endsWith("'"))) {
			value = value.slice(1, -1);
		}
		data[kv[1]] = value;
	}

	return { data, body: text.slice(match[0].length) };
}

/**
 * SKILL.md points at its own `references/…` files relative to the skill
 * folder. A rendered rule/steering file has no such folder next to it, so
 * those mentions are rewritten to the repo-relative copy the installer
 * makes (e.g. `.cursor/unity-mcp/references/tools.md`). Only path-shaped
 * mentions match — `references/` not preceded by a word char, `/`, `.` or `-`.
 *
 * Only SKILL.md is rewritten. The reference files are copied as they are, so
 * they name each other relative to their own folder (`errors.md`,
 * `domains/playtesting.md`), which holds in the skill folder and in the copy.
 */
export function rewriteSkillReferencePaths(markdown: string, referencesDir: string): string {
	const dir = referencesDir.replace(/\\/g, "/").replace(/\/+$/, "");
	return markdown.replace(/(^|[^\w/.-])references\//g, (_m, lead: string) => `${lead}${dir}/`);
}

const CURSOR_RULE_GLOBS = [
	"**/*.cs",
	"Assets/**",
	"Packages/**",
	"ProjectSettings/**",
	"**/*.unity",
	"**/*.prefab",
	"**/*.asset",
];

/**
 * Cursor rules are .mdc: YAML frontmatter plus a body. This is a rewrite rather
 * than a copy — SKILL.md's own frontmatter keys mean nothing to Cursor.
 *
 * alwaysApply is false on purpose: an always-applied rule is prepended to every
 * request in the repo, and the skill is only needed for Unity work.
 */
export function renderCursorRule(skillMarkdown: string, referencesDir?: string): string {
	const { data, body: rawBody } = parseFrontmatter(skillMarkdown);
	const body = referencesDir ? rewriteSkillReferencePaths(rawBody, referencesDir) : rawBody;
	const description = (data.description ?? "Unity Editor workflows via the unity-mcp MCP server.")
		.replace(/\s+/g, " ")
		.trim();

	return [
		"---",
		`description: ${JSON.stringify(description)}`,
		`globs: ${JSON.stringify(CURSOR_RULE_GLOBS)}`,
		"alwaysApply: false",
		"---",
		"<!-- Generated by unity-mcp unity_install_package — edits are overwritten. -->",
		"",
		body.trimStart(),
	].join("\n");
}

// ─── Kiro steering ────────────────────────────────────────────

/**
 * Kiro steering files are Markdown under .kiro/steering/ whose YAML frontmatter
 * must be the very first content in the file (kiro.dev/docs/steering). Same
 * rewrite as the Cursor rule: SKILL.md's keys mean nothing to Kiro.
 *
 * `inclusion: manual` on purpose, for the same reason alwaysApply is false for
 * Cursor: an always-included steering file loads into every chat. The user
 * pulls it in with #unity-mcp in chat.
 */
export function renderKiroSteering(skillMarkdown: string, referencesDir?: string): string {
	const { body: rawBody } = parseFrontmatter(skillMarkdown);
	const body = referencesDir ? rewriteSkillReferencePaths(rawBody, referencesDir) : rawBody;
	return [
		"---",
		"inclusion: manual",
		"---",
		"<!-- Generated by unity-mcp unity_install_package — edits are overwritten. -->",
		"",
		body.trimStart(),
	].join("\n");
}

/**
 * The rendered single-file form of the skill for the host, or null when the
 * host takes the skill directory verbatim. Lets the installer dispatch on one
 * call instead of growing an if-chain per rendered-file host.
 */
export function renderHostSkillFile(host: HostTarget, skillMarkdown: string): string | null {
	const referencesDir = host.skillReferencesRelPath?.join("/");
	switch (host.skillDelivery) {
		case "cursor-rules":
			return renderCursorRule(skillMarkdown, referencesDir);
		case "kiro-steering":
			return renderKiroSteering(skillMarkdown, referencesDir);
		case "skills-dir":
		case "none":
			return null;
	}
}

// ─── Host root ────────────────────────────────────────────────

export interface HostRootResolution {
	hostRoot: string;
	isRepoRoot: boolean;
}

/**
 * Where editor config actually belongs.
 *
 * Config was previously written into the Unity project folder, but a Unity
 * project is very often a subfolder of the repo the editor opens — and every
 * host reads its config from the folder that was opened. The file was written,
 * nothing errored, and it was simply never read.
 */
export function resolveHostRoot(projectPath: string, explicitHostRoot?: string): HostRootResolution {
	if (explicitHostRoot) {
		return { hostRoot: path.resolve(explicitHostRoot), isRepoRoot: false };
	}

	let current = path.resolve(projectPath);
	// Stop at the filesystem root; path.dirname("/") === "/".
	for (;;) {
		if (fs.existsSync(path.join(current, ".git"))) {
			return { hostRoot: current, isRepoRoot: current !== path.resolve(projectPath) };
		}
		const parent = path.dirname(current);
		if (parent === current) break;
		current = parent;
	}

	return { hostRoot: path.resolve(projectPath), isRepoRoot: false };
}
