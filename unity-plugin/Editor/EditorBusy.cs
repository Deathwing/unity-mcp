// EditorBusy — one answer to "the main thread is not draining: is that KNOWN
// work or a stall?", shared by the main-thread pump, the heartbeat and the
// request relay (they used to each know a different set of exemptions, so a
// detached run_command, a menu runner or a play-mode entry was reported as a
// modal dialog / hung editor).
//
// Evidence is graded:
//   strong — the main thread is inside an MCP call's synchronous section, an
//            executing call reported McpProgress recently, a declared long
//            operation (build, platform switch), compiling / importing, or a
//            play-mode transition (bounded): never a stall while it lasts.
//   weak   — an async MCP call or a detached job waiting to be resumed is in
//            flight, with no proof it holds the main thread: reported as busy
//            with that work named, escalated to stalled after WeakBoundMs
//            (a modal or a hang must still surface).
// Pure (Classify) so the rules are unit-tested; Current() gathers live inputs.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using UnityEditor;

namespace UnityMCP
{
    /// <summary>One piece of work that explains a busy main thread.</summary>
    internal sealed class ActiveWork
    {
        public const string McpTool = "mcp_tool";
        public const string LongOperation = "long_operation";
        public const string PlayModeTransition = "play_mode_transition";
        public const string Compiling = "compiling";
        public const string Importing = "importing";
        public const string DetachedJob = "detached_job";

        public string Kind;
        public string Tool;
        /// <summary>Request id of the call (= its unity_job id).</summary>
        public string JobId;
        public bool Detached;
        public long ElapsedMs;
        /// <summary>executing | resuming | the transition kind.</summary>
        public string State;
        /// <summary>The main thread is inside this call's synchronous section right now.</summary>
        public bool InSyncSection;
        /// <summary>Age of the call's last explicit McpProgress report (-1 = none).</summary>
        public long ProgressAgeMs = -1;
        public Dictionary<string, object> Progress;
        /// <summary>Long-operation label (build, switch_platform…).</summary>
        public string Label;

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object> { { "kind", Kind }, { "elapsedMs", ElapsedMs } };
            if (!string.IsNullOrEmpty(Tool)) d["tool"] = Tool;
            if (!string.IsNullOrEmpty(JobId)) d["jobId"] = JobId;
            if (Kind == McpTool) d["detached"] = Detached;
            if (!string.IsNullOrEmpty(State)) d["state"] = State;
            if (!string.IsNullOrEmpty(Label)) d["label"] = Label;
            if (Progress != null) d["progress"] = Progress;
            return d;
        }

        public string Describe()
        {
            switch (Kind)
            {
                case LongOperation: return $"a {Label} ({EditorBusy.Duration(ElapsedMs)})";
                case Compiling: return "script compilation";
                case Importing: return "an asset import / domain reload";
                case PlayModeTransition:
                    return (State == PlayModeTransitionMarker.Exiting ? "exiting play mode" : "entering play mode") + $" ({EditorBusy.Duration(ElapsedMs)}: domain reload, scene load, game Awake/OnEnable/Start)";
                case DetachedJob:
                    return $"detached job {JobId} ({Tool}, waiting to be picked up again after the domain reload)";
                default:
                    var s = $"{Tool} ({(Detached ? "detached job" : "request")} {JobId}, {EditorBusy.Duration(ElapsedMs)}";
                    if (Progress != null && Progress.TryGetValue("title", out var title) && !string.IsNullOrEmpty(title as string))
                    {
                        s += $", progress '{title}'";
                        if (Progress.TryGetValue("current", out var c) && Progress.TryGetValue("total", out var t))
                            s += $" {Convert.ToString(c, CultureInfo.InvariantCulture)}/{Convert.ToString(t, CultureInfo.InvariantCulture)}";
                    }
                    return s + ")";
            }
        }
    }

    internal enum BusyEvidence { None, Weak, Strong }

    internal sealed class BusyVerdict
    {
        public BusyEvidence Evidence;
        /// <summary>Known work no longer explains how long the main thread has been unresponsive.</summary>
        public bool Escalated;
        public List<ActiveWork> Work = new List<ActiveWork>();
        public long BlockedForMs;

        /// <summary>Busy with known work (not a stall).</summary>
        public bool Known => Evidence != BusyEvidence.None && !Escalated;

        public string WorkText => string.Join("; ", Work.Select(w => w.Describe()));

        /// <summary>The first MCP call or detached job named, for "poll unity_job status &lt;id&gt;" advice.</summary>
        public string PrimaryJobId => Work.FirstOrDefault(w => !string.IsNullOrEmpty(w.JobId))?.JobId;

        public string Summary
        {
            get
            {
                if (Work.Count == 0) return "";
                if (!Escalated)
                    return $"Unity's main thread is busy with known work: {WorkText}. Calls queue behind it and run afterwards; this is not a dialog or a hang.";
                if (Work.All(w => w.Kind == ActiveWork.PlayModeTransition))
                    return $"The play-mode transition has not finished after {EditorBusy.Duration(BlockedForMs)}: {WorkText}. Game code in Awake/OnEnable/Start may be stuck, or a modal window blocks the editor. Check unity_manage_dialog {{action:'get'}}; if it persists, ask the user to look at the Unity Editor.";
                var job = PrimaryJobId;
                return $"The Unity editor main thread has not processed work for {EditorBusy.Duration(BlockedForMs)} while {WorkText} is in flight. Either that work is running long synchronous code, or something else (a modal window, a hang) blocks the editor. " +
                       (job != null ? $"unity_job {{action:'status', jobId:'{job}'}} shows its progress; " : "") +
                       "check unity_manage_dialog {action:'get'}, and if the blockage persists ask the user to look at the Unity Editor.";
            }
        }

        public Dictionary<string, object> ToDict() => new Dictionary<string, object>
        {
            { "evidence", Evidence == BusyEvidence.Strong ? "strong" : Evidence == BusyEvidence.Weak ? "weak" : "none" },
            { "escalated", Escalated },
            { "blockedForMs", BlockedForMs },
            { "summary", Summary },
            { "activeWork", Work.Select(w => (object)w.ToDict()).ToList() }
        };
    }

    internal struct BusyInputs
    {
        public EditorStateSnapshot Snapshot;
        public string LongOperation;
        public long LongOperationMs;
        /// <summary>Executing MCP calls (in flight past the queue).</summary>
        public List<ActiveWork> Calls;
        /// <summary>Detached jobs adopted after a reload and not dispatched yet.</summary>
        public List<ActiveWork> Resuming;
        /// <summary>Recorded play-mode transition (null when none).</summary>
        public string TransitionKind;
        public long TransitionMs;
        /// <summary>How long the main thread has not drained / sampled.</summary>
        public long BlockedForMs;
    }

    internal static class EditorBusy
    {
        /// <summary>Weak evidence explains an unresponsive main thread for this long, then it is a stall again.</summary>
        public const long WeakBoundMs = 30_000;
        /// <summary>A play-mode transition longer than this (with nothing else known) is reported as stalled.</summary>
        public const long TransitionBoundMs = 120_000;
        /// <summary>An explicit McpProgress report younger than this proves the call is alive.</summary>
        public const long ProgressFreshMs = 15_000;

        /// <summary>Executing calls + adopted jobs, wired by MCPServer (null = no server in this domain).</summary>
        public static Func<List<ActiveWork>> GatherCalls;

        public static BusyVerdict Classify(BusyInputs i)
        {
            var v = new BusyVerdict { BlockedForMs = i.BlockedForMs };
            var strong = false;
            var weak = false;
            var transitionExpired = false;

            if (!string.IsNullOrEmpty(i.LongOperation))
            {
                v.Work.Add(new ActiveWork { Kind = ActiveWork.LongOperation, Label = i.LongOperation, ElapsedMs = i.LongOperationMs });
                strong = true;
            }
            if (i.Snapshot.LiveCompilation)
            {
                v.Work.Add(new ActiveWork { Kind = ActiveWork.Compiling });
                strong = true;
            }
            else if (i.Snapshot.Sampled && i.Snapshot.IsUpdating && !i.Snapshot.IsCompiling)
            {
                v.Work.Add(new ActiveWork { Kind = ActiveWork.Importing });
                strong = true;
            }
            if (i.Calls != null)
                foreach (var call in i.Calls)
                {
                    v.Work.Add(call);
                    if (call.InSyncSection || (call.ProgressAgeMs >= 0 && call.ProgressAgeMs < ProgressFreshMs)) strong = true;
                    else weak = true;
                }
            // The marker survives the play-mode domain reload; the snapshot's
            // WillChangePlaymode covers a transition the marker missed.
            var transitionKind = i.TransitionKind;
            var transitionMs = i.TransitionMs;
            if (transitionKind == null && i.Snapshot.Sampled && i.Snapshot.WillChangePlaymode)
            {
                transitionKind = i.Snapshot.IsPlaying ? PlayModeTransitionMarker.Exiting : PlayModeTransitionMarker.Entering;
                transitionMs = Math.Max(i.BlockedForMs, i.Snapshot.AgeMs);
            }
            if (transitionKind != null)
            {
                v.Work.Add(new ActiveWork { Kind = ActiveWork.PlayModeTransition, State = transitionKind, ElapsedMs = transitionMs });
                if (transitionMs < TransitionBoundMs) strong = true;
                else transitionExpired = true;
            }
            if (i.Resuming != null && i.Resuming.Count > 0)
            {
                v.Work.AddRange(i.Resuming);
                weak = true;
            }

            if (strong) v.Evidence = BusyEvidence.Strong;
            else if (weak || transitionExpired)
            {
                v.Evidence = BusyEvidence.Weak;
                v.Escalated = transitionExpired && !weak ? true : i.BlockedForMs > WeakBoundMs;
            }
            return v;
        }

        /// <summary>Live verdict for a main thread unresponsive for <paramref name="blockedForMs"/> (any thread).</summary>
        public static BusyVerdict Current(long blockedForMs)
        {
            List<ActiveWork> work = null;
            try { work = GatherCalls?.Invoke(); } catch { }
            var calls = work?.Where(w => w.Kind != ActiveWork.DetachedJob).ToList();
            var resuming = work?.Where(w => w.Kind == ActiveWork.DetachedJob).ToList();
            var transition = PlayModeTransitionMarker.Current;
            return Classify(new BusyInputs
            {
                Snapshot = EditorStateSampler.Snapshot(),
                LongOperation = LongOperations.Current,
                LongOperationMs = LongOperations.ElapsedMs,
                Calls = calls,
                Resuming = resuming,
                TransitionKind = transition?.Kind,
                TransitionMs = transition?.ElapsedMs ?? 0,
                BlockedForMs = blockedForMs
            });
        }

        public static string Duration(long ms)
        {
            if (ms < 0) ms = 0;
            if (ms < 60_000) return (ms / 1000) + "s";
            return (ms / 60_000) + "m" + ((ms / 1000) % 60).ToString("00", CultureInfo.InvariantCulture) + "s";
        }
    }

    /// <summary>
    /// Records a play-mode transition from ExitingEditMode / ExitingPlayMode
    /// until the editor has settled in the target mode (the first player-loop
    /// frame, with its Start() calls, included). Lives in SessionState so it
    /// survives the play-mode domain reload, and is mirrored into a volatile
    /// field for off-thread readers (SessionState is main-thread only).
    /// </summary>
    [InitializeOnLoad]
    internal static class PlayModeTransitionMarker
    {
        public const string Entering = "entering_play_mode";
        public const string Exiting = "exiting_play_mode";
        private const string KindKey = "UnityMCP.PlayModeTransition.Kind";
        private const string SinceKey = "UnityMCP.PlayModeTransition.SinceUtcTicks";

        internal sealed class Info
        {
            public string Kind;
            public DateTime SinceUtc;
            public long ElapsedMs => (long)(DateTime.UtcNow - SinceUtc).TotalMilliseconds;
        }

        private static volatile Info s_Current;
        private static Tracker s_Tracker;

        /// <summary>Raised (any thread) when a transition starts or ends — the port file is rewritten.</summary>
        public static Action Changed;

        public static Info Current => s_Current;

        static PlayModeTransitionMarker()
        {
            try
            {
                var kind = SessionState.GetString(KindKey, "");
                if (!string.IsNullOrEmpty(kind) && long.TryParse(SessionState.GetString(SinceKey, ""), out var ticks))
                    s_Current = new Info { Kind = kind, SinceUtc = new DateTime(ticks, DateTimeKind.Utc) };
            }
            catch { }
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.update -= Update;
            EditorApplication.update += Update;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode) Begin(Entering);
            else if (change == PlayModeStateChange.ExitingPlayMode) Begin(Exiting);
        }

        private static void Begin(string kind)
        {
            s_Current = new Info { Kind = kind, SinceUtc = DateTime.UtcNow };
            s_Tracker = new Tracker();
            try
            {
                SessionState.SetString(KindKey, kind);
                SessionState.SetString(SinceKey, s_Current.SinceUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            }
            catch { }
            EditorStateSampler.SampleNow();
            Notify();
        }

        private static void Update()
        {
            var current = s_Current;
            if (current == null) return;
            bool done;
            try { done = s_Tracker.Observe(current.Kind, EditorApplication.isPlaying, EditorApplication.isPlayingOrWillChangePlaymode, UnityEngine.Time.frameCount); }
            catch { done = true; }
            if (done) Clear();
        }

        internal static void Clear()
        {
            if (s_Current == null) return;
            s_Current = null;
            s_Tracker = new Tracker();
            try
            {
                SessionState.EraseString(KindKey);
                SessionState.EraseString(SinceKey);
            }
            catch { }
            Notify();
        }

        /// <summary>Tests: set or clear the marker without a real play-mode change.</summary>
        internal static void SetForTests(string kind, DateTime sinceUtc)
        {
            s_Current = kind == null ? null : new Info { Kind = kind, SinceUtc = sinceUtc };
            s_Tracker = new Tracker();
        }

        private static void Notify()
        {
            try { Changed?.Invoke(); } catch { }
        }

        /// <summary>
        /// Pure clear rule, fed once per editor update. The transition is over
        /// two updates after the editor reached the target mode, and (entering
        /// play mode) once the player loop ran a frame there — so the first
        /// frame's Start() calls are covered. A transition that went back
        /// (play-mode entry refused) clears after a few updates.
        /// </summary>
        internal struct Tracker
        {
            private const int UpdatesInTarget = 2;
            private const int MaxUpdatesWithoutFrame = 20;
            private const int AbortUpdates = 8;
            private int _inTarget;
            private int _aborted;
            private int _frameAtTarget;

            public bool Observe(string kind, bool isPlaying, bool isPlayingOrWillChange, int frameCount)
            {
                var inTarget = kind == Entering ? isPlaying && isPlayingOrWillChange : !isPlaying && !isPlayingOrWillChange;
                if (inTarget)
                {
                    _aborted = 0;
                    if (_inTarget++ == 0) _frameAtTarget = frameCount;
                    if (_inTarget < UpdatesInTarget) return false;
                    // Paused on entry: the frame count never moves, so give up waiting for it.
                    return kind != Entering || frameCount > _frameAtTarget || _inTarget >= MaxUpdatesWithoutFrame;
                }
                _inTarget = 0;
                var changing = isPlayingOrWillChange != isPlaying;
                if (changing) { _aborted = 0; return false; }
                return ++_aborted >= AbortUpdates;
            }
        }
    }
}

#endif
