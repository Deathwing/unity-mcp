import { createHash, randomUUID } from "node:crypto";
import { link, lstat, unlink, writeFile } from "node:fs/promises";
import { dirname, isAbsolute, join, resolve } from "node:path";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { PNG } from "pngjs";
import { z } from "zod";
import { asFailure, ScenarioError, toolSchema, type Obj } from "./player-scenario.js";

const input = z.strictObject({
	action: z.enum(["quote", "generate"]),
	prompt: z.string().min(1).max(4000).describe("Plain text only. Never include secrets, project files or URLs."),
	size: z.enum(["1024x1024", "1536x1024", "1024x1536"]),
	name: z.string().regex(/^[A-Za-z][A-Za-z0-9_-]{0,63}$/).describe("New PNG stem in the existing Assets/UnityMcpStage folder."),
	expectedPlanHash: z.string().regex(/^[a-f0-9]{64}$/).optional(),
	confirm: z.boolean().optional(),
});
export const ASSET_PROVIDER_TOOL: Tool = {
	name: "unity_asset_provider",
	description: "Quote one image generation offline. Show the user the prompt and plan and ask before generate (may incur charges). Repeat with confirm:true and expectedPlanHash in the same server. Writes a fresh PNG only. Never auto-retry.",
	inputSchema: toolSchema(input),
};

// Only digests and deadlines survive the call. Approval cannot be replayed across calls or servers.
const quotes = new Map<string, { binding: string; expires: number }>();
const digest = (data: string | Buffer) => createHash("sha256").update(data).digest("hex");
const maxBytes = 8 * 1024 * 1024;

function configuration() {
	const { UNITY_MCP_IMAGE_ENDPOINT: address, UNITY_MCP_IMAGE_MODEL: model, UNITY_MCP_IMAGE_KEY: key } = process.env;
	const invalid = new ScenarioError("PROVIDER_CONFIG", "Configure a trusted image generation endpoint, model and credentials on the server.");
	if (!address || !model || !/^[a-z0-9][a-z0-9_.:/-]{0,127}$/i.test(model) ||
		(key && !/^[!-~]{1,4096}$/.test(key))) throw invalid;
	let url: URL;
	try { url = new URL(address); } catch { throw invalid; }
	const local = ["127.0.0.1", "[::1]"].includes(url.hostname);
	if (url.username || url.password || /[?#\\\s]/.test(address) ||
		(url.protocol !== "https:" && !(local && url.protocol === "http:")) || (!local && !key)) throw invalid;
	return { url, model, key, local };
}

async function checkFolder(folder: string) {
	const parent = dirname(folder);
	if (parent !== folder) await checkFolder(parent);
	const info = await lstat(folder);
	if (!info.isDirectory() || info.isSymbolicLink())
		throw new ScenarioError("STAGE_PATH", "Choose a project and staging directory without links or junctions.");
}

async function checkDestination(path: string) {
	await checkFolder(dirname(path));
	for (const file of [path, path + ".meta"]) {
		try { await lstat(file); }
		catch (e) {
			if ((e as NodeJS.ErrnoException).code === "ENOENT") continue;
			throw e;
		}
		throw new ScenarioError("STAGE_CONFLICT", "Choose a new PNG name without existing asset or metadata.");
	}
}

async function publish(path: string, png: Buffer, signal?: AbortSignal) {
	await checkDestination(path);
	const temp = join(dirname(path), "." + randomUUID() + ".tmp");
	signal?.throwIfAborted();
	await writeFile(temp, png, { flag: "wx", mode: 0o600 });
	try {
		await checkDestination(path);
		signal?.throwIfAborted();
		await link(temp, path); // Atomic, never replace a file or follow a destination link.
	} finally {
		await checkFolder(dirname(path));
		await unlink(temp);
	}
}

function decode(value: unknown, size: string) {
	const invalid = new ScenarioError("INVALID_IMAGE", "Expected one inline PNG of the requested dimensions (8-bit RGB or RGBA, non-interlaced, up to 8 MiB).");
	const data = (value as { data?: unknown })?.data;
	const encoded = Array.isArray(data) && data.length === 1 && !data[0]?.url && data[0]?.b64_json;
	if (typeof encoded !== "string" || encoded.length > 4 * Math.ceil(maxBytes / 3)) throw invalid;
	const bytes = Buffer.from(encoded, "base64");
	if (bytes.length > maxBytes || bytes.length < 45 || bytes.toString("base64") !== encoded ||
		bytes.readUInt32BE(8) !== 13 || bytes.toString("latin1", 12, 16) !== "IHDR" ||
		bytes.readUInt32BE(16) + "x" + bytes.readUInt32BE(20) !== size ||
		bytes[24] !== 8 || ![2, 6].includes(bytes[25]) || bytes[28] !== 0) throw invalid;

	// Reject duplicate headers (could change allocation dimensions), trailing data and large chunk counts.
	let end = false;
	for (let i = 33, n = 0; i + 12 <= bytes.length && ++n <= 4096;) {
		const length = bytes.readUInt32BE(i);
		const type = bytes.toString("latin1", i + 4, i + 8);
		i += 12 + length;
		if (type === "IHDR") throw invalid;
		if (type === "IEND") { end = length === 0 && i === bytes.length; break; }
	}
	if (!end) throw invalid;
	try {
		// Re-encode pixels only so provider metadata and other payloads never enter the project.
		const png = PNG.sync.write(PNG.sync.read(bytes, { checkCRC: true }));
		if (png.length <= maxBytes) return png;
	} catch { /* discard parser details */ }
	throw invalid;
}

async function request(config: ReturnType<typeof configuration>, body: string, size: string, signal?: AbortSignal) {
	const timeout = AbortSignal.timeout(120000);
	const deadline = signal ? AbortSignal.any([signal, timeout]) : timeout;
	const limit = 12 * 1024 * 1024;
	const failed = new ScenarioError("PROVIDER_RESPONSE", "Provider request failed or returned an unsupported response. Check provider activity before requesting another quote.");
	try {
		const response = await fetch(config.url, {
			method: "POST", redirect: "error", signal: deadline, body,
			headers: { "Content-Type": "application/json", ...(config.key && { Authorization: "Bearer " + config.key }) },
		});
		if (!response.ok || !response.body || Number(response.headers.get("content-length")) > limit ||
			!/^application\/json(?:;|$)/i.test(response.headers.get("content-type") ?? "")) {
			await response.body?.cancel();
			throw failed;
		}
		const reader = response.body.getReader();
		const chunks: Uint8Array[] = [];
		let length = 0;
		while (true) {
			const { value, done } = await reader.read();
			if (done) break;
			length += value.length;
			if (length > limit) { await reader.cancel(); throw failed; }
			chunks.push(value);
		}
		return decode(JSON.parse(Buffer.concat(chunks).toString("utf8")), size);
	} catch (e) {
		if (e instanceof ScenarioError) throw e;
		throw failed;
	}
}

export async function runAssetProvider(args: Obj, project: string, signal?: AbortSignal): Promise<Obj> {
	let attempted = false;
	try {
		const parsed = input.safeParse(args);
		if (!parsed.success || !parsed.data.prompt.trim() || /(?:[a-z][\w+.-]*:\/\/|data:|file:|www\.)/i.test(parsed.data.prompt) ||
			/^(CON|PRN|AUX|NUL|COM\d|LPT\d)$/i.test(parsed.data.name))
			throw new ScenarioError("INVALID_ARGS", "Use a plain prompt without URLs, a supported size and a safe PNG stem.");
		const { action, prompt, size, name, confirm, expectedPlanHash } = parsed.data;
		if (!isAbsolute(project) || /^[\\/]{2}/.test(project) || project.split(/[\\/]/).includes("..") ||
			(process.platform === "win32" && !/^[a-z]:[\\/]/i.test(project)))
			throw new ScenarioError("STAGE_PATH", "Choose an absolute local Unity project.");
		const config = configuration();
		const destination = "Assets/UnityMcpStage/" + name + ".png";
		const path = join(project, destination);
		await checkDestination(path);
		signal?.throwIfAborted();
		const body = JSON.stringify({ model: config.model, prompt, size, n: 1 });
		const plan = {
			operation: "images.generate", origin: config.url.origin, provider: config.local ? "loopback" : "hosted",
			model: config.model, size, count: 1, destination, inputSha256: digest(prompt),
			cost: "Unknown. The provider may charge for this request.",
		};
		const binding = digest(JSON.stringify([plan, resolve(project), config.url.href, config.key, body]));
		if (action === "quote") {
			if (confirm || expectedPlanHash) throw new ScenarioError("INVALID_ARGS", "Omit approval fields on quote.");
			const expires = Date.now() + 600000;
			const planHash = digest(JSON.stringify([binding, randomUUID(), expires]));
			if (quotes.size >= 128) quotes.delete(quotes.keys().next().value!);
			quotes.set(planHash, { binding, expires });
			return { success: true, action, plan, planHash, expiresAt: new Date(expires).toISOString() };
		}
		const quote = expectedPlanHash && quotes.get(expectedPlanHash);
		if (!confirm || !expectedPlanHash || !quote || quote.binding !== binding || Date.now() >= quote.expires)
			throw new ScenarioError("APPROVAL_REQUIRED", "Obtain a fresh quote and explicit user approval of the exact plan on this server.");
		quotes.delete(expectedPlanHash);
		attempted = true;
		const png = await request(config, body, size, signal);
		await publish(path, png, signal);
		return { success: true, action, plan, planHash: expectedPlanHash, bytes: png.length, sha256: digest(png),
			next: "Use unity_manage_asset import with the destination path and inspect the returned GUID." };
	} catch (e) {
		const error = signal?.aborted ? new ScenarioError("CANCELED", "Canceled. Check staging and provider activity before retrying.") :
			e instanceof ScenarioError ? e : new ScenarioError("STAGE_PATH", "Check Assets/UnityMcpStage exists, is writable and supports hard links. Check the destination before retrying.");
		return { ...asFailure(error), providerAttempted: attempted };
	}
}
