# Lighting diagnostics

Use `unity_lighting_diagnostics` to investigate lightmap assignments, shadow settings and changes in rendered exposure. The tool runs in the Editor with the updated package.

## Check baked lighting and shadows

```json
{"action":"lightmaps","limit":200}
```

Each atlas row reports its color, directional and shadow-mask textures, paths, formats and sizes. Renderer rows include the baked index, UV scale and offset, and whether a static MeshRenderer is configured to receive lightmaps. Look for an out-of-range index, a missing color atlas, mismatched atlas dimensions, missing UV2 on a contributing mesh, or an atlas transform outside the unit square. Unassigned contributors can also occur before a bake. Results cover loaded lightmaps and MeshRenderers, with separate omission counts.

```json
{"action":"shadows"}
```

The shadow report identifies active realtime shadow configurations with settings associated with self-shadowing, detached shadows, low-resolution edges or near-plane clipping. Each row includes the measured bias, normal bias, strength, custom resolution and near plane. The renderer and scene geometry determine whether a visible artifact occurs. The built-in quality block describes Unity's quality settings. A Scriptable Render Pipeline may override shadow resolution, cascades or bias in its pipeline asset.

## Measure and compare camera output

```json
{"action":"exposure","a":{"camera":"/Main Camera","width":640,"height":360}}
```

The exposure result gives mean relative luminance, 5th/50th/95th percentiles and the fractions of near-black, near-white and channel-saturated pixels. These measurements interpret the captured 8-bit RGB output as sRGB, convert it to linear light, and use Rec. 709 luminance weights. Near-black is at most 0.01 linear luminance and near-white is at least 0.99. The histogram uses 256 linear luminance bins. Values describe the displayed image after rendering and any tone mapping.

```json
{
  "action":"compare",
  "a":{"path":"Captures/reviewed-lobby.png"},
  "b":{"camera":"/Lobby Camera","width":640,"height":360},
  "pixelDelta":0.04,
  "maxChangedFraction":0.08,
  "maxAbsStops":0.3
}
```

Use equal image dimensions, framing, post-processing and scene state. Both inputs can be saved project PNGs or camera captures. `pass` requires both the changed-pixel fraction and the absolute mean-luminance shift to stay within their thresholds. The signed shift uses `log2(candidate mean / baseline mean)`. Two black frames have zero shift. A transition to or from a completely black frame has an undefined ratio and fails comparison. `worstTiles` locates regions with the largest mean absolute luminance difference. Tile coordinates start in the top-left corner. Geometry, motion and materials can also influence the measured difference.

Each PNG can be up to 32 MiB. Image processing accepts up to 4096 pixels per side and 8388608 pixels total. The tool keeps comparison results in the response and leaves source images untouched.
