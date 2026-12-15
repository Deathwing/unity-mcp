# Autonomous gameplay

`unity_play_agent` tests a collection objective against a running development player. It reads the current state, chooses the first missing collectible, waits for movement to settle and repeats. Once all collectibles are present it selects the exit. A blocked route, an unchanged observation after a move, a deadline or the move budget ends the run.

Get the player PID and process start time from `unity_list_players`. For the island showcase, call `unity_play_agent` with these arguments, replacing both identity values.

```json
{"pid":1234,"processStartedAt":"2026-01-01T10:00:00Z","timeoutMs":90000}
```

The island defaults are `amber`, `jade`, `frost` and the `portal` exit. The tool resumes from the player's current observation. Use the showcase's `isle_reset` command for a fresh run and `isle_bridge` with `{"broken":true}` to exercise a blocked crossing. The result includes the outcome, final observed state and path to the recording. A pending target identifies a move whose resulting state could not be verified. Interrupting a call may leave an already accepted move in progress in the player.

## Adapting another game

Register two development-player commands using the same game-specific prefix. Pass the prefix as `adapter`, one to eight distinct collectible identifiers as `targets`, and the final destination as `exit`. Identifiers use lowercase ASCII letters, digits and underscores, start with a letter and have at most 32 characters.

| Command | Arguments | Contract |
| --- | --- | --- |
| `<adapter>_state` | `{}` | Read-only observation with a string array `collectedTargets` and boolean fields `won`, `moving` and `blocked`. Optional fields are boolean `bridgeBroken` and world-space `position` as three finite numbers. |
| `<adapter>_move` | `{"target":"amber"}` | Begin travel to this named destination and return an acknowledgement object. Set the movement state before returning. Report arrival, a blocked path or victory through the state command. |

The default move budget is 12 and the maximum is 16. The default time budget is 30 seconds, configurable up to 120 seconds. While a move is active, the server waits up to 100 ms between observations. A run sends each selected move once. The endpoint, token, process ID and start time are pinned for the run.

[Inspect and replay the recorded frames](replay.md)

## Alternate routes and moving observations

If the game exposes alternate destinations, pass up to four distinct `waypoints` in exploration order. After a blocked or unchanged move the agent tries the next unused waypoint, then recomputes the next missing objective from the observed state. Each detour consumes the same move and wall-clock budgets. A transport failure interrupts the run immediately because an unacknowledged movement command may already have reached the player.

Discovery uses the same validated `discoveryDirectories` as `unity_list_players` for private player directories. The authenticated welcome must advertise the adapter state as a read-only custom command and movement as a writable custom command. Every call rechecks the pinned endpoint.

The recording also retains the latest 48 observations while movement is in progress or settling. Each sample records elapsed time, frame number, optional position and movement, block and victory flags. The recording counts older discarded samples.
