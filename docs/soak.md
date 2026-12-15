# Multiplayer and accessibility soak tests

`unity_soak` runs repeated, measured scenarios against a named group of development players or a configured Playtest Lab build. An attached group keeps its process identities across cycles. A Lab build gets fresh disposable role profiles and processes for each cycle.

For attached players, obtain each PID and process start time from `unity_list_players`. Supply the exact private discovery directories when the players run with private temporary directories. The scan pins each role's port and token for the entire soak, including recovery. In multiplayer suites, the last role in the supplied group temporarily disconnects while the remaining peers stay connected.

```json
{
  "adapter": "arena",
  "players": {
    "host": {"pid": 5001, "processStartedAt": "2026-01-01T10:00:00Z"},
    "guest": {"pid": 5002, "processStartedAt": "2026-01-01T10:01:00Z"}
  },
  "suites": ["multiplayer", "controller", "inputTiming", "reducedMotion"],
  "inputWindowsMs": [80, 200],
  "cycles": 5,
  "timeoutMs": 180000
}
```

For archived builds, replace `players` with the configured `build` identifier and `roles` array. Use the role `player` for a single-player accessibility run. Each Lab trial verifies its configured archive and retains its own launch and cleanup evidence. A soak stops at the first failed or incomplete cycle. The default is three cycles and the maximum is 30. The default deadline is two minutes and the maximum is one hour.

## Development adapter

The game must expose two custom player commands. The server calls only the pair selected by the caller's `adapter` prefix. A control command receives a unique `runId` for each cycle. Return `{"accepted":true}` after accepting an operation. Apply changes within that run's session and preserve the original state before the first change. The state command must be advertised as read-only and the control command as writable.

| Operation on `<adapter>_soak_control` | Required behavior and observed fields from `<adapter>_soak_state` |
| --- | --- |
| `join`, `disconnect`, `reconnect` | Join the session named by `runId`, sever the selected client's gameplay connection, then reconnect it. Report boolean `connected`, integer `memberCount`, `runId` and a numeric `sharedRevision` from replicated game state. The server checks group size, observes departure at the remaining peers, then checks agreement after recovery. Keep the development bridge available independently of gameplay networking. |
| `controller` | Exercise actual gamepad navigation and activation in the intended menu. Report `controllerOnly`, `focusAdvanced` and `activated` from the observed inputs and UI. |
| `inputTiming` | Apply the supplied `windowMs`, exercise the game input, and report `windowMs`, boolean `inputAccepted` and measured `inputLatencyMs`. The server compares the measurement against each configured window. |
| `reducedMotion` | Enable the game's reduced-motion profile and exercise its transition. Report `reducedMotion`, `cameraShake` and `transitionMotion` from the active presentation settings or observed transition. |
| `restore` | Restore original settings and session membership for this run. Make restoration idempotent and safe if the run never started on that role. Report `restored:true` only after verifying the original state. |

Attached runs use the scenario runner's concurrent barriers, read-only polling, assertion evidence and diagnostic capture. After a failed or canceled attached run, cleanup has a separate three-second budget and attempts restoration on each originally pinned player. A replacement process or changed credential is excluded. `CLEANUP_INCOMPLETE` identifies roles whose restoration could not be verified in the final cycle report.

The result gives completed pass count, elapsed time and a path to the full `soak.json` report under the scoped project. Attached cycle entries include step durations, observation rounds, recorded values and failure evidence. Lab entries link to each trial's detailed report. Timing and accessibility observations come from the game adapter, so its implementation determines which interaction and presentation paths the test covers.

[Configure Playtest Lab builds](playtest-lab.md)

## Run the Asterion showcase

Build the showcase Windows development player with the Unity Input System enabled. The packaged adapter prefix is `isle`. Launch two copies and use their actual PIDs and process start times with the example above. For a first check, use one cycle and input windows of 250 and 500 ms. A single player can run all three accessibility suites using the role name `player`.

In multiplayer mode, one of the processes binds a UDP relay on IPv4 loopback for the run UUID. Each player opens its own client socket and sends its observed prism count and quantized traveler position. The relay advances its revision when membership or survey state changes and publishes the member count, revision and aggregated prism count to all clients. The selected client's disconnect closes its socket. A subsequent reconnect creates a new client socket and waits for a replicated group revision. Both players must be on the same host.

The controller suite opens a field guide in the development player. Each process registers a private gamepad layout with background input support so an unfocused player can receive its own test events. The adapter removes this layout during cleanup. The gamepad drives field-guide focus and activates the selected crystal's distance readout through Unity Input System actions. The timing sweep measures queue-to-action latency using the realtime clock. The reduced-motion suite locks the camera and holds the rendered birds, falls, rotating crystals and film animation steady, then verifies their final transforms. Restoration removes the virtual device, closes the run's network sockets and resumes presentation updates. An idle session restores itself after 15 seconds without a request.
