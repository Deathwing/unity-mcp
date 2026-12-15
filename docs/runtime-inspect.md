# Runtime Inspector

Use `unity_runtime_inspect` with a development player rebuilt with this package. Get the PID and exact process start string from `unity_list_players`. The bridge verifies the discovery credentials again before every sample. The tool does not enter Play mode or edit objects.

```json
{
  "pid": 4312, "processStartedAt": "2026-10-01T10:00:00.0000000Z",
  "compareTo": { "pid": 4510, "processStartedAt": "2026-10-01T10:00:01.0000000Z" },
  "scene": "Harbor", "path": "/Pier/Door",
  "samples": 5, "intervalMs": 200,
  "watch": ["activeInHierarchy", "components.1.enabled", "components.2.fields.owner"]
}
```

Omit filters to browse. First inspect without `watch` to see component order. Filters are exact and combined. Paths start with a slash and escape each name's tilde as `~0` and slash as `~1`. The `id` filter only makes sense within a single process. Scene traversal includes inactive objects by default. It covers loaded scenes enumerated by SceneManager, excluding the special persistent scene. Set `includeInactive` to false to skip inactive subtrees.

- A snapshot includes the player frame, object IDs, world position, Euler rotation, lossy scale, activation, layer, child count, component types and enabled state where supported. Physics modules add collider bounds and trigger state. Disabled collider bounds can be empty.
- For a single snapshot, pass `nextOffset` as `offset` to continue. Pages reflect a live hierarchy. The default limit is 20, maximum 64. Scans stop at 20,000 objects or depth 128 and mark incomplete results. Each object lists up to 64 components within a 32 KiB detail budget. A page is limited to 128 KiB.
- The first sample includes snapshots. Later samples report changes by local object ID. Cross-client differences match unique scene and path pairs. A missing object appears as `onlyIn`. Values are exact and a missing watched field is marked explicitly. Comparisons reject incomplete scans, pages and ambiguous keys. Frames are sampled independently. Use a gameplay scenario with a shared tick assertion when synchronization matters.
- Use up to 120 samples with intervals from 50 to 10,000 ms. The default deadline is 30 seconds. Use narrow selectors to fit the 512 KiB timeline budget.

## Publish project values explicitly

Implement the following interface on an existing component. Guard both the interface and implementation in game code so release builds can omit the runtime assembly.

```csharp
public class Door : UnityEngine.MonoBehaviour
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    , UnityMCP.Runtime.IMCPInspectable
#endif
{
    public string owner;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    public void DescribeMCP(UnityMCP.Runtime.MCPFields fields)
    {
        fields.Add("owner", owner);
    }
#endif
}
```

The callback runs synchronously on the main thread. Keep it cheap, free of side effects and safe to share with local clients. Publish up to 32 named booleans, finite numbers or strings of up to 256 characters. Use strings for large identifiers. Duplicate or malformed names and callback failures result in a provider error with no partial fields. Arbitrary member access is unavailable.

## Failure evidence

Add `"inspectOnFailure": {"path": "/Pier/Door"}` to a gameplay or multiplayer scenario call for a bounded snapshot per client alongside its failure logs. Up to four matches are collected, with a 16 KiB preview limit. A missing inspector is reported independently of the original failure. To assert state directly, use a step such as

```json
{"name":"door enabled","command":"player_inspect","params":{"name":"Door"},"expect":[{"path":"objects.0.activeInHierarchy","equals":true}]}
```
