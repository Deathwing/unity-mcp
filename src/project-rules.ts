import * as fs from "node:fs/promises";
import * as path from "node:path";
import { z } from "zod";
import { checkMemoryDirectory, memoryErrorCode, ProjectMemoryError, readMemoryFile, relativeProjectPath, sha256 } from "./project-memory-index.js";
import { loadMemoryRecord, memoryFreshness, memoryIdPattern, sourceReader } from "./project-memory-store.js";

export type ContrastReader = (params: { target: string; offset: number }) => Promise<unknown>;
const digest = z.string().regex(memoryIdPattern);
const name = z.string().trim().min(1).max(64);
const hex = z.string().regex(/^#[0-9a-f]{6}$/i);
const guid = z.string().regex(/^[0-9a-f]{32}$/i);
const subject = z.string().min(1).max(1024);
const exception = z.strictObject({ guid, objectPath: subject, reason: z.string().trim().min(1).max(240), dependencyHash: name });
const spec = z.strictObject({
	decision: digest, folder: subject, minimum: z.number().min(1).max(21), exceptions: z.array(exception).max(32).default([]),
});
const choice = z.strictObject({ name, foreground: hex.optional(), background: hex.optional() })
	.refine(c => c.foreground || c.background);
const alternatives = z.array(choice).length(2).refine(a => a.length === 2 && a[0].name !== a[1].name);
const confirmed = { confirm: z.literal(true), approvedBy: name };
const input = z.discriminatedUnion("op", [
	z.strictObject({ op: z.literal("propose"), ...spec.shape }),
	z.strictObject({ op: z.literal("adopt"), ...spec.shape, expected: digest, ...confirmed }),
	z.strictObject({ op: z.literal("check"), alternatives: alternatives.optional(), save: z.boolean().optional() }),
	z.strictObject({ op: z.literal("approve"), review: digest, select: name, ...confirmed }),
	z.strictObject({ op: z.literal("reopen"), review: digest }),
]);
const item = z.object({ path: subject, guid, objectPath: subject, foreground: hex, background: hex, dependencyHash: name });
const batch = z.object({ offset:z.int().nonnegative(), scanned:z.int().min(0).max(16), items: z.array(item).max(256), total: z.int().nonnegative(), skipped: z.int().nonnegative(),
	nextOffset: z.int().nonnegative().nullable().optional() });
const evidence = z.strictObject({ decision: digest, title: z.string().max(240), text: z.string().max(4000),
	sources: z.array(z.strictObject({ path: subject, hash: digest, metaHash: digest.nullable().optional() })).min(1).max(12) });
const rule = spec.extend({ version:z.int().positive(), prior:digest.nullable(), note:evidence, approvedBy:name, approvedAt:z.iso.datetime() });
const approval = z.strictObject({ review: digest, select: name, approvedBy: name, approvedAt: z.iso.datetime() });
const storage = "ProjectSettings/UnityMCP/Contrast";
const fail = (message: string): never => { throw new ProjectMemoryError("INVALID_STANDARD", message); };
const hash = (value: unknown) => sha256(JSON.stringify(value));
const versionFile = (n: number) => "v" + n + ".json";

async function load(root: string, file: string, signal?: AbortSignal) {
	try {
		const value = JSON.parse((await readMemoryFile(root, storage + "/" + file, 1024*1024, signal)).toString("utf8"));
		if (value.format !== 1 || hash(value.data) !== value.sha256) fail("Stored standard checksum mismatch.");
		return value.data;
	} catch (err) {
		if (memoryErrorCode(err) === "ENOENT") return undefined;
		throw err;
	}
}

async function current(root: string, signal?: AbortSignal) {
	let dir = root;
	try {
		for (const segment of storage.split("/")) {
			dir = path.join(dir, segment);
			await checkMemoryDirectory(dir);
		}
	} catch (err) { if (memoryErrorCode(err) === "ENOENT") return undefined; throw err; }
	const versions: string[] = [];
	let count = 0;
	for await (const entry of await fs.opendir(dir)) {
		signal?.throwIfAborted();
		if (++count > 4096) return fail("Standard directory exceeds the 4096 entry limit.");
		if (/^v\d+\.json$/.test(entry.name)) versions.push(entry.name);
	}
	if (versions.length === 0) return undefined;
	if (versions.length > 512 || versions.some((_,i) => !versions.includes(versionFile(i+1)))) return fail("Expected sequential rule versions (maximum 512).");
	const latest = rule.parse(await load(root, versionFile(versions.length), signal));
	if (latest.version !== versions.length) return fail("Invalid active rule version.");
	return latest;
}

// A decision, review or approval is never overwritten. Another author winning
// the same version slot forces a new proposal, including its new predecessor.
async function publish(root: string, file: string, data: unknown, signal?: AbortSignal) {
	let dir = root;
	for (const segment of storage.split("/")) {
		dir = path.join(dir, segment);
		try { await fs.mkdir(dir); } catch (e) { if (memoryErrorCode(e) !== "EEXIST") throw e; }
		await checkMemoryDirectory(dir);
	}
	const value = JSON.stringify({format:1, sha256:hash(data), data}, null, 2) + "\n";
	if (Buffer.byteLength(value) > 1024*1024) return fail("Review too large. Narrow the folder.");
	signal?.throwIfAborted();
	const dest = path.join(dir,file);
	let handle;
	try { handle = await fs.open(dest,"wx",0o600); }
	catch (err) {
		if (memoryErrorCode(err) !== "EEXIST") throw err;
		if (hash(await load(root,file,signal) ?? null) !== hash(data)) return fail("A different revision exists. Reopen the current standard.");
		return storage + "/" + file;
	}
	try { await handle.writeFile(value); } finally { await handle.close(); }
	return storage + "/" + file;
}

export function ratio(foreground: string, background: string) {
	function luminance(hex: string) {
		const [r,g,b] = [1,3,5].map(i => parseInt(hex.slice(i,i+2),16) / 255)
			.map(x => x <= 0.04045 ? x/12.92 : ((x+0.055)/1.055)**2.4);
		return 0.2126*r + 0.7152*g + 0.0722*b;
	}
	const a = luminance(foreground), b = luminance(background);
	return (Math.max(a,b)+0.05)/(Math.min(a,b)+0.05);
}

async function evaluate(active: z.infer<typeof rule>, fixes: z.infer<typeof alternatives> | undefined, read: ContrastReader, signal?: AbortSignal) {
	const entries: z.infer<typeof item>[] = [];
	let offset = 0, skipped = 0, total = -1;
	for (let page = 0; ; page++) {
		if (page >= 16) return fail("Inspect a narrower UI folder (maximum 16 pages).");
		signal?.throwIfAborted();
		const result = batch.parse(await read({target:active.folder,offset}));
		if (total >= 0 && result.total !== total) return fail("Prefab inventory changed while scanning.");
		total = result.total;
		const end = offset + result.scanned;
		if (total > 256 || offset !== result.offset || end > total || (end < total ? result.nextOffset !== end : result.nextOffset != null))
			return fail("Incomplete prefab coverage. Check the Editor version and select a folder with at most 256 prefabs.");
		skipped += result.skipped;
		entries.push(...result.items);
		if (entries.length > 512) return fail("Use a folder with at most 512 supported labels.");
		if (result.nextOffset == null) break;
		if (result.nextOffset <= offset || result.nextOffset >= total) return fail("Invalid prefab cursor.");
		offset = result.nextOffset;
	}
	const seen = new Set<string>();
	const checked = entries.map(row => {
		const key = row.guid + "/" + row.objectPath;
		if (seen.has(key) || !relativeProjectPath(row.path).startsWith(active.folder + "/") || !row.path.toLowerCase().endsWith(".prefab"))
			return fail("Unexpected or ambiguous UI subject.");
		seen.add(key);
		const exempt = active.exceptions.find(e => e.guid === row.guid && e.objectPath === row.objectPath && e.dependencyHash === row.dependencyHash);
		function grade(fg: string, bg: string) {
			const score = ratio(fg,bg);
			return { ratio: +score.toFixed(5), passes: score >= active.minimum };
		}
		const base = grade(row.foreground,row.background);
		// A panel may sit behind multiple labels. Apply a background proposal
		// to all panels in scope so a previously readable sibling is checked too.
		const predicted = fixes?.map(c => ({ name:c.name, ...grade(base.passes || exempt ? row.foreground : c.foreground ?? row.foreground,
			c.background ?? row.background) }));
		return { ...row, ...base, ...(exempt && { exception:exempt.reason }), predicted };
	});
	const failing = checked.filter(r => !r.passes && !r.exception);
	const comparison = fixes?.map((c,i) => ({ name:c.name, remaining:checked.filter(r => (!r.exception || r.passes) && !r.predicted![i].passes).length }));
	return { version:active.version, standard:hash(active), minimum:active.minimum, alternatives:fixes,
		total, skipped, checked, failing:failing.length, comparison };
}

export async function runStandard(root: string, raw: unknown, read?: ContrastReader, signal?: AbortSignal) {
	try {
		const q = input.parse(raw);
		const active = await current(root, signal);
		const readSource = sourceReader(root,signal);
		if (q.op === "propose" || q.op === "adopt") {
			const folder = relativeProjectPath(q.folder);
			if (!folder.startsWith("Assets/")) return fail("Select a folder under Assets.");
			const record = await loadMemoryRecord(root,q.decision,signal);
			if (!record || record.kind !== "decision") return fail("Record a project memory decision with its source files first.");
			if ((await memoryFreshness(record,readSource,signal)).status !== "current") return fail("Refresh the stale decision before proposing a rule.");
			const note = { decision:record.id, title:record.title, text:record.text, sources:record.sources };
			const proposed = { decision:record.id, folder, minimum:q.minimum, exceptions:q.exceptions, note,
				version:(active?.version ?? 0)+1, prior:active ? hash(active) : null };
			if (proposed.version > 512) return fail("Rule version limit reached.");
			const expected = hash(proposed);
			if (q.op === "propose") return { success:true, proposed, expected, requiresHumanReview:true };
			if (expected !== q.expected) return fail("Proposal changed. Review the current version before adopting.");
			const data = rule.parse({ ...proposed, approvedBy:q.approvedBy, approvedAt:new Date().toISOString() });
			const file = await publish(root,versionFile(data.version),data,signal);
			return { success:true, version:data.version, file, standard:hash(data) };
		}
		if (!active) return fail("No contrast rule adopted yet.");
		if (!read) return fail("Connect the selected project to Studio to check prefab evidence.");
		const prior = q.op === "check" ? undefined : await load(root,"review-" + q.review + ".json",signal);
		if (q.op !== "check" && (!prior || hash(prior) !== q.review)) return fail("Unknown review digest.");
		const fixes = q.op === "check" ? q.alternatives : alternatives.parse(prior.alternatives);
		const scan = await evaluate(active, fixes, read, signal);
		const freshness = await memoryFreshness({ format:1, id:active.decision, kind:"decision", recordedAt:active.approvedAt,
			title:active.note.title, text:active.note.text, sources:active.note.sources },readSource,signal);
		if (hash((await current(root,signal)) ?? null) !== scan.standard) return fail("Active standard changed during the scan.");
		const review = hash(scan);
		const stale = freshness.status !== "current" || (q.op !== "check" && q.review !== review);
		const affected = scan.checked.filter(r => !r.passes && !r.exception);
		const summary = { success:true, version:active.version, minimum:active.minimum, decision:active.decision,
			approvedBy:active.approvedBy, review, stale, sourceStatus:freshness.status, total:scan.total, skipped:scan.skipped,
			checked:scan.checked.length, failing:scan.failing, exceptions:scan.checked.filter(r => r.exception).length,
			affected:affected.slice(0,12), more:Math.max(0,affected.length-12), comparison:scan.comparison,
			status:stale ? "stale" : scan.failing ? "failed" : scan.skipped || !scan.checked.length ? "inconclusive" : "passed" };
		if (q.op === "check") {
			if (!q.save) return summary;
			if (!fixes || stale) return fail("Saving requires two alternatives and current decision sources.");
			const file = await publish(root,"review-" + review + ".json",scan,signal);
			return { ...summary,file };
		}
		const fileName = "approval-" + q.review + ".json";
		if (q.op === "reopen") {
			const value = await load(root,fileName,signal);
			const signed = value ? approval.parse(value) : undefined;
			return { ...summary, requestedReview:q.review, reviewedVersion:prior.version, alternatives:fixes,
				approval:!stale && signed?.review === q.review ? signed : null };
		}
		if (stale || scan.skipped || !scan.failing || !scan.comparison?.some(c => c.name === q.select && c.remaining === 0))
			return fail("Approval requires current, complete evidence and a selected alternative resolving every affected label.");
		const decision = approval.parse({ review, select:q.select, approvedBy:q.approvedBy, approvedAt:new Date().toISOString() });
		const file = await publish(root,fileName,decision,signal);
		return { ...summary, approval:decision, file, note:"Approved for implementation. No prefab colours changed." };
	} catch (err) {
		if (err instanceof z.ZodError || err instanceof SyntaxError) return fail("Invalid standard arguments, saved data or Editor contrast evidence.");
		throw err;
	}
}
