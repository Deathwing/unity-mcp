// BatchTools — `batch`: transactional multi-tool execution with cross-op
// references. Runs on the main thread in a single turn; every op goes through
// ToolRegistry.Execute (same validation and result shape as standalone), all
// Undo-tracked mutations collapse into one "MCP batch" Undo step, and an
// aborted transactional batch is reverted with Undo.RevertAllDownToGroup.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;

using UnityEditor;

namespace UnityMCP
{
    internal static class BatchTools
    {
        public const int MaxOperations = 200;
        public const long DefaultTimeBudgetMs = 50_000;
        public const long MaxTimeBudgetMs = 3_600_000;

        private sealed class OpRecord
        {
            public BatchOperation Op;
            public BatchOpState State;
            public BatchVerdict Verdict;
            public Dictionary<string, object> Failure; // per-op error fields (error, code, kind?, suggestion?, argProblems?)
            public bool Skipped;
            public bool Executed;
        }

        [MCPTool("batch",
            Destructive = true,
            Tags = new[] { "batch" },
            Description = "Group Editor operations with references. Provide operations [{id?,tool,params?}] and reference earlier results with $id.path. Preview with dryRun. Transactional mode groups Undo and rejects unsupported writes. With transactional:false earlier changes can survive a failure. No nested batches, builds, scripts or Play Mode changes.",
            Details = "Run several editor tools in ONE request, transactionally, with cross-op references. Operations: [{id?, tool, params?}] (tool names from unity_list_tools; local tools such as unity_get_status cannot run in a batch). A string \"$<id-or-index>.<path>\" (or \"$<id-or-index>\") in a later op's params is replaced by that earlier op's result, type preserved; \"$$\" escapes '$'. transactional (default true): every Undo-tracked change collapses into one Undo step and is reverted if an op fails (onError:abort), the time budget runs out or the call is canceled; ops that mutate outside Undo are rejected (not_batchable_transactional: use transactional:false or run them standalone). Some tools are never batchable (run_command, script edits, play mode control, builds, package changes, nested batch …). A failure returns BATCH_FAILED with failedOp; dryRun:true validates names, policy, params and references without mutating. resultFields keeps only the fields you need." + "\n\n" +
                "Run several editor tools in ONE request, transactionally, with cross-op references. Collapses a 'create → add components → wire fields' job into a single call and adds what run_command lacks: rollback. Each operation is {id?, tool, params?} where tool is a tool name from unity_list_tools (a 'unity_' prefix is accepted and stripped; TS-side local tools such as unity_get_status cannot run in a batch). References: any string value anywhere in a later op's params equal to \"$<id-or-index>.<path>\" or \"$<id-or-index>\" is replaced by that earlier op's result — whole value, type preserved (a string instanceId stays a string, an object stays an object); path grammar a.b[3].c; \"$$\" escapes a literal '$'. References are backward-only and never resolve to null (a failed/skipped target or a missing path fails the op). transactional (default true): every op's Undo-tracked mutation collapses into one 'MCP batch' Undo step; if an op fails under onError:abort, the time budget runs out, or the call is canceled, everything applied is reverted (reverted:true) and the remaining ops are skipped. Ops that mutate OUTSIDE Undo (asset moves/copies/deletes/imports, prefab apply/create/create_variant/edit_contents, ScriptableObject create/set, project settings/tags/layers, scene save, material/texture asset writes, Build Settings, captures with outputPath, visual_baseline check, editor prefs, static invoke_member set_value) are rejected by a transactional batch with a structured not_batchable_transactional error — run them with transactional:false or standalone (v1: a curated list). Never batchable: run_command (except history/get/report), invoke_member call, manage_script create/update/delete, edit_script/apply_text_edits, execute_menu_item, manage_editor play/pause/stop/step/refresh_assets/execute_menu_item, manage_build build/switch_platform, manage_packages add/remove, run_tests list/run/cancel, wait_for wait (unless async:true), manage_dialog answer, manage_undo undo/redo, nested batch, screen captures (source:screen / includeUI:true); manage_scene load/create always (they wipe the Undo stack). An op with dryRun:true whose action supports a MutationGate preview is always batchable. An omitted action is classified as the tool's default action, and ops are re-checked against the policy after their $references resolve (an `action` that is a reference is classified by its resolved value). Failure is reported at the top level too: an op failure (rolled back or not) or a policy rejection returns error + code BATCH_FAILED with failedOp {index, id, tool, error, code}; a dry run with valid:false returns code BATCH_INVALID. Reported results: a single op result above 16 KiB and everything past 256 KiB aggregate is replaced by {resultTruncated:true, preview, bytes}; use resultFields to keep only what you need (references still see the full result). dryRun:true validates names, policy, required params and reference topology without mutating anything. Runs in one main-thread turn bounded by timeBudgetMs; per-op progress is reported on the working heartbeat and unity_cancel aborts between ops.")]
        [MCPParam("detach", Type = "boolean", Description = "Run the whole batch as a detached job: returns {jobId, state:'queued', terminal:false, next} immediately; wait for the result with unity_job {action:'wait', jobId}. Use with a large timeBudgetMs.")]
        [MCPParam("operations", Required = true, Type = "array",
            JsonSchema = @"{""type"":""array"",""maxItems"":200,""items"":{""type"":""object"",""properties"":{""id"":{""type"":""string"",""description"":""Optional name for referencing this op's result from later ops ($id.path). Must match ^[A-Za-z_][A-Za-z0-9_-]*$ and be unique.""},""tool"":{""type"":""string"",""description"":""Tool name, e.g. manage_gameobject (unity_ prefix accepted).""},""params"":{""type"":""object"",""description"":""The tool's parameters; string values may be references such as \""$0.instanceId\"".""}},""required"":[""tool""]}}",
            Description = "Ordered list of operations {id?, tool, params?}. Max 200.")]
        [MCPParam("transactional", Type = "boolean", Description = "Group every op into one Undo step and revert all applied ops if the batch aborts (default: true). Forced false by onError:continue. Rejects ops whose mutations Undo cannot revert.")]
        [MCPParam("onError", EnumValues = new[] { "abort", "continue" }, Description = "abort (default): stop at the first failing op (and roll back when transactional). continue: run every op, collecting per-op errors (forces transactional:false).")]
        [MCPParam("dryRun", Type = "boolean", Description = "Validate tool names, policy, required params and reference topology without executing anything (default: false).")]
        [MCPParam("resultFields", Type = "object",
            JsonSchema = @"{""type"":""object"",""description"":""Per-op result projection: map of op id-or-index → array of result field paths to keep (same a.b[3].c grammar as references). An invalid path is reported as invalidResultFields inside the projection and never fails the op."",""additionalProperties"":{""type"":""array"",""items"":{""type"":""string""}}}",
            Description = "Per-op result projection: {\"<id-or-index>\": [\"instanceId\", \"components[0].type\"]}. Keeps the response small; references still resolve against the full result.")]
        [MCPParam("disabledTools", Type = "array", ItemType = "string", Description = "Tool names (unity_ prefix optional) that ops may not call — the MCP server passes its UNITY_MCP_DISABLED_TOOLS denylist here; the editor's own UNITY_MCP_DISABLED_TOOLS env var is honoured too. A comma-separated string is accepted.")]
        [MCPParam("timeBudgetMs", Type = "number", Description = "Cooperative time budget for the whole batch in milliseconds (default 50000, max 3600000). Checked before each op after the first; when exhausted the remaining ops are skipped, error is 'batch time budget exceeded' and a transactional batch rolls back.")]
        internal static object Batch(Dictionary<string, object> args)
        {
            var sw = Stopwatch.StartNew();

            // ── Options ──────────────────────────────────────────────
            var onError = ToolRegistry.GetString(args, "onError", "abort").ToLowerInvariant();
            if (onError != "abort" && onError != "continue")
                return ToolError.InvalidArgs($"onError must be 'abort' or 'continue' (got '{onError}').");
            var continueOnError = onError == "continue";
            var transactional = ToolRegistry.GetBool(args, "transactional", true) && !continueOnError;
            var dryRun = ToolRegistry.GetBool(args, "dryRun", false);
            var budget = ToolRegistry.GetLong(args, "timeBudgetMs", DefaultTimeBudgetMs);
            if (budget <= 0) budget = DefaultTimeBudgetMs;
            if (budget > MaxTimeBudgetMs) budget = MaxTimeBudgetMs;

            // ── Parse + structural validation ────────────────────────
            var problems = new List<object>();
            var ops = ParseOperations(args, problems);
            var resultFields = ParseResultFields(args, ops, problems);
            if (problems.Count > 0)
                return ToolError.InvalidArgs("Invalid batch request: " + Summarize(problems), problems,
                    "Fix the listed argProblems and retry; batch {dryRun:true} validates without executing.");

            // ── Records + policy ─────────────────────────────────────
            var disabled = DisabledTools(args);
            var records = new List<OpRecord>(ops.Count);
            var states = new List<BatchOpState>(ops.Count);
            foreach (var op in ops)
            {
                var state = new BatchOpState { Index = op.Index, Id = op.Id, Tool = op.Tool };
                states.Add(state);
                records.Add(new OpRecord
                {
                    Op = op,
                    State = state,
                    Verdict = ClassifyOp(op.Tool, op.Action, op.Params, disabled)
                });
            }

            if (dryRun)
                return DryRun(records, transactional, onError, sw);

            // A transactional batch refuses non-revertible ops up front, as a
            // structured error, before anything runs.
            if (transactional)
            {
                var rejections = new List<object>();
                foreach (var r in records)
                {
                    if (r.Verdict.Class != BatchClass.NotBatchableTransactional) continue;
                    rejections.Add(PolicyProblem(r));
                }
                if (rejections.Count > 0)
                    return ToolError.InvalidArgs(
                        $"{rejections.Count} operation(s) mutate outside the Undo system and cannot run in a transactional batch: " + Summarize(rejections),
                        rejections,
                        "Run the batch with transactional:false (no rollback), or call those tools standalone.");
            }

            // Policy rejections are per-op errors decided before anything runs;
            // under onError:abort nothing is executed at all.
            foreach (var r in records)
                if (!r.Verdict.IsOk && (r.Verdict.Class != BatchClass.NotBatchableTransactional || transactional)) r.Failure = PolicyFailure(r);

            if (!continueOnError)
            {
                var anyRejected = false;
                foreach (var r in records) if (r.Failure != null) { anyRejected = true; break; }
                if (anyRejected)
                {
                    // Report every rejection at once (so they can all be fixed
                    // in one round trip); everything else is skipped, unrun.
                    foreach (var r in records)
                    {
                        if (r.Failure != null) r.State.Status = BatchOpStatus.Failed;
                        else { r.Skipped = true; r.State.Status = BatchOpStatus.Skipped; }
                    }
                    return BuildResult(records, resultFields, 0, false, transactional, onError, null, null, sw, rejectedUpFront: true);
                }
            }

            // ── Execute ──────────────────────────────────────────────
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName("MCP batch");
            var group = Undo.GetCurrentGroup();

            string batchError = null;
            var applied = 0;
            var abort = false;
            var n = records.Count;

            for (int i = 0; i < n; i++)
            {
                var r = records[i];
                var op = r.Op;

                if (i > 0 && sw.ElapsedMilliseconds > budget) { batchError = "batch time budget exceeded"; break; }
                if (McpCancellation.Token.IsCancellationRequested) { batchError = "batch canceled"; break; }

                McpProgress.Report("batch", $"op {i + 1}/{n}: {op.Tool}", i + 1, n);

                if (r.Failure != null)
                {
                    // Policy-rejected under onError:continue — never executed.
                    r.State.Status = BatchOpStatus.Failed;
                    continue;
                }

                var resolved = BatchReferenceResolver.Resolve(op.Params, states, i, out var refError);
                if (refError != null)
                {
                    Fail(r, ToolErrorCodes.InvalidArgs, refError, "Reference an earlier op that succeeded, by its id or 0-based index, with a path that exists in its result.");
                    if (!continueOnError) { abort = true; break; }
                    continue;
                }

                // The up-front verdict saw the raw params: an `action` (or a
                // predicate arg such as outputPath/source/dryRun) given as a
                // "$ref" only gets its real value now. Re-classify on the
                // resolved params and refuse before executing.
                var resolvedParams = resolved as Dictionary<string, object> ?? new Dictionary<string, object>();
                var resolvedAction = resolvedParams.TryGetValue("action", out var ra) && ra != null ? ra.ToString() : null;
                var late = ClassifyOp(op.Tool, resolvedAction, resolvedParams, disabled);
                if (!late.IsOk && (late.Class != BatchClass.NotBatchableTransactional || transactional))
                {
                    r.Verdict = late;
                    r.Failure = PolicyFailure(r, resolvedAction);
                    r.Failure["resolvedAfterReferences"] = true;
                    r.State.Status = BatchOpStatus.Failed;
                    if (!continueOnError) { abort = true; break; }
                    continue;
                }
                if (late.Class == BatchClass.NotBatchableTransactional) r.Verdict = late;

                object result;
                try
                {
                    result = ToolRegistry.Execute(op.Tool, resolvedParams);
                    r.Executed = true;
                }
                catch (OperationCanceledException)
                {
                    r.Executed = true;
                    Fail(r, ToolErrorCodes.ToolException, "canceled while executing", null);
                    batchError = "batch canceled";
                    break;
                }
                catch (Exception ex)
                {
                    r.Executed = true;
                    Fail(r, ToolErrorCodes.ToolException, $"{ex.GetType().Name}: {ex.Message}", null);
                    if (!continueOnError) { abort = true; break; }
                    continue;
                }

                if (result is Task)
                {
                    // Async handler despite the policy table: its continuation
                    // cannot run while the batch holds the main thread. Leave
                    // the task running and fail the op.
                    Fail(r, ToolErrorCodes.NotSupported,
                        $"'{op.Tool}' returned an asynchronous result and cannot run inside a batch (it keeps running detached)",
                        "Call this tool standalone.", "not_batchable");
                    if (!continueOnError) { abort = true; break; }
                    continue;
                }

                if (ToolError.IsError(result, out var code))
                {
                    FailFromEnvelope(r, (Dictionary<string, object>)result, code);
                    if (!continueOnError) { abort = true; break; }
                    continue;
                }

                r.State.Status = BatchOpStatus.Succeeded;
                r.State.Result = result;
                applied++;
            }

            var aborted = abort || batchError != null;
            var reverted = false;
            if (aborted && transactional)
            {
                Undo.RevertAllDownToGroup(group);
                reverted = true;
            }
            else
            {
                Undo.CollapseUndoOperations(group);
            }

            foreach (var r in records)
            {
                if (r.State.Status == BatchOpStatus.Pending)
                {
                    r.Skipped = true;
                    r.State.Status = BatchOpStatus.Skipped;
                }
            }

            return BuildResult(records, resultFields, applied, reverted, transactional, onError, batchError, group, sw);
        }

        // ─── Dry run ─────────────────────────────────────────────────

        private static object DryRun(List<OpRecord> records, bool transactional, string onError, Stopwatch sw)
        {
            var known = new HashSet<string>(ToolRegistry.GetToolNames(), StringComparer.Ordinal);
            var operations = new List<BatchOperation>(records.Count);
            foreach (var r in records) operations.Add(r.Op);
            BatchReferenceResolver.ValidateTopology(operations, out var topologyErrors);

            var results = new List<object>(records.Count);
            var valid = true;
            foreach (var r in records)
            {
                var errors = new List<string>();
                string kind = null;

                if (!known.Contains(r.Op.Tool) && !r.Verdict.IsOk && BatchPolicy.LocalServerTools.Contains(r.Op.Tool))
                {
                    errors.Add(r.Verdict.Reason);
                    kind = r.Verdict.Kind;
                }
                else if (!known.Contains(r.Op.Tool))
                {
                    var s = ToolRegistry.SuggestForUnknownTool(r.Op.Tool);
                    var hint = s.Tool != null ? $" (did you mean {ToolSuggestion.CallText(s.Tool, s.Action)}?)"
                        : s.Candidates.Count > 0 ? " (several tools fit: " + string.Join(", ", s.Candidates.ConvertAll(c => ToolSuggestion.CallText(c.Key, c.Value))) + ")"
                        : "";
                    errors.Add($"Unknown tool: {r.Op.RawTool}" + hint);
                    kind = "unknownTool";
                }
                else
                {
                    if (!r.Verdict.IsOk && (r.Verdict.Class != BatchClass.NotBatchableTransactional || transactional))
                    {
                        errors.Add(PolicyMessage(r));
                        kind = r.Verdict.Kind;
                    }
                    foreach (var p in ToolRegistry.GetParams(r.Op.Tool))
                    {
                        if (p == null || !p.Required) continue;
                        if (!r.Op.Params.TryGetValue(p.Name, out var v) || v == null)
                            errors.Add($"'{p.Name}' is required.");
                    }
                }

                foreach (var t in topologyErrors)
                    if (t.Index == r.Op.Index) errors.Add(t.Message);

                var actionIsReference = r.Op.Action != null && r.Op.Action.StartsWith("$", StringComparison.Ordinal) && !BatchReferenceResolver.IsEscaped(r.Op.Action);

                var entry = new Dictionary<string, object>
                {
                    { "index", r.Op.Index },
                    { "tool", r.Op.Tool },
                    { "success", errors.Count == 0 }
                };
                if (r.Op.Id != null) entry["id"] = r.Op.Id;
                if (errors.Count > 0)
                {
                    entry["error"] = string.Join(" ", errors);
                    if (kind != null) entry["kind"] = kind;
                    if (!r.Verdict.IsOk && kind == r.Verdict.Kind && !string.IsNullOrEmpty(r.Verdict.Suggestion))
                        entry["suggestion"] = r.Verdict.Suggestion;
                    valid = false;
                }
                if (r.Verdict.Class == BatchClass.NotBatchableTransactional && !transactional)
                    entry["revertible"] = false;
                if (actionIsReference)
                    entry["note"] = "action is a $reference: the batch policy is re-checked against its resolved value at run time.";
                results.Add(entry);
            }

            var dry = new Dictionary<string, object>
            {
                { "dryRun", true },
                { "valid", valid },
                { "results", results },
                { "applied", 0 },
                { "reverted", false },
                { "transactional", transactional },
                { "onError", onError },
                { "elapsedMs", sw.ElapsedMilliseconds }
            };
            if (!valid)
            {
                // A top-level string `error` makes the MCP server flag the call
                // isError — an invalid batch must not read as a success.
                var first = FirstFailedEntry(results);
                dry["error"] = "batch dry run found invalid operations" + (first != null ? ": " + DescribeEntry(first) : "");
                dry["code"] = BatchInvalidCode;
                dry["retryable"] = false;
                if (first != null) dry["failedOp"] = first;
            }
            return dry;
        }

        public const string BatchFailedCode = "BATCH_FAILED";
        public const string BatchInvalidCode = "BATCH_INVALID";

        private static Dictionary<string, object> FirstFailedEntry(List<object> results)
        {
            foreach (var o in results)
                if (o is Dictionary<string, object> d && d.TryGetValue("success", out var ok) && ok is bool b && !b &&
                    !(d.TryGetValue("skipped", out var sk) && sk is bool skb && skb))
                {
                    var f = new Dictionary<string, object>();
                    foreach (var key in new[] { "index", "id", "tool", "error", "code", "kind" })
                        if (d.TryGetValue(key, out var v) && v != null) f[key] = v;
                    return f;
                }
            return null;
        }

        private static string DescribeEntry(Dictionary<string, object> e)
        {
            var label = e.TryGetValue("id", out var id) && id != null ? $"{e["index"]} ('{id}')" : $"{e["index"]}";
            return $"op {label} {e["tool"]}: {(e.TryGetValue("error", out var err) ? err : "failed")}";
        }

        // ─── Policy + disabled tools ─────────────────────────────────

        public const string DisabledToolsEnvVar = "UNITY_MCP_DISABLED_TOOLS";

        /// <summary>
        /// Bare tool names an op may not call: the `disabledTools` arg (array or
        /// comma-separated string, passed by the MCP server from its own
        /// UNITY_MCP_DISABLED_TOOLS) ∪ the editor process's UNITY_MCP_DISABLED_TOOLS.
        /// </summary>
        internal static HashSet<string> DisabledTools(Dictionary<string, object> args, string envValue = null, bool readEnv = true)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            void AddList(string csv)
            {
                if (string.IsNullOrEmpty(csv)) return;
                foreach (var part in csv.Split(','))
                {
                    var n = BatchPolicy.NormalizeToolName(part);
                    if (n.Length > 0) set.Add(n);
                }
            }
            if (args != null && args.TryGetValue("disabledTools", out var raw) && raw != null)
            {
                if (raw is List<object> list) foreach (var o in list) AddList(o?.ToString());
                else AddList(raw.ToString());
            }
            if (readEnv)
            {
                try { AddList(envValue ?? Environment.GetEnvironmentVariable(DisabledToolsEnvVar)); }
                catch { /* env not readable: the server-side list still applies */ }
            }
            else AddList(envValue);
            return set;
        }

        private static BatchVerdict ClassifyOp(string tool, string action, Dictionary<string, object> args, HashSet<string> disabled)
        {
            if (ToolDenylist.IsDisabled(tool))
                return new BatchVerdict
                {
                    Class = BatchClass.NotBatchable,
                    KindOverride = "tool_disabled",
                    Reason = $"'{BatchPolicy.NormalizeToolName(tool)}' is disabled by {ToolDenylist.SettingsField} in {ToolDenylist.SettingsDisplayPath}",
                    Suggestion = $"Ask the user to re-enable the tool (remove it from {ToolDenylist.SettingsField} in {ToolDenylist.SettingsDisplayPath}). A batch cannot be used to call disabled tools."
                };
            if (disabled != null && disabled.Count > 0 && disabled.Contains(BatchPolicy.NormalizeToolName(tool)))
                return new BatchVerdict
                {
                    Class = BatchClass.NotBatchable,
                    KindOverride = "tool_disabled",
                    Reason = $"'{BatchPolicy.NormalizeToolName(tool)}' is disabled by {DisabledToolsEnvVar}",
                    Suggestion = "Ask the user to re-enable the tool (remove it from UNITY_MCP_DISABLED_TOOLS) — a batch cannot be used to call disabled tools."
                };
            return BatchPolicy.Classify(tool, action, args);
        }

        // ─── Parsing ─────────────────────────────────────────────────

        private static List<BatchOperation> ParseOperations(Dictionary<string, object> args, List<object> problems)
        {
            var ops = new List<BatchOperation>();
            if (!args.TryGetValue("operations", out var rawOps) || rawOps == null)
            {
                problems.Add(Problem("missingRequired", -1, "operations", "'operations' is required."));
                return ops;
            }
            if (!(rawOps is List<object> list))
            {
                problems.Add(Problem("typeMismatch", -1, "operations", "'operations' must be an array of {id?, tool, params?} objects."));
                return ops;
            }
            if (list.Count == 0)
            {
                problems.Add(Problem("empty", -1, "operations", "'operations' must contain at least one operation."));
                return ops;
            }
            if (list.Count > MaxOperations)
            {
                problems.Add(Problem("tooMany", -1, "operations", $"'operations' has {list.Count} entries; the maximum is {MaxOperations}."));
                return ops;
            }

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                var op = new BatchOperation { Index = i };
                ops.Add(op);
                if (!(list[i] is Dictionary<string, object> entry))
                {
                    problems.Add(Problem("typeMismatch", i, "operations", $"operations[{i}] must be an object {{id?, tool, params?}}."));
                    op.Tool = op.RawTool = "";
                    continue;
                }

                object rawTool = null;
                if (!entry.TryGetValue("tool", out rawTool) || rawTool == null)
                    entry.TryGetValue("command", out rawTool); // reference-design alias
                var toolName = rawTool as string;
                if (string.IsNullOrWhiteSpace(toolName))
                {
                    problems.Add(Problem("missingRequired", i, "tool", $"operations[{i}].tool is required (a tool name such as 'manage_gameobject')."));
                    op.Tool = op.RawTool = "";
                }
                else
                {
                    op.RawTool = toolName.Trim();
                    op.Tool = BatchPolicy.NormalizeToolName(toolName);
                }

                if (entry.TryGetValue("id", out var rawId) && rawId != null)
                {
                    var id = rawId.ToString();
                    if (!BatchReferenceResolver.IsValidId(id))
                        problems.Add(Problem("invalidId", i, "id", $"operations[{i}].id '{id}' is invalid: must match {BatchReferenceResolver.IdPattern}."));
                    else if (!seenIds.Add(id))
                        problems.Add(Problem("duplicateId", i, "id", $"operations[{i}].id '{id}' is not unique."));
                    op.Id = id;
                }

                if (entry.TryGetValue("params", out var rawParams) && rawParams != null)
                {
                    if (rawParams is Dictionary<string, object> p) op.Params = p;
                    else problems.Add(Problem("typeMismatch", i, "params", $"operations[{i}].params must be an object."));
                }
                else if (entry.TryGetValue("parameters", out var rawParameters) && rawParameters is Dictionary<string, object> p2)
                {
                    op.Params = p2;
                }
            }
            return ops;
        }

        /// <summary>resultFields: {"&lt;id-or-index&gt;": ["path", …]} → per-op-index field lists.</summary>
        private static Dictionary<int, List<object>> ParseResultFields(Dictionary<string, object> args, List<BatchOperation> ops, List<object> problems)
        {
            var map = new Dictionary<int, List<object>>();
            if (!args.TryGetValue("resultFields", out var raw) || raw == null) return map;
            if (!(raw is Dictionary<string, object> dict))
            {
                problems.Add(Problem("typeMismatch", -1, "resultFields", "'resultFields' must be an object mapping op id-or-index to an array of field paths."));
                return map;
            }
            foreach (var kv in dict)
            {
                BatchOperation target = null;
                foreach (var op in ops)
                    if (op.Id != null && string.Equals(op.Id, kv.Key, StringComparison.Ordinal)) { target = op; break; }
                if (target == null && int.TryParse(kv.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    foreach (var op in ops)
                        if (op.Index == index) { target = op; break; }
                if (target == null)
                {
                    problems.Add(Problem("unknownResultFieldsKey", -1, "resultFields", $"resultFields key '{kv.Key}' matches no operation id or index."));
                    continue;
                }
                if (!(kv.Value is List<object> fields))
                {
                    problems.Add(Problem("typeMismatch", target.Index, "resultFields", $"resultFields['{kv.Key}'] must be an array of field paths."));
                    continue;
                }
                map[target.Index] = fields;
            }
            return map;
        }

        // ─── Failures ────────────────────────────────────────────────

        private static void Fail(OpRecord r, string code, string message, string suggestion, string kind = null)
        {
            r.State.Status = BatchOpStatus.Failed;
            r.Failure = new Dictionary<string, object>
            {
                { "error", message ?? "" },
                { "code", code ?? ToolErrorCodes.ToolError }
            };
            if (!string.IsNullOrEmpty(suggestion)) r.Failure["suggestion"] = suggestion;
            if (!string.IsNullOrEmpty(kind)) r.Failure["kind"] = kind;
        }

        private static void FailFromEnvelope(OpRecord r, Dictionary<string, object> envelope, string code)
        {
            r.State.Status = BatchOpStatus.Failed;
            r.Failure = new Dictionary<string, object>
            {
                { "error", envelope.TryGetValue("error", out var e) && e != null ? e.ToString() : "" },
                { "code", code ?? ToolErrorCodes.ToolError }
            };
            foreach (var kv in envelope)
            {
                if (kv.Key == "error" || kv.Key == "code") continue;
                r.Failure[kv.Key] = kv.Value; // suggestion, retryable, argProblems, didYouMean, …
            }
        }

        private static string PolicyMessage(OpRecord r, string actionOverride = null)
        {
            var action = actionOverride ?? BatchPolicy.EffectiveAction(r.Op.Tool, r.Op.Action);
            if (r.Verdict.KindOverride == "tool_disabled")
                return $"'{r.Op.Tool}' cannot run: {r.Verdict.Reason}.";
            var what = action != null ? $"{r.Op.Tool} {action}" : r.Op.Tool;
            switch (r.Verdict.Class)
            {
                case BatchClass.UndoStackWipe:
                    return $"'{what}' cannot run inside a batch: {r.Verdict.Reason}.";
                case BatchClass.NotBatchableTransactional:
                    return $"'{what}' cannot run inside a transactional batch: {r.Verdict.Reason}.";
                default:
                    return $"'{what}' is not batchable: {r.Verdict.Reason}.";
            }
        }

        private static Dictionary<string, object> PolicyFailure(OpRecord r, string actionOverride = null)
        {
            var disabled = r.Verdict.Kind == "tool_disabled";
            var f = new Dictionary<string, object>
            {
                { "error", PolicyMessage(r, actionOverride) },
                { "code", disabled ? ToolErrorCodes.ToolDisabled : ToolErrorCodes.InvalidArgs },
                { "kind", r.Verdict.Kind }
            };
            if (disabled) f["retryable"] = false;
            if (!string.IsNullOrEmpty(r.Verdict.Suggestion)) f["suggestion"] = r.Verdict.Suggestion;
            return f;
        }

        private static Dictionary<string, object> PolicyProblem(OpRecord r)
        {
            var p = new Dictionary<string, object>
            {
                { "kind", r.Verdict.Kind },
                { "index", r.Op.Index },
                { "tool", r.Op.Tool },
                { "message", PolicyMessage(r) }
            };
            if (r.Verdict.Kind == "tool_disabled")
            {
                p["code"] = ToolErrorCodes.ToolDisabled;
                p["retryable"] = false;
            }
            if (r.Op.Id != null) p["id"] = r.Op.Id;
            if (r.Op.Action != null) p["action"] = r.Op.Action;
            if (!string.IsNullOrEmpty(r.Verdict.Suggestion)) p["suggestion"] = r.Verdict.Suggestion;
            return p;
        }

        private static Dictionary<string, object> Problem(string kind, int index, string name, string message)
        {
            var p = new Dictionary<string, object> { { "kind", kind }, { "name", name }, { "message", message } };
            if (index >= 0) p["index"] = index;
            return p;
        }

        private static string Summarize(List<object> problems)
        {
            var parts = new List<string>();
            foreach (var p in problems)
                if (p is Dictionary<string, object> d && d.TryGetValue("message", out var m) && m != null) parts.Add(m.ToString());
            return string.Join(" ", parts);
        }

        // ─── Result ──────────────────────────────────────────────────

        private static Dictionary<string, object> BuildResult(
            List<OpRecord> records,
            Dictionary<int, List<object>> resultFields,
            int applied,
            bool reverted,
            bool transactional,
            string onError,
            string batchError,
            int? undoGroup,
            Stopwatch sw,
            bool rejectedUpFront = false)
        {
            var results = new List<object>(records.Count);
            long aggregate = 0;
            foreach (var r in records)
            {
                var entry = new Dictionary<string, object>
                {
                    { "index", r.Op.Index },
                    { "tool", r.Op.Tool }
                };
                if (r.Op.Id != null) entry["id"] = r.Op.Id;

                switch (r.State.Status)
                {
                    case BatchOpStatus.Succeeded:
                    {
                        entry["success"] = true;
                        resultFields.TryGetValue(r.Op.Index, out var fields);
                        var shaped = BatchResultShaper.Shape(r.State.Result, fields, ref aggregate);
                        entry["result"] = shaped.Reported;
                        if (shaped.Truncated) entry["resultTruncated"] = true;
                        break;
                    }
                    case BatchOpStatus.Failed:
                    {
                        entry["success"] = false;
                        if (r.Failure != null)
                            foreach (var kv in r.Failure) entry[kv.Key] = kv.Value;
                        else
                            entry["error"] = "failed";
                        break;
                    }
                    default:
                    {
                        entry["success"] = false;
                        entry["skipped"] = true;
                        break;
                    }
                }
                if (r.Verdict != null && r.Verdict.Class == BatchClass.NotBatchableTransactional && r.State.Status == BatchOpStatus.Succeeded)
                    entry["revertible"] = false;
                results.Add(entry);
            }

            var result = new Dictionary<string, object>
            {
                { "results", results },
                { "applied", applied },
                { "reverted", reverted },
                { "transactional", transactional },
                { "onError", onError },
                { "elapsedMs", sw.ElapsedMilliseconds }
            };
            // A top-level string `error` is what the TS side flags as an MCP
            // isError block: any failed op (even when rolled back, even under
            // onError:continue) must not read as a successful call.
            var failedOp = FirstFailedEntry(results);
            if (batchError != null)
            {
                result["error"] = batchError;
                result["code"] = batchError == "batch canceled" ? "CANCELED" : ToolErrorCodes.Timeout;
                result["retryable"] = true;
                if (failedOp != null) result["failedOp"] = failedOp;
            }
            else if (failedOp != null)
            {
                var failedCount = 0;
                foreach (var r in records) if (r.State.Status == BatchOpStatus.Failed) failedCount++;
                var what = rejectedUpFront
                    ? "batch rejected before running anything"
                    : reverted ? "batch aborted and rolled back" : (onError == "continue" ? $"{failedCount} of {records.Count} batch operation(s) failed" : "batch aborted");
                result["error"] = $"{what} — {DescribeEntry(failedOp)}";
                result["code"] = BatchFailedCode;
                result["retryable"] = false;
                result["failedOp"] = failedOp;
                result["failedCount"] = failedCount;
            }
            if (undoGroup.HasValue) result["undoGroup"] = undoGroup.Value;
            return result;
        }
    }
}

#endif
