# Shader Lab

Use `unity_shader_lab` in Edit mode to author a ShaderLab file from a fixed built-in pipeline template, inspect import diagnostics, or compare the first pass of two shaders. The tint template multiplies source RGB by a tint. The duotone template maps luminance between navy and the tint. Both expose a local `MCP_INVERT` keyword.

## Create and inspect

1. Preview the source and output destination. Relative output paths resolve under the configured authoring root.

   ```json
   {"action":"preview","template":"duotone","path":"SurveyDuotone.shader"}
   ```

2. Repeat those arguments with `"action":"create"` and the preview's `expectedPlanHash`. Creation uses an exclusive new file, imports synchronously, and returns compiler verification and an asset checkpoint. Existing output paths are rejected.
3. Inspect the returned canonical asset path. The result names the shader, supported state, passes, compiler messages and declared keywords. Unknown keyword names fail validation.

   ```json
   {"action":"inspect","path":"Assets/Example/SurveyDuotone.shader","keywords":["MCP_INVERT"]}
   ```

## Compare rendered variants

```json
{"action":"compare","path":"Assets/Example/SurveyDuotone.shader","againstKeywords":["MCP_INVERT"]}
```

The first swatch uses the shader's default variant. The second enables inversion. Supply `against` to compare another shader asset and `keywords` to change the first variant. Both use a fixed gradient and checker texture, default material properties, pass zero and a 64 × 64 render target. Results include two base64-encoded PNGs and normalized mean absolute RGB error. A zero value means identical sampled RGB bytes.

Comparison needs a graphics device. It checks variants on the active Editor backend. Lighting passes, procedural geometry, other build targets, render pipelines and variant stripping require independent validation. To restore a generated file, use the returned checkpoint with `unity_manage_asset_checkpoint`.
