# Audit a project before a build

`unity_quality_audit` scans the saved `Assets` tree without changing it or opening an Editor. Start with `{}`. To apply stricter project rules, choose layers and a component budget for your project.

```json
{
  "failOn": "warning",
  "forbiddenLayers": [31],
  "maxComponents": 24,
  "includeUnreferenced": true,
  "limit": 50,
  "offset": 0
}
```

Check `verdict` in CI. A request can succeed and return `fail`. Errors fail by default. With incomplete coverage and no blocking findings the verdict is `inconclusive`. Each finding includes a project path, the rule, a suggested next step and available evidence such as a file ID, GUID or conflicting asset. Findings are sorted by severity. Use `nextOffset` to page and compare `coverage.fingerprint` between pages.

- The shared [asset index](project-memory.md) detects missing or malformed metadata, duplicate GUIDs and duplicate assembly definitions. Byte-identical saved scenes and prefabs are reported for review.
- Scene and prefab text checks cover duplicate object IDs, local component and hierarchy links, null scripts on non-stripped MonoBehaviours, and script GUIDs that point to an incompatible asset. Project rules apply to serialized GameObject layers and local component counts. Prefab inheritance requires Editor verification.
- Scripts outside the index may come from packages. `includeUnreferenced` flags prefabs without known incoming serialized links. Check dynamic loading and addressables before making removal decisions. The tool never deletes files.
- `coverage` reports skipped files and index issues. The second pass reads up to 16 MiB per scene or prefab, 128 MiB total, within 30 seconds. At most 5,000 findings per severity are retained for paging. `omitted` reports overflow.

Restart the updated MCP server to load this offline check.
