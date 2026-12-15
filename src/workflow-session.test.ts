import "./test-temp.js";
import { test, type TestContext } from "node:test";
import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import { createHash } from "node:crypto";
import { mkdtemp, readFile, readdir, rm, link, unlink, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { tmpdir } from "node:os";
import { setTimeout as sleep } from "node:timers/promises";
import { runWorkflow } from "./workflow-session.js";

async function setup(t: TestContext) {
	const project = await mkdtemp(join(tmpdir(), "workflow-"));
	t.after(() => rm(project, { recursive: true, force: true }));
	const workflow = "island.scenery";
	return { project, workflow, call: (action: string, args: Record<string, unknown> = {}) => runWorkflow({ workflow, action, ...args }, project) };
}

test("independent server processes cannot both acquire the same claim", async t => {
	const { project, workflow, call } = await setup(t);
	const script = 'import { runWorkflow } from ' + JSON.stringify(new URL("./workflow-session.ts", import.meta.url).href) +
		'; const answer=await runWorkflow({action:"claim",workflow:process.argv[2],owner:process.argv[3]},process.argv[1]); process.stdout.write(JSON.stringify(answer));';
	const worker = async (owner: string) => {
		const { stdout } = await promisify(execFile)(process.execPath, ["--import", "tsx", "--input-type=module", "-e", script, project, workflow, owner]);
		return JSON.parse(stdout);
	};
	const claims = await Promise.all([worker("Alice"), worker("Bob")]);
	assert.deepEqual(claims.map(x => x.success).sort(), [false, true]);
	assert.equal(claims.find(x => !x.success).code, "CLAIM_HELD");
	const winner = claims.find(x => x.success);
	const status = await call("status");
	assert.equal(status.revision, 1);
	assert.doesNotMatch(JSON.stringify(status), new RegExp(winner.token));
	assert.equal((await call("release", { token: "a".repeat(64) })).code, "CLAIM_REQUIRED");
});

test("resuming after lease expiry requires resolving the recorded external step", async t => {
	const { call } = await setup(t);
	const claim = await call("claim", { owner: "worker", ttlMs: 1000 });
	const first = { token: claim.token, step: "build", revision: claim.revision };
	assert.equal((await call("begin", { ...first, requires: ["import"] })).code, "PRECONDITION_FAILED");
	assert.equal((await call("begin", first)).revision, 2);
	await sleep(1010);
	const successor = await call("claim", { owner: "worker" });
	assert.notEqual(successor.token, claim.token);
	assert.deepEqual(successor.pending, ["build"]);
	const second = { token: successor.token, revision: successor.revision, step: "build" };
	assert.equal((await call("begin", second)).code, "STEP_EXISTS");
	assert.equal((await call("begin", { ...second, step: "validate" })).code, "UNRESOLVED_STEP");
	assert.equal((await call("finish", { ...second, outcome: "completed", evidence: "observed artifact" })).code, "RESOLUTION_REQUIRED");
	assert.equal((await call("resolve", { ...second, outcome: "completed", evidence: "verified artifact" })).revision, 4);
	assert.equal((await call("begin", { ...second, step: "validate", requires: ["build"] })).code, "REVISION_CONFLICT");
	assert.equal((await call("begin", { ...second, step: "validate", revision: 4, requires: ["build"] })).revision, 5);
});

test("long polling, same-claim renewal and sanitized standalone reports", async t => {
	const { call } = await setup(t);
	const watching = call("observe", { waitMs: 5000 });
	const claim = await call("claim", { owner: "owner" });
	assert.equal((await watching).cursor, 1);
	const token = claim.token;
	const begin = await call("begin", { token, revision: 1, step: "check" });
	const renewed = await call("claim", { token, owner: "owner" });
	assert.equal(renewed.token, token);
	assert.equal(begin.revision, 2);
	const evidence = '<script>alert("linked")</script> ' + token;
	assert.equal((await call("finish", { token, revision: 3, step: "check", outcome: "completed", evidence })).revision, 4);
	const feed = await call("observe", { cursor: 3 });
	assert.equal(feed.cursor, 4);
	assert.match(JSON.stringify(feed.events), /finish/);
	assert.deepEqual((await call("observe", { cursor: 4, waitMs: 10 })).events, []);
	const result = await call("report");
	const html = await readFile(result.path as string, "utf8");
	assert.match(html, /&lt;script&gt;/);
	assert.match(html, /\[redacted\]/);
	assert.match(html, /style-src &#39;sha256-/);
	assert.match(html, /1<\/b> completed/);
	assert.doesNotMatch(html, /<script>|https?:|[a-f0-9]{64}/);
	assert.equal((await call("release", { token })).revision, 5);
});

test("reject hard-linked journal files and invalid scope names", async t => {
	const { project, workflow, call } = await setup(t);
	assert.equal((await runWorkflow({ action: "status", workflow: "../escape" }, project)).code, "INVALID_ARGS");
	await call("claim", { owner: "worker" });
	const base = join(project, "Library", "UnityMCP", "Workflows", createHash("sha256").update(workflow).digest("hex"));
	const file = join(base, "r-0000000001", "state.json");
	const external = join(project, "other.json");
	await writeFile(external, await readFile(file));
	await unlink(file);
	await link(external, file);
	assert.equal((await call("status")).code, "UNSAFE_STORAGE");
	assert.deepEqual(await readdir(base), ["r-0000000001"]);
});
