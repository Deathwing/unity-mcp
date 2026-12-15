import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import test from "node:test";
import { runBalance } from "./balance.js";
import { testTempDir } from "./test-temp.js";

test("repeatable simulations compare tuning variants with a shared seed and model", async () => {
	const root = await fs.mkdtemp(path.join(testTempDir, "balance-"));
	const args = { trials: 400, seed: 33, variants: [{ name: "boost", playerDamage: 2 }] };
	const first = await runBalance(args, root);
	const second = await runBalance(args, root);
	assert.equal(first.encounters, 4000);
	assert.equal(first.fingerprint, second.fingerprint);
	assert.deepEqual(first.comparison, second.comparison);
	const results = JSON.parse(await fs.readFile(path.join(root, String(first.evidencePath)), "utf8")).runs;
	assert.ok(results[1].curve[4].winRate.value > results[0].curve[4].winRate.value);
	const third = await runBalance({ ...args, seed: 44 }, root);
	assert.notDeepEqual(first.comparison, third.comparison);
});
test("turn limits, unfunded trials and stipends affect distinct combat and economy measurements", async () => {
	const root = await fs.mkdtemp(path.join(testTempDir, "econ-"));
	const fighter = { health: 1, damage: 1, accuracy: 0 };
	await fs.writeFile(path.join(root, "econ.json"), JSON.stringify({ name: "econ", startingWallet: 0, turnLimit: 2,
		levels: ["locked", "recovered"].map((name, i) => ({ name, player: fighter, enemy: fighter, entryCost: 2, stipend: i * 2, lossReward: 1 })) }));
	const r = await runBalance({ modelPath: "econ.json", trials: 100, maxLockoutRate: .4, minWinRate: .6 }, root);
	const [a, b] = JSON.parse(await fs.readFile(path.join(root, String(r.evidencePath)), "utf8")).runs[0].curve;
	assert.deepEqual([a.capped, a.averageTurns, a.funded, a.gates[1].status], [100, 2, 0, "fail"]);
	assert.deepEqual([b.funded, b.wallet.median, b.gates[0].status, b.gates[1].status], [100, 1, "fail", "pass"]);
	assert.equal(b.coinsPerTrial.net, 1);
	assert.ok(a.winRate.high95 < .05);
});
test("bounded and canceled simulations leave an explicit failure", async () => {
	const root = await fs.mkdtemp(path.join(testTempDir, "limits-"));
	assert.equal((await runBalance({ trials: 100000, variants: Array.from({ length: 8 }, (_, i) => ({ name: "v" + i })) }, root)).success, false);
	assert.equal((await runBalance({ modelPath: "../outside.json" }, root)).success, false);
	assert.equal((await runBalance({ variants: [{ name: "baseline" }] }, root)).success, false);
	const ctrl = new AbortController();
	const pending = runBalance({ trials: 100000 }, root, ctrl.signal);
	setImmediate(() => ctrl.abort());
	assert.equal((await pending).code, "CANCELED");
});
