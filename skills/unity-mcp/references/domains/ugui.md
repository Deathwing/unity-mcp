# uGUI (Canvas UI) + TextMeshPro — Unity 6

Unity 6 ships uGUI as `com.unity.ugui` 2.x, which now contains TextMeshPro
(`TMPro` namespace, same components). TMP needs "TMP Essential Resources"
imported (`Assets/TextMesh Pro/`) before creating text, otherwise text has no
font and `manage_ugui` falls back to legacy Text. The
`Window/TextMeshPro/Import TMP Essential Resources` menu item opens an
import window that needs a click — import the package with
`manage_asset_store` instead (it reports what was really imported):

```
// 1. run_command {code} (read-only): where the package lives
return UnityEditor.PackageManager.PackageInfo.FindForPackageName("com.unity.ugui").resolvedPath;
// 2. preview, then import
manage_asset_store {action:"import", packagePath:"<resolvedPath>/Package Resources/TMP Essential Resources.unitypackage", dryRun:true}
manage_asset_store {action:"import", packagePath:"…same…"}   // + confirm:true only after the user's OK if the dry run shows trustPrompt
```

It writes `Assets/TextMesh Pro/`, so the authoring root must include it
(else `PATH_OUTSIDE_ROOT`). Do not call `AssetDatabase.ImportPackage` from
`run_command`: on Unity 6.6+ an unsigned package opens the modal "Missing
signature" prompt, a security decision only the user may answer.

## Tools

| Need | Call |
|---|---|
| Canvas, panels, buttons, text, images, layout groups | `manage_ugui` (`create_canvas`, `create_element` with real control hierarchies, `set_rect` anchor presets, `layout`, `wire_event`) or `manage_gameobject create` + `add_component` + `set_properties` |
| RectTransform anchors/pivot/size | `manage_gameobject set_properties {target, componentType:"RectTransform", properties:{m_AnchorMin:{x:0,y:0}, m_AnchorMax:{x:1,y:1}, m_SizeDelta:{x:0,y:0}}}` (dump with `get_object_data` first) |
| Who receives a click and why | `ui_interact hit_test {x, y}` |
| Click / type like a player | `ui_interact click {target}`, `set_text`, `submit` |
| Wheel-scroll a ScrollRect in a development player | `unity_player_command {command:"player_ui_scroll", params:{gameObject:"/Canvas/Settings/Scroll View", notches:3}}` — `scrollDelta` through `ExecuteEvents` to its IScrollHandler, like a real wheel under any input module; or `{x, y}` (see playtesting.md). Needs a build whose `player_info` `features.ugui` is true: an older build answers `gameObject` with `INVALID_ARGS` / `UI_NOT_FOUND`, so rebuild it |
| Wire `onClick` persistently | `manage_ugui {action:"wire_event", target:"/Canvas/Menu/Play", targetObject:"GameManager", method:"GameManager.StartGame"}` (`event` defaults to onClick / onValueChanged; optional static `argument`; `list_events` / `unwire_event` to inspect/remove). Runtime `AddListener` is not saved |
| UI as a reusable piece | `manage_prefab create` from the panel, then `edit_contents` |

## Recipe: a screen-space menu

1. One Canvas per screen/region: `Canvas` (Screen Space - Overlay or
   Camera), `CanvasScaler` (Scale With Screen Size, reference 1920×1080,
   match 0.5 for landscape; match width 0 for portrait-first phones),
   `GraphicRaycaster`.
2. Make sure exactly one `EventSystem` exists; with the Input System active
   its module must be `InputSystemUIInputModule` (a `StandaloneInputModule`
   throws/does nothing under "Input System Package (New)" handling).
3. Children: anchor-stretch backgrounds (`anchorMin 0,0 / anchorMax 1,1`,
   `sizeDelta 0,0`), anchor buttons to the edge they belong to, use
   `VerticalLayoutGroup` + `ContentSizeFitter` only where content is dynamic.
4. Text: `TextMeshProUGUI` (UI) — `TextMeshPro` is the 3D-world variant.
5. Batch the whole hierarchy in one `batch` call (`$id.object.globalId`
   refs) → one Ctrl+Z step, rolls back on failure.

## Verify

- `manage_scene get_hierarchy` shows Canvas → children as intended;
  `get_object_data` on RectTransforms when sizes look off.
- Overlay canvases are NOT in camera renders: use play mode +
  `camera_capture {view:"game", source:"screen"}`. Camera-space/World-space
  canvases show up in `source:"camera"` too.
- `ui_interact find_elements {source:"ugui"}` → each control with
  `clickableAtCenter` and `value` (an input field's text, a toggle's state,
  a slider's number, a dropdown's index); any `blockedBy` is a real bug.
- `click {target:"/Canvas/Menu/Play"}` → assert the effect; `UI_BLOCKED`
  means something covers it (read `blockedBy`, don't `force` unless intended).
- Check 16:9, 21:9 and 9:19.5 by resizing the Game view or capturing with
  explicit `width`/`height`; then `visual_baseline save/check`.

## Performance rules

- Any change to a Graphic rebuilds its whole Canvas batch. Split static and
  frequently changing UI into separate Canvases (nested Canvas counts).
- Turn `raycastTarget` off on every decorative Image/Text — fewer raycast
  candidates and fewer accidental blockers.
- Layout groups recalc on every dirty child; avoid deep nested layout groups
  on HUD elements that update per frame. Animate `RectTransform` / CanvasGroup
  alpha, not layout-driving properties.
- Hide with `CanvasGroup.alpha=0` + `blocksRaycasts=false` or disable the
  Canvas component; `SetActive(false)` on big trees triggers expensive
  rebuilds when re-enabled.
- `manage_profiler counters` (draw calls/SetPass) and `frame_debugger events
  {filter:"UI"}` show canvas batching breaks (different materials/textures,
  interleaved depth).

## TextMeshPro notes

- Missing glyph squares → the font asset lacks the characters: use a dynamic
  font asset or add a fallback font asset (CJK needs one).
- Blurry text at scale → use font size, not transform scale; SDF assets
  handle size changes cheaply.
- Disable *Rich Text*, *Parse Escape Characters* and *Auto Size* on text that
  changes every frame; auto-size re-lays out repeatedly.
- `text` setters allocate; for counters prefer `SetText("{0}", value)`.

## Pitfalls

- Missing `GraphicRaycaster` or `EventSystem` = nothing clickable;
  `hit_test` reports this explicitly.
- One wheel tick moves a ScrollRect `scrollDeltaPerTick` ×
  `scrollSensitivity` units, and the tick depends on the input module: 1
  under `StandaloneInputModule` (with the default sensitivity of 1: barely
  visible), 6 by default under `InputSystemUIInputModule`, so a notch moves 6×
  as far there (`player_ui_scroll` reports `scrollDeltaPerTick`). A
  horizontal-only ScrollRect turns the vertical wheel into a horizontal move;
  `player_ui_scroll` reports `scrolled` and `normalizedPosition`
  before/after, so check both.
- A `CanvasGroup` with `interactable:false` / `blocksRaycasts:false` up the
  tree silently disables children.
- Sorting between Canvases: `sortingOrder` (overlay) or sorting layer +
  plane distance (camera space). Particle effects over UI need camera-space
  canvases or a UI particle solution.
- Never move anchored UI with `manage_transform set {position}` (a world
  position ignores anchors and breaks on other resolutions); use
  `manage_ugui set_rect {target, rect:{anchoredPosition:{x,y}}}` or write
  `m_AnchoredPosition`.
- IMGUI (`OnGUI`) is for editor tools/debug overlays only — not game UI.
