# Turn a demonstration into a gameplay test

`unity_demonstration` converts an existing [exploration replay](exploration.md) or an ordered list of development-player calls into an editable [gameplay scenario](gameplay-scenarios.md). Preview and save work offline. The converter sends no input and needs no mission runner. It does not record physical devices, read a video or infer a game's win condition.

## Try a recorded example

From the server checkout, replace the project path and run the [harbor example](../examples/demonstrations/harbor.json).

```sh
node bin/cli.cjs --project "/path/to/project" call unity_demonstration '@examples/demonstrations/harbor.json'
```

In this example a player clicked a button at a particular screen position. The click receipt identified the Button as `Menu/Load`. A later build renamed it to `Continue` and moved boarding from E to Space. The preview should show five steps.

1. Wait for one visible, enabled, clickable `Continue` Button in the Menu document.
2. Click it once and require one button invocation.
3. Wait until `player_info.activeScene` is `Harbor` for two consecutive reads.
4. Send one Space press.
5. Require one visible Ticket label in HUD whose text reads `Boarded` twice in a row.

The example uses synthetic receipts. To run it end to end against a simulated player, including a delayed load, a duplicate button and a broken save, run `node node_modules/tsx/dist/cli.mjs --test src/demonstration.test.ts` from the checkout. For a live game, replace the controls and assertions with ones you have observed.

## Use your own demonstration

For Canvas menus, use a [uGUI exploration replay](exploration.md#walk-a-canvas-menu) or a pair of recorded commands like these. Substitute the actual control paths and visible outcome from the game.

```json
{
  "name": "Continue to board",
  "events": [
    {"command":"player_ugui_click","params":{"document":"/Menu","name":"Continue","element":"/Menu/Continue"}},
    {"command":"player_ugui_query","params":{"document":"/Menu","name":"Ticket","type":"Text"},
     "result":{"total":1,"elements":[{"document":"/Menu","path":"/Menu/Ticket","name":"Ticket","type":"Text","visible":true,"text":"Boarded"}]}}
  ],
  "goal":{"command":"player_ugui_query","params":{"document":"/Menu","name":"Ticket","type":"Text"},"path":"elements.0.text","equals":"Boarded"}
}
```

This becomes a wait for a unique, reachable Button, one synthetic click and a separate assertion on two consecutive text reads. The click step checks `dispatched`. Only the text assertion checks boarding. Rebinding the name drops an obsolete path but keeps the Canvas scope. A supplied receipt must agree with the selector. Rebuild the development player to add these commands.

Choose **one** source.

- Set `replayPath` to a JSON path from `unity_explore` inside the project. Button and focus paths are supported. Choose a segment without custom resets. The converter replaces fixed settle delays with readiness checks for buttons. It preserves any recorded focus expectations on navigation.
- Or supply `events` in order. Copy the `command`, original `params` and relevant fields from the response's inner `result` for each `unity_player_command`. Include only the control data and observations needed by the test. Omit credentials, player identity and sensitive data. Select stable arrival states between actions and omit intermediate loading screens that can be skipped on a faster run.

```json
{
  "name": "Resume a save",
  "events": [
    { "command": "player_ui_click", "params": { "name": "Resume", "document": "Menu" } },
    { "command": "player_info", "result": { "activeScene": "Harbor" } },
    { "command": "save_state", "result": { "save": { "slot": 2 } }, "fields": ["save.slot"] }
  ]
}
```

Here `save_state` is a [project command](custom-tools.md#player-commands) marked read-only. You can use just the built-in checks when the scene or visible UI uniquely identifies the intended state.

| Recorded command | How the test uses it |
|---|---|
| `player_ui_click` | One ordinary left click on a named UI Toolkit Button. A position needs a receipt identifying the button in `result.element`. The selector keeps the document and exact element path when available. `bindings` maps old names to new names, removing the stale element path. |
| `player_input` | `action: "key_press"` with one `key` and optional `holdMs` or `holdFrames`. Use `keys` to remap the key. Requires the Input System. |
| `player_ui_key` | Navigate next, previous, up, down, left or right. Use a known initial focus. |
| `player_info`, `player_ui_query` | Defaults to the active scene or the text of one named visible UI Toolkit element. |
| `player_inspect`, `player_input_actions`, project reads | Choose up to 12 dot paths in `fields` per observation. Values must be strings, numbers or booleans. The runner checks read-only support before sending input. |

## Confirm what counts as success

Without `goal`, the result is `inconclusive`. Review `draftSteps` and `goalCandidates` from the last read after an action. A dispatched click or a loading screen alone cannot prove a save loaded. If the observations leave the outcome unclear, collect a better signal before proceeding.

1. Add an explicit goal to the same request. For the save example use `"goal": {"command":"save_state","path":"save.slot","equals":2}`. A matching final observation gives `goalSource: "observed"`. A separately specified goal adds a new read and reports `"specified"`.
2. Review the returned `scenario` with the designer. Check every action, parameter and expected value. The default `waitMs` is 10 seconds per check, adjustable from 100 to 30,000 ms. Reads sample twice for stability. Rapid changes between samples can be missed.
3. Repeat the request with `approve` set to the preview's `reviewToken`. Changes to the project location, goal or generated scenario require another preview. The tool creates a new file under `Playtests/` and never overwrites an existing test. The file contains just the steps and name. Edit it directly or commit it with the game. Creation needs a filesystem with hard-link support.
4. Reset a disposable player. Use `unity_list_players` and pass its `pid`, `processStartedAt` and the saved `scenarioPath` to `unity_gameplay_scenario`. Inspect `firstFailure` if a check fails. For repeated runs with isolated profiles use [Playtest Lab](playtest-lab.md) and its profile-aware build setup.

Keep inline demonstrations within 256 KiB and 64 events. Input replay files and generated scenarios are limited to 64 KiB and 64 steps. A button produces two steps. Restart the MCP server to load this tool. Existing players that already expose the required commands need no package changes.
