import { isDeepStrictEqual } from "node:util";
import { z } from "zod";
import { point, PrerequisiteTrial, verification, verifyOptions, worldPath as path, type TrialMove } from "./world-explorer-rules.js";
import { compareVisits, type RouteStep } from "./world-explorer-controls.js";
import { memoryOptions, movementKey, WorldMemory } from "./world-explorer-memory.js";
import { artifactsDirectory } from "./player-journey-visual.js";
import {
	asFailure, isObject, pause, remaining, scenarioSchema, ScenarioError, writeReplay,
	type connectPlayer, type Obj, type Scenario,
} from "./player-scenario.js";

export const worldOptions = z.strictObject({
	scene: z.string().trim().min(1).max(160).optional(),
	actor: path.optional(),
	destination: path.optional(),
	auto: z.boolean().optional(),
	verify: verifyOptions.optional(),
	memory: memoryOptions.optional(),
	objectives: z.array(z.enum(["goal","pickup"])).min(1).max(2).optional(),
	keys: z.array(movementKey).min(1).max(8).optional(),
	radius: z.number().positive().max(100).optional(),
	holdFrames: z.int().min(1).max(24).optional(),
});
const item = z.object({ id: z.string().min(1), scene: z.string().max(160), path, position: point,
	role:z.string().optional(), evidence:z.string().optional(),shape:z.string().optional() });
const status = z.object({
	complete: z.boolean(), actorCount: z.int().nonnegative(), destinationCount: z.int().nonnegative(),
	actor: item.nullable(), destination: item.nullable(), paused: z.boolean(), guardedKeys:z.boolean().optional(),
	seek:z.enum(["goal","pickup"]).optional(),
	verification:verification.optional(),
});
type Vector = z.infer<typeof point>;
const minus = (a: Vector,b: Vector): Vector => [a[0]-b[0], a[1]-b[1], a[2]-b[2]];
const plus = (a: Vector,b: Vector): Vector => [a[0]+b[0], a[1]+b[1], a[2]+b[2]];
const length = (v: Vector) => Math.hypot(...v);

const reverse:Record<string,string> = {w:"s",s:"w",a:"d",d:"a",upArrow:"downArrow",downArrow:"upArrow",
	leftArrow:"rightArrow",rightArrow:"leftArrow"};
type Place = { position:Vector; edges:Map<string,Place> };
type Choice = { key:z.infer<typeof movementKey>; strategy:"probe"|"approach"|"detour"|"backtrack"; prediction:string; predicted?:Vector };

// An observed zero blocks that key only here. Keep the last successful displacement
// for predictions elsewhere. Reverse-key symmetry is a hypothesis, never an edge
// in the observed map. Replan after each key, including every backtracking step.
class Route {
	private places: Place[] = [];
	private best = Infinity;
	constructor(private keys:Choice["key"][], private measured:Map<string,Vector>, private tolerance:number) {}
	private lookup(position:Vector) {
		return this.places.find(p => length(minus(position,p.position)) <= this.tolerance);
	}
	private place(position:Vector):Place {
		const known = this.lookup(position);
		if (known) return known;
		const p:Place = {position,edges:new Map()};
		this.places.push(p);
		return p;
	}
	observe(key:string, from:Vector, to:Vector) {
		const start = this.place(from), end = this.place(to);
		start.edges.set(key,end);
		if (start !== end) this.measured.set(key,minus(to,from));
		return { unchanged:start === end, locations:this.places.length };
	}
	choose(position:Vector, goal:Vector, retryFrom?:Vector, avoid?:Vector[], radius = 0,
		memory?:WorldMemory, context?:ReturnType<WorldMemory["context"]>):Choice | undefined {
		const start = this.place(position);
		this.best = Math.min(this.best,length(minus(goal,position)));
		const hints = memory?.effects();
		const unit = Math.max(this.tolerance,...Array.from(this.measured.values(),length),...Array.from(hints?.values() ?? [],length));
		const queue: { place:Place; depth:number; first?:Choice }[] = [{place:start,depth:0}];
		const seen = new Set([start]);
		let best:Choice|undefined, score = Infinity, repeatsApproach = false;
		for (const {place,depth,first} of queue) {
			const here = length(minus(goal,place.position));
			for (const key of this.keys) {
				const edge = place.edges.get(key);
				const direct = this.measured.get(key), inverse = this.measured.get(reverse[key]);
				const hint = hints?.get(key);
				const predicted = edge?.position ?? (direct ? plus(place.position,direct) : inverse ? minus(place.position,inverse) :
					hint && plus(place.position,hint));
				if (predicted && avoid?.some(p => length(minus(p,predicted)) <= radius)) continue;
				const prediction = edge ? "observed edge" : direct ? "measured key" : inverse ? "opposite key" :
					hint ? "remembered key" : "unmeasured";
				const neighbor = edge ?? (predicted && this.lookup(predicted));
				if (neighbor) {
					if (!seen.has(neighbor)) {
						seen.add(neighbor);
						queue.push({place:neighbor,depth:depth+1,first:first ?? {key,prediction,predicted,strategy:"backtrack"}});
					}
					continue;
				}
				const distance = predicted ? length(minus(goal,predicted)) : here;
				// Bound known detours relative to the closest observation. Unknown keys
				// can only be probed once per position, under the shared action budget.
				if (distance > this.best + 4*unit) continue;
				// Remembered walls raise the cost of a probe, never forbid one.
				// A predicted goal entry must still be tested in the live game.
				const penalty = distance>radius && context && memory?.blocked(place.position,key,context) ? 3 : 0;
				const cost = distance + (penalty + 0.8*depth + (predicted ? 0 : 0.1))*unit;
				// For equally good routes, prefer another attempt from the original
				// entry position. Only an observed repeat counts as evidence.
				const repeat = !!retryFrom && !!predicted && length(minus(predicted,retryFrom)) <= this.tolerance;
				if (cost < score || (cost === score && repeat && !repeatsApproach)) {
					repeatsApproach = repeat;
					score = cost;
					best = first ?? {key,prediction,predicted,strategy: !predicted ? "probe" : distance < here ? "approach" : "detour"};
				}
			}
		}
		return best;
	}
}

export async function exploreWorld(player: Awaited<ReturnType<typeof connectPlayer>>, world: z.infer<typeof worldOptions>,
	project: string, deadline: number, maxActions = 12, settleMs = 120, signal?: AbortSignal): Promise<Obj> {
	const moves: Obj[] = [];
	const report: Obj = { player: player.identity, mode:"world", moves, actions:0 };
	try {
		const source = player.commands.get("player_world");
		if (!source?.builtin || !source.readOnly)
			throw new ScenarioError("WORLD_UNAVAILABLE", "Rebuild a development player with the updated package.");
		const { actor, destination, scene, keys, auto, verify, radius = 0.7, holdFrames = 5 } = world;
		if (world.memory && !verify) throw new ScenarioError("INVALID_ARGS","World memory requires an explicit verify marker.");
		const settings = {radius,holdFrames,requested:verify?.active ?? false};
		let memory:WorldMemory|undefined;
		if (verify && (world.objectives || verify.path === actor || verify.path === destination))
			throw new ScenarioError("INVALID_ARGS","Use a separate verify marker and a single goal. Omit objectives.");
		if ((auto && destination) || (!auto && world.objectives) ||
			(world.objectives && new Set(world.objectives).size !== world.objectives.length))
			throw new ScenarioError("INVALID_ARGS","Use unique objectives with auto:true instead of destination.");
		const objectives = auto ? world.objectives ?? ["goal"] : [undefined];
		const queries:Obj[] = objectives.map(seek => ({ ...(actor && { actor }), ...(destination && { destination }),
			...(scene && { scene }), ...(seek && {seek}), ...(verify && {verify:verify.path}),
			...((verify?.compare || world.memory || (verify?.maxCandidates ?? 1) > 1) && {multi:true}),
			...(world.memory && {memory:true}) }));
		const read = async (query:Obj) => {
			remaining(deadline,signal);
			const raw = await player.call("player_world",query,deadline);
			const parsed = status.safeParse(raw);
			if (!parsed.success) throw new ScenarioError("INVALID_OBSERVATION","Invalid player_world snapshot.");
			report.current = raw;
			return parsed.data;
		};
		if (!keys) {
			if (auto) {
				const surveys:unknown[] = [];
				for (const query of queries) {
					await read(query);
					surveys.push(report.current);
				}
				report.surveys = surveys;
			} else await read(queries[0]);
			return { ...report, success:true, reason:"survey" };
		}
		if ((!auto && (!actor || !destination || actor === destination)) || new Set(keys).size !== keys.length)
			throw new ScenarioError("INVALID_ARGS","For movement choose auto:true or distinct actor and destination paths, and a unique key list.");
		if (player.commands.get("player_input")?.builtin !== true || player.commands.get("player_logs")?.builtin !== true)
			throw new ScenarioError("COMMAND_UNAVAILABLE","Movement requires built-in player_input and player_logs.");
		const trial = verify && new PrerequisiteTrial(verify,radius,!!world.memory);
		if (trial) report.verification = trial.report;
		const seen = new Set<number>();
		const logs = async (baseline = false) => {
			const result = await player.call("player_logs",{ types:["Error","Exception","Assert"],count:25 },deadline);
			if (!isObject(result) || !Array.isArray(result.logs)) throw new ScenarioError("INVALID_LOGS","Expected player logs.");
			for (const row of result.logs) {
				if (!isObject(row) || typeof row.seq !== "number") throw new ScenarioError("INVALID_LOGS","Expected log sequence.");
				if (!baseline && !seen.has(row.seq)) throw new ScenarioError("GAME_ERROR","New player error during exploration. Inspect player_logs.");
				seen.add(row.seq);
			}
		};
		let identity: string | undefined;
		const pinned = new Map<Obj,{identity:string;position:Vector}>();
		const pair = async (query:Obj) => {
			const s = await read(query), a = s.actor, b = s.destination;
			if (!s.guardedKeys) throw new ScenarioError("WORLD_UNAVAILABLE","Rebuild the development player with guarded input support.");
			if (!s.complete || s.paused || s.actorCount !== 1 || s.destinationCount !== 1 || !a || !b ||
				(actor && a.path !== actor) || (destination && b.path !== destination) || a.scene !== b.scene ||
				(scene && a.scene !== scene) || a.id === b.id || a.path === b.path)
				throw new ScenarioError("WORLD_UNRESOLVED","Require unique active targets in one scene, a complete scan and an unpaused player. Inspect current or specify exact paths.");
			if (auto && (s.seek !== query.seek || (!actor && a.role !== "actor") || !a.evidence || !b.evidence ||
				b.role !== (query.seek === "goal" ? "potentialGoal" : "potentialPickup")))
				throw new ScenarioError("WORLD_UNRESOLVED","Automatic selection needs player evidence for the requested objective.");
			const current = JSON.stringify([a.id,a.scene,a.path,a.evidence]);
			const target = JSON.stringify([b.id,b.path,b.evidence]);
			const pin = pinned.get(query);
			if ((identity && identity !== current) || (pin && pin.identity !== target))
				throw new ScenarioError("WORLD_CHANGED","Target identity or evidence changed. Survey again.");
			if (pin && length(minus(pin.position,b.position)) > 0.05)
				throw new ScenarioError("WORLD_MOVING","Destination moved. Use stationary objectives.");
			identity = current;
			if (!pin) pinned.set(query,{identity:target,position:b.position});
			const view = {a,b,query,delta:minus(b.position,a.position),proof:s.verification};
			trial?.validate(view);
			memory?.check(view,settings);
			return view;
		};
		const steps: Scenario["steps"] = [];
		const measured = new Map<string,Vector>();
		const dir = await artifactsDirectory(project);
		report.directory = dir;
		await logs(true);
		type View = Awaited<ReturnType<typeof pair>>;
		const trace:RouteStep<View>[] = [];
		function input(key:string):Scenario["steps"][number] {
			return { name:"Press "+key,command:"player_input",params:{action:"key_press",key,holdFrames,requireIdle:true},settleMs,
				expect:[{path:"ok",equals:true},{path:"outcome",equals:"observed"},{path:"idleAtStart",equals:true},
					{path:"eventsQueued",equals:2},{path:"action",equals:"key_press"},
					{path:"checks.0.check",equals:"pressed"},{path:"checks.0.observed",equals:true},
					{path:"checks.1.check",equals:"released"},{path:"checks.1.observed",equals:true}] };
		}
		async function press(params:Obj) {
			remaining(deadline,signal);
			report.actions = Number(report.actions)+1;
			const ack = await player.call("player_input",params,deadline);
			if (!isObject(ack) || ack.ok !== true || ack.outcome !== "observed" || ack.idleAtStart !== true ||
				ack.eventsQueued !== 2 || ack.action !== "key_press" || !Array.isArray(ack.checks) ||
				ack.checks[0]?.check !== "pressed" || ack.checks[0]?.observed !== true ||
				ack.checks[1]?.check !== "released" || ack.checks[1]?.observed !== true)
				throw new ScenarioError("INPUT_UNCONFIRMED","Input was not acknowledged by device readback. Inspect the game before retrying.");
			await pause(Math.min(settleMs,remaining(deadline,signal)),signal);
		}
		function checkpoint(view:View):Scenario["steps"][number] {
			const distance = length(view.delta);
			const reached = distance <= radius;
			const axes = (name:string, pos:Vector) => pos.map((value,i)=>({
				path:name+".position."+i,min:value-0.05,max:value+0.05
			}));
			return { name:trial ? "Check goal, candidate and outcome" : "Verify scene and proximity",command:"player_world",params:view.query,
				recorded:{player:{"actor.id":view.a.id,"destination.id":view.b.id,
					"actor.path":view.a.path,"destination.path":view.b.path,"actor.scene":view.a.scene,"destination.scene":view.b.scene,
					paused:false, complete:true, guardedKeys:true, actorCount:1, destinationCount:1,
					...(world.memory && {"verification.buildGuid":view.proof!.buildGuid,
						"actor.shape":view.a.shape,"destination.shape":view.b.shape}),
					...(verify?.compare && {"actor.position":view.a.position,"destination.position":view.b.position}),
					// Keep the full initial evidence, then assert the player's digest of every
					// candidate and its child states to stay within the scenario byte budget.
					...(trial?.multi ? {"verification.marker":view.proof!.marker,"verification.markerCount":1,
						"verification.candidateCount":view.proof!.candidateCount,"verification.candidatesHash":view.proof!.candidatesHash,
						...(!steps.length && {"verification.candidates":view.proof!.candidates})} : trial && {verification:view.proof}),
					...(auto && {
					seek:view.query.seek,"actor.evidence":view.a.evidence,"destination.evidence":view.b.evidence,
					"destination.role":view.b.role,...(!actor && {"actor.role":"actor"})})}},
				expect:[...axes("actor",view.a.position),...axes("destination",view.b.position),
					{ path:"distance", ...(reached ? { max:radius } : { min:Math.max(radius,distance-0.1),max:distance+0.1 }) }] };
		}
		// Resolve every objective before any input. The replay performs the same
		// preflight, then checks the active pair immediately before each move.
		const stages:Obj[] = [];
		report.objectives = stages;
		let first:View|undefined;
		for (const query of queries) {
			const initial = await pair(query);
			first ??= initial;
			stages.push({objective:query.seek ?? "explicit",actor:initial.a,destination:initial.b,reached:false});
			if (queries.length > 1) steps.push(checkpoint(initial));
		}
		let stage = 0, reason:string;
		if (world.memory && trial) {
			memory = await WorldMemory.open(project,world.memory,first!,settings,keys);
			trial.preference = memory.preference;
			report.memory = memory.report;
		}
		const tolerance = Math.min(0.01,radius/8);
		let route = new Route(keys,measured,tolerance);
		let view = queries.length === 1 ? first! : await pair(queries[stage]);
		let lastMove:TrialMove|undefined;
		for (;;) {
			await logs();
			const distance = length(view.delta);
			const snapshot = checkpoint(view);
			steps.push(snapshot);
			stages[stage].distance = distance;
			let target = view.b.position;
			if (trial) {
				// Recheck the requested state without a second input. A fleeting
				// marker or a replacement must not certify a completed run.
				if (lastMove && verify && view.proof?.marker?.active === verify.active) {
					const confirmation = await pair(queries[stage]);
					await logs();
					if (!isDeepStrictEqual(confirmation.proof,view.proof) ||
						length(minus(confirmation.a.position,view.a.position)) > tolerance)
						throw new ScenarioError("WORLD_CHANGED","The observed outcome did not remain stable on confirmation.");
					steps.push(checkpoint(confirmation));
					trial.report.outcomeSamples = 2;
				}
				const previousPhase = trial.phase;
				const decision = trial.observe(view,moves.length,lastMove);
				if (distance <= radius) Object.assign(stages[stage],{reached:true,atAction:moves.length});
				if ("stop" in decision) { reason = decision.stop; break; }
				if (previousPhase !== trial.phase) route = new Route(keys,measured,tolerance);
				target = decision.target;
			} else if (distance <= radius) {
				Object.assign(stages[stage],{reached:true,atAction:moves.length});
				if (++stage === queries.length) { reason = "within_radius"; break; }
				route = new Route(keys,measured,tolerance);
				view = await pair(queries[stage]);
				continue;
			}
			if (moves.length >= maxActions) { reason = "action_limit"; break; }
			const context = memory?.context(view,trial?.investigating);
			const choice = route.choose(view.a.position,target,trial?.retryFrom,trial?.avoid(),radius,memory,context);
			if (!choice) { reason = "no_progress"; break; }
			const {key} = choice;
			const command = input(key);
			steps.push(command);
			const attempt = scenarioSchema.parse({name:"Approach a world object",steps});
			// A move can complete this stage and immediately append the next
			// objective's initial check, even when the action budget is exhausted.
			const reserve = trial ? [snapshot] : queries.length > 1 && stage === 0 ? [steps[1]] : [];
			if (Buffer.byteLength(JSON.stringify({...attempt,steps:[...attempt.steps,snapshot,...reserve]})) > 64512) {
				if (trial?.multi) {
					steps.pop();
					reason = "replay_limit";
					break;
				}
				throw new ScenarioError("REPLAY_TOO_LARGE","Reduce action count or path lengths.");
			}
			report.attemptPath = await writeReplay(dir,"attempt-"+(moves.length+1),attempt);
			await logs();
			const fresh = await pair(queries[stage]);
			if (trial && !isDeepStrictEqual(fresh.proof,view.proof))
				throw new ScenarioError("WORLD_CHANGED","Outcome or interaction changed before input. Survey again.");
			if (!trial && length(fresh.delta) <= radius) {
				steps.splice(-2);
				view = fresh;
				continue;
			}
			if (length(minus(fresh.a.position,view.a.position)) > tolerance || length(minus(fresh.b.position,view.b.position)) > 0.05)
				throw new ScenarioError("WORLD_MOVING","Targets moved before input. Use a stationary fixture.");
			await press(command.params!);
			view = await pair(queries[stage]);
			if (verify?.compare) trace.push({key,before:fresh,after:view,visiting:trial?.investigating});
			const displacement = minus(view.a.position,fresh.a.position);
			const observed = route.observe(key,fresh.a.position,view.a.position);
			if (context) memory!.observe({...context,key,from:fresh.a.position,to:view.a.position,blocked:observed.unchanged},tolerance);
			lastMove = {key,from:fresh.a.position,unchanged:observed.unchanged,
				predicted:choice.prediction==="remembered key" ? undefined : choice.predicted};
			moves.push({...choice,stage,...(trial && {phase:trial.phase,target}),from:fresh.a.position,to:view.a.position,displacement,
				before:length(minus(target,fresh.a.position)),after:length(minus(target,view.a.position)),...observed});
		}
		report.scenarioPath = await writeReplay(dir,"scenario",scenarioSchema.parse({name:"Approach a world object",steps}));
		if (memory && trial) report.memoryPath = await memory.save(dir,measured,trial.report);
		if (verify?.compare) {
			const comparison:Obj = {status:"inconclusive",actions:0,causalProof:false,
				limit:"Only these routes and observed states were compared. Hidden state and timing can differ."};
			report.comparison = comparison;
			if (reason !== "outcome_verified" || !trace.length || length(view.delta) > radius)
				comparison.reason = "no_verified_goal_entry";
			else await compareVisits({trace,baseline:first!,comparison,options:verify.compare,radius,dir,
				input,press,checkpoint,sample:async()=>{await logs(); return pair(queries[stage]);}});
		}
		return { ...report, success:true, reason, reached:trial ? trial.report.verified : reason === "within_radius", radius,
			blocked:moves.filter(m=>m.unchanged).length,backtracks:moves.filter(m=>m.strategy==="backtrack").length,
			detours:moves.filter(m=>Number(m.after)>Number(m.before)).length };
	} catch (error) { return { ...report, ...asFailure(error) }; }
}
