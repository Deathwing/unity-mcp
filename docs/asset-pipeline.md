# Asset preparation

Use `unity_asset_pipeline` in stable Edit mode. `inspect` accepts a model or Mesh asset. It reports vertices, triangle counts, non-triangle indices, submeshes, local bounds, normals, UV0 and readability. Readable meshes with up to 250,000 vertices also report the number of non-finite vertex positions. The report lists up to 128 meshes.

All preparation operations use `preview`, followed by `apply` with the same arguments and the preview's `expectedPlanHash`.

## Model import

```json
{"action":"preview","operation":"modelImport","path":"Assets/Models/Bridge.fbx","settings":{"isReadable":false,"generateSecondaryUV":true}}
```

Choose one or more of `isReadable`, `generateSecondaryUV` and `importBlendShapes`. Apply checkpoints the asset and its metadata, reimports the model and checks the requested settings. A changed import dependency hash invalidates the plan. To recover the previous importer state, restore the returned checkpoint with `unity_manage_asset_checkpoint`.

## Channel packing

```json
{"action":"preview","operation":"packChannels","path":"BridgeMasks.png","channels":{"r":"Assets/Textures/Occlusion.png","g":"Assets/Textures/Roughness.png","b":"Assets/Textures/Metallic.png"}}
```

Each output channel receives the red bytes from its named readable source texture. Inputs must have identical imported dimensions of at most 2048 × 2048. Omitted RGB channels default to zero and omitted alpha defaults to 255. Packing creates a new PNG under the configured authoring root and imports it as linear, uncompressed texture data without mipmaps. The input textures keep their original import settings.

## Scene geometry

```json
{"action":"preview","operation":"addBoxCollider","target":{"hierarchyPath":"/Bridge/Deck"}}
```

A MeshFilter with finite, nonzero local extents can receive a new BoxCollider matching its mesh bounds. Existing 3D colliders block the operation.

```json
{"action":"preview","operation":"setupLods","target":{"hierarchyPath":"/Bridge"},"levels":[{"height":0.6,"renderer":{"hierarchyPath":"/Bridge/Detailed"}},{"height":0.1,"renderer":{"hierarchyPath":"/Bridge/Distant"}}]}
```

Supply two to eight descending screen-relative heights and one distinct renderer per level. Each renderer must belong to the selected root's hierarchy and be free of other LODGroups. Geometry simplification and authoring the lower-detail meshes are separate steps. Apply adds a new LODGroup, assigns the selected renderers and recalculates bounds. Scene component changes support Undo. Save the scene to retain them.
