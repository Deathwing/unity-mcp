# Asterion Field Survey

Walk the copper suspension bridge, collect three survey prisms, and reopen the observatory gate. The plateau, hanging river, ceramic ring, terns and distant skerries come from the original island film's procedural geometry.

Open this directory as a Unity project with **6000.6.4f1**. Keep the adjacent **unity-plugin** directory in the same checkout so Unity Package Manager can resolve the local package. Open **Assets/Asterion.unity** and press Play. Use **WASD** or **arrow keys** to move and **R** to restart. Amber lies west of the gate, jade lies east, and frost sits across the bridge on West Landing. Walk into the center of the gate after collecting all three.

Press **Space** or the gamepad's south button to follow the route to the next prism or the gate. Use the left stick for manual movement. **Start** restarts the survey. **Esc** exits the standalone player. Use **Asterion → Build Windows showcase** or `-executeMethod IslandFilm.BuildShowcase` for a regular Windows build in **Builds/Showcase**.

On Android with the Unity Input System enabled, **tap** to walk to the next objective. Wait for the surveyor to stop before the next tap. Four guided legs take you from the plateau through all three prisms to the gate. **Swipe left** across at least a third of the screen to restart.

## Play The Last Ferry

Use Unity 6000.6.4f1 and the adjacent package in this checkout. Save any open scenes. Choose **Asterion → Last Ferry → Prepare mission** and press Play in **Assets/Ferry/Generated/LastFerry.unity**. This creates a separate scene, an editable mission asset, a runner prefab and the harbor geometry. Repeating the command keeps your saved scene. If you have edited the source rules, generate a fresh copy or use [mission authoring](../docs/missions.md) to review a new output path.

1. Collect the cell at South Pier. Connect the crane to lower the gangway.
2. Pause, open the berth list and save to an empty slot. Return to the game and reload the slot. The cell should still be in the crane.
3. Recover the cell, cross the gangway, power the lighthouse and signal the ferry. Choose **Sail again** and take the cliff route directly after collecting the cell.
4. Open **Asterion → Last Ferry → Prepare day and storm kits** to generate independent Day and Storm scenes. Each retains the same mission and camera. Each scene includes editable [kit](../docs/environment-kit.md) references, weather and lights.

The HUD accepts pointer and navigation events. The watch has a 24-tick budget. If it runs out, load a previous berth or restart. Gameplay and local co-op work without an MCP connection. See [crew setup](../docs/crew.md) for private invites and the test transport.

### Build and verify

Choose **Asterion → Last Ferry → Build Windows** with the Windows target active. The regular player excludes the development commands. The Windows development player and the deliberate regression build use the same scene. From a disposable checkout, pass the matching method to Unity with `-batchmode -quit -projectPath <showcase> -executeMethod <method>`.

| Method | Target and output under Builds/LastFerry |
|---|---|
| `FerryBuild.BuildWindows` | Windows x64, Windows/LastFerry.exe |
| `FerryBuild.BuildDevelopment` | Windows x64, Development/LastFerry.exe |
| `FerryBuild.BuildRegression` | Windows x64, Reproduction/LastFerry.exe with the deliberate missing mapping |
| `FerryBuild.BuildLinuxServer` | Linux64 with `-standaloneBuildSubtarget Server`, Linux/LastFerry |
| `FerryBuild.BuildMac` | macOS, Mac/LastFerry.app |
| `FerryBuild.BuildMacRegression` | macOS, MacReproduction/LastFerry.app with the deliberate missing mapping |
| `FerryBuild.BuildAndroid` | Android APK with application ID `com.unitymcp.lastferry.qa`, Android/LastFerry.apk |

**Export QA fixtures** writes both save samples and the remaining route to **Library/LastFerry/Fixtures**. The [solo runner](../docs/ferry-solo.md) checks actual save and restore in separate player processes, compares the faulty and corrected traces and tests an independently repaired checkpoint. Keep the original file for regression testing. The [observatory example](../examples/observatory/README.md) shows a different game using a custom logbook.

Development players launched by Playtest Lab use a separate berth directory for each profile and leave the device’s reading preference alone. The Windows [standalone test](QA/Standalone/README.md) drives both routes through the UI across restarts. The [rendering test](QA/Rendering/README.md) measures fixed views in both weather variants. Both fixtures live outside Assets and run in disposable copies.

## Try the data tools

Point the Unity MCP 1.6.3 server at this project. These examples work with the Editor closed. Pass the file name as `modelPath`, for example `{"modelPath":"Fixtures/quest.json"}`. The inputs are design examples. The playable scene itself does not spend planks or read these saves.

| Tool | File | What to check |
| --- | --- | --- |
| unity_quest_graph | Fixtures/quest.json | Collect the three prisms in any order and reach the portal. |
| unity_quest_graph | Fixtures/quest-stranded.json | The crossing without a key leaves the player stranded, even though a second route wins. |
| unity_save_lab | Fixtures/migrate.json | Migrate the example save from gems to prisms in a private copy and add a closed portal. |
| unity_economy | Fixtures/economy.json | Compare 5,000 seeded players with one or two chances to cross the bridge. |

## Authoring

Edit the objects in the scene directly. **Asterion → Prepare playable scene** recreates the scene from the scripts in **Assets/Editor**, including a seeded meadow placed with the Unity MCP world authoring tool. Regeneration replaces the scene and creates a new geometry archive under **Assets/Art**. The previous archive stays available for other scenes. To generate from a shell, supply these arguments to the Unity Editor executable from the repository root.

```text
-batchmode -quit -projectPath showcase -executeMethod IslandFilm.PrepareScene
```

## Development player

The [gameplay agent](../docs/play-agent.md) can collect all three prisms and reach the portal. Use [replay](../docs/replay.md) to compare a run after breaking the bridge with a clean run. The two optional commands `isle_soak_control` and `isle_soak_state` support [repeat testing](../docs/soak.md) in disposable players.

Use **Asterion → Build Windows development player** to produce **Builds/Windows/Asterion.exe**. For batch builds, pass **-executeMethod IslandFilm.BuildWindows**. Set **ASTERION_PLAYER_PATH** to choose a different output executable. For another platform, make a Development Build using the scene listed in Build Profiles. Connect the Unity MCP player bridge and call the following project commands through **unity_player_command**.

| Command | Arguments | Behavior |
| --- | --- | --- |
| isle_state | {} | Returns collected, collectedTargets, position, moving, blocked, bridgeBroken and won. |
| isle_move | {"target":"amber"} | Walks to amber, jade, frost or portal. Poll isle_state until moving becomes false. |
| isle_bridge | {"broken":true} | Removes the bridge deck. Walking to frost from the plateau stops at the gap and sets blocked. Pass false to restore it and retry the walk. |
| isle_reset | {} | Returns to the plateau, restores all prisms and repairs the bridge. |

The EditMode test **ExpeditionTests.CrossBridgeRestorePortalAndRestart** enters Play Mode and checks pickup collection, the missing deck, recovery, completion and reset. Run it from Test Runner or pass the following arguments to the Editor.

```text
-batchmode -projectPath showcase -runTests -testPlatform EditMode -testFilter ExpeditionTests -testResults expedition-results.xml
```
