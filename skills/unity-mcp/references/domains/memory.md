# Memory: GC, assets, leaks — Unity 6

Two different problems: **managed allocations** (GC spikes, `GC.Alloc` per
frame) and **native/asset memory** (textures, meshes, audio, render targets
— what gets you killed on mobile/web).

## Tools

| Need | Call |
|---|---|
| Totals now (managed heap, native, graphics) | `manage_profiler {action:"memory_summary"}` |
| Biggest assets by type | `manage_profiler {action:"asset_memory"}` |
| GC state / collections | `manage_profiler {action:"gc_info"}` |
| Per-frame allocations and who makes them | `manage_profiler start {wait:true, maxFrames:300}` → `analyze_profiler {action:"gc"}`; `top_markers {sort:"gcAlloc"}` |
| Full snapshot | `manage_profiler {action:"memory_snapshot"}` → `.snap` in `MemoryCaptures/`; `list_snapshots` |
| Read a snapshot (needs `com.unity.memoryprofiler`) | `analyze_memory {action:"summary"}` (categories, resident, managed heap, top types); `top_objects {kind:"native"\|"managed", type, name}`; `by_type` |
| What grew between two snapshots | `analyze_memory {action:"compare", a, b}` (defaults: the two newest; same-session snapshots also list new / removed / resized objects with live handles) |
| Who keeps an object alive | `analyze_memory {action:"references", object:"native:N"}` (the `ref` of a `top_objects` / `compare` row, or a live handle) → follow the referrers until `roots` names the static field / GC handle |
| Loaded objects right now, no package | `analyze_memory {action:"live_memory", category:"runtime"}` (assets / scene / runtime leak candidates / editor) |
| Texture settings | `manage_texture {action:"get_info"\|"set_import_settings", assetPath, maxSize, compression, readable:false}` |
| What references an asset | `manage_asset {action:"get_dependencies", path}`; `find_scene_objects {query:"ref:Assets/…"}` |

## Managed (GC) checklist

- Target: 0 B GC.Alloc per frame in steady gameplay. Unity uses incremental
  GC by default, but spikes still come from large allocations.
- Usual culprits in `analyze_profiler gc` callers: string concatenation /
  formatting in Update (cache, `StringBuilder`, TMP `SetText`), LINQ and
  lambdas capturing locals, `foreach` over non-List interfaces, boxing
  (enum as Dictionary key without comparer, `object` params),
  `GetComponents` without a list overload, `Physics.RaycastAll` (use
  `RaycastNonAlloc`), `Camera.main` (cached in Unity 6 but still a lookup),
  coroutine `new WaitForSeconds` every loop (cache it), `Instantiate`/`Destroy`
  churn (pool: `UnityEngine.Pool.ObjectPool<T>`).
- Verify: same capture window before/after; `gc` total and per-frame bytes
  must drop; no new spikes in `spikes`.

## Asset memory checklist

- Textures dominate. Per texture: Max Size fits the on-screen size, platform
  compression (ASTC mobile, BC7/DXT desktop), mip maps on for 3D and off for
  UI/sprites, *Read/Write* OFF unless code reads pixels (doubles memory).
  `manage_texture get_info` shows size/format; batch fix with a
  `run_command` over `TextureImporter`s (or presets).
- Meshes: *Read/Write* off unless needed at runtime; mesh compression;
  strip unused vertex channels.
- Audio: long clips not *Decompress On Load* (see `audio.md`).
- Render targets: render scale, MSAA, HDR, shadow map size, depth/opaque
  textures all cost VRAM per camera.
- Fonts: dynamic TMP font atlases grow; set a sensible atlas size.

## Leak hunting

0. Snapshot analysis needs `com.unity.memoryprofiler` (Unity 6.x may already
   include it — check `manage_packages {action:"list"}`; otherwise
   `manage_packages {action:"add", packageId:"com.unity.memoryprofiler"}`).
   `live_memory` works without it.
1. Snapshot A at a stable point (`manage_profiler memory_snapshot`, e.g. in
   the main menu), do the suspect round-trip (load level → back to menu) 2–3
   times, snapshot B. Take both in the same editor session so the compare can
   hand back live object handles.
2. `analyze_memory {action:"compare"}` (a = previous, b = latest): read the
   per-category and per-type deltas, then the NEW objects that survived the
   round-trip.
3. For each suspicious object: `analyze_memory {action:"references",
   object:"native:N"}` and repeat on each referrer until `roots` names what
   holds it (a static field, a GC handle). That root is the bug.
4. Quick check without the package: `analyze_memory {action:"live_memory",
   category:"runtime"}` before and after the round-trip — runtime-created
   objects that keep accumulating are leak candidates.
5. Usual leaks: static lists/events holding destroyed objects (unsubscribe in
   `OnDestroy`/`OnDisable`), `Resources.Load` without `UnloadUnusedAssets`,
   Addressables handles never `Release`d, `new Material` / `renderer.material`
   copies never destroyed, `RenderTexture`s not `Release()`d, `Texture2D`
   created at runtime not destroyed.
6. "Leaked Managed Shell" objects = C# references to destroyed
   UnityEngine.Objects (the native object is gone, the managed wrapper is
   still referenced).

## Pitfalls

- Editor memory ≠ player memory: the editor keeps extra copies (asset
  previews, inspectors, readable textures). Confirm in a development build.
- `renderer.material` (getter) instantiates a material copy per call site;
  use `sharedMaterial` or `MaterialPropertyBlock` for per-object tweaks.
- `Resources.UnloadUnusedAssets` is slow and spikes; call it at load
  transitions, never in gameplay.
- Snapshots are large (hundreds of MB): keep them out of `Assets/` and out
  of version control.
