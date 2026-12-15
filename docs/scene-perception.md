# Scene perception

Use `scene_perception` in the Editor to connect a camera view to editable scene objects. Pass the camera or its GameObject ID as a string in `cameraId`. With no ID, the tool uses the loaded main camera. IDs in the result can be passed directly to other scene tools.

| Action | Input | Result |
| --- | --- | --- |
| `survey` | Optional `limit` (1–128) | Frustum-intersecting renderers ordered by distance from the camera, with object paths, bounds and projected rectangles |
| `inspect` | `target` handle or `instanceId` | Renderers on the selected object and its descendants, including disabled and out-of-view renderers |
| `project` | World-space `x`, `y`, `z` | Normalized viewport coordinates, screen pixel coordinates, camera-space depth and `inView` |
| `pick` | Viewport `x`, `y` in [0,1] | World ray and renderer-bounds intersections ordered from near to far |
| `candidates` | Optional `limit` | Frustum-intersecting renderer bounds ranked by XZ footprint, with their top centers. A matching solid collider on the renderer can supply a sampled surface point, normal and slope. |

For example, project a landmark with `{"action":"project","cameraId":"123","x":0,"y":1.5,"z":10}`, then pick its viewport X and Y. Both coordinate systems start at the bottom left. Viewport rectangles are `[left,bottom,right,top]` clipped to the camera viewport. The third viewport component is camera-space depth in scene units. `viewportArea` is the fraction of the viewport covered by the projected world-axis-aligned bounding box.

For each reported renderer in the frustum, the tool casts up to nine evenly spaced rays inside its clipped rectangle. `boundsSamples` counts rays that intersect the target bounds. `blockedSamples` counts rays that encounter another renderer’s bounds first, with the nearest blockers identified by `blockerIds`. The estimate includes active, enabled renderers in the camera layer mask. Transparent materials, holes, irregular meshes, UI overlays and GPU effects can yield a different final image. Use `camera_capture` for pixel evidence. A candidate surface describes a single sample and should be checked against the actor’s clearance and navigation requirements.
