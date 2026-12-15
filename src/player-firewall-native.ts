import { execFile } from "node:child_process";
import { win32 } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { z } from "zod";

const networkState = z.enum(["checked", "unchecked", "unknown"]);
const promptId = z.string().regex(/^[0-9a-f]{64}$/);
const reason = z.string().regex(/^[a-z][a-z0-9_]{0,63}$/);
const prompt = z.object({
	promptId,
	privateNetwork: networkState,
	publicNetwork: networkState,
	domainNetwork: networkState,
	supported: z.boolean(),
	actionable: z.boolean(),
});
const observation = z.object({
	status: z.enum(["observed", "none_observed", "unknown"]),
	scope: z.literal("classic_desktop"),
	reason: reason.nullable().optional(),
	unmatchedCount: z.number().int().min(0).max(16),
	prompts: z.array(prompt.extend({
		executableIndex: z.literal(0).nullish(),
		executablePath: z.string().min(1).max(32767).optional(),
	})).max(16),
});
const rule = z.object({
	action: z.enum(["Allow", "Block", "NotConfigured"]),
	direction: z.enum(["Inbound", "Outbound", "NotConfigured"]),
	profiles: z.array(z.enum(["Any", "Domain", "Private", "Public", "NotApplicable"])).max(4),
	enabled: z.boolean().nullable(),
	protocol: z.string().regex(/^[a-zA-Z0-9_-]{1,32}$/).nullable(),
});
const inspection = z.object({
	status: z.enum(["observed", "unavailable"]),
	rules: z.array(rule).max(16),
	truncated: z.boolean(),
});
const answer = z.object({
	status: z.enum(["submitted", "not_submitted", "outcome_unknown"]),
	reason: reason.nullable(),
	profilesChanged: z.boolean().nullable(),
	submissionAttempted: z.boolean().nullable(),
	retryAutomatically: z.literal(false),
});

export type FirewallPrompt = z.infer<typeof prompt> & { executablePath: string };
export type FirewallObservation = Omit<z.infer<typeof observation>, "prompts"> & { prompts: FirewallPrompt[] };
export type FirewallRuleInspection = z.infer<typeof inspection>;
export type FirewallAnswer = z.infer<typeof answer>;
export type FirewallProfile = "private" | "public" | "domain";

const scripts = { observer: "player-firewall-observer.ps1", rules: "player-firewall-rules.ps1", answer: "player-firewall-answer.ps1" };
const run = promisify(execFile);
async function readHelper(which: keyof typeof scripts, input: Record<string, string>): Promise<unknown> {
	if (process.platform !== "win32") throw new Error("windows_required");
	const systemRoot = process.env.SystemRoot ?? "C:\\Windows";
	if (!/^[a-z]:\\/i.test(systemRoot)) throw new Error("system_directory_unavailable");
	const powershell = win32.join(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
	const script = fileURLToPath(new URL("../scripts/" + scripts[which], import.meta.url));
	const env = { ...process.env };
	for (const key of Object.keys(env)) {
		if (key.toUpperCase().startsWith("UNITY_MCP_FIREWALL_")) delete env[key];
	}
	// Windows PowerShell 5.1 otherwise writes redirected output in the console code page.
	const bootstrap = "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); & $env:UNITY_MCP_FIREWALL_SCRIPT";
	const job = run(powershell, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", bootstrap], {
		env: { ...env, ...input, UNITY_MCP_FIREWALL_SCRIPT: script }, encoding: "utf8", maxBuffer: 128 * 1024, windowsHide: true,
	});
	// The process can exit before Node's close event if a descendant holds a pipe.
	let expired = false;
	// A one-shot CLI may return a player command while its passive scan is pending.
	const stopChild = () => { job.child.kill(); };
	process.once("exit", stopChild);
	const deadline = setTimeout(() => {
		expired = true;
		stopChild();
		job.child.stdout?.destroy();
		job.child.stderr?.destroy();
	}, 12_000);
	try {
		const { stdout } = await job;
		if (expired) throw new Error("helper_timeout");
		return JSON.parse(stdout.trim());
	} finally {
		process.off("exit", stopChild);
		clearTimeout(deadline);
	}
}

function isProjectExecutable(projectRoot: string, file: string) {
	if (!/^[a-z]:[\\/]/i.test(projectRoot) || !/^[a-z]:[\\/]/i.test(file) ||
		!file.toLowerCase().endsWith(".exe") || /[\x00-\x1f:*?"<>|]/.test(file.slice(2)) ||
		file.split(/[\\/]/).some(part => part === "." || part === ".." || /[. ]$/.test(part))) return false;
	const relative = win32.relative(projectRoot, file);
	return !!relative && !win32.isAbsolute(relative) && relative.split("\\")[0] !== "..";
}

export async function inspectWindowsFirewall(projectRoot: string, executablePath?: string, read = readHelper): Promise<FirewallObservation> {
	try {
		const env: Record<string, string> = {};
		if (executablePath !== undefined) {
			if (!isProjectExecutable(projectRoot, executablePath)) throw new Error("outside_project");
			env.UNITY_MCP_FIREWALL_EXECUTABLES = JSON.stringify([executablePath]);
		} else {
			env.UNITY_MCP_FIREWALL_PROJECT = projectRoot;
		}
		const parsed = observation.parse(await read("observer", env));
		const prompts: FirewallPrompt[] = [];
		for (const { executablePath: observed, executableIndex, ...fields } of parsed.prompts) {
			const resolved = observed ?? (executableIndex === 0 ? executablePath : undefined);
			if (!resolved || !isProjectExecutable(projectRoot, resolved)) continue;
			if (executablePath && win32.relative(executablePath, resolved) !== "") continue;
			prompts.push({ ...fields, executablePath: resolved });
		}
		const unmatchedCount = Math.min(16, parsed.unmatchedCount + parsed.prompts.length - prompts.length);
		return { ...parsed, prompts, unmatchedCount };
	} catch {
		return { status: "unknown", scope: "classic_desktop", reason: "inspection_unavailable", prompts: [], unmatchedCount: 0 };
	}
}

export async function inspectWindowsFirewallRules(executablePath: string): Promise<FirewallRuleInspection> {
	try {
		return inspection.parse(await readHelper("rules", { UNITY_MCP_FIREWALL_PROGRAM: executablePath }));
	} catch {
		return { status: "unavailable", rules: [], truncated: false };
	}
}

export async function answerWindowsFirewall(input: {
	projectRoot: string; executablePath: string; promptId: string; decision: "allow" | "decline"; profiles?: FirewallProfile[];
}): Promise<FirewallAnswer> {
	if (process.platform !== "win32") {
		return { status: "not_submitted", reason: "windows_required", profilesChanged: false, submissionAttempted: false, retryAutomatically: false };
	}
	try {
		return answer.parse(await readHelper("answer", { UNITY_MCP_FIREWALL_ANSWER: JSON.stringify(input) }));
	} catch {
		return { status: "outcome_unknown", reason: "reply_unavailable", profilesChanged: null, submissionAttempted: null, retryAutomatically: false };
	}
}
