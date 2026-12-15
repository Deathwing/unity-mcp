# Dev Player builds — the runtime bridge

Read this before the first `unity_list_players` or `unity_player_command`
call to a running development build.

Development builds embed a loopback-only PlayerBridge (never in release).
`unity_list_players` lists every running player process (playerId, pid,
port, product, commands); `unity_player_command {command, params, pid |
playerId}` runs one — with two copies of a build running, `product` alone is
`AMBIGUOUS_PLAYER` (launch with `-mcpPlayerId host` for stable ids).
Every record is verified: `state` live | unresponsive | unreachable;
pid-reused, replaced or heartbeat-lost records move to `stalePlayers` (files
pruned; dead-pid files are pruned silently at scan; a port answering with
another token is listed, file kept), and a command to one fails
`PLAYER_STALE` with nothing sent. `PLAYER_COMMAND_OUTCOME_UNKNOWN`
= sent, no result: check the game state before re-sending (`player_input`
`status` lists a call still running in `runningCalls`). Every answer
carries `timing` — `server` (scanMs, verifyMs, processLookupMs, connectMs,
handshakeMs, roundtripMs, transportMs, totalMs) and `player` (queuedMs,
runMs, startFrame / endFrame / frames, settleFrames, serializeMs,
startRealtime; older builds send no `player` part, so no `transportMs`) —
so a slow call names its layer.
Built-ins: `player_info`, `player_logs` (`count`, `afterSeq`, `types`),
`player_inspect` (scene, path, component and explicitly exposed game fields),
`player_network_status` (opt-in channels and traffic counters), `player_network`
(use `unity_network_simulation` to apply and restore a temporary profile),
`player_ui_query` / `player_ui_click` (UI Toolkit,
panel overlays such as dropdown rows included; `mode`
auto|pointer|click|submit, outcome observed|dispatched|not_delivered,
`deliveredTo`; returned paths work as `element`; `value` = every field's edited
value, a TextField's included), `player_ui_scroll` (wheel under any input
module: a UI Toolkit ScrollView by `element`, a uGUI ScrollRect by
`gameObject` path / name, or `x`/`y` where the EventSystem's topmost hit picks
one route; `moved`, `atLimit`), `player_ui_key` (UI keys,
Tab / navigate, submit, text — what virtual devices never reach; keys go to
the innermost focused element, a TextField's text editor; `typeText` types a
string, `outcome:"applied"` only when the field's value changed,
`dispatched_unchanged` + `hint` when it did not; `focus:true` on a field
already being edited keeps its caret — `key:"a", modifiers:"ctrl"` (`"cmd"`
on macOS) selects its text),
`player_ui_pointer` (hover, drag), `player_input` (Input System keys / mouse /
wheel / drag for GAME input, works in an unfocused window — device readback
only, and a StandaloneInputModule UI never sees it: check `uiInputRoute` /
`uiRoute`; `holdMs`, `exclusive:true` against physical-device takeovers
(`INPUT_INTERRUPTED`; physical pointers are reset as they are disabled, so
pointer actions follow the virtual pointer; refused with `INPUT_HELD` while a
virtual mouse button is held); `keys_set {keys}` replaces the whole held key set
in one state event — a direction swap is one call — or `{steps}` a short
acknowledged sequence; one call at a time per device: another key call
while a hold or sequence runs is refused with `INPUT_BUSY` (retryable: send
it after the reply, or `release_all` to interrupt), and a hold whose input
something else changed — or held while the game's actions re-resolved their
bindings, possibly other actions' — stops with `INPUT_OVERRIDDEN`; both
virtual devices join before anything is pressed, since a device joining
mid-hold breaks the game's actions (a `PlayerInput` that switches control
schemes on its own then pairs both, and physical input switches it back:
`exclusive:true` prevents that); `release_all`), `player_input_actions` (read-only:
what game code reading the named InputActions gets — phase, value,
activeControl / device, frame edges — beside raw device state, a fresh UI hit test and the game's
`PlayerDiagnostics` projections; `observeFrames`), `player_capture`
(composed frame; the window must be visible, not focused),
`player_capture_burst` (bounded screenshot series + per-frame telemetry for
short phases). Project commands: `[MCPPlayerCommand("name")]` on a
`static object M(Dictionary<string,object> args)` is auto-discovered; it may
return a Dictionary, an anonymous object or DTO (sent as JSON fields, `uint`
counters as numbers) or a `Task<T>`. It runs and its result becomes JSON on
the main thread (a result that still cannot: `PLAYER_RESULT_NOT_SERIALIZABLE`,
the command did run); a throw reports `exceptionType` / `exceptionChain`.
`ReadOnly = true` lets captures sample it as same-frame `telemetry`.
Details: [domains/playtesting.md](domains/playtesting.md).
