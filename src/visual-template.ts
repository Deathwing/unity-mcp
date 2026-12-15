import type { PNG } from "pngjs";
import { z } from "zod";

const rect = z.array(z.number().min(0).max(1)).length(4)
	.refine(([x, y, w, h]) => w > 0 && h > 0 && x + w <= 1 && y + h <= 1);
export const visualTemplate = z.strictObject({
	path: z.string().max(1024).regex(/\.png$/i),
	crop: rect.optional(), region: rect.optional(),
	scales: z.array(z.number().min(0.25).max(4)).min(1).max(5).optional(),
	filter: z.enum(["nearest", "bilinear"]).optional(),
	threshold: z.number().min(0.8).max(1).optional(),
	expect: z.enum(["one", "absent"]).optional(),
});
export type TemplateCheck = z.infer<typeof visualTemplate>;
type Bounds = { x: number; y: number; width: number; height: number };
type Hit = Bounds & { scale: number; score: number };

function bounds(image: PNG, [x, y, w, h]: number[] = [0, 0, 1, 1]): Bounds {
	const left = Math.round(x * image.width), top = Math.round(y * image.height);
	return { x: left, y: top, width: Math.round((x + w) * image.width) - left, height: Math.round((y + h) * image.height) - top };
}

// Preflight every reference before any replay input. Keep only the opaque RGB
// samples and their positions. Never interpolate across the crop boundary.
function sample(image: PNG, crop: Bounds, width: number, height: number, nearest: boolean) {
	const rgb = Buffer.alloc(width * height * 3);
	const positions = new Uint32Array(width * height);
	let count = 0;
	for (let y = 0; y < height; y++) {
		const sy = Math.max(0, Math.min(crop.height - 1, (y + 0.5) * crop.height / height - 0.5));
		const y0 = nearest ? Math.round(sy) : Math.floor(sy);
		const fy = nearest ? 0 : sy - y0;
		for (let x = 0; x < width; x++) {
			const sx = Math.max(0, Math.min(crop.width - 1, (x + 0.5) * crop.width / width - 0.5));
			const x0 = nearest ? Math.round(sx) : Math.floor(sx);
			const fx = nearest ? 0 : sx - x0;
			const a = ((crop.y + y0) * image.width + crop.x + x0) * 4;
			const b = a + (fx ? 4 : 0), c = a + (fy ? image.width * 4 : 0), d = c + b - a;
			const data = image.data;
			if (Math.min(data[a + 3], data[b + 3], data[c + 3], data[d + 3]) < 240) continue;
			for (let k = 0; k < 3; k++) {
				const top = data[a + k] * (1 - fx) + data[b + k] * fx;
				const bottom = data[c + k] * (1 - fx) + data[d + k] * fx;
				rgb[3 * count + k] = Math.round(top * (1 - fy) + bottom * fy);
			}
			positions[count++] = y * width + x;
		}
	}
	if (count < 16) throw new Error("A template needs at least 16 opaque pixels at every scale.");
	return { rgb, positions, count };
}

// Alternate dark/light extremes of the strongest channel. A large area of
// background shouldn't earn a match by drowning out a small, distinctive mark.
function probes(rgb: Buffer, count: number, threshold: number) {
	const min = [255, 255, 255], max = [0, 0, 0];
	for (let i = 0; i < count * 3; i++) {
		min[i % 3] = Math.min(min[i % 3], rgb[i]);
		max[i % 3] = Math.max(max[i % 3], rgb[i]);
	}
	const range = max.map((value, i) => value - min[i]);
	const k = range.indexOf(Math.max(...range));
	const low: number[] = [], high: number[] = [];
	for (let i = 0; i < count; i++) {
		const value = rgb[i * 3 + k];
		if (value <= min[k] + range[k] / 4) low.push(i);
		else if (value >= max[k] - range[k] / 4) high.push(i);
	}
	const pairs = Math.min(12, low.length, high.length);
	const indices: number[] = [];
	let separation = 0;
	for (let i = 0; i < pairs; i++) {
		const left = low[Math.floor((i + 0.5) * low.length / pairs)];
		const right = high[Math.floor((i + 0.5) * high.length / pairs)];
		indices.push(left, right);
		for (let c = 0; c < 3; c++) separation += Math.abs(rgb[3 * left + c] - rgb[3 * right + c]);
	}
	// Triangle inequality: no uniform frame may satisfy the probe threshold.
	if (pairs < 4 || separation <= indices.length * 765 * (1 - threshold))
		throw new Error("Use a more distinctive template crop or a higher threshold. Each scale needs contrasting opaque details.");
	return indices;
}

export function prepareTemplate(image: PNG, check: TemplateCheck) {
	const crop = bounds(image, check.crop);
	const threshold = check.threshold ?? 0.93;
	const seen = new Set<string>();
	const variants = [];
	for (const scale of check.scales ?? [1]) {
		const width = Math.round(crop.width * scale), height = Math.round(crop.height * scale);
		if (width < 4 || height < 4 || width * height > 262144) throw new Error("Scaled templates need edges of at least 4 px and area up to 262144 px.");
		const key = width + "x" + height;
		if (seen.has(key)) continue;
		seen.add(key);
		const pixels = sample(image, crop, width, height, check.filter === "nearest");
		variants.push({ width, height, scale, ...pixels, probes: probes(pixels.rgb, pixels.count, threshold) });
	}
	return { check, threshold, variants };
}

export type PreparedTemplate = ReturnType<typeof prepareTemplate>;

function difference(frame: Buffer, offset: number, rgb: Buffer, i: number) {
	return Math.abs(frame[offset] - rgb[i]) + Math.abs(frame[offset + 1] - rgb[i + 1]) + Math.abs(frame[offset + 2] - rgb[i + 2]);
}

function overlaps(a: Hit, b: Hit) {
	const w = Math.min(a.x + a.width, b.x + b.width) - Math.max(a.x, b.x);
	const h = Math.min(a.y + a.height, b.y + b.height) - Math.max(a.y, b.y);
	return w > 0 && h > 0 && 2 * w * h > Math.min(a.width * a.height, b.width * b.height);
}

export function locateTemplate(frame: PNG, template: PreparedTemplate, checkBudget: () => void) {
	const { check, threshold, variants } = template;
	const region = bounds(frame, check.region);
	const expect = check.expect ?? "one";
	const info = { expect, threshold, region };
	const incomplete = (reason: string) => ({ ...info, status: "inconclusive" as const, reason });
	const hits: Hit[] = [];
	const allowed = 765 * (1 - threshold);
	let remaining = 100_000_000;
	let searched = 0;
	for (const { width, height, scale, rgb, positions, count, probes } of variants) {
		const maxX = region.x + region.width - width, maxY = region.y + region.height - height;
		if (maxX < region.x || maxY < region.y) continue;
		searched++;
		const offsets = new Uint32Array(count);
		for (let i = 0; i < count; i++) offsets[i] = 4 * (Math.floor(positions[i] / width) * frame.width + positions[i] % width);
		const limit = allowed * count, probeLimit = allowed * probes.length;
		for (let y = region.y; y <= maxY; y++) {
			checkBudget();
			for (let x = region.x; x <= maxX; x++) {
				const base = (y * frame.width + x) * 4;
				let probeError = 0;
				for (const i of probes) {
					remaining--;
					probeError += difference(frame.data, base + offsets[i], rgb, i * 3);
					if (probeError > probeLimit) break;
				}
				if (remaining < 0) return incomplete("Search limit reached. Narrow region or scales.");
				if (probeError > probeLimit) continue;
				let error = 0;
				for (let i = 0; i < count; i++) {
					if ((i & 16383) === 0) checkBudget();
					remaining--;
					error += difference(frame.data, base + offsets[i], rgb, i * 3);
					if (error > limit) break;
				}
				if (remaining < 0) return incomplete("Search limit reached. Narrow region or scales.");
				if (error > limit) continue;
				if (hits.length >= 4096) return incomplete("Too many candidate locations. Narrow region or raise threshold.");
				const score = 1 - Math.max(error / count, probeError / probes.length) / 765;
				hits.push({ x, y, width, height, scale, score });
			}
		}
	}
	if (!searched) return incomplete("No template scale fits the search region.");
	hits.sort((a, b) => b.score - a.score);
	const distinct: Hit[] = [];
	for (const hit of hits) {
		if (!distinct.some(other => overlaps(hit, other))) distinct.push(hit);
		if (distinct.length === 2) break;
	}
	const matches = distinct.map(hit => ({ ...hit, center: [(hit.x + hit.width / 2) / frame.width, (hit.y + hit.height / 2) / frame.height] }));
	const status = expect === "absent" ? (matches.length ? "mismatch" : "matched")
		: matches.length === 1 ? "matched" : matches.length ? "ambiguous" : "mismatch";
	return { ...info, status, matches, searchedScales: searched };
}
