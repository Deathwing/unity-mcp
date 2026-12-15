# Multiplayer and netcode — overview and pointers (Unity 6)

Confirm the project's networking stack before writing networked code.
`unity_multiplayer_scenario` coordinates 2–8 running development players.
Use `unity_list_players` to bind each role by PID and process start time.
Send role-specific actions, then poll a project observation marked
`ReadOnly = true` with `agree` on replicated fields. Use `tickPath` only
when the game provides a shared tick or event sequence. The game owns
matchmaking and replication. See [the scenario guide](../../../../docs/gameplay-scenarios.md).

## Choosing a stack

| Option | Package | Fits |
|---|---|---|
| Netcode for GameObjects (NGO) | `com.unity.netcode.gameobjects` | most GameObject games, co-op, small–mid player counts, host/client or dedicated server |
| Netcode for Entities | `com.unity.netcode` (+ Entities) | DOTS projects, large counts, client prediction/rollback built in |
| Multiplayer Services SDK | `com.unity.services.multiplayer` | sessions (create/join/quick-join), lobby, relay, matchmaking, distributed authority — sits on top of NGO/Entities |
| Third-party (Mirror, FishNet, Photon) | Asset Store / git | when the project already uses it — follow its docs, don't mix |

Supporting packages: `com.unity.transport` (UDP/WebSocket transport),
Multiplayer Play Mode (`com.unity.multiplayer.playmode`: the main editor
plus up to 3 virtual players, each a separate editor process), Multiplayer Tools (network profiler, simulator for
latency/packet loss).

## NGO essentials

- One `NetworkManager` in the boot scene with `UnityTransport`; every
  networked prefab has a `NetworkObject` and is registered in the Network
  Prefabs list (missing registration = spawn fails on clients).
- Spawn on the server/host: `Instantiate` → `GetComponent<NetworkObject>().Spawn()`.
  Clients never `Instantiate` networked prefabs themselves.
- State: `NetworkVariable<T>` (server-write by default) with `OnValueChanged`;
  actions: RPCs (Unity 6 / NGO 2.x unified `[Rpc(SendTo.Server)]`,
  `[Rpc(SendTo.ClientsAndHost)]`; older `[ServerRpc]`/`[ClientRpc]` still
  common). Validate every client → server request on the server.
- Ownership & authority: server-authoritative by default; `NetworkTransform`
  (server or owner authority), `NetworkAnimator`, `NetworkRigidbody`.
  Distributed authority mode (NGO 2 + Multiplayer Services) shifts authority
  to clients — a different design, decide upfront.
- Scene management through `NetworkManager.SceneManager.LoadScene` so
  clients follow.

## Agent workflow

1. Packages: `manage_packages add` the chosen stack (confirm with the user);
   `manage_packages info` for the installed version — APIs differ between
   NGO 1.x and 2.x, so `reflect get_type` / `unity_docs` before writing RPCs.
2. Prefabs: `manage_prefab edit_contents` to add `NetworkObject` /
   `NetworkTransform`; register them in the NetworkPrefabsList asset
   (`manage_scriptable_object get/set`).
3. Scripts: `NetworkBehaviour` subclasses; compile clean.
4. Local test: play mode → start host via `invoke_member call {target:"/NetworkManager",
   component:"NetworkManager", member:"StartHost"}`; `wait_for` on
   `IsListening`/connected client count. Multiplayer Play Mode adds virtual
   clients, but each virtual player is a separate editor process — the MCP
   bridge reaches ONLY the main editor (tools, `reflect`, `wait_for`,
   `capture_editor_window` all act there). Observe virtual players
   indirectly: replicated state read on the main editor's instance, or
   their logs.
5. Builds: a development build as a second client (`manage_build build`),
   then `unity_list_players` / `unity_player_command {command:"player_logs"}`
   to read the client side.
6. Dedicated server: Dedicated Server build target/profile (`manage_build`
   platform per the installed modules), `-batchmode -nographics` at runtime.

## Verify

- Console on host since snapshot: no "NetworkPrefab hash not found",
  "Trying to spawn … not registered", or ownership exceptions.
- Behaviour: state set on the server shows on clients. Run the CLIENT in
  the main editor (host in a virtual player or a dev build) so `reflect
  get_value` / `wait_for` read the client-side instance; otherwise use logs,
  or `unity_player_command` on a dev build client.
- Conditions: Network Simulator latency 100–200 ms + 1–5 % loss; movement
  must stay playable.

## Pitfalls

- Logic in `Start`/`Awake` instead of `OnNetworkSpawn` runs before the
  network state exists.
- `NetworkVariable` writes from a client throw (permission) — use an RPC.
- Sending RPCs every frame for continuous values; use NetworkVariables /
  NetworkTransform with thresholds.
- Physics on clients fighting server state — kinematic on non-authority
  instances.
- Web builds need the WebSocket transport option.
- Services (Relay, Lobby, Sessions) need a Unity Cloud project link and
  `UnityServices.InitializeAsync()` + sign-in before use; credentials are the
  user's — never invent project ids.
