import "./test-temp.js";
import {test} from "node:test";
import assert from "node:assert/strict";
import {workflowGuidance} from "./workflow-guidance.js";

const catalog=(...names:string[])=>new Map(names.map(name=>["unity_"+name,{name:"unity_"+name,source:"server"}]));
const enabled=()=>false;

test("guidance supplies actual ordered calls and marks writes for review",()=>{
	const guide=workflowGuidance("rebind my input actions",catalog("manage_input_actions"),enabled);
	assert.ok(guide && "steps" in guide);
	assert.deepEqual(guide.steps.map(s=>s.params.action),["query","preview","apply","validate"]);
	assert.equal(guide.steps[2].review,true);
	assert.deepEqual(guide.steps[1].params.edits,guide.steps[2].params.edits);
	assert.ok(guide.steps[2].params.expectedPlanHash);
});

test("report all missing nested tools rather than offer a broken plan",()=>{
	const guide=workflowGuidance("after domain reload",catalog("workflow","team"),name=>name==="unity_team");
	assert.ok(guide && "blockedBy" in guide);
	assert.deepEqual(guide.blockedBy.sort(),["unity_job","unity_manage_editor","unity_team"]);
	assert.ok(!("steps" in guide));
	assert.equal(workflowGuidance("rollback",catalog("change_review"),enabled)?.available,false);
	assert.equal(workflowGuidance("icons",catalog("list_players","player_journey"),enabled)?.available,false);
});

test("incompatible registries and unrelated tasks do not get an executable sequence",()=>{
	const entry={name:"unity_navigation",source:"editor",schema:{properties:{action:{enum:["route","agents"]}}}};
	assert.equal(workflowGuidance("bake navmesh",new Map([[entry.name,entry]]),enabled)?.available,false);
	assert.equal(workflowGuidance("rustling grass",new Map(),enabled),undefined);
});

test("gameplay frame guidance measures and saves each window before comparison",()=>{
	const tools=catalog("manage_profiler","analyze_profiler","activity_history");
	const guide=workflowGuidance("record a gameplay marker, allocations and p95 against 16.67 ms",tools,enabled);
	assert.ok(guide && "steps" in guide);
	const window=["start","marker","gc","spikes","save_comparison"];
	assert.deepEqual(guide.steps.map(step=>step.params.action),[...window,...window,"compare"]);
	for (const offset of [0,5]) {
		assert.equal(guide.steps[offset].params.wait,true);
		assert.equal(guide.steps[offset+3].params.thresholdMs,16.67);
	}
	const before=guide.steps[4].params.path, after=guide.steps[9].params.path;
	assert.notEqual(before,after);
	assert.deepEqual(guide.steps[10].params,{action:"compare",baseline:before,candidate:after});
	for (const task of ["p95 MCP tool latency","tool call p95"]) {
		assert.equal(workflowGuidance(task,tools,enabled)?.objective,"Measure MCP call cost");
	}
	for (const task of ["my game is stuttering", "intermittent frame drops", "profile allocations", "frame-time p95"]) {
		assert.equal(workflowGuidance(task,tools,enabled)?.objective, guide.objective);
	}
	assert.equal(workflowGuidance("measure p95",tools,enabled),undefined);
});

test("profiler guidance reports a missing capture tool or unsupported comparison action",()=>{
	const old={name:"unity_analyze_profiler",source:"editor",schema:{properties:{action:{enum:["spikes","gc","marker"]}}}};
	const blocked=workflowGuidance("frame budget",new Map([[old.name,old]]),enabled);
	assert.ok(blocked && "blockedBy" in blocked);
	assert.deepEqual(blocked.blockedBy.sort(),["unity_analyze_profiler","unity_manage_profiler"]);
	assert.ok(!("steps" in blocked));
});
