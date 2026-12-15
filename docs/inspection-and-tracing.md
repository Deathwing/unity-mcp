# Property origins and Play mode traces

## Explain one property

Use `unity_explain` to investigate where a value was authored. Pass a unique target and an exact property path from `unity_get_object_data`.

```json
{"target":"/CameraRig/Camera","componentType":"Transform","propertyPath":"m_LocalPosition.x"}
```

`layers` walks from the instance to its prefab sources. The first override, or the final base, supplies the serialized value. A scene-only object has one layer. On components, inspect `possibleAnimationBindings` to find clips that could drive the property and `layoutDriver` for a driven RectTransform. The check covers up to 64 clips and 32 matching clips on ancestor Animators. It cannot identify arbitrary script writes. Check `bindingsTruncated` and `truncated` before assuming coverage.

For a material, pass its asset path as `target` and a shader key such as `_Color` as `propertyPath`. Compare the material value, variant parents and shader default. The base layer reports whether a saved property exists. When no override or saved value is confirmed, the result omits `source`. A saved entry may itself match the shader default. A renderer can supply separate per-instance property blocks.

### UI Toolkit

Point at a live UIDocument or lay out a UXML asset offscreen. Copy the element selector from `manage_uitk get_visual_tree`.

```json
{"path":"Assets/UI/Menu.uxml","element":"#Launch","propertyPath":"width","width":1280,"height":720}
```

`resolvedValue` is the laid-out value. Check the parent layout and bounds alongside the winning declaration. For example, a percentage width can resolve to a smaller pixel width as the panel shrinks. The first layer has precedence. Inline style includes values set in code. The tool uses the Editor's internal style debugger when available and reports incomplete matching when that interface is unavailable. Runtime state, transitions, inherited styles and theme settings can change the result. Inspect the live document to include its current state.

## Trace a transition

Enter Play mode first. Start `unity_debug_timeline` with named member paths following the same rules as `wait_for`. Use trusted getters because reading a property executes its getter.

```json
{
  "action":"start",
  "watches":[
    {"name":"height","target":"/Hero","member":"transform.position.y","op":"greaterThan","value":1.5},
    {"name":"width","target":"/Hero","member":"transform.localScale.x"}
  ],
  "before":60,
  "after":10,
  "capture":"camera"
}
```

1. Keep the returned `traceId`. Optionally send `{"action":"mark","traceId":"…","label":"jump"}` before the input.
2. Trigger the transition in the game. A single watch can use `changed`, `equals`, `notEquals`, `greaterThan`, `lessThan` or `contains`. Without a trigger, call `stop` to freeze the rolling window.
3. Check `status`, then use `{"action":"read","traceId":"…","offset":0,"limit":60}`. A triggered trace keeps the preceding samples, the triggering row, and the requested tail. Page a stopped trace for stable offsets. Check `failure`, individual watch errors, `skippedFrames`, `droppedEvents` and any error in `capture`.
4. Read before leaving Play when domain reload is enabled. `clear` discards the in-memory trace. Starting another trace replaces the previous completed trace. Captured PNGs remain under `Library/UnityMCP/Timelines`.

Each Editor update samples at most one distinct Play frame. Physics may step several times between samples. Console messages retain their originating frame and appear with the next observation. Set `logs:false` to omit them. Optional `controls` accepts up to eight connected Input System button paths such as `<Keyboard>/space`. Short events can fall between observations. For physics, watch a component's exposed members by handle, or use `findType` for a unique live component.

`capture:"camera"` renders the main camera at 960 × 540 without overlays. `capture:"screen"` reads the last composited Game view, which can lag the observed state. One trace runs at a time for up to 120 seconds. Domain reload clears its data.
