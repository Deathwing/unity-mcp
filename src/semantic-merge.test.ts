import "./test-temp.js";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { mergeUnityText, runSemanticMerge } from "./semantic-merge.js";

const file = "Assets/Fixture.prefab";
const guid = "11111111222222223333333344444444";
const scene = `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &9007199254740993
GameObject:
  m_Component:
  - component: {fileID: -2}
  m_Layer: 0
  m_Name: Elevator
--- !u!4 &-2
Transform:
  m_GameObject: {fileID: 9007199254740993}
  m_Father: {fileID: 0}
  m_LocalPosition: {x: 0, y: 1, z: 0}
`;
const oursText = scene.replace("Elevator", "Lift");
const theirsText = scene.replace("m_Layer: 0", "m_Layer: 8");
test("classifies overlapped properties and rejects dangling or deleted file IDs", () => {
	const alternative = scene.replace("Elevator", "Elevator B");
	const overlap = mergeUnityText(scene, oursText, alternative);
	assert.deepEqual(overlap.conflicts.map(c => [c.kind, c.property, c.fileId]), [["property", "m_Name", "9007199254740993"]]);
	const resolved = mergeUnityText(scene, oursText, alternative, [{ fileId: "9007199254740993", property: "m_Name", use: "theirs" }]);
	assert.equal(resolved.result, alternative);
	assert.equal(resolved.conflictCount, 0);
	const dangling = mergeUnityText(scene, oursText, scene.replace("m_Father: {fileID: 0}", "m_Father: {fileID: 99}"));
	assert.equal(dangling.conflicts[0].kind, "dangling-local-reference");
	const independent = scene + "--- !u!4 &3\nTransform:\n  m_Father: {fileID: 0}\n";
	const cycle = mergeUnityText(independent, independent.replace("m_Father: {fileID: 0}", "m_Father: {fileID: 3}"),
		independent.replace(/0\}\n$/, "-2}\n"));
	assert.equal(cycle.conflicts[0].kind, "hierarchy-cycle");
	const removed = scene.split("--- !u!4")[0];
	assert.equal(mergeUnityText(scene, scene.replace("y: 1", "y: 3"), removed).conflicts[0].kind, "delete-edit");
	assert.throws(() => mergeUnityText(scene, oursText, theirsText, [{ fileId: "7", property: "unused", use: "ours" }]));
});

test("a real Git merge base yields both edits, and guarded apply and rollback preserve bytes, GUID and index", async () => {
	const root = await fs.mkdtemp(path.join(os.tmpdir(), "semantic-merge-"));
	const project = path.join(root, "Unity");
	await fs.mkdir(path.join(project, "Assets"), { recursive: true });
	const git = (...args: string[]) => execFileSync("git", ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
		"-c", "core.autocrlf=false", "-c", "commit.gpgSign=false", ...args], { cwd: root, windowsHide: true, stdio: "pipe" });
	const dest = path.join(project, file);
	git("init", "--quiet"); git("symbolic-ref", "HEAD", "refs/heads/fixture-ours");
	await fs.writeFile(dest, scene);
	const metadata = `fileFormatVersion: 2\nguid: ${guid}\n`;
	await fs.writeFile(dest + ".meta", metadata);
	git("add", "Unity"); git("commit", "-qm", "base"); git("branch", "fixture-theirs");
	await fs.writeFile(dest, oursText);
	git("commit", "-qam", "ours"); git("checkout", "-q", "fixture-theirs");
	await fs.writeFile(dest, theirsText);
	git("commit", "-qam", "theirs"); git("checkout", "-q", "fixture-ours");
	const fmt = (s: string) => "\uFEFF" + s.replaceAll("\n", "\r\n");
	await fs.writeFile(dest, fmt(oursText));
	const args = { path: file, theirs: "fixture-theirs" };
	const index = path.join(root, ".git", "index"), indexBefore = await fs.readFile(index);
	const preview = await runSemanticMerge(args, project);
	assert.equal(preview.canApply, true);
	assert.equal(preview.changeCount, 2);
	assert.equal(await fs.readFile(dest, "utf8"), fmt(oursText));
	const approve = "reviewToken" in preview && preview.reviewToken;
	await assert.rejects(runSemanticMerge({ ...args, action: "apply", approve: "0".repeat(64) }, project));
	const apply = await runSemanticMerge({ ...args, action: "apply", approve }, project);
	assert.equal(await fs.readFile(dest, "utf8"), fmt(theirsText.replace("Elevator", "Lift")));
	const merged = await fs.readFile(dest);
	await fs.appendFile(dest, "# someone edited this file\r\n");
	const rollback = { ...args, action: "rollback", approve: "rollbackToken" in apply && apply.rollbackToken };
	await assert.rejects(runSemanticMerge(rollback, project));
	await fs.writeFile(dest, merged);
	await runSemanticMerge(rollback, project);
	assert.equal(await fs.readFile(dest, "utf8"), fmt(oursText));
	assert.equal(await fs.readFile(dest + ".meta", "utf8"), metadata);
	assert.deepEqual(await fs.readFile(index), indexBefore);
	await fs.writeFile(dest + ".meta", metadata.replace(guid, "2".repeat(32)));
	assert.equal((await runSemanticMerge(args, project)).conflicts[0].kind, "asset-guid-change");
});
