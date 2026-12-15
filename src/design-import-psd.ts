import { inflateSync } from "node:zlib";
import { bake, effectBounds, legacyStyles, styles } from "./design-import-effects.js";
import { openRecipe } from "./design-import-recipe.js";
import { vectorMask } from "./design-import-vector.js";
import type { Obj } from "./player-scenario.js";

// Every variable-length field gets a view confined to its enclosing block.
// Keep channels as slices until a visible, unmapped layer needs its pixels.
class Reader {
	private offset = 0;
	constructor(private readonly data: Buffer) {}
	get left() { return this.data.length - this.offset; }
	take(bytes: number) {
		if (bytes > this.left) throw new Error("Truncated PSD block.");
		this.offset += bytes;
		return this.data.subarray(this.offset - bytes, this.offset);
	}
	byte() { return this.take(1)[0]; }
	short() { return this.take(2).readUInt16BE(); }
	long() { return this.take(4).readUInt32BE(); }
	signed() { return this.take(4).readInt32BE(); }
	tag() { return this.take(4).toString("latin1"); }
	block() { return new Reader(this.take(this.long())); }
}

interface RecordInfo {
	name: string;
	key: string;
	section: number;
	opacity: number;
	hidden: boolean;
	blend: string;
	clipping: number;
	x: number;
	y: number;
	width: number;
	height: number;
	channels: { id: number; length: number; data?: Buffer }[];
	unsupported?: string;
	customRanges: boolean;
	mask?: Buffer;
	vector?: Buffer;
	shape: boolean;
	effects?: Buffer;
	legacy?: Buffer;
	children: RecordInfo[];
}

function record(r: Reader): RecordInfo {
	const y = r.signed(), x = r.signed(), height = r.signed() - y, width = r.signed() - x;
	const count = r.short();
	if (count > 56) throw new Error("Too many PSD channels.");
	const channels = Array.from({ length: count }, () => {
		return { id: r.take(2).readInt16BE(), length: r.long() };
	});
	if (r.tag() !== "8BIM") throw new Error("Invalid PSD blend signature.");
	let blend = r.tag();
	const opacity = r.byte(), clipping = r.byte(), hidden = !!(r.byte() & 2);
	r.byte();
	const extra = r.block();
	const mask = extra.take(extra.long());
	let unsupported: string | undefined, effects: Buffer | undefined, legacy: Buffer | undefined;
	let vector: Buffer | undefined, shape = false;
	const ranges = extra.block();
	let customRanges = ranges.left % 8 !== 0 || ranges.left > 8 * 57;
	while (ranges.left && !customRanges) customRanges = ranges.long() !== 0x0000ffff || ranges.long() !== 0x0000ffff;
	const length = extra.byte();
	let name = extra.take(length).toString("latin1"), key = "", section = 0;
	extra.take((3 - length % 4) % 4);
	for (let i = 0; extra.left; i++) {
		if (extra.left < 12 && extra.left <= 3 && extra.take(extra.left).every(b => b === 0)) break;
		if (i >= 256 || !["8BIM", "8B64"].includes(extra.tag())) throw new Error("Invalid PSD layer metadata.");
		const type = extra.tag(), bytes = extra.long();
		const data = new Reader(extra.take(bytes));
		if (bytes % 2) extra.byte();
		switch (type) {
			case "lrFX":
				if (legacy) throw new Error("Duplicate legacy styles.");
				legacy = data.take(data.left);
				break;
			case "lfx2": case "lmfx": case "lfxs":
				if (effects) unsupported = "ambiguous layer effects";
				else effects = data.take(data.left);
				break;
			case "vmsk": case "vsms":
				if (vector) unsupported = "ambiguous vector masks";
				else vector = data.take(data.left);
				break;
			case "vscg": case "SoCo": case "GdFl": case "PtFl":
				shape = true;
				break;
			case "iOpa":
				if (data.left && data.byte() !== 255) unsupported = "fill opacity";
				break;
			case "luni": {
				const units = data.long();
				if (units > 97) throw new Error("PSD layer name too long.");
				name = new TextDecoder("utf-16be", { fatal: true }).decode(data.take(units * 2)).replace(/\0$/, "");
				break;
			}
			case "lyid":
				if (key || data.left !== 4) throw new Error("Duplicate or invalid PSD layer ID.");
				key = String(data.long());
				break;
			case "lsct": case "lsdk": {
				section = data.long();
				// For groups the section divider can override the record's
				// placeholder blend key. The 16-byte form ends with a subtype.
				if (data.left) {
					if ((data.left !== 8 && data.left !== 12) || data.tag() !== "8BIM")
						throw new Error("Invalid PSD section blend record.");
					const mode = data.tag();
					if (section === 1 || section === 2) blend = mode;
				}
				break;
			}
		}
	}
	return { name, key: key || "name:" + name, section, opacity, hidden, blend, clipping, x, y, width, height, channels,
		unsupported, customRanges, vector, shape, mask: mask.length ? mask : undefined, effects, legacy, children: [] };
}

function readStack(info: Reader, count: number) {
	if (!count || count > 128) throw new Error("Supply 1–128 PSD records including dividers.");
	const records = Array.from({ length: count }, () => record(info));
	// Records run back to front, the same as uGUI draw order. A group starts
	// with its bounding divider and ends with the group's named record.
	const stack: RecordInfo[][] = [[]];
	for (const item of records) {
		for (const channel of item.channels) {
			channel.data = info.take(channel.length);
			if (channel.length < 2 || channel.data.readUInt16BE() > 3) throw new Error("Invalid PSD channel block.");
		}
		if (item.section === 3) { stack.push([]); continue; }
		if (item.section) {
			if (item.section > 2 || stack.length === 1) throw new Error("Invalid PSD group.");
			item.children = stack.pop()!;
		}
		stack[stack.length - 1].push(item);
	}
	if (stack.length !== 1 || info.left > 3) throw new Error("Invalid PSD layer stack.");
	return stack[0];
}

function plane(data: Buffer, width: number, height: number) {
	const pixels = width * height, codec = data.readUInt16BE();
	const bytes = data.subarray(2);
	if (codec === 0) {
		if (bytes.length !== pixels) throw new Error("Invalid raw channel length.");
		return bytes;
	}
	if (codec === 1) {
		const input = new Reader(bytes);
		const lengths = input.take(height * 2);
		const out = Buffer.alloc(pixels);
		for (let y = 0; y < height; y++) {
			const row = new Reader(input.take(lengths.readUInt16BE(y * 2)));
			let offset = y * width;
			const end = offset + width;
			while (row.left) {
				const code = row.byte();
				if (code === 128) continue;
				const count = code < 128 ? code + 1 : 257 - code;
				if (offset + count > end) throw new Error("PackBits run overflows its row.");
				if (code < 128) row.take(count).copy(out, offset);
				else out.fill(row.byte(), offset, offset + count);
				offset += count;
			}
			if (offset !== end) throw new Error("Short PackBits row.");
		}
		if (input.left) throw new Error("Trailing PackBits bytes.");
		return out;
	}
	// PSD ZIP is one zlib stream per channel. Prediction restarts on every
	// row. Limit output before decompressing, even for very small inputs.
	const inflated = inflateSync(bytes, { maxOutputLength: pixels, info: true }) as unknown as
		{ buffer: Buffer; engine: { bytesWritten: number } };
	const out = inflated.buffer;
	if (out.length !== pixels || inflated.engine.bytesWritten !== bytes.length) throw new Error("Invalid PSD ZIP channel length.");
	if (codec === 3) {
		for (let i = 1; i < pixels; i++) if (i % width) out[i] += out[i - 1];
	}
	return out;
}

function raster(item: RecordInfo, maskBudget: { remaining:number; vector:number; subdivisions:number }, canvas:{width:number;height:number}, warnings:Set<string>) {
	const { width, height, channels } = item;
	const ids = new Set(channels.map(c => c.id));
	if (ids.size !== channels.length || ![0, 1, 2].every(id => ids.has(id)) || channels.some(c => c.id < -2 || c.id > 2) ||
		ids.has(-2) !== !!item.mask)
		throw new Error("Expected unique RGB channels and optional transparency for " + item.name);
	const rgba = Buffer.alloc(width * height * 4, 255);
	for (const channel of channels) {
		if (channel.id === -2) continue;
		const values = plane(channel.data!, width, height);
		const offset = channel.id === -1 ? 3 : channel.id;
		for (let i = 0; i < values.length; i++) rgba[i * 4 + offset] = values[i];
	}
	let saved: "shape" | "mask" | undefined;
	if (item.mask) {
		const mask = new Reader(item.mask);
		let y = mask.signed(), x = mask.signed();
		const h = mask.signed() - y, w = mask.signed() - x;
		const background = mask.byte(), flags = mask.byte();
		if ((background !== 0 && background !== 255) || flags & ~15 || flags & 8 && !item.vector || mask.left !== 2 || mask.short() !== 0)
			throw new Error("Use a basic user mask or generated vector mask without feather or density parameters.");
		if (flags & 8) saved = item.shape && ids.has(-1) ? "shape" : "mask";
		maskBudget.remaining -= w*h;
		if (w <= 0 || h <= 0 || w > 2048 || h > 2048 || maskBudget.remaining < 0)
			throw new Error("Mask dimensions exceed the PSD extraction budget.");
		const values = plane(channels.find(c => c.id === -2)!.data!,w,h);
		if (!(flags & 1)) { x -= item.x; y -= item.y; }
		const disabled = flags & 2 || saved && item.vector && item.vector.length >= 8 && (item.vector.readUInt32BE(4)&4);
		if (saved !== "shape" && !disabled) {
			for (let i = 0; i < width * height; i++) {
				const mx = i % width - x, my = Math.floor(i / width) - y;
				const intensity = mx >= 0 && my >= 0 && mx < w && my < h ? values[my*w + mx] : background;
				rgba[i*4+3] = Math.round(rgba[i*4+3] * (flags & 4 ? 255 - intensity : intensity) / 255);
			}
		}
	}
	if (item.vector) {
		vectorMask(item.vector,canvas,item,rgba,maskBudget,saved);
		warnings.add(saved === "shape" ? "Using saved vector shape pixels and transparency, including any shape stroke." :
			saved ? "Using the saved vector mask raster." : "Rasterized closed vector masks with 4×4 subpixel sampling.");
	}
	return rgba;
}

function settings(resources: Reader) {
	let angle = 120, altitude = 30, hasComposite = true;
	for (let i = 0; resources.left; i++) {
		if (i >= 4096 || resources.tag() !== "8BIM") throw new Error("Invalid PSD image resources.");
		const id = resources.short(), length = resources.byte();
		resources.take(length + ((length+1) % 2));
		const bytes = resources.long(), block = new Reader(resources.take(bytes));
		if (bytes % 2) resources.byte();
		if (id === 1037) {
			angle = block.signed();
			if (Math.abs(angle) > 360) throw new Error("Invalid global light angle.");
		}
		if (id === 1049) {
			altitude = block.long();
			if (altitude > 90) throw new Error("Invalid global light altitude.");
		}
		if (id === 1057) {
			if (block.long() !== 1) throw new Error("Unsupported PSD version info.");
			hasComposite = block.byte() === 1;
		}
	}
	return { angle, altitude, hasComposite };
}

function composite(data: Buffer, width: number, height: number, channels: number, transparent: boolean) {
	const n = width*height;
	if (channels > 4 || (transparent && channels !== 4) || width > 2048 || height > 2048 || n > 655360)
		throw new Error("Expected a composite with RGB and optional transparency, up to 2048 per side and 655360 pixels.");
	const values = plane(data,width,height*channels);
	const rgba = Buffer.alloc(n*4);
	for (let i = 0; i < n; i++) {
		const alpha = transparent ? values[n*3+i] : 255;
		rgba[4*i+3] = alpha;
		// Photoshop saves RGB composites matted against white. Layer pixels,
		// by contrast, are already straight and must never be unmatted.
		for (let c = 0; c < 3; c++) {
			const sample = values[n*c+i];
			rgba[4*i+c] = alpha ? Math.max(0, Math.round(255 + (sample-255)*255 / alpha)) : 0;
		}
	}
	return rgba.toString("base64");
}

export function readPsd(encoded: string, sprites: Map<string, string>, buttons: Set<string>, anchors: number[], extract = false,
	mode?: "bake" | "merged" | "editable", edited?: unknown, previous?: unknown): Obj {
	const data = Buffer.from(encoded, "base64");
	if (data.length > 8388608 || data.toString("base64") !== encoded) throw new Error("Supply canonical base64 for up to 8 MiB.");
	const psd = new Reader(data);
	if (psd.tag() !== "8BPS" || psd.short() !== 1 || !psd.take(6).every(b => !b)) throw new Error("Expected PSD version 1.");
	const channels = psd.short(), height = psd.long(), width = psd.long();
	if (channels < 3 || channels > 56 || !width || !height || Math.max(width, height) > 30000 || psd.short() !== 8 || psd.short() !== 3)
		throw new Error("Use an 8-bit RGB PSD.");
	psd.block(); // color mode
	const resources = psd.block();
	const prefs = mode ? settings(resources) : undefined;
	const masks = psd.block();
	if (!masks.left && mode !== "merged") throw new Error("Use a layered PSD.");
	const info = masks.left ? masks.block() : undefined;
	const count = info?.left ? info.take(2).readInt16BE() : 0;
	const stack = info && (mode !== "merged" || count !== 0) ? readStack(info,Math.abs(count)) : [];
	const compression = psd.short();
	if (compression > 3 || psd.left < (compression === 0 ? width * height * channels : compression === 1 ? height * channels * 2 : 1))
		throw new Error("Missing PSD composite image data.");

	const root: Obj = { key: "psd", name: "PSD", kind: "frame", x: 0, y: 0, width, height };
	if (anchors.some(Boolean)) root.anchors = anchors;
	const layers = [root], requiredSprites: Obj[] = [];
	const warnings = new Set<string>();
	const rasters: Obj[] = [];
	const maskBudget = { remaining:655360, vector:64000000, subdivisions:65536 };
	const budget = { taps:150000000 };
	const recipe = mode === "editable" ? openRecipe(data,edited,previous) : undefined;
	const canvas = { x: 0, y: 0, width, height };
	let pixels = 0;
	function visit(items: RecordInfo[], parent: string) {
		for (const item of items) {
			if (item.hidden) continue;
			const { key, name, x, y, width: w, height: h, opacity, section, blend } = item;
			if (layers.length >= 64) throw new Error("Limit the PSD to 63 visible layers including groups.");
			if (!name.trim() || name.length > 96 || key.length > 96 || /[\p{Cc}/]/u.test(name) ||
				layers.some(l => l.key === key || (l.parent === parent && l.name === name)))
				throw new Error("Use unique PSD layer IDs and simple, unique sibling names up to 96 characters.");
			if (item.clipping || (blend !== "norm" && !(section && blend === "pass")) || (section && opacity !== 255))
				throw new Error("Flatten clipped layers, blend modes and translucent groups first: " + name);
			if (key.startsWith("name:")) warnings.add("Some records lack lyid. Keep their globally unique names stable between exports.");
			if ((recipe || mode === "bake" && !sprites.has(key)) && item.customRanges)
				throw new Error("Custom layer blending ranges require psdEffects merged.");
			const needsBake = item.mask || item.vector || item.effects || item.legacy;
			if (extract && (recipe || !sprites.has(key)) && (item.unsupported || needsBake && (!recipe && mode !== "bake" || section)))
				throw new Error("Unsupported " + (item.unsupported ?? "mask or style") + " on " + name +
					(recipe ? ". Flatten this layer in the source or use psdEffects merged without recipes." :
						". Try psdEffects bake for basic artwork styles, merged for one saved raster or supply a mapped Sprite."));
			if (section) {
				// Group records often have empty bounds. Use document coordinates
				// throughout the stack so clipping and offsets are never inferred.
				layers.push({ key, name, parent, kind: "frame", x: 0, y: 0, width, height });
				visit(item.children, key);
				continue;
			}
			if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > width || y + h > height)
				throw new Error("Crop visible PSD artwork inside the canvas: " + name);
			const sprite = sprites.get(key);
			let bounds = { x, y, width: w, height: h };
			const readStyles = () => item.effects ? styles(item.effects,prefs!.angle,!!recipe,prefs!.altitude) :
				item.legacy ? legacyStyles(item.legacy,prefs!.angle) : [];
			const selected = recipe?.resolve(key,readStyles(),!!sprite);
			if (sprite && selected) bounds = effectBounds(item,selected,canvas);
			else if (sprite && mode === "bake" && (item.effects || item.legacy)) {
				try { bounds = effectBounds(item,readStyles(),canvas); }
				catch {
					// The Sprite is explicitly supplied. Its pixels remain authoritative.
					warnings.add("A mapped Sprite has unrecognized effects. Using original layer bounds for " + key + ".");
				}
			} else if (!sprite && extract) {
				if (rasters.length >= 32 || w > 2048 || h > 2048 || pixels + w*h > 655360)
					throw new Error("Extract at most 32 layers, 2048 per side and 655360 pixels total. Map other layers to existing Sprites.");
				let rgba = raster(item,maskBudget,canvas,warnings);
				if (selected || item.effects || item.legacy) {
					const fx = selected ?? readStyles();
					if (fx.some(e => e.enabled && e.opacity)) {
						const result = bake(item,rgba,fx,canvas,655360-pixels,budget);
						bounds = { x:result.x, y:result.y, width:result.width, height:result.height };
						rgba = result.rgba;
						warnings.add("Baked layer styles approximate Photoshop. Effects expand bounds within the canvas, including button hit areas.");
					}
				}
				pixels += bounds.width * bounds.height;
				rasters.push({ key, rgbaBase64: rgba.toString("base64") });
			} else if (!sprite) requiredSprites.push({ key, name, width: w, height: h });
			sprites.delete(key);
			layers.push({ key, name, parent, kind: buttons.delete(key) ? "button" : "image", ...bounds,
				...(sprite && { sprite }), color: "#FFFFFF" + opacity.toString(16).padStart(2, "0").toUpperCase() });
		}
	}
	if (mode === "merged") {
		if (sprites.size || buttons.size) throw new Error("Omit spriteMap and buttonIds for a flat saved composite.");
		if (!prefs?.hasComposite) throw new Error("No saved merged image. Save with Maximize Compatibility.");
		layers.push({ key:"merged", name:"Composite", parent:"psd", kind:"image", ...canvas, color:"#FFFFFFFF" });
		rasters.push({ key:"merged", rgbaBase64: composite(data.subarray(data.length-psd.left-2),width,height,channels,count < 0) });
		warnings.add("Using the saved merged image as one Sprite. No editable layers, buttons or live effects. Verify the saved composite is current.");
		if (channels === 4 && count >= 0) warnings.add("The fourth channel is not marked as merged transparency and was ignored.");
	} else visit(stack, "psd");
	if (!layers.some(l => l.kind !== "frame")) throw new Error("No visible artwork in PSD.");
	if (sprites.size || buttons.size) throw new Error("Map only visible PSD artwork IDs.");
	const recipeResult = recipe ? { effectRecipe:recipe.finish() } : {};
	if (recipe) warnings.add("Keep the original PSD and recipe together. Only supported artwork styles are editable. Verify any mapped Sprites against the previous render.");
	if (mode !== "merged" && (rasters.length || !recipe)) warnings.add(rasters.length
		? "Using saved layer pixels in sRGB. Hidden layers omitted. Text is rasterized. Layer opacity remains a Unity tint. Compare with the source."
		: "Supply cropped Sprites with effects and masks baked in, before layer opacity. PSD pixels and text are not decoded. Hidden layers are omitted.");
	if (rasters.length) return { success: true, ...recipeResult, readyForPreview: false, spriteImport: { layers, rasters }, warnings: [...warnings],
		next: "Pass spriteImport as design to unity_design_sync with action preview_sprites and spriteFolder set to an existing Assets folder." };
	if (requiredSprites.length) return { success: false, code: "INVALID_ARGS", location: "spriteMap", readyForPreview: false,
		error: "Map each visible PSD layer key to a Unity Sprite GUID:localFileId.", requiredSprites };
	return { success: true, ...recipeResult, readyForPreview: true, design: { layers }, warnings: [...warnings] };
}
