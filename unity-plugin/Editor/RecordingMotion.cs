#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEngine;

namespace UnityMCP
{
    // Analyze only files produced by this project's recorder. No arbitrary image paths,
    // external decoders, or interpolation across a missing capture.
    internal static class RecordingMotion
    {
        private const int MiB = 1024 * 1024;
        private const int MaxFrames = 48;

        internal static async Task<object> Analyze(Dictionary<string, object> args)
        {
            var id = RecordingOptions.Str(args, "recordingId");
            if (id == null || !Regex.IsMatch(id, @"\Arec-[0-9]{8}-[0-9]{6}-[0-9a-f]{6}\z"))
                return ToolError.InvalidArgs("analyze needs a recordingId from record start.");
            var session = RecordingRegistry.Find(id);
            if (session != null && session.IsActive)
                return ToolError.Make("RECORDING_ACTIVE", "Stop the recording before analysis.");
            try
            {
                var m = Load(id);
                var max = Math.Min(MaxFrames, 32000000 / (m.Width * m.Height));
                var problems = new List<string>();
                if (!RecordingOptions.Num(args, "framesOffset", 0, problems, out var offset) ||
                    !RecordingOptions.Num(args, "framesLimit", max, problems, out var limit) ||
                    offset < 0 || offset != Math.Floor(offset) || offset > m.Frames.Count - 2 ||
                    limit < 2 || limit > max || limit != Math.Floor(limit) ||
                    (args.TryGetValue("includeInlineImage", out var inline) && !(inline is bool)))
                    return ToolError.InvalidArgs($"Use a whole framesOffset leaving at least two of {m.Frames.Count} saved frames, framesLimit 2–{max} and a boolean includeInlineImage.");
                return await Compare(m, (int)offset, (int)limit, RecordingOptions.Bool(args, "includeInlineImage"));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException ||
                                      e is ArgumentException || e is FormatException || e is OverflowException)
            {
                return ToolError.Make("RECORDING_UNREADABLE", "Missing, oversized or invalid recording. Use a finished recording inside this project without links.");
            }
        }

        // The general status reader tolerates legacy, partial manifests. Here a defaulted
        // index or timestamp could manufacture a transition, so check the original values.
        private static RecordingManifest Load(string id)
        {
            var pointer = Json(StatusFileStore.PathFor("recording-" + id), 16384);
            if (!pointer.TryGetValue("recordingId", out var key) || key as string != id ||
                !pointer.TryGetValue("dir", out var dir) || !(dir is string folder) || !Path.IsPathRooted(folder))
                throw new InvalidDataException();
            var data = Json(Path.Combine(folder, RecordingPaths.ManifestName), 4 * MiB);
            if (!data.TryGetValue("recordingId", out var mid) || mid as string != id ||
                !data.TryGetValue("state", out var state) || !RecordingStates.IsTerminal(state as string) ||
                !data.TryGetValue("frameFormat", out var ext) || (ext as string != "png" && ext as string != "jpg") ||
                !data.TryGetValue("frames", out var raw) || !(raw is List<object> frames) ||
                frames.Count > RecordingOptions.MaxMaxFrames)
                throw new InvalidDataException();
            var m = new RecordingManifest { Id = id, Dir = folder, FrameFormat = (string)ext,
                Width = Integer(data, "width", 1, 4096), Height = Integer(data, "height", 1, 4096) };
            if (m.Width * m.Height > 4194304) throw new InvalidDataException();
            int previous = -1;
            double time = 0;
            foreach (var item in frames)
            {
                if (!(item is Dictionary<string, object> row) || !row.TryGetValue("t", out var t) ||
                    !(t is long || t is double || t is int) || !row.TryGetValue("file", out var file))
                    throw new InvalidDataException();
                var index = Integer(row, "index", previous + 1, RecordingOptions.MaxMaxFrames - 1);
                var seconds = Convert.ToDouble(t);
                if (!(seconds >= time && seconds <= 86400) || file as string != RecordingPaths.FrameFileName(index, m.FrameFormat))
                    throw new InvalidDataException();
                m.Frames.Add(new RecordedFrame { Index = index, T = seconds, File = (string)file });
                previous = index;
                time = seconds;
            }
            return m;
        }

        private static int Integer(Dictionary<string, object> row, string name, int min, int max)
        {
            if (!row.TryGetValue(name, out var raw) || !(raw is long || raw is int)) throw new InvalidDataException();
            var n = Convert.ToInt64(raw);
            if (n < min || n > max) throw new InvalidDataException();
            return (int)n;
        }

        private static Dictionary<string, object> Json(string path, int max)
        {
            var bytes = Read(path, max);
            return MiniJSON.Deserialize(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')) as Dictionary<string, object>
                ?? throw new InvalidDataException();
        }

        private static byte[] Read(string file, int max)
        {
            var relative = ProjectPathResolver.ToProjectPath(file);
            if (relative == null || !ProjectPathResolver.TryResolveProjectPath(relative, false, out var path, out _))
                throw new InvalidDataException();
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream))
            {
                var size = stream.Length;
                if (size <= 0 || size > max) throw new InvalidDataException();
                var bytes = reader.ReadBytes((int)size);
                if (bytes.Length != size) throw new InvalidDataException();
                return bytes;
            }
        }

        // Check dimensions before handing encoded data to the native texture decoder.
        internal static bool MatchesHeader(byte[] b, RecordingManifest m)
        {
            int U16(int p) => (b[p] << 8) | b[p + 1];
            int I32(int p) => (U16(p) << 16) | U16(p + 2);
            if (m.FrameFormat == "png")
                return b.Length >= 33 && U16(0) == 0x8950 && U16(2) == 0x4e47 && I32(4) == 0x0d0a1a0a &&
                    I32(8) == 13 && I32(12) == 0x49484452 && I32(16) == m.Width && I32(20) == m.Height &&
                    I32(b.Length - 8) == 0x49454e44;
            if (b.Length < 4 || U16(0) != 0xffd8 || U16(b.Length - 2) != 0xffd9) return false;
            for (var p = 2; p + 4 <= b.Length;)
            {
                if (b[p++] != 0xff) return false;
                var marker = b[p++];
                var length = U16(p);
                if (length < 2 || p + length > b.Length || marker == 0xda) return false;
                if (marker >= 0xc0 && marker <= 0xc3)
                    return length >= 8 && U16(p + 3) == m.Height && U16(p + 5) == m.Width;
                p += length;
            }
            return false;
        }

        private static Color32[] Decode(RecordingManifest m, RecordedFrame frame, ref int remaining)
        {
            try
            {
                var bytes = Read(Path.Combine(m.Dir, frame.File), Math.Min(8 * MiB, remaining));
                remaining -= bytes.Length;
                if (!MatchesHeader(bytes, m)) return null;
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                try
                {
                    if (!tex.LoadImage(bytes) || tex.width != m.Width || tex.height != m.Height) return null;
                    return tex.GetPixels32();
                }
                finally { UnityEngine.Object.DestroyImmediate(tex); }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is InvalidDataException || e is UnityException)
            { return null; }
        }

        // One visit per pixel. Rectangles use top-left coordinates while Texture2D
        // returns bottom-up rows. Integer boundaries cover odd and tiny images too.
        internal sealed class ChangeGrid
        {
            private readonly int _width, _height, _columns, _rows;
            private readonly int[] _counts, _first, _last;
            private int _triples;
            internal bool MatchesTwoBack { get; private set; }

            public ChangeGrid(int width, int height)
            {
                _width = width;
                _height = height;
                _columns = Math.Min(16, width);
                _rows = Math.Min(9, height);
                _counts = new int[_columns * _rows];
                _first = new int[_counts.Length];
                _last = new int[_counts.Length];
            }

            private static Dictionary<string, object> Rect(int x, int y, int right, int bottom) =>
                new Dictionary<string, object> { ["x"] = x, ["y"] = y, ["width"] = right - x, ["height"] = bottom - y };

            private Dictionary<string, object> Cell(int i)
            {
                var column = i % _columns;
                var row = i / _columns;
                return Rect(column * _width / _columns, row * _height / _rows,
                    (column + 1) * _width / _columns, (row + 1) * _height / _rows);
            }

            internal double Measure(Color32[] previous, Color32[] pixels, Color32[] twoBack, int index, Dictionary<string, object> pair)
            {
                MatchesTwoBack = twoBack != null;
                if (twoBack != null) _triples++;
                long total = 0;
                int left = _width, top = _height, right = 0, bottom = 0, changed = 0, strongest = -1;
                double best = 0;
                for (int cell = 0; cell < _counts.Length; cell++)
                {
                    int column = cell % _columns, row = cell / _columns;
                    int x0 = column * _width / _columns, x1 = (column + 1) * _width / _columns;
                    int y0 = row * _height / _rows, y1 = (row + 1) * _height / _rows;
                    long sum = 0;
                    bool same = twoBack != null;
                    for (int y = y0; y < y1; y++)
                    {
                        var line = (_height - 1 - y) * _width;
                        for (int x = x0; x < x1; x++)
                        {
                            int i = line + x;
                            Color32 a = previous[i], b = pixels[i];
                            if (same)
                            {
                                var c = twoBack[i];
                                same = c.r == b.r && c.g == b.g && c.b == b.b;
                            }
                            int d = Math.Abs(a.r - b.r) + Math.Abs(a.g - b.g) + Math.Abs(a.b - b.b);
                            if (d == 0) continue;
                            sum += d;
                            changed++;
                            left = Math.Min(left, x);
                            right = Math.Max(right, x + 1);
                            top = Math.Min(top, y);
                            bottom = Math.Max(bottom, y + 1);
                        }
                    }
                    MatchesTwoBack &= same;
                    if (sum == 0) continue;
                    total += sum;
                    double mean = sum / (3.0 * (x1 - x0) * (y1 - y0));
                    if (mean > best) { best = mean; strongest = cell; }
                    if (same)
                    {
                        if (_counts[cell]++ == 0) _first[cell] = index;
                        _last[cell] = index;
                    }
                }
                if (changed > 0)
                {
                    pair["changedPixels"] = changed;
                    pair["bounds"] = Rect(left, top, right, bottom);
                    var hotspot = Cell(strongest);
                    hotspot["meanAbsRgb"] = best;
                    pair["strongestCell"] = hotspot;
                }
                return total / (3.0 * pixels.Length);
            }

            internal Dictionary<string, object> Report()
            {
                var active = Enumerable.Range(0, _counts.Length).Where(i => _counts[i] > 0).ToList();
                var cells = active.OrderByDescending(i => _counts[i]).Take(8).Select(i =>
                {
                    var item = Cell(i);
                    item["count"] = _counts[i];
                    item["firstReturn"] = _first[i];
                    item["lastReturn"] = _last[i];
                    return item;
                }).ToList();
                return new Dictionary<string, object>
                {
                    ["width"] = _width, ["height"] = _height, ["origin"] = "top-left",
                    ["columns"] = _columns, ["rows"] = _rows, ["comparedTriples"] = _triples,
                    ["alternatingCellCount"] = active.Count, ["topAlternatingCells"] = cells
                };
            }
        }

        private static Dictionary<string, object> Span(RecordedFrame a, RecordedFrame b) =>
            new Dictionary<string, object> { ["from"] = a.Index, ["to"] = b.Index, ["fromSec"] = a.T, ["toSec"] = b.T };

        private static async Task<object> Compare(RecordingManifest m, int offset, int limit, bool inline)
        {
            var end = Math.Min(offset + limit, m.Frames.Count);
            var peaks = new List<Dictionary<string, object>>();
            var runs = new List<Dictionary<string, object>>();
            var returns = new List<int>();
            var missing = new List<int>();
            var gaps = new List<int>();
            var grid = new ChangeGrid(m.Width, m.Height);
            var remaining = 64 * MiB;
            double sum = 0, best = 0;
            int pairs = 0, run = -1;
            Color32[] prev = null, twoBack = null;
            PixelCanvas preview = null;
            for (int i = offset; i < end; i++)
            {
                if (i > offset) await Task.Yield();
                if (McpCancellation.IsCancellationRequested) return ToolError.Make("CANCELED", "Recording analysis canceled.");
                var f = m.Frames[i];
                var pixels = Decode(m, f, ref remaining);
                if (pixels == null) missing.Add(f.Index);
                if (i > offset && f.Index != m.Frames[i - 1].Index + 1)
                {
                    gaps.Add(f.Index);
                    prev = null;
                }
                if (pixels == null || prev == null) run = -1;
                else
                {
                    var pair = Span(m.Frames[i - 1], f);
                    var delta = grid.Measure(prev, pixels, twoBack, f.Index, pair);
                    pairs++;
                    sum += delta;
                    if (delta == 0)
                    {
                        if (run < 0) { run = i - 1; runs.Add(null); }
                        runs[runs.Count - 1] = Span(m.Frames[run], f);
                    }
                    else
                    {
                        run = -1;
                        pair["meanAbsRgb"] = delta;
                        peaks.Add(pair);
                        if (grid.MatchesTwoBack) returns.Add(f.Index);
                        if (inline && delta > best)
                        {
                            best = delta;
                            var (w, h) = CaptureCore.ClampToLongEdge(m.Width, m.Height, 320);
                            preview = new PixelCanvas(2 * w + 2, h, ContactSheetComposer.Background);
                            preview.DrawScaled(prev, m.Width, m.Height, 0, 0, w, h);
                            preview.DrawScaled(pixels, m.Width, m.Height, w + 2, 0, w, h);
                        }
                    }
                }
                twoBack = pixels == null ? null : prev;
                prev = pixels;
            }
            var report = new Dictionary<string, object>
            {
                ["recordingId"] = m.Id, ["framesOffset"] = offset, ["framesExamined"] = end - offset,
                ["comparedPairs"] = pairs, ["unreadable"] = missing, ["indexGapsBefore"] = gaps,
                ["completeRange"] = missing.Count == 0 && gaps.Count == 0,
                ["meanAbsRgb"] = pairs > 0 ? (object)(sum / pairs) : null,
                ["peaks"] = peaks.OrderByDescending(p => (double)p["meanAbsRgb"]).Take(5).ToList(),
                ["identicalRuns"] = runs, ["returnsToTwoBack"] = returns,
                ["spatial"] = grid.Report(),
                ["note"] = "RGB differences 0–255. Times are capture samples. Identical images do not establish a game freeze."
            };
            if (end < m.Frames.Count) report["nextFramesOffset"] = end - 1;
            if (preview != null)
            {
                report["image"] = Convert.ToBase64String(RecordingArtifacts.EncodePng(preview));
                report["encoding"] = "base64";
                report["format"] = "png";
            }
            return report;
        }
    }
}
#endif
