/**
 * One editor's port file (`%TEMP%/unity-mcp.<hash>.port`), slimmed down: never
 * the session token, never a dialog's body text (only its title).
 */
export type PortInfo = {
	port: number;
	/** The editor process (port files without one are ignored). */
	pid: number;
	/** Project folder as the editor wrote it (Path.GetDirectoryName(Application.dataPath)). */
	project: string;
	/** ready | playing | compiling | reloading | settling | blocked_by_dialog | stalled | unknown */
	state: string;
	compilationFailed?: boolean;
	/** Epoch ms of the editor's last write. */
	writtenAt?: number;
	pluginVersion?: string;
	sources?: { fresh?: boolean; pending?: number; reloadPending?: boolean };
	/** Only while a modal dialog blocks the main thread. */
	dialog?: { title?: string; isUserOnly: boolean; isSecurity: boolean };
	transition?: { kind?: string; elapsedMs?: number };
};

/** A port file as the pane lists it. */
export type EditorRow = PortInfo & {
	/** Port file name (no directory). */
	file: string;
	/** Project folder name. */
	name: string;
	/** Matches this session's project (env pin, cwd, or any when neither). */
	isMatch: boolean;
	isBound: boolean;
	/** The port file is gone (domain reload, or the editor exited). */
	goneAt?: number;
};

/** A detached job's status file (`<project>/Temp/UnityMCP/job-<id>.json`): these fields only, never params or results. */
export type JobRow = {
	id: string;
	tool: string;
	state: string;
	isTerminal: boolean;
	submittedAt?: number;
	finishedAt?: number;
	elapsedMs?: number;
};

/** Which editor this session follows. */
export type Binding =
	| { kind: "bound"; file: string }
	| { kind: "stale"; file: string; ageMs: number }
	| { kind: "reloading"; file: string; since: number }
	| { kind: "ambiguous"; count: number }
	| { kind: "gone"; name?: string }
	| { kind: "none" };

/** How the session picks its editor: a pinned UNITY_PROJECT_PATH, the Unity project around cwd, or the only editor running. */
export type Scope = { how: "env" | "cwd" | "any"; via?: string; targets: string[] };

export type BandPart = { text: string; tone: "red" | "yellow" | "dim" };
export type BandLine = { project: string; parts: BandPart[] };
export type HistoryEntry = { at: number; text: string };

export type View = {
	/** When the poller built it ($.clock.now()). */
	at: number;
	scope: Scope;
	binding: Binding;
	editors: EditorRow[];
	jobs: JobRow[];
	/** Project roots whose serialized YAML the rule-6 guard asks about: live or reloading editors of this session. */
	guardRoots: string[];
};

declare module "claude-code" {
	interface PluginState {
		"unity-mcp-ui": { band: BandLine | null; view: View | null; history: HistoryEntry[]; isPaneOpen: boolean };
	}
}
