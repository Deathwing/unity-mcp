import "./test-temp.js";
import assert from "node:assert/strict";
import * as child_process from "node:child_process";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

// A release must have the bytes of its tag wherever it lands: a Windows clone,
// a `git archive` on Windows, the Claude Code plugin's clone, a UPM git URL
// install. With `* text=auto` alone, git writes CRLF on Windows (core.autocrlf,
// or core.eol=native) while the tag stores LF, so a deployed copy could not be
// compared with its release byte for byte. .gitattributes pins `eol=lf`.

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

function git(args: string[], input?: string): string {
	return child_process.execFileSync("git", args, {
		cwd: packageRoot,
		encoding: "utf8",
		input,
		stdio: ["pipe", "pipe", "ignore"],
		maxBuffer: 64 * 1024 * 1024,
		timeout: 60_000,
		windowsHide: true,
	});
}

/** Null when this folder is the top of a git work tree (a clone or a worktree), else why the test is skipped. */
function notAWorkTree(): string | null {
	try {
		const top = git(["rev-parse", "--show-toplevel"]).trim();
		return path.relative(path.resolve(top), packageRoot) === "" ? null : "this folder is not the top of its git work tree";
	} catch {
		return "git is missing, or this folder is no git work tree (an archive install)";
	}
}

const skip = notAWorkTree() ?? false;

test("every tracked file is checked out and archived with LF: the eol=lf rule covers it", { skip }, () => {
	const files = git(["ls-files", "-z"]).split("\0").filter((file) => file.length > 0);
	assert.ok(files.length > 100, `${files.length} tracked files`);
	// -z output: path NUL attribute NUL value NUL, per file.
	const fields = git(["check-attr", "-z", "--stdin", "eol"], files.join("\0")).split("\0");
	const notLf: string[] = [];
	for (let i = 0; i + 2 < fields.length; i += 3) {
		if (fields[i + 2] !== "lf") notLf.push(`${fields[i]}: eol ${fields[i + 2]}`);
	}
	assert.deepEqual(notLf, [], "pin them with `* text=auto eol=lf` in .gitattributes (an eol=crlf exception needs a reason)");
	assert.equal(fields.length >= files.length * 3, true);
});

test("every text file is stored with LF in the index", { skip }, () => {
	const wrong = git(["ls-files", "--eol"]).split(/\r?\n/)
		.filter((line) => line.length > 0)
		// i/none: an empty file. i/-text: binary (*.png binary).
		.filter((line) => !/^i\/(?:lf|none|-text)\s/.test(line));
	assert.deepEqual(wrong, [], "commit these files with LF line endings");
});
