# Gameplay replay

`unity_play_agent` saves `gameplay.json` in a new `Library/UnityMCP/Journeys/run-*` directory in the scoped project. A recording contains the objective, outcome, the initial settled observation and up to 16 subsequent move results. Each frame has the target, elapsed milliseconds and normalized gameplay state. An interrupted recording may have zero frames or a final pending target.

## Inspect a run offline

Pass the `replayPath` returned by the play agent to `unity_replay`. Frame numbers start at zero. Omitting `frame` returns the last recorded observation.

```json
{"action":"scrub","replayPath":"Library/UnityMCP/Journeys/run-example/gameplay.json","frame":1}
```

Use `action: "diff"` with `replayPath` and `comparePath` to compare two runs. The result lists differing frame indices, actions and observations, including missing frames. It also compares the objectives and outcomes. Comparisons ignore elapsed time and tolerate a world-space position difference of up to 0.25 units. Both files must be JSON files in the scoped project, each at most 64 KiB.

Use `action: "diagnose"` with the same path arguments to compare two opt-in mission traces. It reports the first differing state observation in their common window, relevant recorded writes, nearby events and frame references. [Mission traces](mission-trace.md)

## Reproduce a recorded run

Prepare the intended starting state in the development player. Call `unity_replay` with `action: "play"`, `replayPath`, `pid` and `processStartedAt`. Supply the original trusted `adapter`, `targets` and `exit` for custom objectives. Default island recordings use the same defaults as the play agent.

Playback checks the initial observation before issuing the first move and compares each resulting observation before advancing. A divergence reports its frame, expected state and observed state. For a matched blocked run, the result reports `outcome: "matched"` and `recordedOutcome: "blocked"`. Playback rejects incomplete recordings. The recorded actions select only destinations in the caller's objective. Player identity and command names are derived from the live call.

Use `sample` instead of `frame` with `scrub` to inspect the rolling observation window. The result includes its length and the number of earlier samples dropped. Action frames remain independently available for the complete run. Replaying a recording that used alternate destinations requires the original caller-approved `waypoints` in the same order. Replay reads ordinary, single-link project files through checked directories.
