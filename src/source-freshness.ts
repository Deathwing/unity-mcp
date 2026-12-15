/**
 * Script-source freshness for unity_get_status: "the editor is ready" is not
 * "the editor runs the code on disk". A script edited outside the editor stays
 * unimported until the editor notices (an unfocused editor waits for focus), so
 * menu items, run_command and tests keep running the previous assembly.
 *
 * The plugin answers this itself: its port file carries `sources` from a
 * background sweep that compares every script with the last compile of ITS
 * assembly. That is used whenever present; a plugin that advertises the
 * `source_freshness` capability but has not published yet (a few seconds after
 * a domain reload) gets no guess. Only with the bridge down or an older plugin
 * does a bounded, asynchronous filesystem comparison stand in — the newest
 * .cs/.asmdef/.asmref under Assets/ and local packages against the newest
 * Library/ScriptAssemblies/*.dll. It is labelled heuristic and never stated as
 * fact: a comment-only edit leaves the dll alone (false alarm), and a later
 * rebuild of another assembly hides a stale one.
 */
import * as fs from "node:fs";
import * as path from "node:path";

type JsonObject = Record<string, unknown>;

/** `sources` as the plugin writes it into the port file (plugin 0.15.3+). */
export interface PortFileSources {
	/** No pending source and no pending reload (omissions are reported apart). */
	fresh?: boolean;
	pending?: number;
	sample?: string[];
	reloadPending?: boolean;
	newestSourceUtc?: string;
	domainLoadedUtc?: string;
	omittedFromCompilation?: number;
	truncated?: boolean;
	checkedAgeMs?: number;
}

export const READY_STATUS = "Unity bridge is connected and ready.";
export const SOURCE_FRESHNESS_CAPABILITY = "source_freshness";

const SOURCE_EXTENSIONS = [".cs", ".asmdef", ".asmref"];

/** Names Unity's asset database ignores: hidden ('.x'), backup ('x~'), 'cvs', '*.tmp'. */
function isIgnoredName(name: string): boolean {
	return name.startsWith(".") || name.endsWith("~") || name.toLowerCase() === "cvs" || name.toLowerCase().endsWith(".tmp");
}

/** Assets/, embedded packages (Packages/<dir>) and local `file:` packages from the manifest. */
export async function sourceRoots(projectPath: string): Promise<string[]> {
	const roots = [path.join(projectPath, "Assets")];
	const packagesDir = path.join(projectPath, "Packages");
	try {
		for (const entry of await fs.promises.readdir(packagesDir, { withFileTypes: true })) {
			if (entry.isDirectory() && !isIgnoredName(entry.name)) roots.push(path.join(packagesDir, entry.name));
		}
	} catch {
		// no Packages folder
	}
	try {
		const manifest = JSON.parse(await fs.promises.readFile(path.join(packagesDir, "manifest.json"), "utf8")) as { dependencies?: Record<string, unknown> };
		for (const ref of Object.values(manifest.dependencies ?? {})) {
			if (typeof ref !== "string" || !ref.startsWith("file:") || ref.endsWith(".tgz")) continue;
			const target = path.resolve(packagesDir, ref.slice("file:".length));
			if (!roots.some((r) => path.resolve(r).toLowerCase() === target.toLowerCase())) roots.push(target);
		}
	} catch {
		// unreadable manifest: embedded packages only
	}
	return roots;
}

export interface HeuristicFreshness {
	heuristic: true;
	/** Some source is newer than every compiled editor assembly. Undefined when nothing was ever compiled. */
	possiblyStale?: boolean;
	newestSourceUtc?: string;
	newestAssemblyUtc?: string;
	/** Up to 5 project-relative sources newer than the newest assembly, newest first. */
	sample?: string[];
	scanned: number;
	truncated?: boolean;
	note: string;
}

async function mtimeMs(file: string): Promise<number | undefined> {
	try {
		return (await fs.promises.stat(file)).mtimeMs;
	} catch {
		return undefined; // vanished mid-scan
	}
}

/**
 * Bounded filesystem-only freshness guess (works with the bridge down).
 * Asynchronous, so a large project never blocks the event loop. Never throws;
 * resolves undefined when the project folder is unreadable.
 */
export async function scanSourceFreshnessHeuristic(
	projectPath: string,
	options: { maxFiles?: number; budgetMs?: number } = {},
): Promise<HeuristicFreshness | undefined> {
	const maxFiles = options.maxFiles ?? 20_000;
	const deadline = Date.now() + (options.budgetMs ?? 750);
	if (!(await mtimeMs(path.join(projectPath, "Assets")))) return undefined;

	let newestDll = 0;
	try {
		const dir = path.join(projectPath, "Library", "ScriptAssemblies");
		const dlls = (await fs.promises.readdir(dir)).filter((name) => name.toLowerCase().endsWith(".dll"));
		for (const t of await Promise.all(dlls.map((name) => mtimeMs(path.join(dir, name))))) newestDll = Math.max(newestDll, t ?? 0);
	} catch {
		// never compiled
	}

	const sources: { file: string; mtime: number }[] = [];
	let scanned = 0;
	let truncated = false;
	outer: for (const root of await sourceRoots(projectPath)) {
		const stack = [root];
		while (stack.length > 0) {
			if (scanned >= maxFiles || Date.now() > deadline) {
				truncated = true;
				break outer;
			}
			const dir = stack.pop()!;
			let entries: fs.Dirent[];
			try {
				entries = await fs.promises.readdir(dir, { withFileTypes: true });
			} catch {
				continue;
			}
			const files: string[] = [];
			for (const entry of entries) {
				if (isIgnoredName(entry.name)) continue;
				const full = path.join(dir, entry.name);
				if (entry.isDirectory()) {
					stack.push(full);
					continue;
				}
				if (!SOURCE_EXTENSIONS.some((ext) => entry.name.toLowerCase().endsWith(ext))) continue;
				if (scanned >= maxFiles) {
					truncated = true;
					break;
				}
				scanned++;
				files.push(full);
			}
			const times = await Promise.all(files.map(mtimeMs));
			files.forEach((file, i) => {
				const mtime = times[i];
				if (mtime !== undefined) sources.push({ file, mtime });
			});
			if (truncated) break outer;
		}
	}

	const newestSource = sources.reduce((max, s) => Math.max(max, s.mtime), 0);
	const iso = (ms: number) => (ms > 0 ? new Date(ms).toISOString() : undefined);
	const result: HeuristicFreshness = {
		heuristic: true,
		scanned,
		...(truncated && { truncated: true }),
		...(iso(newestSource) && { newestSourceUtc: iso(newestSource) }),
		...(iso(newestDll) && { newestAssemblyUtc: iso(newestDll) }),
		note: "",
	};
	if (newestDll === 0) {
		result.note = "No compiled editor assemblies found (Library/ScriptAssemblies) — the project has not been compiled yet.";
		return result;
	}
	const newer = sources.filter((s) => s.mtime > newestDll + 1000).sort((a, b) => b.mtime - a.mtime);
	result.possiblyStale = newer.length > 0;
	if (newer.length > 0) {
		result.sample = newer.slice(0, 5).map((s) => toProjectRelative(projectPath, s.file));
		result.note =
			`Filesystem comparison only (the editor's own check is unavailable): ${newer.length} script file(s) are newer than the newest compiled assembly, so the editor MAY still run the previous code. ` +
			"Not proof either way — a comment-only edit does not rebuild the assembly, and a rebuild of another assembly can hide a stale one. Once the bridge is connected, unity_manage_editor {action:\"get_state\"} reports sourceFresh exactly; refresh_assets imports and compiles changed scripts.";
	} else {
		result.note = "Filesystem comparison only: no script file is newer than the newest compiled assembly (a rebuild of another assembly can hide a stale one).";
	}
	return result;
}

function toProjectRelative(projectPath: string, file: string): string {
	const rel = path.relative(projectPath, file);
	return (rel.startsWith("..") ? file : rel).replace(/\\/g, "/");
}

function asSources(value: unknown): PortFileSources | undefined {
	return value !== null && typeof value === "object" && !Array.isArray(value) ? (value as PortFileSources) : undefined;
}

/** The status line for a ready editor whose script sources are (not) all loaded. */
export function readyStatusLine(sources: unknown): string {
	const s = asSources(sources);
	if (!s) return READY_STATUS;
	if (s.fresh === false) {
		const pending = typeof s.pending === "number" ? s.pending : 0;
		const example = Array.isArray(s.sample) && s.sample.length > 0 ? ` (e.g. ${s.sample[0]})` : "";
		if (pending > 0) {
			return `Unity bridge is connected and the editor is ready, but ${pending} script file(s) changed after their assembly was last compiled or are not imported yet${example} — run_command, menu items and tests may run the PREVIOUS code. Run unity_manage_editor {action:"refresh_assets"} first.`;
		}
		if (s.reloadPending) {
			return "Unity bridge is connected and the editor is ready, but a rebuilt assembly is not loaded yet (domain reload pending) — run_command, menu items and tests would run the PREVIOUS code until it reloads.";
		}
	}
	if (typeof s.omittedFromCompilation === "number" && s.omittedFromCompilation > 0) {
		return `Unity bridge is connected and ready, but Unity leaves ${s.omittedFromCompilation} imported script(s) out of their assembly's compile — unity_manage_editor {action:"refresh_assets"} re-registers them (omittedFromCompilation, repaired).`;
	}
	return READY_STATUS;
}

/**
 * Adds `sourceFreshness` to a unity_get_status result: the plugin's own answer
 * from the port file when present (and, for a ready editor, a status line that
 * says when it would run old code). A plugin that publishes its own check but
 * has not yet gets a "not published yet" note, never a guess. Otherwise the
 * labelled filesystem heuristic for `heuristicProject`.
 */
export async function applySourceFreshness(
	result: JsonObject,
	sources: unknown,
	options: { ready: boolean; heuristicProject?: string; pluginPublishes?: boolean },
): Promise<void> {
	const s = asSources(sources);
	if (s) {
		result.sourceFreshness = { ...s };
		if (options.ready) result.status = readyStatusLine(s);
		return;
	}
	if (options.pluginPublishes) {
		result.sourceFreshness = {
			published: false,
			note: "The editor has not published its script-source check yet (it runs a few seconds after the plugin starts or reloads); unity_manage_editor {action:\"get_state\"} reports sourceFresh.",
		};
		return;
	}
	if (!options.heuristicProject) return;
	const heuristic = await scanSourceFreshnessHeuristic(options.heuristicProject);
	if (!heuristic) return;
	result.sourceFreshness = heuristic;
	if (options.ready && heuristic.possiblyStale) {
		result.status = `${READY_STATUS} Script files may have changed after the last compile (heuristic, see sourceFreshness) — run unity_manage_editor {action:"refresh_assets"} before trusting run_command or menu results.`;
	}
}
