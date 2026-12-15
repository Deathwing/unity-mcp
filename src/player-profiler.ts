import { randomBytes } from "node:crypto";
import * as path from "node:path";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { callPlayer, discoverPlayerPortFiles, newestPerPort, queryProcessIdentities } from "./player-bridge.js";
import { sameProjectFolder, type UnityBridge } from "./unity-bridge.js";

export const PROFILE_PLAYER_TOOL: Tool = {
	name: "unity_profile_player",
	description: "Capture a bounded gameplay CPU profiler frame window on the explicitly selected local standalone development player. Requires its PID and exact processStartedAt from unity_list_players, a connected Editor for projectPath, and a native PlayerConnection to that Editor. Verifies the authenticated player's unique marker in the native stream. Optional exact gameplay marker and GC allocation call stacks.",
	inputSchema: { type: "object", additionalProperties: false, properties: {
		projectPath: { type: "string", description: "Absolute project folder of the connected profiling Editor." },
		pid: { type: "integer", minimum: 1 },
		processStartedAt: { type: "string", description: "Exact UTC process birth from unity_list_players." },
		discoveryDirectories: { type: "array", minItems: 1, maxItems: 8, items: { type: "string" } },
		frames: { type: "integer", minimum: 1, maximum: 300, default: 60 },
		timeoutSeconds: { type: "integer", minimum: 1, maximum: 60, default: 20 },
		marker: { type: "string", minLength: 1, maxLength: 512 },
		gcCallStacks: { type: "boolean", default: false },
		snapshotPath: { type: "string", minLength: 1, description: "Optional new .json path inside the project for the verified frame window. Compare two files with analyze_profiler action compare." },
	}, required: ["projectPath", "pid", "processStartedAt"] },
};

const defaults = { scan: discoverPlayerPortFiles, identity: queryProcessIdentities, call: callPlayer };
type Args = Record<string, unknown>;
const fail = (code: string, error: string) => ({ success: false, code, error });

export async function profilePlayer(args: Args, bridge: Pick<UnityBridge, "editorProject" | "editorProcessId" | "editorConnectionGeneration" | "isConnected" | "send">,
	signal?: AbortSignal, deps = defaults): Promise<unknown> {
	const { pid, processStartedAt, projectPath, marker, snapshotPath, gcCallStacks = false, frames = 60, timeoutSeconds = 20 } = args;
	const unknown = Object.keys(args).filter(key => !Object.hasOwn(PROFILE_PLAYER_TOOL.inputSchema.properties ?? {}, key));
	if (unknown.length) return fail("INVALID_ARGS", "Unknown capture parameters: " + unknown.join(", "));
	const integer = (v: unknown, max: number): v is number => typeof v === "number" && Number.isSafeInteger(v) && v >= 1 && v <= max;
	if (!integer(pid, 2147483647) || typeof projectPath !== "string" || !path.isAbsolute(projectPath) ||
		typeof processStartedAt !== "string" || !Number.isFinite(Date.parse(processStartedAt)) ||
		!integer(frames, 300) || !integer(timeoutSeconds, 60) || typeof gcCallStacks !== "boolean" ||
		(snapshotPath !== undefined && (typeof snapshotPath !== "string" || !snapshotPath.trim())) ||
		(marker !== undefined && (typeof marker !== "string" || !marker.trim() || marker.length > 512)))
		return fail("INVALID_ARGS", "Provide an absolute projectPath, exact pid and processStartedAt, and valid capture limits.");
	const editorPid = bridge.editorProcessId;
	const generation = bridge.editorConnectionGeneration;
	const sameEditor = () => editorPid !== null && bridge.editorProcessId === editorPid && bridge.editorConnectionGeneration === generation && bridge.isConnected &&
		bridge.editorProject !== null && sameProjectFolder(projectPath, bridge.editorProject);
	if (!sameEditor()) return fail("EDITOR_IDENTITY_MISMATCH", "Connect the Editor for the exact requested project before pairing.");
	const records = newestPerPort(deps.scan(args.discoveryDirectories)).current.filter(r => r.pid === pid);
	if (records.length !== 1 || !records[0].token || records[0].processStartedAt !== processStartedAt)
		return fail("PLAYER_IDENTITY_MISMATCH", "Select a unique authenticated player using its exact PID and processStartedAt from unity_list_players.");
	const record = records[0];
	const created = (await deps.identity([pid]))?.get(pid)?.createdAtMs;
	const birth = Date.parse(processStartedAt);
	// CIM records milliseconds; ps lstart exposes only whole seconds.
	if (created === undefined || (process.platform === "win32" ? Math.abs(created - birth) > 1 : Math.floor(created / 1000) !== Math.floor(birth / 1000)))
		return fail("PLAYER_IDENTITY_UNVERIFIED", "The operating system did not verify the selected player's creation time.");
	signal?.throwIfAborted();
	if (!sameEditor()) return fail("EDITOR_IDENTITY_MISMATCH", "The Editor connection changed during process verification.");
	const proof = randomBytes(32).toString("hex");
	const identity = { proof, playerPid: pid, processStartedAt };
	try {
		const armed = await deps.call(record, "player_profiler_proof", { ...identity, timeoutSeconds }, 5000);
		if (armed.error) return fail(armed.errorCode ?? "PLAYER_PROFILER_PROOF_FAILED", armed.error);
		const receipt = armed.result as Partial<typeof identity> | null;
		if (receipt?.proof !== proof || receipt.playerPid !== pid || receipt.processStartedAt !== processStartedAt)
			return fail("PLAYER_IDENTITY_MISMATCH", "The authenticated player failed to attest the selected process identity.");
		signal?.throwIfAborted();
		if (!sameEditor()) return fail("EDITOR_IDENTITY_MISMATCH", "The connected Editor changed during pairing.");
		const answer = await bridge.send({ type: "tool_call", tool: "manage_profiler", params: {
			action: "capture_player", ...identity, frames, timeoutSeconds, gcCallStacks, ...(marker !== undefined && { marker }),
			...(snapshotPath !== undefined && { snapshotPath }),
		} }, (timeoutSeconds + 10) * 1000, false, undefined, signal);
		// An Editor error (TOOL_DISABLED from disabledTools, a failed capture) is a failed call, not a result.
		return answer && typeof answer === "object" && !Array.isArray(answer) && typeof (answer as Args).error === "string" ? { success: false, ...answer } : answer;
	} finally {
		// Compare-and-clear on the original authenticated endpoint; the lease also expires inside the game.
		await deps.call(record, "player_profiler_proof", { action: "stop", proof }, 1500).catch(() => {});
	}
}
