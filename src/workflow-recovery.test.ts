import "./test-temp.js";
import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtemp } from "node:fs/promises";
import { join } from "node:path";
import { testTempDir } from "./test-temp.js";
import { runWorkflow } from "./workflow-session.js";
import type { RecoveryBridge } from "./workflow-recovery.js";

type Args = Record<string,unknown>;
const refresh = {name:"import",tool:"unity_manage_editor",params:{action:"refresh_assets"}};
const inspect = {name:"inspect",tool:"manage_editor",params:{action:"get_state"},expect:{path:"ready",equals:true}};
const checks = {name:"tests",tool:"run_tests",params:{action:"run",mode:"edit",wait:false}};
const done = (jobId:string, result:unknown={ready:true}, tool="manage_editor")=>({jobId,tool,state:"completed",terminal:true,result});

async function fixture(steps:Args[]=[refresh,inspect]) {
	const root = await mkdtemp(join(testTempDir,"recovery-"));
	const sent:string[]=[];
	const blocked=new Set<string>();
	const bridge:RecoveryBridge = {
		scopeProject:root,scopeReleasedHold:null,editorState:"ready",
		connectedEditor:{project:root,projectConfirmedByWelcome:true} as RecoveryBridge["connectedEditor"],
		callTool:async (tool,args,options)=>{
			assert.equal(options?.detach,true);
			sent.push(tool+"."+args?.action);
			return {jobId:"job-"+sent.length,state:"queued"};
		},
		jobStatus:async id=>done(id),
	};
	const invoke = (action:string,args:Args={})=>runWorkflow({workflow:"fixture",action,...args},root,undefined,
		{bridge,assertAllowed:tool=>{if(blocked.has(tool))throw new Error("disabled");}});
	const { token,revision }=await invoke("claim",{owner:"first"});
	const {planHash}=await invoke("preview",{steps});
	const run=(options:Args={})=>invoke("run",{token,revision,steps,planHash,...options});
	const resume=(options:Args={})=>invoke("resume",{token,revision,steps,planHash,...options});
	return {invoke,bridge,run,resume,sent,blocked,steps,token,planHash,root};
}

test("reconnect, follow a reloading job and skip completed writes across a new registry",async()=>{
	const {run,resume,bridge,sent,invoke}=await fixture();
	const start=await run({waitMs:0});
	assert.equal(start.code,"WORKFLOW_PENDING");
	assert.equal(sent.length,1);
	let reads=0;
	bridge.jobStatus=async id=>++reads===1?{jobId:id,tool:"manage_editor",state:"reloading"}:done(id);
	const result=await resume({revision:start.revision});
	assert.equal(result.success,true);
	assert.deepEqual(sent,["manage_editor.refresh_assets","manage_editor.get_state"]);
	const again=await resume({revision:result.revision});
	assert.equal(again.success,true);
	assert.equal(sent.length,2);
	assert.deepEqual((await invoke("status")).pending,[]);
});

test("unknown dispatch and missing jobs persist until independently resolved",async()=>{
	for (const lost of ["dispatch","status","interrupted"]) {
		const {run,resume,bridge,sent,invoke,token}=await fixture([refresh]);
		if(lost==="dispatch") bridge.callTool=async()=>{sent.push("write");throw new Error("lost");};
		else bridge.jobStatus=async id=>lost==="status"?{code:"JOB_NOT_FOUND"}:{jobId:id,tool:"manage_editor",state:"interrupted"};
		const first=await run();
		assert.equal(first.code,"WORKFLOW_UNCONFIRMED");
		const second=await resume({revision:first.revision});
		assert.equal(second.code,"WORKFLOW_UNCONFIRMED");
		assert.equal(sent.length,1);
		const manual=await invoke("resolve",{revision:first.revision,token,step:"import",outcome:"completed",evidence:"Verified imported content independently"});
		assert.equal((await resume({revision:manual.revision})).success,true);
		assert.equal(sent.length,1);
	}
});

test("wrong project, altered parameters, denial and unsupported operations block before any sends",async()=>{
	const {run,steps,sent,blocked,invoke,bridge}=await fixture();
	assert.equal((await run({steps:[{...refresh,params:{action:"get_state"}}]})).code,"STALE_PLAN");
	for(const unsafe of [{...refresh,tool:"run_command"},{...refresh,params:{action:"execute_menu_item"}},
		{...refresh,params:{action:"refresh_assets",teamToken:"abc"}},{...checks,params:{action:"run",mode:"play",wait:false}}])
		assert.equal((await invoke("preview",{steps:[refresh,{...unsafe,name:"later"}]})).code,"INVALID_ARGS");
	for (const tool of ["unity_job","unity_manage_editor"]) {
		blocked.add(tool);assert.equal((await run({steps})).code,"TOOL_DISABLED");blocked.clear();
	}
	bridge.connectedEditor!.project = "elsewhere";
	assert.equal((await run({waitMs:0})).code,"WORKFLOW_PENDING");
	assert.equal(sent.length,0);
});

test("two simultaneous runs publish only one dispatch and a concurrent renewal keeps its job ID",async()=>{
	const {run,invoke,bridge,sent,token,resume}=await fixture([refresh]);
	bridge.callTool=async()=>{
		sent.push("one");
		const renewed=await invoke("claim",{owner:"first",token});
		assert.equal(renewed.success,true);
		return {jobId:"renewed",state:"queued"};
	};
	await Promise.all([run({waitMs:0}),run({waitMs:0})]);
	const state=await invoke("status");
	assert.equal((state.steps as Args[])[0].jobId,"renewed");
	assert.equal((await resume({revision:state.revision})).success,true);
	assert.equal(sent.length,1);
});

test("a silent status read returns pending on deadline without canceling the job",async()=>{
	const {run,bridge,sent}=await fixture();
	bridge.jobStatus=()=>new Promise(()=>{});
	const result=await run({waitMs:35});
	assert.equal(result.code,"WORKFLOW_PENDING");
	assert.equal(sent.length,1);
});

test("test submission alone never satisfies a step, only the matching successful test run does",async()=>{
	for (const passed of [0,1]) {
		const {run,bridge,sent}=await fixture([checks,inspect]);
		const send=bridge.callTool;
		bridge.callTool=async(tool,params,options)=>{
			if(params?.action!=="status")return send(tool,params,options);
			assert.equal(params.runId,"run_abc");
			return {runId:"run_abc",status:"completed",summary:{passed,failed:1-passed,total:1}};
		};
		bridge.jobStatus=async id=>id==="job-1"?done(id,{status:"queued",runId:"run_abc"},"run_tests"):done(id);
		const result=await run();
		assert.equal(result.success,!!passed);
		assert.equal(sent.length,passed?2:1);
	}
});

test("a compilation starting after journaling but before dispatch leaves exactly one retryable step",async()=>{
	const {run,resume,invoke,bridge,sent}=await fixture([refresh]);
	let checks=0;
	Object.defineProperty(bridge, "editorState", { get: () => ++checks === 2 ? "compiling" : "ready" });
	const pending=await run();
	assert.equal(pending.code,"WORKFLOW_PENDING");
	assert.equal(sent.length,0);
	const state=await invoke("status");
	assert.deepEqual(state.steps,[]);
	assert.equal(state.revision,pending.revision);
	assert.equal(state.planHash,pending.planHash);
	const result=await resume({revision:state.revision});
	assert.equal(result.success,true);
	assert.equal((await resume({revision:result.revision})).success,true);
	assert.deepEqual(sent,["manage_editor.refresh_assets"]);
});

test("a failed assertion blocks all later work",async()=>{
	const {run,bridge,sent}=await fixture([inspect,refresh]);
	bridge.jobStatus=async id=>done(id,{ready:false});
	assert.equal((await run()).code,"STEP_FAILED");
	assert.equal(sent.length,1);
});
