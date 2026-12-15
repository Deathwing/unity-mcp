# Playtest lab

`unity_playtest_lab` starts a desktop development player for each role in a gameplay test. Each trial gets a fresh group of processes and a separate save profile, temp directory and log per role. The server verifies the executable digest before the run, then checks each child's PID, launch label, process start time and authenticated player welcome before issuing commands.

Add `"inspectOnFailure":{"name":"Door"}` to collect a [runtime snapshot](runtime-inspect.md) after a failure. Failed assertions against `player_inspect` also retain the observed frame in the step report, even when the object changes immediately afterwards.

## Configure a build

Archive the complete Windows, Linux or macOS desktop build under the project's `Builds` directory. Add `ProjectSettings/UnityMCPPlaytestLab.json` in the project that will run it.

```json
{
  "allowLaunch": true,
  "profileAware": true,
  "resetCommand": "reset_match",
  "builds": {
    "candidate": {
      "executable": "Builds/candidate/Arena.exe",
      "sha256": "<64 lowercase hex characters from hashing the executable>",
      "revision": "<optional full lowercase Git commit hash>"
    }
  }
}
```

Replace the placeholders before running. Omit `revision` if the build has no known source commit. Keep each complete archive in a dedicated directory beneath Builds (the app bundle on macOS). Project owners control this manifest and its trusted archives.

Unity builds with different logic can share an identical executable. Call `{"build":"candidate","fingerprintOnly":true}` to compute the full `archiveSha256` without starting the player. Add this digest alongside `sha256` in the manifest to reject changed data, assets, assemblies or libraries. The lab records the full digest even when only the executable is pinned. It checks files and directories for changes before each trial. Keep the archive read-only during a campaign. Archives must contain ordinary files and directories without links, up to 64 GiB, 50,000 entries and 48 directory levels.

Set `profileAware` after implementing support for `UNITY_MCP_LAB_PROFILE` in the game. Route saves, preferences and account selection there from startup. Unity PlayerPrefs, platform services and cloud saves may otherwise use the logged-in account. Each player receives `UNITY_MCP_LAB_ROLE`, `UNITY_MCP_LAB_SEED` and a group-specific `UNITY_MCP_LAB_GROUP`. Use the group to rendezvous in the game's multiplayer transport.

The optional custom project command `resetCommand` runs once per role before each scenario. It receives `seed`, `role`, `group`, `profile` and any requested `scene` and `checkpoint`. Load the target scene, restore the checkpoint and seed any game RNGs, then return `{"ready":true}`. Scene and checkpoint selection require this hook. The build must include the player bridge and advertise any custom commands the test uses. [Player command registration](custom-tools.md#player-commands)

## Run a scenario

```json
{
  "build": "candidate",
  "scenarioPath": "Tests/Playtests/join-match.json",
  "roles": ["host", "guest"],
  "scene": "Arena",
  "checkpoint": "spawn",
  "allowedActions": ["join_match"],
  "trials": 25,
  "seed": 41,
  "timeoutMs": 600000
}
```

Write the scenario file in the existing [gameplay scenario format](gameplay-scenarios.md). Omit `roles` for one player or supply two to eight distinct roles. Roles share a seed within a trial. The first trial uses the supplied seed and subsequent trials increment it by one. Up to 500 trials fit in one request, subject to the overall deadline and host request limits. The default budget is two minutes. Only one lab per server can own players at once.

Read `verdict`, `counts` and `firstFailure`. Consistent observations yield `pass` or `fail`, inconsistent results yield `mixed`, and launch, readiness, reset, transport, timeout and cleanup problems yield `inconclusive`. The lab stops on infrastructure errors and records completed trials. It releases only processes that this invocation launched.

The project-relative `evidencePath` points to a JSON summary under `Library/UnityMCP/Journeys`. Its trial paths lead to full scenario reports with observations, replay and per-role capture evidence, logs and process cleanup receipts. With `failureVideo` enabled (default), the first role samples up to 20 recent frames, capped at 320 pixels. A failure saves the clip as YUV4MPEG2 playable by VLC or ffplay. The report includes capture times, immediate post-failure frame count and any capture error. Set `failureVideo:false` when measuring performance. Trial directories and player profiles are retained with the report.

On Windows, video, screenshot and built-in input scenarios run in windowed players. After the authenticated handshake, the server shows each owned Unity render window with `SW_SHOWNOACTIVATE`. It matches the launch label and the window's process ID. The game must support rendering and updates in the background. [Win32 window show states](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-showwindow)

Restart the MCP server to load this workflow. Rebuild the development player after implementing profile handling or changing the game's reset and observation commands.
