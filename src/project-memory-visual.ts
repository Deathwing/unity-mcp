import * as path from "node:path";
import { z } from "zod";
import {
	checkMemoryCancellation, checkMemoryDirectory, fileInfo, memoryErrorCode, ProjectMemoryError, readFile,
	relativeProjectPath, scanProjectAssets, sha256, signature, type ProjectAsset,
} from "./project-memory-index.js";
import { canonicalBytes, describe, readPng, similarity, thumbnail, type Descriptor } from "./project-memory-descriptors.js";

export type VisualEditor = (params:Record<string,unknown>)=>Promise<unknown>;
const guid = z.string().regex(/^[0-9a-f]{32}$/);
const visual = z.strictObject({
	folder:z.string().min(1).max(512), editor:z.boolean().default(false), infer:z.boolean().default(true),
	captions:z.record(guid,z.string().trim().min(1).max(240)).optional(),
	pngBase64:z.string().min(1).max(2796204).optional(),
});
const reply = z.object({items:z.array(z.object({
	guid,path:z.string(),dependencyHash:guid.optional(), unchanged:z.boolean().optional(),unavailable:z.boolean().optional(),
	rgba:z.string().max(5464).optional(), size:z.tuple([z.number(),z.number(),z.number()]).optional(),
	materials:z.array(z.string().max(512)).max(8).optional(), triangles:z.int().nonnegative().optional(),shader:z.string().max(512).optional(),
})).max(16)});
type Evidence = {
	descriptor:Descriptor;
	kind:"png"|"prefab"|"material"|"model";
	source:string;
	signature?:string;
	dependencyHash?:string;
	width?:number; height?:number;
	size?:number[]; triangles?:number; materials?:string[]; shader?:string;
};
type Item = ProjectAsset & {guid:string};
type Args = {visual?:unknown;query?:string;target?:string;offset?:number;limit?:number;force?:boolean};

// Keep pixels and Unity dependency hashes only in bounded process memory.
// Captions and query images are request-local. Never index a supplied caption
// under another file's GUID or ship any artwork to a model provider.
const cache = new Map<string,Evidence>();
const keyFor = (root:string,a:Item) => root+"\0"+a.guid;
function remember(key:string,value:Evidence) {
	cache.delete(key);
	cache.set(key,value);
	if (cache.size>1024) cache.delete(cache.keys().next().value!);
}
function requireInput(valid:unknown,message:string):asserts valid {
	if (!valid) throw new ProjectMemoryError("INVALID_ARGS",message);
}

const aliases = new Map(Object.entries({
	grey:"gray",rusty:"rust",rusted:"rust",metallic:"metal",wooden:"wood",timber:"wood",
	drum:"barrel",circular:"round",circle:"round",sphere:"round",elongated:"long",
}));
const filler = new Set(["a","an","the","for","of","with","find","like","and","in"]);
function tokens(s:string) {
	const words=s.replace(/([a-z])([A-Z])/g,"$1 $2").toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? [];
	return [...new Set(words.filter(w=>!filler.has(w)).map(w=>aliases.get(w)??w))];
}

function placement(asset:Item) {
	return {tool:"unity_environment_kit",needs:"target (scene area)",args:{
		action:"preview",kitId:"visual_"+asset.guid.slice(0,16),
		sources:[{id:"selection",assetPath:asset.path,assetGuid:asset.guid}],
		placements:[{id:"object",sourceId:"selection"}],
	}};
}

async function pngAsset(root:string,asset:Item,old:Evidence|undefined,reserve:(n:number)=>void,
	byteBudget:{left:number},signal?:AbortSignal):Promise<{value:Evidence;hit:boolean}> {
	const parts=relativeProjectPath(asset.path).split("/");
	let folder=root;
	for (const part of parts.slice(0,-1)) {
		folder=path.join(folder,part);
		await checkMemoryDirectory(folder);
	}
	const file=path.join(folder,parts.at(-1)!);
	const info=await fileInfo(file,8*1024*1024);
	const stamp=signature(info)+":"+asset.metaHash;
	if (old?.kind==="png" && old.signature===stamp) return {value:old,hit:true};
	byteBudget.left -= Number(info.size);
	if (byteBudget.left<0) throw new ProjectMemoryError("VISUAL_BYTE_LIMIT","Reduce the folder size.");
	const png=await readFile(file,info,signal);
	const source=sha256(png)+":"+asset.metaHash;
	if (old?.kind==="png" && old.source===source) return {value:{...old,signature:stamp},hit:true};
	return {value:{kind:"png",source,signature:stamp,...readPng(png,reserve)},hit:false};
}

async function editorAssets(items:Item[],root:string,force:boolean,editor:VisualEditor,
	save:(asset:Item,value:Evidence,hit:boolean)=>void, skip:(asset:Item,code:string)=>void,signal?:AbortSignal) {
	for (let i=0;i<items.length;i+=16) {
		checkMemoryCancellation(signal);
		const batch=items.slice(i,i+16).map(asset=>{
			const source=path.extname(asset.path).toLowerCase()+":"+asset.hash+":"+asset.metaHash;
			const cached=force ? undefined : cache.get(keyFor(root,asset));
			const old=cached?.source===source ? cached : undefined;
			return {asset,source,old};
		});
		const assets=batch.map(({asset,old})=>({guid:asset.guid,path:asset.path,
			...(old?.dependencyHash && {dependencyHash:old.dependencyHash})}));
		let output:unknown;
		try { output=await editor({action:"thumbnails",assets}); }
		catch (error) {
			checkMemoryCancellation(signal);
			throw new ProjectMemoryError(memoryErrorCode(error),"Editor thumbnails unavailable. Check the project connection, tool policy and Editor package.");
		}
		const parsed=reply.safeParse(output);
		checkMemoryCancellation(signal);
		if (!parsed.success || parsed.data.items.length!==assets.length)
			throw new ProjectMemoryError("INVALID_PREVIEW","Expected a matching Editor thumbnails reply. Update the Editor package.");
		for (const [j,{asset,old,source}] of batch.entries()) {
			const row=parsed.data.items[j];
			if (row.guid!==asset.guid || row.path!==asset.path || !row.dependencyHash || row.unavailable) {
				skip(asset,"PREVIEW_UNAVAILABLE");
				continue;
			}
			if (row.unchanged && old && old.dependencyHash===row.dependencyHash) {
				save(asset,old,true);
				continue;
			}
			try {
				const kind=asset.kind==="prefab" ? "prefab" : /\.mat$/i.test(asset.path) ? "material" : "model";
				const descriptor=describe(canonicalBytes(row.rgba??""));
				save(asset,{source,kind,descriptor,dependencyHash:row.dependencyHash,
					size:row.size,triangles:row.triangles,materials:row.materials,shader:row.shader},false);
			} catch { skip(asset,"BAD_PREVIEW"); }
		}
	}
}

export async function visualSearch(args:Args,root:string,editor?:VisualEditor,signal?:AbortSignal) {
	const started=performance.now();
	const input=visual.safeParse(args.visual);
	requireInput(input.success,"Use visual:{folder,editor?,infer?,captions?:{guid:text},pngBase64?}.");
	const {captions={},pngBase64,infer}=input.data;
	const folder=relativeProjectPath(input.data.folder);
	requireInput(folder==="Assets" || folder.startsWith("Assets/"),"Choose a folder under Assets.");
	requireInput(Object.keys(captions).length<=256,"At most 256 captions per request.");
	const query=tokens(args.query??"");
	requireInput(query.length || args.target || pngBase64,"Specify query, target or visual.pngBase64.");
	requireInput(!(args.target && pngBase64),"Choose one reference image.");
	const index=await scanProjectAssets(root,signal,args.force,"assets",folder);
	const counts=new Map<string,number>();
	const selected:ProjectAsset[]=[];
	let unsupported=0;
	for (const a of index.assets) {
		if (a.guid) counts.set(a.guid,(counts.get(a.guid)??0)+1);
		if (!a.directory && a.path.startsWith(folder+"/")) {
			if (/\.(png|prefab|mat|fbx|obj)$/i.test(a.path)) selected.push(a);
			else unsupported++;
		}
	}
	const offset=args.offset??0;
	const page=selected.slice(offset,offset+256);
	const nextOffset=offset+page.length<selected.length ? offset+page.length : null;
	const assets:Item[]=[];
	const problems:{path:string;code:string}[]=[];
	const skip=(asset:ProjectAsset,code:string)=>problems.push({path:asset.path,code});
	for (const asset of page) {
		if (!asset.guid || counts.get(asset.guid)!==1 || asset.path.length>512) skip(asset,"INVALID_IDENTITY");
		else assets.push(asset as Item);
	}
	const target=args.target ? assets.find(a=>a.guid===args.target || a.path===args.target) : undefined;
	requireInput(!args.target || target,"Reference a unique supported asset in this folder page.");
	const values=new Map<string,Evidence>();
	const byteBudget={left:96*1024*1024};
	let pixels=64*1024*1024, rebuilt=0,reused=0;
	function reserve(n:number) {
		if (n>pixels) throw new ProjectMemoryError("VISUAL_PIXEL_LIMIT","Reduce the folder size.");
		pixels-=n;
	}
	function save(asset:Item,value:Evidence,hit:boolean) {
		values.set(asset.guid,value);
		remember(keyFor(root,asset),value);
		if (hit) reused++;
		else rebuilt++;
	}
	let reference=pngBase64 ? readPng(canonicalBytes(pngBase64),reserve).descriptor : undefined;
	const native:Item[]=[];
	for (const asset of assets) {
		checkMemoryCancellation(signal);
		if (!/\.png$/i.test(asset.path)) {
			if (input.data.editor) native.push(asset);
			else skip(asset,"EDITOR_OPT_IN_REQUIRED");
			continue;
		}
		try {
			const old=args.force ? undefined : cache.get(keyFor(root,asset));
			const {value,hit}=await pngAsset(root,asset,old,reserve,byteBudget,signal);
			save(asset,value,hit);
		} catch(error) {
			checkMemoryCancellation(signal);
			skip(asset,memoryErrorCode(error));
		}
	}
	if (native.length) {
		if (!editor) throw new ProjectMemoryError("EDITOR_REQUIRED","Use a connected Editor for visual.editor.");
		await editorAssets(native,root,!!args.force,editor,save,skip,signal);
	}
	if (target) {
		reference=values.get(target.guid)?.descriptor;
		if (!reference) throw new ProjectMemoryError("REFERENCE_UNAVAILABLE","Could not render reference.",problems.slice(0,8));
	}
	const ranked=[];
	for (const asset of assets) {
		const value=values.get(asset.guid);
		if (asset===target || !value) continue;
		const {descriptor,kind}=value;
		const caption=captions[asset.guid]??"";
		const labels=infer ? descriptor.inferred : [];
		const fields={caption:tokens(caption),appearance:tokens(labels.join(" ")),
			metadata:tokens([kind,path.basename(asset.path),...(value.materials??[]),value.shader].join(" "))};
		const evidence=Object.entries(fields).flatMap(([source,words])=>{
			const matched=query.filter(q=>words.includes(q));
			return matched.length ? [{source,matched}] : [];
		});
		const matched=new Set(evidence.flatMap(e=>e.matched));
		const text=query.length ? matched.size/query.length : undefined;
		const likeness=reference ? similarity(reference,descriptor) : undefined;
		const score=text===undefined ? likeness! : likeness===undefined ? text : .45*text+.55*likeness;
		// Avoid guessing from a shared color or a weak silhouette.
		if (text!==undefined && text<.8 || likeness!==undefined && likeness<.70) continue;
		ranked.push({asset,value,evidence,score,likeness});
	}
	ranked.sort((a,b)=>b.score-a.score || a.asset.guid.localeCompare(b.asset.guid));
	const items=ranked.slice(0,Math.min(args.limit??3,3)).map(({asset,value,evidence,score,likeness})=>{
		const {descriptor,kind,width,height,dependencyHash,size,triangles,materials,shader}=value;
		return {path:asset.path,guid:asset.guid,kind,score:+score.toFixed(4),evidence,
			...(likeness!==undefined && {similarity:+likeness.toFixed(4)}),
			...(infer && {appearance:descriptor.inferred}),...(width && {width,height}),
			...(dependencyHash && {dependencyHash,size,triangles,materials,shader}),
			thumbnail:thumbnail(descriptor),...(kind==="prefab" && {placement:placement(asset)})};
	});
	return {success:true,folder,index:{scope:folder,complete:index.complete,issueCount:index.issueCount,issues:index.issues.slice(0,8)},
		match:items.length ? "ranked" : values.size>(target ? 1 : 0) ? "poor" : "no_coverage",
		items,nextOffset,coverage:{eligible:selected.length,unsupported,offset,attempted:page.length,indexed:values.size,
			rebuilt,reused,skipped:problems.length,issues:problems.slice(0,8),elapsedMs:Math.round(performance.now()-started)}};
}
