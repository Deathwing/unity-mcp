/**
 * Startup diagnostics for unity-mcp: what the server needs before it can
 * answer its first JSON-RPC request, a preflight that checks each of those
 * requirements, and a classifier that turns a failed start into ONE bounded,
 * redacted line plus a per-class exit code.
 *
 * Dependency-free CommonJS, like launch.cjs: it must run before `npm install`
 * and on any Node.js old enough to need a refusal, so no `??`, `?.` or other
 * syntax newer than Node 12 either, and core modules are required without the
 * "node:" prefix (Node 14.18 / 16 and newer only).
 *
 * Used by bin/launch.cjs (`--preflight`, and the line it writes when the server
 * process dies before its first JSON-RPC response), by bin/cli.cjs (the same
 * line when the out-of-band CLI dies before src/cli.ts runs) and by
 * src/server.ts (its top-level error handler, for clients that start tsx +
 * src/server.ts directly: there only failures after tsx has loaded server.ts
 * are classified — steps 2-5 below fail inside tsx with a plain exit 1; only
 * the launchers classify them).
 *
 * The startup path, and what each step needs from a sandbox:
 *   1. node                 runs bin/launch.cjs, or tsx's dist/cli.mjs directly;
 *                           for every file it loads it first reads the attributes
 *                           of each folder above it (its real path), unless
 *                           started with --preserve-symlinks --preserve-symlinks-main
 *   2-4. every tsx module   on Windows names %TEMP%/tsx-<user> from os.userInfo()
 *                           as it loads: the user-account lookup (uv_os_get_passwd)
 *                           a restricted sandbox may refuse. The launchers then
 *                           preload bin/userinfo-fallback.cjs (USERNAME instead).
 *   2. tsx dist/cli.mjs     mkdir %TEMP%/tsx-<user>, then listens on a named pipe
 *                           \\?\pipe\%TEMP%\tsx-<user>\<pid>.pipe (a unix socket
 *                           in that folder off Windows) for its signal relay
 *   3. tsx spawns node      --require preflight.cjs --import loader.mjs src/server.ts
 *   4. tsx loader           mkdir + readdir %TEMP%/tsx-<user> (its transform cache;
 *                           failed cache writes are ignored)
 *   5. esbuild              on every cache miss tsx starts the native binary
 *                           node_modules/@esbuild/<platform>-<arch>/esbuild(.exe)
 *                           (ESBUILD_BINARY_PATH overrides it); a warm cache
 *                           needs no esbuild at all
 *   6. src/server.ts        reads the package's src and node_modules; the stdio
 *                           transport is up before any network access
 *   After startup (not needed to answer initialize): %TEMP%/unity-mcp*.port
 *   files for editor discovery, loopback TCP to the editor and to players.
 */
"use strict";

const childProcess = require("child_process");
const fs = require("fs");
const net = require("net");
const os = require("os");
const path = require("path");
const { StringDecoder } = require("string_decoder");
const { pathToFileURL } = require("url");
// Without HOST_NODE_OPTIONS_ENV set (never in a launcher) this only exports its helpers.
const userInfoFallback = require("./userinfo-fallback.cjs");

const DEFAULT_PACKAGE_ROOT = path.resolve(__dirname, "..");

/** Matches package.json "engines": the SDK's HTTP stack (@hono/node-server 2.x) needs Node 20. */
const MIN_NODE_MAJOR = 20;

/** Prefix of the one line a failed start writes; clients can grep for it. */
const STARTUP_FAILURE_PREFIX = "[unity-mcp] startup failed before RPC:";

/** The stderr line server.ts logs once it serves; marks readiness when stdout is not ours (--http). */
const READY_MARKER = "[unity-mcp] MCP server started";

/** Set by launch.cjs for its server child, so server.ts leaves the line to the launcher. */
const LAUNCHER_ENV = "UNITY_MCP_LAUNCHER_PID";

/**
 * tsx's loader alone, without tsx's CLI: no IPC pipe, no second node process.
 * The loader is a file:/// URL because Node's --import refuses a bare absolute
 * Windows path (ERR_UNSUPPORTED_ESM_URL_SCHEME, "c:" is no scheme).
 */
const TSX_LOADER = "node --import file:///<pkg>/node_modules/tsx/dist/loader.mjs";

/**
 * What tsx runs: the MCP server (bin/launch.cjs, the default) or the
 * out-of-band CLI (bin/cli.cjs). A hint's way around tsx's CLI runs the same
 * entry: the server's form would leave a CLI caller with a stdio server
 * waiting for JSON-RPC instead of its command. launcher is how a hint names
 * the launcher to start again, preflight how it names that launcher's preflight.
 */
const ENTRIES = {
	server: { owner: "The server's", run: "start the server", command: `${TSX_LOADER} <pkg>/src/server.ts`, launcher: "<pkg>/bin/launch.cjs", preflight: "<pkg>/bin/launch.cjs --preflight" },
	cli: { owner: "The CLI's", run: "run src/cli.ts", command: `${TSX_LOADER} <pkg>/src/cli.ts <args>`, launcher: "<pkg>/bin/cli.cjs <args>", preflight: "<pkg>/bin/cli.cjs --preflight" },
};

/**
 * The node flags that make Node use a path as given instead of looking up its
 * real path, which reads every folder above it. --preserve-symlinks-main
 * covers the file on the command line, --preserve-symlinks the files it loads.
 */
const PRESERVE_SYMLINK_FLAGS = ["--preserve-symlinks", "--preserve-symlinks-main"];

/**
 * The preserve-symlinks flags this process was started with (process.execArgv),
 * in PRESERVE_SYMLINK_FLAGS' order. The launchers pass them on to tsx's process
 * and, through tsx, to the node process it starts. Flags from NODE_OPTIONS or
 * NODE_PRESERVE_SYMLINKS are not in execArgv: those reach every child anyway.
 */
function preservedSymlinkFlags(execArgv) {
	const given = execArgv || [];
	return PRESERVE_SYMLINK_FLAGS.filter((flag) => given.indexOf(flag) >= 0);
}

/** Whether a flag is active through execArgv, NODE_OPTIONS or (--preserve-symlinks only) NODE_PRESERVE_SYMLINKS. */
function preserveFlagActive(flag, execArgv, env) {
	if ((execArgv || []).indexOf(flag) >= 0) return true;
	const options = env && typeof env.NODE_OPTIONS === "string" ? env.NODE_OPTIONS : "";
	if (new RegExp(`(^|\\s)${escapeRegExp(flag)}(?=\\s|$)`).test(options)) return true;
	return flag === "--preserve-symlinks" && !!env && /^1/.test(String(env.NODE_PRESERVE_SYMLINKS || ""));
}

/**
 * Where os.userInfo() is refused, tsx's loader dies in it too (it names its
 * folder as it loads), so it is no way around tsx's CLI: the launchers get
 * tsx going with bin/userinfo-fallback.cjs, a plain `node --import` does not.
 */
const NO_LOADER_ROUTE = "Not through tsx's loader alone: it needs the Windows user-account lookup this process may not make.";

/**
 * The hints that name what was started, for an entry and whether this
 * process's user-account lookup is refused: the classes whose way out is
 * starting without tsx's CLI, the launcher command for a denied folder, and
 * the preflight that names an unknown crash's cause.
 */
const ROUTE_HINTS = {
	"server-crash": (entry) => `Run \`node ${entry.preflight}\`; if every check passes, report the error above.`,
	// Never "point TEMP elsewhere": the editor's and players' port files and handshake tokens are in
	// THEIR temp folder, so a server or CLI with another TEMP starts but finds no editor or player.
	"temp-not-writable": (entry, refused) =>
		`Allow writes to %TEMP%/tsx-<user> (tsx's IPC folder and cache)${refused ? `. ${NO_LOADER_ROUTE}` : `, or start with TSX_DISABLE_CACHE=1 and ${entry.command}.`} Keep TEMP the editor's: its port files and token are there.`,
	"ipc-pipe-denied": (entry, refused) =>
		`tsx's CLI must create the named pipe \\\\?\\pipe\\%TEMP%\\tsx-<user>\\<pid>.pipe; allow it${refused ? `. ${NO_LOADER_ROUTE}` : `, or ${entry.run} without tsx's CLI: ${entry.command}.`}`,
	"node-spawn-denied": (entry, refused) =>
		`${entry.owner} node process could not be started (the launcher's child, or tsx's CLI's): allow child processes${refused ? `. ${NO_LOADER_ROUTE}` : `, or ${entry.run} without tsx's CLI: ${entry.command}.`}`,
	// The bin/cli.cjs and bin/launch.cjs guards repeat this text: they report a failure to load this module.
	// Within the 260 characters a hint may take: a wrapper that builds its own node command line sets NODE_OPTIONS.
	"package-path-denied": (entry) =>
		`Node must read every folder on the path to <pkg>, and this process may not read one: start with node --preserve-symlinks --preserve-symlinks-main ${entry.launcher} (or both flags in NODE_OPTIONS for that process only), or allow reading those folders.`,
};

/**
 * Failure classes and their exit codes. Exit 2 stays "invalid --http
 * settings"; codes 80-90 are not used by Node.js itself (1 and 3-14 are).
 * The hints are the server's; startupHint() gives the CLI's and those for a
 * process whose user-account lookup is refused.
 */
const STARTUP_CLASSES = {
	"server-crash": {
		exit: 80,
		hint: ROUTE_HINTS["server-crash"](ENTRIES.server, false),
	},
	"node-too-old": {
		exit: 81,
		hint: "Install Node.js 20 or newer (a current LTS) and restart the MCP client.",
	},
	"dependencies-missing": {
		exit: 82,
		hint: "Install the dependencies in the package folder: npm install --include=dev (outside the sandbox if it has no network).",
	},
	"package-unreadable": {
		exit: 83,
		hint: "The process cannot read the package folder: grant it read access to <pkg> (src and node_modules) or reinstall the package.",
	},
	"esbuild-missing": {
		exit: 84,
		hint: "esbuild's native binary for this platform is missing or wrong: npm ci --include=dev in <pkg>.",
	},
	"esbuild-spawn-denied": {
		exit: 85,
		hint: "Allow this process to execute <pkg>/node_modules/@esbuild/<platform>-<arch>/esbuild (tsx compiles TypeScript with it on every cache miss).",
	},
	"temp-not-writable": {
		exit: 86,
		hint: ROUTE_HINTS["temp-not-writable"](ENTRIES.server, false),
	},
	"ipc-pipe-denied": {
		exit: 87,
		hint: ROUTE_HINTS["ipc-pipe-denied"](ENTRIES.server, false),
	},
	"node-spawn-denied": {
		exit: 88,
		hint: ROUTE_HINTS["node-spawn-denied"](ENTRIES.server, false),
	},
	"user-info-unavailable": {
		exit: 89,
		// Never "edit tsx" or "change the user profile": the lookup is the process's scope, not a broken install.
		hint: "tsx names %TEMP%/tsx-<user> with os.userInfo(), the Windows user-account lookup this process may not make: request a process scope that allows it, or start via <pkg>/bin/launch.cjs or <pkg>/bin/cli.cjs with USERNAME set; they answer it from there.",
	},
	"package-path-denied": {
		exit: 90,
		// A folder above the package (the user profile folder, say) whose attributes this process may not read.
		hint: ROUTE_HINTS["package-path-denied"](ENTRIES.server, false),
	},
};

/**
 * A class's hint (unredacted) for what was started and where. options:
 * { entry?: "server" (default) | "cli", userInfoRefused?: boolean (this
 * process's os.userInfo() fails where tsx needs it) }.
 */
function startupHint(className, options) {
	const o = options || {};
	const route = ROUTE_HINTS[className];
	if (!route) return STARTUP_CLASSES[className].hint;
	return route(ENTRIES[o.entry] || ENTRIES.server, o.userInfoRefused === true);
}

/** Class name for an exit code 80-90, or null. */
function classForExit(code) {
	for (const name of Object.keys(STARTUP_CLASSES)) {
		if (STARTUP_CLASSES[name].exit === code) return name;
	}
	return null;
}

/** A human-readable refusal for an unsupported Node.js, or null. */
function nodeVersionProblem(version) {
	const major = Number(String(version).replace(/^v/, "").split(".")[0]);
	if (Number.isInteger(major) && major >= MIN_NODE_MAJOR) return null;
	return `unity-mcp needs Node.js ${MIN_NODE_MAJOR} or newer; this is ${version}. Install a current LTS from https://nodejs.org and restart your MCP client.`;
}

// ─── Redaction ────────────────────────────────────────────────

const MAX_DETAIL = 240;
const MAX_LINE = 720;
const SECRET_ENV = /TOKEN|SECRET|PASSWORD|PASSWD|API_?KEY|AUTH/i;

function escapeRegExp(text) {
	return text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function pathVariants(p) {
	if (!p) return [];
	const variants = [p, p.replace(/\\/g, "/"), p.replace(/\//g, "\\")];
	try {
		const href = pathToFileURL(p).href;
		variants.push(href, decodeURI(href));
	} catch (e) {
		// not a path a URL can express
	}
	return variants;
}

function tryRealpath(p) {
	try {
		return fs.realpathSync(p);
	} catch (e) {
		return null;
	}
}

/**
 * Paths and secrets this process knows about, longest needle first so the
 * package root wins over the home folder that contains it.
 */
function redactionContext(options) {
	const o = options || {};
	const env = o.env || process.env;
	const platform = o.platform || process.platform;
	const packageRoot = o.packageRoot || DEFAULT_PACKAGE_ROOT;
	const tmpDir = o.tmpDir || os.tmpdir();
	let homeDir = o.homeDir;
	if (homeDir === undefined) {
		try {
			homeDir = os.homedir();
		} catch (e) {
			homeDir = "";
		}
	}
	const pairs = [];
	const add = (p, label) => {
		for (const variant of pathVariants(p)) {
			if (variant && variant.length > 2) pairs.push([variant, label]);
		}
	};
	add(packageRoot, "<pkg>");
	const realRoot = tryRealpath(packageRoot);
	if (realRoot && realRoot !== packageRoot) add(realRoot, "<pkg>");
	add(tmpDir, "%TEMP%");
	add(homeDir, "~");
	const secrets = [];
	for (const name of Object.keys(env)) {
		const value = env[name];
		if (SECRET_ENV.test(name) && typeof value === "string" && value.length >= 6) secrets.push(value);
	}
	pairs.sort((a, b) => b[0].length - a[0].length);
	// The names tsx can give its folder on Windows (tsx-<account name>), longest first: a Windows
	// account name may hold a space, a ")" or a "`", which no pattern can tell from the text after it.
	const userNames = [];
	if (platform === "win32") {
		for (const from of ["USERNAME", "USER"]) {
			const value = env[from];
			if (typeof value === "string" && value.trim() !== "" && userNames.indexOf(value) < 0) userNames.push(value);
		}
		userNames.sort((a, b) => b.length - a.length);
	}
	return { pairs, secrets, userNames, caseInsensitive: platform === "win32" };
}

/** Shortens known paths, removes secrets, folds whitespace and bounds the length. */
function redact(text, options, maxLength) {
	const ctx = options && options.pairs ? options : redactionContext(options);
	let out = String(text === undefined || text === null ? "" : text);
	for (const secret of ctx.secrets) out = out.split(secret).join("<redacted>");
	for (const pair of ctx.pairs) {
		out = out.replace(new RegExp(escapeRegExp(pair[0]), ctx.caseInsensitive ? "gi" : "g"), pair[1]);
	}
	// tsx names its folder after the account (tsx-<user name> on Windows, tsx-<euid> elsewhere):
	// keep the folder's shape, never the name. The account's own name first, whole; then any other
	// name, where a quote followed by more of the name (O'Brien) is part of it.
	for (const name of ctx.userNames || []) {
		const after = "(?=[\\\\/'\"`|;,)\\]}\\s]|$)";
		out = out.replace(new RegExp(`([\\\\/])tsx-${escapeRegExp(name)}${after}`, ctx.caseInsensitive ? "gim" : "gm"), "$1tsx-<user>");
	}
	out = out.replace(/([\\/])tsx-(?:[^\\/\s"'`|;,)]|'(?=[^\\/\s"'`|;,)\]}]))+/g, "$1tsx-<user>");
	out = out
		.replace(/\bBearer\s+[A-Za-z0-9._~+/=-]+/gi, "Bearer <redacted>")
		.replace(/("?(?:token|secret|password|authorization)"?\s*[:=]\s*)("[^"]*"|'[^']*'|[^\s,;}]+)/gi, "$1<redacted>")
		.replace(/\b[A-Fa-f0-9]{32,}\b/g, "<redacted>")
		.replace(/\b(?=[A-Za-z0-9_-]*\d)(?=[A-Za-z0-9_-]*[A-Za-z])[A-Za-z0-9_-]{40,}\b/g, "<redacted>")
		// eslint-disable-next-line no-control-regex
		.replace(/[\u0000-\u001f\u007f]+/g, " ")
		.replace(/\s+/g, " ")
		.trim();
	const limit = maxLength || MAX_DETAIL;
	return out.length > limit ? `${out.slice(0, limit - 1)}…` : out;
}

// ─── Classification ───────────────────────────────────────────

const PERMISSION_CODES = /\b(EPERM|EACCES)\b/;
const SPAWN_FAILURE = /\bspawn(?:Sync)?\b[^\n]*?\b(EPERM|EACCES|EFTYPE|ENOEXEC|UNKNOWN|EINVAL|E2BIG|ENOMEM|EAGAIN)\b/;

function errorText(error) {
	if (error === undefined || error === null) return "";
	if (typeof error !== "object") return String(error);
	const parts = [];
	if (typeof error.stack === "string") parts.push(error.stack);
	else if (typeof error.message === "string") parts.push(`${error.name || "Error"}: ${error.message}`);
	else parts.push(String(error));
	const props = [];
	for (const key of ["code", "syscall", "path"]) {
		if (typeof error[key] === "string" || typeof error[key] === "number") props.push(`${key}: '${error[key]}'`);
	}
	if (props.length) parts.push(`{ ${props.join(", ")} }`);
	return parts.join("\n");
}

/** An errno (EADDRINUSE, E2BIG), a Node error code (ERR_*) or MODULE_NOT_FOUND; never esbuild's "ERROR:" marker or a path segment like E2E. */
const ERROR_CODE = /\b(E(?!RROR\b)[A-Z]{2,}|E2BIG|ERR_[A-Z0-9_]+|MODULE_NOT_FOUND)\b/;

function firstCode(text) {
	const m = ERROR_CODE.exec(text);
	return m ? m[1] : "-";
}

/**
 * The code of the error the detail names: from that line, else from a
 * `code: '…'` property (Node's error dump), so an earlier log line with
 * another errno (a refused editor connect) never stands in for it.
 */
function errorCode(text) {
	const own = firstCode(errorLine(text));
	if (own !== "-") return own;
	const prop = /\bcode: '([A-Z][A-Z0-9_]*)'/.exec(text);
	return prop && ERROR_CODE.test(prop[1]) ? prop[1] : "-";
}

/**
 * A TCP listen the server could not make (the --http port): taken by another
 * process (EADDRINUSE) or not allowed (EACCES: on Windows often an excluded
 * port range). Not a named pipe: that is tsx's IPC (ipc-pipe-denied).
 */
const PORT_UNAVAILABLE = /\blisten (EADDRINUSE|EACCES)\b[^\n]*?(?:\d{1,3}(?:\.\d{1,3}){3}|\[[0-9A-Fa-f:.]+\]|localhost|::):\d+/;
const PORT_UNAVAILABLE_HINT =
	"The HTTP port is in use (EADDRINUSE: another --http unity-mcp server, or another program) or not allowed (EACCES; Windows: `netsh interface ipv4 show excludedportrange protocol=tcp`): " +
	"pass another port (--http <port>, UNITY_MCP_HTTP_PORT) or stop what holds it. Not a unity-mcp bug.";

function startsWithPath(candidate, root, caseInsensitive) {
	if (!candidate || !root) return false;
	const norm = (p) => {
		const s = p.replace(/^\\\\\?\\/, "").replace(/\\/g, "/").replace(/\/+$/, "");
		return caseInsensitive ? s.toLowerCase() : s;
	};
	const c = norm(candidate);
	const r = norm(root);
	return c === r || c.startsWith(`${r}/`);
}

/**
 * Whether a permission error at `failedAt` is Node's real-path lookup of the package refused on its
 * way there: `failedAt` is the package folder or a folder above it as written, or the lookup of the
 * package folder itself is refused at that same folder. Past a link (a symbolic link or a junction)
 * above the denied folder, Node names that folder under the link's target, so only the second form
 * matches. A folder inside the package is never on that way. realpathSync replaces fs.realpathSync
 * (the JS one, which Node's module loaders use) in tests.
 */
function onPackagePath(failedAt, packageRoot, caseInsensitive, realpathSync) {
	if (!failedAt || !packageRoot) return false;
	if (startsWithPath(packageRoot, failedAt, caseInsensitive)) return true;
	if (startsWithPath(failedAt, packageRoot, caseInsensitive)) return false;
	try {
		(realpathSync || fs.realpathSync)(packageRoot);
		return false;
	} catch (err) {
		const at = err && typeof err.path === "string" ? err.path : "";
		return PERMISSION_CODES.test(errnoOf(err)) && startsWithPath(at, failedAt, caseInsensitive) && startsWithPath(failedAt, at, caseInsensitive);
	}
}

/** The line that names the error, for the detail field. */
function errorLine(text) {
	const lines = String(text)
		.split(/\r?\n/)
		.map((l) => l.trim())
		.filter((l) => l !== "");
	const isFrame = (l) => /^at\s/.test(l) || /^Node\.js v\d/.test(l) || /^\^+$/.test(l) || /^node:internal/.test(l);
	for (let i = 0; i < lines.length; i++) {
		const l = lines[i];
		if (l.indexOf(STARTUP_FAILURE_PREFIX) >= 0) continue;
		const fatal = /Fatal error:\s*(.*)$/.exec(l);
		if (fatal) return fatal[1];
		if (/^(\w*Error|Error \[[A-Za-z_]+\])\b[^:]*:/.test(l)) {
			if (/:\s*$/.test(l) && i + 1 < lines.length && !isFrame(lines[i + 1])) return `${l} ${lines[i + 1]}`;
			return l;
		}
	}
	const rest = lines.filter((l) => !isFrame(l) && !/^\{|^\}|^[a-zA-Z]+: /.test(l));
	return rest.length ? rest[rest.length - 1] : "";
}

/**
 * Classifies a server process that stopped before its first JSON-RPC response.
 *
 * input: { stderr?: string, error?: unknown, exitCode?: number, nodeVersion?: string,
 *          packageRoot?, tmpDir?, homeDir?, env?, platform?,
 *          entry?: "server" | "cli", userInfoRefused?: boolean (see startupHint),
 *          realpathSync? (replaces fs.realpathSync in tests, see onPackagePath) }
 * returns { class, code, exit, detail, hint } with detail and hint redacted.
 */
function classifyStartupFailure(input) {
	const o = input || {};
	const ctx = redactionContext(o);
	const platform = o.platform || process.platform;
	const caseInsensitive = platform === "win32";
	const packageRoot = o.packageRoot || DEFAULT_PACKAGE_ROOT;
	const tmpDir = o.tmpDir || os.tmpdir();
	// Past a link above the package, Node names files and folders inside it under the link's target too:
	// a path is the package's own when it is inside the package as written or as its real path.
	let realRoot;
	const inPackage = (p, sub) => {
		if (startsWithPath(p, sub ? path.join(packageRoot, sub) : packageRoot, caseInsensitive)) return true;
		if (realRoot === undefined) {
			try {
				realRoot = (o.realpathSync || fs.realpathSync)(packageRoot);
			} catch (e) {
				realRoot = "";
			}
		}
		return Boolean(realRoot) && startsWithPath(p, sub ? path.join(realRoot, sub) : realRoot, caseInsensitive);
	};
	const text = [o.error !== undefined ? errorText(o.error) : "", o.stderr || ""].filter(Boolean).join("\n");
	const verdict = (cls, code, hint) => ({
		class: cls,
		code: code || "-",
		exit: STARTUP_CLASSES[cls].exit,
		detail: redact(errorLine(text), ctx) || redact(text, ctx) || "no error output",
		hint: redact(hint || startupHint(cls, o), ctx, 300),
	});
	// A server crash that is really a busy or forbidden --http port: say so instead of "report the error".
	const crash = () => {
		const port = PORT_UNAVAILABLE.exec(errorLine(text));
		return port ? verdict("server-crash", port[1], PORT_UNAVAILABLE_HINT) : verdict("server-crash", errorCode(text));
	};

	const fromExit = typeof o.exitCode === "number" ? classForExit(o.exitCode) : null;
	if (fromExit === "server-crash") return crash();
	if (fromExit) return verdict(fromExit, errorCode(text));

	if (nodeVersionProblem(o.nodeVersion || process.version) || /needs Node\.js \d+ or newer/.test(text)) {
		return verdict("node-too-old", "-");
	}

	// tsx naming %TEMP%/tsx-<user> as its modules load: os.userInfo(), the user-account lookup, refused
	// (Codex's restricted Windows sandbox: "uv_os_get_passwd returned ENOMEM"). The code is libuv's.
	// Node's frame alone is not enough: an argument error thrown in os.userInfo() is a crash, not a scope.
	const userInfo = /\buv_os_get_passwd returned (E[A-Z0-9]+)\b/.exec(text);
	if (userInfo || (/\bERR_SYSTEM_ERROR\b/.test(text) && /\bat Object\.userInfo \(node:os:/.test(text))) {
		return verdict("user-info-unavailable", userInfo ? userInfo[1] : errorCode(text));
	}

	// tsx's CLI: the IPC server on a named pipe / unix socket in %TEMP%/tsx-<user>.
	const pipe = /\blisten (E[A-Z]+)\b[^\n]*(?:\\pipe\\|tsx-[^\s'"]*\.pipe)/.exec(text);
	if (pipe) return verdict("ipc-pipe-denied", pipe[1]);

	// A filesystem error on the temp folder: tsx's IPC folder (CLI) or cache (loader). Node does not
	// escape a quote in the path (C:\Users\O'Brien), so a quote ends it only before the end of the
	// line, a space or a closing ] " , ; ) }.
	const fsError = /\b(E[A-Z]+): [^,\n]*, (mkdir|open|scandir|mkdtemp|rmdir|unlink|rm|lstat|stat|access|realpath|read|write)\b(?: '((?:[^'\r\n]|'(?=[^\s'\]",;)}]))*)')?/g;
	const fsHits = [];
	let hit;
	while ((hit = fsError.exec(text))) fsHits.push({ code: hit[1], syscall: hit[2], path: hit[3] || "" });
	// A folder on the path to the package, or the package folder itself, that this process may not
	// lstat: Node looks up the real path of every file it loads, folder by folder from the drive root,
	// unless started with --preserve-symlinks and --preserve-symlinks-main. Past a link above that
	// folder Node names it under the link's target, which onPackagePath() checks by looking the
	// package folder up the same way. Checked before the temp folder: a package under %TEMP% has
	// that folder under %TEMP% too.
	for (const h of fsHits) {
		if (PERMISSION_CODES.test(h.code) && /^(lstat|stat|realpath)$/.test(h.syscall) && onPackagePath(h.path, packageRoot, caseInsensitive, o.realpathSync)) {
			return verdict("package-path-denied", h.code);
		}
	}
	const tsxTempCode = /\bat (?:async )?(?:createIpcServer|new FileCache)\b/.test(text) || /\bcreateIpcServer\b/.test(text);
	for (const h of fsHits) {
		// A package that itself lives under %TEMP% (a scratch or install-style copy) is the package, not tsx's folder.
		if (inPackage(h.path)) continue;
		if (startsWithPath(h.path, tmpDir, caseInsensitive) || /[\\/]tsx-[^\\/']+/.test(h.path) || tsxTempCode) {
			return verdict("temp-not-writable", h.code);
		}
	}

	// esbuild: binary missing or for another platform, or not allowed to run.
	if (
		/could not be found, and is needed by esbuild|installed esbuild for another platform|Host version "[^"]*" does not match binary version|Ignoring bad configuration: ESBUILD_BINARY_PATH/.test(text) ||
		/\bspawn(?:Sync)?\b[^\n]*esbuild[^\n]*\bENOENT\b/.test(text)
	) {
		return verdict("esbuild-missing", /\bspawn\b[^\n]*\bENOENT\b/.test(text) ? "ENOENT" : "-");
	}
	const spawnHit = SPAWN_FAILURE.exec(text);
	const esbuildContext = /esbuild|TransformError|The service was stopped/.test(text);
	if (spawnHit && esbuildContext) return verdict("esbuild-spawn-denied", spawnHit[1]);
	if (/The service was stopped|The service is no longer running/.test(text)) return verdict("esbuild-spawn-denied", firstCode(text));

	// tsx's CLI starting its node child (an EPERM thrown at spawn names no path).
	if (spawnHit && (/\bspawn(?:Sync)?\b[^\n]*\bnode(?:\.exe)?\b/i.test(text) || /tsx[\\/]dist[\\/]cli\.[cm]?js/.test(text))) {
		return verdict("node-spawn-denied", spawnHit[1]);
	}

	// Modules that are not there: a dependency, or the package's own src. A quote in the path as in fsError.
	const missing = /Cannot find (?:package|module) '((?:[^'\r\n]|'(?=[^\s'\]",;)}]))+)'/.exec(text);
	if (missing || /\bERR_MODULE_NOT_FOUND\b|\bMODULE_NOT_FOUND\b/.test(text)) {
		const target = missing ? missing[1].replace(/^file:\/\/\/?/, "") : "";
		const own = inPackage(target, "src");
		const code = /\bERR_MODULE_NOT_FOUND\b/.test(text) ? "ERR_MODULE_NOT_FOUND" : "MODULE_NOT_FOUND";
		return verdict(own ? "package-unreadable" : "dependencies-missing", code);
	}

	// Permission errors reading the package.
	for (const h of fsHits) {
		if (PERMISSION_CODES.test(h.code) && (!h.path || inPackage(h.path))) {
			return verdict("package-unreadable", h.code);
		}
	}

	return crash();
}

/**
 * The one line for a failed start. traffic: { transmitted, requests?, toolCalls? };
 * transmitted=false means no JSON-RPC request reached the server process.
 */
function formatStartupFailureLine(verdict, traffic) {
	const t = traffic || {};
	const fields = [
		`class=${verdict.class}`,
		`code=${String(verdict.code || "-").replace(/\s+/g, "")}`,
		`exit=${verdict.exit}`,
		`transmitted=${t.transmitted === true}`,
	];
	if (typeof t.requests === "number") fields.push(`requests=${t.requests}`);
	if (typeof t.toolCalls === "number") fields.push(`toolCalls=${t.toolCalls}`);
	const quote = (s) => `"${String(s).replace(/"/g, "'")}"`;
	fields.push(`detail=${quote(verdict.detail)}`, `hint=${quote(verdict.hint)}`);
	const line = `${STARTUP_FAILURE_PREFIX} ${fields.join(" ")}`;
	return line.length > MAX_LINE ? `${line.slice(0, MAX_LINE - 2)}…"` : line;
}

// ─── Watching a starting server ───────────────────────────────

const MAX_TAIL = 16 * 1024;
const MAX_PENDING_LINE = 1024 * 1024;

/**
 * Follows a server child's stdio until it is ready (first stdout byte, or the
 * READY_MARKER on stderr with readyOnStderr). Until then it counts the JSON-RPC
 * requests forwarded to it and keeps a bounded stderr tail; afterwards it does
 * nothing, so a running server pays nothing for it.
 */
class StartupWatch {
	constructor(options) {
		const o = options || {};
		this.ready = false;
		this.requests = 0;
		this.toolCalls = 0;
		this.readyOnStderr = o.readyOnStderr === true;
		this.tail = "";
		this.pending = "";
		this.skippingLongLine = false;
		this.decoder = new StringDecoder("utf8");
	}

	get transmitted() {
		return this.requests > 0;
	}

	markReady() {
		this.ready = true;
		this.tail = "";
		this.pending = "";
	}

	noteStdout(chunk) {
		if (!this.ready && chunk && chunk.length > 0) this.markReady();
	}

	noteStderr(chunk) {
		if (this.ready) return;
		this.tail = (this.tail + String(chunk)).slice(-MAX_TAIL);
		if (this.readyOnStderr && this.tail.indexOf(READY_MARKER) >= 0) this.markReady();
	}

	noteStdin(chunk) {
		if (this.ready) return;
		let text = this.pending + this.decoder.write(chunk);
		let nl;
		while ((nl = text.indexOf("\n")) >= 0) {
			const line = text.slice(0, nl);
			text = text.slice(nl + 1);
			if (this.skippingLongLine) {
				// Too long to parse: count it as a request, and as a possible tool
				// call — "nothing was transmitted" must never be claimed wrongly.
				this.skippingLongLine = false;
				this.requests++;
				this.toolCalls++;
			} else {
				this.countLine(line);
			}
		}
		if (text.length > MAX_PENDING_LINE) {
			this.skippingLongLine = true;
			text = "";
		}
		this.pending = text;
	}

	countLine(line) {
		const trimmed = line.trim();
		if (trimmed === "") return;
		let message;
		try {
			message = JSON.parse(trimmed);
		} catch (e) {
			return;
		}
		for (const m of Array.isArray(message) ? message : [message]) {
			if (m && typeof m === "object" && typeof m.method === "string" && m.id !== undefined && m.id !== null) {
				this.requests++;
				if (m.method === "tools/call") this.toolCalls++;
			}
		}
	}
}

// ─── Preflight ────────────────────────────────────────────────

/** esbuild's own lookup: ESBUILD_BINARY_PATH, else @esbuild/<platform>-<arch>. */
function esbuildBinaryPath(options) {
	const o = options || {};
	const env = o.env || process.env;
	if (env.ESBUILD_BINARY_PATH) return env.ESBUILD_BINARY_PATH;
	const platform = o.platform || process.platform;
	const arch = o.arch || process.arch;
	const root = o.packageRoot || DEFAULT_PACKAGE_ROOT;
	return path.join(root, "node_modules", "@esbuild", `${platform}-${arch}`, platform === "win32" ? "esbuild.exe" : path.join("bin", "esbuild"));
}

// ─── The user-account lookup tsx needs ────────────────────────

/** process.geteuid, or options.geteuid when given (null: a platform without it). */
function geteuidOf(options) {
	const o = options || {};
	return "geteuid" in o ? o.geteuid : process.geteuid;
}

/** tsx names its folder with os.userInfo() only where process.geteuid is missing: Windows. */
function tsxNeedsUserInfo(options) {
	return !geteuidOf(options);
}

/**
 * Calls os.userInfo() (options.userInfo in tests) once in this process: one
 * synchronous libuv call, no child process. Returns { ok: true, username } or
 * { ok: false, code, syscall, message }; the username only ever names tsx's
 * folder here and never goes into a report or a line.
 */
function probeUserInfo(options) {
	const o = options || {};
	const userInfo = o.userInfo || os.userInfo;
	try {
		return { ok: true, username: String(userInfo().username) };
	} catch (err) {
		// Node's SystemError: code ERR_SYSTEM_ERROR, the libuv code and syscall in info.
		const info = err && typeof err.info === "object" && err.info ? err.info : {};
		return {
			ok: false,
			code: String(info.code || (err && err.code) || "ERROR"),
			syscall: String(info.syscall || (err && err.syscall) || "uv_os_get_passwd"),
			message: String(err && err.message ? err.message : err).replace(/^A system error occurred:\s*/, ""),
		};
	}
}

/**
 * Why bin/userinfo-fallback.cjs has no name either: neither variable it reads
 * holds one (unset, empty, or a value no account name can have).
 */
function noFallbackName(platform) {
	return `neither ${platform === "win32" ? "USERNAME nor USER" : "USER nor LOGNAME"} holds an account name for the launchers' fallback either`;
}

/**
 * What a launcher does about os.userInfo() before it starts tsx:
 *   { state: "ok" }                     tsx does not need it here, or it works
 *   { state: "fallback", env, notice }  it fails: start tsx with env (bin/userinfo-fallback.cjs
 *                                       preloaded) and write notice to stderr once
 *   { state: "unavailable", verdict }   it fails and the environment names no user either
 * options: { env?, platform?, packageRoot?, geteuid?, userInfo? }
 */
function userInfoLaunchPlan(options) {
	const o = options || {};
	const env = o.env || process.env;
	const platform = o.platform || process.platform;
	if (!tsxNeedsUserInfo(o)) return { state: "ok" };
	const probe = probeUserInfo(o);
	if (probe.ok) return { state: "ok" };
	const fallback = userInfoFallback.fallbackUserName(env, platform);
	if (fallback) {
		return {
			state: "fallback",
			env: userInfoFallback.withFallbackPreload(env),
			notice: `os.userInfo() fails in this process (${probe.syscall} ${probe.code}): tsx gets the user name from ${fallback.from} instead (bin/userinfo-fallback.cjs, preloaded for tsx's processes only).`,
		};
	}
	const ctx = redactionContext({ env, platform, packageRoot: o.packageRoot });
	const cls = STARTUP_CLASSES["user-info-unavailable"];
	return {
		state: "unavailable",
		verdict: {
			class: "user-info-unavailable",
			code: probe.code,
			exit: cls.exit,
			detail: redact(`os.userInfo() failed: ${probe.message}; ${noFallbackName(platform)}`, ctx),
			hint: redact(cls.hint, ctx, 260),
		},
	};
}

/** tsx's folder: %TEMP%/tsx-<euid or user name> (dist/temporary-directory-*.mjs). */
function tsxTempDir(tmpDir, user) {
	return path.join(tmpDir, `tsx-${user}`);
}

/** tsx's IPC endpoint for a pid (dist/get-pipe-path-*.mjs). */
function tsxPipePath(tmpDir, pid, platform, user) {
	const p = path.join(tsxTempDir(tmpDir, user), `${pid}.pipe`);
	return (platform || process.platform) === "win32" ? `\\\\?\\pipe\\${p}` : p;
}

function errnoOf(err) {
	return err && (err.code || err.errno) ? String(err.code || err.errno) : "ERROR";
}

/** Listens on tsx's pipe path for a moment, the way tsx's CLI does (it removes a stale socket first). */
function defaultListenPipe(pipePath, timeoutMs, done) {
	const server = net.createServer();
	let settled = false;
	const finish = (err) => {
		if (settled) return;
		settled = true;
		clearTimeout(timer);
		try {
			server.close();
		} catch (e) {
			// never listened
		}
		done(err || null);
	};
	const timer = setTimeout(() => finish(Object.assign(new Error("listen timed out"), { code: "ETIMEDOUT" })), timeoutMs);
	server.once("error", finish);
	try {
		if (!/^\\\\[?.]\\pipe\\/.test(pipePath)) {
			try {
				fs.unlinkSync(pipePath);
			} catch (e) {
				// no stale socket
			}
		}
		server.listen(pipePath, () => finish(null));
	} catch (e) {
		finish(e);
	}
}

/** Connects to a loopback listener of its own: the path every editor and player connection takes. */
function defaultLoopback(timeoutMs, done) {
	let finished = false;
	let socket = null;
	const finish = (err) => {
		if (finished) return;
		finished = true;
		clearTimeout(timer);
		if (socket) socket.destroy();
		try {
			server.close();
		} catch (e) {
			// never listened
		}
		done(err || null);
	};
	const timer = setTimeout(() => finish(Object.assign(new Error("loopback timed out"), { code: "ETIMEDOUT" })), timeoutMs);
	const server = net.createServer((peer) => peer.destroy());
	server.once("error", finish);
	server.listen(0, "127.0.0.1", () => {
		socket = net.connect(server.address().port, "127.0.0.1");
		socket.once("connect", () => finish(null));
		socket.once("error", finish);
	});
}

function readable(file) {
	// O_NONBLOCK: a FIFO in the temp folder must not hang the preflight.
	const fd = fs.openSync(file, fs.constants.O_RDONLY | (fs.constants.O_NONBLOCK || 0));
	fs.closeSync(fd);
}

// Read the current manifest on every launch so an in-place update can add runtime packages.
function runtimeDependencyProblem(root) {
	let rel = "package.json";
	try {
		const manifest = JSON.parse(fs.readFileSync(path.join(root, rel), "utf8"));
		const required = ["node_modules/tsx/dist/cli.mjs",
			...Object.keys(manifest.dependencies || {}).map((name) => `node_modules/${name}/package.json`)];
		for (rel of required) readable(path.join(root, rel));
		return null;
	} catch (err) {
		const missing = rel !== "package.json" && ["ENOENT", "ENOTDIR"].includes(err.code);
		const cls = missing ? "dependencies-missing" : "package-unreadable";
		return { class: cls, err, detail: `${errnoOf(err)} reading <pkg>/${rel}` };
	}
}

/**
 * Checks every startup requirement without loading tsx or esbuild's JS.
 * Resolves to { ok, exit, node, platform, package, tempDir, checks, durationMs };
 * each check is { name, ok, required, class, code?, syscall?, detail, hint? } with
 * details redacted (package paths as <pkg>, temp paths as %TEMP%, home as ~). The
 * user-info check names the lookup's error code and syscall, never the user's
 * name, home folder or uid. options.entry ("server", the default, or "cli")
 * picks the entry the hints' way around tsx's CLI runs, which of its own files
 * the package-files check reads (src/server.ts and src/server-core.ts, or
 * src/cli.ts and src/cli-support.ts) and which entry file the package-path
 * check resolves; where this process's os.userInfo() fails
 * and tsx needs it, the hints offer no such way (tsx's loader needs the
 * lookup too). options.realpathSync and options.execArgv replace
 * fs.realpathSync and process.execArgv in tests.
 *
 * Side effects: calls os.userInfo() once, creates %TEMP%/tsx-<user> (as tsx
 * itself would), writes and deletes one probe file in it, listens on tsx's pipe
 * name for this pid and on a loopback port for a moment, and runs
 * `esbuild --version` and `node --version`.
 */
function runPreflight(options) {
	const o = options || {};
	const started = Date.now();
	const env = o.env || process.env;
	const platform = o.platform || process.platform;
	const arch = o.arch || process.arch;
	const packageRoot = o.packageRoot || DEFAULT_PACKAGE_ROOT;
	const tmpDir = o.tmpDir || os.tmpdir();
	const nodeVersion = o.nodeVersion || process.version;
	const timeoutMs = o.timeoutMs || 5000;
	const spawnSync = o.spawnSync || childProcess.spawnSync;
	const listenPipe = o.listenPipe || defaultListenPipe;
	const loopback = o.loopback || defaultLoopback;
	const ctx = redactionContext({ env, platform, packageRoot, tmpDir, homeDir: o.homeDir });
	// The user-account lookup first: whether it works here decides the hints of tsx's steps too.
	const needsUserInfo = tsxNeedsUserInfo(o);
	const fallbackUser = userInfoFallback.fallbackUserName(env, platform);
	const userProbe = probeUserInfo(o);
	const hintContext = { entry: o.entry, userInfoRefused: needsUserInfo && !userProbe.ok };
	const checks = [];
	const pass = (name, detail, required) =>
		checks.push({ name, ok: true, required: required !== false, class: null, detail: redact(detail, ctx) });
	const fail = (name, cls, err, detail, required, extra) => {
		const entry = Object.assign({ name, ok: false, required: required !== false, class: cls, code: err ? errnoOf(err) : "-" }, extra, { detail: redact(detail, ctx) });
		if (STARTUP_CLASSES[cls]) entry.hint = redact(startupHint(cls, hintContext), ctx, 260);
		checks.push(entry);
	};
	const fileClass = (err, missing) => (err && PERMISSION_CODES.test(errnoOf(err)) ? "package-unreadable" : missing);

	// 1. Node.js itself.
	const versionProblem = nodeVersionProblem(nodeVersion);
	if (versionProblem) fail("node-version", "node-too-old", null, versionProblem);
	else pass("node-version", `Node.js ${nodeVersion} (needs ${MIN_NODE_MAJOR}+)`);

	// 2. The package's own files: package.json, the entry's file and the module it is built on.
	const cliEntry = o.entry === "cli";
	const entryFile = path.join("src", cliEntry ? "cli.ts" : "server.ts");
	const ownFiles = ["package.json", entryFile, path.join("src", cliEntry ? "cli-support.ts" : "server-core.ts")];
	let ownProblem = null;
	for (const rel of ownFiles) {
		try {
			readable(path.join(packageRoot, rel));
		} catch (err) {
			ownProblem = { err, rel };
			break;
		}
	}
	if (ownProblem) fail("package-files", "package-unreadable", ownProblem.err, `${errnoOf(ownProblem.err)} reading <pkg>/${ownProblem.rel.replace(/\\/g, "/")}`);
	else pass("package-files", "package.json and src/ are readable");

	// 3. Installed dependencies the startup path loads.
	const deps = [
		"node_modules/tsx/dist/loader.mjs",
		"node_modules/@modelcontextprotocol/sdk/package.json",
		"node_modules/zod/package.json",
		"node_modules/esbuild/package.json",
		"node_modules/esbuild/lib/main.js",
	];
	let depProblem = runtimeDependencyProblem(packageRoot);
	for (const rel of deps) {
		if (depProblem) break;
		try {
			readable(path.join(packageRoot, rel));
		} catch (err) {
			depProblem = { err, class: fileClass(err, "dependencies-missing"), detail: `${errnoOf(err)} reading <pkg>/${rel}` };
			break;
		}
	}
	if (depProblem) {
		fail("dependencies", depProblem.class, depProblem.err, depProblem.detail);
	} else {
		pass("dependencies", "declared runtime dependencies, tsx and esbuild are installed");
	}

	// 3b. The path to the package as Node resolves it before it runs a file there: fs.realpathSync (the
	//     JS one) reads every folder from the drive root. Only --preserve-symlinks and
	//     --preserve-symlinks-main skip that, so with both active here a denied folder is a warning.
	const realpathSync = o.realpathSync || fs.realpathSync;
	const execArgv = o.execArgv || process.execArgv;
	const preserved = PRESERVE_SYMLINK_FLAGS.every((flag) => preserveFlagActive(flag, execArgv, env));
	const resolved = [path.join("node_modules", "tsx", "dist", "cli.mjs"), entryFile];
	let pathProblem = null;
	for (const rel of resolved) {
		try {
			realpathSync(path.join(packageRoot, rel));
		} catch (err) {
			// Anything else (a missing file) is the package-files or dependencies check's to report.
			if (err && PERMISSION_CODES.test(errnoOf(err))) {
				pathProblem = err;
				break;
			}
		}
	}
	if (!pathProblem) {
		pass("package-path", "Node resolves the path to <pkg>", !preserved);
	} else {
		const code = errnoOf(pathProblem);
		const syscall = String(pathProblem.syscall || "lstat");
		const denied = onPackagePath(pathProblem.path, packageRoot, platform === "win32", realpathSync);
		const reason = denied
			? `Node stops before it runs a file in <pkg> unless started with --preserve-symlinks --preserve-symlinks-main${preserved ? " (this process was; the launchers pass them on)" : ""}`
			: "Node cannot resolve a file in <pkg>";
		// Redact the complete path before shortening it. Keep the remedy and the current flag state intact.
		const prefix = `${code} ${syscall} '`;
		const suffix = `': ${reason}`;
		const location = redact(pathProblem.path || "?", ctx, Math.max(1, MAX_DETAIL - prefix.length - suffix.length));
		fail("package-path", denied ? "package-path-denied" : "package-unreadable", pathProblem,
			prefix + location + suffix, !denied || !preserved, { syscall });
	}

	// 4-5. esbuild's native binary: present, executable, the version esbuild's JS expects.
	const binPath = esbuildBinaryPath({ env, platform, arch, packageRoot });
	let binOk = false;
	try {
		if (!fs.statSync(binPath).isFile()) throw Object.assign(new Error("not a file"), { code: "EISDIR" });
		binOk = true;
		pass("esbuild-binary", `${binPath} exists`);
	} catch (err) {
		fail("esbuild-binary", fileClass(err, "esbuild-missing"), err, `${errnoOf(err)}: ${binPath}`);
	}
	if (binOk) {
		const result = spawnSync(binPath, ["--version"], { encoding: "utf8", timeout: timeoutMs, windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
		let expected = null;
		try {
			expected = JSON.parse(fs.readFileSync(path.join(packageRoot, "node_modules", "esbuild", "package.json"), "utf8")).version;
		} catch (e) {
			// reported by the dependencies check
		}
		const got = String(result && result.stdout ? result.stdout : "").trim();
		if (result && result.error) {
			const code = errnoOf(result.error);
			fail("esbuild-spawn", code === "ENOENT" ? "esbuild-missing" : "esbuild-spawn-denied", result.error, `spawn ${binPath} --version: ${code}`);
		} else if (!result || result.status !== 0) {
			fail("esbuild-spawn", "esbuild-spawn-denied", { code: `exit-${result ? result.status : "?"}` }, `${binPath} --version exited ${result ? result.status : "?"}${result && result.signal ? ` (${result.signal})` : ""}`);
		} else if (expected && got !== expected) {
			fail("esbuild-spawn", "esbuild-missing", { code: "EVERSION" }, `binary is ${got || "?"}, esbuild's JS needs ${expected}`);
		} else {
			pass("esbuild-spawn", `esbuild ${got} runs`);
		}
	} else {
		fail("esbuild-spawn", "esbuild-missing", { code: "ENOENT" }, "skipped: no esbuild binary");
	}

	// 6. os.userInfo(): on Windows every tsx module names %TEMP%/tsx-<user> with it as it loads.
	//    Required only where the launchers' fallback cannot stand in for it (no USERNAME).
	const userInfoRequired = needsUserInfo && !fallbackUser;
	if (userProbe.ok) {
		pass("user-info", `os.userInfo() answers${needsUserInfo ? " (tsx names %TEMP%/tsx-<user> with it)" : ""}`, userInfoRequired);
	} else {
		const failed = `os.userInfo() failed: ${userProbe.message}`;
		let detail;
		if (!needsUserInfo) detail = `${failed}; tsx does not use it here (it names its folder by the effective uid)`;
		else if (fallbackUser) detail = `${failed}. bin/launch.cjs and bin/cli.cjs answer it for tsx from ${fallbackUser.from}; tsx started directly fails`;
		else detail = `${failed}; ${noFallbackName(platform)}`;
		fail("user-info", "user-info-unavailable", { code: userProbe.code }, detail, userInfoRequired, { syscall: userProbe.syscall });
	}
	// The <user> tsx uses: the effective uid, os.userInfo()'s name, or the fallback's (null: none).
	const geteuid = geteuidOf(o);
	let tsxUser = null;
	if (geteuid) tsxUser = String(geteuid());
	else if (userProbe.ok) tsxUser = userProbe.username;
	else if (fallbackUser) tsxUser = fallbackUser.name;

	// 7. %TEMP%/tsx-<user>: tsx's IPC folder and transform cache.
	const tsxDir = tsxUser === null ? null : tsxTempDir(tmpDir, tsxUser);
	if (tsxDir === null) {
		fail("temp-writable", "user-info-unavailable", { code: userProbe.code }, "skipped: tsx cannot name %TEMP%/tsx-<user> without os.userInfo() or a user name in the environment");
	} else {
		try {
			fs.mkdirSync(tsxDir, { recursive: true });
			const probe = path.join(tsxDir, `.unity-mcp-preflight-${process.pid}`);
			fs.writeFileSync(probe, "");
			fs.unlinkSync(probe);
			fs.readdirSync(tsxDir);
			pass("temp-writable", `${tsxDir} is writable`);
		} catch (err) {
			fail("temp-writable", "temp-not-writable", err, `${errnoOf(err)} on ${tsxDir}`);
		}
	}

	// 9. tsx's CLI starts node again (synchronous, so run it before the async checks).
	const nodeResult = spawnSync(o.execPath || process.execPath, ["--version"], { encoding: "utf8", timeout: timeoutMs, windowsHide: true, stdio: ["ignore", "pipe", "pipe"] });
	if (nodeResult && nodeResult.error) {
		fail("node-spawn", "node-spawn-denied", nodeResult.error, `spawn node --version: ${errnoOf(nodeResult.error)}`);
	} else if (!nodeResult || nodeResult.status !== 0) {
		fail("node-spawn", "node-spawn-denied", { code: `exit-${nodeResult ? nodeResult.status : "?"}` }, `node --version exited ${nodeResult ? nodeResult.status : "?"}`);
	} else {
		pass("node-spawn", "a child node process starts");
	}

	return new Promise((resolve) => {
		// 8. tsx's IPC pipe for this pid (named after the same <user>).
		const pipePath = tsxUser === null ? null : tsxPipePath(tmpDir, process.pid, platform, tsxUser);
		const afterPipe = (err) => {
			if (pipePath === null) fail("tsx-ipc-pipe", "user-info-unavailable", { code: userProbe.code }, "skipped: tsx cannot name its pipe without os.userInfo() or a user name in the environment");
			else if (err) fail("tsx-ipc-pipe", "ipc-pipe-denied", err, `listen ${errnoOf(err)} on ${pipePath}`);
			else pass("tsx-ipc-pipe", `can listen on ${pipePath}`);
			// 10. Loopback TCP: not needed to start, needed for the editor and players.
			loopback(timeoutMs, (loopErr) => {
				if (loopErr) {
					fail("loopback-tcp", "loopback-denied", loopErr, `127.0.0.1: ${errnoOf(loopErr)}. The server starts, but cannot reach the Unity editor or players from here.`, false);
				} else {
					pass("loopback-tcp", "127.0.0.1 TCP works (editor and player connections)", false);
				}
				// 11. Editor discovery reads %TEMP%/unity-mcp*.port (never printed: they hold tokens).
				portFileCheck(tmpDir, pass, fail);
				const order = ["node-version", "package-files", "dependencies", "package-path", "esbuild-binary", "esbuild-spawn", "user-info", "temp-writable", "tsx-ipc-pipe", "node-spawn", "loopback-tcp", "port-files"];
				checks.sort((a, b) => order.indexOf(a.name) - order.indexOf(b.name));
				const firstFailure = checks.filter((c) => c.required && !c.ok)[0];
				resolve({
					ok: !firstFailure,
					exit: firstFailure ? STARTUP_CLASSES[firstFailure.class].exit : 0,
					node: nodeVersion,
					platform: `${platform}-${arch}`,
					package: redact(packageRoot, ctx),
					tempDir: redact(tmpDir, ctx),
					checks,
					durationMs: Date.now() - started,
				});
			});
		};
		if (pipePath === null) afterPipe(null);
		else listenPipe(pipePath, timeoutMs, afterPipe);
	});
}

function portFileCheck(tmpDir, pass, fail) {
	let names;
	try {
		names = fs.readdirSync(tmpDir).filter((n) => /^unity-mcp(\.[0-9a-f]{8})?\.port$/.test(n));
	} catch (err) {
		// The editor's port files (and the handshake token in them) are found only here: UNITY_MCP_PORT alone has no token.
		const code = errnoOf(err);
		fail("port-files", "discovery-unavailable", err, PERMISSION_CODES.test(code)
			? `${code} listing %TEMP%: editor discovery cannot list the port files here. With UNITY_PROJECT_PATH set, the project's own port file is read without listing; else run the server where %TEMP% is readable`
			: `${code} listing %TEMP%: no editor or player can be found from here (their port files and handshake tokens are in the editor's TEMP). Run the server with the editor's TEMP`, false);
		return;
	}
	// Off Windows a port file is mode 0600: another account's file (a shared /tmp) is
	// skipped before it is opened, like a link or FIFO, as the bridge does.
	const uid = process.platform !== "win32" && typeof process.getuid === "function" ? process.getuid() : undefined;
	let denied = null;
	let foreign = 0;
	for (const name of names.slice(0, 32)) {
		const file = path.join(tmpDir, name);
		try {
			if (uid !== undefined) {
				const stats = fs.lstatSync(file);
				if (!stats.isFile() || stats.uid !== uid) {
					foreign++;
					continue;
				}
			}
			readable(file);
		} catch (err) {
			if (PERMISSION_CODES.test(errnoOf(err))) denied = denied || err;
		}
	}
	if (denied) {
		fail("port-files", "discovery-denied", denied, `${errnoOf(denied)} reading a unity-mcp port file in %TEMP%: the editor's handshake token is unreadable here`, false);
	} else {
		const own = Math.min(names.length, 32) - foreign;
		const skipped = foreign ? `; ${foreign} of another account or not a regular file, skipped` : "";
		pass("port-files", `${names.length} unity-mcp port file(s) in %TEMP%${names.length ? (own > 0 ? ", readable" : "") + skipped : " (no editor has written one, or TEMP differs from the editor's)"}`, false);
	}
}

module.exports = {
	DEFAULT_PACKAGE_ROOT,
	LAUNCHER_ENV,
	MIN_NODE_MAJOR,
	READY_MARKER,
	STARTUP_CLASSES,
	STARTUP_FAILURE_PREFIX,
	StartupWatch,
	classForExit,
	classifyStartupFailure,
	esbuildBinaryPath,
	formatStartupFailureLine,
	nodeVersionProblem,
	preservedSymlinkFlags,
	probeUserInfo,
	redact,
	runPreflight,
	runtimeDependencyProblem,
	startupHint,
	tsxPipePath,
	userInfoLaunchPlan,
};
