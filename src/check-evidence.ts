import { z } from "zod";
import { ProjectMemoryError, type ProjectAsset } from "./project-memory-index.js";

const name = z.string().min(1).max(512).refine(value => value.trim() === value);
const mode = z.enum(["edit", "play"]);
const unfiltered = {
	success: z.literal(true).optional(), error: z.null().optional(), truncated: z.literal(false).optional(),
	filter: z.literal("").optional(), failuresOnly: z.literal(false).optional(),
	passedCount: z.literal(0).optional(), resultsOmitted: z.literal(0).optional(),
};
function complete(payload: Record<string, unknown>) {
	return !["exactNames", "excludeNames", "excludeCategories", "excluded", "staleSources", "unmatchedNames",
		"ambiguousNames", "argWarnings"].some(key => Object.hasOwn(payload, key));
}
const refusal = "Use an unfiltered Unity test list or completed run without warnings or stale sources.";
export const testList = z.looseObject({
	...unfiltered, mode, count: z.int(),
	tests: z.array(z.object({ fullName: name, assembly: z.string().max(512), isExplicit: z.boolean() })).min(1).max(4096),
}).refine(complete, refusal).refine(list => list.count === list.tests.length, "Test count does not match list.");

export const testRun = z.looseObject({
	...unfiltered, mode: mode.optional(), status: z.literal("completed").optional(),
	summary: z.object({ total: z.int(), passed: z.int().optional(), failed: z.int().optional(),
		skipped: z.int().optional(), inconclusive: z.int().optional() }).optional(),
	results: z.array(z.object({ fullName: name, status: z.enum(["Passed", "Failed", "Skipped", "Inconclusive"]),
		durationMs: z.number().nonnegative().optional() })).min(1).max(4096),
}).refine(complete, refusal).refine(run => !run.summary || Object.entries(run.summary).every(([key, count]) =>
	count === (key === "total" ? run.results.length : run.results.filter(row => row.status.toLowerCase() === key).length)),
	"Run summary does not match results. Use the complete run with failuresOnly:false.");

export function invalid(message: string): never {
	throw new ProjectMemoryError("INVALID_ARGS", message);
}

// Use the nearest assembly boundary. A broken or ambiguous nested definition
// must not silently route its scripts to the parent assembly.
export function assemblyLookup(assets: ProjectAsset[]) {
	const folders = new Map<string, ProjectAsset | null>();
	const names = new Map<string, ProjectAsset | null>();
	const guids = new Map<string, ProjectAsset | null>();
	function add(map: typeof folders, key: string, asset: ProjectAsset) {
		map.set(key, map.has(key) ? null : asset);
	}
	for (const asset of assets) {
		if (asset.guid) add(guids, asset.guid, asset);
		if (asset.directory || !/\.asm(def|ref)$/i.test(asset.path)) continue;
		add(folders, asset.path.slice(0, asset.path.lastIndexOf("/")), asset);
		if (asset.assembly) add(names, asset.assembly.name, asset);
	}
	function owner(path: string) {
		for (let i = path.lastIndexOf("/"); i > 0; i = path.lastIndexOf("/", i - 1)) {
			const boundary = folders.get(path.slice(0, i));
			if (boundary === undefined) continue;
			const ref = boundary?.assemblyReference;
			const target = !ref ? boundary : /^GUID:/i.test(ref) ? guids.get(ref.slice(5).toLowerCase()) : names.get(ref);
			if (target?.assembly && names.get(target.assembly.name) === target) return target.path;
			break;
		}
	}
	return { owner, names };
}
