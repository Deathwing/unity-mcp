# Inspect Blender and stage a Unity model

Use `unity_blender` to check the artist's current selection and export a new FBX into the scoped Unity project. A static export prepares a [model revision](model-revision.md). An animated export packages a skinned model and one baked clip. Neither mode edits a Unity scene or replaces an existing asset.

## Arm one project

1. Restart the MCP server with this checkout and set its Unity project. The tool works with the Editor closed.
2. In Blender 5.2, use **Preferences → Add-ons → Install from Disk** to install [unity_stage.py](../examples/blender-stage/unity_stage.py). Enable **Stage Unity Model Revision**. Replace older versions of the add-on before using the live tool.
3. Choose **File → Export → Arm Unity MCP for 15 minutes**. Enter the absolute local project root containing `Assets` and `ProjectSettings/ProjectVersion.txt`. Leave **Allow staging selected hierarchy to Assets** clear for inspection alone. Enable it only if the artist wants to allow exports.
4. In Object Mode select just one top-level object. Use Metric or None and unit scale 1. Call `unity_blender` with `{"action":"inspect"}`. Review the selection count, first 32 names and types, and the separate `result.static` and `result.animated` readiness reports. Each export checks the selection again and uses the hierarchy selected **when Blender handles the request**.
5. Choose **File → Export → Disarm Unity MCP** when finished. Opening a different file or disabling the add-on also disarms it. A session ends after 15 minutes or 512 handled requests.

The add-on opens no network listener. It accepts two fixed operations through `UnityMcpStage/Live` and never accepts a script, output directory or project path from a request. Use a trusted local project and add the mailbox to your project's ignore rules. Any process with write access to this folder can request the enabled operations and forge replies. Keep staging on one filesystem with hard links, free of symlinks and junctions. Avoid concurrent directory changes while using it.

## Stage a static prop

Select a local, visible hierarchy of empty objects and meshes with no modifiers, animation, shape keys or constraints. Use a fresh revision name and the existing Unity object's scene path.

```json
{"action":"export","revision":"Bridge_03","target":"/Harbour/Bridge"}
```

Wait for Unity to import the FBX. Pass the returned `result` object to `unity_model_revision` for preview. Review the [static workflow](model-revision.md) before applying changes.

## Export and verify a skinned model

Select only the local armature root in pose position. Parent the meshes under it. Each mesh needs one enabled Armature modifier referencing that root, vertex groups and positive weights to deform bones on every vertex. Use a single local active action with at least two keys on an unmuted location, active rotation or scale channel of an existing pose bone. Bake constraints and drivers to keys first and remove them, along with NLA tracks and other modifiers. Keep the scene frame range around the action, with 1–3,600 frame intervals. The exporter samples every frame, skips other actions and adds no leaf bones.

```json
{"action":"export","revision":"Wave_01","animated":true,"timeoutMs":30000}
```

1. Check `result.sourceAsset`, the action, bone count, frame range and fps. The manifest at `UnityMcpStage/Wave_01.manifest.json` includes the FBX SHA-256, byte count, object matrices and export settings. Texture files stay in place. The exporter strips texture paths.
2. In Unity, wait for automatic import or call `unity_manage_asset` with `{"action":"import","path":"Assets/UnityMcpStage/Wave_01.fbx"}` if the authoring root permits that path. Import changes the AssetDatabase and creates metadata.
3. Select the FBX in the Project window. Under **Rig**, use **Generic** for a generic skeleton and check the root. Under **Animation**, enable **Import Animation** and apply any changes. Scrub the imported clip to check bone motion, deformation, scale and orientation. Check duration against `(end - start) / fps`. Unity can assign a different clip name from the Blender action.
4. Use the imported clip in the intended Animator controller after review. [Model migration](asset-migrate.md) can preview compatible renderer and bone mappings for an existing character. It retains the existing controller. Animated exports produce no static preview request.

For a manual export without arming, use **File → Export → Stage Unity Model Revision**. For a character, select **Skinned model and active action** and leave the Unity scene path blank.

## Recovery and testing

Only one request can be pending. The default timeout is 15 seconds, configurable from 500 to 60,000 ms. Cancellation and timeout stop waiting. Blender may finish an export already underway. Check the manifest and `Assets/UnityMcpStage` before retrying with a fresh name. The FBX publishes last, so an interrupted export can leave just the JSON. If Blender crashes, confirm the previous session has ended before clearing leftover files in `UnityMcpStage/Live` and re-arming.

Run the background tests from this repository with **new absolute** fixture paths under an existing scratch directory.

```sh
blender --background --factory-startup --disable-autoexec --offline-mode --python-exit-code 1 --python examples/blender-stage/smoke.py -- /scratch/Static
blender --background --factory-startup --disable-autoexec --offline-mode --python-exit-code 1 --python examples/blender-stage/rig_smoke.py -- /scratch/Rig
```

The rig fixture has one bone, a unit cube and a `Wave` action spanning frames 1–25 at 24 fps. With Blender 5.2.2 and Unity 6, Unity imported a one-second clip named `Scene`. Sampling the animation moved a mesh vertex by about 0.675 Unity units.

For a live check, append `live` after a fresh path such as `/scratch/Live` in the second command. The background script polls for 45 seconds. In another terminal run both calls within that window. The script reimports the FBX and checks that the skin follows the rig and the pose changes.

```sh
node bin/cli.cjs --project /scratch/Live call unity_blender '{"action":"inspect"}'
node bin/cli.cjs --project /scratch/Live call unity_blender '{"action":"export","revision":"Wave_01","animated":true}'
```
