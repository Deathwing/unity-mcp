/**
 * Just enough TOML to read and surgically edit `[mcp_servers.<name>]` tables in
 * a Codex config.toml — without a TOML dependency and without re-serializing
 * the user's file.
 *
 * Reading: a position-aware scanner that understands the whole TOML value
 * grammar we can meet in practice (basic/literal/multi-line strings, arrays,
 * inline tables, numbers, booleans, dates as raw text), so it can tell where a
 * statement ends even when an array spans several lines.
 *
 * Writing: `upsertTomlMcpServer` replaces or inserts single `key = value`
 * statements inside our own table and leaves every other byte of the file —
 * comments, ordering, other servers, blank lines — exactly as it was. When the
 * server is spelled in a form we cannot edit with certainty (an inline
 * `mcp_servers = {…}`, dotted keys from another table, arrays of tables), it
 * refuses instead of guessing; a corrupted config.toml stops Codex from
 * starting at all. Every successful edit is re-parsed and verified before it
 * is returned.
 */

export type TomlValue = string | number | boolean | TomlValue[] | TomlTable;
export interface TomlTable {
	[key: string]: TomlValue;
}

export class TomlLiteError extends Error {
	constructor(message: string, readonly offset: number) {
		super(`${message} (at offset ${offset})`);
		this.name = "TomlLiteError";
	}
}

export interface TomlHeaderStatement {
	kind: "header";
	path: string[];
	arrayOfTables: boolean;
	start: number;
	/** Offset just past the line terminator (or EOF). */
	lineEnd: number;
}

export interface TomlKeyValueStatement {
	kind: "kv";
	/** Path of the enclosing [table] header ([] at the root). */
	tablePath: string[];
	/** Whether the enclosing header was an [[array of tables]]. */
	inArrayOfTables: boolean;
	keyPath: string[];
	value: TomlValue;
	/** Offset of the first key character. */
	start: number;
	/** Offset just past the value. */
	valueEnd: number;
	/** Offset just past the line terminator (or EOF). */
	lineEnd: number;
}

export type TomlStatement = TomlHeaderStatement | TomlKeyValueStatement;

const BARE_KEY = /^[A-Za-z0-9_-]+$/;

function isWs(ch: string | undefined): boolean {
	return ch === " " || ch === "\t";
}

class Scanner {
	pos = 0;
	constructor(readonly text: string) {}

	peek(offset = 0): string | undefined {
		return this.text[this.pos + offset];
	}

	startsWith(s: string): boolean {
		return this.text.startsWith(s, this.pos);
	}

	fail(message: string): never {
		throw new TomlLiteError(message, this.pos);
	}

	skipWs(): void {
		while (isWs(this.peek())) this.pos++;
	}

	/** Skips whitespace, newlines and comments (inside arrays / multi-line inline tables). */
	skipWsNewlinesComments(): void {
		for (;;) {
			const ch = this.peek();
			if (isWs(ch) || ch === "\n" || ch === "\r") {
				this.pos++;
			} else if (ch === "#") {
				this.skipComment();
			} else {
				return;
			}
		}
	}

	skipComment(): void {
		while (this.pos < this.text.length && this.peek() !== "\n") this.pos++;
	}

	/** Expects only whitespace and an optional comment before the end of the line. */
	expectLineEnd(): number {
		this.skipWs();
		if (this.peek() === "#") this.skipComment();
		if (this.peek() === "\r" && this.peek(1) === "\n") {
			this.pos += 2;
		} else if (this.peek() === "\n") {
			this.pos += 1;
		} else if (this.pos < this.text.length) {
			this.fail("Expected end of line");
		}
		return this.pos;
	}

	parseKeySegment(): string {
		const ch = this.peek();
		if (ch === '"') return this.parseBasicString();
		if (ch === "'") return this.parseLiteralString();
		const start = this.pos;
		while (this.pos < this.text.length && /[A-Za-z0-9_-]/.test(this.text[this.pos])) this.pos++;
		if (this.pos === start) this.fail("Expected a key");
		return this.text.slice(start, this.pos);
	}

	parseDottedKey(): string[] {
		const path = [this.parseKeySegment()];
		for (;;) {
			this.skipWs();
			if (this.peek() !== ".") return path;
			this.pos++;
			this.skipWs();
			path.push(this.parseKeySegment());
		}
	}

	parseBasicString(): string {
		if (this.startsWith('"""')) return this.parseMultilineBasicString();
		this.pos++; // opening quote
		let out = "";
		for (;;) {
			const ch = this.peek();
			if (ch === undefined || ch === "\n") this.fail("Unterminated string");
			this.pos++;
			if (ch === '"') return out;
			if (ch === "\\") {
				out += this.parseEscape();
				continue;
			}
			out += ch;
		}
	}

	parseEscape(): string {
		const ch = this.peek();
		this.pos++;
		switch (ch) {
			case "b": return "\b";
			case "t": return "\t";
			case "n": return "\n";
			case "f": return "\f";
			case "r": return "\r";
			case "e": return "\u001b";
			case '"': return '"';
			case "\\": return "\\";
			case "u":
			case "U": {
				const len = ch === "u" ? 4 : 8;
				const hex = this.text.slice(this.pos, this.pos + len);
				if (!/^[0-9A-Fa-f]+$/.test(hex) || hex.length !== len) this.fail("Bad unicode escape");
				this.pos += len;
				return String.fromCodePoint(Number.parseInt(hex, 16));
			}
			case "x": {
				const hex = this.text.slice(this.pos, this.pos + 2);
				if (!/^[0-9A-Fa-f]{2}$/.test(hex)) this.fail("Bad \\x escape");
				this.pos += 2;
				return String.fromCharCode(Number.parseInt(hex, 16));
			}
			default:
				return this.fail(`Unknown escape \\${ch ?? ""}`);
		}
	}

	parseMultilineBasicString(): string {
		this.pos += 3;
		if (this.peek() === "\r" && this.peek(1) === "\n") this.pos += 2;
		else if (this.peek() === "\n") this.pos += 1;
		let out = "";
		for (;;) {
			if (this.pos >= this.text.length) this.fail("Unterminated multi-line string");
			if (this.startsWith('"""')) {
				// Up to two extra quotes may close the string ("""" or """"").
				let extra = 0;
				while (extra < 2 && this.text[this.pos + 3 + extra] === '"') extra++;
				out += '"'.repeat(extra);
				this.pos += 3 + extra;
				return out;
			}
			const ch = this.text[this.pos++];
			if (ch === "\\") {
				// Line-ending backslash trims the newline and following whitespace.
				let look = this.pos;
				while (isWs(this.text[look])) look++;
				if (this.text[look] === "\n" || (this.text[look] === "\r" && this.text[look + 1] === "\n")) {
					this.pos = look;
					while (/[ \t\r\n]/.test(this.text[this.pos] ?? "")) this.pos++;
					continue;
				}
				out += this.parseEscape();
				continue;
			}
			out += ch;
		}
	}

	parseLiteralString(): string {
		if (this.startsWith("'''")) {
			this.pos += 3;
			if (this.peek() === "\r" && this.peek(1) === "\n") this.pos += 2;
			else if (this.peek() === "\n") this.pos += 1;
			const start = this.pos;
			const end = this.text.indexOf("'''", this.pos);
			if (end < 0) this.fail("Unterminated multi-line literal string");
			let extra = 0;
			while (extra < 2 && this.text[end + 3 + extra] === "'") extra++;
			this.pos = end + 3 + extra;
			return this.text.slice(start, end + extra);
		}
		this.pos++;
		const start = this.pos;
		while (this.pos < this.text.length && this.peek() !== "'" && this.peek() !== "\n") this.pos++;
		if (this.peek() !== "'") this.fail("Unterminated literal string");
		const value = this.text.slice(start, this.pos);
		this.pos++;
		return value;
	}

	parseValue(): TomlValue {
		const ch = this.peek();
		if (ch === '"') return this.parseBasicString();
		if (ch === "'") return this.parseLiteralString();
		if (ch === "[") return this.parseArray();
		if (ch === "{") return this.parseInlineTable();
		// Scalars: booleans, numbers, dates. Read the token and interpret it.
		const start = this.pos;
		while (this.pos < this.text.length && !/[\s,\]}#]/.test(this.text[this.pos])) {
			this.pos++;
		}
		// Local date-times may contain a single space ("1979-05-27 07:32:00").
		if (/^\d{4}-\d{2}-\d{2}$/.test(this.text.slice(start, this.pos)) && this.peek() === " " && /\d/.test(this.peek(1) ?? "")) {
			this.pos++;
			while (this.pos < this.text.length && !/[\s,\]}#]/.test(this.text[this.pos])) this.pos++;
		}
		const token = this.text.slice(start, this.pos);
		if (token.length === 0) this.fail("Expected a value");
		if (token === "true") return true;
		if (token === "false") return false;
		const numeric = token.replace(/_/g, "");
		if (/^[+-]?(\d+(\.\d+)?([eE][+-]?\d+)?|0x[0-9A-Fa-f]+|0o[0-7]+|0b[01]+|inf|nan)$/.test(numeric)) {
			const n = Number(numeric.replace(/^\+/, ""));
			return Number.isNaN(n) && !/nan/.test(numeric) ? token : n;
		}
		if (/^\d{4}-\d{2}-\d{2}|^\d{2}:\d{2}/.test(token)) return token;
		return this.fail(`Unrecognised value "${token}"`);
	}

	parseArray(): TomlValue[] {
		this.pos++; // [
		const out: TomlValue[] = [];
		for (;;) {
			this.skipWsNewlinesComments();
			if (this.peek() === "]") {
				this.pos++;
				return out;
			}
			out.push(this.parseValue());
			this.skipWsNewlinesComments();
			if (this.peek() === ",") {
				this.pos++;
				continue;
			}
			if (this.peek() === "]") {
				this.pos++;
				return out;
			}
			this.fail("Expected , or ] in array");
		}
	}

	parseInlineTable(): TomlTable {
		this.pos++; // {
		const out: TomlTable = {};
		for (;;) {
			// TOML 1.1 allows newlines and comments inside inline tables.
			this.skipWsNewlinesComments();
			if (this.peek() === "}") {
				this.pos++;
				return out;
			}
			const keyPath = this.parseDottedKey();
			this.skipWs();
			if (this.peek() !== "=") this.fail("Expected = in inline table");
			this.pos++;
			this.skipWs();
			setPath(out, keyPath, this.parseValue(), this);
			this.skipWsNewlinesComments();
			if (this.peek() === ",") {
				this.pos++;
				continue;
			}
			if (this.peek() === "}") {
				this.pos++;
				return out;
			}
			this.fail("Expected , or } in inline table");
		}
	}
}

function isTable(value: unknown): value is TomlTable {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function setPath(target: TomlTable, keyPath: string[], value: TomlValue, scanner: Scanner): void {
	let node = target;
	for (const segment of keyPath.slice(0, -1)) {
		const next = node[segment];
		if (next === undefined) {
			const created: TomlTable = {};
			node[segment] = created;
			node = created;
		} else if (isTable(next)) {
			node = next;
		} else {
			scanner.fail(`Key ${keyPath.join(".")} redefines a value`);
		}
	}
	const last = keyPath[keyPath.length - 1];
	if (last in node) scanner.fail(`Duplicate key ${keyPath.join(".")}`);
	node[last] = value;
}

/** Splits a TOML document into header and key/value statements with offsets. */
export function scanTomlStatements(text: string): TomlStatement[] {
	const s = new Scanner(text);
	const statements: TomlStatement[] = [];
	let tablePath: string[] = [];
	let inArrayOfTables = false;

	// Skip a BOM.
	if (text.charCodeAt(0) === 0xfeff) s.pos = 1;

	while (s.pos < text.length) {
		s.skipWs();
		const ch = s.peek();
		if (ch === undefined) break;
		if (ch === "\n") {
			s.pos++;
			continue;
		}
		if (ch === "\r" && s.peek(1) === "\n") {
			s.pos += 2;
			continue;
		}
		if (ch === "#") {
			s.skipComment();
			continue;
		}
		const start = s.pos;
		if (ch === "[") {
			const arrayOfTables = s.peek(1) === "[";
			s.pos += arrayOfTables ? 2 : 1;
			s.skipWs();
			const path = s.parseDottedKey();
			s.skipWs();
			if (arrayOfTables) {
				if (!s.startsWith("]]")) s.fail("Expected ]] after array-of-tables header");
				s.pos += 2;
			} else {
				if (s.peek() !== "]") s.fail("Expected ] after table header");
				s.pos += 1;
			}
			const lineEnd = s.expectLineEnd();
			statements.push({ kind: "header", path, arrayOfTables, start, lineEnd });
			tablePath = path;
			inArrayOfTables = arrayOfTables;
			continue;
		}
		const keyPath = s.parseDottedKey();
		s.skipWs();
		if (s.peek() !== "=") s.fail("Expected = after key");
		s.pos++;
		s.skipWs();
		const value = s.parseValue();
		const valueEnd = s.pos;
		const lineEnd = s.expectLineEnd();
		statements.push({ kind: "kv", tablePath, inArrayOfTables, keyPath, value, start, valueEnd, lineEnd });
	}
	return statements;
}

// ─── MCP server view ──────────────────────────────────────────

/** How a server's definition is spelled; only "table" (+ its sub-tables) is editable. */
export type TomlServerForm = "table" | "subtable" | "dotted" | "inline" | "array";

export interface TomlMcpServers {
	servers: Record<string, TomlTable>;
	forms: Record<string, Set<TomlServerForm>>;
}

function samePath(a: string[], b: string[]): boolean {
	return a.length === b.length && a.every((seg, i) => seg === b[i]);
}

function mergeInto(target: TomlTable, keyPath: string[], value: TomlValue): void {
	let node = target;
	for (const segment of keyPath.slice(0, -1)) {
		const next = node[segment];
		if (isTable(next)) {
			node = next;
		} else {
			const created: TomlTable = {};
			node[segment] = created;
			node = created;
		}
	}
	node[keyPath[keyPath.length - 1]] = value;
}

/**
 * Collects every `mcp_servers.<name>` definition, whatever form it takes,
 * so detection sees servers the editor cannot touch.
 */
export function readTomlMcpServers(text: string): TomlMcpServers {
	const statements = scanTomlStatements(text);
	const servers: Record<string, TomlTable> = {};
	const forms: Record<string, Set<TomlServerForm>> = {};
	const note = (name: string, form: TomlServerForm) => {
		(forms[name] ??= new Set()).add(form);
		servers[name] ??= {};
	};

	for (const st of statements) {
		if (st.kind === "header") {
			if (st.path[0] !== "mcp_servers" || st.path.length < 2) continue;
			const name = st.path[1];
			note(name, st.arrayOfTables ? "array" : st.path.length === 2 ? "table" : "subtable");
			continue;
		}
		const full = [...st.tablePath, ...st.keyPath];
		if (full[0] !== "mcp_servers") continue;
		if (st.inArrayOfTables) {
			if (full.length >= 2) note(full[1], "array");
			continue;
		}
		if (full.length === 1) {
			// mcp_servers = { name = { … }, … }
			if (isTable(st.value)) {
				for (const [name, entry] of Object.entries(st.value)) {
					note(name, "inline");
					if (isTable(entry)) Object.assign(servers[name], entry);
				}
			}
			continue;
		}
		const name = full[1];
		const rest = full.slice(2);
		const definedInOwnTable = st.tablePath.length >= 2 && st.tablePath[0] === "mcp_servers" && st.tablePath[1] === name;
		if (rest.length === 0) {
			note(name, "inline");
			if (isTable(st.value)) Object.assign(servers[name], st.value);
			continue;
		}
		note(name, definedInOwnTable ? (st.tablePath.length === 2 ? "table" : "subtable") : "dotted");
		mergeInto(servers[name], rest, st.value);
	}
	return { servers, forms };
}

// ─── Serialization ────────────────────────────────────────────

export function formatTomlKey(key: string): string {
	return BARE_KEY.test(key) ? key : formatTomlString(key);
}

export function formatTomlString(value: string): string {
	// JSON's string escapes are a subset of TOML basic-string escapes, except
	// that JSON leaves DEL raw, which TOML forbids.
	return JSON.stringify(value).replace(/\u007f/g, "\\u007F");
}

export function formatTomlValue(value: TomlValue): string {
	if (typeof value === "string") return formatTomlString(value);
	if (typeof value === "number") return Number.isFinite(value) ? String(value) : value > 0 ? "inf" : value < 0 ? "-inf" : "nan";
	if (typeof value === "boolean") return value ? "true" : "false";
	if (Array.isArray(value)) return `[${value.map(formatTomlValue).join(", ")}]`;
	const entries = Object.entries(value);
	if (entries.length === 0) return "{}";
	return `{ ${entries.map(([k, v]) => `${formatTomlKey(k)} = ${formatTomlValue(v)}`).join(", ")} }`;
}

// ─── Editing ──────────────────────────────────────────────────

export interface TomlServerSpec {
	command: string;
	args: string[];
	/** Merged into the server's env: these keys win, others survive. */
	env?: Record<string, string>;
	/** Top-level keys of the server's table to remove (a stale `cwd`). */
	removeKeys?: string[];
}

export type TomlUpsertResult =
	| { ok: true; text: string; changed: boolean }
	| { ok: false; reason: string };

interface Edit {
	start: number;
	end: number;
	text: string;
}

function applyEdits(text: string, edits: Edit[]): string {
	// Apply from the back so earlier offsets stay valid. Same-offset inserts
	// keep their submission order.
	const ordered = edits.map((e, i) => ({ ...e, i })).sort((a, b) => b.start - a.start || b.i - a.i);
	let out = text;
	for (const edit of ordered) {
		out = out.slice(0, edit.start) + edit.text + out.slice(edit.end);
	}
	return out;
}

function deepEqual(a: unknown, b: unknown): boolean {
	return JSON.stringify(a) === JSON.stringify(b);
}

/**
 * Inserts or updates `[mcp_servers.<name>]` so it launches `spec`, touching
 * only the statements it owns. Keys the user added (startup_timeout_sec,
 * enabled, extra env vars…) survive; our keys win.
 */
export function upsertTomlMcpServer(text: string, name: string, spec: TomlServerSpec): TomlUpsertResult {
	let statements: TomlStatement[];
	let before: TomlMcpServers;
	try {
		statements = scanTomlStatements(text);
		before = readTomlMcpServers(text);
	} catch (error) {
		return { ok: false, reason: `config.toml could not be parsed safely: ${error instanceof Error ? error.message : String(error)}` };
	}

	const forms = before.forms[name] ?? new Set<TomlServerForm>();
	const unsupported = [...forms].filter((f) => f !== "table" && f !== "subtable");
	if (unsupported.length > 0) {
		return { ok: false, reason: `[mcp_servers.${name}] is written as ${unsupported.join("/")} — edit it by hand; refusing to rewrite a form that cannot be edited safely.` };
	}

	const eol = text.includes("\r\n") ? "\r\n" : "\n";
	const tablePath = ["mcp_servers", name];
	const envPath = ["mcp_servers", name, "env"];
	const headerKey = `mcp_servers.${formatTomlKey(name)}`;
	const edits: Edit[] = [];

	const header = statements.find((st): st is TomlHeaderStatement => st.kind === "header" && !st.arrayOfTables && samePath(st.path, tablePath));
	const ownKvs = statements.filter((st): st is TomlKeyValueStatement => st.kind === "kv" && samePath(st.tablePath, tablePath));
	const envHeader = statements.find((st): st is TomlHeaderStatement => st.kind === "header" && !st.arrayOfTables && samePath(st.path, envPath));
	const envKvs = statements.filter((st): st is TomlKeyValueStatement => st.kind === "kv" && samePath(st.tablePath, envPath));

	const envLines = spec.env
		? Object.entries(spec.env).map(([k, v]) => `${formatTomlKey(k)} = ${formatTomlString(v)}`)
		: [];

	if (!header) {
		if (envHeader) {
			return { ok: false, reason: `[mcp_servers.${name}.env] exists without [mcp_servers.${name}] — edit it by hand.` };
		}
		// Append a fresh table at the end of the file.
		const lines = [
			`[${headerKey}]`,
			`command = ${formatTomlString(spec.command)}`,
			`args = ${formatTomlValue(spec.args)}`,
		];
		if (envLines.length > 0) lines.push("", `[${headerKey}.env]`, ...envLines);
		let prefix = "";
		if (text.length > 0) {
			prefix = text.endsWith("\n") ? eol : eol + eol;
			// One blank line between the previous content and our table.
			if (text.endsWith(eol + eol) || text.trim().length === 0) prefix = "";
		}
		edits.push({ start: text.length, end: text.length, text: prefix + lines.join(eol) + eol });
	} else {
		// Insert after the last statement of our table (or right after its header).
		const tableEnd = ownKvs.length > 0 ? ownKvs[ownKvs.length - 1].lineEnd : header.lineEnd;
		// Several inserts can land on one offset (a header at EOF with no
		// newline gets command, args and env there): only the first one
		// needs to terminate the preceding line.
		const terminated = new Set<number>();
		const ensureNewlineAt = (offset: number): string => {
			if (offset === 0 || text[offset - 1] === "\n" || terminated.has(offset)) return "";
			terminated.add(offset);
			return eol;
		};

		const upsertKey = (kvs: TomlKeyValueStatement[], keyPath: string[], rendered: string, insertAt: number) => {
			const existing = kvs.find((kv) => samePath(kv.keyPath, keyPath));
			if (existing) {
				edits.push({ start: existing.start, end: existing.valueEnd, text: rendered });
			} else {
				edits.push({ start: insertAt, end: insertAt, text: ensureNewlineAt(insertAt) + rendered + eol });
			}
		};

		upsertKey(ownKvs, ["command"], `command = ${formatTomlString(spec.command)}`, tableEnd);
		upsertKey(ownKvs, ["args"], `args = ${formatTomlValue(spec.args)}`, tableEnd);
		for (const key of spec.removeKeys ?? []) {
			const kv = ownKvs.find((st) => samePath(st.keyPath, [key]));
			if (!kv) continue;
			const lineStart = text.lastIndexOf("\n", kv.start - 1) + 1;
			if (text.slice(lineStart, kv.start).trim().length > 0) {
				return { ok: false, reason: `mcp_servers.${name}.${key} shares its line with another statement — edit it by hand.` };
			}
			edits.push({ start: lineStart, end: kv.lineEnd, text: "" });
		}

		if (spec.env && envLines.length > 0) {
			const inlineEnv = ownKvs.find((kv) => samePath(kv.keyPath, ["env"]));
			const dottedEnv = ownKvs.filter((kv) => kv.keyPath.length === 2 && kv.keyPath[0] === "env");
			if (envHeader) {
				const envEnd = envKvs.length > 0 ? envKvs[envKvs.length - 1].lineEnd : envHeader.lineEnd;
				for (const [k, v] of Object.entries(spec.env)) {
					upsertKey(envKvs, [k], `${formatTomlKey(k)} = ${formatTomlString(v)}`, envEnd);
				}
			} else if (inlineEnv) {
				if (!isTable(inlineEnv.value)) {
					return { ok: false, reason: `mcp_servers.${name}.env is not a table — edit it by hand.` };
				}
				const merged: TomlTable = { ...inlineEnv.value, ...spec.env };
				edits.push({ start: inlineEnv.start, end: inlineEnv.valueEnd, text: `env = ${formatTomlValue(merged)}` });
			} else if (dottedEnv.length > 0) {
				for (const [k, v] of Object.entries(spec.env)) {
					upsertKey(ownKvs, ["env", k], `env.${formatTomlKey(k)} = ${formatTomlString(v)}`, tableEnd);
				}
			} else {
				// A new [..env] sub-table straight after our table's statements.
				edits.push({
					start: tableEnd,
					end: tableEnd,
					text: `${ensureNewlineAt(tableEnd)}${eol}[${headerKey}.env]${eol}${envLines.join(eol)}${eol}`,
				});
			}
		}
	}

	const next = applyEdits(text, edits);

	// Verify: our server reads back exactly as intended and nothing else moved.
	let after: TomlMcpServers;
	try {
		after = readTomlMcpServers(next);
		scanTomlStatements(next);
	} catch (error) {
		return { ok: false, reason: `Refusing to write: the edited config.toml would not parse (${error instanceof Error ? error.message : String(error)}).` };
	}
	const written = after.servers[name];
	const env = isTable(written?.env) ? written.env : {};
	const envOk = Object.entries(spec.env ?? {}).every(([k, v]) => env[k] === v);
	const removedOk = (spec.removeKeys ?? []).every((key) => written?.[key] === undefined);
	if (!written || written.command !== spec.command || !deepEqual(written.args, spec.args) || !envOk || !removedOk) {
		return { ok: false, reason: "Refusing to write: the edited config.toml did not read back as the intended server entry." };
	}
	for (const [other, entry] of Object.entries(before.servers)) {
		if (other !== name && !deepEqual(after.servers[other], entry)) {
			return { ok: false, reason: `Refusing to write: the edit would have changed [mcp_servers.${other}].` };
		}
	}

	return { ok: true, text: next, changed: next !== text };
}

/** Reads a top-level `[table] key`, e.g. sandbox_workspace_write.network_access. */
export function readTomlKey(text: string, tablePath: string[], key: string): TomlValue | undefined {
	for (const st of scanTomlStatements(text)) {
		if (st.kind !== "kv" || st.inArrayOfTables) continue;
		const full = [...st.tablePath, ...st.keyPath];
		const wanted = [...tablePath, key];
		if (samePath(full, wanted)) return st.value;
		// A whole inline table holding the key: sandbox_workspace_write = { network_access = true }
		if (wanted.length > full.length && samePath(full, wanted.slice(0, full.length)) && isTable(st.value)) {
			let node: TomlValue | undefined = st.value;
			for (const seg of wanted.slice(full.length)) {
				node = isTable(node) ? node[seg] : undefined;
			}
			if (node !== undefined) return node;
		}
	}
	return undefined;
}
