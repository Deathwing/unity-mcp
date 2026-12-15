# Scene and project organization

## Before changing anything in an unfamiliar project

1. `manage_editor {action:"get_project_info"}` — Unity version, pipeline,
   platform, `compilationFailed`.
2. `manage_packages list` — what's installed (URP? Input System? Addressables?).
3. Folder conventions: `manage_script list` / `find_project_assets` on a few
   types; follow what exists rather than imposing a new layout.
4. `manage_scene get_open_scenes`, `get_hierarchy {maxDepth:2}` — the
   project's scene structure; `manage_build get_scenes` for boot order.
5. Narrow your blast radius: `manage_editor set_authoring_root
   {root:"Assets/<Project>/…"}` so new assets land where they belong.

## Folder layout (when starting fresh)

```
Assets/
  _Project/            (or the product name; keeps own content apart from imports)
    Art/ (Materials, Models, Textures, Sprites, Animations)
    Audio/
    Data/              ScriptableObject instances
    Prefabs/
    Scenes/
    Scripts/
      Runtime/  Game.Runtime.asmdef
      Editor/   Game.Editor.asmdef (Editor platform only)
    Settings/          URP assets, Volume profiles, Input actions
    UI/                UXML/USS/PanelSettings or uGUI prefabs
  Plugins/  ThirdParty/   (vendor content, untouched)
Packages/   manifest.json (dependencies), embedded packages
```

Asset Store/vendor folders stay untouched — wrap them instead of editing.

## Assembly definitions

- Split code into asmdefs early: faster compiles (only changed assemblies
  rebuild), enforced dependencies, testability (`testing-and-ci.md`).
- Typical graph: `Game.Core` (no Unity UI deps) ← `Game.Gameplay` ←
  `Game.UI`; `Game.Editor` references any, Editor-only platform. No cycles.
- `manage_script create {path:"Scripts/Runtime/Game.Runtime.asmdef", content}`
  then move scripts under it; read compile errors — missing references
  surface as `CS0246` type-not-found.
- Version defines (`versionDefines`) for optional packages instead of
  hard references.

## Scenes

- **Boot/persistent scene** (managers, services, audio, event system) +
  content scenes loaded additively (`LoadSceneAsync(…, Additive)`); avoids
  `DontDestroyOnLoad` sprawl and duplicate managers.
- One responsibility per scene (Level01_Geometry, Level01_Gameplay,
  Level01_Lighting) when several people/agents edit the same level.
- Hierarchy hygiene: top-level grouping objects (`--- Environment ---`,
  `Gameplay`, `UI`, `Lighting`), consistent naming (PascalCase, no "GameObject (3)").
- `manage_scene create`/`load` replace the open scene and wipe the Undo
  stack; with unsaved changes they are refused with `CONFIRM_REQUIRED`
  (nothing changes) unless `confirm:true` — `manage_scene save` first.
  `create` makes missing folders; replacing an existing scene file needs
  `overwrite:true` + `confirm:true`.
- Multi-scene editing: tools act on loaded scenes; results carry `scene` —
  check you edited the intended one; save each.

## Naming conventions (adapt to the project's)

| Thing | Pattern |
|---|---|
| Scripts / classes | PascalCase, one public type per file, file = type name |
| Prefabs | `Category_Name` (`Enemy_Goblin`, `UI_PauseMenu`) |
| Materials | `M_Name`; textures `T_Name_BaseColor/_Normal/_Mask` |
| ScriptableObject data | type-suffixed or folder-grouped (`Data/Enemies/Goblin.asset`) |
| Scenes | `Boot`, `MainMenu`, `Level01` |

## Version control hygiene

- Commit `Assets/`, `Packages/manifest.json` + `packages-lock.json`,
  `ProjectSettings/`. Ignore `Library/`, `Temp/`, `Logs/`, `obj/`, `Build*/`,
  `UserSettings/`, `*.csproj`, `*.sln`.
- Asset Serialization *Force Text* (Project Settings › Editor;
  `manage_project_settings get {category:"editor", filter:"Serialization"}`
  → `m_SerializationMode: 2`) and Version Control mode *Visible Meta Files*
  (Project Settings › Version Control; `VersionControlSettings.mode` via
  `run_command`, stored as `m_Mode` in
  `ProjectSettings/VersionControlSettings.asset` — the
  `m_ExternalVersionControlSupport` left in EditorSettings is legacy) —
  required for merges and for agents reading YAML.
- Always commit `.meta` files with their assets; a missing `.meta` = new
  GUID on the next machine = broken references.
- Large binaries via Git LFS (`.psd`, `.fbx`, `.wav`, `.png` >1 MB).
- Scene merge conflicts: avoid by splitting scenes and using prefabs;
  UnityYAMLMerge (Smart Merge) for the rest.

## Tool notes: project settings and search

- `manage_project_settings {action:"list_categories"}`; `get {category,
  propertyPath?, filter?}` dumps a settings asset (player, quality, physics,
  physics2d, time, audio, graphics, editor, tags, input, navigation); `set
  {category, properties:{propertyPath: value, …}, dryRun?}` applies several
  values as one Ctrl+Z step, saves immediately and returns before/after per
  path (unknown paths → did-you-mean). Inside `batch` it needs
  `transactional:false`.
- Tags, layers, sorting layers: `list_*`, `add_*` (idempotent), `set_layer`,
  `remove_*` (`confirm:true`; reports objects still using it). Builtin layers
  0, 1, 2, 4, 5 are read-only; `add_layer` takes the first free slot ≥ 8.
- `find_scene_objects {query}` uses Unity Search syntax (`t:Light`,
  `name*`, `ref:Assets/…`); the returned `tree` marks matches with `*`, rows
  carry `globalId` + `hierarchyPath`; page with `page` / `pageSize` (≤ 50).

## Verify a reorganisation

1. Moves only through `manage_asset move` (with `dryRun:true` first).
2. `manage_editor refresh_assets`; console since snapshot clean (missing
   script/reference warnings).
3. Open each build scene (`manage_scene load`) and count missing scripts —
   `find_scene_objects` can't (Unity Search has no query for null
   components): `run_command` summing
   `GameObjectUtility.GetMonoBehavioursWithMissingScriptCount` over every
   GameObject in the scene (prefab assets: `manage_prefab get_contents` lists
   `"<Missing Script>"`). Then `run_tests` full suite; `manage_build build
   {outputPath:"Builds/Win/Game.exe", options:["Development"]}` (`outputPath`
   is required; `dryRun:true` validates first) as the final gate.
