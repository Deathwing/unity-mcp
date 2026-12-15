# Query scenes and edit serialized values

Use `scene_query` in the Editor to answer questions such as “Which trigger boxes are inactive, how large are they, and where are they relative to their parents?” The tool reads the current state of loaded scenes, including unsaved edits. It never opens scenes, calls project getters or applies changes. Use `from` to follow an explicit reference within the search area.

## Find the field names

Pass one to four concrete component types. A GameObject must have every type listed without `from`. A short name must be unique. For a namespaced type you can pass the full name.

```json
{
  "components": [{"type":"BoxCollider"}, {"type":"Transform"}],
  "discover": true,
  "limit": 1
}
```

`schema` lists up to 48 visible top-level paths and serialized types per component on the first match. Check each sample's `truncated` flag. For nested fields or array elements, pass the sample's `instanceId` to `get_object_data` and copy the exact path.

## Read just the fields you need

```json
{
  "active": false,
  "components": [
    {"type":"BoxCollider", "equals":{"m_IsTrigger":true}, "fields":["m_Size", "m_Center"]},
    {"type":"Transform", "fields":["m_LocalPosition"]}
  ],
  "limit": 10
}
```

Each row gives a GameObject handle, hierarchy path, scene, layer and active state. The row's `components` array follows request order. Each entry contains an `instanceId` and its selected `fields`. Use the GameObject's `globalId` when available for saved scenes. Keep session IDs as strings.

- Use `scenePath` for one loaded scene and `rootId` for a GameObject and its descendants. Copy the GameObject's `instanceId` from a row or `find_scene_objects`. Exact `name` matches include duplicates. Use `nameStartsWith:"Tree"` to match a case-sensitive prefix such as “Tree” in “Tree Oak”. Omit `active` to include both active and inactive hierarchies.
- Types match exactly. For example, use `RectTransform` for a UI object. If a GameObject has several components of one requested type, specify a zero-based `index` in that component entry. An absent index on duplicate components produces an `ambiguousComponent` gap. An explicit index beyond the available components excludes that object.
- Each entry accepts up to six paths in `fields` and six in `equals`. All conditions must match. Compare booleans, numbers, strings and array sizes directly. Floating-point comparisons use exact equality at the field's precision. For object references, compare the ID string or use `null` for a zero ID. A nonzero ID alone cannot establish that the target still resolves.
- Projections also support enums, colors, vectors, quaternions and rectangles. A reference returns `{"instanceId":"…"}` or `null`. Select individual array elements or the size instead of an entire collection. Strings longer than 256 UTF-16 units return a prefix, length and `truncated:true`.

## Find objects missing a component and summarize a range

To check the radii of large trigger spheres without a Rigidbody on the same GameObject, run this query. It includes a radius of 2 and excludes a radius of 10.

```json
{
  "components": [{
    "type": "SphereCollider",
    "equals": {"m_IsTrigger": true},
    "where": [
      {"path":"m_Radius", "op":"gte", "value":2},
      {"path":"m_Radius", "op":"lt", "value":10}
    ],
    "fields": ["m_Radius"],
    "stats": ["m_Radius"]
  }],
  "without": ["Rigidbody"],
  "limit": 5
}
```

`without` excludes a GameObject if it has **any** of up to four exact component types. This only tests the object itself. Check parents separately if a Rigidbody on an ancestor would also satisfy your design.

Each component accepts up to six `where` conditions in addition to `equals`. Every condition must hold. To require **at least one** of a further group of conditions, add `any` with one to six entries in the same format. Every alternative must be valid even when the first one matches. Use exact serialized paths and limit text operands to 256 UTF-16 units.

| Operator | Value |
| --- | --- |
| `eq`, `ne` | Boolean, number, string, declared enum name, reference ID string or null reference |
| `lt`, `lte`, `gt`, `gte` | Finite number for a numeric field or array size |
| `in`, `notIn` | List of 1–16 equality operands. Every element must be compatible with the field, even after a hit. |
| `contains`, `startsWith`, `endsWith` | Case-sensitive, ordinal text within the full serialized string |

For example, use `{"path":"m_Mesh","op":"notIn","value":[null,"1234"]}` on `MeshFilter` to skip unassigned meshes and one known ID. Substitute the current session's ID. This compares handles without loading targets.

Request `stats` for up to four numeric fields or array sizes per component. Each distinct path gets a result with its zero-based `component`, `path`, `count`, `min`, `max`, `sum` and `mean`. Statistics include **all successful matches**, even with `limit:0` or a nonzero offset. With zero matches only the component, path and count are present. Statistics use double precision, so large integers can round. If the total overflows, the entry reports `overflow:true` and omits the sum and mean.

## Inspect a referenced component

Suppose a project component called `DoorSwitch` stores a GameObject or a BoxCollider in a serialized field named `destination`. This query finds switches whose destination collider is disabled or configured as a trigger.

```json
{
  "components": [
    {"type":"DoorSwitch", "fields":["destination"]},
    {
      "type":"BoxCollider",
      "from":{"component":0, "path":"destination"},
      "any":[
        {"path":"m_Enabled", "op":"eq", "value":false},
        {"path":"m_IsTrigger", "op":"eq", "value":true}
      ],
      "fields":["m_Size", "m_IsTrigger"]
    }
  ]
}
```

Replace the example type and field with ones in your project. Each `from.component` points to an **earlier** zero-based entry. The path can include a serialized array element such as `destinations.Array.data[0]`. Up to three links fit in one query. A link back to a previously visited object is evaluated once for that entry, without recursion.

- A component reference selects that exact component. To look up a different component on its GameObject, add `"owner":true` inside `from`. GameObject references always use this lookup. Use the entry's `index` only with a GameObject lookup. Duplicate types without an index produce an ambiguity gap.
- Null references and absent target types exclude the row. A nonzero ID outside the indexed scene or subtree, including an asset, missing object or unscanned object, produces an `unresolvedReference` gap. No asset is loaded to determine which case applies. A non-reference field produces `notObjectReference`.
- `scenePath` and `rootId` bound both sources and targets. Name, active and `without` filters apply to the source. Linked projections include `gameObjectId` alongside the component's `instanceId`. Statistics count one contribution per matching source, even if several point to the same target.

## Check coverage before using counts or statistics

`matched`, `active`, `inactive` and `byLayer` cover all successful matches in the scan. Use `limit:0` for counts alone. A page holds up to 50 rows, default 10. When `nextOffset` appears, repeat the request with that `offset`. Each call scans again in scene and hierarchy order, so changes between pages can affect the results.

**Check `complete` even when no rows match.** Missing paths, unsupported values, incompatible filters and ambiguous components exclude a GameObject from all counts and statistics. A nonnumeric or nonfinite statistic produces an `incompatibleStatistic` gap. `skipped` counts those objects. `gaps` lists the first eight with the GameObject ID, zero-based component position and reason. A failed condition ends inspection of that object, so a complete scan with no matches cannot confirm that later paths exist.

`truncated` indicates more rows after the page or a stopped scan. `stopReason` reports cancellation, a three-second scan budget checked between objects, a scene with over 50,000 roots, or `maxScanned` (default 5,000, range 1–50,000). Looking for `rootId` counts toward the scan budget. Narrow the scene or raise the budget to investigate a partial count. Paging alone cannot extend the scan.

Queries with links first index live GameObjects and components within the search area. They share the scan deadline and stop with `referenceIndex` if another object would exceed 200,000 indexed entries. A partial index can omit matches in either direction. Narrow the scope before using those results.

Use [reference inspection](discovery-and-impact.md) for incoming asset references and [control tracing](control-trace.md) for persistent button listeners.

## Preview and apply a batch edit

Use `scene_query_edit` in stable Edit mode. Select either **all matches of a complete scene query** or **an explicit list of native assets**. The tool previews by default. To disable every trigger box on a GameObject whose name starts with “Retired”, use the `enabled` shortcut for Renderer or 3D Collider components.

```json
{
  "action":"preview",
  "query":{
    "nameStartsWith":"Retired",
    "components":[{"type":"BoxCollider", "equals":{"m_IsTrigger":true}}]
  },
  "component":0,
  "enabled":false
}
```

1. Supply a `scene_query` without `limit`, `offset` or `discover`. Choose the zero-based `component` entry to change. A linked entry selects the referenced target. The tool requires 1–32 complete matches, each selecting a distinct editable component outside preview scenes and Prefab Mode.
2. Review every row of `plan.changes`, including scene, path, source and target IDs, property and before/after values (0 disabled, 1 enabled). `wouldChange` excludes targets already in the requested state.
3. Repeat with `"action":"apply"` and copy `planHash` into `expectedPlanHash`. The tool reruns the query and checks the resulting ordered selection and planned changes. A different selection or enabled state requires a fresh review. The hash does not cover unrelated scene properties.

### Change several properties in one step

Replace `enabled` with `properties`. This preview changes the size and center of each matching BoxCollider. The query selects the objects. The optional `expect` block checks **every** selected component. One missing field or unexpected value aborts the entire batch.

```json
{
  "query": {
    "nameStartsWith": "Pickup",
    "components": [{"type":"BoxCollider"}]
  },
  "component": 0,
  "expect": {"m_IsTrigger":true},
  "properties": {
    "m_Size": {"x":2, "y":1, "z":2},
    "m_Center": {"x":0, "y":0.5, "z":0}
  }
}
```

In `plan.changes`, check each target and its `fields`. Each field shows its exact path, type and previous value. A write adds `after`. A precondition adds `guarded:true`, including when the same path also changes. `wouldChange` counts targets, so two writes to one component count once. Unchanged targets remain part of the reviewed plan.

### Change values across saved data assets

Use `assets` in place of both `query` and `component`. Pass 1–32 distinct, exact, project-relative paths under `Assets/`. For example, suppose two ScriptableObjects contain a `retired` flag and an array of tiers. The second tier must already exist and cost 5 on both.

```json
{
  "assets": ["Assets/Data/Small.asset", "Assets/Data/Large.asset"],
  "expect": {"retired":false, "tiers.Array.data[1].cost":5},
  "properties": {"tiers.Array.data[1].cost":8}
}
```

Use `manage_scriptable_object` with `action:"find"` to collect paths and `action:"get"` to inspect serialized fields. The edit tool loads editable native main assets such as ScriptableObjects, Materials and physics materials. It rejects imported assets, sub-asset selectors, prefabs, packages, read-only files and linked paths. Previewing an asset can run Unity's normal load callbacks.

### Supported values and review checks

Each of `properties` and `expect` accepts 1–8 exact paths of at most 256 characters. Start at one of the first 512 visible top-level fields. Use dots for nested data and `.Array.data[0]` for an existing element. Use the same typed form for writes and guards.

| Serialized field | JSON input |
| --- | --- |
| Boolean, string | Boolean or text up to 1,024 UTF-16 units without NUL |
| Integer | Whole number in the field's range and within ±9,007,199,254,740,991 |
| Float, double | Finite number at field precision. Plans display doubles as strings to preserve all significant digits. |
| Enum | One exact declared name |
| Vector2, Vector3, Vector4 | Complete object with `x`, `y`, and applicable `z`, `w` |
| Quaternion | Unit rotation with `x`, `y`, `z`, `w` |
| Color, Rect | All four channels `r,g,b,a` or `x,y,width,height` |

Object references, managed references, array resizing, whole structures, persistent event bindings and hierarchy changes are outside this workflow. Set each vector as a whole. A failed `expect` returns `PRECONDITION_FAILED`. Fix the input or inspect the reported target before previewing again.

Repeat the reviewed request with `"action":"apply"` and the preview's `planHash` in `expectedPlanHash`. Apply rebuilds the plan and checks ordered target identities, fields, guards and before/after values. Changes to other fields or files are outside the hash. If the selection or reviewed values change, preview again. `NO_CHANGE` means every target already has the requested state.

Unity verifies the requested values after callbacks and groups the changes into **one Editor Undo step**. Cancellation or a failed verification reverts that group. Project callbacks can have side effects outside Undo. The tool leaves scenes and assets unsaved. Review in the Editor and save when ready, or use Edit → Undo immediately after applying.
