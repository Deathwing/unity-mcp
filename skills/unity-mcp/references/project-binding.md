# Project binding — which editor a server talks to

Read this when several editors are open, when `routedTo.project` is not the
project you work in, or when an answer carries `projectChanged`,
`scopeReleased`, `PROJECT_SCOPE_RELEASED`, `AMBIGUOUS_EDITOR` or
`JOB_PROJECT_MISMATCH`.

## Golden rule 10 in full

10. **Several editors can run at once.** Each takes its own port (52719,
    52720, …) and advertises its project in a `unity-mcp.*.port` file. A
    server is bound to ONE project: `UNITY_PROJECT_PATH` / `--project`, else
    the Unity project its cwd is (or lies in) — the folder the host started it
    in (Codex: the chat's project, no roots) — else the host's workspace root
    when it is (inside) exactly one Unity project, else the first editor it
    connects to — until the roots arrive, which replace that guess. Reconnects
    never move to another project's editor: while its own reloads it waits;
    if its own is gone, calls fail (`EDITOR_NOT_RUNNING` / `EDITOR_EXITED`)
    instead of switching. A first-editor guess is also dropped once that
    editor's process has exited: the next editor is adopted, even another
    project's, and its first answer carries `projectChanged {from, to}`
    (also in `unity_get_status`) — check it before mutating anything. A
    cwd / root / first-editor binding whose folder is deleted or no longer a
    Unity project is dropped (`scopeReleased {project, reason}` in
    `unity_get_status`, gone again once the binding is back on that
    project): the cwd's or root's project takes over if there is
    one; otherwise NO editor is used — every Unity call fails unsent with
    `PROJECT_SCOPE_RELEASED` (`released`, live editors in `candidates`; it is
    `retryable` only in that nothing was sent — retrying changes nothing until
    the scope does), `pipeline:*` included, until a cwd / root names a Unity
    project again (a cwd's or root's folder coming back counts; a first
    editor's does not: nothing names it) or the server is restarted with
    `UNITY_PROJECT_PATH`. A cwd binding that the root replaced returns once
    its folder is back. An unbound server never adopts an editor whose
    project folder is not on this machine.
    **Every Unity tool answer (direct or through `unity_call`) and every
    `unity_job` answer that is a JSON object (success or error envelope)
    carries `routedTo {project, port, pid}`** — first in a success answer;
    an error envelope keeps `error`, `code`, `retryable`, … first and has
    `routedTo` after them. If
    `project` is not the project you are working in, stop and fix the scope
    (`UNITY_PROJECT_PATH`) — never mutate. While held, `routedTo.project` is
    null and `routedTo.released` names the dropped binding. A call cut off
    because the binding moved on names the editor it ran in. `pipeline:*`
    answers name theirs in `pipeline.project`. Plain-text or array results,
    other local tools and composite ones (`unity_asset_transaction`,
    `unity_preview_asset`, `unity_manage_dialog`) carry none:
    `unity_get_status` `projectScope` says where they go.
    `unity_get_status` shows `projectScope {project, source}` (and
    `workspaceRootConflict` when the roots name another project); moving a
    cwd / root / explicit binding means restarting the server with
    `UNITY_PROJECT_PATH`. No binding yet and several live →
    `AMBIGUOUS_EDITOR` with `candidates`. `connectedEditor {project, port,
    pid, pluginVersion, unityVersion, scopeSource, projectConfirmedByWelcome}`
    is the editor calls go to. `{projectPath}` of another project: `status` and
    `requestedProject.editor` are that project's own; the bound one is `boundProject`.
    `refusedEditor` (`refused:true` on its port file) answered as another
    project at its welcome: it is never used, and waiting does not fix it.

Cause and action for `AMBIGUOUS_EDITOR`, `PROJECT_SCOPE_RELEASED` and
`JOB_PROJECT_MISMATCH`: [errors.md](errors.md). A job that another project's
editor holds: [jobs-and-waiting.md](jobs-and-waiting.md).
