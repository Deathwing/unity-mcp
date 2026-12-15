#if FERRY_BENCH_CAPTURE && UNITY_STANDALONE_WIN && !UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;

public sealed class FerryBench : MonoBehaviour
{
    private const string Option = "-ferry-bench-v1";
    private const string OptIn = "last-ferry-bench-v1";
    private const string ProfileName = "last-ferry-player-render-v1";
    private static readonly string[] Scenes = {
        "Assets/Ferry/Generated/LastFerryDay.unity",
        "Assets/Ferry/Generated/LastFerryStorm.unity",
    };
    private static readonly Vector3 Position = new Vector3(-5.2f, 7.69f, -16.87f);
    private static readonly Vector3 Rotation = new Vector3(23.926064f, 334.746826f, 0);
    private const float FieldOfView = 52f;
    private const int RouteSamples = 257;
    private const float SurveyorRadius = .24f;

    [Serializable]
    private sealed class Receipt
    {
        public string format = ProfileName;
        public string startedUtc, completedUtc, unity, buildGuid, operatingSystem, processor, gpu, graphicsApi, driver, quality, colorSpace, renderPipeline, error;
        public int cpuThreads, ramMB, gpuMemoryMB, displayWidth, displayHeight, width, height, samples, warmup;
        public bool complete, usableDrawCalls, routeClearancePassed, graphicsMultiThreaded, frameTimingEnabled;
        public List<Run> variants = new List<Run>();
    }

    [Serializable]
    private sealed class Run
    {
        public string scene, camera, fullscreenMode;
        public Vector3 cameraPosition, cameraEuler;
        public float fov, cameraAspect;
        public bool allowHdr, allowMsaa;
        public int width, height, targetMsaa, sampledFrames, cameraRenderedFrames, windowFocusedFrames, disabledControls, disabledUi, disabledOtherCameras;
        public int activeKitMeshes;
        public bool usableDrawCalls, routeClearancePassed;
        public List<Route> routeClearance = new List<Route>();
        public int[] unityFrame;
        public double[] wallFrameMs, unityDeltaMs;
        public long[] allocatedBytes;
        public List<Counter> counters = new List<Counter>();
        public List<Timing> frameTimings = new List<Timing>();
        public Range wallFrameSummary, mainThreadSummary, renderThreadSummary, gpuSummary;
    }

    [Serializable]
    private sealed class Route
    {
        public string id;
        public int samplePoints;
        public float radius, minimumMargin;
        public bool measured, clear;
    }

    [Serializable]
    private sealed class Timing
    {
        public int observedAtUnityFrame;
        public string frameStartTimestamp;
        public double cpuMs, cpuMainMs, cpuRenderMs, gpuMs, presentWaitMs;
        public float widthScale, heightScale;
    }

    [Serializable]
    private sealed class Counter
    {
        public string name, category, unit, error;
        public bool recorded;
        public long[] lastCompletedFrame, endOfFrameCurrent;
        public Range completedSummary, currentSummary;
        [NonSerialized] public ProfilerRecorder recorder;
    }

    [Serializable]
    private sealed class Range
    {
        public int count;
        public double min, median, p95, max, mean;
    }

    private Camera observedCamera;
    private int observedFrame = -1;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void StartIfApproved()
    {
        if (Application.platform != RuntimePlatform.WindowsPlayer || !Debug.isDebugBuild ||
            Array.IndexOf(Environment.GetCommandLineArgs(), Option) < 0 ||
            Environment.GetEnvironmentVariable("FERRY_BENCH_ENABLE") != OptIn) return;
        if (SceneManager.sceneCountInBuildSettings != Scenes.Length ||
            Scenes.Where((path, i) => SceneUtility.GetScenePathByBuildIndex(i) != path).Any() ||
            SceneManager.GetActiveScene().path != Scenes[0])
        {
            Debug.LogError("FerryBench refused a build with unexpected scenes.");
            return;
        }

        try
        {
            string directory = RequiredDirectory(Environment.GetEnvironmentVariable("FERRY_BENCH_OUTPUT"));
            string result = Path.Combine(directory, "ferry-bench.json");
            if (File.Exists(result)) throw new IOException("Use a fresh output directory for each benchmark.");
            var host = new GameObject("Ferry benchmark");
            DontDestroyOnLoad(host);
            var probe = host.AddComponent<FerryBench>();
            probe.StartCoroutine(probe.Boot(result));
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            Application.Quit(1);
        }
    }

    private static string RequiredDirectory(string raw)
    {
        if (string.IsNullOrEmpty(raw) || !Path.IsPathFullyQualified(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("FERRY_BENCH_OUTPUT must be an existing absolute local directory.");
        var directory = new DirectoryInfo(Path.GetFullPath(raw));
        if (directory.Parent == null) throw new ArgumentException("Use a dedicated scratch directory.");
        for (var item = directory; item != null; item = item.Parent)
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Benchmark output directories must exist without symlinks or junctions.");
        return directory.FullName;
    }

    private IEnumerator Boot(string result)
    {
        var receipt = new Receipt {
            startedUtc = DateTime.UtcNow.ToString("O"), unity = Application.unityVersion, buildGuid = Application.buildGUID,
            operatingSystem = SystemInfo.operatingSystem, processor = SystemInfo.processorType, cpuThreads = SystemInfo.processorCount,
            ramMB = SystemInfo.systemMemorySize, gpu = SystemInfo.graphicsDeviceName, gpuMemoryMB = SystemInfo.graphicsMemorySize,
            graphicsApi = SystemInfo.graphicsDeviceType.ToString(), driver = SystemInfo.graphicsDeviceVersion,
            graphicsMultiThreaded = SystemInfo.graphicsMultiThreaded, displayWidth = Screen.currentResolution.width,
            displayHeight = Screen.currentResolution.height, quality = QualitySettings.names[QualitySettings.GetQualityLevel()],
            colorSpace = QualitySettings.activeColorSpace.ToString(), renderPipeline = GraphicsSettings.currentRenderPipeline ?
                GraphicsSettings.currentRenderPipeline.GetType().FullName : "Built-in",
            frameTimingEnabled = FrameTimingManager.IsFeatureEnabled(),
        };
        var run = Measure(receipt);
        try
        {
            while (true)
            {
                object step;
                try
                {
                    if (!run.MoveNext()) break;
                    step = run.Current;
                }
                catch (Exception e)
                {
                    receipt.error = e.ToString();
                    Debug.LogException(e);
                    break;
                }
                yield return step;
            }
        }
        finally { run.Dispose(); }

        receipt.completedUtc = DateTime.UtcNow.ToString("O");
        receipt.complete = receipt.error == null && receipt.variants.Count == Scenes.Length &&
            receipt.variants.All(s => s.sampledFrames == receipt.samples && s.cameraRenderedFrames == receipt.samples);
        receipt.usableDrawCalls = receipt.complete && receipt.variants.All(s => s.usableDrawCalls);
        receipt.routeClearancePassed = receipt.variants.Count == Scenes.Length && receipt.variants.All(s => s.routeClearancePassed);
        try
        {
            using (var stream = new FileStream(result, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
                writer.Write(JsonUtility.ToJson(receipt, true));
            Debug.Log($"FerryBench report {result}; complete={receipt.complete}, draws={receipt.usableDrawCalls}, route clearance={receipt.routeClearancePassed}");
        }
        catch (Exception e)
        {
            Debug.LogException(e);
            Application.Quit(1);
            yield break;
        }
        Application.Quit(receipt.usableDrawCalls && receipt.routeClearancePassed ? 0 : 2);
    }

    private IEnumerator<object> Measure(Receipt receipt)
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            throw new InvalidOperationException("Use a hardware graphics device and omit -nographics.");
        receipt.width = Integer("FERRY_BENCH_WIDTH", 1440, 640, 3840);
        receipt.height = Integer("FERRY_BENCH_HEIGHT", 900, 360, 2160);
        receipt.samples = Integer("FERRY_BENCH_SAMPLES", 300, 120, 1200);
        receipt.warmup = Integer("FERRY_BENCH_WARMUP", 180, 90, 900);
        Application.runInBackground = true;
        Application.targetFrameRate = -1;
        QualitySettings.vSyncCount = 0;
        Time.captureDeltaTime = 0;
        Screen.SetResolution(receipt.width, receipt.height, FullScreenMode.Windowed);
        Camera.onPostRender += BuiltInRendered;
        RenderPipelineManager.endCameraRendering += SrpRendered;
        var eof = new WaitForEndOfFrame();
        try
        {
            for (int sceneIndex = 0; sceneIndex < Scenes.Length; sceneIndex++)
            {
                if (sceneIndex > 0) yield return SceneManager.LoadSceneAsync(sceneIndex, LoadSceneMode.Single);
                var scene = SceneManager.GetActiveScene();
                if (scene.path != Scenes[sceneIndex]) throw new InvalidOperationException("Unity opened an unexpected scene.");
                var record = Prepare(scene, receipt.samples, receipt.width / (float)receipt.height);
                receipt.variants.Add(record);
                CheckRoutes(scene, record);
                var descriptor = new RenderTextureDescriptor(receipt.width, receipt.height, RenderTextureFormat.ARGB32, 24) { msaaSamples = 4 };
                descriptor.msaaSamples = Math.Max(1, SystemInfo.GetRenderTextureSupportedMSAASampleCount(descriptor));
                var target = new RenderTexture(descriptor);
                try
                {
                    if (!target.Create()) throw new InvalidOperationException("Could not create the benchmark render target.");
                    record.targetMsaa = target.antiAliasing;
                    observedCamera.targetTexture = target;
                    observedCamera.enabled = false;
                    for (int i = 0; i < receipt.warmup; i++)
                    {
                        if (receipt.frameTimingEnabled) FrameTimingManager.CaptureFrameTimings();
                        observedCamera.Render();
                        yield return eof;
                    }
                    record.width = Screen.width;
                    record.height = Screen.height;
                    record.fullscreenMode = Screen.fullScreenMode.ToString();
                    if (record.width != receipt.width || record.height != receipt.height || Screen.fullScreenMode != FullScreenMode.Windowed)
                        throw new InvalidOperationException($"Actual player window is {record.width}x{record.height} ({record.fullscreenMode}); adjust the requested size.");

                    OpenRecorders(record, receipt.samples);
                    var timingBuffer = new FrameTiming[8];
                    var seenTimings = new HashSet<ulong>();
                    // Finish two frames so LastValue cannot contain warmup data.
                    observedCamera.Render();
                    yield return eof;
                    observedCamera.Render();
                    yield return eof;
                    yield return null;
                    ReadTimings(timingBuffer, seenTimings, null);
                    long prior = Stopwatch.GetTimestamp();
                    for (int sample = 0; sample < receipt.samples; sample++)
                    {
                        if (receipt.frameTimingEnabled) FrameTimingManager.CaptureFrameTimings();
                        observedCamera.Render();
                        yield return eof;
                        if (Screen.width != record.width || Screen.height != record.height)
                            throw new InvalidOperationException("Window resolution changed during measurement.");
                        if (!observedCamera || observedCamera.transform.position != Position ||
                            Quaternion.Angle(observedCamera.transform.rotation, Quaternion.Euler(Rotation)) > .01f ||
                            observedCamera.fieldOfView != FieldOfView || observedCamera.aspect != record.cameraAspect ||
                            observedCamera.targetTexture != target)
                            throw new InvalidOperationException("The fixed camera changed during measurement.");
                        int frame = Time.frameCount;
                        record.unityFrame[sample] = frame;
                        if (frame == observedFrame) record.cameraRenderedFrames++;
                        if (Application.isFocused) record.windowFocusedFrames++;
                        foreach (var counter in record.counters)
                            if (counter.recorder.Valid) counter.endOfFrameCurrent[sample] = counter.recorder.CurrentValue;

                        // Resume at the next Update, when ProfilerRecorder.LastValue
                        // represents a finished player frame instead of partial work.
                        yield return null;
                        long now = Stopwatch.GetTimestamp();
                        record.wallFrameMs[sample] = (now - prior) * 1000d / Stopwatch.Frequency;
                        prior = now;
                        record.unityDeltaMs[sample] = Time.unscaledDeltaTime * 1000d;
                        record.allocatedBytes[sample] = Profiler.GetTotalAllocatedMemoryLong();
                        foreach (var counter in record.counters)
                            if (counter.recorder.Valid && counter.recorder.Count > 0)
                                counter.lastCompletedFrame[sample] = counter.recorder.LastValue;
                        if (receipt.frameTimingEnabled) ReadTimings(timingBuffer, seenTimings, record.frameTimings);
                        record.sampledFrames++;
                    }
                }
                finally
                {
                    if (observedCamera) observedCamera.targetTexture = null;
                    target.Release();
                    Destroy(target);
                    foreach (var counter in record.counters)
                    {
                        if (counter.recorder.Valid) counter.recorder.Dispose();
                        counter.completedSummary = Summarize(counter.lastCompletedFrame.Take(record.sampledFrames).Select(x => (double)x));
                        counter.currentSummary = Summarize(counter.endOfFrameCurrent.Take(record.sampledFrames).Select(x => (double)x));
                    }
                    record.wallFrameSummary = Summarize(record.wallFrameMs.Take(record.sampledFrames));
                    record.mainThreadSummary = Summarize(record.frameTimings.Select(x => x.cpuMainMs).Where(x => x > 0));
                    record.renderThreadSummary = Summarize(record.frameTimings.Select(x => x.cpuRenderMs).Where(x => x > 0));
                    record.gpuSummary = Summarize(record.frameTimings.Select(x => x.gpuMs).Where(x => x > 0));
                    record.usableDrawCalls = record.counters.Any(c => IsDraw(c.name) &&
                        ((c.completedSummary?.median ?? 0) > 0 || (c.currentSummary?.median ?? 0) > 0));
                }
            }
        }
        finally
        {
            Camera.onPostRender -= BuiltInRendered;
            RenderPipelineManager.endCameraRendering -= SrpRendered;
            observedCamera = null;
        }
    }

    private static void CheckRoutes(Scene scene, Run run)
    {
        var bounds = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<MeshRenderer>())
            .Where(item => item.enabled && item.GetComponentsInParent<Transform>()
                .Any(parent => parent.name.EndsWith(" environment kit", StringComparison.Ordinal)))
            .Select(item => item.bounds).ToArray();
        run.activeKitMeshes = bounds.Length;
        for (int route = 0; route < 2; route++)
        {
            bool cliff = route == 1;
            var result = new Route {
                id = cliff ? "cliff" : "dock", radius = SurveyorRadius,
                measured = bounds.Length > 0, minimumMargin = -1,
            };
            if (result.measured)
            {
                result.samplePoints = RouteSamples;
                result.minimumMargin = float.MaxValue;
                for (int index = 0; index < RouteSamples; index++)
                {
                    var point = FerryView.Crossing(index / (float)(RouteSamples - 1), cliff);
                    float feet = point.y;
                    foreach (var box in bounds)
                    {
                        point.y = Mathf.Clamp(box.center.y, feet + SurveyorRadius, feet + 1.18f);
                        result.minimumMargin = Mathf.Min(result.minimumMargin, Mathf.Sqrt(box.SqrDistance(point)) - SurveyorRadius);
                    }
                }
                result.clear = result.minimumMargin > 0;
            }
            run.routeClearance.Add(result);
        }
        run.routeClearancePassed = run.routeClearance.All(route => route.clear);
    }

    private Run Prepare(Scene scene, int samples, float aspect)
    {
        var run = new Run {
            scene = scene.path, unityFrame = new int[samples], wallFrameMs = new double[samples],
            unityDeltaMs = new double[samples], allocatedBytes = new long[samples],
        };
        var roots = scene.GetRootGameObjects();
        var cameras = roots.SelectMany(g => g.GetComponentsInChildren<Camera>(true)).ToArray();
        var principal = cameras.SingleOrDefault(c => c.CompareTag("MainCamera") && c.isActiveAndEnabled);
        if (!principal) throw new InvalidOperationException("Expected one active tagged main camera.");
        foreach (var behaviour in roots.SelectMany(g => g.GetComponentsInChildren<MonoBehaviour>(true)).Where(b => b))
        {
            if (!behaviour.enabled) continue;
            string type = behaviour.GetType().Name;
            if (type == "FerryUI" || behaviour is UIDocument)
            {
                behaviour.enabled = false;
                run.disabledUi++;
            }
            else if (type == "FerryView" || type == "FerryGame")
            {
                behaviour.enabled = false;
                run.disabledControls++;
            }
        }
        foreach (var camera in cameras.Where(c => c != principal && c.enabled))
        {
            camera.enabled = false;
            run.disabledOtherCameras++;
        }
        principal.transform.SetPositionAndRotation(Position, Quaternion.Euler(Rotation));
        principal.fieldOfView = FieldOfView;
        principal.rect = new Rect(0, 0, 1, 1);
        principal.aspect = aspect;
        principal.allowDynamicResolution = false;
        principal.targetTexture = null;
        run.camera = principal.name;
        run.cameraPosition = principal.transform.position;
        run.cameraEuler = principal.transform.eulerAngles;
        run.fov = principal.fieldOfView;
        run.cameraAspect = principal.aspect;
        run.allowHdr = principal.allowHDR;
        run.allowMsaa = principal.allowMSAA;
        observedCamera = principal;
        observedFrame = -1;
        return run;
    }

    private static int Integer(string key, int fallback, int min, int max)
    {
        string value = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrEmpty(value)) return fallback;
        if (!int.TryParse(value, out int parsed) || parsed < min || parsed > max)
            throw new ArgumentException($"{key} must be an integer in {min}–{max}.");
        return parsed;
    }

    private static bool IsDraw(string name) => name.IndexOf("Draw Calls", StringComparison.OrdinalIgnoreCase) >= 0;

    private static void OpenRecorders(Run run, int samples)
    {
        var handles = new List<ProfilerRecorderHandle>();
        ProfilerRecorderHandle.GetAvailable(handles);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in handles)
        {
            var info = ProfilerRecorderHandle.GetDescription(handle);
            string name = info.Name;
            if (!IsDraw(name) && name != "Batches Count" && name != "SetPass Calls Count" &&
                name != "Triangles Count" && name != "Vertices Count") continue;
            string category = info.Category.Name;
            if (!present.Add(category + "\0" + name)) continue;
            AddRecorder(run, info.Category, name, info.UnitType.ToString(), samples);
        }
        if (run.counters.All(c => c.name != "Draw Calls Count"))
            AddRecorder(run, ProfilerCategory.Render, "Draw Calls Count", "Count", samples);
    }

    private static void AddRecorder(Run run, ProfilerCategory category, string name, string unit, int samples)
    {
        var counter = new Counter {
            name = name, category = category.Name, unit = unit,
            lastCompletedFrame = Enumerable.Repeat(-1L, samples).ToArray(),
            endOfFrameCurrent = Enumerable.Repeat(-1L, samples).ToArray(),
        };
        run.counters.Add(counter);
        try
        {
            counter.recorder = ProfilerRecorder.StartNew(category, name, 32,
                ProfilerRecorderOptions.Default | ProfilerRecorderOptions.WrapAroundWhenCapacityReached);
            counter.recorded = counter.recorder.Valid;
            if (!counter.recorded) counter.error = "Counter unavailable in this player.";
        }
        catch (Exception e) { counter.error = e.Message; }
    }

    private static void ReadTimings(FrameTiming[] buffer, HashSet<ulong> seen, List<Timing> output)
    {
        if (!FrameTimingManager.IsFeatureEnabled()) return;
        uint count = FrameTimingManager.GetLatestTimings((uint)buffer.Length, buffer);
        for (int i = (int)count - 1; i >= 0; i--)
        {
            var timing = buffer[i];
            if (timing.frameStartTimestamp == 0 || !seen.Add(timing.frameStartTimestamp)) continue;
            output?.Add(new Timing {
                frameStartTimestamp = timing.frameStartTimestamp.ToString(), observedAtUnityFrame = Time.frameCount,
                cpuMs = Value(timing.cpuFrameTime), cpuMainMs = Value(timing.cpuMainThreadFrameTime),
                cpuRenderMs = Value(timing.cpuRenderThreadFrameTime), gpuMs = Value(timing.gpuFrameTime),
                presentWaitMs = Value(timing.cpuMainThreadPresentWaitTime), widthScale = timing.widthScale, heightScale = timing.heightScale,
            });
        }
    }

    private static double Value(double data) => double.IsNaN(data) || double.IsInfinity(data) || data < 0 ? -1 : data;

    private static Range Summarize(IEnumerable<double> values)
    {
        var sorted = values.Where(x => x >= 0 && !double.IsInfinity(x)).OrderBy(x => x).ToArray();
        if (sorted.Length == 0) return null;
        int last = sorted.Length - 1;
        return new Range {
            count = sorted.Length, min = sorted[0], median = (sorted[last / 2] + sorted[(last + 1) / 2]) / 2,
            p95 = sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * .95) - 1)], max = sorted[last], mean = sorted.Average(),
        };
    }

    private void BuiltInRendered(Camera camera)
    {
        if (camera == observedCamera) observedFrame = Time.frameCount;
    }

    private void SrpRendered(ScriptableRenderContext _, Camera camera) => BuiltInRendered(camera);
}
#endif
