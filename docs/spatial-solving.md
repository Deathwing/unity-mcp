# Spatial solving

`unity_spatial_solve` finds feasible placements in the active Unity Editor scene. Give it candidate foot positions or a grid, the dimensions of an upright capsule, and the constraints each position must satisfy. It queries the current colliders and camera without moving objects, baking navigation data, stepping physics or entering Play mode.

## Find a reachable landing

This example tests possible platform-top positions on a ledge. The player starts at `[0,0,0]`, jumps with a vertical speed of 6 units/s, and can move horizontally at up to 4 units/s. The collectible would sit one unit above the landing point. The camera must see that point. A landing that also admits the modeled jump from `[9,0,0]` would allow a shortcut.

```json
{
  "grid": {"origin":[2,0.5,0], "step":[0.5,0,0.5], "counts":[8,1,3]},
  "radius": 0.3,
  "height": 1.8,
  "path": [[0,0,0]],
  "jump": {"verticalSpeed":6, "maxHorizontalSpeed":4, "gravity":9.81},
  "forbiddenFrom": [[9,0,0]],
  "camera": "/Gameplay Camera",
  "sightOffset": [0,1,0],
  "preferred": [4,0.5,0.5]
}
```

`suggestions[0].position` is the feasible foot position nearest `preferred`. For a platform with a centered pivot, subtract the pivot-to-top offset when placing it. Omit `groundTolerance` when testing a future platform top. After placing the platform, repeat the query with `groundTolerance` set to the permitted gap below the feet to check the actual support collider.

## Check an existing route

This request sweeps the capsule from the first waypoint to the second, then from there to each candidate. The support probe checks the floor within 0.05 units under each destination.

```json
{
  "path": [[0,0,0], [0,0,2]],
  "candidates": [[2,0,2], [4,0,2]],
  "radius": 0.4,
  "height": 1.8,
  "groundTolerance": 0.05
}
```

Each suggestion or rejection has a zero-based candidate `index`, world-space `position`, and `evidence`. A successful jump includes its descending flight time and required horizontal speed. Camera checks include normalized viewport x/y and camera-space depth in z. Rejections include one or more reasons, such as `occupied`, `no_support`, `occluded`, `path_blocked`, `jump_too_high`, `jump_too_far`, `jump_blocked` or `shortcut_reachable`. When available, the reason identifies the collider, waypoint, arc segment or forbidden takeoff involved. An empty suggestions list means every sampled position failed at least one check.

## Limits

- Supply 1–64 explicit positions or a grid with at most 64 positions. Grid x varies fastest, then y, then z. Coordinates are in world units on the Y-up axis. Prefer coordinates near the origin for small clearances. Distance ties retain input order. Without `preferred`, ranking uses the last waypoint, or input order when there is no path.
- The upright capsule tests solid 3D colliders in the active scene's physics world, including additive scenes that share it. `layerMask` selects obstacle and support layers. Triggers are ignored. Put an existing actor on an excluded layer when its own collider would occupy the takeoff. The capsule uses up to 0.001 units of contact tolerance so a flush floor permits placement.
- A route accepts 1–16 waypoints. Straight capsule sweeps check the supplied segments for obstructions. Ground support uses a downward ray at the center of the candidate and, for jumps, the takeoff. It does not check continuous footing, slopes, agent steering or NavMesh connectivity.
- The jump assumes a fixed vertical launch speed, constant downward gravity and a constant horizontal velocity chosen to reach the candidate on descent. It sweeps 24 chords and extends the capsule upward by each chord's maximum deviation from the arc. Narrow spaces can therefore reject a borderline jump. Up to eight explicit forbidden takeoffs can be checked. These checks cover only the supplied starts and the modeled trajectory. Moving obstacles, alternative player inputs, multi-jump shortcuts and platform motion require a gameplay test.
- Camera visibility tests one point, from the near clip plane along that point's viewport ray. It uses the intersection of `layerMask` and the camera's culling mask. A collider can occlude without a renderer, and a renderer without a collider cannot occlude this test. For pixel-level evidence of the final placement, capture the camera after applying the edit.

Install the updated Unity Editor package to use this tool. It runs in the Editor and requires no development-player rebuild.
