import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { sha256 } from "./project-memory-index.js";
import { runProjectMemory } from "./project-memory.js";
import { readCoverage } from "./opencover.js";

const source = "Assets/Route.cs";
const code = "// route\n".repeat(220);
const name = "System.Void Navigation.Tests::Cross()";
const inventory = { mode: "edit", count: 2, tests: [
	{ fullName: "Navigation.Tests.Cross", assembly: "MyTests", isExplicit: false },
	{ fullName: "Navigation.Tests.Private", assembly: "MyTests", isExplicit: true },
] };
const session = (modules: string) => '<?xml version="1.0" encoding="utf-8"?><CoverageSession><Modules>' + modules + '</Modules></CoverageSession>';
function moduleXml(file: string, points: string, tests = "") {
	return '<Module><Files><File fullPath="' + file + '" uid="1"/></Files><Classes><Class><Methods><Method>' +
		'<FileRef uid="1"/><SequencePoints>' + points + '</SequencePoints></Method></Methods></Class></Classes>' +
		'<TrackedMethods>' + tests + '</TrackedMethods></Module>';
}
const point = (start: number, end: number, visits: number, refs = "") =>
	'<SequencePoint fileid="1" sl="' + start + '" el="' + end + '" vc="' + visits + '">' +
	'<TrackedMethodRefs>' + refs + '</TrackedMethodRefs></SequencePoint>';
const ref = (id: number, visits = 1) => '<TrackedMethodRef uid="' + id + '" vc="' + visits + '"/>';
const tracked = (id: number, signature: string) => '<TrackedMethod uid="' + id + '" name="' + signature + '" strategy="Test"/>';

async function setup() {
	const root = await fs.mkdtemp(path.join(os.tmpdir(), "opencover-"));
	await fs.mkdir(path.join(root, "Assets"));
	await fs.writeFile(path.join(root, source), code);
	await fs.writeFile(path.join(root, source + ".meta"), "guid: " + "1".repeat(32));
	const write = (file: string, xml: string) => fs.writeFile(path.join(root, file), xml);
	const run = (coverage: Record<string, unknown>, extra = {}) => runProjectMemory({
		action: "plan_checks", sources: [source], testList: inventory, coverage, ...extra,
	}, root);
	return { root, run, write };
}
function summary(plan: Record<string, unknown>) {
	assert.equal(plan.success, true, JSON.stringify(plan));
	return plan.measuredCoverage as Awaited<ReturnType<typeof readCoverage>>["summary"];
}

test("merges Unity's zero-visit baseline and test files, clips changed lines, keeps other impacts", async () => {
	const { root, run, write } = await setup();
	await write("base.xml", session(moduleXml(source, point(2, 6, 0) + point(12, 12, 0))));
	const trackedMethod = tracked(0, name) + tracked(1, "System.Void Navigation.Tests::Private()");
	await write("run.xml", session(moduleXml(path.join(root, source), point(3, 5, 1, ref(0) + ref(1) + ref(17, 0))
		+ point(4, 4, 0, ref(2)) + point(7, 7, 1, ref(99)) + point(0xfeefee, 0xfeefee, 0), trackedMethod)
		+ moduleXml("Assets/Other.cs", point(6, 6, 1, ref(0)), tracked(0, "OtherTest"))));
	const coverage = { report: ["base.xml", "run.xml"], files: [{ path: source, lines: [[9, 12], [4, 6], [3, 4]], sha256: sha256(code) }], mode: "edit" };
	const plan = await run(coverage, { checks: [{ id: "Known", kind: "journey", sources: [source] }] });
	const file = summary(plan).files![0];
	assert.equal(file.status, "measured");
	assert.equal(file.freshness, "matchesCaptureHash");
	assert.deepEqual(file.lines, [[3, 6], [9, 12]]);
	assert.deepEqual(file.visitedRanges, [[3, 5]]);
	assert.deepEqual(file.uncoveredRanges, [[6, 6], [12, 12]]);
	assert.equal(file.visitedLines, 3);
	assert.equal(file.executableLines, 5);
	assert.equal(file.percent, 60);
	assert.deepEqual(file.trackedTests, [name, "System.Void Navigation.Tests::Private()"]);
	assert.equal(file.unresolvedReferences, 0);
	assert.equal(plan.recommendedRun, "full");
	assert.ok(Array.isArray(plan.ranked));
	assert.deepEqual(plan.ranked.map(r => r.id).sort(), ["Known", "Navigation.Tests.Cross"]);
	assert.equal(plan.ranked.find(r => r.id === "Navigation.Tests.Cross").reasons[0].evidence, "trackedSequencePoint");
	assert.deepEqual(plan.calls, [{ tool: "unity_run_tests", params: { action: "run", mode: "edit", exactNames: ["Navigation.Tests.Cross"] } }]);
});

test("absolute coverage paths can use the selected project alias or its real path, but no other root", async () => {
	const { root, write } = await setup();
	const real = await fs.realpath(root);
	const alias = root + "-alias";
	await fs.symlink(real, alias, process.platform === "win32" ? "junction" : "dir");
	try {
		await write("aliases.xml", session(
			moduleXml(path.join(alias, source), point(3, 3, 1)) +
			moduleXml(path.join(real, source), point(5, 5, 1)) +
			moduleXml(path.join(alias + "-other", source), point(7, 7, 1)) +
			moduleXml(alias + "/folder/../" + source, point(9, 9, 1))));
		const plan = await runProjectMemory({
			action: "plan_checks", sources: [source], coverage: { report: "aliases.xml" },
		}, alias);
		assert.deepEqual(summary(plan).files![0].visitedRanges, [[3, 3], [5, 5]]);
	} finally {
		await fs.unlink(alias);
	}
});

test("stale, unavailable, unverified and wrong-mode evidence stays historical", async () => {
	const { root, run, write } = await setup();
	await write("run.xml", session(moduleXml(source, point(1, 1, 1, ref(0)), tracked(0, name))));
	for (const [hash, mode, expected] of [[undefined, "edit", "unverified"], ["0".repeat(64), "edit", "stale"],
		[sha256(code), "play", "matchesCaptureHash"]] as const) {
		const plan = await run({ report: "run.xml", files: [{ path: source, sha256: hash }], mode });
		const file = summary(plan).files![0];
		assert.equal(file.freshness, expected);
		assert.deepEqual(file.trackedTests, [name]);
		assert.deepEqual(plan.calls, []);
	}
	await fs.unlink(path.join(root, source));
	const file = summary(await run({ report: "run.xml", files: [{ path: source, sha256: sha256(code) }] })).files![0];
	assert.equal(file.freshness, "sourceUnavailable");
	assert.equal(file.visitedLines, 1);
});

test("metadata changes retain the graph impact but receive no visits from their sibling script", async () => {
	const { run, write } = await setup();
	const meta = source + ".meta";
	const files = [{ path: source, sha256: sha256(code) }];
	await write("run.xml", session(moduleXml(source, point(1, 1, 1, ref(0)), tracked(0, name))));
	const metaOnly = { sources: [meta], checks: [{ id: "Known", kind: "journey", sources: [source] }] };
	assert.equal((await run({ report: "run.xml", mode: "edit", files }, metaOnly)).code, "INVALID_ARGS");
	const plan = await run({ report: "run.xml", mode: "edit" }, metaOnly);
	const row = summary(plan).files![0];
	assert.equal(row.path, meta);
	assert.equal(row.status, "fileAbsentFromReports");
	assert.deepEqual(plan.calls, []);
	assert.ok(Array.isArray(plan.ranked) && plan.ranked.some(check => check.id === "Known"));
	const both = await run({ report: "run.xml", mode: "edit", files }, { sources: [meta, source] });
	assert.deepEqual(summary(both).files!.map(file => [file.path, file.visitedLines]), [[meta, 0], [source, 1]]);
});

test("hashes only requested sources with capture hashes and sequence points in scope", async () => {
	const { root, write } = await setup();
	const absent = "Assets/Logo.png", noHash = "Assets/Unverified.cs", outside = "Assets/Elsewhere.cs";
	await write("run.xml", session([source, noHash, outside].map(file => moduleXml(file, point(3, 3, 1))).join("")));
	const reads: string[] = [];
	const hash = sha256(code);
	const coverage = await readCoverage({ report: "run.xml", files: [
		{ path: absent, sha256: hash }, { path: outside, sha256: hash, lines: [[1, 1]] }, { path: source, sha256: hash },
	] }, root, [absent, noHash, outside, source], async path => {
		reads.push(path);
		return { path, hash };
	});
	assert.deepEqual(reads, [source]);
	assert.deepEqual(coverage.summary.files!.map(file => file.freshness),
		["unverified", "unverified", "unverified", "matchesCaptureHash"]);
});

test("distinguishes a foreign path, absent reported lines and incomplete test attribution", async () => {
	const { root, run, write } = await setup();
	await write("foreign.xml", session(moduleXml(path.join(root, "..", "unrelated", source), point(2, 2, 1))));
	const foreign = summary(await run({ report: "foreign.xml" })).files![0];
	assert.equal(foreign.status, "fileAbsentFromReports");
	assert.equal(foreign.percent, null);
	await write("sparse.xml", session(moduleXml(source, point(2, 2, 1, ref(0)))));
	const outside = summary(await run({ report: "sparse.xml", files: [{ path: source, lines: [[6, 6]] }] })).files![0];
	assert.equal(outside.status, "noReportedSequencePointsInScope");
	assert.equal(outside.percent, null);
	const present = summary(await run({ report: "sparse.xml" })).files![0];
	assert.equal(present.unresolvedReferences, 1);
	assert.deepEqual(present.trackedTests, []);
});

test("Unity report folders can disqualify contradictory modes and never infer runnable recommendations", async () => {
	const { root, run, write } = await setup();
	const edit = "Results/Game-opencov/EditMode/results.xml";
	const play = "Results/Game-opencov/PlayMode/results.xml";
	const files = [{ path: source, sha256: sha256(code) }];
	const manual = { checks: [{ id: "Known", kind: "journey", sources: [source] }] };
	for (const report of [edit, play]) {
		await fs.mkdir(path.join(root, path.dirname(report)), { recursive: true });
		await write(report, session(moduleXml(source, point(1, 1, 1, ref(0)), tracked(0, name))));
	}
	for (const coverage of [{ report: play, mode: "edit" }, { report: edit, mode: "play" },
		{ report: [edit, play], mode: "edit" }, { report: [edit, play] }]) {
		const plan = await run({ ...coverage, files }, manual);
		assert.equal(summary(plan).code, "COVERAGE_MODE_CONFLICT");
		assert.deepEqual(plan.calls, []);
		assert.ok(Array.isArray(plan.ranked) && plan.ranked.some(check => check.id === "Known"));
	}
	const noMode = await run({ report: edit, files });
	assert.equal(summary(noMode).available, true);
	assert.deepEqual(noMode.calls, []);
	const declared = await run({ report: edit, mode: "edit", files });
	assert.ok(Array.isArray(declared.calls) && declared.calls[0].params.exactNames.includes("Navigation.Tests.Cross"));
});

test("rejects unsafe and malformed coverage and keeps the ordinary plan on report failures", async () => {
	const { root, run, write } = await setup();
	for (const xml of [session(moduleXml(source, point(1, 1, 1))).slice(0, -1), "<foo/>", "<CoverageSession/>",
		'<!DOCTYPE CoverageSession [<!ENTITY file "untrusted">]><CoverageSession><Modules/></CoverageSession>',
		session(moduleXml(source, '<SequencePoint fileid="8" sl="2" vc="1"/>')),
		session(moduleXml(source, '<SequencePoint sl="1" vc="no"/>'))]) {
		await write("bad.xml", xml);
		const plan = await run({ report: "bad.xml" }, { checks: [{ id: "Known", kind: "journey", sources: [source] }] });
		assert.equal(summary(plan).code, "INVALID_COVERAGE");
		assert.ok(Array.isArray(plan.ranked) && plan.ranked[0].id === "Known");
	}
	await write("large.xml", session(moduleXml(source, point(1, 2_000_000, 1))));
	assert.equal(summary(await run({ report: "large.xml" })).code, "COVERAGE_LIMIT");
	assert.equal(summary(await run({ report: "missing.xml" })).code, "ENOENT");
	assert.equal((await run({ report: "../outside.xml" })).code, "INVALID_PATH");
	assert.equal((await run({ report: "notes.txt" })).code, "INVALID_ARGS");
	assert.equal((await run({ report: "run.xml", files: [{ path: "Assets/Unknown.cs" }] })).code, "INVALID_ARGS");
	assert.equal((await run({ report: "run.xml", files: [{ path: source, lines: [[3, 2]] }] })).code, "INVALID_ARGS");
	await fs.link(path.join(root, "bad.xml"), path.join(root, "linked.xml"));
	assert.equal(summary(await run({ report: "linked.xml" })).code, "UNSAFE_PATH");
});

test("resolves report-wide test declarations but ignores tracking of ordinary methods", async () => {
	const { run, write } = await setup();
	await write("run.xml", session(moduleXml(source, point(5, 5, 1, ref(1) + ref(2)))
		+ moduleXml("Assets/Test.cs", "", tracked(1, name) + '<TrackedMethod uid="2" name="user-method" strategy="Trace"/>')));
	const row = summary(await run({ report: "run.xml" })).files![0];
	assert.deepEqual(row.trackedTests, [name]);
	assert.equal(row.unresolvedReferences, 1);
});

test("output limits retain counts and aggregate repeated visits", async () => {
	const { run, write } = await setup();
	let points = "";
	for (let i = 1; i <= 202; i++) points += point(i, i, i % 2);
	await write("many.xml", session(moduleXml(source, points + points)));
	const file = summary(await run({ report: "many.xml" })).files![0];
	assert.equal(file.visitedLines, 101);
	assert.equal(file.visitedRanges.length, 24);
	assert.equal(file.visitedRangesOmitted, 77);
	assert.equal(file.uncoveredRangesOmitted, 77);
	assert.equal(file.percent, 50);
});
