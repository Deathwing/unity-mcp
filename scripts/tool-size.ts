// tool-size — how large the tool list this server advertises is, measured
// without a Unity Editor.
//
//   npx tsx scripts/tool-size.ts    print both profiles and the largest tools
//
// The numbers come from the real server core. Its local tools are the ones it
// registers; the Unity Editor tools are rebuilt from the [MCPTool] / [MCPParam]
// attributes under unity-plugin/Editor the way ToolRegistry.GetToolsMetadata
// builds them, and reach the core through a scripted bridge. tools/list then
// maps them and applies the profile with the server's own code.
//
// What the reconstruction assumes:
//  - every conditional-compilation symbol is defined (the newest Unity, every
//    optional package installed), so each package-backed tool is counted as
//    present and the fallback compiled without its package is not;
//  - the C# sources have LF line endings (CRLF is normalised), so the numbers
//    are the same on Windows, Linux and macOS;
//  - the plugin's own assemblies are the only source of Unity tools.
// A live editor's list can therefore differ slightly: an older Unity or a
// missing package removes tools, a project that declares its own adds some.
//
// src/tool-budget.test.ts asserts ceilings on these sizes, and
// scripts/gen-readme-tools.ts prints them in the generated tool tables.

import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { ResultSchema, type Tool } from "@modelcontextprotocol/sdk/types.js";
import { createUnityMcpCore } from "../src/server-core.js";
import { DEFAULT_PROFILE } from "../src/tool-surface.js";
import { UnityBridge } from "../src/unity-bridge.js";

const packageRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const pluginEditorDir = path.join(packageRoot, "unity-plugin", "Editor");

/** The token estimate used wherever a size is quoted: one token per four bytes of JSON. */
export const BYTES_PER_TOKEN = 4;

export function approxTokens(bytes: number): number {
	return Math.round(bytes / BYTES_PER_TOKEN);
}

/** UTF-8 bytes of a value's compact JSON: what one message carrying it puts on the wire. */
function jsonBytes(value: unknown): number {
	return Buffer.byteLength(JSON.stringify(value), "utf8");
}

// ---------------------------------------------------------------------------
// C# lexing
// ---------------------------------------------------------------------------

type Token = { type: "string" | "ident" | "punct"; value: string };

const SIMPLE_ESCAPES: Record<string, string> = { n: "\n", r: "\r", t: "\t", "0": "\0", a: "\x07", b: "\b", f: "\f", v: "\v" };

/** True when a C# string literal (regular, verbatim or interpolated) starts at `i`. */
function isStringStart(src: string, i: number): boolean {
	let j = i;
	if (src[j] === "$") j += 1;
	if (src[j] === "@") j += 1;
	if (src[j] === "$") j += 1;
	return src[j] === '"';
}

/**
 * Reads the string literal starting at `i` (see isStringStart). A regular
 * literal cannot span lines, so a line break ends it: a quote this lexer
 * misreads then costs one line, not the rest of the file.
 */
function readStringLiteral(src: string, i: number): { value: string; end: number } {
	let verbatim = false;
	while (src[i] === "$" || src[i] === "@") {
		if (src[i] === "@") verbatim = true;
		i += 1;
	}
	i += 1;
	let value = "";
	while (i < src.length) {
		const ch = src[i];
		if (ch === '"') {
			if (!verbatim || src[i + 1] !== '"') return { value, end: i + 1 };
			value += '"';
			i += 2;
		} else if (ch === "\n" && !verbatim) {
			return { value, end: i };
		} else if (ch === "\\" && !verbatim) {
			const next = src[i + 1] ?? "";
			const hex = next === "u" || next === "x" || next === "U"
				? (next === "u" ? /^[0-9A-Fa-f]{4}/ : next === "x" ? /^[0-9A-Fa-f]{1,4}/ : /^[0-9A-Fa-f]{8}/).exec(src.slice(i + 2, i + 10))
				: null;
			if (hex) {
				value += String.fromCodePoint(parseInt(hex[0], 16));
				i += 2 + hex[0].length;
			} else {
				value += SIMPLE_ESCAPES[next] ?? next;
				i += 2;
			}
		} else {
			value += ch;
			i += 1;
		}
	}
	return { value, end: src.length };
}

/** Skips a C# char literal such as 'x', '\'' or 'A' starting at `i`. */
function skipCharLiteral(src: string, i: number): number {
	const close = src.indexOf("'", src[i + 1] === "\\" ? i + 3 : i + 2);
	return close === -1 || close - i > 10 ? i + 1 : close + 1;
}

function skipTrivia(src: string, i: number): number {
	for (;;) {
		while (i < src.length && /\s/.test(src[i])) i += 1;
		if (src.startsWith("//", i)) {
			const newline = src.indexOf("\n", i);
			i = newline === -1 ? src.length : newline + 1;
		} else if (src.startsWith("/*", i)) {
			const close = src.indexOf("*/", i + 2);
			i = close === -1 ? src.length : close + 2;
		} else {
			return i;
		}
	}
}

/** String literals, dotted identifiers and single-character punctuation from `start` up to the `closer` of the bracket level `start` is in. */
function tokenizeUntil(src: string, start: number, closer: string): { tokens: Token[]; end: number } {
	const tokens: Token[] = [];
	let depth = 0;
	let i = start;
	for (;;) {
		i = skipTrivia(src, i);
		if (i >= src.length) throw new Error(`no closing '${closer}'`);
		const ch = src[i];
		if (isStringStart(src, i)) {
			const literal = readStringLiteral(src, i);
			tokens.push({ type: "string", value: literal.value });
			i = literal.end;
		} else if (ch === "'") {
			i = skipCharLiteral(src, i);
		} else if (/[A-Za-z_]/.test(ch)) {
			let j = i + 1;
			while (j < src.length && /[A-Za-z0-9_.]/.test(src[j])) j += 1;
			tokens.push({ type: "ident", value: src.slice(i, j) });
			i = j;
		} else {
			if (depth === 0 && ch === closer) return { tokens, end: i + 1 };
			if (ch === "(" || ch === "{" || ch === "[") depth += 1;
			if (ch === ")" || ch === "}" || ch === "]") depth -= 1;
			tokens.push({ type: "punct", value: ch });
			i += 1;
		}
	}
}

function isPunct(token: Token, value: string): boolean {
	return token.type === "punct" && token.value === value;
}

function splitOnTopLevelCommas(tokens: Token[]): Token[][] {
	const groups: Token[][] = [];
	let current: Token[] = [];
	let depth = 0;
	for (const token of tokens) {
		if (token.type === "punct") {
			if ("({[".includes(token.value)) depth += 1;
			if (")}]".includes(token.value)) depth -= 1;
			if (token.value === "," && depth === 0) {
				groups.push(current);
				current = [];
				continue;
			}
		}
		current.push(token);
	}
	if (current.length > 0) groups.push(current);
	return groups;
}

// ---------------------------------------------------------------------------
// Conditional compilation
// ---------------------------------------------------------------------------

/** A #if / #elif condition with every symbol defined: only the literal `false` is false. */
function evaluateCondition(expression: string): boolean {
	const tokens = expression.match(/&&|\|\||==|!=|[!()]|[A-Za-z_][A-Za-z0-9_]*/g) ?? [];
	let at = 0;
	const unary = (): boolean => {
		const token = tokens[at++];
		if (token === "!") return !unary();
		if (token === "(") {
			const inner = or();
			at += 1;
			return inner;
		}
		return token !== "false";
	};
	const equality = (): boolean => {
		let value = unary();
		while (tokens[at] === "==" || tokens[at] === "!=") value = tokens[at++] === "==" ? value === unary() : value !== unary();
		return value;
	};
	const and = (): boolean => {
		let value = equality();
		while (tokens[at] === "&&") {
			at += 1;
			value = equality() && value;
		}
		return value;
	};
	const or = (): boolean => {
		let value = and();
		while (tokens[at] === "||") {
			at += 1;
			value = and() || value;
		}
		return value;
	};
	return or();
}

/**
 * The code the compiler sees with every symbol defined: the sections a
 * #if / #elif / #else leaves out are dropped, and so is every directive line.
 * A string or block comment that starts in compiled code runs to its own end,
 * so a "#if" inside a verbatim string is text.
 */
function compiledCode(source: string): string {
	const frames: Array<{ enclosing: boolean; taken: boolean; active: boolean }> = [];
	let out = "";
	let i = 0;
	while (i < source.length) {
		let lineEnd = source.indexOf("\n", i);
		if (lineEnd === -1) lineEnd = source.length;
		const active = frames.length === 0 || frames[frames.length - 1].active;
		const directive = /^[ \t]*#[ \t]*([a-z]+)\b(.*)$/.exec(source.slice(i, lineEnd));
		if (directive) {
			const [, keyword, rest] = directive;
			const holds = () => evaluateCondition(rest.replace(/\/\/.*$/, ""));
			const frame = frames[frames.length - 1];
			if (keyword === "if") {
				const taken = active && holds();
				frames.push({ enclosing: active, taken, active: taken });
			} else if (keyword === "endif") {
				frames.pop();
			} else if ((keyword === "elif" || keyword === "else") && frame) {
				frame.active = frame.enclosing && !frame.taken && (keyword === "else" || holds());
				frame.taken ||= frame.active;
			}
		} else if (active) {
			let j = i;
			while (j < lineEnd) {
				if (source.startsWith("//", j)) break;
				if (source.startsWith("/*", j)) {
					const close = source.indexOf("*/", j + 2);
					j = close === -1 ? source.length : close + 2;
				} else if (isStringStart(source, j)) {
					j = readStringLiteral(source, j).end;
				} else if (source[j] === "'") {
					j = skipCharLiteral(source, j);
				} else {
					j += 1;
					continue;
				}
				if (j > lineEnd) {
					lineEnd = source.indexOf("\n", j);
					if (lineEnd === -1) lineEnd = source.length;
				}
			}
			out += source.slice(i, lineEnd + 1);
		}
		i = lineEnd + 1;
	}
	return out;
}

// ---------------------------------------------------------------------------
// [MCPTool] / [MCPParam] declarations
// ---------------------------------------------------------------------------

interface Attribute {
	kind: string;
	positional: Token[][];
	named: Map<string, Token[]>;
	/** Index just past the closing "]". */
	end: number;
}

interface ToolDeclaration {
	file: string;
	tool: Attribute;
	params: Attribute[];
}

interface ConstDeclaration {
	file: string;
	tokens: Token[];
	/** Evaluated on first use; `null` while the evaluation is running (a cycle). */
	value?: string | null;
}

interface Declarations {
	tools: ToolDeclaration[];
	/** `const string` fields by name. */
	consts: Map<string, ConstDeclaration[]>;
	/** Files that declare a class or struct of each name: where `Owner.Const` is looked up. */
	typeFiles: Map<string, Set<string>>;
}

/** The attribute section "[Kind(args)]" or "[Kind]" that opens at `open`; null for any other bracket. */
function readAttribute(code: string, open: number): Attribute | null {
	let i = skipTrivia(code, open + 1);
	const kind = /^[A-Za-z_][A-Za-z0-9_]*/.exec(code.slice(i, i + 64))?.[0];
	if (!kind) return null;
	i = skipTrivia(code, i + kind.length);
	const positional: Token[][] = [];
	const named = new Map<string, Token[]>();
	if (code[i] === "(") {
		let args: { tokens: Token[]; end: number };
		try {
			args = tokenizeUntil(code, i + 1, ")");
		} catch {
			return null;
		}
		for (const group of splitOnTopLevelCommas(args.tokens)) {
			if (group.length >= 3 && group[0].type === "ident" && isPunct(group[1], "=")) named.set(group[0].value, group.slice(2));
			else positional.push(group);
		}
		i = skipTrivia(code, args.end);
	}
	return code[i] === "]" ? { kind, positional, named, end: i + 1 } : null;
}

/** Collects one file's tool declarations, `const string` fields and type names, outside strings and comments. */
function readDeclarations(code: string, file: string, into: Declarations): void {
	const word = /[A-Za-z_][A-Za-z0-9_]*/y;
	const typeName = /\s+([A-Za-z_][A-Za-z0-9_]*)/y;
	const constString = /\s+string\s+([A-Za-z_][A-Za-z0-9_]*)\s*=(?!=)/y;
	let i = 0;
	while (i < code.length) {
		const ch = code[i];
		if (isStringStart(code, i)) {
			i = readStringLiteral(code, i).end;
		} else if (ch === "'") {
			i = skipCharLiteral(code, i);
		} else if (code.startsWith("//", i) || code.startsWith("/*", i)) {
			i = skipTrivia(code, i);
		} else if (/[A-Za-z_]/.test(ch)) {
			word.lastIndex = i;
			const keyword = word.exec(code)![0];
			i += keyword.length;
			if (keyword === "class" || keyword === "struct") {
				typeName.lastIndex = i;
				const name = typeName.exec(code)?.[1];
				if (name) into.typeFiles.set(name, (into.typeFiles.get(name) ?? new Set()).add(file));
			} else if (keyword === "const") {
				constString.lastIndex = i;
				const declared = constString.exec(code);
				if (declared) {
					const value = tokenizeUntil(code, constString.lastIndex, ";");
					into.consts.set(declared[1], [...(into.consts.get(declared[1]) ?? []), { file, tokens: value.tokens }]);
					i = value.end;
				}
			}
		} else if (ch === "[" && /^\[\s*MCPTool\b/.test(code.slice(i, i + 32))) {
			const tool = readAttribute(code, i);
			if (!tool || tool.kind !== "MCPTool") throw new Error(`cannot read the [MCPTool] attribute at offset ${i}`);
			// The attribute sections up to the method belong to the same tool.
			const params: Attribute[] = [];
			let cursor = skipTrivia(code, tool.end);
			while (code[cursor] === "[") {
				const next = readAttribute(code, cursor);
				if (next?.kind === "MCPTool") break;
				if (next?.kind === "MCPParam") params.push(next);
				cursor = skipTrivia(code, next ? next.end : tokenizeUntil(code, cursor + 1, "]").end);
			}
			into.tools.push({ file, tool, params });
			i = cursor;
		} else {
			i += 1;
		}
	}
}

/** Every .cs file under `dir`, recursively, in an order that does not depend on the file system. */
function listCsFiles(dir: string): string[] {
	const out: string[] = [];
	for (const entry of fs.readdirSync(dir, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0))) {
		const full = path.join(dir, entry.name);
		if (entry.isDirectory()) out.push(...listCsFiles(full));
		else if (entry.isFile() && entry.name.endsWith(".cs")) out.push(full);
	}
	return out;
}

// ---------------------------------------------------------------------------
// Attribute values
// ---------------------------------------------------------------------------

/** Evaluates the constant expressions attribute arguments are written in: literals, `+`, and `const string` fields. */
class ConstantEvaluator {
	constructor(private readonly declarations: Declarations) {}

	/** A string expression: literals and const references joined with `+`; `null` for the literal null. */
	string(tokens: Token[], file: string): string | null {
		if (tokens.length === 1 && tokens[0].type === "ident" && tokens[0].value === "null") return null;
		let value = "";
		let operandNext = true;
		for (const token of tokens) {
			if (isPunct(token, "(") || isPunct(token, ")")) continue;
			if (token.type === "punct") {
				if (token.value !== "+" || operandNext) throw new Error(`${file}: unexpected '${token.value}' in a constant string expression`);
				operandNext = true;
				continue;
			}
			if (!operandNext) throw new Error(`${file}: expected '+' before '${token.value}' in a constant string expression`);
			value += token.type === "string" ? token.value : this.constant(token.value, file);
			operandNext = false;
		}
		if (operandNext) throw new Error(`${file}: incomplete constant string expression`);
		return value;
	}

	/** `new[] { "a", B }`, `new string[] { … }` or `new string[0]`; null for the literal null. */
	stringArray(tokens: Token[], file: string): string[] | null {
		if (tokens.length === 1 && tokens[0].type === "ident" && tokens[0].value === "null") return null;
		const open = tokens.findIndex((token) => isPunct(token, "{"));
		if (open === -1) return [];
		const close = tokens.findIndex((token, index) => index > open && isPunct(token, "}"));
		return splitOnTopLevelCommas(tokens.slice(open + 1, close === -1 ? tokens.length : close)).map((item) => this.string(item, file) ?? "");
	}

	boolean(tokens: Token[], file: string): boolean {
		const literal = tokens.length === 1 && tokens[0].type === "ident" ? tokens[0].value : "";
		if (literal !== "true" && literal !== "false") throw new Error(`${file}: expected true or false in an attribute argument`);
		return literal === "true";
	}

	/**
	 * The value of a `const string` reference. `Owner.Name` is looked up in the
	 * files that declare a type `Owner`, a bare `Name` in the referring file,
	 * and either falls back to every file. Declarations that disagree are an
	 * error: the reconstruction never picks one.
	 */
	private constant(reference: string, file: string): string {
		const segments = reference.split(".");
		const all = this.declarations.consts.get(segments[segments.length - 1]) ?? [];
		const ownerFiles = segments.length > 1 ? this.declarations.typeFiles.get(segments[segments.length - 2]) : undefined;
		const near = all.filter((declared) => (ownerFiles ? ownerFiles.has(declared.file) : declared.file === file));
		const values = new Set((near.length > 0 ? near : all).map((declared) => {
			if (declared.value === null) throw new Error(`${declared.file}: const '${reference}' refers to itself`);
			if (declared.value === undefined) {
				declared.value = null;
				declared.value = this.string(declared.tokens, declared.file) ?? "";
			}
			return declared.value;
		}));
		if (values.size !== 1) {
			throw new Error(`${file}: const '${reference}' ${values.size === 0 ? "has no `const string` declaration" : "has several declarations with different values"} under the plugin sources`);
		}
		return [...values][0];
	}
}

// ---------------------------------------------------------------------------
// ToolRegistry.GetToolsMetadata, replayed
// ---------------------------------------------------------------------------

/** One entry of the editor's answer to `_get_tools_metadata`. */
export interface UnityToolMetadata {
	name: string;
	description: string;
	/** [MCPTool(Details = …)]: kept out of tools/list, so it adds nothing to the advertised size. */
	details?: string;
	inputSchema: Record<string, unknown>;
	tags?: string[];
	annotations?: Record<string, unknown>;
}

export interface UnityToolReconstruction {
	/** What the editor would answer to `_get_tools_metadata`, one entry per tool (unprefixed names). */
	tools: UnityToolMetadata[];
	/**
	 * Names two methods declare in the same build. ToolRegistry disables such
	 * a name, so it is in no list; here it means either a plugin bug or a
	 * reconstruction that reads conditional compilation wrongly.
	 */
	ambiguous: string[];
}

function toolMetadata(declaration: ToolDeclaration, evaluate: ConstantEvaluator): UnityToolMetadata {
	const { file, tool } = declaration;
	const text = (attribute: Attribute, key: string): string | null => {
		const tokens = attribute.named.get(key);
		return tokens ? evaluate.string(tokens, file) : null;
	};
	const flag = (attribute: Attribute, key: string): boolean | undefined => {
		const tokens = attribute.named.get(key);
		return tokens ? evaluate.boolean(tokens, file) : undefined;
	};
	const list = (attribute: Attribute, key: string): string[] | null => {
		const tokens = attribute.named.get(key);
		return tokens ? evaluate.stringArray(tokens, file) : null;
	};
	const name = evaluate.string(tool.positional[0] ?? [], file) ?? "";

	const properties: Record<string, unknown> = {};
	const required: string[] = [];
	for (const param of declaration.params) {
		const paramName = evaluate.string(param.positional[0] ?? [], file) ?? "";
		const type = text(param, "Type") ?? "string";
		const jsonSchema = text(param, "JsonSchema");
		const enumValues = list(param, "EnumValues");
		const itemType = text(param, "ItemType");
		let schema: Record<string, unknown>;
		if (jsonSchema) {
			let parsed: unknown;
			try {
				parsed = JSON.parse(jsonSchema);
			} catch (err) {
				throw new Error(`${file}: JsonSchema of ${name}.${paramName} is not JSON (${err instanceof Error ? err.message : String(err)})`);
			}
			schema = parsed && typeof parsed === "object" && !Array.isArray(parsed) ? (parsed as Record<string, unknown>) : { type };
		} else if (enumValues && enumValues.length > 0) {
			schema = { type: "string", enum: enumValues };
		} else if (type === "array") {
			schema = itemType ? { type: "array", items: { type: itemType } } : { type: "array" };
		} else {
			schema = { type };
		}
		const description = text(param, "Description");
		if (description) schema.description = description;
		properties[paramName] = schema;
		if (flag(param, "Required")) required.push(paramName);
	}

	const details = text(tool, "Details");
	const tags = list(tool, "Tags");
	const title = text(tool, "Title");
	const readOnly = flag(tool, "ReadOnly");
	const destructive = flag(tool, "Destructive");
	const idempotent = flag(tool, "Idempotent");
	const annotations = {
		...(title && { title }),
		...(readOnly !== undefined && { readOnlyHint: readOnly }),
		...(destructive !== undefined && { destructiveHint: destructive }),
		...(idempotent !== undefined && { idempotentHint: idempotent }),
	};
	return {
		name,
		description: text(tool, "Description") ?? "",
		...(details && { details }),
		inputSchema: { type: "object", properties, ...(required.length > 0 && { required }) },
		...(tags && tags.length > 0 && { tags }),
		...(Object.keys(annotations).length > 0 && { annotations }),
	};
}

const reconstructions = new Map<string, UnityToolReconstruction>();

/**
 * The Unity Editor tools as the plugin under `editorDir` would report them.
 * The sources are read once per process and directory.
 */
export function reconstructUnityTools(editorDir: string = pluginEditorDir): UnityToolReconstruction {
	const key = path.resolve(editorDir);
	const known = reconstructions.get(key);
	if (known) return known;

	const declarations: Declarations = { tools: [], consts: new Map(), typeFiles: new Map() };
	for (const file of listCsFiles(key)) {
		const relative = path.relative(key, file).split(path.sep).join("/");
		try {
			readDeclarations(compiledCode(fs.readFileSync(file, "utf8").replace(/\r\n/g, "\n")), relative, declarations);
		} catch (err) {
			throw new Error(`${relative}: ${err instanceof Error ? err.message : String(err)}`);
		}
	}
	const evaluate = new ConstantEvaluator(declarations);
	const byName = new Map<string, UnityToolMetadata[]>();
	for (const declaration of declarations.tools) {
		const tool = toolMetadata(declaration, evaluate);
		byName.set(tool.name, [...(byName.get(tool.name) ?? []), tool]);
	}
	const reconstruction: UnityToolReconstruction = {
		tools: [...byName.values()].filter((declared) => declared.length === 1).map((declared) => declared[0]),
		ambiguous: [...byName].filter(([, declared]) => declared.length > 1).map(([name]) => name),
	};
	reconstructions.set(key, reconstruction);
	return reconstruction;
}

// ---------------------------------------------------------------------------
// Measuring through the server core
// ---------------------------------------------------------------------------

/** A bridge that answers as a connected editor whose tool registry is `tools`. It opens no socket. */
class ScriptedBridge extends UnityBridge {
	constructor(projectPath: string, private readonly tools: UnityToolMetadata[]) {
		super({ projectPath });
	}

	override get isConnected(): boolean {
		return true;
	}

	override takeEagerTools(): unknown {
		return { tools: this.tools };
	}

	override async send(message: Record<string, unknown>): Promise<unknown> {
		if (message.type === "_get_tools_metadata") return { tools: this.tools };
		throw new Error(`tool-size: the scripted editor has no answer for '${String(message.type)}'`);
	}
}

/** Runs `use` against an MCP session of the real core, started with `profile` and the reconstructed Unity tools. */
async function withSession<T>(profile: string, use: (client: Client) => Promise<T>): Promise<T> {
	// A project folder that does not exist: nothing on this machine is read, bound or dialled.
	const projectPath = path.join(os.tmpdir(), "unity-mcp-tool-size", "no-project");
	const bridge = new ScriptedBridge(projectPath, reconstructUnityTools().tools);
	const core = createUnityMcpCore({
		bridge,
		version: "0.0.0",
		disabledTools: new Set(),
		profileSpec: profile,
		log: () => {},
		explicitProjectPath: () => projectPath,
	});
	const session = core.createSession({ id: "tool-size", rootsOnInitialize: false });
	const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
	const client = new Client({ name: "tool-size", version: "0.0.0" });
	try {
		await session.server.connect(serverSide);
		await client.connect(clientSide);
		return await use(client);
	} finally {
		await client.close().catch(() => {});
		await session.close();
		core.dispose();
		bridge.destroy();
	}
}

export interface ToolSize {
	name: string;
	/** UTF-8 bytes of this tool's compact JSON. */
	bytes: number;
}

function largestFirst(entries: ReadonlyArray<{ name: string }>): ToolSize[] {
	return entries
		.map((entry) => ({ name: entry.name, bytes: jsonBytes(entry) }))
		.sort((a, b) => b.bytes - a.bytes || (a.name < b.name ? -1 : 1));
}

export interface ToolListSize {
	profile: string;
	/** The advertised tools as the tools/list result carries them: name, description, inputSchema and annotations. */
	tools: Tool[];
	count: number;
	/** UTF-8 bytes of the compact JSON of the tools/list result, `{"tools":[…]}`. */
	bytes: number;
	/** Every advertised tool, largest first. */
	perTool: ToolSize[];
}

/** What tools/list answers under a UNITY_MCP_PROFILE value ("full", "core", or tags and tool names), and how large it is. */
export async function measureToolList(profile = "full"): Promise<ToolListSize> {
	// ResultSchema keeps every field as the server sent it; the typed listTools() would re-shape the tools.
	const result = await withSession(profile, (client) => client.request({ method: "tools/list" }, ResultSchema));
	const tools = result.tools as Tool[];
	return { profile, tools, count: tools.length, bytes: jsonBytes({ tools }), perTool: largestFirst(tools) };
}

export interface ListingSize {
	/** Tools in the listing. */
	count: number;
	/** UTF-8 bytes of the listing's compact JSON. */
	bytes: number;
	/** Every listed entry, largest first. */
	perTool: ToolSize[];
}

/**
 * The answer to unity_list_tools with no filter: every tool with its
 * one-sentence summary, by default under the default profile, where the
 * hidden tools carry advertised:false and the answer a hint. The call passes
 * includePipeline:false, because com.unity.pipeline commands belong to the
 * editor's package, not to this server.
 */
export async function measureSummaryListing(profile: string = DEFAULT_PROFILE): Promise<ListingSize> {
	const answer = await withSession(profile, (client) => client.callTool({ name: "unity_list_tools", arguments: { includePipeline: false } }));
	const text = (answer.content as Array<{ type: string; text?: string }>).map((block) => block.text ?? "").join("");
	if (answer.isError) throw new Error(`unity_list_tools failed: ${text}`);
	// Re-serialised, so UNITY_MCP_PRETTY_RESULTS in the environment does not change the number.
	const listing = JSON.parse(text) as { tools: Array<{ name: string }> };
	return { count: listing.tools.length, bytes: jsonBytes(listing), perTool: largestFirst(listing.tools) };
}

// ---------------------------------------------------------------------------
// CLI
// ---------------------------------------------------------------------------

async function main(): Promise<void> {
	const number = (value: number) => String(value).replace(/\B(?=(\d{3})+(?!\d))/g, ",");
	const full = await measureToolList("full");
	const core = await measureToolList("core");
	const listing = await measureSummaryListing();
	for (const size of [full, core]) {
		console.log(`${size.profile.padEnd(5)} ${String(size.count).padStart(3)} tools ${number(size.bytes).padStart(9)} bytes  about ${number(approxTokens(size.bytes))} tokens`);
	}
	console.log(`unity_list_tools summary listing (${DEFAULT_PROFILE} profile): ${listing.count} tools, ${number(listing.bytes)} bytes`);
	console.log("Largest tools:");
	for (const tool of full.perTool.slice(0, 15)) console.log(`${number(tool.bytes).padStart(8)}  ${tool.name}`);
	const { ambiguous } = reconstructUnityTools();
	if (ambiguous.length > 0) console.log(`Declared twice in one build, so in no list: ${ambiguous.join(", ")}`);
}

const invokedDirectly = (() => {
	const entry = process.argv[1];
	if (!entry) return false;
	const a = path.resolve(entry);
	const b = fileURLToPath(import.meta.url);
	return process.platform === "win32" ? a.toLowerCase() === b.toLowerCase() : a === b;
})();

if (invokedDirectly) {
	main().catch((err) => {
		console.error(err instanceof Error ? (err.stack ?? err.message) : String(err));
		process.exitCode = 1;
	});
}
