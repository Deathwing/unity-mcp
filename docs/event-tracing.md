# Trace UI events in Play Mode

Use `trace_ui_events` to watch one control while you interact with the game. The tool installs a temporary listener and sends no input. Three kinds of evidence answer different questions.

| Question | Evidence |
| --- | --- |
| What could run? | Before starting, use [trace_control or trace_uitk](control-trace.md) with `includeRuntime:true`. A registration snapshot can include listeners that never run. |
| Did the event reach this listener? | A `delivery` row records the observer firing. An earlier listener can throw, remove listeners or stop propagation. An empty trace is inconclusive. |
| Which project callback ran? | A `callback` row records an individual wrapped method entering and returning or throwing. Unwrapped methods, including persistent Inspector listeners, remain unknown. |

## Observe a control

In Editor Play Mode call `trace_ui_events` with one of these requests. Use the exact active GameObject hierarchy path, unique among loaded scenes.

```json
{"action":"start","system":"ugui","target":"/Canvas/Menu/Continue","seconds":45}
```

```json
{"action":"start","system":"uitk","target":"/MenuDocument","name":"continue"}
```

For uGUI the observer listens to the Button's `onClick`. In UI Toolkit it listens on the named element for pointer down, pointer up, click and navigation submit in both trickle-down and bubble-up, plus the Button's existing `Clickable.clicked` when available. One event can generate multiple rows. Code can also invoke a listener directly. Check application state separately to confirm the outcome.

Keep the returned `session`. Interact manually or through `ui_interact`, then send these calls separately with the actual session value.

```json
{"action":"read","session":"SESSION","afterSeq":0,"limit":16}
```

```json
{"action":"stop","session":"SESSION"}
```

The trace retains the latest 128 rows in memory. Pass `nextAfterSeq` as `afterSeq` to read more, up to 32 rows per call. `missed` counts rows already lost after your cursor. `dropped` counts all evictions. One trace runs at a time for 1–120 unscaled seconds, default 30. Stop or expiry detaches the observer and keeps the rows until the next successful start. To discard them immediately, use `{"action":"clear","session":"SESSION"}`. Clear also stops an active trace. Play Mode exit, assembly reload and player shutdown reset the trace. If a control is rebuilt, start again.

In a rebuilt development player, use `unity_player_command` with the same actions inside `params` and the same player identity on every call.

```json
{"playerId":"review","command":"player_ui_events","params":{"action":"start","system":"ugui","target":"/Canvas/Menu/Continue"}}
```

## Instrument individual callbacks

Reference `UnityMCP.Runtime` in the development assembly. Wrap one delegate at registration and use the returned instance when unregistering. Keep the original callback for release builds. The wrapper can be installed before a trace begins. These examples assume a main-thread handler named `ContinueGame`.

```csharp
UnityEngine.Events.UnityAction listener = ContinueGame;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
listener = UnityMCP.Runtime.UIEventTrace.WrapClick(button, listener);
#endif
button.onClick.AddListener(listener);
// On teardown, call button.onClick.RemoveListener(listener).
```

For UI Toolkit, wrap either an activation or a typed event. Use the same element and phase for removal.

```csharp
System.Action activate = ContinueGame;
UnityEngine.UIElements.EventCallback<UnityEngine.UIElements.ClickEvent> click = OnClick;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
activate = UnityMCP.Runtime.UIEventTrace.WrapClick(button, activate);
click = UnityMCP.Runtime.UIEventTrace.WrapEvent(button, click);
#endif
button.clicked += activate;
button.RegisterCallback(click);
// On teardown, use button.clicked -= activate and button.UnregisterCallback(click).
```

Rows appear in entry order. `registration` identifies the individual wrapper, including repeated uses of the same method. `depth` counts nested traced calls. `durationMs` measures synchronous execution including nested work. A throwing callback records the exception type and rethrows the original exception. Async continuations run outside this measurement. The trace omits arguments, values, control text, exception messages and stack traces. Method and type names can still identify project code.
