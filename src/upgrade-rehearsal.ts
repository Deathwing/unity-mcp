import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { canonicalMemoryProject, checkMemoryDirectory, fileInfo, readFile, readMemoryFile, sha256 } from "./project-memory-index.js";
import { isObject, toolSchema, type Obj } from "./player-scenario.js";

const editor = z.string().regex(/^\d{1,4}\.\d{1,2}\.\d{1,3}[abfp]\d{1,3}$/);
const packageId = z.string().regex(/^[a-z][a-z0-9-]*(?:\.[a-z0-9-]+)+$/).max(128);
const version = z.string().regex(/^\d{1,5}\.\d{1,5}\.\d{1,5}(?:-[a-zA-Z0-9.-]+)?$/).max(80);
const packages = z.record(packageId, version).refine(p => Object.keys(p).length <= 32);
const options = z.strictObject({
	action: z.enum(["plan", "stage", "validate"]).default("plan"),
	targetEditor: editor.optional().describe("Exact Editor version to rehearse. Defaults to the version recorded by the source project."),
	packages: packages.optional().describe("New exact registry versions for up to 32 direct package dependencies."),
	approve: z.string().regex(/^[a-f0-9]{64}$/).optional(), runId: z.uuid().optional(),
});
export const UPGRADE_REHEARSAL_TOOL: Tool = {
	name: "unity_upgrade_rehearsal",
	description: "Rehearse an Editor or UPM upgrade in an isolated copy. Plan, stage reviewed project inputs, then validate the selected Editor's own migration, package resolution, asset GUIDs, compiler log and EditMode test results.",
	inputSchema: toolSchema(options),
};
const scopes = ["Assets", "Packages", "ProjectSettings"];
const versionFile = "ProjectSettings/ProjectVersion.txt", manifestFile = "Packages/manifest.json", lockFile = "Packages/packages-lock.json";
const storage = "Library/UnityMCP/UpgradeRehearsals";
const MiB = 1024 * 1024;
interface Entry { path: string; hash: string; guid?: string }
type Problem = { kind: string; detail: string };
const decode = (b: Buffer) => b.toString("utf8").replace(/^\uFEFF/, "");
function jsonFile(bytes: Buffer) {
	const obj: unknown = JSON.parse(decode(bytes));
	if (!isObject(obj)) throw new Error("Expected a JSON object.");
	return obj;
}
function deps(obj: Obj) {
	if (!isObject(obj.dependencies)) throw new Error("Expected a project package dependencies object.");
	return obj.dependencies;
}
function ordered<T>(obj: Record<string, T>) {
	return Object.fromEntries(Object.keys(obj).sort().map(key => [key, obj[key]]));
}
function editorParts(v: string) {
	const match = /^(\d+)\.(\d+)(?:\.(\d+)(?:([abfp])(\d+))?)?$/.exec(v);
	if (!match) throw new Error("Unsupported Unity version " + v);
	return [Number(match[1]), Number(match[2]), Number(match[3] ?? 0), "abfp".indexOf(match[4] ?? "a"), Number(match[5] ?? 0)];
}
function older(left: string, right: string) {
	const a = editorParts(left), b = editorParts(right);
	for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return a[i] < b[i];
	return false;
}

// Use ordinary files and private copies only. Never copy a junction, hardlink, Library cache or Git database.
async function snapshot(root: string, signal: AbortSignal, destination?: string) {
	const files: Entry[] = [], dirs: string[] = [], embedded: { manifest: Obj; directory: string }[] = [];
	let count = 0, bytes = 0, newestInputMs = 0;
	let manifest: Obj | undefined, lock: Obj | undefined, sourceEditor: string | undefined;
	async function visit(relative: string) {
		signal.throwIfAborted();
		const full = path.join(root, relative);
		await checkMemoryDirectory(full);
		dirs.push(relative);
		if (destination) await fs.mkdir(path.join(destination, relative));
		const entries = await fs.readdir(full, { withFileTypes: true });
		count += entries.length;
		if (count > 40000) throw new Error("Rehearsal exceeds the 40,000-entry budget.");
		for (const e of entries.sort((a, b) => a.name < b.name ? -1 : a.name === b.name ? 0 : 1)) {
			signal.throwIfAborted();
			if (e.name.toLowerCase() === ".git") continue;
			const key = relative + "/" + e.name;
			if (e.isDirectory()) { await visit(key); continue; }
			const filename = path.join(root, key);
			const stat = await fileInfo(filename, 128 * MiB);
			newestInputMs = Math.max(newestInputMs, Number(stat.mtimeNs) / 1000000);
			bytes += Number(stat.size);
			if (bytes > 512 * MiB) throw new Error("Rehearsal exceeds the 512 MiB input budget.");
			const content = await readFile(filename, stat, signal);
			const guid = key.startsWith("Assets/") && key.endsWith(".meta") ? /^guid:[ \t]*([a-f0-9]{32})[ \t]*\r?$/im.exec(decode(content))?.[1].toLowerCase() : undefined;
			files.push({ path: key, hash: sha256(content), ...(guid && { guid }) });
			if (key === manifestFile) manifest = jsonFile(content);
			if (key === lockFile) lock = jsonFile(content);
			if (key === versionFile) sourceEditor = editor.parse(/^m_EditorVersion:[ \t]*(\S+)/m.exec(decode(content))?.[1]);
			if (/^Packages\/[^/]+\/package\.json$/.test(key)) embedded.push({ manifest: jsonFile(content), directory: relative });
			if (destination) await fs.writeFile(path.join(destination, key), content, { flag: "wx", mode: Number(stat.mode) & 0o777 });
		}
	}
	for (const scope of scopes) await visit(scope);
	if (!manifest || !sourceEditor) throw new Error("The project must contain Packages/manifest.json and ProjectSettings/ProjectVersion.txt.");
	return { files, dirs, embedded, bytes, manifest, lock, sourceEditor, newestInputMs, fingerprint: sha256(JSON.stringify([dirs, files])) };
}
type Snapshot = Awaited<ReturnType<typeof snapshot>>;
function compatibility(state: Snapshot, target: string, requested: Record<string, string>) {
	const issues: Problem[] = [];
	const issue = (kind: string, detail: string) => issues.push({ kind, detail });
	const direct = deps(state.manifest);
	if (older(target, state.sourceEditor)) issue("editor-downgrade", state.sourceEditor + " to " + target);
	const copiedPackages = new Set(state.embedded.map(p => p.directory));
	for (const { manifest, directory } of [{ manifest: state.manifest, directory: "Packages" }, ...state.embedded]) {
		for (const [id, spec] of Object.entries(isObject(manifest.dependencies) ? manifest.dependencies : {})) {
			if (typeof spec === "string" && spec.startsWith("file:")) {
				const relative = spec.slice(5);
				const resolved = path.posix.normalize(directory + "/" + relative);
				// UPM local folder dependencies are relative to the containing manifest.
				if (relative && !/[:%?#\\]/.test(relative) && !relative.startsWith("/") && copiedPackages.has(resolved)) continue;
			}
			if (typeof spec !== "string" || /^(?:file:|git\+file:|[./\\]|[a-z]:[\\/])/i.test(spec)) issue("local-package-dependency", id);
		}
	}
	for (const { manifest: pkg } of state.embedded) {
		if (typeof pkg.name !== "string") { issue("invalid-embedded-package", "Missing package name"); continue; }
		if (Object.hasOwn(requested, pkg.name)) issue("embedded-package-overrides-registry", pkg.name);
		const minimum = pkg.unity && String(pkg.unity) + (pkg.unityRelease ? "." + pkg.unityRelease : "");
		if (typeof minimum === "string" && minimum) {
			if (!/^\d{1,4}\.\d{1,2}(?:\.\d{1,3}(?:[abfp]\d{1,3})?)?$/.test(minimum)) issue("invalid-minimum-editor", pkg.name + " declares " + minimum);
			else if (older(target, minimum)) issue("minimum-editor-version", pkg.name + " requires " + minimum);
		}
	}
	for (const id of Object.keys(requested)) if (!Object.hasOwn(direct, id)) issue("unknown-direct-package", id);
	return issues;
}
function pins(lock?: Obj) {
	const result: Record<string, string> = Object.create(null);
	if (isObject(lock?.dependencies)) for (const [id, entry] of Object.entries(lock.dependencies))
		if (isObject(entry) && typeof entry.version === "string") result[id] = entry.version;
	return result;
}
async function ownedDirectories(root: string, relative: string) {
	let parent = root;
	for (const part of relative.split("/")) {
		parent = path.join(parent, part);
		await fs.mkdir(parent).catch(e => { if (e.code !== "EEXIST") throw e; });
		await checkMemoryDirectory(parent);
	}
	return parent;
}

const receiptSchema = z.strictObject({
	runId: z.uuid(), root: z.string(), sourceEditor: editor, targetEditor: editor, requested: packages,
	fingerprint: z.string(), files: z.array(z.object({ path: z.string(), hash: z.string(), guid: z.string().optional() })).max(40000),
	originalPins: z.record(z.string(), z.string()), stagedAt: z.number(),
});
function runPaths(root: string, id: string) {
	const run = path.join(root, storage, id);
	const project = path.join(run, "Project"), log = path.join(run, "editor.log"), results = path.join(run, "results.xml");
	return { run, project, log, results, editorArgs: ["-batchmode", "-accept-apiupdate", "-projectPath", project,
		"-runTests", "-testPlatform", "EditMode", "-testResults", results, "-logFile", log] };
}
function analyzeTests(xml: string) {
	// Unity Test Framework writes an NUnit 3 document. Require a completed root and matching leaf counts.
	const cleaned = xml.replace(/<!\[CDATA\[[\s\S]*?\]\]>|<!--[\s\S]*?-->/g, "");
	const root = /^\s*(?:<\?xml[^?]*\?>\s*)?<test-run\s+([^>]*)>/.exec(cleaned)?.[1];
	if (!root || !/<\/test-run>\s*$/.test(cleaned)) return;
	const attrs = (raw: string) => Object.fromEntries([...raw.matchAll(/([\w-]+)="([^"]*)"/g)].map(m => [m[1], m[2]]));
	const summary = attrs(root);
	const cases = [...cleaned.matchAll(/<test-case\s+([^>]+)>/g)].map(m => attrs(m[1]));
	const failed = cases.filter(c => c.result === "Failed");
	const passed = cases.filter(c => c.result === "Passed").length;
	const skipped = cases.filter(c => c.result === "Skipped").length;
	const inconclusive = cases.filter(c => c.result === "Inconclusive").length;
	if (!cases.length || !summary["end-time"] || Number(summary.total) !== cases.length || Number(summary.passed) !== passed ||
		Number(summary.failed) !== failed.length || Number(summary.skipped) !== skipped || Number(summary.inconclusive) !== inconclusive ||
		passed + failed.length + skipped + inconclusive !== cases.length) return;
	return { result: summary.result, total: cases.length, passed, failed: failed.length, skipped, inconclusive,
		failures: failed.slice(0, 20).map(c => String(c.fullname).slice(0, 512)) };
}

async function validate(root: string, runId: string, signal: AbortSignal) {
	const where = runPaths(root, runId);
	const relative = storage + "/" + runId;
	const receipt = receiptSchema.parse(jsonFile(await readMemoryFile(root, relative + "/receipt.json", 16 * MiB, signal)));
	if (receipt.root !== root || receipt.runId !== runId) throw new Error("The rehearsal receipt belongs to a different source or run.");
	const migrated = await snapshot(where.project, signal);
	const issues = compatibility(migrated, receipt.targetEditor, {});
	const problem = (kind: string, detail: string) => issues.push({ kind, detail });
	const current = new Map(migrated.files.map(f => [f.path, f]));
	const originals = new Map(receipt.files.map(f => [f.path, f]));
	const changed: string[] = [], seenGuids = new Set<string>();
	for (const entry of migrated.files) if (entry.guid) {
		if (seenGuids.has(entry.guid)) problem("duplicate-asset-guid", entry.path);
		seenGuids.add(entry.guid);
	}
	for (const file of new Set([...originals.keys(), ...current.keys()])) {
		const before = originals.get(file), after = current.get(file);
		if (before?.hash === after?.hash) continue;
		changed.push(file);
		if (before?.guid && !seenGuids.has(before.guid)) problem("lost-asset-guid", file);
	}
	const resolved = pins(migrated.lock), direct = deps(migrated.manifest);
	const changedPackages = [...new Set([...Object.keys(receipt.originalPins), ...Object.keys(resolved)])]
		.filter(id => receipt.originalPins[id] !== resolved[id]).map(id => ({ id, before: receipt.originalPins[id], after: resolved[id] }));
	const evidence = async (name: string, max: number) => {
		try {
			const info = await fileInfo(path.join(where.run, name), max);
			if (Number(info.mtimeMs) + 1000 < receipt.stagedAt) throw new Error("Stale rehearsal evidence.");
			return { text: decode(await readMemoryFile(root, relative + "/" + name, max, signal)), mtime: Number(info.mtimeNs) / 1000000 };
		} catch (e) { if ((e as NodeJS.ErrnoException).code === "ENOENT") return { text: "", mtime: 0 }; throw e; }
	};
	const [{ text: log }, { text: xml, mtime: resultsTime }] = await Promise.all([evidence("editor.log", 32 * MiB), evidence("results.xml", 16 * MiB)]);
	const lines = log.split(/\r?\n/);
	const header = lines.indexOf("COMMAND LINE ARGUMENTS:");
	const argv = header < 0 ? [] : lines.slice(header + 2, header + 50);
	const arg = (key: string) => { const i = argv.indexOf(key); return i < 0 ? undefined : argv[i + 1]; };
	const same = (v: string | undefined, dest: string) => v !== undefined && path.isAbsolute(v) && path.relative(dest, v) === "";
	const editorVersion = /^Initialize engine version:\s*(\S+)/m.exec(log)?.[1];
	const bound = same(arg("-projectPath"), where.project) && same(arg("-testResults"), where.results) &&
		same(arg("-logFile"), where.log) && argv.includes("-runTests") && arg("-testPlatform")?.toLowerCase() === "editmode" &&
		!argv.some(a => /^-(?:testFilter|testNames|testCategory|assemblyNames|testSettingsFile)$/i.test(a));
	const errors = lines.filter(l => /\berror CS\d{4}\b|^Scripts have compiler errors\.|An error occurred while resolving packages|^Failed to resolve packages:/i.test(l));
	for (const error of errors.slice(0, 12)) problem("editor-error", error.slice(0, 512));
	if (log && editorVersion && editorVersion !== receipt.targetEditor) problem("wrong-editor", editorVersion);
	const exit = /^Test run completed\. Exiting with code (\d+)/m.exec(log)?.[1];
	if (exit && exit !== "0") problem("test-run-failed", "Exit code " + exit);
	const tests = xml ? analyzeTests(xml) : undefined;
	if (tests && (tests.result === "Failed" || tests.failed)) problem("test-failures", String(tests.failed));
	const missing: string[] = [];
	for (const [id, target] of Object.entries(receipt.requested))
		if (resolved[id] !== target || direct[id] !== target) {
			const mismatch = id + " expected " + target + ", resolved " + (resolved[id] ?? "missing");
			if (bound && exit !== undefined) problem("unresolved-package", mismatch);
			else missing.push(mismatch);
		}
	if (!bound) missing.push("matching unfiltered batch command");
	if (editorVersion !== receipt.targetEditor || migrated.sourceEditor !== receipt.targetEditor) missing.push("target Editor migration");
	if (!tests || !["Passed", "Skipped:Ignored", "Skipped"].includes(tests.result) || !tests.passed || tests.failed || tests.inconclusive ||
		!/<property name="platform" value="EditMode"\s*\/>/.test(xml)) missing.push("completed passing EditMode test results");
	if (xml && migrated.newestInputMs > resultsTime + 1) missing.push("test results newer than the staged inputs");
	if (!lines.some(line => line.startsWith("Saving results to: ") && same(line.slice(19).trim(), where.results))) missing.push("test runner saved the staged results file");
	if (exit !== "0") missing.push("successful test runner exit");
	return { runId, status: issues.length ? "failed" : missing.length ? "incomplete" : "validated", targetEditor: receipt.targetEditor,
		editorVersion, projectEditor: migrated.sourceEditor, missing, issues: issues.slice(0, 40), issueCount: issues.length, tests,
		changed: changed.slice(0, 80), changedCount: changed.length, changedPackages: changedPackages.slice(0, 60), changedPackageCount: changedPackages.length };
}

export async function runUpgradeRehearsal(args: Obj, project: string, signal?: AbortSignal) {
	const input = options.parse(args);
	const root = await canonicalMemoryProject(project);
	const timeout = AbortSignal.timeout(240000);
	const cancel = signal ? AbortSignal.any([signal, timeout]) : timeout;
	if (input.action === "validate") {
		if (!input.runId || input.targetEditor || input.packages || input.approve) throw new Error("Validate using the staged runId.");
		return validate(root, input.runId, cancel);
	}
	if (input.runId || (input.action === "plan" && input.approve)) throw new Error("Use stage with the approved plan, or validate with a runId.");
	const source = await snapshot(root, cancel);
	const target = input.targetEditor ?? source.sourceEditor;
	const requested = ordered(input.packages ?? {});
	if (target === source.sourceEditor && !Object.keys(requested).some(id => deps(source.manifest)[id] !== requested[id]))
		throw new Error("Select an Editor or package version change.");
	const issues = compatibility(source, target, requested);
	const reviewToken = sha256(JSON.stringify([root, source.fingerprint, target, requested]));
	const plan = { sourceEditor: source.sourceEditor, targetEditor: target, fileCount: source.files.length, bytes: source.bytes,
		packages: Object.entries(requested).map(([id, after]) => ({ id, before: deps(source.manifest)[id], after })),
		issues: issues.slice(0, 40), issueCount: issues.length, canStage: !issues.length };
	if (input.action === "plan") return { ...plan, ...(!issues.length && { reviewToken }) };
	if (input.approve !== reviewToken || issues.length) throw new Error("Resolve compatibility issues and approve the current project snapshot.");
	const runId = randomUUID();
	const where = runPaths(root, runId);
	await ownedDirectories(root, storage);
	await fs.mkdir(where.run);
	try {
		await fs.mkdir(where.project);
		const copied = await snapshot(root, cancel, where.project);
		if (copied.fingerprint !== source.fingerprint) throw new Error("Source changed during staging. Refresh the plan.");
		if (Object.keys(requested).length) {
			const manifest = { ...copied.manifest, dependencies: { ...deps(copied.manifest), ...requested } };
			await fs.writeFile(path.join(where.project, manifestFile), JSON.stringify(manifest, null, 2) + "\n");
		}
		const receipt = { runId, root, sourceEditor: source.sourceEditor, targetEditor: target, requested, fingerprint: source.fingerprint,
			files: source.files, originalPins: pins(source.lock), stagedAt: Date.now() };
		await fs.writeFile(path.join(where.run, "receipt.json"), JSON.stringify(receipt), { flag: "wx" });
	} catch (e) {
		await fs.rm(where.run, { recursive: true, force: true });
		throw e;
	}
	return { ...plan, runId, project: where.project, editorArgs: where.editorArgs, status: "awaiting-editor", sourceFingerprint: source.fingerprint };
}
