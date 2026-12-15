# Choose checks for a change

Call `unity_project_memory` with `action: "plan_checks"` on a selected project, even with the Editor closed. Give it changed paths and any tests whose coverage you know. It refreshes the saved asset index and joins changes to tests and verified scenarios through incoming GUID and assembly references. The planner is read-only. You decide which calls to run.

## Find affected tests from a Unity test list

Save the unfiltered payload from `unity_run_tests` with `{"action":"list","mode":"edit"}` or the corresponding PlayMode call. Pass that object as `testList` to `unity_project_memory`. A minimal example follows.

```json
{
  "action": "plan_checks",
  "sources": ["Assets/Navigation/Route.cs"],
  "testList": {
    "mode": "edit", "count": 1,
    "tests": [{"fullName":"Routes.FindPath","assembly":"Navigation.Tests","isExplicit":false}]
  }
}
```

For each changed script, the planner looks up the closest parent folder with an assembly definition or reference. It follows named and GUID references across `Assets` and [embedded packages](project-memory.md#find-an-embedded-package-and-its-users). A script in `Navigation` therefore selects every eligible leaf in `Navigation.Tests` if that assembly references `Navigation`. For an embedded script, use the actual path on disk, such as `Packages/LocalNavigation/Runtime/Route.cs`. The `affectedAssemblies` summary works even without a test list. It shows the 256 nearest matches and `affectedAssemblyCount` gives the total found.

The list accepts up to 4,096 leaves in one mode. Every selectable name must be unique, even across assemblies. Names repeated only among excluded leaves are safe to ignore. `discovery` reports unresolved test assemblies and counts explicit tests and package self-tests left out of suggestions. If you also supply `checks`, the planner combines matching IDs and uses the list to verify names for that mode. Make separate plans for different modes.

Assembly links indicate possible impact. They cannot establish actual code coverage. Code and package changes always recommend a full run. Default assemblies, external or cached packages, missing or ambiguous definitions and conditional compilation can leave gaps. Refresh the list after compilation, especially after renames or test additions.

## Measure coverage on changed lines

Pass the OpenCover XML files from a Unity Code Coverage session in `coverage.report`. Unity can write a zero-visit baseline followed by results for individual tests. Include the baseline and relevant results from one source revision and one test mode per request. A mix of `EditMode` and `PlayMode` report directories, or a directory that contradicts `coverage.mode`, yields `COVERAGE_MODE_CONFLICT` alongside the ordinary plan. Directory names can reveal a contradiction. Establish the mode and revision from the run that produced the reports. To collect test method references, enable **Test Runner References** or use `generateTestReferences` in the coverage options. [Unity Code Coverage batchmode options](https://docs.unity.cn/Packages/com.unity.testtools.codecoverage%401.3/manual/CoverageBatchmode.html)

```json
{
  "action": "plan_checks",
  "sources": ["Assets/Example/Fare.cs"],
  "coverage": {
    "report": [
      "CodeCoverage/Example-opencov/EditMode/TestCoverageResults_0000.xml",
      "CodeCoverage/Example-opencov/EditMode/TestCoverageResults_0001.xml"
    ],
    "files": [{"path":"Assets/Example/Fare.cs","lines":[[5,7]]}]
  }
}
```

`lines` gives inclusive, one-based ranges in the instrumented source. To inspect an entire changed file, omit its ranges. For example, a test that visits lines 5 and 7 while leaving executable line 6 unvisited gives `visitedRanges: [[5,5],[7,7]]`, `uncoveredRanges: [[6,6]]` and two visited lines out of three. Each line counts once across the supplied reports. A line with overlapping sequence points counts as visited when any point on that line was visited. Branch coverage and assertion outcomes are separate measurements.

Read `measuredCoverage.files[].status` alongside the counts. A missing file or a range with no reported sequence points has a null percentage. Coverage is relative to the supplied instrumented points. A result for one test can omit entire methods, filters can exclude assemblies, and omitted test results can leave observed lines at zero visits.

`trackedTests` lists the test method signatures with positive attributed visits in the requested ranges. Coverage matches the exact changed path. A change to `Fare.cs.meta` still participates in the asset graph, while measured visits to `Fare.cs` require that script in `sources`. OpenCover lacks source content hashes. To compare measured lines with today's source, supply each file's `sha256` computed from the exact source bytes **at coverage capture time**. Only files with a capture hash and sequence points in the requested range are hashed. The result labels the source `matchesCaptureHash`, `stale`, `unverified` or `sourceUnavailable`. A historical line number refers to the source used for the run.

For runnable suggestions, also supply `coverage.mode` and an independent `testList` in the same mode. With a matching source hash, the planner can add a `trackedSequencePoint` reason to an eligible test. It matches exact leaf names or parameterless method signatures. Parameterized method signatures can represent several NUnit cases and remain available for inspection. Assembly, GUID and scenario impacts continue to contribute their own reasons.

Use ordinary project-relative XML paths. A report's absolute source paths must identify this checkout, or the producer can store project-relative source paths. Each request accepts 32 UTF-8 reports up to 16 MiB each and 32 MiB combined. XML elements, nesting and expanded sequence-point lines have processing limits. A failed report returns `measuredCoverage.available: false` and preserves the ordinary plan. Each file displays up to 24 visited ranges, 24 uncovered ranges and 24 test signatures, with omitted counts for each.

## Build a plan with known coverage

For a Git project, the [offline change checker](check-changes.md) can supply the paths from a commit range and compare your plan with Unity test results.

Suppose a material is referenced by a bridge prefab, which is used by a ferry scene. These names are illustrative. Obtain case-sensitive test IDs from `unity_run_tests` with `action: "list"` and the matching mode.

```json
{
  "action": "plan_checks",
  "sources": ["Assets/Bridge.mat"],
  "checks": [
    {"id":"Art.MaterialTests.Surface", "kind":"edit", "sources":["Assets/Bridge.mat"], "durationMs":10},
    {"id":"Island.BridgeTests.Cross", "kind":"play", "sources":["Assets/Dock.prefab"]},
    {"id":"harbor-win", "kind":"journey", "sources":["Assets/Ferry.unity"]},
    {"id":"front-page", "kind":"visual", "sources":["Assets/Title.unity"]}
  ]
}
```

The example ranks the material test first, then the crossing, then the journey. `reasons` shows the changed path, matched source, distance and immediate dependency for indirect hits. The closest match wins for each change. Estimated duration breaks ties before ID. Changes to `.meta` count against the owning asset.

* Review `calls` for exact EditMode and PlayMode test names. Check the Editor project and scene state before running them. Inspect unmatched names, skipped tests and the final PlayMode status.
* Journey and visual IDs refer to your own [scenarios](gameplay-scenarios.md) and [baselines](visual-journeys.md). Use your normal player bindings and reset profile. The planner never infers a player or executes a string from a coverage record.
* `scenarios` also lists relevant [verified project memories](project-memory.md) with current source status. Inspect the record by ID for evidence. A historical pass needs a fresh run after changes.

## Compare against a full run

Pass the completed `unity_run_tests` payload as `testRun`, with `failuresOnly: false` on the run or final status call. Use an unfiltered run in the same mode. The planner checks counts and rejects filters, stale-source warnings and duplicate leaf names. If mode, completion status or summary is missing it recommends a full run. A list supplies an independent inventory for detecting missing or unexpected results.

Use `ensureFresh: true` when starting the run. The updated Editor package carries `staleSources` through queued runs and PlayMode reloads. With older packages, also check the initial response. Discard the results if either response reports stale sources, then refresh and rerun.

`comparison.omitted` lists reported IDs outside the proposed selection. `missedFailureFraction` divides missed failures by all reported failures. It is null if no failure was observed. Incomplete runs can bias that fraction.

For other test systems, use `fullResults` instead of `testRun`. Supply independent outcomes for all the checks, including tests outside the map. IDs must be unique across modes.

```json
{
  "fullResults": [
    {"id":"Art.MaterialTests.Surface","status":"Passed"},
    {"id":"Island.BridgeTests.Cross","status":"Passed"},
    {"id":"harbor-win","status":"Passed"},
    {"id":"front-page","status":"Failed"}
  ]
}
```

Here `comparison.missedFailures` contains `front-page`. Investigate that unrecorded dependency. The response distinguishes omitted IDs, skipped or inconclusive outcomes and failures. The caller supplies results and coverage. The planner cannot authenticate them or detect missing tests outside that map.

## Coverage limits

Set `dynamicReferences: true` for runtime loads and other dependencies outside the saved graph. These, code and configuration changes, an incomplete index, missing coverage, stale matched memories, unresolved targets and limited traversal all recommend a full run. `prioritizedFirst` recommends an order for feedback. Always run the full suite before release. Unsaved scene state, arbitrary code execution and platform-specific dependencies can escape the index.

Supply 1–12 changed paths, up to 256 checks with 1–32 paths each and at most 4,096 full results. Reverse traversal defaults to depth 8, supports 1–20 and retains up to 4,096 owners per change. `limit` controls saved scenario summaries (default 12, maximum 30). Inspect `gaps`, `uncovered`, `index` and `memory` when interpreting a plan.
