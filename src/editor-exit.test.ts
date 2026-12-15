import "./test-temp.js";
import assert from "node:assert/strict";
import { EventEmitter } from "node:events";
import type { ChildProcess } from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { matchedExitCrash } from "./crash-context.js";
import { EditorExitWatches, editorExitEvidence, newEditorLaunchId, observeEditorChild, readEditorSession } from "./editor-exit.js";

test("an expired observation or a replacement connection never supplies a quitting witness", async () => {
	let now = 1000;
	const watches = new EditorExitWatches(() => now);
	const first = watches.arm(42, "old-project", 3), concurrent = watches.arm(42, "old-project", 3);
	watches.quitting(42, 4);
	const lost = await watches.wait(first.watchId, 0, () => false);
	assert.equal(lost.outcome, "exited_without_quit_witness");
	watches.quitting(42, 3);
	assert.equal((await watches.wait(concurrent.watchId, 0, () => { throw new Error("unknown"); })).outcome, "pending");
	now += 120001;
	assert.equal((await watches.wait(concurrent.watchId, 0, () => false)).outcome, "expired");
	assert.equal((await watches.wait(first.watchId, 0, () => false)).outcome, "exited_without_quit_witness");
});

test("only the same launched child, pid and project receive its observed exit code", () => {
	const child = Object.assign(new EventEmitter(), { pid: 42 });
	const project = path.resolve("game");
	const launchId = newEditorLaunchId();
	observeEditorChild(launchId, child as ChildProcess, project, "Unity.exe");
	const session = readEditorSession({ pid: 42, launchId }, 42);
	assert.equal(editorExitEvidence(session, project).exitCode, undefined);
	child.emit("exit", 9, null);
	assert.equal(editorExitEvidence(session, project).exitCode, 9);
	assert.equal(editorExitEvidence(session, project + "2").exitCode, undefined);
	assert.equal(editorExitEvidence(readEditorSession({ pid: 43, launchId }, 43), project).exitCode, undefined);
	assert.equal(readEditorSession({ pid: 42, launchId }, 43), null);
	assert.equal(editorExitEvidence({ pid: 42 }, project).exitCode, undefined);
});

test("an exit artifact requires a valid dump PID within its exit window", () => {
	const root = fs.mkdtempSync(path.join(os.tmpdir(), "unity-exit-dump-"));
	try {
		const folder = path.join(root, "Crash_2026-11-11_201300000");
		fs.mkdirSync(folder);
		const file = path.join(folder, "crash.dmp");
		const detectedAt = Date.UTC(2026, 10, 11, 20, 13);
		const exit = { pid: 42, detectedAt, disconnectedAt: detectedAt - 1000 };
		const dump = Buffer.alloc(60);
		for (const [offset, value] of [[0, 0x504d444d], [8, 1], [12, 32], [32, 15], [36, 16], [40, 44], [44, 16], [48, 3], [52, 42], [56, 12345]])
			dump.writeUInt32LE(value, offset);
		fs.writeFileSync(file, dump);
		assert.equal(matchedExitCrash(exit, [root])?.dumpPath, file);
		assert.equal(matchedExitCrash({ ...exit, pid: 41 }, [root]), null);
		assert.equal(matchedExitCrash({ ...exit, process: { processStartedAt: new Date(54321000).toISOString() } }, [root]), null);
		assert.equal(matchedExitCrash({ ...exit, detectedAt: detectedAt + 600000 }, [root]), null);
		fs.writeFileSync(file, dump.subarray(0, 45));
		assert.equal(matchedExitCrash(exit, [root]), null);
	} finally { fs.rmSync(root, { recursive: true, force: true }); }
});
