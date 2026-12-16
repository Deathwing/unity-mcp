import "./test-temp.js";
import {test} from "node:test";
import assert from "node:assert/strict";
import {join} from "node:path";
import {mkdtemp,mkdir,writeFile} from "node:fs/promises";
import {testTempDir} from "./test-temp.js";
import {recommend} from "./agent-discovery.js";

test("short intents rank only available tools and respect the disabled set", async () => {
	const project=await mkdtemp(join(testTempDir,"recommend-intent-"));
	const bridge={scopeProject:project,scopeReleasedHold:null,isConnected:true,
		listTools:async()=>["manage_rendering","analyze_profiler","manage_profiler","run_command","manage_editor"]};
	const profile=await recommend({task:"profil",guide:false},project,[],bridge,new Set(["unity_manage_profiler"]));
	assert.equal(profile.results[0].name,"unity_analyze_profiler");
	assert.ok(!profile.results.some(t=>t.name==="unity_manage_profiler"));
	const command=await recommend({task:"execute code"},project,[],bridge,new Set());
	assert.equal(command.results[0].name,"unity_run_command");
	const older={...bridge,listTools:async()=>({tools:[
		{name:"run_command",inputSchema:{properties:{action:{enum:["history"]}}}},
		{name:"execute_code"},
	]})};
	const legacy=await recommend({task:"execute code"},project,[],older,new Set());
	assert.equal(legacy.results[0].name,"unity_execute_code");
});

test("ranks relevant declared packages, excludes disabled tools and ignores a different Editor",async()=>{
	const project=await mkdtemp(join(testTempDir,"recommend-"));
	await mkdir(join(project,"Packages"));
	await writeFile(join(project,"Packages/manifest.json"),JSON.stringify({dependencies:{"com.unity.timeline":"1.0"}}));
	let requests=0;
	const bridge={scopeProject:project,scopeReleasedHold:null,isConnected:true,listTools:async()=>{
		requests++;
		return {tools:[{name:"manage_animation",description:"Edit tracks."},{name:"manage_timeline",description:"Edit tracks."},{name:"manage_audio",description:"Edit tracks."}]};
	}};
	const r=await recommend({task:"edit tracks"},project,[],bridge,new Set(["unity_manage_animation"]));
	assert.deepEqual(r.results.map(t=>t.name),["unity_manage_timeline","unity_manage_audio"]);
	assert.equal(r.results[0].dependency?.declaredDirectly,true);
	bridge.scopeProject=testTempDir;
	const other=await recommend({task:"edit tracks"},project,[],bridge,new Set());
	assert.equal(other.results.length,0);
	assert.equal(requests,1);
});

test("recommends peer routing and game exploration by workflow vocabulary", async () => {
	const project=await mkdtemp(join(testTempDir,"recommend-play-"));
	await mkdir(join(project,"Packages"));
	const bridge={scopeProject:project,scopeReleasedHold:null,isConnected:false,listTools:async()=>({tools:[]})};
	const local=["unity_editor_peers","unity_game_explorer","unity_project_context"].map(name=>({
		name,inputSchema:{type:"object" as const,properties:{}},
	}));
	for(const [task,wanted] of [["parrelsync clone tag","unity_editor_peers"],["learn blocked gameplay routes","unity_game_explorer"],
		["find unresolved guid","unity_project_context"]]) {
		const result=await recommend({task},project,local,bridge,new Set());
		assert.equal(result.results[0].name,wanted);
	}
});

test("live guidance uses Editor schemas and can omit the plan on compact requests",async()=>{
	const project=await mkdtemp(join(testTempDir,"recommend-live-"));
	await mkdir(join(project,"Packages"));
	const bridge={scopeProject:project,scopeReleasedHold:null,isConnected:true,
		listTools:async()=>["navigation"],
		send:async (request:unknown)=>{
			assert.deepEqual(request,{type:"_get_tools_metadata"});
			return {tools:[{name:"navigation",inputSchema:{properties:{action:{enum:["agents","route","preview_surface","apply_surface"]}}}}]};
		}};
	const guide=await recommend({task:"bake a navmesh"},project,[],bridge,new Set());
	assert.equal(guide.editor,"connected");
	assert.equal(guide.plan?.available,true);
	assert.equal(guide.results[0].name,"unity_navigation");
	const terse=await recommend({task:"bake a navmesh",guide:false},project,[],bridge,new Set());
	assert.equal(terse.plan,undefined);
});

test("ranks gameplay profiler tools ahead of MCP latency for a frame budget",async()=>{
	const project=await mkdtemp(join(testTempDir,"recommend-profiler-"));
	const names=["manage_profiler","analyze_profiler","activity_history","record"];
	const bridge={scopeProject:project,scopeReleasedHold:null,isConnected:true,listTools:async()=>names};
	const result=await recommend({task:"record gameplay marker allocations and frame p95 budget"},project,[],bridge,new Set());
	assert.deepEqual(new Set(result.results.slice(0,2).map(tool=>tool.name)),new Set(["unity_manage_profiler","unity_analyze_profiler"]));
});
