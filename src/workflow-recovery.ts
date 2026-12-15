import { createHash } from "node:crypto";
import { resolve, relative } from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import { z } from "zod";
import type { UnityBridge } from "./unity-bridge.js";
import { isTerminalJobState } from "./job-state.js";

type Obj = Record<string, unknown>;
export type RecoveryBridge = Pick<UnityBridge, "connectedEditor" | "editorState" | "scopeReleasedHold" | "scopeProject" | "callTool" | "jobStatus">;
export interface RecoveryHost {
	bridge: RecoveryBridge;
	assertAllowed(tool: string): void;
}
export interface RecoveryStep {
	name: string;
	status: "started" | "completed" | "failed";
	jobId?: string;
}
export interface RecoveryJournal {
	revision: number;
	planHash?: string;
	steps: RecoveryStep[];
	check(): Promise<void>;
	begin(name: string, hash: string): Promise<void>;
	// null is reserved for a locally proven pre-dispatch failure.
	recordDispatch(id: string | null): Promise<void>;
	finish(outcome: "completed" | "failed", evidence: string): Promise<void>;
}

// Only operations with a single bridge job and durable project targets.
// Keep nested dispatch, menu invocation and script execution out of this runner.
const operations: Record<string, string[]> = {
	manage_editor: ["refresh_assets", "get_state", "is_compiling", "get_project_info", "get_authoring_root"],
	manage_asset: ["get_info", "get_dependencies", "import", "copy", "move", "find"],
	manage_input_actions: ["query", "validate", "preview", "apply"],
	manage_scene: ["get_open_scenes"],
	navigation: ["agents", "route"],
	team: ["check", "inspect", "status"],
	edit_script: [""],
	run_tests: ["list", "run"],
};
const step = z.strictObject({
	name: z.string().regex(/^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/),
	tool: z.string().regex(/^[a-z_]{1,80}$/).transform(s => s.replace(/^unity_/, "")),
	params: z.record(z.string(), z.unknown()).default({}),
	expect: z.strictObject({
		path: z.string().regex(/^[\w-]+(?:\.[\w-]+){0,15}$/).max(256),
		equals: z.union([z.string().max(512), z.number(), z.boolean(), z.null()]),
	}).optional(),
});
const parsedSteps = z.array(step).min(1).max(16);
const object = (v: unknown): v is Obj => v !== null && typeof v === "object" && !Array.isArray(v);
const digest = (v: string) => createHash("sha256").update(v).digest("hex");

function canonical(v: unknown, depth = 0): string {
	if (depth > 20) throw new Error("Too many nested fields.");
	if (Array.isArray(v)) return "[" + v.map(item => canonical(item, depth + 1)).join(",") + "]";
	if (!object(v)) return JSON.stringify(v);
	return "{" + Object.keys(v).sort().map(key => JSON.stringify(key) + ":" + canonical(v[key], depth + 1)).join(",") + "}";
}

function resultMatches(value: unknown, expected: z.infer<typeof step>["expect"]) {
	if (object(value) && (value.success === false || value.error || value.passed === false ||
		typeof value.failed === "number" && value.failed > 0)) return false;
	if (!expected) return true;
	for (const part of expected.path.split(".")) {
		if (!value || typeof value !== "object" || !Object.hasOwn(value, part)) return false;
		value = (value as Obj)[part];
	}
	return value === expected.equals;
}

export function sameEditor(bridge: Pick<RecoveryBridge, "connectedEditor" | "scopeReleasedHold" | "scopeProject">, project: string) {
	const current = bridge.connectedEditor;
	return !bridge.scopeReleasedHold && !!bridge.scopeProject && !!current?.projectConfirmedByWelcome && !!current.project &&
		relative(resolve(project), resolve(bridge.scopeProject)) === "" && relative(resolve(project), resolve(current.project)) === "";
}

export async function recoverWorkflow(args: Obj, project: string, host: RecoveryHost, journal: RecoveryJournal, signal?: AbortSignal): Promise<Obj> {
	const { bridge, assertAllowed } = host;
	const failure = (code: string, error: string) => ({ success: false, code, error, revision: journal.revision });
	const parsed = parsedSteps.safeParse(args.steps);
	if (!parsed.success || !new Set(["preview", "run", "resume"]).has(String(args.action)) ||
		Object.keys(args).some(key => !["action","workflow","revision","token","steps","planHash","waitMs"].includes(key)))
		return failure("INVALID_ARGS", "Use 1–16 distinct named steps with tool, params and optional expect {path, equals}.");
	const steps = parsed.data;
	const names = new Set<string>();
	for (const { name, tool, params } of steps) {
		const action = params.action === undefined ? "" : params.action;
		if (tool === "run_tests" && action === "run" && (params.mode !== "edit" || params.wait !== false))
			return failure("INVALID_ARGS", "Use mode edit and wait false. The runner follows the resulting test run.");
		if (names.has(name) || !Object.hasOwn(operations, tool) || typeof action !== "string" ||
			!operations[tool].includes(action) || ["detach", "teamToken", "async", "jobId"].some(k => Object.hasOwn(params, k)))
			return failure("INVALID_ARGS", "Duplicate step or unsupported workflow operation. Check the recovery guide.");
		names.add(name);
		try { assertAllowed("unity_" + tool); assertAllowed("unity_job"); }
		catch { return failure("TOOL_DISABLED", "A planned tool or job status is disabled."); }
	}
	let plan: string;
	try { plan = canonical([resolve(project), args.workflow, steps]); }
	catch { return failure("INVALID_ARGS", "Plan nesting exceeds 20 levels."); }
	if (/"(?:teamToken|token|password|authorization|secret)":/i.test(plan)) return failure("INVALID_ARGS", "Do not include credentials in a detached plan.");
	if (Buffer.byteLength(plan) > 65536) return failure("INVALID_ARGS", "The workflow plan exceeds 64 KiB.");
	const planHash = digest(plan);
	if (args.action === "preview") return { success: true, planHash, revision: journal.revision,
		steps: steps.map(s => ({ name: s.name, tool: s.tool, action: s.params.action, assertion: !!s.expect })) };
	if (args.planHash !== planHash || (journal.planHash && journal.planHash !== planHash))
		return failure("STALE_PLAN", "Use the identical reviewed steps, workflow and project.");
	if ((!journal.planHash && journal.steps.length) || journal.steps.length > steps.length ||
		journal.steps.some((s, i) => s.name !== steps[i].name))
		return failure("WORKFLOW_CONFLICT", "Use a dedicated workflow with a matching step history.");
	const wait = args.waitMs ?? 10000;
	if (typeof wait !== "number" || !Number.isInteger(wait) || wait < 0 || wait > 120000)
		return failure("INVALID_ARGS", "Use waitMs from 0 to 120000.");
	const end = Date.now() + wait;
	const receipts: Obj[] = [];
	const pause = (name: string, reason: string, unknown = false) => ({
		...failure(unknown ? "WORKFLOW_UNCONFIRMED" : "WORKFLOW_PENDING", reason),
		step: name, planHash, receipts, next: unknown ? "Inspect the outcome independently, then resolve this step." :
			"Resume with the same plan, token and returned revision. Do not submit the step separately.",
	});
	// Aborting a status read does not cancel the detached job. Race against
	// the budget as transports can take additional time to observe abort.
	async function readStatus(get: (signal: AbortSignal) => Promise<unknown>) {
		const left = end - Date.now();
		if (left <= 0) return;
		const controller = new AbortController();
		let stop!: () => void;
		const timeout = new Promise<undefined>(done => { stop = () => { controller.abort(); done(undefined); }; });
		const timer = setTimeout(stop, left);
		signal?.addEventListener("abort", stop, { once: true });
		try { return await Promise.race([timeout, get(controller.signal)]); }
		finally { clearTimeout(timer); signal?.removeEventListener("abort", stop); }
	}
	const nap = async () => {
		const ms = end - Date.now();
		if (ms <= 0) return false;
		await sleep(Math.min(250, ms), undefined, { signal });
		return true;
	};
	await journal.check();
	for (const [i, s] of steps.entries()) {
		const prior = journal.steps[i];
		if (prior?.status === "completed") { receipts.push({ name: s.name, reused: true }); continue; }
		if (prior?.status === "failed") return failure("STEP_FAILED", "A previous step failed: " + s.name);
		if (prior && !prior.jobId) return pause(s.name, "No confirmed dispatch receipt. The step may have executed.", true);
		let id = prior?.jobId;
		if (!id) {
			if (i > 0 && Date.now() >= end) return pause(s.name, "Budget exhausted before the next dispatch.");
			while (!sameEditor(bridge, project) || bridge.editorState !== "ready") {
				if (bridge.scopeReleasedHold || (bridge.connectedEditor && !sameEditor(bridge, project)) || !await nap())
					return pause(s.name, "Waiting for a confirmed, ready Editor for this project.");
			}
			await journal.begin(s.name, planHash);
			let ready: boolean;
			try {
				await journal.check();
				signal?.throwIfAborted();
				ready = sameEditor(bridge, project) && bridge.editorState === "ready";
			} catch (error) {
				await journal.recordDispatch(null);
				throw error;
			}
			if (!ready) {
				await journal.recordDispatch(null);
				return pause(s.name, "Editor changed before dispatch. No call was sent.");
			}
			// From this point even a thrown error may hide accepted Editor work.
			let response: unknown;
			try {
				response = await bridge.callTool(s.tool, s.params, { detach: true, settleRetryMs: 0, dialogRetryMs: 0, signal });
			} catch { return pause(s.name, "Dispatch receipt missing. Check Editor state before resolving.", true); }
			if (!object(response) || typeof response.jobId !== "string" || !/^[\w.-]{1,128}$/.test(response.jobId))
				return pause(s.name, "The Editor did not confirm a job identifier.", true);
			id = response.jobId;
			await journal.recordDispatch(id);
		}
		for (;;) {
			signal?.throwIfAborted();
			let answer: unknown;
			if (sameEditor(bridge, project)) {
				try { answer = await readStatus(stop => bridge.jobStatus(id!, { signal: stop, reconnectWaitMs: 0 })); }
				catch (e) {
					if ((e as {code?: string})?.code === "JOB_NOT_FOUND") return pause(s.name, "Editor no longer has the job receipt.", true);
				}
			}
			if (object(answer) && sameEditor(bridge, project)) {
				if (answer.code === "JOB_NOT_FOUND" || answer.jobId !== id || answer.tool !== s.tool ||
					answer.state === "unknown" || answer.state === "interrupted")
					return pause(s.name, "Job is missing, interrupted or mismatched.", true);
				if (answer.terminal === true || (answer.terminal === undefined && isTerminalJobState(answer.state))) {
					if (!["completed", "failed", "canceled"].includes(String(answer.state)) ||
						(answer.state === "completed" && !Object.hasOwn(answer, "result")))
						return pause(s.name, "Incomplete terminal receipt.", true);
					let result = answer.result;
					const tests = s.tool === "run_tests" && s.params.action === "run";
					if (tests && answer.state === "completed" && object(result) &&
						["queued", "running", "timeout"].includes(String(result.status))) {
						const runId = result.runId;
						if (typeof runId !== "string" || !runId) return pause(s.name, "Missing test run receipt.", true);
						while (Date.now() < end) {
							if (sameEditor(bridge, project)) {
								const state: unknown = await readStatus((stop): Promise<unknown> => bridge.callTool("run_tests", { action: "status", runId },
									{ settleRetryMs: 0, dialogRetryMs: 0, signal: stop })).catch(() => undefined);
								if (state !== undefined) {
									if (!object(state) || state.runId !== runId || !sameEditor(bridge, project))
										return pause(s.name, "Test run could not be verified.", true);
									result = state;
									if (!["queued", "running", "timeout"].includes(String(state.status))) break;
								}
							}
							if (!await nap()) break;
						}
						if (object(result) && ["queued", "running", "timeout"].includes(String(result.status)))
							return pause(s.name, "Waiting for the original test run.");
					}
					const summary = object(result) && object(result.summary) ? result.summary : undefined;
					const passed = !tests || (object(result) && result.status === "completed" && summary &&
						typeof summary.total === "number" && summary.total > 0 && summary.passed === summary.total && summary.failed === 0);
					const ok = !!passed && answer.state === "completed" && !answer.error && resultMatches(result, s.expect);
					const evidence = { jobId: id, tool: s.tool, state: answer.state, resultHash: digest(JSON.stringify(result ?? null)),
						verified: ok, reloaded: answer.resumedAfterDomainReload === true };
					await journal.finish(ok ? "completed" : "failed", JSON.stringify(evidence));
					receipts.push({ name: s.name, ...evidence });
					if (!ok) return { ...failure("STEP_FAILED", "Job or expectation failed: " + s.name), receipts };
					break;
				}
			}
			if (!await nap()) return pause(s.name, "Waiting for the original job on this project.");
		}
	}
	return { success: true, revision: journal.revision, planHash, receipts };
}
