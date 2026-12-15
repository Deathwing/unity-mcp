// ObjectDataTools — get_object_data: generic SerializedObject → JSON dump for
// any Unity object (scene object, component, or asset), with propertyPath
// drill-down for truncated values. Modeled after Unity AI Assistant's
// Unity.GetObjectData.

#if UNITY_EDITOR

using System.Collections.Generic;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class ObjectDataTools
    {
        private const int MaxDepth = 6;
        private const int MaxArrayElements = 20;

        [MCPTool("get_object_data", Description = "Dump the serialized (inspector-visible) data of any Unity object as JSON — GameObjects, Components, or assets. Reference the object by instanceId (from other tools) or by assetPath. Arrays are truncated to 20 elements and nesting to depth 6; drill into truncated data by passing propertyPath (e.g. 'm_Materials.Array.data[3]'). Use the exact propertyPath values returned by this tool — never guess.", ReadOnly = true, Tags = new[] { "gameobjects" })]
        [MCPParam("target", Description = ReflectionTools.TargetHandle + " Preferred over name/instanceId.")]
        [MCPParam("instanceId", Description = "Instance ID of the object (string or number, from other tool responses)")]
        [MCPParam("assetPath", Description = "Asset path relative to project root (e.g. 'Assets/Materials/Wood.mat')")]
        [MCPParam("componentType", Description = "When targeting a GameObject: dump this component instead (e.g. 'Camera', 'MyScript')")]
        [MCPParam("propertyPath", Description = "Serialized property path to drill into (returns only that subtree)")]
        internal static object GetObjectData(Dictionary<string, object> args)
        {
            if (!ObjectRefResolver.TryResolve(args, out var target, out var notFound))
                return notFound;

            // Optionally re-target a component on a GameObject.
            var componentType = ToolRegistry.GetString(args, "componentType");
            if (!string.IsNullOrEmpty(componentType) && target is GameObject go)
            {
                var type = ToolRegistry.FindType(componentType);
                Component comp = type != null ? go.GetComponent(type) : go.GetComponent(componentType);
                if (comp == null)
                    return new Dictionary<string, object> { { "error", $"Component '{componentType}' not found on '{go.name}'" } };
                target = comp;
            }

            var so = new SerializedObject(target);
            var requestedPath = ToolRegistry.GetString(args, "propertyPath");

            var result = new Dictionary<string, object>
            {
                { "name", target.name },
                { "type", target.GetType().FullName },
                { "instanceId", ToolRegistry.GetObjectId(target) },
                { "object", ObjectRefResolver.Describe(target) }
            };

            if (!string.IsNullOrEmpty(requestedPath))
            {
                var prop = so.FindProperty(requestedPath);
                if (prop == null)
                    return new Dictionary<string, object> { { "error", $"Property path not found: {requestedPath}. Use exact paths returned by get_object_data." } };
                result["propertyPath"] = requestedPath;
                result["value"] = SerializeProperty(prop, 0);
                return result;
            }

            var data = new Dictionary<string, object>();
            var iterator = so.GetIterator();
            if (iterator.NextVisible(true))
            {
                do
                {
                    data[iterator.propertyPath] = SerializeProperty(iterator.Copy(), 0);
                }
                while (iterator.NextVisible(false));
            }
            result["properties"] = data;
            return result;
        }

        /// <summary>
        /// SerializedProperty → JSON-ready value with depth/array caps (shared
        /// with manage_project_settings get/set).
        /// </summary>
        internal static object SerializeProperty(SerializedProperty prop, int depth)
        {
            if (depth >= MaxDepth)
                return new Dictionary<string, object> { { "…", "max depth — drill in via propertyPath" }, { "propertyPath", prop.propertyPath } };

            switch (prop.propertyType)
            {
                case SerializedPropertyType.Generic:
                    if (prop.isArray)
                    {
                        var arr = new List<object>();
                        var size = prop.arraySize;
                        for (int i = 0; i < size && i < MaxArrayElements; i++)
                            arr.Add(SerializeProperty(prop.GetArrayElementAtIndex(i), depth + 1));
                        if (size > MaxArrayElements)
                            arr.Add($"… {size - MaxArrayElements} more elements — drill in via propertyPath '{prop.propertyPath}.Array.data[N]'");
                        return arr;
                    }
                    if (prop.hasVisibleChildren)
                    {
                        var dict = new Dictionary<string, object>();
                        var child = prop.Copy();
                        var end = prop.GetEndProperty();
                        if (child.NextVisible(true))
                        {
                            do
                            {
                                if (SerializedProperty.EqualContents(child, end)) break;
                                dict[child.name] = SerializeProperty(child.Copy(), depth + 1);
                            }
                            while (child.NextVisible(false));
                        }
                        return dict;
                    }
                    return prop.propertyType.ToString();
                default:
                    return ToolRegistry.SerializedPropertyToValue(prop);
            }
        }
    }
}

#endif
