import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { teamParams, TeamQueue } from "./team-relay.js";

test("the relay never carries Editor work, arbitrary commands or implicit broad scopes", () => {
	const args = { action: "claim", actor: "art", resources: ["Assets/A.asset", "123", "-4"] };
	assert.ok(teamParams(args));
	for (const invalid of [{ actor: "" }, { action: "apply" }, { action: "constructor" }, { action: "__proto__" },
		{ action: "check" }, { ttlSeconds: 700 }, { detach: true }, { command: "invoke" }, { run_command: true },
		{ resources: [] }, { resources: ["Assets/../secret"] }, { resources: [123] }, { resources: ["Assets/a:b"] },
		{ resources: ["Assets/a\nnext"] }, { resources: ["Assets/A\\B"] }, { token: "0".repeat(64) }])
		assert.equal(teamParams({ ...args, ...invalid }), false);
	assert.ok(teamParams({ action: "release", actor: "a", token: "a".repeat(64) }));
	assert.ok(!teamParams({ action: "release", actor: "a" }));
});

test("shared inspections reuse one pending call only, keep FIFO ordering and skip cancelled changes", async () => {
	const seen: string[] = [];
	let release!: () => void;
	const paused = new Promise<void>(resolve => { release = resolve; });
	let active = 0;
	const queue = new TeamQueue(async args => {
		assert.equal(++active, 1);
		seen.push(String(args.action));
		await paused;
		active--;
		return seen.length;
	});
	const check = (actor: string) => queue.submit({ action: "check", actor }, () => true);
	const first = check("A"), second = check("B"), third = check("B"), distinct = check("C");
	const stale = queue.submit({ action: "claim", actor: "D", resources: ["123"] }, () => false);
	const after = check("E");
	const dropped = assert.rejects(stale, /expired/);
	release();
	assert.deepEqual(await Promise.all([first,second,third,distinct,after]), [1,2,2,3,4]);
	await dropped;
	assert.deepEqual(seen, ["check", "check", "check", "check"]);
	assert.equal(await check("F"), 5);
});
