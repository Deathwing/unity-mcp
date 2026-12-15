# Retarget a generic animation clip

Use `retarget_animation` in Edit Mode to create a new `.anim` for another rig. By default it redirects curve paths while keeping the original values and timing. Add `sourceRig` to [convert motion between two rest poses](#convert-rest-poses) when the bones differ in length or orientation. Both modes leave the original clip, rigs, Animators and controllers untouched. For humanoid motion, use `manage_animation_import` with `action:"bake_clip"` and a compatible Avatar.

## Review a mapping

Start with `animation_diagnostics` and `action:"inspect"` to identify a clip. Pass `clipName` for a model with multiple clips. Use the root that will play the animation as `target`. This can be a prefab or model path, or a scene GameObject handle. Prefer an ID for duplicate scene names.

```json
{
  "action": "preview",
  "assetPath": "Assets/Motion/Walk.anim",
  "target": "Assets/Characters/Scout.prefab",
  "outputPath": "Assets/Generated/ScoutWalk.anim",
  "mappings": [
    {"from":"Hips","to":"Rig/Pelvis"},
    {"from":"Hips/Leg/Foot","to":"Rig/Pelvis/Leg/Ankle"}
  ],
  "matchByName": true
}
```

Each `from` must occur in the source clip. Paths are relative to the playback root, case-sensitive, with `""` for the root itself. A pair maps exactly one path. Descendants need their own mapping if they do not resolve automatically.

1. An explicit mapping takes priority.
2. Otherwise the tool looks for the identical path in the destination hierarchy, including inactive children.
3. With `matchByName:true`, a missing path can resolve by its final name when unique among animated source paths and in the destination hierarchy. The default is false.

Read `mappedPaths` and `problems`. Duplicate destinations, ambiguous paths, unmatched bones and unsupported component properties prevent creation. Fix the hierarchy or supply exact pairs and preview again. Each list shows up to 64 rows with omitted counts. A compatible plan covers every binding, including entries outside the displayed rows.

## Convert rest poses

Put each rig in its intended rest pose, or use prefab or model roots that already hold those poses. The source rig must have the paths animated by the clip. The tool takes the current local position, rotation and scale from each Transform. It does not infer a rest pose from the first animation frame or invert mesh bind matrices.

```json
{
  "action": "preview",
  "assetPath": "Assets/Motion/Reach.anim",
  "sourceRig": "Assets/Characters/Guide.prefab",
  "target": "Assets/Characters/Scout.prefab",
  "outputPath": "Assets/Generated/ScoutReach.anim",
  "mappings": [{"from":"Arm/Hand","to":"Skeleton/Arm/Palm"}],
  "poseSpace": "world",
  "sampleRate": 60
}
```

In the preview, inspect `pose.bones` for per-bone sample counts, converted channels and translation multipliers. The first 32 bones are shown. `pose.restPoseHash` covers both hierarchies along every animated path, including static parents. A change to either rest pose or the conversion settings invalidates the plan.

| Setting | Effect |
| --- | --- |
| `poseSpace:"world"` (default) | Transfers each bone's rotation change in a common coordinate system. The selected roots share a parent frame. Their own rotations count, while external scene containers are ignored. Translation offsets rotate from the source parent's rest basis into the destination parent's rest basis. |
| `poseSpace:"local"` | Applies the change in the bone's local axes to its destination rest rotation. Translation offsets keep their parent-local direction. |
| `positionScale` | Multiplies translation offsets before adding the destination rest position. By default each non-root bone uses the ratio of target to source rest offset lengths. A root or two zero offsets use 1. If only one offset is zero, pass a multiplier explicitly. Range 0.0001–10,000. |
| `sampleRate` | Samples per second, 1–120. Defaults to the source frame rate. Each animated bone also gets samples at all its original key times and both clip endpoints. |

For example, a hand resting two units from its parent receives twice the translation offset of a source hand resting one unit away. To retain distances in local units, set `positionScale:1`. Both modes apply scale changes as ratios to the target rest scale. World mode expresses those ratios in the destination axes and refuses changes that would require shear.

Each converted bone must keep the same nearest animated ancestor after mapping. Unanimated intermediate bones can differ. The tool evaluates continuous Transform position, scale, complete quaternion and raw Unity Euler curves. It fills missing vector components from the source rest pose and writes only animated property groups unless you request [foot contact correction](#correct-foot-contact). It uses normalized quaternions with continuous signs and linear component interpolation between samples. If the combined absolute Euler changes reach 180° between samples, increase the rate or add intermediate keys.

Conversion requires positive scales, a clip with positive duration and exposed Transform paths. World mode requires uniform parent rest scales. Stepped curves, additive reference poses, root-motion channels, RectTransforms, component properties and object-reference curves are unsupported in this mode. The limits are 12,000 regular sampling intervals, 4,096 output curves and 200,000 output keys.

## Correct foot contact

When a source foot stays planted but its retargeted motion slides or sinks, add `contacts:{}` to a pose conversion preview. The tool follows each source foot through its animated ancestors, identifies intervals near the ground with little movement, then rotates the corresponding target leg to hold the foot still. Omit `contacts` to keep the original conversion.

```json
{
  "action": "preview",
  "assetPath": "Assets/Motion/Step.anim",
  "sourceRig": "/SourceRig",
  "target": "/TargetRig",
  "outputPath": "Assets/Generated/Corrected.anim",
  "sampleRate": 30,
  "contacts": {
    "feet": [
      {"from":"Pelvis/Hip/Knee/Foot","to":"Pelvis/Hip/Knee/Foot","pole":[0,0,1]}
    ],
    "sourceGround": 0,
    "targetGround": 0,
    "height": 0.03,
    "maxSpeed": 0.1,
    "minSeconds": 0.08,
    "blendSeconds": 0.08,
    "maxCorrection": 0.5
  }
}
```

The numeric settings above are the defaults. Use distances in Unity units in the common root-parent frame. The horizontal ground planes refer to the **foot Transform pivot**. For an ankle pivot 0.1 units above the floor when planted, set the corresponding ground height to 0.1.

- **Select feet.** With no `feet` array, the tool looks for source bones named Foot, LeftFoot, RightFoot, Foot.L or Foot.R, ignoring case, namespace prefixes, underscores and periods. Alternatively pass one to four exact source paths. An animated foot follows its curve mapping. For an unanimated foot with a different target path, use a `{from,to}` pair. A pair must agree with existing curve mappings and animated ancestry.
- **Detect plants.** Both ends of a sample interval must be within `height` of `sourceGround`. Three-dimensional pivot speed must stay below or equal to `maxSpeed` in units per second for at least `minSeconds`. The grid includes regular sample times, both endpoints and original keys on the selected source chains. If no foot qualifies, the preview refuses the request. When only some feet qualify, the other feet keep the uncorrected animation.
- **Anchor and blend.** Each plant keeps the target foot's initial horizontal position and sets its height to `targetGround`. `blendSeconds` eases the correction into the swing on either side. Away from a plant, the solver also raises a corrected foot if its pivot falls below the ground. It preserves the sampled segment lengths, pelvis motion and foot orientation by writing upper leg, knee and foot quaternion curves.
- **Resolve simultaneous plants.** Each target foot needs a direct knee parent and upper leg grandparent below the selected rig root. Separate legs solve independently, even if they need opposite shifts. Shared joints, nonuniform chain scales, degenerate segments, unreachable anchors and displacements above `maxCorrection` block creation. The solver uses the existing bend direction. For a straight knee, supply a nonzero `pole` direction in the common frame, such as `[0,0,1]` for forward.

Read `pose.contacts.feet[].intervals` for start and end times in seconds and the target anchor. Compare `before` and `after` inside `pose.contacts`. `slideDistance` sums horizontal travel within plants. `maxAnchorError` measures the largest planted distance from the anchor. `maxPenetration` covers all sampled times for feet with a plant. `simultaneousSamples` counts overlapping plants and `conflictingSamples` flags samples where their correction offsets differ by more than 0.001 units from the first planted foot.

Measurements use forward kinematics on the generated curves. Check interpolation between samples, loop seams and actual sole clearance in the destination rig. Increase `sampleRate` for fast steps. The solver uses independent two-link legs and does not evaluate toe roll, runtime constraints or controller blending. Limits are 64 plants per foot, 12,001 sample times and 16,000 combined foot samples. The pose hash includes the settings and static joints used for detection and correction.

### Fit a destination slope or steps

Replace `targetGround` with `contacts.surface` to bake a walk for a specific scene placement. For example, use the following contact settings on a rig whose foot pivots lie on the soles and whose local foot +Y points up.

```json
{
  "contacts": {
    "surface": {
      "target": "/Course/Stairs",
      "align": true,
      "offset": 0,
      "maxSlope": 45,
      "probe": 2
    }
  }
}
```

Select one active GameObject by unique name, hierarchy path or object ID. Its hierarchy must be separate from both rigs and in the destination rig's loaded scene. The destination parent frame can translate and rotate around world Y. It must remain upright with unit scale and no shear.

- Use 1–64 active Unity Terrains or enabled static box, sphere, capsule, mesh or terrain colliders. Triggers and unrelated objects are ignored. Keep rigidbodies out of this hierarchy. Terrain sampling uses the heightfield, normals and holes directly with identity rotation and unit scale. A Terrain takes precedence over its companion TerrainCollider.
- The source still uses `sourceGround` for detection. Each plant uses the surface under its initial target XZ. During swings the solver checks the blended pivot against the surface at its current XZ. Each vertical query must find one support within `probe` units above or below the pivot (0.01–100, default 2). The solver uses the first hit from above per collider. Use separate shapes for distinct layers and avoid overlapping steps, exact seams, overhangs and gaps. Missing or ambiguous support, slopes above `maxSlope` (0–80 degrees, default 45), unreachable poses and corrections exceeding `maxCorrection` block creation.
- `offset` adds a vertical pivot clearance in units (0–10, default 0). `align` defaults to false. Enable it to rotate local foot +Y onto the plant normal with the shortest turn, blending through the same transition as position. Alignment refuses a foot facing away from the support. Inspect the result on the actual shoe mesh, since only its pivot is sampled.

Review `pose.contacts.surface` for the geometry count, probe count, sampled pivot height range (including clearance), steepest slope, `geometryHash` and `sampleHash`. Each interval reports its anchor, supporting component ID and normal in the target parent frame. Compare `before.maxNormalErrorDegrees` and `after.maxNormalErrorDegrees` for planted samples. Apply rechecks the geometry and all sampled heights and normals against the reviewed plan. Preview again after moving the rig or changing the surface. Without a motion track the baked clip assumes static geometry at the reviewed placement.

### Ride a moving platform

Add `motion` to `contacts.surface` when the supporting colliders move together. For a one-second character clip, the following trajectory moves a platform 0.15 units right and 0.05 units up while tilting it ten degrees about its own pivot.

```json
{
  "contacts": {
    "surface": {
      "target": "/Course/Lift",
      "align": true,
      "motion": {
        "keys": [
          { "time": 0, "position": [0, 0, 0] },
          { "time": 1, "position": [0.15, 0.05, 0], "rotation": [0, 0, 10] }
        ]
      }
    }
  }
}
```

Choose one trajectory source.

- **Explicit keys** use world-space displacement and world-axis Euler angles in degrees relative to the selected object's scene placement. Each key supplies position, rotation or both. An omitted channel defaults to zero at that key. Supply 2–1,024 strictly increasing times in seconds from zero through the character clip's duration. Start at zero displacement and rotation. Components are limited to ±10,000 units and ±360 degrees. Translation interpolates linearly. Rotation takes the shortest quaternion arc, so add intermediate keys for large turns or full revolutions.
- **Animation clip** uses `"motion": { "assetPath": "Assets/Lift.anim" }`, optionally with `clipName`. Use a matching-duration generic clip with continuous root Transform position and raw Euler or complete quaternion curves. The solver applies the change from the first local pose through the platform parent's rotation to the current scene placement. Place the platform at its intended time-zero pose before preview. The parent must have unit scale and no shear. Curves for children, scale, objects, additive motion and Animator root motion are unsupported. The limit is 16,384 curve keys.

Keep the character and platform on independent hierarchies. Use one rigid collider hierarchy without a Rigidbody. Terrain and deforming geometry cannot move in this mode. The solver inserts trajectory key times into the contact grid and transforms each probe into the colliders' original frame. It never plays the platform clip, invokes its events or moves the scene objects. Only the character clip is written. Play the platform motion separately in sync with that clip. Use enough samples to resolve fast turns, clearance between samples and changes in slope.

At touchdown the solver stores the support point and orientation relative to the platform. With `align:true` it first aligns foot +Y to the support normal. With `align:false` it uses the foot's incoming orientation. Both follow subsequent platform rotation while planted, preserving vertical pivot clearance. The solver rejects a lost or changed supporting collider, ambiguous turns, excessive corrections and unreachable goals.

Compare each interval's `anchor` and `endAnchor`. In moving mode `slideDistance` measures horizontal slip in the original platform frame. `maxAnchorError` measures 3D drift and `maxOrientationErrorDegrees` measures angular drift relative to the moving plant. `plantedTravel` counts 3D travel in the target parent frame, including movement supplied by the platform. A carried foot can travel far with near-zero slip. Review `pose.contacts.surface.motion` for sample count, pivot, maximum displacement, angular excursion and trajectory hashes. Changing the motion input, clip curves or sampled path requires a new preview.

## Create and verify

Repeat the request with `action:"apply"` and `expectedPlanHash` set to the preview's `planHash`. A changed clip, mapping, destination identity or output path requires a new preview. `dryRun:true` always previews. The destination must be unused and within the authoring root. The write persists to disk outside scene Undo.

Both modes preserve clip settings and animation events. Path-only remapping also keeps object-reference curves, key tangents and frame rate. Review event receiver methods on the destination before playback. The tool never plays the clip or verifies what an event handler does. Inspect the new asset and evaluate it against the destination rig with `animation_diagnostics` before assigning it.

The tool accepts up to 512 explicit mappings, 4,096 rig transforms, 4,096 bindings, 200,000 keys and 1,024 events. Object references must be persistent assets or null. Optimized rigs with hidden transforms need an exposed hierarchy.
