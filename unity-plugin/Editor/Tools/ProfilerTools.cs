// ProfilerTools — manage_profiler: memory / GC / frame-timing reads, profiler
// recording (start / stop / status / clear / save / load), live counters via
// ProfilerRecorder, and Memory Profiler snapshots. Analysis of the recorded
// frames lives in analyze_profiler (ProfilerAnalysisTools.cs); the Frame
// Debugger in frame_debugger (FrameDebuggerTools.cs).
//
// Long operations (start {wait:true}, counters, memory_snapshot) are async:
// they stream progress, honour unity_cancel, work with detach:true, and never
// leave the profiler recording when they end early (finally → stop).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Unity.Profiling;
using Unity.Profiling.LowLevel;
using Unity.Profiling.LowLevel.Unsafe;

using UnityEditor;

using UnityEngine;
using UnityEngine.Profiling;

namespace UnityMCP
{
    internal static class ProfilerTools
    {
        internal const string NoDataCode = "NO_PROFILER_DATA";

        [MCPTool("manage_profiler", Description = "Profile Unity. Sample performance and memory or save and load recordings. Deep profiling adds overhead. Use analyze_profiler for .data and analyze_memory for .snap. Unfocused recording may need auto-tick.",
            Details = "Profiler recording, live counters and memory: memory_summary / asset_memory / frame_timing / gc_info (instant reads); start (record play mode or the editor with profileEditor; modules, deep, maxFrames (default 300, auto-stop), durationSeconds, wait:true blocks until done) / stop / status / clear / save / load (.data captures); counters (sample ProfilerRecorder counters over N frames: draw calls, batches, SetPass, triangles, GC, memory, main-thread ms → avg/min/max/p95) / list_counters; memory_snapshot (.snap via the Memory Profiler API; read them with analyze_memory) / list_snapshots. Analyse recordings with analyze_profiler. An unfocused editor records at full rate only with manage_editor set_auto_tick {mode:'always'}.", Tags = new[] { "observability/performance" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "memory_summary", "asset_memory", "frame_timing", "gc_info", "capture_player", "start", "stop", "status", "clear", "save", "save_comparison", "load", "counters", "list_counters", "memory_snapshot", "list_snapshots" }, Description = "save_comparison: save main-thread frame times and marker costs to a new project-relative .json path for analyze_profiler compare.")]
        [MCPParam("snapshotPath", Description = "capture_player: optional new project-relative .json for comparing the verified gameplay frames.")]
        [MCPParam("from", Type = "number", Description = "save_comparison: first frame (negative counts back from the end).")]
        [MCPParam("to", Type = "number", Description = "save_comparison: last frame, inclusive.")]
        [MCPParam("proof", Description = "capture_player: native PlayerConnection challenge issued by unity_profile_player.")]
        [MCPParam("playerPid", Type = "number", Description = "capture_player: exact local development player PID.")]
        [MCPParam("processStartedAt", Description = "capture_player: exact process start time in UTC.")]
        [MCPParam("marker", Description = "capture_player: exact main-thread gameplay sample to measure.")]
        [MCPParam("gcCallStacks", Type = "boolean", Description = "capture_player: collect main-thread GC.Alloc call stacks.")]
        [MCPParam("profileEditor", Type = "boolean", Description = "start: profile the editor itself (edit mode, inspectors, editor scripts) instead of Play mode (default false = Play mode; frames are captured while playing).")]
        [MCPParam("modules", Type = "array", ItemType = "string", Description = "start: enable exactly these modules (CPU always on): CPU, GPU, Rendering, Memory, Audio, Video, Physics, Physics2D, UI, UIDetails, GlobalIllumination, VirtualTexturing, NetworkMessages, NetworkOperations. Default: the current set + CPU, Rendering, Memory. Restored on stop.")]
        [MCPParam("deep", Type = "boolean", Description = "start: deep profiling — instruments every managed call (2-10x slower, inflated timings; reloads scripts; Edit mode only). Switched off again on stop.")]
        [MCPParam("maxFrames", Type = "number", Description = "start: auto-stop after this many frames (default 300; 0 = until stop). A capture never wraps: it stops when the profiler's frame history is full.")]
        [MCPParam("durationSeconds", Type = "number", Description = "start: auto-stop after this many seconds.")]
        [MCPParam("wait", Type = "boolean", Description = "start: block until maxFrames/durationSeconds, then stop and return the status (progress + unity_cancel; detach:true for long captures). Play-mode captures must already be playing.")]
        [MCPParam("clear", Type = "boolean", Description = "start: clear previously captured frames first (default true).")]
        [MCPParam("stopOnPlayModeExit", Type = "boolean", Description = "start: stop a Play-mode capture when play mode exits, so edit-mode frames never push the captured frames out of the buffer (default true).")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "start {wait}/counters/memory_snapshot: give up after this many seconds (defaults: wait 120, counters 30, memory_snapshot 300).")]
        [MCPParam("path", Description = "save/load: project-relative capture path (.data; load also reads .raw player logs). memory_snapshot: .snap path (default MemoryCaptures/mcp-<timestamp>.snap). list_snapshots: folder (default MemoryCaptures).")]
        [MCPParam("overwrite", Type = "boolean", Description = "save/memory_snapshot: replace an existing file (default false).")]
        [MCPParam("reloadScripts", Type = "boolean", Description = "stop: after a deep-profiling session, reload scripts now to remove the instrumentation (do it after analysing/saving: the reload records editor frames into the buffer).")]
        [MCPParam("keepExisting", Type = "boolean", Description = "load: append to the frames already captured instead of replacing them (default false).")]
        [MCPParam("names", Type = "array", ItemType = "string", Description = "counters: counter/marker names, optionally 'Category/Name' (default: Render batches/SetPass/draw calls/triangles/vertices, GC + total memory, main-thread and frame-time counters). list_counters shows what exists.")]
        [MCPParam("frames", Type = "number", Description = "counters: frames to sample (default 60, max 1000).")]
        [MCPParam("category", Description = "list_counters: only this profiler category (Render, Memory, Scripts, Internal, …).")]
        [MCPParam("filter", Description = "list_counters: case-insensitive substring of the name.")]
        [MCPParam("kind", EnumValues = new[] { "counters", "markers", "all" }, Description = "list_counters: counters only (default), markers only, or all.")]
        [MCPParam("limit", Type = "number", Description = "list_counters (default 200) / list_snapshots (default 20): maximum rows.")]
        [MCPParam("captureFlags", Type = "array", ItemType = "string", Description = "memory_snapshot: ManagedObjects, NativeObjects, NativeAllocations, NativeAllocationSites, NativeStackTraces (default the first three).")]
        internal static object ManageProfiler(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

#if UNITY_2022_3_OR_NEWER
            if (ProfilerComparison.Importing && new[] { "capture_player", "start", "stop", "clear", "save", "save_comparison", "load" }.Contains(action))
                return ToolError.Make("PROFILER_BUSY", "Reading a native capture for comparison.", "Wait for the comparison to finish.", true);
#endif
            if (action == "capture_player")
            {
#if UNITY_6000_0_OR_NEWER
                return StandaloneProfilerWindow.Start(args);
#else
                return ToolError.NotSupported("Standalone profiler capture requires Unity 6.");
#endif
            }
#if UNITY_6000_0_OR_NEWER
            if (StandaloneProfilerWindow.Active && (action == "start" || action == "stop" || action == "clear" || action == "load" || action == "save" || action == "save_comparison"))
                return ToolError.Make("PROFILER_BUSY", "A standalone capture owns the Profiler.", "Wait for capture completion.", true);
#endif
            switch (action)
            {
                case "memory_summary":
                    {
                        var totalReserved = Profiler.GetTotalReservedMemoryLong();
                        var totalAllocated = Profiler.GetTotalAllocatedMemoryLong();
                        var totalUnused = Profiler.GetTotalUnusedReservedMemoryLong();
                        var monoHeap = Profiler.GetMonoHeapSizeLong();
                        var monoUsed = Profiler.GetMonoUsedSizeLong();
                        var gfxReserved = Profiler.GetAllocatedMemoryForGraphicsDriver();

                        return new Dictionary<string, object>
                    {
                        { "totalReservedMB", totalReserved / (1024.0 * 1024.0) },
                        { "totalAllocatedMB", totalAllocated / (1024.0 * 1024.0) },
                        { "totalUnusedMB", totalUnused / (1024.0 * 1024.0) },
                        { "monoHeapMB", monoHeap / (1024.0 * 1024.0) },
                        { "monoUsedMB", monoUsed / (1024.0 * 1024.0) },
                        { "graphicsDriverMB", gfxReserved / (1024.0 * 1024.0) },
                        { "systemMemoryMB", SystemInfo.systemMemorySize },
                        { "graphicsMemoryMB", SystemInfo.graphicsMemorySize }
                    };
                    }

                case "asset_memory":
                    {
                        var textures = Resources.FindObjectsOfTypeAll<Texture>();
                        long textureMemory = 0;
                        int textureCount = 0;
                        foreach (var tex in textures)
                        {
                            textureMemory += Profiler.GetRuntimeMemorySizeLong(tex);
                            textureCount++;
                        }

                        var meshes = Resources.FindObjectsOfTypeAll<Mesh>();
                        long meshMemory = 0;
                        int meshCount = 0;
                        foreach (var mesh in meshes)
                        {
                            meshMemory += Profiler.GetRuntimeMemorySizeLong(mesh);
                            meshCount++;
                        }

                        var materials = Resources.FindObjectsOfTypeAll<Material>();
                        long matMemory = 0;
                        int matCount = 0;
                        foreach (var mat in materials)
                        {
                            matMemory += Profiler.GetRuntimeMemorySizeLong(mat);
                            matCount++;
                        }

                        var audioClips = Resources.FindObjectsOfTypeAll<AudioClip>();
                        long audioMemory = 0;
                        int audioCount = 0;
                        foreach (var clip in audioClips)
                        {
                            audioMemory += Profiler.GetRuntimeMemorySizeLong(clip);
                            audioCount++;
                        }

                        return new Dictionary<string, object>
                    {
                        { "textures", new Dictionary<string, object>
                            { { "count", textureCount }, { "memoryMB", textureMemory / (1024.0 * 1024.0) } }
                        },
                        { "meshes", new Dictionary<string, object>
                            { { "count", meshCount }, { "memoryMB", meshMemory / (1024.0 * 1024.0) } }
                        },
                        { "materials", new Dictionary<string, object>
                            { { "count", matCount }, { "memoryMB", matMemory / (1024.0 * 1024.0) } }
                        },
                        { "audioClips", new Dictionary<string, object>
                            { { "count", audioCount }, { "memoryMB", audioMemory / (1024.0 * 1024.0) } }
                        }
                    };
                    }

                case "frame_timing":
                    {
                        if (!Application.isPlaying)
                        {
                            return new Dictionary<string, object>
                        {
                            { "isPlaying", false },
                            { "message", "Frame timing is only meaningful during Play mode. Current editor frame stats provided." },
                            { "targetFrameRate", Application.targetFrameRate },
                            { "vSyncCount", QualitySettings.vSyncCount },
                            { "qualityLevel", QualitySettings.names[QualitySettings.GetQualityLevel()] }
                        };
                        }

                        return new Dictionary<string, object>
                    {
                        { "isPlaying", true },
                        { "deltaTime", Time.deltaTime },
                        { "smoothDeltaTime", Time.smoothDeltaTime },
                        { "fps", 1f / Time.smoothDeltaTime },
                        { "frameCount", Time.frameCount },
                        { "realtimeSinceStartup", Time.realtimeSinceStartup },
                        { "timeScale", Time.timeScale },
                        { "targetFrameRate", Application.targetFrameRate },
                        { "vSyncCount", QualitySettings.vSyncCount }
                    };
                    }

                case "gc_info":
                    {
                        var gcCount = new int[GC.MaxGeneration + 1];
                        for (int i = 0; i <= GC.MaxGeneration; i++)
                            gcCount[i] = GC.CollectionCount(i);

                        return new Dictionary<string, object>
                    {
                        { "totalMemoryMB", GC.GetTotalMemory(false) / (1024.0 * 1024.0) },
                        { "maxGeneration", GC.MaxGeneration },
                        { "collectionCounts", gcCount },
                        { "monoHeapMB", Profiler.GetMonoHeapSizeLong() / (1024.0 * 1024.0) },
                        { "monoUsedMB", Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0) }
                    };
                    }

                case "list_counters":
                    return ListCounters(args);

                case "counters":
                    {
                        var error = ValidateCountersArgs(args, out var names, out var frames, out var timeout);
                        if (error != null) return error;
                        return CountersAsync(names, frames, timeout);
                    }

                case "list_snapshots":
                    return ListSnapshots(args);

#if UNITY_2022_3_OR_NEWER
                case "start":
                    {
                        var error = ParseStartOptions(args, out var options, out var wait, out var timeout);
                        if (error != null) return error;
                        if (!wait) return ProfilerSession.Start(options);
                        return RecordAndWaitAsync(options, timeout);
                    }

                case "stop":
                    return ProfilerSession.Stop("stopped by manage_profiler stop", ToolRegistry.GetBool(args, "reloadScripts"));

                case "status":
                    return ProfilerSession.Describe();

                case "clear":
                    {
                        UnityEditorInternal.ProfilerDriver.ClearAllFrames();
                        ProfilerSession.ForgetRange();
                        ProfilerSession.RestoreHistoryIfPending();
                        var d = ProfilerSession.Describe();
                        d["cleared"] = true;
                        return d;
                    }

                case "save":
                    return SaveCapture(args);
                case "save_comparison":
                    return ProfilerAnalysisTools.ExportSnapshot(args);

                case "load":
                    return LoadCapture(args);

                case "memory_snapshot":
                    {
                        var error = PrepareSnapshot(args, out var fullPath, out var flags, out var timeout);
                        if (error != null) return error;
                        return MemorySnapshotAsync(fullPath, flags, timeout);
                    }
#else
                case "start":
                case "stop":
                case "status":
                case "clear":
                case "save":
                case "load":
                case "memory_snapshot":
                    return ToolError.NotSupported($"manage_profiler {action} needs Unity 2022.3 or newer (this editor: {Application.unityVersion}).");
#endif

                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        // ─── Paths ─────────────────────────────────────────────────

        internal static string ProjectRoot => Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));

        /// <summary>
        /// Project-confined path resolution for capture files. Absolute paths
        /// inside the project are accepted; <paramref name="defaultExt"/> is
        /// appended when the path has no extension.
        /// </summary>
        internal static Dictionary<string, object> ResolveCapturePath(string path, string defaultExt, string[] allowedExts, out string fullPath)
        {
            fullPath = null;
            if (string.IsNullOrWhiteSpace(path))
                return ToolError.InvalidArgs("'path' is required.", null, $"Pass a project-relative path such as 'ProfilerCaptures/run{defaultExt}'.");
            var rel = path.Trim().Replace('\\', '/');
            if (Path.IsPathRooted(rel))
            {
                var root = ProjectRoot.Replace('\\', '/').TrimEnd('/') + "/";
                var abs = Path.GetFullPath(rel).Replace('\\', '/');
                if (!abs.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"'{path}' is outside the project.", "Use a path inside the project folder (e.g. 'ProfilerCaptures/run.data').", false);
                rel = abs.Substring(root.Length);
            }
            var ext = Path.GetExtension(rel);
            if (string.IsNullOrEmpty(ext)) { rel += defaultExt; ext = defaultExt; }
            if (!allowedExts.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
                return ToolError.InvalidArgs($"'{path}' must end in {string.Join(" or ", allowedExts)}.", null,
                    defaultExt == ".data" ? "Profiler captures are saved as .data (Unity's Profiler window format); .raw is the player-side binary log, which load can read." : null);
            if (!ProjectPathResolver.TryResolveProjectPath(rel, false, out fullPath, out var err))
                return ToolError.Make(ToolErrorCodes.PathOutsideRoot, err, "Use a project-relative path such as 'ProfilerCaptures/run.data'.", false);
            return null;
        }

        internal static string ToProjectRelative(string fullPath)
        {
            var root = ProjectRoot.Replace('\\', '/').TrimEnd('/') + "/";
            var p = fullPath.Replace('\\', '/');
            return p.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? p.Substring(root.Length) : p;
        }

        // ─── start / wait ──────────────────────────────────────────

#if UNITY_2022_3_OR_NEWER
        internal static Dictionary<string, object> ParseStartOptions(Dictionary<string, object> args, out ProfilerStartOptions options, out bool wait, out int timeoutSeconds)
        {
            options = new ProfilerStartOptions
            {
                ProfileEditor = ToolRegistry.GetBool(args, "profileEditor"),
                Deep = ToolRegistry.GetBool(args, "deep"),
                Clear = ToolRegistry.GetBool(args, "clear", true),
                StopOnPlayModeExit = ToolRegistry.GetBool(args, "stopOnPlayModeExit", true),
                MaxFrames = ProfilerArgs.OptInt(args, "maxFrames") ?? ProfilerSession.DefaultMaxFrames,
                DurationSeconds = ProfilerArgs.OptDouble(args, "durationSeconds") ?? 0
            };
            wait = ToolRegistry.GetBool(args, "wait");
            var problems = ValidateStart(options.MaxFrames, options.DurationSeconds, wait, options.Deep, args.ContainsKey("maxFrames"));
            timeoutSeconds = ProfilerArgs.OptInt(args, "timeoutSeconds")
                             ?? (options.DurationSeconds > 0 ? (int)Math.Ceiling(options.DurationSeconds) + 60 : 120);
            timeoutSeconds = Math.Max(1, Math.Min(3600, timeoutSeconds));

            var moduleNames = ProfilerArgs.StringList(args, "modules");
            if (moduleNames.Count > 0)
            {
                options.Modules = new List<ProfilerArea>();
                var valid = Enum.GetNames(typeof(ProfilerArea));
                foreach (var m in moduleNames)
                {
                    if (Enum.TryParse(m, true, out ProfilerArea area) && Enum.IsDefined(typeof(ProfilerArea), area))
                        options.Modules.Add(area);
                    else
                    {
                        var s = StringSuggest.Closest(m, valid);
                        problems.Add($"Unknown module '{m}'{(s != null ? $" (did you mean '{s}'?)" : "")}; valid: {string.Join(", ", valid)}.");
                    }
                }
            }
            return problems.Count == 0 ? null : ToolError.InvalidArgs(string.Join(" ", problems));
        }
#endif

        /// <summary>Pure start-argument checks (unit-tested).</summary>
        internal static List<string> ValidateStart(int maxFrames, double durationSeconds, bool wait, bool deep, bool maxFramesGiven)
        {
            var problems = new List<string>();
            if (maxFrames < 0) problems.Add("'maxFrames' must be >= 0 (0 = record until stop).");
            if (durationSeconds < 0) problems.Add("'durationSeconds' must be >= 0.");
            if (wait && deep) problems.Add("'wait' cannot be combined with 'deep': switching deep profiling on reloads scripts, which would abort the wait. Start with deep:true first, then call start again with wait:true (deep stays on).");
            if (wait && maxFrames == 0 && durationSeconds <= 0)
                problems.Add("'wait' needs an end condition: pass maxFrames > 0 or durationSeconds > 0.");
            return problems;
        }

#if UNITY_2022_3_OR_NEWER
        private static async Task<object> RecordAndWaitAsync(ProfilerStartOptions options, int timeoutSeconds)
        {
            var started = ProfilerSession.Start(options);
            if (ToolError.IsError(started, out _)) return started;

            var outcome = "completed";
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            try
            {
                while (ProfilerSession.McpSessionActive)
                {
                    if (McpCancellation.IsCancellationRequested) { outcome = "canceled"; break; }
                    if (DateTime.UtcNow > deadline) { outcome = "timeout"; break; }
                    EditorAutoTick.ArmAuto(1000);
                    var frames = ProfilerSession.SessionFrames();
                    McpProgress.Report("manage_profiler", $"recording: {frames} frame(s)",
                        frames, options.MaxFrames > 0 ? options.MaxFrames : (double?)null);
                    await Task.Delay(100);
                }
            }
            finally
            {
                // Whatever happened, the profiler does not keep recording.
                if (ProfilerSession.McpSessionActive)
                    ProfilerSession.Stop(outcome == "completed" ? "wait ended" : "wait " + outcome);
            }

            var d = ProfilerSession.Describe();
            d["outcome"] = outcome;
            if (outcome == "canceled") d["canceled"] = true;
            if (outcome == "timeout")
                d["note"] = !options.ProfileEditor && !EditorApplication.isPlaying
                    ? "Timed out: the capture targets Play mode but the editor is not playing, so no frames arrived. Enter play mode first, or pass profileEditor:true."
                    : $"Timed out after {timeoutSeconds}s before maxFrames/durationSeconds was reached (an unfocused editor ticks slowly — manage_editor set_auto_tick {{mode:'always'}}). The frames captured so far are kept.";
            d["next"] = "analyze_profiler {action:'top_markers'} | {action:'spikes'} | {action:'gc'} on the captured frames.";
            return d;
        }

        // ─── save / load ───────────────────────────────────────────

        private static object SaveCapture(Dictionary<string, object> args)
        {
            var error = ResolveCapturePath(ToolRegistry.GetString(args, "path"), ".data", new[] { ".data" }, out var full);
            if (error != null) return error;
            if (!ProfilerFrameData.HasFrames)
                return ToolError.Make(NoDataCode, "No profiler frames are captured; nothing to save.", "Record first: manage_profiler start.", false);
            if (File.Exists(full) && !ToolRegistry.GetBool(args, "overwrite"))
                return ToolError.Make("FILE_EXISTS", $"'{ToProjectRelative(full)}' already exists.", "Pass overwrite:true to replace it, or choose another path.", false);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            var before = File.Exists(full) ? File.GetLastWriteTimeUtc(full) : DateTime.MinValue;
            UnityEditorInternal.ProfilerDriver.SaveProfile(full);
            if (!File.Exists(full) || File.GetLastWriteTimeUtc(full) < before)
                return ToolError.Make(ToolErrorCodes.ToolError, "ProfilerDriver.SaveProfile did not write the file.", "Check the editor log; the path may not be writable.", true);
            var d = ProfilerSession.Describe();
            d["saved"] = ToProjectRelative(full);
            d["sizeBytes"] = new FileInfo(full).Length;
            return d;
        }

        private static object LoadCapture(Dictionary<string, object> args)
        {
            var error = ResolveCapturePath(ToolRegistry.GetString(args, "path"), ".data", new[] { ".data", ".raw" }, out var full);
            if (error != null) return error;
            if (!File.Exists(full))
                return ToolError.NotFound($"Capture '{ToProjectRelative(full)}'", null, "manage_profiler save writes captures; check the path.");
            var stoppedFirst = false;
            if (UnityEditorInternal.ProfilerDriver.enabled)
            {
                ProfilerSession.Stop("stopped to load a capture", false, false);
                stoppedFirst = true;
            }
            var keepExisting = ToolRegistry.GetBool(args, "keepExisting");
            // Replacing the frames: the user's frame-history length applies again (kept frames keep the raised one).
            if (!keepExisting) ProfilerSession.RestoreHistoryIfPending();
            var ok = UnityEditorInternal.ProfilerDriver.LoadProfile(full, keepExisting);
            ProfilerSession.ForgetRange();
            if (!ok)
                return ToolError.Make(ToolErrorCodes.ToolError, $"ProfilerDriver.LoadProfile failed for '{ToProjectRelative(full)}'.", "The file may be from an incompatible Unity version or corrupt.", false);
            var d = ProfilerSession.Describe();
            d["loaded"] = ToProjectRelative(full);
            if (stoppedFirst) d["note"] = "Recording was stopped before loading.";
            return d;
        }
#endif

        // ─── counters ──────────────────────────────────────────────

        internal static readonly string[] DefaultCounters =
        {
            "Render/Batches Count", "Render/SetPass Calls Count", "Render/Draw Calls Count", "Render/Triangles Count", "Render/Vertices Count",
            "Memory/GC Allocated In Frame", "Memory/GC Used Memory", "Memory/GC Reserved Memory", "Memory/Total Used Memory", "Memory/System Used Memory",
            "Internal/Main Thread", "CPU Main Thread Frame Time", "CPU Render Thread Frame Time", "GPU Frame Time"
        };

        internal static Dictionary<string, object> ValidateCountersArgs(Dictionary<string, object> args, out List<string> names, out int frames, out int timeoutSeconds)
        {
            names = ProfilerArgs.StringList(args, "names");
            var f = ProfilerArgs.OptInt(args, "frames") ?? 60;
            timeoutSeconds = Math.Max(1, Math.Min(600, ProfilerArgs.OptInt(args, "timeoutSeconds") ?? 30));
            frames = f;
            if (f < 1 || f > 1000)
                return ToolError.InvalidArgs($"'frames' must be between 1 and 1000 (got {f}).");
            return null;
        }

        private sealed class CounterSlot
        {
            public string Requested;
            public string Name;
            public string Category;
            public string Unit;
            public ProfilerMarkerDataType DataType;
            public ProfilerRecorder Recorder;
            /// <summary>Sampled only to feed a synthesized row (draw-call total), not listed itself.</summary>
            public bool Hidden;
        }

        private static Dictionary<string, List<ProfilerRecorderDescription>> AvailableByName()
        {
            var handles = new List<ProfilerRecorderHandle>();
            ProfilerRecorderHandle.GetAvailable(handles);
            var map = new Dictionary<string, List<ProfilerRecorderDescription>>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in handles)
            {
                ProfilerRecorderDescription desc;
                try { desc = ProfilerRecorderHandle.GetDescription(h); } catch { continue; }
                var name = desc.Name;
                if (string.IsNullOrEmpty(name)) continue;
                foreach (var key in new[] { name, desc.Category.Name + "/" + name })
                {
                    if (!map.TryGetValue(key, out var list)) map[key] = list = new List<ProfilerRecorderDescription>();
                    list.Add(desc);
                }
            }
            return map;
        }

        private static async Task<object> CountersAsync(List<string> requested, int frames, int timeoutSeconds)
        {
            var useDefaults = requested.Count == 0;
            var names = useDefaults ? DefaultCounters.ToList() : requested;
            var available = AvailableByName();
            var slots = new List<CounterSlot>();
            var missing = new List<object>();
            var outcome = "completed";
            try
            {
                foreach (var n in names)
                {
                    if (!available.TryGetValue(n, out var descs) || descs.Count == 0)
                    {
                        if (!useDefaults)
                        {
                            var s = StringSuggest.Closest(n, available.Keys, Math.Max(3, n.Length / 3));
                            missing.Add(s != null ? $"{n} (did you mean '{s}'?)" : n);
                        }
                        continue;
                    }
                    // Prefer a counter over a same-named marker.
                    // (Index search: a default ProfilerRecorderDescription has a null name pointer.)
                    var counterIndex = descs.FindIndex(x => (x.Flags & MarkerFlags.Counter) != 0);
                    var desc = descs[counterIndex >= 0 ? counterIndex : 0];
                    if (slots.Any(x => x.Name == desc.Name && x.Category == desc.Category.Name)) continue;
                    slots.Add(new CounterSlot
                    {
                        Requested = n,
                        Name = desc.Name,
                        Category = desc.Category.Name,
                        Unit = CounterMath.UnitToken(desc.UnitType.ToString()),
                        DataType = desc.DataType,
                        Recorder = ProfilerRecorder.StartNew(desc.Category, desc.Name, frames)
                    });
                }
                // Unity 6.x releases split "Draw Calls Count" into per-path counters
                // (the legacy total may be missing or read 0): sample those too and
                // report their per-frame sum.
                if (useDefaults)
                {
                    foreach (var kv in available)
                    {
                        if (kv.Key.IndexOf('/') >= 0 || !kv.Key.EndsWith(" Draw Calls Count", StringComparison.Ordinal)) continue;
                        var i = kv.Value.FindIndex(x => (x.Flags & MarkerFlags.Counter) != 0);
                        if (i < 0) continue;
                        var desc = kv.Value[i];
                        slots.Add(new CounterSlot
                        {
                            Requested = kv.Key,
                            Name = desc.Name,
                            Category = desc.Category.Name,
                            Unit = "count",
                            DataType = desc.DataType,
                            Hidden = true,
                            Recorder = ProfilerRecorder.StartNew(desc.Category, desc.Name, frames)
                        });
                    }
                }
                if (slots.Count == 0)
                    return ToolError.NotFound("Profiler counters " + string.Join(", ", names), null, "manage_profiler list_counters shows the available counters.");

                var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                while (true)
                {
                    var got = slots.Max(s => s.Recorder.Valid ? s.Recorder.Count : 0);
                    if (got >= frames) break;
                    if (McpCancellation.IsCancellationRequested) { outcome = "canceled"; break; }
                    if (DateTime.UtcNow > deadline) { outcome = "timeout"; break; }
                    EditorAutoTick.ArmAuto(1000);
                    McpProgress.Report("manage_profiler", $"sampling counters: {got}/{frames} frames", got, frames);
                    await Task.Delay(50);
                }

                var results = new List<object>();
                var sampled = 0;
                bool renderSampled = false, renderNonZero = false, frameTimingZero = false;
                var drawSum = new List<double>();
                var drawParts = new Dictionary<string, object>();
                foreach (var s in slots)
                {
                    var samples = new List<ProfilerRecorderSample>();
                    if (s.Recorder.Valid) s.Recorder.CopyTo(samples, false);
                    sampled = Math.Max(sampled, samples.Count);
                    var values = samples.Select(x => ToDouble(x.Value, s.DataType)).ToList();
                    if (string.Equals(s.Category, "Render", StringComparison.OrdinalIgnoreCase) && values.Count > 0)
                    {
                        renderSampled = true;
                        if (values.Any(v => v != 0)) renderNonZero = true;
                    }
                    if (s.Name.EndsWith("Frame Time", StringComparison.Ordinal) && values.Count > 0 && values.All(v => v == 0))
                        frameTimingZero = true;
                    if (s.Hidden)
                    {
                        for (var i = 0; i < values.Count; i++)
                        {
                            if (drawSum.Count <= i) drawSum.Add(0);
                            drawSum[i] += values[i];
                        }
                        if (values.Count > 0 && values.Any(v => v != 0)) drawParts[s.Name] = ProfilerStats.Round(values.Average(), 1);
                        continue;
                    }
                    var row = CounterMath.Summarize(values, s.Unit);
                    row = new Dictionary<string, object>(row);
                    var ordered = new Dictionary<string, object> { { "name", s.Name }, { "category", s.Category } };
                    foreach (var kv in row) ordered[kv.Key] = kv.Value;
                    results.Add(ordered);
                }
                if (slots.Any(x => x.Hidden))
                {
                    var synth = new Dictionary<string, object> { { "name", "Draw Calls (sum of per-path counters)" }, { "category", "Render" } };
                    foreach (var kv in CounterMath.Summarize(drawSum, "count")) synth[kv.Key] = kv.Value;
                    if (drawParts.Count > 0) synth["avgByPath"] = drawParts;
                    results.Insert(0, synth);
                }
                var d = new Dictionary<string, object>
                {
                    { "frames", sampled },
                    { "requestedFrames", frames },
                    { "isPlaying", EditorApplication.isPlaying },
                    { "counters", results },
                    { "outcome", outcome }
                };
                if (outcome == "canceled") d["canceled"] = true;
                if (outcome == "timeout")
                    d["note"] = sampled == 0
                        ? "No frames elapsed while sampling — the editor loop is idle (unfocused) or paused. Use manage_editor set_auto_tick {mode:'always'} or enter play mode."
                        : $"Only {sampled} of {frames} frames elapsed within {timeoutSeconds}s; stats cover those.";
                if (missing.Count > 0) d["missing"] = missing;
                var hints = new List<object>();
                if (!EditorApplication.isPlaying)
                    hints.Add("Edit mode: render counters describe editor repaints. Enter play mode for game numbers.");
                if (renderSampled && !renderNonZero)
                    hints.Add("Every Render counter read 0: nothing was rendered while sampling (batch-mode editor, no visible Game view, or no camera). 'CPU/GPU … Frame Time' counters also need Player Settings > Frame Timing Stats.");
                else if (frameTimingZero)
                    hints.Add("'CPU/GPU … Frame Time' counters read 0: they come from FrameTimingManager, which needs Player Settings > Frame Timing Stats (and a rendering Game view). 'Main Thread' is the profiler's own per-frame main-thread time.");
                if (hints.Count > 0) d["hints"] = hints;
                return d;
            }
            finally
            {
                foreach (var s in slots)
                {
                    try { s.Recorder.Dispose(); } catch { }
                }
            }
        }

        private static double ToDouble(long raw, ProfilerMarkerDataType type)
        {
            switch (type)
            {
                case ProfilerMarkerDataType.Float: return BitConverter.ToSingle(BitConverter.GetBytes((int)raw), 0);
                case ProfilerMarkerDataType.Double: return BitConverter.Int64BitsToDouble(raw);
                default: return raw;
            }
        }

        private static object ListCounters(Dictionary<string, object> args)
        {
            var category = ToolRegistry.GetString(args, "category").Trim();
            var filter = ToolRegistry.GetString(args, "filter").Trim();
            var kind = ToolRegistry.GetString(args, "kind", "counters");
            var limit = Math.Max(1, Math.Min(2000, ToolRegistry.GetInt(args, "limit", 200)));

            var handles = new List<ProfilerRecorderHandle>();
            ProfilerRecorderHandle.GetAvailable(handles);
            var rows = new List<Dictionary<string, object>>();
            var categories = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in handles)
            {
                ProfilerRecorderDescription desc;
                try { desc = ProfilerRecorderHandle.GetDescription(h); } catch { continue; }
                var isCounter = (desc.Flags & MarkerFlags.Counter) != 0;
                if (kind == "counters" && !isCounter) continue;
                if (kind == "markers" && isCounter) continue;
                var cat = desc.Category.Name ?? "";
                var name = desc.Name ?? "";
                if (!seen.Add(cat + "/" + name)) continue;
                categories[cat] = categories.TryGetValue(cat, out var c) ? c + 1 : 1;
                if (category.Length > 0 && !string.Equals(cat, category, StringComparison.OrdinalIgnoreCase)) continue;
                if (filter.Length > 0 && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                rows.Add(new Dictionary<string, object>
                {
                    { "name", name },
                    { "category", cat },
                    { "unit", CounterMath.UnitToken(desc.UnitType.ToString()) },
                    { "type", isCounter ? "counter" : "marker" }
                });
            }
            var ordered = rows.OrderBy(r => (string)r["category"], StringComparer.OrdinalIgnoreCase).ThenBy(r => (string)r["name"], StringComparer.OrdinalIgnoreCase).ToList();
            var d = new Dictionary<string, object>
            {
                { "kind", kind },
                { "total", ordered.Count },
                { "returned", Math.Min(limit, ordered.Count) },
                { "counters", ordered.Take(limit).Cast<object>().ToList() },
                { "categories", categories.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => (object)kv.Value) }
            };
            if (ordered.Count > limit) d["truncated"] = true;
            return d;
        }

        // ─── memory snapshots ──────────────────────────────────────

        internal const string SnapshotFolder = "MemoryCaptures";

        internal static bool MemoryProfilerPackageInstalled()
        {
            try
            {
                foreach (var p in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
                    if (p != null && p.name == "com.unity.memoryprofiler") return true;
            }
            catch { }
            return false;
        }

        private static string SnapshotHint() => MemoryProfilerPackageInstalled()
            ? "Analyse with analyze_memory summary / top_objects / by_type / compare / references (or open Window > Analysis > Memory Profiler)."
            : "Install com.unity.memoryprofiler (manage_packages add) to analyse .snap files with analyze_memory or Window > Analysis > Memory Profiler; analyze_memory live_memory works without it.";

#if UNITY_2022_3_OR_NEWER
        private static Dictionary<string, object> PrepareSnapshot(Dictionary<string, object> args, out string fullPath, out Unity.Profiling.Memory.CaptureFlags flags, out int timeoutSeconds)
        {
            fullPath = null;
            flags = Unity.Profiling.Memory.CaptureFlags.ManagedObjects | Unity.Profiling.Memory.CaptureFlags.NativeObjects | Unity.Profiling.Memory.CaptureFlags.NativeAllocations;
            timeoutSeconds = Math.Max(5, Math.Min(1800, ProfilerArgs.OptInt(args, "timeoutSeconds") ?? 300));
            var path = ToolRegistry.GetString(args, "path");
            if (string.IsNullOrWhiteSpace(path)) path = $"{SnapshotFolder}/mcp-{DateTime.Now:yyyyMMdd-HHmmss}.snap";
            var error = ResolveCapturePath(path, ".snap", new[] { ".snap" }, out fullPath);
            if (error != null) return error;
            if (File.Exists(fullPath) && !ToolRegistry.GetBool(args, "overwrite"))
                return ToolError.Make("FILE_EXISTS", $"'{ToProjectRelative(fullPath)}' already exists.", "Pass overwrite:true or choose another path.", false);

            var flagNames = ProfilerArgs.StringList(args, "captureFlags");
            if (flagNames.Count > 0)
            {
                flags = 0;
                var valid = Enum.GetNames(typeof(Unity.Profiling.Memory.CaptureFlags));
                var bad = new List<string>();
                foreach (var f in flagNames)
                {
                    if (Enum.TryParse(f, true, out Unity.Profiling.Memory.CaptureFlags parsed) && Enum.IsDefined(typeof(Unity.Profiling.Memory.CaptureFlags), parsed)) flags |= parsed;
                    else bad.Add(f);
                }
                if (bad.Count > 0)
                    return ToolError.InvalidArgs($"Unknown captureFlags: {string.Join(", ", bad)}; valid: {string.Join(", ", valid)}.");
            }
            return null;
        }

        private static async Task<object> MemorySnapshotAsync(string fullPath, Unity.Profiling.Memory.CaptureFlags flags, int timeoutSeconds)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            var done = new TaskCompletionSource<KeyValuePair<string, bool>>();
            var sw = Stopwatch.StartNew();
            McpProgress.Report("manage_profiler", "taking memory snapshot");
            Unity.Profiling.Memory.MemoryProfiler.TakeSnapshot(fullPath, (p, ok) => done.TrySetResult(new KeyValuePair<string, bool>(p, ok)), flags);

            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!done.Task.IsCompleted)
            {
                if (McpCancellation.IsCancellationRequested)
                    return new Dictionary<string, object>
                    {
                        { "canceled", true },
                        { "path", ToProjectRelative(fullPath) },
                        { "note", "The native capture cannot be aborted; it may still finish and write the file. Check list_snapshots." }
                    };
                if (DateTime.UtcNow > deadline)
                    return ToolError.Make(ToolErrorCodes.Timeout, $"The memory snapshot did not finish within {timeoutSeconds}s.",
                        "Large projects take longer: retry with a higher timeoutSeconds, or check list_snapshots — the capture may still complete.", true,
                        new Dictionary<string, object> { { "path", ToProjectRelative(fullPath) } });
                EditorAutoTick.ArmAuto(1000);
                McpProgress.Report("manage_profiler", $"taking memory snapshot ({sw.Elapsed.TotalSeconds:F0}s)");
                await Task.Delay(100);
            }

            var result = done.Task.Result;
            var written = !string.IsNullOrEmpty(result.Key) ? result.Key : fullPath;
            if (!result.Value || !File.Exists(written))
                return ToolError.Make(ToolErrorCodes.ToolError, "The memory snapshot failed.", "Check the editor log (Console) for the Memory Profiler error.", true);

            return new Dictionary<string, object>
            {
                { "path", ToProjectRelative(written) },
                { "sizeBytes", new FileInfo(written).Length },
                { "sizeMB", ProfilerStats.Round(ProfilerStats.BytesToMB(new FileInfo(written).Length), 2) },
                { "durationMs", sw.ElapsedMilliseconds },
                { "captureFlags", flags.ToString() },
                { "target", EditorApplication.isPlaying ? "editor (play mode)" : "editor" },
                { "memoryProfilerPackage", MemoryProfilerPackageInstalled() },
                { "hint", SnapshotHint() },
                { "next", $"analyze_memory {{action:'summary', snapshot:'{ToProjectRelative(written)}'}}; after the suspect action take another snapshot and run analyze_memory {{action:'compare'}}." }
            };
        }
#endif

        private static object ListSnapshots(Dictionary<string, object> args)
        {
            var folder = ToolRegistry.GetString(args, "path", SnapshotFolder);
            if (string.IsNullOrWhiteSpace(folder)) folder = SnapshotFolder;
            if (!ProjectPathResolver.TryResolveProjectPath(folder.Replace('\\', '/'), false, out var full, out var err))
                return ToolError.Make(ToolErrorCodes.PathOutsideRoot, err, "Pass a project-relative folder (default MemoryCaptures).", false);
            var limit = Math.Max(1, Math.Min(500, ToolRegistry.GetInt(args, "limit", 20)));
            var files = Directory.Exists(full)
                ? new DirectoryInfo(full).GetFiles("*.snap", SearchOption.TopDirectoryOnly).OrderByDescending(f => f.LastWriteTimeUtc).ToList()
                : new List<FileInfo>();
            return new Dictionary<string, object>
            {
                { "folder", ToProjectRelative(full) },
                { "total", files.Count },
                { "snapshots", files.Take(limit).Select(f => (object)new Dictionary<string, object>
                    {
                        { "path", ToProjectRelative(f.FullName) },
                        { "sizeMB", ProfilerStats.Round(ProfilerStats.BytesToMB(f.Length), 2) },
                        { "modified", f.LastWriteTimeUtc.ToString("o") }
                    }).ToList()
                },
                { "memoryProfilerPackage", MemoryProfilerPackageInstalled() },
                { "hint", SnapshotHint() }
            };
        }
    }
}

#endif
