# Assets, import pipeline and Addressables — Unity 6

## Asset basics the tools assume

- Every asset has a `.meta` (GUID + importer settings). Move/rename ONLY via
  `manage_asset move` (or the editor) — moving files on disk without the
  `.meta` breaks every reference. Never hand-edit or regenerate GUIDs.
- Import settings live in the `.meta`; change them through the importer
  (`manage_texture set_import_settings`, `run_command` on
  `AssetImporter.GetAtPath(path)` → `SaveAndReimport()`), not by text-editing.
- Presets (`.preset`) + Preset Manager default rules keep folders consistent
  (e.g. every texture in `Art/UI/` → Sprite, no mips).

## Tools

| Need | Call |
|---|---|
| Find assets | `find_project_assets {query, type, labels}`, `manage_asset find` |
| Info / dependencies | `manage_asset {action:"get_info"\|"get_dependencies", path}` |
| Which imported assets refer directly to a target | `find_asset_references {path:"Assets/Art/Ice.mat", scope:"Assets/Courses"}` |
| Verify a moved asset against known owners | `verify_asset_dependencies {path, owners:[template, panelA, panelB]}` checks Unity's imported graph, including transitive edges by default. If an edited UXML owner's edge is missing, import the shared template first and its owners afterward with `manage_asset import` in a separate Editor update, then repeat the same check. |
| Move / copy / delete | `manage_asset move {path, destination, dryRun:true}` → real; `delete {confirm:true}` (not undoable) |
| (Re)import a file written on disk | `manage_asset {action:"import", path}` → `guid`, `mainType` (a missing path is `OBJECT_NOT_FOUND` + `didYouMean`; a folder needs `recursive:true` to reimport its contents; a `.cs` adds `script {assembly, inCompilation}` and is re-registered at once when Unity leaves it out of its compile list: `script.repair`); many files → `manage_editor {action:"refresh_assets"}` |
| Who uses this asset in scenes | `find_scene_objects {query:"ref:Assets/…"}` |
| Addressables setup, groups, entries, labels, build | `manage_addressables`: `status`, `init`, `list_groups`, `create_group {group}`, `remove_group {group, confirm:true}`, `mark {assets, group, address\|addressFromName, labels}` (re-marking moves an entry to `group`), `unmark`, `set_address {asset, address}`, `add_label`/`remove_label {assets, labels}`, `find {address, label, group, query}`, `analyze {rules?}`, `build` / `build_status` |
| Package install | `manage_packages add {packageId:"com.unity.addressables"}` |
| Find assets in the whole Asset Store; owned packs / any `.unitypackage` | `manage_asset_store` — see below |

Use `find_asset_references` before changing a shared asset. It returns paths of
imported assets such as scenes or prefabs. Use `scope` to select a folder,
and `maxCandidates`, `maxResults` and `timeoutMs` to bound the scan. Read
`complete` and `stopReason` together with the results. A partial search can
miss additional referrers. Runtime lookups by string are outside the imported
dependency graph.

After deletion, use `AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)`
to check Unity's current registration. `manage_asset get_info` reports
`existsInAssetDatabase` and the current `guid`. A recently removed path may
also return `recentlyDeletedGuid` with its missing-asset error.

For a multi-file source edit on Windows, stage replacement bytes beside each
destination and record the original and intended hashes before the first write.
Use same-volume `File.Replace` for an existing file, leaving its `.meta` in place.
If a mapped file or a sharing violation interrupts the operation, compare each
destination with both hashes. Restore only known after-images, preserve files
already at their original hash, and report any third state for inspection.
For rollback, copy the journalled original to a fresh sibling, verify its
hash, then replace the destination with that copy. A Windows reader can
still map the displaced backup after the first replacement. Give both
replacements explicit, owned backup paths and retain them until verification.
Verify the restored bytes and metadata before resuming asset moves.

## Asset Store packages

`manage_asset_store` works on the `.unitypackage` files the editor downloads
for "My Assets", in its cache (`<root>/Asset Store-5.x/<Publisher>/<Category>/`;
the root follows Preferences > Package Manager or `ASSETSTORE_CACHE_PATH`).

| Need | Call |
|---|---|
| Sign-in, cache location, which internals this editor exposes | `status` |
| What is already downloaded (offline) | `list_cached {query:"particle"}` → `productId`, version, size, path |
| What is inside, and what would collide (no import) | `inspect {productId \| packagePath, conflictsOnly?, onlyPaths?}` |
| Import | `import {productId, dryRun:true}` → `import {productId, confirm:true}` |
| Find assets in the whole store | `search_store {query, category?:"vfx/particles", freeOnly?, maxPriceUsd?, sort?:"rating"\|"price"\|"newest"}` → `priceUsd`, `free`, `owned` (signed in), `cached`, `rating`, `minUnityVersion`/`compatible`, `url`, `getIt` |
| Search the owned library / one product | `search_owned {query}`; `details {productId}` (version, per-Unity-version size, `owned`, `cached`, `updateAvailable` by Unity's version id, `store`: price / free / rating) |
| Fetch a pack into the cache | `download {productId, dryRun:true}` (size) → `{confirm:true}` → poll `manage_asset_store {action:"download_status", productId}`; stop: `download_cancel` |

Getting a store find into the project: **owned** → `download` / `import`. **Free
but not owned** → it has to be added to the account first: give the user its
`url` and ask them to click "Add to My Assets" (that accepts the asset's
license), then `download {productId, confirm:true}`. **Paid** → show the user;
never buy. Present a shortlist (name, price, rating, compatible) before
downloading anything.

Entry statuses: `new`; `update` (same GUID, same path — replaced in place);
`moved` (the GUID lives elsewhere — Unity updates THAT asset at
`existingPath`); `pathTaken` (another asset owns the path — `overwrite`
REPLACES it: its GUID disappears and references to it break); `folderExists`.
Colliding imports refuse until `conflictPolicy` is chosen: `"skip"` imports
only the rest, `"overwrite"` (+ `confirm:true`) is Unity's own behaviour. The
result reports `outcome` (`completed` / `not_started` / `failed` / `timeout`),
`importedAssets` of `expectedAssets`, `skippedConflicts`, `overwritten`,
`landedElsewhere`, `pathTakenOutcome`, `missing`, `errors`. An import whose
scripts reloaded the domain before it answered comes back with
`resumedAfterDomainReload:true` and `countsSource:"preflight-plan"` (the
skip/overwrite decision made before the import). `countsSource:"presence-only"`
means that plan was not recorded: the decision counts are `null` and listed in
`countsUnavailable` (never read them as 0), and `presentAssets` counts what
exists now. Do not re-import because a resumed result differs from the dry run.

Pitfalls:

- Unity 6.6+ checks package signatures. An unsigned package (all older Asset
  Store downloads, every locally exported one, every `onlyPaths`/`skip`
  subset) needs the user's OK: inspect shows `trustPrompt`, so **ask the user**
  whether to import it anyway, then import with `confirm:true`. The tool then
  accepts Unity's signature prompt for that package on their behalf (the
  result carries `trust.acceptedForUser:true`); signature validation itself
  stays on. Without `confirm:true` nothing is imported. This works for any
  local `.unitypackage` (`import {packagePath, onlyPaths?}`), and its result
  says what was really imported (`outcome`, `importedAssets`, `missing`).
  Never call `AssetDatabase.ImportPackage` from `run_command` on 6.6+: an
  unsigned package opens Unity's modal "Missing signature" window, which
  blocks the editor until the user answers it and returns no outcome. If that
  window is up (`get_status` → `blocked_by_dialog`, `securityPrompt:true`),
  the decision is the user's: tell them, never try to answer it.
- `onlyPaths` copies the chosen entries (plus their parent folders) into a
  filtered package — dependencies are not followed; pick whole folders
  (`inspect` → `summary.roots`).
- Packages with scripts compile and reload the domain after the import
  (`scriptsImported`); "Complete project" packs may carry `ProjectSettings/`
  entries — anything outside the authoring root is refused
  (`PATH_OUTSIDE_ROOT`), so import `onlyPaths:["Assets/<Pack>"]`.
- The account actions reuse the editor's sign-in. `NOT_SIGNED_IN` (or
  `status` with `userAction:"sign_in"`) means: **ask the user to sign in** —
  pass on `askUser` — and wait until they say they have; never ask for or type
  their password. Then check `status` (`isUserLoggedIn:true`) and retry. This
  tool never takes credentials. If this editor's Package Manager internals differ, they answer
  `NOT_SUPPORTED` while the offline actions keep working.

## When to use what

| Mechanism | Use for | Avoid because |
|---|---|---|
| Direct references (scene/prefab fields) | content always needed with that scene | everything referenced loads with it |
| `Resources/` | tiny bootstrap configs | all of it ships and is indexed at startup; no unloading control |
| Addressables | anything optional, large, per-level, DLC/remote, localized | needs a content build step and handle releasing |
| AssetBundles (raw) | legacy pipelines | Addressables wraps them better |

## Addressables recipe

1. Install, then initialise settings (`manage_addressables init` → creates
   `Assets/AddressableAssetsData`; idempotent).
2. Groups by load lifetime, not by type: `Core` (always), `Level01`,
   `Level02`, `Cosmetics` (remote). Bundle mode *Pack Separately* for
   independently loaded items, *Pack Together* for things loaded together.
3. Mark entries with stable addresses (`"Enemies/Goblin"`) and labels
   (`"preload"`, `"level01"`).
4. Code: `Addressables.LoadAssetAsync<T>(key)` / `InstantiateAsync`; keep the
   handle and `Release` it (or `ReleaseInstance`) when done; reference via
   `AssetReference` fields instead of string keys where possible.
5. Build content (`manage_addressables build`, or `{async:true}` +
   `build_status`) BEFORE the player build —
   or enable *Build Addressables on Player Build* in the settings.
6. Play Mode Script: *Use Asset Database* for fast iteration, *Use Existing
   Build* to test real bundles (catches missing builds and duplicates).

## Verify

- `manage_addressables list_groups` / `find {group|label|address}`:
  entries, groups, labels as intended.
- Analyze duplicates: an asset referenced by two groups without being
  addressable itself is copied into both bundles — make it addressable in a
  shared group. Run `manage_addressables analyze` (all AnalyzeSystem rules,
  results by severity; `rules:["Duplicate"]` to narrow; save scenes first or
  pass `saveScenes:true`) or read the build layout report.
- Play mode with *Use Existing Build*: load/release each key in a
  `run_command` or PlayMode test; check `manage_profiler memory_summary`
  returns to baseline after release.
- Console: "InvalidKeyException" = wrong address/label or content not built.

## Pitfalls

- Directly referencing an addressable asset from a scene ALSO includes it in
  the scene's build data → duplicate. Reference it via `AssetReference`.
- Forgetting `Release` = memory leak; releasing twice = exception; releasing
  an `InstantiateAsync` instance with `Destroy` leaks the ref count.
- Content updates for shipped builds need the `addressables_content_state.bin`
  from the original build — keep it in version control per release.
- Changing a group's bundle naming or compression changes every bundle hash;
  remote users redownload everything.
- `Resources.Load` paths are relative to any `Resources` folder and omit the
  extension; misspellings return null silently.
- Large asset moves: `dryRun:true` first, then check
  `manage_asset get_dependencies` on a few dependents; console after
  `refresh_assets`.
