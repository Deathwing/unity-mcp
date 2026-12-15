# Three-way merge for Unity text assets

`unity_semantic_merge` combines changes to one existing serialized asset under `Assets/`. The server reads three immutable Git blobs, matches Unity documents by signed local file ID and compares their serialized properties. No Editor connection is needed.

Start with a project-scoped plan.

```json
{"path":"Assets/Scenes/Lift.unity","ours":"main","theirs":"lift-art"}
```

The default base is the unique Git merge base. With multiple merge bases, supply its revision explicitly. The response includes the resolved commits, changes, conflicts and whether the worktree matches ours. Keep these commit IDs for apply and rollback.

Independent properties can merge on the same component. Lists, inline vectors, nested mappings and prefab modification sets are each treated as one top-level property. For an overlapping property, review both versions and submit the same plan with a resolution.

```json
{"path":"Assets/Scenes/Lift.unity","ours":"main","theirs":"lift-art","resolutions":[{"fileId":"-903038411123400001","property":"m_LocalPosition","use":"theirs"}]}
```

Repeat the complete plan with `"action":"apply"` and its `reviewToken` in `approve`. Applying requires the working asset to match ours, including all property content. Git conflict markers and unrelated working edits require a separate clean checkout. The server verifies the asset GUID across all sides, checks local references, and preserves the working file's UTF-8 BOM and newline style. The write replaces the one working file atomically. The response supplies a `rollbackToken`. Pass it as `approve` with `"action":"rollback"`, using the same resolved revisions and resolutions. Rollback requires the exact merged bytes.

The tool leaves staging and committing to the caller. It handles existing files of up to 2 MiB with stable asset paths and GUIDs. Object removal, colliding additions, changing document types, dangling local references, transform hierarchy cycles and ambiguous script replacements require manual review. External references stay serialized as supplied. Verify external assets, prefab behavior and gameplay dependencies in Unity before staging. Change and conflict samples are capped at 100 each. Counts cover the full file. On a conflict-free plan, supply `previewStart: 0` to read the candidate text in pages of 32,768 characters.
