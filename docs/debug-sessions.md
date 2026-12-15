# C# source debugging

`unity_debug_session` captures the selected Windows Unity Editor's managed stack and local variables when a source line or exception is reached. Enable Debug code optimization in the Editor and disconnect any IDE debugger. Use `unity_get_status` to obtain the selected project's `connectedEditor.pid`. The server verifies that the Editor owns its MCP and debugger listeners before attaching. The helper uses Mono from the running Unity installation. Restart the MCP server to load this tool.

The following example watches line 42 in a loaded script. Replace the PID, path, source line and local names with values from your project.

```json
{
  "action": "start",
  "pid": 24796,
  "breakpoints": [
    {
      "file": "Assets/Scripts/Mover.cs",
      "line": 42,
      "condition": { "local": "speed", "op": "gt", "value": 4 },
      "locals": ["speed", "grounded"],
      "pause": true
    }
  ],
  "durationMs": 30000,
  "pauseMs": 3000,
  "stackDepth": 8
}
```

1. Copy the returned `sessionId` and reproduce the behavior in the Editor. Each matching source line records a hit. With `pause: true`, the helper holds the Editor for up to `pauseMs` after recording the hit. Without it, execution resumes immediately after sampling.
2. Call `read` with the session ID to retrieve hits. Each entry includes the reason, selected values and the suspended thread's stack from the current method to its callers. Supply `offset` and `limit` to page through results. `status` returns the hit count and current state.
3. Call `resume` with the session ID to release a pause early. Call `stop` to detach and retain the captured hits until the next session starts. These actions run in the MCP server while the Editor is suspended.

For exception capture, start with `"exceptionType": "System.InvalidOperationException"`. Add `"includeCaught": true` to record handled exceptions as well. The exception filter requires the managed type to be loaded. Exception hits record the type and throw stack, then resume.

The debugger binds exact executable sequence points in loaded types. Choose a line with a statement and matching debug symbols. A missing sequence point fails startup and releases the debugger. Optimized or out-of-scope locals carry an `unavailable` reason. Primitive values and short strings are captured directly. Longer strings return their length and other objects return their type. Conditions compare a named scalar local or parameter with a JSON literal using `eq`, `ne`, `gt`, `ge`, `lt` or `le`. Ordered comparisons require numbers.

Use the same persistent MCP server for all actions. With the one-shot CLI, pass `"waitForStop": true` on `start` and reproduce the behavior while the command runs. The command returns a page of hits when the session ends. Choose `limit` up to 20 to control how many hits the CLI returns.

Sessions allow up to eight source locations, twelve locals per location and sixteen stack frames per hit. A pause lasts at most ten seconds. The helper detaches after the configured duration (at most two minutes), after 100 recorded hits, or if it encounters more than 2,048 debugger events matching its installed requests. Ending the host closes the helper's input and requests detach. Restart the session after a script reload to bind the new sequence points.
