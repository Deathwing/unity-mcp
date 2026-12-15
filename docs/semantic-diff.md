# Semantic asset diffs

`unity_semantic_diff` reads Unity text assets and their `.meta` files from the selected Git project. It works with the Editor closed. Install the updated server and restart the MCP host to load the tool.

## Compare a change

Compare the current files to `HEAD`, including untracked assets, with an empty argument object. To review a particular scene and prefab, pass their paths.

```json
{
  "paths": ["Assets/Scenes/Lobby.unity", "Assets/Doors/Lift.prefab"]
}
```

For a committed change, supply two local revisions. Branches, tags, full commit IDs and expressions such as `HEAD~1` work. The result gives the resolved commit IDs. The special target `WORKTREE` reads the current files on disk.

```json
{
  "base": "HEAD~1",
  "target": "HEAD",
  "maxFiles": 20,
  "maxChanges": 150
}
```

Paths are literal files relative to the project under `Assets`, `Packages` or `ProjectSettings`. Scenes, prefabs, ScriptableObject assets, materials, animation clips and controllers are supported. Selecting a serialized asset also selects its metadata. Selecting another importer's `.meta` file, such as `Assets/Scripts/Lift.cs.meta`, compares its GUID and importer settings. Automatic discovery includes tracked changes and untracked, non-ignored files under those roots.

## Read the result

- Each file has a project-relative `path`, its before and after GUIDs when available, `changeCount`, `changes` and `diagnostics`. A move with a unique, preserved GUID within the selection includes `basePath` and one `asset-moved` change. Include both paths when reviewing a move explicitly.
- Object and component records carry their Unity type and exact local `fileId` as a string. Attached components identify their owning GameObject by name and ID. A MonoBehaviour reports its serialized class identifier or script GUID. New and removed documents have one object record each.
- Property changes show serialized values on each side. Transforms identify changed position, rotation, scale and hierarchy fields. Prefab overrides match by source object and property path, so reordering distinct overrides produces no change. Other array properties use serialized indices.
- A `referenceRisk` can flag a cleared or retargeted reference, a removed object or asset GUID, or a reference to a missing local file ID. A reference to a GUID that disappeared from the selection carries `target-guid-removed-at-selected-path`. Include unchanged scenes or prefabs in `paths` to check their references to changed asset GUIDs. Dependencies outside the selection and dynamically loaded references require separate inspection.
- `complete` is false when files or change rows were omitted or diagnostics prevented a comparison. `omittedFiles` counts unexamined candidate paths. `totalChanges` and `omittedChanges` count records in examined files. Narrow `paths` to focus the output. Long serialized values are shown as 240-character previews.

## Serialization and limits

The reader matches Unity's tagged YAML documents by file ID and walks mappings and sequences. It compares scalar and inline mapping values as serialized text. Binary assets, Git LFS pointers, ambiguous overrides and unsupported YAML forms produce a per-file diagnostic. Git object access reads stored blobs locally. The tool does not launch Unity or update the index.

A request examines up to 12 files and returns 80 changes by default. The maximums are 32 paths and 300 change records. Each asset may contain up to 2 MiB and each sidecar up to 256 KiB. The combined read budget is 32 MiB. Git path discovery is capped at 2 MiB per listing, and the request has a 60-second deadline.
