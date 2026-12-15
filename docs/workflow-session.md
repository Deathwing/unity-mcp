# Workflow sessions

For automatic submission and recovery of a sequence of Editor jobs, use a separate workflow name and follow [Resume a reviewed Editor workflow](workflow-recovery.md). This page describes manual steps.

Use `unity_workflow` when multiple local MCP processes share a Unity project and need to agree on who may perform a named task. Each project and case-sensitive workflow name has its own exclusive lease and step history. Agents coordinating the same resource must use the same name. The lease is advisory, so each participant must check it before doing external work.

## Claim and record work

1. Claim the shared resource with `{"action":"claim","workflow":"island.build","owner":"builder","ttlMs":60000}`. Keep the returned bearer token private. The default lease is 60 seconds and the maximum is one hour. Renew before expiration using the same owner and token.
2. Before starting external work, call `begin` with the workflow, token, last observed revision and a new step name. Supply `requires` for dependencies that must already have a completed outcome. Wait for a successful response before performing the work.
3. Call `finish` with the current revision, token, step name, `outcome` of `completed` or `failed` and a brief `evidence` string. A build identifier, test count or project-relative artifact name can help a successor verify the result.
4. Call `release` with the workflow and token. Any started step remains visible for recovery.

Each mutation returns a revision. `status` returns the lease owner, expiry, recorded steps and pending step names. An active workflow can contain up to 64 distinct steps. A failed step keeps its name and history. After investigating a failure, use a distinct name for an intentional new attempt.

## Recover after interruption

After an ambiguous response, inspect `status`. A successful `begin` publishes a started record before the external action, so the record alone cannot establish whether the external action finished. Inspect the actual artifact or Unity state. A successor can take the lease after expiry or release. Use `resolve` with the new token, current revision, step name, verified outcome and evidence. A successor must reconcile the pending step even when using the original owner's display name. A started step blocks new steps until its outcome is known. The server records manual declarations without executing the action.

An update with an obsolete revision returns `REVISION_CONFLICT`. A competing lease returns `CLAIM_HELD`; its owner and expiry are available through `status`. Stop issuing external actions after losing a lease. An external build already in progress may continue independently of the workflow.

## Follow changes and share evidence

Evidence is saved in the project journal verbatim. Keep it free of private paths, credentials and player data. The offline report escapes markup, hides strings matching the 64-hexadecimal-character lease token format (including SHA-256 digests) and displays outcome counts. Review the text before sharing it. Use a short build identifier or abbreviated hash for comparisons.

Call `observe` with `cursor: 0` to read the first page of changes. Each page contains up to 32 events in revision order. Use the returned cursor for the next call. When caught up, set `waitMs` to long-poll for up to 10 seconds. An empty page means the wait elapsed with no new revisions. Expiration takes effect based on wall time. Claim, renewal, release and step mutations create events.

Call `report` with the workflow name to create a standalone HTML snapshot for its current revision. The response includes its absolute path. The report lists each step, the starting and verifying agents, the outcome and escaped evidence. Generate a fresh report after observing additional revisions. Each report has a unique filename.

Storage lives in the project's `Library/UnityMCP/Workflows` directory. Each revision is published by atomically renaming a populated staging directory. A process interrupted before publication may leave an unreferenced staging directory. Only published revisions count. Journal files use generated paths and the server rejects linked directories and multiply-linked journal files. The project filesystem must support atomic same-directory renames and all writers must share this storage. Removing the project's Library data removes workflow history.
