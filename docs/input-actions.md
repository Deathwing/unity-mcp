# Author Input System actions

Use `manage_input_actions` in the Editor to inspect and edit native `.inputactions` assets. The tool requires Unity's Input System package 1.7 or newer. The Editor reports `NOT_SUPPORTED` when the package is unavailable.

## Inspect an asset

Send `{"action":"query","path":"Assets/Input/Controls.inputactions"}` to read maps, actions, binding IDs, processors, interactions, composite parts and control schemes from the source. Add `"map":"Gameplay"` to select one map. Map and action selectors accept names or IDs.

Use `"action":"validate"` to check identities, map and action names, binding ownership, composite order and whether the native package can load the source. The result lists exact control paths used by multiple bindings within a map. Group names and paths compare case-insensitively. A binding without groups overlaps every group. Distinct maps may share controls. A structural error includes the failed check. The tool compares literal paths, so resolving wildcard paths or device aliases requires a runtime input test.

## Create a map and bind an action

Choose an existing folder under the project's Assets authoring root. Preview this request to create a new asset or add the map to an existing one.

```json
{
  "action": "preview",
  "path": "Assets/Input/Controls.inputactions",
  "edits": [
    {"op": "add_map", "name": "Gameplay"},
    {"op": "add_action", "map": "Gameplay", "name": "Jump", "type": "Button"},
    {"op": "add_binding", "map": "Gameplay", "action": "Jump", "path": "<Keyboard>/space", "groups": "Keyboard"}
  ]
}
```

Check the proposed IDs, binding paths and file hashes in `plan`. Repeat the request with `"action":"apply"` and copy the returned `planHash` into `expectedPlanHash`. Apply verifies the source and importer metadata against the preview, creates a recoverable checkpoint, imports the file synchronously and compares Unity's loaded action asset with the planned native result. The success response includes the asset GUID and checkpoint ID. Use `manage_asset_checkpoint` to inspect or restore that checkpoint.

An edit list can contain 1–64 operations in dependency order. A value action accepts `"type":"Value"` and an optional `expectedControlType` such as `Vector2`. Other supported types are `Button` (the default) and `PassThrough`. For an arrow-key movement composite, add a `Move` action first, then include this edit.

```json
{
  "op": "add_composite",
  "map": "Gameplay",
  "action": "Move",
  "path": "2DVector",
  "groups": "Keyboard",
  "parts": [
    {"name": "up", "path": "<Keyboard>/upArrow"},
    {"name": "down", "path": "<Keyboard>/downArrow"},
    {"name": "left", "path": "<Keyboard>/leftArrow"},
    {"name": "right", "path": "<Keyboard>/rightArrow"}
  ]
}
```

The composite name must be registered with the installed Input System. Part names must match control fields on that composite. Each part receives its own stable binding ID and the supplied groups. Separate multiple groups with a semicolon.

## Rebind an existing control

Query the map, copy a binding ID and include `{"op":"rebind","map":"Gameplay","id":"<binding ID>","path":"<Gamepad>/buttonSouth"}` in a preview. This also works for an individual composite part. The edit preserves the binding ID, map and action IDs, existing control schemes, unknown fields, file encoding and surrounding source text. A newly introduced conflict yields `BINDING_COLLISION` with both binding IDs and their groups. Existing conflicts can be resolved in the same edit list.

Edits run in stable Edit mode on UTF-8 files of up to 1 MiB. Save and close the target's Input Actions editor first. When editing the project-wide asset, also close the Input Actions page in Project Settings. The JSON asset name must match the filename. The single-file workflow requires **Generate C# Class** to be disabled because enabling it makes the importer write a second file. For new assets, the tool checks all enabled default Input Action Importer presets before writing. Unity evaluates preset filters against the imported object. Until creation, the tool conservatively requires each of those presets to disable or exclude wrapper generation, including filtered presets. New controls use `<Device>/control` syntax. Existing control scheme definitions, processors and interactions remain in the asset.
