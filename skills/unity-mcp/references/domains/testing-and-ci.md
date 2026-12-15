# Testing and CI — Unity Test Framework (UTF)

## Tools

| Need | Call |
|---|---|
| Install | `manage_packages add {packageId:"com.unity.test-framework"}` (bundled in most templates) |
| Test assembly definitions | `manage_script create {path:"Tests/EditMode/Game.Tests.EditMode.asmdef", content}` (`.asmdef` is allowed) |
| List / run | `run_tests {action:"list", mode:"edit"}`; `run_tests {action:"run", mode:"edit"\|"play", filter:"Inventory"}` (structured results); `status`, `cancel` |
| Rerun individual failures from different fixtures | Pass their complete `fullName` strings in one `exactNames` array. |
| Leave tests out | `excludeNames` (full name of a test, fixture, parameterized test or namespace) and `excludeCategories`; the answer's `excluded` lists them |
| Keep the Editor silent | `run` with `muteAudio:true`; the result's `audio` block reports `applied`, `mutedDuringRun` and `restored` |
| Long suites | add `detach:true` → `unity_job wait`; `manage_editor set_auto_tick always` meanwhile |
| Visual assertions | `visual_baseline save/check`, `visual_compare` |
| Input-driven play tests | `simulate_input` + `wait_for` (see `input-system.md`) |

## Assembly layout

```
Assets/Game/Scripts/Game.Runtime.asmdef         (runtime code)
Assets/Game/Tests/EditMode/Game.Tests.EditMode.asmdef
    references: Game.Runtime, UnityEngine.TestRunner, UnityEditor.TestRunner
    includePlatforms: ["Editor"], overrideReferences: true,
    precompiledReferences: ["nunit.framework.dll"],
    defineConstraints: ["UNITY_INCLUDE_TESTS"]
Assets/Game/Tests/PlayMode/Game.Tests.PlayMode.asmdef
    same, but includePlatforms: [] (all)
```

Tests can only see code in an asmdef they reference — code in the default
`Assembly-CSharp` is NOT referenceable. Put runtime code in its own asmdef
first (see `scene-and-project-organization.md`).

## Writing tests that agents can trust

- EditMode: pure logic, ScriptableObject data, editor tooling, prefab
  validation (`PrefabUtility.LoadPrefabContents` → assert → unload), asset
  import rules (iterate `TextureImporter`s and assert settings).
- PlayMode: `[UnityTest] IEnumerator` with `yield return null` / `new
  WaitForSeconds`; load scenes with `SceneManager.LoadSceneAsync` and wait;
  create objects in code rather than depending on a hand-edited scene.
- Deterministic: fixed seeds, `Time.captureDeltaTime` / fixed timestep, no
  real-time waits for physics outcomes — wait on conditions with timeouts.
- Clean up: `[TearDown]` destroys spawned objects and deletes temp assets
  (`Assets/__Tests*`), `[UnitySetUp]`/`[UnityTearDown]` for async setup.
- `LogAssert.Expect(LogType.Error, …)` for expected errors; unexpected
  `Debug.LogError` fails the test by default — keep that on.
- Name tests `Method_State_Expected` so `filter` substrings select groups.
- Shared projects: give tests that write project assets, or call
  `AssetDatabase.Refresh()` (which also imports other people's pending
  changes), one NUnit `[Category]`. A run in a project others are editing
  can then leave them out with `excludeCategories`, or with
  `-testCategory "!<name>"` in batchmode.

## Agent loop

1. Edit code → script tool result `compilation.success` true (else no test
   result means anything).
2. `run_tests {action:"run", mode:"edit", filter:"<area>"}` → read failures
   (message + stack) → fix → re-run the same filter.
   Use `filter` and `filterType` or `exactNames`. The Test Framework bridge
   rejects unknown parameters such as `testNames` or `assemblyNames`.
3. Run the relevant EditMode and PlayMode suites. With the default policy,
   unsaved scenes or Prefab Mode edits block the run with `dirtyScenes`.
   Check the save policy before testing a shared project. Use `saveScenes:true`
   only when authorized to save and `discardSceneChanges:true` only when
   authorized to discard all changes, including untitled scenes.
4. Report counts (passed/failed/skipped) from the structured result, never
   from console text.

Without `filter` or `exactNames`, a run skips the package's own tests and
reports `skippedOwnTests` when applicable. Listing still includes them.
In a disposable project, use `filterType:"assembly"` and
`filter:"UnityMCP.Editor.Tests"` to run them explicitly.

### Rerun a particular set of cases

Copy the `fullName` values from the previous results, including the arguments
of parameterized cases. Names are case-sensitive. For example:

```json
{
  "action": "run",
  "mode": "edit",
  "exactNames": ["Game.Tests.Replay.Advances", "Game.Tests.Menu.ActivatesPlay"],
  "failuresOnly": false
}
```

This starts one run across the selected fixtures and assemblies. Every requested
name must match. If any entry is missing or excluded, `unmatchedNames` identifies
it before any tests start. If Unity could also select an unintended case with
the same name, the run returns `ambiguousNames`. An additional `filter` narrows the selection. Listing
includes explicit tests and a run requires `includeExplicit:true` to execute them.

### Leave tests out

`excludeNames` drops tests by case-sensitive full name: a test's `fullName`, or
the full name of a fixture, a parameterized test (without its arguments) or a
namespace above it. `excludeCategories` drops tests whose categories include one
of the given names, compared exactly but ignoring case; a fixture's categories
count for its tests. Both apply in `list` and `run`, after `filter`,
`includeExplicit` and `exactNames` have selected the tests. For example:

```json
{
  "action": "run",
  "mode": "edit",
  "filter": "Game.Tests.Saves",
  "excludeNames": ["Game.Tests.Saves.SlotTests.WritesSlot"],
  "excludeCategories": ["Slow"]
}
```

The Unity MCP package's own EditMode suite uses the `WritesProjectAssets`
category in two fixtures only: `UnityMCP.Tests.SourceFreshnessTests` and
`UnityMCP.Tests.ReloadResumeTests`. To run one of them in a project other
people are editing, pass its full name as `filter` together with
`"excludeCategories": ["WritesProjectAssets"]`. One `ReloadResumeTests` test
still clears the Console. The rest of the suite creates and deletes assets and
scenes without that category, so run the full suite only in a disposable
project.

The answer's `excluded` block counts the tests left out and names up to 100.
An entry that matches no test of the mode refuses the call before any test
starts (`unmatchedExcludeNames`, `unmatchedExcludeCategories`). A run also
refuses a kept test whose full name is also that of a left-out test, or of a
suite above one, in the same assembly (`ambiguousNames`): Unity would run the
left-out test too. An older Unity
package ignores both parameters and only adds `argWarnings`, so preview the
selection with `list` first and check that the answer carries `excluded`.

### Muted runs

`muteAudio:true` mutes the Editor's audio output for the run and restores the
previous setting afterwards. The result's `audio` block reports `previous` (the
master mute when the run started), `applied` (the run switched it on), and,
once the run ends, `after`, `restored` and `mutedDuringRun`. The package lifts
its mute for every domain reload, which entering Play mode causes, and applies
it again at the next test. A play-mode run therefore reports
`mutedDuringRun:false` with `releasedForReloads`.

## Visual regression in tests or CI

- Baselines: `visual_baseline save {name, camera, width, height}` from a
  fixed camera with `lockPose`, pipeline/quality identical to CI. `check`
  writes `.actual.png`/`.diff.png` on failure and warns on pipeline/quality
  drift.
- Tolerances: `maxMismatchPercent` / `minSsim` > 0 — GPU and driver
  differences make exact pixel equality flaky; `ignoreRegions` for clocks,
  FPS counters, particles.

## Headless CI

```
Unity -batchmode -projectPath <p> -runTests -testPlatform EditMode \
      -testResults <p>/results-edit.xml -logFile <p>/edit.log
Unity -batchmode -projectPath <p> -runTests -testPlatform PlayMode \
      -testResults <p>/results-play.xml -logFile <p>/play.log
```

- Omit `-quit` with `-runTests`. Add `-nographics` only when nothing renders
  (visual tests and many PlayMode tests need a GPU device).
- Results are NUnit XML; exit code non-zero on failures. Parse counts from
  the XML (`<test-run total= passed= failed=>`).
- Cache `Library/` between CI runs; a cold import dominates run time.
- Licensing on CI runners: activate with the runner's serial/license file
  (`unity_cli` / Unity Hub CLI); never commit license files.
- `unity_editor_log` (or the `-logFile`) explains crashes and compile
  errors when no result XML appears.

## Pitfalls

- Tests "pass" against old code: compile failed and the previous assembly
  was used — always gate on `compilation.success` / `compilationFailed`.
- PlayMode tests in the editor touch the open scene state — commit/save
  first.
- Static state leaks between tests (singletons, `DontDestroyOnLoad`) — reset
  in TearDown; Enter Play Mode Options with domain reload off amplify this.
- Test assemblies included in player builds bloat them: the
  `UNITY_INCLUDE_TESTS` define constraint prevents it.
