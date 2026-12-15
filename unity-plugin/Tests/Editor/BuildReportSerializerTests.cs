// BuildReportSerializerTests — the bounded BuildReport projection manage_build
// returns, exercised on the plain DTO (no real BuildReport needed).

using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class BuildReportSerializerTests
    {
        private static BuildReportDto Dto() => new BuildReportDto
        {
            Result = "Succeeded",
            Platform = "StandaloneWindows64",
            OutputPath = "Builds/Win/Game.exe",
            TotalSizeBytes = 1234,
            BuildTimeMs = 5678,
            TotalErrors = 0,
            TotalWarnings = 1,
            BuildStartedAt = "2026-01-01T00:00:00.0000000Z",
            BuildEndedAt = "2026-01-01T00:00:05.6780000Z"
        };

        private static List<object> ListOf(Dictionary<string, object> d, string key) => (List<object>)d[key];
        private static Dictionary<string, object> DictAt(List<object> list, int i) => (Dictionary<string, object>)list[i];

        [Test]
        public void Summary_FieldsAreCopied()
        {
            var d = BuildReportSerializer.Serialize(Dto(), detailed: false);
            Assert.AreEqual("Succeeded", d["result"]);
            Assert.AreEqual("StandaloneWindows64", d["platform"]);
            Assert.AreEqual("Builds/Win/Game.exe", d["outputPath"]);
            Assert.AreEqual(1234L, d["totalSizeBytes"]);
            Assert.AreEqual(5678L, d["buildTimeMs"]);
            Assert.AreEqual(1, d["totalWarnings"]);
            Assert.AreEqual(0, d["totalErrors"]);
            Assert.AreEqual("2026-01-01T00:00:00.0000000Z", d["buildStartedAt"]);
            Assert.AreEqual("2026-01-01T00:00:05.6780000Z", d["buildEndedAt"]);
        }

        [Test]
        public void Timestamps_AreOmittedWhenUnknown()
        {
            var dto = Dto();
            dto.BuildStartedAt = null;
            dto.BuildEndedAt = "";
            var d = BuildReportSerializer.Serialize(dto, detailed: false);
            Assert.IsFalse(d.ContainsKey("buildStartedAt"));
            Assert.IsFalse(d.ContainsKey("buildEndedAt"));
        }

        [Test]
        public void EmptyReport_SerializesWithZeroCountsAndEmptyLists()
        {
            var d = BuildReportSerializer.Serialize(new BuildReportDto(), detailed: true);
            Assert.AreEqual("Unknown", d["result"]);
            Assert.IsEmpty(ListOf(d, "steps"));
            Assert.IsEmpty(ListOf(d, "errors"));
            Assert.IsEmpty(ListOf(d, "warnings"));
            Assert.IsEmpty(ListOf(d, "files"));
            Assert.IsEmpty(ListOf(d, "packedAssets"));
            Assert.AreEqual(0, d["fileCount"]);
            Assert.AreEqual(0, d["errorCount"]);
            Assert.AreEqual(0, d["warningCount"]);
            Assert.AreEqual(0, d["packedAssetCount"]);
        }

        [Test]
        public void NullDto_IsTreatedAsEmpty()
        {
            var d = BuildReportSerializer.Serialize((BuildReportDto)null, detailed: false);
            Assert.AreEqual("Unknown", d["result"]);
            Assert.AreEqual(0, d["fileCount"]);
        }

        [Test]
        public void Files_SortedBySizeDescending_CappedAt50_WithTotalCount()
        {
            var dto = Dto();
            for (var i = 0; i < 60; i++)
                dto.Files.Add(new BuildFileDto { Path = $"f{i}", Role = "MainData", SizeBytes = i });

            var d = BuildReportSerializer.Serialize(dto, detailed: false);
            var files = ListOf(d, "files");
            Assert.AreEqual(BuildReportSerializer.MaxFiles, files.Count);
            Assert.AreEqual(60, d["fileCount"]);
            Assert.AreEqual(59L, DictAt(files, 0)["sizeBytes"]);
            Assert.AreEqual("f59", DictAt(files, 0)["path"]);
            Assert.AreEqual("MainData", DictAt(files, 0)["role"]);
            Assert.AreEqual(10L, DictAt(files, 49)["sizeBytes"]);

            var sizes = files.Cast<Dictionary<string, object>>().Select(f => (long)f["sizeBytes"]).ToList();
            CollectionAssert.AreEqual(sizes.OrderByDescending(size => size).ToList(), sizes);
        }

        [Test]
        public void Steps_KeepOnlyErrorsAndWarnings_CappedPerStep()
        {
            var dto = Dto();
            var step = new BuildStepDto { Name = "Compile scripts", DurationMs = 10, Depth = 1 };
            for (var i = 0; i < 3; i++) step.Messages.Add(new BuildMessageDto { Type = "Log", Content = $"log {i}" });
            for (var i = 0; i < 60; i++) step.Messages.Add(new BuildMessageDto { Type = "Error", Content = $"error {i}" });
            for (var i = 0; i < 5; i++) step.Messages.Add(new BuildMessageDto { Type = "Warning", Content = $"warning {i}" });
            dto.Steps.Add(step);

            var d = BuildReportSerializer.Serialize(dto, detailed: false);
            var steps = ListOf(d, "steps");
            Assert.AreEqual(1, steps.Count);
            var s = DictAt(steps, 0);
            Assert.AreEqual("Compile scripts", s["name"]);
            Assert.AreEqual(10L, s["durationMs"]);
            Assert.AreEqual(1, s["depth"]);

            var messages = ListOf(s, "messages");
            Assert.AreEqual(BuildReportSerializer.MaxMessagesPerStep, messages.Count);
            Assert.AreEqual(15, s["omittedMessages"]);
            Assert.IsFalse(messages.Cast<Dictionary<string, object>>().Any(m => (string)m["type"] == "Log"));
            Assert.AreEqual("Error", DictAt(messages, 0)["type"]);
            Assert.AreEqual("error 0", DictAt(messages, 0)["content"]);

            // Aggregates count everything, even what the per-step cap dropped.
            Assert.AreEqual(60, d["errorCount"]);
            Assert.AreEqual(5, d["warningCount"]);
            Assert.AreEqual(60, ListOf(d, "errors").Count);
            Assert.AreEqual(5, ListOf(d, "warnings").Count);
        }

        [Test]
        public void Steps_WithoutIssues_HaveNoOmittedMessagesKey()
        {
            var dto = Dto();
            dto.Steps.Add(new BuildStepDto { Name = "quiet", Messages = { new BuildMessageDto { Type = "Log", Content = "x" } } });

            var s = DictAt(ListOf(BuildReportSerializer.Serialize(dto, detailed: false), "steps"), 0);
            Assert.IsEmpty(ListOf(s, "messages"));
            Assert.IsFalse(s.ContainsKey("omittedMessages"));
        }

        [Test]
        public void ErrorsAndWarnings_AggregateAcrossSteps_CappedAt100()
        {
            var dto = Dto();
            for (var stepIndex = 0; stepIndex < 2; stepIndex++)
            {
                var step = new BuildStepDto { Name = $"step {stepIndex}" };
                for (var i = 0; i < 70; i++) step.Messages.Add(new BuildMessageDto { Type = "Error", Content = $"e{stepIndex}-{i}" });
                for (var i = 0; i < 15; i++) step.Messages.Add(new BuildMessageDto { Type = "Warning", Content = $"w{stepIndex}-{i}" });
                dto.Steps.Add(step);
            }

            var d = BuildReportSerializer.Serialize(dto, detailed: false);
            Assert.AreEqual(BuildReportSerializer.MaxIssues, ListOf(d, "errors").Count);
            Assert.AreEqual(140, d["errorCount"]);
            Assert.AreEqual(30, ListOf(d, "warnings").Count);
            Assert.AreEqual(30, d["warningCount"]);
            Assert.AreEqual("e0-0", DictAt(ListOf(d, "errors"), 0)["message"]);
            Assert.AreEqual("w1-14", DictAt(ListOf(d, "warnings"), 29)["message"]);
        }

        [Test]
        public void Issue_ParsesFileAndLineFromTheCompilerPrefix()
        {
            var issue = BuildReportSerializer.Issue("Assets/Scripts/Foo.cs(12,5): error CS1002: ; expected");
            Assert.AreEqual("error CS1002: ; expected", issue["message"]);
            Assert.AreEqual("Assets/Scripts/Foo.cs", issue["file"]);
            Assert.AreEqual(12, issue["line"]);
        }

        [Test]
        public void Issue_WithoutLocation_KeepsTheWholeMessage()
        {
            var issue = BuildReportSerializer.Issue("Build failed: missing platform module");
            Assert.AreEqual("Build failed: missing platform module", issue["message"]);
            Assert.IsFalse(issue.ContainsKey("file"));
            Assert.IsFalse(issue.ContainsKey("line"));
            Assert.AreEqual("", BuildReportSerializer.Issue(null)["message"]);
        }

        [Test]
        public void PackedAssets_OnlyWhenDetailed_TopContentsBySize()
        {
            var dto = Dto();
            var bundle = new PackedAssetDto { BundlePath = "sharedassets0.assets", OverheadBytes = 100 };
            for (var i = 0; i < 30; i++)
                bundle.Contents.Add(new PackedContentDto { AssetPath = $"Assets/a{i}.png", Type = "Texture2D", Guid = $"guid{i}", SizeBytes = i * 10 });
            dto.PackedAssets.Add(bundle);

            var plain = BuildReportSerializer.Serialize(dto, detailed: false);
            Assert.IsFalse(plain.ContainsKey("packedAssets"));
            Assert.IsFalse(plain.ContainsKey("packedAssetCount"));

            var detailed = BuildReportSerializer.Serialize(dto, detailed: true);
            var packed = ListOf(detailed, "packedAssets");
            Assert.AreEqual(1, packed.Count);
            Assert.AreEqual(1, detailed["packedAssetCount"]);

            var entry = DictAt(packed, 0);
            Assert.AreEqual("sharedassets0.assets", entry["bundlePath"]);
            Assert.AreEqual(100L, entry["overheadBytes"]);
            Assert.AreEqual(30, entry["assetCount"]);
            Assert.AreEqual(30, entry["entryCount"]);
            Assert.AreEqual(30, entry["distinctAssetCount"]);
            Assert.AreEqual(Enumerable.Range(0, 30).Sum(i => (long)i * 10), entry["totalBytes"]);

            var contents = ListOf(entry, "contents");
            Assert.AreEqual(BuildReportSerializer.MaxPackedContents, contents.Count);
            Assert.AreEqual("Assets/a29.png", DictAt(contents, 0)["assetPath"]);
            Assert.AreEqual(290L, DictAt(contents, 0)["sizeBytes"]);
            Assert.AreEqual("Texture2D", DictAt(contents, 0)["type"]);
            Assert.AreEqual("guid29", DictAt(contents, 0)["guid"]);

            // The cap is explicit: what was returned, what was left out and how big it was.
            Assert.AreEqual(25, entry["contentsReturned"]);
            Assert.AreEqual(true, entry["contentsTruncated"]);
            Assert.AreEqual(5, entry["omittedContents"]);
            Assert.AreEqual(0L + 10 + 20 + 30 + 40, entry["omittedBytes"]);
            StringAssert.Contains("build_report", (string)detailed["packedAssetsNote"]);
        }

        [Test]
        public void PackedAssets_SmallBundle_IsNotTruncated()
        {
            var dto = Dto();
            var bundle = new PackedAssetDto { BundlePath = "level0" };
            for (var i = 0; i < 10; i++) bundle.Contents.Add(new PackedContentDto { AssetPath = $"Assets/s{i}.prefab", SizeBytes = 5 });
            dto.PackedAssets.Add(bundle);

            var d = BuildReportSerializer.Serialize(dto, detailed: true);
            var entry = DictAt(ListOf(d, "packedAssets"), 0);
            Assert.AreEqual(10, entry["contentsReturned"]);
            Assert.AreEqual(false, entry["contentsTruncated"]);
            Assert.AreEqual(0, entry["omittedContents"]);
            Assert.AreEqual(0L, entry["omittedBytes"]);
            Assert.IsFalse(d.ContainsKey("packedAssetsNote"));
        }

        [Test]
        public void PackedAssets_DistinctAssetCount_CountsEachSourceAssetOnce()
        {
            var dto = Dto();
            dto.PackedAssets.Add(new PackedAssetDto
            {
                BundlePath = "sharedassets1.assets",
                Contents =
                {
                    new PackedContentDto { AssetPath = "Assets/Hero.fbx", Type = "Mesh", SizeBytes = 10 },
                    new PackedContentDto { AssetPath = "Assets/Hero.fbx", Type = "AnimationClip", SizeBytes = 20 },
                    new PackedContentDto { AssetPath = "Assets/Hero.fbx", Type = "Avatar", SizeBytes = 30 },
                    new PackedContentDto { AssetPath = "", Type = "Shader", SizeBytes = 40 },
                    new PackedContentDto { AssetPath = "Assets/Other.png", Type = "Texture2D", SizeBytes = 50 }
                }
            });
            var entry = DictAt(ListOf(BuildReportSerializer.Serialize(dto, detailed: true), "packedAssets"), 0);
            Assert.AreEqual(5, entry["entryCount"]);
            Assert.AreEqual(2, entry["distinctAssetCount"]);
        }

        [Test]
        public void Files_TruncationIsFlagged()
        {
            var dto = Dto();
            dto.Files.Add(new BuildFileDto { Path = "a", SizeBytes = 1 });
            Assert.AreEqual(false, BuildReportSerializer.Serialize(dto, detailed: false)["filesTruncated"]);
            for (var i = 0; i < 60; i++) dto.Files.Add(new BuildFileDto { Path = $"f{i}", SizeBytes = i });
            Assert.AreEqual(true, BuildReportSerializer.Serialize(dto, detailed: false)["filesTruncated"]);
        }

        // ─── uncapped report (build_report) ──────────────────────

        [Test]
        public void FullReport_KeepsEveryEntryFileAndIssue()
        {
            var dto = Dto();
            dto.ReportGuid = "guid-1";
            var bundle = new PackedAssetDto { BundlePath = "resources.assets" };
            for (var i = 0; i < 1354; i++) bundle.Contents.Add(new PackedContentDto { AssetPath = $"Assets/Resources/r{i}.asset", Type = "MonoBehaviour", Guid = $"g{i}", SizeBytes = i });
            dto.PackedAssets.Add(bundle);
            for (var i = 0; i < 70; i++) dto.Files.Add(new BuildFileDto { Path = $"f{i}", Role = "Data", SizeBytes = i });
            var step = new BuildStepDto { Name = "Build player", DurationMs = 9 };
            for (var i = 0; i < 80; i++) step.Messages.Add(new BuildMessageDto { Type = "Warning", Content = $"w{i}" });
            step.Messages.Add(new BuildMessageDto { Type = "Log", Content = "chatter" });
            dto.Steps.Add(step);

            var full = BuildReportSerializer.FullReport(dto);
            Assert.AreEqual("guid-1", full["reportGuid"]);
            var b = DictAt(ListOf(full, "packedAssets"), 0);
            Assert.AreEqual(1354, ListOf(b, "contents").Count);
            Assert.AreEqual(1354, b["entryCount"]);
            Assert.IsFalse(b.ContainsKey("assetCount"));
            Assert.AreEqual(70, ListOf(full, "files").Count);
            Assert.AreEqual(80, ListOf(DictAt(ListOf(full, "steps"), 0), "messages").Count, "every warning, no Log chatter");
        }

        // ─── summary (build / build_status default) ──────────────

        private static BuildReportDto LargeDto()
        {
            var dto = Dto();
            for (var s = 0; s < 300; s++)
            {
                var step = new BuildStepDto { Name = $"step {s}", DurationMs = s };
                if (s < 132) step.Messages.Add(new BuildMessageDto { Type = "Warning", Content = $"Assets/Scripts/S{s % 7}.cs(1{s % 5},2): warning CS0618: obsolete thing number {s % 7}" });
                dto.Steps.Add(step);
            }
            for (var f = 0; f < 200; f++) dto.Files.Add(new BuildFileDto { Path = $"Build/Data/file{f}", Role = "Data", SizeBytes = f });
            for (var b = 0; b < 20; b++)
            {
                var bundle = new PackedAssetDto { BundlePath = $"sharedassets{b}.assets" };
                for (var i = 0; i < 1500; i++) bundle.Contents.Add(new PackedContentDto { AssetPath = $"Assets/Art/b{b}/a{i}.png", Type = "Texture2D", Guid = GuidFor(b, i), SizeBytes = i });
                dto.PackedAssets.Add(bundle);
            }
            return dto;
        }

        private static string GuidFor(int b, int i) => (b * 100000 + i).ToString("x32");

        [Test]
        public void Summary_HasCountsAndCappedIssues_ButNoStepsFilesOrContents()
        {
            var record = BuildReportSerializer.Serialize(LargeDto(), detailed: true);
            record["status"] = "completed";
            record["reportPath"] = "C:/p/Temp/UnityMCP/build_report_x.json";
            var s = BuildReportSerializer.Summarize(record);

            Assert.IsFalse(s.ContainsKey("steps"));
            Assert.IsFalse(s.ContainsKey("files"));
            Assert.AreEqual(300, s["stepCount"]);
            Assert.AreEqual(200, s["fileCount"]);
            Assert.AreEqual(true, s["succeeded"]);
            Assert.AreEqual(132L, s["warningCount"]);
            var warnings = ListOf(s, "warnings");
            Assert.LessOrEqual(warnings.Count, BuildReportSerializer.SummaryIssues);
            Assert.AreEqual(warnings.Count, warnings.Cast<Dictionary<string, object>>().Select(w => $"{w["message"]}|{w["file"]}|{w["line"]}").Distinct().Count(), "warnings are de-duplicated");
            Assert.AreEqual(true, s["warningsTruncated"]);
            Assert.AreEqual(false, s["errorsTruncated"]);
            Assert.AreEqual("C:/p/Temp/UnityMCP/build_report_x.json", s["reportPath"]);
            StringAssert.Contains("build_report", (string)s["hint"]);

            var bundles = ListOf(s, "packedAssets");
            Assert.AreEqual(20, bundles.Count);
            Assert.IsFalse(DictAt(bundles, 0).ContainsKey("contents"));
            Assert.AreEqual(1500L, DictAt(bundles, 0)["entryCount"]);
            Assert.AreEqual(false, s["packedAssetsTruncated"]);

            var bytes = MiniJSON.Serialize(s).Length;
            Assert.Less(bytes, 8 * 1024, $"summary is {bytes} bytes");
        }

        [Test]
        public void Summary_CapsTheBundleList()
        {
            var dto = Dto();
            for (var b = 0; b < 30; b++) dto.PackedAssets.Add(new PackedAssetDto { BundlePath = $"level{b}", Contents = { new PackedContentDto { AssetPath = "x", SizeBytes = b } } });
            var s = BuildReportSerializer.Summarize(BuildReportSerializer.Serialize(dto, detailed: true));
            Assert.AreEqual(BuildReportSerializer.SummaryBundles, ListOf(s, "packedAssets").Count);
            Assert.AreEqual(30L, s["packedAssetCount"]);
            Assert.AreEqual(true, s["packedAssetsTruncated"]);
            Assert.AreEqual("level29", DictAt(ListOf(s, "packedAssets"), 0)["bundlePath"], "largest bundles first");
        }

        [Test]
        public void Summary_TrimsLongMessages()
        {
            var dto = Dto();
            dto.Steps.Add(new BuildStepDto { Name = "s", Messages = { new BuildMessageDto { Type = "Error", Content = new string('e', 5000) } } });
            var s = BuildReportSerializer.Summarize(BuildReportSerializer.Serialize(dto, detailed: false));
            var message = (string)DictAt(ListOf(s, "errors"), 0)["message"];
            Assert.Less(message.Length, 500);
            StringAssert.EndsWith("(truncated)", message);
        }

        [Test]
        public void Summary_WorksOnARecordReadBackFromDisk()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "UnityMCPTests_summary_" + System.Guid.NewGuid().ToString("N"));
            var original = StatusFileStore.Directory;
            StatusFileStore.Directory = dir;
            try
            {
                var record = BuildReportSerializer.Serialize(LargeDto(), detailed: true);
                record["status"] = "completed";
                record["buildTimeMs"] = 86400.0;
                Assert.IsTrue(StatusFileStore.Write("summary_roundtrip", record));
                var s = BuildReportSerializer.Summarize(StatusFileStore.Read("summary_roundtrip"));
                Assert.AreEqual(132L, s["warningCount"]);
                Assert.AreEqual(20L, s["packedAssetCount"]);
                Assert.AreEqual(1500L, DictAt(ListOf(s, "packedAssets"), 0)["entryCount"]);
                Assert.AreEqual(1234L, System.Convert.ToInt64(s["totalSizeBytes"]));
                Assert.AreEqual(true, s["succeeded"]);
            }
            finally
            {
                StatusFileStore.Directory = original;
                try { System.IO.Directory.Delete(dir, true); } catch (System.IO.IOException) { }
            }
        }

        [Test]
        public void Summary_OfAnInterruptedRecord_ToleratesMissingSections()
        {
            var record = new Dictionary<string, object>
            {
                { "buildId", "build_1" }, { "status", "completed" }, { "result", "Unknown" }, { "succeeded", false },
                { "failureKind", "interrupted" }, { "interrupted", true }, { "target", "StandaloneWindows64" },
                { "errors", new List<object> { new Dictionary<string, object> { { "message", "The editor reloaded its scripting domain before the build finished." } } } },
                { "errorCount", 1 }
            };
            var s = BuildReportSerializer.Summarize(record);
            Assert.AreEqual(false, s["succeeded"]);
            Assert.AreEqual("interrupted", s["failureKind"]);
            Assert.AreEqual(true, s["interrupted"]);
            Assert.AreEqual(1L, s["errorCount"]);
            Assert.AreEqual(0L, s["warningCount"]);
            Assert.IsFalse(s.ContainsKey("packedAssets"));
            Assert.IsFalse(s.ContainsKey("stepCount"));
        }

        [Test]
        public void Summary_OfAThrownFailureRecord_KeepsItsErrors()
        {
            var record = new Dictionary<string, object>
            {
                { "status", "completed" }, { "result", "Failed" }, { "failureKind", "exception" }, { "exceptionType", "ArgumentException" },
                { "errors", new List<object> { new Dictionary<string, object> { { "message", "BuildPipeline.BuildPlayer threw ArgumentException: bad scene" } } } },
                { "errorCount", 1L }, { "warnings", new List<object>() }, { "warningCount", 0 },
                { "steps", new List<object>() }, { "files", new List<object>() }, { "fileCount", 0 }
            };
            var s = BuildReportSerializer.Summarize(record);
            Assert.AreEqual(false, s["succeeded"]);
            Assert.AreEqual("ArgumentException", s["exceptionType"]);
            StringAssert.Contains("bad scene", (string)DictAt(ListOf(s, "errors"), 0)["message"]);
            Assert.IsFalse(((string)s["hint"]).Contains("build_report"), "no reportPath, so no build_report hint");
        }

        [Test]
        public void PackedContents_OmitNullTypeAndGuid()
        {
            var dto = Dto();
            dto.PackedAssets.Add(new PackedAssetDto { BundlePath = "b", Contents = { new PackedContentDto { AssetPath = "Assets/x", SizeBytes = 1 } } });

            var c = DictAt(ListOf(DictAt(ListOf(BuildReportSerializer.Serialize(dto, detailed: true), "packedAssets"), 0), "contents"), 0);
            Assert.AreEqual("Assets/x", c["assetPath"]);
            Assert.IsFalse(c.ContainsKey("type"));
            Assert.IsFalse(c.ContainsKey("guid"));
        }

        [Test]
        public void NullEntries_AreIgnored()
        {
            var dto = Dto();
            dto.Files.Add(null);
            dto.Steps.Add(null);
            dto.Steps.Add(new BuildStepDto { Name = "s", Messages = { null } });
            dto.PackedAssets.Add(null);

            var d = BuildReportSerializer.Serialize(dto, detailed: true);
            Assert.AreEqual(0, d["fileCount"]);
            Assert.AreEqual(1, ListOf(d, "steps").Count);
            Assert.IsEmpty(ListOf(d, "packedAssets"));
        }
    }
}
