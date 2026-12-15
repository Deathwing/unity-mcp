# Editable level recipes

`level_builder` builds a hierarchy of normal scene GameObjects in the active scene. Use it in Edit mode outside Prefab Mode. Every primitive has an editable transform, renderer and collider. Grove prefabs keep their asset connection.

| Recipe | Generated geometry |
| --- | --- |
| `island` | Elliptical island of stepped ground cells with seeded relief |
| `road` | Straight road along world Z or a banked spline with rails and a camera path |
| `bridge` | Elevated span with decks, side rails and supporting piers |
| `interior` | Floor, exterior walls, entrance gap and alternating interior partitions |
| `cave` | Enclosed passage with seeded rock walls, ceiling and level floor |
| `grove` | Seeded trees using trunks and crowns, or vegetation instances from a prefab palette |

Preview a bridge with `{"action":"preview","recipe":"bridge","name":"North crossing","width":5,"length":24,"height":3,"density":6,"x":10,"y":0,"z":20}`. The response lists the pieces, their bounds and a `planHash`. Repeat the parameters with `"action":"apply"` and the hash in `expectedPlanHash`. The operation occupies one Editor Undo step. Save the scene to retain the geometry and generated ownership record.

Width and length control the XZ footprint. Height controls elevation, passage clearance or tree height. Density sets the cell resolution, segment count or tree count. The anchor defaults to the world origin for new roots. An explicit `seed` reproduces island relief, cave roof variation and grove layout. For vegetation, supply a single `prefabPath` or `palette:["Assets/Trees/Oak.prefab","Assets/Trees/Pine.prefab"]`. Each chosen prefab is uniformly scaled to the generated tree height. Inspect the piece bounds for actual prefab extents.

To regenerate, preview with the prior `rootId` and the desired recipe parameters, then apply its hash. If the scene has been reopened, resolve the saved root's current object ID first. The root must remain at scene level with unit scale and identity rotation. Regeneration rebuilds owned pieces with new object IDs. Direct children you added and generated objects containing manually added children are preserved. Reparenting a piece outside the root releases it from regeneration. To retain hand-edited geometry inside an area, include world-space locks, for example `"lockedAreas":[{"minX":4,"maxX":9,"minZ":18,"maxZ":24}]`. Existing pieces touching the rectangle survive and proposed pieces whose bounds touch it are skipped. Locks are request parameters and must be repeated on future regenerations. Inspect `createCount`, `removeCount`, `preserveCount` and `skippedCount` before applying.

The inert ownership component lives in the player-compatible `UnityMCP.LevelMetadata` assembly. Generated geometry uses regular Unity components and has no runtime dependency on the Editor tool or development-player bridge.

## Banked spline roads

Pass `recipe:"road"` with `spline` to build a two-lane road with a continuous deck, mesh colliders, lane markings, guard beams, paired posts and an elevated camera route. Omitting `spline` keeps the straight road recipe. The spline workflow runs without Unity Splines. To also build a native `SplineContainer` named `CameraPath`, set `nativeCamera:true` in a project with `com.unity.splines`. Preview reports `nativeAvailable`. A missing package blocks an explicit native request.

```json
{
  "action": "preview",
  "recipe": "road",
  "name": "Hillside",
  "width": 6,
  "spline": {
    "knots": [
      { "position": [0, 0, 0] },
      { "position": [4, 2, 22], "bank": -5 },
      { "position": [6, 4, 44] },
      { "position": [3, 6, 66], "bank": 6 },
      { "position": [-1, 8, 88], "bank": 5 },
      { "position": [-3, 9, 110] }
    ],
    "samples": 16,
    "railSpacing": 4,
    "maxGrade": 0.25,
    "cameraHeight": 2.5,
    "includePath": true
  }
}
```

Check the proposed `changedSections`, `remove`, maximum grade, seam gap and rail spacing. Repeat with `action:"apply"` and the matching `expectedPlanHash`. Save the scene to retain the editable knots and generated meshes. Use the returned `rootId` to preview a partial edit. For example, the following changes the second knot and restores its automatic tangent.

```json
{
  "recipe": "road",
  "rootId": "<current road ID>",
  "spline": {
    "edit": { "index": 1, "position": [1, 2.4, 22], "bank": -8, "tangent": "auto" }
  }
}
```

Apply this edit with its own preview hash. To insert or delete knots supply the full replacement `knots` array. The scene root's **Unity Mcp Road** component also exposes the shape in the Inspector. After editing it, preview with the root ID and `spline:{}` to regenerate from the stored shape. Other settings default to the last saved values. A preview returns `shape` in Unity's serialized form, including explicit XYZ fields and the manual tangent flag.

- Use 2–32 knots in local coordinates relative to the root. Set world `x`, `y`, `z` only at creation. Heights come from the supplied knots. The tool leaves terrain untouched. Keep the root unparented with unit scale and identity rotation.
- Each span is a cubic Hermite curve. An optional `tangent:[x,y,z]` gives the derivative in local units per span. Automatic tangents use the neighboring positions. Bank rolls around the forward vector in degrees from −35 to 35. Width is 2–64 units. Use 4–32 samples per span (default 16). Adjust the knots or sample count if a segment is shorter than 0.01 units, longer than 20 units or turns too sharply.
- `maxGrade` limits absolute rise divided by horizontal run (default 0.3). The solver checks sampled centerline tangents, deck seam positions, local folds and projected overlaps of nonadjacent deck quads. It rejects overpasses. Inspect terrain clearance and the intervals between samples independently.
- `railSpacing` caps the distance along each sampled rail between posts (0.5–25 units, default 3). The limit is 512 posts total. For custom posts, specify `railPrefab:"Assets/Props/Post.prefab"` at creation. Use a visible prefab with its pivot at the base, local Y up, local Z forward and a top near 0.9 units. Asset identity is fixed for that root. The tool keeps instances connected and preserves their scale. The deck carries the road collider. Painted lines and beam strips are visual.
- `cameraHeight` offsets points along the banked deck normal (0.1–50 units, default 2). `includePath:true` returns the sampled route as world XYZ triples in `points`. A native track uses linear knots at these samples and returns `cameraId` on apply. Bind this track to a dolly separately. The tool leaves existing cameras alone.
- Rebuilds retain the identity of matching objects and replace mesh references only on changed sections. A knot edit can affect adjacent derivatives. Hand-placed children survive in retained sections. Restore moved or deleted owned pieces and changed generated geometry before rebuilding. Retiring a section with extra children, unsupported components or prefab overrides can block the operation. The straight recipe's rectangle locks, dimensions other than width, vegetation options and seed do not apply. Each apply occupies one Undo step.
