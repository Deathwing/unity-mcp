# Visual checkpoints in development-player journeys

Add a `checkpoint` to a step in `unity_player_journey` to keep the player's composed frame after the step and its assertions pass. For example, after opening a menu, wait for its Play button and check the rendered menu against a reviewed screenshot.

```json
{
  "name": "Main menu",
  "steps": [
    {
      "name": "Wait for the Play button",
      "command": "player_ui_query",
      "params": { "name": "PlayButton" },
      "expect": [{ "path": "total", "equals": 1 }],
      "waitMs": 3000,
      "checkpoint": {
        "name": "Menu open",
        "visibleElement": { "name": "PlayButton" },
        "requireClickable": true,
        "baselinePath": "VisualBaselines/menu.png",
        "channelTolerance": 2,
        "maxChangedFraction": 0.001
      }
    }
  ]
}
```

Pass this object as `journey`, alongside the `pid` and `processStartedAt` from `unity_list_players`. A screenshot-only checkpoint needs just its name. For an initial baseline, review the returned `actualPath` and copy the approved image to the project's baseline folder. The runner reads the supplied baseline during playback.

| Result | Meaning |
|---|---|
| `checkpoints[].actualPath`, `frame` | Full-resolution PNG and its player frame. Checkpoint order matches step order. |
| `changedPixels`, `changedFraction` | A pixel counts when any decoded 8-bit RGBA channel differs by more than `channelTolerance`. The comparison passes up to and including `maxChangedFraction`. Both tolerances default to zero. |
| `JOURNEY_VISUAL_MISMATCH` | Dimensions differ, or too many pixels changed. The receipt gives expected and observed sizes or fractions. For equal dimensions, `diffPath` highlights changed pixels in magenta. |
| `JOURNEY_LAYOUT_MISMATCH` | The capture-frame query must match one visible element entirely inside the screen. Add `requireClickable:true` for interactive controls to check the center hit and report `blockedBy` when available. A center hit cannot establish visibility at every pixel. |
| `contactSheetPath` | Starting with the second captured checkpoint, thumbnails show the captures through that point, left to right in journey order. |

Use up to 16 distinct checkpoint names per run. Each run writes to a new directory under `Library/UnityMCP/Journeys/`. Baselines may be project-relative paths or absolute paths inside the project. Images must be non-interlaced, 8-bit RGB or RGBA PNGs up to 48 MiB, 9 million pixels, and 16384 pixels per side. Use the same player resolution for reference and replay. A hidden or minimized player can report `PLAYER_NOT_RENDERING`. A flat frame is retained so a blank-screen regression can be compared.

## Find an icon after it moves

Use a template when the image matters and its exact position can change. Select the pixels from an approved screenshot with `crop`, or supply a small PNG of the icon and omit `crop`. The search runs locally on the same captured frame as other checkpoint checks. It also works with an [offscreen camera](offscreen-capture.md). Results describe pixels only. Clickability requires a separate control check.

```json
{
  "name": "Read reward panel",
  "command": "player_info",
  "checkpoint": {
    "name": "One completion badge",
    "template": {
      "path": "Playtests/approved/rewards.png",
      "crop": [0.05, 0.575, 0.4125, 0.175],
      "region": [0, 0.5, 1, 0.5],
      "scales": [1, 2],
      "threshold": 0.93
    }
  }
}
```

In a 640 × 320 reference this selects a 264 × 56 patch. The runner searches the bottom half of the new frame for that patch at native or double size. Both rectangles are normalized `[x,y,width,height]` measured from the top left. The template must fit wholly inside the search region. The default region covers the entire frame.

- Use `expect: "one"` (default) for one distinct location. Use `"absent"` to check that a badge disappeared. Use `region` to distinguish identical icons.
- `scales` defaults to `[1]`. Supply up to five factors from 0.25 to 4. Set `filter` to `"nearest"` for pixel art. The default is `"bilinear"`.
- The server checks every reference before playing the first step. Paths follow the project PNG rules above. Each scaled template needs sides of at least four pixels, up to 262,144 pixels and at least 16 opaque samples. The journey limit is four million scaled template pixels. Reference pixels with alpha below 240 and interpolations touching those pixels are ignored. Choose a crop with contrasting detail, including background for a single-color silhouette.
- A score of 1 means an exact RGB match at the sampled scale. The score is one minus the larger of two mean absolute RGB errors, normalized to 0–1. One covers opaque pixels and the other covers contrasting probes so a large background cannot hide a missing mark. Thresholds range from 0.8 to 1, with 0.93 as the default. Rotation and perspective changes require different references.

`checkpoints[].template` returns the status, search region and up to two strongest distinct locations. Each location has pixel coordinates, size, scale, score and a normalized `center`. Overlaps covering more than half of the smaller rectangle count as one location. Review the retained `actualPath` for the exact frame tested.

| Failure | Next step |
|---|---|
| `JOURNEY_TEMPLATE_MISMATCH` | Check the reference, visibility, region and scale. |
| `JOURNEY_TEMPLATE_AMBIGUOUS` | More than one location matched. Narrow the search or include nearby context in the reference. |
| `JOURNEY_TEMPLATE_INCONCLUSIVE` | No scale fit, or the search exceeded 100 million pixel comparisons or 4,096 candidates. An incomplete search cannot pass an absence check. |

## Read a region of the rendered frame

Add OCR to the checkpoint on a permitted player step. Coordinates are normalized fractions of the uncropped frame, measured from the top left as x, y, width and height.

```json
{"name":"Score","command":"player_info","checkpoint":{"name":"Score pixels","ocr":{"region":[0,0,1,0.5],"expected":"SCORE 784","minConfidence":0.8}}}
```

The receipt includes the saved crop, bounds, observed text, expected text, method and confidence when available. Matching is exact after NFC normalization and whitespace folding. A solid region has no readable text. This gives a definite `JOURNEY_TEXT_MISMATCH`. Empty or uncertain OCR, unavailable engines and unsupported crop sizes return `JOURNEY_TEXT_INCONCLUSIVE`. Both outcomes stop playback. Screen text is evidence only and cannot authorize player commands.

Windows uses installed OCR languages and compares normal and doubled crops. A confidence of 1 in this mode means both readings agree. It is not a calibrated probability. Set `UNITY_MCP_TESSERACT` to an absolute, trusted Tesseract executable path for local TSV recognition instead, including on macOS and Linux. This uses the lowest reported word confidence divided by 100. No images are sent to a service. Crop each dimension to 4–2048 pixels and the area to at most 1.5 million pixels.
