# Troubleshooting

An Editor can be ready and still refuse a new connection. Check `clientAdmission.state` in `unity_get_status` or `unity_doctor`. An accepted handshake reports `admitted`. A confirmed capacity rejection reports `refused` and `EDITOR_CLIENT_LIMIT`. A disconnected client that has only seen a full occupancy sample reports `not_connected` with `cause:"sampled_full"`. A slot may be reserved for a reconnect across a reload.

Reuse an already connected client or the [opted-in verification relay](verification-relay.md) for supported read-only checks. The `clientCapacity.occupied` and `clientCapacity.limit` fields are samples. `lastReportedPlugin` comes from a matching live-process port file and carries `verified:false`. Confirm the version after a successful connection. Older Editor packages may omit occupancy.

This page covers the diagnostic tools, launcher startup failures and their exit codes, an editor that does not connect, Unity package problems, modal dialogs, Codex registration, and clients that hide tools.

## First steps

Three tools answer without a working editor connection:

| Tool | What it tells you |
|---|---|
| `unity_doctor` | Runs every check end to end and gives a fix for each one that fails |
| `unity_get_status` | Whether the bridge is connected, the editor state and the project scope |
| `unity_editor_log` | The editor's log file, read from disk |

Outside an MCP client the same tools run through the CLI:

```bash
node /absolute/path/to/unity-mcp/bin/cli.cjs doctor
node /absolute/path/to/unity-mcp/bin/cli.cjs call unity_get_status
```

### `unity_doctor`

The result has `healthy`, a `summary` and a list of `checks`. Each check has a `name`, a `status` (`ok`, `info`, `warn` or `fail`), a `detail` and, when something is wrong, a `fix`. `projectPath` is optional and selects the project for the package and config checks.

| Check | Looks at |
|---|---|
| `server-process` | Whether this server process still runs the files in its folder. It warns after an update that the running server has not loaded, or when Claude Code replaced the plugin version it runs from: restart the MCP host. The CLI, which loads the files at every call, has no such check |
| `editors-installed` | Installed Unity editors |
| `unity-cli` | The Unity CLI (optional) |
| `unity-process` | Running editor processes |
| `port-file`, `discovery-access` | Port files in the temp folder and whether they can be read |
| `project-scope` | Which project this server is scoped to |
| `editor-state`, `editor-info` | State and version reported by the editor |
| `compile-errors` | Script compile errors |
| `build-system` | A script compile that Unity's build system failed without CS errors ("Internal build system error"), which leaves the editor without its scripts and the Unity package not loaded |
| `safe-mode` | An editor that is in Safe Mode |
| `recent-crash`, `bug-reporter` | A recent editor crash and an open Unity Bug Reporter window |
| `loopback`, `bridge` | Local TCP and a live ping through the bridge |
| `package-installed` | The Unity package in the project's manifest, and for a `file:` path, that its folder still has the package |
| `plugin-version` | The package version the editor runs against the version the server bundles. The fix follows how that editor's project installs the package, and the detail names the project |
| `host-detection` | MCP hosts found for the project |
| `workspace-mcp`, `workspace-mcp:<host>`, `user-mcp:<host>` | The `unity-mcp` entry in each host's MCP config: `workspace-mcp` is VS Code's, `workspace-mcp:<host>` another project-level host's, `user-mcp:<host>` a machine-wide host's. A `:launcher` suffix marks an entry in the form earlier releases wrote, a `:plugin-cache` suffix an entry that starts the server from another version folder of the Claude Code plugin, a `:stray` suffix a config file inside the Unity project folder that the host does not read because it opens the repository root |
| `other-unity-servers` | Other Unity MCP servers and duplicate registrations, see [unity-official-tooling.md](unity-official-tooling.md#coexistence-detection) |
| `pipeline-package` | Unity's Pipeline package (optional) |
| `player-release` | The package release reported by the selected development player, with a fix when its version is unverified or differs from the installed release |

#### Release chain

`unity_doctor` returns a `releaseChain` with the following evidence:

| Field | Evidence |
|---|---|
| `installedServer` | The server installation folder and its on-disk version, bundled Editor package version and source hash when available |
| `loadedProcess` | The MCP process's startup version, PID, source hash and restart status. Run the doctor in the host session you want to check. A one-shot CLI invocation cannot inspect another host's loaded process |
| `editor` | A package version is verified only when a live Editor welcome names the selected project. `lastReported` is an unverified port-file value. `packageConfiguration` describes the manifest or embedded copy on disk |
| `player` | The selected player's package version from the token-authenticated welcome. The build GUID identifies that player build, and the application version comes from Unity's Player settings. Older players can answer without reporting their package release |
| `actions` | The affected layer and what to do next, such as restarting the MCP host, refreshing or updating the Editor package, or launching or rebuilding the development player |

Use `unity_list_players` to find the running development player, then pass its PID. You can also use its exact `playerId`, with the PID to disambiguate duplicate labels. Pass `discoveryDirectories` if it uses a private temp directory. The doctor only handshakes with the selected player and leaves its discovery files alone. Select the player built from the project you intend to verify.

```json
{"projectPath":"/workspace/Game","playerPid":12345}
```

Version matches compare release labels. The server source hash covers server files. Unity assigns a build GUID to identify the player build. [Unity Application.buildGUID](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Application-buildGUID.html)

### `unity_get_status`

| Field | Meaning |
|---|---|
| `status` | One sentence that describes the situation and the next step |
| `bridgeConnected` | Whether the server holds a connection to an editor |
| `connectedProject`, `connectedPort` | The editor the server is connected to |
| `editorState` | `settling`, `ready`, `compiling`, `reloading`, `playing`, `blocked_by_dialog` or `stalled` |
| `compilationFailed`, `compileErrors` | The last script compile failed, and its errors. The editor then still runs the previously compiled code |
| `projectScope`, `projectScopeProblem` | The project the server serves, where that came from, and what is wrong with it |
| `clientCapacity` | Used and available editor connections |
| `pluginVersion` | Version of the Unity package in the editor |
| `unityPackageVersion` | Version of the Unity package the server bundles, read from disk at every call |
| `serverProcess` | The code this server process loaded at its start: `pid`, `startedAt`, `version` and `sourceHash` (a hash of its source files, the same for LF and CRLF copies). `onDisk` has the `version` and `sourceHash` of the files in its folder now, and `changedFiles` when they differ. `runsFilesOnDisk: false` means an update changed them; `replacedByPluginUpdate` means Claude Code replaced the plugin version folder it runs from. Either sets `restartNeeded: true`, and `status` then says to restart the MCP host. Absent from the CLI, which loads the files at every call |
| `hosts[]` (with `projectPath`) | One entry per MCP host: `host`, `label`, `scope` (`project` or `user`), `path` of its MCP config, `exists`, `configured` (an entry starts this server for this project; in a machine-wide config, one pinned to this project), `entryName` (that entry's name), `foreignEntry` (the entry named `unity-mcp` starts another install: in a project-level config `unity_install_package` repoints it only with `force: true`, in a machine-wide config it adds a per-project entry instead), `outdatedEntry` (written in the form of an earlier release; a reinstall rewrites it), `otherPluginVersion` (starts another version folder of the Claude Code plugin), `parseError`. `foreignEntry`, `outdatedEntry` and `otherPluginVersion` appear only when true |

While the bridge is down the status also reports what it can find from the host side: `safeMode`, `recentCrash`, `editorExited` and `editorProcesses`, and on Windows `blockedByDialog` for a native dialog that blocks the editor's startup.

### `unity_editor_log`

Reads `Editor.log` from disk without talking to Unity, so it works while the editor is frozen, in a domain reload, in Safe Mode or not connected.

| Action | Returns |
|---|---|
| `tail` (default) | The last lines |
| `since` | Only what was appended after a `cursor` from an earlier call |
| `grep` | Matches of a regular expression, with context lines |
| `section` | `compile`: the last script compilation with its errors. `reload`: the latest domain reloads and asset refreshes with their timings, how many the scanned log holds (`reloadCount`, `refreshCount`; `maxEvents` lists up to 50), and whether a reload is still running (`inProgress`). `crash`: the last crash report with a summary |
| `paths` | Which log files are in play |

`level` filters by severity and `stripStackTraces` drops stack frames. The result names the file it read in `resolvedPath`.

## The server does not start

When the server process stops before it answered its first request, the launcher writes one classified line to stderr and exits with the code of that class:

```
[unity-mcp] startup failed before RPC: class=<class> code=<code> exit=<n> transmitted=<bool> requests=<n> toolCalls=<n> detail="…" hint="…"
```

`hint` names the fix. `transmitted` tells whether any request had been forwarded to the server process.

### Launcher exit codes

| Exit | Class | Meaning | Fix |
|---|---|---|---|
| 80 | `server-crash` | The server stopped for a reason no other class covers | Run the preflight below. If every check passes, report the error output |
| 81 | `node-too-old` | Node.js is older than 20 | Install Node.js 20 or newer and restart the MCP client |
| 82 | `dependencies-missing` | Dependencies are not installed and the launcher's own `npm install` did not succeed | Run `npm install --include=dev` in the unity-mcp folder, from a shell with network access |
| 83 | `package-unreadable` | The process cannot read the unity-mcp folder | Grant read access to the folder (`src` and `node_modules`) or reinstall |
| 84 | `esbuild-missing` | esbuild's native binary for this platform is missing or has the wrong version | Run `npm ci --include=dev` in the unity-mcp folder |
| 85 | `esbuild-spawn-denied` | The process may not execute the esbuild binary | Allow it to execute `node_modules/@esbuild/<platform>-<arch>/esbuild` |
| 86 | `temp-not-writable` | tsx cannot write its folder `tsx-<user>` in the temp folder | Allow writes there, or use the loader route below |
| 87 | `ipc-pipe-denied` | tsx cannot create its named pipe | Allow it, or use the loader route below |
| 88 | `node-spawn-denied` | A child node process could not be started | Allow child processes, or use the loader route below |
| 89 | `user-info-unavailable` | The Windows user-account lookup is refused for this process | Start through `bin/launch.cjs` or `bin/cli.cjs` with `USERNAME` set, or allow the lookup |
| 90 | `package-path-denied` | The process may not read a folder on the path to the unity-mcp folder, which Node needs before it runs a file there | Start Node with `--preserve-symlinks --preserve-symlinks-main`, see [Node stops before a launcher runs](#node-stops-before-a-launcher-runs) |

Do not point `TEMP` at another folder to fix class 86. The editor writes its port file and token into its own temp folder, and a server with a different `TEMP` starts but finds no editor.

These exit codes are passed through without a classification:

| Exit | Meaning |
|---|---|
| 0 | Normal end |
| 2 | Invalid `--http` settings. The server printed the reason |
| 129, 130, 143 | The server was stopped by SIGHUP, SIGINT or SIGTERM |

Any other exit of 128 plus a signal number, for example a kill by an out-of-memory killer or a sandbox, counts as a failed start with `class=server-crash` and `code=SIG<name>`.

### Preflight

```bash
node /absolute/path/to/unity-mcp/bin/launch.cjs --preflight
node /absolute/path/to/unity-mcp/bin/cli.cjs --preflight
```

It starts no server and installs nothing. It prints a JSON report on stdout with `ok`, `exit`, `node`, `platform`, `package`, `tempDir`, `checks` and `durationMs`, and exits with 0 when every required check passes, else with the exit code of the first failed check's class. The second line runs the same checks for the CLI: its `package-files` check reads `src/cli.ts` and `src/cli-support.ts` instead of `src/server.ts` and `src/server-core.ts`, its `package-path` check resolves `src/cli.ts` instead of `src/server.ts`, and its hints name `bin/cli.cjs`. The CLI takes `--preflight` only as its first argument; anywhere else it refuses it and runs no command.

| Check | Required | Tests |
|---|---|---|
| `node-version` | yes | Node.js 20 or newer |
| `package-files` | yes | `package.json` and `src/` are readable |
| `dependencies` | yes | tsx, esbuild, the MCP SDK and zod are installed |
| `package-path` | yes, unless the preflight itself runs with both `--preserve-symlinks` flags | Node can read every folder on the path to the unity-mcp folder. Without that it stops before it runs a file there, see [Node stops before a launcher runs](#node-stops-before-a-launcher-runs) |
| `esbuild-binary`, `esbuild-spawn` | yes | The esbuild binary exists and runs |
| `user-info` | only where tsx needs it and the environment gives no user name | `os.userInfo()` answers |
| `temp-writable` | yes | tsx's folder in the temp folder is writable |
| `tsx-ipc-pipe` | yes | tsx's pipe can be created |
| `node-spawn` | yes | A child node process starts |
| `loopback-tcp` | no | TCP on `127.0.0.1` works. Without it the server starts but cannot reach an editor |
| `port-files` | no | Port files in the temp folder can be read |

### Loader route

In a sandbox that forbids tsx's pipe, its temp folder or child processes, start the server through tsx's loader alone. This needs Node.js 20.6 or newer:

```bash
TSX_DISABLE_CACHE=1 node --import file:///absolute/path/to/unity-mcp/node_modules/tsx/dist/loader.mjs /absolute/path/to/unity-mcp/src/server.ts
```

This route does not help with class 89; use the launchers there.

### Node stops before a launcher runs

Before Node.js runs a file, it looks up the file's real path. It reads the attributes of every folder on the way, from the drive root down. In a sandbox that lets a process read the unity-mcp folder but not a folder above it, such as the user profile folder, Node stops with its own error before `bin/cli.cjs` or `bin/launch.cjs` runs. That includes `--preflight`, so no `[unity-mcp]` line and no preflight report appear, and nothing reaches the editor:

```
Error: EPERM: operation not permitted, lstat 'C:\Users\<user>'
    at Object.realpathSync (node:fs:…)
    at toRealPath (node:internal/modules/helpers:…)
    at Function._findPath (node:internal/modules/cjs/loader:…)
    at resolveMainPath (node:internal/modules/run_main:…)
```

You can recognise it by three things: the error is `EPERM` or `EACCES` from `lstat`, the path is a folder that contains the unity-mcp folder (past a symbolic link or junction above it, Node names that folder under the link's target), and there is no `[unity-mcp]` line. The same command works in a process that may read that folder.

Start Node with `--preserve-symlinks --preserve-symlinks-main`. Node then uses the paths as given and does not look at the folders above them. Both launchers pass the two flags on to tsx and to the node process tsx starts:

```bash
node --preserve-symlinks --preserve-symlinks-main /absolute/path/to/unity-mcp/bin/cli.cjs --project /path/to/SpaceGame call run_command '{"code":"return Application.unityVersion;"}'
node --preserve-symlinks --preserve-symlinks-main /absolute/path/to/unity-mcp/bin/launch.cjs --preflight
```

Give both flags. `--preserve-symlinks-main` covers the file on the command line, and `--preserve-symlinks` covers the files it loads. With only the first, the launcher reports `class=package-path-denied` (exit 90) and names the full command. Run with both flags, the preflight passes and lists `package-path` as a warning, because a start without them would stop. Instead of the flags, you can let the process read the attributes of the folders above the unity-mcp folder.

A wrapper that builds its own `node` command line, such as an agent harness or a script, can put both flags in `NODE_OPTIONS` instead. Set it only in the environment of the node process it starts, and keep the `NODE_OPTIONS` that is already there. Every node process that inherits the variable gets the flags, including the processes the CLI or server starts. In Node.js:

```js
const { spawn } = require("node:child_process");
const nodeOptions = [process.env.NODE_OPTIONS, "--preserve-symlinks --preserve-symlinks-main"].filter(Boolean).join(" ");
spawn(process.execPath, ["/absolute/path/to/unity-mcp/bin/cli.cjs", "--project", "/path/to/SpaceGame", "call", "unity_get_status"], {
  env: { ...process.env, NODE_OPTIONS: nodeOptions },
  stdio: "inherit",
});
```

In a POSIX shell, a variable set in front of the command reaches only that command:

```bash
NODE_OPTIONS="--preserve-symlinks --preserve-symlinks-main" node /absolute/path/to/unity-mcp/bin/cli.cjs --project /path/to/SpaceGame call unity_get_status
```

In PowerShell, `$env:NODE_OPTIONS = …` lasts for the rest of the session, and in cmd.exe `set NODE_OPTIONS=…` does too. Both launchers and the preflight count flags from `NODE_OPTIONS` the same way as flags on the command line.

The flags do not help when the process cannot read the unity-mcp files themselves. Node then reports `Cannot find module` for a file that exists. Run the command in a process scope that can read the unity-mcp folder.

### CLI exit codes

| Exit | Meaning |
|---|---|
| 0 | Success |
| 1 | Error |
| 3 | The error is retryable: the same call can succeed later |
| 4 | Unity accepted the call and still holds it as a job. Do not send it again: wait for the job |
| 80–90 | The CLI did not start. `bin/cli.cjs` wrote one `startup failed before RPC` line with `transmitted=false`, and nothing reached an editor. The classes are those of the [launcher exit codes](#launcher-exit-codes); `node /absolute/path/to/unity-mcp/bin/cli.cjs --preflight` checks them |

Most tools run on the editor's main thread, one call at a time. When a call has waited there about 15 seconds behind other known work, such as a long `run_command`, a build or an import, Unity turns it into a job and answers `EDITOR_BUSY` with a `jobId`. Unity checks every 1.5 seconds. The call still runs later. A call whose turn comes sooner is no job: it runs and answers as usual. `call` then waits for that job on the same editor, for up to 10 minutes, and never sends the call again. `--job-wait <ms>` sets the limit. Before it waits, it writes one line on stderr that names the job.

With `--job-wait 0`, `call` exits 4 as soon as Unity answers `EDITOR_BUSY` with a job. Connection setup and about 15 to 17 seconds in the queue can precede this answer. The current Editor package serves the tool catalog during long calls without waiting for the main thread.

If a synchronous `run_command` keeps the main thread occupied, the Editor heartbeat can fall behind. When working frames confirm progress and the same job is running within its explicit `timeoutMs`, the bridge reports `busyReason:"busy"`, `heartbeatOverdue:true`, `elapsedMs`, and the Editor state separately. The CLI follows that job by default. A dialog, an unconfirmed stall or an exhausted command budget still returns the pending job immediately. Use `unity_job` with `action:"wait"` and the original `jobId`. Resubmission can repeat the work. Neither time limit interrupts synchronous C#.

When the job ends, `call` prints one of these:

- The tool's own answer, on stdout, with `followedJob {jobId, jobState, waitedMs}`. It exits with the code that answer gets.
- An error the editor recorded instead of an answer, on stderr, also with `followedJob`: an exception, a cancel, or a call dropped before it ran (`executed:false`). It exits 3 when the call was dropped before it ran and can be sent again as is, else 1. A call canceled while it was still queued never ran (`resultKnown:true`). A `TIMEOUT` whose `run_command` Task the job stopped tracking may still be running (`resultKnown:false`).
- When the outcome is unknown, an envelope on stderr with a top-level `jobId`, `jobState`, `terminal:true` and `resultKnown:false`, and no `followedJob`. That happens when a domain reload interrupted the job, the editor exited, the editor no longer knows the job (`JOB_NOT_FOUND`), or the job ended without a recorded result. It exits 1. Check the state the call would have changed before you send it again.

A job still pending when `call` returns exits 4. So do a call held behind a dialog and a `run_command` `TIMEOUT` whose work goes on (`continuationJobId`). The envelope's `next` names the job, and its `hint` gives the command that waits for it:

```bash
node /absolute/path/to/unity-mcp/bin/cli.cjs --project /path/to/SpaceGame call unity_job '{"action":"wait","jobId":"<id>"}'
```

In Windows PowerShell 5.1, which strips the double quotes inside that argument, pipe the params to `-` instead (the hint names this form too):

```powershell
'{"action":"wait","jobId":"<id>"}' | node C:\path\to\unity-mcp\bin\cli.cjs --project C:\path\to\SpaceGame call unity_job -
```

cmd.exe drops those double quotes too, but `echo` keeps them (the hint names this form as well):

```bat
echo {"action":"wait","jobId":"<id>"}| node C:\path\to\unity-mcp\bin\cli.cjs --project C:\path\to\SpaceGame call unity_job -
```

A `unity_job` wait that ends before the job does answers `terminal:false` with `waitTimedOut:true` and exits 0, or 1 or 3 when its answer carries an error, for example when Unity cannot be reached. Branch on `terminal`, not on the exit code.

The CLI reports startup failures in the same classes and with the same line format as the server launcher, without `requests` and `toolCalls`. `node /absolute/path/to/unity-mcp/bin/cli.cjs --preflight` checks them, see [Preflight](#preflight).

The CLI's hints and refusals name it by its full path, for example `node C:/Users/me/unity-mcp/bin/cli.cjs call unity_job -`, so a copied hint also works from the folder that holds a params file. A leading `~` in `--project`, in the CLI's own `UNITY_PROJECT_PATH` and in `skill install --root` is the home folder, also from Windows PowerShell 5.1, cmd.exe or inside quotes, where the shell passes `~` on as typed.

## The editor does not connect

Start with `unity_get_status`. Its `status` text names the reason in most cases.

| Symptom | Cause | What to do |
|---|---|---|
| `EDITOR_NOT_RUNNING` | No editor process has the project open | `unity_open_project {projectPath}` |
| `EDITOR_STARTING` | An editor runs but its bridge is not up yet | Wait while it imports. If it stays, check the rows below |
| The Console has no line `[UnityMCP] Listening on 127.0.0.1:<port>` | The package is not installed, did not compile, or was told not to start | `unity_doctor` check `package-installed`; `unity_editor_log {action:"section", section:"compile"}` |
| The Console shows `[UnityMCP] Server not started: …` | `UNITY_MCP_DISABLE` is set in the editor's environment, or the editor is a `-batchmode -runTests` run without `UNITY_MCP_PORT` | Remove the variable, or set `UNITY_MCP_PORT` for a headless test run |
| `safeMode` in the status | The editor is in Safe Mode | See [Safe Mode](#safe-mode) |
| `buildSystemFailure` in the status | The last script compile failed inside Unity's build system, with no C# errors. The editor runs without its scripts, so the package is not loaded. Waiting does not fix this | Make the editor recompile (Assets › Refresh, or click into it). If it fails the same way, close the editor, delete the project's `Library/Bee` folder and open the project again |
| `blockedByDialog` in the status | A dialog blocks the editor's startup | See [Startup dialogs](#startup-dialogs) |
| `AMBIGUOUS_EDITOR` | Several editors are open and nothing selects one | Scope the server, see [install.md](install.md#several-editors-and-project-scoping) |
| `PROJECT_SCOPE_RELEASED` or `projectScopeProblem` | The scope names a project that is gone or is no Unity project | Set `UNITY_PROJECT_PATH` and restart the server, or open the Unity project as the workspace |
| `EDITOR_CLIENT_LIMIT` | The editor's connection limit is reached | Close unused sessions or raise the limit, see [install.md](install.md#connection-limit) |
| `EDITOR_EXITED` | The editor behind the last connection quit or crashed | `unity_get_status` shows `recentCrash`; reopen with `unity_open_project` |
| `port-file` or `discovery-access` fails in `unity_doctor` | The server cannot find or read the editor's port file | The server and the editor must use the same temp folder and the same user account |

### The package did not compile

When the project has compile errors, the editor keeps running the code of the last successful compile. A bridge that already works keeps working and reports `compilationFailed:true`. If there was no successful compile yet, nothing loads and the bridge cannot start.

`unity_editor_log {action:"section", section:"compile"}` lists the compile errors without a bridge. Fix them in the files, then let the editor recompile.

### Safe Mode

Unity offers Safe Mode when a project has compile errors at startup. It can also enter Safe Mode with no C# errors, when its build system cancelled the startup compile; then there are no files to fix, and the editor only needs to recompile. In Safe Mode no package loads, so the bridge cannot connect.

| Situation | What to do |
|---|---|
| The *Enter Safe Mode?* prompt is open on an editor you started | Answer **Ignore**. Packages then load from the last successful compile and the bridge connects. Do not save scenes or prefabs while scripts are missing |
| The editor is in Safe Mode, on Windows | Fix the files, then `unity_open_project {projectPath, refresh:true}` gives the editor the foreground for a moment so it recompiles. `restart:true` closes and reopens it. Both refuse while a dialog is open |
| The editor is in Safe Mode, on macOS or Linux | Fix the files, then click *Exit Safe Mode* in the editor |
| The editor was not started by unity-mcp | `refresh` and `restart` need `confirm:true`, which stands for the user's consent each time. Ask the user first |

### Startup dialogs

A Package Manager error, a "project already open" message or a recovery prompt after a crash can block the editor before the package has loaded.

On Windows the server scans the native dialogs of Unity processes by itself, without a bridge:

1. `unity_manage_dialog {action:"list"}` lists them. Narrow it with `processId` or `projectPath`. `unity_open_project` returns the process id.
2. Read the title, message and buttons.
3. Answer with the inspected id: `{action:"answer", dialogId:"<id>", button:"OK"}`, or `buttonIndex`.

The server reads the dialog again before it clicks. If the content changed, nothing is pressed and the answer fails with `DIALOG_CHANGED`, which carries the current id and content. A label that matches no button never clicks anything.

On macOS and Linux this host-side scan does not exist. Dialogs are reported through the editor bridge once the package has loaded; a dialog that appears before that must be answered by the user in the editor.

## Unity package problems

| Symptom | Cause | What to do |
|---|---|---|
| `unity_doctor` check `package-installed` fails: the `file:` path's `package.json` does not exist | The manifest points at a folder that is gone. The clone moved, or a Claude Code plugin update removed the plugin version folder the path pointed into | Run `unity_install_package` again. From the Claude Code plugin, pass `source: "github"` (the default there), so the reference survives plugin updates |
| `unity_doctor` check `plugin-version` warns | The editor runs another version of the Unity package than the server bundles. Tools added or changed in between may be missing or behave differently | Follow the check's `fix`, which depends on how the editor's project installs the package: `updateEmbedded: true` for an embedded copy; `source: "github"` or a new `#v<version>` tag for a git URL; `manage_editor refresh_assets` or an editor restart for a `file:` path to this server; a new pin for a registry install. When the project already asks for the bundled version, Unity has not resolved or imported it yet: focus the editor, run `manage_editor refresh_assets`, or restart the editor |
| `unity_doctor` check `workspace-mcp:<host>:plugin-cache` or `user-mcp:<host>:plugin-cache` warns | The entry was written from the Claude Code plugin before a plugin update, so it starts the server from the previous version's folder. Claude Code removes that folder some days after the update | Run `unity_install_package` with that host in `hosts`. It repoints the entry at the running version in place |
| A `file:` path in the manifest starts with a drive letter | The project and the server are on different drives, so `source: "local"` wrote an absolute path | It works on this machine only. Use `source: "github"` for a project others check out |
| The Package Manager cannot resolve the git URL | Unity runs Git to fetch a git URL package, and Git is not on `PATH` | Install Git, then restart Unity Hub and the editor so they see the new `PATH` |
| A git URL package does not update | Unity keeps the commit locked in `Packages/packages-lock.json` | See [install.md](install.md#updating) |

## Cold imports and strict commands

When a project has many source files, a strict `run_command` may spend several verification slices checking them before running the code. Keep `ensureFresh:true` enabled. For example, from a project-scoped CLI, run

```sh
node bin/cli.cjs --project "/path/to/project" call run_command '{"ensureFresh":true,"code":"return 5;"}' --job-wait 600000
```

For an attached run or replay, the CLI can pass a longer wait budget to an Editor that advertises `verificationBudgetMs`. The normal CLI wait is ten minutes. An explicit `verificationBudgetMs` takes precedence. The Editor reserves time for execution and transport, so the actual verification window can be shorter. With the default execution reserve it is at most four minutes. This leaves the command's `timeoutMs` unchanged. Use `--job-wait 0` to skip automatic extension and job following.

The Editor can resume a retained checkpoint within that one request. A final `FRESHNESS_CHECK_INCOMPLETE` with `invoked:false` means verification stopped before execution. Inspect the returned budget and checkpoint details. If a job ID is present, follow that job. If the result is unknown, check the invocation or project state before taking further action. Never resend a command just because the client stopped waiting.

## Waiting for a scene object

If a component has yet to spawn, put `tolerateMissing` alongside `condition` in `unity_wait_for`. Use seconds for the timeout.

```json
{
  "condition": {"findType":"UnityEngine.Light","member":"enabled","op":"equals","value":true},
  "tolerateMissing": true,
  "timeoutSeconds": 5
}
```

By default, a missing instance fails on the first observation. An invalid type or a throwing getter still fails immediately. The tool warns about `timeoutMs` and does not convert it.

## Input System reports a missing active control

On Unity 2022.3.62f2 with Input System 1.7.0, adding a keyboard and a mouse can trigger `Could not find active control after binding resolution` when a pointer action is already reading its second binding. This can happen when a development player starts its first virtual input session. The same assertion occurred in a standalone Input System test that used no MCP calls.

The original virtual input test and both binding orders passed with Input System 1.14.2 on that Editor. Test the package update in a copy of the project before adopting it. If the project must stay on 1.7.0, putting the physical mouse binding first also passed the standalone check. Check the game’s controls after changing binding order.

## Modal dialogs

A native modal dialog, most often *Scene(s) Have Been Modified*, blocks the editor's main thread. No main-thread tool can run until it is answered. `unity_manage_dialog` runs off the main thread and is the way out.

| Step | Call |
|---|---|
| Read the dialog | `unity_manage_dialog {action:"get"}` returns `title`, `message`, `buttons` with `index`, `label`, `role` and `isDefault`, `answerable`, `userActionRequired`, `securityPrompt` and `source` |
| Answer it | `{action:"answer", buttonIndex:N}`, or `button:"Don't Save"`, or `key:"default"` / `key:"cancel"` for what Return and Escape do |
| Let future prompts be answered | `{action:"set_policy", …}`, see [configuration.md](configuration.md#modal-dialog-policies) |

Rules:

- `answerable:false` or `userActionRequired:true` means only the user can clear the dialog. Tell them what it says and which button to press.
- `securityPrompt:true` marks Unity's package signature prompt. Whether to import an unsigned package is the user's decision. unity-mcp never answers it.
- Answer by `buttonIndex` or label, never by position. Unity's save prompt orders its buttons Save, Cancel, Don't Save.
- The Unity Bug Reporter window that opens after a crash blocks nothing. unity-mcp never submits or fills it in. `{action:"dismiss", dialogId}` closes it without sending, and only when the user asks.

### What a blocked call returns

| Situation | Answer | What to do |
|---|---|---|
| A new call arrives while a dialog is open | `EDITOR_BUSY`, `busyReason:"blocked_by_dialog"`, `retryable:true`, with the dialog attached | The call did not run. Answer the dialog, then send the call again |
| A call was already queued or running when the dialog opened | After about 15 seconds: `EDITOR_BUSY`, `retryable:false`, with a `jobId` | The call still runs once the dialog closes. Answer the dialog and wait with `unity_job {action:"wait", jobId}`. Do not send it again |
| A dialog opened and closed while a tool ran | The result carries `dialogsDuringExecution` | Read it. The tool's effect may be partial |

### Native dialog support per platform

| Platform | Detecting | Answering |
|---|---|---|
| Windows | On by default | On by default |
| macOS | On by default, through the Accessibility API. Dialogs that Unity draws itself are reported as `unity-modal`, as on Windows | Opt-in: set `UNITY_MCP_NATIVE_DIALOGS=1` in the editor's environment, for example `open -n -a Unity.app --env UNITY_MCP_NATIVE_DIALOGS=1 --args -projectPath <project>` |
| Linux, X11 | Off by default. `UNITY_MCP_NATIVE_DIALOGS=detect` turns it on and reports the window title only. The backend is experimental and has not been tested on real hardware | Opt-in with `UNITY_MCP_NATIVE_DIALOGS=1`, and by key only: `key:"default"` presses Return, `key:"cancel"` presses Escape. Escape is refused on save prompts and three-button dialogs |
| Linux, Wayland | Not supported | Not supported |

On macOS, detecting and answering need the Accessibility permission (System Settings › Privacy & Security › Accessibility) of the app that macOS holds responsible for the editor. That is Unity when the editor was started on its own, as `unity_open_project`, Finder and `open -n -a` start it. When another app started the Unity binary as its child, for example a terminal, it is that app. Without the permission, `unity_manage_dialog` reports the backend as unhealthy and names the app to allow. A grant takes effect without restarting the editor.

Where a dialog was found is reported in `source`:

| `source` | Meaning | Answerable |
|---|---|---|
| `win32` | Windows window scan | yes |
| `win32-host` | Windows scan by the server, available before the package has loaded | yes, when the dialog's text and buttons could be read completely |
| `macos-ax` | macOS Accessibility API | only with `UNITY_MCP_NATIVE_DIALOGS=1` |
| `x11` | Linux X11 | only with `UNITY_MCP_NATIVE_DIALOGS=1`, and only by `key` |
| `unity-modal` | A modal window that Unity draws itself, for example a Package Manager prompt | no. Ask the user to press its button |
| `editor-events` | Unity announced the dialog (Unity 6000.7 and newer, every platform) | no. Tell the user which button to press |

The variable must be set in the Unity Editor's own environment, see [configuration.md](configuration.md#editor-variables). The full reference for agents is [skills/unity-mcp/references/dialogs.md](../skills/unity-mcp/references/dialogs.md).

## Codex registration

| Symptom | Cause | What to do |
|---|---|---|
| Codex shows no unity-mcp tools although `.codex/config.toml` has the entry | Codex reads the project's `.codex/config.toml` only in a trusted project | Accept the trust prompt when you first run `codex` in the project |
| The server starts but serves the wrong project or none | Codex gives MCP servers a minimal environment, so variables of your shell do not reach the server | Put `UNITY_PROJECT_PATH` into the entry's `env` table. `unity_install_package` writes it there |
| The tools are missing in a running session | The session loaded its tools before the entry existed | Restart the Codex session |
| The server is registered in Claude Code only | The Claude Code plugin does not register the server with Codex | Register it for Codex as well |

Register and check from the command line:

```bash
codex mcp add unity-mcp -- node "/absolute/path/to/unity-mcp/bin/launch.cjs"
codex mcp get unity-mcp --json
```

To see whether the server itself can start in Codex's environment, run the [preflight](#preflight) from a Codex shell. If Node stops with `EPERM … lstat` before the preflight runs, see [Node stops before a launcher runs](#node-stops-before-a-launcher-runs). The config format is shown in [install.md](install.md#manual-mcp-config-per-host).

## When a client hides tools

MCP clients cache tool lists, cut long lists off and sometimes mark tools as disabled. The server still runs every tool. Four ways around the client's list:

| Way | Use |
|---|---|
| `unity_list_tools` | The live list of every tool the server can run, with a one-line summary per tool. `filter`, `tag` and `tools` narrow it; `tools:[…]` returns full descriptions, and `includeSchemas:true` adds the input schemas for the tools you select |
| `unity_call {tool, params}` | Invokes any tool by name, whether or not the client lists it |
| Resource `unity://server/tools` | The same catalog as an MCP resource, for clients that read resources |
| CLI | `node /absolute/path/to/unity-mcp/bin/cli.cjs list` and `call <tool> '<json>'`, outside MCP |

CLI examples:

```bash
node /absolute/path/to/unity-mcp/bin/cli.cjs editors
node /absolute/path/to/unity-mcp/bin/cli.cjs list --filter material
node /absolute/path/to/unity-mcp/bin/cli.cjs list --schemas --tools manage_build,run_command
node /absolute/path/to/unity-mcp/bin/cli.cjs --project /path/to/SpaceGame call run_command '{"code":"return Application.unityVersion;"}'
```

`call` takes its params in one of three forms: inline JSON as above, `@<file>` to read them from a file relative to the current folder (UTF-8, or UTF-16 with a byte-order mark), or `-` to read them from standard input. Nothing is sent when the params do not parse or when more arguments follow them. Typed at a terminal, `-` reads until a line that holds only Ctrl+Z (Windows: Ctrl+Z, then Enter) or until Ctrl+D at the start of a line (other systems).

Windows PowerShell 5.1 removes the double quotes inside an inline JSON argument, so `'{"code":"return 1;"}'` reaches the CLI as `{code:return 1;}`. Pass the params through a pipe or a file there:

```powershell
$OutputEncoding = [System.Text.UTF8Encoding]::new($false); [Console]::OutputEncoding = $OutputEncoding
@'
{"code":"return Application.unityVersion;"}
'@ | node C:\path\to\unity-mcp\bin\cli.cjs call run_command -
node C:\path\to\unity-mcp\bin\cli.cjs call run_command '@params.json'
```

- Keep the quotes around `'@params.json'`. In PowerShell a bare `@name` is splatting.
- The first line sets the encoding both ways for the rest of the session, without a byte-order mark. `$OutputEncoding` is what PowerShell pipes to programs: Windows PowerShell 5.1 pipes ASCII by default, so characters such as `ü` arrive as `?`, while a file avoids that. `[Console]::OutputEncoding` is how PowerShell reads what a program prints: Windows PowerShell 5.1 and PowerShell 7 both use the console's code page by default (often 437 or 850), so the CLI's UTF-8 `ü` arrives as two other characters, in a variable or in a pipe to another command. Setting only `$OutputEncoding` leaves that as it is. Where the console already uses UTF-8 (code page 65001), the second half changes nothing.
- Files written with `>`, `Out-File` or `Set-Content -Encoding UTF8` all work. In 5.1 the first two write UTF-16, which the CLI reads. Plain `Set-Content` writes the ANSI code page there, and the CLI refuses such a file when it holds non-ASCII characters.
- `\"` escapes and `--%` are not a workaround. Their result depends on the PowerShell version: in 5.1, `\"` escapes split a value with a space in it into two arguments, and PowerShell 7.3 and later pass the backslashes on.
- PowerShell 7.3 and later pass inline JSON intact.
- cmd.exe also drops the double quotes of inline JSON, and it passes single quotes on. There, use `call run_command @params.json` or `call run_command - < params.json`. The CLI also reads `'@params.json'` and `'-'` with their single quotes, as cmd.exe passes them.

Two settings hide tools on purpose:

- A [tool profile](configuration.md#tool-profiles) keeps tools out of the advertised list. The default `core` profile advertises only a golden-path set; `UNITY_MCP_PROFILE=full` advertises every tool. Hidden tools stay callable through `unity_call`. `unity_manage_tools {action:"status"}` shows what is hidden.
- The [denylist](configuration.md#tool-denylist) blocks tools. A blocked tool answers `TOOL_DISABLED`, also through `unity_call` and the CLI.

If only the editor tools are missing and the local tools are listed, the server is not connected to an editor. See [The editor does not connect](#the-editor-does-not-connect).
