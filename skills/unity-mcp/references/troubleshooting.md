# When things look wrong — diagnosis and recovery

Read this when the server does not start, calls answer "not connected", the
editor sits in Safe Mode, a port file is stale, a tool is missing or
"disabled", a call hangs, or a dialog blocks the editor.

## Start with unity_doctor

- **Run `unity_doctor` first.** Editors, process, port files, scoping, editor
  state, compile errors, bridge ping, host config — each failure with its fix.
- **A shipped fix does not show up** (an updated server still answers the old
  way): check `unity_get_status` `serverProcess`. `restartNeeded: true` (also
  said in `status`, and the doctor's `server-process` check warns) means the
  host still runs the server code it loaded before the update, although
  `unityPackageVersion` already names the new release: ask the user to
  restart the MCP host. `node <unity-mcp>/bin/cli.cjs call …` runs the files
  on disk at every call.

## The server does not start

- **The server itself does not start** (the client's MCP process exits before
  any answer, e.g. in a sandbox): `node <unity-mcp>/bin/launch.cjs --preflight`
  checks every startup requirement (JSON on stdout; exit 0, or the first
  failure's class code 81–90). Started through `bin/launch.cjs`, a failed
  start writes one stderr line `[unity-mcp] startup failed before RPC:
  class=… code=… exit=… transmitted=… detail=… hint=…` and exits with that
  code (80 = crash, see its detail). A client that runs tsx + `src/server.ts`
  itself gets only exit 1 for tsx's own steps (temp folder, IPC pipe, second
  node, esbuild, the Windows user-account lookup): start through the
  launcher, or run `--preflight` first. The CLI's launcher `bin/cli.cjs` does
  the same for the CLI (`transmitted=false`: nothing reached an editor), and
  `node <unity-mcp>/bin/cli.cjs --preflight` (first argument only) checks the
  CLI's requirements.
  89 `user-info-unavailable` (`os.userInfo()`: `uv_os_get_passwd`, e.g.
  Codex's sandbox): both launchers answer it for tsx from `USERNAME` (one
  stderr line) and stop with 89 only without one; then request a process
  scope that allows the lookup. Never edit tsx or the user profile.
  `unity_install_package` writes host entries as `node <unity-mcp>/bin/launch.cjs`
  (plus `UNITY_PROJECT_PATH`) and rewrites an older `npx --prefix … tsx
  …/src/server.ts` entry in place, keeping the user's own keys (`unity_doctor`
  names an entry still in that older form: `…:launcher`, info).
  Never point TEMP elsewhere to get past a temp error: the editor's port
  files and handshake token are in its TEMP.
- **Raw Node `EPERM`/`EACCES: … lstat '<a folder above the install>'`**
  (frames `toRealPath` and `resolveMainPath`, no `[unity-mcp]` line): Node
  stopped before any launcher ran, `--preflight` included, and nothing
  reached Unity. The sandbox may read the install but not a folder above it
  (past a symbolic link or junction above it, Node names that folder under
  the link's target).
  Re-run with `node --preserve-symlinks --preserve-symlinks-main
  <unity-mcp>/bin/cli.cjs --project <path> call …`. Give both flags; the
  launcher passes them on. A wrapper that builds its own `node` command line
  can instead append both flags to `NODE_OPTIONS` in that child's
  environment only (keep what is there; every node process that inherits it
  gets them). A failure after that is the usual classified line
  (90 `package-path-denied` when `--preserve-symlinks` is missing; without
  `--preserve-symlinks-main` Node stops with the raw error above). If Node says `Cannot
  find module` for a file that exists, the install itself is unreadable: ask
  for a process scope that can read it.

## Editor frozen or bridge down: read Editor.log

- **Editor frozen, mid-reload, in Safe Mode or bridge down?**
  `unity_editor_log` reads Editor.log from disk: `{action:"section",
  section:"compile"|"reload"|"crash"}` (`maxChars` bounds the whole section;
  counts and `warningCodes` stay complete, `warningsOmitted` says what was
  cut; `reload` always gives `inProgress` and `reloadCount`, and `maxEvents`
  lists up to 50 reloads), `grep`, `tail`, or poll with the
  returned `cursor` (`reset:true` = editor restarted). On Unity 6.6+ it
  follows the per-user stub to `<project>/Logs/Editor.log`; `resolvedPath` /
  `resolution` say which file it read and why.

## Not connected

- **"Not connected"?** `unity_get_status`: not running → `unity_open_project`
  (Unity Hub's `unity.exe serve` helper is not an editor:
  `unityHelperProcesses`); `blockedByDialog` (e.g. *Scene Backup Detected*
  after a crash) → answer it with `unity_manage_dialog` and its `dialogId`;
  `recentCrash` → read its `log` and `summary`; running → wait (after ~12 s
  the server wakes an idle editor without activating it); still down →
  `unity_doctor`. `EDITOR_NOT_RUNNING` / `EDITOR_EXITED` = no editor, not a
  reload. An open Unity Bug Reporter (`bugReporters`) blocks nothing: never
  submit it — tell the user ([dialogs.md](dialogs.md)).

## Safe Mode loop

- **Safe Mode loop.** An editor opened with compile errors sits in Safe Mode
  and no package loads (not the plugin, not com.unity.pipeline): no port
  file, no bridge, no `unity_cli` recompile. Read
  `unity_get_status.compileErrors` (from Editor.log; `safeMode.errorFiles`
  says which files changed since that compile, `probablyFixed` when all did),
  fix the `.cs` files with file tools, then make it recompile — it only does
  on focus or a new start. `safeMode.next` names the call. On Windows:
  `unity_open_project {projectPath, refresh:true}` puts the editor in the
  foreground for a moment (about 1–5 s, until its log shows the refresh) and
  gives the foreground back — an editor that already is the foreground
  window (usual right after its start) goes to the desktop for about half a
  second (up to 1–2 s if Unity does not react to the first) and back
  instead, and keeps it (`foreground.technique:"bounced"`,
  `lostForegroundMs`; only ever the desktop, but keys typed meanwhile reach
  the desktop — Enter opens the selected icon, Delete recycles it; a window
  the user picks meanwhile or another virtual desktop is left alone,
  `reason:"moved-on"`; when the desktop cannot take the foreground nothing
  changes and the result says so at once: `technique:"already"`,
  `no_refresh`);
  `restart:true` closes it (never forced; a save
  prompt is cancelled and reported) and reopens the project with its own
  flags — the new editor window comes to the front and keeps it. Use
  restart when a refresh cannot help (e.g. a package import Safe Mode
  skips); with the default `waitMs` it often returns `pending`. Both only
  for an editor unity-mcp launched (`safeMode.launchedByUnityMcp`); the
  user's own editor needs their OK (`confirm:true`, each time — it stays
  theirs after a restart) or their click on *Exit Safe Mode*. On
  macOS / Linux only that click helps. The `outcome`: `plugin_loaded`
  (left Safe Mode, the bridge connects), `still_in_safe_mode` (the new
  `compileErrors`: fix, repeat), `dialog` (e.g. *Enter Safe Mode?* again
  after a restart), `pending` (still working: `unity_get_status`).
  `NOT_IN_SAFE_MODE` means the editor is not stuck (plugin up, loading or
  reloading): wait for the bridge instead. For an editor YOU
  launched you can also answer the startup *Enter Safe Mode?* prompt
  (`kind:"safe_mode_prompt"`) with **Ignore**: packages load from the last
  successful compile, the bridge connects and the script tools report the
  errors (do not save scenes or prefabs while scripts are missing) — if the
  project never compiled, nothing loads: fix, then `refresh:true` the same
  way. The user's own editor: ask them.

## Stale port file

- **Hang, or `token mismatch` / `bad or missing handshake` in the console →
  stale port file.** A crashed editor leaves `unity-mcp.*.port` (JSON: `port`,
  `token`, `pid`, `project`) in the OS temp dir; the bridge deletes files
  whose `pid` is dead automatically and ignores files without a `pid`. Run `unity_doctor` (or `node bin/cli.cjs
  editors`) — do NOT delete port files from a shell: a sandboxed or Git Bash
  `ps` may not see `Unity.exe`, so you would delete the live editor's file.
  Two LIVE editors is the scoping case (golden rule 10: [project-binding.md](project-binding.md)).

## Tool missing or "disabled"

- **Tool missing / "disabled by the user"?** Usually the default core profile or a client-side list
  (golden rule 9 in [golden-rules.md](golden-rules.md): hosts snapshot and
  truncate tool lists). Ladder: (1) `unity_list_tools` → (2) `unity_call {tool, params}` →
  (3) read the `unity://server/tools` resource (resources survive a hidden
  tool list) → (4) leave MCP and use the CLI, which shares the bridge code:
  ```bash
  node <server>/bin/cli.cjs list --tag scripts --compact
  node <server>/bin/cli.cjs call run_command '{"code":"return 1+1;"}'
  node <server>/bin/cli.cjs doctor
  node <server>/bin/cli.cjs editors      # live editors, ports, states
  ```
  Windows PowerShell 5.1 strips the double quotes inside inline JSON, so
  pipe the params to `-` or read them from a file (keep the quotes on `'@…'`).
  5.1 pipes ASCII (`ü` arrives as `?`) unless `$OutputEncoding` is UTF-8,
  and PowerShell 5.1 and 7 read what the CLI prints in the console's code
  page (`ü` arrives as two other characters) unless `[Console]::OutputEncoding`
  is UTF-8. The first line sets both for the session:
  ```powershell
  $OutputEncoding = [System.Text.UTF8Encoding]::new($false); [Console]::OutputEncoding = $OutputEncoding
  '{"code":"return 1+1;"}' | node <server>/bin/cli.cjs call run_command -
  node <server>/bin/cli.cjs call run_command '@params.json'
  ```
  cmd.exe drops them too: use `call run_command @params.json` or
  `call run_command - < params.json` there.
  `<server>` is the unity-mcp folder that holds `bin/launch.cjs` (your MCP
  config's `unity-mcp` entry names it); `--project <path>` picks
  the editor. Exit codes: 0 ok, 1 error, 3 retryable, 4 still pending as a
  job (never re-send; `hint` names the `call unity_job` wait, inline and
  piped to `-` for 5.1, and echoed for cmd.exe; that wait exits 0, or 1 or 3
  when its answer carries an error such as Unity unreachable, while
  `terminal:false`: branch on `terminal`); died before the CLI
  ran: 80–90 and one `startup failed before RPC` line (direct `npx tsx
  <server>/src/cli.ts` exits 1 there). → (5) a hand-rolled
  NDJSON client on the port file: `{"type":"hello","token"}`, wait for
  `welcome`, unique `id` per `tool_call`, skip `working` keepalives.

## A call takes forever

- **A call is taking forever?** `unity_cancel` — see "Cancel semantics" in [jobs-and-waiting.md](jobs-and-waiting.md).

## Dialogs

- **Dialogs.** NEW calls made while a modal is open are refused
  (`EDITOR_BUSY`, `blocked_by_dialog`, `retryable:true`, dialog attached) —
  they never ran: answer, then re-send. Calls already queued report
  `queued:true` and still run once it closes — do NOT re-send.
  `unity_manage_dialog {action:"get"}` → `message`, `buttons[{index,label,
  role,isDefault}]`, `answerable`; `{action:"answer", buttonIndex:N}`. Your
  edits worth keeping → *Save*; scratch state → *Don't Save*; the operation
  shouldn't run → *Cancel*; answer by `index`, never by position. Answer only
  when `answerable:true`; `userActionRequired:true` means only the user can
  clear it — tell them. `securityPrompt:true` (`category:"package_trust"`,
  Unity 6.6's "Missing signature") is the user's security decision: never
  answer it, and afterwards check with `manage_asset_store inspect`. Save scenes
  before builds/tests. macOS answers only with `UNITY_MCP_NATIVE_DIALOGS=1`;
  Linux is experimental; `source:"editor-events"` is report-only (tell the
  user). Details: [dialogs.md](dialogs.md).

## Startup popups (Windows)

- **Startup popups (Windows).** `unity_manage_dialog {action:"list"}` works
  before the bridge loads. Select `processId`/`projectPath`, read the message
  and real buttons, then answer with the inspected `dialogId`. Duplicate
  project errors: OK, then use the original process. Package Manager errors:
  diagnose first; Continue can leave packages unloaded. `unity_open_project`
  returns the process ID and avoids duplicate launches while an editor loads.
