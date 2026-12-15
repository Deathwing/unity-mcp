# Identify rendered objects with visual picking

`unity_visual_pick` identifies mesh geometry visible at a pixel or across a rectangle in a camera image. It uses a depth-tested object-ID buffer, so it works without colliders and returns the material slot and submesh for each hit.

## Capture an image and inspect it

Request a PNG and a paired `captureId`. Use `view: "scene"` for the last active Scene view or `view: "game"` for `Camera.main`. A `camera` handle selects a specific camera and takes precedence over `view`.

```json
{"action":"capture","camera":"/Cameras/Main Camera","width":768,"height":432}
```

Inspect the returned PNG and pass the `captureId` with the coordinates of an object. Coordinates start at `(0, 0)` in the PNG's upper-left corner and increase to the right and down. If your viewer scales the image, convert the screen coordinates to the PNG's dimensions before calling.

```json
{"action":"pick","captureId":"<captureId>","pixel":{"x":403,"y":208}}
```

Use the same ID to inspect a rectangle. Bounds use whole pixels, and the rectangle must fit entirely inside the image. Include only one of `pixel` and `region`.

```json
{"captureId":"<captureId>","region":{"x":370,"y":185,"width":72,"height":44},"maxHits":8}
```

Each successful capture replaces the previous one in that Editor. Its ID data and hit metadata stay as captured if the objects move or are renamed. Assembly reloads discard captures. Object handles refer to the captured scene and may become stale after subsequent edits.

When the camera and coordinates are already known, omit `captureId` and pass the camera or view and image dimensions with the query. Set `includeImage: true` to return the paired PNG and a reusable `captureId` in the same call. The default resolution is 768 × 432, with each dimension limited to 1024 pixels. A pick without an image reads back just the requested pixels from the newly rendered ID buffer.

## Read the result

- Each hit identifies the `gameObject`, `renderer`, `mesh`, `material`, zero-based `materialSlot` and zero-based `submeshIndex`. Handle blocks include the instance ID and available hierarchy, scene, global ID or asset path. The `prefab` block identifies the nearest prefab instance root, its asset path and the corresponding source object when available.
- `pixelCount` gives the number of pixels belonging to the hit, `coverage` gives its fraction of the full query, and `bounds` encloses those pixels. The `sample` is the covered pixel closest to the query center. It includes the interpolated `worldPosition` and the linear camera-space `eyeDepth` in world units.
- Hits are sorted by descending pixel count. Check `hitCount` for the total, `backgroundPixels` for pixels without an eligible hit, and `truncated` when `maxHits` cuts the list. The default is 12 hits and the maximum is 32.
- `drawnSlots`, `skipped` and `drawLimitReached` describe the ID pass. The pass is capped at 8192 draws. If it reaches the cap, some geometry can be missing from the result.

## Image coverage

The Editor renders the PNG and the ID pass within one call using the same camera view and projection. The ID pass samples opaque `MeshRenderer` and `SkinnedMeshRenderer` geometry once per pixel. Camera culling masks, the stage and the camera frustum limit the eligible geometry.

- Transparent slots are skipped. A hit can identify a surface visible through or behind that geometry. Alpha-clipped geometry is drawn solid in the ID pass, so a pick can land in a visible cutout in the PNG.
- Vertex shader deformation, LOD choice and renderer features can differ between passes. Layered materials on one submesh share geometry and depth, so picks can select a different layer from the color image. Depth ties and antialiased edges may also differ.
- Terrain, sprites, particles, UI, camera stacking, effects and screen compositing are outside the ID pass. These pixels can be empty in the buffer or map to geometry behind the item shown in the PNG.
- The tool requires a monoscopic camera and an Editor graphics device that supports readable RGBA float render targets.
