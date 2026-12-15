import "./test-temp.js";
import { test } from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import { PNG } from "pngjs";
import { generateMissionReport, timingStats } from "./mission-report.js";

const sha256 = (data: Buffer | string) => createHash("sha256").update(data).digest("hex");
async function setup() {
	const dir = await fs.mkdtemp(path.join(os.tmpdir(),"mission-report-"));
	const bundle = path.join(dir,"bundle");
	await fs.mkdir(bundle);
	const manifestPath = path.join(bundle,"manifest.json");
	const output = path.join(bundle,"report.html");
	const runPath = path.join(bundle,"run.json");
	const manifest = { schemaVersion:1, title:"Crossing <QA>", runs:[{file:"run.json"}],
		unavailable:[{platform:"Android",stage:"physical touchscreen",reason:"No attached target"}] };
	await fs.writeFile(manifestPath,JSON.stringify(manifest));
	return {dir,bundle,manifestPath,manifest,output,runPath};
}

test("mission report preserves failed steps, actionable evidence, measurements, and run and build identity", async () => {
	const f = await setup();
	try {
		const png = new PNG({width:2,height:1});
		png.data.fill(255);
		const bytes = PNG.sync.write(png);
		await fs.writeFile(path.join(f.bundle,"failed image.png"),bytes);
		await fs.writeFile(path.join(f.bundle,"replay.json"),'{"steps":[]}');
		const run = { schemaVersion:1, id:"client one", platform:"Windows", build:{name:"normal",sha256:"a".repeat(64),unity:"6000.x"},
			device:{model:"desktop",gpu:"software renderer"}, steps:[{name:"Resume",status:"failed",reason:"Expected cell in crane",
			durationMs:5900,samplesMs:[4,3,7,9],evidence:[{kind:"screenshot",path:"failed image.png",sha256:sha256(bytes)},
				{kind:"replay",path:"replay.json"}]}] };
		const text = JSON.stringify(run);
		await fs.writeFile(f.runPath,text);
		assert.deepEqual(await generateMissionReport(f.manifestPath,f.output),{runs:1,steps:1,unavailable:1,manifestSha256:sha256(JSON.stringify(f.manifest))});
		const html = await fs.readFile(f.output,"utf8");
		for (const expected of ["Crossing &lt;QA&gt;","Failed and blocked steps","Expected cell in crane","5,900 ms","median 5.5 ms",
			"p95 9 ms","4 samples","physical touchscreen","replay.json","failed%20image.png","data:image/png;base64,",
			sha256(text),sha256(bytes),"a".repeat(64)]) assert.ok(html.includes(expected),expected);
		assert.ok(!html.includes("<script"));
		await generateMissionReport(f.manifestPath,f.output);
		assert.equal(await fs.readFile(f.output,"utf8"),html);
	} finally { await fs.rm(f.dir,{recursive:true,force:true}); }
});

test("mission report checks the actual output directory for bundle aliases and links to external directories", async () => {
	const f = await setup();
	try {
		const alias = path.join(f.dir, "alias");
		const external = path.join(f.dir, "external");
		await fs.mkdir(external);
		const type = process.platform === "win32" ? "junction" : "dir";
		await fs.symlink(f.bundle, alias, type);
		await fs.symlink(external, path.join(f.bundle, "export"), type);
		await fs.writeFile(path.join(f.bundle, "replay.json"), "{}");
		await fs.writeFile(f.runPath, JSON.stringify({
			schemaVersion: 1, id: "local", platform: "desktop",
			steps: [{ name: "Replay", status: "passed", evidence: [{ kind: "replay", path: "replay.json" }] }],
		}));
		await generateMissionReport(path.join(alias, "manifest.json"), path.join(alias, "report.html"));
		assert.match(await fs.readFile(f.output, "utf8"), /href="replay\.json"/);
		await generateMissionReport(f.manifestPath, path.join(f.bundle, "export", "report.html"));
		const html = await fs.readFile(path.join(external, "report.html"), "utf8");
		assert.doesNotMatch(html, /href="[^"]*replay\.json"/);
		assert.match(html, /Path withheld/);
	} finally { await fs.rm(f.dir, { recursive: true, force: true }); }
});

test("mission report strips private fields, escapes prose and never links missing, mismatched or escaping files", async () => {
	const f = await setup();
	try {
		await fs.writeFile(path.join(f.dir,"outside.json"),"{}");
		await fs.writeFile(path.join(f.bundle,"bad.json"),"{}");
		const run = {schemaVersion:1,id:"<img onerror=alert()>",platform:"trace", device:{hostname:"private-host-42",username:"private-account"},
			build:{ environment:"SECRET-ENV-NEVER-SHOW" },steps:[{name:"check",status:"blocked",
			reason:"private-host-42 logged in as private-account; contact somebody@example.com or 192.0.2.1; token=exampletoken",
			evidence:[{kind:"trace",path:"../outside.json"},{kind:"replay",path:"bad.json",sha256:"f".repeat(64)},
				{kind:"receipt",path:"missing.log"}]}]};
		await fs.writeFile(f.runPath,JSON.stringify(run));
		await generateMissionReport(f.manifestPath,f.output);
		const html = await fs.readFile(f.output,"utf8");
		for (const secret of ["private-host-42","private-account","SECRET-ENV-NEVER-SHOW","somebody@example.com","192.0.2.1","exampletoken",f.dir,"../outside.json",'href="bad.json"']) assert.ok(!html.includes(secret),secret);
		assert.ok(html.includes("&lt;img onerror=alert()&gt;"));
		assert.ok(html.includes("SHA-256 mismatch"));
		assert.ok(html.includes("Missing, unreadable or outside"));
	} finally { await fs.rm(f.dir,{recursive:true,force:true}); }
});

test("mission report rejects stale run digests, unknown statuses and overwriting unrelated output", async () => {
	const f = await setup();
	try {
		const run = {schemaVersion:1,id:"r",platform:"Windows",steps:[{name:"run",status:"passed"}]};
		await fs.writeFile(f.runPath,JSON.stringify(run));
		await fs.writeFile(f.manifestPath,JSON.stringify({...f.manifest,runs:[{file:"run.json",sha256:"0".repeat(64)}]}));
		await assert.rejects(generateMissionReport(f.manifestPath,f.output),/SHA-256/);
		await fs.writeFile(f.manifestPath,JSON.stringify(f.manifest));
		await fs.writeFile(f.output,"untouched");
		await assert.rejects(generateMissionReport(f.manifestPath,f.output),/different document/);
		assert.equal(await fs.readFile(f.output,"utf8"),"untouched");
		run.steps[0].status = "probably";
		await fs.writeFile(f.runPath,JSON.stringify(run));
		await assert.rejects(generateMissionReport(f.manifestPath,f.output),/steps.0.status/);
	} finally { await fs.rm(f.dir,{recursive:true,force:true}); }
});

test("mission timing statistics include ties and zero values and use nearest-rank p95", () => {
	assert.equal(timingStats([]),undefined);
	const samples = Array.from({length:20},(_,i)=>i);
	const stats = timingStats(samples)!;
	assert.equal(stats.median,9.5);
	assert.equal(stats.p95,18);
	assert.equal(stats.bins.reduce((a,b)=>a+b),20);
	assert.deepEqual(timingStats([0,0])?.bins,[2,0,0,0,0,0,0,0,0,0]);
});
