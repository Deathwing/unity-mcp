# Follow memory retainers

Use `unity_analyze_memory` with the Memory Profiler package. Take a baseline snapshot with `unity_manage_profiler` and action `memory_snapshot`, exercise the same menu repeatedly and take another snapshot in the same session. Run `compare` and select a growing object's `ref` from the second snapshot. Use `top_objects` with a type filter to select a managed object.

```json
{"action":"retaining_paths","snapshot":"MemoryCaptures/after.snap","object":"native:42","limit":4}
```

Each path starts at the selected object. Each hop names the next owner and, when available, the field or array entry that holds the previous object. The first path per reported root is a shortest one within the observed graph. Supported endpoints include static fields, GC handles, native managers, objects marked DontDestroyOnLoad and hierarchy roots recorded by the package. A hierarchy root identifies a boundary in the snapshot. Its lifetime can depend on a scene or prefab.

The walk stops at 10 hops, 256 reference queries, 64 owners per query, 2,048 inspected edges or 8 paths. The package can construct an entire direct owner list internally. `truncated`, `limitsReached`, `omittedEdges` and `missing` expose partial evidence. Unresolved references and owners without incoming edges stay inconclusive. Use `references` on a specific hop for direct owners. Never reuse a snapshot reference across files.

Verify the suspected cause with another pair of snapshots after cleanup. For a cache, compare the count and size of the retained type after equally many open and close cycles. A path can also describe an intentional cache.
