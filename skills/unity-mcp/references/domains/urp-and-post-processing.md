# URP, Volumes and post-processing — Unity 6 (URP 17)

Pipeline chain: Graphics settings → default Render Pipeline Asset (URP
Asset) → per-Quality-level override → Renderer Data (Universal / 2D) →
Renderer Features. Post-processing = Volume framework (Volume + Volume
Profile + overrides), not the old Post Processing Stack v2.

## Tools

| Need | Call |
|---|---|
| Which pipeline/asset/renderer is live | `manage_rendering {action:"pipeline_info"}` (default + per-quality-level assets, renderers), or `manage_project_settings get {category:"graphics"}` + `{category:"quality"}` |
| URP asset settings (HDR, MSAA, render scale, shadows) | `manage_rendering get_asset_settings` / `set_asset_settings {properties:{hdr, msaa, renderScale, …}}`; new asset: `create_urp_asset` |
| Global/local Volume, profile, add/set overrides | `manage_rendering create_volume {mode:"global"/"local", profilePath, overrides}`, `get_profile`, `add_override` / `set_override` / `remove_override` |
| Renderer features (list, add, enable/configure, remove) | `manage_rendering list_renderer_features` / `add_renderer_feature` / `set_renderer_feature {feature, active, properties}` / `remove_renderer_feature`. There is no reorder action: execution order follows each pass's `renderPassEvent` (list order only breaks ties) — adjust the event, or reorder in the Renderer Data inspector |
| Camera post toggle, AA, renderer index | `manage_rendering set_camera {camera, properties:{postProcessing:true, antialiasing, renderer}}` (adds UniversalAdditionalCameraData if missing); `get_camera` to read |
| See each pass | `frame_debugger enable` → `events` → `disable` |
| Measure an effect | `capture_ab`, `visual_compare`, `manage_profiler counters` |

## Recipe: post-processing that actually shows

1. Global Volume: `manage_rendering create_volume {name:"Global Volume",
   mode:"global", profilePath:"Assets/Settings/PostFX Profile.asset"}` — a
   Volume Profile asset (not an embedded profile, so it can be diffed and
   reused).
2. Add overrides (Tonemapping ACES/Neutral, Bloom, Color Adjustments,
   Vignette…) with `add_override` / `set_override {type, parameters}` (or
   `overrides` on `create_volume`). Each parameter's **override state must be
   on** — an override whose parameters are not overridden does nothing;
   `set_override` turns it on for the parameters you pass, verify with
   `get_profile`.
3. Camera: `manage_rendering set_camera {properties:{postProcessing:true}}`;
   camera Volume Mask (`volumeLayerMask`) includes the Volume's layer;
   Volume Trigger defaults to the camera.
4. URP Asset: HDR on for bloom/tonemapping to matter; Grading Mode HDR for
   wide-range color grading.
5. Local volumes: `create_volume {mode:"local", shape:"box"/"sphere", size}`
   (adds the trigger collider); `priority` breaks ties; `blendDistance`
   fades in.

## Debug checklist (in this order)

1. Correct URP asset active for the CURRENT quality level (a quality level
   can override the Graphics default — the classic "my change does nothing").
2. Renderer Data in use has post-processing enabled.
3. Camera post toggle on; Volume Mask includes the Volume's layer.
4. Profile assigned; overrides active; parameter override states on.
5. Volume weight > 0; local volume actually contains the camera.
6. HDR on (bloom/tonemapping); render scale not tiny.
7. Scene view has its own post toggle — judge in the Game view.

## Render Graph (Unity 6)

- URP 17 records passes through Render Graph; *Compatibility Mode*
  (non-RG path) is legacy and off for new projects. Custom
  `ScriptableRendererFeature`s implement `RecordRenderGraph(RenderGraph,
  ContextContainer)` in their `ScriptableRenderPass`; `Execute`/`Configure`
  overrides only run in Compatibility Mode.
- Read frame data from `frameData.Get<UniversalResourceData>()` /
  `UniversalCameraData`; import external RTs with `renderGraph.ImportTexture`;
  never hold `RTHandle`s across frames without allocating them yourself.
- A pass that writes nothing used later is culled — use
  `builder.AllowPassCulling(false)` for side-effect passes.
- Verify a feature: compile clean → `frame_debugger events {filter:"<pass name>"}`
  shows the pass → `capture_ab` / `visual_compare` with the feature toggled.
- Write passes with `unity_docs` / `reflect` on the RenderGraph API at hand —
  signatures moved between URP 14 → 17.

## BiRP → URP migration (outline)

1. `manage_packages add {packageId:"com.unity.render-pipelines.universal"}`.
2. Create URP Asset + Renderer, assign in Graphics AND every Quality level.
3. Convert materials: Render Pipeline Converter
   (`Window/Rendering/Render Pipeline Converter`), or remap Standard →
   `Universal Render Pipeline/Lit` with `manage_material set_shader`
   (texture slot names change: `_MainTex` → `_BaseMap`, `_Color` →
   `_BaseColor`).
4. Custom BiRP shaders (surface shaders, `GrabPass`) do not port — rewrite as
   Shader Graph or URP HLSL.
5. Post Processing Stack v2 → Volume overrides; OnRenderImage effects →
   renderer features.
6. Rebake lighting. Verify with baselines captured BEFORE migration
   (`visual_baseline save` per key view) and `check` after (expect drift —
   review the diff images, don't chase 0%).

## Pitfalls

- Pink materials = shader not compatible with the active pipeline (see
  `shaders-and-materials.md`).
- `camera_capture source:"camera"` renders through the camera with its post
  stack; Scene-view captures may differ from the Game view.
- MSAA + depth/opaque texture + render scale interact; enable the opaque/
  depth texture only when a shader needs it (cost on mobile).
- Mobile: prefer cheap overrides (color grading, vignette); bloom high
  quality and SSAO are expensive. Measure with `manage_profiler`.
