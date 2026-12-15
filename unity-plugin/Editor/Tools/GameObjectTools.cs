// GameObjectTools — manage_gameobject tool implementation.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityMCP
{
    internal static class GameObjectTools
    {
        private static readonly HashSet<string> MutatingActions = new HashSet<string>(StringComparer.Ordinal)
        {
            "set_properties", "create", "destroy", "add_component", "remove_component", "set_parent", "set_active"
        };

        [MCPTool("manage_gameobject", Description = "Create, destroy, find, inspect, or modify GameObjects and their Components. Every mutation is one Ctrl+Z step; destroy supports dryRun:true. set_properties is all-or-nothing and returns before/after values.", Tags = new[] { "gameobjects" })]
        [MCPParam("dryRun", Type = "boolean", Description = "For destroy: report what would be destroyed (name, path, child count) without destroying it.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "find", "get_components", "get_properties", "set_properties", "create", "destroy", "add_component", "remove_component", "set_parent", "set_active" }, Description = "Action to perform")]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = ReflectionTools.TargetHandle + " Preferred over name/instanceId.")]
        [MCPParam("name", Description = "GameObject name or path")]
        [MCPParam("instanceId", Type = "string", Description = "Instance ID of the GameObject")]
        [MCPParam("query", Description = "Search query for find action")]
        [MCPParam("componentType", Description = "Component type name (e.g. 'Transform', 'MeshRenderer')")]
        [MCPParam("properties", Type = "object", Description = "For set_properties: {propertyPath or field name: value} — e.g. {\"mass\": 2} (→ m_Mass), {\"m_LocalPosition\": {\"x\":1}}, {\"items[2]\": 5}. Vectors/colors as {x,y,z}/[..]/\"#RRGGBB\", enums by name, object references by handle (asset path, guid, globalId, '/hierarchy/path', instanceId). All-or-nothing: an unknown path (did-you-mean) or bad value changes nothing.")]
        [MCPParam("parentName", Description = "Parent GameObject name/path")]
        [MCPParam("primitiveType", Description = "Primitive type for create (Cube, Sphere, Capsule, Cylinder, Plane, Quad)")]
        [MCPParam("active", Type = "boolean", Description = "Active state for set_active")]
        internal static object ManageGameObject(Dictionary<string, object> args)
        {
            if (ToolRegistry.RequireObjectArgs(args, "properties") is Dictionary<string, object> notAnObject) return notAnObject;
            var action = ToolRegistry.GetString(args, "action");

            // One undo step per tool call, whatever the action registers inside.
            using (MutatingActions.Contains(action) ? new AuthoringUndoScope("MCP " + action) : null)
                return Dispatch(action, args);
        }

        private static string SafeGlobalId(UnityEngine.Object o)
        {
            try { return GlobalObjectId.GetGlobalObjectIdSlow(o).ToString(); } catch { return null; }
        }

        private static object Dispatch(string action, Dictionary<string, object> args)
        {
            switch (action)
            {
                case "find":
                {
                    var query = ToolRegistry.GetString(args, "query");
                    if (string.IsNullOrEmpty(query))
                        return new Dictionary<string, object> { { "error", "query is required" } };

                    var all = Resources.FindObjectsOfTypeAll<GameObject>();
                    var results = all
                        .Where(go => go.scene.isLoaded && go.name.Contains(query, StringComparison.OrdinalIgnoreCase))
                        .Take(50)
                        .Select(go => new Dictionary<string, object>
                        {
                            { "name", go.name },
                            { "instanceId", ToolRegistry.GetObjectId(go) },
                            { "path", ToolRegistry.GetGameObjectPath(go) },
                            { "hierarchyPath", ObjectRefResolver.HierarchyPath(go) },
                            { "globalId", SafeGlobalId(go) },
                            { "active", go.activeSelf }
                        })
                        .ToList();

                    return new Dictionary<string, object> { { "results", results }, { "count", results.Count } };
                }

                case "get_components":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);

                    var components = go.GetComponents<Component>()
                        .Where(c => c != null)
                        .Select(c => new Dictionary<string, object>
                        {
                            { "type", c.GetType().FullName },
                            { "enabled", c is Behaviour b ? (object)b.enabled : true }
                        })
                        .ToList();

                    return new Dictionary<string, object> { { "gameObject", go.name }, { "components", components } };
                }

                case "get_properties":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);

                    var compType = ToolRegistry.GetString(args, "componentType", "Transform");
                    var comp = SerializedEdit.FindComponent(go, compType, 0, out var compError);
                    if (comp == null) return compError;

                    var serialized = new SerializedObject(comp);
                    var props = new Dictionary<string, object>();
                    var iter = serialized.GetIterator();
                    iter.NextVisible(true);
                    do
                    {
                        props[iter.name] = ToolRegistry.SerializedPropertyToValue(iter);
                    } while (iter.NextVisible(false));

                    return new Dictionary<string, object>
                    {
                        { "gameObject", go.name },
                        { "component", compType },
                        { "properties", props }
                    };
                }

                case "set_properties":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);

                    var compType = ToolRegistry.GetString(args, "componentType", "Transform");
                    var comp = SerializedEdit.FindComponent(go, compType, 0, out var compError);
                    if (comp == null) return compError;

                    var properties = args.ContainsKey("properties") ? args["properties"] as Dictionary<string, object> : null;
                    if (properties == null || properties.Count == 0)
                        return ToolError.InvalidArgs("properties is required (an object of propertyPath/field name → value).");

                    // All-or-nothing: every key must resolve and coerce before anything is applied.
                    var serialized = new SerializedObject(comp);
                    var changes = new List<object>();
                    var problems = new List<object>();
                    if (!SerializedEdit.TryApply(serialized, properties, changes, problems))
                        return ToolError.Make(ToolErrorCodes.InvalidArgs,
                            $"set_properties on {comp.GetType().Name} '{go.name}': nothing was changed — " + SerializedEdit.Summarize(problems),
                            "Fix the listed propertyProblems (exact paths: get_object_data) and retry.", false,
                            new Dictionary<string, object> { { "propertyProblems", problems } });

                    serialized.ApplyModifiedProperties();
                    var changed = changes.OfType<Dictionary<string, object>>().Select(c => c["property"]).ToList();
                    return new Dictionary<string, object> { { "changed", changed }, { "changes", changes }, { "object", ObjectRefResolver.Describe(comp) } };
                }

                case "create":
                {
                    var name = ToolRegistry.GetString(args, "name", "New GameObject");
                    var primitiveType = ToolRegistry.GetString(args, "primitiveType");

                    GameObject go;
                    if (!string.IsNullOrEmpty(primitiveType) && Enum.TryParse<PrimitiveType>(primitiveType, true, out var pt))
                    {
                        go = GameObject.CreatePrimitive(pt);
                        go.name = name;
                    }
                    else
                    {
                        go = new GameObject(name);
                    }

                    Undo.RegisterCreatedObjectUndo(go, "MCP Create GameObject");

                    var parentName = ToolRegistry.GetString(args, "parentName");
                    if (!string.IsNullOrEmpty(parentName))
                    {
                        var parent = GameObject.Find(parentName);
                        if (parent != null)
                            go.transform.SetParent(parent.transform, false);
                    }

                    return new Dictionary<string, object>
                    {
                        { "created", go.name },
                        { "instanceId", ToolRegistry.GetObjectId(go) },
                        { "path", ToolRegistry.GetGameObjectPath(go) },
                        { "object", ObjectRefResolver.Describe(go) }
                    };
                }

                case "destroy":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);
                    var goName = go.name;
                    var goPath = ToolRegistry.GetGameObjectPath(go);
                    var gate = MutationGate.Check(args, action, $"destroy '{goPath}' and its {go.transform.childCount} child(ren) (undoable via Ctrl+Z)", requiresConfirm: false,
                        preview: () => new Dictionary<string, object> { { "name", goName }, { "path", goPath }, { "childCount", go.transform.childCount } });
                    if (gate != null) return gate;
                    Undo.DestroyObjectImmediate(go);
                    return new Dictionary<string, object> { { "destroyed", true }, { "name", goName }, { "path", goPath } };
                }

                case "add_component":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);

                    var compType = ToolRegistry.GetString(args, "componentType");
                    if (string.IsNullOrEmpty(compType))
                        return new Dictionary<string, object> { { "error", "componentType is required" } };

                    var type = SerializedEdit.ResolveType(compType, typeof(Component), out var typeError);
                    if (type == null) return typeError;

                    var comp = Undo.AddComponent(go, type);
                    return new Dictionary<string, object>
                    {
                        { "added", comp.GetType().Name },
                        { "gameObject", go.name },
                        { "object", ObjectRefResolver.Describe(comp) }
                    };
                }

                case "remove_component":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);

                    var compType = ToolRegistry.GetString(args, "componentType");
                    var comp = SerializedEdit.FindComponent(go, compType, 0, out var compError);
                    if (comp == null) return compError;
                    if (comp is Transform)
                        return ToolError.InvalidArgs("A Transform cannot be removed; destroy the GameObject instead.");
                    var dependents = SerializedEdit.DependentsOf(go, comp);
                    if (dependents.Count > 0)
                        return ToolError.InvalidArgs($"Cannot remove {comp.GetType().Name}: required by {string.Join(", ", dependents)} ([RequireComponent]).",
                            suggestion: "Remove the dependent component(s) first.");

                    Undo.DestroyObjectImmediate(comp);
                    return new Dictionary<string, object> { { "removed", compType } };
                }

                case "set_parent":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);

                    var parentName = ToolRegistry.GetString(args, "parentName");
                    if (string.IsNullOrEmpty(parentName))
                    {
                        Undo.SetTransformParent(go.transform, null, "MCP Set Parent");
                    }
                    else
                    {
                        var parent = GameObject.Find(parentName);
                        if (parent == null) return new Dictionary<string, object> { { "error", $"Parent '{parentName}' not found" } };
                        Undo.SetTransformParent(go.transform, parent.transform, "MCP Set Parent");
                    }

                    return new Dictionary<string, object> { { "parent", parentName ?? "root" }, { "object", ObjectRefResolver.Describe(go) } };
                }

                case "set_active":
                {
                    var go = ToolRegistry.FindGameObject(args);
                    if (go == null) return ObjectRefResolver.NotFound(args);

                    var active = ToolRegistry.GetBool(args, "active", true);
                    Undo.RecordObject(go, "MCP Set Active");
                    go.SetActive(active);
                    return new Dictionary<string, object> { { "active", active }, { "object", ObjectRefResolver.Describe(go) } };
                }

                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }
    }
}

#endif
