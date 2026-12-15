import "./test-temp.js";
import assert from "node:assert/strict";
import test from "node:test";
import { testTempDir } from "./test-temp.js";
import { simulateNetwork } from "./network-simulation.js";
import type { Obj, PlayerDeps } from "./player-scenario.js";

const host = { pid: 72, processStartedAt: "first" }, guest = { pid: 73, processStartedAt: "next" };
const config = { players: { host, guest }, channel: "uplink", durationMs: 100, latencyMs: 50, lossPercent: 1 };
function fixture(onCommand?: (cmd: unknown, pid?: number) => void) {
	const leases = new Map<number, unknown>();
	const commands: string[] = [];
	const deps: PlayerDeps = {
		scan: () => [host, guest].map((p, i) => ({ ...p, port: 4321 + i, token: "secret" + i })),
		hello: async () => ({ commands: [
			{ name: "player_network", builtin: true }, { name: "player_network_status", builtin: true, readOnly: true },
		] }),
		call: async ({ pid, params }) => {
			const action = params?.action;
			commands.push(String(action ?? "status") + pid);
			if (action === "apply") leases.set(pid!, params?.lease);
			if (action === "restore") {
				assert.equal(leases.get(pid!), params?.lease);
				leases.delete(pid!);
			}
			onCommand?.(action, pid);
			return { result: { active: leases.has(pid!), connected: true, callbackErrors: 0, sent: 0 } };
		},
	};
	return { leases, commands, run: (args: Obj = {}, signal?: AbortSignal) =>
		simulateNetwork({ ...config, ...args }, testTempDir, signal, undefined, deps) };
}
test("every channel is checked before conditions apply and no traffic cannot prove a network test", async () => {
	const { commands, leases, run } = fixture();
	const result = await run({ requireTraffic: true });
	assert.equal(result.code, "NO_TRAFFIC");
	assert.equal(result.restored, true);
	assert.equal(leases.size, 0);
	assert.deepEqual(commands, ["status72", "status73", "apply72", "apply73", "restore72", "restore73"]);
});
test("an uncertain application and cancellation both restore every attempted role", async () => {
	for (const cancel of [true, false]) {
		const ctl = new AbortController();
		const { leases, run } = fixture((cmd, pid) => {
			if (pid === 73 && cmd === "apply") {
				if (cancel) ctl.abort(); else throw new Error("no reply");
			}
		});
		const result = await run({}, ctl.signal);
		assert.equal(result.success, false);
		assert.equal(result.restored, true);
		assert.equal(leases.size, 0);
	}
});
test("slow setup never counts as confirmed time under common impairment", async t => {
	let now = 10000;
	t.mock.method(Date, "now", () => now);
	const { leases, run } = fixture(action => { if (action === "apply") now += 45; });
	const result = await run({ timeoutMs: 150 });
	assert.equal(result.code, "TIMEOUT");
	assert.equal(result.restored, true);
	assert.equal(leases.size, 0);
});

test("reject malformed profiles before connecting and report unknown cleanup state", async () => {
	const { run, commands } = fixture(cmd => { if (cmd === "restore") throw new Error("disconnected"); });
	assert.equal((await run({ jitterMs: 51 })).code, "INVALID_ARGS");
	assert.equal((await run({ disconnectMs: 100 })).code, "INVALID_ARGS");
	assert.equal(commands.length, 0);
	const result = await run();
	assert.equal(result.code, "RESTORE_UNCONFIRMED");
	assert.equal(result.restored, false);
});
