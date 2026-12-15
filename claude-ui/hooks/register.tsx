/**
 * unity-mcp-ui: the Unity editor's state in the Claude Code UI, at no model
 * token cost, plus a one-line state hint for Claude per prompt.
 *
 * Active only in a Unity session: cwd (or a folder above it) holds Assets/ and
 * ProjectSettings/, or the project .mcp.json has a `unity-mcp*` server. Every
 * few seconds it reads the editors' port files (`%TEMP%/unity-mcp.<hash>.port`,
 * written by the editor plugin) and the bound project's detached-job files
 * (`<project>/Temp/UnityMCP/job-*.json`), and keeps a slim snapshot in $.state:
 * - a band above the prompt while the editor is not plainly idle: "Unity ·
 *   SpaceGame · compiling 14s", "dialog needs you: …", "compile errors: …",
 *   "port file stale 40s", "no editor running", with an Open/Close button
 *   ($.ui.status instead in VS Code, which draws no band);
 * - a pane (that button, or /unity-pane) with every editor, which one this
 *   session follows and why, detached jobs and recent state changes;
 * - one toast per poll for what needs noticing: a dialog only the user can
 *   answer, compilation starting to fail, the editor exiting, a job ending;
 * - beside each prompt the user types, a "[unity-mcp-ui] editor state …" line
 *   for Claude while that state is fresh and unambiguous;
 * - an ask before Edit/Write touches Unity-serialized YAML in a project whose
 *   editor is open (SKILL.md golden rule 6).
 *
 * The session token in a port file is deleted as soon as the file is parsed;
 * dialog titles, job names and paths are shown as data, never followed.
 * `npm run setup:claude-ui` loads it in every session through
 * CLAUDE_CODE_PLUGIN_DIRS in ~/.claude/settings.json.
 */
import { atom, read, update } from "claude-code";
import type { EngineInterface, Register } from "claude-code";

import type { BandPart, EditorRow, HistoryEntry, JobRow, View } from "../types";
import {
	GUARD_REASON,
	JOB_FILE,
	JOBS_SHOWN,
	LIST_EVERY_MS,
	PORT_FILE,
	TICK_MS,
	USER_ORIGINS,
	UnityWatch,
	ancestors,
	dur,
	hintLine,
	jobElapsed,
	join,
	needsAsk,
	normPath,
	parseJobFile,
	scopeFor,
	short,
	unityEntries,
	type McpEntries,
	type Poll,
} from "./model";

const PANE = "unity-mcp";
const TITLE = "Unity";
const band = atom({ plugin: "unity-mcp-ui", key: "band" } as const, null);
const view = atom({ plugin: "unity-mcp-ui", key: "view" } as const, null);
const history = atom({ plugin: "unity-mcp-ui", key: "history" } as const, []);
const isPaneOpen = atom({ plugin: "unity-mcp-ui", key: "isPaneOpen" } as const, false);

function clock(ms: number): string {
	const d = new Date(ms);
	return [d.getHours(), d.getMinutes(), d.getSeconds()].map((n) => String(n).padStart(2, "0")).join(":");
}

const tone = (t: BandPart["tone"]) => (t === "red" ? { color: "red" } : t === "yellow" ? { color: "yellow" } : { dimColor: true });
/** A Text color prop only when there is one (no `color: undefined` in a tree). */
const colored = (c: string | undefined) => (c ? { color: c } : {});

async function isDir($: EngineInterface, path: string): Promise<boolean> {
	const stat = await $.fs.stat(path).catch(() => null);
	return stat?.kind === "dir";
}

/** The Unity project around `cwd` and the nearest .mcp.json with unity-mcp entries: one walk up, once per session. */
async function findScope($: EngineInterface, cwd: string) {
	let unityRoot: string | null = null;
	let mcp: McpEntries | null = null;
	for (const dir of ancestors(cwd)) {
		if (!unityRoot && (await isDir($, join(dir, "Assets"))) && (await isDir($, join(dir, "ProjectSettings")))) unityRoot = dir;
		if (!mcp) {
			const text = await $.fs.read(join(dir, ".mcp.json")).catch(() => null);
			if (typeof text === "string") mcp = unityEntries(text, dir);
		}
		if (unityRoot && mcp) break;
	}
	return scopeFor(unityRoot, mcp);
}

/** Where Path.GetTempPath() points: TEMP, TMP, TMPDIR (each distinct one), else /tmp. */
async function tempDirs($: EngineInterface): Promise<string[]> {
	const found = [await $.env.get("TEMP"), await $.env.get("TMP"), await $.env.get("TMPDIR")].filter((d): d is string => !!d && !!d.trim());
	const dirs: string[] = [];
	for (const d of found) if (!dirs.some((x) => normPath(x) === normPath(d))) dirs.push(d);
	return dirs.length ? dirs : ["/tmp"];
}

async function syncPaneOpen($: EngineInterface): Promise<void> {
	const isOpen = (await $.ui.panes().catch(() => [])).some((p) => p.id === PANE);
	if ((await read($, isPaneOpen)) !== isOpen) await update($, isPaneOpen, () => isOpen);
}

/**
 * A poll into $.state. Each value is compared with what the atom holds, not
 * with what this module wrote last: /clear, /resume and /branch reset $.state
 * to its defaults without a new session.start, and the band, the history and
 * the pane flag have to come back even while the editor's state stands still.
 */
async function publish($: EngineInterface, poll: Poll | null): Promise<void> {
	if (poll) {
		if (JSON.stringify(await read($, band)) !== JSON.stringify(poll.band)) await update($, band, () => poll.band);
		await update($, view, () => poll.view);
		if (JSON.stringify(await read($, history)) !== JSON.stringify(poll.history)) await update($, history, () => poll.history);
	}
	await syncPaneOpen($);
}

async function openPane($: EngineInterface): Promise<void> {
	await $.ui.open({ id: PANE, title: TITLE, closeOnEscape: true });
	await syncPaneOpen($);
}

/** What the poller keeps between ticks (module variables: a hot reload starts them over). */
type Poller = {
	watch: UnityWatch;
	temps: string[];
	isPolling: boolean;
	listedAt: number;
	/** The last poll, written again when /clear, /resume or /branch reset $.state. */
	lastPoll: Poll | null;
	lastStatus: string | undefined;
	/** Parsed job files by name, re-read only when their size or time changes. */
	jobCache: Map<string, { mtimeMs: number; size: number; readAt: number; row: JobRow | null }>;
};

async function tick($: EngineInterface, p: Poller): Promise<void> {
	const w = p.watch;
	const now = await $.clock.now();
	// The temp folder holds thousands of files: list it now and then, read the known port files every tick.
	if (now - p.listedAt >= LIST_EVERY_MS) {
		p.listedAt = now;
		const found: string[] = [];
		for (const dir of p.temps) {
			const entries = await $.fs.list(dir).catch(() => []);
			for (const f of entries) if (PORT_FILE.test(f.name)) found.push(join(dir, f.name));
		}
		w.listed(found, now);
	}
	for (const path of w.paths()) {
		const text = await $.fs.read(path).catch(() => null);
		w.read(path, typeof text === "string" ? text : null, now);
	}
	const dir = w.jobDir(now);
	if (dir) w.jobsSeen(await readJobs($, p, dir, now), now);

	const poll = w.evaluate(now);
	p.lastPoll = poll;
	await publish($, poll);
	if (poll.toasts.length) $.ui.toast(`Unity: ${poll.toasts.join("; ")}`, { timeoutMs: 8000 });

	// VS Code draws no band above the prompt: the same line goes to the plugin's status line there.
	const surfaces: readonly string[] = await $.session.surfaces().catch(() => []);
	const status = surfaces.includes("vscode") ? poll.status : undefined;
	if (status !== p.lastStatus) {
		p.lastStatus = status;
		$.ui.status(status);
	}
}

/** The newest job files' id, tool, state and times. A file can be ~200 KB of results: parsed only when it changed, and only those fields kept. */
async function readJobs($: EngineInterface, p: Poller, dir: string, now: number): Promise<JobRow[]> {
	const entries = await $.fs.list(dir).catch(() => []);
	const files = entries
		.filter((f) => f.kind === "file" && JOB_FILE.test(f.name))
		.sort((a, b) => b.mtimeMs - a.mtimeMs)
		.slice(0, JOBS_SHOWN);
	const rows: JobRow[] = [];
	for (const f of files) {
		const cached = p.jobCache.get(f.name);
		// A listing with no times (mtimeMs 0) re-reads every 10 s instead.
		const isSame = cached && cached.size === f.size && (f.mtimeMs > 0 ? cached.mtimeMs === f.mtimeMs : now - cached.readAt < 10_000);
		let row = cached?.row ?? null;
		if (!isSame) {
			const text = await $.fs.read(join(dir, f.name)).catch(() => null);
			row = typeof text === "string" ? (parseJobFile(text) ?? row) : row;
			p.jobCache.set(f.name, { mtimeMs: f.mtimeMs, size: f.size, readAt: now, row });
		}
		if (row) rows.push(row);
	}
	return rows;
}

export const register: Register = (on) => {
	let cwd = "";
	/** Set once session.start finds a Unity session; null otherwise. */
	let poller: Poller | null = null;

	on("session.start", async ($, e, next) => {
		cwd = e.cwd || (await $.session.cwd());
		const scope = await findScope($, cwd).catch(() => null);
		// Not a Unity session: nothing more, no timers.
		if (!scope) return next(e);

		await $.command.register({ name: "unity-pane", description: "Show Unity editors, detached jobs and recent editor state changes", immediate: true }).catch(() => undefined);
		const p: Poller = {
			watch: new UnityWatch(scope, await $.clock.now(), await read($, history)),
			temps: await tempDirs($),
			isPolling: false,
			listedAt: -Infinity,
			lastPoll: null,
			lastStatus: undefined,
			jobCache: new Map(),
		};
		poller = p;
		await syncPaneOpen($);

		const poll = async () => {
			if (p.isPolling) return;
			p.isPolling = true;
			try {
				await tick($, p);
			} catch {
				// a refused read or a malformed file: try again on the next tick
			} finally {
				p.isPolling = false;
			}
		};
		void poll();
		$.clock.every(TICK_MS, () => void poll());
		return next(e);
	});

	// /clear, /resume and /branch (source fork) reset $.state and fire no session.start:
	// write the last poll back at once (the next tick would too, comparing with the atoms).
	on("classic.SessionStart", async ($, e, next) => {
		if (poller && (e.source === "clear" || e.source === "resume" || e.source === "fork")) await publish($, poller.lastPoll).catch(() => undefined);
		return next(e);
	}).catch(($, e, next) => next(e));

	on("command.run", { command: "unity-pane" }, async ($) => {
		await openPane($);
		return {};
	});

	on("ui.close", { id: PANE }, async ($, e, next) => {
		const closed = await next(e);
		await syncPaneOpen($);
		return closed;
	}).catch(($, e, next) => next(e));

	// A hint for Claude beside the person's own prompt: never a plugin's, a peer's or a notification's.
	on("prompt.submit", async ($, e, next) => {
		if (e.command || e.isMeta || !USER_ORIGINS.has(e.origin?.kind ?? "")) return next(e);
		const snapshot = await read($, view);
		const line = snapshot ? hintLine(snapshot, await $.clock.now()) : null;
		return line ? next({ ...e, context: [...(e.context ?? []), line] }) : next(e);
	}).catch(($, e, next) => next(e));

	// Golden rule 6: ask before hand-editing serialized Unity YAML while its editor is open. Never
	// allows, never loosens a deny; an advisory guard, so if it fails Claude Code's own verdict stands.
	on("tool.check", { tool: /^(Edit|Write|MultiEdit)$/ }, async ($, e, next) => {
		const input = e.input as { file_path?: unknown } | null;
		const file = typeof input?.file_path === "string" ? input.file_path : "";
		const snapshot = await read($, view);
		const isRecent = snapshot !== null && (await $.clock.now()) - snapshot.at < 60_000;
		if (!file || !snapshot || !isRecent || !needsAsk(file, cwd, snapshot.guardRoots)) return next(e);
		const verdict = await next(e);
		return verdict.decision === "deny" ? verdict : { decision: "ask", reason: GUARD_REASON };
	}).catch(($, e, next) => next(e));

	on("ui.render", { component: "AbovePrompt" }, async ($, e, next) => {
		if (e.props.hasSurvey) return next(e);
		// Compose: what other mods and the engine draw here stays.
		const below = await next(e);
		const line = await read($, band);
		if (!line) return below;
		const { Box, Button, Text } = $.ui.resolve(e);
		const isOpen = await read($, isPaneOpen);

		return (
			<Box flexDirection="column">
				{below}
				<Box>
					<Text dimColor>Unity{line.project ? ` · ${line.project}` : ""}</Text>
					{line.parts.map((p) => (
						<Text {...tone(p.tone)}> · {p.text}</Text>
					))}
					<Text> </Text>
					<Button
						key="unity-mcp-ui-toggle"
						label={isOpen ? "Close" : "Open"}
						onPress={async () => {
							if (isOpen) await $.ui.close({ id: PANE });
							else await openPane($);
							await syncPaneOpen($);
						}}
					/>
				</Box>
			</Box>
		);
	});

	on("ui.render", { component: "Pane", requestId: PANE }, async ($, e) => {
		const { Box, Button, Text } = $.ui.resolve(e);
		const snapshot: View | null = await read($, view);
		const changes: HistoryEntry[] = await read($, history);
		const closeButton = (
			<Button
				key="unity-mcp-ui-close"
				label="Close"
				onPress={async () => {
					await $.ui.close({ id: PANE });
					await syncPaneOpen($);
				}}
			/>
		);
		if (!snapshot) {
			return (
				<Box flexDirection="column">
					<Text dimColor>No Unity state yet: this session is not in a Unity project, or the first read is still running.</Text>
					{closeButton}
				</Box>
			);
		}

		const now = snapshot.at;
		const { scope, binding } = snapshot;
		const bound = snapshot.editors.find((r) => r.isBound);
		const how =
			scope.how === "env"
				? `pinned by UNITY_PROJECT_PATH (.mcp.json ${scope.via ?? "unity-mcp"})`
				: scope.how === "cwd"
					? "the Unity project around the working directory"
					: `the only editor running (.mcp.json ${scope.via ?? "unity-mcp"} pins no project)`;
		const following =
			binding.kind === "ambiguous"
				? `${binding.count} editors match: not guessing. Pin UNITY_PROJECT_PATH, or close one.`
				: binding.kind === "gone"
					? "no editor running"
					: binding.kind === "none"
						? "no editor seen yet"
						: bound
							? `${bound.name}:${bound.port}${binding.kind === "stale" ? ` (port file stale ${dur(binding.ageMs)}: editor hung or exited?)` : binding.kind === "reloading" ? " (port file gone: reloading?)" : ""}`
							: "";
		const editors: EditorRow[] = [...snapshot.editors].sort((a, b) => Number(b.isMatch) - Number(a.isMatch) || a.name.localeCompare(b.name));
		const jobs: JobRow[] = snapshot.jobs;

		return (
			<Box flexDirection="column">
				<Text bold>Following</Text>
				<Text>
					{" "}
					{following}
				</Text>
				<Text dimColor> by {how}</Text>

				<Text> </Text>
				<Text bold>Editors</Text>
				{editors.length === 0 && <Text dimColor> no port files found</Text>}
				{editors.map((r) => (
					<Text>
						{" "}
						<Text {...(r.isBound ? { color: "green" } : { dimColor: true })}>
							{r.isBound ? "●" : "○"}
						</Text>{" "}
						<Text bold={r.isBound}>{r.name}</Text>
						<Text dimColor>:{r.port}</Text> {r.goneAt !== undefined ? "port file gone" : r.state}
						{r.compilationFailed ? <Text color="red"> · compile errors</Text> : ""}
						{r.state === "blocked_by_dialog" && r.goneAt === undefined ? (
							<Text color={r.dialog?.isUserOnly === false ? "yellow" : "red"}> · dialog {r.dialog?.title ? `"${r.dialog.title}"` : "(untitled)"}</Text>
						) : (
							""
						)}
						<Text dimColor>
							{" "}
							· plugin {r.pluginVersion ?? "?"} · written {r.writtenAt === undefined ? "?" : `${dur(now - r.writtenAt)} ago`}
							{r.isMatch ? "" : " · other project"}
						</Text>
					</Text>
				))}

				<Text> </Text>
				<Text bold>Detached jobs</Text>
				{jobs.length === 0 && <Text dimColor> none</Text>}
				{jobs.map((j) => {
					const took = jobElapsed(j, now);
					return (
						<Text>
							{" "}
							<Text dimColor>{short(j.id, 24)}</Text> {j.tool}{" "}
							<Text {...colored(j.state === "failed" || j.state === "interrupted" ? "red" : j.isTerminal ? undefined : "yellow")}>{j.state}</Text>
							<Text dimColor>{took === undefined ? "" : ` · ${dur(took)}`}</Text>
						</Text>
					);
				})}

				<Text> </Text>
				<Text bold>Recent changes</Text>
				{changes.length === 0 && <Text dimColor> none yet</Text>}
				{[...changes]
					.reverse()
					.slice(0, 10)
					.map((c) => (
						<Text>
							{" "}
							<Text dimColor>{clock(c.at)}</Text> {c.text}
						</Text>
					))}
				<Text> </Text>
				{closeButton}
			</Box>
		);
	});
};
