import "./test-temp.js";
import assert from "node:assert/strict";
import { test } from "node:test";
import { recordActivity, runActivityHistory } from "./activity-history.js";
import { runInSessionScope } from "./session-scope.js";
import { captureBaseline, compareMetrics, measureReply, newMetrics } from "./workflow-metrics.js";

const scope = () => ({sessionId:"me",clientName:"test"});
const text = JSON.stringify({values:Array.from({length:50},(_,i)=>({instanceId:i,displayName:"Éléphant 🐘",active:true}))});
const reply = {content:[{type:"text",text}]};
const bytes = Buffer.byteLength(JSON.stringify(reply));
const record = (v=reply, allow=true) => recordActivity("unity_scene_query","unity_call",()=>"A",new AbortController().signal,async()=>v,allow);

test("measure rendered UTF-8 bytes, opt in to lossless table packing, honor explicit overrides",async()=>runInSessionScope(scope(), async()=>{
	assert.equal(await record(),reply);
	const history = (args:Record<string,unknown>)=>runActivityHistory(args,"A");
	const initial = history({});
	assert.ok("entries" in initial && initial.entries);
	assert.equal(initial.entries[0].bytes, bytes);
	history({action:"configure",budget:{maxBytes:512,autoCompact:true}});
	const packed = await record();
	assert.equal(JSON.parse(packed.content[0].text).format,"unity-mcp/rows-v1");
	const latest = history({});
	assert.ok("entries" in latest && latest.entries);
	assert.equal(latest.entries[0].bytes + latest.entries[0].savedBytes,bytes);
	assert.ok(latest.entries[0].savedBytes>0);
	assert.ok("_meta" in packed);
	assert.equal((await record(reply,false)).content[0].text,text);
	assert.doesNotMatch(JSON.stringify(history({action:"export"})),/Éléphant/);
	assert.throws(()=>history({action:"configure",budget:{bad:true}}));
	history({action:"clear",confirm:true});
	assert.equal(await record(),reply);
}));

test("per-tool before and after comparisons expose p95 deltas and never reuse another project",async()=>runInSessionScope(scope(),async()=>{
	for(let i=0;i<3;i++)await record({content:[{type:"text",text:"small"}]});
	runActivityHistory({action:"baseline"},"A");
	for(let i=0;i<3;i++)await record();
	const report=runActivityHistory({action:"compare"},"A");
	assert.ok("regressions" in report);
	assert.equal(report.regressions,1);
	assert.equal(report.tools[0].bytes.p95,bytes);
	assert.ok(report.tools[0].issues.includes("bytesRegression"));
	const fresh=runActivityHistory({action:"compare"},"B");
	assert.ok("regressions" in fresh);
	assert.equal(fresh.baselineThrough,null);
	assert.equal(fresh.matched,0);
}));

test("sparse and evicted windows cannot substantiate a regression; absolute maxima still apply",()=>{
	const state=newMetrics();
	state.budget.maxMs=50;
	const rows=(ms:number,n:number)=>Array.from({length:3},(_,i)=>({tool:"test",sequence:n+i,durationMs:ms,bytes:265,savedBytes:0,outcome:"success"}));
	captureBaseline(state,rows(30,1),3);
	const after=rows(80,4);
	assert.equal(compareMetrics(state,after.slice(0,1),4).comparable,0);
	const enough=compareMetrics(state,after,6);
	assert.equal(enough.regressions,1);
	assert.equal(enough.overBudget,1);
	assert.equal(enough.tools[0].deltaP95?.ms,50);
	const partial=compareMetrics(state,after,7);
	assert.equal(partial.regressions,0);
	assert.equal(partial.partial,true);
	assert.equal(partial.overBudget,1);
});

test("error, structured and multimodal replies keep their content",()=>{
	const state=newMetrics();state.configured=true;
	Object.assign(state.budget,{autoCompact:true,maxBytes:100});
	for(const v of [{...reply,isError:true},{...reply,structuredContent:{}},{content:[...reply.content,{type:"image",data:"abc"}]}])
		assert.deepEqual(measureReply(v,12,state,true).response?.content,v.content);
});
