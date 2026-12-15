import { createHash } from "node:crypto";
import { constants, type BigIntStats } from "node:fs";
import * as fs from "node:fs/promises";
import * as path from "node:path";

interface EmbeddedPackage {
	name: string;
	version: string;
	root: string;
}

export interface ProjectAsset {
	path: string;
	embeddedPackage?: EmbeddedPackage;
	kind: "script" | "asmdef" | "scene" | "prefab" | "asset";
	directory?: boolean;
	guid?: string;
	hash?: string;
	metaHash?: string;
	dependencies: string[];
	scriptGuids?: string[];
	assembly?: { name: string; references: string[] };
	assemblyReference?: string;
}

export interface ProjectAssetIssue { path: string; code: string }

export interface ProjectAssetIndex {
	assets: ProjectAsset[];
	embeddedPackageCount: number;
	complete: boolean;
	issues: ProjectAssetIssue[];
	issueCount: number;
	scannedAt: string;
	fingerprint: string;
}

export class ProjectMemoryError extends Error {
	constructor(readonly code: string, message: string, readonly detail?: unknown) { super(message); }
}

export const sha256 = (bytes: string | Buffer) => createHash("sha256").update(bytes).digest("hex");
export const guidPattern = /^[a-f0-9]{32}$/i;
export const memoryErrorCode = (error: unknown) => (error as NodeJS.ErrnoException)?.code ?? "UNREADABLE";

export function checkMemoryCancellation(signal?: AbortSignal) {
	if (signal?.aborted) throw new ProjectMemoryError("CANCELED", "Project memory request canceled.");
}

export function relativeProjectPath(raw: string): string {
	const parts = raw.replaceAll("\\", "/").split("/");
	if (parts.some(part => !part || part === "." || part === ".." || /[:\0]/.test(part)
		|| (process.platform === "win32" && (/[. ]$/.test(part) || /^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)/i.test(part)))))
		throw new ProjectMemoryError("INVALID_PATH", "Use a path relative to the selected Unity project.");
	return parts.join("/");
}

export async function canonicalMemoryProject(project: string): Promise<string> {
	if (!project.trim()) throw new ProjectMemoryError("PROJECT_SCOPE_REQUIRED", "Select a Unity project for project memory.");
	try {
		const root = await fs.realpath(project);
		if (!(await fs.lstat(root)).isDirectory()) throw new Error();
		return root;
	} catch {
		throw new ProjectMemoryError("PROJECT_UNAVAILABLE", "The selected Unity project directory is unavailable.");
	}
}

export async function checkMemoryDirectory(directory: string): Promise<void> {
	// realpath also detects Windows volume junctions that can appear as directories to lstat.
	const info = await fs.lstat(directory);
	if (info.isSymbolicLink() || !info.isDirectory() || path.relative(directory, await fs.realpath(directory)) !== "")
		throw new ProjectMemoryError("UNSAFE_PATH", "Project memory requires ordinary in-project directories.");
}

const regular = (info: BigIntStats) => info.isFile() && info.nlink === 1n;
export const signature = (info: BigIntStats) => `${info.dev}:${info.ino}:${info.size}:${info.mtimeNs}:${info.ctimeNs}`;

export async function fileInfo(filename: string, maxBytes: number): Promise<BigIntStats> {
	const info = await fs.lstat(filename, { bigint: true });
	if (!regular(info)) throw new ProjectMemoryError("UNSAFE_PATH", "Project memory reads ordinary project files only.");
	if (info.size > maxBytes) throw new ProjectMemoryError("FILE_LIMIT", "Project memory file exceeds the read limit.");
	return info;
}

export async function readFile(filename: string, before: BigIntStats, signal?: AbortSignal): Promise<Buffer> {
	checkMemoryCancellation(signal);
	const handle = await fs.open(filename, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	try {
		const opened = await handle.stat({ bigint: true });
		const expected = signature(before);
		if (!regular(opened) || signature(opened) !== expected)
			throw new ProjectMemoryError("FILE_CHANGED", "Project file changed during the scan.");
		const bytes = Buffer.allocUnsafe(Number(opened.size));
		let offset = 0;
		while (offset < bytes.length) {
			checkMemoryCancellation(signal);
			const { bytesRead } = await handle.read(bytes, offset, Math.min(bytes.length - offset, 512 * 1024), offset);
			if (bytesRead === 0) break;
			offset += bytesRead;
		}
		if (offset !== bytes.length || signature(await handle.stat({ bigint: true })) !== expected
			|| signature(await fs.lstat(filename, { bigint: true })) !== expected)
			throw new ProjectMemoryError("FILE_CHANGED", "Project file changed during the scan.");
		return bytes;
	} finally {
		await handle.close();
	}
}

export async function readMemoryFile(root: string, relative: string, maxBytes: number, signal?: AbortSignal,
	reserve?: (bytes: number) => void): Promise<Buffer> {
	checkMemoryCancellation(signal);
	const parts = relativeProjectPath(relative).split("/");
	let directory = root;
	for (const part of parts.slice(0, -1)) {
		directory = path.join(directory, part);
		await checkMemoryDirectory(directory);
	}
	const filename = path.join(directory, parts.at(-1)!);
	const info = await fileInfo(filename, maxBytes);
	reserve?.(Number(info.size));
	return readFile(filename, info, signal);
}

const metaLimit = 1024 * 1024;
const assetLimit = 16 * 1024 * 1024;
const scanByteLimit = 256 * 1024 * 1024;
const scanEntryLimit = 100_000;
const scanIssueLimit = 100;
const scanTimeLimit = 30_000;
const fileReferenceLimit = 4096;
const scanReferenceLimit = 500_000;
export const yamlKinds: ReadonlySet<string> = new Set([".unity", ".prefab", ".asset", ".mat", ".anim", ".controller", ".overridecontroller",
	".playable", ".mask", ".spriteatlas", ".spriteatlasv2", ".mixer", ".rendertexture", ".preset", ".terrainlayer",
	".guiskin", ".physicmaterial", ".physicsmaterial2d", ".fontsettings", ".vfx", ".shadervariants"]);
const uiKinds = new Set([".uxml", ".uss", ".tss"]);

interface ParsedFile {
	hash: string;
	guid?: string;
	dependencies?: string[];
	scriptGuids?: string[];
	assembly?: ProjectAsset["assembly"];
	assemblyReference?: string;
	issue?: string;
}
type Cache = Map<string, { signature: string; parsed: ParsedFile }>;
const caches = new Map<string, Cache>();

function parseFile(filename: string, bytes: Buffer): ParsedFile {
	const hash = sha256(bytes);
	const extension = path.extname(filename).toLowerCase();
	if (extension === ".cs") return { hash };
	const source = bytes.toString("utf8").replace(/^\uFEFF/, "");
	let limited = false;
	function guids(matches: Iterable<RegExpMatchArray>): string[] {
		const unique = new Set<string>();
		for (const match of matches) {
			const guid = match[1].toLowerCase();
			if (/^0+$/.test(guid) || unique.has(guid)) continue;
			if (unique.size === fileReferenceLimit) {
				limited = true;
				break;
			}
			unique.add(guid);
		}
		return [...unique].sort();
	}
	const referenceIssue = () => limited ? { issue: "FILE_REFERENCE_LIMIT" } : {};
	if (extension === ".meta") {
		const identities = guids(source.matchAll(/^guid:[ \t]*([a-f0-9]{32})[ \t]*\r?$/gmi));
		const guid = identities.length === 1 ? identities[0] : undefined;
		const dependencies = guids(source.matchAll(/(?:[\s,{])guid:[ \t]*([a-f0-9]{32})(?=[\s,}]|$)/gi)).filter(g => g !== guid);
		return { hash, guid, dependencies, ...referenceIssue(), ...(guid === undefined && { issue: "INVALID_META_GUID" }) };
	}
	if (extension === ".asmdef" || extension === ".asmref") {
		try {
			const assembly = JSON.parse(source);
			const references = extension === ".asmref" ? [assembly.reference] : (assembly.references ?? []);
			if ((extension === ".asmdef" && (typeof assembly.name !== "string" || !assembly.name.trim() || assembly.name.length > 512))
				|| !Array.isArray(references) || !references.every(reference => typeof reference === "string" && reference.trim() && reference.length <= 512))
				return { hash, issue: "INVALID_ASSEMBLY_JSON" };
			const bounded = references.slice(0, fileReferenceLimit);
			const dependencies = guids(bounded.flatMap(reference => [...reference.matchAll(/^GUID:([a-f0-9]{32})$/gi)]));
			return { hash, dependencies, ...(references.length > fileReferenceLimit && { issue: "FILE_REFERENCE_LIMIT" }),
				...(extension === ".asmdef" ? { assembly: { name: assembly.name, references: bounded } }
					: { assemblyReference: assembly.reference }) };
		} catch {
			return { hash, issue: "INVALID_ASSEMBLY_JSON" };
		}
	}
	if (uiKinds.has(extension))
		return { hash, dependencies: guids(source.matchAll(/(?:[?&]|&amp;)guid=([a-f0-9]{32})(?![a-f0-9])/gi)), ...referenceIssue() };
	if (!/^(?:%YAML\b|--- !u!)/.test(source)) return { hash, issue: "UNSUPPORTED_SERIALIZATION" };
	return {
		hash,
		dependencies: guids(source.matchAll(/(?:[\s,{])guid:[ \t]*([a-f0-9]{32})(?=[\s,}]|$)/gi)),
		scriptGuids: guids(source.matchAll(/^ *m_Script:[ \t]*\{[^}\r\n]*?\bguid:[ \t]*([a-f0-9]{32})(?=[\s,}])[^}\r\n]*\}/gmi)),
		...referenceIssue(),
	};
}

function fileKind(name: string): ProjectAsset["kind"] {
	switch (path.extname(name).toLowerCase()) {
		case ".cs": return "script";
		case ".asmdef": return "asmdef";
		case ".unity": return "scene";
		case ".prefab": return "prefab";
		default: return "asset";
	}
}

function embeddedIdentity(root: string, bytes: Buffer): EmbeddedPackage {
	try {
		const { name, version } = JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/, ""));
		if (typeof name === "string" && name.length <= 214 && /^[a-z0-9][a-z0-9._-]*$/i.test(name)
			&& typeof version === "string" && version.length <= 128 && /^\d+\.\d+\.\d+(?:[-+][\w.+-]+)?$/.test(version))
			return { name, version, root };
	} catch { /* Invalid manifests are reported without echoing their contents. */ }
	throw new ProjectMemoryError("INVALID_PACKAGE_MANIFEST", "Expected an embedded package name and version.");
}

export async function scanProjectAssets(project: string, signal?: AbortSignal, force = false,
	scope: "assets" | "assetsAndEmbeddedPackages" = "assets", subfolder?: string): Promise<ProjectAssetIndex> {
	checkMemoryCancellation(signal);
	const root = await canonicalMemoryProject(project);
	if (subfolder !== undefined) {
		subfolder = relativeProjectPath(subfolder);
		const parts = subfolder.split("/");
		if (scope !== "assets" || parts[0] !== "Assets" || parts.some(p => p.startsWith(".") || p.endsWith("~")))
			throw new ProjectMemoryError("INVALID_PATH","Select a visible folder under Assets.");
		let directory=root;
		for (const part of parts) {
			directory=path.join(directory,part);
			await checkMemoryDirectory(directory);
		}
	}
	const key = subfolder ? root+"\0"+subfolder : root;
	const previous = force ? undefined : caches.get(key);
	const next: Cache = new Map();
	const assets: ProjectAsset[] = [];
	const packages = new Map<string, { identity: EmbeddedPackage; hash: string }>();
	const issues: ProjectAssetIssue[] = [];
	const until = Date.now() + scanTimeLimit;
	let entries = 0;
	let bytesRead = 0;
	let referenceCount = 0;
	let issueCount = 0;
	function issue(relative: string, code: string) {
		issueCount++;
		if (issues.length < scanIssueLimit) issues.push({ path: relative, code });
	}
	function noteError(relative: string, error: unknown) {
		checkMemoryCancellation(signal);
		issue(relative, memoryErrorCode(error));
	}
	function retain(relative: string, current: string, parsed: ParsedFile): ParsedFile {
		if (parsed.issue) issue(relative, parsed.issue);
		const count = (parsed.dependencies?.length ?? 0) + (parsed.scriptGuids?.length ?? 0) + (parsed.assembly?.references.length ?? 0);
		if (referenceCount + count > scanReferenceLimit) {
			issue(relative, "SCAN_REFERENCE_LIMIT");
			return { hash: parsed.hash, guid: parsed.guid };
		}
		referenceCount += count;
		next.set(relative, { signature: current, parsed });
		return parsed;
	}
	async function parse(relative: string, sizeLimit: number): Promise<ParsedFile | undefined> {
		const filename = path.join(root, relative);
		try {
			checkMemoryCancellation(signal);
			const info = await fileInfo(filename, sizeLimit);
			const current = signature(info);
			const cached = previous?.get(relative);
			if (cached?.signature === current) return retain(relative, current, cached.parsed);
			if (bytesRead + Number(info.size) > scanByteLimit) {
				issue(relative, "SCAN_BYTE_LIMIT");
				return undefined;
			}
			bytesRead += Number(info.size);
			return retain(relative, current, parseFile(filename, await readFile(filename, info, signal)));
		} catch (error) {
			noteError(relative, error);
			return undefined;
		}
	}
	async function discoverPackage(directory: string) {
		const manifest = directory + "/package.json";
		try {
			const bytes = await readMemoryFile(root, manifest, metaLimit, signal, size => {
				if (bytesRead + size > scanByteLimit) throw new ProjectMemoryError("SCAN_BYTE_LIMIT", "Package scan byte limit.");
				bytesRead += size;
			});
			packages.set(directory, { identity: embeddedIdentity(directory, bytes), hash: sha256(bytes) });
			directories.push(directory);
		} catch (error) {
			if (memoryErrorCode(error) !== "ENOENT") noteError(manifest, error);
		}
	}
	async function scanAsset(relative: string, folder: boolean, metaPaths: Set<string>) {
		const asset: ProjectAsset = { path: relative, kind: folder ? "asset" : fileKind(relative), ...(folder && { directory: true }), dependencies: [] };
		const ext = path.extname(relative).toLowerCase();
		const recognized = asset.kind !== "asset" || yamlKinds.has(ext) || uiKinds.has(ext) || ext === ".asmref";
		const pkg = relative.startsWith("Packages/") ? packages.get(relative.split("/", 2).join("/")) : undefined;
		const manifest = pkg && relative === pkg.identity.root + "/package.json";
		if (pkg) {
			if (folder || (!manifest && !recognized)) return;
			asset.embeddedPackage = pkg.identity;
		}
		const contents = !folder && recognized
			? await parse(relative, assetLimit) : undefined;
		// An unreadable assembly file still prevents scripts from inheriting a parent definition.
		if (pkg && !manifest && !contents && ext !== ".asmdef" && ext !== ".asmref") return;
		const metaPath = `${relative}.meta`;
		const meta = metaPaths.has(metaPath) ? await parse(metaPath, metaLimit) : undefined;
		asset.guid = meta?.guid;
		asset.hash = manifest ? pkg.hash : contents?.hash;
		asset.metaHash = meta?.hash;
		asset.assembly = contents?.assembly;
		asset.assemblyReference = contents?.assemblyReference;
		asset.scriptGuids = contents?.scriptGuids;
		asset.dependencies = [...new Set([...(contents?.dependencies ?? []), ...(meta?.dependencies ?? [])])].sort();
		if (!manifest && !metaPaths.has(metaPath)) issue(relative, "MISSING_META");
		assets.push(asset);
	}
	const directories = scope === "assetsAndEmbeddedPackages" ? ["Packages", "Assets"] : [subfolder ?? "Assets"];
	for (let relative = directories.pop(); relative !== undefined; relative = directories.pop()) {
		checkMemoryCancellation(signal);
		if (entries >= scanEntryLimit || Date.now() >= until) {
			issue(relative, entries >= scanEntryLimit ? "SCAN_ENTRY_LIMIT" : "SCAN_TIME_LIMIT");
			break;
		}
		const absolute = path.join(root, relative);
		const files: { path: string; folder: boolean }[] = [];
		const metaPaths = new Set<string>();
		try {
			await checkMemoryDirectory(absolute);
			for await (const entry of await fs.opendir(absolute)) {
				checkMemoryCancellation(signal);
				if (++entries > scanEntryLimit || Date.now() >= until) {
					issue(relative, entries > scanEntryLimit ? "SCAN_ENTRY_LIMIT" : "SCAN_TIME_LIMIT");
					break;
				}
				if (entry.name.startsWith(".") || entry.name.endsWith("~")) continue;
				if (relative.startsWith("Packages") && /^(?:PackageCache|Library|node_modules|obj|bin)$/i.test(entry.name)) continue;
				const child = `${relative}/${entry.name}`;
				if (entry.name.includes("\\") || entry.name.includes(":")) issue(child, "UNSAFE_PATH");
				else if (relative === "Packages") {
					if (entry.isDirectory()) await discoverPackage(child);
					else if (!entry.isFile()) issue(child, "UNSAFE_PATH");
				}
				else if (entry.isDirectory()) {
					directories.push(child);
					files.push({ path: child, folder: true });
				}
				else if (!entry.isFile()) issue(child, "UNSAFE_PATH");
				else if (entry.name.endsWith(".meta")) metaPaths.add(child);
				else files.push({ path: child, folder: false });
			}
		} catch (error) {
			if (relative !== "Packages" || memoryErrorCode(error) !== "ENOENT") noteError(relative, error);
		}
		for (let i = 0; i < files.length; i += 12) {
			if (Date.now() >= until) {
				issue(relative, "SCAN_TIME_LIMIT");
				break;
			}
			await Promise.all(files.slice(i, i + 12).filter(file => !file.folder || metaPaths.has(`${file.path}.meta`))
				.map(file => scanAsset(file.path, file.folder, metaPaths)));
		}
	}
	checkMemoryCancellation(signal);
	caches.delete(key);
	caches.set(key, next);
	if (caches.size > 3) caches.delete(caches.keys().next().value!);
	assets.sort((a, b) => a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
	issues.sort((a, b) => a.path.localeCompare(b.path) || a.code.localeCompare(b.code));
	const fingerprint = createHash("sha256");
	for (const asset of assets) fingerprint.update(JSON.stringify(asset) + "\n");
	return { assets, embeddedPackageCount: packages.size, fingerprint: fingerprint.digest("hex"),
		scannedAt: new Date().toISOString(), complete: issueCount === 0, issues, issueCount };
}
