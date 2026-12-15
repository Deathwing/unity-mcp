# 2D: sprites, atlases, pixel-perfect, tilemaps — Unity 6 URP 2D

Packages: `com.unity.2d.sprite` (Sprite Editor data API), `com.unity.2d.tilemap`
(+ `com.unity.2d.tilemap.extras` for Rule Tiles / Animated Tiles), URP with
the **2D Renderer** for 2D lights and the pixel-perfect camera. The 2D
template ships them; otherwise `manage_packages add`.

## Tools

| Need | Call |
|---|---|
| Import as sprite, PPU, filter, pivot | `manage_texture {action:"set_import_settings", assetPath, textureType:"Sprite", spritePixelsPerUnit:16, filterMode:"Point", compression:"None", spritePivot:"BottomCenter"}` |
| Placeholder sprite | `manage_texture {action:"create_sprite", assetPath, …}` |
| Slice a sheet into sprite subassets | `manage_sprite_sheet {action:"slice",assetPath,grid:{columns:4,rows:2,prefix:"skate"},dryRun:true}` |
| Build animation clips and a controller | `manage_sprite_sheet {action:"create_animation",assetPath,clips,controllerPath}` |
| Sprite Atlas | `run_command`: `SpriteAtlasAsset` / `SpriteAtlas` (`.spriteatlasv2`), add folders as packables, `SpriteAtlasUtility.PackAtlases` |
| Sorting layers | `manage_project_settings {action:"add_sorting_layer", name}` |
| Tilemap objects | `manage_gameobject create` Grid → child with `Tilemap` + `TilemapRenderer` (+ `TilemapCollider2D`, `CompositeCollider2D`, `Rigidbody2D` static) |
| Tiles / painting | `run_command`: `ScriptableObject.CreateInstance<Tile>()` → `AssetDatabase.CreateAsset`; `tilemap.SetTile(cell, tile)` / `SetTilesBlock` |
| Rule Tile | `manage_scriptable_object create {type:"RuleTile", assetPath}` (confirm the name with `list_types {query:"RuleTile", includeUnity:true}` — it lives in a `Unity.*` package assembly, hidden by default) then fill `m_TilingRules` with `run_command` (rules are nested lists) |

## Sprite import rules

The grid numbers frames in reading order from the top left, starting at
`skate_0`. For irregular art use `frames:[{name,x,y,width,height}]` with
bottom-left source pixel coordinates. For a re-slice, preview first.
Check the changed and removed names, `affectedClipKeys` and
`referenceScan.complete`. Apply the layout with `confirm:true` when it
changes an existing layout. Retaining a sprite name preserves its local ID
in a Multiple-mode sheet.

For a four-frame loop, call `manage_sprite_sheet` with:

```json
{
  "action": "create_animation",
  "assetPath": "Assets/Art/Skater.png",
  "clips": [{"assetPath":"Assets/Art/Skate.anim","frames":["skate_0","skate_1","skate_2","skate_3"],"fps":12,"loop":true}],
  "controllerPath": "Assets/Art/Skater.controller"
}
```

The first clip becomes the controller's default state. Assign the controller
to an Animator on the same GameObject as the SpriteRenderer.

- Pixel art: Filter *Point*, Compression *None*, consistent PPU across the
  project (16/32/…), Max Size ≥ source size (a smaller max size silently
  resamples → blur). Mip maps off for sprites.
- Pivot at feet (`BottomCenter`) for characters, center for props.
- Mesh Type *Full Rect* for sprites used with tiling/9-slice draw modes;
  *Tight* otherwise (less overdraw).
- 9-slice UI/world frames: set sprite borders (Sprite Editor data:
  `SpriteRect.border`), SpriteRenderer draw mode *Sliced*.

## Atlases

- One atlas per scene/feature group of sprites drawn together; mixing
  sprites from different atlases breaks batching.
- Disable *Include in Build* on atlases loaded via Addressables (late
  binding) or you ship duplicates.
- Pixel art atlases: padding ≥ 2, filter Point, compression None, no
  rotation/tight packing if shaders sample neighbours.

## Pixel-perfect

- URP 2D: `PixelPerfectCamera` component (URP version, not the legacy
  `com.unity.2d.pixel-perfect` one) on the main camera; Assets PPU = sprite
  PPU; reference resolution = the art's native resolution (e.g. 320×180);
  *Grid Snapping* is ONE choice (`gridSnapping` enum: `None`,
  `PixelSnapping`, `UpscaleRenderTexture`), not combinable flags —
  *Upscale Render Texture* for strict pixels, *Pixel Snapping* to stop
  jitter at native resolution; Cinemachine needs its Pixel Perfect extension.
- Camera movement in non-integer steps causes shimmering — snap or use the
  upscale RT.

## Sorting and 2D lighting

- Order: Sorting Layer → Order in Layer → (for equal values) distance /
  Transparency Sort Axis. Top-down games: set Transparency Sort Mode to
  *Custom Axis* (0,1,0) in the 2D Renderer data so lower sprites draw in front.
- Multi-sprite characters: `SortingGroup` on the root.
- 2D lights (`Light2D`) only work with the 2D Renderer; Global Light 2D
  provides ambient; lights affect only the sorting layers they target.

## Tilemap recipe

1. Grid (cell size = 1 unit at PPU) → Tilemap child per layer
   (Ground, Walls, Decor) with its own sorting order.
2. Create tiles from sliced sprites (one `Tile` asset per sprite, or Rule
   Tiles for auto-tiling), paint via `run_command` (deterministic, scriptable).
3. Walls: `TilemapCollider2D` + `CompositeCollider2D` (`Used By Composite`
   / Unity 6 *Composite Operation: Merge*) + static `Rigidbody2D` — one
   merged collider instead of one per tile.
4. `tilemap.CompressBounds()` after bulk edits.

## Verify

- `manage_texture {action:"get_info", assetPath}`: importer textureType,
  spriteImportMode, PPU, pivot, filter, compression, maxSize (`get_object_data`
  on the path dumps the Texture2D, not the importer). Sprite count after
  slicing: `run_command` returning
  `AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Count()`.
- `camera_capture {view:"game"}` at the reference resolution; zoom pixel
  art with `maxResolution` off and look for blur/bleeding seams between
  tiles (fix: padding, Point filter, atlas, pixel-perfect camera).
- Wall-tile collision: `run_command` with `Physics2D.Raycast` /
  `Physics2D.OverlapBox` — `manage_physics` queries 3D physics only and
  never sees 2D colliders.
- `manage_profiler counters` → batches; one atlas per scene should give few.

## Pitfalls

- Thin lines between tiles: no atlas/padding, bilinear filter, or
  non-pixel-snapped camera.
- Sprites invisible: wrong sorting layer, z behind camera near plane, or a
  2D Renderer light setup with no Global Light.
- Changing PPU after level building rescales everything — fix PPU first.
