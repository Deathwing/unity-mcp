import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { spawn } from "node:child_process";
import { constants } from "node:fs";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { tmpdir } from "node:os";
import { fileURLToPath } from "node:url";
import { createHash } from "node:crypto";
import { asFailure, toolSchema } from "./player-scenario.js";
import { canonicalMemoryProject, checkMemoryDirectory, fileInfo, relativeProjectPath, signature } from "./project-memory-index.js";

const label = z.string().trim().min(1).max(180);
const pixel = z.array(z.int().min(0).max(65536)).length(4);
const request = z.strictObject({
	capture: label, target: label.optional(), pixel: pixel.optional(),
	compare: z.strictObject({ capture: label, target: label }).optional(),
	candidates: z.array(z.strictObject({ marker: label, shader: label, renderer: label, material: label })).max(32).optional(),
	offset: z.int().min(0).max(1000000).optional(), limit: z.int().min(1).max(32).optional(),
});
export const PIXEL_TOOL: Tool = {
	name: "unity_pixel_history",
	description: "Inspect RenderDoc draws. List targets in a trusted project .rdc or specify target and pixel [x,y,frameWidth,frameHeight] from top left. D3D11.",
	inputSchema: toolSchema(request),
};
type Query = z.infer<typeof request>;
type Draw = { event: number; markers: string[]; shader?: string; passed: boolean; rejectedBy: string[] };
type Frame = { api: string; version: string; total: number; targets?: unknown[]; target?: unknown; pixel?: number[]; events?: Draw[]; final?: (number|null)[] };

// Pin bytes before handing them to the native replay process. No game code,
// project Python module, or tool-specified executable runs in the host.
async function stage(root: string, raw: string, output: string, signal?: AbortSignal) {
	const relative = relativeProjectPath(raw);
	if (!/\.rdc$/i.test(relative)) throw new Error("Use a trusted, project-relative .rdc capture.");
	let folder = root;
	for (const segment of relative.split("/").slice(0, -1)) {
		folder = path.join(folder, segment);
		await checkMemoryDirectory(folder);
	}
	const filename = path.join(root, relative);
	const before = await fileInfo(filename, 1024 ** 3);
	const src = await fs.open(filename, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	try {
		const unchanged = async () => {
			if (signature(await src.stat({ bigint: true })) !== signature(before) ||
				signature(await fs.lstat(filename, { bigint: true })) !== signature(before)) throw new Error("Capture changed during read.");
		};
		await unchanged();
		const hash = createHash("sha256");
		const out = await fs.open(output, "wx", 0o600);
		try {
			const buffer = Buffer.allocUnsafe(1024 * 1024);
			for (let pos = 0; pos < Number(before.size);) {
				signal?.throwIfAborted();
				const { bytesRead } = await src.read(buffer, 0, Math.min(Number(before.size) - pos, buffer.length), pos);
				if (!bytesRead) throw new Error("Capture ended early.");
				const chunk = buffer.subarray(0, bytesRead);
				hash.update(chunk);
				await out.writeFile(chunk);
				pos += bytesRead;
			}
			await unchanged();
			return hash.digest("hex");
		} finally { await out.close(); }
	} finally { await src.close(); }
}

export function describeHistory(frames: Frame[], q: Query, hashes: string[]) {
	const pages = frames.map((frame, i) => {
		const events = frame.events?.map(draw => {
			const matches = !draw.shader ? [] : q.candidates?.filter(c => c.shader === draw.shader && draw.markers.includes(c.marker)) ?? [];
			return { ...draw, correlation: matches.length > 1 ? "ambiguous" : matches.length ? "candidate" : "unknown",
				...(matches.length && { matches: matches.slice(0, 3), matchCount: matches.length }) };
		});
		const next = (q.offset ?? 0) + (events?.length ?? 0);
		return { ...frame, sha256: hashes[i], events, ...(events?.length && next < frame.total && { nextOffset: next }) };
	});
	const [a,b] = pages;
	const changed = !b || !a.final || !b.final || [...a.final, ...b.final].includes(null) ? undefined
		: a.final.some((channel,i) => channel !== b.final![i]);
	return { success: true, frames: pages, ...(b && { comparison: { changed: changed ?? null,
		note: "Final target values at the selected pixel. Event numbers and resource IDs are local to each capture." } }) };
}

export async function pixelHistory(args: unknown, project: string, signal?: AbortSignal) {
	try {
		const q = request.parse(args);
		if (!!q.pixel !== !!q.target || (!q.target && (q.compare || q.candidates || q.offset !== undefined || q.limit !== undefined)))
			throw new Error("Supply just capture to list targets, or include both target and pixel.");
		if (q.pixel && (q.pixel[0] >= q.pixel[2] || q.pixel[1] >= q.pixel[3])) throw new Error("Pixel is outside the frame.");
		const root = await canonicalMemoryProject(project);
		const python = process.env.UNITY_MCP_RENDERDOC_PYTHON;
		const exe = python || process.env.UNITY_MCP_QRENDERDOC;
		if (!exe || !path.isAbsolute(exe)) return { success: false, code: "NOT_SUPPORTED",
			error: "Configure a trusted absolute UNITY_MCP_QRENDERDOC path after first launch or UNITY_MCP_RENDERDOC_PYTHON with renderdoc bindings." };
		const scratch = await fs.mkdtemp(path.join(tmpdir(), "unity-pixel-"));
		try {
			const items = [q, ...(q.compare ? [q.compare] : [])];
			const output = path.join(scratch, "replay.json");
			const script = fileURLToPath(new URL("./renderdoc-history.py", import.meta.url));
			const input = path.join(scratch, "query.json");
			const hashes = [], captures = [];
			for (const item of items) {
				const file = path.join(scratch, hashes.length + ".rdc");
				hashes.push(await stage(root, item.capture, file, signal));
				captures.push({ file, target: item.target, pixel: q.pixel, limit: q.limit, offset: q.offset });
			}
			await fs.writeFile(input, JSON.stringify({ output, captures, standalone: !!python }), { flag:"wx", mode:0o600 });
			const env: NodeJS.ProcessEnv = { ...process.env, UNITY_MCP_PIXEL_REQUEST: input };
			delete env.PYTHONPATH;
			delete env.PYTHONHOME;
			try {
				await new Promise<void>((resolve, reject) => {
					const child = spawn(exe, [python ? "-I" : "--python", script],
						{ cwd: path.dirname(exe), env, windowsHide: true, timeout: 90000, signal, stdio: "ignore" });
					child.once("error", reject);
					child.once("close", code => code === 0 ? resolve() : reject(new Error("Replay failed.")));
				});
			} catch {
				return { success: false, code: signal?.aborted ? "CANCELED" : "REPLAY_FAILED",
					error: "Replay did not complete. Check local driver compatibility and complete RenderDoc's first launch." };
			}
			await fileInfo(output, 1024 * 1024);
			const result = JSON.parse(await fs.readFile(output, "utf8"));
			if (result?.error) return { success: false, code: "NOT_SUPPORTED", error: result.error };
			if (!Array.isArray(result) || result.length !== captures.length) throw new Error("Incomplete replay response.");
			return describeHistory(result, q, hashes);
		} finally { await fs.rm(scratch, { recursive: true, force: true, maxRetries: 3 }); }
	} catch (error) { return asFailure(error); }
}
