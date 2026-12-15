# Generate a biome from prefab palettes

`unity_world_authoring` scatters prefab instances on existing 3D surfaces. A signed layer mask selects solid ground, which can include terrain or mesh colliders. Each candidate casts down through the specified world-space box. World height, slope in degrees and coherent noise determine which biomes are eligible.

```json
{
  "name": "North hillside vegetation",
  "center": [0,20,0],
  "size": [80,60,80],
  "seed": 2026,
  "groundMask": 256,
  "obstacleMask": 512,
  "samples": 400,
  "limit": 96,
  "noiseScale": 15,
  "biomes": [
    {
      "name": "Meadow",
      "slope": [0,28],
      "noise": [0,0.55],
      "height": [-5,100],
      "spacing": 1.4,
      "density": 0.8,
      "alignToNormal": true,
      "assets": [
        {"path":"Assets/Plants/Grass.prefab","weight":4,"scale":[0.8,1.3]},
        {"path":"Assets/Plants/Flowers.prefab","weight":1,"scale":[0.9,1.1]}
      ]
    },
    {
      "name": "Rocky ground",
      "noise": [0.55,1],
      "spacing": 3,
      "assets": [{"path":"Assets/Rocks/Boulder.prefab","yaw":[-45,45]}]
    }
  ]
}
```

By default the generator shuffles and jitters a grid so a limited number of placements covers the search area. Use `distribution: "random"` for independent uniform samples. A local seeded random sequence controls the samples, biome and asset selection, density, yaw and scale. The Editor's global random state is preserved.

Biome `weight` selects among overlapping eligible rules. Asset `weight` selects within a biome. Biome `spacing` gives the footprint diameter at scale 1. The generator scales each footprint with the chosen asset multiplier and rejects overlapping footprints in world XZ. The optional obstacle mask checks a footprint sphere against solid scene colliders. Choose prefab pivots at ground level and spacing appropriate for their size. The footprint is a placement rule, independent of the prefab's detailed mesh or collider shape.

Preview returns each accepted position, rotation, scale multiplier, ground collider ID, noise, slope and footprint radius. Rejection counts identify missing ground, unmatched biomes, density skips, obstacles and spacing conflicts. A seed reproduces a layout for the same assets, collider geometry, rules and Unity physics implementation.

Repeat the parameters with `"action":"apply"` and the preview's `expectedPlanHash`. Apply repeats the queries and checks the resulting layout and donor dependency hashes. It creates a new named group with one child per populated biome. The generated objects retain their prefab links. Use a distinct group name for another layout. An optional `parent` selects a loaded scene object with unit world scale. One scene Undo step removes the generated group. Saving the scene remains a separate action.
