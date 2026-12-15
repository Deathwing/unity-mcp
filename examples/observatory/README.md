# North Ridge Observatory

Sign out a telescope lens, mount it, open the dome and record an exposure within six mission ticks. The keeper, optician and operator share the lens. The goal runner can choose the order of the dome and lens work. The game's logbook stores the lens location in `lensCustodian`.

### Play

Open this directory as a Unity 6000.6 project. From the **Observatory** menu, select **Open Observatory Scene**, then enter Play mode. Use the named actor buttons to complete the mission. **Record logbook checkpoint** and **Resume logbook checkpoint** operate on an in-memory copy.

The package manifest loads the sibling Unity MCP package from this checkout. The game assembly depends on `UnityMCP.Missions`. A separate development assembly attaches the generated adapter to the active observatory and exposes the approved actions. A shipping build contains the game and logbook code. The scene contains no serialized diagnostic components.

### Run the conformance and logbook regression tests

Run the `NorthRidge.Observatory.ObservatoryTests` EditMode suite from Unity Test Runner. For a batch run from the repository root, substitute the path to your Unity Editor and a writable results path:

```sh
Unity -batchmode -nographics -projectPath "$PWD/examples/observatory" \
  -runTests -testPlatform EditMode -testFilter NorthRidge.Observatory.ObservatoryTests \
  -testResults "/absolute/path/observatory-results.xml"
```

The tests check the generated adapter against its template, reject a duplicate prefix and reach the exposure goal at tick four. They round-trip an intact logbook, remove the lens mapping from a test copy and verify that the rejected restore preserves the previous state. The trace recorder writes two comparable windows and the failing logbook to the project's `Library/UnityMCP/ObservatoryEvidence/`.

Install the repository's Node 22 dependencies with `npm ci` if needed. From the repository root, run:

```sh
node --import tsx examples/observatory/verify-evidence.mjs
```

Expected output identifies the first difference at tick 2 in `serialized`. The good run stores `lensCustodian: "mount"`, the controlled failure omits the field, and the recorded serialization write is `WriteLogbook`. To inspect the same result via MCP, run `unity_replay` with `action: "diagnose"` and the two project-relative trace paths.

### Drive a development player

Select your desktop build target and run `NorthRidge.Observatory.ObservatoryGate.BuildDevelopment` with Unity's `-batchmode -quit -executeMethod` options against this project. The executable is written under `Builds/Development/`. `BuildShipping` produces the corresponding normal player under `Builds/Shipping/`.

Start the development player, get its PID and process start time from `unity_list_players`, and call `unity_play_agent` with those values and the following options:

```json
{
  "mode": "mission",
  "adapter": "observatory",
  "allowedActions": ["sign_out", "mount", "open_dome", "expose"],
  "goal": [{"key": "image", "value": "recorded"}],
  "policy": "cautious",
  "seed": 41,
  "maxSteps": 8
}
```

### Custom integration effort

The sample uses two handwritten runtime C# files, one generated adapter and one rules file. The counts below are physical source lines in this revision, including comments and blank lines.

| File | Lines | Work represented |
| --- | ---: | --- |
| [ObservatoryRules.json](Assets/Resources/ObservatoryRules.json) | 16 | Declare three facts, four actions, three actor roles, one forbidden state and the exposure goal. |
| [ObservatoryGame.cs](Assets/Game/ObservatoryGame.cs) | 77 | Configure the mission definition, present game controls and map the game's seven-field logbook to and from mission state. This count includes the playable game UI. |
| [MissionAdapter_observatory.cs](Assets/UnityMCPMissionAdapters/MissionAdapter_observatory.cs) | 115 | Generate the `observatory` prefix. The sample's template-equality test checks that prefix substitution produces this file without handwritten edits. |
| [ObservatoryDevelopment.cs](Assets/UnityMCPMissionAdapters/ObservatoryDevelopment.cs) | 79 | On scene load, attach the adapter, approve the game's four actions and three actors, and enable restart. The same file constructs the faulted logbook and records the save and restore boundaries for diagnosis. |

To adapt another game, configure its rules and save mapping in the game assembly. Generate its command prefix, attach the starter in a development-only assembly and set its allowed action and actor lists. At the serialization boundary, record the field being written and the serialized state in a mission trace. The shared planner drives the published commands, and the shared debugger compares the recorded traces. The game specifies which field represents ownership. [Adapter contract](../../docs/mission-agent.md)

The sample also has 77 lines of Editor scene, build and verification code, 23 lines of EditMode tests, a 14-line Node evidence check and four assembly definitions. The recorded development-player run reached the goal at tick four with `keeper/sign_out`, `optician/mount`, `operator/open_dome` and `operator/expose`. The three EditMode tests passed. In the separate controlled checkpoint experiment, the first divergent serialized state was at tick two, where `WriteLogbook` emitted `lensCustodian = "mount"` in the intact trace and omitted it in the faulty trace.
