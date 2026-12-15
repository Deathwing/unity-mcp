// WaitTools — `wait_for`: server-side condition waiting (plan R2-B).
//
// Replaces the client poll loop ("read via run_command, sleep, repeat") with
// one call that polls a member on the editor's main thread and can act in
// the very frame the condition first holds (capture / pause).
//
// Execution model
//   wait (sync)  : the handler returns Task<object>. The loop is
//                  { PollOnce on the main thread → terminal? break →
//                    await Task.Delay(min(interval, remaining)) }. Each
//                  continuation resumes on Unity's main-thread
//                  SynchronizationContext, and between polls MCPServer
//                  drains other tool calls, so "mutate then wait" works even
//                  synchronously. McpCancellation.Token is observed every
//                  iteration → unity_cancel resolves the wait `canceled`.
//   wait (async) : the job is registered, the same loop is started
//                  unawaited (exception-guarded) and {waitId, state:pending}
//                  returns at once — unless the first poll (which runs
//                  synchronously inside the handler) was already terminal.
//   status/cancel/list operate on WaitRegistry.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using UnityEngine;

namespace UnityMCP
{
    internal static class WaitTools
    {
        public const double DefaultTimeoutSeconds = 30;
        /// <summary>Sync cap: the bridge's absolute per-call deadline is 600 s; leave headroom.</summary>
        public const double SyncMaxTimeoutSeconds = 540;
        public const double AsyncMaxTimeoutSeconds = 3600;
        public const int DefaultPollIntervalMs = 100;
        public const int MinPollIntervalMs = 16;
        public const int MaxPollIntervalMs = 5000;
        private const int ProgressEveryPolls = 10;

        private const string ConditionSchema = @"{
  ""type"": ""object"",
  ""required"": [""member""],
  ""properties"": {
    ""member"": { ""type"": ""string"", ""description"": ""Dotted member path: a fully-qualified STATIC path without target/findType (e.g. 'UnityEngine.Time.frameCount'), else INSTANCE members from that object (e.g. 'transform.position.y'). Public fields/properties unless includeNonPublic; no methods or indexers."" },
    ""includeNonPublic"": { ""type"": ""boolean"", ""description"": ""Also observe non-public fields/properties (e.g. 'm_State'). Default false."" },
    ""target"": { ""type"": [""object"", ""string""], ""description"": ""Object handle to read instance members from, re-resolved every poll: globalId, '/Root/Child' path, instance id, asset guid, 'Assets/…' path or GameObject name, or an object below. Not with findType."", ""properties"": { ""globalId"": { ""type"": ""string"" }, ""instanceId"": { ""type"": [""number"", ""string""] }, ""hierarchyPath"": { ""type"": ""string"" }, ""assetPath"": { ""type"": ""string"" }, ""guid"": { ""type"": ""string"" }, ""name"": { ""type"": ""string"" } } },
    ""findType"": { ""type"": ""string"", ""description"": ""Fully-qualified UnityEngine.Object type; the member walks from a LIVE instance (scene instances first, lowest instance id). Not with target."" },
    ""op"": { ""type"": ""string"", ""enum"": [""equals"", ""notEquals"", ""greaterThan"", ""lessThan"", ""contains"", ""changed""], ""description"": ""Default equals. changed = met on the first change from the initial value (no value needed)."" },
    ""value"": { ""description"": ""Operand, coerced to the member's type (enums by name or number); explicit null waits until destroyed/null. Required except for changed."" }
  }
}";

        private const string OnMetSchema = @"{
  ""type"": ""object"",
  ""description"": ""Follow-up in the same frame the condition first holds; a failure is reported as onMetError while state stays met."",
  ""properties"": {
    ""capture"": { ""type"": ""object"", ""description"": ""Screenshot with the camera_capture arguments; the result lands under `capture`."", ""properties"": { ""view"": { ""type"": ""string"", ""enum"": [""scene"", ""game""] }, ""source"": { ""type"": ""string"", ""enum"": [""camera"", ""screen""] }, ""outputPath"": { ""type"": ""string"" }, ""width"": { ""type"": ""number"" }, ""height"": { ""type"": ""number"" }, ""includeInlineImage"": { ""type"": ""boolean"" }, ""maxResolution"": { ""type"": ""number"" } } },
    ""pause"": { ""type"": ""boolean"", ""description"": ""Pause play mode on that frame."" },
    ""stopRecording"": { ""type"": ""string"", ""description"": ""recordingId of an active record session: mark and capture the next frame, then stop it. Not with pause."" }
  }
}";

        [MCPTool("wait_for", ReadOnly = true, Tags = new[] { "wait" },
            Description = "Wait for a live member condition. onMet can capture or pause on the matching frame. Use async:true for status and cancel by waitId. Missing objects fail unless tolerateMissing:true. Reload or Play Mode exit can interrupt a wait.",
            Details = "Wait server-side until a member condition holds (e.g. 'UnityEditor.EditorApplication.isPlaying equals false', 'transform.position.y lessThan 0'), polling on the editor main thread. It replaces client-side read/sleep loops, and onMet captures, pauses or stops a recording in the SAME frame. A sync wait stays open up to timeoutSeconds (max 540) while other calls still run; async:true returns a waitId at once (up to 3600 s) for status / cancel. Result state: pending|met|timedOut|interrupted|canceled|failed|not_found. Resolution failures fail fast unless tolerateMissing:true (spawn waits). A domain reload or leaving play mode resolves active waits as interrupted, except a wait the exit itself satisfies (isPlaying equals false), which reports met." + "\n\n" +
                "Wait server-side until a member condition holds (e.g. 'UnityEditor.EditorApplication.isPlaying equals false', 'MatchManager.Instance.State equals Ended', 'transform.position.y lessThan 0'), polling on the editor main thread — replaces client-side read/sleep loops and can capture a screenshot or pause in the SAME frame the condition first holds (onMet). action wait (default): sync — the call stays open (heartbeats) up to timeoutSeconds (max 540) while other tool calls still run between polls; async:true returns a waitId at once (timeouts up to 3600 s) — use it for long waits and poll action status / cancel with waitId; list shows all known waits. Result: {state: pending|met|timedOut|interrupted|canceled|failed|not_found, met, timedOut, member, op, value (last observed), initialValue, elapsedMs, framesObserved, note?, error?, onMetError?, capture?, recording?, history?, waitId?}. Resolution failures fail fast (state failed) unless tolerateMissing:true (retry 'not found yet' until timeout — spawn waits). A domain reload resolves active waits as interrupted; exiting play mode does too, except a wait the exit itself satisfies (EditorApplication.isPlaying / isPlayingOrWillChangePlaymode equals false), which reports met once edit mode is entered; entering play mode interrupts nothing. condition.member: Dotted member path. Without target/findType it is a fully-qualified STATIC path (e.g. 'UnityEditor.EditorApplication.isPlaying', 'UnityEngine.Time.frameCount'). With target/findType it walks INSTANCE members from that object (e.g. 'transform.position.y', 'State', 'Health.Current'). Public readable fields/properties only unless includeNonPublic is true; methods and indexers are refused. condition.includeNonPublic: Opt-in: also observe non-public fields/properties (base-class privates included), e.g. member 'm_State' on a script. Default false. condition.target: Object to read instance members from, re-resolved every poll (it may appear mid-wait; combine with tolerateMissing). The same handle every tool accepts: a string ('GlobalObjectId_V1-…' globalId, '/Root/Child' hierarchy path, instance id, asset guid, 'Assets/…' path, or a GameObject name — inactive objects included) or an object {globalId | instanceId | hierarchyPath | assetPath | guid | name}. Mutually exclusive with findType. condition.findType: Fully-qualified UnityEngine.Object type name (e.g. 'MyGame.BossController'); the member walks from a LIVE instance. Persistent assets and hidden editor objects are excluded, scene instances are preferred, the lowest instance id wins deterministically (a `note` reports ambiguity). Bound once until destroyed. Mutually exclusive with target. condition.op: Default equals. equals/notEquals compare at float precision when either side is a float; greaterThan/lessThan need numbers/strings/enums/IComparable; contains matches a substring of a string member (ordinal, case-sensitive) or an element of a collection of strings; changed = met on the first change from the initially observed value (value-like members: primitives, enums, strings; reference contents are not tracked) and needs no value. condition.value: Comparison operand: number, string, boolean, or an explicit null ('wait until destroyed/null' = op equals + value null). Coerced to the member's type; enums by name (case-insensitive) or number. Required for every op except changed. onMet: Follow-up executed in the same frame the condition first holds. A failing follow-up is reported as onMetError while state stays met. onMet.capture: Screenshot with the camera_capture arguments: view (scene|game), source (camera|screen — screen needs play mode and view game), outputPath, width, height, includeInlineImage, maxResolution. Result lands under `capture`. onMet.pause: Pause play mode on the frame the condition holds (no-op outside play mode). onMet.stopRecording: recordingId of an active `record` session: the next rendered frame is captured with a 'wait_for met' mark, then the recording stops (summary under `recording`; call record stop for the contact sheet). Do not combine with pause (a paused game renders no further frame; the recording then stops after 1 s without it). tolerateMissing: the last transient error is attached on timeout; permanent failures (malformed path, unknown static type/member, private member without condition.includeNonPublic, non-UnityEngine.Object findType) and throwing getters still fail immediately.")]
        [MCPParam("action", EnumValues = new[] { "wait", "status", "cancel", "list" }, Description = "wait (default), status (by waitId), cancel (an active wait), list (every known wait).")]
        [MCPParam("condition", Type = "object", JsonSchema = ConditionSchema, Description = "For wait: { member (required), target? | findType?, op? (default equals), value? (required except for changed; explicit null allowed), includeNonPublic? (read private members) }.")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "Maximum seconds to wait (default 30). Sync waits are clamped to 0–540 (the bridge's 600 s deadline), async waits to 0–3600. 0 = evaluate once.")]
        [MCPParam("pollIntervalMs", Type = "number", Description = "Milliseconds between polls (default 100, clamped 16–5000; never longer than the remaining budget).")]
        [MCPParam("tolerateMissing", Type = "boolean", Description = "Retry transient resolution failures (target not found yet, instance not loaded, 'cannot compare yet') until timeout instead of failing fast. Permanent failures and throwing getters still fail at once. Default false.")]
        [MCPParam("async", Type = "boolean", Description = "Return {waitId, state:pending} immediately and keep polling in the background (max 8 active waits); poll with action status, stop with action cancel. Default false.")]
        [MCPParam("onMet", Type = "object", JsonSchema = OnMetSchema, Description = "Same-frame follow-up when the condition holds: {capture?, pause?, stopRecording?: recordingId}.")]
        [MCPParam("returnHistory", Type = "boolean", Description = "Include the observed samples as history: [{value, elapsedMs}] — a ring buffer of the last 200 observations, so the tail near the transition is kept. Default false.")]
        [MCPParam("waitId", Description = "For status / cancel: the id returned by an async wait.")]
        internal static object WaitFor(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action", "wait");
            switch (action)
            {
                case "wait": return StartWait(args);
                case "status": return Status(args);
                case "cancel": return Cancel(args);
                case "list": return ListWaits();
                default:
                    return ToolError.InvalidArgs($"Unknown action '{action}'.", null, "Use wait, status, cancel or list.");
            }
        }

        // ─── wait ─────────────────────────────────────────────────

        private static object StartWait(Dictionary<string, object> args)
        {
            if (!args.TryGetValue("condition", out var rawCondition) || rawCondition == null)
                return ToolError.InvalidArgs("'condition' is required for action wait.", null,
                    "Pass condition: { member: 'UnityEditor.EditorApplication.isPlaying', op: 'equals', value: true }.");
            if (!(rawCondition is Dictionary<string, object> conditionDict))
                return ToolError.InvalidArgs("'condition' must be an object { member, target?, findType?, op?, value? }.");

            if (!WaitConditionEvaluator.TryParse(conditionDict, out var condition, out var parseError))
                return ToolError.InvalidArgs(parseError, null,
                    "Fix the condition: member is a dotted path; target and findType are mutually exclusive; value is required for every op except changed.");

            var isAsync = ToolRegistry.GetBool(args, "async");

            if (!TryReadNumber(args, "timeoutSeconds", DefaultTimeoutSeconds, out var timeoutSeconds, out var numError))
                return ToolError.InvalidArgs(numError);
            var maxTimeout = isAsync ? AsyncMaxTimeoutSeconds : SyncMaxTimeoutSeconds;
            timeoutSeconds = Clamp(timeoutSeconds, 0, maxTimeout);
            var timeoutMs = (int)Math.Round(timeoutSeconds * 1000.0);

            if (!TryReadNumber(args, "pollIntervalMs", DefaultPollIntervalMs, out var pollInterval, out numError))
                return ToolError.InvalidArgs(numError);
            var pollIntervalMs = (int)Math.Round(Clamp(pollInterval, MinPollIntervalMs, MaxPollIntervalMs));

            var tolerateMissing = ToolRegistry.GetBool(args, "tolerateMissing");
            var returnHistory = ToolRegistry.GetBool(args, "returnHistory");

            if (!TryParseFollowUp(args, out var followUp, out var followUpError))
                return ToolError.InvalidArgs(followUpError);

            var job = new WaitJob(condition, timeoutMs, pollIntervalMs, tolerateMissing, returnHistory, followUp) { IsAsync = isAsync };
            if (!WaitRegistry.TryRegister(job, out var registerError))
                return registerError;

            if (isAsync)
            {
                // First poll happens synchronously inside RunLoopAsync before
                // its first await, so an already-true condition reports `met`
                // right away instead of `pending`.
                FireAndForget(RunLoopAsync(job, CancellationToken.None, reportProgress: false), job);
                return job.ToResult();
            }

            return RunLoopAsync(job, McpCancellation.Token, reportProgress: true);
        }

        /// <summary>
        /// The wait loop. Started on the main thread; every continuation
        /// resumes there (Unity's SynchronizationContext), so PollOnce and the
        /// onMet follow-up always run on the main thread. Never throws.
        /// </summary>
        internal static async Task<object> RunLoopAsync(WaitJob job, CancellationToken ct, bool reportProgress)
        {
            try
            {
                var polls = 0;
                while (true)
                {
                    if (ct.IsCancellationRequested)
                    {
                        job.Resolve(WaitStates.Canceled, "canceled by unity_cancel");
                        break;
                    }

                    if (job.PollOnce()) break;
                    polls++;

                    if (reportProgress && polls % ProgressEveryPolls == 0)
                    {
                        var elapsed = job.ElapsedMs;
                        var pct = job.TimeoutMs > 0 ? Math.Min(1.0, elapsed / (double)job.TimeoutMs) : (double?)null;
                        McpProgress.Report("wait_for",
                            $"{job.Condition.Member} {job.Condition.OpName}{OperandText(job.Condition)} — {elapsed / 1000.0:F1}s of {job.TimeoutMs / 1000.0:F0}s, {job.FramesObserved} polls",
                            pct: pct);
                    }

                    var remaining = job.RemainingMs;
                    var delay = (int)Math.Max(1, Math.Min(job.PollIntervalMs, remaining));
                    await Task.Delay(delay);
                }
            }
            catch (Exception ex)
            {
                job.Resolve(WaitStates.Failed, $"wait loop threw {ex.GetType().Name}: {ex.Message}");
            }

            // Belt and braces: a loop that exits must leave a terminal state.
            if (!job.IsTerminal) job.Resolve(WaitStates.Failed, "wait loop exited without resolving");
            return job.ToResult();
        }

        private static void FireAndForget(Task<object> task, WaitJob job)
        {
            task.ContinueWith(t =>
            {
                var ex = t.Exception?.InnerException ?? t.Exception;
                job.Resolve(WaitStates.Failed, $"background wait threw: {ex?.Message}");
                Debug.LogWarning($"[UnityMCP] wait_for {job.Id} background loop faulted: {ex}");
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        private static string OperandText(WaitCondition c)
        {
            if (c.Op == WaitOp.Changed || !c.HasValue) return "";
            return " " + (WaitConditionEvaluator.ScalarToString(c.Value) ?? "null");
        }

        // ─── status / cancel / list ───────────────────────────────

        private static object Status(Dictionary<string, object> args)
        {
            var id = ToolRegistry.GetString(args, "waitId");
            if (string.IsNullOrEmpty(id))
                return ToolError.InvalidArgs("'waitId' is required for action status.", null, "Use the waitId returned by an async wait, or action list.");
            var job = WaitRegistry.Find(id);
            return job == null ? NotFound(id) : job.ToResult();
        }

        private static object Cancel(Dictionary<string, object> args)
        {
            var id = ToolRegistry.GetString(args, "waitId");
            if (string.IsNullOrEmpty(id))
                return ToolError.InvalidArgs("'waitId' is required for action cancel.", null, "Use the waitId returned by an async wait, or action list.");
            var job = WaitRegistry.Find(id);
            if (job == null) return NotFound(id);
            // A terminal wait keeps its real state: reporting a fake `canceled`
            // would misreport whether the onMet follow-up ran.
            job.Resolve(WaitStates.Canceled, "canceled by request");
            return job.ToResult();
        }

        private static object ListWaits()
        {
            var jobs = WaitRegistry.Snapshot();
            return new Dictionary<string, object>
            {
                { "waits", jobs.Select(j => (object)j.ToSummary()).ToList() },
                { "active", (long)WaitRegistry.ActiveCount },
                { "maxActive", (long)WaitRegistry.MaxActive },
                { "retained", (long)jobs.Count(j => j.IsTerminal) },
                { "maxRetained", (long)WaitRegistry.MaxRetained }
            };
        }

        private static Dictionary<string, object> NotFound(string id) => new Dictionary<string, object>
        {
            { "state", WaitStates.NotFound },
            { "met", false },
            { "timedOut", false },
            { "waitId", id },
            { "error", $"No wait with id '{id}'. Async waits do not survive a domain reload, and only the last {WaitRegistry.MaxRetained} finished waits are retained." }
        };

        // ─── Argument helpers ─────────────────────────────────────

        /// <summary>Parse the `onMet` argument; null when absent. Pure.</summary>
        internal static bool TryParseFollowUp(Dictionary<string, object> args, out WaitFollowUp followUp, out string error)
        {
            followUp = null;
            error = null;
            if (!args.TryGetValue("onMet", out var raw) || raw == null) return true;
            if (!(raw is Dictionary<string, object> dict))
            {
                error = "'onMet' must be an object { capture?: {...}, pause?: bool, stopRecording?: recordingId }.";
                return false;
            }

            var result = new WaitFollowUp { Pause = ToolRegistry.GetBool(dict, "pause") };
            if (dict.TryGetValue("stopRecording", out var rec) && rec != null)
            {
                if (!(rec is string recId) || string.IsNullOrWhiteSpace(recId))
                {
                    error = "'onMet.stopRecording' must be a recordingId string returned by record {action:\"start\"}.";
                    return false;
                }
                result.StopRecording = recId.Trim();
            }
            if (dict.TryGetValue("capture", out var cap) && cap != null)
            {
                if (!(cap is Dictionary<string, object> capDict))
                {
                    error = "'onMet.capture' must be an object with camera_capture arguments (view, source, outputPath, width, height, includeInlineImage, maxResolution).";
                    return false;
                }
                result.Capture = new Dictionary<string, object>(capDict);
            }
            followUp = result.IsEmpty ? null : result;
            return true;
        }

        /// <summary>Read a finite number (double/long/numeric string); NaN/Infinity are rejected.</summary>
        internal static bool TryReadNumber(Dictionary<string, object> args, string key, double fallback, out double value, out string error)
        {
            error = null;
            value = fallback;
            if (!args.TryGetValue(key, out var raw) || raw == null) return true;

            double d;
            switch (raw)
            {
                case double dd: d = dd; break;
                case float ff: d = ff; break;
                case long l: d = l; break;
                case int i: d = i; break;
                case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed): d = parsed; break;
                default:
                    error = $"'{key}' must be a number (got {raw.GetType().Name}).";
                    return false;
            }
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                error = $"'{key}' must be a finite number (got {d.ToString(CultureInfo.InvariantCulture)}).";
                return false;
            }
            value = d;
            return true;
        }

        private static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);
    }
}

#endif
