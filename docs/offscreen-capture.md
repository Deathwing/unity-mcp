# Capture an unattended development player

Use `player_capture_offscreen` through `unity_player_command` to render a named active GameObject's Camera into a temporary render texture. The process needs a graphics device and a running player loop. Set Run In Background when launching a hidden or unfocused window. A server build or a player launched with `-nographics` reports `NO_GRAPHICS`.

```json
{
  "command": "player_capture_offscreen",
  "params": {
    "camera": "/Gameplay/Goal Camera",
    "width": 640,
    "height": 360,
    "outputPath": "Library/goal-camera.png"
  }
}
```

The built-in render pipeline uses `Camera.Render`. Scriptable Render Pipelines must accept `RenderPipeline.StandardRequest` for the selected camera. Unsupported combinations report `OFFSCREEN_PIPELINE_UNSUPPORTED`. Each capture requests a fresh render and restores the camera's prior target and the active render texture. Rendering invokes the camera's render callbacks and incurs a GPU readback.

Choose dimensions from 64 to 2,048 on each axis. A single-color result reports `CAPTURE_BLANK` unless `allowBlank` is true. The result identifies the camera path, method, frame, pixel dimensions and window state. Inline copies are bounded at 4 MiB compressed. Set an output path to save larger captures.

Use camera-visible geometry, world-space text or camera-space UI for OCR. Screen Space Overlay canvases, IMGUI and screen-space UI Toolkit panels belong to the composed display surface. A camera capture excludes these overlays. Use a visible window and the composed `player_capture` command for them.

A `unity_player_journey` step can verify the camera image with this checkpoint.

```json
{
  "name": "Read the goal sign",
  "offscreen": {"camera": "/Gameplay/Goal Camera", "width": 640, "height": 360},
  "ocr": {"expected": "GOAL", "region": [0.2, 0.3, 0.6, 0.4]}
}
```

The checkpoint verifies the capture source and camera before running OCR on the saved PNG. The region uses normalized top-left coordinates in that camera image. Read the observed text, confidence method and crop path from the receipt. A missing OCR backend or insufficient recognition confidence produces an inconclusive outcome. Screen-space `visibleElement` checks require a composed capture. See [visual journeys](visual-journeys.md) for OCR setup and baseline comparisons.
