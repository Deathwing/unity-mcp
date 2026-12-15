import { describe, expect, mock, test } from "claude-code/testing";
import type { On } from "claude-code";

import { GUARD_REASON, LIST_EVERY_MS, RELOAD_GRACE_MS, TICK_MS } from "./model";

// A fake token: the real one never appears in a fixture.
const TOKEN = "FAKE-TOKEN-5f0c1e2d3a4b";
const T0 = 1_793_190_000_000;
const TEMP = "C:\\Temp";
const PROJECT = "C:\\Work\\SpaceGame";
const PORT_A = "C:/Temp/unity-mcp.aaaaaaaa.port";
const PORT_B = "C:/Temp/unity-mcp.bbbbbbbb.port";
const UNITY_DIRS = [PROJECT, `${PROJECT}\\Assets`, `${PROJECT}\\ProjectSettings`];

const BAND = {
	plugin: "unity-mcp-ui",
	component: "AbovePrompt",
	props: { hasSurvey: false, isCollapsed: false, isWorking: false, maxRows: 12, bodyColumns: 100, scroll: { offset: 0, bodyRows: 12 }, view: {} },
} as const;
const PANE = {
	plugin: "unity-mcp-ui",
	component: "Pane",
	requestId: "unity-mcp",
	props: { title: "Unity", isFocused: false, bodyColumns: 90, placement: "dock", scroll: { offset: 0, bodyRows: 60 }, view: {} },
} as const;

function port(over: Record<string, unknown> = {}): string {
	return JSON.stringify({
		port: 52719,
		token: TOKEN,
		pid: 4242,
		project: PROJECT,
		state: "ready",
		compilationFailed: false,
		writtenAt: T0,
		sources: { fresh: true, pending: 0, reloadPending: false },
		pluginVersion: "0.17.0",
		...over,
	});
}

const key = (p: string) => p.replace(/\\/g, "/").replace(/\/+$/, "").toLowerCase();
const parentOf = (p: string) => key(p).slice(0, key(p).lastIndexOf("/"));

/**
 * Everything beneath the mod: a file system in memory, the env, a mocked
 * clock, and recorders for toasts, status lines, commands and panes. Each
 * stub stands for the engine, so it answers `{ value }` or `{ deny }`.
 */
function world(on: On, options: { dirs?: string[]; files?: Record<string, string>; surfaces?: string[]; ownState?: boolean } = {}) {
	const dirs = new Set((options.dirs ?? []).map(key));
	const files = new Map<string, { name: string; text: string; mtimeMs: number }>();
	/** With ownState, $.state as a host keeps it (values and versions), so a test can reset it as /clear does. */
	const state = new Map<string, { value: unknown; version: number }>();
	const w = {
		toasts: [] as string[],
		statuses: [] as Array<string | undefined>,
		commands: [] as string[],
		listed: [] as string[],
		reads: [] as string[],
		panes: [] as string[],
		/** Every $.state write the mod made, as JSON. */
		writes: [] as string[],
		/** What /clear, /resume and /branch do to $.state: every value back to its default. */
		resetState() {
			state.clear();
		},
		surfaces: (options.surfaces ?? ["terminal"]) as Array<"terminal" | "desktop" | "vscode" | "mobile">,
		clock: mock.clock(on, { now: T0 }),
		set(path: string, text: string, mtimeMs = T0) {
			files.set(key(path), { name: path.replace(/\\/g, "/").split("/").pop() ?? path, text, mtimeMs });
		},
		remove(path: string) {
			files.delete(key(path));
		},
		async start($: { session: { start: (e: { cwd: string; surface: "terminal" | "desktop" | "vscode" | "mobile" | null; isInteractive: boolean }) => Promise<unknown> } }, cwd = PROJECT) {
			await $.session.start({ cwd, surface: w.surfaces[0] as "terminal", isInteractive: true });
			await w.clock.settle();
		},
	};
	for (const [path, text] of Object.entries(options.files ?? {})) w.set(path, text);
	mock.env(on, { TEMP, TMP: TEMP });

	on("fs.stat", ($, e) => {
		const file = files.get(key(e.path));
		if (dirs.has(key(e.path))) return { value: { kind: "dir", size: 0, mtimeMs: 0, isLink: false } };
		return file ? { value: { kind: "file", size: file.text.length, mtimeMs: file.mtimeMs, isLink: false } } : { deny: `ENOENT: ${e.path}` };
	});
	on("fs.read", ($, e) => {
		w.reads.push(key(e.path));
		const file = files.get(key(e.path));
		return file ? { value: file.text } : { deny: `ENOENT: ${e.path}` };
	});
	on("fs.list", ($, e) => {
		w.listed.push(e.path);
		const dir = key(e.path);
		const entries = [...files.entries()]
			.filter(([path]) => parentOf(path) === dir)
			.map(([, f]) => ({ name: f.name, kind: "file" as const, size: f.text.length, mtimeMs: f.mtimeMs, isLink: false }));
		return entries.length || dirs.has(dir) ? { value: entries } : { deny: `ENOENT: ${e.path}` };
	});
	on("command.register", ($, e) => {
		w.commands.push(e.name);
		return { value: { command: e.name } };
	});
	on("ui.toast", ($, e) => {
		w.toasts.push(e.text);
		return { value: undefined };
	});
	on("ui.status", ($, e) => {
		w.statuses.push(e.text);
		return { value: undefined };
	});
	on("ui.panes", () => ({ value: w.panes.map((id) => ({ id, title: "Unity", isShown: true, isFocused: false, isPlaced: true })) }));
	on("ui.open", ($, e) => {
		if (!w.panes.includes(e.id)) w.panes.push(e.id);
		return { value: { isPlaced: true } };
	});
	on("ui.close", ($, e) => {
		w.panes = w.panes.filter((id) => id !== e.id);
		return { value: undefined };
	});
	on("session.surfaces", () => ({ value: w.surfaces }));
	// Beneath it the kit keeps $.state: this records what the mod writes (and, with ownState, keeps it here).
	const stateKey = (e: { plugin: string; key: string; id?: string }) => `${e.plugin}/${e.key}/${e.id ?? ""}`;
	on("state.get", ($, e, next) => {
		if (!options.ownState) return next(e);
		return { value: state.get(stateKey(e)) ?? { value: undefined, version: 0 } };
	});
	on("state.set", ($, e, next) => {
		w.writes.push(JSON.stringify(e));
		if (!options.ownState) return next(e);
		const held = state.get(stateKey(e)) ?? { value: undefined, version: 0 };
		if (e.ifVersion !== undefined && e.ifVersion !== held.version) return { value: { isSet: false, version: held.version } };
		state.set(stateKey(e), { value: e.value, version: held.version + 1 });
		return { value: { isSet: true, version: held.version + 1 } };
	});
	on("classic.SessionStart", () => ({}));
	on("session.start", ($, e) => ({ cwd: e.cwd }));
	on("prompt.submit", ($, e) => ({ text: e.text, ...(e.context && { context: e.context }) }));
	on("tool.check", ($, e) => {
		const file = (e.input as { file_path?: string } | null)?.file_path ?? "";
		return file.includes("Denied") ? { decision: "deny", reason: "a deny rule" } : { decision: "allow" };
	});
	// What the engine and other mods draw above the prompt.
	on("ui.render", { component: "AbovePrompt" }, ($, e) => {
		const { Text } = $.ui.resolve(e);
		return <Text>engine band</Text>;
	});
	return w;
}

const composer = { kind: "composer" } as const;

describe("gating", () => {
	test("outside a Unity project nothing starts", async ($, on) => {
		const w = world(on, { dirs: ["C:\\Code\\web"], files: { [PORT_A]: port({ compilationFailed: true }) } });
		await w.start($, "C:\\Code\\web");
		await w.clock.advance(60_000);
		expect(w.commands).toEqual([]);
		expect(w.listed).toEqual([]);
		expect(w.toasts).toEqual([]);
		const ui = await $.ui.mount({ ...BAND, surface: "terminal" });
		expect(await ui.findAll({ type: "Text" })).toHaveLength(1);
		await ui.unmount();
		const prompt = await $.prompt.submit({ text: "hi", wait: false, origin: composer });
		expect(prompt.context).toBeUndefined();
		expect((await $.tool.check({ tool: "Edit", input: { file_path: `${PROJECT}\\Assets\\Main.unity` } })).decision).toBe("allow");
	});

	test("lists the temp folder at start and every 30 s, and reads only the known port files each tick", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port() } });
		await w.start($);
		const listings = () => w.listed.filter((p) => key(p) === key(TEMP)).length;
		const reads = (path: string) => w.reads.filter((p) => p === key(path)).length;
		// TEMP and TMP name one folder: listed once.
		expect(listings()).toBe(1);
		// A port file that appears waits for the next listing; the known one is read on every tick.
		w.set(PORT_B, port({ port: 52720, project: "C:\\Work\\Other" }));
		await w.clock.advance(LIST_EVERY_MS - TICK_MS);
		expect(listings()).toBe(1);
		expect(reads(PORT_A)).toBe(LIST_EVERY_MS / TICK_MS);
		expect(reads(PORT_B)).toBe(0);
		await w.clock.advance(TICK_MS);
		expect(listings()).toBe(2);
		expect(reads(PORT_B)).toBe(1);
		await w.clock.advance(LIST_EVERY_MS);
		expect(listings()).toBe(3);
	});

	test("a project .mcp.json with a unity-mcp entry is enough, and its pin binds", async ($, on) => {
		const w = world(on, {
			dirs: ["C:\\Tools"],
			files: { "C:\\Tools\\.mcp.json": JSON.stringify({ mcpServers: { "unity-mcp": { command: "node", env: { UNITY_PROJECT_PATH: PROJECT } } } }), [PORT_A]: port({ compilationFailed: true }) },
		});
		await w.start($, "C:\\Tools");
		expect(w.commands).toEqual(["unity-pane"]);
		const ui = await $.ui.mount({ ...PANE, surface: "terminal" });
		expect(await ui.find({ type: "Text", text: /pinned by UNITY_PROJECT_PATH \(\.mcp\.json unity-mcp\)/ })).toBeDefined();
		await ui.unmount();
	});
});

describe("the port file's token", () => {
	test("never reaches state, drawings, toasts, the status line or Claude", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port() }, surfaces: ["vscode"] });
		await w.start($);
		const blocked = "Unity's package security prompt ('Import Package') is blocking the Unity editor main thread: BODY-TEXT.";
		w.set(PORT_A, port({ state: "blocked_by_dialog", blocked, blockedAnswerable: false, userActionRequired: true, securityPrompt: true, writtenAt: T0 + TICK_MS }));
		await w.clock.advance(TICK_MS);

		const seen: string[] = [...w.toasts, ...w.statuses.map(String)];
		for (const surface of ["terminal", "desktop"] as const) {
			const band = await $.ui.mount({ ...BAND, surface });
			seen.push(JSON.stringify(await band.drawn()));
			await band.unmount();
			const pane = await $.ui.mount({ ...PANE, surface });
			seen.push(JSON.stringify(await pane.drawn()));
			await pane.unmount();
		}
		const prompt = await $.prompt.submit({ text: "hi", wait: false, origin: composer });
		seen.push(JSON.stringify(prompt));
		expect(w.writes.some((t) => t.includes('"key":"view"') && t.includes("SpaceGame"))).toBe(true);
		seen.push(...w.writes);

		for (const text of seen) {
			expect(text).not.toContain(TOKEN);
			expect(text).not.toContain("BODY-TEXT");
		}
		expect(w.toasts).toEqual(['Unity: SpaceGame needs you: dialog "Import Package" in the editor']);
		expect(w.statuses).toEqual(['Unity · SpaceGame · dialog needs you: "Import Package"']);
		expect(seen.some((t) => t.includes("dialog needs you"))).toBe(true);
		expect(prompt.context?.[0]).toContain('dialog "Import Package" (only the user can answer)');
	});
});

describe("the band", () => {
	test("draws under what is beneath it, on terminal and desktop, and opens the pane", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port({ compilationFailed: true }) } });
		await w.start($);
		for (const surface of ["terminal", "desktop"] as const) {
			const ui = await $.ui.mount({ ...BAND, surface });
			expect((await ui.find({ type: "Text", text: /engine band/ }))?.text).toBe("engine band");
			expect(await ui.find({ type: "Text", text: /compile errors: old assemblies still loaded/ })).toBeDefined();
			expect((await ui.find({ key: "unity-mcp-ui-toggle" }))?.props.label).toBe("Open");
			await ui.press({ key: "unity-mcp-ui-toggle" });
			expect(w.panes).toEqual(["unity-mcp"]);
			expect((await ui.find({ key: "unity-mcp-ui-toggle" }))?.props.label).toBe("Close");
			await ui.press({ key: "unity-mcp-ui-toggle" });
			expect(w.panes).toEqual([]);
			await ui.unmount();
		}
		// A survey holds the band: only what is beneath draws.
		const survey = await $.ui.mount({ ...BAND, surface: "terminal", props: { ...BAND.props, hasSurvey: true } });
		expect(await survey.find({ type: "Text", text: /compile errors/ })).toBeUndefined();
		await survey.unmount();
		// A terminal session sets no status line.
		expect(w.statuses).toEqual([]);
	});

	test("debounces compiling, keeps a reload in grace, then says the editor exited", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port({ state: "compiling" }) } });
		await w.start($);
		const bandText = async () => {
			const ui = await $.ui.mount({ ...BAND, surface: "terminal" });
			const texts = (await ui.findAll({ type: "Text" })).map((t) => t.text).join("");
			await ui.unmount();
			return texts;
		};
		expect(await bandText()).toBe("engine band");
		await w.clock.advance(2 * TICK_MS);
		expect(await bandText()).toContain(" · compiling 5s");
		w.remove(PORT_A);
		await w.clock.advance(TICK_MS);
		expect(await bandText()).toContain(" · reloading 0s");
		await w.clock.advance(RELOAD_GRACE_MS);
		expect(await bandText()).toContain(" · reloading");
		expect(w.toasts).toEqual([]);
		await w.clock.advance(TICK_MS);
		expect(await bandText()).toContain("Unity · SpaceGame · no editor running");
		expect(w.toasts).toEqual(["Unity: the SpaceGame editor exited"]);
	});

	test("comes back after /clear resets $.state, with the history and the pane button's label", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port({ compilationFailed: true }) }, ownState: true });
		await w.start($);
		const band = async () => {
			const ui = await $.ui.mount({ ...BAND, surface: "terminal" });
			// Claude Code 2.1.308 hands the engine's band to the hook as what is beneath; later versions draw one row per plugin and list it after.
			const all = (await ui.findAll({ type: "Text" })).map((t) => t.text);
			const texts = [...all.filter((t) => t === "engine band"), ...all.filter((t) => t !== "engine band")].join("");
			const label = (await ui.find({ key: "unity-mcp-ui-toggle" }))?.props.label;
			await ui.unmount();
			return { texts, label };
		};
		const pane = async () => {
			const ui = await $.ui.mount({ ...PANE, surface: "terminal" });
			const drawn = JSON.stringify(await ui.drawn());
			await ui.unmount();
			return drawn;
		};
		const ui = await $.ui.mount({ ...BAND, surface: "terminal" });
		await ui.press({ key: "unity-mcp-ui-toggle" });
		await ui.unmount();
		expect(w.panes).toEqual(["unity-mcp"]);
		expect(await band()).toEqual({ texts: "engine bandUnity · SpaceGame · compile errors: old assemblies still loaded ", label: "Close" });
		expect(await pane()).toContain("SpaceGame: ready (compile errors)");

		// /clear: every value back to its default, no session.start, and the editor's state stands still.
		w.resetState();
		expect((await band()).texts).toBe("engine band");
		w.set(PORT_A, port({ compilationFailed: true, writtenAt: T0 + TICK_MS }));
		await w.clock.advance(TICK_MS);
		// The next tick compares with the atoms and writes everything back.
		expect(await band()).toEqual({ texts: "engine bandUnity · SpaceGame · compile errors: old assemblies still loaded ", label: "Close" });
		expect(await pane()).toContain("SpaceGame: ready (compile errors)");

		// classic.SessionStart after a reset writes the last poll back at once; startup and compaction reset nothing.
		w.resetState();
		await $.classic.SessionStart({ source: "compact" });
		expect((await band()).texts).toBe("engine band");
		await $.classic.SessionStart({ source: "clear" });
		expect(await band()).toEqual({ texts: "engine bandUnity · SpaceGame · compile errors: old assemblies still loaded ", label: "Close" });
		expect(await pane()).toContain("SpaceGame: ready (compile errors)");
		expect(w.toasts).toEqual([]);
	});

	test("VS Code, which draws no band, gets the line as the status", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port({ compilationFailed: true }) }, surfaces: ["vscode"] });
		await w.start($);
		expect(w.statuses).toEqual(["Unity · SpaceGame · compile errors: old assemblies still loaded"]);
		w.set(PORT_A, port({ writtenAt: T0 + TICK_MS }));
		await w.clock.advance(TICK_MS);
		expect(w.statuses).toEqual(["Unity · SpaceGame · compile errors: old assemblies still loaded", undefined]);
	});
});

describe("the prompt hint", () => {
	test("rides the person's prompt only, while the state is fresh and unambiguous", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port() } });
		await w.start($);
		const mine = await $.prompt.submit({ text: "fix the jump", wait: false, origin: composer, context: ["earlier"] });
		expect(mine.context).toEqual([
			"earlier",
			"[unity-mcp-ui] editor state (port file, 0s old): SpaceGame:52719 ready; compilationFailed=false; sources fresh; not playing; no dialog. A hint only: re-check with unity_get_status before destructive actions.",
		]);
		for (const origin of [{ kind: "plugin", name: "other" }, { kind: "peer" }, { kind: "task-notification" }, { kind: "scheduled-trigger" }] as const)
			expect((await $.prompt.submit({ text: "hi", wait: false, origin })).context).toBeUndefined();

		// The editor stops rewriting its port file: no hint once it is 15 s old.
		await w.clock.advance(15_000);
		expect((await $.prompt.submit({ text: "hi", wait: false, origin: composer })).context).toBeUndefined();

		// A second editor for the same project: ambiguous, no hint.
		w.set(PORT_A, port({ writtenAt: T0 + 30_000 }));
		w.set(PORT_B, port({ port: 52720, writtenAt: T0 + 30_000 }));
		await w.clock.advance(15_000);
		expect((await $.prompt.submit({ text: "hi", wait: false, origin: composer })).context).toBeUndefined();
	});
});

describe("rule 6", () => {
	test("asks before Edit/Write/MultiEdit touch Unity YAML in the bound project while its editor is live", async ($, on) => {
		const w = world(on, { dirs: UNITY_DIRS, files: { [PORT_A]: port() } });
		await w.start($);
		const check = (tool: string, file_path: string) => $.tool.check({ tool, input: { file_path, old_string: "a", new_string: "b" }, tool_use_id: "t1" });

		expect(await check("Edit", `${PROJECT}\\Assets\\Scenes\\Main.unity`)).toMatchObject({ decision: "ask", reason: GUARD_REASON });
		expect(await check("Write", `${PROJECT}\\Assets\\Player.prefab`)).toMatchObject({ decision: "ask" });
		expect(await check("MultiEdit", "C:/Work/SpaceGame/ProjectSettings/TagManager.asset")).toMatchObject({ decision: "ask" });
		expect((await check("Edit", `${PROJECT}\\Assets\\Player.cs`)).decision).toBe("allow");
		expect((await check("Edit", "C:\\Work\\Other\\Assets\\Main.unity")).decision).toBe("allow");
		expect((await check("Read", `${PROJECT}\\Assets\\Main.unity`)).decision).toBe("allow");
		// Never loosens: a deny beneath stays a deny.
		expect(await check("Edit", `${PROJECT}\\Assets\\Denied.unity`)).toMatchObject({ decision: "deny", reason: "a deny rule" });

		// The editor exits: past the reload grace, file edits are the only way and pass.
		w.remove(PORT_A);
		await w.clock.advance(TICK_MS + RELOAD_GRACE_MS + TICK_MS);
		expect((await check("Edit", `${PROJECT}\\Assets\\Scenes\\Main.unity`)).decision).toBe("allow");
	});
});

describe("the pane", () => {
	test("/unity-pane opens it with no text for Claude; jobs show without params or results", async ($, on) => {
		const job = JSON.stringify({
			jobId: "j-42",
			tool: "run_tests",
			state: "running",
			submittedAt: new Date(T0 - 72_000).toISOString(),
			elapsedMs: 70_000,
			resumeParams: '{"code":"PARAMS-SECRET"}',
			progress: { title: "PROGRESS-SECRET" },
		});
		const done = JSON.stringify({ jobId: "j-41", tool: "build_player", state: "failed", submittedAt: new Date(T0 - 600_000).toISOString(), error: "ERROR-SECRET", result: { secret: "RESULT-SECRET" } });
		const w = world(on, {
			dirs: UNITY_DIRS,
			files: { [PORT_A]: port({ writtenAt: T0 - 4_000 }), [`${PROJECT}\\Temp\\UnityMCP\\job-j-42.json`]: job, [`${PROJECT}\\Temp\\UnityMCP\\job-j-41.json`]: done },
		});
		await w.start($);

		const ran = await $.command.run({ command: "unity-pane", args: "", origin: composer, presentation: { isFullscreen: true, columns: 160 } });
		expect(ran.text).toBeUndefined();
		expect(w.panes).toEqual(["unity-mcp"]);

		for (const surface of ["terminal", "desktop", "vscode"] as const) {
			const ui = await $.ui.mount({ ...PANE, surface });
			const drawn = JSON.stringify(await ui.drawn());
			expect(drawn).not.toContain("SECRET");
			expect(drawn).not.toContain(TOKEN);
			expect(await ui.find({ type: "Text", text: /j-42 run_tests running · 1m12s/ })).toBeDefined();
			expect(await ui.find({ type: "Text", text: /j-41 build_player failed/ })).toBeDefined();
			expect(await ui.find({ type: "Text", text: /SpaceGame:52719 ready · plugin 0\.17\.0 · written 4s ago/ })).toBeDefined();
			expect(await ui.find({ type: "Text", text: /the Unity project around the working directory/ })).toBeDefined();
			await ui.unmount();
		}
		// The band names the running job too.
		const band = await $.ui.mount({ ...BAND, surface: "desktop" });
		expect(await band.find({ type: "Text", text: / · job run_tests running 1m12s/ })).toBeDefined();
		await band.unmount();

		const pane = await $.ui.mount({ ...PANE, surface: "terminal" });
		await pane.press({ key: "unity-mcp-ui-close" });
		expect(w.panes).toEqual([]);
		await pane.unmount();
	});
});
