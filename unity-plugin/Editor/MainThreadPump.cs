// MainThreadPump — focus-independent main-thread work dispatcher.
//
// EditorApplication.update is throttled (or paused) while the Unity Editor is
// unfocused, which makes queued tool calls lag by seconds. This pump runs a
// System.Threading.Timer (independent of editor focus) that, whenever work is
// pending, posts a drain onto the main-thread SynchronizationContext and nudges
// the editor loop via EditorApplication.QueuePlayerLoopUpdate().
//
// Crucially, posting to the SynchronizationContext alone is NOT enough: the
// posted callback only runs when the editor loop ticks, and on Windows an
// unfocused editor can stop ticking entirely. EditorWaker.Wake() breaks that
// deadlock by posting a WM_NULL message to the editor's main window from the
// timer thread, which wakes the OS message loop and forces a tick.
//
// Pattern adopted from Unity's own AI Assistant MCP bridge (MainThreadCommandPump),
// extended with the native message-loop wake. The wake is the IGNITION for a
// loop that stopped; EditorAutoTick (SignalTick) is the cross-platform SUSTAIN
// that keeps the loop at full rate while work is pending — this pump arms it.

#if UNITY_EDITOR

using System;
using System.Threading;

using UnityEditor;

namespace UnityMCP
{
    /// <summary>
    /// Wakes the Unity Editor's OS message loop from any thread, forcing an
    /// editor tick even while the window is unfocused/backgrounded.
    /// </summary>
    internal static class EditorWaker
    {
#if UNITY_EDITOR_WIN
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_NULL = 0x0000;
        private static IntPtr _hwnd;

        public static void Wake()
        {
            try
            {
                var h = _hwnd;
                if (h == IntPtr.Zero)
                {
                    using var proc = System.Diagnostics.Process.GetCurrentProcess();
                    h = proc.MainWindowHandle;
                    _hwnd = h;
                }
                if (h != IntPtr.Zero)
                    PostMessage(h, WM_NULL, IntPtr.Zero, IntPtr.Zero);
            }
            catch { /* never throw on the timer thread */ }
        }
#else
        // On macOS/Linux the unfocused editor keeps ticking (throttled), so the
        // SynchronizationContext post is processed without an explicit wake.
        public static void Wake() { }
#endif
    }

    internal sealed class MainThreadPump : IDisposable
    {
        private const int DefaultIntervalMs = 100;
        // A posted drain not executing for this long (while work is pending)
        // means the main thread is blocked — modal dialog, hung import, etc.
        private const int StallThresholdMs = 5000;

        private readonly Timer _timer;
        private readonly Func<bool> _hasPendingWork;
        private readonly Func<bool> _hasStallRelevantWork;
        private readonly Func<long, BusyVerdict> _classify;
        private readonly Func<int> _clock;
        private readonly Action _drain;
        private readonly SynchronizationContext _mainContext;

        // 1 while a drain has been posted but not yet executed — prevents
        // stacking multiple posts when the main thread is busy.
        private int _postPending;
        // Environment.TickCount when the currently-pending drain was posted;
        // read by the timer thread for stall detection.
        private int _postTick;
        private bool _stallLogged;
        private bool _disposed;

        /// <param name="hasPendingWork">Anything that needs the main thread soon: drives the wake.</param>
        /// <param name="hasStallRelevantWork">Queued tool calls and real waits — the only work whose
        /// undrained post may be reported as a stall (housekeeping such as job resume or handshake
        /// metadata never is). Null = same as <paramref name="hasPendingWork"/>.</param>
        /// <param name="classify">Known work for a main thread unresponsive for N ms (EditorBusy.Current by default).</param>
        internal MainThreadPump(SynchronizationContext mainContext, Func<bool> hasPendingWork, Action drain, int intervalMs = DefaultIntervalMs,
            Func<bool> hasStallRelevantWork = null, Func<long, BusyVerdict> classify = null, bool startTimer = true, Func<int> clock = null)
        {
            _mainContext = mainContext ?? throw new ArgumentNullException(nameof(mainContext));
            _hasPendingWork = hasPendingWork ?? throw new ArgumentNullException(nameof(hasPendingWork));
            _hasStallRelevantWork = hasStallRelevantWork ?? hasPendingWork;
            _classify = classify ?? EditorBusy.Current;
            _clock = clock ?? (() => Environment.TickCount);
            _drain = drain ?? throw new ArgumentNullException(nameof(drain));
            if (startTimer) _timer = new Timer(Tick, null, intervalMs, intervalMs);
        }

        private void Tick(object _)
        {
            // Tests drive their own pump and assert on EditorHealth: the timer-driven one stays out of the way.
            if (Volatile.Read(ref s_TimerPumpsSuppressed) > 0) return;
            TickOnce();
        }

        private static int s_TimerPumpsSuppressed;

        /// <summary>Tests: pause every timer-driven pump (MCPServer's) until disposed.</summary>
        internal static IDisposable SuppressTimerPumpsForTests()
        {
            Interlocked.Increment(ref s_TimerPumpsSuppressed);
            return new ResumeTimerPumps();
        }

        private sealed class ResumeTimerPumps : IDisposable
        {
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Decrement(ref s_TimerPumpsSuppressed);
            }
        }

        /// <summary>One pump pass (the timer's callback; tests drive it directly).</summary>
        internal void TickOnce()
        {
            if (_disposed) return;

            try
            {
                if (!_hasPendingWork())
                {
                    ClearStall();
                    return;
                }

                // Always wake the message loop while work is pending — even if
                // a drain post is already queued, the editor may be asleep and
                // needs the kick to process it.
                EditorWaker.Wake();
                // …and once it is awake, keep it ticking at full rate.
                EditorAutoTick.ArmAuto();

                if (Interlocked.CompareExchange(ref _postPending, 1, 0) != 0)
                {
                    // A drain is already posted but hasn't run. If it has been
                    // sitting for longer than the stall threshold, the main
                    // thread is not processing work — known work (an executing
                    // MCP call, a build, a play-mode transition…) or a stall
                    // (modal dialog / hung operation).
                    var blockedMs = (long)unchecked(_clock() - _postTick);
                    if (blockedMs > StallThresholdMs) Judge(blockedMs);
                    return;
                }

                _postTick = _clock();

                _mainContext.Post(__ =>
                {
                    Interlocked.Exchange(ref _postPending, 0);
                    ClearStall();
                    if (_disposed) return;

                    try { _drain(); }
                    catch { /* drain logs its own errors */ }

                    // Follow-up work (compile waits, async tools) lands in the
                    // next few ticks — keep the loop hot a little longer.
                    EditorAutoTick.ArmAuto();

                    // Keep the editor loop spinning so follow-up work (and the
                    // SynchronizationContext queue) is processed promptly even
                    // while the editor window is unfocused.
                    try { EditorApplication.QueuePlayerLoopUpdate(); }
                    catch { }
                }, null);
            }
            catch
            {
                Interlocked.Exchange(ref _postPending, 0);
            }
        }

        private void Judge(long blockedMs)
        {
            // Only housekeeping is waiting (job resume, handshake metadata,
            // persistence): the main thread is busy, but nobody waits on it.
            if (!_hasStallRelevantWork())
            {
                ClearStall();
                return;
            }
            BusyVerdict verdict = null;
            try { verdict = _classify(blockedMs); } catch { }
            if (verdict != null && verdict.Known)
            {
                var changed = EditorHealth.MainThreadStalled || EditorHealth.PumpBusy == null;
                EditorHealth.PumpStallContext = null;
                EditorHealth.PumpBusy = verdict;
                EditorHealth.MainThreadStalled = false;
                _stallLogged = false;
                if (changed) EditorHealth.NotifyChanged();
                return;
            }
            var wasStalled = EditorHealth.MainThreadStalled;
            EditorHealth.PumpBusy = null;
            EditorHealth.PumpStallContext = verdict != null && verdict.Work.Count > 0 ? verdict : null;
            EditorHealth.MainThreadStalled = true;
            if (!wasStalled) EditorHealth.NotifyChanged();
            if (!_stallLogged)
            {
                _stallLogged = true;
                UnityEngine.Debug.LogWarning("[UnityMCP] Editor main thread appears blocked: queued MCP work has not been processed for " + (blockedMs / 1000) + "s. " +
                    (EditorHealth.ModalPresent ? "Cause: " + EditorHealth.Describe()
                        : EditorHealth.PumpStallContext != null ? EditorHealth.PumpStallContext.Summary : "Likely a modal dialog or long synchronous operation."));
            }
        }

        private void ClearStall()
        {
            var changed = EditorHealth.MainThreadStalled || EditorHealth.PumpBusy != null;
            EditorHealth.MainThreadStalled = false;
            EditorHealth.PumpBusy = null;
            EditorHealth.PumpStallContext = null;
            _stallLogged = false;
            if (changed) EditorHealth.NotifyChanged();
        }

        /// <summary>A drain is posted and has not run yet.</summary>
        internal bool PostPending => Volatile.Read(ref _postPending) != 0;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            ClearStall();
        }
    }
}

#endif
