using System;
using System.Collections.Generic;
using System.Linq;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Runtime
{
    // All methods run under the session lock, including the threaded log callback.
    internal sealed class FlightWindow
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        readonly Queue<Entry> events = new Queue<Entry>();
        readonly int capacity, charBudget, beforeMs, afterMs;
        int chars, evicted, expired;
        long sequence;
        internal string Reason { get; private set; }
        internal long TriggerMs { get; private set; } = -1;
        internal bool Frozen { get; private set; }
        internal bool Active => !Frozen;

        sealed class Entry
        {
            internal Map Row;
            internal long Ms;
            internal int Chars;
        }

        internal FlightWindow(int beforeMs, int afterMs, int capacity = 4096, int charBudget = 2 * 1024 * 1024)
        {
            this.beforeMs = beforeMs;
            this.afterMs = afterMs;
            this.capacity = capacity;
            this.charBudget = charBudget;
        }

        internal void Advance(long now)
        {
            if (Frozen) return;
            long floor = (TriggerMs < 0 ? now : TriggerMs) - beforeMs;
            while (events.Count > 0 && events.Peek().Ms < floor)
            {
                chars -= events.Dequeue().Chars;
                expired++;
            }
            if (TriggerMs >= 0 && now >= TriggerMs + afterMs) Frozen = true;
        }

        internal long Append(long ms, int frame, string kind, object data, int length)
        {
            Advance(ms);
            if (Frozen) return 0;
            if (length > charBudget) { data = new Map { ["omittedChars"] = length }; kind = "gap"; length = 64; }
            var row = new Map { ["seq"] = ++sequence, ["ms"] = ms, ["frame"] = frame, ["kind"] = kind, ["data"] = data };
            events.Enqueue(new Entry { Row = row, Ms = ms, Chars = length + 96 });
            chars += length + 96;
            while (events.Count > capacity || chars > charBudget)
            {
                chars -= events.Dequeue().Chars;
                evicted++;
            }
            return sequence;
        }

        internal void Trigger(long ms, int frame, string reason)
        {
            Advance(ms);
            if (Frozen || TriggerMs >= 0) return;
            Append(ms, frame, "trigger", reason, reason.Length);
            TriggerMs = ms;
            Reason = reason;
            Advance(ms);
        }

        internal void Stop(long ms, int frame)
        {
            Advance(ms);
            if (Frozen) return;
            if (Reason == null) Trigger(ms, frame, "manual stop");
            Frozen = true;
        }

        internal Map Status()
        {
            return new Map { ["session"] = Id, ["state"] = Frozen ? "frozen" : TriggerMs >= 0 ? "triggered" : "recording",
                ["trigger"] = Reason, ["triggerMs"] = TriggerMs >= 0 ? (object)TriggerMs : null,
                ["preMs"] = beforeMs, ["postMs"] = afterMs, ["capacity"] = capacity, ["charBudget"] = charBudget,
                ["count"] = events.Count, ["expired"] = expired, ["evicted"] = evicted,
                ["firstSeq"] = events.Count > 0 ? Convert.ToInt64(events.Peek().Row["seq"]) : sequence + 1,
                ["lastSeq"] = sequence };
        }

        internal Map Snapshot() => new Map { ["status"] = Status(), ["events"] = events.Select(e => e.Row).ToList() };

        internal Map Read(long cursor, int limit)
        {
            var result = Status();
            var page = new List<Map>();
            int size = 0;
            foreach (var e in events.Where(e => (long)e.Row["seq"] > cursor))
            {
                if (page.Count == limit || page.Count > 0 && size + e.Chars > 200000) break;
                page.Add(e.Row);
                size += e.Chars;
            }
            result["events"] = page;
            result["nextSeq"] = page.Count == 0 ? cursor : (long)page.Last()["seq"];
            result["missed"] = Math.Max(0, (long)result["firstSeq"] - cursor - 1);
            return result;
        }
    }
}
