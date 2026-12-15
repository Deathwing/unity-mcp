// Tests never touch the real temp dir: every test file
// imports ./test-temp.js first, so its fake editors' port files land in a
// private folder that running unity-mcp servers never scan.

import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as crypto from "node:crypto";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { leakedPortFiles, realTempDir, removeTreeNoFollow, testTempDir } from "./test-temp.js";
import { readProjectPortFile, scanPortFiles } from "./unity-bridge.js";

const srcDir = path.dirname(fileURLToPath(import.meta.url));
const startedAt = Date.now();

test("every test file imports ./test-temp.js before anything else", () => {
	const offenders = fs.readdirSync(srcDir)
		.filter((name) => name.endsWith(".test.ts"))
		.filter((name) => {
			const text = fs.readFileSync(path.join(srcDir, name), "utf8");
			return /^import\b.*$/m.exec(text)?.[0].trim() !== 'import "./test-temp.js";';
		});
	assert.deepEqual(offenders, [], 'start these files with import "./test-temp.js"; so their port files stay out of the real temp dir');
});

test("the temp dir of a test process, and of the processes it starts, is private", () => {
	assert.equal(os.tmpdir(), testTempDir);
	assert.notEqual(path.resolve(testTempDir), path.resolve(realTempDir));
	assert.equal(path.dirname(testTempDir), realTempDir, "a fresh folder inside the real temp dir, which discovery never descends into");
	for (const name of ["TEMP", "TMP", "TMPDIR"]) assert.equal(process.env[name], testTempDir, name);
	const child = child_process.execFileSync(process.execPath, ["-e", "process.stdout.write(require('os').tmpdir())"], { encoding: "utf8" });
	assert.equal(child, testTempDir);
});

test("a fake editor's port file lands in the private temp dir and never in the real one", () => {
	const project = path.join(os.tmpdir(), `isolation-${crypto.randomUUID()}`);
	const hash = crypto.createHash("md5").update(project).digest("hex").slice(0, 8);
	const file = path.join(os.tmpdir(), `unity-mcp.${hash}.port`);
	fs.writeFileSync(file, JSON.stringify({ port: 65000, token: "t", project, pid: process.pid }));
	try {
		assert.equal(readProjectPortFile(project)?.port, 65000);
		assert.ok(scanPortFiles().some((f) => f.project === project));
		assert.equal(fs.existsSync(path.join(realTempDir, `unity-mcp.${hash}.port`)), false);
		assert.deepEqual(leakedPortFiles(realTempDir, startedAt), [], "no port file naming this test process in the real temp dir");
	} finally {
		fs.rmSync(file, { force: true });
	}
});

test("the exit check flags port files naming this process, written since it started", () => {
	const dir = fs.mkdtempSync(path.join(os.tmpdir(), "leak-check-"));
	const write = (name: string, content: unknown, ageMs = 0) => {
		const file = path.join(dir, name);
		fs.writeFileSync(file, typeof content === "string" ? content : JSON.stringify(content));
		if (ageMs > 0) {
			const t = new Date(Date.now() - ageMs);
			fs.utimesSync(file, t, t);
		}
	};
	write("unity-mcp.11111111.port", { port: 1, pid: process.pid });
	write("unity-mcp.22222222.port", { port: 2, pid: process.pid + 4 });
	write("unity-mcp.33333333.port", { port: 3 });
	write("unity-mcp.44444444.port", "{ half written");
	write("unity-mcp.55555555.port", { port: 5, pid: process.pid }, 3_600_000);
	write("other.port", { port: 6, pid: process.pid });
	assert.deepEqual(leakedPortFiles(dir, Date.now() - 60_000), ["unity-mcp.11111111.port"]);
	assert.deepEqual(leakedPortFiles(path.join(dir, "missing"), 0), []);
});

test("the exit cleanup never deletes through a link, not even one it cannot remove", (t) => {
	const win = process.platform === "win32";
	const base = fs.mkdtempSync(path.join(os.tmpdir(), "no-follow-"));
	const outside = path.join(base, "outside");
	const tree = path.join(base, "tree");
	const link = path.join(tree, "link");
	const keep = path.join(outside, "keep.txt");
	fs.mkdirSync(path.join(tree, "inner"), { recursive: true });
	fs.mkdirSync(outside);
	fs.writeFileSync(keep, "outside the tree");
	fs.writeFileSync(path.join(tree, "inner", "file.txt"), "inside");
	const makeLink = (): void => fs.symlinkSync(outside, link, win ? "junction" : "dir");
	const system32 = path.join(process.env.SystemRoot ?? "C:\\Windows", "System32");
	const run = (exe: string, ...args: string[]) => child_process.spawnSync(path.join(system32, exe), args, { encoding: "latin1", windowsHide: true });

	// A link it can remove: the link goes, its target stays.
	makeLink();
	fs.chmodSync(path.join(tree, "inner", "file.txt"), 0o444);
	removeTreeNoFollow(tree);
	assert.equal(fs.existsSync(tree), false, "the tree and a read-only file in it are gone");
	assert.equal(fs.readFileSync(keep, "utf8"), "outside the tree");

	// Windows: a junction to a volume path (\\?\Volume{…}\…), a folder to lstat as a volume mount point is,
	// goes as the link itself and is never entered.
	const root = path.parse(outside).root;
	const volume = win ? /\\\\\?\\Volume\{[0-9A-Fa-f-]+\}\\/.exec(run("mountvol.exe", root, "/L").stdout ?? "")?.[0] : undefined;
	if (volume) {
		fs.mkdirSync(tree);
		const viaVolume = path.join(tree, "via-volume");
		fs.symlinkSync(volume + outside.slice(root.length), viaVolume, "junction");
		assert.equal(fs.readFileSync(path.join(viaVolume, "keep.txt"), "utf8"), "outside the tree", "the junction leads outside");
		removeTreeNoFollow(tree);
		assert.equal(fs.existsSync(tree), false);
		assert.equal(fs.readFileSync(keep, "utf8"), "outside the tree", "the volume path's target was not entered");
	}

	// A link it cannot remove: it stays, and so do its target's files and the folder that holds it.
	fs.mkdirSync(tree);
	makeLink();
	const icacls = (...args: string[]) => run("icacls.exe", ...args);
	const sid = win ? /"(S-1-[0-9-]+)"/.exec(run("whoami.exe", "/user", "/fo", "csv", "/nh").stdout ?? "")?.[1] : undefined;
	const lock = (): boolean =>
		win ? Boolean(sid) && icacls(link, "/L", "/deny", `*${sid}:(DE)`).status === 0 && icacls(tree, "/deny", `*${sid}:(DC)`).status === 0 : (fs.chmodSync(tree, 0o555), true);
	const unlock = (): void => {
		if (win) {
			icacls(link, "/L", "/reset");
			icacls(tree, "/reset");
		} else {
			fs.chmodSync(tree, 0o755);
		}
	};
	try {
		if (!lock()) {
			t.skip("could not deny removing the link");
			return;
		}
		removeTreeNoFollow(tree);
		assert.equal(fs.readFileSync(keep, "utf8"), "outside the tree", "the link's target was not entered");
		let left = true;
		try {
			left = fs.lstatSync(link).isSymbolicLink();
		} catch {
			left = false;
		}
		if (!left) {
			t.skip("the deny takes no effect for this account (elevated with backup privilege, or root)");
			return;
		}
	} finally {
		unlock();
		removeTreeNoFollow(tree);
		assert.equal(fs.existsSync(tree), false);
		assert.equal(fs.readFileSync(keep, "utf8"), "outside the tree");
		removeTreeNoFollow(base);
	}
});
