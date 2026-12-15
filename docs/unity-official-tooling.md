# unity-mcp and Unity's official tooling

This page explains how unity-mcp relates to the Unity CLI, its `unity mcp` server and the `com.unity.pipeline` package, how to reach Pipeline commands from unity-mcp, and how unity-mcp reports other Unity MCP servers that are configured next to it.

## The pieces

| Piece | What it is | How unity-mcp uses it |
|---|---|---|
| Unity CLI (`unity`) | Unity's command-line tool for editor installs, modules, projects, authentication and licensing | Optional. `unity_cli` runs it; `unity_doctor` reports whether it is installed |
| `com.unity.pipeline` | A Unity package (Unity 6.0 and newer) that runs a command server inside the editor | Optional. `unity_pipeline` and `unity_call {tool:"pipeline:<command>"}` call its commands |
| `unity mcp` | The MCP server of the Unity CLI. It exposes the commands of the Pipeline package as MCP tools | Not needed. unity-mcp reports it when it is registered in the same host |

unity-mcp does not depend on any of them. It uses its own editor package and its own TCP bridge (see [architecture.md](architecture.md)), and its native tools work without the Pipeline package.

## Pipeline commands: `unity_pipeline`

The Pipeline package's command server listens on `127.0.0.1`, on a port from 7800 to 7849, and writes a descriptor to `<project>/Library/Pipeline/.unity-pipeline-port`. unity-mcp reads the descriptor of the project it serves and talks to that server directly. A descriptor whose process has ended or whose heartbeat is older than 120 seconds counts as not running.

| Action | Purpose |
|---|---|
| `status` (default) | Whether the command server is up |
| `list` | Browse the command catalog. Filters `query` and `tag`, paging with `offset` and `limit`, `detail:"full"` adds parameter schemas |
| `call` | Run one command: `command`, `params`, `timeoutMs` (default 120000). `detach:true` queues it as a job and returns a `jobId` |
| `job` | Status of a queued job |
| `cancel_job` | Cancel a queued job |
| `progress` | Read the editor's progress bar |

Answers:

| Situation | Answer |
|---|---|
| The package is not installed or the editor is not running | `{available:false, reason, fix}`. This is a result, not an error |
| The editor is compiling or shows a modal dialog | `{code:"PIPELINE_BUSY", retryable:true}`. Wait and retry |

To add the package to a project on Unity 6.0 or newer:

```json
{ "tool": "unity_cli", "params": { "args": ["pipeline", "install", "--project-path", "/path/to/SpaceGame"] } }
```

Then open the project in the editor.

### Through `unity_call`

Every Pipeline command is also reachable by name:

```json
{ "tool": "pipeline:<command>", "params": { } }
```

- `unity_list_tools` lists the commands as `pipeline:<name>` when the package is present. `includePipeline:false` leaves them out.
- `detach:true` on `unity_call` queues the command as a Pipeline job. Poll it with `unity_pipeline {action:"job", jobId}`, not with `unity_job`.
- Putting `unity_pipeline` on the [denylist](configuration.md#tool-denylist) also blocks `pipeline:<command>` calls.

### What to use it for

Prefer a native unity-mcp tool where one exists. The adapter is meant for command families that unity-mcp does not implement:

| Reach through the Pipeline package | Native in unity-mcp |
|---|---|
| Occlusion baking, NavMesh bakes beyond `unity_navigation` | Lighting bakes (`unity_manage_rendering`), NavMesh surfaces (`unity_navigation`) |
| `package_search`, `package_add` | Project settings (`unity_manage_project_settings`) |
| Runtime code reload (`reload_file`) | Input simulation and UI interaction (`unity_simulate_input`, `unity_ui_interact`) |
| Project audits | Editor-window capture (`unity_capture_editor_window`) |
| Other commands of the installed package version | `unity_wait_for`, `unity_batch`, detached jobs |
| | Animation, Timeline, Shader Graph and VFX Graph authoring (`unity_manage_animation`, `unity_manage_timeline`, `unity_manage_shader_graph`, `unity_manage_vfx_graph`) |

## The Unity CLI: `unity_cli`

`unity_cli {args:[…], timeoutMs}` runs `unity <args…>` without a shell and returns its output.

| Topic | Detail |
|---|---|
| Binary | `UNITY_CLI_PATH` when set, else `unity` from `PATH` |
| Timeout | 60000 ms by default. Raise it for editor installs |
| Exit codes | 0 success, 1 error, 130 cancelled |
| Typical use | `["editors","--format","json"]`, `["install","6000.2.10f1","-m","android","--accept-eula","--yes"]`, `["pipeline","install","--project-path","…"]` |

`unity_doctor` reports the CLI in the check `unity-cli` and the Pipeline package in `pipeline-package`. Both are informational: a missing CLI or package is not a failure.

## Running `unity mcp` next to unity-mcp

Both servers can be registered in the same host. They use separate transports and share no state. The cost is on the agent's side:

- `unity mcp` exposes the Pipeline commands as MCP tools of its own, next to the unity-mcp tools. Long tool lists get truncated by some clients.
- Both servers offer overlapping editor tools, so an agent may switch between them in the middle of a task.

If you need Pipeline commands, `unity_pipeline` reaches them without the second server. If you prefer `unity mcp`, disable one of the two entries in the host's config.

## Coexistence detection

`unity_install_package` and the `unity_doctor` check `other-unity-servers` scan MCP configs for other Unity servers and for duplicate registrations of unity-mcp: the installer scans the configs of the hosts it configures, the doctor check those of every supported host. They only report. Nothing is removed or changed; which server to keep is your decision.

| Kind | What was found | Level | Advice |
|---|---|---|---|
| `unity-official-cli` | An entry that runs `unity mcp` | warning | Keep it only for Pipeline-only commands, or disable one of the two |
| `coplay-mcp-for-unity` | CoplayDev MCP for Unity | warning | A separate bridge with its own editor package. Pick one |
| `ivanmurzak-ai-game-developer` | IvanMurzak AI Game Developer (Unity-MCP) | warning | Same |
| `codergamester-mcp-unity` | CoderGamester mcp-unity | warning | Same |
| `unity-mcp-duplicate` | A second entry that starts this same unity-mcp install | warning | The host starts two bridges to one editor and lists every tool twice. Remove one entry |
| `unity-mcp-other-install` | An entry that runs unity-mcp from another clone | warning | Two copies can disagree on the package version. Remove it or point it at this install |
| `unity-mcp-claude-plugin` | The unity-mcp Claude Code plugin is enabled | info; warning when the project also has its own `unity-mcp` entry in `.mcp.json` | The plugin already registers the server and the skill, so `unity_install_package` skips both for Claude Code |
| `unity-official-claude-plugin` | Unity's Claude Code plugin `unity@unity-agent-plugin` | info | See below |

### Unity's Claude Code plugin

Unity's plugin adds skills only; its `unity-cli` skill runs the `unity` CLI. It does not register an MCP server, so it coexists with unity-mcp. Its skill does compete for the same Unity tasks. Two ways to handle that:

- Tell the agent in `CLAUDE.md` to use unity-mcp tools for work inside a running editor, and the `unity` CLI for editor installs, licensing and headless builds.
- Disable the plugin for one project in `.claude/settings.json`:

```json
{ "enabledPlugins": { "unity@unity-agent-plugin": false } }
```
