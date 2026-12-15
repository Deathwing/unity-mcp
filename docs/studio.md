# Unity MCP Studio

Call Studio directly for edits. Only `inspect` and `history` can run inside a batch because scene Undo cannot restore source files or Studio receipts.

Open **Window → Unity MCP → Studio** after preparing a review with the Editor tool `studio_review` (listed by MCP hosts as `unity_studio_review`). A review compares up to four alternatives. Each alternative groups up to 32 scene moves and eight source edits. A designer can switch alternatives, select an object in the hierarchy, open a source asset, or lock a target across all alternatives.

## Compare two layouts

In a disposable copy of a saved scene, choose two independent GameObjects representing the dock and ramp. Use their scene object global IDs from `manage_gameobject` inspection. Replace the illustrative IDs below with those returned by the Editor.

```json
{
  "action": "prepare",
  "title": "Ferry landing",
  "actor": "Layout planner",
  "alternatives": [
    {
      "name": "Wide dock",
      "changes": [
        {"globalId": "<dock GameObject global ID>", "localPosition": [4, 0, 0]},
        {"globalId": "<ramp GameObject global ID>", "localPosition": [8, 0, 0]}
      ]
    },
    {
      "name": "Sheltered dock",
      "changes": [
        {"globalId": "<dock GameObject global ID>", "localPosition": [2, 0, 3]},
        {"globalId": "<ramp GameObject global ID>", "localPosition": [5, 0, 3]}
      ]
    }
  ]
}
```

Preparation reads the saved scene and current transform values. It leaves the scene editable. The preview draws each reviewed root's active static meshes with their materials in an isolated preview camera. Every alternative uses the same camera orientation and framing across baseline and candidate positions. The window shows hierarchy paths, prefab asset paths, local position changes, affected file counts and total world-space movement. Skinned meshes, terrain, particles, scripts and gameplay are outside this camera preview.

1. Copy the returned `reviewId`. Use `{"action":"open","reviewId":"…"}` or the Window menu.
2. Switch between layouts. Click a hierarchy path to select the corresponding GameObject.
3. Lock the ramp and try accepting. Studio leaves both objects untouched. Unlock the ramp.
4. Rotate the dock by hand, then accept the layout. The selected positions apply together, and the rotation stays as edited.
5. Save the scene in the Editor. Reopen the project and scene, then choose **Check current values** and **Revert accepted group**. Check both local positions and the manual rotation. Save again to keep the reversal. **Reject review** discards an unaccepted comparison.

## Source and prefab review

A proposal may add a `sources` array to either alternative. Each entry takes an existing C# source path and a unique literal replacement.

```json
{"path":"Assets/Scripts/FerryRules.cs","find":"const int Capacity = 2;","replace":"const int Capacity = 3;"}
```

The window shows removed and added lines and a file lock. Acceptance checks the asset GUID, full text and UTF-8 byte-order mark against the inspected version. Importing the edited file can trigger compilation. The review receipt survives assembly reload and Editor restart. Each source file is limited to 64 KiB, and all before/after source snapshots combined must fit within 512 KiB.

Scene moves apply to `Transform.m_LocalPosition` using Unity serialized properties, including child objects of scene prefab instances. Studio records existing position overrides and restores inherited position axes when reversing. Reviewed moves must target independent roots. Prefab Stage assets, reparenting, component lifecycle changes and arbitrary property writes are outside this operation set.

## Conflicts and reversal

`select` takes the alternative name. `lock` and `unlock` take a GameObject global ID or source path as `target`. After preparation all actions except `inspect` and `history` require the receipt's `reviewId`. MCP calls for `accept`, `revert`, `reject` and `close` require `confirm:true`. A dry run of accept or revert checks current eligibility.

Studio validates the entire group before writing and reads back the result. A missing object, changed prefab file, changed parent transform or hierarchy, changed position or position override, changed source or locked target blocks the operation. Unrelated scene properties survive both directions. Unity's ordinary Undo stack covers scene edits only. **Revert accepted group** also reverses source edits.

Scene moves leave the scene dirty. Save each changed scene in the Editor after accepting. Studio updates the accepted review's file fingerprint when it observes a save of that scene and the previous fingerprint still matches. This allows other saved edits, such as a new title on a different GameObject. An unobserved file change, a changed scene path or a save of a pending proposal can still block the operation. Studio never reloads a scene or replaces its entire contents to resolve a conflict.

## Resume after a restart

1. Reopen the project and load the reviewed scenes. Call `{"action":"inspect"}`. This returns the current ID, revision, alternatives, locks, state and a `checks` entry for each selected target. Compare `before`, `proposed` and `current`. The proposed value is the approved value for an accepted review. Positions are local XYZ coordinates. Source checks use SHA-256 over the UTF-8 bytes including any byte-order mark. A missing target has a null current value and a conflict explanation.
2. Use the returned values in a request such as `{"action":"revert","reviewId":"<id>","expectedRevision":4,"dryRun":true}`. If the group passes, replace `dryRun` with `confirm:true`. Save the scenes to persist the reversal.
3. When sharing a review, supply `expectedRevision` with each action on that review. It rejects a stale request if another client changed the selection, locks or state, or an observed scene save advanced the receipt. Inspect again before deciding whether to continue.

The project holds one active receipt in `Library/UnityMCP/Studio/review.receipt`. It includes source snapshots in plain text. Keep this file private. Clearing the project's Library loses the receipt. A new review can replace a rejected, reverted or closed review. Closing removes the stored snapshots and ends guarded reversal.

Studio persists `applying` or `reverting` before the first edit. If Unity stops mid-operation or rollback cannot be verified, `inspect` reports `recoveryRequired:true`. Do not repeat the operation. Compare every target with the captured alternatives, reconcile partial writes manually, then explicitly close the receipt with `confirm:true`. Closing does not change the scene or sources. A damaged receipt blocks new reviews. Recover it from a trusted backup or preserve a copy and reconcile the project manually before removing the file.

## Hand off a review

Give a review a `title` when preparing it (1–80 characters). The title appears in Studio and the scene Undo group. Supply an optional `actor` label (1–48 characters) on each tool call that changes the receipt. Both labels use a single line. Actor labels are self-reported and grant no permissions. The recorded `origin` distinguishes the tool, the Studio window and an observed scene save. Studio cannot identify who caused a save.

1. Call `{"action":"inspect","compact":true}` before leaving. Keep its `cursor`, `reviewId` and `revision`. Compact inspection omits the full alternatives and source snapshots. You still get the selected alternative name, costs for all options, selected target checks, locks, `conflictCount` and recovery status.
2. On return, ask for `{"action":"history","cursor":"<cursor>","reviewId":"<id>"}`. The last 64 Studio transitions remain available even after a review closes. Filter by any combination of `reviewId`, `actor` and `title` using exact, case-sensitive matches. Use the ID to distinguish reviews with the same title.
3. Check `cursorExpired` first. If true, the returned interval may be incomplete. Inspect the active review again. A true `truncated` means older events have been dropped, even if your cursor still covers the requested interval.
4. Compare `scanned` (all transitions in the retained interval) with `actionCounts` (matching events by action). Accept and revert each record a start and an outcome. A verified rollback records `rollback`. The result cursor always advances to the latest retained transition, even if nothing matched. Keep a separate cursor for each filter you follow.

In the Studio window, open **History** to search the retained events by label, ID, action, state, alternative, UTC time, origin or target. The window shows newest first and can copy matching entries as JSON. The tool returns oldest first. Entries include the revision, selected transform and source counts, total locks across alternatives and, for locks, unlocks and saves, the target ID or path. Older receipts may lack attribution and scope details (`hasScope:false`). History omits source snapshots but retains labels and paths, so keep secrets out of labels. A manual move followed by Undo between checks can leave no trace.

## Run the Studio tests

The `UnityMCP.Tests.StudioTests` EditMode fixture creates and removes a uniquely named test scene and prefab. Run it in a disposable project with the `WritesProjectAssets` category enabled.

Unity refuses to open an additive scene alongside an untitled startup scene. In batch mode, the fixture can replace a sole clean startup scene. When a previous fixture leaves that sole untitled scene dirty, a disposable test runner may set `UNITY_MCP_STUDIO_DISPOSABLE_PROJECT` to the exact absolute path of its disposable project for that process. This permits the fixture to discard that startup scene. Interactive Editors always retain their untitled scenes.

## Verify the workbench on a graphics device

Run the `UnityMCP.Tests.StudioTests` EditMode fixture on a disposable project. `WorkbenchCallbacksReviewSourceCostLocksAcceptanceAndRejection` uses the real window callbacks against a saved scene and an imported C# source. It checks selection, alternatives, movement cost, group locks, source readback, rejection and reversal. The tool’s `costs` entries report the same world-space movement and affected file and transform counts displayed by the window.

`FixedCameraRendersAlternativesAndMatchesAcceptedAndRevertedScenes` creates a modular timber dock and gangway. It renders both alternatives through the workbench camera, compares their pixels, accepts one and compares the live layout against its preview. Reversal must reproduce the baseline image. Use a graphics-backed Editor for this test and omit `-nographics`. A null graphics device causes an explicit skip.

Set the test process environment variable `UNITY_MCP_STUDIO_EXPORT_FRAMES=1` to retain the five verified frames and review receipt in `Library/UnityMCP/StudioDemo/<reviewId>/`. The output contains baseline, wide layout, narrow layout, live accepted layout and live reverted layout PNGs. Each test run receives its own directory.

## Verify a save repair across recompilation

The [source review walkthrough](../showcase/QA/SourceReview/README.md) stages a disposable copy of the ferry project. Studio reviews a change to the save encoder, accepts it, restores the same review after the script reload and reverses the change. The runner builds all three versions with the fault define enabled throughout.

Compare the source digests in `builds.json` and the checkpoint digests in `windows.json`. The original and reverted builds must produce the same defective save. The accepted build must preserve the battery owner. The optional Linux check replays the same actions, compares the corrected save byte for byte and finishes the route with each valid save in a fresh server process.
