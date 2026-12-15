# Play-testing

This page gives an overview of the tools an agent uses to play the game and check the result: input simulation, UI interaction, captures and recordings, visual baselines, and development player builds.

It is an overview. The exact parameters, result fields and pitfalls are in the agent guide [skills/unity-mcp/references/domains/playtesting.md](../skills/unity-mcp/references/domains/playtesting.md), and the `playtest` MCP prompt (see [configuration.md](configuration.md#mcp-prompts)) walks through the same loop step by step.

## The loop

| Step | Tools |
|---|---|
| Set up | `unity_manage_editor` (`set_auto_tick`, `play`), `unity_read_console` to remember the console cursor |
| Act | `unity_simulate_input`, `unity_ui_interact` |
| Observe | `unity_wait_for`, `unity_camera_capture`, `unity_record`, `unity_read_console` |
| Verify visuals | `unity_visual_baseline`, `unity_visual_compare`, `unity_capture_ab`, `unity_capture_buffers` |
| Tear down | `unity_manage_editor` (`stop`, `set_auto_tick`), `unity_read_console` since the cursor |

On Windows the editor does not need focus. `unity_manage_editor {action:"set_auto_tick", mode:"always"}` keeps an unfocused editor running at full rate during a playtest; set it back to `"auto"` afterwards.

On macOS an editor behind another app updates only about 10 times a second, whatever auto-tick does, so bring it to the front for full-rate play and recordings. If it loses focus while Run In Background is off, play mode pauses. `unity_get_status`, `unity_doctor` and `unity_manage_editor {action:"is_playing"}` then report `playFrozen`, together with the call that resumes it.

Script compilation is deferred while the editor is in play mode, so stop play mode before editing `.cs` files.

## Input: `unity_simulate_input`

Simulates keyboard, mouse, touch and gamepad input in play mode through the Input System package (`com.unity.inputsystem`). Each call returns after the game has processed the input.

| Group | Actions |
|---|---|
| Keyboard | `key_down`, `key_up`, `key_press`, `combo`, `type_text` |
| Mouse | `mouse_move`, `mouse_click`, `mouse_drag`, `scroll` |
| Touch | `touch_tap`, `touch_swipe` |
| Gamepad | `gamepad` (buttons, sticks, triggers) |
| Housekeeping | `status`, `list_devices`, `release_all` |
| Traces | `record_start`, `record_stop`, `replay` |

It reaches only code that reads the Input System. Code that reads the legacy `UnityEngine.Input` API cannot be driven this way; `status` reports the project's Active Input Handling setting. Mouse positions can be given as pixels of a screenshot (`space:"image"`) or as a target GameObject. Call `release_all` when done.

## UI: `unity_ui_interact`

Inspects and drives the game's UI the way a player would: uGUI through the EventSystem, and UI Toolkit runtime panels.

| Action | Purpose |
|---|---|
| `find_elements` | Lists UI elements with screen rectangles that match screenshot pixels, and whether each can be clicked at its center |
| `hit_test` | Explains which element really receives a click at a point, and what blocks it |
| `click` | Clicks a target or element at an uncovered point. A covered target is refused with `UI_BLOCKED` unless `force:true` |
| `set_text`, `submit` | Fill and submit input fields |
| `screen_rect`, `world_to_screen` | Coordinate helpers |

A click result with `ok:true` means the click was dispatched. Whether the control reacted is reported separately in the result.

## Waiting: `unity_wait_for`

Waits inside the editor until a member condition holds, for example `UnityEditor.EditorApplication.isPlaying` equals `false`, instead of polling from the agent. `onMet` can capture a screenshot, pause play mode or stop a recording in the same frame the condition first holds, so short-lived states are not missed.

## Captures and recording

| Tool | Output |
|---|---|
| `unity_camera_capture` | A screenshot. `view:"game"` with `source:"screen"` includes overlay UI |
| `unity_capture_multi_angle` | One PNG grid of a target from several angles, optionally isolated from the scene |
| `unity_capture_editor_window` | Any open editor window as PNG |
| `unity_record` | A timestamped frame sequence of play mode plus a contact sheet: one image of evenly sampled, labelled frames |

`unity_record` actions are `start`, `mark`, `stop`, `status`, `analyze`, `list`, `delete`, `encode` and `encoders`. Recording needs no extra software. Only `encode` (mp4, webm or gif) needs ffmpeg, taken from `PATH`, the `ffmpegPath` parameter or `UNITY_MCP_FFMPEG` in the editor's environment. Frames go to `Temp/` by default, which Unity clears when the editor closes. Pass `outputDir` to keep them.

### Find changes between recorded frames

After `stop`, use the recording ID from `start`. For example, to check a transition near the start of a recording, call `unity_record` with

```json
{"action":"analyze","recordingId":"rec-20261213-121500-a12b34","framesOffset":0,"framesLimit":12,"includeInlineImage":true}
```

`peaks` ranks up to five changed pairs by mean absolute difference across all decoded red, green and blue values. A score of 0 means identical RGB and 255 is the largest possible change. The optional inline image shows the strongest pair, before on the left. The overall `meanAbsRgb` includes unchanged pairs and is null when no comparison was possible.

`identicalRuns` gives the first and last sample of each unchanged stretch. `returnsToTwoBack` lists frames that differ from their predecessor and exactly match the image two captures earlier. This can flag a brief flash. JPEG compression can mask an exact match. A stationary view can produce identical frames while gameplay continues. Times are recorded sample times in seconds, so they cannot establish when a transition started between samples.

Each peak includes `changedPixels`, the smallest rectangle covering those pixels (`bounds`), and the grid cell with the largest mean RGB change (`strongestCell`). All rectangles use captured pixels with the origin at top left. Two distant changes can produce a large bounding rectangle even when only a few pixels changed.

To find a flashing panel against a moving background, check `spatial.topAlternatingCells`. The analyzer divides the image into up to 16 columns and 9 rows. A cell counts once for each consecutive A–B–A sequence where its RGB values change and then match the first capture exactly. Other cells can keep changing. `firstReturn` and `lastReturn` identify the third frame of the first and last matching triples. Compare each count with `spatial.comparedTriples`. The report lists up to eight cells by count and gives the total number of affected cells in `alternatingCellCount`. A blinking cursor or looping animation can produce the same pattern as unintended flicker.

`framesOffset` counts saved positions from zero. Use `nextFramesOffset` to continue with one sample of overlap for adjacent pairs. Overlap by two samples for two-back comparisons. Check `unreadable` and `indexGapsBefore` for breaks in the sequence. No comparison spans a break.

Analysis reads indexed PNG or JPG recordings inside the project, excluding linked paths. Each request covers 2–48 saved frames with at most 32 million pixels in total. Omit `framesLimit` for the largest range that fits. Each frame is limited to 4,194,304 pixels, 4096 per side and 8 MiB encoded. The encoded budget is 64 MiB per request. Try a shorter range if frames are unreadable.

## Visual baselines

| Tool | Purpose |
|---|---|
| `unity_visual_baseline` | `save` stores a reference screenshot with its capture settings; `check` renders again with the stored settings and compares; `list` and `delete` manage them |
| `unity_visual_compare` | Numeric diff of two images or capture specs |
| `unity_capture_ab` | Renders with and without one object to show what it adds to the frame |
| `unity_capture_buffers` | Renders depth and normals for a camera |

Baselines are stored in `<project>/VisualBaselines/` by default (outside `Assets/`, so they are not imported as textures). Change the folder per call with `dir` or per editor with `UNITY_MCP_BASELINE_DIR`. A failed `check` writes `<name>.actual.png` and `<name>.diff.png` next to the baseline. Pause play mode for deterministic captures.

## Development players

The same loop works against a built game. A Development Build contains a small bridge that starts by itself; release builds contain none of it (see [architecture.md](architecture.md#development-player-bridge)). Rebuild the player after updating the package.

| Tool | Purpose |
|---|---|
| `unity_list_players` | Lists running development players with `playerId`, `pid`, port, product and state. Records of dead processes appear under `stalePlayers` |
| `unity_player_command` | Runs one command on a player, selected by `pid` or `playerId` |
| `unity_player_journey` | Replays a named sequence of player commands with expected values. The first failure stops playback and reports expected and observed values, recent player logs and a screenshot where available |
| `unity_profile_player` | Captures a bounded CPU profiler frame window from a standalone development player. Needs a connected editor for the project |
| `unity_player_firewall` | Windows only: inspects and answers Windows Defender Firewall alerts for players built under the project |

Built-in commands for `unity_player_command`:

| Need | Command |
|---|---|
| Status, focus, supported features | `player_info` |
| Logs since a cursor | `player_logs` |
| Find, click, scroll, key into and hover UI | `player_ui_query`, `player_ui_click`, `player_ui_scroll`, `player_ui_key`, `player_ui_pointer` |
| Keyboard, mouse and gamepad input for game code | `player_input` |
| Live object, component and exposed field data | [Runtime Inspector](runtime-inspect.md) and `player_inspect` |
| Game transport conditions and counters | [Network simulation](network-simulation.md) and `player_network_status` |
| What the game's input actions read | `player_input_actions` |
| Screenshot, or a short series | `player_capture`, `player_capture_burst` |

Notes:

- Start several instances of one build with `-mcpPlayerId host`, `-mcpPlayerId client` and address them by `playerId` or `pid`. Addressing by product alone with two copies running fails with `AMBIGUOUS_PLAYER`.
- Build with *Run In Background* on. An unfocused player without it is paused, and commands fail with `PLAYER_MAIN_THREAD_STALLED`.
- `player_input` drives game code through the Input System. For UI use the `player_ui_*` commands.
- A capture needs a visible window, not focus. A minimized or hidden player is refused with `PLAYER_NOT_RENDERING`.
- A project can add its own commands with `[MCPPlayerCommand]`, see [custom-tools.md](custom-tools.md#player-commands).

## Evidence

Count as evidence only what the tools returned for this run: a console line read through the cursor taken at the start, a `unity_wait_for` that reported the condition met, or a baseline `check`. Nothing observed counts while `compilationFailed` is true, because the editor is then still running the previously compiled assemblies.
