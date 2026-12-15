# Save and reopen Photoshop layer effects

Use a recipe to keep a set of layer effects editable across Unity sessions. A recipe stores ordered effects, the source PSD's SHA-256 and optional Sprite references. You can reopen an old revision even after changing your scene. Keep the original PSD available. Unity stores the settings as a JSON TextAsset and does not embed or rewrite the PSD.

## Try the included PSD

Pass [psd-editable.json](../examples/design-sync/psd-editable.json) as the arguments to `unity_design_import`. It contains a small, original two-layer PSD for checking the workflow. The first import produces two Sprite rasters. The layer named **Art** has key `7`. The layer named **Mat** has key `9`. Use the example below to change Art while keeping Mat. You can try the import and render steps without opening Photoshop or Unity. Saving revisions and creating Sprite assets require the Editor.

## Save a revision

1. Call `unity_design_import` with `psdBase64`, `extractPixels:true` and `psdEffects:"editable"`. Check the returned `effectRecipe` and `spriteImport`. The [effect stack guide](design-sync.md#edit-an-effect-stack) covers the supported effects and limits.
2. To create Sprites, use [the Sprite preview and approval workflow](design-sync.md) with `spriteImport`. Keep its resulting `spriteMap`. You can save the recipe without a mapping if you only need the settings.
3. Choose an existing folder under the Assets authoring root. Send `unity_design_sync` a preview using the recipe from the importer, a short name and, optionally, the matching Sprite map. Names begin with an ASCII letter and contain up to 40 letters, digits, underscores or hyphens.

The following JavaScript uses a `call` function that returns the parsed result of an MCP tool call. It assumes `imported` contains the first import and `approvedSprites` the matching Sprite approval.

```js
const spriteFolder = "Assets/UI"
const name = "Badge"
const design = {
  name,
  effectRecipe: imported.effectRecipe,
  spriteMap: approvedSprites.spriteMap
}
const preview = await call("unity_design_sync", {
  action: "preview_recipe", spriteFolder, design
})
```

Check `preview.plan` for the path, source fingerprint, layer keys, effect counts, number of mapped Sprites and revision. Review the actual effect values in `design`. After approval, use the same inputs and the preview's plan hash.

```js
const saved = await call("unity_design_sync", {
  action: "apply_recipe", spriteFolder, design,
  expectedPlanHash: preview.planHash
})
const revision = saved.plan.revision
```

Keep the name, folder and full 64-character revision together. The revision is the SHA-256 of the JSON file. Its first 20 characters appear in the filename. The plan hash is a separate approval for this project and folder. A changed recipe or changed Sprite dependency invalidates that approval. A successful write returns the asset and metadata hashes and a checkpoint. The tool creates a new file and refuses to overwrite an existing revision. Use `dryRun:true` to preview without writing.

## Change one layer

Reopen the saved revision. Copy its recipe before editing so that the original remains available for comparison.

```js
const original = await call("unity_design_sync", {
  action: "read_recipe", spriteFolder, design: { name, revision }
})
const edited = structuredClone(original.effectRecipe)
const layer = edited.layers.find(item => item.key === "7")
if (!layer) throw Error("Choose an existing layer key")
const shadow = layer.effects.find(effect => effect.type === "shadow")
if (!shadow) throw Error("Choose a layer with a drop shadow")
shadow.enabled = false

const spriteMap = { ...original.spriteMap }
delete spriteMap[layer.key]
const next = await call("unity_design_import", {
  psdBase64, extractPixels: true, psdEffects: "editable",
  effectRecipe: edited, previousEffectRecipe: original.effectRecipe,
  spriteMap
})
```

Keep the original import options, including any button mappings. The example disables one shadow. Reuse mappings only for unchanged layers from the same revision. The Editor removes missing or changed Sprite references from `spriteMap` and lists their keys in `staleSpriteKeys`. Re-render those keys. Review `next.spriteImport`, approve the changed pixels and save a new recipe with its updated Sprite map. To update a scene, preview and approve the scene design separately.

## Combine effects on one layer

For an example with these styles already applied, send [psd-vector.json](../examples/design-sync/psd-vector.json) to `unity_design_import`. The two-layer design combines a closed vector cutout with a radial gradient, satin and a smooth inner bevel. Try changing the gradient's `kind` to `diamond`, toggling satin's `invert` and reversing the bevel with `down`. Check the opening in the center and the unchanged background layer after rendering again.

To try the new styles on the example, use the following array as `layer.effects` in place of disabling the shadow. Leave the other layer and its Sprite reference unchanged. The importer renders the stack from the source pixels each time.

```json
[
  {
    "type": "gradient", "enabled": true, "mode": "normal", "opacity": 1,
    "kind": "radial", "angle": 0, "scale": 85,
    "stops": [
      {"at": 0, "rgb": [237, 247, 255]},
      {"at": 1, "rgb": [41, 98, 202]}
    ]
  },
  {
    "type": "satin", "enabled": true, "mode": "multiply", "opacity": 0.3,
    "rgb": [60, 75, 120], "dx": 1, "dy": 0, "radius": 1, "invert": false
  },
  {
    "type": "bevel", "enabled": true, "mode": "normal", "opacity": 0.85,
    "angle": 120, "altitude": 30, "depth": 110, "radius": 1, "down": false,
    "highlight": [255, 255, 255], "highlightOpacity": 0.8,
    "shade": [5, 25, 68], "shadeOpacity": 0.5
  }
]
```

- A gradient can be `linear`, `radial`, `reflected` or `diamond`. Scale is a percentage from 1 to 1000. Omit both options to keep the original linear, 100% behavior.
- Satin uses a color, two signed pixel offsets, a blur radius and an inversion flag. Preview at the final display size.
- Smooth inner bevel uses a 1–32 pixel radius and depth from 1 to 1000. Set the lighting angle and altitude in degrees. Its highlight uses Screen and its shading uses Multiply.
- A supported source vector mask shapes the artwork before these effects. The recipe preserves the layer identity. To change the path geometry, revise the source and start a fresh import.

## Recovery and limits

- A changed PSD, reordered layer keys or a modified recipe file fails validation. Start a new import when the source art changes.
- Reopening an old revision recovers its settings. It leaves the active scene, newer assets and project history untouched. To restore a design, reopen it and use the normal Sprite and scene approvals.
- The Editor verifies the supplied references and tracks changes to them. It cannot infer whether a caller paired the correct art with each layer. Check thumbnails during Sprite approval.
- Version 1 accepts up to 32 artwork layers, eight effects per layer and 64 KiB of recipe data. Supported effects are editable through the recipe. A [saved compatibility image](design-sync.md#what-merged-preserves) can capture unsupported effects as one flattened Sprite.
