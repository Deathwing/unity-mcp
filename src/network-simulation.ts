import { randomBytes } from "node:crypto";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { asFailure, compact, connectPlayer, isObject, pause, playerDeps, playerIdentity, remaining, runOptions,
	runScenario, ScenarioError, toolSchema, type Obj } from "./player-scenario.js";
import { createWorkflowContext, type WorkflowContext } from "./workflow-context.js";

const role = z.string().regex(/^[A-Za-z][A-Za-z0-9_-]{0,31}$/).refine(k => !Object.hasOwn(Object.prototype, k));
const schema = z.strictObject({
	players: z.record(role, z.strictObject(playerIdentity)), ...runOptions,
	channel: z.string().trim().min(1).max(64), durationMs: z.int().min(100).max(110000),
	latencyMs: z.int().min(0).max(10000).optional(), jitterMs: z.int().min(0).max(10000).optional(),
	lossPercent: z.number().min(0).max(100).optional(), disconnectMs: z.int().min(0).max(109999).optional(),
	seed: z.int().min(0).max(2147483647).optional(), scenarioPath: z.string().min(1).max(512).optional(),
	requireTraffic: z.boolean().optional(),
});
export const NETWORK_TOOL: Tool = {
	name: "unity_network_simulation",
	description: "Simulate latency, jitter, loss and disconnection on an opted-in development transport. Supply players by role (solo: player), channel and durationMs. Optionally run a scenario and requireTraffic. Restores every affected channel, with a second expiry in the player.",
	inputSchema: toolSchema(schema),
};

export async function simulateNetwork(args: Obj, project: string, signal?: AbortSignal,
	context: WorkflowContext = createWorkflowContext(), deps = playerDeps): Promise<Obj> {
	const owned: Array<{ role: string; peer: Awaited<ReturnType<typeof connectPlayer>> }> = [];
	const lease = randomBytes(16).toString("hex");
	let channel = "";
	let output: Obj = {};
	let requireTraffic = false;
	try {
		const { players, discoveryDirectories, timeoutMs, scenarioPath, requireTraffic: required, ...profile } = schema.parse(args);
		channel = profile.channel;
		requireTraffic = required === true;
		const entries = Object.entries(players);
		const multi = entries.length > 1;
		if (!entries.length || entries.length > 8 || (!multi && !players.player) ||
			new Set(entries.map(([, p]) => p.pid)).size !== entries.length)
			throw new Error("Provide one player role or 2–8 distinct roles and processes.");
		if ((profile.jitterMs ?? 0) > (profile.latencyMs ?? 0) || (profile.disconnectMs ?? 0) >= profile.durationMs)
			throw new Error("Jitter cannot exceed latency. Disconnect must end before the run.");
		context.assertAllowed("unity_player_command");
		if (scenarioPath) context.assertAllowed(multi ? "unity_multiplayer_scenario" : "unity_gameplay_scenario");
		if (signal?.aborted) throw new ScenarioError("CANCELED", "Run canceled.");
		const deadline = Date.now() + (timeoutMs ?? (profile.durationMs + 15000));
		// Keep the authenticated channel usable for rollback even when the caller cancels.
		const targets = await Promise.all(entries.map(async ([role, binding]) => {
			const peer = await connectPlayer(binding, discoveryDirectories, project, deadline, undefined, deps);
			const status = peer.commands.get("player_network_status");
			if (!peer.commands.get("player_network")?.builtin || !status?.builtin || !status.readOnly)
				throw new ScenarioError("PLAYER_FEATURE_MISSING", "Rebuild development players with network simulation.");
			const before = await peer.call("player_network_status", { channel }, Math.min(deadline, Date.now() + 5000));
			if (!isObject(before) || before.active !== false)
				throw new ScenarioError("SIMULATION_BUSY", role + " is not available for a new simulation.");
			return { role, peer };
		}));
		if (remaining(deadline, signal) < profile.durationMs) throw new ScenarioError("TIMEOUT", "Not enough time for this profile.");
		const started = Date.now();
		const applying = await Promise.allSettled(targets.map(async target => {
			owned.push(target);
			const report = await target.peer.call("player_network", {
				action: "apply", ...profile, lease, durationMs: profile.durationMs + 10000,
			}, Math.min(deadline, started + 5000));
			if (!isObject(report) || report.active !== true || report.callbackErrors !== 0)
				throw new ScenarioError("SIMULATION_FAILED", "Transport did not confirm the requested conditions.");
			return report;
		}));
		for (const r of applying) if (r.status === "rejected") throw r.reason;
		const appliedAt = Date.now();
		const end = appliedAt + profile.durationMs;
		if (end > deadline) throw new ScenarioError("TIMEOUT", "Applying conditions left too little time for the requested duration.");
		const initial = Object.fromEntries(targets.map((t, i) => [t.role, (applying[i] as PromiseFulfilledResult<Obj>).value]));
		output = { success: true, profile, initial };
		if (scenarioPath) {
			const result = await runScenario({ ...(multi ? { players } : players.player), scenarioPath, discoveryDirectories,
				timeoutMs: remaining(end, signal) }, project, multi, signal, deps);
			output.scenario = compact(result, 16384);
			if (!result.success) Object.assign(output, { success: false, code: result.code, error: result.error });
		}
		if (Date.now() < end && output.success) await pause(end - Date.now(), signal);
		if (signal?.aborted) throw new ScenarioError("CANCELED", "Run canceled.");
		output.elapsedMs = Date.now() - started;
		output.commonDurationMs = Date.now() - appliedAt;
	} catch (e) { output = asFailure(e); }
	finally {
		if (owned.length) {
			const reports = await Promise.all(owned.map(async ({ role, peer }): Promise<readonly [string, Obj]> => {
				try {
					const result = await peer.call("player_network", { channel, action: "restore", lease }, Date.now() + 4000);
					if (!isObject(result) || result.active !== false || result.connected !== true)
						throw new ScenarioError("RESTORE_UNCONFIRMED", "Transport did not confirm restoration.");
					return [role, result] as const;
				} catch (e) { return [role, asFailure(e)] as const; }
			}));
			output.final = Object.fromEntries(reports);
			output.restored = reports.every(([, r]) => r.active === false && r.callbackErrors === 0);
			if (output.success && !output.restored)
				Object.assign(output, { success: false, code: "RESTORE_UNCONFIRMED", error: "Inspect the transport callbacks and current status." });
			if (output.success && requireTraffic && reports.some(([, r]) => !(Number(r.sent) > 0)))
				Object.assign(output, { success: false, code: "NO_TRAFFIC", error: "At least one channel saw no packets." });
		}
	}
	return output;
}
