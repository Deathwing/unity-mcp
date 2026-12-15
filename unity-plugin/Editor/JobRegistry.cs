// JobRegistry — detached tool calls ("submit now, fetch the result later").
//
// A tool_call sent with detach:true is queued exactly like a normal call but
// answered immediately with {jobId, state:"queued"}; the real response is
// retained here (memory, 100 records, 1 h) and mirrored to a status file.
// Status and cancel are served on the request thread — no main-thread hop —
// so they answer while the job itself holds the main thread.
//
// Nobody re-sends a detached call after a domain reload (the client already
// has its jobId), so the status file also keeps the call's params. The new
// domain ADOPTS those jobs synchronously in MCPServer's static ctor, before
// the listener opens (AdoptInterrupted): a status poll never sees the bare
// file of a job that is about to be picked up — it reads "reloading"
// (terminal:false, willResume:true). The queued ResumeDetachedJobs then
// dispatches each adopted record under its own id, which gets the same
// treatment as a bridge re-send — a job that never ran runs, a resumable
// tool resumes (a menu-item wait keeps waiting), any other answers
// INTERRUPTED. Only jobs without stored params are reported as "interrupted".
//
// States (JobStates): queued | running | reloading (cut off by a reload, picked
// up again in the next domain) | completed | failed | canceled | interrupted.
// Every description carries terminal:true|false so a caller knows whether the
// operation may still execute. The server (src/job-state.ts) adds two
// host-side states, unreachable (pending) and unknown (terminal), and a next
// poll action to every answer that is not terminal.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityMCP
{
    /// <summary>
    /// Every state a job description can carry. Pending ones may still execute
    /// (terminal:false); terminal ones never change again. Not job states:
    /// ActiveWork's executing / resuming, and the editor states (EditorStates).
    /// </summary>
    internal static class JobStates
    {
        public const string Queued = "queued";
        public const string Running = "running";
        public const string Reloading = "reloading";
        public const string Completed = "completed";
        public const string Failed = "failed";
        public const string Canceled = "canceled";
        public const string Interrupted = "interrupted";

        public static readonly string[] Pending = { Queued, Running, Reloading };
        public static readonly string[] Terminal = { Completed, Failed, Canceled, Interrupted };
        public static readonly string[] All = { Queued, Running, Reloading, Completed, Failed, Canceled, Interrupted };

        public static bool IsTerminal(string state) => state != null && Array.IndexOf(Terminal, state) >= 0;
    }

    internal sealed class JobRecord
    {
        public string Id;
        public string Tool;
        public DateTime SubmittedAtUtc;
        public DateTime? FinishedAtUtc;
        /// <summary>The full response frame JSON once the call finished (null while pending).</summary>
        public string ResponseJson;
        /// <summary>queued | running | reloading | completed | failed | canceled | interrupted.</summary>
        public string State = "queued";
        public Func<bool> IsExecuting;
        /// <summary>Monotonic submission order (timestamps can tie within a tick).</summary>
        public long Sequence;
        /// <summary>The call's params as JSON, kept so the job can be dispatched again after a domain reload (null = not resumable).</summary>
        public string ParamsJson;
        /// <summary>Dispatched again in a new domain after a reload cut it off.</summary>
        public bool Resumed;
        /// <summary>Adopted from the previous domain's status file and not dispatched yet.</summary>
        public bool Adopted;
        /// <summary>unity_job cancel reached it while it ran; never dispatched again after a reload.</summary>
        public bool CancelRequested;
        /// <summary>Dropped from the main-thread queue by a server stop before it ran.</summary>
        public bool NeverRan;
        /// <summary>run_command's await budget ran out while its Task kept running.</summary>
        public bool AwaitTimedOut;
        public long TimedOutAfterMs;
        public DateTime? TimedOutAtUtc;
        // First cancellation of a tracked continuation. Repeating cancel must not renew its wake.
        public DateTime? CleanupWakeStartedAtUtc;
        /// <summary>The timed-out Task is still tracked; its settlement completes the job.</summary>
        public bool ContinuationPending;
        public bool SettledAfterTimeout;
        public Action CancelContinuation;
        public McpProgress.Snapshot Progress;
        public string Note;
    }

    internal static class JobRegistry
    {
        private const int MaxRecords = 100;
        private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
        private const string FilePrefix = "job-";
        // Larger params (e.g. a whole script body) are not kept: such a job is reported as interrupted.
        private const int MaxStoredParamsChars = 256 * 1024;
        private const string ParamsKey = "resumeParams";
        private static readonly object s_Lock = new object();
        private static readonly Dictionary<string, JobRecord> s_Jobs = new Dictionary<string, JobRecord>(StringComparer.Ordinal);
        private static long s_Sequence;
        private static volatile bool s_AdoptionRan;

        /// <summary>How long a timed-out run_command Task stays tracked before the job gives up on it.</summary>
        internal static TimeSpan ContinuationMax = TimeSpan.FromMinutes(30);
        internal static readonly TimeSpan CleanupWakeGrace = TimeSpan.FromSeconds(30);

        private const string InterruptedCleanupNote = "The domain reloaded after cancellation was requested. Cleanup settlement is unknown. Check the state this job changed.";
        private const string ReloadingNote = "The editor is reloading its script domain; this job is picked up again under the same jobId once the new domain is up. Wait for this jobId again (unity_job {action:'wait'}) — do NOT resubmit the call.";
        private const string InterruptedNote = "The editor reloaded its script domain (recompile / play mode) while this job was pending, and the job could not be picked up again, so its result was not tracked. The tool may have partly or fully run: check the state it changes (files, artifacts, read_console) before sending a new call.";

        public static int Count { get { lock (s_Lock) return s_Jobs.Count; } }

        public static JobRecord Submit(string id, string tool, Func<bool> isExecuting, Dictionary<string, object> prms = null, DateTime? submittedAtUtc = null, bool resumed = false)
        {
            var paramsJson = SerializeParams(prms);
            lock (s_Lock)
            {
                if (!s_Jobs.ContainsKey(id) && !MakeRoom()) return null;
                var record = new JobRecord
                {
                    Id = id, Tool = tool, SubmittedAtUtc = submittedAtUtc ?? DateTime.UtcNow, IsExecuting = isExecuting,
                    Sequence = ++s_Sequence, ParamsJson = paramsJson, Resumed = resumed
                };
                s_Jobs[id] = record;
                Persist(record);
                return record;
            }
        }

        private static string SerializeParams(Dictionary<string, object> prms)
        {
            if (prms == null) return null;
            string json;
            try { json = MiniJSON.Serialize(prms); } catch { return null; }
            return json != null && json.Length <= MaxStoredParamsChars ? json : null;
        }

        // ─── Domain-reload adoption ─────────────────────────────────

        /// <summary>
        /// Registers every job an earlier domain left cut off (queued, running,
        /// reloading, or dropped from the queue before it ran) as an in-memory
        /// "reloading" record, so status polls answer from memory before the
        /// queued dispatch runs. Called once per domain, before the listener
        /// opens. Returns the adopted records (each is adopted once; a second
        /// call is a no-op). A job whose cancel was requested before the reload
        /// is never re-dispatched. A running job interrupted during cleanup keeps an unknown cleanup outcome.
        /// </summary>
        public static List<JobRecord> AdoptInterrupted(DateTime nowUtc)
        {
            var adopted = new List<JobRecord>();
            foreach (var stored in StatusFileStore.ReadAll(FilePrefix))
            {
                var id = stored.TryGetValue("jobId", out var j) ? j as string : null;
                if (string.IsNullOrEmpty(id) || !IsCutOff(stored)) continue;
                if (!(stored.TryGetValue("tool", out var t) && t is string tool) || string.IsNullOrEmpty(tool)) continue;
                var submitted = stored.TryGetValue("submittedAt", out var s) && DateTime.TryParse(s as string, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                    ? at.ToUniversalTime() : nowUtc;
                if (nowUtc - submitted > Retention) continue;
                var cancelRequested = stored.TryGetValue("cancelRequested", out var cr) && cr is bool crb && crb;
                var paramsJson = stored.TryGetValue(ParamsKey, out var p) ? p as string : null;
                if (!cancelRequested && (paramsJson == null || !(MiniJSON.Deserialize(paramsJson) is Dictionary<string, object>))) continue;

                lock (s_Lock)
                {
                    if (s_Jobs.ContainsKey(id) || !MakeRoom()) continue;
                    var record = new JobRecord
                    {
                        Id = id, Tool = tool, SubmittedAtUtc = submitted, IsExecuting = () => false, Sequence = ++s_Sequence, Resumed = true,
                        NeverRan = stored.TryGetValue("executed", out var ex) && ex is bool exb && !exb
                    };
                    if (cancelRequested)
                    {
                        record.State = record.NeverRan ? "canceled" : "interrupted";
                        record.CancelRequested = true;
                        record.FinishedAtUtc = nowUtc;
                        record.Note = record.NeverRan ? "Canceled before dispatch." : InterruptedCleanupNote;
                    }
                    else
                    {
                        record.State = "reloading";
                        record.Adopted = true;
                        record.ParamsJson = paramsJson;
                        adopted.Add(record);
                    }
                    s_Jobs[id] = record;
                    Persist(record);
                }
            }
            s_AdoptionRan = true;
            return adopted.OrderBy(r => r.SubmittedAtUtc).ToList();
        }

        /// <summary>Adopted records still waiting for dispatch, oldest first.</summary>
        public static List<JobRecord> TakeAdopted()
        {
            lock (s_Lock)
                return s_Jobs.Values.Where(r => r.Adopted && r.State == "reloading").OrderBy(r => r.SubmittedAtUtc).ToList();
        }

        /// <summary>
        /// Claims an adopted record for dispatch. False when it was canceled,
        /// completed, already claimed, or superseded by a re-sent call under
        /// the same id since adoption — the caller must not dispatch it then.
        /// </summary>
        public static bool TryClaimAdopted(JobRecord record)
        {
            lock (s_Lock)
            {
                if (record == null || !s_Jobs.TryGetValue(record.Id, out var current) || !ReferenceEquals(current, record)) return false;
                if (!record.Adopted || record.State != "reloading" || record.CancelRequested) return false;
                record.Adopted = false;
                return true;
            }
        }

        /// <summary>Cancels an adopted record that has not been dispatched yet (unity_job cancel during the reload window).</summary>
        public static bool CancelAdopted(string id) => CancelAdopted(id, out _);

        /// <inheritdoc cref="CancelAdopted(string)"/>
        public static bool CancelAdopted(string id, out JobRecord canceled)
        {
            canceled = null;
            lock (s_Lock)
            {
                if (!s_Jobs.TryGetValue(id ?? "", out var record) || !record.Adopted || record.State != "reloading") return false;
                canceled = record;
                record.Adopted = false;
                record.CancelRequested = true;
                record.State = "canceled";
                record.FinishedAtUtc = DateTime.UtcNow;
                record.Note = "Canceled before the new domain picked it up again: it did NOT run again after the reload" +
                              (record.NeverRan ? " (and it never started before it)." : ". It may have partly run before the reload: check the state it changes.");
                Persist(record);
                return true;
            }
        }

        /// <summary>The server did not start in this domain: nothing will dispatch the adopted records.</summary>
        public static void AbandonAdopted(string reason)
        {
            lock (s_Lock)
            {
                foreach (var record in s_Jobs.Values.Where(r => r.Adopted && r.State == "reloading").ToList())
                {
                    record.Adopted = false;
                    record.State = "interrupted";
                    record.FinishedAtUtc = DateTime.UtcNow;
                    record.Note = InterruptedNote + (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")");
                    Persist(record);
                }
            }
        }

        /// <summary>Adopted jobs not dispatched yet, for the busy classifier (any thread).</summary>
        public static List<ActiveWork> ResumingWork()
        {
            var now = DateTime.UtcNow;
            lock (s_Lock)
                return s_Jobs.Values.Where(r => r.Adopted && r.State == "reloading")
                    .Select(r => new ActiveWork { Kind = ActiveWork.DetachedJob, State = "resuming", Tool = r.Tool, JobId = r.Id, Detached = true, ElapsedMs = (long)(now - r.SubmittedAtUtc).TotalMilliseconds })
                    .ToList();
        }

        /// <summary>Still pending when its domain unloaded, or dropped from the queue by the unload before it ran.</summary>
        private static bool IsCutOff(Dictionary<string, object> stored)
        {
            var state = stored.TryGetValue("state", out var st) ? st as string : null;
            // "resuming": written by plugin 0.15.x just before dispatch; a reload in between left it there.
            if (state == "queued" || state == "running" || state == "reloading" || state == "resuming") return true;
            // Plugin 0.15.x recorded a queue drop as failed + SERVER_STOPPING (with its params).
            return state == "failed" && stored.TryGetValue("code", out var code) && (code as string) == ToolErrorCodes.ServerStopping
                   && stored.ContainsKey(ParamsKey);
        }

        // ─── Completion / cancel ────────────────────────────────────

        /// <summary>
        /// Records the call's response. <paramref name="serverStopping"/>: the
        /// server is going down (domain reload); a SERVER_STOPPING frame then
        /// means the queue drop cut the job off before it ran, so a job with
        /// stored params stays non-terminal ("reloading") for the next domain.
        /// </summary>
        public static void Complete(string id, string responseJson, bool serverStopping = false)
        {
            lock (s_Lock)
            {
                if (!s_Jobs.TryGetValue(id, out var record)) return;
                // The timed-out Task settled first; its result wins over the TIMEOUT frame.
                if (record.SettledAfterTimeout) return;
                var code = FrameCode(responseJson);
                if (code == ToolErrorCodes.ServerStopping)
                {
                    record.NeverRan = true;
                    // Canceled while queued (MarkCanceled): the queue drop only confirms it never ran.
                    if (record.State == "canceled" && record.CancelRequested && record.ResponseJson == null)
                    {
                        Persist(record);
                        return;
                    }
                    if (serverStopping && record.ParamsJson != null && !record.CancelRequested && record.ResponseJson == null)
                    {
                        record.State = "reloading";
                        Persist(record);
                        return;
                    }
                }
                if (record.ContinuationPending)
                {
                    // This is the TIMEOUT answer of a call whose Task is still
                    // tracked: stay running until it settles (SettleContinuation).
                    record.State = "running";
                    Persist(record);
                    return;
                }
                record.ResponseJson = responseJson;
                record.FinishedAtUtc = DateTime.UtcNow;
                record.State = ClassifyResponse(responseJson);
                Persist(record);
            }
        }

        public static void MarkCanceled(string id)
        {
            lock (s_Lock)
            {
                if (!s_Jobs.TryGetValue(id, out var record) || record.ResponseJson != null) return;
                record.State = "canceled";
                record.CancelRequested = true;
                record.Adopted = false;
                record.FinishedAtUtc = DateTime.UtcNow;
                Persist(record);
            }
        }

        /// <summary>A cooperative cancel reached a running job: remember it so a reload never dispatches it again.</summary>
        public static void MarkCancelRequested(string id)
        {
            lock (s_Lock)
            {
                if (!s_Jobs.TryGetValue(id ?? "", out var record) || record.ResponseJson != null || record.CancelRequested) return;
                record.CancelRequested = true;
                Persist(record);
            }
        }

        // ─── Timed-out run_command continuations ────────────────────

        /// <summary>
        /// The call's await budget ran out while its Task keeps running: keep
        /// the job (or, for a call that was not detached, a new job under the
        /// request id) running until <see cref="SettleContinuation"/>. Such a
        /// job keeps no resume params — a reload kills the Task with the domain.
        /// </summary>
        public static bool TrackContinuation(string id, string tool, long timedOutAfterMs, Action cancel)
        {
            if (string.IsNullOrEmpty(id)) return false;
            lock (s_Lock)
            {
                if (!s_Jobs.TryGetValue(id, out var record) || record.ResponseJson != null)
                {
                    if (record == null && !MakeRoom()) return false;
                    // A call nobody detached: it started (about) one budget ago.
                    record = new JobRecord { Id = id, Tool = tool, SubmittedAtUtc = DateTime.UtcNow.AddMilliseconds(-timedOutAfterMs), Sequence = ++s_Sequence, State = "running" };
                    s_Jobs[id] = record;
                }
                record.CancelRequested |= McpCancellation.IsCancellationRequested;
                record.AwaitTimedOut = true;
                record.TimedOutAfterMs = timedOutAfterMs;
                record.TimedOutAtUtc = DateTime.UtcNow;
                if (record.CancelRequested) record.CleanupWakeStartedAtUtc = record.TimedOutAtUtc;
                record.ContinuationPending = true;
                record.CancelContinuation = cancel;
                record.State = "running";
                record.IsExecuting = null;
                Persist(record);
                return true;
            }
        }

        /// <summary>The timed-out Task settled: record its real outcome.</summary>
        public static void SettleContinuation(string id, string responseJson)
        {
            lock (s_Lock)
            {
                if (!s_Jobs.TryGetValue(id ?? "", out var record) || !record.ContinuationPending) return;
                record.ContinuationPending = false;
                record.CancelContinuation = null;
                record.SettledAfterTimeout = true;
                record.ResponseJson = responseJson;
                record.FinishedAtUtc = DateTime.UtcNow;
                record.State = ClassifyResponse(responseJson);
                Persist(record);
            }
        }

        /// <summary>unity_job cancel on a job whose timed-out Task is still tracked: signal its cooperative token.</summary>
        public static bool TryCancelContinuation(string id)
        {
            Action cancel;
            lock (s_Lock)
            {
                if (!s_Jobs.TryGetValue(id ?? "", out var record) || !record.ContinuationPending) return false;
                cancel = record.CancelContinuation;
                if (!record.CleanupWakeStartedAtUtc.HasValue) record.CleanupWakeStartedAtUtc = DateTime.UtcNow;
                record.CancelRequested = true;
                Persist(record);
            }
            try { cancel?.Invoke(); } catch { }
            return true;
        }

        internal static void RecordProgress(McpProgress.Snapshot report)
        {
            if (report.RequestId == null) return;
            lock (s_Lock)
            {
                if (s_Jobs.TryGetValue(report.RequestId, out var record) && !record.FinishedAtUtc.HasValue
                    && (record.Progress == null || report.Sequence > record.Progress.Sequence))
                    record.Progress = report;
            }
        }

        // Called by the pump timer, without pruning or disk I/O. A canceled job stays observable
        // until it settles, but can force ticks only during the grace period after cancel or progress.
        internal static int CountOwnedContinuations(DateTime nowUtc)
        {
            lock (s_Lock)
            {
                var count = 0;
                foreach (var record in s_Jobs.Values)
                {
                    if (!record.ContinuationPending || !record.TimedOutAtUtc.HasValue) continue;
                    var since = record.TimedOutAtUtc.Value;
                    var limit = ContinuationMax;
                    if (record.CancelRequested)
                    {
                        limit = CleanupWakeGrace;
                        since = record.CleanupWakeStartedAtUtc ?? since;
                        if (record.Progress != null && record.Progress.UpdatedAtUtc > since)
                            since = record.Progress.UpdatedAtUtc;
                    }
                    if (nowUtc - since < limit) count++;
                }
                return count;
            }
        }

        public static bool HasContinuation(string id)
        {
            lock (s_Lock) return s_Jobs.TryGetValue(id ?? "", out var r) && r.ContinuationPending;
        }

        private static void ExpireContinuations(DateTime nowUtc)
        {
            foreach (var record in s_Jobs.Values)
            {
                if (!record.ContinuationPending || record.CancelRequested || !record.TimedOutAtUtc.HasValue || nowUtc - record.TimedOutAtUtc.Value < ContinuationMax) continue;
                record.ContinuationPending = false;
                record.CancelContinuation = null;
                record.ResponseJson = MiniJSON.Serialize(new Dictionary<string, object>
                {
                    { "id", record.Id },
                    { "error", $"The Task was still running {(long)ContinuationMax.TotalMinutes} min after its {record.TimedOutAfterMs} ms await budget ran out; the job stopped tracking it. It may still be running: check the state it changes before sending a new call." },
                    { "code", ToolErrorCodes.Timeout },
                    { "retryable", false }
                });
                record.FinishedAtUtc = nowUtc;
                record.State = "failed";
                record.Note = "Tracking of the timed-out Task stopped; its eventual result is not recorded.";
                Persist(record);
            }
        }

        // ─── Description ────────────────────────────────────────────

        /// <summary>Client-facing description; consults the status file for jobs that predate this domain.</summary>
        public static Dictionary<string, object> Describe(string id)
        {
            JobRecord record;
            lock (s_Lock)
            {
                ExpireContinuations(DateTime.UtcNow);
                s_Jobs.TryGetValue(id ?? "", out record);
                if (record != null) return ToDict(record);
            }
            var stored = StatusFileStore.Read(FilePrefix + (id ?? ""));
            if (stored == null)
                return ToolError.Make("JOB_NOT_FOUND", $"No job with id '{id}'.", "Jobs are kept for one hour; unity_job {action:'list'} shows the known ones.", false);
            return DescribeStored(stored, s_AdoptionRan);
        }

        /// <summary>A status file with no in-memory record: what the client should be told about it.</summary>
        internal static Dictionary<string, object> DescribeStored(Dictionary<string, object> stored, bool adoptionRan)
        {
            var cutOff = IsCutOff(stored);
            var resumable = stored.ContainsKey(ParamsKey);
            stored.Remove(ParamsKey);
            var cancelRequested = stored.TryGetValue("cancelRequested", out var cr) && cr is bool crb && crb;
            if (cutOff)
            {
                if (!adoptionRan && (resumable || cancelRequested))
                {
                    // This domain has not adopted its jobs yet (the static ctor
                    // runs before the listener opens, so this is a narrow window).
                    stored["state"] = "reloading";
                    stored.Remove("code");
                    stored.Remove("error");
                    stored["terminal"] = false;
                    stored["willResume"] = resumable && !cancelRequested;
                    stored["note"] = ReloadingNote;
                    return stored;
                }
                stored["state"] = "interrupted";
                stored["note"] = stored.TryGetValue("awaitTimedOut", out var ato) && ato is bool atob && atob
                    ? "run_command's await budget had run out and its Task was still running when the editor reloaded its script domain; the Task died with that domain, so its final result was never recorded. It may have partly run: check the state it changes before sending a new call."
                    : InterruptedNote;
                if (cancelRequested)
                {
                    stored["cleanupSettled"] = null;
                    stored["note"] = InterruptedCleanupNote;
                }
            }
            var state = stored.TryGetValue("state", out var st) ? st as string : null;
            stored["terminal"] = IsTerminal(state);
            var code = stored.TryGetValue("code", out var c) ? c as string : null;
            if (state == "failed" && (code == ToolErrorCodes.ServerStopping || code == ToolErrorCodes.QueueFull)) stored["executed"] = false;
            return stored;
        }

        public static List<object> List()
        {
            lock (s_Lock)
            {
                Prune();
                return s_Jobs.Values.OrderByDescending(r => r.Sequence).Select(r => (object)ToDict(r, includeResult: false)).ToList();
            }
        }

        private static bool IsTerminal(string state) => JobStates.IsTerminal(state);

        private static Dictionary<string, object> ToDict(JobRecord r, bool includeResult = true)
        {
            var state = r.State;
            if (r.ResponseJson == null && state == "queued" && r.IsExecuting != null)
            {
                try { if (r.IsExecuting()) state = "running"; } catch { }
            }
            var d = new Dictionary<string, object>
            {
                { "jobId", r.Id },
                { "tool", r.Tool },
                { "state", state },
                { "terminal", IsTerminal(state) },
                { "submittedAt", r.SubmittedAtUtc.ToString("o") },
                { "elapsedMs", (long)((r.FinishedAtUtc ?? DateTime.UtcNow) - r.SubmittedAtUtc).TotalMilliseconds }
            };
            if (r.FinishedAtUtc.HasValue) d["finishedAt"] = r.FinishedAtUtc.Value.ToString("o");
            if (r.Resumed) d["resumedAfterDomainReload"] = true;
            if (r.CancelRequested)
            {
                d["cancelRequested"] = true;
                if (state == "interrupted") d["cleanupSettled"] = null;
            }
            if (state == "reloading")
            {
                d["willResume"] = !r.CancelRequested;
                d["note"] = ReloadingNote;
            }
            if (r.AwaitTimedOut)
            {
                d["awaitTimedOut"] = true;
                d["timedOutAfterMs"] = r.TimedOutAfterMs;
                if (r.ContinuationPending)
                    d["note"] = $"The {r.TimedOutAfterMs} ms await budget ran out, but the Task is still running; this job keeps tracking it and records its final result here. Wait for this jobId again (unity_job {{action:'wait'}}) — do NOT re-run the call. unity_job cancel signals McpCancellation.Token to it.";
            }
            if (r.SettledAfterTimeout) d["settledAfterTimeout"] = true;
            if (state == "queued" || state == "running")
                d["progress"] = McpProgress.DescribeJob(r.Progress, DateTime.UtcNow);
            if (r.ResponseJson != null)
            {
                var frame = MiniJSON.Deserialize(r.ResponseJson) as Dictionary<string, object>;
                if (frame != null)
                {
                    if (includeResult && frame.TryGetValue("result", out var result)) d["result"] = result;
                    if (includeResult && frame.TryGetValue("error", out var error)) d["error"] = error;
                    if (frame.TryGetValue("code", out var code))
                    {
                        if (includeResult) d["code"] = code;
                        // Dropped before it ran (queue full, or a stop with no params to resume it).
                        if (code as string == ToolErrorCodes.ServerStopping || code as string == ToolErrorCodes.QueueFull) d["executed"] = false;
                    }
                }
            }
            else if (r.NeverRan) d["executed"] = false;
            if (r.Note != null && !d.ContainsKey("note")) d["note"] = r.Note;
            return d;
        }

        private static string FrameCode(string json)
        {
            try
            {
                return MiniJSON.Deserialize(json) is Dictionary<string, object> frame && !frame.ContainsKey("result") && frame.TryGetValue("code", out var c)
                    ? c as string : null;
            }
            catch { return null; }
        }

        private static string ClassifyResponse(string json)
        {
            try
            {
                var frame = MiniJSON.Deserialize(json) as Dictionary<string, object>;
                if (frame == null) return "completed";
                if (frame.ContainsKey("error")) return "failed";
                if (frame.TryGetValue("result", out var r) && r is Dictionary<string, object> rd)
                {
                    if (rd.TryGetValue("canceled", out var c) && c is bool cb && cb) return "canceled";
                    if (ToolError.IsError(rd, out _)) return "failed";
                }
                return "completed";
            }
            catch { return "completed"; }
        }

        private static void Persist(JobRecord r)
        {
            try
            {
                var data = ToDict(r, includeResult: true);
                data.Remove("terminal");
                data.Remove("willResume");
                // Only while it can still be dispatched again: a finished, canceled
                // or timed-out-and-orphaned job never runs again.
                if (r.ParamsJson != null && r.ResponseJson == null && !r.CancelRequested && !r.AwaitTimedOut && !IsTerminal(r.State))
                    data[ParamsKey] = r.ParamsJson;
                StatusFileStore.Write(FilePrefix + r.Id, data);
            }
            catch { }
        }

        private static void Prune()
        {
            var now = DateTime.UtcNow;
            ExpireContinuations(now);
            var cutoff = now - Retention;
            foreach (var stale in s_Jobs.Values.Where(r => r.FinishedAtUtc.HasValue && r.FinishedAtUtc.Value < cutoff).Select(r => r.Id).ToList())
            {
                s_Jobs.Remove(stale);
                StatusFileStore.Delete(FilePrefix + stale);
            }
        }

        private static bool MakeRoom()
        {
            Prune();
            while (s_Jobs.Count >= MaxRecords)
            {
                var oldest = s_Jobs.Values.Where(r => r.FinishedAtUtc.HasValue).OrderBy(r => r.FinishedAtUtc).FirstOrDefault()
                             ?? s_Jobs.Values.Where(r => !r.CancelRequested).OrderBy(r => r.Sequence).FirstOrDefault();
                // Canceled calls still cleaning up must remain reachable by their original id.
                if (oldest == null) return false;
                s_Jobs.Remove(oldest.Id);
                StatusFileStore.Delete(FilePrefix + oldest.Id);
            }
            return true;
        }

        /// <summary>Tests: forget the in-memory records (a domain reload) — status files stay.</summary>
        internal static void ResetForTests()
        {
            lock (s_Lock) s_Jobs.Clear();
            s_AdoptionRan = false;
        }
    }
}

#endif
