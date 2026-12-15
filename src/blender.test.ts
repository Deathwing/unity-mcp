import "./test-temp.js";
import assert from "node:assert/strict";
import { link, mkdir, mkdtemp, readFile, readdir, realpath, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { setTimeout as sleep } from "node:timers/promises";
import { runBlender } from "./blender.js";

const session = "b".repeat(32);
const inspect = { action: "inspect" };
const animated = { action: "export", revision: "Wave_01", animated: true };
const animation = { action: "Wave", start: 1, end: 25, fps: 24, bones: 1 };
const sourceAsset = "Assets/UnityMcpStage/Wave_01.fbx";

async function setup(exports = true, expires = Date.now() + 60000) {
	const project = await realpath(await mkdtemp(join(tmpdir(), "blender-")));
	const box = join(project, "UnityMcpStage", "Live");
	await mkdir(box, { recursive: true });
	await writeFile(join(box, "session.json"), JSON.stringify({ session, expires, exports, blender: "5.2" }));
	const request = join(box, session + ".request.json");
	async function wait() {
		for (let i = 0; i < 200; i++) {
			const raw = await readFile(request, "utf8").catch(() => undefined);
			if (raw) return JSON.parse(raw);
			await sleep(10);
		}
		throw new Error("Missing request");
	}
	async function respond(extra: object | string) {
		const { id, action } = await wait();
		const data = typeof extra === "string" ? extra : JSON.stringify({ session, id, action, ...extra });
		const temp = join(project, id + ".tmp");
		await writeFile(temp, data);
		await link(temp, join(box, id + ".reply.json"));
	}
	return { project, box, wait, respond };
}

test("Blender requires explicit arming, fresh session and staging permission", async () => {
	const { project, box } = await setup(false);
	assert.equal((await runBlender(animated, project)).code, "BLENDER_READ_ONLY");
	assert.equal((await runBlender(inspect, box)).code, "BLENDER_OFFLINE");
	assert.equal((await runBlender(inspect, (await setup(true, Date.now() - 1)).project)).code, "BLENDER_OFFLINE");
	assert.deepEqual(await readdir(box), ["session.json"]);
});

test("Blender refuses paths, ambiguous modes and extra commands before publishing", async () => {
	const { project, box } = await setup();
	for (const invalid of [{ ...inspect, path: project }, { ...inspect, code: "x" }, { ...inspect, animated: true },
		{ ...animated, target: "/Root" }, { ...animated, revision: "CON" }, { ...animated, revision: "../bad" },
		{ ...animated, animated: false }, { ...inspect, timeoutMs: 60001 }])
		assert.equal((await runBlender(invalid, project)).code, "INVALID_ARGS");
	assert.deepEqual(await readdir(box), ["session.json"]);
});

test("Blender never writes through a linked project ancestor", async () => {
	const { project, box } = await setup();
	const other = (await setup()).project;
	const linked = join(other, "linked");
	await symlink(project, linked, "junction");
	assert.equal((await runBlender(inspect, linked)).code, "BLENDER_PATH");
	assert.deepEqual(await readdir(box), ["session.json"]);
});

test("Blender export sends a bounded command and accepts a matching animated receipt", async () => {
	const { project, box, wait, respond } = await setup();
	const pending = runBlender(animated, project);
	const { id, deadline, ...command } = await wait();
	assert.match(id, /^[a-f0-9]{32}$/);
	assert.deepEqual(command, { ...animated, session });
	assert.ok(deadline > Date.now() && deadline <= Date.now() + 15000);
	const result = { sourceAsset, animation };
	await respond({ result });
	assert.deepEqual(await pending, { success: true, blender: "5.2", action: "export", exports: true,
		manifest: "UnityMcpStage/Wave_01.manifest.json", result });
	assert.deepEqual(await readdir(box), ["session.json"]);
});

test("Blender static export yields a preview for only the requested revision and target", async () => {
	const { project, respond } = await setup();
	const pending = runBlender({ action: "export", target: "/Deck", revision: animated.revision }, project);
	const result = { action: "preview", target: { hierarchyPath: "/Deck" }, sourceAsset, materials: "keep", capture: false };
	await respond({ result });
	assert.deepEqual((await pending).result, result);
});

test("Blender handles expired, crossed, oversized and misdirected replies", async () => {
	const result = { sourceAsset, animation };
	for (const bad of [{ id: "c".repeat(32), result }, { session: "d".repeat(32), result },
		{ action: "inspect", result }, { result: { ...result, sourceAsset: "../wrong.fbx" } }, " ".repeat(65537)]) {
		const { project, respond } = await setup();
		const pending = runBlender(animated, project);
		await respond(bad);
		assert.equal((await pending).code, "BLENDER_PROTOCOL");
	}
	const { project, box } = await setup();
	assert.equal((await runBlender({ ...inspect, timeoutMs: 500 }, project)).code, "BLENDER_TIMEOUT");
	assert.deepEqual(await readdir(box), ["session.json"]);
});

test("Blender serializes clients, forwards refusals and cleans up on cancellation", async () => {
	const { project, wait, respond, box } = await setup();
	const first = runBlender(inspect, project);
	await wait();
	assert.equal((await runBlender(inspect, project)).code, "BLENDER_BUSY");
	await respond({ error: "Select one root." });
	assert.equal((await first).code, "BLENDER_REFUSED");
	const controller = new AbortController();
	const second = runBlender(inspect, project, controller.signal);
	await wait();
	controller.abort();
	assert.equal((await second).code, "CANCELED");
	assert.deepEqual(await readdir(box), ["session.json"]);
});
