// Photoshop object-based effects descriptors. Retain types and units
// until validation. Descriptor keys are untrusted bytes, never JS properties.
import type { Effect, RGB } from "./design-import-recipe.js";

type Descriptor = Map<string, unknown>;
type Paint = Omit<Extract<Effect,{type:"overlay"}>,"type">;

function requireStyle(valid: unknown, detail: string): asserts valid {
	if (!valid) throw new Error("Unsupported or damaged PSD style: " + detail + ". Use psdEffects merged for the saved composite.");
}

function readDescriptor(data: Buffer) {
	requireStyle(data.length <= 131072, "descriptor length");
	let pos = 0, budget = 2048;
	function take(bytes: number) {
		requireStyle(pos + bytes <= data.length, "truncated descriptor");
		pos += bytes;
		return data.subarray(pos - bytes, pos);
	}
	const count = () => take(4).readUInt32BE();
	const tag = () => take(4).toString("latin1");
	const key = () => {
		const length = count() || 4;
		requireStyle(length <= 128, "descriptor key length");
		return take(length).toString("latin1");
	};
	const skipText = () => take(count() * 2);
	function read(depth: number): unknown {
		requireStyle(depth <= 12 && --budget >= 0, "descriptor depth or count");
		const type = tag();
		switch (type) {
			case "Objc": case "GlbO": return object(depth);
			case "bool": {
				const b = take(1)[0];
				requireStyle(b <= 1, "boolean");
				return !!b;
			}
			case "long": return take(4).readInt32BE();
			case "doub": return take(8).readDoubleBE();
			case "TEXT": skipText(); return null;
			case "enum": return { unit: key(), value: key() };
			case "UntF": return { unit: tag(), value: take(8).readDoubleBE() };
			case "VlLs": {
				const n = count();
				requireStyle(n <= 128, "list length");
				return Array.from({ length:n }, () => read(depth + 1));
			}
			default: throw new Error("Unsupported PSD descriptor type: " + type);
		}
	}
	function object(depth: number) {
		skipText();
		const result: Descriptor = new Map([["", key()]]);
		const n = count();
		requireStyle(n <= 128, "object size");
		for (let i = 0; i < n; i++) {
			const k = key();
			requireStyle(!result.has(k), "duplicate descriptor key");
			result.set(k, read(depth + 1));
		}
		return result;
	}
	requireStyle(count() === 0 && count() === 16, "object effects version");
	const root = object(0);
	requireStyle(data.length - pos <= 3 && data.subarray(pos).every(b => b === 0), "trailing bytes");
	return root;
}

function unit(d: Descriptor, key: string, type: string) {
	const entry = d.get(key) as {unit: string; value: unknown} | undefined;
	requireStyle(entry?.unit === type, key + " unit");
	return entry.value;
}

function number(d: Descriptor, key: string, max: number, type?: string, min = 0) {
	const v = type ? unit(d, key, type) : d.get(key);
	requireStyle(typeof v === "number" && v >= min && v <= max, key);
	return v;
}

function flag(d: Descriptor, key: string, fallback = false) {
	if (!d.has(key)) return fallback;
	const value = d.get(key);
	requireStyle(typeof value === "boolean", key);
	return value;
}

function color(d: Descriptor, key = "Clr "): RGB {
	const entry = d.get(key);
	requireStyle(entry instanceof Map && entry.get("") === "RGBC", "RGB color");
	return ["Rd  ", "Grn ", "Bl  "].map(k => number(entry,k,255)) as RGB;
}

function blend(d: Descriptor, enabled: boolean) {
	const code = unit(d,"Md  ","BlnM");
	requireStyle(code === "Nrml" || code === "Mltp" || code === "Scrn", "blend mode");
	const mode: Paint["mode"] = code === "Nrml" ? "normal" : code === "Mltp" ? "multiply" : "screen";
	return { enabled, mode, opacity:number(d,"Opct",100,"#Prc") / 100 };
}

function shadow(p: Paint, distance: number, angle: number, radius: number, inner = false): Effect {
	requireStyle(inner || p.mode === "normal" || p.mode === "multiply" && p.rgb.every(c => c === 0), "shadow requires Normal or black Multiply");
	const radians = angle * Math.PI / 180;
	const round = (v: number) => Math.sign(v) * Math.round(Math.abs(v) + 1e-10) || 0;
	return { type:inner ? "innerShadow" : "shadow", ...p, dx: round(-distance * Math.cos(radians)), dy: round(distance * Math.sin(radians)), radius };
}

function linearContour(d: Descriptor, key = "TrnS") {
	if (d.has("Nose")) requireStyle(number(d,"Nose",100,"#Prc") === 0, "noise");
	if (d.has("Ckmt")) requireStyle(number(d,"Ckmt",100,"#Pxl") === 0, "spread");
	if (!d.has(key)) return;
	const contour = d.get(key), points = contour instanceof Map && contour.get("Crv ");
	requireStyle(Array.isArray(points) && points.length === 2 && points.every((p,i) =>
		p instanceof Map && p.get("Hrzn") === i * 255 && p.get("Vrtc") === i * 255), "nonlinear contour");
}

function gradient(d: Descriptor, enabled: boolean): Effect {
	const g = d.get("Grad"), offset = d.get("Ofst");
	const type = unit(d,"Type","GrdT");
	const kind = type === "Lnr " ? "linear" : type === "Rdl " ? "radial" :
		type === "Rflc" ? "reflected" : type === "Dmnd" ? "diamond" : undefined;
	const scale = d.has("Scl ") ? number(d,"Scl ",1000,"#Prc",1) : 100;
	requireStyle(g instanceof Map && g.get("") === "Grdn" && unit(g,"GrdF","GrdF") === "CstS" &&
		kind && flag(d,"Algn",true) && !flag(d,"Dthr") && (!g.has("Intr") || g.get("Intr") === 4096) &&
		(offset === undefined || offset instanceof Map && number(offset,"Hrzn",0,"#Prc") === 0 &&
			number(offset,"Vrtc",0,"#Prc") === 0), "use a centered linear, radial, reflected or diamond gradient");
	const colors = g.get("Clrs"), trans = g.get("Trns");
	requireStyle(Array.isArray(colors) && colors.length >= 2 && colors.length <= 8 && Array.isArray(trans) &&
		trans.length >= 2 && trans.every(v => v instanceof Map && number(v,"Opct",100,"#Prc") === 100), "gradient stops");
	const stops = colors.map(stop => {
		requireStyle(stop instanceof Map && stop.get("") === "Clrt" && unit(stop,"Type","Clry") === "UsrS" &&
			stop.get("Mdpn") === 50, "gradient midpoint or color type");
		return { at:number(stop,"Lctn",4096)/4096, rgb:color(stop) };
	});
	requireStyle(stops[0].at === 0 && stops.at(-1)?.at === 1 && stops.every((s,i) => !i || s.at > stops[i-1].at), "gradient stop order");
	if (flag(d,"Rvrs")) {
		stops.reverse();
		for (const stop of stops) stop.at = 1-stop.at;
	}
	return { type:"gradient", ...blend(d,enabled), angle:number(d,"Angl",360,"#Ang",-360), stops,
		...(kind !== "linear" && {kind}), ...(scale !== 100 && {scale}) };
}

export function styles(data: Buffer, globalAngle: number, editable = false, globalAltitude = 30): Effect[] {
	const root = readDescriptor(data), out: Effect[] = [];
	const master = flag(root,"masterFXSwitch",true);
	if (!master && !editable) return out;
	const scale = root.has("Scl ") ? number(root,"Scl ",1000,"#Prc",1) / 100 : 1;
	function px(d: Descriptor, k: string, limit: number) {
		const value = Math.round(number(d,k,4096,"#Pxl") * scale);
		requireStyle(value <= limit, k + " exceeds " + limit + "px");
		return value;
	}
	function parse(k: string, d: Descriptor, enabled: boolean): Effect {
		if (k === "ebbl") {
			requireStyle(d.get("") === "ebbl" && unit(d,"bvlT","bvlT") === "SfBL" && unit(d,"bvlS","BESl") === "InrB" &&
				!flag(d,"useTexture") && !flag(d,"useShape") && (!d.has("Sftn") || !px(d,"Sftn",32)) &&
				unit(d,"hglM","BlnM") === "Scrn" && unit(d,"sdwM","BlnM") === "Mltp", "use smooth inner bevel without texture or softening");
			linearContour(d);
			const direction = unit(d,"bvlD","BESs"), radius = px(d,"blur",32);
			requireStyle(radius && (direction === "In  " || direction === "Out "), "bevel size or direction");
			const global = flag(d,"uglg");
			return { type:"bevel", mode:"normal", opacity:1, enabled, radius, down:direction === "Out ",
				angle:global ? globalAngle : number(d,"lagl",360,"#Ang",-360),
				altitude:global ? globalAltitude : number(d,"Lald",90,"#Ang"),
				depth:number(d,"srgR",1000,"#Prc",1), highlight:color(d,"hglC"), shade:color(d,"sdwC"),
				highlightOpacity:number(d,"hglO",100,"#Prc")/100, shadeOpacity:number(d,"sdwO",100,"#Prc")/100 };
		}
		if (k === "GrFl" || k === "gradientFillMulti") {
			requireStyle(d.get("") === "GrFl", "gradient type");
			return gradient(d,enabled);
		}
		const p = { ...blend(d,enabled), rgb:color(d) };
		switch (k) {
			case "ChFX": {
				requireStyle(d.get("") === "ChFX", "satin type");
				linearContour(d,"MpgS");
				const offset = shadow(p,px(d,"Dstn",128),number(d,"lagl",360,"#Ang",-360),px(d,"blur",32),true);
				requireStyle(offset.type === "innerShadow", "satin offset");
				return { ...offset, type:"satin", invert:flag(d,"Invr") };
			}
			case "SoFi": case "solidFillMulti":
				requireStyle(d.get("") === "SoFi", "overlay type");
				return { type:"overlay", ...p };
			case "FrFX": case "frameFXMulti": {
				requireStyle(d.get("") === "FrFX" && unit(d,"PntT","FrFl") === "SClr" && !flag(d,"overprint"), "stroke type");
				const mode = unit(d,"Styl","FStl"), size = px(d,"Sz  ",16);
				requireStyle(p.mode === "normal" && size >= 1 && (mode === "OutF" || mode === "InsF" || mode === "CtrF"), "stroke mode");
				const outside = mode === "OutF" ? size : mode === "InsF" ? 0 : Math.ceil(size / 2);
				return { type:"stroke", ...p, mode:"normal", inside:size-outside, outside };
			}
			case "DrSh": case "dropShadowMulti": case "IrSh": case "innerShadowMulti": {
				const inner = k === "IrSh" || k === "innerShadowMulti";
				requireStyle(d.get("") === (inner ? "IrSh" : "DrSh") && flag(d,"layerConceals",true), "shadow type");
				linearContour(d);
				const angle = flag(d,"uglg") ? globalAngle : number(d,"lagl",360,"#Ang",-360);
				return shadow(p,px(d,"Dstn",128),angle,px(d,"blur",32),inner);
			}
			case "IrGl": case "OrGl": {
				linearContour(d);
				requireStyle(d.get("") === k && !d.has("Grad") && (!d.has("GlwT") || unit(d,"GlwT","BETE") === "SfBL") &&
					(!d.has("ShdN") || number(d,"ShdN",0,"#Prc") === 0) && (!d.has("Inpr") || number(d,"Inpr",50,"#Prc") === 50) &&
					(k === "OrGl" || !d.has("glwS") || unit(d,"glwS","IGSr") === "SrcE"), "use a soft edge glow without jitter");
				requireStyle(k === "IrGl" || p.mode === "normal" || p.mode === "screen" && p.rgb.every(v => v === 255),
					"outer glow requires Normal or white Screen");
				return { type:k === "IrGl" ? "innerGlow" : "outerGlow", ...p, radius:px(d,"blur",32) };
			}
			default: throw new Error("Unsupported PSD effect " + k + ". Use psdEffects merged.");
		}
	}
	for (const [k,v] of root) {
		if (["","masterFXSwitch","Scl "].includes(k)) continue;
		for (const d of Array.isArray(v) ? v : [v]) {
			requireStyle(d instanceof Map && d.has("enab"), k);
			const enabled = flag(d,"enab") && master;
			if (!enabled && (!editable || !flag(d,"present",true))) continue;
			let effect: Effect;
			try { effect = parse(k,d,enabled); }
			catch (error) {
				if (enabled) throw error;
				continue; // Disabled unsupported Photoshop presets remain in the PSD.
			}
			requireStyle(out.length < 8 && (editable || !out.some(e => e.type === effect.type)), "use editable for multiple effects (up to 8)");
			out.push(effect);
		}
	}
	return out;
}

// Older Photoshop documents use fixed records instead of action descriptors.
// Prefer lfx2 when both are present. lrFX can be only a compatibility copy.
export function legacyStyles(data: Buffer, globalAngle: number): Effect[] {
	const out: Effect[] = [];
	const seen = new Set<string>();
	requireStyle(data.length >= 4 && data.readUInt16BE() === 0, "lrFX version");
	const count = data.readUInt16BE(2);
	requireStyle(count >= 1 && count <= 7, "lrFX count");
	let pos = 4;
	for (let i = 0; i < count; i++) {
		requireStyle(pos+12 <= data.length && data.toString("latin1",pos,pos+4) === "8BIM", "lrFX signature");
		const key = data.toString("latin1",pos+4,pos+8), length = data.readUInt32BE(pos+8);
		pos += 12;
		requireStyle(!seen.has(key) && length >= 4 && pos+length <= data.length, "lrFX block");
		seen.add(key);
		const b = data.subarray(pos,pos+length);
		pos += length;
		const version = b.readUInt32BE();
		requireStyle(version === 0 || version === 2, "lrFX effect version");
		if (key === "cmnS") {
			requireStyle(length === 7 && b[4] === 1, "lrFX common state");
			continue;
		}
		const layout = new Map([
			["dsdw", [41,51,38]], ["isdw",[41,51,38]], ["oglw",[32,42,30]],
			["iglw",[33,43,30]], ["bevl",[58,78,55]], ["sofi",[0,34,23]]
		]).get(key);
		requireStyle(layout && length === layout[version/2] && b[layout[2]] <= 1, key);
		if (!b[layout[2]]) continue;
		requireStyle(key === "dsdw" || key === "sofi", "enabled " + key);
		const color = key === "dsdw" ? 20 : 12, blend = key === "dsdw" ? 30 : 4;
		requireStyle(b.readUInt16BE(color) === 0 && b.toString("latin1",blend,blend+4) === "8BIM", "legacy RGB paint");
		const mode = new Map<string, Paint["mode"]>([["norm","normal"],["mul ","multiply"],["scrn","screen"]]).get(b.toString("latin1",blend+4,blend+8));
		requireStyle(mode, "legacy blend mode");
		const rgb = [2,4,6].map(offset => b.readUInt16BE(color+offset) / 257) as RGB;
		if (key === "sofi") out.push({ type:"overlay", enabled:true, mode, rgb, opacity:b[22]/255 });
		else {
			const fixed = (offset: number) => b.readInt32BE(offset) / 65536;
			const angle = b[39] ? globalAngle : fixed(12), distance = fixed(16), blur = fixed(4);
			requireStyle(b[39] <= 1 && Math.abs(angle) <= 360 && distance >= 0 && distance <= 128 &&
				blur >= 0 && blur <= 32 && !fixed(8), "legacy shadow bounds");
			out.push(shadow({ enabled:true, mode, rgb, opacity:b[40]/255 },distance,angle,Math.round(blur)));
		}
	}
	requireStyle(data.length-pos <= 3 && data.subarray(pos).every(v => v === 0), "lrFX trailing bytes");
	return out;
}

type Box = { x:number; y:number; width:number; height:number };

// Separable filtering keeps the operation linear in radius, with the work
// bounded by the aggregate raster limit and style-specific radius limits.
function filter(input: Float32Array, width: number, radius: number, mode: "blur" | "max" | "min", dx = 0, dy = 0) {
	if (!radius && !dx && !dy) return input;
	const height = input.length / width;
	const weights = Array.from({length: radius * 2 + 1}, (_,i) => Math.exp(-2 * ((i - radius) / (radius || 1)) ** 2));
	const norm = weights.reduce((s,v) => s + v);
	for (const horizontal of [true,false]) {
		const out = new Float32Array(input.length);
		for (let i = 0; i < out.length; i++) {
			const c = horizontal ? i % width : Math.floor(i / width), n = horizontal ? width : height;
			let value = mode === "min" ? 1 : 0;
			for (let k = -radius; k <= radius; k++) {
				const offset = k - (horizontal ? dx : dy);
				const v = c+offset < 0 || c+offset >= n ? 0 : input[i + offset * (horizontal ? 1 : width)];
				if (mode === "blur") value += v * weights[k + radius];
				else value = mode === "max" ? Math.max(value,v) : Math.min(value,v);
			}
			out[i] = mode === "blur" ? value / norm : value;
		}
		input = out;
	}
	return input;
}

// Compute geometry independently from the raster so a spriteMap can reuse
// a previously baked Sprite without shifting or stretching its artwork.
export function effectBounds(source: Box, effects: Effect[], canvas: Box) {
	let left = 0, right = 0, top = 0, bottom = 0;
	for (const fx of effects) {
		if (!fx.enabled || !fx.opacity) continue;
		const radius = fx.type === "stroke" ? fx.outside : fx.type === "outerGlow" || fx.type === "shadow" ? fx.radius : 0;
		const dx = fx.type === "shadow" ? fx.dx : 0, dy = fx.type === "shadow" ? fx.dy : 0;
		left = Math.max(left,radius-dx);
		right = Math.max(right,radius+dx);
		top = Math.max(top,radius-dy);
		bottom = Math.max(bottom,radius+dy);
	}
	const x = Math.max(0,source.x-left), y = Math.max(0,source.y-top);
	const width = Math.min(canvas.width,source.x + source.width + right) - x;
	const height = Math.min(canvas.height,source.y + source.height + bottom) - y;
	return { x, y, width, height };
}

function gradientSampler(fx: Extract<Effect,{type:"gradient"}>, source: Box) {
	const radians = fx.angle*Math.PI/180;
	const dx = Math.cos(radians), dy = -Math.sin(radians);
	const span = (Math.abs(dx)*(source.width-1) + Math.abs(dy)*(source.height-1))*(fx.scale ?? 100)/100;
	const radius = Math.max(source.width-1,source.height-1)*(fx.scale ?? 100)/200;
	const rgb: RGB = [0,0,0];
	return (x:number,y:number) => {
		const u = x-source.x-(source.width-1)/2, v = y-source.y-(source.height-1)/2;
		const projection = u*dx + v*dy;
		const position = fx.kind === "radial" ? Math.hypot(u,v)/(radius || 1) :
			fx.kind === "diamond" ? (Math.abs(projection)+Math.abs(v*dx-u*dy))/(radius || 1) :
			fx.kind === "reflected" ? span < 1e-10 ? 0 : 2*Math.abs(projection)/span :
			span < 1e-10 ? 0.5 : 0.5 + projection/span;
		const t = Math.min(1,Math.max(0,position));
		let i = 1;
		while (i < fx.stops.length-1 && t > fx.stops[i].at) i++;
		const a = fx.stops[i-1], b = fx.stops[i], f = (t-a.at)/(b.at-a.at);
		for (let c = 0; c < 3; c++) rgb[c] = a.rgb[c] + (b.rgb[c]-a.rgb[c])*f;
		return rgb;
	};
}

// Estimate the surface normal from a smoothed silhouette. Subtract the
// illumination of a flat surface so the unraised center retains its color.
function bevel(result:Buffer, alpha:Float32Array, width:number, e:Extract<Effect,{type:"bevel"}>) {
	const height = filter(alpha,width,e.radius,"blur");
	const azimuth = e.angle*Math.PI/180, elevation = e.altitude*Math.PI/180;
	const lx = Math.cos(azimuth)*Math.cos(elevation), ly = -Math.sin(azimuth)*Math.cos(elevation), lz = Math.sin(elevation);
	const scale = (e.down ? -1 : 1)*e.radius*e.depth/100;
	for (let i=0;i<height.length;i++) {
		if (!alpha[i]) continue;
		const nx = scale*((i%width ? height[i-1] : 0) - (i%width === width-1 ? 0 : height[i+1]));
		const ny = scale*((height[i-width] ?? 0) - (height[i+width] ?? 0));
		const light = Math.max(-1,(nx*lx+ny*ly+lz)/Math.sqrt(nx*nx+ny*ny+1)-lz);
		const weight = Math.abs(light)*e.opacity*(light>0 ? e.highlightOpacity : e.shadeOpacity);
		for (let c=0;c<3;c++) {
			const v = result[4*i+c];
			const blended = light>0 ? 255-(255-v)*(255-e.highlight[c])/255 : v*e.shade[c]/255;
			result[4*i+c] = Math.round(v+(blended-v)*weight);
		}
	}
}

function satin(alpha:Float32Array, width:number, e:Extract<Effect,{type:"satin"}>) {
	const a = filter(alpha,width,e.radius,"blur",e.dx,e.dy);
	const b = filter(alpha,width,e.radius,"blur",-e.dx,-e.dy);
	const mask = new Float32Array(alpha.length);
	for (let i=0;i<mask.length;i++) {
		const difference = Math.abs(a[i]-b[i]);
		mask[i] = e.invert ? 1-difference : difference;
	}
	return mask;
}

export function bake(source: Box, rgba: Buffer, effects: Effect[], canvas: Box, remaining: number, budget: { taps:number }) {
	const { x, y, width, height } = effectBounds(source,effects,canvas);
	const count = width*height;
	requireStyle(width <= 2048 && height <= 2048 && count <= remaining, "expanded layer exceeds pixel budget");
	const active = effects.filter(e => e.enabled && e.opacity);
	// Bound actual separable-filter work across all layers, including repeated
	// effects. Even a small input can expand into a large blurred rectangle.
	for (const e of active) {
		const taps = e.type === "stroke" ? 4*(e.inside+e.outside+1) : "radius" in e ? 4*e.radius+2 : 0;
		budget.taps -= taps * count * (e.type === "satin" ? 2 : 1);
		requireStyle(budget.taps >= 0, "combined blur and stroke work exceeds budget");
	}
	const result = Buffer.alloc(count*4);
	for (let row = 0; row < source.height; row++)
		rgba.copy(result, ((source.y - y + row)*width + source.x-x)*4, row*source.width*4, (row+1)*source.width*4);
	const alpha = new Float32Array(count);
	for (let i = 0; i < count; i++) alpha[i] = result[i*4 + 3] / 255;

	// Each effect uses the original masked silhouette. Paints operate inside it
	// in list order. Outlines and backdrop effects never blur earlier shadows.
	for (const e of active) {
		if (e.type === "shadow" || e.type === "outerGlow" || e.type === "stroke" && !e.inside) continue;
		if (e.type === "bevel") {
			bevel(result,alpha,width,e);
			continue;
		}
		const mask = e.type === "stroke" ? filter(alpha,width,e.inside,"min") :
			e.type === "satin" ? satin(alpha,width,e) :
			e.type === "innerShadow" ? filter(alpha,width,e.radius,"blur",e.dx,e.dy) :
			e.type === "innerGlow" ? filter(alpha,width,e.radius,"blur") : undefined;
		const sample = e.type === "gradient" ? gradientSampler(e,source) : undefined;
		for (let i = 0; i < count; i++) {
			if (!alpha[i]) continue;
			const rgb = "rgb" in e ? e.rgb : sample!(x+i%width,y+Math.floor(i/width));
			const coverage = !mask ? 1 : e.type === "stroke" ? 1-mask[i]/alpha[i] :
				e.type === "satin" ? mask[i] : 1-mask[i];
			for (let c = 0; c < 3; c++) {
				const v = result[4*i+c], color = rgb[c], blended = e.mode === "multiply" ? v*color/255 :
					e.mode === "screen" ? 255 - (255-v)*(255-color)/255 : color;
				result[4*i+c] = Math.round(v + (blended-v)*coverage*e.opacity);
			}
		}
	}

	// Composite outlines then glows/shadows front to back. Preserve RGB in
	// fully transparent source pixels when no outer effect paints over them.
	const accumulated = new Float64Array(alpha);
	for (const stage of ["outline","backdrop"]) for (let j = active.length-1; j >= 0; j--) {
		const e = active[j];
		if (e.type !== "stroke" && e.type !== "shadow" && e.type !== "outerGlow") continue;
		if (e.type === "stroke" ? !e.outside || stage !== "outline" : stage !== "backdrop") continue;
		const mask = e.type === "stroke" ? filter(alpha,width,e.outside,"max") :
			e.type === "shadow" ? filter(alpha,width,e.radius,"blur",e.dx,e.dy) : filter(alpha,width,e.radius,"blur");
		for (let i = 0; i < count; i++) {
			const a = accumulated[i];
			if (a >= 1) continue;
			const add = e.opacity * (e.type === "stroke" ? Math.max(0,mask[i]-a) : (1-a)*mask[i]);
			if (!add) continue;
			for (let c = 0; c < 3; c++)
				result[4*i+c] = Math.round((result[4*i+c]*a + e.rgb[c]*add)/(a+add));
			accumulated[i] = a+add;
			result[4*i+3] = Math.round((a+add)*255);
		}
	}
	return { x, y, width, height, rgba: result };
}
