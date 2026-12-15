# Editor edit reservations

Use `unity_team` to coordinate concurrent bridge authoring in one Editor. Claim a GameObject ID for its live subtree, an existing asset path for its GUID, or `new:Assets/Maps/Island.asset` for a planned destination. A saved scene claim also covers its loaded objects. A future path follows its GUID after import. A claim request succeeds only when every resource is available.

Pass the private token returned by `claim` as the optional top-level `teamToken` argument on an authoring tool. The dispatcher accepts this field on strict tools too. For a batch, supply it on the outer request. Each operation is checked after batch references resolve. Every target must belong to that token. To author a navigation surface, claim both its anchor and its planned NavMeshData destination in one request. For example:

```json
{"action":"claim","actor":"world","resources":["12345","new:Assets/Maps/Island.asset"],"ttlSeconds":120}
```

A different connection can continue reading and editing independently resolved, unreserved targets. Scoped operations include transform edits, individual GameObject edits, reviewed scene queries, renderer trials, Input Actions assets, navigation links and surfaces, and single-asset import, delete, copy or move. Operations whose complete write scope is unknown, including scripts, menus, project tests, builds and scene replacement, require all claims to end. A failed operation returns RESOURCE_HELD for a conflicting participant, OUTSIDE_RESERVATION for an insufficient claim, or RESERVATION_EXPIRED for an invalid credential.

Use the original actor and token to renew or release. Inspect active claims with status and recent team activity with history. Claims live in the current Editor domain and expire after 1–600 seconds. Direct Inspector changes, filesystem processes and work already running before a claim operate outside this dispatch check.

Send claims and token-bearing edits synchronously. Detached job history is shared by connected clients. The Editor keeps these requests out of job storage and remembers only a receipt for replay. If the private response is lost, inspect team status before retrying.

Change review uses an exclusive claim for a saved-file transaction. Call `{"action":"claim","actor":"maintenance","exclusive":true,"ttlSeconds":60}` to acquire the same reservation. It requires an empty claims list, blocks competing claims and bridge edits, and pauses automatic asset imports. Renew or release with the returned token. Expiry, release or a domain reload resumes automatic imports. A manual Inspector edit or an external file writer can still change the project.
