# Regression bisection

`unity_bisect` accepts builds ordered from oldest to newest. It returns the first failing sampled build, the last measured pass and any candidates that still need evidence. The report links to per-build measurements and can compare the known revisions with [semantic diff](semantic-diff.md).

## Launch archived builds

```json
{
  "builds": ["release", "nightlyA", "nightlyB", "candidate"],
  "test": {
    "scenarioPath": "Tests/Playtests/start-match.json",
    "trials": 3,
    "seed": 41,
    "failureVideo": false
  },
  "timeoutMs": 600000
}
```

Configure each archive in the [playtest lab manifest](playtest-lab.md). Use a known passing oldest build and a known failing newest build. The tool samples the endpoints and probes the middle of the remaining interval. This assumes one persistent pass-to-fail transition. A passing newest endpoint leaves intermittent or recovered failures unresolved. The default is two trials per build. Each candidate uses the same scenario, roles, seed schedule and actions. `test.timeoutMs` limits each build and the outer timeout limits the search. `maxBuilds` caps the number probed.

On cancellation or timeout after a completed probe, the saved report retains completed measurements and unresolved candidates. Inspect the error code and interval before resuming. `archiveSha256` distinguishes archives that share the same Unity executable. A build transition narrows the search. Use the linked changes and a targeted test to verify the cause.

## Compare saved results

```json
{"evidencePaths":["Library/UnityMCP/Journeys/run-old/lab.json","Library/UnityMCP/Journeys/run-new/lab.json"]}
```

This mode reads the recorded lab summaries without starting players. It checks ordered seeds, consistency of the trial results and the test contract digest. Run paths are evidence references. They are never executed. Treat the summaries as project-owned measurements. This mode scans the samples in order and flags a later recovery.

## Compare performance

```json
{
  "performance": [
    {"build":"release","scenario":"Arena","captures":["Perf/a1.json","Perf/a2.json"]},
    {"build":"candidate","scenario":"Arena","captures":["Perf/b1.json","Perf/b2.json"]}
  ],
  "budgets":[{"metric":"p95Ms","maxIncreasePct":10}]
}
```

Use the same scenario, hardware and corresponding trial order in each archive. The tool pairs each `unity-mcp.cpu.v1` snapshot with its matching oldest-build sample. Every pair must agree for a pass or failure. Mixed pairs, unavailable counters and incompatible recorded settings keep a build inconclusive. The full report lists any missing metadata and the measured limits and marker changes. [Profiler snapshot and budget format](performance-regression.md)

## Interpret a result

`firstFailingBuild` appears when the evidence locates the transition within the supplied sequence. `firstObservedFailure` can still identify a failing archive when an earlier inconclusive or untested candidate prevents narrowing the interval. Read `unresolved` and `assumption` alongside the verdict. Regressions between archived builds require more samples.

When both sides carry full Git revisions, the tool reads the semantic asset changes between them from the local repository. Missing commits or an unavailable comparison are reported alongside the measurements. The working tree stays on its current checkout. Set `semanticDiff:false` to skip this comparison. Restart the server to load the workflow.
