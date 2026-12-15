import { PNG } from "pngjs";
import { ProjectMemoryError, sha256 } from "./project-memory-index.js";

export function canonicalBytes(value: string) {
	const bytes = Buffer.from(value,"base64");
	if (!bytes.length || bytes.toString("base64") !== value)
		throw new ProjectMemoryError("INVALID_ARGS","Supply canonical PNG base64.");
	return bytes;
}

const side = 32;
const pixels = side*side;

// Only decode bounded, non-interlaced, single-header PNGs. Interlaced PNG
// inflation in pngjs does not have the same decoded byte limit.
export function readPng(bytes: Buffer, reserve:(pixels:number)=>void) {
	const bad = () => new ProjectMemoryError("INVALID_PNG","Expected a non-interlaced PNG up to 2048 pixels per side.");
	if (bytes.length < 45 || bytes.subarray(0,8).toString("hex") !== "89504e470d0a1a0a" ||
		bytes.readUInt32BE(8) !== 13 || bytes.toString("latin1",12,16) !== "IHDR" || bytes[28] !== 0)
		throw bad();
	const width = bytes.readUInt32BE(16), height = bytes.readUInt32BE(20);
	if (!width || !height || width>2048 || height>2048) throw bad();
	let pos = 8, ended = false;
	for (let chunks=0; pos+12 <= bytes.length && chunks<1024; chunks++) {
		const length = bytes.readUInt32BE(pos), type = bytes.toString("latin1",pos+4,pos+8);
		if (type === "IHDR" && pos !== 8 || length > bytes.length-pos-12 || type === "acTL") throw bad();
		pos += 12+length;
		if (type === "IEND") { ended = length === 0; break; }
	}
	if (!ended || pos !== bytes.length) throw bad();
	reserve(width*height);
	let data: Buffer;
	try { data = PNG.sync.read(bytes,{checkCRC:true}).data; }
	catch { throw bad(); }
	if (data.length !== width*height*4) throw bad();
	// Fit using area samples with premultiplied alpha. Transparent RGB never
	// affects the search vector, nor does it leak into contact sheets.
	const scale = side/Math.max(width,height);
	const w = Math.max(1,Math.round(width*scale)), h = Math.max(1,Math.round(height*scale));
	const rgba = Buffer.alloc(pixels*4);
	for (let y=0;y<h;y++) for (let x=0;x<w;x++) {
		const x0 = Math.floor(x*width/w), x1 = Math.max(x0+1,Math.floor((x+1)*width/w));
		const y0 = Math.floor(y*height/h), y1 = Math.max(y0+1,Math.floor((y+1)*height/h));
		let a=0, r=0, g=0, b=0;
		for (let row=y0;row<y1;row++) for (let col=x0;col<x1;col++) {
			const p=(row*width+col)*4, opacity=data[p+3];
			a+=opacity;
			r+=opacity*data[p]; g+=opacity*data[p+1]; b+=opacity*data[p+2];
		}
		if (a) {
			const i=((y+Math.floor((side-h)/2))*side+x+Math.floor((side-w)/2))*4;
			rgba[i]=Math.round(r/a); rgba[i+1]=Math.round(g/a); rgba[i+2]=Math.round(b/a);
			rgba[i+3]=Math.round(a/((x1-x0)*(y1-y0)));
		}
	}
	return {width,height,descriptor:describe(rgba)};
}

function hue(r:number,g:number,b:number) {
	const hi=Math.max(r,g,b), lo=Math.min(r,g,b), span=hi-lo;
	if (hi<35) return "black";
	if (span < Math.max(18,hi*.14)) return hi>218 ? "white" : "gray";
	const angle = (360+60*(hi===r ? (g-b)/span : hi===g ? 2+(b-r)/span : 4+(r-g)/span))%360;
	if (angle>=345 || angle<12) return "red";
	if (angle<46) return hi<180 ? "brown" : "orange";
	if (angle<72) return "yellow";
	if (angle<163) return "green";
	if (angle<197) return "cyan";
	if (angle<255) return "blue";
	if (angle<291) return "purple";
	return "pink";
}

export function describe(rgba:Buffer) {
	if (rgba.length !== 4*pixels) throw new ProjectMemoryError("BAD_PREVIEW","Invalid thumbnail size.");
	const colors = new Map<string,number>(), mean = [0,0,0];
	let mass=0, left=side, top=side, right=0, bottom=0;
	for (let i=0;i<pixels;i++) {
		const p=i*4, a=rgba[p+3]/255;
		if (!a) continue;
		const key=hue(rgba[p],rgba[p+1],rgba[p+2]);
		colors.set(key,(colors.get(key)??0)+a);
		mass+=a;
		for (let c=0;c<3;c++) mean[c]+=a*rgba[p+c];
		const x=i%side,y=Math.floor(i/side);
		left=Math.min(x,left);right=Math.max(x,right);top=Math.min(y,top);bottom=Math.max(y,bottom);
	}
	if (!mass) throw new ProjectMemoryError("EMPTY_IMAGE","Fully transparent image.");
	const w=right-left+1, h=bottom-top+1, density=mass/(w*h);
	const inferred = [...colors].filter(([,n])=>n/mass>=.18).sort((a,b)=>b[1]-a[1]).slice(0,3).map(([k])=>k);
	inferred.push(w>h*1.35 ? "wide" : h>w*1.35 ? "tall" : "compact");
	if (density>.95) inferred.push(w===h ? "square" : "rectangular");
	else if (density<.45) inferred.push("sparse");
	else if (w===h && density>.73 && density<.83) inferred.push("round");
	return {rgba,mean:mean.map(v=>v/mass),mass,inferred,hash:sha256(rgba)};
}
export type Descriptor = ReturnType<typeof describe>;

// Soft silhouette IoU plus global color and alpha-weighted spatial color.
// This is a deterministic likeness score, not a probability.
export function similarity(a:Descriptor,b:Descriptor) {
	let overlap=0, delta=0;
	for (let i=0;i<4*pixels;i+=4) {
		const common=Math.min(a.rgba[i+3],b.rgba[i+3])/255;
		overlap+=common;
		for (let c=0;c<3;c++) delta+=common*Math.abs(a.rgba[i+c]-b.rgba[i+c]);
	}
	const shape=overlap/(a.mass+b.mass-overlap);
	const color=Math.max(...a.mean.map((v,i)=>Math.abs(v-b.mean[i])))/255;
	const spatial=overlap ? delta/(overlap*3*255) : 1;
	return Math.max(0,Math.min(1, .52*shape+.23*(1-color)+.25*(1-spatial)));
}

export function thumbnail(d:Descriptor) {
	const png = new PNG({width:side,height:side});
	png.data = d.rgba;
	return {width:side,height:side,rgbaSha256:d.hash,pngBase64:PNG.sync.write(png).toString("base64")};
}
