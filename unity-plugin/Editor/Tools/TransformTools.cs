// TransformTools — transform convenience operations.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class TransformTools
    {
        [MCPTool("manage_transform", Description = "Get or set Transform properties (position, rotation, scale, parent) with convenience operations like look_at and reset", Tags = new[] { "gameobjects" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "get", "set", "look_at", "reset", "world_to_local", "local_to_world" }, Description = "Action to perform")]
        [MCPParam("target", Description = ReflectionTools.TargetHandle + " Preferred over name/instanceId.")]
        [MCPParam("name", Description = "GameObject name or path")]
        [MCPParam("instanceId", Type = "string", Description = "Instance ID of the GameObject")]
        [MCPParam("space", EnumValues = new[] { "world", "local" }, Description = "Coordinate space (default: world)")]
        [MCPParam("position", JsonSchema = PhysicsTools.Vec3Schema, Description = "Position {x, y, z} (partial keeps the rest) or [x, y, z]")]
        [MCPParam("rotation", JsonSchema = PhysicsTools.Vec3Schema, Description = "Euler rotation {x, y, z} (partial keeps the rest) or [x, y, z]")]
        [MCPParam("scale", JsonSchema = PhysicsTools.Vec3Schema, Description = "Local scale {x, y, z} (partial keeps the rest) or [x, y, z]")]
        [MCPParam("targetName", Description = "Target GameObject name for look_at")]
        [MCPParam("point", JsonSchema = PhysicsTools.Vec3Schema, Description = "Point {x, y, z} or [x, y, z] for look_at, world_to_local, or local_to_world")]
        internal static object ManageTransform(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            var go = ToolRegistry.FindGameObject(args);
            if (go == null) return ObjectRefResolver.NotFound(args);

            var t = go.transform;

            using (action == "set" || action == "look_at" || action == "reset" ? new AuthoringUndoScope("MCP transform " + action) : null)
            switch (action)
            {
                case "get":
                    {
                        var space = ToolRegistry.GetString(args, "space", "world");
                        return new Dictionary<string, object>
                    {
                        { "gameObject", go.name },
                        { "space", space },
                        { "position", Vec3ToDict(space == "local" ? t.localPosition : t.position) },
                        { "rotation", Vec3ToDict(space == "local" ? t.localEulerAngles : t.eulerAngles) },
                        { "localScale", Vec3ToDict(t.localScale) },
                        { "lossyScale", Vec3ToDict(t.lossyScale) },
                        { "parent", t.parent != null ? ToolRegistry.GetGameObjectPath(t.parent.gameObject) : null },
                        { "childCount", t.childCount }
                    };
                    }

                case "set":
                    {
                        var space = ToolRegistry.GetString(args, "space", "world");
                        // Parse everything first (objects or arrays), then change the transform.
                        Vector3? pos = null, rot = null, scale = null;
                        if (args.ContainsKey("position"))
                        {
                            if (!TryVec(args, "position", space == "local" ? t.localPosition : t.position, out var v, out var e)) return e;
                            pos = v;
                        }
                        if (args.ContainsKey("rotation"))
                        {
                            if (!TryVec(args, "rotation", space == "local" ? t.localEulerAngles : t.eulerAngles, out var v, out var e)) return e;
                            rot = v;
                        }
                        if (args.ContainsKey("scale"))
                        {
                            if (!TryVec(args, "scale", t.localScale, out var v, out var e)) return e;
                            scale = v;
                        }

                        Undo.RecordObject(t, "MCP Set Transform");
                        if (pos.HasValue)
                        {
                            if (space == "local") t.localPosition = pos.Value;
                            else t.position = pos.Value;
                        }
                        if (rot.HasValue)
                        {
                            if (space == "local") t.localEulerAngles = rot.Value;
                            else t.eulerAngles = rot.Value;
                        }
                        if (scale.HasValue) t.localScale = scale.Value;

                        return new Dictionary<string, object>
                    {
                        { "gameObject", go.name },
                        { "position", Vec3ToDict(t.position) },
                        { "rotation", Vec3ToDict(t.eulerAngles) },
                        { "localScale", Vec3ToDict(t.localScale) },
                        { "object", ObjectRefResolver.Describe(go) }
                    };
                    }

                case "look_at":
                    {
                        Undo.RecordObject(t, "MCP Look At");
                        if (args.ContainsKey("targetName"))
                        {
                            var target = GameObject.Find(ToolRegistry.GetString(args, "targetName"));
                            if (target == null) return new Dictionary<string, object> { { "error", "Target not found" } };
                            t.LookAt(target.transform);
                        }
                        else if (args.ContainsKey("point"))
                        {
                            if (!TryVec(args, "point", Vector3.zero, out var pt, out var e)) return e;
                            t.LookAt(pt);
                        }
                        else
                        {
                            return new Dictionary<string, object> { { "error", "targetName or point is required" } };
                        }

                        return new Dictionary<string, object>
                    {
                        { "gameObject", go.name },
                        { "rotation", Vec3ToDict(t.eulerAngles) }
                    };
                    }

                case "reset":
                    {
                        Undo.RecordObject(t, "MCP Reset Transform");
                        t.localPosition = Vector3.zero;
                        t.localRotation = Quaternion.identity;
                        t.localScale = Vector3.one;
                        return new Dictionary<string, object> { { "gameObject", go.name }, { "reset", true }, { "object", ObjectRefResolver.Describe(go) } };
                    }

                case "world_to_local":
                    {
                        if (!args.ContainsKey("point"))
                            return new Dictionary<string, object> { { "error", "point is required" } };
                        if (!TryVec(args, "point", Vector3.zero, out var world, out var e)) return e;
                        var local = t.InverseTransformPoint(world);
                        return new Dictionary<string, object> { { "local", Vec3ToDict(local) } };
                    }

                case "local_to_world":
                    {
                        if (!args.ContainsKey("point"))
                            return new Dictionary<string, object> { { "error", "point is required" } };
                        if (!TryVec(args, "point", Vector3.zero, out var local, out var e)) return e;
                        var world = t.TransformPoint(local);
                        return new Dictionary<string, object> { { "world", Vec3ToDict(world) } };
                    }

                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }

        private static Dictionary<string, object> Vec3ToDict(Vector3 v)
        {
            return new Dictionary<string, object> { { "x", v.x }, { "y", v.y }, { "z", v.z } };
        }

/// <summary>{x,y,z} (partial keeps <paramref name="current"/>) or [x,y,z] via the shared SerializedEdit parser; INVALID_ARGS otherwise.</summary>
        private static bool TryVec(Dictionary<string, object> args, string key, Vector3 current, out Vector3 value, out Dictionary<string, object> error)
        {
            error = null;
            if (!SerializedEdit.TryVector3(args[key], current, out value, out var why))
            {
                error = ToolError.InvalidArgs($"{key}: {why}");
                return false;
            }
            return true;
        }
    }
}

#endif
