# Which draw changed the pixel?

`unity_pixel_history` analyzes trusted local RenderDoc captures. Configure an absolute path to a user-installed executable in the environment that starts the server and restart it.

- `UNITY_MCP_QRENDERDOC` points to qrenderdoc. Complete its first launch and dismiss any prompts before using automation.
- `UNITY_MCP_RENDERDOC_PYTHON` takes precedence. It points to a Python interpreter with matching standalone RenderDoc bindings installed for isolated mode.

The adapter uses the [RenderDoc replay API](https://renderdoc.org/docs/python_api/renderdoc/analysis.html). It runs a bundled reader in a separate process. The host chooses the executable. Only use captures you trust because the native driver will replay the recorded GPU work. No attach, injection, capture generation or network replay is requested.

## Select the colour attachment

Save a Direct3D 11 capture under the selected project, for example in `Library/Profiling`. Call with `{"capture":"Library/Profiling/hud.rdc"}` to see up to 64 available colour targets. Choose the exact unique name or resource ID. Prefer the actual draw attachment over the final composited buffer when investigating a pass.

```json
{
  "capture":"Library/Profiling/hud.rdc",
  "target":"UI Target",
  "pixel":[64,48,128,96],
  "compare":{"capture":"Library/Profiling/reviewed.rdc","target":"UI Target"},
  "candidates":[{"marker":"HUD/Highlight","shader":"UI/Highlight","renderer":"Canvas/Score","material":"Gold"}],
  "offset":0,
  "limit":12
}
```

The pixel is the zero-based top-left x and y followed by the uncropped screenshot width and height. The reader maps the centre of that pixel to a target of the same aspect ratio. It supports non-array, single-sample, normalized or floating-point 2D colour textures at mip zero. Select the corresponding target separately for each capture. Read `nextOffset` to page through events, up to 32 at a time. Each capture is capped at 1 GiB and replay at 90 seconds.

Look for `rejectedBy` such as `depthTestFailed`, then check depth comparison, writes, blending, colour masks and final values. Draw events and shader IDs are local to the capture. A matching marker and shader support a candidate. Shared pairs are ambiguous, and matching a shader alone leaves the renderer unknown. An accepted fragment can keep the previous colour. Compare the final values after a reviewed material change to verify the result. A comparison alone cannot establish causation.
