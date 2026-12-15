/**
 * Test isolation. Every test file imports this module FIRST, before any other
 * import (src/test-isolation.test.ts enforces it):
 *
 *     import "./test-temp.js";
 *
 * It points this process's temp dir (TEMP/TMP on Windows, TMPDIR on POSIX) at
 * a private folder before any other module can read os.tmpdir(), so it holds
 * however the file is run: npm test, `npx tsx --test src/<one>.test.ts`, or CI.
 * Child processes the tests spawn inherit it.
 *
 * Why: running unity-mcp servers find editors through unity-mcp.<hash>.port
 * files in the temp dir. Fake editors of the tests wrote realistic ones into
 * the REAL temp dir, and unscoped servers adopted them as a live editor.
 *
 * At exit the private folder is removed, and the run fails when this process
 * left a port file naming its own pid in the real temp dir anyway.
 */
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";

/** The temp dir this process had before isolation. Tests never write here. */
export const realTempDir = os.tmpdir();
/** The private temp dir every test in this process uses (os.tmpdir()). */
export const testTempDir = fs.mkdtempSync(path.join(realTempDir, "umcp-test-"));
const startedAt = Date.now();

for (const name of ["TEMP", "TMP", "TMPDIR"]) process.env[name] = testTempDir;
if (path.resolve(os.tmpdir()) !== path.resolve(testTempDir)) {
	throw new Error(`test-temp: os.tmpdir() is ${os.tmpdir()}, not the private ${testTempDir}`);
}

/**
 * Port files in `dir` written since `sinceMs` that name `pid`. Discovery only
 * uses port files with a live pid, so a test's fake editor carries its own
 * process's pid; one in the real temp dir is a fake any server can adopt.
 */
export function leakedPortFiles(dir: string, sinceMs: number, pid = process.pid): string[] {
	const leaks: string[] = [];
	let names: string[];
	try {
		names = fs.readdirSync(dir);
	} catch {
		return leaks;
	}
	for (const name of names) {
		if (!/^unity-mcp.*\.port$/.test(name)) continue;
		const full = path.join(dir, name);
		try {
			if (fs.statSync(full).mtimeMs < sinceMs) continue;
			const info = JSON.parse(fs.readFileSync(full, "utf8")) as { pid?: unknown };
			if (info.pid === pid) leaks.push(name);
		} catch {
			// unreadable or half written: not this process's
		}
	}
	return leaks;
}

process.on("exit", () => {
	const leaks = leakedPortFiles(realTempDir, startedAt);
	if (leaks.length > 0) {
		process.stderr.write(
			`[test-temp] this test process wrote port file(s) naming its pid into the real temp dir ${realTempDir}: ${leaks.join(", ")}. ` +
				'Tests write only under os.tmpdir() after importing "./test-temp.js" first.\n',
		);
		process.exitCode = 1;
	}
	// A child process may still hold a file; the folder is private either way.
	removeTreeNoFollow(testTempDir);
});

/**
 * Deletes `target` and everything under it without ever following a link: a
 * symbolic link or a Windows junction is removed as the link itself, and one
 * that cannot be removed stays, with the folders that hold it. Never throws.
 * fs.rmSync's recursive delete is not safe here: on Windows, when it cannot
 * remove a junction it lists the junction's target and deletes what is there,
 * and tests make junctions to this checkout.
 */
export function removeTreeNoFollow(target: string): void {
	let stats: fs.Stats;
	try {
		stats = fs.lstatSync(target);
	} catch {
		return;
	}
	if (stats.isSymbolicLink() || (stats.isDirectory() && !listedWhereItIs(target))) {
		// unlink removes a file link and, on Windows, a junction or directory link too; rmdir removes a
		// junction to a volume path (lstat calls it a folder) or a volume mount point, as the link itself.
		try {
			fs.unlinkSync(target);
		} catch {
			try {
				fs.rmdirSync(target);
			} catch {
				// left as it is: never through it
			}
		}
		return;
	}
	if (!stats.isDirectory()) {
		try {
			fs.unlinkSync(target);
		} catch {
			// held by a child process (unlink removes a read-only file too)
		}
		return;
	}
	let names: string[] = [];
	try {
		names = fs.readdirSync(target);
	} catch {
		return;
	}
	for (const name of names) removeTreeNoFollow(path.join(target, name));
	try {
		fs.rmdirSync(target);
	} catch {
		// something below it stayed
	}
}

/**
 * Whether a folder's real path is where it is listed: its parent's real path
 * and its own name. On Windows a junction to a volume path (\\?\Volume{…}\…),
 * like a volume mount point, is a folder to lstat, but its real path is
 * elsewhere. A folder whose real path cannot be read counts as elsewhere.
 */
function listedWhereItIs(folder: string): boolean {
	if (process.platform !== "win32") return true;
	try {
		const real = fs.realpathSync.native(folder);
		const listed = path.join(fs.realpathSync.native(path.dirname(folder)), path.basename(folder));
		return real.toLowerCase() === listed.toLowerCase();
	} catch {
		return false;
	}
}
