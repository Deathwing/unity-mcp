// stdio-shutdown.ts — a stdio server exits once its client has closed stdin.
//
// That is how the MCP stdio transport shuts down: the client closes the
// server's stdin, then waits for it to exit (and signals it only if it does
// not). The SDK's StdioServerTransport never reacts to EOF, and the bridge's
// socket and reconnect timers keep the event loop alive, so a client that only
// closed stdin left an orphan that went on dialling (and nudging) Unity
// editors for good. Requests the client sent before closing still get their
// answers: the shutdown waits until each is answered (or canceled), at most
// STDIN_EOF_MAX_WAIT_MS.

import type { Readable } from "node:stream";
import type { Transport } from "@modelcontextprotocol/sdk/shared/transport.js";
import type { JSONRPCMessage } from "@modelcontextprotocol/sdk/types.js";

/** How long requests that were in flight at EOF may keep the process alive. */
export const STDIN_EOF_MAX_WAIT_MS = 60_000;

type Message = Record<string, unknown>;

/** The part of an MCP transport this needs (StdioServerTransport after Server.connect). */
export type ShutdownTransport = Pick<Transport, "onmessage" | "send">;

/**
 * Calls `shutdown` once `input` has ended and every request read before that
 * is answered (a response sent, or the client canceled it), or
 * `maxWaitMs` after the end at the latest. Call it after Server.connect: it
 * wraps the transport's onmessage and send to see requests and responses.
 */
export function shutdownWhenInputEnds(input: Readable, transport: ShutdownTransport, shutdown: () => void, maxWaitMs = STDIN_EOF_MAX_WAIT_MS): void {
	const open = new Set<string | number>();
	let ended = false;
	let done = false;
	let cap: ReturnType<typeof setTimeout> | null = null;
	const finish = () => {
		if (done) return;
		done = true;
		if (cap) clearTimeout(cap);
		shutdown();
	};
	const finishIfIdle = () => {
		if (ended && open.size === 0) finish();
	};

	const receive = transport.onmessage;
	transport.onmessage = <T extends JSONRPCMessage>(jsonrpc: T, extra?: Parameters<NonNullable<Transport["onmessage"]>>[1]) => {
		const message = jsonrpc as unknown as Message;
		if (typeof message.method === "string") {
			if ("id" in message && (typeof message.id === "string" || typeof message.id === "number")) open.add(message.id);
			// A canceled request gets no response.
			if (message.method === "notifications/cancelled") {
				const id = (message.params as Message | undefined)?.requestId;
				if (typeof id === "string" || typeof id === "number") open.delete(id);
			}
		}
		receive?.(jsonrpc, extra);
		finishIfIdle();
	};
	const send = transport.send.bind(transport);
	transport.send = async (jsonrpc, options) => {
		const message = jsonrpc as unknown as Message;
		try {
			await send(jsonrpc, options);
		} finally {
			// A response (result or error) to one of the client's requests.
			if (typeof message.method !== "string" && (typeof message.id === "string" || typeof message.id === "number")) {
				open.delete(message.id);
				finishIfIdle();
			}
		}
	};

	const onEnd = () => {
		if (ended) return;
		ended = true;
		cap = setTimeout(finish, maxWaitMs);
		cap.unref?.();
		finishIfIdle();
	};
	if (input.readableEnded) onEnd();
	else input.once("end", onEnd);
}
