import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { canonicalMemoryProject, readMemoryFile, sha256 } from "./project-memory-index.js";
import { artifactsDirectory } from "./player-journey-visual.js";
import { asFailure, assertionDigest, compact, failureTarget, isObject, remaining, runScenario, ScenarioError, scenarioSchema, toolSchema, type Obj, type Scenario } from "./player-scenario.js";
import { createWorkflowContext, type WorkflowContext } from "./workflow-context.js";
import { identifier, launchPlayer, makeLaunchSpec, outstandingLabPlayers, readyPlayer, resolveLabBuild, type LabBuild, type OwnedPlayer } from "./playtest-lab-player.js";
import { startFailureClip } from "./playtest-lab-video.js";

export const labOptions = {
	scenarioPath: z.string().min(1).max(512),
	inspectOnFailure: failureTarget.optional(),
	roles: z.array(identifier).min(1).max(8).optional(),
	trials: z.int().min(1).max(500).optional(),
	seed: z.int().min(0).max(2147483147).optional(),
	scene: z.string().min(1).max(256).optional(), checkpoint: z.string().min(1).max(160).optional(),
	allowedActions: z.array(z.string().min(1).max(160)).max(32).optional(),
	failureVideo: z.boolean().optional(), timeoutMs: z.int().min(100).max(3_600_000).optional(),
};
const schema = z.strictObject({
	build: identifier, ...labOptions, scenarioPath: labOptions.scenarioPath.optional(),
	fingerprintOnly: z.boolean().optional().describe("Hash the configured archive without launching. Otherwise supply scenarioPath."),
});
type Input = z.infer<typeof schema>;
export const PLAYTEST_LAB_TOOL: Tool = {
	name: "unity_playtest_lab",
	description: "Launch configured development builds in fresh role profiles, run seeded scenarios and retain per-trial evidence and failure clips. Requires ProjectSettings/UnityMCPPlaytestLab.json.",
	inputSchema: toolSchema(schema),
};
const dependencies = { build: resolveLabBuild, launch: launchPlayer, ready: readyPlayer, scenario: runScenario };
type Dependencies = typeof dependencies;
type Verdict = "pass" | "fail" | "inconclusive";
export type LabTrial = { seed: number; verdict: Verdict; signature?: string; reportPath: string };
export function labVerdict(trials: readonly Pick<LabTrial, "verdict" | "signature">[], requested: number) {
	if (trials.length !== requested || trials.some(t => t.verdict === "inconclusive")) return "inconclusive";
	if (trials.every(t => t.verdict === "pass")) return "pass";
	if (trials.every(t => t.verdict === "fail" && t.signature === trials[0].signature)) return "fail";
	return "mixed";
}

function failureFingerprint(result: Obj) {
	if (result.code !== "SCENARIO_DIVERGED" || !isObject(result.firstFailure)) return;
	const { index, command, difference, roles } = result.firstFailure;
	const checks = result.firstFailure.assertionDigest ??
		(Array.isArray(difference) && difference.length ? assertionDigest(difference.filter(isObject)) : undefined);
	if (!checks) return;
	return sha256(JSON.stringify({ index, command, roles, checks }));
}
export function labError(error: unknown, signal?: AbortSignal): Obj {
	if (signal?.aborted) return { success: false, code: signal.reason?.name === "TimeoutError" ? "TIMEOUT" : "CANCELED",
		error: "Request stopped before completion." };
	return { ...asFailure(error), ...(error instanceof Error && "code" in error && typeof error.code === "string" && { code: error.code }) };
}
function rel(root: string, file: string) { return path.relative(root, file).split(path.sep).join("/"); }
async function writeReport(file: string, data: unknown) {
	await fs.writeFile(file, JSON.stringify(data), { flag: "wx", mode: 0o600 });
}

async function trial(input: Input, roles: string[], scenario: Scenario, build: LabBuild, seed: number, root: string,
	dir: string, deadline: number, signal: AbortSignal, deps: Dependencies) {
	const members: { child: OwnedPlayer; spec: Awaited<ReturnType<typeof makeLaunchSpec>> }[] = [];
	const group = randomUUID();
	let clip: ReturnType<typeof startFailureClip> | undefined;
	let result: Obj = {};
	let video: unknown;
	const stopped: Record<string, boolean> = {};
	try {
		for (const role of roles) {
			const spec = await makeLaunchSpec(dir, role, seed, group);
			remaining(deadline, signal);
			members.push({ spec, child: deps.launch(build, spec) });
		}
		// All players start first, so a host waiting for a client can finish starting up.
		const peers = [];
		const readyUntil = Math.min(deadline, Date.now() + 60_000);
		for (const { child, spec } of members) peers.push(await deps.ready(child, spec, root, readyUntil, signal));
		const needsFrames = input.failureVideo !== false || scenario.steps.some(step => step.capture || /^player_(?:input|ui_)/.test(step.command));
		if (needsFrames) {
			const windows = await Promise.allSettled(members.map(({ child }) => child.showWithoutFocus?.(deadline, signal)));
			for (const w of windows) if (w.status === "rejected") throw w.reason;
		}
		if (build.resetCommand) {
			const reset = build.resetCommand;
			if (peers.some(({ peer }) => peer.commands.get(reset)?.builtin !== false))
				throw new ScenarioError("RESET_UNAVAILABLE", "Every player must advertise the configured project reset command.");
			const replies = await Promise.allSettled(peers.map(({ peer }, index) => peer.call(reset, {
				seed, role: roles[index], group, profile: members[index].spec.profile, scene: input.scene, checkpoint: input.checkpoint,
			}, deadline)));
			for (const reply of replies) {
				if (reply.status === "rejected") throw reply.reason;
				if (!isObject(reply.value) || reply.value.ready !== true)
					throw new ScenarioError("RESET_INCOMPLETE", "The project reset command must acknowledge ready:true.");
			}
		}
		if (input.failureVideo !== false) clip = startFailureClip(peers[0].peer.call, dir, deadline, signal);
		const players = Object.fromEntries(peers.map(({ binding }, i) => [roles[i], binding]));
		const timeoutMs = Math.min(900000, remaining(deadline, signal));
		if (timeoutMs < 100) throw new ScenarioError("TIMEOUT", "Scenario time budget exhausted.");
		result = await deps.scenario({ ...(roles.length === 1 ? peers[0].binding : { players }),
			scenario: structuredClone(scenario), discoveryDirectories: members.map(m => m.spec.temporary),
			allowedActions: input.allowedActions, inspectOnFailure: input.inspectOnFailure, timeoutMs }, root, roles.length > 1, signal);
	} catch (error) {
		result = labError(error, signal);
	} finally {
		try { video = await clip?.(result.success !== true); }
		catch (error) { video = { error: String((error as Error).message) }; }
		await Promise.all(members.map(async ({ child, spec }) => { stopped[spec.role] = await child.stop().catch(() => false); }));
	}
	const clean = Object.values(stopped).every(Boolean);
	const signature = failureFingerprint(result);
	const verdict: Verdict = clean && !signal.aborted ? result.success === true ? "pass" : signature ? "fail" : "inconclusive" : "inconclusive";
	const reportPath = path.join(dir, "trial.json");
	await writeReport(reportPath, { seed, group, verdict, result, video, stopped, roles: members.map(({ child, spec }) =>
		({ role: spec.role, pid: child.pid, profile: spec.profile, log: spec.log })) });
	return { seed, verdict, signature, reportPath: rel(root, reportPath), ...(typeof result.code === "string" && { code: result.code }),
		...(!clean && { code: "CLEANUP_INCOMPLETE", stopped }), ...(isObject(result.firstFailure) && { firstFailure: compact(result.firstFailure, 1024) }) };
}

let occupied = false;
export async function runPlaytestLab(args: Obj, project: string, signal?: AbortSignal,
	context: WorkflowContext = createWorkflowContext(), deps: Dependencies = dependencies): Promise<Obj> {
	let ownsSlot = false;
	let running = signal;
	const trials: LabTrial[] = [];
	try {
		const input = schema.parse(args);
		const roles = input.roles ?? ["player"];
		if (new Set(roles).size !== roles.length || (roles.length === 1 && roles[0] !== "player"))
			throw new Error("Use player for a solo run or distinct role names for multiple players.");
		context.assertAllowed("unity_player_command");
		context.assertAllowed(roles.length > 1 ? "unity_multiplayer_scenario" : "unity_gameplay_scenario");
		const timeout = input.timeoutMs ?? 120000;
		const deadline = Date.now() + timeout;
		const timer = AbortSignal.timeout(timeout);
		running = signal ? AbortSignal.any([signal, timer]) : timer;
		running.throwIfAborted();
		if (occupied) throw new ScenarioError("LAB_BUSY", "A playtest lab already owns players on this server.");
		const outstanding = outstandingLabPlayers();
		if (outstanding.length) throw new ScenarioError("CLEANUP_INCOMPLETE", "A previous trial still owns running players.", { pids: outstanding });
		occupied = ownsSlot = true;
		const root = await canonicalMemoryProject(project);
		if (input.fingerprintOnly) {
			const build = await deps.build(root, input.build, running);
			return { success: true, launched: false, build: input.build, sha256: build.sha256, archiveSha256: build.archiveSha256 };
		}
		if (!input.scenarioPath) throw new Error("Provide a project-relative scenarioPath for a trial.");
		const bytes = await readMemoryFile(root, input.scenarioPath, 65536, running);
		const scenario = scenarioSchema.parse(JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/, "")));
		const build = await deps.build(root, input.build, running);
		if ((input.scene || input.checkpoint) && !build.resetCommand) throw new Error("Scene and checkpoint selection require a configured resetCommand.");
		const requested = input.trials ?? 1, seed = input.seed ?? 1;
		const contract = sha256(JSON.stringify({ scenario, roles, seed, requested, scene: input.scene, checkpoint: input.checkpoint,
			reset: build.resetCommand, allowedActions: [...new Set(input.allowedActions ?? [])].sort(), failureVideo: input.failureVideo !== false }));
		const dir = await artifactsDirectory(root);
		const evidencePath = rel(root, path.join(dir, "lab.json"));
		let interruption: Obj | undefined;
		for (let n = 0; n < requested; n++) {
			try {
				remaining(deadline, running);
				await build.verifyArchive?.(running);
				const trialDir = await fs.mkdtemp(path.join(dir, "trial-" + (n + 1) + "-"));
				const item = await trial(input, roles, scenario, build, seed + n, root, trialDir, deadline, running, deps);
				trials.push(item);
				if (item.verdict === "inconclusive") {
					interruption = running.aborted ? labError(undefined, running) : { code: item.code ?? "TRIAL_INCONCLUSIVE" };
					break;
				}
			} catch (error) { interruption = labError(error, running); break; }
		}
		const verdict = labVerdict(trials, requested);
		const counts = { pass: 0, fail: 0, inconclusive: 0 };
		for (const item of trials) counts[item.verdict]++;
		const summary = { format: "unity-mcp.playtest-lab.v1", build: input.build, sha256: build.sha256, archiveSha256: build.archiveSha256, revision: build.revision,
			contract, requested, seed, trials: trials.map(({ seed, verdict, reportPath, signature }) => ({ seed, verdict, reportPath, signature })),
			verdict, counts, interruption };
		await writeReport(path.join(root, evidencePath), summary);
		return { success: !interruption, ...interruption, build: input.build, archiveSha256: build.archiveSha256, revision: build.revision, verdict, counts,
			requested, completed: trials.length, evidencePath, firstFailure: trials.find(t => t.verdict === "fail"),
			recentTrials: trials.slice(-4) };
	} catch (error) { return labError(error, running); }
	finally { if (ownsSlot) occupied = false; }
}
