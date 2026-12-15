import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { runFlight } from "./flight-recorder.js";
import { testTempDir } from "./test-temp.js";

type Series = Array<[number,unknown]>;
async function compare(a:Series,b:Series, options:Record<string,unknown>={}) {
	const dir=await fs.mkdtemp(path.join(testTempDir,"compare-"));
	for (const [pid,series] of [a,b].entries()) {
		const events=series.map(([tick,state],seq)=>({kind:"simulation",seq:seq+1,frame:1000+100*pid+seq,ms:seq*16,data:{tick,state}}));
		await fs.writeFile(path.join(dir,pid+".json"),JSON.stringify({version:1,player:{pid:pid+1,processStartedAt:"birth"},
			status:{state:"frozen",count:events.length},events}));
	}
	return runFlight({action:"compare",timelines:{host:"0.json",guest:"1.json"},...options},dir);
}

test("simulation tick alignment reports precise field paths, tolerances and per-player rows",async()=>{
	const a:Series=[[7,{pose:{x:1,y:0}}],[8,{pose:{x:2,y:0},"a/b":3}]];
	const b:Series=[[7,{pose:{x:1.04,y:0}}],[8,{pose:{x:2,y:1},"a/b":null}]];
	const r=await compare(a,b,{tolerance:0.1});
	assert.equal(r.firstDivergentTick,8,JSON.stringify(r));
	assert.equal(r.lastAgreed,7);
	assert.deepEqual(r.evidence,{host:{seq:2,frame:1001},guest:{seq:2,frame:1101}});
	assert.deepEqual(r.differences,[{field:"/a~1b",values:{host:3,guest:null}},{field:"/pose/y",values:{host:0,guest:1}}]);
	assert.equal((await compare(a,b,{fields:["/pose/x"],tolerance:0.1})).status,"agreed");
});

test("missing and duplicate ticks cannot establish a first divergence",async()=>{
	const r=await compare([[1,1],[2,1],[3,1],[4,2]],[[1,1],[3,1],[3,2],[4,4]]);
	assert.equal(r.firstDivergentTick,null);
	assert.equal(r.firstObservedDivergentTick,4);
	assert.equal(r.gapCount,2);
	assert.equal((await compare([[1,0],[4,1]],[[1,0],[4,1]])).status,"inconclusive");
	assert.equal((await compare([],[[1,0]])).status,"inconclusive");
});

test("scope, missing observation, null and omitted state stay distinct",async()=>{
	assert.equal((await compare([[1,{}]],[[1,null]])).firstDivergentTick,1);
	assert.equal((await compare([[1,{a:null}]],[[1,{}]],{fields:["/a"]})).firstDivergentTick,1);
	assert.equal((await compare([[1,{}]],[[1,{}]],{fields:["/absent"]})).status,"inconclusive");
	assert.equal((await compare([[1,{"$truncated":true}]],[[1,{a:1}]])).status,"inconclusive");
	assert.equal((await compare([[1,"match"]],[[1,"match"]],{throughTick:2})).status,"inconclusive");
	assert.equal((await compare([[1,0],[0,2]],[[0,0]])).success,false);
	assert.equal((await compare([[1,0]],[[1,0]],{timelines:{a:"0.json",b:"0.json"}})).success,false);
});
