/**
 * MCP prompts: built-in, verified Unity workflows plus project prompts.
 *
 * Built-ins encode the workflows the unity-mcp skill (skills/unity-mcp/SKILL.md)
 * prescribes — compile ground truth, console cursors, server-side waits,
 * transactional batches — as step-by-step instructions with concrete tool
 * calls. prompts.test.ts checks every unity_* tool (and tool+action pair) they
 * mention against the generated tool reference, so they cannot silently drift.
 *
 * Project prompts are Markdown files in <project>/.unity-mcp/prompts/*.md with
 * a small YAML-like frontmatter (name, description, arguments) and {{arg}}
 * placeholders in the body. Built-in names win on collision.
 */

import * as fs from "node:fs";
import * as path from "node:path";
import { z } from "zod";
import {
	ErrorCode,
	McpError,
	type GetPromptResult,
	type Prompt,
	type PromptArgument,
} from "@modelcontextprotocol/sdk/types.js";

// ─── Built-in prompt definitions ──────────────────────────────

type RawArgs = Record<string, string | undefined>;

export interface PromptDefinition {
	name: string;
	title: string;
	description: string;
	arguments: PromptArgument[];
	/** Validates the raw string arguments and renders the user message text. */
	render(raw: RawArgs): string;
}

/**
 * Builds a prompt from a zod object of its arguments. MCP prompt arguments are
 * always strings on the wire, so numeric/boolean arguments use coercing or
 * enum schemas; descriptions and required-ness are derived from the schema.
 */
function definePrompt<S extends z.ZodRawShape>(def: {
	name: string;
	title: string;
	description: string;
	args: z.ZodObject<S>;
	render: (args: z.infer<z.ZodObject<S>>) => string;
}): PromptDefinition {
	const args: PromptArgument[] = Object.entries(def.args.shape).map(([name, schema]) => {
		const s = schema as z.ZodType;
		return {
			name,
			...(s.description ? { description: s.description } : {}),
			required: !s.safeParse(undefined).success,
		};
	});
	return {
		name: def.name,
		title: def.title,
		description: def.description,
		arguments: args,
		render(raw) {
			// Hosts send "" for an untouched optional field — treat it as absent.
			const cleaned: Record<string, string> = {};
			for (const [k, v] of Object.entries(raw ?? {})) {
				if (typeof v === "string" && v.trim().length > 0) cleaned[k] = v.trim();
			}
			const parsed = def.args.safeParse(cleaned);
			if (!parsed.success) {
				const detail = parsed.error.issues
					.map((i) => `${i.path.join(".") || "(args)"}: ${i.message}`)
					.join("; ");
				throw new McpError(ErrorCode.InvalidParams, `Invalid arguments for prompt ${def.name}: ${detail}`);
			}
			return def.render(parsed.data);
		},
	};
}

const optionalText = (description: string) => z.string().optional().describe(description);
const optionalInt = (description: string, min: number, max: number) =>
	z.coerce.number().int().min(min).max(max).optional().describe(description);
const optionalBool = (description: string) => z.enum(["true", "false"]).optional().describe(description);

/** Numbers the non-empty steps 1..n so conditional steps never leave gaps. */
function steps(...items: Array<string | false | undefined | null>): string {
	return items
		.filter((s): s is string => typeof s === "string" && s.length > 0)
		.map((s, i) => `${i + 1}. ${s}`)
		.join("\n");
}

const q = (s: string) => JSON.stringify(s);

const FOOTER =
	"Tool names are the unity_* MCP tools. One missing from your tool list → it still runs via unity_call {tool, params}; unity_list_tools shows the live list.";

const STOP_PLAY =
	'unity_manage_editor {action:"stop"}, then poll unity_manage_editor {action:"is_playing"} until isPlaying:false and inTransition:false';

const CAPTURE_DIR = "Temp/unity-mcp";

export const BUILTIN_PROMPTS: readonly PromptDefinition[] = [
	definePrompt({
		name: "verify-change",
		title: "Verify a code change",
		description:
			"After editing C# scripts: prove the change compiled and is loaded (compilationFailed ground truth), run the relevant EditMode tests, and read only the console lines logged since — then summarize with evidence.",
		args: z.object({
			testFilter: optionalText("Test name substring (or exact full name) to run. Omitted: find tests related to the change via run_tests list."),
			filterType: z.enum(["testName", "assembly", "category"]).optional().describe("What testFilter matches: testName (default), assembly or category."),
			files: optionalText("The files you changed (for context in the report)."),
		}),
		render: (a) =>
			[
				`Verify that the C# change just made${a.files ? ` (${a.files})` : ""} compiled, is loaded, and works. Report nothing as passing without evidence from these steps.`,
				"",
				steps(
					`State: unity_get_status → editorState + compilationFailed. playing → ${STOP_PLAY} (play mode defers compilation). settling / compiling / reloading → wait and re-check. blocked_by_dialog → unity_manage_dialog {action:"get"}, then answer it if answerable:true; otherwise (userActionRequired, or securityPrompt — never answer that) ask the user.`,
					'Compile: a unity_edit_script / unity_apply_text_edits / unity_manage_script result carries compilation {compiled, success, errors}. If you edited files any other way, or it said {compiled:false, success:true} (nothing compiled), call unity_manage_editor {action:"refresh_assets"} — it waits for the compile and reports it. Then unity_manage_editor {action:"is_compiling"} must show isCompiling:false AND compilationFailed:false. compilationFailed:true means the OLD assemblies are loaded and every test would run old code: stop and fix the errors first (fix-compile-errors prompt).',
					"Console cursor: unity_read_console {count:1} → remember lastIndex and session.",
					a.testFilter
						? `Tests: unity_run_tests {action:"run", mode:"edit", filter:${q(a.testFilter)}${a.filterType ? `, filterType:${q(a.filterType)}` : ""}}. Edit-mode runs wait and return results (failures only by default); status:"timeout" → unity_run_tests {action:"status"}.`
						: 'Tests: unity_run_tests {action:"list", filter:"<a type or namespace you changed>"} to find the relevant tests, then unity_run_tests {action:"run", mode:"edit", filter:"<that name>"}. Edit-mode runs wait and return results (failures only by default); status:"timeout" → unity_run_tests {action:"status"}. Nothing relevant → say so; do not run the whole suite unasked.',
					"New console output: unity_read_console {afterIndex:<lastIndex>, session:<session>, count:100} — only lines logged since step 3 (cursorReset:true = the console was cleared and you got the tail). New exceptions/errors are failures even when tests pass.",
					"Report in ≤ 8 lines: compile result, tests run/passed/failed (first failing test + message), new console errors/warnings, and what was NOT verified.",
				),
				"",
				FOOTER,
			].join("\n"),
	}),

	definePrompt({
		name: "playtest",
		title: "Playtest in play mode",
		description:
			"Enter play mode unattended, prove the game is actually running (frameCount advancing), wait server-side for a goal condition with a same-frame screenshot, read this session's console, then always stop and restore auto-tick.",
		args: z.object({
			goal: z.string().min(1).describe("What the playtest should show or verify, in words."),
			until: optionalText("Condition that means the goal is reached, e.g. 'GameManager.Instance.State equals GameOver' or 'Player transform.position.y lessThan -10'. Omitted: just run for durationSeconds."),
			durationSeconds: optionalInt("Max seconds of play time to wait (default 15, max 540).", 1, 540),
			captureEvery: optionalInt("Also save a Game view screenshot every N seconds of play time (max 6 captures).", 1, 540),
		}),
		render: (a) => {
			const d = a.durationSeconds ?? 15;
			const every = a.captureEvery;
			const times = every ? Array.from({ length: Math.min(6, Math.floor(d / every)) }, (_, i) => (i + 1) * every) : [];
			const dir = `${CAPTURE_DIR}/playtest`;
			return [
				`Playtest in the Unity Editor. Goal: ${a.goal}`,
				`The editor runs unfocused — never call unity_focus_editor. Captures go to ${dir}/ (project-relative; Temp/ is wiped when the editor quits).`,
				"",
				steps(
					`Preflight: unity_get_status → editorState ready, compilationFailed:false and sourceFreshness.fresh not false (otherwise you would play OLD code — fix errors / run unity_manage_editor {action:"refresh_assets"} first). Already playing → ${STOP_PLAY}.`,
					'unity_manage_editor {action:"set_auto_tick", mode:"always"} — full frame rate while unfocused. Restored in the teardown step.',
					"unity_read_console {count:1} → remember lastIndex and session.",
					'unity_manage_editor {action:"play"}, then unity_wait_for {condition:{member:"UnityEditor.EditorApplication.isPlaying", op:"equals", value:true}, timeoutSeconds:60}.',
					'Prove it runs, not frozen: unity_wait_for {condition:{member:"UnityEngine.Time.frameCount", op:"changed"}, timeoutSeconds:10}. Not met → the player loop is stalled: unity_manage_editor {action:"get_state"}, read the console, tear down, report.',
					times.length > 0 &&
						`Periodic captures, started before the main wait: for t in [${times.join(", ")}] call unity_wait_for {async:true, condition:{member:"UnityEngine.Time.unscaledTime", op:"greaterThan", value:t}, timeoutSeconds:${d + 30}, onMet:{capture:{view:"game", source:"screen", outputPath:"${dir}/t<t>s.png"}}} and keep each waitId; after the main wait collect them with unity_wait_for {action:"status", waitId}.`,
					a.until
						? `Main wait — turn ${q(a.until)} into a condition: static → {member:"Full.Type.Member", op, value}; instance → {findType:"Ns.Component", member:"Field.Sub", op, value} or {target:{hierarchyPath:"Root/Child"}, member, op, value}. Ops: equals, notEquals, greaterThan, lessThan, contains, changed. Public fields/properties only; unsure the member exists → unity_reflect {action:"get_member", typeName, memberName} first. Then unity_wait_for {condition:{…}, timeoutSeconds:${d}, tolerateMissing:true, onMet:{capture:{view:"game", source:"screen", outputPath:"${dir}/goal.png"}, pause:true}} — capture and pause happen in the frame the condition first holds. state "timeout" = goal NOT reached within ${d}s: a finding, not a tool error.`
						: `Main wait: unity_wait_for {condition:{member:"UnityEngine.Time.unscaledTime", op:"greaterThan", value:${d}}, timeoutSeconds:${d + 30}, onMet:{pause:true}}.`,
					'Look: unity_camera_capture {view:"game", source:"screen", maxResolution:768} — inline image of the current (paused) frame including overlay UI.',
					"Console: unity_read_console {afterIndex:<lastIndex>, session:<session>, count:100} — only this session's lines. Exceptions are failures.",
					`Teardown — ALWAYS, also after a failure above: ${STOP_PLAY}; then unity_manage_editor {action:"set_auto_tick", mode:"auto"}.`,
					`Report: goal reached or not (when, evidence), what the screenshot shows, errors/exceptions with their first stack line, capture file paths.`,
				),
				"",
				FOOTER,
			].join("\n");
		},
	}),

	definePrompt({
		name: "fix-compile-errors",
		title: "Fix compile errors",
		description:
			"Read the standing C# compile errors, verify APIs with reflect/docs instead of guessing, fix them with hash-guarded edits that wait for the compile, and loop until compilationFailed is false (bounded rounds).",
		args: z.object({
			maxIterations: optionalInt("Max edit→compile rounds before stopping to report (default 3, max 10).", 1, 10),
			focus: optionalText("A file, folder or assembly to fix first."),
		}),
		render: (a) => {
			const n = a.maxIterations ?? 3;
			return [
				`Fix the project's C# compile errors${a.focus ? `, starting with ${a.focus}` : ""}. At most ${n} edit→compile rounds; stop early and report if a round does not reduce the error count.`,
				"",
				steps(
					`unity_get_status. bridgeConnected:false with compileErrors → the editor is likely in Safe Mode (plugin not loaded): fix the listed files with your own file tools, then make it recompile as unity_get_status.safeMode.next says (Windows: unity_open_project {projectPath, refresh:true} for an editor unity-mcp launched; the user's own editor: ask them to click "Exit Safe Mode", or confirm:true with their OK), then unity_doctor. editorState playing → first ${STOP_PLAY} (play mode defers compilation).`,
					'Errors: unity_read_console {filter:"error", count:50} → entries like "Assets/X.cs(12,5): error CS0246: …". Group by file; fix the FIRST error of each file first — later ones are often cascades.',
					'Per file: unity_manage_script {action:"read", path, startLine, lineCount} around the line → note sha256. Unsure of an API → unity_reflect {action:"get_member", typeName:"UnityEngine.Rigidbody", memberName:"linearVelocity"} (exact live signatures, project types included — as of the last GOOD compile) or unity_docs {query:"Rigidbody.linearVelocity"} for semantics. Never guess member names; an obsolete-API error names its replacement.',
					"Edit: ONE call per file — unity_edit_script {path, oldString, newString, expectedSha256} (or unity_apply_text_edits {path, edits:[…], expectedSha256} for several spots). It waits for the compile and returns compilation {compiled, success, errors}. A sha mismatch means the file changed under you: re-read, never force.",
					'Verify the round: compilation.success:true → unity_manage_editor {action:"is_compiling"} must show compilationFailed:false. Otherwise the remaining errors are in compilation.errors → next round. A bridge error after a successful compile is the domain reload: transmitted:false (e.g. RECONNECT_TIMEOUT) → retry the call; resultKnown:false (CONNECTION_LOST, RESULT_UNKNOWN) → read the file (manage_script read) before editing again — the edit may already be in.',
					"Report: errors fixed (file:line → what changed), anything left with your best diagnosis, rounds used.",
				),
				"",
				FOOTER,
			].join("\n");
		},
	}),

	definePrompt({
		name: "diagnose-connection",
		title: "Diagnose the Unity connection",
		description:
			"unity_get_status + unity_doctor, then the prescribed fix per editor state or failure: dialogs, Safe Mode, ambiguous editors, stale port files, missing plugin, profile-hidden or client-hidden tools.",
		args: z.object({
			projectPath: optionalText("Unity project path, when known."),
			symptom: optionalText("What went wrong, e.g. an error message or 'tools missing'."),
		}),
		render: (a) => {
			const pp = a.projectPath ? ` {projectPath:${q(a.projectPath)}}` : "";
			return [
				`Diagnose why unity-mcp cannot reach or use the Unity Editor${a.symptom ? ` (symptom: ${a.symptom})` : ""}.`,
				'Reason only from tool output: a sandboxed shell may not see %TEMP%/unity-mcp.*.port or Library/, so never conclude "no editor" from ls and never suggest disabling the sandbox. Never call unity_focus_editor unless the user asks.',
				"",
				steps(
					`unity_get_status${pp} → bridgeConnected, editorState, compilationFailed, compileErrors, pluginVersion.`,
					`unity_doctor${pp} → work through each failing check in order, applying its fix; re-run unity_doctor after each fix.`,
					[
						"Then by case:",
						"- Unity not running → unity_open_project {projectPath} (first import sits in settling for a while).",
						"- settling / compiling / reloading → wait and re-check; the bridge retries by itself.",
						'- blocked_by_dialog → unity_manage_dialog {action:"get"}. answerable:false / userActionRequired → ask the user to answer it; securityPrompt:true (a package signature prompt) is a decision for the user, never answer it. Otherwise → {action:"answer", buttonIndex} chosen from what YOU changed (keep your edits → Save; scratch state → Don\'t Save; operation should not run → Cancel). A call that came back queued:true still runs after the dialog closes — do not re-send it (with jobId, wait for its result with unity_job {action:"wait", jobId}); a call refused at the dialog gate (EDITOR_BUSY, retryable:true) never ran — re-send it after answering.',
						'- stalled → unity_manage_dialog {action:"get"}; nothing there → ask the user to look at the editor.',
						"- Bridge down + compileErrors → Safe Mode, the plugin never loads: fix the .cs files with your file tools, then unity_open_project {projectPath, refresh:true} (Windows: an editor unity-mcp launched, or the user's own with confirm:true and their OK; otherwise the user clicks Exit Safe Mode), then unity_doctor.",
						"- AMBIGUOUS_EDITOR, no binding (several live editors) → set UNITY_PROJECT_PATH in the MCP server config to one of candidates[].project, restart the server.",
						"- Bound to another project than the live editors (AMBIGUOUS_EDITOR / EDITOR_NOT_RUNNING naming it; unity_get_status projectScope) → unity_open_project for the bound project, or restart the server with UNITY_PROJECT_PATH set to the project you want.",
						'- Hang, or "token mismatch" / "bad or missing handshake" → stale port file: run unity_doctor (or node bin/cli.cjs editors); the bridge deletes dead-pid port files itself. Never delete port files from a sandboxed or Git Bash shell — its ps may not see Unity.exe.',
						"- Plugin missing from the open project → unity_install_package {projectPath} (through unity_call if your tool list lacks it).",
						'- "Tool disabled / not found" → hidden by the tool profile (core by default) or a stale client list: unity_list_tools {query:"<word>"} finds the tool (one-line summaries), unity_list_tools {tools:["<name>"], includeSchemas:true} returns its parameters, then unity_call {tool, params}. Only TOOL_DISABLED is a real block (UNITY_MCP_DISABLED_TOOLS, or disabledTools in the project\'s ProjectSettings/UnityMCP.json).',
					].join("\n   "),
					"Report: root cause, what you fixed, what the user must do (if anything), and the final unity_get_status.",
				),
			].join("\n");
		},
	}),

	definePrompt({
		name: "scene-overview",
		title: "Scene overview",
		description:
			"Read-only tour of the open scene: open scenes and dirty state, paged hierarchy, cameras/lights/UI, an optional focus object's components, and a multi-angle capture — summarized in a few lines.",
		args: z.object({
			focus: optionalText("Name, hierarchy path or Unity Search query of an object to look at closely."),
			capture: optionalBool("Include a multi-angle screenshot (default true)."),
		}),
		render: (a) => {
			const capture = a.capture !== "false";
			return [
				`Give a concise overview of the open Unity scene${a.focus ? `, focused on ${a.focus}` : ""}. Read-only: change nothing.`,
				"",
				steps(
					'unity_manage_scene {action:"get_open_scenes"} → path, isDirty, rootCount per scene.',
					'unity_manage_scene {action:"get_hierarchy", maxDepth:2, pageSize:50} — page with page:2, 3… while roots remain; very large scenes → rootOnly:true first.',
					'Key objects: unity_find_scene_objects {query:"t:Camera"}, {query:"t:Light"}, {query:"t:Canvas"} (+ "t:EventSystem", "t:AudioListener" when relevant). Rows carry globalId + hierarchyPath — pass them back as target.',
					a.focus &&
						`Focus: unity_find_scene_objects {query:${q(a.focus)}} → unity_manage_gameobject {action:"get_components", target:"<globalId or hierarchyPath>"}; serialized values via unity_get_object_data {target, componentType:"<Component>"}.`,
					capture &&
						`Look: unity_capture_multi_angle {${a.focus ? 'names:["<focus object path>"], ' : ""}maxResolution:768} (needs renderers; a UI-only scene → unity_camera_capture {view:"game", maxResolution:768}).`,
					`Summarize in ≤ 15 lines: scenes + unsaved state, top-level structure (roots grouped by purpose), cameras and lights (type, key settings), UI, notable gaps (no camera, Canvas without EventSystem, disabled roots)${a.focus ? ", the focus object's components" : ""}. Quote object paths exactly as returned.`,
				),
				"",
				FOOTER,
			].join("\n");
		},
	}),

	definePrompt({
		name: "safe-bulk-edit",
		title: "Safe bulk edit (one Ctrl+Z)",
		description:
			"Plan a multi-object scene edit as a unity_batch, validate it with dryRun, confirm, apply it transactionally (all-or-nothing, one Undo step), and verify the result.",
		args: z.object({
			change: z.string().min(1).describe("The edit to make, e.g. 'set every point light's intensity to 2'."),
			targets: optionalText("Unity Search query selecting the objects, e.g. 't:Light' or 'path=/Level/Props'. Omitted: derive it from the change."),
			confirm: optionalBool("Show the plan and wait for an explicit yes before applying (default true)."),
		}),
		render: (a) => {
			const confirm = a.confirm !== "false";
			return [
				`Apply this bulk edit safely, as ONE undoable step: ${a.change}`,
				"",
				steps(
					`Targets: unity_find_scene_objects {query:${a.targets ? q(a.targets) : '"<Unity Search query: t:Light, name substring, path=/Root/X>"'}, pageSize:50} — page with page:2, 3… until empty. Keep each row's globalId (hierarchyPath in an unsaved scene). No hits → stop and ask.`,
					'Real names: dump ONE representative — unity_get_object_data {target:"<globalId>", componentType:"<Component>"} — and use the serialized property names it shows (m_Intensity, not "Intensity"). Never guess.',
					'Build operations [{id?, tool, params}] — max 200 per batch, Undo-able tools only: manage_gameobject (set_properties, add_component, remove_component, set_active, set_parent, create, destroy), manage_transform, manage_prefab (instantiate / revert / unpack). Example: {tool:"manage_gameobject", params:{action:"set_properties", target:"<globalId>", componentType:"Light", properties:{"m_Intensity":2}}}. Reference earlier results with "$<id>.object.globalId". NOT batchable: run_command, script edits, asset/material/texture creation, scene save/load, play mode, builds, packages.',
					"Dry run: unity_batch {operations, dryRun:true}. Fix every reported problem; repeat until clean.",
					confirm && "Show the user the plan — op count, the first ~10 target paths, the exact change — and wait for an explicit yes.",
					'Apply: unity_batch {operations, transactional:true, resultFields:{"<id>":["object.hierarchyPath"]}}. Any failing op rolls the whole batch back (reverted:true) — nothing changed; fix and return to the dry run.',
					"Verify: re-read 2–3 targets with the same unity_get_object_data call and confirm the new values; for visual changes add unity_capture_multi_angle {maxResolution:768}.",
					'Report: how many objects changed, how you verified, and that ONE Ctrl+Z in the editor reverts the whole edit (or unity_manage_undo {action:"undo"} when that tool is available). The scene is now unsaved — unity_manage_scene {action:"save"} only if the user wants.',
				),
				"",
				FOOTER,
			].join("\n");
		},
	}),

	definePrompt({
		name: "perf-snapshot",
		title: "Play-mode performance snapshot",
		description:
			"Measure play mode in the editor: frame timing, GC and memory at two points D seconds apart (deltas expose per-frame allocations and leaks), asset memory with the top textures, a screenshot — then concrete recommendations.",
		args: z.object({
			durationSeconds: optionalInt("Seconds between the two samples (default 10, max 300).", 1, 300),
			scenario: optionalText("What is being measured, e.g. 'the main menu' or 'level 3 with 50 enemies'."),
		}),
		render: (a) => {
			const d = a.durationSeconds ?? 10;
			const warm = 3;
			return [
				`Take a performance snapshot of play mode${a.scenario ? ` (${a.scenario})` : ""}. Numbers come from the EDITOR (editor overhead included): treat them as relative and say so; absolute numbers need a profiled development build.`,
				"",
				steps(
					"Preflight: unity_get_status → editorState ready, compilationFailed:false, sourceFreshness.fresh not false (else unity_manage_editor {action:\"refresh_assets\"} first).",
					'unity_manage_editor {action:"set_auto_tick", mode:"always"} — an unfocused editor otherwise ticks throttled and frame timings are meaningless.',
					"unity_read_console {count:1} → remember lastIndex and session.",
					`unity_manage_editor {action:"play"}; unity_wait_for {condition:{member:"UnityEditor.EditorApplication.isPlaying", op:"equals", value:true}, timeoutSeconds:60}; warm up: unity_wait_for {condition:{member:"UnityEngine.Time.unscaledTime", op:"greaterThan", value:${warm}}, timeoutSeconds:60}.`,
					'Sample A: unity_manage_profiler {action:"frame_timing"}, {action:"gc_info"}, {action:"memory_summary"}.',
					`unity_wait_for {condition:{member:"UnityEngine.Time.unscaledTime", op:"greaterThan", value:${warm + d}}, timeoutSeconds:${d + 60}}, then sample B with the same three calls.`,
					[
						'Assets: unity_manage_profiler {action:"asset_memory"} (per-category totals). Top 10 textures — unity_run_command with code:',
						"   return Resources.FindObjectsOfTypeAll<Texture>().OrderByDescending(t => UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t)).Take(10).Select(t => (UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t) / 1048576.0).ToString(\"F1\") + \" MB  \" + t.name + \"  \" + AssetDatabase.GetAssetPath(t)).ToArray();",
						"   (swap Texture for Mesh or AudioClip when those categories dominate).",
					].join("\n"),
					'unity_camera_capture {view:"game", source:"screen", maxResolution:768} — what was measured.',
					'unity_read_console {afterIndex:<lastIndex>, session:<session>, types:["error","warning"], count:50}.',
					`Teardown — ALWAYS: ${STOP_PLAY}; then unity_manage_editor {action:"set_auto_tick", mode:"auto"}.`,
					`Report a small table: fps and deltaTime (A → B), GC collectionCounts delta and monoUsedMB growth over ${d}s (steady growth = per-frame allocations), totalAllocatedMB / totalReservedMB, top assets. Then 3–5 recommendations tied to those numbers (e.g. gen0 collections climbing → hunt per-frame allocations in the Profiler's GC Alloc column; textures dominating → lower max size / compression via unity_manage_texture {action:"set_import_settings"}).`,
				),
				"",
				FOOTER,
			].join("\n");
		},
	}),

	definePrompt({
		name: "prefab-safe-edit",
		title: "Safe prefab asset edit",
		description:
			"Change a prefab ASSET without hand-editing YAML: inspect real serialized names, preview (dryRun / compile-only), apply via prefab contents, verify, and flag that asset writes are not Ctrl+Z-undoable.",
		args: z.object({
			prefabPath: z.string().min(1).describe("Prefab asset path, e.g. 'Assets/Prefabs/Player.prefab'."),
			change: z.string().min(1).describe("The change to make to the prefab."),
		}),
		render: (a) => {
			const p = q(a.prefabPath);
			return [
				`Edit the prefab asset ${a.prefabPath}: ${a.change}`,
				"Never hand-edit .prefab YAML while the editor is reachable.",
				"",
				steps(
					`Capabilities: unity_list_tools {tools:["manage_prefab"], includeSchemas:true} — newer plugins add get_contents / edit_contents actions.`,
					`Inspect: unity_manage_prefab {action:"get_contents", assetPath:${p}} when available, else unity_get_object_data {assetPath:${p}} (add componentType:"<Component>" for one component). Use the serialized names it shows; never guess.`,
					`Impact: unity_find_scene_objects {query:${q(`ref:${a.prefabPath}`)}} lists instances in open scenes; instance overrides can mask the change.`,
					[
						`Apply, previewing first:`,
						`- edit_contents available → unity_manage_prefab {action:"edit_contents", assetPath:${p}, …per its schema, dryRun:true}, check the preview, then repeat without dryRun.`,
						`- otherwise one unity_run_command — first with dryRun:true (compile only), then for real:`,
						`  var root = PrefabUtility.LoadPrefabContents(${p}); try { /* change */ PrefabUtility.SaveAsPrefabAsset(root, ${p}); } finally { PrefabUtility.UnloadPrefabContents(root); } return "saved";`,
						`  Verify unfamiliar APIs with unity_reflect {action:"get_member", typeName, memberName} before writing them.`,
					].join("\n   "),
					"Verify: repeat the inspect call and compare; for visual changes unity_capture_multi_angle {names:[\"<instance path>\"], maxResolution:768} when an instance is in the scene.",
					"Report: what changed, affected instances, and that prefab ASSET writes are NOT undoable with Ctrl+Z — revert through version control.",
				),
				"",
				FOOTER,
			].join("\n");
		},
	}),
];

const BUILTIN_BY_NAME = new Map(BUILTIN_PROMPTS.map((p) => [p.name, p]));

// ─── Project prompts (<project>/.unity-mcp/prompts/*.md) ──────

export const PROJECT_PROMPTS_SUBDIR = path.join(".unity-mcp", "prompts");
const MAX_PROMPT_FILES = 64;
const MAX_PROMPT_BYTES = 64 * 1024;
const PROMPT_NAME_RE = /^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/;
const ARG_NAME_RE = /^[A-Za-z_][A-Za-z0-9_]{0,63}$/;
const PLACEHOLDER_RE = /\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}/g;

export interface ProjectPrompt {
	name: string;
	title?: string;
	description?: string;
	arguments: PromptArgument[];
	body: string;
	file: string;
}

/**
 * A prompt file name is accepted only as a plain `<name>.md` entry of the
 * prompts directory itself: no separators, no `..`, no dotfiles.
 */
export function isSafePromptFileName(fileName: string): boolean {
	if (typeof fileName !== "string" || fileName.length < 4 || fileName.length > 128) return false;
	if (fileName.includes("/") || fileName.includes("\\") || fileName.includes("\0")) return false;
	if (fileName.startsWith(".") || fileName.includes("..")) return false;
	if (path.basename(fileName) !== fileName) return false;
	return fileName.toLowerCase().endsWith(".md");
}

function unquote(value: string): string {
	const v = value.trim();
	if (v.length >= 2 && ((v.startsWith('"') && v.endsWith('"')) || (v.startsWith("'") && v.endsWith("'")))) {
		const inner = v.slice(1, -1);
		if (v.startsWith('"')) {
			try {
				return JSON.parse(v) as string;
			} catch {
				return inner;
			}
		}
		return inner.replace(/''/g, "'");
	}
	return v;
}

function parseBool(value: string): boolean | undefined {
	const v = unquote(value).toLowerCase();
	if (v === "true" || v === "yes") return true;
	if (v === "false" || v === "no") return false;
	return undefined;
}

/**
 * Parses a prompt Markdown file. Frontmatter is a deliberately small YAML
 * subset — single-line `key: value` scalars plus an `arguments:` list of
 * `- name: x` items with indented `description:` / `required:` keys (or bare
 * `- x` items). Placeholders in the body that no argument declares become
 * optional arguments. Returns an error string instead of throwing.
 */
export function parsePromptMarkdown(text: string, fileName: string): { prompt?: ProjectPrompt; error?: string } {
	let src = text.replace(/^﻿/, "").replace(/\r\n?/g, "\n");
	const meta: Record<string, string> = {};
	const args: PromptArgument[] = [];

	if (src.startsWith("---\n")) {
		const end = src.indexOf("\n---", 4);
		if (end < 0) return { error: "frontmatter is not closed with ---" };
		const after = src.indexOf("\n", end + 4);
		const fm = src.slice(4, end);
		src = after < 0 ? "" : src.slice(after + 1);

		let inArgs = false;
		let current: PromptArgument | null = null;
		for (const rawLine of fm.split("\n")) {
			if (!rawLine.trim() || rawLine.trimStart().startsWith("#")) continue;
			const indented = /^\s/.test(rawLine);
			const line = rawLine.trim();
			if (!indented) {
				inArgs = false;
				current = null;
				const m = /^([A-Za-z_][\w-]*)\s*:\s*(.*)$/.exec(line);
				if (!m) return { error: `cannot parse frontmatter line: ${line}` };
				const [, key, value] = m;
				if (key === "arguments") {
					inArgs = true;
					if (value.trim() && value.trim() !== "[]") return { error: "arguments must be a list of '- name: …' items" };
					continue;
				}
				meta[key] = unquote(value);
				continue;
			}
			if (!inArgs) return { error: `unexpected indented line: ${line}` };
			if (line.startsWith("- ")) {
				const item = line.slice(2).trim();
				const kv = /^([A-Za-z_][\w-]*)\s*:\s*(.*)$/.exec(item);
				current = { name: "" };
				args.push(current);
				if (kv) {
					if (kv[1] === "name") current.name = unquote(kv[2]);
					else if (kv[1] === "description") current.description = unquote(kv[2]);
					else if (kv[1] === "required") current.required = parseBool(kv[2]);
				} else {
					current.name = unquote(item);
				}
				continue;
			}
			const kv = /^([A-Za-z_][\w-]*)\s*:\s*(.*)$/.exec(line);
			if (!kv || !current) return { error: `cannot parse argument line: ${line}` };
			if (kv[1] === "name") current.name = unquote(kv[2]);
			else if (kv[1] === "description") current.description = unquote(kv[2]);
			else if (kv[1] === "required") current.required = parseBool(kv[2]);
		}
	}

	const name = meta.name ?? fileName.replace(/\.md$/i, "");
	if (!PROMPT_NAME_RE.test(name)) return { error: `invalid prompt name '${name}' (letters, digits, - and _; max 64)` };

	const seen = new Set<string>();
	for (const arg of args) {
		if (!ARG_NAME_RE.test(arg.name)) return { error: `invalid argument name '${arg.name}'` };
		if (seen.has(arg.name)) return { error: `duplicate argument '${arg.name}'` };
		seen.add(arg.name);
		arg.required = arg.required === true;
		if (!arg.description) delete arg.description;
	}
	for (const m of src.matchAll(PLACEHOLDER_RE)) {
		if (!seen.has(m[1])) {
			seen.add(m[1]);
			args.push({ name: m[1], required: false });
		}
	}

	const body = src.trim();
	if (!body) return { error: "prompt body is empty" };
	return {
		prompt: {
			name,
			...(meta.title ? { title: meta.title } : {}),
			...(meta.description ? { description: meta.description } : {}),
			arguments: args,
			body,
			file: fileName,
		},
	};
}

/** Substitutes {{arg}} placeholders; a missing required argument is an InvalidParams error. */
export function renderProjectPrompt(prompt: ProjectPrompt, raw: RawArgs): string {
	const values: Record<string, string> = {};
	for (const [k, v] of Object.entries(raw ?? {})) if (typeof v === "string") values[k] = v;
	const missing = prompt.arguments.filter((a) => a.required && !(values[a.name] ?? "").trim()).map((a) => a.name);
	if (missing.length > 0) {
		throw new McpError(ErrorCode.InvalidParams, `Prompt ${prompt.name} requires: ${missing.join(", ")}`);
	}
	return prompt.body.replace(PLACEHOLDER_RE, (_, key: string) => values[key] ?? "");
}

/**
 * Reads every `*.md` prompt in `dir`. A missing directory is not an error.
 * Files are read only when they are regular files whose real path stays inside
 * the directory (a symlink pointing elsewhere is skipped); oversized or
 * malformed files and duplicate names are skipped with a warning.
 */
export function loadProjectPrompts(dir: string): { prompts: ProjectPrompt[]; warnings: string[] } {
	const prompts: ProjectPrompt[] = [];
	const warnings: string[] = [];
	let realDir: string;
	let entries: string[];
	try {
		realDir = fs.realpathSync(dir);
		if (!fs.statSync(realDir).isDirectory()) return { prompts, warnings };
		entries = fs.readdirSync(realDir).sort();
	} catch {
		return { prompts, warnings };
	}

	const names = new Set<string>();
	let considered = 0;
	for (const entry of entries) {
		if (!isSafePromptFileName(entry)) continue;
		if (++considered > MAX_PROMPT_FILES) {
			warnings.push(`more than ${MAX_PROMPT_FILES} prompt files in ${dir}; the rest are ignored`);
			break;
		}
		const full = path.join(realDir, entry);
		let text: string;
		try {
			const real = fs.realpathSync(full);
			const rel = path.relative(realDir, real);
			if (!rel || rel.startsWith("..") || path.isAbsolute(rel)) {
				warnings.push(`${entry}: resolves outside the prompts directory — skipped`);
				continue;
			}
			const st = fs.statSync(real);
			if (!st.isFile()) continue;
			if (st.size > MAX_PROMPT_BYTES) {
				warnings.push(`${entry}: larger than ${MAX_PROMPT_BYTES} bytes — skipped`);
				continue;
			}
			text = fs.readFileSync(real, "utf8");
		} catch (err) {
			warnings.push(`${entry}: ${err instanceof Error ? err.message : String(err)}`);
			continue;
		}
		const parsed = parsePromptMarkdown(text, entry);
		if (!parsed.prompt) {
			warnings.push(`${entry}: ${parsed.error}`);
			continue;
		}
		if (names.has(parsed.prompt.name)) {
			warnings.push(`${entry}: duplicate prompt name '${parsed.prompt.name}' — skipped`);
			continue;
		}
		names.add(parsed.prompt.name);
		prompts.push(parsed.prompt);
	}
	return { prompts, warnings };
}

function isUnityProjectDir(dir: string): boolean {
	try {
		return fs.statSync(path.join(dir, "Assets")).isDirectory() && fs.statSync(path.join(dir, "ProjectSettings")).isDirectory();
	} catch {
		return false;
	}
}

function hasPromptsDir(dir: string): boolean {
	try {
		return fs.statSync(path.join(dir, PROJECT_PROMPTS_SUBDIR)).isDirectory();
	} catch {
		return false;
	}
}

/**
 * Which project's `.unity-mcp/prompts` to serve, in the bridge's own order of
 * authority: the pinned project (UNITY_PROJECT_PATH), the project the
 * connected editor reported in its welcome, then the first host workspace root
 * that is a Unity project or carries a `.unity-mcp/prompts` folder. Null when
 * nothing is known yet — only built-ins are listed then.
 */
export function resolvePromptProjectRoot(opts: {
	explicitProject?: string | null;
	welcomeProject?: string | null;
	workspaceRoots?: readonly string[];
}): string | null {
	if (opts.explicitProject) return path.resolve(opts.explicitProject);
	if (opts.welcomeProject) return path.resolve(opts.welcomeProject);
	for (const root of opts.workspaceRoots ?? []) {
		if (isUnityProjectDir(root) || hasPromptsDir(root)) return path.resolve(root);
	}
	return null;
}

// ─── Registry ─────────────────────────────────────────────────

/**
 * Serves built-in + project prompts. Project files are re-read on every
 * list/get (they are tiny), so edits show up without a restart.
 */
export class PromptRegistry {
	private readonly warned = new Set<string>();

	constructor(
		private readonly projectRoot: () => string | null,
		private readonly log: (msg: string) => void = () => {},
	) {}

	/** Project prompts after dropping names that collide with a built-in. */
	projectPrompts(): ProjectPrompt[] {
		const root = this.projectRoot();
		if (!root) return [];
		const dir = path.join(root, PROJECT_PROMPTS_SUBDIR);
		const { prompts, warnings } = loadProjectPrompts(dir);
		for (const w of warnings) this.warnOnce(`Project prompts (${dir}): ${w}`);
		return prompts.filter((p) => {
			if (!BUILTIN_BY_NAME.has(p.name)) return true;
			this.warnOnce(`Project prompt '${p.name}' (${p.file}) is shadowed by the built-in prompt of that name — rename it.`);
			return false;
		});
	}

	list(): Prompt[] {
		const builtins: Prompt[] = BUILTIN_PROMPTS.map((p) => ({
			name: p.name,
			title: p.title,
			description: p.description,
			arguments: p.arguments,
		}));
		const project: Prompt[] = this.projectPrompts().map((p) => ({
			name: p.name,
			...(p.title ? { title: p.title } : {}),
			description: p.description ?? `Project prompt (${PROJECT_PROMPTS_SUBDIR.replace(/\\/g, "/")}/${p.file})`,
			arguments: p.arguments,
		}));
		return [...builtins, ...project];
	}

	get(name: string, args: RawArgs = {}): GetPromptResult {
		const builtin = BUILTIN_BY_NAME.get(name);
		if (builtin) {
			return {
				description: builtin.description,
				messages: [{ role: "user", content: { type: "text", text: builtin.render(args) } }],
			};
		}
		const project = this.projectPrompts().find((p) => p.name === name);
		if (project) {
			return {
				...(project.description ? { description: project.description } : {}),
				messages: [{ role: "user", content: { type: "text", text: renderProjectPrompt(project, args) } }],
			};
		}
		throw new McpError(ErrorCode.InvalidParams, `Unknown prompt: ${name}`);
	}

	/** Changes whenever the served project prompt set (names/descriptions/arguments) changes. */
	signature(): string {
		return JSON.stringify(this.projectPrompts().map((p) => [p.name, p.title, p.description, p.arguments]));
	}

	private warnOnce(msg: string): void {
		if (this.warned.has(msg)) return;
		this.warned.add(msg);
		this.log(msg);
	}
}
