import "./test-temp.js";
import assert from "node:assert/strict";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { McpError } from "@modelcontextprotocol/sdk/types.js";
import {
	BUILTIN_PROMPTS,
	isSafePromptFileName,
	loadProjectPrompts,
	parsePromptMarkdown,
	PROJECT_PROMPTS_SUBDIR,
	PromptRegistry,
	renderProjectPrompt,
	resolvePromptProjectRoot,
} from "./prompts.js";
import { validateListToolsArgs } from "./tool-catalog.js";

const here =path.dirname(fileURLToPath(import.meta.url));
const toolsMd = fs.readFileSync(path.join(here, "..", "skills", "unity-mcp", "references", "tools.md"), "utf8");

/** Tool name → actions, from the generated reference (no actions listed = undefined). */
function referenceTools(): Map<string, Set<string> | undefined> {
	const tools = new Map<string, Set<string> | undefined>();
	for (const line of toolsMd.split("\n")) {
		const m = /^\| `(unity_\w+)` \|/.exec(line);
		if (!m) continue;
		const actionsPart = /Actions: (.*) \|$/.exec(line);
		const actions = actionsPart ? new Set([...actionsPart[1].matchAll(/`(\w+)`/g)].map((x) => x[1])) : undefined;
		tools.set(m[1], actions);
	}
	return tools;
}

const SAMPLE_VALUES: Record<string, string> = {
	durationSeconds: "12",
	captureEvery: "4",
	maxIterations: "5",
	filterType: "assembly",
	capture: "true",
	confirm: "true",
	prefabPath: "Assets/Prefabs/Player.prefab",
};

/** Every builtin rendered minimally (required args only) and fully. */
function allRenderings(): Array<{ name: string; text: string }> {
	const out: Array<{ name: string; text: string }> = [];
	for (const p of BUILTIN_PROMPTS) {
		const required: Record<string, string> = {};
		const full: Record<string, string> = {};
		for (const a of p.arguments) {
			const v = SAMPLE_VALUES[a.name] ?? `Sample ${a.name}`;
			full[a.name] = v;
			if (a.required) required[a.name] = v;
		}
		out.push({ name: p.name, text: p.render(required) });
		out.push({ name: p.name, text: p.render(full) });
	}
	return out;
}

test("built-in prompts: expected names, kebab-case, typed arguments", () => {
	const byName = new Map(BUILTIN_PROMPTS.map((p) => [p.name, p]));
	assert.deepEqual([...byName.keys()].sort(), [
		"diagnose-connection",
		"fix-compile-errors",
		"perf-snapshot",
		"playtest",
		"prefab-safe-edit",
		"safe-bulk-edit",
		"scene-overview",
		"verify-change",
	]);
	for (const p of BUILTIN_PROMPTS) {
		assert.match(p.name, /^[a-z]+(-[a-z]+)*$/);
		assert.ok(p.description.length > 40, `${p.name} needs a real description`);
		for (const a of p.arguments) {
			assert.equal(typeof a.required, "boolean", `${p.name}.${a.name} required flag`);
			assert.ok(a.description && a.description.length > 5, `${p.name}.${a.name} needs a description`);
		}
	}
	const args = (name: string) => byName.get(name)!.arguments.map((a) => [a.name, a.required]);
	assert.deepEqual(args("playtest"), [["goal", true], ["until", false], ["durationSeconds", false], ["captureEvery", false]]);
	assert.deepEqual(args("verify-change"), [["testFilter", false], ["filterType", false], ["files", false]]);
	assert.deepEqual(args("safe-bulk-edit"), [["change", true], ["targets", false], ["confirm", false]]);
	assert.deepEqual(args("prefab-safe-edit"), [["prefabPath", true], ["change", true]]);
	assert.deepEqual(args("fix-compile-errors"), [["maxIterations", false], ["focus", false]]);
});

test("built-in prompts: rendering substitutes and validates arguments", () => {
	const reg = new PromptRegistry(() => null);
	const play = reg.get("playtest", { goal: "the boss dies", until: "Boss.Health lessThan 1", durationSeconds: "20", captureEvery: "5" });
	const text = (play.messages[0].content as { text: string }).text;
	assert.equal(play.messages[0].role, "user");
	assert.match(text, /Goal: the boss dies/);
	assert.match(text, /"Boss\.Health lessThan 1"/);
	assert.match(text, /timeoutSeconds:20,/);
	assert.match(text, /for t in \[5, 10, 15, 20\]/);
	assert.match(text, /set_auto_tick", mode:"auto"/, "teardown restores auto-tick");
	assert.doesNotMatch(text, /unity_focus_editor \{/, "never instructs a focus steal");
	assert.doesNotMatch(text, /undefined|NaN|\$\{/);

	// Optional steps vanish without leaving numbering gaps.
	const plain = (reg.get("playtest", { goal: "smoke", captureEvery: "" }).messages[0].content as { text: string }).text;
	assert.doesNotMatch(plain, /Periodic captures/);
	const numbers = [...plain.matchAll(/^(\d+)\. /gm)].map((m) => Number(m[1]));
	assert.deepEqual(numbers, numbers.map((_, i) => i + 1));

	const verify = (reg.get("verify-change", { testFilter: "Inventory", filterType: "category" }).messages[0].content as { text: string }).text;
	assert.match(verify, /filter:"Inventory", filterType:"category"/);

	assert.throws(() => reg.get("playtest", {}), (e: unknown) => e instanceof McpError && /goal/.test(e.message));
	assert.throws(() => reg.get("playtest", { goal: "x", durationSeconds: "ten" }), McpError);
	assert.throws(() => reg.get("playtest", { goal: "x", durationSeconds: "9999" }), McpError);
	assert.throws(() => reg.get("verify-change", { filterType: "bogus" }), McpError);
	assert.throws(() => reg.get("no-such-prompt"), McpError);
});

test("built-in prompts only mention tools and actions that exist", () => {
	const tools = referenceTools();
	assert.ok(tools.size > 40, "tools.md parsed");
	for (const { name, text } of allRenderings()) {
		for (const m of text.matchAll(/\bunity_[a-z_]+\b/g)) {
			const tool = m[0];
			assert.ok(tools.has(tool), `prompt ${name} mentions unknown tool ${tool}`);
		}
		const pairs = [
			...[...text.matchAll(/\b(unity_[a-z_]+) \{action:"(\w+)"/g)].map((m) => [m[1], m[2]]),
			...[...text.matchAll(/tool:"([a-z_]+)", params:\{action:"(\w+)"/g)].map((m) => [`unity_${m[1]}`, m[2]]),
		];
		for (const [tool, action] of pairs) {
			const known = tools.get(tool);
			if (!known) continue; // tool documents no action list
			assert.ok(known.has(action), `prompt ${name}: ${tool} has no action '${action}'`);
		}
	}
});

// A listing returns one-line summaries, so advice that ends in unity_call names the lookup that returns the parameters.
test("built-in prompts: unity_list_tools calls take its parameters, and the missing-tool advice ends in the schema lookup", () => {
	let calls = 0;
	for (const { name, text } of allRenderings()) {
		for (const m of text.matchAll(/unity_list_tools \{([^}]*)\}/g)) {
			calls += 1;
			const keys = [...m[1].matchAll(/(\w+):/g)].map((k) => k[1]);
			assert.ok(validateListToolsArgs(Object.fromEntries(keys.map((k) => [k, null]))).ok, `prompt ${name}: unity_list_tools {${m[1]}}`);
		}
	}
	assert.ok(calls >= 3, `${calls} unity_list_tools calls found`);
	const diagnose = allRenderings().filter((r) => r.name === "diagnose-connection");
	assert.ok(diagnose.length > 0);
	for (const { text } of diagnose) {
		assert.match(text, /unity_list_tools \{query:"<word>"\} finds the tool \(one-line summaries\), unity_list_tools \{tools:\["<name>"\], includeSchemas:true\} returns its parameters, then unity_call \{tool, params\}/);
		assert.doesNotMatch(text, /unity_list_tools \{compact:true\}/);
	}
});

test("isSafePromptFileName rejects traversal, separators, dotfiles and non-.md", () => {
	assert.equal(isSafePromptFileName("review.md"), true);
	assert.equal(isSafePromptFileName("Review-2.MD"), true);
	for (const bad of ["../evil.md", "..\\evil.md", "sub/x.md", "sub\\x.md", ".hidden.md", "notes.txt", "x.md.bak", ".md", "a..b.md", "/abs.md", "C:\\x.md"]) {
		assert.equal(isSafePromptFileName(bad), false, bad);
	}
});

test("parsePromptMarkdown reads frontmatter, arguments and placeholders", () => {
	const parsed = parsePromptMarkdown(
		[
			"---",
			"name: spawn-wave",
			'description: "Spawn a test wave: quick"',
			"arguments:",
			"  - name: count",
			"    description: How many enemies",
			"    required: true",
			"  - name: prefab",
			"    description: 'Enemy prefab path'",
			"---",
			"Spawn {{count}} of {{ prefab }} near {{spot}}.",
		].join("\r\n"),
		"wave.md",
	);
	assert.ok(parsed.prompt, parsed.error);
	const p = parsed.prompt!;
	assert.equal(p.name, "spawn-wave");
	assert.equal(p.description, "Spawn a test wave: quick");
	assert.deepEqual(p.arguments, [
		{ name: "count", description: "How many enemies", required: true },
		{ name: "prefab", description: "Enemy prefab path", required: false },
		{ name: "spot", required: false },
	]);
	assert.equal(renderProjectPrompt(p, { count: "5", prefab: "Assets/E.prefab" }), "Spawn 5 of Assets/E.prefab near .");
	assert.throws(() => renderProjectPrompt(p, { prefab: "x" }), (e: unknown) => e instanceof McpError && /count/.test(e.message));

	// No frontmatter: the file name is the prompt name.
	assert.equal(parsePromptMarkdown("Just do {{thing}}", "my_prompt.md").prompt?.name, "my_prompt");

	assert.match(parsePromptMarkdown("---\nname: x\nno end", "x.md").error!, /not closed/);
	assert.match(parsePromptMarkdown("---\nname: ../evil\n---\nbody", "x.md").error!, /invalid prompt name/);
	assert.match(parsePromptMarkdown("---\nname: ok\n---\n   ", "x.md").error!, /empty/);
	assert.match(parsePromptMarkdown("---\narguments:\n  - name: bad-name\n---\nb", "x.md").error!, /invalid argument/);
});

test("loadProjectPrompts: missing dir, filtering, duplicates, symlink escape", (t) => {
	const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-prompts-"));
	t.after(() => fs.rmSync(tmp, { recursive: true, force: true }));

	assert.deepEqual(loadProjectPrompts(path.join(tmp, "nope")), { prompts: [], warnings: [] });

	const dir = path.join(tmp, "proj", PROJECT_PROMPTS_SUBDIR);
	fs.mkdirSync(dir, { recursive: true });
	fs.writeFileSync(path.join(dir, "a.md"), "---\nname: alpha\ndescription: A\n---\nAlpha {{x}}");
	fs.writeFileSync(path.join(dir, "b.md"), "---\nname: alpha\n---\nDuplicate");
	fs.writeFileSync(path.join(dir, "c.txt"), "not a prompt");
	fs.writeFileSync(path.join(dir, "broken.md"), "---\nname: x\n");
	fs.writeFileSync(path.join(tmp, "outside.md"), "secret {{y}}");
	let linked = false;
	try {
		fs.symlinkSync(path.join(tmp, "outside.md"), path.join(dir, "link.md"), "file");
		linked = true;
	} catch {
		// Symlinks need privileges on Windows — the escape check is then untestable here.
	}

	const { prompts, warnings } = loadProjectPrompts(dir);
	assert.deepEqual(prompts.map((p) => p.name), ["alpha"]);
	assert.ok(warnings.some((w) => /duplicate prompt name 'alpha'/.test(w)));
	assert.ok(warnings.some((w) => /broken\.md/.test(w)));
	if (linked) assert.ok(warnings.some((w) => /link\.md: resolves outside/.test(w)));
});

test("PromptRegistry merges project prompts; built-in names win", (t) => {
	const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-prompts-"));
	t.after(() => fs.rmSync(tmp, { recursive: true, force: true }));
	const dir = path.join(tmp, PROJECT_PROMPTS_SUBDIR);
	fs.mkdirSync(dir, { recursive: true });
	fs.writeFileSync(path.join(dir, "playtest.md"), "Shadowed");
	fs.writeFileSync(path.join(dir, "review.md"), "---\ndescription: Review {{area}}\narguments:\n  - name: area\n    required: true\n---\nReview the {{area}} code.");

	const logs: string[] = [];
	let root: string | null = null;
	const reg = new PromptRegistry(() => root, (m) => logs.push(m));
	assert.equal(reg.list().length, BUILTIN_PROMPTS.length, "unknown project → built-ins only");
	const emptySig = reg.signature();

	root = tmp;
	const names = reg.list().map((p) => p.name);
	assert.equal(names.filter((n) => n === "playtest").length, 1);
	assert.ok(names.includes("review"));
	assert.ok(logs.some((l) => /'playtest'.*shadowed/.test(l)));
	assert.notEqual(reg.signature(), emptySig, "signature tracks the project prompt set");

	const res = reg.get("review", { area: "inventory" });
	assert.equal((res.messages[0].content as { text: string }).text, "Review the inventory code.");
	assert.match((reg.get("playtest", { goal: "g" }).messages[0].content as { text: string }).text, /Goal: g/);

	reg.list();
	assert.equal(logs.filter((l) => /shadowed/.test(l)).length, 1, "warnings are logged once");
});

test("resolvePromptProjectRoot prefers pinned, then welcome, then a Unity workspace root", (t) => {
	const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "unity-mcp-root-"));
	t.after(() => fs.rmSync(tmp, { recursive: true, force: true }));
	const plain = path.join(tmp, "plain");
	const unity = path.join(tmp, "game");
	fs.mkdirSync(plain);
	fs.mkdirSync(path.join(unity, "Assets"), { recursive: true });
	fs.mkdirSync(path.join(unity, "ProjectSettings"));

	assert.equal(resolvePromptProjectRoot({}), null);
	assert.equal(resolvePromptProjectRoot({ workspaceRoots: [plain] }), null);
	assert.equal(resolvePromptProjectRoot({ workspaceRoots: [plain, unity] }), path.resolve(unity));
	assert.equal(resolvePromptProjectRoot({ welcomeProject: plain, workspaceRoots: [unity] }), path.resolve(plain));
	assert.equal(resolvePromptProjectRoot({ explicitProject: unity, welcomeProject: plain }), path.resolve(unity));

	fs.mkdirSync(path.join(plain, PROJECT_PROMPTS_SUBDIR), { recursive: true });
	assert.equal(resolvePromptProjectRoot({ workspaceRoots: [plain, unity] }), path.resolve(plain), "a root with .unity-mcp/prompts counts");
});
