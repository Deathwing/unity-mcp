import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { scanProjectAssets, sha256 } from "./project-memory-index.js";
import { runProjectMemory } from "./project-memory.js";
import type { MemoryRecord } from "./project-memory-store.js";

const scriptGuid = "a".repeat(32);
const prefabGuid = "b".repeat(32);
const sceneGuid = "c".repeat(32);
const dataGuid = "d".repeat(32);
const assemblyGuid = "e".repeat(32);
const otherAssemblyGuid = "f".repeat(32);
const deletedGuid = "1".repeat(32);
const yaml = (...references: string[]) => "%YAML 1.1\n--- !u!114 &123\nMonoBehaviour:\n" + references.join("\n") + "\n";
const guidRef = (guid: string) => `{fileID: 11500000, guid: ${guid}, type: 3}`;

async function project() {
	const root = await fs.mkdtemp(path.join(os.tmpdir(), "project-"));
	await fs.mkdir(path.join(root, "Assets"));
	return root;
}

async function asset(root: string, name: string, contents: string, guid: string) {
	const file = name.startsWith("Packages/") ? path.join(root, name) : path.join(root, "Assets", name);
	await fs.writeFile(file, contents);
	await fs.writeFile(file + ".meta", `fileFormatVersion: 2\nguid: ${guid}\n`);
}

test("embedded package identities, references and assembly test candidates connect to Assets", async () => {
	const root = await project();
	const directory = "Packages/Local";
	const script = directory + "/Actor.cs";
	const definition = directory + "/Actors.asmdef";
	const manifest = path.join(root, directory, "package.json");
	const identity = { name: "com.example.actors", version: "1.0.0" };
	await fs.mkdir(path.join(root, directory), { recursive: true });
	await fs.writeFile(manifest, JSON.stringify({ ...identity, description: "Private details" }));
	await asset(root, script, "class Actor {}", scriptGuid);
	await asset(root, definition, '{"name":"Actor.Core"}', assemblyGuid);
	await asset(root, "Tests.asmdef", '{"name":"Tests","references":["Actor.Core"]}', otherAssemblyGuid);
	await asset(root, "Actor.prefab", yaml(`  m_Script: ${guidRef(scriptGuid)}`), prefabGuid);
	assert.equal((await scanProjectAssets(root)).assets.length, 2, "Assets-only audit remains scoped");
	const search = await runProjectMemory({ action: "search", query: "com.example.actors 1.0.0 Actor.cs" }, root);
	assert.deepEqual((search.assets as { items: unknown[] }).items, [
		{ path: script, kind: "script", guid: scriptGuid, embeddedPackage: { ...identity, root: directory } },
	]);
	const index = search.index as { complete: boolean; embeddedPackageCount: number; fingerprint: string };
	assert.equal(index.complete, true);
	assert.equal(index.embeddedPackageCount, 1);
	assert.doesNotMatch(JSON.stringify(search), /Private details/);
	const context = await runProjectMemory({ action: "context", target: "Assets/Actor.prefab" }, root);
	assert.deepEqual((context.dependencies as { items: { paths: string[] }[] }).items[0].paths, [script]);
	const impact = await runProjectMemory({ action: "impacted_by", target: script }, root);
	assert.equal((impact.impacted as { items: { path: string }[] }).items[0].path, "Assets/Actor.prefab");
	const plan = await runProjectMemory({ action: "plan_checks", sources: [script], testList: {
		mode: "edit", count: 1, tests: [{ fullName: "Tests.Move", assembly: "Tests", isExplicit: false }],
	} }, root);
	assert.deepEqual(plan.gaps, ["codeOrConfiguration"]);
	assert.deepEqual(plan.affectedAssemblies, [
		{ name: "Actor.Core", path: definition, distance: 1 },
		{ name: "Tests", path: "Assets/Tests.asmdef", distance: 2 },
	]);
	assert.deepEqual(plan.calls, [{ tool: "unity_run_tests", params: { action: "run", mode: "edit", exactNames: ["Tests.Move"] } }]);
	await fs.writeFile(manifest, JSON.stringify({ ...identity, version: "1.1.0" }));
	const refresh = await runProjectMemory({ action: "refresh" }, root);
	assert.notEqual((refresh.index as typeof index).fingerprint, index.fingerprint);
	const saved = await runProjectMemory({ action: "record", kind: "note", title: "Test", text: "Actor", sources: [script] }, root);
	await fs.appendFile(path.join(root, script + ".meta"), "userData: changed\n");
	const record = await runProjectMemory({ action: "context", target: (saved.record as MemoryRecord).id }, root);
	assert.equal((record.freshness as { status: string }).status, "stale");
	await fs.unlink(manifest);
	const removed = await runProjectMemory({ action: "context", target: scriptGuid }, root);
	assert.equal((removed.target as { matchCount: number }).matchCount, 0);
});

test("package discovery ignores caches, loose files and links and reports malformed or oversized manifests", async () => {
	const root = await project();
	const external = await project();
	const manifest = '{"name":"com.example.local","version":"1.0.0"}';
	for (const dir of ["Local", "Local/Samples~", "Local/.git", "Local/node_modules", "PackageCache", "Loose", "Bad", "Large", "Hard"]) {
		const folder = path.join(root, "Packages", dir);
		await fs.mkdir(folder, { recursive: true });
		await fs.writeFile(path.join(folder, "Private.cs"), "private");
		if (!["Loose", "Hard"].includes(dir))
			await fs.writeFile(path.join(folder, "package.json"), dir === "Bad" ? "{}" : dir === "Large" ? " ".repeat(1048577) : manifest);
	}
	await fs.rename(path.join(root, "Packages/Local/Private.cs"), path.join(root, "Packages/Local/private.key"));
	await fs.writeFile(path.join(external, "package.json"), manifest);
	await fs.writeFile(path.join(external, "Private.cs"), "external");
	await fs.link(path.join(external, "package.json"), path.join(root, "Packages/Hard/package.json"));
	await fs.link(path.join(external, "Private.cs"), path.join(root, "Packages/Local/Private.cs"));
	const junction = process.platform === "win32" ? "junction" : "dir";
	await fs.symlink(external, path.join(root, "Packages/Linked"), junction);
	await fs.symlink(external, path.join(root, "Packages/Local/Linked"), junction);
	const result = await runProjectMemory({ action: "search", query: "private" }, root);
	assert.deepEqual(result.assets, { total: 0, items: [] });
	const index = result.index as { complete: boolean; embeddedPackageCount: number; issues: unknown[] };
	assert.equal(index.complete, false);
	assert.equal(index.embeddedPackageCount, 1);
	assert.deepEqual(index.issues, [
		{ path: "Packages/Bad/package.json", code: "INVALID_PACKAGE_MANIFEST" },
		{ path: "Packages/Hard/package.json", code: "UNSAFE_PATH" },
		{ path: "Packages/Large/package.json", code: "FILE_LIMIT" },
		{ path: "Packages/Linked", code: "UNSAFE_PATH" },
		{ path: "Packages/Local/Linked", code: "UNSAFE_PATH" },
		{ path: "Packages/Local/Private.cs", code: "UNSAFE_PATH" },
	]);
});

test("re-recording a legacy package source tracks metadata that was absent at capture", async () => {
	const root = await project();
	const file = "Packages/Local/package.json";
	const manifest = '{"name":"com.example.local","version":"1.0.0"}';
	await fs.mkdir(path.join(root, "Packages/Local"), { recursive: true });
	await fs.writeFile(path.join(root, file), manifest);
	const data = { kind: "note", title: "Manifest", text: "Version" };
	const hash = sha256(manifest);
	const id = sha256(JSON.stringify([1, data.kind, data.title, data.text, null, [[file, hash, null]]]));
	await fs.mkdir(path.join(root, ".unity-mcp-memory"));
	await fs.writeFile(path.join(root, ".unity-mcp-memory", id + ".json"), JSON.stringify({
		format: 1, id, recordedAt: new Date().toISOString(), ...data, sources: [{ path: file, hash }],
	}));
	const status = async (target: string) =>
		((await runProjectMemory({ action: "context", target }, root)).freshness as { status: string }).status;
	assert.equal(await status(id), "current");
	const save = async () => (await runProjectMemory({ action: "record", ...data, sources: [file] }, root)).record as MemoryRecord;
	const updated = await save();
	assert.notEqual(updated.id, id);
	assert.equal(updated.sources[0].metaHash, null);
	assert.equal((await save()).id, updated.id);
	await fs.writeFile(path.join(root, file + ".meta"), "guid: " + dataGuid);
	assert.equal(await status(id), "current");
	assert.equal(await status(updated.id), "stale");
});

test("removing a known-missing metadata field invalidates an Assets record", async () => {
	const root = await project();
	await fs.writeFile(path.join(root, "Assets/Actor.cs"), "class Actor {}");
	const result = await runProjectMemory({ action: "record", kind: "note", title: "Actor", text: "Test", sources: ["Assets/Actor.cs"] }, root);
	const record = result.record as MemoryRecord;
	assert.equal(record.sources[0].metaHash, null);
	const context = () => runProjectMemory({ action: "context", target: record.id }, root);
	assert.equal((await context()).success, true);
	delete record.sources[0].metaHash;
	await fs.writeFile(path.join(root, ".unity-mcp-memory", record.id + ".json"), JSON.stringify(record));
	assert.equal((await context()).code, "INVALID_MEMORY_RECORD");
});

test("unreadable embedded assembly boundaries prevent fallback to parent tests", async () => {
	const root = await project();
	const directory = "Packages/Local";
	const script = directory + "/Nested/Actor.cs";
	await fs.mkdir(path.join(root, directory, "Nested"), { recursive: true });
	await fs.writeFile(path.join(root, directory, "package.json"), '{"name":"com.example.local","version":"1.0.0"}');
	await asset(root, directory + "/Parent.asmdef", '{"name":"Parent"}', assemblyGuid);
	await asset(root, script, "class Actor {}", scriptGuid);
	for (const extension of ["asmdef", "asmref"]) {
		const boundary = directory + "/Nested/Block." + extension;
		await asset(root, boundary, "", otherAssemblyGuid);
		await fs.truncate(path.join(root, boundary), 16 * 1024 * 1024 + 1);
		const plan = await runProjectMemory({ action: "plan_checks", sources: [script], testList: {
			mode: "edit", count: 1, tests: [{ fullName: "Parent.Move", assembly: "Parent", isExplicit: false }],
		} }, root);
		assert.deepEqual(plan.calls, []);
		assert.ok((plan.gaps as string[]).includes("unknownScriptAssembly"));
		assert.deepEqual((plan.index as { issues: unknown[] }).issues, [{ path: boundary, code: "FILE_LIMIT" }]);
		await fs.unlink(path.join(root, boundary));
	}
});

test("project index recognizes Unity links and refreshes changed, moved and deleted files", async () => {
	const root = await project();
	await Promise.all([
		asset(root, "Actor.cs", "class Actor {}", scriptGuid),
		asset(root, "Actor.prefab", yaml(`  m_Script: ${guidRef(scriptGuid.toUpperCase())}`, `  config: ${guidRef(deletedGuid)}`), prefabGuid),
		asset(root, "World.unity", yaml(`  actor: ${guidRef(prefabGuid)}`), sceneGuid),
		asset(root, "Base.asmdef", '{"name":"Base"}', assemblyGuid),
		asset(root, "Main.asmdef", `{"name":"Main","references":["Base","GUID:${assemblyGuid}"]}`, otherAssemblyGuid),
		asset(root, "Layout.uxml", `<Style src="project://database/Assets/Palette.uss?fileID=5&amp;guid=${dataGuid}"/>`, dataGuid),
	]);
	const first = await scanProjectAssets(root);
	assert.equal(first.complete, true);
	assert.deepEqual(first.assets.map(entry => entry.kind), ["script", "prefab", "asmdef", "asset", "asmdef", "scene"]);
	assert.deepEqual(first.assets.find(entry => entry.kind === "prefab")?.scriptGuids, [scriptGuid]);
	assert.deepEqual(first.assets.find(entry => entry.kind === "prefab")?.dependencies, [deletedGuid, scriptGuid]);
	assert.deepEqual(first.assets.find(entry => entry.path === "Assets/Layout.uxml")?.dependencies, [dataGuid]);
	assert.deepEqual(first.assets.find(entry => entry.path === "Assets/Main.asmdef")?.assembly?.references, ["Base", `GUID:${assemblyGuid}`]);
	assert.equal((await scanProjectAssets(root)).fingerprint, first.fingerprint);
	await fs.writeFile(path.join(root, "Assets", "Actor.cs"), "class Other {}");
	await fs.rename(path.join(root, "Assets", "Actor.prefab"), path.join(root, "Assets", "Moved.prefab"));
	await fs.rename(path.join(root, "Assets", "Actor.prefab.meta"), path.join(root, "Assets", "Moved.prefab.meta"));
	await fs.unlink(path.join(root, "Assets", "Layout.uxml"));
	const second = await scanProjectAssets(root);
	assert.notEqual(second.fingerprint, first.fingerprint);
	assert.equal(second.assets.find(entry => entry.path === "Assets/Actor.cs")?.hash, sha256("class Other {}"));
	assert.equal(second.assets.find(entry => entry.guid === prefabGuid)?.path, "Assets/Moved.prefab");
	assert.equal(second.assets.some(entry => entry.guid === dataGuid), false);
	assert.equal((await scanProjectAssets(root, undefined, true)).fingerprint, second.fingerprint);
});

test("context and impacted_by follow exact GUID and assembly edges with bounded output", async () => {
	const root = await project();
	await Promise.all([
		asset(root, "Actor.cs", "class Actor {}", scriptGuid),
		asset(root, "Actor.prefab", yaml(`  script: ${guidRef(scriptGuid)}`, `  config: ${guidRef(deletedGuid)}`), prefabGuid),
		asset(root, "World.unity", yaml(`  actor: ${guidRef(prefabGuid)}`), sceneGuid),
		asset(root, "Working.asmdef", '{"name":"Working"}', assemblyGuid),
		asset(root, "Dependent.asmdef", '{"name":"Dependent","references":["Working"]}', otherAssemblyGuid),
	]);
	const impacted = async (target: string, depth?: number) => {
		const response = await runProjectMemory({ action: "impacted_by", target, depth }, root);
		assert.equal(response.success, true);
		return response.impacted as { total: number; depthLimitReached: boolean; items: { path: string; distance: number }[] };
	};
	assert.deepEqual((await impacted(scriptGuid)).items.map(item => [item.path, item.distance]), [["Assets/Actor.prefab", 1], ["Assets/World.unity", 2]]);
	assert.equal((await impacted("Assets/Actor.cs", 1)).depthLimitReached, true);
	assert.equal((await impacted("Assets/Working.asmdef")).items[0].path, "Assets/Dependent.asmdef");
	assert.equal((await impacted(deletedGuid)).total, 2);
	const context = await runProjectMemory({ action: "context", target: "Assets/Actor.prefab" }, root);
	const dependencies = context.dependencies as { items: { reference: string; paths: string[] }[] };
	assert.deepEqual(dependencies.items.map(entry => [entry.reference, entry.paths]), [[deletedGuid, []], [scriptGuid, ["Assets/Actor.cs"]]]);
});

test("saved decisions and verified scenarios are content-bound and scoped to one project", async () => {
	const root = await project();
	const other = await project();
	await asset(root, "Actor.cs", "class Actor {}", scriptGuid);
	await asset(other, "Actor.cs", "class Actor {}", scriptGuid);
	const args = { action: "record", kind: "verified_scenario", title: "Actor spawned", text: "Spawn the actor before pressing play.",
		sources: ["Assets\\Actor.cs"], evidence: "Spawn assertion passed on Unity 6000.6.4f1." };
	const unsupported = await runProjectMemory({ ...args, evidence: undefined }, root);
	assert.equal(unsupported.code, "INVALID_ARGS");
	const records = await Promise.all(Array.from({ length: 8 }, () => runProjectMemory(args, root)));
	for (const result of records) assert.equal(result.success, true, JSON.stringify(result));
	const record = records[0].record as MemoryRecord;
	for (const result of records) assert.deepEqual(result.record, record);
	assert.deepEqual((await runProjectMemory(args, root)).record, record);
	assert.equal(record.sources[0].path, "Assets/Actor.cs");
	assert.equal(record.sources[0].hash, sha256("class Actor {}"));
	assert.equal((await fs.readdir(path.join(root, ".unity-mcp-memory"))).length, 1);
	const search = (activeRoot: string) => runProjectMemory({ action: "search", query: "actor spawned" }, activeRoot);
	const elsewhere = await search(other);
	assert.equal((elsewhere.records as { total: number }).total, 0);
	const context = (target: string) => runProjectMemory({ action: "context", target }, root);
	assert.equal(((await context(record.id)).freshness as { status: string }).status, "current");
	assert.equal(((await context("Assets/Actor.cs")).records as { total: number }).total, 1);
	await fs.appendFile(path.join(root, "Assets", "Actor.cs.meta"), "userData: changed\n");
	const changed = await search(root);
	assert.equal((changed.records as { items: { status: string }[] }).items[0].status, "stale");
	const updated = await runProjectMemory(args, root);
	assert.notEqual((updated.record as MemoryRecord).id, record.id);
	await fs.unlink(path.join(root, "Assets", "Actor.cs"));
	const afterDelete = (await context(record.id)).freshness as { status: string; sources: { status: string }[] };
	assert.equal(afterDelete.status, "stale");
	assert.equal(afterDelete.sources[0].status, "missing");
});

test("partial coverage and unsafe project paths are visible without traversing links", async () => {
	const root = await project();
	const external = await project();
	await fs.mkdir(path.join(external, "Nested"));
	await fs.writeFile(path.join(external, "Nested", "Private.cs"), "external");
	const junction = process.platform === "win32" ? "junction" : "dir";
	await fs.symlink(external, path.join(root, "Assets", "External"), junction);
	await fs.symlink(external, path.join(root, ".unity-mcp-memory"), junction);
	await asset(root, "Actor.cs", "class Actor {}", scriptGuid);
	await asset(root, "Binary.prefab", "binary-asset", prefabGuid);
	const index = await scanProjectAssets(root);
	assert.equal(index.complete, false);
	assert.deepEqual(index.issues, [
		{ path: "Assets/Binary.prefab", code: "UNSUPPORTED_SERIALIZATION" },
		{ path: "Assets/External", code: "UNSAFE_PATH" },
	]);
	assert.equal(index.assets.some(entry => entry.path.includes("Private.cs")), false);
	const record = (source: string) => runProjectMemory({ action: "record", kind: "note", title: "Note", text: "Test", sources: [source] }, root);
	assert.equal((await record("Assets/External/Nested/Private.cs")).code, "SOURCE_UNAVAILABLE");
	assert.equal((await record("Assets/../ProjectSettings/ProjectVersion.txt")).code, "INVALID_PATH");
	assert.equal((await record("Assets/Actor.cs")).code, "UNSAFE_PATH");
	assert.deepEqual((await fs.readdir(external)).sort(), ["Assets", "Nested"]);
	assert.equal((await runProjectMemory({ action: "refresh" }, root, AbortSignal.abort())).code, "CANCELED");
});
