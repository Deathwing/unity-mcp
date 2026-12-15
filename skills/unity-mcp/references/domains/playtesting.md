# Play-testing: drive the game, observe, verify — Unity 6

For development players use [gameplay scenarios](../../../../docs/gameplay-scenarios.md)
to assert project state, save a regression replay or compare multiple peers.
Use [exploration](../../../../docs/exploration.md) for a read-only survey before
allowing specific buttons and focus directions on a disposable profile.

The loop an agent uses to prove a gameplay or UI change works in PLAY MODE:
set up → act → observe → verify visuals → tear down. The `playtest` MCP prompt
encodes the same loop step by step.

## Tools

| Need | Call |
|---|---|
| Keep an unfocused editor at full rate | `manage_editor {action:"set_auto_tick", mode:"always"}` (back to `"auto"` afterwards; on macOS a background editor still updates only ~10 times a second) |
| Enter / leave play mode | `manage_editor {action:"play"}` / `{action:"stop"}`; `pause`, `step` |
| Wait for game state (no polling) | `wait_for {condition:{member, op, value}}`, `onMet {capture \| pause \| stopRecording}` |
| Keyboard, mouse, touch, gamepad | `simulate_input` (Input System only) |
| Which UI element gets a click; click it | `ui_interact` (`find_elements`, `hit_test`, `click`, `set_text`, `submit`) |
| Screenshot incl. overlay UI | `camera_capture {view:"game", source:"screen"}` |
| What happened over time | `record` (`start` → `mark` → `stop` → contact sheet; `encode`) |
| Did it look right | `visual_baseline`, `visual_compare`, `capture_ab`, `capture_buffers` |
| What the game logged | `read_console {afterIndex, session}` |

## Compare a target in the scene and in isolation

Call `capture_multi_angle` twice with the same focus, angles, dimensions and
padding. For example, first capture the surrounding scene:

```json
{
  "names": ["/Course/FinishGate"],
  "azimuths": [0, 45, 90],
  "elevations": [20, 0],
  "width": 960,
  "height": 640,
  "outputPath": "Captures/finish-gate-scene.png"
}
```

Repeat with `"isolated": true` and a second output path. Compare the same cell
in both PNGs to see whether an obstruction is part of the target. Isolation
uses a preview scene with a solid background and neutral lighting. It copies
visible meshes, skinned meshes in their current pose and unmasked sprites.
LOD groups use their highest-detail level. Mask-dependent sprites, particle
systems and meshes already combined into a static batch are skipped. Check
`rendererCount` and `skippedRendererCount` to see how much geometry was copied.

Orbit views are orthographic. Azimuth 0° looks from world −Z and 90° from +X.
Elevation increases upward, from −90° to 90°. Columns and rows follow the order
supplied. Supplying only one axis sets the other to 0°. A grid supports up to
64 views. Full-image dimensions round down to equal whole-pixel cells. Omit
both angle arrays for the original isometric, front, top and right contact sheet.

## The loop

### Replay a standalone menu journey

Add a named `checkpoint` to a step to capture a successful state. For example,
`{"name":"Briefing","visibleElement":{"name":"Launch"},"requireClickable":true}`
checks one visible in-frame button and its center hit in the capture frame.
Review the returned `actualPath` before using it as a `baselinePath`. Keep
separate baselines for each resolution and reproduce focus and hover state.
Check `diffPath` on a mismatch and `contactSheetPath` after two or more captures.

Pick a development player with `unity_list_players`. Supply its current
`pid` and `processStartedAt` to `unity_player_journey`, along with an inline
`journey`. To keep it for the next build, add `savePath` pointing to a new
JSON file in an existing project directory. For example, this journey uses
the disposable QA menu's hierarchy paths:

```json
{
  "name": "Menu focus",
  "steps": [
    {"name":"Gamepad available","command":"player_info","waitMs":2000,"expect":[{"path":"features.inputGamepad","equals":true}]},
    {"name":"Move to Search","command":"player_input","params":{"action":"gamepad","button":"DpadDown"},"expect":[{"path":"focusedAfterFrame","equals":"/Menu/Search"}]}
  ]
}
```

For replay, pass `journeyPath` and the selected player's current identity.
Read-only steps may poll within `waitMs`. Input steps run once. On the first
failure, inspect the expected and observed values, current focus, visible
UI Toolkit controls, held inputs, screenshot path and recent player logs.
An updated development player exposes current uGUI focus in `player_input
status`. Older builds may only have the last focus reported by a navigation
step. A player without a rendered frame reports the capture error.

### Drive an Editor playtest

To correlate several values, call `debug_timeline` once Play is active.
For example, use `{"action":"start","watches":[{"name":"y","target":"/Hero","member":"transform.position.y","op":"greaterThan","value":1.5},{"name":"width","target":"/Hero","member":"transform.localScale.x"}],"before":30,"after":5}`.
Read with `{"action":"read","traceId":"…"}` after the trigger tail or an explicit stop.
Read before leaving Play. A domain reload discards the trace.

1. **Set up.** `manage_editor set_auto_tick always`; snapshot the console
   cursor with `read_console {count:1}` (keep `lastIndex` AND `session`);
   `manage_editor play`; then `wait_for {condition:{member:"UnityEngine.Time.frameCount",
   op:"changed"}}` — proves frames advance (an unfocused editor that does not
   tick fails here, not later). On macOS an editor behind another app updates
   only about 10 times a second whatever auto-tick does, and one that lost
   focus with Run In Background off keeps play mode paused: `manage_editor
   is_playing` and `unity_get_status` then report `playFrozen` with how to
   resume it.
2. **Act** with `simulate_input`:
   - `key_press {key, holdFrames}` (frame-exact), `combo {keys:"ctrl+s"}`,
     `type_text {text}`, `key_down` / `key_up`;
   - `mouse_click {x, y, space:"image"}` (pixels read off a
     `camera_capture source:"screen"` PNG) or `{target}` (a GameObject),
     `mouse_move`, `mouse_drag`, `scroll`;
   - `touch_tap` / `touch_swipe`; `gamepad` (buttons, sticks, triggers);
   - `release_all` when done. Each call returns after the game processed it.
   - Works only for Input System code: `status` reports Active Input
     Handling — legacy `UnityEngine.Input.GetKey` cannot be injected.
   - `record_start` / `record_stop` capture a real input trace
     (`.inputtrace`), `replay` plays it back.
3. **UI.** `ui_interact find_elements` returns screen rects that match
   `camera_capture source:"screen"` pixels, plus `clickableAtCenter`,
   `blockedBy` and `clickablePoint`. `hit_test {x, y}` explains who REALLY
   receives a click (blockers, raycastTarget, CanvasGroup, interactable,
   missing EventSystem, UI Toolkit panels). `click {target | element}` aims at
   an uncovered point and refuses a covered target with `UI_BLOCKED`
   (`force:true` overrides). `set_text` / `submit` for input fields.
   `space:"image"` = pixel coordinates read off a screenshot.
   - A click result's `ok:true` only means it was dispatched (`via:"input"`:
     the Input System processed it). Check `activated` (true/false, null =
     nothing observable) and `observed` — false comes with `reason` and
     `suggestion`. `hitTest` and `element` are taken BEFORE dispatch;
     `afterClick` is what covers the element afterwards.
   - `via:"input"` reaches UI Toolkit buttons with the editor unfocused too
     (`uitkRouting` in the result: UI Toolkit's own event system — no
     EventSystem in the scene — otherwise ignores input while unfocused).
4. **Observe.** `wait_for` with `onMet {capture, pause, stopRecording}` acts
   in the SAME frame the condition first holds (a 2-second victory screen is
   not missed). `record {action:"start", fps, maxSeconds}` → `mark {label}` →
   `stop` returns frame stats and a CONTACT SHEET (one image of labelled,
   evenly sampled frames incl. marks) — look at it instead of many single
   screenshots. `source:"screen"` needs a Game view; `source:"camera"`
   (+ `camera`) works everywhere, including edit mode and `-batchmode`.
   `encode {format:"mp4"|"webm"|"gif"}` needs ffmpeg: PATH, the `ffmpegPath`
   param, or `UNITY_MCP_FFMPEG` in the editor's environment (stripped builds
   are handled: image-sequence input, hardware H.264 encoders). Before a long
   capture that should end as a video, check: `start` returns `encoder
   {found, path, source}`, and `record {action:"encoders"}` lists per format
   whether this ffmpeg can encode it (`assumed:true` = the probe failed, not
   verified). Recording never needs ffmpeg and nothing is installed; an
   `ffmpegPath` given to `start` is used by that recording's `encode` until a
   domain reload (after one, pass it to `encode` again). An existing
   `outputPath` needs `overwrite:true` (inside `Assets/` also `confirm:true`);
   the video is encoded to a temp file and only replaces it on success.
5. **Verify visuals.** `visual_baseline {action:"save", name, camera, width,
   height}` once, then `check {name}` after every change (re-renders with the
   stored spec; on failure writes `.actual.png` / `.diff.png` and warns on
   pipeline / quality / graphics-API drift). `visual_compare {a, b}` for
   ad-hoc diffs (mismatch %, SSIM, change boxes, heatmap). `capture_ab
   {target, mode:"hide"|"isolate"}` = what one object adds to the frame;
   `capture_buffers` = depth / normals. Pause play mode for deterministic
   captures.
6. **Tear down.** `manage_editor stop`, `wait_for` on
   `UnityEditor.EditorApplication.isPlaying` equals `false`, `set_auto_tick
   auto`, then read the console since the cursor (`read_console {afterIndex,
   session, filter:"error"}`).

## Development players (the built game)

The same loop against a running **Development Build** (the PlayerBridge
auto-starts; release builds contain none of it), through
`unity_player_command {command, params, pid | playerId}`:

| Need | Command |
|---|---|
| Which players run | `unity_list_players` → playerId, pid, port, product, `state` per process; dead ones in `stalePlayers` |
| Status, focus, window state | `player_info` |
| Logs since a cursor | `player_logs {afterSeq}` |
| Find UI Toolkit elements | `player_ui_query {element \| name \| className \| text, document, scope}` |
| Click / submit an element | `player_ui_click {text:"Play"}` (`mode` auto, pointer, click, submit) |
| Scroll a list (UI Toolkit or uGUI) | `player_ui_scroll {element:"#settings-list", direction:"down", notches:3}`, `{gameObject:"/Canvas/Settings/Scroll View"}`, `{x, y, space:"image"}` |
| UI keys, Tab focus, text keys | `player_ui_key {key:"tab"}`, `{navigate:"next"}`, `{key:"enter", element:"#code", focus:true}`, `{submit:true}`; type into a TextField: `{name:"search", focus:true, typeText:"hello"}` → `outcome:"applied"` with `textField.valueBefore` / `valueAfter` |
| UI hover / drag | `player_ui_pointer {element:"#buff"}` (hover), `{action:"drag", element:"#strength/#unity-dragger", toX, toY}` |
| Keys, mouse, wheel (game input) | `player_input {action:"key_press", key:"space"}`, `mouse_click {x, y, space:"image", holdMs}`, `mouse_drag {x, y, toX, toY}`, `mouse_down` / `mouse_up`, `scroll {deltaY:120}`, `release_all` |
| Steer: swap held keys in one call | `player_input {action:"keys_set", keys:["w","d"]}` (the complete held set; `[]` releases), `{action:"keys_set", steps:[{keys:["w"], holdMs:300}, {keys:["w","d"], holdFrames:6}, {keys:[]}]}` |
| What game code reading the input actions gets | `player_input_actions {actions:["Gameplay/Point","Gameplay/Click"]}`, `observeFrames:30`, `projections:["capture"]` |
| Navigate using a development player's gamepad | Check `player_info.features.inputGamepad`. Call `player_input {action:"gamepad", button:"DpadDown"}`, then `{action:"gamepad", button:"South", observeSubmit:true}` to submit. Inspect `inputDevice`, `focusedBefore`, `focusedAfterFrame`, `focusedAfter`, and `buttonAction`. Use `stick:"left", x, y` or `trigger:"right", value` for analog input, and `release_all` when done. |
| Screenshot | `player_capture {maxResolution:960}` and/or `{outputPath}`; `telemetry {command}` samples a read-only command in the same frame |
| A short phase (a 1 s warning) as a series | `player_capture_burst {outputDir, frames:12, intervalMs:100, telemetry:{command:"phase"}}` |

Use `observeSubmit:true` with a gamepad button press or `key_press` bound to Submit.
`buttonAction.invocations` counts callbacks on the initially focused UI Toolkit
button through the settle frames. A count of zero means the observer was
attached. A null count carries a `reason`, such as `ugui_selection` or
`no_focus`. The receipt flags a detached target or replaced Clickable at the
end of the observation. Verify the resulting scene or game state separately.

### Windows firewall alerts

On a Windows host bound to the project, `unity_get_status`, `unity_list_players`
and `unity_player_command` include `playerFirewall`. These calls share a desktop
observation for ten seconds after completion and return `pending` while a slow
desktop responds. Use `unity_player_firewall {action:"inspect",
projectPath:"C:/Games/SpaceGame"}` for a fresh list, including prompts left by
players that have exited. Supplying a reported `executablePath` also reads the
Windows ActiveStore rules that explicitly name that program.

The checked boxes describe the pending Windows choice. `programRules` reports
the stored rules separately. An inaccessible desktop or rules provider yields
an unknown or unavailable result. Support covers recognizable English and German
classic Windows Defender Firewall dialogs. The server needs access to the
interactive desktop.

To answer a particular alert, copy its exact `executablePath` and `promptId` from
inspection. For a request to allow private networks, call `unity_player_firewall`
with these fields and `action:"respond", decision:"allow", profiles:["private"]`.
The handler checks the chosen profiles and clears other visible profiles before
submitting. Windows applies its decision to the executable path. A new timestamped
build path can produce a new prompt. Use `decision:"decline"` with the same target
and omit `profiles` to select Cancel. Windows can create block rules on cancellation.
An Allow response requires the player executable and its Unity build files under
the project. Decline can also handle a removed candidate.

Read `promptAfterSubmission` and `programRules` to see what Windows subsequently
exposed. If submission is uncertain, inspect again before deciding how to proceed.
Any Windows elevation request remains interactive.

### Player discovery and private results

For a standalone development player launched with its own TEMP, pass the
absolute launcher-owned directory on **each** list and command call. From
PowerShell, run the installed CLI from the Unity MCP package directory and
pipe the params to `-`: Windows PowerShell 5.1 strips the double quotes from
JSON passed as an argument.

```powershell
# UTF-8 both ways: 5.1 pipes ASCII otherwise, and 5.1 and 7 read output in the console's code page
$OutputEncoding = [System.Text.UTF8Encoding]::new($false); [Console]::OutputEncoding = $OutputEncoding
$roots = @('C:/your-run/actor-0', 'C:/your-run/actor-1')
$list = @{ discoveryDirectories = $roots } | ConvertTo-Json -Compress
$list | node ./bin/cli.cjs call unity_list_players -
```

Check `discovery.supportsExplicitDirectories`, `discovery.serverVersion`,
and `discovery.source` in the reply. The value `explicit` confirms the
running server used the requested scope, even when no player answered.
If a host returns an empty list without that capability, restart it with the
updated server. Select a returned live `playerId` and pass the same roots
when sending `unity_player_command`.

For sensitive player diagnostics, first inspect the **running** server's
`unity_player_command` schema for `resultPath`. Older servers may ignore an
unknown option and display the full result. Configure the MCP server process
with `UNITY_MCP_PRIVATE_RESULT_DIR` set to an approved, existing,
owner-private directory, and restart it. The CLI reads the environment of
its own invocation. Use the normal host approval flow for directory access.
On Windows the owner must be the current user and all allow rules must be for
that user's SID. Use a local fixed drive. On Linux use a directory owned by
the host account with mode 0700. Linux needs `/usr/bin/python3`. Windows needs
Windows PowerShell with permission to load the packaged helper. Unverified
platforms, permissions, or redirected directories reject the capture.

Pass a fresh filename, for example
`{"command":"player_info","pid":12345,"resultPath":"player-info.json"}`.
The capture reserves the new file before dispatch. It stores the complete
response envelope, including any player error, and returns only the absolute
`resultPath` and SHA-256 of the UTF-8 JSON bytes. The size limit is 4 MiB,
with up to four simultaneous captures per server. A separate 4 MiB wire
budget covers the discovery handshakes and reply together. Exceeding it
returns `PRIVATE_CAPTURE_FAILED` with `transmitted` indicating whether
the command was sent. A failure after dispatch
may follow a completed player action. Check game state before retrying it.

### Selecting a player

- **Several instances** (host + client of one build): launch them with
  `-mcpPlayerId host` / `-mcpPlayerId client` and address them by `playerId`
  (or `pid`). Each process has its own discovery file, so quitting one never
  hides the other; `product` alone with two copies running is
  `AMBIGUOUS_PLAYER` and lists the candidates with their `state`.
- **Killed or crashed players**: their discovery files outlive them, and
  Windows soon gives their pid to another program. `unity_list_players`
  checks every record (handshake, process start time, heartbeat, newest
  record per port) and lists only `live`, `unresponsive` (connected, no
  answer: paused or busy — never pruned) and `unreachable` (refused, process
  alive — kept) players. The rest go to `stalePlayers` with a `reason`: pid
  reused, port taken by a newer player or heartbeat lost are pruned;
  `port_owned_by_other_process` (another token answers) keeps its file. A
  file whose pid is already gone is pruned at scan without being listed.
  A stale record's token is never sent, and a command to it fails
  `PLAYER_STALE` with nothing sent. `PLAYER_UNREACHABLE` /
  `PLAYER_UNRESPONSIVE`: not sent, retry later. `PLAYER_COMMAND_OUTCOME_UNKNOWN`:
  sent but no result — check `player_info` / `player_logs` before re-sending;
  for `player_input`, its `status` lists a call still in progress in
  `runningCalls`.
- **Background windows**: build with *Run In Background* on — an unfocused
  player without it is paused and commands fail with
  `PLAYER_MAIN_THREAD_STALLED`. `player_input` switches
  `InputSettings.backgroundBehavior` to `IgnoreFocus` (and lifts UI
  Toolkit's unfocused-window gate) while it is active and restores both,
  removing its `UnityMCPKeyboard` / `UnityMCPMouse`, on `release_all`, after
  `releaseAfterMs` without a call (30 s) or on quit. Removing the virtual mouse
  while it drives a pointer action (a `<Pointer>/position` `Point`) leaves that
  action reading (0,0) from no device for one frame; `release_all
  {removeDevices:false}` avoids it there (the devices stay until the idle
  release). `releaseAfterMs` is that
  idle safety net, not a hold timer: a momentary hold is `key_press` /
  `mouse_click {holdMs}` (measured from the press; it must fit the call's
  `timeoutMs`). Parameters an action does not use fail with `INVALID_ARGS`.
- **Device ownership**: the virtual keyboard and mouse join a session
  together when it starts, before anything is pressed — adding a device makes
  the game's enabled action maps re-resolve their bindings, which leaves an
  action in progress reading released (a held `Click` loses `isPressed` with
  no release edge, a held composite `Move` reads (0,0) for a frame). A virtual
  device is `Keyboard.current` / `Mouse.current` only from its first event
  (a keyboard-only session leaves `Mouse.current` / `Pointer.current` where
  they were, also once it ends) until another one sends an event — background
  windows included. If game code removes one, the input it held goes with it
  (`removedWhileHeld`, reported once); a call that needs it again is refused
  while input is held on the other device (`INPUT_HELD`: release that first)
  or another call runs (`INPUT_BUSY`), since adding it then would re-resolve
  the bindings under that input — calls on the other device still run, and
  one that only releases on the removed device (`key_up`, `keys_set
  {keys:[]}`, `mouse_up`) answers `ok` with nothing queued and a `note`: its
  input already went with the device. A `PlayerInput` component that switches
  control schemes on its own (single player, the default) pairs BOTH virtual
  devices on the first virtual input, ahead of the devices it had: its
  pointer actions then read the virtual pointer — (0,0) until a mouse call moves it — and the next
  physical input (a key, the cursor moving over the window) switches it back,
  after which held virtual keys no longer reach its actions, with no
  `INPUT_INTERRUPTED` (`Keyboard.current` stays virtual; a timed hold stops
  with `bindingsReResolved`). `player_input_actions` `restrictedToDevices`
  shows the pairing; `exclusive:true` keeps physical input from switching it
  back. Results report `ownership` and `takeoversSinceLastCall`;
  a takeover during a hold fails with `INPUT_INTERRUPTED` (nothing replayed).
  After `key_down` / `mouse_down` the hold stays broken: every call that
  presses or moves fails with `INPUT_INTERRUPTED` and queues nothing (it would
  replay the press) until `key_up` / `mouse_up` / `release_all` releases it
  (`interrupted` lists it). `exclusive:true` disables the physical keyboard /
  mouse / pen / touch for the session (also ones plugged in or reconnected
  meanwhile; game-created devices such as on-screen controls stay on), keeps
  both virtual devices current and re-enables exactly those devices on
  release. A physical pointer is hard-reset as it is disabled (a disabled
  device keeps its state, and its stale position would keep winning
  pointer-position Value actions; a touch in progress ends canceled), and
  the virtual pointer's position is sent again, so pointer actions follow
  it from the next input update — until then, for the rest of the frame
  exclusive starts in, pointer positions read (0,0): pass-through actions
  such as `UI/Point` carry it, Value ones such as `Point` have no driving
  control. Exclusive cannot start while a virtual mouse button is held:
  `INPUT_HELD`, nothing changes (the resets would end that press;
  `mouse_up` first). Re-enabled devices start from their default state
  until their next real event. A key or status call parks the virtual pointer at its x/y, else
  at screen center while it has no position; mouse actions start from their
  own point (their move keeps its delta). A `status` that parks or hands over
  the pointer answers after the next input update, so its `devices` read the
  virtual mouse where `held.mousePosition` says. A keyboard-only route without it
  leaves `Mouse.current` on the physical mouse.
- **Steering in real time**: a turn is ONE call, `keys_set {keys:[...]}`
  — the complete set of keys to hold afterwards. Keys not listed are
  released and new ones pressed in the same keyboard state event, so no frame
  sees both directions or neither; `key_up` then `key_down` is two round
  trips with frames in between. The set stays held like `key_down`
  (`keys:[]` releases). `steps:[{keys, holdFrames | holdMs}]` (≤ 32) plays a
  short sequence in one call; each step reports `frame` (queued),
  `ackFrame` + `readback` (what the virtual keyboard reads the frame after)
  and `observed`. It is still device input (`INPUT_INTERRUPTED` stops it at
  that step, nothing later is queued; after a broken hold only `keys:[]`
  runs), never a pose or velocity setter. `settleFrames:0` answers right
  after the acknowledgement frame.
- **One call at a time per device**: while a hold or sequence runs
  (`key_press`, `keys_set`, `mouse_click`, `mouse_drag` …), another call
  that would change the same device fails with `INPUT_BUSY` (`retryable:true`)
  and queues nothing — `running` names the call, its `phase` (`holding`,
  `settling` = only its settle frames are left, `releasing`, `running`),
  `startFrame`, `runningMs` and `expectedRemainingMs`; it is no job, so send
  yours after its reply, or `release_all` to interrupt it (it then reports
  `INPUT_RELEASED` naming what released it, with the press or step it reached
  marked `sessionReleased` — none when only its settle frames were left; when
  that reply is written in release_all's frame, its `devices[]` still reads a
  released key or button pressed until the next input update while `held` is
  already empty (the hint says so); it releases both devices and ends exclusive, and holds both
  until it answers, one frame later: a call in that frame gets `INPUT_BUSY`,
  send it after release_all's reply). `status` and calls on the
  other device (a key hold while the mouse clicks) run alongside — except a
  call that starts or ends `exclusive` or parks the pointer, which changes
  both devices; `status` lists `runningCalls`. A timed hold reads its device
  back every frame: when something else changes what it holds (game code
  resetting or writing the virtual device), or the game's input actions
  re-resolve their bindings while it holds (`cause:"bindingsReResolved"`: a
  device added or removed, bindings changed, a `PlayerInput` switching
  control schemes — possibly in actions this input is not bound to, since
  `player_input` reads no game action; an action in progress may have lost
  the input while the device still holds it: released with no release edge
  after a device change, cancelled after a bindings change —
  `player_input_actions` shows which), it stops with
  `INPUT_OVERRIDDEN` (`overridden {device, frame, expected, readback}`;
  game code removing the held virtual device itself is
  `cause:"deviceRemoved"`: the input went with it, `readback` is `[]` and
  nothing is left to release), and the stopped press or step carries
  `overridden` / `interrupted` / `sessionReleased`, `interruptedAt` and
  `heldFrames` / `heldMs`: the frames its device held the input, as a
  per-frame game journal counts them — the stop frame included while the
  device still held it there (a takeover, a re-resolve, a release queued in
  that frame). After an override or interruption, `key_press`, `mouse_click`
  and `mouse_drag` release what they pressed (after `sessionReleased` or
  `deviceRemoved` nothing is left for them to release); `keys_set` keeps held the keys of its step
  that the device still reads, as after `key_down` (`held` and `after`
  show them) — the same keys again press nothing new, so release them
  (`keys:[]`) before pressing them again.
- **Where a slow call spends its time**: every `unity_player_command`
  answer has `timing.server` (scan, verify — `processLookupMs` is the OS
  process listing used to classify a failed handshake; proven-stale records
  are remembered so ordinary calls skip it — connect, handshake, roundtrip,
  transport, total) and `timing.player` (`queuedMs` waiting for the main
  thread, `runMs`, `startFrame` / `endFrame` / `frames`, `settleFrames`,
  `serializeMs`, `startRealtime`; an older build sends no `player` part, so
  no `transportMs`); a failed call reports its layers up to the failure (a
  stalled main thread: `queuedMs` alone). Pass `pid` so no other record is
  verified (a `playerId` label can match leftover records of an earlier
  launch). The client's own dispatch time is outside both.
- **Device state is not UI reaction** (`uiRoute` in every result): a
  `StandaloneInputModule` reads the legacy Input Manager, and UI Toolkit takes
  key, text and Tab navigation from OS key events — virtual `player_input`
  keys never move UI focus or type into a TextField. Use `player_ui_key`,
  `player_ui_click` and `player_ui_pointer` for UI (synthetic UI Toolkit
  events, labelled as such; physical keyboard / controller UI stays a manual
  check). `navigate` next / previous (Tab / Shift+Tab) follows the focus
  order; directions (arrows) move focus spatially in player panels or drive
  the focused control (Slider, ScrollView).
- **Action state vs device state**: `player_input`'s `observed` and
  `diagnose` are device readback; `player_input_actions` reads the actions
  the game reads — `phase` (a driven Value action such as `Point` reads
  `Started` between its Performed changes), `value`, `activeControl` (path,
  device, `virtual`) and this frame's `wasPressedThisFrame` /
  `wasPerformedThisFrame` / `wasReleasedThisFrame` — beside raw `devices`
  (`lastEventTime`) and a fresh `ui` hit test at the pointer, apart from the
  EventSystem's `cachedPointerOverGameObject`. A Value action bound to
  several controls follows the most actuated one and ignores a smaller
  change from another (a pointer position's magnitude is its distance from
  the bottom-left corner), so a virtual move can leave `Point` on the
  physical mouse while `Click` follows the virtual button: check
  `activeControl` (`conflictResolution` names the trap on a Value action
  bound to several pointers). `exclusive:true` settles it for the session:
  physical pointers are hard-reset (position included) as they are
  disabled, and the virtual pointer's position is sent again, so `Point`
  reads the virtual pointer from the next input update (it cannot start
  while a virtual button is held: `INPUT_HELD`); afterwards the physical mouse starts
  from its default state until its next real event. Without exclusive, the
  game-side fix is a `PassThrough` pointer-position action (as the Input
  System's own `UI/Point`), which follows every change. Games expose their own read-only
  state with `PlayerDiagnostics.Register("capture", () => new { … })` (inside
  `#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS`), read with
  `projections:["capture"]`. A read takes the actions, devices and
  projections together at the bridge's late point of one frame (its
  LateUpdate, after every game script's Update), so they are same-frame
  facts and `frame` names the frame they were read in (as `player_capture`
  telemetry the read runs at the end of the frame). A name matching an enabled action and
  disabled copies (a code-built map plus a loaded legacy asset) takes the
  enabled one and lists the others in `alsoMatched`. `observeFrames` samples
  every frame, so a click's press, hold and release show frame by frame (in
  its own call: as capture telemetry each captured frame is one read).
- **Captures need a visible window, not focus**: a minimized or hidden
  Windows player keeps ticking but does not present, so its frame is black
  or, worse, STALE (from before it was hidden). `player_capture` refuses it
  with `PLAYER_NOT_RENDERING` and the window state (`allowHidden:true`
  overrides) and refuses one-color frames with `CAPTURE_BLANK`
  (`allowBlank:true`). Show the window without activating it (`ShowWindow`
  `SW_SHOWNOACTIVATE`, or launch it with that show state); never take the
  user's focus for a capture.
- **Click outcomes.** For a Button, `outcome:"observed"` means its
  `Button.clicked` callback fired during dispatch. `buttonAction.invocations`
  gives the count. A handler that starts loading a scene or creating a room
  still needs an independent check of the resulting scene or room.
  `dispatchOutcome` describes event delivery. `targetDetached` and
  `ownerDetached` report which objects left during settling. Other controls
  can report changes to their own fields. A tooltip or an unrelated panel
  change is only context. When an event fails to reach the target, inspect
  `deliveredTo` and `coveredBy`.
  `player_ui_key` / `player_ui_pointer` report `received` (what reached the
  element) the same way; `player_ui_key` typing or deleting in a text field
  is `applied` only when the field's value changed (`pending`: a delayed
  field's text changed, `dispatched_unchanged` + `hint`: delivered, value
  unchanged — also a numeric field's text that does not parse to a new value
  yet, shown in `textBefore` / `textAfter`); a drag whose control leaves the panel stops
  (`aborted`) and is released. `player_input` → `observed` means the Input
  System read the device state back, not that the UI or game reacted;
  otherwise `queued` or `interrupted`.
- **Ownership**: UIDocuments sharing a PanelSettings share one panel; picks,
  focus and paths belong to the document whose root contains the element.
  Elements under no document (an open dropdown's rows, tooltips on the panel
  root) are panel overlays: `document:null`, `owner:"panelOverlay"`, listed
  after the documents (`scope:"documents"` / `"overlays"` or
  `document:"(panel)"` to narrow). Dropdown rows are `kind:"menuItem"` with
  `checked`; click them with `pointer`/`auto` (`submit` is refused: it applies
  the menu's highlighted row), and read `dropdownField.valueAfter`.
- **Values**: every field (TextField and other text inputs, numeric fields,
  Toggle, Slider, DropdownField …) carries its edited value in `value` —
  a string for text inputs, numbers, bool, the choice text; `null` when
  unset — so compare edits with `value` for any control. `label` is a field's
  caption; `text` is the displayed text (a Button / Label caption) and, kept
  for compatibility, a TextField's string and another field's label (the
  `text` filter matches it). Editor `ui_interact find_elements` and
  `manage_uitk get_visual_tree` report the same.
- **Paths**: every returned `path` works unchanged as `element`. Names with
  other characters than letters, digits, `_`, `-` are backslash-escaped
  (`Button#tile\.mossy_rock`); `[i]` is the index among the parent's
  children (a ScrollView or dropdown row among the rows), never `-1`.
- **Transparent controls** (opacity 0, e.g. a styled slider tracker) are
  still hit by the pointer: a coordinate click is sent, a selector click is
  sent when `clickableAtCenter` (with a `warning`); filtered queries list them
  with `transparent:true`. A Slider's PointerUp shows as `PointerUpEvent
  (captured by …)`.
- **UI input route**: with an EventSystem using `StandaloneInputModule` or
  `TouchInputModule` (default `BaseInput`), uGUI and UI Toolkit read the
  legacy `UnityEngine.Input` (the real OS cursor): `player_input` mouse /
  wheel never reaches the UI, and `uiInputRoute.warning` says so (also in
  `player_info`); `uiRoute` and `uiInputRoute` share one classification
  (`route`). Use `player_ui_click` / `player_ui_scroll` for UI;
  `uiUnderPointer` is the element under the injected point before the
  action, `uiUnderPointerAfter` where the pointer ended;
  `player_input {diagnose:true}` adds per-edge device, legacy-cursor and
  `uitkReceived` evidence when a world click picks the wrong target.
- **Wheel scrolling** (`player_ui_scroll`, any input module, one notch = one
  wheel tick): a UI Toolkit ScrollView (`element` / `name` / `text`) gets
  WheelEvents; a uGUI ScrollRect (`gameObject`: `/Canvas/Settings/Scroll View`,
  a trailing part or a name; a row in the list or a panel holding one
  ScrollRect resolves to it) gets `scrollDelta` through `ExecuteEvents`, as
  `StandaloneInputModule` sends a real wheel. At `x`/`y` the EventSystem's
  topmost raycast hit picks the route (`route`, `routeReason`) — never both
  (`wheelEventsReceived` one per notch, `uiToolkitWheelEvents` 0). A target a
  real wheel would not reach is refused with `blockedBy` (`force:true` sends
  it anyway); a uGUI target without an EventSystem is `NO_EVENT_SYSTEM`; an
  unknown `gameObject` lists `scrollRects`. Check `moved` / `atLimit`, and for
  uGUI `normalizedPosition` before/after (y 1 = top) and `scrolled`: the
  ScrollRect maps the wheel itself (a horizontal-only rect turns wheel down
  into a horizontal move; one tick moves `scrollDeltaPerTick` ×
  `scrollSensitivity` units: the input module's tick is 1 under
  `StandaloneInputModule` and 6 by default under `InputSystemUIInputModule`,
  reported as `scrollDeltaPerTick`), and an Elastic rect pushed past its end
  reports `overscroll` and springs back. Positions are never assigned. uGUI
  targets need a build whose `player_info` `features.ugui` is true: an older
  build answers `gameObject` with `INVALID_ARGS` (or `UI_NOT_FOUND` in a
  uGUI-only game) and `x`/`y` over a uGUI list with a UI Toolkit-only result,
  so rebuild it.
- **Image bounds**: `player_input` `mouse_click` / `mouse_down` / a
  `mouse_drag` start / `scroll` outside the game image fail with
  `POINT_OUTSIDE_IMAGE` (`allowOutside:true` for deliberate tests; a move, a
  release or a drag's end out there only warns); a game's cropped camera
  viewport is a further check of your own.
- **Pixels and state from the same frame**: a screenshot RPC plus a separate
  telemetry RPC land on different frames and miss sub-second phases. Declare
  the probe `[MCPPlayerCommand("phase", ReadOnly = true)]` (reads only,
  answers synchronously) and pass it as `telemetry`: `player_capture` and
  each `player_capture_burst` frame then carry `telemetry` (a copy taken on
  that frame, in the same JSON shape as the command's own answer — DTO
  fields, `Vector3` as `{x,y,z}` — or
  `telemetryError`; over 4 KB `telemetryTruncated`) with `frame`,
  `realtime`, `gameTime`, `timeScale`. A burst (1–120 frames, ≤ 30 s, one at
  a time: `BURST_ACTIVE`) writes PNGs + `burst.json` into a new
  `burst-<utc>-<n>` folder (earlier evidence is never overwritten), never
  touches time or game state, and drops frames it cannot encode in time
  (`dropped.backlog`) instead of stalling the game; `truncated` says why one
  stopped early (`clientGone`, `timeout`, `maxSeconds`, or `error` with
  `lastCaptureError`). An older build
  answers `PLAYER_FEATURE_MISSING`: rebuild it.
- Coordinates as in the editor: `imageRect` = `player_capture` PNG pixels
  (top-left origin); `center` / `screenRect` = `player_input` screen space
  (bottom-left origin).
- **Project commands** (`[MCPPlayerCommand("ghost_state")] static object
  M(Dictionary<string, object> args)`): the return value is sent as JSON —
  a Dictionary / List, an anonymous object (`return new { ok = true, rows =
  ghosts.Select(g => new { g.id, g.position }) };`) or a DTO class/struct
  (fields, no getters run), Unity structs as `{x,y,z}`, Unity objects as
  `{name, type, instanceId}` handles, other engine classes (`VisualElement`,
  `InputAction`) as their text form plus scalar fields — return the
  properties you need. Every integral type is a number (`uint`
  counters too); integers beyond 2^53 are decimal strings — keep 64-bit ids
  as strings on your side. `Task` / `Task<T>` results are awaited. Cycles and
  types without a JSON form arrive as `$truncated` / `$unsupported` markers. A
  throw returns `error` (innermost cause), `exceptionType`, `hResult` /
  `ioError`, `stackTrace` and `exceptionChain`. Rebuild the player after
  updating the package — the bridge is compiled into the build.

## Verify

- PASS evidence is a console line read through the `afterIndex` cursor, a
  `wait_for` that returned `met`, or a baseline `check` — never a
  whole-console substring match (it finds the previous run's PASS line).
- Compile ground truth first: nothing you observe counts while
  `compilationFailed` is true (the old assemblies are running).

## Pitfalls

- Script compilation is DEFERRED in play mode: stop before editing `.cs`.
- On exit, waits for `UnityEditor.EditorApplication.isPlaying` or
  `UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode` can report
  `met` in Edit Mode for `equals false`, `notEquals true` or `changed` after
  observing true. Other waits are interrupted. Domain reload interrupts all waits.
- `camera_capture` has no camera parameter; to render a specific camera use
  `visual_baseline save {camera}`, `capture_ab` / `capture_buffers {camera}`
  or `record {source:"camera", camera}`.
- `record` output defaults to `Temp/` (wiped when the editor closes) — pass
  `outputDir` to keep frames.
