import { isDeepStrictEqual } from "node:util";
import { z } from "zod";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import {
	asFailure, connectPlayer, isObject, pause, playerDeps, playerIdentity, remaining, runOptions,
	ScenarioError, toolSchema, type Obj,
} from "./player-scenario.js";

const key = z.string().trim().min(1).max(256);
const schema = z.strictObject({
	...playerIdentity, ...runOptions,
	compareTo: z.strictObject(playerIdentity).optional(),
	scene: key.optional(), path: z.string().trim().min(1).max(2048).optional(), name: key.optional(),
	component: key.optional(), id: key.optional(), includeInactive: z.boolean().optional(),
	offset: z.int().min(0).max(19999).optional(), limit: z.int().min(1).max(64).optional(),
	samples: z.int().min(1).max(120).optional(), intervalMs: z.int().min(50).max(10000).optional(),
	watch: z.array(key.regex(/^[^.]+(?:\.[^.]+)*$/)).min(1).max(16).optional(),
});
export const INSPECT_TOOL: Tool = {
	name: "unity_runtime_inspect",
	description: "Inspect development-player objects, watch values and compare clients. Use pid and processStartedAt from unity_list_players. Filter by exact name, /path, scene, component or local id. watch selects object-relative dot paths. compareTo matches unique scene and path pairs. Samples report changes after the first snapshot.",
	inputSchema: toolSchema(schema),
};

type Snapshot = { objects: Obj[]; frame: number; nextOffset: number | null; incomplete: boolean };
function decode(value: unknown): Snapshot {
	if (!isObject(value) || !Array.isArray(value.objects) || value.objects.length > 64 ||
		!Number.isInteger(value.frame) || typeof value.incomplete !== "boolean" ||
		!(value.nextOffset === null || Number.isInteger(value.nextOffset)) ||
		value.objects.some(o => !isObject(o) || typeof o.id !== "string" ||
			typeof o.path !== "string" || typeof o.scene !== "string"))
		throw new ScenarioError("INVALID_SNAPSHOT", "Player did not return an inspector snapshot.");
	return value as Snapshot;
}

function read(o: Obj, field: string) {
	let value: unknown = o;
	for (const segment of field.split(".")) {
		if (!value || typeof value !== "object" || !Object.hasOwn(value, segment)) return { missing: true };
		value = (value as Obj)[segment];
	}
	return value;
}
function select(s: Snapshot, watch?: string[]) {
	if (!watch) return s;
	return { ...s, objects: s.objects.map(o => ({
		scene: o.scene, path: o.path, id: o.id, values: Object.fromEntries(watch.map(f => [f, read(o, f)])),
	})) };
}

function compare(a: Snapshot, b: Snapshot, cross: boolean) {
	const index = (snapshot: Snapshot) => {
		const entries = new Map<string, Obj>();
		for (const row of snapshot.objects) {
			const key = cross ? JSON.stringify([row.scene, row.path]) : String(row.id);
			if (entries.has(key))
				throw new ScenarioError("AMBIGUOUS_OBJECT", "Duplicate object identity. Narrow the selector or use a unique hierarchy path.", { scene: row.scene, path: row.path });
			entries.set(key, row);
		}
		return entries;
	};
	const left = index(a), right = index(b);
	const changes: Obj[] = [];
	for (const key of new Set([...left.keys(), ...right.keys()])) {
		const x = left.get(key), y = right.get(key);
		const obj = (x ?? y)!;
		const subject = { scene: obj.scene, path: obj.path, ...(!cross && { id: obj.id }) };
		if (!x || !y) {
			changes.push({ ...subject, onlyIn: x ? "left" : "right" });
			continue;
		}
		const first = isObject(x.values) ? x.values : x, second = isObject(y.values) ? y.values : y;
		for (const field of new Set([...Object.keys(first), ...Object.keys(second)])) {
			if ((!x.values && field === "id") || isDeepStrictEqual(first[field], second[field])) continue;
			changes.push({ ...subject, field, left: first[field], right: second[field] });
		}
	}
	return changes;
}

export async function inspectRuntime(args: Obj, project: string, signal?: AbortSignal, deps = playerDeps): Promise<Obj> {
	try {
		const { pid, processStartedAt, compareTo, discoveryDirectories, timeoutMs = 30000,
			intervalMs = 250, samples = 1, watch, ...selector } = schema.parse(args);
		if (compareTo && (pid === compareTo.pid || selector.id)) throw new Error("Compare distinct processes by scene and path, without a local id.");
		if (selector.offset && (samples > 1 || compareTo)) throw new Error("Use an unpaged selector for comparisons.");
		const until = Date.now() + timeoutMs;
		const targets = [{ pid, processStartedAt }, ...(compareTo ? [compareTo] : [])];
		const peers = await Promise.all(targets.map(p => connectPlayer(p, discoveryDirectories, project, until, signal, deps)));
		for (const p of peers) {
			const command = p.commands.get("player_inspect");
			if (!command?.builtin || !command.readOnly)
				throw new ScenarioError("PLAYER_FEATURE_MISSING", "Rebuild this development player with the inspector package.");
		}
		const timeline: Obj[] = [];
		let previous: Snapshot[] = [], size = 0;
		for (let i = 0; i < samples; i++) {
			if (i) await pause(Math.min(intervalMs, remaining(until, signal)), signal);
			const snapshots = await Promise.all(peers.map(async peer => {
				const snapshot = decode(await peer.call("player_inspect", selector, until));
				if ((samples > 1 || compareTo) && (snapshot.incomplete || snapshot.nextOffset !== null ||
					snapshot.objects.some(o => Number(o.omittedComponents) > 0)))
					throw new ScenarioError("PARTIAL_SNAPSHOT", "Narrow the selector or increase limit. Partial results cannot establish differences.");
				return select(snapshot, watch);
			}));
			const row = {
				frames: snapshots.map(s => s.frame),
				...(i ? { changes: snapshots.map((s, j) => compare(previous[j], s, false)) } : { snapshots }),
				...(compareTo && { differences: compare(snapshots[0], snapshots[1], true) }),
			};
			size += Buffer.byteLength(JSON.stringify(row));
			if (size > 524288) throw new ScenarioError("INSPECTION_TOO_LARGE", "Reduce samples, select fewer objects or use watch.");
			timeline.push(row);
			previous = snapshots;
		}
		return { success: true, players: peers.map(p => p.identity), timeline };
	} catch (e) { return asFailure(e); }
}
