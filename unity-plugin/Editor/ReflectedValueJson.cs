// ReflectedValueJson — converts an arbitrary live CLR value into MiniJSON-safe
// data for reflect get_value / list_members and invoke_member results.
//
// A live-inspection profile of the shared JsonValue normalizer (Runtime), so
// run_command, player commands and reflection follow one set of rules: plain
// C# objects and structs are expanded into their instance fields (public AND
// private, base types and .NET library types included, so private state is
// actually visible), each object carries its "$type", and the result is
// bounded by depth, per-collection element count, string length and a total
// node budget, with reference-cycle detection and explicit cut markers.
// UnityEngine.Object values are rendered as ObjectRefResolver.Describe
// handles, so a result can be passed straight back as a `target` or argument.

#if UNITY_EDITOR

namespace UnityMCP
{
    internal sealed class ReflectedValueJson
    {
        public int MaxDepth = 3;
        public int MaxElements = 50;
        public int MaxStringLength = 2000;
        public int MaxNodes = 2000;
        /// <summary>Unity objects nested inside other values: a full Describe handle (true) or a compact {type,name,instanceId} (false).</summary>
        public bool DescribeNestedObjects = true;

        /// <summary>
        /// Set when a cap cut the output (depth, elements, string length, node
        /// budget): a deeper or indexed read would show more. Cycle,
        /// unsupported and read-error markers do not set it.
        /// </summary>
        public bool Truncated { get; private set; }

        public static object Render(object value, int maxDepth = 3) => new ReflectedValueJson { MaxDepth = maxDepth }.ToJson(value);

        public object ToJson(object value)
        {
            var describeNested = DescribeNestedObjects;
            var json = new JsonValue
            {
                MaxDepth = MaxDepth,
                MaxElements = MaxElements,
                MaxStringLength = MaxStringLength,
                MaxNodes = MaxNodes,
                MaxBytes = long.MaxValue,
                IncludeTypeNames = true,
                ExpandLibraryObjects = true,
                CutHint = "read a deeper or indexed path",
                DescribeObject = (uo, depth) => depth == 0 || describeNested
                    ? ObjectRefResolver.Describe(uo)
                    : new System.Collections.Generic.Dictionary<string, object> { { "type", uo.GetType().Name }, { "name", uo.name }, { "instanceId", ToolRegistry.GetObjectId(uo) } },
            };
            var result = json.ToJson(value);
            Truncated = json.CutCount > 0;
            return result;
        }

        /// <summary>`&lt;Health&gt;k__BackingField` / anonymous `&lt;Health&gt;i__Field` → `Health`; other compiler-generated names are skipped (null).</summary>
        internal static string DisplayFieldName(string name) => JsonValue.DisplayFieldName(name);

        internal static object FloatToJson(float f) => JsonValue.FloatToJson(f);
    }
}

#endif
