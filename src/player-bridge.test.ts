import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as fs from "node:fs";
import { createRequire, syncBuiltinESMExports } from "node:module";
import net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import { test } from "node:test";
import {
	behindSystemLink,
	callPlayer,
	discoverPlayerPortFiles,
	errorFrameDetails,
	listPlayers,
	NEWER_BUILTINS,
	NEWER_INPUT_ACTIONS,
	PlayerCallError,
	PlayerSelectionError,
	provesPidReuse,
	queryProcessIdentities,
	runPlayerCommand,
	scanPlayerPortFiles,
	selectPlayer,
	verifyPlayers,
	type PlayerPortInfo,
	type ProcessIdentity,
	type VerifyOptions,
} from "./player-bridge.js";
import { carriesInlineImage, unityResultToContent } from "./server-core.js";

const player = (overrides: Partial<PlayerPortInfo> = {}): PlayerPortInfo => ({
	port: 52730,
	token: "tok",
	pid: 1234,
	playerId: "player-1234",
	product: "MyGame",
	...overrides,
});

test("selectPlayer picks the only running player", () => {
	const only = player();
	assert.equal(selectPlayer([only]), only);
});

test("selectPlayer matches product case-insensitively", () => {
	const a = player({ product: "GameA", port: 52730 });
	const b = player({ product: "GameB", port: 52731 });
	assert.equal(selectPlayer([a, b], "gameb"), b);
});

test("selectPlayer throws with guidance when nothing runs", () => {
	assert.throws(() => selectPlayer([]), /Development Build/);
});

test("selectPlayer throws on ambiguity without product", () => {
	const a = player({ product: "GameA", port: 52730 });
	const b = player({ product: "GameB", port: 52731 });
	assert.throws(() => selectPlayer([a, b]), /Multiple dev players/);
});

test("selectPlayer throws when product matches nothing", () => {
	assert.throws(() => selectPlayer([player()], "Other"), /No running player matches/);
});

// Two copies of one build: same product, different pid/port/playerId.
const twins = (): PlayerPortInfo[] => [
	player({ pid: 100, port: 52730, playerId: "host" }),
	player({ pid: 200, port: 52731, playerId: "player-200" }),
];

test("selectPlayer refuses to guess between copies of one build (AMBIGUOUS_PLAYER with candidates)", () => {
	const err = (() => {
		try {
			selectPlayer(twins(), { product: "mygame" });
		} catch (e) {
			return e;
		}
		return null;
	})();
	assert.ok(err instanceof PlayerSelectionError);
	assert.equal(err.code, "AMBIGUOUS_PLAYER");
	assert.match(err.message, /pass pid or playerId/);
	assert.deepEqual(err.candidates.map((c) => c.pid), [100, 200]);
	assert.deepEqual(err.candidates.map((c) => c.playerId), ["host", "player-200"]);
	assert.ok(!JSON.stringify(err.candidates).includes("tok"), "candidates never carry the token");
});

test("selectPlayer addresses copies of one build by pid or playerId", () => {
	const [a, b] = twins();
	assert.equal(selectPlayer([a, b], { pid: 200 }), b);
	assert.equal(selectPlayer([a, b], { playerId: "HOST" }), a);
	assert.equal(selectPlayer([a, b], { product: "MyGame", pid: 100 }), a);
});

test("selectPlayer: a selector that matches nothing is PLAYER_NOT_FOUND listing every running player", () => {
	assert.throws(() => selectPlayer(twins(), { pid: 999 }), (e: unknown) =>
		e instanceof PlayerSelectionError && e.code === "PLAYER_NOT_FOUND" && e.candidates.length === 2 && /pid 999/.test(e.message));
	assert.throws(() => selectPlayer(twins(), { pid: 100, playerId: "player-200" }), (e: unknown) =>
		e instanceof PlayerSelectionError && e.code === "PLAYER_NOT_FOUND");
});

// ─── Discovery files ─────────────────────────────────────────────

function tempDir(): string {
	return fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-player-scan-"));
}

function writeJson(dir: string, name: string, value: unknown): string {
	const file = path.join(dir, name);
	fs.writeFileSync(file, JSON.stringify(value));
	return file;
}

test("scanPlayerPortFiles lists every process of one product from its own file", () => {
	const dir = tempDir();
	try {
		writeJson(dir, "unity-mcp-player.0badf00d.100.port", { port: 52730, token: "a", pid: 100, playerId: "host", product: "MyGame", company: "Co" });
		writeJson(dir, "unity-mcp-player.0badf00d.200.port", { port: 52731, token: "b", pid: 200, product: "MyGame", company: "Co" });
		const found = scanPlayerPortFiles({ dir, isAlive: () => true });
		assert.deepEqual(found.map((p) => [p.pid, p.port, p.playerId]), [[100, 52730, "host"], [200, 52731, "player-200"]]);
		assert.equal(found[0].company, "Co");
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("scanPlayerPortFiles prunes only files of dead processes and keeps unreadable ones", () => {
	const dir = tempDir();
	try {
		const live = writeJson(dir, "unity-mcp-player.0badf00d.100.port", { port: 52730, token: "a", pid: 100, product: "MyGame" });
		const dead = writeJson(dir, "unity-mcp-player.0badf00d.300.port", { port: 52732, token: "c", pid: 300, product: "MyGame" });
		const deadLegacy = writeJson(dir, "unity-mcp-player.deadbeef.port", { port: 52733, token: "d", pid: 301, product: "Old" });
		const malformed = path.join(dir, "unity-mcp-player.0badf00d.400.port");
		fs.writeFileSync(malformed, "{ half-written");
		const partial = writeJson(dir, "unity-mcp-player.0badf00d.500.port.tmp", { port: 52734, token: "e", pid: 500 });
		const found = scanPlayerPortFiles({ dir, isAlive: (pid) => pid === 100 || pid === 500 });
		assert.deepEqual(found.map((p) => p.pid), [100]);
		assert.ok(fs.existsSync(live));
		assert.ok(!fs.existsSync(dead), "a dead player's file is deleted");
		assert.ok(!fs.existsSync(deadLegacy), "a dead legacy file is deleted too");
		assert.ok(fs.existsSync(malformed), "an unreadable file is left alone");
		assert.ok(fs.existsSync(partial), "write-then-rename temp files are ignored");
		// prune:false only filters.
		const dead2 = writeJson(dir, "unity-mcp-player.0badf00d.600.port", { port: 52735, token: "f", pid: 600 });
		scanPlayerPortFiles({ dir, isAlive: () => false, prune: false });
		assert.ok(fs.existsSync(dead2));
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("scanPlayerPortFiles still reads legacy per-product files, takes the pid from the name when missing, and dedupes", () => {
	const dir = tempDir();
	try {
		writeJson(dir, "unity-mcp-player.deadbeef.port", { port: 52740, token: "x", pid: 700, product: "Legacy" });
		writeJson(dir, "unity-mcp-player.0badf00d.800.port", { port: 52741, token: "y", product: "NoPidInside" });
		writeJson(dir, "unity-mcp-player.0badf00d.900.port", { port: 52742, token: "z", pid: 900, product: "Dup" });
		writeJson(dir, "unity-mcp-player.feedface.port", { port: 52742, token: "z", pid: 900, product: "Dup" });
		const found = scanPlayerPortFiles({ dir, isAlive: () => true });
		assert.deepEqual(found.map((p) => `${p.product}:${p.pid}:${p.playerId}`).sort(), ["Dup:900:player-900", "Legacy:700:player-700", "NoPidInside:800:player-800"]);
		// Both files of the deduped record are tracked, so pruning it removes both.
		assert.deepEqual(found.find((p) => p.product === "Dup")!.files!.map((f) => path.basename(f)).sort(), ["unity-mcp-player.0badf00d.900.port", "unity-mcp-player.feedface.port"]);
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("scanPlayerPortFiles skips another account's discovery file unread, and never prunes it", () => {
	const dir = tempDir();
	try {
		const file = writeJson(dir, "unity-mcp-player.0badf00d.100.port", { port: 52730, token: "planted", pid: 100, product: "SpaceGame" });
		const owner = fs.statSync(file).uid; // 0 on Windows, where the default checks no owner
		assert.deepEqual(scanPlayerPortFiles({ dir, isAlive: () => true, uid: owner }).map((p) => p.token), ["planted"], "this account's file is read");
		assert.deepEqual(scanPlayerPortFiles({ dir, isAlive: () => true, uid: owner + 1 }), [], "another account's file is skipped");
		scanPlayerPortFiles({ dir, isAlive: () => false, uid: owner + 1 });
		assert.ok(fs.existsSync(file), "kept even when its pid is dead: it was never read");
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

// A guard, not a test of the owner checks: the scan skipped links and FIFOs before it checked owners.
test("scanPlayerPortFiles never follows, reads or prunes a link or a FIFO named like a discovery file", { skip: process.platform === "win32" && "links need privileges and FIFOs do not exist on Windows" }, () => {
	const dir = tempDir();
	try {
		const target = writeJson(dir, "elsewhere.json", { port: 52731, token: "linked", pid: 999_999 });
		const link = path.join(dir, "unity-mcp-player.0badf00d.999999.port");
		fs.symlinkSync(target, link);
		const fifo = path.join(dir, "unity-mcp-player.0badf00e.200.port");
		const fifoMade = child_process.spawnSync("mkfifo", [fifo]).status === 0;
		// Every pid counts as dead: a scan that read these entries would prune them.
		assert.deepEqual(scanPlayerPortFiles({ dir, isAlive: () => false }), [], "skipped without blocking");
		assert.ok(fs.lstatSync(link).isSymbolicLink(), "the link is not pruned");
		assert.ok(fs.existsSync(target), "nor is its target");
		if (fifoMade) assert.ok(fs.lstatSync(fifo).isFIFO(), "the FIFO is not pruned");
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

/**
 * Runs `body` while fs.lstatSync reports `fake(stats)` for `file`: what a scan sees when the entry
 * is swapped between its lstat and its open. player-bridge.ts reads node:fs through its ESM
 * namespace, which syncBuiltinESMExports refreshes from the CommonJS module object patched here.
 */
function withSwappedLstat<T>(file: string, fake: (stats: fs.Stats) => fs.Stats, body: () => T): T {
	const nodeFs = createRequire(import.meta.url)("node:fs") as { lstatSync: typeof fs.lstatSync };
	const real = nodeFs.lstatSync;
	nodeFs.lstatSync = ((p: fs.PathLike, ...rest: unknown[]) => {
		const stats = (real as (...args: unknown[]) => fs.Stats).call(nodeFs, p, ...rest);
		return path.resolve(String(p)) === path.resolve(file) ? fake(stats) : stats;
	}) as unknown as typeof fs.lstatSync;
	syncBuiltinESMExports();
	try {
		return body();
	} finally {
		nodeFs.lstatSync = real;
		syncBuiltinESMExports();
	}
}

test("scanPlayerPortFiles checks the owner again on the opened file, not only before opening it", () => {
	const dir = tempDir();
	try {
		const file = writeJson(dir, "unity-mcp-player.0badf00d.100.port", { port: 52730, token: "swapped", pid: 100, product: "SpaceGame" });
		const other = fs.statSync(file).uid + 1;
		// The lstat says the scanning account owns the file; the file actually opened is another account's.
		const asOthers = (stats: fs.Stats) => Object.assign(stats, { uid: other });
		assert.deepEqual(withSwappedLstat(file, asOthers, () => scanPlayerPortFiles({ dir, isAlive: () => true, uid: other })), [], "not read");
		withSwappedLstat(file, asOthers, () => scanPlayerPortFiles({ dir, isAlive: () => false, uid: other }));
		assert.ok(fs.existsSync(file), "not pruned either");
		// Unswapped, the same file is read: the skip above came from the second check.
		assert.deepEqual(scanPlayerPortFiles({ dir, isAlive: () => true, uid: other - 1 }).map((p) => p.token), ["swapped"]);
	} finally {
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

test("scanPlayerPortFiles opens without blocking, so a FIFO swapped in after the lstat cannot hang it", { skip: process.platform === "win32" && "FIFOs do not exist on Windows" }, (t) => {
	const dir = tempDir();
	const fifo = path.join(dir, "unity-mcp-player.0badf00d.200.port");
	if (child_process.spawnSync("mkfifo", [fifo]).status !== 0) {
		fs.rmSync(dir, { recursive: true, force: true });
		t.skip("mkfifo is not available");
		return;
	}
	const regular = fs.lstatSync(writeJson(dir, "elsewhere.json", { port: 52730, token: "regular", pid: 200 }));
	// A blocking open would wait for a writer. This one comes after 3 s, so a regression fails the
	// timing assertion below instead of hanging the run.
	const writer = child_process.spawn("sh", ["-c", 'sleep 3; exec 3>"$1"', "sh", fifo], { stdio: "ignore" });
	try {
		const started = Date.now();
		const found = withSwappedLstat(fifo, () => regular, () => scanPlayerPortFiles({ dir, isAlive: () => false }));
		assert.ok(Date.now() - started < 2000, "the open did not wait for a writer");
		assert.deepEqual(found, [], "the opened entry is not a regular file");
		assert.ok(fs.lstatSync(fifo).isFIFO(), "and is not pruned");
	} finally {
		writer.kill();
		fs.rmSync(dir, { recursive: true, force: true });
	}
});

// ─── Protocol ────────────────────────────────────────────────────

interface FakePlayer {
	port: number;
	calls: Array<Record<string, unknown>>;
	/** Every token a hello carried, accepted or not. */
	hellos: string[];
	close: () => void;
}

/** Minimal fake PlayerBridge server speaking the hello/welcome/tool_call protocol. */
function startFakePlayer(options: {
	token: string;
	product?: string;
	playerId?: string;
	commandResult?: unknown;
	commandError?: string;
	commandErrorCode?: string;
	reply?: (msg: Record<string, unknown>) => unknown;
	/** Accept connections but never answer (a paused player). */
	silent?: boolean;
	/** Hang up on a tool_call without answering (the player died mid-command). */
	dropOnCommand?: boolean;
	/** A whole reply frame (merged with the call's id) instead of {id, result}. */
	frame?: (msg: Record<string, unknown>) => Record<string, unknown>;
}): Promise<FakePlayer> {
	return new Promise((resolve) => {
		const calls: Array<Record<string, unknown>> = [];
		const hellos: string[] = [];
		const sockets = new Set<net.Socket>();
		const server = net.createServer((socket) => {
			sockets.add(socket);
			socket.on("close", () => sockets.delete(socket));
			socket.on("error", () => {});
			socket.setEncoding("utf-8");
			let buffer = "";
			let authenticated = false;
			socket.on("data", (data: string) => {
				buffer += data;
				let idx = buffer.indexOf("\n");
				while (idx >= 0) {
					const line = buffer.slice(0, idx).trim();
					buffer = buffer.slice(idx + 1);
					idx = buffer.indexOf("\n");
					if (!line) continue;
					const msg = JSON.parse(line);
					if (msg.type === "hello") hellos.push(String(msg.token));
					if (options.silent) continue;
					if (!authenticated) {
						if (msg.type !== "hello" || msg.token !== options.token) {
							socket.destroy();
							return;
						}
						authenticated = true;
						socket.write(JSON.stringify({
							type: "welcome",
							product: options.product ?? "FakeGame",
							...(options.playerId && { playerId: options.playerId, protocol: 2 }),
							unityVersion: "6000.4.0f1",
							platform: "WindowsPlayer",
							commands: options.playerId
								? [{ name: "player_info", description: "info", builtin: true }, { name: "give_coins", description: "coins", builtin: false }]
								: [{ name: "player_info", description: "info" }],
						}) + "\n");
						continue;
					}
					if (msg.type === "tool_call") {
						calls.push(msg);
						if (options.dropOnCommand) {
							socket.destroy();
							return;
						}
						const reply = options.frame
							? { ...options.frame(msg), id: msg.id }
							: options.reply
							? { id: msg.id, result: options.reply(msg) }
							: options.commandError !== undefined
								? { id: msg.id, error: options.commandError, ...(options.commandErrorCode && { code: options.commandErrorCode }) }
								: { id: msg.id, result: options.commandResult ?? { ok: true } };
						socket.write(JSON.stringify(reply) + "\n");
					}
				}
			});
		});
		server.listen(0, "127.0.0.1", () => {
			const port = (server.address() as net.AddressInfo).port;
			resolve({
				port,
				calls,
				hellos,
				close: () => {
					for (const s of sockets) s.destroy();
					server.close();
				},
			});
		});
	});
}

test("callPlayer handshakes and returns the welcome for discovery (tool=null)", async () => {
	const fake = await startFakePlayer({ token: "secret" });
	try {
		const { welcome } = await callPlayer(player({ port: fake.port, token: "secret" }), null);
		assert.equal(welcome.product, "FakeGame");
		assert.equal(welcome.commands?.[0]?.name, "player_info");
	} finally {
		fake.close();
	}
});

test("callPlayer invokes a command, forwards its timeout and returns the result", async () => {
	const fake = await startFakePlayer({ token: "secret", commandResult: { fps: 60 } });
	try {
		const { result } = await callPlayer(player({ port: fake.port, token: "secret" }), "player_info", { a: 1 }, 7_000);
		assert.deepEqual(result, { fps: 60 });
		assert.equal(fake.calls[0].timeoutMs, 7_000);
		assert.deepEqual(fake.calls[0].params, { a: 1 });
	} finally {
		fake.close();
	}
});

test("callPlayer surfaces command errors (and their code) without throwing", async () => {
	const fake = await startFakePlayer({ token: "secret", commandError: "main loop stalled", commandErrorCode: "PLAYER_MAIN_THREAD_STALLED" });
	try {
		const { error, errorCode } = await callPlayer(player({ port: fake.port, token: "secret" }), "nope");
		assert.match(error ?? "", /stalled/);
		assert.equal(errorCode, "PLAYER_MAIN_THREAD_STALLED");
	} finally {
		fake.close();
	}
});

test("runPlayerCommand forwards a thrown command's diagnostics (exception type, HResult, chain, stack)", async () => {
	const chain = [
		{ type: "System.Reflection.TargetInvocationException", message: "Exception has been thrown by the target of an invocation.", hResult: -2146232828 },
		{ type: "System.IO.IOException", message: "Der Prozess kann nicht auf die Datei zugreifen", hResult: -2147024864, win32Error: 32, ioError: "sharing_violation", headline: true },
	];
	const fake = await startFakePlayer({
		token: "secret",
		playerId: "host",
		frame: () => ({
			error: "IOException: Der Prozess kann nicht auf die Datei zugreifen",
			exceptionType: "System.IO.IOException",
			hResult: -2147024864,
			hResultHex: "0x80070020",
			win32Error: 32,
			ioError: "sharing_violation",
			stackTrace: "at Game.Save () [0x00000] in Save.cs:12",
			exceptionChain: chain,
			// A player frame can never replace the envelope's own fields.
			success: true,
			command: "spoofed",
			availableCommands: ["spoofed"],
		}),
	});
	try {
		const res = await runPlayerCommand({ command: "give_coins" }, { scan: () => [player({ port: fake.port, token: "secret", playerId: "host" })] }) as Record<string, unknown>;
		assert.equal(res.success, false);
		assert.equal(res.command, "give_coins");
		assert.match(String(res.error), /^IOException: /);
		assert.equal(res.code, "PLAYER_COMMAND_FAILED", "an unexpected exception gets the generic player code");
		assert.equal(res.exceptionType, "System.IO.IOException");
		assert.equal(res.hResult, -2147024864);
		assert.equal(res.hResultHex, "0x80070020");
		assert.equal(res.win32Error, 32);
		assert.equal(res.ioError, "sharing_violation");
		assert.match(String(res.stackTrace), /Save\.cs:12/);
		assert.deepEqual(res.exceptionChain, chain);
		assert.deepEqual(res.availableCommands, ["player_info", "give_coins"]);
	} finally {
		fake.close();
	}
});

test("errorFrameDetails keeps everything but the protocol fields", () => {
	assert.equal(errorFrameDetails({ id: "1", type: "x", error: "e", code: "C" }), undefined);
	assert.deepEqual(errorFrameDetails({ id: "1", error: "e", hint: "h", exceptionType: "T" }), { hint: "h", exceptionType: "T" });
});

test("callPlayer rejects on bad token (connection closed)", async () => {
	const fake = await startFakePlayer({ token: "secret" });
	try {
		await assert.rejects(
			callPlayer(player({ port: fake.port, token: "wrong" }), "player_info", {}, 5_000),
			(e: unknown) => e instanceof PlayerCallError && e.kind === "closed" && !e.commandSent && /token/i.test(e.message),
		);
	} finally {
		fake.close();
	}
});

test("callPlayer rejects fast when nothing listens on the port", async () => {
	await assert.rejects(
		callPlayer(player({ port: 1, token: "x" }), "player_info", {}, 5_000),
		(e: unknown) => e instanceof PlayerCallError && e.kind === "refused" && !e.commandSent && /Could not reach the player bridge/.test(e.message),
	);
});

test("callPlayer tells a dropped command (outcome unknown) from a timed-out handshake (nothing sent)", async () => {
	const dropping = await startFakePlayer({ token: "secret", dropOnCommand: true });
	const silent = await startFakePlayer({ token: "secret", silent: true });
	try {
		await assert.rejects(callPlayer(player({ port: dropping.port, token: "secret" }), "player_info", {}, 5_000),
			(e: unknown) => e instanceof PlayerCallError && e.kind === "closed" && e.commandSent && /outcome is unknown/.test(e.message));
		await assert.rejects(callPlayer(player({ port: silent.port, token: "secret" }), "player_info", {}, 200),
			(e: unknown) => e instanceof PlayerCallError && e.kind === "timeout" && !e.commandSent && /nothing was sent/.test(e.message));
	} finally {
		dropping.close();
		silent.close();
	}
});

// ─── Two instances of one build, end to end ──────────────────────

async function startTwins(reply?: (who: string, msg: Record<string, unknown>) => unknown): Promise<{ players: PlayerPortInfo[]; fakes: FakePlayer[]; close: () => void }> {
	const host = await startFakePlayer({ token: "tok-host", product: "SpaceGame", playerId: "host", reply: reply && ((m) => reply("host", m)) });
	const client = await startFakePlayer({ token: "tok-client", product: "SpaceGame", playerId: "player-200", reply: reply && ((m) => reply("client", m)) });
	return {
		players: [
			{ port: host.port, token: "tok-host", pid: 100, playerId: "host", product: "SpaceGame" },
			{ port: client.port, token: "tok-client", pid: 200, playerId: "player-200", product: "SpaceGame" },
		],
		fakes: [host, client],
		close: () => {
			host.close();
			client.close();
		},
	};
}

test("runPlayerCommand routes to the selected copy by pid or playerId", async () => {
	const t = await startTwins((who) => ({ who }));
	try {
		const scan = () => t.players;
		const byPid = await runPlayerCommand({ command: "player_info", pid: 200 }, { scan }) as Record<string, unknown>;
		assert.deepEqual(byPid.result, { who: "client" });
		assert.equal(byPid.pid, 200);
		assert.equal(byPid.playerId, "player-200");
		const byId = await runPlayerCommand({ command: "player_info", playerId: "host", product: "SpaceGame" }, { scan }) as Record<string, unknown>;
		assert.deepEqual(byId.result, { who: "host" });
		assert.equal(t.fakes[0].calls.length, 1);
		assert.equal(t.fakes[1].calls.length, 1);
	} finally {
		t.close();
	}
});

test("runPlayerCommand with only a shared product fails AMBIGUOUS_PLAYER and calls nobody", async () => {
	const t = await startTwins();
	try {
		const res = await runPlayerCommand({ command: "player_info", product: "SpaceGame" }, { scan: () => t.players }) as Record<string, unknown>;
		assert.equal(res.success, false);
		assert.equal(res.code, "AMBIGUOUS_PLAYER");
		assert.deepEqual((res.candidates as Array<{ pid: number }>).map((c) => c.pid), [100, 200]);
		assert.ok(!JSON.stringify(res).includes("tok-"), "no token in the error");
		assert.equal(t.fakes[0].calls.length + t.fakes[1].calls.length, 0);
		// Back-compat: product alone is fine when exactly one player has it.
		const single = await runPlayerCommand({ command: "player_info", product: "SpaceGame" }, { scan: () => [t.players[1]] }) as Record<string, unknown>;
		assert.equal(single.success, undefined);
		assert.equal(single.pid, 200);
	} finally {
		t.close();
	}
});

test("runPlayerCommand flags structured command failures and resolves a relative capture path", async () => {
	const t = await startTwins((_who, msg) => {
		const params = msg.params as Record<string, unknown>;
		return msg.tool === "player_capture"
			? { echoedPath: params.outputPath }
			: { error: "No UI Toolkit element matches the selector.", code: "ELEMENT_NOT_FOUND", hint: "player_ui_query" };
	});
	try {
		const scan = () => t.players;
		const failed = await runPlayerCommand({ command: "player_ui_click", params: { text: "Nope" }, pid: 100 }, { scan }) as Record<string, unknown>;
		assert.equal(failed.success, false);
		assert.equal(failed.code, "ELEMENT_NOT_FOUND");
		assert.equal(failed.pid, 100);
		const base = path.resolve(os.tmpdir(), "proj");
		const captured = await runPlayerCommand({ command: "player_capture", params: { outputPath: "Shots/a.png" }, pid: 100 }, { scan, baseDir: base }) as Record<string, unknown>;
		assert.deepEqual(captured.result, { echoedPath: path.join(base, "Shots", "a.png") });
	} finally {
		t.close();
	}
});

test("player_capture_burst: relative outputDir is resolved and the timeout covers the burst", async () => {
	const fake = await startFakePlayer({ token: "secret", reply: (msg) => ({ echoedDir: (msg.params as Record<string, unknown>).outputDir, frames: [] }) });
	try {
		const scan = () => [player({ port: fake.port, token: "secret" })];
		const base = path.resolve(os.tmpdir(), "proj");
		const r = await runPlayerCommand({ command: "player_capture_burst", params: { outputDir: "Library/bursts", maxSeconds: 30 } }, { scan, baseDir: base }) as Record<string, unknown>;
		assert.deepEqual((r.result as Record<string, unknown>).echoedDir, path.join(base, "Library", "bursts"));
		assert.equal(fake.calls[0].timeoutMs, 45_000, "maxSeconds*1000 + 15 s when no timeoutMs is given");
		await runPlayerCommand({ command: "player_capture_burst", params: { outputDir: base }, timeoutMs: 5_000 }, { scan });
		assert.equal(fake.calls[1].timeoutMs, 5_000, "an explicit timeoutMs is kept (the player cuts the burst short to fit)");
		await runPlayerCommand({ command: "player_capture_burst", params: { outputDir: base } }, { scan });
		assert.equal(fake.calls[2].timeoutMs, 30_000, "default maxSeconds 10 → never below the usual 30 s");
		await runPlayerCommand({ command: "player_info" }, { scan });
		assert.equal(fake.calls[3].timeoutMs, 30_000);
	} finally {
		fake.close();
	}
});

test("player_capture_burst on an older build is PLAYER_FEATURE_MISSING with a rebuild hint", async () => {
	const fake = await startFakePlayer({ token: "secret", commandError: "Unknown player command: player_capture_burst. Available: player_info, player_capture" });
	try {
		const scan = () => [player({ port: fake.port, token: "secret" })];
		const r = await runPlayerCommand({ command: "player_capture_burst", params: { outputDir: os.tmpdir() } }, { scan }) as Record<string, unknown>;
		assert.equal(r.success, false);
		assert.equal(r.code, "PLAYER_FEATURE_MISSING");
		assert.match(String(r.hint), /Rebuild the development player/);
		const other = await runPlayerCommand({ command: "give_coins" }, { scan }) as Record<string, unknown>;
		assert.equal(other.code, "PLAYER_COMMAND_FAILED", "a project command missing is not a package feature, but the failure still has a code");
	} finally {
		fake.close();
	}
});

test("the protocol-3 UI commands on an older build are PLAYER_FEATURE_MISSING too", async () => {
	const fake = await startFakePlayer({ token: "secret", commandError: "Unknown player command: player_ui_key. Available: player_info, player_ui_click" });
	try {
		const scan = () => [player({ port: fake.port, token: "secret" })];
		for (const command of ["player_ui_scroll", "player_ui_key", "player_ui_pointer", "player_input_actions"]) {
			assert.ok(NEWER_BUILTINS.has(command), command);
			const r = await runPlayerCommand({ command }, { scan }) as Record<string, unknown>;
			assert.equal(r.success, false, command);
			assert.equal(r.code, "PLAYER_FEATURE_MISSING", command);
			assert.match(String(r.hint), new RegExp(`Rebuild the development player.*${command}`), command);
		}
	} finally {
		fake.close();
	}
});

test("a successful project command may return an empty error without repeating the mutation", async () => {
	const grant = { granted: true, before: 0, after: 12, error: "" };
	const fake = await startFakePlayer({ token: "secret", commandResult: grant });
	try {
		const reply = await runPlayerCommand({ command: "profile_test_boxes", params: { count: 12 } },
			{ scan: () => [player({ port: fake.port, token: "secret" })] }) as Record<string, unknown>;
		assert.notEqual(reply.success, false);
		assert.deepEqual(reply.result, grant);
		assert.notEqual(unityResultToContent(reply).isError, true);
		assert.equal(fake.calls.length, 1);
	} finally {
		fake.close();
	}
});

test("an explicit project-command failure survives an empty error", async () => {
	const fake = await startFakePlayer({ token: "secret", commandResult: { success: false, error: "", code: "SAVE_FAILED" } });
	try {
		const reply = await runPlayerCommand({ command: "profile_test_boxes" },
			{ scan: () => [player({ port: fake.port, token: "secret" })] }) as Record<string, unknown>;
		assert.equal(reply.success, false);
		assert.equal(reply.code, "SAVE_FAILED");
	} finally {
		fake.close();
	}
});

test("a structured burst failure maps to success:false with its code", async () => {
	const fake = await startFakePlayer({ token: "secret", commandResult: { error: "A capture burst is already running (burst-1).", code: "BURST_ACTIVE", burstId: "burst-1" } });
	try {
		const r = await runPlayerCommand({ command: "player_capture_burst", params: { outputDir: os.tmpdir() } }, { scan: () => [player({ port: fake.port, token: "secret" })] }) as Record<string, unknown>;
		assert.equal(r.success, false);
		assert.equal(r.code, "BURST_ACTIVE");
		assert.equal(r.burstId, "burst-1");
	} finally {
		fake.close();
	}
});

test("player_capture telemetry on an older build that ignores it comes back with a warning", async () => {
	const fake = await startFakePlayer({ token: "secret", commandResult: { ok: true, width: 4, height: 4 } });
	try {
		const scan = () => [player({ port: fake.port, token: "secret" })];
		const r = await runPlayerCommand({ command: "player_capture", params: { telemetry: { command: "phase" } } }, { scan }) as Record<string, unknown>;
		assert.match(String(r.warning), /predates player_capture telemetry/);
		const plain = await runPlayerCommand({ command: "player_capture" }, { scan }) as Record<string, unknown>;
		assert.equal(plain.warning, undefined);
	} finally {
		fake.close();
	}
});

test("player_ui_key typeText on an older build: a warning when it was ignored, PLAYER_FEATURE_MISSING when it was all", async () => {
	const fake = await startFakePlayer({
		token: "secret",
		frame: (msg) => {
			const params = msg.params as Record<string, unknown>;
			if (params.key === undefined && params.navigate === undefined)
				return { error: "Pass key (e.g. \"tab\", \"enter\", \"a\"), navigate (next|previous|up|down|left|right), submit:true or cancel:true.", code: "INVALID_ARGS" };
			// "end" stands for a current build here: its answers name where the keys went (sentTo).
			if (params.key === "end") return { result: { ok: true, outcome: "applied", sentTo: "Menu:#search/#unity-text-input" } };
			// An older build reports the focused control: a TextField for "x", a Button otherwise.
			const focusedBefore = params.key === "x" ? "Menu:VisualElement#root/TextField#search" : "Menu:VisualElement#root/Button#play";
			return { result: { ok: true, outcome: "dispatched", target: null, focusedBefore } };
		},
	});
	try {
		const scan = () => [player({ port: fake.port, token: "secret" })];
		const ignored = await runPlayerCommand({ command: "player_ui_key", params: { key: "a", typeText: "storm" } }, { scan }) as Record<string, unknown>;
		assert.match(String(ignored.warning), /predates player_ui_key typeText/);
		assert.match(String(ignored.warning), /typeText was ignored; only the other keys \/ navigation in this call were sent/);
		assert.deepEqual(ignored.result, { ok: true, outcome: "dispatched", target: null, focusedBefore: "Menu:VisualElement#root/Button#play" });
		const navigateOnly = await runPlayerCommand({ command: "player_ui_key", params: { navigate: "next", typeText: "storm" } }, { scan }) as Record<string, unknown>;
		assert.match(String(navigateOnly.warning), /typeText was ignored/, "also when no key was sent");
		const alone = await runPlayerCommand({ command: "player_ui_key", params: { typeText: "storm" } }, { scan }) as Record<string, unknown>;
		assert.deepEqual([alone.success, alone.code], [false, "PLAYER_FEATURE_MISSING"]);
		assert.match(String(alone.hint), /Rebuild the development player.*player_ui_key typeText/);
		const current = await runPlayerCommand({ command: "player_ui_key", params: { typeText: "storm", key: "end" } }, { scan }) as Record<string, unknown>;
		assert.equal(current.warning, undefined);
		const noText = await runPlayerCommand({ command: "player_ui_key", params: {} }, { scan }) as Record<string, unknown>;
		assert.equal(noText.code, "INVALID_ARGS", "without typeText the old answer is an ordinary argument error");
		const plainKey = await runPlayerCommand({ command: "player_ui_key", params: { key: "tab" } }, { scan }) as Record<string, unknown>;
		assert.equal(plainKey.warning, undefined, "a key to a Button works on an older build too");
		// A plain key into a focused TextField reached the field, never its text editor: typed nothing.
		const intoField = await runPlayerCommand({ command: "player_ui_key", params: { key: "x" } }, { scan }) as Record<string, unknown>;
		assert.match(String(intoField.warning), /predates text-field key delivery/);
	} finally {
		fake.close();
	}
});

test("listPlayers lists both copies with identity, shares their command list and hints at pid/playerId", async () => {
	const t = await startTwins();
	try {
		const listed = await listPlayers({ scan: () => t.players }) as { players: Array<Record<string, unknown>>; hint?: string };
		assert.equal(listed.players.length, 2);
		assert.deepEqual(listed.players.map((p) => [p.playerId, p.pid, p.product]), [["host", 100, "SpaceGame"], ["player-200", 200, "SpaceGame"]]);
		assert.ok(Array.isArray(listed.players[0].commands));
		assert.equal(listed.players[1].commandsSameAs, "host");
		assert.match(listed.hint ?? "", /pid or playerId/);
		assert.ok(!JSON.stringify(listed).includes("tok-"), "tokens are never listed");
	} finally {
		t.close();
	}
});

test("a player_capture result renders as an MCP image block", () => {
	const png = "iVBORw0KGgo".padEnd(120, "A");
	const res = { playerId: "host", pid: 100, command: "player_capture", result: { image: png, format: "png", encoding: "base64", width: 640, height: 400 } };
	assert.ok(carriesInlineImage(res));
	assert.ok(!carriesInlineImage({ result: { ok: true } }));
	const content = unityResultToContent(res).content;
	assert.equal(content[0].type, "image");
	assert.ok(content[1].type === "text" && content[1].text.includes("\"width\":640") && !content[1].text.includes(png));
});

// ─── Verification: dead, reused and replaced discovery records ───

/** A loopback port nothing listens on (bound, then released). */
async function refusedPort(): Promise<number> {
	const server = net.createServer();
	await new Promise<void>((r) => server.listen(0, "127.0.0.1", () => r()));
	const port = (server.address() as net.AddressInfo).port;
	await new Promise<void>((r) => server.close(() => r()));
	return port;
}

const at = (minutes: number) => new Date(Date.UTC(2026, 9, 17, 12, minutes)).toISOString();

/** Writes one per-process discovery file per record and returns a scan of the directory. */
function discoveryDir(records: Array<Partial<PlayerPortInfo> & { port: number; pid: number }>): { dir: string; file: (pid: number) => string; scan: () => PlayerPortInfo[] } {
	const dir = tempDir();
	const file = (pid: number) => path.join(dir, `unity-mcp-player.0badf00d.${pid}.port`);
	for (const r of records) fs.writeFileSync(file(r.pid), JSON.stringify({ product: "SpaceGame", protocol: 2, ...r }));
	return { dir, file, scan: () => scanPlayerPortFiles({ dir, isAlive: () => true, prune: false }) };
}

/** OS identity stub: every pid started at `createdAt` (and records which pids were asked about). */
function identityStub(created: Record<number, string>, asked: number[][] = []) {
	return async (pids: number[]) => {
		asked.push([...pids].sort());
		return new Map<number, ProcessIdentity>(pids.filter((p) => created[p]).map((p) => [p, { createdAtMs: Date.parse(created[p]), executable: "C:\\Program Files\\msedgewebview2.exe" }]));
	};
}

type Listing = { players: Array<Record<string, unknown>>; stalePlayers?: Array<Record<string, unknown>>; hint?: string };

test("listPlayers handshakes only the newest record per port: older records and reused pids are stale, pruned, and their tokens never sent", async () => {
	const live = await startFakePlayer({ token: "live", product: "SpaceGame", playerId: "player-100" });
	const closed = await refusedPort();
	const d = discoveryDir([
		{ port: live.port, pid: 100, token: "live", startedAt: at(30) },
		{ port: live.port, pid: 101, token: "dead1", startedAt: at(10) },
		{ port: live.port, pid: 102, token: "dead2", startedAt: at(20) },
		{ port: closed, pid: 103, token: "dead3", startedAt: at(5) },
	]);
	const asked: number[][] = [];
	try {
		const listed = await listPlayers({ scan: d.scan, verify: { isAlive: () => true, identity: identityStub({ 103: at(40) }, asked) } }) as Listing;
		assert.deepEqual(listed.players.map((p) => [p.pid, p.state]), [[100, "live"]]);
		assert.ok(typeof listed.players[0].verifiedAt === "string");
		assert.deepEqual(listed.stalePlayers!.map((p) => [p.pid, p.reason, p.pruned]), [
			[101, "port_taken_by_newer_player", true],
			[102, "port_taken_by_newer_player", true],
			[103, "pid_reused", true],
		]);
		assert.match(String(listed.stalePlayers![2].detail), /msedgewebview2\.exe/);
		assert.equal(listed.hint, undefined, "one live player: no 'Several players share a product' hint");
		assert.deepEqual(live.hellos, ["live"], "the live player never sees a stale token");
		assert.deepEqual(asked, [[103]], "the OS is asked only about records whose handshake failed");
		assert.ok(fs.existsSync(d.file(100)));
		for (const pid of [101, 102, 103]) assert.ok(!fs.existsSync(d.file(pid)), `pid ${pid}'s file is pruned`);
		assert.ok(!JSON.stringify(listed).includes("dead"), "no token is listed");
	} finally {
		live.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("listPlayers with only dead records: players is empty, the hint says nothing answered and suggests no pid/playerId", async () => {
	const closed = await refusedPort();
	// The reported shape: four historical records, all on one port, every pid reused by another program.
	const d = discoveryDir([31072, 47064, 81796, 107216].map((pid, i) => ({ port: closed, pid, token: `t${pid}`, startedAt: at(i) })));
	try {
		const listed = await listPlayers({ scan: d.scan, verify: { isAlive: () => true, identity: identityStub({ 107216: at(50) }) } }) as Listing;
		assert.deepEqual(listed.players, []);
		assert.equal(listed.stalePlayers!.length, 4);
		assert.match(listed.hint ?? "", /No running development player answered: 4 stale discovery records/);
		assert.doesNotMatch(listed.hint ?? "", /Several|pid or playerId/);
	} finally {
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("a refused record whose pid is alive and not proven reused stays listed as unreachable, keeps its file, and counts in the shared-product hint", async () => {
	const live = await startFakePlayer({ token: "live", product: "SpaceGame", playerId: "host" });
	const closed = await refusedPort();
	const d = discoveryDir([
		{ port: live.port, pid: 100, token: "live", playerId: "host", startedAt: at(30) },
		// Same process start as its bridge: a paused or wedged player, not a reused pid.
		{ port: closed, pid: 200, token: "paused", startedAt: at(20) },
	]);
	try {
		const listed = await listPlayers({ scan: d.scan, verify: { isAlive: () => true, identity: identityStub({ 200: at(19) }) } }) as Listing;
		assert.deepEqual(listed.players.map((p) => [p.pid, p.state, p.reason ?? null]), [[100, "live", null], [200, "unreachable", "endpoint_refused"]]);
		assert.equal(listed.stalePlayers, undefined);
		assert.ok(fs.existsSync(d.file(200)), "never pruned on a refused connection alone");
		assert.match(listed.hint ?? "", /SpaceGame ×2: live, unreachable/);

		// Identity unavailable: still kept, and the detail says why.
		const unknown = await listPlayers({ scan: d.scan, verify: { isAlive: () => true, identity: async () => null } }) as Listing;
		assert.equal(unknown.players[1].state, "unreachable");
		assert.match(String(unknown.players[1].error), /identity unavailable/);
		assert.match(String(unknown.players[1].lastVerifiedAt ?? "none"), /none/, "never verified by this process");
		assert.ok(fs.existsSync(d.file(200)));
	} finally {
		live.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("a player that accepts but never answers is unresponsive and never pruned while its process lives, even with a quiet heartbeat", async () => {
	const silent = await startFakePlayer({ token: "tok", silent: true });
	// A player frozen in a debugger: no welcome and no heartbeat, but the same process.
	const d = discoveryDir([{ port: silent.port, pid: 300, token: "tok", protocol: 3, startedAt: at(1), processStartedAt: at(0) }]);
	try {
		fs.utimesSync(d.file(300), new Date(Date.now() - 10 * 60_000), new Date(Date.now() - 10 * 60_000));
		const listed = await listPlayers({ scan: d.scan, verify: { isAlive: () => true, handshakeTimeoutMs: 200, identity: identityStub({ 300: at(0) }) } }) as Listing;
		assert.deepEqual(listed.players.map((p) => [p.state, p.reason]), [["unresponsive", "handshake_timeout"]]);
		assert.match(listed.hint ?? "", /No development player answered the handshake/);
		assert.ok(fs.existsSync(d.file(300)));
		// Identity unavailable: still unresponsive, still kept.
		const unknown = await verifyPlayers(d.scan(), { isAlive: () => true, handshakeTimeoutMs: 200, identity: async () => { throw new Error("no CIM"); } });
		assert.equal(unknown[0].state, "unresponsive");
		assert.ok(fs.existsSync(d.file(300)));
		// Whatever answers the port, a dead pid is no paused player.
		const dead = await verifyPlayers(d.scan(), { isAlive: () => false, handshakeTimeoutMs: 200 });
		assert.deepEqual([dead[0].state, dead[0].reason, dead[0].pruned], ["stale", "pid_dead", true]);
	} finally {
		silent.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("a port answering with another token: the record is stale (not routed), its file kept unless the pid is proven reused", async () => {
	const other = await startFakePlayer({ token: "someone-else" });
	const d = discoveryDir([{ port: other.port, pid: 400, token: "mine", startedAt: at(10) }]);
	try {
		const kept = await verifyPlayers(d.scan(), { isAlive: () => true, identity: identityStub({ 400: at(9) }) });
		assert.deepEqual([kept[0].state, kept[0].reason, kept[0].pruned], ["stale", "port_owned_by_other_process", false]);
		assert.ok(fs.existsSync(d.file(400)));
		const reused = await verifyPlayers(d.scan(), { isAlive: () => true, identity: identityStub({ 400: at(45) }) });
		assert.deepEqual([reused[0].state, reused[0].reason, reused[0].pruned], ["stale", "pid_reused", true]);
		assert.ok(!fs.existsSync(d.file(400)));
	} finally {
		other.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("a protocol-3 record whose heartbeat stopped is stale without asking the OS; a fresh one is not", async () => {
	const closed = await refusedPort();
	const d = discoveryDir([{ port: closed, pid: 500, token: "hb", protocol: 3, startedAt: at(1), processStartedAt: at(0) }]);
	try {
		const now = Date.now();
		fs.utimesSync(d.file(500), new Date(now - 5 * 60_000), new Date(now - 5 * 60_000));
		const [quiet] = await verifyPlayers(d.scan(), { isAlive: () => true, now: () => now, identity: async () => { throw new Error("must not be consulted"); } });
		assert.deepEqual([quiet.state, quiet.reason, quiet.pruned], ["stale", "heartbeat_lost", true]);

		fs.writeFileSync(d.file(500), JSON.stringify({ port: closed, pid: 500, token: "hb", protocol: 3, product: "SpaceGame", startedAt: at(1), processStartedAt: at(0) }));
		const [fresh] = await verifyPlayers(d.scan(), { isAlive: () => true, identity: identityStub({ 500: at(0) }) });
		assert.deepEqual([fresh.state, fresh.reason], ["unreachable", "endpoint_refused"]);
	} finally {
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("pruning is compare-and-delete: a file rewritten by a new player after the scan is kept", async () => {
	const live = await startFakePlayer({ token: "new" });
	const d = discoveryDir([
		{ port: live.port, pid: 600, token: "new", startedAt: at(30) },
		{ port: live.port, pid: 601, token: "old", startedAt: at(10) },
	]);
	try {
		const records = d.scan();
		// pid 601 was reused by a fresh player that rewrote "its" file in the meantime.
		fs.writeFileSync(d.file(601), JSON.stringify({ port: 52799, pid: 601, token: "fresh", product: "SpaceGame" }));
		const verified = await verifyPlayers(records, { isAlive: () => true });
		const old = verified.find((v) => v.record.pid === 601)!;
		assert.deepEqual([old.state, old.reason, old.pruned], ["stale", "port_taken_by_newer_player", false]);
		assert.equal(JSON.parse(fs.readFileSync(d.file(601), "utf-8")).token, "fresh");
		// prune:false only classifies.
		const d2 = discoveryDir([{ port: live.port, pid: 700, token: "new", startedAt: at(30) }, { port: live.port, pid: 701, token: "x", startedAt: at(1) }]);
		await verifyPlayers(d2.scan(), { isAlive: () => true, prune: false });
		assert.ok(fs.existsSync(d2.file(701)));
		fs.rmSync(d2.dir, { recursive: true, force: true });
	} finally {
		live.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("runPlayerCommand: product alone routes to the one live copy when the others are proven stale; a stale pid fails PLAYER_STALE and sends nothing", async () => {
	const live = await startFakePlayer({ token: "live", product: "SpaceGame", playerId: "player-100", reply: () => ({ who: "live" }) });
	const d = discoveryDir([
		{ port: live.port, pid: 100, token: "live", startedAt: at(30) },
		{ port: live.port, pid: 101, token: "dead1", startedAt: at(10) },
		{ port: live.port, pid: 102, token: "dead2", startedAt: at(20) },
	]);
	const verify = { isAlive: () => true, prune: false };
	try {
		const routed = await runPlayerCommand({ command: "player_info", product: "SpaceGame" }, { scan: d.scan, verify }) as Record<string, unknown>;
		assert.deepEqual(routed.result, { who: "live" });
		assert.equal(routed.pid, 100);

		const hellosBefore = live.hellos.length;
		const stale = await runPlayerCommand({ command: "player_info", pid: 101 }, { scan: d.scan, verify }) as Record<string, unknown>;
		assert.equal(stale.success, false);
		assert.equal(stale.code, "PLAYER_STALE");
		assert.equal((stale.stalePlayers as Array<Record<string, unknown>>)[0].reason, "port_taken_by_newer_player");
		assert.deepEqual((stale.candidates as Array<{ pid: number }>).map((c) => c.pid), [100]);
		assert.equal(live.hellos.length, hellosBefore, "no handshake for a stale record");
		assert.deepEqual(live.hellos.filter((t) => t !== "live"), [], "stale tokens never reach the live player");
		assert.equal(live.calls.length, 1, "only the routed call ran");
	} finally {
		live.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("runPlayerCommand on a refused record returns a structured code instead of throwing: PLAYER_STALE when the pid is dead, PLAYER_UNREACHABLE when it is alive", async () => {
	const closed = await refusedPort();
	const d = discoveryDir([{ port: closed, pid: 42716, token: "t", startedAt: at(1) }]);
	try {
		const dead = await runPlayerCommand({ command: "player_info", pid: 42716 }, { scan: d.scan, verify: { isAlive: () => false } }) as Record<string, unknown>;
		assert.deepEqual([dead.success, dead.code, dead.retryable], [false, "PLAYER_STALE", false]);
		assert.equal((dead.stalePlayers as Array<Record<string, unknown>>)[0].reason, "pid_dead");
		assert.ok(!fs.existsSync(d.file(42716)), "a dead player's file is pruned");

		fs.writeFileSync(d.file(42716), JSON.stringify({ port: closed, pid: 42716, token: "t", product: "SpaceGame", startedAt: at(1) }));
		const alive = await runPlayerCommand({ command: "player_info", pid: 42716 }, { scan: d.scan, verify: { isAlive: () => true, identity: identityStub({ 42716: at(0) }) } }) as Record<string, unknown>;
		assert.deepEqual([alive.success, alive.code, alive.reason, alive.commandSent, alive.retryable], [false, "PLAYER_UNREACHABLE", "endpoint_refused", false, true]);
		assert.ok(fs.existsSync(d.file(42716)));
	} finally {
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("runPlayerCommand stays AMBIGUOUS while another copy is merely unresponsive, with each candidate's state", async () => {
	const live = await startFakePlayer({ token: "a", product: "SpaceGame", playerId: "host" });
	const silent = await startFakePlayer({ token: "b", silent: true });
	const d = discoveryDir([
		{ port: live.port, pid: 100, token: "a", playerId: "host", startedAt: at(1) },
		{ port: silent.port, pid: 200, token: "b", startedAt: at(2) },
	]);
	try {
		const res = await runPlayerCommand({ command: "player_info", product: "SpaceGame" }, { scan: d.scan, verify: { isAlive: () => true, handshakeTimeoutMs: 200, identity: identityStub({ 200: at(0) }) } }) as Record<string, unknown>;
		assert.equal(res.code, "AMBIGUOUS_PLAYER");
		assert.deepEqual((res.candidates as Array<Record<string, unknown>>).map((c) => [c.pid, c.state]), [[100, "live"], [200, "unresponsive"]]);
		assert.equal(live.calls.length, 0);
	} finally {
		live.close();
		silent.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("runPlayerCommand: when the one copy left after dropping stale ones did not answer its handshake, it fails at once without a second call", async () => {
	const silent = await startFakePlayer({ token: "b", silent: true });
	const closed = await refusedPort();
	const d = discoveryDir([
		{ port: closed, pid: 300, token: "a", startedAt: at(5) },
		{ port: silent.port, pid: 200, token: "b", startedAt: at(2) },
	]);
	try {
		const started = Date.now();
		const res = await runPlayerCommand({ command: "player_info", product: "SpaceGame", timeoutMs: 20_000 }, {
			scan: d.scan,
			// pid 300 now belongs to a process started after its bridge: stale. pid 200 is the paused player.
			verify: { isAlive: () => true, handshakeTimeoutMs: 200, identity: identityStub({ 200: at(0), 300: at(20) }), prune: false },
		}) as Record<string, unknown>;
		assert.deepEqual([res.success, res.code, res.pid, res.reason, res.commandSent, res.retryable], [false, "PLAYER_UNRESPONSIVE", 200, "handshake_timeout", false, true]);
		assert.ok(Date.now() - started < 5_000, `answered after the verification handshake, not after timeoutMs (${Date.now() - started} ms)`);
		assert.equal(silent.hellos.length, 1, "one handshake (the verification), no second connection");
		assert.deepEqual((res.stalePlayers as Array<Record<string, unknown>>).map((s) => [s.pid, s.reason]), [[300, "pid_reused"]]);
	} finally {
		silent.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("runPlayerCommand: a connection lost after the command was sent is PLAYER_COMMAND_OUTCOME_UNKNOWN, not retryable", async () => {
	const dropping = await startFakePlayer({ token: "t", product: "SpaceGame", playerId: "host", dropOnCommand: true });
	try {
		const res = await runPlayerCommand({ command: "player_input", params: { action: "key_press", key: "space" }, pid: 100 }, {
			scan: () => [{ port: dropping.port, token: "t", pid: 100, playerId: "host", product: "SpaceGame" }],
		}) as Record<string, unknown>;
		assert.deepEqual([res.success, res.code, res.resultKnown, res.retryable], [false, "PLAYER_COMMAND_OUTCOME_UNKNOWN", false, false]);
		// A player_input call may still be running there: its status lists it in runningCalls.
		assert.match(String(res.hint), /player_input \{action:"status"\}/);
		assert.match(String(res.hint), /runningCalls/);
		assert.equal(dropping.calls.length, 1);
	} finally {
		dropping.close();
	}
});

test("provesPidReuse: a process started after the bridge is someone else; the player's own processStartedAt can only vouch, never accuse", () => {
	const rec = (extra: Partial<PlayerPortInfo> = {}): PlayerPortInfo => ({ port: 1, pid: 9, startedAt: at(10), ...extra });
	assert.equal(provesPidReuse(rec(), undefined), null);
	assert.equal(provesPidReuse(rec(), {}), null, "no start time: unknown, never stale");
	assert.equal(provesPidReuse(rec(), { createdAtMs: Date.parse(at(9)) }), null, "started before its bridge: the same process");
	assert.match(provesPidReuse(rec(), { createdAtMs: Date.parse(at(11)), executable: "/usr/bin/node" }) ?? "", /pid 9 now belongs to a process started .* \(node\)/);
	const p3 = rec({ processStartedAt: at(9) });
	assert.equal(provesPidReuse(p3, { createdAtMs: Date.parse(at(9)) + 900 }), null, "within clock tolerance");
	assert.match(provesPidReuse(p3, { createdAtMs: Date.parse(at(11)) }) ?? "", /not the player started/);
	assert.equal(provesPidReuse(p3, { createdAtMs: Date.parse(at(5)) }), null, "older than the bridge: impossible for a reuse, so the record's value is wrong, not the pid");
	// A runtime that reports epoch or a time-zone-shifted start must not get a live player pruned.
	for (const bogus of ["1970-01-01T00:00:00.000Z", "0001-01-01T00:00:00.000Z", new Date(Date.parse(at(9)) - 2 * 3_600_000).toISOString()]) {
		assert.equal(provesPidReuse(rec({ processStartedAt: bogus }), { createdAtMs: Date.parse(at(9)) }), null, `bogus processStartedAt ${bogus}`);
	}
	// A clock step between process start and bridge start: the exact OS match still identifies the player.
	assert.equal(provesPidReuse(rec({ processStartedAt: at(12) }), { createdAtMs: Date.parse(at(12)) }), null);
	// Without startedAt, processStartedAt is the only reference.
	assert.match(provesPidReuse({ port: 1, pid: 9, processStartedAt: at(9) }, { createdAtMs: Date.parse(at(11)) }) ?? "", /not the player started/);
});

test("queryProcessIdentities reads this process's start time from the OS and omits a pid that does not exist", async () => {
	const identities = await queryProcessIdentities([process.pid, 3_999_999]);
	assert.ok(identities, "the OS process listing is available");
	const self = identities.get(process.pid);
	const expected = Date.now() - process.uptime() * 1000;
	assert.ok(self?.createdAtMs !== undefined && Math.abs(self.createdAtMs - expected) < 15_000, `start time ${self?.createdAtMs} vs ~${expected}`);
	assert.equal(identities.has(3_999_999), false);
});

// ─── Timing and the hot path ─────────────────────────────────────

type Timed = Record<string, unknown> & { timing: { server: Record<string, number>; player?: Record<string, number> } };

test("every answer carries timing: this side's layers by name, and the player's own numbers only", async () => {
	const fake = await startFakePlayer({
		token: "secret",
		playerId: "host",
		frame: () => ({
			result: { ok: true },
			timing: { queuedMs: 4.2, runMs: 33.5, serializeMs: 0.3, startFrame: 900, endFrame: 902, frames: 2, settleFrames: 1, startRealtime: 15.25, path: "C:/secret", nested: { a: 1 }, text: "NaN" },
		}),
	});
	try {
		const scan = () => [player({ port: fake.port, token: "secret", playerId: "host" })];
		const ok = await runPlayerCommand({ command: "player_input", params: { action: "status" } }, { scan }) as Timed;
		assert.deepEqual(ok.result, { ok: true });
		const server = ok.timing.server;
		for (const key of ["scanMs", "verifyMs", "processLookupMs", "connectMs", "handshakeMs", "roundtripMs", "transportMs", "totalMs"]) {
			assert.equal(typeof server[key], "number", key);
			assert.ok(server[key] >= 0, key);
		}
		assert.equal(server.verifyMs, 0, "one matching record: nothing to verify");
		assert.equal(server.processLookupMs, 0);
		assert.ok(server.totalMs >= server.roundtripMs);
		assert.deepEqual(ok.timing.player, { queuedMs: 4.2, runMs: 33.5, serializeMs: 0.3, startFrame: 900, endFrame: 902, frames: 2, settleFrames: 1, startRealtime: 15.25 }, "numbers only: no paths, objects or strings");

		// Failures carry it too: what ran on this side, and no player part when nothing answered.
		const none = await runPlayerCommand({ command: "player_info" }, { scan: () => [] }) as Timed;
		assert.equal(none.code, "NO_PLAYERS");
		assert.equal(typeof none.timing.server.scanMs, "number");
		assert.equal(none.timing.player, undefined);
		assert.equal(none.timing.server.connectMs, undefined, "no call was made");
	} finally {
		fake.close();
	}
});

test("a call that fails still names the phase it spent its time in", async () => {
	const dropping = await startFakePlayer({ token: "t", dropOnCommand: true });
	const silent = await startFakePlayer({ token: "s", silent: true });
	try {
		const lost = await runPlayerCommand({ command: "player_info" }, { scan: () => [player({ port: dropping.port, token: "t", pid: 100 })] }) as Timed;
		assert.equal(lost.code, "PLAYER_COMMAND_OUTCOME_UNKNOWN");
		for (const key of ["connectMs", "handshakeMs", "roundtripMs"]) assert.equal(typeof lost.timing.server[key], "number", key);
		const hung = await runPlayerCommand({ command: "player_info", timeoutMs: 300 }, {
			scan: () => [player({ port: silent.port, token: "s", pid: 100 })],
			verify: { isAlive: () => true, identity: identityStub({}) },
		}) as Timed;
		assert.equal(hung.code, "PLAYER_UNRESPONSIVE");
		assert.ok(hung.timing.server.handshakeMs >= 250, `the wait for the welcome: ${hung.timing.server.handshakeMs} ms`);
		assert.equal(hung.timing.server.roundtripMs, undefined, "nothing was sent");
	} finally {
		dropping.close();
		silent.close();
	}
});

test("a failed command's frame keeps its timing out of the error details", async () => {
	assert.deepEqual(errorFrameDetails({ id: "1", error: "e", code: "C", timing: { runMs: 1 }, hint: "h" }), { hint: "h" });
	const fake = await startFakePlayer({ token: "secret", frame: () => ({ error: "Unknown key 'nope'.", code: "INVALID_ARGS", timing: { queuedMs: 1, runMs: 0.5 } }) });
	try {
		const r = await runPlayerCommand({ command: "player_input", params: { action: "key_down", key: "nope" } }, { scan: () => [player({ port: fake.port, token: "secret" })] }) as Timed;
		assert.deepEqual([r.success, r.code], [false, "INVALID_ARGS"]);
		assert.deepEqual(r.timing.player, { queuedMs: 1, runMs: 0.5 });
		assert.equal(typeof r.timing.server.roundtripMs, "number");
	} finally {
		fake.close();
	}
});

test("player_input keys_set on an older build is PLAYER_FEATURE_MISSING; other INVALID_ARGS stay as they are", async () => {
	assert.ok(NEWER_INPUT_ACTIONS.has("keys_set"));
	const fake = await startFakePlayer({
		token: "secret",
		frame: (msg) => ["keys_set", "gamepad"].includes(String((msg.params as Record<string, unknown>).action))
			? { error: `Unknown action '${(msg.params as Record<string, unknown>).action}'. Use status, release_all, key_down, key_up, key_press, mouse_move.`, code: "INVALID_ARGS" }
			: { error: "Unknown key 'nope'. Use an Input System Key name.", code: "INVALID_ARGS" },
	});
	try {
		const scan = () => [player({ port: fake.port, token: "secret" })];
		const old = await runPlayerCommand({ command: "player_input", params: { action: "keys_set", keys: ["d"] } }, { scan }) as Record<string, unknown>;
		assert.deepEqual([old.success, old.code], [false, "PLAYER_FEATURE_MISSING"]);
		assert.match(String(old.error), /predates player_input action 'keys_set'/);
		assert.match(String(old.hint), /Rebuild the development player.*player_input keys_set/);
		const pad = await runPlayerCommand({ command: "player_input", params: { action: "gamepad", button: "DpadDown" } }, { scan }) as Record<string, unknown>;
		assert.equal(pad.code, "PLAYER_FEATURE_MISSING");
		assert.match(String(pad.hint), /Rebuild the development player.*player_input gamepad/);
		const bad = await runPlayerCommand({ command: "player_input", params: { action: "key_down", key: "nope" } }, { scan }) as Record<string, unknown>;
		assert.equal(bad.code, "INVALID_ARGS");
		assert.equal(bad.hint, undefined);
	} finally {
		fake.close();
	}
});

test("hot path: a stale record that keeps its file is verified once, then skipped without a handshake or OS lookup", async () => {
	const live = await startFakePlayer({ token: "verdict-live", product: "SpaceGame", playerId: "host", reply: () => ({ who: "live" }) });
	// The old record's port now answers with another token: port_owned_by_other_process, which keeps its file.
	const other = await startFakePlayer({ token: "someone-else" });
	const d = discoveryDir([
		{ port: live.port, pid: 100, token: "verdict-live", playerId: "host", startedAt: at(30) },
		{ port: other.port, pid: 200, token: "verdict-old", playerId: "old", startedAt: at(20) },
	]);
	const asked: number[][] = [];
	// A process listing as slow as PowerShell's Get-CimInstance on Windows.
	const slowIdentity = async (pids: number[]) => {
		await new Promise((r) => setTimeout(r, 400));
		return identityStub({ 200: at(19) }, asked)(pids);
	};
	try {
		const call = (verify: VerifyOptions = {}) => runPlayerCommand({ command: "player_input", params: { action: "status" }, product: "SpaceGame" }, {
			scan: d.scan,
			verify: { isAlive: () => true, identity: slowIdentity, ...verify },
		}) as Promise<Timed>;
		const first = await call();
		assert.deepEqual(first.result, { who: "live" });
		assert.deepEqual(asked, [[200]], "the first call classifies the failed handshake");
		assert.ok(first.timing.server.processLookupMs >= 350, `the lookup is timed by name (${first.timing.server.processLookupMs} ms)`);
		assert.ok(first.timing.server.verifyMs >= first.timing.server.processLookupMs);
		assert.ok(fs.existsSync(d.file(200)), "port_owned_by_other_process keeps its file");

		const second = await call();
		assert.deepEqual(second.result, { who: "live" });
		assert.equal(asked.length, 1, "no second OS lookup");
		assert.deepEqual(other.hellos, ["verdict-old"], "no second handshake to the stale record");
		assert.deepEqual([second.timing.server.verifyMs, second.timing.server.processLookupMs], [0, 0]);
		// Below the 400 ms process listing it skips, with room for a loaded machine.
		assert.ok(second.timing.server.totalMs < 350, `server-side overhead of an ordinary call: ${second.timing.server.totalMs} ms`);
		assert.equal(live.calls.length, 2);

		// Its file was touched again (a suspended player's heartbeat resumed): verified afresh.
		const later = new Date(Date.now() + 5_000);
		fs.utimesSync(d.file(200), later, later);
		await call();
		assert.equal(asked.length, 2);
		assert.equal(other.hellos.length, 2);
		// Remembered verdicts expire.
		await call({ now: () => Date.now() + 61_000 });
		assert.equal(asked.length, 3);
		// unity_list_players always verifies afresh.
		const listed = await listPlayers({ scan: d.scan, verify: { isAlive: () => true, identity: identityStub({ 200: at(19) }) } }) as Listing;
		assert.deepEqual(listed.stalePlayers!.map((p) => [p.pid, p.reason]), [[200, "port_owned_by_other_process"]]);
		assert.equal(other.hellos.length, 4);
		// A pid selector never needed the verification at all.
		const byPid = await runPlayerCommand({ command: "player_input", pid: 100 }, { scan: d.scan, verify: { isAlive: () => true, identity: slowIdentity } }) as Timed;
		assert.deepEqual([byPid.timing.server.verifyMs, byPid.timing.server.processLookupMs], [0, 0]);
		assert.ok(!JSON.stringify([first, second, byPid]).includes("verdict-"), "no token in any answer");
	} finally {
		live.close();
		other.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("hot path: a frozen copy left beside a remembered stale one still fails within the verification's handshake bound, not timeoutMs", async () => {
	const frozen = await startFakePlayer({ token: "frozen", silent: true });
	// The old record's port answers with another token: port_owned_by_other_process, remembered after the first call.
	const other = await startFakePlayer({ token: "someone-else" });
	const d = discoveryDir([
		{ port: frozen.port, pid: 100, token: "frozen", playerId: "host", startedAt: at(30) },
		{ port: other.port, pid: 200, token: "old", playerId: "host", startedAt: at(20) },
	]);
	try {
		const call = async () => {
			const started = Date.now();
			const res = await runPlayerCommand({ command: "player_info", playerId: "host", timeoutMs: 4_000 }, {
				scan: d.scan,
				verify: { isAlive: () => true, handshakeTimeoutMs: 200, identity: identityStub({ 200: at(19) }) },
			}) as Record<string, unknown>;
			return { res, ms: Date.now() - started };
		};
		const first = await call();
		assert.deepEqual([first.res.code, first.res.reason, first.res.commandSent], ["PLAYER_UNRESPONSIVE", "handshake_timeout", false], "both copies verified");
		const second = await call();
		assert.deepEqual([second.res.code, second.res.pid, second.res.reason, second.res.commandSent, second.res.retryable], ["PLAYER_UNRESPONSIVE", 100, "handshake_timeout", false, true]);
		assert.ok(second.ms < 2_000, `the remembered verdict leaves one copy; its handshake is bounded like the verification (${second.ms} ms, timeoutMs 4000)`);
		assert.deepEqual((second.res.stalePlayers as Array<Record<string, unknown>>).map((s) => [s.pid, s.reason]), [[200, "port_owned_by_other_process"]], "the remembered copy is listed");
		assert.deepEqual(other.hellos, ["old"], "no second handshake to the stale record");
		assert.equal(frozen.calls.length, 0, "nothing was sent");
	} finally {
		frozen.close();
		other.close();
		fs.rmSync(d.dir, { recursive: true, force: true });
	}
});

test("callPlayer: a handshake bound leaves the rest of timeoutMs to the command", async () => {
	// Welcomes at once and answers the command 400 ms later: longer than the 200 ms handshake bound.
	const server = net.createServer((socket) => {
		socket.setEncoding("utf-8");
		socket.on("error", () => {});
		socket.on("data", (data: string) => {
			for (const line of data.split("\n").filter((l) => l.trim())) {
				const msg = JSON.parse(line) as Record<string, unknown>;
				if (msg.type === "hello") socket.write(JSON.stringify({ type: "welcome", product: "FakeGame" }) + "\n");
				else if (msg.type === "tool_call") setTimeout(() => socket.write(JSON.stringify({ id: msg.id, result: { ok: true } }) + "\n"), 400);
			}
		});
	});
	await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
	try {
		const port = (server.address() as net.AddressInfo).port;
		const answered = await callPlayer(player({ port, token: "t" }), "player_info", {}, 5_000, 200);
		assert.deepEqual(answered.result, { ok: true }, "a command slower than the handshake bound still answers");
	} finally {
		server.close();
	}
});

test("callPlayer times connect, handshake and roundtrip", async () => {
	const fake = await startFakePlayer({ token: "secret" });
	try {
		const { timing } = await callPlayer(player({ port: fake.port, token: "secret" }), "player_info");
		assert.ok(timing && timing.connectMs >= 0 && timing.handshakeMs >= 0 && (timing.roundtripMs ?? -1) >= 0);
		const discovery = await callPlayer(player({ port: fake.port, token: "secret" }), null);
		assert.equal(discovery.timing?.roundtripMs, undefined, "a handshake-only call sends no command");
	} finally {
		fake.close();
	}
});

// Explicit private TEMP discovery is a per-call server capability, never a global scan.
test("private TEMP: actual tool handlers list two scoped players and command only the selected one", async () => {
	const root = tempDir();
	const dirs = [path.join(root, "actor-0"), path.join(root, "actor-1")];
	dirs.forEach((dir) => fs.mkdirSync(dir));
	const host = await startFakePlayer({ token: "private-host-secret", playerId: "private-host" });
	const guest = await startFakePlayer({ token: "private-guest-secret", playerId: "private-guest" });
	const { createLocalToolRegistry } = await import("./local-tools.js");
	const { UnityBridge } = await import("./unity-bridge.js");
	const bridge = new UnityBridge({ projectPath: path.join(root, "not-an-editor"), heartbeatInterval: 60_000 });
	try {
		const hostRecord = { port: host.port, pid: process.pid, token: "private-host-secret", playerId: "private-host", product: "PrivateGame" };
		writeJson(dirs[0], `unity-mcp-player.12345678.${process.pid}.port`, hostRecord);
		writeJson(dirs[1], `unity-mcp-player.12345678.${process.pid}.port`, { ...hostRecord, port: guest.port, token: "private-guest-secret", playerId: "private-guest" });
		// A mirror in another explicit directory is still one record, with both files tracked.
		writeJson(dirs[1], "unity-mcp-player.87654321.port", hostRecord);
		assert.equal(scanPlayerPortFiles().some((r) => r.port === host.port || r.port === guest.port), false);
		const tools = createLocalToolRegistry(bridge);
		for (const name of ["unity_list_players", "unity_player_command"]) {
			const schema = tools.tools.find((tool) => tool.name === name)!.inputSchema as { properties: Record<string, unknown> };
			assert.ok(schema.properties.discoveryDirectories);
		}
		const listed = await tools.callTool("unity_list_players", { discoveryDirectories: dirs }) as { discovery: Record<string, unknown>; players: Array<{ playerId: string; state: string }> };
		const serverVersion = JSON.parse(fs.readFileSync(new URL("../package.json", import.meta.url), "utf8")).version;
		assert.deepEqual(listed.discovery, { serverVersion, supportsExplicitDirectories: true, source: "explicit", requestedDirectoryCount: 2 });
		assert.deepEqual(listed.players.map((r) => [r.playerId, r.state]).sort(), [["private-guest", "live"], ["private-host", "live"]]);
		assert.equal(discoverPlayerPortFiles(dirs).find((r) => r.port === host.port)!.files!.length, 2);
		const answered = await tools.callTool("unity_player_command", { discoveryDirectories: dirs, playerId: "private-guest", pid: process.pid, command: "player_info" }) as { playerId: string; port: number };
		assert.equal(answered.playerId, "private-guest");
		assert.equal(answered.port, guest.port);
		assert.equal(host.calls.length, 0);
		assert.equal(guest.calls.length, 1);
		assert.doesNotMatch(JSON.stringify([listed, answered]), /private-(?:host|guest)-secret/);
		const ordinary = await tools.callTool("unity_list_players", {}) as { discovery: Record<string, unknown>; players: unknown[] };
		assert.deepEqual(ordinary.discovery, { serverVersion, supportsExplicitDirectories: true, source: "serverTemp" });
		assert.equal(ordinary.players.length, 0, "explicit directories are not registered for later calls");
	} finally { host.close(); guest.close(); bridge.destroy(); fs.rmSync(root, { recursive: true, force: true }); }
});

test("private TEMP: malformed, missing, relative and root directories fail before any handshake or command", async () => {
	const dir = tempDir();
	const fake = await startFakePlayer({ token: "not-logged" });
	try {
		writeJson(dir, `unity-mcp-player.12345678.${process.pid}.port`, { port: fake.port, pid: process.pid, token: "not-logged" });
		for (const invalid of [null, [], "not-an-array", ["relative"], [path.parse(dir).root], [path.join(dir, "missing")], Array(9).fill(dir), [dir, "relative"], [dir, 123]]) {
			for (const result of [await listPlayers({ discoveryDirectories: invalid }), await runPlayerCommand({ discoveryDirectories: invalid, pid: process.pid, command: "player_info" })]) {
				assert.equal((result as any).code, "INVALID_PLAYER_DISCOVERY_DIRECTORY");
				assert.equal((result as any).discovery.source, "rejected");
				assert.equal((result as any).discovery.supportsExplicitDirectories, true);
				assert.equal((result as any).transmitted, false);
				assert.doesNotMatch(JSON.stringify(result), /not-logged/);
			}
		}
		assert.equal(fake.hellos.length, 0);
		assert.equal(fake.calls.length, 0);
	} finally { fake.close(); fs.rmSync(dir, { recursive: true, force: true }); }
});

test("private TEMP: directory junctions, including ancestors, are rejected; advert links and nested directories are not read", () => {
	const root = tempDir();
	try {
		const target = path.join(root, "target"); fs.mkdirSync(target);
		const nested = path.join(target, "nested"); fs.mkdirSync(nested);
		writeJson(nested, `unity-mcp-player.12345678.${process.pid}.port`, { port: 52730, pid: process.pid, token: "nested-secret" });
		const link = path.join(root, "link"); fs.symlinkSync(target, link, process.platform === "win32" ? "junction" : "dir");
		for (const dir of [link, path.join(link, "nested")]) assert.throws(() => discoverPlayerPortFiles([dir]), /without symlinks or junctions/);
		const linkedAdvert = path.join(target, `unity-mcp-player.87654321.${process.pid}.port`);
		// Directory links named as adverts cannot escape the explicit root either.
		fs.symlinkSync(nested, linkedAdvert, process.platform === "win32" ? "junction" : "dir");
		assert.deepEqual(discoverPlayerPortFiles([target]), []);
	} finally { fs.rmSync(root, { recursive: true, force: true }); }
});

test("private TEMP: a macOS temp folder named through /var or /tmp is the directory behind that link; other paths and platforms are untouched", () => {
	assert.equal(behindSystemLink("/var/folders/ab/T/actor-0", "darwin"), "/private/var/folders/ab/T/actor-0");
	assert.equal(behindSystemLink("/tmp", "darwin"), "/private/tmp");
	for (const same of ["/private/var/folders/ab/T", "/variable/T", "/Users/me/tmp"]) assert.equal(behindSystemLink(same, "darwin"), same);
	assert.equal(behindSystemLink("/var/tmp/actor-0", "linux"), "/var/tmp/actor-0");
});

test("private TEMP: oversized adverts and unrelated files are ignored, enumeration and advert counts are bounded", () => {
	const dir = tempDir();
	try {
		const name = `unity-mcp-player.12345678.${process.pid}.port`;
		fs.writeFileSync(path.join(dir, name), " ".repeat(64 * 1024 + 1));
		fs.writeFileSync(path.join(dir, "unrelated.json"), "not-an-advert");
		assert.deepEqual(discoverPlayerPortFiles([dir]), []);
		assert.throws(() => scanPlayerPortFiles({ dir, maxEntries: 1 }), /entry budget/);
		for (let i = 0; i < 129; i++) writeJson(dir, `unity-mcp-player.${i.toString(16).padStart(8, "0")}.${process.pid}.port`, { port: 52730, pid: process.pid, token: "bounded-secret" });
		assert.throws(() => discoverPlayerPortFiles([dir]), /advert budget/);
	} finally { fs.rmSync(dir, { recursive: true, force: true }); }
});
