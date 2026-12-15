#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityMCP;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

public static class FerryCommands
{
    static FerryGame Game => UnityEngine.Object.FindAnyObjectByType<FerryGame>() ??
        throw new InvalidOperationException("Load the ferry scene.");

    [MCPPlayerCommand("ferry_inspect", ReadOnly = true, Description = "Read the harbor rules, checkpoint and eligible actions.")]
    public static object Inspect(Map args)
    {
        var game = Game;
        var session = game.runner.Session;
        return new Map {
            ["success"] = true, ["rules"] = MiniJSON.Deserialize(session.RulesJson),
            ["generation"] = game.runner.Generation,
            ["capabilities"] = new Map { ["actions"] = session.ActionIds(), ["actors"] = new[] { "" } },
            ["save"] = MiniJSON.Deserialize(session.Save()), ["available"] = game.Actions,
            ["busy"] = game.Busy || game.Paused, ["won"] = session.Won
        };
    }

    [MCPPlayerCommand("ferry_step", Description = "Perform one approved action against the observed revision and sequence.")]
    public static object Step(Map args)
    {
        if (!args.TryGetValue("expectedSequence", out var seq) || !(seq is int || seq is long) ||
            !args.TryGetValue("action", out var action) || !(action is string id) ||
            !args.TryGetValue("fingerprint", out var fp) || !(fp is string fingerprint))
            throw new ArgumentException("Supply action, expectedSequence and fingerprint.");
        if (args.TryGetValue("actor", out var actor) && !(actor is string))
            throw new ArgumentException("actor must be a string.");
        var game = Game;
        if (!args.TryGetValue("generation", out var generation) || generation as string != game.runner.Generation)
            return new Map { ["success"] = false, ["message"] = "stale_generation", ["sequence"] = game.runner.Session.Sequence };
        bool ok = game.Step(id, actor as string ?? "", Convert.ToInt64(seq), fingerprint);
        return new Map { ["success"] = ok, ["sequence"] = game.runner.Session.Sequence, ["message"] = game.Message };
    }

    [MCPPlayerCommand("ferry_restart", Description = "Reset the in-memory harbor mission without changing save slots.")]
    public static object Restart(Map args)
    {
        var game = Game;
        if (game.CrewMode) return new Map { ["success"] = false, ["message"] = "Leave crew mode to restart." };
        if (game.Busy) throw new InvalidOperationException("Wait until travel is complete.");
        game.Restart();
        return new Map { ["success"] = true, ["sequence"] = game.runner.Session.Sequence };
    }

    [MCPPlayerCommand("ferry_checkpoint", ReadOnly = true, Description = "Encode the current mission checkpoint using the game save mapping.")]
    public static object Checkpoint(Map args) => new Map {
        ["success"] = true, ["checkpoint"] = Game.EncodeSave(), ["coverage"] = "mission facts and clock",
        ["excluded"] = new[] { "camera", "physics", "network connections", "settings" }
    };

    [MCPPlayerCommand("ferry_restore", Description = "Restore only the validated mission facts and clock in memory.")]
    public static object Restore(Map args)
    {
        if (!args.TryGetValue("checkpoint", out var raw) || !(raw is string json))
            throw new ArgumentException("Provide an encoded checkpoint.");
        Game.RestoreSave(json);
        return Inspect(args);
    }
}
#endif
