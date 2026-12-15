/**
 * Reading and writing host MCP config files (JSON/JSONC and Codex TOML),
 * project- or user-level, plus the coexistence scan over them.
 *
 * Kept apart from hosts.ts (the pure host table) and local-tools.ts (the MCP
 * tool handlers) so the file-system rules — atomic replace, backup-once for
 * machine-wide files, refuse-what-we-cannot-prove-safe for TOML — are tested
 * directly against temp directories with an injected HostEnv.
 */

import * as fs from "node:fs";
import * as path from "node:path";
import {
	claudePluginFindings,
	effectiveEnabledPlugins,
	scanServersForCoexistence,
	type ClaudeSettingsLayer,
	type CoexistenceFinding,
} from "./host-coexistence.js";
import {
	buildUnityServerConfig,
	chooseServerEntryName,
	claudeConfigDir,
	DEFAULT_ENTRY_NAME,
	entryTargetsOtherPluginVersion,
	isOtherPluginVersionRoot,
	runsSupersededPluginCopy,
	entryTargetsServerRoot,
	entryUsesLauncher,
	getServersAtPath,
	hostConfigLocations,
	hostConfigPath,
	mergeServerEntry,
	parseJsonc,
	type EntryNameChoice,
	type HostConfigLocation,
	type HostEnv,
	type HostId,
	type HostScope,
	type HostTarget,
	type JsonObject,
} from "./hosts.js";
import { OWN_CLAUDE_PLUGIN_IDS } from "./repo-identity.js";
import { readTomlKey, readTomlMcpServers, upsertTomlMcpServer, type TomlTable } from "./toml-lite.js";

function isRecord(value: unknown): value is JsonObject {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function errorMessage(error: unknown): string {
	return error instanceof Error ? error.message : String(error);
}

// ─── File primitives ──────────────────────────────────────────

/**
 * Write-then-rename, so a crash or a concurrent reader never sees half a
 * config. Hosts like Claude Desktop re-read their file while running.
 */
export function writeFileAtomic(filePath: string, text: string): void {
	// A symlinked config (dotfiles repos) must stay a symlink: renaming over
	// the link would replace it with a regular file and silently fork the
	// user's config. Write through to the resolved target instead.
	const target = resolveSymlinkTarget(filePath);
	fs.mkdirSync(path.dirname(target), { recursive: true });
	let mode: number | undefined;
	try {
		mode = fs.statSync(target).mode & 0o7777;
	} catch {
		// New file: default mode.
	}
	const temp = `${target}.${process.pid}.${Date.now().toString(36)}.tmp`;
	try {
		fs.writeFileSync(temp, text, mode !== undefined ? { mode } : undefined);
		// writeFileSync's mode is masked by umask; set it exactly (POSIX —
		// a no-op beyond the read-only bit on Windows).
		if (mode !== undefined && process.platform !== "win32") fs.chmodSync(temp, mode);
		fs.renameSync(temp, target);
	} catch (error) {
		fs.rmSync(temp, { force: true });
		throw error;
	}
}

/** Follows a symlink chain (even a dangling one) to the path to write. */
function resolveSymlinkTarget(filePath: string): string {
	let current = filePath;
	for (let hops = 0; hops < 32; hops++) {
		let stat: fs.Stats;
		try {
			stat = fs.lstatSync(current);
		} catch {
			return current;
		}
		if (!stat.isSymbolicLink()) return current;
		current = path.resolve(path.dirname(current), fs.readlinkSync(current));
	}
	throw new Error(`Too many levels of symbolic links: ${filePath}`);
}

export const BACKUP_SUFFIX = ".unity-mcp.bak";

/**
 * Copies a machine-wide config aside before the first change we ever make to
 * it. Later runs leave that backup alone, so it keeps the pre-unity-mcp state
 * rather than whatever the previous install wrote.
 */
export function backupOnce(filePath: string): string | null {
	const backup = `${filePath}${BACKUP_SUFFIX}`;
	if (!fs.existsSync(filePath) || fs.existsSync(backup)) return null;
	fs.copyFileSync(filePath, backup);
	return backup;
}

// ─── Reading ──────────────────────────────────────────────────

export interface ConfigRead {
	location: HostConfigLocation;
	exists: boolean;
	servers: JsonObject | null;
	parseError?: string;
}

export function readConfigLocation(location: HostConfigLocation): ConfigRead {
	if (!fs.existsSync(location.path)) return { location, exists: false, servers: null };
	try {
		const text = fs.readFileSync(location.path, "utf8");
		if (location.format === "toml") {
			const servers = location.serversPath[0] === "mcp_servers" ? readTomlMcpServers(text).servers as JsonObject : null;
			return { location, exists: true, servers };
		}
		return { location, exists: true, servers: getServersAtPath(parseJsonc(text).value, location.serversPath) };
	} catch (error) {
		return { location, exists: true, servers: null, parseError: errorMessage(error) };
	}
}

function samePath(a: string, b: string): boolean {
	const norm = (p: string) => path.resolve(p).split(path.sep).join("/").toLowerCase().replace(/\/+$/, "");
	return norm(a) === norm(b);
}

function pinnedTo(entry: unknown, projectPath: string): boolean {
	if (!isRecord(entry) || !isRecord(entry.env)) return false;
	const pinned = entry.env.UNITY_PROJECT_PATH;
	return typeof pinned === "string" && samePath(pinned, projectPath);
}

export interface HostConfigStatus {
	host: HostId;
	label: string;
	scope: HostScope;
	path: string;
	exists: boolean;
	configured: boolean;
	/**
	 * The entry named "unity-mcp" starts another install (another clone or
	 * folder, another plugin's copy, or another server). In a project-level
	 * config unity_install_package repoints it only with force:true; in a
	 * machine-wide config it adds a per-project entry instead. Absent otherwise.
	 */
	foreignEntry?: true;
	/** Name of the entry that serves this project, when configured. */
	entryName?: string;
	/** That entry still has the form earlier releases wrote (npx/tsx + src/server.ts), not bin/launch.cjs: unity_install_package rewrites it in place. */
	outdatedEntry?: true;
	/** That entry starts the server from another version folder of the same Claude Code plugin, which Claude Code removes some days after a plugin update: unity_install_package repoints it in place. */
	otherPluginVersion?: true;
	parseError?: string;
}

/**
 * Is this host wired to our server? For a user-level file with a project
 * given, only an entry pinned to that project counts — another project's
 * entry does not serve this one.
 */
export function readHostStatus(
	hostRoot: string,
	host: HostTarget,
	env: HostEnv,
	serverRoot: string,
	projectPath?: string,
): HostConfigStatus {
	const configPath = hostConfigPath(hostRoot, host, env);
	const base = { host: host.id, label: host.label, scope: host.scope, path: configPath };
	const read = readConfigLocation({ path: configPath, format: host.format, serversPath: [host.serversKey], scope: host.scope });
	if (!read.exists) return { ...base, exists: false, configured: false };
	if (read.parseError) return { ...base, exists: true, configured: false, parseError: read.parseError };

	const servers = read.servers ?? {};
	const ours = Object.entries(servers).filter(([, entry]) => entryTargetsServerRoot(entry, serverRoot));
	const serving = host.scope === "user" && projectPath
		? ours.find(([, entry]) => pinnedTo(entry, projectPath))
		: ours.find(([name]) => name === DEFAULT_ENTRY_NAME) ?? ours[0];
	const defaultEntry = servers[DEFAULT_ENTRY_NAME];
	return {
		...base,
		exists: true,
		configured: serving !== undefined,
		...(serving && { entryName: serving[0] }),
		...(isRecord(defaultEntry) && !entryTargetsServerRoot(defaultEntry, serverRoot) && { foreignEntry: true as const }),
		...(serving && !entryUsesLauncher(serving[1]) && { outdatedEntry: true as const }),
		...(serving && entryTargetsOtherPluginVersion(serving[1], serverRoot) && !runsSupersededPluginCopy(serving[1], serverRoot) && { otherPluginVersion: true as const }),
	};
}

// ─── Claude Code plugins ──────────────────────────────────────

/**
 * user → project → local, lowest precedence first (docs.claude.com/en/docs/claude-code/settings).
 * The user layer is $CLAUDE_CONFIG_DIR/settings.json when that variable is set.
 */
export function readClaudeSettingsLayers(hostRoot: string, env: HostEnv): ClaudeSettingsLayer[] {
	const files = [
		path.join(claudeConfigDir(env), "settings.json"),
		path.join(hostRoot, ".claude", "settings.json"),
		path.join(hostRoot, ".claude", "settings.local.json"),
	];
	return files.map((file) => {
		try {
			return { path: file, settings: fs.existsSync(file) ? parseJsonc(fs.readFileSync(file, "utf8")).value : null };
		} catch {
			return { path: file, settings: null };
		}
	});
}

/** The id this server's Claude Code plugin is enabled under, or null when it is not enabled. */
export function enabledOwnClaudePluginId(hostRoot: string, env: HostEnv): string | null {
	const effective = effectiveEnabledPlugins(readClaudeSettingsLayers(hostRoot, env));
	return OWN_CLAUDE_PLUGIN_IDS.find((id) => effective.get(id)?.enabled === true) ?? null;
}

export function isOwnClaudePluginEnabled(hostRoot: string, env: HostEnv): boolean {
	return enabledOwnClaudePluginId(hostRoot, env) !== null;
}

// ─── Coexistence scan ─────────────────────────────────────────

export interface CoexistenceScanOptions {
	serverRoot: string;
	projectPath?: string;
	/** Entry name we own in the host's primary config (defaults to the chosen one). */
	ownName?: string;
}

/**
 * Every competing or duplicate Unity server this host would load: its own
 * config, the other files it merges (user/global layers), and — for Claude
 * Code — enabled plugins. Read-only.
 */
export function scanHostCoexistence(
	hostRoot: string,
	host: HostTarget,
	env: HostEnv,
	options: CoexistenceScanOptions,
): CoexistenceFinding[] {
	const findings: CoexistenceFinding[] = [];
	for (const location of hostConfigLocations(hostRoot, host, env)) {
		const read = readConfigLocation(location);
		if (!read.servers) continue;
		// A read-only scan must not invent the per-project entry an installer
		// WOULD add. A single existing unscoped bridge is not its own duplicate.
		const chosen = chooseServerEntryName(read.servers, location.scope, options.serverRoot, options.projectPath).name;
		const unscoped = Object.entries(read.servers).find(([, entry]) => entryTargetsServerRoot(entry, options.serverRoot)
			&& (!isRecord(entry) || !isRecord(entry.env) || !entry.env.UNITY_PROJECT_PATH))?.[0];
		const ownName = options.ownName ?? (chosen in read.servers ? chosen : unscoped ?? chosen);
		findings.push(...scanServersForCoexistence(read.servers, {
			host: host.id,
			configPath: location.path,
			serverRoot: options.serverRoot,
			ownName,
			projectPath: location.scope === "user" ? options.projectPath : undefined,
		}));
	}
	if (host.id === "claude") findings.push(...claudePluginFindings(readClaudeSettingsLayers(hostRoot, env)));

	const seen = new Set<string>();
	return findings.filter((f) => {
		const key = `${f.configPath.toLowerCase()}|${f.server}`;
		if (seen.has(key)) return false;
		seen.add(key);
		return true;
	});
}

// ─── Codex sandbox hint ───────────────────────────────────────

/**
 * Codex sandboxes the shell commands it runs, not MCP servers
 * (codex-rs/rmcp-client/src/stdio_server_launcher.rs spawns them unsandboxed),
 * so the server reaches the editor over loopback either way. Only the
 * out-of-band CLI, run from Codex's shell, needs
 * [sandbox_workspace_write] network_access = true. Reported, never changed:
 * it is a security setting.
 */
export function codexNetworkAccessEnabled(files: string[]): boolean | null {
	let result: boolean | null = null;
	for (const file of files) {
		if (!fs.existsSync(file)) continue;
		try {
			const value = readTomlKey(fs.readFileSync(file, "utf8"), ["sandbox_workspace_write"], "network_access");
			if (typeof value === "boolean") result = value; // later files (project) win
		} catch {
			// Unparseable file: say nothing rather than guess.
		}
	}
	return result;
}

// ─── Writing ──────────────────────────────────────────────────

export interface WriteEntryOptions {
	hostRoot: string;
	host: HostTarget;
	env: HostEnv;
	serverRoot: string;
	projectPath?: string;
	/** Replace a "unity-mcp" entry that points at a different install. */
	force: boolean;
	/** Compute and report, write nothing. */
	dryRun?: boolean;
	/** Write even when a plugin already provides this server (Claude Code). */
	allowDuplicate?: boolean;
}

export interface WriteEntryResult {
	host: HostId;
	label: string;
	scope: HostScope;
	path: string;
	entryName: string;
	entryNameReason?: EntryNameChoice["reason"];
	updated: boolean;
	/** False when the file already said exactly this — a genuine no-op. */
	changed: boolean;
	/** Why nothing was written, when it was skipped on purpose. */
	skipped?: string;
	warning?: string;
	backupPath?: string;
	/** dryRun: the entry that would be written. */
	preview?: unknown;
}

export function writeHostServerEntry(options: WriteEntryOptions): WriteEntryResult {
	const { host, env, serverRoot, projectPath, force } = options;
	const configPath = hostConfigPath(options.hostRoot, host, env);
	const base = { host: host.id, label: host.label, scope: host.scope, path: configPath };

	// Claude Code: our plugin already registers the server. A project
	// .mcp.json entry next to it starts a second bridge — the same check
	// Unity's `unity mcp configure claude-code` makes before writing.
	const ownClaudePluginId = host.id === "claude" && !options.allowDuplicate ? enabledOwnClaudePluginId(options.hostRoot, env) : null;
	if (ownClaudePluginId !== null) {
		return {
			...base,
			entryName: DEFAULT_ENTRY_NAME,
			updated: false,
			changed: false,
			skipped: `The unity-mcp Claude Code plugin (${ownClaudePluginId}) is enabled and already provides this server; left ${configPath} unchanged. Pass allowDuplicate:true to write it anyway.`,
		};
	}

	const originalText = fs.existsSync(configPath) ? fs.readFileSync(configPath, "utf8") : null;
	const serverConfig = buildUnityServerConfig(host, serverRoot, projectPath);

	let nextText: string;
	let entryName: string;
	let nameReason: EntryNameChoice["reason"];
	let preview: unknown;
	let hadComments = false;

	if (host.format === "toml") {
		let servers: Record<string, TomlTable> = {};
		if (originalText !== null) {
			try {
				servers = readTomlMcpServers(originalText).servers;
			} catch (error) {
				return { ...base, entryName: DEFAULT_ENTRY_NAME, updated: false, changed: false, warning: `Skipped ${configPath}: it could not be parsed safely (${errorMessage(error)}). Fix it, or add the server by hand.` };
			}
		}
		({ name: entryName, reason: nameReason } = chooseServerEntryName(servers as JsonObject, host.scope, serverRoot, projectPath, host.id === "claude-desktop"));
		const existing = servers[entryName];
		if (isRecord(existing) && !entryTargetsServerRoot(existing, serverRoot) && !force) {
			return foreignEntry(base, entryName, configPath);
		}
		if (isRecord(existing) && runsSupersededPluginCopy(existing, serverRoot)) return supersededPluginCopy(base, entryName, configPath);
		const env = isRecord(serverConfig.env) ? serverConfig.env as Record<string, string> : undefined;
		const removeKeys = isRecord(existing) && staleCwd(existing, serverRoot) ? ["cwd"] : [];
		const spec = { command: String(serverConfig.command), args: serverConfig.args as string[], ...(env && { env }), ...(removeKeys.length > 0 && { removeKeys }) };
		const upsert = upsertTomlMcpServer(originalText ?? "", entryName, spec);
		if (!upsert.ok) {
			return { ...base, entryName, updated: false, changed: false, warning: `Left ${configPath} unchanged: ${upsert.reason}` };
		}
		nextText = upsert.text;
		preview = spec;
	} else {
		let config: JsonObject = {};
		if (originalText !== null) {
			try {
				const parsed = parseJsonc(originalText);
				config = parsed.value;
				hadComments = parsed.hadComments;
			} catch (error) {
				return { ...base, entryName: DEFAULT_ENTRY_NAME, updated: false, changed: false, warning: `Skipped ${configPath}: existing file is not valid JSON or JSONC (${errorMessage(error)})` };
			}
		}
		const servers = isRecord(config[host.serversKey]) ? { ...config[host.serversKey] as JsonObject } : {};
		({ name: entryName, reason: nameReason } = chooseServerEntryName(servers, host.scope, serverRoot, projectPath, host.id === "claude-desktop"));
		const existing = servers[entryName];
		// A "unity-mcp" entry pointing at a different install is somebody's
		// working setup. Overwriting it silently is how you break a machine you
		// cannot see.
		if (isRecord(existing) && !entryTargetsServerRoot(existing, serverRoot) && !force) {
			return foreignEntry(base, entryName, configPath);
		}
		if (isRecord(existing) && runsSupersededPluginCopy(existing, serverRoot)) return supersededPluginCopy(base, entryName, configPath);
		// The args written are absolute: a working folder in a replaced plugin version would outlive it.
		let kept: unknown = existing;
		if (isRecord(existing) && staleCwd(existing, serverRoot)) {
			const { cwd: _stale, ...rest } = existing;
			kept = rest;
		}
		servers[entryName] = mergeServerEntry(kept, serverConfig, host.entryDefaults);
		config[host.serversKey] = servers;
		nextText = `${JSON.stringify(config, null, 2)}\n`;
		preview = servers[entryName];
	}

	const result: WriteEntryResult = { ...base, entryName, entryNameReason: nameReason, updated: true, changed: false };
	if (originalText !== null && originalText === nextText) return result;
	result.changed = true;

	if (options.dryRun) {
		return { ...result, updated: false, preview };
	}

	if (originalText !== null) {
		if (host.scope === "user") {
			const backup = backupOnce(configPath);
			if (backup) result.backupPath = backup;
		}
		// JSON is re-serialized, so comments cannot survive. Say so out loud
		// and keep the original rather than quietly discarding annotations.
		if (hadComments) {
			// Our own suffix, never a bare .bak the user may already keep.
			// backupOnce above may have just written this same content; an
			// older backup holding something else is kept and a stamped name
			// used instead.
			let commentBackup = `${configPath}${BACKUP_SUFFIX}`;
			if (fs.existsSync(commentBackup) && fs.readFileSync(commentBackup, "utf8") !== originalText) {
				commentBackup = `${configPath}.unity-mcp.${new Date().toISOString().replace(/[:.]/g, "-")}.bak`;
			}
			fs.writeFileSync(commentBackup, originalText);
			result.backupPath ??= commentBackup;
			result.warning = `Rewrote ${configPath} as plain JSON — // comments were dropped; original saved to ${commentBackup}`;
		}
	}

	writeFileAtomic(configPath, nextText);
	return result;
}

function foreignEntry(
	base: { host: HostId; label: string; scope: HostScope; path: string },
	entryName: string,
	configPath: string,
): WriteEntryResult {
	return {
		...base,
		entryName,
		updated: false,
		changed: false,
		warning: `Left ${configPath} alone: it already has a "${entryName}" entry pointing at a different install. Pass force=true to replace it.`,
	};
}

/** This session runs a copy of the Claude Code plugin that an update replaced; the entry already starts the current one. */
function supersededPluginCopy(
	base: { host: HostId; label: string; scope: HostScope; path: string },
	entryName: string,
	configPath: string,
): WriteEntryResult {
	return {
		...base,
		entryName,
		updated: false,
		changed: false,
		skipped: `Left ${configPath} unchanged: its "${entryName}" entry starts the current version of the unity-mcp Claude Code plugin, and this session still runs the version an update replaced. Restart Claude Code to run the current version.`,
	};
}

/** A working folder (cwd) in another version folder of the Claude Code plugin serverRoot runs from. */
function staleCwd(entry: Record<string, unknown>, serverRoot: string): boolean {
	return typeof entry.cwd === "string" && isOtherPluginVersionRoot(entry.cwd, serverRoot);
}
