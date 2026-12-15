#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class AnimationDiagnosticsTools
    {
        [MCPTool("animation_diagnostics", Tags = new[] { "animation", "diagnostics" },
            Description = "Measure clip foot slide, bone jitter, pose jumps, root travel and humanoid foot IK.",
            Details = "inspect reports clip and rig bindings. analyze evaluates an isolated Transform-only rig copy at fixed intervals. Near-ground horizontal movement, rapid reversals and pose steps are diagnostic candidates. Humanoid clips require a compatible avatar. Optional compareFootIK samples the same rig twice.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "inspect", "analyze" })]
        [MCPParam("assetPath", Required = true, Description = "AnimationClip asset or imported model path/guid.")]
        [MCPParam("clipName", Description = "Exact clip name when the asset holds several clips.")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Optional reference rig root. Otherwise use rigPath or the clip's model.")]
        [MCPParam("rigPath", Description = "Model or prefab with the rig rooted at this asset's GameObject.")]
        [MCPParam("rootPath", Description = "Relative bone path for root travel. Default is rig root.")]
        [MCPParam("footPaths", Type = "array", ItemType = "string", Description = "Up to four exact bone paths. Default uses humanoid feet or bone names ending in Foot.")]
        [MCPParam("sampleHz", Type = "number", Description = "1–120 Hz, default 30. Maximum 1200 intervals and 160000 bone samples.")]
        [MCPParam("contactHeight", Type = "number", Description = "Vertical band above each foot's lowest sample, in rig world units (default 0.035).")]
        [MCPParam("jumpDistance", Type = "number", Description = "Local bone displacement per sample flagged as a jump (default 0.25).")]
        [MCPParam("jumpDegrees", Type = "number", Description = "Local rotation per sample flagged as a jump (default 45 degrees).")]
        [MCPParam("compareFootIK", Type = "boolean", Description = "Run a second humanoid pass with clip playable foot IK enabled.")]
        internal static object Run(Map args)
        {
            try
            {
                var clip = AnimationImportTools.ResolveClip(ToolRegistry.GetString(args, "assetPath"), ToolRegistry.GetString(args, "clipName"));
                string action = ToolRegistry.GetString(args, "action");
                if (action == "inspect") return Inspect(clip);
                if (action != "analyze") return ToolError.InvalidArgs("Unknown animation diagnostic action.");
                if (args.ContainsKey("target") && args.ContainsKey("rigPath")) return ToolError.InvalidArgs("Select one reference rig.");
                var rig = args.ContainsKey("target") ? ToolRegistry.FindGameObject(args) :
                    AssetDatabase.LoadAssetAtPath<GameObject>(ToolRegistry.GetString(args, "rigPath", AssetDatabase.GetAssetPath(clip)));
                if (rig == null) return ToolError.InvalidArgs("analyze needs a target rig, a rigPath, or a clip imported from a model.");
                return Analyze(clip, rig, args);
            }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
        }

        private static Map Inspect(AnimationClip clip)
        {
            var bindings = AnimationUtility.GetCurveBindings(clip);
            var controls = bindings.Where(b => b.type == typeof(Animator) &&
                (b.propertyName.IndexOf("Foot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 b.propertyName.IndexOf("IK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 b.propertyName.StartsWith("Root", StringComparison.Ordinal) || b.propertyName.StartsWith("Motion", StringComparison.Ordinal)))
                .Select(b => b.propertyName).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
            return new Map { ["clip"] = clip.name, ["lengthSeconds"] = clip.length, ["clipFrameRate"] = clip.frameRate,
                ["humanoid"] = clip.humanMotion, ["loop"] = clip.isLooping, ["hasRootCurves"] = clip.hasRootCurves,
                ["averageSpeed"] = WaitConditionEvaluator.ToJsonSafe(clip.averageSpeed), ["averageAngularSpeed"] = clip.averageAngularSpeed,
                ["curveBindings"] = bindings.Length, ["footAndRootChannels"] = controls.Take(128).ToList(),
                ["omittedChannels"] = Math.Max(0, controls.Count - 128) };
        }

        internal static Map Analyze(AnimationClip clip, GameObject rig, Map args)
        {
            int hz = ToolRegistry.GetInt(args, "sampleHz", 30);
            float contact = ToolRegistry.GetFloat(args, "contactHeight", .035f);
            float jump = ToolRegistry.GetFloat(args, "jumpDistance", .25f);
            float angle = ToolRegistry.GetFloat(args, "jumpDegrees", 45);
            bool compare = ToolRegistry.GetBool(args, "compareFootIK");
            if (hz < 1 || hz > 120 || !(contact >= 0 && contact <= 10) || !(jump > 0 && jump <= 100) || !(angle > 0 && angle <= 180))
                return ToolError.InvalidArgs("Check sampleHz, contactHeight (0–10), jumpDistance (0–100] and jumpDegrees (0–180].");
            if (clip.legacy) return ToolError.NotSupported("Legacy Animation clips cannot drive an Animator playable.");
            if (compare && !clip.humanMotion) return ToolError.InvalidArgs("compareFootIK requires a humanoid clip.");
            var animator = rig.GetComponent<Animator>();
            if (clip.humanMotion && (!animator || !animator.avatar || !animator.avatar.isValid || !animator.avatar.isHuman || !animator.hasTransformHierarchy))
                return ToolError.InvalidArgs("Humanoid evaluation needs an unoptimized rig with a valid humanoid Avatar on its root.");
            var bones = rig.GetComponentsInChildren<Transform>(true);
            double intervalsD = Math.Ceiling(clip.length * (double)hz);
            if (intervalsD < 1 || intervalsD > 1200 || bones.Length > 512 || (intervalsD + 1) * bones.Length * (compare ? 2 : 1) > 160000)
                return ToolError.InvalidArgs("Use a nonempty clip, up to 512 rig transforms, 1200 intervals and 160000 total bone samples. Reduce sampleHz for longer clips.");
            int intervals = (int)intervalsD;
            var paths = bones.Select(b => AnimationUtility.CalculateTransformPath(b, rig.transform)).ToArray();
            if (paths.Distinct().Count() != paths.Length) return ToolError.InvalidArgs("The rig has duplicate Transform paths.");
            string rootPath = ToolRegistry.GetString(args, "rootPath");
            int root = Array.IndexOf(paths, rootPath);
            if (root < 0) return ToolError.InvalidArgs("rootPath is absent from the reference rig.");
            var feet = new List<int>();
            if (args.TryGetValue("footPaths", out var rawFeet))
            {
                if (!(rawFeet is List<object> requested) || requested.Count > 4) return ToolError.InvalidArgs("footPaths must be an array of up to four paths.");
                foreach (var item in requested)
                {
                    int index = item is string path ? Array.IndexOf(paths, path) : -1;
                    if (index < 0 || feet.Contains(index)) return ToolError.InvalidArgs("Each foot path must select a distinct rig Transform.");
                    feet.Add(index);
                }
            }
            else if (clip.humanMotion)
            {
                foreach (var bone in new[] { HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot })
                {
                    int i = Array.IndexOf(bones, animator.GetBoneTransform(bone));
                    if (i >= 0) feet.Add(i);
                }
            }
            else feet.AddRange(Enumerable.Range(0, bones.Length).Where(i => bones[i].name.EndsWith("Foot", StringComparison.OrdinalIgnoreCase)).Take(4));

            var bindings = AnimationUtility.GetCurveBindings(clip);
            var bound = bindings.Where(b => b.type == typeof(Transform)).ToArray();
            var set = new HashSet<string>(paths);
            var missing = bound.Select(b => b.path).Where(p => !set.Contains(p)).Distinct().Take(32).Cast<object>().ToList();
            if (missing.Count > 0 || (!clip.humanMotion && bound.Length == 0))
                return ToolError.InvalidArgs("Clip needs matching Transform bindings on the chosen rig.", missing);
            // End just before the wrap so a looping clip's final pose stays distinct from its first.
            float duration = clip.isLooping ? clip.length * .999999f : clip.length;
            var baseline = Sample(clip, bones, animator ? animator.avatar : null, intervals, duration, root, feet, false);
            var result = Inspect(clip);
            result["rig"] = rig.name;
            result["samples"] = intervals + 1;
            result["sampleIntervalSeconds"] = duration / intervals;
            result["ignoredNonPoseBindings"] = bindings.Count(b => b.type != typeof(Transform) && b.type != typeof(Animator)) +
                AnimationUtility.GetObjectReferenceCurveBindings(clip).Length;
            result["rootPath"] = rootPath;
            var rootMotion = RootMetrics(baseline.Root, duration);
            rootMotion["rotationTravelDegrees"] = baseline.RootTurn;
            rootMotion["startToEndDegrees"] = Quaternion.Angle(baseline.FirstRootRotation, baseline.LastRootRotation);
            result["rootMotion"] = rootMotion;
            result["feet"] = FootMetrics(baseline.Feet, feet, paths, duration / intervals, contact);
            var motion = new List<Map>();
            for (int i = 0; i < bones.Length; i++)
            {
                var b = baseline.Bones[i];
                if (b.Reversals == 0 && b.AngularReversals == 0 && b.MaxStep < jump && b.MaxAngle < angle) continue;
                motion.Add(new Map { ["path"] = paths[i], ["positionReversals"] = b.Reversals, ["rotationReversals"] = b.AngularReversals,
                    ["maxLocalStep"] = b.MaxStep, ["maxStepTime"] = b.StepFrame * (duration / intervals),
                    ["maxLocalDegrees"] = b.MaxAngle, ["maxDegreesTime"] = b.AngleFrame * (duration / intervals),
                    ["jumpCandidate"] = b.MaxStep >= jump || b.MaxAngle >= angle });
            }
            result["boneCandidates"] = motion.OrderByDescending(m => (float)m["maxLocalStep"] / jump + (float)m["maxLocalDegrees"] / angle)
                .Take(64).Cast<object>().ToList();
            result["omittedBones"] = Math.Max(0, motion.Count - 64);
            if (compare)
            {
                var ik = Sample(clip, bones, animator.avatar, intervals, duration, root, feet, true);
                result["feetWithIK"] = FootMetrics(ik.Feet, feet, paths, duration / intervals, contact);
                result["maxIKFootOffset"] = feet.Count == 0 ? (float?)null : Enumerable.Range(0, feet.Count)
                    .Max(f => Enumerable.Range(0, intervals + 1).Max(i => Vector3.Distance(baseline.Feet[f][i], ik.Feet[f][i])));
            }
            return result;
        }

        private sealed class BoneMotion
        {
            public Vector3 Previous, Delta, AngularDelta;
            public Quaternion Rotation;
            public float MaxAngle, MaxStep;
            public int Reversals, AngularReversals, AngleFrame, StepFrame;
            public void Observe(Transform t, int frame)
            {
                var p = t.localPosition;
                var q = t.localRotation;
                if (frame > 0)
                {
                    var d = p - Previous;
                    var dq = q * Quaternion.Inverse(Rotation);
                    dq.ToAngleAxis(out float angle, out Vector3 axis);
                    if (angle > 180) angle -= 360;
                    var angular = Mathf.Abs(angle) > .0001f ? axis * angle : Vector3.zero;
                    if (frame > 1 && d.magnitude > .001f && Delta.magnitude > .001f && Vector3.Dot(d.normalized, Delta.normalized) < -.7f) Reversals++;
                    if (frame > 1 && angular.magnitude > .5f && AngularDelta.magnitude > .5f && Vector3.Dot(angular.normalized, AngularDelta.normalized) < -.7f) AngularReversals++;
                    if (d.magnitude > MaxStep) { MaxStep = d.magnitude; StepFrame = frame; }
                    if (Mathf.Abs(angle) > MaxAngle) { MaxAngle = Mathf.Abs(angle); AngleFrame = frame; }
                    Delta = d;
                    AngularDelta = angular;
                }
                Previous = p;
                Rotation = q;
            }
        }

        private sealed class Sampled
        {
            public BoneMotion[] Bones;
            public Vector3[] Root;
            public Vector3[][] Feet;
            public Quaternion FirstRootRotation, LastRootRotation;
            public float RootTurn;
        }

        private static Sampled Sample(AnimationClip clip, Transform[] source, Avatar avatar, int intervals, float duration,
            int rootIndex, List<int> feet, bool footIK)
        {
            var scene = EditorSceneManager.NewPreviewScene();
            var graph = default(PlayableGraph);
            try
            {
                var copies = new Dictionary<Transform, Transform>();
                foreach (var original in source)
                {
                    var go = EditorUtility.CreateGameObjectWithHideFlags(original.name, HideFlags.HideAndDontSave);
                    try { SceneManager.MoveGameObjectToScene(go, scene); }
                    catch { UnityEngine.Object.DestroyImmediate(go); throw; }
                    var t = go.transform;
                    if (original != source[0])
                    {
                        t.SetParent(copies[original.parent], false);
                        t.localPosition = original.localPosition;
                        t.localRotation = original.localRotation;
                    }
                    t.localScale = original.localScale;
                    copies.Add(original, t);
                }
                var rig = source.Select(t => copies[t]).ToArray();
                var animator = rig[0].gameObject.AddComponent<Animator>();
                animator.avatar = avatar;
                animator.applyRootMotion = true;
                animator.fireEvents = false;
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                graph = PlayableGraph.Create("MCP clip diagnostics");
                graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                var playable = AnimationClipPlayable.Create(graph, clip);
                playable.SetApplyFootIK(footIK);
                AnimationPlayableOutput.Create(graph, "Pose", animator).SetSourcePlayable(playable);
                graph.Play();
                var samples = new Sampled { Bones = rig.Select(_ => new BoneMotion()).ToArray(),
                    Root = new Vector3[intervals + 1], Feet = feet.Select(_ => new Vector3[intervals + 1]).ToArray() };
                float previous = 0;
                for (int frame = 0; frame <= intervals; frame++)
                {
                    float time = duration * ((float)frame / intervals);
                    graph.Evaluate(time - previous);
                    samples.Root[frame] = rig[rootIndex].position;
                    var q = rig[rootIndex].rotation;
                    if (frame == 0) samples.FirstRootRotation = q;
                    else samples.RootTurn += Quaternion.Angle(samples.LastRootRotation, q);
                    samples.LastRootRotation = q;
                    for (int i = 0; i < rig.Length; i++) samples.Bones[i].Observe(rig[i], frame);
                    for (int f = 0; f < feet.Count; f++) samples.Feet[f][frame] = rig[feet[f]].position;
                    previous = time;
                }
                return samples;
            }
            finally
            {
                try { if (graph.IsValid()) graph.Destroy(); }
                finally { EditorSceneManager.ClosePreviewScene(scene); }
            }
        }

        internal static Map RootMetrics(Vector3[] p, float duration)
        {
            float length = 0;
            for (int i = 1; i < p.Length; i++) length += Vector3.Distance(p[i - 1], p[i]);
            var delta = p[p.Length - 1] - p[0];
            return new Map { ["netTranslation"] = WaitConditionEvaluator.ToJsonSafe(delta), ["travelDistance"] = length,
                ["meanSpeed"] = length / duration, ["startToEndDistance"] = delta.magnitude };
        }

        internal static List<object> FootMetrics(Vector3[][] feet, List<int> indices, string[] paths, float dt, float contact)
        {
            var rows = new List<object>();
            for (int f = 0; f < feet.Length; f++)
            {
                var p = feet[f];
                float floor = p.Min(v => v.y), travel = 0, peak = 0, peakTime = 0;
                int intervals = 0;
                for (int i = 1; i < p.Length; i++)
                {
                    if (Math.Max(p[i].y, p[i - 1].y) > floor + contact) continue;
                    var d = p[i] - p[i - 1];
                    float slide = new Vector2(d.x, d.z).magnitude;
                    travel += slide;
                    intervals++;
                    if (slide / dt > peak) { peak = slide / dt; peakTime = i * dt; }
                }
                rows.Add(new Map { ["path"] = paths[indices[f]], ["lowestY"] = floor, ["nearGroundSeconds"] = intervals * dt,
                    ["nearGroundTravel"] = travel, ["meanSlideSpeed"] = intervals > 0 ? (float?)(travel / (intervals * dt)) : null,
                    ["peakSlideSpeed"] = peak, ["peakTime"] = peakTime });
            }
            return rows;
        }
    }
}
#endif
