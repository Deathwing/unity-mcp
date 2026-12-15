# Project memory and asset impact

`unity_project_memory` reads saved files in the server's selected Unity project. It works with the Editor closed and reports the coverage of the asset index with each asset query.

| Action | Arguments | Result |
| --- | --- | --- |
| `refresh` | Optional `force` | Count, coverage and fingerprint of the current asset index. `force: true` rereads file contents. |
| `search` | `query`, optional `kind`, `limit` and `offset` | Matches asset paths, GUIDs, assembly names, embedded package names and versions, and the titles, text, evidence and source paths of saved records. All query terms must match. |
| `visual_search` | `visual.folder`, at least one of `query`, `target` or `visual.pngBase64` | Up to three ranked 32 × 32 previews, evidence, coverage and a placement preview request for prefabs. PNGs work offline. Set `visual.editor` to true for other supported assets. |
| `context` | `target`, optional `limit` | An asset's direct dependencies, incoming references and related records. Pass a full memory ID for the record and current status of each source. |
| `impacted_by` | `target`, optional `depth` and `limit` | Reverse dependencies, starting with direct users. Each entry includes its shortest distance and the asset or GUID it references on that path. |
| `record` | `kind`, `title`, `text`, `sources`, and `evidence` for a verified scenario | A saved record with an ID and source hashes. |
| [`plan_checks`](check-plan.md) | `sources`, optional Unity test list, checks and run evidence | Ranked checks, affected assemblies and coverage gaps. |

Use a project-relative asset path or a 32-character GUID as the asset `target`. A GUID query can find references to an asset that has already been deleted. `matchCount` shows how many assets own the GUID. Asset queries default to 12 items per result list and accept up to 30. Search returns `nextOffset` when either list has more matches. Impact follows up to eight links by default and accepts up to 20. `depthLimitReached` means known edges lead beyond that depth.

```json
{"action":"impacted_by","target":"Assets/Scripts/Actor.cs","depth":4}
```

## Find assets by appearance

When project names look like `Prop_042`, give the search an example or supply short descriptions keyed by lowercase Unity GUID. This example looks for a barrel in a selected folder. Replace the GUID with the one from your project.

```json
{
  "action":"visual_search",
  "query":"rusty metal drum",
  "visual":{
    "folder":"Assets/Harbor",
    "editor":true,
    "captions":{"abcdef0123456789abcdef0123456789":"rusted metallic barrel"}
  }
}
```

For an image search, replace `query` with `target` set to the project path or GUID of an example on this page. The example is excluded from results. Alternatively supply a non-interlaced PNG as standard base64 in `visual.pngBase64` (up to 2 MiB). You can combine text with either image reference. `items` includes the score, evidence and a small `thumbnail.pngBase64` for each match. Compare these before choosing. For a prefab, send its `placement.args` to `unity_environment_kit` after adding the scene area as `target`, for example `{"hierarchyPath":"/Harbor"}`. Set the position and slot ID as needed and [review placement](environment-kit.md) before applying. Search never modifies the scene.

The local comparison uses alpha silhouette overlap, mean color and the color at overlapping pixels. Scores measure resemblance, not confidence about the subject. Text search combines filenames, asset metadata, supplied captions and estimated colors and proportions. It normalizes a short list of common synonyms. Set `visual.infer:false` to omit the estimated labels. There is no learned object classifier. Text requires at least 80% of distinct terms and an image requires at least 70% resemblance. Combined scores weight the image 55% and text 45%. `match:"poor"` means no candidate passed. `no_coverage` means no searchable candidates remained.

- Use up to 256 captions of 240 characters each per call. The tool keeps captions and query images request-local. It uses no external inference service or image upload. The calling MCP client receives thumbnails in the result.
- PNGs use saved source pixels (non-interlaced, 2,048 pixels per side, 8 MiB per asset). Each request reads up to 96 MiB of PNG sources and decodes up to 64 million pixels.
- With `visual.editor:true`, a connected Editor in Edit mode supplies CPU previews of static meshes in prefab, FBX and OBJ assets. The preview uses a fixed view and flat base colors. It reports dimensions in Unity units, triangle count and material names. Material assets use a base-color swatch. Textures, shader effects, skinning and LOD selection are outside this approximation. Models exceeding 60,000 vertices or triangles, missing meshes or unsupported geometry can be skipped. Before Unity 6 the mesh must be readable.
- Only the requested visible folder subtree is scanned. `index` reports scan gaps and `coverage` reports indexed, skipped, reused and rebuilt previews. Review `nextOffset` and pass it as `offset` to search the next 256 candidates in path order. Results are ranked within each page. Missing or duplicate GUIDs within the subtree are skipped. The server caches up to 1,024 previews in memory by project and GUID, checking source and metadata changes and the Editor's imported dependency hash. Pass `force:true` to refresh. Restarting clears the cache.

The reproducible test in `src/project-memory-visual.test.ts` creates 100 original PNGs from ten silhouettes and ten colors with opaque filenames. For 20 fixed target combinations it measures literal top-three retrieval, caption-assisted color search and independent shifted, recolored image probes. It reports cold and warm timings, cache reuse and a missing-object check. This controlled benchmark tests appearance retrieval and supplied labels. Results on textured production art may differ.

## Save a decision or a verified scenario

Use `decision`, `verified_scenario` or `note` as the record kind. List between one and 12 source files from `Assets`, `Packages` or `ProjectSettings`. A verified scenario's evidence describes the result of a run you already performed. Include a verification receipt or identifier in that description if you will need to find it again.

```json
{
  "action": "record",
  "kind": "verified_scenario",
  "title": "Actor respawns at the active checkpoint",
  "text": "The health reset and the spawn pose passed the development-player assertions.",
  "sources": ["Assets/Scripts/Actor.cs", "Assets/Scenes/Tutorial.unity", "ProjectSettings/ProjectVersion.txt"],
  "evidence": "Development-player respawn replay, checkpoint assertion passed on Unity 6000.6.4f1."
}
```

Records live in `.unity-mcp-memory/` at the project root and survive Editor and server restarts. The record ID includes the text, evidence and SHA-256 hashes of the listed files and their asset metadata. Repeating the same record against identical files reuses its ID. Changes in a recorded source create a new ID on the next `record` call, preserving the earlier record for comparison.

Search and context recheck the listed sources by content. A record is `current` when those hashes still match, `stale` when a source changed or disappeared, and `unknown` when verification hit a read limit or a file could not be read. A moved source remains `missing` at its original path. Include the relevant version file, package lock, settings or dependent assets in `sources` when those changes affect the recorded result.

## Find an embedded package and its users

Search by the name in the package manifest, even when the folder has a different name.

```json
{"action":"search","query":"com.example.navigation Route.cs"}
```

Each package result includes `embeddedPackage` with its declared `name`, `version` and project-relative `root`. Use the returned file path to find prefabs, scenes or other assets that reference the script by GUID.

```json
{"action":"impacted_by","target":"Packages/LocalNavigation/Runtime/Route.cs"}
```

To find assemblies that depend on the package, target its assembly definition or use [check planning](check-plan.md) with the script path. C# source text stays outside the search index. For saved records, add the package's `package.json` to `sources` if a version change should invalidate the record. New records also track changes to the metadata of individual package files.

## Index coverage

The index covers asset identities from `Assets` metadata, scripts and assembly files, GUID references in supported saved Unity YAML and UI Toolkit text, and named references between assembly definitions. Each query checks for new, moved and deleted files and reparses indexed contents whose file signatures changed. The fingerprint includes indexed paths, recognized references and the contents and metadata the scan hashed.

`index.embeddedPackageCount` counts direct child folders of `Packages` with a readable `package.json` containing a package name and version. Inside those folders the index covers the manifest, C# scripts, assembly definitions and references, supported serialized assets and UI Toolkit files. It skips unrelated files, hidden entries, names ending in `~`, build directories (`bin`, `obj`), `node_modules`, `Library` and `PackageCache`. It never follows package dependency URLs, links or external package paths. Registry, built-in and other unindexed references can remain unresolved.

`index.complete` and `index.issueCount` describe coverage within this scope. The issue sample identifies invalid manifests, unsupported serialization, missing metadata and read failures. Manifests have a 1 MiB limit and share the scan budget of 256 MiB, 100,000 directory entries and 30 seconds with `Assets`. Recognized references with no matching asset retain their GUIDs. Verify runtime dependencies and unsaved changes in the Editor.
