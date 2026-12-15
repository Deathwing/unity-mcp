# Animation diagnostics

`unity_animation_diagnostics` evaluates an AnimationClip on an isolated copy of its reference skeleton. Use it to find a sample time and bone to inspect when a foot drifts, a pose snaps or root travel looks uneven. Install the updated Unity Editor package.

```json
{"action":"inspect","assetPath":"Assets/Characters/Hero.fbx","clipName":"Walk"}
```

`inspect` describes the clip duration, frame rate, loop and root-curve state, average motion, and available foot, IK and root channels. Imported models with several clips require `clipName`.

```json
{
  "action":"analyze",
  "assetPath":"Assets/Characters/Hero.fbx",
  "clipName":"Walk",
  "footPaths":["Hips/Leg_L/Foot_L","Hips/Leg_R/Foot_R"],
  "rootPath":"Hips",
  "sampleHz":60,
  "contactHeight":0.035,
  "jumpDistance":0.25,
  "jumpDegrees":45
}
```

By default the imported model provides the rig. For a standalone clip, supply `rigPath` for a model/prefab or `target` for a live rig root. The preview root starts at the origin with identity rotation and the source scale. Its child bones use their current local transforms as the reference pose. A manual animation graph plays the clip on the preview transforms and compatible avatar with root motion enabled.

- **Foot slide** is the horizontal travel during intervals whose endpoints lie within `contactHeight` of that foot's lowest sampled height. The report gives duration, distance, mean speed, peak speed and peak time. This ground-contact estimate works best for flat locomotion cycles. Supply explicit paths when a generic rig uses unconventional bone names. Humanoid rigs use the avatar's foot mapping.
- **Bone jitter** counts successive local displacements that reverse by more than about 134 degrees and both exceed 0.001 units. Rotational reversals use a minimum 0.5 degrees. A jump candidate exceeds the selected distance or angle in one sample interval. Check the reported maxima and times against the authored motion. Reversal and jump counts depend on sample rate.
- **Root motion** reports net world translation, accumulated travel and rotation, mean speed, and the difference between the starting and ending orientations of the selected root. The default root is the rig root. Choose a locomotion or hips bone with `rootPath` for clips authored in-place.
- **Foot IK** is available for humanoid clips with a valid, unoptimized humanoid avatar. Set `compareFootIK:true` to repeat the clip using Unity's clip-playable foot IK. Compare `feet` against `feetWithIK` and inspect the maximum positional difference across the two runs.

The sample grid spans one clip cycle. A looping clip ends just before it wraps to its first pose. An analysis accepts up to 512 transforms, 1200 intervals and 160000 bone samples across both IK passes. Use a lower sample rate for a long clip or a large skeleton.
