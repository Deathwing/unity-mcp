# Configuration

This page lists the environment variables that configure unity-mcp and describes tool profiles, the tool denylist, modal dialog policies, MCP prompts and MCP resources. Variables that only move a host's config file (`COPILOT_HOME`, `CLINE_MCP_SETTINGS_PATH` and similar) are in [install.md](install.md#manual-mcp-config-per-host). The launchers also set a few internal variables for the server process; those are not settings.

## Where a variable must be set

| Side | Set it in | Read by |
|---|---|---|
| Server | The `env` block of the server entry in your MCP host's config, or the shell that starts the server or the CLI | The Node server and `bin/cli.cjs` |
| Editor | The Unity Editor's own environment: set it before starting Unity, or Unity Hub when you launch editors from the Hub | The package inside the editor |
| Player | The environment of the development player process | The bridge compiled into a development build |

An editor that the server starts with `unity_open_project` inherits the server's environment.

## Server variables

| Variable | Default | Meaning |
|---|---|---|
| `UNITY_PROJECT_PATH` | none | The Unity project this server serves. Pins the scope to that project's editor. See [install.md](install.md#several-editors-and-project-scoping) |
| `UNITY_MCP_PORT` | `52719` | Port to try when no live port file is found. Used only while no project scope is set |
| `UNITY_MCP_HOST` | `127.0.0.1` | Host of the editor bridge |
| `UNITY_MCP_PROFILE` | `core` | Which tools the server advertises. See [Tool profiles](#tool-profiles) |
| `UNITY_MCP_DISABLED_TOOLS` | none | Comma-separated tools to block. See [Tool denylist](#tool-denylist) |
| `UNITY_MCP_CLI_TIMEOUT` | `15000` | CLI only: milliseconds to wait for the editor connection |
| `UNITY_MCP_PRETTY_RESULTS` | off | `1` or `true` indents the JSON text of tool results. By default a result is compact JSON on one line, which costs fewer tokens. The CLI always prints indented JSON |
| `UNITY_EDITOR_PATH` | none | Unity executable that `unity_open_project` starts. Without it the server looks for an installed editor that matches the project's version, and falls back to the newest installed editor |
| `UNITY_CLI_PATH` | none | Path to the Unity CLI binary for `unity_cli`. Without it `unity` must be on `PATH` |
| `UNITY_MCP_PRIVATE_RESULT_DIR` | none | An existing owner-private directory that `unity_player_command {resultPath}` may write results into (Windows and Linux) |

### Shared HTTP endpoint

These apply when the server runs with `--http` or `UNITY_MCP_HTTP`. The rules behind them are in [install.md](install.md#shared-http-endpoint).

| Variable | Default | Meaning |
|---|---|---|
| `UNITY_MCP_HTTP` | off | `1`, `true`, `yes` or `on` serves HTTP instead of stdio. `--stdio` on the command line overrides it |
| `UNITY_MCP_HTTP_PORT` | `8765` | Port. `--http <port>` takes precedence |
| `UNITY_MCP_HTTP_HOST` | `127.0.0.1` | Bind address. A non-loopback address requires `UNITY_MCP_HTTP_TOKEN` |
| `UNITY_MCP_HTTP_TOKEN` | none | Bearer token, at least 16 characters. When set, every request must carry it |
| `UNITY_MCP_HTTP_ALLOWED_HOSTS` | none | Comma-separated extra names accepted in the `Host` header |
| `UNITY_MCP_HTTP_ALLOWED_ORIGINS` | none | Comma-separated exact browser origins that are allowed in |
| `UNITY_MCP_HTTP_MAX_SESSIONS` | `16` | Maximum number of sessions, at least 1 |
| `UNITY_MCP_HTTP_IDLE_TIMEOUT_MS` | `1800000` | A session with no open request or stream for this long is closed. `0` means never |
| `UNITY_MCP_HTTP_MAX_BODY_BYTES` | `4194304` | Maximum request body size, at least 1024 |

## Editor variables

| Variable | Default | Meaning |
|---|---|---|
| `UNITY_MCP_PORT` | `52719` | First port the editor's listener tries; it then tries the next nine. Setting it also starts the listener in a `-batchmode -runTests` editor, which otherwise opens none |
| `UNITY_MCP_MAX_CLIENTS` | `8` | Connection limit, 1 to 64. Overrides `maxClients` in `ProjectSettings/UnityMCP.json`; the `-unityMcpMaxClients` launch argument overrides both. See [install.md](install.md#connection-limit) |
| `UNITY_MCP_DISABLE` | off | `1`, `true` or `yes`: the package does not start its listener |
| `UNITY_MCP_DISABLED_TOOLS` | none | Tools that operations inside `unity_batch` may not call. Merged with the list the server passes along |
| `UNITY_MCP_AUTHORING_ROOT` | `Assets` | Default authoring root. Content-authoring writes resolve bare paths against it and are confined to it; reads and edits of existing files are not. `unity_manage_editor {action:"set_authoring_root"}` changes it for the session |
| `UNITY_MCP_MODAL_SAVE_POLICY` | `ask` | Default answer to "save your changes?" prompts: `ask`, `save` or `discard`. See [Modal dialog policies](#modal-dialog-policies) |
| `UNITY_MCP_MODAL_EXTERNAL_POLICY` | `reload` | Default answer to "modified externally, reload?" prompts: `reload` or `ask` |
| `UNITY_MCP_NATIVE_DIALOGS` | per platform | Native dialog scanning and answering. See the table below |
| `UNITY_MCP_USAGE_LOG` | off | `1` or `true` records a local usage aggregate of `unity_run_command` in `Library/UnityMCP/run-command-usage.jsonl` |
| `UNITY_MCP_BASELINE_DIR` | `VisualBaselines` | Project-relative folder for `unity_visual_baseline` files. Must stay inside the project and outside `Library/`, `Packages/`, `ProjectSettings/`, `UserSettings/` and `Logs/` |
| `UNITY_MCP_FFMPEG` | none | Path to ffmpeg for `unity_record {action:"encode"}`. Otherwise ffmpeg is taken from `PATH` or the `ffmpegPath` parameter |

`UNITY_MCP_NATIVE_DIALOGS` values:

| Value | Windows | macOS | Linux (X11) |
|---|---|---|---|
| unset | Detect and answer | Detect only | Off |
| `1`, `on`, `answer` | Detect and answer | Detect and answer | Detect and answer (by key only) |
| `detect` | Detect only | Detect only | Detect only (window title only) |
| `0`, `off` | Off | Off | Off |

With native scanning off, Unity 6000.7 and newer still report dialogs through the editor's own dialog events. Platform details are in [troubleshooting.md](troubleshooting.md#modal-dialogs).

## Player variable

| Variable | Default | Meaning |
|---|---|---|
| `UNITY_MCP_PLAYER_ID` | `player-<pid>` | Label of a development player in `unity_list_players`. The `-mcpPlayerId <id>` launch argument takes precedence |

Variables read only by the validation scripts are listed in [validation.md](validation.md#live-validation-scripts).

## Tool profiles

A profile decides which tools the server advertises in the MCP tool list. It is a token-economy setting: a hidden tool stays callable by name and through `unity_call`. Only the [denylist](#tool-denylist) blocks a tool.

`UNITY_MCP_PROFILE` sets the profile at startup:

| Value | Advertised tools |
|---|---|
| `core` (default) | 25 tools: `unity_get_status`, `unity_doctor`, `unity_editor_log`, `unity_open_project`, `unity_job`, `unity_cancel`, `unity_manage_editor`, `unity_manage_dialog`, `unity_read_console`, `unity_manage_script`, `unity_edit_script`, `unity_apply_text_edits`, `unity_find_in_file`, `unity_reflect`, `unity_run_command`, `unity_get_object_data`, `unity_manage_scene`, `unity_manage_gameobject`, `unity_manage_transform`, `unity_find_scene_objects`, `unity_find_project_assets`, `unity_camera_capture`, plus the three that are always advertised |
| `full` (also `all`) | Every tool |
| Comma-separated list | Any mix of `core`, `full`, tags and tool names, for example `core,prefabs,unity_manage_build` |

- `unity_list_tools`, `unity_call` and `unity_manage_tools` are advertised in every profile.
- Tags match by path segment: `scripts` also covers `scripts/eval`.
- Tool names may be bare (`manage_build`) or prefixed (`unity_manage_build`).

`unity_manage_tools` changes the advertised set for the current session:

| Action | Effect |
|---|---|
| `status` (default) | The profile, the advertised and hidden tools, hidden counts per tag, and tools disabled by the denylist |
| `activate` | Advertise the given `tags` and/or `tools` |
| `deactivate` | Hide the given `tags` and/or `tools` |
| `reset` | Return to the startup profile |

The last operation that matches a tool decides; with none, the startup profile does. When the advertised set changes the server sends `notifications/tools/list_changed`. A host that ignores that notification keeps its old list, and `unity_call {tool, params}` still reaches every tool.

`unity_list_tools` lists hidden tools with `advertised:false`, and `unity_get_status` includes a short profile summary. Over the shared HTTP endpoint each session has its own profile. The out-of-band CLI has no advertised list, so profiles do not apply to it.

## Tool denylist

Disabling `asset_migrate` also disables `model_revision`, which uses the migration tool for its preview and apply steps. You can disable `model_revision` alone while keeping ordinary migrations available.

`UNITY_MCP_DISABLED_TOOLS` is a comma-separated list of tool names, bare or `unity_`-prefixed.

- A listed tool is removed from every tool list and every call to it is refused with `TOOL_DISABLED`, including calls through `unity_call` and the CLI.
- The denylist wins over every profile and over `unity_manage_tools`.
- Listing `unity_pipeline` also blocks `pipeline:<command>` calls through `unity_call`.
- The server passes its denylist to `unity_batch`, so a batch cannot run a disabled tool. The editor adds its own `UNITY_MCP_DISABLED_TOOLS` to that list.

### Project denylist

`UNITY_MCP_DISABLED_TOOLS` binds only the server or CLI that reads it. A client that connects to the Editor without it is not bound, for example the CLI or a second server started without the variable. To have the Editor refuse tools for every client, list them as `disabledTools` in the project's `ProjectSettings/UnityMCP.json`, next to `maxClients`:

```json
{ "disabledTools": ["run_command", "invoke_member", "execute_menu_item"] }
```

- Names are bare or `unity_`-prefixed.
- The list covers the tools the Unity package runs. Tools the server runs itself, such as `unity_cli`, `unity_open_project`, `unity_install_package`, `unity_pipeline` and `pipeline:*` commands, or `unity_player_command`, never reach the Editor; only `UNITY_MCP_DISABLED_TOOLS` blocks them.
- The Editor answers a call to a listed tool with `TOOL_DISABLED`. In `unity_batch`, the operation fails with `TOOL_DISABLED` as its code. The Editor also leaves the tool out of the tool list it reports.
- An edit to the file applies to the next call, without a domain reload.
- If the file cannot be read, the Editor keeps the last list it read in this Editor session, also across domain reloads, and logs a warning. If it has read none yet and the file mentions `disabledTools`, it refuses every tool call with `TOOL_DISABLED`, naming the problem, until the file is fixed.
- The Editor refuses calls that the server makes on its own as well, so list only tools you want gone.

## Modal dialog policies

A modal dialog blocks the editor's main thread until it is answered. A policy lets the package answer two kinds of prompt by itself:

| Prompt | Policy values | Default | Environment default |
|---|---|---|---|
| "Do you want to save your changes?" | `ask`, `save`, `discard` | `ask` | `UNITY_MCP_MODAL_SAVE_POLICY` |
| "Modified externally, reload?" | `reload`, `ask` | `reload` | `UNITY_MCP_MODAL_EXTERNAL_POLICY` |

- `ask` reports the dialog instead of clicking.
- Change the policy at runtime with `unity_manage_dialog {action:"set_policy", saveChanges:"save"}` or `externalChange:"ask"`. Read it with `{action:"get_policy"}`.
- A policy set at runtime survives domain reloads and resets when the editor restarts. The environment variables set the default for every start.
- A policy applies to prompts raised from then on. A dialog that is already open is answered with `{action:"answer"}`.
- A policy clicks only where native dialog answering is on (see `UNITY_MCP_NATIVE_DIALOGS` above), and never answers a Yes/No or unrecognized dialog.
- `discard` loses unsaved work.

Saving the scene with `unity_manage_scene {action:"save"}` before a build avoids the save prompt.

### Unsaved changes before tests

With the Unity Test Framework installed, `unity_run_tests` checks scenes and Prefab Mode before starting a run. Under the default `ask` policy it returns `INVALID_ARGS` with `dirtyScenes` and starts no tests. Either save the changes yourself or choose the appropriate option for that run.

- `saveScenes:true` saves named scenes and changes in Prefab Mode. Save an untitled scene to a path first.
- `discardSceneChanges:true` permanently discards pending changes, including untitled scenes. Use it only for work you intend to lose.
- Passing both flags is invalid. With neither flag set to true, a configured `save` or `discard` policy applies directly, even when native dialog clicking is disabled.

Unity can mark scenes as modified during a Play Mode transition. The preflight waits briefly for restoration. If the contents match the saved files and the scene setup can be preserved, it can reopen them to clear stale flags. It compares binary files byte for byte and allows CRLF or LF line endings in Unity YAML. The result’s `sceneNote` describes any action taken.

## MCP prompts

The server provides MCP prompts that describe a workflow step by step with concrete tool calls. How a prompt is invoked depends on the client; Claude Code shows them as `/mcp__unity-mcp__<name>`, for example `/mcp__unity-mcp__playtest`.

| Prompt | Purpose |
|---|---|
| `verify-change` | After editing C# scripts: confirm the change compiled and is loaded, run the relevant EditMode tests, read the console lines logged since |
| `playtest` | Enter play mode, confirm frames advance, wait for a goal condition with a screenshot, read the console, then stop |
| `fix-compile-errors` | Read the compile errors, verify APIs with reflection and docs, fix them, repeat until the project compiles |
| `diagnose-connection` | `unity_get_status` and `unity_doctor`, then the fix for each editor state or failure |
| `scene-overview` | Read-only tour of the open scene: scenes, hierarchy, cameras, lights, UI, an optional focus object, a multi-angle capture |
| `safe-bulk-edit` | Plan a multi-object edit as a `unity_batch`, validate it with a dry run, apply it as one undo step, verify |
| `perf-snapshot` | Measure play mode: frame timing, GC and memory at two points, asset memory, a screenshot |
| `prefab-safe-edit` | Change a prefab asset through prefab contents instead of editing YAML, with preview and verification |

### Project prompts

Add your own prompts as Markdown files in `<project>/.unity-mcp/prompts/`. Files are read again on every list and get, so edits show up without a restart.

```markdown
---
name: smoke-level
description: Load a level and check that it starts without errors
arguments:
  - name: level
    description: Scene name
    required: true
  - name: seconds
---
Load the scene {{level}}, enter play mode for {{seconds}} seconds and report new console errors.
```

| Rule | Detail |
|---|---|
| Frontmatter | Optional. Single-line `key: value` entries for `name`, `title` and `description`, plus an `arguments:` list |
| Arguments | `- name: x` items with indented `description:` and `required:` keys, or bare `- x` items. `required` defaults to false |
| Placeholders | `{{arg}}` in the body. A placeholder that no argument declares becomes an optional argument. A missing optional value renders as empty text |
| Name | Defaults to the file name without `.md`. Letters, digits, `-` and `_`, at most 64 characters |
| Collisions | A built-in prompt wins over a project prompt of the same name. A duplicate project name is skipped |
| Limits | At most 64 files, 64 KiB each. Larger or malformed files are skipped with a warning on the server's stderr |
| Files | Plain `<name>.md` files in that folder only. Dotfiles are ignored, and a link that resolves outside the folder is skipped |

The server serves the prompts of one project: the one `UNITY_PROJECT_PATH` names, else the project the connected editor reported, else the first workspace root that is a Unity project or contains `.unity-mcp/prompts`.

## MCP resources

| URI | Source | Content |
|---|---|---|
| `unity://server/tools` | Server, always available | Live catalog of every tool the server can run: name, source, tags and a one-line summary. `?schemas=true` returns full descriptions and input schemas; `tools=`, `filter=` and `tag=` narrow the list |
| `unity://project/info` | Editor | Project settings, platform and Unity version |
| `unity://scene/hierarchy` | Editor | GameObject hierarchy of the current scene |
| `unity://console/logs` | Editor | Recent console log entries |
| `unity://build/settings` | Editor | Build target, scenes in build, scripting backend |

The editor resources are listed only while an editor is connected.
