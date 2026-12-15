# Repairing a scene target

Use `unity_repair` in Edit mode to inspect an explicit object, preview a desired state, apply it and verify the result. The scene stays open for inspection and saving. The tool supports a GameObject's active state, a renderer's enabled state, a 3D collider's enabled state and a uGUI Button's interaction and callback binding.

## Repair a button

When a click fails, use [`unity_trace_control`](control-trace.md) with the intended control and the failed click point. Check the first hit, listener and prefab layers. Preview the repair on the Button or its owning GameObject. Use screen pixels from the bottom left.

```json
{"action":"preview","repair":"button","target":{"hierarchyPath":"/Canvas/Menu/Continue"},"x":512,"y":240}
```

Review `plan.edits`, especially the object path and before/after values of each field. A parent CanvasGroup affects its entire subtree. The plan includes the subtree size and guards against membership changes. Confirm that these gates are accidental. A menu can deliberately disable Continue until a save exists.

The tool can enable the Button, restore interaction, lift inherited CanvasGroup interaction and raycast gates, change an Off listener to RuntimeOnly, or restore a broken method override from its immediate prefab source. Method recovery requires a matching receiver and argument signature. Changes stay on the scene instance. The tool requires a standard Button with one persistent listener and an active hierarchy. Inspect `plan.blockers` when `wouldChange` is false. It never picks among listeners or guesses a missing target.

Repeat the same target and point with the reviewed hash.

```json
{"action":"apply","repair":"button","target":{"hierarchyPath":"/Canvas/Menu/Continue"},"x":512,"y":240,"expectedPlanHash":"<planHash>"}
```

Apply recomputes the plan and rejects stale evidence. It checks the resulting method binding, interaction and hit receiver, then sends a left click directly to the Button with a temporary isolated event. The original event is restored immediately. `verification.isolatedClicks` must be one. Omitting both coordinates skips the hit test, so an overlay could still intercept input. `projectCallback` stays `unobserved` because dispatching project handlers could change game state. Test the actual outcome separately in Play mode.

If verification fails, the tool undoes the repair and compares the new inspection with the preview. Check `rolledBack` and inspect the scene if it is false. On success, use `{"action":"accept","checkpoint":"<token>"}` to verify again and close the checkpoint, or `{"action":"revert","checkpoint":"<token>"}` to restore only the reviewed fields. A changed listener, conflicting field or changed prefab source value can invalidate the checkpoint. Save the scene after accepting.

## Require a Play Mode outcome

To check that Continue opens the intended panel, start with a saved scene. Add the expected transition to both preview and apply. For duplicate names or labels, choose the exact Button and panel by ID. The checkpoint uses their saved global IDs across domain reloads.

```json
{"action":"preview","repair":"button","target":{"hierarchyPath":"/Canvas/Menu/Continue"},"observe":{"hierarchyPath":"/Canvas/LevelSelect"},"expectActive":true}
```

1. Review the plan. Repeat with `"action":"apply"` and the matching `expectedPlanHash`. Check for `requiresPlayVerification:true`. Edit mode still uses only the isolated click.
2. Enter Play Mode with the repaired scene loaded. Check the intended button and any dynamic handlers with `unity_trace_control` and `includeRuntime:true`. **The actual click can invoke project code, including runtime listeners, and have effects outside the scene.** Only approve it when those effects are intended.
3. Call `unity_repair` with the returned checkpoint.

```json
{"action":"verifyPlay","checkpoint":"<token>","confirmClick":true}
```

The tool checks the exact saved Button, its persistent binding, interaction and the optional hit at the reviewed coordinates. It calls that Button's left-click handler directly. Without a point this bypasses hit testing. It measures the selected GameObject's `activeSelf` immediately before and after the synchronous call. The state must change to `expectActive`. A preexisting match, delayed animation, destroyed target or missed transition cannot pass. An observed transition proves the outcome during dispatch, without identifying which listener caused it.

4. Inspect `runtimeVerification`, including `dispatchStarted`, `status`, `before` and `after` when available. Stop Play Mode. Accept the checkpoint in Edit mode only after `verified:true`, or revert it. A failed runtime check blocks acceptance. Revert restores the reviewed scene fields only. It cannot undo external callback effects.

Each approved Play Mode attempt is recorded before dispatch. Repeating `verifyPlay` on that checkpoint returns the cached receipt, including failures and interruptions, without clicking again. To try again, revert and review a new plan. Checkpoints survive domain reloads within the same Editor session. They expire on Editor restart. If a target lacks a stable saved identity, save the scene first or omit `observe` and `expectActive` for isolated verification only.

## Restore an inactive bridge

Before testing a build, call `{"action":"checkBuildScenes"}` without a target. It reads the Editor's build scene list and reports missing or repeated enabled scenes, or an empty enabled list. The report counts all findings and includes the first 64 entries. Resolve uncertain scene references in Build Settings or the intended Build Profile. A custom build script can supply its own list.

1. Open a scene containing the inactive bridge. In the showcase the object is **Copper suspension footbridge**.
2. Preview that object's activation.

```json
{"action":"preview","target":{"hierarchyPath":"/Copper suspension footbridge"},"repair":"activate"}
```

3. Inspect the target ID, findings, property and before/after values. Repeat the request with `"action":"apply"` and `"expectedPlanHash"` set to the returned `planHash`. Apply verifies the written property and returns `activeInHierarchy` and a checkpoint. An inactive ancestor can still keep the object hidden.
4. To keep the edit, send `{"action":"accept","checkpoint":"<token>"}` and save the scene. To undo the activation, send `{"action":"revert","checkpoint":"<token>"}`. Revert checks the target identity and expected current value before restoring the original property. Other edits stay intact. A development player needs rebuilding to include a saved scene change.

Use `enableRenderer` or `enableCollider` for the other supported repairs. If a GameObject has multiple matching components, select a specific component by `instanceId` or `globalId`. Duplicate hierarchy paths require an ID as well. A preview with only the target returns findings about disabled components, inactive ancestors, missing scripts, empty mesh references and material slots. Restoring a missing asset or script requires an explicit identity.

Apply and revert support Editor Undo. Checkpoints live in the current Editor session and target the original loaded object. A conflicting property value yields `STALE_CHECKPOINT`. Reinspect after undo, scene reload or an intervening edit.
