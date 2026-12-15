# Trace a control

Use `trace_control` for a uGUI Button or [`trace_uitk` for a UI Toolkit document](#trace-a-ui-toolkit-document). Both read the current Editor state.

## Trace a uGUI button

Select the button or its caption in the Editor and call `trace_control` with `{}`. This reads its current serialized `onClick` listeners in Edit or Play mode. It requires `com.unity.ugui`. It never dispatches a click, invokes an onClick callback, opens a scene or edits an asset.

For a **Continue** button, start with an exact label in loaded scenes.

```json
{"label":"Continue"}
```

The search includes inactive legacy Text and TextMeshProUGUI captions. When two menus use the same label, `AMBIGUOUS_CONTROL` returns candidates with scene paths and handles. Pass one handle back as `target`. Prefer the returned `globalId` for saved objects. An `instanceId` works within the current session. A hierarchy path also works when unique.

```json
{"target":"/Canvas/PauseMenu/Continue","limit":2}
```

## Start from a screenshot

Pass a pixel from an original-size `camera_capture` screen image to follow the top hit's pointer-click handler, even when the hit is a caption. Use `space:"image"` for pixels from the top left, `"screen"` (default) for pixels from the bottom left, or `"viewport"` for fractions from the bottom left.

```json
{"x":420,"y":180,"space":"image","includeRuntime":true}
```

If a panel covers the button, the first hit may have no active Button click handler. `NO_BUTTON_RECEIVER` includes the hit evidence. Add a label or target to inspect the intended button at that same point.

```json
{"x":420,"y":180,"space":"image","label":"Continue"}
```

Read `hitTest.hits` in EventSystem order (first eight), `receiver` for pointer-down and click handlers, and `explanation` for possible blockers. `buttonIsClickReceiver` compares the actual click-handler component with the traced button. If another button receives the click, pass `hitTest.otherButton` back as `target`. This is a raycast prediction using the same logic as `ui_interact hit_test`. Edit mode uses the current layout and manually samples raycasters. Even with a matching handler, a disabled input module or a non-interactable button can prevent activation.

## Read the evidence

1. Compare the local `interactable` flag with Unity's `interaction.isInteractable`. Check `activeInHierarchy`, `enabled` and the nearest `interaction.inactiveObject` separately. `interaction.canvasGroups` lists up to 12 enabled groups from the button upward through `ignoreParentGroups`. Look for `interactable:false` or `blocksRaycasts:false`. A transparent group can still receive rays. A child graphic can receive them even with `raycastTarget:false` on the button's target graphic.
2. Find the listener by `index`. Check its `target`, `method`, `argument` and `callState`. An `Off` listener can still have a valid method.
3. Look up each `sourceLayers` index in `layers`. Layer zero is the inspected button. Higher indices follow Unity's prefab source chain. For example, `m_MethodName:1` and `m_Arguments.m_StringArgument:0` mean the method comes from the first source asset and the argument from this instance. `methodHistory` lists overridden and base names at the same array index. To inspect an individual field with `explain`, append its name to the listener’s `propertyPath`, e.g. `.m_MethodName`, and pass the button component handle.
4. A `compiledCandidate` is a method Unity's event lookup matched on the loaded target for the serialized argument mode. When the declaring script is available, `candidateLines` are one-based text matches for a void method in that script. Comments, overloads and conditional compilation can produce extra matches. Imported source can differ from loaded code. Inherited methods and binary assemblies may have no source location.
5. Check `related.buttons` for other loaded controls with the same original prefab button or the same receiver object and method name on this page. `related.otherReceivers` lists calls with the same concrete receiver type and method name on different objects. Overrides, overloads and arguments can differ. Trace each candidate before deciding which asset to change.

A runtime `AddListener` callback can work with an empty serialized list. Pass `includeRuntime:true` for a snapshot of non-persistent registrations. The tool reads Unity's private event fields and reports `runtimeListeners.status:"unknown"` if the layout is unavailable. By default `runtimeListeners` is the string `"unknown"`. A registration can contain multiple callbacks. The first eight callbacks include method metadata and, for live Unity objects, a target and available source evidence. Closures may show compiler-generated names. The snapshot cannot reveal where callbacks were registered or which ran. Verify with a Play mode click and a check of the expected application state.

## Limits

Listener pages default to four entries and accept one to eight. Pass `nextOffset` as `offset` with the same target. String arguments are clipped at 512 characters. The source walk stops after 12 layers. Missing source indices indicate unresolved provenance. Array comparisons follow serialized positions, so reordered calls can have different meanings. In Play mode current values may reflect runtime writes. Prefab flags cannot identify a runtime writer.

The loaded scene search visits up to 20,000 objects. A partial search returns `CONTROL_SEARCH_INCOMPLETE` instead of guessing a unique match. Use selection or an ID in large scenes. Related results inspect up to 512 buttons and 32 calls per button. Both searches return up to eight matches and flag truncation. Source searches cover scripts up to 512 KiB and return up to four lines.

## Trace a UI Toolkit document

Call `trace_uitk` with the GameObject of an active UIDocument attached to a panel. Confirm its identity in `document`. When several loaded UIDocuments share a name or hierarchy path, `AMBIGUOUS_DOCUMENT` returns up to eight candidates. Pass an `instanceId` or `globalId` to disambiguate. Use a unique element name from the live hierarchy. You can omit the name to follow the estimated top hit, or omit both coordinates for a name-only trace.

```json
{"target":"/Menu","name":"continue","panelX":410,"panelY":235,"includeRuntime":true}
```

Coordinates are **panel points from the top left**. Scaling can make them differ from screenshot pixels. Start with a name and use the center of `route[0].bounds` to test an overlap.

1. Check `hitTest.hits` for up to eight overlapping elements in reverse drawing order. The estimate uses axis-aligned bounds, display, visibility and picking mode across the selected panel, including sibling documents and popups. A transparent element can intercept input. `topInDocument:false` can indicate a panel overlay or another document.
2. With a name, `route[0]` is always the intended element. Check `intendedPickableAtPoint` for the element itself and `intendedSubtreeHit` for the element or a child. Hidden, ignored or clipped elements can contain the point without receiving a hit. A hit on a child counts as `topWithinIntended:true`. Only a different top hit above a pickable part of the intended subtree counts as a `possibleBlocker`. Repeat without the name to inspect the covering element.
3. Read the physical hierarchy from the last route entry toward index zero for trickle-down, then back toward the root for bubbling. Both phases can register callbacks at the target. Event type, capture, retargeting, disabled state and propagation stops can change which handlers run.
4. With `includeRuntime:true`, match `registrations.entries[].routeIndex` to the route. Entries identify the event, phase and method. The `activation` entries come from a Button's Clickable delegates. For up to four Unity object callbacks the trace also looks for a matching declaring script and candidate method lines. These are possible definitions. The registration site and actual execution remain unknown.

The estimate skips Unity picking and custom point transforms to avoid calling project overrides. It checks clipping against each clipping ancestor's bounds, including scroll viewports. Border insets, precise hit shapes, rotations, other panels and uGUI can change the result. If Unity's clipping predicate is unavailable, trace by name alone. Verify behavior in Play mode. The trace sends no events and omits control text, values and callback arguments.

The scan stops at 4,096 elements or 64 levels. Duplicate names within the document return `AMBIGUOUS_CONTROL`. Callback inspection uses version-dependent internal fields and returns at most 32 entries. An `unknown` status can include partial evidence. A snapshot only covers the inspected registries and Button delegates. Unity defaults, overrides and custom manipulators can provide other behavior.
