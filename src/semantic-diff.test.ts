import "./test-temp.js";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { runSemanticDiff } from "./semantic-diff.js";
import { diffUnity, parseUnity, type Change } from "./semantic-diff-yaml.js";

const guidA = "1234567890abcdef1234567890abcdef";
const guidB = "fedcba0987654321fedcba0987654321";
const scene = `%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &9007199254740993
GameObject:
  m_Name: Elevator
  m_Component:
  - component: {fileID: 9100000000000000}
--- !u!4 &9100000000000000
Transform:
  m_GameObject: {fileID: 9007199254740993}
  m_LocalPosition: {x: 0, y: 1, z: 0}
  m_Father: {fileID: 0}
--- !u!114 &-230
MonoBehaviour:
  m_GameObject: {fileID: 9007199254740993}
  m_Script: {fileID: 11500000, guid: ${guidB}, type: 3}
  m_Enabled: 1
  linked: {fileID: 9100000000000000}
`;

async function fixture() {
	const root = await fs.mkdtemp(path.join(os.tmpdir(), "semantic-diff-"));
	const project = path.join(root, "Unity");
	await fs.mkdir(path.join(project, "Assets"), { recursive: true });
	const git = (...args: string[]) => execFileSync("git", ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
		"-c", "commit.gpgSign=false", "-c", "core.autocrlf=false", ...args], { cwd: root, windowsHide: true, encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }).trim();
	git("init", "--quiet");
	const write = (file: string, value: string | Buffer) => fs.writeFile(path.join(project, "Assets", file), value);
	await write("Lift.unity", scene);
	await write("Lift.unity.meta", `fileFormatVersion: 2\nguid: ${guidA}\n`);
	git("add", ".");
	git("commit", "-qm", "base");
	return { root, project, git, write };
}

test("discovers project-scoped worktree changes and compares immutable revisions independently of the workspace", async () => {
	const { root, project, git, write } = await fixture();
	const modified = scene.replace("m_Name: Elevator", "m_Name: Lift").replace("y: 1", "y: 2").replace("m_Enabled: 1", "m_Enabled: 0");
	await write("Lift.unity", modified);
	await write("Lift.unity.meta", `fileFormatVersion: 2\nguid: ${guidB}\n`);
	await fs.mkdir(path.join(root, "Assets"));
	await fs.writeFile(path.join(root, "Assets", "Other.unity"), modified);
	await write("Untracked.asset", scene);
	const index = path.join(root, ".git", "index");
	const beforeIndex = await fs.readFile(index);
	const workspace = await runSemanticDiff({}, project);
	assert.deepEqual(await fs.readFile(index), beforeIndex);
	assert.deepEqual(workspace.files.map(f => f.path), ["Assets/Lift.unity", "Assets/Untracked.asset"]);
	assert.equal(workspace.complete, true, JSON.stringify(workspace));
	const lift = workspace.files[0];
	assert.equal(lift.baseGuid, guidA);
	assert.equal(lift.targetGuid, guidB);
	assert.ok(lift.changes.some(c => c.kind === "metadata" && c.referenceRisk === "asset-guid-removed-or-changed"));
	assert.ok(lift.changes.some(c => c.kind === "rename" && c.before === "Elevator" && c.after === "Lift"));
	assert.ok(lift.changes.some(c => c.kind === "transform" && c.name === "Lift" && c.gameObjectId === "9007199254740993" && c.property === "m_LocalPosition"));
	assert.ok(lift.changes.some(c => c.type === "MonoBehaviour" && c.script === guidB && c.fileId === "-230" && c.property === "m_Enabled"));
	git("add", "Unity");
	git("commit", "-qm", "raise");
	await write("Lift.unity", scene);
	const committed = await runSemanticDiff({ base: "HEAD~1", target: "HEAD", paths: ["Assets/Lift.unity.meta"] }, project);
	assert.equal(committed.complete, true);
	assert.equal(committed.target, git("rev-parse", "HEAD"));
	assert.deepEqual(committed.files[0], lift);
	const limited = await runSemanticDiff({ base: "HEAD~1", target: "HEAD", maxFiles: 1, maxChanges: 1 }, project);
	assert.equal(limited.omittedFiles, 1);
	assert.equal(limited.omittedChanges, lift.changeCount - 1);
	assert.equal(limited.complete, false);
});

test("prefab modifications match target and property across reorderings, including missing local references", () => {
	const header = `--- !u!1001 &1
PrefabInstance:
  m_Modification:
    m_Modifications:
`;
	const override = (property: string, value: number) => `    - target: {fileID: 90, guid: ${guidA}, type: 3}
      propertyPath: ${property}
      value: ${value}
      objectReference: {fileID: 0}
`;
	const a = parseUnity(header + override("m_Layer", 0) + override("m_LocalPosition.x", 1));
	const b = parseUnity(header + override("m_LocalPosition.x", 3) + override("m_Layer", 0));
	const changes: Change[] = [];
	diffUnity(a, b, change => changes.push(change));
	assert.equal(changes.length, 1);
	assert.deepEqual([changes[0].kind, changes[0].property, changes[0].after], ["prefab-override", "m_LocalPosition.x", { value: "3", objectReference: "{fileID: 0}" }]);
	const withoutTransform = scene.replace(/--- !u!4[\s\S]*?(?=--- !u!114)/, "");
	diffUnity(parseUnity(scene), parseUnity(withoutTransform), change => changes.push(change));
	assert.ok(changes.some(c => c.kind === "object-removed" && c.name === "Elevator" && c.referenceRisk === "removed-file-id"));
	assert.ok(changes.some(c => c.property === "linked" && c.referenceRisk === "missing-local-file-id"));
});

test("stable metadata GUID pairs a moved scene and preserves its property and importer changes", async () => {
	const { project, write } = await fixture();
	await fs.rename(path.join(project, "Assets/Lift.unity"), path.join(project, "Assets/Platform.unity"));
	await fs.rename(path.join(project, "Assets/Lift.unity.meta"), path.join(project, "Assets/Platform.unity.meta"));
	await write("Platform.unity", scene.replace("m_Name: Elevator", "m_Name: Platform"));
	await write("Platform.unity.meta", `fileFormatVersion: 2\nguid: ${guidA}\nDefaultImporter:\n  userData: platform\n`);
	const result = await runSemanticDiff({}, project);
	assert.equal(result.complete, true, JSON.stringify(result));
	assert.equal(result.candidateFiles, 2);
	assert.equal(result.files.length, 1);
	const [moved] = result.files;
	assert.equal(moved.basePath, "Assets/Lift.unity");
	assert.equal(moved.path, "Assets/Platform.unity");
	assert.ok(moved.changes.some(c => c.kind === "asset-moved"));
	assert.ok(moved.changes.some(c => c.kind === "rename" && c.after === "Platform"));
	assert.ok(moved.changes.some(c => c.kind === "metadata" && c.property === "DefaultImporter.userData" && c.after === "platform"));
	assert.equal(result.referenceRisks, 0);
});

test("unchanged referencing properties are flagged when a selected script loses its GUID", async () => {
	const { project, git, write } = await fixture();
	await write("Behave.cs.meta", `fileFormatVersion: 2\nguid: ${guidB}\n`);
	git("add", "Unity");
	git("commit", "-qm", "script importer");
	await fs.unlink(path.join(project, "Assets", "Behave.cs.meta"));
	const result = await runSemanticDiff({ paths: ["Assets/Lift.unity", "Assets/Behave.cs.meta"] }, project);
	assert.ok(result.files[0].changes.some(c => c.property === "m_Script" && c.referenceRisk === "target-guid-removed-at-selected-path"));
});

test("file diagnostics distinguish binary, oversized, absent, LFS and unsupported YAML", async () => {
	const { project, write } = await fixture();
	await write("Binary.asset", Buffer.from([1, 0, 3]));
	await write("Lfs.asset", "version https://git-lfs.github.com/spec/v1\noid sha256:000\nsize 100\n");
	await write("Broken.asset", "This is not a Unity serialized document.");
	await write("Large.asset", Buffer.alloc(2 * 1024 * 1024 + 1));
	const report = await runSemanticDiff({ paths: ["Binary", "Lfs", "Broken", "Large", "Missing"].map(n => "Assets/" + n + ".asset") }, project);
	assert.equal(report.complete, false);
	for (const [i, reason] of [/binary/i, /LFS/, /Unity text/, /limit/, /absent/].entries()) assert.match(report.files[i].diagnostics.join(" "), reason);
	for (const args of [{ base: "--help" }, { target: "HEAD:secrets" }, { paths: ["Assets/../secret.asset"] },
		{ paths: ["Assets/dir:stream.asset"] }, { paths: ["Assets/.git/hidden.asset"] }, { paths: ["Assets/LPT1.asset"] }])
		await assert.rejects(runSemanticDiff(args, project));
});

test("a workspace junction to another folder cannot disclose its serialized contents", async () => {
	const { root, project } = await fixture();
	const outside = path.join(root, "Outside");
	await fs.mkdir(outside);
	await fs.writeFile(path.join(outside, "Other.asset"), scene);
	await fs.symlink(outside, path.join(project, "Assets", "link"), process.platform === "win32" ? "junction" : "dir");
	const result = await runSemanticDiff({ paths: ["Assets/link/Other.asset"] }, project);
	assert.match(result.files[0].diagnostics.join(" "), /link/);
	assert.equal(result.totalChanges, 0);
});
