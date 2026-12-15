# UI Toolkit (runtime UI) — Unity 6

UXML = structure, USS = style, C# = behaviour. A runtime screen needs three
assets plus one scene object: `.uxml`, `.uss`, a `PanelSettings` asset, and a
GameObject with `UIDocument` (Source Asset = the UXML, Panel Settings = the
asset).

## Tools

| Need | Call |
|---|---|
| Author UXML / USS / PanelSettings, add a UIDocument | `manage_uitk` (`create_uxml`/`create_uss`/`write`/`edit_uxml`/`validate`, `setup_document` = UIDocument + PanelSettings + theme, `get_visual_tree`, `modify_element`, `link_stylesheet`, `render` → PNG) |
| Small edits to existing UXML/USS | `edit_script {path, oldString, newString}` (works on any text file) |
| Inspect a live panel / click it | `ui_interact {action:"find_elements", source:"uitk"}`, `click {element}`, `hit_test {x,y}`, `set_text`, `submit` |
| Controller C# | `manage_script create` / `edit_script` |
| Screenshot incl. UITK | `camera_capture {view:"game", source:"screen"}` (play mode — camera captures never contain UITK) |
| Type into a TextField of a running dev build | `unity_player_command` → `player_ui_key {name:"search", focus:true, typeText:"hello"}`, then `{key:"backspace"}` / `{key:"enter"}` (see below) |

## Recipe: new runtime screen

1. Look first: `find_project_assets {query:"t:PanelSettings"}`, `{query:"t:StyleSheet"}`,
   `{query:"t:ThemeStyleSheet"}` — reuse the project's PanelSettings and theme
   instead of creating parallel ones.
2. Write the USS first (classes the UXML will use), then the UXML that links
   it (`<Style src="project://database/Assets/UI/Main.uss"/>`). Both files
   must be complete and valid in one write — a half-written UXML fails import.
   Every `manage_uitk` write (`create_uxml`/`create_uss`/`write`/`edit_uxml`,
   and `validate`) imports synchronously and returns `validation {ok, errors,
   warnings}` (each entry `{source, message, line}`): importer errors, USS
   unknown properties with did-you-mean, plus a UXML schema check (unknown
   element types = errors, unknown attributes = warnings) that Unity itself
   skips. Malformed XML is refused; any other error is written anyway
   (`valid:false`) — fix it before moving on.
3. `manage_uitk setup_document` → create PanelSettings if none (Scale Mode *Scale With Screen
   Size*, reference resolution e.g. 1920×1080, match 0.5; it needs a Theme
   Style Sheet or built-in controls render unstyled) and a `UIDocument`
   GameObject pointing at both.
4. Controller script: query in `OnEnable` (`root.Q<Button>("playButton")`),
   register callbacks there, unregister in `OnDisable`. The visual tree is
   rebuilt when the UIDocument is re-enabled — never cache elements across
   disable/enable.
5. Verify (below).

## Conventions that keep agents out of trouble

- `name` = unique handle for `Q<T>("name")` (camelCase); `class` = styling
  (kebab-case, BEM-ish `menu__button--primary`). Style through classes
  (`AddToClassList`/`EnableInClassList`), not inline `style.*` writes, so USS
  stays the single source of truth.
- Layout is flexbox only (Yoga): `flex-direction`, `flex-grow/shrink`,
  `justify-content`, `align-items`, `%` sizes. Prefer flex-grow and % over
  fixed px so it survives aspect changes. Default `flex-direction` is
  `column`.
- USS is a CSS *subset*. Before using a property beyond box/flex/text/
  background/border/transition basics, check the USS property list
  (`unity_docs` "UIElements.IStyle" or the USS reference); Unity ignores
  unknown properties with only an import warning — `manage_uitk` surfaces it
  in `validation.warnings`.
- Asset references in USS/UXML: `url("project://database/Assets/…")` or
  `resource("…")`. Text uses TextCore font assets (`-unity-font-definition`),
  not TMP font assets.
- When a command rewrites USS or UXML on disk, finish its asset-editing batch
  and return to the Editor update loop. In a separate call, run
  `manage_editor {action:"refresh_assets", paths:[...], repairOmitted:false}`
  with the changed paths. Then use `manage_asset get_dependencies` and
  `read_console {refreshAssets:false}` to check the imported references and
  messages. This sequence also applies when `StopAssetEditing` reports a
  SourceAssetDB timestamp disagreement immediately after the write.
- For a TextField select-all shortcut, send `player_ui_key {key:"a", modifiers:"ctrl"}`
  (or `"cmd"` on macOS). An uppercase letter also presses Shift. Check
  `effectiveShortcut` in the result when diagnosing focus or selection.
- Runtime data binding (Unity 6): set `dataSource` on an element (or in
  UXML via `data-source`), bind with `data-source-path`; source properties
  need `[CreateProperty]` (Unity.Properties) to notify. `binding-path` is the
  older SerializedObject binding — editor only.
- Several UIDocuments share one panel when they use the same PanelSettings;
  `Sort Order` on PanelSettings decides which panel is on top (the
  UIDocument's own sort order, within one panel). `ui_interact` reports the
  document that OWNS a picked element (`sharedPanel` lists the others), and a
  blocker from another document as `blockedBy` + `blockedByDocument`.
  Elements under no document (dropdown popup rows on the panel root, tooltips)
  are found too, listed after the documents with paths from the panel root
  (`VisualElement.unity-base-dropdown/…`; rows are `kind:"menuItem"`).
- Element rows (`ui_interact find_elements`, `get_visual_tree`, the player's
  `player_ui_query`) share one contract: `value` = the edited value of EVERY
  field (a TextField's string, numbers, bool, the choice text; `null` when
  unset), `label` = a field's caption, `text` = the displayed text (still a
  TextField's string, for compatibility). Read edits from `value`.
- Selector paths escape names with other characters than letters, digits,
  `_`, `-` (`Button#tile\.mossy_rock`); every returned `path` (ui_interact,
  get_visual_tree, edit_uxml) works unchanged as a selector.
- Input: with the Input System, keep one EventSystem with
  `InputSystemUIInputModule` in the scene when uGUI is also present; UITK
  routes through it.

## Verify

1. Every write's `validation.ok` is true and `validation.warnings` is empty
   (or understood); re-check an edited-by-hand file with `manage_uitk
   validate`. Console since snapshot also clean (`{afterIndex, session}`).
2. Static look: `manage_uitk render` (UXML or live document → PNG) at the target
   resolution; check at 16:9 and a tall phone aspect.
3. Live: enter play mode, `wait_for Time.frameCount changed`,
   `camera_capture {view:"game", source:"screen", maxResolution:768}`.
4. Interaction: `ui_interact find_elements {source:"uitk"}` → every control
   you expect, `clickableAtCenter:true`; `click {element:"Button#playButton"}` (selector: Type, `#name`, `.class`) →
   `activated:true` (Button.clicked fired; `observed` counts the events), then
   assert the effect (`wait_for`, `reflect get_value`, console line).
   `via:"input"` sends a real Input System click — also with the editor
   unfocused; `activated:false` + `reason` when nothing reacted.
5. Regression: `visual_baseline save {name:"main-menu", view:"game",
   source:"screen"}` once, `check` after later edits.
6. Text input in a development player: `player_ui_key {name:"search",
   focus:true, typeText:"hello"}` (or `player_ui_click` the field, then
   `{typeText}` / `{key:"a"}` with no selector). Success is
   `outcome:"applied"` with `textField.valueBefore` / `valueAfter` /
   `changed:true` — `dispatched_unchanged` means the keys arrived but the value
   did not change, and `hint` says why (read-only, the field not being edited,
   full); `pending` = an `isDelayed` field whose text changed and whose value
   waits for Enter. `sentTo` / `focusedLeaf` name the field's inner text
   editor when it is being edited. Then assert the game's own reaction (its
   ChangeEvent handler: filtered lists, a status label) — never set
   `TextField.value` to get there.

## Text fields and keys (runtime panels)

- A TextField is edited by its inner `TextElement`: focusing the field
  (Tab, a click, `Focus()`) hands the focus to it, and only keys that reach
  THAT element edit the text. `focusController.focusedElement` still names
  the TextField; real input — and `player_ui_key` — goes to the innermost
  focused element. A key sent to the TextField itself (e.g. by game code or
  a test calling `field.SendEvent`) is seen by its handlers but types
  nothing.
- A player's key arrives as `KeyDown(keyCode)`, then the typed character as
  its own `KeyDown(KeyCode.None, character)`, then `KeyUp`. Editing keys
  (arrows, Home / End, Backspace, Delete) carry `EventModifiers.FunctionKey`;
  without it the text editor ignores them. A game handler that reads
  `evt.character` must accept the `KeyCode.None` event.
- Focusing or clicking into a field selects its text (`selectAllOnFocus` /
  `selectAllOnMouseUp`), so the first typed character replaces it: send
  `key:"end"` first to append (macOS text fields have no Home / End: send
  `key:"right", modifiers:"cmd"`). A field already being edited is not focused
  again: `focus:true` keeps its caret (`dispatched` says so), so select its
  text with `key:"a", modifiers:"ctrl"` (cmd on macOS) before replacing it. Enter commits and leaves editing (the
  TextField itself keeps the focus, and further keys type nothing until
  `submit:true`, a click or `focus:true`); Escape reverts the edits since the
  focus and leaves editing; Tab moves to the next control once.
- While a field is edited its editor stops the keys it handles (Escape,
  Enter, arrows, characters): a screen-level `KeyDownEvent` handler on an
  ancestor (bubble phase) does not see them — test screen shortcuts with no
  field focused.

## Pitfalls

- Elements with picking mode Ignore or `display: none` never get clicks;
  `visibility: hidden` still takes layout space. Picking mode is NOT a USS
  property: set the UXML attribute `picking-mode="Ignore"`, or
  `element.pickingMode = PickingMode.Ignore` in C# (live:
  `modify_element {set:{pickingMode:"ignore"}}`). The default is Position, so
  a transparent full-screen container swallows clicks meant for uGUI or the
  world until you set it to Ignore — `hit_test` names the blocker.
- `Q()` returns null before the document is built (Awake on another object,
  or before `UIDocument.OnEnable`) — query from the UIDocument's own
  `OnEnable` or later.
- Editing the UXML while playing rebuilds the tree and drops runtime state
  and callbacks registered by code.
- `:hover`/`:active` styles need pointer input; simulated `submit` clicks do
  not trigger hover states — don't baseline hover visuals that way.
- Editor UI (EditorWindow, custom inspectors) uses the same UXML/USS but no
  PanelSettings/UIDocument; capture it with `capture_editor_window`.
