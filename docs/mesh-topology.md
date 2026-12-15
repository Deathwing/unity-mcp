# Mesh topology and architectural openings

Use `manage_probuilder` with `action:"topology"` in stable Edit mode. These operations work on static triangle meshes without requiring ProBuilder. A ProBuilder object's MeshFilter can supply the source. Its shared mesh, scene object, UVs and ProBuilder data stay untouched. The result is a new Unity Mesh asset. Use `convert_to_probuilder` on a separate placement if you need further ProBuilder editing.

## Cut a doorway

```json
{
  "action": "topology",
  "name": "North wall",
  "position": [0, 2, 0],
  "size": [6, 4, 0.5],
  "topology": {
    "op": "opening",
    "width": 2,
    "height": 2.5,
    "bevel": 0.06,
    "path": "Assets/Architecture/NorthWall.asset"
  }
}
```

Check `mesh`, `clearance`, `bridgeQuads` and `planHash`. Repeat the request with `topology.expectedPlanHash` set to the preview hash. Top-level `dryRun:true` always previews. The destination must be unused under the authoring root. The optional new scene object has a MeshRenderer and a non-convex MeshCollider. Only the scene placement participates in Undo. The saved asset stays on disk.

Use `size` to start with a centered box, or replace it with a scene `target` or `topology.source` Mesh .asset path. The source must be a closed box aligned to its local axes. Coordinates use the mesh's local units, ignoring scene transform scale. The opening runs through Z, centered on X plus optional signed `offset`. Height starts at the lower Y edge plus `sill` (default 0, positive for a window). The optional bevel widens both lips. Jambs, header and any sill bridge the two faces, with a separate trim slot. For a named placement, pass a top-level `materialAssetPath` for the final material slot. Otherwise a default contrasting trim material is assigned. Mesh assets store submeshes. Renderer materials belong to the placement.

## Other operations

- `topology:{op:"status"}` reports the standalone operations, ProBuilder installation and experimental Boolean backend separately. Arbitrary CSG is unavailable. The rectangular cut uses explicit face construction.
- `inspect` audits a closed mesh selected with target or source. It reports a content hash, local bounds, volume, edge count, winding, vertex fan validity and UV/normal checks. Invalid topology fails with an explanation.
- `bevel` chamfers all twelve edges of an axis-aligned box and closes its eight corners. Supply a positive `bevel` below the shortest half extent.
- `bridge` joins two open boundary loops. Supply `first` and `second` arrays of 3–128 distinct vertex indices in matching order. Do not repeat the endpoints. Each new quad visits first[i], first[next], second[next], second[i]. Use simple loops with no twists and check the result against the intended solid.
- `subdivide` splits each triangle into four using edge midpoints. Bridge and subdivision retain submesh groups and rebuild flat normals and planar UV0. They discard unrelated vertex channels and skinning. `export` copies an already valid static mesh.

Use readable sources with up to 40,000 triangles, 120,000 vertices and 32 populated triangle submeshes. Output must have two opposite uses per welded edge, one connected fan per vertex, positive signed volume, finite unit normals and nondegenerate UV triangles. Vertex matching uses exact positions. The checks do not prove global nonintersection or clearance for an arbitrary character controller. Reopen using `inspect` with the saved path, and test the collider in the destination scene.
