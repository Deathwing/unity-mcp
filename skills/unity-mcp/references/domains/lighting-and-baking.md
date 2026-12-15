# Lighting and baking — Unity 6 URP

Decide the lighting model first, then set it up once per scene:

| Model | Use for | Setup |
|---|---|---|
| Realtime only | dynamic time-of-day, prototyping | Lights *Realtime*, no baked GI; ambient from skybox |
| Baked indirect (Mixed lights, *Baked Indirect*) | most games | Static geometry *Contribute GI*, lightmaps + probes, realtime direct shadows |
| Shadowmask | many static shadows, cheaper far shadows | Mixed lights, Lighting Mode *Shadowmask* |
| Fully baked | mobile/VR, static scenes | Lights *Baked*, no realtime shadows |

## Tools

| Need | Call |
|---|---|
| Lights, intensities, shadows | `manage_gameobject create`/`set_properties` on `Light` (+ `UniversalAdditionalLightData`) |
| Bake / bake status / clear | native `manage_rendering`: `bake_lighting` (async by default; `wait:true` blocks with progress) → `bake_status`, `bake_cancel`; `bake_reflection_probes {target?}`; `clear_baked {confirm:true}` (deletes lightmaps) |
| Static flags (Contribute GI, Reflection Probe Static…) | `run_command` `GameObjectUtility.SetStaticEditorFlags` (one Undo group) |
| Lighting settings asset, environment, fog | `manage_rendering get_lighting` first, then `set_lighting {properties (RenderSettings: ambientMode, skybox, sun, fog…), bakeSettings (LightingSettings: lightmapper, lightmapResolution, mixedBakeMode, …), lightingSettingsPath (create + assign when the scene has none)}` |
| Shadow distance/cascades/resolution | URP asset (`manage_rendering`) |
| Look | `camera_capture`, `capture_multi_angle`, `visual_baseline` |

## Recipe: baked-indirect scene

1. Static environment meshes: *Contribute GI* static flag, Receive GI =
   Lightmaps; small/detailed props: Receive GI = Light Probes (saves lightmap
   space).
2. Lightmap UVs: model importer *Generate Lightmap UVs* for meshes without
   UV2 (`run_command` on `ModelImporter.generateSecondaryUV` + reimport via
   `manage_asset import`).
3. Main directional light *Mixed*; fill lights *Baked*; few *Realtime*.
4. Indirect for dynamic objects: Adaptive Probe Volumes (URP 17: enable
   *Light Probe System = Adaptive Probe Volumes* on the URP asset, add a
   global Probe Volume) or classic Light Probe Groups around walkable space.
5. Reflection Probes in each distinct area (baked), box projection indoors.
6. Lighting settings: GPU lightmapper, lightmap resolution 10–40 texels/unit
   for previews, raise for final; *Auto Generate* OFF (deterministic bakes).
7. Bake: `manage_rendering bake_lighting` (async), poll `bake_status`. Long bakes: `manage_editor set_auto_tick always` first, back
   to `auto` after. A bake running while you edit the scene restarts or
   invalidates — don't mutate during the bake.

## Verify

1. Bake completes: `bake_status` shows not running; `read_console` since snapshot
   has no "lightmap UV overlap/missing UV" warnings.
2. `find_project_assets {query:"t:LightingDataAsset"}` — data asset exists
   next to the scene; `manage_scene save`.
3. `capture_multi_angle` + `camera_capture` from the player camera; compare
   against a pre-change baseline with `visual_compare` (look at the heatmap:
   seams, black spots = overlapping/missing UVs, light leaks at wall joins).
4. Dynamic objects: move one through the level in play mode and `record` — it
   must pick up probe lighting (no flat-black or over-bright pops).

## Pitfalls

- Everything black after bake → objects static but no lightmap UVs, or
  intensity multipliers 0, or the scene's Lighting Settings asset missing.
- Light leaks: thin single-sided walls; give walls thickness or enable
  double-sided GI on the material.
- URP per-object light limit: Forward path limits additional lights per
  object (8); *Forward+* removes that limit — switch on the Universal
  Renderer for light-heavy scenes.
- Realtime shadow cost scales with shadow-casting lights × cascades; point
  light shadows = 6 renders. Check with `manage_profiler counters
  {names:["Render/Shadow Casters Count"]}` (exact names: `list_counters
  {filter:"Shadow"}`) and `frame_debugger events {filter:"Shadow"}`.
- Ambient: Environment Lighting Source = Skybox needs a skybox material; a
  missing one gives flat grey ambient.
- Light intensity units: URP has no physical light units (lux/lumen/EV are
  HDRP only) — intensities are unitless multipliers; keep them consistent
  across the scene and don't copy HDRP values.
- Baked data is per scene: additively loaded scenes need their own bake or a
  bake with all scenes loaded together (Lighting Scenarios for APV).
- Bakes in `-batchmode` without a GPU fall back to CPU and are slow; run
  them in a graphics-enabled editor.
