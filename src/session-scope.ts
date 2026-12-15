/**
 * Which MCP session the code running right now is serving.
 *
 * stdio mode has exactly one session per process, so module-level state was
 * enough. The shared HTTP endpoint serves several clients from one process
 * and one Unity bridge, and a few things a tool does depend on WHO asked:
 * host detection (unity_install_package configures the editor the caller is
 * sitting in) and the advertised tool set (unity_manage_tools changes only
 * the caller's list). Every MCP request handler runs inside its session's
 * scope (server-core.ts), so code deep inside a local tool can read it without
 * threading a session parameter through every signature.
 *
 * Outside any request — the out-of-band CLI, tests, timers — there is no
 * scope and callers fall back to their process-wide defaults.
 */

import { AsyncLocalStorage } from "node:async_hooks";

export interface SessionScope {
	/** Transport-level session id ("stdio" for the stdio transport). */
	readonly sessionId: string;
	/** clientInfo.name from this session's initialize handshake, once known. */
	readonly clientName: string | undefined;
	/** This session's tool-profile controls (unity_manage_tools, unity_get_status). */
	readonly toolSurface?: {
		manage: (args: Record<string, unknown>) => Promise<unknown>;
		describe: () => unknown;
	};
}

const storage = new AsyncLocalStorage<SessionScope>();

/** Runs `fn` (and everything it awaits) as `scope`. */
export function runInSessionScope<T>(scope: SessionScope, fn: () => T): T {
	return storage.run(scope, fn);
}

/** The session the current async context serves, or undefined outside a request. */
export function currentSessionScope(): SessionScope | undefined {
	return storage.getStore();
}
