import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { inspectRuntime } from "./runtime-inspect.js";
import { runScenario, type Obj, type PlayerDeps } from "./player-scenario.js";

const host = { pid: 5, processStartedAt: "a" }, guest = { pid: 6, processStartedAt: "b" };
const processes = [host, guest].map((p, i) => ({ ...p, port: 32500 + i, token: "secret" + i }));
const door = { scene: "Cafe", path: "/Door", activeSelf: true, id: "50" };
function fixture(objects: Obj[] = [door], extra: Obj = {}) {
	let frame = 0;
	const deps: PlayerDeps = {
		scan: () => processes,
		hello: async () => ({ commands: [{ name: "player_inspect", builtin: true, readOnly: true }] }),
		call: async args => ({ result: {
			frame: ++frame, nextOffset: null, incomplete: false,
			objects: args.pid === 5 ? objects : [{ ...door, id: "32", activeSelf: false }], ...extra,
		} }),
	};
	return { deps, run: (args: Obj) => inspectRuntime({ ...host, ...args }, testTempDir, undefined, deps) };
}

test("client comparison ignores process-local IDs, projects fields and distinguishes missing from false", async () => {
	const { run } = fixture();
	const result = await run({ compareTo: guest, watch: ["activeSelf", "fields.secret"] });
	assert.equal(result.success, true);
	const timeline = result.timeline as any[];
	assert.deepEqual(timeline[0].differences, [{ scene: "Cafe", path: "/Door", field: "activeSelf", left: true, right: false }]);
	assert.deepEqual(timeline[0].snapshots[0].objects[0].values["fields.secret"], { missing: true });
	assert.ok(!JSON.stringify(result).includes("secret0"));
});

test("ambiguous matches, pages and mismatched builds do not give false agreement", async () => {
	const { deps, run } = fixture([door, { ...door, id: "51" }]);
	assert.equal((await run({ compareTo: guest })).code, "AMBIGUOUS_OBJECT");
	assert.equal((await run({ id: "50", compareTo: guest })).code, "INVALID_ARGS");
	assert.equal((await fixture([door], { nextOffset: 1 }).run({ samples: 2 })).code, "PARTIAL_SNAPSHOT");
	assert.equal((await run({ processStartedAt: "different" })).code, "PLAYER_IDENTITY_MISMATCH");
	deps.hello = async () => ({ commands: [{ name: "player_inspect", builtin: false, readOnly: true }] });
	assert.equal((await run({})).code, "PLAYER_FEATURE_MISSING");
});

test("monitoring reports each actual transition without repeating the initial snapshot", async () => {
	const { deps, run } = fixture();
	let i = 0;
	deps.call = async () => ({ result: { frame: ++i, objects: [{ ...door, position: [1, i, 3] }], nextOffset: null, incomplete: false } });
	const result = await run({ samples: 2, intervalMs: 50, watch: ["position.1"] });
	const frames = result.timeline as any[];
	assert.equal(frames[1].snapshots, undefined);
	assert.deepEqual(frames[1].changes[0][0], { scene: "Cafe", path: "/Door", id: "50", field: "position.1", left: 1, right: 2 });
});

test("a failing scenario can include a separate bounded inspector snapshot", async () => {
	const { deps } = fixture();
	const calls: unknown[] = [];
	const handler = deps.call;
	deps.call = async (args, opts) => { if (args.command === "player_inspect") calls.push(args.params); return handler(args, opts); };
	const result = await runScenario({ ...host, inspectOnFailure: { name: "Door" }, scenario: {
		name: "play", steps: [{ name: "test", command: "player_inspect", expect: [{ path: "objects.0.activeSelf", equals: false }] }],
	} }, testTempDir, false, undefined, deps);
	assert.equal(result.code, "SCENARIO_DIVERGED");
	assert.deepEqual((result.firstFailure as any).snapshots.player.objects, [door]);
	assert.match((result.firstFailure as any).assertionDigest, /^[a-f0-9]{64}$/);
	assert.deepEqual(calls.at(-1), { name: "Door", limit: 4 });
	assert.deepEqual((result.evidence as any).player.inspection.objects, [door]);
});
