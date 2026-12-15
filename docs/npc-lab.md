# NPC lab

`npc_lab` evaluates an observer's perception and movement choices from scene data. Supply the observer as `target` or `instanceId`. For an individual query, supply a `subjectId` in the same scene or a world-space `destination`. NPC decisions are diagnostic suggestions. The tool does not drive game AI or move the observer.

* `sense` measures distance and angle from local +Z, then queries solid colliders along the line of sight. `range`, `fov`, `obstacleMask`, local `eyeOffset` and subject-local `aimOffset` configure the sensor. The first foreign blocker is identified by GameObject ID. A saturated hit buffer is marked and yields a conservative visibility result.
* `route` samples both endpoints against Unity's baked NavMesh using the observer's agent type, area costs and mask. With no agent it uses the first configured agent type. `areaMask` and `snapDistance` override query constraints. The response includes snapped endpoints, route status, length, corner count and up to 1024 corners.
* `decide` follows a visible subject if reachable. Otherwise it investigates a supplied `lastSeen` point when sight is lost, patrols when there is no remembered point, or observes when the requested route is unavailable. The `intent` shows the choice before checking the route. The ordered `trace` records which sensor and route conditions produced the final `decision`.
* `rehearse` evaluates 1–32 ordered `steps` from the same observer pose. Each step contains one `destination` or `subjectId` and uses the outer sensor and route settings. A visible aim point replaces the remembered `lastSeen` position even if navigation fails. Later occluded steps can investigate that position. Supply a top-level `lastSeen` to seed a rehearsal. Each call maintains its own memory.

For example, use `{"action":"decide","instanceId":"123","subjectId":"456","eyeOffset":[0,1.5,0],"aimOffset":[0,1,0],"range":16,"fov":100,"lastSeen":[8,0,2]}`. Read `route.status` to distinguish a complete or partial path from an off-mesh endpoint.

To check how sight changes along a route, sample points on each side of an occluder.

```json
{
  "action": "rehearse",
  "instanceId": "123",
  "eyeOffset": [0, 1.5, 0],
  "steps": [
    { "destination": [0, 1, 8] },
    { "destination": [4, 1, 8] },
    { "destination": [0, 1, 10] }
  ]
}
```

The top-level `trace` contains a record per step, in input order. Each record includes the zero-based `step`, `previousDecision`, sensor results, current `intent` and `decision`, and the remembered point after the step. Use each record's `trace` and optional `route` to diagnose a decision. The summary includes `stepCount`, `visibleCount`, `finalDecision` and the final `lastSeen` point. Rehearsal samples the current scene without advancing time, moving GameObjects or issuing navigation commands.
