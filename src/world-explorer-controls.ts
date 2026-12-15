import { isDeepStrictEqual as same } from "node:util";
import { ScenarioError, scenarioSchema, writeReplay, type Obj, type Scenario } from "./player-scenario.js";
import type { Candidate, State } from "./world-explorer-rules.js";

export type RouteStep<V> = {key:string; before:V; after:V; visiting?:string};
type Step = Scenario["steps"][number];
type Controls<V> = {
	trace:RouteStep<V>[]; baseline:V; comparison:Obj; options:{resetKey:"r";maxActions:number}; radius:number; dir:string;
	input:(key:string)=>Step; press:(params:Obj)=>Promise<void>; checkpoint:(view:V)=>Step; sample:()=>Promise<V>;
};
const sameView = (a:State,b:State) => same(a.a,b.a) && same(a.b,b.b) && same(a.proof,b.proof);
const touches = (v:State,c:Candidate,radius:number) =>
	Math.hypot(...v.a.position.map((p,i)=>p-c.position[i])) <= radius;

// Remove only a complete out-and-back visit. Keep the actual gate attempt,
// including the key used, its origin and every earlier failed attempt.
function omission<V extends State>(trace:RouteStep<V>[],candidate:Candidate,radius:number) {
	const retained:RouteStep<V>[] = [];
	for (let i=0; i<trace.length; i++) {
		if (trace[i].visiting !== candidate.id) {
			retained.push(trace[i]);
			continue;
		}
		const first = i, start = trace[i].before;
		while (i<trace.length && trace[i].visiting === candidate.id) i++;
		while (i<trace.length && !trace[i].visiting) i++;
		const retry = trace[--i];
		if (retry.visiting || !same(start.a,retry.before.a)) return {reason:"visit_did_not_return_to_entry"};
		const others = start.proof!.candidates!.filter(c=>c.id!==candidate.id);
		if (trace.slice(first,i).some(s=>others.some(c=>touches(s.after,c,radius))))
			return {reason:"visit_touches_other_candidate"};
		retained.push(retry);
	}
	if (retained.length === trace.length) return {reason:"unvisited"};
	if (retained.some(s => touches(s.before,candidate,radius) || touches(s.after,candidate,radius)))
		return {reason:"retained_route_touches_candidate"};
	return {retained};
}

function drift(message:string):never {
	throw new ScenarioError("COMPARISON_DRIFT",message+" Comparison is inconclusive. Inspect the player before retrying.");
}

// A retained switch may stay inert when a prerequisite is omitted. Record this
// difference, but never accept a new change at another time or on another object.
function observeChanges(step:RouteStep<State>, before:State, after:State, differences:Obj[], action:number) {
	const previous = before.proof!, actual = after.proof!;
	const expected = step.after.proof!;
	const prior = previous.candidates!, current = actual.candidates!;
	if (!same({...actual.marker,active:previous.marker!.active},previous.marker) ||
		current.some(c => !prior.some(p => p.id === c.id)) ||
		(same(prior,current) !== (previous.candidatesHash === actual.candidatesHash)))
		drift("The marker, candidate list or evidence changed unexpectedly.");
	for (const c of prior) {
		const observed = current.find(x => x.id === c.id);
		const planned = expected.candidates!.find(x => x.id === c.id);
		if (!same(c,observed) && (step.visiting !== c.id || !same(planned,observed)))
			drift("An unexpected interaction changed the scene.");
		if (step.visiting === c.id && !same(planned,observed) && !same(c,planned))
			differences.push({action,path:c.path,observed:"unchanged_on_retained_visit"});
	}
}

export async function compareVisits<V extends State>(controls:Controls<V>) {
	const {trace,baseline,comparison,options,radius,dir,input,press,checkpoint,sample} = controls;
	const rows:Obj[] = [], plans:{row:Obj;route:RouteStep<V>[];full:boolean}[] = [];
	comparison.candidates = rows;
	const finish = trace[trace.length-1];
	if (same(finish.before.a,finish.after.a) || finish.visiting ||
		trace.some((s,i) => !sameView(s.before,i ? trace[i-1].after : baseline) || !same(s.after.b,baseline.b))) {
		comparison.reason = "unstable_route_or_no_entry";
		return;
	}
	for (const candidate of baseline.proof!.candidates!) {
		const row:Obj = {id:candidate.id,path:candidate.path,verdict:"inconclusive"};
		rows.push(row);
		const {retained,reason} = omission(trace,candidate,radius);
		if (!retained) row.reason = reason;
		else plans.push({row,route:retained,full:false});
	}
	if (!plans.length) { comparison.reason = "no_isolated_visits"; return; }
	const full:Obj = {};
	comparison.full = full;
	plans.push({row:full,route:trace,full:true});
	const required = plans.reduce((sum,p)=>sum+1+p.route.length,0);
	comparison.requiredActions = required;
	if (required > options.maxActions) { comparison.reason = "action_limit"; return; }

	let view = finish.after, actions = 0;
	for (const [index,plan] of plans.entries()) {
		const {row,route} = plan;
		const name = plan.full ? "Repeat full route" : "Omit visit "+(index+1);
		const file = "comparison-"+(index+1);
		const steps:Step[] = [checkpoint(view)];
		const differences:Obj[] = [];
		Object.assign(row,{keys:route.map(s=>s.key),differences,baselineRestored:false});
		// Preflight the complete trial, including reset, final confirmation and
		// room for the actor to stay outside the gate on the omitted route.
		const projected = scenarioSchema.parse({name,steps:[...steps,input(options.resetKey),checkpoint(baseline),
			...route.flatMap(s=>[input(s.key),checkpoint(s.after)]),checkpoint(finish.after)]});
		if (Buffer.byteLength(JSON.stringify(projected)) > 64512) { comparison.reason = "replay_limit"; return; }
		async function attempt(key:string) {
			const command = input(key);
			steps.push(command);
			row.attemptPath = await writeReplay(dir,file+"-attempt-"+(actions+1),scenarioSchema.parse({name,steps}));
			if (!sameView(await sample(),view)) drift("The observed scene changed before input.");
			comparison.actions = ++actions;
			await press(command.params!);
			view = await sample();
			steps.push(checkpoint(view));
		}
		await attempt(options.resetKey);
		if (!sameView(view,baseline))
			throw new ScenarioError("RESET_MISMATCH","Reset did not restore the observed baseline including identities and indicators. No further input sent.");
		row.baselineRestored = true;
		for (const s of route) {
			if (!same(view.a,s.before.a) || !same(view.b,s.before.b)) drift("The approach changed.");
			const prior = view;
			await attempt(s.key);
			if (!same(view.b,baseline.b) || (!same(view.a,s.after.a) && !(s === finish && same(view.a,s.before.a))))
				drift("A move left the recorded route.");
			if (plan.full && s !== finish && !sameView(view,s.after)) drift("The full route did not reproduce its evidence.");
			observeChanges(s,prior,view,differences,actions);
			if (s !== finish && view.proof!.marker!.active !== baseline.proof!.marker!.active)
				drift("The outcome appeared before the final gate attempt.");
		}
		const confirmation = await sample();
		if (!sameView(view,confirmation)) drift("The final observation did not remain stable.");
		steps.push(checkpoint(confirmation));
		const entered = same(view.a,finish.after.a);
		const outcome = same(view.proof!.marker,finish.after.proof!.marker);
		Object.assign(row,{entered,outcome,outcomeSamples:2,marker:view.proof!.marker,entryKey:finish.key,
			from:finish.before.a.position,to:view.a.position,
			scenarioPath:await writeReplay(dir,file,scenarioSchema.parse({name,steps}))});
	}
	// Withhold all verdicts unless the original success is independently
	// reproduced after the omission runs, with the original interaction states.
	if (!sameView(view,finish.after)) { comparison.reason = "full_route_not_reproduced"; return; }
	for (const {row,full} of plans) {
		if (full) continue;
		if (row.outcome && !row.entered) row.reason = "outcome_without_comparable_entry";
		else row.verdict = row.outcome ? "optional_on_tested_route" : "required_on_tested_route";
	}
	const resolved = rows.filter(row=>row.verdict!=="inconclusive").length;
	comparison.status = resolved === rows.length ? "complete" : resolved ? "partial" : "inconclusive";
}
