#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using A = UnityMCP.GraphAuthoringApi;
using Plan = UnityMCP.SceneAuthoringPlan;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    internal sealed partial class AnimationPoseConversion
    {
        struct GroundHit
        {
            public float Height;
            public Vector3 Normal;
            public string SurfaceId;
        }

        // Restrict every query to explicitly selected geometry. A scene-wide ray
        // could silently snap to the character, a prop or a different loaded scene.
        sealed class ContactSurface
        {
            readonly GameObject root;
            readonly Transform frame;
            readonly List<Component> shapes = new List<Component>();
            readonly List<float> samples = new List<float>();
            readonly string geometryHash;
            readonly float offset, maxSlope, probe;
            public readonly bool Align;
            public readonly PlatformMotion Motion;
            float lowest = float.PositiveInfinity, highest = float.NegativeInfinity, steepest;

            static float[] V(Vector3 v) => new[] { v.x, v.y, v.z };

            public ContactSurface(object raw, GameObject source, GameObject target)
            {
                var options = Plan.Fields(raw, "surface", "target", "align", "offset", "maxSlope", "probe", "motion");
                A.Require(!options.ContainsKey("align") || options["align"] is bool, "surface.align must be a boolean.");
                Align = ToolRegistry.GetBool(options, "align");
                offset = (float)Plan.Number(options, "offset", 0, 0, 10);
                maxSlope = (float)Plan.Number(options, "maxSlope", 45, 0, 80);
                probe = (float)Plan.Number(options, "probe", 2, .01, 100);
                root = AnimationRetargetTools.PoseRoot(options, "target");
                A.Require(root.scene.IsValid() && root.scene.isLoaded && root.activeInHierarchy &&
                    !EditorUtility.IsPersistent(root) && root.scene == target.scene,
                    "Use active surface geometry and a destination rig in the same loaded scene.");
                foreach (var rig in new[] { source, target })
                    A.Require(!root.transform.IsChildOf(rig.transform) && !rig.transform.IsChildOf(root.transform),
                        "Select a surface hierarchy separate from both rigs.");

                // IK is in the parent frame of the selected destination. A yaw
                // rotation and a translation preserve its vertical and unit scale.
                frame = target.transform.parent;
                var state = new List<object>();
                if (frame)
                {
                    foreach (var axis in new[] { Vector3.right, Vector3.up, Vector3.forward })
                        A.Require((frame.TransformVector(axis) - frame.rotation * axis).sqrMagnitude <= 1e-10f,
                            "The target parent frame must have unit scale and no shear.");
                    A.Require((frame.up - Vector3.up).sqrMagnitude <= 1e-10f, "The target parent frame must be upright.");
                    state.Add(new object[] { ToolRegistry.GetObjectId(frame), V(frame.position), V(frame.forward) });
                }
                if (options.TryGetValue("motion", out var motion))
                    Motion = new PlatformMotion(motion, root.transform, frame, offset);
                Physics.SyncTransforms();
#if UNITY_MCP_HAS_TERRAIN
                foreach (var terrain in root.GetComponentsInChildren<Terrain>())
                {
                    if (!terrain.isActiveAndEnabled) continue;
                    A.Require(Motion == null, "Platform motion supports colliders only. Keep Terrain static.");
                    var data = terrain.terrainData;
                    A.Require(data != null && Quaternion.Angle(terrain.transform.rotation, Quaternion.identity) < .001f &&
                        (terrain.transform.lossyScale - Vector3.one).sqrMagnitude < 1e-10f && Positive(data.size),
                        "Terrain sampling needs valid TerrainData, identity rotation and unit scale.");
                    shapes.Add(terrain);
                    state.Add(new object[] { ToolRegistry.GetObjectId(terrain), V(terrain.transform.position),
                        V(data.size), data.heightmapResolution, Dependency(data) });
                }
#endif
                foreach (var collider in root.GetComponentsInChildren<Collider>())
                {
                    if (!collider.enabled || collider.isTrigger) continue;
                    bool terrainCollider = collider.GetType().FullName == "UnityEngine.TerrainCollider";
#if UNITY_MCP_HAS_TERRAIN
                    // Unity's default terrain has both components. The heightfield
                    // above is authoritative and includes explicit terrain holes.
                    if (terrainCollider && collider.TryGetComponent<Terrain>(out var terrain) && terrain.isActiveAndEnabled) continue;
#endif
                    A.Require(!terrainCollider || Motion == null, "Platform motion does not support terrain colliders.");
                    A.Require(collider.attachedRigidbody == null && (terrainCollider || collider is BoxCollider ||
                        collider is SphereCollider || collider is CapsuleCollider || collider is MeshCollider mesh && mesh.sharedMesh),
                        "Use static box, sphere, capsule, mesh or terrain surfaces without attached rigidbodies.");
                    shapes.Add(collider);
                    var t = collider.transform;
                    state.Add(new object[] { ToolRegistry.GetObjectId(collider), V(t.position), V(t.TransformVector(Vector3.right)),
                        V(t.TransformVector(Vector3.up)), V(t.TransformVector(Vector3.forward)),
                        A.Hash(EditorJsonUtility.ToJson(collider)), collider is MeshCollider m ? Dependency(m.sharedMesh) : null });
                }
                A.Require(shapes.Count > 0 && shapes.Count <= 64,
                    "surface.target must contain 1–64 enabled non-trigger colliders or terrains.");
                geometryHash = Plan.Hash(new Map { ["geometry"] = state });
            }

            static object Dependency(UnityEngine.Object asset)
            {
                var path = AssetDatabase.GetAssetPath(asset);
                return new object[] { ToolRegistry.GetObjectId(asset), string.IsNullOrEmpty(path) ? null :
                    AssetDatabase.GetAssetDependencyHash(path).ToString() };
            }

            bool Intersect(Component shape, Vector3 point, Vector3 up, out float y, out Vector3 normal)
            {
                y = 0;
                normal = Vector3.up;
#if UNITY_MCP_HAS_TERRAIN
                if (shape is Terrain terrain)
                {
                    var data = terrain.terrainData;
                    var origin = terrain.transform.position;
                    float u = (point.x - origin.x) / data.size.x, v = (point.z - origin.z) / data.size.z;
                    if (u < 0 || u > 1 || v < 0 || v > 1) return false;
                    int n = data.holesResolution;
                    if (data.IsHole(Mathf.Min(n - 1, (int)(u * n)), Mathf.Min(n - 1, (int)(v * n)))) return false;
                    y = origin.y + data.GetInterpolatedHeight(u, v);
                    normal = data.GetInterpolatedNormal(u, v);
                    return Mathf.Abs(y - point.y) <= probe;
                }
#endif
                var collider = (Collider)shape;
                var bounds = collider.bounds;
                // Inverse-transform the vertical ray into the original collider
                // frame. Start above its projected bounds, including tilted poses.
                float reach = Mathf.Max(probe, Vector3.Dot(bounds.center - point, up) + bounds.extents.magnitude + .01f);
                var ray = new Ray(point + up * reach, -up);
                if (!bounds.IntersectRay(ray) || !collider.Raycast(ray, out var hit, reach + probe)) return false;
                float rise = Vector3.Dot(hit.point - point, up);
                y = point.y + rise;
                normal = hit.normal;
                return Mathf.Abs(rise) <= probe;
            }

            public GroundHit Sample(Vector3 p, float time)
            {
                var pose = Motion?.At(time) ?? PlatformPose.Identity;
                var rest = pose.ToRest(p);
                var point = frame ? frame.TransformPoint(rest) : rest;
                var up = Quaternion.Inverse(pose.Turn) * Vector3.up;
                if (frame) up = frame.TransformDirection(up);
                int index = -1;
                float height = 0;
                var normal = Vector3.up;
                for (int i = 0; i < shapes.Count; i++)
                {
                    if (!Intersect(shapes[i], point, up, out var y, out var n)) continue;
                    if (index >= 0) throw new ArgumentException($"Ambiguous surface at {point}. Select a single supporting surface at each probe.");
                    index = i;
                    height = p.y + (y - point.y);
                    normal = pose.Turn * (frame ? frame.InverseTransformDirection(n) : n);
                }
                if (index < 0) throw new ArgumentException($"Missing surface under {point}. Check coverage, terrain holes and surface.probe.");
                A.Require(Finite(height) && Finite(normal) && normal.sqrMagnitude > .5f, "Invalid surface hit.");
                normal.Normalize();
                float slope = Vector3.Angle(normal, Vector3.up);
                A.Require(slope <= maxSlope + .001f, "Surface slope exceeds maxSlope.");
                height += offset;
                lowest = Mathf.Min(lowest, height);
                highest = Mathf.Max(highest, height);
                steepest = Mathf.Max(steepest, slope);
                // Include every hit, even swing samples absent from the compact report.
                samples.Add(index);
                samples.Add(p.x);
                samples.Add(p.z);
                samples.Add(height);
                samples.Add(normal.x);
                samples.Add(normal.y);
                samples.Add(normal.z);
                return new GroundHit { Height = height, Normal = normal, SurfaceId = ToolRegistry.GetObjectId(shapes[index]) };
            }

            public static string HashSamples(List<float> samples)
            {
                byte[] bytes = new byte[samples.Count * sizeof(float)];
                Buffer.BlockCopy(samples.ToArray(), 0, bytes, 0, bytes.Length);
                using (var sha = SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }

            public Map Report()
            {
                var result = new Map {
                        ["target"] = ObjectRefResolver.Describe(root), ["shapes"] = shapes.Count,
                        ["align"] = Align, ["offset"] = offset, ["maxSlope"] = maxSlope, ["probe"] = probe,
                        ["probes"] = samples.Count / 7, ["minHeight"] = lowest, ["maxHeight"] = highest,
                        ["steepestDegrees"] = steepest, ["geometryHash"] = geometryHash,
                        ["sampleHash"] = HashSamples(samples)
                    };
                if (Motion != null) result["motion"] = Motion.Report;
                return result;
            }
        }
    }
}
#endif
