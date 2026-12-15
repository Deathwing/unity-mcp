#if UNITY_EDITOR && UNITY_2022_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;

namespace UnityMCP
{
    // A portable snapshot stores all main-thread self times, including markers too
    // small to make either capture's top-N. Names, not native IDs, join two runs.
    internal static class ProfilerComparison
    {
        const string Format = "unity-mcp.cpu.v1";
        const int MaxSnapshotBytes = 32 * 1024 * 1024;
        static readonly string[] Extensions = { ".json", ".data", ".raw" };

        [Serializable] internal sealed class Cost { public string name; public double selfMs; }
        [Serializable] internal sealed class Settings
        {
            public string unityVersion, product, device, platform, graphicsApi, scriptingBackend, gcRecordMode;
        }
        [Serializable] internal sealed class Data
        {
            public string format;
            public double[] frameMs;
            public Cost[] markers;
            public Settings settings;
        }

        // Older Editors expose fewer metadata entries. Read the runtime's recorded
        // values when available. The current Editor's settings cannot describe an imported file.
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly MethodInfo ReadString = typeof(FrameDataView).GetMethod("GetProfilingSessionMetaDataStringLatest", Instance);
        static readonly MethodInfo ReadNumber = typeof(FrameDataView).GetMethod("GetProfilingSessionMetaDataLatest", Instance);
        static readonly PropertyInfo Session = typeof(FrameDataView).GetProperty("runtimeSessionId", Instance);

        // Loading a native file temporarily replaces the Editor's single frame buffer.
        // Other MCP profiler calls must not read or change that borrowed history.
        internal static bool Importing { get; private set; }

        static string Metadata(FrameDataView view, string entry, Type enumType = null)
        {
            var method = enumType == null ? ReadString : ReadNumber;
            if (method == null) return null;
            var keyType = method.GetParameters()[0].ParameterType;
            if (!Enum.IsDefined(keyType, entry)) return null;
            try
            {
                var value = (enumType == null ? method : method.MakeGenericMethod(typeof(int)))
                    .Invoke(view, new[] { Enum.Parse(keyType, entry) });
                if (value == null) return null;
                return enumType == null ? (string)value : Enum.ToObject(enumType, value).ToString();
            }
            catch (TargetInvocationException) { return null; }
        }

        internal sealed class Builder
        {
            readonly List<double> times = new List<double>();
            readonly Dictionary<string, double> costs = new Dictionary<string, double>(StringComparer.Ordinal);
            readonly Settings settings = new Settings();
            object session;

            internal void AddFrame(int index, FrameDataView frame)
            {
                var id = Session?.GetValue(frame);
                if (times.Count == 0)
                {
                    session = id;
                    settings.unityVersion = Metadata(frame, "UnityVersion");
                    settings.product = Metadata(frame, "ProductName");
                    settings.device = Metadata(frame, "DeviceModel");
                    settings.platform = Metadata(frame, "RuntimePlatform", typeof(RuntimePlatform));
                    settings.graphicsApi = Metadata(frame, "GraphicsDeviceType", typeof(UnityEngine.Rendering.GraphicsDeviceType));
                    settings.scriptingBackend = Metadata(frame, "ScriptingBackend", typeof(UnityEditor.ScriptingImplementation));
                }
                else if (!Equals(id, session)) throw new InvalidDataException("Frames from multiple profiler sessions occur in this window.");
                using (var view = ProfilerDriver.GetHierarchyFrameDataView(index, 0, HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName,
                           HierarchyFrameDataView.columnDontSort, false))
                {
                    if (view == null || !view.valid) throw new InvalidDataException($"No main-thread marker hierarchy at frame {index}.");
                    var children = new List<int>();
                    view.GetItemChildren(view.GetRootItemID(), children);
                    var hasPlayerLoop = children.Any(idNode => view.GetItemName(idNode) == "PlayerLoop");
                    var nodes = new Stack<int>(children.Where(idNode => !hasPlayerLoop || view.GetItemName(idNode) != "EditorLoop"));
                    while (nodes.Count > 0)
                    {
                        int node = nodes.Pop();
                        var name = view.GetItemName(node);
                        costs.TryGetValue(name, out var prior);
                        costs[name] = prior + Math.Max(0, view.GetItemColumnDataAsDouble(node, HierarchyFrameDataView.columnSelfTime));
                        if (!view.HasItemChildren(node)) continue;
                        children.Clear();
                        view.GetItemChildren(node, children);
                        foreach (int child in children) nodes.Push(child);
                    }
                }
                times.Add(frame.frameTimeMs);
            }

            internal Data Finish(string gcRecordMode = null)
            {
                settings.gcRecordMode = gcRecordMode;
                return new Data { format = Format, frameMs = times.ToArray(), settings = settings,
                    markers = costs.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new Cost { name = p.Key, selfMs = p.Value }).ToArray() };
            }
        }

        internal static Dictionary<string, object> OutputPath(string path, out string full)
        {
            var error = ProfilerTools.ResolveCapturePath(path, ".json", new[] { ".json" }, out full);
            if (error != null) return error;
            return File.Exists(full) ? ToolError.Make("FILE_EXISTS", $"Snapshot already exists: {path}", "Choose a new snapshot path.", false) : null;
        }

        internal static void Save(Data capture, string full)
        {
            Validate(capture);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            string temp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonUtility.ToJson(capture));
                if (new FileInfo(temp).Length > MaxSnapshotBytes) throw new InvalidDataException("Comparison snapshot exceeds 32 MiB.");
                File.Move(temp, full);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        static async Task<Data> ReadRange(int first, int last, Func<bool> replaced)
        {
            if (first < 0 || last < first) throw new InvalidDataException("No frames in the selected capture.");
            var builder = new Builder();
            var slice = Stopwatch.StartNew();
            for (int i = first; i <= last; i++)
            {
                if (replaced()) throw new InvalidDataException("The Profiler history changed during analysis.");
                McpCancellation.ThrowIfCancellationRequested();
                if ((i - first) % 25 == 0) McpProgress.Report("analyze_profiler", $"Reading frame {i - first + 1} of {last - first + 1}", i - first + 1, last - first + 1);
                using (var frame = ProfilerDriver.GetRawFrameDataView(i, 0))
                {
                    if (frame == null || !frame.valid) throw new InvalidDataException($"Main-thread frame {i} unavailable.");
                    builder.AddFrame(i, frame);
                }
                if (i < last && slice.ElapsedMilliseconds >= 12)
                {
                    await Task.Yield();
                    slice.Restart();
                }
            }
            return builder.Finish();
        }

        internal static async Task<object> Snapshot(Dictionary<string, object> args, int first, int last)
        {
            var error = OutputPath(ToolRegistry.GetString(args, "path"), out var full);
            if (error != null) return error;
            bool replaced = false;
            void Changed() => replaced = true;
            ProfilerDriver.profileLoaded += Changed;
            ProfilerDriver.profileCleared += Changed;
            try
            {
                var data = await ReadRange(first, last, () => replaced);
                Save(data, full);
                return new { saved = full, frames = data.frameMs.Length, markers = data.markers.Length, from = first, to = last };
            }
            finally
            {
                ProfilerDriver.profileLoaded -= Changed;
                ProfilerDriver.profileCleared -= Changed;
            }
        }

        internal static async Task<object> Compare(Dictionary<string, object> args)
        {
            var paths = new string[2];
            var keys = new[] { "baseline", "candidate" };
            for (int i = 0; i < keys.Length; i++)
            {
                var error = ProfilerTools.ResolveCapturePath(ToolRegistry.GetString(args, keys[i]), ".data", Extensions, out paths[i]);
                if (error != null) return error;
                if (!File.Exists(paths[i])) return ToolError.NotFound($"Profiler capture '{paths[i]}'");
            }
            var maxFrames = ProfilerArgs.OptInt(args, "maxFrames") ?? ProfilerArgs.DefaultMaxAnalyzeFrames;
            bool IsJson(string file) => string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase);
            var hasNative = paths.Any(p => !IsJson(p));
            // LoadProfile replaces Unity's global history; only borrow an empty, idle buffer.
            if (hasNative && (Importing || ProfilerFrameData.HasFrames || ProfilerDriver.enabled || ProfilerSession.McpSessionActive
#if UNITY_6000_0_OR_NEWER
                || StandaloneProfilerWindow.Active
#endif
                ))
                return ToolError.Make("PROFILER_BUSY", "Importing a native capture needs an idle Profiler with empty history.",
                    "Use two saved JSON snapshots, or save the current frames and explicitly clear the Profiler first.", false);

            var windows = new List<object>();
            async Task<Data> Read(string file)
            {
                if (IsJson(file))
                {
                    if (new FileInfo(file).Length > MaxSnapshotBytes) throw new InvalidDataException("Comparison snapshot exceeds 32 MiB.");
                    var data = JsonUtility.FromJson<Data>(File.ReadAllText(file));
                    Validate(data);
                    windows.Add(new { path = ProfilerTools.ToProjectRelative(file), availableFrames = data.frameMs.Length, analyzedFrames = data.frameMs.Length });
                    return data;
                }
                bool replaced = false;
                void Changed() => replaced = true;
                int last = -1;
                bool Lost() => replaced || ProfilerDriver.enabled || ProfilerDriver.lastFrameIndex != last;
                void Cleanup()
                {
                    if (!Lost()) ProfilerDriver.ClearAllFrames();
                }
                try
                {
                    bool loaded = ProfilerDriver.LoadProfile(file, false);
                    last = ProfilerDriver.lastFrameIndex;
                    if (!loaded) throw new InvalidDataException($"Unity could not load {file}.");
                    int first = ProfilerDriver.firstFrameIndex;
                    int start = Math.Max(first, last - maxFrames + 1);
                    ProfilerDriver.profileLoaded += Changed;
                    ProfilerDriver.profileCleared += Changed;
                    AssemblyReloadEvents.beforeAssemblyReload += Cleanup;
                    var data = await ReadRange(start, last, Lost);
                    windows.Add(new { path = ProfilerTools.ToProjectRelative(file), availableFrames = last - first + 1, analyzedFrames = data.frameMs.Length, from = start, to = last });
                    return data;
                }
                finally
                {
                    AssemblyReloadEvents.beforeAssemblyReload -= Cleanup;
                    ProfilerDriver.profileLoaded -= Changed;
                    ProfilerDriver.profileCleared -= Changed;
                    Cleanup();
                }
            }
            if (hasNative) Importing = true;
            try
            {
                var a = await Read(paths[0]);
                var b = await Read(paths[1]);
                var result = Difference(a, b, ProfilerArgs.OptInt(args, "limit") ?? 15);
                result["windows"] = windows;
                return result;
            }
            catch (InvalidDataException ex) { return ToolError.InvalidArgs(ex.Message); }
            finally { if (hasNative) Importing = false; }
        }

        static bool ValidTime(double n) => n >= 0 && !double.IsInfinity(n) && !double.IsNaN(n);
        static void Validate(Data d)
        {
            if (d?.format != Format || d.settings == null || d.frameMs == null || d.frameMs.Length < 1 ||
                d.frameMs.Length > ProfilerArgs.HardMaxAnalyzeFrames || d.frameMs.Any(ms => !ValidTime(ms)) ||
                d.markers == null || d.markers.Length == 0 || d.markers.Any(m => string.IsNullOrEmpty(m?.name) || !ValidTime(m.selfMs)) ||
                d.markers.Select(m => m.name).Distinct(StringComparer.Ordinal).Count() != d.markers.Length)
                throw new InvalidDataException("Expected a complete unity-mcp.cpu.v1 snapshot with valid frame times and unique marker totals.");
        }

        internal static Dictionary<string, object> Difference(Data a, Data b, int limit)
        {
            Validate(a);
            Validate(b);
            var left = a.markers.ToDictionary(m => m.name, m => m.selfMs / a.frameMs.Length, StringComparer.Ordinal);
            var right = b.markers.ToDictionary(m => m.name, m => m.selfMs / b.frameMs.Length, StringComparer.Ordinal);
            var changes = left.Keys.Union(right.Keys, StringComparer.Ordinal).Select(name =>
            {
                bool before = left.TryGetValue(name, out var old), after = right.TryGetValue(name, out var next);
                return new { name, baselineMs = old, candidateMs = next, deltaMs = next - old,
                    presence = !before ? "added" : !after ? "removed" : "both" };
            }).Where(m => m.deltaMs != 0).OrderByDescending(m => Math.Abs(m.deltaMs)).ThenBy(m => m.name, StringComparer.Ordinal).Take(limit).ToArray();
            var mismatches = new List<object>();
            var unknown = new List<string>();
            foreach (var field in typeof(Settings).GetFields())
            {
                var old = (string)field.GetValue(a.settings);
                var next = (string)field.GetValue(b.settings);
                if (string.IsNullOrEmpty(old) || string.IsNullOrEmpty(next)) unknown.Add(field.Name);
                else if (old != next) mismatches.Add(new { setting = field.Name, baseline = old, candidate = next });
            }
            var baseline = ProfilerStats.Summarize(a.frameMs);
            var candidate = ProfilerStats.Summarize(b.frameMs);
            object Delta(double old, double next) => new { baseline = old, candidate = next, delta = next - old };
            return new Dictionary<string, object> {
                { "baselineFrames", baseline.Count }, { "candidateFrames", candidate.Count },
                { "medianFrameMs", Delta(baseline.P50, candidate.P50) }, { "p95FrameMs", Delta(baseline.P95, candidate.P95) },
                { "markerMetric", "mean main-thread self ms per captured frame; candidate minus baseline" }, { "markers", changes },
                { "mismatchedSettings", mismatches }, { "unknownSettings", unknown }
            };
        }
    }
}
#endif
