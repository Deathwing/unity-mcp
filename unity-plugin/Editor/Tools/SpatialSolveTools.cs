#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal static class SpatialSolveTools
    {
        private const int CandidateLimit = 64;
        private const int JumpSegments = 24;
        private const string Vec = PhysicsTools.Vec3Schema;
        private const string Vectors = "{\"type\":\"array\",\"items\":" + Vec + "}";

        [MCPTool("spatial_solve", Description = "Rank 3D placements by clearance, camera sightline, swept path and ballistic jump constraints.",
            Details = "Evaluate 1–64 world-space foot positions or generate a grid. Returns feasible suggestions ranked by distance to preferred, with measurements and reasons for rejected candidates. Uses the active scene's 3D physics world, an upright capsule and optional camera center-point visibility. A path supplies a start and optional intermediate waypoints. A jump tests the final leg and can exclude known shortcut takeoffs. Scene objects are never moved.",
            ReadOnly = true, Tags = new[] { "physics", "level-design" })]
        [MCPParam("candidates", JsonSchema = Vectors, Description = "1–64 candidate foot positions. Supply candidates or grid.")]
        [MCPParam("grid", Type = "object", Description = "Generate positions from {origin,step,counts:[nx,ny,nz]}. Each step is a world-space axis increment. Product of counts at most 64.")]
        [MCPParam("radius", Type = "number", Description = "Upright capsule radius in world units (default 0.3).")]
        [MCPParam("height", Type = "number", Description = "Capsule height including both caps (default 1.8, minimum twice radius).")]
        [MCPParam("layerMask", Type = "integer", Description = "Signed 32-bit solid collider mask (default -1). All queries ignore triggers.")]
        [MCPParam("groundTolerance", Type = "number", Description = "Require supporting ground within this distance below the feet at candidates and jump takeoffs (0–10). Omit to allow hypothetical platforms.")]
        [MCPParam("camera", JsonSchema = "{\"anyOf\":[{\"type\":\"string\"},{\"type\":\"object\"}]}", Description = "Camera or GameObject handle. Require the candidate sight point in the viewport and unobstructed by colliders.")]
        [MCPParam("sightOffset", JsonSchema = Vec, Description = "World-space offset of the sight point from the candidate feet (default capsule midpoint). Requires camera.")]
        [MCPParam("path", JsonSchema = Vectors, Description = "1–16 foot positions, starting at the route origin. Sweep the capsule along these waypoints, then to each candidate.")]
        [MCPParam("jump", Type = "object", Description = "Make the final path leg a ballistic jump. Supply {verticalSpeed,maxHorizontalSpeed,gravity}; gravity is a positive downward acceleration. Requires path.")]
        [MCPParam("forbiddenFrom", JsonSchema = Vectors, Description = "Up to 8 alternative takeoff positions. Reject a candidate reachable by the same jump from any of them.")]
        [MCPParam("preferred", JsonSchema = Vec, Description = "Rank feasible suggestions by distance to this position. Default is the last waypoint or input order.")]
        internal static object Solve(Map args)
        {
            try
            {
                var candidates = Candidates(args);
                var scene = SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded) return ToolError.NotSupported("An active, loaded scene is required.");
                var query = new Query(args, scene.GetPhysicsScene());
                if (args.TryGetValue("camera", out var handle))
                {
                    if (handle == null) return ToolError.InvalidArgs("camera must identify a Camera or GameObject.");
                    query.Camera = VisualCapture.ResolveSpecCamera(new CaptureSpec { Camera = handle }, out var error);
                    if (query.Camera == null) return error;
                    if (!query.Camera.gameObject.scene.IsValid() || query.Camera.gameObject.scene.GetPhysicsScene() != query.World)
                        return ToolError.InvalidArgs("camera must belong to the active scene's physics world.");
                }
                Physics.SyncTransforms();
                return query.Evaluate(candidates, scene.name);
            }
            catch (ArgumentException error)
            {
                return ToolError.InvalidArgs(error.Message);
            }
        }

        private static List<Vector3> Candidates(Map args)
        {
            if (args.ContainsKey("grid") == args.ContainsKey("candidates"))
                throw new ArgumentException("Supply exactly one of candidates and grid.");
            if (args.ContainsKey("candidates")) return Points(args["candidates"], "candidates", CandidateLimit);
            var grid = Fields(args["grid"], "grid", "origin", "step", "counts");
            var origin = Point(grid["origin"], "grid.origin");
            var step = Point(grid["step"], "grid.step");
            var counts = Point(grid["counts"], "grid.counts");
            for (var axis = 0; axis < 3; axis++)
            {
                if (counts[axis] < 1 || counts[axis] > CandidateLimit || Mathf.Floor(counts[axis]) != counts[axis])
                    throw new ArgumentException("grid.counts must contain three positive integers up to 64.");
                if (counts[axis] > 1 && step[axis] == 0)
                    throw new ArgumentException("grid.step must be nonzero on each axis with multiple samples.");
            }
            if (counts.x * counts.y * counts.z > CandidateLimit) throw new ArgumentException("Grid exceeds 64 positions.");
            var result = new List<Vector3>();
            for (var z = 0; z < counts.z; z++)
                for (var y = 0; y < counts.y; y++)
                    for (var x = 0; x < counts.x; x++)
                    {
                        var p = origin + Vector3.Scale(step, new Vector3(x, y, z));
                        CheckPointRange(p, "generated position");
                        result.Add(p);
                    }
            return result;
        }

        private static Map Fields(object raw, string name, params string[] keys)
        {
            if (!(raw is Map obj) || obj.Count != keys.Length || keys.Any(key => !obj.ContainsKey(key)))
                throw new ArgumentException(name + " requires {" + string.Join(", ", keys) + "}.");
            return obj;
        }

        private static List<Vector3> Points(object raw, string key, int limit)
        {
            if (!(raw is List<object> list) || list.Count < 1 || list.Count > limit)
                throw new ArgumentException($"{key} requires 1–{limit} positions.");
            return list.Select((value, i) => Point(value, $"{key}[{i}]")).ToList();
        }

        private static Vector3 Point(object raw, string name)
        {
            bool complete = raw is Map map && map.Count == 3 && map.ContainsKey("x") && map.ContainsKey("y") && map.ContainsKey("z")
                || raw is List<object> list && list.Count == 3;
            if (!complete || !SerializedEdit.TryVector3(raw, Vector3.zero, out var p, out _))
                throw new ArgumentException(name + " requires {x,y,z} or [x,y,z].");
            CheckPointRange(p, name);
            return p;
        }

        private static void CheckPointRange(Vector3 p, string name)
        {
            for (var axis = 0; axis < 3; axis++)
                if (!(Mathf.Abs(p[axis]) <= 1000000))
                    throw new ArgumentException(name + " coordinates must be finite and within ±1,000,000.");
        }

        private static double Number(Map args, string key, double fallback, double min, double max)
        {
            if (!args.TryGetValue(key, out var raw)) return fallback;
            if (raw is string || !SerializedEdit.TryDouble(raw, out var n) || !(n >= min && n <= max))
                throw new ArgumentException($"{key} must be a number in [{min}, {max}].");
            return n;
        }

        private static Map Position(Vector3 p) => new Map { ["x"] = p.x, ["y"] = p.y, ["z"] = p.z };

        private sealed class Query
        {
            internal readonly PhysicsScene World;
            internal Camera Camera;
            private readonly float radius, height, castRadius;
            private readonly float? groundTolerance;
            private readonly int mask;
            private readonly Vector3 sightOffset;
            private readonly List<Vector3> path, forbidden;
            private readonly Vector3? preferred;
            private readonly float verticalSpeed, horizontalSpeed, gravity;
            private readonly Collider[] overlap = new Collider[1];
            private const QueryTriggerInteraction IgnoreTriggers = QueryTriggerInteraction.Ignore;

            internal Query(Map args, PhysicsScene world)
            {
                World = world;
                radius = (float)Number(args, "radius", 0.3, 0.005, 1000);
                height = (float)Number(args, "height", 1.8, 0.01, 2000);
                if (height < 2 * radius) throw new ArgumentException("height must be at least twice radius.");
                castRadius = radius - Mathf.Min(0.001f, radius * 0.01f);
                var layers = Number(args, "layerMask", -1, int.MinValue, int.MaxValue);
                if (layers != Math.Truncate(layers)) throw new ArgumentException("layerMask must be an integer.");
                mask = (int)layers;
                if (args.ContainsKey("groundTolerance"))
                    groundTolerance = (float)Number(args, "groundTolerance", 0, 0, 10);
                sightOffset = args.TryGetValue("sightOffset", out var so) ? Point(so, "sightOffset") : Vector3.up * (height / 2);
                if (so != null && !args.ContainsKey("camera")) throw new ArgumentException("sightOffset requires camera.");
                path = args.TryGetValue("path", out var via) ? Points(via, "path", 16) : new List<Vector3>();
                if (args.TryGetValue("preferred", out var pref)) preferred = Point(pref, "preferred");
                else if (path.Count > 0) preferred = path[path.Count - 1];
                if (args.TryGetValue("jump", out var jump))
                {
                    if (path.Count == 0) throw new ArgumentException("jump requires path with at least a takeoff position.");
                    var fields = Fields(jump, "jump", "verticalSpeed", "maxHorizontalSpeed", "gravity");
                    verticalSpeed = (float)Number(fields, "verticalSpeed", 0, 0.01, 1000);
                    horizontalSpeed = (float)Number(fields, "maxHorizontalSpeed", 0, 0, 1000);
                    gravity = (float)Number(fields, "gravity", 0, 0.01, 1000);
                }
                forbidden = args.TryGetValue("forbiddenFrom", out var starts) ? Points(starts, "forbiddenFrom", 8) : new List<Vector3>();
                if (forbidden.Count > 0 && gravity == 0) throw new ArgumentException("forbiddenFrom requires jump.");
            }

            internal Map Evaluate(List<Vector3> candidates, string scene)
            {
                var suggestions = new List<Map>();
                var rejected = new List<Map>();
                var approachError = Approach();
                for (var i = 0; i < candidates.Count; i++)
                {
                    var p = candidates[i];
                    var evidence = new Map();
                    var reasons = new List<Map>();
                    var row = new Map { ["index"] = i, ["position"] = Position(p), ["evidence"] = evidence };
                    if (preferred.HasValue) row["preferenceDistance"] = Vector3.Distance(p, preferred.Value);
                    var blocker = Occupant(p);
                    if (blocker != null) reasons.Add(Failure("occupied", blocker));
                    if (!Supported(p)) reasons.Add(Failure("no_support"));
                    if (Camera != null) Visibility(p + sightOffset, evidence, reasons);
                    if (approachError != null) reasons.Add(approachError);
                    else if (path.Count > 0)
                    {
                        var start = path[path.Count - 1];
                        if (gravity > 0)
                        {
                            var failure = Jump(start, p, evidence);
                            if (failure != null) reasons.Add(failure);
                        }
                        else if (Sweep(start, p, out var hit)) reasons.Add(Failure("path_blocked", hit.collider));
                    }
                    for (var j = 0; j < forbidden.Count; j++)
                    {
                        var takeoff = forbidden[j];
                        if (Occupant(takeoff) != null || !Supported(takeoff) || Jump(takeoff, p, null) != null) continue;
                        var shortcut = Failure("shortcut_reachable");
                        shortcut["forbiddenIndex"] = j;
                        reasons.Add(shortcut);
                    }
                    if (reasons.Count == 0) suggestions.Add(row);
                    else { row["reasons"] = reasons; rejected.Add(row); }
                }
                if (preferred.HasValue)
                    suggestions = suggestions.OrderBy(row => (float)row["preferenceDistance"]).ToList();
                return new Map { ["scene"] = scene, ["evaluated"] = candidates.Count, ["feasible"] = suggestions.Count,
                    ["suggestions"] = suggestions, ["rejected"] = rejected };
            }

            private Map Approach()
            {
                for (var i = 0; i < path.Count; i++)
                {
                    var blocker = Occupant(path[i]);
                    if (blocker == null && i > 0 && Sweep(path[i - 1], path[i], out var hit)) blocker = hit.collider;
                    if (blocker == null) continue;
                    var failure = Failure("path_blocked", blocker);
                    failure["waypointIndex"] = i;
                    return failure;
                }
                if (gravity > 0 && !Supported(path[path.Count - 1])) return Failure("takeoff_unsupported");
                return null;
            }

            private Collider Occupant(Vector3 feet)
            {
                var low = feet + Vector3.up * radius;
                var high = feet + Vector3.up * (height - radius);
                return World.OverlapCapsule(low, high, castRadius, overlap, mask, IgnoreTriggers) > 0 ? overlap[0] : null;
            }

            private bool Supported(Vector3 feet)
            {
                if (!groundTolerance.HasValue) return true;
                const float lift = 0.005f;
                return World.Raycast(feet + Vector3.up * lift, Vector3.down, out var hit,
                    lift + groundTolerance.Value + 0.0001f, mask, IgnoreTriggers) && hit.normal.y > 0;
            }

            private bool Sweep(Vector3 from, Vector3 to, out RaycastHit hit, float upperMargin = 0)
            {
                var motion = to - from;
                hit = default;
                return motion.sqrMagnitude > 0 && World.CapsuleCast(from + Vector3.up * radius,
                    from + Vector3.up * (height - radius + upperMargin), castRadius,
                    motion.normalized, out hit, motion.magnitude, mask, IgnoreTriggers);
            }

            private Map Jump(Vector3 from, Vector3 to, Map evidence)
            {
                var delta = to - from;
                var discriminant = verticalSpeed * verticalSpeed - 2 * gravity * delta.y;
                if (discriminant < 0) return Failure("jump_too_high");
                var flight = (verticalSpeed + Mathf.Sqrt(discriminant)) / gravity;
                var planar = new Vector3(delta.x, 0, delta.z);
                var speed = planar.magnitude / flight;
                if (evidence != null)
                {
                    evidence["flightSeconds"] = flight;
                    evidence["horizontalSpeed"] = speed;
                }
                if (speed > horizontalSpeed) return Failure("jump_too_far");
                // Each chord lies below the true parabola. Extend its upper cap by the
                // maximum sagitta so a low ceiling between samples is still detected.
                var dt = flight / JumpSegments;
                var margin = gravity * dt * dt / 8;
                var previous = from;
                for (var i = 1; i <= JumpSegments; i++)
                {
                    var t = i * dt;
                    var next = i == JumpSegments ? to : from + planar * (i / (float)JumpSegments)
                        + Vector3.up * (verticalSpeed * t - 0.5f * gravity * t * t);
                    // Casts skip colliders already overlapping the start, including
                    // geometry inside the conservative upper cap at segment boundaries.
                    var low = previous + Vector3.up * radius;
                    var high = previous + Vector3.up * (height - radius + margin);
                    var blocker = World.OverlapCapsule(low, high, castRadius, overlap, mask, IgnoreTriggers) > 0
                        ? overlap[0] : null;
                    if (blocker == null && Sweep(previous, next, out var hit, margin)) blocker = hit.collider;
                    if (blocker != null)
                    {
                        var failure = Failure("jump_blocked", blocker);
                        failure["segment"] = i;
                        return failure;
                    }
                    previous = next;
                }
                return null;
            }

            private void Visibility(Vector3 target, Map evidence, List<Map> reasons)
            {
                var viewport = Camera.WorldToViewportPoint(target);
                evidence["viewport"] = Position(viewport);
                if (viewport.z < Camera.nearClipPlane || viewport.z > Camera.farClipPlane ||
                    viewport.x < 0 || viewport.x > 1 || viewport.y < 0 || viewport.y > 1)
                {
                    reasons.Add(Failure("outside_viewport"));
                    return;
                }
                var ray = Camera.ViewportPointToRay(viewport);
                var occluders = mask & Camera.cullingMask;
                var distance = Vector3.Distance(ray.origin, target);
                if (World.OverlapSphere(ray.origin, 0.0001f, overlap, occluders, IgnoreTriggers) > 0)
                    reasons.Add(Failure("occluded", overlap[0]));
                else if (World.Raycast(ray.origin, ray.direction, out var hit, distance, occluders, IgnoreTriggers))
                    reasons.Add(Failure("occluded", hit.collider));
            }

            private static Map Failure(string code, Collider blocker = null)
            {
                var result = new Map { ["code"] = code };
                if (blocker != null) result["colliderPath"] = ToolRegistry.GetGameObjectPath(blocker.gameObject);
                return result;
            }
        }
    }
}
#endif
