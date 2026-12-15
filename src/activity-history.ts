import { createHmac, randomBytes, randomUUID } from "node:crypto";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { LocalToolError } from "./error-envelope.js";
import { JOB_STATES } from "./job-state.js";
import { currentSessionScope, type SessionScope } from "./session-scope.js";

import { budgetOptions, captureBaseline, compareMetrics, measureReply, newMetrics } from "./workflow-metrics.js";

const capacity = 256;
const outcome = z.enum(["success", "error", "blocked", "canceled"]);
const options = z.strictObject({
	action: z.enum(["list", "summary", "export", "clear", "configure", "baseline", "compare"]).optional(),
	tool: z.string().min(1).max(128).optional().describe("Exact MCP name, e.g. unity_manage_scene."),
	outcome: outcome.optional(),
	since: z.iso.datetime({ offset: true }).optional().describe("Include calls completed at or after this timestamp."),
	jobRef: z.string().regex(/^[a-f0-9]{24}$/).optional().describe("Opaque reference from a previous entry."),
	limit: z.int().min(1).max(capacity).optional().describe("List only, newest first. Default 25."),
	confirm: z.literal(true).optional().describe("Required for clear. Clears all entries in this session."),
});
const commands = options.extend({ budget: z.record(z.string(), z.unknown()).optional().describe("configure: {maxMs?,maxBytes?,autoCompact?,regressionPct?,minSamples?}") });
const inputSchema = z.toJSONSchema(commands, { target: "draft-7", io: "input" }) as Tool["inputSchema"];
delete inputSchema.$schema;
export const ACTIVITY_HISTORY_TOOL: Tool = {
	name: "unity_activity_history",
	description: "Measure calls and response size. Last 256 calls in this MCP session. Configure budgets, capture a baseline and compare p95. No payload history.",
	inputSchema,
};

interface Entry {
	sequence: number;
	tool: string;
	via: "direct" | "unity_call";
	startedAt: string;
	completedAt: string;
	durationMs: number;
	bytes: number;
	savedBytes: number;
	outcome: z.infer<typeof outcome>;
	code?: string;
	jobRef?: string;
	jobState?: string;
}

function empty(project?: string) {
	return { project, label: randomUUID(), key: randomBytes(32), completed: 0, metrics: newMetrics(), entries: [] as Entry[] };
}
type History = ReturnType<typeof empty>;
// Never use client names, transport IDs or project paths as public identifiers.
const histories = new WeakMap<SessionScope, History>();

function history(owner: SessionScope, project?: string) {
	let state = histories.get(owner);
	if (!state || state.project !== project) {
		state = empty(project);
		histories.set(owner, state);
	}
	return state;
}

// Error codes and job fields can come from arbitrary plugin payloads. Admit
// known symbols only and correlate jobs without retaining the actual handle.
const codes = new Set([
	"TOOL_DISABLED", "INVALID_ARGS", "INVALID_ARGUMENT", "UNKNOWN_TOOL", "LOCAL_TOOL_ERROR",
	"EDITOR_BUSY", "EDITOR_EXITED", "EDITOR_NOT_RUNNING", "EDITOR_STARTING", "TIMEOUT",
	"RECONNECT_TIMEOUT", "NOT_CONNECTED", "AMBIGUOUS_EDITOR", "PROJECT_SCOPE_RELEASED",
	"CONNECTION_LOST", "JOB_NOT_FOUND", "CANCELED", "FRESHNESS_CHECK_INCOMPLETE",
]);
type Response = { isError?: boolean; content: Array<{ type: string; text?: string }> };

function metadata(state: History, response?: Response): Partial<Pick<Entry, "code" | "jobRef" | "jobState">> {
	const first = response?.content[0];
	if (first?.type !== "text" || !first.text || first.text.length > 65536 || !first.text.startsWith("{")) return {};
	let value;
	try { value = JSON.parse(first.text); } catch { return {}; }
	const job = value.jobId ?? value.continuationJobId ?? value.next?.jobId;
	const jobState = value.jobState ?? value.state;
	return {
		...(response?.isError && codes.has(value.code) && { code: value.code }),
		...(typeof job === "string" && job.length > 0 && job.length <= 256 && {
			jobRef: createHmac("sha256", state.key).update(job).digest("hex").slice(0, 24),
			...(JOB_STATES.includes(jobState) && { jobState }),
		}),
	};
}

/** tool must be a catalog name or a constant placeholder, never a request argument. */
export async function recordActivity<T extends Response>(
	tool: string, via: Entry["via"], project: () => string | undefined, signal: AbortSignal, dispatch: () => Promise<T>, allowPacking = true,
): Promise<T> {
	const owner = currentSessionScope();
	if (!owner || tool === ACTIVITY_HISTORY_TOOL.name) return dispatch();
	const state = history(owner, project());
	const startedAt = new Date().toISOString();
	const start = performance.now();
	let response: T | undefined;
	let durationMs: number | undefined;
	let bytes = 0, savedBytes = 0;
	try {
		response = await dispatch();
		durationMs = Math.round(performance.now() - start);
		if (histories.get(owner) !== state || project() !== state.project) return response;
		const measured = measureReply(response, durationMs, state.metrics, allowPacking);
		bytes = measured.bytes;
		savedBytes = measured.savedBytes;
		return measured.response ?? response;
	} finally {
		// A clear or project change also invalidates calls already in flight.
		if (histories.get(owner) === state && project() === state.project) {
			const details = metadata(state, response);
			state.entries.push({
				sequence: ++state.completed, tool, via, startedAt, completedAt: new Date().toISOString(),
				durationMs: durationMs ?? Math.round(performance.now() - start), bytes, savedBytes,
				outcome: signal.aborted ? "canceled" : details.code === "TOOL_DISABLED" ? "blocked"
					: !response || response.isError ? "error" : "success",
				...details,
			});
			if (state.entries.length > capacity) state.entries.shift();
		}
	}
}

export function runActivityHistory(args: Record<string, unknown>, project?: string) {
	const owner = currentSessionScope();
	if (!owner) throw new LocalToolError("SESSION_REQUIRED", "Activity history requires an MCP session.");
	const parsed = commands.safeParse(args);
	if (!parsed.success) throw new LocalToolError("INVALID_ARGS", "Invalid activity history arguments. Check the tool schema.");
	const { action = "list", tool, outcome, since, jobRef, limit, confirm } = parsed.data;
	if (action === "configure") {
		const value = budgetOptions.safeParse(parsed.data.budget);
		if (!value.success || confirm || tool || outcome || since || jobRef || limit)
			throw new LocalToolError("INVALID_ARGS", "Use configure with only a budget object. Pass {} to reset.");
		const state = history(owner, project);
		state.metrics.budget = value.data;
		state.metrics.configured = true;
		return { budget: state.metrics.budget };
	}
	if (parsed.data.budget || (action === "compare" && (outcome || since || jobRef)) ||
		(action === "baseline" && (tool || outcome || jobRef)))
		throw new LocalToolError("INVALID_ARGS", "Budget requires configure. Baseline accepts since. Compare accepts tool.");
	if (action === "clear") {
		if (!confirm || tool || outcome || since || jobRef || limit)
			throw new LocalToolError("INVALID_ARGS", "Clear requires confirm:true and no filters or limit.");
		const cleared = history(owner, project).entries.length;
		histories.delete(owner);
		return { cleared };
	}
	if (confirm || (action !== "list" && limit))
		throw new LocalToolError("INVALID_ARGS", "Use confirm only with clear and limit only with list.");
	const state = history(owner, project);
	const from = since ? Date.parse(since) : -Infinity;
	const matches = state.entries.filter(e => (!tool || e.tool === tool) && (!outcome || e.outcome === outcome)
		&& (!jobRef || e.jobRef === jobRef) && Date.parse(e.completedAt) >= from);
	const header = { session: state.label, capacity, retained: state.entries.length,
		evicted: state.completed - state.entries.length, matched: matches.length };
	if (action === "compare") return compareMetrics(state.metrics, state.entries, state.completed, tool);
	if (action === "baseline") {
		if (!matches.length) throw new LocalToolError("INVALID_ARGS", "A baseline needs completed calls.");
		return captureBaseline(state.metrics, matches, state.completed);
	}
	if (action === "summary") {
		const groups = new Map<string, { tool: string; calls: number; durationMs: number; success: number; error: number; blocked: number; canceled: number }>();
		for (const e of matches) {
			const row = groups.get(e.tool) ?? { tool: e.tool, calls: 0, durationMs: 0, success: 0, error: 0, blocked: 0, canceled: 0 };
			row.calls++;
			row.durationMs += e.durationMs;
			row[e.outcome]++;
			groups.set(e.tool, row);
		}
		return { ...header, tools: [...groups.values()].sort((a, b) => b.calls - a.calls) };
	}
	const entries = action === "export" ? matches : matches.reverse().slice(0, limit ?? 25);
	return { ...header, entries, truncated: entries.length < matches.length };
}
