import "./test-temp.js";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFile, writeFile } from "node:fs/promises";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { runGameExplorer } from "./game-explorer.js";
import { runScenario, type Obj, type PlayerDeps } from "./player-scenario.js";

const target = {pid:23,processStartedAt:"probe"};
const route = {actor:"/Courier",destination:"/NorthGate",keys:["w","d"],radius:0.2};
function probe() {
	let x=0, reads=0;
	const keys:string[]=[];
	const settings = {paused:false, complete:true, actorCount:1, changeId:false, errors:false,guardedKeys:true,queued:false};
	const commands=["player_world","player_input","player_logs"].map(name=>({name,builtin:true,readOnly:name!=="player_input"}));
	const deps:PlayerDeps={
		scan:()=>[{...target,port:4523,token:"fixture"}], hello:async()=>({commands}),
		call:async({command,params})=>{
			if(command==="player_logs")return {result:{logs:settings.errors && keys.length?[{seq:1}]:[]}};
			if(command==="player_world"){
				const row=(id:string,path:string,pos:number)=>({id,path,position:[pos,0,0],scene:"Lab"});
				reads++;
				return {result:{...settings,actor:row(settings.changeId&&reads>1?"3":"1",route.actor,x),
					destination:row("2",route.destination,3),destinationCount:1,distance:Math.abs(3-x)}};
			}
			assert.equal(command,"player_input");
			assert.equal(params?.action,"key_press");
			assert.equal(params?.requireIdle,true);
			keys.push(String(params?.key));
			if(params?.key==="d")x++;
			return {result:{ok:true,outcome:settings.queued?"queued":"observed",action:"key_press",idleAtStart:true,eventsQueued:2,
				checks:[{check:"pressed",observed:true},{check:"released",observed:true}]}};
		}
	};
	return {keys,settings,commands,deps,reset(){x=0;},run:(args:Obj={})=>
		runGameExplorer({...target,settleMs:0,...args},testTempDir,undefined,deps)};
}

test("adapter-free survey never moves and movement requires a scoped explicit allowlist",async()=>{
	const {run,keys}=probe();
	assert.equal((await run()).reason,"survey");
	assert.equal((await run({world:{}})).reason,"survey");
	for(const world of [{keys:["a"]},{...route,keys:["escape"]},{...route,keys:["a","a"]}])
		assert.equal((await run({world})).success,false);
	assert.equal((await run({world:route,allowedActions:["run"]})).success,false);
	assert.deepEqual(keys,[]);
});
test("world learns displacement, stops at radius and emits a checked replay",async()=>{
	const {run,keys,deps,reset}=probe();
	const result=await run({world:route});
	assert.equal(result.reason,"within_radius",JSON.stringify(result));
	assert.deepEqual(keys,["w","d","d","d"]);
	reset();
	const scenario=JSON.parse(await readFile(String(result.scenarioPath),"utf8"));
	const played=await runScenario({...target,scenario},testTempDir,false,undefined,deps);
	assert.equal(played.success,true,JSON.stringify(played));
	assert.equal(keys.length,8);
});
test("world refuses incomplete, ambiguous or replaced actors and stops on new game errors",async()=>{
	for(const set of [{paused:true},{complete:false},{actorCount:2},{changeId:true},{errors:true},{queued:true},{guardedKeys:false}]){
		const {settings,run,keys}=probe();
		Object.assign(settings,set);
		const r=await run({world:route});
		assert.equal(r.success,false,JSON.stringify(r));
		assert.equal(keys.length,set.errors||set.queued?1:0);
	}
});
test("world makes no claim of success at a local minimum or after its action budget",async()=>{
	const {run,keys}=probe();
	assert.equal((await run({world:{...route,keys:["w"]}})).reason,"no_progress");
	const end=await run({world:route,maxActions:1});
	assert.equal(end.reason,"action_limit");
	assert.equal(end.reached,false);
	assert.deepEqual(keys,["w","w"]);
});

// No coordinates, object paths, custom commands or steering hints reach the planner.
// The upper branch is a dead end. The direct path to the exit is blocked at x=2.
function maze() {
	let x=0, z=0;
	const pressed:string[]=[];
	const cells = new Set(["0,0","1,0","1,1","1,-1","2,-1","3,-1","3,0","4,0"]);
	const deltas:Record<string,number[]> = {w:[0,1],a:[-1,0],s:[0,-1],d:[1,0]};
	const settings = {ambiguous:false, missingEvidence:false, goalId:"exit", replaceAfterMove:false, moving:false};
	const commands=["player_world","player_input","player_logs"].map(name=>({name,builtin:true,readOnly:name!=="player_input"}));
	const deps:PlayerDeps={
		scan:()=>[{...target,port:4523,token:"fixture"}], hello:async()=>({commands}),
		call:async({command,params})=>{
			if (command==="player_logs") return {result:{logs:[]}};
			if (command==="player_world") {
				assert.equal(params?.destination,undefined);
				assert.equal(params?.actor,undefined);
				const goal=params?.seek==="goal";
				const gx=goal ? 4 : 1, gz=goal ? (settings.moving && pressed.length ? 1 : 0) : 1;
				return {result:{seek:params?.seek,complete:true,guardedKeys:true,paused:false,
					actorCount:1,destinationCount:settings.ambiguous && goal ? 2 : 1,
					actor:{id:"actor",scene:"Test",path:"/Courier",position:[x,0,z],role:"actor",evidence:"Player tag"},
					destination:{id:goal ? settings.goalId : "gem",scene:"Test",path:goal ? "/Exit" : "/Gem",
						role:goal ? "potentialGoal" : "potentialPickup",evidence:settings.missingEvidence ? undefined : "object name",
						position:[gx,0,gz]},distance:Math.hypot(gx-x,gz-z)}};
			}
			assert.equal(command,"player_input");
			assert.equal(params?.requireIdle,true);
			const key=String(params?.key);
			const [dx,dz]=deltas[key];
			if (cells.has([x+dx,z+dz].join(","))) { x+=dx; z+=dz; }
			pressed.push(key);
			if (settings.replaceAfterMove) settings.goalId="replacement";
			return {result:{ok:true,outcome:"observed",action:"key_press",idleAtStart:true,eventsQueued:2,
				checks:[{check:"pressed",observed:true},{check:"released",observed:true}]}};
		}
	};
	return {settings,pressed,reset(){x=z=0;pressed.length=0;},
		run:(changes:Obj={})=>runGameExplorer({...target,maxActions:26,settleMs:0,world:{
			auto:true,keys:["d","w","s","a"],radius:0.25,...changes}},testTempDir,undefined,deps),
		replay:(scenarioPath:unknown)=>runScenario({...target,scenarioPath},testTempDir,false,undefined,deps)};
}

test("automatic selection navigates a blocked route and backtracks out of a dead end",async()=>{
	const {run,pressed,reset,replay}=maze();
	assert.equal((await run({keys:undefined})).reason,"survey");
	assert.deepEqual(pressed,[]);
	const result=await run();
	assert.equal(result.reached,true,JSON.stringify(result));
	assert.ok(Number(result.detours)>0 && Number(result.backtracks)>0 && Number(result.blocked)>0);
	const actual=pressed.slice();
	reset();
	const played=await replay(result.scenarioPath);
	assert.equal(played.success,true,JSON.stringify(played));
	assert.deepEqual(pressed,actual);
});

test("automatic objectives require unique evidence before input and retain their identity throughout",async()=>{
	for(const change of [{ambiguous:true},{missingEvidence:true},{replaceAfterMove:true},{moving:true}]) {
		const {settings,run,pressed}=maze();
		Object.assign(settings,change);
		const result=await run({objectives:settings.ambiguous ? ["pickup","goal"] : ["goal"]});
		assert.equal(result.success,false,JSON.stringify(result));
		assert.equal(pressed.length,settings.replaceAfterMove || settings.moving ? 1 : 0);
	}
	const {run,pressed}=maze();
	for (const change of [{destination:"/Exit"},{objectives:["goal","goal"]},{auto:false},{keys:["d","d"]}])
		assert.equal((await run(change)).success,false);
	assert.equal((await run({keys:["d"]})).reason,"no_progress");
	assert.deepEqual(pressed,["d","d"]);
});

test("pickup then goal replay checks even the final objective identity before its first press",async()=>{
	const {settings,run,pressed,reset,replay}=maze();
	const result=await run({objectives:["pickup","goal"]});
	assert.equal(result.reached,true,JSON.stringify(result));
	assert.deepEqual((result.objectives as Obj[]).map(o=>[o.objective,o.reached]),[["pickup",true],["goal",true]]);
	reset();
	assert.equal((await replay(result.scenarioPath)).success,true);
	reset();
	settings.goalId="replaced";
	assert.equal((await replay(result.scenarioPath)).success,false);
	assert.deepEqual(pressed,[]);
});

// The lock and inventory are deliberately absent from every survey. A key
// disappears on contact, or a switch shows a light without changing identity.
function puzzle() {
	let x=0, z=0, enabled=false, solved=false, reads=0;
	const pressed:string[]=[];
	const controls:Record<string,number[]> = {w:[0,1],a:[-1,0],s:[0,-1],d:[1,0]};
	const options = {isSwitch:false, lockBlocks:true, neverSolve:false, alreadySolved:false, openRow:false,
		ambiguous:false, markerMissing:false, vanishEarly:false, replaceMarker:false, replaceCandidate:false,
		preInputChange:false, noCandidate:false, keepVisible:false, invert:false, immediate:false, transient:false};
	const commands=["player_world","player_input","player_logs"].map(name=>({name,builtin:true,readOnly:name!=="player_input"}));
	const deps:PlayerDeps={
		scan:()=>[{...target,port:4523,token:"fixture"}], hello:async()=>({commands}),
		call:async({command,params})=>{
			if (command==="player_logs") return {result:{logs:[]}};
			if (command==="player_world") {
				assert.equal(params?.verify,"/HUD/Resolved");
				assert.equal(params?.seek,"goal");
				assert.equal(params?.destination,undefined);
				const active=solved || options.alreadySolved || (options.preInputChange && reads===1);
				if (options.transient) solved=false;
				reads++;
				const marker=options.markerMissing ? null : {id:options.replaceMarker && pressed.length ? "changed":"m",
					path:"/HUD/Resolved",scene:"Maze",active:options.invert ? !active : active};
				const candidate=options.noCandidate || (options.vanishEarly && pressed.length) ||
					(enabled && !options.isSwitch && !options.keepVisible) ? null : {
					id:options.replaceCandidate && pressed.length ? "changed":"c",scene:"Maze",position:[1,0,1],
					path:options.isSwitch ? "/WestSwitch" : "/CopperKey",role:options.isSwitch ? "potentialSwitch" : "potentialPickup",
					evidence:options.isSwitch ? "switch name: Switch" : "pickup name: Key",
					activeChildren:options.isSwitch && enabled ? 1 : 0};
				return {result:{complete:true,guardedKeys:true,paused:false,seek:"goal",actorCount:1,destinationCount:1,
					actor:{id:"a",scene:"Maze",path:"/Courier",position:[x,0,z],role:"actor",evidence:"Player tag"},
					destination:{id:"b",scene:"Maze",path:"/Gate",position:[3,0,0],role:"potentialGoal",evidence:"goal name: Gate"},
					distance:Math.hypot(x-3,z),verification:{marker,markerCount:marker ? 1 : 0,candidate,
						candidateCount:options.ambiguous ? 2 : candidate ? 1 : 0}}};
			}
			assert.equal(command,"player_input");
			assert.equal(params?.requireIdle,true);
			const key=String(params?.key), [dx,dz]=controls[key];
			const i=x+dx, j=z+dz;
			if (i===1 && j===1) { enabled=true; x=i; z=j; }
			else if (options.openRow && j===1 && i>=0 && i<=3) { x=i; z=j; }
			else if (j===0 && i>=0 && i<=3 && (i!==3 || enabled || !options.lockBlocks)) { x=i; z=j; }
			if ((x===3 && z===0 && enabled && !options.neverSolve) || options.immediate) solved=true;
			pressed.push(key);
			return {result:{ok:true,outcome:"observed",action:"key_press",idleAtStart:true,eventsQueued:2,
				checks:[{check:"pressed",observed:true},{check:"released",observed:true}]}};
		}
	};
	return {options,pressed,reset(){x=z=reads=0;enabled=solved=false;pressed.length=0;},
		run:(changes:Obj={},maxActions=24)=>runGameExplorer({...target,maxActions,settleMs:0,world:{
			auto:true,keys:["d","w","s","a"],radius:0.25,verify:{path:"/HUD/Resolved",active:!options.invert},...changes}},
			testTempDir,undefined,deps),
		replay:(scenarioPath:unknown)=>runScenario({...target,scenarioPath},testTempDir,false,undefined,deps)};
}

test("unknown prerequisite: compare a blocked entry and a retry after a candidate disappears",async()=>{
	const {run,pressed,reset,replay,options}=puzzle();
	assert.equal((await run({keys:undefined})).reason,"survey");
	assert.equal(pressed.length,0);
	const result=await run();
	assert.equal(result.reason,"outcome_verified",JSON.stringify(result));
	const verification=result.verification as Obj;
	assert.equal(verification.verified,true);
	assert.equal(verification.outcomeSamples,2);
	assert.equal(verification.causalProof,false);
	assert.equal((verification.hypothesis as Obj).confidence,"paired_observation");
	assert.deepEqual((verification.events as Obj[]).map(e=>e.kind),["baseline","predicted_entry_blocked",
		"investigate_candidate","candidate_disappeared","candidate_visit","retry_goal","outcome_transition"]);
	assert.deepEqual(pressed.slice(0,3),["d","d","d"]);
	const actual=pressed.slice();
	reset();
	const playback=await replay(result.scenarioPath);
	assert.equal(playback.success,true,JSON.stringify(playback));
	assert.deepEqual(pressed,actual);
	reset();
	options.keepVisible=true;
	assert.equal((await replay(result.scenarioPath)).success,false);
	assert.deepEqual(pressed,actual.slice(0,actual.indexOf("w")+1));
	reset();
	options.keepVisible=false;
	options.neverSolve=true;
	assert.equal((await replay(result.scenarioPath)).success,false);
});

test("a missing outcome on contact can justify testing a switch, including an active-to-inactive signal",async()=>{
	const {run,options}=puzzle();
	Object.assign(options,{lockBlocks:false,isSwitch:true,invert:true});
	const result=await run();
	assert.equal(result.reason,"outcome_verified",JSON.stringify(result));
	const verification=result.verification as Obj;
	const kinds=(verification.events as Obj[]).map(e=>e.kind);
	assert.ok(kinds.includes("goal_without_outcome"));
	assert.ok(kinds.includes("active_children_changed"));
	assert.equal((verification.observed as Obj).active,false);
});

test("the return trip breaks a tie in favor of a comparable goal entry",async()=>{
	const {run,options,pressed}=puzzle();
	Object.assign(options,{lockBlocks:false,openRow:true});
	const result=await run({},9);
	assert.equal(result.reason,"outcome_verified",JSON.stringify(result));
	assert.equal(pressed.length,9);
	assert.deepEqual(pressed.slice(-2),["s","d"]);
	const hypothesis=(result.verification as Obj).hypothesis as Obj;
	assert.equal(hypothesis.sameApproach,true);
	assert.equal(hypothesis.confidence,"paired_observation");
});

test("a successful retry without a visible candidate change remains a weak association",async()=>{
	const {run,options}=puzzle();
	options.keepVisible=true;
	const result=await run();
	assert.equal(result.reason,"outcome_verified",JSON.stringify(result));
	const verification=result.verification as Obj;
	assert.equal((verification.hypothesis as Obj).confidence,"weak_association");
	assert.equal(verification.causalProof,false);
	assert.equal((verification.events as Obj[]).find(e=>e.kind==="candidate_visit")?.changeObserved,false);
});

test("absence of success evidence is never promoted to success by proximity, disappearance or repetition",async()=>{
	for(const change of [{neverSolve:true},{neverSolve:true,noCandidate:true},{alreadySolved:true}]) {
		const {run,options,pressed}=puzzle();
		Object.assign(options,change,{lockBlocks:false});
		const result=await run();
		assert.equal(result.reason,change.alreadySolved ? "outcome_already_present" : "outcome_unverified",JSON.stringify(result));
		assert.equal(result.reached,false);
		assert.equal((result.verification as Obj).verified,false);
		if(change.alreadySolved) assert.deepEqual(pressed,[]);
	}
	const {run,options}=puzzle();
	options.immediate=true;
	const early=await run();
	assert.equal(early.reason,"outcome_verified");
	assert.equal((early.verification as Obj).hypothesis,undefined);
	assert.equal((early.objectives as Obj[])[0].reached,false);
	const transient=puzzle();
	Object.assign(transient.options,{immediate:true,transient:true});
	const result=await transient.run();
	assert.equal(result.code,"WORLD_CHANGED");
	assert.equal((result.verification as Obj).verified,false);
	assert.equal(transient.pressed.length,1);
});

test("unexplained changes, missing markers, bad permissions and ambiguous evidence stop a trial",async()=>{
	for (const change of [{ambiguous:true},{markerMissing:true},{preInputChange:true},{vanishEarly:true},
		{replaceMarker:true},{replaceCandidate:true}]) {
		const {run,options,pressed}=puzzle();
		Object.assign(options,change);
		const result=await run();
		assert.equal(result.success,false,JSON.stringify(result));
		assert.equal(pressed.length,change.vanishEarly || change.replaceMarker || change.replaceCandidate ? 1 : 0);
	}
	const {run,pressed}=puzzle();
	for (const change of [{keys:["space"]},{objectives:["goal"]},{verify:{path:"/HUD/Resolved"}},
		{verify:{path:"/HUD/Resolved",active:true,invoke:"complete"}}])
		assert.equal((await run(change)).success,false);
	assert.equal(pressed.length,0);
	assert.equal((await run({},4)).reason,"action_limit");
	assert.equal(pressed.length,4);
});

// The nearer switch ignores visits until the key is gone. It swaps two lamps,
// so counting active children cannot distinguish a successful visit.
function chain() {
	let x=0,z=0,keyGone=false,lit=false,solved=false,reads=0,resets=0;
	const pressed:string[]=[];
	const options={old:false,overlap:false,unrelated:false,replace:false,unchanged:false,never:false,
		flicker:false,stale:false,third:false,preInput:false,long:false,four:false,swapMissing:false,
		optional:false,badReset:false,newId:false,unconfirmed:false,failRepeat:false,drift:false,transient:false,
		session:"",build:"a".repeat(32),wall:false,scene:"Maze",substitute:false,swapAfter:false,changedKeys:false};
	const hash=(x:unknown)=>createHash("sha256").update(JSON.stringify(x)).digest("hex");
	const commands=["player_world","player_input","player_logs"].map(name=>({name,builtin:true,readOnly:name!=="player_input"}));
	const controls:Record<string,number[]>={d:[1,0],a:[-1,0],s:[0,-1],w:[0,1]};
	const deps:PlayerDeps={
		scan:()=>[{...target,port:4523,token:"fixture"}], hello:async()=>({commands}),
		call:async({command,params})=>{
			if (command==="player_logs") return {result:{logs:[]}};
			if (command==="player_world") {
				const active=solved;
				if(options.flicker || (options.transient && resets)) solved=false;
				const drift=options.preInput && ++reads===2;
				const {session,scene}=options;
				const lamp={path:"/Switch",id:options.replace && pressed.length ? "replacement":session+"s",scene,
					role:"potentialSwitch",evidence:"switch name: Switch",position:[2,0,1],activeChildren:1,
					...(params?.memory ? {shape:hash("switch"),indicators:hash(lit)} : {}),
					childrenHash:hash([session,"blue","green"]),activeHash:hash([session,(lit && !options.swapMissing) || drift ? "green":"blue"])};
				const key={path:"/Key",id:options.newId && resets ? "clone":session+"k",scene,role:"potentialPickup",evidence:"pickup name: Key",
					...(params?.memory ? {shape:hash("key"),indicators:hash([])} : {}),
					position:options.overlap ? lamp.position:[1,0,-1],activeChildren:0,childrenHash:hash([]),activeHash:hash([])};
				const candidates=[...(keyGone ? [] : [key]),lamp,
					...(options.third || options.four ? [{...key,id:"z",path:"/TokenKey",position:[-3,0,0]}] : []),
					...(options.four ? [{...lamp,id:"u",path:"/UnusedSwitch",position:[-4,0,0],activeHash:hash(["blue"])}] : [])];
				const prefix=options.long ? "界".repeat(368) : "";
				const verification={markerCount:1,marker:{path:"/"+prefix+"HUD/Resolved",scene,id:session+"m",active,
					...(params?.memory ? {shape:hash(options.substitute || (options.swapAfter && pressed.length) ? "new":"marker")} : {})},
					...(params?.memory ? {buildGuid:options.build} : {}),
					candidateCount:candidates.length,candidate:candidates.length===1 ? candidates[0] : null,
					...(params?.multi && !options.old ? {candidates,candidatesHash:hash(options.stale ? [] : candidates)} : {})};
				return {result:{complete:true,guardedKeys:true,paused:false,seek:"goal",actorCount:1,destinationCount:1,
					actor:{id:session+"a",scene,path:"/"+prefix+"Courier",position:[x,0,z],role:"actor",evidence:"Player tag",
						...(params?.memory ? {shape:hash("actor")} : {})},
					destination:{id:session+"b",scene,path:"/"+prefix+"Gate",position:[3,0,0],role:"potentialGoal",evidence:"goal name: Gate",
						...(params?.memory ? {shape:hash("gate")} : {})},
					distance:Math.hypot(x-3,z),verification}};
			}
			assert.equal(command,"player_input");
			assert.equal(params?.requireIdle,true);
			const key=String(params?.key);
			pressed.push(key);
			if (key==="r") {
				resets++;
				x=z=0;
				lit=options.badReset;
				keyGone=solved=false;
				if (options.unconfirmed) return {result:{ok:true,outcome:"queued"}};
			} else {
				const [dx,dz]=controls[options.changedKeys && key==="d" ? "w" : key],i=x+dx,j=z+dz;
				const blocked=options.wall && x===0 && z===0 && key==="d";
				if (!blocked && ((i>=0 && i<=2 && Math.abs(j)<=1) || (i===3 && j===0 && (lit || options.optional) && keyGone))) { x=i; z=j; }
				if (x===1 && z===-1 && !options.unchanged) keyGone=true;
				if ((x===2 && z===1 && (keyGone || options.four || options.optional)) || options.unrelated) lit=true;
				if (x===3 && !options.never && !(options.failRepeat && resets===3)) solved=true;
				if (options.drift && resets) lit=true;
			}
			return {result:{ok:true,outcome:"observed",action:"key_press",idleAtStart:true,eventsQueued:2,
				checks:[{check:"pressed",observed:true},{check:"released",observed:true}]}};
		}
	};
	return {options,pressed,reset(){x=z=reads=resets=0;keyGone=lit=solved=false;pressed.length=0;},
		run:(maxCandidates:number|undefined=2,changes:Obj={})=>runGameExplorer({...target,maxActions:30,settleMs:0,world:{
			auto:true,keys:["d","w","s","a"],radius:0.25,verify:{path:"/HUD/Resolved",active:true,maxCandidates},...changes}},
			testTempDir,undefined,deps),
		replay:(scenarioPath:unknown)=>runScenario({...target,scenarioPath},testTempDir,false,undefined,deps)};
}

test("retries the goal between trials, defers an unchanged switch and replays the ordered evidence",async()=>{
	const {run,pressed,options,reset,replay}=chain();
	assert.equal((await run(2,{keys:undefined})).reason,"survey");
	assert.equal(pressed.length,0);
	const result=await run();
	assert.equal(result.reason,"outcome_verified",JSON.stringify(result));
	const proof=result.verification as Obj, history=proof.hypotheses as Obj[];
	assert.deepEqual(history.map(h=>[h.candidate,h.revisit,h.changeObserved,h.status]),[
		["/Switch",false,false,"retry_without_outcome"],["/Key",false,true,"retry_without_outcome"],
		["/Switch",true,true,"outcome_on_retry"]]);
	assert.equal(history[2].confidence,"paired_observation");
	assert.deepEqual(history[2].afterChanges,["k"]);
	assert.equal(proof.causalProof,false);
	assert.equal(proof.outcomeSamples,2);
	assert.equal((proof.events as Obj[]).filter(e=>e.kind==="predicted_entry_blocked").length,3);
	const actual=pressed.slice();
	reset();
	const playback=await replay(result.scenarioPath);
	assert.equal(playback.success,true,JSON.stringify(playback));
	assert.deepEqual(pressed,actual);
	reset();
	options.unchanged=true;
	assert.equal((await replay(result.scenarioPath)).success,false);
	assert.ok(pressed.length>0 && pressed.length<actual.length);
});

test("multi-trial rejects incomplete, ambiguous or stale evidence and stops before another input",async()=>{
	for(const change of [{old:true},{overlap:true},{third:true},{preInput:true},{replace:true},{unrelated:true},{stale:true}]) {
		const {run,pressed,options}=chain();
		Object.assign(options,change);
		const result=await run();
		assert.equal(result.success,false,JSON.stringify(result));
		if(change.stale) assert.equal((result.verification as Obj).verified,false);
		else assert.equal(pressed.length,change.replace || change.unrelated ? 1 : 0);
	}
	const {run,pressed}=chain();
	for (const n of [0,1,1.5,5]) assert.equal((await run(n)).success,false);
	assert.equal((await run(2,{keys:["space"]})).success,false);
	assert.equal(pressed.length,0);
});

test("four candidates allow two useful changes, then stop without visiting unrelated objects",async()=>{
	const {run,pressed,options,reset,replay}=chain();
	options.four=true;
	const result=await run(4);
	assert.equal(result.reason,"outcome_verified",JSON.stringify(result));
	const proof=result.verification as Obj;
	assert.deepEqual((proof.hypotheses as Obj[]).map(h=>[h.id,h.changeObserved]),[["s",true],["k",true]]);
	assert.equal((proof.initial as Obj).candidateCount,4);
	reset();
	options.swapMissing=true;
	assert.equal((await replay(result.scenarioPath)).success,false);
	assert.deepEqual(pressed,["d","d","d","w"]);
});

test("no speculative loops or false outcome on unchanged, absent or fleeting evidence",async()=>{
	for (const change of [{unchanged:true},{never:true},{flicker:true}]) {
		const {run,options}=chain();
		Object.assign(options,change);
		const result=await run();
		if(change.flicker) assert.equal(result.code,"WORLD_CHANGED");
		else assert.equal(result.reason,"outcome_unverified",JSON.stringify(result));
		const proof=result.verification as Obj;
		assert.equal(proof.verified,false);
		assert.equal((proof.hypotheses as Obj[]).length,change.unchanged ? 2 : 3);
	}
});

test("long UTF-8 paths stop before an unrecordable press and leave a replayable prefix",async()=>{
	const {run,pressed,options,reset,replay}=chain();
	options.long=true;
	const result=await run(2,{verify:{path:"/"+"界".repeat(368)+"HUD/Resolved",active:true,maxCandidates:2}});
	assert.equal(result.reason,"replay_limit",JSON.stringify(result));
	assert.equal(result.reached,false);
	const actual=pressed.slice();
	assert.ok(actual.length>0);
	assert.ok((await readFile(String(result.scenarioPath))).length<=65536);
	reset();
	assert.equal((await replay(result.scenarioPath)).success,true);
	assert.deepEqual(pressed,actual);
});

const controls = (compare:Obj={resetKey:"r",maxActions:90}) =>
	({verify:{path:"/HUD/Resolved",active:true,maxCandidates:2,compare}});

test("controlled omissions preserve every gate attempt, restore the baseline and reproduce discovery last",async()=>{
	for(const optional of [false,true]) {
		const {run,pressed,options,replay}=chain();
		options.optional=optional;
		const result=await run(2,controls());
		const comparison=result.comparison as Obj;
		assert.equal(comparison.status,"complete",JSON.stringify(result));
		assert.equal(comparison.causalProof,false);
		assert.equal(comparison.actions,comparison.requiredActions);
		assert.equal(result.actions,pressed.length);
		const [key,lamp]=comparison.candidates as Obj[], full=comparison.full as Obj;
		assert.equal(key.path,"/Key");
		assert.equal(key.verdict,"required_on_tested_route");
		assert.equal(lamp.verdict,optional ? "optional_on_tested_route" : "required_on_tested_route");
		assert.equal((key.differences as Obj[]).length,optional ? 0 : 1);
		assert.equal(full.outcome,true);
		const routes=pressed.join("").split("r");
		assert.equal(routes[0],routes[3]);
		assert.equal(routes[1],optional ? "dddwsdd" : "dddwsddwsd");
		assert.equal(routes[2],optional ? "ddddsadwd" : "ddddsadwdd");
		for(const row of [key,lamp,full]) {
			assert.equal(row.outcomeSamples,2);
			assert.equal(row.baselineRestored,true);
			assert.equal(row.entryKey,"d");
			assert.deepEqual(row.from,[2,0,0]);
			const playback=await replay(row.scenarioPath);
			assert.equal(playback.success,true,JSON.stringify(playback));
		}
	}
});

test("comparison requires explicit reset authority, movement keys, a discovery win and sufficient extra budget",async()=>{
	const {run,pressed,options,reset}=chain();
	for(const compare of [{},{resetKey:"q",maxActions:90},{maxActions:90},{resetKey:"r"},{resetKey:"r",maxActions:156}])
		assert.equal((await run(2,controls(compare))).success,false);
	assert.equal((await run(2,{...controls(),keys:undefined})).reason,"survey");
	assert.equal(pressed.length,0);
	const low=await run(2,controls({resetKey:"r",maxActions:1}));
	assert.equal((low.comparison as Obj).reason,"action_limit");
	assert.ok(!pressed.includes("r"));
	reset();
	options.never=true;
	const negative=await run(2,controls());
	assert.equal((negative.comparison as Obj).reason,"no_verified_goal_entry");
	assert.ok(!pressed.includes("r"));
});

test("reset drift, uncertain input and unstable controls cannot certify an omission",async()=>{
	for(const change of [{badReset:true},{newId:true},{unconfirmed:true},{drift:true},{failRepeat:true},{transient:true,optional:true}]) {
		const {run,pressed,options}=chain();
		Object.assign(options,change);
		const result=await run(2,controls());
		const comparison=result.comparison as Obj;
		assert.equal(comparison.status,"inconclusive",JSON.stringify(result));
		assert.ok((comparison.candidates as Obj[]).every(row=>row.verdict==="inconclusive"));
		if(change.failRepeat) assert.equal(comparison.reason,"full_route_not_reproduced");
		else if(change.transient || change.drift) assert.equal(result.code,"COMPARISON_DRIFT");
		else {
			assert.equal(result.code,change.unconfirmed ? "INPUT_UNCONFIRMED" : "RESET_MISMATCH");
			assert.deepEqual(pressed.slice(pressed.indexOf("r")),["r"]);
		}
	}
});

test("world memory rebinds fresh identities, improves trial order and learns a moved wall",async()=>{
	const first=chain();
	first.options.session="private-session-1";
	const discovery=await first.run(2,{memory:true});
	assert.equal(discovery.reason,"outcome_verified",JSON.stringify(discovery));
	const json=await readFile(String(discovery.memoryPath),"utf8");
	assert.doesNotMatch(json,/private-session|fixture|"(id|token|keys|resetKey|allowedActions|processStartedAt|pid|childrenHash|activeHash|candidatesHash)"/);
	const prior=JSON.parse(json);
	assert.equal(prior.outcome.verified,true);
	assert.equal(prior.effects.length,4);
	assert.ok(prior.edges.some((e:Obj)=>e.blocked));
	const next=chain();
	next.options.session="private-session-2";
	assert.equal((await next.replay(discovery.scenarioPath)).success,false);
	assert.equal(next.pressed.length,0);
	const warm=await next.run(2,{memory:{path:discovery.memoryPath}});
	assert.equal(warm.reason,"outcome_verified",JSON.stringify(warm));
	assert.ok(Number(warm.actions)<Number(discovery.actions));
	assert.deepEqual((warm.memory as Obj).preference,["/Key","/Switch"]);
	assert.equal(((warm.memory as Obj).confirmedEffects as string[]).length,4);
	const moved=chain();
	Object.assign(moved.options,{session:"private-session-3",wall:true});
	const result=await moved.run(2,{memory:{path:warm.memoryPath}});
	assert.equal(result.reason,"outcome_verified",JSON.stringify(result));
	assert.equal((result.verification as Obj).outcomeSamples,2);
	assert.deepEqual(moved.pressed.slice(0,2),["d","w"]);
	assert.ok(((result.memory as Obj).conflicts as Obj[]).some(e=>e.kind==="edge" && e.key==="d"));
	const updated=JSON.parse(await readFile(String(result.memoryPath),"utf8"));
	const atOrigin=updated.edges.filter((e:Obj)=>e.key==="d" && String(e.from)==="0,0,0");
	assert.equal(atOrigin.length,1);
	assert.equal(atOrigin[0].blocked,true);
	const fourth=chain();
	fourth.options.wall=true;
	assert.equal((await fourth.run(2,{memory:{path:result.memoryPath}})).reason,"outcome_verified");
	assert.notEqual(fourth.pressed[0],"d");
});

test("world memory rejects scope drift and invalid permissions before input and detects live conflicts",async()=>{
	const original=await chain().run(2,{memory:true});
	const memory={path:original.memoryPath};
	for (const change of [{scene:"Elsewhere"},{substitute:true},{build:"b".repeat(32)},{build:""},{old:true}]) {
		const fixture=chain();
		Object.assign(fixture.options,change);
		assert.equal((await fixture.run(2,{memory})).success,false);
		assert.equal(fixture.pressed.length,0);
	}
	const fixture=chain();
	for (const change of [{keys:["d"]},{holdFrames:12},{radius:0.1},{verify:undefined}])
		assert.equal((await fixture.run(2,{memory,...change})).success,false);
	assert.equal((await fixture.run(2,{memory,keys:undefined})).reason,"survey");
	const tampered=JSON.parse(await readFile(String(memory.path),"utf8"));
	tampered.effects[0].key="r";
	const invalid=String(memory.path)+".invalid.json";
	await writeFile(invalid,JSON.stringify(tampered),{flag:"wx"});
	assert.equal((await fixture.run(2,{memory:{path:invalid}})).code,"INVALID_MEMORY");
	assert.equal(fixture.pressed.length,0);
	fixture.options.swapAfter=true;
	assert.equal((await fixture.run(2,{memory})).code,"WORLD_CHANGED");
	assert.equal(fixture.pressed.length,1);
	const changed=chain();
	changed.options.changedKeys=true;
	const drift=await changed.run(2,{memory});
	assert.ok(((drift.memory as Obj).conflicts as Obj[]).some(e=>e.kind==="effect" && e.key==="d"));
	assert.equal((drift.verification as Obj).verified,false);
});
