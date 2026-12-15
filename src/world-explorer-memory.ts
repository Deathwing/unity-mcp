import { isDeepStrictEqual as same } from "node:util";
import { z } from "zod";
import { readReplayFile } from "./player-journey.js";
import { ScenarioError, writeReplay, type Obj } from "./player-scenario.js";
import { digest, point, worldPath, type State } from "./world-explorer-rules.js";

export const movementKey = z.enum(["w","a","s","d","upArrow","leftArrow","downArrow","rightArrow"]);
export const memoryOptions = z.union([z.literal(true),z.strictObject({path:z.string().min(1)})]);
const landmark = z.strictObject({path:worldPath,shape:digest});
const body = landmark.extend({position:point,role:z.string().max(64),evidence:z.string().max(160)});
const scope = z.strictObject({
	buildGuid:z.string().regex(/^[0-9a-f]{32}$/i).refine(v=>!/^0+$/.test(v)),scene:z.string().max(160),
	actor:body,goal:body,marker:landmark.extend({active:z.boolean(),requested:z.boolean()}),
	candidates:z.array(body.extend({indicators:digest,activeChildren:z.int().nonnegative()})).max(4),
	radius:z.number().positive().max(100),holdFrames:z.int().min(1).max(24),
});
const slot = z.int().min(0).max(3);
const edge = z.strictObject({
	from:point,key:movementKey,to:point,blocked:z.boolean(),
	target:slot.nullable(),state:z.string().regex(/^[012]{0,4}$/),
});
const file = z.strictObject({
	format:z.literal("unity-world-memory/1"),scope,
	edges:z.array(edge).max(64),
	effects:z.array(z.strictObject({key:movementKey,delta:point})).max(8),
	outcome:z.strictObject({verified:z.boolean(),presses:z.int().min(0).max(30)}),
	hypotheses:z.array(z.strictObject({candidate:slot,changeObserved:z.boolean(),status:z.string().max(48),
		confidence:z.enum(["speculative","paired_observation","weak_association"])})).max(12),
});
type Memory = z.infer<typeof file>;
type Edge = z.infer<typeof edge>;
type Vector = z.infer<typeof point>;
const gap = (a:Vector,b:Vector) => Math.hypot(...a.map((v,i)=>v-b[i]));
type Settings = {radius:number;holdFrames:number;requested:boolean};

// Project only named, portable fields. In particular, the live candidate and
// child hashes include instance IDs, so only the launch-independent shapes and
// indicator pattern may enter the reusable file.
function bind(view:State,settings:Settings) {
	const {a,b,proof} = view, marker = proof?.marker;
	const project = (v:State["a"]) => ({path:v.path,shape:v.shape,position:v.position,role:v.role,evidence:v.evidence});
	const result = scope.safeParse({
		buildGuid:proof?.buildGuid,scene:a.scene,actor:project(a),goal:project(b),
		marker:{path:marker?.path,shape:marker?.shape,active:marker?.active,requested:settings.requested},
		candidates:proof?.candidates?.map(c=>({...project(c),indicators:c.indicators,activeChildren:c.activeChildren})),
		radius:settings.radius,holdFrames:settings.holdFrames,
	});
	if (!result.success) throw new ScenarioError("MEMORY_UNAVAILABLE","Rebuild a development player with build and landmark evidence.");
	return result.data;
}

export class WorldMemory {
	readonly preference:string[] = [];
	private prior:Edge[] = [];
	private observed:Edge[] = [];
	private hints = new Map<string,Vector>();
	private conflicts:Obj[] = [];
	private confirmed = new Set<string>();
	readonly report:Obj;
	private constructor(private baseline:Memory["scope"], previous?:Memory) {
		if (previous) {
			this.prior = previous.edges;
			for (const {key,delta} of previous.effects) this.hints.set(key,delta);
			// A changed object is a hypothesis worth trying first. Never skip
			// the initial goal attempt or infer success from historical evidence.
			if (previous.outcome.verified) for (const h of previous.hypotheses) {
				const path = baseline.candidates[h.candidate].path;
				if (h.changeObserved && !this.preference.includes(path)) this.preference.push(path);
			}
		}
		this.report = {loaded:!!previous,priorEdges:this.prior.length,priorOutcome:previous?.outcome,
			rebound:3+baseline.candidates.length,preference:this.preference.slice(),conflicts:this.conflicts};
	}

	static async open(project:string,option:z.infer<typeof memoryOptions>,view:State,settings:Settings,keys:string[]) {
		const baseline = bind(view,settings);
		if (option === true) return new WorldMemory(baseline);
		const parsed = file.safeParse(await readReplayFile(project,option.path));
		if (!parsed.success) throw new ScenarioError("INVALID_MEMORY","Expected a bounded world memory file.");
		const prior = parsed.data;
		if (!same(baseline,prior.scope))
			throw new ScenarioError("MEMORY_SCOPE","Build, scene, settings or starting landmarks differ. Survey before starting a new map.");
		const count = baseline.candidates.length;
		if (prior.edges.some(e=>e.state.length!==count || (e.target!==null && e.target>=count)) ||
			prior.hypotheses.some(h=>h.candidate>=count))
			throw new ScenarioError("INVALID_MEMORY","Unknown landmark in world memory.");
		if ([...prior.edges,...prior.effects].some(e=>!keys.includes(e.key)))
			throw new ScenarioError("MEMORY_PERMISSION","A previous movement key is not authorized. Survey or start a fresh map with the current keys.");
		return new WorldMemory(baseline,prior);
	}

	check(view:State,settings:Settings) {
		const current = bind(view,settings);
		if (current.buildGuid!==this.baseline.buildGuid || current.marker.shape!==this.baseline.marker.shape ||
			current.actor.shape!==this.baseline.actor.shape || !same(current.goal,this.baseline.goal))
			throw new ScenarioError("WORLD_CHANGED","Build, outcome or landmark changed during exploration.");
	}

	// Scope a blockage to its location, objective and observed candidate states.
	// A door blocked before a pickup may open afterwards.
	context(view:State,investigating?:string) {
		const active = view.proof!.candidates!;
		const target = active.find(c=>c.id===investigating);
		return {target:target ? this.baseline.candidates.findIndex(c=>c.path===target.path) : null,
			state:this.baseline.candidates.map(c=>{
				const live = active.find(x=>x.path===c.path);
				return !live ? "2" : live.indicators===c.indicators ? "0" : "1";
			}).join("")};
	}

	effects() { return this.hints; }
	blocked(position:Vector,key:string,context:Pick<Edge,"target"|"state">) {
		return this.prior.some(e=>e.blocked && e.key===key && e.target===context.target &&
			e.state===context.state && same(e.from,position));
	}
	observe(step:Edge,tolerance:number) {
		const {from,key,to,blocked,state,target} = step;
		const expected = this.prior.find(e=>e.key===key && e.target===target && e.state===state && same(e.from,from));
		const delta:Vector = [to[0]-from[0],to[1]-from[1],to[2]-from[2]];
		const hint = this.hints.get(key);
		if (expected && gap(expected.to,to)>tolerance)
			this.conflicts.push({kind:"edge",from,key,expected:expected.to,observed:to});
		if (!blocked && hint) {
			if (gap(hint,delta)>tolerance) {
				this.conflicts.push({kind:"effect",key,expected:hint,observed:delta});
				this.prior = this.prior.filter(e=>e.key!==key);
			} else this.confirmed.add(key);
			this.hints.delete(key);
		}
		this.prior = this.prior.filter(e=>e!==expected);
		this.observed.push(step);
	}

	async save(dir:string,measured:Map<string,Vector>,verification:Obj) {
		const edges:Edge[] = [];
		for (const e of [...this.observed].reverse().concat(this.prior)) {
			if (!edges.some(x=>x.key===e.key && x.target===e.target && x.state===e.state && same(x.from,e.from))) edges.push(e);
			if (edges.length===64) break;
		}
		const effects = Array.from(measured,([key,delta])=>({key,delta}));
		const hypotheses = (verification.hypotheses as Obj[]).map(h=>({
			candidate:this.baseline.candidates.findIndex(c=>c.path===h.candidate),changeObserved:h.changeObserved===true,
			status:h.status,confidence:h.confidence,
		}));
		const result = file.parse({format:"unity-world-memory/1",scope:this.baseline,edges,effects,hypotheses,
			outcome:{verified:verification.verified,presses:this.observed.length}});
		Object.assign(this.report,{confirmedEffects:[...this.confirmed],edges:edges.length,blocked:edges.filter(e=>e.blocked).length});
		return writeReplay(dir,"world-memory",result);
	}
}
