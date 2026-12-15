# Coordinate Editor work

Use `unity_team` with a short actor label in a shared Editor. The Editor serializes team operations on its main thread. A successful claim returns a private token. Only participants with the token can make reviewed query edits on those targets during the lease. A display name alone grants no permission.

## Share a connection

A local MCP server can queue team requests on its existing Editor connection. Configure the [verification credential](verification-relay.md) on the host and CLI, set `UNITY_MCP_TEAM_RELAY=1` on the **host** and restart it. Use one opted-in host per Editor. The ordinary verification endpoint remains limited to status and state by default.

```sh
node bin/cli.cjs --project "/work/Island" team '{"action":"check","actor":"tester"}'
node bin/cli.cjs --project "/work/Island" team '{"action":"status","actor":"artist"}'
```

The `team` command opens no additional Editor connection. It uses a project-specific authenticated loopback channel and requires a fresh heartbeat for that Editor. It accepts a single JSON argument, a file with `@filename` or standard input with `-`. Do not put a private token in shell history. The queue accepts at most twelve pending batches. Adjacent identical reads from one actor that are still waiting share a sample. Each later inspection reads fresh state. A lost response yields `TEAM_UNCONFIRMED`. Check status before repeating work. The CLI never reroutes this request to a second connection.

Only team operations travel over that channel. An independently enabled [execution queue](execution-queue.md) can run exact EditMode tests and desktop builds through a connected host. A team credential grants no execution access.

## Reserve and inspect

1. Inspect up to sixteen resources with `{"action":"inspect","actor":"artist","resources":["Assets/Levels/Harbor.unity","1346"]}`. Replace the ID with a current GameObject ID string. Use exact asset paths. The returned revision covers the reported fields. Send it back as `since` to omit an unchanged snapshot. Object snapshots cover the transform position, rotation, local scale, name, activation, child count and scene dirtiness. A reviewed query edit invalidates earlier revisions across the Editor. Other changes outside the reported fields can go undetected. The asset dependency hash reflects imported state.
2. Use `{"action":"claim","actor":"artist","resources":["1346"],"ttlSeconds":120}`. A claim covers each named asset or object subtree. Reserving a saved scene also covers objects in that scene. Overlaps fail the entire claim. An asset follows its GUID while the object reservation follows the live hierarchy.
3. Pass the returned token as `teamToken` on both preview and apply of [scene query edits](scene-query.md). The existing reviewed plan hash is required on apply. A supplied token must cover every target. The same guard protects [renderer trials](optimize.md).
4. Send `renew` or `release` with the original `actor` and `token`. Default duration is 60 seconds. Allowed durations are 1–600 seconds. A domain reload, lost resource or expiration invalidates the reservation. Reinspect and claim again before proceeding.

Use `status` for up to four current claims. Filter by `filterActor`, and increment `offset` by four while `more` is true. Use `history` with optional `filterActor` for the latest 128 Editor events and eviction count. These records exclude tokens and parameter bodies. Check for `universalReservations:true` before relying on [Editor-wide reservation checks](reservations.md). Coordinate external processes and direct Inspector edits separately with [workflow sessions](workflow-session.md).

## Check a build workspace

`check` reports the active build target, enabled build scene count, missing scene references, dirty scenes and the last compilation failure flag. Set `since` to recheck a prior snapshot cheaply. A clean result requires at least one enabled build scene. This is a limited preflight. Run the intended tests and build separately.
