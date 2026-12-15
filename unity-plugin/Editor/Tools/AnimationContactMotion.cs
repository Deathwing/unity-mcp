#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal sealed partial class AnimationPoseConversion
    {
        // Rigid transform from the platform's original placement to its sampled
        // placement, expressed in the rig's parent frame. Keep clearance vertical.
        struct PlatformPose
        {
            public Quaternion Turn;
            public Vector3 Shift, Clearance;
            public static PlatformPose Identity => new PlatformPose { Turn = Quaternion.identity };
            public Vector3 ToRest(Vector3 p) => Quaternion.Inverse(Turn) * (p - Shift);
            public Vector3 Unplant(Vector3 p) => ToRest(p - Clearance) + Clearance;
            public Vector3 Plant(Vector3 p) => Turn * (p - Clearance) + Shift + Clearance;
        }

        sealed class PlatformMotion
        {
            readonly Map options;
            readonly Transform root, frame;
            readonly float offset;
            readonly Dictionary<float, PlatformPose> poses = new Dictionary<float, PlatformPose>();
            public readonly Map Report = new Map();
            public PlatformPose At(float time) => poses[time];

            public PlatformMotion(object raw, Transform root, Transform frame, float offset)
            {
                options = Plan.Fields(raw, "motion", "keys", "assetPath", "clipName");
                this.root = root;
                this.frame = frame;
                this.offset = offset;
                A.Require(options.ContainsKey("keys") ? options.Count == 1 : options.ContainsKey("assetPath"),
                    "Supply surface.motion.keys or a platform clip assetPath with optional clipName.");
                Report["inputHash"] = Plan.Hash(options);
            }

            static Vector3 Triple(Map key, string name, float limit)
            {
                if (!key.ContainsKey(name)) return Vector3.zero;
                var v = Plan.List(key, name, 3, 3);
                A.Require(v.All(n => !(n is string) && SerializedEdit.TryDouble(n, out var f) && Math.Abs(f) <= limit),
                    $"Motion {name} needs three numbers within ±{limit}.");
                return new Vector3(Convert.ToSingle(v[0]), Convert.ToSingle(v[1]), Convert.ToSingle(v[2]));
            }

            Func<float, Joint> Keys(SortedSet<float> grid, float duration)
            {
                var keys = Plan.List(options, "keys", 2, 1024);
                var times = new float[keys.Count];
                var values = new Joint[keys.Count];
                for (int i = 0; i < keys.Count; i++)
                {
                    var key = Plan.Fields(keys[i], "motion key", "time", "position", "rotation");
                    float t = (float)Plan.Number(key, "time", -1, 0, duration + 1e-5);
                    if (i == keys.Count - 1 && Mathf.Abs(t - duration) <= 1e-5f) t = duration;
                    A.Require((i == 0 ? t == 0 : t > times[i-1]) && (i < keys.Count - 1 || t == duration) &&
                        (key.ContainsKey("position") || key.ContainsKey("rotation")),
                        "Motion keys need position or rotation and increasing times from zero through the clip duration.");
                    var p = Triple(key, "position", 10000);
                    var angles = Triple(key, "rotation", 360);
                    var r = Quaternion.Euler(angles);
                    A.Require(i == 0 ? p.sqrMagnitude == 0 && angles.sqrMagnitude == 0 :
                        Mathf.Abs(Quaternion.Dot(values[i-1].R, r)) > .01f,
                        "Start motion at zero offset and add intermediate keys for ambiguous turns.");
                    times[i] = t;
                    grid.Add(t);
                    values[i] = new Joint { P = p, R = r };
                }
                Report["kind"] = "keys";
                Report["keyCount"] = keys.Count;
                return t => {
                    int i = Array.BinarySearch(times, t);
                    if (i >= 0) return values[i];
                    i = ~i;
                    float u = (t - times[i-1]) / (times[i] - times[i-1]);
                    return new Joint { P = Vector3.Lerp(values[i-1].P, values[i].P, u),
                        R = Quaternion.Slerp(values[i-1].R, values[i].R, u) };
                };
            }

            Func<float, Joint> Clip(SortedSet<float> grid, float duration)
            {
                string path = A.Str(options, "assetPath");
                A.Require(!string.IsNullOrEmpty(path) && (!options.ContainsKey("clipName") || options["clipName"] is string),
                    "Pass a platform animation assetPath and optional string clipName.");
                var clip = AnimationImportTools.ResolveClip(path, A.Str(options, "clipName"));
                A.Require(!clip.humanMotion && !clip.hasMotionCurves && !clip.hasRootCurves &&
                    !AnimationUtility.GetAnimationClipSettings(clip).hasAdditiveReferencePose &&
                    AnimationUtility.GetObjectReferenceCurveBindings(clip).Length == 0 &&
                    Mathf.Abs(clip.length - duration) <= 1e-5f,
                    "Use a generic platform clip matching the character clip duration without additive, object or root motion channels.");
                var channels = new Dictionary<(string, string), AnimationCurve>();
                int quaternion = 0, euler = 0, count = 0;
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    string name = binding.propertyName;
                    A.Require(binding.path == "" && binding.type == typeof(Transform) &&
                        ("xyz".Any(c => name == Position + c || name == Euler + c) || "xyzw".Any(c => name == Rotation + c)),
                        "Platform clip supports root Transform position and rotation curves only.");
                    if (name.StartsWith(Rotation, StringComparison.Ordinal)) quaternion++;
                    if (name.StartsWith(Euler, StringComparison.Ordinal)) euler++;
                    var curve = AnimationUtility.GetEditorCurve(clip, binding);
                    count += curve.length;
                    A.Require(curve.length > 0 && count <= 16384, "Use 1–16384 platform curve keys.");
                    foreach (var key in curve.keys)
                    {
                        A.Require(Finite(key.time) && Finite(key.value) && key.time >= 0 && key.time <= duration + 1e-5f &&
                            Finite(key.inTangent) && Finite(key.outTangent) && Finite(key.inWeight) && Finite(key.outWeight),
                            "Use continuous finite platform curves within the clip.");
                        grid.Add(Mathf.Min(key.time, duration));
                    }
                    channels.Add(("", name), curve);
                }
                A.Require(count > 0 && (quaternion == 0 || (quaternion == 4 && euler == 0)),
                    "Platform rotation requires raw Euler or complete quaternion channels.");
                if (euler > 0)
                {
                    // A complete revolution can look like zero rotation once
                    // reduced to quaternions. Check raw angles on the final grid.
                    var curves = channels.Where(p => p.Key.Item2.StartsWith(Euler, StringComparison.Ordinal))
                        .Select(p => p.Value).ToArray();
                    float previous = 0;
                    foreach (float t in grid)
                    {
                        float delta = 0;
                        foreach (var curve in curves) delta += Mathf.Abs(curve.Evaluate(t) - curve.Evaluate(previous));
                        A.Require(delta < 180, "Unresolved platform Euler turn. Increase sampleRate.");
                        previous = t;
                    }
                }
                var parent = root.parent;
                if (parent)
                    foreach (var axis in new[] { Vector3.right, Vector3.up, Vector3.forward })
                        A.Require((parent.TransformVector(axis) - parent.rotation * axis).sqrMagnitude <= 1e-10f,
                            "Platform clip requires a unit-scale parent without shear.");
                var track = new Track(new Bone { Path = "", Position = root.localPosition,
                    Rotation = root.localRotation, Scale = Vector3.one }, channels);
                var initial = track.Evaluate(Joint.Origin, 0);
                var basis = parent ? parent.rotation : Quaternion.identity;
                Report["kind"] = "clip";
                Report["assetPath"] = AssetDatabase.GetAssetPath(clip);
                Report["clipName"] = clip.name;
                Report["clipHash"] = A.Hash(EditorJsonUtility.ToJson(clip));
                Report["keyCount"] = count;
                return t => {
                    var sample = track.Evaluate(Joint.Origin, t);
                    return new Joint { P = basis * (sample.P - initial.P),
                        R = Unit(basis * sample.R * Quaternion.Inverse(initial.R) * Quaternion.Inverse(basis)) };
                };
            }

            public void Prepare(SortedSet<float> grid, float duration)
            {
                var evaluate = options.ContainsKey("keys") ? Keys(grid, duration) : Clip(grid, duration);
                A.Require(grid.Count <= 12001, "Platform motion exceeds the contact sample limit.");
                var basis = frame ? frame.rotation : Quaternion.identity;
                var inverse = Quaternion.Inverse(basis);
                var pivot = frame ? frame.InverseTransformPoint(root.position) : root.position;
                var previous = Quaternion.identity;
                var samples = new List<float>();
                float distance = 0, turn = 0;
                foreach (var time in grid)
                {
                    var delta = evaluate(time);
                    var shift = inverse * delta.P;
                    var rotation = Unit(inverse * delta.R * basis);
                    A.Require(Finite(shift) && shift.magnitude <= 20000 && Mathf.Abs(Quaternion.Dot(rotation, previous)) > .01f,
                        "Invalid or ambiguous platform motion. Reduce travel or increase sampleRate.");
                    previous = rotation;
                    distance = Mathf.Max(distance, shift.magnitude);
                    turn = Mathf.Max(turn, Quaternion.Angle(rotation, Quaternion.identity));
                    poses.Add(time, new PlatformPose { Turn = rotation, Shift = pivot - rotation * pivot + shift,
                        Clearance = Vector3.up * offset });
                    samples.AddRange(new[] { time, shift.x, shift.y, shift.z, rotation.x, rotation.y, rotation.z, rotation.w });
                }
                Report["samples"] = poses.Count;
                Report["pivot"] = new[] { pivot.x, pivot.y, pivot.z };
                Report["maxTranslation"] = distance;
                Report["maxRotationDegrees"] = turn;
                Report["sampleHash"] = ContactSurface.HashSamples(samples);
            }
        }
    }
}
#endif
