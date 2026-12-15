using UnityEngine;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
using UnityMCP.Runtime;
using System.Collections.Generic;
using UnityEngine.Scripting;
#endif

public sealed class GameExplorerFixture : MonoBehaviour
{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    static GameExplorerFixture active;
    string room = "hall";
    bool key;

    void OnEnable() { active = this; }
    void OnDisable() { if (active == this) active = null; }
    static GameExplorerFixture Game => active != null ? active : throw new System.InvalidOperationException("Adventure disabled");

    [Preserve, MCPPlayerCommand("adventure_view", ReadOnly = true, Description = "[game-explorer] Adventure state")]
    static object Observe(Dictionary<string, object> args)
    {
        var g = Game;
        var actions = new List<string>();
        var blockers = new List<string>();
        if (g.room == "hall")
        {
            actions.Add("try_gate");
            if (!g.key)
            {
                blockers.Add("gate requires a brass key");
                actions.Add("visit_cellar");
            }
        }
        else if (g.room == "cellar")
            actions.Add(g.key ? "climb_stairs" : "take_key");
        return new Dictionary<string, object> {
            { "state", g.room + (g.key ? "_key" : "") },
            { "actions", actions }, { "blockers", blockers },
            { "goals", g.room == "garden" ? new[] { "escaped" } : new string[0] }
        };
    }

    [Preserve, MCPPlayerCommand("adventure_reset")]
    static object ResetAdventure(Dictionary<string, object> args)
    {
        Game.room = "hall";
        Game.key = false;
        return Observe(args);
    }

    [Preserve, MCPPlayerCommand("try_gate")]
    static object TryGate(Dictionary<string, object> args)
    {
        if (Game.room == "hall" && Game.key) Game.room = "garden";
        return Observe(args);
    }

    [Preserve, MCPPlayerCommand("visit_cellar")]
    static object VisitCellar(Dictionary<string, object> args)
    {
        if (Game.room == "hall" && !Game.key) Game.room = "cellar";
        return Observe(args);
    }

    [Preserve, MCPPlayerCommand("take_key")]
    static object TakeKey(Dictionary<string, object> args)
    {
        if (Game.room == "cellar") Game.key = true;
        return Observe(args);
    }

    [Preserve, MCPPlayerCommand("climb_stairs")]
    static object ClimbStairs(Dictionary<string, object> args)
    {
        if (Game.room == "cellar" && Game.key) Game.room = "hall";
        return Observe(args);
    }
#endif
}
