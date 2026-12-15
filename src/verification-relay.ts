import { execFile } from "node:child_process";
import { createHmac } from "node:crypto";
import * as fs from "node:fs";
import * as path from "node:path";
import * as tls from "node:tls";
import { promisify } from "node:util";
import { ExecutionReceipts } from "./execution-receipts.js";
import { ExecutionQueue, executeOperation, executionRequest } from "./execution-queue.js";
import { teamParams, TeamQueue } from "./team-relay.js";
import { isUnityToolDisabled } from "./disabled-tools.js";
import { readProjectPortFile, sameVerificationProject, UnityBridge, withRoutedTo } from "./unity-bridge.js";

type Session = NonNullable<ReturnType<UnityBridge["verificationSession"]>>;
type Probe = "status" | "state";
const cipher = "PSK-AES128-GCM-SHA256";
const transport = { minVersion: "TLSv1.2", maxVersion: "TLSv1.2", ciphers: cipher } as const;
const limit = 64 * 1024;
const timeout = 24_000;

/** Provisioned outside the project. A copied Windows credential stays bound to its user's DPAPI profile. */
export async function verificationKey(file = process.env.UNITY_MCP_VERIFICATION_KEY_FILE): Promise<Buffer | undefined> {
	if (!file || !path.isAbsolute(file)) return;
	try {
		const windows = process.platform === "win32";
		if (windows && !/^[a-z]:[\\/]/i.test(file)) return;
		if (!fs.lstatSync(file).isFile()) return;
		const fd = fs.openSync(file, windows ? "r" : fs.constants.O_RDONLY | fs.constants.O_NOFOLLOW | fs.constants.O_NONBLOCK);
		let bytes;
		try {
			const stat = fs.fstatSync(fd);
			if (!stat.isFile() || stat.size > 4096 || (!windows && (stat.uid !== process.getuid?.() || (stat.mode & 0o077) !== 0))) return;
			bytes = Buffer.alloc(4097);
			const count = fs.readSync(fd, bytes);
			if (count > 4096) return;
			bytes = bytes.subarray(0, count);
		} finally { fs.closeSync(fd); }
		if (windows) {
			const powershell = path.join(process.env.SystemRoot ?? "C:\\Windows", "System32/WindowsPowerShell/v1.0/powershell.exe");
			const script = "Add-Type -AssemblyName System.Security; [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Unprotect([Convert]::FromBase64String($env:UNITY_MCP_KEY_BLOB), $null, 'CurrentUser'))";
			const { stdout } = await promisify(execFile)(powershell, ["-NoProfile", "-NonInteractive", "-Command", script], {
				env: { ...process.env, UNITY_MCP_KEY_BLOB: bytes.toString("base64") }, windowsHide: true, timeout: 5000, maxBuffer: 4096,
			});
			bytes = Buffer.from(stdout.trim(), "base64");
		}
		return bytes.length === 32 ? bytes : undefined;
	} catch { return; }
}

function endpoint(key: Buffer, session: Session, channel: "verify" | "team" | "execution" = "verify") {
	const identity = JSON.stringify([channel === "execution" ? "unity-mcp-execution-v1" : channel === "team" ? "unity-mcp-team-v1" : "unity-mcp-verification-v1", session.token, session.file.pid, session.file.port, session.project]);
	const psk = createHmac("sha256", key).update(identity).digest();
	// No discovery record or credential on the wire. A port collision fails authentication.
	// Disjoint ranges let a verification-only host coexist with a team host.
	const n = createHmac("sha256", psk).update("port").digest().readUInt16BE();
	const port = channel === "execution" ? 8000 + n % 12000 : channel === "team" ? 20000 + n % 12000 : 32768 + n % 28000;
	return { psk, port, host: "127.0.0.1" };
}

export function verificationProbe(tool: string, params: Record<string, unknown>, project: string): Probe | undefined {
	const keys = Object.keys(params);
	if (tool === "unity_get_status" && (keys.length === 0 || (keys.length === 1 && typeof params.projectPath === "string" &&
		sameVerificationProject(params.projectPath, project)))) return "status";
	if (tool === "unity_manage_editor" && keys.length === 1 && params.action === "get_state") return "state";
}

/** One command, one answer, with both a size and an absolute elapsed-time bound. */
function readLine(socket: tls.TLSSocket, max: number): Promise<string> {
	return new Promise((resolve, reject) => {
		let size = 0;
		const chunks: Buffer[] = [];
		const fail = () => reject(new Error("Verification endpoint unavailable"));
		socket.once("close", fail);
		socket.once("error", fail);
		const data = (chunk: Buffer) => {
			size += chunk.length;
			if (size > max) { socket.destroy(); return; }
			chunks.push(chunk);
			const end = chunk.indexOf(10);
			if (end < 0) return;
			if (end !== chunk.length - 1) { socket.destroy(); return; }
			socket.off("data", data);
			resolve(Buffer.concat(chunks).toString("utf8").trimEnd());
		};
		socket.on("data", data);
	});
}

function sameSession(current: Session | undefined, previous: Session) {
	return current?.token === previous.token && current.file.pid === previous.file.pid && current.file.port === previous.file.port &&
		sameVerificationProject(current.project, previous.project);
}

export async function serveVerification(bridge: UnityBridge, disabled: ReadonlySet<string>, key = verificationKey(), team = process.env.UNITY_MCP_TEAM_RELAY === "1", execution = process.env.UNITY_MCP_EXECUTION_RELAY === "1", executionCredential = execution ? verificationKey(process.env.UNITY_MCP_EXECUTION_KEY_FILE ?? "") : undefined) {
	const credential = await key;
	const executionKey = execution ? await executionCredential : undefined;
	if (!credential && !executionKey) return;
	const servers = new Set<tls.Server>();
	const sockets = new Set<tls.TLSSocket>();
	let lifetime = new AbortController();
	const close = () => {
		lifetime.abort();
		for (const server of servers) server.close();
		servers.clear();
		for (const socket of sockets) socket.destroy();
	};
	const listen = () => {
		close();
		const project = bridge.connectedEditor?.project;
		const session = project && bridge.verificationSession("connected", project);
		if (!session) return;
		lifetime = new AbortController();
		if (credential) bind(session, project, "verify", credential);
		if (credential && team && !isUnityToolDisabled("team", disabled)) bind(session, project, "team", credential);
		if (executionKey && !credential?.equals(executionKey) && !isUnityToolDisabled("execution_queue", disabled))
			bind(session, project, "execution", executionKey);
	};
	const bind = (session: Session, project: string, channel: "verify" | "team" | "execution", secret: Buffer) => {
		const { psk, port, host } = endpoint(secret, session, channel);
		const generation = bridge.editorConnectionGeneration;
		const signal = lifetime.signal;
		const current = () => !signal.aborted && generation === bridge.editorConnectionGeneration && sameSession(bridge.verificationSession("connected", project), session);
		const call = async (tool: string, args: Record<string, unknown>) => {
			if (!current() || isUnityToolDisabled(tool, disabled)) throw new Error("Editor changed or tool disabled.");
			if (args.action === "run" || args.action === "build") {
				const metadata = await bridge.send({ type: "_get_tools_metadata" }, undefined, false, undefined, signal) as {
					tools?: Array<{ name: string; inputSchema?: { properties?: Record<string, unknown> } }>;
				};
				const properties = metadata?.tools?.find(item => item.name === tool)?.inputSchema?.properties ?? {};
				if (!Object.keys(args).every(k => Object.hasOwn(properties, k)))
					return { code: "UNSUPPORTED_EDITOR", error: "The Editor does not advertise all requested operation parameters." };
			}
			if (!current()) throw new Error("Editor changed.");
			const answer = await bridge.callTool(tool, args, { settleRetryMs: 0, dialogRetryMs: 0, signal });
			if (!current()) throw new Error("Editor session changed.");
			return answer;
		};
		const executions = new ExecutionQueue((op, actor, acknowledge) => executeOperation(op, actor, call, signal, acknowledge),
			disabled, channel === "execution" ? new ExecutionReceipts(secret, project) : undefined, call);
		const queue = new TeamQueue(async args => {
			if (generation !== bridge.editorConnectionGeneration || !sameSession(bridge.verificationSession("connected", project), session) ||
				isUnityToolDisabled("team", disabled)) throw new Error("Editor changed or team is disabled");
			const result = await bridge.callTool("team", args, { settleRetryMs: 0, dialogRetryMs: 0, signal: AbortSignal.timeout(timeout) });
			return withRoutedTo(result, bridge.routedTo);
		});
		const listener = tls.createServer({ ...transport, handshakeTimeout: 2500,
			pskCallback: (_socket, identity) => identity === "verify" ? psk : null }, socket => {
			sockets.add(socket);
			const deadline = setTimeout(() => socket.destroy(), timeout);
			const abort = new AbortController();
			socket.once("close", () => { abort.abort(); clearTimeout(deadline); sockets.delete(socket); });
			socket.on("error", () => socket.destroy());
			void (async () => {
				const probe = await readLine(socket, channel === "verify" ? 16 : 8192);
				if (!current()) return socket.destroy();
				let result;
				if (channel === "execution" && probe.startsWith("execution ")) {
					const args = executionRequest.parse(JSON.parse(probe.slice(10)));
					const receipt = args.action === "status" || args.action === "result" ? await executions.retrieve(args) : executions.handle(args);
					result = { ...receipt, routedTo: bridge.routedTo };
				} else if (channel === "team" && probe.startsWith("team ") && !isUnityToolDisabled("team", disabled)) {
					const args = JSON.parse(probe.slice(5));
					if (!teamParams(args)) return socket.destroy();
					result = await queue.submit(args, () => !abort.signal.aborted && current());
				} else if (channel === "verify" && probe === "state" && !isUnityToolDisabled("manage_editor", disabled)) {
					const state = await bridge.callTool("manage_editor", { action: "get_state" }, { settleRetryMs: 0, dialogRetryMs: 0, signal: abort.signal });
					result = withRoutedTo(state, bridge.routedTo);
				} else if (channel === "verify" && probe === "status" && !isUnityToolDisabled("get_status", disabled)) {
					const active = bridge.verificationSession("connected", project);
					if (!active) return socket.destroy();
					const { writtenAt, compilationFailed, sources, state } = active.file;
					result = { connectedEditor: bridge.connectedEditor, editorState: state, compilationFailed,
						sourceFresh: sources?.fresh, sourceCheckedAgeMs: sources?.checkedAgeMs, heartbeatWrittenAt: writtenAt };
				} else return socket.destroy();
				const line = JSON.stringify({ result }) + "\n";
				if (!current() || Buffer.byteLength(line) > limit) return socket.destroy();
				socket.end(line);
			})().catch(() => socket.destroy());
		});
		listener.maxConnections = channel === "verify" ? 4 : 16;
		listener.on("error", () => { /* An occupied endpoint stays with its listener. */ });
		listener.listen(port, host).unref();
		servers.add(listener);
	};
	bridge.on("connected", listen);
	bridge.on("disconnected", close);
	if (bridge.isConnected) listen();
	return () => { bridge.off("connected", listen); bridge.off("disconnected", close); close(); };
}

export async function requestVerification(bridge: UnityBridge, project: string, probe: Probe): Promise<unknown> {
	const session = bridge.verificationSession("at-capacity", project);
	if (!session) return;
	const key = await verificationKey();
	if (!key) return;
	const { psk, port, host } = endpoint(key, session);
	const socket = tls.connect({ ...transport, host, port, rejectUnauthorized: false, // PSK-only suite, no certificates.
		pskCallback: () => ({ identity: "verify", psk }) });
	const deadline = setTimeout(() => socket.destroy(), timeout);
	socket.once("secureConnect", () => socket.write(probe + "\n"));
	try {
		const line = await readLine(socket, limit);
		if (sameSession(bridge.verificationSession("at-capacity", project), session)) return JSON.parse(line).result;
	} catch { /* Preserve the original client-limit diagnostic on any failed verification. */ }
	finally { clearTimeout(deadline); socket.destroy(); }
}

function teamSession(project: string): Session | undefined {
	const file = readProjectPortFile(project);
	if (!file?.project || !file.token || !sameVerificationProject(file.project, project) ||
		typeof file.writtenAt !== "number" || !Number.isSafeInteger(file.writtenAt) ||
		file.writtenAt > Date.now() || Date.now() - file.writtenAt > 30_000) return;
	return { file, token: file.token, project: file.project };
}

/** Opt-in CLI transport. Never falls back to a direct connection, even if a response is lost. */
export async function requestTeam(project: string, args: Record<string, unknown>, key = verificationKey()): Promise<unknown> {
	return requestShared(project, args, "team", key);
}

export async function requestExecution(project: string, args: Record<string, unknown>, key = verificationKey(process.env.UNITY_MCP_EXECUTION_KEY_FILE ?? "")) {
	return requestShared(project, args, "execution", key);
}

async function requestShared(project: string, args: Record<string, unknown>, channel: "team" | "execution", key: Promise<Buffer | undefined>) {
	const line = channel + " " + JSON.stringify(args) + "\n";
	if (!(channel === "team" ? teamParams(args) : executionRequest.safeParse(args).success) || Buffer.byteLength(line) > 8192) throw new Error("Invalid or oversized shared request.");
	const credential = await key;
	const session = teamSession(project);
	if (!credential || !session) throw new Error("A live local Editor and verification credential are required.");
	const { psk, port, host } = endpoint(credential, session, channel);
	const socket = tls.connect({ ...transport, host, port, rejectUnauthorized: false,
		pskCallback: () => ({ identity: "verify", psk }) });
	const deadline = setTimeout(() => socket.destroy(), timeout);
	socket.once("secureConnect", () => {
		if (sameSession(teamSession(project), session)) socket.write(line);
		else socket.destroy();
	});
	try {
		const response = await readLine(socket, limit);
		if (sameSession(teamSession(project), session)) return JSON.parse(response).result;
	} finally { clearTimeout(deadline); socket.destroy(); }
	throw new Error("Editor changed during shared request.");
}
