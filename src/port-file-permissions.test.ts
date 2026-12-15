import "./test-temp.js";
import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { portFileOwnership, readProjectPortFile, scanPortFilesDetailed } from "./unity-bridge.js";

// The Unity package keeps other users from reading its port file, which
// carries the session token: mode 0600 on macOS and Linux; on Windows the temp
// folder's entries minus broad groups, which in a temp folder that grants no
// one else leaves one entry for the current user. These tests use that
// strictest form. The bridge runs as the same user, so discovery must still
// read such a file, and still delete one whose editor is gone.

function projectPortFile(projectPath: string): string {
	const hash = crypto.createHash("md5").update(projectPath).digest("hex").slice(0, 8);
	return path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
}

/** A Windows tool by full path: a POSIX shell on PATH (Git Bash) has its own whoami. */
function system32(tool: string): string {
	return path.join(process.env.SystemRoot ?? "C:\\Windows", "System32", `${tool}.exe`);
}

function currentUserSid(): string {
	const row = execFileSync(system32("whoami"), ["/user", "/fo", "csv", "/nh"], { encoding: "utf8" }).trim();
	const sid = row.split(",").pop()?.replace(/"/g, "") ?? "";
	assert.match(sid, /^S-1-[0-9-]+$/, `whoami /user printed ${row}`);
	return sid;
}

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

/** Writes the file and restricts it to the current user alone. */
function writeOwnerOnly(file: string, content: string): void {
	if (process.platform === "win32") {
		fs.writeFileSync(file, content);
		setAcl(file, `D:P(A;;FA;;;${currentUserSid()})`);
		// icacls lists one entry per line until the first blank line.
		const listing = execFileSync(system32("icacls"), [file], { encoding: "utf8" }).split(/\r?\n/);
		const entries = listing.slice(0, listing.findIndex((line) => line.trim() === ""));
		assert.equal(entries.length, 1, `expected a single ACL entry:\n${listing.join("\n")}`);
	} else {
		fs.writeFileSync(file, content, { mode: 0o600 });
		fs.chmodSync(file, 0o600);
		assert.equal(fs.statSync(file).mode & 0o777, 0o600);
	}
}

test("discovery reads an owner-only port file of a live editor", () => {
	const project = path.join(os.tmpdir(), "owner-only-live");
	const file = projectPortFile(project);
	writeOwnerOnly(file, JSON.stringify({ port: 52719, token: "owner-only-token", pid: process.pid, project }));
	try {
		const read = readProjectPortFile(project);
		assert.equal(read?.token, "owner-only-token");
		assert.equal(read?.pid, process.pid);

		const scan = scanPortFilesDetailed();
		assert.equal(scan.accessError, undefined);
		assert.deepEqual(scan.candidates.map((c) => c.token), ["owner-only-token"]);
	} finally {
		fs.rmSync(file, { force: true });
	}
});

test("discovery deletes an owner-only port file whose editor exited", () => {
	const project = path.join(os.tmpdir(), "owner-only-dead");
	const file = projectPortFile(project);
	const exited = spawnSync(process.execPath, ["-e", ""]).pid;
	assert.ok(exited, "a finished child process supplies a dead pid");
	writeOwnerOnly(file, JSON.stringify({ port: 52720, token: "stale-token", pid: exited, project }));
	try {
		assert.equal(readProjectPortFile(project), undefined);
		assert.equal(fs.existsSync(file), false, "the stale owner-only file is deleted");
	} finally {
		fs.rmSync(file, { force: true });
	}
});

test("a port file another account owns is foreign, a link is not regular, and without a uid (Windows) every file is this user's", () => {
	const file = { uid: 501, isFile: () => true };
	assert.deepEqual(portFileOwnership(file, 501), { kind: "own" });
	assert.deepEqual(portFileOwnership(file, 502), { kind: "foreign", uid: 501 });
	assert.deepEqual(portFileOwnership({ uid: 501, isFile: () => false }, 501), { kind: "not-regular" }, "a link or FIFO, even one of ours");
	assert.deepEqual(portFileOwnership({ uid: 0, isFile: () => true }, undefined), { kind: "own" });
	assert.deepEqual(portFileOwnership({ uid: 0, isFile: () => false }, undefined), { kind: "own" });
});

test("discovery skips a port file that is a link instead of following it", { skip: process.platform === "win32" && "links need privileges on Windows" }, () => {
	const project = path.join(os.tmpdir(), "owner-only-link");
	const file = projectPortFile(project);
	const target = `${file}.target`;
	writeOwnerOnly(target, JSON.stringify({ port: 52721, token: "planted-token", pid: process.pid, project }));
	fs.symlinkSync(target, file);
	try {
		assert.equal(readProjectPortFile(project), undefined);
		const scan = scanPortFilesDetailed();
		assert.equal(scan.accessError, undefined, "skipped unread, not reported");
		assert.equal(scan.foreignOwned, undefined, "a link of ours is not another account's file");
		assert.ok(!scan.candidates.some((c) => c.token === "planted-token"));
	} finally {
		fs.rmSync(file, { force: true });
		fs.rmSync(target, { force: true });
	}
});

test("discovery never reads a FIFO named like a port file", { skip: process.platform === "win32" && "no FIFOs on Windows" }, () => {
	const project = path.join(os.tmpdir(), "owner-only-fifo");
	const file = projectPortFile(project);
	const made = spawnSync("mkfifo", [file]);
	if (made.status !== 0) return;
	try {
		assert.equal(readProjectPortFile(project), undefined, "skipped without blocking");
		assert.equal(scanPortFilesDetailed().accessError, undefined);
	} finally {
		fs.rmSync(file, { force: true });
	}
});
