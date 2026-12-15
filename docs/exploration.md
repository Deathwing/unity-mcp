# Explore UI Toolkit and uGUI menus

The default UI system is UI Toolkit. Set `ui: "ugui"` to walk standard Canvas Buttons on a development player built with the updated package. Use a disposable save and a test account. Review each survey before authorizing any input.

## Walk a Canvas menu

Check that `unity_list_players` advertises `player_ugui_query` and `player_ugui_click`. Use the first command with no parameters to discover GameObject names, root Canvas paths and center hits. The following `unity_explore` call is a survey.

```json
{
  "pid": 12040,
  "processStartedAt": "2026-01-01T10:00:00.0000000Z",
  "ui": "ugui",
  "document": "/Menu",
  "stateLabels": ["Ticket"],
  "coverage": true,
  "capture": "off"
}
```

Replace the process identity with the one from your player. If the Continue action is safe on every reachable screen, repeat with `"allowedButtons": ["Continue"]`. The explorer waits for no physical input. It checks the current EventSystem raycast, the nearest press and click receivers, and the Button's enabled and interaction states. A different object covering the center blocks the click. Only a built-in Button receives a synthetic left `Button.OnPointerClick`. No pointer-down, drag, hover, other click handlers or hardware input are simulated. A dispatch alone says nothing about the game's response.

The query considers active GameObjects on the primary display. Its visibility check uses screen bounds and graphic state. It cannot verify rendered pixels, native windows or arbitrary game callbacks. Use `document` or a direct named query if a survey would exceed 128 controls. `stateLabels` reads explicitly named legacy Text or TextMeshProUGUI objects. The explorer rejects duplicate matches for a requested label. Directional navigation remains specific to UI Toolkit.

## Prefer unexplored branches on a later run

Enable `coverage: true` on either UI system. For each observed state, `coverage.paths` reports untried permitted actions and whether a return route to the start was observed. Each reachable noninitial state gets a candidate scenario assembled from the shortest observed path without custom resets. Replay it from a clean profile and confirm the outcome separately.

If selecting Options prevents a return to the menu, reset the game yourself. On the next run pass the prior `coverage.coveragePath` as `coveragePath` and supply the allowed buttons again. The explorer tries unseen branches before familiar ones at matching states. The file stores only the UI system and up to 800 branch hashes. It supplies no permissions, commands, selectors or expected outcomes. `omitted` counts older hashes dropped by the limit. State changes can invalidate matches and identical menus can hide different game states.

## Walk a UI Toolkit menu

Choose a disposable development player with `unity_list_players`. Call `unity_explore` with its `pid` and `processStartedAt`. Supplying neither buttons nor navigation returns a survey with zero inputs. Review button names, enabled state and center hits before allowing actions.

```json
{
  "pid": 12040,
  "processStartedAt": "2026-01-01T10:00:00.0000000Z",
  "allowedButtons": ["Settings", "Help", "Back"],
  "stateLabels": ["PageTitle"],
  "maxActions": 12,
  "maxStates": 8,
  "settleMs": 300,
  "capture": "states"
}
```

Choose names safe on every reachable screen. A permitted button can change the game or trigger a purchase or deletion. Keep real accounts and persistent saves out of the test. The server takes no action on duplicate visible button names, blocked centers, disabled controls or screens reporting multiple panels or overlays. A click is scoped to the exact document, element path, name and Button type. UI Toolkit center hits cannot establish reachability through a separate uGUI canvas or native window.

To test focus movement, pass `navigation: ["next", "previous"]` or use the directional values `up`, `down`, `left` and `right`. These send UI Toolkit navigation events without a submit. Focus navigation is global and cannot be restricted with `document`. Omit `allowedButtons` to navigate without clicking. A game can still react to focus changes.

## How traversal works

The explorer identifies screens by visible named buttons, their text and interaction state. Add `stateLabels` for screens sharing a button layout. With navigation enabled, focus is part of the state. Dynamic counters can make the same screen appear different. The explorer checks the screen again before input, tries unvisited actions and follows the shortest observed path back to a state with untried actions. Failed button dispatch stops the walk. It never assumes an Escape key is safe.

If the game exposes a custom reset, optionally include `reset: { "command": "restore_test_menu", "params": {} }`. This explicitly authorizes that command when another branch is unreachable. The result must match the initial screen. A replay involving that reset requires its name in `allowedActions`.

The default limits are 12 actions, 16 states, 200 ms to settle after each input and 60 seconds total. Set the limits up to 30 actions, 30 states, 5 seconds to settle and 15 minutes total. Read `reason` and each state's `untried` list to see what remains. The graph covers observed UI states only.

## Investigate a finding

`findings` can include blocked centers, ambiguous controls, possible missing translations, unchanged screens or focus, delivery failures and new error logs. These are leads. A toggle may save a setting without changing visible text. Error logs are sampled from a rolling window of 100 recent errors, assertions and exceptions. `logWindowFull` warns when entries could be missing.

By default, the explorer saves a screenshot for findings. Use `capture: "states"` to also record each new screen or `"off"` to avoid images. Each file stays in a unique directory under `Library/UnityMCP/Journeys`. Screenshot failures carry diagnostics.

Start at the original menu and run [a gameplay scenario](gameplay-scenarios.md) with `scenarioPath` set to the returned `replayPath`. The replay includes target checks, observed button invocations and focus results when available. `shorterCandidate` is a proposed route through the observed graph. Verify it from a clean profile before keeping it. Add a gameplay assertion for the intended outcome to turn the reproduction into a regression test.
