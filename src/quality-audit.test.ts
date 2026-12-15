import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { qualityAudit } from "./quality-audit.js";
import type { Obj } from "./player-scenario.js";
const guid = "a".repeat(32);
const prefab = "%YAML 1.1\n--- !u!1 &100\nGameObject:\n  m_Component:\n  - component: {fileID: 2}\n  m_Layer: 9\n";
async function fixture() {
	const project = await fs.mkdtemp(path.join(testTempDir, "audit-"));
	const dir = path.join(project, "Assets");
	await fs.mkdir(dir);
	const add = async (name: string, value: string, id = guid) => {
		await fs.writeFile(path.join(dir, name), value);
		if (id) await fs.writeFile(path.join(dir, name + ".meta"), "guid: " + id + "\n");
	};
	return { project, add };
}
test("audit finds broken links, duplicate identifiers and null scripts, with evidence and paging", async () => {
	const { project, add } = await fixture();
	const value = prefab + "--- !u!114 &3\nMonoBehaviour:\n  m_Script: {fileID: 0}\n";
	await add("A.prefab", value);
	await add("B.prefab", value);
	const args = { forbiddenLayers: [9], includeUnreferenced: true };
	const audit = await qualityAudit(args, project);
	assert.equal(audit.verdict, "fail");
	const findings = audit.findings as Obj[];
	assert.deepEqual((findings.find(f => f.code === "BROKEN_LOCAL_LINK")?.evidence), { fileId: "100", field: "- component", target: "2" });
	for (const code of ["DUPLICATE_GUID", "NULL_SCRIPT", "DUPLICATE_CONTENT", "NO_INCOMING_LINKS", "FORBIDDEN_LAYER"])
		assert.ok(findings.some(f => f.code === code), code);
	const second = await qualityAudit({ ...args, limit: 1, offset: 1 }, project);
	assert.deepEqual(second.findings, findings.slice(1, 2));
	assert.equal(second.nextOffset, 2);
	assert.deepEqual(second.counts, audit.counts);
});
test("package references and stripped components are not declared missing, policy severity is configurable", async () => {
	const { project, add } = await fixture();
	await add("A.prefab", prefab + "--- !u!114 &2 stripped\nMonoBehaviour:\n  m_Script: {fileID: 0}\n" +
		"--- !u!114 &4\nMonoBehaviour:\n  m_Script: {fileID: 11500000, guid: " + "b".repeat(32) + ", type: 3}\n");
	const audit = await qualityAudit({ forbiddenLayers: [9] }, project);
	assert.equal(audit.verdict, "pass");
	assert.deepEqual(audit.counts, { error: 0, warning: 1, info: 1 });
	assert.equal((await qualityAudit({ forbiddenLayers: [9], failOn: "warning" }, project)).verdict, "fail");
	assert.deepEqual(await fs.readdir(project), ["Assets"]);
	await add("Wrong.prefab", "%YAML 1.1\n--- !u!1 &1\nGameObject:\n", "b".repeat(32));
	const broken = await qualityAudit({}, project);
	assert.ok((broken.findings as Obj[]).some(f => f.code === "INVALID_SCRIPT_TARGET"));
});
test("skipped binary inputs, missing metadata and cancellation stay explicit", async () => {
	const { project, add } = await fixture();
	await add("A.unity", "\0binary", "");
	const audit = await qualityAudit({}, project);
	assert.equal(audit.verdict, "inconclusive");
	assert.equal((audit.coverage as Obj).skipped, 1);
	assert.equal((await qualityAudit({}, project, AbortSignal.abort())).code, "CANCELED");
});
