// BuildReportSerializer — shapes a UnityEditor.Build.Reporting.BuildReport into
// the bounded JSON payload manage_build returns and build_status retains.
//
// The shaping (message filtering, size sorting, truncation) works on a plain
// DTO so it can be unit-tested without a real BuildReport; FromReport is the
// thin adapter from the Unity type. Vocabulary follows Unity's pipeline
// package (result/platform/outputPath/totalSizeBytes/buildTimeMs/steps/files/
// packedAssets/errors/warnings) with camelCase keys.
//
// Three projections: Serialize (the bounded "full" record build_status
// retains), FullReport (every packed entry, file and step, kept on disk for
// build_report) and Summarize (the compact default answer, built from the
// stored record so it also works for failure and interrupted records).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

using UnityEditor;
using UnityEditor.Build.Reporting;

using UnityEngine;

namespace UnityMCP
{
    internal sealed class BuildReportDto
    {
        public string Result = "Unknown";
        public string Platform = "";
        /// <summary>Standalone builds: the subtarget Unity built ("player" / "server", BuildSummary.GetSubtarget); null otherwise.</summary>
        public string Subtarget;
        public string OutputPath = "";
        public long TotalSizeBytes;
        public long BuildTimeMs;
        /// <summary>ISO-8601 UTC, or null when unknown.</summary>
        public string BuildStartedAt;
        public string BuildEndedAt;
        /// <summary>BuildSummary.guid — identifies the report Unity keeps in Library (BuildReport.GetLatestReport).</summary>
        public string ReportGuid;
        public int TotalWarnings;
        public int TotalErrors;
        public List<BuildStepDto> Steps = new List<BuildStepDto>();
        public List<BuildFileDto> Files = new List<BuildFileDto>();
        public List<PackedAssetDto> PackedAssets = new List<PackedAssetDto>();
    }

    internal sealed class BuildStepDto
    {
        public string Name = "";
        public long DurationMs;
        public int Depth;
        public List<BuildMessageDto> Messages = new List<BuildMessageDto>();
    }

    internal sealed class BuildMessageDto
    {
        /// <summary>"Log" | "Warning" | "Error" (Assert/Exception map to Error).</summary>
        public string Type = "Log";
        public string Content = "";
    }

    internal sealed class BuildFileDto
    {
        public string Path = "";
        public string Role = "";
        public long SizeBytes;
    }

    internal sealed class PackedAssetDto
    {
        public string BundlePath = "";
        public long OverheadBytes;
        public List<PackedContentDto> Contents = new List<PackedContentDto>();
    }

    internal sealed class PackedContentDto
    {
        public string AssetPath = "";
        public string Type;
        public string Guid;
        public long SizeBytes;
    }

    internal static class BuildReportSerializer
    {
        public const int MaxMessagesPerStep = 50;
        public const int MaxIssues = 100;
        public const int MaxFiles = 50;
        public const int MaxPackedContents = 25;

        // Standard compiler/build prefix: "Path/To/File.cs(line,col): rest".
        private static readonly Regex s_Location =
            new Regex(@"^(?<file>.*?)\((?<line>\d+),\d+\):\s*(?<rest>.*)$", RegexOptions.Singleline);

        public static Dictionary<string, object> Serialize(BuildReport report, bool detailed) =>
            Serialize(FromReport(report), detailed);

        /// <summary>
        /// Bounded projection: steps keep only error/warning messages (at most
        /// 50 per step), errors/warnings are aggregated across steps (at most
        /// 100 each, with total counts), files are the 50 largest (with
        /// fileCount), and packedAssets (top 25 assets per bundle) appear only
        /// when <paramref name="detailed"/> — they are empty without
        /// BuildOptions.DetailedBuildReport anyway.
        /// </summary>
        public static Dictionary<string, object> Serialize(BuildReportDto dto, bool detailed)
        {
            dto = dto ?? new BuildReportDto();
            var d = new Dictionary<string, object>
            {
                { "result", dto.Result ?? "Unknown" },
                { "platform", dto.Platform ?? "" },
                { "outputPath", dto.OutputPath ?? "" },
                { "totalSizeBytes", dto.TotalSizeBytes },
                { "buildTimeMs", dto.BuildTimeMs },
                { "totalWarnings", dto.TotalWarnings },
                { "totalErrors", dto.TotalErrors }
            };
            if (!string.IsNullOrEmpty(dto.BuildStartedAt)) d["buildStartedAt"] = dto.BuildStartedAt;
            if (!string.IsNullOrEmpty(dto.BuildEndedAt)) d["buildEndedAt"] = dto.BuildEndedAt;
            if (!string.IsNullOrEmpty(dto.Subtarget)) d["reportedSubtarget"] = dto.Subtarget;

            var steps = new List<object>();
            var errors = new List<object>();
            var warnings = new List<object>();
            var errorCount = 0;
            var warningCount = 0;

            foreach (var step in dto.Steps ?? new List<BuildStepDto>())
            {
                if (step == null) continue;
                var messages = new List<object>();
                var omitted = 0;
                foreach (var m in step.Messages ?? new List<BuildMessageDto>())
                {
                    if (m == null) continue;
                    var isError = string.Equals(m.Type, "Error", StringComparison.OrdinalIgnoreCase);
                    var isWarning = string.Equals(m.Type, "Warning", StringComparison.OrdinalIgnoreCase);
                    if (!isError && !isWarning) continue;

                    if (isError)
                    {
                        errorCount++;
                        if (errors.Count < MaxIssues) errors.Add(Issue(m.Content));
                    }
                    else
                    {
                        warningCount++;
                        if (warnings.Count < MaxIssues) warnings.Add(Issue(m.Content));
                    }

                    if (messages.Count < MaxMessagesPerStep)
                        messages.Add(new Dictionary<string, object>
                        {
                            { "type", isError ? "Error" : "Warning" },
                            { "content", m.Content ?? "" }
                        });
                    else
                        omitted++;
                }

                var s = new Dictionary<string, object>
                {
                    { "name", step.Name ?? "" },
                    { "durationMs", step.DurationMs },
                    { "depth", step.Depth },
                    { "messages", messages }
                };
                if (omitted > 0) s["omittedMessages"] = omitted;
                steps.Add(s);
            }

            d["steps"] = steps;
            d["errors"] = errors;
            d["errorCount"] = errorCount;
            d["warnings"] = warnings;
            d["warningCount"] = warningCount;

            var allFiles = (dto.Files ?? new List<BuildFileDto>()).Where(f => f != null).ToList();
            d["files"] = allFiles
                .OrderByDescending(f => f.SizeBytes)
                .ThenBy(f => f.Path, StringComparer.Ordinal)
                .Take(MaxFiles)
                .Select(f => (object)new Dictionary<string, object>
                {
                    { "path", f.Path ?? "" },
                    { "role", f.Role ?? "" },
                    { "sizeBytes", f.SizeBytes }
                })
                .ToList();
            d["fileCount"] = allFiles.Count;
            d["filesTruncated"] = allFiles.Count > MaxFiles;

            if (detailed)
            {
                var bundles = (dto.PackedAssets ?? new List<PackedAssetDto>()).Where(p => p != null).ToList();
                var anyTruncated = false;
                d["packedAssets"] = bundles.Select(p =>
                {
                    var contents = (p.Contents ?? new List<PackedContentDto>()).Where(c => c != null).ToList();
                    var shown = contents
                        .OrderByDescending(c => c.SizeBytes)
                        .ThenBy(c => c.AssetPath, StringComparer.Ordinal)
                        .Take(MaxPackedContents)
                        .ToList();
                    var totalBytes = contents.Sum(c => c.SizeBytes);
                    var omitted = contents.Count - shown.Count;
                    anyTruncated |= omitted > 0;
                    var entry = BundleHeader(p, contents);
                    entry["contentsReturned"] = shown.Count;
                    entry["contentsTruncated"] = omitted > 0;
                    entry["omittedContents"] = omitted;
                    entry["omittedBytes"] = totalBytes - shown.Sum(c => c.SizeBytes);
                    entry["contents"] = shown.Select(ContentRow).ToList();
                    return (object)entry;
                }).ToList();
                d["packedAssetCount"] = bundles.Count;
                if (anyTruncated)
                    d["packedAssetsNote"] = $"Each bundle lists only its {MaxPackedContents} largest entries (see contentsTruncated / omittedContents); " +
                                            "absence from that list does not mean an asset was left out. build_report queries every entry.";
            }

            return d;
        }

        /// <summary>
        /// bundlePath, overheadBytes, entryCount (packed objects; assetCount is
        /// the older name for the same count), distinctAssetCount (distinct
        /// non-empty source asset paths) and totalBytes.
        /// </summary>
        private static Dictionary<string, object> BundleHeader(PackedAssetDto p, List<PackedContentDto> contents) =>
            new Dictionary<string, object>
            {
                { "bundlePath", p.BundlePath ?? "" },
                { "overheadBytes", p.OverheadBytes },
                { "entryCount", contents.Count },
                { "assetCount", contents.Count },
                { "distinctAssetCount", contents.Select(c => c.AssetPath).Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.Ordinal).Count() },
                { "totalBytes", contents.Sum(c => c.SizeBytes) }
            };

        private static object ContentRow(PackedContentDto c)
        {
            var cd = new Dictionary<string, object>
            {
                { "assetPath", c.AssetPath ?? "" },
                { "sizeBytes", c.SizeBytes }
            };
            if (!string.IsNullOrEmpty(c.Type)) cd["type"] = c.Type;
            if (!string.IsNullOrEmpty(c.Guid)) cd["guid"] = c.Guid;
            return cd;
        }

        /// <summary>
        /// The uncapped projection kept on disk for build_report: every packed
        /// entry of every bundle, every file, and every step with all of its
        /// error/warning messages.
        /// </summary>
        public static Dictionary<string, object> FullReport(BuildReportDto dto)
        {
            dto = dto ?? new BuildReportDto();
            var d = new Dictionary<string, object>
            {
                { "result", dto.Result ?? "Unknown" },
                { "platform", dto.Platform ?? "" },
                { "outputPath", dto.OutputPath ?? "" },
                { "totalSizeBytes", dto.TotalSizeBytes },
                { "buildTimeMs", dto.BuildTimeMs }
            };
            if (!string.IsNullOrEmpty(dto.BuildStartedAt)) d["buildStartedAt"] = dto.BuildStartedAt;
            if (!string.IsNullOrEmpty(dto.ReportGuid)) d["reportGuid"] = dto.ReportGuid;
            if (!string.IsNullOrEmpty(dto.Subtarget)) d["reportedSubtarget"] = dto.Subtarget;

            var bundles = (dto.PackedAssets ?? new List<PackedAssetDto>()).Where(p => p != null).ToList();
            d["packedAssets"] = bundles.Select(p =>
            {
                var contents = (p.Contents ?? new List<PackedContentDto>()).Where(c => c != null).ToList();
                var entry = BundleHeader(p, contents);
                entry.Remove("assetCount");
                entry["contents"] = contents.Select(ContentRow).ToList();
                return (object)entry;
            }).ToList();
            d["files"] = (dto.Files ?? new List<BuildFileDto>()).Where(f => f != null)
                .Select(f => (object)new Dictionary<string, object> { { "path", f.Path ?? "" }, { "role", f.Role ?? "" }, { "sizeBytes", f.SizeBytes } })
                .ToList();
            d["steps"] = (dto.Steps ?? new List<BuildStepDto>()).Where(s => s != null)
                .Select(s => (object)new Dictionary<string, object>
                {
                    { "name", s.Name ?? "" },
                    { "durationMs", s.DurationMs },
                    { "depth", s.Depth },
                    { "messages", (s.Messages ?? new List<BuildMessageDto>())
                        .Where(m => m != null && (string.Equals(m.Type, "Error", StringComparison.OrdinalIgnoreCase) || string.Equals(m.Type, "Warning", StringComparison.OrdinalIgnoreCase)))
                        .Select(m => (object)new Dictionary<string, object> { { "type", m.Type }, { "content", m.Content ?? "" } })
                        .ToList() }
                })
                .ToList();
            return d;
        }

        // ─── compact summary ─────────────────────────────────────

        public const int SummaryIssues = 10;
        public const int SummaryBundles = 20;
        public const int SummaryMessageChars = 400;

        // Copied verbatim when present; everything else is counted or capped below.
        private static readonly string[] s_SummaryKeys =
        {
            "status", "buildId", "target", "subtarget", "subtargetSource", "reportedSubtarget", "editorSubtarget", "activeBuildProfile",
            "subtargetNote", "subtargetMismatch", "editorSubtargetRestored", "platform", "result", "succeeded", "failureKind", "failureMessage", "exceptionType",
            "interrupted", "reconciledAfterReload", "outputPath", "requestedOutputPath", "options", "optionsMask", "scriptingBackend",
            "optionWarnings", "buildStartedAt", "buildEndedAt", "finishedAt", "buildTimeMs", "totalSizeBytes", "totalErrors", "totalWarnings",
            "fileCount", "packedAssetCount", "reportPath", "reportNotRetained"
        };

        /// <summary>
        /// The compact answer for a finished build, built from the stored record
        /// (MiniJSON numbers may be int, long or double; failure, interrupted
        /// and no-report records lack steps/files/packedAssets): identity,
        /// result, sizes, error/warning counts with the first 10 of each
        /// (warnings de-duplicated), and per-bundle sizes for the 20 largest
        /// bundles — no steps, files or packed contents.
        /// </summary>
        public static Dictionary<string, object> Summarize(Dictionary<string, object> record)
        {
            if (record == null) return null;
            var s = new Dictionary<string, object>();
            foreach (var key in s_SummaryKeys)
                if (record.TryGetValue(key, out var v) && v != null) s[key] = v;
            if (!s.ContainsKey("succeeded"))
                s["succeeded"] = string.Equals(Str(record, "result"), "Succeeded", StringComparison.Ordinal);

            var errors = ListOf(record, "errors");
            var errorCount = Math.Max(Num(record, "errorCount", errors.Count), errors.Count);
            var shownErrors = errors.Take(SummaryIssues).Select(TrimIssue).ToList();
            s["errors"] = shownErrors;
            s["errorCount"] = errorCount;
            s["errorsTruncated"] = errorCount > shownErrors.Count;

            var warnings = ListOf(record, "warnings");
            var warningCount = Math.Max(Num(record, "warningCount", warnings.Count), warnings.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var shownWarnings = new List<object>();
            foreach (var w in warnings)
            {
                if (shownWarnings.Count >= SummaryIssues) break;
                if (seen.Add(IssueKey(w))) shownWarnings.Add(TrimIssue(w));
            }
            s["warnings"] = shownWarnings;
            s["warningCount"] = warningCount;
            s["warningsTruncated"] = warningCount > shownWarnings.Count;

            if (record.ContainsKey("steps")) s["stepCount"] = ListOf(record, "steps").Count;
            if (record.ContainsKey("files") && !s.ContainsKey("fileCount")) s["fileCount"] = ListOf(record, "files").Count;

            if (record.ContainsKey("packedAssets"))
            {
                var bundles = ListOf(record, "packedAssets").OfType<Dictionary<string, object>>().ToList();
                s["packedAssetCount"] = Math.Max(Num(record, "packedAssetCount", bundles.Count), bundles.Count);
                s["packedAssets"] = bundles
                    .OrderByDescending(b => Num(b, "totalBytes", 0L))
                    .ThenBy(b => Str(b, "bundlePath"), StringComparer.Ordinal)
                    .Take(SummaryBundles)
                    .Select(b => (object)new Dictionary<string, object>
                    {
                        { "bundlePath", Str(b, "bundlePath") },
                        { "entryCount", Num(b, "entryCount", Num(b, "assetCount", 0L)) },
                        { "totalBytes", Num(b, "totalBytes", 0L) }
                    })
                    .ToList();
                s["packedAssetsTruncated"] = bundles.Count > SummaryBundles;
            }

            s["detail"] = "summary";
            if (Str(record, "status") == "completed")
                s["hint"] = "Compact summary. detail:'full' returns every step, the 50 largest files and the largest packed entries per bundle" +
                            (s.ContainsKey("reportPath") ? "; build_report {assetPath|bundle|assetType} lists every packed entry of this build." : ".");
            return s;
        }

        private static object TrimIssue(object issue)
        {
            if (!(issue is Dictionary<string, object> d)) return issue;
            var copy = new Dictionary<string, object>(d);
            if (copy.TryGetValue("message", out var m) && m is string text && text.Length > SummaryMessageChars)
                copy["message"] = text.Substring(0, SummaryMessageChars) + "… (truncated)";
            return copy;
        }

        private static string IssueKey(object issue) =>
            issue is Dictionary<string, object> d ? Str(d, "message") + "\u001f" + Str(d, "file") + "\u001f" + Str(d, "line") : issue?.ToString() ?? "";

        private static string Str(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : "";

        private static List<object> ListOf(Dictionary<string, object> d, string key) =>
            d != null && d.TryGetValue(key, out var v) && v is List<object> list ? list : new List<object>();

        /// <summary>A stored count as long, whatever numeric type it was read back as.</summary>
        internal static long Num(Dictionary<string, object> d, string key, long fallback)
        {
            if (d == null || !d.TryGetValue(key, out var v) || v == null) return fallback;
            switch (v)
            {
                case int i: return i;
                case long l: return l;
                case double db: return (long)db;
                case float f: return (long)f;
                default: return long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : fallback;
            }
        }

        /// <summary>{message, file?, line?} — file/line parsed from the standard "File.cs(line,col): …" prefix.</summary>
        internal static Dictionary<string, object> Issue(string content)
        {
            var d = new Dictionary<string, object> { { "message", content ?? "" } };
            if (string.IsNullOrEmpty(content)) return d;
            var match = s_Location.Match(content);
            if (!match.Success) return d;
            d["message"] = match.Groups["rest"].Value.Trim();
            d["file"] = match.Groups["file"].Value.Trim();
            if (int.TryParse(match.Groups["line"].Value, out var line)) d["line"] = line;
            return d;
        }

        /// <summary>Thin adapter from the Unity type; every section is best-effort.</summary>
        public static BuildReportDto FromReport(BuildReport report)
        {
            var dto = new BuildReportDto();
            if (report == null) return dto;

            try
            {
                var s = report.summary;
                dto.Result = s.result.ToString();
                dto.Platform = s.platform.ToString();
                dto.OutputPath = s.outputPath ?? "";
                dto.TotalSizeBytes = (long)s.totalSize;
                dto.BuildTimeMs = (long)s.totalTime.TotalMilliseconds;
                dto.TotalWarnings = s.totalWarnings;
                dto.TotalErrors = s.totalErrors;
                dto.ReportGuid = s.guid.ToString();
                try
                {
                    if (BuildSupport.IsStandalone(s.platform)) dto.Subtarget = BuildSupport.SubtargetName(s.GetSubtarget<StandaloneBuildSubtarget>());
                }
                catch { /* best effort: only verifies the requested subtarget */ }
                var started = s.buildStartedAt;
                if (started != default)
                {
                    dto.BuildStartedAt = started.ToUniversalTime().ToString("o");
                    dto.BuildEndedAt = (started + s.totalTime).ToUniversalTime().ToString("o");
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[UnityMCP] BuildReport summary projection failed: {ex.Message}"); }

            try
            {
                var steps = report.steps;
                if (steps != null)
                {
                    foreach (var step in steps)
                    {
                        var sd = new BuildStepDto
                        {
                            Name = step.name ?? "",
                            DurationMs = (long)step.duration.TotalMilliseconds,
                            Depth = step.depth
                        };
                        var messages = step.messages;
                        if (messages != null)
                            foreach (var m in messages)
                                sd.Messages.Add(new BuildMessageDto { Type = MapLogType(m.type), Content = m.content ?? "" });
                        dto.Steps.Add(sd);
                    }
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[UnityMCP] BuildReport step projection failed: {ex.Message}"); }

            try
            {
#if UNITY_2022_1_OR_NEWER
                var files = report.GetFiles();
#else
                var files = report.files;
#endif
                if (files != null)
                    foreach (var f in files)
                        dto.Files.Add(new BuildFileDto { Path = f.path ?? "", Role = f.role ?? "", SizeBytes = (long)f.size });
            }
            catch (Exception ex) { Debug.LogWarning($"[UnityMCP] BuildReport file projection failed: {ex.Message}"); }

            try
            {
                var packed = report.packedAssets;
                if (packed != null)
                {
                    foreach (var bundle in packed)
                    {
                        if (bundle == null) continue;
                        var pd = new PackedAssetDto { BundlePath = bundle.shortPath ?? "", OverheadBytes = (long)bundle.overhead };
                        var contents = bundle.contents;
                        if (contents != null)
                            foreach (var c in contents)
                                pd.Contents.Add(new PackedContentDto
                                {
                                    AssetPath = c.sourceAssetPath ?? "",
                                    Type = c.type != null ? c.type.Name : null,
                                    Guid = c.sourceAssetGUID.ToString(),
                                    SizeBytes = (long)c.packedSize
                                });
                        dto.PackedAssets.Add(pd);
                    }
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[UnityMCP] BuildReport packedAssets projection failed: {ex.Message}"); }

            return dto;
        }

        private static string MapLogType(LogType type)
        {
            switch (type)
            {
                case LogType.Warning: return "Warning";
                case LogType.Error:
                case LogType.Assert:
                case LogType.Exception: return "Error";
                default: return "Log";
            }
        }
    }
}

#endif
