# Watching scene objects

Use `unity_scene_session` with saved scene objects in the selected project. Start with `{"action":"bind","target":{"hierarchyPath":"/Copper suspension footbridge"}}` in the showcase. Save any pending changes first. A binding includes the scene object's global ID, the project location fingerprint and its type. Keep the entire `handle`. It survives renames, hierarchy moves within the scene and Editor restarts as long as Unity preserves that identity.

* Pass `action: "resolve"` with the handle to get a current revision and position. A closed scene or deleted object returns `available: false`. Loading the scene may restore availability. There is no fallback to another object with the same name.
* Pass `action: "subscribe"` and a `handles` array of up to 64 unique handles. The first result contains all states, a `watch` token and a `cursor`.
* Pass `action: "poll"`, `watch` and the last cursor for subsequent differences. A missing intermediate delivery triggers a full resync when your cursor is stale. The Editor samples state on polling. Changes that reverse between samples can be missed. Use write tracing to investigate individual assignments.
* Use `action: "unsubscribe"` with the token to release the subscription. Watches survive script reloads and end when the Editor exits. Subscribe again after reopening.

## Reviewed changes

For a target GameObject, copy its handle and revision into `{"action":"apply","changes":[{"handle":{},"expectedRevision":"…","active":true}],"dryRun":true}`. Replace the empty handle with the returned object. Review all targets. Omit dryRun to commit. A stale revision rejects the group before any write. The operation verifies the result, records one Editor Undo group and leaves scene saving to you.

To coordinate file and scene edits use `unity_asset_transaction`. Its operations accept guarded prefab edits with `target.prefabPath`, `expectedPrefabSha256` and `expectedTargetId` from `unity_guarded_edit` inspection. Pass the reviewed active-state array as `sceneChanges`. It is checked before the asset checkpoint and applied last. A rejected scene validation restores the checkpoint. If the scene reply is lost, inspect current revisions and the checkpoint before deciding which changes to recover. Never retry a mutation solely because the reply is missing.
