/**
 * Coexistence: other Unity MCP servers (and duplicate registrations of this
 * one) sitting in the same host config.
 *
 * Two Unity bridges in one host is legal but costly: both editor plugins load,
 * the agent sees two overlapping tool sets and picks between them more or less
 * at random, and a duplicate of OUR server starts two bridges that compete for
 * the same editor. Unity's own `unity mcp configure` checks for a
 * plugin-provided registration before writing its own; this module does the
 * same for every server we know about — and only ever REPORTS. Removing
 * somebody's working server is the user's call.
 *
 * Pure: takes already-parsed server maps, so every rule is unit-testable.
 */

import * as path from "node:path";
import { entryTargetsServerRoot, normalizeForConfig, type HostId, type JsonObject } from "./hosts.js";
import { isOwnClaudePluginId } from "./repo-identity.js";

export type CoexistenceKind =
	| "unity-official-cli"
	| "coplay-mcp-for-unity"
	| "ivanmurzak-ai-game-developer"
	| "codergamester-mcp-unity"
	| "unity-mcp-duplicate"
	| "unity-mcp-other-install"
	| "unity-mcp-claude-plugin"
	| "unity-official-claude-plugin";

export interface CoexistenceFinding {
	host: HostId;
	/** Server entry name, or the plugin id for plugin findings. */
	server: string;
	kind: CoexistenceKind;
	configPath: string;
	advice: string;
}

function isRecord(value: unknown): value is JsonObject {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function stringsOf(entry: JsonObject): { command: string; args: string[]; haystack: string } {
	const command = typeof entry.command === "string" ? entry.command : "";
	const args = Array.isArray(entry.args) ? entry.args.filter((a): a is string => typeof a === "string") : [];
	// Zed's legacy shape nests the launch spec: { command: { path, args } }.
	const nested = isRecord(entry.command) ? entry.command : null;
	const nestedCommand = nested && typeof nested.path === "string" ? nested.path : "";
	const nestedArgs = nested && Array.isArray(nested.args) ? nested.args.filter((a): a is string => typeof a === "string") : [];
	const urls = ["url", "httpUrl", "serverUrl"].map((k) => entry[k]).filter((v): v is string => typeof v === "string");
	const allArgs = [...args, ...nestedArgs];
	return {
		command: command || nestedCommand,
		args: allArgs,
		// Forward slashes on every OS, so a config written on Windows matches the same patterns on macOS and Linux.
		haystack: [command, nestedCommand, ...allArgs, ...urls].map((s) => normalizeForConfig(s).replace(/\\/g, "/").toLowerCase()).join(" "),
	};
}

function commandBase(command: string): string {
	return path.posix.basename(normalizeForConfig(command).replace(/\\/g, "/")).toLowerCase().replace(/\.(exe|cmd|bat)$/, "");
}

function envProjectPath(entry: JsonObject): string | null {
	const env = isRecord(entry.env) ? entry.env : null;
	const value = env && typeof env.UNITY_PROJECT_PATH === "string" ? env.UNITY_PROJECT_PATH : null;
	return value && value.trim().length > 0 ? value : null;
}

export function sameProjectPath(a: string, b: string): boolean {
	const norm = (p: string) => normalizeForConfig(path.resolve(p)).toLowerCase().replace(/\/+$/, "");
	return norm(a) === norm(b);
}

/**
 * Classifies one server entry as a known Unity MCP server, or null.
 *
 * Exported so `unity_doctor` and tests share one rule set. The rules are
 * deliberately specific — a generic "contains unity" match would flag every
 * project-specific tool that happens to mention the engine.
 */
export function classifyUnityServer(name: string, entry: unknown, serverRoot: string): CoexistenceKind | null {
	if (!isRecord(entry)) return null;
	const { command, args, haystack } = stringsOf(entry);
	const lowerName = name.toLowerCase();

	// Ours first: a duplicate of this exact install, or another clone of it.
	if (entryTargetsServerRoot(entry, serverRoot)) return "unity-mcp-duplicate";
	// A clone named unity-mcp, or a Claude Code plugin cache folder (plugins/cache/<marketplace>/unity-mcp/<version>).
	if (/unity-mcp\/(src\/server\.ts|bin\/launch\.cjs)/.test(haystack) || /plugins\/cache\/[^/]+\/unity-mcp\/[^/]+\/(src\/server\.ts|bin\/launch\.cjs)/.test(haystack)) return "unity-mcp-other-install";

	// Unity's official CLI: `unity mcp [--server editor]` (docs.unity.com/en-us/unity-cli).
	if (commandBase(command) === "unity" && args[0]?.toLowerCase() === "mcp") return "unity-official-cli";

	// CoplayDev "MCP for Unity": `uvx --from mcpforunityserver mcp-for-unity`,
	// older `uv run --directory …/UnityMcpServer/src server.py`, server key "unityMCP".
	if (
		/mcpforunityserver|mcp-for-unity|mcpforunity|unitymcpserver/.test(haystack) ||
		/^unitymcp$/.test(lowerName) ||
		/^mcp[-_ ]?for[-_ ]?unity$/.test(lowerName)
	) {
		return "coplay-mcp-for-unity";
	}

	// IvanMurzak "AI Game Developer" (Unity-MCP): server key "ai-game-developer",
	// gamedev-mcp-server binary under Library/mcp-server, docker image, unity-mcp-cli.
	if (
		lowerName === "ai-game-developer" ||
		/gamedev-mcp-server|aigamedeveloper\/mcp-server|unity-mcp-cli|library\/mcp-server\//.test(haystack)
	) {
		return "ivanmurzak-ai-game-developer";
	}

	// CoderGamester mcp-unity: `node …/mcp-unity/Server~/build/index.js`.
	if (lowerName === "mcp-unity" || /com\.gamelovers\.mcp-unity|mcp-unity\/server~|server~\/build\/index\.js/.test(haystack)) {
		return "codergamester-mcp-unity";
	}

	return null;
}

const COMPETITOR_LABEL: Partial<Record<CoexistenceKind, string>> = {
	"unity-official-cli": "Unity's official `unity mcp` server",
	"coplay-mcp-for-unity": "CoplayDev MCP for Unity",
	"ivanmurzak-ai-game-developer": "IvanMurzak AI Game Developer (Unity-MCP)",
	"codergamester-mcp-unity": "CoderGamester mcp-unity",
};

export function adviceFor(kind: CoexistenceKind, server: string, configPath: string, ownName = "unity-mcp"): string {
	switch (kind) {
		case "unity-official-cli":
			return `"${server}" runs Unity's official \`unity mcp\` server, which exposes the commands of Unity's Pipeline package. It coexists with unity-mcp (separate transport, no shared state), but both offer overlapping editor tools, so agents may switch between them mid-task. Keep it only if you need Pipeline-only commands — unity-mcp's unity_pipeline tool already reaches them — otherwise disable one of the two in ${configPath}.`;
		case "coplay-mcp-for-unity":
		case "ivanmurzak-ai-game-developer":
		case "codergamester-mcp-unity":
			return `"${server}" is ${COMPETITOR_LABEL[kind]}, a separate Unity bridge with its own editor package. Running both loads two editor plugins and gives the agent two overlapping tool sets. Pick one: disable the other entry in ${configPath} (and remove its Unity package if nothing else uses it).`;
		case "unity-mcp-duplicate":
			return `"${server}" launches this same unity-mcp install as "${ownName}" does. The host starts two bridges to the same editor and lists every tool twice. Remove one of the two entries from ${configPath}.`;
		case "unity-mcp-other-install":
			return `"${server}" runs unity-mcp from a different clone. Two copies of the server can disagree on plugin version and compete for the editor. Remove it from ${configPath}, or point it at this install.`;
		case "unity-mcp-claude-plugin":
			return `The unity-mcp Claude Code plugin (${server}, enabled in ${configPath}) already registers this server and ships the skill, so a project .mcp.json "unity-mcp" entry or .claude/skills/unity-mcp copy duplicates both — unity_install_package skips them while the plugin is enabled. If both exist, remove the .mcp.json entry, or keep it (e.g. to pin UNITY_PROJECT_PATH for a nested project; allowDuplicate:true writes it) and disable the plugin for this project with "enabledPlugins": {"${server}": false} in .claude/settings.json.`;
		case "unity-official-claude-plugin":
			return `Unity's Claude Code plugin (${server}) adds skills only — its unity-cli skill shells out to the \`unity\` CLI — so it coexists with unity-mcp. Its skill does compete for the same Unity tasks: prefer unity-mcp tools for work inside a running editor and keep the \`unity\` CLI for editor installs, licensing and headless builds (say so in CLAUDE.md), or disable it for this project with "enabledPlugins": {"${server}": false} in .claude/settings.json.`;
	}
}

export interface ScanOptions {
	host: HostId;
	configPath: string;
	serverRoot: string;
	/** The entry name we own (or are about to write) in this config. */
	ownName?: string;
	/** Project being configured: entries of ours pinned to OTHER projects are legitimate. */
	projectPath?: string;
}

/** Findings for one parsed server map. Our own entry is never reported. */
export function scanServersForCoexistence(servers: JsonObject, options: ScanOptions): CoexistenceFinding[] {
	const findings: CoexistenceFinding[] = [];
	const ownName = options.ownName ?? "unity-mcp";
	for (const [name, entry] of Object.entries(servers)) {
		if (name === ownName) continue;
		const kind = classifyUnityServer(name, entry, options.serverRoot);
		if (!kind) continue;
		if (kind === "unity-mcp-duplicate" && options.projectPath && isRecord(entry)) {
			// A user-level config holds one entry per project by design.
			const pinned = envProjectPath(entry);
			if (pinned && !sameProjectPath(pinned, options.projectPath)) continue;
		}
		findings.push({ host: options.host, server: name, kind, configPath: options.configPath, advice: adviceFor(kind, name, options.configPath, ownName) });
	}
	return findings;
}

// ─── Claude Code plugins ──────────────────────────────────────

/** Unity's official plugin: `claude plugin install unity@unity-agent-plugin`. */
export const UNITY_CLAUDE_PLUGIN_ID = "unity@unity-agent-plugin";

export interface ClaudeSettingsLayer {
	path: string;
	settings: JsonObject | null;
}

/**
 * Effective `enabledPlugins` across Claude Code's settings layers, lowest
 * precedence first (user → project → local), so a project can switch off a
 * user-enabled plugin. Returns pluginId → the settings file that decided it.
 */
export function effectiveEnabledPlugins(layers: ClaudeSettingsLayer[]): Map<string, { enabled: boolean; path: string }> {
	const result = new Map<string, { enabled: boolean; path: string }>();
	for (const layer of layers) {
		const enabled = layer.settings && isRecord(layer.settings.enabledPlugins) ? layer.settings.enabledPlugins : null;
		if (!enabled) continue;
		for (const [id, value] of Object.entries(enabled)) {
			if (typeof value === "boolean") result.set(id, { enabled: value, path: layer.path });
		}
	}
	return result;
}

export function claudePluginFindings(layers: ClaudeSettingsLayer[]): CoexistenceFinding[] {
	const findings: CoexistenceFinding[] = [];
	for (const [id, state] of effectiveEnabledPlugins(layers)) {
		if (!state.enabled) continue;
		const kind: CoexistenceKind | null = isOwnClaudePluginId(id)
			? "unity-mcp-claude-plugin"
			: id === UNITY_CLAUDE_PLUGIN_ID
				? "unity-official-claude-plugin"
				: null;
		if (kind) findings.push({ host: "claude", server: id, kind, configPath: state.path, advice: adviceFor(kind, id, state.path) });
	}
	return findings;
}
