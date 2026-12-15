# Investigate a gameplay regression

Use `unity_investigate` to turn a reported symptom into a replay. Write an expected condition for a project command, or pass `scenarioPath` from [a recorded gameplay scenario](gameplay-scenarios.md). Free text in `report` is retained as context. It never authorizes or generates actions.

Pin a development player from `unity_list_players`. Use a disposable save profile. Replace these example identifiers and project commands with the ones the player advertises.

```json
{
  "pid": 4321,
  "processStartedAt": "2026-12-12T10:00:00Z",
  "report": "Buying one item should leave one coin.",
  "scenario": {
    "name": "Shop balance",
    "steps": [
      { "name": "Check catalog", "command": "shop_list" },
      { "name": "Buy", "command": "shop_buy", "params": { "sku": "apple" } },
      { "name": "Check balance", "command": "shop_state", "expect": [{ "path": "coins", "equals": 1 }] }
    ]
  },
  "allowedActions": ["shop_buy"],
  "reset": { "command": "restore_fixture", "params": { "seed": 12 } },
  "maxAttempts": 8
}
```

## Interpret the result

- Without `reset`, the tool runs once and reports `observed` or `not_reproduced`. If you supply a reset, it runs before **every** trial including the first. Use a deterministic custom command that safely restores this fixture. The default becomes six attempts, capped at 16.
- On a divergence, the tool discards steps after the failing assertion and runs the prefix again. `inconsistent` means the confirmation differed. `reproduced` means the same original step failed on the same field and observed value. The tool then tries removing groups of earlier steps within the remaining budget. The sequence may shrink further with more attempts.
- `regressionPath` is a scenario file for `unity_gameplay_scenario`. Approve its custom actions again, including the reset. `retainedSteps` uses zero-based indices from the original scenario. A passing run after a fix is the regression check.
- `firstFailure` and `evidence` describe the first trial. `sourceLeads` are project C# frames from recent player errors during that attempt when a log cursor was available. Treat these as leads for [a debug session](debug-sessions.md). A nearby error can be unrelated.
- `inconclusive` includes validation, transport and evidence failures. Inspect the error and the last attempted action before retrying. The workflow never retries an interrupted input.

Restart the updated server. The development player must already expose the commands you use. Adding custom commands requires a new development build.
