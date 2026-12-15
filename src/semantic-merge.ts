import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { assetPath, commit, decode, gitFiles, gitReader, guid, revision, treeEntries } from "./semantic-diff.js";
import { parseUnity } from "./semantic-diff-yaml.js";
import { canonicalMemoryProject, readMemoryFile, sha256 } from "./project-memory-index.js";
import { toolSchema } from "./player-scenario.js";

const choice = z.strictObject({
	fileId: z.string().regex(/^-?\d{1,20}$/), property: z.string().min(1).max(256), use: z.enum(["ours", "theirs"]),
});
const options = z.strictObject({
	action: z.enum(["plan", "apply", "rollback"]).default("plan"),
	path: z.string().min(1).max(512), ours: revision.default("HEAD"), theirs: revision,
	base: revision.optional().describe("Defaults to the unique Git merge base."),
	resolutions: z.array(choice).max(100).default([]),
	previewStart: z.int().min(0).max(2 * 1024 * 1024).optional().describe("On a conflict-free plan, include the merged text from this UTF-16 character offset (up to 32 Ki characters per response)."),
	approve: z.string().regex(/^[0-9a-f]{64}$/).optional().describe("Token from a matching reviewed plan, or rollbackToken from apply."),
});
export const SEMANTIC_MERGE_TOOL: Tool = {
	name: "unity_semantic_merge",
	description: "Three-way merge one Force Text asset under Assets from Git revisions. Review file-ID and property conflicts, then apply to a clean ours working file or roll back the exact result. Leaves the Git index untouched.",
	inputSchema: toolSchema(options),
};
const limit = 2 * 1024 * 1024;
type Choice = z.infer<typeof choice>;
type Row = { kind: string; fileId?: string; property?: string; base?: string; ours?: string; theirs?: string; use?: string };

// Keep source slices intact, including entire arrays. File IDs never pass through a JS number.
function layout(text: string) {
	if (!text.endsWith("\n")) throw new Error("Merge requires newline-terminated Unity text serialization.");
	const parsed = parseUnity(text);
	const matches = [...text.matchAll(/^--- !u!\d+ &(-?\d+)(?: stripped)?[ \t]*\n\w+:[ \t]*(?:\n|$)/gm)];
	if (matches.length !== parsed.size) throw new Error("Unsupported Unity document boundaries.");
	const prefix = text.slice(0, matches[0].index);
	const docs = new Map<string, { header: string; body: string; fields: Map<string, string> }>();
	for (const [i, match] of matches.entries()) {
		const body = text.slice(match.index, matches[i + 1]?.index);
		const properties = body.slice(match[0].length);
		const starts = [...properties.matchAll(/^  ([A-Za-z_][\w-]*):(?=[ \t\n]|$)/gm)];
		if ((starts[0]?.index ?? properties.length) !== 0) throw new Error("Unsupported leading document content.");
		const fields = new Map<string, string>();
		for (const [j, start] of starts.entries()) {
			const block = properties.slice(start.index, starts[j + 1]?.index);
			// A top-level spelling outside our mapping subset must never hitchhike with its neighbor.
			if (block.split("\n").slice(1).some(l => /^  [^\s#-]/.test(l))) throw new Error("Unsupported top-level field syntax.");
			fields.set(start[1], block);
		}
		docs.set(match[1], { header: match[0], body, fields });
	}
	return { docs, prefix };
}
const sample = (value?: string) => value === undefined ? undefined : value.trim().slice(0, 256);
export function mergeUnityText(base: string, ours: string, theirs: string, choices: Choice[] = []) {
	const [b, o, t] = [base, ours, theirs].map(layout);
	const pending = new Map(choices.map(c => [JSON.stringify([c.fileId, c.property]), c.use]));
	if (pending.size !== choices.length) throw new Error("Duplicate property resolution.");
	const changes: Row[] = [], conflicts: Row[] = [];
	let changeCount = 0, conflictCount = 0;
	function record(row: Row, conflict = false) {
		const rows = conflict ? conflicts : changes;
		if (conflict) conflictCount++; else changeCount++;
		if (rows.length < 100) rows.push(row);
	}
	let result = o.prefix;
	if (o.prefix !== t.prefix || o.prefix !== b.prefix) record({ kind: "serialization-header" }, true);
	for (const fileId of new Set([...o.docs.keys(), ...t.docs.keys(), ...b.docs.keys()])) {
		const a = b.docs.get(fileId), x = o.docs.get(fileId), y = t.docs.get(fileId);
		if (!a || !x || !y) {
			if (!a && (!x || !y || x.body === y.body)) {
				record({ kind: "object-added", fileId, use: x && y ? "both" : x ? "ours" : "theirs" });
				result += (x ?? y)!.body;
			} else {
				const edited = a && (x ?? y) && (x ?? y)!.body !== a.body;
				record({ kind: !a ? "file-id-collision" : edited ? "delete-edit" : "object-deletion", fileId }, true);
			}
			continue;
		}
		result += x.header;
		if (a.header !== x.header || a.header !== y.header) record({ kind: "object-type-change", fileId }, true);
		if (x.body !== a.body && y.body !== a.body && x.body !== y.body &&
			(x.fields.get("m_Script") !== a.fields.get("m_Script") || y.fields.get("m_Script") !== a.fields.get("m_Script"))) {
			record({ kind: "script-identity-change", fileId }, true);
		}
		for (const property of new Set([...x.fields.keys(), ...y.fields.keys(), ...a.fields.keys()])) {
			const original = a.fields.get(property), left = x.fields.get(property), right = y.fields.get(property);
			let value = left;
			if (left !== original || right !== original) {
				const key = JSON.stringify([fileId, property]);
				const overlap = left !== right && left !== original && right !== original;
				const use = overlap ? pending.get(key) : left === right ? "both" : left === original ? "theirs" : "ours";
				if (overlap) pending.delete(key);
				if (use === "theirs") value = right;
				const kind = overlap && (left === undefined || right === undefined) ? "delete-edit" :
					property === "m_Modification" ? "prefab-overrides" :
					/(?:^|\n)  *- /.test(left ?? right ?? "") ? "ordered-array" :
					/\{\s*fileID:/.test(left ?? right ?? "") ? "reference" : "property";
				record({ kind, fileId, property, use, base: sample(original), ours: sample(left), theirs: sample(right) }, !use);
			}
			result += value ?? "";
		}
	}
	if (pending.size) throw new Error("A resolution does not identify a current overlapping property.");
	if (!conflictCount) {
		if (Buffer.byteLength(result) > limit) throw new Error("Merged asset exceeds the file budget.");
		const documents = parseUnity(result);
		for (const [fileId, doc] of documents) for (const [property, value] of doc.fields) {
			const ref = /^\{\s*fileID:\s*(-?\d+)\s*\}$/.exec(value);
			if (ref && ref[1] !== "0" && !documents.has(ref[1])) record({ kind: "dangling-local-reference", fileId, property, theirs: ref[1] }, true);
		}
		// Independently valid reparenting edits can combine into a cycle even when their fields never overlap.
		const parents = new Map<string, string>();
		for (const [fileId, doc] of documents) if (doc.type === "Transform" || doc.type === "RectTransform") {
			const parent = /^\{\s*fileID:\s*(-?\d+)\s*\}$/.exec(doc.fields.get("m_Father") ?? "")?.[1];
			if (parent && parent !== "0") parents.set(fileId, parent);
		}
		const visited = new Set<string>();
		for (const start of parents.keys()) {
			const chain = new Set<string>();
			let next: string | undefined = start;
			while (next && !visited.has(next)) {
				if (chain.has(next)) { record({ kind: "hierarchy-cycle", fileId: next, property: "m_Father" }, true); break; }
				chain.add(next);
				next = parents.get(next);
			}
			for (const id of chain) visited.add(id);
		}
	}
	return { result, changes, changeCount, conflicts, conflictCount };
}

export async function runSemanticMerge(args: Record<string, unknown>, project: string, signal?: AbortSignal) {
	const input = options.parse(args);
	const file = assetPath(input.path);
	if (!file.startsWith("Assets/") || file !== input.path.replaceAll("\\", "/")) throw new Error("Select a serialized asset under Assets.");
	const root = await canonicalMemoryProject(project);
	const deadline = AbortSignal.timeout(60000);
	const cancel = signal ? AbortSignal.any([signal, deadline]) : deadline;
	const git = gitReader(root, cancel);
	const [ours, theirs] = await Promise.all([commit(git, input.ours), commit(git, input.theirs)]);
	const bases = (await git(["merge-base", "--all", ours, theirs], 4096)).toString().trim().split(/\s+/);
	const base = input.base ? await commit(git, input.base) : bases[0];
	if (!bases.includes(base) || !input.base && bases.length !== 1) throw new Error("Select one of the Git merge bases explicitly.");
	const meta = file + ".meta";
	const sides = await Promise.all([base, ours, theirs].map(async id => {
		const read = gitFiles(git, await treeEntries(git, id, [file, meta]), () => {});
		const [asset, metadata] = await Promise.all([read(file, limit), read(meta, 256 * 1024)]);
		if (!asset || !metadata) throw new Error("This merge requires the asset and its .meta at the same path in all three revisions.");
		return { text: decode(asset), guid: guid(decode(metadata)) };
	}));
	const workspace = await readMemoryFile(root, file, limit, cancel);
	const workMeta = await readMemoryFile(root, meta, 256 * 1024, cancel);
	const { result, ...report } = mergeUnityText(sides[0].text, sides[1].text, sides[2].text, input.resolutions);
	const ids = [...sides.map(s => s.guid), guid(decode(workMeta))];
	if (new Set(ids).size !== 1) { report.conflictCount++; report.conflicts.unshift({ kind: "asset-guid-change" }); }
	const raw = workspace.toString("utf8"), bom = raw.startsWith("\uFEFF") ? "\uFEFF" : "";
	if (/\r(?!\n)/.test(raw) || (raw.includes("\r\n") && /(?<!\r)\n/.test(raw))) throw new Error("Use uniform LF or CRLF worktree serialization.");
	const encode = (value: string) => Buffer.from(bom + (raw.includes("\r\n") ? value.replaceAll("\n", "\r\n") : value));
	const original = encode(sides[1].text), merged = encode(result);
	const approval = sha256(JSON.stringify([root, file, base, ours, theirs, sha256(workMeta), sha256(original), sha256(merged), input.resolutions]));
	const undo = sha256("rollback:" + approval);
	const matchesOurs = original.equals(workspace);
	const canApply = !report.conflictCount && matchesOurs;
	const details = { path: file, base, ours, theirs, guid: ids[0], ...report, matchesOurs, canApply,
		originalHash: sha256(original), mergedHash: report.conflictCount ? undefined : sha256(merged) };
	if (input.action === "plan") {
		const start = input.previewStart;
		const preview = start !== undefined && !report.conflictCount ? { start, totalChars: result.length, text: result.slice(start, start + 32768) } : undefined;
		return { ...details, ...(preview && { preview }), ...(canApply && { reviewToken: approval }) };
	}
	if (input.previewStart !== undefined) throw new Error("Use previewStart on a plan.");
	const restore = input.action === "rollback";
	if (report.conflictCount || input.approve !== (restore ? undo : approval) || !(restore ? merged.equals(workspace) : matchesOurs))
		throw new Error("Unresolved conflicts, a stale token or working file edits prevent this write. Review the current plan.");
	const destination = path.join(root, file);
	const dir = path.dirname(destination);
	const guard = path.join(dir, ".unity-merge-" + sha256(file).slice(0, 20) + ".lock");
	const lock = await fs.open(guard, "wx", 0o600);
	const temp = path.join(dir, ".unity-merge-" + randomUUID() + ".tmp");
	try {
		const mode = (await fs.stat(destination)).mode;
		await fs.writeFile(temp, restore ? original : merged, { flag: "wx", mode });
		if (!(await readMemoryFile(root, file, limit, cancel)).equals(workspace) ||
			!(await readMemoryFile(root, meta, 256 * 1024, cancel)).equals(workMeta)) throw new Error("Working file changed during review.");
		cancel.throwIfAborted();
		await fs.rename(temp, destination);
	} finally {
		await fs.rm(temp, { force: true });
		await lock.close();
		await fs.unlink(guard);
	}
	return { ...details, action: input.action, writtenHash: sha256(restore ? original : merged),
		...(!restore && { rollbackToken: undo }) };
}
