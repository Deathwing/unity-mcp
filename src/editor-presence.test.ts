// Editors vs Hub's "unity.exe serve" helper and import workers.

import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { parseEditorProcess, type EditorProcessInfo } from "./editor-log.js";
import { classifyUnityPresence, presenceVerdict, probeUnityPresence, type UnityPresence } from "./editor-presence.js";
import { createLocalToolRegistry, unityProcessCheck } from "./local-tools.js";
import { UnityBridge } from "./unity-bridge.js";

const HELPER_UNQUOTED: EditorProcessInfo = { pid: 7560, commandLine: "C:/Program Files/Unity Hub/resources/unity.exe serve" };
const HELPER_QUOTED: EditorProcessInfo = { pid: 7561, commandLine: '"C:\\Program Files\\Unity Hub\\resources\\unity.exe" serve' };
const HELPER_BY_IMAGE: EditorProcessInfo = { pid: 7562, commandLine: "", executablePath: "C:\\Program Files\\Unity Hub\\resources\\unity.exe" };
const EDITOR: EditorProcessInfo = { pid: 41040, commandLine: '"C:\\Program Files\\Unity\\Hub\\Editor\\6000.6.4f1\\Editor\\Unity.exe" -projectPath "C:\\Work\\SpaceGame"', startTimeMs: 1_000 };
const WORKER: EditorProcessInfo = { pid: 5000, commandLine: '"C:\\...\\Unity.exe" -batchMode -name AssetImportWorker0 -projectPath "C:\\Work\\SpaceGame"' };
const ELEVATED: EditorProcessInfo = { pid: 9000, commandLine: "" };

test("Hub's helper is recognised however its command line is written", () => {
	for (const helper of [HELPER_UNQUOTED, HELPER_QUOTED, HELPER_BY_IMAGE]) {
		assert.equal(parseEditorProcess(helper).isHelper, true, JSON.stringify(helper));
	}
	assert.equal(parseEditorProcess(EDITOR).isHelper, false);
	assert.equal(parseEditorProcess(ELEVATED).isHelper, false, "an unreadable command line stays an editor (project unknown)");
	assert.equal(parseEditorProcess(EDITOR).startTimeMs, 1_000);
});

test("presence: helper-only and worker-only hosts have no editor", () => {
	const parse = (rows: EditorProcessInfo[]) => rows.map(parseEditorProcess);
	assert.deepEqual(classifyUnityPresence([7560], parse([HELPER_UNQUOTED])), { state: "none", editors: [], helpers: [{ pid: 7560, kind: "unity-hub-helper" }], workers: [] });
	const mixed = classifyUnityPresence([7560, 41040], parse([HELPER_UNQUOTED, EDITOR]));
	assert.equal(mixed.state, "running");
	assert.deepEqual(mixed.editors, [{ pid: 41040, project: "C:\\Work\\SpaceGame", startTimeMs: 1_000 }]);
	assert.equal(classifyUnityPresence([5000], parse([WORKER])).state, "none", "an orphaned import worker is not an editor");
	assert.equal(classifyUnityPresence([], []).state, "none", "nothing named Unity.exe at all");
	assert.equal(classifyUnityPresence([7560], []).state, "unknown", "the listing failed while Unity.exe runs");
	assert.equal(classifyUnityPresence([7560, 1234], parse([HELPER_UNQUOTED])).state, "unknown", "an unlisted Unity.exe may be an editor");
	assert.deepEqual(classifyUnityPresence([9000], parse([ELEVATED])).editors, [{ pid: 9000, project: null }]);
});

test("a just-launched editor missing from the cached listing forces a fresh one", async () => {
	let relisted = 0;
	const presence = await probeUnityPresence({
		precheck: async () => [7560, 41040],
		list: async () => [HELPER_UNQUOTED],
		relist: async () => (relisted++, [HELPER_UNQUOTED, EDITOR]),
	});
	assert.equal(relisted, 1);
	assert.equal(presence.state, "running");
	const quiet = await probeUnityPresence({ precheck: async () => [], list: async () => { throw new Error("must not list"); }, relist: async () => [] });
	assert.equal(quiet.state, "none", "no Unity.exe: no PowerShell listing at all");
});

test("presence verdict for a project: unknown projects might be ours, known other projects are not", () => {
	const p = (editors: UnityPresence["editors"]): UnityPresence => ({ state: editors.length > 0 ? "running" : "none", editors, helpers: [], workers: [] });
	assert.equal(presenceVerdict(p([]), "C:\\Work\\Game").verdict, "absent");
	assert.equal(presenceVerdict(p([{ pid: 1, project: "C:\\Work\\Other" }]), "C:\\Work\\Game").verdict, "absent");
	assert.deepEqual(presenceVerdict(p([{ pid: 1, project: "C:\\Work\\Other" }]), "C:\\Work\\Game").others, [{ pid: 1, project: "C:\\Work\\Other" }]);
	assert.equal(presenceVerdict(p([{ pid: 1, project: null }]), "C:\\Work\\Game").verdict, "present");
	assert.equal(presenceVerdict(p([{ pid: 1, project: "c:\\work\\game" }]), "C:\\Work\\Game").verdict, process.platform === "win32" || process.platform === "darwin" ? "present" : "absent");
	assert.equal(presenceVerdict({ state: "unknown", editors: [], helpers: [], workers: [] }, "C:\\Work\\Game").verdict, "unknown");
	assert.equal(presenceVerdict(p([{ pid: 1, project: "C:\\Work\\Other" }]), undefined).verdict, "present", "unscoped: any editor");
});

test("doctor and status on a helper-only host: not running, and no package-install advice", async () => {
	const helperOnly: UnityPresence = { state: "none", editors: [], helpers: [{ pid: 7560, kind: "unity-hub-helper" }], workers: [] };
	const check = unityProcessCheck(helperOnly);
	assert.equal(check.status, "fail");
	assert.match(check.detail, /only Unity Hub's helper \(unity\.exe serve, pid 7560\)/);
	assert.equal(unityProcessCheck({ ...helperOnly, state: "unknown", helpers: [] }).status, "warn");

	const bridge = new UnityBridge({ projectPath: "C:\\nonexistent\\unity-presence-test", heartbeatInterval: 60_000 });
	try {
		const tools = createLocalToolRegistry(bridge, { editorPresence: async () => helperOnly });
		const status = await tools.callTool("unity_get_status", {}) as Record<string, unknown>;
		assert.equal(status.unityProcessRunning, false);
		assert.deepEqual(status.unityHelperProcesses, [{ pid: 7560, kind: "unity-hub-helper" }]);
		assert.match(String(status.status), /Unity Hub's helper/);
		assert.match(String(status.status), /unity_open_project/);
		assert.doesNotMatch(String(status.status), /still be loading|bridge has not connected/);
		const doctor = await tools.callTool("unity_doctor", {}) as { checks: Array<{ name: string; status: string; fix?: string }> };
		assert.equal(doctor.checks.find((c) => c.name === "unity-process")?.status, "fail");
		const portFile = doctor.checks.find((c) => c.name === "port-file");
		assert.ok(!portFile || !String(portFile.fix).includes("unity_install_package"), "no package repair for a closed project");
	} finally {
		bridge.destroy();
	}
});
