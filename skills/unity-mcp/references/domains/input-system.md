# Input System (com.unity.inputsystem) — Unity 6

## First: which input backend is active?

`simulate_input {action:"status"}` reports Active Input Handling, devices,
and whether injection can reach game code. `manage_project_settings get
{category:"player", filter:"activeInputHandler"}`: 0 = old Input Manager, 1 =
Input System, 2 = both. Changing it needs an editor restart (the user must
approve; a modal asks). Legacy `Input.GetKey` cannot be driven by
`simulate_input` — port the code or test it another way.

## Tools

| Need | Call |
|---|---|
| Install | `manage_packages add {packageId:"com.unity.inputsystem"}` |
| Action asset (`.inputactions` JSON) | It is JSON text: read with `find_in_file` or your file tools, change with `edit_script` (keep `id`s unique GUIDs), then `manage_asset import {path}` |
| Project-wide actions (Unity 6) | `run_command` reading `UnityEngine.InputSystem.InputSystem.actions`; the asset is set in Project Settings › Input System Package |
| PlayerInput / UI module | `manage_gameobject add_component {componentType:"UnityEngine.InputSystem.PlayerInput"}` / `"UnityEngine.InputSystem.UI.InputSystemUIInputModule"` |
| Drive input in play mode | `simulate_input key_press {key:"Space", holdFrames:2}`, `combo`, `type_text`, `mouse_click {x,y,space:"image"}`, `mouse_drag`, `touch_tap`, `gamepad {stick:"left", x:0, y:1, holdMs:500}` (triggers: `{trigger:"right", value:1}`) |
| Record and replay a real session | `simulate_input record_start` → play by hand → `record_stop` → `replay` |

## Recipe: player controls

1. Actions: one map per context (`Player`, `UI`, `Vehicle`); actions typed
   (`Move` Value/Vector2, `Jump` Button, `Look` Value/Vector2 delta). Bind
   keyboard composite WASD + arrows, gamepad left stick, plus touch if mobile.
   Control schemes (KeyboardMouse, Gamepad, Touch) for PlayerInput device
   pairing.
2. Code: either a generated C# class (*Generate C# Class* on the asset →
   `controls.Player.Jump.performed += …`, `Enable()`/`Disable()` in
   `OnEnable`/`OnDisable`), or `PlayerInput` with *Invoke Unity Events* /
   *Send Messages* (`OnJump(InputValue v)`), or project-wide actions
   (`InputSystem.actions.FindAction("Player/Jump")`). Pick ONE style per
   project.
3. Read continuous values in `Update` (`move.ReadValue<Vector2>()`); use
   `WasPressedThisFrame()` for edge-triggered buttons when polling.
4. UI: the EventSystem uses `InputSystemUIInputModule` with the `UI` map;
   a `StandaloneInputModule` left over from a template does nothing / throws
   under handling = Input System.
5. Map switching: `playerInput.SwitchCurrentActionMap("UI")` on pause; an
   action map that stays enabled keeps firing gameplay behind a menu.

## Verify

1. `simulate_input status` → injection available; devices present.
2. Enter play mode, `wait_for Time.frameCount changed`, snapshot console.
3. `simulate_input key_press {key:"Space"}` → assert the effect with
   `wait_for {condition:{findType:"Game.PlayerController", member:"IsGrounded", value:false}, timeoutSeconds:2}`
   or a tagged log since the snapshot.
4. Movement: `key_down {key:"W"}` → `wait_for` position changed →
   `key_up` (or `release_all`); `record` for a visual trace.
5. UI via input: `ui_interact click` (pointer through the EventSystem) or
   `simulate_input mouse_click {target}`; for gamepad navigation send
   `gamepad {button:"buttonSouth"}` and check selection.
6. Always `simulate_input release_all` before stopping play mode.

## Pitfalls

- Actions never fire: the action/map is not `Enable()`d (generated class or
  manual), or `PlayerInput` disabled the map for another control scheme.
- `performed` on a Value action fires on every change, not once — use
  Button type or `started`/`canceled` semantics deliberately.
- Interactions (Hold, Tap, MultiTap) change when `performed` fires; a Hold
  on Jump makes tap-jumps vanish. Use `holdFrames`/`holdMs` long enough in
  tests.
- Background behaviour: Project Settings › Input System › *Background
  Behavior* / *Play Mode Input Behavior* decide whether input reaches an
  unfocused Game view. `simulate_input` injects regardless (also into UI
  Toolkit's own event system, which otherwise drops input while the editor
  is unfocused — `uitkRouting`), but real devices may be ignored while the
  editor is unfocused.
- Device ownership: a virtual device is `Keyboard.current` / `Mouse.current`
  only until a physical one sends an event. Results report `ownership`; a
  takeover during a hold adds `takeovers` + `ownershipWarning` (game code
  reading `.current` saw the input end). In a development player
  `player_input {exclusive:true}` disables the physical devices for the session.
- Direction swaps in a development player: `player_input {action:"keys_set",
  keys:["d"]}` replaces the whole held set in one keyboard state event (A
  released and D pressed in the same input update, so actions bound to both
  see one frame with the new state); `steps` sequences up to 32 held sets,
  each acknowledged by `ackFrame` + `readback`. Gameplay still reads it
  through its own actions — no binding or device-routing change.
- If adding virtual devices triggers `Could not find active control after binding resolution`,
  check the Input System version and pointer binding order. On Unity 2022.3.62f2
  with Input System 1.7.0, an active second mouse binding reproduced the assertion
  without MCP. The same exercise passed with 1.14.2. Verify in a disposable
  project before changing a game's dependencies or controls.
- Several devices on one Value action: conflict resolution keeps the most
  actuated control, and two mice on `<Pointer>/position` compete by distance
  from the bottom-left corner. In a development player
  `player_input_actions {actions:["Gameplay/Point"]}` shows `activeControl`
  (and `virtual` for unity-mcp's own device). Make a pointer-position action
  `PassThrough` (as the Input System's own `UI/Point`): it bypasses conflict
  resolution and follows whichever pointer changed last. Restricting the
  map's `devices` also works, but a list taken at startup shuts out devices
  added later (unity-mcp's virtual mouse included). `player_input
  {exclusive:true}` settles it for a test session without touching the
  game: physical pointers are hard-reset (position included) as they are
  disabled, so their stale positions stop competing, and the virtual
  pointer drives pointer actions from the next input update (until then,
  for the rest of the frame exclusive starts in, pointer positions read
  (0,0): pass-through actions such as `UI/Point` carry it, Value ones such
  as `Point` have no driving control). It is refused with `INPUT_HELD` while a
  virtual mouse button is held (the resets would end that press:
  `mouse_up` first). When the session ends they come back from their
  default state until their next real event.
- Adding or removing a device mid-gesture: every enabled action map that can
  use it re-resolves its bindings (`InputActionState.OnDeviceChange`), and an
  action in progress comes back in its phase but not pressed — a held Button
  action reads `IsPressed()` false with no release edge, a held composite
  Value action reads (0,0) until the next input update. A bindings change
  (an override, a binding mask) re-resolves fully instead: actions in
  progress are cancelled and start again from Waiting. Removing the pointer
  that drives a pointer action (a `<Pointer>/position` `Point`) leaves it
  reading (0,0) from no device for one frame: `player_input`'s `release_all`
  and idle release remove its virtual mouse that way (`release_all
  {removeDevices:false}` avoids it there).
  `player_input` adds its virtual keyboard and mouse together before anything
  is pressed, and a timed hold reports `INPUT_OVERRIDDEN`
  (`cause:"bindingsReResolved"`) when the game's actions re-resolve bindings
  while it holds (a `VirtualMouseInput`, a device plugged in, a rebinding
  menu, a `PlayerInput` switching control schemes), or `cause:"deviceRemoved"`
  when game code removes the held virtual device itself (the input went with
  it). Any action's re-resolve counts, also one not bound to the held input:
  `player_input_actions` shows whether the held action still reads it.
- `PlayerInput` with control schemes that switches them on its own (single
  player, the default) pairs the devices of the first scheme that fits the
  unpaired device just used, picking unpaired devices before the ones it
  had. unity-mcp's virtual keyboard and mouse join a session together, so
  the first virtual input pairs both: pointer actions read the virtual
  pointer ((0,0) until a mouse call moves it), and the next physical input
  (a key, the cursor moving over the window) switches back to the physical
  devices — held virtual keys then stop reaching the actions with no
  `.current` takeover. `player_input_actions` shows the pairing in
  `restrictedToDevices`; `player_input {exclusive:true}` disables the
  physical devices for the session, so nothing switches back.
- Editing the `.inputactions` JSON by hand: keep `id` fields unique and
  `bindings[].action` names matching; reimport and read the console.
- Rebinding UI: persist overrides with `SaveBindingOverridesAsJson`;
  without it rebinds vanish on restart.
- Mixing old `Input.*` calls with handling = Input System throws
  `InvalidOperationException` at runtime — search with `find_in_file
  {pattern:"Input\\.Get", filePattern:"*.cs"}`.
