import { execFileSync } from "node:child_process";
import { realpath } from "node:fs/promises";
import { basename, dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { z } from "zod";
import { planOptions } from "../src/check-plan.js";
import { readMemoryFile } from "../src/project-memory-index.js";
import { memorySourcesLimit, sourcePath } from "../src/project-memory-store.js";
import { runProjectMemory } from "../src/project-memory.js";

const usage = "node --import tsx scripts/check-changes.mts <project-root> <base> <coverage.json|test-list.json> [run-results.json] [--worktree]";
const utf8 = new TextDecoder("utf-8", { fatal: true });

async function json(file: string) {
	const bytes = await readMemoryFile(await realpath(dirname(file)), basename(file), 8 * 1024 * 1024);
	return JSON.parse(utf8.decode(bytes));
}

function changes(project: string, base: string, worktree: boolean) {
	if (base.length > 256 || base.includes("..") || !/^[a-zA-Z0-9_][a-zA-Z0-9_./-]*(?:~[0-9]+|\^[0-9]*)*$/.test(base))
		throw new Error("Use one local base commit, branch or tag, for example HEAD~1.");
	// Use the requested repository even if called from a hook in another checkout.
	const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !/^GIT_/i.test(name)));
	function git(...args: string[]) {
		return utf8.decode(execFileSync("git", ["-C", resolve(project), "-c", "core.fsmonitor=", ...args], {
			cwd: fileURLToPath(new URL(".", import.meta.url)), windowsHide: true, timeout: 30_000, maxBuffer: 1024 * 1024,
			env: { ...env, GIT_ALLOW_PROTOCOL: "", GIT_NO_LAZY_FETCH: "1", GIT_NO_REPLACE_OBJECTS: "1", GIT_TERMINAL_PROMPT: "0" },
		}));
	}
	if (git("rev-parse", "--show-prefix").replace(/\r?\n$/, ""))
		throw new Error("The Unity project must be the Git working tree root.");
	function commit(rev: string) {
		const id = git("rev-parse", "--verify", rev + "^{commit}").trim();
		if (!/^(?:[\da-f]{40}|[\da-f]{64})$/.test(id)) throw new Error("Expected one local commit.");
		return id;
	}
	const from = commit(base), to = commit("HEAD");
	// With rename detection off both ends of a move contribute to the plan.
	function names(...args: string[]) {
		const output = git(...args);
		if (output && !output.endsWith("\0")) throw new Error("Incomplete Git output.");
		return output ? output.slice(0, -1).split("\0") : [];
	}
	const paths = names("diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--ignore-submodules=none",
		"--name-only", "-z", from, ...(worktree ? [] : [to]), "--");
	if (worktree) paths.push(...names("ls-files", "-z", "--others", "--exclude-standard", "--"));
	return { from, to: worktree ? "WORKTREE" : to, paths: [...new Set(paths)] };
}

async function main(args: string[]) {
	if (args.length === 1 && args[0] === "--help") { console.log(usage); return 0; }
	const worktree = args.at(-1) === "--worktree";
	if (worktree) args.pop();
	if (args.length < 3 || args.length > 4 || args.some(a => !a.trim())) throw new Error(usage);
	const [project, base, coverageFile, runFile] = args;
	const raw = await json(coverageFile);
	const coverage = raw?.tests !== undefined ? { testList: planOptions.testList.unwrap().parse(raw) }
		: z.strictObject({ checks: planOptions.checks, testList: planOptions.testList,
			dynamicReferences: planOptions.dynamicReferences }).refine(c => c.checks || c.testList).parse(raw);
	const testRun = runFile ? planOptions.testRun.unwrap().parse(await json(runFile)) : undefined;
	const { from, to, paths } = changes(project, base, worktree);
	const gaps = [];
	if (!paths.length) gaps.push("noChanges");
	if (paths.length > memorySourcesLimit) gaps.push("tooManyChanges");
	const unsupported = paths.filter(path => {
		try { return path !== path.trim() || path.length > 512 || /[\x00-\x1f]/.test(path) || sourcePath(path) !== path; }
		catch { return true; }
	});
	if (unsupported.length) gaps.push("unsupportedPaths");
	const range = { from, to, changedPaths: paths.length };
	if (gaps.length) {
		console.log(JSON.stringify({ range, recommendedRun: "full", releaseRequiresFullSuite: true, gaps,
			unsupportedCount: unsupported.length, unsupported: unsupported.slice(0, 12) }, null, 2));
		return 1;
	}
	const plan = await runProjectMemory({ action: "plan_checks", sources: paths, ...coverage, testRun }, project);
	if (!plan.success) throw new Error(String(plan.error));
	console.log(JSON.stringify({ range, ...plan }, null, 2));
	return plan.recommendedRun === "prioritizedFirst" && !testRun?.results.some(row => row.status === "Failed") ? 0 : 1;
}

try {
	process.exitCode = await main(process.argv.slice(2));
} catch (error) {
	const message = error instanceof Error ? error.message : String(error);
	console.error("Cannot plan changes. Run the full suite.", message.slice(0, 1000));
	process.exitCode = 2;
}
