// RecordingSafetyTests — regression tests for the `record` review fixes:
// ffmpeg listing parsing on REAL output (-filters has no "--" separator),
// the encode target rules (temp file + move, overwrite / confirm, muxer from
// format), path confinement for delete and the ffconcat list, the byte cap on
// in-flight frames, the probe timeout + process registry, and finalize-timeout
// shutdown of the writer threads.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

using NUnit.Framework;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP.Tests
{
    public class RecordingSafetyTests
    {
        // ─── Fixtures: real ffmpeg listing output ────────────────────────

        // Verbatim (trimmed) `ffmpeg -hide_banner -filters` of the app-bundled
        // SteelSeries GG build ("ffmpeg version gg-93.0.0", --enable-small): CRLF
        // line ends, a 3-char legend but 2-char flag columns, and NO "--"
        // separator line — the old parser waited for one and found nothing.
        private static readonly string SteelSeriesFilters = string.Join("\r\n", new[]
        {
            "Filters:",
            "  T.. = Timeline support",
            "  .S. = Slice threading",
            "  A = Audio input/output",
            "  V = Video input/output",
            "  N = Dynamic number and/or type of input/output",
            "  | = Source or sink filter",
            " .. aformat           A->A       (null)",
            " T. alimiter          A->A       (null)",
            " .. asplit            A->N       (null)",
            " T. volume            A->A       (null)",
            " .. crop              V->V       (null)",
            " TS fade              V->V       (null)",
            " .. format            V->V       (null)",
            " .. fps               V->V       (null)",
            " TS overlay           VV->V      (null)",
            " .. pad               V->V       (null)",
            " .. scale             V->V       (null)",
            " .. setsar            V->V       (null)",
            " .S transpose         V->V       (null)",
            " .. color             |->V       (null)",
            " .. concat            N->N       (null)",
            " .. buffer            |->V       (null)",
            " .. buffersink        V->|       (null)",
            ""
        });

        // Upstream ffmpeg 6/7 `-filters` layout (3-char flags, descriptions, no
        // separator either) with the gif palette filters a full build has.
        private static readonly string UpstreamFilters = string.Join("\n", new[]
        {
            "Filters:",
            "  T.. = Timeline support",
            "  .S. = Slice threading",
            "  ..C = Command support",
            "  A = Audio input/output",
            "  V = Video input/output",
            "  N = Dynamic number and/or type of input/output",
            "  | = Source or sink filter",
            " ... abench            A->A       Benchmark part of a filtergraph.",
            " TSC colorbalance      V->V       Adjust the color balance.",
            " ... format            V->V       Convert the input video to one of the specified pixel formats.",
            " ..C fps               V->V       Force constant framerate.",
            " T.C hue               V->V       Adjust the hue and saturation of the input video.",
            " ... pad               V->V       Pad the input video.",
            " ... palettegen        V->V       Find the optimal palette for a given stream.",
            " ... paletteuse        VV->V      Use a palette to downsample an input video stream.",
            " ..C scale             V->V       Scale the input video size and/or convert the image format.",
            " ... split             V->N       Pass on the input to N video outputs.",
            " ... buffer            |->V       Buffer video frames, and make them accessible to the filterchain.",
            " ... buffersink        V->|       Buffer video frames, and make them available to the end of the filter graph.",
            ""
        });

        // Verbatim -encoders / -muxers / -demuxers of the same SteelSeries build.
        private static readonly string SteelSeriesEncoders = string.Join("\r\n", new[]
        {
            "Encoders:",
            " V..... = Video",
            " A..... = Audio",
            " S..... = Subtitle",
            " .F.... = Frame-level multithreading",
            " ..S... = Slice-level multithreading",
            " ...X.. = Codec is experimental",
            " ....B. = Supports draw_horiz_band",
            " .....D = Supports direct rendering method 1",
            " ------",
            " V....D h264_amf              (codec h264)",
            " V....D h264_nvenc            (codec h264)",
            " V..... h264_qsv              (codec h264)",
            " VFS..D mjpeg                ",
            " VF...D png                  ",
            " V..... wrapped_avframe      ",
            " A....D aac                  ",
            ""
        });

        private static readonly string SteelSeriesMuxers = string.Join("\r\n", new[]
        {
            "Formats:",
            " D.. = Demuxing supported",
            " .E. = Muxing supported",
            " ..d = Is a device",
            " ---",
            "  E  ffmetadata       ",
            "  E  image2           ",
            "  E  mov              ",
            "  E  mp4              ",
            "  E  null             ",
            ""
        });

        private static readonly string SteelSeriesDemuxers = string.Join("\r\n", new[]
        {
            "Formats:",
            " D.. = Demuxing supported",
            " .E. = Muxing supported",
            " ..d = Is a device",
            " ---",
            " D   ffmetadata       ",
            " D   gif              ",
            " D   image2           ",
            " D d lavfi            ",
            " D   mov,mp4,m4a,3gp,3g2,mj2  ",
            ""
        });

        private static FfmpegCaps SteelSeriesCaps()
        {
            var caps = new FfmpegCaps();
            caps.Encoders.UnionWith(FfmpegCommand.ParseListing(SteelSeriesEncoders));
            caps.Muxers.UnionWith(FfmpegCommand.ParseListing(SteelSeriesMuxers));
            caps.Demuxers.UnionWith(FfmpegCommand.ParseListing(SteelSeriesDemuxers));
            caps.Filters.UnionWith(FfmpegCommand.ParseListing(SteelSeriesFilters));
            return caps;
        }

        // ─── Temp dir ────────────────────────────────────────────────────

        private string _tmp;

        [SetUp]
        public void SetUp()
        {
            _tmp = Path.Combine(Path.GetTempPath(), "umcp-recsafe-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_tmp);
        }

        [TearDown]
        public void TearDown()
        {
            RecordingSession.TestBeforeEncodeHook = null;
            try { if (Directory.Exists(_tmp)) Directory.Delete(_tmp, true); } catch { }
        }

        private static Dictionary<string, object> A(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        private static RecordingManifest Manifest(string dir, int frames)
        {
            var m = new RecordingManifest { Id = "rec-safety-" + Guid.NewGuid().ToString("N").Substring(0, 6), Dir = dir, Source = "camera", Width = 64, Height = 36, Fps = 10, State = RecordingStates.Completed };
            for (var i = 0; i < frames; i++)
                m.Frames.Add(new RecordedFrame { Index = i, File = RecordingPaths.FrameFileName(i, "png"), T = i * 0.1 });
            return m;
        }

        // ─── ffmpeg listing parser ───────────────────────────────────────

        [Test]
        public void ParseListing_RealSteelSeriesFilters_NoSeparator()
        {
            var f = FfmpegCommand.ParseListing(SteelSeriesFilters);
            foreach (var name in new[] { "scale", "pad", "fps", "format", "crop", "overlay", "transpose", "buffersink", "concat" })
                Assert.IsTrue(f.Contains(name), $"'{name}' parsed from the real -filters output");
            Assert.AreEqual(17, f.Count, "one name per data line: " + string.Join(",", f));
            foreach (var junk in new[] { "=", "Timeline", "Filters:", "A->A", "V->V", "|", "(null)" })
                Assert.IsFalse(f.Contains(junk), $"legend/column text '{junk}' is not a filter");
        }

        [Test]
        public void ParseListing_UpstreamFilters_FindsPaletteFilters()
        {
            var f = FfmpegCommand.ParseListing(UpstreamFilters);
            foreach (var name in new[] { "scale", "pad", "palettegen", "paletteuse", "split", "fps", "format", "colorbalance", "buffersink" })
                Assert.IsTrue(f.Contains(name), name);
            Assert.AreEqual(12, f.Count, string.Join(",", f));
            Assert.IsFalse(f.Contains("Benchmark") || f.Contains("Command") || f.Contains("support"));
        }

        [Test]
        public void ParseListing_RealEncodersMuxersDemuxers()
        {
            var enc = FfmpegCommand.ParseListing(SteelSeriesEncoders);
            CollectionAssert.AreEquivalent(new[] { "h264_amf", "h264_nvenc", "h264_qsv", "mjpeg", "png", "wrapped_avframe", "aac" }, enc.ToArray());

            var mux = FfmpegCommand.ParseListing(SteelSeriesMuxers);
            CollectionAssert.AreEquivalent(new[] { "ffmetadata", "image2", "mov", "mp4", "null" }, mux.ToArray(), "' E ' flag column with spaces");

            var demux = FfmpegCommand.ParseListing(SteelSeriesDemuxers);
            Assert.IsTrue(demux.Contains("lavfi"), "'D d lavfi': the device flag is part of the flag column, not the name");
            Assert.IsFalse(demux.Contains("d"));
            Assert.IsTrue(demux.Contains("mov") && demux.Contains("mp4") && demux.Contains("mj2"), "comma aliases");
            Assert.IsTrue(demux.Contains("image2") && demux.Contains("gif"));
            Assert.IsFalse(demux.Contains("concat"), "this build has no concat demuxer");
        }

        [Test]
        public void Plan_RealSteelSeriesCaps_UsesFiltersAndExplicitMuxer()
        {
            var caps = SteelSeriesCaps();
            var plans = FfmpegCommand.Plan("mp4", caps, "frames.ffconcat", "frame_%06d.png", "C:/r/.encode-x.mp4.part", 10, 640, out var why);
            Assert.IsNull(why);
            CollectionAssert.AreEqual(new[] { "h264_nvenc", "h264_qsv", "h264_amf" }, plans.Select(p => p.Encoder).ToArray());
            var a = plans[0].Arguments;
            Assert.AreEqual("image2", plans[0].InputMode, "no concat demuxer in this build");
            StringAssert.Contains("pad=ceil(iw/2)*2:ceil(ih/2)*2", a, "odd frame sizes are padded for H.264 (pad filter recognised)");
            StringAssert.Contains("scale='min(640,iw)'", a, "maxResolution honoured (scale filter recognised)");
            StringAssert.Contains("format=yuv420p", a, "format filter recognised");
            StringAssert.Contains("fps=10", a);
            StringAssert.Contains(" -f mp4 \"C:/r/.encode-x.mp4.part\"", a, "muxer from format, so a .part temp name works");

            Assert.AreEqual(0, FfmpegCommand.Plan("gif", caps, "c", "frame_%06d.png", "o", 10, 0, out var gifWhy).Count);
            StringAssert.Contains("muxer", gifWhy, "this build has no gif muxer");
        }

        [Test]
        public void EncoderReport_RealSteelSeriesCaps_SaysWhatThisBuildCanEncode()
        {
            var formats = EncoderReport.Build(SteelSeriesCaps());
            var mp4 = (Dictionary<string, object>)formats["mp4"];
            Assert.AreEqual(true, mp4["usable"]);
            CollectionAssert.AreEqual(new object[] { "h264_nvenc", "h264_qsv", "h264_amf" }, (List<object>)mp4["encoders"]);
            Assert.AreEqual("image2", mp4["inputMode"]);
            Assert.AreEqual("constant-fps", mp4["timing"], "no concat demuxer: skipped capture slots are not stretched");
            Assert.IsFalse(mp4.ContainsKey("assumed"));
            var gif = (Dictionary<string, object>)formats["gif"];
            Assert.AreEqual(false, gif["usable"]);
            StringAssert.Contains("muxer", (string)gif["unsupported"]);
            Assert.IsTrue(formats.ContainsKey("webm"));
        }

        [Test]
        public void EncoderReport_FailedProbe_IsMarkedAssumed_NotVerified()
        {
            foreach (var kv in EncoderReport.Build(null))
            {
                var f = (Dictionary<string, object>)kv.Value;
                Assert.AreEqual(true, f["assumed"], kv.Key + ": a failed probe proves nothing");
                Assert.AreEqual(true, f["usable"], kv.Key);
            }
            foreach (var kv in EncoderReport.NoFfmpeg())
                Assert.AreEqual(false, ((Dictionary<string, object>)kv.Value)["usable"], kv.Key);
        }

        [Test]
        public void Encode_NeverRunsAnFfmpegPathFromADiskLoadedManifest()
        {
            // recording.json lives in a caller-chosen directory; an executable path in it must never be used.
            var dir = Path.Combine(_tmp, "crafted");
            Directory.CreateDirectory(dir);
            var m = Manifest(dir, 1);
            var json = MiniJSON.Serialize(m.ToDict());
            var crafted = json.Substring(0, json.Length - 1) + ",\"ffmpegPath\":\"C:/Windows/System32/calc.exe\"}";
            var loaded = RecordingManifest.FromDict((Dictionary<string, object>)MiniJSON.Deserialize(crafted));
            Assert.IsNotNull(loaded);
            Assert.IsFalse(typeof(RecordingManifest).GetFields().Any(f => f.Name.IndexOf("ffmpeg", StringComparison.OrdinalIgnoreCase) >= 0)
                           || typeof(RecordingManifest).GetProperties().Any(p => p.Name.IndexOf("ffmpeg", StringComparison.OrdinalIgnoreCase) >= 0),
                "the manifest has no executable path to carry");
            Assert.IsTrue(RecordingOptions.TryParse(A("source", "camera", "ffmpegPath", "C:/Windows/System32/calc.exe"), false, out var options, out var perr), perr?["error"]?.ToString());
            var session = new RecordingSession("rec-crafted", dir, false, options, _tmp);
            Assert.IsNull(session.FfmpegPath, "a session's encoder path only ever comes from record start's own lookup");
        }

        [Test]
        public void Plan_GifUsesPaletteWhenFiltersParsed()
        {
            var caps = new FfmpegCaps();
            caps.Demuxers.UnionWith(new[] { "concat", "image2" });
            caps.Muxers.UnionWith(new[] { "gif", "webm" });
            caps.Encoders.UnionWith(new[] { "gif", "libvpx-vp9" });
            caps.Filters.UnionWith(FfmpegCommand.ParseListing(UpstreamFilters));
            var gif = FfmpegCommand.Plan("gif", caps, "c.ffconcat", "frame_%06d.png", "tmp.part", 10, 480, out _)[0].Arguments;
            StringAssert.Contains("palettegen", gif);
            StringAssert.Contains("paletteuse", gif);
            StringAssert.Contains("min(480,iw)", gif);
            StringAssert.Contains(" -f gif \"tmp.part\"", gif);
            var webm = FfmpegCommand.Plan("webm", caps, "c.ffconcat", "frame_%06d.png", "tmp.part", 10, 0, out _)[0].Arguments;
            StringAssert.Contains(" -f webm \"tmp.part\"", webm);
        }

        [Test]
        public void MuxerFor_FollowsFormat()
        {
            Assert.AreEqual("mp4", FfmpegCommand.MuxerFor("mp4"));
            Assert.AreEqual("webm", FfmpegCommand.MuxerFor("WEBM"));
            Assert.AreEqual("gif", FfmpegCommand.MuxerFor("gif"));
            Assert.Throws<ArgumentException>(() => FfmpegCommand.MuxerFor("avi"));
        }

        // ─── Encode target rules ─────────────────────────────────────────

        private Dictionary<string, object> PlanFor(RecordingManifest m, string format, string output, bool overwrite, bool confirm,
            HashSet<string> files, out EncodeTarget target, HashSet<string> dirs = null)
        {
            var project = Path.Combine(_tmp, "Proj");
            return RecordingEncode.BuildEncodePlan(m, format, output, overwrite, confirm, project,
                p => files.Contains(Path.GetFullPath(p)), p => dirs != null && dirs.Contains(Path.GetFullPath(p)), out target);
        }

        [Test]
        public void EncodePlan_DefaultTargetUsesTempFileInRecordingDir()
        {
            var dir = Path.Combine(_tmp, "rec");
            var m = Manifest(dir, 3);
            Assert.IsNull(PlanFor(m, "MP4", "", false, false, new HashSet<string>(), out var t));
            Assert.AreEqual("mp4", t.Format);
            Assert.AreEqual("mp4", t.Muxer);
            Assert.AreEqual(Path.GetFullPath(Path.Combine(dir, "recording.mp4")), t.Output);
            Assert.AreEqual(Path.GetFullPath(dir), Path.GetDirectoryName(t.TempPath), "temp file lives in the recording dir");
            StringAssert.EndsWith(".part", t.TempPath);
            Assert.AreNotEqual(t.Output, t.TempPath);
            Assert.IsFalse(t.ReplacesExisting);
        }

        [Test]
        public void EncodePlan_ExistingTargetNeedsOverwrite()
        {
            var dir = Path.Combine(_tmp, "rec");
            var m = Manifest(dir, 3);
            var outside = Path.GetFullPath(Path.Combine(_tmp, "clips", "run.mp4"));
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { outside };

            var e = PlanFor(m, "mp4", outside, false, false, files, out var t);
            Assert.IsNotNull(e);
            Assert.AreEqual("FILE_EXISTS", e["code"]);
            Assert.IsNull(t);

            Assert.IsNull(PlanFor(m, "mp4", outside, true, false, files, out t), "overwrite:true outside Assets/ is enough");
            Assert.IsTrue(t.ReplacesExisting);
            Assert.AreEqual(outside, t.Output);
        }

        [Test]
        public void EncodePlan_AssetsTargetNeedsConfirmUnlessItIsAnEarlierEncode()
        {
            var dir = Path.Combine(_tmp, "rec");
            var m = Manifest(dir, 3);
            var assetsClip = Path.GetFullPath(Path.Combine(_tmp, "Proj", "Assets", "Video", "clip.mp4"));
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { assetsClip };

            var e = PlanFor(m, "mp4", "Assets/Video/clip.mp4", true, false, files, out _);
            Assert.AreEqual(ToolErrorCodes.ConfirmRequired, e["code"], "existing user file in Assets/ needs confirm");
            Assert.AreEqual("FILE_EXISTS", PlanFor(m, "mp4", "Assets/Video/clip.mp4", false, true, files, out _)["code"], "confirm alone is not overwrite");
            Assert.IsNull(PlanFor(m, "mp4", "Assets/Video/clip.mp4", true, true, files, out var t));
            Assert.IsTrue(t.UnderAssets && t.ReplacesExisting && !t.PreviousEncode);

            // An earlier encode of this same recording (tracked in recording.json) only needs overwrite.
            m.Encodes.Add(new Dictionary<string, object> { { "format", "mp4" }, { "path", assetsClip } });
            Assert.IsNull(PlanFor(m, "mp4", "Assets/Video/clip.mp4", true, false, files, out t));
            Assert.IsTrue(t.PreviousEncode);
            Assert.AreEqual("FILE_EXISTS", PlanFor(m, "mp4", "Assets/Video/clip.mp4", false, false, files, out _)["code"], "still refused without overwrite");

            // A new file under Assets/ needs neither.
            Assert.IsNull(PlanFor(m, "mp4", "Assets/Video/new.mp4", false, false, files, out t));
            Assert.IsTrue(t.UnderAssets);
        }

        [Test]
        public void EncodePlan_RejectsBadTargets()
        {
            var dir = Path.Combine(_tmp, "rec");
            var m = Manifest(dir, 3);
            var files = new HashSet<string>();
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, PlanFor(m, "avi", "", false, false, files, out _)["code"]);
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, PlanFor(m, "mp4", Path.Combine(dir, RecordingPaths.ManifestName), true, true, files, out _)["code"], "never the manifest");
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, PlanFor(m, "mp4", Path.Combine(dir, "frame_000001.png"), true, true, files, out _)["code"], "never a frame");
            var asDir = Path.GetFullPath(Path.Combine(_tmp, "somedir"));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, PlanFor(m, "mp4", asDir, true, true, files, out _, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { asDir })["code"], "directory");
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, PlanFor(m, "mp4", "a\0b.mp4", false, false, files, out _)["code"]);

            Assert.IsNull(PlanFor(m, "gif", Path.Combine(_tmp, "clip.mp4"), false, false, files, out var t));
            Assert.AreEqual("gif", t.Muxer, "the muxer follows format, not the extension");
            StringAssert.Contains("format decides", t.Note);
        }

        [Test]
        public void CommitTempFile_ReplacesOnlyOnSuccess()
        {
            var target = Path.Combine(_tmp, "out", "clip.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.WriteAllText(target, "old");
            var temp = Path.Combine(_tmp, ".encode-1.mp4.part");

            // Failure (no temp file): the original stays, no backup is left behind.
            Assert.Catch<Exception>(() => RecordingEncode.CommitTempFile(temp, target));
            Assert.AreEqual("old", File.ReadAllText(target));
            Assert.AreEqual(1, Directory.GetFiles(Path.GetDirectoryName(target)).Length);

            File.WriteAllText(temp, "new");
            RecordingEncode.CommitTempFile(temp, target);
            Assert.AreEqual("new", File.ReadAllText(target));
            Assert.IsFalse(File.Exists(temp));
            Assert.AreEqual(1, Directory.GetFiles(Path.GetDirectoryName(target)).Length, "backup removed");

            var fresh = Path.Combine(_tmp, "out2", "a.gif");
            File.WriteAllText(temp, "gif");
            RecordingEncode.CommitTempFile(temp, fresh);
            Assert.AreEqual("gif", File.ReadAllText(fresh));
        }

        [Test]
        public void RecordEncode_ReplacesEntryForSamePath()
        {
            var m = Manifest(_tmp, 1);
            RecordingEncode.RecordEncode(m, new Dictionary<string, object> { { "path", "C:/x/a.mp4" }, { "bytes", 1L } });
            RecordingEncode.RecordEncode(m, new Dictionary<string, object> { { "path", "C:/x/b.mp4" }, { "bytes", 2L } });
            RecordingEncode.RecordEncode(m, new Dictionary<string, object> { { "path", "c:/x/A.mp4" }, { "bytes", 3L } });
            Assert.AreEqual(2, m.Encodes.Count);
        }

        [Test]
        public void Tool_EncodeRefusesExistingTargetWithoutOverwrite()
        {
            var dir = Path.Combine(_tmp, "rec");
            Directory.CreateDirectory(dir);
            var m = Manifest(dir, 2);
            foreach (var f in m.Frames) File.WriteAllBytes(Path.Combine(dir, f.File), new byte[] { 1 });
            RecordingIndex.SaveManifest(m);
            var existing = Path.Combine(dir, "recording.mp4");
            File.WriteAllText(existing, "precious");
            try
            {
                var r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "encode", "recordingId", m.Id));
                Assert.AreEqual("FILE_EXISTS", r["code"], r["error"].ToString());
                Assert.AreEqual("precious", File.ReadAllText(existing), "nothing touched before validation");
            }
            finally { RecordingIndex.Delete(m.Id); }
        }

        [Test]
        public void Tool_EncodeOfARecordingNoLongerInMemory_SaysAStartFfmpegPathIsGone()
        {
            var persisted = string.Join(";", new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }
                .Select(t => Environment.GetEnvironmentVariable("PATH", t)).Where(p => !string.IsNullOrEmpty(p)));
            if (FfmpegCommand.Resolve(null, Environment.GetEnvironmentVariable("UNITY_MCP_FFMPEG"), Environment.GetEnvironmentVariable("PATH"),
                    Application.platform == RuntimePlatform.WindowsEditor, File.Exists, extraPathEnv: persisted).Path != null)
                Assert.Ignore("ffmpeg is installed here; this checks the not-found answer.");
            var dir = Path.Combine(_tmp, "rec");
            Directory.CreateDirectory(dir);
            var m = Manifest(dir, 2);
            foreach (var f in m.Frames) File.WriteAllBytes(Path.Combine(dir, f.File), new byte[] { 1 });
            RecordingIndex.SaveManifest(m);   // on disk only, as after a domain reload
            try
            {
                var r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "encode", "recordingId", m.Id));
                Assert.AreEqual("FFMPEG_NOT_FOUND", r["code"], r["error"].ToString());
                var data = r.TryGetValue("data", out var d) && d is Dictionary<string, object> dd ? dd : r;
                StringAssert.Contains("pass ffmpegPath to encode", (string)data["note"]);
            }
            finally { RecordingIndex.Delete(m.Id); }
        }

        [Test]
        public void Tool_RecordIsAnnotatedDestructive()
        {
            var method = typeof(RecordTools).GetMethod("Record", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(method);
            var attr = method.GetCustomAttribute<MCPToolAttribute>();
            Assert.IsTrue(attr.DestructiveSet && attr.Destructive);
            Assert.IsTrue(method.GetCustomAttributes<MCPParamAttribute>().Any(p => p.Name == "overwrite"));
        }

        // ─── Path confinement ────────────────────────────────────────────

        [Test]
        public void ResolveInside_RejectsEscapes()
        {
            var dir = Path.Combine(_tmp, "rec");
            Assert.AreEqual(Path.GetFullPath(Path.Combine(dir, "frame_000001.png")), RecordingPaths.ResolveInside(dir, "frame_000001.png"));
            foreach (var bad in new[] { "..\\evil.txt", "../evil.txt", "..", ".", "", " ", "sub\\x.png", "sub/x.png",
                         Path.Combine(_tmp, "victim.txt"), "C:\\Windows\\win.ini", "/etc/passwd", "a\nb.png", "a\rfile 'x'.png", "x.png:ads" })
                Assert.IsNull(RecordingPaths.ResolveInside(dir, bad), $"'{bad.Replace("\n", "\\n").Replace("\r", "\\r")}' must not resolve");
        }

        [Test]
        public void OwnedFiles_ConfinesManifestNamesToTheRecordingDir()
        {
            var dir = Path.Combine(_tmp, "rec");
            var m = Manifest(dir, 2);
            var victim = Path.Combine(_tmp, "victim.txt");
            m.Frames.Add(new RecordedFrame { Index = 2, File = "..\\victim.txt" });
            m.Frames.Add(new RecordedFrame { Index = 3, File = "../victim.txt" });
            m.Frames.Add(new RecordedFrame { Index = 4, File = victim });
            m.Encodes.Add(new Dictionary<string, object> { { "path", victim } });
            m.Encodes.Add(new Dictionary<string, object> { { "path", Path.Combine(dir, "recording.mp4") } });

            var owned = RecordingPaths.OwnedFiles(m, new[] { "frame_000009.png", "..\\x.png" }, out var rejected);
            Assert.AreEqual(4, rejected, "three frame names + one globbed name escape the dir");
            var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
            Assert.IsTrue(owned.All(p => p.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(p) == Path.GetFullPath(dir)), string.Join("\n", owned));
            CollectionAssert.Contains(owned, Path.GetFullPath(Path.Combine(dir, "frame_000001.png")));
            CollectionAssert.Contains(owned, Path.GetFullPath(Path.Combine(dir, "frame_000009.png")));
            CollectionAssert.Contains(owned, Path.GetFullPath(Path.Combine(dir, RecordingPaths.ManifestName)));
            CollectionAssert.Contains(owned, Path.GetFullPath(Path.Combine(dir, "recording.mp4")));
            Assert.IsFalse(owned.Any(p => p.EndsWith("victim.txt", StringComparison.OrdinalIgnoreCase)));
        }

        [Test]
        public void Tool_DeleteNeverFollowsNamesOutsideTheRecordingDir()
        {
            var dir = Path.Combine(_tmp, "rec");
            Directory.CreateDirectory(dir);
            var victim = Path.Combine(_tmp, "victim.txt");
            File.WriteAllText(victim, "keep me");
            var m = Manifest(dir, 2);
            foreach (var f in m.Frames) File.WriteAllBytes(Path.Combine(dir, f.File), new byte[] { 1 });
            m.Frames.Add(new RecordedFrame { Index = 2, File = "..\\victim.txt" });
            m.Frames.Add(new RecordedFrame { Index = 3, File = victim });
            RecordingIndex.SaveManifest(m);
            try
            {
                var r = (Dictionary<string, object>)ToolRegistry.Execute("record", A("action", "delete", "recordingId", m.Id, "confirm", true));
                Assert.IsFalse(ToolError.IsError(r, out _), r.ContainsKey("error") ? r["error"].ToString() : "");
                Assert.IsTrue(File.Exists(victim), "file outside the recording dir survived");
                Assert.AreEqual("keep me", File.ReadAllText(victim));
                Assert.IsFalse(File.Exists(Path.Combine(dir, "frame_000000.png")), "the recording's own frames were deleted");
            }
            finally { RecordingIndex.Delete(m.Id); }
        }

        [Test]
        public void ConcatList_SkipsEntriesEscapingTheDir()
        {
            var frames = new List<RecordedFrame>
            {
                new RecordedFrame { Index = 0, File = "frame_000000.png", T = 0 },
                new RecordedFrame { Index = 1, File = "..\\outside.png", T = 0.1 },
                new RecordedFrame { Index = 2, File = "C:\\abs\\x.png", T = 0.2 },
                new RecordedFrame { Index = 3, File = "a.png'\nfile 'C:/evil.png", T = 0.3 },
                new RecordedFrame { Index = 4, File = "frame_000004.png", T = 0.5 },
            };
            var list = FfmpegCommand.BuildConcatList(frames, 10, out var skipped);
            Assert.AreEqual(3, skipped);
            var lines = list.Split('\n').Where(l => l.Length > 0).ToList();
            CollectionAssert.AreEqual(new[]
            {
                "ffconcat version 1.0",
                "file 'frame_000000.png'", "duration 0.5",
                "file 'frame_000004.png'", "duration 0.1",
                "file 'frame_000004.png'"
            }, lines);
        }

        [Test]
        public void Manifest_FrameFormatIsNormalised()
        {
            var d = Manifest(_tmp, 1).ToDict();
            d["frameFormat"] = "png\" -i \"C:/x";
            Assert.AreEqual("png", RecordingManifest.FromDict(d).FrameFormat);
            d["frameFormat"] = "JPG";
            Assert.AreEqual("jpg", RecordingManifest.FromDict(d).FrameFormat);
        }

        // ─── Memory cap ──────────────────────────────────────────────────

        [Test]
        public void Admit_CapsBytesInFlight()
        {
            const long frame = 4096L * 2304 * 4; // ~37.7 MB
            Assert.AreEqual(RecordingSession.AdmitResult.Admit, RecordingSession.Admit(0, 0, 0, frame));
            Assert.AreEqual(RecordingSession.AdmitResult.Admit, RecordingSession.Admit(0, 0, 0, RecordingSession.MaxBytesInFlight * 2), "a single frame is always admitted");
            Assert.AreEqual(RecordingSession.AdmitResult.Admit, RecordingSession.Admit(2, 4, 6 * frame, frame), "7 x 37.7 MB fits 256 MiB");
            Assert.AreEqual(RecordingSession.AdmitResult.MemoryCap, RecordingSession.Admit(2, 5, 7 * frame, frame), "the 8th large frame exceeds the byte cap");
            Assert.AreEqual(RecordingSession.AdmitResult.Backpressure, RecordingSession.Admit(RecordingSession.MaxReadbacksInFlight, 0, 0, frame));
            Assert.AreEqual(RecordingSession.AdmitResult.Backpressure, RecordingSession.Admit(0, RecordingSession.MaxWriteQueue, 0, frame));
            const long small = 960L * 540 * 4;
            Assert.AreEqual(RecordingSession.AdmitResult.Admit, RecordingSession.Admit(5, 31, 36 * small, small), "default-size frames are bounded by the counts, not the bytes");
        }

        // ─── Processes: probe timeout + registry ─────────────────────────

        private static string Ping()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("Windows-only process test.");
            var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
            if (!File.Exists(ping)) Assert.Ignore("ping.exe not found.");
            return ping;
        }

        private static bool IsRunning(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid)) return !p.HasExited;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        [Test]
        public void TimedProcess_KillsAProcessThatOverrunsTheTimeout()
        {
            var ping = Ping();
            var sw = Stopwatch.StartNew();
            var r = TimedProcess.Run(ping, "-n 30 127.0.0.1", 1000);
            sw.Stop();
            Assert.IsTrue(r.Started);
            Assert.IsTrue(r.TimedOut, "30 s ping must hit the 1 s timeout");
            Assert.IsFalse(r.Completed);
            Assert.Less(sw.ElapsedMilliseconds, 6000, "returns at the timeout, not when the process ends");
            Assert.Greater(r.ProcessId, 0);
            Assert.IsFalse(IsRunning(r.ProcessId), "the overrunning process was killed");
            Assert.AreEqual(0, FfmpegProcesses.Count, "unregistered after the run");
        }

        [Test]
        public void TimedProcess_ReadsOutputOfAQuickProcess()
        {
            Ping();
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var r = TimedProcess.Run(cmd, "/c echo recording-probe-ok", 10000);
            Assert.IsTrue(r.Completed, r.Error);
            Assert.AreEqual(0, r.ExitCode);
            StringAssert.Contains("recording-probe-ok", r.Stdout);

            var missing = TimedProcess.Run(Path.Combine(_tmp, "no-such-ffmpeg.exe"), "-filters", 1000);
            Assert.IsFalse(missing.Started);
            Assert.IsNotNull(missing.Error);
        }

        [Test]
        public void FfmpegProcesses_KillAllKillsTrackedProcessesAndRemovesTempOutput()
        {
            var ping = Ping();
            var temp = Path.Combine(_tmp, ".encode-test.mp4.part");
            File.WriteAllText(temp, "partial");
            var p = Process.Start(new ProcessStartInfo(ping, "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true });
            try
            {
                FfmpegProcesses.Register(p, temp);
                Assert.AreEqual(1, FfmpegProcesses.KillAll("test"));
                Assert.IsTrue(p.WaitForExit(5000));
                Assert.IsFalse(File.Exists(temp), "temp output of a killed encode is removed");
                Assert.AreEqual(0, FfmpegProcesses.Count);
            }
            finally
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
                FfmpegProcesses.Unregister(p);
                p.Dispose();
            }
        }

        [Test]
        public void RealFfmpeg_FiltersListingParses()
        {
            var ffmpeg = FfmpegCommand.Find(null, Environment.GetEnvironmentVariable("UNITY_MCP_FFMPEG"), Environment.GetEnvironmentVariable("PATH"),
                Application.platform == RuntimePlatform.WindowsEditor, File.Exists);
            if (ffmpeg == null) Assert.Ignore("ffmpeg not on PATH / UNITY_MCP_FFMPEG.");
            var r = TimedProcess.Run(ffmpeg, "-hide_banner -filters", 15000);
            Assert.IsTrue(r.Completed, r.Error ?? "timed out");
            var filters = FfmpegCommand.ParseListing(r.Stdout);
            Assert.IsTrue(filters.Contains("scale"), "scale in the live -filters listing: " + string.Join(",", filters.Take(20)));
            var muxers = TimedProcess.Run(ffmpeg, "-hide_banner -muxers", 15000);
            Assert.IsTrue(FfmpegCommand.ParseListing(muxers.Stdout).Contains("mp4"));
        }

        // ─── Finalize timeout vs. running writers ────────────────────────

        [Test]
        public void FinalizeTimeout_DoesNotDisposeTheQueueUnderARunningWriter()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("No graphics device (-nographics): camera rendering is unavailable.");

            var camGo = new GameObject("UnityMCP RecordingSafetyTests Camera");
            RecordingSession session = null;
            var entered = new ManualResetEventSlim(false);
            var gate = new ManualResetEventSlim(false);
            const string id = "rec-test-finalize-abort";
            try
            {
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = Color.green;
                Assert.IsTrue(RecordingOptions.TryParse(A("source", "camera", "camera", camGo.name, "fps", 50.0, "maxFrames", 4L, "width", 64L, "height", 36L), false, out var options, out var perr), perr?["error"]?.ToString());
                var dir = Path.Combine(_tmp, "rec");
                session = new RecordingSession(id, dir, false, options, _tmp);
                RecordingSession.TestBeforeEncodeHook = rid =>
                {
                    if (rid != id) return;
                    entered.Set();
                    gate.Wait(15000); // a writer stuck in a slow encode/write
                };
                Assert.IsNull(session.Start());

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!entered.IsSet && DateTime.UtcNow < deadline)
                {
                    session.Tick();
                    Thread.Sleep(25);
                }
                if (!entered.IsSet && session.BuildStats()["perf"] is Dictionary<string, object> perf && perf["encodeOnMainThread"] is bool onMain && onMain)
                    Assert.Ignore("Frames are encoded on the main thread on this Unity version; no writer thread to race.");
                Assert.IsTrue(entered.IsSet, "a writer picked up a frame");

                session.BeginStop(RecordingStopReasons.Requested);
                session.AbortFinalize("test: writers did not drain");
                Assert.IsFalse(session.IsActive, "the session completes despite the busy writer");
                Assert.IsFalse(session.WriteQueueDisposed, "the queue is NOT disposed while a writer still runs");
                StringAssert.Contains("did not drain", session.Manifest.LastError);

                gate.Set();
                deadline = DateTime.UtcNow.AddSeconds(10);
                while (!session.WriteQueueDisposed && DateTime.UtcNow < deadline) Thread.Sleep(20);
                Assert.IsTrue(session.WriteQueueDisposed, "the last writer to exit disposes the queue");
                Assert.IsTrue(session.LastWriteError == null || session.LastWriteError.IndexOf("Disposed", StringComparison.OrdinalIgnoreCase) < 0,
                    "no ObjectDisposedException in a writer: " + session.LastWriteError);
                Assert.AreEqual(0L, session.BuildStats()["bytesInFlight"], "every reserved frame byte was released");
            }
            finally
            {
                RecordingSession.TestBeforeEncodeHook = null;
                gate.Set();
                if (session != null)
                {
                    try { session.FinalizeNow(RecordingStopReasons.Requested); } catch { }
                    RecordingIndex.Delete(id);
                }
                UnityEngine.Object.DestroyImmediate(camGo);
            }
        }
    }
}

#endif
