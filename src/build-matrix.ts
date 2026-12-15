import { randomUUID } from "node:crypto";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { LocalToolError } from "./error-envelope.js";
import { isObject, toolSchema } from "./player-scenario.js";
import { canonicalMemoryProject, readMemoryFile } from "./project-memory-index.js";

type Args = Record<string, unknown>;
interface Dependencies {
	call: (tool: string, args: Args) => Promise<unknown>;
	assertAllowed: (tool: string) => void;
}
const platform = z.string().regex(/^[A-Za-z][A-Za-z0-9]{0,63}$/);
const byteLimit = z.int().nonnegative();
const gates = z.strictObject({
	maxTotalBytes: byteLimit.optional(), maxGrowthBytes: byteLimit.optional(),
	maxGrowthPercent: z.number().nonnegative().optional(), maxPackedAssetBytes: byteLimit.optional(),
});
const file = z.string().min(1).max(512).regex(/\.json$/i);
const entry = z.strictObject({
	platform, subtarget: z.enum(["player", "server"]).optional(), candidate: file,
	baseline: file.optional(), gates: gates.optional(),
});
const schema = z.strictObject({
	action: z.enum(["compare", "plan", "build", "status"]),
	rows: z.array(entry).min(1).max(16).optional(),
	top: z.int().min(1).max(40).optional(),
	platform: platform.optional(), subtarget: z.enum(["player", "server"]).optional(), development: z.boolean().optional(),
	confirm: z.boolean().optional(), buildId: z.string().regex(/^[A-Za-z0-9_-]{1,100}$/).optional(),
});
export const BUILD_MATRIX_TOOL: Tool = {
	name: "unity_build_matrix",
	description: "Compare exported Unity DetailedBuildReport files per platform, rank packed asset size and growth, and check row budgets. Plan or explicitly queue a detailed build for the current Editor target and poll its buildId.",
	inputSchema: toolSchema(schema),
};

function invalid(message: string): never { throw new LocalToolError("INVALID_ARGS", message); }
function bytes(raw: unknown, name: string) {
	if (typeof raw !== "number" || !Number.isSafeInteger(raw) || raw < 0) invalid(name + " must be a nonnegative integer.");
	return raw;
}
function label(raw: unknown, fallback: string) {
	if (typeof raw !== "string" || raw.length > 4096) invalid("Invalid build report label.");
	return raw || fallback;
}
function add(map: Map<string, number>, key: string, value: number) {
	map.set(key, bytes((map.get(key) ?? 0) + value, "Aggregated byte count"));
}
function summarize(data: unknown, expected: z.infer<typeof entry>) {
	if (!isObject(data) || data.platform !== expected.platform || typeof data.result !== "string" ||
		!Array.isArray(data.files) || !Array.isArray(data.packedAssets) || !Array.isArray(data.steps) ||
		data.filesTruncated || data.packedAssetsTruncated || data.status || data.detail)
		invalid("Expected the uncapped exported DetailedBuildReport for " + expected.platform + ".");
	const subtarget = data.reportedSubtarget ?? data.subtarget;
	if (subtarget !== undefined && subtarget !== "player" && subtarget !== "server") invalid("Unknown report subtarget.");
	if (expected.subtarget && subtarget !== expected.subtarget) invalid("Report does not identify the requested standalone subtarget.");
	if (data.reportedSubtarget && data.subtarget && data.reportedSubtarget !== data.subtarget) invalid("Requested and reported build subtargets disagree.");
	const assets = new Map<string, number>(), types = new Map<string, number>(), roles = new Map<string, number>();
	let unattributedBytes = 0, packedBytes = 0, overheadBytes = 0;
	for (const bundle of data.packedAssets) {
		if (!isObject(bundle) || !Array.isArray(bundle.contents) || bundle.contentsTruncated ||
			bundle.entryCount !== bundle.contents.length) invalid("Expected every packed object from the full report.");
		let bundleBytes = 0;
		for (const item of bundle.contents) {
			if (!isObject(item)) invalid("Invalid packed object.");
			const value = bytes(item.sizeBytes, "Packed object size");
			const asset = label(item.assetPath, "");
			if (asset) add(assets, asset, value);
			else unattributedBytes = bytes(unattributedBytes + value, "Generated content size");
			add(types, label(item.type ?? "", "(unreported type)"), value);
			bundleBytes = bytes(bundleBytes + value, "Bundle size");
		}
		if (bundle.totalBytes !== bundleBytes) invalid("Packed object sizes do not match their bundle total.");
		packedBytes = bytes(packedBytes + bundleBytes, "Packed content size");
		overheadBytes = bytes(overheadBytes + bytes(bundle.overheadBytes, "Bundle overhead"), "Total overhead");
	}
	for (const item of data.files) {
		if (!isObject(item)) invalid("Invalid output file.");
		add(roles, label(item.role, "(unreported role)"), bytes(item.sizeBytes, "Output file size"));
	}
	return { platform: expected.platform, subtarget, result: data.result, buildId: data.buildId ?? null,
		totalSizeBytes: bytes(data.totalSizeBytes, "Total build size"), packedBytes, overheadBytes, unattributedBytes, assets, types, roles };
}
type Snapshot = ReturnType<typeof summarize>;
function ranked(current: Map<string, number>, previous: Map<string, number> | undefined, top: number, growth = false) {
	const names = new Set([...current.keys(), ...(previous?.keys() ?? [])]);
	const rows = Array.from(names, name => {
		const now = current.get(name) ?? 0;
		return { name, bytes: now, ...(previous && { beforeBytes: previous.get(name) ?? 0, deltaBytes: now - (previous.get(name) ?? 0) }) };
	});
	rows.sort((a, b) => (growth ? Math.abs(b.deltaBytes ?? 0) - Math.abs(a.deltaBytes ?? 0) : b.bytes - a.bytes) || a.name.localeCompare(b.name));
	return rows.slice(0, top);
}
function rowResult(row: z.infer<typeof entry>, now: Snapshot, before: Snapshot | undefined, top: number) {
	if (before && now.subtarget !== before.subtarget) invalid("Reports have different standalone subtargets.");
	const delta = before ? now.totalSizeBytes - before.totalSizeBytes : null;
	const growthPercent = before && before.totalSizeBytes > 0 ? 100 * delta! / before.totalSizeBytes : null;
	const checks: { gate: string; actual: number | string | null; limit: number | string; passed: boolean }[] = [
		{ gate: "buildResult", actual: now.result, limit: "Succeeded", passed: now.result === "Succeeded" },
	];
	if (before && before.result !== "Succeeded") invalid("Baseline must be a successful build.");
	const budget = row.gates ?? {};
	const largest = ranked(now.assets, undefined, 1)[0]?.bytes ?? 0;
	function check(gate: string, actual: number | null, limit?: number) {
		if (limit !== undefined) checks.push({ gate, actual, limit, passed: actual !== null && actual <= limit });
	}
	check("maxTotalBytes", now.totalSizeBytes, budget.maxTotalBytes);
	check("maxGrowthBytes", delta, budget.maxGrowthBytes);
	check("maxGrowthPercent", growthPercent, budget.maxGrowthPercent);
	check("maxPackedAssetBytes", largest, budget.maxPackedAssetBytes);
	return { platform: now.platform, subtarget: now.subtarget ?? null, candidate: row.candidate, baseline: row.baseline ?? null,
		buildId: now.buildId, result: now.result, passed: checks.every(c => c.passed), checks,
		totalSizeBytes: now.totalSizeBytes, beforeBytes: before?.totalSizeBytes ?? null, deltaBytes: delta, growthPercent,
		packedBytes: now.packedBytes, bundleOverheadBytes: now.overheadBytes, generatedOrUnknownPackedBytes: now.unattributedBytes,
		distinctAssets: now.assets.size, largestPackedAssets: ranked(now.assets, before?.assets, top),
		assetChanges: before ? ranked(now.assets, before.assets, top, true) : [],
		packedTypes: ranked(now.types, before?.types, top), outputFileRoles: ranked(now.roles, before?.roles, top) };
}
const outputs: Record<string, string> = {
	StandaloneWindows64: "Player.exe", StandaloneWindows: "Player.exe", StandaloneLinux64: "Player",
	StandaloneOSX: "Player.app", Android: "Player.apk", iOS: "Xcode", WebGL: "Web",
};
export async function runBuildMatrix(projectPath: string, raw: Args, deps: Dependencies, signal?: AbortSignal): Promise<Args> {
	const parsed = schema.safeParse(raw);
	if (!parsed.success) invalid(parsed.error.message);
	const a = parsed.data;
	function only(...keys: string[]) {
		if (Object.keys(raw).some(k => k !== "action" && !keys.includes(k))) invalid("Unexpected argument for " + a.action + ".");
	}
	if (a.action === "compare") {
		only("rows", "top");
		if (!a.rows) invalid("Compare needs rows with candidate report paths.");
		const project = await canonicalMemoryProject(projectPath);
		let totalRead = 0;
		const rows = [], seen = new Set<string>();
		for (const row of a.rows) {
			async function read(filename: string) {
				const buffer = await readMemoryFile(project, filename, 48 * 1024 * 1024, signal, size => {
					totalRead += size;
					if (totalRead > 128 * 1024 * 1024) invalid("Combined build reports exceed 128 MiB.");
				});
				return summarize(JSON.parse(buffer.toString("utf8").replace(/^\uFEFF/, "")), row);
			}
			const now = await read(row.candidate);
			const key = now.platform + "/" + (now.subtarget ?? "");
			if (seen.has(key)) invalid("Duplicate platform/subtarget matrix row.");
			seen.add(key);
			const before = row.baseline ? await read(row.baseline) : undefined;
			rows.push(rowResult(row, now, before, a.top ?? 10));
		}
		return { passed: rows.every(r => r.passed), rows, measurement: "Output file sizes and packed object sizes measure different build stages. Asset deltas are summed across bundles and ranked by absolute byte change." };
	}
	async function invoke(params: Args) {
		signal?.throwIfAborted();
		deps.assertAllowed("manage_build");
		const result = await deps.call("manage_build", params);
		if (!isObject(result)) throw new Error("Unexpected manage_build response.");
		return result;
	}
	if (a.action === "status") {
		only("buildId");
		if (!a.buildId) invalid("Status requires the queued buildId.");
		return invoke({ action: "build_status", buildId: a.buildId });
	}
	only("platform", "subtarget", "development", ...(a.action === "build" ? ["confirm"] : []));
	if (!a.platform || !Object.hasOwn(outputs, a.platform)) invalid("Select a supported build platform: " + Object.keys(outputs).join(", "));
	if (a.subtarget && !a.platform.startsWith("Standalone")) invalid("Subtarget applies only to standalone builds.");
	if (a.action === "build" && a.confirm !== true) invalid("Set confirm:true to queue this build.");
	const settings = await invoke({ action: "get_settings" });
	if (settings.error) return settings;
	if (settings.activeBuildTarget !== a.platform)
		return { code: "ACTIVE_TARGET_MISMATCH", error: "Select an editor already configured for the requested platform.", active: settings.activeBuildTarget, requested: a.platform };
	const outputPath = "Builds/UnityMCPMatrix/" + randomUUID() + "/" + outputs[a.platform];
	// Omitting platform from build makes Unity use its active target, even if another caller changes it between checks.
	const request = { action: "build", outputPath, options: ["DetailedBuildReport", ...(a.development ? ["Development"] : [])],
		...(a.subtarget && { subtarget: a.subtarget }) };
	const result = await invoke({ ...request, ...(a.action === "plan" ? { dryRun: true } : { async: true }) });
	return { ...result, requestedPlatform: a.platform, outputPath };
}
