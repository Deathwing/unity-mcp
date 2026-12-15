# Unity MCP 1.5 release guide

## Follow a Continue button from design to a regression test

Start with a disposable scene and a Canvas. The UI workflow requires `com.unity.ugui`. Use `unity_list_tools` with a name or query to discover the new tools, then call them through `unity_call` if your host shows the default catalog.

1. [Import the pause menu](design-sync.md) from the structured example. Preview the changes, apply the reviewed hash, wire a persistent click handler in Unity and translate the caption.
2. [Find the active button](scene-query.md). Select the serialized button and rectangle fields you need. Restrict the search to the menu root if several scenes are loaded.
3. [Trace the binding](control-trace.md) with the returned object handle. Check the target, method, argument and source layer. A persistent listener is evidence of a binding. Confirm its behavior with an actual click.
4. Preview the revised handoff with the original as `previous`. Review the retained local edits and compare the menu at two aspect ratios. Reapply the same revision and verify that nothing changes.
5. [Turn recorded player interactions into a test](demonstrations.md). The example uses UI Toolkit player observations. For uGUI use the Editor click check below or an input and read-only state command your player exposes. Set an explicit outcome such as a confirmed level load. Review the scenario before saving.
6. [Plan regression checks](check-plan.md) against the changed paths and [compare the selection with a full run](check-changes.md). A plan can prioritize checks even if incomplete information requires broader verification.

The Editor test `DesignSyncTests.RevisedMenuKeepsFocusAndTracedClickAtTwoCanvasSizes` ties the first four steps together. Run it with the Unity Test Framework in Edit Mode. The test verifies a translated menu at 16:9 and 4:3 and dispatches a click to a persistent receiver. It tests Unity UI event dispatch, not physical hardware.

## Review a bridge revision

Use [model revision](model-revision.md) to compare a newly staged static model against the original bridge. Map the deck sockets, request a passage check and inspect the renderer and collision evidence. Apply only the reviewed plan. The sampled clearance check cannot guarantee a successful player crossing. Use a [gameplay scenario](gameplay-scenarios.md) to test the route.

For a separate scene layout or source experiment, prepare a [Studio review](studio.md). Save the accepted scene, restart the Editor, open the same scene and inspect the receipt before reversing. Studio tracks supported local positions and source edits. Model and design updates use their own previews and Unity Undo. Keep the receipt private because it can include source text.

## What to update

- Install the 1.5.0 server and restart existing MCP processes. The default profile still advertises 25 tools. The complete reference includes 152 tools when all optional packages are available.
- Update the project's Unity package for the Editor tools and Studio persistence. Wait for compilation, then check `unity_get_status` and `unity_doctor`.
- The offline planner and demonstration converter work without a running Editor. Existing development players can replay a scenario when they already expose all required commands. Rebuild to ship the matching development bridge version or add missing commands.

## Verification

The Node tests cover the planner, Git comparisons, recorded demonstrations and review tokens. The demonstration tests use the real scenario runner with a simulated development player. The Unity fixtures cover query bounds, duplicate labels, prefab overrides, handler preservation, conflicting imports, static model updates and interrupted reviews.

A separate Windows test accepted a dock movement in Unity 6, saved an unrelated title edit and exited. A new Editor process opened the saved scene, inspected the same review, reversed the movement and saved again. Reopening the scene verified the original dock position and the edited title.

On the island showcase, a material change reached `Assets/Asterion.unity` through the Alpine gentians prefab. The planner recommended a full run because the saved geometry asset had unsupported serialization. This illustrates why incomplete dependency coverage stays visible.
