---
name: unity-mcp
description: Working effectively with the Unity Editor through the unity-mcp tools (unity_* / unity_call). USE FOR any Unity Editor task — editing C# scripts, running editor code, inspecting scenes and objects, capturing screenshots, managing assets, prefabs, or play mode. Covers tool-selection guidance, compile/domain-reload behavior, object-ID rules, and recovery from disconnects.
allowed-tools: mcp__unity-mcp mcp__plugin_unity-mcp_unity-mcp
---

# Unity MCP — Workflow Guide

Tools prefixed `unity_` talk to a live Unity Editor over a local bridge. The
editor does NOT need focus: calls run while it is in the background and the
plugin keeps it ticking (auto-tick). The full generated tool table with
tags lives in `references/tools.md`; the live list is `unity_list_tools`.
Operators can hide tools with the comma-separated `UNITY_MCP_DISABLED_TOOLS`
env var (bare or `unity_`-prefixed names; restart the server after changing it).

The sections below are short forms. Each names the reference file that holds
the detail; "Reference files" lists them all and says when to read each.

## Golden rules

Full text and reasons: `references/golden-rules.md` (read when a rule below
does not settle your case).

1. **State first.** Before acting, `unity_get_status` → read `editorState`.
   Only `ready` and `playing` mean "go"; every other state has a prescribed
   action (see "Editor state"). Reason from `unity_get_status` /
   `unity_doctor`, never from `ls`: a sandboxed shell may not see the port
   files, so a missing file never means "no editor".
2. **Instance IDs are strings.** Pass them back exactly as received
   (`"568105584918855890"`). Never parse or round them — they exceed
   JavaScript's safe-integer range.
3. **Never guess property names.** Dump real data first (`get_object_data`),
   then set values. Serialized names differ from inspector labels
   (`m_Intensity`, not "Intensity").
4. **Prefer `edit_script` over rewriting whole files.** Pass the `sha256` from
   `manage_script read` as `expectedSha256` so a concurrent change fails the
   call instead of being clobbered.
5. **Trust the compile result in the response — and read `compilationFailed`
   AND `sourceFresh`.** Script tools wait for the compile and return its
   errors inline. `compilationFailed:true` = the OLD assemblies are loaded:
   fix the errors first. `sourceFresh:false` / `staleSources` = the PREVIOUS
   code may have run: `refresh_assets` first (`references/compilation.md`).
6. **Never hand-edit `.unity` / `.prefab` / `.asset` YAML while an editor is
   reachable.** Use `manage_scene`, `manage_gameobject`, `manage_prefab` or
   `manage_scriptable_object`; if you must edit a file, say so and `refresh_assets`.
7. **Delegating to a subagent? Check its tool surface.** VS Code + Copilot
   subagents get ONLY their `.agent.md` `tools:` list (use the bundled
   `UnityWorker`); Claude Code subagents inherit MCP tools.
8. **Verify unfamiliar APIs with `reflect` BEFORE writing `run_command` code.**
   One `reflect {action:"get_member", typeName, memberName}` is cheaper than
   a failed compile round-trip; `unity_docs` when you need the explanation.
9. **"Tool is disabled / not available" usually means the default core profile
   or your client hides it.** Check
   `unity_list_tools`, then `unity_call {tool, params}`; only `TOOL_DISABLED`
   is a real block, from `UNITY_MCP_DISABLED_TOOLS` or `disabledTools` in
   `ProjectSettings/UnityMCP.json` (`references/troubleshooting.md`).
10. **Several editors can run at once; a server is bound to ONE project.**
    Unity answers carry `routedTo {project, …}` (`unity_get_status`:
    `projectScope`, `connectedEditor`): check it before the first mutation
    and whenever an answer carries `projectChanged`. Not your project → stop,
    fix the scope (`UNITY_PROJECT_PATH`), never mutate (`references/project-binding.md`).

## Tool selection

| Task | Tool |
|---|---|
| Find an asset by appearance | Use `unity_project_memory` action `visual_search` with a scoped folder and a reference image or captions. Inspect coverage, then preview placement. |
| Diagnose a pixel or growing allocation | Use `unity_pixel_history` on a trusted local D3D11 capture. Use `analyze_memory retaining_paths` with a ref from the same snapshot. Treat incomplete paths and ambiguous draws as uncertain. |
| Find a method's callers | Use `refactor callers` and supply the exact signature to separate overloads. Check serialized events and live observations separately. |
| Check a brief trigger or rendered score | Start an approved `player_physics_events` session before input and stop it in cleanup. A journey checkpoint can use `ocr` with a normalized region. Dropped events and uncertain reads are inconclusive. |
| Reuse gameplay evidence | Set `world.memory:true` for a new map. Pass its returned path on the next launch with fresh permissions and an independent outcome. |
| Author from geometry | Preview `level_builder` spline roads, `manage_probuilder topology`, `manage_vfx_graph bake_sdf` or `character_lab preview_rig`. Inspect the evidence and get approval before writing new assets. |
| Check project contrast | Use `unity_project_memory` action `standard` with `standard:{op:"check"}`. Adoption and approval require human review. Reopen saved reviews to check freshness. |
| Compare components in a loaded scene | `scene_query` with `components` and `discover:true` to sample serialized paths, then select `fields` and filter with `equals`. Check gaps and truncation. |
| Trace a uGUI click | `trace_control` with a target or exact label. Disambiguate duplicates by handle. A persistent listener does not prove execution. |
| Import a reviewed design or static model revision | `design_sync` for structured uGUI layers or `model_revision` for a staged model. Preview first. Apply with the exact `expectedPlanHash`. |
| Revise PSD effects | `design_import` with `extractPixels:true` and `psdEffects:"editable"`. Keep the source PSD. Use `design_sync` to preview and approve Sprites, recipe revisions and scene changes separately. Reopen with `read_recipe` and reuse only unchanged mappings. |
| Correct planted feet | Preview `retarget_animation` with `contacts.feet` and a separate `contacts.surface`. For a moving platform, supply `surface.motion` keys or a matching clip. Review relative sliding, penetration and slope alignment before approval. |
| Test a hidden prerequisite | Survey a disposable player with `game_explorer`, `world.auto:true` and a persistent `world.verify` marker. Inspect candidates before supplying permitted keys. For omission trials, use `world.verify.compare` only with an authorized in-place reset and a separate input budget. Verdicts apply only to tested routes. |
| Recover a Studio review | `studio_review inspect` to resume, `history` for recorded transitions. Check conflicts and revision before acting. Reconcile interrupted writes manually. |
| Plan regression checks | `unity_project_memory` with `action:"plan_checks"`, changed `sources` and known `checks`. Review gaps and compare with full results. |
| Reuse player interactions | `unity_demonstration` previews a scenario from events or an exploration replay. Confirm the goal, review the steps, then save with its token. |
| Edit existing C# | `edit_script` (oldString/newString, waits for compile) |
| Create/read/delete C#; find text | `manage_script`, `find_in_file` |
| Run editor code once, no reload | `run_command` (statements, or `codePath` + `entry`) |
| Inspect any object/component/asset | `get_object_data` (SerializedObject dump) |
| Explain a value or trace incoming references | `explain {target, propertyPath}` for serialized or shader values, add `element` for USS. `inspect_references {path}` returns per-field edges. Check `complete` and unresolved owners. |
| Edit with concurrency protection | `guarded_edit inspect` → `edit` with expected values, targetId guard and `dryRun:true` → apply reviewed diff. Undo for scenes, checkpoint for prefabs. |
| Watch a transition in Play | `debug_timeline start` with named watches and one trigger → reproduce → `status` → `read` with traceId before reload. |
| Replay a development-player menu | `unity_player_journey` steps with `checkpoint` for screenshots, baselines, bounds and center hits. |
| Test gameplay or compare peers | `unity_gameplay_scenario` or `unity_multiplayer_scenario`. Pin each player by PID and process start time. Use `track` for a recorded replay and `agree` for peer comparisons. |
| Inspect a running game | `unity_runtime_inspect` compares two development players by scene and path. Use the exact PID and start time from `unity_list_players`. Check for missing or incomplete state before drawing conclusions. |
| Reproduce across builds | `unity_playtest_lab` launches trusted, profile-aware builds. `unity_network_simulation` needs a registered game transport. `unity_bisect` searches archived builds or recorded evidence. Check inconclusive and mixed results. |
| Trace a write | `unity_trace_writes` shows potential sites. Only an observed probe event establishes the managed caller. |
| Replace assets and author worlds | Preview with `unity_asset_migrate`, `unity_world_authoring` or `unity_tilemap_authoring`. Review the plan before applying. Test routes using `unity_validate_level`. |
| Evaluate sound, motion and light | Use `unity_audio_engineering`, `unity_animation_diagnostics` and `unity_lighting_diagnostics` to locate source, pose and exposure problems. |
| Test menus and gameplay | `unity_accessibility` and `unity_localization` check active labels. `unity_balance` compares model variants. `unity_android_device` requires a dedicated, enrolled test device. |
| Reproduce and shorten a failure | `unity_investigate` runs a scenario once. Repeating it requires an explicitly approved deterministic reset on a disposable profile. Check `outcome` and the saved regression. |
| Review changes in Git | `unity_semantic_diff` compares Unity text, including prefab overrides. Start with `paths` for the affected assets. Check coverage before interpreting omissions. |
| Trace impact or recall decisions | `unity_project_memory` with `impacted_by` and a `target` path or GUID, or `search` and a `query`. Check stale sources. Store only project-safe notes and evidence. |
| Find a reachable position | `unity_spatial_solve` checks scene colliders, camera visibility, routes and jump constraints without moving objects. Verify the proposed position in gameplay. |
| Find a performance regression | `unity_performance_regression` takes ordered JSON `captures` with the baseline first. Check status and settings before attributing a slowdown. |
| Check asset quality | `unity_quality_audit` scans saved Assets offline. Read `verdict` and `coverage`. Review possible package and runtime links in the Editor. |
| Explore a disposable UI Toolkit menu | `unity_explore` without actions surveys first. Supply safe button names or navigation directions and a budget. Review findings and replay paths. |
| Trace a managed source line | On Windows use `unity_debug_session start` with the connected Editor PID and source locations. Read or stop with the session ID on the same server. Requires Debug code optimization. |
| Identify geometry in a screenshot | `visual_pick capture` then `pick` with that captureId and a top-left pixel or region. Opaque meshes only. |
| Rename a serialized field | `refactor preview` → review binding risks → `apply` the plan → `validate` after reload. Save the recovery checkpoint. |
| Read / call / assign PRIVATE live state (no compile) | `reflect get_value`/`list_members`, `invoke_member call`/`set_value` |
| Find scene objects / assets | `find_scene_objects` (Unity Search: `t:Light`, `name*`, `ref:<path>`), `find_project_assets` |
| Scenes, hierarchy, GameObjects, prefabs, transforms | `manage_scene` (`get_hierarchy`: `page`/`pageSize` ≤ 50, `maxDepth` 0–10), `manage_gameobject`, `manage_prefab`, `manage_transform` |
| Prefab assets headlessly; ScriptableObjects; project settings, tags, layers | `manage_prefab create`/`create_variant`/`get_contents`/`edit_contents`, `manage_scriptable_object`, `manage_project_settings` |
| Undo / redo / what will Ctrl+Z revert | `manage_undo` (`undo`/`redo` with `steps`, `history`) |
| Screenshots: 3D layout / one view / an Editor window | `capture_multi_angle` / `camera_capture` / `capture_editor_window` (no focus needed) |
| Drive the game: input / UI clicks | `simulate_input` (play mode, Input System) / `ui_interact` (`hit_test`, `click`, `find_elements`) |
| Did it look right? Diff, baselines, object footprint; over time | `visual_compare`, `visual_baseline`, `capture_ab`, `capture_buffers`; `record` (contact sheet) |
| Build UI | `manage_uitk` (UXML/USS, `edit_uxml`, `setup_document`, `get_visual_tree`, `render` → PNG) / `manage_ugui` (canvas, controls, anchor presets, layout, `wire_event`) |
| Render pipeline, Volumes/post, renderer features, lighting & bakes | `manage_rendering` |
| Particles, VFX Graph, Cinemachine, Scene-view shots | `manage_particles`, `manage_vfx_graph`, `manage_cinemachine`, `manage_scene_view` |
| Terrain; Addressables; Shader Graph / any shader's info | `manage_terrain`; `manage_addressables`; `manage_shader_graph` (`shader_info` works on every shader) |
| Console errors/logs | `read_console`; editor frozen / bridge down → `unity_editor_log` |
| Editor state, play mode, auto-tick, refresh | `manage_editor` |
| Materials, textures, physics, animation, ProBuilder | `manage_material`, `manage_texture`, `manage_physics`, `manage_animation`, `manage_probuilder` |
| FBX rigs/Avatars, root motion, named imported clips, retarget baking | `manage_animation_import` (`get` first; `configure`, `bake_clip`) |
| Animator playback/overrides; Timeline signals, overlap blends and Cinemachine shots | `manage_animation`; `manage_timeline` (`get` for track paths and clip indices) |
| Render and validate an authored shader, clip or VFX asset with automatic cleanup | `unity_preview_asset`; `asset_preview list`/`end` to recover a reported token |
| Restore asset files and metadata after a multiasset failure | `unity_asset_transaction`; `manage_asset_checkpoint` for explicit checkpoints |
| Exact installed capabilities versus version-specific test evidence | `manage_capabilities get` (availability is separate from a current validation receipt) |
| Packages, builds, tests | `manage_packages`, `manage_build build_status` for the retained tool build and latest native report, `build_report` for packed assets, `run_tests {action:"run", muteAudio:true}` for a test run with scoped Editor audio muting (its `audio` block says whether the mute was applied, held and restored), `excludeNames` / `excludeCategories` to leave tests out |
| Owned Asset Store packs (.unitypackage): find, preview, import, download | `manage_asset_store` (`list_cached` / `inspect` / `import` offline; `search_owned` / `details` / `download` via the editor's sign-in) — see `addressables-and-assets.md` |
| Why is it slow / allocating? Leaking? | `manage_profiler start {wait:true}` → `analyze_profiler top_markers`/`spikes`/`gc`; `manage_profiler counters`; `frame_debugger`; leaks: two `memory_snapshot`s → `analyze_memory compare` → `references` |
| Wait instead of polling; many mutations at once; minutes-long calls | `wait_for`; `batch`; `detach:true` → `unity_job wait` (see "Waiting, batching") |
| A call is stuck / a modal dialog is up | `unity_cancel` (list, cancel) / `unity_manage_dialog` (read, answer) |
| NavMesh surfaces, links and routes | `navigation` (`agents`; `preview_surface` → `apply_surface`; `preview_link` → `apply_link`; `route`) — see `navigation-ai.md` |
| Occlusion bakes, audits, code hot reload | `unity_pipeline` (Unity's `com.unity.pipeline`, optional) |
| Env check, editor installs; dev Player builds | `unity_doctor`, `unity_list_editors`, `unity_cli`; `unity_list_players`, `unity_player_command` |

Use `unity_list_tools {query:"build status",compact:true}` to find action owners and call templates.
`unity_list_tools {tag:"…"}` (or `query`) lists one-line
summaries (`compact:true`: names and tags only; `descriptions:"full"`: the
whole text) → `unity_list_tools {tools:["manage_build"]}` (exact names)
returns the full description, and `includeSchemas:true` adds the input
schema → call it. A description that ends in `Full reference:` keeps its
examples, result shapes and edge cases there. Misspelled parameter names
are not rejected but come back as `argWarnings` — read them. Your list
shows a 25-tool core by default: any other tool (`advertised:false`) is
callable via `unity_call`. Tags, profiles, paging and `unity_pipeline`:
`references/tool-discovery.md` (read when a tool is missing from your
list).

## Reference files

Read a file when its row matches what you are about to do or what just
went wrong.

| File | Read it for |
|---|---|
| `references/golden-rules.md` | The full text and reasons of a golden rule |
| `references/project-binding.md` | Several editors are open; `routedTo.project` is not yours; `PROJECT_SCOPE_RELEASED`, `AMBIGUOUS_EDITOR` |
| `references/tool-discovery.md` | A tool missing from your list; tags, tool profiles, paging; `unity_pipeline` |
| `references/tools.md` | The generated table of every tool with its tags |
| `references/editor-state.md` | Auto-tick in an unfocused editor; observing an approved editor exit; artifact-counter checkpoints |
| `references/errors.md` | An error code: its cause and what to do next |
| `references/jobs-and-waiting.md` | A call that timed out or runs for minutes; `wait_for`, `batch`, `detach:true` jobs and their `jobId`, cancel |
| `references/authoring.md` | A delete, overwrite, move or bulk change; property-write value shapes |
| `references/compilation.md` | The editor compiles or reloads; an edit → compile → test loop; `sourceFresh:false`; scripts changed outside the editor |
| `references/run-command.md` | `run_command` beyond a one-liner; reflection and edit-mode testing idioms |
| `references/verification.md` | Screenshots; a console line used as evidence; the play-testing loop; profiling |
| `references/dev-players.md` | Commands to a running development build |
| `references/troubleshooting.md` | The server does not start; "not connected"; Safe Mode; a stale port file; a missing tool; a stuck call |
| `references/dialogs.md` | A modal dialog blocks the editor: reading and answering it, startup popups, crash recovery, policies |
| `references/setup.md` | First use in a project; several clients on one editor; the connection limit |

## Domain guides

Feature work (not just tool mechanics) → read the matching guide in
`references/domains/` BEFORE starting: task → exact calls → verification →
pitfalls, Unity 6 / URP. Index: `references/domains/README.md`.

| Task touches | Guide |
|---|---|
| Play-testing: input, UI clicks, recording, visual checks | `playtesting.md` |
| UI Toolkit / uGUI + TMP | `ui-toolkit.md` / `ugui.md` |
| URP, Volumes, renderer features; lights, bakes, probes | `urp-and-post-processing.md`, `lighting-and-baking.md` |
| Shaders, materials, textures, Shader Graph; cameras, Cinemachine | `shaders-and-materials.md`, `cameras-and-cinemachine.md` |
| Sprites, atlases, tilemaps; animation, Timeline | `2d-sprites-and-tilemaps.md`, `animation-and-timeline.md` |
| Particles / VFX Graph; terrain, ProBuilder, world | `vfx-and-particles.md`, `terrain-and-world.md` |
| Physics; Input System; NavMesh AI; audio | `physics.md`, `input-system.md`, `navigation-ai.md`, `audio.md` |
| Frame time, profiler, frame debugger; memory/GC/leaks | `performance-profiling.md`, `memory.md` |
| Tests/CI; builds/platforms | `testing-and-ci.md`, `builds-and-platforms.md` |
| Assets, Addressables; prefabs, ScriptableObjects; project settings/layout | `addressables-and-assets.md`, `prefabs-and-scriptableobjects.md`, `scene-and-project-organization.md` |
| Netcode; localization | `multiplayer-netcode.md`, `localization.md` |

## Editor state

`unity_get_status` returns `editorState` (+ `compilationFailed`,
`sourceFreshness`, `pluginVersion`, `editorInfo`, `compileErrors` from
Editor.log). `manage_editor {action:"get_state"}` answers even while the main
thread is blocked. `ready` is about the editor, not your code: `sourceFresh`
(`sources{pending, sample, reloadPending}`) says whether every script source is
compiled and loaded. With the bridge down, `sourceFreshness` is a
`heuristic:true` file-time comparison — a hint, not proof.

| `editorState` | Meaning | Do |
|---|---|---|
| `ready` | Idle, plugin loaded | Go. |
| `playing` | Play mode | Go, but script compilation is DEFERRED — `manage_editor stop` before editing `.cs`. An `isCompiling:true` that never ends is this, not a hung compile. While entering/exiting play mode (domain reload, scene load, game Awake/Start) `transition:{kind, elapsedMs}` is set: calls queue, it is not a stall (only after ~2 min does it read `stalled`). |
| `settling` | Still importing after startup | Wait. Main-thread tools answer `EDITOR_BUSY`/`settling`; the bridge retries for up to 2 min by itself. |
| `compiling` / `reloading` | Compile or domain reload | Calls queue. The bridge re-sends a call the reload cut off by itself (mutating tools then resume or answer `INTERRUPTED`); do not send a mutating call again yourself without checking state. |
| `blocked_by_dialog` | Modal dialog owns the main thread | `unity_manage_dialog get` → `answer` only if `answerable:true`; `userActionRequired:true` → tell the user; `securityPrompt:true` → the user's decision, never answer it (see `references/dialogs.md`). |
| `stalled` | Main thread not ticking, and no known work explains it (unclassified dialog, hang; an async job or play-mode entry that holds it far too long is named in the text) | Check `unity_manage_dialog get`; if it persists, ask the user to look at the editor. |

`busyWith` (status / `get_state`, alongside any state) = KNOWN work holds the
main thread: an executing MCP call or detached job (tool, jobId, elapsed,
progress), a build, compiling, a play-mode transition. Not a dialog or hang —
wait for that job (`unity_job {action:"wait", jobId}`); calls queue behind it.

Auto-tick (`manage_editor get_auto_tick` / `set_auto_tick`), observing an
approved shutdown (`unity_observe_editor_exit`) and artifact-counter
checkpoints: `references/editor-state.md` (read before sustained work in an
unfocused editor). Only use `unity_focus_editor` when the user asks for it.

## Errors

Every failed call (Unity, local or bridge) is `isError` with ONE JSON object
as its text: `{error, code, retryable, resultKnown, transmitted?, hint, …}`
plus the plugin's extra fields (`argProblems`, `busyReason`, `candidates`, …).
`retryable:true` = the SAME call can succeed later; otherwise change something
first. `resultKnown:false` = it may have run (or still be running): check the
state before sending it again. `transmitted:false` = Unity never saw it.
`EDITOR_BUSY` with `queued:true` / `executing:true` still runs: never
re-send. An error with a `jobId` or `continuationJobId` (run_command's
`TIMEOUT`) is a job now: keep the id, `unity_job {action:"wait", jobId}`,
never re-run the call.

Cause and action per code (`EDITOR_BUSY`, `TIMEOUT`, `INTERRUPTED`,
`CONNECTION_LOST`, `STALE_ASSEMBLIES`, …): `references/errors.md` (read when
`hint` does not settle the next step).

## Object handles

Every mutating result carries `object` — `{type, name, instanceId, globalId,
hierarchyPath, scene | assetPath, guid, fileId}` — and `find_scene_objects` /
`manage_gameobject find` rows carry `globalId` + `hierarchyPath`. Feed any of
those back as `target` to `manage_gameobject`, `manage_transform`,
`manage_prefab`, `get_object_data`, `manage_material assign`, physics and
animation tools: `target:"<globalId>"` (survives domain reloads AND editor
restarts — prefer it), `target:"/Root/Child"` (hierarchy path, inactive
objects too), `target:"<instanceId>"`, `target:"Assets/…"`, `target:"Cube"`,
or an object `{guid, fileId}`. The legacy `name` / `instanceId` / `assetPath`
params still work. `OBJECT_NOT_FOUND` lists what was tried. Caveat: a
`globalId` only exists for assets and for objects in a SAVED scene — an
untitled scene has no GUID, so results there omit it (with a `note`); use
`hierarchyPath` or `instanceId` until `manage_scene save`. Vectors accept
`{x,y,z}` or `[x,y,z]`.

## Waiting, batching, long calls

- **`wait_for` replaces poll loops**: a condition on a static or instance
  member, held ≤ 540 s, or `async:true`. A domain reload interrupts all waits.
  Exiting Play Mode can satisfy a wait for `UnityEditor.EditorApplication.isPlaying`
  to become false. It interrupts other waits unrelated to the transition.
- **`batch` collapses create → add_component → wire chains** into one call;
  `transactional:true` (default) = one Ctrl+Z step, reverted on any failure.
- **A call that can outlive your client's tool timeout** (a build, a test
  run, a package change, a big batch, long `run_command` code, work that
  crosses a compile): `detach:true` → `{jobId}` → `unity_job {action:"wait",
  jobId}` until `terminal:true`. Follow `next`; never resubmit, never write a
  status poll loop. A client-side timeout cancels the call in flight; a job
  outlives it, and a domain reload, under the same `jobId`.
- **Stuck call:** `unity_cancel` lists and cancels. A running tool without a
  cooperative check runs to completion — verify the state afterwards.

Details: `references/jobs-and-waiting.md` (read before a `wait_for`, `batch`
or `detach:true` call, when a call timed out, and before a cancel).

## Safety: confirm, dryRun, authoring root, undo

- **`confirm:true` is REQUIRED** for destructive calls: deleting or removing
  assets, scripts, packages, tags, layers or recordings, a platform switch,
  overwriting an existing file, discarding unsaved scene changes. Without it:
  `CONFIRM_REQUIRED`, nothing changes. Confirm only if the user's intent
  covers it.
- **`dryRun:true` previews** a mutation and wins over `confirm`.
- **Authoring root.** Bare paths resolve under `manage_editor
  get_authoring_root` (default `Assets`) and may not escape it
  (`PATH_OUTSIDE_ROOT`); an explicit `Assets/…` path is clearest.
- **Undo.** Every mutating tool call is its own Ctrl+Z step (`manage_undo`).
  Asset, prefab-asset, package, scene-file and build-settings writes are NOT
  undoable.
- **Property writes** (`set_properties`, prefab ops, ScriptableObject and
  project-settings `set`) are all-or-nothing: an unknown key is
  `INVALID_ARGS` with `didYouMean` and nothing is applied.

Details: `references/authoring.md` (read before a delete, overwrite, move or
bulk change).

## Compilation & domain reloads (important!)

Editing/creating a `.cs` file triggers compilation; **success** triggers a
domain reload that briefly cuts the bridge. Handled automatically:

- The call may take 10–60 s and returns `compilation: {compiled, success,
  errors?, warnings?, note?}`.
- The bridge re-sends a call the reload cut off by itself; a script edit is
  never applied twice. If YOU get a bridge error: `transmitted:false` →
  retry; `resultKnown:false` → read the file first, because a retry is a new
  call.
- Failed compiles do NOT reload; the file stays saved WITH the errors, and
  `run_command` / menu items still execute the LAST GOOD assembly. Any
  edit→test loop checks `compilation.success` first.
- `{compiled:false, success:true}` = **nothing compiled** (no code change), the
  old assembly is still live.
- **Scripts changed outside the editor** (another agent, git, a shell):
  `manage_editor {action:"refresh_assets"}`.
- Each successful `.cs` edit costs a compile + reload: batch edits to one
  file into a single `edit_script` call.

Details: `references/compilation.md` (read before an edit → test loop, or
when a result looks as if old code ran).

## run_command

- Statements in a method body, `return <value>;`. Only **public** API is
  visible (separate assembly): use `reflect` / `invoke_member` for internals.
- **Builder pattern for anything beyond a one-liner.** Put the code in a file
  OUTSIDE `Assets/` (no import, no domain reload) and run it with `codePath` +
  `raw:true` + `entry:"Ns.Type.Method"`: ~1–2 s per run vs 15–60 s for an
  `Assets/` script edit + reload.
- `dryRun:true` compiles only and returns `diagnostics` (file/line/column).
  The project's scripting defines apply (`useProjectDefines:false` opts out).
- `toolHints` on a result = a native tool already does this; prefer it.
- **Check `resultTruncated` before using `result`**: a cut result says so
  BEFORE `result`; a recorded run's complete copy is in the file `resultPath`.

Details: `references/run-command.md` (read before code beyond a one-liner).

## Verifying a change

- **Screenshots.** `camera_capture {view:"scene"|"game"}` renders the camera
  offscreen (no overlay UI); `source:"screen"` in play mode grabs the
  composited Game view. `maxResolution` 512–768 keeps the inline image small.
  `capture_multi_angle` for 3D layout, `capture_editor_window` for a window.
- **Console evidence.** Snapshot `read_console`'s `lastIndex` **and
  `session`**, run the action, then read with `afterIndex` + `session`. A
  whole-console substring match finds the PASS line of a PREVIOUS run.
  Entries carry `time` (UTC, when logged, worker threads included) to date a
  line against a test run's `startedAt` / `finishedAt`.
- **Play test, profiling.** The `playtest` MCP prompt runs the play-test
  loop; full recipes are in the domain guides.

Details: `references/verification.md` (read before the first capture, console
check, play test or profiler run).

## Dev Player builds (runtime bridge)

Development builds embed a loopback-only PlayerBridge (never in release).
`unity_list_players` lists every running player; `unity_player_command
{command, params, pid | playerId}` runs a built-in (`player_info`,
`player_logs`, `player_ui_*`, `player_input`, `player_capture`) or a project
`[MCPPlayerCommand("name")]`. `PLAYER_COMMAND_OUTCOME_UNKNOWN` = sent, no
result: check the game state before re-sending.

Details: `references/dev-players.md` (read before the first player command).

## When things look wrong

- **Run `unity_doctor` first.** Editors, process, port files, scoping, editor
  state, compile errors, bridge ping, host config — each failure with its fix.
- **Editor frozen, mid-reload, in Safe Mode or bridge down?**
  `unity_editor_log` reads Editor.log from disk.
- **"Not connected"?** `unity_get_status` says why: no editor →
  `unity_open_project`; a dialog → answer it; loading or reloading → wait.
- **Dialog up?** `unity_manage_dialog {action:"get"}`, read `message` and
  `buttons`, then answer by `index` (never by position) and only when
  `answerable:true`: edits worth keeping → *Save*, scratch state → *Don't
  Save*, the operation should not run → *Cancel*. Calls refused meanwhile
  (`retryable:true`) never ran: re-send them afterwards; `queued:true` ones
  still run — do NOT re-send. Save scenes before builds and tests
  (`references/dialogs.md`).
- Never delete port files from a shell, never point TEMP elsewhere, never
  submit the Unity Bug Reporter.

Details: `references/troubleshooting.md` (read when the server does not
start, calls say "not connected", the editor sits in Safe Mode, a tool is
missing or a call hangs).

## Setup (once per project)

`unity_install_package {projectPath}` → `unity_open_project {projectPath}` →
`unity_get_status` (`bridgeConnected:true`, `editorState:"ready"`). Details:
`references/setup.md` (read on first use in a project, or when several
clients share one editor).

MCP prompts encode the verified loops: `verify-change`, `playtest`,
`fix-compile-errors`, `diagnose-connection`, `scene-overview`,
`safe-bulk-edit`, `perf-snapshot`, `prefab-safe-edit`; projects add their own
as `<project>/.unity-mcp/prompts/*.md` (`{{arg}}` placeholders).
