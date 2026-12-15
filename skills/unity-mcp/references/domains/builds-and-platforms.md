# Builds and platforms — Unity 6

Unity 6 adds **Build Profiles** (per-platform profiles with their own scene
list, defines and settings overrides) on top of the classic Build Settings.
`manage_build` drives the active platform/scene list and builds the player.

## Tools

| Need | Call |
|---|---|
| Current target, installed modules, scenes | `manage_build {action:"get_settings"}`, `get_scenes` |
| Scene list | `manage_build {action:"set_scenes", scenes:["Assets/Scenes/Boot.unity", …], dryRun:true}` then without dryRun |
| Switch platform (reimports!) | `manage_build {action:"switch_platform", platform:"Android", confirm:true}` → `switch_status` |
| Build | `manage_build {action:"build", platform, outputPath:"Builds/<Target>/…", options:["Development","DetailedBuildReport"], detach:true}` → `unity_job wait` / `build_status` (compact summary: `result`, `succeeded`, size, duration, error/warning counts with the first 10, per-bundle sizes; `detail:"full"` for every step, the largest files and the largest packed entries per bundle). Omitting `options` means DetailedBuildReport only; any list REPLACES that default — add `DetailedBuildReport` yourself to keep `packedAssets` and the uncapped report |
| Dedicated Server build | Same call with `subtarget:"server"` (StandaloneWindows/Windows64/Linux64/OSX only). Without `subtarget` a standalone build is ALWAYS a player — the editor's `standaloneBuildSubtarget` / active Build Profile is never inherited, and the editor setting is left as it was after either build. `get_settings` → `standaloneBuildSubtarget`, `installedStandaloneSubtargets` (e.g. `{StandaloneWindows64:["player"], StandaloneLinux64:["server"]}`) |
| Is asset X in the build? | `manage_build {action:"build_report", assetPath:"Hero" \| "Assets/Art/*.png", bundle?, assetType?, groupBy:"asset"?, offset, limit}` — queries every packed entry of the last DetailedBuildReport build (`exportPath` copies the whole JSON). The `packedAssets` list in build_status is capped per bundle (`contentsTruncated`, `omittedContents`): absence there proves nothing |
| Player settings | `manage_build get_player_settings`; write via `manage_project_settings set {category:"player", properties:{…}}` |
| Quality levels per platform | `manage_project_settings get/set {category:"quality"}` |
| Editor installs / modules | `unity_list_editors`, `unity_cli` (wraps the official Unity CLI — the `unity` command, not the Hub or the editor; e.g. `args:["install","<version>","-m","android","--accept-eula","--yes"]`; needs the CLI installed or `UNITY_CLI_PATH`) |
| Talk to the running dev build | `unity_list_players`, `unity_player_command {pid \| playerId}` (`player_info`, `player_logs`, `player_ui_query` / `player_ui_click` / `player_ui_scroll` / `player_ui_key` / `player_ui_pointer`, `player_input`, `player_input_actions`, `player_capture`, `player_capture_burst` — see playtesting.md) |

## Pre-build checklist

1. `manage_scene save` (a dirty scene opens a modal during build —
   `manage_dialog` if it happens).
2. Compile clean: `manage_editor is_compiling` → `compilationFailed:false`;
   editor-only code inside `#if UNITY_EDITOR` or Editor asmdefs (the #1 build
   break: `using UnityEditor` in runtime scripts).
3. Scene list: first scene = boot scene; every scene loaded by name is in
   the list (or loaded via Addressables).
4. Player settings: company/product name, bundle id
   (`applicationIdentifier`), version + build number, icons, splash,
   scripting backend (IL2CPP for release), API compatibility (.NET Standard
   2.1), managed stripping level, color space Linear.
5. `manage_editor set_auto_tick always` for the build; `auto` afterwards.

## Verify

- `build_status`: `succeeded: true` (`result: Succeeded`), total size,
  warnings; read errors from it rather than scraping the console. A build
  Unity rejects before it starts (it returns no BuildReport) reads
  `result: Failed`, `failureKind: "noReport"` with the console errors it
  logged; a synchronous build that does not succeed answers with an error.
- The dryRun preview shows the canonical `options`, `optionsMask`,
  `development` and the build's `scriptingBackend` (a Player setting, not
  a build option; a `subtarget:'server'` build reads the Dedicated Server's
  own setting, `NamedBuildTarget.Server`, which can differ from the player's).
- Standalone builds report `subtarget` (`player`|`server`) and
  `subtargetSource` (`explicit`|`default`) in the answer, the queued/building
  record, `build_status` and a detached job's result; `reportedSubtarget` is
  what Unity's BuildReport says it built (`subtargetMismatch` if it differs).
  When the editor's own setting (or active Build Profile) differs,
  `editorSubtarget` + `subtargetNote` say it was not used;
  `editorSubtargetRestored` means BuildPlayer had switched it and it was put
  back.
- Size regressions: compare the report's size against the previous build;
  big jumps = uncompressed textures/audio or duplicated assets.
- Development build + `unity_list_players` → `player_command player_info`
  (platform, version) and `player_logs` (exceptions at startup).
- Smoke-test: boot scene loads, no errors in `player_logs` for the first
  minute.

## IL2CPP and stripping

- IL2CPP needs the platform's native toolchain (VS C++ workload on Windows,
  Xcode for iOS, NDK via the Android module).
- Code stripping removes reflection-only types: preserve with `[Preserve]`
  or a `link.xml` (`Assets/link.xml`); symptoms are `MissingMethodException`
  or JSON deserializers losing fields only in builds.
- Generic virtual methods / `MakeGenericType` at runtime may fail AOT;
  serializer libraries need AOT hints.

## Platform notes

- **Android:** IL2CPP + ARM64 required for Play Store; target API level per
  store policy; keystore from the user (never invent/commit one);
  texture compression ASTC; *Optimized Frame Pacing*; check permissions in
  the manifest the build generates.
- **iOS:** build produces an Xcode project; signing happens in Xcode/team
  id; Metal only; set camera/mic usage descriptions or it is rejected.
- **Web (WebGL/Web):** no threads by default, no sync file IO, no raw
  sockets (use WebSockets/UnityWebRequest), memory limited; enable
  compression (Brotli for production, needs correct server headers or the
  *Decompression Fallback*), strip aggressively, disable exceptions in
  release, small initial download (Addressables for the rest), audio starts
  only after a user gesture.
- **Desktop:** check fullscreen mode, resolution dialog, `runInBackground`,
  and Steam/console SDKs as packages.
- **Consoles:** platform SDK packages under NDA; treat as user-provided.

## Pitfalls

- `switch_platform` reimports every asset for the new target — minutes to
  hours on big projects; confirm with the user first (it requires
  `confirm:true` for a reason).
- Unity refuses to build into the project's `Assets`, `Library`,
  `ProjectSettings`, `Packages` or `UserSettings` folders (any path that
  contains `<root>/Library`, so `<root>/LibraryBuilds` too), the project
  root itself or the Desktop folder itself; `manage_build` answers
  INVALID_ARGS (`reservedDirectory`, with a `suggestedOutputPath`) before
  queueing. Use `Builds/<Target>/…`; `Temp/` works for throwaway builds.
- A target or subtarget whose module is not installed is refused before
  any build step or `IPreprocessBuildWithReport` runs (Unity's own check
  comes after the preprocessors, minutes into a big project):
  `BUILD_TARGET_UNSUPPORTED` / `BUILD_SUBTARGET_UNSUPPORTED`,
  `rejectedBeforeBuild:true`, `missingModule` (e.g. "Windows Dedicated
  Server Build Support", `moduleId` "windows-server") and
  `installedSubtargets`; dryRun and `async`/`detach` calls answer the same.
  Add the module (Unity Hub / `unity_cli`) or pick an installed subtarget —
  never retry unchanged.
- `Il2CPP`, `CompressTextures`, `StripDebugSymbols`,
  `ForceOptimizeScriptCompilation` and `ShaderLivelinkSupport` are obsolete
  BuildOptions that do nothing and are rejected; set the scripting backend
  in Player settings.
- Platform-specific code: `#if UNITY_ANDROID`, `UNITY_IOS`, `UNITY_WEBGL`.
  `run_command` compiles with the ACTIVE build target's script defines
  (`EditorUserBuildSettings.activeScriptCompilationDefines`), so only the
  current platform's branch is live; `defines:["UNITY_ANDROID"]` affects the
  snippet only — project assemblies change only after `switch_platform`.
- `Development` builds include the PlayerBridge and profiler hooks and are
  slower; never benchmark release behaviour on them only.
