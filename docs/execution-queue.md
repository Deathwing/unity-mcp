# Queue work on a connected Editor

A project-scoped CLI can run a build preflight, selected EditMode tests or a desktop build through an MCP host that already holds an Editor connection. This also works when all Editor slots are occupied. The CLI opens an authenticated IPv4 loopback connection to the host. The host checks the heartbeat, project, process and Editor connection generation before dispatch.

## Enable the host

Create a **new execution credential** using the 32-byte key generation instructions in [verification relay](verification-relay.md). Choose a different filename and set `UNITY_MCP_EXECUTION_KEY_FILE` to its absolute path on both the CLI and host. On Windows use the CurrentUser DPAPI format. On macOS and Linux use an owner-only file. Share this credential only with agents authorized to execute this project's tests and build callbacks. An actor label identifies requests in the queue. Anyone holding the execution credential can use any label.

Set `UNITY_MCP_EXECUTION_RELAY=1` on one local, project-scoped MCP host and restart it. Leave `UNITY_MCP_PORT` unset. Existing verification and team clients use their own configuration. Host and Editor tool denylists apply. Before a test or build, the host requires an updated Editor package reporting universal reservation enforcement and an empty reservation list. The Editor also checks reservations at dispatch. Disabling the team tool disables these operations. The test operation requires the Unity Test Framework and an Editor package advertising exact test selection. Builds require the asynchronous build API. No development player is required.

## Submit and collect a result

First read the connection's epoch and check the returned project and PID.

```sh
node bin/cli.cjs --project "/work/Island" execution '{"action":"info"}'
```

Copy the epoch into a request. Use a new request ID per logical operation and retain all three identifiers until the result has been collected. The command accepts JSON, `@filename` or `-` for standard input.

```json
{
  "action": "submit",
  "epoch": "REPLACE_WITH_RETURNED_UUID",
  "actor": "tester",
  "requestId": "harbor-check-01",
  "operation": { "kind": "tests", "exactNames": ["Island.Tests.Harbor.Loads"] }
}
```

```sh
node bin/cli.cjs --project "/work/Island" execution @request.json
node bin/cli.cjs --project "/work/Island" execution '{"action":"status","epoch":"REPLACE_WITH_RETURNED_UUID","actor":"tester","requestId":"harbor-check-01"}'
```

| Operation | Editor work |
| --- | --- |
| `{"kind":"check"}` | Read the team build preflight, including dirty scenes, enabled build scenes and compilation state. |
| `{"kind":"tests","exactNames":["Island.Tests.Harbor.Loads"]}` | Run 1–16 named EditMode test leaves and collect the matching run's status. |
| `{"kind":"build"}` | Build the active Windows, Linux or macOS standalone target. The queue checks the target again, requires enabled scenes with no missing entries, saved scenes and no recorded script compilation failure. Each build gets a fresh directory under the host's temporary directory. Retrieve the player from the returned output path before temporary storage is cleaned. |

Poll status until the state is `completed`, `failed`, `unknown` or `skipped`. The `result` field holds the Editor response. A test receipt succeeds only when every requested name is present, all returned leaves passed, and the summary agrees. A desktop build must report a successful terminal build result. The CLI returns exit code 1 for failed or uncertain terminal states and 3 when transport confirmation is unavailable. A duplicate submit with the same epoch, actor, ID and operation retrieves the same record. A conflicting operation for an existing ID is refused.

The host serializes up to twelve outstanding requests and accepts up to 256 records per epoch. Tests and builds expose the original `runId` or `buildId` as soon as the Editor acknowledges it. The host polls that ID for up to two hours. An unknown outcome halts dispatch and skips the remaining requests in the current queue.

After a host restart or Editor reconnect, authenticate to the new host with the same project and execution credential. Send `status` with the **original epoch, actor and request ID**. The host reads the saved receipt. For an unfinished test or build with an acknowledged ID, it queries the Editor for that exact ID. An absent ID, missing status or interrupted operation can leave the outcome `unknown`. Old epochs accept reads only. A new submit in a new epoch starts separate work.

Results up to 56 KiB appear inline. Larger results retain their outcome and expose `resultArtifact` with the original UTF-8 JSON byte count, SHA-256, page count and page size. Fetch each zero-based page with the same identifiers.

```json
{"action":"result","epoch":"REPLACE_WITH_ORIGINAL_UUID","actor":"tester","requestId":"harbor-check-01","page":0}
```

Decode each response's `data` from base64, concatenate in page order and check the hash before parsing JSON. Each page contains at most 32 KiB of original bytes. Receipts and artifacts are encrypted under a project-specific key in the host's temporary directory. They can be recovered for seven days while the files, credential and temporary directory remain available. New submissions stop when the project's retained data reaches 2,048 requests or 512 MiB. An accepted operation can still finish and store its result. The maximum stored result is 64 MiB. Storage failures are reported in `storageError` alongside the known outcome.
