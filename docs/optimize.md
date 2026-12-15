# Benchmarking a renderer

Use `unity_optimize` with `action:"benchmark"` for a comparison that restores the renderer after every trial. This takes an editable renderer and a camera in the same scene, the built-in render pipeline and a graphics device. Use a disposable scene. Camera callbacks execute repeatedly during sampling.

```json
{
  "action": "benchmark",
  "target": {"hierarchyPath": "/Bridge/Deck"},
  "camera": {"hierarchyPath": "/Overview"},
  "timingSamples": 5,
  "maxMeanPixelError": 0.01,
  "maxChannelError": 0.15
}
```

The tool generates a trial for each enabled setting among shadow casting, shadow reception and reflection probes. Each trial disables just one setting. The render order alternates between baseline first and alternative first over 3–9 pairs, with a warm-up before each measurement. The error limits apply to the largest mean RGB change across pairs and the largest individual channel change, both normalized to 0–1.

An alternative must win at least three quarters of its pairs. The median time saved must exceed 0.05 ms, 5% of the baseline median and twice the median absolute deviation of paired savings. An image regression disqualifies a candidate. If no candidate clears all checks, the result is `no-verified-win`. The ranking uses Editor render and readback times. Confirm any speedup by profiling the target build.

To try a recommendation, pass its property as `strategy` to `preview`, then repeat with `action:"apply"` and the reviewed `expectedPlanHash`. Explicitly specifying a strategy or peak channel budget requests the paired check again before writing. A missing win or changed camera stops application. Use the resulting checkpoint to accept or revert. If the renderer is [reserved](collaboration.md), supply `teamToken` for the reservation.

## Single shadow trial

`unity_optimize` compares a specific renderer with and without shadow casting in stable Edit mode. Choose a camera and renderer in the same loaded scene. The image measurement requires the built-in render pipeline, a graphics device and a color-clearing or skybox camera.

## Trial in the island showcase

Set `timingSamples` to 1–9 for a local benchmark. Each phase performs one warm-up followed by the requested number of renders. The samples measure elapsed time in milliseconds for `Camera.Render` and synchronous pixel readback together. `medianDeltaMs` is the trial median minus the baseline median from the same apply call. Inspect the individual samples for outliers. This optional measurement runs camera callbacks repeatedly. Leave it at zero for a single render per phase.

The acceptance gate uses the caster count and image budget. Review timings separately on your hardware. Editor render and readback time includes synchronization and varies with other work on the machine.

```json
{
  "action": "preview",
  "target": {"hierarchyPath": "/Copper suspension footbridge"},
  "camera": {"hierarchyPath": "/Aerial camera"},
  "maxMeanPixelError": 0.01
}
```

The target must intersect the selected camera frustum. Position the camera to frame the object before previewing. The preview reports the current shadow mode, camera matrices, renderer and shadow caster counts, and sampled mean RGB intensity. The proposed edit turns off shadow casting on the selected renderer. Copy the preview's `planHash` to `expectedPlanHash`, change `action` to `apply` and repeat the same arguments.

Apply renders the camera to a 160 × 90 RGB image, records the original shadow mode, changes the mode, and renders again. The result reports the new caster count and normalized mean absolute RGB error across all pixels and channels. A candidate qualifies for acceptance when the count decreases and the error is at or below the requested threshold. The default threshold is 0.01.

To keep the measured trial, send `{"action":"accept","checkpoint":"<token>"}` and save the scene. A missed budget requires `{"action":"revert","checkpoint":"<token>"}`. Revert verifies the targeted property before restoring it. Both choices operate on the original loaded scene object in the same Editor session.

Counts include enabled renderers in the selected scene whose bounds intersect the camera frustum and whose layers pass the camera mask. The shadow-caster count measures a configuration change. To establish a frame-time improvement, profile the target player and device. One small image samples one viewpoint at one point in time. Animated effects, camera callbacks, shadow cascades and off-camera casters can influence the result, and small localized differences can contribute little to a frame-wide mean.
