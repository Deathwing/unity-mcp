# Unity MCP 1.6 release guide

## Catch an intermittent failure and keep it as a test

Start with a development player and a failure that does not happen on every run. Use `unity_list_tools` with a name or query to discover the new tools, then call them through `unity_call` if your host shows the default catalog.

1. [Arm the flight recorder](flight-recorder.md) before reproducing. It keeps the previous 30 seconds in memory and freezes two seconds after an exception, error, assertion or failed bridge input. Export the frozen window while the process is alive. For a local desktop player, `options.persist:true` adds a checkpoint that you can [recover after the player exits](flight-recorder.md#recover-after-a-player-exits).
2. In a multiplayer match, record the authoritative tick and the replicated state on each client, then [compare the timelines](tick-divergence.md) to find the first tick where the clients disagree.
3. Pass the failed scenario or investigation to the [regression test exporter](regression-test.md). Review the generated C# and assembly definition, then approve the export. The test runs in the Unity Test Framework without the MCP server.
4. After the fix, [measure which changed lines the tests exercised](check-plan.md#measure-coverage-on-changed-lines) from the OpenCover reports of a Unity Code Coverage session.

The exporter covers single-player steps. It stops on multiplayer synchronization, screenshots and bridge-specific observations, so keep the recorded scenario for those.

## Share one Editor

Several agents or connections can work in the same Editor without overwriting each other.

- [Reserve what you edit](reservations.md). `unity_team` claims a scene subtree, an asset or a planned path and returns a private token. Pass it as `teamToken` on authoring calls.
- [Review saved changes](change-review.md) against a checkpoint taken before the task, then preview and restore selected files. The tool reads files on disk, so save Editor changes first.
- [Resume a workflow](workflow-recovery.md) after a compile, a reconnect or a host restart. Each step is journaled before dispatch. The caller keeps the plan, and a new host needs that same plan to resume.
- [Queue selected tests and desktop builds](execution-queue.md) through a host that already holds the Editor connection. This needs an execution credential on both sides.

[Activity history](activity-history.md#measure-a-workflow) measures the latency and response size of the calls a workflow made.

## Author gameplay

- [Input actions](input-actions.md): query, validate, preview and apply changes to `.inputactions` assets with stable IDs. Needs the Input System package 1.7 or newer.
- [Navigation](navigation.md): bake a NavMesh surface under a selected object, connect two points with a link and check a route for an agent type. Surface and link authoring need `com.unity.ai.navigation`.
- [Task discovery](agent-discovery.md): `unity_recommend` returns an ordered plan with prerequisites and parameter examples for supported tasks, including both of the above.

The [documentation overview](README.md) lists every guide, and [CHANGELOG.md](../CHANGELOG.md) has the complete list of what 1.6 added.

## What to update

- Install the 1.6.3 server and restart existing MCP processes. The default profile advertises 25 tools. The full catalog lists 176 tools. Since 1.6.1, full descriptions in `unity_list_tools` mark 85 tools as experimental.
- Update the project's **Unity package** to 1.6.3. It includes the VFX Graph fix introduced in 1.6.2. Wait for compilation and check the loaded plugin version with `unity_get_status`. Call `unity_manage_vfx_graph` with `{"action":"status"}` and check `pipelineSupported` before editing a `.vfx` file. The Editor checks the active pipeline asset, including quality overrides. Installing URP or HDRP alone is insufficient.
- Rebuild development players when you need the 1.6 runtime features, including the flight recorder and player-side event tracing. The VFX Graph fix runs entirely in the Editor.

## Verification

The Node tests run on Linux, Windows and macOS in CI.

For 1.6.1 the full EditMode suite ran outside CI, headless on macOS, in disposable projects with URP 17, Shader Graph, VFX Graph, Timeline, Cinemachine, Addressables, Splines, AI Navigation and the Input System installed and a URP asset assigned:

| Unity Editor | Passed | Skipped | Failed |
|---|---|---|---|
| 6000.3.24f1 | 2,640 | 54 | 0 |
| 6000.6.4f1 | 2,662 | 54 | 0 |

On 6000.6.4f1 the suite also ran with no pipeline asset assigned: 2,663 passed, 53 skipped, none failed. Of the 54 skipped tests, 25 need a saved scene, 19 apply to Windows only, 3 need the Memory Profiler package and 7 are for another setup, such as the Built-in pipeline. Unity 2022.3, the package's minimum version, was not run for 1.6.1. [Validation](validation.md) describes the EditMode suite and the live validation scripts, and lists the editor versions of the last recorded matrix run.
