/**
 * os.userInfo() fallback for the tsx processes unity-mcp's launchers start.
 *
 * On Windows tsx names its folder %TEMP%/tsx-<user> from os.userInfo().username
 * as its modules load (dist/temporary-directory-*; process.geteuid() elsewhere):
 * in tsx's CLI, in the node process it starts and in that process's loader
 * thread. In a restricted Windows process sandbox the user-account lookup
 * behind os.userInfo() can fail — "uv_os_get_passwd returned ENOMEM" in
 * Codex's — and all of them die before unity-mcp runs a line.
 *
 * bin/launch.cjs and bin/cli.cjs preload this file through NODE_OPTIONS
 * (withFallbackPreload) only after their own os.userInfo() failed, so every
 * one of those processes and threads gets it. It answers os.userInfo() ONLY
 * when the real lookup fails (Node's SystemError), from what the logon put in
 * the environment:
 * USERNAME (USER, LOGNAME off Windows) and USERPROFILE (HOME) — the account
 * name and profile folder the real lookup returns, so tsx's folder and pipe
 * are the ones it would have used. With no user name there it rethrows the
 * real error. While os.userInfo() works it changes nothing.
 *
 * It installs itself only where HOST_NODE_OPTIONS_ENV is set too (the
 * launchers set both); required anywhere else (startup-diagnostics.cjs, tests)
 * it only exports its helpers. src/server.ts and src/cli.ts put NODE_OPTIONS
 * back from HOST_NODE_OPTIONS_ENV before anything else runs, so the processes
 * they start (the Unity editor, PowerShell, git, npm) never get this preload.
 *
 * Dependency-free CommonJS, like launch.cjs: no `??`, `?.` or "node:" prefix.
 */
"use strict";

const os = require("os");

/** The host's own NODE_OPTIONS as JSON (null: it had none), set beside the preload. */
const HOST_NODE_OPTIONS_ENV = "UNITY_MCP_HOST_NODE_OPTIONS";

/** Marks the installed wrapper, so a second load never wraps it again. */
const INSTALLED = "__unityMcpUserInfoFallback";

/**
 * The user name the environment gives, and the variable it came from; null
 * when none is set. A value no account name can have (a path separator, a
 * control character) is no name: it would put tsx's folder elsewhere.
 */
function fallbackUserName(env, platform) {
	const names = (platform || process.platform) === "win32" ? ["USERNAME", "USER"] : ["USER", "LOGNAME"];
	for (const from of names) {
		const value = env[from];
		// eslint-disable-next-line no-control-regex
		if (typeof value === "string" && value.trim() !== "" && !/[\\/\u0000-\u001f]/.test(value)) return { name: value, from };
	}
	return null;
}

/** What os.userInfo(options) answers, built from the environment; null without a user name. */
function fallbackUserInfo(env, platform, options) {
	const p = platform || process.platform;
	const user = fallbackUserName(env, p);
	if (!user) return null;
	const win = p === "win32";
	// Shaped like Node's own answer: a null-prototype object; on Windows uid and gid -1 and no shell.
	const info = Object.assign(Object.create(null), {
		uid: win ? -1 : process.getuid(),
		gid: win ? -1 : process.getgid(),
		username: user.name,
		homedir: (win ? env.USERPROFILE || env.HOME : env.HOME) || "",
		shell: win ? null : env.SHELL || null,
	});
	if (options && options.encoding === "buffer") {
		info.username = Buffer.from(info.username);
		info.homedir = Buffer.from(info.homedir);
		if (info.shell !== null) info.shell = Buffer.from(info.shell);
	}
	return info;
}

/**
 * Wraps os.userInfo (or target.userInfo): the real call first, the
 * environment's answer only when the lookup itself fails — Node's SystemError
 * (ERR_SYSTEM_ERROR, "uv_os_get_passwd returned …"); an argument error and
 * anything else is rethrown as is. Returns false when already done.
 */
function installUserInfoFallback(target) {
	const osModule = target || os;
	const real = osModule.userInfo;
	if (typeof real !== "function" || real[INSTALLED]) return false;
	const userInfo = function userInfo(options) {
		try {
			return real.apply(this, arguments);
		} catch (err) {
			if (!err || err.code !== "ERR_SYSTEM_ERROR") throw err;
			const info = fallbackUserInfo(process.env, process.platform, options);
			if (!info) throw err;
			return info;
		}
	};
	userInfo[INSTALLED] = true;
	osModule.userInfo = userInfo;
	if (!target) {
		// `import { userInfo } from "node:os"` sees it too (tsx uses the default export).
		try {
			require("module").syncBuiltinESMExports();
		} catch (e) {
			// Node without it: default imports still see the wrapper
		}
	}
	return true;
}

/**
 * The environment for a child that runs with this fallback: NODE_OPTIONS with
 * `--require <this file>` appended (quoted and escaped the way Node parses
 * NODE_OPTIONS), and the host's own NODE_OPTIONS to put back.
 */
function withFallbackPreload(env) {
	const host = env.NODE_OPTIONS;
	const preload = `--require ${JSON.stringify(__filename)}`;
	const extra = {
		NODE_OPTIONS: typeof host === "string" && host.trim() !== "" ? `${host} ${preload}` : preload,
	};
	extra[HOST_NODE_OPTIONS_ENV] = JSON.stringify(typeof host === "string" ? host : null);
	return Object.assign({}, env, extra);
}

if (process.env[HOST_NODE_OPTIONS_ENV] !== undefined) installUserInfoFallback();

module.exports = {
	HOST_NODE_OPTIONS_ENV,
	fallbackUserInfo,
	fallbackUserName,
	installUserInfoFallback,
	withFallbackPreload,
};
