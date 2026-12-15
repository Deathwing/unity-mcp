import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { runUpgradeRehearsal } from "./upgrade-rehearsal.js";
import { testTempDir } from "./test-temp.js";

const sourceVersion = "2022.3.62f1", targetEditor = "6000.0.84f1";
const packageId = "com.example.feature";
async function fixture() {
	const root = await fs.mkdtemp(path.join(testTempDir, "upgrade-"));
	for (const dir of ["Assets", "ProjectSettings", "Packages", "Library"]) await fs.mkdir(path.join(root, dir));
	await fs.writeFile(path.join(root, "Assets", "Info.txt"), "Game data");
	await fs.writeFile(path.join(root, "Assets", "Info.txt.meta"), "fileFormatVersion: 2\nguid: " + "a".repeat(32) + "\n");
	await fs.writeFile(path.join(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: " + sourceVersion + "\n");
	await fs.writeFile(path.join(root, "Packages", "manifest.json"), JSON.stringify({ dependencies: { [packageId]: "1.0.0" } }));
	await fs.writeFile(path.join(root, "Packages", "packages-lock.json"), JSON.stringify({ dependencies: { [packageId]: { version: "1.0.0" } } }));
	await fs.writeFile(path.join(root, "Library", "old-cache"), "private");
	return root;
}
test("stages independently, checks stale previews and validates migrated files, package pins and bounded Editor evidence", async () => {
	const root = await fixture();
	const request = { targetEditor, packages: { [packageId]: "2.0.0" } };
	const plan = await runUpgradeRehearsal(request, root);
	assert.ok("reviewToken" in plan && plan.reviewToken);
	const approve = plan.reviewToken;
	await assert.rejects(fs.stat(path.join(root, "Library", "UnityMCP")), { code: "ENOENT" });
	await fs.writeFile(path.join(root, "Assets", "Info.txt"), "New data");
	await assert.rejects(runUpgradeRehearsal({ ...request, action: "stage", approve }, root), /current project snapshot/);
	await fs.writeFile(path.join(root, "Assets", "Info.txt"), "Game data");
	const staged = await runUpgradeRehearsal({ ...request, action: "stage", approve }, root);
	assert.ok("project" in staged);
	const stage = staged.project, run = path.dirname(stage);
	assert.match(await fs.readFile(path.join(stage, "ProjectSettings", "ProjectVersion.txt"), "utf8"), /2022\.3/);
	assert.equal((JSON.parse(await fs.readFile(path.join(stage, "Packages", "manifest.json"), "utf8"))).dependencies[packageId], "2.0.0");
	await assert.rejects(fs.stat(path.join(stage, "Library")), { code: "ENOENT" });
	const check = async () => {
		const report = await runUpgradeRehearsal({ action: "validate", runId: staged.runId }, root);
		assert.ok("missing" in report);
		return report;
	};
	assert.equal((await check()).status, "incomplete");
	await fs.writeFile(path.join(stage, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: " + targetEditor + "\n");
	await fs.writeFile(path.join(stage, "Packages", "packages-lock.json"), JSON.stringify({ dependencies: { [packageId]: { version: "2.0.0" } } }));
	await fs.writeFile(path.join(stage, "Assets", "Info.txt"), "Migrated");
	const save = "Saving results to: " + path.join(run, "results.xml");
	const log = ["COMMAND LINE ARGUMENTS:", "Unity", ...staged.editorArgs, "Initialize engine version: " + targetEditor + " (abcd)",
		save, "Test run completed. Exiting with code 0 (Ok). Run completed."].join("\n");
	await fs.writeFile(path.join(run, "editor.log"), log);
	await fs.writeFile(path.join(run, "results.xml"), `<test-run result="Passed" total="1" passed="1" failed="0" skipped="0" inconclusive="0" end-time="today">
  <test-suite><properties><property name="platform" value="EditMode" /></properties><test-case fullname="Migration.Preserved" result="Passed"/></test-suite></test-run>`);
	const report = await check();
	assert.equal(report.status, "validated", JSON.stringify(report));
	assert.equal(report.tests?.passed, 1);
	assert.ok(report.changed.includes("Assets/Info.txt"));
	assert.equal(report.changedPackageCount, 1);
	assert.equal(await fs.readFile(path.join(root, "Assets", "Info.txt"), "utf8"), "Game data");
	assert.equal((JSON.parse(await fs.readFile(path.join(root, "Packages", "manifest.json"), "utf8"))).dependencies[packageId], "1.0.0");
	await fs.writeFile(path.join(run, "editor.log"), log.replace(staged.project, root));
	assert.equal((await check()).status, "incomplete");
	await fs.writeFile(path.join(run, "editor.log"), log + "\nAssets/Broken.cs(1,1): error CS1525: Invalid expression");
	await fs.unlink(path.join(stage, "Assets", "Info.txt.meta"));
	const broken = await check();
	assert.equal(broken.status, "failed");
	assert.deepEqual(new Set(broken.issues.map(i => i.kind)), new Set(["lost-asset-guid", "editor-error"]));
});

test("reports unsupported local and embedded package upgrades and rejects downgrades", async () => {
	const root = await fixture();
	await fs.mkdir(path.join(root, "Packages", packageId));
	await fs.writeFile(path.join(root, "Packages", packageId, "package.json"),
		JSON.stringify({ name: packageId, unity: "6000.2", dependencies: { "com.example.local": "file:../../External" } }));
	const plan = await runUpgradeRehearsal({ targetEditor: "2021.3.1f1", packages: { [packageId]: "2.0.0" } }, root);
	assert.ok("canStage" in plan);
	assert.equal(plan.canStage, false);
	assert.deepEqual(new Set(plan.issues.map(i => i.kind)), new Set(["editor-downgrade", "minimum-editor-version", "local-package-dependency", "embedded-package-overrides-registry"]));
	await assert.rejects(runUpgradeRehearsal({ action: "validate", runId: "../other" }, root));
});
