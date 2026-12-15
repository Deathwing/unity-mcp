# Activity history

Use `unity_activity_history` to see which MCP calls finished, find a failure or check where a session spent time. It runs locally even when the Editor is disconnected. If the client hides the tool, call `unity_call` with `tool:"activity_history"` and the same options under `params`.

| Question | Arguments |
| --- | --- |
| What finished most recently? | `{}` |
| Which calls failed since the last check? | `{"outcome":"error","since":"2026-12-01T10:00:00Z","limit":10}` |
| Which tools took the most time? | `{"action":"summary"}` gives counts by outcome and total duration per tool. Overlapping calls count separately. |
| Which requests were denied? | `{"outcome":"blocked"}` |
| Can I keep the job checks? | `{"action":"export","tool":"unity_job"}` returns JSON in completion order in the response. Save it on the client if needed. |
| How do I clear everything in this session? | `{"action":"clear","confirm":true}` |

The default `list` shows the newest 25 entries first. Increase `limit` to 256 or use `export` to get all retained matches. Both `summary` and `export` accept the same filters as `list`, except for `limit`. Filters combine. Use the exact MCP name for `tool`, an inclusive completion timestamp with a time zone for `since`, or a previous entry's `jobRef` to correlate submissions and polls. The response includes retained, evicted and matched counts.

## Reading the record

Each entry covers one completed MCP `tools/call` request, including local and Editor tools. A wrapped call records the target once with `via:"unity_call"`. Pipeline commands share the name `unity_pipeline`. Names outside the known catalog and denylist appear as `unknown`, including Editor tools called before discovery. A batch produces one entry. Internal steps, resource reads and history calls are excluded.

`sequence` orders completions. Start and completion timestamps use UTC. Duration uses a monotonic clock. The outcome describes the MCP request. A successful detached submission can still have a queued job, and cancellation of the request does not guarantee that work stopped. Denylist refusals count as `blocked`, other failures as `error`.

Small JSON responses can supply a recognized error code, job state and a session-specific opaque job reference. Metadata is omitted for image-first responses and text over 65,536 characters. Keep the original job ID to call `unity_job`. A history reference cannot control or replay a job.

## Measure a workflow

1. In one MCP session call `unity_activity_history` with `{"action":"configure","budget":{"maxMs":2000,"maxBytes":8192,"autoCompact":true,"regressionPct":20,"minSamples":3}}`. Configuration replaces the previous limits. An empty budget resets them.
2. Exercise a representative workflow several times. Use `{"action":"baseline"}` to capture per-tool distributions of retained calls. An optional `since` timestamp excludes earlier traffic.
3. Repeat with equivalent inputs and call `{"action":"compare"}`. The largest problems appear first, with up to ten rows. Filter by exact tool name to inspect an omitted row. A comparison without a baseline still reports absolute limits.

Milliseconds measure server call duration. Bytes measure compact UTF-8 result JSON, including content blocks, before transport framing and the server's own budget diagnostic. `savedBytes` measures savings after optional table packing. Neither number is a model token count. Absolute limits apply to single-call maxima. A p95 regression requires the configured sample count on both sides, a relative increase above the threshold and a difference of at least 5 ms or 32 bytes. A partial window after eviction suppresses regression claims. Inspect failures, missing tools and sample counts before comparing.

Over-budget calls carry a compact `_meta["unity-mcp/budget"]` diagnostic. With `autoCompact:true` and a byte limit, eligible JSON tables can use the reversible `unity-mcp/rows-v1` representation. Explicit `unity_call.compactRows` choices win. Errors, images, mixed blocks and structured results retain their original content. Limits never truncate an answer or reject a completed operation. Clearing history or changing projects also clears the budget and baseline.

## Retention

The server holds up to 256 entries in memory per MCP session. A new session, a change in the observed bridge project binding, or a confirmed clear starts a fresh history with a new random label. Clear also excludes calls still pending at that point. The binding identifies the server scope, not the destination of every local operation. Separate CLI invocations cannot read this history.

The output omits client names, transport IDs, paths, request arguments, result bodies and error messages. Tool names and timestamps may still reveal activity. Set `UNITY_MCP_DISABLED_TOOLS=activity_history` and restart the server to disable recording and access. See [Studio](studio.md) for named review transitions.
