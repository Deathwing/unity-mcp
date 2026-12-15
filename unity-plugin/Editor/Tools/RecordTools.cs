// RecordTools — `record`: play-mode recording to a timestamped frame sequence,
// an at-a-glance contact sheet, and (with ffmpeg) a real video.
//
//   start   → recordingId at once; frames are captured on real rendered frames
//             at `fps` and written off the main thread (RecordingSession).
//   mark    → annotate the next rendered frame (captured immediately).
//   stop    → finalize (drain readbacks + writers), build the contact sheet,
//             return the summary (+ optional inline sheet).
//   status / list / delete / encode.
// Recordings stop on their own at maxFrames / maxSeconds, when play mode is
// exited (or entered, for edit-mode camera recordings), on domain reload and
// on editor quit — always finalized, never leaking RTs or helper objects.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class RecordTools
    {
        private const int DefaultFramesLimit = 20;
        private const int MaxFramesLimit = 1000;
        private const int DefaultInlineMaxResolution = 1568;
        private const double StopTimeoutSeconds = 120;
        private const double DefaultEncodeTimeoutSeconds = 300;
        private const double MaxEncodeTimeoutSeconds = 540;

        // Destructive: delete removes recordings and encode may replace an existing file (overwrite:true).
        [MCPTool("record", Destructive = true, Tags = new[] { "capture" }, ResumableActions = new[] { "status", "list", "encoders" },
            Description = "Record frames. Start returns recordingId. Stop for a contact sheet. Use outputDir to persist past Editor exit. Screen requires Play Mode. Camera also works in Edit Mode. Delete needs confirm:true. Encoding via ffmpeg replaces files only with overwrite:true.",
            Details = "Record play mode to disk: a timestamped PNG/JPG frame sequence plus a CONTACT SHEET you can read in a single image, and optionally an MP4/WebM/GIF via ffmpeg. Analyze saved frames for changes and identical runs. The start returns recordingId at once and captures real rendered frames at `fps` (source screen = the Game view incl. overlay UI, play mode only; camera = a camera render, also in edit mode and -batchmode); mark labels the next frame; stop finalizes and returns the summary and sheet. Recordings stop themselves at maxFrames / maxSeconds or play-mode exit. delete needs confirm:true; encode replaces an existing file only with overwrite:true. Default output is under Temp/ (wiped when the editor closes): pass outputDir to keep frames." + "\n\n" +
                "Record play mode to disk for later inspection: a timestamped PNG/JPG frame sequence plus a CONTACT SHEET (one PNG grid of evenly sampled, labeled thumbnails — always including marked frames) you can read in a single image, and optionally an MP4/WebM/GIF via ffmpeg. action start → returns recordingId immediately and captures on real rendered frames at `fps` (default 10) — source:\"screen\" (default in play mode) = the composited Game view incl. overlay UI, play mode only; source:\"camera\" = render a camera (also works in edit mode; required in -batchmode, where no Game view exists). GPU readback is asynchronous and files are encoded/written off the main thread, so the game keeps its frame rate. Stops itself at maxFrames (300) / maxSeconds (600), on play-mode exit, domain reload or editor quit — always finalized. mark {label} captures the next frame immediately and labels it on the sheet. stop → summary {frames written, effectiveFps, dropped breakdown, durationSec, perf, marks, outputDir, paged frame paths, contactSheet {path,…}}, includeInlineImage:true returns the sheet inline (maxResolution caps it). analyze compares adjacent saved frames for motion peaks and identical runs. status / list / delete (confirm:true) / encode {format: mp4|webm|gif} (ffmpeg on PATH, ffmpegPath or UNITY_MCP_FFMPEG; real-time playback from the recorded timestamps; an existing outputPath needs overwrite:true and is only replaced after ffmpeg succeeded). Recording never needs ffmpeg; to know BEFORE a long capture whether encode will work, start reports encoder {found, path, source}, and encoders lists which formats this ffmpeg can produce (nothing is ever installed). Default output: <project>/Temp/unity-mcp/recordings/<id>/ (Temp is wiped when the editor closes — pass outputDir to keep frames). wait_for onMet {stopRecording: id} stops a recording on the frame a condition holds.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "start", "mark", "stop", "status", "analyze", "list", "delete", "encode", "encoders" }, Description = "start (returns recordingId), mark, stop (finalize + contact sheet + summary; idempotent), status, analyze (compare saved frames), list, delete (confirm:true), encode (mp4|webm|gif via ffmpeg), encoders (read-only ffmpeg preflight).")]
        [MCPParam("recordingId", Description = "Recording to act on (mark/stop/status/analyze/delete/encode). May be omitted for mark/stop/status while exactly one recording is active.")]
        [MCPParam("source", EnumValues = new[] { "screen", "camera" }, Description = "start: screen (default in play mode; Game view incl. overlay UI, play mode only) or camera (default in edit mode; no overlay UI; required in -batchmode).")]
        [MCPParam("camera", Description = "start, source camera: \"main\" (default: MainCamera tag, else the first enabled camera), \"scene\" (Scene view camera), or the name / hierarchy path of a GameObject with a Camera.")]
        [MCPParam("includeUI", Type = "boolean", Description = "start: alias for source:\"screen\" (the only source that contains overlay UI).")]
        [MCPParam("fps", Type = "number", Description = "start: capture rate per second of REAL time (default 10, 0.1–60); frames the game did not render count as skippedSlots.")]
        [MCPParam("maxFrames", Type = "number", Description = "start: stop automatically after this many frames (default 300, max 10000).")]
        [MCPParam("maxSeconds", Type = "number", Description = "start: stop automatically after this many real seconds (default 600, max 3600).")]
        [MCPParam("width", Type = "number", Description = "start, source camera: render width (default: Game view size, else 1280; capped by maxResolution).")]
        [MCPParam("height", Type = "number", Description = "start, source camera: render height (default: Game view size, else 720; capped by maxResolution).")]
        [MCPParam("maxResolution", Type = "number", Description = "Longest-edge cap: start frames (default 960; 0 = native up to 4096), inline contact sheet (default 1568), encode video width (gif default 480).")]
        [MCPParam("format", Description = "start: frame format png (default, lossless) or jpg (smaller; see quality). encode: mp4 (default, H.264), webm (VP9) or gif.")]
        [MCPParam("quality", Type = "number", Description = "start, format jpg: JPEG quality 1–100 (default 85).")]
        [MCPParam("outputDir", Description = "start: directory for frames and the contact sheet, absolute or project-relative (default under Temp/, removed when the editor closes). Avoid Assets/.")]
        [MCPParam("label", Description = "mark: text shown on the marked frame's contact-sheet tile (and in the summary).")]
        [MCPParam("columns", Type = "number", Description = "start/stop: contact-sheet columns (default 0 = automatic, max 16).")]
        [MCPParam("maxTiles", Type = "number", Description = "start/stop: maximum contact-sheet tiles (default 24, max 100); marked frames are always included, the rest evenly spaced incl. first and last.")]
        [MCPParam("tileWidth", Type = "number", Description = "start/stop: tile width in pixels (default 320, 64–1024; shrunk automatically so the sheet stays within 4096 px).")]
        [MCPParam("includeInlineImage", Type = "boolean", Description = "Return the sheet (stop/status) or strongest before/after pair (analyze) inline.")]
        [MCPParam("framesOffset", Type = "number", Description = "stop/status/analyze: first saved position (default 0).")]
        [MCPParam("framesLimit", Type = "number", Description = "stop/status: frame paths per page (stop default 20, status default 0; max 1000). analyze: 2–48 frames within 32 megapixels.")]
        [MCPParam("all", Type = "boolean", Description = "delete: delete every finished recording this editor knows about (active ones are skipped).")]
        [MCPParam("confirm", Type = "boolean", Description = "delete: required, else CONFIRM_REQUIRED and nothing is deleted. encode: also required (with overwrite:true) to replace a file inside Assets/ that is not an earlier encode of this recording.")]
        [MCPParam("overwrite", Type = "boolean", Description = "encode: replace an existing outputPath (default false → FILE_EXISTS); replaced only after ffmpeg succeeded.")]
        [MCPParam("dryRun", Type = "boolean", Description = "delete: list what would be deleted without deleting.")]
        [MCPParam("ffmpegPath", Description = "start/encode/encoders: ffmpeg executable (default: UNITY_MCP_FFMPEG, then PATH). A missing ffmpeg never stops the recording itself.")]
        [MCPParam("outputPath", Description = "encode: video file (default <outputDir>/recording.<format>); the container follows `format`. An existing file needs overwrite:true.")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "encode: give up (and kill ffmpeg) after this many seconds (default 300, max 540).")]
        internal static object Record(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action", "");
            try
            {
                switch (action)
                {
                    case "start": return Start(args);
                    case "mark": return Mark(args);
                    case "stop": return Stop(args);
                    case "status": return Status(args);
                    case "analyze": return RecordingMotion.Analyze(args);
                    case "list": return List();
                    case "delete": return Delete(args);
                    case "encode": return Encode(args);
                    case "encoders": return Encoders(args);
                    default:
                        return ToolError.InvalidArgs($"Unknown action '{action}'.", null, "Use start, mark, stop, status, analyze, list, delete, encode or encoders.");
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"record {action} failed: {ex.GetType().Name}: {ex.Message}", null, false);
            }
        }

        private static string ProjectRoot => Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));

        // ─── start ────────────────────────────────────────────────────

        private static object Start(Dictionary<string, object> args)
        {
            if (!RecordingOptions.TryParse(args, EditorApplication.isPlaying, out var options, out var error))
                return error;
            if (EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
                return ToolError.Make(ToolErrorCodes.EditorBusy, "Play mode is exiting; a recording would stop immediately.", "Start the recording after the play-mode change completes.", true);

            if (RecordingRegistry.ActiveCount >= RecordingRegistry.MaxActive)
            {
                var active = RecordingRegistry.Active.Select(s => (object)s.Id).ToList();
                return ToolError.Make("TOO_MANY_RECORDINGS", $"Too many active recordings ({RecordingRegistry.ActiveCount}/{RecordingRegistry.MaxActive}).",
                    "record {action:\"stop\", recordingId} one of them first.", true,
                    new Dictionary<string, object> { { "activeRecordings", active } });
            }

            var id = RecordingPaths.NewId(DateTime.UtcNow);
            var root = ProjectRoot;
            if (!RecordingPaths.TryResolveOutputDir(options.OutputDir, root, id, out var dir, out var isDefault, out var pathError))
                return ToolError.InvalidArgs(pathError);

            // Cheap (file checks only, no ffmpeg run) and never fatal: a frame-only recording does
            // not need an encoder, but a long capture should know up front whether encode will work.
            var encoder = StartEncoderLookup(ToolRegistry.GetString(args, "ffmpegPath", null));
            var session = new RecordingSession(id, dir, isDefault, options, root);
            var startError = session.Start();
            if (startError != null) return startError;
            if (encoder.Source == "ffmpegPath") session.FfmpegPath = encoder.Path;
            RecordingRegistry.Add(session);

            var result = Describe(session.Snapshot(), session, 0, 0, false, 0);
            result["encoder"] = StartEncoderDict(encoder);
            var notes = new List<object>();
            if (encoder.ExplicitMissing != null)
                notes.Add($"ffmpegPath '{encoder.ExplicitMissing}' does not exist; the recording runs anyway (frames and contact sheet do not need ffmpeg).");
            if (!encoder.Found && FirstMissingEncoderNote())
                notes.Add("No ffmpeg found (ffmpegPath, UNITY_MCP_FFMPEG, PATH): frames and the contact sheet are unaffected, but encode will answer FFMPEG_NOT_FOUND unless you pass ffmpegPath to encode or set UNITY_MCP_FFMPEG. record {action:\"encoders\"} checks again, including the user/machine PATH. Nothing is installed automatically.");
            if (RecordingPaths.IsUnderAssets(dir, root))
                notes.Add("outputDir is under Assets/: frames are not imported automatically, but the next asset refresh will import every one of them.");
            if (!EditorApplication.isPlaying)
                notes.Add("Edit mode: frames are rendered from the camera on editor updates; entering play mode stops this recording (start a new one in play mode).");
            if (EditorAutoTick.Mode == AutoTickMode.Off)
                notes.Add("auto-tick is off: an unfocused editor may render (and record) only a trickle of frames. manage_editor set_auto_tick {mode:\"auto\"} keeps it ticking.");
#if UNITY_EDITOR_OSX
            var background = BackgroundRateNote(options.Fps, UnityEditorInternal.InternalEditorUtility.isApplicationActive);
            if (background != null) notes.Add(background);
#endif
            if (notes.Count > 0) result["notes"] = notes;
            return result;
        }

        internal const double MacBackgroundUpdatesPerSecond = 10;

        // Seen on macOS (6000.6): an editor behind another app updates about 10 times a second whatever auto-tick does.
        internal static string BackgroundRateNote(double fps, bool editorActive) =>
            !editorActive && fps > MacBackgroundUpdatesPerSecond
                ? $"The editor is in the background, where Unity on macOS updates it only about {MacBackgroundUpdatesPerSecond:0} times a second, so it renders (and records) about {MacBackgroundUpdatesPerSecond:0} frames a second; " +
                  $"slots of a {fps:0.#} fps capture above that are skipped (stats.dropped.skippedSlots), never duplicated. Auto-tick cannot lift this: ask the user to bring the editor to the front for full-rate capture."
                : null;

        // ─── mark ─────────────────────────────────────────────────────

        private static object Mark(Dictionary<string, object> args)
        {
            var session = ResolveActive(args, out var error);
            if (session == null) return error;
            var label = ToolRegistry.GetString(args, "label", "").Trim();
            if (label.Length == 0) label = "mark " + (session.Manifest.Marks.Count + 1);
            if (label.Length > 200) label = label.Substring(0, 200);
            return session.Mark(label);
        }

        // ─── stop ─────────────────────────────────────────────────────

        private static object Stop(Dictionary<string, object> args)
        {
            var problems = new List<string>();
            var sheet = new SheetOptions();
            var sheetGiven = SheetOptions.AnyGiven(args);

            var id = ToolRegistry.GetString(args, "recordingId", "");
            RecordingSession session;
            if (id.Length == 0)
            {
                session = ResolveActive(args, out var error);
                if (session == null) return error;
            }
            else session = RecordingRegistry.Find(id);

            RecordingManifest disk = null;
            if (session == null)
            {
                disk = RecordingIndex.Load(id);
                if (disk == null) return NotFound(id);
            }
            var baseSheet = session != null ? session.LastSheetOptions : disk.Sheet;
            sheet = baseSheet.Clone();
            SheetOptions.TryParse(args, sheet, problems);
            if (problems.Count > 0) return ToolError.InvalidArgs(string.Join(" ", problems));

            if (session != null)
            {
                if (sheetGiven) session.LastSheetOptions = sheet.Clone();
                if (session.State == RecordingStates.Recording) session.BeginStop(RecordingStopReasons.Requested);
                if (session.IsActive) return StopWhenFinalizedAsync(session, args, sheet, sheetGiven);
                return Finish(session.Manifest, session, args, sheet, sheetGiven);
            }
            return Finish(disk, null, args, sheet, sheetGiven);
        }

        private static async Task<object> StopWhenFinalizedAsync(RecordingSession session, Dictionary<string, object> args, SheetOptions sheet, bool sheetGiven)
        {
            var ct = McpCancellation.Token;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(StopTimeoutSeconds);
            var polls = 0;
            while (session.IsActive)
            {
                if (ct.IsCancellationRequested)
                {
                    var d = Describe(session.Snapshot(), session, 0, 0, false, 0);
                    d["canceled"] = true;
                    d["note"] = "Stopped waiting; the recording keeps finalizing in the background — call stop or status again.";
                    return d;
                }
                if (DateTime.UtcNow > deadline)
                    return ToolError.Make(ToolErrorCodes.Timeout, $"Recording '{session.Id}' did not finish finalizing within {StopTimeoutSeconds:0}s.", "Call record {action:\"status\"} — it may still be writing frames.", true);
                if (++polls % 20 == 0)
                {
                    var pending = session.BuildStats().TryGetValue("pendingWrites", out var p) ? p : 0L;
                    McpProgress.Report("record", $"finalizing {session.Id}: {pending} frames still being written");
                }
                await Task.Delay(25);
            }
            return Finish(session.Manifest, session, args, sheet, sheetGiven);
        }

        private static object Finish(RecordingManifest m, RecordingSession session, Dictionary<string, object> args, SheetOptions sheet, bool sheetGiven)
        {
            var sheetPath = m.ContactSheet != null && m.ContactSheet.TryGetValue("path", out var p) ? p?.ToString() : null;
            var needSheet = m.Frames.Count > 0 && (sheetGiven && !sheet.SameAs(m.Sheet) || string.IsNullOrEmpty(sheetPath) || !File.Exists(sheetPath));
            string sheetError = null;
            if (needSheet && Directory.Exists(m.Dir))
            {
                try
                {
                    m.ContactSheet = RecordingArtifacts.BuildContactSheet(m, sheet);
                    if (session != null) session.PersistManifest();
                    else RecordingIndex.SaveManifest(m);
                }
                catch (Exception ex) { sheetError = ex.Message; }
            }

            var offset = Math.Max(0, ToolRegistry.GetInt(args, "framesOffset", 0));
            var limit = Math.Max(0, Math.Min(MaxFramesLimit, ToolRegistry.GetInt(args, "framesLimit", DefaultFramesLimit)));
            var inline = ToolRegistry.GetBool(args, "includeInlineImage");
            var result = Describe(m, session, offset, limit, inline, ToolRegistry.GetInt(args, "maxResolution", DefaultInlineMaxResolution));
            if (sheetError != null) result["contactSheetError"] = sheetError;
#if UNITY_EDITOR_OSX
            if (session != null && m.EffectiveFps > 0 && m.EffectiveFps < m.Fps * 0.75)
            {
                var background = BackgroundRateNote(m.Fps, UnityEditorInternal.InternalEditorUtility.isApplicationActive);
                if (background != null) result["note"] = background;
            }
#endif
            return result;
        }

        // ─── status / list ────────────────────────────────────────────

        private static object Status(Dictionary<string, object> args)
        {
            var id = ToolRegistry.GetString(args, "recordingId", "");
            RecordingSession session;
            if (id.Length == 0)
            {
                session = ResolveActive(args, out var error);
                if (session == null) return error;
            }
            else session = RecordingRegistry.Find(id);

            var m = session != null ? session.Snapshot() : RecordingIndex.Load(id);
            if (m == null) return NotFound(id);
            var offset = Math.Max(0, ToolRegistry.GetInt(args, "framesOffset", 0));
            var limit = Math.Max(0, Math.Min(MaxFramesLimit, ToolRegistry.GetInt(args, "framesLimit", 0)));
            var inline = ToolRegistry.GetBool(args, "includeInlineImage") && session?.IsActive != true;
            return Describe(m, session, offset, limit, inline, ToolRegistry.GetInt(args, "maxResolution", DefaultInlineMaxResolution));
        }

        private static object List()
        {
            var rows = new List<object>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in RecordingRegistry.Sessions.OrderByDescending(x => x.Manifest.StartedAt, StringComparer.Ordinal))
            {
                seen.Add(s.Id);
                rows.Add(Row(s.Snapshot(), true));
            }
            foreach (var id in RecordingIndex.KnownIds().OrderByDescending(x => x, StringComparer.Ordinal))
            {
                if (seen.Contains(id)) continue;
                var m = RecordingIndex.Load(id);
                if (m == null) continue;
                // A recording that was still active when the domain went away and
                // never reached completion is reported as interrupted.
                if (RecordingStates.IsActive(m.State)) m.State = "interrupted";
                rows.Add(Row(m, false));
            }
            return new Dictionary<string, object>
            {
                { "recordings", rows },
                { "active", (long)RecordingRegistry.ActiveCount },
                { "maxActive", (long)RecordingRegistry.MaxActive },
                { "defaultRoot", RecordingPaths.DefaultRoot(ProjectRoot) }
            };
        }

        private static Dictionary<string, object> Row(RecordingManifest m, bool inMemory)
        {
            var d = new Dictionary<string, object>
            {
                { "recordingId", m.Id },
                { "state", m.State },
                { "source", m.Source },
                { "frames", (long)m.Frames.Count },
                { "durationSec", Math.Round(m.DurationSec, 3) },
                { "startedAt", m.StartedAt },
                { "outputDir", m.Dir },
                { "inMemory", inMemory }
            };
            if (!string.IsNullOrEmpty(m.StopReason)) d["stopReason"] = m.StopReason;
            if (m.Marks.Count > 0) d["marks"] = (long)m.Marks.Count;
            if (m.ContactSheet != null && m.ContactSheet.TryGetValue("path", out var p)) d["contactSheet"] = p;
            return d;
        }

        // ─── delete ───────────────────────────────────────────────────

        private static object Delete(Dictionary<string, object> args)
        {
            var all = ToolRegistry.GetBool(args, "all");
            var id = ToolRegistry.GetString(args, "recordingId", "");
            if (!all && id.Length == 0)
                return ToolError.InvalidArgs("delete needs recordingId (or all:true).");

            var targets = new List<(RecordingManifest m, RecordingSession s)>();
            var skipped = new List<object>();
            IEnumerable<string> ids = all
                ? RecordingRegistry.Sessions.Select(s => s.Id).Concat(RecordingIndex.KnownIds()).Distinct(StringComparer.Ordinal).ToList()
                : new List<string> { id };
            foreach (var rid in ids)
            {
                var s = RecordingRegistry.Find(rid);
                if (s != null && s.IsActive)
                {
                    if (!all)
                        return ToolError.Make("RECORDING_ACTIVE", $"Recording '{rid}' is {s.State}; stop it before deleting.", "record {action:\"stop\", recordingId} first.", false);
                    skipped.Add(new Dictionary<string, object> { { "recordingId", rid }, { "reason", s.State } });
                    continue;
                }
                var m = s != null ? s.Manifest : RecordingIndex.Load(rid);
                if (m == null)
                {
                    if (!all) return NotFound(rid);
                    RecordingIndex.Delete(rid);
                    continue;
                }
                targets.Add((m, s));
            }

            var fileCount = targets.Sum(t => t.m.Frames.Count + 2);
            var gate = MutationGate.Check(args, "delete",
                $"permanently delete {targets.Count} recording(s) (~{fileCount} files: frames, recording.json, contact sheet, encodes inside the recording dir)",
                requiresConfirm: true,
                preview: () => new Dictionary<string, object>
                {
                    { "recordings", targets.Select(t => (object)new Dictionary<string, object> { { "recordingId", t.m.Id }, { "outputDir", t.m.Dir }, { "frames", (long)t.m.Frames.Count } }).ToList() }
                });
            if (gate != null) return gate;

            var deleted = new List<object>();
            var defaultRoot = RecordingPaths.DefaultRoot(ProjectRoot);
            foreach (var (m, s) in targets)
            {
                var removed = DeleteRecordingFiles(m, defaultRoot, out var leftDir);
                RecordingIndex.Delete(m.Id);
                if (s != null) RecordingRegistry.Remove(s);
                var row = new Dictionary<string, object> { { "recordingId", m.Id }, { "filesDeleted", (long)removed }, { "outputDir", m.Dir } };
                if (leftDir) row["note"] = "outputDir kept: it contains files this recording did not create.";
                deleted.Add(row);
            }
            var result = new Dictionary<string, object> { { "deleted", deleted }, { "count", (long)deleted.Count } };
            if (skipped.Count > 0) result["skipped"] = skipped;
            return result;
        }

        /// <summary>Delete only what the recording wrote; the default per-recording dir is removed entirely.</summary>
        private static int DeleteRecordingFiles(RecordingManifest m, string defaultRoot, out bool leftDir)
        {
            leftDir = false;
            var removed = 0;
            if (string.IsNullOrEmpty(m.Dir) || !Directory.Exists(m.Dir)) return 0;

            if (RecordingPaths.IsStrictlyUnder(m.Dir, defaultRoot))
            {
                try
                {
                    removed = Directory.GetFiles(m.Dir, "*", SearchOption.AllDirectories).Length;
                    Directory.Delete(m.Dir, true);
                    return removed;
                }
                catch { /* fall through to file-by-file */ }
            }

            // Frames whose write failed are absent from the manifest; our own naming makes the rest
            // safe to match. Leftover encode temp files (.encode-*.part) are ours too.
            var globbed = new List<string>();
            try { globbed.AddRange(Directory.GetFiles(m.Dir, "frame_??????." + (m.FrameFormat == "jpg" ? "jpg" : "png")).Select(Path.GetFileName)); } catch { }
            try { globbed.AddRange(Directory.GetFiles(m.Dir, ".encode-*.part").Select(Path.GetFileName)); } catch { }

            // Every path is confined to the recording directory: names in recording.json
            // ("..\x", absolute paths) are never followed outside it.
            foreach (var path in RecordingPaths.OwnedFiles(m, globbed, out _))
            {
                try { if (File.Exists(path)) { File.Delete(path); removed++; } } catch { }
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(m.Dir).Any()) Directory.Delete(m.Dir);
                else leftDir = true;
            }
            catch { leftDir = true; }
            return removed;
        }

        // ─── encode ───────────────────────────────────────────────────

        private const int ProbeTimeoutMs = 10000;

        private static object Encode(Dictionary<string, object> args)
        {
            var id = ToolRegistry.GetString(args, "recordingId", "");
            if (id.Length == 0) return ToolError.InvalidArgs("encode needs recordingId.");
            var session = RecordingRegistry.Find(id);
            if (session != null && session.IsActive)
                return ToolError.Make("RECORDING_ACTIVE", $"Recording '{id}' is {session.State}.", "record {action:\"stop\"} first, then encode.", true);
            var m = session != null ? session.Manifest : RecordingIndex.Load(id);
            if (m == null) return NotFound(id);
            if (m.Frames.Count == 0) return ToolError.Make(ToolErrorCodes.ToolError, $"Recording '{id}' has no frames to encode.", null, false);

            // Validate the target before anything runs: an existing file is never
            // touched unless overwrite:true (+ confirm:true inside Assets/), and even
            // then only replaced after ffmpeg succeeded (it renders into a temp file).
            var planError = RecordingEncode.BuildEncodePlan(m, ToolRegistry.GetString(args, "format", "mp4"), ToolRegistry.GetString(args, "outputPath", ""),
                ToolRegistry.GetBool(args, "overwrite"), ToolRegistry.GetBool(args, "confirm"), ProjectRoot, File.Exists, Directory.Exists, out var target);
            if (planError != null) return planError;

            var resolution = EncodeLookup(ToolRegistry.GetString(args, "ffmpegPath", null), session);
            var ffmpeg = resolution.Path;
            if (ffmpeg == null)
            {
                var data = new Dictionary<string, object> { { "framesDir", m.Dir }, { "framePattern", RecordingPaths.FramePattern(m.FrameFormat) }, { "ffmpeg", resolution.ToDict() } };
                // A start-time ffmpegPath lives only on the in-memory session (never in recording.json).
                if (session == null) data["note"] = StartPathGoneNote;
                return ToolError.Make("FFMPEG_NOT_FOUND", "ffmpeg was not found (ffmpegPath, UNITY_MCP_FFMPEG and PATH were checked).", FfmpegCommand.InstallHint, false, data);
            }
            if (!Directory.Exists(m.Dir))
                return ToolError.NotFound($"Recording directory '{m.Dir}'", null, "The frames are gone (default-dir recordings live in Temp/ and vanish when the editor closes).");

            var concatText = FfmpegCommand.BuildConcatList(m.Frames, m.Fps, out var skippedUnsafe);
            if (skippedUnsafe >= m.Frames.Count)
                return ToolError.Make(ToolErrorCodes.ToolError, $"None of the {m.Frames.Count} frame names in {RecordingPaths.ManifestName} is a plain file name inside the recording directory.",
                    "The manifest looks edited or corrupt; record again.", false);
            var concat = Path.Combine(m.Dir, RecordingPaths.ConcatName);
            File.WriteAllText(concat, concatText, new UTF8Encoding(false));
            var maxWidth = ToolRegistry.GetInt(args, "maxResolution", target.Format == "gif" ? 480 : 0);
            if (!WaitTools.TryReadNumber(args, "timeoutSeconds", DefaultEncodeTimeoutSeconds, out var timeout, out var numError))
                return ToolError.InvalidArgs(numError);
            timeout = Math.Max(5, Math.Min(MaxEncodeTimeoutSeconds, timeout));
            return WithFfmpegSource(EncodeAsync(m, session, ffmpeg, target, concat, Math.Max(0, maxWidth), timeout, skippedUnsafe), resolution.Source);
        }

        internal const string StartPathGoneNote =
            "This recording is no longer in memory (a domain reload or editor restart since it started), so an ffmpegPath given to its start is not used: pass ffmpegPath to encode.";

        private static async Task<object> WithFfmpegSource(Task<object> encode, string source)
        {
            var r = await encode;
            if (r is Dictionary<string, object> d && !d.ContainsKey("error")) d["ffmpegSource"] = source;
            return r;
        }

        private static bool Windows => Application.platform == RuntimePlatform.WindowsEditor;

        /// <summary>The persisted user + machine PATH (Windows registry), which an editor started before an install does not have; null elsewhere or when unreadable.</summary>
        private static string PersistedWindowsPath()
        {
            if (!Windows) return null;
            try
            {
                var parts = new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }
                    .Select(t => Environment.GetEnvironmentVariable("PATH", t)).Where(p => !string.IsNullOrEmpty(p));
                var joined = string.Join(";", parts);
                return joined.Length > 0 ? joined : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// encode / encoders lookup: ffmpegPath → the path given to this recording's start
        /// (in memory, never read from recording.json) → UNITY_MCP_FFMPEG → PATH → (Windows)
        /// the user/machine PATH.
        /// </summary>
        private static FfmpegResolution EncodeLookup(string explicitPath, RecordingSession session)
        {
            var fromStart = string.IsNullOrWhiteSpace(explicitPath) ? session?.FfmpegPath : null;
            return FfmpegCommand.Resolve(fromStart ?? explicitPath, Environment.GetEnvironmentVariable("UNITY_MCP_FFMPEG"), Environment.GetEnvironmentVariable("PATH"),
                Windows, File.Exists, explicitSource: fromStart != null ? "start" : "ffmpegPath", extraPathEnv: PersistedWindowsPath());
        }

        // record start runs on the main thread: its lookup checks files only, skips network PATH
        // entries, and is reused for a minute while ffmpegPath / UNITY_MCP_FFMPEG / PATH stay the same.
        private const double StartLookupCacheSeconds = 60;
        private static string s_StartLookupKey;
        private static FfmpegResolution s_StartLookup;
        private static DateTime s_StartLookupAt;

        internal static FfmpegResolution StartEncoderLookup(string explicitPath)
        {
            var env = Environment.GetEnvironmentVariable("UNITY_MCP_FFMPEG");
            var path = Environment.GetEnvironmentVariable("PATH");
            var key = (explicitPath ?? "") + "\n" + (env ?? "") + "\n" + (path ?? "");
            if (s_StartLookup != null && key == s_StartLookupKey && (DateTime.UtcNow - s_StartLookupAt).TotalSeconds < StartLookupCacheSeconds) return s_StartLookup;
            var r = FfmpegCommand.Resolve(explicitPath, env, path, Windows, File.Exists, skipUnc: true);
            s_StartLookupKey = key;
            s_StartLookup = r;
            s_StartLookupAt = DateTime.UtcNow;
            return r;
        }

        /// <summary>The start result's `encoder` field: facts only (the prose note is shown once per editor session).</summary>
        internal static Dictionary<string, object> StartEncoderDict(FfmpegResolution r)
        {
            var d = new Dictionary<string, object> { { "found", r.Found } };
            if (r.Found) { d["path"] = r.Path; d["source"] = r.Source; }
            if (r.ExplicitMissing != null) d["explicitPathMissing"] = r.ExplicitMissing;
            return d;
        }

        private const string MissingEncoderNoteKey = "UnityMCP.Record.MissingEncoderNoted";

        /// <summary>True the first time per editor session: the missing-ffmpeg note is not repeated on every start.</summary>
        private static bool FirstMissingEncoderNote()
        {
            try
            {
                if (SessionState.GetBool(MissingEncoderNoteKey, false)) return false;
                SessionState.SetBool(MissingEncoderNoteKey, true);
                return true;
            }
            catch { return true; }
        }

        // ─── encoders (read-only preflight) ───────────────────────────

        private static object Encoders(Dictionary<string, object> args)
        {
            var r = EncodeLookup(ToolRegistry.GetString(args, "ffmpegPath", null), null);
            if (!r.Found)
                return new Dictionary<string, object>
                {
                    { "ffmpeg", r.ToDict() },
                    { "formats", EncoderReport.NoFfmpeg() },
                    { "installHint", FfmpegCommand.InstallHint },
                    { "note", "Recording does not need ffmpeg: frames and the contact sheet are written either way; only encode needs it. Nothing is installed automatically." }
                };
            return EncodersAsync(r);
        }

        private static async Task<object> EncodersAsync(FfmpegResolution r)
        {
            var caps = await ProbeCapsAsync(r.Path);
            var d = new Dictionary<string, object>
            {
                { "ffmpeg", r.ToDict() },
                { "probed", caps != null },
                { "formats", EncoderReport.Build(caps) }
            };
            var notes = new List<object>();
            if (caps == null)
                notes.Add("Probing this ffmpeg's encoders failed or timed out, so every format is only ASSUMED usable (assumed:true); encode tries them in order and reports what really works.");
            if (r.Source == "userPATH")
                notes.Add("ffmpeg is on the user/machine PATH but not on this editor's PATH (installed after the editor started); encode uses it from there.");
            if (notes.Count > 0) d["notes"] = notes;
            return d;
        }

        // ffmpeg capabilities per executable (path + write time), probed once.
        private static readonly Dictionary<string, FfmpegCaps> s_CapsCache = new Dictionary<string, FfmpegCaps>(StringComparer.OrdinalIgnoreCase);

        private static async Task<FfmpegCaps> ProbeCapsAsync(string ffmpeg)
        {
            string key;
            try { key = ffmpeg + "|" + File.GetLastWriteTimeUtc(ffmpeg).Ticks; } catch { key = ffmpeg; }
            lock (s_CapsCache) if (s_CapsCache.TryGetValue(key, out var cached)) return cached;
            var caps = new FfmpegCaps();
            foreach (var (flag, set) in new[] { ("-encoders", caps.Encoders), ("-muxers", caps.Muxers), ("-demuxers", caps.Demuxers), ("-filters", caps.Filters) })
            {
                // Output is read asynchronously and the timeout is real: a hung probe is killed.
                var r = await Task.Run(() => TimedProcess.Run(ffmpeg, "-hide_banner " + flag, ProbeTimeoutMs));
                if (!r.Completed) return null; // probing failed: fall back to the full-build assumption
                set.UnionWith(FfmpegCommand.ParseListing(r.Stdout));
            }
            lock (s_CapsCache) s_CapsCache[key] = caps;
            return caps;
        }

        private static async Task<object> EncodeAsync(RecordingManifest m, RecordingSession session, string ffmpeg, EncodeTarget target,
            string concat, int maxWidth, double timeoutSeconds, int skippedUnsafe)
        {
            var format = target.Format;
            var caps = await ProbeCapsAsync(ffmpeg);
            var plans = FfmpegCommand.Plan(format, caps, concat, RecordingPaths.FramePattern(m.FrameFormat), target.TempPath, m.Fps, maxWidth, out var unsupported);
            if (plans.Count == 0)
                return ToolError.Make("ENCODE_UNSUPPORTED", $"Cannot encode {format}: {unsupported}.",
                    "This looks like an app-bundled ffmpeg build. " + FfmpegCommand.InstallHint, false,
                    new Dictionary<string, object> { { "ffmpeg", ffmpeg }, { "framesDir", m.Dir } });

            var attempts = new List<object>();
            var sw = Stopwatch.StartNew();
            foreach (var plan in plans)
            {
                var failure = await RunFfmpegAsync(m, ffmpeg, plan.Arguments, target, format, timeoutSeconds);
                if (failure == null)
                    return Commit(m, session, ffmpeg, target, plan, attempts, sw.ElapsedMilliseconds, skippedUnsafe);
                // A timeout or cancel is not an encoder problem: stop here.
                if (!(failure.TryGetValue("code", out var code) && (string)code == "ENCODE_FAILED")) return failure;
                attempts.Add(new Dictionary<string, object> { { "encoder", plan.Encoder }, { "stderr", failure.TryGetValue("stderr", out var s) ? s : null } });
            }
            return ToolError.Make("ENCODE_FAILED", $"Every {format} encoder this ffmpeg offers failed ({string.Join(", ", plans.Select(p => p.Encoder))}).",
                "Hardware encoders need a matching GPU and driver; install a full ffmpeg build with libx264/libvpx. " + FfmpegCommand.InstallHint
                + (target.ReplacesExisting ? " The existing output file was left untouched." : ""), false,
                new Dictionary<string, object> { { "attempts", attempts }, { "ffmpeg", ffmpeg } });
        }

        /// <summary>ffmpeg succeeded: move the temp file into place, record the encode in the manifest, describe it.</summary>
        private static object Commit(RecordingManifest m, RecordingSession session, string ffmpeg, EncodeTarget target,
            FfmpegCommand.EncodeCandidate plan, List<object> attempts, long elapsedMs, int skippedUnsafe)
        {
            try { RecordingEncode.CommitTempFile(target.TempPath, target.Output); }
            catch (Exception ex)
            {
                RecordingEncode.TryDelete(target.TempPath);
                return ToolError.Make("ENCODE_FAILED", $"ffmpeg succeeded but the video could not be moved to '{target.Output}': {ex.Message}",
                    "Any existing file there was left in place; check it is not open in another program, or pick another outputPath.", true);
            }

            var bytes = new FileInfo(target.Output).Length;
            RecordingEncode.RecordEncode(m, new Dictionary<string, object>
            {
                { "format", target.Format }, { "path", target.Output }, { "bytes", bytes }, { "at", DateTime.UtcNow.ToString("o") }
            });
            try
            {
                if (session != null) session.PersistManifest();
                else RecordingIndex.SaveManifest(m);
            }
            catch { }

            var d = new Dictionary<string, object>
            {
                { "recordingId", m.Id },
                { "encoded", target.Format },
                { "path", target.Output },
                { "bytes", bytes },
                { "frames", (long)m.Frames.Count },
                { "encoder", plan.Encoder },
                { "muxer", target.Muxer },
                { "timing", plan.InputMode == "concat"
                    ? "real time: per-frame durations from the recorded timestamps (frames.ffconcat), resampled to a constant output rate"
                    : "constant frame rate at the recording's fps (this ffmpeg has no concat demuxer, so skipped capture slots are not stretched)" },
                { "elapsedMs", elapsedMs },
                { "ffmpeg", ffmpeg }
            };
            if (target.ReplacesExisting) d["replaced"] = true;
            if (!string.IsNullOrEmpty(target.Note)) d["note"] = target.Note;
            if (skippedUnsafe > 0) d["skippedUnsafeFrames"] = (long)skippedUnsafe;
            if (attempts.Count > 0) d["failedAttempts"] = attempts;
            return d;
        }

        /// <summary>Run one ffmpeg attempt into target.TempPath. Null on success; otherwise the response (error or canceled). The temp file never survives a failure.</summary>
        private static async Task<Dictionary<string, object>> RunFfmpegAsync(RecordingManifest m, string ffmpeg, string arguments, EncodeTarget target, string format, double timeoutSeconds)
        {
            var ct = McpCancellation.Token;
            var stderr = new Queue<string>();
            var sw = Stopwatch.StartNew();
            RecordingEncode.TryDelete(target.TempPath);
            Process proc;
            try
            {
                proc = new Process
                {
                    StartInfo = new ProcessStartInfo(ffmpeg, arguments)
                    {
                        UseShellExecute = false,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true,
                        WorkingDirectory = m.Dir,
                    },
                    EnableRaisingEvents = true
                };
                proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) { stderr.Enqueue(e.Data); while (stderr.Count > 30) stderr.Dequeue(); } };
                proc.OutputDataReceived += (_, __) => { };
                proc.Start();
            }
            catch (Exception ex)
            {
                return ToolError.Make("ENCODE_FAILED", $"Could not start ffmpeg ('{ffmpeg}'): {ex.Message}", FfmpegCommand.InstallHint, false);
            }

            // Tracked so a domain reload / editor quit kills it and removes the temp file.
            FfmpegProcesses.Register(proc, target.TempPath);
            try
            {
                proc.BeginErrorReadLine();
                proc.BeginOutputReadLine();
                var ticks = 0;
                while (!proc.HasExited)
                {
                    if (ct.IsCancellationRequested || sw.Elapsed.TotalSeconds > timeoutSeconds)
                    {
                        TimedProcess.KillQuietly(proc);
                        RecordingEncode.TryDelete(target.TempPath);
                        return ct.IsCancellationRequested
                            ? new Dictionary<string, object> { { "canceled", true }, { "recordingId", m.Id }, { "note", "ffmpeg was killed; no output file was written or replaced." } }
                            : ToolError.Make(ToolErrorCodes.Timeout, $"ffmpeg did not finish within {timeoutSeconds:0}s and was killed (no output file was written or replaced).", "Raise timeoutSeconds, lower maxResolution, or encode fewer frames.", true);
                    }
                    if (++ticks % 10 == 0) McpProgress.Report("record", $"encoding {m.Id} → {format}: {sw.Elapsed.TotalSeconds:0}s");
                    await Task.Delay(100);
                }
                proc.WaitForExit();
                string tail;
                lock (stderr) tail = string.Join("\n", stderr);
                if (proc.ExitCode != 0 || !File.Exists(target.TempPath))
                {
                    RecordingEncode.TryDelete(target.TempPath);
                    return ToolError.Make("ENCODE_FAILED", $"ffmpeg exited with code {proc.ExitCode}.", "Check stderr; the frames on disk and any existing output file are unaffected.", false,
                        new Dictionary<string, object> { { "stderr", tail }, { "arguments", arguments } });
                }
                return null;
            }
            catch (Exception ex)
            {
                TimedProcess.KillQuietly(proc);
                RecordingEncode.TryDelete(target.TempPath);
                return ToolError.Make("ENCODE_FAILED", $"ffmpeg run failed: {ex.GetType().Name}: {ex.Message}", null, false);
            }
            finally
            {
                FfmpegProcesses.Unregister(proc);
                proc.Dispose();
            }
        }

        // ─── Shared shaping ───────────────────────────────────────────

        private static RecordingSession ResolveActive(Dictionary<string, object> args, out Dictionary<string, object> error)
        {
            error = null;
            var id = ToolRegistry.GetString(args, "recordingId", "");
            if (id.Length > 0)
            {
                var s = RecordingRegistry.Find(id);
                if (s == null) error = RecordingIndex.Load(id) != null
                    ? ToolError.Make("RECORDING_NOT_ACTIVE", $"Recording '{id}' is finished (from an earlier editor session or domain).", "Use status/stop to read it, or start a new recording.", false)
                    : NotFound(id);
                return s;
            }
            var active = RecordingRegistry.Active;
            if (active.Count == 1) return active[0];
            error = ToolError.InvalidArgs(active.Count == 0
                    ? "No recording is active; pass recordingId."
                    : $"{active.Count} recordings are active; pass recordingId.",
                null, active.Count == 0 ? "record {action:\"list\"} shows the known recordings." : "Active: " + string.Join(", ", active.Select(a => a.Id)));
            return null;
        }

        private static Dictionary<string, object> NotFound(string id) =>
            ToolError.NotFound($"Recording '{id}'", null, "record {action:\"list\"} shows the known recordings (default-dir recordings live in Temp/ and vanish when the editor closes).");

        private static Dictionary<string, object> Describe(RecordingManifest m, RecordingSession live, int offset, int limit, bool inline, int inlineMaxResolution)
        {
            var d = new Dictionary<string, object>
            {
                { "recordingId", m.Id },
                { "state", m.State },
                { "source", m.Source },
                { "frameFormat", m.FrameFormat },
                { "width", (long)m.Width },
                { "height", (long)m.Height },
                { "fpsRequested", m.Fps },
                { "effectiveFps", Math.Round(m.EffectiveFps, 2) },
                { "durationSec", Math.Round(m.DurationSec, 3) },
                { "frames", (long)m.Frames.Count },
                { "limits", new Dictionary<string, object> { { "maxFrames", (long)m.MaxFrames }, { "maxSeconds", m.MaxSeconds } } },
                { "outputDir", m.Dir },
                { "framePattern", RecordingPaths.FramePattern(m.FrameFormat) },
                { "manifest", Path.Combine(m.Dir ?? "", RecordingPaths.ManifestName) },
                { "stats", m.Stats },
                { "marks", m.Marks.Select(k => (object)RecordingManifest.MarkToDict(k)).ToList() },
            };
            if (!string.IsNullOrEmpty(m.Camera)) d["camera"] = m.Camera;
            if (!string.IsNullOrEmpty(m.StopReason)) d["stopReason"] = m.StopReason;
            if (!string.IsNullOrEmpty(m.CaptureHook)) d["captureHook"] = m.CaptureHook;
            if (!string.IsNullOrEmpty(m.ScreenStrategy)) d["screenStrategy"] = m.ScreenStrategy;
            if (!string.IsNullOrEmpty(m.Readback)) d["readback"] = m.Readback;
            if (!string.IsNullOrEmpty(m.LastError)) d["lastError"] = m.LastError;
            if (m.ContactSheet != null) d["contactSheet"] = m.ContactSheet;
            if (m.Encodes.Count > 0) d["encodes"] = m.Encodes;
            if (live != null && live.IsActive) d["elapsedSec"] = Math.Round(live.ElapsedSec, 3);

            if (limit > 0)
            {
                var page = m.Frames.Skip(offset).Take(limit).Select(f =>
                {
                    var row = new Dictionary<string, object>
                    {
                        { "index", (long)f.Index }, { "path", Path.Combine(m.Dir ?? "", f.File) }, { "t", Math.Round(f.T, 4) }, { "frame", f.GameFrame }
                    };
                    var labels = m.Marks.Where(k => k.FrameIndex == f.Index).Select(k => (object)k.Label).ToList();
                    if (labels.Count > 0) row["marks"] = labels;
                    return (object)row;
                }).ToList();
                d["framePaths"] = new Dictionary<string, object>
                {
                    { "offset", (long)offset }, { "limit", (long)limit }, { "total", (long)m.Frames.Count }, { "items", page },
                    { "more", offset + page.Count < m.Frames.Count }
                };
            }

            if (inline && m.ContactSheet != null && m.ContactSheet.TryGetValue("path", out var sp) && sp != null && File.Exists(sp.ToString()))
            {
                var img = RecordingArtifacts.InlineSheet(sp.ToString(), inlineMaxResolution <= 0 ? 0 : inlineMaxResolution);
                if (img != null) foreach (var kv in img) d[kv.Key] = kv.Value;
            }
            return d;
        }
    }

    /// <summary>Outcome of <see cref="TimedProcess.Run"/>.</summary>
    internal struct TimedProcessResult
    {
        public bool Started;
        public int ProcessId;
        public bool TimedOut;
        public int ExitCode;
        public string Stdout;
        public string Stderr;
        public string Error;
        public long ElapsedMs;

        /// <summary>Ran to exit within the timeout and both streams were read.</summary>
        public bool Completed => Started && !TimedOut && Error == null;
    }

    /// <summary>Run a short helper process with a REAL timeout (stdout/stderr read asynchronously; killed when it overruns).</summary>
    internal static class TimedProcess
    {
        public static TimedProcessResult Run(string exe, string arguments, int timeoutMs)
        {
            var r = new TimedProcessResult();
            var sw = Stopwatch.StartNew();
            Process p = null;
            try
            {
                p = new Process
                {
                    StartInfo = new ProcessStartInfo(exe, arguments ?? "")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        CreateNoWindow = true,
                    }
                };
                p.Start();
                r.Started = true;
                try { r.ProcessId = p.Id; } catch { }
                FfmpegProcesses.Register(p, null);
                try { p.StandardInput.Close(); } catch { } // never wait on a prompt
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                Observe(stdout);
                Observe(stderr);
                if (!p.WaitForExit(Math.Max(0, timeoutMs)))
                {
                    r.TimedOut = true;
                    KillQuietly(p);
                    return r;
                }
                // Exited: the pipes close at once unless a grandchild still holds them.
                var left = Math.Max(1000, timeoutMs - (int)sw.ElapsedMilliseconds);
                if (!Task.WaitAll(new Task[] { stdout, stderr }, left))
                {
                    r.TimedOut = true;
                    return r;
                }
                r.ExitCode = p.ExitCode;
                r.Stdout = stdout.Result;
                r.Stderr = stderr.Result;
            }
            catch (Exception ex)
            {
                r.Error = ex.GetType().Name + ": " + ex.Message;
                if (p != null && r.Started) KillQuietly(p);
            }
            finally
            {
                if (p != null)
                {
                    FfmpegProcesses.Unregister(p);
                    try { p.Dispose(); } catch { }
                }
                r.ElapsedMs = sw.ElapsedMilliseconds;
            }
            return r;
        }

        /// <summary>Kill (if still running) and give it up to 2 s to go away so its files are released.</summary>
        public static void KillQuietly(Process p)
        {
            if (p == null) return;
            try
            {
                if (!p.HasExited)
                {
                    p.Kill();
                    p.WaitForExit(2000);
                }
            }
            catch { /* already gone / never started */ }
        }

        // Reads left pending on a killed or disposed process fault later; observe them so
        // they never surface as UnobservedTaskException noise.
        private static void Observe(Task t) =>
            t.ContinueWith(x => { _ = x.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    /// <summary>
    /// Every ffmpeg process the `record` tool spawned (encodes and capability
    /// probes). Killed on domain reload and editor quit — an orphaned ffmpeg
    /// would keep burning CPU and hold its (temp) output open; the temp output
    /// of a killed encode is removed.
    /// </summary>
    [InitializeOnLoad]
    internal static class FfmpegProcesses
    {
        private static readonly Dictionary<Process, string> s_Running = new Dictionary<Process, string>();

        static FfmpegProcesses()
        {
            AssemblyReloadEvents.beforeAssemblyReload += () => KillAll("domain reload");
            EditorApplication.quitting += () => KillAll("editor quit");
        }

        public static int Count { get { lock (s_Running) return s_Running.Count; } }

        /// <summary>Track <paramref name="p"/>; <paramref name="cleanupPath"/> (may be null) is deleted if it gets killed.</summary>
        public static void Register(Process p, string cleanupPath)
        {
            if (p == null) return;
            lock (s_Running) s_Running[p] = cleanupPath;
        }

        public static void Unregister(Process p)
        {
            if (p == null) return;
            lock (s_Running) s_Running.Remove(p);
        }

        /// <summary>Kill every tracked process that is still running; returns how many were killed.</summary>
        public static int KillAll(string reason)
        {
            List<KeyValuePair<Process, string>> running;
            lock (s_Running)
            {
                running = s_Running.ToList();
                s_Running.Clear();
            }
            var killed = 0;
            foreach (var kv in running)
            {
                try
                {
                    if (!kv.Key.HasExited)
                    {
                        TimedProcess.KillQuietly(kv.Key);
                        killed++;
                    }
                }
                catch { }
                RecordingEncode.TryDelete(kv.Value);
            }
            if (killed > 0) UnityEngine.Debug.Log($"[UnityMCP] record: killed {killed} ffmpeg process(es) on {reason}.");
            return killed;
        }
    }
}

#endif
