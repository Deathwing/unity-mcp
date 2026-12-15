#if UNITY_EDITOR
using System;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class TraceWriteTools
    {
        private static TraceWriteSession current;

        [MCPTool("trace_writes", Description = "Trace field assignments with before/after, frame, writer stack and source line.",
            Details = "sites inspects compiled instructions on a writer type. start records TraceWrite.Set field assignments and SetProperty setter calls in Edit or Play mode; includeUndo also observes serialized Editor Undo modifications. Undo notifications and static sites cannot identify an executing writer. Sessions stop at capacity, timeout or Play transitions. Assembly reload discards all state. Read then clear a trace before starting another.",
            Tags = new[] { "observability", "testing" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "sites", "start", "status", "read", "stop", "clear" }, Description = "sites lists potential writer instructions; start observes future assignments.")]
        [MCPParam("member", Description = "start/sites: exact probe label, serialized property path or managed field name.")]
        [MCPParam("ownerType", Description = "sites: field owner type. start: optional owner type filter; accepts derived instances.")]
        [MCPParam("writerType", Description = "sites: inspect this type and nested types for instructions touching the field. Defaults to ownerType.")]
        [MCPParam("target", Type = "object", Description = "start: optional Unity object handle, e.g. {instanceId:123}. A GameObject with ownerType can select a unique component.")]
        [MCPParam("includeUndo", Type = "boolean", Description = "start: also capture matching Editor Undo property modifications. Default false.")]
        [MCPParam("capacity", Type = "number", Description = "start: stop after 1–512 events (default 100).")]
        [MCPParam("durationSeconds", Type = "number", Description = "start: elapsed time limit 1–120 (default 60).")]
        [MCPParam("stackDepth", Type = "number", Description = "start: writer frames per probe, 0–16 (default 8).")]
        [MCPParam("traceId", Description = "Required for read, stop and clear. status returns the current ID.")]
        [MCPParam("offset", Type = "number", Description = "read: zero-based event offset.")]
        [MCPParam("limit", Type = "number", Description = "read: 1–32 events (default 10).")]
        internal static object Trace(Map args)
        {
            string action = ToolRegistry.GetString(args, "action");
            if (action == "sites" || action == "start")
            {
                var member = ToolRegistry.GetString(args, "member");
                if (string.IsNullOrWhiteSpace(member) || member.Length > 256)
                    return ToolError.InvalidArgs("Specify a member between 1 and 256 characters.");
                var ownerName = ToolRegistry.GetString(args, "ownerType");
                Type owner = null;
                if (action == "sites" || args.ContainsKey("ownerType"))
                {
                    if (!TryType(ownerName, out owner, out var error)) return error;
                }
                if (action == "sites")
                {
                    var writer = owner;
                    if (args.ContainsKey("writerType") && !TryType(ToolRegistry.GetString(args, "writerType"), out writer, out var error))
                        return error;
                    return TraceWriteSites.Inspect(owner, member, writer);
                }
                if (current != null) return ToolError.InvalidArgs("A trace is retained. Read or clear its traceId first.");
                Object target = null;
                if (args.ContainsKey("target"))
                {
                    if (!ObjectRefResolver.TryResolve(args, out target, out var targetError)) return targetError;
                    if (target is GameObject go && owner != null && typeof(Component).IsAssignableFrom(owner))
                    {
                        var components = go.GetComponents(owner);
                        if (components.Length != 1) return ToolError.InvalidArgs("The target must have one matching component. Specify the component handle directly.");
                        target = components[0];
                    }
                    if (owner != null && !owner.IsInstanceOfType(target))
                        return ToolError.InvalidArgs("The target does not have the requested owner type.");
                }
                if (!TryInteger(args, "durationSeconds", 60, 1, 120, out int duration) ||
                    !TryInteger(args, "capacity", 100, 1, 512, out int capacity) ||
                    !TryInteger(args, "stackDepth", 8, 0, 16, out int depth))
                    return ToolError.InvalidArgs("Use integer durationSeconds 1–120, capacity 1–512 and stackDepth 0–16.");
                if (args.TryGetValue("includeUndo", out var undo) && !(undo is bool))
                    return ToolError.InvalidArgs("includeUndo must be a boolean.");
                current = new TraceWriteSession(member, owner, target, capacity, depth, duration, undo is bool include && include);
                current.Attach();
                return current.Result();
            }
            if (action == "status" && !args.ContainsKey("traceId")) return current?.Result() ?? new Map { ["state"] = "idle" };
            if (action != "status" && action != "read" && action != "stop" && action != "clear")
                return ToolError.InvalidArgs("Unknown trace_writes action.");
            if (current == null || current.Id != ToolRegistry.GetString(args, "traceId"))
                return ToolError.InvalidArgs("No matching traceId. Check status. Domain reload discards traces.");
            switch (action)
            {
                case "read":
                    if (!TryInteger(args, "offset", 0, 0, int.MaxValue, out int offset) || !TryInteger(args, "limit", 10, 1, 32, out int limit))
                        return ToolError.InvalidArgs("Use a nonnegative integer offset and an integer limit of 1–32.");
                    return current.Result(offset, limit);
                case "clear":
                    current.Finish("cleared");
                    current = null;
                    return new Map { ["state"] = "idle" };
                case "stop": current.Finish("stopped"); break;
            }
            return current.Result();
        }

        private static bool TryType(string name, out Type type, out Map error)
        {
            type = string.IsNullOrWhiteSpace(name) || name.Length > 512 ? null : ReflectionTools.ResolveType(name, out _);
            error = type == null ? ToolError.InvalidArgs("Supply an unambiguous loaded type name. Received '" + name + "'.") : null;
            return type != null;
        }

        private static bool TryInteger(Map args, string key, int fallback, int min, int max, out int value)
        {
            value = fallback;
            if (!args.TryGetValue(key, out var raw)) return true;
            if (!(raw is int || raw is long || raw is double)) return false;
            double number = Convert.ToDouble(raw);
            if (double.IsNaN(number) || number < min || number > max || number != Math.Truncate(number)) return false;
            value = (int)number;
            return true;
        }
    }
}
#endif
