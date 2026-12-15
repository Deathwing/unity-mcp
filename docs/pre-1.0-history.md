# Development history before 1.0.0

These entries use the early server version in each heading. The line below gives the Unity package version, called the plugin in older entries. Public releases use one version across the server, Unity package and unity-mcp-ui. See the [public changelog](../CHANGELOG.md) for version 1.0.0 onward.

## Private 2.22.0 — 2026-12-02

Unity package 0.22.0.

### Added
- Unity Editors accept eight MCP bridge connections by default. Set `maxClients` in `ProjectSettings/UnityMCP.json` for a project, `UNITY_MCP_MAX_CLIENTS` in the Editor environment, or `maxClients` on `unity_open_project` for one launch. `unity_get_status` reports the effective limit and its source.
- `verify_asset_dependencies` checks a moved asset against a bounded list of expected owners. It reports owners missing from Unity's import database separately from owners whose imported graph lacks the dependency.
- Development-player keyboard and gamepad presses accept `observeSubmit:true` to count clicks on the initially focused UI Toolkit button through the settle frames. The receipt identifies when the button could be observed and when it left the panel.

### Fixed
- On Windows, standalone profiling recognizes a directly connected local development player even when Unity omits it from the Profiler target list. It verifies the native connection against the Editor and player processes and checks the capture challenge on every frame.
- On Unity 6.6+, strict source checks use the loaded module and its matching symbols to verify timestamp findings after a Play reload. For source files omitted from the symbols, an Editor recompile can record a checksum tied to the exact compiled module. A strict command records freshness at invocation, and detached commands continue their checksum checkpoints across a reload before invoking the command once.
- When the Editor enters or exits Play, it reserves slots for connected MCP clients before publishing the transition. A capture worker whose socket drops before the domain reload can reclaim its slot through the same MCP server for 30 seconds after the listener reopens, even when all available slots are in use. Disconnected clients report their most recent connection attempt, handshake stage and retry state.
- The development-player bridge encodes its welcome message once per listener session, avoiding repeated encoding of the command catalog on each authenticated connection.
- The standalone Unity MCP CLI returns `EDITOR_CLIENT_LIMIT` immediately when the selected Editor rejects its initial handshake because all client slots are occupied.
- `manage_editor get_state` reads the sampled compilation and import state when reporting source freshness on a worker thread. Agents can check readiness during a script reload.
- Project-scoped readiness probes now report initial asset import when the Editor or its current log confirms it. Startup replies identify the selected project and process when known and give retry guidance. The read-only probe also has a bounded deadline when the Editor stops responding.

## Private 2.21.0 — 2026-11-24

Unity package 0.21.0.

### Added
- `find_asset_references` lists direct referrers from Unity's imported asset graph within a folder and reports when a search reaches a limit. Asset deletion previews label outgoing dependencies correctly.
- `unity_player_journey` saves and replays named UI and input steps on a selected development player, checks expected values and returns evidence from the first failed step.
- `analyze_profiler compare` compares two gameplay CPU captures by median and p95 frame time, per-marker self time and recorded settings. `unity_profile_player` can save its verified frame window as a comparison snapshot.
- `manage_sprite_sheet` slices textures into named Unity sprites, previews changes to existing references and creates sprite animation clips and an Animator Controller.
- `run_tests` accepts an `exactNames` list to rerun specific test cases across fixtures and assemblies in one job. It reports unmatched names before running any tests.
- `capture_multi_angle` accepts ordered azimuths and elevations for repeatable orbit grids. Its `isolated` option renders selected GameObject subtrees in a temporary preview scene using the same camera angles.
- On Windows, Unity MCP reports project-scoped Defender Firewall prompts during status and player calls. `unity_player_firewall` inspects the displayed profiles and program rules, and can answer an individual classic English or German alert with selected profiles or Cancel.
- `unity_profile_player` captures a bounded CPU frame window from a local Unity 6 development player. It pairs the selected process with its native Profiler connection, checks an identifying sample in each frame, and reports gameplay marker hits and optional allocation call stacks.
- Standalone development players can navigate with a session-owned virtual gamepad. Keyboard and gamepad navigation report the device, starting focus, first-frame focus and settled focus. `release_all` removes the session's devices.
- `run_tests {muteAudio:true}` scopes the Editor master mute to an owned test run and restores it after completion or cancellation. A raw `run_command` now prefers the public global `McpCommand.Run` entry and reports missing required arguments before executing user code.
- `manage_build build_status` exposes the latest native BuildReport with its GUID and outcome alongside the tool-owned build record. A successful native build can still fail a project's acceptance checks.
- `read_console {refreshAssets:false}` reads the current console without importing files. An explicit stylesheet-only `refresh_assets` imports the asset without requesting script compilation.
- `manage_editor {action:"observe_artifact_quiescence"}` reports both native artifact counters before and after a bounded quiet window. Callers can pin that observation for subsequent checkpoints.
- `unity_observe_editor_exit` watches the exact connected Editor during an independently approved shutdown. Its receipt records whether Unity announced quitting and whether the process actually exited. Status can identify the attached Editor's log and an observed child exit code.
- `unity_player_command` can return a private result file and digest. A host-configured directory, local access checks and an exclusive new filename protect the payload. `unity_list_players` reports the loaded server version and whether an explicit discovery directory was used.
- `run_command history` reports its retention limits and retained ID range. `export` returns one selected recorded entry. `find_scene_objects {countOnly:true}` returns a distinct match count without building a hierarchy tree.

### Diagnostic corrections
- Unity Editor client-capacity rejections appear in bridge diagnostics and explain the caller's reconnect failure without adding messages to a player build report.
- On Unity 6.6+, explicit Editor freshness checks also compare editable C# documents against the portable symbols of the loaded module. Replacing a script while retaining its timestamp can now trigger import before user code runs.
- Unity player commands that commit successfully and return an empty error string keep their success result. Explicit failures and populated error messages still report failure.
- Read-only host scans no longer invent a planned per-project registration and report the one existing unscoped Codex bridge as its own duplicate. Real duplicate entries remain reported; no host configuration is changed.
- Strong, known Editor work now reports a degraded handshake as informational; weak or unexplained stalls and modal dialogs retain warnings. Pure severity regressions cover all cases.
- Asset import and source refresh report registered/on-disk metadata GUID conflicts before attempting repair, including the other registered owner where applicable. They preserve both identities and give reference-aware recovery guidance; an isolated asset regression proves no import or metadata rewrite occurs.

### Fixed
- A canceled asynchronous `run_command` job stays nonterminal until its task finishes cleanup. Wait responses can show the job's current phase and the age of its last progress update.
- Compiled-source checksum checks can resume after a time limit. Their responses distinguish incomplete verification from a measured mismatch. Editor tool discovery similarly distinguishes an unavailable registry from a confirmed missing tool.
- Recorded command results preserve inexpensive outer verdict fields before bulky samples and stream the bounded full receipt to disk. An incomplete conversion identifies the lost data.
- Project settings edits save the selected settings file without saving unrelated dirty assets. Asset metadata diagnostics distinguish a live GUID conflict from a historical GUID left by a deleted asset.
- Standalone keyboard shortcuts validate their fields and report effective modifiers. Synthetic button receipts distinguish a target invocation from unrelated changes elsewhere in the panel.
- Detached tasks can keep an unfocused Editor ticking while they await updates. `get_auto_tick` reports measured update and Play-frame cadence and delay-call progress. Cancellation cleanup has its own bounded wake period.
- Explicit freshness checks cover new assembly definitions and assembly references. A dry-run compilation with `ensureFresh:true` reports pending compilation before resolving references. The scratch serializer warning now recognizes direct use of a command-local type.
- Windows compiler progress dialogs with recognized, current phase text are reported as work. Interactive dialogs keep their existing handling. A promoted synchronous command measures elapsed time from its original submission.
- Development players launched with an isolated private TEMP can be discovered through explicit `discoveryDirectories` on `unity_list_players` and `unity_player_command` (including the CLI). Each call scans only 1–8 named ordinary directories, never recurses, bounds entries/adverts/file sizes, and preserves PID/token handshake and stale-record checks. No credentials are exposed, copied to global TEMP, or given broader ACLs.
- Known Unity player builds, including project/run_command builds, publish an owned main-thread lifecycle scope through the existing background-safe busy channel. Earliest preprocess/latest postprocess and idle abort cleanup avoid false watchdog warnings in BuildReports without disabling modal detection or unexplained-stall diagnostics. Scope ownership handles duplicate/unrelated callbacks, same-label nesting and out-of-order cleanup; focused regressions cover these transitions.
- PlayerBridge command discovery uses Unity 6.6 CurrentAssemblies, matching the Editor registry and avoiding UAC0005/unloaded-assembly enumeration. Older Unity versions retain the existing AppDomain path. Added attributed-command discovery and assembly-snapshot regressions.

### Changed
- Unity MCP runtime availability follows managed diagnostic variants. Public bridge startup still requires the Editor or a native development player, including when a native release player contains instrumented or debug managed code.
- Verified all eight Windows player builds on Unity 6000.6.4f1 using the release's runtime source. Across the Release, Instrumented, Checked and Debug managed variants, each native development player authenticated and each native release player refused bridge startup. The source regression also checks admission before token creation, command discovery and listener binding.

### Upgrade notes and verification
Restart the updated server for discovery, job responses and exit watches. Update the Unity package for Editor tools. Rebuild development players for gamepad input, click receipts, runtime telemetry metadata and standalone Profiler pairing.

In a Windows development player, the standalone Profiler verified 24 consecutive gameplay frames, one requested marker hit per frame and 48 allocation samples. Unity resolved the fixture's allocation method in a captured stack. The Editor restored its Profiler settings after capture and preserved existing history when a separate capture was refused.

The full Node 22 suite, including the Windows firewall fixtures, passed 854 tests with three skips and zero failures. The Unity 6000.6.4f1 EditMode suite passed 1,954 tests with seven skips and zero failures. The firewall feature runs in the server and requires a server restart.

## Private 2.20.0 — 2026-11-04

Unity package 0.20.0 (unchanged).

Closes a report: inside Codex's restricted Windows sandbox, the unity-mcp CLI started through tsx exited 1 before doing anything.

### Fixed
- **Starting in a sandbox that refuses the user-account lookup.**
  - **Cause.** tsx 4.22 names its temp folder `tsx-<user>` from `os.userInfo()` the moment any of its modules loads (its CLI, its loader and its preflight alike). On Windows that is a user-account lookup. Codex's sandbox refuses it (`uv_os_get_passwd returned ENOMEM`), so every tsx start, the server's and the CLI's, died before unity-mcp code ran. `bin/launch.cjs` reported that as class 86 (temp-not-writable) with advice that could not help.
  - **Fallback in both launchers.** `bin/launch.cjs` and the new `bin/cli.cjs` probe `os.userInfo()` first. When it fails, they preload `bin/userinfo-fallback.cjs` into tsx's own processes only. That preload answers the lookup from `USERNAME` (`USER` elsewhere) only when Node's call throws, so tsx names its folder exactly as it would have.
    - The server and the CLI then start normally, and stderr gets one redacted note.
    - Without such a name, they stop with one classified line: `class=user-info-unavailable`, new exit code **89**, `transmitted=false`.
    - The preload never reaches processes the server or CLI start: both put the host's `NODE_OPTIONS` back first. When the lookup works, nothing is preloaded.
  - **`--preflight` adds a `user-info` check.** It reports only the error code and syscall. It is a warning when the launchers can fall back, and required (89) when they cannot.
  - **Checks that depend on the lookup.** When the lookup is refused, the temp-folder and pipe checks name tsx's folder with the fallback name, or are skipped as 89, instead of failing as 86 / `ENOTDIR`. Their hints leave out the `--import …loader.mjs` route, which makes the same lookup.
  - **Redaction.** Diagnostics never show the account name: tsx's folder appears as `%TEMP%\tsx-<user>` in `--preflight` output and classified lines. Before, `--preflight` printed it on every healthy run.

### Added
- **`bin/cli.cjs`, the launcher for the CLI** (`node <pkg>/bin/cli.cjs <args>`, also `npm run cli`).
  - It runs `src/cli.ts` through tsx with the same arguments, stdout, stderr and exit codes as direct tsx: 0 ok, 1 error, 3 retryable, and 130 after Ctrl+C.
  - It adds the userInfo fallback and the classified one-line failure when the CLI dies before it starts. A CLI command that fails normally is passed through, not classified.
  - It costs about 55 ms per call for the extra node process.
  - The install guide, SKILL.md and the Codex install note now use it. Direct `npx tsx …/src/cli.ts` still works outside sandboxes, but gets none of this.

### Verified
- **TypeScript.** `npm test` passes: 817 tests, 814 pass, 0 fail, 3 skipped. Typecheck is clean.
- **Simulated sandbox** (a preload that makes `os.userInfo` throw Node's real `uv_os_get_passwd ENOMEM` SystemError, through `NODE_OPTIONS`):
  - The server through `bin/launch.cjs` answers initialize, tools/list and `unity_get_status`, and its stdout is byte-identical to a healthy run.
  - CLI commands through `bin/cli.cjs` give byte-identical stdout and exit codes.
  - With no `USERNAME`/`USER`, both stop with the single 89 line.
  - The server's child processes get the host's `NODE_OPTIONS` back.
- **Healthy runs** are unchanged: same output, no note, startup within noise.
- **Not verified:** a real Codex sandbox and `--http` under the simulation.

## Private 2.19.0 — 2026-11-04

Unity package 0.20.0.

Closes these reports:
- typing into a UI Toolkit TextField in a development player changed nothing;
- each player call took about 0.6 s, and a turn needed two calls;
- device acknowledgements could not show which input the game's actions actually read.

### Fixed
- **`player_ui_key` types into UI Toolkit text fields.**
  - **Cause.**
    - Keys went to the outermost focused control, the TextField itself. Unity 6's text editor only listens on the inner text element, which a focused field hands its focus to.
    - Editing keys (Backspace, Delete, arrows, Home/End …) also lacked the function-key modifier, which Unity's key table requires.
    - `player_ui_click` pressed the field rather than its inner text element, so clicking a field that had stopped editing did not restart editing.
  - **Delivery.**
    - Every event of a key press now goes to the element holding the innermost focus, as a real keyboard's would. The typed character arrives as its own KeyDown, and editing keys carry the function-key flag.
    - A click lands on the inner text element.
    - New `typeText` (1–500 characters) types a string in one call. A trailing `\n` acts as Enter.
    - `focus:true` lets the panel finish its own focus step first, so a final Enter also ends editing on a freshly started player.
  - **Reports.**
    - A call that types or deletes in a field reports one of:
      - `applied`: the value changed;
      - `pending`: a delayed field's text changed, and its value waits for Enter;
      - `dispatched_unchanged`: with a hint (read-only, not being edited, full, text that does not parse);
      - `not_delivered`: a hint says so when the field is disabled.
    - The answer also carries `textField {valueBefore, valueAfter, changed, typedAll, editorFocusedAtSend/After, selection…}`, `sentTo` and `focusedLeaf`.
    - `observed.editingChanged` marks a click or Enter that starts or ends editing.
- **Player calls take about 15 ms instead of 0.6 s, and a turn is one call.**
  - **Cause.** When several discovery records matched (other agents' players, stale files), every call handshook all of them. A record that kept failing made the server start PowerShell for process start times on every call: about 0.6 s per call and 1.2 s per `key_up` + `key_down` turn.
  - **Stale verdicts are remembered.**
    - A record found stale is remembered for 60 s, or until its file changes, so only the first call pays.
    - Measured with five records: p50 588 ms → 15.6 ms.
    - A frozen copy left behind after stale ones are skipped fails within the 5 s handshake bound.
    - `unity_list_players` still verifies every record.
  - **`timing` on every player answer:**
    - `timing.server`: scanMs, verifyMs, processLookupMs, connectMs, handshakeMs, roundtripMs, transportMs, totalMs;
    - `timing.player`: queuedMs, runMs, serializeMs, startFrame, endFrame, frames, settleFrames, startRealtime.

    Failed calls carry what was measured up to the failure.
  - **`player_input` action `keys_set`.**
    - It replaces the virtual keyboard's held keys in one Input System state event, in one frame; `keys:[]` releases them.
    - `steps` (1–32) runs a finite sequence of held sets. Each step reports its frame, ackFrame, readback and heldFrames / heldMs.
    - Live, a swap went from A to D between two consecutive frames. `key_up` + `key_down` through 2.18.0 left 52 frames with neither key held.
  - **One call at a time per device (fail closed).**
    - A call that would change a device another call is holding or sequencing gets `INPUT_BUSY` and queues nothing. It is retryable, and `running` names the running call, its phase and its remaining time.
    - `status`, `player_input_actions` and calls on the other device run alongside. `release_all` interrupts: the running call answers `INPUT_RELEASED` with the step it reached.
    - Timed holds (`key_press`, `keys_set` steps, `mouse_click`, `mouse_drag`) read their device back every frame. They stop with `INPUT_OVERRIDDEN` (`overridden {device, frame, expected, readback, cause}`) when something else changes the held input, removes the device, or makes the game's bindings re-resolve.
    - Game code removing the held device reports `cause:"deviceRemoved"`. A later release aimed at a removed device answers ok with nothing queued, because its input went with the device.
    - `heldFrames` / `heldMs` count the frames the device actually held the input, matching a per-frame game journal, also when `release_all`, a takeover or a re-resolve stops the hold.
  - **Both virtual devices are added together** when a session starts, before anything is pressed.
    - Adding one mid-hold made the game's actions re-resolve their bindings: a held Click then read released with no release edge, and a held Move read (0,0) for a frame.
    - `.current` stays on the game's own devices until a virtual device sends input.
    - A call that would have to re-add a removed device while input is held fails with `INPUT_HELD`.
- **What the game's actions read.**
  - **New read-only `player_input_actions`.** The caller names actions (`Map/Action`, asset, or id), and for each it reports:
    - identity, enabled, phase, type, expectedControlType and the typed value;
    - `isPressed` / `wasPressedThisFrame` / `wasReleasedThisFrame` / `wasPerformedThisFrame`;
    - `activeControl` and its device, with unity-mcp's virtual devices marked;
    - `conflictResolution` when a Value action is bound to several pointers.

    It changes no binding, device or action.
  - **More reads.**
    - `observeFrames` (up to 120) samples the actions every frame.
    - A fresh UI Toolkit pick and uGUI raycast are reported beside the cached pointer-over state.
    - Raw `devices` are a separate block.
    - Actions, devices and projections are read together late in the frame, after the game's Update.
  - **Errors:** `ACTION_NOT_FOUND`, `AMBIGUOUS_ACTION`, `PROJECTION_NOT_REGISTERED`.
  - **Game projections.** A game can register read-only projections of its own fields (`UnityMCP.Runtime.PlayerDiagnostics.Register("capture", () => new { eligible, heldTimer })`). They are returned only when named, bounded in size, and an exception is reported per projection.
  - **`exclusive:true` now really hands pointer actions to the virtual pointer.**
    - Physical pointers are hard-reset, position included, before they are disabled; active touches end Canceled.
    - Before, a disabled mouse kept its last position and kept driving `<Pointer>/position` Value actions while `player_input` reported the virtual mouse in charge. This is the likely cause of the reported neutral input.
    - On the frame exclusive starts, pointer actions read (0,0).
    - Starting exclusive while a virtual mouse button is held is refused with `INPUT_HELD`.
  - **Docs.** The docs recommend `PassThrough` for pointer-position actions that several devices drive.

### Changed
- **Text-field keystrokes report differently.** A character, Backspace or Delete sent into a text field reports `applied` / `dispatched_unchanged` instead of `observed`. KeyUp events carry no character.
- **Overlapping `player_input` calls on one device are refused** with `INPUT_BUSY`. They used to silently overwrite each other's held keys.
- **A keyboard-only session also adds the virtual mouse.** A game whose `PlayerInput` component pairs devices by control scheme can pair it, so its pointer actions read the virtual pointer until a mouse call moves it; `exclusive:true` avoids this. Games without `PlayerInput` are unaffected.
- **Player answers carry a compact `timing` object.**
- **Older development builds** answer `PLAYER_FEATURE_MISSING` for `player_input_actions` and `keys_set`, and get a warning when they ignore `typeText`.

### Verified
- **TypeScript.** `npm test` passes: 788 tests, 785 pass, 0 fail, 3 skipped. Typecheck is clean.
- **EditMode on 6000.6.4f1 with Input System 1.20.0.** 1865 tests, 1828 passed, 36 skipped, and 1 failed, `EditorWindowCaptureTests.ListAndCapture_TestWindow`, which needs a graphics device. The new tests are UitkTextInputTests, PlayerInputHoldTests and PlayerActionDiagnosticsTests.
- **Live, in a development player** (a scratch game with a search TextField, Move/Point/Click actions, a per-frame journal and a projection), driven over MCP through `bin/launch.cjs`:
  - Typing by name and after a click lands; a read-only field never reports success; typing that ends in a newline ends editing on fresh players.
  - With five discovery records, `player_input status` takes 15.6 ms p50 (588 ms through 2.18.0).
  - `keys_set` swaps keys between two consecutive frames.
  - Overlapping calls are refused, and every reported hold equals the journal frame for frame.
  - A click held across the session's first key call stays pressed.
  - With `exclusive:true`, `Point` follows the virtual pointer.
  - Same-frame samples agree with the journal 90/90.
- **Not verified:** IME and non-US keyboard layouts, a real `PlayerInput` component switching control schemes, and touch input.

## Private 2.18.0 — 2026-11-03

Unity package 0.19.0.

Closes these reports:
- a `run_command` result cut at 1000 entries looked complete;
- editor calls followed a deleted test project;
- job answers lacked one authoritative "finished" flag;
- a server started inside Codex's Windows sandbox died before its first response without saying why.

### Fixed
- **A cut `run_command` result is never presented as complete.**
  - **Cause.** The cut was marked, but in ways that were easy to miss:
    - the marker was one more array element;
    - the report came after the data, at line 1013 of 1028 over MCP;
    - it had no counts;
    - the 1000-entry cap applied even to an 80 KB list of 1852 paths.
  - **Report first.** The report now comes before `result`: `resultTruncated`, a `resultNote` sentence ("PARTIAL result: $.deps: 1000 of 1852 entries kept … the complete result is in resultPath") and `resultTruncations` entries with `kept`, `originalCount` and `omitted`.
    - Markers in the data carry the same counts; in a dictionary they are `$kept` / `$originalCount` / `$omitted`.
    - Cut strings carry `originalLength` / `keptLength`.
    - `originalCount` is the real size, even when the conversion itself also cut the collection.
  - **Inline caps.** Inline `result` keeps 10 000 entries per flat list of strings (lists of numbers or bools and other collections keep 1000), within the ~200 KB budget. A typical dependency list now arrives whole.
  - **`resultPath`.** A recorded run whose inline copy was cut writes the complete conversion to `resultPath`.
    - The file is now `{complete, resultTruncations?, result}`.
    - `resultPathComplete:false` marks a file that is not complete either: conversion caps (depth 32, 100 000 entries per collection, 500 000 values, 32 MB) or an enumeration that threw.
    - Otherwise `resultPathUnavailable` says why there is none (`record:false`, or the write failed).
    - The newest 20 files are kept.
  - **Throwing enumerations.** A sequence or dictionary that throws part-way ends in `{"$truncated":"error", kept}`. It counts exactly and gets a PARTIAL `resultNote` naming the exception.
  - **`unity_job` and history.** `unity_job` `status` / `wait` answers about a cut run repeat `resultTruncated`, `resultNote`, `resultPath` and the `resultPath*` flags at the top of the job envelope. History entries record `resultTruncated`, `resultNote` and `resultPath` ahead of `resultPreview`.
  - **`record:false` wording.** It now states only what is true. It writes no `resultPath` file and no history entry. A detached run (or a call promoted to a job by `EDITOR_BUSY`) still keeps its params in `Temp/UnityMCP/job-<id>.json` until the job ends, and its response after that.
- **Editor calls follow the calling task's project, and a deleted project is refused, not replaced.**
  - **Cause.** `bin/launch.cjs` started the server in its own package folder. A Codex server, which gets no MCP roots, therefore never saw the chat's project and bound to the first editor it reached; in the report that was a test project, deleted afterwards.
  - **The host's folder reaches the server.**
    - The launcher hands it over (stdio only). The server reads it only when the launcher started it, removes it from its environment so child processes never inherit it, and then runs in that folder, so relative paths resolve there as with the old `npx` entry.
    - A server started inside a Unity project, or any folder under it, binds to that project (`projectScope.source:"cwd"`), also when another editor is live.
  - **A binding whose folder is gone is released.**
    - The cwd's or workspace root's project replaces it, if there is one.
    - If there is none, every Unity call fails unsent with `PROJECT_SCOPE_RELEASED` (`transmitted:false`, with `released` and `candidates`). No editor is dialled, adopted or woken.
    - This lasts until the folder comes back (cwd and root bindings), a cwd or root project binds, or `UNITY_PROJECT_PATH` is set. `unity_get_status` reads "Held: … uses NO editor" (`scopeHeld`), and `pipeline:*` calls resolve no project meanwhile.
    - Only a missing folder (ENOENT/ENOTDIR) releases a binding. A folder that cannot be read keeps it and is reported as `projectScopeProblem`.
    - A cwd binding that a workspace root stood in for comes back when its folder does. `scopeReleased` is cleared once the binding is back on the released project.
  - **`routedTo {project, port, pid}`** names the editor a call went to.
    - It comes first in success answers, and after the error fields in error envelopes.
    - It is on every Unity tool, `unity_call` and `unity_job` answer, including errors.
    - A call cut off by a connection loss names the editor it ran in.
    - `pipeline:*` answers carry `pipeline.project`.
    - Bare array results (e.g. `get_open_scenes`) carry none.
  - **Path spellings.**
    - Junction, subst and 8.3 spellings of a project now match its editor everywhere. That covers routing, `unity_get_status`, `unity_doctor`, `unity_job` (no false `JOB_PROJECT_MISMATCH`), presence checks, log selection and roots handling.
    - `projectScope.project` shows an explicit `UNITY_PROJECT_PATH` as an absolute long path for a local editor; a relative path is read against the host's folder.
- **Job answers carry one authoritative `terminal` flag and the next call.**
  - **States.** Every answer that carries a `jobId` and describes the job has a `state`:
    - while the work may still run: `queued`, `running`, `reloading` or host-side `unreachable`;
    - once it never changes again: `completed`, `failed`, `canceled`, `interrupted` or host-side `unknown`.
  - **Where.** This covers `unity_job` `status` / `wait` / `list` / `cancel`, detach acknowledgements, `EDITOR_BUSY` (`jobState`), the run_command `TIMEOUT` continuation, `JOB_NOT_FOUND` (`unknown`, `terminal:true`) and the host's fallback answers.
  - **`terminal` and `next`.** `terminal` is authoritative: an unrecognised state word counts as unfinished. While it is false, `next: {tool:"unity_job", action:"wait", jobId}` names the call to make. The enum is in the `unity_job` description and SKILL.md, and a test keeps the C# and TS lists equal.
  - **Answers that need a scope fix.** These are `PROJECT_SCOPE_RELEASED`, ambiguous editors and a refused editor. Their `unreachable` answers carry `actionRequired:true` and the fix in `hint`. `wait` returns them after about 5 s with `waitStopped:"action_required"`; job queries no longer sit out a reconnect.
  - `TIMEOUT`, `EDITOR_BUSY` and detach texts point at `unity_job wait`.
- **A failed start says why.**
  - **`node bin/launch.cjs --preflight`** checks every start requirement and prints JSON, exit 0 when all pass. The requirements are the Node.js version, a readable package, the dependencies, the esbuild binary, a writable `%TEMP%/tsx-<user>`, tsx's named pipe and its second node process.
  - **Classified failures.** A server started through the launcher that dies before its first JSON-RPC response ends with one bounded, redacted stderr line: `[unity-mcp] startup failed before RPC: class=… code=… exit=8x transmitted=false`. The per-class exit codes are:

    | Exit | Class |
    |---|---|
    | 80 | server-crash |
    | 81 | node-too-old |
    | 82 | dependencies-missing |
    | 83 | package-unreadable |
    | 84 | esbuild-missing |
    | 85 | esbuild-spawn-denied |
    | 86 | temp-not-writable |
    | 87 | ipc-pipe-denied |
    | 88 | node-spawn-denied |

    stdout stays pure JSON-RPC.
  - **Signals.** SIGHUP, SIGINT and SIGTERM stops (129/130/143) pass through unclassified. Other signal exits are classified as `server-crash` with `code=SIG<name>`.
  - **Hints.** Each class has its own hint. The no-tsx-CLI start uses a `file:///` loader URL, which Windows needs. Busy or forbidden `--http` ports get their own hint.
  - **Limit.** A client that starts `tsx src/server.ts` directly gets the classified line only for failures after the server has loaded. Failures inside tsx still exit 1 there.

### Changed
- **Host configs start the launcher.**
  - `unity_install_package` and the host setup write `node <root>/bin/launch.cjs` (with `UNITY_PROJECT_PATH` and the host's `type`) instead of `npx --prefix <root> tsx <root>/src/server.ts`, for every host. Installed hosts get the classified startup line and the host-folder hand-over, like the Claude plugin and Codex already did.
  - Old entries still count as this install's. `unity_doctor` names them (`…:launcher` info), and a re-install upgrades them in place, keeping user keys.
  - An install without dev dependencies runs `npm install --include=dev` once on first start, where `npx` used to fetch tsx.
  - The install guide's examples use the launcher.
- **A stdio server exits when its client closes stdin.** Requests read before the end are answered or canceled first, waiting at most 60 s. Servers whose client went away used to keep retrying the editor indefinitely. HTTP mode is unchanged.
- **The compile nudge never touches another project's editor.**
  - A server that cannot connect wakes (WM_NULL) and recompiles only its own project's editor. That is an editor whose command line names the project (junction-safe), the editor it was connected to, or its project's port-file editor.
  - It no longer wakes every open editor when none matches. It never nudges while held, never sends a Unity CLI recompile without `--project-path`, and an unbound server wakes only a sole running editor.
  - Before, an unrelated scratch server woke the user's SpaceGame editor and asked it to recompile.
- **Faster, consistent answers for an editor-less bound project.** A workspace root that arrives while the first connection is in flight answers like a cwd binding (`EDITOR_NOT_RUNNING`, or `AMBIGUOUS_EDITOR` when no process check can tell) instead of waiting out the 20 s grace.
- **`run_command` answers changed shape.**
  - Answers put the truncation report (and `routedTo`) before `result`, and the `resultPath` file gained the `{complete, …, result}` wrapper.
  - Helpers that read the file's top level as the result, or that count elements to learn a size, need updating.

### Verified
- **TypeScript.** `npm test` passes: 779 tests, 776 pass, 0 fail, 3 skipped. Typecheck is clean.
- **EditMode on 6000.6.4f1.** RunCommandTruncationTests 18/18 and RunCommandResultTests 12/12. Full suite: 1742 tests, 1701 passed, 40 skipped, and 1 failed, `EditorWindowCaptureTests.ListAndCapture_TestWindow`, which needs a graphics device.
- **Live, through the bridge in a scratch editor with another project's editor running:**
  - 1852 paths arrive whole.
  - 15 000 strings report 10 000 of 15 000 before `result`, with the complete file at `resultPath`.
  - A detached job reads queued/running (`terminal:false`, `next`), then completed (`terminal:true`).
  - A renamed-away binding answers `PROJECT_SCOPE_RELEASED` in 2–8 ms with nothing sent, and recovers when the folder returns.
  - A junction-bound server reports no false mismatch.
  - A host config written by `unity_install_package` starts as written and reaches the editor; an old `npx` entry is upgraded in place with user keys kept.
  - `--preflight` passes. A missing esbuild exits 84, and a TEMP under a file exits 86, each with the classified line.
  - Closing stdin ends the launcher in about 40 ms.
  - Dry runs of the wake script never target another project's editor.
- **Not verified:**
  - inside a real Codex Windows sandbox;
  - a real WM_NULL wake or Unity CLI recompile (spies and dry runs only).

## Private 2.17.0 — 2026-11-03

Unity package 0.18.0.

Closes a report: a player build inherited the Dedicated Server subtarget and spent 196 s preprocessing before failing on a missing module.

### Added
- **`manage_build` takes a `subtarget`** (`"player"` or `"server"`, standalone targets only; `INVALID_ARGS` elsewhere). Without it a standalone build is a player build: it no longer inherits the editor's `standaloneBuildSubtarget` or an active Dedicated Server Build Profile, which is how a Linux server build left SpaceGame's next Windows build set to Server. The subtarget is passed per build, and the editor setting, which Unity's `BuildPlayer` changes, is put back afterwards, also after a domain reload.
- **Missing modules are refused before any build step.** A missing platform module answers `BUILD_TARGET_UNSUPPORTED`, a missing subtarget (or its scripting backend) `BUILD_SUBTARGET_UNSUPPORTED`, with `rejectedBeforeBuild`, `missingModule` (the Unity Hub module to install), `moduleId` and `installedSubtargets`. It applies to sync, async, `detach:true` and `dryRun` calls; the reported case now answers in about 2 s. Installed support is read from the platform's player variations, because Unity's public `IsBuildTargetSupported` reports Linux as supported when only its server variations are installed. A Dedicated Server build is judged by its own scripting-backend setting (`NamedBuildTarget.Server`), not the player's.
- **The effective subtarget is reported** in build answers, the compact summary, `build_status`, `build_report` and detached job progress and results: `subtarget`, `subtargetSource` (explicit or default), `reportedSubtarget` from the build report (`subtargetMismatch` when it differs), and `editorSubtarget` / `activeBuildProfile` / `subtargetNote` / `editorSubtargetRestored` when the editor setting differed. `get_settings` adds `standaloneBuildSubtarget` and `installedStandaloneSubtargets`.

### Changed
- A missing platform module used to answer `INVALID_ARGS` (`notInstalled`); it is now `BUILD_TARGET_UNSUPPORTED` on its own, and still `INVALID_ARGS` when other argument problems come with it. Helpers that matched the old code need updating.
- Unchanged Unity behaviour, for the record: `BuildPlayer` for a target that is not the active one leaves that target active afterwards.

### Verified
- Live through the bridge on 6000.6.4f1 with the editor set to Server (Windows player modules only, Linux server modules only installed): a Windows build without `subtarget` built a player and left the setting at Server; Windows `server` and Linux `player` were refused before any build step; a Linux `server` build succeeded; detached jobs reported the subtarget and the refusal.
- EditMode on 6000.6.4f1: BuildToolsTests 75/75; full suite 1721 tests, 1680 passed, 40 skipped, 1 failed (`EditorWindowCaptureTests.ListAndCapture_TestWindow`, which needs a graphics device and passes 20/20 outside `-nographics`).

## Private 2.16.2 — 2026-10-29

Unity package 0.17.0 (unchanged), unity-mcp-ui 0.1.1.

Closes a report: a live server could report or adopt a test suite's fake editor as a ready Unity editor.

### Fixed
- **A server no longer adopts a synthetic editor.** unity-mcp's own tests wrote realistic `unity-mcp.<hash>.port` files into the real temp folder and ran fake editors on random ports that answer `{ok:true, attempts:N}`. A server without a project scope accepted such a file because it was fresh, bound to it as `first-editor`, reported it as connected and ready, and stayed bound to its temp project after the fake was gone.
  - **Discovery:** a port file counts only when it is JSON naming the `pid` of a live process. Real editors have written their pid since plugin 0.3.0; files without one are ignored (no more freshness fallback), and the pre-0.3.0 bare-port format is no longer read. Files of dead editors are still deleted.
  - **Handshake identity:** an editor whose welcome names another project than the port file it was found through, or than the server's scope (explicit scopes included), is refused and skipped for 60 s. Paths compare through realpath, so junctions and subst drives still match. A welcome without a project still connects.
  - **Tests are isolated:** every test file imports a helper that points the process's temp folder (TEMP/TMP/TMPDIR) at a private folder before anything reads it, so no run, however it is launched, writes port files where live servers look. A guard test fails if a test file skips the helper or a test's port file reaches the real temp folder.
  - **`unity_get_status {projectPath}` for another project** now reports that project's own port file and editor in `status` and `requestedProject`; the editor this server is bound to moves under `boundProject` (with `projectMismatch` kept), so it is never presented as the requested project's.
  - A refused editor's port file is never reported as this server's editor by `unity_get_status` or `unity_doctor`; when every live file is refused, the status says so instead of "should connect within seconds".
- **unity-mcp-ui** reads only port files that name an editor pid, like the server.

### Added
- **`connectedEditor`** in `unity_get_status`: `{project, port, pid, pluginVersion, unityVersion, scopeSource, discoveredVia, projectConfirmedByWelcome}` for the editor every call goes to. `refusedEditor {reason, at, port, pid}`, `livePortFiles[].refused` and `requestedProject.editor.refused` mark an editor refused at its welcome. The "Connected" log line names the project and pid.
- `cli.ts editors` reports the selected editor's `pid` and how many port files were ignored for lacking one (`ignoredWithoutPid`).

## Private 2.16.1 — 2026-10-29

Unity package 0.17.0 (unchanged).

### Security
- `@modelcontextprotocol/sdk` 1.29.0 → 1.32.2 and `zod` → 4.6.7. The floors now start at the patched versions (`^1.32.0`, `^4.6.6`).
- `@hono/node-server` → 2.1.5 (override floor `^2.1.3`) and `hono` → 4.13.14, plus lockfile refreshes of `body-parser` 2.4.0, `proxy-addr` 2.0.8, `fast-uri` 3.1.9, `ip-address` 10.7.5 and `qs` 6.17.1.

### Fixed
- **unity-mcp: Windows paths from the Unity Bug Reporter and from editor process listings parse the same on every host.** The crash folder behind a bug reporter and an editor's `-projectPath` were read with the host's path rules, so on Linux and macOS a Windows-style path lost its crash folder and project (three tests failed on Linux CI).
- **unity-mcp: a call is never re-sent after its absolute deadline.** When the process was too busy to run a call's deadline timer before the editor's reconnect was handled, the bridge put the call back on the wire once more; it now settles it with the deadline error at the reconnect instead.
- **unity-mcp tests no longer fail or hang intermittently.** The fake editors now handle socket resets, which caused a rare `read ECONNRESET` failure when a test's teardown landed mid-handshake. Teardown waits at most 5 s and names a connection that stays open. `npm test` gives each test 120 s, and a heartbeat timing test uses wider windows so it holds under load.

## Private 2.16.0 — 2026-10-28

Unity package 0.17.0 (unchanged), unity-mcp-ui 0.1.0.

Claude Code mods (GA in Claude Code 2.1.287): a new mod for unity-mcp.

### Added
- **`unity-mcp-ui`, a Claude Code mod for Unity editor state** (`claude-ui`, 0.1.0). Set up with `npm run setup:claude-ui` (`--uninstall`, `--dry-run`), which adds it to `CLAUDE_CODE_PLUGIN_DIRS`, or install `unity-mcp-ui@unity-mcp` from the marketplace.
  - **Row above the prompt** while the bound editor is compiling or reloading (after 5 s), playing, blocked by a dialog, has compile errors, runs a detached job, has a stale port file, has exited, or is ambiguous. VS Code gets it as a status line.
  - **`/unity-pane`:** every running editor, which one the session follows and why, detached jobs (id, tool, state, elapsed; never results) and recent state changes.
  - **Toasts** for a dialog only the user can answer, compile failures, the editor exiting and a detached job finishing.
  - **A one-line `[unity-mcp-ui] editor state …` hint beside user prompts.** SKILL golden rule 1 accepts it as that prompt's state check when fresh; it says `play mode unknown` / `unknown` when the port file cannot tell.
  - **Asks before Edit/Write/MultiEdit on Unity YAML** (`.unity`, `.prefab`, `.asset`, …) while that project's editor is open (golden rule 6).
  - Reads port files and job files only, with no tool calls, and drops the bridge token as soon as a port file is parsed. It comes back after `/clear`, `/resume` and `/branch`, ignores port files left by a crashed editor, and sees an editor back from a long domain reload within one poll.
- **`unity_job {action:"wait", jobId, timeoutMs}`** blocks until a detached job is terminal or `timeoutMs` passes (default 50 s, under the 60 s tool timeout of Codex and MCP SDK clients; 1 s–10 min) and returns the last status plus `waitedMs` and `waitTimedOut`; call it again while `waitTimedOut:true`. It rides out a domain reload, ends on an editor that exited, sends progress (at most every 5 s) when the client asks, and canceling the wait never cancels the job. The "still running" hints, job notes and skill references now point at `wait` instead of polling `status`.

### Changed
- **Esc cancels the Unity call.** A client cancel (MCP `notifications/cancelled`: Esc in Claude Code, and a client-side tool timeout too) now cancels the Unity call it was waiting on, like `unity_cancel`: a queued call is dropped, a running one gets a cooperative cancel, and it is never re-sent after a domain reload (with the socket down, or dying under the cancel's own write, the cancel goes out on reconnect). A detached job keeps running once its jobId came back; `unity_job cancel` stops it. Closing an MCP session cancels its in-flight calls the same way. `unity_asset_transaction` and `unity_preview_asset` finish anyway so they can roll back and clean up. For work that may outlast the client's tool timeout, use `detach:true` and `unity_job wait`.

## Private 2.15.0 — 2026-10-28

Unity package 0.17.0.

A tool-driven way out of Safe Mode, uGUI scrolling in development players, an automatic repair for scripts Unity leaves out of compilation, and cancels that hold across a domain reload for plain awaited calls.

### Added
- **A tool-driven way out of Safe Mode (Windows).**
  - **`unity_open_project {projectPath, refresh:true}`:** after the agent fixes the script errors, the stuck editor becomes the foreground window for a moment so Unity recompiles, and then the foreground is given back. The answer is `plugin_loaded`, or `still_in_safe_mode` with the new errors.
  - **Editor already in front:** this is the usual case right after the editor starts and the prompt is answered. The desktop takes the foreground for about half a second, then the editor takes it back and keeps it (`technique:"bounced"`). Only the desktop is ever used, never another app's window. If the user picks a window meanwhile, it keeps the foreground.
  - **`restart:true`** closes the editor and reopens the project with the editor's own launch flags. It never forces: a save prompt is cancelled and reported, and an editor that does not exit is not killed. `waitMs` covers the whole call.
  - **Ownership:** without asking, both calls work only on an editor unity-mcp launched (a launch ledger proves it by pid and process start time). The user's own editor needs `confirm:true` every time, and it stays theirs after a restart.
  - **Only stuck editors:** both act only on an editor stuck right now (in Safe Mode, or compile errors with no plugin loaded, and no dialog open). A healthy editor that is reloading is left alone.
  - **Status:** in Safe Mode, `unity_get_status` shows `safeMode.launchedByUnityMcp` and `safeMode.next`. On macOS / Linux it advises the user's click on Exit Safe Mode.
- **`player_ui_scroll` scrolls uGUI ScrollRects too**, under any EventSystem input module, StandaloneInputModule included.
  - **New target:** `gameObject` (a hierarchy path such as /Canvas/Settings/Scroll View, a trailing part or a name, plus `index`). A row inside a list, or a panel holding one ScrollRect, resolves to that ScrollRect.
  - **Delivery:** uGUI gets `PointerEventData.scrollDelta` through ExecuteEvents to the IScrollHandler, exactly as a real wheel arrives through the input module. Positions are never assigned.
  - **Routing:** at x/y, the EventSystem's topmost raycast hit decides between UI Toolkit (WheelEvent) and uGUI. A wheel never goes both ways.
  - **Results** add `route` / `routeReason`. uGUI results report `receiver`, `scrollRect`, `normalizedPosition` / `contentPosition` before and after, `scrolled`, `atLimit` and `overscroll`. `NO_EVENT_SYSTEM` is returned for a uGUI target without an EventSystem.
  - **UI Toolkit hint:** a `gameObject` that is a UIDocument says so and names the UI Toolkit targets to use (`element` / `name` / `text`, or x/y).
  - **Package:** UnityMCP.Runtime gains an optional UnityEngine.UI reference (versionDefine `com.unity.ugui` → `UNITY_MCP_HAS_UGUI`), so projects without uGUI still compile. `player_info` features gain `ugui`.

### Changed
- **Scripts that Unity imports but leaves out of compilation are repaired automatically.** Cause, reproduced on 6000.6.4f1: a new .cs imported while the domain reloads (AssetDatabase.ImportAsset inside `AssemblyReloadEvents.beforeAssemblyReload`) is never added to Unity's compile list, and no later import, refresh or clean compile adds it.
  - **The repair:** `refresh_assets`, `manage_asset import` of the .cs and the `ensureFresh` guard re-register such a script by moving it to a temporary name and straight back, at most 10 per call. GUID and content are unchanged. Each repair is reported in `freshness.repaired` / `script.repair`. `repairOmitted:false` only reports.
  - **If the move back fails** (an AssetModificationProcessor vetoes it, for example), the result says so, also after the domain reload: `leftAt` names the temporary file, and the note gives the exact `manage_asset` move that restores it.
  - **Detection:** `sourceFresh` now flags a .cs that Unity registered without importing it as a script. `manage_asset import` of a .cs says why a script is not compiled.
- **A UI Toolkit selector target covered by a uGUI canvas** (the EventSystem's topmost hit there) is refused with `ELEMENT_BLOCKED` and `blockedByUgui` unless `force` is set.

### Fixed
- **A cancel outlives a domain reload for plain awaited calls too.** When `unity_cancel` or `unity_job cancel` reaches a running call (an `execute_menu_item` wait, for example) and a reload cuts it off before it stops, the bridge's re-send is no longer resumed or run.
  - It answers canceled with `canceledAcrossDomainReload:true`, plus `operationAlreadyInvoked:true` when a mutating tool had started.
  - A queued call whose "canceled" answer was lost with the socket is never run either.
  - A repeated cancel of a call already dropped from the queue answers canceled.
- **Cancel details:**
  - A re-sent call canceled while queued after a reload answers `CANCELED` with `operationAlreadyInvoked:true` when the earlier send had already started it.
  - `manage_editor refresh_assets` honours `unity_cancel` before its imports and before any repair move, and a cancel answered after a reload still lists any script a failed move-back left behind.
  - The note in `unity_cancel`'s in-flight list matches its description: queued calls are dropped, and executing calls get a cooperative cancel that holds across a reload.
- **Safe Mode detection:**
  - Safe Mode was missed whenever another project's editor was open.
  - Status reported Safe Mode after the editor had left it (during a domain reload, or after "Ignore"), also with Unity's extended logging (`-timestamps` / `UNITY_EXT_LOGGING`).
  - `unity_doctor` checks the bound project even while another project's editor has a port file.
- **`player_ui_scroll` docs:** one wheel tick is the input module's scroll delta per tick (1 under StandaloneInputModule, 6 by default under InputSystemUIInputModule) × `scrollSensitivity`. uGUI targets need a player built with this package (`player_info` `features.ugui`).

### Validation
- **Live checks** on a test project in 6000.6.4f1:
  - Safe Mode exit by `refresh:true` with the editor in front (bounced through the desktop for about 0.6 s, `plugin_loaded`, the editor kept the front).
  - The same with another window in front (the editor in front for about 0.6 s, `plugin_loaded`, foreground handed back).
  - `refresh:true` on a healthy editor refuses at once and leaves the foreground alone.
  - `restart:true` closes cleanly and relaunches.
  - The omission reproduced (`ImportAsset` inside `beforeAssemblyReload`) and repaired by `refresh_assets`.
  - A uGUI ScrollRect and a UI Toolkit ScrollView scrolled in a Windows development player by `gameObject` and x/y, each on its own route.
  - An awaited `execute_menu_item` wait canceled across a domain reload answered canceled.
- **Test suites:**
  - Full EditMode suite on 6000.6.4f1: 1732 tests, 1720 passed, 12 skipped, 0 failed.
  - Node: 648 tests, 645 passed, 3 skipped, 0 failed.

## Private 2.14.0 — 2026-10-28

Unity package 0.16.0.

A bug-fix release for reports from daily use. A problem reported more than once is fixed once.

### Changed — check these when upgrading
- **Failed calls return one JSON object**: `{error, code, retryable, resultKnown, transmitted?, hint, …}`, with `isError` still set.
  - **Which errors:** Unity errors, bridge errors and local-tool errors alike, including plugin errors that arrive as results (`INVALID_ARGS`, `INTERRUPTED`, a run_command `TIMEOUT`) and local tools' `success:false` answers. The CLI prints the same object.
  - **Prefixes gone:** `Unity error [CODE]:`, `Unity bridge reconnecting:` and `unity-mcp error:` no longer appear.
  - **New codes** for errors that had none: `RESULT_UNKNOWN`, `SEND_FAILED`, `DEADLINE_EXCEEDED`, `CONNECTION_LOST`, `TOOL_ERROR`, `LOCAL_TOOL_ERROR`, `TOOL_DISABLED`, `UNKNOWN_TOOL`, `PLAYER_COMMAND_FAILED`.
  - **`resultKnown` is false** whenever the work may have run or may still run: `queued` / `executing`, `taskStillRunning` / `taskMayStillRun`, `INTERRUPTED`. These answers also carry do-NOT-re-send advice.
  - **Hints:** otherwise the plugin's own hint (or `suggestion`) is kept, and Unity answers carry `transmitted:true`.
- **A server stays on one project**.
  - **How it binds:** without `UNITY_PROJECT_PATH`, the server binds to the Unity project its working directory is (or lies in), else to the host's workspace root when that is exactly one Unity project, else to the first editor it connects to. Workspace roots that arrive later replace that first-editor guess. A blank `UNITY_PROJECT_PATH` counts as unset.
  - **Explicit, cwd and workspace-root bindings never move.** During a reload or compile the server waits for its own editor. When that editor exits, calls answer `EDITOR_NOT_RUNNING` / `EDITOR_EXITED`.
  - **A first-editor guess is released once its editor's process exits.** The next editor that connects is adopted, even another project's, and its first answer carries `projectChanged {from, to}` (also in `unity_get_status`).
  - **Docs:** the README and the install guide's notes on `UNITY_PROJECT_PATH` describe this order.
- **Rebuild development players.** The PlayerBridge protocol is now version 3, and the new commands below need it. An older build answers `PLAYER_FEATURE_MISSING` for `player_capture_burst`, `player_ui_scroll`, `player_ui_key` and `player_ui_pointer`.
- **Player UI paths**. Paths from coordinate clicks are relative to the owning UIDocument, not panel-rooted. Characters other than letters, digits, `_` and `-` are backslash-escaped (`Button#tile\.mossy_rock`). Every returned path still resolves, and so does the unescaped form older versions returned.
- **Stricter input arguments**:
  - `player_input` `mouse_click` / `scroll` outside the game image fail with `POINT_OUTSIDE_IMAGE` unless `allowOutside:true`.
  - Parameters an action does not use, and out-of-range values (including `releaseAfterMs` below 1000), fail with `INVALID_ARGS` instead of being ignored or clamped.
- **`player_ui_click` `auto` no longer fires a second, synthesized ClickEvent** on ClickEvent-only elements in documents after the first. Such handlers used to run twice.
- **`manage_build`**:
  - Options are shown as the names you asked for, plus `optionsMask`.
  - Options that do nothing in this editor (`Il2CPP`, `CompressTextures`, `StripDebugSymbols`, `ForceOptimizeScriptCompilation`, `ShaderLivelinkSupport`) fail with `INVALID_ARGS` (kind `obsolete`).
  - Output folders Unity refuses (the project's Assets, Library, ProjectSettings, Packages and UserSettings folders, the project root itself, the Desktop itself) fail up front with `reservedDirectory` and a `suggestedOutputPath`, in dryRun too.
  - A build that does not succeed returns an error that still carries the report fields.
  - `build`, `build_status` and detached results are compact by default; `detail:"full"` returns the whole record.
- **`unity_list_tools`** refuses unknown or mistyped parameters with `INVALID_ARGS` instead of returning every schema.
- **`execute_menu_item`**:
  - An exception thrown out of the item's own code answers `success:false`, `MENU_ITEM_THREW`, with `exceptions[]`. The item ran, and the work it did before the throw is kept, not undone.
  - Under the new default `artifactPlayMode:"auto"`, a runner started from edit mode answers after its last play-mode cycle.
- **`run_command` results are real JSON**:
  - Anonymous objects, DTOs, `Task<T>` payloads, nested collections and Unity structs keep their data.
  - Other Unity engine classes arrive as their text form plus scalar fields.
  - Integers beyond 2^53 are decimal strings. Passed back in `args`, they bind to `long` / `ulong` parameters exactly.
  - Anything cut is marked (`$truncated`, `resultTruncations`). When the inline copy (1000 entries / ~200 KB) was cut in a recorded run, the uncut conversion goes to `resultPath`. Depth-32 and size-cap cuts are final.

### Fixed — jobs, reloads and busy editors
- **Detached jobs no longer read failed or interrupted across a domain reload**:
  - A job a reload cut off reads `reloading` (`terminal:false`, `willResume:true`) until the new domain picks it up under the same jobId. The plugin adopts cut-off jobs before its listener opens.
  - Every `unity_job` answer carries `terminal`.
  - A cancel is remembered across the reload. `unity_cancel` uses the same job-aware cancel, so an adopted job still waiting to be picked up is canceled too.
  - A job canceled while queued stays `canceled` when the reload drops the queue.
  - The bridge never re-sends a queued call that Unity confirmed canceled.
  - An adopted job that a bridge re-send already runs follows that call.
  - While the bridge is down, `unity_job` waits up to 10 s, then answers JSON from the host side (`reachable:false`, `lastKnown`) instead of an error string.
  - Status files are swapped atomically.
  - Not covered yet: a plain awaited call (not a job) that was canceled while executing still resumes after a reload, as before.
- **`run_command` no longer turns a running Task into a final failure**:
  - A detached run defaults to a 30-minute await.
  - When a budget does run out, the answer is `TIMEOUT` with `taskStillRunning` and `continuationJobId`, and the job tracks the Task to its real result.
  - That late result keeps `staleSources`, `warnings`, `toolHints` and `historyId`, and reports several faults of a `Task.WhenAll` as one aggregate.
  - A cancel ends the await at once.
  - Awaited code keeps `EditorApplication.update` running; delayCall-style callbacks may not run in an unfocused editor (documented).
- **Known long work is not a hang**:
  - An executing call or job, a build, compiling or a play-mode entry/exit is reported as `busyWith` / `transition` in `unity_get_status` and `get_state`, without dialog advice.
  - A call queued behind such work answers `EDITOR_BUSY` (`busyReason:"busy"`) after 15 s with a `jobId`; it still runs, and `unity_job` returns its result.
  - A call is never reported as queued behind itself.
  - run_tests progress is credited to its call. A waiting run_tests, and refresh_assets' refresh / import, report as known work (`busyWith` run_tests / asset_refresh) instead of escalating to stalled.
- **Misspelled parameters** (`timeout` for `timeoutMs`) are reported in `argWarnings` on async tools and on failed calls too.
- **An awaited call across a long compile or reload** waits up to 120 s for the reconnect (then `RESULT_UNKNOWN`) instead of failing after 30 s with "Request inactive". The bridge redials as soon as the editor advertises its port again.

### Fixed — menu-item waits
- **`unity_job cancel` / `unity_cancel` stop an `execute_menu_item` wait** within one poll:
  - The answer is `canceled:true`, `CANCELED`, `operationAlreadyInvoked:true`.
  - On timeout or cancel, the answer lists the artifact's state and any same-named file written elsewhere, which exposes a wrong `waitForArtifact` path.
- **Menu items that throw**: exceptions from the item's own code are reported (see Changed). Handled exceptions and other code's errors appear only as `otherErrors`. An item that throws and starts nothing ends early (`invocation_threw`) instead of waiting out the timeout.
- **Reports written during play mode** are accepted while play mode continues when the item was invoked during play mode. A script change that waits for play mode to exit no longer blocks that answer (`scriptCompilePending:true`). Every answer carries `invoked:true` and `completionMet`.

### Fixed — run_command, reflection and command results
- **Failures report the real cause**, also through reflection or a Task:
  - `exceptionType`, `hResult`, `win32Error`, a stable `ioError` name (`sharing_violation`, `access_denied`, …), `fileName` and `exceptionChain`, so diagnostics do not depend on the OS language.
  - Applies to run_command, development-player commands and invoke_member.
- **`UnityMCP.JsonValue.Serialize(obj)`** for receipts written from command code. `MiniJSON` writes anonymous objects as objects, parses integers beyond `long` (it returned 0) and writes floats without losing digits.
- **`[MCPPlayerCommand]` results**:
  - Anonymous objects, DTOs and `uint` counters arrive as typed JSON, and any `Task<T>` is awaited.
  - Results are normalized on the main thread, so handlers may return lazy LINQ queries over scene objects.
  - A result that cannot be serialized answers `PLAYER_RESULT_NOT_SERIALIZABLE`, and the command did run.
- **`run_command` warns** when code serializes its own `[Serializable]` types with JsonUtility. Unity's serializer cannot fill their nested lists.
- **`UNKNOWN_TOOL` gives the complete call** when an action was sent as a tool: `is_playing` → `manage_editor {action:"is_playing"}` (`didYouMeanCall`), plus `candidates` including local tools.
- **Hints name the full call** (`manage_build {action:"build_status"}`, …), and play / stop return a structured `poll`.
- **`reflect` / `invoke_member`**:
  - `reflect` accepts the same argument names as `invoke_member`.
  - A missing argument is named with an example call.
  - `truncated` is no longer flagged for back-references.

### Fixed — bridge, status and editors
- **Missing editors are reported precisely**:
  - `EDITOR_NOT_RUNNING` (no editor for the project; names the editors other projects run).
  - `EDITOR_STARTING` (the editor runs, its bridge is not up).
  - `RECONNECT_TIMEOUT` (a reload takes too long). Only this one is described as a reload.
- **Unity Hub's `unity.exe serve` helper and import workers are not editors**.
- **Status no longer reports "Loading completed in N seconds" as the project**.
- **Dialog ids from `unity_get_status` answer the dialog** even when its default button moved. A really changed dialog fails with `DIALOG_CHANGED`.
- **Safe Mode** (partly):
  - The "Enter Safe Mode?" prompt is recognised, with advice to answer Ignore for an editor the agent launched.
  - Status in Safe Mode lists which error files changed since that compile (`safeMode.errorFiles`, `probablyFixed`).
  - There is still no tool-driven way out of Safe Mode.
- **Project binding**:
  - `unity_job` for another project's job answers `JOB_PROJECT_MISMATCH` (`jobProject`, `editorProject`) instead of `JOB_NOT_FOUND`.
  - `unity_get_status {projectPath}` for another project reports `projectMismatch`.
  - Over MCP, `unity_get_status`, `unity_doctor` and `unity_job` called right after initialize wait briefly for the first handshake.

### Fixed — development players
- **Discovery**:
  - `unity_list_players` verifies every record by handshake. Each player has a `state`: live, unresponsive or unreachable.
  - Records proven dead (pid reused, port taken, heartbeat lost) move to `stalePlayers` and are pruned. A stale record's token is never sent.
  - `unity_player_command` answers `PLAYER_STALE`, `PLAYER_UNREACHABLE` / `PLAYER_UNRESPONSIVE` (not sent) or `PLAYER_COMMAND_OUTCOME_UNKNOWN` (sent, no result) instead of throwing.
  - Players write a heartbeat and accept connections off the main thread.
- **UI Toolkit on shared panels**:
  - Documents that share a PanelSettings are told apart, and clicks, `received`, focus and `blockedBy` are credited to the right document.
  - A popup that dismisses itself is `observed` (`targetDetached`).
- **Overlays and dropdowns**: open dropdown rows and panel-root tooltips can be queried and clicked (`owner:"panelOverlay"`, `kind:"menuItem"`, `dropdownField` before/after).
- **Transparent controls** the pointer still reaches are no longer refused.
- **Scrolling and input routes**:
  - New `player_ui_scroll` (WheelEvent scrolling under any EventSystem input module).
  - `uiInputRoute` warns when a StandaloneInputModule or TouchInputModule (default BaseInput) makes the UI follow the OS cursor. A disabled module counts as none.
  - `uiRoute` and `uiInputRoute` share one classification (`route`).
  - `uiUnderPointer` is the element under the injected point before the action; `uiUnderPointerAfter` is where the pointer ended.
  - `diagnose:true` adds per-edge device and UI evidence.
  - uGUI ScrollRect scrolling is not covered yet.
- **Consistent `value` for every editable control**:
  - `player_ui_query`, `ui_interact find_elements` and `manage_uitk get_visual_tree` give each UI Toolkit field its edited value under `value` and its caption under `label`. `text` is unchanged.
  - Values are typed the same in the editor and in players.
- **Pointer clicks reach the requested element**: pointer events are targeted at it and update UI Toolkit's pointer state, whatever the real cursor, window focus or other players do (`deliveredTo`, `received`, `pointerState`).
- **New UI commands**:
  - `player_ui_key`: synthetic key and navigation events to the focused element (UI keys, text, Tab, submit, cancel).
  - `player_ui_pointer`: hover and drag with pointer capture.
  - `player_ui_key {document}` is refused (`ELEMENT_NOT_FOUND`) when that document's shared panel focus is in another document.
  - `valueChanged` / `dropdownField.changed` compare values, so vector, rect and color fields no longer always read as changed.
  - Holds (`player_input`) and drags (`player_ui_pointer`) must fit what the call has left of `timeoutMs` after waiting for the player's main thread.
- **`player_input`**:
  - `mouse_click` honours `holdMs`, and holds are measured from the press.
  - New `mouse_down` / `mouse_up` / `mouse_drag`.
  - Another device taking over during a hold fails with `INPUT_INTERRUPTED` and blocks further presses until released.
  - New `exclusive:true` disables physical devices for the session.
- **Capture**:
  - `player_capture` can sample a read-only project command as same-frame `telemetry`.
  - New `player_capture_burst`: a bounded screenshot series with per-frame telemetry.
  - `[MCPPlayerCommand(ReadOnly = true)]` marks a command as sampleable.
  - `telemetry` has the same JSON shape as the command's own answer (DTO fields, `Vector3` as `{x,y,z}`).

### Fixed — builds
- **A build Unity rejects without a report** reads `Failed` (`failureKind:"noReport"`, with the console errors), not `Unknown` with zero errors.
- **`packedAssets` marks its 25-entries-per-bundle cap**.
- **Uncapped reports for DetailedBuildReport builds**: the report is kept on disk, and the new `build_report` action filters, groups and pages it.

### Fixed — editor freshness
- **`refresh_assets` imports every script changed outside the editor**:
  - The file watcher misses some, for example while unfocused.
  - The answer is tied to the compile it caused: `compileRequested`, `compiled` (only a compile this call started), `compiledAssemblies`, `fresh`, `freshness`.
- **`sourceFresh` everywhere**: `get_state`, status, `read_console.groundTruth` and the port file report it, so `ready` no longer reads as "your code is loaded". With the bridge down, `unity_get_status` scans the bound project (cwd / workspace root / first editor), not only an explicit `UNITY_PROJECT_PATH`.
- **Stale-code warnings**: run_command, execute_menu_item and run_tests flag `staleSources`, and `ensureFresh:true` refuses with `STALE_ASSEMBLIES` and starts the compile. In play mode that refusal is `retryable:false`: stop play mode, run refresh_assets, re-send.
- **Imported scripts left out of their assembly's compile** are reported (`omittedFromCompilation`), with opt-in `repairOmitted:true` (partly: Unity's own omission is not reproducible).

### Fixed — assets, imports and recording
- **`manage_asset import`**:
  - A missing path is `OBJECT_NOT_FOUND` with suggestions.
  - Success returns the registered `guid` and `mainType`.
  - A failed copy or delete is an error.
- **`manage_asset_checkpoint create` no longer loads scene files**, which logged ReadObjectThreaded errors.
- **A resumed Asset Store import** reports counts from its preflight plan, or `null`, never 0.
- **Unity 6.6's package signature prompt** is reported as a security prompt for the user (`securityPrompt`, `userActionRequired`). Agents are never told to answer it.
- **`record`**:
  - The new `encoders` action checks ffmpeg before a capture.
  - `start` reports the encoder.
  - `ffmpegPath` overrides the ffmpeg path for one recording.

### Fixed — tool discovery and logs
- **`unity_list_tools` takes exact names** (`tools:[…]`, also via `unity_call` and `cli.ts list --tools`). An action name comes back in `notFound` with its tool. The plugin's "see the schema" hint on `INVALID_ARGS` now points at that exact-name form.
- **`unity_editor_log` `maxChars` bounds the whole section**: errors first, complete counts, `errorsOmitted` / `warningsOmitted`.

### Validation
- **Live smoke test of the release code** in a 6000.6 editor (2026-10-28):
  - status and doctor with an explicit scope;
  - the `UNKNOWN_TOOL` envelope with `didYouMeanCall` over MCP stdio;
  - a run_command anonymous object with `uint` and `Vector3` as real JSON;
  - a detached `refresh_assets` across a compile and domain reload, resumed (`resumedAfterDomainReload:true`, never failed or interrupted);
  - `MENU_ITEM_THREW` from a throwing menu item;
  - a dryRun build into Library/ refused with `suggestedOutputPath`;
  - `OBJECT_NOT_FOUND` for a missing import path;
  - a Windows development player built and driven: `unity_list_players` (live), `player_ui_query` (TextField `value`), `player_ui_click` (`deliveredTo`), `player_input` `key_press` with `holdMs` 50, `player_capture`.
- **Live checks during the work:**
  - A detached two-play-cycle menu runner was polled every 200 ms (122 answers across the reloads, never failed).
  - 24 detached calls were queued during a slow play-mode entry; the reload dropped 16, and all of them resumed.
  - A detached `refresh_assets` was polled every 250 ms across its reload (44 polls, all JSON).
  - In built players: shared-panel clicks, dropdown rows, self-dismissing popups, `player_ui_scroll`, `POINT_OUTSIDE_IMAGE`, and a build Unity rejects (`noReport`).
- **Test suites:**
  - Full EditMode suite on 6000.6.4f1: 1695 tests, 1683 passed, 12 skipped, 0 failed.
  - Node: 608 tests, 605 passed, 3 skipped, 0 failed.

## Private 2.13.2 — 2026-10-09

Unity package 0.15.2.

### Added
- **`manage_asset_store` `search_store` searches the whole Asset Store**, not only owned assets, through the same search the store website uses: the site's anonymous search token and its Coveo index. No account or credential is involved. Package Manager lists only purchases, so this is the one call that talks to the website's backend; if Unity changes the site, it answers with the HTTP error and nothing else is affected.
  - Filters: `query`, `category` (e.g. `vfx/particles`), `freeOnly`, `maxPriceUsd`; `sort` by relevance, rating, price or newest; paging.
  - Each result: `productId`, name, publisher, `priceUsd`, `free`, `onSale`, category, rating and count, `minUnityVersion` with `compatible` for the running editor, `url` and image.
  - When signed in, `owned` is checked for all results in one purchases call. `cached` shows the downloaded version.
  - `getIt` says how to get each result: owned → download/import; free but not owned → the user clicks "Add to My Assets" on the store page (that accepts the asset's license), then download; paid → only the user can buy it.
- **`details` adds a `store` block** (price, free, sale, rating, store link) and reports Unity's `versionId`. `updateAvailable` now compares version ids: a fresh download whose package still carries the previous version label no longer reads as outdated.

### Fixed
- **Editors opened by `unity_open_project` had no Unity account.** The tool started `Unity.exe -projectPath …` bare, while Unity Hub adds its own flags. The editor therefore never got the signed-in account and showed no account button, so the Asset Store library was unreachable. While Hub is running, the editor now starts through Hub's sign-in (`-useHub -hubIPC`) and takes the account Hub is signed in with; the result reports `signedInViaHub`. The session token is never seen or passed by this server. Without Hub the result says the editor has no account. `useHub:false` opts out.
- **`manage_asset_store` asks the user instead of failing.** When the editor is not signed in, `NOT_SIGNED_IN` (now `retryable:false`) and `status` carry `userAction:"sign_in"` and an `askUser` message for the agent to pass on, plus "never ask for or type the password". An editor started without Hub has no account button at all; for that case `userAction:"start_unity_hub"` says to have Hub running and reopen the project through it.
- **Unsigned Asset Store packages import without a manual click.** On Unity 6.6 a non-interactive import of an unsigned package opens the modal "Missing signature" window. It blocks the main thread, so no tool call can answer it. With `confirm:true` (the user's OK, which the agent asks for first), `import` now imports interactively instead: Unity shows the same trust information in its regular, non-modal Import window, and the tool presses Import there for that one package. The result carries `trust.acceptedForUser:true`. Signature validation itself stays on, and a package that also changes Project Settings is not accepted on the user's behalf.
- **An import whose scripts reload the domain reports its result.** `manage_asset_store` `import` (and its read-only actions) can now resume after a domain reload. The re-send records that Unity already imported the package, does not import again, and reports what is in the project, even while the scripts are still compiling. Before, it answered `INTERRUPTED` or `EDITOR_BUSY`. `download` and `download_cancel` still never run twice.

### Validation
- Signed-in Asset Store actions verified against a real account for the first time: `search_owned`, `details` (cached Cartoon FX Remaster R 1.2.4, `updateAvailable` to R 1.5.1), a dry-run download (59.8 MB), and a real download of Cartoon FX Remaster (10.3 MB).
- End to end with one `import` call and `confirm:true`, in a 6000.6 editor opened by `unity_open_project`: no user click, 468 of 469 assets imported, the package's 22 scripts compiled, and the re-send after the reload answered `resumedAfterDomainReload:true`. The one "missing" file is the package's self-deleting upgrade-check script.
- `search_store` live:
  - "particle effects" in `vfx/particles`, free only, by rating: 135 results, each with ownership checked against the signed-in account.
  - "Cartoon FX Remaster": the user's two owned packs read `owned:true` with their cached versions; the paid bundle and the free edition read as not owned.
  - A $5 price cap sorted cheapest first works.
- `details` on the freshly downloaded pack: same `versionId` as the store, so no update is flagged, while the older cached Cartoon FX 3 Remaster still is.
- Full EditMode suite on 6000.6.4f1: 1372 tests, 1365 passed, 7 skipped, 0 failed. Node: 490 tests, 487 passed, 3 skipped, 0 failed.

## Private 2.13.1 — 2026-10-08

Unity package 0.15.1.

### Fixed
- **Detached jobs survive a domain reload.** A `detach:true` call is never re-sent by the bridge, because the client already holds its `jobId`. So when a play-mode reload killed a detached `execute_menu_item` wait, the job read `interrupted` with "the tool did not finish. Re-run it", although the smoke runner had finished and passed. Now:
  - The job's params are kept in its status file while it is pending.
  - The next domain dispatches it again under the same `jobId`, the same path a bridge re-send takes: a job that never ran (also one the unload dropped from the queue) runs, a resumable tool resumes, and other mutating tools answer `INTERRUPTED` through the ExecutionLedger. For example, a menu-item wait keeps waiting for its runner.
  - `unity_job status` shows `resumedAfterDomainReload:true` and keeps the original submission time.
  - A job that cannot be picked up (params over 256 KB) still reads `interrupted`. Its note now says that the result was not tracked and that the tool may have run, to check the state before sending a new call, instead of advising a re-run.
- **CLI:** `unity_job` answered "Not connected to Unity" from a fresh CLI process, because it never waits for a reconnect and ran before the first connect. It now gets the same short connect wait as `unity_get_status`. MCP clients were not affected.
- **SKILL.md and prompts:** the `compiling` / `reloading` state row, the `Unity bridge reconnecting:` row and the compile-loop prompt no longer tell agents to "retry the same call" unconditionally. "Not sent" means retry. "Result unknown" means check the state first, because an agent's retry is a new call and can apply a change twice.

### Validation
- Live in a 6000.6 editor through the CLI: a detached `execute_menu_item` (`waitForPlayModeExit` + `waitForArtifact`) on a runner that cycles play mode twice completed as `artifact_written`, `playModeCycles: 2`, `resumedAfterDomainReload:true`, 1.5 s after the runner wrote its result.
- Full EditMode suite on 6000.6.4f1: 1336 tests, 1329 passed, 7 skipped, 0 failed. Node: 488 tests, 485 passed, 3 skipped, 0 failed.

## Private 2.13.0 — 2026-10-08

Unity package 0.15.0.

### Fixed
- **Edits applied twice, or applied but reported as failed.** A C# edit that compiled successfully reloaded the domain before its response was cached, and the bridge re-sent the request, which ran the tool a second time. Insertions whose `newString` still contained `oldString` were inserted twice, `apply_text_edits` deleted the lines after the range too, and deletions answered "oldString not found" for an edit that had landed. Now:
  - A new `ExecutionLedger` records, before a mutating tool runs, that the call started. The record lives in `SessionState`, so it survives the reload.
  - `edit_script`, `apply_text_edits` and `manage_script` record the file's pre- and post-edit hashes before writing. On the re-send they compare the file instead of matching again, and answer `resumedAfterDomainReload:true` without a second write. If the file changed again in between, they answer `INTERRUPTED`.
  - Other mutating tools a reload cut off answer the new `INTERRUPTED` code (`retryable:false`, with `finished` and `startedUtc`) instead of running twice. Read-only tools, `execute_menu_item` and the idempotent `manage_editor` actions still resume as before.
- **`execute_menu_item` waits.** With `waitForPlayModeExit:true` the call returns when the work is done:
  - `completion:"synchronous"` after `settleSeconds` (default 2) of an idle edit-mode editor, instead of a flat 15 s probe.
  - `play_mode_exited` after the LAST play-mode cycle of runners that enter and exit play mode several times; `playModeCycles` counts them. Before, the call returned after the first exit.
  - New `waitForArtifact:"<path>"` resolves as `artifact_written` once the runner's result file was written after the call and stayed unchanged for 1 s.
- **`read_console` cursor after a clear by project code.** A runner that calls `LogEntries.Clear` and logs the same lines again kept the row count and first line, so `afterIndex` silently returned nothing. The cursor now also compares the last row it saw (with its timestamp) and checks the per-type totals against the messages logged since the last read. Such a clear bumps `session` and returns `cursorReset:true`.
- **`edit_script` diagnostics.** "oldString not found" carries `closestMatch`: the line where most pattern lines match and the first line that differs, or a line that contains the pattern's first line inside longer text (two lines an earlier edit joined). A `warning` says when `newString` dropped the trailing newline of `oldString` and joined the next line on. An edit whose `newString` is already present reports `alreadyApplied:true` and changes nothing.
- **Unity 6.6 project-relative logs.** `unity_editor_log`, status and doctor follow the "Logs moved to project-relative Editor.log" stub to `<project>/Logs/Editor.log`. The per-user log is shared by every editor, so a stub that names another project falls back to this project's own log. Precedence: explicit `path` > the editor's `-logFile` > the redirect > the default. Results carry `resolvedPath` and `resolution`; `previous:true` reads `Editor-prev.log`; `section:"crash"` adds a `summary`.
- **Status after a crash.**
  - When the bridge is down, `unity_get_status` scans for native startup dialogs (bounded to 12 s) and reports `blockedByDialog` (title, buttons, `dialogId`) instead of "loading", for example the "Scene Backup Detected" prompt.
  - `recentCrash` names the crash folder and dump, and the log that really holds the crash (`Logs/Editor-prev.log` after a restart; the crash folder's own copy is only the startup stub), with a summary of the top managed and native frames.
  - The bridge remembers the editor's pid. When it is gone, calls fail at once with `EDITOR_EXITED` instead of waiting out a "domain reload", calls that were in flight are rejected as not retryable, and a replacement editor is dialled straight away.
- **UI Toolkit clicks while the editor is in the background.** Without an EventSystem component, UI Toolkit drives runtime panels with its own event system, which skips its whole update while the application is unfocused. `simulate_input` and `ui_interact via:"input"` clicks were queued and then lost, or fired later on refocus. `simulate_input`'s focus routing now lifts that gate and restores it on `release_all`, play-mode exit and domain reload.
- **`ui_interact` reports activation, not just dispatch.** Every click returns `activated` (`true` / `false` / `null`), `activation` and `observed` (pointer, click, submit, `Button.clicked` / `onClick`, toggle changes), plus `reason` / `suggestion` when nothing reacted. A `via:"input"` click warns that `ok:true` only means the input was processed.
- **UI hit diagnostics.** The `hitTest` verdict includes the UI Toolkit pick and names the control that handles it, not the Label inside it. The owning `UIDocument` is resolved from the picked element, not the first document on a shared PanelSettings. Missing-EventSystem advice is limited to uGUI. `hitTest` is taken before dispatch, and `afterClick` shows what covers the element afterwards.

### Added
- **Development players.**
  - One discovery file per player process (`unity-mcp-player.<productHash>.<pid>.port`, written atomically). Exiting deletes only its own file; the server prunes files of dead processes. The old single-file name is still written for older servers.
  - `unity_list_players` lists every running copy with `playerId` (`-mcpPlayerId <id>`, `UNITY_MCP_PLAYER_ID`, or `player-<pid>`), pid and port.
  - `unity_player_command` selects by `pid`, `playerId` and/or `product`. Several matches answer `AMBIGUOUS_PLAYER` with the candidates; a lone `product` match still works.
  - Built-in player commands, available in every development build and answering `NOT_SUPPORTED` / `MODULE_MISSING` when a package or module is absent:
    - `player_ui_query`: UI Toolkit elements with text, state, focus, screen and image rects, and what blocks their center.
    - `player_ui_click`: pointer, click or submit, with `outcome` `observed` / `dispatched` / `not_delivered`.
    - `player_input`: key, mouse and scroll through temporary virtual Input System devices, with IgnoreFocus while active and everything restored on `release_all`, idle timeout or quit.
    - `player_capture`: the composed frame including UI Toolkit, inline PNG and/or file, refusing minimized or hidden windows (they return stale frames) and blank frames.
  - A player whose main loop does not pick a command up answers `PLAYER_MAIN_THREAD_STALLED` instead of running it late.
  - Protocol 2: the welcome carries `playerId` and `protocol`; protocol-1 peers still work. A project `[MCPPlayerCommand]` with a built-in's name is skipped with a warning.
- **`manage_asset_store`.**
  - Offline: `status`; `list_cached` (packages already downloaded to the Asset Store cache, with productId from their embedded metadata); `inspect` (contents and a conflict preview: `new`, `update`, `moved`, `pathTaken`, `folderExists`, plus signature state); `import` (`dryRun`, `onlyPaths`, `conflictPolicy` `skip` / `overwrite`, authoring-root confinement, outcome with imported, skipped, overwritten and missing counts).
  - With the editor's own signed-in session: `search_owned`, `details`, `download` (needs `confirm:true`), `download_status` and `download_cancel`. These use Package Manager internals found by reflection; when they are missing they answer `NOT_SUPPORTED` while the offline actions keep working. Credentials and tokens are never accepted or logged.
  - Unity 6.6 shows its own "Missing signature" window for unsigned packages, even for non-interactive imports, and only a person can answer it. Such imports therefore need `confirm:true`, and a declined prompt reports `outcome:"not_started"`.
- **Unity Bug Reporter.** `unity_manage_dialog` `list` / `get` report open `UnityBugReporter.exe` windows in a separate `bugReporters` list (`kind:"bug_reporter"`, never answerable): report type, crash, attachments with sizes, and `includesProjectFolder`. A new `dismiss` action closes one by exact `dialogId` with a window-close message only, never Submit. `unity_get_status` and doctor mention an open reporter and a recent crash.
- New error codes: `INTERRUPTED`, `EDITOR_EXITED`, `AMBIGUOUS_PLAYER`, `PLAYER_NOT_FOUND`, `PLAYER_NOT_RENDERING`, `CAPTURE_BLANK`, `PLAYER_MAIN_THREAD_STALLED`.

### Changed
- The Windows startup-dialog script outgrew the 32 K command-line limit of `-EncodedCommand`; a short bootstrap now loads it as a script block.
- `UnityMCP.Runtime.asmdef` references `Unity.InputSystem` behind version defines. Release builds still exclude the assembly.
- Update the MCP server together with the Unity package: an older server only sees the most recently started development player.

### Validation
- Full EditMode suite in batch mode: Unity 6000.6.4f1, 1333 tests, 1324 passed, 9 skipped, 0 failed; Unity 6000.0.84f1, 1363 tests, 1355 passed, 8 skipped, 0 failed. Node suite: 488 tests, 485 passed, 3 skipped, 0 failed.
- Live in a 6000.6 editor through the real CLI:
  - An insertion whose `newString` contains `oldString`, a deletion with `expectedSha256` and an `apply_text_edits` line edit were each re-sent after their compile reloaded the domain, and each was applied exactly once.
  - A `run_command` cut off by a reload answered `INTERRUPTED` and ran once.
  - A synchronous menu item returned in 3.4 s; a runner cycling play mode twice returned 2 s after writing its result, with `playModeCycles: 2`.
- Live on two copies of a Windows development build: 41/41 checks for discovery, selection, UI, input and capture.
- UI Toolkit `via:"input"` clicks activated with the editor unfocused, both without and with an EventSystem.
- Asset Store cache listing, inspect and imports were checked against the real cache (46 packages) on 6000.6 and 6000.0. The Bug Reporter was detected and then dismissed on the real crash report window.

## Private 2.12.0 — 2026-10-03

Unity package 0.14.0.

### Added
- Native Shader Graph editing: nodes, links, subgraphs, custom functions, keywords, properties, target settings and layout presets, with saved topology and compiler verification.
- Native VFX Graph editing: nodes, blocks, flow/data links, subgraphs, mesh outputs, GPU events, particle strips and system bounds; supports VFX Graph 14.0, 17.0 and 17.6 through version-specific adapters.
- Animation clip curves/events, controller layers/state machines/blend trees, runtime playback and override controllers; model import, Avatar/root-motion configuration and compatible-rig retarget baking.
- Timeline tracks/clips/bindings, persistent signals and receivers, overlap blending and Cinemachine shots.
- Rendered asset previews with visible-contribution checks, diagnostics, optional performance counters and restoration of temporary scene, play mode, background and auto-tick state.
- Disk checkpoints and asset transactions that restore file/meta contents and remove newly created assets on failure. Failed transactions preserve recovery evidence and return MCP `isError:true`.
- Exact editor/package capability reports and caller-supplied validation receipts that become stale when installed packages or compiled code change.
- Physics materials, joints, shape casts, forces and isolated simulation that copies runtime velocities and requires an active dynamic body.
- Windows host-side Unity startup dialog inspection/answering before the editor bridge loads, including Package Manager and duplicate-project errors. Targets, text, buttons and default-button intent are revalidated before answering.

### Fixed
- Prevent duplicate editor launches during startup and concurrent requests; reopen projects with stale lockfiles without mistaking another editor for their owner. Restore missing Windows profile/AppData variables for Unity and Unity CLI launches.
- Preserve VFX flows from nodes added earlier in the same edit; refuse saving over dirty live graphs and removing referenced Shader Graph inputs.
- Reject empty/inapplicable animation previews and generic bake bindings, and bound bake sample counts before integer conversion.
- Clean up preview recovery state when temporary scene creation fails; select an installed default VFX template on both VFX 14 and 17.
- Keep live tool discovery consistent with local overrides, and preserve native bridge dialog errors and platform-specific path matching.

### Validation
- Reproducible stdio MCP suites cover base/advanced authoring, extended capabilities across Unity 2022.3.62f2, 6000.0.84f1 and 6000.6.4f1, Windows popup recovery, and review regressions. Artifacts stay local under `artifacts/`.
- Full EditMode matrix: 3719 passed, 23 skipped, zero failures. Node suite: 454 passed, three skipped, zero failures. Real Windows startup recovery passed 31 MCP calls; live validation scripts passed strict TypeScript checking.
- Final release live suites passed 590 MCP calls: 121 capability calls per editor, 87 base authoring, 109 advanced authoring and 31 startup recovery. Capability receipts remained current and no preview scenes were left behind.

## Private 2.11.0 — 2026-10-02

Unity package 0.13.0.

This entry also covers server 2.5.0 to 2.10.1 (Unity package 0.7.0 to 0.12.2).

### Added
- **Authoring across Unity 6 (server 2.11.0, plugin 0.13.0).** This closes the remaining gaps from the competitor review. Each area has EditMode tests and was checked live through the real CLI against a Unity 6000.6 editor. Optional packages stay optional: without the package, the tool still exists and answers `NOT_SUPPORTED` with a `manage_packages add` hint. The final integration run, after the review fixes below, ran the full EditMode suite three ways: 6000.6.4f1 with URP, VFX Graph, Shader Graph, Cinemachine, Addressables, Input System, uGUI and Memory Profiler (1242 tests, 1237 passed, 0 failed, 5 skipped); 6000.6.4f1 without optional packages (1189 tests, 1178 passed, 0 failed, 11 skipped); 2022.3.62f2 (1216 tests, 1202 passed, 0 failed, 14 skipped); and, new this release, Unity 6.0 LTS (6000.0.84f1 with the same packages at their 6.0 versions: 1242 tests, 1237 passed, 0 failed, 5 skipped). The last round of fixes was also checked live in a windowed 6000.6 editor.
- **`manage_uitk`** (UI Toolkit):
  - `create_uxml` / `create_uss` from content or templates (menu, hud, settings_panel), plus `read`, `write` (sha256 guard) and `validate`. Every write is imported and returns importer errors, plus schema errors for unknown elements and attributes with did-you-mean, which Unity itself accepts silently.
  - `edit_uxml` edits the XML structure, preserving formatting. `link_stylesheet` is also available.
  - `setup_document` creates the UIDocument and PanelSettings, plus Unity's default runtime theme if the project has none.
  - `get_visual_tree` reports resolved styles and rects; `modify_element` changes the live tree.
  - `render` produces a PNG of the UI alone, from a live document or an offscreen UXML.
- **`manage_ugui`:**
  - `create_canvas` adds an EventSystem whose input module matches Active Input Handling.
  - `create_element` builds 13 element types (panel, image, raw_image, text, button, toggle, slider, scrollbar, input_field, dropdown, scroll_view, layout_group, empty) with their real hierarchies, using TMP when available.
  - `set_rect` with 16 anchor presets, and `layout`.
  - `wire_event` / `unwire_event` / `list_events` manage persistent UnityEvent listeners that fire on real clicks.
- **`manage_rendering`** (URP-first), 26 actions:
  - Pipeline: `pipeline_info`, `set_pipeline_asset` (per quality level or `all`), `create_urp_asset {activate}`, and asset settings with aliases.
  - Volumes: create (global, or local with a trigger collider), profiles, `add/set/remove_override`, with automatic overrideState, clamping and type did-you-mean.
  - URP renderer features: add/set/remove, kept consistent with how Unity's own editor manages them. SSAO was verified rendering and toggling.
  - URP camera settings.
  - Native lighting: `get/set_lighting`, async `bake_lighting` with status/cancel, reflection probes, and `clear_baked`.
  - `run_command` hints now point at it.
- **`manage_particles`:**
  - 8 effect presets (fire, smoke, sparks, rain, snow, dust, explosion, magic) plus `blank`.
  - Every module by friendly name, with suggestions for wrong names, all-or-nothing.
  - Deterministic `simulate` in edit mode.
  - Line and trail renderers.
- **`manage_vfx_graph`:** assets from the package templates, saved and undoable exposed-property overrides, events, playback and per-system particle counts. Editing the graph itself is not supported.
- **`manage_cinemachine`** (Cinemachine 3, including the built-in 6.x in Unity 6.6):
  - 8 camera presets.
  - `get` / `set` with aliases, stage-aware `add_component` and extensions.
  - `activate`, default and custom blends (auto-created blends asset), and impulses.
- **`manage_scene_view`:** `look_through` a camera, `frame` objects, `align_camera`.
- **Curves and gradients everywhere.** AnimationCurve, Gradient and the particle MinMaxCurve / MinMaxGradient types are accepted by every property-writing tool. `get_object_data` dumps them in the same compact form, so read values can be written back.
- **`manage_terrain`:**
  - Sculpting with seeded noise, ramp, crater, plateau, smooth, raise, lower and flat, over a circle or a region with falloff.
  - Exact 16-bit PNG/RAW heightmap import and export.
  - Terrain layers, brush painting, and slope/height auto-texturing.
  - Seeded tree placement with slope/height/spacing limits, and detail painting.
  - One Ctrl+Z step per call.
- **`manage_addressables`** (Addressables 2.0+):
  - Settings and groups.
  - `mark` / `unmark` folders, paths or GUIDs; addresses and labels; `find`.
  - The analyze rules.
  - Content builds, sync or async with a status poll that answers during the build. Builds refuse while a scene is dirty instead of popping a modal.
- **`manage_shader_graph`:**
  - Create URP or built-in graphs from templates, with exposed properties.
  - `info`, `create_material`, and `set_property_default`, which edits only that field and is verified by reimporting.
  - `shader_info` works on any shader: passes, LightMode, keywords, compile messages and SRP Batcher compatibility.
- **`analyze_memory`** reads Memory Profiler snapshots: `summary`, `top_objects`, `by_type`, `compare` (per-type deltas, plus new and removed objects with live handles for snapshots from the same session) and `references` (the chain up to the static field or GC handle).
  - The package internals are bound by reflection, one feature at a time.
  - `live_memory` needs no package.
  - Verified live by finding a deliberate texture leak and tracing it to the static list holding it.
- **Shared HTTP endpoint.** `node bin/launch.cjs --http [port]` (or `UNITY_MCP_HTTP=1`) serves Streamable HTTP at `http://127.0.0.1:8765/mcp`.
  - Several MCP clients (up to 16 sessions by default) share one server and one Unity connection.
  - Each session has its own tool profile, client identity and roots. List-changed notifications reach every session; progress reaches only the caller.
  - Loopback only by default. Any other bind needs `UNITY_MCP_HTTP_TOKEN` (at least 16 characters; Bearer, constant-time). Host and Origin are validated against DNS rebinding.
  - Limits: 16 sessions (`UNITY_MCP_HTTP_MAX_SESSIONS`), 4 MiB request bodies (`UNITY_MCP_HTTP_MAX_BODY_BYTES`), sessions closed after 30 min idle (`UNITY_MCP_HTTP_IDLE_TIMEOUT_MS`), and `GET /health`.
  - stdio stays the default.
- **Native dialogs on macOS and Linux (experimental).** `manage_dialog` now uses a backend per platform: Windows (verified), macOS Accessibility API and Linux X11.
  - On those platforms they detect by default and answer only with `UNITY_MCP_NATIVE_DIALOGS=1`.
  - The new `answer {key:"default"|"cancel"}` (Return / Escape) works with every native backend, but on macOS and Linux only once answering is enabled with `UNITY_MCP_NATIVE_DIALOGS=1`; a dialog seen only through Unity's editor events (6000.7+) cannot be answered.
- **25 domain guides** in `skills/unity-mcp/references/domains/`. They cover play-testing, UI, URP, lighting, 2D, animation, audio, physics, input, navigation, performance, memory, testing/CI, builds, Addressables, shaders, cameras, VFX, terrain, prefabs, project organisation, netcode and localization. Each maps tasks to exact calls, verification steps and pitfalls. Cursor and Kiro installs now ship the `references/` folder too. SKILL.md keeps the golden-path rules; the play-testing loop, profiling details and per-tool authoring notes moved into the guides, and `run_command` / reflection idioms and the modal-dialog platform matrix into `references/run-command.md` and `references/dialogs.md`.
- **Play-test, visual, recording and profiling tools (server 2.10.0, plugin 0.12.0).** This is the second half of the competitor review, aimed at the strongest play-and-verify loop of any Unity MCP server. The target is Unity 6; older editors still compile, and Unity-6-only paths there return `NOT_SUPPORTED`. Every tool was checked through the real CLI against a headless Unity 6000.6 editor, and the merged plugin suite passes there (759 tests: 758 passed, 0 failed, 1 skipped; 2022.3 compiles with 0 errors).
- **`simulate_input`** sends play-mode keyboard, mouse, touch and gamepad input through the Input System, on virtual `UnityMCP*` devices.
  - Input reaches the game even while the Game view is unfocused.
  - `holdFrames` is frame-exact, and each call returns after the game has processed the input.
  - Actions: `key_press`, `combo` (`"ctrl+s"`), `type_text`, `mouse_move`, `mouse_click`, `mouse_drag`, `scroll`, `touch_tap`, `touch_swipe`, `gamepad` (buttons, sticks, triggers), `release_all`.
  - Supports `detach` and cancel; cancel releases held keys.
  - `record_start` / `record_stop` write an `.inputtrace`, and `replay` plays it back.
  - Coordinates can be `space:"image"` (pixels read straight off a `camera_capture source:"screen"` PNG), `screen` or `viewport`. A `target` aims at a GameObject.
  - `status` reports Active Input Handling, because legacy `UnityEngine.Input` cannot be injected.
  - Implementation note: events are queued from `onBeforeUpdate`; queuing them from `onAfterUpdate` silently drops them in the editor.
- **`ui_interact`** works with both uGUI and UI Toolkit.
  - `hit_test` lists every raycast hit and says who actually receives the click and why: blockers, raycastTarget, CanvasGroup, interactable, a missing EventSystem, the legacy input module, UI Toolkit panels.
  - `click` goes through `ExecuteEvents` (or simulated input with `via:"input"`). It aims at an uncovered point of a partly covered target and refuses a fully covered one with `UI_BLOCKED` unless `force:true`.
  - `find_elements` returns screen rects matching screenshot pixels exactly, plus `clickableAtCenter`, `blockedBy` and `clickablePoint`.
  - Also `screen_rect`, `world_to_screen`, `set_text` and `submit`.
- **Visual regression.**
  - `visual_compare` diffs two images or live captures:
    - mismatch %, max/mean delta, PSNR and SSIM;
    - clustered change boxes and an overlay or heatmap image;
    - ignore regions, anti-aliasing tolerance, and `resize:"fit"`.
  - `visual_baseline` save/check/list/delete stores references in `<project>/VisualBaselines` with a JSON sidecar of the capture spec and environment.
    - `check` re-renders with the exact stored spec and flags pipeline, quality and graphics-API drift.
    - On failure it writes `.actual.png` and `.diff.png`.
  - `capture_ab` measures what an object adds to the frame: `hide` gives its footprint including shadows, `isolate` renders it alone. It uses `forceRenderingOff`, so nothing is dirtied, and `noiseFloor` is available.
  - `capture_buffers` gives linear depth (with numeric min/max/centre) and view or world normals in URP and Built-in, with no pipeline changes. Motion vectors come back as a per-buffer `NOT_SUPPORTED`.
- **`record`** captures play mode (or a camera, also in edit mode or batch mode) as a timestamped frame sequence plus a contact sheet: one PNG of evenly sampled, labelled frames that always includes marked ones.
  - Readback is non-blocking and encoding happens on worker threads: about 5 ms of main-thread work per frame and 0 dropped frames at 10 fps in testing.
  - `mark {label}` labels the next frame, and `wait_for onMet {stopRecording}` stops on the frame a condition holds.
  - Recordings finalize cleanly on frame/time limits, play-mode change, domain reload or editor quit.
  - `encode` produces mp4/webm/gif through ffmpeg; `delete` needs `confirm`.
- **Profiling an agent can act on.**
  - `manage_profiler` gains `start` (auto-stops on maxFrames, duration or play-mode exit, and restores what it changed), plus `stop`, `status`, `clear`, `save` and `load` (`.data`).
  - `counters` samples ProfilerRecorder over N frames and adds up Unity 6's per-path draw-call counters; `list_counters` shows what exists. `memory_snapshot` writes `.snap` files.
  - New `analyze_profiler`:
    - `top_markers`: script/engine/editor split, user-code assembly, `calledFrom`;
    - `marker`: callers, callees, spike frames;
    - `spikes`: worst frames and their culprits;
    - `gc`: GC.Alloc callers by bytes per frame;
    - `frame_summary`: CPU/GPU ms, draw calls, SetPass, triangles, memory.
    - In a live test it ranked a deliberately expensive `Update` first, with all of its GC bytes.
  - New `frame_debugger` (`enable` / `events` / `event` / `disable`), always switched off again. It is unavailable in batch-mode editors.
- **`run_command` history, replay and "a tool already does this" hints.**
  - Every run gets a `historyId`. `action:"history"` / `get` / `replay` (with arg or dryRun overrides) / `clear_history` keep 50 entries per session, survive domain reloads, and respect size caps. `record:false` keeps secrets out.
  - About 70 rules add `toolHints` when agent code duplicates a native tool, for example PrefabUtility → `manage_prefab`, Undo.PerformUndo → `manage_undo`, PlayerSettings writes → `manage_project_settings`, NonPublic reflection → `reflect` / `invoke_member`.
  - A test checks every rule against the live tool registry.
  - `report:true` adds a `couldHaveUsed` ranking.
- **`capture_editor_window`** captures any open Editor window (Inspector, Console, Hierarchy, Project, Animator, custom windows) from its GUI back buffer.
  - It works with Unity in the background or covered, and never takes focus.
  - Options: `list:true`, did-you-mean window names, hidden tabs revealed and restored, `includeTab`, and a Win32 PrintWindow fallback (`method:"os"`).
- **`unity_editor_log`** reads the editor's log from disk on the server side.
  - It answers while the editor is frozen, mid domain reload, in Safe Mode or with the bridge down.
  - Actions: `tail`, a cursor-based `since` (reports log rotation and truncation), `grep`, and sections (`compile`, `reload`, `crash`).
  - It follows the scoped editor's `-logFile`.
  - It reads from the end in chunks, so a 38 MB log costs about 256 KB per tail.
- **Tool profiles.**
  - `UNITY_MCP_PROFILE=core` advertises an 18-tool golden-path set instead of all of them. A comma list of tags or tools also works. The default is still `full`.
  - `unity_manage_tools` activates or deactivates tags or tools mid-session and sends one `tools/list_changed`.
  - Hidden tools stay callable through `unity_call` and are marked `advertised:false`.
  - `UNITY_MCP_DISABLED_TOOLS` still wins everywhere, and `unity_get_status.toolProfile` shows the active profile.
- **Closing the gaps found in a competitor review (server 2.9.0, plugin 0.11.0).** We compared unity-mcp with Unity's CLI + `com.unity.pipeline`, Unity's Claude Code plugin, CoplayDev MCP for Unity, IvanMurzak AI Game Developer and others. This release adds what they had and we lacked, natively and on Unity 2021.3+ (at the time; the minimum is now 2022.3), without needing the pipeline package. Every new tool is covered by EditMode tests that pass headless on 2022.3.62f2 and 6000.6.4f1 (416 tests, 0 failures).
- **`manage_project_settings`** reads and writes Project Settings: player, quality, physics, physics2d, time, audio, graphics, editor, tags, input and navigation.
  - `get` dumps them as JSON, with `propertyPath` drill-down.
  - `set` applies several `{propertyPath: value}` pairs as one Ctrl+Z step, saves them, and returns before/after for each path. It supports `dryRun`, and gives a did-you-mean for unknown paths.
  - Tags, layers and sorting layers are first-class: `list_*`, idempotent `add_*`, `set_layer`, and `remove_*`. Removing needs `confirm:true` and reports the objects that still use the tag or layer. Builtin layers are read-only, and `add_layer` takes the first free slot ≥ 8.
- **`manage_undo`** has `undo` and `redo` (with `steps`, up to 50), which return the names of the groups they reverted or re-applied. `history` lists both stacks, newest first.
  - It is bound to `Undo.GetUndoList` by reflection: Unity 6 added a trailing `serialized` parameter, which must be `false`. If that call is missing it falls back to `GetRecords`, and otherwise reports `historyAvailable:false`.
- **Prefab authoring without Prefab Mode.**
  - `manage_prefab create` turns a scene object into a `.prefab`. With `connect:true` (the default) the scene object becomes an instance of it.
  - `create_variant` makes a Prefab Variant, verifies it is one, and accepts optional operations.
  - `get_contents` returns a prefab asset's hierarchy, components, nested prefabs and variant base, paged and depth-limited.
  - `edit_contents` edits a prefab asset headlessly and all-or-nothing. Ops: `set_properties`, `add_component`, `remove_component`, `create_child`, `delete`, `rename`, `set_active`, `set_parent`, `set_transform`, `instantiate_prefab`.
    - The edit runs in an isolated context with no scene residue, and nothing is saved unless every op succeeds.
    - A failure reports `failedOp` and `opError`.
    - `dryRun` runs the ops on a throwaway copy.
  - New asset paths go through the authoring root. Replacing an existing asset needs `overwrite` + `confirm`, and keeps its GUID.
- **`manage_scriptable_object`** has `list_types` (project types, with their `[CreateAssetMenu]` info), `create` (properties are applied before the first save), `get`, `set` (any object handle, one Ctrl+Z step, saved to disk, before/after) and `find`.
- **Private live state without compiling.**
  - `reflect get_value` reads up to 50 member paths from a live object or a static type, private and base-class members included. Paths look like `m_State.current`, `items[3].name`, `lookup["k"]`, `list[-1]`.
    - Each path returns either a value or its own error, with `reason`, `didYouMean` and `available`.
    - Unity objects come back as handles you can pass as `target`.
  - `reflect list_members` lists fields, properties, methods and events, with value previews and a `serialized` flag. `get_type`, `get_member` and `search` take `includeNonPublic`.
  - New `invoke_member call` invokes any method, private ones included:
    - overloads are picked by `argTypes` or by the arguments, and an ambiguous call lists the overloads;
    - arguments are coerced like `run_command`; `genericArgs` and ref/out values are supported;
    - Tasks are awaited, logs are captured, and an exception comes back as `TOOL_EXCEPTION` with the inner exception;
    - IEnumerator methods only run with `startCoroutine:true` in play mode.
  - `invoke_member set_value` assigns a member path and writes structs back up the chain. It is one Ctrl+Z step, supports `dryRun`, and is batchable. `undo.coverage` warns when the field isn't serialized, so Undo cannot restore it.
  - `wait_for` can watch private members with `condition.includeNonPublic:true`.
  - Object arguments to `run_command` and `invoke_member` also accept a globalId, guid, `/hierarchy/path` (inactive objects included) or asset path.
- **MCP prompts.** Eight built-in workflow prompts: `verify-change`, `playtest`, `fix-compile-errors`, `diagnose-connection`, `scene-overview`, `safe-bulk-edit`, `perf-snapshot` and `prefab-safe-edit`.
  - Each one is a step-by-step recipe with exact tool calls that follows SKILL.md: compile ground truth, console cursors, `wait_for` instead of polling, transactional batches, and never stealing focus.
  - Project prompts are loaded from `<project>/.unity-mcp/prompts/*.md` (frontmatter, `{{arg}}` placeholders). They are resolved from `UNITY_PROJECT_PATH`, the connected editor's project, or a workspace root, and re-read on every list. `prompts/list_changed` fires when the set changes.
  - Unsafe file names, symlink escapes and oversize files are rejected.
  - `prompts.test.ts` fails if a prompt names a tool or action that `references/tools.md` doesn't document.
- **Twelve install hosts (was four).**
  - Project-level: vscode (+ Insiders), cursor, claude, kiro, codex (`.codex/config.toml`, edited in place by a small TOML editor that keeps comments and refuses forms it can't edit safely), gemini, antigravity, zed.
  - Machine-wide, written only when named: windsurf (Devin Desktop), cline, claude-desktop (including the Microsoft Store build path), copilot-cli.
  - Machine-wide entries pin `UNITY_PROJECT_PATH`. Each is backed up once to `<file>.unity-mcp.bak` and written atomically, and a second project gets its own `unity-mcp-<folder>` entry instead of retargeting the first (since 2.11.0, Claude Desktop entries are always named per project; see Changed).
  - `dryRun:true` previews every change.
  - Six hosts share one skill copy in `.agents/skills/unity-mcp/`.
  - More MCP clientInfo names map to their host.
- **Coexistence.** `unity_install_package` (warnings) and a new `unity_doctor` check, `other-unity-servers`, report other Unity MCP servers and duplicate unity-mcp registrations, with advice. They never remove anything.
  - Servers recognised: Unity's `unity mcp`, CoplayDev MCP for Unity, IvanMurzak AI Game Developer, CoderGamester mcp-unity, another clone of this repo, and the same server registered twice.
  - While our Claude Code plugin is enabled, the installer skips the duplicate project `.mcp.json` entry and `.claude/skills` copy. `allowDuplicate:true` writes them anyway.
  - Unity's skills-only plugin `unity@unity-agent-plugin` is reported as coexisting.
- **Learned from Unity's official tooling.** Unity deprecated the MCP server inside `com.unity.ai.assistant` in favour of the Unity CLI (`unity mcp`, 1.0.0-beta.9) built on the `com.unity.pipeline` package (0.7.0-exp.1, Unity 6+), and shipped a Claude Code plugin of 29 skills. This release (server 2.6.0, plugin 0.8.0) is the first of three adopting what that stack does better while keeping what we already do better (action-multiplexed tools that survive client tool-list truncation, inline compile results, answering modal dialogs, Unity 2021.3 support at the time; the minimum is now 2022.3).
- **Structured errors.** Every Unity-side failure now carries a stable `code` next to the human `error`: `INVALID_ARGS` (with accumulated `argProblems` — `invalidEnum` with the allowed set and a did-you-mean, `missingRequired`, `typeMismatch`), `UNKNOWN_TOOL` (+ `didYouMean`), `EDITOR_BUSY` (+ `busyReason`), `QUEUE_FULL`, `SERVER_STOPPING`, `TOOL_EXCEPTION`, `REQUEST_ID_CONFLICT`, `NOT_SUPPORTED`, `TIMEOUT`, `TOOL_ERROR`, plus `retryable` (the same call can succeed later) and `suggestion`. Validation is central (`ToolRegistry.Execute` → `ArgValidator`), so no tool needed per-case code: enum values are matched case-insensitively and normalized, unknown parameter names are reported as `argWarnings` rather than rejected (tools accept aliases). Wire-level frames keep `error` as a string — old bridges still render them — with `code`/`retryable`/data as sibling keys. The TS side renders `Unity error [CODE]: …` with `isError` and a JSON details block, and results that are error envelopes are flagged `isError` too; the CLI exits 3 for retryable errors so scripts retry only what can succeed. `AMBIGUOUS_EDITOR` now lists the live `candidates`.
- **Editor state model.** The plugin samples the main thread every 250 ms (`EditorStateSampler`) and publishes one word — `settling | ready | compiling | reloading | playing | blocked_by_dialog | stalled` — in the port file, the welcome handshake, `unity_get_status` (`editorState`, `compilationFailed`, `pluginVersion`, `editorInfo`), `unity_doctor` (`editor-state` check) and `cli.ts editors`. `manage_editor {action:"get_state"}` is the first per-action main-thread-free call (`MCPToolAttribute.MainThreadFreeActions`): it answers from the snapshot while the main thread is blocked. The port file and welcome also advertise `capabilities` and an `info` hint (interactive editor not launched with `-automated` may block on a dialog), mirroring the pipeline descriptor.
- **Settle gate.** On a cold project import the plugin used to accept main-thread calls into a wall; now it refuses them with `EDITOR_BUSY / busyReason:"settling" / retryable:true` until the editor has been idle once this session (a one-way, SessionState-scoped latch, so a mid-session domain reload never re-arms it). The bridge retries settling errors transparently with backoff for up to 2 minutes, so an agent just sees a slower first call.
- **Cross-platform auto-tick.** `EditorAutoTick` calls the internal `EditorApplication.SignalTick()` (resolved by reflection — the same call Unity's pipeline package uses) so an unfocused editor keeps ticking at full rate on every platform. The Windows `WM_NULL` wake stays as the ignition for a message loop that stopped entirely; SignalTick is the sustain once it runs. Default mode `auto` (hot only while MCP work is pending, plus a 2 s tail, armed by `MainThreadPump`); `manage_editor set_auto_tick {mode:"always"}` keeps it hot for long unattended runs (costs CPU like a focused editor); choice persists across domain reloads. Reported by `get_auto_tick`, `get_state` and `get_project_info`.
- **`compilationFailed` ground truth.** `is_compiling`, `get_project_info`, `read_console.groundTruth` and the port file carry `EditorUtility.scriptCompilationFailed`; script tools now return `compilation:{compiled:false, success:false}` with an explicit note when nothing recompiled but errors are still standing (previously a no-op edit on a broken project read as clean — the "up_to_date while errors standing" trap the pipeline package fixed in 0.7.0).
- **`read_console` cursors that cannot lie.** Responses carry `session` (bumped when the console shrinks or is cleared); pass it back with `afterIndex` and a cleared console yields `cursorReset:true` plus the tail instead of a misleading empty result. Also `counts{error,warning,log}` for the whole console.
- **`run_command` reaches parity with the pipeline `run_script`.** `entry` (`Ns.Type.Method`), `args` (JSON coerced to parameter types, including object handles `{instanceId}`/`{assetPath}`/`{hierarchyPath}`, vectors/colors, enums), `dryRun` (compile only → `diagnostics` with warnings), `defines`, `timeoutMs` (async `Task`/`Task<T>` entry points are awaited while the editor keeps pumping; on expiry the task keeps running detached), per-compile `assemblyName`, `compileMs`/`executeMs`, and an opt-in local usage log (`UNITY_MCP_USAGE_LOG=1` → `Library/UnityMCP/run-command-usage.jsonl`; `report:true` ranks the APIs agents actually reach for — the signal for which typed tools to build next).
- **Capture upgrades.** `camera_capture source:"screen"` reads the composited Game view (Screen Space-Overlay UI included, true pixel size, play mode only; `includeUI:true` is now an alias) synchronously via `PlayModeView`, replacing the file-polling path; `maxResolution` caps the INLINE image's longest edge while the saved file keeps full size (`inlineWidth/inlineHeight` reported) — the token-economy knob; `includeInlineImage:true` returns both when `outputPath` is set. `capture_multi_angle` gains the same three params; dimensions are clamped to 1–4096.
- **Catalog tags.** Every tool declares hierarchical `Tags` (`scenes`, `gameobjects`, `assets`, `prefabs`, `materials`, `scripts`, `scripts/eval`, `editor`, `observability`, `capture`, `build`, `packages`, `physics`, `animation`, `modeling`, `tests`; local: `setup`, `docs`, `player`, `control`, `pipeline`) sent beside the schema and stripped from the MCP `Tool`. `unity_list_tools` gains `compact`, `tag` (segment-aware), `query`, `groupBy:"tag"|"source"`, `offset`/`limit` and `total`; `cli.ts list --tag <t> --compact`.
- **Generated README tool table.** `npm run gen:readme` renders the tool tables into the root README (between markers) and `skills/unity-mcp/references/tools.md` from the `[MCPTool]` attributes and the local registry; `npm test` fails when they drift. The hand-written table it replaces had omitted ten real tools.
- **`unity_pipeline` — adopt by delegation.** A new local tool talks to Unity's official `com.unity.pipeline` command server (Unity 6+, optional) through its `Library/Pipeline/.unity-pipeline-port` descriptor and bearer token (`src/pipeline-client.ts`): `status | list | call | job | cancel_job | progress`, `detach` for long commands, and every command is also reachable as `unity_call {tool:"pipeline:<command>"}` and listed by `unity_list_tools` as `pipeline:*`. This gives users baking, animation/timeline authoring, project-settings get/set, `wait_for`, `batch`, code reload, `audit` and UI-element capture without re-implementing them; a missing package returns `{available:false, reason, fix}` (never an error) and `unity_doctor` has a `pipeline-package` check that only suggests `unity pipeline install` on Unity 6+. The token never appears in any output.
- **Claude Code plugin packaging.** `/plugin marketplace add Deathwing/unity-mcp` + `/plugin install unity-mcp@unity-mcp` installs the server and the skill with no per-project setup (`.claude-plugin/marketplace.json`, `.claude-plugin/plugin.json`, `.mcp.json`, and a dependency-free `bin/launch.cjs` that installs `node_modules` on first run — stderr only, stdout stays the MCP channel). Kiro joins the host matrix (`.kiro/settings/mcp.json`, steering file `.kiro/steering/unity-mcp.md`); `cli.ts skill show|install <host>` mirrors Unity's `unity skill`.
- SKILL.md rewritten around the new vocabulary: state-first workflow, error-code semantics (what to retry, what to change), the builder pattern for `run_command`, "never hand-edit scene/prefab YAML while an editor is reachable — and say so if you must", the sandbox-visibility caveat, the Safe Mode recovery loop, and the delegated pipeline families; the tool table moved to the generated `references/tools.md`.
- **Stage 2 — loop primitives and dialogs (server 2.7.0, plugin 0.9.0).**
- **`wait_for`: server-side condition waiting.** `{condition:{member, target?|findType?, op, value}}` polls a static path (`UnityEditor.EditorApplication.isPlaying`) or an instance member on the editor's main thread and returns `{state: met|timedOut|interrupted|canceled|failed, value, initialValue, elapsedMs, framesObserved}` — the same vocabulary as Unity's pipeline command. Ops `equals|notEquals|greaterThan|lessThan|contains|changed`, `tolerateMissing` for spawn waits, `async:true` + `status`/`cancel`/`list` for long waits, `onMet {capture, pause}` executed in the SAME frame the condition first holds (a 2-second victory screen is no longer missed), `returnHistory` ring buffer. Sync waits hold the call while other tool calls keep draining between polls; a domain reload or exiting play mode resolves active waits as `interrupted`; 8 concurrent, 32 retained. Public members only at the time (same posture as `run_command`); 2.9.0 added `condition.includeNonPublic`. Replaces the dominant agent anti-pattern of `is_playing` / `eval` poll loops.
- **`batch`: transactional multi-tool calls.** Up to 200 `{id?, tool, params}` ops in one request; later ops reference earlier results with `"$<id-or-index>.<path>"` (whole-value, type-preserving, `$$` escape); `transactional:true` groups everything into one Ctrl+Z step and `RevertAllDownToGroup`s on failure (`reverted:true`); commands that mutate outside Undo (asset/file writes, scene saves, material/texture creation, build settings) are refused unless `transactional:false`; `run_command`, script edits, play-mode changes, builds, package changes, test runs, `wait_for`, `manage_dialog`, `manage_scene load/create` and nested batches are never batchable; `dryRun` validates names, required params and reference topology; per-op results are capped at 16 KiB (256 KiB aggregate) with `resultFields` projection; `timeBudgetMs` (default 50 s) bounds the frozen editor and cooperative cancel is honoured between ops.
- **Cooperative cancel and progress.** Every tool call runs in a call context (`McpCancellation`, AsyncLocal so it flows through awaits); `unity_cancel` on a RUNNING call now cancels its token and answers `cancel_requested` instead of just `already_running` — `wait_for`, `batch` and `run_command` code calling `UnityMCP.McpCancellation.ThrowIfCancellationRequested()` stop at their next check and report `canceled`. `working` heartbeats carry `progress {title, info, current, total, pct}` from explicit `McpProgress.Report(...)` (tools, or agent code in `run_command`) or an ambient mirror of `UnityEditor.Progress`; `unity_cancel` lists it per in-flight call, and MCP clients that send a `progressToken` receive `notifications/progress` live.
- **Dialogs on every platform.** A reflection-bound mirror of `UnityEditor.EditorDialogEvents` (Unity 6000.7+; no `#if`, so older editors compile unchanged) feeds a `DialogTracker` that merges it with the Win32 watchdog (identical dialogs collapse, the answerable one wins). New main-thread calls made while a dialog is open are refused immediately with `EDITOR_BUSY / busyReason:"blocked_by_dialog"` + the dialog, instead of stalling 15 s on the queue; the bridge retries for 10 s so a watchdog-auto-answered prompt is invisible; already-queued calls still run when it closes. Results carry `dialogsDuringExecution` when a dialog opened or closed while the tool ran; `manage_dialog get` reports `source`, `answerable`, `id`, `level`, `openedAt` and which detectors are live; the handshake no longer waits 3 s when a dialog is known to be up. On Windows the scanner remains authoritative: an events-only entry it never sees is dropped after 5 s so a missed dismiss event cannot report a blocked editor forever.
- **Stage 3 — long-running work, safety, addressing (server 2.8.0, plugin 0.10.0).**
- **`run_tests` returns results.** With `com.unity.test-framework` present a dedicated `UnityMCP.TestBridge` assembly (version-define gated; the reflection fallback stays for projects without the package) drives `TestRunnerApi` with real callbacks: `run` waits for edit-mode runs and returns `{summary{total,passed,failed,skipped,inconclusive}, results[{fullName,status,durationMs,message,stackTrace}]}` inline; play-mode runs (which reload the domain) return `{runId}` and `status` reads the recorder's `Temp/UnityMCP/test_status.json` — a main-thread-free action, so it answers mid-run and after the reload; `cancel`; `list` uses the real test tree. Previously `run` was fire-and-forget with results only in the console.
- **`manage_build` keeps its report.** The full `BuildReport` (summary, steps, errors, warnings, top files, packed assets) is returned and mirrored to `Temp/UnityMCP/build_status.json`; `build_status` (main-thread-free) reads it after the domain reload a build causes; `async:true` queues the build and returns `{buildId}`; `switch_platform` writes `switch_status.json` and reconciles after its reload; `dryRun` validates target/scenes/output before anything runs; invalid targets/options come back as `INVALID_ARGS` with the legal values. Status files are written atomically by `StatusFileStore` (`Temp/` = session scope).
- **`confirm` / `dryRun` gates (behaviour change, approved).** `confirm:true` is now REQUIRED for `manage_asset delete`, `manage_script delete`, `manage_packages remove`, `manage_build switch_platform`, and `manage_scene load/create` while an open scene has unsaved changes; without it the call is refused with `CONFIRM_REQUIRED` and nothing changes. Every other mutation (`manage_asset move/copy/import`, `manage_prefab apply/revert/unpack`, `manage_gameobject destroy`, `manage_build build/set_scenes`, `manage_packages add`) gained `dryRun:true` previews (which win over confirm). Descriptions now say "not undoable via Ctrl+Z" where that is true.
- **Authoring root.** Bare paths given to `manage_script create/update/delete`, `manage_material create`, `manage_texture create` and `manage_asset` mutations resolve under a configurable root (default `Assets`, i.e. unchanged behaviour) and may not escape it (`PATH_OUTSIDE_ROOT`); `manage_editor set_authoring_root {root:"Assets/AgentWork"}` sandboxes an agent for the session (`UNITY_MCP_AUTHORING_ROOT` sets the default). Reads, searches and the edit tools are deliberately not confined.
- **One Ctrl+Z per tool call.** `AuthoringUndoScope` groups every Undo operation a mutating action registers (`manage_gameobject`, `manage_transform`, `manage_prefab instantiate/revert/unpack`, `batch`) into a single named step.
- **Object handles.** Any tool that takes a GameObject now accepts `target` — a `globalId` (stable across domain reloads and editor restarts), `/Root/Child` hierarchy path (inactive objects included), instanceId, asset guid (+fileId), `Assets/…` path or a name — through one `ObjectRefResolver`; the legacy `name`/`instanceId`/`assetPath` params still work, and `get_object_data` takes `target` too. Mutating results carry an `object` identity block `{type, name, instanceId, globalId, hierarchyPath, scene | assetPath, guid, fileId}`, and `find_scene_objects` / `manage_gameobject find` rows carry `globalId` + `hierarchyPath`, so the next call can address what the last one touched by the handle that survives what happens in between. Not-found errors (`OBJECT_NOT_FOUND`) list what was tried.
- **Detached jobs.** Any Unity tool call submitted with `detach:true` (declared on `run_command`, `batch`, `run_tests`, `manage_build`, `manage_packages`; accepted by all — it never reaches the tool) is queued normally but answered at once with `{jobId, state:"queued"}`; new `unity_job {action: status|cancel|list, jobId}` fetches the result (`queued | running (+progress) | completed | failed | canceled`), served on the request thread so it answers while the job holds the main thread. Records live one hour (100 max) and are mirrored to status files, so a job that a domain reload killed reports `interrupted` instead of vanishing.
- **Safe Mode, sandbox visibility, scoping (TS).** `unity_doctor` gained `safe-mode` (Editor.log heuristic or `unity pipeline list` when the CLI is present; six-step recovery text — the editor is in Safe Mode, packages incl. unity-mcp are not loaded, fix the `.cs` files with file tools, exit Safe Mode, then re-check), `discovery-access` (a port file that exists but cannot be read — EACCES/EPERM from an owner-only ACL or a sandboxed shell; says explicitly never to disable the sandbox) and `loopback` (a fresh port file whose port refuses connections while the pid is alive). `unity_get_status` reports `safeMode`. With several editors live and no explicit scope, the bridge now picks the editor whose project contains the working directory or an MCP workspace root (deepest match; the server reads `roots/list` from clients that offer it and follows `roots/list_changed`) and only then refuses as `AMBIGUOUS_EDITOR`, listing candidates with their state. `cli.ts --project` accepts relative paths.

- **unity-mcp now sets up Cursor and Claude Code, not just VS Code + Copilot.** Server 2.5.0. The server was always client-agnostic — plain stdio MCP — but everything around the protocol assumed Copilot conventions, so a Cursor or Claude Code user had to wire it by hand and silently lost the bundled skill. `unity_install_package` now writes the right config file in the right shape per host: `.vscode/mcp.json` under a `servers` key with `"type": "stdio"`, `.cursor/mcp.json` under `mcpServers` without it, `.mcp.json` under `mcpServers`. The launch command itself is identical everywhere — absolute paths, no `cwd` — because `${userHome}` and `${workspaceFolder}` are VS Code/Cursor-only and would land as literal text in Claude Code's config.
- **It configures the editor you are actually using.** The `initialize` handshake names the connecting client (`getClientVersion()`), which the server never read before; it now does, and that is the primary signal. Markers in the workspace are the fallback, then markers under `$HOME`, then VS Code — matching the previous behaviour exactly when nothing else is known. Detection is reported in `unity_get_status`, `unity_doctor` and the install result, and `hosts` overrides it (`"all"`, or any of `vscode` / `cursor` / `claude`). Note that Cursor is a VS Code fork and identifies itself as `cursor-vscode`, so client matching runs most-specific-first; testing the VS Code patterns first classified every Cursor session as VS Code.
- Skills are delivered in each host's own format: a directory copy for Copilot (`.github/skills/unity-mcp/`) and Claude Code (`.claude/skills/unity-mcp/`), and a generated `.cursor/rules/unity-mcp.mdc` for Cursor — a rewrite rather than a copy, since SKILL.md's own frontmatter keys mean nothing to Cursor. The rule sets `alwaysApply: false` deliberately: the skill is 23 KB and would otherwise be prepended to every request in the repo.
- The `UnityWorker` subagent now ships for Copilot only. It exists because Copilot subagents get NO MCP tools unless the `.agent.md` `tools:` allowlist grants them — Claude Code subagents inherit the parent session's MCP tools, and Cursor has no subagent concept, so shipping one there would solve a problem that does not exist. Skipping is reported as a note, not a warning, so a clean Cursor install reports zero warnings. Golden rule 5 in SKILL.md stated the Copilot rule as if it were universal and has been corrected per host.

- **The agent can now answer the modal dialog that wedges the editor.** Plugin 0.7.0. Unity's "Scene(s) Have Been Modified — do you want to save the changes?" prompt (raised by builds, play-mode test runs, `File/*` menu items, prefab-stage exits) runs its own message loop on the main thread, so every queued MCP call stalled until a human clicked it; the existing watchdog only detected it and auto-answered the unrelated "modified externally → Reload" prompt. New `manage_dialog` tool: `get` reports the dialog's title, message, the asset paths it names, and every button with its index, label, role and default flag; `answer` clicks one by `buttonIndex` or by label (intent aliases too — `discard` matches *Don't Save* / *Discard Changes*), then polls until the dialog actually closes before reporting `clicked` vs `still_open`. Stalled tool calls stay queued and resume by themselves once it closes.
- Reporting and naming are kept apart on purpose. Button index, Win32 control id and the default-button flag are read off the window, so ANY dialog — localized, third-party, never seen before — is answerable by index with no vocabulary lookup; the English word lists only supply the `kind`/`role` labels and the unattended auto-answer, and when they do not match, classification returns `unknown`, nothing is auto-clicked, and the dialog is handed to the agent. Roles are deliberately NOT inferred from Win32 control ids: Unity's prompts are custom dialog templates, so reading "Don't Save" as `IDABORT → cancel` would silently turn a discard into an abort.
- `manage_dialog` is the first tool marked `MCPTool(MainThreadFree = true)`: MCPServer executes such tools directly on the request thread instead of the main-thread queue, which is what lets them run while the main thread is blocked. Only for tools that touch no Unity API — everything here is Win32 window inspection plus `PostMessage(BM_CLICK)`, which the modal's own message loop services.
- Auto-answer is now policy-driven (`manage_dialog set_policy`, or `UNITY_MCP_MODAL_SAVE_POLICY` / `UNITY_MCP_MODAL_EXTERNAL_POLICY` in the editor's environment). `saveChanges` defaults to **ask** — the dialog is reported to the agent rather than clicked, because neither saving nor discarding is a safe unattended default; `save`/`discard` opt into unattended runs. `externalChange` keeps its `reload` default. The policy lives in plain statics (readable/writable while the main thread is blocked) and is mirrored into `SessionState`, so it survives domain reloads within a session.
- Blocked-request errors, `unity_get_status` and `unity_doctor` now point at `unity_manage_dialog` instead of only telling the agent to ask a human, and the reported blockage includes the dialog's button labels. Dialog classification, button matching and policy resolution are pure functions (`ModalDialogPolicy.cs`) covered by new edit-mode tests. Windows editors only at the time (experimental macOS and Linux backends arrived in 2.11.0).

### Changed
- **The plugin's declared minimum is now Unity 2022.3 (server 2.11.0, plugin 0.13.0)** (was 2021.3, which was never tested). Unity 6 is the target. Every release runs the full suite on 6000.6.4f1; 2022.3.62f2 was full-suite-verified for plugins 0.12.2 and 0.13.0, and 6000.0.84f1 (Unity 6.0 LTS) for 0.13.0. Tests that check Unity 6-only importer diagnostics or Test Framework 1.4+ APIs are skipped on 2022.3.
- **Installer host details verified against current sources (server 2.11.0):**
  - The old Copilot CLI name `github-copilot-developer` maps to copilot-cli; VS Code's hyphenated and OSS names map to vscode.
  - Antigravity, Windsurf/Devin and Cline get the extra config locations and home markers they really use.
  - VS Code's Agent Host files are scanned for duplicates.
  - Claude Desktop entries are always named per project, because its Code tab prefers a Desktop entry over a same-named project `.mcp.json` entry and would drive the wrong editor.
- (server 2.10.0, plugin 0.12.0) `manage_profiler` is no longer annotated read-only, because it now records. `BatchPolicy` rules can exempt specific actions, for example `run_command history` / `get` stay batchable.
- (plugin 0.12.0) The editor keeps ticking while it is unfocused if a recording or a simulated-input sequence is active.
- **Breaking: `manage_gameobject set_properties` is all-or-nothing (server 2.9.0, plugin 0.11.0).** It used to skip unknown keys silently. Now an unknown or badly typed key returns `INVALID_ARGS` with `propertyProblems` (`didYouMean`, `validPaths`), and nothing is applied. Successful calls also return `changes` with before/after values.
  - The property writer is now shared by set_properties, prefab ops, ScriptableObject `set` and project settings `set` (`SerializedEdit.cs`). It accepts field names (`mass` → `m_Mass`), `items[2]`, `items.Array.size`, vectors and colors as objects, lists or `#hex`, enums by name, and references by asset path, guid, globalId or hierarchy path. A GameObject reference is narrowed to the component the field expects.
  - `add_component` and `remove_component` give a did-you-mean on type names. `remove_component` refuses a Transform, and refuses a component another one requires.
- (plugin 0.11.0) `batch`: undo/redo are rejected, because they would fight a batch's own rollback. Prefab create/variant/edit_contents, ScriptableObject create/set and project-settings writes require `transactional:false`, because they are saved to disk at once.
- **`UnityMCP.Runtime` is left out of release builds (plugin 0.10.1).** Its asmdef now carries `defineConstraints: ["UNITY_EDITOR || DEVELOPMENT_BUILD"]`, so a project that installs the plugin for everyone ships none of it in a release player. The dev-build player bridge is unchanged. Assemblies that reference `UnityMCP.Runtime` need the same constraint.
- **`run_command` now compiles with the project's active scripting defines** (`EditorUserBuildSettings.activeScriptCompilationDefines`). Previously nothing was defined, so `#if UNITY_EDITOR` blocks in agent code were silently false; now they behave like project code. `useProjectDefines:false` restores the old behaviour.
- Port-file and welcome frames gained keys (`state`, `stateAgeMs`, `compilationFailed`, `pluginVersion`, `capabilities`, `info`); nothing was removed or renamed — the `blocked` string is still written for older bridges and is now redundant with `state:"blocked_by_dialog"`.
- `unity_get_status` phrases its status line from the editor state when the plugin reports one; the Editor.log compile-error parse remains the fallback (and is now flagged possibly stale only when the editor's own `compilationFailed` flag is unavailable).
- Server nudging (`reconnect_failed` handling) is skipped while a fresh port file says the editor is `compiling` or `reloading` — the editor is already doing the work.

- **The server never steals focus any more.** The reconnect nudge — what the server does when the bridge is down but `Unity.exe` is alive — used to end in `SetForegroundWindow` plus a `WScript.Shell.AppActivate` fallback that beats Windows' foreground lock, i.e. Unity jumped over whatever the user was doing and minimized fullscreen apps. And it did so on nearly every compile: the bridge emits `reconnect_failed` on every failed attempt, the first of which lands ~1s into every domain reload; the `unity cmd recompile` path added earlier needs the `com.unity.pipeline` package, which typical projects do not have; and its first failure was remembered for the lifetime of the process, so every later reload skipped straight to the focus steal (up to 4 times per outage). Now: (1) no nudge at all until an outage is 12s old — a normal reload finishes long before that and never triggers anything (reconnect attempts land at ~1/3/7/15/31s, so the first eligible one is at 15s); (2) the nudge is a `PostMessage(WM_NULL)` to the editor's main window — the same mechanism the plugin's own `EditorWaker` uses to make an unfocused Windows editor tick, which the plugin cannot do for itself while its assembly is unloaded mid-reload. `WM_NULL` is a no-op message; it cannot activate, raise, resize or show a window; (3) `unity cmd recompile` runs only from the second attempt on (it forces a full rebuild plus another reload) and a command-level failure is now forgotten on every successful connection instead of poisoning the CLI path until the host restarts; (4) the `Unity.exe` process check runs only once a nudge is actually due, not on every reconnect. The timing rules live in a pure `CompileNudgePolicy` (`compile-nudge.ts`) with tests; the window scripts moved to `unity-window.ts`, where a test asserts the wake branch contains no `SetForegroundWindow`/`AppActivate`/`ShowWindowAsync` call. `unity_focus_editor` still exists for the case where the user actually wants to see the editor, its description now says it steals focus, and SKILL.md tells agents never to call it on their own initiative (`UNITY_MCP_DISABLED_TOOLS=unity_focus_editor` blocks it outright). Focus stays strict about which editor it raises; the wake, being free, falls back to every open editor when the project path does not match a command line.

### Fixed
- **Review of the 2.11.0 / 0.13.0 changes (server 2.11.0, plugin 0.13.0).** A pre-release review of every change since 2.9.0, from several angles; its findings are fixed here.
  - **Server and installer:**
    - The HTTP endpoint now rejects any browser `Origin` that is not in `UNITY_MCP_HTTP_ALLOWED_ORIGINS`, unless a bearer token is set. Before this, a web page could drive the local editor. It also checks the address it actually bound to, and `/health` no longer names the project. At the session cap, a session that never got past `initialize` (60 s grace) is evicted to make room.
    - The JSONC comment stripper treated commas inside strings as trailing commas.
    - `updateEmbedded` no longer downgrades a newer embedded copy unless `force:true` is given. A copy that is not tracked and clean in git is backed up first.
    - The "already configured" check fell back to the clone path even for fully expanded paths. It now does so only for unexpanded variables.
    - Config writes are atomic and keep symlinks and file modes. One broken host config no longer aborts the others, and the backup is named `.unity-mcp.bak`. TOML files end with a newline.
    - On macOS/Linux, config entries written with Windows backslash paths were not recognised as ours, and neither was the official Unity CLI's server; both are now compared with `/` separators.
    - `UNITY_MCP_DISABLED_TOOLS` now also applies inside `batch`: the server forwards its denylist as `disabledTools`.
    - Hardening:
      - Putting `unity_pipeline` in `UNITY_MCP_DISABLED_TOOLS` also blocks `unity_call {tool:"pipeline:*"}` and hides those commands from the list.
      - User regexes run time-boxed.
      - `unity_editor_log` cursors are bounds-checked (a forged header length could force a huge read).
    - Scoping and CLI behaviour:
      - A scoped server no longer probes the default port.
      - CLI commands that run locally don't wait for an editor, and `list` gives up at once only when no editor is running at all.
      - The `unity` CLI editors listing accepts every JSON shape it returns, and treats a failed envelope as a failure.
      - `unity_docs` strips page boilerplate.
      - The tools resource is compact.
    - Node 20+ is now required (`engines`, launcher check), and the HTTP server is imported only when it is used.
  - **Plugin safety:**
    - `invoke_member` requires `confirm:true` for framework statics, and a hard deny-list (process start, exit/quit, `DeleteAll` on prefs, file-system delete/move/replace) returns `NOT_SUPPORTED` even with confirm.
    - Outside play mode, the material/mesh instancing getters are read through their `shared*` counterparts, so a read no longer leaks a copy into the scene.
    - `record encode` writes to a temp file. An existing `outputPath` needs `overwrite:true`, plus `confirm:true` inside `Assets/`. ffmpeg probes have a timeout and the process is killed when it hangs.
  - **Dialogs:**
    - Yes/No prompts are never auto-answered by a policy.
    - Button labels must match exactly or by a known intent. Unknown or ambiguous labels return `INVALID_ARGS` listing the real buttons.
    - Modal windows Unity draws itself are reported as kind `unity-modal`, `answerable:false`.
    - A stalled main thread keeps a heartbeat.
    - The Linux X11 backend is off unless `UNITY_MCP_NATIVE_DIALOGS=detect` or `=1` is set, because it shares Xlib state with the editor's GTK thread.
  - **Plugin behaviour:**
    - `execute_menu_item` is idempotent across a domain reload, so a menu item that triggers a reload is not run twice. Unknown paths under the standard menus fail fast with did-you-mean; paths under other top-level menus are tried.
    - The `read_console` cursor survives reloads and reports `cursorReset` when the log was cleared.
    - `run_tests cancel` cancels the actual run.
    - `quit` stops the server first.
    - `UNITY_MCP_DISABLE=1` turns the plugin off.
    - A `-batchmode -runTests` editor opens no listener unless `UNITY_MCP_PORT` is set.
  - **`batch`:**
    - New error codes: `BATCH_FAILED` and `BATCH_INVALID`.
    - Steps are re-classified after `$ref` substitution, and steps that omit an action use the tool's default.
    - `capture` with `outputPath` counts as non-transactional.
    - `dryRun` and read-only steps are allowed anywhere.
  - **Other plugin fixes:**
    - Gamepad triggers work.
    - An aborted memory snapshot is disposed.
    - `capture_buffers` handles terrain.
    - Baselines are deterministic.
    - `get_selection` lists assets.
    - `wait_for` accepts object handles.
    - The profiler restores the modules it changed and classifies GPU samples.
    - `frame_debugger disable` un-pauses.
  - **Authoring tools:**
    - **Undoing a uGUI `layout_group` creation crashed the editor.** The layout component had its own undo record nested inside the GameObject's. It is now covered by the creation record. One Ctrl+Z removes everything and redo restores it, with or without an existing Canvas.
    - **`manage_script create/update` ignored `dryRun`** and wrote and compiled the file anyway. A dry run now writes nothing. Creating over an existing file needs `overwrite:true` + `confirm:true`. Identical content is a no-op, so retrying after a recompile still works.
    - **`manage_scene create` reported success without writing anything.** It now:
      - creates missing folders;
      - stays under the authoring root;
      - needs `overwrite` + `confirm` to replace an existing file;
      - checks that the file was really written, and otherwise reopens the previous scene and returns an error.
    - **Undo steps from separate calls were merged.** Every mutating call is now its own undo group, named "MCP <tool> <action>" only when it recorded something, so no empty entries pile up and redo is not wiped. A call that itself performs an undo or redo (`Edit/Undo`, `Edit/Redo`) is not mistaken for a recording, so it neither clears redo nor leaves an empty step (verified live in a windowed editor).
    - **A call that fails rolls back its own undo-tracked changes.** Earlier steps and the redo stack are left untouched. Tools that write files now validate before writing anything.
    - **Non-finite floats broke the bridge.** `Infinity` and `NaN` (for example stepped curve tangents) produced invalid JSON. They are now written as `"Infinity"` / `"-Infinity"` / `"NaN"`, and curves accept those strings back.
    - **Writing files outside the project was possible.** Every tool that writes a file now refuses `..` segments and absolute paths outside the project. An existing file must be in `Assets/` or an embedded `Packages/<name>/`, and a new one must be under the authoring root. This covers scene save, `manage_uitk` write/edit/link, Shader Graph `set_property_default`, `edit_script` and `apply_text_edits`. Breaking: these can no longer edit `ProjectSettings/`. A leading `./` is still accepted, `assets/…` in an absolute path is matched case-insensitively, and an absolute path inside the project but outside `Assets/` and `Packages/` is refused (`PATH_OUTSIDE_ROOT`) instead of being re-rooted.
    - **`apply_text_edits` is all-or-nothing.** Out-of-range, overlapping or misspelled edits return `INVALID_ARGS` with did-you-mean, and a no-op does not rewrite the file.
    - **`manage_ugui wire_event` chose the wrong overload.** Overloads are now ranked by the argument's JSON type, so `12345` picks `Play(int)`. A new `argumentType` parameter forces one.
    - **`manage_uitk setup_document` replaced foreign assets.** It replaced any asset at the default PanelSettings path; that now needs `overwrite` + `confirm`.
    - **Reflection-probe bakes overwrote each other.** Each probe now re-bakes into its own file or gets a unique name.
    - **`manage_vfx_graph create_asset` could not find templates on VFX Graph 17.0** (Unity 6.0), which names them `02_Simple_Loop`. Friendly names now ignore the numeric prefix, and a misspelled name gets a did-you-mean. Found by the first Unity 6.0 run.
    - **`manage_vfx_graph set_exposed` copied stale values into new entries.** New entries now start zeroed, with color alpha 1, and object references are type-checked.
    - **`manage_scene_view align_camera` on a CinemachineCamera now moves the CinemachineCamera.**
    - **`manage_material` / `manage_texture create`:**
      - Bare paths resolve under the authoring root, and replacing a file needs `overwrite` + `confirm`.
      - Texture colors accept `#hex`, color names, arrays and objects, and a bad color is an error.
      - A `maxSize` that gets rounded is reported under `adjusted`.
    - **`manage_terrain`:**
      - `area` (circle, region or `all`) is implemented, and a malformed area is an error instead of falling back to the whole terrain.
      - Splat painting lines up with the terrain grid.
      - `export_heightmap` checks the format against the extension.
      - `flat` / `plateau` without `height` level to the area's mean.
    - **URP emission:** the tool sets `_EMISSION` and the global-illumination flags as the inspector toggle does, then runs the shader's own validation.
    - **Vector parameters:** `manage_transform` and `manage_physics` accept `[x,y,z]` as well as objects, and a zero ray direction is an error.
    - **Smaller fixes:**
      - Integer fields respect their real width: uint above 2^31 reads positive, and byte overflow is an error instead of a silent clamp.
      - `[Flags]` enums accept `"A, B"` and `["A","B"]`.
      - `manage_project_settings set` uses the shared property writer.
      - Addressables `mark` saves the group the entry left, and reading the default group no longer creates one.
      - `bake_lighting wait:true` reports cancelled and failed bakes.
      - The ScriptableObject class/file-name mismatch is refused up front.
      - The particle shape angle is documented in degrees.
  - **`get_project_info`:** `projectPath` is now the project root, and the new `assetsPath` is the `Assets` folder. Previously `projectPath` was `Application.dataPath`.
  - **Docs:**
    - SKILL.md was trimmed from 47 KB to 37 KB. Its `allowed-tools` now covers all 76 tools.
    - New references: dialogs, `run_command`, and a play-testing guide.
    - README gained an environment-variable table, and the Gemini HTTP config uses `httpUrl`.
- **`manage_vfx_graph list_exposed` returned nothing when the graph wasn't compiled (plugin 0.13.0).** VFX Graph compiles only while URP or HDRP is the active pipeline, so on Built-in (or straight after copying a template) the list was empty. It now reads the graph's own saved parameter list, as the inspector does. Struct and space types (AABox, Sphere, Transform…) are listed as `{field: value}` with their flattened names; `set_exposed` takes `{Bounds:{center,size}}`, `Bounds_size` or `Bounds.size`; and `reset_exposed` clears whole structs. Results include `compiled` / `runtimeNote`. The VFX tests no longer depend on a sample's content via `Assume`. Found by the integration run (1 inconclusive).
- **`manage_scene save` ignored `scenePath` and claimed success for untitled scenes (plugin 0.13.0).** It called `SaveOpenScenes` and returned `saved:true` even when nothing was written.
  - With `scenePath` it now does Save As for the active scene. Replacing a different existing scene needs `confirm`.
  - Without it, it saves every loaded scene that has a path and returns the `saved` paths, listing `untitled` scenes it skipped.
  - If the only open scenes are untitled, it returns `INVALID_ARGS` asking for `scenePath`.
  - Found by the terrain/Addressables live check.
- **Runtime-created objects got an unusable globalId (plugin 0.13.0).** Objects that are neither assets nor scene objects (`new Texture2D()`, `CreateInstance`) were described with Unity's null id `GlobalObjectId_V1-0-000…-0-0`, which resolves to nothing. That id is now omitted, and a note points to `instanceId`.
- (plugin 0.13.0) The EditMode test `Call_AsyncTask_IsAwaited` waited a fixed 1000 editor frames, which a batch-mode editor can run through before the method's 30 ms delay ends. It now waits up to 5 seconds of wall-clock time.
- (server 2.11.0) The test `reconnect and replay do not extend the absolute request deadline` was timing-flaky under CPU load. It now checks the deadline timing instead of which side wins the race: 8/8 under parallel load.
- **Remaining coverage checks (server 2.10.1, plugin 0.12.2).** These ran in a windowed Unity 6000.6 editor in the background, with URP, Input System and a runtime UI Toolkit panel. Four more bugs were fixed:
  - **`capture_editor_window` at HiDPI grabbed only part of the window.** `GUIView.GrabPixels` reads the back buffer in pixels, but it was given the window rect in points. At 150% UI scaling it captured the top-left two-thirds and left the rest black. The rect is now scaled by `pixelsPerPoint`. Checked at 150% on the Inspector, Console and Hierarchy: full content at 1.5× resolution. Unity's UI-scale preference was restored afterwards.
  - **UI Toolkit submit went to the wrong element.** UI Toolkit routes navigation and keyboard events to the focused element, not the event target. So `ui_interact set_text {submit:true}`, and `click {mode:"submit"}`, fired whatever was clicked last: a stray Button click in the live test. The target is now focused first.
    - `find_elements` reported a TextField as `interactable:false`. Composite controls ignore picking on their root, so being focusable now counts.
    - `element` now takes precedence over `target` when both are given, so `hit_test {target:<UIDocument>, element:"#play"}` aims at the element.
  - **`unity_doctor` / `unity_get_status` read the wrong log.** They always used the default Editor.log, so an editor launched with `-logFile` (CI, tests, Hub's log setting) had its Safe Mode and compile errors missed: the doctor said "nothing suggests Safe Mode" for an editor that was in it. They now use the same per-editor log resolution as `unity_editor_log`.
    - The compile-error parser also matched any `Error:` line and reported `[Licensing::Module] Error: Access token is unavailable` as a compile error. It now counts only compiler diagnostics (`error CS…`, `File(l,c): error …`).
  - **`set_selection` only took `names` / `instanceIds`.** It now also accepts `target` / `targets` object handles like every other tool, and reports unresolved ones in `notFound`.
  - **UI Toolkit on a live runtime panel:** `find_elements`, pointer click, `mode:"submit"` click, `via:"input"` click, `hit_test` and `set_text` all work.
  - **Older Input System routing:** the settings-override fallback used before Input System 1.19 was exercised live on 6000.6, by driving the simulator's state with `invoke_member`.
    - Under `settingsOverride` the unfocused game received a key, a uGUI click and a UI Toolkit click through simulated input.
    - `release_all` and play-mode exit both restored `backgroundBehavior` and `editorInputBehaviorInPlayMode` exactly.
    - Input System 1.14.2 and 1.18.0 do not compile on Unity 6000.6 (CS0619 on EntityId APIs), so on 6.6 the 1.19+ path is the only one that can occur.
    - Not tested: a real Unity 6.0–6.5 editor with an older Input System. None is installed here.
- **Verified in a windowed Unity 6000.6 editor running in the background, URP, Input System (plugin 0.12.1).** Covers what the headless checks couldn't. Recording with `source:"screen"` (90 frames at 10.2 fps, overlay UI included) works. The game received every simulated input: a key, three button clicks via event and via input, a mouse press, and a gamepad button. Screen-source baselines are identical while paused and fail with 1.17% after 10 stepped frames. Scene-view captures work. Four bugs were found and fixed:
  - **`frame_debugger` captured nothing while Unity was in the background.** Enabling only queues a repaint, and an unfocused editor never paints, so `events` stayed at 0. `enable` and `events` now force a capture: they paint the Game view immediately, falling back to rendering the cameras inside the debugger's capture scope. Event details replay the same way. Verified in edit mode (7 URP events, with shader, pass, vertex/index counts and render target per event) and in play mode (paused while enabled, un-paused on disable).
  - **`record encode` assumed a full ffmpeg build.** The ffmpeg found on this machine, bundled with another app, has no concat demuxer, no libx264 and no gif muxer, so encoding failed with "Unrecognized option 'safe'". Encode now probes the binary's encoders, muxers, demuxers and filters (cached per executable):
    - Input falls back from the concat list to an image2 sequence.
    - Encoders are tried best first: libx264 → libopenh264 → NVENC → QSV → AMF → Media Foundation → VideoToolbox → mpeg4 for mp4, and VP9 → VP8 → AV1 for webm.
    - When a hardware encoder fails to initialize, the next one is tried.
    - A build that cannot produce the format returns `ENCODE_UNSUPPORTED` naming what is missing.
    - Verified: a valid 960x540 H.264 mp4 through `h264_nvenc`.
  - **Edit-mode `record` dropped most frames in an unfocused editor.** Async GPU readbacks never completed, so later captures were counted as backpressure: 7 of about 30 frames were written. Edit-mode readbacks are now finished immediately, giving 30 of 30 frames at 9.8 fps for about 5 ms per capture.
  - **`visual_baseline` / `visual_compare` with `source:"screen"` and no `view` were rejected.** The default view was `scene`. The screen source now implies `view:"game"`.
- (server 2.10.0) The generated tool reference documented the reflection fallback of `run_tests` (`list` / `run`) instead of the real TestBridge tool. The generator now scans `Editor/` recursively, merges duplicate declarations deterministically, and notes the package requirement, so the reference lists `list`, `run`, `status`, `cancel`.
- (server 2.10.0) The default Windows Editor.log path now honours `%LOCALAPPDATA%`.
- **The plugin did not compile on Unity 2021.3–2022.3 (plugin 0.11.0).** `manage_physics get_rigidbody` used the Unity 6-only `Rigidbody.linearDamping`, `angularDamping` and `linearVelocity`, so the 2021.3+ support advertised at the time was broken. Those calls are now behind `#if UNITY_6000_0_OR_NEWER`, with `drag`, `angularDrag` and `velocity` as the fallback; the JSON keys are unchanged. Verified by running the full EditMode suite headless on 2022.3.62f2.
- (server 2.9.0, plugin 0.11.0) Object handles for assets: `fileId` is now a string. Local file ids use all 64 bits, and the JS client rounded the JSON number (`…601655` came back as `…602000`), so a `{guid, fileId}` handle handed back by a tool could miss its object. The "scene not saved: no globalId" note is no longer attached to assets, which do get a working globalId. Found while live-testing this release against a headless 6000.6 editor.
- (plugin 0.11.0) `reflect get_member` now finds private members declared on base classes. When it can't find the member it returns `OBJECT_NOT_FOUND` with a did-you-mean.
- **Outdated embedded copies are reported and can be upgraded (server 2.9.0).** `unity_install_package` deliberately keeps an embedded plugin under `Packages/`, but it never compared that copy's version against the bundled plugin, so a project could sit on plugin 0.6.1 under server 2.8.0 with no hint. It now warns when the embedded copy is older, and `updateEmbedded:true` replaces it with the bundled plugin, deleting files the new version dropped. A copy under git is overwritten in place; otherwise the old one goes to `.unity-mcp-backups/`. A junction/symlink is refused, because writing through it would rewrite someone's checkout. `unity_doctor`'s `package-installed` check warns about the same gap, and it no longer reports an embedded package with no manifest entry as missing. The result carries `embeddedPackage {previousVersion, version, updated, backupDir?}`.
- (server 2.9.0) SKILL.md: a console PASS line is valid evidence only when it is read through the `afterIndex` cursor. A whole-console substring match finds the PASS line of the previous run.
- **Registry and embedded installs are recognised.** `unity_get_status` only counted a `file:` path to this clone or the GitHub URL as installed. So a project that pins the plugin from a scoped registry (`"com.mcp.unity-mcp": "0.10.1"`) or embeds it under `Packages/` was told to run `unity_install_package`, and that call rewrote the pin into a `file:` path that no other checkout or CI machine can resolve. Status now reports `installedPackageSource` (`local | github | registry | embedded | other`). Without an explicit `source`, `unity_install_package` keeps a registry pin or an embedded copy and only refreshes the editor setup; an explicit `source` still replaces the pin, with a warning.
- A misspelled `action` (or any declared enum value) used to fall through to each tool's own `Unknown action` string; it is now a uniform `INVALID_ARGS` with the allowed values and a suggestion, before the tool runs.
- Skill delivery for single-file hosts is no longer a special case for Cursor only: `installSkillForHost` renders through `renderHostSkillFile`, which is what lets Kiro steering (and any future single-file host) work without copying a directory into a file path.

- **Editor config was being written to a directory no editor reads.** `unity_install_package` put `.vscode/mcp.json` inside the *Unity project* folder, but a Unity project is very often a subfolder of the repo — and every host reads its config from the folder it opened. The file was written, nothing errored, and it was simply never loaded; the doctor check that should have caught it was `status: "info"` with the excuse "may be configured elsewhere", so it could never fail. Config now goes to the nearest ancestor `.git` root when that differs from the Unity project, `UNITY_PROJECT_PATH` in the written entry keeps the bridge pointed at the right project, and a new doctor check warns when a stale config is found at the old location.
- **A config file written by following our own documentation was rejected.** `readJsonFile` was a bare `JSON.parse`, but the install guide presents the config as a ```jsonc block with seven `//` comments — VS Code documents `mcp.json` as JSONC. The result: `updateWorkspaceMcpConfig` bailed into a warning buried in an array, and `unity_get_status` / `unity_doctor` reported "not configured" forever on a correctly configured machine. Host config files are now parsed with a string- and escape-aware JSONC scanner (`{"url":"https://x"}` survives; so does `"a \" // b"`), and trailing commas and a BOM are tolerated. `Packages/manifest.json` is still parsed strictly — that one really is strict JSON.
- **Re-installing discarded whatever the user had added.** The server entry was assigned, not merged, so a hand-set `cwd`, `UNITY_MCP_DISABLED_TOOLS` or `${input:…}` wiring was silently dropped on every run. Entries are now merged (ours wins on conflict, everything else survives), and an existing `unity-mcp` entry pointing at a *different* install is left alone with a warning unless `force: true` — that is somebody's working setup.
- **The "already configured" check reported false for the config the install guide tells users to write.** It exact-matched one `args` element against an absolute path, so the documented `cwd` + relative-args form never matched — which, combined with the clobbering above, meant a correct hand-written config was overwritten on every install. The check now recognizes the absolute form, the `cwd` form and an unexpanded `${userHome}`, and compares case-insensitively (this repo is Windows-primary, where `C:\Users` and `c:\users` are the same path). Re-running is now a genuine no-op: identical output is not written at all.
- Skill installation copied directory entries one file at a time, which threw `EISDIR` on any subdirectory — swallowed into a warning, and harmless only because the skill happens to be a single flat file today. It copies recursively now.
- Comments cannot survive a `JSON.stringify` rewrite, so when an existing config had them the original is copied to `<path>.bak` and the tool says so, rather than quietly discarding a user's annotations.
- **The test suite was never running in CI** — the workflow ran `tsc --noEmit` only, and none of the config-writing code was covered or even exported. A typechecker will happily pass a version that writes the wrong JSON key or drops config in the wrong directory. `npm test` now runs in CI, and 39 new tests cover JSONC parsing, per-host key selection, merge preservation, idempotency, detection precedence, host-root resolution, and a backward-compatibility guard asserting that an install with no `hosts` argument still configures VS Code and touches nothing else.

- **The `Unity.exe` process check could flash a console window.** `isUnityProcessRunning()` ran `tasklist` without `windowsHide` — the one spawn in the package that did not pass it. A console child of a console-less parent (an MCP host) gets its own console window, and a window appearing is enough to knock an exclusive-fullscreen app out of the foreground. Plausible as a second source of the focus complaints above, not confirmed; hidden now regardless, and (see above) no longer run on every reconnect.
- **The compile nudge could poke the editor forever.** Reconnect backoff tops out at 30s and retries for the lifetime of the process, and every failed attempt emitted `reconnect_failed`, so the nudge fired every ~30s indefinitely — its only guards were an 8s throttle and `isUnityProcessRunning()`, which matches *any* `Unity.exe`, not the right one, and says nothing about whether a compile is even pending. A bridge that is down for a structural reason (plugin missing from the project that is actually open, stale port file, dead plugin server) therefore produced an endless nudge loop long after nudging could help. It is now capped at 4 attempts per outage, with one explanatory log line on giving up, and re-armed on the next successful connection.
- **Unity no longer un-maximizes and snaps back to its restored window size after MCP commands.** The reconnect focus nudge (which at the time fired every 8s while the bridge was down and Unity still running — i.e. through every compile/domain reload a tool call triggers; it no longer focuses at all, see above) called `ShowWindowAsync(hWnd, SW_RESTORE)` unconditionally. On a window that is not minimized, `SW_RESTORE` also *un*-maximizes it, dropping a maximized editor back to its saved restored rect over and over. It is now gated on `IsIconic`: minimized windows are restored, everything else keeps its geometry and is only brought to the foreground. `unity_focus_editor` reports `restoredFromMinimized` so the distinction is visible.
- **Live-verified against Unity 6.3 (6000.3.12f1) on Windows** — the watchdog's core assumption had never been checked against a real dialog. Raised a real `EditorUtility.DisplayDialogComplex` prompt in a live editor over the bridge and confirmed end to end: it IS a native `#32770` whose owner window is disabled (so detection fires, and Unity's own "Reloading Domain" progress dialog correctly does not); the plugin published `blocked` into the port file while wedged; `PostMessage(BM_CLICK)` closed it within 100ms; and the blocked `run_command` then returned `2` — the exact button clicked — proving a queued call resumes by itself with the right answer delivered to Unity's API.
- **A fresh client could not connect at all while the editor was blocked** — the case the whole feature exists for. The handshake builds its tool metadata on the main thread, so with a modal up it never completed and never closed, and each reconnect attempt burned one of the eight `MaxClients` slots until the server refused every further connection (`Rejected client: active client limit (8) reached`, reproduced live as an immediate `ECONNRESET`). The handshake now waits at most 3s for metadata and otherwise completes with `toolsError: true` — a degraded but usable connection that main-thread-free tools run on, and that the bridge already knew how to accept. This bug predates the feature; it would also have hit any reconnect during a long import or bake.
- **The message body was never being read**: Unity puts it in an `Edit` control (ctrlId 1019), not a `Static`, so `message` came back empty — which also blinded the text-based classification of the "modified externally" prompt (the pre-existing watchdog had this bug too, visible as a truncated `blocked` string). Both control classes are read now, with CRLF normalized, and `paths` extraction works against the real dialog.
- Buttons are now sorted by screen position so `index` is reading order. On this dialog the child-window order happens to match, so the sort changes nothing there; it is insurance for dialogs where the two diverge. Worth knowing how Unity actually lays that prompt out: **Cancel sits in the middle**, Don't Save on the right — position implies nothing about intent, so read the labels.
- Measured control ids settle the "just use the Win32 ids" idea for good: `Save = 1 (IDOK)`, `Don't Save = 2 (IDCANCEL)`, `Cancel = 3 (IDABORT)` — they are `DisplayDialogComplex`'s parameter slots, not meanings, so the textbook reading of id 2 as "cancel" would discard the user's work. Ids are reported, never interpreted. `isDefault` follows keyboard focus rather than being fixed by the dialog (the same prompt reported no default from outside the process and Save as default in-process), so it is informational only.
- Verified after the fixes, end to end on the live editor: with a modal blocking the main thread, a NEWLY opened connection completed its handshake in 3.0s, `manage_dialog get` returned the title, the body text, `paths: ["Assets/Scenes/Probe.unity"]` and all three buttons with roles, and `answer {buttonIndex: 2}` closed it — with Unity's own `DisplayDialogComplex` return value recorded out-of-band as `1`, its "cancel" parameter slot, i.e. exactly the "Don't Save" button that index addressed.
- Two concurrency defects found by review: the watchdog's periodic `Timer` could re-enter itself and post two clicks for one dialog (guarded now), and `ToolRegistry` rebuilt its tool dictionary in place, which a `MainThreadFree` tool executing on a request thread could read mid-rebuild during an assembly reload (built into a local and swapped by reference now).

### Security
- Dependency updates for the open Dependabot alerts: `fast-uri`, `hono`, `ip-address`, `qs`.

## Private 2.4.0 — 2026-08-02

Unity package 0.6.0, then 0.6.1.

### Fixed — Unity package 0.6.1
Plugin 0.6.1. Domain reloads polluted editor error capture.
- **`[UnityMCP] Client disconnected` spam during domain reloads is gone.** Stop() (beforeAssemblyReload) aborts every client socket at once; each read loop then logged the expected `IOException` — and even at info severity the attached stack trace contained "IOException"/"Exception" frames that tripped substring-based console-error classifiers (one project's scene smoke runner counts `mode & 1 || message.Contains("Exception")…`), flipping fully passing runs to `passed: false`. Teardown-era disconnects are now silent (only logged while the server is still running, and then via `LogOption.NoStacktrace`); `OperationCanceledException` is swallowed as routine.
- Background/request observers likewise downgrade expected teardown faults (`IOException`, `SocketException`, `ObjectDisposedException`, OCE) from `LogError` to a stack-trace-free info line — a client going away during a reload is normal, not an error.
- Live-verified: console clear → forced script reload → zero `[UnityMCP]` disconnect entries captured (previously 5+ per reload, one per connected client).

### Added — Unity package 0.6.0
Server 2.4.0, plugin 0.6.0. Ships a client-side cancel affordance for long-running calls.
- **New `unity_cancel` tool + `cancel` protocol frame.** `unity_cancel` without args lists every in-flight tool call (id, tool, elapsed, last heartbeat); with `requestId` it sends `{"type":"cancel","targetId"}` to the editor. Only requests still QUEUED for the main thread are canceled (`status: "canceled"` — the tool never ran, and the original call fails fast with an explicit "did NOT run" error). Work that already started runs to completion (`already_running` — Unity's main thread cannot be aborted safely); completed requests report `already_completed` and keep their replay-cached response. Because cancellation typically comes from a *second* connection (the first is blocked awaiting the result), the editor resolves targets via the shared in-flight map, so any client can cancel any client's queued call.
- Bridge additions: `UnityBridge.cancelRequest(targetId)` and `listPendingToolCalls()` (working heartbeats now feed each pending call's `lastHeartbeatElapsedMs`).
- Plugin: `InFlightToolCall` gained a lock-free Pending→Executing/Canceled state machine (`Interlocked.CompareExchange`) so a cancel that loses the race to execution is reported honestly instead of pretending the work stopped.

### Fixed — Unity package 0.6.0
- **The whole network stack silently ran on the Unity main thread.** `AcceptClientsAsync` was launched from the main thread, so every `await` continuation in the accept/read/write chain posted back through Unity's SynchronizationContext — while a tool blocked the main thread, the editor could not even *read* new frames (a ping during a 6 s `Thread.Sleep` took 5.4 s to answer; a cancel could never arrive in time, and heartbeats for *other* concurrent calls stalled too). The listener now starts via `Task.Run` (thread pool, null context); main-thread work keeps going through the explicit queue. Cancel frames, pings, and heartbeats now flow while the main thread is busy — live-verified: a queued call behind an 8 s blocker was canceled (`canceled`, tool never ran), the executing blocker honestly reported `already_running` and ran to completion.

## Private 2.3.2 — 2026-08-02

Unity package 0.5.3 (unchanged).

### Fixed
Server 2.3.2. Cleared the three "pre-existing" test failures — one of which was a real wrong-editor bug, not flake.
- **An explicit `UNITY_PROJECT_PATH` could silently attach to the WRONG editor.** The zero-config "sole fresh instance" shortcut won even when the only live editor served a *different* project — the dead-pid test's bridge was observed connecting to the unrelated live SpaceGame editor. An explicit project scope now refuses a sole instance whose advertised project differs (actionable "serves a different project" error); port files without a `project` field keep the benefit of the doubt, and the zero-config case without an explicit scope is unchanged. Regression test added.
- `selectPortFileCandidate` mangled the reported project path on Windows (`path.resolve` turned `/work/other` into `c:\work\other`) — ambiguity messages now show the raw configured path.
- Test-only: the heartbeat test server raced a write against socket teardown, dying with an uncaught `ECONNRESET`.

56/56 tests pass (previously 53/56 with the three above failing).

## Private 2.3.1 — 2026-08-02

Unity package 0.5.3.

### Fixed
Second feedback tranche (server 2.3.1, plugin 0.5.3). Live-verified against Unity 6000.4.6f1.
- **`read_console` classified every entry as `type: "log"`.** The old check tested `mode & 1` (only `Mode.Error`) — but `Debug.LogError` sets `ScriptingError` (1<<8) and compiler errors `ScriptCompileError` (1<<11), so `types:["error"]` filtered nothing. Now classifies against Unity's full ConsoleWindow mode bitmask (errors, warnings, asserts) with an ` error CS`/` warning CS` text fallback, and the `types` array param is honoured as a first-class filter alias.
- **`read_console` gains `afterIndex`/`lastIndex`.** Entries carry a monotonic console index; snapshot `lastIndex` before an action and pass `afterIndex` to read only what THAT action logged — "did MY invocation log this?" is now answerable without clearing the console.
- **`run_command` exceptions now carry real line numbers.** Snippets compile with `/debug:portable`; the PDB is loaded alongside the assembly (`Assembly.Load(asm, pdb)`), so a NullReference/InvalidCast in a 170-line `codePath` snippet reports `McpCommand.cs:line N` instead of an IL offset against an assembly GUID. Wrapper-mode traces are additionally remapped to snippet-relative lines (same `[line is snippet-relative]` marker as compile errors).
- **Play mode no longer masquerades as a hung compile.** `manage_editor is_compiling` now reports `isPlaying: true` plus an explicit "compilation is DEFERRED until play mode exits" note when play mode is blocking compilation.
- **`execute_menu_item` async-completion gap (4/4 repro, highest-value fix).** The response now carries `completion: "invoked"` and a note that async runners may still be going; for menu items that drive play mode, `waitForPlayModeExit: true` (+ `timeoutSeconds`) blocks until play mode has been entered and exited — `completion: "play_mode_exited"` means the runner actually finished, so the immediate artifact/console read is no longer a lie.
- **No-op edit no longer reads as a successful compile.** `compilation: {compiled: false, success: true}` now includes an explicit note that NOTHING was compiled and the previously loaded assemblies are still live (this silently poisoned a full mutation-testing round). A failed compile (`compiled: true, success: false`) likewise states that the last good assembly remains loaded.
- **Stale port files (recurring, the most common bridge failure).** Fixed on both sides: the plugin deletes its port file on `EditorApplication.quitting` (a plain quit never runs the assembly-reload cleanup path), and the TS bridge now DELETES any port file whose recorded pid is dead during scanning (logging `stale port file for dead pid N — deleted`) instead of merely skipping it — a dead editor's file whose port was reused by a live editor caused wrong-token handshake HANGS.
- **`working` heartbeat frames now include `elapsedMs`**, so long-running `run_command` calls show progress on the wire instead of indistinguishable keepalives.
- **`apply_text_edits` no longer rewrites CRLF files as LF.** The dominant line ending of the original content is detected and restored on write (matching `edit_script`'s behaviour), so single-line edits stay byte-identical outside the edited range instead of churning every line's EOL.

### Changed
- SKILL.md: corrected the escape-hatch ladder (the `src/cli.ts` CLI exists again since 2.3.0 — the interim "no cli.ts" text is gone), documented the hand-rolled NDJSON client protocol details (unique `id` per request, skipping `working` frames, `ECONNREFUSED` after a successful compile is normal — retry with a re-read port file/token), and noted the new automatic stale-port-file cleanup.
- SKILL.md: new "Reflection idioms" (internal types via `Type.GetType("Ns.T, Assembly-CSharp-Editor")`, explicit-signature `GetMethod` to avoid bare `AmbiguousMatchException`, serialized names ≠ inspector labels) and "Editor-mode testing idioms" (`LoadPrefabContents` → `SaveAsPrefabAsset` for prefab assets, `CharacterController.Move` edit-mode testing with the mandatory `enabled=false` position reset, probing across renderer bounds instead of a single lane) sections.
- SKILL.md: documented the compile-state traps (failed compile leaves the old assembly live; `compiled:false` means nothing compiled), `execute_menu_item` invoked-vs-finished semantics with the `waitForPlayModeExit`/`is_playing` guidance, and the `lastIndex`/`afterIndex` console-attribution pattern.

## Private 2.3.0 — 2026-07-25

Unity package 0.5.2.

### Fixed
Multi-editor and client-robustness tranche (server 2.3.0, plugin 0.5.2). Live-verified with two editors running side by side (6000.4.6f1 + 6000.5.4f1).
- **Stale port file made the bridge send a dead session's token to a healthy editor.** `readPortFile()` had two paths and only the scan checked freshness — the project-specific file (`unity-mcp.{hash}.port`) was trusted blindly. When its editor exited without cleanup, another editor typically inherited the port (the plugin falls back 52719 → 52720 → …), so the bridge connected to the *wrong, live* editor with the *dead* editor's token and was rejected with `Handshake: token mismatch`. Both paths now share one freshness-checked `readFreshPortFile()`. `pidAlive()` additionally treats `EPERM` as alive (process owned by another user).
- **`unity_open_project` could not open a second project.** It aborted on *any* running Unity process, which contradicted the per-project port-file design: with one editor open, no other project could ever be launched. It now only skips when *that* project is already open, detected via a matching port file, with a `Temp/UnityLockfile` fallback that is trusted only while a Unity process is alive (so a crashed editor's leftover lockfile cannot wedge you out).
- **`run_command` on Unity 6000.5**: the .NET SDK moved again, to `Contents/Resources/Scripting/DotNetSdk/sdk/<ver>/Roslyn/bincore/csc.dll` with a sibling `dotnet`. Every known layout (full-SDK and `DotNetSdkRoslyn`) is now probed under both `Contents/` and `Contents/Resources/Scripting/`.

### Added
Escape hatches for MCP clients that hide, truncate or disable tools (VS Code does this, especially right after the plugin recompiles and the tool set changes).
- **`unity_list_tools`** now returns the authoritative live list of *both* local and Unity tools, each tagged with its `source`, plus `includeSchemas` and `filter` options. It no longer fails when the bridge is down — local tools are always listed.
- **`unity_call {tool, params}`** resolves local tools too (not just Unity ones) and accepts bare or `unity_`-prefixed names, so any tool can be invoked regardless of the client's tool list.
- **`unity://server/tools` resource**: the same catalog exposed through the MCP *resources* capability, which clients govern separately from tools — it survives when the tool list does not.
- **`src/cli.ts` — an out-of-band CLI that bypasses MCP entirely** (`npm run cli`), sharing the server's bridge and local-tool code: `list [--filter] [--schemas]`, `call <tool> '<json>'`, `doctor`, `editors`. Supports `--project <path>` (either side of the command) to pick between concurrent editors, and honours `UNITY_MCP_DISABLED_TOOLS`. Local tools now wait for the background connect first, so `unity_get_status`/`unity_doctor` no longer report a disconnected bridge spuriously.
- SKILL.md gains golden rules #7 (a "tool disabled" message is usually the client, not the server — with a 4-step recovery ladder) and #8 (several editors can be live; always scope which one you mean).

## Private 2.2.1 — 2026-07-23

Unity package 0.5.1.

### Fixed
Feedback tranche (server 2.2.1 / plugin 0.5.1). All fixes live-verified against Unity 6000.4.6f1.
- **Stale "Already in Play mode" replay after a custom play-test tool** (medium, ~100% repro): the replay-cache's SessionState persist was scheduled onto the main-thread queue, which a play-mode/compile domain reload cancels — so the post-reload retry found an empty cache and **re-executed** the tool (the second run then saw play mode already active). `CommandReplayCache` now tracks scheduled-but-unrun persists and `MCPServer.Stop()` flushes them synchronously from `beforeAssemblyReload`, so a response cached just before a reload survives into the next domain and the retry replays it instead of re-running the tool.
- **`run_command` snippet mode: leading `using` directives now hoisted** out of the generated method body (C# forbids them there) instead of failing with a misleading CS error and forcing `raw:true`; compiler error lines are now remapped to **snippet-relative** line/column (with a `[line is snippet-relative]` marker) instead of pointing into the generated wrapper.
- **`run_command` exception now surfaces console errors** captured during execution in a `consoleErrors` field — e.g. AddComponent of an `Editor/`-folder script logs "it is an editor script" to the console while the thrown exception is a misleading downstream null-ref; the real cause is no longer buried.
- **`read_console` `excludeCompileTimings`** (default true): drops IL2CPP/Burst `Timings:` / "While compiling job:" dumps that Unity mislabels as errors after a domain reload; reports how many were excluded.
- **`manage_script` DX:** accepts the common-mistake `contents` alias for `content` (error names the key when ambiguous); warns when a new script resolves into a top-level `Assets/` folder that contains no other `.cs` (likely-wrong path, lists existing code roots); `delete` now removes now-empty directories upward and reports `removedEmptyDirectories`.
- **`apply_text_edits` single-line-insert duplication:** covered by the replay-persist fix (the duplicate block was a re-execution after a lost persist) plus the existing `start == end` idempotency guard.

## Private 2.2.0 — 2026-07-23

Unity package 0.5.0.

### Security
- `@hono/node-server` < 2.0.5 (Windows path traversal in serve-static, via @modelcontextprotocol/sdk): pinned to ^2.0.5 through `overrides`.
- `fast-uri` / `body-parser` transitive vulns: lockfile refresh via `npm audit fix`.

### Added
Feature tranche inspired by the official Unity CLI announcement
(https://unity.com/blog/meet-the-unity-cli). Server 2.2.0, plugin 0.5.0.
- `run_command` accepts `codePath` (absolute path to a `.cs` file, read verbatim) as an alternative to inline `code` — the eval_file equivalent that sidesteps string-escaping mangling for longer snippets. Keep the file outside `Assets/`.
- `unity_doctor` (TS-side): active end-to-end diagnosis — installed editors, official CLI presence, Unity process, port-file discovery, project scoping (UNITY_PROJECT_PATH vs live port files), blocked-editor detection, compile errors from Editor.log, live bridge ping with round-trip time, package installation and workspace MCP config. Every failing check ships a concrete fix.
- `unity_list_editors` (TS-side): installed editor versions via `unity editors --format json` when the official Unity CLI is present, falling back to a Unity Hub directory scan.
- `unity_cli` (TS-side): thin wrapper around the official `unity` binary (execFile, no shell) for editor installs, module management, auth and licensing; honors `UNITY_CLI_PATH`, surfaces the CLI's exit-code contract (0/1/130) and auto-parses JSON output.
- Player runtime bridge (mirrors `com.unity.pipeline`'s dev-Player API): new `UnityMCP.Runtime` assembly with `PlayerBridge` — a loopback-only NDJSON server that auto-starts in Development Builds only (`DEVELOPMENT_BUILD && !UNITY_EDITOR` + `Debug.isDebugBuild`), token-gated via `unity-mcp-player.{hash}.port` discovery files (live-pid checked), with a main-thread command pump, a 1000-entry threaded log ring buffer, and built-in `player_info` / `player_logs` commands. Projects add their own commands with `[MCPPlayerCommand]` on static methods (auto-discovered, Unity's `[CliCommand]` idea).
- `unity_list_players` / `unity_player_command` (TS-side): discover running dev players (product/platform/commands) and invoke commands with product-based disambiguation; short-lived per-call connections since dev players restart constantly.
- `MiniJSON` moved to the shared `UnityMCP.Runtime` assembly (same `UnityMCP` namespace, GUID preserved via `git mv`) so Editor and Player code share one serializer.
- Tests: 10 new Node tests for the player bridge (protocol handshake against a fake player, command invocation/error paths, token rejection, selection logic) — 50 total, the 2 pre-existing unrelated failures on main are unchanged.

## Private 2.1.0 — 2026-07-21

Unity package 0.4.0.

### Added
Hardening tranche informed by a deep-dive comparison against CoplayDev/unity-mcp (beta @ bd72241). Server 2.1.0, plugin 0.4.0.
- Path containment: new `ProjectPathResolver` (canonical-boundary checks, traversal/NUL/rooted rejection, reparse-point-safe enumeration, Ordinal comparisons off-Windows) now guards all script/asset file access.
- Transport & resource limits: raw-byte `BoundedLineReader` (4 MiB request lines, strict UTF-8), max 8 clients / 32 concurrent requests / 128 queued main-thread actions with backpressure; TS side enforces 4 MiB outbound / 64 MiB inbound frames and a 10-minute absolute request deadline (heartbeats only reset inactivity).
- Domain-reload correctness: SHA-256-signed replay cache (memory-authoritative, main-thread `SessionState` persistence) plus in-flight dedup means a client retry after a reload replays the original result instead of re-executing the mutation; transient queue-full/cancel errors are never cached.
- Tool metadata: full-metadata change detection (canonical signature hash) with `listChanged` notifications; `toolsError` welcome flag so a failed metadata fetch is not mistaken for "cache current".
- MCP tool annotations (`readOnlyHint`/`destructiveHint`) on 17 tools, passed through to clients.
- SHA-256 edit preconditions: `manage_script read` returns `sha256`; `edit_script`/`apply_text_edits` accept `expectedSha256` to guard concurrent edits (waived on idempotent post-reload retries).
- Paging: `manage_script read` (`startLine`/`lineCount`) and `list` (`page`/`pageSize`); `get_hierarchy` (`maxDepth`, root paging); `unity://scene/hierarchy` query params. Legacy calls unchanged.
- Tool controls: `UNITY_MCP_DISABLED_TOOLS` env denylist enforced on all dispatch paths; warning for uninvocable `unity_`-prefixed tool names.
- Five new tools closing the content-creation gap vs CoplayDev/unity-mcp: `manage_material` (create/inspect/set properties/assign to renderers), `manage_texture` (procedural PNG/sprite generation — 9 patterns — plus TextureImporter settings), `manage_probuilder` (reflection-based 3D modeling: parametric shapes, face extrude/delete, per-face materials, mesh conversion; needs `com.unity.probuilder`, no hard dependency), `reflect` (live C# API verification: type/member signatures, search — use before `run_command`), `unity_docs` (version-matched Unity ScriptReference fetch, TS-side). All verified live against Unity 6000.4.
- Tests: 29 Node tests (`npm test`) for framing, signatures, bridge lifecycle, deadlines, denylist; new C# EditMode NUnit suite for `ProjectPathResolver`, `BoundedLineReader`, `CommandReplayCache` — 34 tests run live on Unity 6000.4 (32 pass, 2 Windows-only skips), `.meta` files generated.

### Fixed
- Oversized outbound tool call no longer permanently bricks the bridge (per-request rejection instead of protocol failure).
- Ambiguous multi-instance port selection now rejects promptly with an actionable message instead of timing out with "is Unity running?".
- Inbound NDJSON buffering is now incremental (O(chunk)); large frames no longer stall the event loop quadratically.
- Editor.log tail read can no longer leak uninitialized buffer memory on short reads; queue-length counter can no longer transiently over-report and cause false queue-full errors.
- Deprecation-warning cleanup (`NamedBuildTarget`, version-gated `FindObjectsByType`, `EntityId` pragma): the plugin now compiles with zero warnings on Unity 6000.4.
- `run_tests` silently ran 0 tests: TestRunnerApi `Filter` members are public fields, not properties — reflection via `GetProperty` no-opped, leaving an empty filter that "passed" without running anything. Now set via `GetField`.
- `run_command` Roslyn probe now covers the Unity 6000.4 layout (`Contents/Resources/Scripting/DotNetSdkRoslyn` + `NetCoreRuntime`), found live when the older probe paths all missed.

## Private 2.0.2 — 2026-07-14

Unity package 0.3.2 to 0.3.7. Server 2.0.2 shipped on 2026-07-06 with package 0.3.2; the package updates below followed until 2026-07-14.

### Added — Unity package 0.3.7 (2026-07-14)
- Modal-dialog watchdog: a native modal dialog (e.g. Unity's "Scene(s) have been modified externally — Reload?") blocks the editor main thread, so queued MCP tool calls stalled forever while the bridge looked healthy (port file + heartbeats come from background threads). New `EditorModalWatchdog` (Windows) detects a true modal (visible `#32770` dialog whose owner window is disabled), logs it, and auto-dismisses whitelisted known-safe prompts — currently only the "modified externally / changed on disk" reload prompt, answered with **Reload** (disk wins, matching the git-driven agent workflow). `MainThreadPump` additionally flags a generic main-thread stall (posted drain not executed >5s while work is pending), catching hangs that aren't a recognizable dialog. Plugin 0.3.7.
- Blocked-editor surfacing: the port file gains a `blocked` field (written from a timer thread, so it stays fresh during the hang); `unity_get_status` reports `editorBlocked` + an actionable status; and in-flight requests fail fast after ~15s of continuous blockage with an error explaining that the request is still queued in Unity (do NOT blindly retry) and that a human may need to dismiss the dialog.

### Fixed — Unity package 0.3.6 (2026-07-14)
- `apply_text_edits` could apply an edit twice (duplicate edit entry or client retry after a timeout), inserting the block a second time whenever `newText` began with the original line — producing CS0102 "already contains a definition" cascades. Now an idempotency guard detects that the file already contains exactly `newText` at the target range and skips, reported as `alreadyApplied` in the response. Plugin 0.3.6.

### Fixed — Unity package 0.3.5 (2026-07-07)
- `manage_editor is_playing` raced play-mode transitions: after `stop`, agents saw `isPlaying:false` while `EditorApplication.isPlaying` still read `true`, then "Already in Play mode" errors on the next play call. `is_playing` now returns `inTransition` (via `isPlayingOrWillChangePlaymode`) plus a poll-again note during transitions, and `play`/`stop` responses explain the asynchronous transition and what to wait for. Plugin 0.3.5.

### Changed — Unity package 0.3.4 (2026-07-06)
- `run_command` `code` param description now warns against escaped double-quotes inside interpolated strings (`$"...\"...\""`) — they can arrive mangled through the bridge and produce cascades of CS1003/CS1073 syntax errors; recommends plain concatenation for quoted output. Plugin 0.3.4.
- `run_command` CS1061 extension-method compile errors now append an inline hint pointing at the `usings` param (e.g. `["UnityEngine.UIElements"]` for UQuery) — the raw error reads like a missing-type problem and agents kept mis-diagnosing it.

### Fixed — Unity package 0.3.3 (2026-07-06)
- **`camera_capture includeUI:true` NRE'd on every call**: `ScreenCapture.CaptureScreenshotAsTexture` only works during frame rendering — from a bridge command (between frames) it returns garbage/throws. Rewritten as an async queue-and-poll around `ScreenCapture.CaptureScreenshot(path)`: requests the grab, waits for the file (10 s cap with an actionable timeout message), then returns it inline or via `outputPath`. (ViewTools.cs)
- **`manage_editor refresh_assets` was a silent no-op for stale assemblies**: it now awaits any compilation the refresh triggers (via CompilationWaiter) and reports `compiled`/`success`/`errors`/`warnings`; when no compile starts it says so and points at `manage_script`/`edit_script` for externally created files. In play mode it refreshes without compiling and notes why. (EditorTools.cs)

### Added — Unity package 0.3.3 (2026-07-06)
- `run_command` snippet mode gained a `usings` param (e.g. `["UnityEngine.UIElements"]`) so extension methods like UQuery's `root.Q<T>()` resolve; the tool description documents the caveat. (RunCommandTools.cs)

### Fixed — Unity package 0.3.2 (2026-07-06)
- **`camera_capture` can now capture UI Toolkit / overlay UI**: new `includeUI` option (game view, play mode) switches to a `ScreenCapture`-based composited grab at native resolution — the plain camera render never includes overlay panels, which made runtime-UI verification impossible. The limitation is now documented in the tool description. (ViewTools.cs)
- **`camera_capture` honors `outputPath`**: previously accepted-but-ignored; now writes the PNG to disk and skips the inline base64 (smaller responses). (ViewTools.cs)
- **`unity_get_status` compile errors deduped and staleness-flagged**: Editor.log repeats each diagnostic ~3x — now deduped; and since the list reflects the *last* compilation, a `compileErrorsNote` explains it may be stale after out-of-band file edits (fix: `manage_editor refresh_assets`). (local-tools.ts)

### Added — Unity package 0.3.2 (2026-07-06)
- `read_console` payload guards: `maxCharsPerEntry` (default 2000, 0 = unlimited) truncates huge editor blobs like `Timings:` dumps that survive stack-trace stripping; `contains` filters entries by case-insensitive substring and scans the whole console for the last N matches — fishing your own `[Tag]` logs out of editor spam is now one call. (EditorTools.cs)

## Private 2.0.1 — 2026-07-04

Unity package 0.3.1.

Field-feedback fixes for unity-mcp from a real multi-agent production session: the handshake failed silently when `UNITY_PROJECT_PATH` wasn't configured, `run_command` was broken on editors without a bundled .NET SDK, and `read_console` flooded the context with stack traces.

### Fixed
- **Bridge auto-discovers port files.** When `UNITY_PROJECT_PATH`/`projectPath` is not set (or the direct port file is missing), the bridge now scans the temp dir for all `unity-mcp*.port` files, filters to live ones (running pid or fresh mtime), and picks the single live session — or matches by project path against cwd when several editors run. Previously the bridge fell back to a generic port file, sent an empty handshake token, and failed with an opaque disconnect. (unity-bridge.ts)
- **`run_command` works on editors without `Data/DotNetSdk/sdk`** (e.g. 6000.4.x, 2022.x): the compiler lookup now also probes `Data/DotNetSdkRoslyn/csc.dll` + `Data/NetCoreRuntime/dotnet`. On failure the error lists every probed path and suggests the temp-script + menu-item workaround instead of the bare "Bundled Roslyn compiler not found". (RunCommandTools.cs)

### Added
- `unity_install_package` writes `env.UNITY_PROJECT_PATH` into the generated `.vscode/mcp.json` server entry, so the bridge reads the correct project-hashed port file (and its token) without relying on the scan fallback. (local-tools.ts)
- `unity_get_status` distinguishes "Unity still loading" from "plugin up but bridge misconfigured": when a fresh port file exists while the bridge is disconnected, the status reports the live sessions (`livePortFiles`) and flags a project mismatch against the bridge's configured path. (local-tools.ts)
- Plugin handshake mismatch warning now explains the likely cause when the client token is empty (bridge didn't read this session's port file) and prints the expected port-file path. (MCPServer.cs)
- `read_console` gained `stripStackTraces` (default **true**): entries keep only the message lines, cutting trace frames — 15 entries previously produced ~87 KB of payload. Pass `stripStackTraces: false` for full traces. (EditorTools.cs)

### Added — tool surface for subagents/workers
Subagents only get the tools listed in their `.agent.md` `tools:` frontmatter — MCP servers are never inherited from the parent session. A worker spawned for Unity work with the stock agent failed at the first `unity_*` call. Fixes:
- unity-mcp ships a bundled `agents/UnityWorker.agent.md` (tools include `unity-mcp/*`); `unity_install_package` copies it into the project's `.github/agents/` (new `installWorkerAgent` option, default true, never overwrites an existing file).
- unity-mcp SKILL.md: golden rule about spawning Unity work via an MCP-enabled agent.

## Private 2.0.0 — 2026-07-02

Unity package 0.3.0.

Next-gen unity-mcp, informed by an analysis of Unity's own AI Assistant (com.unity.ai.assistant): focus-independent operation, compile-aware script editing, arbitrary C# execution, and a zero-friction authenticated handshake. Server `2.0.0`, editor plugin `0.3.0`.

### Breaking
- New wire protocol: the first message on a bridge connection must be a `hello` handshake carrying the session token from the port-discovery file; Unity replies with a `welcome` that includes the tool metadata. Old TS servers cannot talk to new plugins (and vice versa) — update both sides together and reload the MCP server.
- The port-discovery file (`%TEMP%/unity-mcp.<hash>.port`) is now JSON `{port, token, pid, project}` instead of a bare port number.

### Added
- `run_command` — compile and execute arbitrary C# in the editor (out-of-process Roslyn, in-memory assembly load). Wraps changes in an Undo group, captures `Debug.Log` output, returns the expression result; `raw` mode for full type definitions.
- `edit_script` — string-replacement script editing with whitespace-tolerant fuzzy matching, indentation adaptation, and `expectedOccurrences`. C# edits wait for compilation and report compiler errors inline.
- Compile-and-wait for all script mutations (`manage_script` create/update, `apply_text_edits`, `edit_script`): the response includes `compilation: {compiled, success, errors?, warnings?}` — no console polling needed.
- `get_object_data` — SerializedObject dump of any object by instanceId or asset path, with `propertyPath` drill-down and component retargeting.
- `find_scene_objects` — scene queries via Unity Search syntax (`t:Light`, wildcards, refs) with a hierarchy tree rendering and pagination.
- `capture_multi_angle` — one PNG with four framed views (isometric, front, top, right) of the scene or specific objects, plus framing metadata for spatial reasoning.
- `unity_list_tools` + `unity_call` passthrough tools — always registered, so newly added Unity tools are discoverable and callable even when the MCP client's session still holds an older tool list.
- Session-token authentication with zero setup: a per-session random token is exchanged via the user-private temp file; foreign local processes can no longer connect. Wrong tokens are rejected without leaking data.
- Eager tool discovery: the `welcome` handshake delivers the full tool metadata (skipped when the client's cached `toolsHash` is current) — no discovery round-trip.
- Request replay cache: tool calls carry unique ids; retries after a dropped connection replay the completed response instead of re-executing (idempotent retries across domain reloads).
- Bundled agent skill (`skills/unity-mcp/SKILL.md`) with Unity workflow guidance; `unity_install_package` copies it into the project's `.github/skills/` automatically (opt-out via `installAgentSkill: false`).

### Changed
- Focus-independent execution: a main-thread pump (timer + `SynchronizationContext` + player-loop nudge + Win32 `PostMessage` wake) keeps tool calls, compiles, and responses flowing while the editor is unfocused — previously work stalled until Unity regained focus.
- Long-running tool calls stream `working` heartbeats every 1.5s; the TS side re-arms its timeout on them, so builds/imports/compiles no longer trip the request timeout.
- Script compilation no longer locks assembly reloads (which could stall compilation indefinitely in an unfocused editor). Successful compiles reload naturally; the compile outcome survives the reload and is recovered on the client's automatic retry.
- In-flight tool calls now survive domain reloads end-to-end: kept pending through the disconnect and re-sent verbatim on reconnect.
- `read_console` refreshes the asset database first, so errors from externally edited scripts appear without touching the editor.
- Instance IDs are serialized as strings (Unity 6's 64-bit EntityIds exceed JavaScript's safe-integer range; numeric ids silently corrupted).
- `unity_open_project` resolves the correct editor binary from `ProjectVersion.txt` + Unity Hub installs (env override via `UNITY_EDITOR_PATH`) instead of relying on `Unity.exe` in PATH.
- MiniJSON now serializes any `IDictionary`/`IEnumerable` (typed lists, LINQ results, arrays) — previously ~15 tools silently returned type names instead of data.

### Fixed
- Asset-import worker processes no longer hijack the bridge port or overwrite the port-discovery file (guard via `MPE.ProcessService` + command-line detection; the file is also re-asserted every 10s).
- Removed `SO_REUSEADDR` from the listener — on Windows it allowed a second process to silently steal the port.
- A spawn failure in `unity_open_project` no longer crashes the whole MCP server (unhandled `error` event).
- `capture_multi_angle`/`camera_capture` no longer render a missing skybox on a freshly created camera (warm-up render).

## Private 1.2.0 — 2026-06-28

Unity package 0.2.0 (unchanged).

### Changed
- Bridge calls now survive a Unity domain reload (recompile): instead of failing instantly with "Not connected to Unity", `send`/`callTool` wait up to a grace window for the socket to reconnect before transmitting.
- The Unity tool list no longer flaps empty→full on every recompile. The last-known tools keep being advertised through the disconnect grace window, and `listChanged` is only emitted when the tool set actually changes — so VS Code stops disabling and re-prompting the dynamic tools.
- Disconnect/transient-bridge errors are now surfaced with a clear "reconnecting — retry" hint instead of a generic failure.

### Added
- Auto focus-nudge: when the bridge can't connect but the Unity process is still running, the server focuses the Unity window to trigger Unity's deferred compilation (Unity only compiles on focus), which restarts its TCP server and restores the bridge. Throttled and Windows-only.

## Private 1.1.0 — 2026-05-15

Unity package 0.2.0.

### Added
- `execute_menu_item` support for invoking Unity Editor menu items by path, including the `manage_editor` action with `menuPath`.
- `unity_focus_editor` local bootstrap tool to focus and restore Unity Editor through native Windows window APIs without requiring the Unity bridge to respond.

## Private 1.0.0 — 2026-03-19

Unity package 0.1.0.

### Added
- **unity-mcp** — Unity Editor bridge with 22 tools exposed via C# reflection over a TCP socket. Local tools: `unity_get_status`, `unity_install_package`, `unity_open_project`
