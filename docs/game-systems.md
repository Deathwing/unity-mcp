# Testing game data

These three offline tools each take one argument, `modelPath`, relative to the selected Unity project. Fixtures are UTF-8 JSON files up to 256 KiB. Results include a model fingerprint and a project-relative `evidencePath` under Library. The response is a summary. Read that report for the full graph, routes and simulation curves.

## Dialogue and quests

Call `unity_quest_graph` with `{"modelPath":"Tests/quest.json"}` and this fixture.

```json
{
  "start":"dock",
  "input":"controller",
  "minWindowMs":250,
  "reducedMotion":true,
  "nodes":[
    {"id":"dock","choices":[{"to":"gate","grant":["pass"]},{"to":"gate"}]},
    {"id":"gate","choices":[{"to":"exit","require":["pass"]}]},
    {"id":"exit","terminal":true}
  ]
}
```

The two paths reach the same gate with different flags. Only one can finish. The search tracks up to 10,000 distinct node and flag combinations, then works backward from endings. Look for `lockedStates`, `firstLock`, `unreachable`, `issues` and a shortest `winningRoute`. Check `passed` to gate a build. A successful analysis can detect faults.

Specify initial `flags` on the graph. Choices support `require`, `forbid`, `grant`, `remove`, `inputs` (keyboard, controller or pointer), `windowMs` and `forcedMotion`. Omit constraints to test all routes. These checks cover declared rules. Use the player soak tests to measure the actual controls.

## Save migration

Use `unity_save_lab` with a disposable JSON save such as `{"version":1,"data":{"gold":12}}` in `Fixtures/old.json`. The migration model can contain:

```json
{
  "source":"Fixtures/old.json",
  "target":2,
  "required":{"coins":"number","visited":"boolean"},
  "steps":[{"from":1,"to":2,"rename":{"gold":"coins"},"defaults":{"visited":false}}]
}
```

Flat save fields support numbers, strings and booleans. Use `sourceSha256` to pin known bytes and `backup` to specify a second fixture if the first fails parsing or its digest check. Missing files and unsafe paths fail closed. Migration refuses downgrades, ambiguous chains and key collisions. It checks required types, reopens serialized data in memory and checks that truncation is detected. `outputPath` points to a new private copy under Library. No game save is replaced. Treat migrated output as sensitive data.

## Progression and economy

Call `unity_economy` with a model of repeated attempts. Every attempt consumes its cost. A win grants the reward and unlocks the next stage. Running out of any resource or exhausting the attempt budget ends the trial.

```json
{
  "trials":5000,"seed":13,"start":{"wood":2,"crystals":0},
  "stages":[
    {"id":"bridge","cost":{"wood":1},"reward":{"crystals":2},"winChance":0.8,"attempts":2,"observedClearRate":0.93},
    {"id":"portal","cost":{"crystals":3},"reward":{},"winChance":1}
  ],
  "variants":[{"id":"more-crystals","rewardScale":1.5}]
}
```

Compare completion rates and the stage with the most lockouts. `shortages` gives the mean missing amount among affected players. A player can lack several resources. `deltaFromObserved` compares simulated clears per stage entrant with the supplied play data. Costs round up and rewards round down. Variants reuse the same random rolls across each trial, stage and attempt. The model supports up to 64 stages, eight alternatives and two million potential attempts.
