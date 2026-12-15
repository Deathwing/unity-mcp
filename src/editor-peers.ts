import path from "node:path";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { asFailure, isObject, ScenarioError, toolSchema, type Obj } from "./player-scenario.js";
import { UnityBridge, sameProjectFolder, scanPortFiles } from "./unity-bridge.js";

const input = z.strictObject({
	action: z.enum(["list", "call"]),
	pid: z.int().positive().optional(),
	session: z.string().regex(/^[0-9a-f]{32}$/).optional().describe("Play session from list. Stable across a script reload."),
	tag: z.string().min(1).max(128).optional().describe("Require an exact player tag in addition to pid and session."),
	command: z.string().regex(/^[a-zA-Z][a-zA-Z0-9_]{0,95}$/).optional(),
	args: z.record(z.string(), z.unknown()).optional(),
	confirm: z.boolean().optional().describe("Explicitly allow a command that changes the game."),
});

export const EDITOR_PEERS_TOOL: Tool = {
	name: "unity_editor_peers",
	description: "List this project's Editor, virtual players and ParrelSync clones. Call a [multiplayer] command on one verified Play Mode peer by pid and session.",
	inputSchema: toolSchema(input),
};

type Candidate = { project: string; pid: number };
type Kind = "main" | "virtual" | "parrelSync";
type Target = Candidate & { kind: Kind };
type Probe = (entry: Target, request: Obj, signal?: AbortSignal) => Promise<Obj>;

// Never connect to every editor to ask what project it belongs to. Only a
// recognized clone path can be considered, then the live peer must agree.
function relation(root: string, project: string): Kind | null {
	if (!path.isAbsolute(project)) return null;
	if (sameProjectFolder(root, project)) return "main";
	const rel = path.relative(root, project).split(path.sep).join("/");
	if (/^Library\/VP\/mppm[a-f0-9]{8}$/i.test(rel)) return "virtual";
	const suffix = path.basename(project).slice(path.basename(root).length);
	if (/^_clone_\d+$/i.test(suffix) && sameProjectFolder(root + suffix, project)) return "parrelSync";
	return null;
}

async function probe(entry: Target, request: Obj, signal?: AbortSignal): Promise<Obj> {
	// This short-lived loopback connection never changes the server's own scope.
	const peer = new UnityBridge({
		projectPath: entry.project, requestTimeout: 5000, requestDeadline: 8500, reconnectGrace: 4500,
		disconnectedBudget: 0, failOnInitialClientLimit: true,
	});
	try {
		const response = await peer.callTool("multiplayer_playmode", request,
			{ signal, settleRetryMs: 0, dialogRetryMs: 0 });
		if (!isObject(response)) throw new ScenarioError("INVALID_PEER", "The Editor did not return multiplayer data.");
		if (response.error) throw new ScenarioError(String(response.code ?? "PEER_ERROR"), String(response.error));
		return response;
	} finally { peer.destroy(); }
}

function verify(entry: Target, root: string, status: Obj) {
	if (status.pid !== entry.pid || typeof status.project !== "string" || !sameProjectFolder(status.project, entry.project) ||
		(entry.kind === "parrelSync" && (status.kind !== "parrelSync" || typeof status.origin !== "string" || !sameProjectFolder(root, status.origin))) ||
		(entry.kind === "virtual" && status.kind !== "virtual"))
		throw new ScenarioError("PEER_MISMATCH", "The running peer does not match the discovered project and PID.");
}

function discover(): Candidate[] {
	return scanPortFiles().flatMap(e => e.project && e.token ? [{ project: e.project, pid: e.pid }] : []);
}

export async function runEditorPeers(args: Obj, root: string, signal?: AbortSignal,
	deps: { discover: () => Candidate[]; probe: Probe } = { discover, probe }): Promise<Obj> {
	try {
		const options = input.parse(args);
		const targets: Target[] = [];
		for (const { project, pid } of deps.discover()) {
			const kind = relation(root, project);
			if (kind && !targets.some(t => t.pid === pid && sameProjectFolder(project, t.project))) targets.push({ project, pid, kind });
		}
		if (options.action === "list") {
			const peers = await Promise.all(targets.slice(0, 12).map(async target => {
				try {
					const status = await deps.probe(target, { action: "status" }, signal);
					verify(target, root, status);
					return { available: true, ...status };
				} catch (error) {
					signal?.throwIfAborted();
					return { ...target, available: false, ...asFailure(error) };
				}
			}));
			return { peers, truncated: targets.length > peers.length };
		}

		const { pid, session, command, tag, confirm = false } = options;
		if (!pid || !session || !command) throw new ScenarioError("INVALID_ARGS", "Choose pid, session and command from list.");
		const matches = targets.filter(t => t.pid === pid);
		if (matches.length !== 1) throw new ScenarioError("PEER_NOT_FOUND", "No unique matching Editor in scope. List peers again.");
		const target = matches[0];
		const status = await deps.probe(target, { action: "status" }, signal);
		verify(target, root, status);
		if (!status.playing || status.session !== session || (tag && (!Array.isArray(status.tags) || !status.tags.includes(tag))))
			throw new ScenarioError("STALE_PEER", "Play Mode session or tag changed. Nothing was sent to the game.");
		const commands = Array.isArray(status.commands) ? status.commands.filter(v => isObject(v) && v.name === command) : [];
		if (commands.length !== 1 || (!confirm && commands[0].readOnly !== true))
			throw new ScenarioError("PEER_COMMAND_REFUSED", "Choose an advertised peer command. Mutating commands require confirm:true.");
		// Pin again in the Editor on the main thread at the point of dispatch.
		const request = { action: "invoke", pid, session, command, args: options.args ?? {}, confirm, ...(tag && { tag }) };
		signal?.throwIfAborted();
		try {
			const result = await deps.probe(target, request, signal);
			if (result.pid !== pid || result.session !== session) throw new Error("Peer identity changed.");
			return result;
		} catch (error) {
			if (error instanceof ScenarioError) throw error;
			throw new ScenarioError("PEER_RESULT_UNKNOWN", "The response was lost. Inspect the game before retrying.");
		}
	} catch (e) { return asFailure(e); }
}
