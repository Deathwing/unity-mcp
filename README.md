# unity-mcp

[![CI](https://github.com/Deathwing/unity-mcp/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Deathwing/unity-mcp/actions/workflows/ci.yml) [![Docs site](https://github.com/Deathwing/unity-mcp/actions/workflows/pages.yml/badge.svg?branch=main)](https://deathwing.github.io/unity-mcp/)

unity-mcp is a Model Context Protocol (MCP) server that lets coding agents drive the Unity Editor: authoring scripts, scenes, prefabs, UI and assets, play-testing with simulated input, visual checks, profiling and tests. A Node.js server speaks MCP to the agent and forwards tool calls over a local TCP connection to a C# package that runs inside the editor.

[Quick start](#quick-start) · [Official MCP Registry](https://registry.modelcontextprotocol.io/?q=io.github.Deathwing%2Funity-mcp) · [OpenUPM](https://openupm.com/packages/com.mcp.unity-mcp/) · [Documentation](https://deathwing.github.io/unity-mcp/)

This project is not affiliated with, sponsored by or endorsed by Unity Technologies. Unity is a trademark of Unity Technologies.

Not to be confused with [CoplayDev/unity-mcp](https://github.com/CoplayDev/unity-mcp) (MCP for Unity), a separate project with its own Unity package; the two share no code.

## New in [1.6](docs/release-1.6.md)

Start with a failure that only happens sometimes. [Arm the flight recorder](docs/flight-recorder.md) on a development player, [compare simulation ticks](docs/tick-divergence.md) between clients and [turn the failed run into a PlayMode test](docs/regression-test.md). Agents that share an Editor can [reserve what they edit](docs/reservations.md), [review and restore saved changes](docs/change-review.md) and [resume a workflow](docs/workflow-recovery.md) after a restart. Designers can [author Input System bindings](docs/input-actions.md) and [bake NavMesh surfaces and links](docs/navigation.md) as reviewed changes.

## Why unity-mcp

Play [Asterion and the Last Ferry](showcase/README.md#play-the-last-ferry) in Unity 6. One power cell can move the dock crane or light the beacon. Try both routes, save while the crane holds the cell, then [diagnose a broken save](docs/ferry-solo.md) and [review the fix in Studio](showcase/QA/SourceReview/README.md). See the [1.4 verification notes](docs/release-1.4.md) for measured results and platform coverage. The original [island survey](showcase/README.md) is still playable.

- **Trace a value before editing it.** [Property origins and Play mode traces](docs/inspection-and-tracing.md) cover prefab overrides, UI Toolkit rules and frame history. [Action search and asset references](docs/discovery-and-impact.md) show how to locate a command or the serialized fields using an asset.
- **Check an edit and replay its effects.** [Guarded edits](docs/guarded-edits.md) compare expected values and return a diff. [Visual checkpoints](docs/visual-journeys.md) test a menu in a development player against reviewed screenshots.

- **It keeps working through compiles and domain reloads.** Script tools wait for the compile and return the compiler errors in the same response. Any Unity tool can be submitted with `detach:true` and followed with `unity_job`; a job that a domain reload cuts off is resumed under the same job id, or reported as interrupted when it cannot be. `unity_cancel` drops a queued call and requests cooperative cancellation of a running one.
- **The editor does not need focus.** Calls run while the editor window is in the background, and the package keeps the editor ticking. On Windows the server also wakes an idle editor without activating its window.
- **It reads and answers dialogs.** `unity_manage_dialog` reports the modal dialog that is blocking the editor and answers it. On Windows this also covers startup dialogs that appear before the package has loaded, such as Package Manager errors and "project already open".
- **Agents can play the game.** `unity_simulate_input` sends keyboard, mouse, touch and gamepad input in play mode through the Input System. `unity_ui_interact` clicks and inspects uGUI and UI Toolkit runtime UI. `unity_list_players` and `unity_player_command` reach development player builds.
- **Results can be verified.** The agent can compare screenshots against saved baselines (`unity_visual_baseline`, `unity_visual_compare`), analyse profiler captures and memory snapshots (`unity_analyze_profiler`, `unity_analyze_memory`), read Frame Debugger events (`unity_frame_debugger`) and run Unity Test Framework tests (`unity_run_tests`).
- **Edits are recoverable.** `unity_manage_undo` drives the editor's undo history. `unity_manage_asset_checkpoint` snapshots asset files with their `.meta` files on disk, and `unity_asset_transaction` applies ordered asset operations under such a checkpoint and restores it on failure.
- **It runs locally.** Node.js is the only runtime to install. The editor bridge listens on `127.0.0.1` and requires a token that is generated per editor session. The server needs no account and no API key, and it has no telemetry.

## Requirements

- Node.js 20 or newer. The desktop bundle includes its dependencies. The plugin and clone use npm.
- Unity 2022.3 or newer; Unity 6 (6000.x) is recommended
- Any MCP client. Twelve hosts are configured automatically, see [Supported hosts](#supported-hosts)

Platform limits: `unity_focus_editor`, `unity_player_firewall`, startup-dialog handling before the package has loaded, and the Safe Mode `refresh` / `restart` options of `unity_open_project` are Windows-only. Answering native dialogs is on by default on Windows and opt-in on macOS and Linux (`UNITY_MCP_NATIVE_DIALOGS`, see [docs/configuration.md](docs/configuration.md)).

## Quick start

Install **one server** in your MCP client and **one Unity package** in each project. Keep the two versions in sync.

### 1. Get the server

**Desktop bundle (MCPB).** Find `io.github.Deathwing/unity-mcp` in the [official MCP Registry](https://registry.modelcontextprotocol.io/?q=io.github.Deathwing%2Funity-mcp) or [download the 1.6.3 bundle](https://github.com/Deathwing/unity-mcp/releases/download/mcpb-1.6.3/unity-mcp-1.6.3.mcpb). Open it in a client that supports MCPB, such as [Claude Desktop](docs/install.md#desktop-bundle-mcpb). If you run multiple Editors, set **Unity project directory** to the folder containing `Assets` and `Packages`. Continue with [OpenUPM](#2-add-the-unity-package).

**Claude Code plugin**

```
/plugin marketplace add Deathwing/unity-mcp
/plugin install unity-mcp@unity-mcp
```

Start a new Claude Code session in the Unity project folder, then continue with step 2. If you stay in the current session, run `/reload-plugins --force` to load the server.

**Clone for any stdio client.** Clone the repository and register the launcher. The npm package named `unity-mcp` belongs to a different project.

```bash
git clone https://github.com/Deathwing/unity-mcp
```

```json
{
  "mcpServers": {
    "unity-mcp": {
      "command": "node",
      "args": ["/absolute/path/to/unity-mcp/bin/launch.cjs"]
    }
  }
}
```

The launcher installs npm dependencies on its first run. See the [host configuration guide](docs/install.md#manual-mcp-config-per-host) for VS Code, Zed, Codex and other clients that use a different config format.

### 2. Add the Unity package

**OpenUPM** works with any server above. From the Unity project root, run the following command with Node.js 22.9+ and npm, or [use Unity's Package Manager](docs/install.md#openupm).

```bash
npx openupm-cli add com.mcp.unity-mcp@1.6.3
```

This adds the [Unity package](https://openupm.com/packages/com.mcp.unity-mcp/) and its scoped registry to `Packages/manifest.json`. Continue to [step 3](#3-check-the-connection).

**Agent setup** is an alternative for plugin and clone users who want host configuration and the agent skill installed together. Ask your agent to run the following request with your project path.

```
Call unity_install_package through unity_call with projectPath "C:/Projects/SpaceGame".
```

Use `dryRun: true` to preview changes. For a fresh install, a clone uses a local `file:` path and the Claude Code plugin uses a pinned Git URL. Omitting `source` preserves an existing OpenUPM, Git or embedded install.

**Git URL** is another option. In Unity's Package Manager, choose **+ > Install package from git URL** (**Add package from git URL** in Unity 2022.3) and paste the pinned URL.

```
https://github.com/Deathwing/unity-mcp.git?path=unity-plugin#v1.6.3
```

Unity needs Git on `PATH` for this option. Omit the tag to install the latest commit on the default branch.

### 3. Check the connection

Open the project in Unity and ask the agent to call `unity_get_status`. It reports `bridgeConnected: true` once the editor has compiled the package. If it does not, `unity_doctor` lists every failing check with a fix, and [docs/troubleshooting.md](docs/troubleshooting.md) covers the common cases.

An out-of-band command line reaches the editor without an MCP client, which helps when the client itself is the problem:

```bash
node /absolute/path/to/unity-mcp/bin/cli.cjs doctor
```

Claude Code users can add the optional UI mod with `/plugin install unity-mcp-ui@unity-mcp`. It shows the editor's state in a row above the prompt and in a `/unity-pane`, read from the editor's port files without tool calls.

## What it can do

Tools carry tags. `unity_list_tools` filters the live list by `tag` (a tag also matches its sub-tags, so `capture` includes `capture/visual`) or by `query`. To keep the client's tool list small, the server advertises a 25-tool core by default: status and diagnosis, the compile loop, scene and asset basics, and a camera capture. `UNITY_MCP_PROFILE=full` advertises every tool, and `unity_manage_tools` adds tags or tools during a session. Hidden tools stay callable through `unity_call`.

The default core uses shorter descriptions with the same argument constraints. For a full reference, request a single schema with `unity_list_tools` and `{tools:["run_command"],includeSchemas:true}`. To find a tool by task, try `{query:"profiler",compact:true,limit:2}`. For a quick connection check, use `unity_get_status {compact:true}`.

| Area | Tags | Examples |
|---|---|---|
| Setup and diagnostics | `setup`, `docs` | `unity_install_package`, `unity_open_project`, `unity_get_status`, `unity_doctor`, `unity_docs` |
| Call control | `control`, `batch`, `wait` | `unity_call`, `unity_list_tools`, `unity_job`, `unity_cancel`, `unity_batch`, `unity_wait_for` |
| Editor and project | `editor`, `project`, `packages`, `build`, `pipeline` | `unity_manage_editor`, `unity_manage_dialog`, `unity_manage_undo`, `unity_manage_project_settings`, `unity_manage_packages`, `unity_manage_build` |
| Scripts and code | `scripts` | `unity_edit_script`, `unity_manage_script`, `unity_run_command`, `unity_reflect`, `unity_invoke_member` |
| Scenes and objects | `scenes`, `gameobjects`, `prefabs` | `unity_manage_scene`, `unity_manage_gameobject`, `unity_get_object_data`, `unity_manage_prefab` |
| Assets and content | `assets`, `materials`, `animation`, `effects`, `modeling`, `physics`, `cameras`, `rendering` | `unity_manage_asset`, `unity_manage_material`, `unity_manage_shader_graph`, `unity_manage_animation`, `unity_manage_timeline`, `unity_manage_vfx_graph`, `unity_manage_terrain`, `unity_manage_rendering` |
| UI authoring | `ui` | `unity_manage_ugui`, `unity_manage_uitk` |
| Play-testing | `playtest`, `player` | `unity_simulate_input`, `unity_ui_interact`, `unity_player_command`, `unity_player_journey` |
| Capture and visual checks | `capture` | `unity_camera_capture`, `unity_capture_editor_window`, `unity_record`, `unity_visual_baseline`, `unity_visual_compare` |
| Observability and tests | `observability`, `tests` | `unity_read_console`, `unity_editor_log`, `unity_manage_profiler`, `unity_analyze_memory`, `unity_frame_debugger`, `unity_run_tests` |

The server also provides MCP prompts for common workflows (`verify-change`, `playtest`, `fix-compile-errors`, `diagnose-connection`, `scene-overview`, `safe-bulk-edit`, `perf-snapshot`, `prefab-safe-edit`) and an agent skill with Unity domain guides in [skills/unity-mcp](skills/unity-mcp/).

Tools marked *Experimental* in the tool list are the newer ones. Their parameters and results may still change in a minor release. `unity_list_tools` reports them with `stability: "experimental"` when it returns whole descriptions. The other tools are the stable set, which includes the 25-tool core. A change to a stable tool that can break a caller is listed under *Changed* in the [changelog](CHANGELOG.md).

<details>
<summary>Full tool list</summary>

<!-- unity-mcp-tools:start -->
176 tools. Local tools are registered by the MCP server; workflows that invoke Unity still require a connected editor. Unity Editor tools appear once the editor is connected and are always reachable through `unity_call`. Filter the live list with `unity_list_tools` (`query`, `tag`, `compact`). Which tools your client's list advertises is set by `UNITY_MCP_PROFILE` (`core` by default, `full`, or tags/tool names) and `unity_manage_tools`; hidden tools stay callable.

Advertised size: `core` (default) 25 tools, 35 KB (about 8,800 tokens); `full` 176 tools, 343 KB (about 85,900 tokens), estimating a token as 4 bytes.

85 tools are marked *Experimental*. Their parameters and results may change in a minor release.

**Local tools** (62, always available):

| Tool | Tags | What it does |
|---|---|---|
| `unity_asset_transaction` | `assets` | Checkpoint a reviewed sequence of asset and guarded prefab edits. |
| `unity_blender` | `assets`, `animation`, `authoring` | *Experimental.* Inspect the live Blender selection or export it to Assets/UnityMcpStage. |
| `unity_asset_provider` | `assets`, `authoring` | *Experimental.* Quote one image generation offline. |
| `unity_semantic_diff` | `assets`, `diagnostics` | *Experimental.* Compare Unity text assets and their metadata by object, component, property and prefab override. |
| `unity_semantic_merge` | `assets`, `diagnostics` | *Experimental.* Three-way merge one Force Text asset under Assets from Git revisions. |
| `unity_project_context` | `assets`, `diagnostics`, `scripting` | *Experimental.* Search project source, C# declarations, Unity GUID references and selected docs. |
| `unity_project_memory` | `assets`, `diagnostics`, `testing` | *Experimental.* Search assets and decisions. |
| `unity_quality_audit` | `assets`, `testing`, `diagnostics` | *Experimental.* Audit Assets for GUID collisions, broken scene and prefab links, missing scripts, duplicate content and layer or component policy… |
| `unity_build_matrix` | `build`, `testing` | *Experimental.* Compare exported Unity DetailedBuildReport files per platform, rank packed asset size and growth, and check row budgets. |
| `unity_preview_asset` | `capture` | Validate and preview a Shader/Material, AnimationClip or VFX asset in a temporary additive scene. |
| `unity_call` | `control` | Invoke any tool of this server by name — local or Unity Editor — even when it is absent from your cached tool list or your client refuses… |
| `unity_cancel` | `control` | List in-flight calls or cancel one by requestId. |
| `unity_job` | `control` | Track a detached Unity tool call. |
| `unity_list_tools` | `control` | List visible and hidden tools. |
| `unity_manage_tools` | `control` | Choose which unity-mcp tools your client's tool list ADVERTISES this session (token economy; nothing is ever made uncallable). |
| `unity_recommend` | `control`, `docs` | *Experimental.* Plan a task with ranked tools, prerequisites and ordered examples for supported workflows. |
| `unity_workflow` | `control`, `testing` | *Experimental.* Track and resume Editor work. |
| `unity_activity_history` | `diagnostics`, `workflow` | *Experimental.* Measure calls and response size. |
| `unity_docs` | `docs` | Fetch official Unity scripting documentation (docs.unity3d.com ScriptReference) for a class or member and return it as readable text. |
| `unity_manage_dialog` | `editor` | Inspect and answer Unity dialogs, including startup Package Manager errors and project-already-open errors BEFORE the editor plugin/bridge… |
| `unity_debug_session` | `editor`, `diagnostics` | *Experimental.* Trace C# source lines or exceptions in the selected Windows Unity Editor with Debug code optimization. |
| `unity_editor_peers` | `multiplayer`, `testing`, `editor` | *Experimental.* List this project's Editor, virtual players and ParrelSync clones. |
| `unity_editor_log` | `observability` | Read the Unity Editor's log file (Editor.log) straight from disk: answers while the editor is frozen, mid domain reload, in Safe Mode or… |
| `unity_pipeline` | `pipeline` | Drive Unity's official com.unity.pipeline command server (Unity 6.0+; an OPTIONAL package in the user's project) for command families… |
| `unity_list_players` | `player` | Discover development players and commands, including project methods. |
| `unity_player_command` | `player` | Call a development player by pid or playerId. |
| `unity_player_firewall` | `player`, `diagnostics` | Inspect Windows Defender Firewall alerts for standalone players built under a Unity project, including alerts that outlive the player. |
| `unity_runtime_inspect` | `player`, `diagnostics` | *Experimental.* Inspect development-player objects, watch values and compare clients. |
| `unity_flight_recorder` | `player`, `diagnostics`, `testing` | *Experimental.* Record and export player incident timelines and input replays. |
| `unity_replay` | `player`, `diagnostics`, `testing` | *Experimental.* Scrub or compare gameplay recordings, or diagnose a pair of mission traces offline. |
| `unity_profile_player` | `player`, `profiling` | Capture a bounded gameplay CPU profiler frame window on the explicitly selected local standalone development player. |
| `unity_demonstration` | `player`, `testing` | *Experimental.* Turn a development-player demonstration into a reviewable unity_gameplay_scenario. |
| `unity_gameplay_scenario` | `player`, `testing` | *Experimental.* Execute a development-player gameplay test with project observations, timed assertions, screenshots and recorded values. |
| `unity_player_journey` | `player`, `testing` | Replay UI and image checks. |
| `unity_playtest_lab` | `player`, `testing` | *Experimental.* Launch configured development builds in fresh role profiles, run seeded scenarios and retain per-trial evidence and failure clips. |
| `unity_android_device` | `player`, `testing`, `android` | *Experimental.* Install a pinned development APK or test an enrolled Android device. |
| `unity_investigate` | `player`, `testing`, `diagnostics` | *Experimental.* Reproduce a gameplay assertion failure, save a regression replay and isolate a shorter failing sequence. |
| `unity_multiplayer_scenario` | `player`, `testing`, `multiplayer` | *Experimental.* Coordinate 2–8 named development players. |
| `unity_network_simulation` | `player`, `testing`, `multiplayer` | *Experimental.* Simulate latency, jitter, loss and disconnection on an opted-in development transport. |
| `unity_soak` | `player`, `testing`, `multiplayer`, `accessibility` | *Experimental.* Exercise repeated multiplayer disconnect/recovery and accessibility profiles on an explicit player group or a trusted Playtest Lab build. |
| `unity_game_explorer` | `player`, `testing`, `simulation` | *Experimental.* Explore a disposable development player. |
| `unity_play_agent` | `player`, `testing`, `simulation` | *Experimental.* Drive a development player to collect targets or plan from live mission rules. |
| `unity_explore` | `player`, `testing`, `ui` | *Experimental.* Survey uGUI or UI Toolkit menus in a disposable development player. |
| `unity_pixel_history` | `profiling`, `rendering` | *Experimental.* Inspect RenderDoc draws. |
| `unity_performance_regression` | `profiling`, `testing` | *Experimental.* Find the first sampled performance regression across ordered profiler snapshots. |
| `unity_change_review` | `project`, `assets`, `workflow` | *Experimental.* Checkpoint saved project files, review changes, and preview or apply selective rollback with recovery copies. |
| `unity_cli` | `setup` | Run a command with the official Unity CLI (`unity <args…>`) — editor installs, module management, project listing, auth, licensing (e.g.… |
| `unity_doctor` | `setup` | Check Unity installations, processes, discovery, compilation, package, live bridge, host conflicts and server/Editor/player versions. |
| `unity_focus_editor` | `setup` | Windows only. Bring Unity to the foreground and restore if minimized. |
| `unity_get_status` | `setup` | Report Unity bridge connectivity and, optionally, whether a Unity project already has the unity-mcp package (local clone, GitHub, package… |
| `unity_install_package` | `setup` | Install the package and configure MCP hosts. |
| `unity_list_editors` | `setup` | List installed Unity editor versions. |
| `unity_observe_editor_exit` | `setup` | Observe a separately approved Editor shutdown. |
| `unity_open_project` | `setup` | Launch a Unity project in the editor version it requests; returns processId (checks for a running or still-loading editor first and… |
| `unity_upgrade_rehearsal` | `setup`, `testing` | *Experimental.* Rehearse an Editor or UPM upgrade in an isolated copy. |
| `unity_regression_test` | `testing` | *Experimental.* Generate a standalone Unity Test Framework PlayMode regression test from a failed single-player scenario or investigation. |
| `unity_bisect` | `testing`, `diagnostics` | *Experimental.* Locate the first failing archived build from ordered playtests, saved lab evidence or repeated CPU captures. |
| `unity_quest_graph` | `testing`, `level-design`, `accessibility` | *Experimental.* Find unreachable dialogue, broken links and unwinnable quest states. |
| `unity_save_lab` | `testing`, `player` | *Experimental.* Rehearse versioned JSON save migrations and recovery tests on project fixtures. |
| `unity_balance` | `testing`, `simulation` | *Experimental.* Simulate seeded encounters and economy progression from a project model. |
| `unity_economy` | `testing`, `simulation` | *Experimental.* Simulate seeded resource progression, compare costs and rewards against play data, and locate bottlenecks. |
| `unity_design_import` | `ui/ugui`, `assets` | *Experimental.* Convert a Figma frame or layered PSD offline for unity_design_sync. |

**Unity Editor tools** (114, available once Unity is connected):

| Tool | Tags | What it does |
|---|---|---|
| `unity_tilemap_authoring` | `2d`, `level-design`, `physics` | *Experimental.* Create and paint 2D Tilemaps, inspect collider coverage and test platformer routes in cell coordinates. Actions: `preview`, `apply`, `analyze` |
| `unity_manage_animation` | `animation` | Author controllers and clips. Actions: `play_state`, `crossfade`, `sample_clip`, `get_runtime`, `configure_animator`, `create_override_controller`, `set_overrides`, `get_overrides`, `get_animator_info`, `get_parameters`, `set_parameter`, `get_clips`, `get_states`, `get_clip_info`, `create_controller`, `get_controller`, `add_layer`, `update_layer`, `remove_layer`, `add_event`, `remove_event`, `set_events`, `add_state_machine`, `add_parameter`, `add_state`, `set_default_state`, `add_transition`, `create_blend_tree`, `create_clip`, `set_curve`, `remove_curve`, `assign_controller` |
| `unity_manage_animation_import` | `animation` | Inspect/configure model animation import, humanoid bone mapping, source avatars and root-motion/loop/retarget clip settings. Actions: `get`, `configure`, `bake_clip` |
| `unity_manage_timeline` | `animation` | Create and inspect Timeline assets; add/update/remove tracks and clips, assign a PlayableDirector, bind tracks, and evaluate at a time. Actions: `create_signal`, `add_signal`, `update_signal`, `remove_signal`, `wire_signal`, `get_reactions`, `status`, `create`, `get`, `add_track`, `update_track`, `remove_track`, `add_clip`, `update_clip`, `remove_clip`, `assign`, `bind`, `evaluate`, `play`, `pause`, `stop` |
| `unity_retarget_animation` | `animation` | *Experimental.* Retarget generic clips with optional rest pose and foot contact correction. Actions: `preview`, `apply` |
| `unity_character_lab` | `animation`, `character`, `authoring` | *Experimental.* Inspect or build rigs, analyze skin weights and animation, compare retargeting or solve IK. Actions: `inspect_rig`, `compare_retarget`, `skin_weights`, `analyze_clip`, `solve_ik`, `apply_ik`, `preview_rig`, `apply_rig` |
| `unity_animation_diagnostics` | `animation`, `diagnostics` | *Experimental.* Measure clip foot slide, bone jitter, pose jumps, root travel and humanoid foot IK. Actions: `inspect`, `analyze` |
| `unity_asset_generate` | `assets` | *Experimental.* Generate local tileable PNG textures with optional normal maps, sprites or synthesized WAV effects. Actions: `preview`, `apply` |
| `unity_find_asset_references` | `assets` | Find imported assets in a folder that directly depend on the target asset path. |
| `unity_find_in_file` | `assets` | Search for text patterns in project files (like grep) |
| `unity_find_project_assets` | `assets` | Find assets in the project by type, name, or label |
| `unity_manage_asset` | `assets` | Find, import, copy, move or delete assets. Actions: `find`, `get_info`, `get_dependencies`, `move`, `copy`, `delete`, `import` |
| `unity_manage_asset_checkpoint` | `assets` | Checkpoint asset files and metadata for recovery. Actions: `create`, `get`, `list`, `restore`, `delete` |
| `unity_manage_scriptable_object` | `assets` | Edit ScriptableObjects and serialized fields. Actions: `list_types`, `create`, `get`, `set`, `find` |
| `unity_manage_texture` | `assets` | Author textures. Create PNGs/sprites or edit import settings. Actions: `create`, `create_sprite`, `set_import_settings`, `get_info` |
| `unity_verify_asset_dependencies` | `assets` | After moving or editing an asset, check whether each named owner has the target in its imported dependency graph. |
| `unity_manage_sprite_sheet` | `assets`, `animation` | Slice a source texture into named sprite subassets or create sprite animation clips and a controller. Actions: `slice`, `create_animation` |
| `unity_asset_migrate` | `assets`, `animation`, `gameobjects` | *Experimental.* Preview and apply a model swap on existing scene renderers with bone, material, socket and collider checks. Actions: `preview`, `apply` |
| `unity_model_revision` | `assets`, `gameobjects`, `physics` | *Experimental.* Compare a staged static model export with a scene prop and apply a reviewed mesh update in place. Actions: `preview`, `apply` |
| `unity_asset_pipeline` | `assets`, `rendering`, `physics` | *Experimental.* Inspect geometry, prepare model imports, pack texture channels and set up scene LODs or box colliders. Actions: `inspect`, `preview`, `apply` |
| `unity_manage_addressables` | `assets/addressables` | Manage Addressables 2+ groups and labels. Actions: `status`, `init`, `list_groups`, `create_group`, `remove_group`, `mark`, `unmark`, `set_address`, `add_label`, `remove_label`, `find`, `analyze`, `build`, `build_status` |
| `unity_inspect_references` | `assets/references` | *Experimental.* Find serialized fields referencing an asset. |
| `unity_audio_engineering` | `audio`, `diagnostics`, `authoring` | *Experimental.* Author mixer routing and snapshot gain, measure clip PCM and diagnose scene audio. Actions: `inspect_mixer`, `create_mixer`, `add_group`, `set_group_volume`, `route_source`, `analyze_clip`, `audit_scene` |
| `unity_mission_authoring` | `authoring`, `gameplay` | *Experimental.* Check mission rules and generate a playable, editable definition and runner prefab. Actions: `inspect`, `preview`, `generate` |
| `unity_studio_review` | `authoring`, `scene` | *Experimental.* Compare, approve and reverse scene layout and source edits in Unity MCP Studio. Actions: `prepare`, `inspect`, `history`, `open`, `select`, `lock`, `unlock`, `accept`, `reject`, `revert`, `close`, `contrast` |
| `unity_batch` | `batch` | Group Editor operations with references. |
| `unity_manage_build` | `build` | Inspect settings and build players. Actions: `get_settings`, `get_scenes`, `set_scenes`, `switch_platform`, `build`, `build_status`, `build_report`, `switch_status`, `get_player_settings` |
| `unity_cinematic_director` | `camera`, `cinematics`, `capture` | *Experimental.* Plan, record and play camera motion, bake editable clips, and compare storyboards with sampled Timeline animation, framing and cues. Actions: `plan`, `storyboard`, `timeline_audit`, `timeline_storyboard`, `save_clip`, `play`, `stop`, `record_start`, `record_stop`, `status` |
| `unity_manage_cinemachine` | `cameras` | Rig Cinemachine cameras. Actions: `status`, `list`, `setup_brain`, `create_camera`, `get`, `set`, `add_component`, `add_extension`, `remove_component`, `set_priority`, `activate`, `set_blend`, `impulse` |
| `unity_asset_preview` | `capture` | Preview lifecycle used by unity_preview_asset. Actions: `list`, `inspect`, `begin`, `sample`, `background`, `end`, `thumbnails` |
| `unity_camera_capture` | `capture` | Take a screenshot. For overlays use source=screen with view=game in Play Mode. |
| `unity_capture_editor_window` | `capture` | Capture an open Editor window. |
| `unity_capture_multi_angle` | `capture` | Frame a PNG grid. Orbit up to 64 cells. |
| `unity_manage_scene_view` | `capture` | Scene view camera. get: pivot, rotation, size, distance, orthographic, 2D mode, camera position/FOV. Actions: `get`, `frame`, `look_through`, `align_camera`, `set` |
| `unity_record` | `capture` | Record frames. Start returns recordingId. Actions: `start`, `mark`, `stop`, `status`, `analyze`, `list`, `delete`, `encode`, `encoders` |
| `unity_capture_ab` | `capture/visual` | Render A/B. Temporary scene changes are restored. |
| `unity_capture_buffers` | `capture/visual` | Render buffers. Capture depth, normals or color offscreen. |
| `unity_visual_baseline` | `capture/visual` | Test baselines. Delete requires confirm:true. Actions: `save`, `check`, `list`, `delete` |
| `unity_visual_compare` | `capture/visual` | Diff images. Compare PNGs, JPEGs or captures for visual regressions. |
| `unity_visual_pick` | `capture/visual` | *Experimental.* Identify opaque mesh renderers, material slots and world positions at a pixel or region in a camera image. Actions: `capture`, `pick` |
| `unity_execute_menu_item` | `editor` | Invoke a Unity Editor menu item. |
| `unity_manage_capabilities` | `editor` | Report this editor's exact Unity/package versions and feature availability probes separately from recorded live-test evidence. Actions: `get`, `record_validation` |
| `unity_manage_editor` | `editor` | Control and observe the Unity Editor: play mode, asset refresh and compilation, editor state, auto-tick, authoring root, project info and… Actions: `play`, `pause`, `stop`, `step`, `is_playing`, `refresh_assets`, `observe_artifact_quiescence`, `is_compiling`, `get_state`, `get_auto_tick`, `set_auto_tick`, `get_authoring_root`, `set_authoring_root`, `get_project_info`, `execute_menu_item` |
| `unity_manage_undo` | `editor` | Read history or undo and redo changes. Actions: `undo`, `redo`, `history` |
| `unity_game_view` | `editor`, `capture` | *Experimental.* Inspect or temporarily change an open Game view resolution or Simulator device and rotation. Actions: `get`, `list`, `set`, `restore`, `abandon` |
| `unity_team` | `editor`, `control` | *Experimental.* Reserve scene subtrees or assets for Editor edits, share inspections and audit activity. Actions: `status`, `claim`, `renew`, `release`, `inspect`, `check`, `history` |
| `unity_manage_particles` | `effects` | Built-in ParticleSystem + LineRenderer/TrailRenderer authoring. Actions: `create`, `get`, `set`, `play`, `stop`, `pause`, `restart`, `simulate`, `list_presets`, `create_line`, `set_line`, `add_trail` |
| `unity_manage_vfx_graph` | `effects` | Edit VFX Graph, bake SDFs and control effects. Actions: `status`, `list_templates`, `create_asset`, `create_subgraph`, `instantiate`, `get_info`, `list_exposed`, `set_exposed`, `reset_exposed`, `send_event`, `play`, `stop`, `pause`, `reinit`, `simulate`, `list_node_types`, `get_graph`, `edit_graph`, `bake_sdf` |
| `unity_get_object_data` | `gameobjects` | Dump the serialized (inspector-visible) data of any Unity object as JSON — GameObjects, Components, or assets. |
| `unity_get_selection` | `gameobjects` | Read selection. Returns scene objects, project assets and active identity. |
| `unity_manage_gameobject` | `gameobjects` | Create, destroy, find, inspect, or modify GameObjects and their Components. Actions: `find`, `get_components`, `get_properties`, `set_properties`, `create`, `destroy`, `add_component`, `remove_component`, `set_parent`, `set_active` |
| `unity_manage_transform` | `gameobjects` | Get or set Transform properties (position, rotation, scale, parent) with convenience operations like look_at and reset Actions: `get`, `set`, `look_at`, `reset`, `world_to_local`, `local_to_world` |
| `unity_set_selection` | `gameobjects` | Set selection. Empty clears it. |
| `unity_repair` | `gameobjects`, `level-design`, `ui/ugui` | *Experimental.* Preview, apply and verify a targeted scene repair with guarded rollback. Actions: `preview`, `apply`, `verifyPlay`, `accept`, `revert`, `checkBuildScenes` |
| `unity_scene_session` | `gameobjects`, `observability` | *Experimental.* Track saved objects across reloads and apply reviewed active-state changes. Actions: `bind`, `resolve`, `subscribe`, `poll`, `unsubscribe`, `apply` |
| `unity_guarded_edit` | `gameobjects`, `prefabs` | *Experimental.* Guard scene and prefab edits against stale values. Actions: `inspect`, `edit` |
| `unity_explain` | `gameobjects`, `ui/uitk`, `materials` | *Experimental.* Trace a field, USS style or shader value to its source. |
| `unity_manage_input_actions` | `input`, `assets` | *Experimental.* Author Input System actions. Actions: `query`, `validate`, `preview`, `apply` |
| `unity_environment_kit` | `level-design`, `prefabs`, `authoring` | *Experimental.* Preview and apply reusable prefab placements and environment variants without changing asset files. Actions: `preview`, `apply`, `set_lock` |
| `unity_world_authoring` | `level-design`, `prefabs`, `physics` | *Experimental.* Generate a seeded environment from biome rules, sampled ground and weighted prefab palettes. Actions: `preview`, `apply` |
| `unity_manage_material` | `materials` | Create material assets, inspect shader properties, change shaders, set properties/colors/textures/keywords, or assign materials to renderers Actions: `create`, `get_info`, `set_shader`, `set_property`, `set_color`, `assign` |
| `unity_manage_shader_graph` | `materials/shaders` | Inspect shaders, edit Shader Graph nodes and edges, and render compiled graph previews. Actions: `create`, `create_subgraph`, `info`, `create_material`, `set_property_default`, `shader_info`, `list_node_types`, `get_graph`, `edit_graph`, `render_preview` |
| `unity_manage_probuilder` | `modeling` | Edit ProBuilder and mesh topology. Actions: `create_shape`, `get_mesh_info`, `extrude_faces`, `set_face_material`, `delete_faces`, `convert_to_probuilder`, `topology` |
| `unity_manage_terrain` | `modeling/terrain` | Sculpt and paint terrain. Actions: `create`, `get`, `set_heights`, `import_heightmap`, `export_heightmap`, `sample_height`, `add_layer`, `paint_layer`, `paint_by_rule`, `remove_layer`, `add_tree_prototype`, `place_trees`, `clear_trees`, `add_detail`, `paint_details` |
| `unity_navigation` | `navigation`, `authoring` | *Experimental.* Bake scoped NavMesh surfaces, author links and check routes for a selected agent. Actions: `agents`, `route`, `preview_surface`, `apply_surface`, `preview_link`, `apply_link` |
| `unity_npc_lab` | `navigation`, `physics`, `ai` | *Experimental.* Evaluate an NPC's vision and NavMesh routes, explain its decisions or rehearse an encounter with remembered sightings. Actions: `sense`, `route`, `decide`, `rehearse` |
| `unity_evaluate_expression` | `observability` | Read a predefined Unity Editor property. |
| `unity_debug_timeline` | `observability`, `testing` | *Experimental.* Trace Play frames with watches, logs, buttons and a trigger PNG. Actions: `start`, `read`, `status`, `mark`, `stop`, `clear` |
| `unity_trace_writes` | `observability`, `testing` | *Experimental.* Trace field assignments with before/after, frame, writer stack and source line. Actions: `sites`, `start`, `status`, `read`, `stop`, `clear` |
| `unity_read_console` | `observability/console` | Read Unity Editor console logs (errors, warnings, info). |
| `unity_analyze_memory` | `observability/performance` | Inspect memory. Read .snap files with Memory Profiler or use live_memory without a package. Actions: `summary`, `top_objects`, `by_type`, `compare`, `references`, `retaining_paths`, `live_memory` |
| `unity_analyze_profiler` | `observability/performance` | Analyze recorded Profiler frames. Actions: `top_markers`, `marker`, `spikes`, `gc`, `frame_summary`, `compare` |
| `unity_frame_debugger` | `observability/performance` | Unity Frame Debugger: enable (freezes rendering on one frame; pauses play mode — always disable when done, MCP also auto-disables on… Actions: `status`, `enable`, `disable`, `events`, `event` |
| `unity_manage_profiler` | `observability/performance` | Profile Unity. Sample performance and memory or save and load recordings. Actions: `memory_summary`, `asset_memory`, `frame_timing`, `gc_info`, `capture_player`, `start`, `stop`, `status`, `clear`, `save`, `save_comparison`, `load`, `counters`, `list_counters`, `memory_snapshot`, `list_snapshots` |
| `unity_manage_packages` | `packages` | List, add, remove, or inspect Unity Package Manager (UPM) packages. Actions: `list`, `add`, `remove`, `search`, `info` |
| `unity_manage_asset_store` | `packages/asset-store` | Search and inspect Asset Store packages. Actions: `status`, `list_cached`, `inspect`, `import`, `search_owned`, `search_store`, `details`, `download`, `download_status`, `download_cancel` |
| `unity_manage_physics` | `physics` | Inspect physics and author materials/joints. Actions: `sphere_cast`, `box_cast`, `capsule_cast`, `create_material`, `set_material`, `assign_material`, `add_joint`, `configure_joint`, `get_joints`, `apply_force`, `simulate_validation`, `raycast`, `overlap_sphere`, `overlap_box`, `get_colliders`, `get_rigidbody`, `get_settings` |
| `unity_spatial_solve` | `physics`, `level-design` | *Experimental.* Rank 3D placements by clearance, camera sightline, swept path and ballistic jump constraints. |
| `unity_validate_level` | `physics`, `level-design` | *Experimental.* Check objective routes and movement constraints. Actions: `routes`, `playtest_analysis` |
| `unity_trace_physics_events` | `physics`, `observability` | *Experimental.* Trace contacts in Play Mode. Actions: `start`, `read`, `stop`, `clear` |
| `unity_physics_lab` | `physics`, `simulation`, `vehicle` | *Experimental.* Plan and run bounded drop, spring-joint, joint-breakage and four-point vehicle suspension trials in a temporary local physics scene. Actions: `plan`, `simulate` |
| `unity_simulate_input` | `playtest/input` | Replay or send input. Actions: `status`, `list_devices`, `key_down`, `key_up`, `key_press`, `combo`, `type_text`, `mouse_move`, `mouse_click`, `mouse_drag`, `scroll`, `touch_tap`, `touch_swipe`, `gamepad`, `release_all`, `record_start`, `record_stop`, `replay` |
| `unity_ui_interact` | `playtest/ui` | Inspect and drive uGUI and UI Toolkit. Actions: `hit_test`, `click`, `find_elements`, `screen_rect`, `world_to_screen`, `set_text`, `submit` |
| `unity_manage_prefab` | `prefabs` | Create, edit and place prefabs. Actions: `instantiate`, `status`, `apply`, `revert`, `unpack`, `find_prefab_assets`, `create`, `create_variant`, `edit_contents`, `get_contents` |
| `unity_manage_project_settings` | `project` | Edit settings, tags and layers. Actions: `list_categories`, `get`, `set`, `list_tags`, `add_tag`, `remove_tag`, `list_layers`, `set_layer`, `add_layer`, `remove_layer`, `list_sorting_layers`, `add_sorting_layer`, `remove_sorting_layer` |
| `unity_manage_rendering` | `rendering` | Edit rendering. Configure lighting, pipelines, URP features, camera data and volumes. Actions: `pipeline_info`, `set_pipeline_asset`, `create_urp_asset`, `get_asset_settings`, `set_asset_settings`, `list_volumes`, `create_volume`, `create_profile`, `get_profile`, `list_override_types`, `add_override`, `set_override`, `remove_override`, `get_camera`, `set_camera`, `list_renderer_features`, `add_renderer_feature`, `set_renderer_feature`, `remove_renderer_feature`, `get_lighting`, `set_lighting`, `bake_lighting`, `bake_status`, `bake_cancel`, `bake_reflection_probes`, `clear_baked` |
| `unity_shader_lab` | `rendering`, `assets` | *Experimental.* Create a fixed ShaderLab template and check its imported diagnostics, keyword variants and GPU render differences. Actions: `preview`, `create`, `inspect`, `compare` |
| `unity_lighting_diagnostics` | `rendering`, `diagnostics` | *Experimental.* Check baked atlas assignments and shadow settings, measure exposure and compare lighting. Actions: `lightmaps`, `shadows`, `exposure`, `compare` |
| `unity_optimize` | `rendering`, `gameobjects` | *Experimental.* Benchmark renderer alternatives against paired timing and image budgets. Actions: `preview`, `apply`, `accept`, `revert`, `benchmark` |
| `unity_level_builder` | `scene`, `authoring`, `level-design` | *Experimental.* Build editable islands, spline roads, bridges, interiors, caves and groves. Actions: `preview`, `apply` |
| `unity_scene_perception` | `scene`, `camera`, `geometry` | *Experimental.* Survey camera composition, inspect bounds, project world points, pick bounds and find placement surfaces. Actions: `survey`, `inspect`, `project`, `pick`, `candidates` |
| `unity_find_scene_objects` | `scenes` | Find GameObjects in loaded scenes using Unity Search query syntax. |
| `unity_manage_scene` | `scenes` | Query, load, save, or create scenes in the Unity project. Actions: `get_hierarchy`, `get_open_scenes`, `load`, `save`, `create` |
| `unity_scene_query` | `scenes` | *Experimental.* Filter loaded GameObjects by serialized values and read fields across local and referenced components. |
| `unity_scene_query_edit` | `scenes`, `gameobjects`, `assets` | *Experimental.* Preview or apply serialized changes to 1–32 scene components or native assets in one Undo step. Actions: `preview`, `apply` |
| `unity_apply_text_edits` | `scripts` | Apply surgical text edits to a file (line-range replacements). |
| `unity_edit_script` | `scripts` | Edit a text file (C#, shader, uxml, uss, json, …) by exact string replacement. |
| `unity_manage_script` | `scripts` | Create, read, update, or delete C# scripts in the Unity project. Actions: `create`, `read`, `update`, `delete`, `list` |
| `unity_refactor` | `scripts`, `assets/references` | *Experimental.* Find C# callers and UnityEvents or rename a serialized field. Actions: `preview`, `apply`, `validate`, `callers` |
| `unity_invoke_member` | `scripts/eval` | Invoke live methods or set member values. Actions: `call`, `set_value` |
| `unity_reflect` | `scripts/eval` | Inspect C# types and live state. Actions: `get_type`, `get_member`, `search`, `get_value`, `list_members` |
| `unity_run_command` | `scripts/eval` | Compile and execute C# code inside the Unity Editor (no domain reload). Actions: `run`, `history`, `get`, `export`, `replay`, `clear_history` |
| `unity_multiplayer_playmode` | `testing`, `multiplayer` | *Experimental.* Discover this Editor and control native Multiplayer Play Mode scenarios. Actions: `status`, `list`, `inspect`, `create`, `start`, `stop`, `restore`, `invoke` |
| `unity_run_tests` | `tests` | Run Unity Test Framework tests and get structured results. (needs com.unity.test-framework; fallback: `list`/`run`) Actions: `list`, `run`, `status`, `cancel` |
| `unity_screen_flow` | `ui`, `authoring` | *Experimental.* Validate UI Toolkit screen navigation and generate an editable ScreenFlowDefinition asset. Actions: `inspect`, `preview`, `generate` |
| `unity_accessibility` | `ui`, `testing`, `accessibility` | *Experimental.* Check UI readability, color contrast, focus paths and simulated color vision. |
| `unity_localization` | `ui`, `testing`, `localization` | *Experimental.* Check translation coverage, placeholders, glyphs and per-locale text overflow. |
| `unity_manage_ugui` | `ui/ugui` | Build uGUI and wire events. Actions: `create_canvas`, `create_element`, `set_rect`, `layout`, `wire_event`, `unwire_event`, `list_events` |
| `unity_design_sync` | `ui/ugui`, `authoring` | *Experimental.* Preview or apply a local design to editable uGUI layers. Actions: `preview`, `apply`, `preview_sprites`, `apply_sprites`, `preview_recipe`, `apply_recipe`, `read_recipe` |
| `unity_trace_control` | `ui/ugui`, `observability` | *Experimental.* Trace a uGUI Button from a screen point, handle, label or selection to hit blockers, CanvasGroups, onClick listeners, prefab overrides… |
| `unity_trace_ui_events` | `ui/ugui`, `ui/uitk`, `observability` | *Experimental.* Observe actual UI event delivery and instrumented callback execution in Play Mode. Actions: `start`, `read`, `stop`, `clear` |
| `unity_manage_uitk` | `ui/uitk` | Author and inspect UI Toolkit. Actions: `create_uxml`, `create_uss`, `read`, `write`, `validate`, `edit_uxml`, `link_stylesheet`, `setup_document`, `get_visual_tree`, `modify_element`, `render` |
| `unity_trace_uitk` | `ui/uitk`, `observability` | *Experimental.* Trace a UI Toolkit element in a live UIDocument by name or panel point. |
| `unity_wait_for` | `wait` | Wait for a live member condition. Actions: `wait`, `status`, `cancel`, `list` |
<!-- unity-mcp-tools:end -->

</details>

## Supported hosts

`unity_install_package` detects the host connected to the server and configures it. Pass `hosts` to choose: one or more ids from the table, or `"all"` for every project-level host. Machine-wide config files are written only when the host is named. Any other MCP client works with the stdio command from the quick start.

| Host (`hosts` id) | Scope | MCP config file | Agent skill |
|---|---|---|---|
| VS Code + Copilot (`vscode`) | project | `.vscode/mcp.json` | `.github/skills/unity-mcp/` and `.github/agents/UnityWorker.agent.md` |
| Cursor (`cursor`) | project | `.cursor/mcp.json` | `.cursor/rules/unity-mcp.mdc` |
| Claude Code (`claude`) | project | `.mcp.json`, or the plugin | `.claude/skills/unity-mcp/`, or the plugin |
| Kiro (`kiro`) | project | `.kiro/settings/mcp.json` | `.kiro/steering/unity-mcp.md` |
| OpenAI Codex (`codex`) | project, trusted | `.codex/config.toml` | `.agents/skills/unity-mcp/` |
| Gemini CLI (`gemini`) | project | `.gemini/settings.json` | `.agents/skills/unity-mcp/` |
| Google Antigravity (`antigravity`) | project | `.agents/mcp_config.json` | `.agents/skills/unity-mcp/` |
| Zed (`zed`) | project, trusted | `.zed/settings.json` (`context_servers`) | `.agents/skills/unity-mcp/` |
| Windsurf / Devin Desktop (`windsurf`) | machine-wide | `devin/mcp_config.json` in the user config folder (legacy `~/.codeium/windsurf/mcp_config.json`) | `.agents/skills/unity-mcp/` |
| Cline (`cline`) | machine-wide | `~/.cline/data/settings/cline_mcp_settings.json` | `.agents/skills/unity-mcp/` |
| Claude Desktop (`claude-desktop`) | machine-wide | `claude_desktop_config.json` | none on disk; upload the skill in the app |
| GitHub Copilot CLI (`copilot-cli`) | machine-wide | `~/.copilot/mcp-config.json` | `.github/skills/unity-mcp/` and `.github/agents/UnityWorker.agent.md` |

Project-level files are written to the repository root when the Unity project sits inside a git repository, otherwise to the Unity project folder. Machine-wide entries pin `UNITY_PROJECT_PATH`, and the file is backed up once to `<file>.unity-mcp.bak`.

## Documentation

These pages, the skill's domain guides and the tool list are also published as a site: <https://deathwing.github.io/unity-mcp/>.

- [docs/install.md](docs/install.md): installation and host setup
- [docs/configuration.md](docs/configuration.md): environment variables and settings
- [docs/architecture.md](docs/architecture.md): how the server, the bridge and the Unity package fit together
- [docs/playtesting.md](docs/playtesting.md): play-testing in the editor and in development player builds
- [docs/custom-tools.md](docs/custom-tools.md): adding your own tools
- [docs/unity-official-tooling.md](docs/unity-official-tooling.md): unity-mcp next to Unity's official tooling
- [docs/validation.md](docs/validation.md): validated Unity versions and the live validation suites
- [docs/troubleshooting.md](docs/troubleshooting.md): connection and startup problems
- [CHANGELOG.md](CHANGELOG.md): release notes
- [CONTRIBUTING.md](CONTRIBUTING.md): development setup and checks
- [SECURITY.md](SECURITY.md): security model and reporting

## Security

The Unity package listens on the loopback interface only, and every connection must present a token that the editor generates per session and writes to a port file in the user's temp folder. `unity_run_command` (compiles and runs C#), `unity_invoke_member` (calls methods through reflection) and `unity_execute_menu_item` run code inside the editor by design, so an agent connected to unity-mcp can do whatever the editor process can do. `UNITY_MCP_DISABLED_TOOLS` blocks individual tools, and the optional HTTP endpoint refuses to bind a non-loopback address without a bearer token. See [SECURITY.md](SECURITY.md).

unity-mcp has no telemetry and sends no usage data anywhere. The few connections it makes beyond the loopback interface, and the tool or step that starts each one, are listed under [Network access](SECURITY.md#network-access).

## License

MIT. See [LICENSE](LICENSE).
