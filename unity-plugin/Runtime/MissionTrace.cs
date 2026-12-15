using System;
using System.Collections.Generic;

namespace UnityMCP.Runtime
{
    /// <summary>An opt-in rolling window of developer-selected gameplay records for a single run.</summary>
    public sealed class MissionTrace
    {
        private const long MaxJsonInteger = 9007199254740991L;
        private const int MaxWindowBytes = 48 * 1024;
        private const int MaxRecordBytes = 3 * 1024;
        private const int MaxFields = 24;
        private readonly object gate = new object();
        private readonly Queue<Entry> entries = new Queue<Entry>();
        private readonly string scenario;
        private readonly int seed, maxTicks, maxEntries;
        private int bytes;
        private long sequence, dropped, rejected;
        private long? lastTick, droppedThroughTick;

        private sealed class Entry
        {
            public long Tick, Sequence;
            public string Kind, Name;
            public Dictionary<string, object> Fields;
            public int Bytes;
        }

        public MissionTrace(string scenario, int seed, int maxTicks = 128, int maxEntries = 256)
        {
            if (!ValidName(scenario)) throw new ArgumentException("Supply a scenario name of 1–64 non-control characters.", nameof(scenario));
            if (maxTicks < 1 || maxTicks > 4096) throw new ArgumentOutOfRangeException(nameof(maxTicks));
            if (maxEntries < 1 || maxEntries > 512) throw new ArgumentOutOfRangeException(nameof(maxEntries));
            this.scenario = scenario;
            this.seed = seed;
            this.maxTicks = maxTicks;
            this.maxEntries = maxEntries;
        }

        /// <summary>Add a record at a nondecreasing tick. Invalid or oversized entries are counted and skipped.</summary>
        public bool Record(long tick, string kind, string name, IDictionary<string, string> fields = null)
        {
            lock (gate)
            {
                if (tick < (lastTick ?? 0L) || tick > MaxJsonInteger || sequence >= MaxJsonInteger ||
                    !ValidName(name) || !ValidKind(kind) || (fields != null && fields.Count > MaxFields))
                    return Reject();

                // Six bytes per UTF-16 code unit bounds JSON escaping as well as UTF-8. The fixed
                // overhead covers integer digits, punctuation, and the fields and sequence keys.
                int cost = 120 + 6 * (kind.Length + name.Length);
                var copy = new Dictionary<string, object>(StringComparer.Ordinal);
                if (fields != null)
                {
                    foreach (var pair in fields)
                    {
                        if (!ValidName(pair.Key) || pair.Value == null || pair.Value.Length > 256)
                            return Reject();
                        cost += 6 + 6 * (pair.Key.Length + pair.Value.Length);
                        if (cost > MaxRecordBytes) return Reject();
                        copy.Add(pair.Key, pair.Value);
                    }
                }

                while (entries.Count > 0 && (entries.Peek().Tick <= tick - maxTicks ||
                    entries.Count >= maxEntries || bytes + cost > MaxWindowBytes))
                {
                    var removed = entries.Dequeue();
                    bytes -= removed.Bytes;
                    dropped++;
                    droppedThroughTick = removed.Tick;
                }
                lastTick = tick;
                entries.Enqueue(new Entry { Tick = tick, Sequence = ++sequence, Kind = kind, Name = name, Fields = copy, Bytes = cost });
                bytes += cost;
                return true;
            }
        }

        /// <summary>Return an independent local snapshot using values supported by the PlayerBridge JSON serializer.</summary>
        public Dictionary<string, object> Export()
        {
            lock (gate)
            {
                var records = new List<object>(entries.Count);
                foreach (var entry in entries)
                {
                    records.Add(new Dictionary<string, object>
                    {
                        ["tick"] = entry.Tick, ["sequence"] = entry.Sequence, ["kind"] = entry.Kind, ["name"] = entry.Name,
                        ["fields"] = new Dictionary<string, object>(entry.Fields, StringComparer.Ordinal),
                    });
                }
                return new Dictionary<string, object>
                {
                    ["format"] = "unity-mission-trace-v1", ["scenario"] = scenario, ["seed"] = seed,
                    ["maxTicks"] = maxTicks, ["maxEntries"] = maxEntries, ["dropped"] = dropped, ["rejected"] = rejected,
                    ["droppedThroughTick"] = droppedThroughTick, ["entries"] = records,
                };
            }
        }

        private bool Reject()
        {
            if (rejected < MaxJsonInteger) rejected++;
            return false;
        }

        private static bool ValidKind(string value) =>
            value == "input" || value == "event" || value == "state" || value == "write" || value == "frame" || value == "checkpoint";

        private static bool ValidName(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 64) return false;
            foreach (char character in value)
                if (char.IsControl(character)) return false;
            return true;
        }
    }
}
