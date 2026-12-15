using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityMCP.Missions
{
    [Serializable]
    public sealed class MissionRoute
    {
        public string outcome;
        public int explored;
        public int arrivalTick;
        public string[] actions;
        public string[] actors;
    }

    public sealed partial class MissionSession
    {
        sealed class Node
        {
            public int ordinal;
            public Node parent;
            public MissionAction action;
            public int tick;
            public string[] state;
        }

        // All action costs are positive. With only a deadline and no minimum times,
        // reaching identical facts earlier dominates every later arrival.
        public MissionRoute FindRoute(int stateBudget = 2048, MissionValue[] goal = null)
        {
            Require(stateBudget >= 1 && stateBudget <= 8192, "State budget must be between 1 and 8192.");
            if (goal != null) ValidateTerms(goal, "objective", false);
            var target = goal ?? rules.goal;
            var frontier = new SortedSet<Node>(Comparer<Node>.Create((a, b) =>
                a.tick == b.tick ? a.ordinal.CompareTo(b.ordinal) : a.tick.CompareTo(b.tick)));
            var best = new Dictionary<string, int>();
            int ordinal = 0, explored = 0;
            frontier.Add(new Node { state = current, tick = Tick });
            best.Add(string.Join("|", current), Tick);
            MissionRoute Incomplete(string status) => new MissionRoute {
                outcome = status, explored = explored, arrivalTick = -1,
                actions = Array.Empty<string>(), actors = Array.Empty<string>()
            };
            while (frontier.Count > 0)
            {
                Node node = frontier.Min;
                frontier.Remove(node);
                if (best[string.Join("|", node.state)] != node.tick) continue;
                if (explored >= stateBudget) return Incomplete("budget");
                explored++;
                if (Matches(node.state, target))
                {
                    var path = new Stack<MissionAction>();
                    for (var n = node; n.parent != null; n = n.parent) path.Push(n.action);
                    return new MissionRoute { outcome = "found", explored = explored, arrivalTick = node.tick,
                        actions = path.Select(x => x.id).ToArray(), actors = path.Select(x => x.actor ?? "").ToArray() };
                }
                foreach (var a in rules.actions)
                {
                    if (!TryNext(node.state, node.tick, a, out var next, out _)) continue;
                    int tick = node.tick + a.ticks;
                    string key = string.Join("|", next);
                    if (best.TryGetValue(key, out int seen) && seen <= tick) continue;
                    if (++ordinal > 32768) return Incomplete("budget");
                    best[key] = tick;
                    frontier.Add(new Node { state = next, tick = tick, parent = node, action = a, ordinal = ordinal });
                }
            }
            return Incomplete("unreachable");
        }
    }
}
