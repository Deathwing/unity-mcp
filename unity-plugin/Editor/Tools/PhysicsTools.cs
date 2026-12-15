// PhysicsTools — physics queries and settings inspection.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static partial class PhysicsTools
    {
        internal const string Vec3Schema = "{\"type\":[\"object\",\"array\"],\"description\":\"{x, y, z} or [x, y, z]\"}";

        [MCPTool("manage_physics", Description = "Inspect physics and author materials/joints. Query ray/overlap/sphere/box/capsule casts; create/set/assign physics materials; add/configure/get Hinge/Fixed/Spring/Character/Configurable joints; apply force/torque at runtime; simulate_validation clones selected physics components into an isolated runtime physics scene, checks minY and reports displacement without running cloned scripts. Simulation and forces require play mode; mutations support dryRun.", Tags = new[] { "physics" })]
        [MCPParam("target", Description = ReflectionTools.TargetHandle + " Preferred over name/instanceId.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "sphere_cast", "box_cast", "capsule_cast", "create_material", "set_material", "assign_material", "add_joint", "configure_joint", "get_joints", "apply_force", "simulate_validation", "raycast", "overlap_sphere", "overlap_box", "get_colliders", "get_rigidbody", "get_settings" }, Description = "Action to perform")]
        [MCPParam("origin", JsonSchema = Vec3Schema, Description = "Ray origin {x, y, z} or [x, y, z]")]
        [MCPParam("direction", JsonSchema = Vec3Schema, Description = "Ray direction {x, y, z} or [x, y, z]")]
        [MCPParam("center", JsonSchema = Vec3Schema, Description = "Sphere/box center {x, y, z} or [x, y, z]")]
        [MCPParam("radius", Type = "number", Description = "Sphere radius")]
        [MCPParam("halfExtents", JsonSchema = Vec3Schema, Description = "Box half extents {x, y, z} or [x, y, z]")]
        [MCPParam("maxDistance", Type = "number", Description = "Raycast max distance (default: 1000)")]
        [MCPParam("layerMask", Type = "number", Description = "Layer mask (default: -1 = all)")]
        [MCPParam("properties",Type="object",Description="Joint or physics material properties.")]
        [MCPParam("jointType",EnumValues=new[]{"FixedJoint","HingeJoint","SpringJoint","CharacterJoint","ConfigurableJoint"})]
        [MCPParam("jointIndex",Type="number")]
        [MCPParam("connectedBody",JsonSchema=ReflectionTools.TargetSchema)]
        [MCPParam("path",Description="create_material: new .physicMaterial path.")]
        [MCPParam("assetPath",Description="set_material/assign_material: physics material.")]
        [MCPParam("force",JsonSchema=Vec3Schema)]
        [MCPParam("position",JsonSchema=Vec3Schema)]
        [MCPParam("torque",Type="boolean")]
        [MCPParam("forceMode",EnumValues=new[]{"Force","Impulse","VelocityChange","Acceleration"})]
        [MCPParam("point2",JsonSchema=Vec3Schema,Description="capsule_cast: second endpoint; origin is first.")]
        [MCPParam("rotation",JsonSchema=Vec3Schema,Description="box_cast: Euler rotation.")]
        [MCPParam("triggerInteraction",EnumValues=new[]{"UseGlobal","Ignore","Collide"})]
        [MCPParam("targets",Type="array",ItemType="string",Description="simulate_validation: selected roots; clones physics components into an isolated physics scene.")]
        [MCPParam("steps",Type="number")]
        [MCPParam("deltaTime",Type="number")]
        [MCPParam("minY",Type="number",Description="Optional minimum acceptable body height after simulation.")]
        [MCPParam("dryRun",Type="boolean")]
        [MCPParam("name", Description = "GameObject name or path")]
        [MCPParam("instanceId", Type = "string", Description = "Instance ID of the GameObject")]
        internal static object ManagePhysics(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            if(AdvancedPhysicsActions.Contains(action)) return AdvancedPhysics(args);

            switch (action)
            {
                case "raycast":
                    {
                        if (!args.ContainsKey("origin") || !args.ContainsKey("direction"))
                            return new Dictionary<string, object> { { "error", "origin and direction are required" } };

                        if (!TryVec(args, "origin", out var origin, out var vecError) || !TryVec(args, "direction", out var direction, out vecError)) return vecError;
                        if (direction.sqrMagnitude < 1e-12f) return ToolError.InvalidArgs("direction must not be zero.");
                        var maxDist = ToolRegistry.GetFloat(args, "maxDistance", 1000f);
                        var layerMask = ToolRegistry.GetInt(args, "layerMask", -1);

                        var hits = Physics.RaycastAll(origin, direction.normalized, maxDist, layerMask);
                        var results = hits
                            .OrderBy(h => h.distance)
                            .Take(20)
                            .Select(h => new Dictionary<string, object>
                            {
                            { "gameObject", h.collider.gameObject.name },
                            { "path", ToolRegistry.GetGameObjectPath(h.collider.gameObject) },
                            { "point", Vec3ToDict(h.point) },
                            { "normal", Vec3ToDict(h.normal) },
                            { "distance", h.distance },
                            { "colliderType", h.collider.GetType().Name }
                            })
                            .ToList();

                        return new Dictionary<string, object> { { "hits", results }, { "count", results.Count } };
                    }

                case "overlap_sphere":
                    {
                        if (!args.ContainsKey("center"))
                            return new Dictionary<string, object> { { "error", "center is required" } };

                        if (!TryVec(args, "center", out var center, out var vecError)) return vecError;
                        var radius = ToolRegistry.GetFloat(args, "radius", 5f);
                        var layerMask = ToolRegistry.GetInt(args, "layerMask", -1);

                        var colliders = Physics.OverlapSphere(center, radius, layerMask);
                        var results = colliders.Take(50).Select(c => new Dictionary<string, object>
                    {
                        { "gameObject", c.gameObject.name },
                        { "path", ToolRegistry.GetGameObjectPath(c.gameObject) },
                        { "colliderType", c.GetType().Name },
                        { "isTrigger", c.isTrigger }
                    }).ToList();

                        return new Dictionary<string, object> { { "colliders", results }, { "count", results.Count } };
                    }

                case "overlap_box":
                    {
                        if (!args.ContainsKey("center") || !args.ContainsKey("halfExtents"))
                            return new Dictionary<string, object> { { "error", "center and halfExtents are required" } };

                        if (!TryVec(args, "center", out var center, out var vecError) || !TryVec(args, "halfExtents", out var halfExtents, out vecError)) return vecError;
                        var layerMask = ToolRegistry.GetInt(args, "layerMask", -1);

                        var colliders = Physics.OverlapBox(center, halfExtents, Quaternion.identity, layerMask);
                        var results = colliders.Take(50).Select(c => new Dictionary<string, object>
                    {
                        { "gameObject", c.gameObject.name },
                        { "path", ToolRegistry.GetGameObjectPath(c.gameObject) },
                        { "colliderType", c.GetType().Name },
                        { "isTrigger", c.isTrigger }
                    }).ToList();

                        return new Dictionary<string, object> { { "colliders", results }, { "count", results.Count } };
                    }

                case "get_colliders":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var colliders = go.GetComponentsInChildren<Collider>().Select(c =>
                        {
                            var info = new Dictionary<string, object>
                            {
                            { "type", c.GetType().Name },
                            { "gameObject", c.gameObject.name },
                            { "enabled", c.enabled },
                            { "isTrigger", c.isTrigger },
                            { "bounds", Vec3ToDict(c.bounds.size) }
                            };

                            if (c is BoxCollider box)
                            {
                                info["center"] = Vec3ToDict(box.center);
                                info["size"] = Vec3ToDict(box.size);
                            }
                            else if (c is SphereCollider sphere)
                            {
                                info["center"] = Vec3ToDict(sphere.center);
                                info["radius"] = sphere.radius;
                            }
                            else if (c is CapsuleCollider capsule)
                            {
                                info["center"] = Vec3ToDict(capsule.center);
                                info["radius"] = capsule.radius;
                                info["height"] = capsule.height;
                                info["direction"] = capsule.direction;
                            }
                            else if (c is MeshCollider mesh)
                            {
                                info["convex"] = mesh.convex;
                                info["sharedMesh"] = mesh.sharedMesh?.name;
                            }

                            return info;
                        }).ToList();

                        return new Dictionary<string, object> { { "colliders", colliders }, { "count", colliders.Count } };
                    }

                case "get_rigidbody":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var rb = go.GetComponent<Rigidbody>();
                        if (rb == null)
                            return new Dictionary<string, object> { { "error", "No Rigidbody found" } };

                        return new Dictionary<string, object>
                    {
                        { "gameObject", go.name },
                        { "mass", rb.mass },
#if UNITY_6000_0_OR_NEWER
                        { "linearDamping", rb.linearDamping },
                        { "angularDamping", rb.angularDamping },
#else
                        // Pre-Unity 6 names for the same properties (drag → linearDamping).
                        { "linearDamping", rb.drag },
                        { "angularDamping", rb.angularDrag },
#endif
                        { "useGravity", rb.useGravity },
                        { "isKinematic", rb.isKinematic },
                        { "interpolation", rb.interpolation.ToString() },
                        { "collisionDetectionMode", rb.collisionDetectionMode.ToString() },
                        { "constraints", rb.constraints.ToString() },
                        { "position", Vec3ToDict(rb.position) },
#if UNITY_6000_0_OR_NEWER
                        { "velocity", Application.isPlaying ? (object)Vec3ToDict(rb.linearVelocity) : "N/A (edit mode)" },
#else
                        { "velocity", Application.isPlaying ? (object)Vec3ToDict(rb.velocity) : "N/A (edit mode)" },
#endif
                        { "angularVelocity", Application.isPlaying ? (object)Vec3ToDict(rb.angularVelocity) : "N/A (edit mode)" }
                    };
                    }

                case "get_settings":
                    {
                        return new Dictionary<string, object>
                    {
                        { "gravity", Vec3ToDict(Physics.gravity) },
                        { "defaultSolverIterations", Physics.defaultSolverIterations },
                        { "defaultSolverVelocityIterations", Physics.defaultSolverVelocityIterations },
                        { "bounceThreshold", Physics.bounceThreshold },
                        { "sleepThreshold", Physics.sleepThreshold },
                        { "defaultContactOffset", Physics.defaultContactOffset },
                        { "defaultMaxAngularSpeed", Physics.defaultMaxAngularSpeed },
                        { "autoSimulation", Physics.simulationMode.ToString() }
                    };
                    }

                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }

        private static Dictionary<string, object> Vec3ToDict(Vector3 v)
        {
            return new Dictionary<string, object> { { "x", v.x }, { "y", v.y }, { "z", v.z } };
        }

/// <summary>A vector argument as {x,y,z} (missing components 0) or [x,y,z] — the shared SerializedEdit parser.</summary>
        private static bool TryVec(Dictionary<string, object> args, string key, out Vector3 value, out Dictionary<string, object> error)
        {
            error = null;
            if (!SerializedEdit.TryVector3(args[key], Vector3.zero, out value, out var why))
            {
                error = ToolError.InvalidArgs($"{key}: {why}");
                return false;
            }
            return true;
        }
    }
}

#endif
