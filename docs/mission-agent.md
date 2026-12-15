# Play toward a mission goal

Use `unity_play_agent` with `mode: "mission"` to drive a specific development player through a finite set of approved game actions. Choose the player's `pid` and `processStartedAt` from `unity_list_players` and supply the game adapter's prefix. This example lets the harbor agent choose either crossing.

```json
{
  "mode": "mission",
  "pid": 1234,
  "processStartedAt": "2026-12-13T10:20:30.0000000Z",
  "adapter": "ferry",
  "allowedActions": [
    "pick_up", "install_crane", "remove_crane",
    "walk_cliff", "walk_dock", "install_beacon", "signal_ferry"
  ],
  "policy": "cautious",
  "seed": 17,
  "maxSteps": 16,
  "timeoutMs": 30000
}
```

By default the agent starts from the current save and uses the game's goal. To stop after recovering the cell and lowering the gangway, add `"goal": [{"key":"battery","value":"pack"},{"key":"gangway","value":"lowered"}]`. Use `restart: true` only for an authorized reset. For repeated trials, launch the game with an isolated development save profile and use an adapter whose restart resets that profile or its in-memory state. The runner records the initial observed save and, for an authorized restart, the previous checkpoint.

| Policy | How it chooses |
| --- | --- |
| `fast` | Minimize total game ticks within the mission deadline and step limit. |
| `cautious` | Minimize total declared risk, then total ticks. |
| `exploratory` | Assign each action a reproducible positive cost from its ID, tick cost and seed. Changing the seed varies route choices. |

The planner models each resource location as a single finite-domain fact. It applies all of an action's changes together and rejects forbidden fact combinations. An action can require a named actor. A cooperative game can expose its actors' eligible actions in one adapter. Their actions execute sequentially against the shared sequence number.

### Connect a game

In the Unity Editor, choose **Tools → Unity MCP → Missions → Create Player Adapter**, enter the game prefix and select **Create adapter script**. This creates a new `Assets/UnityMCPMissionAdapters/MissionAdapter_<prefix>.cs`. The generator checks loaded command names and preserves existing scripts and metadata.

Attach the generated component to the same GameObject as the mission's `MissionRunner`. Populate **Allowed Actions** with declared action IDs, and **Allowed Actors** with the named actors that this development session may control. Leave **Allow Restart** off for a session whose state must be preserved. Set the component's `Busy` property during game transitions.

For example, an observatory mission can give `sign_out` to the keeper, `mount` to the optician and `open_dome` and `expose` to the operator. Generate prefix `observatory`, approve those four IDs on the component and run **Test Mission Adapter** from its component context menu. The generated test opens an isolated session from the assigned definition, checks fingerprint and sequence rejection, applies one eligible action, rejects its duplicate and round-trips the resulting checkpoint. Build a development player, then pass the same four approved IDs to `unity_play_agent` with `adapter: "observatory"` and a goal of `[{"key":"image","value":"recorded"}]`. A live call requires exactly one enabled adapter with that prefix in a loaded scene.

Register two custom development-player commands using the same prefix. The game owns authoritative action execution, actor authorization and save validation. The host checks both its caller-supplied action list and the player's advertised command metadata. The showcase includes a working implementation in [FerryCommands.cs](../showcase/Assets/Ferry/FerryCommands.cs).

| Command | Input | Successful output |
| --- | --- | --- |
| `<adapter>_inspect` | `{}` | `{success:true,rules,save,won,available,busy,generation,capabilities}`. Declare `ReadOnly = true`. Return JSON objects for rules and save. `available` contains currently eligible action IDs. |
| `<adapter>_step` | `{action,actor,expectedSequence,fingerprint,generation}` | `{success:true}`. Check the current generation, rules fingerprint, sequence, authorized action and actor, and prerequisites immediately before applying. While the action settles, report `busy:true`. |
| `<adapter>_restart` (optional) | `{seed}` | `{success:true}`. Reset the authorized development session to its valid sequence-zero save. |

`generation` is a fresh 32-character lowercase hexadecimal nonce for each new session and successful restore. Expose `MissionRunner.Generation` and keep the nonce out of durable saves. A delayed step from before restart or restore must fail even when the sequence and fingerprint match. The runner stops if the generation changes unexpectedly.

Publish `capabilities` as `{"actions":["pick_up","install_crane"],"actors":[""]}`, using your complete set of permitted action IDs and actor IDs for the generation. The empty string permits unassigned actions. Include authorized actions that can become available later. Every branch of the search uses these permissions together with the caller's `allowedActions`. Older adapters need both fields before a runner can send a step. Update project-owned adapters and rebuild the development player.

Rules and saves follow [MissionSession.cs](../unity-plugin/Runtime/Missions/MissionSession.cs). See [LastFerry.json](../showcase/Assets/Ferry/LastFerry.json) for the complete data format. Each read must identify the same rules fingerprint and include a value for every fact. The current observable state and rule constraints must agree. The runner polls only inspection while the game is busy. After a step it checks the observed sequence, tick and every fact against the predicted transition.

### Read the result

`won` confirms the game's victory condition. `goal_reached` confirms a custom objective. `stuck` means the planner exhausted the routes from the observed state under the approved actions, live availability and mission deadline. `planner_budget` and `step_budget` report bounded searches. `timeout` reports an elapsed wall-clock deadline. `diverged` reports a mismatch between the predicted and observed transition. An interruption after dispatch preserves the pending action.

Each connected run writes a new `mission.json` under `Library/UnityMCP/Journeys/run-*`. It includes the rules fingerprint, player identity, policy, seed, initial state, action and actor sequence, elapsed times, visited-state count and observed saves. A differing or missing resource location appears in `differences`. The failing prefix ends at the first discrepancy. Use its last verified save and the pending input to reproduce the failure on an isolated profile. The recording holds at most 65 frames. The default step limit is 32 and the maximum is 64.

Run `node --import tsx --test src/mission-agent.test.ts` from the package to exercise the adapter contract with 100 isolated seeded ferry trials and a cooperative keycard mission. These tests use an in-process player transport fixture. Live verification requires rebuilding the development player with its game adapter and using the rebuilt server.
