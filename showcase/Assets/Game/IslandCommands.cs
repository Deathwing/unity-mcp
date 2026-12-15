#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityMCP.Runtime;

public static class IslandCommands
{
    static IslandExpedition Game => UnityEngine.Object.FindAnyObjectByType<IslandExpedition>() ??
        throw new InvalidOperationException("Open the Asterion scene first.");

    [MCPPlayerCommand("isle_state", ReadOnly=true, Description="Read the expedition objectives and travel state.")]
    public static object State(Dictionary<string,object> args) => Game.State();

    [MCPPlayerCommand("isle_move", Description="Walk to amber, jade, frost or portal.")]
    public static object Move(Dictionary<string,object> args)
    {
        var game=Game;
        game.WalkTo(args["target"] as string);
        return game.State();
    }

    [MCPPlayerCommand("isle_reset", Description="Restart the survey with an intact bridge.")]
    public static object Reset(Dictionary<string,object> args)
    {
        var game=Game;
        game.ResetTrip();
        var state=game.State();
        state["ready"]=true;
        return state;
    }

    [MCPPlayerCommand("isle_bridge", Description="Enable or repair the missing bridge regression.")]
    public static object Bridge(Dictionary<string,object> args)
    {
        if (!args.TryGetValue("broken",out var value) || !(value is bool broken))
            throw new ArgumentException("broken must be a boolean");
        var game=Game; game.SetBridge(broken); return game.State();
    }
}
#endif



