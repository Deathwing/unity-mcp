import { execFile, spawn, type ChildProcess } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { constants, lstatSync, realpathSync, type BigIntStats } from "node:fs";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { z } from "zod";
import { checkMemoryDirectory, readMemoryFile, relativeProjectPath } from "./project-memory-index.js";
import { connectPlayer, pause, playerDeps, remaining, ScenarioError, type PlayerDeps } from "./player-scenario.js";

export const identifier = z.string().regex(/^[A-Za-z][A-Za-z0-9_-]{0,31}$/)
	.refine(name => !Object.hasOwn(Object.prototype, name));
export const revision = z.string().regex(/^(?:[0-9a-f]{40}|[0-9a-f]{64})$/);
const digest = z.string().regex(/^[0-9a-f]{64}$/);
const config = z.strictObject({
	allowLaunch: z.literal(true), profileAware: z.literal(true),
	builds: z.record(identifier, z.strictObject({ executable: z.string().max(512), sha256: digest, archiveSha256: digest.optional(), revision: revision.optional() })),
	resetCommand: z.string().min(1).max(160).optional(),
});
const manifestPath = "ProjectSettings/UnityMCPPlaytestLab.json";
export type LabBuild = { executable: string; sha256: string; revision?: string; resetCommand?: string; verifiedFile?: string;
	archiveSha256?: string; verifyArchive?: (signal: AbortSignal) => Promise<void> };
const signature = (s: BigIntStats) => [s.dev, s.ino, s.size, s.ctimeNs, s.mtimeNs, s.mode].join("/");

// A Unity launcher may be byte-identical across builds. Include the data, assemblies and native
// libraries in the evidence. Recheck cheap file and directory signatures before later trials.
async function fingerprintArchive(executable: string, root: string, signal: AbortSignal) {
	const folder = process.platform === "darwin" ? path.resolve(path.dirname(executable), "../..") : path.dirname(executable);
	const relative = path.relative(root, folder).split(path.sep);
	if (relative[0] !== "Builds" || relative.length < 2)
		throw new Error("Keep each archived build in a separate folder below Builds.");
	const hash = createHash("sha256");
	const receipts = new Map<string, string>();
	let total = 0n;
	const changed = () => new ScenarioError("BUILD_CHANGED", "Player files changed during or after archive verification.");
	async function visit(file: string, level: number): Promise<void> {
		signal.throwIfAborted();
		if (level > 48 || receipts.size >= 50000) throw new Error("Archive exceeds 50,000 entries or 48 nested levels.");
		const info = await fs.lstat(file, { bigint: true });
		const stamp = signature(info);
		receipts.set(file, stamp);
		if (info.isDirectory()) {
			const entries = await fs.readdir(file);
			if (entries.length > 50000) throw new Error("Archive has too many entries.");
			for (const entry of entries.sort()) await visit(path.join(file, entry), level + 1);
		} else {
			if (!info.isFile() || info.nlink !== 1n)
				throw new Error("Archive entries must be ordinary files or directories, without links.");
			total += info.size;
			if (total > 64n * 1024n ** 3n) throw new Error("Archive exceeds 64 GiB.");
			const handle = await fs.open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
			try {
				if (signature(await handle.stat({ bigint: true })) !== stamp) throw changed();
				const content = createHash("sha256");
				for await (const chunk of handle.createReadStream({ autoClose: false, signal })) content.update(chunk);
				const name = path.relative(folder, file).split(path.sep).join("/");
				hash.update(JSON.stringify([name, content.digest("hex")]) + "\n");
			} finally { await handle.close(); }
		}
		if (signature(await fs.lstat(file, { bigint: true })) !== stamp) throw changed();
	}
	await visit(folder, 0);
	async function verifyArchive(cancel: AbortSignal) {
		for (const [file, stamp] of receipts) {
			cancel.throwIfAborted();
			if (signature(await fs.lstat(file, { bigint: true })) !== stamp) throw changed();
		}
	}
	return { archiveSha256: hash.digest("hex"), verifyArchive };
}

// The manifest is maintained by the project owner. RPC arguments select an entry and never supply a command line.
export async function resolveLabBuild(root: string, name: string, signal: AbortSignal): Promise<LabBuild> {
	let manifest;
	try {
		const bytes = await readMemoryFile(root, manifestPath, 65536, signal);
		manifest = config.parse(JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/, "")));
	} catch (error) {
		signal.throwIfAborted();
		throw new ScenarioError("LAB_CONFIG_REQUIRED", "Provide a valid " + manifestPath + " for a trusted, profile-aware development player.", String(error));
	}
	if (!Object.hasOwn(manifest.builds, name)) throw new ScenarioError("UNKNOWN_BUILD", "Unconfigured build " + name);
	const entry = manifest.builds[name];
	const relative = relativeProjectPath(entry.executable);
	const executable = path.join(root, relative);
	if (relative.split("/")[0] !== "Builds" || path.relative(root, await fs.realpath(executable)) !== path.normalize(relative))
		throw new Error("The executable must be an ordinary file under the project's Builds directory.");
	const stem = path.parse(executable).name;
	const data = process.platform === "darwin" ? path.resolve(path.dirname(executable), "../Resources/Data") :
		path.join(path.dirname(executable), stem + "_Data");
	await checkMemoryDirectory(data);
	const markers = await Promise.all(["globalgamemanagers", "data.unity3d"].map(n => fs.lstat(path.join(data, n)).catch(() => undefined)));
	if (!markers.some(info => info?.isFile() && !info.isSymbolicLink())) throw new Error("Unity player data is missing.");
	const stat = await fs.lstat(executable, { bigint: true });
	if (!stat.isFile() || stat.nlink !== 1n || stat.size < 4n || stat.size > 1024n ** 3n)
		throw new Error("Expected an ordinary native player executable up to 1 GiB.");
	const handle = await fs.open(executable, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	try {
		const opened = await handle.stat({ bigint: true });
		if (!opened.isFile() || signature(opened) !== signature(stat))
			throw new Error("Player executable changed during verification.");
		const header = Buffer.alloc(4);
		await handle.read(header, 0, 4, 0);
		const magic = header.toString("hex");
		const native = process.platform === "win32" ? /\.exe$/i.test(executable) && magic.startsWith("4d5a") :
			process.platform === "linux" ? magic === "7f454c46" :
			process.platform === "darwin" && ["feedface", "cefaedfe", "feedfacf", "cffaedfe", "cafebabe", "cafebabf"].includes(magic);
		if (!native) throw new Error("Expected a native desktop player for this host.");
		const hash = createHash("sha256");
		for await (const chunk of handle.createReadStream({ start: 0, autoClose: false, signal })) hash.update(chunk);
		if (hash.digest("hex") !== entry.sha256 || signature(await handle.stat({ bigint: true })) !== signature(stat))
			throw new ScenarioError("BUILD_CHANGED", "Player executable SHA-256 differs from the configured build or changed during verification.");
	} finally { await handle.close(); }
	const archive = await fingerprintArchive(executable, root, signal);
	if (entry.archiveSha256 && archive.archiveSha256 !== entry.archiveSha256)
		throw new ScenarioError("BUILD_CHANGED", "Archive SHA-256 differs from the configured build.");
	return { ...entry, ...archive, executable, resetCommand: manifest.resetCommand, verifiedFile: signature(stat) };
}

export interface LaunchSpec {
	role: string; profile: string; temporary: string; log: string; label: string; seed: number; group: string;
}
export interface OwnedPlayer {
	pid: number; exited: () => boolean; stop: () => Promise<boolean>;
	showWithoutFocus?: (until: number, signal: AbortSignal) => Promise<void>;
}
const execute = promisify(execFile);
const active = new Set<ChildProcess>();
export function outstandingLabPlayers() { return [...active].flatMap(child => child.pid && child.exitCode === null && child.signalCode === null ? [child.pid] : []); }
function stopAtExit() { for (const child of active) child.kill("SIGKILL"); }
function forget(child: ChildProcess) {
	active.delete(child);
	if (!active.size) process.off("exit", stopAtExit);
}
export function launchPlayer(build: LabBuild, spec: LaunchSpec): OwnedPlayer {
	// A campaign may take an hour. Refuse a rebuilt or replaced executable between trials.
	if (path.relative(build.executable, realpathSync.native(build.executable)) !== "" ||
		signature(lstatSync(build.executable, { bigint: true })) !== build.verifiedFile)
		throw new ScenarioError("BUILD_CHANGED", "Archived player changed after digest verification.");
	// Keep OS, display and graphics settings. The player does not need the MCP host's API credentials.
	const env: NodeJS.ProcessEnv = {};
	for (const key of ["PATH", "SystemRoot", "WINDIR", "SystemDrive", "ComSpec", "ProgramFiles", "ProgramFiles(x86)",
		"ProgramData", "DISPLAY", "WAYLAND_DISPLAY", "XDG_RUNTIME_DIR", "XAUTHORITY", "LANG", "LC_ALL"]) {
		if (process.env[key] !== undefined) env[key] = process.env[key];
	}
	Object.assign(env, {
		HOME: spec.profile, USERPROFILE: spec.profile, LOCALAPPDATA: spec.profile, APPDATA: spec.profile,
		XDG_CONFIG_HOME: spec.profile, XDG_DATA_HOME: spec.profile, XDG_CACHE_HOME: spec.profile,
		TEMP: spec.temporary, TMP: spec.temporary, TMPDIR: spec.temporary,
		UNITY_MCP_LAB_PROFILE: spec.profile, UNITY_MCP_LAB_ROLE: spec.role,
		UNITY_MCP_LAB_SEED: String(spec.seed), UNITY_MCP_LAB_GROUP: spec.group,
	});
	const child = spawn(build.executable, ["-mcpPlayerId", spec.label, "-logFile", spec.log,
		...(process.platform === "win32" ? ["-screen-fullscreen", "0"] : [])], {
		env, shell: false, windowsHide: true, cwd: path.dirname(build.executable), stdio: "ignore",
	});
	let finished = false;
	const done = new Promise<void>(resolve => child.once("close", () => { finished = true; forget(child); resolve(); }));
	child.on("error", () => {}); // Spawn failure has no pid and still emits close.
	if (!child.pid) throw new ScenarioError("LAUNCH_FAILED", "Could not start the configured player.");
	if (!active.size) process.on("exit", stopAtExit);
	active.add(child);
	const exited = () => finished || child.exitCode !== null || child.signalCode !== null;
	const showWithoutFocus = process.platform !== "win32" ? undefined : async (until: number, signal: AbortSignal) => {
		if (!active.has(child) || exited()) throw new ScenarioError("PLAYER_EXITED", spec.role + " exited before window readiness.");
		const powershell = path.join(process.env.SystemRoot ?? "C:\\Windows", "System32/WindowsPowerShell/v1.0/powershell.exe");
		const script = fileURLToPath(new URL("./playtest-lab-window.ps1", import.meta.url));
		try {
			await execute(powershell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
				"-TargetPid", String(child.pid), "-LaunchLabel", spec.label], {
				windowsHide: true, signal, timeout: Math.min(12000, remaining(until, signal)), maxBuffer: 32768,
			});
		} catch {
			signal.throwIfAborted();
			throw new ScenarioError("LAB_WINDOW_UNAVAILABLE", "Could not show the owned Unity player window for " + spec.role + ".");
		}
	};
	return { pid: child.pid, exited, showWithoutFocus, async stop() {
		for (const sig of ["SIGTERM", "SIGKILL"] as const) {
			if (exited()) break;
			child.kill(sig);
			let timer: ReturnType<typeof setTimeout> | undefined;
			try { await Promise.race([done, new Promise<void>(resolve => { timer = setTimeout(resolve, 1500); })]); }
			finally { clearTimeout(timer); }
		}
		return exited();
	} };
}

export async function makeLaunchSpec(dir: string, role: string, seed: number, group: string): Promise<LaunchSpec> {
	const profile = await fs.mkdtemp(path.join(dir, role + "-"));
	const temporary = path.join(profile, "temp");
	await fs.mkdir(temporary, { mode: 0o700 });
	return { profile, temporary, seed, role, group, label: "lab-" + randomUUID(), log: path.join(profile, "Player.log") };
}

export async function readyPlayer(child: OwnedPlayer, spec: LaunchSpec, root: string, until: number,
	signal: AbortSignal, deps: PlayerDeps = playerDeps) {
	while (remaining(until, signal) > 0) {
		if (child.exited()) throw new ScenarioError("PLAYER_EXITED", spec.role + " exited before readiness.");
		const advert = deps.scan([spec.temporary]).find(p => p.pid === child.pid && p.playerId === spec.label && p.token && p.processStartedAt);
		if (advert?.processStartedAt) {
			const binding = { pid: child.pid, processStartedAt: advert.processStartedAt };
			const peer = await connectPlayer(binding, [spec.temporary], root, until, signal, deps);
			if (peer.identity.playerId !== spec.label || child.exited())
				throw new ScenarioError("PLAYER_IDENTITY_MISMATCH", "Authenticated player does not match the launched role.");
			return { binding, peer };
		}
		await pause(Math.min(100, remaining(until, signal)), signal);
	}
	throw new ScenarioError("TIMEOUT", "Player readiness deadline reached.");
}
