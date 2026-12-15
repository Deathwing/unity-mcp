# unity-mcp documentation

These pages are the reference for unity-mcp. The overview and the quick start are on the [front page](../README.md), and every tool is listed in the [full tool list](../skills/unity-mcp/references/tools.md).

Explore the release guides for [1.6](release-1.6.md), [1.5](release-1.5.md), [1.4](release-1.4.md), [1.3](release-1.3.md) and [1.2](release-1.2.md).

## Workflows

| Task | Guides |
|---|---|
| Share work | [Reserve edits](reservations.md), [queue tests and builds](execution-queue.md), [coordinate teams](collaboration.md), [merge Unity text assets](semantic-merge.md) |
| Plan and verify a task | [Find a workflow](agent-discovery.md), [measure response budgets](activity-history.md#measure-a-workflow), [rehearse upgrades](upgrade-rehearsal.md) |
| Recover work | [Resume Editor jobs](workflow-recovery.md), [review and restore saved changes](change-review.md) |
| Reproduce an incident | [Flight recorder](flight-recorder.md), [compare simulation ticks](tick-divergence.md), [capture hidden cameras](offscreen-capture.md), [generate a PlayMode test](regression-test.md) |
| Revise and measure a scene | [Grade a spline road](spline-road-grading.md), [sample Timeline](cinematic-director.md), [preview Shader Graph](shader-graph-preview.md), [benchmark renderers](optimize.md), [analyze a level](validate-level.md) |
| Learn the project | [Visual asset search](project-memory.md), [portable contrast checks](project-rules.md), [callers and serialized events](refactoring.md) |
| Author gameplay | [Input actions and bindings](input-actions.md), [NavMesh surfaces and links](navigation.md) |
| Verify a playtest | [Remember routes](game-explorer.md), [physics events](physics-events.md), [screen text](visual-journeys.md), [match an icon](visual-journeys.md#find-an-icon-after-it-moves) |
| Diagnose a frame or allocation | [RenderDoc pixel history](pixel-history.md), [memory retainers](retainers.md) |
| Build editable assets | [Spline roads](level-builder.md), [mesh openings](mesh-topology.md), [mesh distance fields](mesh-sdf.md), [biped rigging](character-rig.md) |
| Create assets | [Local textures, sprites and sounds](asset-generate.md), [optional image provider](asset-provider.md) |
| Bring design and art into Unity | [Figma layouts and PSD layers](design-sync.md), [edit vector-masked PSD effects](psd-recipes.md), [live Blender and animation](blender.md), [plant feet on slopes and moving platforms](animation-retarget.md), [mesh review](model-revision.md) |
| Test a multiplayer session | [Native Play Mode scenarios and peer commands](multiplayer.md) |
| Explore a game | [Explore, replay and compare routes with a visit removed](game-explorer.md), [trace UI events and callback execution](event-tracing.md) |
| Compare prefab readers | [Run a repeatable, scored prefab benchmark](benchmarks.md) |
| Inspect changes | [Project search, GUID references, Git history and watches](project-context.md) |
| Fix a button | [Preview a repair and verify its effect in Play Mode](repair.md) |
| Learn menu routes and replay them | [Canvas and UI Toolkit exploration](exploration.md), [demonstrations](demonstrations.md) |
| Expose project data | [Read and subscribe to Editor resources](resources.md), [project providers](custom-tools.md#editor-resources), [project memory](project-memory.md) |
| Investigate a screen | [Query and edit scene components](scene-query.md), [trace uGUI and UI Toolkit](control-trace.md) |
| Reproduce a display problem | [Set and restore the Game view or Simulator](game-view.md), [analyze a recording](playtesting.md) |
| Investigate an MCP session | [Inspect tool timings, outcomes and job history](activity-history.md), [track console totals across clears](console-totals.md) |
| Verify a repair | [Prioritize checks](check-plan.md), [measure changed lines](check-plan.md#measure-coverage-on-changed-lines), [turn a demonstration into a scenario](demonstrations.md), [reopen a Studio review](studio.md) |
| Revise art and layouts | [Review a model revision](model-revision.md), [synchronize a uGUI design](design-sync.md) |
| Build and review a mission | [Runtime rules](missions.md), [Studio](studio.md), [environment kits](environment-kit.md), [screen flows](screen-flows.md) |
| Play and debug a mission | [Goal-based play](mission-agent.md), [mission traces](mission-trace.md), [solo regression](ferry-solo.md), [crew tests](crew.md), [local QA reports](mission-report.md) |
| Check a busy Editor | [Verification relay](verification-relay.md), [diagnostics](troubleshooting.md) |
| Select tools and coordinate work | [Recommendations](agent-discovery.md), [workflow leases and reports](workflow-session.md), [object handles and subscriptions](session.md) |
| Reproduce player behavior | [Gameplay agent](play-agent.md), [replay](replay.md), [multiplayer and input testing](soak.md) |
| Make a level | [Scene perception](scene-perception.md), [level builder](level-builder.md), [NPCs](npc-lab.md), [physics](physics-lab.md) |
| Prepare visuals | [Characters](character-lab.md), [cinematics](cinematic-director.md), [shaders](shader-lab.md), [asset pipeline](asset-pipeline.md) |
| Verify a change | [Repair](repair.md), [optimization](optimize.md), [build matrix](build-matrix.md) |
| Check progression | [Dialogue, quest graphs, save migrations and economy](game-systems.md) |

## Reference

| Page | What it covers |
|---|---|
| [install.md](install.md) | Getting the server, `unity_install_package`, manual MCP config per host, the shared HTTP endpoint, several editors, the connection limit, the Claude Code UI mod, updating and uninstalling |
| [configuration.md](configuration.md) | Environment variables, tool profiles and `unity_manage_tools`, the tool denylist, modal dialog policies, MCP prompts and resources |
| [architecture.md](architecture.md) | How a call travels from the MCP host through the Node server to the C# bridge in the editor, and how it survives domain reloads |
| [playtesting.md](playtesting.md) | Input simulation, UI interaction, captures and recordings, visual baselines, development players |
| [gameplay-scenarios.md](gameplay-scenarios.md) | Replay a game test, compare observed fields and coordinate multiple players |
| [Runtime Inspector](runtime-inspect.md) | Compare clients, watch exposed state and capture failure snapshots |
| [Playtest Lab](playtest-lab.md) | Launch trusted builds, repeat trials and retain failure clips |
| [Write tracing](trace-writes.md) | Find candidate writers and capture instrumented assignments |
| [Model migration](asset-migrate.md) | Review and apply a compatible renderer and rig swap |
| [Level validation](validate-level.md) | Check routes, navigation, timed obstacles and checkpoint bypasses |
| [Regression bisection](bisect.md) | Find the first failing build from scenarios or performance evidence |
| [Audio engineering](audio-engineering.md) | Edit mixers, route sources and inspect clip levels and spatial playback |
| [Animation diagnostics](animation-diagnostics.md) | Inspect root motion, planted feet and pose discontinuities |
| [Network simulation](network-simulation.md) | Test packet delay, loss and reconnection on a development transport |
| [Balancing](balance.md) | Compare difficulty and economy models over seeded trials |
| [Android devices](android-device.md) | Deploy a pinned APK, test touch and measure frame statistics |
| [Accessibility](accessibility.md) | Check readability, controller navigation and color vision previews |
| [Lighting diagnostics](lighting-diagnostics.md) | Audit lightmaps, shadow settings and exposure changes |
| [Procedural worlds](world-authoring.md) | Preview seeded biome placement and apply reviewed changes |
| [2D worlds](tilemap-authoring.md) | Edit tiles and evaluate collision coverage and platform routes |
| [Localization](localization.md) | Check translation coverage and live text layout across locales |
| [investigate.md](investigate.md) | Confirm an assertion failure, shrink a failing sequence and save a regression replay |
| [semantic-diff.md](semantic-diff.md) | Review serialized Unity changes across Git revisions or the working tree |
| [project-memory.md](project-memory.md) | Trace dependencies and retain project decisions with source hashes |
| [spatial-solving.md](spatial-solving.md) | Test placement, line of sight, swept routes, jump reachability and shortcuts |
| [performance-regression.md](performance-regression.md) | Check performance budgets and locate the first failing profiler sample |
| [quality-audit.md](quality-audit.md) | Audit serialized links, script references, GUIDs and project rules |
| [exploration.md](exploration.md) | Survey UI Toolkit menus, follow permitted inputs and turn findings into scenarios |
| [debug-sessions.md](debug-sessions.md) | Trace lines, local variables and exceptions in a Windows Unity Editor |
| [visual-picking.md](visual-picking.md) | Identify visible mesh geometry, material slots and prefab sources in a camera capture |
| [refactoring.md](refactoring.md) | Preview a semantic C# field rename, apply it with a checkpoint and verify the loaded type |
| [discovery-and-impact.md](discovery-and-impact.md) | Find tools by action or intent and trace incoming asset dependencies to serialized fields |
| [inspection-and-tracing.md](inspection-and-tracing.md) | Inspect state changes and trace events across Editor operations |
| [visual-journeys.md](visual-journeys.md) | Capture visual checkpoints in development-player journeys and compare them with reviewed baselines |
| [guarded-edits.md](guarded-edits.md) | Check expected serialized values before applying edits to scene objects and components |
| [custom-tools.md](custom-tools.md) | Adding your own editor tools with `[MCPTool]` and player commands with `[MCPPlayerCommand]` |
| [unity-official-tooling.md](unity-official-tooling.md) | How unity-mcp relates to the Unity CLI, `com.unity.pipeline` and other Unity MCP servers |
| [validation.md](validation.md) | Node tests, EditMode tests, live validation scripts and the tested Unity and package versions |
| [unity-ci.md](unity-ci.md) | Set up Unity EditMode CI and run the same package tests locally |
| [troubleshooting.md](troubleshooting.md) | Diagnostic tools, launcher exit codes, connection problems, modal dialogs, hidden tools |

The agent-facing material lives next to the server: the [agent skill](../skills/unity-mcp/SKILL.md), its [tool reference](../skills/unity-mcp/references/tools.md) and the [Unity domain guides](../skills/unity-mcp/references/domains/README.md).
