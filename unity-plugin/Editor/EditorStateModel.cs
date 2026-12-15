// EditorStateModel — the one-word editor state agents branch on, derived from
// a main-thread snapshot plus the off-thread health flags. Pure, so the
// precedence table is unit-tested.

#if UNITY_EDITOR

namespace UnityMCP
{
    internal struct EditorStateSnapshot
    {
        public bool IsCompiling;
        public bool CompilerProgress;
        public bool LiveCompilation => CompilerProgress || (IsCompiling && Sampled && AgeMs <= 120_000);
        public bool IsUpdating;
        public bool IsPlaying;
        public bool IsPaused;
        public bool WillChangePlaymode;
        public bool ScriptCompilationFailed;
        public bool Settled;
        /// <summary>Milliseconds since the snapshot was taken on the main thread.</summary>
        public long AgeMs;
        /// <summary>False until the sampler has run at least once this domain.</summary>
        public bool Sampled;
    }

    internal static class EditorStates
    {
        public const string Settling = "settling";
        public const string Ready = "ready";
        public const string Compiling = "compiling";
        public const string Reloading = "reloading";
        public const string Playing = "playing";
        public const string BlockedByDialog = "blocked_by_dialog";
        public const string Stalled = "stalled";
    }

    internal static class EditorStateModel
    {
        /// <summary>A snapshot older than this is reported stale (the main thread has not sampled).</summary>
        public const long StaleAfterMs = 5_000;

        /// <summary>
        /// Precedence: blocked_by_dialog > stalled > reloading > compiling >
        /// settling > playing > ready. A stale snapshot never invents a state —
        /// callers report <see cref="IsStale"/> alongside.
        /// </summary>
        public static string Derive(EditorStateSnapshot s, bool modalPresent, bool mainThreadStalled, bool serverStopping = false)
        {
            if (modalPresent) return EditorStates.BlockedByDialog;
            if (s.CompilerProgress && !serverStopping) return EditorStates.Compiling;
            if (mainThreadStalled) return EditorStates.Stalled;
            if (serverStopping || s.IsUpdating) return EditorStates.Reloading;
            if (s.IsCompiling) return EditorStates.Compiling;
            if (!s.Settled) return EditorStates.Settling;
            if (s.IsPlaying || s.WillChangePlaymode) return EditorStates.Playing;
            return EditorStates.Ready;
        }

        /// <summary>
        /// <see cref="Derive(EditorStateSnapshot, bool, bool, bool)"/> fed from
        /// the live health flags: a dialog (native, editor-events or
        /// Unity-drawn modal) → blocked_by_dialog; either stall signal
        /// (<see cref="EditorHealth.AnyStall"/>: queued work not drained, or
        /// the main-thread heartbeat gone stale) → stalled.
        /// </summary>
        public static string DeriveCurrent(EditorStateSnapshot s, bool serverStopping = false) =>
            Derive(s, EditorHealth.ModalPresent, EditorHealth.AnyStall, serverStopping);

        public static bool IsStale(EditorStateSnapshot s) => !s.Sampled || s.AgeMs > StaleAfterMs;

        /// <summary>Main-thread tools are refused (retryable) in these states instead of queueing into a wall.</summary>
        public static bool RefusesMainThreadWork(string state) =>
            state == EditorStates.Settling || state == EditorStates.BlockedByDialog;
    }

    /// <summary>Play mode that produces no frames while the editor keeps ticking: Unity has paused its player loop.</summary>
    internal static class PlayFreezeModel
    {
        public const long FrozenAfterMs = 2_000;

        /// <summary>How long editor updates kept seeing one play frame; a single long frame blocks the sampler, so it never counts.</summary>
        public static long FrozenMs(EditorStateSnapshot s, long sameFrameMs, int sameFrameSamples) =>
            s.IsPlaying && !s.IsPaused && !s.WillChangePlaymode && !EditorStateModel.IsStale(s) && sameFrameSamples >= 2 && sameFrameMs > 0
                ? sameFrameMs
                : 0;

        // macOS 6000.6: focus loss with Run In Background off pauses the player until refocus; only Application.runInBackground false→true resumes it.
        public static string Reason(bool editorActive, bool runInBackground)
        {
            if (editorActive) return "Play mode produces no frames although the editor keeps ticking: Unity has paused its player loop.";
            return "The editor is in the background, and Unity paused play mode when it lost focus with Player Settings > Run In Background off; play stays paused until the editor is focused again. " +
                   "To resume it without focusing the editor: unity_run_command {code:\"Application.runInBackground = false; Application.runInBackground = true; return true;\"} " +
                   "(only a change from off to on resumes it, so manage_project_settings does not). " +
                   (runInBackground
                       ? "Run In Background is on now, so the next focus loss will not pause play."
                       : "Run Application.runInBackground = false afterwards to leave the Player Setting off; play keeps running until the editor loses focus again.");
        }

        public const string PlayWarning =
            "The editor is in the background and Player Settings > Run In Background is off. If the editor lost focus with that setting off, Unity keeps play mode paused " +
            "until the editor is focused again: manage_editor {action:\"is_playing\"} then reports playFrozen and how to resume it.";
    }
}

#endif
