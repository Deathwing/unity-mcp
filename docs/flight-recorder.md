# Gameplay flight recorder

Arm a development player before reproducing an intermittent failure. The default window keeps the previous 30 seconds in memory. An exception, error, assertion or failed bridge input triggers the recorder, which freezes two seconds later. Gameplay continues. Export the frozen window while the process is still alive.

Use `unity_list_players` to obtain the exact PID and process start time. Call `unity_flight_recorder` with that identity on each request. Preserve the session returned by `start`.

```json
{
  "action": "start",
  "pid": 1234,
  "processStartedAt": "2026-03-01T10:00:00.000Z",
  "options": {
    "preSeconds": 30,
    "postSeconds": 2,
    "target": "/Gameplay/Character",
    "sampleMs": 100,
    "telemetry": {"command": "game_state"},
    "screenshotMs": 1000,
    "spikeMs": 150,
    "triggerOnSpike": false
  }
}
```

| Action | Result |
| --- | --- |
| `marker` with `label` | Adds a frame-stamped annotation. |
| `trigger` with `label` | Pins the pre-trigger window and collects the configured post-trigger interval. The first trigger wins. |
| `status` | Returns the session, trigger, state, sequence range, capture configuration and eviction counts. |
| `read` with optional `afterSeq` and `limit` | Pages through ordered events. A reader that fell behind sees the missed count. |
| `stop` | Freezes immediately, including when a post-trigger interval is still running. |
| `export` | Writes the frozen timeline, captured thumbnails and available input replay under a fresh project `Library/UnityMCP/Journeys` directory. |
| `clear` | Releases a frozen recording. A new recording can then start. |

All rows carry an increasing sequence, elapsed wall milliseconds and a Unity frame. Worker-thread log callbacks use the most recent player frame known to the bridge. Sequence order records observations within this process. Physical Input System action transitions include the control path when available. Injected player input includes its parameters and a separate completion or error linked by sequence. To collect collision details, arm `player_physics_events` on a specific collider pair. Its accepted callbacks also enter the timeline. See [physics tracing](physics-events.md).

An optional active object at an absolute hierarchy path supplies position, rotation and up to eight Animator layers on that object. Samples include current and next state hashes during transitions. Changes between samples can be missed. Sampling a read-only telemetry command records its values or its sampling error. Pass project variables through such a command or call the main-thread instrumentation hooks from development-only project code.

```csharp
#if DEVELOPMENT_BUILD || UNITY_EDITOR
UnityMCP.Runtime.PlayerFlightRecorder.Mark("Damage.Apply", new { amount, remainingHealth });
UnityMCP.Runtime.PlayerFlightRecorder.SimulationTick(tick, new { remainingHealth, ammo });
#endif
```

Enable screenshots with `screenshotMs` of 500 or more. The recorder keeps PNG thumbnails with a longest edge of 160 pixels and records a gap if the player cannot render the composed frame. Screenshot readback and encoding have a frame cost. Screenshot collection defaults to off. A frame over `spikeMs` adds an observation. Set `triggerOnSpike` to freeze around it. `triggerOnError` defaults to true.

The ring retains up to 4,096 entries and roughly two million serialized characters. Capacity evictions and natural time-window expiration have separate counters. Oversized entries become gaps. The export lists the first 32 trigger, gap, failure or spike observations and saves the full ordered timeline.

## Recover after a player exits

For a local desktop development player, set `options.persist:true` on `start`. Keep the returned session, PID and exact process start time. Check for `checkpoint` in the reply. A player without checkpoint support needs a rebuild. The default remains memory only.

The player writes a bounded snapshot to its temporary directory on a background thread about once a second during recording, and requests an update when triggered or frozen. A new complete window replaces the last one. Check `status.checkpoint.savedThrough` for the latest saved sequence and `checkpoint.error` for write failures. A crash can lose events newer than the last successful write. The snapshot can include gameplay data, input, logs, screenshots and custom telemetry. Enable it only when these can be retained locally.

After an unexpected exit, call `unity_flight_recorder` in the same project with the original identity.

```json
{
  "action": "recover",
  "pid": 1234,
  "processStartedAt": "2026-03-01T10:00:00.000Z",
  "session": "e3bc8db9b9e642ff9bd1f8054927c15c"
}
```

By default recovery looks in the server's system temp directory. For an isolated player temp folder within the project, provide that one directory in `discoveryDirectories`. Recovery checks the project and process identity, session and event sequence without contacting a running player. It exports a frozen copy marked `recovered` with the original recorder state, timestamp, last saved sequence and an incomplete-tail warning. This is evidence through the checkpoint. It cannot establish why the process stopped.

The live `clear` operation also removes the player's temporary checkpoint. After a crash the file `unity-mcp-flight.<session>.json` remains until removed or temporary storage is cleaned. Preserve the exported timeline before cleanup. See [the crew test](crew.md#verify-two-through-eight-local-player-processes) for a reproducible recovery check.

When completed bridge input is available, pass the returned `replayPath` as `scenarioPath` to `unity_gameplay_scenario` on a fresh player with the same initial state. The replay covers serializable sequential bridge actions. The report lists omitted overlapping, failed or unfinished inputs. Input System notifications and project hooks are observations. They cannot reconstruct physical input or restore game state. Inter-command delays are bounded at five seconds by the scenario format. For a test with an outcome assertion, add a read-only observation step to the saved scenario.
