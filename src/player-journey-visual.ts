import * as fs from "node:fs/promises";
import * as path from "node:path";
import { PNG } from "pngjs";
import { assertRenderedText, renderedText, type TextCheck } from "./rendered-text.js";
import { locateTemplate, visualTemplate, type PreparedTemplate, type TemplateCheck } from "./visual-template.js";

type Obj = Record<string, unknown>;
const object = (v: unknown): v is Obj => v !== null && typeof v === "object" && !Array.isArray(v);
const text = (v: unknown): v is string => typeof v === "string" && !!v.trim() && v.length <= 160;
const selectors = ["name", "element", "className", "type", "text", "document", "scope"];
const selectorProperties = Object.fromEntries(selectors.map(s => [s, { type: "string", minLength: 1, maxLength: 160 }]));
export interface Checkpoint {
	offscreen?: { camera: string; width?: number; height?: number };
	ocr?: TextCheck;
	template?: TemplateCheck;
	name: string;
	baselinePath?: string;
	channelTolerance?: number;
	maxChangedFraction?: number;
	visibleElement?: Record<string, string>;
	requireClickable?: boolean;
}
export const checkpointSchema = {
	type: "object", required: ["name"], additionalProperties: false, properties: {
		name: { type: "string", minLength: 1, maxLength: 160 },
		ocr: { type: "object", description: "{expected,region:[x,y,w,h],minConfidence?} in normalized top-left coordinates." },
		template: { type: "object", description: "{path,crop?,region?,scales?,filter?,threshold?,expect?:one|absent}. Project PNG, normalized top-left [x,y,w,h]." },
		offscreen: { type: "object", required: ["camera"], additionalProperties: false, properties: {
			camera: { type: "string", description: "Absolute camera hierarchy path. Camera rendering excludes screen overlays." },
			width: {type:"integer", minimum:64, maximum:2048}, height: {type:"integer", minimum:64, maximum:2048},
		} },
		baselinePath: { type: "string", description: "Existing PNG under the project; never updated during playback." },
		channelTolerance: { type: "integer", minimum: 0, maximum: 255, default: 0 },
		maxChangedFraction: { type: "number", minimum: 0, maximum: 1, default: 0 },
		requireClickable: { type: "boolean", description: "Require visibleElement to receive clicks at its center." },
		visibleElement: { type: "object", minProperties: 1, additionalProperties: false, properties: selectorProperties,
			description: "Require one visible UI control whose complete imageRect is within the captured frame; uses player_ui_query as same-frame capture telemetry." },
	},
};

export function validCheckpoint(c: unknown): c is Checkpoint {
	if (!object(c) || !text(c.name) || Object.keys(c).some(k => !(Object.hasOwn(checkpointSchema.properties, k)))) return false;
	if (c.baselinePath !== undefined && (typeof c.baselinePath !== "string" || !c.baselinePath.trim())) return false;
	if (c.channelTolerance !== undefined && (!c.baselinePath || typeof c.channelTolerance !== "number" || !Number.isInteger(c.channelTolerance) || c.channelTolerance < 0 || c.channelTolerance > 255)) return false;
	if (c.maxChangedFraction !== undefined && (!c.baselinePath || typeof c.maxChangedFraction !== "number" || !Number.isFinite(c.maxChangedFraction) || c.maxChangedFraction < 0 || c.maxChangedFraction > 1)) return false;
	const v = c.visibleElement;
	if (c.offscreen !== undefined) {
		const o = c.offscreen;
		if (!object(o) || v !== undefined || typeof o.camera !== "string" || !o.camera.startsWith("/") || o.camera.length > 384 ||
			Object.keys(o).some(k => !["camera","width","height"].includes(k)) ||
			[o.width,o.height].some(d => d !== undefined && (typeof d !== "number" || !Number.isInteger(d) || d < 64 || d > 2048))) return false;
	}
	if (c.ocr !== undefined && !renderedText.safeParse(c.ocr).success) return false;
	if (c.template !== undefined && !visualTemplate.safeParse(c.template).success) return false;
	if (c.requireClickable !== undefined && (typeof c.requireClickable !== "boolean" || !v)) return false;
	return v === undefined || (object(v) && Object.keys(v).length > 0 && Object.entries(v).every(([k, value]) => selectors.includes(k) && text(value)));
}

function inProject(root: string, file: string, ...aliases: string[]) {
	const inside = [root, ...aliases].some(base => {
		const relative = path.relative(base, file);
		return relative !== ".." && !relative.startsWith(".." + path.sep) && !path.isAbsolute(relative);
	});
	if (!inside) throw new Error("Visual artifacts must be inside the scoped project.");
	return file;
}

export async function artifactsDirectory(project: string) {
	const root = await fs.realpath(project);
	let dir = root;
	for (const segment of ["Library", "UnityMCP", "Journeys"]) {
		const next = path.join(dir, segment);
		try { await fs.mkdir(next); }
		catch (err) { if ((err as NodeJS.ErrnoException).code !== "EEXIST") throw err; }
		dir = inProject(root, await fs.realpath(next));
	}
	return fs.mkdtemp(path.join(dir, "run-"));
}

export interface Baseline {
	path: string;
	image: PNG;
}

export async function loadBaseline(project: string, filename: string, cache: Map<string, Baseline>) {
	const root = await fs.realpath(project);
	const requested = inProject(root, path.resolve(project, filename), path.resolve(project));
	const file = inProject(root, await fs.realpath(requested));
	if (path.extname(file).toLowerCase() !== ".png") throw new Error("Checkpoint baselines must be PNG files.");
	const existing = cache.get(file);
	if (existing) return existing;
	try {
		const baseline = { path: file, image: PNG.sync.read(await pngBytes(file)) };
		cache.set(file, baseline);
		return baseline;
	} catch (error) {
		throw new Error("Cannot decode checkpoint baseline " + filename + ": " + (error as Error).message);
	}
}

// Bound both the compressed file and the decoded bitmap before allocating pixel buffers.
async function pngBytes(file: string) {
	if (!(await fs.lstat(file)).isFile()) throw new Error("A checkpoint needs a regular PNG file.");
	const handle = await fs.open(file, "r");
	try {
		const stat = await handle.stat();
		if (!stat.isFile() || stat.size < 33 || stat.size > 48 * 1024 * 1024) throw new Error("A checkpoint needs a regular PNG file of at most 48 MiB.");
		const header = Buffer.alloc(33);
		const read = await handle.read(header, 0, 33, 0);
		if (read.bytesRead !== 33 || header.readBigUInt64BE(0) !== 0x89504e470d0a1a0an || header.readUInt32BE(8) !== 13 || header.toString("ascii", 12, 16) !== "IHDR")
			throw new Error("Invalid checkpoint PNG header.");
		const width = header.readUInt32BE(16), height = header.readUInt32BE(20);
		if (!width || !height || width > 16384 || height > 16384 || width * height > 9_000_000) throw new Error("A checkpoint supports up to 9 million pixels with a maximum dimension of 16384.");
		// Unity captures non-interlaced, 8-bit RGB/RGBA. The same restriction on baselines bounds inflation.
		if (header[24] !== 8 || ![2, 6].includes(header[25]) || header[28] !== 0) throw new Error("Use a non-interlaced 8-bit RGB or RGBA PNG.");
		const bytes = Buffer.alloc(stat.size);
		header.copy(bytes);
		let offset = header.length;
		while (offset < bytes.length) {
			const part = await handle.read(bytes, offset, bytes.length - offset, offset);
			if (!part.bytesRead) throw new Error("Incomplete checkpoint PNG.");
			offset += part.bytesRead;
		}
		// Check the structural boundary of each chunk, including a single immutable IHDR.
		let ended = false;
		for (let cursor = header.length; cursor < bytes.length;) {
			if (cursor + 12 > bytes.length) throw new Error("Incomplete PNG chunk.");
			const kind = bytes.toString("ascii", cursor + 4, cursor + 8);
			cursor += 12 + bytes.readUInt32BE(cursor);
			if (cursor > bytes.length || kind === "IHDR") throw new Error("Invalid PNG chunk.");
			if (kind === "IEND") {
				if (cursor !== bytes.length) throw new Error("Unexpected data following PNG end.");
				ended = true;
			}
		}
		if (!ended) throw new Error("Missing PNG end.");
		return bytes;
	} finally { await handle.close(); }
}

export interface VisualRun {
	dir: string;
	thumbnails: PNG[];
	templates: Map<string, PreparedTemplate>;
}

function thumbnail(source: PNG) {
	const w = Math.min(1, 180 / source.width, 120 / source.height);
	const target = new PNG({ width: Math.max(1, Math.round(source.width * w)), height: Math.max(1, Math.round(source.height * w)) });
	for (let y = 0; y < target.height; y++) for (let x = 0; x < target.width; x++) {
		const i = 4 * (Math.floor(y / w) * source.width + Math.floor(x / w));
		source.data.copy(target.data, 4 * (y * target.width + x), i, i + 4);
	}
	return target;
}

async function contactSheet(run: VisualRun) {
	const columns = Math.min(4, run.thumbnails.length);
	const sheet = new PNG({ width: 184 * columns, height: 124 * Math.ceil(run.thumbnails.length / columns) });
	run.thumbnails.forEach((image, index) => {
		const x = index % columns * 184 + 2, y = Math.floor(index / columns) * 124 + 2;
		PNG.bitblt(image, sheet, 0, 0, image.width, image.height, x, y);
	});
	const file = path.join(run.dir, "sheet-" + run.thumbnails.length + ".png");
	await fs.writeFile(file, PNG.sync.write(sheet), { flag: "wx" });
	return file;
}

function layout(telemetry: unknown, image: PNG, requireClickable: boolean) {
	const item = object(telemetry) && telemetry.total === 1 && Array.isArray(telemetry.elements) ? telemetry.elements[0] : null;
	const rect = object(item) && object(item.imageRect) ? item.imageRect : {};
	const { x, y, width, height } = rect;
	const inBounds = item?.visible === true && typeof x === "number" && x >= 0 && typeof y === "number" && y >= 0 &&
		typeof width === "number" && width > 0 && x + width <= image.width && typeof height === "number" && height > 0 && y + height <= image.height;
	return {
		pass: inBounds && (!requireClickable || item?.clickableAtCenter === true),
		matches: object(telemetry) ? telemetry.total : undefined, visible: item?.visible, imageRect: rect,
		requireClickable, clickableAtCenter: item?.clickableAtCenter, blockedBy: item?.blockedBy, blockedByDocument: item?.blockedByDocument,
	};
}

export async function recordCheckpoint(run: VisualRun, checkpoint: Checkpoint, step: string, reference: Baseline | undefined,
	call: (command: string, params: Obj) => Promise<Obj>, checkBudget: () => void, signal?: AbortSignal, deadline?: number): Promise<Obj> {
	const stem = String(run.thumbnails.length + 1).padStart(2, "0");
	const actualPath = path.join(run.dir, stem + ".actual.png");
	const params: Obj = { outputPath: actualPath, includeInlineImage: false, allowBlank: true };
	if (checkpoint.visibleElement) params.telemetry = { command: "player_ui_query", params: { ...checkpoint.visibleElement, includeHidden: true, limit: 1 } };
	const capture = await call(checkpoint.offscreen ? "player_capture_offscreen" : "player_capture", { ...params, ...checkpoint.offscreen });
	const result = capture.result;
	const receipt: Obj = { name: checkpoint.name, step, success: false };
	if (capture.success === false || !object(result) || result.outputPath !== actualPath)
		return { ...receipt, code: capture.code ?? "CAPTURE_MISSING", error: capture.error ?? "Player did not return the requested capture." };
	if (checkpoint.offscreen) {
		if (result.source !== "offscreen-camera" || result.camera !== checkpoint.offscreen.camera || result.screenOverlaysIncluded !== false)
			return { ...receipt, code:"OFFSCREEN_UNVERIFIED", error:"The player did not confirm the requested camera render." };
		receipt.capture = { source:result.source, camera:result.camera, method:result.method, screenOverlaysIncluded:false, window:result.window };
	}
	try {
		checkBudget();
		const actual = PNG.sync.read(await pngBytes(inProject(run.dir, await fs.realpath(actualPath))));
		Object.assign(receipt, { actualPath, frame: result.frame, width: actual.width, height: actual.height });
		run.thumbnails.push(thumbnail(actual));
		if (run.thumbnails.length > 1) receipt.contactSheetPath = await contactSheet(run);
		if (checkpoint.template) {
			const prepared = run.templates.get(checkpoint.name);
			if (!prepared) throw new Error("Missing prepared template.");
			const match = locateTemplate(actual, prepared, checkBudget);
			receipt.template = { path: checkpoint.template.path, ...match };
			if (match.status !== "matched") receipt.code = "JOURNEY_TEMPLATE_" + match.status.toUpperCase();
		}
		if (checkpoint.ocr) {
			checkBudget();
			const read = await assertRenderedText(actual, checkpoint.ocr, path.join(run.dir, stem + ".ocr.png"), signal, deadline);
			receipt.ocr = read;
			if (read.status !== "matched") receipt.code = read.status === "inconclusive" ? "JOURNEY_TEXT_INCONCLUSIVE" : "JOURNEY_TEXT_MISMATCH";
		}
		if (checkpoint.visibleElement) {
			const observed = layout(result.telemetry, actual, checkpoint.requireClickable === true);
			if (result.telemetryTruncated || result.telemetryError) observed.pass = false;
			receipt.layout = { expected: checkpoint.visibleElement, ...observed, telemetryError: result.telemetryError, telemetryTruncated: result.telemetryTruncated };
			if (!observed.pass) receipt.code = "JOURNEY_LAYOUT_MISMATCH";
		}
		if (reference) {
			checkBudget();
			receipt.baselinePath = reference.path;
			const baseline = reference.image;
			if (actual.width !== baseline.width || actual.height !== baseline.height)
				return { ...receipt, code: "JOURNEY_VISUAL_MISMATCH", expected: { width: baseline.width, height: baseline.height }, observed: { width: actual.width, height: actual.height } };
			const mask = new PNG({ width: actual.width, height: actual.height });
			const channelTolerance = checkpoint.channelTolerance ?? 0;
			let changedPixels = 0;
			for (let i = 0; i < actual.data.length; i += 4) {
				if ((i & 0x3ffff) === 0) checkBudget();
				let delta = 0;
				for (let c = 0; c < 4; c++) delta = Math.max(delta, Math.abs(actual.data[i + c] - baseline.data[i + c]));
				if (delta > channelTolerance) {
					changedPixels++;
					mask.data.writeUInt32BE(0xff00ffff, i);
				}
			}
			const changedFraction = changedPixels / (actual.width * actual.height);
			Object.assign(receipt, { changedPixels, changedFraction, channelTolerance, maxChangedFraction: checkpoint.maxChangedFraction ?? 0 });
			if (changedFraction > (checkpoint.maxChangedFraction ?? 0)) {
				const diffPath = path.join(run.dir, stem + ".diff.png");
				await fs.writeFile(diffPath, PNG.sync.write(mask), { flag: "wx" });
				return { ...receipt, code: "JOURNEY_VISUAL_MISMATCH", expected: checkpoint.maxChangedFraction ?? 0, observed: changedFraction, diffPath };
			}
		}
		checkBudget();
		return { ...receipt, success: !receipt.code };
	} catch (err) {
		return { ...receipt, code: "JOURNEY_CHECKPOINT_FAILED", error: (err as Error).message };
	}
}
