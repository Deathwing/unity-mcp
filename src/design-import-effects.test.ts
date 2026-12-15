import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { deflateSync } from "node:zlib";
import { createHash } from "node:crypto";
import type { Effect } from "./design-import-recipe.js";
import { runDesignImport } from "./design-import.js";
import type { Obj } from "./player-scenario.js";

// Encode a complete small PSD, including typed effect descriptors and real
// channel records. Deliberately keep the saved composite distinct from layers.
const cat = (...buffers: Buffer[]) => Buffer.concat(buffers);
const tag = (text: string) => Buffer.from(text,"latin1");
const u16 = (n: number) => { const b = Buffer.alloc(2); b.writeUInt16BE(n & 65535); return b; };
const u32 = (n: number) => { const b = Buffer.alloc(4); b.writeUInt32BE(n >>> 0); return b; };
const f64 = (n: number) => { const b = Buffer.alloc(8); b.writeDoubleBE(n); return b; };
const block = (b: Buffer) => cat(u32(b.length),b);
const chunk = (id: string, value: Buffer) => cat(tag("8BIM"+id),block(value), Buffer.alloc(value.length % 2));
const id = (text: string) => cat(u32(text.length === 4 ? 0 : text.length),tag(text));
const bool = (enabled: boolean) => cat(tag("bool"),Buffer.from([+enabled]));
const unit = (key: string, value: number) => cat(tag("UntF"+key),f64(value));
const enumeration = (type: string, value: string) => cat(tag("enum"),id(type),id(value));
const desc = (key: string, fields: Record<string,Buffer>) => cat(u32(0),id(key),u32(Object.keys(fields).length),
	...Object.entries(fields).map(([field,value]) => cat(id(field),value)));
const obj = (key: string, fields: Record<string,Buffer>) => cat(tag("Objc"),desc(key,fields));
const styles = (fields: Record<string,Buffer>) => cat(u32(0),u32(16),desc("null",{ masterFXSwitch: bool(true), ...fields }));
function paint(r: number, g: number, b: number, blend = "Nrml", opacity = 100) {
	const number = (v: number) => cat(tag("doub"),f64(v));
	return { enab: bool(true), "Md  ": enumeration("BlnM",blend), Opct: unit("#Prc",opacity),
		"Clr ": obj("RGBC",{"Rd  ":number(r), "Grn ":number(g), "Bl  ":number(b)}) };
}
const overlay = obj("SoFi",paint(255,0,0));
const stroke = obj("FrFX",{ ...paint(0,255,0), Styl:enumeration("FStl","OutF"), PntT:enumeration("FrFl","SClr"), "Sz  ":unit("#Pxl",1) });
const shadow = (blur = 0) => obj("DrSh",{ ...paint(0,0,0,"Mltp",50), uglg:bool(true), lagl:unit("#Ang",0),
	Dstn:unit("#Pxl",2), blur:unit("#Pxl",blur), Ckmt:unit("#Pxl",0), Nose:unit("#Prc",0) });

function encode(raw: Buffer, width: number, codec: number) {
	if (codec === 0) return cat(u16(0),raw);
	if (codec === 1) {
		const rows = Array.from({length:raw.length / width}, (_,i) => cat(Buffer.from([width-1]),raw.subarray(i*width,(i+1)*width)));
		return cat(u16(1),...rows.map(row => u16(row.length)), ...rows);
	}
	const values = Buffer.from(raw);
	if (codec === 3) for (let i = values.length-1; i > 0; i--) if (i%width) values[i] -= values[i-1];
	return cat(u16(codec),deflateSync(values));
}

function fixture({ effect = styles({ DrSh:shadow(), SoFi:overlay, FrFX:stroke }), mask = 0, legacy = false, two = false,
	metadata = Buffer.alloc(0), large = false,
	codec = 0, available = true, transparent = true, bounds = [3,3,5,6], maskBytes = [255,128,0,255,255,255] } = {}) {
	const w = large ? 32 : 3, h = large ? 32 : 2;
	const width = large ? 40 : 10, height = large ? 40 : 9;
	if (large) bounds = [4,4,36,36];
	const resources = cat(tag("8BIM"),u16(1037),u16(0),block(u32(180)),
		tag("8BIM"),u16(1057),u16(0),block(cat(u32(1),Buffer.from([+available]),u32(0),u32(0),u32(1))),Buffer.alloc(1));
	const coords = mask & 1 ? [0,0,2,3] : [3,3,5,6];
	const maskInfo = mask < 0 ? Buffer.alloc(0) : cat(...coords.map(u32),Buffer.from([0,mask,0,0]));
	const extra = cat(block(maskInfo),u32(0),Buffer.from([3]),tag("Art"),chunk("lyid",u32(7)),metadata,
		effect.length ? chunk(legacy ? "lrFX" : "lfx2",effect) : Buffer.alloc(0));
	const channels = [-1,0,1,2,...(mask < 0 ? [] : [-2])].map(channel => {
		const raw = channel === -2 ? Buffer.from(maskBytes) : channel === -1 ?
			large ? Buffer.alloc(w*h,255) : Buffer.from([255,128,255,255,255,255]) : Buffer.alloc(w*h,[40,80,120][channel]);
		return {channel,data:encode(raw,w,codec)};
	});
	const record = (layer:Buffer) => cat(...bounds.map(u32), u16(channels.length),
		...channels.map(c => cat(u16(c.channel),u32(c.data.length))), tag("8BIMnorm"), Buffer.from([192,0,0,0]),
		block(layer));
	const back = cat(block(maskInfo),u32(0),Buffer.from([3]),tag("Mat"),chunk("lyid",u32(9)));
	const pixels = cat(...channels.map(c => c.data));
	const info = cat(u16((transparent ? -1 : 1)*(two ? 2 : 1)), ...(two ? [record(back)] : []),record(extra),
		pixels, ...(two ? [pixels] : []));
	const composite = cat(...[255,127,127,128].map(c=>Buffer.alloc(width*height,c)));
	return cat(tag("8BPS"),u16(1),Buffer.alloc(6),u16(4),u32(height),u32(width),u16(8),u16(3),u32(0),block(resources),
		block(cat(block(cat(info,Buffer.alloc(info.length%2))),u32(0))),encode(composite,width,codec));
}

// A 32px medallion on a 40px canvas. Its outer path uses cubic arcs. A
// second subpath cuts out the center before the layer styles are rendered.
function circle(radius:number,op:number) {
	const point = (x:number,y:number) => cat(...[y,x].map(v=>u32(Math.round((20+v)*16777216/40))));
	const knots = [[1,0],[0,1],[-1,0],[0,-1]].map(([x,y])=>{
		const k = 0.55228475*radius;
		return cat(u16(1),point(x*radius+y*k,y*radius-x*k),point(x*radius,y*radius),point(x*radius-y*k,y*radius+x*k));
	});
	return cat(u16(0),u16(4),u16(op),Buffer.alloc(20),...knots);
}
function vector(flags=0,op=2) {
	return cat(u32(3),u32(flags),u16(6),Buffer.alloc(24),u16(8),Buffer.alloc(24),circle(15,1),circle(5,op));
}
const emboss = (direction="In  ") => obj("ebbl",{enab:bool(true),hglM:enumeration("BlnM","Scrn"),
	hglC:paint(255,255,255)["Clr "],hglO:unit("#Prc",80),sdwM:enumeration("BlnM","Mltp"),
	sdwC:paint(0,0,0)["Clr "],sdwO:unit("#Prc",80),bvlT:enumeration("bvlT","SfBL"),bvlS:enumeration("BESl","InrB"),
	uglg:bool(false),lagl:unit("#Ang",0),Lald:unit("#Ang",30),srgR:unit("#Prc",100),blur:unit("#Pxl",3),
	bvlD:enumeration("BESs",direction),Sftn:unit("#Pxl",0),useShape:bool(false),useTexture:bool(false)});
const satin = (invert=false) => obj("ChFX",{...paint(0,0,0,"Mltp",50),Invr:bool(invert),
	lagl:unit("#Ang",180),Dstn:unit("#Pxl",3),blur:unit("#Pxl",1)});
function gradientStyle(kind="Rdl ",scale=125) {
	const list = (...items:Buffer[]) => cat(tag("VlLs"),u32(items.length),...items);
	const integer = (n:number) => cat(tag("long"),u32(n));
	const stop = (n:number) => obj("Clrt",{ "Clr ":paint(255,n?98:245,n?5:150)["Clr "], Type:enumeration("Clry","UsrS"),
		Lctn:integer(n), Mdpn:integer(50) });
	const trans = obj("TrnS",{Opct:unit("#Prc",100)});
	return obj("GrFl",{enab:bool(true),"Md  ":enumeration("BlnM","Nrml"),Opct:unit("#Prc",100),
		Type:enumeration("GrdT",kind),Angl:unit("#Ang",0),"Scl ":unit("#Prc",scale),Grad:obj("Grdn",{GrdF:enumeration("GrdF","CstS"),
			Intr:integer(4096),Clrs:list(stop(0),stop(4096)),Trns:list(trans,trans)})});
}
const medallion = () => fixture({large:true,mask:-1,two:true,codec:3,metadata:chunk("vsms",vector()),
	effect:styles({GrFl:gradientStyle(),ChFX:satin(),ebbl:emboss()})});

const request = (bytes: Buffer, psdEffects = "bake") => ({ psdBase64:bytes.toString("base64"),extractPixels:true,psdEffects });
function get(bytes: Buffer, mode = "bake") {
	const result = runDesignImport(request(bytes,mode));
	assert.equal(result.success,true,JSON.stringify(result));
	const handoff = result.spriteImport as { layers:Obj[]; rasters:{ key:string; rgbaBase64:string }[] };
	const layer = handoff.layers[1], pixels = Buffer.from(handoff.rasters[0].rgbaBase64,"base64");
	return { handoff, layer, pixels, pixel:(x:number,y:number) => {
		const offset = 4*(y*Number(layer.width)+x);
		return [...pixels.subarray(offset,offset+4)];
	} };
}
function reject(args: Obj) {
	const result = runDesignImport(args);
	assert.equal(result.success,false,JSON.stringify(result));
	assert.equal(result.design,undefined);
	assert.equal(result.spriteImport,undefined);
}

test("bake keeps the source origin while expanding artwork for stroke and shadow, with matching pixels across codecs", () => {
	const source = fixture();
	const { layer, pixel, handoff } = get(source);
	assert.deepEqual(layer,{ key:"7", parent:"psd", name:"Art", kind:"image", x:2, y:2, width:6, height:4, color:"#FFFFFFC0" });
	assert.deepEqual(pixel(1,1),[255,0,0,255]);
	assert.deepEqual(pixel(0,1),[0,255,0,255]);
	assert.deepEqual(pixel(5,2),[0,0,0,128]);
	assert.deepEqual(pixel(5,0),[0,0,0,0]);
	for (const codec of [1,2,3]) assert.deepEqual(get(fixture({codec})).handoff,handoff);
	const sprite = "b".repeat(32)+":21300000";
	const revision = runDesignImport({ ...request(source), spriteMap: {"7":sprite} });
	assert.deepEqual((revision.design as {layers: Obj[]}).layers[1], { ...layer,sprite });
	reject({ psdBase64:source.toString("base64"),extractPixels:true });
	reject({ ...request(source), extractPixels:false });
	reject({ ...request(source),psdEffects:"auto" });
});

test("mask channel multiplies original alpha while preserving RGB and respects relative, disabled and inverted flags", () => {
	const effect = Buffer.alloc(0);
	const masked = get(fixture({effect}));
	assert.deepEqual(masked.pixel(1,0),[40,80,120,64]);
	assert.deepEqual(masked.pixel(2,0),[40,80,120,0]);
	assert.deepEqual(get(fixture({effect,mask:1})).pixels,masked.pixels);
	assert.deepEqual(get(fixture({effect,mask:2})).pixel(1,0),[40,80,120,128]);
	assert.deepEqual(get(fixture({effect,mask:4})).pixel(2,0),[40,80,120,255]);
	reject(request(fixture({maskBytes:[0,1]})));
	reject(request(fixture({mask:16})));
});

test("overlay modes blend in straight RGB, disabled effects retain identical content and shadows soften at the edge", () => {
	for (const [mode,expected] of [["Mltp",[40,0,0,64]],["Scrn",[255,80,120,64]]] as const) {
		const effect = styles({ SoFi:obj("SoFi",paint(255,0,0,mode)) });
		assert.deepEqual(get(fixture({effect})).pixel(1,0),expected);
	}
	const disabled = styles({ "masterFXSwitch":bool(false), SoFi:overlay });
	assert.deepEqual(get(fixture({effect:disabled})).pixels,get(fixture({effect:Buffer.alloc(0)})).pixels);
	const effect = styles({DrSh:shadow(1)});
	const blurred = get(fixture({effect}));
	assert.ok(blurred.pixel(5,2)[3] > 0 && blurred.pixel(5,2)[3] < 128);
});

test("legacy RGB solid fill uses its own enabled flag and opacity", () => {
	const color = cat(u16(0),u16(0),u16(65535),u16(0),u16(0));
	const fill = cat(u32(2),tag("8BIMnorm"),color,Buffer.from([255,1]),color);
	const effect = cat(u16(0),u16(1),chunk("sofi",fill));
	assert.deepEqual(get(fixture({effect,legacy:true})).pixel(1,0),[0,255,0,64]);
	reject(request(fixture({effect:effect.subarray(0,-1),legacy:true})));
});

test("saved composite ignores unsupported styles only by explicit request, honors alpha convention and verifies pixel streams", () => {
	const effect = styles({ebbl:obj("ebbl",{enab:bool(true)})});
	for (const codec of [0,1,2,3]) {
		const bytes = fixture({effect,codec});
		reject(request(bytes));
		const result = get(bytes,"merged");
		assert.equal(result.layer.key,"merged");
		assert.deepEqual(result.pixel(5,5),[255,0,0,128]);
		reject(request(bytes.subarray(0,-2),"merged"));
	}
	assert.deepEqual(get(fixture({transparent:false}),"merged").pixel(0,0),[255,127,127,255]);
	reject(request(fixture({available:false}),"merged"));
	reject({ ...request(fixture(),"merged"),buttonIds:["7"] });
});

test("bad or unbounded styles never leak a partial handoff", () => {
	const bad = [u32(0),styles({SoFi:overlay}).subarray(0,20),styles({DrSh:shadow(33)}),styles({DrSh:shadow(NaN)}),
		styles({SoFi:obj("SoFi",paint(0,0,0,"Ovrl"))}),styles({FrFX:cat(tag("VlLs"),u32(10000000))}),
		styles({SoFi:cat(tag("Objc"),u32(0xffffffff))}),styles({dropShadowMulti:cat(tag("VlLs"),u32(2),shadow(),shadow())})];
	for (const effect of bad) reject(request(fixture({effect})));
});

type Recipe = {version:number; sourceSha256:string; layers:{key:string;effects:Effect[]}[]};
const editable = (source:Buffer, options:Obj = {}) => {
	const result = runDesignImport({ ...request(source,"editable"), ...options });
	assert.equal(result.success,true,JSON.stringify(result));
	return result as {effectRecipe:Recipe; spriteImport:{layers:Obj[];rasters:{key:string;rgbaBase64:string}[]}};
};
const red: Effect = { type:"overlay", enabled:true, opacity:1, mode:"normal", rgb:[255,0,0] };

test("editable stacks survive JSON, re-render from the PSD and reuse only unchanged mappings", () => {
	const source = fixture({two:true,codec:1});
	const { effectRecipe:original, spriteImport:first } = editable(source);
	assert.equal(original.sourceSha256,createHash("sha256").update(source).digest("hex"));
	assert.deepEqual(original.layers.map(l => l.key),["9","7"]);
	assert.deepEqual(first,get(source).handoff);
	const edit: Recipe = JSON.parse(JSON.stringify(original));
	assert.deepEqual(edit.layers[1].effects.map(e => e.type),["shadow","overlay","stroke"]);
	assert.deepEqual(editable(source,{effectRecipe:edit}).spriteImport,first);
	edit.layers[1].effects[0].enabled = false;
	edit.layers[1].effects.splice(1,1,{...red,rgb:[0,0,255]});
	const revised = editable(source,{effectRecipe:edit});
	assert.deepEqual(revised.effectRecipe,edit);
	assert.deepEqual(revised.spriteImport.rasters[0],first.rasters[0]);
	assert.equal(revised.spriteImport.layers[2].width,5);
	assert.deepEqual([...Buffer.from(revised.spriteImport.rasters[1].rgbaBase64,"base64").subarray(24,28)],[0,0,255,255]);
	const sprite = "1".repeat(32)+":21300000";
	const options = { effectRecipe:edit,previousEffectRecipe:original,spriteMap:{"9":sprite} };
	const mixed = editable(source,options);
	assert.deepEqual(mixed.spriteImport.rasters,[revised.spriteImport.rasters[1]]);
	assert.deepEqual(mixed.spriteImport.layers[1],{...first.layers[1],sprite});
	const all = runDesignImport({ ...request(source,"editable"), ...options,previousEffectRecipe:edit,spriteMap:{"9":sprite,"7":sprite} });
	assert.equal(all.readyForPreview,true);
	assert.deepEqual((all.design as {layers:Obj[]}).layers[2],{...revised.spriteImport.layers[2],sprite});
	reject({ ...request(source,"editable"), ...options, spriteMap:{"7":sprite} });
	reject({ ...request(source,"editable"), ...options, previousEffectRecipe:undefined });
	edit.layers[1].effects = [];
	assert.deepEqual(editable(source,{effectRecipe:edit}).spriteImport.rasters[1].rgbaBase64,first.rasters[0].rgbaBase64);
	assert.deepEqual(editable(source).spriteImport,first);
});

test("Photoshop repeated overlays preserve stack order, individual switches and disabled master settings", () => {
	const list = cat(tag("VlLs"),u32(2),overlay,obj("SoFi",{ ...paint(0,0,255),enab:bool(false) }));
	const bytes = fixture({effect:styles({solidFillMulti:list})});
	const { effectRecipe } = editable(bytes);
	for (const tag of ["lmfx","lfxs"]) {
		const alternate = Buffer.from(bytes);
		alternate.write(tag,bytes.indexOf("8BIMlfx2")+4);
		assert.deepEqual(editable(alternate).effectRecipe.layers,effectRecipe.layers);
	}
	const effects = effectRecipe.layers[0].effects;
	assert.deepEqual(effects,[red,{ ...red,rgb:[0,0,255],enabled:false }]);
	const sample = () => [...Buffer.from(editable(bytes,{effectRecipe}).spriteImport.rasters[0].rgbaBase64,"base64").subarray(0,4)];
	assert.deepEqual(sample(),[255,0,0,255]);
	effects[1].enabled = true;
	assert.deepEqual(sample(),[0,0,255,255]);
	effects.reverse();
	assert.deepEqual(sample(),[255,0,0,255]);
	const off = editable(fixture({effect:styles({masterFXSwitch:bool(false),SoFi:overlay})}));
	assert.deepEqual(off.effectRecipe.layers[0].effects,[{...red,enabled:false}]);
});

test("descriptor gradients, inner shadows and inner and outer glows use source alpha", () => {
	const list = (...items:Buffer[]) => cat(tag("VlLs"),u32(items.length),...items);
	const integer = (n:number) => cat(tag("long"),u32(n));
	const stop = (n:number) => obj("Clrt",{ "Clr ":paint(n?0:255,0,n?255:0)["Clr "], Type:enumeration("Clry","UsrS"),
		Lctn:integer(n), Mdpn:integer(50) });
	const trans = obj("TrnS",{Opct:unit("#Prc",100)});
	const GrFl = obj("GrFl",{enab:bool(true),"Md  ":enumeration("BlnM","Nrml"),Opct:unit("#Prc",100),
		Type:enumeration("GrdT","Lnr "),Angl:unit("#Ang",0),Grad:obj("Grdn",{GrdF:enumeration("GrdF","CstS"),
			Intr:integer(4096),Clrs:list(stop(0),stop(4096)),Trns:list(trans,trans)})});
	const IrGl = obj("IrGl",{...paint(255,255,255,"Scrn"),blur:unit("#Pxl",1),glwS:enumeration("IGSr","SrcE")});
	const OrGl = obj("OrGl",{...paint(255,255,255,"Scrn"),blur:unit("#Pxl",1)});
	const IrSh = obj("IrSh",{...paint(0,0,0,"Mltp"),blur:unit("#Pxl",0),uglg:bool(true),Dstn:unit("#Pxl",1)});
	const gradient = get(fixture({effect:styles({GrFl})}),"editable");
	assert.deepEqual(gradient.pixel(0,1),[255,0,0,255]);
	assert.deepEqual(gradient.pixel(1,1),[128,0,128,255]);
	assert.deepEqual(gradient.pixel(2,1),[0,0,255,255]);
	const light = get(fixture({effect:styles({IrGl,OrGl})}),"editable");
	assert.ok(light.pixel(1,1)[0] > 40);
	assert.ok(light.pixel(0,1)[3] > 0);
	assert.deepEqual(light.pixel(0,1).slice(0,3),[255,255,255]);
	const shade = get(fixture({effect:styles({IrSh})}),"editable");
	assert.deepEqual(shade.pixel(0,1),[0,0,0,255]);
	assert.deepEqual(shade.pixel(1,1),[40,80,120,255]);
	const stack = editable(fixture({effect:styles({GrFl,IrGl,OrGl,IrSh})}));
	assert.deepEqual(stack.effectRecipe.layers[0].effects.map(e => e.type),["gradient","innerGlow","outerGlow","innerShadow"]);
});

test("fail closed for stale PSD, mismatched layer IDs, unbounded and unknown edits", () => {
	const source = fixture({two:true});
	const args = request(source,"editable");
	const {effectRecipe:recipe} = editable(source);
	const [a,b] = recipe.layers;
	reject({...request(fixture({two:true,codec:1}),"editable"),effectRecipe:recipe});
	reject({...request(source),effectRecipe:recipe});
	reject({effectRecipe:recipe});
	for (const patch of [{version:2},{layers:[a]},{layers:[a,b,b]},{layers:[a,a]},{layers:[b,a]},
		{layers:[a,{...b,x:5}]},{path:"other"},{sourceSha256:"f".repeat(64)}]) {
		reject({...args,effectRecipe:{...recipe,...patch}});
	}
	for (const effects of [Array(9).fill(red),[{...red,opacity:1.1}],[{...red,type:"unknown"}],
		[{...red,rgb:[0,0,256]}],[{...red,enabled:0}],[{...red,type:"stroke",inside:12,outside:12}],
		[{...red,type:"shadow",dx:129,dy:0,radius:1}],[{...red,mode:"multiply",type:"outerGlow",radius:1}],
		[{type:"gradient",angle:0,enabled:true,opacity:1,mode:"normal",stops:[]}],[{...red,extra:"x".repeat(65536)}]]) {
		reject({...args,effectRecipe:{...recipe,layers:[a,{...b,effects}]}});
	}
});

test("document-space cubic paths cut a ring with antialiasing and preserve the original layer offset", () => {
	const build = (data:Buffer) => fixture({large:true,mask:-1,effect:Buffer.alloc(0),metadata:chunk("vmsk",data)});
	const ring = get(build(vector()),"editable");
	assert.deepEqual([ring.layer.x,ring.layer.y,ring.layer.width,ring.layer.height],[4,4,32,32]);
	assert.equal(ring.pixel(0,0)[3],0);
	assert.equal(ring.pixel(16,16)[3],0);
	assert.equal(ring.pixel(16,7)[3],255);
	assert.ok(ring.pixels.some((v,i)=>i%4===3 && v>0 && v<255));
	const inverted = get(build(vector(1)));
	assert.equal(inverted.pixel(0,0)[3],255);
	assert.equal(inverted.pixel(16,7)[3],0);
	assert.equal(get(build(vector(4))).pixel(0,0)[3],255);
	assert.equal(get(build(vector(0,0))).pixel(16,16)[3],0);
	assert.equal(get(build(vector(0,-1))).pixel(16,16)[3],0);
	assert.equal(get(build(vector(0,1))).pixel(16,16)[3],255);
	assert.equal(get(build(vector(0,3))).pixel(16,7)[3],0);
	const subtract = vector().subarray(0,190);
	subtract.writeUInt16BE(2,64);
	assert.equal(get(build(subtract)).pixel(0,0)[3],255);
	assert.equal(get(build(subtract)).pixel(16,16)[3],0);
	for (const invalid of [vector(8),vector(0,4),vector().subarray(0,90),Buffer.alloc(27000)]) reject(request(build(invalid),"editable"));
	const open = vector();
	open.writeUInt16BE(3,60);
	reject(request(build(open)));
	reject({...request(build(vector())),psdEffects:undefined});
});

test("saved vector shape coverage does not multiply antialiased edge alpha twice", () => {
	const metadata = chunk("vsms",vector());
	const cached = {mask:8,effect:Buffer.alloc(0),metadata};
	assert.equal(get(fixture(cached)).pixel(1,0)[3],64);
	const shape = { ...cached,metadata:cat(metadata,chunk("SoCo",cat(u32(16),desc("null",{"Clr ":paint(40,80,120)["Clr "]})))) };
	assert.equal(get(fixture(shape)).pixel(1,0)[3],128);
	reject(request(fixture({...shape,maskBytes:[1]})));
	reject(request(fixture({...cached,metadata:cat(metadata,metadata)})));
});

test("smooth bevel direction and satin inversion change interior illumination without changing alpha", () => {
	const render = (fields: Record<string,Buffer>) => get(fixture({large:true,mask:-1,effect:styles(fields)}),"editable");
	const up = render({ebbl:emboss()}), down = render({ebbl:emboss("Out ")});
	assert.ok(up.pixel(31,15)[0]>40 && up.pixel(0,15)[0]<40);
	assert.ok(down.pixel(31,15)[0]<40 && down.pixel(0,15)[0]>40);
	assert.deepEqual(up.pixel(16,16),[40,80,120,255]);
	const bright = render({ChFX:satin()}), dark = render({ChFX:satin(true)});
	assert.deepEqual(bright.pixel(16,16),[40,80,120,255]);
	assert.deepEqual(dark.pixel(16,16),[20,40,60,255]);
	assert.deepEqual(bright.pixel(1,16),[20,40,60,255]);
	assert.deepEqual(dark.pixel(1,16),[40,80,120,255]);
});

test("radial, diamond and reflected gradients retain geometry and scale through recipe edits", () => {
	const render = (kind:string, scale=100) => get(fixture({large:true,mask:-1,effect:styles({GrFl:gradientStyle(kind,scale)})}),"editable");
	const radial = render("Rdl "), diamond = render("Dmnd"), reflected = render("Rflc");
	assert.ok(radial.pixel(10,10)[1]>diamond.pixel(10,10)[1]);
	assert.deepEqual(reflected.pixel(0,10),reflected.pixel(31,10));
	assert.deepEqual(reflected.pixel(16,0),reflected.pixel(16,15));
	assert.ok(render("Rdl ",200).pixel(10,10)[1]>radial.pixel(10,10)[1]);
	const source = medallion();
	const {effectRecipe,spriteImport} = editable(source);
	const [gradient,fold,bevel] = effectRecipe.layers[1].effects;
	assert.ok(gradient.type === "gradient" && gradient.kind === "radial" && gradient.scale === 125);
	assert.ok(fold.type === "satin" && !fold.invert);
	assert.ok(bevel.type === "bevel" && !bevel.down);
	assert.deepEqual(editable(source,{effectRecipe}).spriteImport,spriteImport);
	gradient.kind = "diamond";
	gradient.scale = 75;
	fold.invert = true;
	bevel.down = true;
	const changed = editable(source,{effectRecipe});
	assert.notDeepEqual(changed.spriteImport.rasters[1],spriteImport.rasters[1]);
	assert.deepEqual(changed.spriteImport.rasters[0],spriteImport.rasters[0]);
	for (const invalid of [{...gradient,kind:"unknown"},{...gradient,scale:0},{...fold,invert:1},
		{...bevel,depth:1001},{...bevel,radius:0},{...bevel,highlight:[0,0,500]}]) {
		reject({...request(source,"editable"),effectRecipe:{...effectRecipe,layers:[effectRecipe.layers[0],{key:"7",effects:[invalid]}]}});
	}
});
