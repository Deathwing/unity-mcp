/**
 * Shared Streamable HTTP endpoint for unity-mcp.
 *
 * stdio (the default) runs one server process — and one Unity bridge
 * connection — per MCP client. `--http` instead serves any number of clients
 * from ONE process at http://127.0.0.1:<port>/mcp: each client gets its own
 * MCP session (Mcp-Session-Id, its own SDK Server), all sessions share one
 * UnityBridge. See server-core.ts for what is global vs per session.
 *
 * Routes:
 *   POST   /mcp     JSON-RPC (an initialize without Mcp-Session-Id opens a session)
 *   GET    /mcp     the session's SSE stream (list_changed and other server→client traffic)
 *   DELETE /mcp     ends the session
 *   GET    /health  {name, version, unityConnected, sessions, …}
 *
 * Security (fail-closed):
 *   - binds 127.0.0.1 unless UNITY_MCP_HTTP_HOST says otherwise, and a
 *     non-loopback bind is REFUSED unless UNITY_MCP_HTTP_TOKEN is set;
 *   - with a token every request (health included) needs
 *     `Authorization: Bearer <token>`, compared in constant time;
 *   - after listen, the socket's actual address must be loopback unless a
 *     token is set (a "*.localhost" bind name can resolve anywhere);
 *   - DNS-rebinding / cross-site defence on every request: the Host header
 *     must name this server (loopback names by default) and a browser Origin,
 *     when present, must be listed in UNITY_MCP_HTTP_ALLOWED_ORIGINS — being
 *     loopback is not enough (any local dev server page is loopback). With a
 *     token, other origins pass the Origin check but still need the bearer.
 *     The SDK transport's own Host check is enabled on top as a second layer;
 *   - /health omits the project path unless a token is configured;
 *   - request bodies are capped, sessions are capped, idle sessions expire,
 *     and at the cap a session never used since its initialize (60 s grace)
 *     is evicted for the newcomer.
 */

import { createHash, randomUUID, timingSafeEqual } from "node:crypto";
import * as http from "node:http";
import * as net from "node:net";
import * as os from "node:os";
// Type-only: the transport (and @hono/node-server under it) is loaded by
// startHttpServer, so the stdio path never pulls in the HTTP stack.
import type { StreamableHTTPServerTransport } from "@modelcontextprotocol/sdk/server/streamableHttp.js";
import { isInitializeRequest } from "@modelcontextprotocol/sdk/types.js";
import type { McpSession, UnityMcpCore } from "./server-core.js";

export const DEFAULT_HTTP_PORT = 8765;
export const DEFAULT_HTTP_HOST = "127.0.0.1";
export const MCP_PATH = "/mcp";
export const HEALTH_PATH = "/health";
export const DEFAULT_MAX_BODY_BYTES = 4 * 1024 * 1024;
export const DEFAULT_IDLE_TIMEOUT_MS = 30 * 60 * 1000;
export const DEFAULT_MAX_SESSIONS = 16;
export const MIN_TOKEN_LENGTH = 16;

export interface HttpServerConfig {
	host: string;
	/** 0 = pick a free port (tests). */
	port: number;
	token?: string;
	/** Extra Host-header names (beyond loopback and the bind address). */
	allowedHosts: string[];
	/** Exact browser Origins allowed in (UNITY_MCP_HTTP_ALLOWED_ORIGINS); loopback origins are not implied. */
	allowedOrigins: string[];
	maxBodyBytes: number;
	/** A session with no open request/stream for this long is closed. 0 = never. */
	idleTimeoutMs: number;
	maxSessions: number;
}

export type HttpConfigResolution =
	| { enabled: false }
	| { enabled: true; config: HttpServerConfig }
	| { enabled: true; error: string };

function truthy(value: string | undefined): boolean {
	return value !== undefined && /^(1|true|yes|on)$/i.test(value.trim());
}

function parseList(value: string | undefined): string[] {
	return (value ?? "").split(",").map((s) => s.trim()).filter((s) => s.length > 0);
}

function parseIntSetting(name: string, raw: string | undefined, fallback: number, min: number): number | string {
	if (raw === undefined || raw.trim() === "") return fallback;
	const value = Number(raw.trim());
	if (!Number.isInteger(value) || value < min) return `${name} must be an integer >= ${min} (got '${raw}').`;
	return value;
}

/** 127.0.0.0/8, ::1, ::ffff:127.x and "localhost". */
export function isLoopbackHost(host: string): boolean {
	const h = host.trim().toLowerCase().replace(/^\[|\]$/g, "");
	if (h === "localhost" || h.endsWith(".localhost")) return true;
	if (h === "::1" || h === "0:0:0:0:0:0:0:1") return true;
	const v4 = h.startsWith("::ffff:") ? h.slice(7) : h;
	return net.isIPv4(v4) && v4.startsWith("127.");
}

/**
 * Decides whether and how to serve HTTP from argv + env. Pure (no I/O) so the
 * refusal rules are unit-testable.
 *
 *   --http                 enable on UNITY_MCP_HTTP_PORT (default 8765)
 *   --http 9000 / --http=9000
 *   UNITY_MCP_HTTP=1       enable without a flag
 */
export function resolveHttpConfig(argv: readonly string[], env: Record<string, string | undefined>): HttpConfigResolution {
	let enabled = truthy(env.UNITY_MCP_HTTP);
	let portArg: string | undefined;
	for (let i = 0; i < argv.length; i++) {
		const arg = argv[i];
		if (arg === "--http") {
			enabled = true;
			const next = argv[i + 1];
			if (next !== undefined && /^\d+$/.test(next)) {
				portArg = next;
				i++;
			}
		} else if (arg.startsWith("--http=")) {
			enabled = true;
			portArg = arg.slice("--http=".length);
		} else if (arg === "--stdio") {
			return { enabled: false };
		}
	}
	if (!enabled) return { enabled: false };

	const port = parseIntSetting("HTTP port", portArg ?? env.UNITY_MCP_HTTP_PORT, DEFAULT_HTTP_PORT, 0);
	if (typeof port === "string") return { enabled: true, error: port };
	if (port > 65535) return { enabled: true, error: `HTTP port must be <= 65535 (got ${port}).` };

	const host = (env.UNITY_MCP_HTTP_HOST ?? "").trim() || DEFAULT_HTTP_HOST;
	const token = (env.UNITY_MCP_HTTP_TOKEN ?? "").trim() || undefined;
	if (token !== undefined && token.length < MIN_TOKEN_LENGTH) {
		return { enabled: true, error: `UNITY_MCP_HTTP_TOKEN must be at least ${MIN_TOKEN_LENGTH} characters (use a random value, e.g. \`node -e "console.log(require('crypto').randomBytes(24).toString('hex'))"\`).` };
	}
	if (!isLoopbackHost(host) && token === undefined) {
		return {
			enabled: true,
			error: `Refusing to bind ${host}: a non-loopback HTTP endpoint lets anything that can reach this machine drive your Unity Editor. Set UNITY_MCP_HTTP_TOKEN (clients then send "Authorization: Bearer <token>") or bind 127.0.0.1.`,
		};
	}

	const maxBodyBytes = parseIntSetting("UNITY_MCP_HTTP_MAX_BODY_BYTES", env.UNITY_MCP_HTTP_MAX_BODY_BYTES, DEFAULT_MAX_BODY_BYTES, 1024);
	if (typeof maxBodyBytes === "string") return { enabled: true, error: maxBodyBytes };
	const idleTimeoutMs = parseIntSetting("UNITY_MCP_HTTP_IDLE_TIMEOUT_MS", env.UNITY_MCP_HTTP_IDLE_TIMEOUT_MS, DEFAULT_IDLE_TIMEOUT_MS, 0);
	if (typeof idleTimeoutMs === "string") return { enabled: true, error: idleTimeoutMs };
	const maxSessions = parseIntSetting("UNITY_MCP_HTTP_MAX_SESSIONS", env.UNITY_MCP_HTTP_MAX_SESSIONS, DEFAULT_MAX_SESSIONS, 1);
	if (typeof maxSessions === "string") return { enabled: true, error: maxSessions };

	return {
		enabled: true,
		config: {
			host,
			port,
			token,
			allowedHosts: parseList(env.UNITY_MCP_HTTP_ALLOWED_HOSTS),
			allowedOrigins: parseList(env.UNITY_MCP_HTTP_ALLOWED_ORIGINS),
			maxBodyBytes,
			idleTimeoutMs,
			maxSessions,
		},
	};
}

// ─── Header policy (pure) ─────────────────────────────────────

const LOOPBACK_NAMES = ["localhost", "127.0.0.1", "::1"];

function isWildcardHost(host: string): boolean {
	const h = host.replace(/^\[|\]$/g, "");
	return h === "0.0.0.0" || h === "::" || h === "0:0:0:0:0:0:0:0";
}

/** Hostnames (no port, lower case, IPv6 unbracketed) a Host header may name. */
export function allowedHostnames(config: Pick<HttpServerConfig, "host" | "allowedHosts">): Set<string> {
	const names = new Set<string>(LOOPBACK_NAMES);
	const bind = config.host.toLowerCase().replace(/^\[|\]$/g, "");
	if (isWildcardHost(bind)) {
		// Every address this machine answers on, plus its name.
		names.add(os.hostname().toLowerCase());
		for (const list of Object.values(os.networkInterfaces())) {
			for (const info of list ?? []) names.add(info.address.toLowerCase().replace(/%.*$/, ""));
		}
	} else {
		names.add(bind);
	}
	for (const extra of config.allowedHosts) names.add(extra.toLowerCase().replace(/^\[|\]$/g, ""));
	return names;
}

/** Splits a Host header into hostname + port ("[::1]:8765" → "::1", 8765). */
export function parseHostHeader(value: string): { hostname: string; port: number | null } | null {
	const v = value.trim().toLowerCase();
	if (v.length === 0) return null;
	const bracket = /^\[([^\]]+)\](?::(\d+))?$/.exec(v);
	if (bracket) return { hostname: bracket[1], port: bracket[2] ? Number(bracket[2]) : null };
	const parts = v.split(":");
	if (parts.length === 1) return { hostname: v, port: null };
	if (parts.length === 2 && /^\d+$/.test(parts[1])) return { hostname: parts[0], port: Number(parts[1]) };
	return null;
}

export function isHostHeaderAllowed(value: string | undefined, port: number, hostnames: ReadonlySet<string>): boolean {
	if (!value) return false;
	const parsed = parseHostHeader(value);
	if (!parsed) return false;
	if (parsed.port !== null ? parsed.port !== port : port !== 80) return false;
	return hostnames.has(parsed.hostname);
}

/**
 * No Origin (a non-browser client: every MCP host) is fine. A browser Origin
 * is refused unless it is listed in UNITY_MCP_HTTP_ALLOWED_ORIGINS — being
 * loopback is NOT enough: any page served from a local dev server (or XSS on
 * one) is a loopback origin and could otherwise drive unity_run_command. With
 * a token configured, an http(s) origin may get through the Origin check
 * (and its CORS preflight); the bearer check then gates every real request.
 */
export function isOriginAllowed(origin: string | undefined, extraOrigins: readonly string[], tokenConfigured = false): boolean {
	if (origin === undefined) return true;
	if (extraOrigins.includes(origin)) return true;
	if (!tokenConfigured) return false;
	try {
		const url = new URL(origin);
		return url.protocol === "http:" || url.protocol === "https:";
	} catch {
		return false; // includes the opaque "null" origin
	}
}

/** A literal IP in 127.0.0.0/8 or ::1 (incl. IPv4-mapped). Names do not count. */
export function isLoopbackAddress(address: string): boolean {
	const a = address.trim().toLowerCase().replace(/^\[|\]$/g, "");
	if (a === "::1" || a === "0:0:0:0:0:0:0:1") return true;
	const v4 = a.startsWith("::ffff:") ? a.slice(7) : a;
	return net.isIPv4(v4) && v4.startsWith("127.");
}

/**
 * Post-listen check: a bind name like "foo.localhost" passes isLoopbackHost
 * but resolves through DNS/hosts, which can point anywhere. What matters is
 * the address the socket actually got.
 */
export function boundAddressError(address: string, token: string | undefined): string | null {
	if (token !== undefined || isLoopbackAddress(address)) return null;
	return `Refusing to serve on ${address}: the bind name resolved to a non-loopback address. Set UNITY_MCP_HTTP_TOKEN or bind 127.0.0.1.`;
}

/** Constant-time bearer check: both sides hashed first so length differences leak nothing. */
export function bearerMatches(header: string | undefined, token: string): boolean {
	const match = /^Bearer\s+(.+)$/i.exec(header?.trim() ?? "");
	const presented = match ? match[1].trim() : "";
	const a = createHash("sha256").update(presented).digest();
	const b = createHash("sha256").update(token).digest();
	return timingSafeEqual(a, b) && presented.length > 0;
}

/** Host-header values (exact strings) for the SDK transport's own DNS-rebinding check. */
function sdkAllowedHosts(hostnames: ReadonlySet<string>, port: number): string[] {
	const out: string[] = [];
	for (const name of hostnames) {
		const host = net.isIPv6(name) ? `[${name}]` : name;
		out.push(`${host}:${port}`);
		if (port === 80) out.push(host);
	}
	return out;
}

// ─── Server ───────────────────────────────────────────────────

interface HttpSession {
	session: McpSession;
	transport: StreamableHTTPServerTransport;
	openRequests: number;
	lastActivity: number;
	/** The GET SSE stream was seen (roots are fetched over it). */
	sseOpened: boolean;
	createdAt: number;
	/** Any request carried this session's id after the initialize. */
	used: boolean;
}

/** A session that saw nothing after its initialize for this long may be evicted when the cap is hit. */
export const DEFAULT_NEVER_USED_GRACE_MS = 60_000;

export interface RunningHttpServer {
	readonly url: string;
	readonly port: number;
	readonly host: string;
	sessionCount(): number;
	/** Expire idle sessions now (also runs on a timer). */
	sweepIdleSessions(now?: number): number;
	close(): Promise<void>;
}

export interface StartHttpServerOptions {
	log?: (msg: string) => void;
	/** Sweep interval override (tests). */
	sweepIntervalMs?: number;
	/** Never-used session grace override (tests). */
	neverUsedGraceMs?: number;
}

class HttpError extends Error {
	constructor(readonly status: number, message: string, readonly rpcCode = -32000) {
		super(message);
	}
}

function sendJson(res: http.ServerResponse, status: number, body: unknown, headers: Record<string, string> = {}): void {
	if (res.headersSent) {
		res.end();
		return;
	}
	const text = JSON.stringify(body);
	res.writeHead(status, { "content-type": "application/json", "content-length": Buffer.byteLength(text), ...headers });
	res.end(text);
}

function sendRpcError(res: http.ServerResponse, status: number, code: number, message: string, headers: Record<string, string> = {}): void {
	sendJson(res, status, { jsonrpc: "2.0", error: { code, message }, id: null }, headers);
}

function readBody(req: http.IncomingMessage, limit: number): Promise<Buffer> {
	return new Promise((resolve, reject) => {
		const declared = Number(req.headers["content-length"]);
		if (Number.isFinite(declared) && declared > limit) {
			reject(new HttpError(413, `Request body exceeds ${limit} bytes (UNITY_MCP_HTTP_MAX_BODY_BYTES).`));
			req.resume();
			return;
		}
		const chunks: Buffer[] = [];
		let size = 0;
		let failed = false;
		req.on("data", (chunk: Buffer) => {
			if (failed) return;
			size += chunk.length;
			if (size > limit) {
				failed = true;
				reject(new HttpError(413, `Request body exceeds ${limit} bytes (UNITY_MCP_HTTP_MAX_BODY_BYTES).`));
				req.resume();
				return;
			}
			chunks.push(chunk);
		});
		req.on("end", () => {
			if (!failed) resolve(Buffer.concat(chunks));
		});
		req.on("error", (err) => {
			if (!failed) reject(err);
		});
	});
}

export async function startHttpServer(
	core: UnityMcpCore,
	config: HttpServerConfig,
	options: StartHttpServerOptions = {},
): Promise<RunningHttpServer> {
	const log = options.log ?? ((msg: string) => process.stderr.write(`[unity-mcp] ${msg}\n`));
	// resolveHttpConfig already refuses this; repeat it for direct callers.
	if (!isLoopbackHost(config.host) && config.token === undefined) {
		throw new Error(`Refusing to bind ${config.host} without UNITY_MCP_HTTP_TOKEN.`);
	}
	const { StreamableHTTPServerTransport: Transport } = await import("@modelcontextprotocol/sdk/server/streamableHttp.js");
	const sessions = new Map<string, HttpSession>();
	const neverUsedGraceMs = options.neverUsedGraceMs ?? DEFAULT_NEVER_USED_GRACE_MS;
	let pendingInits = 0;
	let hostnames = allowedHostnames(config);
	let boundPort = config.port;
	const startedAt = Date.now();

	const corsHeaders = (origin: string | undefined): Record<string, string> =>
		origin === undefined
			? {}
			: {
					"access-control-allow-origin": origin,
					"access-control-allow-methods": "GET, POST, DELETE, OPTIONS",
					"access-control-allow-headers": "content-type, accept, authorization, mcp-session-id, mcp-protocol-version, last-event-id",
					"access-control-expose-headers": "mcp-session-id, mcp-protocol-version",
					"access-control-max-age": "600",
					vary: "Origin",
				};

	function touch(entry: HttpSession, res: http.ServerResponse): void {
		entry.openRequests++;
		entry.lastActivity = Date.now();
		res.once("close", () => {
			entry.openRequests = Math.max(0, entry.openRequests - 1);
			entry.lastActivity = Date.now();
		});
	}

	/**
	 * At the cap, drop the oldest session that never sent anything after its
	 * initialize (past a grace period). Without this, bare initialize POSTs —
	 * no token needed on loopback — would lock real clients out until the
	 * idle timeout (30 min).
	 */
	function evictOneNeverUsedSession(now = Date.now()): boolean {
		let oldest: [string, HttpSession] | undefined;
		for (const pair of sessions) {
			const entry = pair[1];
			if (entry.used || entry.openRequests > 0 || now - entry.createdAt < neverUsedGraceMs) continue;
			if (!oldest || entry.createdAt < oldest[1].createdAt) oldest = pair;
		}
		if (!oldest) return false;
		const [id, entry] = oldest;
		log(`HTTP session ${id} never used since initialize ${Math.round((now - entry.createdAt) / 1000)}s ago — evicting it for a new client (session cap ${config.maxSessions}).`);
		sessions.delete(id);
		void entry.session.close();
		return true;
	}

	async function openSession(req: http.IncomingMessage, res: http.ServerResponse, body: unknown): Promise<void> {
		if (sessions.size + pendingInits >= config.maxSessions && !evictOneNeverUsedSession()) {
			throw new HttpError(503, `Too many MCP sessions (${config.maxSessions}, UNITY_MCP_HTTP_MAX_SESSIONS). Close an idle client or raise the cap.`);
		}
		pendingInits++;
		const id = randomUUID();
		let entry: HttpSession | undefined;
		const transport: StreamableHTTPServerTransport = new Transport({
			sessionIdGenerator: () => id,
			enableDnsRebindingProtection: true,
			allowedHosts: sdkAllowedHosts(hostnames, boundPort),
			onsessioninitialized: () => {
				if (entry) sessions.set(id, entry);
			},
		});
		const session = core.createSession({
			id,
			rootsOnInitialize: false,
			onClosed: () => {
				if (sessions.get(id)?.session === session) {
					sessions.delete(id);
					log(`HTTP session closed: ${id} (${sessions.size} open)`);
				}
			},
		});
		entry = { session, transport, openRequests: 0, lastActivity: Date.now(), sseOpened: false, createdAt: Date.now(), used: false };
		try {
			await session.server.connect(transport);
			touch(entry, res);
			await transport.handleRequest(req, res, body);
		} finally {
			pendingInits--;
		}
		if (transport.sessionId === undefined || !sessions.has(id)) {
			// The initialize was rejected (bad protocol version, malformed params…).
			await session.close();
		} else {
			log(`HTTP session opened: ${id} (${sessions.size} open)`);
		}
	}

	async function handleMcp(req: http.IncomingMessage, res: http.ServerResponse): Promise<void> {
		const method = req.method ?? "GET";
		const sessionHeader = req.headers["mcp-session-id"];
		const sessionId = Array.isArray(sessionHeader) ? sessionHeader[0] : sessionHeader;

		let body: unknown;
		if (method === "POST") {
			const raw = await readBody(req, config.maxBodyBytes);
			try {
				body = JSON.parse(raw.toString("utf8"));
			} catch {
				throw new HttpError(400, "Parse error: invalid JSON body", -32700);
			}
		} else if (method !== "GET" && method !== "DELETE") {
			res.setHeader("allow", "GET, POST, DELETE, OPTIONS");
			throw new HttpError(405, `Method ${method} not allowed on ${MCP_PATH}`);
		}

		if (sessionId !== undefined) {
			const entry = sessions.get(sessionId);
			if (!entry) {
				// Per spec: 404 tells the client to start a new session.
				throw new HttpError(404, "Session not found (expired or closed) — re-initialize.", -32001);
			}
			entry.used = true;
			touch(entry, res);
			if (method === "GET" && !entry.sseOpened) {
				entry.sseOpened = true;
				// Server→client requests need this stream; give the transport a tick
				// to register it, then ask for the workspace roots.
				setTimeout(() => {
					if (!entry.session.rootsFetched) void entry.session.refreshRoots("initialize");
				}, 50).unref();
			}
			await entry.transport.handleRequest(req, res, body);
			return;
		}

		const isInit = method === "POST" && (Array.isArray(body) ? body.some((m) => isInitializeRequest(m)) : isInitializeRequest(body));
		if (!isInit) {
			throw new HttpError(400, "Bad Request: no Mcp-Session-Id header; the first request must be initialize.");
		}
		await openSession(req, res, body);
	}

	function handleHealth(res: http.ServerResponse, headers: Record<string, string>): void {
		sendJson(res, 200, {
			name: "unity-mcp",
			version: core.version,
			transport: "streamable-http",
			unityConnected: core.bridge.isConnected,
			unityPort: core.bridge.connectedPort,
			// Without a token /health is unauthenticated: anything local could
			// read it, so the project path (user name, folder layout) stays out.
			...(config.token !== undefined && { unityProject: core.bridge.projectFromWelcome ?? core.bridge.scopeProject ?? null }),
			sessions: sessions.size,
			maxSessions: config.maxSessions,
			uptimeSeconds: Math.round((Date.now() - startedAt) / 1000),
		}, { "cache-control": "no-store", ...headers });
	}

	async function onRequest(req: http.IncomingMessage, res: http.ServerResponse): Promise<void> {
		const originHeader = req.headers.origin;
		const origin = Array.isArray(originHeader) ? originHeader[0] : originHeader;
		try {
			if (!isHostHeaderAllowed(req.headers.host, boundPort, hostnames)) {
				throw new HttpError(403, `Invalid Host header: ${req.headers.host ?? "(none)"}`);
			}
			if (!isOriginAllowed(origin, config.allowedOrigins, config.token !== undefined)) {
				throw new HttpError(403, `Invalid Origin header: ${origin} — browser requests are refused unless the origin is listed in UNITY_MCP_HTTP_ALLOWED_ORIGINS (or UNITY_MCP_HTTP_TOKEN is set and sent).`);
			}
			const cors = corsHeaders(origin);
			for (const [key, value] of Object.entries(cors)) res.setHeader(key, value);

			// Preflight carries no credentials by design; it reveals nothing.
			if (req.method === "OPTIONS") {
				res.writeHead(204);
				res.end();
				return;
			}
			if (config.token !== undefined && !bearerMatches(req.headers.authorization, config.token)) {
				throw new HttpError(401, "Unauthorized: send Authorization: Bearer <UNITY_MCP_HTTP_TOKEN>.");
			}

			const pathname = new URL(req.url ?? "/", "http://localhost").pathname.replace(/\/+$/, "") || "/";
			if (pathname === HEALTH_PATH && req.method === "GET") {
				handleHealth(res, {});
				return;
			}
			if (pathname === MCP_PATH) {
				await handleMcp(req, res);
				return;
			}
			throw new HttpError(404, `Not found. The MCP endpoint is ${MCP_PATH}; health is ${HEALTH_PATH}.`);
		} catch (err) {
			if (err instanceof HttpError) {
				const extra: Record<string, string> = err.status === 401 ? { "www-authenticate": 'Bearer realm="unity-mcp"' } : {};
				if (err.status === 503) extra["retry-after"] = "30";
				sendRpcError(res, err.status, err.rpcCode, err.message, extra);
				return;
			}
			log(`HTTP request failed: ${err instanceof Error ? err.stack ?? err.message : String(err)}`);
			sendRpcError(res, 500, -32603, "Internal server error");
		}
	}

	const httpServer = http.createServer((req, res) => {
		void onRequest(req, res);
	});
	// SSE streams are long-lived; Node's default 5-minute request timeout would cut them.
	httpServer.requestTimeout = 0;
	httpServer.headersTimeout = 30_000;

	await new Promise<void>((resolve, reject) => {
		const onError = (err: Error) => reject(err);
		httpServer.once("error", onError);
		httpServer.listen(config.port, config.host, () => {
			httpServer.off("error", onError);
			resolve();
		});
	});
	const address = httpServer.address();
	boundPort = typeof address === "object" && address ? address.port : config.port;
	hostnames = allowedHostnames(config);
	const bindError = typeof address === "object" && address ? boundAddressError(address.address, config.token) : null;
	if (bindError) {
		await new Promise<void>((resolve) => httpServer.close(() => resolve()));
		throw new Error(bindError);
	}

	function sweepIdleSessions(now = Date.now()): number {
		if (config.idleTimeoutMs <= 0) return 0;
		let closed = 0;
		for (const [id, entry] of sessions) {
			if (entry.openRequests > 0) continue;
			if (now - entry.lastActivity < config.idleTimeoutMs) continue;
			log(`HTTP session ${id} idle for ${Math.round((now - entry.lastActivity) / 1000)}s — closing it.`);
			sessions.delete(id);
			void entry.session.close();
			closed++;
		}
		return closed;
	}

	const sweepEvery = options.sweepIntervalMs ?? (config.idleTimeoutMs > 0 ? Math.max(1_000, Math.min(60_000, Math.floor(config.idleTimeoutMs / 4))) : 0);
	const sweeper = sweepEvery > 0 ? setInterval(() => sweepIdleSessions(), sweepEvery) : null;
	sweeper?.unref();

	const displayHost = net.isIPv6(config.host) ? `[${config.host}]` : config.host;
	const urlHost = isWildcardHost(config.host) ? "127.0.0.1" : displayHost;
	const url = `http://${urlHost}:${boundPort}${MCP_PATH}`;

	return {
		url,
		port: boundPort,
		host: config.host,
		sessionCount: () => sessions.size,
		sweepIdleSessions,
		async close() {
			if (sweeper) clearInterval(sweeper);
			const all = [...sessions.values()];
			sessions.clear();
			await Promise.all(all.map((entry) => entry.session.close()));
			await new Promise<void>((resolve) => {
				httpServer.close(() => resolve());
				httpServer.closeAllConnections();
			});
		},
	};
}

/** Startup banner: where the endpoint is and how to point clients at it (stderr). */
export function describeHttpEndpoint(url: string, config: HttpServerConfig): string[] {
	const auth = config.token !== undefined;
	const headers = auth ? `, "headers": { "Authorization": "Bearer <UNITY_MCP_HTTP_TOKEN>" }` : "";
	return [
		`Streamable HTTP endpoint: ${url} (health: ${url.replace(/\/mcp$/, HEALTH_PATH)})`,
		`Bind ${config.host}${isLoopbackHost(config.host) ? " (loopback only)" : " (NETWORK-REACHABLE, bearer token required)"}; ` +
			`max ${config.maxSessions} sessions, idle timeout ${config.idleTimeoutMs > 0 ? `${Math.round(config.idleTimeoutMs / 1000)}s` : "off"}, body limit ${config.maxBodyBytes} bytes.`,
		config.allowedOrigins.length > 0
			? `Browser requests (with an Origin header) are accepted only from UNITY_MCP_HTTP_ALLOWED_ORIGINS: ${config.allowedOrigins.join(", ")}${auth ? ", or with the bearer token" : ""}.`
			: `Browser requests (with an Origin header) are refused${auth ? " unless they send the bearer token" : ""}; list trusted web origins in UNITY_MCP_HTTP_ALLOWED_ORIGINS (comma-separated, exact, e.g. http://localhost:6274). MCP clients send no Origin and are unaffected.`,
		"Point MCP clients at it — one shared Unity bridge for all of them:",
		`  Claude Code:  claude mcp add --transport http unity-mcp ${url}${auth ? ' --header "Authorization: Bearer <token>"' : ""}`,
		`  VS Code (.vscode/mcp.json):  { "servers": { "unity-mcp": { "type": "http", "url": "${url}"${headers} } } }`,
		`  Cursor (.cursor/mcp.json):   { "mcpServers": { "unity-mcp": { "url": "${url}"${headers} } } }`,
		`  Windsurf (mcp_config.json):  { "mcpServers": { "unity-mcp": { "serverUrl": "${url}"${headers} } } }`,
		`  Codex (.codex/config.toml):  [mcp_servers.unity-mcp]`,
		`                               url = "${url}"`,
		...(auth ? [`                               bearer_token_env_var = "UNITY_MCP_HTTP_TOKEN"`] : []),
	];
}
