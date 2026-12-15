# Physics (3D PhysX, plus 2D notes) — Unity 6

**Unity 6 renames:** `Rigidbody.velocity` → `linearVelocity`, `drag` →
`linearDamping`, `angularDrag` → `angularDamping` (same for `Rigidbody2D`).
Old names are obsolete — code written from older docs fails to compile or
warns. `reflect get_type {typeName:"UnityEngine.Rigidbody"}` when in doubt.

## Tools

| Need | Call |
|---|---|
| Inspect colliders / body | `manage_physics {action:"get_colliders"\|"get_rigidbody", target}` |
| Queries | `manage_physics {action:"raycast", origin, direction, maxDistance, layerMask}`, `overlap_sphere {center, radius}`, `overlap_box {center, halfExtents}` |
| Gravity, solver, layer collision matrix | `manage_project_settings get/set {category:"physics"}` (`physics2d` for 2D); `get_settings` on `manage_physics` for a summary |
| Layers | `manage_project_settings add_layer {name}` |
| Add/tune components | `manage_gameobject {action:"add_component", target, componentType:"Rigidbody"}` + `set_properties {target, componentType:"Rigidbody", properties:{m_Mass:2, m_Interpolate:1, m_CollisionDetection:2}}` (`componentType` defaults to Transform — always pass it) |
| Simulate in edit mode | `run_command`: `Physics.simulationMode = SimulationMode.Script; Physics.Simulate(0.02f)` in a loop, restore mode after |

## Interaction rules (the ones that cause most bugs)

- A collision/trigger message needs at least one **Rigidbody** among the two
  objects (CharacterController counts for its own `OnControllerColliderHit`
  only). Two static colliders never report anything.
- Kinematic bodies are moved with `MovePosition`/`MoveRotation` in
  `FixedUpdate`; writing `linearVelocity` on a kinematic body does nothing.
  Kinematic vs kinematic/static only produce **trigger** messages, not
  collisions.
- Triggers: `isTrigger` on the collider + `OnTriggerEnter`; collisions:
  `OnCollisionEnter(Collision)`. Wrong signature = silently never called (no
  compile error) — check spelling and parameter type.
- Dynamic `MeshCollider` must be *Convex* (≤ 255 triangles hull). Concave
  mesh colliders are for static geometry only.
- Layer Collision Matrix filters BOTH collisions and triggers; queries use
  their own `layerMask`. In code `Physics.Raycast` defaults to
  `Physics.DefaultRaycastLayers` (excludes Ignore Raycast), but the
  `manage_physics` queries default to `layerMask:-1` = every layer
  INCLUDING Ignore Raycast, and hit triggers when `Physics.queriesHitTriggers`
  is on (default) — pass `~(1<<2)` (= -5) to match game code. `raycast` returns
  all hits (up to 20, nearest first), not just the first.
- Moving a collider by `transform` without a Rigidbody each frame = a
  "static collider moved" cost; give it a kinematic Rigidbody.

## Recipe: physics object that behaves

1. Collider sized to the visual (`get_colliders` → bounds; `capture_buffers`
   or `capture_multi_angle` to eyeball).
2. Rigidbody: realistic mass ratios (≤ 1:10 between touching bodies),
   *Interpolate* on player-visible bodies, *Continuous* (or Continuous
   Speculative) detection for fast small objects.
3. Uniform scale on physics objects; non-uniform scale on rotated children
   distorts primitive colliders.
4. Gameplay forces in `FixedUpdate`, input reading in `Update`.
5. Dedicated layers (Player, Enemy, Projectile, Environment) + matrix rows
   unticked for pairs that never interact (cheaper and fewer bugs).

## Verify

- Static checks: `manage_physics raycast` from the spawn point downward
  must hit ground at the expected distance; `overlap_sphere` at spawn should
  return nothing but the ground (overlaps → depenetration explosions).
- Edit-mode simulation (`Physics.Simulate` loop) returns final positions —
  deterministic, no play mode needed. Call `Physics.SyncTransforms()` after
  teleporting objects in the same step.
- Play mode: `wait_for {condition:{findType:"Game.Ball", member:"transform.position.y", op:"lessThan", value:0.6}}`
  then `capture_multi_angle`; `record` for motion over time.
- Callbacks: log with a tag and read `read_console {contains:"[Hit]", afterIndex, session}`.

## Pitfalls

- Tunneling: thin colliders + fast bodies → continuous detection, thicker
  colliders, or raycast-ahead.
- Overlapping colliders at start (ragdolls, stacked spawns) explode from
  depenetration, not from joint settings; separate them or raise
  `maxDepenetrationVelocity`.
- Sleeping bodies don't wake when you move a static collider under them;
  `WakeUp()` or move with a kinematic body.
- Time scale 0 stops `FixedUpdate`; `Time.fixedDeltaTime` scales with it only
  if you scale it yourself.
- Inactive objects and disabled colliders are invisible to queries.
- `Physics.autoSyncTransforms` is off: transform writes reach PhysX at the
  next simulation step — queries in the same frame see old positions.

## 2D physics

- Separate engine (Box2D): `Rigidbody2D` (Dynamic/Kinematic/Static),
  `Collider2D`, `Physics2D.*` queries, `OnCollisionEnter2D`/`OnTriggerEnter2D`.
  3D and 2D never interact; `manage_physics` queries are 3D — use
  `run_command` with `Physics2D.Raycast`/`OverlapCircle` for 2D.
- Tilemap walls: `TilemapCollider2D` + `CompositeCollider2D` (see
  `2d-sprites-and-tilemaps.md`).
- Settings: `manage_project_settings {category:"physics2d"}`.
