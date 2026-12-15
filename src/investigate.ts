import * as fs from "node:fs/promises";
import * as path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { readReplayFile } from "./player-journey.js";
import {
	asFailure, compact, isObject, playerIdentity, remaining, runOptions, runScenario,
	scenarioSchema, toolSchema, writeReplay, type Obj, type Scenario,
} from "./player-scenario.js";

const argsSchema = z.strictObject({
	...playerIdentity, ...runOptions,
	scenario: z.unknown().optional().describe("Inline unity_gameplay_scenario plan. End with a read assertion on the expected outcome."),
	scenarioPath: z.string().min(1).optional(),
	report: z.string().max(2000).optional(),
	allowedActions: z.array(z.string().min(1)).max(32).optional(),
	reset: z.strictObject({ command: z.string().trim().min(1).max(160), params: z.record(z.string(), z.unknown()).optional() })
		.optional().describe("Approved project reset run before each attempt, including the first. Supply a deterministic seed in params if supported."),
	maxAttempts: z.int().min(1).max(16).optional().describe("Total run budget. More than one requires reset. Confirms the same failure before reduction."),
});
export const INVESTIGATE_TOOL: Tool = {
	name: "unity_investigate",
	description: "Reproduce a gameplay assertion failure, save a regression replay and isolate a shorter failing sequence. Supply a scenario or scenarioPath. Replay only on disposable profiles. Returns first divergence, player evidence and C# source leads.",
	inputSchema: toolSchema(argsSchema),
};

function signature(failure: Obj) {
	if (failure.code !== "SCENARIO_DIVERGED" || !isObject(failure.firstFailure)) return;
	const step = failure.firstFailure;
	if (isObject(step.symptom)) return step.symptom;
	if (!Array.isArray(step.difference) || !step.difference.length) return;
	const first = step.difference[0];
	if (!isObject(first)) return;
	const field = typeof first.path === "string" ? first.path : isObject(first.expected) ? first.expected.path : undefined;
	if (typeof field !== "string") return;
	// Compare the assertion and symptom, not elapsed time, tick, or incidental log content.
	return { path: field, missing: first.missing === true, expected: first.expected,
		observed: first.observed, recorded: first.recorded === true };
}
async function sourceLeads(failure: Obj, project: string) {
	const evidence = isObject(failure.evidence) && failure.evidence.player;
	const logs = isObject(evidence) && evidence.logs;
	const entries = isObject(logs) && Array.isArray(logs.logs) ? logs.logs : [];
	const root = await fs.realpath(project);
	const locations = new Map<string, Obj>();
	for (const entry of entries.filter(isObject)) {
		if (!["Error", "Exception", "Assert"].includes(String(entry.type))) continue;
		const stack = String(entry.stackTrace ?? "").replaceAll("\\", "/");
		for (const match of stack.matchAll(/\(at (?:[^()\n]*?\/)?(Assets\/[^():\n]+\.cs):(\d+)\)/g)) {
			const [, file, number] = match;
			const absolute = await fs.realpath(path.resolve(root, file)).catch(() => undefined);
			if (!absolute || !absolute.startsWith(root + path.sep) || !path.relative(root, absolute).startsWith("Assets" + path.sep)) continue;
			const line = Number(number);
			if (!Number.isSafeInteger(line) || line < 1) continue;
			locations.set(file + ":" + line, { file, line, type: entry.type, message: compact(entry.message, 240) });
			if (locations.size >= 8) break;
		}
		if (locations.size >= 8) break;
	}
	return [...locations.values()];
}

type Run = (input: Obj, project: string, multi: boolean, signal?: AbortSignal) => Promise<Obj>;
type Item = { step: Scenario["steps"][number]; original: number };
const trial: Run = (input, project, multi, signal) => runScenario(input, project, multi, signal, undefined, true);
export async function investigate(args: Obj, project: string, signal?: AbortSignal, run: Run = trial): Promise<Obj> {
	const trials: Obj[] = [];
	const report: Obj = { trials };
	try {
		const input = argsSchema.parse(args);
		const until = Date.now() + (input.timeoutMs ?? 90000);
		if ((input.scenario === undefined) === (input.scenarioPath === undefined)) throw new Error("Provide either scenario or scenarioPath.");
		const scenario = scenarioSchema.parse(input.scenario ?? await readReplayFile(project, input.scenarioPath));
		const budget = input.maxAttempts ?? (input.reset ? 6 : 1);
		if (budget > 1 && !input.reset) throw new Error("Repeated trials require an explicit reset command.");
		if (input.reset && scenario.steps.some(step => step.command === input.reset!.command) &&
			!input.allowedActions?.includes(input.reset.command))
			throw new Error("A reset command inside the scenario also needs explicit allowedActions approval.");
		if (input.reset && (input.reset.command.startsWith("player_") || scenario.steps.length >= 64))
			throw new Error("Use a custom reset command and leave one step for it.");
		if (!scenario.steps.some(s => s.expect || s.recorded)) throw new Error("Include an assertion or a previously recorded value to investigate.");
		const controls = input.reset ? [{ name: "Restore test state", ...input.reset }] : [];
		const allowedActions = [...new Set([...(input.allowedActions ?? []), ...controls.map(s => s.command)])];
		if (allowedActions.length > 32) throw new Error("Limit allowedActions to 32 commands including the reset.");
		const compose = (items: Item[]) => ({ name: scenario.name, steps: [...controls, ...items.map(item => item.step)] });
		const runOne = async (items: Item[]) => {
			const timeoutMs = remaining(until, signal);
			if (timeoutMs < 100) throw new Error("Investigation time budget exhausted.");
			const result = await run({
				pid: input.pid, processStartedAt: input.processStartedAt, discoveryDirectories: input.discoveryDirectories,
				allowedActions,
				scenario: compose(items), timeoutMs,
			}, project, false, signal);
			const failure = isObject(result.firstFailure) ? result.firstFailure : undefined;
			const index = Number(failure?.index) - controls.length;
			const failureAt = items[index]?.original;
			trials.push({ steps: items.map(x => x.original), success: result.success, code: result.code,
				failureAt, replayPath: result.replayPath });
			return { result, failureAt, symptom: signature(result) };
		};
		const all = scenario.steps.map((step, original) => ({ step, original }));
		Object.assign(report, { scenario: scenario.name, report: input.report, resetCommand: input.reset?.command });
		const initial = await runOne(all);
		const first = initial.result;
		if (first.success) return { ...report, success: true, outcome: "not_reproduced", regressionPath: first.replayPath };
		if (!initial.symptom || initial.failureAt === undefined || !first.replayPath)
			return { ...report, ...first, outcome: "inconclusive" };
		const leads = await sourceLeads(first, project);
		Object.assign(report, { firstFailure: first.firstFailure, evidence: first.evidence, sourceLeads: leads,
			...(leads.length && { suggestedBreakpoints: leads.map(({ file, line }) => ({ file, line })) }),
			originalPath: first.replayPath, regressionPath: first.replayPath });
		const index = initial.failureAt;
		const failed = all[index];
		let best = all.slice(0, index);
		const dir = path.dirname(String(first.replayPath));
		const save = async () => {
			report.regressionPath = await writeReplay(dir, "regression-" + trials.length, compose([...best, failed]));
			report.retainedSteps = [...best, failed].map(x => x.original);
		};
		await save();
		const equivalent = (trial: typeof initial) => trial.failureAt === index &&
			isDeepStrictEqual(trial.symptom, initial.symptom);
		const interrupted = (trial: typeof initial) => !trial.result.success && !trial.symptom;
		const inconclusive = (trial: typeof initial) => ({ ...report, success: false, outcome: "inconclusive",
			code: trial.result.code, error: trial.result.error, interruption: trial.result.firstFailure });
		if (budget === 1) return { ...report, success: true, outcome: "observed", confirmed: false };
		const confirmation = await runOne([...best, failed]);
		if (interrupted(confirmation)) return inconclusive(confirmation);
		if (!equivalent(confirmation)) return { ...report, success: true, outcome: "inconsistent", confirmed: false };
		// Delta debugging over the prefix. Keep the failed step fixed and require the
		// same assertion, symptom and original step index after each independent reset.
		let chunks = 2;
		let exhausted = false;
		while (best.length && trials.length < budget) {
			const span = Math.ceil(best.length / chunks);
			let reduced = false;
			for (let start = 0; start < best.length; start += span) {
				if (trials.length >= budget || until - Date.now() < 150) { exhausted = true; break; }
				const candidate = best.slice(0, start).concat(best.slice(start + span));
				const trial = await runOne([...candidate, failed]);
				if (interrupted(trial)) return inconclusive(trial);
				if (!equivalent(trial)) continue;
				best = candidate;
				report.reducedEvidence = trial.result.evidence;
				await save();
				chunks = Math.max(2, chunks - 1);
				reduced = true;
				break;
			}
			if (exhausted || (!reduced && span === 1)) break;
			if (!reduced) chunks = Math.min(best.length, chunks * 2);
		}
		return { ...report, success: true, outcome: "reproduced", confirmed: true, removedSteps: all.length - best.length - 1,
			budgetReached: exhausted || trials.length >= budget };
	} catch (e) { return { ...report, ...asFailure(e), outcome: "inconclusive" }; }
}
