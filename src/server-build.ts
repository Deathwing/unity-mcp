/**
 * The code this server process loaded at start, and whether its files on disk
 * still hold it.
 *
 * A long-lived MCP server keeps the code it loaded when the host started it.
 * An update that replaces its files (a git pull, a deploy, a newer copy) only
 * reaches it after a restart, while what it reads from disk at call time (the
 * Unity package's package.json) already names the new release. So a fix that
 * shipped can look broken. src/server.ts records the start (captureRunningBuild,
 * then hashRunningBuild in the background), and unity_get_status and
 * unity_doctor compare it with the files on disk (describeServerProcess).
 *
 * The CLI starts a fresh process for every call and always runs the files on
 * disk, so it records nothing.
 *
 * Node built-ins only, so it loads fast: server.ts captures the start as soon
 * as this module is in, while the rest of the server still loads.
 */
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as path from "node:path";
import { fileURLToPath } from "node:url";

/** The package folder this module belongs to. */
export const SERVER_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

/** What stat says about a file: a change of either is checked against its content. */
export interface FileStamp {
	size: number;
	mtimeMs: number;
}

export interface RunningBuild {
	/** The package folder the process runs from. */
	root: string;
	pid: number;
	/** When the process started (ISO). */
	startedAt: string;
	/** package.json's version when the process started; null when it could not be read. */
	version: string | null;
	/** The source files at start (serverSourceFiles), by relative path. */
	stamps: Map<string, FileStamp>;
	/** sha256 of each file's text with LF line endings, once hashRunningBuild has run; null until then, or when a file changed before it could be read. */
	fileHashes: Map<string, string> | null;
	/** "sha256:<hex>" over the paths and fileHashes; null with them. */
	sourceHash: string | null;
}

/** What unity_get_status reports as serverProcess. */
export interface ServerProcessReport {
	pid: number;
	startedAt: string;
	version: string | null;
	/** null while the hash of the start is still being computed, or when a file changed before it could be read. */
	sourceHash: string | null;
	/** False when a source file in the server folder was added, removed or changed in content since the start. */
	runsFilesOnDisk: boolean;
	/** The process runs other code than an update installed: files changed on disk, or Claude Code replaced its plugin folder. */
	restartNeeded: boolean;
	onDisk: {
		version: string | null;
		/** The same hash for the files on disk; null when the start's is unknown and files changed. */
		sourceHash: string | null;
		/** Up to 10 changed paths, relative to the server folder. */
		changedFiles?: string[];
		changedFileCount?: number;
	};
	/** Claude Code replaced the plugin version folder this process runs from with a newer one. */
	replacedByPluginUpdate?: true;
	/** Why a restart is needed, and how. */
	note?: string;
}

const CHANGED_FILES_LISTED = 10;

/**
 * The files whose code a server process loads at start, sorted, relative to
 * `root`, with forward slashes: package.json, package-lock.json (dependencies),
 * bin/*.cjs and src/**\/*.ts without tests. Scripts read from disk at each use
 * (src/*.ps1) and the Unity package are left out.
 */
export function serverSourceFiles(root: string): string[] {
	const files: string[] = [];
	for (const name of ["package.json", "package-lock.json"]) {
		if (isFile(path.join(root, name))) files.push(name);
	}
	for (const name of readNames(path.join(root, "bin"))) {
		if (name.endsWith(".cjs") && isFile(path.join(root, "bin", name))) files.push(`bin/${name}`);
	}
	const walk = (dir: string, rel: string): void => {
		for (const entry of readEntries(dir)) {
			const entryRel = `${rel}/${entry.name}`;
			if (entry.isDirectory()) walk(path.join(dir, entry.name), entryRel);
			else if (entry.isFile() && entry.name.endsWith(".ts") && !entry.name.endsWith(".test.ts") && entry.name !== "test-temp.ts") files.push(entryRel);
		}
	};
	walk(path.join(root, "src"), "src");
	return files.sort();
}

function isFile(p: string): boolean {
	try {
		return fs.statSync(p).isFile();
	} catch {
		return false;
	}
}

function readNames(dir: string): string[] {
	try {
		return fs.readdirSync(dir);
	} catch {
		return [];
	}
}

function readEntries(dir: string): fs.Dirent[] {
	try {
		return fs.readdirSync(dir, { withFileTypes: true });
	} catch {
		return [];
	}
}

function readVersion(root: string): string | null {
	try {
		const version = (JSON.parse(fs.readFileSync(path.join(root, "package.json"), "utf8")) as { version?: unknown }).version;
		return typeof version === "string" && version.length > 0 ? version : null;
	} catch {
		return null;
	}
}

function stampOf(p: string): FileStamp | null {
	try {
		const stat = fs.statSync(p);
		return { size: stat.size, mtimeMs: stat.mtimeMs };
	} catch {
		return null;
	}
}

function stampsOf(root: string): Map<string, FileStamp> {
	const stamps = new Map<string, FileStamp>();
	for (const rel of serverSourceFiles(root)) {
		const stamp = stampOf(path.join(root, rel));
		if (stamp) stamps.set(rel, stamp);
	}
	return stamps;
}

const sameStamp = (a: FileStamp | undefined, b: FileStamp | undefined): boolean =>
	a !== undefined && b !== undefined && a.size === b.size && a.mtimeMs === b.mtimeMs;

/**
 * sha256 of a file's text with LF line endings, so a checkout or deploy with
 * CRLF names the same content as the release (latin1 keeps every byte).
 */
export function contentHash(bytes: Buffer): string {
	const text = bytes.toString("latin1").replace(/\r\n/g, "\n");
	return crypto.createHash("sha256").update(Buffer.from(text, "latin1")).digest("hex");
}

/** "sha256:<hex>" over the sorted paths and their content hashes. */
export function combinedHash(fileHashes: ReadonlyMap<string, string>): string {
	const hash = crypto.createHash("sha256");
	for (const rel of [...fileHashes.keys()].sort()) hash.update(`${rel}\0${fileHashes.get(rel)}\n`);
	return `sha256:${hash.digest("hex")}`;
}

/** The version and the stats of the source files, now. Cheap (a stat per file): call it as the process starts. */
export function captureRunningBuild(root: string = SERVER_ROOT): RunningBuild {
	return {
		root,
		pid: process.pid,
		startedAt: new Date(Date.now() - process.uptime() * 1000).toISOString(),
		version: readVersion(root),
		stamps: stampsOf(root),
		fileHashes: null,
		sourceHash: null,
	};
}

/**
 * Hashes the files captured at start. A file whose stat changed since the
 * capture may no longer hold what the process loaded, so the hashes then stay
 * null (describeServerProcess counts any stat change as a change).
 */
export async function hashRunningBuild(build: RunningBuild): Promise<void> {
	const hashes = new Map<string, string>();
	for (const [rel, stamp] of build.stamps) {
		const file = path.join(build.root, rel);
		const bytes = await fs.promises.readFile(file);
		if (!sameStamp(stampOf(file) ?? undefined, stamp)) return;
		hashes.set(rel, contentHash(bytes));
	}
	build.fileHashes = hashes;
	build.sourceHash = combinedHash(hashes);
}

/** The last answer per build, kept while the stats on disk stay the same. */
const lastReports = new WeakMap<RunningBuild, { signature: string; report: ServerProcessReport }>();

/**
 * Compares the running build with the files on disk now. A file whose stat
 * changed is read and compared by content, so a new file time alone (a copy
 * that kept or re-stamped it) is no change. Without the start's hashes, any
 * stat change counts. `replacedPluginFolder`: the Claude Code plugin version
 * folder this process runs from when an update replaced it (it holds
 * .orphaned_at), else null; the files there do not change, but the plugin
 * runs from another folder after a restart.
 */
export function describeServerProcess(build: RunningBuild, options: { replacedPluginFolder?: string | null } = {}): ServerProcessReport {
	const now = stampsOf(build.root);
	const version = readVersion(build.root);
	const signature = `${version}|${build.sourceHash}|${[...now].map(([rel, s]) => `${rel}:${s.size}:${s.mtimeMs}`).join("|")}`;
	let report = lastReports.get(build)?.signature === signature ? lastReports.get(build)!.report : undefined;
	if (report === undefined) {
		report = compareWithDisk(build, now, version);
		lastReports.set(build, { signature, report });
	}
	const replaced = options.replacedPluginFolder ?? null;
	if (replaced === null) return report;
	return {
		...report,
		restartNeeded: true,
		replacedByPluginUpdate: true,
		note: report.note
			? `${report.note} Claude Code also replaced its plugin folder ${replaced} with an update.`
			: `This MCP server process (pid ${build.pid}, started ${build.startedAt}) runs unity-mcp ${build.version ?? "(unknown version)"} from ${replaced}, a Claude Code plugin version folder that a plugin update replaced (it holds .orphaned_at). Restart Claude Code to run the updated plugin; Claude Code removes this folder some days later.`,
	};
}

function compareWithDisk(build: RunningBuild, now: Map<string, FileStamp>, version: string | null): ServerProcessReport {
	const changed: string[] = [];
	const onDiskHashes = build.fileHashes ? new Map<string, string>() : null;
	for (const rel of new Set([...build.stamps.keys(), ...now.keys()])) {
		const before = build.stamps.get(rel);
		const after = now.get(rel);
		if (after === undefined) {
			changed.push(rel);
			continue;
		}
		const known = build.fileHashes?.get(rel);
		if (sameStamp(before, after)) {
			if (onDiskHashes && known !== undefined) onDiskHashes.set(rel, known);
			continue;
		}
		// Stat changed, or the file is new: its content decides.
		let current: string | null = null;
		try {
			current = contentHash(fs.readFileSync(path.join(build.root, rel)));
		} catch {
			// Gone or unreadable since the stat: a change.
		}
		if (current === null || known === undefined || current !== known) changed.push(rel);
		if (onDiskHashes && current !== null) onDiskHashes.set(rel, current);
	}
	changed.sort();
	const runsFilesOnDisk = changed.length === 0 && version === build.version;
	const onDiskHash = runsFilesOnDisk ? build.sourceHash : onDiskHashes ? combinedHash(onDiskHashes) : null;
	const report: ServerProcessReport = {
		pid: build.pid,
		startedAt: build.startedAt,
		version: build.version,
		sourceHash: build.sourceHash,
		runsFilesOnDisk,
		restartNeeded: !runsFilesOnDisk,
		onDisk: {
			version,
			sourceHash: onDiskHash,
			...(changed.length > 0 && { changedFiles: changed.slice(0, CHANGED_FILES_LISTED), changedFileCount: changed.length }),
		},
	};
	if (!runsFilesOnDisk) {
		const count = changed.length === 1 ? "1 of its files" : `${changed.length} of its files`;
		const onDiskVersion = version !== build.version ? ` (on disk now: unity-mcp ${version ?? "(unknown version)"})` : "";
		report.note = `This MCP server process (pid ${build.pid}) started ${build.startedAt} with unity-mcp ${build.version ?? "(unknown version)"}; ${count} in ${build.root} changed since${onDiskVersion}. It still runs the code it loaded at start: restart the MCP host, or reconnect the unity-mcp server in it, to load the new code.`;
	}
	return report;
}

let recorded: RunningBuild | null = null;

/** Records the build of this server process (src/server.ts), for the status and doctor tools. */
export function recordRunningBuild(build: RunningBuild): RunningBuild {
	recorded = build;
	return build;
}

/** The build src/server.ts recorded; null in the CLI and in tests. */
export function recordedRunningBuild(): RunningBuild | null {
	return recorded;
}
