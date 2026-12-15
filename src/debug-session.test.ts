import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { debugPoints, runDebugSession } from "./debug-session.js";
import { testTempDir } from "./test-temp.js";

test("debugger breakpoint paths resolve only to distinct source locations inside the project", async () => {
	const root = await fs.mkdtemp(path.join(testTempDir, "source-"));
	const external = path.join(testTempDir, "Other.cs");
	await fs.writeFile(external, "");
	await fs.writeFile(path.join(root, "Worker.cs"), "");
	const point = { file: "Worker.cs", line: 42, locals: ["speed"] };
	assert.deepEqual(await debugPoints(root, [point]), [point]);
	await assert.rejects(debugPoints(root, [point, point]), /once/);
	await assert.rejects(debugPoints(root, [{ ...point, file: path.relative(root, external) }]), /selected project/);
	await assert.rejects(debugPoints(root, [{ ...point, file: external }]), /project-relative/);
	await assert.rejects(debugPoints(root, [{ ...point, condition: { local: "speed", op: "lt", value: "bad" } }]), /numeric/);
});

test("debugger controls do not contact the Editor and rejected targets never attach", async () => {
	let pings = 0;
	const bridge = { send: async () => { pings++; }, connectedEditor: null };
	assert.equal((await runDebugSession({ action: "status" }, testTempDir, bridge)).state, "idle");
	await assert.rejects(runDebugSession({ action: "resume" }, testTempDir, bridge), /No debugger session/);
	await assert.rejects(runDebugSession({ action: "start", pid: 1, port: 11 }, testTempDir, bridge));
	await assert.rejects(runDebugSession({ action: "start", exceptionType: "App.Failure" }, testTempDir, bridge), /pid/);
	assert.equal(pings, 0);
	if (process.platform === "win32") {
		await assert.rejects(runDebugSession({ action: "start", pid: 1, exceptionType: "App.Failure" }, testTempDir, bridge), /welcome/);
		assert.equal(pings, 1);
	}
});
