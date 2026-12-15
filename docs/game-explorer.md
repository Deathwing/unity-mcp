# Learn gameplay routes in a development player

Use `unity_game_explorer` to investigate a playable development build. You can survey the scene, measure movement and [test a possible prerequisite](#test-a-possible-prerequisite) against an observable game outcome without writing an adapter. To inspect inventory, expose decisions or learn routes across runs, [add a game adapter](#expose-a-game-adapter). For visible menu controls see [menu exploration](exploration.md).

## Explore without an adapter

Rebuild with the current runtime package. Take `pid` and `processStartedAt` from `unity_list_players` and call `unity_game_explorer` with those identifiers and `"world":{}`. This sends no input. With no custom adapter, the explorer also uses this survey by default when the player exposes `player_world`.

Inspect `current` for likely actors and destinations. Names, tags, controllers and physics components provide clues to the roles of active objects outside the UI. A role is a guess. Check `complete` and omitted counts. The scan visits at most 12,000 transforms. Supply `world.scene` to narrow the search to one loaded scene.

### Find a destination automatically

Use `"world":{"auto":true}` to inspect the proposed actor and goal without input. Review `actor`, `destination`, their paths, positions and `evidence`. The selection uses active scene objects and runs again before every key. An actor can have the Player tag, a supported controller or a name like Hero. The Finish tag and words such as Exit, Goal, Gate or Beacon identify possible destinations. The player separates words in names like NorthGate. A hazard name like SpikeGate excludes that object from automatic goal selection.

For movement, use a **disposable save** and list only keys safe to try anywhere in the fixture. The following request asks the explorer to find its own route to one goal. Replace the player identifiers.

```json
{
  "pid": 12040,
  "processStartedAt": "2026-01-01T10:00:00.0000000Z",
  "world": {
    "auto": true,
    "keys": ["d", "w", "s", "a"],
    "holdFrames": 2,
    "radius": 0.25
  },
  "maxActions": 26,
  "settleMs": 120
}
```

By default the objective is `goal`. For a route to a gem and then an exit, add `"objectives":["pickup","goal"]` inside `world`. Either role can appear once. The explorer checks every requested role before sending any input. The actor and each destination must be unique and in the same scene. A planned waypoint must remain present while proximity is verified. For a pickup that disappears on contact, use `verify` with a single goal instead.

If several objects qualify, inspect `current.actorCandidates` and `current.destinationCandidates`. Each shows up to four matches. Counts cover the full scan even when candidates are omitted. Supply an exact `actor` with `auto:true` to disambiguate the actor. To pick a specific destination, omit `auto` and `objectives` and use both paths.

### Choose exact paths

Copy paths from the survey, including escapes for `~` and `/` inside a name. For example, if the survey found a courier and a gate, try this request with your own player identifiers.

```json
{
  "pid": 12040,
  "processStartedAt": "2026-01-01T10:00:00.0000000Z",
  "world": {
    "actor": "/Courier",
    "destination": "/NorthGate",
    "keys": ["w", "d"],
    "holdFrames": 3,
    "radius": 0.25
  },
  "maxActions": 12,
  "settleMs": 150
}
```

### Test a possible prerequisite

Suppose a puzzle has a gate. The HUD shows a panel called Resolved only when the game accepts a solution. You know the panel path but don't know what opens the gate. First survey with `"world":{"auto":true,"verify":{"path":"/HUD/Resolved","active":true}}`. Check `current.verification` and `current.interactionCandidates`. This sends no input. To run a trial on a disposable save, send the following request with the correct identifiers and approved keys.

```json
{
  "pid": 12040,
  "processStartedAt": "2026-01-01T10:00:00.0000000Z",
  "world": {
    "auto": true,
    "verify": {"path": "/HUD/Resolved", "active": true},
    "keys": ["d", "w", "s", "a"],
    "radius": 0.25,
    "holdFrames": 2
  },
  "maxActions": 26,
  "settleMs": 120
}
```

Choose a **persistent, unique GameObject** in the actor's scene. The player reads `activeInHierarchy`, including for an initially inactive UI panel. A disabled Image component alone does not affect that flag. Use `active:false` for a marker that switches off on success. A missing, replaced or duplicated marker invalidates the run. The scan includes inactive branches when checking a marker. Keep the actor and goal present throughout. You can substitute exact actor and destination paths for `auto:true`. Omit `objectives`.

1. The explorer checks the marker before movement. If it already matches, the run stops with `outcome_already_present` and no key presses.
2. The explorer approaches the goal first. Two observations can suggest a prerequisite. The actor reaches the goal without the requested change, or a move predicted to enter the goal leaves the actor stationary. A wall could explain the latter.
3. If one active object looks like a pickup or switch, the explorer can try visiting it and returning to the goal once. Name clues include Key, Gem, Lever and Switch. By default, multiple candidates block input. A disappearing candidate or a change in its number of active direct children is accepted only after a move within the configured radius of that candidate. These observations cannot establish an inventory change. The explorer sends only permitted movement keys. It never invokes a switch or modifies game state directly.
4. The player checks the requested transition twice without further input. Read `verification.events` for the sequence, including the first attempt, candidate changes, retry and marker transition. In this mode `reached:true` and `reason:"outcome_verified"` require the observed transition. The objective row separately reports physical proximity. A successful tool call can still return `outcome_unverified`, `no_progress` or `action_limit`.

`verification.hypothesis` appears when a candidate was selected. Confidence starts at `speculative`. When routes have equal cost, the explorer favors a return to the original entry position. A successful retry at the goal gets `paired_observation` when the same key from the same position worked after an observed candidate change, otherwise `weak_association`. One run cannot establish necessity or causality. A timer or hidden state could explain the result. Inspect the game's own rules before treating the object as required.

The replay checks the marker and candidate at each step, including any disappearance and both confirmation reads. A negative trial can replay successfully by reproducing failure. Reset the original objects in place for replay. If consuming an item destroys it, a newly spawned replacement will have a different ID and fail the identity check.

#### Try several prerequisites in one run

Set `verify.maxCandidates` to 2, 3 or 4 to allow that many active pickups and switches in total. Start with a survey without `keys`. Check the paths, positions and roles in `current.verification.candidates`. Use a rebuilt development player that returns `candidatesHash`. For example, after checking the survey, use the following movement settings with the correct player identifiers.

```json
{
  "world": {
    "auto": true,
    "verify": {"path": "/HUD/Resolved", "active": true, "maxCandidates": 2},
    "keys": ["d", "w", "s", "a"],
    "radius": 0.25,
    "holdFrames": 2
  },
  "maxActions": 30,
  "settleMs": 80
}
```

After an unsuccessful goal attempt the explorer tries the nearest unvisited candidate, breaking distance ties by path. It retries the goal after each visit. An unchanged candidate becomes eligible again only after a visible change at another candidate. For example, an inert switch can get a second visit after a key disappears. `verification.hypotheses` records each trial in order, including the candidate ID, whether this was a revisit, IDs of previously changed objects in `afterChanges`, observable changes and retry status. `verification.hypothesis` shows the latest trial. Earlier unsuccessful trials remain speculative even if the final retry succeeds.

Keep the goal and all candidate centers more than twice the radius apart. Each candidate must have a unique ID and path, stationary position and stable direct children. A switch may swap which children are active, even if the active count stays the same. Only the selected candidate may disappear or change indicators, and only on a move ending within its radius. Unexpected changes, newly spawned candidates and incomplete or over-limit lists stop input. The planner avoids predicted landings on other candidates, but unknown movement can still touch one. It cannot exhaustively test permutations or restore consumed items.

All visits share one action budget. The replay stores initial candidate details and checks a SHA-256 digest covering all candidate identities, positions and child states on every survey, along with the exact marker. If another press and both outcome checks might exceed the 64 KiB replay limit, `replay_limit` stops movement and preserves a replay of the completed prefix.

#### Compare a route with and without each visit

Use this only on a disposable, deterministic fixture where **R resets the puzzle in place**. Check what R does in the game first. It must restore the actor, goal, marker, pickups and switch indicators with the original identities and exact positions. Deactivate consumed objects and reactivate them on reset. Destroying and recreating them breaks the identity check. The explorer cannot inspect hidden inventory, clocks or randomness.

Set `verify.compare` to explicitly authorize additional trials. Here is an example with two candidates. Supply the correct player identifiers. Without `keys` this remains a survey. R is reserved for these resets and cannot be a movement key.

```json
{
  "world": {
    "auto": true,
    "verify": {
      "path": "/HUD/Resolved",
      "active": true,
      "maxCandidates": 2,
      "compare": {"resetKey": "r", "maxActions": 90}
    },
    "keys": ["d", "w", "s", "a"],
    "radius": 0.25,
    "holdFrames": 2
  },
  "maxActions": 30,
  "settleMs": 80,
  "timeoutMs": 180000
}
```

The top-level `maxActions` covers discovery. The required `compare.maxActions` allows 1–155 additional presses including resets. One timeout covers everything. If the planned comparison exceeds this extra budget, no reset is sent. Check `comparison.requiredActions` and `comparison.reason`. Top-level `actions` includes all attempted presses, while `moves`, `reached` and `verification` describe discovery.

After a verified goal entry, the explorer removes all round trips to one candidate at a time. Each trip must return to the same entry position without touching another candidate. The remaining route must avoid the omitted object. The explorer keeps every goal attempt, checks the baseline after each reset and compares the same final key from the same position. Both successful and unsuccessful outcomes require two matching observations. Finally it repeats the full successful route. If that control fails, no candidate gets a verdict.

Read `comparison.candidates` and `comparison.full`. Each completed trial records the movement keys, final approach, outcome, marker and replay file.

| Verdict | Observation |
|---|---|
| `optional_on_tested_route` | Goal entry and the requested marker transition still occurred after skipping this candidate. |
| `required_on_tested_route` | The same final attempt without this visit lacked the marker transition. The complete route succeeded again. |
| `inconclusive` | The visit could not be isolated, a guard failed, or there was insufficient comparable evidence. |

A skipped key may also leave a retained switch inert. See `differences` for changes that failed to recur on a retained visit. The comparison measures the effect of skipping a trip, including its timing and downstream effects. It cannot establish a game's general rule or tell whether multiple individually optional trips can all be skipped together.

To reproduce the sequence, reset to the original baseline and replay the discovery `scenarioPath`. Then replay the candidate `scenarioPath` files in returned order followed by `comparison.full.scenarioPath`. Each comparison file checks the preceding end state and **includes its own R press**. Review each file before replay. An uncertain input stops the run and is never automatically retried.

### Remember a world across player restarts

Use the same development build and a reproducible starting state. Survey the intended outcome and positions first. The following settings create a local map. Supply the process identifiers and authorize only movement keys that are safe for this game.

```json
{
  "world": {
    "memory": true,
    "auto": true,
    "verify": {"path": "/PuzzleSolved", "active": true, "maxCandidates": 2},
    "keys": ["d", "w", "s", "a"],
    "radius": 0.25,
    "holdFrames": 2
  },
  "maxActions": 30
}
```

In the next fresh process replace `"memory": true` with `"memory": {"path": "<returned memoryPath>"}`. Keep the file inside the project. Give the new process identity and authorize keys again. A survey without keys sends no input. Movement requires an explicit `verify` marker, a player with landmark evidence and a nonzero build GUID. Top-level `memoryPath` as an input remains specific to game adapters.

The map includes starting landmarks, measured key effects, up to 64 movement edges, trial hypotheses and the previous outcome. It excludes process credentials, object IDs, key permissions and reset authority. The new survey must match the build, scene, paths, roles, starting positions, indicator patterns, marker state, requested outcome, radius and hold duration. Structural fingerprints check component types, layer, tag and direct child names. Identical replacements across launches can be indistinguishable. During a run the explorer pins live identities again.

Remembered movement guides predictions until each key is measured again. Blocked edges cost more in the same position, objective and candidate state. A previously verified sequence can prioritize changed candidates after a failed goal attempt. The explorer still checks the current outcome twice. It discards conflicting edges, reports `memory.conflicts` and writes a new `memoryPath` on completion. Compare `actions`, `memory.confirmedEffects` and `verification.events` between runs. The separate `scenarioPath` retains strict live IDs for same-player replay.

An incompatible baseline or missing authorization for a previously used movement key stops input. Survey again and use `memory:true` to start fresh. Never assume a remembered route proves that a key is safe to press or that a prior success will recur.

### How the route is chosen

Enable the Input System and keep other input idle. Choose from `w`, `a`, `s`, `d`, `upArrow`, `downArrow`, `leftArrow`, `rightArrow`. The explorer tries a permitted key, measures displacement and plans again. A blocked key is remembered at that position. The same key can work after a sidestep. The planner searches visited positions for untried moves, weighing the predicted distance to the objective against the cost of returning to that position. It can move away from the goal or retrace steps to leave a dead end. It skips new predicted positions more than four measured strides beyond the closest distance seen in the current stage.

Opposite keys can suggest reverse moves before both directions have been measured. A probe can activate gameplay, overshoot or encounter hazards. Hazard names are clues only. The route has no collision map. Use stable decision points and discrete steps. The player checks virtual devices before each press and verifies press and release. Ambiguous paths, incomplete scans, paused play, object replacement, unconfirmed input and new player errors stop exploration. Inspect the game before retrying.

Read `objectives`, `moves`, `reason` and `reached`. Each move shows the strategy, prediction source, observed positions, displacement and zero-based stage. `blocked` counts negligible displacements, `detours` counts moves that increased the distance, and `backtracks` counts moves toward previously observed positions. The action budget covers all stages. A completed run can stop at `action_limit` or `no_progress`. Without `verify`, `within_radius` establishes proximity to each objective in order. Check game state separately for victory.

After resetting the fixture in place, run `scenarioPath` with `unity_gameplay_scenario` on the same player to check identities, positions and input observations again. Recreating the scene objects invalidates the recorded IDs. An `attemptPath` records a planned input before dispatch and may contain a step that never ran.

### Reproduce a short movement test

In an empty disposable 3D scene, create a cube named `Courier` at the origin, give it the `Player` tag and put a second object named `NorthGate` at (3, 0, 0). Leave both at the scene root. Enable the Input System package. Attach this script as `Courier.cs` to the cube, save the scene and run a development build. This small controller has no MCP dependencies.

```csharp
using UnityEngine;
using UnityEngine.InputSystem;

public sealed class Courier : MonoBehaviour
{
    void Update()
    {
        var keyboard = Keyboard.current;
        if (keyboard == null) return;
        if (keyboard.dKey.wasPressedThisFrame) transform.position += Vector3.right;
        if (keyboard.aKey.wasPressedThisFrame) transform.position += Vector3.left;
        if (keyboard.rKey.wasPressedThisFrame) transform.position = Vector3.zero;
    }
}
```

Survey first and verify the actor. Run the request above. W should leave the distance at 3. Three presses of D should produce 2, 1 and 0. Check `reached:true`. Press R once to reset and wait for the next update. Verify that the actor is back at the origin before replay. World exploration defaults to a 120 ms wait after each press.

## Try a complete example

Copy [GameExplorerFixture.cs](../examples/game-explorer/GameExplorerFixture.cs) into the Assets folder of a disposable Unity project with the Editor package installed. Attach it to one active object in the starting scene. Save the scene and build and run a development player. The example is a small in-memory puzzle with a gate, cellar and key. All interaction is through commands.

Find the process with `unity_list_players` and substitute its real identifiers below. Call `unity_game_explorer` once with just those identifiers to see the blocked gate. Then permit the four moves.

```json
{
  "pid": 12040,
  "processStartedAt": "2026-01-01T10:00:00.0000000Z",
  "observation": "adventure_view",
  "allowedActions": ["try_gate", "visit_cellar", "take_key", "climb_stairs"],
  "goal": "escaped",
  "settleMs": 30
}
```

The first attempt at the gate leaves the state unchanged. The explorer finds the key and escapes in five actions. Call `adventure_reset` through `unity_player_command`, then repeat the same request with the returned `memoryPath`. The learned route takes four actions. Reset again and replay the second run's `scenarioPath` with `unity_gameplay_scenario`, the same player identifiers and the same four allowed actions. Read `adventure_view` and check for `garden_key`. Keep the reset command out of the exploration allowlist.

## Expose a game adapter

Add [custom player commands](custom-tools.md#player-commands) to your project and rebuild the development player. Use a disposable save and a trusted build. The bridge relies on the project to implement read-only commands without side effects and to enforce each action's preconditions at execution time.

For example, suppose your game has a `Puzzle` class that owns a room, key and gate. Adapt the calls below to your game. Use a stable state identifier that distinguishes anything that affects the next decision, including inventory. Omit timestamps and frame counters.

```csharp
#if UNITY_EDITOR || DEVELOPMENT_BUILD
using UnityMCP.Runtime;
using System.Collections.Generic;

public static class PuzzleCommands
{
    [MCPPlayerCommand("puzzle_view", ReadOnly = true, Description = "[game-explorer] Gate puzzle")]
    static object View(Dictionary<string, object> args)
    {
        var actions = new List<string>();
        if (Puzzle.CanTakeKey) actions.Add("take_key");
        if (Puzzle.CanOpenGate) actions.Add("open_gate");
        return new Dictionary<string, object>
        {
            { "state", Puzzle.Room + (Puzzle.HasKey ? "_key" : "") },
            { "actions", actions },
            { "goals", Puzzle.Escaped ? new[] { "escaped" } : new string[0] },
            { "blockers", Puzzle.GateLocked ? new[] { "Gate needs key" } : new string[0] }
        };
    }

    [MCPPlayerCommand("take_key")]
    static object TakeKey(Dictionary<string, object> args)
    {
        if (Puzzle.CanTakeKey) Puzzle.TakeKey();
        return View(args);
    }

    [MCPPlayerCommand("open_gate")]
    static object OpenGate(Dictionary<string, object> args)
    {
        if (Puzzle.CanOpenGate) Puzzle.OpenGate();
        return View(args);
    }
}
#endif
```

The observation returns exactly these fields. Keep array ordering stable.

| Field | Meaning |
| --- | --- |
| `state` | Required state identifier, such as `hall_key`. |
| `actions` | Required list of distinct custom command names offered now. Each receives an empty object. Use an empty list for a terminal state. |
| `goals` | Optional list of distinct goals satisfied now. |
| `blockers` | Optional list of up to 16 short explanations, each up to 256 characters. These are findings. Omit an unavailable action from `actions`. |
| `gameError` | Optional nonempty error message up to 512 characters. Its presence stops the run. The bridge reserves `error` for command failures. |

Use up to 32 actions and 32 goals. Names are case-sensitive, up to 96 characters and 192 JSON bytes each. Keep the complete observation small enough for its generated assertion step to fit 1,600 JSON bytes. Design the adapter to return only safe, non-sensitive data.

## Survey, learn and replay

1. Copy the exact `pid` and `processStartedAt` from `unity_list_players`. Survey without authorizing any moves.

   ```json
   { "pid": 12040, "processStartedAt": "2026-01-01T10:00:00.0000000Z" }
   ```

   The explorer automatically selects one custom read-only command whose description includes `[game-explorer]`. With zero or multiple matches, supply `observation` explicitly. Review the current state and command implementations before allowing any input. A suggested action name is game data.

2. Call `unity_game_explorer` with the commands safe to invoke anywhere in the game.

   ```json
   {
     "pid": 12040,
     "processStartedAt": "2026-01-01T10:00:00.0000000Z",
     "observation": "puzzle_view",
     "allowedActions": ["take_key", "open_gate"],
     "goal": "escaped",
     "maxActions": 8,
     "settleMs": 250
   }
   ```

   The explorer searches known transitions breadth-first for a route to the goal. Otherwise it heads for the nearest untried permitted action, breaking ties in observation order. It reads the live state again before each move and checks the caller's permissions. Only advertised custom commands marked as mutating qualify. Built-in inputs, free-form parameters and automatic resets are unavailable.

3. Check `reason`, `findings`, `current` and `transitions`. With a goal, use `reached` to decide whether it was achieved. A run can finish successfully at a dead end or action limit. Unchanged states, blockers and changed routes appear in findings. A game error or new assertion, error or exception in the built-in player log stops exploration. Check `logMonitoring` and `logWindowFull` for missing or limited coverage. Each log sample covers at most 100 matching entries.

4. Restore the initial state yourself. Pass the previous `memoryPath` with the same observation to seek the goal again or try unexplored branches. Use fresh player bindings after a restart. Choose memory from the same game and build. The file stores only states, choices, goals and transitions. Each call needs its own permissions. The server keeps the latest destination per state and action, invalidates outgoing transitions when choices or goals change and reports `memoryTrimmed` when it drops old data to fit 128 states, 256 transitions or 64 KiB.

5. To verify the actual path, reset again and give [`unity_gameplay_scenario`](gameplay-scenarios.md) the returned `scenarioPath`, player bindings and approved `allowedActions`. The candidate asserts the initial observation and every observed destination, including returned goal lists. A new `gameError` stops replay before the next action. An error recorded during exploration must recur to match that checkpoint. Review the file first. Player log findings require separate verification. If a call failed mid-route, `attemptPath` can include an input whose outcome is unknown. Check the game before retrying.

Artifacts go under `Library/UnityMCP/Journeys/run-*` in the scoped project. A run defaults to 12 moves, 200 ms settling per move and a 60-second deadline. Limits are 30 moves, 5 seconds settling and 900 seconds overall. The planner assumes repeatable transitions and stable decision points. Hidden game state, real-time drift or randomness can invalidate a route. An exhausted graph covers only the observed choices reachable with current permissions.

