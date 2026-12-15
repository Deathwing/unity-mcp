# Build matrix

`unity_build_matrix` compares exported Unity DetailedBuildReport files across explicit platform rows. Each row has a candidate and an optional baseline from the same platform and standalone subtarget. Offline comparison works with the Editor closed.

## Compare reports

Build with `DetailedBuildReport`. Once a build completes, use `unity_manage_build` with `action:"build_report"`, the build ID, and an `exportPath` under the project, for example `Builds/Reports/windows-new.json`. The export directory must already exist. The export contains the uncapped report. Compact status summaries and truncated bundle lists are rejected.

```json
{
  "action": "compare",
  "top": 8,
  "rows": [
    {
      "platform": "StandaloneWindows64", "subtarget": "player",
      "candidate": "Builds/Reports/windows-new.json",
      "baseline": "Builds/Reports/windows-old.json",
      "gates": {"maxTotalBytes": 500000000, "maxGrowthPercent": 5, "maxPackedAssetBytes": 25000000}
    },
    {
      "platform": "Android", "candidate": "Builds/Reports/android-new.json",
      "gates": {"maxTotalBytes": 150000000}
    }
  ]
}
```

Rows report build result, total bytes, baseline deltas, bytes by output file role and packed asset type, largest named packed assets, and the largest asset changes in either direction. Packed entries for the same source asset are summed across bundles. Generated or unnamed content and bundle overhead have separate totals. Packed byte counts and final output size describe different build stages. Unity's build success and all specified limits must pass. Growth budgets without a baseline, or percentage growth against a zero-byte baseline, report an unavailable measurement and fail the gate.

## Queue a build

```json
{"action":"plan","platform":"StandaloneWindows64","subtarget":"player","development":true}
```

Plan checks the connected Editor's active platform and previews a detailed build through `unity_manage_build`. To queue it, send the same platform and options with `"action":"build","confirm":true`. Each build receives a fresh output directory under **Builds/UnityMCPMatrix**. A platform mismatch returns the active and requested targets. Connect to an Editor already configured for that row or select the intended platform explicitly outside this workflow.

Poll with `{"action":"status","buildId":"<queued ID>"}`. Once the build completes, export its report before the retained detailed reports rotate. Live actions honor the disabled-tool setting for `unity_manage_build`.
