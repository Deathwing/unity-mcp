# Update a uGUI menu from a design

`design_sync` (`unity_design_sync` in an MCP host) creates and updates ordinary scene objects in Edit Mode. It requires `com.unity.ugui`. Supply JSON inline, so the designer's export can stay outside the project. The tool uses no service credentials, scripts on the generated objects or hidden project metadata.

## Start with a captured Figma frame

Call `unity_design_import` with [figma.json](../examples/design-sync/figma.json) as the arguments. This offline server tool accepts an inline [Figma REST frame](https://developers.figma.com/docs/rest-api/file-node-types/) or [GET file nodes response](https://developers.figma.com/docs/rest-api/file-endpoints/) in `figma`. Export the complete subtree without a depth limit. For multiple results, supply the returned map key as `nodeId`, for example `"42:1"`. Omit credentials. The converter reads no paths and makes no service calls.

The example produces Menu at (0, 0), Resume at (32, 96) inside Menu and Caption at (4, 2) inside Resume. The root becomes a child of the target. Each design pixel maps to one Canvas unit. Node IDs become layer keys. List solid frame or rectangle IDs in `buttonIds` to create buttons. Wire their actions in Unity.

On `readyForPreview: true`, review `warnings` and pass just the returned `design` as the `design` field of a `design_sync` preview below. Save the converted design for the next revision. Keep button IDs consistent between exports. On failure, check `location` and `error` for the first blocker. No partial design is returned.

Limit the request to 256 KiB and the selected tree to 64 nodes including the frame. Use visible frames, groups, rectangles and single-style text with unique sibling names. Containers can be unpainted. Use one solid or mapped image fill per graphic. Mixed text runs, visible strokes and effects, masks, rounded corners, rotated nodes and children outside a clipping frame are rejected. The converter checks clipping at export size only. Unity receives no clipping masks, font assets or prototype interactions. Compare new text with the original because Unity centers it in its built-in font.

### Resize a menu with its panel

Set `rootSizing` on the import request to `stretchX`, `stretchY` or `stretch` for both axes. The default `fixed` keeps the exported root size. The selected frame's own constraints refer to its original Figma parent, so only descendants use [Figma constraints](https://developers.figma.com/docs/rest-api/file-property-types/). Edge pins, center, opposite-edge stretch and proportional scale become RectTransform anchors.

For example, add `"rootSizing":"stretchX"` to [figma.json](../examples/design-sync/figma.json) and add `"constraints":{"horizontal":"LEFT_RIGHT","vertical":"TOP"}` to **both** Resume and Caption. At target widths 400 and 900, Resume should measure 336 and 836 units wide. Caption keeps a four-unit inset on each side.

For [horizontal and vertical auto layout](https://developers.figma.com/docs/rest-api/file-node-types/), the converter checks exported positions against padding, spacing and alignment. In the default `layoutMode: "anchors"`, it translates fixed items, equal-share fill items, cross-axis stretch and space between two or more fixed items into anchors. Absolute children use their constraints. Nested rows and columns work without LayoutGroup components. Hug sizes stay at their exported dimensions. Both modes reject wrapping groups, grids, baseline alignment and explicit min/max sizes.

### Let translations move their neighbors

Set `layoutMode` to `dynamic` on **the first import**. Try this small Figma frame, then lengthen the caption in Unity. The button should move right and shrink. Widen the panel and the button should take the spare width. Check the minimum supported panel width in Play Mode. A very long caption can consume all the available room.

```json
{
  "layoutMode": "dynamic", "rootSizing": "stretchX", "buttonIds": ["3"],
  "figma": {
    "id": "1", "name": "Options", "type": "FRAME",
    "layoutMode": "HORIZONTAL", "layoutSizingVertical": "HUG", "itemSpacing": 8,
    "absoluteBoundingBox": {"x":0,"y":0,"width":320,"height":40},
    "children": [
      {"id":"2","name":"Title","type":"TEXT","characters":"Go","style":{"fontSize":18},
       "layoutSizingHorizontal":"HUG","layoutSizingVertical":"HUG",
       "absoluteBoundingBox":{"x":0,"y":0,"width":24,"height":22},
       "fills":[{"type":"SOLID","color":{"r":1,"g":1,"b":1,"a":1}}]},
      {"id":"3","name":"Action","type":"RECTANGLE","layoutSizingHorizontal":"FILL",
       "absoluteBoundingBox":{"x":32,"y":0,"width":288,"height":40},
       "fills":[{"type":"SOLID","color":{"r":0,"g":0.5,"b":1,"a":1}}]}
    ]
  }
}
```

The handoff adds `flow` on containers, for example `{"direction":"row","padding":[0,0,0,0],"spacing":8,"alignment":["MIN","MIN"]}`. Direction selects a horizontal or vertical LayoutGroup (`row` or `column`). Padding runs left, top, right, bottom in whole units. Alignment is horizontal then vertical, each `MIN`, `CENTER` or `MAX`. Use a common alignment for all children. Absolute children and space-between require anchor mode.

Each child in a flow needs `sizing` in horizontal then vertical order, for example `["fill","fixed"]`. The LayoutElement holds a fixed size, a flexible share (preview size 0) or a preferred size from Text or a nested group (`hug`, preview size −1). A ContentSizeFitter drives hugging axes outside a flow. Avoid filling a parent that hugs the same axis. Text metrics come from Unity, so exported bounds can change on the next Canvas layout pass.

Preview compares layout settings and ignores computed positions and sizes. It blocks changes to controller types, unmanaged children, reordering and incompatible drivers. Append new children at the end. Use a fresh target to switch layout modes.

### Bind an image to a project Sprite

Supply a `spriteMap` on the import request. Each key is a visible IMAGE paint's `imageRef` and each value identifies an existing Sprite under `Assets/`. For example, replace the sample values in `"spriteMap":{"logo":"abcdef0123456789abcdef0123456789:21300000"}`. Keep the signed local file ID inside the string to preserve all 64 bits. To find the exact ID even on a multi-sprite sheet, use this snippet in Editor code with the actual asset path.

```cs
foreach (var obj in UnityEditor.AssetDatabase.LoadAllAssetsAtPath("Assets/UI/Icons.png"))
    if (obj is UnityEngine.Sprite sprite &&
        UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long id))
        UnityEngine.Debug.Log($"{sprite.name} {sprite.rect} {guid}:{id}", sprite);
```

The converter checks syntax and rejects missing or unused mappings. Preview resolves the exact GUID and local file ID together. A missing Sprite or a texture ID blocks the operation. Use pre-cropped artwork for FIT and FILL. New Unity Images stretch the sprite to the box and do not simulate Figma cropping. Sprite files stay in the project.

## Start with a layered PSD

Send `psdBase64` instead of `figma`. The offline importer can read layer metadata for existing Sprites or decode saved layer pixels for new ones. It never writes files. In PowerShell, create a first request from a local document with the following command.

```powershell
@{psdBase64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Resolve-Path "./Menu.psd").Path))} | ConvertTo-Json -Compress
```

1. Call `unity_design_import` with that JSON. The first call reports `readyForPreview: false` and lists missing `requiredSprites` with layer keys, names and dimensions.
2. Provide one cropped Sprite per visible artwork layer. Bake masks, text and effects into each Sprite and leave layer opacity for Unity. Add `spriteMap` to the same request, for example `{"14":"abcdef0123456789abcdef0123456789:21300000"}`. Add `"buttonIds":["14"]` for clickable artwork.
3. Call again and preview the returned design. The `PSD` frame uses document dimensions. Group frames keep document coordinates and children follow back-to-front order. Keys come from Photoshop layer IDs or `name:` plus a globally unique name if the ID is absent. Keep these stable across revisions.

Use standard base64, up to 8 MiB decoded, and a layered version 1 RGB 8-bit document with up to 128 layer records including dividers and 63 visible layers including groups. Hidden layers are omitted. Crop layers inside the document and flatten clipping groups, translucent groups and unsupported blending first. Groups accept Normal or Pass Through, including overrides in the group section record. Artwork accepts Normal. The default metadata route skips pixel data. Compare the result visually before applying further changes.

On revision, keep each stack in back-to-front order. A new overlay can append on top. Inserting a background beneath existing artwork or swapping mapped siblings causes a `siblingOrder` conflict. Preview shows the current order, what appending would produce (`projected`) and the requested order (`incoming`). Reconcile the stack in Unity or start on a fresh panel. This check also applies to ordinary handoffs without a LayoutGroup.

### Create Sprites from saved pixels

1. Add `"extractPixels":true` to the `unity_design_import` request. Keep `spriteMap` entries for layers that already have Sprites. When all artwork is mapped the importer returns the usual scene design. Otherwise it returns `success:true`, `readyForPreview:false` and a `spriteImport` object containing layers and top-down RGBA rasters.
2. Call `unity_design_sync` with `action` set to `preview_sprites`. Pass the entire `spriteImport` object as `design` and choose an existing `spriteFolder` inside the project's Assets authoring root. Omit `target` and `previous`. Review the destination, dimensions, SHA-256 and `thumbnailPngBase64` for each entry in `plan.outputs`.
3. To approve, repeat that request with `action` set to `apply_sprites` and `expectedPlanHash` copied from `planHash`. Changes to the layers, pixels or destination require a fresh preview. Unity creates PNGs with names derived from the layer key and encoded content. Existing files or metadata block the operation. `dryRun:true` always returns a preview.
4. Save the returned `spriteMap` and `design`. Use the latter in a separate scene `preview` as shown below. Scene Undo leaves asset files in place. The asset receipt includes per-file `checkpoints` and `sha256` hashes for the new PNGs and metadata. To restore one checkpoint with `manage_asset_checkpoint`, pass only that PNG and its metadata hashes as `expectedCurrentSha256`. On failure check `recovery` for any files that changed and could not be restored safely.

Try a two-pixel example with an existing `Assets/UI` folder. This is the same payload format the importer produces. The thumbnail should show an opaque red pixel beside an opaque green pixel.

```json
{
  "action": "preview_sprites",
  "spriteFolder": "Assets/UI",
  "design": {
    "layers": [
      {"key":"psd","name":"PSD","kind":"frame","x":0,"y":0,"width":2,"height":1},
      {"key":"14","name":"Stripe","parent":"psd","kind":"image","x":0,"y":0,"width":2,"height":1,"color":"#FFFFFFFF"}
    ],
    "rasters": [{"key":"14","rgbaBase64":"/wAA/wD/AP8="}]
  }
}
```

The decoder reads RGB and optional transparency planes saved as raw, PackBits, ZIP or ZIP with prediction. It treats samples as sRGB, retains layer opacity as a separate Unity tint and uses the saved raster for text. It does not evaluate adjustment layers, live text or color profiles. Each request can extract up to 32 layers, 2048 pixels per side and 655,360 pixels total to fit the Editor bridge. For revisions keep mappings for unchanged layers and remove entries for changed artwork. New pixels create a new asset. The previous Sprite remains available to other users of that asset.

### Choose how to handle Photoshop effects

Set `extractPixels` to `true` and choose a `psdEffects` mode on `unity_design_import`. All three modes use the Sprite approval steps above. Omitting `psdEffects` keeps the original extraction behavior and refuses unmapped styled layers.

| Mode | Result | Best use |
| --- | --- | --- |
| `"bake"` | Each artwork layer remains a separate object. The importer renders supported effects into its pixels. | Editable graphics, individual buttons and revisions |
| `"editable"` | The same layer handoff plus a versioned `effectRecipe`. Edit the stack and render again from the original PSD. | Repeated effects, alternate treatments and reversible edits |
| `"merged"` | One full-document image from the composite saved by Photoshop. The importer skips layer rendering entirely. | Preserving the appearance of artwork with complex effects, clipping, feathered masks or unsupported blending |

For example, to keep a button editable while baking its layer styles, add `"extractPixels":true,"psdEffects":"bake","buttonIds":["14"]` alongside `psdBase64`. Review the thumbnail and test its hit area. Outer strokes and shadows expand the Sprite and its rectangle together, clipped at the canvas edge. The original artwork stays in place. The button's hit area can grow with the rectangle.

#### What bake supports

The reader handles [Photoshop layer effects and mask records](https://www.adobe.com/devnet-apps/photoshop/fileformatashtml/). It reads one version 0 object descriptor with descriptor version 16 (`lfx2`, or equivalent [object effects blocks](https://github.com/psd-tools/psd-tools/blob/main/src/psd_tools/psd/tagged_blocks.py) tagged `lmfx` or `lfxs`). It can also read legacy `lrFX` fills and drop shadows when the object descriptor is absent. Bake accepts one enabled instance of each supported effect on a Normal artwork layer.

- A basic raster user mask multiplies alpha before styling. It can be positioned relative to the document or layer, disabled or inverted. Mask channels have a separate 655,360-pixel total budget.
- Closed vector masks use the document coordinates of their cubic Bézier paths. Keep the masked layer within the canvas. See the mask details below.
- Color Overlay accepts RGB colors with Normal, Multiply or Screen blending.
- Solid RGB Stroke supports inside, outside and center placement in Normal mode, up to 16 pixels. It uses a square neighborhood to estimate the silhouette.
- Drop Shadow accepts Normal or black Multiply with local or global light angle, up to 128 pixels distance and 32 pixels of Gaussian blur. Nonlinear contours, spread and noise require a saved composite.
- Inner Shadow and soft, edge-based Inner Glow accept Normal, Multiply or Screen. Outer Glow accepts Normal or white Screen. Glows use up to 32 pixels of Gaussian blur, default range and no jitter.
- Gradient Overlay accepts centered, layer-aligned linear, radial, reflected and diamond gradients with 2–8 strictly ordered opaque RGB stops, centered midpoints and 1–1,000% scale. Set overall opacity on the effect. Noise gradients, dithering and offset gradients require a composite.
- Smooth Inner Bevel estimates a surface normal from the softened silhouette. It accepts a local or global light, Screen highlights and Multiply shadows. The depth and direction change the shading inside the existing alpha. Texture, extra softening, custom contours and other emboss styles require a composite.
- Satin blends two oppositely offset copies of the softened silhouette inside the artwork. Use a linear contour, optional inversion and Normal, Multiply or Screen.

Rendering is approximate. It uses integer pixel offsets and blends in sRGB. Effects use the masked source silhouette. Interior paints run in list order. Outside strokes sit in front of shadows and outer glows. Later entries in each group paint above earlier entries. The importer caps combined stroke and blur work at 150 million filter samples per render. Reduce radii or reuse unchanged Sprites if a stack exceeds that budget. For group styles, feathered masks or unsupported combinations, save a current composite with Photoshop's **Maximize Compatibility** option. In bake mode you can also supply individual pre-rendered Sprites through `spriteMap`. Keep the same mode for revisions. Mapped layers with supported effects use their expanded bounds.

#### Vector masks and edge pixels

Bake and editable modes validate version 3 `vmsk` and `vsms` records. When a PSD supplies a generated vector mask channel, the importer uses that saved coverage. For vector shape layers with their own saved transparency and a generated mask, the importer keeps the saved shape pixels, including any stroke. Applying the same coverage twice would darken antialiased edges. Check the warnings to see which pixels were used. The recipe preserves masks and shape fills in the original PSD. To change the path itself, edit the source and import it again.

Without a saved vector mask raster, the importer samples each pixel at 4 × 4 points. It handles inverted and disabled masks, even-odd fill, and [path operations](https://github.com/psd-tools/psd-tools/blob/main/src/psd_tools/psd/vector.py) including union, subtraction, intersection and exclusion. A mask can contain up to 1,024 path records and 32 closed subpaths with up to 512 knots each. Control points must stay within one canvas dimension beyond each edge. The importer bounds curve subdivision and scanline work across the whole request. For open paths, feather, density, a separate real user mask channel (`-3`) or shapes exceeding those limits, use a saved composite.

#### Edit an effect stack

1. Import with `"extractPixels":true,"psdEffects":"editable"` and the original `psdBase64`. Keep the returned `effectRecipe` alongside the source PSD. Approve the Sprites separately. You can [store and reopen recipe revisions](psd-recipes.md) in Unity.
2. Copy the recipe. Keep `version:1`, `sourceSha256`, every layer key and their order unchanged. Edit only `layers[i].effects`. Add, remove, reorder or disable entries with `enabled:false`. An empty list restores that layer's masked pixels. Unsupported enabled source effects fail before editing. Unused Photoshop presets and unsupported disabled effects stay in the original file.
3. Call `unity_design_import` again with the same PSD and options plus the edited `effectRecipe`. Each render starts from the original pixels. To keep existing Sprites, also pass the last approved recipe as `previousEffectRecipe` and limit `spriteMap` to unchanged layers from that revision. Omit stale mappings. The importer checks stack equality. Verify that the supplied Sprite IDs actually belong to that revision.
4. Preview and approve only the new pixels, then preview scene changes with the prior approved scene handoff as `previous`. A changed PSD, even a re-save with identical pixels, requires a fresh initial import. The importer never rewrites Photoshop data.

For example, replace one layer's `effects` with this list to add a horizontal gradient and a shadow.

```json
[
  {"type":"gradient","enabled":true,"opacity":1,"mode":"normal","angle":0,"stops":[{"at":0,"rgb":[0,0,255]},{"at":1,"rgb":[255,0,0]}]},
  {"type":"shadow","enabled":true,"opacity":0.5,"mode":"multiply","rgb":[0,0,0],"dx":2,"dy":3,"radius":4}
]
```

Each recipe holds up to 32 visible artwork layers and eight entries per layer, including disabled ones, within 64 KiB of JSON. Groups are excluded. Each entry requires `type`, `enabled`, `opacity` (0–1) and `mode` (`normal`, `multiply` or `screen`, subject to the restrictions above). Supply `rgb` as three numbers from 0 to 255 except for gradients and bevels, which have their own color fields.

| Type | Additional fields |
| --- | --- |
| `overlay` | None |
| `stroke` | Integer `inside` and `outside` widths, both nonnegative with a combined width of 1–16 |
| `shadow`, `innerShadow` | Integer `dx`, `dy` from −128 to 128, positive right and down, and integer `radius` from 0 to 32 |
| `outerGlow`, `innerGlow` | Integer `radius` from 0 to 32 |
| `gradient` | `angle` from −360 to 360 degrees (90 points up) and `stops` with increasing `at` from 0 to 1 and an `rgb` triplet each. Optional `kind` (`linear` by default, `radial`, `reflected` or `diamond`) and `scale` (1–1,000, default 100). |
| `satin` | Same offsets and radius as `innerShadow`, plus boolean `invert` |
| `bevel` | Use `mode:"normal"`, `angle` from −360 to 360, `altitude` from 0 to 90, `depth` from 1 to 1,000, integer `radius` from 1 to 32, boolean `down`, RGB triples `highlight` and `shade`, and `highlightOpacity` and `shadeOpacity` from 0 to 1 |

#### What merged preserves

Omit `buttonIds` and `spriteMap`. The output has a single `merged` layer under the PSD root and loses per-layer editing. This is an explicit choice and never an automatic fallback. The document must fit the extraction dimensions and pixel budget. RGB composites with declared merged transparency are converted from white-matted to straight alpha. An extra channel without that declaration is ignored. The tool cannot tell whether the saved image reflects the latest layer edits. Compare it with the original before approving assets.

## Try a second import

1. Open a scene with a Canvas or create one with `manage_ugui` and `{"action":"create_canvas"}`. Use the Canvas or a panel beneath it as the target. Copy its `instanceId` as a string, or use its `globalId` after saving.
2. Send a preview like the one below. Replace the sample ID and the whole `design` object with the contents of [pause.json](../examples/design-sync/pause.json).
3. Review each layer's `current`, `write` and `preserve`. On an empty Canvas expect five creations. If `canApply` is true, resend the same arguments with `action` set to `apply` and `expectedPlanHash` set to the preview's `planHash`. An identical import should show five unchanged layers.
4. In Unity, wire the Continue button's `onClick` and change its caption to **Abenteuer fortsetzen**. You can also use `manage_ugui` with `wire_event`.
5. Preview with [pause-revised.json](../examples/design-sync/pause-revised.json) as `design` and the original **pause.json** as `previous`. Expect one update. The button moves 20 units right and changes color. The translated label appears under `preserve` on `resume_label`. Apply with the new hash.
6. Save the scene when satisfied. Keep **pause-revised.json** as `previous` for the next update. Undo reverses the scene edits in one step. If you undo, use the corresponding earlier handoff again.

```json
{
  "action": "preview",
  "target": {"instanceId": "12345"},
  "design": {
    "layers": [
      {"key":"42:1","name":"Continue","kind":"button","x":32,"y":96,"width":320,"height":72,"color":"#88DAB7"},
      {"key":"caption","parent":"42:1","kind":"text","x":0,"y":0,"width":320,"height":72,"text":"Continue","fontSize":24,"color":"#0E2F31"}
    ]
  }
}
```

## Handoff format

Export one `layers` array with 1–64 entries. Each entry describes a direct child of the target or of an earlier layer identified by `parent`. A `key` is a unique, stable design ID. `name` defaults to the key. Keep names unique among siblings. IDs and names are case-sensitive strings of up to 96 characters. Use names without `/` or control characters.

Every layer needs `x`, `y`, `width` and `height` in its parent's Canvas units. Coordinates start at the top left and increase rightward and downward. Sizes must be positive. The magnitude of each number is limited to 100,000. Use a top-left pivot on existing children. Layout groups or driven transforms can prevent a match.

Optional `anchors:[left,top,right,bottom]` gives each edge's share of a parent resize, from 0 to 1. The default is `[0,0,0,0]`. For example, `[0,0,1,0]` stretches horizontally. Coordinates describe the box at the parent layer's exported size. A root layer uses its own size as reference. Preview shows native Unity anchor values (vertical 1 is top), top-left offsets and size deltas. A negative width delta on a stretched layer reserves space for margins. A change to the anchors can change the meaning of offsets, so competing edits on the same axis can produce an `xAxis` or `yAxis` conflict with values ordered as start anchor, end anchor, offset and size delta.

| `kind` | Native components created alongside RectTransform | Additional required fields |
| --- | --- | --- |
| `frame` | None | None |
| `image` | Image | `color` |
| `button` | Image and Button | `color` |
| `text` | Legacy Text with Unity's built-in font | `color`, `text` up to 512 characters, integer `fontSize` from 1 to 300 |

Use `#RRGGBB` or `#RRGGBBAA` for colors. Give each caption its own text layer. New images and captions ignore raycasts so clicks can reach buttons. New layers append in array order. Existing objects retain their sibling order, font assets, navigation, localization components and event bindings. Supply `sprite` as a GUID and local ID string for an image or button to manage its sprite. Omitting the field leaves the existing sprite in place, even if a previous revision specified one.

## Conflict handling

Keys link revisions. Exact names beneath the same parent link layers to Unity. A replacement object with the same name and compatible components will match, so check the returned instance IDs before applying. Missing or ambiguous mapped children and changes to a layer's key, kind, name or parent require manual review. There is no delete operation.

Check `retainedSprite` when switching from an image to a solid paint. If the previous handoff specified a Sprite and the incoming one omits it, Unity keeps the Sprite and applies the new color as a tint. Clear it manually for a solid fill and preview again. A `sizing` conflict means preserved and incoming values would combine into a child filling an axis that its parent sizes from its children.

For each field, matching values need no work. When only Unity changed, its value stays. When only the design changed, the tool proposes that edit. If both changed differently, preview lists `previous`, `current` and `incoming` in `conflicts`. Apply refuses the entire operation with `DESIGN_CONFLICT`. Resolve the difference in the scene or incoming design, then preview again. Without `previous`, existing fields must already match. For an existing menu, start with a baseline handoff that accurately describes its current layout and styling.

`STALE_DESIGN_PLAN` means the supplied scene plan hash is absent or out of date. Sprite approval uses `STALE_PLAN`. Preview again and check the new proposal. `dryRun: true` always returns a preview. The scene actions `preview` and `apply` never save scenes or import assets.

## Check the result in play

Use `scene_query` with the Canvas GameObject's current instance ID to find the edited button. On a Canvas containing just this example, expect one match and `complete: true`.

```json
{
  "rootId": "12345",
  "components": [
    {"type":"UnityEngine.UI.Button","fields":["m_Interactable"]},
    {"type":"UnityEngine.RectTransform","fields":["m_SizeDelta"]}
  ]
}
```

Pass the row's `instanceId` to [trace_control](control-trace.md) as `target` and check its persistent listeners. At two Game view sizes, for example 1280 × 720 and 1024 × 768, check the translated caption for clipping and verify keyboard navigation and submit. For a pointer check, run `ui_interact` with `{"action":"click","target":"/Canvas/PauseMenu/Continue"}` in Play Mode. Check both `activated` and the resulting game state. A clean merge cannot establish whether the game resumed.
