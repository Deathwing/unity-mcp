// EditorStateSampler — publishes a lock-free snapshot of the editor's main-
// thread state (compiling / updating / playing / compile-failed / settled) so
// off-thread code (port-file writer, handshake, main-thread-free tools) can
// report it truthfully while the main thread itself is busy or blocked.
//
// Also owns the SETTLE LATCH borrowed from Unity's pipeline package: on a cold
// project import the server comes up while the editor is still importing and
// compiling, so main-thread work would only queue and time out. Until the
// editor has been idle once this session, the state is "settling"; the latch
// is one-way and session-scoped (SessionState), so a domain reload mid-session
// never re-arms it.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Threading;

using UnityEditor;

namespace UnityMCP
{
    [InitializeOnLoad]
    internal static class EditorStateSampler
    {
        private const string SettledKey = "UnityMCP.SessionSettled";
        private const double SampleIntervalSeconds = 0.25;

        // Volatile fields: each is written atomically; readers tolerate a mixed
        // snapshot (they need "recent", not "consistent").
        private static volatile bool s_IsCompiling;
        private static volatile bool s_IsUpdating;
        private static volatile bool s_IsPlaying;
        private static volatile bool s_IsPaused;
        private static volatile bool s_WillChange;
        private static volatile bool s_CompileFailed;
        private static volatile bool s_Settled;
        private static volatile bool s_Sampled;
        private static int s_SampledTick;
        private static double s_LastSampleTime = -1;
        private static int s_PlayFrame = -1;
        private static int s_PlayAdvanceTick;
        private static int s_PlaySampleTick;
        private static int s_SameFrameSamples;
        private static volatile bool s_EditorActive = true;
        private static volatile bool s_RunInBackground = true;

        static EditorStateSampler()
        {
            s_Settled = SessionState.GetBool(SettledKey, false);
            EditorApplication.update -= Update;
            EditorApplication.update += Update;
            SampleNow();
        }

        public static bool Settled => s_Settled;

        /// <summary>
        /// Take a sample right now (main thread only). Called by the update hook
        /// and by anything that wants the last-known state captured before the
        /// main thread blocks (dialog events, reload hooks).
        /// </summary>
        public static void SampleNow()
        {
            try
            {
                s_IsCompiling = EditorApplication.isCompiling;
                s_IsUpdating = EditorApplication.isUpdating;
                s_IsPlaying = EditorApplication.isPlaying;
                s_IsPaused = EditorApplication.isPaused;
                s_WillChange = EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying;
                s_CompileFailed = EditorUtility.scriptCompilationFailed;
                if (!s_Settled && !s_IsCompiling && !s_IsUpdating)
                {
                    s_Settled = true;
                    SessionState.SetBool(SettledKey, true);
                }
                var tick = Environment.TickCount;
                SamplePlayFrame(tick);
                Volatile.Write(ref s_SampledTick, tick);
                s_Sampled = true;
                s_LastSampleTime = EditorApplication.timeSinceStartup;
            }
            catch { /* never throw from the update loop */ }
        }

        private static void SamplePlayFrame(int tick)
        {
            if (!s_IsPlaying || s_IsPaused || s_WillChange)
            {
                Volatile.Write(ref s_PlayFrame, -1);
                Volatile.Write(ref s_SameFrameSamples, 0);
                return;
            }
            var frame = UnityEngine.Time.frameCount;
            if (frame != Volatile.Read(ref s_PlayFrame))
            {
                Volatile.Write(ref s_PlayFrame, frame);
                Volatile.Write(ref s_PlayAdvanceTick, tick);
                Volatile.Write(ref s_SameFrameSamples, 0);
            }
            else Interlocked.Increment(ref s_SameFrameSamples);
            Volatile.Write(ref s_PlaySampleTick, tick);
            s_EditorActive = UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            s_RunInBackground = UnityEngine.Application.runInBackground;
        }

        /// <summary>Play mode that produces no frames while the editor keeps ticking (any thread), or null.</summary>
        public static Dictionary<string, object> DescribePlayFrozen()
        {
            var sameFrameMs = (long)unchecked(Volatile.Read(ref s_PlaySampleTick) - Volatile.Read(ref s_PlayAdvanceTick));
            var frozenMs = PlayFreezeModel.FrozenMs(Snapshot(), sameFrameMs, Volatile.Read(ref s_SameFrameSamples));
            if (frozenMs < PlayFreezeModel.FrozenAfterMs) return null;
            bool active = s_EditorActive, runInBackground = s_RunInBackground;
            return new Dictionary<string, object>
            {
                { "frozenMs", frozenMs },
                { "frame", Volatile.Read(ref s_PlayFrame) },
                { "editorActive", active },
                { "runInBackground", runInBackground },
                { "reason", PlayFreezeModel.Reason(active, runInBackground) }
            };
        }

        private static void Update()
        {
            var now = EditorApplication.timeSinceStartup;
            if (s_LastSampleTime >= 0 && now - s_LastSampleTime < SampleIntervalSeconds) return;
            SampleNow();
        }

        /// <summary>Thread-safe copy of the last sample.</summary>
        public static EditorStateSnapshot Snapshot()
        {
            var tick = Volatile.Read(ref s_SampledTick);
            return new EditorStateSnapshot
            {
                IsCompiling = s_IsCompiling,
                CompilerProgress = EditorHealth.CompilerProgress,
                IsUpdating = s_IsUpdating,
                IsPlaying = s_IsPlaying,
                IsPaused = s_IsPaused,
                WillChangePlaymode = s_WillChange,
                ScriptCompilationFailed = s_CompileFailed,
                Settled = s_Settled,
                Sampled = s_Sampled,
                AgeMs = s_Sampled ? (long)unchecked(Environment.TickCount - tick) : long.MaxValue
            };
        }

        /// <summary>Current derived state string (any thread).</summary>
        public static string CurrentState(bool serverStopping = false) =>
            EditorStateModel.Derive(Snapshot(), EditorHealth.ModalPresent, EditorHealth.AnyStall, serverStopping);

        /// <summary>Snapshot as a client-facing dictionary (any thread; touches no Unity API).</summary>
        public static Dictionary<string, object> Describe(bool serverStopping = false)
        {
            var s = Snapshot();
            var state = EditorStateModel.Derive(s, EditorHealth.ModalPresent, EditorHealth.AnyStall, serverStopping);
            var d = new Dictionary<string, object>
            {
                { "state", state },
                { "isCompiling", s.IsCompiling || s.CompilerProgress },
                { "isUpdating", s.IsUpdating },
                { "isPlaying", s.IsPlaying },
                { "isPaused", s.IsPaused },
                { "inTransition", s.WillChangePlaymode },
                { "compilationFailed", s.ScriptCompilationFailed },
                { "settled", s.Settled },
                { "sampledAgeMs", s.Sampled ? s.AgeMs : -1 },
                { "stale", EditorStateModel.IsStale(s) }
            };
            var frozen = DescribePlayFrozen();
            if (frozen != null) d["playFrozen"] = frozen;
            if (EditorHealth.ModalPresent)
            {
                d["dialog"] = new Dictionary<string, object>
                {
                    { "title", EditorHealth.ModalTitle },
                    { "message", EditorHealth.ModalText },
                    { "buttons", EditorHealth.ModalButtons }
                };
            }
            return d;
        }
    }
}

#endif
