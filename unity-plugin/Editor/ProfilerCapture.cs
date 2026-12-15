// ProfilerCapture — the Unity side of manage_profiler recording and
// analyze_profiler: drives ProfilerDriver (record / stop / clear / save /
// load), keeps the MCP recording session across domain reloads, and walks
// captured frames (HierarchyFrameDataView) into the pure aggregators in
// ProfilerAnalysis.cs.
//
// Safety: a session MCP starts always ends — explicitly (stop), on its frame
// or time budget (maxFrames / durationSeconds; default budget 300 frames),
// when the profiler's frame history is full (a capture never wraps over its
// own first frames), on play-mode exit for play-mode captures, or on editor
// quit. Stopping restores what the session changed: module (area) states incl.
// GPU, the profiled target, deep profiling (with the script reload it needs),
// the frame-history length (deferred to the next clear / load / start while
// the capture would not fit the user's length) and the user's own recording
// (resumed when the profiler was recording before). The watcher runs on
// EditorApplication.update, so an unfocused editor needs manage_editor
// set_auto_tick {mode:"always"} to keep recording at full rate.

#if UNITY_EDITOR && UNITY_2022_3_OR_NEWER

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

using UnityEditor;
using UnityEditor.Profiling;

using UnityEditorInternal;

using UnityEngine;
using UnityEngine.Profiling;

namespace UnityMCP
{
    internal sealed class ProfilerStartOptions
    {
        public bool ProfileEditor;
        public bool Deep;
        public bool Clear = true;
        public int MaxFrames = ProfilerSession.DefaultMaxFrames;
        public double DurationSeconds;
        public bool StopOnPlayModeExit = true;
        public List<ProfilerArea> Modules;
    }

    /// <summary>Pure decisions behind a profiler session (unit-tested).</summary>
    internal static class ProfilerSessionRules
    {
        // UnityEditorInternal.GpuProfilingStatisticsAvailabilityStates bits.
        public const int GpuGathered = 1;
        public const int GpuEnabled = 2;
        public const int GpuSupported = 4;

        public const string GpuHowTo = "Record with manage_profiler {action:'start', modules:['CPU','GPU',…]} on a graphics device/API that supports GPU profiling (then frame_summary reports gpuMs).";

        /// <summary>
        /// The area states to apply. A module list is exclusive: exactly the
        /// listed modules (plus CPU, which every capture needs) are on, all
        /// others off. Without a list the current set is kept and CPU,
        /// Rendering and Memory are ensured.
        /// </summary>
        public static Dictionary<ProfilerArea, bool> ModuleStates(IEnumerable<ProfilerArea> all, ICollection<ProfilerArea> requested, IDictionary<ProfilerArea, bool> current)
        {
            var d = new Dictionary<ProfilerArea, bool>();
            var exclusive = requested != null && requested.Count > 0;
            foreach (var a in all)
            {
                if (exclusive) d[a] = a == ProfilerArea.CPU || requested.Contains(a);
                else d[a] = a == ProfilerArea.CPU || a == ProfilerArea.Rendering || a == ProfilerArea.Memory || (current != null && current.TryGetValue(a, out var on) && on);
            }
            return d;
        }

        /// <summary>
        /// Frame-history length for a capture of <paramref name="maxFrames"/>:
        /// the user's own length unless the capture needs more (then up to
        /// <paramref name="capacity"/>). Never below <paramref name="keepAtLeast"/>
        /// (frames already in the buffer that a capture without clear appends to).
        /// </summary>
        public static int TargetHistoryLength(int maxFrames, int userHistory, int capacity, int keepAtLeast = 0)
        {
            var target = userHistory;
            if (maxFrames > userHistory) target = Math.Max(userHistory, Math.Min(maxFrames, capacity));
            return Math.Max(target, keepAtLeast);
        }

        /// <summary>
        /// Why a running session must stop now, or null. A capture never
        /// wraps: when it may outgrow the profiler's frame history
        /// (maxFrames 0 or above the history), it stops once the history is
        /// full (or its first frame was already dropped).
        /// </summary>
        public static string StopReason(int sessionFrames, int maxFrames, int historyLength, bool firstFrameDropped, long nowUnixMs, long stopAtUnixMs)
        {
            if (maxFrames > 0 && sessionFrames >= maxFrames) return $"maxFrames ({maxFrames}) reached";
            var mayOutgrow = maxFrames == 0 || (historyLength > 0 && maxFrames > historyLength);
            if (mayOutgrow && (firstFrameDropped || (historyLength > 0 && sessionFrames >= historyLength)))
                return $"{HistoryFullPrefix} ({historyLength} frames) before " + (maxFrames > 0 ? $"maxFrames ({maxFrames}) was reached" : "stop") +
                       " — stopped so the oldest frames of this capture are not overwritten";
            if (stopAtUnixMs > 0 && nowUnixMs >= stopAtUnixMs) return "durationSeconds elapsed";
            return null;
        }

        public const string HistoryFullPrefix = "profiler frame history full";

        /// <summary>
        /// GPU frame time only from gathered GPU samples. <paramref name="availabilityState"/>
        /// is ProfilerDriver.GetGpuStatisticsAvailabilityState (-1 = unknown API:
        /// then a value equal to the CPU frame time is treated as "no GPU data",
        /// because frameGpuTimeMs falls back to it).
        /// </summary>
        public static double? GpuMs(double rawGpuMs, double mainMs, int availabilityState, out string note)
        {
            note = null;
            if (availabilityState >= 0)
            {
                if ((availabilityState & GpuGathered) != 0 && rawGpuMs > 0) return rawGpuMs;
                note = "No GPU samples in this frame: " + GpuUnavailableReason(availabilityState) + " " + GpuHowTo;
                return null;
            }
            if (rawGpuMs > 0 && Math.Abs(rawGpuMs - mainMs) > 1e-6) return rawGpuMs;
            note = "No GPU samples in this frame. " + GpuHowTo;
            return null;
        }

        public static string GpuUnavailableReason(int state)
        {
            var reasons = new List<string>();
            if ((state & 8) != 0) reasons.Add("GPU profiling is not supported while profiling the editor");
            if ((state & 16) != 0) reasons.Add("not supported with legacy graphics jobs");
            if ((state & 32) != 0) reasons.Add("not supported with native graphics jobs");
            if ((state & 64) != 0) reasons.Add("not supported by this graphics device");
            if ((state & 128) != 0) reasons.Add("not supported by this graphics API");
            if ((state & 256) != 0) reasons.Add("not supported with Frame Timing Stats and disjoint timer queries");
            if ((state & 512) != 0) reasons.Add("not supported with Vulkan");
            if ((state & 1024) != 0) reasons.Add("not supported with Metal");
            if ((state & 2048) != 0) reasons.Add("not supported with OpenGL GPU recorders");
            if (reasons.Count > 0) return string.Join("; ", reasons) + ".";
            if ((state & GpuEnabled) == 0) return "the GPU module was not recording this frame.";
            return "the GPU module was on but no GPU samples arrived for this frame.";
        }
    }

    [InitializeOnLoad]
    internal static class ProfilerSession
    {
        public const int DefaultMaxFrames = 300;
        /// <summary>Fallbacks when ProfilerUserSettings cannot be read (Unity 2022.3 values).</summary>
        public const int FallbackHistory = 300;
        public const int FallbackMaxHistory = 2000;
        private const string Key = "UnityMCP.Profiler.Session";

        private sealed class State
        {
            public bool Active;
            public string StartedAtUtc;
            public int AfterFrame = int.MinValue;
            public int MaxFrames;
            public long StopAtUnixMs;
            public bool StopOnPlayModeExit;
            public bool ProfileEditor;
            public bool DeepByMcp;
            public bool DeepReloadPending;
            /// <summary>Deep profiling was just switched on: the script reload records a burst of reload frames, so restart the count after it.</summary>
            public bool FreshStartAfterReload;
            /// <summary>A stop requested a script reload: make sure recording is still off once the reload is over.</summary>
            public bool EnsureOffAfterReload;
            public bool GpuChanged;
            public bool PrevGpu;
            public bool TargetChanged;
            public bool PrevProfileEditor;
            public Dictionary<string, object> PrevAreas;
            /// <summary>The profiler was recording (outside MCP) before the session: recording resumes on stop.</summary>
            public bool PrevRecording;
            /// <summary>The exclusive module set requested by start (null = default set).</summary>
            public List<object> Modules;
            /// <summary>The modules actually on while recording (read back after applying).</summary>
            public List<object> RecordedModules;
            public bool RecordedGpu;
            public int ModuleReapplies;
            /// <summary>The user's frame-history length (Preferences > Analysis > Profiler > Frame count).</summary>
            public int PrevHistory;
            /// <summary>The frame-history length in force for this session.</summary>
            public int HistoryLength;
            public bool HistoryChanged;
            /// <summary>Stopped with the raised history kept so the capture is not truncated; restored on clear / load / next start.</summary>
            public bool HistoryRestorePending;
            public bool HistoryFull;
            public int FirstSessionFrame = -1;
            public string StopReason;
            public string StoppedAtUtc;
            public int FirstFrame = -1;
            public int LastFrame = -1;
        }

        private static State s_State;

        private static double s_FreshStartAt;
        private static double s_NextModuleCheck;

        static ProfilerSession()
        {
            s_State = Load();
            var loaded = s_State;
            if (loaded != null && loaded.DeepReloadPending && !loaded.DeepByMcp)
            {
                // This domain is fresh: the instrumentation the pending reload was for is gone.
                loaded.DeepReloadPending = false;
                loaded.EnsureOffAfterReload = true;
            }
            if (loaded != null && (loaded.FreshStartAfterReload || loaded.EnsureOffAfterReload))
                EditorApplication.delayCall += AfterReload;
            EditorApplication.update -= Watch;
            EditorApplication.update += Watch;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.quitting -= OnQuitting;
            EditorApplication.quitting += OnQuitting;
        }

        public static bool McpSessionActive => s_State != null && s_State.Active;

        private static void AfterReload()
        {
            var st = s_State;
            if (st == null) return;
            try
            {
                // Frames recorded during the reload keep arriving for a moment
                // (the profiler deserializes them late): Watch starts the
                // session's count a little later, from the newest frame then.
                if (st.FreshStartAfterReload && st.Active)
                    s_FreshStartAt = EditorApplication.timeSinceStartup + 1.5;
                else
                    st.FreshStartAfterReload = false;
                if (st.EnsureOffAfterReload && !st.Active && ProfilerDriver.enabled && !st.PrevRecording)
                    ProfilerDriver.enabled = false;
            }
            catch (Exception ex) { Debug.LogWarning("[UnityMCP] profiler session after reload: " + ex.Message); }
            st.EnsureOffAfterReload = false;
            Save();
        }

        // ─── Start / stop ──────────────────────────────────────────

        public static Dictionary<string, object> Start(ProfilerStartOptions o)
        {
            if (o.Deep && EditorApplication.isPlayingOrWillChangePlaymode)
                return ToolError.Make(ToolErrorCodes.InvalidArgs,
                    "Deep profiling can only be switched on in Edit mode: it needs a script reload, which would interrupt play mode.",
                    "Exit play mode, call start {deep:true} (the editor reloads scripts), then enter play mode — the recording continues.", false);

            var warnings = new List<object>();
            var previous = s_State;
            var restart = previous != null && previous.Active;
            var st = new State
            {
                StartedAtUtc = DateTime.UtcNow.ToString("o"),
                MaxFrames = Math.Max(0, o.MaxFrames),
                StopAtUnixMs = o.DurationSeconds > 0 ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)(o.DurationSeconds * 1000) : 0,
                StopOnPlayModeExit = o.StopOnPlayModeExit,
                ProfileEditor = o.ProfileEditor,
                PrevAreas = new Dictionary<string, object>(),
                // A restart inherits the restore duty of a still-running session.
                DeepByMcp = restart && previous.DeepByMcp,
                PrevRecording = restart ? previous.PrevRecording : SafeEnabled()
            };
            if (restart && previous.PrevAreas != null)
                st.PrevAreas = previous.PrevAreas;

            try
            {
                // Modules (Profiler window areas). profileGPU is the GPU area.
                var allAreas = (ProfilerArea[])Enum.GetValues(typeof(ProfilerArea));
                var current = new Dictionary<ProfilerArea, bool>();
                foreach (var a in allAreas) current[a] = SafeIsAreaEnabled(a);
                if (st.PrevAreas.Count == 0)
                    foreach (var a in allAreas) st.PrevAreas[a.ToString()] = current[a];
                var desired = ProfilerSessionRules.ModuleStates(allAreas, o.Modules, current);
                foreach (var kv in desired)
                    if (current[kv.Key] != kv.Value) SafeSetArea(kv.Key, kv.Value);
                if (o.Modules != null && o.Modules.Count > 0)
                    st.Modules = desired.Where(kv => kv.Value).Select(kv => (object)kv.Key.ToString()).ToList();
                var notApplied = desired.Where(kv => SafeIsAreaEnabled(kv.Key) != kv.Value).Select(kv => kv.Key + (kv.Value ? " (on)" : " (off)")).ToList();
                if (notApplied.Count > 0)
                    warnings.Add("The profiler did not accept these module states: " + string.Join(", ", notApplied) + ".");

                if (o.Modules != null && o.Modules.Contains(ProfilerArea.GPU))
                {
                    if (!ProfilerDriver.profileGPU) ProfilerDriver.profileGPU = true;
#pragma warning disable CS0618 // isGPUProfilerSupported: deprecated in Unity 6 but still answers; its replacement is per-frame.
                    var gpuSupported = ProfilerDriver.isGPUProfilerSupported;
#pragma warning restore CS0618
                    if (!gpuSupported)
                        warnings.Add("GPU profiling is not supported on this graphics device/driver; GPU times will be missing.");
                    if (o.ProfileEditor)
                        warnings.Add("GPU samples of editor frames are not available on every Unity version / graphics API; analyze_profiler frame_summary omits gpuMs (with the reason) when a frame has none.");
                }

                // Frame history: raise it when the capture needs more, never wrap silently.
                var userHistory = ReadUserHistory(out var capacity);
                var inherited = previous != null && previous.HistoryChanged && (previous.Active || previous.HistoryRestorePending) && previous.HistoryLength > 0;
                var effective = inherited ? previous.HistoryLength : userHistory;
                var keep = o.Clear ? 0 : effective;
                var target = ProfilerSessionRules.TargetHistoryLength(st.MaxFrames, userHistory, capacity, keep);
                // (Reading the user's setting can re-apply it natively, so an inherited raised length is set again.)
                if (target != effective || inherited)
                {
                    if (TrySetHistoryLength(target)) effective = target;
                    else if (target > effective)
                        warnings.Add($"Could not raise the profiler frame history above {effective} frames (Preferences > Analysis > Profiler > Frame count).");
                }
                st.PrevHistory = userHistory;
                st.HistoryLength = effective;
                st.HistoryChanged = effective != userHistory;
                if (st.MaxFrames == 0 || st.MaxFrames > effective)
                    warnings.Add($"The profiler keeps at most {effective} frames: the capture stops by itself when that history is full (it never wraps over its own first frames).");

                if (ProfilerDriver.profileEditor != o.ProfileEditor && !(restart && previous.TargetChanged))
                {
                    st.TargetChanged = true;
                    st.PrevProfileEditor = ProfilerDriver.profileEditor;
                }
                else if (restart && previous.TargetChanged)
                {
                    st.TargetChanged = true;
                    st.PrevProfileEditor = previous.PrevProfileEditor;
                }
                ProfilerDriver.profileEditor = o.ProfileEditor;
                if (o.Clear) ProfilerDriver.ClearAllFrames();
                st.AfterFrame = o.Clear ? int.MinValue : ProfilerDriver.lastFrameIndex;

                if (o.Deep && !ProfilerDriver.deepProfiling)
                {
                    ProfilerDriver.deepProfiling = true;
                    st.DeepByMcp = true;
                    st.FreshStartAfterReload = true;
                    EditorUtility.RequestScriptReload();
                    warnings.Add("Deep profiling instruments EVERY managed call: expect 2-10x slower scripts and much larger captures, so absolute timings are inflated — compare relative costs only. The editor reloads scripts now to apply it. Frame counting is approximate (deep captures reach the buffer with a lag and keep arriving briefly after stop), and stop switches deep profiling off without reloading — see its warning.");
                }
                else if (o.Deep)
                {
                    warnings.Add("Deep profiling was already on (not turned on by this session, so stop leaves it on).");
                }

                ProfilerDriver.enabled = true;
                st.RecordedModules = allAreas.Where(SafeIsAreaEnabled).Select(a => (object)a.ToString()).ToList();
                st.RecordedGpu = SafeIsAreaEnabled(ProfilerArea.GPU);
                st.Active = true;
                s_State = st;
                Save();
            }
            catch (Exception ex)
            {
                // Never leave a half-started capture behind.
                try { ProfilerDriver.enabled = false; } catch { }
                RestoreSideEffects(st, warnings);
                RestoreHistoryNow(st);
                if (st.PrevRecording) { try { ProfilerDriver.enabled = true; } catch { } }
                st.Active = false;
                st.StopReason = "start failed: " + ex.Message;
                s_State = st;
                Save();
                return ToolError.Make(ToolErrorCodes.ToolException, $"Could not start the profiler: {ex.Message}",
                    "Check manage_profiler status; the profiler settings were restored.", false,
                    new Dictionary<string, object> { { "status", Describe() } });
            }

            var d = Describe();
            d["started"] = true;
            if (st.PrevRecording && !restart)
                warnings.Add("The profiler was already recording: this session took it over" + (o.Clear ? " (its frames were cleared)" : "") + "; stop restores your settings and resumes recording.");
            if (!o.ProfileEditor && !EditorApplication.isPlaying)
                warnings.Add("Recording targets Play mode but the editor is not playing: frames are captured once play mode starts (or pass profileEditor:true to profile the editor itself).");
            if (warnings.Count > 0) d["warnings"] = warnings;
            return d;
        }

        /// <summary>
        /// Stops recording (idempotent) and undoes the session's side effects:
        /// modules / GPU, target, deep profiling, the frame history (restored
        /// now when the capture fits the user's length, else on the next
        /// clear / load / start so the capture is not truncated) and — with
        /// <paramref name="resumeUserRecording"/> — the user's own recording.
        /// <paramref name="reloadScripts"/>: also run the script reload that
        /// removes deep-profiling instrumentation (pending after a deep session).
        /// </summary>
        public static Dictionary<string, object> Stop(string reason, bool reloadScripts = false, bool resumeUserRecording = true)
        {
            var st = s_State;
            var warnings = new List<object>();
            var notes = new List<object>();
            var wasRecording = SafeEnabled();
            var stoppedActive = st != null && st.Active;
            if (stoppedActive)
            {
                CaptureRange(st);
                // Side effects first (switching deep profiling off touches the
                // profiler's state), recording off last.
                RestoreSideEffects(st, warnings);
            }
            try { ProfilerDriver.enabled = false; } catch (Exception ex) { warnings.Add("ProfilerDriver.enabled=false failed: " + ex.Message); }

            if (stoppedActive)
            {
                st.Active = false;
                st.StopReason = reason;
                st.StoppedAtUtc = DateTime.UtcNow.ToString("o");
                st.HistoryFull = reason != null && reason.StartsWith(ProfilerSessionRules.HistoryFullPrefix, StringComparison.Ordinal);
                if (st.HistoryChanged)
                {
                    var captured = st.FirstFrame >= 0 ? st.LastFrame - st.FirstFrame + 1 : 0;
                    var buffered = ProfilerFrameData.HasFrames ? ProfilerDriver.lastFrameIndex - ProfilerDriver.firstFrameIndex + 1 : 0;
                    if (Math.Max(captured, buffered) <= st.PrevHistory) RestoreHistoryNow(st);
                    else
                    {
                        st.HistoryRestorePending = true;
                        notes.Add($"The profiler frame history stays at {st.HistoryLength} frames (your setting: {st.PrevHistory}) until the captured frames are cleared (manage_profiler clear / load / the next start), so this capture is not truncated.");
                    }
                }
                if (resumeUserRecording && st.PrevRecording)
                {
                    try
                    {
                        ProfilerDriver.enabled = true;
                        notes.Add("The profiler was recording before this session: recording resumed (new frames are appended after this capture).");
                    }
                    catch (Exception ex) { warnings.Add("Could not resume the previous recording: " + ex.Message); }
                }
                Save();
            }

            if (reloadScripts && st != null && st.DeepReloadPending)
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                    warnings.Add("reloadScripts ignored while playing: the reload happens when play mode exits or scripts recompile.");
                else
                {
                    st.DeepReloadPending = false;
                    st.EnsureOffAfterReload = true;
                    Save();
                    EditorUtility.RequestScriptReload();
                    warnings.Add("Reloading scripts to remove the deep-profiling instrumentation; the reload records editor frames into the profiler buffer.");
                }
            }

            var d = Describe();
            d["stopped"] = true;
            d["wasRecording"] = wasRecording;
            if (notes.Count > 0) d["notes"] = notes;
            if (warnings.Count > 0) d["warnings"] = warnings;
            return d;
        }

        private static void RestoreSideEffects(State st, List<object> warnings)
        {
            if (st == null) return;
            if (st.PrevAreas != null)
            {
                foreach (var kv in st.PrevAreas)
                {
                    if (Enum.TryParse(kv.Key, out ProfilerArea area) && kv.Value is bool on)
                        SafeSetArea(area, on);
                }
            }
            if (st.GpuChanged)
            {
                try { ProfilerDriver.profileGPU = st.PrevGpu; } catch { }
                st.GpuChanged = false;
            }
            if (st.TargetChanged)
            {
                try { ProfilerDriver.profileEditor = st.PrevProfileEditor; } catch { }
                st.TargetChanged = false;
            }
            if (st.DeepByMcp)
            {
                try
                {
                    // No automatic reload: a script reload records a burst of
                    // editor frames that would push this capture out of the
                    // frame buffer before anyone analysed it.
                    ProfilerDriver.deepProfiling = false;
                    st.DeepByMcp = false;
                    st.DeepReloadPending = true;
                    warnings?.Add("Deep profiling is switched off for future recordings, but its instrumentation stays loaded (slower scripts) until the next script reload. Analyse or save this capture first — a reload records editor frames that can push it out of the buffer — then call manage_profiler {action:'stop', reloadScripts:true} (or let the next compile / play-mode entry reload).");
                }
                catch (Exception ex) { warnings?.Add("Could not switch deep profiling off: " + ex.Message); }
            }
        }

        private static void RestoreHistoryNow(State st)
        {
            if (st == null || !st.HistoryChanged) return;
            if (st.PrevHistory > 0 && TrySetHistoryLength(st.PrevHistory)) st.HistoryLength = st.PrevHistory;
            st.HistoryChanged = false;
            st.HistoryRestorePending = false;
        }

        /// <summary>
        /// The captured frames are going away (clear / load): put back the
        /// user's frame-history length a stopped session kept raised.
        /// </summary>
        public static void RestoreHistoryIfPending()
        {
            var st = s_State;
            if (st == null || st.Active || !st.HistoryRestorePending) return;
            RestoreHistoryNow(st);
            Save();
        }

        private static void CaptureRange(State st)
        {
            var first = ProfilerDriver.firstFrameIndex;
            var last = ProfilerDriver.lastFrameIndex;
            if (first < 0 || last < first) { st.FirstFrame = st.LastFrame = -1; return; }
            st.FirstFrame = st.AfterFrame == int.MinValue ? first : Math.Max(first, st.AfterFrame + 1);
            st.LastFrame = last;
            if (st.FirstFrame > st.LastFrame) st.FirstFrame = st.LastFrame = -1;
        }

        /// <summary>Frames recorded by the active (or last) MCP session; 0 when unknown.</summary>
        public static int SessionFrames()
        {
            var st = s_State;
            if (st == null) return 0;
            if (st.Active)
            {
                var first = ProfilerDriver.firstFrameIndex;
                var last = ProfilerDriver.lastFrameIndex;
                if (first < 0 || last < first) return 0;
                var from = st.AfterFrame == int.MinValue ? first : Math.Max(first, st.AfterFrame + 1);
                return Math.Max(0, last - from + 1);
            }
            return st.FirstFrame >= 0 ? st.LastFrame - st.FirstFrame + 1 : 0;
        }

        /// <summary>The preferred analysis range: the MCP session's frames when they are still in the buffer, else the whole capture.</summary>
        public static void PreferredRange(out int first, out int last, out string source)
        {
            first = ProfilerDriver.firstFrameIndex;
            last = ProfilerDriver.lastFrameIndex;
            source = "capture";
            var st = s_State;
            if (st == null || first < 0) return;
            int sFirst, sLast;
            if (st.Active)
            {
                sFirst = st.AfterFrame == int.MinValue ? first : Math.Max(first, st.AfterFrame + 1);
                sLast = last;
            }
            else
            {
                sFirst = st.FirstFrame;
                sLast = st.LastFrame;
            }
            if (sFirst < 0 || sLast < sFirst) return;
            // Session frames still (at least partly) in the buffer?
            if (sLast < first || sFirst > last) return;
            first = Math.Max(first, sFirst);
            last = Math.Min(last, sLast);
            source = "session";
        }

        // ─── Watcher ───────────────────────────────────────────────

        private static void Watch()
        {
            var st = s_State;
            if (st == null) return;
            if (!st.Active) return;
            // Deep-profiling start: count from the newest frame once the reload's frames are in.
            if (st.FreshStartAfterReload)
            {
                if (s_FreshStartAt <= 0 || EditorApplication.timeSinceStartup < s_FreshStartAt) return;
                st.AfterFrame = ProfilerDriver.lastFrameIndex;
                st.FirstSessionFrame = -1;
                st.FreshStartAfterReload = false;
                s_FreshStartAt = 0;
                Save();
                return;
            }
            try
            {
                if (!ProfilerDriver.enabled)
                {
                    // Switched off elsewhere (Profiler window, another tool): leave it off.
                    Stop("stopped outside MCP (Profiler window or another tool)", false, false);
                    return;
                }
                var first = ProfilerDriver.firstFrameIndex;
                var last = ProfilerDriver.lastFrameIndex;
                if (st.FirstSessionFrame < 0 && first >= 0 && last >= first)
                {
                    var from = st.AfterFrame == int.MinValue ? first : Math.Max(first, st.AfterFrame + 1);
                    if (from <= last) st.FirstSessionFrame = from;
                }
                var dropped = st.FirstSessionFrame >= 0 && first > st.FirstSessionFrame;
                var reason = ProfilerSessionRules.StopReason(SessionFrames(), st.MaxFrames, st.HistoryLength, dropped,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), st.StopAtUnixMs);
                if (reason != null)
                {
                    Stop(reason);
                    return;
                }
                ReassertModules(st);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[UnityMCP] profiler session watcher: " + ex.Message);
            }
        }

        /// <summary>Keeps an exclusive module set in force while recording (the Profiler window may re-apply its own).</summary>
        private static void ReassertModules(State st)
        {
            if (st.Modules == null || EditorApplication.timeSinceStartup < s_NextModuleCheck) return;
            s_NextModuleCheck = EditorApplication.timeSinceStartup + 0.5;
            var changed = false;
            foreach (ProfilerArea a in Enum.GetValues(typeof(ProfilerArea)))
            {
                var want = st.Modules.Contains(a.ToString());
                if (SafeIsAreaEnabled(a) == want) continue;
                SafeSetArea(a, want);
                changed = true;
            }
            if (!changed) return;
            st.ModuleReapplies++;
            Save();
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            var st = s_State;
            if (st == null) return;
            if (change == PlayModeStateChange.ExitingPlayMode && st.Active && st.StopOnPlayModeExit && !st.ProfileEditor)
                Stop("play mode exited");
        }

        private static void OnQuitting()
        {
            if (McpSessionActive) Stop("editor quitting", false, false);
        }

        // ─── Status ────────────────────────────────────────────────

        public static Dictionary<string, object> Describe()
        {
            var first = ProfilerDriver.firstFrameIndex;
            var last = ProfilerDriver.lastFrameIndex;
            var hasFrames = first >= 0 && last >= first;
            var modules = new List<object>();
            foreach (ProfilerArea a in Enum.GetValues(typeof(ProfilerArea)))
                if (SafeIsAreaEnabled(a)) modules.Add(a.ToString());

            var d = new Dictionary<string, object>
            {
                { "recording", ProfilerDriver.enabled },
                { "profileEditor", ProfilerDriver.profileEditor },
                { "deepProfiling", ProfilerDriver.deepProfiling },
                { "profileGPU", ProfilerDriver.profileGPU },
                { "isPlaying", EditorApplication.isPlaying },
                { "modules", modules },
                { "capture", new Dictionary<string, object>
                    {
                        { "firstFrame", hasFrames ? first : -1 },
                        { "lastFrame", hasFrames ? last : -1 },
                        { "frames", hasFrames ? last - first + 1 : 0 }
                    }
                }
            };

            var st = s_State;
            if (st != null && st.StartedAtUtc != null)
            {
                PreferredRange(out var pf, out var pl, out var src);
                var s = new Dictionary<string, object>
                {
                    { "active", st.Active },
                    { "startedAt", st.StartedAtUtc },
                    { "framesRecorded", SessionFrames() },
                    { "maxFrames", st.MaxFrames },
                    { "target", st.ProfileEditor ? "editor" : "playmode" }
                };
                if (src == "session") { s["firstFrame"] = pf; s["lastFrame"] = pl; }
                if (st.StopAtUnixMs > 0) s["stopAt"] = DateTimeOffset.FromUnixTimeMilliseconds(st.StopAtUnixMs).UtcDateTime.ToString("o");
                if (st.RecordedModules != null) s["recordedModules"] = st.RecordedModules;
                s["recordedGpu"] = st.RecordedGpu;
                if (st.Modules != null) s["modulesExclusive"] = true;
                if (st.ModuleReapplies > 0) s["moduleReapplies"] = st.ModuleReapplies;
                if (st.HistoryLength > 0) s["historyLength"] = st.HistoryLength;
                if (st.HistoryChanged) s["userHistoryLength"] = st.PrevHistory;
                if (st.HistoryRestorePending) s["historyRestorePending"] = true;
                if (st.PrevRecording) s["userWasRecording"] = true;
                if (!st.Active && st.StopReason != null) { s["stopReason"] = st.StopReason; s["stoppedAt"] = st.StoppedAtUtc; }
                if (!st.Active && st.HistoryFull) s["historyFull"] = true;
                if (st.DeepByMcp) s["deepProfilingByMcp"] = true;
                if (st.DeepReloadPending) s["deepProfilingReloadPending"] = true;
                d["session"] = s;
            }
            return d;
        }

        // ─── Helpers ───────────────────────────────────────────────

        private static bool SafeEnabled()
        {
            try { return ProfilerDriver.enabled; } catch { return false; }
        }

        private static bool SafeIsAreaEnabled(ProfilerArea a)
        {
            try { return ProfilerDriver.IsAreaEnabled(a); } catch { return false; }
        }

        private static void SafeSetArea(ProfilerArea a, bool on)
        {
            try { ProfilerDriver.SetAreaEnabled(a, on); } catch { }
        }

        /// <summary>
        /// The user's frame-history length (ProfilerUserSettings.frameCount,
        /// internal) and the most the profiler accepts (kMaxFrameCount).
        /// </summary>
        internal static int ReadUserHistory(out int capacity)
        {
            capacity = FallbackMaxHistory;
            var history = FallbackHistory;
            try
            {
                var t = typeof(ProfilerDriver).Assembly.GetType("UnityEditor.Profiling.ProfilerUserSettings");
                const BindingFlags any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                if (t != null)
                {
                    if (t.GetField("kMaxFrameCount", any)?.GetValue(null) is int max && max > 0) capacity = max;
                    if (t.GetField("kDefaultFrameCount", any)?.GetValue(null) is int def && def > 0) history = def;
                    if (t.GetProperty("frameCount", any)?.GetValue(null) is int fc && fc > 0) return fc;
                }
                history = EditorPrefs.GetInt("Profiler.FrameCount", history);
            }
            catch { }
            return history;
        }

        /// <summary>ProfilerDriver.SetMaxFrameHistoryLength is internal — reflection, best effort.</summary>
        private static bool TrySetHistoryLength(int frames)
        {
            try
            {
                var m = typeof(ProfilerDriver).GetMethod("SetMaxFrameHistoryLength", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null);
                if (m == null) return false;
                m.Invoke(null, new object[] { frames });
                return true;
            }
            catch { return false; }
        }

        private static void Save()
        {
            var st = s_State;
            if (st == null) { SessionState.EraseString(Key); return; }
            var d = new Dictionary<string, object>
            {
                { "active", st.Active },
                { "startedAt", st.StartedAtUtc ?? "" },
                { "afterFrame", (long)st.AfterFrame },
                { "maxFrames", (long)st.MaxFrames },
                { "stopAt", st.StopAtUnixMs },
                { "stopOnPlayModeExit", st.StopOnPlayModeExit },
                { "profileEditor", st.ProfileEditor },
                { "deepByMcp", st.DeepByMcp },
                { "deepReloadPending", st.DeepReloadPending },
                { "freshStartAfterReload", st.FreshStartAfterReload },
                { "ensureOffAfterReload", st.EnsureOffAfterReload },
                { "gpuChanged", st.GpuChanged },
                { "prevGpu", st.PrevGpu },
                { "targetChanged", st.TargetChanged },
                { "prevProfileEditor", st.PrevProfileEditor },
                { "prevAreas", st.PrevAreas ?? new Dictionary<string, object>() },
                { "prevRecording", st.PrevRecording },
                { "modules", st.Modules },
                { "recordedModules", st.RecordedModules },
                { "recordedGpu", st.RecordedGpu },
                { "moduleReapplies", (long)st.ModuleReapplies },
                { "prevHistory", (long)st.PrevHistory },
                { "historyLength", (long)st.HistoryLength },
                { "historyChanged", st.HistoryChanged },
                { "historyRestorePending", st.HistoryRestorePending },
                { "historyFull", st.HistoryFull },
                { "firstSessionFrame", (long)st.FirstSessionFrame },
                { "stopReason", st.StopReason ?? "" },
                { "stoppedAt", st.StoppedAtUtc ?? "" },
                { "firstFrame", (long)st.FirstFrame },
                { "lastFrame", (long)st.LastFrame }
            };
            SessionState.SetString(Key, MiniJSON.Serialize(d));
        }

        private static State Load()
        {
            try
            {
                var json = SessionState.GetString(Key, "");
                if (string.IsNullOrEmpty(json)) return null;
                if (!(MiniJSON.Deserialize(json) is Dictionary<string, object> d)) return null;
                string S(string k) => d.TryGetValue(k, out var v) && v != null && v.ToString().Length > 0 ? v.ToString() : null;
                long L(string k, long dflt = 0) => d.TryGetValue(k, out var v) && v != null ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : dflt;
                bool B(string k) => d.TryGetValue(k, out var v) && v is bool b && b;
                List<object> Names(string k) => d.TryGetValue(k, out var v) ? v as List<object> : null;
                return new State
                {
                    Active = B("active"),
                    StartedAtUtc = S("startedAt"),
                    AfterFrame = (int)L("afterFrame"),
                    MaxFrames = (int)L("maxFrames"),
                    StopAtUnixMs = L("stopAt"),
                    StopOnPlayModeExit = B("stopOnPlayModeExit"),
                    ProfileEditor = B("profileEditor"),
                    DeepByMcp = B("deepByMcp"),
                    DeepReloadPending = B("deepReloadPending"),
                    FreshStartAfterReload = B("freshStartAfterReload"),
                    EnsureOffAfterReload = B("ensureOffAfterReload"),
                    GpuChanged = B("gpuChanged"),
                    PrevGpu = B("prevGpu"),
                    TargetChanged = B("targetChanged"),
                    PrevProfileEditor = B("prevProfileEditor"),
                    PrevAreas = d.TryGetValue("prevAreas", out var pa) ? pa as Dictionary<string, object> : null,
                    PrevRecording = B("prevRecording"),
                    Modules = Names("modules"),
                    RecordedModules = Names("recordedModules"),
                    RecordedGpu = B("recordedGpu"),
                    ModuleReapplies = (int)L("moduleReapplies"),
                    PrevHistory = (int)L("prevHistory"),
                    HistoryLength = (int)L("historyLength"),
                    HistoryChanged = B("historyChanged"),
                    HistoryRestorePending = B("historyRestorePending"),
                    HistoryFull = B("historyFull"),
                    FirstSessionFrame = (int)L("firstSessionFrame", -1),
                    StopReason = S("stopReason"),
                    StoppedAtUtc = S("stoppedAt"),
                    FirstFrame = (int)L("firstFrame"),
                    LastFrame = (int)L("lastFrame")
                };
            }
            catch { return null; }
        }

        /// <summary>
        /// The captured frames were cleared or replaced (clear / load): the
        /// session's frame range no longer describes them. An active session
        /// keeps recording and counts from the new buffer start.
        /// </summary>
        public static void ForgetRange()
        {
            var st = s_State;
            if (st == null) return;
            if (st.Active) st.AfterFrame = int.MinValue;
            st.FirstSessionFrame = -1;
            st.FirstFrame = st.LastFrame = -1;
            Save();
        }

        /// <summary>Forget the session bookkeeping (tests).</summary>
        internal static void ResetForTests()
        {
            s_State = null;
            SessionState.EraseString(Key);
        }
    }

    internal sealed class ProfilerThreadRef
    {
        public int Index;
        public string Name;
        public string Group;
        public string Display => string.IsNullOrEmpty(Group) ? Name : Group + "/" + Name;
    }

    /// <summary>Reads captured frames and feeds the pure aggregators.</summary>
    internal static class ProfilerFrameData
    {
        public const int MaxThreads = 512;
        private static readonly Dictionary<ushort, string> s_CategoryNames = new Dictionary<ushort, string>();

        public static bool HasFrames =>
            ProfilerDriver.firstFrameIndex >= 0 && ProfilerDriver.lastFrameIndex >= ProfilerDriver.firstFrameIndex;

        public static List<ProfilerThreadRef> Threads(int frame)
        {
            var list = new List<ProfilerThreadRef>();
            for (var t = 0; t < MaxThreads; t++)
            {
                using (var raw = ProfilerDriver.GetRawFrameDataView(frame, t))
                {
                    if (raw == null || !raw.valid) break;
                    list.Add(new ProfilerThreadRef { Index = t, Name = raw.threadName, Group = raw.threadGroupName });
                }
            }
            return list;
        }

        public static List<ProfilerThreadRef> SelectThreads(int frame, string selector)
        {
            if (selector == "main") return new List<ProfilerThreadRef> { new ProfilerThreadRef { Index = 0, Name = "Main Thread" } };
            return Threads(frame).Where(t => ProfilerArgs.ThreadMatches(selector, t.Index, t.Name, t.Group)).ToList();
        }

        /// <summary>Main-thread CPU frame time (ms), or -1 when the frame is not available.</summary>
        public static double MainFrameMs(int frame)
        {
            using (var raw = ProfilerDriver.GetRawFrameDataView(frame, 0))
                return raw != null && raw.valid ? raw.frameTimeMs : -1;
        }

        /// <summary>Busy time of a thread in a frame: the sum of its top-level samples except Idle (ms); -1 when unavailable.</summary>
        public static double ThreadBusyMs(int frame, int threadIndex)
        {
            using (var view = ProfilerDriver.GetHierarchyFrameDataView(frame, threadIndex,
                       HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName, HierarchyFrameDataView.columnDontSort, false))
            {
                if (view == null || !view.valid) return -1;
                var top = new List<int>();
                view.GetItemChildren(view.GetRootItemID(), top);
                var sum = 0.0;
                foreach (var id in top)
                {
                    // Worker threads park in top-level "Idle" / semaphore-wait samples — waiting, not work.
                    var name = view.GetItemName(id);
                    if (name == "Idle" || name.StartsWith("Semaphore.WaitForSignal", StringComparison.Ordinal)) continue;
                    sum += view.GetItemColumnDataAsDouble(id, HierarchyFrameDataView.columnTotalTime);
                }
                return sum;
            }
        }

        /// <summary>
        /// GPU frame time (ms) only when GPU samples were really gathered for
        /// the frame, else null with <paramref name="note"/> saying why
        /// (frameGpuTimeMs alone falls back to the CPU frame time).
        /// </summary>
        public static double? GpuFrameMs(int frame, out string note)
        {
            note = null;
            double gpu, main;
            using (var raw = ProfilerDriver.GetRawFrameDataView(frame, 0))
            {
                if (raw == null || !raw.valid) { note = "Frame not available."; return null; }
                gpu = raw.frameGpuTimeMs;
                main = raw.frameTimeMs;
            }
            return ProfilerSessionRules.GpuMs(gpu, main, GpuAvailabilityState(frame), out note);
        }

        private static MethodInfo s_GpuState;
        private static bool s_GpuStateBound;

        /// <summary>ProfilerDriver.GetGpuStatisticsAvailabilityState(frame) as flags, or -1 when the API is missing.</summary>
        public static int GpuAvailabilityState(int frame)
        {
            if (!s_GpuStateBound)
            {
                s_GpuStateBound = true;
                try { s_GpuState = typeof(ProfilerDriver).GetMethod("GetGpuStatisticsAvailabilityState", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(int) }, null); }
                catch { s_GpuState = null; }
            }
            if (s_GpuState == null) return -1;
            try { return Convert.ToInt32(s_GpuState.Invoke(null, new object[] { frame }), CultureInfo.InvariantCulture); }
            catch { return -1; }
        }

        /// <summary>
        /// Walk one thread of one frame depth-first (merged hierarchy view),
        /// calling <paramref name="sink"/> for every item. When the frame also
        /// contains PlayerLoop, the EditorLoop subtree is skipped unless
        /// <paramref name="includeEditorLoop"/>. Returns false when the frame
        /// or thread is not available.
        /// </summary>
        public static bool Walk(int frame, ProfilerThreadRef thread, bool includeEditorLoop, Action<ProfilerNode> sink, out bool skippedEditorLoop)
        {
            skippedEditorLoop = false;
            using (var view = ProfilerDriver.GetHierarchyFrameDataView(frame, thread.Index,
                       HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName, HierarchyFrameDataView.columnDontSort, false))
            {
                if (view == null || !view.valid) return false;
                var threadName = thread.Name ?? view.threadName;
                var top = new List<int>();
                view.GetItemChildren(view.GetRootItemID(), top);
                var hasPlayerLoop = false;
                foreach (var id in top)
                    if (string.Equals(view.GetItemName(id), "PlayerLoop", StringComparison.Ordinal)) { hasPlayerLoop = true; break; }
                var ancestors = new List<string>(32);
                foreach (var id in top)
                {
                    if (!includeEditorLoop && hasPlayerLoop && string.Equals(view.GetItemName(id), "EditorLoop", StringComparison.Ordinal))
                    {
                        skippedEditorLoop = true;
                        continue;
                    }
                    Recurse(view, id, ancestors, threadName, false, ScriptContext.None, sink);
                }
                return true;
            }
        }

        private static void Recurse(HierarchyFrameDataView view, int id, List<string> ancestors, string thread, bool underEditor, ScriptContext context, Action<ProfilerNode> sink)
        {
            var name = view.GetItemName(id);
            var flags = (int)view.GetItemMarkerFlags(id);
            var category = CategoryName(view, view.GetItemCategoryIndex(id));
            var node = new ProfilerNode
            {
                Name = name,
                Thread = thread,
                TotalMs = view.GetItemColumnDataAsDouble(id, HierarchyFrameDataView.columnTotalTime),
                SelfMs = view.GetItemColumnDataAsDouble(id, HierarchyFrameDataView.columnSelfTime),
                Calls = (int)view.GetItemColumnDataAsDouble(id, HierarchyFrameDataView.columnCalls),
                GcBytes = (long)view.GetItemColumnDataAsDouble(id, HierarchyFrameDataView.columnGcMemory),
                Kind = MarkerClassifier.Classify(name, flags, category, underEditor, context),
                Ancestors = ancestors
            };
            sink(node);
            if (!view.HasItemChildren(id)) return;
            var children = new List<int>();
            view.GetItemChildren(id, children);
            ancestors.Add(name);
            var childUnderEditor = underEditor || MarkerClassifier.IsEditorRoot(name, flags);
            var childContext = MarkerClassifier.ChildContext(name, flags, context);
            foreach (var c in children) Recurse(view, c, ancestors, thread, childUnderEditor, childContext, sink);
            ancestors.RemoveAt(ancestors.Count - 1);
        }

        private static string CategoryName(FrameDataView view, ushort index)
        {
            if (s_CategoryNames.TryGetValue(index, out var n)) return n;
            try { n = view.GetCategoryInfo(index).name; } catch { n = ""; }
            s_CategoryNames[index] = n ?? "";
            return n;
        }

        // ─── Per-frame counters (frame_summary) ───────────────────

        /// <summary>Counter name → output key. Values come from the frame's main-thread counter samples.</summary>
        public static readonly string[][] SummaryCounters =
        {
            new[] { "Batches Count", "batches" },
            new[] { "SetPass Calls Count", "setPassCalls" },
            new[] { "Draw Calls Count", "drawCalls" },
            new[] { "Triangles Count", "triangles" },
            new[] { "Vertices Count", "vertices" },
            new[] { "Shadow Casters Count", "shadowCasters" },
            new[] { "GC Allocated In Frame", "gcAllocatedInFrameBytes" },
            new[] { "GC Allocation In Frame Count", "gcAllocationsInFrame" },
            new[] { "GC Used Memory", "gcUsedBytes" },
            new[] { "GC Reserved Memory", "gcReservedBytes" },
            new[] { "Total Used Memory", "totalUsedBytes" },
            new[] { "Total Reserved Memory", "totalReservedBytes" },
            new[] { "System Used Memory", "systemUsedBytes" },
            new[] { "Gfx Used Memory", "gfxUsedBytes" },
            new[] { "Texture Memory", "textureBytes" },
            new[] { "Mesh Memory", "meshBytes" }
        };

        public static Dictionary<string, object> FrameCounters(int frame, out List<object> missing)
        {
            missing = new List<object>();
            var d = new Dictionary<string, object>();
            using (var raw = ProfilerDriver.GetRawFrameDataView(frame, 0))
            {
                if (raw == null || !raw.valid) return d;
                foreach (var pair in SummaryCounters)
                {
                    var id = raw.GetMarkerId(pair[0]);
                    if (id != FrameDataView.invalidMarkerId && raw.HasCounterValue(id))
                    {
                        d[pair[1]] = raw.GetCounterValueAsLong(id);
                        continue;
                    }
                    missing.Add(pair[0]);
                }

                // Newer Unity 6 releases split the totals into per-path counters
                // ("Standard Draw Calls Count", "SRP Batcher Draw Calls Count",
                // "Static Batches Count", …): derive the draw-call total and
                // report the non-zero parts.
                // The legacy totals can also exist but read 0 there, so always look.
                {
                    var markers = new List<FrameDataView.MarkerInfo>();
                    try { raw.GetMarkers(markers); } catch { }
                    var drawParts = new Dictionary<string, object>();
                    var batchParts = new Dictionary<string, object>();
                    long drawSum = 0;
                    foreach (var m in markers)
                    {
                        if (string.IsNullOrEmpty(m.name)) continue;
                        var isDraw = m.name.EndsWith(" Draw Calls Count", StringComparison.Ordinal);
                        var isBatch = m.name.EndsWith(" Batches Count", StringComparison.Ordinal);
                        if (!isDraw && !isBatch) continue;
                        if (!raw.HasCounterValue(m.id)) continue;
                        var v = raw.GetCounterValueAsLong(m.id);
                        if (isDraw)
                        {
                            // Each submission path counts its own draws; the total is their sum.
                            if (v > 0) drawParts[m.name] = v;
                            drawSum += v;
                        }
                        else if (v > 0) batchParts[m.name] = v;
                    }
                    var legacyDraws = d.TryGetValue("drawCalls", out var dc) && dc is long l ? l : -1;
                    if (drawParts.Count > 0 && legacyDraws <= 0)
                    {
                        d["drawCalls"] = drawSum;
                        d["drawCallsDerived"] = "sum of the per-path '… Draw Calls Count' counters";
                        missing.Remove("Draw Calls Count");
                        if (d.TryGetValue("batches", out var b) && b is long bl && bl == 0)
                        {
                            d.Remove("batches");
                            d["batchesNote"] = "'Batches Count' reads 0 in this Unity version (totals moved to per-path counters); see drawCalls / batchesByType.";
                        }
                    }
                    if (drawParts.Count > 0) d["drawCallsByType"] = drawParts;
                    if (batchParts.Count > 0) d["batchesByType"] = batchParts;
                }
            }
            return d;
        }
    }
}

#endif
