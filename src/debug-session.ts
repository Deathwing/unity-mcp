import { execFile, spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { randomUUID } from "node:crypto";
import * as fs from "node:fs/promises";
import * as os from "node:os";
import * as path from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import type { Tool } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import type { UnityBridge } from "./unity-bridge.js";

const execute = promisify(execFile);
const helperSource = fileURLToPath(new URL("../scripts/debug-session/Session.cs", import.meta.url));
const identifier = z.string().regex(/^[A-Za-z_][A-Za-z0-9_]{0,127}$/);
const pointSchema = z.strictObject({
	file: z.string().min(1).max(1024), line: z.int().min(1).max(10000000),
	locals: z.array(identifier).max(12).optional(), pause: z.boolean().optional(),
	condition: z.strictObject({
		local: identifier, op: z.enum(["eq", "ne", "gt", "ge", "lt", "le"]),
		value: z.union([z.number(), z.string().max(512), z.boolean(), z.null()]),
	}).optional(),
});
const schema = z.strictObject({
	action: z.enum(["start", "status", "read", "resume", "stop"]),
	pid: z.int().positive().max(2147483647).optional(),
	sessionId: z.uuid().optional(),
	breakpoints: z.array(pointSchema).max(8).optional(),
	exceptionType: z.string().max(256).regex(/^[A-Za-z_][\w.+`]*$/).optional(),
	includeCaught: z.boolean().optional(), durationMs: z.int().min(1000).max(120000).optional(),
	pauseMs: z.int().min(100).max(10000).optional(), stackDepth: z.int().min(1).max(16).optional(),
	waitForStop: z.boolean().optional(), offset: z.int().min(0).max(100).optional(),
	limit: z.int().min(1).max(20).optional(),
});
const inputSchema = z.toJSONSchema(schema);
export const DEBUG_SESSION_TOOL: Tool = {
	name: "unity_debug_session",
	description: "Trace C# source lines or exceptions in the selected Windows Unity Editor with Debug code optimization. start requires the connectedEditor.pid from unity_get_status and breakpoints or a loaded exceptionType. Each breakpoint accepts a project-relative .cs file, line, selected locals, optional scalar condition and pause. Use read, resume or stop with sessionId on the same server. Pauses expire after pauseMs (default 2000). Sessions detach after durationMs (default 30000) or 100 hits. For a one-shot CLI call use waitForStop on start.",
	inputSchema: { type: "object", properties: inputSchema.properties as Record<string, object>,
		required: ["action"], additionalProperties: false },
};

type Args = z.infer<typeof schema>;
type Bridge = Pick<UnityBridge, "send" | "connectedEditor">;
type State = "starting" | "running" | "paused" | "resuming" | "stopping" | "stopped" | "failed";
interface Session {
	id: string; project: string; pid: number; state: State; hits: Record<string, unknown>[];
	boundLocations?: number; error?: string; inspected?: number; stopReason?: string;
	child?: ChildProcessWithoutNullStreams; done: Promise<void>; finish: () => void;
	resumed?: () => void;
}
const sessions = new WeakMap<Bridge, Session>();
const activePids = new Set<number>();
function receipt(session: Session, includeHits: boolean, offset = 0, limit = 10) {
	return {
		sessionId: session.id, pid: session.pid, project: session.project, state: session.state,
		boundLocations: session.boundLocations, hitCount: session.hits.length, inspected: session.inspected,
		error: session.error, stopReason: session.stopReason,
		...(includeHits ? { offset, hits: session.hits.slice(offset, offset + limit),
			more: offset + limit < session.hits.length } : {}),
	};
}

export async function debugPoints(project: string, points: NonNullable<Args["breakpoints"]>) {
	const root = await fs.realpath(project);
	const seen = new Set<string>();
	return Promise.all(points.map(async point => {
		if (path.isAbsolute(point.file) || path.extname(point.file).toLowerCase() !== ".cs")
			throw new Error("Provide a project-relative .cs file for each breakpoint.");
		const file = await fs.realpath(path.resolve(root, point.file));
		const relative = path.relative(root, file);
		if (relative === ".." || relative.startsWith(".." + path.sep) || path.isAbsolute(relative) ||
			path.extname(file).toLowerCase() !== ".cs" || !(await fs.stat(file)).isFile())
			throw new Error("Each breakpoint must resolve to a C# source file in the selected project.");
		const key = relative.toLowerCase() + ":" + point.line;
		if (seen.has(key)) throw new Error("Each source location may appear once.");
		seen.add(key);
		if (point.condition && !["eq", "ne"].includes(point.condition.op) && typeof point.condition.value !== "number")
			throw new Error("Ordered conditions require a numeric value.");
		return { ...point, file: relative, locals: point.locals ?? [] };
	}));
}

// Query Windows for the process behind both sockets. Neither the project file nor the request
// supplies a path to an executable. Integer validation happens before insertion into the command.
async function targetProcess(pid: number, bridgePort: number, debugPort: number, signal?: AbortSignal) {
	if (![pid, bridgePort, debugPort].every(v => Number.isSafeInteger(v) && v > 0)) throw new Error("Invalid Editor identity.");
	const powershell = path.join(process.env.SystemRoot ?? "C:\\Windows", "System32/WindowsPowerShell/v1.0/powershell.exe");
	const script = [
		"$ErrorActionPreference='Stop'",
		"$p=Get-Process -Id " + pid,
		"if ($p.ProcessName -ne 'Unity') { throw 'The selected process is not Unity Editor.' }",
		"$connections=@(Get-NetTCPConnection -OwningProcess " + pid + ")",
		"foreach ($port in @(" + bridgePort + "," + debugPort + ")) { if (!($connections | Where-Object { $_.State -eq 'Listen' -and $_.LocalPort -eq $port -and $_.LocalAddress -in @('127.0.0.1','0.0.0.0','::') })) { throw 'The selected Editor does not own both listeners. Enable managed debugging and Debug code optimization.' } }",
		"if ($connections | Where-Object { $_.LocalPort -eq " + debugPort + " -and $_.State -eq 'Established' }) { throw 'Another debugger is attached.' }",
		"[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)",
		"@{exe=$p.MainModule.FileName;started=$p.StartTime.ToUniversalTime().Ticks.ToString()} | ConvertTo-Json -Compress",
	].join("; ");
	const { stdout } = await execute(powershell, ["-NoProfile", "-NonInteractive", "-Command", script],
		{ windowsHide: true, timeout: 15000, signal,
			// Start Windows PowerShell with its own networking modules even under a PowerShell 7 host.
			env: { ...process.env, PSModulePath: path.join(path.dirname(powershell), "Modules") } });
	const identity = JSON.parse(stdout);
	if (typeof identity.exe !== "string" || path.basename(identity.exe).toLowerCase() !== "unity.exe" ||
		typeof identity.started !== "string") throw new Error("Could not verify the Unity executable and process start time.");
	return { exe: String(identity.exe), started: String(identity.started) };
}

function command(session: Session, line: string) {
	if (session.child?.stdin.writable) session.child.stdin.write(line + "\n");
}

async function launch(session: Session, mono: string, helper: string, config: Record<string, unknown>, duration: number) {
	const child = spawn(mono, [helper], { cwd: path.dirname(helper), windowsHide: true, stdio: "pipe" });
	session.child = child;
	child.stdin.on("error", () => { /* close reports the exit and diagnostic */ });
	let stderr = "";
	child.stderr.setEncoding("utf8").on("data", data => { stderr = (stderr + data).slice(-2000); });
	const deadline = setTimeout(() => child.kill(), duration + 8000);
	const lines = createInterface({ input: child.stdout });
	await new Promise<void>((ready, reject) => {
		let started = false;
		const startup = setTimeout(() => {
			session.error = "Timed out attaching to the selected Editor debugger.";
			child.kill();
		}, 15000);
		lines.on("line", line => {
			try {
				const row = JSON.parse(line.trim());
				switch (row.kind) {
					case "ready":
						started = true;
						clearTimeout(startup);
						if (session.state !== "stopping") session.state = "running";
						session.boundLocations = row.boundLocations;
						ready();
						break;
					case "hit": if (session.hits.length < 100) session.hits.push(row); break;
					case "paused": if (session.state !== "stopping") session.state = "paused"; break;
					case "resumed":
						if (session.state !== "stopping") session.state = "running";
						session.resumed?.();
						session.resumed = undefined;
						break;
					case "stopped":
						session.inspected = row.inspected;
						session.stopReason = row.reason;
						break;
					case "error": session.error = row.message; break;
				}
			} catch { session.error = "Invalid debugger helper output."; child.kill(); }
		});
		child.on("error", error => { session.error = error.message; });
		child.on("close", code => {
			clearTimeout(deadline);
			clearTimeout(startup);
			if (code !== 0 || !started) session.error ??= stderr.trim() || "Debugger helper exited before a clean detach.";
			session.state = session.error ? "failed" : "stopped";
			session.child = undefined;
			session.resumed?.();
			session.resumed = undefined;
			session.finish();
			if (!started) reject(new Error(session.error));
		});
		child.stdin.write(JSON.stringify(config) + "\n");
	});
}

async function start(args: Args, project: string, bridge: Bridge, signal?: AbortSignal) {
	if (!args.pid || (!args.breakpoints?.length && !args.exceptionType))
		throw new Error("start requires the selected Editor pid and one or more breakpoints or an exceptionType.");
	if (process.platform !== "win32") throw new Error("This debugger currently supports Windows Unity Editors.");
	await bridge.send({ type: "ping" }, 5000, 5000, undefined, signal);
	const target = bridge.connectedEditor;
	if (!target?.projectConfirmedByWelcome || target.pid !== args.pid || !target.project ||
		path.relative(project, await fs.realpath(target.project)) !== "")
		throw new Error("The requested pid and project must match the connected Editor welcome.");
	const points = await debugPoints(project, args.breakpoints ?? []);
	const previous = sessions.get(bridge);
	if (activePids.has(args.pid) || (previous && !["stopped", "failed"].includes(previous.state)))
		throw new Error("An active debugger session already owns this Editor or bridge.");
	let finish!: () => void;
	const done = new Promise<void>(resolve => { finish = resolve; });
	const session: Session = { id: randomUUID(), pid: args.pid, project, state: "starting", hits: [], done, finish };
	activePids.add(session.pid);
	sessions.set(bridge, session);
	let directory: string | undefined;
	const cancel = () => { session.state = "stopping"; command(session, "stop"); };
	signal?.addEventListener("abort", cancel, { once: true });
	try {
		const port = 56000 + args.pid % 1000;
		const identity = await targetProcess(args.pid, target.port, port, signal);
		const monoBase = path.join(path.dirname(identity.exe), "Data/MonoBleedingEdge");
		const mono = path.join(monoBase, "bin/mono.exe");
		directory = await fs.mkdtemp(path.join(os.tmpdir(), "unity-mcp-debug-"));
		const helper = path.join(directory, "Session.exe");
		await execute(mono, [path.join(monoBase, "lib/mono/4.5/mcs.exe"), "-r:Mono.Debugger.Soft",
			"-r:System.Web.Extensions", "-out:" + helper, helperSource], { cwd: directory, windowsHide: true, signal, timeout: 20000 });
		const confirmed = await targetProcess(args.pid, target.port, port, signal);
		if (confirmed.started !== identity.started || confirmed.exe !== identity.exe || bridge.connectedEditor?.pid !== args.pid)
			throw new Error("The selected Editor changed during debugger setup.");
		signal?.throwIfAborted();
		if (session.state === "stopping") throw new Error("Session stopped before attach.");
		const duration = args.durationMs ?? 30000;
		await launch(session, mono, helper, { project, port, breakpoints: points, durationMs: duration,
			pauseMs: args.pauseMs ?? 2000, stackDepth: args.stackDepth ?? 8,
			exceptionType: args.exceptionType, includeCaught: args.includeCaught ?? false }, duration);
		if (args.waitForStop) await session.done;
		signal?.throwIfAborted();
		return receipt(session, args.waitForStop === true, args.offset, args.limit);
	} catch (error) {
		if (session.child) { cancel(); await session.done; }
		session.error = error instanceof Error ? error.message : String(error);
		session.state = "failed";
		finish();
		throw error;
	} finally {
		signal?.removeEventListener("abort", cancel);
		void session.done.then(async () => {
			activePids.delete(session.pid);
			if (directory) await fs.rm(directory, { recursive: true, force: true });
		}).catch(() => { /* temporary directory may remain if held by another process */ });
	}
}

export async function runDebugSession(input: Record<string, unknown>, projectPath: string, bridge: Bridge, signal?: AbortSignal) {
	const args = schema.parse(input);
	const project = await fs.realpath(projectPath);
	if (args.action === "start") return start(args, project, bridge, signal);
	const session = sessions.get(bridge);
	if (!session || path.relative(project, session.project) !== "") {
		if (args.action === "status" && !args.sessionId) return { state: "idle", project };
		throw new Error("No debugger session is available for this project on this MCP server.");
	}
	if ((args.action !== "status" || args.sessionId) && args.sessionId !== session.id)
		throw new Error("Use the sessionId from start or status for the selected project.");
	if (args.action === "stop" && !["stopped", "failed"].includes(session.state)) {
		session.state = "stopping";
		command(session, "stop");
		await session.done;
	}
	if (args.action === "resume") {
		if (session.state !== "paused") throw new Error("The session is not paused.");
		session.state = "resuming";
		const resumed = new Promise<void>(resolve => { session.resumed = resolve; });
		command(session, "resume");
		await resumed;
	}
	return receipt(session, args.action === "read", args.offset, args.limit);
}
