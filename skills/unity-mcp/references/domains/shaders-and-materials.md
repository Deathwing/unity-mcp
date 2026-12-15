# Shaders, materials and Shader Graph — Unity 6 URP

## Tools

| Need | Call |
|---|---|
| Create material, set shader/props/colors/textures/keywords, assign | `manage_material {action:"create"\|"get_info"\|"set_shader"\|"set_property"\|"set_color"\|"assign", …}` |
| What properties/keywords/passes a shader has, compile errors | `manage_shader_graph {action:"shader_info", shader}` (any shader, by name or asset path; no Shader Graph needed) |
| Shader Graph assets (create from template, inspect, exposed properties) | `manage_shader_graph` |
| Shader Graph nodes, slot values and wiring | `list_node_types {filter}`, `get_graph {asset}`, `edit_graph {asset,expectedSha256,operations}` on `manage_shader_graph` |
| Hand-written HLSL/ShaderLab | create the `.shader`/`.hlsl` with your file tools, edit with `edit_script`, `manage_asset import`, then `manage_shader_graph shader_info` for errors |
| Per-object variation without new materials | `MaterialPropertyBlock` in code, or URP material variants |
| See it | `camera_capture` / `capture_multi_angle`; `capture_ab {target}` isolates one object's contribution |

## URP shader map

| Want | Shader |
|---|---|
| PBR opaque/transparent | `Universal Render Pipeline/Lit` (`_BaseMap`, `_BaseColor`, `_Metallic`, `_Smoothness`, `_BumpMap`, `_EmissionColor`) |
| Cheap, no PBR | `Universal Render Pipeline/Simple Lit`, `/Unlit` |
| Sprites (2D Renderer) | `Universal Render Pipeline/2D/Sprite-Lit-Default` / `Sprite-Unlit-Default` |
| Particles | `Universal Render Pipeline/Particles/Unlit` / `Lit` |
| Custom look | Shader Graph (URP target: Lit / Unlit / Sprite / Fullscreen / Decal) |

BiRP names (`Standard`, `_MainTex`, `_Color`) do not apply — `set_property`
lists the valid names when you guess wrong.

## Recipe: material from textures

1. `manage_material {action:"create", assetPath:"Assets/Materials/Rock.mat"}`
   (URP Lit by default; a bare path resolves under the authoring root, but
   spell out `Assets/…` so you know where it lands).
2. Textures: albedo sRGB on; normal maps `textureType:"NormalMap"` (sRGB
   off); mask/metallic/roughness maps sRGB OFF (`manage_texture
   set_import_settings {sRGB:false}`).
3. `set_property {property:"_BaseMap", textureAssetPath}`, `_BumpMap`, then
   keywords the inspector would enable (`_NORMALMAP`, `_EMISSION`,
   `_METALLICSPECGLOSSMAP`) with `keyword` + `keywordEnabled:true` — setting a
   texture by script does NOT enable its keyword.
4. Transparency in URP Lit: `_Surface` 1 + `_Blend` 0 (alpha) alone is not
   enough — the inspector's validation also sets blend/ZWrite floats, the
   `_SURFACE_TYPE_TRANSPARENT` keyword and render queue 3000. Call that
   validation from `run_command` (find the current entry point with `reflect
   search {query:"SetupMaterialBlendMode"}`) or set all of them yourself,
   then `get_info` to confirm the queue.
5. `assign {target, materialAssetPath, slot}` (`mode:"shared"` default).

## Shader Graph

Use `list_node_types` to discover the installed package's actual type names
(Simple Noise is `NoiseNode` in Shader Graph 17.6). `get_graph` returns persistent
node IDs, typed slot IDs, defaults and edges. `edit_graph` accepts ordered
`add_node {id,type}`, `set_slot {node,slot,value}`, `connect`/`disconnect`
`{from:{node,slot},to:{node,slot}}`, and `remove_node {node}` operations.
Later operations can use an earlier `add_node`'s `id` alias. Discover slots with
`get_graph`; slot numbers differ by node type. Pass `expectedSha256` from inspection
to reject concurrent edits. Close the asset's Shader Graph window first.
`dryRun:true` validates in an isolated GraphData model without writing;
failed operations write nothing and shader compile failures restore the file.
`add_property {id,property:{name,type,reference,default}}` adds a blackboard property.
`add_node {id,type:"PropertyNode",configuration:{property:id|reference|name}}`
binds it; output slot 0 can be connected normally. `get_graph` includes property IDs.

Custom Functions: `add_node {id,type:"CustomFunctionNode",configuration:{
sourceType:"String",functionName:"DoubleValue",functionBody:"Out = In * 2;",
slots:[{id:0,name:"In",type:"Vector1",direction:"Input"},
{id:1,name:"Out",type:"Vector1",direction:"Output"}]}}`.
For File mode, pass `functionSource` as a project `.hlsl`/`.cginc` asset path;
the file defines `DoubleValue_float`/`DoubleValue_half`, while `functionName`
remains `DoubleValue`. `configure_node {node,configuration}` edits those settings.

`create_subgraph {path,outputs:[{type:"Vector1",name:"Result"}]}` creates a
`.shadersubgraph`. Inspect and edit it with `get_graph`/`edit_graph`, then wire
its SubGraphOutputNode inputs. In a parent graph use `SubGraphNode` with
`configuration:{asset:"Assets/Double.shadersubgraph"}`. Inspect its generated
port IDs before connecting. Self/cyclic dependencies and invalid imports are rejected.
Target/keyword configuration still uses package-specific APIs or the graph editor.
Graph internals are version-sensitive; live validated on Shader Graph 17.6.

- Create from a template (`manage_shader_graph`), expose properties with
  clear reference names (`_Tint`, not `Color_8a3f…`) — code and materials
  bind to the reference, not the display name.
- Keep graphs SRP-Batcher compatible: no per-material properties outside
  the Properties blackboard; use the same graph for many materials.
- Custom Function node: inline string or `.hlsl` file; function name suffix
  must match precision (`MyFunc_float` / `MyFunc_half`); output params with
  `out`. A typo shows as a magenta preview and a console error.
- Sub Graphs for reusable logic; Keywords (Boolean/Enum) create variants —
  each keyword doubles variants, prefer `shader_feature_local` (stripped
  when unused) over `multi_compile`.

## Hand-written URP shaders (HLSL)

- Include `Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl`,
  tag `"RenderPipeline"="UniversalPipeline"`, put material props in
  `CBUFFER_START(UnityPerMaterial)` (SRP Batcher), add `ShadowCaster` /
  `DepthOnly` / `DepthNormals` passes or the object casts no shadow and
  vanishes from depth-based effects.
- No surface shaders, no `GrabPass` in URP: use the opaque texture
  (`_CameraOpaqueTexture`, enable on the URP asset) instead.

## Tool notes: manage_material, manage_texture

- `manage_material create {assetPath, shader?, copyFrom?}` — default shader
  URP Lit, else Standard. `get_info` lists the shader's properties;
  `set_property {property, floatValue | vectorValue | textureAssetPath |
  keyword + keywordEnabled}` validates with `HasProperty` and lists the valid
  names on a miss; `set_color {property, colorValue:[r,g,b,a]}`; `set_shader`;
  `assign {target, materialAssetPath, slot, mode:"shared"|"instance"}`
  (`shared` = the asset, default; `instance` = a per-renderer copy).
- `manage_texture create {assetPath:"Assets/…/X.png", width, height, fill,
  colorA, colorB, cellSize, angle, noiseScale, seed}` writes a procedural PNG
  (`solid`, `checkerboard`, `stripes`, `dots`, `grid`, `brick`,
  `gradient_linear`, `gradient_radial`, `noise`); colors are `[r,g,b(,a)]`
  floats 0–1 or `#hex`. `create_sprite` imports it as a Sprite;
  `get_info` reads the importer (type, size, compression, sRGB, readable…);
  `set_import_settings {textureType, maxSize, compression, sRGB, readable,
  filterMode, wrapMode, spritePixelsPerUnit, spritePivot}`.
- Both creators resolve bare paths under the authoring root; prefer an
  explicit `Assets/…` path. Material and texture creation is not undoable and
  needs `transactional:false` inside `batch`.

## Verify

`edit_graph` also supports `add_keyword`, `update_keyword`, `remove_keyword`
(Boolean or Enum with 2–8 entries), `update_property`, `remove_property`,
`move_node`, `configure_target` and `apply_preset` (`opaque`, `transparent`,
`pulse`). KeywordNode configuration selects a keyword by reference or created
alias. Input names/references must be unique; removing a referenced input is
refused until its nodes are removed. Property defaults retain their native
types, including vectors and texture asset references. Numeric defaults must
be finite. Get reports keywords, node positions and target settings; unsupported
target fields are refused for the installed package. Close graph editors before
editing. A successful edit requires native validation and shader import.

`unity_preview_asset {asset,outputPath}` creates a temporary additive scene,
captures the asset's pixel contribution and diagnostics, then restores scene,
play mode, background and auto-tick state. Check `validation.passed`, not just
whether the call returned. Performance counters describe the loaded editor.

1. `manage_shader_graph shader_info` → no compile errors for the target platform; keyword list as
   expected.
2. Console since snapshot: no "Shader error in …" / "Material doesn't have
   property" lines.
3. `capture_ab {target, mode:"isolate"}` and a full-frame `camera_capture` —
   check against `visual_baseline`; look at it in both lit and shadowed areas.
4. `frame_debugger events` → the draw uses the expected shader pass and is
   batched (SRP Batcher) with its peers.

## Pink / magenta material — triage

1. Shader not for the active pipeline (BiRP/HDRP shader under URP) →
   `set_shader` to a URP shader or convert.
2. Shader compile error → `manage_shader_graph shader_info`, fix, reimport.
3. Shader Graph target not URP, or URP package missing.
4. Missing shader variant in a BUILD only → keyword set at runtime that was
   stripped: add it to a `ShaderVariantCollection` or use `multi_compile`
   for runtime-toggled keywords.

## Pitfalls

- `renderer.material` creates per-object copies (leaks, breaks batching);
  `sharedMaterial` edits change the asset for everyone (and persist after
  play mode).
- Editing a material in play mode persists — it is an asset.
- Huge variant counts slow builds: check the build report / shader
  compilation logs; strip unused keywords.
