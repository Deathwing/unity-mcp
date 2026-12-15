import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import test from "node:test";
import { reviewFlight, runFlight } from "./flight-recorder.js";
import type { Obj, PlayerDeps } from "./player-scenario.js";
import { testTempDir } from "./test-temp.js";

const peer = { pid:34, processStartedAt:"birth" };
const input = { command:"player_input", params:{action:"key_press",key:"Space"} };
const row = (seq: number, ms: number, kind: string, data: unknown) => ({seq,frame:ms,ms,kind,data});
const events = [
	row(1,10,"input",input), row(2,12,"inputResult",{inputSeq:1}), row(3,20,"input",input),
	row(4,21,"input",input), row(5,22,"inputResult",{inputSeq:3}), row(6,23,"inputResult",{inputSeq:4}),
	row(7,25,"input",input), row(8,26,"inputResult",{inputSeq:7,error:"failure"}),
	row(9,27,"gap",{source:"screenshot"}), row(10,30,"trigger","exception"),
];
const session = "one";
function invocation(send: (params: Obj)=>Obj, available = true) {
	const deps: PlayerDeps = {
		scan: () => [{...peer,token:"test-token",port:52730}],
		hello: async () => ({commands:available ? [{name:"player_flight_recorder",builtin:true}] : []}),
		call: async args => ({result:send(args.params ?? {})}),
	};
	return (spec: Obj) => runFlight({...peer,...spec},testTempDir,undefined,deps);
}

test("replay includes completed bridge input and delays, with gaps and failures disclosed",()=>{
	const report = reviewFlight(events);
	assert.deepEqual(report.omittedInputs,[4,7]);
	assert.deepEqual(report.scenario?.steps.map(s=>s.settleMs),[8,0]);
	assert.deepEqual(report.problems.map(p=>p.seq),[8,9,10]);
	assert.equal(report.counts.input,4);
});

test("export paginates a single frozen window and saves ordinary scenario JSON",async()=>{
	const status = {session,state:"frozen",count:events.length,firstSeq:1,lastSeq:10,evicted:0};
	const reads: number[] = [];
	const run = invocation(args=>{
		if (args.action === "status") return status;
		const after = Number(args.afterSeq);
		reads.push(after);
		return {...status,events:events.slice(after,after+3)};
	});
	const exportResult = await run({action:"export",session});
	assert.equal(exportResult.success,true,JSON.stringify(exportResult));
	assert.deepEqual(reads,[0,3,6,9]);
	assert.deepEqual(JSON.parse(await fs.readFile(String(exportResult.timelinePath),"utf8")).events,events);
	assert.equal(JSON.parse(await fs.readFile(String(exportResult.replayPath),"utf8")).steps.length,2);
	assert.doesNotMatch(JSON.stringify(exportResult),/test-token/);
});

test("active recordings, changed page bounds and unavailable players return explicit failures",async()=>{
	assert.equal((await invocation(()=>({state:"recording",session}))({action:"export",session})).code,"RECORDER_ACTIVE");
	const status = {state:"frozen",count:1,firstSeq:1,lastSeq:1,session};
	assert.equal((await invocation(a=>a.action==="status" ? status : {...status,events:[events[2]]})({action:"export",session})).success,false);
	assert.equal((await invocation(()=>({}),false)({action:"start"})).code,"PLAYER_FEATURE_MISSING");
	assert.equal((await invocation(()=>({}))({action:"start",options:{screenshotMs:5}})).success,false);
});
