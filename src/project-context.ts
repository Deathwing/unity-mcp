import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { execFile } from "node:child_process";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { z } from "zod";
import { canonicalMemoryProject, checkMemoryCancellation, checkMemoryDirectory, memoryErrorCode, ProjectMemoryError, relativeProjectPath } from "./project-memory-index.js";
import { documentPath, scanContext, sensitiveText, type ContextFile, type Snapshot } from "./project-context-index.js";
import { currentSessionScope, type SessionScope } from "./session-scope.js";

const options = z.strictObject({
	action: z.enum(["search", "references", "refresh", "watch", "status", "stop", "history"]),
	query: z.string().trim().min(1).max(200).optional().describe("Literal text, declaration, asset path or GUID."),
	documents: z.array(z.string().min(1).max(512)).max(16).optional().describe("Explicit project-relative .md/.mdx/.txt/.rst files. Repeat for the same scope."),
	path: z.string().min(1).max(512).optional().describe("Indexed file for history or optional outgoing references filter."),
	unresolvedOnly: z.boolean().optional().describe("References without a unique local target, excluding built-in patterns."),
	limit: z.int().min(1).max(30).optional(),
	offset: z.int().min(0).max(200_000).optional(),
	force: z.boolean().optional().describe("Rehash even unchanged files."),
	expectedFingerprint: z.string().regex(/^[a-f0-9]{64}$/).optional().describe("Reject results from a changed or incomplete index."),
});
const inputSchema = z.toJSONSchema(options, { target: "draft-7", io: "input" }) as Tool["inputSchema"];
delete inputSchema.$schema;
export const PROJECT_CONTEXT_TOOL: Tool = {
	name: "unity_project_context",
	description: "Search project source, C# declarations, Unity GUID references and selected docs. Inspect file history or watch a scope for changes in this server.",
	inputSchema,
};

type Scope = {
	owner?: SessionScope;
	key: string;
	root: string;
	docs: string[];
	snapshot?: Snapshot;
	generation: number;
	timer?: NodeJS.Timeout;
	busy: boolean;
	abort: AbortController;
	error?: string;
	lastUpdate?: Pick<Snapshot["summary"], "scannedAt" | "changes" | "examples" | "fingerprint">;
};
// Distinct session objects may share a transport ID, especially across server cores.
const scopes = new Set<Scope>();
const closed = new WeakSet<SessionScope>();
const intervalMs = 15_000;

function dispose(scope: Scope) {
	scopes.delete(scope);
	clearTimeout(scope.timer);
	scope.abort.abort();
}

export function disposeProjectContexts(owner = currentSessionScope()) {
	if (owner) closed.add(owner);
	for (const scope of scopes) if (scope.owner === owner) dispose(scope);
}

function summary(scope: Scope, checked: boolean) {
	return { ...scope.snapshot?.summary, documents: scope.docs, generation: scope.generation, watching: !!scope.timer,
		...(scope.timer && { intervalMs }), refreshing: scope.busy, lastError: scope.error,
		...(!checked && { lastUpdate: scope.lastUpdate }),
		freshness: !checked || scope.error ? "unverified" : scope.snapshot?.summary.complete ? "checked" : "partial" };
}

async function refresh(scope: Scope, force = false, signal?: AbortSignal) {
	if (scope.busy) throw new ProjectMemoryError("INDEX_BUSY", "A scan is running for this scope. Retry after status reports refreshing false.");
	scope.busy = true;
	try {
		const stop = signal ? AbortSignal.any([signal, scope.abort.signal]) : scope.abort.signal;
		const next = await scanContext(scope.root, scope.docs, scope.snapshot?.files, stop, force);
		checkMemoryCancellation(stop);
		const { scannedAt, changes, examples, fingerprint } = next.summary;
		if (scope.snapshot && (scope.snapshot.summary.fingerprint !== fingerprint || Object.values(changes).some(Boolean)))
			scope.lastUpdate = { scannedAt, changes, examples, fingerprint };
		scope.snapshot = next;
		scope.generation++;
		scope.error = undefined;
		return next;
	} catch (error) {
		scope.error = memoryErrorCode(error);
		throw error;
	} finally { scope.busy = false; }
}

function schedule(scope: Scope) {
	clearTimeout(scope.timer);
	scope.timer = setTimeout(async () => {
		try {
			if (!scope.busy) await refresh(scope);
		} catch { /* Last failure is visible on status. */ }
		finally { if (!scope.abort.signal.aborted) schedule(scope); }
	}, intervalMs).unref();
}

function resolution(snapshot: Snapshot, guid: string) {
	const paths = snapshot.targets.get(guid) ?? [];
	const status = /^0{16}[def]0{15}$/.test(guid) ? "builtInPattern"
		: paths.length > 1 ? "ambiguous"
		: paths.length === 1 && !snapshot.metadataOnly.has(paths[0]) ? "local"
		: !snapshot.summary.complete ? "indexIncomplete"
		: paths.length ? "metadataOnly" : "notIndexed";
	return { guid, status, targets: paths.slice(0, 4), targetCount: paths.length } as const;
}

function references(snapshot: Snapshot, selected: string | undefined, unresolvedOnly: boolean, offset: number, limit: number, signal?: AbortSignal) {
	const counts = { local: 0, ambiguous: 0, builtInPattern: 0, indexIncomplete: 0, metadataOnly: 0, notIndexed: 0 };
	const items = [];
	let total = 0;
	for (const name of selected ? [selected] : [...snapshot.files.keys()].sort()) {
		checkMemoryCancellation(signal);
		const file = snapshot.files.get(name)!;
		for (const { guid, line } of file.references) {
			const ref = resolution(snapshot, guid);
			counts[ref.status]++;
			if (unresolvedOnly && (ref.status === "local" || ref.status === "builtInPattern")) continue;
			if (total++ < offset || items.length >= limit) continue;
			items.push({ path: name, hash: file.hash, line, evidence: file.kind === "script" ? "stringLiteral" : "guidField", ...ref });
		}
	}
	return { counts, items, total, nextOffset: offset + limit < total ? offset + limit : null,
		scope: "Local metadata only. Unindexed GUIDs may belong to external packages. Validate in Unity before diagnosing a missing asset." };
}

function search(snapshot: Snapshot, query: string, offset: number, limit: number, signal?: AbortSignal) {
	const { files, targets } = snapshot;
	const needle = query.toLowerCase();
	const matchingGuids = new Set([needle]);
	for (const [guid, paths] of targets) if (paths.some(path => path.toLowerCase().includes(needle))) matchingGuids.add(guid);
	const matches: { file: ContextFile; score: number; line?: number; symbol?: string; symbolKind?: string;
		reference?: ReturnType<typeof resolution> }[] = [];
	for (const file of files.values()) {
		checkMemoryCancellation(signal);
		const path = file.path.toLowerCase();
		const symbol = file.symbols.find(item => item.name.toLowerCase() === needle);
		const reference = file.references.find(ref => matchingGuids.has(ref.guid));
		if (symbol) matches.push({ file, score: 6, line: symbol.line, symbol: symbol.name, symbolKind: symbol.kind });
		else if (file.guid === needle || path === needle) matches.push({ file, score: 5 });
		else if (reference) {
			matches.push({ file, score: 4, line: reference.line, reference: resolution(snapshot, reference.guid) });
		} else {
			const at = file.text.toLowerCase().indexOf(needle);
			if (at >= 0) {
				let line = 1;
				for (let i = 0; i < at; i++) if (file.text[i] === "\n") line++;
				matches.push({ file, score: 3, line });
			} else if (path.includes(needle)) matches.push({ file, score: file.kind === "meta" ? 1 : 2 });
		}
	}
	matches.sort((a, b) => b.score - a.score || a.file.path.localeCompare(b.file.path));
	const items = matches.slice(offset, offset + limit).map(({ file, score, line, ...evidence }) => {
		let excerpt: string | undefined;
		if (line && file.text) {
			let start = 0;
			for (let i = 1; i < line; i++) start = file.text.indexOf("\n", start) + 1;
			excerpt = file.text.slice(start, start + 240).split("\n", 1)[0].trim();
		}
		return { path: file.path, kind: file.kind, hash: file.hash, modifiedAt: file.modifiedAt, guid: file.guid ?? files.get(file.path + ".meta")?.guid,
			line, excerpt, ...evidence };
	});
	return { total: matches.length, items, nextOffset: offset + limit < matches.length ? offset + limit : null };
}

const execute = promisify(execFile);
async function history(root: string, file: ContextFile, limit: number, signal?: AbortSignal) {
	const env = Object.fromEntries(Object.entries(process.env).filter(([name]) => !/^GIT_/i.test(name)));
	async function git(...args: string[]) {
		const { stdout } = await execute("git", ["-C", root, "--no-pager", "-c", "core.fsmonitor=", ...args], {
			env: { ...env, GIT_NO_LAZY_FETCH: "1", GIT_ALLOW_PROTOCOL: "", GIT_OPTIONAL_LOCKS: "0", GIT_TERMINAL_PROMPT: "0",
				GIT_NO_REPLACE_OBJECTS: "1", GIT_LITERAL_PATHSPECS: "1" },
			cwd: fileURLToPath(new URL(".", import.meta.url)), windowsHide: true, signal, timeout: 5000, maxBuffer: 128 * 1024,
		});
		return stdout.trimEnd();
	}
	try {
		// Avoid upward repository discovery, Git directory links and gitfile redirects.
		await checkMemoryDirectory(join(root, ".git"));
		if (await git("rev-parse", "--show-prefix")) throw new Error();
		const head = await git("rev-parse", "--verify", "HEAD^{commit}");
		if (!/^(?:[a-f0-9]{40}|[a-f0-9]{64})$/.test(head)) throw new Error();
		const result = await git("log", "--no-show-signature", "--no-notes", "--no-decorate", "--no-color", "--no-ext-diff",
			"--no-textconv", "--no-renames", "--format=%H%x00%cI%x00%s", "-n", String(limit + 1), head, "--", file.path);
		const commits = result ? result.split(/\r?\n/).map(entry => {
			const [id, date, subject = ""] = entry.split("\0");
			if (!/^(?:[a-f0-9]{40}|[a-f0-9]{64})$/.test(id) || !date || Number.isNaN(Date.parse(date))) throw new Error();
			return { id, date, subject: sensitiveText.test(subject) ? "[redacted]" : subject.slice(0, 240) };
		}) : [];
		return { head, path: file.path, workingFileHash: file.hash, commits: commits.slice(0, limit), truncated: commits.length > limit };
	} catch {
		checkMemoryCancellation(signal);
		throw new ProjectMemoryError("HISTORY_UNAVAILABLE", "Expected a local Git working tree rooted at the selected project with a readable HEAD and bounded log.");
	}
}

export async function runProjectContext(args: Record<string, unknown>, project: string, signal?: AbortSignal): Promise<Record<string, unknown>> {
	try {
		checkMemoryCancellation(signal);
		const parsed = options.safeParse(args);
		if (!parsed.success) throw new ProjectMemoryError("INVALID_ARGUMENT", z.prettifyError(parsed.error));
		const { action, documents, query, path, limit = 10, offset, force, expectedFingerprint, unresolvedOnly } = parsed.data;
		if ((action === "search") !== !!query || (action !== "references" && ((action === "history") !== !!path || unresolvedOnly !== undefined))
			|| (offset !== undefined && action !== "search" && action !== "references")
			|| (["stop", "status"].includes(action) && (force || expectedFingerprint)))
			throw new ProjectMemoryError("INVALID_ARGUMENT", "Use query for search, path for history, optional path or unresolvedOnly for references, and offset for search or references.");
		const root = await canonicalMemoryProject(project);
		const docs = [...new Set((documents ?? []).map(documentPath))].sort();
		const key = JSON.stringify([root, docs]);
		const selected = path && relativeProjectPath(path);
		const owner = currentSessionScope();
		if (owner && closed.has(owner)) throw new ProjectMemoryError("SESSION_CLOSED", "This MCP session has closed.");
		let scope = [...scopes].find(item => item.owner === owner && item.key === key);
		if (action === "stop") {
			if (scope) dispose(scope);
			return { success: true, stopped: !!scope };
		}
		if (action === "status") return { success: true, index: scope ? summary(scope, false) : null };
		if (!scope) {
			if (scopes.size >= 3) {
				const idle = [...scopes].find(item => !item.timer && !item.busy);
				if (!idle) throw new ProjectMemoryError("INDEX_LIMIT", "Stop a watched scope before opening another.");
				dispose(idle);
			}
			scope = { owner, key, root, docs, generation: 0, busy: false, abort: new AbortController() };
		}
		scopes.delete(scope);
		scopes.add(scope);
		const snapshot = await refresh(scope, force, signal);
		if (expectedFingerprint && (!snapshot.summary.complete || snapshot.summary.fingerprint !== expectedFingerprint))
			return { success: false, code: "STALE_INDEX", error: "The evidence changed or could not be verified.", index: summary(scope, true) };
		if (action === "watch") schedule(scope);
		const index = summary(scope, true);
		if (query) return { success: true, index, ...search(snapshot, query, offset ?? 0, limit, signal) };
		if (selected && !snapshot.files.has(selected))
			return { success: false, code: "NOT_INDEXED", error: "Select an indexed file in this scope.", index };
		if (action === "references")
			return { success: true, index, ...references(snapshot, selected, !!unresolvedOnly, offset ?? 0, limit, signal) };
		if (selected) {
			return { success: true, index, history: await history(root, snapshot.files.get(selected)!, limit, signal) };
		}
		return { success: true, index };
	} catch (error) {
		if (signal?.aborted) return { success: false, code: "CANCELED", error: "Project context request canceled." };
		if (error instanceof ProjectMemoryError) return { success: false, code: error.code, error: error.message };
		return { success: false, code: memoryErrorCode(error), error: "Could not read the selected project." };
	}
}
