# Tool discovery — listing, tags, profiles, pipeline commands

Read this when a tool is missing from your client's list, when you need a tag
or a tool profile, or before a `unity_pipeline` / `pipeline:*` call.

## Listing and looking up tools

For a quick target check, use `unity_get_status {compact:true}` and confirm
`connectedProject` and `connectedEditor.pid`. Omit `compact` for install paths,
capabilities and build hashes.

The default core profile keeps short descriptions and the same parameter
constraints. A host may match names only. If its search misses, ask
`unity_list_tools {query:"hierarchy",compact:true,limit:2}` directly.
Queries such as `ui`, `inspect`, `execute code` and `profiler` prioritize
the corresponding live tools. Request the full schema for a selected tool
when the action hints leave questions.

Try `unity_list_tools {query:"build status",compact:true}`. Check each
`matchingActions` entry for its owning tool, call template and parameters.
Replace placeholders and check conditional requirements in the full description.
Use `includeSchemas:true` for the parameter schemas.

`unity_list_tools {tag:"…"}` (also `query`, `groupBy:"tag"|"source"`,
`offset`/`limit`) returns one-line summaries. `compact:true` omits descriptions.
Use `descriptions:"full"` for the full text.
`unity_list_tools {tools:["manage_build",…]}` (exact names) returns the full
descriptions of the few tools you will call; `includeSchemas:true` adds
their input schemas. Call the tool: one your client does not list, or
refuses as "disabled", runs through `unity_call {tool, params}` (the whole
ladder: "Tool missing or "disabled"" in [troubleshooting.md](troubleshooting.md)).
In the lookup, an
action name (`get_state`) comes back in `notFound` with the tool that has it;
unknown parameters fail `INVALID_ARGS` instead of returning everything. Tags: scenes, gameobjects, assets,
assets/addressables, prefabs, materials, materials/shaders, scripts,
scripts/eval, batch, wait, editor, observability, observability/console,
observability/performance, capture, capture/visual, playtest/input,
playtest/ui, ui/uitk, ui/ugui, rendering, effects, cameras, modeling,
modeling/terrain, build, packages, packages/asset-store, project, physics, animation, tests; local:
setup, docs, player, control, pipeline. Enum values match case-insensitively;
misspelled parameter names are not rejected but come back as `argWarnings` —
read them. Large payloads: `manage_script read` takes 1-based
`startLine`/`lineCount` (≤ 2000); `manage_script list` and
`find_scene_objects` page with `page`/`pageSize` (≤ 50).
Tags change between versions: `unity_list_tools {groupBy:"tag", compact:true}`
returns the live tag tree.

## Tool profiles

**Tool profiles.** By default your list shows the 25-tool `core` golden path,
not every tool. Hidden tools stay callable via `unity_call` and show
`advertised:false` in `unity_list_tools`. `UNITY_MCP_PROFILE` sets the start:
`full` (every tool) or a comma list of tags/tools, e.g. `core,capture,playtest`.
`unity_manage_tools {action:"activate", tags:[…]}` widens the set mid-session
(clients get `tools/list_changed`); `status` shows it.
`UNITY_MCP_DISABLED_TOOLS` always wins.

**Experimental tools.** Newer tools show `stability:"experimental"`
when `unity_list_tools` returns whole descriptions (`tools:[…]` by name, or
`descriptions:"full"`). Their parameters and results may change in a minor
release: read the current schema before reusing a call from an earlier session.

## unity_pipeline (Unity's com.unity.pipeline, Unity 6.0+, optional)

`unity_pipeline {action:"status"|"list"|"call"|"job"|"cancel_job"|"progress",
command, params, detach, jobId}` (also `unity_call {tool:"pipeline:<command>"}`;
listed as `pipeline:*`). Use it only for what is not native: occlusion
baking, NavMesh bakes beyond `navigation`, `package_search` / `package_add`, runtime code reload
(`reload_file`), `audit`. Lighting bakes, NavMesh surfaces, animation and Timeline authoring,
input simulation and UI capture are native (`manage_rendering bake_lighting`, `navigation`,
`manage_animation`, `manage_timeline`, `simulate_input`, `ui_interact`). Missing package or closed editor →
`{available:false, reason, fix}`; install on Unity 6+ with `unity_cli
{args:["pipeline","install","--project-path","<p>"]}`. Busy → `PIPELINE_BUSY`
(retryable). Don't run Unity's own `unity mcp` beside this server: one flat
tool per command truncates client tool lists.
