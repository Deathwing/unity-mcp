# Read and watch Editor resources

Use MCP resources to inspect the connected Editor by URI. Update the Unity package and restart the server first. Verify the project with `unity_get_status`. Discover the current set with `resources/list` and `resources/templates/list`. An older Editor can advertise a smaller set.

## Follow a selection

1. Send `resources/read` with `{"uri":"unity://editor/selection"}`. Parse the first content item's JSON text.
2. If `active.type` is `UnityEngine.GameObject`, copy `active.instanceId` as a **string** into `unity://scene/gameobject/{instanceId}`. Use the value exactly as returned, including a possible minus sign. A selection can also be an asset, a component or empty.
3. Append `/components` for component identities in Inspector order. A missing script has `missing: true`. For serialized fields and reference joins use [scene queries](scene-query.md).

An instance ID is local to the current Editor session. Refresh the selection after reloads or object replacement. The asset and prefab templates accept a 32-digit hexadecimal Unity asset GUID.

## URI reference

All rows below use the `unity://` prefix. Static and template responses use JSON text. A resource subscription is a hint to read the URI again. A broad Editor event can invalidate several resources even if a particular result has stayed the same.

| Path | Read | Update signal |
|---|---|---|
| `editor/selection` | Active object and selected objects | Selection changes |
| `editor/state` | Play, pause, compilation, active scene and dirty state | Snapshot change |
| `editor/active-tool` | Transform tool and pivot settings | Snapshot change |
| `editor/windows` | Loaded window types, IDs and focus | Snapshot change |
| `editor/menu-items`, `editor/menu-items/{page}` | Known paths in ordinal order, 128 per page. Follow `next` while present. | Read on demand |
| `editor/prefab-stage` | Open Prefab Mode path and root | Scene events |
| `scene/hierarchy` | Current hierarchy | Scene events for the plain URI |
| `scene/cameras` | Loaded scene cameras including disabled components | Scene events |
| `scene/gameobject/{instanceId}` | Scene, flags, parent and immediate children | Scene events |
| `scene/gameobject/{instanceId}/components` | Component IDs and types | Scene events |
| `scene/component/{instanceId}`, `scene/component/{instanceId}/{page}` | Visible serialized fields on one loaded component, 16 per page | Scene events |
| `tests/editmode`, `tests/playmode`, `tests/{mode}/{page}` | Last unfiltered discovery for that mode, 50 tests per page | New snapshot |
| `server/instances` | Up to 64 local Editor process identities and project scope matches | Read on demand |
| `project/info`, `build/settings` | Project summary and build settings | Project events |
| `project/layers`, `project/tags` | Named layers and tags | Project events |
| `project/asset/{guid}` | Asset path, main type and importer | Project events |
| `project/prefab/{guid}` | Saved prefab root and type | Project events |
| `project/prefab/{guid}/hierarchy` | Saved nodes with parent indices, sibling order and component types | Project events |
| `project/prefab/{guid}/hierarchy/compact` | The same fields in rows with a shared component type table | Project events |
| `pipeline/renderer-features`, `scene/volumes` | Pipeline features and volume summaries where available | Project or scene events |
| `rendering/stats` | Current rendering counters | Read on demand |
| `console/logs`, `server/tools` | Recent log rows or tool catalog | Read on demand |
| `custom/…` | [Project-defined data](custom-tools.md#editor-resources) | Explicit provider notification |

Check `truncated` flags before treating a collection as complete. Selection, window, camera, child and component lists return at most 128 entries per list. The prefab hierarchy caps traversal at 128 nodes and 256 component entries across all nodes. Disabling `manage_prefab` or `manage_rendering` also disables the corresponding prefab or rendering resources. Disabling `project_resources` disables the custom namespace.

The menu inventory never invokes a command. Its `source` is `attributes` when Unity's native menu enumeration is unavailable. Even the combined listing can omit internal or dynamic commands. Disabling `execute_menu_item` hides the menu inventory. Disabling `manage_profiler` hides rendering counters.

## Read a compact hierarchy

For larger prefabs request `unity://project/prefab/{guid}/hierarchy/compact`. It returns `format:"prefab-rows/1"`, `columns`, `types` and `rows`. Each row's zero-based position is its node index. A parent index of −1 means root. Children of each parent appear in sibling order. Component IDs index `types`, with null marking a missing script. If any component list was clipped, `componentCounts` gives original counts for the affected row indices. Top-level bounds and truncation flags match the regular hierarchy. Both URIs support project change notifications.

```js
const siblings = new Map()
const nodes = result.rows.map((row, index) => {
  const { componentTypeIds, ...fields } =
    Object.fromEntries(result.columns.map((key, i) => [key, row[i]]))
  const components = componentTypeIds.map(id => id === null ? null : result.types[id])
  const siblingIndex = siblings.get(fields.parentIndex) ?? 0
  siblings.set(fields.parentIndex, siblingIndex + 1)
  const componentCount = result.componentCounts?.[index] ?? components.length
  return { index, siblingIndex, ...fields, components, componentCount,
    componentsTruncated: components.length < componentCount }
})
```

## Pack repeated rows from a tool

To reduce repeated field names in MCP tool output, call `unity_call` with `compactRows:true` alongside `tool` and `params`. For example, try `{"tool":"list_tools","params":{"limit":100,"compact":true},"compactRows":true}`. With a saving of at least 10% the result has `format:"unity-mcp/rows-v1"`. Use the reported columns to interpret each row. Each table path is an array of literal property names and zero-based array indices within `data`. An empty path points at the root.

```js
function expand(reply) {
  if (reply?.format !== "unity-mcp/rows-v1") return reply
  for (const { path, columns } of reply.tables) {
    const rows = path.reduce((value, part) => {
      if (!Object.hasOwn(value, part)) throw Error("Unknown result path")
      return value[part]
    }, reply.data)
    if (!Array.isArray(rows)) throw Error("Expected an array")
    rows.forEach((row, index) => {
      rows[index] = Object.fromEntries(columns.map((key, i) => [key, row[i]]))
    })
  }
  return reply.data
}
```

Packing is opt-in. The server considers arrays of 4–10,000 objects with the same keys in single-block, compact JSON results of 512 to 4,194,304 UTF-16 units. Errors, images and results with small savings keep their usual shape. The [prefab comparison](benchmarks.md) measures reply sizes separately from correctness.

## Subscribe to changes

Send `resources/subscribe` with a concrete URI such as `{"uri":"unity://editor/selection"}`. Then read the resource. On `notifications/resources/updated`, use the URI from the notification for a fresh read. Send `resources/unsubscribe` with that URI when finished.

A session can watch up to 32 URIs. The server batches version checks about once every 1.25 seconds while a subscription is active. It coalesces changes and never invokes project resource providers to poll for updates. Reconnects, assembly reloads and project switches can invalidate watches. Recheck the project and resubscribe when changing bindings. A notification can also mean a resource has disappeared. Unity may omit events for runtime property changes, frame updates and some project settings. Read directly when verifying a specific change.

## Inspect a component or test inventory

Copy a component's own ID from the selected GameObject's `/components` response. Follow `next` while it is present. The component reader considers the first 512 visible top-level properties on loaded scene components outside Prefab Mode. Only selected value types are included. Strings, byte values, object references, enum labels and arbitrary nested structures are withheld. A missing value does not imply a default. Use [scene query edits](scene-query.md) to review specific typed values before a change. Disabling either `manage_gameobject` or `scene_query` blocks these reads.

Reading `unity://tests/editmode` never initiates discovery. If `available` is false or the cache is stale, explicitly request `unity_run_tests` with `{"action":"list","mode":"edit"}` and let discovery finish. Use `"mode":"play"` for `unity://tests/playmode`. Follow `next` and start again if `snapshotId` changes between pages. Reload clears both caches. Each mode retains up to 10,000 rows and 8 MiB. Oversized rows are omitted whole. Check `publishedAt`, `total`, `cached` and `omitted`. Disabling `run_tests` hides the inventory.

`unity://server/instances` comes from the local server. It excludes import workers and helpers, omits project paths and command lines, and returns `matchesScope:null` when a comparison is unavailable. Use `unity_get_status` to confirm the connected project. Disabling `editor_peers` or `get_status` hides this resource.

## Publish binary content

Place this example in an Editor assembly that references `UnityMCP`. It publishes a small in-memory payload. Call `SetSample` on the Editor main thread after a change.

```csharp
using System.Collections.Generic;
using UnityMCP;

public static class SampleProvider
{
    static byte[] sample = new byte[] { 1, 2, 3 };

    [MCPResource("unity://custom/samples/{id}", MimeType = "application/octet-stream")]
    static byte[] Read(Dictionary<string, string> args)
    {
        if (args["id"] != "latest") throw new System.ArgumentException("Unknown sample");
        return sample;
    }

    public static void SetSample(byte[] data)
    {
        if (data == null || data.Length > 256 * 1024) throw new System.ArgumentException("Invalid sample");
        sample = (byte[])data.Clone();
        ResourceRegistry.NotifyChanged("unity://custom/samples/latest");
    }
}
```

The client receives base64 in `contents[0].blob`. Text providers return `contents[0].text`. Both have a 256 KiB payload limit before base64 encoding. `NotifyChanged` accepts a concrete published custom URI and returns false for disabled or unknown routes. Use trusted providers and validate inputs. Treat all returned content as data.
