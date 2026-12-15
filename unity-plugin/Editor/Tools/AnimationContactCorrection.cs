#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;

namespace UnityMCP
{
    internal sealed partial class AnimationPoseConversion
    {
        sealed class Leg
        {
            public string From, To, Hip, Knee;
            public Vector3? Pole;
        }

        static bool Within(string path, string ancestor) =>
            path == ancestor || path.StartsWith(ancestor + "/", StringComparison.Ordinal);

        sealed class ContactPlan
        {
            public readonly List<Leg> Legs = new List<Leg>();
            public readonly float SourceGround, TargetGround, Height, Speed, Minimum, Blend, Limit;
            public readonly ContactSurface Surface;
            public PlatformPose Pose(float time) => Surface?.Motion?.At(time) ?? PlatformPose.Identity;
            public GroundHit Ground(Vector3 p, float time) => Surface?.Sample(p, time) ??
                new GroundHit { Height = TargetGround, Normal = Vector3.up };

            public ContactPlan(object raw, GameObject source, GameObject target, Dictionary<string, string> paths)
            {
                var options = Plan.Fields(raw, "contacts", "feet", "sourceGround", "targetGround",
                    "height", "maxSpeed", "minSeconds", "blendSeconds", "maxCorrection", "surface");
                if (options.TryGetValue("surface", out var surface))
                {
                    A.Require(!options.ContainsKey("targetGround"), "Select surface or targetGround, not both.");
                    Surface = new ContactSurface(surface, source, target);
                }
                SourceGround = (float)Plan.Number(options, "sourceGround", 0, -10000, 10000);
                TargetGround = (float)Plan.Number(options, "targetGround", 0, -10000, 10000);
                Height = (float)Plan.Number(options, "height", .03, 0, 10);
                Speed = (float)Plan.Number(options, "maxSpeed", .1, 0, 100);
                Minimum = (float)Plan.Number(options, "minSeconds", .08, .001, 10);
                Blend = (float)Plan.Number(options, "blendSeconds", .08, 0, 2);
                Limit = (float)Plan.Number(options, "maxCorrection", .5, .0001, 100);

                var feet = options.ContainsKey("feet") ? Plan.List(options, "feet", 1, 4)
                    : source.GetComponentsInChildren<Transform>(true).Where(t => IsFoot(t.name))
                        .Select(t => (object)AnimationUtility.CalculateTransformPath(t, source.transform)).Take(5).ToList();
                A.Require(feet.Count >= 1 && feet.Count <= 4, "Pass contacts.feet with one to four exact source foot paths or {from,to} pairs.");
                var srcPaths = new HashSet<string>(paths.Keys, StringComparer.Ordinal);
                var dstPaths = new HashSet<string>(paths.Values, StringComparer.Ordinal);
                foreach (var item in feet)
                {
                    var pair = item is string s ? new Map { ["from"] = s } : Plan.Fields(item, "foot", "from", "to", "pole");
                    string from = Path(pair, "from");
                    paths.TryGetValue(from, out var mapped);
                    string to = pair.ContainsKey("to") ? Path(pair, "to") : mapped ?? from;
                    A.Require(mapped == to || (mapped == null && !dstPaths.Contains(to)), "Contact path conflicts with the curve mappings.");
                    var ancestor = AnimatedParent(from, srcPaths);
                    A.Require((ancestor == null ? null : paths[ancestor]) == AnimatedParent(to, dstPaths),
                        "Contact paths must share corresponding animated parents.");
                    var leg = new Leg { From = from, To = to, Knee = Parent(to), Hip = Parent(Parent(to)) };
                    A.Require(leg.Hip.Length > 0, "A target foot needs a knee and an upper leg below the selected rig root.");
                    A.Require(!Legs.Any(l => Within(from, l.From) || Within(l.From, from) ||
                        Within(leg.Hip, l.Hip) || Within(l.Hip, leg.Hip)),
                        "Use distinct source feet and independent target legs. Two contact solves cannot rotate a shared joint.");
                    if (pair.ContainsKey("pole"))
                    {
                        var v = Plan.List(pair, "pole", 3, 3);
                        A.Require(v.All(n => !(n is string) && SerializedEdit.TryDouble(n, out var f) && Math.Abs(f) <= 10000),
                            "pole requires three finite numbers.");
                        var pole = new Vector3(Convert.ToSingle(v[0]), Convert.ToSingle(v[1]), Convert.ToSingle(v[2]));
                        A.Require(pole.sqrMagnitude > 1e-8f, "pole must be a nonzero bend direction.");
                        leg.Pole = pole.normalized;
                    }
                    Legs.Add(leg);
                }
            }

            static string Path(Map pair, string key)
            {
                A.Require(pair.TryGetValue(key, out var raw) && raw is string s && s.Length > 0 && s.Length <= 1024 &&
                    !s.Contains("\\") && !s.Split('/').Any(p => p == "" || p == "." || p == ".."),
                    $"Each foot needs a relative {key} path.");
                return (string)raw;
            }

            static bool IsFoot(string name)
            {
                var n = name.Substring(name.LastIndexOf(':') + 1).Replace("_", "").Replace(".", "").ToLowerInvariant();
                return n == "foot" || n == "leftfoot" || n == "rightfoot" || n == "footl" || n == "footr";
            }
        }

        // All evaluation is in memory, in the same common root-parent frame used by Bake.
        struct Joint
        {
            public Vector3 P;
            public Quaternion R;
            public float Size;
            public static Joint Origin => new Joint { R = Quaternion.identity, Size = 1 };
        }

        sealed class Track
        {
            readonly Bone rest;
            readonly AnimationCurve[] channels = new AnimationCurve[13];
            readonly bool euler;
            public Track(Bone bone, Dictionary<(string, string), AnimationCurve> index)
            {
                rest = bone;
                int next = 0;
                foreach (var prefix in new[] { Position, Rotation, Scale, Euler })
                    foreach (char axis in prefix == Rotation ? "xyzw" : "xyz")
                        index.TryGetValue((bone.Path, prefix + axis), out channels[next++]);
                euler = channels[10] != null || channels[11] != null || channels[12] != null;
            }

            float Value(int i, float t, float fallback) => channels[i]?.Evaluate(t) ?? fallback;
            Vector3 Vec(int i, float t, Vector3 v) =>
                new Vector3(Value(i, t, v.x), Value(i + 1, t, v.y), Value(i + 2, t, v.z));

            public Joint Evaluate(Joint parent, float t)
            {
                var p = Vec(0, t, rest.Position);
                var r = rest.Rotation;
                if (euler) r = Quaternion.Euler(Vec(10, t, r.eulerAngles));
                else if (channels[3] != null) r = Unit(new Quaternion(Value(3,t,0), Value(4,t,0), Value(5,t,0), Value(6,t,0)));
                var scale = Vec(7, t, rest.Scale);
                A.Require(Positive(scale) && Mathf.Approximately(scale.x, scale.y) && Mathf.Approximately(scale.x, scale.z),
                    "Contact chains require positive uniform scale at every sample.");
                var world = new Joint {
                    P = parent.P + parent.R * (p * parent.Size), R = Unit(parent.R * r), Size = parent.Size * scale.x
                };
                A.Require(Finite(world.P) && Finite(world.Size) && world.Size > 0, "Invalid contact hierarchy transform.");
                return world;
            }
        }

        static Track[] Chain(string path, Dictionary<string, Bone> rig, Dictionary<(string, string), AnimationCurve> index)
        {
            var tracks = new List<Track>();
            while (true)
            {
                tracks.Add(new Track(rig[path], index));
                if (path.Length == 0) break;
                path = Parent(path);
            }
            tracks.Reverse();
            return tracks.ToArray();
        }

        struct LegPose
        {
            public Joint Parent, Hip, Knee, Foot;
        }

        static LegPose Evaluate(Track[] chain, float t)
        {
            var pose = new LegPose { Foot = Joint.Origin };
            foreach (var track in chain)
            {
                pose.Parent = pose.Hip;
                pose.Hip = pose.Knee;
                pose.Knee = pose.Foot;
                pose.Foot = track.Evaluate(pose.Knee, t);
            }
            return pose;
        }

        sealed class Plant
        {
            public int First, Last;
            public Vector3 Anchor;
            public GroundHit Ground;
            public Vector3 RestAnchor;
            public Quaternion RestOrientation;

            public Map Describe(float[] times, ContactPlan config)
            {
                var report = new Map {
                    ["start"] = times[First], ["end"] = times[Last],
                    ["anchor"] = new[] { Anchor.x, Anchor.y, Anchor.z }
                };
                if (Ground.SurfaceId != null)
                {
                    report["surfaceId"] = Ground.SurfaceId;
                    report["normal"] = new[] { Ground.Normal.x, Ground.Normal.y, Ground.Normal.z };
                }
                if (config.Surface?.Motion != null)
                {
                    var end = config.Pose(times[Last]).Plant(RestAnchor);
                    report["endAnchor"] = new[] { end.x, end.y, end.z };
                }
                return report;
            }
        }

        static List<Plant> Detect(float[] times, Vector3[] source, LegPose[] target, ContactPlan config)
        {
            var plants = new List<Plant>();
            bool Low(int i) => Mathf.Abs(source[i].y - config.SourceGround) <= config.Height + 1e-6f;
            int first = -1;
            for (int i = 1; i <= times.Length; i++)
            {
                if (i < times.Length && Low(i - 1) && Low(i) &&
                    Vector3.Distance(source[i - 1], source[i]) <= config.Speed * (times[i] - times[i - 1]) + 1e-6f)
                {
                    if (first < 0) first = i - 1;
                    continue;
                }
                if (first < 0) continue;
                if (times[i - 1] - times[first] >= config.Minimum - 1e-6f)
                {
                    var anchor = target[first].Foot.P;
                    var hit = config.Ground(anchor, times[first]);
                    var pose = config.Pose(times[first]);
                    anchor.y = hit.Height;
                    plants.Add(new Plant { First = first, Last = i - 1, Anchor = anchor, Ground = hit,
                        RestAnchor = pose.Unplant(anchor), RestOrientation = Quaternion.Inverse(pose.Turn) *
                            (config.Surface?.Align == true ? Align(target[first].Foot.R, hit.Normal) : target[first].Foot.R) });
                    A.Require(plants.Count <= 64, "More than 64 plants per foot. Increase minSeconds or split the clip.");
                }
                first = -1;
            }
            return plants;
        }

        // Two independent fade weights keep adjacent plant intervals anchored at
        // both ends even if the intervening swing is shorter than the blend time.
        static Vector3 Goal(int i, Joint foot, float[] times, List<Plant> plants, ContactPlan config,
            out Plant active, out Quaternion orientation)
        {
            active = null;
            orientation = foot.R;
            var pose = config.Pose(times[i]);
            Plant left = null, right = null;
            foreach (var plant in plants)
            {
                if (i >= plant.First && i <= plant.Last)
                {
                    active = plant;
                    if (config.Surface?.Motion != null)
                    {
                        orientation = pose.Turn * plant.RestOrientation;
                        return pose.Plant(plant.RestAnchor);
                    }
                    if (config.Surface?.Align == true) orientation = Align(foot.R, plant.Ground.Normal);
                    return plant.Anchor;
                }
                if (i < plant.First) { right = plant; break; }
                left = plant;
            }
            float Weight(float distance) => config.Blend == 0 ? 0 : Mathf.SmoothStep(1, 0, distance / config.Blend);
            float a = left == null ? 0 : Weight(times[i] - times[left.Last]);
            float b = right == null ? 0 : Weight(times[right.First] - times[i]);
            if (left != null && right != null)
            {
                float u = (times[i] - times[left.Last]) / (times[right.First] - times[left.Last]);
                if (a + b > 1) { a = 1 - u; b = u; }
            }
            var result = foot.P * (1 - a - b);
            if (left != null) result += pose.Plant(left.RestAnchor) * a;
            if (right != null) result += pose.Plant(right.RestAnchor) * b;
            result.y = Mathf.Max(config.Ground(result, times[i]).Height, result.y);
            if (config.Surface?.Motion != null && a + b > 0)
            {
                var r = a == 0 ? right.RestOrientation : b == 0 ? left.RestOrientation :
                    Quaternion.Slerp(left.RestOrientation, right.RestOrientation, b / (a + b));
                orientation = Quaternion.Slerp(foot.R, pose.Turn * r, a + b);
            }
            else if (config.Surface?.Align == true && a + b > 0)
            {
                var normal = Vector3.zero;
                if (left != null) normal += left.Ground.Normal * a;
                if (right != null) normal += right.Ground.Normal * b;
                orientation = Quaternion.Slerp(foot.R, Align(foot.R, normal / (a + b)), a + b);
            }
            return result;
        }

        static Quaternion Align(Quaternion rotation, Vector3 normal)
        {
            var up = rotation * Vector3.up;
            A.Require(Vector3.Dot(up, normal.normalized) > 0, "Foot +Y faces away from the support normal. Disable surface.align.");
            return Unit(SegmentTurn(up, normal) * rotation);
        }

        // Keep small rotations near the ends of the blend. The shortest rotation
        // between opposite segment directions has no unique axis.
        static Quaternion SegmentTurn(Vector3 from, Vector3 to)
        {
            from = from.normalized;
            to = to.normalized;
            var axis = Vector3.Cross(from, to);
            float w = 1 + Vector3.Dot(from, to);
            A.Require(w > 1e-6f, "Ambiguous segment reversal. Check the bend direction and maximum correction.");
            return Unit(new Quaternion(axis.x, axis.y, axis.z, w));
        }

        // Analytic two-link IK. Rotate each segment from its uncorrected vector,
        // retaining twist and compensating the foot to reach its requested orientation.
        static void Solve(Leg leg, LegPose pose, Vector3 goal, Quaternion orientation, float time, Quaternion[] local)
        {
            var hip = pose.Hip.P;
            var upper = pose.Knee.P - hip;
            var lower = pose.Foot.P - pose.Knee.P;
            float a = upper.magnitude, b = lower.magnitude;
            A.Require(a > 1e-5f && b > 1e-5f && Finite(a) && Finite(b), "Degenerate contact leg segments.");
            var upperWorld = pose.Hip.R;
            var lowerWorld = pose.Knee.R;
            if ((goal - pose.Foot.P).sqrMagnitude > 1e-12f)
            {
                var ray = goal - hip;
                var d = ray.magnitude;
                if (d <= 1e-5f || d > a + b + 1e-5f || d < Mathf.Abs(a - b) - 1e-5f)
                    throw new ArgumentException($"Unreachable contact on '{leg.To}' at {time:F4}s. Check the target ground and leg lengths.");
                var axis = ray / d;
                float along = (a * a + d * d - b * b) / (2 * d);
                float rise = Mathf.Sqrt(Mathf.Max(0, a * a - along * along));
                var bend = leg.Pole ?? Vector3.ProjectOnPlane(upper, upper + lower);
                bend = Vector3.ProjectOnPlane(bend, axis);
                A.Require(rise < 1e-5f || bend.sqrMagnitude > 1e-10f,
                    "Indeterminate knee direction. Supply a pole such as [0,0,1] for a straight leg.");
                var kneeOffset = axis * along + bend.normalized * rise;
                upperWorld = SegmentTurn(upper, kneeOffset) * upperWorld;
                lowerWorld = SegmentTurn(lower, ray - kneeOffset) * lowerWorld;
            }
            local[0] = Unit(Quaternion.Inverse(pose.Parent.R) * upperWorld);
            local[1] = Unit(Quaternion.Inverse(upperWorld) * lowerWorld);
            local[2] = Unit(Quaternion.Inverse(lowerWorld) * orientation);
        }

        sealed class Metrics
        {
            float slide, penetration, drift, normalError, travel, angleError;
            Vector3 lastRest;
            public void Observe(Joint foot, Vector3 previous, Plant plant, int i, GroundHit ground, PlatformPose pose)
            {
                var p = foot.P;
                penetration = Mathf.Max(penetration, ground.Height - p.y);
                if (plant == null) return;
                normalError = Mathf.Max(normalError, Vector3.Angle(foot.R * Vector3.up, ground.Normal));
                var rest = pose.Unplant(p);
                drift = Mathf.Max(drift, Vector3.Distance(rest, plant.RestAnchor));
                angleError = Mathf.Max(angleError, Quaternion.Angle(foot.R, pose.Turn * plant.RestOrientation));
                if (i > plant.First)
                {
                    slide += Vector3.ProjectOnPlane(rest - lastRest, Vector3.up).magnitude;
                    travel += Vector3.Distance(previous, p);
                }
                lastRest = rest;
            }

            public Map Json(ContactSurface surface)
            {
                var report = new Map { ["slideDistance"] = slide, ["maxPenetration"] = penetration, ["maxAnchorError"] = drift };
                if (surface != null) report["maxNormalErrorDegrees"] = normalError;
                if (surface?.Motion != null)
                {
                    report["plantedTravel"] = travel;
                    report["maxOrientationErrorDegrees"] = angleError;
                }
                return report;
            }
        }

        Dictionary<(string, string), AnimationCurve> OutputIndex() =>
            Enumerable.Range(0, bindings.Count).ToDictionary(i => (bindings[i].path, bindings[i].propertyName), i => curves[i]);

        void ReplaceRotation(string path, float[] times, float[,] values)
        {
            for (int i = bindings.Count - 1; i >= 0; i--)
            {
                if (bindings[i].path != path || !bindings[i].propertyName.StartsWith(Rotation, StringComparison.Ordinal)) continue;
                keyCount -= curves[i].length;
                curves.RemoveAt(i);
                bindings.RemoveAt(i);
            }
            keyCount += times.Length * 4;
            A.Require(keyCount <= MaxKeys && bindings.Count + 4 <= 4096, "Contact correction exceeds curve limits. Reduce sampleRate or clip length.");
            Emit(path, Rotation, 0, 4, times, values);
        }

        Map CorrectContacts(AnimationClip clip, ContactPlan config, Dictionary<string, Bone> source, Dictionary<string, Bone> target)
        {
            var original = AnimationUtility.GetCurveBindings(clip).ToDictionary(b => (b.path, b.propertyName),
                b => AnimationUtility.GetEditorCurve(clip, b));
            var converted = OutputIndex();
            var grid = new SortedSet<float> { 0, clip.length };
            for (int i = 1; i < clip.length * (double)rate; i++) grid.Add((float)(i / (double)rate));
            foreach (var pair in original)
                if (config.Legs.Any(l => pair.Key.path == "" || Within(l.From, pair.Key.path)))
                    foreach (var key in pair.Value.keys) grid.Add(key.time);
            config.Surface?.Motion?.Prepare(grid, clip.length);
            A.Require(grid.Count <= 12001 && grid.Count * config.Legs.Count <= 16000, "Too many contact samples. Reduce sampleRate or clip length.");
            var times = grid.ToArray();
            var before = new Metrics();
            var after = new Metrics();
            var reports = new List<Map>();
            var count = new int[times.Length];
            var offsets = new Vector3[times.Length];
            var conflicting = new bool[times.Length];
            int total = 0;
            float peak = 0;
            foreach (var leg in config.Legs)
            {
                var sourceChain = Chain(leg.From, source, original);
                var targetChain = Chain(leg.To, target, converted);
                var src = times.Select(t => Evaluate(sourceChain, t).Foot.P).ToArray();
                var poses = times.Select(t => Evaluate(targetChain, t)).ToArray();
                var plants = Detect(times, src, poses, config);
                total += plants.Count;
                var report = new Map {
                    ["from"] = leg.From, ["to"] = leg.To, ["upper"] = leg.Hip, ["knee"] = leg.Knee,
                    ["pole"] = leg.Pole.HasValue ? (object)new[] { leg.Pole.Value.x, leg.Pole.Value.y, leg.Pole.Value.z } : null,
                    ["intervals"] = plants.Select(p => p.Describe(times, config)).ToList()
                };
                reports.Add(report);
                if (plants.Count == 0)
                {
                    report["skipped"] = "noSustainedPlant";
                    continue;
                }
                var values = new[] { new float[4, times.Length], new float[4, times.Length], new float[4, times.Length] };
                var local = new Quaternion[3];
                var active = new Plant[times.Length];
                var goals = new Vector3[times.Length];
                var orientations = new Quaternion[times.Length];
                for (int i = 0; i < times.Length; i++)
                {
                    var current = poses[i].Foot.P;
                    goals[i] = Goal(i, poses[i].Foot, times, plants, config, out active[i], out orientations[i]);
                    var shift = goals[i] - current;
                    peak = Mathf.Max(peak, shift.magnitude);
                    if (peak > config.Limit)
                        throw new ArgumentException($"Contact on '{leg.To}' at {times[i]:F4}s exceeds maxCorrection. Check rig scale and contact settings.");
                    if (active[i] != null)
                    {
                        if (count[i]++ == 0) offsets[i] = shift;
                        else if (Vector3.Distance(offsets[i], shift) > .001f) conflicting[i] = true;
                    }
                    Solve(leg, poses[i], goals[i], orientations[i], times[i], local);
                    for (int joint = 0; joint < 3; joint++)
                    {
                        var keys = values[joint];
                        var q = local[joint];
                        float dot = 0;
                        if (i > 0) for (int k = 0; k < 4; k++) dot += keys[k, i - 1] * q[k];
                        A.Require(i == 0 || Mathf.Abs(dot) > .01f, "Ambiguous contact rotation. Increase the sample rate or specify a stable pole.");
                        for (int k = 0; k < 4; k++) keys[k, i] = dot < 0 ? -q[k] : q[k];
                    }
                }
                ReplaceRotation(leg.Hip, times, values[0]);
                ReplaceRotation(leg.Knee, times, values[1]);
                ReplaceRotation(leg.To, times, values[2]);

                // Measure the actual emitted curves, including normalization and
                // parent transforms, rather than reporting the requested goal.
                var corrected = Chain(leg.To, target, OutputIndex());
                var previous = Vector3.zero;
                for (int i = 0; i < times.Length; i++)
                {
                    var foot = Evaluate(corrected, times[i]).Foot;
                    var ground = config.Ground(foot.P, times[i]);
                    var platform = config.Pose(times[i]);
                    A.Require(Vector3.Distance(foot.P, goals[i]) <= .0002f &&
                        Quaternion.Angle(foot.R, orientations[i]) <= .15f &&
                        foot.P.y >= ground.Height - .0005f &&
                        (active[i] == null || (ground.SurfaceId == active[i].Ground.SurfaceId && Mathf.Abs(foot.P.y - ground.Height) <= .0005f &&
                            (config.Surface?.Align != true || Vector3.Angle(foot.R * Vector3.up, ground.Normal) <= .15f))),
                        "Contact residual exceeded tolerance. Check scale and bend directions.");
                    before.Observe(poses[i].Foot, i == 0 ? Vector3.zero : poses[i - 1].Foot.P, active[i], i, config.Ground(poses[i].Foot.P, times[i]), platform);
                    after.Observe(foot, previous, active[i], i, ground, platform);
                    previous = foot.P;
                }
            }
            A.Require(total > 0, "No sustained source foot contacts. Check feet, sourceGround, height, maxSpeed and minSeconds.");
            var summary = new Map {
                ["solver"] = "twoBoneIK", ["feet"] = reports, ["plants"] = total, ["samples"] = times.Length,
                ["sourceGround"] = config.SourceGround,
                ["height"] = config.Height, ["maxSpeed"] = config.Speed, ["minSeconds"] = config.Minimum,
                ["blendSeconds"] = config.Blend, ["maxCorrection"] = config.Limit, ["peakCorrection"] = peak,
                ["simultaneousSamples"] = count.Count(c => c > 1), ["conflictingSamples"] = conflicting.Count(c => c),
                ["before"] = before.Json(config.Surface), ["after"] = after.Json(config.Surface)
            };
            if (config.Surface != null) summary["surface"] = config.Surface.Report();
            else summary["targetGround"] = config.TargetGround;
            return summary;
        }
    }
}
#endif
