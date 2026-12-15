import { z } from "zod";
import { checkMemoryCancellation, ProjectMemoryError, type ProjectAsset } from "./project-memory-index.js";
import { assemblyLookup, invalid, testList, testRun } from "./check-evidence.js";
import type { readCoverage } from "./opencover.js";
import { memoryFreshness, memoryPath, type MemoryRecord, sourcePath, type sourceReader } from "./project-memory-store.js";

const checkId = z.string().trim().min(1).max(512);
const check = z.strictObject({
	id: checkId,
	kind: z.enum(["edit", "play", "journey", "visual"]),
	sources: z.array(memoryPath).min(1).max(32),
	durationMs: z.int().nonnegative().max(86_400_000).optional(),
});
const result = z.strictObject({ id: checkId, status: z.enum(["Passed", "Failed", "Skipped", "Inconclusive"]) });

export const planOptions = {
	testList: testList.optional().describe("Unfiltered unity_run_tests list payload. Infer candidate leaves from assembly references."),
	testRun: testRun.optional().describe("Independent unity_run_tests completed payload with failuresOnly:false, instead of fullResults."),
	checks: z.array(check).max(256).optional().describe("Known coverage. For edit/play use exact leaf fullName as id."),
	fullResults: z.array(result).min(1).max(4096).optional().describe("Compare with an independent full run by id."),
	dynamicReferences: z.boolean().optional().describe("Known runtime-only dependencies require broad checks."),
};

interface Impact {
	indexed: boolean;
	depthLimitReached: boolean;
	total: number;
	items: Array<{ path: string; distance: number; via: string }>;
}
interface Options {
	testList?: z.infer<typeof testList>;
	testRun?: z.infer<typeof testRun>;
	depth?: number;
	sources?: string[];
	checks?: z.infer<typeof check>[];
	fullResults?: z.infer<typeof result>[];
	dynamicReferences?: boolean;
	limit?: number;
}
interface Link { changed: string; distance: number; via?: string }
interface Reason extends Link { source: string; evidence?: "trackedSequencePoint" }
const normalize = (raw: string) => sourcePath(raw).replace(/\.meta$/, "");
function unique(items: Array<{ id: string }>, label: string) {
	if (new Set(items.map(item => item.id)).size !== items.length)
		throw new ProjectMemoryError("INVALID_ARGS", label + " must have distinct IDs.");
}

// The index is directional. Keep separate paths per change so that two edits to
// dependencies of one scene both receive credit, even when one path is shorter.
export async function planChecks(
	input: Options, complete: boolean, records: MemoryRecord[], reader: ReturnType<typeof sourceReader>,
	assets: ProjectAsset[], inspect: (path: string, depth: number) => Impact, signal?: AbortSignal,
	coverage?: Awaited<ReturnType<typeof readCoverage>>,
) {
	const changes = [...new Set(input.sources!.map(normalize))];
	const assemblies = assemblyLookup(assets);
	const depth = input.depth ?? 8;
	const gaps = new Set<string>();
	if (coverage && !coverage.summary.available) gaps.add("coverageReportUnavailable");
	if (coverage?.summary.files?.some(file => file.freshness !== "matchesCaptureHash")) gaps.add("unverifiedCoverageSources");
	if (coverage?.summary.files?.some(file => file.status !== "measured" || file.uncoveredLines > 0)) gaps.add("coverageGaps");
	if (!complete) gaps.add("partialIndexOrMemory");
	if (input.dynamicReferences) gaps.add("dynamicReferences");
	const paths = changes.map(changed => {
		checkMemoryCancellation(signal);
		const links = new Map<string, Link>([[changed, { changed, distance: 0 }]]);
		const impact = inspect(changed, depth);
		if (!impact.indexed) gaps.add("unresolvedOrAmbiguousAsset");
		if (impact.depthLimitReached || impact.items.length < impact.total) gaps.add("limitedGraph");
		if (/^(Packages|ProjectSettings)\//.test(changed) || /\.(asmdef|asmref|cs|rsp)$/i.test(changed))
			gaps.add("codeOrConfiguration");
		for (const { path, distance, via } of impact.items) links.set(path, { changed, distance, via });
		if (/\.(cs|asmref)$/i.test(changed)) {
			const definition = assemblies.owner(changed);
			if (!definition) gaps.add("unknownScriptAssembly");
			else {
				links.set(definition, { changed, distance: 1, via: changed });
				const consumers = inspect(definition, Math.max(1, depth - 1));
				if (!consumers.indexed) gaps.add("unresolvedOrAmbiguousAsset");
				if (consumers.depthLimitReached || consumers.items.length < consumers.total || (depth === 1 && consumers.total))
					gaps.add("limitedGraph");
				for (const { path, distance, via } of consumers.items) {
					if (distance < depth && distance + 1 < (links.get(path)?.distance ?? Infinity))
						links.set(path, { changed, distance: distance + 1, via });
				}
			}
		}
		return links;
	});

	const covered = new Set<string>();
	function reasons(sources: string[]) {
		const normalized = sources.map(normalize);
		const matches: Reason[] = [];
		for (const links of paths) {
			let best: Reason | undefined;
			for (const source of normalized) {
				const link = links.get(source);
				if (link && (!best || link.distance < best.distance)) best = { ...link, source };
			}
			if (best) {
				covered.add(best.changed);
				matches.push(best);
			}
		}
		return matches.sort((a, b) => a.distance - b.distance);
	}

	const affected = assets.flatMap(asset => {
		if (!asset.assembly) return [];
		const distance = Math.min(...paths.map(p => p.get(asset.path)?.distance ?? Infinity));
		return Number.isFinite(distance) ? [{ name: asset.assembly.name, path: asset.path, distance }] : [];
	}).sort((a, b) => a.distance - b.distance || a.path.localeCompare(b.path));
	if (affected.length > 256) gaps.add("assemblySummaryLimit");
	const checks = (input.checks ?? []).map(check => ({ ...check }));
	unique(checks, "Checks");
	const list = input.testList;
	const run = input.testRun;
	if (run && input.fullResults) invalid("Provide testRun or fullResults, not both.");
	if (run?.mode && ((list && run.mode !== list.mode) || checks.some(c => c.kind !== run.mode)))
		invalid("Use a test list and checks for the reported mode.");
	const unresolved = new Set<string>();
	const listedLeaves = new Set<string>();
	const ignored = { explicit: 0, package: 0 };
	if (list) {
		const manual = new Map(checks.map(c => [c.id, c]));
		const excluded = new Set<string>();
		for (const { assembly, fullName: id, isExplicit } of list.tests) {
			// Duplicate display names can occur in the bridge's own parameterized
			// fixtures. Never let an excluded leaf share a runnable selector.
			const skip = isExplicit || assembly === "UnityMCP.Editor.Tests";
			if (listedLeaves.has(id) || (!skip && excluded.has(id))) invalid("Test list must have distinct selectable full names.");
			const existing = manual.get(id);
			if (existing && existing.kind !== list.mode) invalid("Conflicting modes for " + id);
			if (skip) {
				excluded.add(id);
				if (existing) invalid("Remove explicit and package self-tests from the coverage map.");
				if (isExplicit) ignored.explicit++;
				else ignored.package++;
				continue;
			}
			listedLeaves.add(id);
			const definition = assemblies.names.get(assembly);
			if (!definition) unresolved.add(assembly);
			const inferred = definition ? [definition.path] : [];
			if (existing) existing.sources = [...existing.sources, ...inferred];
			else checks.push({ id, kind: list.mode, sources: inferred });
		}
		if (unresolved.size) gaps.add("unresolvedTestAssemblies");
		for (const check of checks) {
			if (check.kind !== list.mode || listedLeaves.has(check.id)) continue;
			gaps.add("checksMissingFromList");
			check.sources = [];
		}
	}
	const ranked = checks.flatMap(({ sources, ...entry }) => {
		const why = reasons(sources);
		if (list && entry.kind === list.mode && coverage?.mode === list.mode && listedLeaves.has(entry.id)) {
			for (const source of coverage.evidence.get(entry.id) ?? []) {
				covered.add(source);
				why.unshift({ source, changed: source, distance: 0, evidence: "trackedSequencePoint" });
			}
		}
		return why.length ? [{ ...entry, reasons: why }] : [];
	}).sort((a, b) => a.reasons[0].distance - b.reasons[0].distance ||
		(a.durationMs ?? Infinity) - (b.durationMs ?? Infinity) || a.id.localeCompare(b.id));
	const scenarios = [];
	const limit = input.limit ?? 12;
	let matchingRecords = 0;
	for (const record of records) {
		if (record.kind !== "verified_scenario") continue;
		const why = reasons(record.sources.map(s => s.path));
		if (!why.length) continue;
		if (++matchingRecords > limit) {
			gaps.add("scenarioLimit");
			continue;
		}
		const { status } = await memoryFreshness(record, reader, signal);
		if (status !== "current") gaps.add("staleOrUnverifiedScenario");
		scenarios.push({ id: record.id, title: record.title, status, reasons: why });
	}
	const uncovered = changes.filter(path => !covered.has(path));
	if (uncovered.length) gaps.add("uncoveredChanges");
	if (!ranked.length) gaps.add("noMappedChecks");
	const proposed = new Set(ranked.map(entry => entry.id));
	const calls = (["edit", "play"] as const).flatMap(mode => {
		const exactNames = ranked.filter(c => c.kind === mode).map(c => c.id);
		return exactNames.length ? [{ tool: "unity_run_tests", params: { action: "run", mode, exactNames } }] : [];
	});

	let comparison;
	const results = run?.results.map(r => ({ id: r.fullName, status: r.status })) ?? input.fullResults;
	if (results) {
		unique(results, "Full results");
		const seen = new Set(results.map(item => item.id));
		const missing = checks.filter(c => !seen.has(c.id)).map(c => c.id);
		const failures = results.filter(r => r.status === "Failed").map(r => r.id);
		const missedFailures = failures.filter(id => !proposed.has(id));
		const inconclusive = results.filter(r => r.status === "Skipped" || r.status === "Inconclusive").map(r => r.id);
		const omitted = results.filter(r => !proposed.has(r.id)).map(r => r.id);
		if (run && (!run.mode || !run.summary || !run.status)) gaps.add("unverifiedRunMetadata");
		const checksById = new Set(checks.map(c => c.id));
		if (list && results.some(r => !checksById.has(r.id))) gaps.add("unexpectedRunTests");
		if (missedFailures.length) gaps.add("missedFailures");
		if (missing.length || inconclusive.length) gaps.add("incompleteComparison");
		comparison = { reported: seen.size, failures, missedFailures, missing, inconclusive, omitted,
			selected: seen.size - omitted.length,
			missedFailureFraction: failures.length ? missedFailures.length / failures.length : null };
	}

	return {
		changes, uncovered, gaps: [...gaps], recommendedRun: gaps.size ? "full" : "prioritizedFirst",
		releaseRequiresFullSuite: true, ranked, calls, matchingRecords, scenarios, comparison,
		discovery: list && { mode: list.mode, listed: list.count, ignored, unresolvedAssemblies: [...unresolved] },
		affectedAssemblies: affected.slice(0, 256), affectedAssemblyCount: affected.length,
		...(coverage && { measuredCoverage: coverage.summary }),
		scope: "Saved asset and assembly references and supplied evidence only. Assembly matches are candidates. Review calls before running.",
	};
}
