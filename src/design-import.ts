import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { asFailure, isObject, toolSchema, type Obj } from "./player-scenario.js";
import { readPsd } from "./design-import-psd.js";

const id = z.string().min(1).max(96).refine(s => !!s.trim() && !/\p{Cc}/u.test(s));
const options = z.strictObject({
	figma: z.record(z.string(), z.unknown()).optional().describe("Inline Figma REST FRAME or GET file nodes response (256 KiB max)."),
	layoutMode: z.enum(["anchors", "dynamic"]).optional().describe("Figma auto layout via anchors (default) or dynamic uGUI groups with hug sizing."),
	psdBase64: z.string().max(11184812).optional().describe("Layered RGB PSD instead of figma (8 MiB decoded). Map layer IDs to Sprites."),
	extractPixels: z.boolean().optional().describe("Decode unmapped PSD artwork for design_sync preview_sprites."),
	psdEffects: z.enum(["bake","merged","editable"]).optional().describe("With extractPixels: bake styles, read saved composite or return editable effectRecipe."),
	effectRecipe: z.record(z.string(),z.unknown()).optional().describe("Edited stacks returned by editable. Resend the same PSD."),
	previousEffectRecipe: z.record(z.string(),z.unknown()).optional().describe("Required to reuse unchanged editable layers with spriteMap."),
	nodeId: id.optional().describe("Select a frame in a multi-node response."),
	buttonIds: z.array(id).max(64).optional().describe("Promote painted rectangles or frames to buttons."),
	rootSizing: z.enum(["fixed", "stretchX", "stretchY", "stretch"]).optional().describe("Stretch the root to the target on selected axes. Default fixed."),
	spriteMap: z.record(id, z.string().regex(/^[0-9a-f]{32}:-?[1-9]\d{0,18}$/).refine(key => {
		const value = key.split(":")[1];
		return !!value && /^-?\d+$/.test(value) && BigInt.asIntN(64, BigInt(value)) === BigInt(value);
	})).optional().describe("Map imageRef or PSD layer IDs to Unity Sprite GUID:localFileId strings."),
});
export const DESIGN_IMPORT_TOOL: Tool = {
	name: "unity_design_import",
	description: "Convert a Figma frame or layered PSD offline for unity_design_sync. Supports dynamic Figma layouts and mapped or extracted sprites. No edits.",
	inputSchema: toolSchema(options),
};

const unit = z.number().min(0).max(1);
const side = z.number().max(100000).refine(n => Math.fround(n) > 0);
const bounds = z.object({ x: z.number(), y: z.number(), width: side, height: side });
type Bounds = z.infer<typeof bounds>;
const hidden = z.object({ visible: z.literal(false) });
const zero = z.literal(0);
const paint = z.object({
	type: z.literal("SOLID"), visible: z.literal(true).optional(), opacity: unit.default(1),
	blendMode: z.literal("NORMAL").optional(),
	color: z.object({ r: unit, g: unit, b: unit, a: unit }),
});
const image = z.object({
	type: z.literal("IMAGE"), imageRef: id, scaleMode: z.enum(["FILL", "FIT"]),
	visible: z.literal(true).optional(), opacity: unit.default(1), blendMode: z.literal("NORMAL").optional(),
	rotation: zero.optional(), filters: z.record(z.string(), zero).optional(),
});
const sizing = z.enum(["FIXED", "FILL", "HUG"]);
const align = z.enum(["MIN", "CENTER", "MAX"]);
const padding = z.number().min(0).max(100000).default(0);
const node = z.object({
	id, name: id.refine(s => !s.includes("/")), type: z.enum(["FRAME", "GROUP", "RECTANGLE", "TEXT"]),
	absoluteBoundingBox: bounds, visible: z.literal(true).optional(), opacity: unit.default(1),
	blendMode: z.enum(["NORMAL", "PASS_THROUGH"]).optional(),
	rotation: zero.optional(), isMask: z.literal(false).optional(),
	relativeTransform: z.tuple([z.tuple([z.literal(1), zero, z.number()]), z.tuple([zero, z.literal(1), z.number()])]).optional(),
	cornerRadius: zero.optional(), rectangleCornerRadii: z.array(zero).length(4).optional(),
	strokes: z.array(hidden).optional(), effects: z.array(hidden).optional(),
	fills: z.array(z.union([hidden, paint, image])).optional(),
	background: z.array(z.unknown()).optional(),
	children: z.array(z.unknown()).max(63).optional(), clipsContent: z.boolean().optional(),
	constraints: z.object({
		horizontal: z.enum(["LEFT", "CENTER", "RIGHT", "LEFT_RIGHT", "SCALE"]),
		vertical: z.enum(["TOP", "CENTER", "BOTTOM", "TOP_BOTTOM", "SCALE"]),
	}).optional(),
	layoutMode: z.enum(["NONE", "HORIZONTAL", "VERTICAL"]).default("NONE"),
	layoutWrap: z.literal("NO_WRAP").optional(), itemReverseZIndex: z.literal(false).optional(),
	layoutPositioning: z.enum(["AUTO", "ABSOLUTE"]).optional(),
	layoutGrow: z.union([zero, z.literal(1)]).optional(),
	layoutAlign: z.enum(["INHERIT", "STRETCH", "MIN", "CENTER", "MAX"]).optional(),
	layoutSizingHorizontal: sizing.optional(), layoutSizingVertical: sizing.optional(),
	primaryAxisAlignItems: z.enum(["MIN", "CENTER", "MAX", "SPACE_BETWEEN"]).default("MIN"),
	counterAxisAlignItems: align.default("MIN"),
	primaryAxisSizingMode: z.enum(["FIXED", "AUTO"]).optional(), counterAxisSizingMode: z.enum(["FIXED", "AUTO"]).optional(),
	itemSpacing: z.number().min(-100000).max(100000).default(0),
	paddingLeft: padding, paddingRight: padding, paddingTop: padding, paddingBottom: padding,
	minWidth: z.null().optional(), minHeight: z.null().optional(), maxWidth: z.null().optional(), maxHeight: z.null().optional(),
});
const caption = z.object({
	characters: z.string().max(512).refine(s => !s.includes("\0")),
	style: z.object({ fontSize: z.int().min(1).max(300), textCase: z.literal("ORIGINAL").optional() }),
	characterStyleOverrides: z.array(zero).optional(),
});

function frame({ figma, nodeId }: z.infer<typeof options>): Obj {
	if (!figma) throw new Error("Supply figma or psdBase64.");
	let root: unknown = figma;
	let selected = nodeId;
	if (isObject(figma.nodes)) {
		const keys = Object.keys(figma.nodes);
		if (!selected && keys.length === 1) selected = keys[0];
		if (!selected || !Object.hasOwn(figma.nodes, selected)) throw new Error("Select one returned frame with nodeId.");
		const entry = figma.nodes[selected];
		root = isObject(entry) && entry.document;
	}
	if (!isObject(root) || root.type !== "FRAME" || (selected && root.id !== selected))
		throw new Error("Supply a complete FRAME matching the requested ID.");
	return root;
}

function swatch(fill: z.infer<typeof paint>, opacity: number) {
	const { color: { r, g, b, a }, opacity: alpha } = fill;
	return "#" + [r, g, b, a * alpha * opacity].map(v => Math.round(v * 255).toString(16).padStart(2, "0")).join("").toUpperCase();
}

// Keep every clipping ancestor active, even through non-clipping groups.
function contains(outer: Bounds, inner: Bounds) {
	return inner.x >= outer.x && inner.y >= outer.y && inner.x + inner.width <= outer.x + outer.width &&
		inner.y + inner.height <= outer.y + outer.height;
}

type Node = z.infer<typeof node>;
type Anchors = [number, number, number, number];
const alignment = { MIN: 0, CENTER: 0.5, MAX: 1 };

// Each edge's anchor is the fraction of a parent resize applied to that edge.
function constraints(n: Node, parent: Node): Anchors {
	const b = n.absoluteBoundingBox, p = parent.absoluteBoundingBox;
	function axis(mode: string | undefined, offset: number, size: number, extent: number) {
		switch (mode) {
			case "RIGHT": case "BOTTOM": return [1, 1];
			case "CENTER": return [0.5, 0.5];
			case "LEFT_RIGHT": case "TOP_BOTTOM": return [0, 1];
			case "SCALE":
				if (offset < 0 || offset + size > extent) throw new Error("SCALE requires a layer inside its parent.");
				return [offset / extent, (offset + size) / extent];
			default: return [0, 0];
		}
	}
	const [l, r] = axis(n.constraints?.horizontal, b.x - p.x, b.width, p.width);
	const [t, bottom] = axis(n.constraints?.vertical, b.y - p.y, b.height, p.height);
	return [l, t, r, bottom];
}

function layout(parent: Node, children: Node[]) {
	const anchors = new Map<Node, Anchors>();
	if (parent.layoutMode === "NONE") return anchors;
	if (parent.type !== "FRAME") throw new Error("Auto layout requires a frame.");
	const row = parent.layoutMode === "HORIZONTAL", p = parent.absoluteBoundingBox;
	const items = children.filter(n => n.layoutPositioning !== "ABSOLUTE");
	if (!items.length) return anchors;
	const size = (n: Node) => row ? n.absoluteBoundingBox.width : n.absoluteBoundingBox.height;
	const grows = (n: Node) => (row ? n.layoutSizingHorizontal : n.layoutSizingVertical) === "FILL" || n.layoutGrow === 1;
	const start = row ? parent.paddingLeft : parent.paddingTop;
	const crossStart = row ? parent.paddingTop : parent.paddingLeft;
	const extent = size(parent) - start - (row ? parent.paddingRight : parent.paddingBottom);
	const crossExtent = (row ? p.height : p.width) - crossStart - (row ? parent.paddingBottom : parent.paddingRight);
	const free = extent - items.reduce((sum, item) => sum + size(item), 0);
	const count = items.filter(grows).length, gaps = items.length - 1;
	const mode = parent.primaryAxisAlignItems;
	const between = mode === "SPACE_BETWEEN";
	if (between && (count || !gaps)) throw new Error("SPACE_BETWEEN needs two or more fixed children.");
	const spacing = between ? free / gaps : parent.itemSpacing;
	const slack = free - spacing * gaps;
	const offset = between || count ? 0 : alignment[mode];
	let cursor = start + slack * offset, grown = 0;
	function check(actual: number, expected: number) {
		if (Math.abs(actual - expected) > 0.05) throw new Error("Auto layout bounds disagree with padding, spacing, alignment or fill sizing.");
	}
	if (count) check(slack, 0);
	for (const [i, child] of items.entries()) {
		const b = child.absoluteBoundingBox;
		const stretch = (row ? child.layoutSizingVertical : child.layoutSizingHorizontal) === "FILL" || child.layoutAlign === "STRETCH";
		const crossSize = row ? b.height : b.width;
		const cross = stretch ? 0 : alignment[child.layoutAlign && child.layoutAlign !== "INHERIT" && child.layoutAlign !== "STRETCH"
			? child.layoutAlign : parent.counterAxisAlignItems];
		check(row ? b.x - p.x : b.y - p.y, cursor);
		check(row ? b.y - p.y : b.x - p.x, crossStart + (crossExtent - crossSize) * cross);
		if (stretch) check(crossSize, crossExtent);
		const left = count ? grown / count : between ? i / gaps : offset;
		if (grows(child)) {
			check(size(child), size(items.find(grows)!));
			grown++;
		}
		const right = count ? grown / count : left, end = stretch ? 1 : cross;
		anchors.set(child, row ? [left, cross, right, end] : [cross, left, end, right]);
		cursor += size(child) + spacing;
	}
	return anchors;
}

function dynamicLayout(layer: Obj, n: Node, parent: Node | undefined, anchors: Anchors, parentLayer?: Obj) {
	const controlled = !!parent && parent.layoutMode !== "NONE";
	const row = n.layoutMode === "HORIZONTAL";
	const flow = n.layoutMode !== "NONE";
	if (flow) {
		const padding = [n.paddingLeft, n.paddingTop, n.paddingRight, n.paddingBottom];
		const main = n.primaryAxisAlignItems, cross = n.counterAxisAlignItems;
		if (!n.children?.length || main === "SPACE_BETWEEN" || !padding.every(Number.isInteger))
			throw new Error("Dynamic groups need children, integer padding and MIN, CENTER or MAX alignment.");
		layer.flow = { direction: row ? "row" : "column", padding, spacing: n.itemSpacing,
			alignment: row ? [main, cross] : [cross, main] };
	}
	if (controlled) {
		if (n.layoutPositioning === "ABSOLUTE" || (n.layoutAlign && n.layoutAlign !== "INHERIT" &&
			n.layoutAlign !== "STRETCH" && n.layoutAlign !== parent.counterAxisAlignItems))
			throw new Error("Dynamic groups require in-flow children with shared alignment.");
		delete layer.anchors;
	}
	const modes = [n.layoutSizingHorizontal, n.layoutSizingVertical].map((mode, axis) => {
		const horizontal = axis === 0;
		const grow = controlled && (horizontal === (parent.layoutMode === "HORIZONTAL") ? n.layoutGrow === 1 : n.layoutAlign === "STRETCH");
		const auto = flow && (horizontal === row ? n.primaryAxisSizingMode : n.counterAxisSizingMode) === "AUTO";
		if (controlled && (grow || mode === "FILL")) {
			if ((parentLayer?.sizing as string[] | undefined)?.[axis] === "hug")
				throw new Error("Cannot fill a hugging parent on the same axis.");
			return "fill";
		}
		if (mode === "HUG" || (!mode && auto)) {
			if (!flow && n.type !== "TEXT") throw new Error("Dynamic hug requires text or an auto layout frame.");
			if (!controlled && anchors[axis] !== anchors[axis + 2]) throw new Error("Cannot stretch and hug the same axis.");
			return "hug";
		}
		return "fixed";
	});
	if (controlled || modes.includes("hug")) layer.sizing = modes;
}

export function runDesignImport(args: Obj): Obj {
	let location = "figma";
	try {
		const { psdBase64, ...metadata } = args;
		if (Buffer.byteLength(JSON.stringify(metadata)) > 262144) throw new Error("Limit design metadata to 256 KiB.");
		if (psdBase64 !== undefined) location = "psdBase64";
		const spec = options.parse(args);
		const buttons = new Set(spec.buttonIds);
		if (buttons.size !== (spec.buttonIds?.length ?? 0)) throw new Error("Duplicate buttonIds.");
		const layers: Obj[] = [];
		const warnings = new Set(["Check sizing, order and interaction wiring in Unity."]);
		const sprites = new Map(Object.entries(spec.spriteMap ?? {}));
		const used = new Set<string>();
		const sizingMode = spec.rootSizing;
		const rootAnchors: Anchors = [0, 0, +(sizingMode === "stretchX" || sizingMode === "stretch"), +(sizingMode === "stretchY" || sizingMode === "stretch")];
		if ((spec.effectRecipe || spec.previousEffectRecipe) && spec.psdEffects !== "editable")
			throw new Error("Recipes require psdEffects editable.");
		if (spec.psdBase64 !== undefined) {
			if (spec.figma || spec.nodeId || spec.layoutMode) throw new Error("Omit Figma options when importing a PSD.");
			if (spec.psdEffects && !spec.extractPixels) throw new Error("psdEffects requires extractPixels:true.");
			return readPsd(spec.psdBase64, sprites, buttons, rootAnchors, spec.extractPixels, spec.psdEffects,
				spec.effectRecipe, spec.previousEffectRecipe);
		}
		if (spec.extractPixels !== undefined || spec.psdEffects) throw new Error("extractPixels and psdEffects require psdBase64.");
		function visit(raw: unknown, n: Node, path: string, clips: Bounds[], anchors: Anchors, parent?: Node) {
			location = path;
			if (layers.length >= 64) throw new Error("Limit the selected frame to 64 nodes including the root.");
			const { id: key, name, absoluteBoundingBox: box } = n;
			location += " (" + key + ")";
			if (layers.some(l => l.key === key)) throw new Error("Duplicate node ID.");
			if (layers.some(l => l.parent === parent?.id && l.name === name)) throw new Error("Duplicate sibling name.");
			const container = n.type === "FRAME" || n.type === "GROUP";
			if (container !== !!n.children) throw new Error("Provide children arrays for frames and groups only. Export the entire subtree.");
			if (n.children?.length && n.opacity !== 1) throw new Error("Cannot reproduce opacity across children.");
			if (clips.some(c => !contains(c, box))) throw new Error("Layer extends beyond a clipping frame.");
			const x = parent ? box.x - parent.absoluteBoundingBox.x : 0;
			const y = parent ? box.y - parent.absoluteBoundingBox.y : 0;
			if (Math.abs(x) > 100000 || Math.abs(y) > 100000) throw new Error("Offset exceeds 100000.");
			const fills = n.fills?.filter(f => f.visible !== false) ?? [];
			if (!n.fills && n.background?.length) throw new Error("Export modern fills for this background.");
			if (fills.length > 1 || (!fills.length && !container)) throw new Error("Use one visible fill or an unpainted container.");
			const button = buttons.delete(key);
			if (button && (!fills.length || n.type === "TEXT" || n.type === "GROUP"))
				throw new Error("Buttons require a painted rectangle or frame.");
			const kind = button ? "button" : n.type === "TEXT" ? "text" : fills.length ? "image" : "frame";
			const layer: Obj = { key, name, kind, x, y, width: box.width, height: box.height };
			if (parent) layer.parent = parent.id;
			if (anchors.some(Boolean)) layer.anchors = anchors;
			const fill = fills[0];
			if (fill?.type === "IMAGE") {
				if (kind === "text" || !sprites.has(fill.imageRef)) throw new Error("Map imageRef to a Sprite for images or buttons.");
				used.add(fill.imageRef);
				layer.sprite = sprites.get(fill.imageRef);
				layer.color = "#FFFFFF" + Math.round(255 * fill.opacity * n.opacity).toString(16).padStart(2, "0").toUpperCase();
				warnings.add("Use pre-cropped sprites. Unity stretches new images to their boxes without reproducing Figma FIT/FILL cropping.");
			} else if (fill) layer.color = swatch(fill, n.opacity);
			if (spec.layoutMode === "dynamic") {
				dynamicLayout(layer, n, parent, anchors, layers.find(l => l.key === parent?.id));
				warnings.add("Dynamic groups use Unity preferred sizes. Check font metrics, overflow and translated captions at target widths.");
			} else if (n.layoutSizingHorizontal === "HUG" || n.layoutSizingVertical === "HUG" ||
				n.primaryAxisSizingMode === "AUTO" || n.counterAxisSizingMode === "AUTO")
				warnings.add("Hug dimensions use their exported size. Text changes do not reflow siblings.");
			if (kind === "text") {
				const text = caption.parse(raw);
				layer.text = text.characters;
				layer.fontSize = text.style.fontSize;
				warnings.add("New text uses Unity’s built-in font and center alignment. Review typography, wrapping and clipping.");
			}
			if (n.clipsContent) warnings.add("Clipping checked at exported bounds only. No Unity masks are created.");
			layers.push(layer);
			const next = n.clipsContent ? [...clips, box] : clips;
			const children = (n.children ?? []).map((child, i) => {
				location = path + ".children[" + i + "]";
				return node.parse(child);
			});
			location = path + " (" + key + ")";
			const flow = layout(n, children);
			children.forEach((child, i) => visit(n.children![i], child, path + ".children[" + i + "]", next,
				flow.get(child) ?? constraints(child, n), n));
		}
		const root = frame(spec);
		visit(root, node.parse(root), "frame", [], rootAnchors);
		location = "spriteMap";
		if (used.size !== sprites.size) throw new Error("Unused spriteMap entry.");
		location = "buttonIds";
		if (buttons.size) throw new Error("Unknown button ID: " + [...buttons][0]);
		return { success: true, readyForPreview: true, design: { layers }, warnings: [...warnings] };
	} catch (error) {
		const failure = asFailure(error);
		return { ...failure, readyForPreview: false, location, error: failure.error.slice(0, 1024) };
	}
}
