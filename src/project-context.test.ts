import "./test-temp.js";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import { setTimeout as pause } from "node:timers/promises";
import test from "node:test";
import { disposeProjectContexts, runProjectContext } from "./project-context.js";
import { sha256 } from "./project-memory-index.js";
import { runInSessionScope } from "./session-scope.js";

test.afterEach(() => disposeProjectContexts());

async function fixture() {
	const root = await fs.mkdtemp(path.join(os.tmpdir(), "context-"));
	await fs.mkdir(path.join(root, "Assets"));
	const write = (name: string, value: string | Buffer) => fs.writeFile(path.join(root, name), value);
	const run = (action: string, args: Record<string, unknown> = {}): Promise<any> => runProjectContext({ action, ...args }, root);
	const search = (query: string, args: Record<string, unknown> = {}) => run("search", { query, ...args });
	return { root, write, run, search };
}

test("source and GUID evidence updates incrementally with stable hashes, paging and deletions", async () => {
	const { root, write, run, search } = await fixture();
	const script = "Assets/Actor.cs";
	const guid = "b".repeat(32);
	const body = '// class Actor\npublic class Actor {\n  public void Jump() {}\n  string label = "class Ghost";\n}';
	await write(script, body);
	await write(script + ".meta", "guid: " + guid);
	await write("Assets/Player.prefab", "%YAML 1.1\nm_Script: {guid: " + guid + ", type: 3}");
	const initial = await search("actor");
	assert.equal(initial.index.complete, true);
	assert.equal(initial.items[0].line, 2);
	assert.equal(initial.items[0].symbolKind, "class");
	assert.equal(initial.items[0].hash, sha256(body));
	assert.equal(initial.items[1].reference.guid, guid);
	assert.deepEqual(initial.items[1].reference.targets, [script]);
	assert.equal((await search("Ghost")).items[0].symbolKind, undefined);
	const method = await search("Jump");
	assert.equal(method.items[0].symbolKind, "method");
	assert.equal(method.items[0].line, 3);
	assert.equal(method.index.bytesRead, 0);
	assert.equal(method.index.reused, 3);
	const first = await search(guid, { limit: 1 });
	assert.equal(first.items[0].path, script + ".meta");
	const second = await search(guid, { offset: first.nextOffset, expectedFingerprint: first.index.fingerprint });
	assert.equal(second.items[0].path, "Assets/Player.prefab");
	assert.equal(second.nextOffset, null);
	assert.equal((await run("refresh", { force: true })).index.reused, 0);
	await write(script, body.replace("Jump", "Walk"));
	const changed = await search("Jump", { expectedFingerprint: first.index.fingerprint });
	assert.equal(changed.code, "STALE_INDEX");
	assert.equal(changed.index.changes.modified, 1);
	assert.equal(changed.index.reused, 2);
	assert.equal((await search("Jump")).total, 0);
	await fs.unlink(path.join(root, script));
	assert.equal((await run("refresh")).index.changes.removed, 1);
	assert.equal((await run("status")).index.freshness, "unverified");
});

test("documents are opt-in per project and scope, and unsafe or incomplete evidence fails closed", async () => {
	const { root, run, search, write } = await fixture();
	const documents = ["Guide.md"];
	await write("Guide.md", "# Manual\nBegin with Respawn.");
	assert.equal((await search("Respawn")).total, 0);
	const result = await search("Respawn", { documents });
	assert.equal(result.items[0].line, 2);
	assert.equal(result.items[0].kind, "document");
	assert.equal((await search("Respawn")).total, 0);
	assert.equal((await (await fixture()).search("Respawn", { documents })).total, 0);
	for (const name of ["../Guide.md", ".git/config.md", "Library/file.md", "https://example.org/doc.txt", "secret.txt", "Guide.exe"])
		assert.equal((await search("Respawn", { documents: [name] })).success, false);
	await fs.link(path.join(root, "Guide.md"), path.join(root, "Copy.txt"));
	await write("Assets/Corrupt.cs", Buffer.from([0, 60]));
	await write("Assets/Login.cs", 'var password = "Respawn";');
	await write("Assets/Secret.cs", "Respawn");
	await write("Assets/Huge.cs", Buffer.alloc(2 * 1024 * 1024 + 1));
	const partial = await search("Respawn", { documents });
	assert.equal(partial.index.freshness, "partial");
	assert.equal(partial.total, 0);
	assert.equal(partial.index.changes.unverified, 1);
	assert.equal(partial.index.issueCount, 5);
	assert.equal((await search("Respawn", { expectedFingerprint: partial.index.fingerprint, documents })).code, "STALE_INDEX");
	assert.equal((await run("history", { path: "Guide.md", documents })).code, "NOT_INDEXED");
	assert.equal((await runProjectContext({ action: "search", query: "test" }, root, AbortSignal.abort())).code, "CANCELED");
});

test("directory links cannot add documents or source files", async () => {
	const { root, search } = await fixture();
	const outside = await fixture();
	await outside.write("file.cs", "Outside");
	await outside.write("doc.md", "Outside");
	await fs.symlink(outside.root, path.join(root, "Assets", "Linked"), "junction");
	const result = await search("Outside", { documents: ["Assets/Linked/doc.md"] });
	assert.equal(result.total, 0);
	assert.equal(result.index.complete, false);
});

test("reference evidence distinguishes package targets, external candidates, partial scans and literal hints", async () => {
	const { root, run, search, write } = await fixture();
	const guid = "b".repeat(32), external = "a".repeat(32), builtIn = "0000000000000000f000000000000000";
	const source = "Packages/com.example/Runtime/Actor.cs";
	await fs.mkdir(path.dirname(path.join(root, source)), { recursive: true });
	await write(source, "public class Actor {}");
	await write(source + ".meta", "guid: " + guid);
	await write("Assets/Spawn.cs", '// "' + external + '"\nconst string actor = "' + guid + '";');
	await write("Assets/Player.prefab", "%YAML 1.1\nm_Script: {guid: " + guid + "}\nm_AssetGUID: " + external +
		"\nm_Material: {guid: " + builtIn + "}");
	const refs = await run("references", { limit: 1 });
	assert.equal(refs.index.complete, true);
	assert.deepEqual(refs.counts, { local: 2, builtInPattern: 1, ambiguous: 0, notIndexed: 1, indexIncomplete: 0, metadataOnly: 0 });
	assert.deepEqual(refs.items[0].targets, [source]);
	assert.equal(refs.nextOffset, 1);
	const filtered = await run("references", { unresolvedOnly: true, expectedFingerprint: refs.index.fingerprint });
	assert.equal(filtered.total, 1);
	assert.equal(filtered.items[0].guid, external);
	assert.equal(filtered.items[0].status, "notIndexed");
	const script = await run("references", { path: "Assets/Spawn.cs" });
	assert.equal(script.total, 1);
	assert.equal(script.items[0].evidence, "stringLiteral");
	assert.equal(script.items[0].line, 2);
	await write("Assets/Other.cs", "class Other {}");
	await write("Assets/Other.cs.meta", "guid: " + guid);
	assert.equal((await search(guid)).items.find((item: any) => item.reference).reference.status, "ambiguous");
	await fs.unlink(path.join(root, source + ".meta"));
	await fs.unlink(path.join(root, "Assets/Other.cs"));
	assert.equal((await run("references")).counts.metadataOnly, 2);
	await write("Assets/Invalid.asset", Buffer.from([255, 0]));
	const partial = await run("references", { unresolvedOnly: true });
	assert.equal(partial.index.complete, false);
	assert.equal(partial.counts.indexIncomplete, 3);
	assert.equal(partial.counts.builtInPattern, 1);
	assert.equal(partial.counts.notIndexed, 0);
});

test("same transport IDs in distinct sessions never share or stop each other's watches", async () => {
	const { run } = await fixture();
	const one = { sessionId: "stdio", clientName: "test" };
	const two = { ...one };
	try {
		await runInSessionScope(one, () => run("watch"));
		assert.equal((await runInSessionScope(two, () => run("status"))).index, null);
		assert.equal((await runInSessionScope(two, () => run("stop"))).stopped, false);
		await runInSessionScope(two, () => run("watch"));
		disposeProjectContexts(one);
		assert.equal((await runInSessionScope(one, () => run("watch"))).code, "SESSION_CLOSED");
		assert.equal((await runInSessionScope(two, () => run("status"))).index.watching, true);
	} finally {
		disposeProjectContexts(one);
		disposeProjectContexts(two);
	}
});

test("history pins local HEAD and restricts Git to the indexed literal path", async () => {
	const { root, run, write } = await fixture();
	const file = "Assets/[x].cs";
	const git = (...args: string[]) => execFileSync("git", ["-c", "user.name=Tests", "-c", "user.email=test@example.com",
		"-c", "commit.gpgSign=false", "-c", "core.hooksPath=disabled", ...args], { cwd: root, encoding: "utf8", windowsHide: true,
		env: Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^GIT_/i.test(key))) }).trim();
	await write(file, "class A {}");
	assert.equal((await run("history", { path: file })).code, "HISTORY_UNAVAILABLE");
	git("init", "--quiet");
	git("add", "Assets");
	git("commit", "-qm", "Initial");
	await write(file, "class B {}");
	git("commit", "-qam", "Rename actor");
	await write("Assets/x.cs", "class C {}");
	git("add", "Assets");
	git("commit", "-qm", "Unrelated");
	const result = await run("history", { path: file, limit: 1 });
	assert.equal(result.history.head, git("rev-parse", "HEAD"));
	assert.equal(result.history.commits[0].subject, "Rename actor");
	assert.equal(result.history.truncated, true);
	assert.equal(git("status", "--porcelain"), "");
	// A second project must not be able to redirect a history lookup to this one.
	const other = await fixture();
	await other.write(file, "class Fake {}");
	await other.write(".git", "gitdir: " + path.join(root, ".git") + "\n");
	assert.equal((await other.run("history", { path: file })).code, "HISTORY_UNAVAILABLE");
	await fs.unlink(path.join(other.root, ".git"));
	await fs.symlink(path.join(root, ".git"), path.join(other.root, ".git"), "junction");
	assert.equal((await other.run("history", { path: file })).code, "HISTORY_UNAVAILABLE");
});

test("watch observes changes without calling search and stop clears the scope", async () => {
	const { run, write } = await fixture();
	await write("Assets/Actor.cs", "class Actor {}");
	const started = await run("watch");
	assert.equal(started.index.watching, true);
	await write("Assets/Actor.cs", "class RenamedActor {}");
	await pause(started.index.intervalMs);
	const deadline = Date.now() + 10_000;
	let current;
	do {
		await pause(50);
		current = (await run("status")).index;
	} while (current.generation < 2 && Date.now() < deadline);
	assert.equal(current.changes.modified, 1);
	assert.notEqual(current.fingerprint, started.index.fingerprint);
	await run("refresh");
	assert.equal((await run("status")).index.lastUpdate.examples[0].after, sha256("class RenamedActor {}"));
	assert.equal((await run("stop")).stopped, true);
	assert.equal((await run("status")).index, null);
});
