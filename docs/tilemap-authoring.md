# Paint and validate 2D Tilemaps

`unity_tilemap_authoring` creates and paints scene Tilemaps in Edit mode. Install the project's built-in 2D Tilemap module and use the updated Editor package. A preview computes the full cell change before writing.

```json
{
  "create":{"name":"Platforms","gridName":"Stage Grid","cellSize":[1,1],"collider":true},
  "brushes":[
    {"tile":"Assets/Tiles/Ground.asset","rect":{"min":[0,0],"size":[12,2]}},
    {"tile":null,"cells":[[5,1],[6,1],[5,0],[6,0]]},
    {"tile":"Assets/Tiles/Ledge.asset","line":[[8,3],[11,3]]}
  ]
}
```

For an existing layer, supply `target` with its scene handle. To add a layer to an existing Grid, set `create.grid` to that Grid's handle. A new layer gets a TilemapRenderer and an optional TilemapCollider2D. A new Grid uses rectangular XY cells. Brushes run in listed order, so the final brush on a cell wins. A rectangle includes its minimum cell and extends for its positive width and height. Lines include both endpoints. Paint one Z slice per call.

The preview reports the number of touched and changed cells and shows their old and new GUID/file IDs. `maxChanges` controls how many rows are returned. The digest covers every requested cell regardless of that limit. Apply by repeating the request with `"action":"apply"` and `"expectedPlanHash":"<planHash>"`. The guard checks the current cell contents, color, flags and transform of overwritten tiles, the destination and incoming tile asset dependencies. Undo restores the previous layer or removes the newly created objects. The tool leaves scene saving to the caller.

Use the resulting `tilemapId` to check collision setup and traversal in a bounded region.

```json
{
  "action":"analyze",
  "target":{"hierarchyPath":"/Stage Grid/Platforms"},
  "region":{"min":[0,-1],"size":[12,9]},
  "start":[1,2],
  "goals":[[10,4]],
  "profile":{"width":0.8,"height":1.8,"speed":5,"jumpSpeed":7,"gravity":12,"maxDrop":4}
}
```

The analyzer distinguishes solid tiles from painted cells without collision geometry. It reports absent, inactive, trigger-only and pending Tilemap colliders, and disabled Rigidbody2D simulation. Routes use the authored tile geometry even when the collider configuration needs attention.

Start and goal coordinates are **foot cells** immediately above a solid tile. The axis-aligned body needs headroom within the region. All profile dimensions and speeds use cell units and seconds. The search walks to neighboring cells, drops within `maxDrop` and checks ballistic jumps against swept body rectangles. Routes return their walk, drop and jump legs. Set `jumpSpeed` to zero to test walking and falling. A bounded search reports `budget_exhausted` when it runs out of checks.

Traversal covers one rectangular XY Tilemap slice with XYZ cell swizzle. Sprite collider contours count as full cells when their sprite has physics shapes. Cell gaps, interactions with other layers, one-way effectors and a particular controller's runtime behavior need an in-game check. Choose a region that includes overhead space for jumps. Its outside boundary counts as solid.
