# Play The Last Ferry with a crew

The captain and up to seven guests share one mission. One seat controls the surveyor. While the cell is in the pack, its carrier can hand it to another connected seat using the crew panel. The new carrier can install it, recover it, cross the gangway or signal the ferry. A cell installed in a socket belongs to that socket. Each player's panel shows the carrier and crew revision.

### Start a session

Launch the captain with `-ferryCrewHost 0 -ferryCrewSeats 2`. The captain binds an ephemeral UDP port on loopback and generates a new 256-bit secret. Read the port in the crew panel and click **Copy private invite for seat 1**. Give the invite to that seat's player. Set `FERRY_CREW_SEAT_KEY` to the invite in the guest process environment and start it with:

```text
-ferryCrewJoin 127.0.0.1:<captain-port> -ferryCrewSeat 1 -ferryCrewSeats 2
```

For eight participants, start both sides with `-ferryCrewSeats 8` and give seats 1 through 7 their individual invites. Seat 0 is the captain. A seat binds to its first authenticated process instance and UDP endpoint for the life of that session. An interrupted link resumes in the same process. A captain restart starts a new mission session.

For LAN play, explicitly pass `-ferryCrewBind <local-private-IPv4>` on each machine and set the guest's join address to the captain's private address and port. Use a trusted network. The transport authenticates game datagrams and sends mission facts in cleartext. Credentials stay in the local process environment or the clipboard after an explicit invite copy. Starting the game without a host or join flag keeps it offline.

### End of the watch

When the ferry reaches home or the crew runs out of legal actions before it can signal, the current crossing is over. To start another, close the old players, relaunch the captain, copy a fresh invite for each guest, then relaunch each guest with the new port and its seat invite. The 24-tick watch can end early if every remaining action costs more ticks than the crew has left.

Each seat can open its own pause menu while the crew continues playing. Berth saves and loads are available in solo play. If you pause during solo travel, resume the crossing and wait for arrival before saving or loading.

### How a handoff recovers

Every crew input names the session, mission fingerprint, observed crew revision, mission sequence and a per-seat request number. The captain checks the carrier and prerequisites, consumes the request number and commits one change. It returns the receipt in signed snapshots. A guest with an outstanding order resends that same order for up to 20 seconds. The captain returns its saved receipt for duplicates. After the retry window the guest preserves the pending order and continues listening for the result.

Game actions advance the mission sequence. Passing the packed cell advances the crew revision and changes its single carrier while preserving the game tick and facts. Guests animate consecutive moves and use the authoritative snapshot to recover from skipped history.

### Verify two through eight local player processes

Configure the archived development build in the staged project's Playtest Lab manifest. The test checks the configured executable digest, fingerprints the full build archive, starts only its own headless players and pins each development connection to the launched PID and process start time. It uses private per-role lab profiles, random session credentials and loopback addresses. See [Playtest Lab](playtest-lab.md) for the manifest format.

```sh
node --import tsx scripts/ferry-crew.mts "/path/to/project" LastFerry 2
node --import tsx scripts/ferry-crew.mts "/path/to/project" LastFerry 8
```

The test disconnects receipts to the guest during its handoff to the captain and applies seeded jitter and packet loss. It checks that the captain commits during the disconnect, the guest retains its pending request and both converge on a single carrier after retransmission. All seats then take a turn with the recovered cell before the final carrier brings the ferry home.

The printed report path identifies `crew-report.json`. It records the measured number of authenticated player processes separately from the functional verdict, along with per-role startup times, build hashes, authoritative checkpoints, loss and duplicate counters, and cleanup outcomes. Socket-envelope checks exercise incorrect protocol versions, seats, keys and modified payloads locally. Live action checks exercise a wrong mission fingerprint, stale revision, non-carrier input and an out-of-range destination.

Append `--flight` to the command to verify [tick agreement](tick-divergence.md) and [offline recovery](flight-recorder.md#recover-after-a-player-exits). Use a new development build. Each process records each new crew revision after applying the change. The crew revision includes handoffs that do not advance mission time. The driver exports the captain and other peers normally. It waits for the first guest's final checkpoint, abruptly stops only that guest process and recovers its evidence offline. The test requires agreement at every revision from pickup through arrival. The report includes the timeline paths and the comparison. This exercise runs over authenticated loopback UDP.

### What the two-host test covered

The development test ran a Linux server as captain and seven Windows guests on a second machine. Each player used the game’s UDP transport on loopback. A private SSH stream carried the authenticated game datagrams between hosts. The game applied seeded loss, jitter and a 3.5-second interruption of replies during a handoff. The eight players agreed on the save, revision, controller, moves and transfers at 16 checkpoints, including recovery and arrival. All eight processes exited.

This run verifies agreement between the Linux and Windows builds. The stream preserves order and can delay later packets while retransmitting an earlier one. The result does not establish internet throughput or the capacity of an eight-machine deployment.
