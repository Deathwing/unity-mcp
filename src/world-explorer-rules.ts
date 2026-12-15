import { isDeepStrictEqual } from "node:util";
import { z } from "zod";
import { ScenarioError, type Obj } from "./player-scenario.js";

export const worldPath = z.string().max(384).regex(/^\//);
export const point = z.tuple([z.number(), z.number(), z.number()]);
export const digest = z.string().regex(/^[0-9a-f]{64}$/);
const identity = z.object({ id:z.string().min(1), scene:z.string().max(160), path:worldPath,shape:digest.optional() });
export const verifyOptions = z.strictObject({
	path:worldPath, active:z.boolean(),maxCandidates:z.int().min(1).max(4).optional(),
	compare:z.strictObject({resetKey:z.literal("r"),maxActions:z.int().min(1).max(155)}).optional(),
});
const interaction = identity.extend({position:point, role:z.enum(["potentialPickup","potentialSwitch"]),
	evidence:z.string().min(1), activeChildren:z.int().nonnegative(),childrenHash:digest.optional(),activeHash:digest.optional(),
	indicators:digest.optional()});
export type Candidate = z.infer<typeof interaction>;
export const verification = z.object({
	buildGuid:z.string().optional(),
	markerCount:z.int().nonnegative(),
	marker:identity.extend({active:z.boolean()}).nullable(),
	candidateCount:z.int().nonnegative(),
	candidate:interaction.nullable(),
	candidates:z.array(interaction).max(4).optional(),
	candidatesHash:digest.optional(),
});
type Proof = z.infer<typeof verification>;
type Vector = z.infer<typeof point>;
type Body = z.infer<typeof identity> & {position:Vector;role?:string;evidence?:string};
export type State = {a:Body; b:Body; proof?:Proof};
export type TrialMove = {key:string; from:Vector; unchanged:boolean; predicted?:Vector};
type Phase = "approach" | "investigate" | "retry";
type Decision = {stop:"outcome_already_present"|"outcome_verified"|"outcome_unverified"} | {target:Vector};
const gap = (a:Vector,b:Vector) => Math.hypot(a[0]-b[0],a[1]-b[1],a[2]-b[2]);

// Test possible prerequisites one at a time. The outcome is a separate, caller-defined
// observation. Even a matching before/after pair cannot establish a game's causal rule.
export class PrerequisiteTrial {
	phase:Phase = "approach";
	private last?:Proof;
	private failedMove?:TrialMove;
	get retryFrom():Vector|undefined {
		return this.phase === "retry" ? this.failedMove?.from : undefined;
	}
	private observedChange = false;
	private selected?:Candidate;
	private changed = new Set<string>();
	// Each unchanged candidate can be revisited once per observed change elsewhere.
	private visited = new Map<string,number>();
	private hypotheses:Obj[] = [];
	private events:Obj[] = [];
	private hypothesis?:Obj;
	readonly report:Obj;

	constructor(private requested:z.infer<typeof verifyOptions>, private radius:number,private remember=false) {
		this.report = { requested, verified:false, events:this.events, causalProof:false,
			...(this.multi && {hypotheses:this.hypotheses}),
			limit:"One trajectory. Timing, hidden state and other changes can explain the same observations." };
	}

	get multi() { return this.remember || !!this.requested.compare || (this.requested.maxCandidates ?? 1) > 1; }
	preference:string[] = [];
	get investigating() { return this.phase === "investigate" ? this.selected?.id : undefined; }
	private list(proof:Proof) {
		return this.multi ? proof.candidates ?? [] : proof.candidate ? [proof.candidate] : [];
	}
	avoid():Vector[] {
		if (!this.multi || !this.last) return [];
		return this.list(this.last).filter(c => this.phase !== "investigate" || c.id !== this.selected?.id)
			.map(c => c.position);
	}

	// The same read-only observation is used for discovery, just-in-time input
	// checks and replay. No name or result from the player grants permission.
	validate({a,b,proof}:State) {
		const marker = proof?.marker;
		if (!proof || !marker || proof.markerCount !== 1 || marker.scene !== a.scene ||
			marker.path !== this.requested.path || marker.id === a.id || marker.id === b.id ||
			marker.path === a.path || marker.path === b.path)
			throw new ScenarioError("WORLD_UNRESOLVED","Require one distinct outcome marker in the actor's scene. Inspect current.");
		const list = this.list(proof), ids = new Set([a.id,b.id,marker.id]), paths = new Set([a.path,b.path,marker.path]);
		if (list.length !== proof.candidateCount || list.length > (this.requested.maxCandidates ?? 1) ||
			(this.multi && (!proof.candidates || !proof.candidatesHash ||
				!isDeepStrictEqual(proof.candidate,list.length === 1 ? list[0] : null))))
			throw new ScenarioError("WORLD_UNRESOLVED","Require a complete pickup and switch survey within maxCandidates. Check the player version and current.");
		for (const c of list) {
			if (c.scene !== a.scene || ids.has(c.id) || paths.has(c.path) ||
				(this.multi && (!c.childrenHash || !c.activeHash || gap(c.position,b.position) <= 2*this.radius ||
					list.some(other => other !== c && gap(other.position,c.position) <= 2*this.radius))))
				throw new ScenarioError("WORLD_UNRESOLVED","Require distinct, unambiguous interaction candidates in the actor's scene. Inspect positions and radius.");
			ids.add(c.id);
			paths.add(c.path);
		}
	}

	observe(view:State, action:number, move?:TrialMove): Decision {
		this.validate(view);
		const {a,b} = view, proof = view.proof!, marker = proof.marker!, list = this.list(proof);
		const prior = this.last;
		const atGoal = gap(a.position,b.position) <= this.radius;
		const event = (kind:string, facts:Obj={}) => this.events.push({action,kind,phase:this.phase,...facts});
		if (!prior) {
			this.report.initial = proof;
			event("baseline",{active:marker.active});
			if (marker.active === this.requested.active) return {stop:"outcome_already_present"};
		} else {
			if (prior.marker!.id !== marker.id || prior.marker!.shape !== marker.shape || prior.buildGuid !== proof.buildGuid)
				throw new ScenarioError("WORLD_CHANGED","Outcome marker or build replaced.");
			const previous = this.list(prior);
			const changed = previous.filter(c => !isDeepStrictEqual(c,list.find(other => other.id === c.id)));
			if (list.some(c => !previous.some(other => other.id === c.id)) || changed.length > 1 ||
				(this.multi && (prior.candidatesHash === proof.candidatesHash) !== (changed.length === 0)))
				throw new ScenarioError("WORLD_CHANGED","Inconsistent or unrelated candidate change. Survey again.");
			if (changed.length) {
				const before = changed[0], candidate = list.find(c => c.id === before.id);
				if (!move || !before || gap(a.position,before.position) > this.radius ||
					(this.multi && (this.phase !== "investigate" || this.selected?.id !== before.id ||
						candidate?.activeHash === before.activeHash)) ||
					(candidate && !isDeepStrictEqual({...candidate,activeChildren:before.activeChildren,
						...(this.multi && {activeHash:before.activeHash}),...(this.remember && {indicators:before.indicators})},before)))
					throw new ScenarioError("WORLD_CHANGED","Unexplained pickup or switch change. Survey again.");
				this.observedChange = true;
				this.changed.add(before.id);
				event(candidate ? "active_children_changed" : "candidate_disappeared",
					{path:before.path,before:before.activeChildren,after:candidate?.activeChildren ?? null,
						...(this.multi && {beforeHash:before.activeHash,afterHash:candidate?.activeHash ?? null})});
			}
		}
		this.last = proof;
		if (marker.active === this.requested.active) {
			event("outcome_transition",{active:marker.active,atGoal,position:a.position,key:move?.key,from:move?.from});
			Object.assign(this.report,{verified:true,atAction:action,observed:marker});
			if (this.hypothesis && this.phase === "retry" && atGoal && move) {
				const repeated = this.failedMove?.key === move.key && gap(this.failedMove.from,move.from) <= 0.01;
				Object.assign(this.hypothesis,{status:"outcome_on_retry",sameApproach:repeated,
					confidence:repeated && this.observedChange ? "paired_observation" : "weak_association"});
			} else if (this.hypothesis) this.hypothesis.status = "outcome_away_from_retry_goal";
			return {stop:"outcome_verified"};
		}
		if (this.phase === "investigate") {
			const selected = this.selected!;
			if (gap(selected.position,a.position) > this.radius) return {target:selected.position};
			this.visited.set(selected.id,this.changed.size);
			event("candidate_visit",{path:selected.path,changeObserved:this.observedChange});
			this.hypothesis!.changeObserved = this.observedChange;
			if (atGoal) {
				this.hypothesis!.status = "overlapping_objectives";
				return {stop:"outcome_unverified"};
			}
			this.phase = "retry";
			this.hypothesis!.status = "retry_pending";
			event("retry_goal");
			return {target:b.position};
		}

		// A measured move predicted to enter the goal cell did nothing. This
		// could equally be a wall. Do not equate any other stalled move with a lock.
		const blocked = move?.unchanged && move.predicted && gap(move.predicted,b.position) <= this.radius;
		if (atGoal || blocked) {
			event(atGoal ? "goal_without_outcome" : "predicted_entry_blocked",
				{position:a.position,key:move?.key,from:move?.from});
			if (this.phase === "retry") {
				this.hypothesis!.status = "retry_without_outcome";
				if (!this.multi) return {stop:"outcome_unverified"};
			}
			const rank = (c:Candidate) => this.preference.includes(c.path) ? this.preference.indexOf(c.path) : this.preference.length;
			const candidate = list.filter(c => !this.changed.has(c.id) && gap(c.position,a.position) > this.radius &&
				(this.visited.get(c.id) ?? -1) < this.changed.size)
				.sort((x,y) => Number(this.visited.has(x.id))-Number(this.visited.has(y.id)) || rank(x)-rank(y) ||
					gap(x.position,a.position)-gap(y.position,a.position) || (x.path < y.path ? -1 : 1))[0];
			if (candidate) {
				this.failedMove = move;
				this.selected = candidate;
				this.observedChange = false;
				this.hypothesis = {candidate:candidate.path,role:candidate.role,evidence:candidate.evidence,
					...(this.multi && {id:candidate.id,revisit:this.visited.has(candidate.id),afterChanges:[...this.changed]}),
					claim:"Visiting this object might enable the goal.",status:"untested",confidence:"speculative"};
				this.hypotheses.push(this.hypothesis);
				this.report.hypothesis = this.hypothesis;
				this.phase = "investigate";
				event("investigate_candidate",{path:candidate.path});
				return {target:candidate.position};
			}
			if (atGoal || this.phase === "retry") return {stop:"outcome_unverified"};
		}
		return {target:b.position};
	}
}
