import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { PNG } from "pngjs";
import { runProjectMemory } from "./project-memory.js";
import { type VisualEditor } from "./project-memory-visual.js";

const guid = (i:number) => (i+1).toString(16).padStart(32,"0");
const folder = "Assets/Props";
const settings = {folder};
const name = (i:number) => "Prop_"+String((i*37+21)%100).padStart(3,"0")+".png";
async function fixture() {
	const root=await fs.mkdtemp(path.join(os.tmpdir(),"visual-"));
	await fs.mkdir(path.join(root,folder),{recursive:true});
	await fs.writeFile(path.join(root,folder+".meta"),"guid: "+guid(300)+"\n");
	async function save(file:string, data:string|Buffer, id:number) {
		const full=path.join(root,folder,file);
		await fs.writeFile(full,data);
		await fs.writeFile(full+".meta","guid: "+guid(id)+"\n");
	}
	async function search(args:Record<string,unknown>,editor?:VisualEditor) {
		const result=await runProjectMemory({action:"visual_search",visual:settings,...args},root,undefined,editor);
		assert.equal(result.success,true,JSON.stringify(result.error));
		return result as {
			items:{path:string;guid:string;similarity?:number;appearance:string[];thumbnail:{pngBase64:string};placement:{args:{sources:{assetGuid:string;assetPath:string}[]}}}[];
			match:string;coverage:{rebuilt:number;reused:number;indexed:number;skipped:number;issues:{code:string}[]};
		};
	}
	return {root,save,search};
}

const palette=[
	[226,26,32],[17,90,225],[21,194,71],[240,209,24],[249,126,25],
	[147,45,223],[36,196,205],[121,71,35],[243,57,148],[128,128,128],
];
const subjects=["drum","crate","pyramid","ring","cross","arrow","diamond","column","mountain","star"];

// Procedural, original silhouettes with no useful filenames or label metadata.
// Probe images are independently rasterized, slightly shifted and recolored.
function image(id:number,probe=false) {
	const size=probe ? 91 : 64;
	const png=new PNG({width:size,height:size});
	const rgb=palette[id%10];
	for (let i=0;i<size*size;i++) {
		const x=(i%size+.5)/size*2-1+(probe ? .024 : 0),y=(Math.floor(i/size)+.5)/size*2-1;
		const u=Math.abs(x),v=Math.abs(y),r=Math.hypot(x,y);
		const inside=[
			r<.81,Math.max(u,v)<.75,u<.48+y*.5 && v<.8,r<.82 && r>.51,
			Math.min(u,v)<.23 && Math.max(u,v)<.86,
			(x<.06 && x>-.86 && v<.18) || (x>=.06 && x<.85 && v<(.85-x)*.85),
			u+v<.87,u<.31 && v<.85,
			u<.87 && y<.55 && y>-.72+Math.abs(u-.37)*1.8,
			r<.65+.21*Math.cos(5*Math.atan2(x,y)),
		][Math.floor(id/10)];
		const p=i*4;
		for (let c=0;c<3;c++) png.data[p+c]=rgb[c]+(probe?5:0);
		png.data[p+3]=inside ? 255 : 0;
	}
	return PNG.sync.write(png);
}

// Fixed gold set, independent of rendering and ranking code. Require an
// exact shape and palette identity for both image and text acceptance.
const probes:[number,string][]=[
	[0,"red barrel"],[3,"yellow barrel"],[11,"blue crate"],[14,"orange crate"],
	[22,"green pyramid"],[27,"brown pyramid"],[33,"yellow ring"],[36,"cyan ring"],
	[44,"orange cross"],[49,"grey cross"],[55,"purple arrow"],[58,"pink arrow"],
	[66,"cyan diamond"],[61,"blue diamond"],[77,"brown column"],[72,"green column"],
	[88,"pink mountain"],[85,"purple mountain"],[99,"grey star"],[90,"red star"],
];

test("100 opaque names, 20 independent targets: compare literal, caption-assisted and image-only top three",async t=>{
	const {root,save,search}=await fixture();
	const captions:Record<string,string>={};
	for (let i=0;i<100;i++) {
		await save(name(i),image(i),i);
		captions[guid(i)]=subjects[Math.floor(i/10)];
	}
	let baseline=0,byText=0,byImage=0,reused=0;
	const times:number[]=[];
	for (const [id,query] of probes) {
		const literal=await runProjectMemory({action:"search",query,limit:3},root);
		const results=literal.assets as {items:{guid:string}[]};
		baseline+=Number(results.items.some(x=>x.guid===guid(id)));
		const begin=performance.now();
		const visual=await search({visual:{folder,pngBase64:image(id,true).toString("base64")}});
		times.push(performance.now()-begin);
		assert.equal(visual.coverage.indexed,100);
		assert.equal(visual.coverage.rebuilt,times.length===1 ? 100 : 0);
		reused+=visual.coverage.reused;
		byImage+=Number(visual.items.some(x=>x.guid===guid(id)));
		const text=await search({query,visual:{folder,captions}});
		byText+=Number(text.items.some(x=>x.guid===guid(id)));
	}
	const absent=await search({query:"red helicopter",visual:{folder,captions}});
	assert.equal(absent.match,"poor");
	assert.deepEqual(absent.items,[]);
	assert.equal(baseline,0);
	assert.ok(byImage>=19 && byText>=19,JSON.stringify({byImage,byText}));
	assert.equal(reused,1900);
	t.diagnostic(JSON.stringify({assets:100,queries:20,topThree:{baseline,byText,byImage},coldMs:Math.round(times[0]),
		warmMedianMs:Math.round(times.slice(1).sort((a,b)=>a-b)[9]),reused,absent:absent.match}));
});

test("scoped PNG cache tracks revisions and metadata, excludes reference, rejects malformed or unsafe input",async()=>{
	const {root,save,search}=await fixture();
	await save("A.png",image(1),0);
	await save("B.png",image(1,true),1);
	await save("Bad.png",Buffer.from("invalid"),2);
	const first=await search({target:guid(0)});
	assert.equal(first.items[0].guid,guid(1));
	assert.equal(first.coverage.rebuilt,2);
	assert.equal(first.coverage.skipped,1);
	assert.equal(first.coverage.issues[0].code,"INVALID_PNG");
	const a=path.join(root,folder,"A.png"), moved=path.join(root,folder,"Moved.png");
	for (const suffix of ["",".meta"]) await fs.rename(a+suffix,moved+suffix);
	const found=await search({query:"blue"});
	assert.equal(found.coverage.reused,2);
	assert.equal(found.items.find(row=>row.guid===guid(0))?.path,folder+"/Moved.png");
	await fs.writeFile(moved,image(0));
	const update=await search({query:"red"});
	assert.equal(update.coverage.rebuilt,1);
	assert.equal(update.items[0].guid,guid(0));
	assert.equal(PNG.sync.read(Buffer.from(update.items[0].thumbnail.pngBase64,"base64")).width,32);
	await fs.appendFile(moved+".meta","data: changed\n");
	assert.equal((await search({query:"red"})).coverage.rebuilt,1);
	assert.equal((await search({query:"red",visual:{folder,infer:false}})).match,"poor");
	assert.equal((await search({query:"red",force:true})).coverage.rebuilt,2);
	for (const visual of [{folder:"Assets/../Outside"},{folder:"Packages"},{folder,pngBase64:"no!"},{folder,url:"https://example.com"},
		{folder,captions:{bad:"unknown"}}]) {
		const bad=await runProjectMemory({action:"visual_search",query:"blue",visual},root);
		assert.equal(bad.success,false);
	}
	const broken=image(0);
	broken.writeUInt32BE(0x7fffffff,16);
	const invalid=await runProjectMemory({action:"visual_search",visual:{folder,pngBase64:broken.toString("base64")}},root);
	assert.equal(invalid.code,"INVALID_PNG");
	const other=await fixture();
	await other.save("A.png",image(3),0);
	assert.equal((await other.search({query:"yellow"})).coverage.rebuilt,1);
});

test("Editor opt-in follows moved prefab GUID and rebuilds only the preview with a changed imported dependency",async()=>{
	const {root,save,search}=await fixture();
	await save("A.prefab","%YAML 1.1\n--- !u!1 &1\nGameObject:\n",0);
	await save("B.prefab","%YAML 1.1\n--- !u!1 &2\nGameObject:\n",1);
	const dependencies=new Map([[guid(0),guid(5)],[guid(1),guid(6)]]);
	let renders=0;
	const editor:VisualEditor=async params=>{
		assert.equal(params.action,"thumbnails");
		return {items:(params.assets as {guid:string;path:string;dependencyHash?:string}[]).map(asset=>{
			const dependencyHash=dependencies.get(asset.guid);
			const row={guid:asset.guid,path:asset.path,dependencyHash};
			if (dependencyHash===asset.dependencyHash) return {...row,unchanged:true};
			renders++;
			const rgba=Buffer.alloc(4096,255);
			return {...row,rgba:rgba.toString("base64"),triangles:12,size:[1,1,1],materials:["Oak"]};
		})};
	};
	assert.equal((await search({query:"crate"},editor)).match,"no_coverage");
	assert.equal(renders,0);
	const options={query:"wooden crate",visual:{folder,editor:true,captions:{[guid(0)]:"timber crate"}}};
	const first=await search(options,editor);
	assert.equal(first.coverage.rebuilt,2);
	const a=path.join(root,folder,"A.prefab"),b=path.join(root,folder,"C.prefab");
	for (const suffix of ["",".meta"]) await fs.rename(a+suffix,b+suffix);
	const moved=await search(options,editor);
	assert.equal(moved.coverage.reused,2);
	assert.deepEqual(moved.items[0].placement.args.sources[0],{id:"selection",assetGuid:guid(0),assetPath:folder+"/C.prefab"});
	dependencies.set(guid(1),guid(7));
	const updated=await search(options,editor);
	assert.equal(updated.coverage.rebuilt,1);
	assert.equal(updated.coverage.reused,1);
	assert.equal(renders,3);
	const invalid=await runProjectMemory({action:"visual_search",...options},root,undefined,async()=>({items:[]}));
	assert.equal(invalid.code,"INVALID_PREVIEW");
});
