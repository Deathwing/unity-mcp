# Accessibility checks

`unity_accessibility` inspects active uGUI, TextMeshProUGUI and UI Toolkit labels in the Editor. Open the desired menu and wait for its layout to settle. In Play mode, pause on the view that needs review.

```json
{
  "start": "/Canvas/Menu/Play",
  "minFontSize": 16,
  "minContrast": 4.5,
  "mode": "deutan",
  "background": "#111827",
  "textureAsset": "Assets/QA/Menu.png"
}
```

All inputs are optional. Start with `{}` to find labels, inspect paths and count controls. Use the same setup across resolutions or [locales](localization.md). An empty scene scan provides no evidence about other menus.

## Readability

Size uses the label's style or layout units. Contrast compares relative luminance in linear RGB after compositing the foreground alpha onto the background. The normal mode uses the original colors. A solid ancestor fill is a background estimate. Labels without one remain unscored unless you supply a fallback. The response distinguishes assumed and unknown backgrounds. Compare these estimates with a capture when sprites, overlays, gradients, materials, alpha groups, rich text or automatic sizing affect the rendered result.

For approximate color-vision previews use `protan`, `deutan`, `tritan` or `grayscale`. The first three use full-severity linear RGB color transforms. Ratios in these modes describe the transformed colors. To preview an image, supply a readable Texture2D under Assets, up to 4,194,304 pixels. The tool returns an inline PNG up to 384 pixels on its longest side. It leaves the texture and importer unchanged.

## Navigation

The uGUI check follows each interactable Selectable's four directional targets. Supply a unique name or path as `start`, or configure the EventSystem's first selected GameObject. Without either, the tool still reports controls with navigation disabled or no usable exits. Unreachable controls can be intentional on another canvas. Use a controller test to confirm custom handlers, focus changes and dynamic menus.

For UI Toolkit the report lists visible, enabled focus candidates and counts negative tab indices. Verify actual navigation in a [gameplay scenario](gameplay-scenarios.md). The scan checks up to 512 labels, 256 interactable uGUI controls and 10,000 live UI Toolkit elements. `limit` bounds examples independently from the counts.
