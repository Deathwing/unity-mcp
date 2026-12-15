import { z } from "zod";
import { compactRows } from "./compact-rows.js";

export const budgetOptions = z.strictObject({
	maxMs: z.int().min(1).max(900000).optional(),
	maxBytes: z.int().min(1).max(1_000_000_000).optional(),
	regressionPct: z.number().min(0).max(1000).default(20),
	minSamples: z.int().min(1).max(128).default(3),
	autoCompact: z.boolean().default(false),
});
type Budget = z.infer<typeof budgetOptions>;
type Entry = { tool: string; outcome: string; durationMs: number; bytes: number; savedBytes: number; sequence: number };
type Response = { isError?: boolean; content: Array<{ type: string; text?: string }> };

function distribution(series: number[]) {
	const sorted = [...series].sort((a,b) => a-b);
	return { total: sorted.reduce((a,b) => a+b, 0), p50: sorted[Math.ceil(sorted.length * .5)-1],
		p95: sorted[Math.ceil(sorted.length * .95)-1], max: sorted.at(-1)! };
}

function group(entries: Entry[]) {
	const groups = new Map<string, Entry[]>();
	for (const entry of entries) {
		const rows = groups.get(entry.tool) ?? [];
		rows.push(entry);
		groups.set(entry.tool, rows);
	}
	return new Map([...groups].map(([tool, rows]) => [tool, {
		calls: rows.length, failures: rows.filter(e => e.outcome !== "success").length,
		ms: distribution(rows.map(e => e.durationMs)), bytes: distribution(rows.map(e => e.bytes)),
		savedBytes: rows.reduce((total,row) => total + row.savedBytes, 0),
	}]));
}

export function newMetrics() {
	return { budget: budgetOptions.parse({}), configured: false,
		baseline: undefined as undefined | { through: number; tools: ReturnType<typeof group> } };
}
type Metrics = ReturnType<typeof newMetrics>;

function exceeds(budget: Budget, ms: number, bytes: number) {
	return [...(budget.maxMs && ms > budget.maxMs ? ["ms"] : []),
		...(budget.maxBytes && bytes > budget.maxBytes ? ["bytes"] : [])];
}

// Count compact UTF-8 result JSON excluding transport framing and our own
// diagnostic. Never keep a body and never turn a completed call into an error.
export function measureReply<T extends Response>(response: T | undefined, durationMs: number, metrics: Metrics, allowPacking: boolean) {
	let bytes = 0, savedBytes = 0;
	try {
		if (response) {
			bytes = Buffer.byteLength(JSON.stringify(response));
			const first = response.content[0];
			const { maxBytes, autoCompact } = metrics.budget;
			if (allowPacking && autoCompact && maxBytes && bytes > maxBytes && !response.isError &&
				!("structuredContent" in response) && response.content.length === 1 && first?.type === "text" && first.text) {
				const text = compactRows(first.text);
				if (text !== first.text) {
					const packed = { ...response, content: [{ ...first, text }] };
					const size = Buffer.byteLength(JSON.stringify(packed));
					if (size < bytes) { savedBytes = bytes-size; bytes = size; response = packed; }
				}
			}
			const over = exceeds(metrics.budget, durationMs, bytes);
			if (metrics.configured && (over.length || savedBytes)) {
				const original = (response as { _meta?: object })._meta;
				response = { ...response, _meta: { ...original, "unity-mcp/budget": { ms: durationMs, bytes, savedBytes, over } } };
			}
		}
	} catch { /* Measurement is best-effort. */ }
	return { response, bytes, savedBytes };
}

export function compareMetrics(state: Metrics, entries: Entry[], completed: number, tool?: string) {
	const baseline = state.baseline;
	const rows = entries.filter(e => e.sequence > (baseline?.through ?? 0) && (!tool || e.tool === tool));
	const partial = completed - (baseline?.through ?? 0) > entries.length;
	const { regressionPct, minSamples } = state.budget;
	const results = [...group(rows)].map(([key, observed]) => {
		const reference = baseline?.tools.get(key);
		const issues = exceeds(state.budget, observed.ms.max, observed.bytes.max);
		const comparable = !!reference && !partial && observed.calls >= minSamples && reference.calls >= minSamples;
		const delta: Record<string, number> = {};
		if (comparable) {
			for (const metric of ["ms", "bytes"] as const) {
				const prior = reference[metric].p95, current = observed[metric].p95;
				delta[metric] = current - prior;
				// Tiny timers and small JSON differences are too noisy to promote.
				if (current - prior >= (metric === "ms" ? 5 : 32) && current > prior * (1 + regressionPct / 100))
					issues.push(metric + "Regression");
			}
		}
		return { tool: key, ...observed, issues, comparable, ...(comparable && { deltaP95: delta }) };
	}).sort((a,b) => b.issues.length-a.issues.length || b.bytes.total-a.bytes.total || b.ms.total-a.ms.total);
	const missing = baseline ? [...baseline.tools.keys()].filter(k => (!tool || k === tool) && !results.some(r => r.tool === k)) : [];
	return { budget: state.budget, baselineThrough: baseline?.through ?? null, partial, matched: rows.length,
		tools: results.slice(0, 10), omitted: Math.max(results.length - 10, 0), missing: missing.slice(0,10), missingCount: missing.length,
		overBudget: results.filter(r => r.issues.some(i=>i==="ms" || i==="bytes")).length,
		regressions: results.filter(r => r.issues.some(i=>i.endsWith("Regression"))).length,
		comparable: results.filter(r=>r.comparable).length };
}

export function captureBaseline(state: Metrics, rows: Entry[], through: number) {
	state.baseline = { through, tools: group(rows) };
	return { baselineThrough: through, sampled: rows.length, tools: state.baseline.tools.size };
}
