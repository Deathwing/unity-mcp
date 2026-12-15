#if UNITY_EDITOR || DEBUG || UNITY_INCLUDE_INSTRUMENTATION || UNITY_ENABLE_CHECKS
using System;
using System.Collections.Generic;
using System.Linq;
using UnityMCP.Missions;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Fields = System.Collections.Generic.Dictionary<string, string>;

public sealed partial class FerryGame
{
    MissionTrace trace;
    long observation;

    [MCPPlayerCommand("ferry_trace", Description = "Start or stop a local rolling window of harbor mission state. No file is written.")]
    public static object Trace(Map args)
    {
        if (!args.TryGetValue("enabled", out var enabled) || !(enabled is bool capture))
            throw new ArgumentException("Supply enabled.");
        var game = UnityEngine.Object.FindAnyObjectByType<FerryGame>();
        if (!game) throw new InvalidOperationException("Load the ferry scene.");
        if (!capture)
        {
            var previous = game.trace;
            game.trace = null;
            return new Map { ["success"] = true, ["trace"] = previous?.Export() };
        }
        game.observation = 0;
        game.trace = new MissionTrace(game.runner.Session.Id, args.TryGetValue("seed", out var seed) ? Convert.ToInt32(seed) : 0);
        game.trace.Record(0, "state", "start", Values(game.runner.Session.Snapshot()));
        return new Map { ["success"] = true };
    }

    static Fields Values(MissionSave save) => save.values.ToDictionary(v => v.key, v => v.value);

    partial void ObserveInput(string name)
    {
        if (trace == null) return;
        trace.Record(++observation, "input", name);
        trace.Record(observation, "state", "before", Values(runner.Session.Snapshot()));
    }

    partial void ObserveMapping(MissionSave save)
    {
        if (trace == null) return;
        var mapped = Values(save);
        var original = Values(runner.Session.Snapshot());
        foreach (var fact in original)
        {
            string value = mapped.TryGetValue(fact.Key, out var saved) ? saved : "<omitted>";
            trace.Record(observation, "write", "EncodeSave", new Fields {
                ["path"] = fact.Key, ["before"] = fact.Value, ["after"] = value
            });
        }
        trace.Record(observation, "state", "serialized", mapped);
        trace.Record(observation, "checkpoint", "save", new Fields { ["coverage"] = "mission facts and clock" });
    }

    partial void ObserveState(string name)
    {
        if (trace != null) trace.Record(observation, "state", name, Values(runner.Session.Snapshot()));
    }
}
#endif
