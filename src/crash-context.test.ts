import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import {
	describeBugReporter,
	diagnoseEditorOutage,
	findRecentCrash,
	listCrashFolders,
	locateCrashLog,
	parseBugReporterCommandLine,
	parseCrashFolderTime,
	sizeLabelMismatch,
	type BugReporterEntry,
	type HostScanResult,
	type OutageDeps,
} from "./crash-context.js";
import { parseEditorProcess } from "./editor-log.js";
import { createStartupDialogTool, dialogIdentity, scanHostState, type DialogExecutor, type StartupDialog } from "./startup-dialogs.js";

function withTempDir(fn: (dir: string) => void | Promise<void>): Promise<void> {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-crash-"));
	return Promise.resolve(fn(dir)).finally(() => fs.rmSync(dir, { recursive: true, force: true }));
}

const CRASH_TIME = Date.UTC(2026, 9, 8, 17, 13, 28, 876);
const CRASH_FOLDER = "Crash_2026-10-08_171328876";

const CRASH_LOG = [
	"Unity Editor version: 6000.6.4f1",
	"Reloading assemblies for play mode.",
	"Begin MonoManager ReloadAssembly",
	"=================================================================",
	"\tNative Crash Reporting",
	"=================================================================",
	"Got a UNKNOWN while executing native code.",
	"=================================================================",
	"\tManaged Stacktrace:",
	"=================================================================",
	"\t  at UnityEngineInternal.Input.NativeInputSystem:IOCTL <0x000dd>",
	"=================================================================",
	"Crash!!!",
	"========== OUTPUTTING STACK TRACE ==================",
	"",
	"0x00007FF85B9243D8 (Unity) memcpy",
	"",
	"A crash has been intercepted by the crash handler.",
	"",
].join("\n");

function stub(project: string): string {
	return `COMMAND LINE ARGUMENTS:\nUnity.exe\n-projectPath\n${project}\nSuccessfully changed project path to: ${project}\n` +
		`Logs moved to project-relative Editor.log file, and subsequent logs will only be written to this file. See:\n${project.replace(/\\/g, "/")}/Logs/Editor.log\n`;
}

/** A Unity 6.6 crash that the editor has restarted after: the log rotated to Logs/Editor-prev.log. */
function crashedAndRestarted(dir: string, project: string): { roots: string[]; defaultLog: string } {
	const roots = [path.join(dir, "Crashes")];
	const folder = path.join(roots[0], CRASH_FOLDER);
	fs.mkdirSync(folder, { recursive: true });
	fs.writeFileSync(path.join(folder, "crash.dmp"), "MDMP");
	fs.writeFileSync(path.join(folder, "Editor.log"), stub(project));
	fs.mkdirSync(path.join(project, "Logs"), { recursive: true });
	const prev = path.join(project, "Logs", "Editor-prev.log");
	fs.writeFileSync(prev, CRASH_LOG);
	fs.utimesSync(prev, new Date(CRASH_TIME), new Date(CRASH_TIME - 200));
	fs.writeFileSync(path.join(project, "Logs", "Editor.log"), "Unity Editor version: 6000.6.4f1\nnew session, all fine\n");
	const defaultLog = path.join(dir, "Editor.log");
	fs.writeFileSync(defaultLog, stub(project));
	return { roots, defaultLog };
}

test("crash folder names are UTC times; other names are ignored", () => {
	assert.equal(parseCrashFolderTime(CRASH_FOLDER), CRASH_TIME);
	assert.equal(parseCrashFolderTime("Crash_2026-10-08"), null);
	assert.equal(parseCrashFolderTime("notes"), null);
});

test("a 6.6 crash after a restart is found in Logs/Editor-prev.log, not the crash folder's stub", async () => {
	await withTempDir((dir) => {
		const project = path.join(dir, "SpaceGame");
		const { roots, defaultLog } = crashedAndRestarted(dir, project);
		const folders = listCrashFolders(roots, CRASH_TIME - 1000);
		assert.equal(folders.length, 1);
		assert.deepEqual(listCrashFolders(roots, CRASH_TIME - 1000, 8, 1), [], "the root enumeration exceeded its budget");
		assert.deepEqual(listCrashFolders(roots, CRASH_TIME - 1000, 8, 4), [], "the crash directory exceeded the shared budget");
		assert.deepEqual(listCrashFolders([...roots, ...roots], CRASH_TIME - 1000, 8, 5), [], "discard earlier candidates if a later scan is incomplete");
		assert.equal(path.basename(folders[0].logCopyPath!), "Editor.log");

		const crash = findRecentCrash({ project, sinceMs: CRASH_TIME - 60_000, defaultLogPath: defaultLog, roots, now: CRASH_TIME + 30 * 60_000 });
		assert.ok(crash);
		assert.equal(crash.time, new Date(CRASH_TIME).toISOString());
		assert.equal(crash.ageMinutes, 30);
		assert.equal(crash.logCopy?.startupStubOnly, true, "the crash folder only holds the startup stub");
		assert.equal(path.resolve(crash.log!.path), path.resolve(project, "Logs", "Editor-prev.log"));
		assert.match(crash.log!.why, /rotated to Editor-prev\.log/);
		assert.match(crash.summary!.headline!, /Got a UNKNOWN/);
		assert.deepEqual(crash.summary!.managedFrames, ["UnityEngineInternal.Input.NativeInputSystem:IOCTL"]);
		assert.ok(crash.dumpPath?.endsWith("crash.dmp"));

		// Another project's crash is not ours; an old one is history.
		assert.equal(findRecentCrash({ project: path.join(dir, "Other"), sinceMs: 0, defaultLogPath: defaultLog, roots }), null);
		assert.equal(findRecentCrash({ project, sinceMs: CRASH_TIME + 1, defaultLogPath: defaultLog, roots }), null);
	});
});

test("before a restart the crash is still in Logs/Editor.log; the closest write to the crash wins", async () => {
	await withTempDir((dir) => {
		const project = path.join(dir, "Game");
		fs.mkdirSync(path.join(project, "Logs"), { recursive: true });
		const current = path.join(project, "Logs", "Editor.log");
		const older = path.join(project, "Logs", "Editor-prev.log");
		fs.writeFileSync(current, CRASH_LOG);
		fs.utimesSync(current, new Date(CRASH_TIME), new Date(CRASH_TIME + 2_000));
		fs.writeFileSync(older, CRASH_LOG);
		fs.utimesSync(older, new Date(CRASH_TIME), new Date(CRASH_TIME - 3 * 86_400_000));
		const log = locateCrashLog([{ path: older, why: "prev" }, { path: current, why: "current" }], CRASH_TIME);
		assert.equal(log?.why, "current");
		const stale = locateCrashLog([{ path: older, why: "prev" }], CRASH_TIME);
		assert.match(stale!.why, /older crash/);
		assert.equal(locateCrashLog([{ path: path.join(dir, "missing.log"), why: "x" }], CRASH_TIME), null);
	});
});

const COMMAND_LINE = '"C:/Program Files/Unity/Hub/Editor/6000.6.4f1/Editor/BugReporter/UnityBugReporter.exe" --origin EditorCrash --editor_mode "WindowsStandaloneSupport" ' +
	'--unity_project "C:\\Users\\me\\SpaceGame" --editor_analytics_id 1 --editor_log_option project --editor_log_path "C:/Users/me/SpaceGame/Logs/Editor.log" ' +
	'--attach "C:\\Users\\me\\AppData\\Local\\Temp\\\\BugReporterCrashReportJson\\CrashReport_a6c5.json" ' +
	`--attach "C:\\Users\\me\\AppData\\Local\\Temp\\Unity\\Editor\\Crashes\\${CRASH_FOLDER}\\crash.dmp" ` +
	`--attach "C:\\Users\\me\\AppData\\Local\\Temp\\Unity\\Editor\\Crashes\\${CRASH_FOLDER}\\Editor.log" ` +
	"--crash_report_hash a7c7 --crash_report_id 5f3c2a1b9d8e4f7a6b5c4d3e2f1a0b9c";

test("bug reporter command line: origin, project, attachments and the crash folder they come from", () => {
	const r = parseBugReporterCommandLine(COMMAND_LINE);
	assert.equal(r.origin, "EditorCrash");
	assert.equal(r.project, "C:\\Users\\me\\SpaceGame");
	assert.equal(r.editorLogOption, "project");
	assert.equal(r.attachments.length, 3);
	assert.equal(r.crashReportId, "5f3c2a1b9d8e4f7a6b5c4d3e2f1a0b9c");
	assert.match(r.crashFolder!, new RegExp(`${CRASH_FOLDER}$`));
	assert.equal(r.crashTimeMs, CRASH_TIME);
});

test("bug reporter entry: never answerable, window attachments with the project folder flagged, rotated logs marked", () => {
	const startTime = "2026-10-08T17:13:30.7570910Z";
	const window = {
		reportType: "CrashAuto",
		submitEnabled: false,
		attachments: [
			{ path: "C:\\Users\\me\\SpaceGame", size: "2,3 GB" },
			{ path: "C:\\Users\\me\\SpaceGame\\Logs\\Editor-prev.log", size: "14,7 MB" },
			{ path: "C:\\Users\\me\\SpaceGame\\Logs\\Editor.log", size: "13,8 MB" },
			{ path: "C:\\ProgramData\\Unity\\Editor\\upm.log", size: "1,8 KB" },
		],
		details: "Unity version: 6000.6.4f1 (12bfff696524)\n\nCrash report ID: 5f3c2a1b9d8e4f7a6b5c4d3e2f1a0b9c",
	};
	const started = Date.parse(startTime);
	const stats: Record<string, { mtimeMs: number; size: number }> = {
		"C:\\Users\\me\\SpaceGame\\Logs\\Editor-prev.log": { mtimeMs: started - 2_000, size: 14_439_189 }, // renamed: old mtime, other size
		"C:\\Users\\me\\SpaceGame\\Logs\\Editor.log": { mtimeMs: started + 3_600_000, size: 7_000_000 }, // new session
		"C:\\ProgramData\\Unity\\Editor\\upm.log": { mtimeMs: started - 86_400_000, size: 1_843 },
	};
	const e = describeBugReporter({ processId: 22180, startTime, title: "Unity Bug Reporter", commandLine: COMMAND_LINE, window }, "win32-host", (p) => stats[p] ?? null);
	assert.equal(e.kind, "bug_reporter");
	assert.equal(e.answerable, false);
	assert.equal(e.id, `bug-reporter:22180:${started}`);
	assert.equal(e.reportType, "CrashAuto");
	assert.equal(e.submitEnabled, false);
	assert.equal(e.crash?.crashReportId, "5f3c2a1b9d8e4f7a6b5c4d3e2f1a0b9c");
	assert.equal(e.unityVersion, "6000.6.4f1 (12bfff696524)");
	assert.equal(e.attachmentsSource, "window");
	assert.equal(e.includesProjectFolder, true);
	// The fixture is a Windows reporter's, so its paths are split the Windows way on every host.
	assert.deepEqual(e.attachments.filter((a) => a.changedSinceOpened).map((a) => path.win32.basename(a.path)), ["Editor-prev.log", "Editor.log"]);
	assert.match(e.advice, /never submit/);

	// No window read: fall back to the command line and say the window may list more.
	const bare = describeBugReporter({ processId: 1, commandLine: COMMAND_LINE }, "win32-host", () => null);
	assert.equal(bare.attachmentsSource, "command-line");
	assert.equal(bare.attachments.length, 3);
	assert.equal(bare.includesProjectFolder, false);
	assert.match(bare.windowNote!, /may list more/);
	assert.match(describeBugReporter({ processId: 1, window: { timedOut: true } }).windowNote!, /timed out/);
});

test("size labels: 1024-based with one decimal and either decimal separator", () => {
	assert.equal(sizeLabelMismatch("13,8 MB", 14_439_189), false);
	assert.equal(sizeLabelMismatch("14,7 MB", 14_439_189), true);
	assert.equal(sizeLabelMismatch("1.8 KB", 1_843), false);
	assert.equal(sizeLabelMismatch("512 B", 513), true);
	assert.equal(sizeLabelMismatch("huge", 1), false, "unknown labels never claim a change");
});

// ─── unity_get_status outage diagnosis ───────────────────────

const PROJECT = path.resolve(os.tmpdir(), "SpaceGame");

function deps(over: Partial<OutageDeps> & { scans?: unknown[] } = {}): OutageDeps {
	const scans = over.scans ?? [];
	return {
		platform: "win32",
		listEditors: async () => [],
		scanHost: async (args) => {
			scans.push(args);
			return { dialogs: [], bugReporters: [] };
		},
		bugReporterPids: () => [],
		findCrash: () => null,
		now: () => CRASH_TIME + 10 * 60_000,
		...over,
	};
}

const sceneBackup: HostScanResult["dialogs"][number] = {
	id: "win32-host:777:1:abc",
	kind: "scene_backup",
	processId: 777,
	title: "Scene Backup Detected",
	message: "Unity found scene backups from a session that did not exit cleanly.",
	buttons: [{ index: 0, label: "&Keep Backups", isDefault: true }, { index: 1, label: "Discard Backups", isDefault: false }],
	answerable: true,
};

test("a live editor blocked by a native startup dialog is reported as blocked, not loading", async () => {
	const scans: unknown[] = [];
	const report = await diagnoseEditorOutage(
		{ project: PROJECT, unityRunning: true },
		deps({
			scans,
			listEditors: async () => [parseEditorProcess({ pid: 777, args: ["Unity", "-projectPath", PROJECT] }), parseEditorProcess({ pid: 5, args: ["Unity", "-projectPath", "D:\\Other"] })],
			scanHost: async (args) => {
				scans.push(args);
				return { dialogs: [sceneBackup], bugReporters: [] };
			},
		}),
	);
	assert.deepEqual(scans, [{ processId: 777, bugReporters: false }], "one bounded scan of that editor only");
	assert.deepEqual(report.editorProcesses, [{ pid: 777, project: PROJECT }]);
	assert.equal(report.blockedByDialog?.title, "Scene Backup Detected");
	assert.deepEqual(report.blockedByDialog?.buttons, ["Keep Backups", "Discard Backups"]);
	assert.match(String(report.blockedByDialog?.hint), /unity_manage_dialog/);
	assert.match(report.status!, /BLOCKED by a native dialog "Scene Backup Detected"/);
	assert.match(report.status!, /it is not loading or importing/);
});

test("a crashed editor that is gone: crash context, the bug reporter, and a relaunch hint", async () => {
	const reporter: BugReporterEntry = describeBugReporter({ processId: 22180, commandLine: COMMAND_LINE.replace("C:\\Users\\me\\SpaceGame", PROJECT) }, "win32-host", () => null);
	const crash = { time: new Date(CRASH_TIME).toISOString(), ageMinutes: 10, folder: "C:\\x", project: PROJECT };
	const report = await diagnoseEditorOutage(
		{ project: PROJECT, unityRunning: true, lastEditorPid: 777, lastEditorExited: true },
		deps({
			listEditors: async () => [parseEditorProcess({ pid: 5, args: ["Unity", "-projectPath", "D:\\Other"] })],
			bugReporterPids: () => [22180],
			findCrash: () => crash,
			scanHost: async (args) => {
				assert.equal(args.skipDialogs, true, "no editor of ours to scan: bug reporters only");
				return { dialogs: [], bugReporters: [reporter, { ...reporter, processId: 9, project: "D:\\Other" }] };
			},
		}),
	);
	assert.equal(report.projectEditorMissing, true);
	assert.deepEqual(report.recentCrash, crash);
	assert.deepEqual(report.bugReporters?.map((r) => r.processId), [22180], "other projects' reporters are filtered out");
	assert.match(report.status!, /No Unity editor is running for .* crashed at .* Relaunch with unity_open_project\. A Unity Bug Reporter window is open \(pid 22180\).*never submit/);
});

test("outage diagnosis degrades quietly and stays out of other editors' business", async () => {
	// Nothing running, no crash: no claims beyond the plain status.
	assert.deepEqual(await diagnoseEditorOutage({ project: PROJECT, unityRunning: false }, deps()), { projectEditorMissing: true, editorProcesses: [], status: `No Unity editor is running for ${PROJECT}. Open it with unity_open_project.` });

	// A failing host scan is reported, never thrown.
	const failing = await diagnoseEditorOutage(
		{ project: PROJECT, unityRunning: true },
		deps({ listEditors: async () => [parseEditorProcess({ pid: 777, args: ["Unity", "-projectPath", PROJECT] })], scanHost: async () => { throw new Error("powershell timed out\nstack"); } }),
	);
	assert.equal(failing.scanError, "powershell timed out");
	assert.equal(failing.status, undefined);

	// Unscoped with several editors: their dialogs are not ours to report.
	const scans: unknown[] = [];
	await diagnoseEditorOutage({ unityRunning: true }, deps({ scans, listEditors: async () => [1, 2].map((pid) => parseEditorProcess({ pid, args: ["Unity", "-projectPath", `D:\\G${pid}`] })) }));
	assert.equal(scans.length, 0);

	// An empty process listing while Unity.exe runs is "unknown", not "missing".
	const unknown = await diagnoseEditorOutage({ project: PROJECT, unityRunning: true }, deps());
	assert.equal(unknown.projectEditorMissing, undefined);

	// Off Windows: no host scan; a running reporter is still named.
	const mac = await diagnoseEditorOutage({ project: PROJECT, unityRunning: false }, deps({ platform: "darwin", bugReporterPids: () => [42], scanHost: async () => { throw new Error("must not scan"); } }));
	assert.equal(mac.bugReporters?.[0].processId, 42);
});

// ─── Hub's helper is not an editor ─────────────────────────────

const HUB_HELPER = { pid: 7560, commandLine: "C:/Program Files/Unity Hub/resources/unity.exe serve" };

test("a listing with only Hub's helper means no editor, scoped or not", async () => {
	const scoped = await diagnoseEditorOutage({ project: PROJECT, unityRunning: true }, deps({ listEditors: async () => [parseEditorProcess(HUB_HELPER)] }));
	assert.equal(scoped.projectEditorMissing, true);
	assert.match(scoped.status!, /^No Unity editor is running for /);
	const unscoped = await diagnoseEditorOutage({ unityRunning: true }, deps({ listEditors: async () => [parseEditorProcess(HUB_HELPER)] }));
	assert.match(unscoped.status!, /^Unity is not running — only Unity Hub's helper \(pid 7560\)/);
	assert.match(unscoped.status!, /unity_open_project/);
});

// ─── The id unity_get_status hands out answers the dialog ─

test("status → answer round trip: the blockedByDialog id answers by label even when the default moved", async () => {
	const native: StartupDialog = {
		handle: "3279908", processId: 2884, title: "Scene Backup Detected", message: "Unity found scene backups.", textComplete: true,
		buttons: [{ handle: "11", index: 0, label: "&Keep Backups", isDefault: true }, { handle: "12", index: 1, label: "Discard Backups", isDefault: false }],
	};
	let scans = 0;
	const presses: Array<Record<string, unknown>> = [];
	// Every scan moves the default (keyboard focus moving between the two buttons).
	const execute: DialogExecutor = async (a) => {
		if (a.action === "answer") {
			presses.push(a);
			return { status: "clicked", closed: true };
		}
		scans++;
		return { dialogs: [{ ...native, buttons: native.buttons.map((b) => ({ ...b, isDefault: b.index === scans % 2 })) }] };
	};
	const report = await diagnoseEditorOutage(
		{ project: PROJECT, unityRunning: true },
		deps({
			listEditors: async () => [parseEditorProcess({ pid: 2884, args: ["Unity", "-projectPath", PROJECT] })],
			scanHost: (args) => scanHostState(args, execute),
		}),
	);
	const blocked = report.blockedByDialog as Record<string, unknown>;
	assert.equal(blocked.answerable, true);
	assert.equal(blocked.textComplete, true);
	const tool = createStartupDialogTool({ callTool: async () => ({}) }, execute, "win32");
	const get = await tool({ action: "get", processId: 2884 }) as Record<string, unknown>;
	assert.equal(dialogIdentity(String(get.id)), dialogIdentity(String(blocked.dialogId)), "status and get name the same dialog");
	const answer = await tool({ action: "answer", dialogId: blocked.dialogId, button: "Keep Backups" }) as Record<string, unknown>;
	assert.equal(answer.status, "clicked");
	assert.equal(presses.length, 1);
	assert.equal(presses[0].checkDefault, false);
});

test("a dialog whose text was read incompletely is not advertised for answering", async () => {
	const report = await diagnoseEditorOutage(
		{ project: PROJECT, unityRunning: true },
		deps({
			listEditors: async () => [parseEditorProcess({ pid: 777, args: ["Unity", "-projectPath", PROJECT] })],
			scanHost: async () => ({ dialogs: [{ ...sceneBackup, answerable: false, textComplete: false }], bugReporters: [] }),
		}),
	);
	const blocked = report.blockedByDialog as Record<string, unknown>;
	assert.equal(blocked.answerable, false);
	assert.equal(blocked.dialogId, undefined);
	assert.match(String(blocked.hint), /inspect it again/);
});
