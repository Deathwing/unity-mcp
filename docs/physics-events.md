# Check short physics interactions

Use `trace_physics_events` in Editor Play Mode or send `player_physics_events` through `unity_player_command` to a rebuilt development player. The trace installs one temporary component on the selected object. It observes Unity's physics callbacks without moving objects, changing simulation settings or sending input.

## Check a trigger crossing

Choose two active objects with one collider each. Start the session **before** the movement, with the objects separated.

```json
{
  "action": "start",
  "target": "/Courier",
  "other": "/Course/ScoreZone",
  "dimension": "3d",
  "seconds": 30
}
```

Save the returned `session`. Measure the initial score using a game observation. Move the actor separately and allow physics to process the crossing. Then stop the session and check the recorded events.

```json
{
  "action": "stop",
  "session": "SESSION",
  "expect": {"kind": "trigger", "enter": 1, "stay": 1, "exit": 1, "ticks": 1}
}
```

Read `assertion.status` for `passed`, `failed` or `inconclusive`. A successful command can report a failed assertion. The optional `ticks` check requires one enter followed by one exit and compares their fixed-step indices. In this example the exit must occur on the very next physics step. Use `kind: "collision"` for collision callbacks. All three expected counts are required. Omitting `expect` simply stops recording.

Read the score again independently. A correct trigger sequence does not establish that the game awarded a point. The Unity 6.4 fixture recorded enter and stay on the same step, then exit on the next step. Set the expected stay count for your game and physics configuration.

## Inspect and clear

```json
{"action": "read", "session": "SESSION", "afterSeq": 0, "limit": 16}
```

Use `nextAfterSeq` to page through up to 32 entries at a time, during or after the trace. Rows contain callback order, session-relative fixed tick, fixed time, render frame, object IDs, event kind and phase. A single rendered frame can contain several physics steps. The session also identifies both collider IDs. `dropped` counts all evictions from the 128-entry buffer and `missed` counts entries lost after this cursor. **Any eviction makes the assertion inconclusive**, including events already read. Expiry, detachment, uncertain timing and no observed physics step also prevent a passing assertion.

Stopping disconnects the observer immediately and schedules component destruction by the end of the frame. Use `{"action":"clear","session":"SESSION"}` to stop and discard the retained data. A new start replaces a stopped session. Only one session may be active. It expires after 1–120 unscaled seconds, checked when the bridge or Editor runs. Play Mode exit, assembly reload and player shutdown clear the session.

## Scope

- Choose `2d` or `3d` with the corresponding physics module installed and simulation set to Fixed Update. Manual stepping and other simulation schedules are outside the supported timing model.
- Use exact, unique active paths across loaded scenes. Escape `~` as `~0` and `/` inside a name as `~1`. The search is limited to 12,000 objects and 96 levels.
- Keep each collider and any attached rigidbody on the same GameObject. Compound colliders and subtrees over 2,048 objects are unsupported. Keep the pair active and unchanged throughout the test.
- Configure layers, triggers and bodies to deliver the intended Unity callbacks. The trace counts callbacks received at the selected target. It cannot prove the absence of geometric overlap or execution of another component's listener.
