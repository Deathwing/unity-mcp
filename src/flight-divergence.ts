import * as fs from "node:fs/promises";
import * as path from "node:path";
import { z } from "zod";
import { isObject, remaining, type Obj } from "./player-scenario.js";

const integer = z.int().min(0).max(0x7fffffff);
const role = z.string().regex(/^[A-Za-z][A-Za-z0-9_-]{0,31}$/).refine(k=>!Object.hasOwn(Object.prototype,k));
export const comparison = z.strictObject({
	action:z.literal("compare"), timelines:z.record(role,z.string().min(1).max(2048)).refine(v=>Object.keys(v).length>=2 && Object.keys(v).length<=8),
	fromTick:integer.optional(), throughTick:integer.optional(), tolerance:z.number().min(0).finite().optional(),
	fields:z.array(z.string().regex(/^(?:\/(?:[^~/]|~[01])*)+$/).max(384)).min(1).max(32).optional(),
	timeoutMs:z.int().min(100).max(900000).optional(),
});

type Spec = z.infer<typeof comparison>;
type Tick = {state: unknown; frame:number; seq:number};
type Trace = {role:string; ticks:Map<number,Tick>; ambiguous:Set<number>; earliest:number; latest:number};
const missing = Symbol("absent");
const escape = (key:string)=>key.replace(/~/g,"~0").replace(/\//g,"~1");
const kind = (v:unknown)=>v === null ? "null" : Array.isArray(v) ? "array" : isObject(v) ? "object" : typeof v;
const own = (v:unknown,k:string):unknown=>v !== null && typeof v === "object" && Object.hasOwn(v,k) ? (v as Obj)[k] : missing;
function scalar(v:unknown) {
	if (v === missing) return {missing:true};
	if (Array.isArray(v)) return {type:"array",length:v.length};
	if (isObject(v)) return {type:"object",keys:Object.keys(v).slice(0,12)};
	if (typeof v === "string" && v.length>180) return {preview:v.slice(0,180),length:v.length};
	return v;
}

function readTrace(raw:unknown, name:string):Trace {
	if (!isObject(raw) || raw.version!==1 || !isObject(raw.status) || raw.status.state!=="frozen" ||
		!Array.isArray(raw.events) || raw.events.length>4096 || raw.events.length!==raw.status.count)
		throw new Error(name+" needs an exported, frozen flight timeline.");
	const ticks = new Map<number,Tick>(), ambiguous = new Set<number>();
	let prev = -1;
	for (const r of raw.events) {
		if (!isObject(r) || r.kind!=="simulation") continue;
		if (!isObject(r.data) || !integer.safeParse(r.data.tick).success || !Object.hasOwn(r.data,"state") ||
			!Number.isSafeInteger(r.frame) || !Number.isSafeInteger(r.seq)) throw new Error("Malformed simulation row in "+name+".");
		const n = Number(r.data.tick);
		if (ticks.has(n)) ambiguous.add(n);
		if (n < prev) throw new Error(name+" restarted or rewound its tick counter. Export a recording from one simulation epoch.");
		prev=n;
		ticks.set(n,{state:r.data.state,frame:Number(r.frame),seq:Number(r.seq)});
	}
	const numbers = [...ticks.keys()];
	return {role:name,ticks,ambiguous,earliest:numbers[0],latest:numbers.at(-1)!};
}

async function readFile(root:string, filename:string) {
	const target = await fs.realpath(path.resolve(root,filename));
	const rel = path.relative(root,target);
	if (rel.startsWith(".."+path.sep) || rel===".." || path.isAbsolute(rel) || path.extname(target).toLowerCase()!==".json")
		throw new Error("Choose a timeline JSON file within the scoped project.");
	const h = await fs.open(target,"r");
	try {
		const stat = await h.stat();
		if (!stat.isFile() || stat.size<2 || stat.size>10*1024*1024) throw new Error("A timeline must be a regular JSON file up to 10 MiB.");
		const bytes = Buffer.alloc(stat.size);
		let at=0;
		while (at<bytes.length) {
			const n = await h.read(bytes,at,bytes.length-at,at);
			if (!n.bytesRead) throw new Error("Incomplete timeline file.");
			at+=n.bytesRead;
		}
		return {target, json:JSON.parse(bytes.toString("utf8")) as unknown};
	} finally { await h.close(); }
}

function inspect(values:unknown[],roles:string[],tolerance:number,fields?:string[]) {
	const differences:Obj[] = [], unavailable:string[] = [];
	let differenceCount=0;
	function visit(pointer:string,parts:unknown[],depth:number) {
		if (depth>48 || parts.some(p=>isObject(p) && ["$truncated","$unsupported","$error"].some(k=>Object.hasOwn(p,k)))) {
			if (unavailable.length<16) unavailable.push(pointer); return;
		}
		if (parts.every(p=>p===missing)) { if (unavailable.length<16) unavailable.push(pointer); return; }
		if (parts.every(p=>typeof p==="number") && Math.max(...parts as number[])-Math.min(...parts as number[])<=tolerance) return;
		if (parts.every(p=>p===parts[0])) return;
		const first = parts[0];
		if ((Array.isArray(first) || isObject(first)) && parts.every(p=>kind(p)===kind(first))) {
			const keys = new Set(parts.flatMap(p=>Object.keys(p as object)));
			for (const k of [...keys].sort()) visit(pointer+"/"+escape(k),parts.map(p=>own(p,k)),depth+1);
			return;
		}
		differenceCount++;
		if (differences.length<32) differences.push({field:pointer,
			values:Object.fromEntries(roles.map((r,i)=>[r,scalar(parts[i])]))});
	}
	if (fields) {
		for (const p of new Set(fields)) {
			const keys=p.slice(1).split("/").map(k=>k.replace(/~1/g,"/").replace(/~0/g,"~"));
			visit(p,values.map(v=>keys.reduce(own,v)),0);
		}
	} else visit("",values,0);
	return {differences,differenceCount,unavailable};
}

export async function compareFlight(args:Obj,project:string,signal?:AbortSignal):Promise<Obj> {
	const s:Spec=comparison.parse(args), until=Date.now()+(s.timeoutMs??30000);
	if (s.fromTick!==undefined && s.throughTick!==undefined && s.throughTick<s.fromTick) throw new Error("throughTick must follow fromTick.");
	const root=await fs.realpath(project), files=new Set<string>(), identities=new Set<string>(), traces:Trace[]=[];
	for (const [name,file] of Object.entries(s.timelines)) {
		remaining(until,signal);
		const {target,json}=await readFile(root,file);
		if (files.has(target)) throw new Error("Each client must have its own recording.");
		files.add(target);
		if (!isObject(json) || !isObject(json.player) || !Number.isSafeInteger(json.player.pid) || typeof json.player.processStartedAt!=="string")
			throw new Error("Missing player process identity in "+name+".");
		const identity=JSON.stringify([json.player.pid,json.player.processStartedAt]);
		if (identities.has(identity)) throw new Error("The inputs must come from distinct client processes.");
		identities.add(identity);
		traces.push(readTrace(json,name));
	}
	const roles=traces.map(t=>t.role);
	const empty=traces.filter(t=>!t.ticks.size).map(t=>t.role);
	if (empty.length) return {success:true,status:"inconclusive",noSimulationTicks:empty,firstDivergentTick:null};
	const from=s.fromTick??Math.min(...traces.map(t=>t.earliest)), through=s.throughTick??Math.max(...traces.map(t=>t.latest));
	if (through<from) return {success:true,status:"inconclusive",reason:"No recorded ticks in requested interval.",firstDivergentTick:null};
	const all=[...new Set(traces.flatMap(t=>[...t.ticks.keys()]))].filter(n=>n>=from && n<=through).sort((a,b)=>a-b);
	const gaps:Obj[]=[];
	let gapCount=0, compared=0, lastAgreed:number|null=null, cursor=from;
	const gap=(info:Obj)=>{gapCount++; if (gaps.length<32) gaps.push(info);};
	const base={roles,fromTick:from,throughTick:through,tolerance:s.tolerance??0};
	for (const tick of all) {
		remaining(until,signal);
		if (tick>cursor) gap({from:cursor,through:tick-1,missing:roles});
		cursor=tick+1;
		const absent=traces.filter(t=>!t.ticks.has(tick)).map(t=>t.role);
		const duplicate=traces.filter(t=>t.ambiguous.has(tick)).map(t=>t.role);
		if (absent.length || duplicate.length) { gap({tick,missing:absent,duplicate}); continue; }
		const observations=traces.map(t=>t.ticks.get(tick)!);
		const result=inspect(observations.map(o=>o.state),roles,s.tolerance??0,s.fields);
		const earlierGaps=gapCount;
		if (result.unavailable.length) gap({tick,unavailable:result.unavailable});
		compared++;
		if (result.differenceCount) return {success:true,status:"diverged",...base,compared,lastAgreed,
			firstDivergentTick:earlierGaps?null:tick,firstObservedDivergentTick:tick,differenceCount:result.differenceCount,
			differences:result.differences,evidence:Object.fromEntries(roles.map((r,i)=>[r,{seq:observations[i].seq,frame:observations[i].frame}])),gaps,gapCount};
		if (!result.unavailable.length) lastAgreed=tick;
	}
	if (cursor<=through) gap({from:cursor,through,missing:roles});
	return {success:true,status:gapCount || !compared ? "inconclusive":"agreed",...base,compared,lastAgreed,firstDivergentTick:null,gaps,gapCount};
}
