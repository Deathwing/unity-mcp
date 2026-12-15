// RecordingSession — one live `record` capture, and RecordingRegistry, the
// static table that drives and finalizes sessions.
//
// Capture pipeline (main thread unless noted):
//   hook      play mode: Runtime/RecorderHelper (HideAndDontSave, DontDestroyOnLoad)
//             calls OnFrame from a WaitForEndOfFrame coroutine — after the
//             Game view (incl. overlay UI) has rendered. If end-of-frame never
//             fires (some batchmode setups) it falls back to LateUpdate after
//             5 frames. Edit mode (source:"camera" only): EditorApplication.update.
//   schedule  CaptureScheduler decides per real frame (fixed slot grid at fps).
//   render    camera: Camera.Render() into the session RT. screen: probed once —
//             ScreenCapture.CaptureScreenshotIntoRenderTexture (validated
//             against a sentinel clear), else the PlayModeView render target —
//             then a (flipping) Blit into the session RT at the capped size.
//   readback  AsyncGPUReadback (non-blocking; at most 6 in flight and 256 MB of
//             frame bytes pending readback/encode/write — extra slots are
//             counted as backpressure / memoryCap drops). Synchronous ReadPixels only
//             when the device lacks async readback.
//   write     2 worker threads encode (ImageConversion.EncodeArrayToPNG/JPG are
//             thread-safe) and write frame_NNNNNN.png|jpg. If off-thread
//             encoding ever throws, encoding moves to the main thread.
// Stop (requested / maxFrames / maxSeconds / play-mode change / domain reload
// / editor quit / wait_for): the helper is destroyed, in-flight readbacks are
// completed with WaitForCompletion (no frame lost), the write queue drains,
// then the manifest + contact sheet are written and every RT is released.
// Domain reload and quit finalize synchronously.

#if UNITY_EDITOR

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

using UnityEditor;

using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

using Debug = UnityEngine.Debug;

namespace UnityMCP
{
    internal static class RecordingHooks
    {
        public const string EndOfFrame = UnityMCP.Runtime.RecorderHelper.EndOfFrameHook;
        public const string LateUpdate = UnityMCP.Runtime.RecorderHelper.LateUpdateHook;
        public const string EditorUpdate = "editorUpdate";
    }

    internal sealed class RecordingSession
    {
        public const int MaxReadbacksInFlight = 6;
        public const int MaxWriteQueue = 32;
        /// <summary>
        /// Cap on raw frame bytes in flight (pending readbacks + queued/encoding
        /// writes). The count limits alone allow ~38 frames — 1.4 GB at 4096x2304 —
        /// so large frames are throttled by bytes; one frame is always admitted.
        /// </summary>
        public const long MaxBytesInFlight = 256L * 1024 * 1024;
        private const long MaxPooledBytes = 64L * 1024 * 1024;
        private const int WriterThreadCount = 2;
        private const int MaxConsecutiveRenderErrors = 30;
        private const double StopAfterNextTimeoutSec = 1.0;
        private const double FinalizeTimeoutSec = 120;

        private sealed class FrameSlot
        {
            public RecordedFrame Frame;
            /// <summary>0 pending, 1 written, 2 failed.</summary>
            public int Status;
            /// <summary>Bytes this frame holds against MaxBytesInFlight until it is written or failed.</summary>
            public long Reserved;
        }

        internal enum AdmitResult { Admit, Backpressure, MemoryCap }

        /// <summary>
        /// Whether one more frame of <paramref name="frameBytes"/> may enter the
        /// pipeline. Count limits first (readbacks in flight, write queue), then
        /// the byte cap — which never blocks the only frame (nothing in flight).
        /// </summary>
        internal static AdmitResult Admit(int readbacksInFlight, long queuedWrites, long bytesInFlight, long frameBytes,
            int maxReadbacks = MaxReadbacksInFlight, int maxQueue = MaxWriteQueue, long maxBytes = MaxBytesInFlight)
        {
            if (readbacksInFlight >= maxReadbacks || queuedWrites >= maxQueue) return AdmitResult.Backpressure;
            if (bytesInFlight > 0 && bytesInFlight + Math.Max(0, frameBytes) > maxBytes) return AdmitResult.MemoryCap;
            return AdmitResult.Admit;
        }

        private sealed class PendingReadback
        {
            public FrameSlot Slot;
            public AsyncGPUReadbackRequest Request;
            public bool Handled;
        }

        private sealed class WriteJob
        {
            public FrameSlot Slot;
            public byte[] Pixels;
            public string Path;
        }

        // Shared by every session: once off-thread encoding failed, stop trying.
        private static volatile bool s_EncodeOnMainThread;

        public readonly RecordingManifest Manifest;
        public readonly RecordingOptions Options;
        public bool StartedInPlayMode { get; private set; }
        public string State => Manifest.State;
        public string Id => Manifest.Id;
        public SheetOptions LastSheetOptions;

        private readonly Stopwatch _clock = new Stopwatch();
        private readonly CaptureScheduler _scheduler;
        private readonly List<FrameSlot> _slots = new List<FrameSlot>();
        private readonly List<RecordingMark> _pendingMarks = new List<RecordingMark>();
        private readonly List<PendingReadback> _pending = new List<PendingReadback>();
        private readonly ConcurrentBag<byte[]> _pool = new ConcurrentBag<byte[]>();
        /// <summary>Jobs whose off-thread encode was refused — encoded on the main thread by Tick.</summary>
        private readonly ConcurrentQueue<WriteJob> _mainThreadJobs = new ConcurrentQueue<WriteJob>();
        private bool _inFrameCallback;
        private readonly string _projectRoot;

        private BlockingCollection<WriteJob> _queue;
        private Thread[] _writers;
        // Writer shutdown: _abortWriters makes writers skip remaining jobs (finalize
        // timeout); the queue is disposed exactly once, by whichever comes last of
        // Complete() and the last writer exiting — never under a running writer.
        private volatile bool _abortWriters;
        private int _writersAlive;
        private int _completed;
        private int _queueDisposed;
        private RenderTexture _rt;
        private RenderTexture _screenRt;
        private Texture2D _syncTex;
        private GameObject _helperGo;
        private Camera _camera;
        private bool _asyncReadback;
        private int _width;
        private int _height;
        private bool _forceNext;
        private bool _stopAfterNext;
        private string _stopAfterReason;
        private double _stopAfterDeadline;
        private int _consecutiveRenderErrors;
        private double _finalizeStartedAt;

        // Stats (worker-thread counters are Interlocked).
        private long _queued;
        private long _backpressure;
        private long _memoryCapDrops;
        private long _bytesInFlight;
        private long _peakBytesInFlight;
        private long _readbackErrors;
        private long _writeErrors;
        private long _renderErrors;
        private long _bytesWritten;
        private long _encodeTicks;
        private long _encodeCount;
        private double _captureMsTotal;
        private double _captureMsMax;
        private long _captureCount;
        private long _gameFrameAtStart = -1;
        private long _gameFrameLast = -1;
        private volatile string _lastWriteError;

        /// <summary>
        /// The ffmpeg executable record start resolved from its ffmpegPath, for this
        /// session's encode. In memory only: recording.json is read back from a
        /// caller-chosen directory, so an executable path is never taken from it.
        /// </summary>
        internal string FfmpegPath;

        public RecordingSession(string id, string dir, bool defaultDir, RecordingOptions options, string projectRoot)
        {
            Options = options;
            _projectRoot = projectRoot;
            _scheduler = new CaptureScheduler(options.Fps, options.MaxFrames, options.MaxSeconds);
            LastSheetOptions = options.Sheet.Clone();
            Manifest = new RecordingManifest
            {
                Id = id,
                Dir = dir,
                DefaultDir = defaultDir,
                Source = options.Source,
                Camera = options.Source == "camera" ? options.Camera : null,
                FrameFormat = options.Extension,
                Fps = options.Fps,
                MaxFrames = options.MaxFrames,
                MaxSeconds = options.MaxSeconds,
                StartedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Sheet = options.Sheet.Clone(),
            };
        }

        public double ElapsedSec => _clock.Elapsed.TotalSeconds;

        public bool IsActive => RecordingStates.IsActive(Manifest.State);

        // ─── Start ────────────────────────────────────────────────────

        /// <summary>Allocate, spin up writers and the capture hook. Returns an error envelope or null.</summary>
        public Dictionary<string, object> Start()
        {
            try { Directory.CreateDirectory(Manifest.Dir); }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"Could not create output directory '{Manifest.Dir}': {ex.Message}", "Pass a writable outputDir.", false);
            }

            StartedInPlayMode = EditorApplication.isPlaying;
            _asyncReadback = SystemInfo.supportsAsyncGPUReadback;
            Manifest.Readback = _asyncReadback ? "async" : "sync";

            if (Options.Source == "camera")
            {
                _camera = ResolveCamera(Options.Camera, out var camError);
                if (_camera == null) return camError;
                var (w, h) = DefaultCameraSize();
                if (Options.Width > 0) w = Options.Width;
                if (Options.Height > 0) h = Options.Height;
                (w, h) = CaptureCore.ClampDimensions(w, h);
                SetSize(w, h);
                Manifest.Camera = Options.Camera == "scene" ? "scene" : _camera.name;
            }

            if (StartedInPlayMode)
            {
                try { CreateHelper(); }
                catch (Exception ex)
                {
                    DestroyHelper();
                    return ToolError.Make(ToolErrorCodes.ToolError, "Could not create the play-mode recorder hook: " + ex.Message, null, false);
                }
                Manifest.CaptureHook = RecordingHooks.EndOfFrame;
            }
            else
            {
                Manifest.CaptureHook = RecordingHooks.EditorUpdate;
            }

            var queue = new BlockingCollection<WriteJob>(new ConcurrentQueue<WriteJob>());
            _queue = queue;
            _writers = new Thread[WriterThreadCount];
            Volatile.Write(ref _writersAlive, _writers.Length);
            for (var i = 0; i < _writers.Length; i++)
            {
                // Each writer holds its own reference: Complete() drops the field.
                _writers[i] = new Thread(() => WriterLoop(queue)) { IsBackground = true, Name = "UnityMCP recorder writer " + (i + 1) };
                _writers[i].Start();
            }

            _clock.Start();
            Persist();
            return null;
        }

        private static (int w, int h) DefaultCameraSize()
        {
            try
            {
                var size = CaptureCore.GetMainPlayModeViewTargetSize(out _);
                if (size.x >= 16 && size.y >= 16) return ((int)size.x, (int)size.y);
            }
            catch { }
            return (1280, 720);
        }

        private void SetSize(int srcW, int srcH)
        {
            var (w, h) = CaptureCore.ClampToLongEdge(srcW, srcH, Options.MaxResolution);
            _width = Math.Max(2, w);
            _height = Math.Max(2, h);
            Manifest.Width = _width;
            Manifest.Height = _height;
        }

        /// <summary>"main" → Camera.main; "scene" → Scene view camera; else a GameObject name / hierarchy path with a Camera.</summary>
        internal static Camera ResolveCamera(string spec, out Dictionary<string, object> error)
        {
            error = null;
            spec = string.IsNullOrWhiteSpace(spec) ? "main" : spec.Trim();
            Camera cam = null;
            if (string.Equals(spec, "main", StringComparison.OrdinalIgnoreCase))
            {
                cam = Camera.main;
                if (cam == null && Camera.allCamerasCount > 0) cam = Camera.allCameras[0];
            }
            else if (string.Equals(spec, "scene", StringComparison.OrdinalIgnoreCase))
            {
                var sv = SceneView.lastActiveSceneView;
                cam = sv != null ? sv.camera : null;
            }
            else
            {
                var go = GameObject.Find(spec);
                if (go != null) cam = go.GetComponent<Camera>();
                if (cam == null)
                    foreach (var c in Camera.allCameras)
                        if (string.Equals(c.name, spec, StringComparison.Ordinal)) { cam = c; break; }
            }
            if (cam == null)
            {
                var names = Camera.allCameras.Select(c => c.name).ToList();
                error = ToolError.NotFound($"Camera '{spec}'", names.Count > 0 ? names : null,
                    "Use camera:\"main\" (MainCamera tag, else the first enabled camera), \"scene\" (Scene view), or the name/hierarchy path of a GameObject with an enabled Camera.");
            }
            return cam;
        }

        // ─── Helper (play mode) ───────────────────────────────────────

        private void CreateHelper()
        {
            if (_helperGo != null) return;
            _helperGo = new GameObject("UnityMCP Recorder " + Manifest.Id) { hideFlags = HideFlags.HideAndDontSave };
            if (Application.isPlaying) UnityEngine.Object.DontDestroyOnLoad(_helperGo);
            var helper = _helperGo.AddComponent<UnityMCP.Runtime.RecorderHelper>();
            if (helper == null) throw new InvalidOperationException("AddComponent<RecorderHelper> returned null (see the Console)");
            helper.Frame = OnFrame;
            helper.Destroyed = OnHelperDestroyed;
        }

        private void DestroyHelper()
        {
            if (_helperGo == null) { _helperGo = null; return; }
            var helper = _helperGo.GetComponent<UnityMCP.Runtime.RecorderHelper>();
            if (helper != null) helper.Detach();
            // Inside the helper's own coroutine/LateUpdate a deferred Destroy is
            // the safe choice (it runs at the end of this frame); everywhere
            // else (play-mode exit, reload, tool calls) destroy immediately.
            if (_inFrameCallback && Application.isPlaying) UnityEngine.Object.Destroy(_helperGo);
            else UnityEngine.Object.DestroyImmediate(_helperGo);
            _helperGo = null;
        }

        private void OnHelperDestroyed(UnityMCP.Runtime.RecorderHelper helper)
        {
            if (_helperGo != null && helper != null && helper.gameObject == _helperGo) _helperGo = null;
        }

        // ─── Marks / stop requests ────────────────────────────────────

        public Dictionary<string, object> Mark(string label)
        {
            if (Manifest.State != RecordingStates.Recording)
                return ToolError.Make("RECORDING_NOT_ACTIVE", $"Recording '{Manifest.Id}' is {Manifest.State}; marks can only be added while it records.", "Start a new recording, or read the existing marks with status.", false);
            var mark = new RecordingMark { Label = label, T = ElapsedSec, GameFrame = Time.frameCount };
            _pendingMarks.Add(mark);
            Manifest.Marks.Add(mark);
            _forceNext = true;
            return new Dictionary<string, object>
            {
                { "recordingId", Manifest.Id },
                { "label", label },
                { "markIndex", (long)(Manifest.Marks.Count - 1) },
                { "t", Math.Round(mark.T, 4) },
                { "frame", mark.GameFrame },
                { "note", "The next rendered frame is captured immediately (outside the fps schedule) and carries this mark; status/stop report its frameIndex." }
            };
        }

        /// <summary>Capture one more (marked) frame on the next rendered frame, then stop. Falls back to an immediate stop after 1 s without frames (e.g. paused).</summary>
        public bool RequestStopAfterNextFrame(string reason, string markLabel)
        {
            if (Manifest.State != RecordingStates.Recording) return false;
            if (!string.IsNullOrEmpty(markLabel)) Mark(markLabel);
            _forceNext = true;
            _stopAfterNext = true;
            _stopAfterReason = reason;
            _stopAfterDeadline = ElapsedSec + StopAfterNextTimeoutSec;
            return true;
        }

        // ─── Per-frame capture ────────────────────────────────────────

        /// <summary>Called by the helper (play mode) or the registry tick (edit mode).</summary>
        internal void OnFrame(string hook)
        {
            if (Manifest.State != RecordingStates.Recording) return;
            _inFrameCallback = hook != RecordingHooks.EditorUpdate;
            try { OnFrameCore(hook); }
            finally { _inFrameCallback = false; }
        }

        private void OnFrameCore(string hook)
        {
            if (hook == RecordingHooks.LateUpdate && Manifest.CaptureHook == RecordingHooks.EndOfFrame)
                Manifest.CaptureHook = RecordingHooks.LateUpdate;
            else if (hook == RecordingHooks.EndOfFrame && Manifest.CaptureHook == RecordingHooks.LateUpdate)
                Manifest.CaptureHook = RecordingHooks.EndOfFrame;
            if (hook != Manifest.CaptureHook) return;

            var elapsed = ElapsedSec;
            var decision = _scheduler.Decide(elapsed, _slots.Count, _forceNext);
            if (decision.Kind == CaptureDecisionKind.Stop) { BeginStop(decision.StopReason); return; }
            if (decision.Kind == CaptureDecisionKind.Idle) return;

            // Frame size is known up front for camera sources; for the screen it is
            // set by the first capture (nothing is in flight then, so it is admitted).
            var frameBytes = (long)Math.Max(0, _width) * Math.Max(0, _height) * 4;
            switch (Admit(_pending.Count, Interlocked.Read(ref _queued), Interlocked.Read(ref _bytesInFlight), frameBytes))
            {
                case AdmitResult.Backpressure:
                    _backpressure++;
                    return; // a forced capture stays pending for the next frame
                case AdmitResult.MemoryCap:
                    _memoryCapDrops++;
                    return;
            }

            var sw = Stopwatch.StartNew();
            if (!RenderFrame(hook, out var renderError))
            {
                _renderErrors++;
                Manifest.LastError = renderError;
                if (++_consecutiveRenderErrors >= MaxConsecutiveRenderErrors || renderError.StartsWith("fatal:", StringComparison.Ordinal))
                    BeginStop(RecordingStopReasons.Error);
                return;
            }
            _consecutiveRenderErrors = 0;

            var index = _slots.Count;
            var slot = new FrameSlot
            {
                Frame = new RecordedFrame
                {
                    Index = index,
                    File = RecordingPaths.FrameFileName(index, Options.Extension),
                    T = elapsed,
                    GameFrame = Time.frameCount,
                    UnscaledTime = Time.unscaledTimeAsDouble,
                    Realtime = Time.realtimeSinceStartupAsDouble,
                }
            };
            _slots.Add(slot);
            if (_gameFrameAtStart < 0) _gameFrameAtStart = Time.frameCount;
            _gameFrameLast = Time.frameCount;
            foreach (var m in _pendingMarks) m.FrameIndex = index;
            _pendingMarks.Clear();
            _forceNext = false;

            Reserve(slot, (long)_width * _height * 4);
            RequestReadback(slot);

            sw.Stop();
            var ms = sw.Elapsed.TotalMilliseconds;
            _captureMsTotal += ms;
            _captureCount++;
            if (ms > _captureMsMax) _captureMsMax = ms;

            if (_stopAfterNext) BeginStop(_stopAfterReason);
            else if (_slots.Count >= Options.MaxFrames) BeginStop(RecordingStopReasons.MaxFrames);
        }

        private bool RenderFrame(string hook, out string error)
        {
            error = null;
            var prevActive = RenderTexture.active;
            try
            {
                if (Options.Source == "camera")
                {
                    if (_camera == null)
                    {
                        _camera = ResolveCamera(Options.Camera, out _);
                        if (_camera == null) { error = $"camera '{Options.Camera}' is gone (destroyed or disabled)"; return false; }
                    }
                    EnsureRt();
                    var prevTarget = _camera.targetTexture;
                    try
                    {
                        _camera.targetTexture = _rt;
                        _camera.Render();
                    }
                    finally { _camera.targetTexture = prevTarget; }
                    return true;
                }

                // source: screen
                if (Manifest.ScreenStrategy == null && !ProbeScreen(hook, out error)) { error = "fatal: " + error; return false; }
                RenderTexture src;
                var strategy = Manifest.ScreenStrategy;
                if (strategy == "screenCapture" && hook == RecordingHooks.EndOfFrame)
                {
                    EnsureScreenRt(Screen.width, Screen.height);
                    ScreenCapture.CaptureScreenshotIntoRenderTexture(_screenRt);
                    src = _screenRt;
                }
                else
                {
                    src = CaptureCore.GetPlayModeViewTargetTexture(out var why);
                    if (src == null) { error = "Game view target unavailable: " + why; return false; }
                }
                if (_width <= 0) SetSize(src.width, src.height);
                EnsureRt();
                if (SystemInfo.graphicsUVStartsAtTop) Graphics.Blit(src, _rt, new Vector2(1f, -1f), new Vector2(0f, 1f));
                else Graphics.Blit(src, _rt);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                RenderTexture.active = prevActive;
            }
        }

        /// <summary>
        /// Choose the screen strategy once: ScreenCapture into a sentinel-
        /// cleared RT (valid only at end of frame), else the PlayModeView
        /// render target.
        /// </summary>
        private bool ProbeScreen(string hook, out string error)
        {
            error = null;
            var failures = new List<string>();
            if (hook == RecordingHooks.EndOfFrame && Screen.width > 0 && Screen.height > 0)
            {
                try
                {
                    EnsureScreenRt(Screen.width, Screen.height);
                    var sentinel = new Color(1f, 0f, 1f, 1f);
                    var prev = RenderTexture.active;
                    RenderTexture.active = _screenRt;
                    GL.Clear(true, true, sentinel);
                    RenderTexture.active = prev;
                    ScreenCapture.CaptureScreenshotIntoRenderTexture(_screenRt);
                    if (!IsSentinel(_screenRt, sentinel))
                    {
                        Manifest.ScreenStrategy = "screenCapture";
                        return true;
                    }
                    failures.Add("ScreenCapture.CaptureScreenshotIntoRenderTexture produced nothing at end of frame");
                }
                catch (Exception ex) { failures.Add("ScreenCapture: " + ex.Message); }
            }
            else failures.Add("end-of-frame hook unavailable (" + hook + "), ScreenCapture needs it");

            var rt = CaptureCore.GetPlayModeViewTargetTexture(out var why);
            if (rt != null)
            {
                Manifest.ScreenStrategy = "gameView";
                return true;
            }
            failures.Add(why);
            error = "source:\"screen\" cannot read the Game view (" + string.Join("; ", failures) + "). In -batchmode there is no Game view window: use source:\"camera\".";
            return false;
        }

        private static bool IsSentinel(RenderTexture rt, Color sentinel)
        {
            var small = RenderTexture.GetTemporary(8, 8, 0, RenderTextureFormat.ARGB32);
            var tex = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            var prev = RenderTexture.active;
            try
            {
                Graphics.Blit(rt, small);
                RenderTexture.active = small;
                tex.ReadPixels(new Rect(0, 0, 8, 8), 0, 0);
                var s = (Color32)sentinel;
                foreach (var c in tex.GetPixels32())
                    if (Math.Abs(c.r - s.r) > 6 || Math.Abs(c.g - s.g) > 6 || Math.Abs(c.b - s.b) > 6) return false;
                return true;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(small);
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }

        private void EnsureRt()
        {
            if (_rt != null && _rt.width == _width && _rt.height == _height && _rt.IsCreated()) return;
            ReleaseRt(ref _rt);
            _rt = new RenderTexture(_width, _height, 24, RenderTextureFormat.ARGB32)
            {
                name = "UnityMCP Recorder RT " + Manifest.Id,
                hideFlags = HideFlags.HideAndDontSave
            };
            _rt.Create();
        }

        private void EnsureScreenRt(int w, int h)
        {
            w = Math.Max(1, w);
            h = Math.Max(1, h);
            if (_screenRt != null && _screenRt.width == w && _screenRt.height == h && _screenRt.IsCreated()) return;
            ReleaseRt(ref _screenRt);
            _screenRt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32)
            {
                name = "UnityMCP Recorder Screen RT " + Manifest.Id,
                hideFlags = HideFlags.HideAndDontSave
            };
            _screenRt.Create();
        }

        private static void ReleaseRt(ref RenderTexture rt)
        {
            if (rt == null) return;
            if (RenderTexture.active == rt) RenderTexture.active = null;
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);
            rt = null;
        }

        // ─── Readback ─────────────────────────────────────────────────

        private void RequestReadback(FrameSlot slot)
        {
            if (_asyncReadback)
            {
                var p = new PendingReadback { Slot = slot };
                p.Request = AsyncGPUReadback.Request(_rt, 0, TextureFormat.RGBA32, req => CompleteReadback(p, req));
                _pending.Add(p);
                // Edit mode: an unfocused editor presents no frames, so async readbacks
                // never complete and every later capture is dropped as backpressure
                // (live: 7 of ~30 frames written). Edit-mode captures are camera renders
                // at a low rate — finishing the readback now costs a few ms and loses nothing.
                if (!StartedInPlayMode && !p.Handled)
                {
                    try { p.Request.WaitForCompletion(); } catch { }
                    if (!p.Handled) CompleteReadback(p, p.Request);
                }
                return;
            }

            // Synchronous fallback (no async readback on this device).
            if (_syncTex == null || _syncTex.width != _width || _syncTex.height != _height)
            {
                if (_syncTex != null) UnityEngine.Object.DestroyImmediate(_syncTex);
                _syncTex = new Texture2D(_width, _height, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            }
            var prev = RenderTexture.active;
            try
            {
                RenderTexture.active = _rt;
                _syncTex.ReadPixels(new Rect(0, 0, _width, _height), 0, 0);
                var data = _syncTex.GetRawTextureData<byte>();
                var buf = Rent(data.Length);
                data.CopyTo(buf);
                Enqueue(slot, buf);
            }
            catch (Exception ex)
            {
                slot.Status = 2;
                _readbackErrors++;
                Release(slot);
                Manifest.LastError = "sync readback: " + ex.Message;
            }
            finally { RenderTexture.active = prev; }
        }

        private void CompleteReadback(PendingReadback p, AsyncGPUReadbackRequest req)
        {
            if (p.Handled) return;
            p.Handled = true;
            _pending.Remove(p);
            try
            {
                if (req.hasError)
                {
                    p.Slot.Status = 2;
                    _readbackErrors++;
                    Release(p.Slot);
                    return;
                }
                var data = req.GetData<byte>();
                var buf = Rent(data.Length);
                data.CopyTo(buf);
                Enqueue(p.Slot, buf);
            }
            catch (Exception ex)
            {
                p.Slot.Status = 2;
                _readbackErrors++;
                Release(p.Slot);
                Manifest.LastError = "readback: " + ex.Message;
            }
        }

        /// <summary>Poll in-flight requests (safety net for callbacks the editor loop has not dispatched yet).</summary>
        private void PollReadbacks()
        {
            if (_pending.Count == 0) return;
            foreach (var p in _pending.ToArray())
            {
                if (p.Handled) continue;
                try
                {
                    p.Request.Update();
                    if (p.Request.done) CompleteReadback(p, p.Request);
                }
                catch { /* the callback will still fire */ }
            }
        }

        /// <summary>Block until every in-flight readback is complete and handed to the writers (stop path).</summary>
        private void FlushReadbacks()
        {
            foreach (var p in _pending.ToArray())
            {
                if (p.Handled) continue;
                try { p.Request.WaitForCompletion(); }
                catch { }
                CompleteReadback(p, p.Request);
            }
            _pending.Clear();
        }

        private byte[] Rent(int length)
        {
            while (_pool.TryTake(out var b))
                if (b.Length == length) return b;
            return new byte[length];
        }

        private void ReturnToPool(byte[] buf)
        {
            if (buf == null || buf.Length == 0 || Volatile.Read(ref _completed) != 0) return;
            if (_pool.Count < Math.Min(8, MaxPooledBytes / buf.Length)) _pool.Add(buf);
        }

        private void Reserve(FrameSlot slot, long bytes)
        {
            if (bytes <= 0) return;
            Interlocked.Exchange(ref slot.Reserved, bytes);
            var now = Interlocked.Add(ref _bytesInFlight, bytes);
            if (now > Interlocked.Read(ref _peakBytesInFlight)) Interlocked.Exchange(ref _peakBytesInFlight, now);
        }

        /// <summary>Give a frame's bytes back (idempotent: written, failed or dropped — whichever comes first).</summary>
        private void Release(FrameSlot slot)
        {
            if (slot == null) return;
            var bytes = Interlocked.Exchange(ref slot.Reserved, 0);
            if (bytes > 0) Interlocked.Add(ref _bytesInFlight, -bytes);
        }

        private void Enqueue(FrameSlot slot, byte[] pixels)
        {
            var job = new WriteJob { Slot = slot, Pixels = pixels, Path = Path.Combine(Manifest.Dir, slot.Frame.File) };
            if (s_EncodeOnMainThread || _queue == null || _queue.IsAddingCompleted)
            {
                EncodeAndWrite(job, offThread: false);
                return;
            }
            Interlocked.Increment(ref _queued);
            try { _queue.Add(job); }
            catch (InvalidOperationException)
            {
                Interlocked.Decrement(ref _queued);
                EncodeAndWrite(job, offThread: false);
            }
        }

        // ─── Writers (worker threads) ─────────────────────────────────

        private void WriterLoop(BlockingCollection<WriteJob> queue)
        {
            try
            {
                foreach (var job in queue.GetConsumingEnumerable())
                {
                    TestBeforeEncodeHook?.Invoke(Manifest.Id);
                    if (_abortWriters) { Abandon(job); continue; }
                    if (s_EncodeOnMainThread) { _mainThreadJobs.Enqueue(job); continue; } // still counted in _queued
                    if (EncodeAndWrite(job, offThread: true)) Interlocked.Decrement(ref _queued);
                }
            }
            catch (Exception ex)
            {
                _lastWriteError = "writer thread: " + ex.Message;
            }
            finally
            {
                // Last one out disposes the queue — but only once the session completed.
                if (Interlocked.Decrement(ref _writersAlive) == 0 && Volatile.Read(ref _completed) != 0)
                    DisposeQueueOnce(queue);
            }
        }

        /// <summary>Drop a job without encoding it (finalize timed out): the frame counts as a write error.</summary>
        private void Abandon(WriteJob job)
        {
            Volatile.Write(ref job.Slot.Status, 2);
            Interlocked.Increment(ref _writeErrors);
            Release(job.Slot);
            Interlocked.Decrement(ref _queued);
        }

        private void DisposeQueueOnce(BlockingCollection<WriteJob> queue)
        {
            if (queue == null || Interlocked.Exchange(ref _queueDisposed, 1) != 0) return;
            try { queue.Dispose(); } catch { }
        }

        /// <summary>For tests: true once the write queue has been disposed (after Complete and every writer exited).</summary>
        internal bool WriteQueueDisposed => Volatile.Read(ref _queueDisposed) != 0;

        /// <summary>For tests: the last writer-side error message (null when none).</summary>
        internal string LastWriteError => _lastWriteError;

        /// <summary>For tests: blocks/observes a writer when it picks up a job (called on the writer thread).</summary>
        internal static Action<string> TestBeforeEncodeHook;

        /// <summary>Encode + write one frame. Returns false when the job was handed to the main thread instead (off-thread encode refused).</summary>
        private bool EncodeAndWrite(WriteJob job, bool offThread)
        {
            var handedOff = false;
            try
            {
                var px = job.Pixels;
                for (var i = 3; i < px.Length; i += 4) px[i] = 255; // camera targets often leave alpha 0
                var sw = Stopwatch.StartNew();
                byte[] encoded;
                try
                {
                    encoded = Encode(px);
                }
                catch (UnityException ex) when (offThread && ex.Message.IndexOf("main thread", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Off-thread encoding refused on this Unity version: from
                    // now on every frame is encoded on the main thread (Tick).
                    s_EncodeOnMainThread = true;
                    handedOff = true;
                    _mainThreadJobs.Enqueue(job);
                    return false;
                }
                File.WriteAllBytes(job.Path, encoded);
                sw.Stop();
                Interlocked.Add(ref _encodeTicks, sw.ElapsedTicks);
                Interlocked.Increment(ref _encodeCount);
                Interlocked.Add(ref _bytesWritten, encoded.Length);
                Volatile.Write(ref job.Slot.Status, 1);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref job.Slot.Status, 2);
                Interlocked.Increment(ref _writeErrors);
                _lastWriteError = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                if (!handedOff)
                {
                    ReturnToPool(job.Pixels);
                    Release(job.Slot);
                }
            }
            return true;
        }

        /// <summary>Main thread: encode jobs the workers could not.</summary>
        private void DrainMainThreadJobs()
        {
            while (_mainThreadJobs.TryDequeue(out var job))
            {
                if (_abortWriters) { Abandon(job); continue; }
                EncodeAndWrite(job, offThread: false);
                Interlocked.Decrement(ref _queued);
            }
        }

        private byte[] Encode(byte[] rgba)
        {
            return Options.Extension == "jpg"
                ? ImageConversion.EncodeArrayToJPG(rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)_width, (uint)_height, 0, Options.Quality)
                : ImageConversion.EncodeArrayToPNG(rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)_width, (uint)_height, 0);
        }

        private bool WritersDone()
        {
            if (Interlocked.Read(ref _queued) > 0) return false;
            if (_writers == null) return true;
            foreach (var t in _writers) if (t != null && t.IsAlive) return false;
            return true;
        }

        // ─── Tick / stop / finalize ───────────────────────────────────

        /// <summary>Main thread, every editor update.</summary>
        internal void Tick()
        {
            if (Manifest.State == RecordingStates.Recording)
            {
                if (!StartedInPlayMode) OnFrame(RecordingHooks.EditorUpdate);
                else if (EditorApplication.isPlaying && _helperGo == null) CreateHelper();

                var elapsed = ElapsedSec;
                if (Manifest.State == RecordingStates.Recording && _stopAfterNext && elapsed >= _stopAfterDeadline)
                    BeginStop(_stopAfterReason);
                // Frames stop arriving while paused / unfocused-and-throttled: enforce maxSeconds here too.
                if (Manifest.State == RecordingStates.Recording && elapsed >= Options.MaxSeconds)
                    BeginStop(RecordingStopReasons.MaxSeconds);
            }

            PollReadbacks();
            DrainMainThreadJobs();

            if (Manifest.State == RecordingStates.Finalizing)
            {
                if (WritersDone()) Complete();
                else if (ElapsedSec - _finalizeStartedAt > FinalizeTimeoutSec)
                    AbortFinalize($"writers did not drain within {FinalizeTimeoutSec:0}s");
            }
        }

        /// <summary>recording → finalizing: stop capturing, drain readbacks, close the write queue. False when not recording.</summary>
        public bool BeginStop(string reason)
        {
            if (!RecordingStates.CanTransition(Manifest.State, RecordingStates.Finalizing)) return false;
            Manifest.State = RecordingStates.Finalizing;
            Manifest.StopReason = reason;
            Manifest.DurationSec = Math.Round(ElapsedSec, 4);
            _finalizeStartedAt = ElapsedSec;
            DestroyHelper();
            FlushReadbacks();
            try { _queue?.CompleteAdding(); } catch { }
            _camera = null;
            Persist();
            return true;
        }

        /// <summary>Synchronous finalize (domain reload, editor quit): never leaves threads or GPU objects behind.</summary>
        public void FinalizeNow(string reason)
        {
            if (Manifest.State == RecordingStates.Recording) BeginStop(reason);
            if (Manifest.State != RecordingStates.Finalizing) return;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            if (_writers != null)
                foreach (var t in _writers)
                {
                    var left = deadline - DateTime.UtcNow;
                    if (t != null && t.IsAlive && left > TimeSpan.Zero) t.Join(left);
                }
            DrainMainThreadJobs();
            if (!WritersDone()) AbortFinalize("writers did not drain before " + reason);
            else Complete();
        }

        /// <summary>
        /// Finalize while writers are still busy (timeout): tell them to drop the
        /// remaining jobs, then complete. Complete() leaves the queue to the last
        /// writer to dispose, so a still-running writer never sees a disposed queue.
        /// </summary>
        internal void AbortFinalize(string why)
        {
            if (Manifest.State != RecordingStates.Finalizing) return;
            Manifest.LastError = why;
            _abortWriters = true;
            DrainMainThreadJobs();
            Complete();
        }

        private void Complete()
        {
            if (Manifest.State != RecordingStates.Finalizing) return;
            Manifest.Frames = _slots.Where(s => Volatile.Read(ref s.Status) == 1).Select(s => s.Frame).ToList();
            foreach (var m in _pendingMarks) m.FrameIndex = -1;
            _pendingMarks.Clear();
            Manifest.Stats = BuildStats();
            if (_lastWriteError != null && Manifest.LastError == null) Manifest.LastError = _lastWriteError;

            if (Manifest.Frames.Count > 0)
            {
                try { Manifest.ContactSheet = RecordingArtifacts.BuildContactSheet(Manifest, LastSheetOptions); }
                catch (Exception ex) { Manifest.LastError = "contact sheet: " + ex.Message; }
            }

            Manifest.State = Manifest.Frames.Count == 0 && Manifest.StopReason == RecordingStopReasons.Error
                ? RecordingStates.Failed
                : RecordingStates.Completed;
            ReleaseGpu();
            var queue = _queue;
            _queue = null;
            _writers = null;
            // Full fence (Exchange) before reading _writersAlive pairs with the writers'
            // Decrement-then-read: whichever side runs last disposes, exactly once.
            Interlocked.Exchange(ref _completed, 1);
            if (queue != null && Volatile.Read(ref _writersAlive) == 0) DisposeQueueOnce(queue);
            while (_pool.TryTake(out _)) { }
            Persist();
        }

        private void ReleaseGpu()
        {
            ReleaseRt(ref _rt);
            ReleaseRt(ref _screenRt);
            if (_syncTex != null) { UnityEngine.Object.DestroyImmediate(_syncTex); _syncTex = null; }
            DestroyHelper();
        }

        // ─── Reporting ────────────────────────────────────────────────

        public int FramesCaptured => _slots.Count;

        public Dictionary<string, object> BuildStats()
        {
            var written = _slots.Count(s => Volatile.Read(ref s.Status) == 1);
            var encodeCount = Interlocked.Read(ref _encodeCount);
            var dur = Manifest.State == RecordingStates.Recording ? ElapsedSec : Manifest.DurationSec;
            var gameFrames = _gameFrameAtStart >= 0 && _gameFrameLast > _gameFrameAtStart ? _gameFrameLast - _gameFrameAtStart : 0;
            var firstT = _slots.Count > 0 ? _slots[0].Frame.T : 0;
            var lastT = _slots.Count > 0 ? _slots[_slots.Count - 1].Frame.T : 0;
            var dropped = new Dictionary<string, object>
            {
                { "skippedSlots", _scheduler.SkippedSlots },
                { "backpressure", _backpressure },
                { "memoryCap", _memoryCapDrops },
                { "renderErrors", _renderErrors },
                { "readbackErrors", _readbackErrors },
                { "writeErrors", Interlocked.Read(ref _writeErrors) },
            };
            dropped["total"] = _scheduler.SkippedSlots + _backpressure + _memoryCapDrops + _renderErrors + _readbackErrors + Interlocked.Read(ref _writeErrors);
            return new Dictionary<string, object>
            {
                { "framesCaptured", (long)_slots.Count },
                { "framesWritten", (long)written },
                { "pendingWrites", Interlocked.Read(ref _queued) + _pending.Count },
                { "dropped", dropped },
                { "bytesWritten", Interlocked.Read(ref _bytesWritten) },
                { "bytesInFlight", Interlocked.Read(ref _bytesInFlight) },
                { "peakBytesInFlight", Interlocked.Read(ref _peakBytesInFlight) },
                { "maxBytesInFlight", MaxBytesInFlight },
                { "perf", new Dictionary<string, object>
                    {
                        { "gameFps", lastT - firstT > 0.05 ? Math.Round(gameFrames / (lastT - firstT), 1) : 0.0 },
                        { "mainThreadMsPerCaptureAvg", _captureCount > 0 ? Math.Round(_captureMsTotal / _captureCount, 3) : 0.0 },
                        { "mainThreadMsPerCaptureMax", Math.Round(_captureMsMax, 3) },
                        { "encodeWriteMsAvg", encodeCount > 0 ? Math.Round(Interlocked.Read(ref _encodeTicks) * 1000.0 / Stopwatch.Frequency / encodeCount, 2) : 0.0 },
                        { "encodeOnMainThread", s_EncodeOnMainThread },
                    } },
                { "elapsedSec", Math.Round(dur, 3) },
            };
        }

        /// <summary>Live view of the manifest (frames = captured so far, written or not).</summary>
        public RecordingManifest Snapshot()
        {
            if (!IsActive) return Manifest;
            var m = RecordingManifest.FromDict(Manifest.ToDict());
            m.Frames = _slots.Select(s => s.Frame).ToList();
            m.Stats = BuildStats();
            m.DurationSec = Math.Round(ElapsedSec, 4);
            if (_lastWriteError != null && m.LastError == null) m.LastError = _lastWriteError;
            return m;
        }

        private void Persist()
        {
            try
            {
                var snap = Snapshot();
                var json = MiniJSON.Serialize(snap.ToDict());
                var path = Path.Combine(Manifest.Dir, RecordingPaths.ManifestName);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex) { Debug.LogWarning($"[UnityMCP] record: could not write manifest for {Manifest.Id}: {ex.Message}"); }
            RecordingIndex.Write(Manifest);
        }

        internal void PersistManifest() => Persist();
    }

    /// <summary>Contact sheet I/O (main thread): load frames, compose, encode, optional inline copy.</summary>
    internal static class RecordingArtifacts
    {
        public static Dictionary<string, object> BuildContactSheet(RecordingManifest m, SheetOptions opts)
        {
            opts = opts ?? m.Sheet ?? new SheetOptions();
            var canvas = Compose(m, opts, out var layout, out var sampled);
            var path = Path.Combine(m.Dir, RecordingPaths.ContactSheetName);
            File.WriteAllBytes(path, EncodePng(canvas));
            m.Sheet = opts.Clone();
            return new Dictionary<string, object>
            {
                { "path", path },
                { "width", (long)canvas.Width },
                { "height", (long)canvas.Height },
                { "tiles", (long)sampled.Count },
                { "columns", (long)layout.Columns },
                { "rows", (long)layout.Rows },
                { "tileWidth", (long)layout.TileW },
                { "sampledFrames", sampled.Select(i => (object)(long)i).ToList() },
            };
        }

        public static PixelCanvas Compose(RecordingManifest m, SheetOptions opts, out SheetLayout layout, out List<int> sampled)
        {
            return ContactSheetComposer.Compose(m, opts, f =>
            {
                var path = Path.Combine(m.Dir, f.File);
                if (!File.Exists(path)) return null;
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                try
                {
                    if (!tex.LoadImage(File.ReadAllBytes(path))) return null;
                    return (tex.GetPixels32(), tex.width, tex.height);
                }
                finally { UnityEngine.Object.DestroyImmediate(tex); }
            }, out layout, out sampled);
        }

        public static byte[] EncodePng(PixelCanvas canvas)
        {
            var px = canvas.ToBottomUp();
            var bytes = new byte[px.Length * 4];
            for (int i = 0, j = 0; i < px.Length; i++, j += 4)
            {
                bytes[j] = px[i].r; bytes[j + 1] = px[i].g; bytes[j + 2] = px[i].b; bytes[j + 3] = 255;
            }
            return ImageConversion.EncodeArrayToPNG(bytes, GraphicsFormat.R8G8B8A8_UNorm, (uint)canvas.Width, (uint)canvas.Height, 0);
        }

        /// <summary>Inline PNG (base64) of the sheet on disk, downscaled to maxResolution (longest edge, 0 = full).</summary>
        public static Dictionary<string, object> InlineSheet(string sheetPath, int maxResolution)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!tex.LoadImage(File.ReadAllBytes(sheetPath))) return null;
                var (w, h) = CaptureCore.ClampToLongEdge(tex.width, tex.height, maxResolution);
                byte[] png;
                if (w == tex.width && h == tex.height) png = File.ReadAllBytes(sheetPath);
                else
                {
                    var full = new PixelCanvas(tex.width, tex.height, new Color32(0, 0, 0, 255));
                    full.DrawScaled(tex.GetPixels32(), tex.width, tex.height, 0, 0, tex.width, tex.height);
                    png = EncodePng(full.Downscaled(w, h));
                }
                return new Dictionary<string, object>
                {
                    { "image", Convert.ToBase64String(png) },
                    { "encoding", "base64" },
                    { "format", "png" },
                    { "inlineWidth", (long)w },
                    { "inlineHeight", (long)h },
                };
            }
            finally { UnityEngine.Object.DestroyImmediate(tex); }
        }
    }

    /// <summary>
    /// recording-&lt;id&gt;.json pointers in StatusFileStore (Temp/UnityMCP) so
    /// list/status/encode/delete find recordings after a domain reload, even
    /// those written to a custom outputDir.
    /// </summary>
    internal static class RecordingIndex
    {
        private const string Prefix = "recording-";

        public static void Write(RecordingManifest m)
        {
            StatusFileStore.Write(Prefix + m.Id, new Dictionary<string, object>
            {
                { "recordingId", m.Id }, { "dir", m.Dir }, { "state", m.State }, { "startedAt", m.StartedAt }
            });
        }

        public static void Delete(string id) => StatusFileStore.Delete(Prefix + id);

        /// <summary>The manifest from disk, or null.</summary>
        public static RecordingManifest Load(string id)
        {
            var pointer = StatusFileStore.Read(Prefix + id);
            var dir = pointer != null && pointer.TryGetValue("dir", out var d) ? d?.ToString() : null;
            if (string.IsNullOrEmpty(dir)) return null;
            return LoadFromDir(dir);
        }

        public static RecordingManifest LoadFromDir(string dir)
        {
            try
            {
                var path = Path.Combine(dir, RecordingPaths.ManifestName);
                if (!File.Exists(path)) return null;
                var m = RecordingManifest.FromDict(MiniJSON.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>);
                if (m != null) m.Dir = dir;
                return m;
            }
            catch { return null; }
        }

        public static List<string> KnownIds()
        {
            var ids = new List<string>();
            try
            {
                var dir = StatusFileStore.Directory;
                if (!Directory.Exists(dir)) return ids;
                foreach (var f in Directory.GetFiles(dir, Prefix + "*.json"))
                    ids.Add(Path.GetFileNameWithoutExtension(f).Substring(Prefix.Length));
            }
            catch { }
            return ids;
        }

        public static void SaveManifest(RecordingManifest m)
        {
            var path = Path.Combine(m.Dir, RecordingPaths.ManifestName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, MiniJSON.Serialize(m.ToDict()));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            Write(m);
        }
    }

    [InitializeOnLoad]
    internal static class RecordingRegistry
    {
        public const int MaxActive = 2;
        public const int MaxRetained = 32;

        private static readonly List<RecordingSession> s_Sessions = new List<RecordingSession>();
        private static int s_ActiveCount;

        static RecordingRegistry()
        {
            EditorApplication.update -= Tick;
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += () => FinalizeAll(RecordingStopReasons.DomainReload);
            EditorApplication.quitting += () => FinalizeAll(RecordingStopReasons.EditorQuit);
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        /// <summary>True while a recording captures or flushes (read by MCPServer's pump predicate, any thread).</summary>
        public static bool HasActive => Volatile.Read(ref s_ActiveCount) > 0;

        public static int ActiveCount => Volatile.Read(ref s_ActiveCount);

        public static void Add(RecordingSession s)
        {
            s_Sessions.Add(s);
            while (s_Sessions.Count > MaxRetained)
            {
                var old = s_Sessions.FirstOrDefault(x => !x.IsActive);
                if (old == null) break;
                s_Sessions.Remove(old);
            }
            Recount();
        }

        public static void Remove(RecordingSession s)
        {
            s_Sessions.Remove(s);
            Recount();
        }

        public static RecordingSession Find(string id) =>
            string.IsNullOrEmpty(id) ? null : s_Sessions.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

        public static List<RecordingSession> Sessions => new List<RecordingSession>(s_Sessions);

        public static List<RecordingSession> Active => s_Sessions.Where(s => s.IsActive).ToList();

        /// <summary>wait_for onMet.stopRecording: mark the frame where the condition held, capture it, then stop.</summary>
        public static Dictionary<string, object> StopFromWait(string recordingId, string waitId, string conditionText)
        {
            var s = Find(recordingId);
            if (s == null)
                return ToolError.NotFound($"Active recording '{recordingId}'", null, "record {action:\"list\"} shows the known recordings.");
            if (!s.RequestStopAfterNextFrame(RecordingStopReasons.WaitFor, "wait_for met: " + conditionText))
                return ToolError.Make("RECORDING_NOT_ACTIVE", $"Recording '{recordingId}' is {s.State}.", null, false);
            return new Dictionary<string, object>
            {
                { "recordingId", s.Id },
                { "state", s.State },
                { "note", "The next rendered frame is captured with a mark, then the recording stops; call record {action:\"stop\"} for the summary and contact sheet." }
            };
        }

        private static void Tick()
        {
            if (s_Sessions.Count == 0) return;
            foreach (var s in s_Sessions.ToArray())
            {
                try { s.Tick(); }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[UnityMCP] record {s.Id}: tick failed: {ex}");
                    try { s.Manifest.LastError = ex.Message; s.FinalizeNow(RecordingStopReasons.Error); } catch { }
                }
            }
            Recount();
            if (HasActive) EditorAutoTick.ArmAuto();
        }

        private static void Recount() => Volatile.Write(ref s_ActiveCount, s_Sessions.Count(s => s.IsActive));

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            foreach (var s in s_Sessions.ToArray())
            {
                if (s.State != RecordingStates.Recording) continue;
                if (change == PlayModeStateChange.ExitingPlayMode && s.StartedInPlayMode) s.BeginStop(RecordingStopReasons.PlayModeExit);
                else if (change == PlayModeStateChange.ExitingEditMode && !s.StartedInPlayMode) s.BeginStop(RecordingStopReasons.PlayModeEnter);
            }
            Recount();
        }

        internal static void FinalizeAll(string reason)
        {
            foreach (var s in s_Sessions.ToArray())
            {
                try { s.FinalizeNow(reason); }
                catch (Exception ex) { Debug.LogWarning($"[UnityMCP] record {s.Id}: finalize on {reason} failed: {ex.Message}"); }
            }
            Recount();
        }
    }
}

#endif
