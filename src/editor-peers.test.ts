import "./test-temp.js";
import assert from "node:assert/strict";
import { test } from "node:test";
import path from "node:path";
import { runEditorPeers } from "./editor-peers.js";
import type { Obj } from "./player-scenario.js";

const root = path.resolve("MyProject");
const session = "a".repeat(32);
const status = { playing: true, session, tags: ["Host"], commands: [
	{ name: "observe", readOnly: true }, { name: "interact", readOnly: false },
] };
const call = { action: "call", command: "observe", session, pid: 28, tag: "Host" };
const discover = () => [{ project: root, pid: 28 }];

test("editor peers: restrict discovery to the active project and authenticated clone identities", async () => {
	const projects = [root, root + "_clone_0", path.join(root, "Library/VP/mppm1234abcd"),
		root + "_clone_2", root + "_clone_b", path.join(root, "Other"), path.resolve("Unrelated")];
	const visited: number[] = [];
	const result = await runEditorPeers({ action: "list" }, root, undefined, {
		discover: () => projects.map((project, pid) => ({ project, pid: pid + 1 })),
		async probe({ pid, project, kind }) {
			visited.push(pid);
			return { project, pid, kind, origin: pid === 4 ? projects[6] : root };
		},
	});
	assert.deepEqual(visited, [1, 2, 3, 4]);
	assert.deepEqual((result.peers as Obj[]).map(p => p.available), [true, true, true, false]);
});

test("editor peers: reject stale or ambiguous targets, command and tag mismatch before invoking", async () => {
	for (const request of [{ ...call, session: "b".repeat(32) }, { ...call, command: "wrong" },
		{ ...call, pid: 29 }, { ...call, command: "interact" }, { ...call, tag: "Client1" }]) {
		let invoked = false;
		const result = await runEditorPeers(request, root, undefined, { discover, async probe(entry, args) {
			if (args.action === "invoke") invoked = true;
			return { ...entry, ...status };
		} });
		assert.equal(result.success, false);
		assert.equal(invoked, false);
	}
	const ambiguous = await runEditorPeers(call, root, undefined, {
		discover: () => [...discover(), { pid: 28, project: root + "_clone_1" }], probe: async () => assert.fail(),
	});
	assert.equal(ambiguous.code, "PEER_NOT_FOUND");
});

test("editor peers: pin PID, tag and session even on confirmed calls, never replay a lost reply", async () => {
	const requests: Obj[] = [];
	const deps = { discover, async probe(entry: Obj, args: Obj) {
		if (args.action === "status") return { ...entry, ...status };
		requests.push(args);
		if (args.command === "interact") throw new Error("Disconnected");
		return { pid: entry.pid, session, result: 42 };
	} };
	const read = await runEditorPeers(call, root, undefined, deps);
	assert.equal(read.result, 42);
	const write = await runEditorPeers({ ...call, command: "interact", confirm: true }, root, undefined, deps);
	assert.equal(write.code, "PEER_RESULT_UNKNOWN");
	assert.deepEqual(requests, [{ ...call, action: "invoke", confirm: false, args: {} },
		{ ...call, action: "invoke", command: "interact", confirm: true, args: {} }]);
});
