# Multiplayer Play Mode and Editor peers

Use `unity_multiplayer_playmode` for the native scenario lifecycle in Unity 6000.6 with Multiplayer Play Mode 3.0 enabled. Use `unity_editor_peers` for project-specific commands on one running Editor. Both require the current Editor package. For standalone development players, use `unity_multiplayer_scenario`.

## Start a native session

1. Save your open scenes, clear any Play Mode start scene override and select the default scenario. Check `{"action":"status"}` in the intended Editor. Check the Unity version and package if native features are unavailable.
2. Preview a new preset. The destination folder must already exist under the configured authoring root. The tool refuses overwrite.

```json
{"action":"create","path":"Assets/LocalCrew.asset","clients":1}
```

3. Review the roles and repeat with `"confirm":true` and `"expectedPlanHash"` from the exact preview. The main Editor is tagged `Host`, with both server and client roles. The zero to three virtual Editors have tags `Client1` through `Client3` and client roles. Creating a scenario does not launch it.
4. Use `list` for asset paths and `inspect` with the path for the saved assignments. Preview the launch separately.

```json
{"action":"start","path":"Assets/LocalCrew.asset"}
```

5. Check the scene list and the number of **additional Editors**. With permission to open them, repeat with `confirm:true` and the new `expectedPlanHash`. For a single Editor, create a preset with `clients:0`. Wait for `status` to report Running and list the peers. An accepted start is asynchronous.
6. Send `{"action":"stop","confirm":true}` to the originating Editor. Wait until Idle. Send `{"action":"restore","confirm":true}` to restore the previous selection. If somebody changed the selection, restore leaves their selection intact. Stop and restore without confirmation only report readiness.

Unity exposes the [scenario lifecycle](https://docs.unity.com/en-us/engine/6000.6/script-reference/unity/playmode/editor/playmodescenariomanager) publicly. The adapter checks the native instance settings that Unity uses to serialize the preset. It rejects unsupported layouts, custom controllers and decorators on launch. Enable [Multiplayer Play Mode](https://docs.unity.cn/Packages/com.unity.multiplayer.playmode%403.0/manual/play-mode-scenario/play-mode-scenario-configurations.html) yourself. The tool does not change installed packages or networking configuration.

## Address one running Editor

Install the Editor package in the project used by each instance. Start ParrelSync clones from their normal UI. Use `unity_editor_peers` with `{"action":"list"}` from the original project. Discovery looks for local authenticated port files for this project, native virtual projects under `Library/VP` and sibling ParrelSync clones. A ParrelSync clone must confirm its original project. The tool checks at most twelve candidates. Each must publish a separate live bridge. An unavailable instance does not receive game commands. The server keeps its ordinary project selection.

Expose an explicit project command. For example, return a sequence number **after your game actually accepts the event**. The project is responsible for connecting its networking library and updating the value on each peer.

```csharp
#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System.Collections.Generic;
using UnityMCP.Runtime;

public static class CrewProbe
{
    public static string LastAcceptedEvent;

    [MCPPlayerCommand("crew_observe", ReadOnly = true, Description = "[multiplayer] Last accepted event")]
    static object Observe(Dictionary<string, object> args) =>
        new Dictionary<string, object> { ["eventId"] = LastAcceptedEvent };
}
#endif
```

Only unique, synchronous commands with that signature and a description starting with `[multiplayer]` are eligible. The bridge trusts the declared read-only behavior. Mark commands that change state as writable and review the exact call before passing `confirm:true`. A development build can also expose attributed methods via its player bridge.

Choose a listed PID, Play Mode session and optional exact tag. Use the actual values returned by your Editor.

```json
{"action":"call","pid":1234,"session":"1234567890abcdef1234567890abcdef","tag":"Host","command":"crew_observe"}
```

Record a fresh event ID on the Host. Read the corresponding event on each Client in its own session. Reject empty, mismatched and previously observed IDs. A running Editor, a role flag or a player tag alone cannot prove connectivity. A script reload can interrupt a request. List again and compare identities before continuing. A new play session requires new selectors. After losing a mutating reply, check game state before attempting another action.
