// PlayerCaptureBurst — player_capture_burst: a bounded series of screenshots of
// a running development player, each stamped with the frame clock and,
// optionally, a READ-ONLY project command sampled in the same end-of-frame as
// the pixels. A short natural phase (a 0.9 s warning, a 1.1 s reformation) is
// then captured together with the state that produced it, instead of one RPC
// per screenshot and another for the telemetry, which land on other frames.
//
// It never changes game state or time: no timeScale, no pause, no inference.
// Pixels are grabbed at end of frame (ScreenCapture into a render texture +
// AsyncGPUReadback; ReadPixels where either is unavailable) and PNG-encoded on
// worker threads with a bounded number in flight; a due frame that would
// exceed it is DROPPED and counted, never waited for, so the game keeps its
// frame rate. Output goes to a fresh <outputDir>/burst-<utc>-<n>/ (earlier
// evidence is never overwritten) with burst.json, written also when the burst
// is cut short (client gone, timeout, bridge stopped, maxSeconds).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP.Runtime
{
    /// <summary>What a capture needs to know about a player command to sample it as telemetry.</summary>
    internal sealed class PlayerCommandView
    {
        public string Name;
        public bool ReadOnly;
        public bool Builtin;
        public Func<Dictionary<string, object>, object> Handler;
    }

    /// <summary>A read-only command sampled on a captured frame (player_capture / player_capture_burst `telemetry`).</summary>
    internal sealed class TelemetrySpec
    {
        /// <summary>Serialized telemetry above this is not returned whole (telemetryTruncated + a preview).</summary>
        public const int MaxBytes = 4096;

        public string Command;
        public Dictionary<string, object> Params = new Dictionary<string, object>();
        public Func<Dictionary<string, object>, object> Handler;
        /// <summary>A built-in already answers JSON data; a project command's result is normalized like its unity_player_command answer.</summary>
        public bool Builtin;

        /// <summary>
        /// Null when <paramref name="raw"/> is absent. Accepts "name" or {command, params}.
        /// Throws (INVALID_ARGS, UNKNOWN_COMMAND, TELEMETRY_NOT_READONLY) for anything
        /// that may not run on every captured frame.
        /// </summary>
        public static TelemetrySpec Parse(object raw, Func<string, PlayerCommandView> lookup)
        {
            if (raw == null) return null;
            string command;
            Dictionary<string, object> prms = null;
            if (raw is string s) command = s;
            else if (raw is Dictionary<string, object> d)
            {
                command = PlayerArgs.Str(d, "command");
                if (d.TryGetValue("params", out var p) && p != null)
                {
                    prms = p as Dictionary<string, object>;
                    if (prms == null) throw new PlayerCommandException("INVALID_ARGS", "telemetry.params must be an object.");
                }
            }
            else throw new PlayerCommandException("INVALID_ARGS", "telemetry must be {command, params?} (or the command name).");
            if (string.IsNullOrWhiteSpace(command)) throw new PlayerCommandException("INVALID_ARGS", "telemetry.command is required.");
            command = command.Trim();
            var view = lookup?.Invoke(command);
            if (view == null) throw new PlayerCommandException("UNKNOWN_COMMAND", $"telemetry command '{command}' does not exist in this player (unity_list_players lists its commands).");
            if (!view.ReadOnly)
                throw new PlayerCommandException("TELEMETRY_NOT_READONLY",
                    $"telemetry command '{command}' is not declared read-only, so it is not run on captured frames. Check commands[].readOnly in unity_list_players. If the project command only reads state, declare it [MCPPlayerCommand(\"{command}\", ReadOnly = true)] and rebuild the player.",
                    new Dictionary<string, object> { { "command", command }, { "readOnly", view.ReadOnly }, { "builtin", view.Builtin } });
            return new TelemetrySpec { Command = command, Params = prms ?? new Dictionary<string, object>(), Handler = view.Handler, Builtin = view.Builtin };
        }

        /// <summary>Main thread, in the capture's end-of-frame: runs the command once, never awaits it, caps its size.</summary>
        public Dictionary<string, object> Sample()
        {
            var d = new Dictionary<string, object>();
            var sw = Stopwatch.StartNew();
            try
            {
                var r = Handler(new Dictionary<string, object>(Params));
                if (r is Task)
                    d["telemetryError"] = PlayerArgs.Error("TELEMETRY_ASYNC", $"'{Command}' returned a Task. Telemetry must answer synchronously in the captured frame, so it was not awaited.");
                else
                {
                    // The same JSON data unity_player_command returns for this command (DTO fields, Vector3 as
                    // {x,y,z}), never MiniJSON's ToString of an unknown type. Already on the main thread.
                    var value = Builtin ? r : PlayerBridge.NormalizeResult(r);
                    if (value is Dictionary<string, object> rd && rd.TryGetValue("error", out var e) && e is string)
                        d["telemetryError"] = rd;
                    else Cap(value, d);
                }
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie ? tie.InnerException ?? tie : ex;
                d["telemetryError"] = PlayerArgs.Error(inner is PlayerCommandException pce ? pce.Code : "TELEMETRY_FAILED", inner.GetType().Name + ": " + inner.Message);
            }
            d["telemetryMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            return d;
        }

        /// <summary>
        /// Puts a snapshot of <paramref name="value"/> as telemetry (plain dictionaries, lists and
        /// primitives), or a truncated preview when its JSON exceeds <paramref name="maxBytes"/>.
        /// </summary>
        internal static void Cap(object value, Dictionary<string, object> into, int maxBytes = MaxBytes)
        {
            string json;
            object snapshot;
            try
            {
                json = MiniJSON.Serialize(value) ?? "null";
                // Copied NOW: a burst serializes its frames only when it ends, and a probe may
                // return a reused dictionary, a live list or a deferred query, which would then
                // show the end-of-burst state on every frame.
                snapshot = json.Length > maxBytes ? null : MiniJSON.Deserialize(json);
            }
            catch (Exception ex)
            {
                into["telemetryError"] = PlayerArgs.Error("TELEMETRY_UNSERIALIZABLE", ex.Message);
                return;
            }
            if (json.Length > maxBytes)
            {
                into["telemetryTruncated"] = true;
                into["telemetryBytes"] = json.Length;
                into["telemetryPreview"] = json.Substring(0, maxBytes);
            }
            else into["telemetry"] = snapshot;
        }
    }

    /// <summary>The frame clock of the current frame, as stamped on every capture.</summary>
    internal static class FrameClock
    {
        public static void AddTo(Dictionary<string, object> d)
        {
            d["frame"] = Time.frameCount;
            d["realtime"] = Math.Round(Time.realtimeSinceStartupAsDouble, 4);
            d["unscaledTime"] = Math.Round(Time.unscaledTimeAsDouble, 4);
            d["gameTime"] = Math.Round(Time.timeAsDouble, 4);
            d["timeScale"] = Math.Round(Time.timeScale, 4);
            d["unscaledDeltaMs"] = Math.Round(Time.unscaledDeltaTime * 1000.0, 2);
        }
    }

    internal sealed class BurstOptions
    {
        public const int MaxFrames = 120;
        public const double MaxSecondsCap = 30;
        public const double DefaultMaxSeconds = 10;

        public string OutputDir;
        public int Frames = 10;
        public int IntervalFrames = 1;
        /// <summary>Real-time interval in ms; negative = use <see cref="IntervalFrames"/>.</summary>
        public double IntervalMs = -1;
        public double MaxSeconds = DefaultMaxSeconds;
        public bool AllowBlank;
        public bool AllowHidden;
        public object Telemetry;

        /// <summary>Pure; throws INVALID_ARGS with the bound that was broken.</summary>
        public static BurstOptions Parse(Dictionary<string, object> a)
        {
            var o = new BurstOptions { OutputDir = PlayerArgs.Str(a, "outputDir") };
            if (o.OutputDir == null) throw Invalid("outputDir is required: an absolute directory (the server resolves a relative one against the project). Each burst writes into a new burst-<utc>-<n> folder inside it.");
            if (!Path.IsPathRooted(o.OutputDir)) throw Invalid($"outputDir must be absolute (got '{o.OutputDir}').");
            var frames = PlayerArgs.Dbl(a, "frames", 10);
            if (frames < 1 || frames > MaxFrames || Math.Abs(frames - Math.Round(frames)) > 1e-9) throw Invalid($"frames must be a whole number 1–{MaxFrames} (got {frames.ToString(CultureInfo.InvariantCulture)}).");
            o.Frames = (int)Math.Round(frames);
            var hasFrames = PlayerArgs.Has(a, "intervalFrames");
            var hasMs = PlayerArgs.Has(a, "intervalMs");
            if (hasFrames && hasMs) throw Invalid("Pass intervalFrames or intervalMs, not both.");
            if (hasFrames)
            {
                var f = PlayerArgs.Dbl(a, "intervalFrames", 1);
                if (f < 1 || f > 600) throw Invalid("intervalFrames must be 1–600.");
                o.IntervalFrames = (int)Math.Round(f);
            }
            if (hasMs)
            {
                var ms = PlayerArgs.Dbl(a, "intervalMs", 0);
                if (ms < 0 || ms > 10000) throw Invalid("intervalMs must be 0–10000.");
                o.IntervalMs = ms;
            }
            var max = PlayerArgs.Dbl(a, "maxSeconds", DefaultMaxSeconds);
            if (!(max > 0) || max > MaxSecondsCap) throw Invalid($"maxSeconds must be greater than 0 and at most {MaxSecondsCap.ToString(CultureInfo.InvariantCulture)}.");
            o.MaxSeconds = max;
            o.AllowBlank = PlayerArgs.Bool(a, "allowBlank", false);
            o.AllowHidden = PlayerArgs.Bool(a, "allowHidden", false);
            if (a != null && a.TryGetValue("telemetry", out var t)) o.Telemetry = t;
            return o;
        }

        private static PlayerCommandException Invalid(string message) => new PlayerCommandException("INVALID_ARGS", message);
    }

    /// <summary>Pure: which frames a burst captures. The first frame is always due; then every intervalFrames, or on a fixed real-time grid of intervalMs (missed grid points are skipped, never bunched).</summary>
    internal sealed class BurstScheduler
    {
        private readonly int _intervalFrames;
        private readonly double _intervalMs;
        private bool _started;
        private int _lastFrame;
        private double _anchorMs;
        private double _nextMs;

        public BurstScheduler(int intervalFrames, double intervalMs)
        {
            _intervalFrames = Math.Max(1, intervalFrames);
            _intervalMs = intervalMs;
        }

        public bool Due(int frame, double nowMs)
        {
            if (!_started) return true;
            if (frame <= _lastFrame) return false;
            return _intervalMs >= 0 ? nowMs >= _nextMs : frame - _lastFrame >= _intervalFrames;
        }

        /// <summary>A due slot was used (captured or dropped).</summary>
        public void Took(int frame, double nowMs)
        {
            if (!_started) { _started = true; _anchorMs = nowMs; }
            _lastFrame = frame;
            if (_intervalMs > 0) _nextMs = _anchorMs + _intervalMs * (Math.Floor((nowMs - _anchorMs) / _intervalMs) + 1);
            else _nextMs = nowMs;
        }
    }

    /// <summary>Pure: why a burst stops capturing now (null = go on, "" = all requested frames taken).</summary>
    internal static class BurstStop
    {
        public static string Reason(int captured, int requested, bool clientGone, bool bridgeStopped, double nowSeconds, double deadlineSeconds, bool deadlineIsTimeout)
        {
            if (captured >= requested) return "";
            if (bridgeStopped) return "bridgeStopped";
            if (clientGone) return "clientGone";
            if (nowSeconds >= deadlineSeconds) return deadlineIsTimeout ? "timeout" : "maxSeconds";
            return null;
        }
    }

    internal static class BurstPaths
    {
        public const string ManifestName = "burst.json";

        /// <summary>A directory under <paramref name="outputDir"/> that does not exist yet: burst-&lt;utc&gt;-&lt;n&gt;.</summary>
        public static string NewBurstDir(string outputDir, DateTime utc, Func<string, bool> exists)
        {
            var stem = "burst-" + utc.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            for (var n = 1; n < 1000; n++)
            {
                var p = Path.Combine(outputDir, stem + "-" + n.ToString(CultureInfo.InvariantCulture));
                if (!exists(p)) return p;
            }
            throw new PlayerCommandException("OUTPUT_EXISTS", $"No free burst folder name under '{outputDir}'.");
        }

        public static string FrameFile(int index) => "frame_" + index.ToString("D4", CultureInfo.InvariantCulture) + ".png";
    }

    /// <summary>Pure pixel fix-ups of a captured RGBA32 buffer before PNG encoding.</summary>
    internal static class BurstPixels
    {
        /// <summary>
        /// In place: alpha forced to 255 (the backbuffer's alpha is often 0, which makes a PNG
        /// look empty), rows flipped when <paramref name="flip"/> (a screen capture into a
        /// render texture is upside down where graphicsUVStartsAtTop).
        /// </summary>
        public static void Prepare(byte[] rgba, int width, int height, bool flip)
        {
            if (rgba == null) return;
            for (var i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
            if (!flip || height < 2) return;
            var row = width * 4;
            var tmp = new byte[row];
            for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
            {
                Buffer.BlockCopy(rgba, top * row, tmp, 0, row);
                Buffer.BlockCopy(rgba, bottom * row, rgba, top * row, row);
                Buffer.BlockCopy(tmp, 0, rgba, bottom * row, row);
            }
        }

        /// <summary>One flat color (sampled; same tolerance as player_capture's blank check)?</summary>
        public static bool IsUniform(byte[] rgba, int maxSamples = 262144)
        {
            if (rgba == null || rgba.Length < 4) return true;
            var pixels = rgba.Length / 4;
            var step = Math.Max(1, pixels / Math.Max(1, maxSamples));
            byte minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;
            for (var p = 0; p < pixels; p += step)
            {
                var i = p * 4;
                byte r = rgba[i], g = rgba[i + 1], b = rgba[i + 2];
                if (r < minR) minR = r; if (r > maxR) maxR = r;
                if (g < minG) minG = g; if (g > maxG) maxG = g;
                if (b < minB) minB = b; if (b > maxB) maxB = b;
            }
            var tol = PixelStats.UniformTolerance;
            return maxR - minR <= tol && maxG - minG <= tol && maxB - minB <= tol;
        }
    }

    /// <summary>The burst runner (main thread + PNG workers). One burst at a time per player.</summary>
    internal static class PlayerCaptureBurst
    {
        public const string Description =
            "A bounded burst of screenshots with frame telemetry, for short natural phases. Params: outputDir (absolute; the server resolves a relative one; every burst writes into a NEW burst-<utc>-<n> folder inside it), frames (1–120, default 10), intervalFrames (default 1) OR intervalMs (real time), maxSeconds (default 10, max 30), allowBlank, allowHidden (as player_capture: a hidden/minimized window at the start fails, single blank frames are only flagged), telemetry {command, params} — a project command declared [MCPPlayerCommand(\"x\", ReadOnly = true)], run in the SAME end-of-frame as each capture; its result is copied as it was on that frame. Never changes timeScale or game state. Frames that would back up the PNG encoders are dropped and counted (dropped.backlog), never waited for. Result + burst.json: frames [{index, file, frame, realtime, unscaledTime, gameTime, timeScale, unscaledDeltaMs, captureMainThreadMs, blank, windowHidden, telemetry | telemetryError, telemetryMs}], dropped {reason: count}, truncated (clientGone | timeout | bridgeStopped | maxSeconds | error, with lastCaptureError) when cut short, effectiveIntervalMs. One burst at a time (BURST_ACTIVE).";

        private const int MaxInFlight = 4;
        /// <summary>Kept back from the call's timeoutMs for draining the encoders and answering.</summary>
        private const int AnswerMarginMs = 5000;
        /// <summary>The answer must be on its way this long before the caller's timeoutMs runs out.</summary>
        internal const double AnswerSlackSeconds = 1;
        internal const double DrainSeconds = 10;
        /// <summary>A run still unfinished this long after its drain should have ended is dead (its coroutine stopped).</summary>
        internal const double AbandonSlackSeconds = 5;

        private static Run s_Active;

        /// <summary>One captured frame. Entry is main-thread only; the worker fills the other fields, read once Done.</summary>
        internal sealed class FrameRecord
        {
            public Dictionary<string, object> Entry;
            public string File;
            public int Width, Height;
            public bool Blank;
            public long Bytes;
            public string WriteError;
            public volatile bool Done;

            public Dictionary<string, object> Result()
            {
                var d = new Dictionary<string, object>(Entry);
                if (!Done) { d["pending"] = true; return d; }
                d["width"] = Width;
                d["height"] = Height;
                if (WriteError != null) d["writeError"] = WriteError;
                else { d["blank"] = Blank; d["bytes"] = Bytes; }
                return d;
            }
        }

        internal sealed class Run
        {
            public string Id;
            public string Dir;
            public BurstOptions Options;
            public TelemetrySpec Telemetry;
            public BurstScheduler Scheduler;
            public TaskCompletionSource<object> Tcs;
            public CancellationToken ClientGone;
            public double DeadlineRealtime;
            public bool DeadlineIsTimeout;
            /// <summary>Realtime by which the answer must leave so the caller still waits for it (no call context: never).</summary>
            public double AnswerByRealtime = double.MaxValue;
            public double StartRealtime;
            public int StartFrame;
            public int Width, Height;
            public RenderTexture ScreenRt;
            public Texture2D SyncTex;
            public readonly List<FrameRecord> Frames = new List<FrameRecord>();
            public readonly Dictionary<string, int> Dropped = new Dictionary<string, int>();
            public int Captured;
            public int InFlight;
            public string Truncated;
            public string LastError;
            public bool Finished;
            public void Drop(string reason) => Dropped[reason] = (Dropped.TryGetValue(reason, out var n) ? n : 0) + 1;
        }

        /// <summary>The handler (main thread). Returns a Task the bridge awaits.</summary>
        public static object Start(Dictionary<string, object> args)
        {
            var o = BurstOptions.Parse(args);
#if !UNITY_MCP_HAS_IMAGECONVERSION
            return PlayerArgs.Error("MODULE_MISSING", "PNG encoding needs the built-in Image Conversion module, which is disabled in this build.",
                "Enable 'Image Conversion' under Package Manager > Built-in and rebuild.");
#else
            var active = s_Active;
            if (active != null && !active.Finished)
            {
                if (!IsAbandoned(active, Time.realtimeSinceStartupAsDouble))
                    return PlayerArgs.Error("BURST_ACTIVE", $"A capture burst is already running ({active.Id}).", "Wait for it to finish (its call returns), or let it run out; bursts never overlap.",
                        new Dictionary<string, object> { { "burstId", active.Id } });
                // Its coroutine stopped without finishing (host disabled, an exception outside a
                // frame step): close it out, so it does not refuse every later burst.
                active.Truncated = active.Truncated ?? "error";
                active.LastError = active.LastError ?? "The burst stopped running without finishing; it was closed when the next burst started.";
                Finish(active);
            }
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return PlayerArgs.Error("NO_GRAPHICS", "This player runs without a graphics device (-nographics / headless): nothing is rendered, so there is nothing to capture.");
            if (Screen.width <= 0 || Screen.height <= 0)
                return PlayerArgs.Error("PLAYER_NOT_RENDERING", $"The player's screen is {Screen.width}x{Screen.height}: the window is minimized or not created.");
            if (!o.AllowHidden && PlayerWindow.HiddenOrMinimizedCached())
                return PlayerArgs.Error("PLAYER_NOT_RENDERING",
                    "The player window is minimized or hidden: Windows players do not present then, so every frame would be black or stale.",
                    "Show it without activating it (SW_SHOWNOACTIVATE), or pass allowHidden:true.", new Dictionary<string, object> { { "window", PlayerWindow.Describe() } });
            var telemetry = TelemetrySpec.Parse(o.Telemetry, PlayerBridge.FindCommand);

            var call = PlayerBridge.CurrentCall;
            var now = Time.realtimeSinceStartupAsDouble;
            var run = new Run
            {
                Id = "burst-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                Options = o,
                Telemetry = telemetry,
                Scheduler = new BurstScheduler(o.IntervalFrames, o.IntervalMs),
                Tcs = new TaskCompletionSource<object>(),
                ClientGone = call?.ClientGone ?? CancellationToken.None,
                StartRealtime = now,
                StartFrame = Time.frameCount,
                Width = Screen.width,
                Height = Screen.height
            };
            // The caller stops listening at its timeoutMs: stop capturing early enough to answer.
            var budget = o.MaxSeconds;
            if (call != null)
            {
                var callLeft = (call.TimeoutMs - call.ElapsedMs) / 1000.0;
                run.AnswerByRealtime = now + callLeft - AnswerSlackSeconds;
                var remaining = callLeft - AnswerMarginMs / 1000.0;
                if (remaining < budget) { budget = Math.Max(0.5, remaining); run.DeadlineIsTimeout = true; }
            }
            run.DeadlineRealtime = now + budget;
            try
            {
                run.Dir = BurstPaths.NewBurstDir(o.OutputDir, DateTime.UtcNow, p => Directory.Exists(p) || File.Exists(p));
                Directory.CreateDirectory(run.Dir);
            }
            catch (PlayerCommandException) { throw; }
            catch (Exception ex)
            {
                return PlayerArgs.Error("OUTPUT_FAILED", $"Could not create the burst folder under '{o.OutputDir}': {ex.Message}");
            }
            if (!PlayerBridge.StartHostCoroutine(Loop(run)))
                return PlayerArgs.Error("PLAYER_BRIDGE_STOPPED", "The player bridge host object is gone (bridge stopped).");
            s_Active = run;
            PlayerBridge.Stopping += OnBridgeStopping;
            return run.Tcs.Task;
#endif
        }

        /// <summary>Pure: a run whose coroutine should have finished (deadline + drain) long ago but never did.</summary>
        internal static bool IsAbandoned(Run run, double nowRealtime) =>
            run != null && !run.Finished && nowRealtime > run.DeadlineRealtime + DrainSeconds + AbandonSlackSeconds;

        /// <summary>Pure: until when the encoders may still be waited for — never past the moment the caller stops listening.</summary>
        internal static double DrainUntil(Run run, double nowRealtime) =>
            Math.Max(nowRealtime, Math.Min(nowRealtime + DrainSeconds, run.AnswerByRealtime));

#if UNITY_MCP_HAS_IMAGECONVERSION
        private static IEnumerator Loop(Run run)
        {
            var endOfFrame = new WaitForEndOfFrame();
            while (!run.Finished)
            {
                yield return endOfFrame;
                if (run.Finished) yield break;
                if (!Step(run, Time.frameCount, Time.realtimeSinceStartupAsDouble, Screen.width, Screen.height, Capture)) break;
            }
            // Drain: let the readbacks and PNG writers of captured frames finish (bounded).
            var drainUntil = DrainUntil(run, Time.realtimeSinceStartupAsDouble);
            while (!run.Finished && Volatile.Read(ref run.InFlight) > 0 && Time.realtimeSinceStartupAsDouble < drainUntil)
                yield return null;
            if (!run.Finished) Finish(run);
        }

        /// <summary>One capture at end of frame: clock + telemetry first, then the pixels of the same frame.</summary>
        private static bool Capture(Run run, int index)
        {
            var sw = Stopwatch.StartNew();
            var file = BurstPaths.FrameFile(index);
            var entry = new Dictionary<string, object> { { "index", index }, { "file", file } };
            FrameClock.AddTo(entry);
            if (run.Telemetry != null) foreach (var kv in run.Telemetry.Sample()) entry[kv.Key] = kv.Value;
            entry["windowHidden"] = PlayerWindow.HiddenOrMinimizedCached();
            var record = new FrameRecord { Entry = entry, File = file, Width = run.Width, Height = run.Height };
            int w = run.Width, h = run.Height;
            var counted = false;
            try
            {
#if UNITY_MCP_HAS_SCREENCAPTURE
                if (SystemInfo.supportsAsyncGPUReadback)
                {
                    if (run.ScreenRt == null || !run.ScreenRt.IsCreated())
                    {
                        run.ScreenRt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32) { name = "UnityMCP Burst RT", hideFlags = HideFlags.HideAndDontSave };
                        run.ScreenRt.Create();
                    }
                    ScreenCapture.CaptureScreenshotIntoRenderTexture(run.ScreenRt);
                    var flip = SystemInfo.graphicsUVStartsAtTop;
                    Interlocked.Increment(ref run.InFlight);
                    counted = true;
                    AsyncGPUReadback.Request(run.ScreenRt, 0, TextureFormat.RGBA32, req =>
                    {
                        if (req.hasError) { Complete(run, record, "the GPU readback failed"); return; }
                        byte[] bytes;
                        try { bytes = req.GetData<byte>().ToArray(); }
                        catch (Exception ex) { Complete(run, record, "readback: " + ex.Message); return; }
                        Encode(run, record, bytes, flip);
                    });
                    entry["method"] = "ScreenCapture.CaptureScreenshotIntoRenderTexture + AsyncGPUReadback";
                }
                else
#endif
                {
                    // Backbuffer at end of frame (no Screen Capture module or no async readback): same pixels, read synchronously.
                    if (run.SyncTex == null || run.SyncTex.width != w || run.SyncTex.height != h)
                    {
                        if (run.SyncTex != null) UnityEngine.Object.Destroy(run.SyncTex);
                        run.SyncTex = new Texture2D(w, h, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                    }
                    run.SyncTex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    var bytes = run.SyncTex.GetRawTextureData<byte>().ToArray();
                    Interlocked.Increment(ref run.InFlight);
                    counted = true;
                    Encode(run, record, bytes, flip: false);
                    entry["method"] = "Texture2D.ReadPixels (backbuffer)";
                }
            }
            catch (Exception ex)
            {
                if (counted) Interlocked.Decrement(ref run.InFlight);
                run.Drop("captureFailed");
                run.LastError = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            entry["captureMainThreadMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            run.Frames.Add(record);
            return true;
        }

        /// <summary>Worker thread: fix alpha/orientation, check for a flat frame, encode, write.</summary>
        private static void Encode(Run run, FrameRecord record, byte[] rgba, bool flip)
        {
            Task.Run(() =>
            {
                string error = null;
                try
                {
                    BurstPixels.Prepare(rgba, record.Width, record.Height, flip);
                    record.Blank = BurstPixels.IsUniform(rgba);
                    var png = ImageConversion.EncodeArrayToPNG(rgba, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, (uint)record.Width, (uint)record.Height, 0);
                    File.WriteAllBytes(Path.Combine(run.Dir, record.File), png);
                    record.Bytes = png.Length;
                }
                catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
                Complete(run, record, error);
            });
        }
#endif

        private static void OnBridgeStopping()
        {
            var run = s_Active;
            if (run == null || run.Finished) return;
            run.Truncated = run.Truncated ?? "bridgeStopped";
            Finish(run);
        }

        /// <summary>
        /// One end-of-frame of a burst (main thread): stop, skip, drop or capture. False = stop
        /// capturing. Never throws: a failure ends the burst as truncated "error" (lastCaptureError),
        /// so the call is still answered and later bursts are not refused as BURST_ACTIVE.
        /// </summary>
        internal static bool Step(Run run, int frame, double nowRealtime, int screenWidth, int screenHeight, Func<Run, int, bool> capture)
        {
            try
            {
                var stop = BurstStop.Reason(run.Captured, run.Options.Frames, run.ClientGone.IsCancellationRequested, false, nowRealtime, run.DeadlineRealtime, run.DeadlineIsTimeout);
                if (stop != null) { if (stop.Length > 0) run.Truncated = stop; return false; }
                var nowMs = nowRealtime * 1000.0;
                if (!run.Scheduler.Due(frame, nowMs)) return true;
                run.Scheduler.Took(frame, nowMs);
                if (screenWidth != run.Width || screenHeight != run.Height)
                {
                    run.Width = screenWidth;
                    run.Height = screenHeight;
                    ReleaseTextures(run);
                    run.Drop("resized");
                    return true;
                }
                if (Volatile.Read(ref run.InFlight) >= MaxInFlight) { run.Drop("backlog"); return true; }
                if (capture(run, run.Captured)) run.Captured++;
                return true;
            }
            catch (Exception ex)
            {
                run.LastError = ex.GetType().Name + ": " + ex.Message;
                run.Truncated = run.Truncated ?? "error";
                return false;
            }
        }

        private static void Complete(Run run, FrameRecord record, string error)
        {
            record.WriteError = error;
            record.Done = true;
            Interlocked.Decrement(ref run.InFlight);
        }

        private static void ReleaseTextures(Run run)
        {
            if (run.ScreenRt != null) { run.ScreenRt.Release(); UnityEngine.Object.Destroy(run.ScreenRt); run.ScreenRt = null; }
            if (run.SyncTex != null) { UnityEngine.Object.Destroy(run.SyncTex); run.SyncTex = null; }
        }

        /// <summary>Writes burst.json (also for a cut-short burst) and answers the call — always, even when building the answer fails.</summary>
        internal static void Finish(Run run)
        {
            if (run.Finished) return;
            run.Finished = true;
            PlayerBridge.Stopping -= OnBridgeStopping;
            if (ReferenceEquals(s_Active, run)) s_Active = null;
            try { ReleaseTextures(run); } catch { }
            object answer;
            try { answer = Answer(run); }
            catch (Exception ex)
            {
                answer = PlayerArgs.Error("BURST_FAILED", $"The burst ended ({run.Truncated ?? "complete"}) but its result could not be built: {ex.GetType().Name}: {ex.Message}",
                    "The frame PNGs already written are in 'dir'.", new Dictionary<string, object> { { "burstId", run.Id }, { "dir", run.Dir } });
            }
            run.Tcs.TrySetResult(answer);
        }

        private static Dictionary<string, object> Answer(Run run)
        {
            var manifest = BuildManifest(run.Id, PlayerBridge.PlayerId, run.Dir, run.Options, run.StartFrame,
                run.Frames.Select(f => f.Result()).ToList(), run.Dropped, run.Truncated, run.Frames.Any(f => !f.Done));
            if (run.LastError != null) manifest["lastCaptureError"] = run.LastError;
            var manifestPath = Path.Combine(run.Dir, BurstPaths.ManifestName);
            try { File.WriteAllText(manifestPath, MiniJSON.Serialize(manifest)); manifest["manifestPath"] = manifestPath; }
            catch (Exception ex) { manifest["manifestError"] = ex.Message; }
            var written = run.Frames.Where(f => f.Done && f.WriteError == null).ToList();
            if (written.Count > 0 && !run.Options.AllowBlank && written.All(f => f.Blank))
            {
                var err = PlayerArgs.Error("CAPTURE_BLANK", $"All {written.Count} captured frames are one flat color: the window may be off-screen or covered, the camera not rendering yet, or the scene really is one color.",
                    "The frames and burst.json were kept. Pass allowBlank:true to accept uniform frames.");
                foreach (var kv in manifest) err[kv.Key] = kv.Value;
                return err;
            }
            return manifest;
        }

        /// <summary>Pure: the burst.json / result body.</summary>
        internal static Dictionary<string, object> BuildManifest(string burstId, string playerId, string dir, BurstOptions o, int startFrame,
            List<Dictionary<string, object>> frames, Dictionary<string, int> dropped, string truncated, bool unfinishedWrites)
        {
            var d = new Dictionary<string, object>
            {
                { "burstId", burstId },
                { "playerId", playerId },
                { "dir", dir },
                { "requested", o.Frames },
                { "captured", frames.Count },
                { "startedAtFrame", startFrame },
                { "interval", o.IntervalMs >= 0 ? (object)new Dictionary<string, object> { { "ms", o.IntervalMs } } : new Dictionary<string, object> { { "frames", o.IntervalFrames } } },
                { "maxSeconds", o.MaxSeconds },
                { "frames", frames.Cast<object>().ToList() },
                { "dropped", dropped.ToDictionary(kv => kv.Key, kv => (object)kv.Value) }
            };
            if (truncated != null) d["truncated"] = truncated;
            if (unfinishedWrites) d["note"] = "Some frames were still being written when the burst answered; their files may be missing.";
            if (frames.Count >= 2 && frames[0].TryGetValue("realtime", out var a) && frames[frames.Count - 1].TryGetValue("realtime", out var b))
            {
                var span = Convert.ToDouble(b, CultureInfo.InvariantCulture) - Convert.ToDouble(a, CultureInfo.InvariantCulture);
                d["effectiveIntervalMs"] = Math.Round(span * 1000.0 / (frames.Count - 1), 2);
            }
            return d;
        }
    }
}
