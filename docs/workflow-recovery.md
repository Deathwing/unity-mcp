# Resume a reviewed Editor workflow

A workflow can follow a detached Editor job through compilation and reconnects. Each step is journaled before dispatch. The server follows the original job, records a compact result digest and advances only after confirmation. The caller retains the full plan. A new host needs that same plan to resume.

## Start a plan

Use a fresh workflow name. Call `unity_workflow` with `{"action":"claim","workflow":"island.refresh","owner":"qa","ttlMs":120000}`. Keep the returned token private. Then preview the actual steps.

```json
{
  "action":"preview",
  "workflow":"island.refresh",
  "steps":[
    {"name":"import","tool":"manage_editor","params":{"action":"refresh_assets"}},
    {"name":"clean","tool":"team","params":{"action":"check","actor":"qa"},"expect":{"path":"snapshot.dirtyCount","equals":0}}
  ]
}
```

1. Check the step names, intended project and every parameter. Preview validates the operation list and produces a project-bound `planHash`. Individual tools validate their inputs at execution.
2. Repeat that request with `action:"run"`, the hash, the current `revision` and your claim `token`. Use `waitMs:0` to return after dispatch or allow up to 120,000 ms of polling per call. The default is 10 seconds. Receiving the original submission acknowledgement can take additional time.
3. For `WORKFLOW_PENDING`, pass `action:"resume"` with the same plan, hash, token and the returned revision. If the host restarted, inspect `status` for the latest revision. Renew the lease if needed. A new lease holder can continue from an existing job receipt.
4. After success, release the claim. Use `report` for an offline summary. Use a fresh name for an intentional new run.

A boolean, number, string or null at a dot-separated result path can gate the next step. A missing field fails the check. Jobs marked failed or canceled, tool errors and failed expectations stop the workflow. The journal stores step names, job IDs and result hashes. Avoid credentials in the plan. Unity retains detached parameters and results in its own job store.

## Recovery limits

If compilation begins between journaling a step and calling the bridge, the runner records an `unsent` event and returns `WORKFLOW_PENDING`. Resume with the returned revision. Once submission begins, a lost reply requires reconciliation even if the Editor is ready again.

A domain reload can leave a job temporarily unavailable. The runner waits for a confirmed connection to the same project and follows the original job ID. A restarted Editor can lose job history. An interrupted or missing job, an unacknowledged submission, or an unexpected receipt produces `WORKFLOW_UNCONFIRMED`. Inspect the actual outcome and use [manual resolution](workflow-session.md#recover-after-interruption) before continuing. Cancellation of a wait does not stop work already accepted by Unity. No background scheduler runs after the caller disconnects.

Use a dedicated workflow with 1–16 distinct named steps, together up to 64 KiB. Manual and planned steps cannot be mixed. The Editor must be in ready state for new dispatches. Use a project-scoped host with the current Editor package.

| Tool | Supported operations |
|---|---|
| `manage_editor` | `refresh_assets`, `get_state`, `is_compiling`, `get_project_info`, `get_authoring_root` |
| `manage_asset` | `get_info`, `get_dependencies`, `import`, `copy`, `move`, `find` |
| `manage_input_actions` | `query`, `validate`, `preview`, and `apply` with a previously reviewed asset hash |
| `edit_script` | One explicit edit with the tool's normal parameters |
| `manage_scene` | `get_open_scenes` |
| `navigation` | `agents`, `route` |
| `team` | `check`, `inspect`, `status` |
| `run_tests` | `list` or `run` with `mode:"edit"` and `wait:false`. The runner follows the test run and requires a nonempty all-passed summary. |

Existing per-tool permissions still apply. The plan hash detects changed arguments. It cannot verify external state or replace a tool's own expected revision. Sensitive reservation operations require [synchronous execution](reservations.md).
