# Replace a model on an existing character or prop

`unity_asset_migrate` takes mesh and material data from a project model or prefab and applies it to existing scene renderer components. Scripts, Animator controllers, avatars, transforms, renderer references and LODGroup references retain their identities. The donor asset is read-only. Work in Edit mode with the updated Editor package.

Preview the model pair first. Paths in maps are relative to the selected root on each side. Use `.` for a root.

```json
{
  "target": {"hierarchyPath": "/Characters/Guide"},
  "sourceAsset": "Assets/Characters/GuideV2.fbx",
  "rendererMap": {"Model/Body": "Visual/Body"},
  "boneMap": {"Rig/RightHand": "Skeleton/Hand_R"},
  "attachments": [{"targetPath": "Equipment/Lantern", "sourceSocket": "Rig/RightHand/LanternGrip"}],
  "materials": "source",
  "fitCollider": "."
}
```

Each donor MeshRenderer or SkinnedMeshRenderer needs one existing target of the same kind. The tool matches relative paths automatically and also accepts a single renderer on each side with different paths. Review `retainedExtraRenderers` for equipment and other target renderers outside the mapping. A missing target renderer, an ambiguous path, or a duplicate destination blocks the entire apply.

For skinned meshes, the report lists donor-to-target bones, target IDs and the largest per-element bind-matrix difference. Unmapped bone paths fall back to unique target names. Supply explicit paths for renamed or ambiguous bones. A difference greater than 0.01 blocks the swap. For a bone absent from the old mesh's bind poses, preview uses the existing scene pose. Put the rig at rest first. Existing blend shapes must have names present on the donor mesh. Their current weights survive changes in index.

`materials: "keep"` preserves target material slots by index. `"source"` copies the donor's shared material references. The selected slot count must match the new mesh's submesh count. A socket transfer uses the donor socket's local position, rotation and scale on its mapped target parent. Other attachments stay on their existing transforms. Unity's prefab-instance reparenting restrictions apply.

Compare `beforeBounds`, `proposedBounds`, `feetHeightDelta` and equipment `worldTravel` in the preview. The feet measurement compares renderer bounds bottoms. Animation poses and scene contact require a separate check in Play mode. Optional collider fitting adjusts one box, capsule or sphere around the combined incoming bounds in that collider's local space. Capsule fitting preserves its longitudinal axis. Trigger and physics-material settings stay on the existing collider.

For scene geometry evidence, supply a signed `environmentMask` selecting floor and obstacle layers. Each renderer and transferred attachment reports pre-swap and proposed bounds intersections with solid scene colliders. A center ray from 10 cm above the bounds bottom to 2 m below measures the gap to a supporting surface. The queries skip triggers and the target hierarchy and report saturated buffers. Attachment rows also list body renderer bounds that overlap the item's original or proposed bounds. These are broad-phase checks. A hand touching a held item or an irregular mesh's empty bounding-box corner can register an overlap.

To apply, repeat the same request with `"action": "apply"` and `"expectedPlanHash": "<planHash from preview>"`. A changed plan produces `STALE_PLAN`. Add `"capture": true` to obtain an inline PNG contact sheet with the original on the left and the replacement on the right. The receipt includes pixel-difference metrics and separate capture status for each view. The views frame their respective model bounds. Use the bounds to compare absolute scale.

Apply creates one scene Undo step. Review the result before saving the scene. The tool handles compatible existing renderer layouts. Adding a different rig topology, changing an importer's avatar mapping or synthesizing missing geometry requires separate authoring.
