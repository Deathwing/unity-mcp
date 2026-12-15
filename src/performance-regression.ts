import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { asFailure, isObject, toolSchema, type Obj } from "./player-scenario.js";
import { canonicalMemoryProject, readMemoryFile, ProjectMemoryError } from "./project-memory-index.js";

const metrics = ["medianMs", "p95Ms", "p99Ms", "meanMs", "gpuP95Ms", "gcBytesPerFrame", "drawCallsPerFrame", "peakMemoryBytes"] as const;
type Metric = typeof metrics[number];
const label = z.string().trim().min(1).max(160);
const schema = z.strictObject({
	captures: z.array(z.strictObject({ path: z.string().min(1), revision: label.optional(), scenario: label.optional() }))
		.min(2).max(32).describe("Oldest first. Project-relative unity-mcp.cpu.v1 JSON snapshots. First is the baseline."),
	budgets: z.array(z.strictObject({ metric: z.enum(metrics), max: z.number().nonnegative().optional(),
		maxIncrease: z.number().nonnegative().optional(), maxIncreasePct: z.number().nonnegative().optional() }))
		.min(1).max(16).optional().describe("Every supplied limit must hold. Default p95Ms increase <= 10% from baseline."),
	top: z.int().min(1).max(20).optional(),
});
export const PERFORMANCE_TOOL: Tool = {
	name: "unity_performance_regression",
	description: "Find the first sampled performance regression across ordered profiler snapshots. Check budgets, compare capture settings and rank main-thread marker deltas per frame. Offline.",
	inputSchema: toolSchema(schema),
};

function samples(value: unknown, key: string, count?: number) {
	if (!Array.isArray(value) || !value.length || value.length > 1_000_000 ||
		(count !== undefined && count !== value.length) ||
		value.some(n => typeof n !== "number" || !Number.isFinite(n) || n < 0 || n > Number.MAX_SAFE_INTEGER))
		throw new Error("Invalid samples or frame count for " + key);
	return value as number[];
}
function percentile(sorted: number[], p: number) {
	const rank = (sorted.length - 1) * p;
	const i = Math.floor(rank);
	return sorted[i] + (sorted[Math.ceil(rank)] - sorted[i]) * (rank - i);
}
const mean = (a: number[]) => a.reduce((sum, n) => sum + n, 0) / a.length;
const keys = ["unityVersion", "product", "device", "platform", "graphicsApi", "scriptingBackend", "gcRecordMode", "scenario"];

function snapshot(data: unknown, scenario?: string) {
	if (!isObject(data) || data.format !== "unity-mcp.cpu.v1" || !Array.isArray(data.markers) || data.markers.length > 100_000)
		throw new Error("Expected a unity-mcp.cpu.v1 profiler comparison JSON with markers.");
	const times = samples(data.frameMs, "frameMs").sort((a, b) => a - b);
	const frames = times.length;
	const values: Partial<Record<Metric, number>> = {
		medianMs: percentile(times, .5), p95Ms: percentile(times, .95), p99Ms: percentile(times, .99), meanMs: mean(times),
	};
	if (data.counters !== undefined) {
		if (!isObject(data.counters)) throw new Error("Invalid counters.");
		const { gpuMs, gcAllocBytes, drawCalls, memoryBytes } = data.counters;
		if (gpuMs !== undefined) values.gpuP95Ms = percentile(samples(gpuMs, "gpuMs", frames).sort((a, b) => a - b), .95);
		if (gcAllocBytes !== undefined) values.gcBytesPerFrame = mean(samples(gcAllocBytes, "gcAllocBytes", frames));
		if (drawCalls !== undefined) values.drawCallsPerFrame = mean(samples(drawCalls, "drawCalls", frames));
		if (memoryBytes !== undefined) values.peakMemoryBytes = samples(memoryBytes, "memoryBytes", frames).reduce((a, b) => Math.max(a, b));
	}
	const markers = new Map<string, number>();
	for (const marker of data.markers) {
		if (!isObject(marker) || typeof marker.name !== "string" || !marker.name.trim() || marker.name.length > 4096 ||
			markers.has(marker.name) || typeof marker.selfMs !== "number" || !Number.isFinite(marker.selfMs) ||
			marker.selfMs < 0 || marker.selfMs > Number.MAX_SAFE_INTEGER)
			throw new Error("Invalid or duplicate marker.");
		markers.set(marker.name, marker.selfMs / frames);
	}
	const settings: Record<string, string> = {};
	for (const key of keys) {
		const value = key === "scenario" ? scenario : isObject(data.settings) ? data.settings[key] : undefined;
		if (typeof value === "string" && value.trim() && value.length <= 512) settings[key] = value;
	}
	return { values, settings, markers, frames };
}
type Snapshot = ReturnType<typeof snapshot>;
function costs(a: Snapshot, b: Snapshot, top: number) {
	const changes = [];
	for (const name of new Set([...a.markers.keys(), ...b.markers.keys()])) {
		const baselineMs = a.markers.get(name) ?? 0;
		const selfMs = b.markers.get(name) ?? 0;
		if (selfMs !== baselineMs) changes.push({ name: name.slice(0, 256), baselineMs, selfMs, deltaMs: selfMs - baselineMs });
	}
	changes.sort((x, y) => y.deltaMs - x.deltaMs || x.name.localeCompare(y.name));
	return { increased: changes.filter(x => x.deltaMs > 0).slice(0, top),
		decreased: changes.filter(x => x.deltaMs < 0).reverse().slice(0, top) };
}

export async function performanceRegression(args: Obj, project: string, signal?: AbortSignal): Promise<Obj> {
	let index = 0;
	try {
		const { captures, top = 5, budgets = [{ metric: "p95Ms", maxIncreasePct: 10 }] } = schema.parse(args);
		if (budgets.some(b => b.max === undefined && b.maxIncrease === undefined && b.maxIncreasePct === undefined))
			throw new Error("Each budget needs at least one limit.");
		const root = await canonicalMemoryProject(project);
		let bytes = 0;
		let baseline: Snapshot | undefined;
		let firstFailure: number | undefined;
		let lastPass: number | undefined;
		const results: Obj[] = [];
		for (const capture of captures) {
			if (!/\.json$/i.test(capture.path)) throw new Error("Expected a project-relative .json file.");
			const raw = await readMemoryFile(root, capture.path, 32 * 1024 * 1024, signal, size => {
				bytes += size;
				if (bytes > 128 * 1024 * 1024) throw new Error("Combined captures exceed 128 MiB.");
			});
			let parsed: unknown;
			try { parsed = JSON.parse(raw.toString("utf8").replace(/^\uFEFF/, "")); }
			catch { throw new Error("Invalid JSON snapshot."); }
			const current = snapshot(parsed, capture.scenario);
			baseline ??= current;
			const unknown = keys.filter(k => !current.settings[k] || !baseline!.settings[k]);
			const mismatched = keys.filter(k => !unknown.includes(k) && current.settings[k] !== baseline!.settings[k]);
			const checks = budgets.map(b => {
				const before = baseline!.values[b.metric];
				const now = current.values[b.metric];
				if (now === undefined) return { ...b, status: "unavailable" };
				if (before === undefined) {
					const failed = b.max !== undefined && now > b.max;
					const relative = b.maxIncrease !== undefined || b.maxIncreasePct !== undefined;
					return { ...b, value: now, status: failed ? "fail" : relative ? "unavailable" : "pass" };
				}
				const increase = now - before;
				const passed = (b.max === undefined || now <= b.max) &&
					(b.maxIncrease === undefined || now <= before + b.maxIncrease) &&
					(b.maxIncreasePct === undefined || now <= before * (1 + b.maxIncreasePct / 100));
				return { ...b, status: passed ? "pass" : "fail", value: now, increase,
					increasePct: before ? increase / before * 100 : null };
			});
			const status = index && mismatched.length ? "incomparable" :
				checks.some(x => x.status === "fail") ? "fail" : checks.some(x => x.status === "unavailable") ? "unavailable" : "pass";
			if (firstFailure === undefined) {
				if (status === "fail") firstFailure = index;
				if (status === "pass") lastPass = index;
			}
			results.push({ ...capture, index, status, frames: current.frames, values: current.values, checks, settings: current.settings,
				unknown, mismatched, ...(index > 0 && { markerMsPerFrame: costs(baseline, current, top) }) });
			index++;
		}
		const status = firstFailure !== undefined ? "fail" : results.every(r => r.status === "pass") ? "pass" : "inconclusive";
		return { success: true, status, results, firstFailure: firstFailure === undefined ? null : {
			index: firstFailure, ...captures[firstFailure], lastPassingSample: lastPass === undefined ? null : { index: lastPass, ...captures[lastPass] },
		}, interpretation: "Ordered samples only. Missing settings are unverified. Marker self-time changes are leads, not proof of cause." };
	} catch (error) {
		return { ...asFailure(error), ...(error instanceof ProjectMemoryError && { code: error.code }), index };
	}
}
