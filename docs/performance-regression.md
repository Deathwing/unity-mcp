# Find a performance regression

`unity_performance_regression` reads a chronological series of two to 32 project-relative JSON snapshots. Save `unity-mcp.cpu.v1` files with `unity_manage_profiler` using `save_comparison`. Keep the hardware, game scenario, warmup and frame window comparable. The first file is the fixed baseline.

```json
{
  "captures": [
    { "path": "Reports/a.json", "revision": "a", "scenario": "market" },
    { "path": "Reports/b.json", "revision": "b", "scenario": "market" },
    { "path": "Reports/c.json", "revision": "c", "scenario": "market" }
  ],
  "budgets": [
    { "metric": "p95Ms", "max": 16.67, "maxIncreasePct": 10 },
    { "metric": "medianMs", "maxIncrease": 1 }
  ],
  "top": 5
}
```

Every limit is inclusive. By default p95 frame time may grow by 10%. A percentage increase from zero allows no increase. Absolute limits apply to the baseline too. Percentiles use linear interpolation at `(n - 1) * p`. Marker costs divide total main-thread self time by the number of frames. The ranked changes can guide deeper profiling.

Read `status` separately from request `success`. `firstFailure` locates the first failing **sample** and its preceding passing sample, if any. Unmeasured revisions remain unknown. No checkout, build or profiling session is started. Known changes in device, platform, Unity version, product, graphics API, scripting backend, GC recording mode or scenario mark a comparison `incomparable`. Missing settings are listed as `unknown`. Missing required data or incomparable samples prevent a clean pass.

## Optional measurements

The standard snapshot supplies `frameMs` and `markers`. Its metrics are `medianMs`, `p95Ms`, `p99Ms` and `meanMs`. If your own capture pipeline records additional synchronized samples, add a `counters` object to a copy of the snapshot. Include one nonnegative number per frame for each measured series.

| Series | Budget metric |
|---|---|
| `gpuMs` | `gpuP95Ms` |
| `gcAllocBytes` | `gcBytesPerFrame` |
| `drawCalls` | `drawCallsPerFrame` |
| `memoryBytes` | `peakMemoryBytes` |

Absent counters remain unavailable. Raw profiler files must first be exported to comparison JSON. Limits are 32 MiB per file and 128 MiB per request. Restart the updated server to load the tool.
