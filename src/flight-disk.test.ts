import "./test-temp.js";
import assert from "node:assert/strict";
import { test } from "node:test";
import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import { join } from "node:path";
import { testTempDir } from "./test-temp.js";
import { runFlight } from "./flight-recorder.js";
import { flightOrigin } from "./flight-disk.js";

async function fixture() {
	const project = await fs.mkdtemp(join(testTempDir, "flight-"));
	const session = randomUUID().replaceAll("-","");
	const player = { pid: 987, processStartedAt:"birth", playerId:"captain" };
	const file = join(project, "unity-mcp-flight." + session + ".json");
	const raw = { version:1, origin:await flightOrigin(project), player, savedAt:new Date().toISOString(),
		status:{session,state:"recording",firstSeq:5,lastSeq:5,count:1},
		events:[{kind:"marker",frame:123,ms:555,seq:5,data:"last committed frame"}] };
	const recover = (more:object={})=>runFlight({action:"recover",pid:player.pid,processStartedAt:player.processStartedAt,
		session,discoveryDirectories:[project],...more},project);
	await fs.writeFile(file,JSON.stringify(raw),{mode:0o600});
	return { file,raw,project,recover };
}

test("offline recovery exports the saved window with an explicit incomplete-tail warning",async()=>{
	const {recover,raw}=await fixture();
	const result=await recover();
	assert.equal(result.success,true,JSON.stringify(result));
	assert.equal(result.savedThrough,5);
	assert.equal(result.originalState,"recording");
	const timeline=JSON.parse(await fs.readFile(String(result.timelinePath),"utf8"));
	assert.deepEqual(timeline.events,raw.events);
	assert.deepEqual(timeline.player,raw.player);
	assert.equal(timeline.status.recovered,true);
	assert.equal(timeline.status.state,"frozen");
	assert.match(timeline.warnings[0],/missing/);
});

test("recovery rejects mismatched scope, identity, tampered counts, incomplete files and aliased storage",async()=>{
	const {file,recover,raw}=await fixture();
	for(const other of [{pid:981},{processStartedAt:"other"},{session:"../file"},{discoveryDirectories:[testTempDir+"/../"]}])
		assert.notEqual((await recover(other)).success,true);
	for(const invalid of [{...raw,origin:"another"},{...raw,status:{...raw.status,count:3}},{...raw,events:[{...raw.events[0],seq:10}]},"{"]) {
		await fs.writeFile(file,typeof invalid==="string"?invalid:JSON.stringify(invalid));
		assert.notEqual((await recover()).success,true);
	}
	await fs.writeFile(file,JSON.stringify(raw));
	await fs.link(file,file+".alias");
	assert.notEqual((await recover()).success,true);
});
