# Guarded serialized edits

Use `unity_guarded_edit` when you need Unity to check the values you read before it makes a change. It edits one GameObject or component at a time in Edit mode. All comparisons and proposed values are checked before any field on that target is committed.

## Inspect and edit a scene component

```json
{
  "action": "inspect",
  "target": {
    "hierarchyPath": "/Root/Camera",
    "componentType": "UnityEngine.Transform"
  },
  "paths": ["m_LocalPosition"]
}
```

Copy the inspected value into `expected` and supply the new value separately. Use the returned `targetId` as `expectedTargetId` when the handle could resolve to a different object, for example after a hierarchy change.

```json
{
  "target": {
    "hierarchyPath": "/Root/Camera",
    "componentType": "UnityEngine.Transform"
  },
  "edits": [
    {
      "path": "m_LocalPosition",
      "expected": {"x": 0, "y": 2, "z": -5},
      "value": {"x": 1, "y": 2, "z": -5}
    }
  ],
  "dryRun": true
}
```

The preview returns each property's `before` and `after` value in `diff`. Omit `dryRun` to apply the edit. Unity repeats all comparisons at apply time, so a change made after the preview returns `STALE_EDIT` with the conflicting paths and current values. Inspect again and review the new state before retrying.

A scene edit leaves the scene unsaved and can be reverted in one Undo step. It can also run inside a transactional `unity_batch`.

## Edit a prefab asset

Use a target such as `{"prefabPath":"Assets/CameraRig.prefab","childIndices":[0],"componentType":"UnityEngine.Transform"}`. Omit `childIndices` to target the root. Indices are zero-based in sibling order. If the selected object has several components of the same type, pass the zero-based `componentIndex`. Use the inspected `targetId` to guard an index-based selection and `prefabSha256` as `expectedPrefabSha256` to guard the entire prefab file.

The write uses isolated prefab contents and reports the saved asset under `fileEffects`. Unity saves the file immediately, with a pre-write recovery checkpoint. A successful response includes a `recovery` tool call that restores the checkpoint only if the prefab and its `.meta` file still have the expected hashes and the asset has no unsaved changes. If Unity reports an uncertain save outcome, inspect the current files before using the checkpoint.

Prefab previews and inspection can run in a transactional batch. Apply prefab writes standalone or with `transactional:false`. Close the asset's Prefab Mode before editing it.

Use exact serialized property paths from `unity_get_object_data` or your asset's serialized fields. The tool supports booleans, integers, floats, doubles, strings, enums, vectors, colors, quaternions and rects, including existing array elements of those types. For a compound expected value, copy all components returned by inspection. For changes to array structure, object references or the hierarchy, use the relevant authoring tools.
