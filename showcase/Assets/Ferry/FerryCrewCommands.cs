#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using System;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

public static class FerryCrewCommands
{
    static FerryGame Game => UnityEngine.Object.FindAnyObjectByType<FerryGame>() ?? throw new InvalidOperationException("Load the ferry scene.");
    static bool Matches(FerryGame game, Map args) => args.TryGetValue("session", out var sid) && sid is string session &&
        args.TryGetValue("fingerprint", out var fp) && fp is string fingerprint && args.TryGetValue("revision", out var rev) &&
        (rev is int || rev is long) && game.CrewMatches(session, Convert.ToInt64(rev), fingerprint);

    [MCPPlayerCommand("ferry_crew_status", ReadOnly = true)]
    public static object Status(Map args) => Game.CrewStatus();

    [MCPPlayerCommand("ferry_crew_check_envelope", ReadOnly = true)]
    public static object Check(Map args) => new Map { ["passed"] = FerryCrewTransport.CheckEnvelope() };

    [MCPPlayerCommand("ferry_crew_order", Description = "Submit a declared game action as the current crew controller.")]
    public static object Order(Map args)
    {
        var game = Game;
        return new Map { ["submitted"] = Matches(game, args) && args.TryGetValue("action", out var action) && action is string name && game.CrewOrder(name) };
    }

    [MCPPlayerCommand("ferry_crew_pass", Description = "Transfer sole control of the carried battery to an online crew seat.")]
    public static object Pass(Map args)
    {
        if (!args.TryGetValue("seat", out var raw) || !(raw is int || raw is long)) return new Map { ["submitted"] = false };
        long seat = Convert.ToInt64(raw);
        var game = Game;
        return new Map { ["submitted"] = Matches(game, args) && seat >= 0 && seat < 8 && game.CrewPass((int)seat) };
    }
}
#endif
