# Mission traces

Use a mission trace to collect inputs, events, selected state, writes and frame references from a development player. The game adapter decides what to observe and when. Create a recorder only after the user opts in. `MissionTrace` is part of the diagnostics assembly, which Unity excludes from normal release players.

```csharp
using System.Collections.Generic;
using UnityMCP.Runtime;

var trace = new MissionTrace("battery_delivery", seed: 7);
trace.Record(0, "input", "interact", new Dictionary<string, string> { ["target"] = "battery" });
trace.Record(1, "write", "pickup", new Dictionary<string, string>
{
    ["path"] = "battery.owner",
    ["before"] = "depot",
    ["after"] = "player"
});
trace.Record(1, "state", "inventory", new Dictionary<string, string> { ["battery.owner"] = "player" });
trace.Record(1, "frame", "pickup", new Dictionary<string, string> { ["ref"] = "frames/pickup.png" });
```

Give each run its own recorder. Use the same scenario, seed, tick origin and state observation names when comparing runs. Recorder ticks are nondecreasing. If game ticks can rewind on restore, keep a separate recorder tick or start a new window. Use `event` for actions and milestones. Record `write` after the adapter observes it, using a `path` that matches a state field and optional `before` and `after` values. Record a `frame` with an identifier from a separate local capture. A `checkpoint` entry can describe a captured or restored checkpoint, its supported state and its limits.

The default window retains up to 128 ticks and 256 entries. The constructor accepts up to 4,096 ticks and 512 entries. A separate 48 KiB estimated JSON budget can evict older entries early. Each record accepts at most 24 fields and each value at most 256 characters, subject to a 3 KiB estimated record budget. `Record` returns false for invalid or oversized values and increments `rejected`. The export also reports evictions and the last affected tick.

## Export and compare locally

Return `trace.Export()` from the game's opt-in development-player command. The recorder returns a JSON-compatible map and performs no file I/O. Save the map or the `unity_player_command` result as a JSON file in the local Unity project. Store only fields and references suitable for that report.

```json
{"action":"diagnose","replayPath":"Library/UnityMCP/known-good.json","comparePath":"Library/UnityMCP/regression.json"}
```

Run this with `unity_replay` scoped to the project. It reads two ordinary project files up to 64 KiB each and produces a digest of each retained trace. It compares retained state at the same tick, observation name and occurrence. It excludes any tick affected by eviction and reports observations present on only one side as gaps. Diagnoses name the first observed difference, the most recent prior write for each changed field, nearby input and event entries, and any recorded frame reference available at that tick. A matching write links recorded evidence to a value. Establish causation separately by reproducing the issue with a controlled change.

Restore only through the project adapter in a disposable development player. The adapter must validate the checkpoint and identify the state it can restore. A trace contains selected evidence. Physics state, outside services, files, timers and other state omitted by the adapter remain outside the restore.
