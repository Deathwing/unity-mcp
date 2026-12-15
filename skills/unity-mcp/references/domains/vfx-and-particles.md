# VFX: Particle System and VFX Graph — Unity 6 URP

| | Particle System (Shuriken) | VFX Graph (`com.unity.visualeffectgraph`) |
|---|---|---|
| Simulation | CPU | GPU (compute) |
| Counts | hundreds–low thousands | 100k+ |
| Physics collisions / triggers / per-particle C# | yes | depth-buffer/SDF collisions only, no C# callbacks |
| Platforms | all | needs compute shaders (not WebGL; check low-end mobile) |
| Use for | gameplay FX, hits, small bursts, anything mobile/web | big ambient effects, swarms, magic, GPU-heavy showpieces |

## Tools

| Need | Call |
|---|---|
| Create/inspect a ParticleSystem, set modules (main, emission, shape, color/size over lifetime, renderer…), play/simulate | `manage_particles` |
| VFX Graph assets and `VisualEffect` components: create, inspect exposed properties, set them, send events | `manage_vfx_graph` |
| VFX Graph contexts, operators, blocks and wiring | `manage_vfx_graph`: `list_node_types`, `get_graph`, `edit_graph` |
| Raw module fields | `get_object_data {target, componentType:"ParticleSystem"}` (serialized names like `InitialModule.startLifetime.scalar`) + `manage_gameobject set_properties` |
| Particle materials | `manage_material create` with `Universal Render Pipeline/Particles/Unlit` (or Lit), `assign` to the `ParticleSystemRenderer` |
| Look at it | edit mode: simulate to a time, then `camera_capture`; play mode: `record` (contact sheet over the effect's lifetime) |
| Find a particle/VFX pack in the Asset Store | `manage_asset_store search_store {query:"fire", category:"vfx/particles", freeOnly:true, sort:"rating"}` → owned ones: `download` / `import`; free ones the user adds to My Assets first (details in `addressables-and-assets.md`) |
| Use an owned Asset Store particle/VFX pack | `manage_asset_store list_cached {query:"particle"}` → `inspect` → `import` |

## Recipe: hit spark (Particle System)

1. Main: Duration 0.5, Looping off, Start Lifetime 0.2–0.4, Start Speed 4–8,
   Start Size 0.05–0.1, Simulation Space *World*, Max Particles small (50),
   Play On Awake on if spawned per hit, Stop Action *Destroy* or *Disable*
   (pooled).
2. Emission: one Burst of 15–30 at t=0, Rate over Time 0.
3. Shape: Cone/Hemisphere facing the hit normal
   (`manage_particles set {properties:{shape:{shapeType:"Cone", angle:25, radius:0.05}}}`).
   Shape `angle`, `arc` and `rotation` are DEGREES (as serialized);
   `startRotation` and rotation-over-lifetime values are radians.
4. Color over Lifetime (fade alpha to 0), Size over Lifetime (shrink).
5. Renderer: Billboard or Stretched Billboard (speed scale) with an
   additive/alpha URP particles material; sorting fudge for transparency
   order.
6. Spawn from a pool; `Play()` on reuse, never `Instantiate` per hit in hot
   paths.

## Recipe: ambient effect (VFX Graph)

`get_graph {asset}` exposes node paths, settings, input/output slot paths,
data links and context flow links. Node/slot paths describe one snapshot;
use `expectedSha256` and inspect again after every saved edit.
`edit_graph` operations: `add_node {id,type,parent?,settings?}` (blocks need
a context parent), `set_setting {node,setting,value}`, `set_slot {node,slot,value}`,
`connect`/`disconnect {from:{node,slot},to:{node,slot}}`,
`link_flow`/`unlink_flow {from:node,to:node,fromIndex?,toIndex?}`, `remove_node {node}`.
Slot paths are strings. Earlier add_node aliases work within the same call.
Edits validate on a transient copy; `dryRun:true` never saves it. Close VFX Graph
windows before editing. Settings/values support scalars, enums, Vector2–4/Color,
asset paths/guids, curves (`"bell"`, or `{keys:[[t,v],…],tangents:"linear"}`),
and gradients (`{stops:[[0,"#FF0000"],[1,"#0000FF"]],mode:"Blend"}`).
`add_parameter {id,name,type,value?,exposed?}` authors the blackboard; types include
float/int/uint/bool, Vector2–4/Color, AnimationCurve, Gradient, Texture2D/3D and Mesh.
The parameter alias's output slot `"0"` can be wired normally. `set_parameter`
`{node,value?,name?,exposed?}` edits it, and `remove_node` removes it.
`get_graph` includes parameter metadata; `list_exposed` reads saved defaults.
Complex structs and VFX subgraph authoring remain package-specific.
Graph internals are version-sensitive; live validated on VFX Graph 17.6.
After saving, inspect console compile errors and render
the effect; structural validation alone does not prove a visible GPU effect.

1. Create the asset from a template (`manage_vfx_graph`), add a
   `VisualEffect` component referencing it.
2. Expose the knobs code/designers need (Spawn Rate, Color, Bounds Size) as
   blackboard properties; set them per instance via `manage_vfx_graph`
   (runtime: `SetFloat`/`SetVector4`/`SendEvent`).
3. Set explicit bounds (or *Recorded* bounds) — wrong bounds = effect culled
   when its center leaves the view.
4. Capacity per system as low as the look allows (memory is preallocated).

## Verify

1. Console since snapshot: no VFX compile errors ("Exception while compiling
   expression graph"), no particle material warnings.
2. Edit-mode look: simulate to mid-lifetime (`manage_particles` simulate /
   `ParticleSystem.Simulate(t)` via `invoke_member call`), `camera_capture`
   framed on it; or play mode + `record {action:"start", fps:30, maxSeconds:2}` → contact
   sheet shows the full arc.
3. Cost: `capture_ab {target, mode:"isolate"}` shows screen coverage
   (overdraw risk); `manage_profiler counters` before/after;
   `frame_debugger events {filter:"Particle"}` / VFX for draw count.
4. Lifecycle: after the burst, the object is disabled/destroyed per Stop
   Action. Disable: `wait_for {condition:{target:{instanceId}, member:"activeInHierarchy", value:false}}`
   with the GameObject's `instanceId` from `manage_gameobject find`
   (`hierarchyPath`/`name` targets only resolve ACTIVE objects;
   `ParticleSystem` has no `isActiveAndEnabled`). Destroy: `manage_gameobject
   find` no longer lists it. To judge whether an effect can be visible use
   `activeInHierarchy`, not `activeSelf` (`find`'s `active` field) — an
   active effect under an inactive parent renders nothing.

For unattended play-mode validation, check `Application.runInBackground`.
With it disabled, an unfocused editor can answer MCP requests while its player
simulation does not advance (`playFrozen` in `manage_editor is_playing`).
Enable it temporarily for the live test, restore the original value afterward,
and return auto-tick to its original mode. A player that is already paused
resumes only when `Application.runInBackground` changes from false to true
(`run_command`), not through `manage_project_settings`.
GPU count readback is asynchronous; use `capture_ab` to prove that the effect
contributes pixels, alongside `get_info` and console checks. Allow a few rendered
frames for GPU resource initialization after entering play mode.

## Performance rules

### Graph extensions and validation

`create_subgraph {path,kind:"operator"|"block"}` creates native `.vfxoperator`
or `.vfxblock` assets. `edit_graph` supports `add_subgraph {asset,parent?}`,
including GPU-event context subgraphs; cycles are refused. Parameters support
`isOutput`. `configure_system {node,settings,bounds}` controls capacity, strips
and bounds; get reports typed system settings and persisted bounds slots.
`replace_output` switches supported mesh/strip outputs and rewires flow links.
Use `list_node_types` and get to select APIs present in the installed package.
Native graph error reports and compilation must pass before an edit is saved.

`unity_preview_asset {asset,outputPath,playMode:true,time:2,performance:true}`
collects graph diagnostics, live particle count, capture footprint and optional
counters. It runs the loaded project's scripts during play mode. It restores
editor state even after failure; cleanup failures include a recovery token.
`asset_preview list/end` can recover an orphan temporary scene. Close the VFX
graph editor before disk checkpoint restoration.

- Overdraw is the main cost: big translucent quads over the screen kill
  mobile GPUs. Fewer, smaller particles; opaque/alpha-clip where possible.
- Collision module *World* mode is expensive; use Planes or Low quality, or
  no collision.
- Sub-emitters multiply counts; cap Max Particles everywhere.
- Lights module: each particle light is a real light — avoid on mobile.
- Off-screen: Culling Mode *Automatic*/*Pause* for looping systems.
- VFX Graph: compute is cheap per particle but each system has fixed
  dispatch overhead — merge tiny systems; avoid many VisualEffect instances
  of a heavy graph.

## Pitfalls

- Particles invisible: material missing/pink (BiRP shader), sorting behind
  opaque geometry, scale mode *Local* under a tiny parent, or Max
  Particles 0.
- Simulation Space *Local* on moving emitters drags the trail with them;
  *World* for trails/smoke.
- Changing a ParticleSystem module from code needs the module struct copy:
  `var main = ps.main; main.startSpeed = 5;` (assigning on a temp works
  because modules are interfaces to the native object).
- Captures of particles are nondeterministic unless you fix the random seed
  (`useAutoRandomSeed = false`) and simulate to a fixed time — required for
  `visual_baseline`.
