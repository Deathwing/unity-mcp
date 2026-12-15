import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { join, relative, sep } from "node:path";
import { writeFile } from "node:fs/promises";
import { setImmediate } from "node:timers/promises";
import { canonicalMemoryProject, readMemoryFile, sha256 } from "./project-memory-index.js";
import { artifactsDirectory } from "./player-journey-visual.js";
import { toolSchema } from "./player-scenario.js";

const input = z.strictObject({ modelPath: z.string().min(1).max(512).describe("Project-relative JSON fixture. See docs/game-systems.md.") });
const spec = (name: string, description: string): Tool => ({ name: "unity_" + name, description, inputSchema: toolSchema(input) });
export const QUEST_TOOL = spec("quest_graph", "Find unreachable dialogue, broken links and unwinnable quest states. Return example paths and accessibility barriers.");
export const SAVE_TOOL = spec("save_lab", "Rehearse versioned JSON save migrations and recovery tests on project fixtures. Source files stay untouched.");
export const ECONOMY_TOOL = spec("economy", "Simulate seeded resource progression, compare costs and rewards against play data, and locate bottlenecks.");
const id = z.string().regex(/^[A-Za-z][A-Za-z0-9._-]{0,62}$/).refine(k => !["constructor","prototype","__proto__"].includes(k));
const flags = z.array(id).max(32).default([]);
const graph = z.strictObject({
	start: id, flags, input: z.enum(["any", "controller", "keyboard"]).default("any"),
	minWindowMs: z.int().min(0).max(120000).default(0), reducedMotion: z.boolean().default(false),
	nodes: z.array(z.strictObject({ id, terminal: z.boolean().default(false),
		choices: z.array(z.strictObject({
			to: id, require: flags, forbid: flags, grant: flags, remove: flags,
			inputs: z.array(z.enum(["controller","keyboard","pointer"])).min(1).max(3).optional(),
			windowMs: z.int().min(0).max(120000).optional(), forcedMotion: z.boolean().default(false),
		})).max(32).default([]),
	})).min(1).max(512),
});

// Search flag states, not just nodes. A reachable conversation may still soft-lock after a one-way choice.
export async function inspectQuest(model: unknown, signal?: AbortSignal) {
	const g = graph.parse(model);
	const nodes = new Map(g.nodes.map(n => [n.id,n]));
	if (nodes.size !== g.nodes.length || !nodes.has(g.start)) throw new Error("Provide unique nodes and a valid start.");
	const issues: Array<{from:string; to:string; choice:number; reason:string}> = [];
	const allowed = new Set<object>();
	for (const n of g.nodes) n.choices.forEach((c,choice) => {
		const reasons = [
			!nodes.has(c.to) && "missing_target", n.terminal && "after_ending",
			c.require.some(f => c.forbid.includes(f)) && "contradictory_condition",
			c.grant.some(f => c.remove.includes(f)) && "contradictory_effect",
			g.input !== "any" && c.inputs && !c.inputs.includes(g.input) && "unsupported_input",
			c.windowMs !== undefined && c.windowMs < g.minWindowMs && "short_window",
			g.reducedMotion && c.forcedMotion && "forced_motion",
		].filter((r): r is string => !!r);
		for (const reason of reasons) issues.push({from:n.id, to:c.to, choice, reason});
		if (!reasons.length) allowed.add(c);
	});
	const states: Array<{at:string; flags:string[]; via:number; from:number[]}> = [];
	const lookup = new Map<string,number>(), seen = new Set<string>(), taken = new Set<object>();
	function add(at: string, values: Set<string>, via: number) {
		const flags = Array.from(values).sort();
		if (flags.length > 64) throw new Error("More than 64 simultaneous flags.");
		const key = [at,...flags].join("|");
		let index = lookup.get(key);
		if (index === undefined) {
			if (states.length >= 10000) throw new Error("Quest exceeds 10000 distinct states. Split the graph.");
			index = states.length;
			lookup.set(key,index);
			states.push({at, flags, via, from: []});
		}
		if (via >= 0) states[index].from.push(via);
	}
	add(g.start,new Set(g.flags),-1);
	const good = new Set<number>(), queue: number[] = [];
	for (let i=0; i<states.length; ++i) {
		if (i%128===0) { await setImmediate(); signal?.throwIfAborted(); }
		const cur = states[i], node = nodes.get(cur.at)!;
		seen.add(cur.at);
		if (node.terminal) { good.add(i); queue.push(i); continue; }
		const owns = new Set(cur.flags);
		for (const c of node.choices) {
			if (!allowed.has(c) || !c.require.every(f => owns.has(f)) || c.forbid.some(f => owns.has(f))) continue;
			taken.add(c);
			const next = new Set([...cur.flags,...c.grant]);
			c.remove.forEach(f => next.delete(f));
			add(c.to,next,i);
		}
	}
	const end = queue[0];
	for (const i of queue) for (const parent of states[i].from)
		if (!good.has(parent)) { good.add(parent); queue.push(parent); }
	const route = (i: number) => {
		const steps: string[] = [];
		while (i>=0) { steps.push(states[i].at); i=states[i].via; }
		return steps.reverse();
	};
	for (const n of g.nodes) n.choices.forEach((c,choice) => {
		if (allowed.has(c) && seen.has(n.id) && !taken.has(c)) issues.push({from:n.id, to:c.to,choice,reason:"never_available"});
	});
	const first = states.findIndex((_,i) => !good.has(i));
	const unreachable = g.nodes.filter(n => !seen.has(n.id)).map(n => n.id);
	return { passed: good.size===states.length && !issues.length && !unreachable.length,
		states: states.length, winningRoute: end===undefined ? [] : route(end), unreachable,
		lockedStates: states.length-good.size, firstLock: first<0 ? null : {path:route(first), flags:states[first].flags}, issues };
}

const value = z.union([z.string().max(512),z.number(),z.boolean()]);
const version = z.int().min(0).max(999999);
const savePlan = z.strictObject({
	source: z.string().min(1).max(512), backup: z.string().min(1).max(512).optional(),
	sourceSha256: z.string().regex(/^[a-f0-9]{64}$/).optional(), target: version,
	required: z.record(id,z.enum(["number","string","boolean"])),
	steps: z.array(z.strictObject({ from: version, to: version,
		rename:z.record(id,id).default({}), defaults:z.record(id,value).default({}) })).max(64),
});
const save = z.strictObject({version, data:z.record(id,value)});
async function migrate(raw: unknown, root: string, signal?: AbortSignal) {
	const plan = savePlan.parse(raw);
	if (new Set(plan.steps.map(s => s.from)).size !== plan.steps.length || plan.steps.some(s => s.to<=s.from || s.to>plan.target))
		throw new Error("Require one forward migration per source version and no step beyond target.");
	const parse = (bytes: Buffer) => save.parse(JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/,"")));
	const bytes = await readMemoryFile(root,plan.source,256*1024,signal);
	const fingerprint = sha256(bytes);
	let doc: z.infer<typeof save>, recovered = false;
	try {
		if (plan.sourceSha256 && fingerprint!==plan.sourceSha256) throw new Error("Source digest mismatch.");
		doc = parse(bytes);
	} catch {
		if (!plan.backup) throw new Error("Corrupt or unexpected source and no recovery copy supplied.");
		doc = parse(await readMemoryFile(root,plan.backup,256*1024,signal)); recovered = true;
	}
	const versions = [doc.version], data = new Map(Object.entries(doc.data));
	while (versions.at(-1)! < plan.target) {
		const step = plan.steps.find(s => s.from===versions.at(-1));
		if (!step) throw new Error("Missing migration from version " + versions.at(-1));
		const changes = Object.entries(step.rename);
		if (new Set(changes.map(([,to])=>to)).size!==changes.length) throw new Error("Multiple fields would collide.");
		const moves = changes.map(([from,to]) => {
			if (!data.has(from) || (data.has(to) && !Object.hasOwn(step.rename,to))) throw new Error("Rename would lose data for "+from);
			return [to,data.get(from)!] as const;
		});
		for (const [from] of changes) data.delete(from);
		for (const [to,v] of moves) data.set(to,v);
		for (const [key,v] of Object.entries(step.defaults)) if (!data.has(key)) data.set(key,v);
		versions.push(step.to);
	}
	if (versions.at(-1)!==plan.target) throw new Error("Refusing to downgrade the source.");
	const invalid = Object.entries(plan.required).filter(([key,kind]) => typeof data.get(key)!==kind).map(([key])=>key);
	if (invalid.length) throw new Error("Target schema mismatch: "+invalid.slice(0,8).join(", "));
	const encoded = Buffer.from(JSON.stringify({version:plan.target,data:Object.fromEntries(data)}));
	if (encoded.length>256*1024) throw new Error("Migrated save exceeds 256 KiB.");
	parse(encoded);
	let truncationDetected = false;
	try { parse(encoded.subarray(0,encoded.length-1)); } catch { truncationDetected=true; }
	const file = join(await artifactsDirectory(root),"migrated.json");
	await writeFile(file,encoded,{flag:"wx",mode:0o600,signal});
	return {passed:truncationDetected,recovered,versions,fields:data.size,truncationDetected,sourceSha256:fingerprint,
		targetSha256:sha256(encoded), outputPath:relative(root,file).split(sep).join("/")};
}

const money = z.int().min(0).max(1_000_000);
const resources = z.record(id,money).refine(v=>Object.keys(v).length<=12);
const economy = z.strictObject({
	seed:z.int().min(1).max(0xffffffff).default(1), trials:z.int().min(1).max(50000).default(1000),
	start:resources, stages:z.array(z.strictObject({id, cost:resources,reward:resources,
		winChance:z.number().min(0).max(1), attempts:z.int().min(1).max(30).default(1),
		observedClearRate:z.number().min(0).max(1).optional()})).min(1).max(64),
	variants:z.array(z.strictObject({id, costScale:z.number().min(0).max(20).default(1),
		rewardScale:z.number().min(0).max(20).default(1)})).max(8).default([]),
});
async function simulate(raw:unknown, signal?:AbortSignal) {
	const {trials,seed,start,stages,variants} = economy.parse(raw);
	const configs=[{id:"baseline",costScale:1,rewardScale:1},...variants];
	if (new Set(stages.map(s=>s.id)).size!==stages.length || new Set(configs.map(s=>s.id)).size!==configs.length)
		throw new Error("Provide unique stage and tuning names. baseline is reserved.");
	const draws=stages.reduce((n,s)=>n+s.attempts,0);
	if (draws*trials*configs.length>2_000_000) throw new Error("Limit potential attempts across variants to two million.");
	const results=[];
	for (const c of configs) {
		const rows=stages.map(s=>({id:s.id,entered:0,cleared:0,lockedOut:0,lost:0,
			shortfalls:new Map<string,{players:number;total:number}>()}));
		const costs=stages.map(s=>Object.entries(s.cost).map(([k,v])=>[k,Math.ceil(v*c.costScale)] as const));
		const rewards=stages.map(s=>Object.entries(s.reward).map(([k,v])=>[k,Math.floor(v*c.rewardScale)] as const));
		let rng=seed;
		const rolls=new Float64Array(draws);
		for(let t=0;t<trials;t++){
			if (t%128===0) { await setImmediate(); signal?.throwIfAborted(); }
			// Preassign identical rolls per trial, stage and attempt for each tuning.
			for(let j=0;j<draws;j++){ rng=(Math.imul(rng,1664525)+1013904223)>>>0; rolls[j]=rng/4294967296; }
			const bag=new Map(Object.entries(start));
			let offset=0;
			for(const [i,s] of stages.entries()){
				const row=rows[i];row.entered++;
				let cleared=false,blocked=false;
				for(let k=0;k<s.attempts;k++){
					for(const [key,price] of costs[i]){
						const missing=price-(bag.get(key)??0);
						if(missing<=0)continue;
						blocked=true;
						const short=row.shortfalls.get(key)??{players:0,total:0};
						short.players++;short.total+=missing;row.shortfalls.set(key,short);
					}
					if(blocked){row.lockedOut++;break;}
					for(const [key,price] of costs[i])bag.set(key,(bag.get(key)??0)-price);
					if(rolls[offset+k]<s.winChance){
						for(const [key,n] of rewards[i])bag.set(key,(bag.get(key)??0)+n);
						row.cleared++;cleared=true;break;
					}
				}
				if(!cleared){if(!blocked) row.lost++;break;}
				offset+=s.attempts;
			}
		}
		const curve=rows.map(({shortfalls,...r},i)=>{
			const observed=stages[i].observedClearRate;
			const rate=r.entered?r.cleared/r.entered:null;
			return {...r,rate,observed,deltaFromObserved:rate!==null&&observed!==undefined?rate-observed:null,
				shortages:Array.from(shortfalls,([resource,s])=>({resource,players:s.players,meanMissing:s.total/s.players}))};
		});
		const worst=curve.slice().sort((a,b)=>b.lockedOut-a.lockedOut)[0];
		results.push({id:c.id,completionRate:rows.at(-1)!.cleared/trials,bottleneck:worst.lockedOut?worst.id:null,curve});
	}
	return {seed,trials,results};
}

export async function runSystems(which:"quest"|"save"|"economy", args:unknown, project:string, signal?:AbortSignal) {
	try {
		const {modelPath}=input.parse(args);
		const root=await canonicalMemoryProject(project);
		const bytes=await readMemoryFile(root,modelPath,256*1024,signal);
		const raw:unknown=JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/,""));
		const data=which==="quest"?await inspectQuest(raw,signal):which==="save"?await migrate(raw,root,signal):await simulate(raw,signal);
		signal?.throwIfAborted();
		const file=join(await artifactsDirectory(root),which+".json");
		const fingerprint=sha256(bytes);
		await writeFile(file,JSON.stringify({format:"unity-mcp."+which+".v1",fingerprint,data}),{mode:0o600,flag:"wx",signal});
		const summary="issues" in data?{...data,issues:data.issues.slice(0,20),issueCount:data.issues.length,
			unreachable:data.unreachable.slice(0,20),unreachableCount:data.unreachable.length,
			winningRoute:data.winningRoute.slice(0,64),winningLength:data.winningRoute.length,
			firstLock:data.firstLock&&{...data.firstLock,path:data.firstLock.path.slice(0,64)}}:
			"results" in data?{...data,results:data.results.map(({curve,...r})=>({...r,stages:curve.length,
				worst:curve.find(s=>s.id===r.bottleneck),curve:curve.slice(0,5).map(({shortages,...s})=>s)}))}:data;
		return {success:true,fingerprint,evidencePath:relative(root,file).split(sep).join("/"),...summary};
	} catch(e) { return {success:false,error:(e instanceof Error?e.message:String(e)).slice(0,600)}; }
}
