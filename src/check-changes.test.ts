import "./test-temp.js";
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, renameSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

const coverage = "examples/check-changes/coverage.json";
const results = "examples/check-changes/run-results.json";

function setup() {
	const root = mkdtempSync(join(tmpdir(), "check changes "));
	const write = (name: string, value: string) => writeFileSync(join(root, name), value);
	const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !/^GIT_/i.test(name)));
	const git = (...args: string[]) => execFileSync("git", ["-c", "user.email=tests@example.invalid",
		"-c", "user.name=Tests", "-c", "commit.gpgSign=false", "-c", "core.hooksPath=disabled", ...args],
		{ cwd: root, env, stdio: "pipe" });
	function commit() {
		git("add", "Assets");
		git("commit", "-m", "fixture");
	}
	git("init");
	mkdirSync(join(root, "Assets"));
	write("Assets/Bridge.mat", "%YAML 1.1\n");
	write("Assets/Bridge.mat.meta", "guid: " + "a".repeat(32) + "\n");
	commit();
	write("Assets/Bridge.mat", "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: Changed\n");
	commit();
	function run(expected: number, base = "HEAD~1", map = coverage, report?: string) {
		const child = spawnSync(process.execPath, ["--import", "tsx", "scripts/check-changes.mts", root, base, map,
			...(report ? [report] : [])], { encoding: "utf8", timeout: 30_000, env: { ...env, GIT_DIR: "wrong-repository" } });
		assert.equal(child.status, expected, child.error?.message ?? (child.stderr + child.stdout));
		if (expected === 2) {
			assert.match(child.stderr, /Run the full suite/);
			assert.equal(child.stdout, "");
			return;
		}
		return JSON.parse(child.stdout);
	}
	return { root, write, git, commit, run };
}

test("check-changes compares Unity leaf results with a local commit range", () => {
	const { run, root, write } = setup();
	const plan = run(0);
	assert.deepEqual(plan.changes, ["Assets/Bridge.mat"]);
	assert.deepEqual(plan.ranked.map((row: { id: string }) => row.id), ["Art.MaterialTests.Surface"]);
	const missed = run(1, "HEAD^", coverage, results);
	assert.deepEqual(missed.comparison.missedFailures, ["Art.TitleTests.Background"]);
	assert.equal(missed.recommendedRun, "full");
	write("run.json", JSON.stringify({ results: [
		{ fullName: "Art.MaterialTests.Surface", status: "Failed" },
		{ fullName: "Art.TitleTests.Background", status: "Passed" },
	] }));
	assert.deepEqual(run(1, "HEAD^", coverage, join(root, "run.json")).comparison.missedFailures, []);
});

test("check-changes reads native lists and includes staged, unstaged and untracked changes on request", () => {
	const { run, root, write, git } = setup();
	write("Assets/Bridge.mat", "%YAML 1.1\n");
	write("Assets/Example.cs", "class Example {}");
	git("add", "Assets/Example.cs");
	write("Assets/Tests.asmdef", JSON.stringify({ name: "Tests" }));
	write("Assets/Tests.asmdef.meta", "guid: " + "b".repeat(32));
	write("Assets/Example.cs.meta", "guid: " + "c".repeat(32));
	write(".git/list.json", JSON.stringify({ mode: "play", count: 1,
		tests: [{ fullName: "Check", assembly: "Tests", isExplicit: false }] }));
	const plan = run(1, "HEAD", join(root, ".git", "list.json"), "--worktree");
	assert.equal(plan.range.to, "WORKTREE");
	assert.deepEqual(plan.changes.sort(), ["Assets/Bridge.mat", "Assets/Example.cs", "Assets/Tests.asmdef"]);
	assert.equal(plan.calls[0].params.mode, "play");
	assert.deepEqual(plan.calls[0].params.exactNames, ["Check"]);
});

test("check-changes keeps both sides of renames and never plans a subset of a diff", () => {
	const { run, root, write, git, commit } = setup();
	assert.deepEqual(run(1, "HEAD").gaps, ["noChanges"]);
	renameSync(join(root, "Assets/Bridge.mat"), join(root, "Assets/New name.mat"));
	commit();
	assert.deepEqual(run(1).changes, ["Assets/Bridge.mat", "Assets/New name.mat"]);
	write("README.md", "notes");
	git("add", "README.md");
	for (let i = 0; i < 12; i++) write("Assets/" + i + ".txt", "data");
	commit();
	const fallback = run(1);
	assert.deepEqual(fallback.gaps, ["tooManyChanges", "unsupportedPaths"]);
	assert.deepEqual(fallback.unsupported, ["README.md"]);
	assert.equal(fallback.ranked, undefined);
});

test("check-changes refuses options as revisions, unsafe sources and incomplete run reports", () => {
	const { run, root, write } = setup();
	run(2, "--output=unsafe");
	write("map.json", JSON.stringify({ checks: [{ id: "x", kind: "edit", sources: ["Assets/../secret"] }] }));
	run(2, "HEAD^", join(root, "map.json"));
	for (const extra of [{ failuresOnly: true }, { summary: { total: 2 } }, { status: "canceled" }, { mode: "play" }]) {
		write("run.json", JSON.stringify({ results: [{ fullName: "Art.MaterialTests.Surface", status: "Passed" }], ...extra }));
		run(2, "HEAD^", coverage, join(root, "run.json"));
	}
});
