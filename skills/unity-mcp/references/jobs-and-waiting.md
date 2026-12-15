# Waiting, batching, long calls — wait_for, batch, detached jobs, cancel

Read this before a call that can outlive your client's tool timeout (a build,
a test run, a big batch), before a `wait_for`, `batch` or `detach:true` call,
when a call timed out or answered with a `jobId`, and before canceling a call
or a job.

## wait_for

- **`wait_for` replaces poll loops.** `{condition:{member:"UnityEditor.EditorApplication.isPlaying", op:"equals", value:true}}`
  — a fully qualified static path, or `target:{…}` / `findType:"My.Manager"`
  for instance members (`member:"Health.Current"`; private ones with
  `includeNonPublic:true`). Ops: `equals` (default), `notEquals`,
  `greaterThan`, `lessThan`, `contains`, `changed`. `tolerateMissing:true`
  for spawn waits. Sync waits hold the call (≤ 540 s) while OTHER calls still
  run; for long waits, or ones that depend on a call you still have to make,
  `async:true` → `{waitId}` → `{action:"status"|"cancel", waitId}`.
  `onMet:{capture:{view:"game", source:"screen", outputPath:"Shots/win.png"},
  pause:true}` acts in the SAME frame the condition first holds. A domain
  reload interrupts all waits. Exiting Play Mode interrupts unrelated waits
  but can satisfy a wait for `UnityEditor.EditorApplication.isPlaying` to
  become false. Max 8.

## batch

Run `inspect_references` and `find_asset_references` outside batches.
Use standalone calls for `debug_timeline` controls that change the recording.
Transactional batches reject sprite-sheet writes and guarded prefab writes.
Preview a guarded edit with the tool's own `dryRun:true` to check expected values.

- **`batch` collapses create → add_component → wire chains** into one call:
  `{operations:[{id:"go", tool:"manage_gameobject", params:{action:"create", name:"Ball"}},
  {tool:"manage_gameobject", params:{action:"add_component", target:"$go.object.globalId", componentType:"Rigidbody"}}]}`.
  Later ops reference earlier results with `"$<id-or-index>.<a.b[3].c>"`
  (whole-value, type preserved; `$$` escapes). `transactional:true` (default)
  = one Ctrl+Z step and `RevertAllDownToGroup` on any failure (`reverted:true`);
  it REFUSES ops that mutate outside Undo (asset moves/deletes, scene saves,
  material/texture creation, prefab/ScriptableObject asset writes, project
  settings, build settings) — run those with `transactional:false` or
  standalone. Never batchable: `run_command`, script edits (compile),
  play-mode changes, undo/redo, `manage_build build/switch_platform`, package
  add/remove, `run_tests run`, `wait_for wait`, `manage_dialog`,
  `manage_scene load/create` (wipes the Undo stack). `dryRun:true` validates
  names, params and reference topology. Per-op results over 16 KiB are
  truncated (`resultFields` projects them); `timeBudgetMs` (50 s) — raise it
  and use `detach:true` for big batches.

## Detached jobs: detach:true and unity_job

- **`detach:true` on any Unity tool** (declared on `run_command`, `batch`,
  `run_tests`, `manage_build`, `manage_packages`; accepted by all) returns
  `{jobId, state:"queued", terminal:false, next}` immediately. Then `unity_job {action:"wait",
  jobId, timeoutMs}` (≤ 10 min per call, default 50 s; keep it under your
  client's tool timeout) blocks until the job is terminal and returns its
  status plus `waitedMs` and `waitTimedOut` — on `waitTimedOut:true` call
  wait again; never write a status poll loop.
  **The job contract:** every answer about a job (submission, status, wait,
  cancel, each `list` row, an `EDITOR_BUSY` with `jobId`, run_command's
  `TIMEOUT` with `continuationJobId`) carries `terminal`, and while it is
  `false` also `next {tool:"unity_job", action:"wait", jobId}` — call that
  until `terminal:true`; never resubmit. The CLI (`bin/cli.cjs call`) waits
  by itself for a call queued behind other work (≤ 10 min, `--job-wait <ms>`;
  Unity makes a queued call a job after ~15 s, and `--job-wait 0` exits 4
  at that point) and prints the tool's own answer with `followedJob`; an unknown outcome
  (interrupted, editor exited, `JOB_NOT_FOUND`) prints `jobId`, `jobState`,
  `terminal:true`, `resultKnown:false` on stderr, exit 1. While a job is still
  pending it exits 4 (never re-send); `call unity_job` wait itself exits 0
  with `terminal:false`, or 1 or 3 when its answer carries an error such as
  Unity unreachable. Branch on `terminal`, not on the exit code or the
  state word. States: pending `queued | running | reloading | unreachable`;
  terminal `completed | failed | canceled | interrupted | unknown`; any other
  word counts as pending. An `unreachable` answer with `actionRequired:true`
  (`PROJECT_SCOPE_RELEASED`, `AMBIGUOUS_EDITOR`, a refused editor) will not
  resolve by waiting: fix what `hint` says (usually the scope), then wait
  again — `wait` returns such an answer within ~5 s with
  `waitStopped:"action_required"`. In `EDITOR_BUSY`, `state` is the EDITOR's state
  (`stalled`, `blocked_by_dialog`, …) and `jobState` the job's;
  `activeWork[].state` (`executing`, `resuming`) is no job state either.
  Pipeline jobs (`unity_pipeline` / `unity_call pipeline:*` with detach) are
  outside this contract: poll them with `unity_pipeline {action:"job"}`.
  `{action:"status", jobId}` is the one-shot look: `queued | running
  (+progress) | reloading | completed (+result) | failed (+error) | canceled
  | interrupted`. `cancel`; `list`. Results are kept one hour. A domain reload does
  not lose a job: it reads `reloading` (`willResume:true`), then the new domain
  picks it up under the same jobId (`resumedAfterDomainReload:true`) — a job
  that never ran runs, a menu-item wait keeps waiting, other mutating tools
  answer `INTERRUPTED`. A cancel is remembered across the reload. `interrupted`
  only means its result was not tracked: check the state before sending a new
  call. While the bridge is down (a reload deletes the port file) `unity_job` waits up to 10 s, then still answers JSON from the host
  side with `reachable:false` and `lastKnown`: `reloading` (`terminal:false`,
  the editor is alive and keeps the job — ask again for the same jobId, never
  resubmit; `wait` keeps waiting by itself), `unknown` (`terminal:true`,
  `EDITOR_EXITED` / `EDITOR_NOT_RUNNING`: outcome unknown — ends a wait) or
  `unreachable` (`terminal:false`, with `code`; `actionRequired` as above). A cancel
  then answers `cancel:"not_sent"`: the job resumes, cancel again later.
  A job lives in the editor that ran it: asked through a server bound to
  another project, `unity_job` answers `JOB_PROJECT_MISMATCH` with
  `jobProject` / `editorProject` (query it with `UNITY_PROJECT_PATH` set to
  `jobProject`; never resubmit); a plain `JOB_NOT_FOUND` names `editorProject`
  and reads `state:"unknown"`, `terminal:true` (nothing to wait for; check the state).

## Cancel semantics

- **Cancel semantics.** `unity_cancel` (no args) lists in-flight calls with
  elapsed time and progress; `unity_cancel {requestId}` on a QUEUED call →
  `canceled` (never ran). On a RUNNING call → `cancel_requested`: tools with
  cooperative checks — `wait_for`, `batch` (between ops), `execute_menu_item`
  waits (end `canceled` within ~250 ms, `operationAlreadyInvoked:true`: the
  item already ran and is not undone), `simulate_input`, `manage_profiler
  start {wait}`, and `run_command` code that calls
  `UnityMCP.McpCancellation.ThrowIfCancellationRequested()` — stop at their
  next check and report `canceled`; a tool without one runs to completion —
  verify editor state afterwards instead of assuming it didn't happen. A
  cancel outlives a domain reload: when one (play mode, a recompile) cuts the
  call off before it stopped, the bridge's re-send is neither resumed nor run
  — it answers `canceled` with `canceledAcrossDomainReload:true`. Esc (any
  client cancel, a client-side tool timeout too) sends the same cancel for
  the call in flight and it is never re-sent — run work that may outlast the
  client's timeout with `detach:true` + `unity_job wait`. A detached job keeps
  running (`unity_job cancel` stops it; canceling a `wait` never cancels its
  job); `unity_asset_transaction` / `unity_preview_asset` finish anyway, to
  roll back or clean up. Long calls stream `progress {title, info, pct}` on
  their heartbeats (MCP clients that pass a progressToken see it live); `UnityMCP.McpProgress.Report(title,
  info, current, total)` from `run_command` code feeds the same channel.
