// EditorAutoTick — keeps an UNFOCUSED editor ticking with a managed API.
//
// Unity throttles (and on Windows can entirely pause) EditorApplication.update
// when its window is in the background. Two mechanisms cooperate:
//
//   IGNITION — EditorWaker.Wake() (MainThreadPump.cs): a Win32 PostMessage
//   (WM_NULL) from the timer thread that wakes a message loop that has
//   stopped altogether. SignalTick cannot do that: nothing is running to
//   call it. Windows only, kept as-is.
//
//   SUSTAIN — this class: once an update fires, EditorApplication.SignalTick()
//   (internal, resolved by reflection — the same call Unity's own pipeline
//   package uses) schedules the next tick immediately, so compile waits,
//   Task.Delay polling and play-mode transitions run at full rate on every
//   platform instead of the background trickle.
//
// Modes: off; auto (default) — sustain only while MCP work is pending, plus a
// 2 s tail; always — keep the loop hot at `intervalMs` regardless (costs CPU
// like a focused editor; opt in for long unattended runs). The choice persists
// in SessionState so it survives domain reloads within the session.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using UnityEditor;

namespace UnityMCP
{
    internal enum AutoTickMode { Off, Auto, Always }

    /// <summary>Pure timing decision, unit-tested.</summary>
    internal static class AutoTickGate
    {
        public const int MinIntervalMs = 4;
        public const int DefaultIntervalMs = 16;
        public const int AutoTailMs = 2000;

        public static int ClampInterval(int intervalMs) => Math.Max(MinIntervalMs, intervalMs);

        public static bool ShouldTick(long nowMs, AutoTickMode mode, long armedUntilMs, long lastTickMs, int intervalMs)
        {
            if (mode == AutoTickMode.Off) return false;
            if (mode == AutoTickMode.Auto && nowMs >= armedUntilMs) return false;
            return nowMs - lastTickMs >= ClampInterval(intervalMs);
        }

        public static bool TryParseMode(string text, out AutoTickMode mode)
        {
            switch ((text ?? "").Trim().ToLowerInvariant())
            {
                case "off": mode = AutoTickMode.Off; return true;
                case "auto": mode = AutoTickMode.Auto; return true;
                case "always": mode = AutoTickMode.Always; return true;
                default: mode = AutoTickMode.Auto; return false;
            }
        }
    }

    // Each pending tool task (including a detached one) owns a wake until its actual settlement.
    // Swapping this group on server stop isolates completions from an earlier listener.
    internal sealed class AutoTickTasks
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public void Track(Task task)
        {
            if (task.IsCompleted) return;
            Interlocked.Increment(ref _count);
            task.ContinueWith(_ => Interlocked.Decrement(ref _count), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    internal sealed class EditorTickCadence
    {
        private long _start = -1, _last = -1, _windowEnd = -1, _duration, _lastGap;
        private int _firstFrame, _updates, _sampleUpdates, _sampleFrames;
        private bool _playing;

        public void Observe(long now, bool playing, int frame)
        {
            _lastGap = _last < 0 ? 0 : now - _last;
            _last = now;
            if (_start < 0 || playing != _playing || (playing && frame < _firstFrame))
            {
                _start = now;
                _firstFrame = frame;
                _playing = playing;
                _updates = 0;
                _windowEnd = -1;
                return;
            }
            _updates++;
            if (now - _start < 1000) return;
            _duration = now - _start;
            _sampleUpdates = _updates;
            _sampleFrames = playing ? frame - _firstFrame : 0;
            _windowEnd = now;
            _start = now;
            _firstFrame = frame;
            _updates = 0;
        }

        public Dictionary<string, object> Describe(long now)
        {
            var sample = new Dictionary<string, object> { { "playing", _playing }, { "sampleReady", _windowEnd >= 0 } };
            if (_last >= 0)
            {
                sample["lastUpdateAgeMs"] = now - _last;
                sample["lastUpdateGapMs"] = _lastGap;
            }
            if (_windowEnd >= 0)
            {
                sample["sampleAgeMs"] = now - _windowEnd;
                sample["windowMs"] = _duration;
                sample["editorUpdates"] = _sampleUpdates;
                sample["editorUpdatesPerSecond"] = 1000.0 * _sampleUpdates / _duration;
                if (_playing)
                {
                    sample["playFramesAdvanced"] = _sampleFrames;
                    sample["playFramesPerSecond"] = 1000.0 * _sampleFrames / _duration;
                }
            }
            return sample;
        }
    }

    internal static class EditorAutoTick
    {
        private const string ModeKey = "UnityMCP.AutoTick.Mode";
        private const string IntervalKey = "UnityMCP.AutoTick.IntervalMs";

        private static Action s_SignalTick;
        private static bool s_BindAttempted;
        private static volatile bool s_Supported;
        private static volatile AutoTickMode s_Mode = AutoTickMode.Auto;
        private static int s_IntervalMs = AutoTickGate.DefaultIntervalMs;
        private static long s_ArmedUntilMs;
        private static long s_LastTickMs;
        private static long s_TicksSignaled;
        private static bool s_Hooked;
        private static readonly Stopwatch s_Clock = Stopwatch.StartNew();

        private static AutoTickTasks s_Tasks = new AutoTickTasks();
        private static readonly EditorTickCadence s_Cadence = new EditorTickCadence();
        private static long s_DelayQueued = -1, s_DelayFinished = -1, s_DelayLatency;

        public static void Track(Task task)
        {
            if (task.IsCompleted) return;
            Volatile.Read(ref s_Tasks).Track(task);
            if (s_Mode != AutoTickMode.Off) ArmAuto();
        }
        public static void EndTaskTracking() => Interlocked.Exchange(ref s_Tasks, new AutoTickTasks());

        // Called by the timer. A Task waiting for an update has already left the main-thread queue.
        // The timeout response can also settle before its underlying run_command cleanup.
        public static bool NeedsAsyncWake => s_Mode != AutoTickMode.Off &&
            (Volatile.Read(ref s_Tasks).Count > 0 || JobRegistry.CountOwnedContinuations(DateTime.UtcNow) > 0);

        public static AutoTickMode Mode => s_Mode;
        public static int IntervalMs => s_IntervalMs;
        public static bool Supported { get { EnsureBound(); return s_Supported; } }

        /// <summary>Restore the session's choice and hook the update loop. Main thread; called from MCPServer's static ctor after every reload.</summary>
        public static void Restore()
        {
            var storedMode = SessionState.GetString(ModeKey, "");
            if (AutoTickGate.TryParseMode(storedMode, out var mode)) s_Mode = mode;
            s_IntervalMs = AutoTickGate.ClampInterval(SessionState.GetInt(IntervalKey, AutoTickGate.DefaultIntervalMs));
            Hook();
        }

        /// <summary>Change the mode/interval (main thread). Returns the description dictionary.</summary>
        public static Dictionary<string, object> Configure(AutoTickMode mode, int intervalMs, bool persist)
        {
            s_Mode = mode;
            s_IntervalMs = AutoTickGate.ClampInterval(intervalMs);
            if (persist)
            {
                SessionState.SetString(ModeKey, mode.ToString().ToLowerInvariant());
                SessionState.SetInt(IntervalKey, s_IntervalMs);
            }
            Hook();
            var d = Describe();
            d["persisted"] = persist;
            return d;
        }

        /// <summary>Keep the loop hot for a while (any thread) — called by MainThreadPump while MCP work is pending.</summary>
        public static void ArmAuto(int forMs = AutoTickGate.AutoTailMs)
        {
            var until = s_Clock.ElapsedMilliseconds + forMs;
            long current;
            do
            {
                current = Interlocked.Read(ref s_ArmedUntilMs);
                if (until <= current) return; // never shorten an existing arm
            } while (Interlocked.CompareExchange(ref s_ArmedUntilMs, until, current) != current);
        }

        public static Dictionary<string, object> Describe(bool probeDelayCall = false)
        {
            EnsureBound();
            var now = s_Clock.ElapsedMilliseconds;
            var tasks = Volatile.Read(ref s_Tasks).Count;
            var continuations = JobRegistry.CountOwnedContinuations(DateTime.UtcNow);
            var armed = now < Interlocked.Read(ref s_ArmedUntilMs) || tasks > 0 || continuations > 0;
            // One diagnostic callback at a time; no inspection of unrelated project delegates.
            if (probeDelayCall && s_DelayQueued < 0)
            {
                s_DelayQueued = now;
                EditorApplication.delayCall += FinishDelayProbe;
            }
            var delay = new Dictionary<string, object> { { "pending", s_DelayQueued >= 0 } };
            if (s_DelayQueued >= 0) delay["pendingMs"] = now - s_DelayQueued;
            if (s_DelayFinished >= 0)
            {
                delay["lastCompletedAgeMs"] = now - s_DelayFinished;
                delay["lastLatencyMs"] = s_DelayLatency;
            }
            return new Dictionary<string, object>
            {
                { "mode", s_Mode.ToString().ToLowerInvariant() },
                { "intervalMs", s_IntervalMs },
                { "supported", s_Supported },
                { "active", s_Supported && (s_Mode == AutoTickMode.Always || (s_Mode == AutoTickMode.Auto && armed)) },
                { "ticksSignaled", Interlocked.Read(ref s_TicksSignaled) },
                { "awaitedTasks", tasks }, { "timeoutContinuations", continuations },
                { "cadence", s_Cadence.Describe(now) }, { "delayCallProbe", delay }
            };
        }

        private static void FinishDelayProbe()
        {
            s_DelayFinished = s_Clock.ElapsedMilliseconds;
            s_DelayLatency = s_DelayFinished - s_DelayQueued;
            s_DelayQueued = -1;
        }

        private static void Hook()
        {
            if (s_Hooked) return;
            EditorApplication.update -= Pump;
            EditorApplication.update += Pump;
            s_Hooked = true;
        }

        private static void EnsureBound()
        {
            if (s_BindAttempted) return;
            s_BindAttempted = true;
            try
            {
                var method = typeof(EditorApplication).GetMethod("SignalTick",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (method != null && method.GetParameters().Length == 0)
                {
                    s_SignalTick = (Action)Delegate.CreateDelegate(typeof(Action), method);
                    s_Supported = true;
                }
            }
            catch
            {
                s_SignalTick = null;
                s_Supported = false;
            }
        }

        // Main thread, every editor update.
        private static void Pump()
        {
            EnsureBound();
            var now = s_Clock.ElapsedMilliseconds;
            var playing = EditorApplication.isPlaying;
            s_Cadence.Observe(now, playing, playing ? UnityEngine.Time.frameCount : 0);
            if (!s_Supported) return;
            if (!AutoTickGate.ShouldTick(now, s_Mode, Interlocked.Read(ref s_ArmedUntilMs), s_LastTickMs, s_IntervalMs)) return;
            s_LastTickMs = now;
            try
            {
                s_SignalTick();
                Interlocked.Increment(ref s_TicksSignaled);
            }
            catch
            {
                // The internal API changed shape at runtime — stop trying.
                s_Supported = false;
            }
        }
    }
}

#endif
