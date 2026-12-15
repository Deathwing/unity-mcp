# Performance profiling — Unity 6

Rule: measure → hypothesise → change ONE thing → measure again with the same
capture. Editor numbers include editor overhead; confirm wins in a
development player build for anything that matters.

## Tools

| Question | Call |
|---|---|
| Quick live numbers (draw calls, SetPass, tris, GC/frame, main-thread ms) | `manage_profiler {action:"counters", frames:60}` (play mode, Game view open) |
| Frame budget over time | `manage_profiler {action:"frame_timing"}` |
| Profile a local development player during gameplay | `unity_profile_player` with the Editor project, live player PID, process creation time, frame limit and a gameplay marker |
| Record a session | `manage_profiler {action:"start", maxFrames:300, wait:true}` (add `modules:["CPU","GPU","Rendering","Physics"]`); `save {path}` to keep a `.data` for before/after |
| Compare CPU captures | `analyze_profiler {action:"compare",baseline:"Profiling/before.json",candidate:"Profiling/after.json",limit:10}` |
| Where the time goes | `analyze_profiler {action:"top_markers", kind:"script", sort:"self", limit:20}`; `kind:"engine"` for engine cost |
| A spike | `analyze_profiler {action:"spikes", percentile:99}` → `frame_summary {frame}` → `marker {name}` (callers/callees) |
| Allocations | `analyze_profiler {action:"gc"}` (GC.Alloc callers) — see `memory.md` |
| Rendering passes / why batches break | `frame_debugger enable` → `events {filter}` → `event {index}` → `disable` |
| Deep call trees | `manage_profiler start {deep:true}` (script reload; not in play mode); `stop {reloadScripts:true}` afterwards |
| Editor-side slowness (tools, import) | `manage_profiler start {profileEditor:true}` |

## Capture gameplay in a standalone player

Use a Unity 6 development player rebuilt with the updated runtime package and a
graphics Editor for the same project with the updated Editor package. Enable
Autoconnect Profiler when building the player so Unity can establish its native
PlayerConnection. On Windows, a development player that listens for connections
can also be selected through a direct Unity Profiler connection to its native
port on `127.0.0.1`. Verify that the port belongs to the intended player PID.
Save any existing Editor profiler recording before you explicitly stop it and
clear its history.

1. Connect the intended Editor and use `unity_list_players` to get the local
   player's `pid` and `processStartedAt`. If its advertisement lives in a
   private TEMP directory, supply the same `discoveryDirectories` to both calls.
2. Enter the gameplay phase you want to measure. Call `unity_profile_player`
   with the absolute Editor `projectPath` and the exact two values from discovery.
   For example, add `"frames": 60, "timeoutSeconds": 20, "marker": "Course.Update"`
   when the game emits that CPU marker. For an allocation investigation, add
   `"gcCallStacks": true`. Collecting stacks can affect frame timing.
3. Check `success`, `verifiedFrames`, `markerHits` and `settingsRestored`.
   Each verified main-thread frame contains a sample from the selected
   player. A requested gameplay marker must occur in the window for success.
   Use `gcEvidence` to distinguish captured stacks, allocations without stack
   data, a verified window containing no allocation samples, and a capture
   with no verified frames. Allocation totals cover the whole main-thread
   frame. Use the recorded stack methods to attribute an allocation to code.

## Workflow

1. `manage_editor set_auto_tick always` (unfocused editors otherwise
   throttle; on macOS a background editor still updates only ~10 times a
   second, so profile with it in front, and `playFrozen` means play is
   paused — see playtesting.md step 1), play, `wait_for Time.frameCount changed`, let the scene settle
   (skip loading frames: analyse a window with `from`/`to`, e.g. `from:-240`
   = the last 240 frames).
2. Baseline: `counters` + `start {maxFrames:300, wait:true}` → `save
   {path:"Profiling/before.data"}`.
3. Classify the bottleneck:
   - Main thread high, render thread low → scripts/physics/animation/UI
     (`top_markers` by self time; `PlayerLoop` children name the phase).
   - Render thread / `Gfx.WaitForPresent*` high → GPU-bound: resolution,
     overdraw, post, shadows (`frame_debugger`, lower render scale to test).
   - Spiky only → GC, loading, instantiation, shader compilation
     (`spikes` + `gc`).
4. Repeat the same workload after the change. Add `snapshotPath` to
   `unity_profile_player` to save each verified player window. For a current
   Editor recording, use `manage_profiler {action:"save_comparison",path:"Profiling/before.json"}`
   and choose a fresh filename for the second window. Compare the two files
   with `analyze_profiler compare`. It reports candidate minus baseline for
   median and p95 main-thread frame time and ranks markers by absolute change in
   mean self time per captured frame. Inspect frame counts, `mismatchedSettings`
   and `unknownSettings` before attributing a difference to the build.
   The `windows` entries show the available and analyzed frames in each file.
   Match the gameplay workload, resolution and frame-rate target when recording.
   Unity's native `.data` and `.raw` imports need an idle Profiler with empty history.
   The JSON snapshots can be compared while the Profiler still holds other frames.
5. `set_auto_tick auto`; stop play mode.

## Tool notes

- `manage_profiler start {wait:true, maxFrames:120}` in play mode (or
  `profileEditor:true` in edit mode) records and auto-stops (also on
  play-mode exit); `status`, `stop`, `clear`, `save {path}` / `load {path}`.
- `analyze_profiler`: `top_markers` (script/engine/editor split, `userCode`,
  `calledFrom`; `sort:"self"|"total"|"gcAlloc"|"calls"`), `marker {name}`
  (callers/callees, spike frames), `spikes` (worst frames + culprits), `gc`
  (GC.Alloc callers), `frame_summary {frame}`. `from`/`to` pick the window
  (`from:-240` = the last 240 frames); `thread:"render"|"all"|<name>`.
- `counters {frames:60}` samples live ProfilerRecorder counters (draw calls,
  SetPass, tris, GC/frame, main-thread ms); Unity 6 splits draw calls per
  render path and the tool adds them up. `list_counters {filter}` shows what
  exists; `names:[…]` picks your own.
- `frame_debugger enable` → `events {filter}` / `event {index}` → `disable`.
  It works with Unity in the background (it paints the Game view itself) and
  pauses play mode while enabled; not available in batch-mode editors.
- Deep profiling (`start {deep:true}`) needs a script reload: refused in play
  mode; afterwards `stop {reloadScripts:true}` removes the instrumentation
  (after you have analysed or saved — the reload records editor frames).
- Memory snapshots and leaks: `memory.md` (`memory_snapshot` →
  `analyze_memory`).

## Typical findings → fixes

| Symptom | Fix |
|---|---|
| Many `Update` calls on hundreds of objects | central manager loop, disable idle behaviours, events instead of polling |
| `GetComponent`/`Find*` in Update | cache in `Awake`/`Start` |
| High draw calls / SetPass | SRP Batcher-compatible shaders (same shader variant, CBUFFER layout), GPU Resident Drawer (Unity 6, Forward+ + *BatchRendererGroup Variants* kept), static batching for static props, atlases for 2D/UI, fewer materials |
| Shadow cost | fewer shadow-casting lights, smaller shadow distance, fewer cascades, disable *Cast Shadows* on small props |
| Overdraw (particles, UI, transparent) | smaller/fewer particles, opaque where possible, trim sprites (Tight mesh) |
| `Physics.Simulate` heavy | collision matrix pruning, fewer mesh colliders, larger fixed timestep if acceptable |
| `Canvas.SendWillRenderCanvases` / layout | split canvases, avoid layout groups on dynamic HUD (see `ugui.md`) |
| `Animator.Update` heavy | culling mode, fewer animators (bake simple loops), LOD |
| Shader compile hitch on first use | warm up with a `ShaderVariantCollection`, ship fewer variants |

## Verify

- Before/after `.data` with the same frame window; counters before/after.
- Visual parity: `visual_baseline check` after an optimisation that touches
  rendering (quality must not silently drop).
- For mobile/web, a development build + Profiler connection is the truth;
  editor numbers only rank problems.

## Pitfalls

- Batch-mode editors without a Game view read render counters as 0 — don't
  report "0 draw calls" as a win.
- VSync / `Application.targetFrameRate` caps hide headroom: `Gfx.WaitForPresent`
  is waiting, not work.
- Deep profiling distorts timings by 2–10×; use it to find call paths, not
  to measure.
- The first frames after entering play mode include domain/scene setup.
- Frame Debugger pauses play mode — always `disable` (MCP auto-disables on
  some transitions, don't rely on it).
