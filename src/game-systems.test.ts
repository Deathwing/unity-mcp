import "./test-temp.js";
import assert from "node:assert/strict";
import { test } from "node:test";
import { mkdtemp, writeFile, readFile } from "node:fs/promises";
import { join } from "node:path";
import { testTempDir } from "./test-temp.js";
import { runSystems, inspectQuest } from "./game-systems.js";

const setup = async (model:unknown) => {
	const root=await mkdtemp(join(testTempDir,"systems-"));
	await writeFile(join(root,"model.json"),JSON.stringify(model));
	return root;
};
const args={modelPath:"model.json"};

test("one-way decisions reveal reachable locks even at a node on a successful route",async()=>{
	const model={start:"island",nodes:[
		{id:"island",choices:[{to:"door",grant:["key"]},{to:"door"},{to:"missing"}]},
		{id:"door",choices:[{to:"end",require:["key"]},{to:"door"}]},
		{id:"end",terminal:true},{id:"unused"}]};
	const r=await inspectQuest(model);
	assert.deepEqual(r.winningRoute,["island","door","end"]);
	assert.deepEqual(r.unreachable,["unused"]);
	assert.equal(r.lockedStates,1);
	assert.deepEqual(r.firstLock?.flags,[]);
	assert.equal(r.issues[0].reason,"missing_target");
	assert.equal((await runSystems("quest",args,await setup(model))).success,true);
});
test("input, timing and motion restrictions can make an otherwise valid path impossible",async()=>{
	const model={start:"a",nodes:[{id:"a",choices:[{to:"end",inputs:["pointer"],windowMs:20,forcedMotion:true}]},{id:"end",terminal:true}]};
	assert.equal((await inspectQuest(model)).passed,true);
	const r=await inspectQuest({...model,input:"controller",minWindowMs:250,reducedMotion:true});
	assert.equal(r.winningRoute.length,0);
	assert.equal(r.issues.length,3);
});
test("corrupt saves recover from a copy, migrate in order, and cannot overwrite a field or escape",async()=>{
	const plan={source:"broken.json",backup:"ok.json",target:3,required:{coins:"number",boss:"boolean"},
		steps:[{from:2,to:3,defaults:{boss:false}},{from:1,to:2,rename:{gold:"coins"}}]};
	const root=await setup(plan);
	await writeFile(join(root,plan.source),"{");
	const fixture=JSON.stringify({version:1,data:{gold:3}});
	await writeFile(join(root,plan.backup),fixture);
	const r=await runSystems("save",args,root);
	assert.ok("outputPath" in r && r.recovered && r.truncationDetected,JSON.stringify(r));
	assert.deepEqual(JSON.parse(await readFile(join(root,r.outputPath),"utf8")),{version:3,data:{coins:3,boss:false}});
	assert.equal(await readFile(join(root,plan.backup),"utf8"),fixture);
	assert.equal(await readFile(join(root,plan.source),"utf8"),"{");
	await writeFile(join(root,plan.backup),JSON.stringify({version:1,data:{gold:3,coins:7}}));
	assert.equal((await runSystems("save",args,root)).success,false);
	assert.equal((await runSystems("save",{modelPath:"../model.json"},root)).success,false);
});
test("economy uses the same rolls, surfaces shortfalls, and distinguishes loss from lockout",async()=>{
	const root=await setup({start:{wood:1},seed:3,stages:[{id:"raft",cost:{wood:2},reward:{},winChance:1,observedClearRate:0.1}],
		variants:[{id:"half",costScale:0.5}]});
	const r=await runSystems("economy",args,root);
	assert.ok("results" in r);
	assert.equal(r.results[0].worst?.shortages[0].meanMissing,1);
	assert.equal(r.results[0].curve[0].deltaFromObserved,-0.1);
	assert.equal(r.results[0].curve[0].lost,0);
	assert.equal(r.results[1].completionRate,1);
	const repeat=await runSystems("economy",args,root);
	assert.ok("results" in repeat);
	assert.deepEqual(r.results,repeat.results);
});
