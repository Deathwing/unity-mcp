import { randomBytes } from "node:crypto";
import { link, lstat, open, unlink, writeFile } from "node:fs/promises";
import { dirname, isAbsolute, join } from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { asFailure, ScenarioError, toolSchema, type Obj } from "./player-scenario.js";

const input = z.strictObject({
	action: z.enum(["inspect", "export"]),
	revision: z.string().regex(/^[A-Za-z][A-Za-z0-9_-]{0,63}$/).optional().describe("Fresh FBX stem for export."),
	target: z.string().max(512).regex(/^\/[^/]+(?:\/[^/]+)*$/).optional().describe("Static export only. Unity scene path for preview."),
	animated: z.boolean().optional().describe("Export a skinned model and active action instead of a static revision."),
	timeoutMs: z.int().min(500).max(60000).default(15000),
});
export const BLENDER_TOOL: Tool = {
	name: "unity_blender",
	description: "Inspect the live Blender selection or export it to Assets/UnityMcpStage. Requires the optional add-on armed for this project. Static export needs revision and target. Animated export needs revision and animated:true.",
	inputSchema: toolSchema(input),
};

const token = z.string().regex(/^[a-f0-9]{32}$/);
const marker = z.strictObject({ session: token, expires: z.int(), exports: z.boolean(), blender: z.string().max(64) });
const readiness = z.discriminatedUnion("ready", [
	z.strictObject({ ready: z.literal(false), reason: z.string() }),
	z.strictObject({ ready: z.literal(true), objects: z.int(), meshes: z.int(), action: z.string().optional() }),
]);
const selection = z.strictObject({
	mode: z.string(), count: z.int().nonnegative(),
	selected: z.array(z.strictObject({ name: z.string(), type: z.string() })).max(32),
	static: readiness, animated: readiness,
});
const animation = z.strictObject({
	action: z.string(), bones: z.int().positive(), start: z.int(), end: z.int(), fps: z.number().positive(),
});

async function directory(path: string) {
	const parent = dirname(path);
	if (path !== parent) await directory(parent);
	const info = await lstat(path);
	if (!info.isDirectory() || info.isSymbolicLink())
		throw new ScenarioError("BLENDER_PATH", "Choose a local project without links or junctions.");
}

async function packet(path: string, limit: number) {
	const info = await lstat(path);
	if (!info.isFile() || info.size > limit)
		throw new ScenarioError("BLENDER_PROTOCOL", "Expected a bounded regular Blender message.");
	const file = await open(path, "r");
	try {
		const data = Buffer.alloc(limit + 1);
		const { bytesRead } = await file.read(data);
		if (bytesRead !== info.size) throw new ScenarioError("BLENDER_PROTOCOL", "Blender message changed.");
		return JSON.parse(data.toString("utf8", 0, bytesRead)) as unknown;
	} finally { await file.close(); }
}

function missing(e: unknown) {
	return (e as NodeJS.ErrnoException)?.code === "ENOENT";
}

export async function runBlender(args: Obj, project: string, signal?: AbortSignal): Promise<Obj> {
	try {
		const parsed = input.safeParse(args);
		if (!parsed.success) throw new ScenarioError("INVALID_ARGS", z.prettifyError(parsed.error));
		const { timeoutMs, ...request } = parsed.data;
		const { action, animated, revision, target } = request;
		if (action === "inspect" ? Object.keys(request).length !== 1 :
			!revision || /^(CON|PRN|AUX|NUL|COM\d|LPT\d)$/i.test(revision) || !!animated === !!target)
			throw new ScenarioError("INVALID_ARGS", "Use inspect alone, or export with a revision and either target or animated:true.");
		if (!isAbsolute(project) || /^[\\/]{2}/.test(project) || project !== project.trim() ||
			(process.platform === "win32" && !/^[a-z]:[\\/]/i.test(project)) ||
			project.split(/[\\/]/).includes(".."))
			throw new ScenarioError("BLENDER_PATH", "Choose an absolute local Unity project.");
		const box = join(project, "UnityMcpStage", "Live");
		await directory(box);
		const markerPath = join(box, "session.json");
		const live = marker.parse(await packet(markerPath, 4096));
		const now = Date.now();
		if (live.expires <= now || live.expires > now + 900000)
			throw new ScenarioError("BLENDER_OFFLINE", "Re-arm Blender for this project.");
		if (action === "export" && !live.exports)
			throw new ScenarioError("BLENDER_READ_ONLY", "Re-arm Blender with staging enabled.");
		const deadline = Math.min(now + timeoutMs, live.expires);
		const id = randomBytes(16).toString("hex");
		const session = live.session;
		const temp = join(box, id + ".tmp");
		const out = join(box, session + ".request.json");
		const reply = join(box, id + ".reply.json");
		const cancel = () => {
			if (signal?.aborted || Date.now() >= deadline)
				throw new ScenarioError(signal?.aborted ? "CANCELED" : "BLENDER_TIMEOUT",
					"Stopped waiting for Blender. Check staging before retrying an export already in progress.");
		};
		cancel();
		const body = JSON.stringify({ ...request, id, session, deadline });
		if (Buffer.byteLength(body) > 4096)
			throw new ScenarioError("INVALID_ARGS", "Choose a shorter target.");
		await directory(box);
		await writeFile(temp, body, { flag: "wx" });
		let sent = false;
		try {
			cancel();
			await directory(box);
			try { await link(temp, out); }
			catch (e) {
				if ((e as NodeJS.ErrnoException).code === "EEXIST")
					throw new ScenarioError("BLENDER_BUSY", "A request is outstanding. Wait or re-arm Blender.");
				throw e;
			}
			sent = true;
			while (true) {
				cancel();
				await directory(box);
				const value = await packet(reply, 65536).catch(e => {
					if (!missing(e)) throw e;
					return undefined;
				});
				cancel();
				if (value === undefined) {
					if (marker.parse(await packet(markerPath, 4096)).session !== session)
						throw new ScenarioError("BLENDER_OFFLINE", "Blender changed sessions. Inspect the new selection.");
					await sleep(Math.min(100, deadline - Date.now()), undefined, { signal });
					continue;
				}
				const envelope = z.strictObject({
					session: z.literal(session), id: z.literal(id), action: z.literal(action),
					result: z.unknown().optional(), error: z.string().optional(),
				}).parse(value);
				if (envelope.error !== undefined) throw new ScenarioError("BLENDER_REFUSED", envelope.error);
				const sourceAsset = z.literal("Assets/UnityMcpStage/" + revision + ".fbx");
				const schema = action === "inspect" ? selection : animated ?
					z.strictObject({ sourceAsset, animation }) : z.strictObject({
						action: z.literal("preview"), sourceAsset, materials: z.literal("keep"), capture: z.literal(false),
						target: z.strictObject({ hierarchyPath: z.literal(target!) }),
					});
				return { success: true, blender: live.blender, exports: live.exports, action,
					result: schema.parse(envelope.result),
					...(action === "export" && { manifest: "UnityMcpStage/" + revision + ".manifest.json" }) };
			}
		} finally {
			for (const file of sent ? [out, reply, temp] : [temp]) {
				await directory(box);
				await unlink(file).catch(e => { if (!missing(e)) throw e; });
			}
		}
	} catch (e) {
		if (signal?.aborted) return asFailure(new ScenarioError("CANCELED", "Canceled. Check staging before retrying."));
		if (missing(e)) return asFailure(new ScenarioError("BLENDER_OFFLINE",
			"Enable the Blender add-on and arm this project from File > Export."));
		const failure = asFailure(e instanceof z.ZodError || e instanceof SyntaxError ?
			new ScenarioError("BLENDER_PROTOCOL", "Malformed or mismatched Blender message. Check the installed add-on version.") : e);
		return { ...failure, error: failure.error.slice(0, 1024) };
	}
}
