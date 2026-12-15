// editor-presence.ts — is a Unity EDITOR running, as opposed to any Unity.exe?
//
// Unity Hub keeps a "unity.exe serve" helper alive, and every editor spawns
// AssetImportWorker processes, all with the same image name. An image-name
// check therefore reports "Unity is running" with every editor closed, and
// status/doctor/the bridge then wait for, or advise repairing, an editor that
// does not exist. This probe answers with the editors themselves:
//
//  1. a cheap process-name check (tasklist / pgrep) with the PIDs: none at all
//     means "none" without spawning PowerShell;
//  2. the (cached) command-line listing, parsed with parseEditorProcess, minus
//     helpers and workers. A PID the cheap check saw but the cached listing
//     lacks (an editor launched after the listing was cached) forces a fresh
//     listing, so a just-opened editor is never reported absent;
//  3. "unknown" whenever the listing cannot be trusted (it failed, or a
//     Unity.exe stays unlisted) — callers treat unknown like running.
//
// Async throughout: the bridge calls it from send(), on the event loop that
// also carries heartbeats and HTTP sessions.

import * as child_process from "node:child_process";
import * as path from "node:path";
import {
	invalidateProcessCache,
	listUnityProcessesCached,
	parseEditorProcess,
	sameProject,
	type EditorProcessInfo,
	type ParsedEditorProcess,
} from "./editor-log.js";

export type PresenceState = "none" | "running" | "unknown";

export interface UnityPresence {
	/** none: no editor process (helpers/workers do not count); running: at least one editor; unknown: could not tell. */
	state: PresenceState;
	/** Editor processes; `project` only when its -projectPath is known and absolute. */
	editors: Array<{ pid: number; project: string | null; logFile?: string; startTimeMs?: number }>;
	/** Unity Hub's "unity.exe serve" helper processes. */
	helpers: Array<{ pid: number; kind: "unity-hub-helper" }>;
	/** AssetImportWorker processes (an orphan outlives a crashed editor). */
	workers: number[];
	reason?: string;
}

/**
 * An editor's project only counts when the command line gives it absolutely,
 * in Windows or POSIX form: the listing's paths are the editor's own, whichever
 * host reads them (a Windows listing parsed in CI on Linux included).
 */
function knownProject(p: ParsedEditorProcess): string | null {
	return p.projectPath && (path.win32.isAbsolute(p.projectPath) || path.posix.isAbsolute(p.projectPath)) ? p.projectPath : null;
}

/**
 * Pure classification. `precheckPids` is what the cheap name check saw (null
 * when it failed or is unavailable); `listing` the parsed command-line
 * listing (null when it failed).
 */
export function classifyUnityPresence(precheckPids: readonly number[] | null, listing: readonly ParsedEditorProcess[] | null): UnityPresence {
	const empty = { editors: [], helpers: [], workers: [] };
	if (precheckPids !== null && precheckPids.length === 0) return { state: "none", ...empty };
	if (listing === null || listing.length === 0) {
		return precheckPids === null && listing !== null
			? { state: "unknown", ...empty, reason: "the process check failed and the listing is empty" }
			: { state: "unknown", ...empty, reason: "Unity.exe is running but its command lines could not be listed" };
	}
	const editors = listing.filter((p) => !p.isWorker && !p.isHelper)
		.map((p) => ({ pid: p.pid, project: knownProject(p), ...(p.logFile && { logFile: p.logFile }), ...(p.startTimeMs !== undefined && { startTimeMs: p.startTimeMs }) }));
	const helpers = listing.filter((p) => p.isHelper && !p.isWorker).map((p) => ({ pid: p.pid, kind: "unity-hub-helper" as const }));
	const workers = listing.filter((p) => p.isWorker).map((p) => p.pid);
	if (editors.length > 0) return { state: "running", editors, helpers, workers };
	const listed = new Set(listing.map((p) => p.pid));
	const unlisted = (precheckPids ?? []).filter((pid) => !listed.has(pid));
	if (unlisted.length > 0) return { state: "unknown", editors, helpers, workers, reason: `Unity.exe pid ${unlisted.join(", ")} is not in the process listing` };
	return { state: "none", editors, helpers, workers };
}

/**
 * Whether the editor for `projectPath` (or any editor, unscoped) can be
 * running. Only "absent" justifies failing fast: no editor at all, or only
 * editors whose -projectPath is known and names another project. An editor
 * with an unknown project might be this one.
 */
export function presenceVerdict(presence: UnityPresence, projectPath: string | undefined): {
	verdict: "absent" | "present" | "unknown";
	/** Editors that could be this project's. */
	candidates: UnityPresence["editors"];
	/** Editors known to serve other projects. */
	others: UnityPresence["editors"];
} {
	if (presence.state === "unknown") return { verdict: "unknown", candidates: [], others: [] };
	if (presence.state === "none") return { verdict: "absent", candidates: [], others: [] };
	if (!projectPath) return { verdict: "present", candidates: presence.editors, others: [] };
	const candidates = presence.editors.filter((e) => e.project === null || sameProject(e.project, projectPath));
	const others = presence.editors.filter((e) => e.project !== null && !sameProject(e.project, projectPath));
	return { verdict: candidates.length > 0 ? "present" : "absent", candidates, others };
}

function execFileText(file: string, args: string[], timeoutMs: number): Promise<{ code: number; stdout: string }> {
	return new Promise((resolve, reject) => {
		// windowsHide: a console child of a console-less parent (an MCP host) would
		// otherwise flash a console window and can knock a fullscreen app out of the foreground.
		child_process.execFile(file, args, { encoding: "utf8", timeout: timeoutMs, windowsHide: true }, (err, stdout) => {
			if (!err) return resolve({ code: 0, stdout });
			const code = (err as NodeJS.ErrnoException & { code?: unknown }).code;
			if (typeof code === "number") return resolve({ code, stdout: stdout ?? "" });
			reject(err);
		});
	});
}

/** PIDs of processes named Unity(.exe), or null when the check itself failed. */
export async function unityProcessIds(platform: NodeJS.Platform = process.platform): Promise<number[] | null> {
	try {
		if (platform === "win32") {
			const { code, stdout } = await execFileText("tasklist", ["/FI", "IMAGENAME eq Unity.exe", "/FO", "CSV", "/NH"], 5_000);
			if (code !== 0) return null;
			return [...stdout.matchAll(/^"Unity\.exe","(\d+)"/gim)].map((m) => Number(m[1]));
		}
		// pgrep exits 1 when nothing matches.
		const { code, stdout } = await execFileText("pgrep", ["-x", "Unity"], 5_000);
		if (code === 1) return [];
		if (code !== 0) return null;
		return stdout.split(/\s+/).filter((s) => /^\d+$/.test(s)).map(Number);
	} catch {
		return null;
	}
}

export interface PresenceDeps {
	precheck: () => Promise<number[] | null>;
	list: () => Promise<EditorProcessInfo[]>;
	/** Called when the cached listing misses a PID the precheck saw. */
	relist: () => Promise<EditorProcessInfo[]>;
}

const defaultDeps: PresenceDeps = {
	precheck: () => unityProcessIds(),
	list: () => listUnityProcessesCached(),
	relist: () => {
		invalidateProcessCache();
		return listUnityProcessesCached();
	},
};

/** Host-side editor presence (see the header). Never throws. */
export async function probeUnityPresence(deps: PresenceDeps = defaultDeps): Promise<UnityPresence> {
	try {
		const pids = await deps.precheck();
		if (pids !== null && pids.length === 0) return classifyUnityPresence(pids, []);
		let raw = await deps.list();
		if (pids !== null && pids.some((pid) => !raw.some((r) => r.pid === pid))) raw = await deps.relist();
		// listUnityProcesses returns [] on failure; an empty listing is "could not tell" unless the precheck agrees.
		return classifyUnityPresence(pids, raw.map(parseEditorProcess));
	} catch (err) {
		return { state: "unknown", editors: [], helpers: [], workers: [], reason: err instanceof Error ? err.message : String(err) };
	}
}
