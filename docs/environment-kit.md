# Environment kits

Use `unity_environment_kit` in Edit mode to place approved prefabs under named scene anchors. Author models, materials, lights, effects and audio in ordinary Unity prefabs. Keep the scene area and anchors separate from the generated placements.

## Define a reusable kit

Save a JSON manifest as a TextAsset under `Assets/` or `Packages/`. Each source has a kit-local ID and resolves to a prefab asset. Use its asset GUID to follow moves or renames. Supply both a path and GUID when the path should still point to that particular asset.

```json
{
  "kitId": "harbor",
  "sources": [
    {"id": "dock_day", "assetPath": "Assets/Harbor/DockDay.prefab"},
    {"id": "dock_storm", "assetPath": "Assets/Harbor/DockStorm.prefab"}
  ],
  "placements": [
    {
      "id": "dock",
      "anchorPath": "Waterfront/DockAnchor",
      "sourceId": "dock_day",
      "localPosition": [0, 0, 0],
      "variants": {
        "storm": {"sourceId": "dock_storm", "localEulerAngles": [0, 15, 0]}
      }
    }
  ]
}
```

Placement IDs identify generated placements within a kit and area. An anchor path resolves unique child names relative to the selected area. Omit it to use the area itself. Local position and rotation default to zero, and scale defaults to one. Each named variant can override the source, anchor, position, Euler angles or positive scale on a placement. A placement uses its base values if it has no override for the selected variant.

## Review and apply a variant

```json
{
  "action": "preview",
  "target": {"hierarchyPath": "/Harbor"},
  "manifestPath": "Assets/Harbor/Environment.json",
  "variant": "storm"
}
```

Review the placement rows and the reported asset GUIDs. Pass the same parameters with `action: "apply"` and the returned `planHash` as `expectedPlanHash`. The tool checks the current plan before modifying the scene. The change is one Undo step. Save the scene explicitly to keep it. To test a kit in a blank second scene, create the same anchor hierarchy under a new area and use that area as the target.

You can pass `kitId`, `sources` and `placements` inline in place of `manifestPath`. The default variant is `day`. Applying the same configuration to an unchanged area results in zero changes. An omitted placement remains in the scene and is reported in `retainedOmitted`.

## Preserve designer work

Apply tracks generated placements by persistent scene references. It preserves hand-placed objects and skips managed placement changes when it detects manual moves, deletion, prefab overrides, or extra objects in the placement it would change. A conflicting object name stays in place. Switching an eligible placement to another prefab keeps the previous instance inactive, so switching back can reuse the same scene object. The tool does not write prefab files or their `.meta` files.

For a memory or build-size comparison, start with a fresh scene for each variant and apply it once. A scene that has switched variants still references the inactive prefab instances.

Use `{"action":"set_lock","target":{"hierarchyPath":"/Harbor/Restricted"},"locked":true}` to protect that area and its descendants. Clear the lock before asking the tool to change the protected area. The preview identifies locked placements and retained overrides.
