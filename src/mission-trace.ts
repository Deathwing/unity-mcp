import { createHash } from "node:crypto";
import * as path from "node:path";
import { canonicalMemoryProject, readMemoryFile } from "./project-memory-index.js";

const FORMAT = "unity-mission-trace-v1";
const KINDS = ["input", "event", "state", "write", "frame", "checkpoint"] as const;
type Kind = typeof KINDS[number];
type Fields = Record<string, string>;
type Entry = { tick: number; sequence: number; kind: Kind; name: string; fields: Fields };
type Trace = { scenario: string; seed: number; maxTicks: number; maxEntries: number; dropped: number;
	rejected: number; droppedThroughTick: number | null; entries: Entry[] };
type Observation = { occurrence: number; entry: Entry };

const isRecord = (value: unknown): value is Record<string, unknown> => !!value && typeof value === "object" && !Array.isArray(value);
const within = (value: unknown, min: number, max: number): value is number =>
	typeof value === "number" && Number.isSafeInteger(value) && value >= min && value <= max;
const name = (value: unknown): value is string =>
	typeof value === "string" && value.length <= 64 && /\P{White_Space}/u.test(value) && !/\p{Cc}/u.test(value);

function parseTrace(raw: unknown): Trace {
	if (!isRecord(raw) || raw.format !== FORMAT ||
		!name(raw.scenario) || !within(raw.seed, -2147483648, 2147483647) ||
		!within(raw.maxTicks, 1, 4096) || !within(raw.maxEntries, 1, 512) ||
		!within(raw.dropped, 0, Number.MAX_SAFE_INTEGER) || !within(raw.rejected, 0, Number.MAX_SAFE_INTEGER) ||
		(raw.dropped === 0 ? raw.droppedThroughTick !== null : !within(raw.droppedThroughTick, 0, Number.MAX_SAFE_INTEGER)) ||
		!Array.isArray(raw.entries) || raw.entries.length > raw.maxEntries)
		throw new Error("Invalid mission trace envelope.");
	const { scenario, seed, maxTicks, maxEntries, dropped, rejected } = raw;
	const droppedThroughTick = raw.droppedThroughTick as number | null;
	let sequence = dropped;
	let tick = droppedThroughTick ?? 0;
	const entries: Entry[] = raw.entries.map((entry: unknown, index: number) => {
		if (!isRecord(entry) || !within(entry.tick, tick, Number.MAX_SAFE_INTEGER) ||
			!within(entry.sequence, sequence + 1, sequence + 1) || !name(entry.name) ||
			!KINDS.includes(entry.kind as Kind) || !isRecord(entry.fields))
			throw new Error(`Invalid mission trace entry ${index}.`);
		const fields = Object.entries(entry.fields);
		if (fields.length > 24 || fields.some(([key, value]) => !name(key) || typeof value !== "string" || value.length > 256))
			throw new Error(`Invalid mission trace fields at entry ${index}.`);
		tick = entry.tick;
		sequence = entry.sequence;
		return { tick, sequence, kind: entry.kind as Kind, name: entry.name, fields: Object.fromEntries(fields) as Fields };
	});
	const first = entries[0];
	if ((dropped > 0 && !first) || (first && tick - first.tick >= maxTicks))
		throw new Error("The mission trace does not fit its recorded window.");
	return { scenario, seed, maxTicks, maxEntries, dropped, rejected, droppedThroughTick, entries };
}

async function loadTrace(root: string, file: unknown, signal?: AbortSignal): Promise<Trace> {
	if (typeof file !== "string" || path.extname(file).toLowerCase() !== ".json")
		throw new Error("Supply a project mission trace JSON path.");
	const relative = path.relative(root, path.resolve(root, file)).split(path.sep).join("/");
	const bytes = await readMemoryFile(root, relative, 64 * 1024, signal);
	const raw: unknown = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(bytes));
	// Accept the exported map directly or inside the unity_player_command result envelope.
	const result = isRecord(raw) && isRecord(raw.result) ? raw.result : raw;
	return parseTrace(isRecord(result) && isRecord(result.trace) ? result.trace : result);
}

const ordered = (fields: Fields) => Object.keys(fields).sort().map(key => [key, fields[key]]);
const digest = (trace: Trace) => {
	const { entries, ...window } = trace;
	const normalized = { format: FORMAT, ...window, entries: entries.map(entry => ({ ...entry, fields: ordered(entry.fields) })) };
	return "sha256:" + createHash("sha256").update(JSON.stringify(normalized)).digest("hex");
};

function observations(trace: Trace, min: number, max: number): Map<string, Observation> {
	const counts = new Map<string, number>();
	const result = new Map<string, Observation>();
	for (const entry of trace.entries) {
		if (entry.kind !== "state" || entry.tick < min || entry.tick > max) continue;
		const key = `${entry.tick}\0${entry.name}`;
		const occurrence = (counts.get(key) ?? 0) + 1;
		counts.set(key, occurrence);
		result.set(`${key}\0${occurrence}`, { occurrence, entry });
	}
	return result;
}

function lastMatching(entries: Entry[], matches: (entry: Entry) => boolean): Entry | null {
	for (let index = entries.length - 1; index >= 0; index--) {
		if (matches(entries[index])) return entries[index];
	}
	return null;
}

function summarize(trace: Trace) {
	return {
		digest: digest(trace), scenario: trace.scenario, seed: trace.seed, entries: trace.entries.length,
		firstTick: trace.entries[0]?.tick ?? null, lastTick: trace.entries.at(-1)?.tick ?? null,
		dropped: trace.dropped, rejected: trace.rejected, droppedThroughTick: trace.droppedThroughTick,
		lastCheckpoint: lastMatching(trace.entries, entry => entry.kind === "checkpoint"),
	};
}

function evidence(trace: Trace, observation: Entry, fields: string[]) {
	const relevant = trace.entries.filter(entry => entry.sequence < observation.sequence);
	const writes = fields.map(field => {
		const entry = lastMatching(relevant, item => item.kind === "write" && item.fields.path === field);
		return {
			field,
			recordedWrite: entry ? { tick: entry.tick, sequence: entry.sequence, name: entry.name, before: entry.fields.before ?? null, after: entry.fields.after ?? null } : null,
			matchesObservedValue: entry && Object.hasOwn(entry.fields, "after") && Object.hasOwn(observation.fields, field)
				? entry.fields.after === observation.fields[field] : null,
		};
	});
	return {
		writes,
		context: relevant.filter(entry => entry.kind === "input" || entry.kind === "event").slice(-3),
		frame: lastMatching(trace.entries, entry => entry.kind === "frame" && entry.tick <= observation.tick),
	};
}

/** Compare only aligned, fully retained ticks. Evidence records observations, never a causal conclusion. */
export async function diagnoseMissionTrace(project: string, leftPath: unknown, rightPath: unknown, signal?: AbortSignal) {
	const root = await canonicalMemoryProject(project);
	const [left, right] = await Promise.all([loadTrace(root, leftPath, signal), loadTrace(root, rightPath, signal)]);
	const leftWindow = summarize(left), rightWindow = summarize(right);
	const common = {
		success: true, left: leftWindow, right: rightWindow,
		restore: { attempted: false, limits: "Only a project adapter can restore a disposable player's supported checkpoint. This trace cannot restore untracked physics, external state, or unrecorded game state." },
	};
	if (left.scenario !== right.scenario || left.seed !== right.seed)
		return { ...common, outcome: "inconclusive", reason: "scenarioOrSeedMismatch", firstDivergence: null };
	if (leftWindow.firstTick === null || leftWindow.lastTick === null || rightWindow.firstTick === null || rightWindow.lastTick === null)
		return { ...common, outcome: "inconclusive", reason: "emptyWindow", firstDivergence: null };

	const startTick = Math.max(leftWindow.firstTick, rightWindow.firstTick, (left.droppedThroughTick ?? -1) + 1, (right.droppedThroughTick ?? -1) + 1);
	const endTick = Math.min(leftWindow.lastTick, rightWindow.lastTick);
	if (startTick > endTick) return { ...common, outcome: "inconclusive", reason: "noCompleteTickOverlap", firstDivergence: null };
	const leftViews = observations(left, startTick, endTick), rightViews = observations(right, startTick, endTick);
	const keys = [...new Set([...leftViews.keys(), ...rightViews.keys()])];
	keys.sort((a, b) => {
		const l = leftViews.get(a) ?? rightViews.get(a)!, r = leftViews.get(b) ?? rightViews.get(b)!;
		const byName = l.entry.name === r.entry.name ? 0 : l.entry.name < r.entry.name ? -1 : 1;
		return l.entry.tick - r.entry.tick || byName || l.occurrence - r.occurrence;
	});
	let comparedObservations = 0, unmatchedObservations = 0;
	let firstUnmatched: { tick: number; name: string; occurrence: number; missing: "left" | "right" } | null = null;
	let firstDivergence = null;
	for (const key of keys) {
		const l = leftViews.get(key), r = rightViews.get(key);
		const observation = (l ?? r)!;
		const { tick, name } = observation.entry;
		if (!l || !r) {
			unmatchedObservations++;
			firstUnmatched ??= { tick, name, occurrence: observation.occurrence, missing: l ? "right" : "left" };
			continue;
		}
		comparedObservations++;
		if (firstDivergence) continue;
		const fields = [...new Set([...Object.keys(l.entry.fields), ...Object.keys(r.entry.fields)])].sort();
		const different = fields.map(field => ({
			field, left: Object.hasOwn(l.entry.fields, field) ? l.entry.fields[field] : null,
			right: Object.hasOwn(r.entry.fields, field) ? r.entry.fields[field] : null,
		})).filter(field => field.left !== field.right);
		if (different.length > 0) {
			const changed = different.map(field => field.field);
			firstDivergence = {
				tick, name, occurrence: observation.occurrence, fields: different,
				leftSequence: l.entry.sequence, rightSequence: r.entry.sequence,
				leftEvidence: evidence(left, l.entry, changed), rightEvidence: evidence(right, r.entry, changed),
			};
		}
	}
	return {
		...common, outcome: firstDivergence ? "diverged" : comparedObservations && !unmatchedObservations ? "observationsMatch" : "inconclusive",
		comparedWindow: { startTick, endTick, comparedObservations, unmatchedObservations, firstUnmatched }, firstDivergence,
		assessment: "Comparison covers recorded state in the overlapping retained ticks. Matching writes are evidence of recorded values. Their causal role remains unconfirmed.",
	};
}
