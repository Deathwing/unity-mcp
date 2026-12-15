# Rig a neutral biped with Character Lab

Use `unity_character_lab` in Edit Mode to turn one static mesh you own into a Generic rig. Preview the joint positions and inspect four baked poses before approving any writes. The result is a new prefab containing an Animator, a 17-bone hierarchy and a SkinnedMeshRenderer, plus a separate copy of the mesh with skin weights and bind poses. The original mesh, materials and scene object remain in place.

## Choose a source

Select the **GameObject that owns the MeshFilter and MeshRenderer** in a loaded scene. Use a readable mesh saved under `Assets` with one saved material per submesh. Keep the Editor outside Prefab Mode. The builder works in mesh-local units, independent of the scene transform. It copies material references. It does not duplicate scene scripts, children, scale, colliders or other components.

- Use an upright T-pose facing +Z with +Y up, the left hand on the negative X side and the right hand on positive X. Separate the feet, extend both arms to near shoulder height and remove props. Changing the scene rotation won't fix incorrect mesh axes.
- The mesh must be 0.05–500 units tall, with arm span 72–145% of height and depth 2.5–55% of height. Use 48–30,000 vertices, 24–60,000 indexed triangles and 1–16 triangle submeshes. The vertex and index buffers together must fit within 16 MiB. Clean up unused vertices and degenerate faces.
- Start with a mesh without skinning, bind poses or blend shapes. The builder estimates joint positions from body proportions, hand height, foot separation and surface depth. It cannot infer arbitrary anatomy, finger joints, clothing constraints or complex topology.

## Preview and adjust

Choose a new prefab name inside an existing authoring folder. The following preview also reserves a proposed name for the mesh, `Assets/Characters/Runner_Skin.asset`. Preview itself writes neither file.

```json
{
  "action": "preview_rig",
  "target": {"hierarchyPath": "/RunnerSource"},
  "assetPath": "Assets/Characters/Runner.prefab"
}
```

Check the proposed `plan.landmarks` and the highlighted skeleton over the wireframe in each `plan.poses[].thumbnailPngBase64`. Each image is a 112 × 112 PNG from an oblique front view. Read the pose rows and weight counts even if the silhouette looks good. Two limbs overlapping from this angle can hide incorrect weights.

To move a joint, repeat the preview with a `landmarks` object. Copy exact joint names from the preview and set absolute XYZ positions in the source mesh's coordinates. For a one-unit-tall example centered on X and Z with its feet at zero, a small elbow adjustment could be `"landmarks":{"RightLowerArm":[0.28,0.76,0.005]}`. Only supply the joints that need adjustments. Each override must stay inside the mesh bounds, within 7.5% of body height of the proposed landmark, in the correct chain order and on the correct side.

### Read the evidence

The builder scores nearby bone segments for each vertex and normalizes up to four influences. `plan.weights.weightPerBone` follows `plan.boneOrder`. Review the distribution and `blendedVertices`. Unweighted vertices, non-unit weights, vertices more than 18% of height from the skeleton and bones with negligible support block approval.

The preview uses Unity's `SkinnedMeshRenderer.BakeMesh` on a temporary rig. It samples the bind pose, two opposing walking stances and a right-arm reach. These are diagnostic poses. They do not generate animation clips.

- `maxDisplacementHeights` measures maximum vertex travel divided by character height. Rest error must stay within 0.01% of height. In motion, the named hand or foot must move a vertex it primarily influences by at least 4% of height.
- `minEdgeRatio` and `maxEdgeRatio` compare posed edge lengths with rest lengths. Each triangle contributes its three edges. Edges shorter than 0.01% of height are omitted. Ratios outside 0.45–1.8 count as abnormal. Any ratio outside 0.15–3 or more than 2.5% abnormal edges blocks approval.
- `plan.canApply` and `plan.issues` summarize these checks. A pass cannot detect every self-intersection, joint pinch or failure under a different animation. Inspect the intended clips before shipping.

## Save and verify

After reviewing the latest preview, repeat the same request including any landmark edits. Change `action` to `apply_rig` and set `expectedPlanHash` to that preview's `planHash`. Setting `dryRun:true` still returns a preview. Changes to source geometry, asset identity, material dependencies, joints or destinations require a new review. Existing output files and metadata block creation.

The tool checkpoints both destinations, writes the mesh and prefab, reopens the prefab, verifies the bindings and repeats the four pose checks. Expect `applied:true`, `reopenedPoseCount:4`, `meshGuid`, `prefabGuid`, `checkpoint` and `sha256`. Keep that receipt. If generation fails after writing, inspect `recovery`. To restore the checkpoint later, use `unity_manage_asset_checkpoint` with `action:"restore"`, the checkpoint ID, `confirm:true` and the entire `sha256` map as `expectedCurrentSha256`. Scene Undo does not remove these assets.

Instantiate the prefab separately to inspect it with `skin_weights`. For existing Generic animation clips, use [animation retargeting](animation-retarget.md) and review the path mappings. The new Animator has no controller or Humanoid Avatar. Paths include `Hips/Spine/Chest/RightUpperArm/RightLowerArm/RightHand` and `Hips/LeftUpperLeg/LeftLowerLeg/LeftFoot`.
