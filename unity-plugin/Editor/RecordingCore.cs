// RecordingCore — the pure, unit-tested parts of the `record` tool:
// option parsing and limits, the capture-rate scheduler, the lifecycle state
// machine, output-path handling, contact-sheet frame sampling and grid
// layout, a tiny built-in 5x7 bitmap font plus CPU pixel ops for the sheet,
// the on-disk manifest, and the ffmpeg command line. Nothing here touches a
// Unity API that needs the main thread, a GPU or play mode (Color32 is a
// plain struct), so all of it runs in EditMode tests.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using UnityEngine;

namespace UnityMCP
{
    // ─── Lifecycle ───────────────────────────────────────────────────────

    internal static class RecordingStates
    {
        public const string Recording = "recording";
        public const string Finalizing = "finalizing";
        public const string Completed = "completed";
        public const string Failed = "failed";

        /// <summary>Capturing or flushing — the editor must keep ticking.</summary>
        public static bool IsActive(string s) => s == Recording || s == Finalizing;

        public static bool IsTerminal(string s) => s == Completed || s == Failed;

        /// <summary>recording → finalizing → completed; recording/finalizing → failed. Terminal states never move.</summary>
        public static bool CanTransition(string from, string to)
        {
            switch (from)
            {
                case Recording: return to == Finalizing || to == Failed;
                case Finalizing: return to == Completed || to == Failed;
                default: return false;
            }
        }
    }

    internal static class RecordingStopReasons
    {
        public const string Requested = "requested";
        public const string MaxFrames = "maxFrames";
        public const string MaxSeconds = "maxSeconds";
        public const string PlayModeExit = "playModeExit";
        public const string PlayModeEnter = "playModeEnter";
        public const string DomainReload = "domainReload";
        public const string EditorQuit = "editorQuit";
        public const string WaitFor = "waitFor";
        public const string Error = "error";
    }

    // ─── Options ─────────────────────────────────────────────────────────

    internal sealed class RecordingOptions
    {
        public const double DefaultFps = 10;
        public const double MinFps = 0.1;
        public const double MaxFps = 60;
        public const int DefaultMaxFrames = 300;
        public const int MaxMaxFrames = 10000;
        public const double DefaultMaxSeconds = 600;
        public const double MaxMaxSeconds = 3600;
        public const int DefaultMaxResolution = 960;
        public const int DefaultQuality = 85;
        public const int DefaultMaxTiles = 24;
        public const int MaxMaxTiles = 100;
        public const int DefaultTileWidth = 320;
        public const int MaxColumns = 16;

        public string Source = "screen";
        public string Camera = "main";
        public double Fps = DefaultFps;
        public int MaxFrames = DefaultMaxFrames;
        public double MaxSeconds = DefaultMaxSeconds;
        public int Width;
        public int Height;
        public int MaxResolution = DefaultMaxResolution;
        public string Format = "png";
        public int Quality = DefaultQuality;
        public string OutputDir;
        public SheetOptions Sheet = new SheetOptions();

        public string Extension => Format == "jpg" ? "jpg" : "png";

        /// <summary>
        /// Parse `start` arguments. <paramref name="isPlaying"/> picks the
        /// default source (screen in play mode, camera otherwise) and rejects
        /// source:"screen" outside play mode. Returns false with a ToolError
        /// envelope in <paramref name="error"/>.
        /// </summary>
        public static bool TryParse(Dictionary<string, object> args, bool isPlaying, out RecordingOptions options, out Dictionary<string, object> error)
        {
            options = new RecordingOptions();
            error = null;
            args = args ?? new Dictionary<string, object>();
            var problems = new List<string>();

            var source = Str(args, "source");
            if (Bool(args, "includeUI")) source = source ?? "screen";
            if (Bool(args, "includeUI") && source == "camera")
                problems.Add("includeUI:true needs source:\"screen\" (camera renders never contain Screen Space-Overlay UI).");
            options.Source = string.IsNullOrEmpty(source) ? (isPlaying ? "screen" : "camera") : source.ToLowerInvariant();
            if (options.Source != "screen" && options.Source != "camera")
                problems.Add($"source must be \"screen\" or \"camera\" (got \"{source}\").");

            var cam = Str(args, "camera");
            if (!string.IsNullOrEmpty(cam)) options.Camera = cam.Trim();

            if (!Num(args, "fps", DefaultFps, problems, out var fps)) { }
            else if (fps < MinFps || fps > MaxFps) problems.Add($"fps must be between {MinFps} and {MaxFps} (got {Fmt(fps)}).");
            else options.Fps = fps;

            if (Num(args, "maxFrames", DefaultMaxFrames, problems, out var maxFrames))
            {
                if (maxFrames < 1 || maxFrames > MaxMaxFrames) problems.Add($"maxFrames must be between 1 and {MaxMaxFrames} (got {Fmt(maxFrames)}).");
                else options.MaxFrames = (int)Math.Round(maxFrames);
            }

            if (Num(args, "maxSeconds", DefaultMaxSeconds, problems, out var maxSeconds))
            {
                if (maxSeconds <= 0 || maxSeconds > MaxMaxSeconds) problems.Add($"maxSeconds must be > 0 and at most {MaxMaxSeconds} (got {Fmt(maxSeconds)}).");
                else options.MaxSeconds = maxSeconds;
            }

            if (Num(args, "width", 0, problems, out var w)) options.Width = Math.Max(0, Math.Min(CaptureCore.MaxDimension, (int)Math.Round(w)));
            if (Num(args, "height", 0, problems, out var h)) options.Height = Math.Max(0, Math.Min(CaptureCore.MaxDimension, (int)Math.Round(h)));
            if (options.Source == "screen" && (options.Width > 0 || options.Height > 0))
                problems.Add("width/height apply to source:\"camera\" only; source:\"screen\" records the Game view at its native size (cap it with maxResolution).");

            if (Num(args, "maxResolution", DefaultMaxResolution, problems, out var maxRes))
            {
                var mr = (int)Math.Round(maxRes);
                options.MaxResolution = mr <= 0 ? CaptureCore.MaxDimension : Math.Max(16, Math.Min(CaptureCore.MaxDimension, mr));
            }

            var format = Str(args, "format");
            if (!string.IsNullOrEmpty(format))
            {
                var f = format.ToLowerInvariant();
                if (f == "jpeg") f = "jpg";
                if (f != "png" && f != "jpg") problems.Add($"format must be \"png\" or \"jpg\" (got \"{format}\").");
                else options.Format = f;
            }

            if (Num(args, "quality", DefaultQuality, problems, out var q))
            {
                if (q < 1 || q > 100) problems.Add($"quality must be between 1 and 100 (got {Fmt(q)}).");
                else options.Quality = (int)Math.Round(q);
            }

            var outputDir = Str(args, "outputDir");
            if (!string.IsNullOrWhiteSpace(outputDir)) options.OutputDir = outputDir.Trim();

            if (!SheetOptions.TryParse(args, options.Sheet, problems)) { }

            if (problems.Count > 0)
            {
                error = ToolError.InvalidArgs(string.Join(" ", problems));
                return false;
            }

            if (options.Source == "screen" && !isPlaying)
            {
                error = ToolError.NotSupported(
                    "source:\"screen\" records the composited Game view, which only renders in play mode.",
                    "Enter play mode first (manage_editor {action:\"play\"}), or use source:\"camera\" (works in edit mode, no overlay UI).");
                return false;
            }
            return true;
        }

        internal static string Str(Dictionary<string, object> args, string key) =>
            args != null && args.TryGetValue(key, out var v) && v != null ? v.ToString() : null;

        internal static bool Bool(Dictionary<string, object> args, string key)
        {
            if (args == null || !args.TryGetValue(key, out var v) || v == null) return false;
            if (v is bool b) return b;
            return bool.TryParse(v.ToString(), out var p) && p;
        }

        /// <summary>Reads an optional finite number; false (+ problem) when present but not a number.</summary>
        internal static bool Num(Dictionary<string, object> args, string key, double fallback, List<string> problems, out double value)
        {
            value = fallback;
            if (args == null || !args.TryGetValue(key, out var raw) || raw == null) return true;
            double d;
            switch (raw)
            {
                case double dd: d = dd; break;
                case float ff: d = ff; break;
                case long l: d = l; break;
                case int i: d = i; break;
                case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed): d = parsed; break;
                default:
                    problems.Add($"{key} must be a number.");
                    return false;
            }
            if (double.IsNaN(d) || double.IsInfinity(d))
            {
                problems.Add($"{key} must be a finite number.");
                return false;
            }
            value = d;
            return true;
        }

        internal static string Fmt(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);
    }

    /// <summary>Contact-sheet options (accepted by start and stop).</summary>
    internal sealed class SheetOptions
    {
        /// <summary>0 = automatic.</summary>
        public int Columns;
        public int MaxTiles = RecordingOptions.DefaultMaxTiles;
        public int TileWidth = RecordingOptions.DefaultTileWidth;

        public SheetOptions Clone() => new SheetOptions { Columns = Columns, MaxTiles = MaxTiles, TileWidth = TileWidth };

        public bool SameAs(SheetOptions o) => o != null && o.Columns == Columns && o.MaxTiles == MaxTiles && o.TileWidth == TileWidth;

        /// <summary>True when any sheet option is present in <paramref name="args"/>.</summary>
        public static bool AnyGiven(Dictionary<string, object> args) =>
            args != null && (args.ContainsKey("columns") || args.ContainsKey("maxTiles") || args.ContainsKey("tileWidth"));

        public static bool TryParse(Dictionary<string, object> args, SheetOptions into, List<string> problems)
        {
            var before = problems.Count;
            if (RecordingOptions.Num(args, "columns", into.Columns, problems, out var c))
            {
                if (c < 0 || c > RecordingOptions.MaxColumns) problems.Add($"columns must be between 0 (auto) and {RecordingOptions.MaxColumns}.");
                else into.Columns = (int)Math.Round(c);
            }
            if (RecordingOptions.Num(args, "maxTiles", into.MaxTiles, problems, out var t))
            {
                if (t < 1 || t > RecordingOptions.MaxMaxTiles) problems.Add($"maxTiles must be between 1 and {RecordingOptions.MaxMaxTiles}.");
                else into.MaxTiles = (int)Math.Round(t);
            }
            if (RecordingOptions.Num(args, "tileWidth", into.TileWidth, problems, out var tw))
            {
                if (tw < 64 || tw > 1024) problems.Add("tileWidth must be between 64 and 1024.");
                else into.TileWidth = (int)Math.Round(tw);
            }
            return problems.Count == before;
        }
    }

    // ─── Capture-rate scheduler ──────────────────────────────────────────

    internal enum CaptureDecisionKind { Idle, Capture, Stop }

    internal struct CaptureDecision
    {
        public CaptureDecisionKind Kind;
        public string StopReason;
        public bool Forced;
        /// <summary>Capture slots that passed without a rendered frame (game slower than the capture rate).</summary>
        public long SkippedSlots;
    }

    /// <summary>
    /// Decides, once per rendered frame, whether to capture. Slots are laid
    /// on a fixed grid (k / fps seconds after start) so the effective rate
    /// does not drift with frame jitter; a frame up to 15 % of an interval
    /// early still takes the slot. Missed slots are counted, not replayed.
    /// </summary>
    internal sealed class CaptureScheduler
    {
        public const double EarlyTolerance = 0.15;

        public double Fps { get; }
        public double Interval { get; }
        public int MaxFrames { get; }
        public double MaxSeconds { get; }
        public long SkippedSlots { get; private set; }

        private double _nextDue;

        public CaptureScheduler(double fps, int maxFrames, double maxSeconds)
        {
            Fps = Math.Max(RecordingOptions.MinFps, fps);
            Interval = 1.0 / Fps;
            MaxFrames = maxFrames;
            MaxSeconds = maxSeconds;
        }

        /// <summary>Seconds (since start) of the next capture slot.</summary>
        public double NextDue => _nextDue;

        public CaptureDecision Decide(double elapsedSec, int framesTaken, bool forced)
        {
            if (MaxFrames > 0 && framesTaken >= MaxFrames)
                return new CaptureDecision { Kind = CaptureDecisionKind.Stop, StopReason = RecordingStopReasons.MaxFrames };
            if (MaxSeconds > 0 && elapsedSec >= MaxSeconds)
                return new CaptureDecision { Kind = CaptureDecisionKind.Stop, StopReason = RecordingStopReasons.MaxSeconds };

            if (elapsedSec >= _nextDue - Interval * EarlyTolerance)
            {
                long missed = 0;
                if (elapsedSec > _nextDue)
                    missed = (long)Math.Floor((elapsedSec - _nextDue) / Interval);
                if (missed > 0) SkippedSlots += missed;
                _nextDue += (missed + 1) * Interval;
                return new CaptureDecision { Kind = CaptureDecisionKind.Capture, Forced = false, SkippedSlots = missed };
            }
            if (forced)
                return new CaptureDecision { Kind = CaptureDecisionKind.Capture, Forced = true };
            return new CaptureDecision { Kind = CaptureDecisionKind.Idle };
        }
    }

    // ─── Paths ───────────────────────────────────────────────────────────

    internal static class RecordingPaths
    {
        public const string DefaultRootRelative = "Temp/unity-mcp/recordings";
        public const string ManifestName = "recording.json";
        public const string ContactSheetName = "contact_sheet.png";
        public const string ConcatName = "frames.ffconcat";

        public static string DefaultRoot(string projectRoot) =>
            Path.GetFullPath(Path.Combine(projectRoot, DefaultRootRelative.Replace('/', Path.DirectorySeparatorChar)));

        /// <summary>
        /// Empty → &lt;project&gt;/Temp/unity-mcp/recordings/&lt;id&gt;/;
        /// relative → under the project root; absolute → as given. A dir that
        /// already holds another recording's manifest is refused.
        /// </summary>
        public static bool TryResolveOutputDir(string outputDir, string projectRoot, string recordingId,
            out string fullPath, out bool isDefault, out string error)
        {
            fullPath = null;
            error = null;
            isDefault = string.IsNullOrWhiteSpace(outputDir);
            try
            {
                if (isDefault)
                {
                    fullPath = Path.Combine(DefaultRoot(projectRoot), recordingId);
                    return true;
                }
                var p = outputDir.Trim();
                if (p.IndexOf('\0') >= 0) { error = "outputDir must not contain NUL characters."; return false; }
                fullPath = Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(projectRoot, p));
                if (File.Exists(fullPath)) { error = $"outputDir '{fullPath}' is a file, not a directory."; fullPath = null; return false; }
                if (File.Exists(Path.Combine(fullPath, ManifestName)))
                {
                    error = $"outputDir '{fullPath}' already holds a recording ({ManifestName}); pick a fresh directory or delete that recording first.";
                    fullPath = null;
                    return false;
                }
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                error = "invalid outputDir: " + ex.Message;
                fullPath = null;
                return false;
            }
        }

        public static string FrameFileName(int index, string extension) =>
            "frame_" + index.ToString("D6", CultureInfo.InvariantCulture) + "." + extension;

        public static string FramePattern(string extension) => "frame_%06d." + extension;

        /// <summary>True when <paramref name="fullPath"/> lies inside &lt;project&gt;/Assets (files there trigger imports).</summary>
        public static bool IsUnderAssets(string fullPath, string projectRoot)
        {
            if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(projectRoot)) return false;
            var assets = Path.GetFullPath(Path.Combine(projectRoot, "Assets")).TrimEnd('\\', '/');
            var full = Path.GetFullPath(fullPath).TrimEnd('\\', '/');
            return string.Equals(full, assets, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(assets + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(assets + "/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True when <paramref name="fullPath"/> is strictly below <paramref name="root"/>.</summary>
        public static bool IsStrictlyUnder(string fullPath, string root)
        {
            if (string.IsNullOrEmpty(fullPath) || string.IsNullOrEmpty(root)) return false;
            var r = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var f = Path.GetFullPath(fullPath).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return f.Length > r.Length && f.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>rec-yyyyMMdd-HHmmss-xxxxxx (sortable, unique per editor session).</summary>
        public static string NewId(DateTime utcNow) =>
            "rec-" + utcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);

        /// <summary>
        /// A bare file name that stays a direct child of its directory: no
        /// separators, drive letters, "..", control characters (newlines would
        /// inject ffconcat directives) or other invalid file-name characters.
        /// </summary>
        public static bool IsSafeChildName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name == "." || name == "..") return false;
            if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOf(':') >= 0) return false;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            foreach (var c in name) if (char.IsControl(c)) return false;
            return true;
        }

        /// <summary>
        /// Full path of <paramref name="name"/> inside <paramref name="dir"/>, or
        /// null when the name is unsafe or would resolve anywhere but a direct
        /// child of <paramref name="dir"/> (names from recording.json are untrusted).
        /// </summary>
        public static string ResolveInside(string dir, string name)
        {
            if (string.IsNullOrEmpty(dir) || !IsSafeChildName(name)) return null;
            try
            {
                var root = Path.GetFullPath(dir).TrimEnd('\\', '/');
                var full = Path.GetFullPath(Path.Combine(root, name));
                if (!IsStrictlyUnder(full, root)) return null;
                var parent = Path.GetDirectoryName(full)?.TrimEnd('\\', '/');
                return string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) ? full : null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return null;
            }
        }

        /// <summary>
        /// Every file `delete` may remove for <paramref name="m"/> (custom outputDir:
        /// only what the recording wrote): frames from the manifest plus
        /// <paramref name="globbedFrames"/> (our own frame_NNNNNN names found on disk),
        /// manifest, contact sheet, concat list and encodes that live in the
        /// directory. Each is confined to the recording directory; unsafe names
        /// (absolute, "..\", separators) are counted in <paramref name="rejected"/>.
        /// </summary>
        public static List<string> OwnedFiles(RecordingManifest m, IEnumerable<string> globbedFrames, out int rejected)
        {
            rejected = 0;
            var result = new List<string>();
            if (m == null || string.IsNullOrEmpty(m.Dir)) return result;
            var names = new List<string>();
            names.AddRange(m.Frames.Select(f => f.File));
            if (globbedFrames != null) names.AddRange(globbedFrames);
            names.Add(ManifestName);
            names.Add(ManifestName + ".tmp");
            names.Add(ContactSheetName);
            names.Add(ConcatName);
            foreach (var e in m.Encodes.OfType<Dictionary<string, object>>())
            {
                if (!e.TryGetValue("path", out var p) || p == null) continue;
                var s = p.ToString();
                // Encodes outside the directory belong to the user; only ours inside it go.
                bool inside;
                try { inside = IsStrictlyUnder(s, m.Dir); } catch { inside = false; }
                if (inside) names.Add(Path.GetFileName(s));
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in names)
            {
                if (string.IsNullOrEmpty(n)) continue;
                var full = ResolveInside(m.Dir, n);
                if (full == null) { rejected++; continue; }
                if (seen.Add(full)) result.Add(full);
            }
            return result;
        }

        /// <summary>True when <paramref name="fileName"/> is one of the files a recording itself owns (frames, manifest, sheet, concat list).</summary>
        public static bool IsRecordingOwnedName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            if (string.Equals(fileName, ManifestName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, ManifestName + ".tmp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, ContactSheetName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, ConcatName, StringComparison.OrdinalIgnoreCase))
                return true;
            return fileName.StartsWith("frame_", StringComparison.OrdinalIgnoreCase)
                && (fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));
        }
    }

    // ─── Manifest ────────────────────────────────────────────────────────

    internal sealed class RecordedFrame
    {
        public int Index;
        public string File;
        /// <summary>Seconds since the recording started (real time).</summary>
        public double T;
        public long GameFrame;
        public double UnscaledTime;
        public double Realtime;
    }

    internal sealed class RecordingMark
    {
        public string Label;
        /// <summary>Frame index the mark is attached to; -1 while pending (captured on the next rendered frame).</summary>
        public int FrameIndex = -1;
        public double T;
        public long GameFrame;
    }

    /// <summary>Everything `status`/`stop`/`encode`/`delete` need, live or reloaded from recording.json.</summary>
    internal sealed class RecordingManifest
    {
        public string Id;
        public string Dir;
        public bool DefaultDir;
        public string State = RecordingStates.Recording;
        public string StopReason;
        public string Source;
        public string Camera;
        public string FrameFormat = "png";
        public int Width;
        public int Height;
        public double Fps;
        public int MaxFrames;
        public double MaxSeconds;
        public string StartedAt;
        public double DurationSec;
        public string CaptureHook;
        public string ScreenStrategy;
        public string Readback;
        public string LastError;
        public List<RecordedFrame> Frames = new List<RecordedFrame>();
        public List<RecordingMark> Marks = new List<RecordingMark>();
        public Dictionary<string, object> Stats = new Dictionary<string, object>();
        public Dictionary<string, object> ContactSheet;
        public SheetOptions Sheet = new SheetOptions();
        public List<object> Encodes = new List<object>();

        /// <summary>(frames - 1) / (t_last - t_first); 0 with fewer than two frames.</summary>
        public double EffectiveFps
        {
            get
            {
                if (Frames.Count < 2) return 0;
                var span = Frames[Frames.Count - 1].T - Frames[0].T;
                return span > 1e-6 ? (Frames.Count - 1) / span : 0;
            }
        }

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>
            {
                { "recordingId", Id },
                { "dir", Dir },
                { "defaultDir", DefaultDir },
                { "state", State },
                { "source", Source },
                { "camera", Camera },
                { "frameFormat", FrameFormat },
                { "width", (long)Width },
                { "height", (long)Height },
                { "fps", Fps },
                { "maxFrames", (long)MaxFrames },
                { "maxSeconds", MaxSeconds },
                { "startedAt", StartedAt },
                { "durationSec", DurationSec },
                { "effectiveFps", Math.Round(EffectiveFps, 3) },
                { "frames", Frames.Select(f => (object)new Dictionary<string, object>
                    {
                        { "index", (long)f.Index }, { "file", f.File }, { "t", Math.Round(f.T, 4) },
                        { "frame", f.GameFrame }, { "unscaledTime", Math.Round(f.UnscaledTime, 4) }, { "realtime", Math.Round(f.Realtime, 4) }
                    }).ToList() },
                { "marks", Marks.Select(m => (object)MarkToDict(m)).ToList() },
                { "stats", Stats ?? new Dictionary<string, object>() },
                { "sheet", new Dictionary<string, object> { { "columns", (long)Sheet.Columns }, { "maxTiles", (long)Sheet.MaxTiles }, { "tileWidth", (long)Sheet.TileWidth } } },
                { "encodes", Encodes ?? new List<object>() }
            };
            if (!string.IsNullOrEmpty(StopReason)) d["stopReason"] = StopReason;
            if (!string.IsNullOrEmpty(CaptureHook)) d["captureHook"] = CaptureHook;
            if (!string.IsNullOrEmpty(ScreenStrategy)) d["screenStrategy"] = ScreenStrategy;
            if (!string.IsNullOrEmpty(Readback)) d["readback"] = Readback;
            if (!string.IsNullOrEmpty(LastError)) d["lastError"] = LastError;
            if (ContactSheet != null) d["contactSheet"] = ContactSheet;
            return d;
        }

        public static Dictionary<string, object> MarkToDict(RecordingMark m)
        {
            var d = new Dictionary<string, object> { { "label", m.Label }, { "t", Math.Round(m.T, 4) }, { "frame", m.GameFrame } };
            d["frameIndex"] = m.FrameIndex >= 0 ? (object)(long)m.FrameIndex : null;
            return d;
        }

        public static RecordingManifest FromDict(Dictionary<string, object> d)
        {
            if (d == null) return null;
            var m = new RecordingManifest
            {
                Id = S(d, "recordingId"),
                Dir = S(d, "dir"),
                DefaultDir = d.TryGetValue("defaultDir", out var dd) && dd is bool db && db,
                State = S(d, "state") ?? RecordingStates.Completed,
                StopReason = S(d, "stopReason"),
                Source = S(d, "source"),
                Camera = S(d, "camera"),
                // Only our two formats: the value feeds a glob and the ffmpeg image2 pattern.
                FrameFormat = string.Equals(S(d, "frameFormat"), "jpg", StringComparison.OrdinalIgnoreCase) ? "jpg" : "png",
                Width = (int)N(d, "width"),
                Height = (int)N(d, "height"),
                Fps = N(d, "fps"),
                MaxFrames = (int)N(d, "maxFrames"),
                MaxSeconds = N(d, "maxSeconds"),
                StartedAt = S(d, "startedAt"),
                DurationSec = N(d, "durationSec"),
                CaptureHook = S(d, "captureHook"),
                ScreenStrategy = S(d, "screenStrategy"),
                Readback = S(d, "readback"),
                LastError = S(d, "lastError"),
                Stats = d.TryGetValue("stats", out var st) && st is Dictionary<string, object> sd ? sd : new Dictionary<string, object>(),
                ContactSheet = d.TryGetValue("contactSheet", out var cs) ? cs as Dictionary<string, object> : null,
                Encodes = d.TryGetValue("encodes", out var en) && en is List<object> el ? el : new List<object>(),
            };
            if (d.TryGetValue("sheet", out var sh) && sh is Dictionary<string, object> shd)
                m.Sheet = new SheetOptions { Columns = (int)N(shd, "columns"), MaxTiles = Math.Max(1, (int)N(shd, "maxTiles", RecordingOptions.DefaultMaxTiles)), TileWidth = Math.Max(64, (int)N(shd, "tileWidth", RecordingOptions.DefaultTileWidth)) };
            if (d.TryGetValue("frames", out var fr) && fr is List<object> fl)
                foreach (var o in fl.OfType<Dictionary<string, object>>())
                    m.Frames.Add(new RecordedFrame { Index = (int)N(o, "index"), File = S(o, "file"), T = N(o, "t"), GameFrame = (long)N(o, "frame"), UnscaledTime = N(o, "unscaledTime"), Realtime = N(o, "realtime") });
            if (d.TryGetValue("marks", out var mk) && mk is List<object> ml)
                foreach (var o in ml.OfType<Dictionary<string, object>>())
                    m.Marks.Add(new RecordingMark { Label = S(o, "label"), FrameIndex = o.TryGetValue("frameIndex", out var fi) && fi != null ? (int)N(o, "frameIndex") : -1, T = N(o, "t"), GameFrame = (long)N(o, "frame") });
            return m;
        }

        private static string S(Dictionary<string, object> d, string k) => d.TryGetValue(k, out var v) && v != null ? v.ToString() : null;

        private static double N(Dictionary<string, object> d, string k, double fallback = 0)
        {
            if (!d.TryGetValue(k, out var v) || v == null) return fallback;
            switch (v)
            {
                case double x: return x;
                case long l: return l;
                case int i: return i;
                case float f: return f;
                default: return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : fallback;
            }
        }
    }

    // ─── Contact sheet: sampling + layout ────────────────────────────────

    internal struct SheetLayout
    {
        public int Columns;
        public int Rows;
        public int TileW;
        public int TileH;
        public int LabelH;
        public int LineH;
        public int Gap;
        public int HeaderH;
        public int TextScale;
        public int Width;
        public int Height;

        /// <summary>Top-left corner (top-down pixel space) of tile <paramref name="i"/>'s image area.</summary>
        public (int x, int y) TileOrigin(int i)
        {
            var col = i % Math.Max(1, Columns);
            var row = i / Math.Max(1, Columns);
            return (Gap + col * (TileW + Gap), HeaderH + Gap + row * (TileH + LabelH + Gap));
        }
    }

    internal static class ContactSheetPlanner
    {
        public const int MaxSheetDimension = 4096;
        public const int MinTileWidth = 32;

        /// <summary>
        /// Pick up to <paramref name="maxTiles"/> positions (0..frameCount-1)
        /// for the sheet: every marked position is kept (evenly thinned when
        /// marks alone exceed the budget), the rest are spread evenly across
        /// the recording including the first and last frame. Sorted, distinct.
        /// </summary>
        public static List<int> SampleFrames(int frameCount, IEnumerable<int> marked, int maxTiles)
        {
            var result = new List<int>();
            if (frameCount <= 0) return result;
            maxTiles = Math.Max(1, maxTiles);
            if (frameCount <= maxTiles)
            {
                for (var i = 0; i < frameCount; i++) result.Add(i);
                return result;
            }

            var marks = (marked ?? Enumerable.Empty<int>()).Where(m => m >= 0 && m < frameCount).Distinct().OrderBy(m => m).ToList();
            if (marks.Count >= maxTiles) return EvenlyPick(marks, maxTiles);

            var chosen = new HashSet<int>(marks);
            var slots = maxTiles - marks.Count;
            foreach (var candidate in EvenIndices(frameCount, slots))
            {
                var pick = NearestUnused(candidate, frameCount, chosen);
                if (pick >= 0) chosen.Add(pick);
            }
            result.AddRange(chosen);
            result.Sort();
            return result;
        }

        /// <summary>k evenly spaced positions in 0..n-1 (first and last included when k ≥ 2).</summary>
        public static List<int> EvenIndices(int n, int k)
        {
            var list = new List<int>();
            if (n <= 0 || k <= 0) return list;
            if (k >= n) { for (var i = 0; i < n; i++) list.Add(i); return list; }
            if (k == 1) { list.Add((n - 1) / 2); return list; }
            for (var i = 0; i < k; i++)
                list.Add((int)Math.Round(i * (n - 1) / (double)(k - 1), MidpointRounding.AwayFromZero));
            return list;
        }

        private static List<int> EvenlyPick(List<int> sorted, int k)
        {
            var picked = new List<int>();
            foreach (var i in EvenIndices(sorted.Count, k)) picked.Add(sorted[i]);
            return picked.Distinct().ToList();
        }

        private static int NearestUnused(int candidate, int n, HashSet<int> used)
        {
            if (!used.Contains(candidate)) return candidate;
            for (var d = 1; d < n; d++)
            {
                if (candidate + d < n && !used.Contains(candidate + d)) return candidate + d;
                if (candidate - d >= 0 && !used.Contains(candidate - d)) return candidate - d;
            }
            return -1;
        }

        /// <summary>
        /// Columns giving a landscape-ish sheet (≈1.6:1) for n cells of
        /// cellW x cellH; of the neighbouring counts the one leaving the fewest
        /// empty cells in the last row wins (16 tiles → 4x4, not 5+5+5+1).
        /// </summary>
        public static int AutoColumns(int n, int cellW, int cellH)
        {
            if (n <= 1) return 1;
            var max = Math.Min(n, RecordingOptions.MaxColumns);
            var ideal = (int)Math.Ceiling(Math.Sqrt(n * (double)Math.Max(1, cellH) * 1.6 / Math.Max(1, cellW)));
            ideal = Math.Max(1, Math.Min(max, ideal));
            var best = ideal;
            var bestEmpty = int.MaxValue;
            foreach (var c in new[] { ideal, ideal - 1, ideal + 1 })
            {
                if (c < 1 || c > max) continue;
                var empty = (c - n % c) % c;
                if (empty < bestEmpty) { best = c; bestEmpty = empty; }
            }
            return best;
        }

        /// <summary>
        /// Grid geometry for <paramref name="tileCount"/> tiles of a frame
        /// sized frameW x frameH. Tiles shrink (never below 32 px) until the
        /// whole sheet fits 4096 px per axis.
        /// </summary>
        public static SheetLayout Layout(int tileCount, int frameW, int frameH, int requestedColumns, int requestedTileWidth, int maxSheetDimension = MaxSheetDimension)
        {
            frameW = Math.Max(1, frameW);
            frameH = Math.Max(1, frameH);
            tileCount = Math.Max(0, tileCount);
            var tileW = Math.Max(MinTileWidth, requestedTileWidth <= 0 ? RecordingOptions.DefaultTileWidth : requestedTileWidth);

            SheetLayout l;
            while (true)
            {
                l = Compute(tileCount, frameW, frameH, requestedColumns, tileW);
                if ((l.Width <= maxSheetDimension && l.Height <= maxSheetDimension) || tileW <= MinTileWidth) break;
                var scale = Math.Min(maxSheetDimension / (double)l.Width, maxSheetDimension / (double)l.Height);
                var next = (int)Math.Floor(tileW * Math.Min(0.95, scale));
                tileW = Math.Max(MinTileWidth, Math.Min(tileW - 1, next));
            }
            return l;
        }

        private static SheetLayout Compute(int tileCount, int frameW, int frameH, int requestedColumns, int tileW)
        {
            var l = new SheetLayout
            {
                TileW = tileW,
                TileH = Math.Max(1, (int)Math.Round(tileW * (double)frameH / frameW)),
                TextScale = tileW >= 240 ? 2 : 1,
                Gap = 6,
            };
            l.LineH = (BitmapFont.GlyphH + 2) * l.TextScale;
            l.LabelH = 2 * l.LineH + 2 * l.TextScale;
            l.HeaderH = l.LineH + 8;
            var cols = requestedColumns > 0 ? requestedColumns : AutoColumns(tileCount, l.TileW, l.TileH + l.LabelH);
            l.Columns = Math.Max(1, Math.Min(cols, Math.Max(1, tileCount)));
            l.Rows = tileCount == 0 ? 0 : (tileCount + l.Columns - 1) / l.Columns;
            l.Width = l.Gap + l.Columns * (l.TileW + l.Gap);
            l.Height = l.HeaderH + l.Gap + l.Rows * (l.TileH + l.LabelH + l.Gap);
            return l;
        }
    }

    // ─── Pixel canvas (top-down Color32 buffer) ──────────────────────────

    internal sealed class PixelCanvas
    {
        public readonly int Width;
        public readonly int Height;
        /// <summary>Row 0 = TOP of the image.</summary>
        public readonly Color32[] Pixels;

        public PixelCanvas(int width, int height, Color32 fill)
        {
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            Pixels = new Color32[Width * Height];
            for (var i = 0; i < Pixels.Length; i++) Pixels[i] = fill;
        }

        public void Set(int x, int y, Color32 c)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
            Pixels[y * Width + x] = c;
        }

        public void FillRect(int x, int y, int w, int h, Color32 c)
        {
            var x0 = Math.Max(0, x); var y0 = Math.Max(0, y);
            var x1 = Math.Min(Width, x + w); var y1 = Math.Min(Height, y + h);
            for (var yy = y0; yy < y1; yy++)
            {
                var row = yy * Width;
                for (var xx = x0; xx < x1; xx++) Pixels[row + xx] = c;
            }
        }

        public void Border(int x, int y, int w, int h, int thickness, Color32 c)
        {
            FillRect(x, y, w, thickness, c);
            FillRect(x, y + h - thickness, w, thickness, c);
            FillRect(x, y, thickness, h, c);
            FillRect(x + w - thickness, y, thickness, h, c);
        }

        /// <summary>
        /// Box-filter <paramref name="src"/> (Unity texture order: row 0 =
        /// BOTTOM) into the dstW x dstH rectangle at (dstX, dstY) (top-down).
        /// </summary>
        public void DrawScaled(Color32[] src, int srcW, int srcH, int dstX, int dstY, int dstW, int dstH)
        {
            if (src == null || srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;
            for (var dy = 0; dy < dstH; dy++)
            {
                var py = dstY + dy;
                if ((uint)py >= (uint)Height) continue;
                var sy0 = (int)((long)dy * srcH / dstH);
                var sy1 = Math.Max(sy0 + 1, (int)((long)(dy + 1) * srcH / dstH));
                for (var dx = 0; dx < dstW; dx++)
                {
                    var px = dstX + dx;
                    if ((uint)px >= (uint)Width) continue;
                    var sx0 = (int)((long)dx * srcW / dstW);
                    var sx1 = Math.Max(sx0 + 1, (int)((long)(dx + 1) * srcW / dstW));
                    int r = 0, g = 0, b = 0, n = 0;
                    for (var sy = sy0; sy < sy1 && sy < srcH; sy++)
                    {
                        var row = (srcH - 1 - sy) * srcW; // top-down sy → bottom-up storage
                        for (var sx = sx0; sx < sx1 && sx < srcW; sx++)
                        {
                            var c = src[row + sx];
                            r += c.r; g += c.g; b += c.b; n++;
                        }
                    }
                    if (n == 0) continue;
                    Pixels[py * Width + px] = new Color32((byte)(r / n), (byte)(g / n), (byte)(b / n), 255);
                }
            }
        }

        /// <summary>Copy in Unity texture order (row 0 = bottom) for encoding.</summary>
        public Color32[] ToBottomUp()
        {
            var o = new Color32[Pixels.Length];
            for (var y = 0; y < Height; y++)
                Array.Copy(Pixels, y * Width, o, (Height - 1 - y) * Width, Width);
            return o;
        }

        /// <summary>Box-downscale the whole canvas (top-down) to w x h.</summary>
        public PixelCanvas Downscaled(int w, int h)
        {
            var o = new PixelCanvas(w, h, new Color32(0, 0, 0, 255));
            o.DrawScaled(ToBottomUp(), Width, Height, 0, 0, o.Width, o.Height);
            return o;
        }
    }

    // ─── 5x7 bitmap font ─────────────────────────────────────────────────

    /// <summary>
    /// Dependency-free 5x7 font for printable ASCII (lowercase renders as
    /// uppercase; anything else as '?'). Drawn into a PixelCanvas at an
    /// integer scale with a 1-scale-pixel dark shadow for contrast.
    /// </summary>
    internal static class BitmapFont
    {
        public const int GlyphW = 5;
        public const int GlyphH = 7;
        public const int Advance = 6;

        private static readonly Dictionary<char, byte[]> s_Glyphs = new Dictionary<char, byte[]>();

        static BitmapFont()
        {
            G(' ', ".....", ".....", ".....", ".....", ".....", ".....", ".....");
            G('!', "..#..", "..#..", "..#..", "..#..", "..#..", ".....", "..#..");
            G('"', ".#.#.", ".#.#.", ".....", ".....", ".....", ".....", ".....");
            G('#', ".#.#.", ".#.#.", "#####", ".#.#.", "#####", ".#.#.", ".#.#.");
            G('$', "..#..", ".####", "#.#..", ".###.", "..#.#", "####.", "..#..");
            G('%', "##...", "##..#", "...#.", "..#..", ".#...", "#..##", "...##");
            G('&', ".##..", "#..#.", "#.#..", ".#...", "#.#.#", "#..#.", ".##.#");
            G('\'', "..#..", "..#..", ".....", ".....", ".....", ".....", ".....");
            G('(', "...#.", "..#..", ".#...", ".#...", ".#...", "..#..", "...#.");
            G(')', ".#...", "..#..", "...#.", "...#.", "...#.", "..#..", ".#...");
            G('*', ".....", "..#..", "#.#.#", ".###.", "#.#.#", "..#..", ".....");
            G('+', ".....", "..#..", "..#..", "#####", "..#..", "..#..", ".....");
            G(',', ".....", ".....", ".....", ".....", ".##..", "..#..", ".#...");
            G('-', ".....", ".....", ".....", "#####", ".....", ".....", ".....");
            G('.', ".....", ".....", ".....", ".....", ".....", ".##..", ".##..");
            G('/', ".....", "....#", "...#.", "..#..", ".#...", "#....", ".....");
            G('0', ".###.", "#...#", "#..##", "#.#.#", "##..#", "#...#", ".###.");
            G('1', "..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###.");
            G('2', ".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####");
            G('3', "#####", "...#.", "..#..", "...#.", "....#", "#...#", ".###.");
            G('4', "...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#.");
            G('5', "#####", "#....", "####.", "....#", "....#", "#...#", ".###.");
            G('6', "..##.", ".#...", "#....", "####.", "#...#", "#...#", ".###.");
            G('7', "#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#...");
            G('8', ".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###.");
            G('9', ".###.", "#...#", "#...#", ".####", "....#", "...#.", ".##..");
            G(':', ".....", ".##..", ".##..", ".....", ".##..", ".##..", ".....");
            G(';', ".....", ".##..", ".##..", ".....", ".##..", "..#..", ".#...");
            G('<', "...#.", "..#..", ".#...", "#....", ".#...", "..#..", "...#.");
            G('=', ".....", ".....", "#####", ".....", "#####", ".....", ".....");
            G('>', ".#...", "..#..", "...#.", "....#", "...#.", "..#..", ".#...");
            G('?', ".###.", "#...#", "....#", "...#.", "..#..", ".....", "..#..");
            G('@', ".###.", "#...#", "....#", ".##.#", "#.#.#", "#.#.#", ".###.");
            G('A', ".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#");
            G('B', "####.", "#...#", "#...#", "####.", "#...#", "#...#", "####.");
            G('C', ".###.", "#...#", "#....", "#....", "#....", "#...#", ".###.");
            G('D', "###..", "#..#.", "#...#", "#...#", "#...#", "#..#.", "###..");
            G('E', "#####", "#....", "#....", "####.", "#....", "#....", "#####");
            G('F', "#####", "#....", "#....", "####.", "#....", "#....", "#....");
            G('G', ".###.", "#...#", "#....", "#.###", "#...#", "#...#", ".####");
            G('H', "#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#");
            G('I', ".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###.");
            G('J', "..###", "...#.", "...#.", "...#.", "...#.", "#..#.", ".##..");
            G('K', "#...#", "#..#.", "#.#..", "##...", "#.#..", "#..#.", "#...#");
            G('L', "#....", "#....", "#....", "#....", "#....", "#....", "#####");
            G('M', "#...#", "##.##", "#.#.#", "#.#.#", "#...#", "#...#", "#...#");
            G('N', "#...#", "#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#");
            G('O', ".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###.");
            G('P', "####.", "#...#", "#...#", "####.", "#....", "#....", "#....");
            G('Q', ".###.", "#...#", "#...#", "#...#", "#.#.#", "#..#.", ".##.#");
            G('R', "####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#");
            G('S', ".####", "#....", "#....", ".###.", "....#", "....#", "####.");
            G('T', "#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#..");
            G('U', "#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###.");
            G('V', "#...#", "#...#", "#...#", "#...#", "#...#", ".#.#.", "..#..");
            G('W', "#...#", "#...#", "#...#", "#.#.#", "#.#.#", "#.#.#", ".#.#.");
            G('X', "#...#", "#...#", ".#.#.", "..#..", ".#.#.", "#...#", "#...#");
            G('Y', "#...#", "#...#", ".#.#.", "..#..", "..#..", "..#..", "..#..");
            G('Z', "#####", "....#", "...#.", "..#..", ".#...", "#....", "#####");
            G('[', ".###.", ".#...", ".#...", ".#...", ".#...", ".#...", ".###.");
            G('\\', ".....", "#....", ".#...", "..#..", "...#.", "....#", ".....");
            G(']', ".###.", "...#.", "...#.", "...#.", "...#.", "...#.", ".###.");
            G('^', "..#..", ".#.#.", "#...#", ".....", ".....", ".....", ".....");
            G('_', ".....", ".....", ".....", ".....", ".....", ".....", "#####");
            G('`', ".#...", "..#..", ".....", ".....", ".....", ".....", ".....");
            G('{', "...#.", "..#..", "..#..", ".#...", "..#..", "..#..", "...#.");
            G('|', "..#..", "..#..", "..#..", "..#..", "..#..", "..#..", "..#..");
            G('}', ".#...", "..#..", "..#..", "...#.", "..#..", "..#..", ".#...");
            G('~', ".....", ".....", ".#...", "#.#.#", "...#.", ".....", ".....");
        }

        private static void G(char c, params string[] rows)
        {
            var bits = new byte[GlyphH];
            for (var y = 0; y < GlyphH; y++)
            {
                byte b = 0;
                for (var x = 0; x < GlyphW; x++)
                    if (rows[y][x] == '#') b |= (byte)(1 << (GlyphW - 1 - x));
                bits[y] = b;
            }
            s_Glyphs[c] = bits;
        }

        /// <summary>Row bitmasks (bit 4 = leftmost column) for <paramref name="c"/>.</summary>
        public static byte[] Glyph(char c)
        {
            if (c >= 'a' && c <= 'z') c = (char)(c - 32);
            return s_Glyphs.TryGetValue(c, out var g) ? g : s_Glyphs['?'];
        }

        public static bool HasGlyph(char c) => s_Glyphs.ContainsKey(c >= 'a' && c <= 'z' ? (char)(c - 32) : c);

        public static int Measure(string text, int scale) =>
            string.IsNullOrEmpty(text) ? 0 : (text.Length * Advance - 1) * Math.Max(1, scale);

        /// <summary>Truncate <paramref name="text"/> with ".." so it fits <paramref name="maxWidthPx"/>.</summary>
        public static string Fit(string text, int maxWidthPx, int scale)
        {
            if (string.IsNullOrEmpty(text)) return "";
            scale = Math.Max(1, scale);
            if (Measure(text, scale) <= maxWidthPx) return text;
            var maxChars = Math.Max(0, (maxWidthPx / scale + 1) / Advance);
            if (maxChars <= 2) return text.Substring(0, Math.Min(text.Length, maxChars));
            return text.Substring(0, maxChars - 2) + "..";
        }

        /// <summary>Draw text with its top-left at (x, y); returns the number of foreground pixels set.</summary>
        public static int Draw(PixelCanvas canvas, int x, int y, string text, Color32 color, int scale, Color32? shadow = null)
        {
            if (canvas == null || string.IsNullOrEmpty(text)) return 0;
            scale = Math.Max(1, scale);
            var set = 0;
            if (shadow.HasValue) DrawPass(canvas, x + scale, y + scale, text, shadow.Value, scale);
            set += DrawPass(canvas, x, y, text, color, scale);
            return set;
        }

        private static int DrawPass(PixelCanvas canvas, int x, int y, string text, Color32 color, int scale)
        {
            var set = 0;
            var cx = x;
            foreach (var ch in text)
            {
                var g = Glyph(ch);
                for (var gy = 0; gy < GlyphH; gy++)
                {
                    var bits = g[gy];
                    if (bits == 0) continue;
                    for (var gx = 0; gx < GlyphW; gx++)
                    {
                        if ((bits & (1 << (GlyphW - 1 - gx))) == 0) continue;
                        for (var sy = 0; sy < scale; sy++)
                            for (var sx = 0; sx < scale; sx++)
                            {
                                var px = cx + gx * scale + sx;
                                var py = y + gy * scale + sy;
                                if ((uint)px >= (uint)canvas.Width || (uint)py >= (uint)canvas.Height) continue;
                                canvas.Pixels[py * canvas.Width + px] = color;
                                set++;
                            }
                    }
                }
                cx += Advance * scale;
            }
            return set;
        }
    }

    // ─── Contact sheet composition (pure; frames supplied by a loader) ───

    internal static class ContactSheetComposer
    {
        public static readonly Color32 Background = new Color32(22, 22, 26, 255);
        public static readonly Color32 LabelBg = new Color32(36, 36, 42, 255);
        public static readonly Color32 MarkBg = new Color32(70, 48, 10, 255);
        public static readonly Color32 Text = new Color32(235, 235, 235, 255);
        public static readonly Color32 MarkText = new Color32(255, 200, 60, 255);
        public static readonly Color32 MarkBorder = new Color32(255, 150, 20, 255);
        public static readonly Color32 Shadow = new Color32(0, 0, 0, 255);
        public static readonly Color32 Missing = new Color32(90, 20, 20, 255);

        /// <summary>
        /// Compose the sheet. <paramref name="loadFrame"/> returns a frame's
        /// pixels in Unity texture order (row 0 = bottom) plus its size, or
        /// null when unreadable (the tile is drawn as a red placeholder).
        /// </summary>
        public static PixelCanvas Compose(
            RecordingManifest m, SheetOptions opts,
            Func<RecordedFrame, (Color32[] pixels, int w, int h)?> loadFrame,
            out SheetLayout layout, out List<int> sampledIndices)
        {
            opts = opts ?? new SheetOptions();
            var frames = m.Frames;
            var posByIndex = new Dictionary<int, int>();
            for (var i = 0; i < frames.Count; i++) posByIndex[frames[i].Index] = i;
            var markedPositions = m.Marks.Where(k => k.FrameIndex >= 0 && posByIndex.ContainsKey(k.FrameIndex)).Select(k => posByIndex[k.FrameIndex]);
            var positions = ContactSheetPlanner.SampleFrames(frames.Count, markedPositions, opts.MaxTiles);

            var fw = m.Width > 0 ? m.Width : 16;
            var fh = m.Height > 0 ? m.Height : 9;
            layout = ContactSheetPlanner.Layout(positions.Count, fw, fh, opts.Columns, opts.TileWidth);
            var canvas = new PixelCanvas(layout.Width, layout.Height, Background);
            var s = layout.TextScale;

            var header = $"{m.Id}  {frames.Count} FRAMES  {m.EffectiveFps.ToString("0.0", CultureInfo.InvariantCulture)} FPS  {m.DurationSec.ToString("0.00", CultureInfo.InvariantCulture)}S  {(m.Source ?? "").ToUpperInvariant()} {m.Width}X{m.Height}";
            if (positions.Count < frames.Count) header += $"  ({positions.Count} SHOWN)";
            BitmapFont.Draw(canvas, layout.Gap, (layout.HeaderH - BitmapFont.GlyphH * s) / 2, BitmapFont.Fit(header, layout.Width - 2 * layout.Gap, s), Text, s, Shadow);

            sampledIndices = new List<int>();
            for (var tile = 0; tile < positions.Count; tile++)
            {
                var f = frames[positions[tile]];
                sampledIndices.Add(f.Index);
                var (x, y) = layout.TileOrigin(tile);
                var marks = m.Marks.Where(k => k.FrameIndex == f.Index).Select(k => k.Label ?? "").ToList();
                var marked = marks.Count > 0;

                (Color32[] pixels, int w, int h)? img = null;
                try { img = loadFrame?.Invoke(f); } catch { img = null; }
                if (img.HasValue && img.Value.pixels != null)
                    canvas.DrawScaled(img.Value.pixels, img.Value.w, img.Value.h, x, y, layout.TileW, layout.TileH);
                else
                {
                    canvas.FillRect(x, y, layout.TileW, layout.TileH, Missing);
                    BitmapFont.Draw(canvas, x + 4 * s, y + 4 * s, "MISSING", Text, s);
                }

                canvas.FillRect(x, y + layout.TileH, layout.TileW, layout.LabelH, marked ? MarkBg : LabelBg);
                var line1 = $"#{f.Index} {f.T.ToString("0.00", CultureInfo.InvariantCulture)}S F{f.GameFrame}";
                BitmapFont.Draw(canvas, x + 2 * s, y + layout.TileH + s + s, BitmapFont.Fit(line1, layout.TileW - 4 * s, s), Text, s);
                if (marked)
                {
                    var line2 = "> " + string.Join(" / ", marks);
                    BitmapFont.Draw(canvas, x + 2 * s, y + layout.TileH + s + s + layout.LineH, BitmapFont.Fit(line2, layout.TileW - 4 * s, s), MarkText, s);
                    var t = Math.Max(2, s + 1);
                    canvas.Border(x - t, y - t, layout.TileW + 2 * t, layout.TileH + layout.LabelH + 2 * t, t, MarkBorder);
                }
            }
            return canvas;
        }
    }

    // ─── ffmpeg ──────────────────────────────────────────────────────────

    /// <summary>What an ffmpeg binary was built with (from its listing commands).</summary>
    internal sealed class FfmpegCaps
    {
        public HashSet<string> Encoders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Muxers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Demuxers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Filters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Where ffmpeg was found, or what was checked when it was not (FfmpegCommand.Resolve).</summary>
    internal sealed class FfmpegResolution
    {
        /// <summary>The executable; null when not found.</summary>
        public string Path;
        /// <summary>"ffmpegPath" | "start" (the path given to record start) | "UNITY_MCP_FFMPEG" | "PATH" | "userPATH"; "" when not found.</summary>
        public string Source = "";
        public readonly List<string> Checked = new List<string>();
        /// <summary>An explicit path that does not exist (the lookup went on to the other sources).</summary>
        public string ExplicitMissing;
        public bool Found => Path != null;

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object> { { "found", Found } };
            if (Found) { d["path"] = Path; d["source"] = Source; }
            d["checked"] = Checked.Cast<object>().ToList();
            if (ExplicitMissing != null) d["explicitPathMissing"] = ExplicitMissing;
            return d;
        }
    }

    /// <summary>Pure: which video formats an ffmpeg build can encode a recording to (record encoders).</summary>
    internal static class EncoderReport
    {
        /// <summary>
        /// Per format: usable, encoders (best first), inputMode and timing, or why
        /// not. Null <paramref name="caps"/> = the probe failed: every format is
        /// then only ASSUMED usable and says so (assumed:true).
        /// </summary>
        public static Dictionary<string, object> Build(FfmpegCaps caps)
        {
            var formats = new Dictionary<string, object>();
            foreach (var format in FfmpegCommand.Formats)
            {
                var plans = FfmpegCommand.Plan(format, caps, "frames.ffconcat", "frame_%06d.png", "out", 10, 0, out var unsupported);
                var d = new Dictionary<string, object> { { "usable", plans.Count > 0 } };
                if (plans.Count > 0)
                {
                    d["encoders"] = plans.Select(p => (object)p.Encoder).ToList();
                    d["inputMode"] = plans[0].InputMode;
                    d["timing"] = plans[0].InputMode == "concat" ? "recorded" : "constant-fps";
                }
                else d["unsupported"] = unsupported;
                if (caps == null) d["assumed"] = true;
                formats[format] = d;
            }
            return formats;
        }

        /// <summary>Every format unusable because no ffmpeg was found.</summary>
        public static Dictionary<string, object> NoFfmpeg() =>
            FfmpegCommand.Formats.ToDictionary(f => f, f => (object)new Dictionary<string, object> { { "usable", false }, { "unsupported", "ffmpeg was not found" } });
    }

    internal static class FfmpegCommand
    {
        public static readonly string[] Formats = { "mp4", "webm", "gif" };

        /// <summary>
        /// ffconcat list with per-frame durations taken from the recorded
        /// timestamps, so the video plays back in real time even when frames
        /// were skipped. The last file is listed twice (concat demuxer quirk:
        /// the final duration is otherwise ignored).
        /// </summary>
        public static string BuildConcatList(IList<RecordedFrame> frames, double fps) => BuildConcatList(frames, fps, out _);

        /// <summary>
        /// As above; entries whose file name is not a bare name inside the
        /// recording directory ("..\x", absolute paths, separators, control
        /// characters — recording.json is untrusted on reload) are left out and
        /// counted in <paramref name="skipped"/>.
        /// </summary>
        public static string BuildConcatList(IList<RecordedFrame> frames, double fps, out int skipped)
        {
            skipped = 0;
            var sb = new StringBuilder("ffconcat version 1.0\n");
            if (frames == null || frames.Count == 0) return sb.ToString();
            var safe = new List<RecordedFrame>(frames.Count);
            foreach (var f in frames)
            {
                if (f != null && RecordingPaths.IsSafeChildName(f.File)) safe.Add(f);
                else skipped++;
            }
            if (safe.Count == 0) return sb.ToString();
            var nominal = 1.0 / Math.Max(RecordingOptions.MinFps, fps);
            for (var i = 0; i < safe.Count; i++)
            {
                var dur = i + 1 < safe.Count ? safe[i + 1].T - safe[i].T : nominal;
                if (dur <= 0) dur = 0.001;
                sb.Append("file '").Append(Escape(safe[i].File)).Append("'\n");
                sb.Append("duration ").Append(dur.ToString("0.######", CultureInfo.InvariantCulture)).Append('\n');
            }
            sb.Append("file '").Append(Escape(safe[safe.Count - 1].File)).Append("'\n");
            return sb.ToString();
        }

        /// <summary>The ffmpeg muxer for an encode format — passed as -f so the output file name/extension never decides it.</summary>
        public static string MuxerFor(string format)
        {
            switch ((format ?? "").ToLowerInvariant())
            {
                case "mp4": return "mp4";
                case "webm": return "webm";
                case "gif": return "gif";
                default: throw new ArgumentException("unknown format " + format);
            }
        }

        private static string Escape(string file) => (file ?? "").Replace("'", "'\\''");

        /// <summary>The ffmpeg argument string for <paramref name="format"/> (mp4|webm|gif), assuming a full ffmpeg build.</summary>
        public static string BuildArguments(string format, string concatPath, string outputPath, double fps, int maxWidth)
        {
            var plan = Plan(format, null, concatPath, null, outputPath, fps, maxWidth, out _);
            return plan[0].Arguments;
        }

        /// <summary>One way to encode: the encoder it relies on and the full argument string.</summary>
        internal sealed class EncodeCandidate
        {
            public string Encoder;
            public string InputMode; // "concat" (exact per-frame timing) | "image2" (constant frame rate)
            public string Arguments;
        }

        // Preferred encoders per format, best first. Hardware H.264 encoders only
        // initialise on matching GPUs, so callers try the list in order.
        private static readonly (string encoder, string args)[] Mp4Encoders =
        {
            ("libx264", "-c:v libx264 -preset veryfast -crf 23"),
            ("libopenh264", "-c:v libopenh264 -b:v 6M"),
            ("h264_nvenc", "-c:v h264_nvenc -b:v 6M"),
            ("h264_qsv", "-c:v h264_qsv -b:v 6M"),
            ("h264_amf", "-c:v h264_amf -b:v 6M"),
            ("h264_mf", "-c:v h264_mf -b:v 6M"),
            ("h264_videotoolbox", "-c:v h264_videotoolbox -b:v 6M"),
            ("mpeg4", "-c:v mpeg4 -q:v 3"),
        };
        private static readonly (string encoder, string args)[] WebmEncoders =
        {
            ("libvpx-vp9", "-c:v libvpx-vp9 -b:v 0 -crf 34 -row-mt 1"),
            ("libvpx", "-c:v libvpx -b:v 4M"),
            ("libaom-av1", "-c:v libaom-av1 -b:v 0 -crf 34 -cpu-used 8"),
            ("libsvtav1", "-c:v libsvtav1 -crf 35"),
        };

        /// <summary>
        /// Encode plans for <paramref name="format"/>, best first, restricted to what
        /// <paramref name="caps"/> reports (null = assume a full ffmpeg build). Input
        /// is the concat list (real per-frame durations) when the concat demuxer
        /// exists, otherwise the image2 sequence <paramref name="framePattern"/> at
        /// a constant <paramref name="fps"/> — app-bundled ffmpeg builds often lack
        /// concat, libx264 and libvpx. Empty list + <paramref name="unsupported"/>
        /// when nothing usable is compiled in.
        /// </summary>
        public static List<EncodeCandidate> Plan(string format, FfmpegCaps caps, string concatPath, string framePattern, string outputPath,
            double fps, int maxWidth, out string unsupported)
        {
            unsupported = null;
            if (Array.IndexOf(Formats, format) < 0) throw new ArgumentException("unknown format " + format);
            bool Has(HashSet<string> set, string name) => caps == null || set.Contains(name);

            var outFps = Math.Max(1, Math.Min(60, fps)).ToString("0.###", CultureInfo.InvariantCulture);
            string input, inputMode;
            if (Has(caps?.Demuxers, "concat"))
            {
                input = $"-hide_banner -loglevel error -y -f concat -safe 0 -i \"{concatPath}\"";
                inputMode = "concat";
            }
            else if (Has(caps?.Demuxers, "image2") && !string.IsNullOrEmpty(framePattern))
            {
                input = $"-hide_banner -loglevel error -y -framerate {outFps} -start_number 0 -i \"{framePattern}\"";
                inputMode = "image2";
            }
            else
            {
                unsupported = "this ffmpeg has neither the concat nor the image2 demuxer, so it cannot read the frame sequence";
                return new List<EncodeCandidate>();
            }

            var muxer = MuxerFor(format);
            // Explicit muxer: the output may be a temp file whose extension says nothing.
            var muxArg = $" -f {muxer}";
            if (!Has(caps?.Muxers, muxer))
            {
                unsupported = $"this ffmpeg has no '{muxer}' muxer";
                return new List<EncodeCandidate>();
            }

            var hasFps = Has(caps?.Filters, "fps");
            var hasScale = Has(caps?.Filters, "scale");
            var filters = new List<string>();
            if (hasFps) filters.Add($"fps={(format == "gif" ? Math.Max(1, Math.Min(15, fps)).ToString("0.###", CultureInfo.InvariantCulture) : outFps)}");
            var rateArg = hasFps ? "" : $" -r {outFps}";

            var plans = new List<EncodeCandidate>();
            if (format == "gif")
            {
                if (!Has(caps?.Encoders, "gif")) { unsupported = "this ffmpeg has no 'gif' encoder"; return plans; }
                if (maxWidth > 0 && hasScale) filters.Add($"scale='min({maxWidth},iw)':-1:flags=lanczos");
                var palette = Has(caps?.Filters, "split") && Has(caps?.Filters, "palettegen") && Has(caps?.Filters, "paletteuse");
                var chain = string.Join(",", filters);
                var vf = palette
                    ? $"{(chain.Length > 0 ? chain + "," : "")}split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4"
                    : chain;
                plans.Add(new EncodeCandidate { Encoder = "gif", InputMode = inputMode, Arguments = $"{input}{(vf.Length > 0 ? $" -vf \"{vf}\"" : "")}{rateArg} -loop 0{muxArg} \"{outputPath}\"" });
                return plans;
            }

            if (maxWidth > 0 && hasScale) filters.Add($"scale='min({maxWidth},iw)':-2:flags=lanczos");
            if (format == "mp4")
            {
                // H.264 needs even dimensions.
                if (Has(caps?.Filters, "pad")) filters.Add("pad=ceil(iw/2)*2:ceil(ih/2)*2");
                else if (hasScale) filters.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
            }
            var pixFmt = "";
            if (Has(caps?.Filters, "format")) filters.Add("format=yuv420p");
            else pixFmt = " -pix_fmt yuv420p";
            var vfArg = filters.Count > 0 ? $" -vf \"{string.Join(",", filters)}\"" : "";
            var tail = format == "mp4" ? " -movflags +faststart" : "";

            foreach (var (encoder, args) in format == "mp4" ? Mp4Encoders : WebmEncoders)
            {
                if (!Has(caps?.Encoders, encoder)) continue;
                plans.Add(new EncodeCandidate { Encoder = encoder, InputMode = inputMode, Arguments = $"{input}{vfArg}{rateArg}{pixFmt} {args}{tail}{muxArg} \"{outputPath}\"" });
            }
            if (plans.Count == 0)
                unsupported = format == "mp4"
                    ? "this ffmpeg has no H.264 or MPEG-4 encoder (looked for " + string.Join(", ", Mp4Encoders.Select(e => e.encoder)) + ")"
                    : "this ffmpeg has no VP9/VP8/AV1 encoder (looked for " + string.Join(", ", WebmEncoders.Select(e => e.encoder)) + ")";
            return plans;
        }

        /// <summary>
        /// Locate ffmpeg: explicit path → UNITY_MCP_FFMPEG → PATH entries.
        /// <paramref name="exists"/> is injectable for tests. Null when absent.
        /// </summary>
        public static string Find(string explicitPath, string envOverride, string pathEnv, bool windows, Func<string, bool> exists) =>
            Resolve(explicitPath, envOverride, pathEnv, windows, exists).Path;

        /// <summary>
        /// Locate ffmpeg and say where it came from: <paramref name="explicitPath"/>
        /// (reported as <paramref name="explicitSource"/>) → UNITY_MCP_FFMPEG → the
        /// PATH entries → <paramref name="extraPathEnv"/> (source "userPATH": on
        /// Windows the persisted user/machine PATH, which an editor started before
        /// ffmpeg was installed does not see). An explicit path that does not exist
        /// falls through to the other sources and is reported. <paramref name="skipUnc"/>
        /// leaves out network (\\server) PATH entries, whose existence check can
        /// block for seconds. <paramref name="exists"/> is injectable for tests.
        /// </summary>
        public static FfmpegResolution Resolve(string explicitPath, string envOverride, string pathEnv, bool windows, Func<string, bool> exists,
            string explicitSource = "ffmpegPath", string extraPathEnv = null, bool skipUnc = false)
        {
            exists = exists ?? File.Exists;
            var r = new FfmpegResolution();
            string Direct(string raw)
            {
                var p = raw.Trim().Trim('"');
                if (exists(p)) return p;
                if (windows && !p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exists(p + ".exe")) return p + ".exe";
                return null;
            }
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                r.Checked.Add(explicitSource + ": " + explicitPath.Trim());
                var p = Direct(explicitPath);
                if (p != null) { r.Path = p; r.Source = explicitSource; return r; }
                r.ExplicitMissing = explicitPath.Trim().Trim('"');
            }
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                r.Checked.Add("UNITY_MCP_FFMPEG: " + envOverride.Trim());
                var p = Direct(envOverride);
                if (p != null) { r.Path = p; r.Source = "UNITY_MCP_FFMPEG"; return r; }
            }
            var onPath = SearchPath(pathEnv, windows, exists, skipUnc, out var searched);
            r.Checked.Add($"PATH ({searched} directories)");
            if (onPath != null) { r.Path = onPath; r.Source = "PATH"; return r; }
            if (!string.IsNullOrEmpty(extraPathEnv))
            {
                var extra = SearchPath(extraPathEnv, windows, exists, skipUnc, out var extraSearched);
                r.Checked.Add($"user/machine PATH ({extraSearched} directories)");
                if (extra != null) { r.Path = extra; r.Source = "userPATH"; }
            }
            return r;
        }

        private static string SearchPath(string pathEnv, bool windows, Func<string, bool> exists, bool skipUnc, out int searched)
        {
            searched = 0;
            if (string.IsNullOrEmpty(pathEnv)) return null;
            var exe = windows ? "ffmpeg.exe" : "ffmpeg";
            foreach (var raw in pathEnv.Split(windows ? ';' : ':'))
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var dir = raw.Trim().Trim('"');
                if (skipUnc && (dir.StartsWith(@"\\", StringComparison.Ordinal) || dir.StartsWith("//", StringComparison.Ordinal))) continue;
                searched++;
                try
                {
                    var candidate = Path.Combine(dir, exe);
                    if (exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
            return null;
        }

        /// <summary>
        /// Names from an ffmpeg listing (-encoders/-decoders/-muxers/-demuxers/
        /// -formats/-filters). Layout: an unindented header ("Encoders:",
        /// "Formats:", "Filters:"), legend lines "FLAGS = meaning", an optional
        /// separator ("--" / "------"; -filters has none), then indented data
        /// lines "FLAGS name[,alias...] [description]". Muxer/demuxer flag columns
        /// may contain spaces (" D d lavfi", "  E  mp4"), so for those listings
        /// the name starts after the fixed flag width taken from the legend;
        /// elsewhere the flags are one token and the name is the second.
        /// </summary>
        public static HashSet<string> ParseListing(string output)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(output)) return names;
            var formats = false;
            var headerSeen = false;
            var flagWidth = 0;
            foreach (var raw in output.Replace("\r", "").Split('\n'))
            {
                var line = raw.TrimEnd();
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                var indented = char.IsWhiteSpace(line[0]);
                if (!indented)
                {
                    // "Encoders:" / "File formats:" / "Filters:" — or a stray banner line.
                    if (!headerSeen && trimmed.EndsWith(":", StringComparison.Ordinal))
                    {
                        headerSeen = true;
                        formats = trimmed.IndexOf("format", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                    continue;
                }
                if (trimmed.Trim('-').Length == 0) continue; // separator
                var parts = trimmed.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[1] == "=")
                {
                    flagWidth = Math.Max(flagWidth, parts[0].Length); // legend: " D.. = Demuxing supported"
                    continue;
                }

                string name;
                if (formats && flagWidth > 0)
                {
                    if (line.Length <= 1 + flagWidth) continue;
                    var flags = line.Substring(1, flagWidth);
                    var flagsOk = true;
                    foreach (var c in flags) if (!(c == ' ' || c == '.' || char.IsLetter(c))) { flagsOk = false; break; }
                    if (!flagsOk) continue;
                    var rest = line.Substring(1 + flagWidth).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    if (rest.Length == 0) continue;
                    name = rest[0];
                }
                else
                {
                    if (parts.Length < 2) continue;
                    name = parts[1];
                }
                foreach (var n in name.Split(',')) if (n.Length > 0) names.Add(n);
            }
            return names;
        }

        public const string InstallHint =
            "Install ffmpeg and put it on PATH (Windows: `winget install Gyan.FFmpeg` or `choco install ffmpeg`; macOS: `brew install ffmpeg`; Linux: `apt install ffmpeg`), then restart the Unity Editor so it sees the new PATH — or pass ffmpegPath, or set UNITY_MCP_FFMPEG to the executable. The PNG/JPG frame sequence and contact sheet are usable without it.";
    }

    // ─── encode target (pure) ────────────────────────────────────────────

    /// <summary>Where an encode writes: ffmpeg renders into TempPath (inside the recording dir); only success moves it to Output.</summary>
    internal sealed class EncodeTarget
    {
        public string Format;
        public string Muxer;
        public string Output;
        public string TempPath;
        /// <summary>Output existed before the encode (and overwrite:true allowed replacing it).</summary>
        public bool ReplacesExisting;
        public bool UnderAssets;
        /// <summary>Output is the path of an earlier encode of this same recording (from recording.json).</summary>
        public bool PreviousEncode;
        public string Note;
    }

    internal static class RecordingEncode
    {
        /// <summary>
        /// Validate an encode request without touching disk (existence checks are
        /// injected). Returns null + <paramref name="target"/>, or a ToolError:
        /// INVALID_ARGS (bad format/path, directory, would clobber the recording's
        /// own files), FILE_EXISTS (target exists and overwrite is not true),
        /// CONFIRM_REQUIRED (existing target inside Assets/ that is not an earlier
        /// encode of this recording, without confirm:true).
        /// </summary>
        public static Dictionary<string, object> BuildEncodePlan(RecordingManifest m, string format, string outputArg,
            bool overwrite, bool confirm, string projectRoot, Func<string, bool> fileExists, Func<string, bool> dirExists,
            out EncodeTarget target)
        {
            target = null;
            fileExists = fileExists ?? File.Exists;
            dirExists = dirExists ?? Directory.Exists;
            format = (format ?? "mp4").Trim().ToLowerInvariant();
            if (format.Length == 0) format = "mp4";
            if (Array.IndexOf(FfmpegCommand.Formats, format) < 0)
                return ToolError.InvalidArgs($"encode format must be mp4, webm or gif (got '{format}').");
            if (m == null || string.IsNullOrEmpty(m.Dir))
                return ToolError.InvalidArgs("the recording has no output directory.");

            string output;
            try
            {
                if (string.IsNullOrWhiteSpace(outputArg)) output = Path.GetFullPath(Path.Combine(m.Dir, "recording." + format));
                else
                {
                    if (outputArg.IndexOf('\0') >= 0) return ToolError.InvalidArgs("outputPath must not contain NUL characters.");
                    var p = outputArg.Trim();
                    output = Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(projectRoot ?? "", p));
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return ToolError.InvalidArgs("invalid outputPath: " + ex.Message);
            }

            if (dirExists(output))
                return ToolError.InvalidArgs($"outputPath '{output}' is a directory; pass a file path (e.g. …/clip.{format}).");

            var recDir = Path.GetFullPath(m.Dir).TrimEnd('\\', '/');
            var outDir = (Path.GetDirectoryName(output) ?? "").TrimEnd('\\', '/');
            if (string.Equals(outDir, recDir, StringComparison.OrdinalIgnoreCase) && RecordingPaths.IsRecordingOwnedName(Path.GetFileName(output)))
                return ToolError.InvalidArgs($"outputPath '{output}' would overwrite one of the recording's own files (frames, {RecordingPaths.ManifestName}, contact sheet, concat list).",
                    null, $"Use the default (<outputDir>/recording.{format}) or another file name.");

            var previous = IsPreviousEncode(m, output);
            var underAssets = RecordingPaths.IsUnderAssets(output, projectRoot);
            var exists = fileExists(output);
            if (exists && !overwrite)
                return ToolError.Make("FILE_EXISTS", $"'{output}' already exists{(previous ? " (an earlier encode of this recording)" : "")}.",
                    "Pass overwrite:true to replace it" + (underAssets && !previous ? " (plus confirm:true: it is inside Assets/)" : "") + ", or choose another outputPath.", false,
                    new Dictionary<string, object> { { "path", output }, { "previousEncode", previous } });
            if (exists && underAssets && !previous && !confirm)
                return ToolError.Make(ToolErrorCodes.ConfirmRequired,
                    $"Refusing to replace '{output}': it is an existing file inside Assets/ that this recording did not encode.",
                    "Pass confirm:true together with overwrite:true to replace it, or choose another outputPath.", false,
                    new Dictionary<string, object> { { "path", output }, { "action", "encode" } });

            var muxer = FfmpegCommand.MuxerFor(format);
            target = new EncodeTarget
            {
                Format = format,
                Muxer = muxer,
                Output = output,
                TempPath = Path.Combine(recDir, ".encode-" + Guid.NewGuid().ToString("N").Substring(0, 12) + "." + format + ".part"),
                ReplacesExisting = exists,
                UnderAssets = underAssets,
                PreviousEncode = previous,
            };
            var ext = Path.GetExtension(output).TrimStart('.');
            if (!string.Equals(ext, format, StringComparison.OrdinalIgnoreCase))
                target.Note = $"outputPath ends in '.{ext}' but the file is written as {format} (format decides the container).";
            return null;
        }

        /// <summary>True when <paramref name="fullPath"/> is the path of an earlier encode recorded in the manifest.</summary>
        public static bool IsPreviousEncode(RecordingManifest m, string fullPath)
        {
            if (m?.Encodes == null || string.IsNullOrEmpty(fullPath)) return false;
            foreach (var e in m.Encodes.OfType<Dictionary<string, object>>())
            {
                if (!e.TryGetValue("path", out var p) || p == null) continue;
                try
                {
                    if (string.Equals(Path.GetFullPath(p.ToString()), fullPath, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { }
            }
            return false;
        }

        /// <summary>
        /// Move the finished temp file onto <paramref name="target"/>. An existing
        /// target is set aside first and restored if the move fails, so it is
        /// only lost once the new file is in place.
        /// </summary>
        public static void CommitTempFile(string tempPath, string target)
        {
            if (!File.Exists(tempPath)) throw new FileNotFoundException("encoded temp file is missing", tempPath);
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (!File.Exists(target))
            {
                File.Move(tempPath, target);
                return;
            }
            var backup = target + ".bak-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            File.Move(target, backup);
            try { File.Move(tempPath, target); }
            catch
            {
                try { File.Move(backup, target); } catch { }
                throw;
            }
            try { File.Delete(backup); } catch { }
        }

        /// <summary>Best-effort delete (temp outputs after a failed / killed encode).</summary>
        public static void TryDelete(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>Replace any earlier entry for the same path, then record the new encode.</summary>
        public static void RecordEncode(RecordingManifest m, Dictionary<string, object> entry)
        {
            var path = entry.TryGetValue("path", out var p) ? p?.ToString() : null;
            if (!string.IsNullOrEmpty(path))
                m.Encodes.RemoveAll(o => o is Dictionary<string, object> d && d.TryGetValue("path", out var q) && q != null
                    && string.Equals(q.ToString(), path, StringComparison.OrdinalIgnoreCase));
            m.Encodes.Add(entry);
        }
    }
}

#endif
