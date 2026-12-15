#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using A = UnityMCP.GraphAuthoringApi;

namespace UnityMCP
{
    // Evaluate the source curves directly. Neither live rig is posed or cloned, and
    // neither Animator behaviours nor clip events run during preview or apply.
    internal sealed partial class AnimationPoseConversion
    {
        const string Position = "m_LocalPosition.", Rotation = "m_LocalRotation.",
            Scale = "m_LocalScale.", Euler = "localEulerAnglesRaw.";
        const int MaxKeys = 200000;
        readonly List<EditorCurveBinding> bindings = new List<EditorCurveBinding>();
        readonly List<AnimationCurve> curves = new List<AnimationCurve>();
        readonly float rate;
        int keyCount;
        internal readonly Map Report = new Map();
        internal int CurveCount => curves.Count;

        AnimationPoseConversion(float rate) => this.rate = rate;

        static bool Finite(float f) => !float.IsInfinity(f) && !float.IsNaN(f);
        static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
        static bool Positive(Vector3 v) => Finite(v) && v.x > 0 && v.y > 0 && v.z > 0;
        static Quaternion Unit(Quaternion q)
        {
            float norm = Quaternion.Dot(q, q);
            A.Require(Finite(norm) && norm > 1e-10f, "Degenerate quaternion. Supply complete continuous rotations.");
            return q.normalized;
        }

        sealed class Bone
        {
            internal string Path;
            internal Vector3 Position, Scale;
            internal Quaternion Rotation, ParentBasis;
            internal Quaternion Basis => ParentBasis * Rotation;
        }

        // Treat both root parents as the same coordinate system. Placement of a
        // preview rig under an unrelated scene container must not affect its bake.
        static Dictionary<string, Bone> Skeleton(GameObject root, IEnumerable<string> animated,
            bool world, List<object> snapshot)
        {
            var nodes = root.GetComponentsInChildren<Transform>(true);
            A.Require(nodes.Length <= 4096 && nodes.All(n => n == root.transform ||
                (!string.IsNullOrEmpty(n.name) && !n.name.Contains("/"))), "Invalid or oversized pose hierarchy.");
            var lookup = nodes.ToLookup(t => AnimationUtility.CalculateTransformPath(t, root.transform), StringComparer.Ordinal);
            var result = new Dictionary<string, Bone>(StringComparer.Ordinal);
            Bone Read(string path, int depth)
            {
                A.Require(depth <= 128 && path.Length <= 1024, "Pose path exceeds 128 levels or 1024 characters.");
                if (result.TryGetValue(path, out var cached)) return cached;
                A.Require(lookup[path].Count() == 1, $"Expected exactly one rest Transform at '{path}' on {root.name}.");
                var node = lookup[path].Single();
                A.Require(!(node is RectTransform), "RectTransform poses are unsupported.");
                var p = node.localPosition;
                var r = Unit(node.localRotation);
                var s = node.localScale;
                A.Require(Finite(p) && Positive(s), "Rest poses need finite translations and positive scales.");
                Quaternion parentBasis = Quaternion.identity;
                if (path.Length > 0)
                {
                    var parent = Read(Parent(path), depth + 1);
                    if (world) A.Require(Mathf.Approximately(parent.Scale.x, parent.Scale.y) &&
                        Mathf.Approximately(parent.Scale.x, parent.Scale.z),
                        "World conversion requires uniform parent rest scales. Use local space for nonuniform parents.");
                    parentBasis = parent.Basis;
                }
                var bone = new Bone { Path = path, Position = p, Scale = s, Rotation = r, ParentBasis = parentBasis };
                result.Add(path, bone);
                snapshot.Add(new object[] { path, ToolRegistry.GetObjectId(node), p.x, p.y, p.z, r.x, r.y, r.z, r.w, s.x, s.y, s.z });
                return bone;
            }
            foreach (var path in animated.OrderBy(p => p, StringComparer.Ordinal)) Read(path, 0);
            return result;
        }

        static string Parent(string path) => path.Substring(0, Math.Max(0, path.LastIndexOf('/')));

        static string AnimatedParent(string path, HashSet<string> mapped)
        {
            while (path.Length > 0)
            {
                path = Parent(path);
                if (mapped.Contains(path)) return path;
            }
            return null;
        }

        internal static AnimationPoseConversion Prepare(AnimationClip clip, GameObject source, GameObject target,
            Dictionary<string, string> paths, Map args)
        {
            A.Require(!clip.humanMotion && !clip.hasRootCurves && !clip.hasMotionCurves &&
                AnimationUtility.GetObjectReferenceCurveBindings(clip).Length == 0,
                "Pose conversion supports generic Transform curves only. Remove root-motion channels and object curves.");
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            A.Require(!settings.hasAdditiveReferencePose, "Additive reference poses cannot be transferred.");
            var space = ToolRegistry.GetString(args, "poseSpace", "world");
            A.Require(space == "world" || space == "local", "poseSpace must be world or local.");
            bool world = space == "world";
            float hz = (float)SceneAuthoringPlan.Number(args, "sampleRate", clip.frameRate, 1, 120);
            A.Require(hz >= 1 && hz <= 120 && Finite(clip.length) && clip.length > 0 && clip.length * (double)hz <= 12000,
                "Use a nonempty clip and 1–120 Hz with at most 12000 sampling intervals.");
            float? multiplier = args.ContainsKey("positionScale")
                ? (float)SceneAuthoringPlan.Number(args, "positionScale", 1, .0001, 10000) : (float?)null;

            var sourcePaths = new HashSet<string>(paths.Keys, StringComparer.Ordinal);
            var targetPaths = new HashSet<string>(paths.Values, StringComparer.Ordinal);
            var snapshot = new List<object>();
            var contact = args.TryGetValue("contacts", out var options)
                ? new ContactPlan(options, source, target, paths) : null;
            var src = Skeleton(source, contact == null ? sourcePaths : sourcePaths.Union(contact.Legs.Select(l => l.From)), world, snapshot);
            snapshot.Add(null);
            var dst = Skeleton(target, contact == null ? targetPaths : targetPaths.Union(contact.Legs.Select(l => l.To)), world, snapshot);
            var output = new AnimationPoseConversion(hz);
            var rows = new List<Map>();
            var groups = AnimationUtility.GetCurveBindings(clip).GroupBy(b => b.path)
                .OrderBy(g => g.Key, StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var from = group.Key;
                var to = paths[from];
                string ancestor = AnimatedParent(from, sourcePaths);
                A.Require((ancestor == null ? null : paths[ancestor]) == AnimatedParent(to, targetPaths),
                    $"Animated ancestry differs at '{from}' and '{to}'. Keep corresponding animated parents.");
                rows.Add(output.Bake(clip, group, src[from], dst[to], world, multiplier));
            }
            if (contact != null) output.Report["contacts"] = output.CorrectContacts(clip, contact, src, dst);
            output.Report["sourceRig"] = ObjectRefResolver.Describe(source);
            output.Report["space"] = space;
            output.Report["sampleRate"] = hz;
            output.Report["positionScale"] = multiplier.HasValue ? (object)multiplier.Value : "restLengthRatio";
            output.Report["restPoseHash"] = SceneAuthoringPlan.Hash(new Map { ["transforms"] = snapshot });
            output.Report["curveCount"] = output.CurveCount;
            output.Report["keyCount"] = output.keyCount;
            output.Report["bones"] = rows.Take(32).ToList();
            output.Report["omittedBones"] = Math.Max(0, rows.Count - 32);
            return output;
        }

        Map Bake(AnimationClip clip, IEnumerable<EditorCurveBinding> group, Bone src, Bone dst, bool world, float? multiplier)
        {
            var channels = new Dictionary<string, AnimationCurve>(StringComparer.Ordinal);
            var times = new SortedSet<float> { 0, clip.length };
            for (int i = 1; i < clip.length * (double)rate; i++) times.Add((float)(i / (double)rate));
            foreach (var b in group)
            {
                var prop = b.propertyName;
                A.Require(b.type == typeof(Transform) && new[] { Position, Rotation, Scale, Euler }.Any(prefix =>
                    prop.Length == prefix.Length + 1 && prop.StartsWith(prefix, StringComparison.Ordinal) &&
                    (prefix == Rotation ? "xyzw" : "xyz").Contains(prop[prop.Length - 1])),
                    $"Unsupported pose channel '{prop}' at '{src.Path}'. Use Transform position, quaternion, raw XYZ Euler or scale.");
                var curve = AnimationUtility.GetEditorCurve(clip, b);
                A.Require(curve != null && curve.length > 0, $"Empty pose curve '{prop}'.");
                channels.Add(prop, curve);
                foreach (var key in curve.keys)
                {
                    A.Require(Finite(key.time) && key.time >= 0 && key.time <= clip.length && Finite(key.value) &&
                        Finite(key.inTangent) && Finite(key.outTangent) && Finite(key.inWeight) && Finite(key.outWeight),
                        "Pose keys must be finite, continuous and within the clip. Stepped curves are unsupported.");
                    times.Add(key.time);
                }
            }

            int Count(string prefix) => channels.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal));
            bool position = Count(Position) != 0, scale = Count(Scale) != 0;
            int rotations = Count(Rotation), eulers = Count(Euler);
            A.Require((rotations == 0 || rotations == 4) && (eulers == 0 || rotations == 0),
                "Use four quaternion channels or raw Euler angles, without mixing representations.");
            bool rotate = rotations + eulers > 0;
            int width = (position ? 3 : 0) + (rotate ? 4 : 0) + (scale ? 3 : 0);
            keyCount += times.Count * width;
            A.Require(keyCount <= MaxKeys && bindings.Count + width <= 4096,
                "Converted clip exceeds 200000 keys or 4096 channels. Reduce sampleRate or clip length.");

            float ratio = multiplier ?? 1;
            if (position && !multiplier.HasValue && src.Path.Length > 0 && dst.Path.Length > 0)
            {
                float a = src.Position.magnitude, b = dst.Position.magnitude;
                if (a > 1e-6f && b > 1e-6f) ratio = b / a;
                else A.Require(a <= 1e-6f && b <= 1e-6f,
                    $"Only one rest offset at '{src.Path}' is zero. Set positionScale explicitly.");
            }
            A.Require(Finite(ratio) && ratio >= .0001f && ratio <= 10000, "Invalid rest length ratio. Set positionScale explicitly.");
            float Value(string key, float t, float fallback) => channels.TryGetValue(key, out var curve) ? curve.Evaluate(t) : fallback;
            Vector3 Read(string prefix, float t, Vector3 fallback) => new Vector3(
                Value(prefix + "x", t, fallback.x), Value(prefix + "y", t, fallback.y), Value(prefix + "z", t, fallback.z));

            // For a shared animated ancestor, its world-space motion factors out
            // of both poses. The constant parent basis includes static spacers.
            var basis = world ? Quaternion.Inverse(dst.ParentBasis) * src.ParentBasis : Quaternion.identity;
            var inverseRest = Quaternion.Inverse(src.Rotation);
            var scaleBasis = Quaternion.Inverse(src.Basis) * dst.Basis;
            var grid = times.ToArray();
            var previous = Quaternion.identity;
            var previousEuler = Vector3.zero;
            var samples = new float[10, grid.Length];
            for (int i = 0; i < grid.Length; i++)
            {
                float time = grid[i];
                if (position)
                {
                    var p = dst.Position + basis * (Read(Position, time, src.Position) - src.Position) * ratio;
                    A.Require(Finite(p), "Nonfinite position after conversion.");
                    for (int axis = 0; axis < 3; axis++) samples[axis, i] = p[axis];
                }
                if (rotate)
                {
                    Quaternion rotation;
                    if (eulers > 0)
                    {
                        var angles = Read(Euler, time, src.Rotation.eulerAngles);
                        var delta = angles - previousEuler;
                        A.Require(Finite(angles) && (i == 0 || Mathf.Abs(delta.x) + Mathf.Abs(delta.y) + Mathf.Abs(delta.z) < 180),
                            "Unresolved Euler turn. Increase sampleRate or add intermediate rotation keys.");
                        rotation = Quaternion.Euler(angles);
                        previousEuler = angles;
                    }
                    else rotation = Unit(new Quaternion(Value(Rotation + "x", time, 0), Value(Rotation + "y", time, 0),
                            Value(Rotation + "z", time, 0), Value(Rotation + "w", time, 0)));
                    var q = Unit(world
                        ? basis * rotation * inverseRest * Quaternion.Inverse(basis) * dst.Rotation
                        : dst.Rotation * inverseRest * rotation);
                    bool flip = i > 0 && Quaternion.Dot(previous, q) < 0;
                    for (int axis = 0; axis < 4; axis++) samples[axis + 3, i] = flip ? -q[axis] : q[axis];
                    previous = flip ? new Quaternion(-q.x, -q.y, -q.z, -q.w) : q;
                }
                if (scale)
                {
                    var s = Read(Scale, time, src.Scale);
                    var change = new Vector3(s.x / src.Scale.x, s.y / src.Scale.y, s.z / src.Scale.z);
                    if (world) change = ConvertScale(change, scaleBasis);
                    s = Vector3.Scale(dst.Scale, change);
                    A.Require(Positive(s), "Computed scale must be finite and positive.");
                    for (int axis = 0; axis < 3; axis++) samples[axis + 7, i] = s[axis];
                }
            }
            if (position) Emit(dst.Path, Position, 0, 3, grid, samples);
            if (rotate) Emit(dst.Path, Rotation, 3, 4, grid, samples);
            if (scale) Emit(dst.Path, Scale, 7, 3, grid, samples);
            return new Map { ["from"] = src.Path, ["to"] = dst.Path, ["samples"] = grid.Length,
                ["positionScale"] = position ? (object)ratio : null, ["rotation"] = rotate, ["scale"] = scale };
        }

        // Express the source diagonal scale change in the destination axes.
        // A non-diagonal result would require shear, which a Transform cannot encode.
        static Vector3 ConvertScale(Vector3 change, Quaternion basis)
        {
            Vector3 Apply(Vector3 axis) => Quaternion.Inverse(basis) * Vector3.Scale(change, basis * axis);
            var x = Apply(Vector3.right);
            var y = Apply(Vector3.up);
            var z = Apply(Vector3.forward);
            float tolerance = 1e-5f * Mathf.Max(1f, change.magnitude);
            A.Require(Mathf.Abs(x.y) <= tolerance && Mathf.Abs(x.z) <= tolerance &&
                Mathf.Abs(y.x) <= tolerance && Mathf.Abs(y.z) <= tolerance &&
                Mathf.Abs(z.x) <= tolerance && Mathf.Abs(z.y) <= tolerance,
                "World scale conversion would introduce shear. Use local space or uniform animation scale.");
            return new Vector3(x.x, y.y, z.z);
        }

        void Emit(string path, string property, int offset, int width, float[] times, float[,] values)
        {
            for (int axis = 0; axis < width; axis++)
            {
                var keys = new Keyframe[times.Length];
                float previous = 0;
                for (int i = 0; i < times.Length; i++)
                {
                    var v = values[offset + axis, i];
                    float slope = i + 1 < times.Length ? (values[offset + axis, i + 1] - v) / (times[i + 1] - times[i]) : 0;
                    A.Require(Finite(slope), "Invalid curve slope after sampling.");
                    keys[i] = new Keyframe(times[i], v, previous, slope);
                    previous = slope;
                }
                bindings.Add(EditorCurveBinding.FloatCurve(path, typeof(Transform), property + "xyzw"[axis]));
                curves.Add(new AnimationCurve(keys));
            }
        }

        internal void Write(AnimationClip copy)
        {
            copy.frameRate = rate;
            AnimationUtility.SetEditorCurves(copy, bindings.ToArray(), curves.ToArray());
            copy.EnsureQuaternionContinuity();
        }
    }
}
#endif
