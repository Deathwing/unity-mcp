import { randomUUID } from "node:crypto";
import { mkdtempSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import { z } from "zod";
import { ExecutionReceipts, type Entry, type ReceiptId } from "./execution-receipts.js";
import { isUnityToolDisabled } from "./disabled-tools.js";
import { UnityToolError } from "./unity-bridge.js";

const label = z.string().regex(/^[\w.-]{1,64}$/);
const base = { epoch: z.string().uuid(), actor: z.string().regex(/^[\w.-]{1,48}$/), requestId: label };
const operation = z.discriminatedUnion("kind", [
	z.object({ kind: z.literal("check") }).strict(),
	z.object({ kind: z.literal("tests"), exactNames: z.array(z.string().min(1).max(256)).min(1).max(16) }).strict(),
	z.object({ kind: z.literal("build") }).strict(),
]);
export const executionRequest = z.discriminatedUnion("action", [
	z.object({ action: z.literal("info") }).strict(),
	z.object({ action: z.literal("submit"), ...base, operation }).strict(),
	z.object({ action: z.literal("status"), ...base }).strict(),
	z.object({ action: z.literal("result"), ...base, page: z.number().int().min(0).max(2047) }).strict(),
]);
type Operation = z.infer<typeof operation>;
type Request = z.infer<typeof executionRequest>;
type Call = (tool: string, args: Record<string, unknown>) => Promise<unknown>;
const toolFor = { check: "team", tests: "run_tests", build: "manage_build" } as const;

export function executionTool(op: Operation) { return toolFor[op.kind]; }

function fields(value: unknown): Record<string, unknown> {
	return value && typeof value === "object" ? value as Record<string, unknown> : {};
}

// Only the status call is repeated. Starting either operation again after an
// uncertain acknowledgement could execute project code or create another build.
export async function executeOperation(op: Operation, actor: string, call: Call, signal: AbortSignal, acknowledge?: (id: string) => void) {
	const tool = executionTool(op);
	if (op.kind === "check") return call(tool, { action: "check", actor });
	const reservations = fields(await call("team", { action: "status", actor }));
	if (reservations.error) return reservations;
	if (reservations.universalReservations !== true)
		return { code: "UNSUPPORTED_EDITOR", error: "Update the Editor package to enforce shared reservations." };
	if (reservations.total !== 0 || !Array.isArray(reservations.claims) || reservations.claims.length || reservations.more !== false)
		return { code: "RESERVATION_CONFLICT", error: "Tests and builds require a confirmed empty reservation list." };
	let result;
	const tests = op.kind === "tests";
	if (tests) {
		result = await call(tool, { action: "run", mode: "edit", exactNames: op.exactNames, wait: false, failuresOnly: false });
	} else {
		const settings = fields(await call(tool, { action: "get_settings" }));
		if (settings.error) return settings;
		const target = settings.activeBuildTarget;
		const filenames = new Map([["StandaloneWindows64", "Player.exe"], ["StandaloneWindows", "Player.exe"],
			["StandaloneOSX", "Player.app"], ["StandaloneLinux64", "Player"]]);
		const filename = typeof target === "string" && filenames.get(target);
		if (!filename) return { error: "Select a supported desktop build target first.", code: "UNSUPPORTED_TARGET" };
		const check = fields(await call("team", { action: "check", actor }));
		if (check.error) return check;
		const snapshot = fields(check.snapshot);
		if (snapshot.clean !== true || snapshot.platform !== target)
			return { code: "BUILD_PREFLIGHT_FAILED", error: "Check the active target, enabled scenes, unsaved edits and script compilation before building.", snapshot };
		// Exclusive fresh directory. No part of the output path is supplied by the requester.
		const outputPath = join(mkdtempSync(join(tmpdir(), "unity-mcp-build-")), filename);
		result = await call(tool, { action: "build", platform: target, outputPath, async: true });
	}
	const idField = tests ? "runId" : "buildId";
	const id = fields(result)[idField];
	if (!fields(result).error && validId(id)) acknowledge?.(id);
	const until = Date.now() + 2 * 60 * 60_000;
	while (true) {
		const row = fields(result);
		if (row.status === "completed" || row.error) return result;
		if (!validId(id) || row[idField] !== id || !["queued", "running", "building"].includes(String(row.status)) || Date.now() >= until)
			throw new Error("Editor operation could not be confirmed.");
		await sleep(1500, undefined, { signal });
		try {
			result = await call(tool, tests ? { action: "status", runId: id, failuresOnly: false } : { action: "build_status", buildId: id });
		} catch {
			throw new Error("Editor lost the status of an acknowledged operation.");
		}
		if (fields(result)[idField] !== id || (fields(result).error && fields(result).status !== "completed")) throw new Error("Editor operation status unavailable.");
	}
}

function successful(op: Operation, row: Record<string, unknown>) {
	if (row.error) return false;
	if (op.kind === "check") return true;
	if (row.status !== "completed") return false;
	if (op.kind === "build") return typeof row.buildId === "string" && row.succeeded === true && row.result === "Succeeded";
	const summary = fields(row.summary);
	if (typeof row.runId !== "string" || !Array.isArray(row.results) || !row.results.length ||
		summary.total !== row.results.length || summary.passed !== summary.total ||
		summary.failed !== 0 || summary.skipped !== 0 || summary.inconclusive !== 0) return false;
	const requested = new Set(op.exactNames);
	const seen = new Set<string>();
	for (const item of row.results) {
		const { fullName, status } = fields(item);
		if (typeof fullName !== "string" || !requested.has(fullName) || status !== "Passed") return false;
		seen.add(fullName);
	}
	return seen.size === requested.size;
}

function validId(value: unknown): value is string {
	return typeof value === "string" && value.length > 0 && value.length <= 256;
}

function terminalState(op: Operation, row: Record<string, unknown>) {
	if (row.interrupted === true || (op.kind === "build" && row.result === "Unknown")) return "unknown";
	return successful(op, row) ? "completed" : "failed";
}

export class ExecutionQueue {
	readonly epoch = randomUUID();
	private entries = new Map<string, Entry>();
	private tail = Promise.resolve();
	private pending = 0;
	private halted = false;
	constructor(private run: (op: Operation, actor: string, acknowledge: (id: string) => void) => Promise<unknown>,
		private disabled: ReadonlySet<string>, private receipts?: ExecutionReceipts, private statusCall?: Call) {}

	private finish(entry: Entry, req: ReceiptId, op: Operation, result: unknown) {
		const row = fields(result);
		entry.state = terminalState(op, row);
		const id = row[op.kind === "build" ? "buildId" : "runId"];
		if (op.kind !== "check" && !row.error && validId(id)) entry.operationId = id;
		delete entry.result;
		delete entry.resultArtifact;
		delete entry.storageError;
		const bytes = Buffer.from(JSON.stringify(result) ?? "null");
		if (bytes.length <= 56 * 1024) entry.result = result;
		else {
			try {
				if (!this.receipts) throw new Error();
				entry.resultArtifact = this.receipts.storeResult(req, bytes);
			} catch { entry.storageError = "RESULT_STORAGE_UNAVAILABLE"; }
		}
	}

	/** Older epochs are read-only. Only a matching terminal status can replace
	 * uncertainty. An unavailable Editor record never causes a second dispatch. */
	async retrieve(req: Extract<Request, { action: "status" | "result" }>): Promise<Record<string, unknown>> {
		const currentEpoch = req.epoch === this.epoch;
		const key = JSON.stringify([req.actor, req.requestId]);
		const live = currentEpoch ? this.entries.get(key) : undefined;
		if (!this.receipts || (currentEpoch && live?.state !== "unknown")) return this.handle(req);
		try {
			const entry = live ? { ...live } : this.receipts.load(req);
			if (!entry) return { code: "UNKNOWN_REQUEST", error: "No retained receipt for these identifiers." };
			const op: Operation = operation.parse(JSON.parse(entry.signature));
			if (["queued", "running", "unknown"].includes(entry.state)) {
				entry.state = "unknown";
				if (req.action === "status" && await this.reconcile(req, op, entry) && live) this.entries.set(key, entry);
			}
			return this.view(entry, req);
		} catch { return { code: "RECEIPT_UNAVAILABLE", error: "The protected receipt could not be read." }; }
	}

	private async reconcile(req: ReceiptId, op: Operation, entry: Entry) {
		const id = entry.operationId;
		if (!id || op.kind === "check" || !this.statusCall || !this.receipts ||
			isUnityToolDisabled("team", this.disabled) || isUnityToolDisabled(executionTool(op), this.disabled)) return false;
		try {
			const tests = op.kind === "tests";
			const args = tests ? { action: "status", runId: id, failuresOnly: false } : { action: "build_status", buildId: id };
			const row = fields(await this.statusCall(executionTool(op), args));
			if (row[tests ? "runId" : "buildId"] !== id || row.error) return false;
			if (["queued", "running", "building"].includes(String(row.status))) {
				entry.state = "running";
				return false;
			}
			const hasEvidence = tests ? (Array.isArray(row.results) && typeof fields(row.summary).total === "number") :
				typeof row.succeeded === "boolean" && ["Succeeded", "Failed", "Cancelled", "Unknown"].includes(String(row.result));
			if (row.status !== "completed" || !hasEvidence) return false;
			this.finish(entry, req, op, row);
			try { this.receipts.save(req, entry); }
			catch { entry.storageError = "RECEIPT_STORAGE_UNAVAILABLE"; }
			return true;
		} catch { return false; }
	}

	handle(req: Request): Record<string, unknown> {
		if (req.action === "info") return { epoch: this.epoch, halted: this.halted };
		if (req.epoch !== this.epoch) return { code: "EXECUTION_EPOCH_CHANGED", error: "This epoch accepts only status and result reads." };
		const key = JSON.stringify([req.actor, req.requestId]);
		const known = this.entries.get(key);
		if (req.action !== "submit") return known ? this.view(known, req) : { code: "UNKNOWN_REQUEST", error: "Unknown request ID in this epoch." };
		const signature = JSON.stringify(req.operation);
		if (known) return known.signature === signature ? this.view(known, req) : { code: "REQUEST_CONFLICT", error: "Request ID already used for another operation." };
		if (isUnityToolDisabled("team", this.disabled) || isUnityToolDisabled(executionTool(req.operation), this.disabled)) return { code: "TOOL_DISABLED", error: "Host disabled this tool." };
		if (this.halted || this.pending >= 12 || this.entries.size >= 256)
			return { code: "QUEUE_UNAVAILABLE", error: "Queue halted, full, or at its session retention limit." };
		const entry: Entry = { signature, state: "queued" };
		try {
			this.receipts?.reserve();
			this.receipts?.save(req, entry);
		} catch { return { code: "QUEUE_UNAVAILABLE", error: "Cannot reserve durable receipt storage." }; }
		this.entries.set(key, entry);
		this.pending++;
		this.tail = this.tail.then(async () => {
			try {
				if (this.halted) { entry.state = "skipped"; return; }
				entry.state = "running";
				this.receipts?.save(req, entry);
				const result = await this.run(req.operation, req.actor, id => {
					entry.operationId = id;
					this.receipts?.save(req, entry);
				});
				this.finish(entry, req, req.operation, result);
				if (entry.state === "unknown") this.halted = true;
			} catch (error) {
				if (error instanceof UnityToolError && !error.data.jobId) this.finish(entry, req, req.operation, error.toJSON());
				else { entry.state = "unknown"; this.halted = true; }
			} finally {
				this.pending--;
				try { this.receipts?.save(req, entry); }
				catch { entry.storageError = "RECEIPT_STORAGE_UNAVAILABLE"; this.halted = true; }
			}
		});
		return this.view(entry, req);
	}
	private view(entry: Entry, req: ReceiptId & { action: string; page?: number }): Record<string, unknown> {
		const { epoch, actor, requestId } = req;
		const view: Record<string, unknown> = { epoch, actor, requestId, state: entry.state };
		if (entry.operationId) view[JSON.parse(entry.signature).kind === "build" ? "buildId" : "runId"] = entry.operationId;
		if (entry.storageError) view.storageError = entry.storageError;
		if (entry.resultArtifact) view.resultArtifact = entry.resultArtifact;
		if (req.action === "result") {
			if (!entry.resultArtifact || !this.receipts || req.page === undefined || req.page >= entry.resultArtifact.pages)
				return { ...view, code: "NO_RESULT_PAGE", error: "No retained page at this index." };
			try { return { ...view, page: req.page, data: this.receipts.readPage(req, entry.resultArtifact, req.page) }; }
			catch { return { ...view, code: "RESULT_UNAVAILABLE", error: "Result page unavailable." }; }
		}
		return { ...view, result: entry.result };
	}
}
