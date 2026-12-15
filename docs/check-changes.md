# Plan checks from Git

Use the [check-changes example](../scripts/check-changes.mts) to review a proposed test order and find failures it would miss. It runs [`unity_project_memory` with `plan_checks`](check-plan.md) locally. It never opens Unity or runs the suggested tests.

## Plan a change

Use Node 22, Git and a unity-mcp source checkout with dependencies installed (`npm ci`). Run from the unity-mcp folder. Point the script at a clean Unity checkout whose project directory is the Git working tree root. The asset graph comes from files on disk. Local edits and untracked files can affect that graph even though the diff only compares commits.

```sh
node --import tsx scripts/check-changes.mts ../Game HEAD~1 examples/check-changes/coverage.json
```

Replace `HEAD~1` with a local commit ID, branch or tag to compare its tree directly with `HEAD`. Fetch both commits beforehand. For a pull request, pass its merge base if you want to measure only changes on the topic branch. The report includes both resolved IDs in `range`.

Adapt [coverage.json](../examples/check-changes/coverage.json) to your project. Use exact leaf names from `unity_run_tests` and set `dynamicReferences` to true alongside `checks` if code loads assets dynamically. For a change to `Assets/Bridge.mat`, the example puts `Art.MaterialTests.Surface` first. Review `ranked`, `gaps` and `calls` before choosing what to run.

## Use a Unity test list and local changes

Save the unfiltered JSON payload of `unity_run_tests` with `{"action":"list","mode":"edit"}` as `test-list.json` outside the project. Pass the file in place of a coverage map. For mixed coverage, use a JSON object with `testList` containing the payload and `checks` containing your manual entries.

```sh
node --import tsx scripts/check-changes.mts ../Game HEAD test-list.json --worktree
node --import tsx scripts/check-changes.mts ../Game HEAD~1 test-list.json run-results.json
```

With `--worktree`, the script compares the named base to files on disk, including staged and unstaged edits and non-ignored untracked files. `range.to` is then `WORKTREE`. Keep reports outside the checkout so they do not count as changes. Review [assembly matching and limitations](check-plan.md#find-affected-tests-from-a-unity-test-list) before running proposed tests. Code changes return exit 1 even when candidates were found.

## Check for missed failures

Save the JSON payload of a completed, independent `unity_run_tests` run on the same revision. Request `failuresOnly: false` on the run or final status call. Omit name filters and exclusions. For a comparison in one mode, use a coverage map for that mode. The script maps each `results[].fullName` to its check ID and retains its status. It cannot verify that the report covers all tests or belongs to the revision.

```sh
node --import tsx scripts/check-changes.mts ../Game HEAD~1 examples/check-changes/coverage.json examples/check-changes/run-results.json
```

With only the bridge material changed, the [sample run](../examples/check-changes/run-results.json) exposes a missed failure in `Art.TitleTests.Background`. Look in `comparison.missedFailures` and investigate why the mapped scene did not lead back to the material. `comparison.failures` also includes failed tests that were selected.

## CI exit codes

| Code | Meaning |
| --- | --- |
| 0 | The planner can prioritize checks and any supplied comparison has no failures. Without a report this says nothing about test outcomes. |
| 1 | Review the JSON on stdout. A check failed or a full run is recommended. |
| 2 | No usable plan. Inspect stderr for invalid input, an incomplete report, a Git error or a planner error. Run the full suite. |

An empty diff, more than 12 changed paths or paths outside `Assets/`, `Packages/` and `ProjectSettings/` produce a full-run recommendation without ranking or comparison. Moves count both paths. Git output is capped at 1 MiB per command and each UTF-8 JSON file at 8 MiB. The [planner limits](check-plan.md#coverage-limits) also apply. Always run the full suite before release.
