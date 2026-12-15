# Replay a gameplay test

Use `unity_list_players` to find the running development build. Copy its numeric `pid` and exact `processStartedAt`. The server binds to that process and its authenticated endpoint throughout a run. Use a disposable save and a known starting scene. Close other automation that sends input to these players.

To capture game state when a step fails, pass a selector such as `"inspectOnFailure":{"name":"Door"}` on the scenario call. The [Runtime Inspector](runtime-inspect.md) returns matching objects for each supported player. The [Playtest Lab](playtest-lab.md) can launch multiple copies of a configured development build for repeated tests.

## Record a scenario

Use [a demonstration](demonstrations.md#use-your-own-demonstration) to generate a scenario for a uGUI menu. A `player_ugui_click` step needs the exact root Canvas path in `document` and GameObject `name`. Supply `element` to pin a full hierarchy path. Check a separate state change after dispatch.

Call `unity_gameplay_scenario` with an inline scenario. In this example the game provides a [custom player command](custom-tools.md) named `run_state` with `ReadOnly = true` and fields named `stage`, `lives` and `spawn`. Substitute your own command and the names of buttons in the game.

```json
{
  "pid": 12040,
  "processStartedAt": "2026-01-01T10:00:00.0000000Z",
  "scenario": {
    "name": "Start a run",
    "steps": [
      { "name": "Start", "command": "player_ui_click", "params": { "name": "Play" } },
      {
        "name": "Check the spawn", "command": "run_state",
        "expect": [{ "path": "stage", "equals": 1 }, { "path": "lives", "min": 1, "max": 3 }],
        "waitMs": 5000, "stableSamples": 2, "track": ["spawn.id"], "capture": true
      }
    ]
  }
}
```

The runner validates the plan against the live command catalog before sending any inputs. Every step uses one command. The supported built-in actions are `player_ui_click`, `player_ui_key`, `player_ui_pointer`, `player_ui_scroll` and `player_input`. For a custom action such as a game-defined reset with seed parameters, include its exact command name in the top-level `allowedActions` array. The scenario file cannot grant this permission. Review files before running them, since they can send input and change game state.

- `expect` checks dot paths into the command result, including array indexes like `actors.0.id`. A missing field fails even when the expected value is null. Numeric bounds are inclusive. Use `{"path":"gameError","absent":true}` to require a missing field. A present null value fails that check.
- `waitMs` retries reads for up to 30 seconds. Only advertised read-only commands can be polled, recorded or compared across players. Custom commands have to opt in with `ReadOnly = true`. Inputs run once. `settleMs` delays the next step or screenshot after completion.
- `stableSamples` requires consecutive passing observations. With `tickPath`, repeated samples of one game tick count once. Unobserved intermediate ticks can be skipped.
- `capture` requires a screenshot from every selected player. Each PNG records the frame captured after the assertion. For baseline image comparison use [visual journeys](visual-journeys.md).

## Replay and compare

Every accepted plan is saved under `Library/UnityMCP/Journeys/run-*`. Use `scenarioPath` in place of `scenario` with fresh process bindings. `replayPath` contains the input plan. On a successful run with `track`, `recordedPath` adds exact expected values per role. Replay that second file after resetting the game. A changed value must converge within the step's wait or playback stops at `firstFailure`. Review captures and recorded data before sharing or checking files into source control.

Each scenario can have 1–64 steps and up to 64 KiB of JSON. Files must resolve inside the scoped project. The run deadline defaults to 60 seconds, with a maximum of 15 minutes. A failure allows up to five extra seconds for screenshots, recent logs and input status. If the run is canceled during input, inspect each role's receipt and actual game state before retrying. The shared input session is left intact.

## Coordinate two or more players

Start and connect the players using your project's normal networking flow. Pass 2–8 distinct roles to `unity_multiplayer_scenario`. The example assumes a project observation that exposes the last committed pickup event.

```json
{
  "players": {
    "host": { "pid": 12040, "processStartedAt": "2026-01-01T10:00:00.0000000Z" },
    "guest": { "pid": 13052, "processStartedAt": "2026-01-01T10:00:03.0000000Z" }
  },
  "scenario": {
    "name": "One shared pickup",
    "steps": [
      {
        "name": "Approach from opposite sides", "command": "player_ui_click",
        "perRole": { "host": { "name": "Right" }, "guest": { "name": "Left" } }
      },
      {
        "name": "Confirm ownership", "command": "pickup_state",
        "expect": [{ "path": "key.id", "equals": "bridge" }, { "path": "key.ownerCount", "equals": 1 }],
        "agree": ["key.ownerId"], "tickPath": "key.committedSequence", "waitMs": 5000, "capture": true
      }
    ]
  }
}
```

All roles participate by default. Restrict a step with `roles: ["guest"]`. For selected roles, `perRole` replaces the shared `params` object. The server dispatches one round concurrently and waits for all its replies before continuing. This coordinates arrival at a step without promising frame-perfect simultaneity. Compare only shared logical ticks, committed event IDs or replicated fields. Each Unity instance has its own frame counter. For exact simulation replay, supply a project-specific seed, reset and stepping mechanism.
