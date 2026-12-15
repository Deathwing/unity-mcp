# Verification — screenshots, console attribution, play-testing loop, profiling

Read this before the first screenshot, before using a console line as
evidence, and before a play test or a profiler capture.

## Screenshots

- `camera_capture {view:"scene"|"game"}` renders the view's camera offscreen
  (`source:"camera"`, default) — no UI Toolkit / Screen-Space-Overlay UI.
- `source:"screen"` (play mode, `view:"game"`; `includeUI:true` is an alias)
  grabs the composited Game view backbuffer incl. overlay UI at true pixel size.
- Without `outputPath` the PNG comes back inline; with it, the file is
  written at full size and returned inline only with `includeInlineImage:true`.
  `maxResolution` caps the INLINE image (512–768 keeps tokens down).
  `capture_multi_angle` defaults to four views. Pass `azimuths` for grid columns
  and `elevations` for rows. To compare a selected object's appearance in the
  scene and in isolation, repeat the same `names` or `instanceIds` and angles
  with `isolated:true`. See [playtesting](domains/playtesting.md).
- `capture_editor_window {window:"Inspector"}` grabs any open Editor window
  without focusing Unity (`list:true`; `method:"os"` = Win32 fallback).
- `camera_capture` has no camera parameter. To render a SPECIFIC camera (and
  in `-batchmode`, where there is no Scene/Game view) use `visual_baseline
  save {camera}`, `capture_ab` / `capture_buffers {camera}` or `record
  {source:"camera", camera}`, or open a Game view first.

## Console attribution

Snapshot `read_console`'s `lastIndex` **and `session`**, run the action, then
read with `afterIndex` + `session` — only entries logged after the snapshot
come back. The cursor survives domain reloads; if the console was cleared
(Clear on Play, a runner calling `LogEntries.Clear` — even when it logs the
same lines again) or the cursor could not be honoured you get
`cursorReset:true` and the tail instead of a misleading empty result. Every response carries
`counts{error,warning,log}` for the whole console and
`groundTruth{compilationFailed,compiling,isPlaying,sourceFresh}`. `contains:"[MyTag]"`
fishes your own logs out of editor spam; stack traces and IL2CPP timing dumps
are stripped by default.

Entries carry `time`, the UTC time of the log call (ISO-8601). It is recorded
on the thread that logged, so a warning from a worker thread keeps its own
time even when the main thread was busy; compare it with `run_tests`
`startedAt` / `finishedAt` to place a line inside or outside a run. Lines
logged before the package was listening (editor start, a domain reload),
lines without a log callback (compiler messages, a connected player), lines
the Console window's type or search filter hid when they were logged, and a
burst of more than 4096 lines between two looks have no `time`. Only the
newest 2048 timed lines keep it, so read a line you need to date before 2048
newer lines are logged. When the package cannot tell a Console clear from a
repeated line (Collapse on), it drops the times rather than guess. Still
select new lines with `afterIndex` + `session`; `time` dates them, it does not
replace the cursor.

**Not optional when a console line is your PASS evidence:** a whole-console
substring match finds the PASS line of a PREVIOUS run (a failing suite has
been reported "passing" this way). Gate every verification read on the index.

## Play-testing loop

`manage_editor set_auto_tick always` → snapshot the console cursor → `play` →
`wait_for UnityEngine.Time.frameCount changed` (frames advance) → act with
`simulate_input` (Input System only) / `ui_interact click` → observe with
`wait_for onMet {capture}` and `record` (one contact-sheet image) → verify
with `visual_baseline check` → `stop`, `set_auto_tick auto`, read the console
since the cursor. Steps, params and pitfalls: [domains/playtesting.md](domains/playtesting.md);
the `playtest` MCP prompt runs the same loop.

## Profiling

`manage_profiler start {wait:true, maxFrames:120}` (play mode, or
`profileEditor:true`) → `analyze_profiler top_markers` / `spikes` / `gc` /
`marker` / `frame_summary`; live numbers with `manage_profiler counters`;
draw-call breakdown with `frame_debugger` (always `disable` again). Memory:
`memory_snapshot` → `analyze_memory` (`summary`, `top_objects`, `by_type`,
`compare`, `references`; needs `com.unity.memoryprofiler` — Unity 6.x may
already include it, check `manage_packages list`) or `live_memory` with no
package. Details: [domains/performance-profiling.md](domains/performance-profiling.md), [domains/memory.md](domains/memory.md).
