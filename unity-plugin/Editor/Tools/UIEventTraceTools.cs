#if UNITY_EDITOR
using UnityEditor;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal static class UIEventTraceTools
    {
        static UIEventTraceTools()
        {
            EditorApplication.update += UIEventTrace.Tick;
            AssemblyReloadEvents.beforeAssemblyReload += UIEventTrace.Reset;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
                    UIEventTrace.Reset();
            };
        }

        [MCPTool("trace_ui_events", Description = "Observe actual UI event delivery and instrumented callback execution in Play Mode. Start, interact separately, then read with the returned session.",
            Details = "One temporary observer. uGUI Button.onClick or UI Toolkit pointer, click and navigation submit phases plus Button.clicked. Only UIEventTrace wrappers prove individual callback execution. For registrations use trace_control or trace_uitk before starting. stop detaches and retains rows, clear detaches and erases them. Expires automatically. No inputs sent. See docs/event-tracing.md.",
            Tags = new[] { "ui/ugui", "ui/uitk", "observability" }, StrictParameters = true)]
        [MCPParam("action", Required = true, EnumValues = new[] { "start", "read", "stop", "clear" })]
        [MCPParam("system", EnumValues = new[] { "ugui", "uitk" }, Description = "Required on start.")]
        [MCPParam("target", Description = "On start, exact active Button or UIDocument GameObject path, e.g. /Canvas/Continue.")]
        [MCPParam("name", Description = "On uitk start, unique case-sensitive element name within the document.")]
        [MCPParam("seconds", Type = "integer", Description = "Observation time on start, 1–120 unscaled seconds. Default 30.")]
        [MCPParam("session", Description = "Session from start, required for read, stop and clear.")]
        [MCPParam("limit", Type = "integer", Description = "Entries per read, 1–32. Default 16.")]
        [MCPParam("afterSeq", Type = "integer", Description = "Exclusive cursor from nextAfterSeq. Defaults to zero.")]
        internal static object Run(Map args)
        {
            if (!EditorApplication.isPlaying)
                return ToolError.Make("PLAY_MODE_REQUIRED", "Enter Play Mode before tracing UI events.");
            try { return UIEventTrace.Command(args); }
            catch (PlayerCommandException ex) { return ToolError.Make(ex.Code, ex.Message); }
        }
    }
}
#endif
