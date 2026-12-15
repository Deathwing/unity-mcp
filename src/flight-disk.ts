import { createHash } from "node:crypto";
import { constants } from "node:fs";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import { z } from "zod";
import { isObject, playerIdentity, type Obj } from "./player-scenario.js";

export async function flightOrigin(project: string) {
	const root = await fs.realpath(project);
	return createHash("sha256").update(process.platform === "win32" ? root.toLowerCase() : root).digest("hex");
}

const recovery = z.strictObject({
	action: z.literal("recover"), ...playerIdentity,
	session: z.string().regex(/^[a-f0-9]{32}$/),
	discoveryDirectories: z.array(z.string().min(1)).length(1).optional(),
});

// A host can recover a local desktop player's checkpoint even when the process
// no longer exists. Match both process birth and project. Never dial the old PID.
export async function readCheckpoint(args: Obj, project: string, signal?: AbortSignal) {
	const spec = recovery.parse(args);
	const tmp = await fs.realpath(os.tmpdir());
	const root = await fs.realpath(project);
	const dir = spec.discoveryDirectories ? await fs.realpath(path.resolve(root,spec.discoveryDirectories[0])) : tmp;
	const rel = path.relative(root,dir);
	if (dir !== tmp && (rel === ".." || rel.startsWith(".." + path.sep) || path.isAbsolute(rel)))
		throw new Error("Use system temp or a private player temp directory inside the project.");
	const file = path.join(dir,"unity-mcp-flight." + spec.session + ".json");
	const stat = await fs.lstat(file);
	if (!stat.isFile() || stat.nlink !== 1 || stat.size < 2 || stat.size > 9 * 1024 * 1024 ||
		(process.platform !== "win32" && (stat.uid !== process.getuid?.() || (stat.mode & 0o077))))
		throw new Error("Expected a bounded, owner-only flight checkpoint.");
	const h = await fs.open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	let raw: unknown;
	try {
		const actual = await h.stat();
		if (!actual.isFile() || actual.dev !== stat.dev || actual.ino !== stat.ino || actual.size !== stat.size ||
			actual.nlink !== 1 || actual.mode !== stat.mode || actual.uid !== stat.uid)
			throw new Error("Checkpoint changed during open.");
		const bytes = Buffer.alloc(stat.size);
		for (let offset=0;offset<bytes.length;) {
			signal?.throwIfAborted();
			const {bytesRead}=await h.read(bytes,offset,bytes.length-offset,offset);
			if (!bytesRead) throw new Error("Incomplete checkpoint.");
			offset += bytesRead;
		}
		raw = JSON.parse(bytes.toString("utf8"));
	} finally { await h.close(); }
	if (!isObject(raw) || raw.version !== 1 || raw.origin !== await flightOrigin(root) || !isObject(raw.player) ||
		raw.player.pid !== spec.pid || raw.player.processStartedAt !== spec.processStartedAt || !isObject(raw.status) ||
		raw.status.session !== spec.session || !["recording","triggered","frozen"].includes(String(raw.status.state)) ||
		!Array.isArray(raw.events) || !raw.events.length || raw.events.length > 4096 ||
		raw.events.length !== raw.status.count || !Number.isSafeInteger(raw.status.firstSeq) ||
		!Number.isSafeInteger(raw.status.lastSeq) || Number(raw.status.firstSeq)<1 ||
		Number(raw.status.lastSeq)-Number(raw.status.firstSeq)+1 !== raw.events.length ||
		typeof raw.savedAt !== "string" || !Number.isFinite(Date.parse(raw.savedAt)))
		throw new Error("Invalid recording or mismatched project, player or session.");
	const status: Obj = { ...raw.status, state:"frozen", recovered:true, savedAt:raw.savedAt, originalState:raw.status.state };
	return { player:raw.player, status, events:raw.events as unknown[] };
}
