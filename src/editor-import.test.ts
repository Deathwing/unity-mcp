import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { hasActiveInitialImport } from "./editor-import.js";

test("initial refresh in a per-user log or Unity redirect must belong to the current project and process", (t) => {
	const root = fs.mkdtempSync(path.join(os.tmpdir(), "editor-import-logs-"));
	t.after(() => fs.rmSync(root, { recursive: true, force: true }));
	const project = path.join(root, "Game");
	const foreign = path.join(root, "Other");
	const userLog = path.join(root, "Editor.log");
	const started = Date.now() - 1000;
	const editor = { project, pid: 1234, startTimeMs: started };
	const active = () => hasActiveInitialImport(editor, [], Date.now(), userLog);
	const prefix = "2026-10-28T10:00:00.123Z|0x5a3c|";
	const stamp = (lines: string[]) => lines.map(line => prefix + line).join("\n") + "\n";
	const log = (owner: string, date = started) => [
		`Date: ${new Date(date).toISOString()}`, "-projectPath", owner, "Application.AssetDatabase Initial Refresh Start",
	];
	const redirect = (file: string) => stamp(["Logs moved to project-relative Editor.log file. See:", file]);

	for (const body of [log(project).join("\n") + "\n", stamp(log(project))]) {
		fs.writeFileSync(userLog, body);
		assert.equal(active(), true);
	}
	assert.equal(hasActiveInitialImport(editor, [{ pid: 4321, project: foreign }], Date.now(), userLog), false, "two potential writers to the shared default");
	fs.writeFileSync(userLog, stamp([...log(project), "Application.AssetDatabase Initial Refresh End"]));
	assert.equal(active(), false, "prefixed end closes the initial import");
	fs.writeFileSync(userLog, stamp(log(foreign)));
	assert.equal(active(), false, "foreign full default");
	fs.writeFileSync(userLog, stamp(log(project, started - 120_000)));
	assert.equal(active(), false, "previous process's default");

	const target = path.join(project, "Logs", "Custom.log");
	fs.mkdirSync(path.dirname(target), { recursive: true });
	fs.writeFileSync(target, stamp(log(project)));
	fs.writeFileSync(userLog, redirect(target));
	assert.equal(active(), true, "the timestamped stub names a non-default log path");
	fs.writeFileSync(target, stamp(log(project, started - 120_000)));
	assert.equal(active(), false, "old session at the requested project's redirected path");

	const wrongTarget = path.join(foreign, "Logs", "Editor.log");
	fs.mkdirSync(path.dirname(wrongTarget), { recursive: true });
	fs.writeFileSync(wrongTarget, stamp(log(project)));
	fs.writeFileSync(userLog, redirect(wrongTarget));
	assert.equal(active(), false, "foreign redirect cannot establish the requested project even with a copied header");
});