import * as fs from "node:fs";
import * as path from "node:path";
import { clearTimeout, setTimeout } from "node:timers";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import {
	answerWindowsFirewall, inspectWindowsFirewall, inspectWindowsFirewallRules,
	type FirewallObservation, type FirewallProfile,
} from "./player-firewall-native.js";

export const PLAYER_FIREWALL_TOOL: Tool = {
	name: "unity_player_firewall",
	description: "Inspect Windows Defender Firewall alerts for standalone players built under a Unity project, including alerts that outlive the player. Inspect with executablePath to also read its program rules. Respond to one fresh promptId and exact executablePath with decision allow and an explicit list of network profiles, or decline to invoke Cancel. Windows may create persistent rules for that executable path. A submitted response is separate from effective network access.",
	inputSchema: { type: "object", additionalProperties: false, properties: {
		action: { type: "string", enum: ["inspect", "respond"], default: "inspect" },
		projectPath: { type: "string", description: "Absolute Unity project directory. Defaults to the scoped project." },
		executablePath: { type: "string", description: "Exact absolute path of one Windows player under the project." },
		promptId: { type: "string", description: "Opaque ID returned for this visible prompt." },
		decision: { type: "string", enum: ["allow", "decline"] },
		profiles: { type: "array", minItems: 1, maxItems: 3, uniqueItems: true,
			items: { type: "string", enum: ["private", "public", "domain"] },
			description: "Required for allow. Select exactly these network profiles. Omit for decline." },
	} },
};

const native = { inspect: inspectWindowsFirewall, rules: inspectWindowsFirewallRules, answer: answerWindowsFirewall };
const validProfiles = new Set(["private", "public", "domain"]);
const fail = (code: string, error: string) => ({ success: false as const, code, error });
const samePath = (a: string, b: string) => path.relative(a, b) === "";

function localAbsolute(value: unknown): value is string {
	return typeof value === "string" && value.length < 32768 && path.isAbsolute(value) &&
		!/^[/\\]{2}/.test(value) && !/[\x00-\x1f*?]/.test(value) &&
		!value.split(/[/\\]/).includes("..") &&
		(process.platform !== "win32" || (/^[a-z]:[/\\]/i.test(value) && !value.slice(2).includes(":")));
}

function projectRoot(value: unknown): string | undefined {
	if (!localAbsolute(value)) return;
	try {
		const root = fs.realpathSync.native(value);
		if (root !== path.parse(root).root && fs.statSync(path.join(root, "Assets")).isDirectory() &&
			fs.statSync(path.join(root, "ProjectSettings", "ProjectVersion.txt")).isFile()) return root;
	} catch { /* Unavailable project scope. */ }
}

// A deleted candidate may still have a visible alert. Verify its existing ancestors
// before attributing it to a project. For Allow also require a real Unity build.
function playerPath(root: string, value: unknown, requireBuild: boolean): string | undefined {
	if (!localAbsolute(value) || path.extname(value).toLowerCase() !== ".exe") return;
	const file = path.resolve(value);
	const relative = path.relative(root, file);
	if (!relative || relative.startsWith(".." + path.sep) || relative === ".." || path.isAbsolute(relative)) return;
	try {
		let current = root;
		for (const part of relative.split(path.sep)) {
			current = path.join(current, part);
			const info = fs.lstatSync(current, { throwIfNoEntry: false });
			if (!info) break;
			if (info.isSymbolicLink() || !samePath(fs.realpathSync.native(current), current)) return;
		}
		if (requireBuild) {
			const dir = path.dirname(file);
			const data = path.join(dir, path.parse(file).name + "_Data");
			for (const item of [file, path.join(dir, "UnityPlayer.dll"), path.join(data, "boot.config")]) {
				if (!fs.statSync(item).isFile() || !samePath(fs.realpathSync.native(item), item)) return;
			}
		}
		return file;
	} catch { return; }
}

export function createPlayerFirewall(getScope: () => string | undefined, deps = native, platform: string = process.platform) {
	type Sample = { root: string; started: number; finished?: number; observation: Promise<FirewallObservation> };
	let cache: Sample | undefined;
	const inFlight = new Set<string>();
	function observe(root: string, file?: string) {
		return deps.inspect(root, file).then(observation => ({
			...observation, prompts: observation.prompts.filter(prompt => {
				const scoped = playerPath(root, prompt.executablePath, false);
				return scoped && (!file || samePath(file, scoped));
			}),
		}));
	}
	async function annotate(result: Promise<unknown>, explicitProject?: unknown, waitForObservation = false): Promise<unknown> {
		const scope = getScope();
		const root = platform === "win32" ? projectRoot(explicitProject ?? scope) : undefined;
		if (!root || (scope && !samePath(root, projectRoot(scope) ?? ""))) return result;
		if (!cache || cache.root !== root || (cache.finished !== undefined && Date.now() - cache.finished >= 10_000)) {
			const sample: Sample = { root, started: Date.now(), observation: observe(root) };
			sample.observation = sample.observation.catch((): FirewallObservation => ({
				status: "unknown", scope: "classic_desktop", reason: "inspection_unavailable", unmatchedCount: 0, prompts: [],
			})).finally(() => { sample.finished = Date.now(); });
			cache = sample;
		}
		const sample = cache;
		const response = await result;
		if (!response || typeof response !== "object" || Array.isArray(response)) return response;
		let timer: NodeJS.Timeout | undefined;
		try {
			// An unresponsive desktop must not stall player input or status polling.
			const observation = waitForObservation ? await sample.observation : await Promise.race([sample.observation, new Promise<undefined>(resolve => {
				timer = setTimeout(() => resolve(undefined), 150);
			})]);
			const sampledAt = new Date(sample.started).toISOString();
			return { ...response, playerFirewall: observation ? { ...observation, sampledAt } :
				{ status: "pending", sampledAt, hint: "Use unity_player_firewall inspect for a fresh desktop observation." } };
		} finally { clearTimeout(timer); }
	}
	async function call(args: Record<string, unknown>) {
		const action = args.action ?? "inspect";
		if (platform !== "win32") return fail("NOT_SUPPORTED", "Windows Defender Firewall observation requires a Windows host.");
		const scope = getScope();
		const root = projectRoot(args.projectPath ?? scope);
		if (!root || (scope && !samePath(root, projectRoot(scope) ?? "")))
			return fail("PROJECT_SCOPE_REQUIRED", "Supply an absolute Unity project directory matching the server's current scope.");
		const legal = action === "inspect" ? ["action", "projectPath", "executablePath"] :
			["action", "projectPath", "executablePath", "promptId", "decision", "profiles"];
		if (Object.keys(args).some(k => !legal.includes(k)) || (action !== "inspect" && action !== "respond"))
			return fail("INVALID_ARGS", "Unsupported action or parameters.");
		const file = playerPath(root, args.executablePath, action === "respond" && args.decision === "allow");
		if ((args.executablePath !== undefined || action === "respond") && !file)
			return fail("INVALID_PLAYER_PATH", "Choose an exact player executable under the project. Allow requires an existing Unity player and its companion files.");
		if (action === "inspect") {
			const [observation, rules] = await Promise.all([observe(root, file), file ? deps.rules(file) : undefined]);
			return { ...observation, ...(rules && { programRules: rules }) };
		}
		const { promptId, decision, profiles } = args;
		if (typeof promptId !== "string" || !/^[0-9a-f]{64}$/i.test(promptId) ||
			(decision !== "allow" && decision !== "decline"))
			return fail("INVALID_ARGS", "Pass one observed promptId and decision allow or decline.");
		if (decision === "allow" ? !Array.isArray(profiles) || profiles.length < 1 || profiles.length > 3 ||
			profiles.some(p => !validProfiles.has(p)) || new Set(profiles).size !== profiles.length : profiles !== undefined)
			return fail("INVALID_PROFILES", "Allow requires a nonempty, unique list of profiles. Decline takes no profiles.");
		if (inFlight.has(promptId)) return fail("RESPONSE_IN_PROGRESS", "This prompt already has a response in progress.");
		inFlight.add(promptId);
		try {
			const observed = await observe(root, file);
			const matched = observed.prompts.filter(p => p.promptId === promptId && (decision === "allow" ? p.actionable : p.supported));
			if (observed.status !== "observed" || observed.reason || matched.length !== 1)
				return fail("PROMPT_NOT_VERIFIED", "The exact actionable prompt could not be verified. Inspect again.");
			const answer = await deps.answer({ projectRoot: root, executablePath: file!, promptId, decision,
				...(decision === "allow" && { profiles: profiles as FirewallProfile[] }) });
			if (answer.status !== "submitted")
				return { ...answer, success: false, code: answer.status === "outcome_unknown" ? "FIREWALL_RESPONSE_UNKNOWN" : "FIREWALL_NOT_SUBMITTED",
					resultKnown: answer.status !== "outcome_unknown", retryable: false, promptId };
			const [after, programRules] = await Promise.all([observe(root, file), deps.rules(file!)]);
			const promptAfterSubmission = after.prompts.some(p => p.promptId === promptId) ? "still_visible" :
				after.status === "unknown" || after.reason || after.unmatchedCount ? "unknown" : "no_longer_observed";
			return { ...answer, success: true, promptId, executablePath: file, decision, promptAfterSubmission, programRules,
				...(decision === "allow" && { requestedProfiles: profiles }) };
		} finally {
			cache = undefined;
			inFlight.delete(promptId);
		}
	}
	return { call, annotate };
}
