import { createHash, randomBytes, randomUUID, timingSafeEqual } from "node:crypto";
import { constants } from "node:fs";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";

import { recoverWorkflow, type RecoveryHost, type RecoveryJournal } from "./workflow-recovery.js";

type Args = Record<string, unknown>;
type Step = { jobId?: string; claimRevision: number; name: string; status: "started" | "completed" | "failed"; owner: string; evidence: string; startedAt: number; finishedAt?: number; finishedBy?: string; reconciled?: boolean };
type Lease = { claimRevision: number; owner: string; digest: string; expiresAt: number };
type Entry = { planHash?: string; revision: number; workflow: string; lease: Lease | null; steps: Step[]; event: { action: string; owner: string; at: number; step?: string; evidence?: string } };
const actions = ["claim", "release", "begin", "finish", "resolve", "status", "observe", "report", "preview", "run", "resume"];
export const WORKFLOW_TOOL: Tool = {
	name: "unity_workflow",
	description: "Track and resume Editor work. Claim a workflow, preview steps, run or resume by planHash and revision. Manual steps support begin, finish and resolve.",
	inputSchema: { type: "object", additionalProperties: false, required: ["action", "workflow"], properties: {
		steps: { type:"array", items:{ type:"object" }, description:"1–16 {name,tool,params?,expect?:{path,equals}}. Use the same steps on resume." },
		planHash: { type:"string" },
		action: { type: "string", enum: actions }, workflow: { type: "string", description: "Shared, case-sensitive resource name; 1–64 ASCII letters, digits, dots, underscores or hyphens." },
		owner: { type: "string" }, token: { type: "string", description: "Private bearer token returned by claim." },
		ttlMs: { type: "integer", minimum: 1000, maximum: 3600000 }, step: { type: "string" },
		revision: { type: "integer", minimum: 0, description: "Expected revision for run, resume, begin, finish or resolve." },
		requires: { type: "array", items: { type: "string" }, maxItems: 16 },
		outcome: { type: "string", enum: ["completed", "failed"] }, evidence: { type: "string", maxLength: 1024 },
		cursor: { type: "integer", minimum: 0 }, waitMs: { type: "integer", minimum: 0, maximum: 120000, description: "Polling limit in ms. Up to 10000 for observe or 120000 for run and resume." },
	} },
};

class WorkflowError extends Error {
	constructor(readonly code: string, message: string) { super(message); }
}
function fail(code: string, message: string): never { throw new WorkflowError(code, message); }
function identifier(value: unknown): string {
	if (typeof value !== "string" || !/^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/.test(value)) fail("INVALID_ARGS", "Expected an ASCII workflow, owner or step identifier of 1–64 characters.");
	return value;
}
function integer(value: unknown, min: number, max: number): number {
	if (typeof value !== "number" || !Number.isSafeInteger(value) || value < min || value > max) fail("INVALID_ARGS", "Integer argument is outside its supported range.");
	return value;
}
function digest(value: string) { return createHash("sha256").update(value).digest("hex"); }
function owns(lease: Lease | null, token: unknown) {
	return lease !== null && typeof token === "string" && /^[a-f0-9]{64}$/.test(token) &&
		timingSafeEqual(Buffer.from(lease.digest, "hex"), Buffer.from(digest(token), "hex"));
}
function fsCode(e: unknown) { return (e as NodeJS.ErrnoException).code; }
async function directory(parent: string, name: string, create: boolean) {
	const target = path.join(parent, name);
	if (create) {
		try { await fs.mkdir(target, { mode: 0o700 }); }
		catch (e) { if (fsCode(e) !== "EEXIST") throw e; }
	}
	const info = await fs.lstat(target);
	if (!info.isDirectory() || info.isSymbolicLink() || path.relative(target, await fs.realpath(target)) !== "")
		fail("UNSAFE_STORAGE", "Workflow storage requires direct, unlinked directories.");
	return target;
}
async function storage(project: string, workflow: string) {
	let dir = await fs.realpath(project);
	for (const segment of ["Library", "UnityMCP", "Workflows", digest(workflow)]) dir = await directory(dir, segment, true);
	return dir;
}
const versionDir = (n: number) => "r-" + String(n).padStart(10, "0");
async function latest(dir: string) {
	let revision = 0;
	for (const name of await fs.readdir(dir)) {
		if (/^r-[0-9]{10}$/.test(name)) revision = Math.max(revision, Number(name.slice(2)));
	}
	return revision;
}
function blank(workflow: string): Entry {
	return { revision: 0, workflow, lease: null, steps: [], event: { action: "initial", owner: "", at: 0 } };
}
function validate(entry: Entry, workflow: string, revision: number) {
	if (!entry || entry.workflow !== workflow || entry.revision !== revision || !Array.isArray(entry.steps) || entry.steps.length > 64 ||
		!entry.event || !["claim", "release", "begin", "finish", "resolve", "track", "unsent"].includes(entry.event.action) || !Number.isSafeInteger(entry.event.at))
		fail("INVALID_JOURNAL", "Invalid workflow revision.");
	identifier(entry.event.owner);
	if (entry.event.step !== undefined) identifier(entry.event.step);
	for (const value of [entry.event.evidence, ...entry.steps.map(s => s?.evidence)])
		if (value !== undefined && (typeof value !== "string" || value.length > 1024)) fail("INVALID_JOURNAL", "Invalid evidence.");
	if (entry.lease !== null) {
		identifier(entry.lease.owner);
		if (!/^[a-f0-9]{64}$/.test(entry.lease.digest) || !Number.isSafeInteger(entry.lease.expiresAt) || !Number.isSafeInteger(entry.lease.claimRevision)) fail("INVALID_JOURNAL", "Invalid lease.");
	}
	if (entry.planHash !== undefined && !/^[0-9a-f]{64}$/.test(entry.planHash)) fail("INVALID_JOURNAL", "Invalid plan hash.");
	for (const s of entry.steps) {
		if (s.jobId !== undefined && (!entry.planHash || !/^[\w.-]{1,128}$/.test(s.jobId))) fail("INVALID_JOURNAL", "Invalid job receipt.");
		identifier(s.name); identifier(s.owner);
		if (s.finishedBy !== undefined) identifier(s.finishedBy);
		if (!["started", "completed", "failed"].includes(s.status) || !Number.isSafeInteger(s.startedAt) || !Number.isSafeInteger(s.claimRevision) || typeof s.evidence !== "string") fail("INVALID_JOURNAL", "Invalid step.");
	}
}
async function read(dir: string, workflow: string, revision: number): Promise<Entry> {
	if (!revision) return blank(workflow);
	const folder = await directory(dir, versionDir(revision), false);
	const file = path.join(folder, "state.json");
	const info = await fs.lstat(file);
	if (!info.isFile() || info.isSymbolicLink() || info.nlink !== 1 || info.size > 512 * 1024) fail("UNSAFE_STORAGE", "Invalid workflow journal file.");
	const handle = await fs.open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	try {
		const stat = await handle.stat();
		if (!stat.isFile() || stat.nlink !== 1 || stat.dev !== info.dev || stat.ino !== info.ino || stat.size !== info.size) fail("UNSAFE_STORAGE", "Workflow journal changed during open.");
		const bytes = Buffer.alloc(info.size + 1);
		let used = 0;
		while (used < bytes.length) {
			const { bytesRead } = await handle.read(bytes, used, bytes.length - used, used);
			if (!bytesRead) break;
			used += bytesRead;
		}
		if (used !== info.size) fail("UNSAFE_STORAGE", "Workflow journal changed during read.");
		const entry: Entry = JSON.parse(bytes.toString("utf8", 0, used));
		validate(entry, workflow, revision);
		return entry;
	} finally { await handle.close(); }
}
async function publish(dir: string, entry: Entry) {
	// Renaming a populated directory cannot replace a competing populated revision.
	const temp = await fs.mkdtemp(path.join(dir, ".staging-"));
	const file = path.join(temp, "state.json");
	const destination = path.join(dir, versionDir(entry.revision));
	try {
		const handle = await fs.open(file, "wx", 0o600);
		try { await handle.writeFile(JSON.stringify(entry)); await handle.sync(); } finally { await handle.close(); }
		try { await fs.rename(temp, destination); return true; }
		catch (e) {
			if (!["EPERM", "EACCES", "ENOTEMPTY", "EEXIST"].includes(fsCode(e) ?? "")) throw e;
			await directory(dir, versionDir(entry.revision), false);
			return false;
		}
	} finally {
		// After successful publication the staging path has disappeared.
		await fs.unlink(file).catch(e => { if (fsCode(e) !== "ENOENT") throw e; });
		await fs.rmdir(temp).catch(e => { if (fsCode(e) !== "ENOENT") throw e; });
	}
}

function view(current: Entry, now: number) {
	const lease = current.lease;
	return { workflow: current.workflow, ...(current.planHash && { planHash: current.planHash }), revision: current.revision, claim: lease ? { owner: lease.owner, expiresAt: lease.expiresAt, active: lease.expiresAt > now } : null,
		steps: current.steps.map(s => ({ name: s.name, ...(s.jobId && { jobId: s.jobId }), owner: s.owner, status: s.status, evidence: s.evidence, startedAt: s.startedAt, finishedAt: s.finishedAt, finishedBy: s.finishedBy, reconciled: s.reconciled })),
		pending: current.steps.filter(s => s.status === "started").map(s => s.name) };
}
function update(current: Entry, args: Args, now: number, newToken: string) {
	const action = String(args.action);
	const live = current.lease && current.lease.expiresAt > now;
	const lease = current.lease;
	const tokenMatches = owns(lease, args.token);
	const entry: Entry = { ...current, revision: current.revision + 1, steps: current.steps.map(s => ({ ...s })),
		event: { action, owner: "", at: now } };
	if (action === "claim") {
		const owner = identifier(args.owner);
		const ttl = integer(args.ttlMs ?? 60000, 1000, 3600000);
		if (live && (!tokenMatches || lease!.owner !== owner)) fail("CLAIM_HELD", "An active lease already holds this workflow.");
		entry.lease = { owner, claimRevision: live ? lease!.claimRevision : entry.revision, expiresAt: now + ttl, digest: live ? lease!.digest : digest(newToken) };
		entry.event.owner = owner;
		return entry;
	}
	if (!live || !tokenMatches || !lease) fail("CLAIM_REQUIRED", "Supply the active workflow claim token.");
	entry.event.owner = lease.owner;
	if (action === "release") { entry.lease = null; return entry; }
	if (integer(args.revision, 0, 9999999998) !== current.revision) fail("REVISION_CONFLICT", "The workflow changed. Read its current revision and step state.");
	const name = identifier(args.step);
	entry.event.step = name;
	const existing = entry.steps.find(s => s.name === name);
	if (action === "begin") {
		if (existing) fail("STEP_EXISTS", "This step has a durable record. Inspect its outcome before doing work.");
		if (entry.steps.some(s => s.status === "started")) fail("UNRESOLVED_STEP", "Verify and resolve the started step before beginning another.");
		if (entry.steps.length >= 64) fail("WORKFLOW_FULL", "This workflow reached its 64-step limit.");
		const required = args.requires ?? [];
		if (!Array.isArray(required) || required.length > 16) fail("INVALID_ARGS", "requires accepts up to 16 completed step names.");
		for (const key of required) {
			const dep = identifier(key);
			if (!entry.steps.some(s => s.name === dep && s.status === "completed")) fail("PRECONDITION_FAILED", "A required step is incomplete: " + dep);
		}
		entry.steps.push({ name, claimRevision: lease.claimRevision, owner: lease.owner, startedAt: now, status: "started", evidence: "" });
		return entry;
	}
	if (!existing || existing.status !== "started") fail("STEP_NOT_PENDING", "Only a started step can receive a final outcome.");
	if (args.outcome !== "completed" && args.outcome !== "failed") fail("INVALID_ARGS", "Supply a completed or failed outcome.");
	if (typeof args.evidence !== "string" || !args.evidence.trim() || args.evidence.length > 1024) fail("INVALID_ARGS", "Provide 1–1024 characters of evidence.");
	if (action === "finish" && (existing.claimRevision !== lease.claimRevision))
		fail("RESOLUTION_REQUIRED", "A successor must use resolve and provide independently verified evidence.");
	existing.status = args.outcome;
	existing.evidence = args.evidence;
	existing.finishedAt = now;
	existing.finishedBy = lease.owner;
	existing.reconciled = action === "resolve";
	entry.event.evidence = args.evidence;
	return entry;
}

function html(value: string) {
	return value.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&#39;");
}
// Static styling is content-addressed. The report works without network access or scripts.
const reportStyle = [
	"*{box-sizing:border-box}body{margin:0;background:#f5f6f1;color:#172d32;font:16px/1.5 system-ui,sans-serif}",
	"main{max-width:1120px;margin:auto;padding:clamp(18px,5vw,68px)}header{border-top:5px solid #08786d;padding:22px 0}",
	"small,th{font:600 .78rem/1.4 system-ui;letter-spacing:.065em;text-transform:uppercase;color:#416064}",
	"h1{margin:.15em 0;font-size:clamp(2rem,4.5vw,3.8rem);line-height:1.15;letter-spacing:-.04em;overflow-wrap:anywhere}",
	"p{color:#416064}nav{display:flex;flex-wrap:wrap;gap:14px 36px}b{font-variant-numeric:tabular-nums}",
	"section{overflow:auto}table{width:100%;border-collapse:collapse;text-align:left;background:#fff}",
	"caption{text-align:left;font-size:1.2rem;font-weight:650;padding:28px 0 12px}",
	"td,th{border-bottom:1px solid #ccd9d7;padding:14px;vertical-align:top;overflow-wrap:anywhere}td:last-child{min-width:16ch;white-space:pre-wrap}",
	".completed{color:#006651}.failed{color:#ae3e24}.started{color:#805308}td:first-child{font-weight:600}",
	"@media print{body{background:white;font-size:10pt}main{padding:0}tr{break-inside:avoid}section{overflow:visible}}",
].join("");

async function report(dir: string, entry: Entry, now: number) {
	const snapshot = view(entry, now);
	const styleHash = createHash("sha256").update(reportStyle).digest("base64");
	const redact = (s: string) => html(s.replace(/[0-9a-f]{64}/gi, "[redacted]"));
	const rows = snapshot.steps.map(s => "<tr><td>" + redact(s.name) + "</td><td>" + redact(s.owner) + '</td><td><b class="' + s.status + '">' + s.status +
		"</b></td><td>" + redact(s.finishedBy ?? "—") + (s.reconciled ? " (resolved)" : "") + "</td><td>" + redact(s.evidence) + "</td></tr>").join("");
	const title = redact(snapshot.workflow);
	const totals = (["completed","failed","started"] as const).map(status => '<span><b class="' + status + '">' +
		snapshot.steps.filter(s => s.status === status).length + "</b> " + (status === "started" ? "pending" : status) + "</span>").join("");
	const content = '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">' +
		'<meta http-equiv="Content-Security-Policy" content="default-src &#39;none&#39;; style-src &#39;sha256-' + styleHash + '&#39;; base-uri &#39;none&#39;; form-action &#39;none&#39;"><title>' +
		title + " workflow evidence</title><style>" + reportStyle + "</style></head><body><main><header><small>Unity MCP &nbsp; / &nbsp; Workflow evidence</small><h1>" + title +
		"</h1><p>Revision " + snapshot.revision + " &nbsp; · &nbsp; Claim " + (snapshot.claim?.active ? "held by " + redact(snapshot.claim.owner) : "inactive") +
		" &nbsp; · &nbsp; " + new Date(now).toISOString() + "</p></header><nav>" + totals + "</nav>" +
		"<section><table><caption>Recorded steps</caption><thead><tr><th>Step</th><th>Started by</th><th>Outcome</th><th>Verified by</th><th>Evidence</th></tr></thead><tbody>" +
		rows + "</tbody></table></section></main></body></html>";
	const file = path.join(dir, "report-" + randomUUID() + ".html");
	await fs.writeFile(file, content, { flag: "wx", mode: 0o600 });
	return file;
}

// All updates compare the observed revision and publish with the same atomic
// rename as manual steps. Concurrent resumes can poll, but only one can begin.
async function execute(dir: string, args: Args, project: string, host: RecoveryHost, signal?: AbortSignal) {
	let entry = await read(dir, identifier(args.workflow), await latest(dir));
	if (args.action !== "preview" && args.revision !== entry.revision)
		fail("REVISION_CONFLICT", "Use the latest workflow revision.");
	async function check() {
		signal?.throwIfAborted();
		if (await latest(dir) !== entry.revision) fail("REVISION_CONFLICT", "Inspect status before resuming.");
		if (!owns(entry.lease, args.token) || entry.lease!.expiresAt <= Date.now()) fail("CLAIM_REQUIRED", "Acquire or renew the workflow claim.");
	}
	async function commit(next: Entry) {
		if (next.revision > 9999999999) fail("WORKFLOW_FULL", "Workflow revision limit reached.");
		if (!await publish(dir, next)) fail("REVISION_CONFLICT", "Inspect status before resuming.");
		entry = next;
	}
	const journal: RecoveryJournal = {
		get steps() { return entry.steps; },
		get revision() { return entry.revision; },
		get planHash() { return entry.planHash; },
		check,
		async begin(step, planHash) {
			await check();
			const next = update(entry, { action: "begin", token: args.token, revision: entry.revision, step }, Date.now(), "");
			await commit({ ...next, planHash });
		},
		async recordDispatch(jobId) {
			// A lease renewal can legitimately publish a revision while the Editor
			// acknowledges. Attach only to this exact, still-pending dispatch.
			const sent = entry.steps.at(-1)!;
			const hash = entry.planHash;
			for (let attempt = 0; attempt < 12; attempt++) {
				const latestEntry = await read(dir, entry.workflow, await latest(dir));
				const step = latestEntry.steps.at(-1);
				if (!step || latestEntry.planHash !== hash || step.name !== sent.name || step.startedAt !== sent.startedAt ||
					step.claimRevision !== sent.claimRevision || step.status !== "started" || step.jobId || latestEntry.revision >= 9999999999) break;
				const steps = latestEntry.steps.slice(0, -1);
				if (jobId !== null) steps.push({ ...step, jobId });
				const next: Entry = { ...latestEntry, revision: latestEntry.revision + 1, steps,
					event: { action: jobId === null ? "unsent" : "track", step: step.name, owner: step.owner, at: Date.now() } };
				if (await publish(dir, next)) { entry = next; return; }
			}
			fail("REVISION_CONFLICT", jobId === null ? "No call sent. Check the latest workflow status." :
				"Inspect the acknowledged job before resuming: " + jobId);
		},
		async finish(outcome, evidence) {
			await check();
			const step = entry.steps.at(-1)!;
			await commit(update(entry, { action: entry.lease!.claimRevision === step.claimRevision ? "finish" : "resolve",
				token: args.token, revision: entry.revision, step: step.name, outcome, evidence }, Date.now(), ""));
		},
	};
	return recoverWorkflow(args, project, host, journal, signal);
}

export async function runWorkflow(args: Args, project: string, signal?: AbortSignal, host?: RecoveryHost): Promise<Args> {
	try {
		const workflow = identifier(args.workflow);
		if (typeof args.action !== "string" || !actions.includes(args.action)) fail("INVALID_ARGS", "Unknown workflow action.");
		signal?.throwIfAborted();
		const dir = await storage(project, workflow);
		if (["preview", "run", "resume"].includes(args.action)) {
			if (!host) fail("EDITOR_REQUIRED", "Use a project-scoped MCP host.");
			return await execute(dir, args, project, host, signal);
		}
		if (args.action === "observe") {
			const cursor = integer(args.cursor ?? 0, 0, 9999999999);
			const deadline = Date.now() + integer(args.waitMs ?? 0, 0, 10000);
			let newest = await latest(dir);
			if (cursor > newest) fail("INVALID_CURSOR", "Cursor exceeds the latest workflow revision.");
			while (cursor === newest && Date.now() < deadline) {
				await sleep(Math.min(100, deadline - Date.now()), undefined, { signal });
				newest = await latest(dir);
			}
			const end = Math.min(newest, cursor + 32);
			const events = [];
			for (let n = cursor + 1; n <= end; n++) {
				signal?.throwIfAborted();
				const { event } = await read(dir, workflow, n);
				events.push({ revision: n, action: event.action, owner: event.owner, at: event.at, step: event.step, evidence: event.evidence });
			}
			return { success: true, workflow, cursor: end, latest: newest, more: end < newest, events };
		}
		const newToken = randomBytes(32).toString("hex");
		for (let attempt = 0; attempt < 12; attempt++) {
			signal?.throwIfAborted();
			const current = await read(dir, workflow, await latest(dir));
			const now = Date.now();
			if (args.action === "status") return { success: true, ...view(current, now) };
			if (args.action === "report") return { success: true, revision: current.revision, path: await report(dir, current, now) };
			if (current.revision >= 9999999999) fail("WORKFLOW_FULL", "Workflow revision limit reached.");
			if (current.planHash && (args.action === "begin" || args.action === "finish"))
				fail("WORKFLOW_CONFLICT", "Use resume or explicitly resolve an independently verified result.");
			const next = update(current, args, now, newToken);
			if (!await publish(dir, next)) continue;
			return { success: true, ...view(next, now), ...(args.action === "claim" && { token: next.lease!.digest === digest(newToken) ? newToken : args.token }) };
		}
		fail("WORKFLOW_BUSY", "Concurrent writers changed the workflow. Retry after reading its status.");
	} catch (e) {
		return { success: false, code: e instanceof WorkflowError ? e.code : signal?.aborted ? "WORKFLOW_CANCELED" : "WORKFLOW_STORAGE_ERROR", error: (e as Error).message };
	}
}
