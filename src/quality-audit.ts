import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { asFailure, toolSchema, type Obj } from "./player-scenario.js";
import {
	canonicalMemoryProject, checkMemoryCancellation, ProjectMemoryError, readMemoryFile, scanProjectAssets, sha256,
} from "./project-memory-index.js";

const schema = z.strictObject({
	failOn: z.enum(["error", "warning"]).optional(),
	forbiddenLayers: z.array(z.int().min(0).max(31)).max(32).optional(),
	maxComponents: z.int().min(1).max(10000).optional().describe("Warn above this component count per GameObject."),
	includeUnreferenced: z.boolean().optional().describe("Report prefabs with no incoming serialized links as candidates for review."),
	limit: z.int().min(1).max(200).optional(), offset: z.int().min(0).optional(),
});
export const QUALITY_TOOL: Tool = {
	name: "unity_quality_audit",
	description: "Audit Assets for GUID collisions, broken scene and prefab links, missing scripts, duplicate content and layer or component policy violations. Read-only, with coverage, evidence, fixes and a CI verdict.",
	inputSchema: toolSchema(schema),
};
type Policy = z.infer<typeof schema>;
const levels = ["error", "warning", "info"] as const;
type Level = typeof levels[number];
type Emit = (level: Level, code: string, file: string, fix: string, evidence?: Obj) => void;

function inspectYaml(file: string, yaml: string, input: Policy, emit: Emit) {
	const objects = [...yaml.matchAll(/^--- !u!(\d+) &(-?\d+)( stripped)?[ \t]*\r?$/gm)];
	if (!objects.length || objects.length > 100_000) return false;
	const ids = new Set<string>();
	for (const [, , id] of objects) {
		if (ids.has(id)) emit("error", "DUPLICATE_FILE_ID", file, "Resolve the conflicting serialized object IDs in source control.", { fileId: id });
		ids.add(id);
	}
	for (const [i, match] of objects.entries()) {
		const part = yaml.slice(match.index, objects[i + 1]?.index ?? yaml.length);
		const fileId = match[2];
		// Stripped objects may legitimately carry a null m_Script. Their definitions live in the source prefab.
		if (!match[3] && match[1] === "114" && /^  m_Script: *\{fileID: *0[,}]/m.test(part))
			emit("error", "NULL_SCRIPT", file, "Reconnect the MonoBehaviour script or review the component in the Inspector.", { fileId });
		const links = part.matchAll(/^  (m_GameObject|m_Father|m_TransformParent|- component): *\{fileID: *(-?\d+) *\} *\r?$/gm);
		let components = 0;
		for (const [, field, target] of links) {
			if (field === "- component") components++;
			if (target === "0" ? field === "- component" : !ids.has(target))
				emit("error", "BROKEN_LOCAL_LINK", file, "Inspect this serialized relationship and restore its missing object.",
					{ fileId, field, target });
		}
		if (match[1] !== "1") continue;
		if (input.maxComponents && components > input.maxComponents)
			emit("warning", "COMPONENT_BUDGET", file, "Review the components on this GameObject.", { fileId, components, max: input.maxComponents });
		const layer = /^  m_Layer: *(\d+) *\r?$/m.exec(part);
		if (layer && input.forbiddenLayers?.includes(Number(layer[1])))
			emit("warning", "FORBIDDEN_LAYER", file, "Check the layer against the camera and physics masks.", { fileId, layer: Number(layer[1]) });
	}
	return true;
}

export async function qualityAudit(args: Obj, project: string, signal?: AbortSignal): Promise<Obj> {
	try {
		const input = schema.parse(args);
		const root = await canonicalMemoryProject(project);
		const index = await scanProjectAssets(root, signal);
		const counts = { error: 0, warning: 0, info: 0 };
		const offset = input.offset ?? 0;
		const limit = input.limit ?? 50;
		const byLevel = { error: [] as Obj[], warning: [] as Obj[], info: [] as Obj[] };
		const emit: Emit = (level, code, path, fix, evidence) => {
			counts[level]++;
			if (byLevel[level].length < 5000) byLevel[level].push({ level, code, path, fix, evidence });
		};
		const guids = new Map<string, typeof index.assets[number]>();
		const hashes = new Map<string, string>();
		const referenced = new Set<string>();
		const assemblies = new Map<string, string>();
		for (const a of index.assets) {
			if (a.guid) {
				const other = guids.get(a.guid);
				if (other) emit("error", "DUPLICATE_GUID", a.path, "Restore the correct .meta from version control before reimporting.", { other: other.path, guid: a.guid });
				else guids.set(a.guid, a);
			}
			if (a.assembly) {
				const other = assemblies.get(a.assembly.name);
				if (other) emit("error", "DUPLICATE_ASSEMBLY", a.path, "Give each assembly a unique name and update its references.", { other });
				else assemblies.set(a.assembly.name, a.path);
			}
			if (a.hash && (a.kind === "prefab" || a.kind === "scene")) {
				const other = hashes.get(a.hash);
				if (other) emit("info", "DUPLICATE_CONTENT", a.path, "Check whether these identical serialized files intentionally have separate identities.", { other });
				else hashes.set(a.hash, a.path);
			}
			for (const id of a.dependencies) if (id !== a.guid) referenced.add(id);
		}
		for (const issue of index.issues) {
			const invalid = ["INVALID_ASSEMBLY_JSON", "INVALID_META_GUID"].includes(issue.code);
			emit(invalid ? "error" : "warning", issue.code, issue.path,
				issue.code === "MISSING_META" ? "Recover the asset's .meta before opening Unity." : "Check this file and rerun to confirm index coverage.");
		}
		let inspected = 0, skipped = 0, bytes = 0;
		const deadline = Date.now() + 30000;
		for (const a of index.assets) {
			checkMemoryCancellation(signal);
			if (a.directory) continue;
			for (const guid of a.scriptGuids ?? []) {
				const target = guids.get(guid);
				if (!target) emit("info", "SCRIPT_OUTSIDE_INDEX", a.path,
					"Resolve this script GUID in the Editor. It may belong to a package.", { guid });
				else if (target.directory || ["scene", "prefab", "asmdef"].includes(target.kind))
					emit("error", "INVALID_SCRIPT_TARGET", a.path, "Restore the script reference in the Inspector.", { guid, target: target.path });
			}
			if (input.includeUnreferenced && a.kind === "prefab" && a.guid && !referenced.has(a.guid) &&
				!/(?:^|\/)(?:Resources|StreamingAssets|Editor)\//i.test(a.path))
				emit("info", "NO_INCOMING_LINKS", a.path, "Check runtime loads, addressables and package references before considering removal.", { guid: a.guid });
			if (a.kind !== "scene" && a.kind !== "prefab") continue;
			try {
				if (!a.hash || !a.scriptGuids || Date.now() >= deadline) throw new Error();
				const raw = await readMemoryFile(root, a.path, 16 * 1024 * 1024, signal, size => {
					if (bytes + size > 128 * 1024 * 1024) throw new Error();
					bytes += size;
				});
				if (sha256(raw) !== a.hash || !inspectYaml(a.path, raw.toString("utf8").replace(/^\uFEFF/, ""), input, emit)) throw new Error();
				inspected++;
			} catch {
				checkMemoryCancellation(signal);
				skipped++;
				emit("warning", "YAML_NOT_CHECKED", a.path, "Check for changed, binary, unsupported or oversized files and scan again.");
			}
		}
		const complete = index.complete && skipped === 0;
		const total = counts.error + counts.warning + counts.info;
		const page = levels.flatMap(level => byLevel[level]);
		const findings = page.slice(offset, offset + limit);
		const failed = counts.error || (input.failOn === "warning" && counts.warning);
		return { success: true, verdict: failed ? "fail" : complete ? "pass" : "inconclusive",
			counts, findings, total, offset, nextOffset: offset + limit < page.length ? offset + limit : null,
			omitted: total - page.length, coverage: { complete, entries: index.assets.length, inspected, skipped,
				indexIssues: index.issueCount, issuesOmitted: index.issueCount - index.issues.length,
				fingerprint: index.fingerprint, scannedAt: index.scannedAt,
				scope: "Serialized Assets only. Packages, runtime loads, binary internals and inherited prefab state require Editor verification." } };
	} catch (error) {
		return { ...asFailure(error), ...(error instanceof ProjectMemoryError && { code: error.code }) };
	}
}
