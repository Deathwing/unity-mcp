# UI Toolkit screen flows

`screen_flow` generates an editable `ScreenFlowDefinition` asset from named pages, ordered controls, route destinations, value bindings and game commands. The player runs this through the independent `UnityMCP.ScreenFlows` assembly. It only requires Unity’s UI Toolkit module. The game owns the meaning of its commands, save data and gameplay state. MCP hosts list the tool as `unity_screen_flow`.

## Author a flow

Call the Editor tool with a layout. Screen IDs and control IDs use lowercase letters, digits and underscores and begin with a letter. Each control has one `to`, `command` or `binding`. The built-in `back` command returns to the preceding screen. A game can navigate to a page on an event, such as a win, even when there is no button linking to it.

```json
{
  "action": "preview",
  "output": "Assets/Generated/StationFlow.asset",
  "layout": {
    "start": "service",
    "pages": [
      {
        "id": "service",
        "title": "Station service",
        "controls": [
          {"id":"arrivals","label":"Arrivals","binding":"arrival_count"},
          {"id":"depart","label":"Release train","command":"dispatch"},
          {"id":"options","label":"Options","to":"options"}
        ]
      },
      {
        "id": "options",
        "title": "Options",
        "controls": [{"id":"return","label":"Back","command":"back"}]
      }
    ]
  }
}
```

Preview returns the destination, focus order and `planHash`. Send the same layout and path with `action:"generate"` and `expectedPlanHash` equal to that receipt. The destination must be inside the configured authoring root. Existing identical assets can be reused. A conflicting asset blocks generation. `inspect` validates the graph and reports control order without an output path.

1. Add a `UIDocument` with a configured runtime `PanelSettings` to a GameObject. Add `ScreenFlowPresenter` and assign the generated definition.
2. Connect its `onCommand(string)` UnityEvent to your game adapter, for example to handle `dispatch`. When game state changes, call `presenter.SetValue("arrival_count", count.ToString())`. Values update in place. Use `Navigate(id)` for game-driven screen changes.
3. Edit control labels, destinations and order on the definition asset. A focusable control receives one slot in declared order. Value labels are skipped. The presenter wraps labels, uses scrollable pages, and places controls inside `Screen.safeArea`.

## Custom views

Use `ScreenNavigator` with `ScreenFocus` to supply bespoke layouts, localization or styling. Create one navigator per UI session. Supply a persistent root element to `ScreenFocus`. On each page change, call `Begin()`, add controls with `Button(id, label, callback, enabled)`, then call `Restore(preferredId)`. Dispose the binder when removing the UI. A return visit restores the last focused, enabled control on that page. Directional navigation wraps through enabled controls and scrolls the focused control into view. Touch activation and submit operate on the same buttons.

The ferry example ships an editable flow JSON, USS palette, runtime theme and panel settings asset in `showcase/Assets/Ferry/UI/Resources`. Its `FerryUI` adapter creates its own document and instantiates the included panel settings. The HUD reads the current action list from the mission. Picking up a cell or restoring a save updates mission controls immediately. The chart, pause, three save slots, text-size setting and ending share the navigator. The harbor chart draws the two routes and marks the current location. Overwriting an occupied slot needs a second tap. Text-size preference survives restarts.

## Input and viewport checks

`UnityMCP.Tests.ScreenFlowTests` checks focus history in nested menus, malformed links, reported control order, guarded asset generation and safe insets on tall and wide screens. `Asterion.Tests.FerryFlowTests` runs the game adapter and UI in Play Mode from the EditMode suite. It exercises synthetic controller-only and touch-only journeys, then switches input during a crossing. It checks which control receives a touch, where focus lands after loading a save and whether a wrapped German label at large type scrolls fully into view inside asymmetric insets.

With graphics enabled the fixture renders the panel to its own texture, including in a background Editor. A failed interaction reports its ID and saves the last rendered panel under `Library/UnityMCP/FerryFlowFailures/` when available. The translated layout check saves its passing frame under `Library/UnityMCP/FerryFlowChecks/`. A run with `-nographics` skips image capture.

For development-player verification, use `unity_player_journey` with `player_ui_click`, `player_ui_key` and `player_ui_query`. The ferry exposes stable control names including `pause`, `settings`, `type`, `slots`, `save-1`, `load-1` and `mission-pick_up`. Attach a visual checkpoint to the step that should expose a given control, and set `visibleElement` and `requireClickable` to verify its screen bounds and center hit. Run the journey at the target portrait and landscape resolutions. Device qualification also needs the actual controller or touchscreen on the target player. [Visual checkpoint receipts](visual-journeys.md)

The generator and runtime presenters target UI Toolkit. Existing uGUI canvases can continue using their current components and EventSystem. The player tools can inspect, click and scroll uGUI controls through their own APIs. A uGUI project can reuse `ScreenNavigator` for routes and history, and supply its own Selectable navigation and bindings. The generated presenter renders a UIDocument.
