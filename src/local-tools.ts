import * as child_process from "node:child_process";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import type { UnityBridge } from "./unity-bridge.js";
import { EDITOR_LAUNCH_ID_ENV, newEditorLaunchId, observeEditorChild, observeEditorLaunch } from "./editor-exit.js";
import { BridgeDisconnectedError, describeScopeSource, portFilePath, readProjectPortFile, sameProjectFolder, scanPortFiles, scanPortFilesDetailed, withRoutedTo, type BridgeOutage, type LivePortFile, type PortFileInfo, type PortFileScan, type ProjectScope, type ProjectScopeSource, type RefusedEditor } from "./unity-bridge.js";
import { annotateJobNotFound, isJobNotFound, jobCancelFallback, jobListFallback, jobProjectMismatchError, jobStatusFallback, locateJobProject } from "./job-fallback.js";
import { jobWaitTimeoutMs, waitForJob, type JobWaitProgress } from "./job-wait.js";
import { JOB_STATE_SUMMARY, withJobContract, withJobListContract, withResultReport } from "./job-state.js";
import { probeUnityPresence, type UnityPresence } from "./editor-presence.js";
import { fetchUnityDocs, resolveDocsVersion } from "./unity-docs.js";
import { findUnityCli, listEditorsViaCli, listPipelineInstancesViaCli, runUnityCli } from "./unity-cli.js";
import { listPlayers, runPlayerCommand } from "./player-bridge.js";
import { PROFILE_PLAYER_TOOL, profilePlayer } from "./player-profiler.js";
import { PLAYER_JOURNEY_TOOL, runPlayerJourney } from "./player-journey.js";
import { GAMEPLAY_TOOL, MULTIPLAYER_TOOL, runScenario } from "./player-scenario.js";
import { EXPLORE_TOOL, runExplore } from "./player-explore.js";
import { GAME_EXPLORER_TOOL, runGameExplorer } from "./game-explorer.js";
import { PROJECT_CONTEXT_TOOL, runProjectContext } from "./project-context.js";
import { BLENDER_TOOL, runBlender } from "./blender.js";
import { EDITOR_PEERS_TOOL, runEditorPeers } from "./editor-peers.js";
import { ACTIVITY_HISTORY_TOOL, runActivityHistory } from "./activity-history.js";
import { ASSET_PROVIDER_TOOL, runAssetProvider } from "./asset-provider.js";
import { BALANCE_TOOL, runBalance } from "./balance.js";
import { PLAY_AGENT_TOOL, runPlayAgent } from "./play-agent.js";
import { REPLAY_TOOL, runReplay } from "./replay.js";
import { WORKFLOW_TOOL, runWorkflow } from "./workflow-session.js";
import { sameEditor } from "./workflow-recovery.js";
import { CHANGE_REVIEW_TOOL, runChangeReview } from "./change-review.js";
import { RECOMMEND_TOOL, recommend } from "./agent-discovery.js";
import { SOAK_TOOL, runSoak } from "./soak.js";
import { BUILD_MATRIX_TOOL, runBuildMatrix } from "./build-matrix.js";
import { structuredToolCall } from "./checked-tool-call.js";
import { QUEST_TOOL, SAVE_TOOL, ECONOMY_TOOL, runSystems } from "./game-systems.js";
import { isUtf8 } from "node:buffer";
import { ANDROID_DEVICE_TOOL, runAndroidDevice } from "./android-device.js";
import { NETWORK_TOOL, simulateNetwork } from "./network-simulation.js";
import { PLAYTEST_LAB_TOOL, runPlaytestLab } from "./playtest-lab.js";
import { BISECT_TOOL, runBisect } from "./bisect.js";
import { INSPECT_TOOL, inspectRuntime } from "./runtime-inspect.js";
import { INVESTIGATE_TOOL, investigate } from "./investigate.js";
import { FLIGHT_TOOL, runFlight } from "./flight-recorder.js";
import { SEMANTIC_MERGE_TOOL, runSemanticMerge } from "./semantic-merge.js";
import { REGRESSION_TEST_TOOL, runRegressionTest } from "./regression-test.js";
import { UPGRADE_REHEARSAL_TOOL, runUpgradeRehearsal } from "./upgrade-rehearsal.js";
import { PERFORMANCE_TOOL, performanceRegression } from "./performance-regression.js";
import { PIXEL_TOOL, pixelHistory } from "./pixel-history.js";
import { QUALITY_TOOL, qualityAudit } from "./quality-audit.js";
import { SEMANTIC_DIFF_TOOL, runSemanticDiff } from "./semantic-diff.js";
import { PROJECT_MEMORY_TOOL, runProjectMemory } from "./project-memory.js";
import { DEMONSTRATION_TOOL, runDemonstration } from "./demonstration.js";
import { DESIGN_IMPORT_TOOL, runDesignImport } from "./design-import.js";
import { DEBUG_SESSION_TOOL, runDebugSession } from "./debug-session.js";
import { createPlayerFirewall, PLAYER_FIREWALL_TOOL } from "./player-firewall.js";
import { isUnityToolDisabled, parseDisabledUnityTools } from "./disabled-tools.js";
import { focusEditorWindows, runEditorWindowOp, wakeEditorProcess } from "./unity-window.js";
import { errorEnvelope, LocalToolError } from "./error-envelope.js";
import { DEFAULT_RECOVERY_WAIT_MS, ownLaunchFor, readLaunchLedger, recordLaunch, recoverFromSafeMode, type LaunchOptions, type LaunchRecord, type RecoveryDeps, type RecoveryMode } from "./editor-recovery.js";
import { createPipelineToolDefinition, pipelineDoctorCheck, type PipelineToolDeps } from "./pipeline-tool.js";
import { type BusyWith, EDITOR_STATES, type PlayFrozen } from "./unity-bridge.js";
import {
	claudePluginCacheFolder,
	claudePluginCacheVersionFolder,
	CLAUDE_PLUGIN_ORPHANED_MARKER,
	codexHomeDir,
	defaultHostEnv,
	detectHosts,
	getHostTarget,
	hostAgentPath,
	hostConfigPath,
	hostSkillPath,
	hostSkillReferencesPath,
	HOST_IDS,
	HOST_TARGETS,
	parseHostSelection,
	renderHostSkillFile,
	resolveHostRoot,
	type HostDetection,
	type HostEnv,
	type HostId,
	type HostTarget,
	type PathApi,
} from "./hosts.js";
import {
	codexNetworkAccessEnabled,
	enabledOwnClaudePluginId,
	readHostStatus,
	scanHostCoexistence,
	writeHostServerEntry,
	type HostConfigStatus,
	type WriteEntryResult,
} from "./host-config.js";
import { type CoexistenceFinding, type CoexistenceKind } from "./host-coexistence.js";
import { isUnityPackageGitUrl, parseUnityPackageGitUrl, releaseTag, UNITY_PACKAGE_GIT_URL, unityPackageGitUrlForVersion, type UnityPackageGitReference } from "./repo-identity.js";
import { chooseEditorLog, defaultEditorLogPath, EDITOR_LOG_DETAILS, EDITOR_LOG_TOOL, invalidateProcessCache, listUnityProcesses, listUnityProcessesCached, parseEditorProcess, probeLogFile, runEditorLogTool, stripExtendedLogPrefix, type EditorLogScope } from "./editor-log.js";
export { stripExtendedLogPrefix } from "./editor-log.js";
import { BUG_REPORTER_ADVICE, bugReporterProcessIds, diagnoseEditorOutage, findRecentCrash, matchedExitCrash, RECENT_CRASH_MS, type CrashContext } from "./crash-context.js";
import { MANAGE_TOOLS_TOOL, staticToolSurfaceManage } from "./tool-surface.js";
import { advertisedDescription } from "./tool-catalog.js";
import { PREVIEW_ASSET_TOOL, createAssetPreview } from "./asset-preview.js";
import { ASSET_TRANSACTION_TOOL, createAssetTransaction } from "./asset-transaction.js";
import { createWorkflowContext } from "./workflow-context.js";
import { STARTUP_DIALOG_TOOL, createStartupDialogTool, executeStartupDialog, scanHostState } from "./startup-dialogs.js";
import {editorLaunchArgs,findOpenedMacEditor,isUnityHubRunning,macAppBundle,macOpenArgs,projectProcess,unityLaunchEnvironment} from "./unity-launch.js";
import { applySourceFreshness, READY_STATUS, SOURCE_FRESHNESS_CAPABILITY } from "./source-freshness.js";
import { describeServerProcess, recordedRunningBuild, type RunningBuild, type ServerProcessReport } from "./server-build.js";
import { inspectReleasePlayer, releaseActions, releaseEditorEvidence } from "./release-chain.js";

type JsonObject = Record<string, unknown>;

interface ProjectContext {
	projectPath: string;
	manifestPath: string;
	packagesDir: string;
	legacyPluginDir: string;
	legacyPluginMetaPath: string;
	/**
	 * Where editor config belongs — the repo root when the Unity project is
	 * nested inside one, since that is the folder the editor actually opens.
	 */
	hostRoot: string;
	hostRootIsRepoRoot: boolean;
	/** Legacy alias: the VS Code config path, kept for the flat result fields. */
	vscodeMcpPath: string;
}

interface PackageInfo {
	name: string;
	version: string | null;
	packageDir: string;
	manifestPath: string;
}

export type WorkspaceMcpStatus = HostConfigStatus;

/** What an MCP request hands a local tool (absent in the CLI): the client's cancellation and a progress channel. */
export interface LocalToolContext {
	/** Aborted when the client cancels the request (notifications/cancelled) or its session closes. */
	signal?: AbortSignal;
	/** Sends an MCP progress notification; only set when the client passed a progressToken. */
	onProgress?: (progress: JobWaitProgress) => void;
}

interface LocalToolDefinition {
	/** As unity_list_tools lists it: description is the short form, without the details pointer. */
	tool: Tool;
	/** Reference text kept out of tools/list (see advertisedDescription); full descriptions append it. */
	details?: string;
	handler: (args: JsonObject, context?: LocalToolContext) => Promise<unknown>;
}

/** A local tool for the catalog: the tool with its short description, and its details. */
export interface LocalToolEntry {
	tool: Tool;
	details?: string;
}

const moduleDir = path.dirname(fileURLToPath(import.meta.url));
const serverRoot = path.resolve(moduleDir, "..");
const unityPluginDir = path.join(serverRoot, "unity-plugin");
const unityPluginManifestPath = path.join(unityPluginDir, "package.json");
const skillSourceDir = path.join(serverRoot, "skills", "unity-mcp");
// Not agents/: Claude Code loads every file in a plugin's agents/ folder as a subagent.
const workerAgentSourceDir = path.join(serverRoot, "host-assets", "copilot");

function isRecord(value: unknown): value is JsonObject {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function readJsonFile(filePath: string): JsonObject {
	return JSON.parse(fs.readFileSync(filePath, "utf8")) as JsonObject;
}

function writeJsonFile(filePath: string, value: JsonObject): void {
	fs.writeFileSync(filePath, `${JSON.stringify(value, null, 2)}\n`);
}

function normalizeForConfig(filePath: string): string {
	return filePath.split(path.sep).join("/");
}

function getBooleanArg(args: JsonObject, key: string, defaultValue: boolean): boolean {
	const value = args[key];
	if (typeof value === "boolean") return value;
	if (typeof value === "string") {
		if (value.toLowerCase() === "true") return true;
		if (value.toLowerCase() === "false") return false;
	}
	return defaultValue;
}

function getRequiredStringArg(args: JsonObject, key: string): string {
	const value = args[key];
	if (typeof value !== "string" || value.trim().length === 0) {
		throw new Error(`${key} is required`);
	}
	return value.trim();
}

function getOptionalStringArg(args: JsonObject, key: string): string | undefined {
	const value = args[key];
	if (typeof value !== "string") return undefined;
	const trimmed = value.trim();
	return trimmed.length > 0 ? trimmed : undefined;
}

function getOptionalPositiveIntegerArg(args: JsonObject, key: string): number | undefined {
	const value = args[key];
	if (value === undefined || value === null || value === "") return undefined;

	const numberValue = typeof value === "number"
		? value
		: typeof value === "string"
			? Number(value)
			: Number.NaN;

	if (!Number.isInteger(numberValue) || numberValue <= 0) {
		throw new Error(`${key} must be a positive integer`);
	}

	return numberValue;
}

function getProcessErrorMessage(error: unknown): string {
	const execError = error as { message?: unknown; stderr?: unknown };
	const message = typeof execError.message === "string" ? execError.message : String(error);
	const stderrValue = execError.stderr;
	const stderr = typeof stderrValue === "string"
		? stderrValue.trim()
		: stderrValue && typeof stderrValue === "object"
			? String(stderrValue).trim()
			: "";
	return stderr.length > 0 ? `${message}: ${stderr}` : message;
}

function parseJsonObjectOutput(output: string, commandName: string): JsonObject {
	const trimmed = output.trim();
	if (trimmed.length === 0) {
		throw new Error(`${commandName} returned no output`);
	}

	const parsed = JSON.parse(trimmed) as unknown;
	if (!isRecord(parsed)) {
		throw new Error(`${commandName} returned non-object JSON`);
	}

	return parsed;
}

function loadPackageInfo(): PackageInfo {
	if (!fs.existsSync(unityPluginManifestPath)) {
		throw new Error(`Unity package manifest not found at ${unityPluginManifestPath}`);
	}

	const manifest = readJsonFile(unityPluginManifestPath);
	const name = manifest.name;
	if (typeof name !== "string" || name.length === 0) {
		throw new Error(`Unity package name missing in ${unityPluginManifestPath}`);
	}

	return {
		name,
		version: typeof manifest.version === "string" ? manifest.version : null,
		packageDir: unityPluginDir,
		manifestPath: unityPluginManifestPath,
	};
}

export function resolveProjectContext(projectPathInput: string, hostRootOverride?: string): ProjectContext {
	const projectPath = path.resolve(projectPathInput);
	if (!fs.existsSync(projectPath) || !fs.statSync(projectPath).isDirectory()) {
		throw new Error(`Unity project directory not found: ${projectPath}`);
	}

	const assetsDir = path.join(projectPath, "Assets");
	const projectSettingsDir = path.join(projectPath, "ProjectSettings");
	const packagesDir = path.join(projectPath, "Packages");
	const manifestPath = path.join(packagesDir, "manifest.json");

	if (!fs.existsSync(assetsDir)) {
		throw new Error(`Not a Unity project: missing ${assetsDir}`);
	}
	if (!fs.existsSync(projectSettingsDir)) {
		throw new Error(`Not a Unity project: missing ${projectSettingsDir}`);
	}
	if (!fs.existsSync(manifestPath)) {
		throw new Error(`Unity package manifest not found: ${manifestPath}`);
	}

	const { hostRoot, isRepoRoot } = resolveHostRoot(projectPath, hostRootOverride);

	return {
		projectPath,
		manifestPath,
		packagesDir,
		legacyPluginDir: path.join(projectPath, "Assets", "Plugins", "UnityMCP"),
		legacyPluginMetaPath: path.join(projectPath, "Assets", "Plugins", "UnityMCP.meta"),
		hostRoot,
		hostRootIsRepoRoot: isRepoRoot,
		vscodeMcpPath: hostConfigPath(hostRoot, getHostTarget("vscode")),
	};
}

/**
 * The file: reference from a project's Packages folder to the package folder:
 * relative, with forward slashes. When no relative path exists (Windows, the
 * two on different drives or shares), the absolute path with forward slashes,
 * which Unity accepts but which only works on this machine.
 */
export function computePackageReference(packagesDir: string, packageDir: string, pathApi: PathApi = path): string {
	const from = pathApi.resolve(packagesDir);
	const to = pathApi.resolve(packageDir);
	const relative = pathApi.relative(from, to);
	if (pathApi.isAbsolute(relative) || pathApi.parse(from).root.toLowerCase() !== pathApi.parse(to).root.toLowerCase()) {
		return `file:${to.split(pathApi.sep).join("/")}`;
	}
	let relativePath = relative.split(pathApi.sep).join("/");
	if (!relativePath.startsWith(".")) {
		relativePath = `./${relativePath}`;
	}
	return `file:${relativePath}`;
}

/** A file: reference that names an absolute path (file:D:/…, file:/…, file://server/…). */
export function isAbsoluteFileReference(reference: string): boolean {
	return /^file:(?:[A-Za-z]:[\\/]|[\\/])/i.test(reference.trim());
}

/**
 * The install warning for a source:"local" reference that computePackageReference
 * had to make absolute (the project and the server on different drives), else null.
 */
export function crossDriveReferenceWarning(localReference: string): string | null {
	if (!isAbsoluteFileReference(localReference)) return null;
	return `The project and this server are on different drives, so ${localReference} is an absolute path that works only on this machine. Use source:"github" for a reference that works in every checkout.`;
}

/**
 * For a file: reference, the file Unity needs to load it (resolved against the
 * project's Packages folder): <folder>/package.json, or the tarball itself.
 * Null when the reference is not a file: path.
 */
export function fileReferenceRequiredFile(packagesDir: string, reference: string): string | null {
	const match = /^file:(.+)$/i.exec(reference.trim());
	if (!match) return null;
	const target = path.resolve(packagesDir, match[1]);
	return /\.(?:tgz|tar\.gz)$/i.test(target) ? target : path.join(target, "package.json");
}

/** What source:"github" writes: the git URL pinned to the bundled package's release tag (unpinned when the version is unknown). */
export function githubPackageReference(version: string | null): string {
	return version ? unityPackageGitUrlForVersion(version) : UNITY_PACKAGE_GIT_URL;
}

/** githubPackageReference for the bundled Unity package; the unpinned URL when its manifest cannot be read. */
function bundledGithubReference(): string {
	try {
		return githubPackageReference(loadPackageInfo().version);
	} catch {
		return UNITY_PACKAGE_GIT_URL;
	}
}

/**
 * A note for a git URL install that is not on this server's release, or null
 * when it is: names what it points at and how source:"github" moves it.
 */
export function gitPinNote(git: UnityPackageGitReference | null, bundledVersion: string | null): string | null {
	if (!git || !bundledVersion) return null;
	const pinned = unityPackageGitUrlForVersion(bundledVersion);
	const tag = releaseTag(bundledVersion);
	if (git.revision === null) return `It is not pinned to a release, so Unity keeps the commit it first resolved (Packages/packages-lock.json); source:"github" pins it to this server's release, ${pinned}.`;
	if (git.revision !== tag) return `It is pinned to #${git.revision}, not to this server's release ${tag}; source:"github" moves it to ${pinned}.`;
	return null;
}

export type PackageSource = "local" | "github" | "registry" | "embedded" | "other";

/**
 * Where the project gets the plugin from. An embedded copy (a folder, or a
 * junction, under Packages/) overrides any manifest entry, so it wins. A bare
 * version such as "0.10.1" resolves from a scoped registry the project set up;
 * that pin is the team's shared install and must not be rewritten to a file: path.
 */
export function classifyPackageSource(
	packagesDir: string,
	packageName: string,
	reference: string | null,
	localReference: string,
): PackageSource | null {
	if (fs.existsSync(path.join(packagesDir, packageName, "package.json"))) return "embedded";
	if (reference === null) return null;
	if (reference === localReference) return "local";
	if (isUnityPackageGitUrl(reference)) return "github";
	if (/^\d+\.\d+\.\d+([-+][0-9A-Za-z.+-]+)?$/.test(reference)) return "registry";
	return "other";
}

/** Numeric major.minor.patch comparison; prerelease/build suffixes are ignored. */
export function compareVersions(a: string, b: string): number {
	const parts = (v: string) => v.split(/[-+]/)[0].split(".").map((p) => Number.parseInt(p, 10) || 0);
	const [pa, pb] = [parts(a), parts(b)];
	for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
		const diff = (pa[i] ?? 0) - (pb[i] ?? 0);
		if (diff !== 0) return Math.sign(diff);
	}
	return 0;
}

export function readEmbeddedPackageVersion(packagesDir: string, packageName: string): string | null {
	try {
		const version = readJsonFile(path.join(packagesDir, packageName, "package.json")).version;
		return typeof version === "string" ? version : null;
	} catch {
		return null;
	}
}

export interface EmbeddedPackageUpdate {
	previousVersion: string | null;
	version: string | null;
	/** Whether a file was written, removed or renamed (false for a copy that already matched). */
	updated: boolean;
	backupDir?: string;
	/** Why a backup was (or was not) needed: the folder's git state. */
	gitState?: EmbeddedGitState;
	/** What the update wrote, removed and left alone (with dryRun: would); absent when it was refused before comparing. */
	files?: EmbeddedPackageFiles;
	warning?: string;
}

/** Counts of an embedded package update. Paths are relative to the package folder, with forward slashes. */
export interface EmbeddedPackageFiles {
	/** New and changed files: written anew, so they carry the time of the install. */
	written: number;
	/** Files whose bytes already matched: left untouched, with their file times. */
	unchanged: number;
	/** Files and folders the bundled version no longer ships. */
	removed: number;
	/** Folders spelled in another case, renamed to the shipped spelling; absent when none. */
	renamed?: number;
	/** The first 20 written paths; absent when none. */
	writtenPaths?: string[];
	/** Subset of writes with only LF/CRLF changes in UTF-8 text. */
	lineEndingOnly?: number;
	lineEndingOnlyPaths?: string[];
	/** The first 20 removed paths; absent when none. */
	removedPaths?: string[];
}

const EMBEDDED_PATHS_LISTED = 20;

function embeddedPackageFiles(report: FolderSyncReport): EmbeddedPackageFiles {
	return {
		written: report.written.length,
		...(report.lineEndingOnly.length > 0 && {
			lineEndingOnly: report.lineEndingOnly.length,
			lineEndingOnlyPaths: report.lineEndingOnly.slice(0, EMBEDDED_PATHS_LISTED),
		}),
		unchanged: report.unchanged,
		removed: report.removed.length,
		...(report.renamed.length > 0 && { renamed: report.renamed.length }),
		...(report.written.length > 0 && { writtenPaths: report.written.slice(0, EMBEDDED_PATHS_LISTED) }),
		...(report.removed.length > 0 && { removedPaths: report.removed.slice(0, EMBEDDED_PATHS_LISTED) }),
	};
}

/** "wrote 4 files, removed 0, left 593 unchanged" (with `would`: "write 4 files, remove 0, leave 593 unchanged"). */
function describeEmbeddedFiles(files: EmbeddedPackageFiles, would = false): string {
	const plural = (n: number, word: string) => `${n} ${word}${n === 1 ? "" : "s"}`;
	const renamed = files.renamed ? `, ${would ? "rename" : "renamed"} ${plural(files.renamed, "folder")} to the shipped spelling` : "";
	const endings = files.lineEndingOnly ? ` (${files.lineEndingOnly} with line-ending changes only)` : "";
	return `${would ? "write" : "wrote"} ${plural(files.written, "file")}${endings}, ${would ? "remove" : "removed"} ${files.removed}${renamed}, ${would ? "leave" : "left"} ${files.unchanged} unchanged`;
}

/**
 * "clean": every file is tracked and unmodified, so git history is the backup.
 * Anything else — modified, untracked or ignored files, not tracked at all, or
 * no usable git — gets a copy in .unity-mcp-backups before it is replaced.
 */
export type EmbeddedGitState = "clean" | "dirty" | "untracked" | "no-git";

export function embeddedPackageGitState(dir: string): EmbeddedGitState {
	const git = (args: string[]) => child_process.execFileSync("git", args, {
		cwd: dir,
		encoding: "utf8",
		stdio: ["ignore", "pipe", "ignore"],
		timeout: 15_000,
		windowsHide: true,
		maxBuffer: 16 * 1024 * 1024,
	});
	try {
		if (git(["ls-files", "--", "."]).trim().length === 0) return "untracked";
		// --ignored: an ignored local file would be deleted just the same.
		const status = git(["status", "--porcelain", "--ignored", "--untracked-files=all", "--", "."]);
		return status.trim().length === 0 ? "clean" : "dirty";
	} catch {
		// Not a repository, git not installed, or it failed: assume unprotected.
		return "no-git";
	}
}

/**
 * Brings an embedded copy under Packages/ in line with the bundled plugin
 * (syncFolder): new and changed files are written and carry the time of the
 * install, files the new version dropped are deleted, and files whose bytes
 * already match are left untouched with their file times, so the editor
 * recompiles only the assemblies whose files changed (and those that depend
 * on them). A link inside the copy is left as it is and reported. A
 * junction/symlink at the top is refused: it points at someone's checkout,
 * and writing through it would rewrite that checkout instead. A newer
 * embedded copy is never downgraded unless forced. A copy that already
 * matches is left alone without a backup; otherwise a copy git cannot restore
 * exactly (untracked, modified, or no repository) is backed up first.
 * `dryRun` only compares and reports what would change.
 */
export function updateEmbeddedPackage(
	project: ProjectContext,
	packageInfo: PackageInfo,
	options: { force?: boolean; dryRun?: boolean } = {},
): EmbeddedPackageUpdate {
	const embeddedDir = path.join(project.packagesDir, packageInfo.name);
	const previousVersion = readEmbeddedPackageVersion(project.packagesDir, packageInfo.name);
	const result: EmbeddedPackageUpdate = { previousVersion, version: previousVersion, updated: false };

	if (fs.lstatSync(embeddedDir).isSymbolicLink()) {
		result.warning = `Packages/${packageInfo.name} is a link to ${fs.realpathSync(embeddedDir)}; update that checkout instead.`;
		return result;
	}

	if (!options.force && previousVersion !== null && packageInfo.version !== null
		&& compareVersions(previousVersion, packageInfo.version) > 0) {
		result.warning = `Left the embedded package alone: it is ${previousVersion}, newer than the bundled ${packageInfo.version}. Pass force:true to downgrade it.`;
		return result;
	}

	// Compared first, read-only: a copy that already matches gets no backup and no write.
	const plan = syncFolder(packageInfo.packageDir, embeddedDir, { keepTopExtras: false, apply: false });
	if (options.dryRun || !folderSyncChanged(plan)) {
		result.files = embeddedPackageFiles(plan);
		const left = syncReportNote(plan, embeddedDir, "the package");
		if (left) result.warning = left;
		return result;
	}

	result.gitState = embeddedPackageGitState(embeddedDir);
	if (result.gitState !== "clean") {
		const backupRoot = path.join(project.projectPath, ".unity-mcp-backups");
		fs.mkdirSync(backupRoot, { recursive: true });
		const baseDir = path.join(backupRoot, `${packageInfo.name}-${previousVersion ?? "unknown"}-${createTimestamp()}`);
		let backupDir = baseDir;
		for (let suffix = 1; fs.existsSync(backupDir); suffix++) backupDir = `${baseDir}-${suffix}`;
		// Links are left out: the sync leaves them as they are, and copying one needs
		// the right to create symlinks on Windows.
		fs.cpSync(embeddedDir, backupDir, { recursive: true, filter: (from) => !fs.lstatSync(from).isSymbolicLink() });
		result.backupDir = backupDir;
	}

	// Synced in place rather than swapped: a staging folder under Packages/
	// would be picked up by Unity as a second embedded package.
	const sync = syncFolder(packageInfo.packageDir, embeddedDir, { keepTopExtras: false });
	result.files = embeddedPackageFiles(sync);
	const left = syncReportNote(sync, embeddedDir, "the package");
	if (left) result.warning = left;
	result.version = readEmbeddedPackageVersion(project.packagesDir, packageInfo.name);
	result.updated = folderSyncChanged(sync);
	return result;
}

function createTimestamp(): string {
	const now = new Date();
	const pad = (value: number) => value.toString().padStart(2, "0");
	return [
		now.getFullYear(),
		pad(now.getMonth() + 1),
		pad(now.getDate()),
	].join("") + `-${pad(now.getHours())}${pad(now.getMinutes())}${pad(now.getSeconds())}`;
}

/**
 * Is the host wired to this server? Host config files are read tolerantly
 * (JSONC, Codex TOML) by host-config.ts. For a user-level host with a project
 * given, only an entry pinned to that project counts.
 */
export function getHostMcpStatus(
	hostRoot: string,
	host: HostTarget,
	env: HostEnv = defaultHostEnv(),
	projectPath?: string,
): WorkspaceMcpStatus {
	return readHostStatus(hostRoot, host, env, serverRoot, projectPath);
}

export interface HostConfigWriteOptions {
	env?: HostEnv;
	dryRun?: boolean;
	allowDuplicate?: boolean;
}

/**
 * Merges our server entry into one host's MCP config. Thin wrapper over
 * writeHostServerEntry that supplies this install's server root.
 */
export function updateHostMcpConfig(
	hostRoot: string,
	host: HostTarget,
	projectPath: string | undefined,
	force: boolean,
	options: HostConfigWriteOptions = {},
): WriteEntryResult {
	return writeHostServerEntry({
		hostRoot,
		host,
		env: options.env ?? defaultHostEnv(),
		serverRoot,
		projectPath,
		force,
		dryRun: options.dryRun,
		allowDuplicate: options.allowDuplicate,
	});
}

/** Coexistence findings for one host, scoped to this install. */
export function scanHostForOtherUnityServers(
	hostRoot: string,
	host: HostTarget,
	env: HostEnv,
	projectPath?: string,
	ownName?: string,
): CoexistenceFinding[] {
	return scanHostCoexistence(hostRoot, host, env, { serverRoot, projectPath, ownName });
}

/**
 * Names the config file to point a user at, based on what is actually on disk
 * rather than assuming VS Code.
 */
function describeConfiguredHostConfigs(projectPath: string): string {
	try {
		const { hostRoot } = resolveHostRoot(projectPath);
		const env = defaultHostEnv();
		const configured = HOST_TARGETS
			.map((host) => getHostMcpStatus(hostRoot, host, env, projectPath))
			.filter((status) => status.configured);
		if (configured.length === 1) return configured[0].path;
	} catch {
		// Fall through to the generic phrasing.
	}
	return "your editor's MCP config (.vscode/mcp.json, .cursor/mcp.json, .mcp.json, .codex/config.toml, … — unity_doctor lists them)";
}

function backupLegacyPlugin(project: ProjectContext): string | null {
	if (!fs.existsSync(project.legacyPluginDir)) {
		return null;
	}

	const backupRoot = path.join(project.projectPath, ".unity-mcp-backups");
	fs.mkdirSync(backupRoot, { recursive: true });

	let backupDir = path.join(backupRoot, `UnityMCP-${createTimestamp()}`);
	let suffix = 1;
	while (fs.existsSync(backupDir)) {
		backupDir = `${backupDir}-${suffix}`;
		suffix += 1;
	}

	fs.renameSync(project.legacyPluginDir, backupDir);
	if (fs.existsSync(project.legacyPluginMetaPath)) {
		fs.renameSync(project.legacyPluginMetaPath, `${backupDir}.meta`);
	}

	return backupDir;
}

const capacityFix = "Reuse a connected client for this project or close an unused client and retry. For read-only CLI verification, an opted-in matching client can serve the request. If more simultaneous clients are required, review maxClients in ProjectSettings/UnityMCP.json and any environment or launch override; the Editor reads the limit at startup or domain reload.";

function clientAdmission(bridge: UnityBridge, files: readonly LivePortFile[], running: boolean) {
	const connected = bridge.isConnected;
	const outage = connected ? undefined : bridge.outage;
	const failure = outage?.lastFailure?.kind === "capacity" ? outage.lastFailure : undefined;
	const socket = outage?.lastSocketFailure;
	const refusal = failure && socket?.kind === "capacity" && socket.at === failure.at ? socket : undefined;
	const target = bridge.scopeProject ?? refusal?.project;
	const record = target && refusal?.kind === "capacity" ? files.find(f => f.port === refusal.port && f.pid === refusal.pid &&
		f.project && sameProjectFolder(f.project, target) && (!refusal.project || sameProjectFolder(refusal.project, f.project))) : undefined;
	const refused = !!failure;
	const reserved = refusal?.reservedSlot === true;
	const capacity = refused ? refusal?.clientCapacity ?? record?.clientCapacity : connected || running ? bridge.clientCapacity : undefined;
	const slots = capacity ? capacity.occupied === undefined ? ` Slot limit: ${capacity.limit} (${capacity.source}).`
		: ` Sampled slots: ${capacity.occupied}/${capacity.limit} occupied (${capacity.source}).` : "";
	const sampledFull = !connected && !refused && capacity?.occupied !== undefined && capacity.occupied >= capacity.limit;
	const full = refused || sampledFull;
	const detail = (connected ? "This client's Editor handshake succeeded."
		: failure ? `This client's Editor handshake was refused: ${failure.message}${reserved ? " The Editor reserved a slot for a reconnecting client." : ""}`
		: sampledFull ? "This client has no Editor connection. The selected Editor's last sample showed all slots occupied; no capacity refusal was observed."
		: "This client has no active Editor handshake.") + slots;
	return { record, full, admission: { state: connected ? "admitted" : refused ? "refused" : "not_connected", detail,
		...(refused && { cause: "capacity", code: "EDITOR_CLIENT_LIMIT", ...(reserved && { reservedSlot: true }) }), ...(sampledFull && { cause: "sampled_full" }),
		...(capacity && { capacity }), ...(full && { fix: capacityFix }) } };
}

/** The live port file that belongs to the project this bridge is scoped to (or any, when unscoped). */
export function findScopedPortFile<T extends PortFileInfo>(portFiles: readonly T[], configuredProject: string | undefined): T | undefined {
	// The same folder through a junction, subst drive or 8.3 name counts, as for routing.
	const matches = (f: T) => !configuredProject || !f.project || sameProjectFolder(f.project, configuredProject);
	return portFiles.find(matches);
}

/**
 * unity_doctor's Safe Mode check runs while no fresh port file serves the
 * bound project, scoped like unity_get_status: another project's editor (the
 * user's own) having one says nothing about whether ours loaded its packages.
 */
export function safeModeCheckApplies(portFiles: PortFileInfo[], boundProject: string | undefined): boolean {
	return findScopedPortFile(portFiles, boundProject) === undefined;
}

/**
 * The live port files minus those of editors the bridge refused at their welcome
 * (they answered as another project than their file or the scope) and, while
 * unbound, those whose project is no Unity project folder on this machine: such
 * a file's state, dialog or project is never this server's editor's. None at
 * all while a hold stands (PROJECT_SCOPE_RELEASED): no editor is this server's then.
 */
function usablePortFiles<T extends LivePortFile>(portFiles: readonly T[], bridge: UnityBridge): T[] {
	if (bridge.scopeReleasedHold) return [];
	return portFiles.filter((f) => !bridge.isUnusablePortFile(f));
}

/** unity_get_status' status line while a hold stands: nothing connects, whichever editors are live. */
function heldStatusLine(hold: { project: string; detail: string }, liveEditors: number): string {
	return `Held: this server's project binding was dropped (${hold.detail}) and nothing replaced it, so it uses NO editor: Unity calls fail unsent with PROJECT_SCOPE_RELEASED and nothing connects ` +
		`until a cwd or workspace root names a Unity project, or the server is restarted with UNITY_PROJECT_PATH set to the project you work on.` +
		(liveEditors > 0 ? ` The ${liveEditors} live editor(s) in livePortFiles are not this server's; their state is not reported here.` : "");
}

function scopedPortFileState(bridge: UnityBridge): string | null {
	try {
		return findScopedPortFile(usablePortFiles(scanPortFiles(), bridge), bridge.scopeProject)?.state ?? null;
	} catch {
		return null;
	}
}

/** The port file's facts about a blocking dialog (absent on older plugins). */
export type BlockedDialogFacts = Pick<PortFileInfo, "blockedAnswerable" | "securityPrompt" | "blockedCategoryBasis">;

/**
 * What to do about a blocking dialog. "Answer it" only for a dialog the
 * plugin can answer; a security prompt (package signature) is the user's
 * decision and is never answered.
 */
export function blockedDialogAdvice(info: BlockedDialogFacts): string {
	if (info.securityPrompt === true)
		return info.blockedCategoryBasis === "import_in_flight"
			? "It is probably a security prompt (package signature; inferred from the package import that is running): the decision belongs to the user — tell them, never answer it. If it is only the import's progress window, it closes by itself. Queued tool calls resume once it closes."
			: "It is a security prompt (package signature): the decision belongs to the user — tell them, never answer it. Queued tool calls resume once they close it.";
	if (info.blockedAnswerable === false)
		return 'User action required in the Unity Editor: unity_manage_dialog cannot answer this dialog — tell the user what it says (unity_manage_dialog {action:"get"}) and which button to press. Queued tool calls resume once it closes.';
	if (info.blockedAnswerable === true)
		return 'Inspect it with unity_manage_dialog {action:"get"} and answer with {action:"answer", buttonIndex:N} — that tool bypasses the blocked main thread. If you cannot decide, ask the user.';
	return 'Inspect it with unity_manage_dialog {action:"get"}; answer with {action:"answer", buttonIndex:N} only when it reports answerable:true — otherwise user action is required in the Unity Editor (never answer a security prompt).';
}

/** Status line for a blocked editor whose port file carries no state (pre-0.8 plugins). */
export function blockedStatusLine(info: { blocked?: string } & BlockedDialogFacts): string {
	return `Unity editor main thread is BLOCKED: ${info.blocked ?? ""} Queued tool calls will not execute until it is unblocked. ${blockedDialogAdvice(info)}`;
}

/**
 * Human status line for an editor state (plugin 0.8+ port files). Returns
 * null for states that need the legacy compile-error/bridge reasoning.
 */
export function describeEditorState(
	state: string | undefined,
	info: { blocked?: string; compilationFailed?: boolean; busyWith?: BusyWith; transition?: { kind?: string; elapsedMs?: number }; playFrozen?: PlayFrozen } & BlockedDialogFacts,
): string | null {
	// Known work (an executing call or job, a build, a play-mode transition)
	// holding the main thread is busy, not stalled — say what it is.
	const known = state !== EDITOR_STATES.blockedByDialog && state !== EDITOR_STATES.stalled;
	if (known && info.busyWith?.summary) return `${info.busyWith.summary} Wait for a detached job with unity_job {action:"wait", jobId}; do not re-send queued calls.`;
	if (known && info.transition?.kind) {
		const what = info.transition.kind === "exiting_play_mode" ? "exiting play mode" : "entering play mode";
		const secs = typeof info.transition.elapsedMs === "number" ? `, ${Math.round(info.transition.elapsedMs / 1000)}s` : "";
		return `Unity is ${what} (play-mode transition${secs}: domain reload, scene load, game Awake/OnEnable/Start). Calls queue and run once it settles; this is not a dialog or a hang.`;
	}
	switch (state) {
		case EDITOR_STATES.blockedByDialog:
			return `Unity editor main thread is BLOCKED by a modal dialog: ${info.blocked ?? ""} Queued tool calls will not execute until it closes. ${blockedDialogAdvice(info)}`;
		case EDITOR_STATES.stalled:
			return `Unity editor main thread is not processing work (stalled): ${info.blocked ?? "likely a long synchronous import/bake or a dialog the watchdog could not classify."} Check unity_manage_dialog {action:"get"}; if it persists, ask the user to look at the editor.`;
		case EDITOR_STATES.settling:
			return "Unity is still settling after startup (importing assets / compiling scripts). Main-thread tools are refused with EDITOR_BUSY until state is 'ready' — the bridge retries them automatically for up to 2 minutes; poll unity_get_status if you want to wait explicitly.";
		case EDITOR_STATES.compiling:
			return "Unity is compiling scripts. Tool calls queue and run once compilation (and the domain reload that follows a successful compile) finishes.";
		case EDITOR_STATES.reloading:
			return "Unity is reloading the script domain / importing. The bridge drops and reconnects by itself — retry the call if it failed.";
		case EDITOR_STATES.playing:
			if (info.playFrozen) return playFrozenLine(info.playFrozen);
			return "Unity is in play mode. Script compilation is deferred until play mode exits (manage_editor stop); everything else works.";
		default:
			return null;
	}
}

function playFrozenLine(frozen: PlayFrozen): string {
	const secs = typeof frozen.frozenMs === "number" ? ` for ${Math.round(frozen.frozenMs / 1000)}s` : "";
	return `Unity is in play mode but has produced no frame${secs}. ${frozen.reason ?? "Unity has paused its player loop."} Play-mode input, UI clicks, recordings and waits for frames stall until it runs again.`;
}

async function getStatus(args: JsonObject, bridge: UnityBridge, describeToolProfile?: () => unknown, presenceProbe: () => Promise<UnityPresence> = probeUnityPresence): Promise<unknown> {
	// A binding whose folder is gone is dropped before it is reported.
	bridge.checkBoundProject();
	const packageInfo = loadPackageInfo();
	// Editors only: Hub's "unity.exe serve" helper and import workers are Unity.exe too.
	const presence = await presenceProbe();
	const unityRunning = presence.state !== "none";
	const scannedPortFiles = unityRunning ? scanPortFiles() : [];
	// An editor refused at its welcome is not this server's: its file never supplies our state.
	const portFiles = usablePortFiles(scannedPortFiles, bridge);
	// Held: no editor is this server's, so no editor's log, dialog or state is reported as its own.
	const hold = bridge.scopeReleasedHold;
	const logPath = unityRunning && !hold ? await scopedEditorLogPath(bridge) : null;
	const editorLog = logPath ? readEditorLogTail(logPath) : "";
	const rootConflict = workspaceRootConflictInfo(bridge);
	const result: JsonObject = {
		bridgeConnected: bridge.isConnected,
		unityProcessRunning: unityRunning,
		...(presence.state === "unknown" && { unityProcessCheck: `unknown (${presence.reason ?? "process listing unavailable"}); treated as running` }),
		...(presence.helpers.length > 0 && { unityHelperProcesses: presence.helpers }),
		serverRoot,
		unityPackageName: packageInfo.name,
		unityPackageVersion: packageInfo.version,
		unityPackagePath: packageInfo.packageDir,
		...(bridge.unityProjectPath !== undefined && { connectedProject: bridge.unityProjectPath }),
		// Which project every Unity call goes to, and why; reconnects never leave it.
		...(bridge.projectScope && { projectScope: bridge.projectScope }),
		// An explicit scope naming no Unity project here is kept (it is the user's setting), but said.
		...(bridge.projectScope?.source === "explicit" && bridge.boundProjectOnDisk === false && {
			projectScopeProblem: `UNITY_PROJECT_PATH names ${bridge.projectScope.project}, which is not a Unity project folder on this machine (missing, or no Assets/ + ProjectSettings/): no local editor can serve it. Fix UNITY_PROJECT_PATH (CLI: --project) and restart the server.`,
		}),
		// A bound folder that cannot be checked (a permission error) keeps its binding, but said.
		...(bridge.boundProjectUnverifiable && {
			projectScopeProblem: `${bridge.boundProjectUnverifiable} could not be checked on this machine (a permission or I/O error, not "not found"), so this server stays bound to it. If calls fail, check that this process can read that folder.`,
		}),
		// The last binding dropped: its editor exited, or its folder is gone or no longer a Unity project.
		...(bridge.scopeRelease && { scopeReleased: bridge.scopeRelease }),
		// Dropped with nothing to replace it: no editor is used until the scope is set again.
		...(bridge.scopeReleasedHold && {
			scopeHeld: true,
			projectScopeProblem: `This server is bound to no project: ${bridge.scopeReleasedHold.detail} Unity calls fail unsent with PROJECT_SCOPE_RELEASED, and no other project's editor is used, until a cwd or workspace root names a Unity project again or the server is restarted with UNITY_PROJECT_PATH set to the project you work on.`,
		}),
		// A released first-editor binding that moved to another project's editor (also in that call's answer).
		...(bridge.lastProjectChange && { projectChanged: bridge.lastProjectChange }),
		...(rootConflict && { workspaceRootConflict: rootConflict }),
		...(bridge.connectedPort !== null && { connectedPort: bridge.connectedPort }),
		// The editor this connection was confirmed with: project, port, pid, versions, how it was chosen.
		...(bridge.connectedEditor && { connectedEditor: { ...bridge.connectedEditor } }),
		// An editor dropped at its welcome: it named another project than its port file (a synthetic
		// editor or a reused port), or than this server's scope. It was not used.
		...(!bridge.isConnected && bridge.refusedEditor && { refusedEditor: describeRefusedEditor(bridge.refusedEditor) }),
		...(bridge.pluginVersion !== null && { pluginVersion: bridge.pluginVersion }),
		...(bridge.capabilities.length > 0 && { pluginCapabilities: [...bridge.capabilities] }),
		...(describeToolProfile && { toolProfile: describeToolProfile() }),
	};

	// Always check Editor.log for compile errors — the bridge can be connected
	// from our plugin's assembly while other assemblies still have errors.
	const compileErrors = parseCompileErrors(editorLog);

	// Editor state (plugin 0.8+) and blocked health both ride the port file,
	// written from a background timer so they stay fresh while the main
	// thread hangs.
	const configuredProject = bridge.scopeProject;
	const scoped = unityRunning ? findScopedPortFile(portFiles, configuredProject) : undefined;
	const { admission, full, record } = clientAdmission(bridge, portFiles, unityRunning);
	result.clientAdmission = admission;
	if (admission.capacity) result.clientCapacity = admission.capacity;
	const blockedInfo = unityRunning
		? portFiles.find((f) =>
			typeof f.blocked === "string" && f.blocked.length > 0 &&
			(!configuredProject || !f.project || sameProjectFolder(f.project, configuredProject)))
		: undefined;
	if (blockedInfo) {
		result.editorBlocked = blockedInfo.blocked;
		if (typeof blockedInfo.blockedAnswerable === "boolean") result.editorBlockedAnswerable = blockedInfo.blockedAnswerable;
		if (typeof blockedInfo.userActionRequired === "boolean") result.userActionRequired = blockedInfo.userActionRequired;
		if (blockedInfo.securityPrompt === true) result.securityPrompt = true;
		if (typeof blockedInfo.blockedCategory === "string") result.editorBlockedCategory = blockedInfo.blockedCategory;
		if (typeof blockedInfo.blockedCategoryBasis === "string") result.editorBlockedCategoryBasis = blockedInfo.blockedCategoryBasis;
	}
	const editorState = scoped?.state ?? (blockedInfo ? EDITOR_STATES.blockedByDialog : undefined);
	if (editorState) {
		result.editorState = editorState;
		if (typeof scoped?.stateAgeMs === "number") result.editorStateAgeMs = scoped.stateAgeMs;
		if (typeof scoped?.compilationFailed === "boolean") result.compilationFailed = scoped.compilationFailed;
	}
	const capacityFailure = admission.state === "refused";
	if (capacityFailure) {
		delete result.pluginVersion;
		if (record && typeof record.pluginVersion === "string" && record.pluginVersion.length > 0) {
			result.lastReportedPlugin = { version: record.pluginVersion, verified: false, source: "portFile",
				pid: record.pid, port: record.port, ...(typeof record.writtenAt === "number" && { writtenAt: record.writtenAt }) };
		}
	} else if (scoped?.pluginVersion && result.pluginVersion === undefined) result.pluginVersion = scoped.pluginVersion;
	if (scoped?.info) result.editorInfo = scoped.info;
	if (scoped?.busyWith) result.editorBusyWith = scoped.busyWith;
	if (scoped?.transition) result.editorTransition = scoped.transition;
	if (scoped?.playFrozen) result.editorPlayFrozen = scoped.playFrozen;

	const stateStatus = unityRunning
		? describeEditorState(editorState, {
			blocked: blockedInfo?.blocked,
			compilationFailed: scoped?.compilationFailed,
			busyWith: scoped?.busyWith,
			transition: scoped?.transition,
			playFrozen: scoped?.playFrozen,
			blockedAnswerable: blockedInfo?.blockedAnswerable,
			securityPrompt: blockedInfo?.securityPrompt,
			blockedCategoryBasis: blockedInfo?.blockedCategoryBasis,
		})
		: null;

	if (!unityRunning) {
		result.status = presence.helpers.length > 0
			? `Unity is not running — only Unity Hub's helper process (unity.exe serve, pid ${presence.helpers.map((h) => h.pid).join(", ")}) is, and it is not an editor. Use unity_open_project to launch the project.`
			: "Unity is not running. Use unity_open_project to launch it.";
	} else if (hold) {
		if (scannedPortFiles.length > 0) result.livePortFiles = scannedPortFiles.map((f) => ({ port: f.port, project: f.project ?? null, pid: f.pid ?? null }));
		result.status = heldStatusLine(hold, scannedPortFiles.length);
	} else if (stateStatus) {
		result.status = stateStatus;
		if (compileErrors.length > 0 || scoped?.compilationFailed) {
			result.compileErrors = compileErrors;
			result.compileErrorsNote = "Parsed from Editor.log (last compilation). If you fixed files outside manage_script/edit_script since then, run manage_editor refresh_assets and re-check — this list may be stale.";
		}
	} else if (blockedInfo) {
		result.status = blockedStatusLine(blockedInfo);
	} else if (!bridge.isConnected) {
		if (compileErrors.length > 0) {
			result.compileErrors = compileErrors;
			// An unfocused editor does not pick up the fix by itself (Unity refreshes on focus).
			result.status = scriptlessCompileErrorsStatus();
		} else {
			// Distinguish "Unity still loading" from "bridge can't find the port
			// file": a fresh port file means the plugin is up and listening, so a
			// disconnect at this point is a bridge-side configuration/handshake
			// problem, not a loading delay.
			if (scannedPortFiles.length > 0) {
				const refused = scannedPortFiles.filter((f) => bridge.isRefusedPortFile(f));
				result.livePortFiles = scannedPortFiles.map((f) => ({
					port: f.port,
					project: f.project ?? null,
					pid: f.pid ?? null,
					...(refused.includes(f) && { refused: true }),
				}));
				result.status = disconnectedPortFileStatus(portFiles, refused, bridge.projectScope, bridge.outage);
			} else {
				result.status = NO_PORT_FILE_YET_STATUS;
			}
		}
	} else if (compileErrors.length > 0 || scoped?.compilationFailed === true) {
		result.compileErrors = compileErrors;
		// Errors are parsed from Editor.log — they reflect the LAST compilation.
		// Files edited outside manage_script/edit_script are not recompiled until
		// an asset refresh, so these may be stale. compilationFailed (when
		// present) is the editor's own ground truth and is never stale.
		result.compileErrorsNote = scoped?.compilationFailed === true
			? "The editor reports scripts STILL have compile errors (EditorUtility.scriptCompilationFailed) — the last good assemblies remain loaded. read_console {filter:'error'} lists them; the Editor.log list below may be incomplete."
			: "Parsed from Editor.log (last compilation). If you fixed files outside manage_script/edit_script since then, run manage_editor refresh_assets and re-check — this list may be stale.";
		result.status = scoped?.compilationFailed === true
			? "Unity bridge is connected, but scripts have compile errors — run_command and menu items execute the OLD assemblies until they are fixed."
			: "Unity bridge is connected, but the last compilation had errors (possibly stale — see compileErrorsNote).";
	} else {
		result.status = READY_STATUS;
	}

	// "ready" says nothing about whether the editor runs the code on disk.
	if (unityRunning) {
		await applySourceFreshness(result, scoped?.sources, {
			ready: result.status === READY_STATUS,
			// The bound project (explicit, cwd, workspace root or first editor): the scan is for when no port file is fresh.
			heuristicProject: scoped?.sources ? undefined : (bridge.scopeProject ?? scoped?.project),
			pluginPublishes: (scoped?.capabilities ?? []).includes(SOURCE_FRESHNESS_CAPABILITY) ||
				(bridge.isConnected && bridge.capabilities.includes(SOURCE_FRESHNESS_CAPABILITY)),
		});
	}

	// No bridge and no port file for this project: "still loading" is only one
	// possibility. A native startup dialog (e.g. "Scene Backup Detected" after
	// a crash) blocks the editor before the plugin loads, or the editor is gone.
	// Host-side checks only, bounded, and never while connected.
	const lastExit = bridge.lastEditorExit;
	if (lastExit) {
		const crash = matchedExitCrash(lastExit);
		result.editorExited = {
			pid: lastExit.pid, project: lastExit.project, detectedAt: new Date(lastExit.detectedAt).toISOString(),
			...(lastExit.disconnectedAt !== null && { disconnectedAt: new Date(lastExit.disconnectedAt).toISOString() }),
			...lastExit.process, ...(crash && { crashArtifact: crash }),
			note: "The process ended. Its exit does not establish the outcome of any interrupted job.",
		};
	}
	if (hold) {
		// Nothing to diagnose: no editor is this server's until the scope is set again.
	} else if (!bridge.isConnected && !scoped) {
		await addOutageDiagnosis(result, bridge, unityRunning);
		if (!unityRunning && presence.helpers.length > 0 && !/Hub's helper/.test(String(result.status))) {
			result.status = `${String(result.status)} (Only Unity Hub's helper process, pid ${presence.helpers.map((h) => h.pid).join(", ")}, is running; it is not an editor.)`;
		}
	} else if (bridge.isConnected) {
		addRecentCrashNote(result, bridge);
	}

	// Safe Mode is the one "Unity is running, no port file" case that never
	// resolves on its own: packages are not loaded, so the plugin cannot
	// start. Say so before the generic "may still be loading" line.
	const soleEditorProject = presence.editors.length === 1 ? presence.editors[0].project : null;
	if (unityRunning && !bridge.isConnected && !scoped && !hold) {
		const safeMode = detectSafeMode(editorLog);
		if (safeMode.detected) {
			// The errors are those of the Safe Mode session's compile; files fixed since
			// are not recompiled until the editor refreshes, so tell the two apart.
			const project = statusProject(bridge) ?? soleEditorProject ?? undefined;
			const editor = presence.editors.find((e) => project && e.project && sameProjectFolder(e.project, project)) ?? (presence.editors.length === 1 ? presence.editors[0] : undefined);
			const files = classifySafeModeErrorFiles(compileErrors, project, editor?.startTimeMs);
			result.safeMode = { ...safeMode, ...files, ...safeModeOwnership(project ?? editor?.project ?? undefined, editor, readLaunchLedger()) };
			if (result.compileErrors === undefined && compileErrors.length > 0) result.compileErrors = compileErrors;
			result.status = `${SAFE_MODE_STATUS}${files.probablyFixed ? ` ${SAFE_MODE_PROBABLY_FIXED}` : ""} ${String(result.status)}`;
		} else {
			const buildFailure = detectScriptlessBuildFailure(editorLog);
			if (buildFailure.length > 0) {
				result.buildSystemFailure = { evidence: buildFailure, fix: BUILD_SYSTEM_FAILURE_FIX };
				const line = `${BUILD_SYSTEM_FAILURE_STATUS} ${BUILD_SYSTEM_FAILURE_FIX}`;
				result.status = result.status === NO_PORT_FILE_YET_STATUS ? line : `${line} ${String(result.status)}`;
			}
		}
	}

	if (!bridge.isConnected) {
		const outage = bridge.outage;
		if (outage.lastFailure) result.lastConnectionFailure = outage.lastFailure;
		if (outage.lastSocketFailure) result.lastSocketFailure = outage.lastSocketFailure;
		if (outage.lastSocketAttempt) result.lastSocketAttempt = outage.lastSocketAttempt;
		if (outage.retry) result.connectionRetry = outage.retry;
		if (full) result.status = `${admission.detail} ${capacityFix}${capacityFailure ? " A port-file version is unverified until a new connection succeeds." : ""}`;
	}
	const projectPath = typeof args.projectPath === "string" ? args.projectPath.trim() : "";
	if (projectPath.length === 0) {
		const detectedPath = selectDetectedProjectPath(
			editorLog,
			bridge.scopeProject,
			bridge.connectedPort,
			portFiles,
			{ soleEditorProject, logHeadProject: logPath ? probeLogFile(logPath).project : undefined },
		);
		if (detectedPath) result.detectedProjectPath = detectedPath;
		return result;
	}

	const requested = path.resolve(projectPath);
	// Its own file even when refused (marked so): what answers on that port is not its editor.
	const requestedEditor = requestedProjectPortFile(requested, scannedPortFiles);
	const requestedRefused = requestedEditor !== undefined && bridge.isRefusedPortFile(requestedEditor);
	const mismatch = statusProjectMismatch(requested, bridge, portFiles);
	result.requestedProject = {
		project: requested,
		servedByThisServer: mismatch === null && statusBridgeProject(bridge) !== null,
		editor: requestedEditor ? describePortFileEditor(requestedEditor, requestedRefused) : null,
	};
	if (mismatch) {
		result.projectMismatch = mismatch;
		separateBoundProject(result, requested, mismatch, requestedEditor, requestedRefused);
		if (requestedEditor?.clientCapacity && !requestedRefused) result.clientCapacity = requestedEditor.clientCapacity;
	}

	try {
		const project = resolveProjectContext(projectPath);
		const manifest = readJsonFile(project.manifestPath);
		const dependencies = isRecord(manifest.dependencies) ? manifest.dependencies : {};
		const installedEntry = dependencies[packageInfo.name];
		const installedReference = typeof installedEntry === "string" ? installedEntry : null;
		const expectedReference = computePackageReference(project.packagesDir, packageInfo.packageDir);
		const detection = detectHosts({ hostRoot: project.hostRoot });
		const hostEnv = defaultHostEnv();
		const hostStatuses = HOST_TARGETS.map((host) => getHostMcpStatus(project.hostRoot, host, hostEnv, project.projectPath));
		const workspaceMcp = hostStatuses.find((h) => h.host === "vscode")!;

		const packageSource = classifyPackageSource(project.packagesDir, packageInfo.name, installedReference, expectedReference);
		const packageInstalled = packageSource !== null && packageSource !== "other";
		const githubReference = githubPackageReference(packageInfo.version);
		const pluginCache = claudePluginCacheFolder(serverRoot, hostEnv.vars);
		result.projectPath = project.projectPath;
		result.manifestPath = project.manifestPath;
		result.localPackageReference = expectedReference;
		result.githubPackageReference = githubReference;
		result.installedPackageReference = installedReference;
		result.installedPackageSource = packageSource;
		result.packageInstalled = packageInstalled;
		result.legacyPluginPresent = fs.existsSync(project.legacyPluginDir);
		result.hostRoot = project.hostRoot;
		result.hostRootIsRepoRoot = project.hostRootIsRepoRoot;
		result.detectedHosts = detection.hosts;
		result.hostDetection = { source: detection.source, evidence: detection.evidence };
		result.hosts = hostStatuses;
		// Flat fields kept for backward compatibility with existing callers.
		result.workspaceMcpPath = project.vscodeMcpPath;
		result.workspaceMcpExists = workspaceMcp.exists;
		result.workspaceMcpConfigured = workspaceMcp.configured;
		if (workspaceMcp.parseError) {
			result.workspaceMcpWarning = workspaceMcp.parseError;
		}
		const keptInstall = packageSource === "registry" ? `from its package registry (${installedReference})`
			: packageSource === "embedded" ? "as an embedded package under Packages/"
			: packageSource === "github" ? `from its git URL (${installedReference})`
			: null;
		result.recommendedAction = keptInstall
			? `The project installs the plugin ${keptInstall}; leave Packages/manifest.json as it is. unity_install_package keeps that install and only refreshes the editor setup.` +
				(packageSource === "github" ? ` ${gitPinNote(installedReference ? parseUnityPackageGitUrl(installedReference) : null, packageInfo.version) ?? ""}`.trimEnd() : "")
			: packageInstalled
			? "Open Unity and wait for compilation, or call unity_install_package if you want to refresh the setup."
			: pluginCache
			? `Call unity_install_package with this projectPath. This server runs from Claude Code's plugin cache, so it installs this release from GitHub (${githubReference}) unless you pass source=\"local\".`
			: `Call unity_install_package with this projectPath. Use source=\"local\" (default) for a local file reference or source=\"github\" to install this release from GitHub (${githubReference}).`;
		return result;
	} catch (error) {
		const message = error instanceof Error ? error.message : String(error);
		result.projectPath = path.resolve(projectPath);
		result.error = message;
		return result;
	}
}

/** The host's workspace root names another Unity project than the binding (the cwd binding outranks roots), with a note; null otherwise. */
function workspaceRootConflictInfo(bridge: UnityBridge): JsonObject | null {
	const conflict = bridge.workspaceRootConflict;
	if (!conflict) return null;
	return {
		...conflict,
		note: `The host's workspace root is the Unity project ${conflict.workspaceRootProject}, but this server is bound to ${conflict.boundProject} ` +
			`(${describeScopeSource(conflict.boundSource)}) and stays there; Unity calls never go to ${conflict.workspaceRootProject}'s editor. ` +
			`To work on it, restart the server with UNITY_PROJECT_PATH=${conflict.workspaceRootProject}.`,
	};
}

/**
 * unity_get_status {projectPath} for a project other than the bridge's: the
 * argument only picks which install the status inspects, so say plainly that
 * Unity calls still go to (or wait for) the bridge's own project, and how to
 * change that. Null when they agree or the bridge has no project yet.
 */
export function statusProjectMismatch(requested: string, bridge: UnityBridge, portFiles: readonly PortFileInfo[]): JsonObject | null {
	const scope = bridge.projectScope;
	const bridgeProject = statusBridgeProject(bridge);
	if (!bridgeProject || sameProjectFolder(bridgeProject, requested)) return null;
	const requestedEditor = portFiles.find((f) => f.project && sameProjectFolder(f.project, requested));
	return {
		requestedProject: requested,
		bridgeProject,
		...(scope && { bridgeProjectSource: scope.source }),
		bridgeConnected: bridge.isConnected,
		...(requestedEditor && { requestedProjectEditor: { port: requestedEditor.port, pid: requestedEditor.pid ?? null, ...(requestedEditor.state && { state: requestedEditor.state }) } }),
		note: `projectPath only selects which install this status inspects. The bridge — every Unity tool call and unity_job query — ${bridge.isConnected ? "is connected to" : "waits for"} the editor for ${bridgeProject}, not ${requested}. ` +
			`To work on ${requested}, run a server scoped to it: UNITY_PROJECT_PATH=${requested} (CLI: --project).`,
	};
}

/** The project the bridge serves: the connected editor's, else its scope (null while unbound). */
function statusBridgeProject(bridge: UnityBridge): string | null {
	return (bridge.isConnected ? bridge.editorProject : null) ?? bridge.projectScope?.project ?? null;
}

/** The requested project's own live port file: from the scan, else its project-specific file. */
function requestedProjectPortFile(requested: string, portFiles: readonly LivePortFile[]): LivePortFile | undefined {
	const scanned = portFiles.find((f) => f.project && sameProjectFolder(f.project, requested));
	if (scanned) return scanned;
	try {
		const direct = readProjectPortFile(requested);
		return direct?.project && !sameProjectFolder(direct.project, requested) ? undefined : direct;
	} catch {
		return undefined;
	}
}

/**
 * An editor as its port file describes it (never the token). `refused`: what
 * answered on that port named another project at its welcome, so the bridge
 * does not use it (refusedEditor has the reason).
 */
function describePortFileEditor(file: LivePortFile, refused = false): JsonObject {
	return {
		port: file.port,
		pid: file.pid,
		...(file.state && { state: file.state }),
		...(file.pluginVersion && { pluginVersion: file.pluginVersion }),
		...(!refused && file.clientCapacity && { clientCapacity: file.clientCapacity }),
		...(typeof file.compilationFailed === "boolean" && { compilationFailed: file.compilationFailed }),
		...(refused && { refused: true }),
	};
}

/** unity_get_status.refusedEditor: why, when, and which port file (never the token). */
function describeRefusedEditor(refusal: RefusedEditor): JsonObject {
	return {
		reason: refusal.message,
		at: new Date(refusal.at).toISOString(),
		...(refusal.port !== null && { port: refusal.port }),
		...(refusal.pid !== null && { pid: refusal.pid }),
	};
}

/**
 * unity_get_status while disconnected with live port files: `usable` are the
 * files the bridge may dial, `refused` those of editors it refused at their
 * welcome. A fresh port file means the plugin is up and listening, so this is
 * a selection or handshake matter, not a loading delay; a refused editor is
 * never "about to connect", and its file never makes the scope look served.
 */
export function disconnectedPortFileStatus(
	usable: readonly PortFileInfo[],
	refused: readonly PortFileInfo[],
	scope: ProjectScope | null,
	outage: Pick<BridgeOutage, "everConnected" | "editorAlive" | "editorExit" | "editorPid">,
): string {
	// The same folder through a junction, subst drive or 8.3 name serves the scope, as for routing.
	const matches = scope ? usable.some((f) => f.project && sameProjectFolder(f.project, scope.project)) : false;
	const others = usable.map((f) => f.project).filter(Boolean).join(", ");
	if (usable.length > 0 && (!scope || matches))
		return "Unity plugin is up and advertising a port file, but the bridge has not connected yet — it should connect within seconds (the port file is re-read on every attempt). If this persists, check the Unity console for handshake warnings.";
	// Our editor deleted its port file but its process lives: a compile / domain reload.
	if (scope && outage.everConnected && outage.editorAlive === true && !outage.editorExit)
		return `Waiting for the editor for ${scope.project} (pid ${outage.editorPid}): it is alive but advertises no port file, so a compile or domain reload is in progress. The bridge stays on that project${others ? `; the editor(s) of other projects (${others}) are not used` : ""}.`;
	if (usable.length === 0 || !scope) return refusedEditorsStatus(refused, scope);
	return `Unity plugin is up for ${others} but the bridge is scoped to ${scope.project} (${describeScopeSource(scope.source)}) — project mismatch. The bridge never switches projects by itself: open that project in Unity (unity_open_project), or ${scope.source === "explicit" ? "fix" : "set"} UNITY_PROJECT_PATH (CLI: --project).`;
}

/**
 * Status while every live port file belongs to an editor refused at its
 * welcome: it answered as another project than its file names (or than the
 * project this server serves), so it never connects. Waiting does not help.
 */
export function refusedEditorsStatus(refused: readonly PortFileInfo[], scope: ProjectScope | null): string {
	const files = refused.map((f) => `port ${f.port} (pid ${f.pid ?? "?"}${f.project ? `, port file names ${f.project}` : ""})`).join("; ");
	const next = scope
		? `Open ${scope.project} in Unity (unity_open_project), or ${scope.source === "explicit" ? "fix" : "set"} UNITY_PROJECT_PATH (CLI: --project) if this server should serve another project.`
		: "Open the project in Unity (unity_open_project), or scope this server with UNITY_PROJECT_PATH (CLI: --project).";
	return `Not connected, and not about to: the only live unity-mcp port file(s), ${files}, belong to an editor this server refused at its welcome ` +
		`because it answered as another project than ${scope ? `its port file or ${scope.project}` : "its port file names"} (see refusedEditor). ` +
		`It is not used, and it is refused again if it answers the same way. ${next}`;
}

/**
 * Fields of a status that describe the bridge's own editor (its connection,
 * port file, log and outage). With projectPath naming another project they
 * move under boundProject, so nothing at the top level passes for that project's.
 */
const BOUND_EDITOR_FIELDS = [
	"lastReportedPlugin",
	"connectedPort", "connectedEditor", "refusedEditor", "lastConnectionFailure", "lastSocketFailure", "lastSocketAttempt", "connectionRetry", "pluginVersion", "pluginCapabilities",
	"clientAdmission", "clientCapacity", "editorState", "editorStateAgeMs", "compilationFailed", "editorInfo", "editorBusyWith", "editorTransition", "editorPlayFrozen",
	"editorBlocked", "editorBlockedAnswerable", "userActionRequired", "securityPrompt", "editorBlockedCategory", "editorBlockedCategoryBasis",
	"compileErrors", "compileErrorsNote", "sourceFreshness", "safeMode", "buildSystemFailure",
	"editorExited", "editorProcesses", "blockedByDialog", "startupDialogs", "recentCrash", "bugReporters", "bugReporterOpen", "hostScanError",
] as const;

/**
 * unity_get_status {projectPath} for a project the bridge does not serve: the
 * top-level status speaks about the requested project (its own port file, or
 * that it has none), and the bridge's own editor is reported apart as
 * boundProject. The bridge's editor is never presented as the requested one's.
 */
function separateBoundProject(result: JsonObject, requested: string, mismatch: JsonObject, requestedEditor: LivePortFile | undefined, requestedRefused = false): void {
	const boundProject = String(mismatch.bridgeProject);
	const source = typeof mismatch.bridgeProjectSource === "string" ? mismatch.bridgeProjectSource as ProjectScopeSource : undefined;
	const bound: JsonObject = {
		project: boundProject,
		...(source && { source }),
		bridgeConnected: mismatch.bridgeConnected === true,
		status: result.status,
	};
	for (const key of BOUND_EDITOR_FIELDS) {
		if (result[key] === undefined) continue;
		bound[key] = result[key];
		delete result[key];
	}
	result.boundProject = bound;
	const own = requestedEditor && requestedRefused
		? `its port file (pid ${requestedEditor.pid}) advertises port ${requestedEditor.port}, but what answered there named another project at its welcome, so this server refused it`
		: requestedEditor
		? `its editor (pid ${requestedEditor.pid}) advertises port ${requestedEditor.port}${requestedEditor.state ? `, state ${requestedEditor.state}` : ""}, but this server does not use it`
		: "it has no live unity-mcp port file (its editor is not running, still loading, or runs without the plugin)";
	result.status = `${requested} is not the project this server serves: every Unity call goes to the editor for ${boundProject}` +
		`${source ? ` (${describeScopeSource(source)})` : ""}; that editor's status is under boundProject. ${requested}: ${own}. ` +
		`To work on it, use a server scoped to it: UNITY_PROJECT_PATH=${requested} (CLI: --project).`;
}

// ─── Crash / startup-dialog context for unity_get_status ─────

/** PowerShell start, two on-demand Add-Type compiles and a bounded UI Automation read. */
const STATUS_HOST_SCAN_TIMEOUT_MS = 12_000;
const STATUS_UIA_BUDGET_MS = 2_500;

function statusProject(bridge: UnityBridge): string | undefined {
	return bridge.scopeProject ?? bridge.projectFromWelcome ?? undefined;
}

async function addOutageDiagnosis(result: JsonObject, bridge: UnityBridge, unityRunning: boolean): Promise<void> {
	const exit = bridge.lastEditorExit;
	try {
		const report = await diagnoseEditorOutage(
			{ project: statusProject(bridge), unityRunning, lastEditorPid: exit?.pid ?? bridge.editorProcessId, lastEditorExited: exit !== null },
			{
				platform: process.platform,
				listEditors: async () => (await listUnityProcessesCached()).map(parseEditorProcess),
				scanHost: (args) => scanHostState(args, undefined, { timeoutMs: STATUS_HOST_SCAN_TIMEOUT_MS, uiaBudgetMs: STATUS_UIA_BUDGET_MS }),
				bugReporterPids: () => bugReporterProcessIds(),
				// A different crash from this project's last six hours says nothing about this PID's exit.
				findCrash: (project, sinceMs) => exit ? null : findRecentCrash({ project, sinceMs, defaultLogPath: getEditorLogPath() }),
				now: () => Date.now(),
			},
		);
		if (report.editorProcesses) result.editorProcesses = report.editorProcesses;
		if (report.blockedByDialog) result.blockedByDialog = report.blockedByDialog;
		if (report.startupDialogs && report.startupDialogs.length > 1) result.startupDialogs = report.startupDialogs;
		if (report.recentCrash) result.recentCrash = report.recentCrash;
		if (report.bugReporters) result.bugReporters = report.bugReporters;
		if (report.scanError) result.hostScanError = report.scanError;
		if (report.status) result.status = report.status;
	} catch {
		// Diagnosis is best effort; the plain status stands.
	}
}

/**
 * Connected: no scans. Only when this project crashed recently (a directory
 * listing) say so, plus whether a Unity Bug Reporter is still open (tasklist).
 */
function addRecentCrashNote(result: JsonObject, bridge: UnityBridge): void {
	let crash: CrashContext | null = null;
	try {
		crash = findRecentCrash({ project: statusProject(bridge), sinceMs: Date.now() - RECENT_CRASH_MS, defaultLogPath: getEditorLogPath() });
	} catch {
		return;
	}
	if (!crash) return;
	const connectedAt = bridge.lastConnectedAt;
	result.recentCrash = {
		...crash,
		...(connectedAt !== null && Date.parse(crash.time) < connectedAt && { note: "This crash ended an earlier editor session; the bridge reconnected to a new one since." }),
	};
	const pids = bugReporterProcessIds();
	if (pids.length > 0) {
		result.bugReporterOpen = {
			processIds: pids,
			hint: 'unity_manage_dialog {action:"list"} shows its crash, report type and attachments.',
			advice: BUG_REPORTER_ADVICE,
		};
	}
}

// ─── Editor.log helpers ───────────────────────────────────────

const EDITOR_LOG_TAIL_BYTES = 4 * 1024 * 1024;

/** The per-user default Editor.log (%LOCALAPPDATA% on Windows). unity_editor_log also honours an editor's -logFile. */
function getEditorLogPath(): string {
	return defaultEditorLogPath();
}

/**
 * Which editor unity_editor_log reads: the project this bridge is scoped to
 * (or the connected editor's), plus that editor's pid from its port file.
 * Port files are written off the main thread, so this works while it hangs.
 */
/**
 * The log the scoped editor actually writes: its -logFile when it was launched
 * with one (CI, tests, Hub "log file" setting), else the project-relative
 * Logs/Editor.log of Unity 6.6+, else the default Editor.log. Status/doctor
 * used to read only the default, so an editor started with -logFile (or any
 * 6.6 editor, whose default log is a startup stub) had its compile errors and
 * Safe Mode evidence missed entirely.
 */
async function scopedEditorLogPath(bridge: UnityBridge): Promise<string> {
	try {
		const processes = (await listUnityProcessesCached()).map(parseEditorProcess);
		return chooseEditorLog({ processes, scope: editorLogScope(bridge), defaultPath: getEditorLogPath(), probe: probeLogFile }).path;
	} catch {
		return getEditorLogPath();
	}
}

function editorLogScope(bridge: UnityBridge): EditorLogScope {
	try {
		return pickEditorLogScope(usablePortFiles(scanPortFiles(), bridge), bridge.connectedPort, bridge.scopeProject ?? bridge.projectFromWelcome ?? undefined);
	} catch {
		return bridge.scopeProject ? { projectPath: bridge.scopeProject } : {};
	}
}

/**
 * Whose log status / doctor read. The sole port file stands in only when no
 * project is known: another project's editor (the user's, while ours sits in
 * Safe Mode without a port file) is not ours, and its log hid our Safe Mode.
 */
export function pickEditorLogScope(portFiles: readonly PortFileInfo[], connectedPort: number | null, knownProject: string | undefined): EditorLogScope {
	const connected = connectedPort !== null ? portFiles.find((f) => f.port === connectedPort) : undefined;
	const project = knownProject ?? connected?.project;
	const scoped = connected
		?? (project
			? portFiles.find((f) => f.project && sameProjectFolder(f.project, project))
			: portFiles.length === 1 ? portFiles[0] : undefined);
	return {
		...(project && { projectPath: project }),
		...(scoped?.pid !== undefined && { pid: scoped.pid }),
	};
}

export function readEditorLogTail(logPath = getEditorLogPath(), maxBytes = EDITOR_LOG_TAIL_BYTES): string {
	let fileDescriptor: number | undefined;
	try {
		fileDescriptor = fs.openSync(logPath, "r");
		const size = fs.fstatSync(fileDescriptor).size;
		const bytesToRead = Math.min(size, maxBytes);
		const buffer = Buffer.allocUnsafe(bytesToRead);
		const bytesRead = fs.readSync(fileDescriptor, buffer, 0, bytesToRead, size - bytesToRead);
		return buffer.toString("utf8", 0, bytesRead);
	} catch {
		return "";
	} finally {
		if (fileDescriptor !== undefined) fs.closeSync(fileDescriptor);
	}
}

export function parseCompileErrors(content: string): string[] {
	const lines = content.split("\n");

	// Find the start of the most recent compilation run
	let lastCompileStart = -1;
	for (let i = lines.length - 1; i >= 0; i--) {
		if (lines[i].includes("[ScriptCompilation] Requested script compilation") ||
			lines[i].includes("Starting: /") && lines[i].includes("ScriptCompilationBuildProgram")) {
			lastCompileStart = i;
			break;
		}
	}

	const searchLines = lastCompileStart >= 0 ? lines.slice(lastCompileStart) : lines.slice(-400);
	// The log repeats each diagnostic (compiler output, assembly summary,
	// console mirror) — dedupe to one line per distinct error.
	const errors = new Set<string>();
	for (const line of searchLines) {
		// Compiler diagnostics only: "error CS0103:" or "File.cs(12,5): error XYZ".
		// A bare "error:" also matched licensing/network lines ("[Licensing::Module]
		// Error: Access token is unavailable") and reported them as compile errors.
		if (/error CS\d+:/i.test(line) || /\(\d+,\d+\):\s*error\s/i.test(line)) {
			// Extended logging stamps each repeat differently: dedupe (and name files) without it.
			errors.add(stripExtendedLogPrefix(line.trim()).trim());
		}
	}
	return [...errors];
}

/**
 * The project named by the LAST editor-session header in a log: "Successfully
 * changed project path to: <path>" or the "-projectPath" / "<path>" pair of
 * the command-line dump. Unity 6's "[Project] Loading completed in 51.2
 * seconds" is not a path and never matched here. Unvalidated: callers check
 * the folder is a Unity project.
 */
export function detectProjectPathFromLog(content = readEditorLogTail()): string | null {
	let best: { at: number; value: string } | null = null;
	for (const re of [/Successfully changed project path to:[ \t]*(.+?)\s*$/gm, /^-projectPath\r?\n(.+?)\s*$/gim]) {
		for (const m of content.matchAll(re)) {
			const value = m[1].trim();
			if (value.length > 0 && (!best || (m.index ?? 0) > best.at)) best = { at: m.index ?? 0, value };
		}
	}
	return best?.value ?? null;
}

/** A Unity project folder: absolute, with Assets and ProjectSettings. */
function isDetectableProject(candidate: string | null | undefined): candidate is string {
	return typeof candidate === "string" && path.isAbsolute(candidate) && isAccessibleUnityProject(candidate);
}

/**
 * Where unity_open_project {} (no projectPath) opens: UNITY_PROJECT_PATH, else
 * the project the per-user Editor.log names (tail header, then the head /
 * Unity 6.6 redirect stub) — only when that folder is a Unity project. Never
 * resolves arbitrary log text against the working directory.
 */
export function resolveOpenProjectPath(
	args: JsonObject,
	deps: { env?: NodeJS.ProcessEnv; logTail?: () => string; logHeadProject?: () => string | undefined } = {},
): string {
	const explicit = getOptionalStringArg(args, "projectPath");
	if (explicit) return path.resolve(explicit);
	const env = deps.env ?? process.env;
	if (env.UNITY_PROJECT_PATH && env.UNITY_PROJECT_PATH.trim()) return path.resolve(env.UNITY_PROJECT_PATH.trim());
	const fromTail = detectProjectPathFromLog((deps.logTail ?? (() => readEditorLogTail()))());
	if (isDetectableProject(fromTail)) return fromTail;
	const fromHead = (deps.logHeadProject ?? (() => probeLogFile(getEditorLogPath()).project))();
	if (isDetectableProject(fromHead)) return fromHead;
	throw new Error("No projectPath given and none could be detected: UNITY_PROJECT_PATH is not set and Editor.log names no Unity project folder (with Assets and ProjectSettings). Pass projectPath.");
}

// ─── Safe Mode ────────────────────────────────────────────────

/** "Safe Mode", "safe mode", "SafeMode", "-safeMode", "Entering Safe Mode" — but not "unsafe mode". */
const SAFE_MODE_MARKER = /(?<![a-z])safe ?mode/i;
/** Unity 6.6 logs every compile's references, and each names UnityEditor.SafeModeModule.dll: not Safe Mode. */
const SAFE_MODE_NOT_A_MARKER = /SafeModeModule/i;
/** Unity's own line when it enters Safe Mode: proof on its own, since a startup compile that was cancelled or crashed logs no CS errors. */
const SAFE_MODE_ENTERED = /^Safe Mode: Only loading a subset of assemblies/;
/** The editor left Safe Mode ('Exit Safe Mode' clicked, or Unity's own exit): earlier markers are history. */
const SAFE_MODE_EXIT = /\bexit(?:ing)? safe ?mode\b|SafeModeExit/i;
/** A managed stack frame Unity logs under a message ("UnityEditor.SafeModeToolbarWindow:OnGUI () (at …)"): no marker of its own. */
const STACK_FRAME_LINE = /^[\w.`<>+]+:[\w.`<>]+ ?\(.*\)(?: \(at .*\))?$/;
/** Why a Safe Mode compile without CS errors failed, e.g. "Internal build system error. Request cancelled while reading the binlog." */
const BUILD_SYSTEM_ERROR = /^Internal build system error/i;
const CS_ERROR_LINE = /\berror CS\d{4}\b/;
/** Each editor session starts with this banner; only the LAST session counts. */
const EDITOR_VERSION_BANNER = "Unity Editor version";
/**
 * Scripts loaded after this line: Unity reloads assemblies only after a good
 * compile (or a reload request), and the unity-mcp plugin logs only when it
 * runs. Safe Mode is entered at startup only, so a marker before such a line
 * is history (6.6's project log has no banner: the whole session counts).
 */
const SCRIPTS_LOADED_LINE = /^(?:Reloading assemblies|\[UnityMCP\] )/;
/** Startup is over; a plugin that loads at all has loaded by then (it starts in [InitializeOnLoad]). */
const STARTUP_DONE_LINE = /Application\.AssetDatabase Initial Refresh End|\[Project\] Loading completed/;
/** The lines of the last editor session in a log, without extended-logging prefixes. */
function currentSessionLines(logTail: string): string[] {
	const lines = logTail.split("\n").map(stripExtendedLogPrefix);
	for (let i = lines.length - 1; i >= 0; i--) {
		if (lines[i].includes(EDITOR_VERSION_BANNER)) return lines.slice(i);
	}
	return lines;
}

const SAFE_MODE_STATUS = "Unity appears to be in SAFE MODE: its startup compile failed (compile errors, or a build-system error with none), so packages — including unity-mcp — are not loaded and the bridge cannot connect until they are fixed and the editor leaves Safe Mode (see safeMode.evidence).";

const SAFE_MODE_PROBABLY_FIXED = "Every file named in those errors changed after this Safe Mode session compiled (safeMode.errorFiles), so the errors are probably fixed — but the editor keeps its old compile until it refreshes (safeMode.next names the call).";

// No unity_cli recompile here: it talks to com.unity.pipeline, a package, and
// Safe Mode loads no packages. Posted WM_ACTIVATEAPP / WM_ACTIVATE do not make
// a 6000.6 editor refresh either; only a real foreground activation or a
// restart does (unity_open_project refresh / restart, editor-recovery.ts).
export const SAFE_MODE_FIX = "The editor opened with compile errors and is in Safe Mode: packages — including unity-mcp and com.unity.pipeline — are not loaded, so the bridge cannot connect and no MCP, pipeline or unity_cli call can recompile it. " +
	"1) Read the errors: unity_get_status.compileErrors (Editor.log; safeMode.errorFiles says which files changed since that compile) or the Unity console. " +
	"2) Fix the listed .cs files with your file tools. " +
	"3) Make it recompile. On Windows, for an editor unity-mcp launched (unity_get_status.safeMode.launchedByUnityMcp): unity_open_project {projectPath, refresh:true} (a moment in the foreground, then the focus goes back) or restart:true (close and reopen; the new editor window comes to the front). The user's own editor: ask the user to click 'Exit Safe Mode', or with their OK add confirm:true. On macOS / Linux: ask the user to click 'Exit Safe Mode'. Once the errors are gone Unity leaves Safe Mode by itself. " +
	"4) The call reports the outcome (plugin_loaded, or still_in_safe_mode with the new errors); then run unity_doctor again; repeat while errors remain. " +
	"To avoid the loop: when an editor YOU launched asks 'Enter Safe Mode?' at startup, answer Ignore with unity_manage_dialog — packages then load from the last successful compile, the bridge connects and the script tools report the errors (do not save scenes or prefabs while scripts are missing). With no earlier successful compile nothing loads after Ignore either: fix the errors, then refresh:true as in 3).";

/** The call that takes this editor out of Safe Mode once the errors are fixed; the user's own editor needs their OK. */
export function safeModeNextStep(projectPath: string | undefined, launchedByUnityMcp: boolean, platform: NodeJS.Platform = process.platform): string {
	if (platform !== "win32") return "Fix the errors, then ask the user to click 'Exit Safe Mode' in the editor (unity_open_project refresh / restart are Windows-only).";
	const call = (extra: string) => `unity_open_project {projectPath:${JSON.stringify(projectPath ?? "<project>")}, refresh:true${extra}}`;
	return launchedByUnityMcp
		? `Fix the errors, then ${call("")}: unity-mcp launched this editor, so it may refresh it (a moment in the foreground, then the focus goes back). restart:true closes and reopens it instead.`
		: `Fix the errors, then ask the user to click 'Exit Safe Mode' in the editor — or, with their OK, ${call(", confirm:true")} (a moment in the foreground). This editor was not launched by unity-mcp.`;
}

/** unity_get_status.safeMode's ownership fields: whether unity-mcp launched the editor (launch ledger) and the call to make. */
export function safeModeOwnership(
	projectPath: string | undefined,
	editor: { pid: number; startTimeMs?: number } | undefined,
	ledger: readonly LaunchRecord[],
	platform: NodeJS.Platform = process.platform,
): { launchedByUnityMcp?: boolean; next?: string } {
	if (!editor) return {};
	const own = ownLaunchFor(editor, ledger) !== undefined;
	return { launchedByUnityMcp: own, next: safeModeNextStep(projectPath, own, platform) };
}

/** The status line for "running, compile errors, no plugin" (Ignore with nothing compiled, or a plugin-less editor). */
export function scriptlessCompileErrorsStatus(platform: NodeJS.Platform = process.platform): string {
	return platform === "win32"
		? "Unity is running but has compile errors and the unity-mcp plugin is not loaded. Fix them, then let it recompile: unity_open_project {projectPath, refresh:true} (an editor unity-mcp launched; the user's own: ask them to click into it, or confirm:true with their OK); the bridge then connects by itself."
		: "Unity is running but has compile errors and the unity-mcp plugin is not loaded. Fix them, then ask the user to click into the editor (it recompiles when it gets focus); the bridge then connects by itself.";
}

/**
 * Safe Mode's compile errors come from the session's startup compile. A file
 * edited after that is not recompiled until the editor refreshes, so the list
 * may describe code that no longer exists. Pairs each file with whether it
 * changed after `compiledAtMs` (the editor process start — the compile ran
 * shortly after it).
 */
export function classifySafeModeErrorFiles(
	compileErrors: readonly string[],
	projectPath: string | undefined,
	compiledAtMs: number | undefined,
	statMtime: (file: string) => number | null = (file) => {
		try {
			return fs.statSync(file).mtimeMs;
		} catch {
			return null;
		}
	},
): { errorFiles?: Array<{ file: string; modifiedAfterCompile?: boolean; missing?: true }>; compiledAt?: string; compiledAtSource?: string; probablyFixed?: true } {
	const files = new Map<string, string>();
	for (const line of compileErrors) {
		const m = /^(.+?\.cs)\(\d+,\d+\)/i.exec(line.trim());
		if (!m) continue;
		const rel = m[1];
		const full = path.isAbsolute(rel) ? rel : projectPath ? path.join(projectPath, rel) : null;
		if (full && !files.has(rel)) files.set(rel, full);
	}
	if (files.size === 0) return {};
	const errorFiles = [...files].map(([file, full]) => {
		const mtime = statMtime(full);
		if (mtime === null) return { file, missing: true as const };
		return compiledAtMs === undefined ? { file } : { file, modifiedAfterCompile: mtime > compiledAtMs };
	});
	const probablyFixed = compiledAtMs !== undefined && errorFiles.every((f) => "missing" in f || f.modifiedAfterCompile === true);
	return {
		errorFiles,
		...(compiledAtMs !== undefined && { compiledAt: new Date(compiledAtMs).toISOString(), compiledAtSource: "editor process start (the Safe Mode compile ran shortly after it)" }),
		...(probablyFixed && { probablyFixed: true as const }),
	};
}

/**
 * Conservative Safe Mode detection from an Editor.log tail.
 *
 * Only the current editor session counts (everything after the last
 * "Unity Editor version" banner), and BOTH signals must be present: a Safe
 * Mode marker and at least one `error CS####` line. A marker alone can be an
 * old mention; CS errors alone are the ordinary "fix and recompile" case that
 * the bridge survives. Unity's own entry line (SAFE_MODE_ENTERED) needs no CS
 * errors: a startup compile the build system cancelled enters Safe Mode with
 * none, and its error goes into the evidence. A marker counts only when no script load or Safe Mode exit follows it:
 * an editor that left Safe Mode keeps the old lines in its log, and while a
 * later domain reload hides its port file it is not in Safe Mode again.
 */
export function detectSafeMode(logTail: string): { detected: boolean; evidence: string[] } {
	const lines = currentSessionLines(logTail);
	const markers: Array<{ at: number; line: string }> = [];
	const errors = new Set<string>();
	const buildErrors = new Set<string>();
	let loadedAt = -1;
	for (let i = 0; i < lines.length; i++) {
		const line = lines[i].trim();
		if (SCRIPTS_LOADED_LINE.test(line) || SAFE_MODE_EXIT.test(line)) loadedAt = i;
		else if (STACK_FRAME_LINE.test(line)) continue;
		else if (SAFE_MODE_MARKER.test(line) && !SAFE_MODE_NOT_A_MARKER.test(line)) markers.push({ at: i, line });
		else if (CS_ERROR_LINE.test(line)) errors.add(line);
		else if (BUILD_SYSTEM_ERROR.test(line)) buildErrors.add(line);
	}
	const after = markers.filter((m) => m.at > loadedAt);
	const current = new Set(after.map((m) => m.line));
	const entered = after.some((m) => SAFE_MODE_ENTERED.test(m.line));
	const detected = current.size > 0 && (errors.size > 0 || entered);
	const evidence = [...current, ...(errors.size > 0 ? errors : entered ? buildErrors : [])].slice(0, 5).map((line) => line.slice(0, 200));
	return { detected, evidence };
}

/**
 * The compile errors of an editor that runs WITHOUT its scripts (no Safe
 * Mode): 'Ignore' answered with no earlier good compile, or a refresh of that
 * state that failed again. Empty unless startup is over, the last compile
 * failed and no script load (plugin, assembly reload) came after the last
 * error — an editor that loaded the plugin from an older compile, or is
 * reloading after a good one, has its port file back within seconds.
 */
export function detectScriptlessCompileErrors(logTail: string): string[] {
	const lines = currentSessionLines(logTail);
	let loadedAt = -1;
	let lastErrorAt = -1;
	let startupDone = false;
	for (let i = 0; i < lines.length; i++) {
		const line = lines[i].trim();
		if (SCRIPTS_LOADED_LINE.test(line)) loadedAt = i;
		else if (CS_ERROR_LINE.test(line)) lastErrorAt = i;
		if (STARTUP_DONE_LINE.test(line)) startupDone = true;
	}
	return startupDone && lastErrorAt > loadedAt ? parseCompileErrors(logTail) : [];
}

/** A build-system compile failure with no CS error or script load after it (seen after 'Exit Safe Mode' with a stale Library/Bee): its error and explanation lines. */
export function detectScriptlessBuildFailure(logTail: string): string[] {
	const lines = currentSessionLines(logTail).map((line) => line.trim());
	let loadedAt = -1;
	let lastCsErrorAt = -1;
	let lastFailureAt = -1;
	let startupDone = false;
	for (let i = 0; i < lines.length; i++) {
		const line = lines[i];
		if (SCRIPTS_LOADED_LINE.test(line)) loadedAt = i;
		else if (CS_ERROR_LINE.test(line)) lastCsErrorAt = i;
		else if (BUILD_SYSTEM_ERROR.test(line)) lastFailureAt = i;
		if (STARTUP_DONE_LINE.test(line) || SAFE_MODE_EXIT.test(line)) startupDone = true;
	}
	if (!startupDone || lastFailureAt <= loadedAt || lastCsErrorAt > loadedAt) return [];
	const evidence = [lines[lastFailureAt]];
	for (let i = lastFailureAt + 1; i < lines.length && evidence.length < 4 && lines[i].length > 0 && !/^(?:\[|AssetDatabase:)/.test(lines[i]); i++) evidence.push(lines[i]);
	return evidence.map((line) => line.slice(0, 200));
}

export const BUILD_SYSTEM_FAILURE_STATUS =
	"Unity is running, but its last script compile failed inside Unity's build system (no C# errors), so the editor runs without its scripts and the unity-mcp plugin is not loaded. Waiting does not fix this.";
export const BUILD_SYSTEM_FAILURE_FIX =
	"Ask the user to make the editor recompile (Assets > Refresh, or click into it). If it fails the same way, close the editor, delete the project's Library/Bee folder (Unity rebuilds it) and open the project again.";
const NO_PORT_FILE_YET_STATUS = "Unity is running but the bridge is not connected yet. Unity may still be loading or importing assets (no unity-mcp port file found yet).";

// ─── Discovery access / loopback ──────────────────────────────

const DISCOVERY_ACCESS_FIX =
	"A unity-mcp port file exists but this process cannot read it (EACCES/EPERM: owner-only ACL, or a sandboxed shell running as another account). Do NOT disable the sandbox. Run the MCP server outside the sandboxed shell, or pass the project explicitly (UNITY_PROJECT_PATH) and let the host's MCP process own the connection.";

export interface DiscoveryAccessCheck {
	name: "discovery-access";
	status: "ok" | "fail" | "info";
	detail: string;
	fix?: string;
}

/**
 * Turns a port-file scan into a doctor check that tells "nobody wrote a port
 * file" apart from "a port file is there and we are not allowed to read it".
 * The second is what a sandboxed shell running as another account looks
 * like — and the fix is never to wait longer.
 *
 * Port files are readable by their own account only, so in a temp folder
 * shared between accounts another user's file is unreadable too (on Windows
 * an access error; on macOS and Linux a file skipped unread, `foreignOwned`).
 * That fails the check only when nothing was readable, or when the file is
 * this project's own port file (`ownPortFile`), or the temp folder itself.
 */
export function classifyDiscoveryAccess(input: {
	unityRunning: boolean;
	candidates: number;
	accessError?: { path: string; code: string };
	accessErrors?: Array<{ path: string; code: string }>;
	foreignOwned?: Array<{ path: string; uid: number }>;
	processUid?: number;
	ownPortFile?: string;
}): DiscoveryAccessCheck {
	const errors = input.accessErrors?.length ? input.accessErrors : input.accessError ? [input.accessError] : [];
	const foreign = input.foreignOwned ?? [];
	const isPortFile = (file: string) => /^unity-mcp(\.[0-9a-f]{8})?\.port$/.test(path.basename(file));
	const isOwn = (file: string) => !!input.ownPortFile && path.resolve(file).toLowerCase() === path.resolve(input.ownPortFile).toLowerCase();
	const ownForeign = foreign.find((entry) => isOwn(entry.path));
	if (ownForeign || (input.unityRunning && input.candidates === 0 && foreign.length > 0)) {
		const entry = ownForeign ?? foreign[0];
		return {
			name: "discovery-access",
			status: "fail",
			detail: `${entry.path} belongs to uid ${entry.uid}, but this process runs as uid ${input.processUid ?? "unknown"}, so it cannot read the port file.`,
			fix: DISCOVERY_ACCESS_FIX,
		};
	}
	const own = errors.find((error) => isOwn(error.path));
	const folder = errors.find((error) => !isPortFile(error.path));
	if (errors.length > 0 && !own && !folder && input.candidates > 0) {
		return {
			name: "discovery-access",
			status: "info",
			detail: `${input.candidates} fresh port file(s) readable in ${os.tmpdir()}; ${errors.length} other port file(s) could not be read (${errors[0].code} ${errors[0].path}). ` +
				"Port files are readable by their own account only, so these most likely belong to another account's editor.",
		};
	}
	const accessError = own ?? folder ?? errors[0];
	if (accessError) {
		return {
			name: "discovery-access",
			status: "fail",
			detail: `${accessError.code} reading ${accessError.path}` +
				`${input.candidates > 0 ? ` (${input.candidates} other port file(s) were readable)` : ""}.`,
			fix: DISCOVERY_ACCESS_FIX,
		};
	}
	if (!input.unityRunning) {
		return { name: "discovery-access", status: "info", detail: "Unity is not running, so port-file discovery was not exercised." };
	}
	if (input.candidates > 0) {
		const skipped = foreign.length > 0 ? ` ${foreign.length} port file(s) of other accounts were skipped.` : "";
		return { name: "discovery-access", status: "ok", detail: `Port-file discovery works: ${input.candidates} fresh port file(s) readable in ${os.tmpdir()}.${skipped}` };
	}
	return {
		name: "discovery-access",
		status: "info",
		detail: `No unity-mcp port file in ${os.tmpdir()} and no permission errors — the plugin has not written one (package not installed/compiled, editor still loading, or Safe Mode); this is not a sandbox problem.`,
	};
}

export type LoopbackProbeResult = "open" | "refused" | "timeout";

/** Opens a loopback socket; the returned handle must be destroyable so the probe never leaks a socket. */
export type LoopbackConnector = (
	port: number,
	onOpen: () => void,
	onError: (err: NodeJS.ErrnoException) => void,
) => { destroy(): void };

const defaultLoopbackConnector: LoopbackConnector = (port, onOpen, onError) => {
	const socket = net.connect({ host: "127.0.0.1", port });
	socket.once("connect", onOpen);
	socket.once("error", onError);
	return socket;
};

/**
 * Raw TCP reachability of the plugin's listener, independent of the bridge's
 * own state machine. Tells a sandbox that blocks loopback (macOS) or a dead
 * plugin server apart from a handshake that is merely slow.
 */
export function probeLoopback(
	port: number,
	timeoutMs = 2_000,
	connect: LoopbackConnector = defaultLoopbackConnector,
): Promise<LoopbackProbeResult> {
	return new Promise((resolve) => {
		let settled = false;
		let handle: { destroy(): void } | undefined;
		const finish = (result: LoopbackProbeResult) => {
			if (settled) return;
			settled = true;
			clearTimeout(timer);
			try {
				handle?.destroy();
			} catch {
				// already gone
			}
			resolve(result);
		};
		const timer = setTimeout(() => finish("timeout"), timeoutMs);
		try {
			handle = connect(
				port,
				() => finish("open"),
				(err) => finish(err?.code === "ETIMEDOUT" ? "timeout" : "refused"),
			);
		} catch {
			finish("refused");
		}
	});
}

function isAccessibleUnityProject(projectPath: string | undefined): projectPath is string {
	if (!projectPath) return false;
	try {
		return fs.statSync(projectPath).isDirectory() &&
			fs.statSync(path.join(projectPath, "Assets")).isDirectory() &&
			fs.statSync(path.join(projectPath, "ProjectSettings")).isDirectory();
	} catch {
		return false;
	}
}

/**
 * unity_get_status' detectedProjectPath: the connected editor's project, the
 * configured one, the sole running editor's -projectPath, then the log's
 * session header (the tail's last one, else the head / 6.6 redirect stub,
 * since a long session's 4 MB tail no longer holds the header). Every
 * candidate must be a real Unity project folder; otherwise null.
 */
export function selectDetectedProjectPath(
	editorLog: string,
	configuredProject: string | undefined,
	connectedPort: number | null,
	portFiles: readonly PortFileInfo[],
	more: { soleEditorProject?: string | null; logHeadProject?: string | null } = {},
): string | null {
	const activePortProject = portFiles.find((candidate) =>
		candidate.port === connectedPort && isAccessibleUnityProject(candidate.project),
	)?.project;
	if (activePortProject) return activePortProject;
	if (isAccessibleUnityProject(configuredProject)) return configuredProject;
	return [more.soleEditorProject, detectProjectPathFromLog(editorLog), more.logHeadProject].find(isDetectableProject) ?? null;
}

// ─── Unity Editor launcher ────────────────────────────────────

async function focusEditor(args: JsonObject): Promise<unknown> {
	const processId = getOptionalPositiveIntegerArg(args, "processId");
	const projectPathInput = getOptionalStringArg(args, "projectPath");
	const projectPath = projectPathInput ? path.resolve(projectPathInput) : undefined;

	if (process.platform !== "win32") {
		return {
			focused: false,
			platform: process.platform,
			message: "unity_focus_editor currently supports Windows only.",
		};
	}

	return focusEditorWindows({ processId, projectPath });
}

/** Read the editor version a project was last opened with (e.g. "6000.5.2f1"). */
function readProjectEditorVersion(projectPath: string): string | null {
	try {
		const raw = fs.readFileSync(path.join(projectPath, "ProjectSettings", "ProjectVersion.txt"), "utf8");
		const match = raw.match(/^m_EditorVersion:\s*(\S+)/m);
		return match ? match[1] : null;
	} catch {
		return null;
	}
}

/** Default Unity Hub editor install roots per platform. */
function unityHubEditorRoots(): string[] {
	if (process.platform === "win32") {
		const roots = [
			path.join(process.env.ProgramFiles ?? "C:\\Program Files", "Unity", "Hub", "Editor"),
		];
		if (process.env["ProgramFiles(x86)"]) {
			roots.push(path.join(process.env["ProgramFiles(x86)"]!, "Unity", "Hub", "Editor"));
		}
		return roots;
	}
	if (process.platform === "darwin") {
		return ["/Applications/Unity/Hub/Editor"];
	}
	return [path.join(os.homedir(), "Unity", "Hub", "Editor")];
}

/** Relative path from a Hub editor version dir to the executable. */
function editorExecutableRelPath(): string {
	if (process.platform === "win32") return path.join("Editor", "Unity.exe");
	if (process.platform === "darwin") return path.join("Unity.app", "Contents", "MacOS", "Unity");
	return path.join("Editor", "Unity");
}

/**
 * Resolve the Unity editor executable for a project.
 * Priority: UNITY_EDITOR_PATH env var → Hub install matching the project's
 * editor version → any installed Hub editor (newest first).
 */
function resolveUnityEditorPath(projectPath: string): { editorPath: string | null; version: string | null; exactMatch: boolean } {
	const envPath = process.env.UNITY_EDITOR_PATH;
	if (envPath && fs.existsSync(envPath)) {
		return { editorPath: envPath, version: null, exactMatch: true };
	}

	const wantedVersion = readProjectEditorVersion(projectPath);
	const relExe = editorExecutableRelPath();
	const installed: { version: string; exe: string }[] = [];

	for (const root of unityHubEditorRoots()) {
		let entries: string[] = [];
		try { entries = fs.readdirSync(root); } catch { continue; }
		for (const version of entries) {
			const exe = path.join(root, version, relExe);
			if (fs.existsSync(exe)) installed.push({ version, exe });
		}
	}

	if (wantedVersion) {
		const exact = installed.find((i) => i.version === wantedVersion);
		if (exact) return { editorPath: exact.exe, version: exact.version, exactMatch: true };
	}

	// Fallback: newest installed editor (lexicographic sort works reasonably
	// for Unity's versioning within the same era; better than failing).
	installed.sort((a, b) => b.version.localeCompare(a.version, undefined, { numeric: true }));
	if (installed.length > 0) {
		return { editorPath: installed[0].exe, version: installed[0].version, exactMatch: false };
	}

	return { editorPath: null, version: wantedVersion, exactMatch: false };
}

/**
 * Decide whether a SPECIFIC project is already open in some editor.
 *
 * Two independent signals, because neither alone is sufficient:
 *  - a fresh port file naming the project (definitive, but only exists when the
 *    unity-mcp package is installed and compiled in that project);
 *  - Temp/UnityLockfile inside the project (works without the plugin, but can
 *    be left behind by a crashed editor, so it is only trusted when the
 *    caller has evidence that THIS project's process is alive).
 *
 * Returns a human-readable reason when the project looks open, else null.
 */
export function describeProjectOpenState(
	projectPath: string,
	portFiles: readonly PortFileInfo[] = scanPortFiles(),
	projectRunning: boolean = false,
	lockfileExists: (p: string) => boolean = (p) => fs.existsSync(p),
	platform: NodeJS.Platform = process.platform,
): string | null {
	const normalize=(p:string)=>{const resolved=path.resolve(p).replace(/[\\/]+$/g,"");return platform==="win32"?resolved.toLowerCase():resolved;};
	const wanted = normalize(projectPath);
	// The same folder through a junction, subst drive or 8.3 name is open too.
	const sameFolder = (p: string) => {
		try {
			return normalize(fs.realpathSync.native(p)) === normalize(fs.realpathSync.native(projectPath));
		} catch {
			return false;
		}
	};
	const match = portFiles.find((f) => f.project && (normalize(f.project) === wanted || sameFolder(f.project)));
	if (match) {
		return `Project is already open in Unity (port ${match.port}). Use unity_get_status to check the connection state.`;
	}
	if (projectRunning && lockfileExists(path.join(projectPath, "Temp", "UnityLockfile"))) {
		return "Project appears to be already open in Unity (Temp/UnityLockfile present), but its editor is not advertising a unity-mcp port file. " +
			"Install/compile the unity-mcp package in that project, or close it and retry.";
	}
	return null;
}

/** unity_open_project's mode: a plain open, or the Safe Mode way out. */
export function openProjectMode(args: JsonObject): "open" | RecoveryMode {
	if (args.refresh === true && args.restart === true) throw new Error("Pass refresh:true or restart:true, not both.");
	const mode = args.refresh === true ? "refresh" : args.restart === true ? "restart" : "open";
	if (args.maxClients !== undefined) {
		if (mode !== "open") throw new Error("maxClients applies only when opening a project.");
		if (typeof args.maxClients !== "number" || !Number.isInteger(args.maxClients) || args.maxClients < 1 || args.maxClients > 64)
			throw new Error("maxClients must be an integer from 1 to 64.");
	}
	if (mode === "open" && args.confirm !== undefined) throw new Error("confirm only applies to refresh:true / restart:true.");
	return mode;
}

/** Calls in flight per project: the same request joins, a different one is refused (never answered with another's result). */
const projectLaunches = new Map<string, { mode: "open" | RecoveryMode; maxClients?: unknown; promise: Promise<unknown> }>();
async function openProject(args: JsonObject): Promise<unknown> {
	const selected = resolveOpenProjectPath(args);
	const mode = openProjectMode(args);
	const key = process.platform === "win32" ? selected.toLowerCase() : selected;
	const pending = projectLaunches.get(key);
	if (pending) {
		if (pending.mode === mode && pending.maxClients === args.maxClients) return pending.promise;
		throw new LocalToolError("PROJECT_OPERATION_PENDING", `A unity_open_project ${pending.mode === "open" ? "launch" : `${pending.mode}:true`} for ${selected} is still running; call again when it has returned.`, { projectPath: selected, pending: pending.mode }, { retryable: true });
	}
	const promise = mode === "open" ? openProjectOnce({ ...args, projectPath: selected }) : recoverEditor(mode, { ...args, projectPath: selected });
	projectLaunches.set(key, { mode, maxClients: args.maxClients, promise });
	try { return await promise; } finally { projectLaunches.delete(key); }
}

export interface SpawnEditorDeps {
	spawn: typeof child_process.spawn;
	hubRunning(): Promise<boolean>;
	environment(): Promise<NodeJS.ProcessEnv>;
	record(entry: LaunchRecord): void;
	now(): number;
	platform?: NodeJS.Platform;
	/** macOS: runs /usr/bin/open with these arguments; rejects with its error output. */
	openApp?(args: string[]): Promise<void>;
	/** macOS: `ps -axww -o pid=,ppid=,args=` output. */
	macProcesses?(): Promise<string>;
	sleep?(ms: number): Promise<void>;
}

const MAC_OPEN_FIND_MS = 10_000;

const defaultSpawnEditorDeps: SpawnEditorDeps = {
	spawn: child_process.spawn,
	hubRunning: () => isUnityHubRunning(),
	environment: () => unityLaunchEnvironment(),
	record: (entry) => recordLaunch(entry),
	now: () => Date.now(),
	openApp: async (args) => {
		const env = await unityLaunchEnvironment();
		await new Promise<void>((resolve, reject) => child_process.execFile("/usr/bin/open", args, { timeout: 30_000, env }, (error, _stdout, stderr) =>
			error ? reject(new Error(String(stderr).trim() || error.message)) : resolve()));
	},
	macProcesses: () => new Promise<string>((resolve) => child_process.execFile("ps", ["-axww", "-o", "pid=,ppid=,args="], { timeout: 10_000, maxBuffer: 16 * 1024 * 1024 }, (_error, stdout) => resolve(String(stdout ?? "")))),
	sleep: (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
};

/**
 * Spawns a detached editor. recordAsOwn writes it to the launch ledger — that
 * is what makes it "the agent's own editor" for a later refresh / restart.
 */
export async function spawnEditor(editorPath: string, projectPath: string, options: LaunchOptions, deps: SpawnEditorDeps = defaultSpawnEditorDeps): Promise<{ pid: number; spawnedAtMs: number; signedInViaHub: boolean }> {
	// Through Hub's sign-in when Hub runs: an editor started bare has no Unity
	// account (no Asset Store library, no account button to sign in with).
	const useHub = options.useHub === false ? false : await deps.hubRunning();
	const env = await deps.environment();
	// Right before the spawn: the ledger matches the OS process start against it.
	const spawnedAtMs = deps.now();
	const launchId = newEditorLaunchId();
	const launchArgs = [...editorLaunchArgs(projectPath, useHub), ...(options.extraArgs ?? [])];
	const bundle = (deps.platform ?? process.platform) === "darwin" ? macAppBundle(editorPath) : null;
	if (bundle && deps.openApp && deps.macProcesses) {
		const pid = await openMacEditor(bundle, editorPath, launchArgs, { ...env, [EDITOR_LAUNCH_ID_ENV]: launchId }, deps);
		observeEditorLaunch(launchId, pid, projectPath, editorPath);
		invalidateProcessCache();
		if (options.recordAsOwn) deps.record({ pid, spawnedAtMs, projectPath, editorPath, ...(options.useHub === false && { useHub: false as const }) });
		return { pid, spawnedAtMs, signedInViaHub: useHub };
	}
	const child = deps.spawn(
		editorPath,
		launchArgs,
		{ detached: true, stdio: "ignore", windowsHide:true, env: { ...env, [EDITOR_LAUNCH_ID_ENV]: launchId } },
	);
	observeEditorChild(launchId, child, projectPath, editorPath);
	// Without a handler, a spawn failure (ENOENT etc.) emits an unhandled
	// 'error' event and crashes the whole MCP server process.
	const spawnError: Promise<string | null> = new Promise((resolve) => {
		child.once("error", (err) => resolve(err.message));
		child.once("spawn", () => resolve(null));
	});
	child.unref();

	const errorMessage = await spawnError;
	if (errorMessage || child.pid === undefined) {
		throw new Error(`Failed to launch Unity (${editorPath}): ${errorMessage ?? "no process id"}`);
	}
	// A cached listing from before the launch would report the new editor absent.
	invalidateProcessCache();
	if (options.recordAsOwn) deps.record({ pid: child.pid, spawnedAtMs, projectPath, editorPath, ...(options.useHub === false && { useHub: false as const }) });
	return { pid: child.pid, spawnedAtMs, signedInViaHub: useHub };
}

/**
 * macOS: starts the editor through LaunchServices (open -n) instead of as this server's child, so macOS holds the
 * editor responsible for itself and Unity's own Accessibility grant applies, not the MCP host's. open does not
 * report the pid: it is the new launchd-parented process running exactly these arguments.
 */
async function openMacEditor(bundle: string, editorPath: string, launchArgs: string[], env: NodeJS.ProcessEnv, deps: SpawnEditorDeps): Promise<number> {
	const before = new Set(Array.from((await deps.macProcesses!()).matchAll(/^\s*(\d+)\s/gm), (m) => Number(m[1])));
	try {
		await deps.openApp!(macOpenArgs(bundle, launchArgs, env));
	} catch (error) {
		throw new Error(`Failed to launch Unity (${bundle}) with open: ${error instanceof Error ? error.message : String(error)}`);
	}
	const sleep = deps.sleep ?? ((ms: number) => new Promise((resolve) => setTimeout(resolve, ms)));
	for (let waited = 0; ; waited += 250) {
		const pid = findOpenedMacEditor(await deps.macProcesses!(), editorPath, launchArgs, before);
		if (pid !== null) return pid;
		if (waited >= MAC_OPEN_FIND_MS) break;
		await sleep(250);
	}
	throw new Error(`open started Unity (${bundle}), but no editor process with these arguments appeared within ${MAC_OPEN_FIND_MS / 1000} s; check unity_get_status before launching again.`);
}

/** The tail of a log from an offset (from 0 when it shrank: rotated), capped like readEditorLogTail. */
function readLogFrom(file: string, fromOffset?: number): { size: number; text: string } {
	let fd: number | undefined;
	try {
		fd = fs.openSync(file, "r");
		const size = fs.fstatSync(fd).size;
		const from = fromOffset === undefined ? 0 : fromOffset > size ? 0 : fromOffset;
		const start = Math.max(from, size - EDITOR_LOG_TAIL_BYTES);
		const buffer = Buffer.allocUnsafe(size - start);
		const read = fs.readSync(fd, buffer, 0, buffer.length, start);
		return { size, text: buffer.toString("utf8", 0, read) };
	} catch {
		return { size: 0, text: "" };
	} finally {
		if (fd !== undefined) fs.closeSync(fd);
	}
}

const recoveryDeps: RecoveryDeps = {
	listProcesses: () => listUnityProcesses(),
	portFile: (projectPath) => scanPortFiles().find((f) => f.project !== undefined && sameProjectFolder(f.project, projectPath)),
	logPath: (projectPath, pid, processes) => chooseEditorLog({ processes: processes.map(parseEditorProcess), scope: { projectPath, pid }, defaultPath: getEditorLogPath(), probe: probeLogFile }).path,
	readLog: readLogFrom,
	logSize: (file) => {
		try {
			return fs.statSync(file).size;
		} catch {
			return 0;
		}
	},
	safeMode: detectSafeMode,
	scriptlessErrors: detectScriptlessCompileErrors,
	compileErrors: parseCompileErrors,
	dialogs: async (pid) => (await scanHostState({ processId: pid })).dialogs,
	pressButton: (dialog, buttonIndex) => executeStartupDialog({ action: "answer", processId: dialog.processId, expected: dialog, buttonIndex, checkDefault: false }),
	handoff: (pid, projectName, logPath) => runEditorWindowOp("handoff", { processId: pid, projectName, logPath }),
	close: (pid, projectName) => runEditorWindowOp("close", { processId: pid, projectName }),
	alive: (pid) => {
		try {
			process.kill(pid, 0);
			return true;
		} catch (error) {
			return (error as NodeJS.ErrnoException).code === "EPERM";
		}
	},
	wake: (pid) => wakeEditorProcess(pid),
	resolveEditorPath: (projectPath) => resolveUnityEditorPath(projectPath).editorPath,
	launch: (editorPath, projectPath, options) => spawnEditor(editorPath, projectPath, options),
	ledger: { read: () => readLaunchLedger() },
	now: () => Date.now(),
	sleep: (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
};

async function recoverEditor(mode: RecoveryMode, args: JsonObject): Promise<unknown> {
	if (process.platform !== "win32") {
		throw new Error(`${mode}:true is Windows-only for now: on this platform ask the user to click 'Exit Safe Mode' in the editor, or close it and open the project again (unity_open_project).`);
	}
	const waitMs = args.waitMs === undefined ? DEFAULT_RECOVERY_WAIT_MS : args.waitMs === 0 ? 0 : getOptionalPositiveIntegerArg(args, "waitMs") ?? 0;
	return recoverFromSafeMode(mode, {
		projectPath: String(args.projectPath),
		confirm: args.confirm === true,
		waitMs: Math.min(waitMs, 600_000),
		...(args.useHub === false && { useHub: false }),
	}, recoveryDeps);
}

async function openProjectOnce(args: JsonObject): Promise<unknown> {
	const projectPath = String(args.projectPath);
	if (!fs.existsSync(projectPath)) {
		throw new Error(`Project path does not exist: ${projectPath}`);
	}
	// A loading editor may have neither a port file nor UnityLockfile yet.
	// Inspect fresh command lines rather than launching a duplicate process.
	const existing=projectProcess(projectPath,(await listUnityProcesses()).map(parseEditorProcess));
	if(existing)return {projectPath,processId:existing.pid,launched:false,message:"This project's Unity process is already running (possibly still starting). Use unity_manage_dialog with this processId to inspect startup errors."};
	// Unity supports several editors side by side, and the plugin writes one
	// port file per project — so "some Unity is running" must NOT block opening
	// a different project. Only skip the launch when THIS project is already up.
	const openState = describeProjectOpenState(projectPath);
	if (openState) {
		return { projectPath, launched: false, message: openState };
	}

	const resolved = resolveUnityEditorPath(projectPath);
	if (!resolved.editorPath) {
		throw new Error(
			`Could not find a Unity editor installation${resolved.version ? ` for version ${resolved.version}` : ""}. ` +
			"Install it via Unity Hub or set the UNITY_EDITOR_PATH environment variable to the Unity executable.",
		);
	}

	const { pid, signedInViaHub: useHub } = await spawnEditor(resolved.editorPath, projectPath, {
		...(args.useHub === false && { useHub: false }),
		...(args.maxClients !== undefined && { extraArgs: ["-unityMcpMaxClients", String(args.maxClients)] }),
		recordAsOwn: true,
	});

	const versionNote = resolved.exactMatch
		? ""
		: resolved.version
			? ` Note: launched editor ${resolved.version}, which does not exactly match the project's requested version.`
			: "";

	return {
		projectPath,
		editorPath: resolved.editorPath,
		launched: true,
		processId: pid,
		signedInViaHub: useHub,
		message: `Unity launch requested. It takes a while to start and import assets. The MCP bridge will auto-connect once Unity is ready. Use unity_get_status to check progress.${versionNote}` +
			(useHub
				? " Started through Unity Hub's sign-in, so the editor uses the account Hub is signed in with."
				: args.useHub === false
					? " Started without Unity Hub (useHub:false): the editor has no Unity account."
					: " Unity Hub is not running, so the editor starts without a Unity account (Asset Store library and cloud services need one). If they are needed, ask the user to start Unity Hub signed in, then close this editor and open the project again."),
	};
}

/** Scan the Unity Hub install roots for installed editors. */
function scanInstalledEditors(): Array<{ version: string; path: string }> {
	const relExe = editorExecutableRelPath();
	const installed: Array<{ version: string; path: string }> = [];
	for (const root of unityHubEditorRoots()) {
		let entries: string[] = [];
		try { entries = fs.readdirSync(root); } catch { continue; }
		for (const version of entries) {
			const exe = path.join(root, version, relExe);
			if (fs.existsSync(exe)) installed.push({ version, path: exe });
		}
	}
	installed.sort((a, b) => b.version.localeCompare(a.version, undefined, { numeric: true }));
	return installed;
}

/**
 * List installed Unity editors. Prefers the official Unity CLI
 * (`unity editors --format json`) when present, falling back to a Unity Hub
 * directory scan.
 */
async function listEditors(): Promise<unknown> {
	const cliPath = findUnityCli();
	const cliEditors = await listEditorsViaCli();
	if (cliEditors) {
		return { source: "unity-cli", cliPath, editors: cliEditors };
	}

	const hubEditors = scanInstalledEditors();
	return {
		source: "hub-scan",
		...(cliPath ? { cliPath, cliNote: "Unity CLI present but 'unity editors --format json' failed; fell back to Hub scan." } : {}),
		editors: hubEditors,
		...(hubEditors.length === 0 && {
			hint: "No editors found. Install one via Unity Hub, or with the Unity CLI: unity install <version> --accept-eula --yes",
		}),
	};
}

/**
 * Run an arbitrary official Unity CLI command (`unity <args…>`).
 * Errors → stderr, results → stdout, exit codes: 0 ok, 1 error, 130 cancelled.
 */
async function unityCli(args: JsonObject): Promise<unknown> {
	const rawArgs = args.args;
	if (!Array.isArray(rawArgs) || rawArgs.length === 0 || !rawArgs.every((a) => typeof a === "string")) {
		throw new Error("args must be a non-empty array of strings, e.g. [\"editors\", \"--format\", \"json\"]");
	}
	const timeoutMs = getOptionalPositiveIntegerArg(args, "timeoutMs") ?? 60_000;
	const result = await runUnityCli(rawArgs as string[], timeoutMs);
	return {
		command: `unity ${(rawArgs as string[]).join(" ")}`,
		exitCode: result.exitCode,
		...(result.timedOut && { timedOut: true }),
		...(result.json !== undefined ? { json: result.json } : { stdout: result.stdout.slice(0, 100_000) }),
		...(result.stderr.trim().length > 0 && { stderr: result.stderr.slice(0, 20_000) }),
	};
}

// ─── Player bridge (development builds) ───────────────────────

/** Invoke a command on a running dev player (selection by pid / playerId / product). */
async function playerCommand(args: JsonObject): Promise<unknown> {
	return runPlayerCommand({
		resultPath: args.resultPath,
		discoveryDirectories: args.discoveryDirectories,
		command: getRequiredStringArg(args, "command"),
		params: isRecord(args.params) ? args.params : {},
		product: getOptionalStringArg(args, "product"),
		pid: getOptionalPositiveIntegerArg(args, "pid"),
		playerId: getOptionalStringArg(args, "playerId"),
		timeoutMs: getOptionalPositiveIntegerArg(args, "timeoutMs"),
	});
}

// ─── Doctor ─────────────────────────────────────────────────

export interface DoctorCheck {
	name: string;
	status: "ok" | "warn" | "fail" | "info";
	detail: string;
	fix?: string;
}

/** The doctor's editor-state check for a blocked editor: "answer it" only when the dialog can be answered. */
export function blockedDoctorCheck(blocked: { blocked?: string } & BlockedDialogFacts, editorState: string | undefined): DoctorCheck {
	const fix = blocked.securityPrompt === true || blocked.blockedAnswerable === false
		? blockedDialogAdvice(blocked)
		: `${blockedDialogAdvice(blocked)} Or dismiss it in the Unity Editor.`;
	return { name: "editor-state", status: "fail", detail: `Editor main thread is blocked (state ${editorState ?? EDITOR_STATES.blockedByDialog}): ${blocked.blocked ?? ""}`, fix };
}

/**
 * unity_doctor — active end-to-end diagnosis of the local environment,
 * inspired by `unity doctor` from the official Unity CLI. Each check reports
 * ok/warn/fail plus a concrete remediation hint.
 */
/** The unity-process doctor check from a presence probe: Hub's helper and import workers are not editors. */
export function unityProcessCheck(presence: UnityPresence): DoctorCheck {
	if (presence.state === "running") {
		return { name: "unity-process", status: "ok", detail: `A Unity Editor process is running (pid ${presence.editors.map((e) => `${e.pid}${e.project ? ` ${e.project}` : ""}`).join(", ")}).` };
	}
	if (presence.state === "unknown") {
		return { name: "unity-process", status: "warn", detail: `Unity.exe is running but whether it is an editor could not be checked (${presence.reason ?? "process listing unavailable"}); treated as running.` };
	}
	const nonEditors = [
		...(presence.helpers.length > 0 ? [`Unity Hub's helper (unity.exe serve, pid ${presence.helpers.map((h) => h.pid).join(", ")})`] : []),
		...(presence.workers.length > 0 ? [`orphaned import worker(s) (pid ${presence.workers.join(", ")})`] : []),
	];
	return {
		name: "unity-process",
		status: "fail",
		detail: nonEditors.length > 0 ? `No Unity Editor process is running — only ${nonEditors.join(" and ")}, which ${nonEditors.length === 1 && presence.workers.length === 0 ? "is" : "are"} not an editor.` : "No Unity Editor process is running.",
		fix: "Launch the project with unity_open_project.",
	};
}

/** How a project installs the Unity package, as the doctor's package checks read it. */
export interface ProjectPackageInstall {
	source: PackageSource | null;
	/** The manifest's entry for the package, or null. */
	reference: string | null;
	projectPath: string;
	/** The embedded copy's version (source "embedded"), else null. */
	embeddedVersion: string | null;
}

function readProjectPackageInstall(project: ProjectContext, packageInfo: PackageInfo): ProjectPackageInstall {
	const manifest = readJsonFile(project.manifestPath);
	const dependencies = isRecord(manifest.dependencies) ? manifest.dependencies : {};
	const reference = typeof dependencies[packageInfo.name] === "string" ? dependencies[packageInfo.name] as string : null;
	const source = classifyPackageSource(project.packagesDir, packageInfo.name, reference, computePackageReference(project.packagesDir, packageInfo.packageDir));
	return {
		source,
		reference,
		projectPath: project.projectPath,
		embeddedVersion: source === "embedded" ? readEmbeddedPackageVersion(project.packagesDir, packageInfo.name) : null,
	};
}

/** readProjectPackageInstall for a project folder, or null when it is not a readable Unity project. */
function projectPackageInstallAt(projectPath: string, packageInfo: PackageInfo): ProjectPackageInstall | null {
	try {
		return readProjectPackageInstall(resolveProjectContext(projectPath), packageInfo);
	} catch {
		return null;
	}
}

/**
 * The editor whose Unity package version the doctor compares, with its
 * project: the connected editor (its welcome, else its port file), else the
 * port file of the editor this server is scoped to. Version and project
 * always come from the same editor.
 */
function reportingEditor(
	bridge: UnityBridge,
	portFiles: readonly PortFileInfo[],
	scopedFile: PortFileInfo | undefined,
): { version: string | null; project: string | null; verified: boolean } | null {
	const connected = bridge.isConnected ? bridge.connectedEditor : null;
	if (connected) {
		const project = connected.project;
		const file = project ? portFiles.find((f) => f.project && sameProjectFolder(f.project, project) &&
			f.port === connected.port && (connected.pid === null || f.pid === connected.pid)) : undefined;
		return { version: connected.pluginVersion ?? file?.pluginVersion ?? null, project,
			verified: connected.projectConfirmedByWelcome && !!connected.pluginVersion };
	}
	return scopedFile ? { version: scopedFile.pluginVersion ?? null, project: scopedFile.project ?? null, verified: false } : null;
}

/**
 * The plugin-version doctor check: a warning when the editor reports another
 * version of the Unity package than this server bundles, with a fix for the
 * way the editor's project installs it (`install`, null when that is not
 * known). Null when the versions agree or either is unknown.
 */
export function pluginVersionCheck(input: {
	packageName: string;
	editorVersion: string | null | undefined;
	bundledVersion: string | null;
	/** The project of the editor that reported editorVersion, when known. */
	editorProject?: string | null;
	/** How that project installs the package, or null when it is not known. */
	install: ProjectPackageInstall | null;
	verified?: boolean;
}): DoctorCheck | null {
	const editorVersion = input.editorVersion?.trim();
	const bundled = input.bundledVersion?.trim();
	if (!editorVersion || !bundled || editorVersion === bundled) return null;
	const install = input.install;
	const source = install?.source ?? null;
	const projectPath = install?.projectPath ?? input.editorProject ?? null;
	const project = projectPath ? `projectPath=${projectPath}` : "the editor's projectPath";
	// The project already asks for the bundled version: Unity has not resolved or imported it yet.
	const git = source === "github" && install?.reference ? parseUnityPackageGitUrl(install.reference) : null;
	const asksForBundled = (git !== null && git.revision === releaseTag(bundled))
		|| (source === "registry" && install?.reference?.trim() === bundled)
		|| (source === "embedded" && install?.embeddedVersion?.trim() === bundled);
	const reload = "Focus the editor or run manage_editor refresh_assets so Unity resolves Packages/manifest.json and imports the package again, or restart the editor.";
	let fix: string;
	if (asksForBundled) {
		fix = source === "embedded"
			? `The embedded copy under Packages/${input.packageName} is already ${bundled}, but the editor has not imported it yet. ${reload}`
			: `Packages/manifest.json already asks for ${bundled} (${install?.reference}), but Unity has not resolved it yet. ${reload}`;
	} else {
		switch (source) {
			case "embedded":
				fix = `Run unity_install_package with ${project} and updateEmbedded=true (force=true to replace a newer copy).`;
				break;
			case "github":
				fix = `Run unity_install_package with ${project} and source:"github" to pin the package to ${githubPackageReference(bundled)}, or change the #tag of the git URL in Packages/manifest.json to #${releaseTag(bundled)}. Unity fetches that release when it resolves packages again.`;
				break;
			case "local":
				fix = "The project references this server's unity-plugin folder, so the editor has not imported the files on disk yet: run manage_editor refresh_assets, or restart the editor.";
				break;
			case "registry":
				fix = `Packages/manifest.json pins ${install?.reference ?? "a version"} from a package registry. Change the pin to ${bundled} once the registry has it, or run the server release that matches ${editorVersion}.`;
				break;
			default:
				fix = `Run unity_install_package with ${project} so the project uses the package this server bundles.`;
		}
	}
	// A newer package in the editor points at the server, unless the editor loads this
	// server's own folder (local) or the project already asks for the bundled version.
	if (compareVersions(editorVersion, bundled) > 0 && source !== "registry" && source !== "local" && !asksForBundled) {
		fix += " Or update this server: the editor runs a newer package than it bundles.";
	}
	const location = input.editorProject ? ` for ${input.editorProject}` : "";
	const versionSource = input.verified === false ? `An unverified record for the editor${location} reports` : `The editor${location} runs`;
	return {
		name: "plugin-version",
		status: "warn",
		detail: `${versionSource} ${input.packageName} ${editorVersion}; this server bundles ${bundled}. Tools added or changed in between may be missing or behave differently.`,
		fix: input.verified === false ? `Check the connected Editor's version before applying this fix for ${editorVersion}. ${fix}` : fix,
	};
}

/**
 * This server process against the files in its folder now (server-build.ts),
 * and whether Claude Code replaced the plugin version folder it runs from.
 */
export function serverProcessReport(build: RunningBuild): ServerProcessReport {
	const own = claudePluginCacheVersionFolder(build.root);
	const replacedPluginFolder = own !== null && fs.existsSync(path.join(own, CLAUDE_PLUGIN_ORPHANED_MARKER)) ? own : null;
	return describeServerProcess(build, { replacedPluginFolder });
}

/** The sentence unity_get_status adds to status when this process should be restarted. */
function restartStatusLine(report: ServerProcessReport): string {
	if (report.runsFilesOnDisk) {
		return "This MCP server runs a version of the unity-mcp Claude Code plugin that an update replaced: restart Claude Code to load the new one (serverProcess).";
	}
	const versions = report.onDisk.version !== report.version
		? ` (unity-mcp ${report.version ?? "unknown"} loaded, ${report.onDisk.version ?? "unknown"} on disk)`
		: "";
	return `This MCP server still runs the code it loaded at start, not the files on disk now${versions}: restart the MCP host to load them (serverProcess).`;
}

/**
 * unity_get_status with serverProcess, placed after the Unity package fields
 * read from disk; status says when a restart is needed. Without a build (the
 * CLI) the result is unchanged.
 */
async function withServerProcess(status: Promise<unknown>, build: RunningBuild | null): Promise<unknown> {
	const result = await status;
	if (build === null || !isRecord(result)) return result;
	const report = serverProcessReport(build);
	const entries = Object.entries(result);
	const after = entries.findIndex(([key]) => key === "unityPackagePath");
	entries.splice(after < 0 ? entries.length : after + 1, 0, ["serverProcess", report]);
	const placed: JsonObject = Object.fromEntries(entries);
	if (report.restartNeeded) placed.status = `${typeof placed.status === "string" ? `${placed.status} ` : ""}${restartStatusLine(report)}`;
	return placed;
}

/** Keep all warnings and unknown fields. Only elide routine detail and exact duplicates. */
export function compactStatus(result: unknown): unknown {
	if (!isRecord(result) || result.bridgeConnected !== true || !result.connectedProject ||
		result.projectMismatch || result.projectScopeProblem || result.workspaceRootConflict ||
		result.compilationFailed || result.editorBlocked || result.userActionRequired ||
		(isRecord(result.serverProcess) && result.serverProcess.restartNeeded)) return result;
	const status: JsonObject = { ...result, compact: true };
	for (const key of ["serverRoot", "unityPackagePath", "pluginCapabilities"]) delete status[key];
	if (status.detectedProjectPath === status.connectedProject) delete status.detectedProjectPath;
	if (isRecord(status.connectedEditor) && status.connectedEditor.project === status.connectedProject) {
		const editor = { ...status.connectedEditor };
		delete editor.project;
		status.connectedEditor = editor;
	}
	if (isRecord(status.serverProcess) && status.serverProcess.runsFilesOnDisk === true) {
		const process = { ...status.serverProcess };
		delete process.sourceHash;
		delete process.onDisk;
		status.serverProcess = process;
	}
	return status;
}

/** The doctor's server-process check: does this process still run the code in its folder? */
export function serverProcessCheck(report: ServerProcessReport, root: string): DoctorCheck {
	if (!report.restartNeeded) {
		return { name: "server-process", status: "ok", detail: `This server process (pid ${report.pid}, started ${report.startedAt}) runs the files in ${root} (unity-mcp ${report.version ?? "(unknown version)"}${report.sourceHash ? `, ${report.sourceHash}` : ""}).` };
	}
	const changed = report.onDisk.changedFiles?.length
		? ` Changed: ${report.onDisk.changedFiles.join(", ")}${(report.onDisk.changedFileCount ?? 0) > report.onDisk.changedFiles.length ? ", …" : ""}.`
		: "";
	return {
		name: "server-process",
		status: "warn",
		detail: `${report.note ?? "This server process runs other code than its files on disk."}${changed}`,
		fix: report.runsFilesOnDisk
			? "Restart Claude Code: a new session starts the server from the updated plugin's folder."
			: "Restart the MCP host (or reconnect the unity-mcp server in it) so it starts the server from the files on disk. `node bin/cli.cjs call …` already runs them at every call.",
	};
}

async function runDoctor(args: JsonObject, bridge: UnityBridge, presenceProbe: () => Promise<UnityPresence> = probeUnityPresence, build: RunningBuild | null = null, signal?: AbortSignal): Promise<unknown> {
	const playerPid = getOptionalPositiveIntegerArg(args, "playerPid");
	const playerId = args.playerId === undefined ? undefined : getRequiredStringArg(args, "playerId");
	const playerSelector = playerPid || playerId ? { pid: playerPid, playerId } : undefined;
	if (args.discoveryDirectories !== undefined && !playerSelector)
		throw new LocalToolError("INVALID_ARGS", "Pass playerPid or playerId when supplying discoveryDirectories.");
	// A binding whose folder is gone is dropped before it is checked.
	bridge.checkBoundProject();
	const checks: DoctorCheck[] = [];
	const add = (check: DoctorCheck) => checks.push(check);
	let coexistenceFindings: CoexistenceFinding[] = [];

	// 0. This server process: a host that kept it running across an update answers
	// with the old code, whatever the files on disk say.
	const processReport = build !== null ? serverProcessReport(build) : null;
	if (build && processReport) add(serverProcessCheck(processReport, build.root));

	// 1. Installed editors
	const editors = scanInstalledEditors();
	add(editors.length > 0
		? { name: "editors-installed", status: "ok", detail: `${editors.length} editor(s) installed (newest: ${editors[0].version}).` }
		: { name: "editors-installed", status: "warn", detail: "No Unity editors found in the Unity Hub install roots.", fix: "Install one via Unity Hub, set UNITY_EDITOR_PATH, or use the Unity CLI: unity install <version>." });

	// 2. Official Unity CLI
	const cliPath = findUnityCli();
	add(cliPath
		? { name: "unity-cli", status: "ok", detail: `Official Unity CLI found: ${cliPath}` }
		: { name: "unity-cli", status: "info", detail: "Official Unity CLI not found (optional).", fix: "Install from https://docs.unity.com/en-us/unity-cli for editor/module management from the terminal." });

	// 3. Unity process (editors only — not Hub's "unity.exe serve" helper)
	const presence = await presenceProbe();
	const unityRunning = presence.state !== "none";
	add(unityProcessCheck(presence));

	// 4. Port files (plugin discovery)
	const scan: PortFileScan = unityRunning ? scanPortFilesDetailed() : { candidates: [] };
	// Files of editors refused at their welcome are listed, but never stand in for this server's editor.
	const portFiles = usablePortFiles(scan.candidates, bridge);
	// Held (PROJECT_SCOPE_RELEASED): no editor, and so no editor's log, is this server's.
	const hold = bridge.scopeReleasedHold;
	const editorLog = unityRunning && !hold ? readEditorLogTail(await scopedEditorLogPath(bridge)) : "";
	const configuredProject = bridge.unityProjectPath;
	if (unityRunning) {
		// Files without an editor pid are never used: a Unity package older than 0.3.0 or a synthetic (test) editor wrote them.
		const ignored = scan.ignoredWithoutPid
			? ` ${scan.ignoredWithoutPid} port file(s) naming no editor pid were ignored (a UnityMCP package older than 0.3.0, or a test's synthetic editor).`
			: "";
		const refusedNote = (f: LivePortFile) => (bridge.isRefusedPortFile(f) ? "; refused at its welcome, which named another project" : "");
		add(scan.candidates.length > 0
			? {
				name: "port-file",
				status: portFiles.length > 0 ? "ok" : "warn",
				detail: `${scan.candidates.length} live unity-mcp port file(s) (editor pid alive): ${scan.candidates.map((f) => `port ${f.port} (${f.project ?? "unknown project"}, pid ${f.pid}${refusedNote(f)})`).join("; ")}.${ignored}`,
				...(portFiles.length === 0 && {
					fix: hold
						? "This server's binding was dropped and nothing replaced it (see project-scope): no live editor is used until a cwd or workspace root names a Unity project, or the server is restarted with UNITY_PROJECT_PATH (CLI: --project)."
						: "Every live port file belongs to an editor this server refused (unity_get_status.refusedEditor says why); it is not used. Open the project in Unity (unity_open_project), or scope the server with UNITY_PROJECT_PATH (CLI: --project).",
				}),
			}
			: presence.state === "running"
				? { name: "port-file", status: "fail", detail: `Unity is running but no live unity-mcp port file exists.${ignored}`, fix: "The editor may still be loading, in Safe Mode or blocked by a startup dialog (unity_get_status tells which); otherwise the UnityMCP package is not installed or compiled in the open project (or is older than 0.3.0): run unity_install_package and wait for Unity to import and recompile it (no need to focus the editor; the server nudges it without activating the window)." }
				: { name: "port-file", status: "fail", detail: `No live unity-mcp port file exists, and it could not be confirmed that a Unity editor (rather than Hub's helper or an import worker) is running.${ignored}`, fix: "Run unity_get_status for the startup state; if no editor is open for the project, launch it with unity_open_project." });

		// 4b. Can this process even read the port files? A sandboxed shell
		// running as another account sees EACCES, not "no file".
		add(classifyDiscoveryAccess({
			unityRunning,
			candidates: scan.candidates.length,
			accessError: scan.accessError,
			accessErrors: scan.accessErrors,
			foreignOwned: scan.foreignOwned,
			processUid: process.getuid?.(),
			...(bridge.scopeProject && { ownPortFile: portFilePath(bridge.scopeProject) }),
		}));

		// 4c. Safe Mode: the one "running but no port file" state that waiting
		// never fixes. The official CLI knows for sure; Editor.log is the
		// fallback. Scoped like unity_get_status: another project's editor
		// (the user's own) having a port file says nothing about the bound one.
		const boundProject = bridge.scopeProject;
		// Held: no editor is this server's, so another project's Safe Mode is not reported as its own.
		if (!hold && safeModeCheckApplies(portFiles, boundProject)) {
			const fromLog = detectSafeMode(editorLog);
			const cli = await listPipelineInstancesViaCli();
			// The bound project, explicit or not: another project's Safe Mode is not this one's.
			const cliSafe = (cli?.instances ?? []).filter((instance) =>
				instance.safeMode === true &&
				(!boundProject || !instance.project || sameProjectFolder(instance.project, boundProject)));
			if (fromLog.detected || cliSafe.length > 0) {
				const source = cliSafe.length > 0
					? `Unity CLI reports Safe Mode for ${cliSafe.map((i) => i.project ?? `pid ${i.pid ?? "?"}`).join(", ")}`
					: `Editor.log: ${fromLog.evidence.join(" | ")}`;
				// The way out depends on who launched the editor (launch ledger), as in unity_get_status.safeMode.
				const project = boundProject ?? (presence.editors.length === 1 ? presence.editors[0].project ?? undefined : undefined);
				const editor = presence.editors.find((e) => project && e.project && sameProjectFolder(e.project, project)) ?? (presence.editors.length === 1 ? presence.editors[0] : undefined);
				const ownership = safeModeOwnership(project ?? editor?.project ?? undefined, editor, readLaunchLedger());
				const owner = ownership.launchedByUnityMcp === undefined ? "" : ownership.launchedByUnityMcp ? " unity-mcp launched this editor." : " This editor was not launched by unity-mcp.";
				add({ name: "safe-mode", status: "fail", detail: `The editor is in Safe Mode (${source}).${owner}`, fix: ownership.next ? `${SAFE_MODE_FIX} Next: ${ownership.next}` : SAFE_MODE_FIX });
			} else {
				const buildFailure = detectScriptlessBuildFailure(editorLog);
				if (buildFailure.length > 0) add({ name: "build-system", status: "fail", detail: `The last script compile failed inside Unity's build system, so the editor runs without its scripts and the unity-mcp plugin is not loaded (Editor.log: ${buildFailure.join(" | ")}).`, fix: BUILD_SYSTEM_FAILURE_FIX });
				const cliNote = cli === null
					? "Unity CLI not installed"
					: cli.error
						? `unity pipeline list failed: ${cli.error}`
						: `unity pipeline list sees ${cli.instances.length} instance(s), none in Safe Mode`;
				add({ name: "safe-mode", status: "info", detail: `Nothing suggests Safe Mode (Editor.log has no Safe Mode marker together with CS errors for this session; ${cliNote}).` });
			}
		}
	}

	// 5. Project scoping
	if (configuredProject) {
		const match = portFiles.some((f) => f.project && sameProjectFolder(f.project, configuredProject));
		if (portFiles.length > 0) {
			add(match
				? { name: "project-scope", status: "ok", detail: `UNITY_PROJECT_PATH matches a live editor: ${configuredProject}` }
				: { name: "project-scope", status: "warn", detail: `UNITY_PROJECT_PATH is ${configuredProject} but no live port file matches it.`, fix: `Open that project in Unity, or fix UNITY_PROJECT_PATH in ${describeConfiguredHostConfigs(configuredProject)}.` });
		}
	} else if (bridge.projectScope) {
		const scope = bridge.projectScope;
		const match = portFiles.some((f) => f.project && sameProjectFolder(f.project, scope.project));
		const conflict = workspaceRootConflictInfo(bridge);
		add({ name: "project-scope", status: (match || portFiles.length === 0) && !conflict ? "ok" : "warn",
			detail: `UNITY_PROJECT_PATH is not set; this server is bound to ${scope.project} (${describeScopeSource(scope.source)}) and never switches to another project's editor by itself.` +
				(match || portFiles.length === 0 ? "" : ` No live port file serves it right now (live: ${portFiles.map((f) => f.project ?? `port ${f.port}`).join(", ")}).`) +
				(conflict ? ` ${conflict.note}` : ""),
			...(conflict
				? { fix: `Set UNITY_PROJECT_PATH to the project this workspace targets (${conflict.workspaceRootProject} or ${scope.project}) and restart the server.` }
				: !match && portFiles.length > 0 && { fix: `Open ${scope.project} in Unity (unity_open_project), or set UNITY_PROJECT_PATH to the project this workspace targets and restart the server.` }) });
	} else {
		const released = bridge.scopeRelease;
		add({ name: "project-scope", status: portFiles.length > 1 || released ? "warn" : "info", detail: (portFiles.length > 1
			? "UNITY_PROJECT_PATH is not set and multiple Unity instances are live — bridge selection is ambiguous."
			: released ? "UNITY_PROJECT_PATH is not set." : "UNITY_PROJECT_PATH is not set (fine for a single Unity instance).") +
			(released ? ` This server is bound to no project: ${released.detail}` : "") +
			(bridge.scopeReleasedHold ? " Until the scope is set again, Unity calls fail unsent with PROJECT_SCOPE_RELEASED and no editor is used." : ""),
			...((portFiles.length > 1 || released) && { fix: "Set UNITY_PROJECT_PATH to the project this workspace targets (and restart the server), or open that Unity project as the workspace." }) });
	}

	// 6. Editor state / blocked (modal dialog / hang)
	const blocked = portFiles.find((f) => typeof f.blocked === "string" && f.blocked.length > 0);
	const scopedFile = findScopedPortFile(portFiles, bridge.scopeProject);
	const editorState = scopedFile?.state;
	if (blocked) {
		add(blockedDoctorCheck(blocked, editorState));
	} else if (editorState === EDITOR_STATES.stalled) {
		add({ name: "editor-state", status: "fail", detail: "Editor main thread is stalled (queued work is not being processed).", fix: "A long synchronous import/bake, or an unclassified dialog — check unity_manage_dialog {action:\"get\"} and the editor window." });
	} else if (editorState === EDITOR_STATES.settling) {
		add({ name: "editor-state", status: "warn", detail: "Editor is still settling after startup (importing / compiling); main-thread tools are refused with EDITOR_BUSY until it is ready.", fix: "Wait — the bridge retries settling errors automatically. Poll unity_get_status for state 'ready'." });
	} else if (editorState === EDITOR_STATES.compiling || editorState === EDITOR_STATES.reloading) {
		add({ name: "editor-state", status: "warn", detail: `Editor is ${editorState}; calls queue until it finishes.` });
	} else if (editorState === EDITOR_STATES.playing && scopedFile?.playFrozen) {
		add({ name: "editor-state", status: "warn", detail: playFrozenLine(scopedFile.playFrozen) });
	} else if (editorState === EDITOR_STATES.playing) {
		add({ name: "editor-state", status: "info", detail: "Editor is in play mode: script compilation is deferred until play mode exits." });
	} else if (editorState) {
		add({ name: "editor-state", status: "ok", detail: `Editor state: ${editorState}${scopedFile?.compilationFailed ? " (scripts have compile errors — see compile-errors)" : ""}${scopedFile?.pluginVersion ? `, last reported plugin ${scopedFile.pluginVersion} (unverified port file)` : ""}.` });
	}
	if (scopedFile?.info) {
		add({ name: "editor-info", status: "info", detail: scopedFile.info });
	}

	// 7. Compile errors from Editor.log
	if (unityRunning) {
		const compileErrors = parseCompileErrors(editorLog);
		if (compileErrors.length > 0) {
			add({
				name: "compile-errors", status: "warn",
				detail: `Last compilation had ${compileErrors.length} error(s), e.g.: ${compileErrors[0]}`,
				fix: "Fix the errors (list may be stale — run manage_editor refresh_assets to recompile and re-check).",
			});
		} else {
			add({ name: "compile-errors", status: "ok", detail: "No compile errors in the last compilation." });
		}
	}

	// 8. Bridge connectivity + live round-trip
	const { admission, full } = clientAdmission(bridge, portFiles, unityRunning);
	add({ name: "client-admission", status: full ? "fail" : bridge.isConnected ? "ok" : "info",
		detail: admission.detail, ...(full && { fix: capacityFix }) });
	if (bridge.isConnected) {
		const started = Date.now();
		try {
			await bridge.send({ type: "ping" }, 5_000, false);
			add({ name: "bridge", status: "ok", detail: `Bridge connected on port ${bridge.connectedPort}; ping round-trip ${Date.now() - started}ms (Unity ${bridge.unityVersion ?? "?"}).` });
		} catch (err) {
			add({ name: "bridge", status: "warn", detail: `Bridge reports connected but ping failed: ${err instanceof Error ? err.message : String(err)}`, fix: "The editor may be busy or mid-reload; retry shortly." });
		}
	} else {
		const refusal = bridge.refusedEditor;
		add({
			name: "bridge",
			status: unityRunning && portFiles.length > 0 ? "warn" : "fail",
			detail: `Bridge is not connected to Unity.${refusal ? ` Last editor refused: ${refusal.message}` : ""}`,
			fix: full ? capacityFix : !unityRunning
				? "Start Unity first (unity_open_project)."
				: refusal && portFiles.length === 0
				? "A refused editor is never used and is refused again if it answers the same way: open the project in Unity (unity_open_project), or scope the server with UNITY_PROJECT_PATH (CLI: --project)."
				: "The bridge auto-connects within seconds of a fresh port file; if it persists, check the Unity console for handshake warnings.",
		});

		// 8b. A fresh port file but no connection: is the listener reachable at
		// all? Separates "sandbox blocks loopback / plugin server died" from
		// "handshake still in progress".
		const target = scopedFile ?? portFiles[0];
		if (unityRunning && target && !full) {
			const probe = await probeLoopback(target.port);
			if (probe === "open") {
				add({ name: "loopback", status: "ok", detail: `127.0.0.1:${target.port} accepts connections; the bridge handshake should complete within seconds.` });
			} else {
				// Every candidate names a live editor pid (files without one are ignored).
				add({
					name: "loopback",
					status: "warn",
					detail: `Loopback connection to 127.0.0.1:${target.port} ${probe === "refused" ? "refused" : "timed out"} although the editor process (pid ${target.pid}) is alive.`,
					fix: `loopback connection ${probe === "refused" ? "refused" : "timed out"} although the editor process is alive: a sandbox may block loopback (macOS) or the plugin server died — restart the editor or run the MCP host outside the sandbox.`,
				});
			}
		}
	}

	// 8c. A recent crash of this project (and a Bug Reporter left open) — disk
	// and process list only.
	try {
		const crash = findRecentCrash({ project: statusProject(bridge), sinceMs: Date.now() - RECENT_CRASH_MS, defaultLogPath: getEditorLogPath() });
		if (crash) {
			const what = crash.summary?.headline ?? crash.summary?.nativeFrames[0] ?? crash.summary?.marker ?? "no crash report found in the logs";
			add({
				name: "recent-crash",
				status: bridge.isConnected ? "info" : "warn",
				detail: `${crash.project ?? "An editor"} crashed at ${crash.time} (${crash.ageMinutes} min ago): ${what}`,
				fix: crash.log
					? `Read ${crash.log.path} (${crash.log.why}) — unity_get_status.recentCrash has a summary; unity_editor_log {action:"section", section:"crash"} shows the report. After a restart, answer any recovery dialog with unity_manage_dialog.`
					: "unity_editor_log {action:\"section\", section:\"crash\", previous:true} looks for the report.",
			});
		}
		const reporters = bugReporterProcessIds();
		if (reporters.length > 0) {
			add({ name: "bug-reporter", status: "info", detail: `Unity Bug Reporter is open (pid ${reporters.join(", ")}). It blocks nothing.`, fix: BUG_REPORTER_ADVICE });
		}
	} catch {
		// best effort
	}

	// 9. Workspace MCP config (when a project is identifiable)
	const projectPath = getOptionalStringArg(args, "projectPath")
		?? configuredProject
		?? portFiles.find((f) => f.project)?.project;
	// What the package check found, for the plugin-version check below.
	let projectPackage: ProjectPackageInstall | null = null;
	if (projectPath && fs.existsSync(projectPath)) {
		try {
			const project = resolveProjectContext(projectPath);
			const packageInfo = loadPackageInfo();
			projectPackage = readProjectPackageInstall(project, packageInfo);
			const { source, reference } = projectPackage;
			if (source === "embedded") {
				const embeddedVersion = projectPackage.embeddedVersion;
				const behind = embeddedVersion !== null && packageInfo.version !== null
					&& compareVersions(embeddedVersion, packageInfo.version) < 0;
				add(behind
					? { name: "package-installed", status: "warn", detail: `${packageInfo.name} is embedded under Packages/ at ${embeddedVersion}; this server bundles ${packageInfo.version}, so newer tools may be missing or behave differently.`, fix: `Run unity_install_package with projectPath=${project.projectPath} and updateEmbedded=true.` }
					: { name: "package-installed", status: "ok", detail: `${packageInfo.name} is embedded under Packages/ at ${embeddedVersion ?? "an unknown version"}.` });
			} else if (source === null) {
				add({ name: "package-installed", status: "fail", detail: `${packageInfo.name} is NOT in the project manifest.`, fix: `Run unity_install_package with projectPath=${project.projectPath}.` });
			} else {
				// A file: path whose folder is gone (a plugin update removed it, a clone moved) still "is referenced".
				const required = reference !== null && (source === "local" || source === "other") ? fileReferenceRequiredFile(project.packagesDir, reference) : null;
				if (required !== null && !fs.existsSync(required)) {
					const pluginInstall = claudePluginCacheFolder(serverRoot, defaultHostEnv().vars) !== null || claudePluginCacheVersionFolder(required) !== null;
					add({
						name: "package-installed",
						status: "fail",
						detail: `${packageInfo.name} is referenced as ${reference} in ${project.manifestPath}, but ${required} does not exist, so Unity cannot load the package.`,
						fix: pluginInstall
							? `Run unity_install_package again with projectPath=${project.projectPath} and source:"github": a file: path into Claude Code's plugin cache breaks when a plugin update removes that version's folder.`
							: `Run unity_install_package again with projectPath=${project.projectPath}.`,
					});
				} else {
					add({ name: "package-installed", status: "ok", detail: `${packageInfo.name} is referenced in ${project.manifestPath}${source === "github" ? ` from its git URL (${reference})` : ""}.` });
				}
			}

			const hostEnv = defaultHostEnv();
			const detection = detectHosts({ hostRoot: project.hostRoot, homeDir: hostEnv.homeDir });
			add({
				name: "host-detection",
				status: "info",
				detail: `Editor config root: ${project.hostRoot}${project.hostRootIsRepoRoot ? " (repository root)" : ""}. Detected: ${detection.hosts.map((h) => getHostTarget(h).label).join(", ")} via ${detection.source}${detection.evidence.length > 0 ? ` (${detection.evidence.join(", ")})` : ""}.`,
				fix: "Using a different editor? Pass hosts:[\"cursor\"], hosts:[\"codex\"] or hosts:\"all\" (every project-level host) to unity_install_package. Machine-wide hosts (windsurf, cline, claude-desktop, copilot-cli) are written only when named.",
			});

			// An entry of ours in the form earlier releases wrote: it works, but nothing upgrades it by itself.
			const outdated = (name: string, status: WorkspaceMcpStatus, host: HostTarget) => {
				if (status.configured && status.outdatedEntry) add({
					name: `${name}:launcher`,
					status: "info",
					detail: `"${status.entryName}" in ${status.path} still starts the server the way earlier releases wrote it (npx/tsx + src/server.ts), so a failed start is not reported in one classified line.`,
					fix: `Re-run unity_install_package with hosts:["${host.id}"]: it rewrites that entry to node <server root>/bin/launch.cjs in place and keeps your own keys.`,
				});
				// Written from the Claude Code plugin before a plugin update.
				if (status.configured && status.otherPluginVersion) add({
					name: `${name}:plugin-cache`,
					status: "warn",
					detail: `"${status.entryName}" in ${status.path} starts the server from another version folder of the Claude Code plugin than this server (${serverRoot}). Claude Code removes that folder some days after a plugin update, and the entry stops working then.`,
					fix: `Re-run unity_install_package with hosts:["${host.id}"]: it repoints that entry at this version in place and keeps your own keys.`,
				});
			};
			for (const host of HOST_TARGETS) {
				const status = getHostMcpStatus(project.hostRoot, host, hostEnv, project.projectPath);
				if (host.scope === "user") {
					// Machine-wide files: report what is there, never nag about a
					// host the user may not even have installed.
					const name = `user-mcp:${host.id}`;
					if (status.configured) {
						add({ name, status: "ok", detail: `${status.path} has "${status.entryName}" pinned to this project.` });
						outdated(name, status, host);
					} else if (status.parseError) {
						add({ name, status: "warn", detail: `${status.path} could not be parsed: ${status.parseError}`, fix: "Fix the syntax, then re-run unity_install_package." });
					} else if (status.exists && detection.hosts.includes(host.id)) {
						add({ name, status: "info", detail: `${status.path} has no unity-mcp entry for this project.`, fix: `unity_install_package with hosts:["${host.id}"] adds one.` });
					}
					continue;
				}
				// Only vscode keeps the bare check name, so anything parsing
				// doctor output for "workspace-mcp" keeps working.
				const name = host.id === "vscode" ? "workspace-mcp" : `workspace-mcp:${host.id}`;
				const relative = host.mcpConfigRelPath.join("/");

				if (status.configured) {
					add({ name, status: "ok", detail: `${relative} is configured for this server.` });
					outdated(name, status, host);
				} else if (status.parseError) {
					add({ name, status: "warn", detail: `${status.path} could not be parsed: ${status.parseError}`, fix: "Fix the JSON syntax, then re-run unity_install_package." });
				} else if (status.foreignEntry) {
					add({ name, status: "warn", detail: `${relative} has a "unity-mcp" entry pointing at a different install.`, fix: "Re-run unity_install_package with force=true to repoint it, or fix the entry by hand." });
				} else if (detection.hosts.includes(host.id)) {
					add({ name, status: "info", detail: `${relative} does not reference this server (may be configured at user scope).`, fix: `unity_install_package with hosts:["${host.id}"] writes it.` });
				}

				// The failure nobody could see before: config sitting in the
				// Unity project folder, which the editor never opens.
				if (project.hostRootIsRepoRoot) {
					const strayPath = hostConfigPath(project.projectPath, host);
					if (fs.existsSync(strayPath)) {
						add({
							name: `${name}:stray`,
							status: "warn",
							detail: `${strayPath} exists but your editor opens ${project.hostRoot}, so that file is never read.`,
							fix: `Move its contents into ${hostConfigPath(project.hostRoot, host)}, or delete it and re-run unity_install_package.`,
						});
					}
				}
			}

			// Other Unity MCP servers (and duplicates of this one) in any host
			// config: reported with advice, never removed.
			coexistenceFindings = collectCoexistence(project.hostRoot, hostEnv, project.projectPath);
			add(otherUnityServersCheck(coexistenceFindings, {
				claudeProjectEntry: getHostMcpStatus(project.hostRoot, getHostTarget("claude"), hostEnv).configured,
			}));
		} catch {
			// projectPath was not a valid Unity project — skip project checks
		}
	}

	// 9b. The package version the editor runs against the one this server bundles,
	// with a fix for how THAT editor's project installs the package: projectPath
	// may name another project than the editor this server is bound to.
	try {
		const packageInfo = loadPackageInfo();
		const editor = reportingEditor(bridge, portFiles, scopedFile);
		if (editor?.version) {
			const install = !editor.project ? null
				: projectPackage && sameProjectFolder(editor.project, projectPackage.projectPath) ? projectPackage
				: projectPackageInstallAt(editor.project, packageInfo);
			// An embedded copy behind the bundled one, at the version the editor runs, was just reported.
			const reported = install !== null && install === projectPackage && install.source === "embedded"
				&& install.embeddedVersion === editor.version && packageInfo.version !== null
				&& compareVersions(install.embeddedVersion, packageInfo.version) < 0;
			const check = reported ? null : pluginVersionCheck({
				packageName: packageInfo.name,
				editorVersion: editor.version,
				bundledVersion: packageInfo.version,
				editorProject: editor.project,
				install,
				verified: editor.verified,
			});
			if (check) add(check);
		}
	} catch {
		// No bundled manifest to compare with.
	}

	// 10. Unity's official pipeline package (optional, Unity 6+): the
	// unity_pipeline tool delegates baking/animation/settings/code-reload to it.
	try {
		const pipeline = await pipelineDoctorCheck({
			...pipelineDepsFor(bridge),
			resolveProjectPath: () => projectPath && fs.existsSync(projectPath) ? projectPath : pipelineDepsFor(bridge).resolveProjectPath(),
		});
		add(pipeline);
	} catch (err) {
		add({ name: "pipeline-package", status: "info", detail: `Could not probe com.unity.pipeline: ${err instanceof Error ? err.message : String(err)}` });
	}

	const explicitProject = getOptionalStringArg(args, "projectPath");
	const connection = bridge.connectedEditor;
	const releaseProject = explicitProject ?? bridge.scopeProject ?? connection?.project
		?? (portFiles.length === 1 ? portFiles[0].project : null) ?? null;
	const editor = releaseEditorEvidence(releaseProject, connection, portFiles);
	let installedVersion: string | null = null;
	let packageInfo: PackageInfo | null = null;
	try {
		const version = readJsonFile(path.join(serverRoot, "package.json")).version;
		if (typeof version === "string" && version.trim()) installedVersion = version.trim();
	} catch { /* No readable installed server version. */ }
	try { packageInfo = loadPackageInfo(); } catch { /* No readable bundled manifest. */ }
	const editorPackage = releaseProject && packageInfo
		? projectPackage && sameProjectFolder(releaseProject, projectPackage.projectPath)
			? projectPackage : projectPackageInstallAt(releaseProject, packageInfo)
		: null;
	const installedServer = {
		root: serverRoot,
		version: installedVersion,
		sourceHash: processReport?.onDisk.sourceHash ?? null,
		bundledEditorPackageVersion: packageInfo?.version ?? null,
	};
	const editorVersion = editor.version ?? editorPackage?.embeddedVersion ?? null;
	const editorSkew = packageInfo && pluginVersionCheck({
		packageName: packageInfo.name, bundledVersion: packageInfo.version, editorVersion,
		editorProject: releaseProject, install: editorPackage,
	});
	const editorFix = editorSkew?.fix ?? (editor.verified ? null
		: editorPackage?.source === null ? `Run unity_install_package with projectPath=${releaseProject}, then wait for the Editor to connect.`
		: "Connect this MCP host to the intended Unity project to verify the Editor package.");
	const player = await inspectReleasePlayer(playerSelector, args.discoveryDirectories, signal);
	const releaseChain = {
		installedServer,
		loadedProcess: processReport === null
			? { version: null, source: null, note: "No long-lived server startup snapshot is available to this call." }
			: { version: processReport.version, source: "processStartup", pid: processReport.pid, startedAt: processReport.startedAt,
				sourceHash: processReport.sourceHash, restartNeeded: processReport.restartNeeded },
		editor: { ...editor, packageConfiguration: editorPackage },
		player,
		actions: releaseActions(installedServer, processReport, editor, editorFix, player),
	};
	if (playerSelector) {
		const fix = releaseChain.actions.find((action) => action.layer === "player")?.fix;
		add({ name: "player-release", status: fix ? "warn" : "ok",
			detail: player.verified ? `The selected PlayerBridge reports Unity MCP ${player.version}.`
				: "The selected development player's package version is unverified.",
			...(fix && { fix }) });
	}

	const failed = checks.filter((c) => c.status === "fail").length;
	const warned = checks.filter((c) => c.status === "warn").length;
	return {
		healthy: failed === 0,
		summary: failed > 0
			? `${failed} check(s) failing, ${warned} warning(s) — see fixes below.`
			: warned > 0
				? `No failures, ${warned} warning(s).`
				: "All checks passed.",
		checks,
		clientAdmission: admission,
		releaseChain,
		...(coexistenceFindings.length > 0 && { coexistence: coexistenceFindings }),
		// Fixes name tools such as unity_install_package that the default core profile does not advertise.
		...((failed > 0 || warned > 0) && { note: "A fix that names a tool missing from your tool list runs through unity_call {tool, params}." }),
	};
}

/** Coexistence findings across every host's config files for this project. */
export function collectCoexistence(hostRoot: string, env: HostEnv, projectPath?: string): CoexistenceFinding[] {
	const seen = new Set<string>();
	const findings: CoexistenceFinding[] = [];
	for (const host of HOST_TARGETS) {
		for (const finding of scanHostForOtherUnityServers(hostRoot, host, env, projectPath)) {
			// Several hosts read the same file (.mcp.json: Claude Code and Copilot CLI).
			const key = `${finding.configPath.toLowerCase()}|${finding.server}`;
			if (seen.has(key)) continue;
			seen.add(key);
			findings.push(finding);
		}
	}
	return findings;
}

/** Kinds that load a second bridge or a second tool set — worth a warning. */
const COEXISTENCE_WARN_KINDS: ReadonlySet<CoexistenceKind> = new Set<CoexistenceKind>([
	"unity-official-cli",
	"coplay-mcp-for-unity",
	"ivanmurzak-ai-game-developer",
	"codergamester-mcp-unity",
	"unity-mcp-duplicate",
	"unity-mcp-other-install",
]);

/**
 * The `other-unity-servers` doctor check. Unity's skills-only Claude plugin
 * coexists (info); our own Claude plugin is only a problem when a project
 * .mcp.json entry duplicates it.
 */
export function otherUnityServersCheck(
	findings: CoexistenceFinding[],
	context: { claudeProjectEntry: boolean },
): DoctorCheck {
	if (findings.length === 0) {
		return { name: "other-unity-servers", status: "ok", detail: "No other Unity MCP servers or duplicate unity-mcp registrations found in any host config." };
	}
	const warn = findings.filter((f) =>
		COEXISTENCE_WARN_KINDS.has(f.kind) || (f.kind === "unity-mcp-claude-plugin" && context.claudeProjectEntry));
	const describe = (f: CoexistenceFinding) => `${f.server} (${f.kind}, ${f.host}: ${f.configPath})`;
	return {
		name: "other-unity-servers",
		status: warn.length > 0 ? "warn" : "info",
		detail: `Found ${findings.length}: ${findings.map(describe).join("; ")}.`,
		fix: [...new Set((warn.length > 0 ? warn : findings).map((f) => f.advice))].join(" "),
	};
}

/**
 * Delivers the bundled SKILL.md in whatever shape the host reads.
 *
 * VS Code and Claude Code take a skills directory; Cursor takes a .mdc rule
 * file, which is a rewrite rather than a copy — SKILL.md's own frontmatter
 * keys mean nothing to Cursor. Directory hosts get the whole skill folder
 * (references/ and references/domains/ included); single-file hosts get the
 * references/ folder as a sidecar (HostTarget.skillReferencesRelPath).
 *
 * A reinstall makes the skill's subfolders match the bundled ones (syncFolder:
 * files that already match are left untouched), so a
 * reference file a release removed does not linger; files and folders kept at
 * the top of a directory host's skill folder stay. Links are not written
 * through or replaced: a skill folder that is someone else's is skipped
 * (linkedSkillFolder; one linked to another host's skill folder in the project
 * is the installer's and is updated through the link), and a link among the
 * entries of the skill's subfolders is kept and named in the note. A folder
 * inside those subfolders that the release does not ship is removed with what
 * it holds; a link inside it is unlinked, never followed. The Cursor/Kiro
 * sidecar is the installer's own and is replaced even when it is a link.
 * `sourceDir` is the bundled skill; tests pass their own.
 */
export function installSkillForHost(
	hostRoot: string,
	host: HostTarget,
	sourceDir: string = skillSourceDir,
): { installed: boolean; skillPath?: string; referencesPath?: string; warning?: string; skipped?: boolean; note?: string } {
	if (host.skillDelivery === "none") {
		return { installed: false, skipped: true, note: host.noSkillReason ?? `${host.label} has no skill format to target.` };
	}
	try {
		const sourceFile = path.join(sourceDir, "SKILL.md");
		if (!fs.existsSync(sourceFile)) {
			return { installed: false, warning: "Bundled skill not found next to the server; skipping skill install." };
		}

		const target = hostSkillPath(hostRoot, host);

		// Single-file deliveries (Cursor rule, Kiro steering) are rewrites of
		// SKILL.md in the host's own format, not directory copies.
		const rendered = renderHostSkillFile(host, fs.readFileSync(sourceFile, "utf8"));
		if (rendered !== null) {
			fs.mkdirSync(path.dirname(target), { recursive: true });
			fs.writeFileSync(target, rendered);
			// The rule/steering file cannot carry subfolders: ship references/
			// (tool table, detail references, domain guides) to the sidecar
			// folder its rewritten paths point at.
			const referencesTarget = hostSkillReferencesPath(hostRoot, host);
			const referencesSource = path.join(sourceDir, "references");
			if (referencesTarget && fs.existsSync(referencesSource)) {
				// The sidecar is wholly the installer's, as in earlier releases: a file
				// or a link in its place, even a dangling link, is removed (a link is
				// not followed) and a folder takes its place.
				const existing = fs.lstatSync(referencesTarget, { throwIfNoEntry: false });
				if (existing !== undefined && !existing.isDirectory()) fs.rmSync(referencesTarget, { recursive: true, force: true });
				const note = syncReportNote(syncFolder(referencesSource, referencesTarget, { keepTopExtras: false }), referencesTarget);
				return { installed: true, skillPath: target, referencesPath: referencesTarget, ...(note ? { note } : {}) };
			}
			return { installed: true, skillPath: target };
		}

		const skillPath = path.join(target, "SKILL.md");
		const linked = linkedSkillFolder(hostRoot, host, sourceDir);
		if (linked?.bundled) return { installed: true, skillPath, note: linked.note };
		if (linked) return { installed: false, skipped: true, note: linked.note };
		// A link to another host's skill folder that is not there yet: create it, then sync through the link.
		const missing = missingOwnLinkTarget(hostRoot, target);
		if (missing !== null) fs.mkdirSync(missing, { recursive: true });
		const note = syncReportNote(syncFolder(sourceDir, target, { keepTopExtras: true }), target);
		return { installed: true, skillPath, ...(note ? { note } : {}) };
	} catch (err) {
		const msg = err instanceof Error ? err.message : String(err);
		return { installed: false, warning: `Failed to install agent skill for ${host.label}: ${msg}` };
	}
}

function realPathOrNull(p: string): string | null {
	try {
		return fs.realpathSync.native(p);
	} catch {
		return null;
	}
}

function samePath(a: string, b: string): boolean {
	return path.relative(a, b) === "";
}

/**
 * Whether a skills-dir host's skill folder is somebody else's, and what a
 * reinstall says about it; null when the folder is the installer's to update.
 *
 * - It resolves to `sourceDir` (a developer's clone linked into a project):
 *   it already is the skill (`bundled`).
 * - It is a link to anywhere else (a developer's own copy, a dotfiles setup),
 *   or a link that leads nowhere: left as it is. A link to another host's
 *   skill folder in the same project (.claude/skills/unity-mcp to
 *   .agents/skills/unity-mcp) is the installer's own and is updated, even
 *   while that folder does not exist yet (see missingOwnLinkTarget).
 * - A link higher up leads it into the skill source of a unity-mcp checkout
 *   or install: left as it is.
 */
function linkedSkillFolder(hostRoot: string, host: HostTarget, sourceDir: string): { bundled: boolean; note: string } | null {
	const target = hostSkillPath(hostRoot, host);
	const stat = fs.lstatSync(target, { throwIfNoEntry: false });
	if (stat === undefined) return null;
	const resolved = realPathOrNull(target);
	const source = realPathOrNull(sourceDir);
	if (resolved !== null && source !== null && samePath(resolved, source)) {
		return { bundled: true, note: `${target} links to the bundled skill, so it was left as it is.` };
	}
	if (stat.isSymbolicLink()) {
		if (resolved === null) {
			if (missingOwnLinkTarget(hostRoot, target) !== null) return null;
			return { bundled: false, note: `${target} is a link to a folder that does not exist, so the skill was not installed. Remove the link to let the installer create the folder.` };
		}
		// Only a plain folder vouches: two links to the same outside copy do not make it the installer's.
		const isOwnFolder = (folder: string): boolean => {
			const own = fs.lstatSync(folder, { throwIfNoEntry: false });
			if (own === undefined || own.isSymbolicLink() || !own.isDirectory()) return false;
			const real = realPathOrNull(folder);
			return real !== null && samePath(real, resolved) && !isUnityMcpSkillSource(real);
		};
		if (otherHostSkillFolders(hostRoot, target).some(isOwnFolder)) return null;
		return { bundled: false, note: `${target} is a link to ${resolved}, so the skill was left as it is. Update that copy yourself, or replace the link with a plain folder to let the installer manage it.` };
	}
	if (resolved !== null && isUnityMcpSkillSource(resolved)) {
		return { bundled: false, note: `${target} resolves to ${resolved}, the skill folder of a unity-mcp checkout or install, so the skill was left as it is.` };
	}
	return null;
}

/** The other skills-dir hosts' skill folders in this host root, as written (not resolved). */
function otherHostSkillFolders(hostRoot: string, target: string): string[] {
	return HOST_TARGETS
		.filter((other) => other.skillDelivery === "skills-dir")
		.map((other) => hostSkillPath(hostRoot, other))
		.filter((folder) => !samePath(folder, target));
}

/**
 * The folder a dangling skill-folder link names, when that is another host's
 * skill folder in this project that does not exist yet (.claude/skills/unity-mcp
 * linked to the .agents/skills/unity-mcp a Codex install creates); otherwise null.
 */
function missingOwnLinkTarget(hostRoot: string, target: string): string | null {
	let named: string;
	try {
		named = path.resolve(path.dirname(target), fs.readlinkSync(target));
	} catch {
		return null;
	}
	if (fs.lstatSync(named, { throwIfNoEntry: false }) !== undefined) return null;
	return otherHostSkillFolders(hostRoot, target).some((folder) => samePath(folder, named)) ? named : null;
}

/** True for `<package>/skills/unity-mcp` of a unity-mcp package. */
function isUnityMcpSkillSource(dir: string): boolean {
	if (path.basename(dir) !== "unity-mcp" || path.basename(path.dirname(dir)) !== "skills") return false;
	try {
		const manifest = JSON.parse(fs.readFileSync(path.join(dir, "..", "..", "package.json"), "utf8")) as { name?: unknown };
		return manifest.name === "unity-mcp";
	} catch {
		return false;
	}
}

/**
 * What syncFolder did, or with apply:false would do. Paths are relative to
 * the target, with forward slashes.
 */
interface FolderSyncReport {
	lineEndingOnly: string[];
	/** Files written: new, changed, or spelled in another case before. */
	written: string[];
	/** Files whose name and bytes already matched: left untouched, with their file times. */
	unchanged: number;
	/** Entries the source lacks, removed with what they hold. */
	removed: string[];
	/** Folders spelled in another case, renamed to the shipped spelling. */
	renamed: string[];
	/** Links among the entries, left as they are. */
	linked: string[];
	/** Dropped entries that could not be removed while in use. */
	inUse: string[];
	/** Folders spelled in another case that could not be renamed while in use; what they hold was still synced. */
	caseKept: string[];
}

/** Whether a sync wrote, removed or renamed anything (or would). */
function folderSyncChanged(report: FolderSyncReport): boolean {
	return report.written.length + report.removed.length + report.renamed.length > 0;
}

/**
 * Makes the folder `target` match `source`, and with `apply: false` only
 * reports what that would change. A file whose exact name, kind (a regular
 * file, not a link) and bytes already match is left untouched, file times
 * included, so a tool that compares file times with its last build (Unity's
 * script compile) sees only what changed. Any other file is removed and
 * written anew, so a read-only file is replaced, a hard link is not written
 * through, a name spelled in another case gets the shipped spelling, and the
 * new file carries the time it was written: never older than the last build.
 * A shipped folder spelled in another case (a case-insensitive volume keeps
 * "Domains" for the shipped "domains") is renamed to the shipped spelling. A
 * link among the entries, shipped or not, is left as it is and reported.
 * Entries the source lacks are removed with what they hold (a link inside one
 * is unlinked, not followed), except at the top when `keepTopExtras` is set
 * (what a user keeps beside SKILL.md); one still in use (on Windows, a file
 * open elsewhere or a shell's working directory) is reported rather than
 * failing the sync. A file that cannot be replaced throws.
 */
function syncFolder(source: string, target: string, options: { keepTopExtras: boolean; apply?: boolean }): FolderSyncReport {
	const report: FolderSyncReport = { written: [], lineEndingOnly: [], unchanged: 0, removed: [], renamed: [], linked: [], inUse: [], caseKept: [] };
	syncFolderInto(source, target, "", options.keepTopExtras, options.apply !== false, report);
	return report;
}

/** dev:ino of an entry, not following a link; null where the file system gives no inode number. */
function entryIdentity(p: string): string | null {
	const stat = fs.lstatSync(p, { bigint: true, throwIfNoEntry: false });
	return stat === undefined || stat.ino === 0n ? null : `${stat.dev}:${stat.ino}`;
}

/** The entries of a folder as spelled on disk; none when it does not exist (yet) or is no folder. */
function namesIn(dir: string): Set<string> {
	try {
		return new Set(fs.readdirSync(dir));
	} catch {
		return new Set();
	}
}

/**
 * How `wanted`, which a case-insensitive volume found in `dir`, is spelled
 * there: the other-case entry that is the same file system object.
 */
function spelledOnDisk(dir: string, names: ReadonlySet<string>, wanted: string): string | null {
	const identity = entryIdentity(path.join(dir, wanted));
	for (const name of names) {
		if (name === wanted || name.toLowerCase() !== wanted.toLowerCase()) continue;
		if (identity === null || entryIdentity(path.join(dir, name)) === identity) return name;
	}
	return null;
}

function syncFolderInto(source: string, target: string, rel: string, keepExtras: boolean, apply: boolean, report: FolderSyncReport): void {
	if (apply) fs.mkdirSync(target, { recursive: true });
	// Exact spellings: lstat alone finds "foo.cs" for "Foo.cs" on a case-insensitive volume.
	const onDisk = namesIn(target);
	const shipped = new Set<string>();
	// What the shipped entries are on disk: on a case-insensitive volume (Windows,
	// macOS) a folder kept as "Domains" serves the shipped "domains" and is no extra.
	const shippedIdentities = new Set<string>();
	for (const entry of fs.readdirSync(source, { withFileTypes: true })) {
		shipped.add(entry.name);
		const from = path.join(source, entry.name);
		const to = path.join(target, entry.name);
		const entryRel = rel === "" ? entry.name : `${rel}/${entry.name}`;
		// An empty listing: the folder is new, or (planning) not a folder yet, which lstat below would trip over.
		const existing = onDisk.size === 0 ? undefined : fs.lstatSync(to, { throwIfNoEntry: false });
		if (existing?.isSymbolicLink()) {
			report.linked.push(entryRel);
		} else if (entry.isDirectory()) {
			if (existing !== undefined && !existing.isDirectory()) {
				if (apply) fs.rmSync(to, { force: true });
				report.removed.push(entryRel);
			} else if (existing !== undefined && !onDisk.has(entry.name)) {
				const spelled = spelledOnDisk(target, onDisk, entry.name);
				if (spelled !== null && !apply) {
					report.renamed.push(entryRel);
				} else if (spelled !== null) {
					try {
						fs.renameSync(path.join(target, spelled), to);
						report.renamed.push(entryRel);
					} catch {
						// In use (a shell's working directory on Windows): keep the spelling, still sync what it holds.
						report.caseKept.push(entryRel);
					}
				}
			}
			syncFolderInto(from, to, entryRel, false, apply, report);
		} else {
			const bytes = fs.readFileSync(from);
			// A CRLF copy can be at most twice as long. Avoid loading large unrelated files.
			const previous = existing?.isFile() && onDisk.has(entry.name) && existing.size <= bytes.length * 2
				&& existing.size * 2 >= bytes.length ? fs.readFileSync(to) : undefined;
			if (previous?.equals(bytes)) {
				report.unchanged++;
			} else {
				if (previous && !bytes.includes(0) && !previous.includes(0) && isUtf8(bytes) && isUtf8(previous)
					&& previous.toString().replaceAll("\r\n", "\n") === bytes.toString().replaceAll("\r\n", "\n")) {
					report.lineEndingOnly.push(entryRel);
				}
				if (apply) {
					if (existing !== undefined) fs.rmSync(to, { recursive: true, force: true, maxRetries: 3 });
					// Written, not copied: the file gets the time of this write (a copy keeps the
					// source's time on Windows and macOS) and not the source's read-only attribute.
					fs.writeFileSync(to, bytes);
				}
				report.written.push(entryRel);
			}
		}
		const identity = apply || existing !== undefined ? entryIdentity(to) : null;
		if (identity !== null) shippedIdentities.add(identity);
	}
	if (keepExtras) return;
	for (const name of apply ? fs.readdirSync(target) : onDisk) {
		if (shipped.has(name)) continue;
		const extra = path.join(target, name);
		const identity = entryIdentity(extra);
		if (identity !== null && shippedIdentities.has(identity)) continue;
		const extraRel = rel === "" ? name : `${rel}/${name}`;
		if (fs.lstatSync(extra).isSymbolicLink()) {
			report.linked.push(extraRel);
			continue;
		}
		if (!apply) {
			report.removed.push(extraRel);
			continue;
		}
		try {
			fs.rmSync(extra, { recursive: true, force: true, maxRetries: 3 });
			report.removed.push(extraRel);
		} catch {
			report.inUse.push(extraRel);
		}
	}
}

/** What a sync left that the caller should hear about: links, entries in use, spellings it could not fix. `what` names the shipped folder. */
function syncReportNote(report: FolderSyncReport, target: string, what = "the skill"): string | undefined {
	const sentences: string[] = [];
	if (report.linked.length > 0) {
		const one = report.linked.length === 1;
		sentences.push(`${report.linked.join(", ")} in ${target} ${one ? "is a link" : "are links"}, so the installer left ${one ? "it as it is" : "them as they are"}.`);
	}
	if (report.inUse.length > 0) {
		const one = report.inUse.length === 1;
		sentences.push(`${report.inUse.join(", ")} in ${target} ${one ? "is" : "are"} no longer part of ${what} but could not be removed while in use; a later reinstall removes ${one ? "it" : "them"}.`);
	}
	if (report.caseKept.length > 0) {
		const one = report.caseKept.length === 1;
		sentences.push(`${report.caseKept.join(", ")} in ${target} ${one ? "is" : "are"} spelled in another case on disk and could not be renamed while in use; ${one ? "its" : "their"} files were updated, and a later reinstall fixes the spelling.`);
	}
	return sentences.length > 0 ? sentences.join(" ") : undefined;
}

/**
 * Copies the bundled UnityWorker agent definition into the host's agents
 * directory. Only Copilot needs it: its subagents get NO MCP tool access
 * unless the .agent.md `tools:` allowlist grants it. Claude Code subagents
 * inherit the parent session's MCP tools, and Cursor has no subagent concept —
 * both are skipped rather than shipped a file that solves nothing.
 *
 * Never overwrites an existing (possibly project-tuned) agent.
 */
export function installWorkerAgentForHost(
	hostRoot: string,
	host: HostTarget,
): { installed: boolean; skipped?: boolean; agentPath?: string; warning?: string; note?: string } {
	if (!host.agentSourceFile || !host.agentTargetRelPath) {
		return {
			installed: false,
			skipped: true,
			note: host.noAgentReason ?? `${host.label} needs no worker agent.`,
		};
	}

	try {
		const source = path.join(workerAgentSourceDir, host.agentSourceFile);
		if (!fs.existsSync(source)) {
			return { installed: false, warning: `Bundled ${host.agentSourceFile} not found next to the server; skipping agent install.` };
		}
		const targetPath = hostAgentPath(hostRoot, host);
		if (!targetPath) return { installed: false, skipped: true };

		if (fs.existsSync(targetPath)) {
			// Not a problem — the file may be project-tuned. A note, so a
			// re-install of an already-set-up project reports no warnings.
			return { installed: false, agentPath: targetPath, note: `${path.basename(targetPath)} already exists; left untouched.` };
		}
		fs.mkdirSync(path.dirname(targetPath), { recursive: true });
		fs.copyFileSync(source, targetPath);
		return { installed: true, agentPath: targetPath };
	} catch (err) {
		const msg = err instanceof Error ? err.message : String(err);
		return { installed: false, warning: `Failed to install worker agent for ${host.label}: ${msg}` };
	}
}

export interface InstallPackageOptions {
	/** Home/%APPDATA%/… for user-level paths, plugin settings and home markers. Tests inject a temp dir. */
	env?: HostEnv;
	/** The Claude Code plugin cache folder the server runs from (null: none). Tests inject it; otherwise detected. */
	pluginCache?: string | null;
}

export async function installPackage(args: JsonObject, options: InstallPackageOptions = {}): Promise<unknown> {
	const packageInfo = loadPackageInfo();
	const project = resolveProjectContext(
		getRequiredStringArg(args, "projectPath"),
		getOptionalStringArg(args, "hostRoot"),
	);
	const hostEnv = options.env ?? defaultHostEnv();
	const selection = parseHostSelection(args.hosts, () => detectHosts({ hostRoot: project.hostRoot, homeDir: hostEnv.homeDir }));
	const dryRun = getBooleanArg(args, "dryRun", false);
	const allowDuplicate = getBooleanArg(args, "allowDuplicate", false);
	const force = getBooleanArg(args, "force", false);
	const configureWorkspaceMcp = getBooleanArg(args, "configureWorkspaceMcp", true);
	const backupExistingPlugin = getBooleanArg(args, "backupLegacyPlugin", true);
	const installSkill = getBooleanArg(args, "installAgentSkill", true);
	const sourceGiven = typeof args.source === "string";
	const useGithub = sourceGiven && args.source === "github";
	const warnings: string[] = [];
	const notes: string[] = [];

	const manifest = readJsonFile(project.manifestPath);
	const dependencies = isRecord(manifest.dependencies) ? { ...manifest.dependencies } : {};
	const localReference = computePackageReference(project.packagesDir, packageInfo.packageDir);
	// Pinned to the bundled release, so a server installs the Unity package of its own release.
	const githubReference = githubPackageReference(packageInfo.version);
	const previousEntry = dependencies[packageInfo.name];
	const previousReference = typeof previousEntry === "string" ? previousEntry : null;
	const previousSource = classifyPackageSource(project.packagesDir, packageInfo.name, previousReference, localReference);
	const previousGit = previousSource === "github" && previousReference !== null ? parseUnityPackageGitUrl(previousReference) : null;
	// Claude Code's plugin cache: a per-version folder it removes after a plugin update.
	const pluginCache = options.pluginCache !== undefined ? options.pluginCache : claudePluginCacheFolder(serverRoot, hostEnv.vars);
	// A version an update replaced: Claude Code marks its folder and removes it once no session runs from it.
	const pluginVersionFolder = pluginCache !== null ? claudePluginCacheVersionFolder(pluginCache) : null;
	const replacedPluginCopy = pluginVersionFolder !== null && fs.existsSync(path.join(pluginVersionFolder, CLAUDE_PLUGIN_ORPHANED_MARKER)) ? pluginVersionFolder : null;
	let manifestPinsThisRelease = false;

	// A registry pin, a git URL or an embedded copy is how a team shares the
	// plugin; a file: path into this clone would break everyone else's checkout (and CI).
	let packageReference: string | null;
	if (!sourceGiven && (previousSource === "registry" || previousSource === "embedded" || previousSource === "github")) {
		packageReference = previousReference;
		if (previousSource === "registry") {
			notes.push(`Kept the registry install (${previousReference}) in Packages/manifest.json. Pass source:"local" or source:"github" to replace it.`);
		} else if (previousSource === "embedded") {
			notes.push(`Kept the embedded package under Packages/${packageInfo.name}; it overrides any manifest entry, so the manifest was left unchanged.`);
		} else {
			notes.push(pluginCache !== null
				? `Kept the git URL install (${previousReference}) in Packages/manifest.json.`
				: `Kept the git URL install (${previousReference}) in Packages/manifest.json. Pass source:"local" to replace it with a file: path to this server's folder.`);
			const pinNote = gitPinNote(previousGit, packageInfo.version);
			if (pinNote) notes.push(pinNote);
		}
	} else {
		const githubByDefault = !sourceGiven && pluginCache !== null;
		const wantGithub = useGithub || githubByDefault;
		// An equivalent URL already pinned to this release stays as it is written.
		const sameRelease = wantGithub && previousGit !== null
			&& packageInfo.version !== null && previousGit.revision === releaseTag(packageInfo.version);
		packageReference = !wantGithub ? localReference : sameRelease ? previousReference : githubReference;
		manifestPinsThisRelease = githubByDefault && previousReference !== packageReference;
		if (githubByDefault) {
			notes.push(`This server runs from Claude Code's plugin cache (${pluginCache}), a per-version folder that Claude Code removes some days after a plugin update, so the package is installed from this release's git URL (${githubReference}) rather than a file: path into that folder. Pass source:"local" to reference the plugin folder anyway, and run unity_install_package again with source:"local" after each plugin update.`);
		} else if (!wantGithub && pluginCache !== null) {
			warnings.push(`${localReference} points into Claude Code's plugin cache (${pluginCache}), a per-version folder that Claude Code removes some days after a plugin update; the reference breaks then. Run unity_install_package again with source:"local" after each plugin update, or use source:"github".`);
		}
		const crossDrive = wantGithub ? null : crossDriveReferenceWarning(localReference);
		if (crossDrive) warnings.push(crossDrive);
		if (previousSource === "registry") {
			warnings.push(`Replaced the registry install (${previousReference}) with ${packageReference}. Other checkouts of this project may not be able to resolve it.`);
		} else if (previousSource === "github" && !wantGithub) {
			warnings.push(`Replaced the git URL install (${previousReference}) with ${packageReference}. A file: path works only where this server sits at the same place, so other checkouts of this project may not be able to resolve it.`);
		} else if (sameRelease) {
			notes.push(`Packages/manifest.json already installs this release from its git URL (${previousReference}); left unchanged.`);
		} else if (previousSource === "github" && previousReference !== packageReference && !dryRun) {
			notes.push(`Moved the git URL install from ${previousReference} to ${packageReference}. Unity fetches that release when it resolves packages again.`);
		}
		if (previousReference !== packageReference) {
			dependencies[packageInfo.name] = packageReference;
			manifest.dependencies = dependencies;
			if (dryRun) {
				notes.push(`dryRun: would set ${packageInfo.name} to ${packageReference} in Packages/manifest.json.`);
			} else {
				writeJsonFile(project.manifestPath, manifest);
			}
		}
	}

	let embeddedPackage: EmbeddedPackageUpdate | null = null;
	if (previousSource === "embedded") {
		const embeddedVersion = readEmbeddedPackageVersion(project.packagesDir, packageInfo.name);
		const behind = embeddedVersion !== null && packageInfo.version !== null
			&& compareVersions(embeddedVersion, packageInfo.version) < 0;
		if (getBooleanArg(args, "updateEmbedded", false) && dryRun) {
			const newer = embeddedVersion !== null && packageInfo.version !== null
				&& compareVersions(embeddedVersion, packageInfo.version) > 0;
			if (newer && !force) {
				embeddedPackage = { previousVersion: embeddedVersion, version: embeddedVersion, updated: false };
				notes.push(`dryRun: would leave the embedded package ${embeddedVersion} alone — it is newer than the bundled ${packageInfo.version} (force:true downgrades it).`);
			} else {
				// Compares only: files counts what the update would write, remove and leave alone.
				embeddedPackage = updateEmbeddedPackage(project, packageInfo, { force, dryRun: true });
				const files = embeddedPackage.files;
				if (embeddedPackage.warning) notes.push(`dryRun: ${embeddedPackage.warning}`);
				if (files) {
					notes.push(files.written + files.removed + (files.renamed ?? 0) > 0
						? `dryRun: would update the embedded package ${embeddedVersion ?? "(unknown version)"} to ${packageInfo.version}: ${describeEmbeddedFiles(files, true)}.`
						: `dryRun: the embedded package already matches the bundled ${packageInfo.version}; nothing would be written.`);
				}
			}
		} else if (getBooleanArg(args, "updateEmbedded", false)) {
			// A tracked, clean copy is restorable from git; anything else is
			// backed up first (decided inside updateEmbeddedPackage).
			embeddedPackage = updateEmbeddedPackage(project, packageInfo, { force });
			if (embeddedPackage.warning) warnings.push(embeddedPackage.warning);
			if (embeddedPackage.updated && embeddedPackage.files) {
				const why = embeddedPackage.gitState === "dirty" ? " (it had uncommitted or untracked changes)"
					: embeddedPackage.gitState === "untracked" ? " (it is not tracked by git)"
					: embeddedPackage.gitState === "no-git" ? " (no git repository covers it)" : "";
				notes.push(`Updated the embedded package ${embeddedVersion ?? "(unknown version)"} to ${packageInfo.version}: ${describeEmbeddedFiles(embeddedPackage.files)}. Files whose bytes already matched keep their file times, so the editor recompiles only the assemblies whose files changed, and those that depend on them${embeddedPackage.backupDir ? `; the old copy is in ${embeddedPackage.backupDir}${why}` : "; it was tracked and clean in git, so history is the backup"}. An open editor reimports it and reloads the bridge.`);
			} else if (embeddedPackage.files) {
				notes.push(`The embedded package already matches the bundled ${packageInfo.version}; nothing was written.`);
			}
		} else {
			embeddedPackage = { previousVersion: embeddedVersion, version: embeddedVersion, updated: false };
			if (behind) {
				warnings.push(`The embedded package is ${embeddedVersion}, older than the bundled ${packageInfo.version}. Pass updateEmbedded:true to replace it.`);
			}
		}
	}

	let backupDir: string | null = null;
	if (fs.existsSync(project.legacyPluginDir)) {
		if (backupExistingPlugin && dryRun) {
			notes.push("dryRun: would move the legacy Assets/Plugins/UnityMCP directory into .unity-mcp-backups.");
		} else if (backupExistingPlugin) {
			backupDir = backupLegacyPlugin(project);
		} else {
			warnings.push("Legacy Assets/Plugins/UnityMCP directory was left in place");
		}
	}

	const wantWorkerAgent = getBooleanArg(args, "installWorkerAgent", true);
	const hostResults: JsonObject[] = [];

	const coexistence: CoexistenceFinding[] = [];
	const coexistenceSeen = new Set<string>();
	// Several hosts share one skill folder (.agents/skills: Codex, Gemini,
	// Antigravity, Zed, Windsurf, Cline; .github/skills: VS Code, Copilot CLI).
	const deliveredSkills = new Map<string, string>();
	const deliveredAgents = new Set<string>();
	const ownClaudePluginId = enabledOwnClaudePluginId(project.hostRoot, hostEnv);
	const ownClaudePlugin = ownClaudePluginId !== null;
	// Hosts whose entry now starts the server from Claude Code's plugin cache.
	const pluginCacheEntries: string[] = [];

	for (const hostId of selection.hosts) {
		const host = getHostTarget(hostId);
		const mcpConfigPath = hostConfigPath(project.hostRoot, host, hostEnv);
		const entry: JsonObject = { host: host.id, label: host.label, scope: host.scope, mcpConfigPath };
		// One host's EPERM (a read-only or locked file) must not abort the
		// hosts after it: report it on that host and carry on.
		try {
			installForHost(host, mcpConfigPath, entry);
		} catch (error) {
			const message = error instanceof Error ? error.message : String(error);
			entry.error = message;
			warnings.push(`${host.label}: ${message}`);
		}
		hostResults.push(entry);
	}

	function installForHost(host: HostTarget, mcpConfigPath: string, entry: JsonObject): void {
		let ownName: string | undefined;

		if (!configureWorkspaceMcp) {
			entry.mcpUpdated = false;
			entry.mcpChanged = false;
		} else if (host.scope === "user" && !selection.explicit.includes(host.id)) {
			// Detected (e.g. the connected client), not named: a machine-wide
			// file is never edited on a guess.
			entry.mcpUpdated = false;
			entry.mcpChanged = false;
			entry.mcpSkipped = `${host.label} keeps its MCP config in a machine-wide file (${mcpConfigPath}); it is only written when named: hosts:["${host.id}"].`;
			notes.push(entry.mcpSkipped as string);
		} else {
			const result = updateHostMcpConfig(project.hostRoot, host, project.projectPath, force, { env: hostEnv, dryRun, allowDuplicate });
			ownName = result.updated || result.changed ? result.entryName : undefined;
			if (pluginCache !== null && (result.updated || result.changed)) pluginCacheEntries.push(`${host.label} (${result.path})`);
			entry.mcpUpdated = result.updated;
			entry.mcpChanged = result.changed;
			entry.entryName = result.entryName;
			if (result.backupPath) entry.mcpBackupPath = result.backupPath;
			if (result.preview !== undefined) entry.mcpPreview = result.preview;
			if (result.warning) warnings.push(result.warning);
			if (result.skipped) {
				entry.mcpSkipped = result.skipped;
				notes.push(result.skipped);
			}
			if (result.entryNameReason === "per-project") {
				notes.push(`${host.label}: "unity-mcp" in ${mcpConfigPath} already serves another project, so this project got its own entry "${result.entryName}" (each pins its own UNITY_PROJECT_PATH). The host lists one unity-mcp server per project; disable the ones you are not using.`);
			}
			if (host.installNote && (result.updated || result.changed)) notes.push(`${host.label}: ${host.installNote}`);
		}

		for (const finding of scanHostForOtherUnityServers(project.hostRoot, host, hostEnv, project.projectPath, ownName)) {
			const key = `${finding.configPath.toLowerCase()}|${finding.server}`;
			if (coexistenceSeen.has(key)) continue;
			coexistenceSeen.add(key);
			coexistence.push(finding);
		}

		if (installSkill) {
			const target = host.skillDelivery === "none" ? null : hostSkillPath(project.hostRoot, host);
			const pathKey = host.skillDelivery !== "skills-dir" ? "rulesPath" : "skillPath";
			if (host.id === "claude" && ownClaudePlugin && !allowDuplicate) {
				entry.skillSkipped = `The unity-mcp Claude Code plugin (${ownClaudePluginId}) already ships the skill; a .claude/skills copy would load it twice.`;
			} else if (target === null) {
				entry.skillSkipped = host.noSkillReason;
				if (host.noSkillReason) notes.push(host.noSkillReason);
			} else if (deliveredSkills.has(target)) {
				entry[pathKey] = deliveredSkills.get(target);
			} else if (dryRun) {
				// Preview the same skip a real run makes for a linked skill folder.
				const linked = host.skillDelivery === "skills-dir" ? linkedSkillFolder(project.hostRoot, host, skillSourceDir) : null;
				if (linked && !linked.bundled) {
					entry.skillSkipped = linked.note;
				} else {
					entry[pathKey] = host.skillDelivery === "skills-dir" ? path.join(target, "SKILL.md") : target;
					deliveredSkills.set(target, entry[pathKey] as string);
				}
				if (linked && !notes.includes(linked.note)) notes.push(linked.note);
			} else {
				const result = installSkillForHost(project.hostRoot, host);
				if (result.referencesPath) entry.skillReferencesPath = result.referencesPath;
				if (result.skillPath) {
					entry[pathKey] = result.skillPath;
					deliveredSkills.set(target, result.skillPath);
				}
				if (result.skipped && result.note) entry.skillSkipped = result.note;
				if (result.note && !notes.includes(result.note)) notes.push(result.note);
				if (result.warning) warnings.push(result.warning);
			}
		}

		if (wantWorkerAgent) {
			const target = hostAgentPath(project.hostRoot, host);
			if (target && deliveredAgents.has(target)) {
				entry.agentPath = target;
			} else if (target && dryRun) {
				entry.agentPath = target;
				deliveredAgents.add(target);
			} else {
				const result = installWorkerAgentForHost(project.hostRoot, host);
				if (result.agentPath) {
					entry.agentPath = result.agentPath;
					deliveredAgents.add(result.agentPath);
				}
				if (result.warning) warnings.push(result.warning);
				// "This host doesn't need one" is not a problem, so it stays out of
				// warnings — a clean Cursor install should report zero.
				if (result.note) notes.push(result.note);
			}
		}

		if (host.id === "codex") {
			const networkAccess = codexNetworkAccessEnabled([
				path.join(codexHomeDir(hostEnv), "config.toml"),
				hostConfigPath(project.hostRoot, host, hostEnv),
			]);
			if (networkAccess !== true) {
				notes.push("Codex: MCP servers run outside Codex's sandbox, so unity-mcp reaches the editor over loopback as configured. Only the out-of-band CLI (node <server>/bin/cli.cjs), when an agent runs it from Codex's sandboxed shell, needs [sandbox_workspace_write] network_access = true in config.toml — a security setting this installer does not change.");
			}
		}
	}

	for (const finding of coexistence) {
		// Competing bridges and duplicates are warnings; a coexisting
		// skills-only plugin, or our own plugin we just deferred to, is a note.
		(COEXISTENCE_WARN_KINDS.has(finding.kind) ? warnings : notes).push(`${finding.host}: ${finding.advice}`);
	}
	if (replacedPluginCopy !== null && (pluginCacheEntries.length > 0 || manifestPinsThisRelease)) {
		const written = [
			...(pluginCacheEntries.length > 0 ? [`the MCP entries written for ${pluginCacheEntries.join(", ")} stop working then`] : []),
			...(manifestPinsThisRelease ? [`Packages/manifest.json now pins this older release`] : []),
		];
		warnings.push(`This session runs a version of the unity-mcp Claude Code plugin that an update replaced (${replacedPluginCopy} holds ${CLAUDE_PLUGIN_ORPHANED_MARKER}). Claude Code removes that folder some days after the update, once no session runs from it, so ${written.join(", and ")}. Restart Claude Code and run unity_install_package again with the same hosts.`);
	} else if (pluginCacheEntries.length > 0) {
		warnings.push(`The MCP entries for ${pluginCacheEntries.join(", ")} start the server from Claude Code's plugin cache (${pluginCache}), a per-version folder that Claude Code removes some days after a plugin update; they stop working then. Run unity_install_package again with the same hosts after each plugin update (it repoints these entries at the new version), or point them at a clone of the repository.`);
	}

	if (project.hostRootIsRepoRoot) {
		notes.push(`Editor config was written to the repository root (${project.hostRoot}) rather than the Unity project folder, because that is the folder your editor opens. UNITY_PROJECT_PATH in the server entry points the bridge at ${project.projectPath}.`);
	}
	if (selection.hosts.includes("claude") && !(ownClaudePlugin && !allowDuplicate)) {
		notes.push(".mcp.json sits at the project root and is usually git-tracked; Claude Code asks you to approve a project-scope server the first time it loads.");
	}
	if (selection.detection?.source === "default") {
		notes.push(`No editor markers found — configured ${getHostTarget("vscode").label} only. Pass hosts:["cursor"], hosts:["claude"], hosts:["codex"] or hosts:"all" to wire the others.`);
	}
	if (dryRun) {
		notes.push("dryRun: nothing was written. mcpPreview shows each entry that would change.");
	}

	// The legacy flat fields keep their meaning for anything already reading
	// them: the VS Code entry when it was configured, else the first host.
	const legacy = hostResults.find((h) => h.host === "vscode") ?? hostResults[0];

	return {
		projectPath: project.projectPath,
		manifestPath: project.manifestPath,
		packageName: packageInfo.name,
		previousPackageReference: previousReference,
		installedPackageReference: packageReference,
		embeddedPackage,
		legacyPluginBackupDir: backupDir,
		hostRoot: project.hostRoot,
		hostRootIsRepoRoot: project.hostRootIsRepoRoot,
		selectedHosts: selection.hosts,
		hostDetection: selection.detection ?? null,
		hosts: hostResults,
		coexistence,
		...(dryRun && { dryRun: true }),
		workspaceMcpPath: (legacy?.mcpConfigPath as string) ?? project.vscodeMcpPath,
		workspaceMcpUpdated: Boolean(legacy?.mcpUpdated),
		agentSkillPath: (legacy?.skillPath as string) ?? (legacy?.rulesPath as string) ?? null,
		workerAgentPath: (legacy?.agentPath as string) ?? null,
		notes,
		warnings,
		nextStep: "Open the Unity project and wait for package import and script compilation.",
	};
}

/**
 * How the pipeline tool finds the project whose `Library/Pipeline` descriptor
 * to read: the scope (explicit or implicit), else what the connected editor
 * reported, else the sole live port file's project among those the bridge
 * would use. None while a hold stands (PROJECT_SCOPE_RELEASED): pipeline:*
 * calls never reach another project's editor either.
 */
export function pipelineDepsFor(bridge: UnityBridge): PipelineToolDeps {
	return {
		resolveProjectPath: () => {
			// A binding whose folder is gone is dropped first, as before a bridge call.
			bridge.checkBoundProject();
			if (bridge.scopeReleasedHold) return undefined;
			if (bridge.scopeProject) return bridge.scopeProject;
			if (bridge.projectFromWelcome) return bridge.projectFromWelcome;
			const live = scanPortFiles().filter((f) => typeof f.project === "string" && f.project.length > 0 && !bridge.isUnusablePortFile(f));
			return live.length === 1 ? live[0].project : undefined;
		},
	};
}

export interface LocalToolRegistryOptions {
	disabledTools?: ReadonlySet<string>;
	/** A one-shot status/list call has no subsequent poll to collect a pending desktop scan. */
	awaitPlayerFirewallOnStatus?: boolean;
	/**
	 * The MCP server's tool-profile controls (src/tool-surface.ts). Without
	 * them (CLI, README generator) unity_manage_tools reports that there is no
	 * advertised list and unity_get_status omits toolProfile.
	 */
	toolSurface?: {
		manage: (args: JsonObject) => Promise<unknown>;
		describe: () => unknown;
	};
	/** Host-side editor presence for status/doctor (tests inject one; default probeUnityPresence). */
	editorPresence?: () => Promise<UnityPresence>;
	/**
	 * What this server process loaded at start, for unity_get_status serverProcess
	 * and the doctor's server-process check. Default: the build src/server.ts
	 * recorded; the CLI records none (it runs the files on disk at every call), so
	 * it reports neither. Tests inject one, or null.
	 */
	runningBuild?: RunningBuild | null;
}

/**
 * unity_job status / cancel (and each poll of wait): the editor's answer, a
 * JOB_NOT_FOUND that says where the job lives, or the host-side answer while
 * the bridge is down (job-fallback.ts).
 */
async function jobAnswer(
	bridge: UnityBridge,
	action: "status" | "cancel",
	jobId: string,
	options: { signal?: AbortSignal; reconnectWaitMs?: number } = {},
): Promise<unknown> {
	try {
		const answer = action === "cancel" ? await bridge.jobCancel(jobId) : await bridge.jobStatus(jobId, options);
		if (!isJobNotFound(answer)) return answer;
		// A job lives in the editor that ran it. If this process saw it in another
		// project's editor, or another live project's Temp/UnityMCP holds it, say
		// which instead of a bare "not found".
		const editorProject = bridge.editorProject;
		if (!editorProject) return annotateJobNotFound(answer, null, jobId);
		const known = bridge.knownJob(jobId);
		// The editor's own folder under another spelling (a junction-bound scope) is no other project.
		const elsewhere = known?.project && !sameProjectFolder(known.project, editorProject)
			? known.project
			: locateJobProject(jobId, [...scanPortFiles().map((f) => f.project), bridge.scopeProject]
				.filter((p) => !p || !sameProjectFolder(p, editorProject)));
		if (elsewhere) throw jobProjectMismatchError(jobId, elsewhere, editorProject, known);
		return annotateJobNotFound(answer, editorProject, jobId);
	} catch (error) {
		if (!(error instanceof BridgeDisconnectedError)) throw error;
		const input = { error, outage: bridge.outage, editorState: scopedPortFileState(bridge) };
		return action === "cancel"
			? jobCancelFallback(jobId, input, bridge.knownJob(jobId))
			: jobStatusFallback(jobId, input, bridge.knownJob(jobId));
	}
}

/**
 * unity_job: status / wait / cancel / list. Every answer names the editor it
 * came from (routedTo), and every job in it carries terminal, plus next while
 * it is not terminal (job-state.ts).
 */
async function unityJob(bridge: UnityBridge, args: JsonObject, context?: LocalToolContext): Promise<unknown> {
	const action = getOptionalStringArg(args, "action") ?? "status";
	const jobId = getOptionalStringArg(args, "jobId");
	if (action !== "list" && !jobId) throw new Error(`unity_job ${action} requires jobId (from the detached call's result, or unity_job {action:"list"}).`);
	const routed = <T>(answer: T): T => withRoutedTo(answer, bridge.routedTo);
	if (action === "list") {
		try {
			const listed = withJobListContract(await bridge.jobList());
			return routed(bridge.editorProject && listed && typeof listed === "object" && !Array.isArray(listed)
				? { ...(listed as JsonObject), editorProject: bridge.editorProject }
				: listed);
		} catch (error) {
			if (!(error instanceof BridgeDisconnectedError)) throw error;
			return routed(withJobListContract(jobListFallback({ error, outage: bridge.outage, editorState: scopedPortFileState(bridge) }, bridge.knownJobs())));
		}
	}
	if (action === "wait") {
		// Polls what status answers; only the wait honours the client's cancel, never the job.
		return routed(withResultReport(withJobContract(await waitForJob(jobId!, {
			timeoutMs: jobWaitTimeoutMs(args.timeoutMs),
			poll: async (signal, reconnectWaitMs) => withJobContract(await jobAnswer(bridge, "status", jobId!, { signal, reconnectWaitMs })),
			...(context?.signal && { signal: context.signal }),
			...(context?.onProgress && { onProgress: context.onProgress }),
		}))));
	}
	// A cut run_command result is reported at the job answer's top too (withResultReport).
	return routed(withResultReport(withJobContract(await jobAnswer(bridge, action === "cancel" ? "cancel" : "status", jobId!))));
}

/** unity_player_command's reference text: what each built-in command takes and answers. */
const PLAYER_COMMAND_DETAILS = "Built-ins: player_ugui_query (Button survey or type Text with exact name, optional document = Canvas path), player_ugui_click (name and document, optional element path, synthetic Button.OnPointerClick, requires a reachable center), player_info (scene, fps, resolution, window focus / Run In Background, supported features, uiInputRoute = the EventSystem input module the UI follows); player_logs (count, afterSeq, types); player_inspect (read-only exact scene/path/name/id/component filters and exposed values); player_network_status (list channels or read channel counters); player_network (use unity_network_simulation for bounded leases); player_ui_query (UI Toolkit elements of every UIDocument plus panel overlays such as open dropdown rows and tooltips, by element selector or returned path / name / className / text / type, scoped by document or scope — path, document / owner, text (displayed text; still a TextField's string), label (a field's caption), value (the edited value of every field, TextField included), enabled, visible, transparent, imageRect = capture pixels, center = input coordinates); player_ui_click (element / name / text … or x/y, attributed to the owning UIDocument or overlay; mode auto|pointer|click|submit — pointer events targeted at the element whatever the real cursor or window focus, explicit ClickEvent, or focus + NavigationSubmitEvent; reports received events, deliveredTo, clickableInvoked, coveredBy, targetDetached for a popup that dismisses itself, and outcome observed|dispatched|not_delivered with observedBy and the UI change seen after settleFrames); player_ui_scroll (wheel scrolling that works under any EventSystem input module: a UI Toolkit ScrollView by element / name / text gets WheelEvents, a uGUI ScrollRect by gameObject (hierarchy path or name) gets scrollDelta through ExecuteEvents to its IScrollHandler as StandaloneInputModule sends it, and at x/y the EventSystem's topmost hit picks one route, never both; direction, notches; reports route, before/after (scrollOffset, or normalizedPosition + contentPosition), moved, atLimit, outcome; uGUI targets need a build whose player_info features.ugui is true — an older build answers gameObject with INVALID_ARGS or UI_NOT_FOUND: rebuild it); player_ui_key (synthetic UI Toolkit KeyDown / text / KeyUp sent where real keys go — the innermost focused element, a TextField's text editor; typeText types a string; Tab / arrow navigation, navigate next|previous|up|down|left|right, submit, cancel — for UI keys, text and focus, which player_input device state never reaches; sentTo, focusedLeaf, focusedBefore/After, textField {valueBefore, valueAfter, changed, editable}; outcome observed|dispatched|not_delivered, or applied|pending|dispatched_unchanged when typing into a field; an older build ignores typeText → warning or PLAYER_FEATURE_MISSING); player_ui_pointer (UI Toolkit hover, or drag from an element / x,y to toX/toY with pointer capture and the dragged value before/after; always released); player_input (Input System keyboard / mouse on temporary virtual devices, also in an unfocused window: action key_down|key_up|key_press|keys_set|gamepad|mouse_move|mouse_click|mouse_down|mouse_up|mouse_drag|scroll|release_all|status, gamepad {button:DpadDown or South, mode:press|down|up}, {stick:left|right, x, y}, or {trigger:left|right, value}; navigation reports the device and focused element across frames; key/keys, keys_set {keys} = the complete held key set, replaced in ONE state event (released and pressed in the same input update: a direction swap is one call, no frame sees both or neither; [] releases every key; stays held like key_down) or {steps:[{keys, holdFrames|holdMs}], at most 32} applied in order, each acknowledged with frame / ackFrame / readback (before / after held sets reported), holdFrames / holdMs (key_press, mouse_click; from the press), x/y + space, button, toX/toY, deltaY, allowOutside, diagnose, exclusive:true (disable the physical keyboard / mouse / pen / touch for the session; physical pointers are hard-reset as they are disabled and the virtual pointer takes over pointer-position Value actions from the next input update: check player_input_actions activeControl; refused with INPUT_HELD while a virtual mouse button is held); unsupported parameters or out-of-range values fail with INVALID_ARGS; outcome observed|queued|interrupted is device readback, not a UI reaction (INPUT_INTERRUPTED: another keyboard / mouse device became current during a hold; after key_down / mouse_down every pressing or moving call is then refused until key_up / mouse_up / release_all; INPUT_BUSY: another call still holds or sequences input on that device — nothing queued, running names it; status and the other device run alongside (not a call starting or ending exclusive or parking the pointer: that changes both), release_all interrupts; INPUT_OVERRIDDEN: something else changed what a timed hold held — key_press / mouse_click / mouse_drag release what they pressed, keys_set keeps the keys of its step the device still reads); a click, press or scroll outside the game image fails with POINT_OUTSIDE_IMAGE; reports ownership and uiRoute, and pointer results carry uiUnderPointer and uiInputRoute, which warns when a StandaloneInputModule makes the UI follow the OS cursor instead; backgroundBehavior is IgnoreFocus while active and is restored with the devices removed on release_all, after releaseAfterMs idle (1000–600000, default 30 s; not a hold timer) or on quit); player_input_actions (read-only: what game code reading the named InputActions gets this frame, kept apart from raw device state; what the game did with it is its own projections — actions [\"Map/Action\" | \"Action\" | id] (1–16, optional with projections; enabled actions incl. maps built in code, project-wide actions, PlayerInput components, loaded InputActionAssets; a name matching several takes its only enabled match and lists the others in alsoMatched, else AMBIGUOUS_ACTION; ACTION_NOT_FOUND lists similar names; asset = asset name or assetInstanceId): phase, typed value, activeControl path + device (virtual = unity-mcp's own), isPressed / wasPressedThisFrame / wasReleasedThisFrame / wasPerformedThisFrame, boundControls, restrictedToDevices; devices = raw pointer / keyboard state with lastEventTime; ui = a fresh UI Toolkit pick and uGUI raycast at the pointer next to the cached IsPointerOverGameObject; observeFrames 0–120 (0 = one read) samples every frame, refused as capture telemetry; projections = the game's own read-only state registered with PlayerDiagnostics.Register (actions, devices and projections are read together at the bridge's LateUpdate, after the game's Update: same-frame facts; as player_capture telemetry, end of frame); never enables, rebinds or routes anything; an older build answers PLAYER_FEATURE_MISSING); player_capture (composed frame incl. UI Toolkit: inline PNG and/or outputPath, includeInlineImage, maxResolution like camera_capture; the window must be visible but need not be focused — a minimized / hidden window does not present (black or stale frame) and fails with PLAYER_NOT_RENDERING unless allowHidden; a flat one-color frame fails with CAPTURE_BLANK unless allowBlank; telemetry {command, params} samples a read-only project command in the same end-of-frame, and the result carries frame / realtime / gameTime / timeScale); player_capture_burst (a bounded series for short phases: outputDir, frames 1–120, intervalFrames or intervalMs, maxSeconds ≤ 30, telemetry per frame; writes PNGs + burst.json into a new burst-<utc>-<n> folder, never changes timeScale or game state, drops and counts frames rather than stalling the game; the default timeoutMs covers maxSeconds; an older build answers PLAYER_FEATURE_MISSING → rebuild it). Full parameter lists: unity_list_players. Projects add their own commands with [MCPPlayerCommand] on static methods; ReadOnly = true marks one that may be sampled as capture telemetry. Failures return success:false with a code. Every answer carries timing {server: scanMs, verifyMs (processLookupMs = the OS process listing that classifies a failed handshake; proven-stale records are remembered, so an ordinary call skips it), connectMs, handshakeMs, roundtripMs, transportMs, totalMs; player: queuedMs (wait for the main thread), runMs, frames with startFrame / endFrame, settleFrames, serializeMs, startRealtime; absent from older builds} to tell which layer was slow — a failed call's up to its failure (a stalled main thread: queuedMs alone).";

/** unity_cancel's in-flight list note: the same contract as its description (queued = dropped, executing = cooperative). */
export const UNITY_CANCEL_LIST_NOTE = "Pass requestId to cancel one: a call still queued is dropped (status canceled — it never runs); one already executing gets a cooperative cancel (status cancel_requested — it stops at its next cooperative check, a tool without one runs to completion), and either cancel holds across a domain reload.";

export function createLocalToolRegistry(bridge: UnityBridge, options: LocalToolRegistryOptions = {}): {
	/** As tools/list advertises them: a tool with details carries the pointer to them. */
	tools: Tool[];
	/** As unity_list_tools lists them: short descriptions and details apart. */
	entries: LocalToolEntry[];
	hasTool: (name: string) => boolean;
	callTool: (name: string, args: JsonObject, context?: LocalToolContext) => Promise<unknown>;
	names: Set<string>;
} {
	const pipelineTool = createPipelineToolDefinition(pipelineDepsFor(bridge));
	const surface = options.toolSurface;
	const presenceProbe = options.editorPresence ?? probeUnityPresence;
	// Read at call time: the server records its build before it builds the registry, the CLI never does.
	const runningBuild = (): RunningBuild | null => options.runningBuild !== undefined ? options.runningBuild : recordedRunningBuild();
	const workflowContext=createWorkflowContext(options.disabledTools);
	const firewall = createPlayerFirewall(() => bridge.scopeReleasedHold ? undefined : bridge.scopeProject ?? bridge.editorProject ?? undefined);
	const firewallDisabled = isUnityToolDisabled("unity_player_firewall", options.disabledTools ?? parseDisabledUnityTools(process.env.UNITY_MCP_DISABLED_TOOLS));
	const reportPlayerAlerts = (response: Promise<unknown>, project?: unknown, wait = false) =>
		firewallDisabled ? response : firewall.annotate(response, project, wait);
	const scopedProject = () => {
		if (bridge.scopeReleasedHold) throw new LocalToolError("PROJECT_SCOPE_RELEASED", "Restore the Unity project scope first.");
		const project = pipelineDepsFor(bridge).resolveProjectPath();
		if (!project) throw new LocalToolError("PROJECT_SCOPE_REQUIRED", "Select a Unity project for this workflow.");
		return project;
	};
	const playerWorkflow = (tool: Tool, run: typeof runPlayerJourney): LocalToolDefinition => ({
		tool, handler: (args, context) => {
			workflowContext.assertAllowed("unity_player_command");
			return run(args, scopedProject(), context?.signal);
		},
	});
	const definitions: LocalToolDefinition[] = [
		playerWorkflow(PLAYER_JOURNEY_TOOL, runPlayerJourney),
		{ tool: FLIGHT_TOOL, handler: (args, context) => {
			if (args.action !== "compare") workflowContext.assertAllowed("unity_player_command");
			return runFlight(args, scopedProject(), context?.signal);
		} },
		{ tool: SEMANTIC_MERGE_TOOL, handler: (args, context) => runSemanticMerge(args, scopedProject(), context?.signal) },
		{ tool: REGRESSION_TEST_TOOL, handler: (args, context) => runRegressionTest(args, scopedProject(), context?.signal) },
		{ tool: UPGRADE_REHEARSAL_TOOL, handler: (args, context) => runUpgradeRehearsal(args, scopedProject(), context?.signal) },
		{ tool: WORKFLOW_TOOL, handler: (args, context) => runWorkflow(args, scopedProject(), context?.signal,
			{ bridge, assertAllowed: tool => workflowContext.assertAllowed(tool) }) },
		{ tool: CHANGE_REVIEW_TOOL, handler: async (args, context) => {
			const project = scopedProject();
			if (args.action !== "rollback" && args.action !== "recover")
				return runChangeReview(args, project, context?.signal);
			workflowContext.assertAllowed("unity_team");
			const generation = bridge.editorConnectionGeneration;
			const sameConnection = () => sameEditor(bridge, project) && generation === bridge.editorConnectionGeneration;
			const ready = () => sameConnection() && bridge.editorState === "ready";
			const team = async (action: string, params: JsonObject = {}) => bridge.callTool("team", { actor: "change-review", action, ...params },
				{ settleRetryMs: 0, dialogRetryMs: 0 }) as Promise<JsonObject>;
			if (!ready()) throw new Error("Rollback requires a confirmed, ready Editor for this project.");
			const lease = await team("claim", {exclusive:true,ttlSeconds:600});
			if (lease?.exclusive !== true || typeof lease.token !== "string")
				throw new Error("Rollback requires an available Editor-wide reservation. Check active claims and package version.");
			const token = lease.token;
			const verify = async () => {
				if (!ready() || (await team("renew", {token,ttlSeconds:600}))?.success !== true)
					throw new Error("Lost the exclusive Editor reservation.");
				const state = await team("check");
				if (!ready() || (state?.snapshot as JsonObject)?.dirtyCount !== 0)
					throw new Error("Save dirty scenes and check Editor state before rollback.");
			};
			try {
				await verify();
				return await runChangeReview(args, project, context?.signal, verify, verify);
			} finally {
				if (sameConnection()) await team("release", {token}).catch(() => undefined);
			}
		} },
		{ tool: RECOMMEND_TOOL, handler: (args, context) => recommend(args, scopedProject(), definitions.map(d => d.tool), bridge,
			options.disabledTools ?? parseDisabledUnityTools(process.env.UNITY_MCP_DISABLED_TOOLS), context?.signal) },
		{ tool: QUEST_TOOL, handler: (args, context) => runSystems("quest", args, scopedProject(), context?.signal) },
		{ tool: SAVE_TOOL, handler: (args, context) => runSystems("save", args, scopedProject(), context?.signal) },
		{ tool: ECONOMY_TOOL, handler: (args, context) => runSystems("economy", args, scopedProject(), context?.signal) },
		{ tool: SOAK_TOOL, handler: (args, context) => runSoak(args, scopedProject(), context?.signal, workflowContext) },
		{ tool: BUILD_MATRIX_TOOL, handler: (args, context) => runBuildMatrix(scopedProject(), args, {
			call: (tool, params) => structuredToolCall(bridge, tool, params),
			assertAllowed: tool => workflowContext.assertAllowed(tool),
		}, context?.signal) },
		playerWorkflow(PLAY_AGENT_TOOL, (args, project, signal) => runPlayAgent(args, project, signal, undefined, workflowContext)),
		{ tool: REPLAY_TOOL, handler: (args, context) => {
			if (args.action === "play") workflowContext.assertAllowed("unity_player_command");
			return runReplay(args, scopedProject(), context?.signal, undefined, workflowContext);
		} },
		playerWorkflow(GAMEPLAY_TOOL, (args, project, signal) => runScenario(args, project, false, signal)),
		playerWorkflow(MULTIPLAYER_TOOL, (args, project, signal) => runScenario(args, project, true, signal)),
		playerWorkflow(EXPLORE_TOOL, (args, project, signal) => runExplore(args, project, signal)),
		playerWorkflow(GAME_EXPLORER_TOOL, (args, project, signal) => runGameExplorer(args, project, signal)),
		{ tool: BALANCE_TOOL, handler: (args, context) => runBalance(args, scopedProject(), context?.signal, workflowContext) },
		{ tool: ANDROID_DEVICE_TOOL, handler: (args, context) => runAndroidDevice(args, scopedProject(), context?.signal, workflowContext) },
		{ tool: NETWORK_TOOL, handler: (args, context) => simulateNetwork(args, scopedProject(), context?.signal, workflowContext) },
		{ tool: PLAYTEST_LAB_TOOL, handler: (args, context) => runPlaytestLab(args, scopedProject(), context?.signal, workflowContext) },
		{ tool: BISECT_TOOL, handler: (args, context) => runBisect(args, scopedProject(), context?.signal, workflowContext) },
		playerWorkflow(INSPECT_TOOL, (args, project, signal) => inspectRuntime(args, project, signal)),
		playerWorkflow(INVESTIGATE_TOOL, (args, project, signal) => {
			workflowContext.assertAllowed("unity_gameplay_scenario");
			return investigate(args, project, signal);
		}),
		{ tool: PERFORMANCE_TOOL, handler: (args, context) => performanceRegression(args, scopedProject(), context?.signal) },
		{ tool: PIXEL_TOOL,
			details: "Configure an absolute UNITY_MCP_QRENDERDOC path after first launch or UNITY_MCP_RENDERDOC_PYTHON with standalone bindings. Only replay trusted project-relative .rdc files. Start with {capture}, then add target by exact unique name or ID, plus pixel:[x,y,width,height] on an uncropped frame. Use offset and limit (1–32) for events. Optional compare:{capture,target} checks the final pixel. Candidates need matching marker and shader, with renderer and material labels. Treat these labels as hypotheses. Single-sample 2D D3D11 colour targets only.",
			handler: (args, context) => pixelHistory(args, scopedProject(), context?.signal) },
		{ tool: QUALITY_TOOL, handler: (args, context) => qualityAudit(args, scopedProject(), context?.signal) },
		{ tool: SEMANTIC_DIFF_TOOL, handler: (args, context) => runSemanticDiff(args, scopedProject(), context?.signal) },
		{ tool: PROJECT_MEMORY_TOOL,
			details: "visual_search uses local artwork, optional GUID captions, an example PNG or a target. Check coverage before previewing placement. For a contrast standard, record a decision with design sources. Use action standard and standard:{op:'propose',decision,folder,minimum,exceptions?}. Only after human review repeat with op:'adopt', expected from propose, approvedBy and confirm:true. Check current UI prefabs with {op:'check'}. Include alternatives:[{name,foreground},{name,background}] using #RRGGBB and save:true to share evidence. Use {op:'reopen',review} in another checkout. Only a human-approved selection may use {op:'approve',review,select,approvedBy,confirm:true}. Approval records the selection without editing assets.",
			handler: (args, context) => runProjectMemory(args, scopedProject(), context?.signal, async params => {
			workflowContext.assertAllowed("asset_preview");
			return structuredToolCall(bridge, "asset_preview", params);
		}, async params => {
			workflowContext.assertAllowed("studio_review");
			return structuredToolCall(bridge, "studio_review", { action: "contrast", ...params });
		}) },
		{ tool: PROJECT_CONTEXT_TOOL, handler: (args, context) => runProjectContext(args, scopedProject(), context?.signal) },
		{ tool: BLENDER_TOOL, handler: (args, context) => runBlender(args, scopedProject(), context?.signal) },
		{ tool: ACTIVITY_HISTORY_TOOL, handler: async args => runActivityHistory(args, bridge.scopeProject) },
		{ tool: ASSET_PROVIDER_TOOL, handler: (args, context) => runAssetProvider(args, scopedProject(), context?.signal) },
		{ tool: EDITOR_PEERS_TOOL, handler: (args, context) => {
			workflowContext.assertAllowed("unity_multiplayer_playmode");
			if (args.action === "call") workflowContext.assertAllowed("unity_player_command");
			return runEditorPeers(args, scopedProject(), context?.signal);
		} },
		{ tool: DEMONSTRATION_TOOL, handler: args => runDemonstration(args, scopedProject()) },
		{ tool: DESIGN_IMPORT_TOOL, handler: async args => runDesignImport(args) },
		{ tool: DEBUG_SESSION_TOOL, handler: (args, context) => {
			return runDebugSession(args, scopedProject(), bridge, context?.signal);
		} },
		{ tool: PLAYER_FIREWALL_TOOL, handler: (args) => {
			workflowContext.assertAllowed("unity_player_firewall");
			return firewall.call(args);
		} },
		{ tool: PROFILE_PLAYER_TOOL, handler: (args, context) => {
			workflowContext.assertAllowed("manage_profiler");
			workflowContext.assertAllowed("unity_player_command");
			return profilePlayer(args, bridge, context?.signal);
		} },
		{ tool: ASSET_TRANSACTION_TOOL, handler: createAssetTransaction(bridge,workflowContext) },
		{ tool: PREVIEW_ASSET_TOOL, handler: createAssetPreview(bridge,workflowContext) },
		{ tool: STARTUP_DIALOG_TOOL, handler: createStartupDialogTool(bridge) },
		{
			tool: {
				name: "unity_observe_editor_exit",
				description: "Observe a separately approved Editor shutdown. Arm with processId and projectPath, then wait using watchId on this server within two minutes. Reports witnessed quit and process exit separately. Never closes the Editor.",
				inputSchema: { type: "object", properties: {
					action: { type: "string", enum: ["arm", "wait"] }, processId: { type: "integer", minimum: 1 },
					projectPath: { type: "string" }, watchId: { type: "string" },
					waitMs: { type: "integer", minimum: 0, maximum: 30000, description: "Per-call wait (default 5000 ms)." },
				}, required: ["action"], additionalProperties: false },
			},
			details: "Observe an independently approved Editor shutdown. arm before the close with the exact local processId and absolute projectPath from the connected Editor. wait on the same server with the returned watchId. An authenticated Unity quitting event followed by disappearance of that PID is reported separately from an exit without a witness (cause unknown). A reload or blocked close alone never confirms exit. Watches last two minutes. This tool does not request or approve a close, identify who initiated shutdown, or determine another job's outcome.",
			handler: async (args, context) => {
				if (args.action === "arm" && typeof args.processId === "number" && Number.isSafeInteger(args.processId) && args.processId > 0 &&
					typeof args.projectPath === "string" && path.isAbsolute(args.projectPath))
					return bridge.armExitWatch(args.processId, args.projectPath);
				const waitMs = args.waitMs ?? 5000;
				if (args.action === "wait" && typeof args.watchId === "string" && typeof waitMs === "number" &&
					Number.isInteger(waitMs) && waitMs >= 0 && waitMs <= 30000)
					return bridge.waitExitWatch(args.watchId, waitMs, context?.signal);
				throw new LocalToolError("INVALID_ARGS", "arm requires an exact processId and absolute projectPath; wait requires a watchId and accepts waitMs between 0 and 30000.");
			},
		},
		{ tool: pipelineTool.tool, details: pipelineTool.details, handler: pipelineTool.handler },
		{
			tool: EDITOR_LOG_TOOL,
			details: EDITOR_LOG_DETAILS,
			handler: (args) => runEditorLogTool(args, { resolveScope: () => editorLogScope(bridge) }),
		},
		{
			tool: MANAGE_TOOLS_TOOL,
			handler: (args) => (surface ? surface.manage(args) : staticToolSurfaceManage(args, {
				// The CLI: check requested tags against the editor's tools when it is connected.
				unityTags: async () => {
					if (!bridge.isConnected) return null;
					const raw = await bridge.send({ type: "_get_tools_metadata" }) as { tools?: Array<{ tags?: unknown }> } | null;
					return (raw?.tools ?? []).flatMap((t) => (Array.isArray(t.tags) ? t.tags.filter((x): x is string => typeof x === "string") : []));
				},
			})),
		},
		{
			tool: {
				name: "unity_get_status",
				description: "Report Unity bridge connectivity and, optionally, whether a Unity project already has the unity-mcp package (local clone, GitHub, package registry or embedded). " +
					"With the bridge down it also checks host-side: a native dialog blocking the editor (blockedByDialog: answer with unity_manage_dialog), a recent crash (recentCrash), whether the editor exited (editorExited), open Bug Reporter windows (never submit them) and, on Windows, player firewall prompts. " +
					"While a dialog blocks the editor: editorBlocked, editorBlockedAnswerable, userActionRequired (only the user can clear it: tell them) and securityPrompt (the user's decision, never answer it). " +
					"projectScope {project, source} is the one project every Unity call goes to (answers name it in routedTo); scopeReleased with PROJECT_SCOPE_RELEASED failures means that binding was dropped.",
				inputSchema: {
					type: "object",
					properties: {
						compact: {
							type: "boolean",
							description: "Omit install paths, capabilities, duplicate routing data and matching build hashes on connected checks. Default false.",
						},
						projectPath: {
							type: "string",
							description: "Optional absolute or relative path to a Unity project to inspect (its package install and host configs). It does not change which editor the bridge talks to; when it is not the bridge's project, projectMismatch says so.",
						},
					},
				},
				annotations: { readOnlyHint: true },
			},
			details: "With the bridge down (and no port file) it also checks host-side, bounded: a native dialog blocking the project's editor before the plugin loads (blockedByDialog, e.g. \"Scene Backup Detected\" after a crash — answer with unity_manage_dialog), " +
					"a recent crash of the project (recentCrash: time, dump, the log that holds it — on Unity 6.6+ after a restart that is <project>/Logs/Editor-prev.log — and a summary), " +
					"whether the last editor process exited rather than reloading (editorExited), and open Unity Bug Reporter windows (bugReporters: never submit them). On Windows, playerFirewall reports recent project-scoped Defender Firewall prompts, even for exited players. " +
					"unityProcessRunning counts editors only: Unity Hub's \"unity.exe serve\" helper and import workers are not editors (unityHelperProcesses). In Safe Mode, safeMode.errorFiles says which files named in the errors changed since that compile. " +
					"While a dialog blocks the editor: editorBlocked (what it is), editorBlockedAnswerable (unity_manage_dialog can answer it), userActionRequired (only the user can clear it — tell them) and securityPrompt (a package signature prompt: the user's decision, never answer it; editorBlockedCategoryBasis import_in_flight = inferred from a running import). " +
					"projectScope {project, source: explicit | cwd | workspace-root | first-editor} is the one project every Unity call goes to (each Unity answer names it in routedTo {project, port, pid}); reconnects never move to another project's editor (a workspace root replaces a first-editor binding, which is also dropped once that editor has exited — adopting another project's editor then is reported as projectChanged {from, to}; workspaceRootConflict when the roots name another project than a cwd binding). " +
					"A cwd / workspace-root / first-editor binding whose folder is gone or no longer a Unity project is dropped: scopeReleased {project, source, reason: project_missing | not_unity_project | editor_exited, detail, replacedBy?}, gone again once the binding is back on that same project. With nothing to replace it, no editor is used and every Unity call fails unsent with PROJECT_SCOPE_RELEASED (scopeHeld:true) until a cwd / workspace-root project binds again or UNITY_PROJECT_PATH is set; an unbound server never adopts an editor whose project is no Unity project folder here (refusedEditor). projectScopeProblem: an explicit UNITY_PROJECT_PATH that names no Unity project here, a bound folder that cannot be checked (kept), or the hold. " +
					"serverProcess {pid, startedAt, version, sourceHash, runsFilesOnDisk, restartNeeded, onDisk {version, sourceHash, changedFiles}, replacedByPluginUpdate}: the code this MCP server process loaded at start against the files in its folder now (unityPackageVersion is read from disk at every call); restartNeeded:true (status says so too) means the host still runs the old code after an update: restart the MCP host. The CLI, which loads the files at every call, omits it. " +
					"With projectPath, hosts[] has one entry per MCP host: host, label, scope (project | user), path of its config, exists, configured (an entry starts this server for this project), entryName, foreignEntry (the entry named unity-mcp starts another install), outdatedEntry, otherPluginVersion, parseError.",
			handler: async (args) => {
				const status = await reportPlayerAlerts(withServerProcess(getStatus(args, bridge, surface?.describe, presenceProbe), runningBuild()), args.projectPath, options.awaitPlayerFirewallOnStatus);
				return args.compact === true ? compactStatus(status) : status;
			},
		},
		{
			tool: {
				name: "unity_focus_editor",
				description: "Windows only. Bring Unity to the foreground and restore if minimized. This interrupts other apps. Only use on explicit user request. Bridge calls and compiles work without focus.",
				inputSchema: {
					type: "object",
					properties: {
						projectPath: {
							type: "string",
							description: "Optional Unity project path used to choose the matching Unity Editor instance when multiple instances are running.",
						},
						processId: {
							type: "number",
							description: "Optional Unity process ID to focus when multiple instances are running.",
						},
					},
				},
			},
			details: "Bring a running Unity Editor window to the FOREGROUND on Windows, un-minimizing it if needed. This takes focus away from whatever the user is doing (fullscreen apps get minimized), so use it only when the user explicitly asks for the editor to be brought up. It is never needed to make the bridge or compiles work: the server wakes an idle editor by itself without activating its window (an editor in Safe Mode: unity_open_project refresh:true, which gives the foreground back). Never changes the window's size or maximized state otherwise. Does not require the Unity bridge to be connected.",
			handler: focusEditor,
		},
		{
			tool: {
				name: "unity_open_project",
				description: "Launch a Unity project in the editor version it requests; returns processId (checks for a running or still-loading editor first and combines concurrent requests for one project). While Unity Hub runs, the editor starts through Hub's sign-in so it has the user's Unity account. Use unity_manage_dialog with processId to inspect startup popups before the bridge loads. " +
					"Safe Mode way out (Windows only), once the script errors are fixed: refresh:true briefly makes the editor the foreground window so Unity recompiles; restart:true closes it (never forced) and opens the project again. Both refuse unless the editor is stuck right now; an editor unity-mcp did not launch (the user's own) needs confirm:true every time — ask the user first. outcome: plugin_loaded, still_in_safe_mode, dialog, no_refresh, editor_exited or pending.",
				inputSchema: {
					type: "object",
					properties: {
						projectPath: {
							type: "string",
							description: "Absolute or relative path to the Unity project to open.",
						},
						useHub: {
							type: "boolean",
							description: "Start through Unity Hub's sign-in when Hub is running (default true). false starts the editor without a Unity account.",
						},
						maxClients: {
							type: "integer", minimum: 1, maximum: 64,
							description: "Set the MCP client limit for a newly launched Editor. An already running Editor keeps its current setting.",
						},
						refresh: {
							type: "boolean",
							description: "Safe Mode way out (Windows only): the stuck editor becomes the foreground window for a moment so Unity recompiles, then the foreground goes back; keys typed meanwhile may reach the desktop. Fix the script errors first.",
						},
						restart: {
							type: "boolean",
							description: "Safe Mode way out (Windows only): close the project's editor (never forced; a save prompt is cancelled and reported, an editor that does not exit within 45 s is left running) and open the same project again with the same editor and flags. The new editor window comes to the front.",
						},
						confirm: {
							type: "boolean",
							description: "The user's OK for this one refresh / restart of an editor unity-mcp did not launch (their own editor; it stays theirs after a restart). Never set it without asking the user.",
						},
						waitMs: {
							type: "integer",
							minimum: 0,
							maximum: 600000,
							description: `refresh: how long to wait for the outcome; restart: the whole call's budget, though closing alone may take up to 45 s (default ${DEFAULT_RECOVERY_WAIT_MS}). pending means still working: unity_get_status shows progress.`,
						},
					},
					required: ["projectPath"],
				},
			},
			details: "Launch a Unity project in the editor version it requests. Returns processId; checks fresh processes (including editors still loading) before launching and combines concurrent requests for the same project. While Unity Hub runs, the editor starts through Hub's sign-in (signedInViaHub) like a Hub launch, so it has the user's Unity account; otherwise it starts without one. Windows launches restore missing profile/AppData environment variables. Several projects can be open at once. Use unity_manage_dialog with processId to inspect startup popups before the bridge loads. Point UNITY_PROJECT_PATH at a project to choose which editor the bridge talks to. " +
					"Safe Mode way out (Windows only), once the script errors are fixed: refresh:true makes the project's editor the foreground window for a moment (Unity only recompiles when it becomes the foreground app) and gives the foreground back — an editor that already is the foreground window goes to the desktop for a moment and back instead, and keeps it; restart:true closes it (never forced; a save prompt is cancelled and reported) and opens the project again with its own flags — the new editor window comes to the front. Both refuse unless the editor is stuck right now (in Safe Mode, or compile errors with no plugin loaded), with no dialog open; an editor unity-mcp did not launch (the user's own) needs confirm:true every time — ask the user first. The result's outcome: plugin_loaded (left Safe Mode, the bridge connects), still_in_safe_mode (new compileErrors), dialog, no_refresh, editor_exited or pending." +
					" refresh: Safe Mode way out (Windows only): the project's editor, stuck in Safe Mode (or on compile errors with no plugin loaded), becomes the foreground window for a moment so Unity runs its focus refresh and recompiles; then the foreground goes back to the window that had it. An editor that already is the foreground window (usual right after its start) gets no activation that way, so the desktop takes the foreground for about half a second (up to 1–2 s when Unity does not react to the first time) and the editor takes it back and keeps it (foreground.technique 'bounced', lostForegroundMs). Only the desktop, never another app's window — but keys typed meanwhile reach the desktop (Enter opens the selected icon, Delete recycles it). A window the user picks meanwhile, or a switch to another virtual desktop, is left alone (reason 'moved-on'); a click on the desktop itself cannot be told from the bounce. If the desktop cannot take the foreground, nothing changes and the result says so at once (technique 'already', outcome no_refresh). Fix the script errors first.",
			handler: openProject,
		},
		{
			tool: {
				name: "unity_docs",
				description: "Fetch official Unity scripting documentation (docs.unity3d.com ScriptReference) for a class or member and return it as readable text. Does not require the Unity bridge; the docs version defaults to the connected editor's version (or the project's, or current).",
				inputSchema: {
					type: "object",
					properties: {
						query: {
							type: "string",
							description: "Unity class name (e.g. 'Rigidbody') or 'Class.member' (e.g. 'Rigidbody.AddForce').",
						},
						version: {
							type: "string",
							description: "Optional Unity docs version like '6000.4' or '2021.3'. Defaults to the connected editor's version, else the project's, else the current docs.",
						},
					},
					required: ["query"],
				},
				annotations: { readOnlyHint: true },
			},
			handler: async (args) => {
				const query = getRequiredStringArg(args, "query");
				const version = resolveDocsVersion(
					getOptionalStringArg(args, "version"),
					bridge.unityVersion,
					bridge.scopeProject,
				);
				return fetchUnityDocs(query, version);
			},
		},
		{
			tool: {
				name: "unity_doctor",
				description: "Check Unity installations, processes, discovery, compilation, package, live bridge, host conflicts and server/Editor/player versions. Returns fixes for failing checks.",
				inputSchema: {
					type: "object",
					properties: {
						projectPath: {
							type: "string",
							description: "Optional Unity project path for the package/workspace checks. Defaults to the bridge's configured or detected project.",
						},
						playerPid: { type: "integer", minimum: 1, description: "Exact PID of a development player to verify with a token-authenticated handshake." },
						playerId: { type: "string", description: "Exact development player ID. Use playerPid to narrow duplicate IDs." },
						discoveryDirectories: { type: "array", items: { type: "string" }, minItems: 1, maxItems: 8, description: "Absolute private discovery directories for the selected player. Defaults to the server's temp directory." },
					},
				},
				annotations: { readOnlyHint: true },
			},
			details: "Diagnose the unity-mcp environment end to end: installed editors, Unity process, port-file discovery, project scoping, compile errors, bridge connectivity (live ping), package installation and workspace MCP config. The release chain compares the installed server, loaded process, matched Editor and optionally a selected development player. Every failing check comes with a concrete fix. The other-unity-servers check lists competing Unity MCP servers, duplicate unity-mcp registrations and Claude Code plugins across every host config, with advice.",
			handler: (args, context) => runDoctor(args, bridge, presenceProbe, runningBuild(), context?.signal),
		},
		{
			tool: {
				name: "unity_list_editors",
				description: "List installed Unity editor versions. Uses the official Unity CLI (`unity editors --format json`) when installed, otherwise scans the Unity Hub install directories.",
				inputSchema: { type: "object", properties: {} },
				annotations: { readOnlyHint: true },
			},
			handler: () => listEditors(),
		},
		{
			tool: {
				name: "unity_cli",
				description: "Run a command with the official Unity CLI (`unity <args…>`) — editor installs, module management, project listing, auth, licensing (e.g. args=[\"install\",\"6000.2.10f1\",\"-m\",\"android\",\"--accept-eula\",\"--yes\"] or [\"editors\",\"--format\",\"json\"]). Requires the Unity CLI to be installed (https://docs.unity.com/en-us/unity-cli) or UNITY_CLI_PATH to be set. Exit codes: 0 success, 1 error, 130 cancelled.",
				inputSchema: {
					type: "object",
					properties: {
						args: {
							type: "array",
							items: { type: "string" },
							description: "Arguments passed verbatim to the unity binary (no shell). Prefer adding --format json where supported for structured output.",
						},
						timeoutMs: {
							type: "number",
							description: "Timeout in milliseconds (default 60000). Increase for editor installs.",
						},
					},
					required: ["args"],
				},
			},
			handler: unityCli,
		},
		{
			tool: {
				name: "unity_list_players",
				description: "Discover development players and commands, including project methods. Check handshake state, pid and processStartedAt. Reuse discoveryDirectories on every call for private TEMP.",
				inputSchema: { type: "object", properties: { discoveryDirectories: { type: "array", minItems: 1, maxItems: 8, items: { type: "string" }, description: "Exact private TEMP directories of owned players. Replaces server TEMP for this call; no recursion or persistent registration. Repeat on unity_player_command." } } },
				annotations: { readOnlyHint: true },
			},
			details: "Built-ins: player_ugui_query (Button survey or type Text with exact name, optional document = Canvas path), player_ugui_click (name and document, optional element path, synthetic Button.OnPointerClick, requires a reachable center), player_info, player_logs, player_inspect, player_network_status, player_network, player_ui_query, player_ui_click, player_ui_scroll, player_ui_key, player_ui_pointer, player_input, player_input_actions, player_capture, player_capture_burst; readOnly marks commands usable as capture telemetry. Every player PROCESS is listed with playerId, pid, port and product, so two copies of one build appear separately (copies with identical commands show commandsSameAs instead of repeating them). playerId is the -mcpPlayerId <label> launch argument (or UNITY_MCP_PLAYER_ID), else player-<pid>. Every discovery file is verified by a handshake: players lists state live (verifiedAt) | unresponsive (connected, no welcome: paused or busy) | unreachable (refused while its process is alive). Records proven dead (pid reused by another process, port taken by a newer player, heartbeat lost) move to stalePlayers with a reason and their files are pruned; a file whose pid is already gone is pruned at scan without being listed; a port answering with another token is listed as stale (port_owned_by_other_process) but its file is kept. A stale record's token is never sent. Invoke commands with unity_player_command. For an isolated player with a private TEMP, pass discoveryDirectories on every list/command call: 1–8 explicit absolute directories, replacing the server TEMP scan for this call only. Scans are bounded, nonrecursive, reject symlink/junction roots, and retain the normal process and token handshake.",
			handler: (args) => reportPlayerAlerts(listPlayers({ discoveryDirectories: args.discoveryDirectories }), undefined, options.awaitPlayerFirewallOnStatus),
		},
		{
			tool: {
				name: "unity_player_command",
				description: "Call a development player by pid or playerId. See unity_list_players for commands and parameters. Supports game state, uGUI and UI Toolkit, Input System, capture and project commands. PLAYER_COMMAND_OUTCOME_UNKNOWN means input may have run. Verify state before retrying. For PLAYER_FEATURE_MISSING rebuild it.",
				inputSchema: {
					type: "object",
					properties: {
						resultPath: { type: "string", description: "Opt-in private result capture (Linux/Windows): a new .json filename in the owner-private directory the host set in UNITY_MCP_PRIVATE_RESULT_DIR (up to 4 MiB, never overwritten). Returns only resultPath and sha256." },
						discoveryDirectories: { type: "array", minItems: 1, maxItems: 8, items: { type: "string" }, description: "Exact private TEMP directories of owned players, as on unity_list_players. Replaces server TEMP for this call; retains the normal authenticated handshake." },
						command: {
							type: "string",
							description: "Built-in or project command from unity_list_players.",
						},
						params: {
							type: "object",
							description: "Parameters object passed to the command (e.g. {action:\"key_press\", key:\"space\"} for player_input, {text:\"Play\"} for player_ui_click).",
						},
						pid: {
							type: "number",
							description: "Process id of the target player (unity_list_players). Combines with playerId / product; exactly one running player must match.",
						},
						playerId: {
							type: "string",
							description: "playerId of the target player (unity_list_players): the -mcpPlayerId <label> it was launched with, else player-<pid>. Case-insensitive.",
						},
						product: {
							type: "string",
							description: "Product name of the target player. Enough on its own only when one running player has it; with several copies of a build add pid or playerId.",
						},
						timeoutMs: {
							type: "number",
							description: "Timeout in ms (default 30000; player_capture_burst: maxSeconds*1000 + 15000). Raise it for long holds and drags: one that cannot finish within it is rejected up front.",
						},
					},
					required: ["command"],
				},
			},
			details: PLAYER_COMMAND_DETAILS,
			handler: (args) => reportPlayerAlerts(playerCommand(args)),
		},
		{
			tool: {
				name: "unity_install_package",
				description: "Install the package and configure MCP hosts. Preview with dryRun. Choose local or github explicitly to replace an existing source. Machine-wide hosts require explicit names. Reports competing servers without removing them.",
				inputSchema: {
					type: "object",
					properties: {
						projectPath: {
							type: "string",
							description: "Path to the Unity project to install the package into.",
						},
						source: {
							type: "string",
							enum: ["local", "github"],
							description: `"local" (default) installs via a file: path to this server's folder (absolute when the project is on another drive). "github" installs this release from ${bundledGithubReference()} — useful when sharing the project with others who don't have the server in the same place, and the default when the server runs from Claude Code's plugin cache.`,
						},
						hosts: {
							description: "Which editors to configure: \"auto\" (default: the connected editor, else workspace markers, else VS Code), \"all\" (every project-level host: vscode, cursor, claude, kiro, codex, gemini, antigravity, zed), or host ids; machine-wide hosts (windsurf, cline, claude-desktop, copilot-cli) only when named. A string or an array.",
							oneOf: [
								{ type: "string" },
								{ type: "array", items: { type: "string", enum: ["auto", "all", ...HOST_IDS, "vscode-insiders"] } },
							],
						},
						hostRoot: {
							type: "string",
							description: "Folder to write editor config into. Defaults to the Unity project's git repository root when it has one (that is the folder your editor opens), else the Unity project folder itself.",
						},
						force: {
							type: "boolean",
							description: "Replace an existing \"unity-mcp\" entry pointing at another install in a project-level config, and let updateEmbedded downgrade a newer embedded package. Default false (warn). Machine-wide configs are never overwritten.",
						},
						configureWorkspaceMcp: {
							type: "boolean",
							description: "Merge unity-mcp into each selected host's MCP config (other entries kept; a machine-wide file is backed up once). Default true.",
						},
						dryRun: {
							type: "boolean",
							description: "When true, write nothing: report the manifest change, each host's config path and the entry that would be written (mcpPreview), plus coexistence findings. Defaults to false.",
						},
						allowDuplicate: {
							type: "boolean",
							description: "When true, write the Claude Code .mcp.json entry and .claude/skills copy even though the unity-mcp Claude Code plugin is enabled and already provides both. Defaults to false (skipped, like Unity's own `unity mcp configure claude-code`).",
						},
						updateEmbedded: {
							type: "boolean",
							description: "Replace a plugin copy embedded under Packages/ with the bundled version (an outdated copy is otherwise only reported; a newer one needs force:true; local edits are backed up to .unity-mcp-backups). Default false.",
						},
						backupLegacyPlugin: {
							type: "boolean",
							description: "When true, move any existing Assets/Plugins/UnityMCP directory into .unity-mcp-backups. Defaults to true.",
						},
						installAgentSkill: {
							type: "boolean",
							description: "Install the bundled unity-mcp agent skill in each selected host's format (skills folder, Cursor rule or Kiro steering file). Default true.",
						},
						installWorkerAgent: {
							type: "boolean",
							description: "Copy the bundled UnityWorker.agent.md into .github/agents/ for Copilot subagents (never overwrites). Default true.",
						},
					},
					required: ["projectPath"],
				},
			},
			details: "Add the unity-mcp package to a Unity project's Packages/manifest.json and wire up your coding agent (Claude Code, VS Code + Copilot, Cursor, Codex and 8 more hosts): MCP config, the bundled agent skill, and a worker subagent where the host needs one. Use source=\"local\" (default) to reference this server's folder, or source=\"github\" to install this release from GitHub (the default from Claude Code's plugin cache). Without a source, a project that already installs the package from a registry, a git URL or under Packages/ keeps that install. Twelve hosts are supported: project-level vscode, cursor, claude, kiro, codex, gemini, antigravity, zed, and machine-wide windsurf, cline, claude-desktop, copilot-cli (written only when named). Every run reports other Unity MCP servers and duplicate registrations it finds (coexistence) without removing them; dryRun previews the changes." + "\n\n" + "hosts: Which editors to configure. \"auto\" (default) uses the editor connected to this server, falling back to markers in the workspace, then to VS Code. \"all\" configures every PROJECT-level host (config under the repository root): vscode (also VS Code Insiders), cursor, claude (Claude Code), kiro, codex (.codex/config.toml), gemini (Gemini CLI), antigravity, zed. Machine-wide hosts edit a file in your home/app-data folder and are configured only when named: windsurf (Windsurf / Devin Desktop), cline, claude-desktop, copilot-cli (GitHub Copilot CLI). Their entries pin UNITY_PROJECT_PATH; when \"unity-mcp\" already serves another project the entry is named unity-mcp-<folder>. Accepts a string or an array. force: When true, replace an existing \"unity-mcp\" entry that points at a different install in a project-level config, and let updateEmbedded downgrade an embedded package that is newer than the bundled one. Defaults to false, which leaves both alone and warns. Machine-wide configs are never overwritten: the entry is added under a per-project name instead. configureWorkspaceMcp: When true, merge unity-mcp into each selected host's MCP config (.vscode/mcp.json, .cursor/mcp.json, .mcp.json, .codex/config.toml, …; a machine-wide file only for a host named in hosts). Other entries and keys are preserved; a machine-wide file is backed up once (<file>.unity-mcp.bak) and replaced atomically. Defaults to true. updateEmbedded: When the project embeds the plugin under Packages/, replace that copy with the version bundled with this server (files it dropped are deleted). Without it an outdated embedded copy is only reported as a warning. A newer embedded copy is not downgraded unless force:true. A copy that is tracked and clean in git is overwritten in place; otherwise (local edits, untracked files, no repository) the old one is kept in .unity-mcp-backups. Defaults to false. installAgentSkill: When true, install the bundled unity-mcp agent skill in each selected host's format (.github/skills/unity-mcp/, .claude/skills/unity-mcp/, .agents/skills/unity-mcp/ for Codex, Gemini CLI, Antigravity, Zed, Windsurf and Cline, a .cursor/rules/unity-mcp.mdc rule, or .kiro/steering/unity-mcp.md) so coding agents learn Unity workflows automatically. Claude Desktop has no on-disk skill folder and is skipped. Defaults to true. installWorkerAgent: When true, copy the bundled UnityWorker.agent.md into .github/agents/ for Copilot, whose subagents get no MCP tools unless the frontmatter allowlist grants them. Skipped for Cursor (no subagents) and Claude Code (subagents inherit MCP tools). Never overwrites an existing file. Defaults to true.",
			handler: (args) => installPackage(args),
		},
		{
			tool: {
				name: "unity_job",
				description: "Track a detached Unity tool call. Any Unity tool can be submitted with detach:true (e.g. manage_build build, run_tests run, batch, run_command): it answers at once with {jobId, state:\"queued\", terminal:false, next}; this tool fetches its result. " +
					`Every answer about a job, including an EDITOR_BUSY (jobId) or run_command TIMEOUT (continuationJobId) that turned a call into a job, carries terminal:true|false and, while false, next {tool:"unity_job", action:"wait", jobId}: ${JOB_STATE_SUMMARY} ` +
					"In EDITOR_BUSY, state is the EDITOR's state and jobState the job's. Actions: status, wait (blocks until the job ends or timeoutMs; call it again while waitTimedOut:true; canceling the wait never cancels the job), cancel, list. " +
					"A job lives in the editor that ran it; while the bridge is down, state reloading means ask again for the same jobId, never resubmit.",
				inputSchema: {
					type: "object",
					properties: {
						action: { type: "string", enum: ["status", "wait", "cancel", "list"], description: "What to do (default: status)." },
						jobId: { type: "string", description: "The jobId returned by the detached call (required for status/wait/cancel)." },
						timeoutMs: { type: "number", description: "wait: how long to block in ms (default 50000, clamped to 1000–600000; keep it below your client's tool timeout). Call wait again while it answers waitTimedOut:true." },
					},
				},
			},
			details: "Actions: status (result/error once finished, progress while running. state reloading (willResume) = a domain reload cut the job off and the new domain picks it up again under the same jobId — resumedAfterDomainReload:true; only a job it cannot pick up reads interrupted, meaning check the state before sending a new call. A run_command whose await budget ran out stays running with awaitTimedOut:true until its Task settles), " +
					"wait (blocks until the job ends or timeoutMs passes — use it instead of polling status; returns the last status plus waitedMs and waitTimedOut — call it again while waitTimedOut:true; it rides out a domain reload, and canceling the wait never cancels the job; a run_command job whose result was cut says so at the answer's top too: resultTruncated, resultNote, resultPath), " +
					"cancel (queued or waiting to resume → dropped; running → cooperative cancellation, remembered across a reload — e.g. an execute_menu_item wait ends canceled within ~250 ms, its menu item already invoked and not undone), list (jobs known to this editor session, newest first). Results are retained for one hour. An EDITOR_BUSY answer carrying jobId means that call was turned into a job: wait for it here. " +
					"While the bridge is down it waits up to 10 s for a reload, then still answers with JSON from the host side (reachable:false, lastKnown = this server's last record of the job): state reloading (terminal:false — the editor is alive and keeps the job: ask for the same jobId again — wait keeps waiting by itself — never resubmit), unknown (terminal:true, code EDITOR_EXITED / EDITOR_NOT_RUNNING: no editor runs the job, outcome unknown; ends a wait) or unreachable (terminal:false, with the code; actionRequired:true with the fix in hint when waiting cannot help — PROJECT_SCOPE_RELEASED, AMBIGUOUS_EDITOR, a refused editor — and wait then returns within ~5 s with waitStopped:\"action_required\": fix the scope, then wait again, never resubmit). cancel then answers cancel:\"not_sent\" — the job still runs after the reload, so cancel again once it answers. " +
					"A job lives in the editor that ran it: one held by another project's editor answers JOB_PROJECT_MISMATCH (jobProject, editorProject) instead of a bare JOB_NOT_FOUND (state unknown, terminal:true: this editor has no record of it). routedTo {project, port, pid} names the editor that answered.",
			handler: async (args, context) => {
				try {
					return await unityJob(bridge, args, context);
				} catch (error) {
					// Its error envelopes (JOB_PROJECT_MISMATCH, a missing jobId) name the editor too.
					if (error instanceof LocalToolError) {
						throw new LocalToolError(error.code, error.message, { ...error.data, routedTo: bridge.routedToOf(error) }, { retryable: error.retryable });
					}
					if (error instanceof Error && error.constructor === Error) {
						throw new LocalToolError("LOCAL_TOOL_ERROR", error.message, { routedTo: bridge.routedToOf(error) });
					}
					// Any other error (a plugin error frame, RESULT_UNKNOWN, a deadline) keeps its envelope and names the editor too.
					const { error: message, code, retryable, ...envelope } = errorEnvelope(error);
					throw new LocalToolError(code, message, { ...envelope, routedTo: bridge.routedToOf(error) }, { retryable });
				}
			},
		},
		{
			tool: {
				name: "unity_cancel",
				description: "List in-flight calls or cancel one by requestId. Queued work is dropped. Execution stops only at cooperative checks. Verify state after cancel_requested. Cancellation survives reload.",
				inputSchema: {
					type: "object",
					properties: {
						requestId: {
							type: "string",
							description: "The bridge request id to cancel (from the in-flight list this tool returns when called without arguments).",
						},
					},
				},
			},
			details: "Cancel an outstanding Unity tool call, or list the calls currently in flight (omit requestId) with their elapsed time and latest progress. A call still QUEUED for the Unity main thread is dropped (status: canceled — it never ran). A call already EXECUTING gets a cooperative cancellation (status: cancel_requested): tools with cooperative checks (wait_for polls, batch op boundaries, execute_menu_item waits, run_command code that calls UnityMCP.McpCancellation.ThrowIfCancellationRequested(), …) stop at their next check and report canceled; a tool without one runs to completion — verify editor state instead of assuming it did not happen. A cancel outlives a domain reload: a call it reached that the reload cuts off is not resumed or run again when re-sent (canceled, canceledAcrossDomainReload:true).",
			handler: async (args) => {
				const requestId = getOptionalStringArg(args, "requestId");
				const pending = bridge.listPendingToolCalls();
				if (!requestId) {
					return pending.length === 0
						? { pending: [], note: "No Unity tool calls are currently in flight." }
						: { pending, note: UNITY_CANCEL_LIST_NOTE };
				}
				const result = await bridge.cancelRequest(requestId);
				return { requestId, result, stillPending: bridge.listPendingToolCalls() };
			},
		},
	];

	const handlers = new Map(definitions.map((definition) => [definition.tool.name, definition.handler]));
	const names = new Set(definitions.map((definition) => definition.tool.name));

	return {
		tools: definitions.map(({ tool, details }) => (details ? { ...tool, description: advertisedDescription(tool.name, tool.description, details) } : tool)),
		entries: definitions.map(({ tool, details }) => ({ tool, ...(details && { details }) })),
		hasTool: (name) => handlers.has(name),
		callTool: async (name, args, context) => {
			const handler = handlers.get(name);
			if (!handler) {
				throw new Error(`Unknown local tool: ${name}`);
			}
			return handler(args, context);
		},
		names,
	};
}
