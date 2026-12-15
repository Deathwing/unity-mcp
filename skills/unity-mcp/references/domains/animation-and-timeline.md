# Animation, Animator and Timeline — Unity 6

## Tools

| Need | Call |
|---|---|
| Inspect controller: layers, states, params, clips | `manage_animation {action:"get_animator_info"\|"get_states"\|"get_parameters"\|"get_clips", target}`; `get_clip_info {assetPath}` (length, curves, events, loop). `get_states {layerIndex}` lists one layer's top-level states with a `transitionCount` only |
| Transition details, Any State, nested machines and blend trees | `manage_animation {action:"get_controller", assetPath}` |
| Drive a parameter live (play mode) | `manage_animation {action:"set_parameter", target, parameterName, parameterValue}` |
| Author controllers/clips | `manage_animation`: `create_controller`, `add_layer`, `add_state_machine`, `add_parameter`, `add_state`, `set_default_state`, `add_transition` (AnyState/Entry/Exit), `create_blend_tree`, `create_clip`, `set_curve`, `remove_curve` (requires `confirm:true`), `assign_controller`; `get_clip_info {includeKeys:true}` reads keyframes/tangents. `dryRun:true` validates without mutations. Asset edits save immediately; use standalone calls or `batch transactional:false`. |
| Import settings (rig, loop, root motion) | `run_command` on `ModelImporter` (`animationType`, `clipAnimations`) → `manage_asset import` |
| Layer settings and animation events | `manage_animation update_layer {assetPath,layerIndex,weight?,blendingMode?,avatarMask?,iKPass?}`; `remove_layer {layerIndex,confirm:true}`. `add_event {assetPath,event:{time,functionName,floatParameter?,intParameter?,stringParameter?,objectReferenceParameter?}}`, `remove_event {eventIndex,confirm:true}`, `set_events {events,confirm:true}`; get_clip_info reads every event parameter. |
| Timeline assets and director bindings | `manage_timeline`: `status`, `create`, `get`, `add_track`, `update_track`, `remove_track`, `add_clip`, `update_clip`, `remove_clip`, `assign`, `bind`, `evaluate`. Requires `com.unity.timeline`; asset writes support dryRun, removals require confirm. |
| Watch it move | play mode → `record start` → `mark` → `stop` (contact sheet) |

## Recipe: locomotion controller

1. Rig: humanoid models → Animation Type *Humanoid* (retargeting, IK);
   generic for everything else. All clips for one rig share its Avatar.
2. Clips: loop time on cycles (idle/walk/run), *Loop Pose* to hide seams;
   root-motion clips: bake Y/rotation into pose unless the motion is wanted.
3. Controller: params `Speed` (float), `Grounded` (bool), `Jump` (trigger).
   Base layer: Idle/Walk/Run as a 1D blend tree on `Speed`; Jump/Fall states
   with transitions on `Jump` / `Grounded`.
4. Transitions: *Has Exit Time* OFF for input-driven transitions (else they
   wait for the clip to finish); short durations (0.1–0.25 s);
   interruption source set where responsiveness matters.
5. Code: cache `Animator.StringToHash("Speed")`, set params in `Update`;
   move with root motion (`OnAnimatorMove`) OR code — not both.
6. Use `manage_animation` authoring actions, then `get_controller` to confirm
   states, transitions, conditions, nested machines and blend-tree children.
   For nested machines, pass `stateMachinePath:"Locomotion/Combat"`.

## Timeline recipe

1. `manage_timeline create {assetPath:"Assets/Cutscene.playable",frameRate:30}`;
   `add_track {assetPath,trackName:"Actor",trackType:"Animation"}`;
   `add_clip {assetPath,track:"Actor",clipAsset:"Assets/Move.anim",start:0,duration:1}`.
   Supported tracks: Animation, Audio, Activation, Control, Playable, Signal,
   Marker and Group. `parentTrack` creates grouped/override tracks.
2. Tracks bind to scene objects via `director.SetGenericBinding(track,
   obj)` — bindings live on the DIRECTOR in the scene, not in the asset. A
   prefab'd director loses bindings unless they are set in the prefab.
3. Signals (`SignalEmitter` + `SignalReceiver`) for gameplay events; Activation
   tracks for toggling; Cinemachine track for shots.
4. `assign {assetPath,target:"Director"}` adds/assigns a PlayableDirector;
   `bind {assetPath,target:"Director",track:"Actor",binding:"Actor"}` binds it.
   GameObjects automatically resolve Animator/AudioSource for those track types.
   `evaluate {assetPath,target:"Director",time:0.5}` previews in edit mode;
   capture per time with `camera_capture`. `get` returns nested track paths and
   clip indices for edits. Asset writes are not transactional-Undo safe.

## Verify

### Extended animation and Timeline tools

- `manage_animation_import get/configure` reads ModelImporter settings, named clip
  ranges, root-motion settings, human bone mappings and source avatars. Changes
  reimport the model. Inspect the resulting Avatar validity and clip settings.
- `bake_clip {assetPath,clipName?,target,path,frameRate,footIK}` evaluates a clip
  on the target Animator and saves generic Transform curves. Humanoid sources
  require a valid humanoid target Avatar; optimized rigs require a visible bone
  hierarchy. Generic clips must animate only Transform properties, with every
  binding matching an existing target path and property. Humanoid
  clips additionally support recognized muscle, root-motion and IK curves;
  mixed component curves and object references are rejected before evaluation.
  `unity_preview_asset` samples generic clips on a sphere. Empty clips,
  humanoid clips and bindings incompatible with that sphere return
  `NOT_SUPPORTED`; use an actual compatible rig for sampling or baking.
  Original
  transforms and Animator event delivery are restored; skeleton inference is not
  provided. Imported models with multiple clips require `clipName`.
- `manage_animation` adds `play_state`, `crossfade`, `get_runtime`, `sample_clip`,
  `configure_animator`, `create_override_controller`, `set_overrides` and
  `get_overrides`. `assign_controller` accepts base and override controllers.
  Play/crossfade/parameter changes require play mode; sample_clip supports edit
  mode with Undo for animated objects. Use get_runtime to check the actual state.
- `manage_timeline` adds `create_signal`, `add_signal`, `update_signal`,
  `remove_signal`, `wire_signal`, `get_reactions`, and runtime play/pause/stop.
  Signal reactions use public void methods with zero arguments or one typed
  boolean/integer/float/string argument. Removals require `confirm:true`.
- Animation clip settings support `applyFootIK`, `loop`, `removeStartOffset`.
  `easeInDuration` / `easeOutDuration` control non-overlap easing. Timeline
  computes overlap blends from clip start/duration; get reports those durations
  separately. Cinemachine tracks require Cinemachine 3 and shot creation needs
  an assigned director `target` and a Cinemachine `camera` handle. Exposed camera
  references are stored on the director; save the scene to persist them.

- Graph: `manage_animation get_controller` matches the intended design;
  inspect destinations and conditions for unreachable or orphan states.
- Behaviour: play mode, `set_parameter Speed 5`, then `wait_for` + `record`
  → contact sheet shows the run cycle; `reflect get_value {target,
  component:"Animator", paths:["…"]}` or a `run_command` reading
  `GetCurrentAnimatorStateInfo(0).IsName("Run")` for the exact state.
- Events: `read_console` after `afterIndex` for logs from animation-event
  handlers (missing receiver methods log "AnimationEvent has no receiver").
- Visual regression of a pose: pause play mode at a known frame, then
  `visual_baseline save/check`.

## Pitfalls

- *Write Defaults* mixed ON/OFF across states in a layer gives values
  "sticking" or resetting; pick one policy per controller.
- A trigger set while no transition consumes it stays set and fires later;
  `ResetTrigger` when cancelling.
- Animator overrides transform values every frame: scripts writing the same
  properties must run in `LateUpdate` or the animator wins.
- *Culling Mode* `CullCompletely` stops animation (and root motion,
  events) off-screen; offscreen-capture tests may see a frozen pose.
- Legacy `Animation` component ≠ `Animator`; clips must be marked Legacy for
  the former. Don't mix.
- Editing a controller while playing changes the asset permanently (assets
  are not reverted on exiting play mode).
- Humanoid clips on a generic rig (or vice versa) silently do nothing.
