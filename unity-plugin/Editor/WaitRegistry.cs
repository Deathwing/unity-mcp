// WaitRegistry — the bounded table of wait_for jobs, and WaitJob itself.
//
// A WaitJob owns one wait: the condition evaluator, the budget, the observed
// value history and the terminal state. PollOnce() is the single unit of
// work the wait loop (WaitTools) runs on the main thread; it never awaits, so
// an onMet follow-up (capture / pause) executes in the same main-thread
// continuation that observed the condition — no frame can slip in between.
//
// The registry is static and lock-guarded: at most 8 active waits (a 9th is
// refused with TOO_MANY_WAITS), and up to 32 terminal results are retained
// for `status`, pruned oldest-first when a new wait registers. Domain reload
// resolves every active wait as `interrupted`. Exiting play mode does too,
// except a wait the exit itself satisfies (EditorApplication.isPlaying equals
// false and its equivalents): it stays pending and is polled again on
// entering edit mode, so it reports `met` with the observed value. Entering
// play mode interrupts nothing. MCPServer's pump predicate reads HasActiveWaits so an
// unfocused editor keeps ticking while a wait polls.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using UnityEditor;

namespace UnityMCP
{
    /// <summary>Wait states — identical vocabulary to Unity's pipeline package.</summary>
    internal static class WaitStates
    {
        public const string Pending = "pending";
        public const string Met = "met";
        public const string TimedOut = "timedOut";
        public const string Interrupted = "interrupted";
        public const string Canceled = "canceled";
        public const string Failed = "failed";
        public const string NotFound = "not_found";
    }

    /// <summary>Parsed `onMet` follow-up: run in the same continuation that observed the condition.</summary>
    internal sealed class WaitFollowUp
    {
        /// <summary>camera_capture arguments (view/source/outputPath/width/height/includeInlineImage/maxResolution), or null.</summary>
        public Dictionary<string, object> Capture;
        public bool Pause;
        /// <summary>recordingId of a `record` session to stop on the frame the condition holds, or null.</summary>
        public string StopRecording;

        public bool IsEmpty => Capture == null && !Pause && string.IsNullOrEmpty(StopRecording);
    }

    internal sealed class WaitJob
    {
        public const int HistoryCapacity = 200;

        private readonly object _gate = new object();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Queue<Dictionary<string, object>> _history = new Queue<Dictionary<string, object>>();

        public string Id { get; internal set; }
        public bool Registered { get; internal set; }
        public bool IsAsync { get; set; }

        public WaitCondition Condition { get; }
        public WaitConditionEvaluator Evaluator { get; }
        public int TimeoutMs { get; }
        public int PollIntervalMs { get; }
        public bool TolerateMissing { get; }
        public bool ReturnHistory { get; }
        public WaitFollowUp OnMet { get; }

        /// <summary>Capture implementation (ViewTools.CameraCapture); swappable for tests.</summary>
        internal Func<Dictionary<string, object>, object> CaptureFn = ViewTools.CameraCapture;

        public string State { get; private set; } = WaitStates.Pending;
        public string Error { get; private set; }
        public string Note { get; private set; }
        public string OnMetError { get; private set; }
        public object Capture { get; private set; }
        public object Recording { get; private set; }
        public int FramesObserved { get; private set; }
        public bool HasInitial { get; private set; }
        public object InitialValue { get; private set; }
        public bool HasLast { get; private set; }
        public object LastValue { get; private set; }
        /// <summary>Last tolerated resolution/comparison error (surfaced as `error` on a tolerated timeout).</summary>
        public string LastResolutionError { get; private set; }

        private object _initialRaw;
        private bool _missingWhileResolving;
        private long _frozenElapsedMs = -1;

        public WaitJob(WaitCondition condition, int timeoutMs, int pollIntervalMs, bool tolerateMissing, bool returnHistory, WaitFollowUp onMet)
        {
            Condition = condition ?? throw new ArgumentNullException(nameof(condition));
            Evaluator = new WaitConditionEvaluator(condition);
            TimeoutMs = Math.Max(0, timeoutMs);
            PollIntervalMs = Math.Max(1, pollIntervalMs);
            TolerateMissing = tolerateMissing;
            ReturnHistory = returnHistory;
            OnMet = onMet != null && !onMet.IsEmpty ? onMet : null;
        }

        public bool IsTerminal
        {
            get { lock (_gate) return State != WaitStates.Pending; }
        }

        public bool Met => State == WaitStates.Met;
        public bool TimedOut => State == WaitStates.TimedOut;

        /// <summary>Elapsed milliseconds — live while pending, frozen at the terminal transition.</summary>
        public long ElapsedMs
        {
            get { lock (_gate) return _frozenElapsedMs >= 0 ? _frozenElapsedMs : _clock.ElapsedMilliseconds; }
        }

        /// <summary>Milliseconds left in the budget (0 when exhausted).</summary>
        public long RemainingMs => Math.Max(0, TimeoutMs - ElapsedMs);

        /// <summary>
        /// Set when leaving play mode spared this wait because the exit satisfies it; the registry polls it
        /// once more on entering edit mode.
        /// </summary>
        internal bool AwaitsEditMode { get; set; }

        /// <summary>
        /// True when leaving play mode makes the condition hold: it reads the editor's play state
        /// (isPlaying / isPlayingOrWillChangePlaymode), which is false in edit mode, and false meets it
        /// (equals false, notEquals true, changed from an observed true).
        /// </summary>
        public bool SatisfiedByLeavingPlayMode()
        {
            if (!Evaluator.ReadsEditorPlayState())
                return false;

            object initial;
            bool hasInitial;
            lock (_gate)
            {
                initial = _initialRaw;
                hasInitial = HasInitial;
            }

            if (Condition.Op == WaitOp.Changed && !hasInitial)
                return false;

            var cmp = WaitConditionEvaluator.Compare(Condition.Op, false, Condition.Value, initial);
            return cmp.Error == null && cmp.Met;
        }

        // ─── Polling (main thread) ────────────────────────────────

        /// <summary>
        /// Observe the member once and advance the wait. Returns true when the
        /// wait reached a terminal state. Never awaits: the onMet follow-up
        /// runs before returning, in the same continuation.
        /// </summary>
        public bool PollOnce()
        {
            if (IsTerminal) return true;

            WaitObservation obs;
            try { obs = Evaluator.Observe(); }
            catch (Exception ex)
            {
                Resolve(WaitStates.Failed, $"evaluator threw {ex.GetType().Name}: {ex.Message}");
                return true;
            }

            var elapsed = _clock.ElapsedMilliseconds;
            lock (_gate)
            {
                FramesObserved++;
                if (obs.Note != null && Note == null) Note = obs.Note;
            }

            if (!obs.Ok)
            {
                if (obs.Threw || obs.Permanent || !TolerateMissing)
                {
                    ResolveCore(WaitStates.Failed, obs.Error, !obs.Threw && !obs.Permanent && !TolerateMissing);
                    return true;
                }
                lock (_gate) LastResolutionError = obs.Error;
            }
            else
            {
                var safe = WaitConditionEvaluator.ToJsonSafe(obs.Value);
                lock (_gate)
                {
                    LastValue = safe;
                    HasLast = true;
                    if (!HasInitial)
                    {
                        HasInitial = true;
                        _initialRaw = obs.Value;
                        InitialValue = safe;
                    }
                    _history.Enqueue(new Dictionary<string, object> { { "value", safe }, { "elapsedMs", elapsed } });
                    while (_history.Count > HistoryCapacity) _history.Dequeue();
                }

                var cmp = WaitConditionEvaluator.Compare(Condition.Op, obs.Value, Condition.Value, _initialRaw);
                if (cmp.Error != null)
                {
                    if (cmp.Transient && TolerateMissing)
                    {
                        lock (_gate) LastResolutionError = cmp.Error;
                    }
                    else
                    {
                        Resolve(WaitStates.Failed, cmp.Error);
                        return true;
                    }
                }
                else if (cmp.Met)
                {
                    RunFollowUp();
                    Resolve(WaitStates.Met, null);
                    return true;
                }
                else
                {
                    lock (_gate) LastResolutionError = null;
                }
            }

            if (elapsed >= TimeoutMs)
            {
                string lastError;
                lock (_gate) lastError = LastResolutionError;
                Resolve(WaitStates.TimedOut, TolerateMissing ? lastError : null);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Same-frame follow-up: pause first (freeze the state the condition
        /// saw), then capture. Failures land in OnMetError; State stays met.
        /// </summary>
        private void RunFollowUp()
        {
            if (OnMet == null) return;
            var errors = new List<string>();

            if (OnMet.Pause)
            {
                try
                {
                    if (EditorApplication.isPlaying) EditorApplication.isPaused = true;
                }
                catch (Exception ex) { errors.Add("pause: " + ex.Message); }
            }

            if (OnMet.Capture != null)
            {
                try
                {
                    var fn = CaptureFn ?? ViewTools.CameraCapture;
                    var r = fn(new Dictionary<string, object>(OnMet.Capture));
                    if (r is Task)
                        errors.Add("capture would be asynchronous; use source:camera");
                    else if (r is Dictionary<string, object> d)
                    {
                        if (ToolError.IsError(d, out _))
                            errors.Add("capture: " + d["error"]);
                        else
                            lock (_gate) Capture = d;
                    }
                    else if (r != null)
                        lock (_gate) Capture = r;
                    else
                        errors.Add("capture returned no result");
                }
                catch (Exception ex) { errors.Add("capture: " + ex.Message); }
            }

            if (!string.IsNullOrEmpty(OnMet.StopRecording))
            {
                try
                {
                    var r = RecordingRegistry.StopFromWait(OnMet.StopRecording, Id,
                        $"{Condition.Member} {Condition.OpName}" + (Condition.Op != WaitOp.Changed && Condition.HasValue ? " " + (WaitConditionEvaluator.ScalarToString(Condition.Value) ?? "null") : ""));
                    if (ToolError.IsError(r, out _)) errors.Add("stopRecording: " + r["error"]);
                    else lock (_gate) Recording = r;
                }
                catch (Exception ex) { errors.Add("stopRecording: " + ex.Message); }
            }

            if (errors.Count > 0)
                lock (_gate) OnMetError = string.Join("; ", errors);
        }

        // ─── Terminal transition ──────────────────────────────────

        /// <summary>
        /// Move to a terminal state once; later calls are no-ops and return
        /// false (so cancel-after-terminal reports the real state).
        /// </summary>
        public bool Resolve(string state, string error = null) => ResolveCore(state, error, false);

        private bool ResolveCore(string state, string error, bool missingWhileResolving)
        {
            lock (_gate)
            {
                if (State != WaitStates.Pending) return false;
                State = state;
                _missingWhileResolving = missingWhileResolving;
                Error = error;
                _frozenElapsedMs = _clock.ElapsedMilliseconds;
                _clock.Stop();
            }
            if (Registered) WaitRegistry.NotifyTerminal(this);
            return true;
        }

        // ─── Result shape (WaitResult) ────────────────────────────

        public Dictionary<string, object> ToResult()
        {
            lock (_gate)
            {
                var d = new Dictionary<string, object>
                {
                    { "state", State },
                    { "met", State == WaitStates.Met },
                    { "timedOut", State == WaitStates.TimedOut },
                    { "member", Condition.Member },
                    { "op", Condition.OpName }
                };
                if (HasLast) d["value"] = LastValue;
                if (HasInitial) d["initialValue"] = InitialValue;
                d["elapsedMs"] = _frozenElapsedMs >= 0 ? _frozenElapsedMs : _clock.ElapsedMilliseconds;
                d["framesObserved"] = (long)FramesObserved;
                if (!string.IsNullOrEmpty(Note)) d["note"] = Note;
                if (!string.IsNullOrEmpty(Error)) d["error"] = Error;
                if (_missingWhileResolving)
                    d["suggestion"] = "If the target or instance is still loading, set tolerateMissing:true at the top level, alongside condition. Set timeoutSeconds in seconds.";
                if (!string.IsNullOrEmpty(OnMetError)) d["onMetError"] = OnMetError;
                if (Capture != null) d["capture"] = Capture;
                if (Recording != null) d["recording"] = Recording;
                if (ReturnHistory) d["history"] = _history.Select(h => (object)new Dictionary<string, object>(h)).ToList();
                if (Id != null) d["waitId"] = Id;
                return d;
            }
        }

        /// <summary>Compact row for `list`.</summary>
        public Dictionary<string, object> ToSummary()
        {
            lock (_gate)
            {
                return new Dictionary<string, object>
                {
                    { "waitId", Id },
                    { "state", State },
                    { "member", Condition.Member },
                    { "op", Condition.OpName },
                    { "elapsedMs", _frozenElapsedMs >= 0 ? _frozenElapsedMs : _clock.ElapsedMilliseconds },
                    { "async", IsAsync }
                };
            }
        }
    }

    [InitializeOnLoad]
    internal static class WaitRegistry
    {
        public const int MaxActive = 8;
        public const int MaxRetained = 32;
        public const string TooManyWaitsCode = "TOO_MANY_WAITS";

        private static readonly object _lock = new object();
        private static readonly List<WaitJob> _jobs = new List<WaitJob>();
        private static int _active;
        private static int _seq;

        static WaitRegistry()
        {
            AssemblyReloadEvents.beforeAssemblyReload += () => InterruptAll("domain reload");
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        /// <summary>
        /// Leaving play mode interrupts every active wait except those the exit itself satisfies
        /// (<see cref="WaitJob.SatisfiedByLeavingPlayMode"/>): they stay pending and are polled once edit mode
        /// is entered, so they report met with the value observed there instead of `interrupted`.
        /// </summary>
        internal static void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode)
                InterruptAll("exiting play mode", job => job.SatisfiedByLeavingPlayMode());
            else if (change == PlayModeStateChange.EnteredEditMode)
                PollAwaitingEditMode();
        }

        /// <summary>
        /// Poll every wait leaving play mode spared, now that the editor is in edit mode. A wait that still
        /// does not hold keeps polling in its own loop until its budget ends.
        /// </summary>
        private static void PollAwaitingEditMode()
        {
            List<WaitJob> spared;
            lock (_lock)
                spared = _jobs.Where(j => j.AwaitsEditMode && !j.IsTerminal).ToList();

            foreach (var job in spared)
            {
                job.AwaitsEditMode = false;
                try
                {
                    job.PollOnce();
                }
                catch (Exception ex)
                {
                    job.Resolve(WaitStates.Failed, $"poll on entering edit mode threw {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        /// <summary>True while at least one wait is pending (read by MCPServer's pump predicate).</summary>
        public static bool HasActiveWaits => Volatile.Read(ref _active) > 0;

        public static int ActiveCount => Volatile.Read(ref _active);

        /// <summary>
        /// Register a new job: assigns its id, enforces the active cap and
        /// prunes retained terminal results oldest-first beyond MaxRetained.
        /// </summary>
        public static bool TryRegister(WaitJob job, out Dictionary<string, object> error)
        {
            error = null;
            if (job == null) throw new ArgumentNullException(nameof(job));

            lock (_lock)
            {
                if (_active >= MaxActive)
                {
                    var activeIds = _jobs.Where(j => !j.IsTerminal).Select(j => (object)j.Id).ToList();
                    error = ToolError.Make(TooManyWaitsCode,
                        $"Too many active waits ({_active}/{MaxActive}).",
                        "wait_for {action:\"cancel\", waitId} one of the active waits, or let one finish, then retry.",
                        true,
                        new Dictionary<string, object> { { "activeWaits", activeIds }, { "maxActive", (long)MaxActive } });
                    return false;
                }

                PruneLocked();

                job.Id = $"wait-{Interlocked.Increment(ref _seq)}-{Guid.NewGuid().ToString("N").Substring(0, 6)}";
                job.Registered = true;
                _jobs.Add(job);
                _active++;
            }
            return true;
        }

        private static void PruneLocked()
        {
            var terminal = _jobs.Count(j => j.IsTerminal);
            for (var i = 0; i < _jobs.Count && terminal > MaxRetained;)
            {
                if (_jobs[i].IsTerminal)
                {
                    _jobs.RemoveAt(i);
                    terminal--;
                }
                else i++;
            }
        }

        /// <summary>Called by WaitJob.Resolve exactly once per registered job.</summary>
        internal static void NotifyTerminal(WaitJob job)
        {
            lock (_lock)
            {
                if (_active > 0) _active--;
            }
        }

        public static WaitJob Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (_lock) return _jobs.FirstOrDefault(j => string.Equals(j.Id, id, StringComparison.Ordinal));
        }

        public static List<WaitJob> Snapshot()
        {
            lock (_lock) return new List<WaitJob>(_jobs);
        }

        /// <summary>
        /// Resolve every active wait as `interrupted` (domain reload, exiting play mode, tests). A wait
        /// <paramref name="spare"/> accepts stays pending and is marked <see cref="WaitJob.AwaitsEditMode"/>.
        /// </summary>
        internal static void InterruptAll(string reason, Func<WaitJob, bool> spare = null)
        {
            List<WaitJob> active;
            lock (_lock) active = _jobs.Where(j => !j.IsTerminal).ToList();
            foreach (var job in active)
            {
                try
                {
                    if (spare != null && spare(job))
                    {
                        job.AwaitsEditMode = true;
                        continue;
                    }

                    job.Resolve(WaitStates.Interrupted, "interrupted: " + reason);
                }
                catch { /* never let one job block the others */ }
            }
        }

        /// <summary>Drop every job (tests only).</summary>
        internal static void ResetForTests()
        {
            lock (_lock)
            {
                _jobs.Clear();
                _active = 0;
            }
        }
    }
}

#endif
