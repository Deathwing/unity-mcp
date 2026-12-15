import * as fs from "node:fs/promises";
import * as path from "node:path";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { artifactsDirectory } from "./player-journey-visual.js";
import { isObject, toolSchema, type Obj } from "./player-scenario.js";
import { canonicalMemoryProject, readMemoryFile } from "./project-memory-index.js";
import { labError, labOptions, labVerdict, runPlaytestLab } from "./playtest-lab.js";
import { identifier, revision } from "./playtest-lab-player.js";
import { performanceRegression } from "./performance-regression.js";
import { runSemanticDiff } from "./semantic-diff.js";
import { createWorkflowContext, type WorkflowContext } from "./workflow-context.js";

const file = z.string().min(1).max(512);
const digest = z.string().regex(/^[0-9a-f]{64}$/);
const perfBuild = z.strictObject({ build: identifier, revision: revision.optional(), scenario: z.string().min(1).max(160).optional(),
	captures: z.array(file).min(1).max(8) });
const perfMetric = z.enum(["medianMs", "p95Ms", "p99Ms", "meanMs", "gpuP95Ms", "gcBytesPerFrame", "drawCallsPerFrame", "peakMemoryBytes"]);
const schema = z.strictObject({
	builds: z.array(identifier).min(2).max(128).optional(),
	test: z.strictObject(labOptions).optional(),
	evidencePaths: z.array(file).min(2).max(128).optional(),
	performance: z.array(perfBuild).min(2).max(32).optional(),
	budgets: z.array(z.strictObject({ metric: perfMetric, max: z.number().nonnegative().optional(),
		maxIncrease: z.number().nonnegative().optional(), maxIncreasePct: z.number().nonnegative().optional() })
		.refine(b => b.max !== undefined || b.maxIncrease !== undefined || b.maxIncreasePct !== undefined)).min(1).max(16).optional(),
	maxBuilds: z.int().min(2).max(128).optional(), semanticDiff: z.boolean().optional(),
	timeoutMs: z.int().min(100).max(3_600_000).optional(),
});
export const BISECT_TOOL: Tool = {
	name: "unity_bisect", description: "Locate the first failing archived build from ordered playtests, saved lab evidence or repeated CPU captures. Returns the measured interval and optional Git semantic changes.",
	inputSchema: toolSchema(schema),
};
type State = "pass" | "fail" | "inconclusive";
type Sample = { build: string; verdict: State; revision?: string; archiveSha256?: string; evidencePath?: string; detail?: unknown };
const summary = z.object({
	format: z.literal("unity-mcp.playtest-lab.v1"), build: identifier, sha256: digest, archiveSha256: digest.optional(), revision: revision.optional(), contract: digest,
	seed: z.int().min(0).max(2147483147), requested: z.int().min(1).max(500),
	trials: z.array(z.object({ seed: z.int(), verdict: z.enum(["pass", "fail", "inconclusive"]),
		reportPath: file, signature: digest.optional() })).max(500),
	verdict: z.enum(["pass", "fail", "mixed", "inconclusive"]),
});
async function loadSummary(root: string, evidencePath: string, signal: AbortSignal) {
	const bytes = await readMemoryFile(root, evidencePath, 512 * 1024, signal);
	const s = summary.parse(JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/, "")));
	if (s.trials.length > s.requested || s.trials.some((t, i) => t.seed !== s.seed + i || (t.verdict === "fail" && !t.signature)) ||
		s.verdict !== labVerdict(s.trials, s.requested)) throw new Error("Recorded trials are inconsistent with the lab summary.");
	return s;
}

// Probe endpoints and halve the surviving interval. An unavailable midpoint stays unknown.
// Other unvisited candidates in the interval may still narrow it from either side.
export async function bisectBuilds(names: string[], probe: (i: number) => Promise<Sample>, budget: number,
	recorded: boolean, signal: AbortSignal) {
	const rows = new Map<number, Sample>();
	const get = async (index: number) => {
		signal.throwIfAborted();
		const measured = await probe(index);
		rows.set(index, measured);
		return measured.verdict;
	};
	try {
		if (recorded) {
			for (let i = 0; i < Math.min(budget, names.length); i++) await get(i);
		} else {
			const first = await get(0);
			if (first !== "fail") {
				const last = await get(names.length - 1);
				if (last !== "pass") {
					let lo = first === "pass" ? 0 : -1;
					let hi = last === "fail" ? names.length - 1 : names.length;
					while (rows.size < budget) {
						const mid = (lo + hi) / 2;
						let next = -1;
						for (let i = lo + 1; i < hi; i++)
							if (!rows.has(i) && (next < 0 || Math.abs(i - mid) < Math.abs(next - mid))) next = i;
						if (next < 0) break;
						const verdict = await get(next);
						if (verdict === "pass") lo = next;
						if (verdict === "fail") hi = next;
					}
				}
			}
		}
	} catch (error) {
		if (!signal.aborted || !rows.size) throw error;
		// Preserve completed probes, including their evidence paths, on interruption.
	}
	const ordered = [...rows.entries()].sort(([a], [b]) => a - b);
	const failIndex = ordered.find(([, row]) => row.verdict === "fail")?.[0];
	const passes = ordered.filter(([i, row]) => row.verdict === "pass" && (failIndex === undefined || i < failIndex));
	const passingIndex = passes.at(-1)?.[0];
	const pending = names.map((build, index) => ({ index, build, verdict: rows.get(index)?.verdict ?? "untested" }))
		.filter(r => (failIndex === undefined || r.index < failIndex) &&
			(recorded || r.index > (passingIndex ?? -1)) && (r.verdict === "untested" || r.verdict === "inconclusive"));
	const exact = failIndex !== undefined && !pending.length;
	const at = (i: number | undefined) => i === undefined ? null : { index: i, ...rows.get(i)! };
	const outcome = exact ? "first_failure" : failIndex !== undefined ? "bounded_failure" :
		ordered.length === names.length && ordered.every(([, r]) => r.verdict === "pass") ? "all_passed" :
		!recorded && rows.get(names.length - 1)?.verdict === "pass" ? "no_failing_endpoint" : "inconclusive";
	return { outcome, firstFailingBuild: exact ? at(failIndex) : null, firstObservedFailure: at(failIndex),
		lastObservedPass: at(passingIndex), unresolved: pending, nonMonotonic: failIndex !== undefined &&
			ordered.some(([i, row]) => i > failIndex && row.verdict === "pass"),
		assumption: recorded ? "Ordered evidence, no skipped-build inference." : "One persistent pass-to-fail transition in the supplied build order.",
		probes: [...rows].map(([index, row]) => ({ index, ...row })), untestedCount: names.length - rows.size };
}
const deps = { lab: runPlaytestLab, diff: runSemanticDiff, perf: performanceRegression };
export async function runBisect(args: Obj, project: string, signal?: AbortSignal, context: WorkflowContext = createWorkflowContext(),
	dependencies = deps): Promise<Obj> {
	let active = signal;
	try {
		const input = schema.parse(args);
		if ([input.builds, input.evidencePaths, input.performance].filter(Boolean).length !== 1 ||
			Boolean(input.test) !== Boolean(input.builds) || (input.budgets && !input.performance))
			throw new Error("Supply builds with test, evidencePaths, or performance with optional budgets.");
		const timeout = input.timeoutMs ?? 300000;
		const timer = AbortSignal.timeout(timeout), until = Date.now() + timeout;
		const cancel = signal ? AbortSignal.any([signal, timer]) : timer;
		active = cancel;
		const root = await canonicalMemoryProject(project);
		let names: string[], probe: (i: number) => Promise<Sample>;
		let expectedContract: string | undefined;
		const sample = (s: z.infer<typeof summary>, evidencePath: string): Sample => {
			expectedContract ??= s.contract;
			const matches = s.contract === expectedContract;
			return { build: s.build, revision: s.revision, archiveSha256: s.archiveSha256, evidencePath, verdict:
				matches && (s.verdict === "pass" || s.verdict === "fail") ? s.verdict : "inconclusive",
				detail: matches ? { trials: s.trials.length, trialVerdict: s.verdict } : "Test contract differs from the baseline." };
		};
		if (input.builds && input.test) {
			context.assertAllowed("unity_playtest_lab");
			const plan = input.test;
			names = input.builds;
			probe = async i => {
				const report = await dependencies.lab({ ...plan, build: names[i], trials: plan.trials ?? 2,
					timeoutMs: Math.max(100, Math.min(plan.timeoutMs ?? 120000, until - Date.now())) }, root, cancel, context);
				if (typeof report.evidencePath === "string") {
					const s = await loadSummary(root, report.evidencePath, cancel);
					if (s.build !== names[i]) throw new Error("Lab report does not match the selected build.");
					return sample(s, report.evidencePath);
				}
				return { build: names[i], verdict: "inconclusive", detail: { code: report.code, error: report.error } };
			};
		} else if (input.evidencePaths) {
			// Inspect every supplied summary, including its contract. Never launch, follow its paths, or replay its actions.
			const samples = [];
			for (const f of input.evidencePaths) samples.push(sample(await loadSummary(root, f, cancel), f));
			names = samples.map(s => s.build);
			const all: Sample[] = samples;
			probe = async i => all[i];
		} else {
			context.assertAllowed("unity_performance_regression");
			const builds = input.performance!;
			names = builds.map(b => b.build);
			const baseline = builds[0];
			if (builds.some(b => b.captures.length !== baseline.captures.length) ||
				new Set(builds.flatMap(b => b.captures)).size !== builds.length * baseline.captures.length)
				throw new Error("Supply the same number of distinct, ordered capture paths for each build.");
			probe = async i => {
				const b = builds[i];
				const checks: Obj[] = [];
				for (const [j, capture] of b.captures.entries()) {
					cancel.throwIfAborted();
					const result = await dependencies.perf({ captures: [{ path: baseline.captures[j], scenario: baseline.scenario }, { path: capture, scenario: b.scenario }],
						budgets: input.budgets, top: 3 }, root, cancel);
					const row = Array.isArray(result.results) && result.results[1];
					checks.push(isObject(row) ? row : { status: "unavailable", code: result.code, error: result.error });
				}
				const verdict = checks.every(r => r.status === "pass") ? "pass" : checks.every(r => r.status === "fail") ? "fail" : "inconclusive";
				return { build: b.build, revision: b.revision, verdict, detail: checks };
			};
		}
		if (new Set(names).size !== names.length) throw new Error("Every ordered build needs a distinct name.");
		const result = await bisectBuilds(names, probe, Math.min(names.length, input.maxBuilds ?? names.length), !input.builds, cancel);
		const base = result.lastObservedPass?.revision, target = result.firstObservedFailure?.revision;
		let semanticDiff: unknown;
		if (!cancel.aborted && input.semanticDiff !== false && base && target && base !== target) {
			try {
				context.assertAllowed("unity_semantic_diff");
				semanticDiff = await dependencies.diff({ base, target, maxFiles: 6, maxChanges: 24 }, root, cancel);
			} catch (error) { semanticDiff = labError(error, cancel); }
		}
		const completion = cancel.aborted ? labError(undefined, cancel) : { success: true };
		const dir = await artifactsDirectory(root);
		const file = path.join(dir, "bisect.json");
		await fs.writeFile(file, JSON.stringify({ ...result, semanticDiff, ...completion }), { flag: "wx", mode: 0o600 });
		return { ...result, probes: result.probes.map(({ detail, ...s }) => s),
			evidencePath: path.relative(root, file).split(path.sep).join("/"), semanticDiff, ...completion };
	} catch (error) { return labError(error, active); }
}
