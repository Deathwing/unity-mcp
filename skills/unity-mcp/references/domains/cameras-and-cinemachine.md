# Cameras and Cinemachine 3 — Unity 6

Cinemachine 3.x (`com.unity.cinemachine`, namespace `Unity.Cinemachine`)
replaced 2.x: `CinemachineVirtualCamera` → `CinemachineCamera`, behaviour
moved into separate components (`CinemachineFollow`,
`CinemachineOrbitalFollow`, `CinemachineThirdPersonFollow`,
`CinemachinePositionComposer`, `CinemachineRotationComposer`,
`CinemachineHardLookAt`, `CinemachineDeoccluder`, `CinemachineConfiner2D/3D`,
`CinemachineInputAxisController`). Code and tutorials using `CinemachineVirtualCamera`,
`m_Follow`, `GetCinemachineComponent<CinemachineTransposer>()` are 2.x —
don't mix.

## Tools

| Need | Call |
|---|---|
| Brain on the camera, CinemachineCameras, follow/look-at targets, body/aim components, priorities, blends | `manage_cinemachine` |
| Plain camera settings (FOV, clip planes, culling mask, stacking) | `manage_gameobject set_properties {componentType:"Camera"}` + `UniversalAdditionalCameraData` (render type Base/Overlay, camera stack) |
| What the camera sees | `camera_capture {view:"game"}` (Game view camera; it has no `camera` param). A specific camera: `capture_ab` / `capture_buffers` / `visual_baseline save` with `{camera:<handle>}`, or `manage_scene_view look_through {camera}` then `camera_capture {view:"scene"}`; `record {action:"start", camera}` for motion |
| Install | `manage_packages add {packageId:"com.unity.cinemachine"}` |

## Recipe: third-person follow camera

1. Main Camera: add `CinemachineBrain` (default blend 0.5–1 s EaseInOut;
   Update Method *Smart Update* / *Late Update* matching how the target moves).
2. `CinemachineCamera` GameObject: Tracking Target = player (a child "camera
   target" transform at head height is better than the root), Priority 10.
3. Position control: `CinemachineThirdPersonFollow` (shoulder cam) or
   `CinemachineOrbitalFollow` + `CinemachineRotationComposer` (orbit), plus
   `CinemachineInputAxisController` for mouse/stick look (reads Input System
   actions).
4. Collision: `CinemachineDeoccluder` (3D) with the environment layers;
   bounds via `CinemachineConfiner3D`/`2D`.
5. Shots/cutscenes: more CinemachineCameras with lower priority; raise one's
   priority (or enable it) to blend; custom blends via a
   `CinemachineBlenderSettings` asset; Timeline Cinemachine track for
   authored sequences.
6. Shake: `CinemachineImpulseSource` on the emitter + `CinemachineImpulseListener`
   extension on cameras.

## 2D cameras

- `CinemachinePositionComposer` with dead zone/damping on an orthographic
  camera; `CinemachineConfiner2D` with a `PolygonCollider2D` (or Composite)
  bounding shape; pixel art → `CinemachinePixelPerfect` extension with the
  URP `PixelPerfectCamera`.

## Plain-camera essentials

- Near clip as large as possible (0.1–0.3) to keep depth precision; far clip
  as small as the level allows.
- URP camera stacking: one Base camera + Overlay cameras (UI, first-person
  weapon) in its Stack list; each overlay costs a render.
- Culling mask + layers for weapon/UI cameras; Overlay UI canvases don't need
  a camera at all.
- `Camera.main` = first enabled camera tagged `MainCamera`; keep exactly one.

## Verify

1. `manage_cinemachine list` (every CinemachineCamera: priority, `isLive`,
   follow/lookAt, body/aim/noise/extensions) and `get {target}` (all CM
   components and settings; on the brain's camera: `liveCamera`,
   `isBlending`).
2. Edit mode: `camera_capture {view:"game"}` → framing as intended at the
   target aspect ratios.
3. Play mode: move the player (`simulate_input key_down W` … `key_up`) while
   `record {action:"start", fps:10, maxSeconds:5}` runs → contact sheet shows smooth follow,
   no clipping into walls (Deoccluder), no jitter.
4. Jitter check: compare two consecutive captures with `visual_compare` while
   standing still — non-zero diffs on static scenery = camera jitter (update
   method mismatch between target motion and brain).
5. Blends: trigger the shot change and `record`; `wait_for` on the brain's
   `IsBlending` property going false.

## Pitfalls

- Jitter: target moved in `FixedUpdate` (Rigidbody without interpolation)
  while the brain updates in `LateUpdate` → enable Rigidbody interpolation
  or set the brain to Fixed/Smart update.
- Writing `Camera.main.transform` while a Brain is active does nothing — the
  brain overwrites it each frame; drive the CinemachineCamera instead.
- Two CinemachineCameras with equal priority → the most recently activated
  wins; be explicit.
- Overlay cameras added to the wrong base camera's stack never render.
- Post-processing per camera: the Volume mask/`renderPostProcessing` lives on
  the Unity Camera, not the CinemachineCamera.
