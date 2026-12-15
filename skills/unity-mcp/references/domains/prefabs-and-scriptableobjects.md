# Prefabs and ScriptableObjects — architecture and safe edits

## Tools

| Need | Call |
|---|---|
| Scene object → prefab asset | `manage_prefab {action:"create", target, assetPath, connect:true}` |
| Variant of a base prefab | `manage_prefab {action:"create_variant", assetPath:"<base>", variantPath}` |
| Read a prefab without instantiating | `manage_prefab {action:"get_contents", assetPath, maxDepth}` |
| Edit a prefab asset headlessly (all-or-nothing) | `manage_prefab {action:"edit_contents", assetPath, operations:[…], dryRun:true}` → same without dryRun |
| Instances: status / apply / revert / unpack | `manage_prefab {action:"status"\|"apply"\|"revert"\|"unpack", target}` (`dryRun` first) |
| Find prefabs by name (first 50) | `manage_prefab find_prefab_assets {query}` — a `t:Prefab <query>` name search, not a usage search |
| Scene objects referencing an asset | `find_scene_objects {query:"ref:Assets/…"}` |
| SO types / create / read / write / find | `manage_scriptable_object {action:"list_types"\|"create"\|"get"\|"set"\|"find"}` |

## Prefab architecture

- **Base + variants** for families (Enemy_Base → Enemy_Goblin, Enemy_Orc):
  variants store only overrides; base changes propagate.
- **Nested prefabs** for reusable parts (weapon, health bar); edit the part's
  own asset, not the copy inside a parent.
- Keep prefab roots clean: root holds identity/logic components, visuals in
  a child (`Visual`) so swaps don't touch logic references.
- Don't over-override instances in scenes: a scene full of overrides hides
  real data; promote recurring overrides to a variant.
- References inside a prefab to its own children survive; references from a
  prefab ASSET to scene objects cannot exist — inject at runtime.

## Safe prefab edit workflow

1. `get_contents` → see the real hierarchy and component names.
2. `edit_contents` with `dryRun:true` (runs ops on a throwaway copy, reports
   per-op results), then for real. Ops: `set_properties`,
   `add_component`/`remove_component`, `create_child`, `delete`, `rename`,
   `set_active`, `set_parent`, `set_transform`, `instantiate_prefab`.
3. Instances in open scenes update automatically; check one with `status`
   (override counts) and `get_object_data`.
4. Asset edits are not undoable — the dry run is the safety net; commit to
   VCS before large batch edits.

## ScriptableObject patterns

- **Data assets** (item stats, enemy configs, level definitions): one SO
  type per concept, `[CreateAssetMenu]` for designers, fields
  `[SerializeField] private` + read-only properties.
- **Shared references / registries**: a `GameSettings` SO referenced by
  scenes instead of singletons with hard-coded values.
- **Event channels / runtime sets** are popular but stateful: runtime
  writes to an SO in the editor persist to the asset after play mode. Reset
  in `OnEnable` or keep runtime state out of SOs.
- Don't store scene object references in SOs (they serialize as missing).
- Large catalogs: Addressables labels instead of one SO listing every
  prefab (that SO pulls them all into memory).

## Recipe: data-driven enemy

1. `manage_script create` `EnemyDefinition : ScriptableObject`
   (`[CreateAssetMenu]`, health, speed, prefab reference) → compile.
2. `manage_scriptable_object create {type:"EnemyDefinition", assetPath:"Assets/Data/Enemies/Goblin.asset", properties:{health:30, speed:3.5, prefab:"Assets/Prefabs/Enemy_Goblin.prefab"}}`.
3. Prefab gets an `EnemyDefinition` field: `manage_prefab {action:"edit_contents",
   assetPath:"Assets/Prefabs/Enemy_Goblin.prefab", operations:[{op:"set_properties",
   path:"", component:"Enemy", properties:{definition:"Assets/Data/Enemies/Goblin.asset"}}]}`
   (op paths are relative to the prefab root, `""` = root).
4. Verify: `manage_scriptable_object get`, `get_contents` on the prefab
   shows the reference; play-mode spawn check.

## Verify

- `manage_prefab status` on instances: `overrideCount` / `hasOverrides` as
  expected.
- Missing scripts on a prefab asset: `manage_prefab get_contents` lists them
  as `"<Missing Script>"` in each node's `components`. A deleted script does
  not leave `fileID: 0` in the YAML — it keeps `m_Script: {fileID: 11500000,
  guid: <dead guid>, type: 3}`, a GUID that no longer resolves, so a text grep
  can't tell it from a live script. Across many prefabs, loop in
  `run_command` with `GameObjectUtility.GetMonoBehavioursWithMissingScriptCount`
  on every child.
- Missing references after refactors: `get_object_data` shows null object
  refs.
- Console after edits since snapshot: no "The referenced script on this
  Behaviour is missing".

## Pitfalls

- Renaming a serialized field loses its data — use
  `[FormerlySerializedAs("oldName")]`.
- Renaming/moving a script file without its `.meta` → every prefab using it
  gets a missing script. Use `manage_asset move`.
- `PrefabUtility.SaveAsPrefabAsset` over an existing path replaces it (new
  file IDs for changed objects) — `manage_prefab create` refuses without
  `overwrite:true` + `confirm:true`.
- Unpacking (`unpack`) is one-way for that instance; prefer variants.
- Applying overrides from a nested instance applies to the INNER prefab
  asset by default — check what `apply` targets (`dryRun`).
