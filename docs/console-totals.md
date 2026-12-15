# Check for errors after the Console clears

Read `unity_read_console` before and after the operation you want to check. For a lightweight snapshot without requesting an asset refresh, use `{"count":1,"filter":"error","refreshAssets":false}`. Save the `observedTotals` object from each response.

```json
{
  "epoch": "8b42d1f6c0894a758d9224235ef713b9",
  "sequence": 124,
  "errors": 2,
  "warnings": 5,
  "logs": 117,
  "reloads": 1,
  "possibleReloadGaps": true
}
```

1. Compare snapshots from the same Editor. If `epoch` changed, take a fresh baseline. An Editor restart or missing or invalid reload checkpoint starts a new epoch.
2. Subtract the earlier `errors`, `warnings` and `logs` from the later values. For example, an increase from 2 to 3 errors means the package observed one error during the interval, even if Clear on Play removed the row. `sequence` is the sum of the three counters.
3. If `reloads` increased, the interval crossed a domain reload. Unity can log while the callback is detached. A zero delta cannot rule out errors in that gap. `possibleReloadGaps` stays true after the first restored checkpoint in an epoch.
4. Inspect the remaining rows using `session` and `afterIndex`. If the Console cleared, check `cursorReset` and consult the Editor log for lost details.

## What contributes to the counts

The counters include callbacks from the main thread and worker threads, including repeated messages. Errors include exceptions. Warnings include assertions, following the tool's existing severity mapping. Filters, Collapse, row limits and `clear:true` leave the totals intact. The existing `counts` describe the current Console and `count` describes the returned entries.

The counters are shared by clients connected to the same Editor. Other activity can produce logs during your operation. The package only counts callbacks it receives after initialization. Startup entries, messages without a callback and logs during a reload can be absent. The snapshot is taken separately from the Console row read, so a concurrent message can appear in the totals first.

Only the epoch and counters go into the reload checkpoint. It stores no message text or stack traces, and cannot recover a deleted row.
