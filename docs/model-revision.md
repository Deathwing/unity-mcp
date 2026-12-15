# Review a revised Blender model in Unity

Use `unity_model_revision` in Edit mode when an artist sends a new static model for a prop already placed in a scene. The tool reads Unity's imported meshes. Blender, a running add-on and access to the original project file are unnecessary.

## Stage a selection from Blender

The optional [Blender add-on](../examples/blender-stage/unity_stage.py) exports a static hierarchy and writes a preview request. It opens no listener and sends no commands to Unity. You can also export the FBX manually as described below.

1. In Blender 5.2, open **Preferences → Add-ons → Install from Disk**, choose `unity_stage.py` and enable **Stage Unity Model Revision**.
2. In Object Mode select **only the top-level object**. The exporter includes its descendants. Use visible local meshes and empties with at least one mesh. Apply modifiers first on a working copy. Remove animation, constraints, instances, rigs and shape keys. Use Metric or None and unit scale 1.
3. Choose **File → Export → Stage Unity Model Revision**. Enter the absolute local project root containing `Assets` and `ProjectSettings/ProjectVersion.txt`, a new revision such as `Bridge_03` and the existing scene path such as `/Harbour/Bridge`. Start the revision with a letter and use up to 64 ASCII letters, digits, hyphens or underscores.
4. Wait for Unity to import `Assets/UnityMcpStage/Bridge_03.fbx`. Start with default FBX import settings. The exporter uses Y up, −Z forward and FBX unit scaling. It strips texture paths and copies no textures. Check scale and orientation in the preview.
5. From the project root, inspect `UnityMcpStage/Bridge_03.manifest.json` for the FBX byte count, SHA-256, Blender version, export options, Blender world matrices, mesh counts and material slots. Send the contents of `UnityMcpStage/Bridge_03.preview.json` to `unity_model_revision` in Edit mode. The request keeps existing materials and leaves capture off. Add mappings, tolerances or a capture as needed before approval.

Use a trusted project on a filesystem with hard links. Keep the staging folders on the same volume and avoid concurrent directory changes. The exporter refuses linked paths, existing output names and orphan FBX metadata. It publishes the FBX last. An interrupted export can leave JSON files outside `Assets`. Check them before retrying with a fresh name.

To check the add-on from this repository, give the [smoke test](../examples/blender-stage/smoke.py) a **new** absolute directory under an existing scratch folder. It creates a project fixture, exercises refusals and imports the exported hierarchy back into Blender.

```sh
blender --background --factory-startup --disable-autoexec --offline-mode --python-exit-code 1 --python examples/blender-stage/smoke.py -- /absolute/scratch/NewFixture
```

## Stage a bridge

1. Keep the current export and its `.meta` intact. Export the revision to a **fresh** path such as `Assets/Art/Bridge/Bridge_03.fbx`. Wait for Unity to import it. Overwriting a live FBX would change every instance before review.
2. Keep the original root axes and export scale. Include two empties at deck height, one near each end. Give the deck and each railing a separate mesh so a single enclosing box does not span the passage.
3. Keep the existing scene bridge with its collider, scripts and LODGroup. Supply a renderer and socket mapping from the new export to this scene hierarchy. Use `.` for a root. All other paths are relative to the corresponding root and case-sensitive.

For example, send this preview to `unity_model_revision` with the scene open.

```json
{
  "target": { "hierarchyPath": "/Harbour/Bridge" },
  "sourceAsset": "Assets/Art/Bridge/Bridge_03.fbx",
  "rendererMap": {
    "Deck": "Visual/Deck",
    "WestRail": "Visual/WestRail",
    "EastRail": "Visual/EastRail"
  },
  "materials": "keep",
  "socketMap": { "Entry": "Anchors/West", "Exit": "Anchors/East" },
  "maxSocketDrift": 0.02,
  "maxSocketAngle": 3,
  "maxPlacementDrift": 0.05,
  "maxPivotDrift": 0.05,
  "maxSizeDelta": 0.10,
  "walk": { "from": "Anchors/West", "to": "Anchors/East", "height": 1.8, "radius": 0.3 },
  "capture": true
}
```

Save that JSON alongside the art workflow. Reuse the paths for later revisions, changing the source filename. The tool also accepts imported OBJ models and project prefabs. For a character with a skeleton, use [model migration](asset-migrate.md).

### Recover moved renderer paths

You can omit `rendererMap` when relative paths match or there is just one renderer on each side. If the artist regrouped several meshes, preview without the obsolete mappings. For example, a staged `Revised/Deck` can match `Visual/Deck` by the name `Deck`. On a failed match, look for `suggestedRendererMap`. The tool suggests only unique, case-sensitive static renderer names with unambiguous paths, skipping targets already in use. It preserves any explicit mappings you sent.

Review the suggestions, fill in any remaining paths and send the result as `rendererMap` in a new preview. Suggestions alone never authorize a swap. Check repeated names such as left and right `Rail` meshes manually.

## Read the preview

- **Renderers.** Check the target IDs, old and incoming mesh assets, material slot IDs, existing mesh and material overrides and the list of extra renderers that remain untouched. `keep` retains scene materials by slot. `source` replaces those references, including material overrides. Both modes replace the mapped MeshFilter mesh, including any prior mesh override. All other scene components stay in place.
- **Scale and pivot.** The incoming mesh uses the existing renderer transform. Compare its staged pivot with the retained pivot. `sizeDelta` measures changes along world bounding-box axes. `pivotDrift` measures how far the box center shifts relative to the retained pivot. Size and pivot limits are optional and apply per renderer. Root placement and export-node transforms are never copied.
- **Placement.** After aligning the export root with the scene root, the tool compares each corner of the incoming mesh's local bounding box at its exported and proposed world positions. The largest distance is `placementDrift`. Set `maxPlacementDrift` in world units to catch rotated, mirrored, scaled or moved export nodes, even when the mesh still fills the same space. This is a conservative box measurement. It does not compare individual vertices.
- **Sockets.** The tool aligns the export root with the scene root, then measures socket positions in world units. Missing or ambiguous required paths and excessive drift block apply. The default allowance is 0.02 world units. To enforce orientation as well, supply a nonempty `socketMap` and set `maxSocketAngle` between 0 and 180 degrees. Otherwise `angleDegrees` is informational. The scene sockets remain in place.
- **Collision and LODs.** Compare `retained` with `staged`. The current scene collision and LOD references remain active. Imported collision and LOD settings are informational. A renderer's `retainedOldMeshColliderIds` lists MeshColliders on the same object that will keep its previous visual mesh. Verify those contact surfaces and check separate collision objects too. Moving a collider between preview and apply invalidates approval.
- **Image.** Preview draws all mapped static meshes side by side, with the original on the left. Both views share one orthographic camera framed around their combined bounds. The illustration omits surrounding objects and draws all mapped LODs together. A graphics device is required for the image.

### Check a passage

The optional `walk` uses two target paths in `socketMap`. It samples a straight line between the retained floor positions at roughly one radius per step, up to 129 samples. Each sample needs a solid target surface within 0.05 world units below the line or 0.02 above. An upright capsule tests clearance against solid scene colliders. Triggers are ignored.

Review `beforeBoundsOverlaps` and `proposedBoundsOverlaps` for potential visual obstruction. A proposed mesh box crossing the sampled body volume blocks apply, even when collision is unchanged. Bounding boxes can overestimate an arch, diagonal railing or concave mesh. Separate meshes make the check more useful. Narrow gaps between samples may go undetected.

## Apply, play and reverse

When `compatible` is true, repeat the same request with `"action": "apply"` and `"expectedPlanHash"` set to the preview's `planHash`. The tool repeats the checks and delegates the reviewed swap to [asset migration](asset-migrate.md). A changed plan returns `STALE_PLAN`. An incompatible revision has no approval hash. Inspect `problems` and preview again after corrections.

Check `after` for the actual renderer IDs, material slots and bounds. Before saving, run the game's own crossing in Play mode from both ends and compare the result with a baseline run. The sampled path cannot simulate controller logic, movement timing or animation. Exit Play mode and use the single **Migrate visual asset** Undo step to reverse the swap. Verify the original mesh and repeat the crossing. Keep each applied export in the project while scene references still use it.
