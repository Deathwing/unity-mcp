# Trace field writes

`unity_trace_writes` records who assigned a managed field, its previous and assigned values, the frame, and the caller's file, line and stack. Two writes that change a field and restore it during the same frame produce two events. Update the Unity package in the Editor to use the tool.

## Find places to instrument

Suppose `Game.Score.points` unexpectedly drops to zero. Inspect the compiled methods on `Game.Score` with this call.

```json
{"action":"sites","ownerType":"Game.Score","member":"points"}
```

Each `storeInstruction` identifies a method that contains an assignment to the specified field. A `fieldAddress` identifies a method that takes its address, for example to pass it by reference or mutate a struct member. The assembly, method signature and IL offset describe the compiled instruction. To inspect another class that can access the field, add `"writerType":"Game.RoundController"`. Each lookup includes the specified writer type's nested types, including generated coroutine and async state machines. `truncated` and `unreadableMethods` report scan limits.

These are candidates. A hit in `sites` says nothing about whether that code executed in the failing run. Reflection, native engine changes, and writes from other types can also affect the value.

## Capture an assignment

In the game script, replace the assignment you want to observe with a call to `UnityMCP.Runtime.TraceWrite.Set`. The probe itself performs the assignment and returns its assigned value. For a project assembly definition, add a reference to `UnityMCP.Runtime`. Keep the call inside an Editor compilation guard.

```csharp
private int points;

public void ResetRound()
{
#if UNITY_EDITOR
    UnityMCP.Runtime.TraceWrite.Set(this, nameof(points), ref points, 0);
#else
    points = 0;
#endif
}
```

Use the containing instance as the first argument, or `typeof(Score)` for a static field. Use the same probe label at every assignment to the field. For a property under your control, instrument its setter's backing-field assignment. Each call needs an ordinary writable field or reference. Preserve the game's synchronization around shared state. A compound or atomic operation such as `Interlocked.Increment` has different semantics from a simple assignment.

For a Unity property such as `Transform.position`, instrument the original setter call with `SetProperty` inside the same Editor guard.

```csharp
var target = transform;
UnityMCP.Runtime.TraceWrite.SetProperty(target, nameof(Transform.position),
    () => target.position, p => target.position = p, destination);
```

Start with `ownerType:"UnityEngine.Transform"` and `member:"position"`. Each `managedSetterCall` describes a completed setter invocation and the getter values observed immediately before and after it. Use a side-effect-free getter. It runs only for matching probes while capture is attached. If the getter throws, the event carries its exception type under `getterError`. A throwing setter propagates its exception to the caller.

After Unity compiles the change, enter Play mode and start a capture before triggering the reset.

```json
{"action":"start","ownerType":"Game.Score","member":"points","capacity":100,"stackDepth":8}
```

To select one component, include a `target` object handle returned by a Unity object query. A GameObject handle can select its component when exactly one matches `ownerType`. Without a target, all matching owners are eligible. Without `ownerType`, all owners reporting that label are eligible.

Copy the returned `traceId`, reproduce the issue and read the events.

```json
{"action":"read","traceId":"<traceId>","offset":0,"limit":10}
```

A `managedAssignment` event contains `before`, `after`, `site`, `stack`, `owner`, `threadId` and `frame`. The compiler supplies the write site's file and line even without debug symbols. Other stack-frame lines depend on symbols and optimization. Worker-thread writes have a null frame because Unity frame access requires the main thread. Events from concurrent writers are ordered by notification arrival.

Scalars and common Unity value types return their values. Long strings report a prefix and original length. Unity objects on the main thread carry their instance ID. Other reference objects carry their runtime type and managed identity hash. Unsupported structs report `valueUnavailable`. Capturing avoids calling custom getters or enumerating project objects.

## Observe Inspector and Editor changes

An Undo-enabled Inspector or Editor script can produce evidence without a game-code probe. In Edit mode, supply the exact Unity serialized property path and an object handle. For example, watch the X coordinate of a Transform's local position.

```json
{"action":"start","target":{"hierarchyPath":"/Player"},"ownerType":"UnityEngine.Transform","member":"m_LocalPosition.x","includeUndo":true}
```

Move the Transform and call `read`. Each `undoModification` includes the previous and current serialized value, the Undo group, and the notification frame. Unity can deliver these notifications after an edit or coalesce edits. The notification identifies an Undo modification and carries no writer stack. Tools that skip Undo, animation and physics can change a property without producing this event. Use `unity_debug_timeline` for frame-sampled observations of uninstrumented changes.

## Session limits and cleanup

Use `status` to recover the current trace ID. `read` returns up to 32 events and a `nextOffset`. A trace stops at its capacity (default 100, maximum 512), its elapsed time limit (default 60 seconds, maximum 120), or a Play mode transition. Stop and read before leaving Play mode when domain reload is enabled. Domain reload discards all trace data.

```json
{"action":"stop","traceId":"<traceId>"}
```

Read any remaining events, then call `clear` with that ID. A new session requires the previous one to have been cleared. The tool stores capture data in Editor memory. Remove temporary probes from your script when the investigation is over. Capture runs in the Editor.
