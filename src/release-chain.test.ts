import "./test-temp.js";
import assert from "node:assert/strict";
import { once } from "node:events";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { inspectReleasePlayer, releaseActions, releaseEditorEvidence } from "./release-chain.js";
import type { ConnectedEditor } from "./unity-bridge.js";
import type { ServerProcessReport } from "./server-build.js";

test("Editor release evidence requires the welcome to confirm the requested project", () => {
	const project = path.join(os.tmpdir(), "project");
	const other = path.join(os.tmpdir(), "another");
	const connection: ConnectedEditor = {
		project, port: 52999, pid: process.pid, pluginVersion: "1.4.0", unityVersion: "6000.0.0f1",
		scopeSource: null, discoveredVia: "port-file", projectConfirmedByWelcome: true,
	};
	const record = { project, pid: process.pid, port: 52999, token: "secret", pluginVersion: "1.3.0" };
	const verified = releaseEditorEvidence(project, connection, [record]);
	assert.equal(verified.version, "1.4.0");
	assert.equal(verified.verified, true);
	assert.equal(verified.lastReported, undefined);
	const unverified = releaseEditorEvidence(project, { ...connection, projectConfirmedByWelcome: false }, [record]);
	assert.equal(unverified.version, null);
	assert.equal(unverified.verified, false);
	assert.deepEqual(unverified.lastReported, {
		version: "1.3.0", pid: process.pid, port: 52999, source: "portFile", verified: false,
	});
	assert.equal(releaseEditorEvidence(other, connection, [record]).version, null);
	assert.equal(releaseEditorEvidence(other, connection, [record]).lastReported, undefined);
	assert.equal(releaseEditorEvidence(project, null, [record, { ...record, port: 52998 }]).lastReported, undefined);
});

for (const kind of ["matching", "legacy", "wrongPid", "wrongPlayerId", "missingToken"] as const) {
	test(`development player release evidence from a ${kind} endpoint`, async (t) => {
		const playerId = "release-chain-player";
		const token = "test-token";
		const received: string[] = [];
		const server = net.createServer((socket) => {
			socket.setEncoding("utf8");
			let pending = "";
			socket.on("data", (chunk: string) => {
				pending += chunk;
				if (!pending.includes("\n")) return;
				const hello = JSON.parse(pending);
				received.push(hello.type);
				pending = "";
				if (hello.type !== "hello" || hello.token !== token) {
					socket.end();
					return;
				}
				socket.end(JSON.stringify({
					type: "welcome",
					playerId: kind === "wrongPlayerId" ? "another-player" : playerId,
					...(kind !== "legacy" && {
						pid: kind === "wrongPid" ? process.pid + 1 : process.pid,
						packageVersion: "1.3.0",
						buildGuid: "0123456789abcdef0123456789abcdef",
						applicationVersion: "0.12.0",
					}),
				}) + "\n");
			});
		});
		server.listen(0, "127.0.0.1");
		await once(server, "listening");
		t.after(() => new Promise<void>((resolve) => server.close(() => resolve())));

		const port = (server.address() as net.AddressInfo).port;
		const advert = path.join(os.tmpdir(), `unity-mcp-player.12345678.${process.pid}.port`);
		fs.writeFileSync(advert, JSON.stringify({
			port, pid: process.pid, playerId, version: "999.0.0", packageVersion: "999.0.0",
			...(kind !== "missingToken" && { token }),
		}), { mode: 0o600 });
		t.after(() => fs.unlinkSync(advert));
		const result = await inspectReleasePlayer({ pid: process.pid }, undefined);
		assert.equal(JSON.stringify(result).includes(token), false);
		assert.equal(JSON.stringify(result).includes("999.0.0"), false);
		assert.equal(fs.existsSync(advert), true, "diagnostics never prune the discovery file");
		assert.deepEqual(received, kind === "missingToken" ? [] : ["hello"], "only a hello is sent");
		assert.equal(result.verified, kind === "matching");
		assert.equal(result.version, kind === "matching" ? "1.3.0" : null);
		if (kind === "matching") {
			assert.ok("buildGuid" in result && "applicationVersion" in result);
			assert.equal(result.buildGuid, "0123456789abcdef0123456789abcdef");
			assert.equal(result.applicationVersion, "0.12.0");
		} else if (kind === "legacy") {
			assert.equal(result.state, "connected");
		} else {
			assert.equal(result.state, "unverified");
		}
	});
}

test("release actions identify a stale server process, an Editor update and a player rebuild", () => {
	const installed = { version: "1.4.0", bundledEditorPackageVersion: "1.4.0" };
	const processReport: ServerProcessReport = {
		pid: 42, startedAt: "2026-01-01", version: "1.4.0", sourceHash: "before", restartNeeded: true,
		runsFilesOnDisk: false, onDisk: { version: "1.4.0", sourceHash: "after" },
	};
	const editor = { version: "1.3.0", verified: true };
	const player = { version: "1.2.0", verified: true, state: "connected" };
	const actions = releaseActions(installed, processReport, editor, "Update the embedded Editor package.", player);
	assert.deepEqual(actions.map((a) => a.layer), ["server", "editor", "player"]);
	assert.match(actions[0].fix, /restart.*pid 42/i);
	assert.match(actions[2].fix, /After verifying the Editor package is 1.4.0.*rebuild and replace.*1.2.0/);
	assert.deepEqual(releaseActions(installed, null, editor, null, { state: "notRequested", version: null, verified: false }), []);
	const mixed = releaseActions({ ...installed, bundledEditorPackageVersion: "1.3.0" }, null, editor, "Update Editor", player);
	assert.deepEqual(mixed.map((a) => a.layer), ["server"]);
});
