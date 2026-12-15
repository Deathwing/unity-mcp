# Terrain and world building — Unity 6

A Terrain = `Terrain` + `TerrainCollider` components sharing one
`TerrainData` asset (heightmap, splat/alphamaps, terrain layers, trees,
details). The asset is the data — save it under Assets and version it.

## Tools

| Need | Call |
|---|---|
| Create terrain (size, resolutions, saved TerrainData), inspect | `manage_terrain {action:"create"}`, `{action:"get"}` |
| Heights (noise, flatten, raise/lower, smooth, ramp, crater, plateau) | `manage_terrain set_heights {mode, circle or region, strength, falloff, …}`; `import_heightmap` / `export_heightmap` (16-bit PNG/RAW); `sample_height {points}`. Only exotic generators need `run_command` `TerrainData.SetHeights` (values 0–1 of terrain height) |
| Terrain layers / painting splat maps | `manage_terrain add_layer {texture, normalMap, tileSize}` (creates the `.terrainlayer`), `paint_layer` (brush), `paint_by_rule {layer, slopeRange, heightRange}` (auto-texture), `remove_layer` |
| Trees | `manage_terrain add_tree_prototype {prefab}` (root needs MeshRenderer or LODGroup), `place_trees {prototype, count or density, seed, slopeRange, heightRange, minDistance}`, `clear_trees` (by prototype and/or area) |
| Details (grass) | `manage_terrain add_detail {texture}` (grass billboard, default `renderMode:"grass_billboard"`) or `{prefab}` (instanced mesh), then `paint_details {detail, density, erase}` |
| Optional tools | `com.unity.terrain-tools` (sculpt brushes, noise) — editor UX, not needed for scripted work |
| Look | `capture_multi_angle` (overview), `camera_capture` from player height |

## Recipe: playable outdoor area

1. Plan scale first: 1 unit = 1 m. Terrain 500×500 m, height 100–600 m,
   heightmap resolution 513 or 1025 (2ⁿ+1). Changing resolution later
   resamples (loses detail).
2. Heights: `set_heights {mode:"noise", octaves, amplitude, seed}` →
   `{mode:"flat"|"plateau", region|circle, height}` for play spaces/paths →
   `{mode:"smooth"}`. Each call is one Ctrl+Z step; `dryRun:true` previews
   the stats. (If you must script it, write the whole array in one
   `SetHeights` — per-sample calls are slow.)
3. Layers: 4 layers per pass is the cheap path in URP (more layers = extra
   passes); `add_layer` each, then `paint_by_rule` by slope/height
   (`slopeBlend`/`heightBlend` soften edges; weights are renormalized for you).
4. Trees: LOD prefabs via `add_tree_prototype` + `place_trees` (slope/height
   filters, `minDistance`); Tree collider only on trees that block movement.
   Details: `add_detail` with a grass texture (billboards) or a mesh prefab
   (GPU-instanced), then `paint_details`; detail distance/density are the
   main cost knobs.
5. Neighbours: multiple tiles → `Terrain.SetNeighbors` /
   *Auto Connect* + same grouping id; matching edge heights.
6. Player: NavMeshSurface on the terrain (see `navigation-ai.md`); physics
   raycasts against `TerrainCollider`.

## Verify

- `manage_terrain get`: size, resolutions, layers (+coverage), tree/detail
  prototypes, `treeInstanceCount`, height stats.
- Heights sanity: `manage_terrain sample_height {points:[[x,z],…]}` (height,
  steepness, layer weights) for spawn and key points; `manage_physics
  raycast` down to confirm the collider matches.
- Look: `capture_multi_angle` for layout; player-eye `camera_capture`; check
  texture tiling (repetition visible from a distance → larger tile size or
  detail variation), seams between tiles.
- Cost: `manage_profiler counters` (tris, draw calls) at the busiest view;
  Pixel Error 5–10 and Basemap Distance tuned; tree/detail distances.

## World-building notes

- Large worlds: split into scenes per region and load additively
  (`SceneManager.LoadSceneAsync(..., Additive)`), keep a persistent core
  scene; floating-point precision degrades beyond ~5 km from origin —
  origin shifting for huge worlds.
- Static flags (batching, occlusion, GI) on world props;
  Occlusion Culling bake for dense interiors/cities (`unity_pipeline`
  baking or the Occlusion window).
- LOD Groups on every repeated mesh; impostors/billboards for distant trees.
- ProBuilder (`manage_probuilder`, needs `com.unity.probuilder`) for
  blockouts before final art: `create_shape {shape:"Cube"|"Stairs"|"Arch"|…,
  size, position, rotation}`, `get_mesh_info` (per-face direction labels for
  picking `faceIndexes`), `extrude_faces {faceIndexes, distance}`,
  `set_face_material`, `delete_faces`, `convert_to_probuilder` (an existing
  mesh).

## Pitfalls

- Terrain created without a saved `TerrainData` asset lives in the scene
  only and duplicates break — always save the asset.
- Duplicating a terrain GameObject shares the SAME TerrainData: edits affect
  both. Copy the asset for independent tiles.
- Heightmap values outside 0–1 clamp; heights are relative to terrain
  height, not world Y.
- Alphamap resolution independent from heightmap; brushes/scripts writing
  alphamaps must use alphamap coordinates.
- URP Terrain Lit material required; a BiRP terrain material renders pink.
- Trees from non-LOD prefabs without a Tree/LODGroup component may not
  billboard and cost full mesh draws at distance.
