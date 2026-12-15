# Bake a mesh distance field for VFX

Use `manage_vfx_graph` with `action:"bake_sdf"` in Edit mode. This workflow creates a signed-distance Texture3D from a closed static mesh. Optionally create a Visual Effect Graph that positions particles on the surface and uses the same texture for collision. No render pipeline is installed or activated by the tool.

```json
{
  "action": "bake_sdf",
  "path": "Assets/Effects/StatueField.asset",
  "sdf": {
    "source": "Assets/Models/Statue.asset",
    "resolution": 32,
    "padding": 3,
    "graphPath": "Assets/Effects/StatueParticles.vfx"
  }
}
```

For a scene object, omit `sdf.source` and supply a top-level `target` with a MeshFilter. For an asset, use a Mesh saved as the main object of an `.asset` file. A reviewed [topology export](mesh-topology.md) is one way to create one.

1. Preview the source audit, local bounds, voxel size, estimated memory, output paths and pipeline. Check the planned resolution against the thinnest part of the shape. Preview performs no GPU bake or asset writes.
2. Repeat the request with `sdf.expectedPlanHash` set to the preview's `planHash`. Top-level `dryRun:true` always previews. Outputs must be unused paths under the authoring root. These asset writes persist outside scene Undo.
3. Inspect `samples.inside`, `samples.outside`, `samples.centerSample`, `samples.nearSurfaceVoxels` and `samples.zeroCrossing`. The tool reads the saved asset after import and checks the measurements. The inside and outside probes select extrema. The crossing interpolates between adjacent voxels of opposite sign along X. The center can lie outside a hollow shape.
4. If you supplied `graphPath`, instantiate the saved graph with `manage_vfx_graph` action `instantiate`, then use `play`, `simulate` and `get_info` with its target. The `SurfaceField` parameter supplies both the surface position and collision blocks. Inspect the result with `get_graph`. The receipt verifies saved data links. Those links alone cannot demonstrate particle motion. Render the effect and verify collisions in the destination scene. GPU alive counts update asynchronously.

## Coordinates and limits

The bake uses mesh-local coordinates. Place the effect in the same frame as the mesh. `center` is the local bounds center. `extent` is the **full side length** of the padded cube. A sample at normalized texture coordinates `uvw` represents `center + (uvw - 0.5) * extent`. Multiply a normalized distance by `extent` for local units. Negative distances are inside. Scene transform scale and skinning are excluded. The optional graph supplies the cube center and size to both field transforms and verifies local particle simulation after import. The particles follow the effect when it moves.

- Choose 16, 32 or 64 voxels per side. Padding is 2 through one quarter of the resolution, default 2. At least two voxels must span the shortest mesh dimension. Fine features can disappear at low resolution.
- The mesh requires a readable triangle surface with exact matching edge positions, consistent outward winding and positive volume. Maximum input is 40,000 triangles, 120,000 vertices and 32 populated submeshes. The baker receives a packed copy to protect the original mesh buffer flags.
- The GPU supplies distance magnitudes. The tool resolves inside and outside independently with parallel rays through the mesh, counting crossings along X. `signCorrections` counts nonzero voxels where this differs from the native baker. Keep surfaces free of self-intersections. Nested shells use even–odd fill. Unpaired crossings or more than 16 million projected triangle checks block the bake.
- The texture uses a single half-precision channel without mipmaps and clamp addressing. The preflight estimate includes temporary grids, geometry and readback, with a 96 MiB limit. Actual driver allocations vary.
- Requires a Visual Effect Graph package with `MeshToSDFBaker`, compute shaders, 3D floating-point texture writes and GPU readback. A graphics device is required. Graph creation also needs an active URP or HDRP pipeline, the Simple Loop template and compatible SDF blocks. Close VFX Graph windows before applying. Omit `graphPath` for a texture-only bake.
