import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { planChecks, planOptions } from "./check-plan.js";
import { readCoverage } from "./opencover.js";
import { visualSearch, type VisualEditor } from "./project-memory-visual.js";
import { runStandard, type ContrastReader } from "./project-rules.js";
import {
	canonicalMemoryProject, checkMemoryCancellation, guidPattern, memoryErrorCode, ProjectMemoryError,
	scanProjectAssets, type ProjectAsset, type ProjectAssetIndex,
} from "./project-memory-index.js";
import {
	listMemoryRecords, loadMemoryRecord, memoryEvidence, memoryFreshness, memoryIdPattern, memoryKind,
	memoryPath, memorySourcesLimit, memoryText, memoryTitle, saveMemoryRecord, sourcePath, sourceReader, type MemoryRecord,
} from "./project-memory-store.js";

const options = z.strictObject({
	action: z.enum(["refresh", "record", "search", "visual_search", "context", "impacted_by", "plan_checks", "standard"]),
	standard: z.record(z.string(),z.unknown()).optional().describe("Contrast rule op: propose, adopt, check, approve or reopen. See project-rules guide."),
	visual: z.record(z.string(),z.unknown()).optional().describe("visual_search: {folder,editor?,infer?,captions?:{guid:text},pngBase64?}. Use query or target."),
	...planOptions,
	coverage: z.record(z.string(), z.unknown()).optional().describe("plan_checks: {report: XML path or paths, mode?, files?: [{path,lines?: [[first,last]],sha256?}]}."),
	query: z.string().trim().min(1).max(240).optional(),
	target: memoryPath.optional().describe("Asset path, GUID or memory ID for context."),
	kind: memoryKind.optional(),
	title: memoryTitle.optional(),
	text: memoryText.optional(),
	sources: z.array(memoryPath).min(1).max(memorySourcesLimit).optional().describe("Project-relative sources to hash when recording."),
	evidence: memoryEvidence.optional().describe("Verification evidence required for verified_scenario."),
	limit: z.int().min(1).max(30).optional(),
	offset: z.int().min(0).max(100_000).optional(),
	depth: z.int().min(1).max(20).optional(),
	force: z.boolean().optional().describe("Rehash indexed files on refresh."),
});

const inputSchema = z.toJSONSchema(options, { target: "draft-7", io: "input" }) as Tool["inputSchema"];
delete inputSchema.$schema;
export const PROJECT_MEMORY_TOOL: Tool = {
	name: "unity_project_memory",
	description: "Search assets and decisions. Rank by appearance or text, trace GUIDs, review contrast standards or plan_checks.",
	inputSchema,
};

function indexSummary(index: ProjectAssetIndex) {
	return {
		complete: index.complete, fingerprint: index.fingerprint, scannedAt: index.scannedAt, assetCount: index.assets.length,
		embeddedPackageCount: index.embeddedPackageCount,
		scope: "Assets and embedded package manifests, scripts, assembly files and supported serialized assets. Excludes package caches and external dependencies.",
		issueCount: index.issueCount, issues: index.issues.slice(0, 15),
	};
}

const brief = (asset: ProjectAsset) => ({
	path: asset.path, kind: asset.kind, guid: asset.guid, ...(asset.embeddedPackage && { embeddedPackage: asset.embeddedPackage }),
});
const guidReference = /^GUID:([a-f0-9]{32})$/i;

function append<T>(map: Map<string, T[]>, key: string, value: T) {
	const list = map.get(key);
	if (list) list.push(value);
	else map.set(key, [value]);
}

function dependencyGraph(index: ProjectAssetIndex) {
	const byPath = new Map<string, ProjectAsset>();
	const byGuid = new Map<string, ProjectAsset[]>();
	const byAssembly = new Map<string, ProjectAsset[]>();
	const guidUsers = new Map<string, ProjectAsset[]>();
	const assemblyUsers = new Map<string, ProjectAsset[]>();
	const namedReferences = (asset: ProjectAsset) => (asset.assembly?.references ?? []).filter(reference => !guidReference.test(reference));
	for (const asset of index.assets) {
		byPath.set(asset.path, asset);
		if (asset.guid) append(byGuid, asset.guid, asset);
		if (asset.assembly) append(byAssembly, asset.assembly.name, asset);
		for (const guid of asset.dependencies) append(guidUsers, guid, asset);
		for (const reference of new Set(namedReferences(asset))) append(assemblyUsers, reference, asset);
	}
	function target(raw: string) {
		if (guidPattern.test(raw)) {
			const guid = raw.toLowerCase();
			return { target: guid, guid, assets: byGuid.get(guid) ?? [] };
		}
		const relative = sourcePath(raw);
		const asset = byPath.get(relative);
		return { target: relative, guid: asset?.guid, assets: asset ? [asset] : [] };
	}
	function owners(guid?: string, assembly?: string) {
		return [
			...(guid ? guidUsers.get(guid) ?? [] : []),
			...(assembly ? assemblyUsers.get(assembly) ?? [] : []),
		];
	}
	function dependencies(assets: ProjectAsset[], limit: number) {
		const references = new Map<string, { reference: string; kind: "guid" | "assembly"; matches: ProjectAsset[] }>();
		for (const asset of assets) {
			for (const guid of asset.dependencies)
				references.set(`guid:${guid}`, { reference: guid, kind: "guid", matches: byGuid.get(guid) ?? [] });
			for (const name of namedReferences(asset))
				references.set(`name:${name}`, { reference: name, kind: "assembly", matches: byAssembly.get(name) ?? [] });
		}
		const items = Array.from(references.values()).slice(0, limit).map(({ matches, ...reference }) => ({
			...reference, matchCount: matches.length, paths: matches.slice(0, 3).map(asset => asset.path),
		}));
		return { total: references.size, items };
	}
	return { target, owners, dependencies };
}

type Graph = ReturnType<typeof dependencyGraph>;
type Target = ReturnType<Graph["target"]>;

function impact(graph: Graph, target: Target, depth: number, limit: number, signal?: AbortSignal) {
	const seen = new Set(target.assets.map(asset => asset.path));
	const expandedGuids = new Set<string>();
	const expandedAssemblies = new Set<string>();
	const queue: { asset: ProjectAsset; distance: number; via: string }[] = [];
	function expand(guid?: string, assembly?: string) {
		const nextGuid = guid && !expandedGuids.has(guid) ? guid : undefined;
		const nextAssembly = assembly && !expandedAssemblies.has(assembly) ? assembly : undefined;
		if (nextGuid) expandedGuids.add(nextGuid);
		if (nextAssembly) expandedAssemblies.add(nextAssembly);
		return graph.owners(nextGuid, nextAssembly);
	}
	function enqueue(owners: ProjectAsset[], distance: number, via: string) {
		for (const asset of owners) {
			if (seen.has(asset.path)) continue;
			seen.add(asset.path);
			queue.push({ asset, distance, via });
		}
	}
	enqueue(expand(target.guid), 1, target.target);
	for (const asset of target.assets) enqueue(expand(undefined, asset.assembly?.name), 1, asset.path);
	let depthLimitReached = false;
	for (const { asset, distance } of queue) {
		checkMemoryCancellation(signal);
		const owners = expand(asset.guid, asset.assembly?.name);
		if (distance === depth) {
			depthLimitReached ||= owners.some(owner => !seen.has(owner.path));
			continue;
		}
		enqueue(owners, distance + 1, asset.path);
	}
	return {
		total: queue.length, depthLimitReached,
		items: queue.slice(0, limit).map(({ asset, distance, via }) => ({ ...brief(asset), distance, via })),
	};
}

async function recordSummaries(records: MemoryRecord[], readSource: ReturnType<typeof sourceReader>, signal?: AbortSignal) {
	const summaries = [];
	for (const record of records) {
		const freshness = await memoryFreshness(record, readSource, signal);
		summaries.push({
			id: record.id, kind: record.kind, title: record.title, recordedAt: record.recordedAt,
			preview: record.text.slice(0, 320), status: freshness.status,
			sourceIssueCount: freshness.sources.filter(source => source.status !== "current").length,
		});
	}
	return summaries;
}

function memorySummary(memory: Awaited<ReturnType<typeof listMemoryRecords>>) {
	return { complete: memory.complete, issues: memory.issues, issueCount: memory.issueCount };
}

function assertArgument(condition: unknown, message: string): asserts condition {
	if (!condition) throw new ProjectMemoryError("INVALID_ARGS", message);
}

export async function runProjectMemory(args: Record<string, unknown>, project: string, signal?: AbortSignal,
	editor?: VisualEditor, contrast?: ContrastReader): Promise<Record<string, unknown>> {
	try {
		checkMemoryCancellation(signal);
		const parsed = options.safeParse(args);
		assertArgument(parsed.success, parsed.error ? z.prettifyError(parsed.error) : "Invalid project memory arguments.");
		const input = parsed.data;
		assertArgument(input.action === "plan_checks" || !input.coverage, "coverage requires plan_checks.");
		assertArgument(input.action === "visual_search" || !input.visual, "visual requires visual_search.");
		const root = await canonicalMemoryProject(project);
		assertArgument(input.action === "standard" || !input.standard, "standard options require action standard.");
		if (input.action === "standard") return await runStandard(root,input.standard,contrast,signal);
		if (input.action === "visual_search") return await visualSearch(input,root,editor,signal);
		const limit = input.limit ?? 12;
		const readSource = sourceReader(root, signal);
		if (input.action === "record") {
			assertArgument(input.kind && input.title && input.text && input.sources, "record requires kind, title, text and sources.");
			assertArgument(input.kind !== "verified_scenario" || input.evidence, "A verified scenario requires evidence from its run.");
			const paths = [...new Set(input.sources.map(sourcePath))].sort();
			const sources = await Promise.all(paths.map(async path => {
				try { return await readSource(path); }
				catch (error) {
					checkMemoryCancellation(signal);
					throw new ProjectMemoryError("SOURCE_UNAVAILABLE", "Could not hash a project memory source.", { path, code: memoryErrorCode(error) });
				}
			}));
			const record = await saveMemoryRecord(root, { kind: input.kind, title: input.title, text: input.text, evidence: input.evidence, sources }, signal);
			return { success: true, record };
		}
		if (input.action === "context" && input.target && memoryIdPattern.test(input.target)) {
			const record = await loadMemoryRecord(root, input.target, signal);
			if (!record) throw new ProjectMemoryError("MEMORY_RECORD_NOT_FOUND", "The selected project does not have this memory record.");
			return { success: true, record, freshness: await memoryFreshness(record, readSource, signal) };
		}
		if (input.action === "search") assertArgument(input.query, "search requires query.");
		if (input.action === "context" || input.action === "impacted_by") assertArgument(input.target, `${input.action} requires target.`);
		if (input.action === "plan_checks") assertArgument(input.sources, "plan_checks requires changed sources.");
		const index = await scanProjectAssets(root, signal,
			input.action === "plan_checks" || (input.action === "refresh" && input.force === true), "assetsAndEmbeddedPackages");
		const status = indexSummary(index);
		if (input.action === "refresh") return { success: true, index: status };
		if (input.action === "search") {
			const terms = input.query!.toLowerCase().split(/\s+/);
			const matches = (text: string) => terms.every(term => text.toLowerCase().includes(term));
			const assets = index.assets.filter(asset => matches([asset.path, asset.guid, asset.assembly?.name,
				asset.embeddedPackage?.name, asset.embeddedPackage?.version].join(" ")));
			const memory = await listMemoryRecords(root, signal);
			const records = memory.records.filter(record => (!input.kind || record.kind === input.kind) && matches([
				record.title, record.text, record.evidence, ...record.sources.map(source => source.path),
			].join(" ")));
			const offset = input.offset ?? 0;
			return {
				success: true, index: status, memory: memorySummary(memory),
				assets: { total: assets.length, items: assets.slice(offset, offset + limit).map(brief) },
				records: { total: records.length, items: await recordSummaries(records.slice(offset, offset + limit), readSource, signal) },
				nextOffset: Math.max(assets.length, records.length) > offset + limit ? offset + limit : null,
			};
		}
		const graph = dependencyGraph(index);
		if (input.action === "plan_checks") {
			const memory = await listMemoryRecords(root, signal);
			const coverage = input.coverage && await readCoverage(input.coverage, root, input.sources!, sourceReader(root, signal), signal, project);
			const plan = await planChecks(input, index.complete && memory.complete, memory.records, readSource, index.assets, (path, depth) => {
				const selected = graph.target(path);
				const guid = selected.guid;
				return {
					indexed: !!guid && graph.target(guid).assets.length === 1,
					...impact(graph, selected, depth, 4096, signal),
				};
			}, signal, coverage);
			return { success: true, index: status, memory: memorySummary(memory), ...plan };
		}
		const target = graph.target(input.target!);
		const selection = {
			value: target.target, guid: target.guid, matchCount: target.assets.length, assets: target.assets.slice(0, limit).map(brief),
		};
		const impacted = impact(graph, target, input.action === "context" ? 1 : input.depth ?? 8, limit, signal);
		if (input.action === "impacted_by") return { success: true, index: status, target: selection, impacted };
		const paths = new Set(target.assets.map(asset => asset.path));
		if (!guidPattern.test(target.target)) paths.add(target.target);
		const memory = await listMemoryRecords(root, signal);
		const records = memory.records.filter(record => record.sources.some(source => paths.has(source.path)));
		return {
			success: true, index: status, memory: memorySummary(memory), target: selection,
			dependencies: graph.dependencies(target.assets, limit), referencedBy: { total: impacted.total, items: impacted.items },
			records: { total: records.length, items: await recordSummaries(records.slice(0, limit), readSource, signal) },
		};
	} catch (error) {
		if (signal?.aborted) return { success: false, code: "CANCELED", error: "Project memory request canceled." };
		if (error instanceof ProjectMemoryError) return { success: false, code: error.code, error: error.message, detail: error.detail };
		return { success: false, code: memoryErrorCode(error), error: "Project memory could not access the selected project's files." };
	}
}
