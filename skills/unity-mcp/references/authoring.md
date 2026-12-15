# Authoring safely — confirm, dryRun, authoring root, undo, property writes

Read this before a delete, overwrite, move or bulk change, and before writing
curves, gradients or object references through a property tool.

## Safety: confirm, dryRun, authoring root, undo

- **`confirm:true` is REQUIRED** for `manage_asset delete`, `manage_script
  delete`, `manage_packages remove`, `manage_build switch_platform`,
  `manage_project_settings remove_tag/remove_layer/remove_sorting_layer` (and
  `set_layer` over a differently named slot), `record delete`,
  `overwrite:true` replacing an existing file (`manage_prefab
  create/create_variant`, `manage_scriptable_object create`, `manage_script
  create`, `manage_scene create`, `manage_uitk create_*`, `manage_material
  create`, `manage_texture create`, `record encode` inside `Assets/`),
  `manage_scene save {scenePath}` over a different existing scene, and
  `manage_scene load/create` while an open scene has unsaved changes (save
  first with `manage_scene save`, or confirm to discard). Without it:
  `CONFIRM_REQUIRED`, nothing changes.
- **`dryRun:true` previews** the other mutations too (`manage_script
  create/update` — writes and compiles nothing; update needs no confirm,
  `manage_asset move/copy/import`,
  `manage_prefab apply/revert/unpack`, `manage_gameobject destroy`,
  `manage_build build/set_scenes`, `manage_packages add`) — it wins over
  `confirm`.
- **Authoring root.** Bare paths given to `manage_script create/update/delete`,
  `manage_material create`, `manage_texture create`, `manage_prefab
  create/create_variant`, `manage_scriptable_object create`, `manage_scene
  create` / `save {scenePath}` (missing folders are created) and
  `manage_asset` mutations resolve
  under `manage_editor get_authoring_root` (default `Assets`) and may not
  escape it (`PATH_OUTSIDE_ROOT`); an explicit
  `Assets/…` path is clearest. Narrow it to sandbox yourself:
  `manage_editor {action:"set_authoring_root", root:"Assets/AgentWork"}`
  (session-scoped; `UNITY_MCP_AUTHORING_ROOT` sets the default). Reads and
  searches are not confined. Every file write refuses `..` segments and
  paths outside the project. An existing file it changes must be in
  `Assets/` or an embedded `Packages/<name>/` (so `edit_script` /
  `apply_text_edits` cannot touch `ProjectSettings/` — use
  `manage_project_settings`); a new file must be under the authoring root.
- **Undo.** Every mutating tool call is its own Ctrl+Z step, and a call
  that fails rolls back its own undo-tracked changes (files it already wrote
  stay — tools validate before writing);
  `manage_undo` performs and lists them (`history` = what Ctrl+Z hits next).
  Asset, prefab-asset, package, scene-file and build-settings writes are NOT
  undoable (descriptions say so; the gates above are the safety net). Undo
  restores serialized state only (`undo.coverage` warns).

## Content-creation tools

**Property writes** (`manage_gameobject set_properties`, prefab ops,
`manage_scriptable_object set`, `manage_project_settings set`) share one
engine: field names (`mass` → `m_Mass`), `items[2]`, `items.Array.size` to
grow, vectors/colors as objects, lists or `#hex`, enums by name, references
by asset path/guid/globalId/hierarchy path. All-or-nothing: an unknown key is
`INVALID_ARGS` with `didYouMean` and nothing is applied; results carry
`changes` with before/after. Curves: a number, a preset (`"easeInOut"`,
`"fadeOut"`…) or `[[t,v],…]`; gradients: `[[t,"#hex"],…]` or a color;
particle MinMaxCurve `[min,max]` / `{curve, multiplier}`; MinMaxGradient
`[colorA,colorB]` / `{gradient}` — `get_object_data` dumps the same shapes,
so read values can be written back as-is. Per-tool details (prefabs,
ScriptableObjects, project settings, materials, textures, ProBuilder): the
matching domain guide.
[domains/README.md](domains/README.md) lists the guides.
