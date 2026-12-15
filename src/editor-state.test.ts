import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { blockedDoctorCheck, blockedStatusLine, describeEditorState, findScopedPortFile } from "./local-tools.js";
import { EDITOR_STATES, type PortFileInfo } from "./unity-bridge.js";

test("blocked-dialog advice says 'answer it' only for a dialog that can be answered", () => {
	const blocked = "Unity's package security prompt ('Missing signature') is blocking the Unity editor main thread.";
	const security = { blocked, blockedAnswerable: false, securityPrompt: true, blockedCategoryBasis: "title" };
	const inferred = { blocked: "A window drawn by Unity ('署名がありません')", blockedAnswerable: false, securityPrompt: true, blockedCategoryBasis: "import_in_flight" };
	const unanswerable = { blocked: "A modal window drawn by Unity itself ('Unofficial source')", blockedAnswerable: false };
	const answerable = { blocked: "Save changes?", blockedAnswerable: true };

	for (const info of [security, inferred, unanswerable]) {
		const lines = [
			describeEditorState(EDITOR_STATES.blockedByDialog, info) ?? "",
			blockedStatusLine(info),
			blockedDoctorCheck(info, EDITOR_STATES.blockedByDialog).fix ?? "",
		];
		for (const line of lines) {
			assert.doesNotMatch(line, /buttonIndex/, line);
			assert.doesNotMatch(line, /\{action:"answer"/, line);
		}
	}
	assert.match(describeEditorState(EDITOR_STATES.blockedByDialog, security) ?? "", /security prompt.*never answer it/);
	assert.match(blockedDoctorCheck(security, undefined).fix ?? "", /decision belongs to the user/);
	// Classified only because an import was running (localized title): said as likely, not as fact.
	assert.match(describeEditorState(EDITOR_STATES.blockedByDialog, inferred) ?? "", /probably a security prompt.*never answer it.*closes by itself/);
	assert.doesNotMatch(describeEditorState(EDITOR_STATES.blockedByDialog, security) ?? "", /probably/);
	assert.match(describeEditorState(EDITOR_STATES.blockedByDialog, unanswerable) ?? "", /User action required in the Unity Editor/);
	assert.match(blockedStatusLine(unanswerable), /User action required/);

	assert.match(describeEditorState(EDITOR_STATES.blockedByDialog, answerable) ?? "", /\{action:"answer", buttonIndex:N\}/);
	assert.match(blockedDoctorCheck(answerable, undefined).fix ?? "", /buttonIndex:N.*dismiss it in the Unity Editor/);
	// An older plugin says nothing about answerability: the advice is conditional.
	assert.match(describeEditorState(EDITOR_STATES.blockedByDialog, { blocked: "x" }) ?? "", /only when it reports answerable:true/);
	assert.equal(blockedDoctorCheck(security, undefined).status, "fail");
});

test("describeEditorState explains each non-ready state and defers on ready/unknown", () => {
	assert.match(describeEditorState(EDITOR_STATES.settling, {}) ?? "", /settling after startup/);
	assert.match(describeEditorState(EDITOR_STATES.compiling, {}) ?? "", /compiling scripts/);
	assert.match(describeEditorState(EDITOR_STATES.reloading, {}) ?? "", /reloading/);
	assert.match(describeEditorState(EDITOR_STATES.playing, {}) ?? "", /play mode/);
	assert.match(describeEditorState(EDITOR_STATES.blockedByDialog, { blocked: "Save changes?" }) ?? "", /BLOCKED by a modal dialog: Save changes\?/);
	assert.match(describeEditorState(EDITOR_STATES.stalled, {}) ?? "", /stalled/);
	// Ready and legacy port files fall through to the connection/compile reasoning.
	assert.equal(describeEditorState(EDITOR_STATES.ready, {}), null);
	assert.equal(describeEditorState(undefined, {}), null);
});

test("describeEditorState names known busy work and a play-mode transition instead of a stall", () => {
	// Busy with known work (additive to the state) — never modal/hang advice.
	const busy = describeEditorState(EDITOR_STATES.ready, {
		busyWith: { summary: "Unity's main thread is busy with known work: run_command (detached job oig-1350, 2m10s).", activeWork: [{ jobId: "oig-1350" }] },
	}) ?? "";
	assert.match(busy, /run_command \(detached job oig-1350/);
	assert.match(busy, /unity_job/);
	assert.doesNotMatch(busy, /modal|ask the user/);

	const entering = describeEditorState(EDITOR_STATES.playing, { transition: { kind: "entering_play_mode", elapsedMs: 12_400 } }) ?? "";
	assert.match(entering, /entering play mode \(play-mode transition, 12s/);
	assert.doesNotMatch(entering, /stalled/);
	assert.match(describeEditorState(EDITOR_STATES.playing, { transition: { kind: "exiting_play_mode" } }) ?? "", /exiting play mode/);

	// A dialog or a real stall still wins over a stale busy description.
	assert.match(describeEditorState(EDITOR_STATES.stalled, { busyWith: { summary: "busy" } }) ?? "", /stalled/);
	assert.match(describeEditorState(EDITOR_STATES.blockedByDialog, { blocked: "Save?", transition: { kind: "entering_play_mode" } }) ?? "", /BLOCKED/);
});

test("describeEditorState says when play mode produces no frames, with the plugin's reason", () => {
	const reason = "The editor is in the background and Player Settings > Run In Background is off, so Unity pauses play mode until the editor is focused.";
	const frozen = describeEditorState(EDITOR_STATES.playing, { playFrozen: { frozenMs: 7_400, frame: 2737, editorActive: false, runInBackground: false, reason } }) ?? "";
	assert.match(frozen, /produced no frame for 7s/);
	assert.ok(frozen.includes(reason));
	assert.match(frozen, /stall until it runs again/);
	assert.match(describeEditorState(EDITOR_STATES.playing, { playFrozen: {} }) ?? "", /no frame\. Unity has paused its player loop/);
	assert.match(describeEditorState(EDITOR_STATES.playing, { transition: { kind: "entering_play_mode" }, playFrozen: { reason } }) ?? "", /entering play mode/);
});

test("findScopedPortFile honours the configured project and falls back when unscoped", () => {
	const files: PortFileInfo[] = [
		{ port: 52719, project: "D:\\work\\Alpha", pid: 1, state: "ready" },
		{ port: 52720, project: "D:\\work\\Beta", pid: 2, state: "compiling" },
	];
	assert.equal(findScopedPortFile(files, "d:\\work\\beta")?.port, 52720);
	assert.equal(findScopedPortFile(files, "D:\\work\\Gamma"), undefined);
	assert.equal(findScopedPortFile(files, undefined)?.port, 52719);
	// Legacy files without a project match any scope.
	assert.equal(findScopedPortFile([{ port: 1 }], "D:\\work\\Gamma")?.port, 1);
});
