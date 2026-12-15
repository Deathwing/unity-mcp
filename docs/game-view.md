# Game view resolution and Device Simulator

Use `unity_game_view` to check a responsive layout in an already open Game or Simulator tab. For example, an overlay canvas can fit at 1280 × 720 while clipping controls in portrait. Changing a camera capture's dimensions alone does not resize that canvas.

## Check a portrait layout

1. Call `{"action":"list"}` to inspect open Game tabs and their resolution menus. Choose an exact string `windowId` when more than one tab is open. The `selected` row describes the preset. The `actual` dimensions describe Unity's render target. An aspect ratio row's width and height are ratio terms.
2. Preview the change. A matching fixed resolution is reused. If there is no match, the plan reports `temporaryPreset: true`. A temporary size requires just one Game tab because Unity shares that menu across tabs.

```json
{"action":"set","width":720,"height":1280}
```

3. Repeat the request with its `planHash` in `expectedPlanHash`. Keep the returned `restoreToken`. To select an existing menu item, replace both dimensions with its zero-based `index` in both calls.

```json
{"action":"set","width":720,"height":1280,"expectedPlanHash":"<planHash>"}
```

4. Let the view repaint, then call `{"action":"get"}`. Verify the actual dimensions before inspecting the layout with [design sync](design-sync.md), [trace control](control-trace.md) or `unity_capture_editor_window`. When given width and height, the tool checks Unity's render target on apply and attempts rollback if Unity clamps the dimensions. Rendering and UI layout can settle later.
5. Restore the original selection before changing tabs, switching build targets, entering or leaving play mode, or reloading scripts.

```json
{"action":"restore","restoreToken":"<restoreToken>"}
```

Only one change may be active per Editor. Repeat the sequence for another size. Each dimension must be between 16 and 8192 pixels, with at most 16,777,216 pixels total.

## Inspect and rotate a simulated device

Open the Simulator tab in Unity and call `{"action":"list","mode":"simulator"}`. Pick the index from that tab's choices. Preview a device change and physical rotation together, or omit either field to keep its current value.

```json
{"action":"set","mode":"simulator","index":1,"rotation":90}
```

Use the same apply and restore steps as above. Rotation accepts 0, 90, 180 and 270 degrees. Check `{"action":"get","mode":"simulator"}` after a repaint. A locked app orientation may differ from the physical rotation. Switch devices from their primary screen only. The tool restores the device and physical rotation. It cannot rewind app callbacks or restore transient simulator state such as touch input.

## Limits and recovery

- The tool uses guarded Unity Editor internals. It does not open tabs, switch between Game and Simulator, install device definitions or change player build settings. `SIMULATOR_UNAVAILABLE` indicates an unavailable or unloaded module, `VIEW_NOT_OPEN` means no matching tab is open, and `UNSUPPORTED_VIEW` indicates a layout or configuration the tool cannot control safely.
- `STALE_PLAN` means the request or Editor state changed. List and preview again. A plan binds the window, size group, selected entry, rotation, ordered choices and target. Duplicate labels cannot redirect a change.
- A failed apply attempts immediate rollback. Check `rollback` and keep any returned token. Restore also runs on a best-effort basis before assembly reload or Editor quit. Tokens live only in the current Editor domain.
- On `VIEW_RESTORE_FAILED`, check the original tab and choice list. Retry with the same token. If Unity restored the selection before reporting an error, the retry can finish cleanup. A temporary size is removed only if it is still the exact appended item and there is no second Game tab. The tool checks the original device, physical rotation and Simulator screen index before reporting a successful restore.
- If the tab closed or a preset was replaced, use `{"action":"abandon","restoreToken":"<restoreToken>"}` to release the session without changing the Editor. This cancels future automatic restore attempts. Manually check the original selection and any remaining `MCP` size.
