# Network simulation

`unity_network_simulation` applies a temporary impairment to a named channel on one to eight authenticated development players. It can run a project-relative gameplay scenario during the impairment. It makes no system-wide networking changes. The transport must opt in and the player must be rebuilt.

## Connect a transport

Wrap one packet direction on the main thread. In this example the project owns `SendDatagram` and `SetLinkAvailable`. The latter can notify the game's reconnect logic. Omit it for a datagram blackout alone.

```csharp
#if UNITY_EDITOR || DEVELOPMENT_BUILD
UnityMCP.Runtime.MCPNetworkLink uplink;
void Awake()
{
    uplink = new UnityMCP.Runtime.MCPNetworkLink("game", SendDatagram, SetLinkAvailable);
}
void OnDestroy() => uplink?.Dispose();
#endif
void Send(byte[] packet)
{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    uplink.Send(packet);
#else
    SendDatagram(packet);
#endif
}
```

With no active simulation, packets pass straight through. During a simulation, sends use a seeded loss decision and a FIFO delay queue. The link copies each accepted byte array. A positive jitter varies delay uniformly within the specified range, with delivery order preserved. Packets are delivered on the main thread at frame granularity. Bound each direction separately, using a distinct name. The limit is 1,024 queued packets or 4 MiB per link. Overflow and callback errors have separate counters. Never send transport data to the MCP server through the adapter.

## Run a test

Use `unity_list_players` for the process identities. Run `player_network_status` through `unity_player_command` without parameters for channel names, or with a channel for counters. Select the solo role `player` or distinct multiplayer roles.

```json
{
  "players": {"player": {"pid": 4312, "processStartedAt": "2026-10-01T10:00:00.0000000Z"}},
  "channel": "game", "durationMs": 10000, "latencyMs": 80,
  "jitterMs": 20, "lossPercent": 5, "seed": 17,
  "disconnectMs": 1000, "scenarioPath": "Tests/rejoin.json", "requireTraffic": true
}
```

A disconnect begins immediately. The channel reconnects after `disconnectMs`. The gameplay scenario can assert the game's own connected state via a read-only project command or exposed field. Link counters alone cannot prove application recovery. A failed scenario ends the trial early. The tool checks all channels first, restores every attempted application on exit, and reports cleanup separately. The player independently expires the lease ten seconds after the requested duration on its next update or send. Cleanup discards delayed packets and counts them under `discardedOnRestore`.

Use 100–110,000 ms for a trial. Jitter must be at most the base latency. Leave time for handshakes and the scenario. Reproducibility requires the same packet order. The server never captures payloads. Normal OS networking, other transports and the MCP control channel stay outside the simulation.
