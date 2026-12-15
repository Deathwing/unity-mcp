// PlayerCapture — player_capture: the composed frame of a running development
// player (cameras + Screen Space-Overlay UI incl. UI Toolkit panels) read at the
// end of a frame, returned inline as PNG and/or written to a file. Parameters
// mirror the Editor's camera_capture (outputPath, includeInlineImage,
// maxResolution).
//
// Rendering requirement (Windows): a minimized or hidden player window does not
// present, so its backbuffer is black or STALE even though Update keeps
// running (measured: a hidden window kept returning the frame from before it
// was hidden, which no pixel check can tell apart). The window has to be
// visible, but it does NOT need focus: launch it with SW_SHOWNOACTIVATE (or
// restore it without activating) and it renders behind other windows. So a
// minimized / hidden window is refused up front (PLAYER_NOT_RENDERING, unless
// allowHidden), and frames are checked for a single flat color (CAPTURE_BLANK,
// unless allowBlank), both carrying the window state and the reason.
//
// Modules: ScreenCapture.CaptureScreenshotAsTexture needs the built-in Screen
// Capture module; without it the backbuffer is read with Texture2D.ReadPixels
// at end of frame (same pixels). PNG encoding needs the Image Conversion module.

using System;
using System.Collections.Generic;
using System.IO;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP.Runtime
{
    internal static class PlayerCapture
    {
        public const string Description =
            "Screenshot of the running player's composed frame (cameras + overlay UI, UI Toolkit included), read at end of frame. Params (as camera_capture): outputPath (absolute PNG path; relative paths are resolved by the server; when set, the inline image is omitted unless includeInlineImage:true), includeInlineImage, maxResolution (cap on the longest edge of the INLINE image, default 0 = full size; the file keeps full resolution), allowBlank (default false: a frame of one flat color fails with CAPTURE_BLANK plus window diagnostics), allowHidden (default false: a minimized / hidden window fails with PLAYER_NOT_RENDERING, because it does not present and would yield a black or stale frame). The window must be visible but does not need focus (show it with SW_SHOWNOACTIVATE). telemetry {command, params}: a project command declared [MCPPlayerCommand(\"x\", ReadOnly = true)], run in the same end-of-frame just before the grab, so its answer describes the captured pixels (telemetry | telemetryError, telemetryMs; over 4 KB → telemetryTruncated + telemetryPreview). Result: image (inline PNG), width, height, inlineWidth, inlineHeight, outputPath, bytes, method, frame, realtime, unscaledTime, gameTime, timeScale, unscaledDeltaMs, blank, window {visible, minimized, foreground}, warning. For a series of frames use player_capture_burst.";

#if UNITY_MCP_HAS_SCREENCAPTURE
        public const bool ScreenCaptureModule = true;
#else
        public const bool ScreenCaptureModule = false;
#endif
#if UNITY_MCP_HAS_IMAGECONVERSION
        public const bool ImageConversionModule = true;
#else
        public const bool ImageConversionModule = false;
#endif

        public static object Capture(Dictionary<string, object> args)
        {
            var outputPath = PlayerArgs.Str(args, "outputPath");
            var includeInline = outputPath == null || PlayerArgs.Bool(args, "includeInlineImage", false);
            var maxResolution = PlayerArgs.Int(args, "maxResolution", 0, 0, 16384);
            var allowBlank = PlayerArgs.Bool(args, "allowBlank", false);
            var allowHidden = PlayerArgs.Bool(args, "allowHidden", false);
            if (outputPath != null && !Path.IsPathRooted(outputPath))
                throw new PlayerCommandException("INVALID_ARGS", $"outputPath must be absolute (got '{outputPath}').");

#if !UNITY_MCP_HAS_IMAGECONVERSION
            return PlayerArgs.Error("MODULE_MISSING",
                "PNG encoding needs the built-in Image Conversion module, which is disabled in this build.",
                "Enable 'Image Conversion' under Package Manager > Built-in and rebuild.", Diagnostics());
#else
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return PlayerArgs.Error("NO_GRAPHICS", "This player runs without a graphics device (-nographics / headless): nothing is rendered, so there is nothing to capture.", null, Diagnostics());
            if (Screen.width <= 0 || Screen.height <= 0)
                return PlayerArgs.Error("PLAYER_NOT_RENDERING", $"The player's screen is {Screen.width}x{Screen.height}: the window is minimized or not created.", RenderHint, Diagnostics());
            // A minimized / hidden window keeps ticking but stops presenting: the backbuffer then
            // holds a black or an OLD frame, and an old frame passes every pixel check.
            if (!allowHidden && (PlayerWindow.IsMinimized || PlayerWindow.IsHidden))
                return PlayerArgs.Error("PLAYER_NOT_RENDERING",
                    $"The player window is {(PlayerWindow.IsHidden ? "hidden" : "minimized")}: Windows players do not present while minimized or hidden, so a capture would be black or show a stale frame from before.",
                    RenderHint + " Pass allowHidden:true to capture anyway.", Diagnostics());

            var telemetry = TelemetrySpec.Parse(args != null && args.TryGetValue("telemetry", out var t) ? t : null, PlayerBridge.FindCommand);
            var requestedFrame = Time.frameCount;
            return PlayerBridge.RunAtEndOfFrame(
                () => CaptureNow(outputPath, includeInline, maxResolution, allowBlank, requestedFrame, telemetry),
                30,
                () => PlayerArgs.Error("PLAYER_NOT_RENDERING", "End of frame was not reached within 30 frames: the player is not rendering (minimized, hidden, or no camera / graphics output).", RenderHint, Diagnostics()));
#endif
        }

        private const string RenderHint =
            "Show the window without activating it (Win32 ShowWindow SW_SHOWNOACTIVATE / SW_SHOWNA, or launch it with that show state) — it renders behind other windows and keeps the user's focus; do not minimize or hide it for captures.";

        private static Dictionary<string, object> Diagnostics() => new Dictionary<string, object>
        {
            { "window", PlayerWindow.Describe() },
            { "screen", new Dictionary<string, object> { { "width", Screen.width }, { "height", Screen.height } } },
            { "appFocused", Application.isFocused },
            { "runInBackground", Application.runInBackground },
            { "frame", Time.frameCount },
            { "graphicsDeviceType", SystemInfo.graphicsDeviceType.ToString() },
            { "screenCaptureModule", ScreenCaptureModule }
        };

#if UNITY_MCP_HAS_IMAGECONVERSION
        private static object CaptureNow(string outputPath, bool includeInline, int maxResolution, bool allowBlank, int requestedFrame, TelemetrySpec telemetry)
        {
            int w = Screen.width, h = Screen.height;
            Texture2D grabbed = null, rgb = null, small = null;
            // Clock and telemetry first, in this same end-of-frame: they describe the pixels grabbed next.
            var stamp = new Dictionary<string, object>();
            FrameClock.AddTo(stamp);
            if (telemetry != null) foreach (var kv in telemetry.Sample()) stamp[kv.Key] = kv.Value;
            try
            {
                string method;
#if UNITY_MCP_HAS_SCREENCAPTURE
                grabbed = ScreenCapture.CaptureScreenshotAsTexture();
                method = "ScreenCapture.CaptureScreenshotAsTexture";
#else
                grabbed = new Texture2D(w, h, TextureFormat.RGB24, false);
                grabbed.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                grabbed.Apply(false);
                method = "Texture2D.ReadPixels (backbuffer; the Screen Capture module is disabled)";
#endif
                if (grabbed == null)
                    return PlayerArgs.Error("CAPTURE_FAILED", "The screen capture returned no texture.", RenderHint, Diagnostics());
                w = grabbed.width;
                h = grabbed.height;
                var px = grabbed.GetPixels32();
                var stats = PixelStats.Analyze(px);
                var window = PlayerWindow.Describe();
                if (stats.Uniform && !allowBlank)
                {
                    var reason = PlayerWindow.IsMinimized ? "the player window is minimized, and minimized Windows players do not render"
                        : PlayerWindow.IsHidden ? "the player window is hidden (not visible), and hidden windows do not render"
                        : "the frame is a single flat color: the scene may really be empty / one color, the camera may not render yet, or the window is off-screen or covered in a way that suppresses presentation";
                    var err = PlayerArgs.Error("CAPTURE_BLANK", $"The captured {w}x{h} frame is one flat color ({stats.UniformHex}): {reason}.",
                        RenderHint + " Pass allowBlank:true to accept a uniform frame.", Diagnostics());
                    err["uniformColor"] = stats.UniformHex;
                    foreach (var kv in stamp) err[kv.Key] = kv.Value;
                    return err;
                }

                // Re-encode without alpha: backbuffer alpha is often 0, which would make the PNG look empty.
                rgb = new Texture2D(w, h, TextureFormat.RGB24, false);
                rgb.SetPixels32(px);
                var png = rgb.EncodeToPNG(); // encodes the CPU copy: no GPU upload (Apply) needed

                var result = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "width", w },
                    { "height", h },
                    { "method", method },
                    { "frame", Time.frameCount },
                    { "requestedFrame", requestedFrame },
                    { "blank", stats.Uniform },
                    { "meanLuma", Math.Round(stats.MeanLuma, 1) },
                    { "window", window },
                    { "appFocused", Application.isFocused }
                };
                foreach (var kv in stamp) result[kv.Key] = kv.Value;
                if (stats.Uniform) result["uniformColor"] = stats.UniformHex;
                if (PlayerWindow.IsMinimized || PlayerWindow.IsHidden)
                    result["warning"] = "The window is minimized or hidden, so this frame may be stale (the last one rendered while it was visible) or partly black. " + RenderHint;

                if (outputPath != null)
                {
                    var dir = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllBytes(outputPath, png);
                    result["outputPath"] = outputPath;
                    result["bytes"] = png.Length;
                }
                if (includeInline)
                {
                    var fit = PixelStats.Fit(w, h, maxResolution);
                    var inline = png;
                    if (fit.x != w || fit.y != h)
                    {
                        small = new Texture2D(fit.x, fit.y, TextureFormat.RGB24, false);
                        small.SetPixels32(PixelStats.Downscale(px, w, h, fit.x, fit.y));
                        small.Apply(false);
                        inline = small.EncodeToPNG();
                    }
                    result["image"] = Convert.ToBase64String(inline);
                    result["format"] = "png";
                    result["encoding"] = "base64";
                    result["inlineWidth"] = fit.x;
                    result["inlineHeight"] = fit.y;
                }
                return result;
            }
            finally
            {
                if (grabbed != null) UnityEngine.Object.Destroy(grabbed);
                if (rgb != null) UnityEngine.Object.Destroy(rgb);
                if (small != null) UnityEngine.Object.Destroy(small);
            }
        }
#endif
    }

    /// <summary>The player's own top-level window (Windows: UnityWndClass of this process) — visibility for capture / input diagnostics.</summary>
    internal static class PlayerWindow
    {
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string windowName);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        private static IntPtr Find()
        {
            try
            {
                var pid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                var h = IntPtr.Zero;
                // Enumerate by class without a callback (IL2CPP-safe): Unity's player window class.
                for (var guard = 0; guard < 4096; guard++)
                {
                    h = FindWindowEx(IntPtr.Zero, h, "UnityWndClass", null);
                    if (h == IntPtr.Zero) break;
                    GetWindowThreadProcessId(h, out var owner);
                    if (owner == pid) return h;
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        public static bool IsMinimized { get { var h = Find(); return h != IntPtr.Zero && IsIconic(h); } }
        public static bool IsHidden { get { var h = Find(); return h != IntPtr.Zero && !IsWindowVisible(h); } }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        private static IntPtr s_Cached;

        /// <summary>Minimized or hidden, with the window handle cached (a per-frame check must not enumerate every window).</summary>
        public static bool HiddenOrMinimizedCached()
        {
            if (s_Cached == IntPtr.Zero || !IsWindow(s_Cached)) s_Cached = Find();
            return s_Cached != IntPtr.Zero && (IsIconic(s_Cached) || !IsWindowVisible(s_Cached));
        }

        public static Dictionary<string, object> Describe()
        {
            var h = Find();
            if (h == IntPtr.Zero) return new Dictionary<string, object> { { "found", false }, { "platform", "Windows" } };
            return new Dictionary<string, object>
            {
                { "found", true },
                { "visible", IsWindowVisible(h) },
                { "minimized", IsIconic(h) },
                { "foreground", GetForegroundWindow() == h }
            };
        }
#else
        public static bool IsMinimized => false;
        public static bool IsHidden => false;
        public static bool HiddenOrMinimizedCached() => false;

        public static Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            { "found", false },
            { "note", "Window state is only inspected in Windows players." }
        };
#endif
    }
}
