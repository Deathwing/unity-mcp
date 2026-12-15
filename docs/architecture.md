# Architecture

This page describes how a tool call travels from the MCP host through the Node server to the C# bridge inside the Unity Editor, how the two sides find and authenticate each other, and how calls survive domain reloads.

## Overview

```
MCP host ──stdio or HTTP──> Node server ──TCP 127.0.0.1──> Unity Editor (C# bridge)
                                 │
                                 └──TCP 127.0.0.1──> development player (optional)
```

| Part | Location | Role |
|---|---|---|
| Launchers | `bin/launch.cjs`, `bin/cli.cjs` | Start the server or the CLI and classify startup failures. `launch.cjs` also installs dependencies on its first run; `cli.cjs` reports missing dependencies instead |
| Node server | `src/` | Speaks MCP to the host, provides the local tools, forwards Unity tools to the editor |
| Editor package | `unity-plugin/Editor/`, assembly `UnityMCP` | TCP listener inside the editor, tool registry, the editor tools |
| Runtime assembly | `unity-plugin/Runtime/`, assembly `UnityMCP.Runtime` | Bridge inside development player builds, shared UI and input code |

Both TCP links use newline-delimited JSON: one JSON object per line.

## The Node server

The server offers two transports:

| Transport | Processes | Editor connections |
|---|---|---|
| stdio (default) | One server process per MCP client. It exits when the client closes stdin | One per process |
| Streamable HTTP (`--http`) | One process for any number of clients, each with its own MCP session at `/mcp` | One, shared by all sessions |

One process holds one core and one editor bridge. The tool profile, the client's workspace roots, progress and cancellation belong to a session. The bridge, the cached Unity tool list, the denylist, the local tools and the prompts are shared.

The tool list has three sources:

| Source | Examples | Available |
|---|---|---|
| Local tools | `unity_get_status`, `unity_doctor`, `unity_install_package`, `unity_job`, `unity_editor_log` | Always |
| Passthrough | `unity_list_tools`, `unity_call` | Always |
| Unity Editor tools | `unity_manage_scene`, `unity_run_command` | While an editor is connected |

Editor tools carry bare names inside Unity (`manage_scene`). The server adds the `unity_` prefix when it lists them and strips it when it forwards a call. An editor tool whose name collides with a local tool is left out of the list.

The server keeps the last known Unity tool list for 20 seconds after a disconnect, so the client's list does not flap during a domain reload. It sends `notifications/tools/list_changed` only when the advertised set actually changed.

## Port files and discovery

The editor package writes a port file so the server can find it:

| Property | Value |
|---|---|
| Folder | The operating system's temp folder for the user |
| Name | `unity-mcp.<hash>.port`, where `<hash>` is the first 8 hex digits of the MD5 of the project path |
| Content | JSON with `port`, `token`, `pid`, `project`, the editor `state`, `clientCapacity`, `pluginVersion`, `capabilities` and health fields such as a blocking dialog or a compile failure |
| Written | When the listener starts, every 10 seconds, and at once when a main-thread stall is detected or cleared or a play-mode transition starts or ends |
| Deleted | When the listener stops (before a domain reload) and when the editor quits |

The editor listens on `127.0.0.1` only. It tries port 52719 (or `UNITY_MCP_PORT`) and then the next nine ports, so several editors can run side by side.

The server resolves an editor like this:

- With a project scope (`UNITY_PROJECT_PATH`, the Unity project around the working directory, or a workspace root) it reads that project's port file. If the file is not there yet it waits for it; the default port is not probed while a scope is set, and another project's editor is never used.
- Without a scope it scans all port files. A single live editor is used and becomes the scope. With several, the call fails with `AMBIGUOUS_EDITOR`.
- Only files whose `pid` belongs to a running process count. Files that name a dead process are deleted.
- An editor whose handshake names another project than its port file or the scope is refused.

Scope rules are in [install.md](install.md#several-editors-and-project-scoping).

## Handshake and token

The editor generates a random session token once per editor session. It stays the same across domain reloads and is written into the port file. A local process that cannot read the user's temp folder cannot connect.

1. The server opens a TCP connection and sends `{"type":"hello","token":…,"reconnectKey":…,"toolsHash":…}` as the first line.
2. The editor closes the connection if the first line is not a `hello` with the right token.
3. The editor answers with `welcome`: Unity version, project path, editor state, capabilities, package version, the connection limit and a hash of the tool list. The full tool metadata is included unless the server's `toolsHash` already matches.
4. The Editor prepares the current domain's catalog before opening the listener. An authenticated handshake can use it even during a long import or a modal dialog. Rediscovery and changes to hidden tools invalidate the snapshot. If catalog preparation fails, the handshake carries `toolsError` and an empty hash. Tools that do not need the main thread, such as `unity_manage_dialog`, stay reachable.

The server gives up on a handshake after 10 seconds. `reconnectKey` is derived from the token with a secret that is private to the server process. The editor uses it to hold a client's slot for 30 seconds across the domain reload that entering play mode causes. A connection beyond the [connection limit](install.md#connection-limit) receives `rejected` with code `EDITOR_CLIENT_LIMIT`.

After the handshake the server sends a `ping` every 10 seconds and reconnects with a backoff of up to 30 seconds when the link drops.

## Requests and the main thread

A tool call is one line `{id, type:"tool_call", tool, params}`. Network reads and writes run on thread-pool threads, so the editor keeps answering pings, cancels and job status while a tool holds the main thread. Unity APIs are main-thread only, so tool calls are queued for the main thread:

| Mechanism | Detail |
|---|---|
| Queue | Up to 128 queued actions and 32 requests in flight. A full queue answers `QUEUE_FULL` (retryable) |
| Main-thread pump | A timer every 100 ms that posts a drain to the main thread whenever work is pending, independent of editor focus |
| Wake | On Windows the pump posts a `WM_NULL` message to the editor window so an unfocused editor ticks, without activating the window. On macOS and Linux an unfocused editor keeps ticking, so no wake is needed |
| Heartbeats | While a call runs, the editor sends a `working` line every 1.5 seconds with the elapsed time and progress. Each one resets the server's 30-second inactivity timeout. A call is bounded by an absolute 10-minute deadline; use a detached job for longer work |
| Main-thread-free tools | `manage_dialog`, and status actions such as `manage_build {action:"build_status"}`, run on the request thread and answer while the main thread is blocked |
| Async tools | A tool may return a `Task`. The response is sent when the task completes, and heartbeats continue meanwhile |

Calls that cannot run are refused early instead of being queued behind a wall:

| Situation | Answer |
|---|---|
| The editor is still importing or compiling after startup | `EDITOR_BUSY`, `busyReason:"settling"`, retryable. The server retries the call for up to 2 minutes before it passes the error on |
| A modal dialog is open when the call arrives | `EDITOR_BUSY`, `busyReason:"blocked_by_dialog"`, retryable, with the dialog attached. The call did not run. The server retries for up to 10 seconds, which covers a dialog that a policy answers |
| An executing `run_command` has an overdue heartbeat within its explicit time budget | With an observed working frame and a matching running job, the bridge returns `EDITOR_BUSY`, `busyReason:"busy"`, `heartbeatOverdue:true`, `elapsedMs` and the original `jobId`. The CLI follows it. |
| A dialog or other stall has blocked a call for 15 seconds | `EDITOR_BUSY` with a `jobId`. The call became a job. Resolve the blockage and wait for that job. |
| A queued call waits 15 seconds behind known work (a build, a long `run_command`) | `EDITOR_BUSY`, `busyReason:"busy"`, with a `jobId` and `activeWork` |

The pump also detects stalls: a drain that stays unexecuted for 5 seconds while tool work is queued marks the main thread as blocked, and `unity_get_status` reports `blocked_by_dialog` or `stalled`.

## Domain reloads

Unity unloads and reloads all managed code after a script compile and when entering play mode. The listener, its sockets and all in-memory state go away each time. Four mechanisms keep calls correct across that gap:

| Mechanism | Stored in | What it does |
|---|---|---|
| Re-send | Server memory | A call that was sent when the connection dropped stays pending and is sent again with the same request id after the reconnect. It waits up to 120 seconds for the editor to come back |
| Replay cache (`CommandReplayCache`) | Editor `SessionState` | Remembers completed responses. A re-sent request id gets the original response instead of running the tool twice |
| Execution ledger (`ExecutionLedger`) | Editor `SessionState` | Records that a mutating call started. If the reload cut the call off, the re-send finds the record |
| Job files (`JobRegistry`) | `<project>/Temp/UnityMCP/job-*.json` | Keep detached jobs and their parameters so the new domain can pick them up |

What happens to a call that was running when the domain reloaded:

- A tool that declares `ResumesAfterReload`, or the requested action in `ResumableActions`, runs again and verifies what already happened instead of applying it twice. Script edits that wait for their own compile work this way.
- Any other mutating tool answers `INTERRUPTED` and is not run a second time. Check the state it changes before sending a new call.
- Read-only tools and main-thread-free calls are not tracked and simply run again.
- A call that was still queued never ran. It is canceled with `SERVER_STOPPING` (`executed:false`, retryable) and runs when re-sent.

A request id that is reused with a different tool or different parameters is refused with `REQUEST_ID_CONFLICT`.

After the reload the package starts the listener again, rewrites the port file, rediscovers tools and sends `tools_changed` to connected servers.

## Detached jobs

Any Unity tool accepts `detach:true`. The call is queued like a normal call, but the answer comes at once: `{jobId, state:"queued", terminal:false, next}`. The tool itself never sees the `detach` parameter.

The editor keeps up to 100 job records for one hour. Job status and cancel are answered on the request thread, so they work while the job holds the main thread.

`unity_job` actions:

| Action | Effect |
|---|---|
| `status` | The job's state, its progress while running, and the result or error once finished |
| `wait` | Blocks until the job ends or `timeoutMs` passes: 50 seconds by default, 1 second to 10 minutes. Returns the last status plus `waitedMs` and `waitTimedOut`. Canceling the wait does not cancel the job |
| `cancel` | Drops a queued job; requests cooperative cancellation of a running one |
| `list` | Jobs known to this editor session, newest first |

Job states:

| State | Terminal | Meaning |
|---|---|---|
| `queued` | no | Accepted, waiting for the main thread |
| `running` | no | Executing |
| `reloading` | no | A domain reload cut it off; the new domain picks it up under the same `jobId` |
| `unreachable` | no | Reported by the server: the editor cannot be reached right now |
| `completed` | yes | Finished with a result |
| `failed` | yes | Finished with an error |
| `canceled` | yes | Canceled before or while it ran |
| `interrupted` | yes | A reload cut it off and it could not be picked up again. Check the state it changes |
| `unknown` | yes | Reported by the server: no editor runs the job, or the editor has no record of it |

Every answer about a job carries `terminal`. It is the authoritative flag: keep waiting while it is `false`, and never resubmit such a job. While `terminal` is `false` the answer also carries `next`, the `unity_job` call that waits for it.

While the bridge is down, `unity_job` waits up to 10 seconds for a reload to finish and then answers from the server's own record (`reachable:false`). An answer with `actionRequired:true` means the server cannot reach the job's editor until the project scope is fixed; `wait` returns it after about 5 seconds with `waitStopped:"action_required"`.

### Cancel

`unity_cancel` with a `requestId` cancels an outstanding call; without one it lists the calls in flight.

- A queued call is dropped and reported as canceled.
- A running call cannot be aborted, because Unity's main thread cannot be interrupted. Its cancellation token is signaled (`cancel_requested`), and a tool with cooperative checks stops at the next one. A tool without such a check runs to completion.
- A cancel is remembered across a domain reload, so a canceled job is not dispatched again.
- When the MCP client cancels a request, the server cancels the in-flight Unity call the same way. Detached jobs keep running.

## Escape hatches: `unity_list_tools` and `unity_call`

MCP clients cache, truncate and sometimes disable tool lists. Two tools that are advertised in every profile work around that:

| Tool | Purpose |
|---|---|
| `unity_list_tools` | The live list of every tool the server can run: local tools, editor tools and, by default, `pipeline:<command>` entries. Filters: `filter`, `tag`, `tools`, `groupBy`, `offset`, `limit`. A listing returns each tool's first sentence; naming tools with `tools:[…]` returns their full descriptions, and `descriptions:"summary"` or `"full"` overrides either default. `includeSchemas` adds input schemas; request them for a few tools at a time, because all schemas together are large |
| `unity_call {tool, params, detach}` | Invokes any tool by name, whether or not the client's tool list shows it. Accepts bare and `unity_`-prefixed names and `pipeline:<command>` |

Tool profiles never affect `unity_call`; only the [denylist](configuration.md#tool-denylist) does. The same catalog is available as the MCP resource `unity://server/tools`, and outside MCP through `bin/cli.cjs` (see [troubleshooting.md](troubleshooting.md#when-a-client-hides-tools)).

## Development-player bridge

The `UnityMCP.Runtime` assembly contains a second, smaller bridge for built players. Server tools `unity_list_players`, `unity_player_command`, `unity_player_journey` and `unity_profile_player` use it.

| Property | Value |
|---|---|
| Compiled when | The assembly's define constraint holds: `UNITY_EDITOR \|\| DEBUG \|\| UNITY_INCLUDE_INSTRUMENTATION \|\| UNITY_ENABLE_CHECKS`. A managed release build omits the assembly |
| Started when | Automatically after the first scene loads, only when `Debug.isDebugBuild` is true (a Development Build). `PlayerBridge.Start()` can also be called from project code; it does nothing outside the editor and development builds |
| Listener | `127.0.0.1`, port 52730 or one of the next 19, else any free port |
| Authentication | A random token per run, written to the discovery file |
| Discovery file | One per process in the user's temp folder: `unity-mcp-player.<productHash>.<pid>.port`. The player touches it every 10 seconds and deletes it on exit. On macOS and Linux it is created owner-only (mode 0600). The server verifies each record, prunes those of dead processes and skips files that are not regular files or, on macOS and Linux, that another account owns |
| Identity | `playerId` is the `-mcpPlayerId <id>` launch argument, else `UNITY_MCP_PLAYER_ID`, else `player-<pid>` |
| Threads | Accept and handshake run on the thread pool, so a paused player still answers the handshake. Commands run on the main thread |
| Optional features | Version defines enable input commands with `com.unity.inputsystem` 1.7.0 or newer and uGUI commands with `com.unity.ugui` |

Built-in commands: `player_info`, `player_logs`, `player_inspect`, `player_network_status`, `player_network`, `player_ui_query`, `player_ui_click`, `player_ui_scroll`, `player_ui_key`, `player_ui_pointer`, `player_input`, `player_input_actions`, `player_capture`, `player_capture_burst`. Project code adds its own with `[MCPPlayerCommand]`, see [custom-tools.md](custom-tools.md#player-commands). Usage is covered in [playtesting.md](playtesting.md#development-players).

The bridge is compiled into the build, so a player must be rebuilt after the package is updated.
