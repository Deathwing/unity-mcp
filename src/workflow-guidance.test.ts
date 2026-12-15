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
