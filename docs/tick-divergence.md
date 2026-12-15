# Diagnose multiplayer tick divergence

Instrument the same point in each client's simulation update. Supply the game's authoritative tick and the subset of replicated state to compare. For example, after resolving a tick on the Unity main thread, record the score and the simulated position.

```csharp
#if DEVELOPMENT_BUILD || UNITY_EDITOR
UnityMCP.Runtime.PlayerFlightRecorder.SimulationTick(tick, new {
    score,
    position = new { x = simulatedPosition.x, y = simulatedPosition.y }
});
#endif
```

Arm a [flight recorder](flight-recorder.md) on each client before the interval, run the reproduction, freeze each recording, then export its timeline. Select recordings from distinct processes, from the same match and simulation epoch. Local Unity frame numbers and process clocks can differ.

The [Last Ferry crew test](crew.md#verify-two-through-eight-local-player-processes) with `--flight` exercises this comparison on a real match with packet loss, a disconnect and an offline recovered guest. It uses the crew's authoritative revision as its tick and compares the session, controller, mission sequence, battery location, move and handoff counters and serialized mission.

```json
{
  "action": "compare",
  "timelines": {
    "host": "Library/UnityMCP/Journeys/run-host/timeline.json",
    "guest": "Library/UnityMCP/Journeys/run-guest/timeline.json"
  },
  "fromTick": 120,
  "throughTick": 180,
  "fields": ["/score", "/position"],
  "tolerance": 0.001
}
```

Send this request to `unity_flight_recorder`. Comparison works offline with two to eight scoped project JSON files. The interval defaults to the earliest and latest ticks in those recordings. Fields are optional JSON Pointers, with `~1` for a literal slash and `~0` for a tilde. Omit fields for a recursive comparison of the entire observed state. Absolute numeric tolerance defaults to zero. A missing field differs from a field with a null value.

A divergence receipt identifies the field paths, values by role, last agreeing tick and source event sequence and frame on each player. At most 32 field differences from the earliest mismatching observation appear in the reply. `differenceCount` includes the remainder.

A tick is comparable when it has one sample per role and the selected state is available. If an earlier tick is missing or ambiguous, the receipt gives `firstObservedDivergentTick` and leaves `firstDivergentTick` null. Duplicate ticks, omitted values and uncovered intervals appear under gaps. A counter rewind requires evidence from a single epoch. An `agreed` result covers the selected fields and the entire requested interval.
