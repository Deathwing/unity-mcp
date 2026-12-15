import "./test-temp.js";
import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { test, type TestContext } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { createPlayerFirewall } from "./player-firewall.js";
import type { FirewallObservation, FirewallAnswer, answerWindowsFirewall } from "./player-firewall-native.js";

function fixture(t: TestContext) {
	const root = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), "firewall-project-")));
	t.after(() => fs.rmSync(root, { recursive: true, force: true }));
	const build = path.join(root, "Library", "Run 1"), file = path.join(build, "Course.exe");
	for (const dir of ["Assets", "ProjectSettings", path.join("Library", "Run 1", "Course_Data")])
		fs.mkdirSync(path.join(root, dir), { recursive: true });
	for (const item of [path.join(root, "ProjectSettings", "ProjectVersion.txt"), file, path.join(build, "UnityPlayer.dll"), path.join(build, "Course_Data", "boot.config")])
		fs.writeFileSync(item, "fixture");
	const promptId = "c".repeat(64);
	const observation: FirewallObservation = { status: "observed", reason: null, unmatchedCount: 0, scope: "classic_desktop",
		prompts: [{ executablePath: file, promptId, actionable: true, supported: true,
			privateNetwork: "unchecked", publicNetwork: "checked", domainNetwork: "unknown" }] };
	const submitted: FirewallAnswer = { status: "submitted", reason: "allow_invoked", submissionAttempted: true, profilesChanged: true, retryAutomatically: false };
	const responses: Parameters<typeof answerWindowsFirewall>[0][] = [];
	let scans = 0;
	const native = {
		inspect: async () => { scans++; return observation; },
		rules: async () => ({ status: "unavailable" as const, rules: [], truncated: false }),
		answer: async (request: Parameters<typeof answerWindowsFirewall>[0]) => { responses.push(request); return submitted; },
	};
	const tools = createPlayerFirewall(() => root, native, "win32");
	const args = { action: "respond", executablePath: file, promptId, decision: "allow", profiles: ["private"] };
	return { ...tools, root, file, observation, native, responses, args, scans: () => scans };
}

test("ordinary polling observes an exited player's prompt and distinguishes checkbox state from rules", async t => {
	const f = fixture(t);
	fs.unlinkSync(f.file);
	await Promise.all([f.annotate(Promise.resolve({ players: [] })), f.annotate(Promise.resolve({ bridgeConnected: false }))]);
	assert.equal(f.scans(), 1);
	const result = await f.call({ executablePath: f.file });
	assert.ok("prompts" in result && result.prompts[0].publicNetwork === "checked");
	assert.ok("programRules" in result && result.programRules?.status === "unavailable");
	assert.equal(f.responses.length, 0);
});

test("allow forwards only explicitly chosen profiles; decline can answer a removed build", async t => {
	const f = fixture(t);
	const allowed = await f.call(f.args);
	assert.ok("promptAfterSubmission" in allowed && allowed.promptAfterSubmission === "still_visible");
	assert.deepEqual(f.responses[0].profiles, ["private"]);
	fs.unlinkSync(f.file);
	assert.ok("error" in await f.call(f.args));
	const { profiles: _profiles, ...decline } = f.args;
	await f.call({ ...decline, decision: "decline" });
	assert.equal(f.responses.length, 2);
	assert.equal(f.responses[1].profiles, undefined);
});

test("stale IDs, duplicate or omitted profiles, cross-project paths, and lookalike nonplayers cannot submit", async t => {
	const f = fixture(t);
	for (const override of [{ promptId: "b".repeat(64) }, { profiles: [] }, { profiles: ["private", "private"] },
		{ profiles: undefined }, { decision: "decline" }, { projectPath: path.dirname(f.root) },
		{ executablePath: path.join(path.dirname(f.root), "Course.exe") }]) {
		assert.ok("error" in await f.call({ ...f.args, ...override }));
	}
	fs.unlinkSync(path.join(path.dirname(f.file), "UnityPlayer.dll"));
	assert.ok("error" in await f.call(f.args));
	assert.deepEqual(f.responses, []);
});

test("lost response reports unknown and never attempts a second submission", async t => {
	const f = fixture(t);
	f.native.answer = async request => { f.responses.push(request); return {
		status: "outcome_unknown", reason: "reply_unavailable", submissionAttempted: null, profilesChanged: null, retryAutomatically: false,
	}; };
	const result = await f.call(f.args);
	assert.ok("resultKnown" in result && result.resultKnown === false);
	assert.equal(f.responses.length, 1);
});

test("a stalled desktop reports pending on ordinary calls while one scan stays in flight", async t => {
	const f = fixture(t);
	let release!: (value: FirewallObservation) => void;
	let starts = 0;
	f.native.inspect = () => {
		starts++;
		return new Promise(resolve => { release = resolve; });
	};
	const result = await f.annotate(Promise.resolve({ dispatched: true })) as { dispatched: boolean; playerFirewall: { status: string } };
	assert.equal(result.dispatched, true);
	assert.equal(result.playerFirewall.status, "pending");
	const next = f.annotate(Promise.resolve({}));
	release(f.observation);
	assert.equal(((await next) as { playerFirewall: { status: string } }).playerFirewall.status, "observed");
	assert.equal(starts, 1);
});

test("classic alert recognition and exact profile submission under Windows PowerShell", { skip: process.platform !== "win32" }, async () => {
	const shell = path.join(process.env.SystemRoot ?? "C:\\Windows", "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
	for (const name of ["player-firewall-observer.test.ps1", "test-player-firewall-answer.ps1"]) {
		const script = fileURLToPath(new URL("../scripts/" + name, import.meta.url));
		await promisify(execFile)(shell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script], { windowsHide: true, timeout: 30_000 });
	}
});
