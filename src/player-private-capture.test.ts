import "./test-temp.js";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import * as fs from "node:fs";
import * as net from "node:net";
import * as os from "node:os";
import * as path from "node:path";
import { test } from "node:test";
import { capturePrivatePlayerReply, PrivatePlayerResponseBudget, PrivatePlayerResponseTooLarge } from "./player-private-capture.js";
import { callPlayer, runPlayerCommand } from "./player-bridge.js";

test("private wire budget bounds complete and unterminated UTF-8 replies and preserves whether the command was sent", async () => {
	const sample = "α".repeat(512);
	let complete = true;
	let calls = 0;
	const server = net.createServer(socket => {
		socket.on("error", () => {});
		socket.once("data", () => {
			socket.write(JSON.stringify({ type: "welcome", product: "fixture", commands: [] }) + "\n");
			socket.once("data", () => {
				calls++;
				socket.write(JSON.stringify({ id: "1", result: sample }) + (complete ? "\n" : ""));
			});
		});
	});
	await new Promise<void>(resolve => server.listen(0, "127.0.0.1", resolve));
	const target = { port: (server.address() as net.AddressInfo).port, token: "test" };
	try {
		for (complete of [false, true]) {
			await assert.rejects(callPlayer(target, "player_info", {}, 2000, 2000, new PrivatePlayerResponseBudget(800)),
				(error: unknown) => error instanceof PrivatePlayerResponseTooLarge && error.commandSent);
		}
		await assert.rejects(callPlayer(target, "player_info", {}, 2000, 2000, new PrivatePlayerResponseBudget(1)),
			(error: unknown) => error instanceof PrivatePlayerResponseTooLarge && !error.commandSent);
		assert.equal((await callPlayer(target, "player_info")).result, sample);
		assert.equal(calls, 3);
	} finally {
		await new Promise<void>(resolve => server.close(() => resolve()));
	}
});

/**
 * Replaces the whole access list with `sddl`. icacls /inheritance:r keeps explicit entries, and a
 * file created where nothing is inherited gets the token's default entries (SYSTEM, Administrators,
 * the logon session) as explicit ones, as on CI runners.
 */
function setAcl(target: string, sddl: string): void {
	const script = "$a = Get-Acl -LiteralPath $env:UMCP_ACL_PATH; $a.SetSecurityDescriptorSddlForm($env:UMCP_ACL_SDDL, [System.Security.AccessControl.AccessControlSections]::Access); Set-Acl -LiteralPath $env:UMCP_ACL_PATH -AclObject $a";
	const powershell = path.join(process.env.SystemRoot ?? "C:\\Windows", "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
	execFileSync(powershell, ["-NoProfile", "-NonInteractive", "-Command", script], {
		env: { ...process.env, UMCP_ACL_PATH: target, UMCP_ACL_SDDL: sddl },
		stdio: "ignore",
		windowsHide: true,
	});
}

function ownerOnly(dir: string) {
	if (process.platform === "win32") {
		const system = path.join(process.env.SystemRoot!, "System32");
		const account = execFileSync(path.join(system, "whoami.exe"), ["/user", "/fo", "csv", "/nh"], { encoding: "utf8", windowsHide: true });
		const sid = /S-1-[0-9-]+/.exec(account)![0];
		const acl = path.join(system, "icacls.exe");
		execFileSync(acl, [dir, "/setowner", "*" + sid], { windowsHide: true });
		setAcl(dir, `D:P(A;OICI;FA;;;${sid})`);
	} else fs.chmodSync(dir, 0o700);
}

test("private player capture reserves the authorized directory before dispatch, verifies ownership and never echoes the reply", {
	skip: process.platform !== "win32" && process.platform !== "linux",
}, async () => {
	const base = fs.mkdtempSync(path.join(os.tmpdir(), "mcp-private-capture-test-"));
	const dir = path.join(base, "owner-only");
	const original = process.env.UNITY_MCP_PRIVATE_RESULT_DIR;
	const payload = { result: { sample: "fixture-only-α" } };
	let calls = 0;
	const produce = async () => { calls++; return payload; };
	try {
		fs.mkdirSync(dir);
		ownerOnly(dir);
		delete process.env.UNITY_MCP_PRIVATE_RESULT_DIR;
		const unset = await capturePrivatePlayerReply("receipt.json", produce) as { code: string };
		assert.equal(unset.code, "PRIVATE_CAPTURE_REJECTED");
		process.env.UNITY_MCP_PRIVATE_RESULT_DIR = dir;
		for (const invalid of [null, "../escape.json", "NUL.json", "x:stream.json", path.join(dir, "absolute.json")]) {
			const denied = await capturePrivatePlayerReply(invalid, produce) as { code: string };
			assert.equal(denied.code, "PRIVATE_CAPTURE_REJECTED");
		}
		assert.equal(calls, 0);
		const receipt = await capturePrivatePlayerReply("receipt.json", produce) as { resultPath: string; sha256: string };
		assert.deepEqual(Object.keys(receipt).sort(), ["resultPath", "sha256"]);
		const bytes = fs.readFileSync(receipt.resultPath);
		assert.deepEqual(JSON.parse(bytes.toString("utf8")), payload);
		assert.equal(receipt.sha256, createHash("sha256").update(bytes).digest("hex"));
		assert.equal(JSON.stringify(receipt).includes("fixture-only"), false);
		const collision = await capturePrivatePlayerReply("receipt.json", produce) as { code: string };
		assert.equal(collision.code, "PRIVATE_CAPTURE_REJECTED");
		assert.equal(calls, 1);
		const tooBig = await capturePrivatePlayerReply("large.json", async () => "x".repeat(4 * 1024 * 1024)) as { code: string };
		assert.equal(tooBig.code, "PRIVATE_CAPTURE_FAILED");
		assert.equal(fs.existsSync(path.join(dir, "large.json")), false);
		for (const transmitted of [true, false]) {
			const overWireBudget = await capturePrivatePlayerReply("wire.json", async () => {
				throw new PrivatePlayerResponseTooLarge(transmitted);
			}) as { code: string; transmitted: boolean };
			assert.equal(overWireBudget.code, "PRIVATE_CAPTURE_FAILED");
			assert.equal(overWireBudget.transmitted, transmitted);
			assert.equal(fs.existsSync(path.join(dir, "wire.json")), false);
		}
		const thrown = await capturePrivatePlayerReply("bad.json", async () => { throw Error("private fixture exception"); }) as { code: string };
		assert.equal(thrown.code, "PRIVATE_CAPTURE_FAILED");
		assert.equal(JSON.stringify(thrown).includes("private fixture exception"), false);
		assert.equal(fs.existsSync(path.join(dir, "bad.json")), false);

		// The regular player entry point also captures error envelopes without exposing diagnostics.
		const result = await runPlayerCommand({ command: "player_info", pid: 100, resultPath: "no-player.json" }, { scan: () => [] }) as { resultPath: string };
		assert.deepEqual(Object.keys(result).sort(), ["resultPath", "sha256"]);
		assert.equal(JSON.parse(fs.readFileSync(result.resultPath, "utf8")).success, false);

		const alias = path.join(base, "redirect");
		fs.symlinkSync(dir, alias, process.platform === "win32" ? "junction" : "dir");
		process.env.UNITY_MCP_PRIVATE_RESULT_DIR = alias;
		const linked = await capturePrivatePlayerReply("redirected.json", produce) as { code: string };
		assert.equal(linked.code, "PRIVATE_CAPTURE_REJECTED");
		assert.equal(fs.existsSync(path.join(dir, "redirected.json")), false);
		process.env.UNITY_MCP_PRIVATE_RESULT_DIR = dir;
		if (process.platform === "win32") {
			execFileSync(path.join(process.env.SystemRoot!, "System32", "icacls.exe"), [dir, "/grant", "*S-1-1-0:(RX)"], { windowsHide: true });
		} else fs.chmodSync(dir, 0o750);
		const shared = await capturePrivatePlayerReply("shared.json", produce) as { code: string };
		assert.equal(shared.code, "PRIVATE_CAPTURE_REJECTED");
		assert.equal(calls, 1);
	} finally {
		if (original === undefined) delete process.env.UNITY_MCP_PRIVATE_RESULT_DIR;
		else process.env.UNITY_MCP_PRIVATE_RESULT_DIR = original;
		fs.rmSync(base, { recursive: true, force: true });
	}
});
