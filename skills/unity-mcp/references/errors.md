# Error codes — cause and action per code

Read this when a call fails and its `hint` does not settle the next step.
Codes of one area are explained with that area: `PATH_OUTSIDE_ROOT` in
[authoring.md](authoring.md), `JOB_NOT_FOUND` in
[jobs-and-waiting.md](jobs-and-waiting.md), `PIPELINE_BUSY` in
[tool-discovery.md](tool-discovery.md), `NOT_IN_SAFE_MODE` in
[troubleshooting.md](troubleshooting.md), `DIALOG_CHANGED` in
[dialogs.md](dialogs.md), the other `PLAYER_*` codes, `AMBIGUOUS_PLAYER` and
`INPUT_*` in [dev-players.md](dev-players.md).

## Errors: what each code means

Every failed call (Unity, local or bridge) is `isError` with ONE JSON object
as its text: `{error, code, retryable, resultKnown, transmitted?, hint, …}`
plus the plugin's extra fields (`argProblems`, `busyReason`, `candidates`, …).
`retryable:true` = the SAME call can succeed later; otherwise change something
first. `resultKnown:false` = it may have run (or still be running): check the
state before sending it again. `transmitted:false` = Unity never saw it.

A host can reject approval before it invokes the MCP server. Inspect the host
response before parsing the MCP text. When the host explicitly says the call
never executed, retain the original text and record a host approval failure
with no Unity job. A transport failure after a send keeps an unknown outcome.

| Code | Cause | Do |
|---|---|---|
| `INVALID_ARGS` | Bad/missing/misspelled params; `argProblems[{kind,name,suggestion,allowed}]`, `argWarnings` (unknown keys + did-you-mean) | Fix the call. Never retry unchanged. |
| `UNKNOWN_TOOL` | No such tool; `didYouMean`, `didYouMeanCall {tool, params:{action}}` when you sent an action as the tool, or `candidates` | Make the suggested call (`is_playing` → `manage_editor {action:"is_playing"}`) or `unity_list_tools`. |
| `OBJECT_NOT_FOUND` | Path/ID/asset missing; `tried` | Re-find it (`find_scene_objects`, `manage_scene get_hierarchy`). |
| `NOT_SUPPORTED` | Platform/version/mode limit, optional package missing | Follow `suggestion` (e.g. enter play mode, `manage_packages add`). |
| `CONFIRM_REQUIRED` | Destructive call without `confirm:true` | Nothing changed. Confirm only if the user's intent covers it. |
| `EDITOR_BUSY` | `busyReason:"settling"` (auto-retried ≤ 2 min), `blocked_by_dialog`, `stalled`, or `busy` (queued behind known work, named in `activeWork`) | Settling: wait. Dialog: answer it, then RE-SEND only a call that was refused (`retryable:true`). `queued:true` / `executing:true` means it still runs — never re-send; with `jobId` it is now a job (`jobState`, `terminal:false`, `next`): `unity_job {action:"wait", jobId}`. |
| `QUEUE_FULL` / `SERVER_STOPPING` | Transient; the call did not run (`executed:false`) | Retry a call you were waiting on. A detached job: if its status reads `reloading` (`willResume:true`), `unity_job wait` on the same jobId — it resumes, never resubmit; if it reads terminal `failed` with `executed:false` (`QUEUE_FULL`, or a stop whose params were too large to keep), it never ran — resubmitting is safe. |
| `TOOL_EXCEPTION` | The tool threw | Read the message; usually your input or scene state. |
| `TIMEOUT` | Awaited work exceeded `timeoutMs`. run_command: its Task keeps running and is tracked (`taskStillRunning`, `continuationJobId`, `next`) | `unity_job {action:"wait", jobId:<continuationJobId>, timeoutMs}` for the real result (≤ 10 min per call; call again while `waitTimedOut:true`) — never re-run it. Next time raise `timeoutMs` or `detach:true` (no 30 s default). |
| `REQUEST_ID_CONFLICT` | Reused request id, different payload | Use a fresh id. |
| `INTERRUPTED` | A domain reload cut a mutating call mid-run; the bridge's re-send was NOT executed again (`finished` says whether it had completed) | Check the state it would have changed; to run it again on purpose, send a new call. |
| `MENU_ITEM_THREW` | `execute_menu_item`: the item's own code threw (Unity logged it); it ran once and its partial work is kept; `exceptions[]`, `completion` as observed | Fix the project code (see `exceptions`, `read_console` from `console`), then run the item again on purpose. |
| `CANCELED` | `unity_cancel` / `unity_job cancel` stopped it (`canceled:true`); `operationAlreadyInvoked:true` = the work already ran and was not undone; `canceledAcrossDomainReload:true` = a reload cut it off after the cancel, and its re-send was not resumed or run | Check the state; send a new call only if you still want it. |
| `STALE_ASSEMBLIES` | `ensureFresh:true` and script sources are not all loaded; the code / item / tests did NOT run (`compileRequested` says whether it started the compile) | `retryable:true`: wait for `get_state` → `ready` + `sourceFresh:true`, then re-send. `compilationFailed:true` (`retryable:false`): fix the compile errors first. In play mode (`retryable:false`, compile deferred): stop play mode, `refresh_assets`, then re-send. |
| `FRESHNESS_CHECK_INCOMPLETE` | `ensureFresh:true` on Unity 6.6+: comparing the sources with the compiled symbols did not finish within the call's budget (`verificationBudgetMs`: `timeoutMs`, else 30 s, but at most 9 min minus the call's own wait, which is `timeoutMs` or, for tests and menu items, `timeoutSeconds`); nothing ran (`invoked:false`) | `checkpointRetained:true`: re-send the same call within 60 s to continue, or re-send it with `detach:true` (the job finishes the check, then runs once). Without a checkpoint: fix what `suggestion` names (access to sources and symbols), then re-send. |
| `FRESHNESS_VERIFICATION_UNAVAILABLE` | `ensureFresh:true`; nothing ran (`invoked:false`). Two causes: (1) any Unity version: the inventory of editable compilation inputs (`.cs`, `.asmdef`, `.asmref` under `Assets/` and embedded or local packages) did not complete: its 5 s scan budget ran out, more than 50,000 input files, or an unreadable folder (`staleSources.truncated`, `unscannedFolder`, `unchecked`); `staleSources.inventoryPending:true` = the inventory changed during the check. (2) Unity 6.6+: the sources or symbols needed to verify the loaded code cannot be read reliably, or their final validation ran out of time (`verifiedDocuments`, no `staleSources`) | Not retryable as is. (1) Fix read access to `unscannedFolder`, or keep large folders Unity does not need out of the editable roots (folders ending in `~` are skipped), then re-send; after `inventoryPending:true`, re-send once the Editor is idle. (2) Check read access and portable symbols, or use a faster local project volume or fewer editable sources. |
| `BUILD_TARGET_UNSUPPORTED` / `BUILD_SUBTARGET_UNSUPPORTED` | `manage_build build`: the platform module, or the standalone `subtarget` (player / Dedicated Server), is not installed; refused before any build step ran (`missingModule`, `installedSubtargets`) | Add the module (Unity Hub / `unity_cli`) or pass an installed `subtarget`. Never retry unchanged. |
| `TOOL_ERROR` | Generic; read `error`/`suggestion` | Change the call. |
| `AMBIGUOUS_EDITOR` | Several live editors and no binding; `candidates`. (A bound project with no editor while others run answers `EDITOR_NOT_RUNNING`; `AMBIGUOUS_EDITOR` — at once, whatever bound it — only when no process check can tell: `UNITY_MCP_PORT` set, a remote host, or the process listing fails. A running editor whose project is unknown may be this one: `EDITOR_STARTING` after ~20 s.) | No binding: scope with `UNITY_PROJECT_PATH` / `--project`. Bound: open that project (`unity_open_project`) or restart with `UNITY_PROJECT_PATH`. |
| `PROJECT_SCOPE_RELEASED` | The project this server was bound to (cwd / root / first editor) is gone and nothing replaced it; `released {project, reason}`, live editors in `candidates`; NOT sent | Point the server at your project: `UNITY_PROJECT_PATH` + restart, or open that Unity project as the workspace. Never mutate through another project's editor. |
| `JOB_PROJECT_MISMATCH` | `unity_job` for a job held by another project's editor (`jobProject`, `editorProject`) | Query it from a server scoped to `jobProject`; do not resubmit. |
| `EDITOR_CLIENT_LIMIT` | The Editor's configured slots are occupied or reserved. `transmitted:false` means the request never reached the Editor. | Use the same running MCP server to start Play, capture, and end the lease. It can reclaim its slot for 30 seconds after the listener reopens. A new CLI process has its own identity and needs a free slot. Check `unity_get_status.clientCapacity` for the limit and its source. |
| `RECONNECT_TIMEOUT` | The editor this server was connected to is alive but did not come back in time (long recompile/reload, a dialog); nothing sent | Retry it; still failing → `unity_get_status`. |
| `CONNECTION_LOST` / `RESULT_UNKNOWN` | Dropped mid-request, or no answer and no heartbeat; `resultKnown:false` | Check the state first: your retry is a NEW call and can apply a change twice. Compile-crossing work: `detach:true` + `unity_job`. |
| `EDITOR_NOT_RUNNING` | No editor process for the project (Hub's helper does not count), no port file — not a reload; nothing sent | `unity_open_project`, then call again. |
| `EDITOR_STARTING` | An editor runs but its bridge never came up (loading, Safe Mode, startup dialog, package missing) | `unity_get_status` says which. |
| `EDITOR_EXITED` | The connected editor crashed or quit | `unity_get_status` (crash context), `unity_open_project`. |
| `NOT_CONNECTED` / `DEADLINE_EXCEEDED` | Bridge down, cause unknown / 10-minute absolute deadline | `unity_get_status`; for a deadline `resultKnown:false`. |
| `LOCAL_TOOL_ERROR` | A local tool (unity_*) failed; read `error` | Fix the arguments. |
| `TOOL_DISABLED` | Blocked by the server's `UNITY_MCP_DISABLED_TOOLS`, or by `disabledTools` in the project's `ProjectSettings/UnityMCP.json`, which the Editor enforces for every client (a real block, unlike a client's "disabled") | Use another tool; only the user can lift it. |
| `SEND_FAILED` | The request could not be written to the socket; `transmitted:false` | Retry it. |
| `PROTOCOL_ERROR` | Bridge framing failure: a request too large to send (`transmitted:false` — shrink it) or a broken connection | Too large: send less. Otherwise restart the MCP server. |
| `UNEXPECTED_ERROR` | An error with no code of its own; `resultKnown:false` | Check the state it would have changed, then `unity_get_status`. |
| `PLAYER_COMMAND_FAILED` | A development player answered an error without a code (an exception in a project command, a command the build does not have) | Read `error` / `exceptionChain`; `availableCommands` lists what the build has. |
