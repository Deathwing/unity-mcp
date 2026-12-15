#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class CharacterLabTools
    {
        [MCPTool("character_lab", Tags = new[] { "animation", "character", "authoring" },
            Description = "Inspect or build rigs, analyze skin weights and animation, compare retargeting or solve IK.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "inspect_rig", "compare_retarget", "skin_weights", "analyze_clip", "solve_ik", "apply_ik", "preview_rig", "apply_rig" })]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Scene character root.")]
        [MCPParam("destination", JsonSchema = ReflectionTools.TargetSchema, Description = "compare_retarget: scene root of the receiving humanoid Animator.")]
        [MCPParam("instanceId", Description = "Alternative scene character ID.")]
        [MCPParam("assetPath", Description = "analyze_clip source or new rig .prefab path. Rig also creates sibling _Skin.asset.")]
        [MCPParam("landmarks", Type="object", Description="Optional joint positions in T-pose mesh space, +Y up, +Z forward. Review preview_rig first.")]
        [MCPParam("clipName", Description = "Exact clip name when the asset holds several.")]
        [MCPParam("sampleHz", Type = "integer", Description = "analyze_clip: 1–120 samples a second.")]
        [MCPParam("upper", Description = "IK upper bone path relative to the selected root (empty selects root).")]
        [MCPParam("middle", Description = "IK middle bone path, a direct child of upper.")]
        [MCPParam("end", Description = "IK tip path, a direct child of middle.")]
        [MCPParam("goal", JsonSchema = PhysicsTools.Vec3Schema, Description = "World-space desired IK tip.")]
        [MCPParam("pole", JsonSchema = PhysicsTools.Vec3Schema, Description = "World-space bend direction reference point.")]
        [MCPParam("expectedPlanHash", Description = "Current solve_ik or preview_rig hash for apply.")]
        [MCPParam("dryRun", Type = "boolean", Description = "Return the IK solution without applying it.")]
        internal static object Run(Map args)
        {
            try
            {
                var root = LabInputs.Target(args);
                switch (ToolRegistry.GetString(args, "action"))
                {
                    case "inspect_rig": return Rig(root);
                    case "preview_rig": return CharacterRigBuilder.Run(root,args,false);
                    case "apply_rig": return CharacterRigBuilder.Run(root,args,!ToolRegistry.GetBool(args,"dryRun"));
                    case "compare_retarget":
                        if (!args.TryGetValue("destination", out var destination))
                            return ToolError.InvalidArgs("compare_retarget requires a destination scene object.");
                        return CompareRetarget(root, SceneAuthoringPlan.SceneObject(destination));
                    case "skin_weights": return Skin(root);
                    case "analyze_clip":
                        var clip = AnimationImportTools.ResolveClip(ToolRegistry.GetString(args, "assetPath"), ToolRegistry.GetString(args, "clipName"));
                        return AnimationDiagnosticsTools.Analyze(clip, root, args);
                    case "solve_ik": return Ik(root, args, false);
                    case "apply_ik": return Ik(root, args, !ToolRegistry.GetBool(args, "dryRun"));
                    default: return ToolError.InvalidArgs("Unknown character lab action.");
                }
            }
            catch (ArgumentException e) { return ToolError.InvalidArgs(e.Message); }
        }

        static Map Rig(GameObject root)
        {
            var animator = root.GetComponent<Animator>();
            var humanoid = animator && animator.avatar && animator.avatar.isValid && animator.avatar.isHuman && animator.hasTransformHierarchy;
            var mapped = new List<Map>();
            var missing = new List<string>();
            if (humanoid)
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    var slot = (HumanBodyBones)i;
                    var bone = animator.GetBoneTransform(slot);
                    if (bone) mapped.Add(new Map { ["slot"] = slot.ToString(), ["path"] = AnimationUtility.CalculateTransformPath(bone, root.transform),
                        ["id"] = ToolRegistry.GetObjectId(bone.gameObject), ["worldPosition"] = LabInputs.V(bone.position) });
                    else missing.Add(slot.ToString());
                }
            var transforms = root.GetComponentsInChildren<Transform>(true);
            return new Map { ["humanoid"] = humanoid, ["hasAnimator"] = animator != null, ["avatar"] = animator && animator.avatar ? animator.avatar.name : null,
                ["mapped"] = mapped, ["unmappedSlots"] = missing, ["transformCount"] = transforms.Length,
                ["paths"] = transforms.Take(512).Select(t => AnimationUtility.CalculateTransformPath(t, root.transform)).ToList(),
                ["skinCount"] = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length };
        }

        static Map CompareRetarget(GameObject source, GameObject destination)
        {
            if (source == destination) throw new ArgumentException("Select distinct source and destination characters.");
            Animator MappedAnimator(GameObject root, string role)
            {
                var animator = root.GetComponent<Animator>();
                if (!animator || !animator.avatar || !animator.avatar.isValid || !animator.avatar.isHuman)
                    throw new ArgumentException($"The {role} root needs an Animator with a valid humanoid Avatar.");
                if (!animator.hasTransformHierarchy)
                    throw new ArgumentException($"The {role} rig needs an unoptimized transform hierarchy for bone inspection.");
                return animator;
            }
            var from = MappedAnimator(source, "source");
            var to = MappedAnimator(destination, "destination");
            var shared = new List<Map>();
            var sourceOnly = new List<string>();
            var destinationOnly = new List<string>();
            var missingRequired = new List<string>();
            for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
            {
                var slot = (HumanBodyBones)i;
                var a = from.GetBoneTransform(slot);
                var b = to.GetBoneTransform(slot);
                if (a && b)
                    shared.Add(new Map { ["slot"] = slot.ToString(),
                        ["sourcePath"] = AnimationUtility.CalculateTransformPath(a, source.transform),
                        ["destinationPath"] = AnimationUtility.CalculateTransformPath(b, destination.transform) });
                else
                {
                    if (a) sourceOnly.Add(slot.ToString());
                    if (b) destinationOnly.Add(slot.ToString());
                    if (HumanTrait.RequiredBone(i)) missingRequired.Add(slot.ToString());
                }
            }
            return new Map { ["sourceAvatar"] = from.avatar.name, ["destinationAvatar"] = to.avatar.name,
                ["requiredSlotsCovered"] = missingRequired.Count == 0, ["missingRequiredSlots"] = missingRequired,
                ["sharedSlots"] = shared, ["sourceOnlySlots"] = sourceOnly, ["destinationOnlySlots"] = destinationOnly };
        }

        static Map Skin(GameObject root)
        {
            var rows = new List<Map>();
            long budget = 2000000;
            foreach (var renderer in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mesh = renderer.sharedMesh;
                var row = new Map { ["rendererId"] = ToolRegistry.GetObjectId(renderer), ["mesh"] = mesh ? mesh.name : null };
                rows.Add(row);
                if (!mesh || !mesh.isReadable) { row["status"] = "mesh_missing_or_unreadable"; continue; }
                var perVertex = mesh.GetBonesPerVertex();
                var weights = mesh.GetAllBoneWeights();
                if (Math.Max(perVertex.Length, weights.Length) > budget) { row["status"] = "scan_budget_exceeded"; continue; }
                budget -= Math.Max(perVertex.Length, weights.Length);
                var bones = renderer.bones;
                int cursor = 0, unweighted = mesh.vertexCount - perVertex.Length, invalid = 0, nonUnit = 0;
                var totals = new double[bones.Length];
                foreach (var count in perVertex)
                {
                    if (count == 0) unweighted++;
                    float sum = 0;
                    for (int j = 0; j < count; j++)
                    {
                        var weight = weights[cursor++];
                        sum += weight.weight;
                        if (weight.boneIndex < 0 || weight.boneIndex >= bones.Length || !bones[weight.boneIndex]) invalid++;
                        else totals[weight.boneIndex] += weight.weight;
                    }
                    if (count != 0 && Mathf.Abs(sum - 1) > .005f) nonUnit++;
                }
                row["status"] = "scanned";
                row["vertices"] = mesh.vertexCount;
                row["influences"] = weights.Length;
                row["unweightedVertices"] = unweighted;
                row["invalidInfluences"] = invalid;
                row["nonUnitVertices"] = nonUnit;
                row["bindPoseCount"] = mesh.bindposeCount;
                row["boneCount"] = bones.Length;
                row["heaviestBones"] = Enumerable.Range(0, bones.Length).OrderByDescending(i => totals[i]).Take(32)
                    .Select(i => new Map { ["name"] = bones[i] ? bones[i].name : null, ["index"] = i, ["summedWeight"] = totals[i] }).ToList();
            }
            return new Map { ["skins"] = rows };
        }

        static object Ik(GameObject root, Map args, bool apply)
        {
            Transform Bone(string key)
            {
                if (!args.TryGetValue(key, out var raw) || !(raw is string path)) throw new ArgumentException(key + " requires a relative bone path.");
                var bone = path == "" ? root.transform : root.transform.Find(path);
                if (!bone) throw new ArgumentException(key + " path did not resolve.");
                var s = bone.lossyScale;
                if (s.x <= 0 || Mathf.Abs(s.x-s.y) > .001f || Mathf.Abs(s.x-s.z) > .001f)
                    throw new ArgumentException("IK needs positive uniform world scale.");
                return bone;
            }
            var upper = Bone("upper"); var middle = Bone("middle"); var tip = Bone("end");
            if (middle.parent != upper || tip.parent != middle) return ToolError.InvalidArgs("IK needs a direct three-bone chain.");
            var goal = LabInputs.Point(args, "goal"); var pole = LabInputs.Point(args, "pole");
            var a = upper.position; var b = middle.position; var c = tip.position;
            float ab = Vector3.Distance(a,b), bc = Vector3.Distance(b,c);
            if (ab < .0001f || bc < .0001f || (goal-a).sqrMagnitude < 1e-10f) return ToolError.InvalidArgs("IK needs nonzero bone lengths and a goal away from the shoulder.");
            var axis = (goal-a).normalized;
            var bend = Vector3.ProjectOnPlane(pole-a, axis);
            if (bend.sqrMagnitude < 1e-10f) return ToolError.InvalidArgs("The pole must be away from the root-to-goal axis.");
            float distance = Mathf.Clamp(Vector3.Distance(a,goal), Mathf.Max(.000001f, Mathf.Abs(ab-bc)), ab+bc);
            float along = (ab*ab + distance*distance - bc*bc) / (2*distance);
            var elbow = a + axis*along + bend.normalized*Mathf.Sqrt(Mathf.Max(0,ab*ab-along*along));
            var endpoint = a + axis*distance;
            var rotUpper = Quaternion.FromToRotation(b-a,elbow-a);
            var rotMiddle = Quaternion.FromToRotation(rotUpper*(c-b),endpoint-elbow) * rotUpper * middle.rotation;
            var targetUpper = rotUpper * upper.rotation;
            float[] Quat(Quaternion q) => new[] { q.x,q.y,q.z,q.w };
            var report = new Map { ["upperId"] = ToolRegistry.GetObjectId(upper), ["middleId"] = ToolRegistry.GetObjectId(middle), ["tipId"] = ToolRegistry.GetObjectId(tip),
                ["upperPosition"] = LabInputs.V(a), ["middlePosition"] = LabInputs.V(b), ["tipPosition"] = LabInputs.V(c), ["goal"] = LabInputs.V(goal),
                ["solvedElbow"] = LabInputs.V(elbow), ["solvedTip"] = LabInputs.V(endpoint), ["reachError"] = Vector3.Distance(goal,endpoint),
                ["upperWorldRotation"] = Quat(targetUpper), ["middleWorldRotation"] = Quat(rotMiddle) };
            string hash = SceneAuthoringPlan.Hash(report);
            report["planHash"] = hash;
            report["applied"] = false;
            if (!apply) return report;
            if (!SceneAuthoringPlan.Stable) return ToolError.InvalidArgs("Applying IK requires stable Edit mode.");
            if (ToolRegistry.GetString(args,"expectedPlanHash") != hash) return ToolError.Make("STALE_PLAN","Repeat solve_ik and apply its current planHash.");
            SceneAuthoringPlan.WithUndo("Apply character IK", () =>
            {
                Undo.RecordObjects(new UnityEngine.Object[] { upper, middle }, "Apply character IK");
                upper.rotation = targetUpper; middle.rotation = rotMiddle;
                PrefabUtility.RecordPrefabInstancePropertyModifications(upper);
                PrefabUtility.RecordPrefabInstancePropertyModifications(middle);
            });
            report["applied"] = true;
            report["actualTip"] = LabInputs.V(tip.position);
            return report;
        }
    }
}
#endif
