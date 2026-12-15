# Generate a standalone gameplay regression test

Pass a failed `unity_gameplay_scenario` result or an observed or reproduced `unity_investigate` result to `unity_regression_test` in the same project. Set `scenePath` to the scene used to start the reproduction. The tool reads the saved replay, checks that the first failed assertion agrees with the receipt, and returns C# and an assembly definition for review.

For example, a scenario can check that a gate is on layer 8.

```json
{
  "name": "Gate layer",
  "steps": [{
    "name": "Gate enters the trigger layer",
    "command": "player_inspect",
    "params": {"scene": "Arena", "path": "/Gate"},
    "expect": [{"path":"objects.0.layer","equals":8}]
  }]
}
```

Use the scenario result as `failure` and `Assets/Scenes/Arena.unity` as `scenePath`. Review the test and repeat the request with its `reviewToken` in `approve`. The two files are exported together beneath `Assets/GeneratedRegressionTests/`. Re-exporting the same test verifies both files. Hand edits require review.

Open the Test Runner's PlayMode tab and run the returned `testFilter`. In CI use `Unity -batchmode -projectPath <project> -runTests -testPlatform PlayMode -testFilter <testFilter> -testResults results.xml`. Unity Test Framework is required. The test loads the starting scene itself and runs independently of the MCP server and Unity package. Include this scene in build settings when running the test in a test player.

The exporter translates these single-player steps.

- `player_info` equality on `activeScene` and `activeScenePath`.
- `player_inspect` by exact hierarchy path, optionally scoped to a scene. Assertions can check the first matching object's name, scene, activation, child count, layer and world position, rotation or scale components. The generated test requires an unambiguous object. Numeric ranges, real-time waits, consecutive matches and post-step settling are supported.
- `player_input` key presses using letters, digits spelled `Digit0` through `Digit9`, Space, Enter, Escape, Tab, Backspace and arrow keys. This emits a temporary virtual keyboard and requires the Unity Input System.

The export stops on unsupported actions or predicates, including custom reset commands, multiplayer synchronization, screenshots and bridge-specific observations. The reproduced behavior must start from the selected scene and the same game data as the original run.
