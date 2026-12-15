# Modal dialogs — full reference

Read this when `editorState` is `blocked_by_dialog`, a call answers
`EDITOR_BUSY` with a dialog attached, or the editor stops at a startup or
crash-recovery popup.

Companion to SKILL.md ("Editor state") and [troubleshooting.md](troubleshooting.md). A native
modal dialog (usually *Scene(s) Have Been Modified*, raised by builds,
play-mode tests, `File/*` menu items, prefab-stage exit) runs its own message
loop on the editor's main thread, so no main-thread tool can run until it is
answered. `unity_manage_dialog` works OFF the main thread and is the way out.

## Startup dialogs before the bridge connects

On Windows the server also scans native dialogs owned by Unity.exe. This
works even when a Package Manager startup error prevents the plugin loading,
or a second Unity instance refuses to open an already-open project.

1. `unity_manage_dialog {action:"list"}` lists dialogs across Unity processes.
   Narrow it with `processId` or `projectPath`; `unity_open_project` returns
   the existing or launched process ID. Read the title, message and buttons.
2. Answer the inspected identity: `{action:"answer", dialogId:"<id>",
   button:"OK"}`. `buttonIndex` also works. The host re-reads the dialog and
   rejects changed contents, closed windows and ambiguous targets. Unknown
   labels never click anything. `key:"cancel"` selects an actual Cancel
   button; it does not guess Quit or Don't Save. The id
   (`win32-host:<pid>:<hwnd>:<content>:d<default>`) stays valid while title,
   message and buttons are unchanged; the trailing default-button part (it
   follows keyboard focus) only matters for `key:"default"`. An id from
   `unity_get_status.blockedByDialog` answers directly. If the window's content
   did change, the answer presses nothing and fails with `DIALOG_CHANGED`,
   carrying `currentDialogId`, the current title, message and buttons, and
   `changed` (which part differs): check them, then answer with that id.
3. A duplicate-project error can be dismissed with OK; keep using the
   original editor. For a Package Manager error, diagnose the log first.
   Retry relaunches Unity; Continue may leave packages unloaded. Quit is
   suitable for an unused disposable test instance.
4. *Enter Safe Mode?* (`kind:"safe_mode_prompt"`, with `advice`): the
   project has compile errors. For an editor YOU launched, answer **Ignore**:
   packages (unity-mcp included) load from the last successful compile, the
   bridge connects and `edit_script` / `refresh_assets` report the errors as
   you fix them; do not save scenes or prefabs while scripts are missing
   (with no earlier successful compile nothing loads). Safe Mode loads no
   package at all, so neither the bridge nor `unity_cli`
   (com.unity.pipeline) can recompile it: after fixing the files, on
   Windows `unity_open_project {projectPath, refresh:true}` gives it the
   foreground for a moment so it recompiles (Unity only refreshes when it
   becomes the foreground app) and gives the foreground back — if it already
   is the foreground window, the desktop takes the foreground for about half
   a second (up to 1–2 s if Unity does not react to the first) and the
   editor takes it back (only ever the desktop, no other app's window — but
   keys typed meanwhile reach the desktop: Enter opens the selected icon,
   Delete recycles it; a window the user picks meanwhile, or another virtual
   desktop, is left alone; a click on the desktop itself cannot be told from
   the bounce; if the desktop cannot take it, nothing changes and the result
   is `no_refresh` at once); `restart:true` closes and reopens it (the
   new editor window comes to the front). Both refuse while a dialog is
   open, and the user's own editor needs `confirm:true` (their OK, each
   time) — or they click *Exit Safe Mode*, the only way on macOS / Linux.
   The user's own editor: ask the user.

The response has `source:"win32-host"`, `present`, `dialogs`, and `ambiguous`;
a single result also exposes its fields at the top level. Open Unity Bug
Reporter windows come separately in `bugReporters` (never answerable; see
"After a crash" below) and do not count towards `present`. Startup scanning
does not depend on an editor bridge or change its automatic save policy.
`get_policy`/`set_policy` still target the connected editor and reject host
selectors. On macOS/Linux `list` maps to bridge inspection; startup recovery
without a bridge is currently Windows-only. Unity-drawn modal windows still
need the editor bridge to report them and may require a user click.

`unity_open_project` checks fresh process command lines before launching,
including editors still loading, and combines concurrent requests for the
same project. Windows launches through this server or the Unity CLI restore
missing profile/AppData/CommonApplicationData variables from Windows known
folders while preserving explicit environment values. This prevents startup
failures caused by MCP hosts omitting those variables.

## After a crash: recovery dialogs, crash context, Unity Bug Reporter

When an editor crashes and is relaunched, its startup can stop at a native
recovery prompt such as *Scene Backup Detected* before the plugin loads. With
the bridge down and no port file, `unity_get_status` checks this host-side
(Windows, time-boxed, never while connected) instead of reporting "still
loading":

- `blockedByDialog` — the dialog's `title`, `message`, `buttons`, `dialogId`,
  `answerable`, `textComplete` and `processId`; the status says the editor is
  BLOCKED. Answer with that `dialogId` and a `button` label. When its text
  could not be read completely (`answerable:false`) there is no `dialogId`:
  inspect it again with `unity_manage_dialog {action:"get", processId}`. Which
  scene backup to keep is often the user's call.
- `recentCrash` — the newest crash of this project in the last 6 hours:
  `time`, `folder`, `dumpPath`, and `log`: the file that actually holds the
  crash report, with `why`. On Unity 6.6+ the crash folder's `Editor.log` is
  only the startup stub (`logCopy.startupStubOnly:true`); the real log is
  `<project>/Logs/Editor.log`, rotated to `Logs/Editor-prev.log` once the
  editor restarted. `summary` has the `headline`, top `managedFrames` and
  `nativeFrames`, and the last log lines `before` the crash.
- `editorExited` / `editorProcesses` — whether the editor behind the last
  connection exited (crash or quit) rather than reloading, and which editor
  processes serve the project now. Calls made after an exit fail at once with
  `EDITOR_EXITED` instead of being described as a domain reload; a call that
  was running when the editor died gets `EDITOR_EXITED`, `retryable:false`
  (its result is unknown). A server that never reached the editor (a new
  session, the editor closed before it) fails at once with
  `EDITOR_NOT_RUNNING` when no editor process for the project exists (Unity
  Hub's `unity.exe serve` helper does not count), and with `EDITOR_STARTING`
  after the wait when one runs but its bridge never came up.
- `bugReporters` — see below. `unity_doctor` adds `recent-crash` and
  `bug-reporter` checks.

**Unity Bug Reporter.** After a native crash Unity starts
`UnityBugReporter.exe`, a separate app. It blocks nothing — not the editor,
not the bridge. `unity_manage_dialog` `get`/`list` (Windows) report it under
`bugReporters` with `kind:"bug_reporter"`, `answerable:false`, `processId`,
`startTime`, the `crash` it belongs to (folder, time, dump, crash report ID),
`reportType` (e.g. `CrashAuto`), `submitEnabled`, and `attachments` as its
window lists them (`size` as shown when it opened; `changedSinceOpened:true`
when the file has since been rewritten, e.g. logs rotated by a restart).
`includesProjectFolder:true` means submitting would upload the whole project.

- **Never submit it, fill it in, or answer it.** Submitting sends the listed
  files to Unity; that is the user's decision. Tell the user it is open, what
  it would send, and leave it.
- `{action:"dismiss", dialogId:"bug-reporter:<pid>:<start>"}` closes one
  WITHOUT sending (WM_CLOSE, the window's own close), only when the user asks.
  It needs the exact `dialogId` from `list`, re-checks process name, pid,
  start time, window and title, and reports what was `discarded`. The crash
  folder and the logs stay on disk. `answer` refuses bug reporters.

## What a blocked call looks like

| Situation | What you get | Do |
|---|---|---|
| `win32-host` | Server-side Windows scan, available before the plugin loads | yes, complete native text and real buttons required |
| A NEW call arrives while a dialog is open | `EDITOR_BUSY`, `busyReason:"blocked_by_dialog"`, `retryable:true`, the dialog attached. The bridge first retries for ~10 s in case the watchdog auto-answers it. | The call never ran. Answer the dialog, then RE-SEND the same call. |
| A call was already queued (or executing) when the dialog opened | After ~15 s: `EDITOR_BUSY`, `queued:true` (or `executing:true`), `retryable:false`, `jobId` — the call is now a job | It still runs once the dialog closes. Answer the dialog; do NOT re-send — `unity_job {action:"wait", jobId}` returns its result. |
| A call queued behind KNOWN work (a long run_command, a menu runner, a build, play-mode entry) | After ~15 s: `EDITOR_BUSY`, `busyReason:"busy"`, `queued:true`, `jobId`, `activeWork[{kind, tool, jobId, elapsedMs, progress}]` — no dialog advice | Not a dialog or hang. Wait for that work; fetch this call's result with `unity_job`; do NOT re-send. |
| A tool ran while a dialog opened/closed | Result carries `dialogsDuringExecution` | Read it; the tool's effect may be partial. |

`unity_get_status` shows `editorState:"blocked_by_dialog"` (or `stalled` for a
main thread that is not ticking with no classified dialog and no known work;
known work shows as `editorBusyWith` instead).

## Reading and answering

1. `unity_manage_dialog {action:"get"}` → `title`, `message`, `paths` (assets
   it names), `buttons[{index, label, role, isDefault}]`, `answerable`,
   `userActionRequired`, `securityPrompt`, `category`, `source`, `backend`,
   `experimental`, `platformSupport`.
   - `answerable:false` / `userActionRequired:true` → only the user can clear
     it: tell them what it says and which button to press. Stop here.
   - `securityPrompt:true` (`category:"package_trust"`: Unity 6.6's "Missing
     signature" / "Invalid signature" for an unsigned package) → whether to
     import it anyway is the user's security decision: tell them, never answer
     it. Once it is closed, check what was really imported with
     `manage_asset_store inspect {packagePath}`; import packages with
     `manage_asset_store import` instead (it asks for the user's OK up front).
     `categoryBasis:"import_in_flight"` means it was only inferred from a running
     import (localized title): probably that prompt, possibly the import's own
     progress window, which closes by itself.
2. Decide from what YOU changed: your edits worth keeping → *Save*; scratch
   state, or dirty only because a tool touched it → *Don't Save*; the
   operation should not run → *Cancel*.
3. `{action:"answer", buttonIndex:N}` — or `button:"Don't Save"` (intent words
   such as `"discard"` match), or `key:"default"|"cancel"` (what Return /
   Escape do). It polls until the dialog really closes and reports `clicked`
   vs `still_open`.

`kind` / `role` are best-effort English naming (`unknown` / `other` on
localized editors): read `message`, answer by `index`. Never answer by
position — Unity's prompt is Save | **Cancel** | Don't Save — and never by
`controlId`.

## `source` values

| `source` | Meaning | Answerable |
|---|---|---|
| `win32` | Windows window scan | yes |
| `macos-ax` | macOS Accessibility API | only with `UNITY_MCP_NATIVE_DIALOGS=1` |
| `x11` | Linux X11 (EXPERIMENTAL, OFF unless opted in; title only — GTK draws the rest) | only with `UNITY_MCP_NATIVE_DIALOGS=1`, and only by `key` |
| `unity-modal` (kind) | A modal window Unity draws itself (`EditorWindow.ShowModal`, e.g. Package Manager prompts) | no — ask the user to press its button |
| `unity-modal` + `securityPrompt:true` (`category:"package_trust"`) | Unity's package signature prompt ("Missing signature") | never — the user's security decision; verify with `manage_asset_store inspect` afterwards |
| `editor-events` | Unity announced it (`EditorDialogEvents`, Unity 6000.7+, every platform) | no — tell the user which button to press |

## Platforms

- **Windows:** full support (detect + answer), verified.
- **macOS:** verified; detects by default, answering is opt-in with
  `UNITY_MCP_NATIVE_DIALOGS=1` in the EDITOR's environment (e.g.
  `open -n -a Unity.app --env UNITY_MCP_NATIVE_DIALOGS=1 --args -projectPath
  <project>`). Unity-drawn modal windows are `unity-modal`, as on Windows.
  It needs the Accessibility permission (System Settings › Privacy & Security
  › Accessibility) of the app macOS holds responsible for the editor: Unity
  when it was started on its own (`unity_open_project`, which launches through
  `open`; Finder; `open -n -a`), but the parent app when another app spawned
  the binary as its child (e.g. a terminal). Without it `backend.healthy` is
  false and `backend.reason`/`fix` name that app. A grant takes effect without a
  restart; in answer mode the editor asks macOS once to add itself to the
  list.
- **Linux/X11:** OFF by default (the backend shares Xlib state with the
  editor's GTK thread and is untested on real hardware). Opt in with
  `UNITY_MCP_NATIVE_DIALOGS=detect` (title only) or `=1` (also answers, by
  key only: `key:"default"` = Return, `key:"cancel"` = Escape — refused on
  save prompts and three-button dialogs, where Escape means *Don't Save*).
  Wayland is not supported.
- Unknown or ambiguous `button` labels are an `INVALID_ARGS` error listing the
  real buttons; nothing is clicked on a guess, and Yes/No prompts are never
  auto-answered by a policy.
- `UNITY_MCP_NATIVE_DIALOGS`: unset = Windows answers, macOS detects only, Linux off;
  `1`/`on`/`answer` = detect + answer; `detect` = detect only; `0`/`off` = no
  native scanning (editor events still report on 6000.7+).

## Policies (unattended runs)

- `{action:"set_policy", saveChanges:"save"}` answers future save prompts by
  itself (`"discard"` loses unsaved work — only on the user's say-so); the
  default `ask` reports instead of clicking. `externalChange` ("modified
  externally — reload?") defaults to `reload`.
- The policy survives domain reloads but resets when the editor restarts;
  `UNITY_MCP_MODAL_SAVE_POLICY` (`ask|save|discard`) and
  `UNITY_MCP_MODAL_EXTERNAL_POLICY` (`ask|reload`) in the editor's environment
  set a persistent default. A dialog that is already open is not answered
  retroactively — use `answer`.
- Save before a build to avoid its prompt. With the Test Framework installed,
  `run_tests` checks unsaved scenes and Prefab Mode before running. The
  default policy returns `dirtyScenes`. A `save` or `discard` policy applies
  directly, even with native dialog clicking off.
