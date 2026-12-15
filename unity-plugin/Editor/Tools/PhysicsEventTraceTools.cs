#if UNITY_EDITOR
using UnityEditor;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal static class PhysicsEventTraceTools
    {
        static PhysicsEventTraceTools()
        {
            EditorApplication.update += PhysicsEventTrace.Tick;
            AssemblyReloadEvents.beforeAssemblyReload += PhysicsEventTrace.Reset;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state==PlayModeStateChange.ExitingPlayMode || state==PlayModeStateChange.EnteredEditMode)
                    PhysicsEventTrace.Reset();
            };
        }

        [MCPTool("trace_physics_events", Description = "Trace contacts in Play Mode.",
            Tags = new[] { "physics", "observability" }, StrictParameters = true,
            Details = "start adds one temporary observer to target, with exact /paths for two active single-collider objects and dimension 3d or 2d. FixedUpdate simulation only. read pages up to 32 entries by afterSeq. stop detaches and retains evidence, optionally asserting expect {kind:trigger|collision,enter,stay,exit,ticks?}. Dropped evidence is inconclusive. clear erases the session.")]
        [MCPParam("action",Required=true,EnumValues=new[]{"start","read","stop","clear"})]
        [MCPParam("target")]
        [MCPParam("other")]
        [MCPParam("dimension",EnumValues=new[]{"3d","2d"})]
        [MCPParam("seconds",Type="integer",Description="1–120. Default 30.")]
        [MCPParam("session")]
        [MCPParam("afterSeq",Type="integer")]
        [MCPParam("limit",Type="integer")]
        [MCPParam("expect",Type="object")]
        internal static object Run(Map args)
        {
            if (!EditorApplication.isPlaying)
                return ToolError.Make("PLAY_MODE_REQUIRED","Trace physics events during Play Mode.");
            try { return PhysicsEventTrace.Command(args); }
            catch (PlayerCommandException ex) { return ToolError.Make(ex.Code,ex.Message); }
        }
    }
}
#endif
