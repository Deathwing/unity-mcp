import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { applySourceFreshness, readyStatusLine, READY_STATUS, scanSourceFreshnessHeuristic, sourceRoots } from "./source-freshness.js";

function fixture(): { root: string; write: (rel: string, ageSeconds: number) => void; cleanup: () => void } {
	const root = fs.mkdtempSync(path.join(os.tmpdir(), "source-freshness-"));
	const write = (rel: string, ageSeconds: number) => {
		const full = path.join(root, rel);
		fs.mkdirSync(path.dirname(full), { recursive: true });
		fs.writeFileSync(full, "// x");
		const t = new Date(Date.now() - ageSeconds * 1000);
		fs.utimesSync(full, t, t);
	};
	return { root, write, cleanup: () => fs.rmSync(root, { recursive: true, force: true }) };
}

test("heuristic flags a script newer than the newest compiled assembly, ignoring '~' folders and the package cache", async () => {
	const f = fixture();
	try {
		f.write("Library/ScriptAssemblies/Assembly-CSharp-Editor.dll", 600);
		f.write("Assets/Old.cs", 3600);
		f.write("Assets/Editor/Validator.cs", 60);
		f.write("Assets/Samples~/Ignored.cs", 1);
		f.write("Assets/.hidden/Ignored.cs", 1);
		f.write("Library/PackageCache/com.x/Cached.cs", 1);
		const r = await scanSourceFreshnessHeuristic(f.root);
		assert.ok(r);
		assert.equal(r.heuristic, true);
		assert.equal(r.possiblyStale, true);
		assert.deepEqual(r.sample, ["Assets/Editor/Validator.cs"]);
		assert.equal(r.scanned, 2);
		assert.match(r.note, /MAY still run the previous code/);
		assert.match(r.note, /Not proof/);
	} finally {
		f.cleanup();
	}
});

test("heuristic reads embedded and local file: packages, and is quiet when everything is older than the dll", async () => {
	const f = fixture();
	const local = fs.mkdtempSync(path.join(os.tmpdir(), "source-freshness-localpkg-"));
	try {
		f.write("Library/ScriptAssemblies/Game.dll", 10);
		f.write("Assets/Game.cs", 600);
		f.write("Packages/com.embedded/Runtime/E.cs", 600);
		fs.writeFileSync(path.join(f.root, "Packages", "manifest.json"), JSON.stringify({ dependencies: { "com.local": `file:${local.replace(/\\/g, "/")}`, "com.unity.ugui": "2.0.0" } }));
		const roots = (await sourceRoots(f.root)).map((r) => path.resolve(r).toLowerCase());
		assert.ok(roots.includes(path.resolve(local).toLowerCase()), "local file: package is scanned");
		assert.ok(roots.includes(path.resolve(f.root, "Packages", "com.embedded").toLowerCase()), "embedded package is scanned");
		assert.equal((await scanSourceFreshnessHeuristic(f.root))?.possiblyStale, false);

		fs.writeFileSync(path.join(local, "Local.asmdef"), "{}");
		const r = await scanSourceFreshnessHeuristic(f.root);
		assert.equal(r?.possiblyStale, true);
		assert.ok(r?.sample?.[0]?.endsWith("Local.asmdef"));
	} finally {
		f.cleanup();
		fs.rmSync(local, { recursive: true, force: true });
	}
});

test("heuristic honours its file cap and reports a never-compiled project", async () => {
	const f = fixture();
	try {
		for (let i = 0; i < 5; i++) f.write(`Assets/S${i}.cs`, 10);
		const r = await scanSourceFreshnessHeuristic(f.root, { maxFiles: 2 });
		assert.equal(r?.truncated, true);
		assert.equal(r?.scanned, 2);
		assert.equal(r?.possiblyStale, undefined, "no Library/ScriptAssemblies: nothing to compare with");
		assert.match(r?.note ?? "", /not been compiled/);
		assert.equal(await scanSourceFreshnessHeuristic(path.join(f.root, "missing")), undefined);
	} finally {
		f.cleanup();
	}
});

test("the plugin's own sources field wins and turns 'ready' into a run-the-old-code warning", async () => {
	const stale = { fresh: false, pending: 2, sample: ["Assets/Editor/Validator.cs"], reloadPending: false };
	assert.match(readyStatusLine(stale), /2 script file\(s\) changed .*Assets\/Editor\/Validator\.cs.*PREVIOUS code.*refresh_assets/);
	assert.equal(readyStatusLine({ fresh: true, pending: 0 }), READY_STATUS);
	assert.equal(readyStatusLine(undefined), READY_STATUS);
	assert.match(readyStatusLine({ fresh: false, pending: 0, reloadPending: true }), /domain reload pending/);
	// An omission is no stale code (a compile does not fix it): still fresh, but said.
	assert.match(readyStatusLine({ fresh: true, pending: 0, omittedFromCompilation: 1 }), /omittedFromCompilation/);

	const result: Record<string, unknown> = { status: READY_STATUS };
	await applySourceFreshness(result, stale, { ready: true, heuristicProject: "C:/never/scanned" });
	assert.deepEqual(result.sourceFreshness, stale);
	assert.match(String(result.status), /PREVIOUS code/);

	// Not ready (e.g. compiling): the field is reported, the status line is left alone.
	const busy: Record<string, unknown> = { status: "Unity is compiling scripts." };
	await applySourceFreshness(busy, stale, { ready: false });
	assert.equal(busy.status, "Unity is compiling scripts.");
	assert.ok(busy.sourceFreshness);
});

test("a plugin that publishes its own check but has not yet gets no heuristic guess", async () => {
	const f = fixture();
	try {
		f.write("Library/ScriptAssemblies/Game.dll", 600);
		f.write("Assets/Game.cs", 5);
		const result: Record<string, unknown> = { status: READY_STATUS };
		await applySourceFreshness(result, undefined, { ready: true, heuristicProject: f.root, pluginPublishes: true });
		const freshness = result.sourceFreshness as Record<string, unknown>;
		assert.equal(freshness.published, false);
		assert.equal(freshness.heuristic, undefined);
		assert.match(String(freshness.note), /get_state/);
		assert.equal(result.status, READY_STATUS);
	} finally {
		f.cleanup();
	}
});

test("without the plugin's field the heuristic is attached, labelled, and only hedges the status", async () => {
	const f = fixture();
	try {
		f.write("Library/ScriptAssemblies/Game.dll", 600);
		f.write("Assets/Game.cs", 5);
		const result: Record<string, unknown> = { status: READY_STATUS };
		await applySourceFreshness(result, undefined, { ready: true, heuristicProject: f.root });
		const freshness = result.sourceFreshness as Record<string, unknown>;
		assert.equal(freshness.heuristic, true);
		assert.equal(freshness.possiblyStale, true);
		assert.match(String(result.status), /may have changed .*heuristic/);

		const none: Record<string, unknown> = { status: READY_STATUS };
		await applySourceFreshness(none, undefined, { ready: true });
		assert.equal(none.sourceFreshness, undefined);
		assert.equal(none.status, READY_STATUS);
	} finally {
		f.cleanup();
	}
});
