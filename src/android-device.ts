import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import { constants } from "node:fs";
import * as fs from "node:fs/promises";
import * as path from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import { promisify } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { artifactsDirectory } from "./player-journey-visual.js";
import { toolSchema, type Obj } from "./player-scenario.js";
import { canonicalMemoryProject, readMemoryFile, relativeProjectPath } from "./project-memory-index.js";
import { labError } from "./playtest-lab.js";
import type { WorkflowContext } from "./workflow-context.js";

const serial = z.string().regex(/^[A-Za-z0-9][A-Za-z0-9_.:-]{0,99}$/);
const packageId = z.string().max(200).regex(/^[a-zA-Z][a-zA-Z0-9_]*(?:\.[a-zA-Z][a-zA-Z0-9_]*)+$/)
	.refine(p => !p.startsWith("com.android.") && !p.startsWith("android."));
const config = z.strictObject({
	allowDeviceTesting: z.literal(true), dedicatedDevices: z.array(serial).min(1).max(64), packageId,
	activity: z.string().regex(/^\.?[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)*$/).max(240),
	apk: z.strictObject({ path: z.string().max(512), sha256: z.string().regex(/^[a-f0-9]{64}$/) }).optional(),
});
const fraction = z.number().min(.05).max(.95);
const gesture = z.discriminatedUnion("type", [
	z.strictObject({ type: z.literal("tap"), x: fraction, y: fraction }),
	z.strictObject({ type: z.literal("swipe"), x: fraction, y: fraction, toX: fraction, toY: fraction, ms: z.int().min(50).max(2000).optional() }),
	z.strictObject({ type: z.literal("wait"), ms: z.int().min(1).max(10000) }),
]);
const schema = z.strictObject({
	action: z.enum(["status", "install", "launch", "test"]), serial,
	replace: z.boolean().optional(), steps: z.array(gesture).min(1).max(64).optional(),
	maxP95Ms: z.number().positive().max(10000).optional(), timeoutMs: z.int().min(100).max(300000).optional(),
});
export const ANDROID_DEVICE_TOOL: Tool = { name: "unity_android_device",
	description: "Install a pinned development APK or test an enrolled Android device. Runs bounded foreground gestures and measures package frame times and memory. Requires project configuration.",
	inputSchema: toolSchema(schema) };
const execute = promisify(execFile);
const host = {
	async tools(install: boolean) {
		const configured = process.env.ANDROID_HOME || process.env.ANDROID_SDK_ROOT;
		if (!configured || !path.isAbsolute(configured)) throw new Error("Set ANDROID_HOME to the trusted Android SDK installation.");
		const root = await fs.realpath(configured);
		const suffix = process.platform === "win32" ? ".exe" : "";
		const checked = async (relative: string) => {
			const exe = path.join(root, relative);
			if (path.relative(exe, await fs.realpath(exe)) || !(await fs.lstat(exe)).isFile()) throw new Error("Use regular SDK executables.");
			return exe;
		};
		const adb = await checked("platform-tools/adb" + suffix);
		let aapt: string | undefined;
		if (install) {
			const entries = await fs.readdir(path.join(root, "build-tools"), { withFileTypes: true });
			const versions = entries.filter(e => e.isDirectory() && /^\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(e.name)).map(e => e.name);
			versions.sort((a, b) => b.localeCompare(a, "en", { numeric: true }));
			if (!versions.length) throw new Error("Install a stable version of Android SDK Build Tools for APK inspection.");
			aapt = await checked(path.join("build-tools", versions[0], "aapt2" + suffix));
		}
		return { adb, aapt };
	},
	async run(executable: string, args: string[], signal: AbortSignal) {
		// Avoid inherited adb server selection. Every device operation uses a pinned transport id.
		const env = { ...process.env };
		for (const key of ["ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_ADDRESS", "ANDROID_ADB_SERVER_PORT", "ANDROID_SERIAL"]) delete env[key];
		try {
			const { stdout } = await execute(executable, args, { env, cwd: path.dirname(executable), shell: false,
				windowsHide: true, signal, encoding: "utf8", maxBuffer: 8 * 1024 * 1024 });
			return stdout.trim();
		} catch (error) {
			signal.throwIfAborted();
			// A full dumpsys error could contain unrelated device data.
			throw new Error(path.basename(executable) + " failed (" + String((error as NodeJS.ErrnoException).code ?? "interrupted") + ").");
		}
	},
};
const manifestPath = "ProjectSettings/UnityMCPAndroidDevice.json";
const busy = new Set<string>();

async function stageApk(root: string, spec: NonNullable<z.infer<typeof config>["apk"]>, dir: string, signal: AbortSignal) {
	const relative = relativeProjectPath(spec.path);
	if (!relative.startsWith("Builds/") || !relative.toLowerCase().endsWith(".apk")) throw new Error("Enroll a project APK under Builds.");
	const source = path.join(root, relative);
	if (path.relative(source, await fs.realpath(source)) !== "") throw new Error("Linked APK paths are unsupported.");
	const handle = await fs.open(source, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
	try {
		const info = await handle.stat();
		const limit = 2 * 1024 ** 3;
		if (!info.isFile() || info.nlink !== 1 || info.size < 4 || info.size > limit) throw new Error("Expected an ordinary APK up to 2 GiB.");
		const target = path.join(dir, "enrolled.apk");
		const output = await fs.open(target, "wx", 0o600);
		try {
			const hash = createHash("sha256");
			let total = 0;
			for await (const chunk of handle.createReadStream({ start: 0, autoClose: false, signal })) {
				total += chunk.length;
				if (total > info.size) throw new Error("APK changed while being copied.");
				hash.update(chunk);
				await output.writeFile(chunk);
			}
			if (total !== info.size || hash.digest("hex") !== spec.sha256) throw new Error("APK differs from the enrolled SHA-256.");
			return target;
		} finally { await output.close(); }
	} finally { await handle.close(); }
}

type FrameRing = { rows: Map<string, number>; latestStart: bigint; anchor?: string; epoch?: string; total?: number; pending?: string };
function frameSnapshot(text: string) {
	const rings = new Map<string, FrameRing>();
	let pid = "", window = "", epoch: string | undefined, total: number | undefined, valid = true;
	let ring: FrameRing | undefined;
	let startColumn = -1, endColumn = -1;
	for (const line of text.split(/\r?\n/)) {
		const s = line.trim();
		if (!/^\d+,/.test(s)) {
			ring = undefined;
			const process = /Graphics info for pid (\d+)/i.exec(s);
			if (process || s.startsWith("Window:")) {
				if (process) pid = process[1];
				window = process ? "" : s.slice(7).trim();
				epoch = undefined;
				total = undefined;
			} else if (s.startsWith("Stats since:")) epoch = s.slice(12).trim();
			else if (s.startsWith("Total frames rendered:")) total = Number(s.slice(22).trim());
			else if (s.startsWith("Flags,")) {
				const header = s.split(","), key = pid + "/" + window;
				startColumn = header.indexOf("IntendedVsync");
				endColumn = header.indexOf("FrameCompleted");
				if (rings.has(key) || startColumn < 0 || endColumn < 0) valid = false;
				ring = { epoch, total, latestStart: -1n, rows: new Map() };
				rings.set(key, ring);
			}
			continue;
		}
		if (!ring) continue;
		// Only the newest slot may still have the previous frame's completion time.
		if (ring.pending !== undefined) valid = false;
		const fields = s.split(",");
		if (fields[0] !== "0") continue;
		const start = fields[startColumn], end = fields[endColumn];
		if (!/^\d{1,19}$/.test(start ?? "") || !/^\d{1,19}$/.test(end ?? "")) { valid = false; continue; }
		const ns = BigInt(start), elapsed = Number(BigInt(end) - ns) / 1e6;
		if (elapsed > 0 && elapsed <= 60000) {
			const key = start + "/" + end;
			ring.rows.set(key, elapsed);
			if (ns >= ring.latestStart) { ring.latestStart = ns; ring.anchor = key; }
		} else if (elapsed <= 0 && ns > ring.latestStart) ring.pending = start;
		else valid = false;
	}
	return { rings, valid: valid && rings.size > 0 };
}

function frameSampler(read: () => Promise<string>, cancel: AbortSignal) {
	let previous: ReturnType<typeof frameSnapshot> | undefined;
	const seen = new Set<string>(), times: number[] = [];
	const reasons = new Set<string>();
	let samples = 0, gaps = 0;
	async function sample() {
		cancel.throwIfAborted();
		samples++;
		let next;
		try { next = frameSnapshot(await read()); }
		catch { cancel.throwIfAborted(); reasons.add("snapshot-unavailable"); gaps++; return; }
		if (!next.valid) reasons.add("unsupported-timing-data");
		if (next.valid && [...next.rings.values()].some(ring => ring.pending !== undefined)) {
			// A live Android frame ring can expose the new IntendedVsync before
			// FrameCompleted is updated. Resolve only that slot, without extending
			// the measurement window to include frames from the confirmation read.
			await sleep(24, undefined, { signal: cancel });
			samples++;
			try {
				const confirmed = frameSnapshot(await read());
				for (const [name, ring] of next.rings) {
					if (ring.pending === undefined) continue;
					const other = confirmed.rings.get(name);
					const matches = other && [...other.rows].filter(([key]) => key.startsWith(ring.pending + "/"));
					if (!confirmed.valid || !other || other.epoch !== ring.epoch ||
						(ring.total !== undefined && other.total !== undefined && other.total < ring.total) ||
						matches?.length !== 1) {
						reasons.add("unconfirmed-frame"); gaps++; continue;
					}
					const [key, duration] = matches[0];
					ring.rows.set(key, duration);
					ring.anchor = key;
				}
			} catch { cancel.throwIfAborted(); reasons.add("snapshot-unavailable"); gaps++; }
		}
		let gap = false;
		for (const [name, ring] of next.rings) {
			const prior = previous?.rings.get(name);
			if (previous && (!prior || !prior.anchor || !ring.rows.has(prior.anchor) || prior.epoch !== ring.epoch ||
				(prior.total !== undefined && ring.total !== undefined && ring.total < prior.total))) gap = true;
			for (const [key, duration] of ring.rows) {
				const id = name + "/" + key;
				if (seen.has(id)) continue;
				if (seen.size >= 100000) { reasons.add("frame-limit"); break; }
				seen.add(id);
				if (prior) times.push(duration);
			}
		}
		if (previous && [...previous.rings.keys()].some(name => !next.rings.has(name))) gap = true;
		if (gap) { reasons.add("ring-reset-or-missing-overlap"); gaps++; }
		previous = next;
	}
	return {
		times, coverage: () => ({ complete: !reasons.size && samples >= 2 && times.length > 0,
			samples, gaps, reasons: times.length ? [...reasons] : [...reasons, "no-new-frames"] }),
		async during(steps: () => Promise<void>) {
			await sample();
			const stop = new AbortController();
			const polling = (async () => {
				while (!stop.signal.aborted && !cancel.aborted) {
					await sleep(350, undefined, { signal: stop.signal }).catch(() => undefined);
					if (!stop.signal.aborted && !cancel.aborted) await sample();
				}
			})();
			// Cancellation may interrupt a poll before the in-flight gesture unwinds.
			void polling.catch(() => undefined);
			try { await steps(); }
			finally { stop.abort(); await polling; }
			await sample();
		},
	};
}
function focus(text: string, pkg: string) {
	const entries = [...text.matchAll(/\bmCurrentFocus=Window\{([\da-fA-F]+) u0 ([\w.]+)\/[\w.$]+\}/g)];
	if (entries.length !== 1 || entries[0][2] !== pkg) throw new Error("The enrolled package must own the single focused window for user 0.");
	const id = entries[0][1];
	const blocks = text.split(/(?=Window #\d+ Window\{)/).filter(section => section.startsWith("Window #") &&
		section.split("\n", 1)[0].includes("Window{" + id + " u0 " + pkg + "/"));
	if (blocks.length !== 1) throw new Error("The focused app window has no verifiable bounds.");
	const block = blocks[0];
	if (/\bm(?:Obscured=true|HaveFrame=false|HasSurface=false)\b/.test(block))
		throw new Error("The focused app window is obscured or not ready.");
	const rect = /(?:\bmFrame=|\bframe=)\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]/.exec(block);
	if (!rect) throw new Error("Could not verify the focused app window frame.");
	const [left, top, right, bottom] = rect.slice(1).map(Number);
	if (left < 0 || top < 0 || right <= left || bottom <= top || right > 16384 || bottom > 16384 ||
		/\bmDisplayId=(?!0\b)\d+/.test(block)) throw new Error("Unsupported app window geometry or display.");
	return { left, top, right, bottom };
}
function debuggable(text: string, pkg: string) {
	const sections = text.split(/(?=^\s*Package \[[\w.]+\])/m).filter(s => s.trimStart().startsWith("Package [" + pkg + "]"));
	if (sections.length !== 1) return false;
	const flags = [...sections[0].matchAll(/(?:^|\s)(?:pkgFlags|flags)=\[([^\]]*)\]/gm)].flatMap(m => m[1].trim().split(/\s+/));
	return flags.includes("DEBUGGABLE") && !flags.includes("SYSTEM") && !flags.includes("UPDATED_SYSTEM_APP");
}

export async function runAndroidDevice(args: Obj, project: string, signal?: AbortSignal, _context?: WorkflowContext,
	deps = host): Promise<Obj> {
	let active = signal, lock: string | undefined, staged: string | undefined, attempted: string | undefined;
	let completedGestures = 0;
	try {
		const input = schema.parse(args);
		if ((input.replace !== undefined && input.action !== "install") ||
			((input.steps || input.maxP95Ms !== undefined) && input.action !== "test")) throw new Error("Arguments do not match the selected device action.");
		const timer = AbortSignal.timeout(input.timeoutMs ?? 60000);
		const cancel = signal ? AbortSignal.any([signal, timer]) : timer;
		active = cancel;
		cancel.throwIfAborted();
		const root = await canonicalMemoryProject(project);
		const bytes = await readMemoryFile(root, manifestPath, 65536, cancel);
		const manifest = config.parse(JSON.parse(bytes.toString("utf8").replace(/^\uFEFF/, "")));
		if (!manifest.dedicatedDevices.includes(input.serial)) throw new Error("The serial is not enrolled as a dedicated test device.");
		if (busy.has(input.serial)) throw new Error("Another device workflow is using this serial.");
		lock = input.serial;
		busy.add(lock);
		const { adb, aapt } = await deps.tools(input.action === "install");
		const pkg = manifest.packageId;
		if (input.action === "install") {
			if (!manifest.apk || !aapt) throw new Error("Enroll a pinned APK and install Android SDK Build Tools.");
			const dir = await artifactsDirectory(root);
			staged = path.join(dir, "enrolled.apk");
			await stageApk(root, manifest.apk, dir, cancel);
			const metadata = await deps.run(aapt, ["dump", "badging", staged], cancel);
			if (/^package: name='([^']+)'/m.exec(metadata)?.[1] !== pkg || !/^application-debuggable\s*$/m.test(metadata))
				throw new Error("The APK manifest must match the enrolled package ID and declare a debuggable application.");
		}
		const inventory = await deps.run(adb, ["devices", "-l"], cancel);
		const lines = inventory.split(/\r?\n/).map(line => line.trim().split(/\s+/)).filter(row => row[0] === input.serial);
		const transport = lines[0]?.find(field => /^transport_id:[1-9]\d{0,9}$/.test(field))?.split(":")[1];
		if (lines.length !== 1 || lines[0][1] !== "device" || !transport) throw new Error("The enrolled serial must be online and authorized with a unique adb transport ID.");
		const device = (args: string[]) => deps.run(adb, ["-t", transport, ...args], cancel);
		const read = (...tokens: string[]) => device(["shell", "-T", ...tokens]);
		if ((await read("am", "get-current-user")).trim() !== "0") throw new Error("A dedicated device with foreground user 0 is required.");
		const listed = await read("pm", "list", "packages", "--user", "0", pkg);
		if (listed && !listed.split(/\r?\n/).every(s => /^package:[\w.]+$/.test(s))) throw new Error("Unexpected installed-package inventory.");
		const installed = listed.split(/\r?\n/).includes("package:" + pkg);
		const base = { serial: input.serial, packageId: pkg };
		if (input.action === "status") {
			return { success: true, ...base, installed, model: (await read("getprop", "ro.product.model")).slice(0, 100),
				sdk: (await read("getprop", "ro.build.version.sdk")).slice(0, 8), abi: (await read("getprop", "ro.product.cpu.abi")).slice(0, 32) };
		}
		if (installed && !debuggable(await read("dumpsys", "package", pkg), pkg))
			throw new Error("The installed target must be a debuggable, non-system package.");
		if (input.action === "install") {
			if (installed && !input.replace) throw new Error("The package is installed. Use replace:true to replace this development APK.");
			attempted = "install";
			const result = await device(["install", "--user", "0", "-t", installed && input.replace ? "-r" : "-R", staged!]);
			if (!/^Success$/m.test(result.replace(/\r/g, ""))) throw new Error("ADB did not confirm installation.");
			return { success: true, ...base, installed: true, replaced: installed, sha256: manifest.apk!.sha256 };
		}
		if (!installed) throw new Error("The enrolled application is not installed.");
		if (input.action === "launch") {
			attempted = "launch";
			const result = await read("am", "start", "-W", "--user", "0", "-n", pkg + "/" + manifest.activity);
			if (!/^Status:\s*ok\s*$/m.test(result)) throw new Error("Activity Manager did not confirm launch.");
			return { success: true, ...base, activity: manifest.activity };
		}
		// Some Android builds omit Frames from the compact dump. Keep focus and
		// geometry in one snapshot rather than combining observations across apps.
		const bounds = async () => focus(await read("dumpsys", "window", "-a"), pkg);
		await bounds();
		const sampler = frameSampler(() => read("dumpsys", "gfxinfo", pkg, "framestats"), cancel);
		await sampler.during(async () => {
			for (const step of input.steps ?? [{ type: "wait", ms: 1000 } as const]) {
				if (step.type === "wait") { await sleep(step.ms, undefined, { signal: cancel }); continue; }
				const rect = await bounds();
				const x = (n: number) => String(rect.left + Math.floor(n * (rect.right - rect.left)));
				const y = (n: number) => String(rect.top + Math.floor(n * (rect.bottom - rect.top)));
				attempted = step.type;
				if (step.type === "tap") await read("input", "touchscreen", "tap", x(step.x), y(step.y));
				else await read("input", "touchscreen", "swipe", x(step.x), y(step.y), x(step.toX), y(step.toY), String(step.ms ?? 300));
				completedGestures++;
				attempted = undefined;
			}
			await bounds();
		});
		const times = sampler.times.sort((a, b) => a - b);
		const q = (p: number) => times.length ? times[Math.max(0, Math.ceil(p * times.length) - 1)] : null;
		const memory = await read("dumpsys", "meminfo", pkg);
		const pss = /\bTOTAL PSS:\s*([\d,]+)/.exec(memory)?.[1] ?? /^\s*TOTAL\s+(\d+)\s/m.exec(memory)?.[1];
		const p95 = q(.95);
		const coverage = sampler.coverage();
		const verdict = input.maxP95Ms === undefined ? "observed" : p95 === null ? "inconclusive" :
			p95 > input.maxP95Ms ? "fail" : coverage.complete ? "pass" : "inconclusive";
		const report = { ...base, verdict, coverage, completedGestures, frames: times.length, p50Ms: q(.5), p95Ms: p95, p99Ms: q(.99),
			totalPssKiB: pss === undefined ? null : Number(pss.replaceAll(",", "")), maxP95Ms: input.maxP95Ms };
		const dir = await artifactsDirectory(root);
		const file = path.join(dir, "android.json");
		await fs.writeFile(file, JSON.stringify({ ...report, input, frameMs: times }), { flag: "wx", mode: 0o600 });
		return { success: true, ...report, evidencePath: path.relative(root, file).split(path.sep).join("/") };
	} catch (error) {
		return { ...labError(error, active), completedGestures, ...(attempted && { attempted, resultKnown: false }) };
	} finally {
		if (staged) await fs.unlink(staged).catch(() => undefined);
		if (lock) busy.delete(lock);
	}
}
