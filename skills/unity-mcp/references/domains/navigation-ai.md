# Navigation (AI Navigation package) — Unity 6

Unity 6 navigation = `com.unity.ai.navigation` 2.x: component-based
`NavMeshSurface` (bake per surface, stored as an asset next to the scene),
`NavMeshModifier`, `NavMeshModifierVolume`, `NavMeshLink`, plus the engine's
`NavMeshAgent` / `NavMeshObstacle`. The old Navigation-window "static" bake is
deprecated — don't build on it.

## Tools

| Need | Call |
|---|---|
| Install | `manage_packages add {packageId:"com.unity.ai.navigation"}` |
| Surface / agent / obstacle components | `manage_gameobject add_component {componentType:"Unity.AI.Navigation.NavMeshSurface"}` / `"UnityEngine.AI.NavMeshAgent"` / `"UnityEngine.AI.NavMeshObstacle"` + `set_properties` |
| Bake a surface | `navigation {action:"preview_surface", instanceId, agentTypeId, assetPath}` → `apply_surface` with the same arguments and `expectedPlanHash` (bakes the colliders under the selected object and writes the NavMeshData asset). Other setups: `invoke_member call {target:"/Level", component:"NavMeshSurface", member:"BuildNavMesh"}` (edit mode; then save the NavMeshData asset — see below) |
| Link two platforms | `navigation {action:"preview_link", instanceId, agentTypeId, start, end}` → `apply_link` with `expectedPlanHash` |
| Check a route | `navigation {action:"route", agentTypeId, start, end}` |
| Agent types (radius/height/step/slope) | `navigation {action:"agents"}` lists them; `manage_project_settings get/set {category:"navigation"}`; or `UnityEngine.AI.NavMesh.CreateSettings()` via `run_command` |
| Query the mesh | `run_command`: `NavMesh.SamplePosition`, `NavMesh.CalculatePath`, `NavMesh.CalculateTriangulation()` (vertex/area counts) |
| See it | `capture_multi_angle` won't draw the navmesh; build a debug mesh from `CalculateTriangulation` in `run_command` (temporary GameObject), capture, then delete it |

## Recipe: walkable level + chasing agent

1. Geometry on a dedicated layer (e.g. `Environment`); `NavMeshSurface` on
   a level root with *Collect Objects* = Children (or Volume), *Use
   Geometry* = Physics Colliders for stable results with render-only detail.
2. Exclusions/areas: `NavMeshModifier` (*Ignore From Build* or *Override
   Area* = Not Walkable / custom cost) on props; modifier volumes for zones.
3. Bake → `BuildNavMesh()`. In edit mode the result lives in memory: persist
   with a `run_command` that creates the asset (`AssetDatabase.CreateAsset(surface.navMeshData, "<scene folder>/NavMesh-Level.asset")`)
   and marks the scene dirty, then `manage_scene save`.
4. Agent: `NavMeshAgent` with the matching Agent Type id, speed, angular
   speed, acceleration, `stoppingDistance` > 0; place it ON the mesh
   (`SamplePosition` within 1–2 units) — an agent spawned off-mesh errors
   "not close enough to the NavMesh".
5. Gaps/jumps: `NavMeshLink` (width, bidirectional) between surfaces.
6. Dynamic blockers: `NavMeshObstacle` with *Carve* (+ *Carve Only
   Stationary*) — carving is expensive; don't carve fast movers.
7. Logic: `agent.SetDestination(target)` only when the target moved
   meaningfully or on a timer, not every frame for many agents.

## Verify

1. After baking: `run_command` → `NavMesh.CalculateTriangulation()` vertex
   count > 0, and `NavMesh.SamplePosition(spawn, out hit, 2, NavMesh.AllAreas)` true.
2. Reachability: `NavMesh.CalculatePath(a, b, NavMesh.AllAreas, path)` →
   `path.status == PathComplete` for every pair that must connect (spawn →
   objectives); `PathPartial` = a gap or missing link.
3. Play mode, in two waits — `remainingDistance` reads 0 before a path
   exists, so waiting on it alone passes instantly:
   1. `wait_for {condition:{findType:"UnityEngine.AI.NavMeshAgent", member:"hasPath", value:true}, timeoutSeconds:5}`
      (the path is computed; `hasPath` stays false while `pathPending`).
      Timing out here = no path (off-mesh agent, unreachable target).
   2. `wait_for {condition:{findType:"UnityEngine.AI.NavMeshAgent", member:"remainingDistance", op:"lessThan", value:0.5}, timeoutSeconds:20}`
      — use a value just above the agent's `stoppingDistance`.

   `findType` binds the lowest-instance-id agent; for several agents use
   `reflect get_value` per target or a tagged log. `record` a contact sheet
   of the chase.
4. Console since snapshot: no "SetDestination can only be called on an active
   agent that has been placed on a NavMesh".

## Pitfalls

- `remainingDistance` is meaningless (0, or `Infinity` when unknown) until
  the path is computed — check `!pathPending && hasPath` first, in code and
  in `wait_for`.
- Agent Type mismatch between surface and agent → agent "not on NavMesh"
  though the mesh is visible.
- Moving a `NavMeshSurface` object after baking moves the mesh only if the
  data is re-added; rebake or use runtime `BuildNavMesh` for procedural
  levels (async: `UpdateNavMesh`).
- Agents and Rigidbodies fight: set the Rigidbody kinematic, or drive with
  `agent.updatePosition = false` and apply `nextPosition` yourself.
- Very small `voxelSize` = huge bake time and memory; keep default (radius/3)
  unless details are lost.
- Off-mesh links in code: check `agent.isOnOffMeshLink` if you animate jumps
  manually (`autoTraverseOffMeshLink = false`).
