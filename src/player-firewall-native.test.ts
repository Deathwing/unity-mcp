import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { inspectWindowsFirewall } from "./player-firewall-native.js";

test("exact-file inspection retains the requested player among stacked alerts", async () => {
	const root = "C:\\Project";
	const target = root + "\\Build\\Player.exe";
	const sibling = root + "\\Older\\Player.exe";
	const base = { publicNetwork: "unchecked", privateNetwork: "checked", domainNetwork: "unknown", supported: true, actionable: true };
	const result = await inspectWindowsFirewall(root, target, async (which, env) => {
		assert.equal(which, "observer");
		assert.deepEqual(env, { UNITY_MCP_FIREWALL_EXECUTABLES: JSON.stringify([target]) });
		const prompts = [sibling, target, "C:\\ProjectBackup\\Player.exe"].map((executablePath, index) => ({
			...base, promptId: String(index).repeat(64), executablePath,
		}));
		return { status: "observed", scope: "classic_desktop", reason: null, prompts, unmatchedCount: 0 };
	});
	assert.equal(result.status, "observed");
	assert.deepEqual(result.prompts.map(p => p.executablePath), [target]);
	assert.equal(result.unmatchedCount, 2);
});

test("rejects exact paths outside the requested project before inspection", async () => {
	let queried = false;
	const result = await inspectWindowsFirewall("C:\\Project", "C:\\Other\\Player.exe", async () => { queried = true; });
	assert.equal(queried, false);
	assert.equal(result.status, "unknown");
});
