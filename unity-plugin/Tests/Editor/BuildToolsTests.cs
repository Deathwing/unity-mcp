// BuildToolsTests — manage_build without building a player: option parsing
// and display, Unity's reserved output directories, the build runner through
// its BuildPlayer seam (no-report and thrown failures, console capture, the
// retained uncapped report), build_status summary/full, build_report, and the
// standalone subtarget with its install check (BuildSupport.ProbeOverride
// stands in for the editor's installed modules).

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

using NUnit.Framework;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.TestTools;

using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class BuildToolsTests
    {
        private const string SceneFolder = "Assets/__UnityMcpBuildTests";
        private const string ScenePath = SceneFolder + "/BuildToolsTest.unity";
        private const string OutputPath = "Temp/UnityMcpBuildTests/Game.exe";

        private string _originalDir;
        private string _tempDir;
        private StandaloneBuildSubtarget _originalSubtarget;

        // Every standalone target with player and server, Mono and IL2CPP: the
        // support check passes unless a test installs a narrower matrix.
        private static readonly string[] AllVariations =
        {
            "x64_player_development_mono", "x64_player_nondevelopment_mono", "x64_player_development_il2cpp", "x64_player_nondevelopment_il2cpp",
            "x64_server_development_mono", "x64_server_nondevelopment_mono", "x64_server_development_il2cpp", "x64_server_nondevelopment_il2cpp",
            "mono", "il2cpp"
        };

        // A machine seen in the field (Unity 6000.6.4f1): Windows has player
        // variations only, Linux has Dedicated Server variations only.
        private static readonly string[] WindowsPlayerOnly =
        {
            "il2cpp", "mono",
            "win32_player_development_il2cpp", "win32_player_development_mono", "win32_player_nondevelopment_il2cpp", "win32_player_nondevelopment_mono",
            "win64_player_development_il2cpp", "win64_player_development_mono", "win64_player_nondevelopment_il2cpp", "win64_player_nondevelopment_mono",
            "win_arm64_player_development_il2cpp", "win_arm64_player_development_mono", "win_arm64_player_nondevelopment_il2cpp", "win_arm64_player_nondevelopment_mono"
        };
        private static readonly string[] LinuxServerOnly =
        {
            "il2cpp", "mono",
            "linux64_server_development_il2cpp", "linux64_server_development_mono", "linux64_server_nondevelopment_il2cpp", "linux64_server_nondevelopment_mono",
            "linuxarm64_server_development_il2cpp", "linuxarm64_server_nondevelopment_il2cpp"
        };

        private static (bool, IList<string>) AllInstalled(BuildTarget t) => (true, BuildSupport.IsStandalone(t) ? AllVariations : null);

        private static (bool, IList<string>) WindowsPlayerLinuxServerMachine(BuildTarget t)
        {
            switch (t)
            {
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64: return (true, WindowsPlayerOnly);
                case BuildTarget.StandaloneLinux64: return (true, LinuxServerOnly);
                default: return (false, null);
            }
        }

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            if (!AssetDatabase.IsValidFolder(SceneFolder)) AssetDatabase.CreateFolder("Assets", "__UnityMcpBuildTests");
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.IsTrue(EditorSceneManager.SaveScene(scene, ScenePath));
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(SceneFolder);
        }

        [SetUp]
        public void SetUp()
        {
            _originalDir = StatusFileStore.Directory;
            _tempDir = Path.Combine(Path.GetTempPath(), "UnityMCPTests_build_" + Guid.NewGuid().ToString("N"));
            StatusFileStore.Directory = _tempDir;
            BuildTools.BuildPlayerOverride = null;
            BuildSupport.ProbeOverride = AllInstalled;
            _originalSubtarget = EditorUserBuildSettings.standaloneBuildSubtarget;
        }

        [TearDown]
        public void TearDown()
        {
            BuildTools.BuildPlayerOverride = null;
            BuildSupport.ProbeOverride = null;
            if (EditorUserBuildSettings.standaloneBuildSubtarget != _originalSubtarget)
                EditorUserBuildSettings.standaloneBuildSubtarget = _originalSubtarget;
            StatusFileStore.Directory = _originalDir;
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch (IOException) { }
        }

        private static List<object> Opts(params object[] names) => new List<object>(names);
        private static List<object> ListOf(Dictionary<string, object> d, string key) => (List<object>)d[key];
        private static Dictionary<string, object> Problem(Dictionary<string, object> err, string name) =>
            ListOf(err, "argProblems").Cast<Dictionary<string, object>>().First(p => (string)p["name"] == name);

        private static Dictionary<string, object> Build(params (string key, object value)[] extra)
        {
            var args = new List<(string, object)> { ("action", "build"), ("scenes", L(ScenePath)), ("outputPath", OutputPath) };
            args.AddRange(extra);
            return Exec("manage_build", args.ToArray());
        }

        private static BuildPlayerOptions PlayerOptions(string output = "C:/Builds/Win/Game.exe", BuildOptions options = BuildOptions.None) =>
            new BuildPlayerOptions { scenes = new[] { ScenePath }, locationPathName = output, target = BuildTarget.StandaloneWindows64, options = options };

        private static BuildReportDto Report(string result = "Succeeded", int contents = 0)
        {
            var dto = new BuildReportDto { Result = result, Platform = "StandaloneWindows64", OutputPath = "C:/Builds/Win/Game.exe", TotalSizeBytes = 99, BuildTimeMs = 5, ReportGuid = "abc" };
            dto.Steps.Add(new BuildStepDto { Name = "quiet step", DurationMs = 3 });
            if (contents > 0)
            {
                var bundle = new PackedAssetDto { BundlePath = "sharedassets0.assets" };
                for (var i = 0; i < contents; i++)
                    bundle.Contents.Add(new PackedContentDto { AssetPath = $"Assets/Art/a{i}.png", Type = "Texture2D", Guid = $"g{i}", SizeBytes = 1000 + i });
                bundle.Contents.Add(new PackedContentDto { AssetPath = "Assets/Anim/Tiny.anim", Type = "AnimationClip", Guid = "tiny", SizeBytes = 1 });
                bundle.Contents.Add(new PackedContentDto { AssetPath = "", Type = "Shader", SizeBytes = 2 });
                dto.PackedAssets.Add(bundle);
                dto.PackedAssets.Add(new PackedAssetDto { BundlePath = "level0", Contents = { new PackedContentDto { AssetPath = "Assets/Anim/Tiny.anim", Type = "AnimationClip", Guid = "tiny", SizeBytes = 3 } } });
            }
            return dto;
        }

        // ─── options ─────────────────────────────────────────────

        [Test]
        public void Options_ShowExactlyTheRequestedNames_AndTheirMask()
        {
            var parsed = BuildOptionNames.Parse(Opts("Development", "DetailedBuildReport"));
            CollectionAssert.AreEqual(new[] { "Development", "DetailedBuildReport" }, parsed.Names);
            Assert.AreEqual((long)(BuildOptions.Development | BuildOptions.DetailedBuildReport), parsed.Mask);
            Assert.IsTrue(parsed.Development);
            Assert.IsEmpty(parsed.Problems);
            Assert.IsEmpty(parsed.Warnings);
        }

        [Test]
        public void Options_AreCaseInsensitive_AndDeduplicated()
        {
            var parsed = BuildOptionNames.Parse(Opts("development", " DEVELOPMENT ", "allowdebugging"));
            CollectionAssert.AreEqual(new[] { "Development", "AllowDebugging" }, parsed.Names);
            Assert.AreEqual((long)(BuildOptions.Development | BuildOptions.AllowDebugging), parsed.Mask);
        }

        [TestCase("Il2CPP")]
        [TestCase("CompressTextures")]
        [TestCase("StripDebugSymbols")]
        [TestCase("ForceOptimizeScriptCompilation")]
        public void Options_NoOpObsoleteNames_AreRejected(string name)
        {
            var parsed = BuildOptionNames.Parse(Opts(name));
            Assert.AreEqual(0L, parsed.Mask);
            Assert.IsEmpty(parsed.Names);
            var problem = (Dictionary<string, object>)parsed.Problems.Single();
            Assert.AreEqual("obsolete", problem["kind"]);
            Assert.AreEqual("options", problem["name"]);
            StringAssert.Contains(name, (string)problem["message"]);
        }

        // Which flags are no-ops differs between Unity versions (ForceEnableAssertions
        // still works in 6000.6 but is an [Obsolete(error)] no-op on trunk), so the
        // rule is checked against this editor's own enum.
        [Test]
        public void Options_EveryNoOpFieldOfThisEditor_IsRejected_AndEveryOtherIsAccepted()
        {
            foreach (var field in typeof(BuildOptions).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (field.Name == "None") continue;
                var obsolete = field.GetCustomAttribute<ObsoleteAttribute>();
                var noOp = Convert.ToInt64(field.GetRawConstantValue()) == 0 || (obsolete != null && obsolete.IsError);
                var parsed = BuildOptionNames.Parse(Opts(field.Name));
                if (noOp)
                {
                    Assert.AreEqual("obsolete", ((Dictionary<string, object>)parsed.Problems.Single())["kind"], field.Name);
                    Assert.AreEqual(0L, parsed.Mask, field.Name);
                }
                else
                {
                    Assert.IsEmpty(parsed.Problems, field.Name);
                    Assert.AreEqual(Convert.ToInt64(field.GetRawConstantValue()), parsed.Mask, field.Name);
                }
            }
        }

        [Test]
        public void Options_Il2CPP_PointsAtTheScriptingBackendSetting()
        {
            var problem = (Dictionary<string, object>)BuildOptionNames.Parse(Opts("il2cpp")).Problems.Single();
            StringAssert.Contains("scripting backend", (string)problem["message"]);
        }

        [Test]
        public void Options_RenamedFlag_MapsToItsCurrentName()
        {
            var parsed = BuildOptionNames.Parse(Opts("SymlinkLibraries"));
            CollectionAssert.AreEqual(new[] { "SymlinkSources" }, parsed.Names);
            Assert.AreEqual((long)BuildOptions.SymlinkSources, parsed.Mask);
            StringAssert.Contains("SymlinkSources", parsed.Warnings.Single());
            Assert.IsEmpty(parsed.Problems);
        }

        [Test]
        public void Options_DeprecatedButWorkingFlag_IsAcceptedWithAWarning()
        {
#pragma warning disable CS0618
            var headless = (long)BuildOptions.EnableHeadlessMode;
#pragma warning restore CS0618
            var parsed = BuildOptionNames.Parse(Opts("EnableHeadlessMode"));
            CollectionAssert.AreEqual(new[] { "EnableHeadlessMode" }, parsed.Names);
            Assert.AreEqual(headless, parsed.Mask);
            Assert.IsEmpty(parsed.Problems);
            StringAssert.Contains("deprecated", parsed.Warnings.Single());
        }

        [Test]
        public void Options_UnknownOrNumeric_AreInvalidEnum()
        {
            var parsed = BuildOptionNames.Parse(Opts("Developmnt", "1", "Development,AllowDebugging"));
            Assert.AreEqual(3, parsed.Problems.Count);
            Assert.IsTrue(parsed.Problems.Cast<Dictionary<string, object>>().All(p => (string)p["kind"] == "invalidEnum" && p.ContainsKey("validValues")));
        }

        [Test]
        public void Options_ValidNames_ListNoObsoleteOrZeroField()
        {
            var valid = BuildOptionNames.ValidNames().Cast<string>().ToList();
            CollectionAssert.Contains(valid, "Development");
            CollectionAssert.Contains(valid, "DetailedBuildReport");
            foreach (var name in valid)
            {
                var field = typeof(BuildOptions).GetField(name);
                Assert.IsNull(field.GetCustomAttribute<ObsoleteAttribute>(), name);
                Assert.AreNotEqual(0L, Convert.ToInt64(field.GetRawConstantValue()), name);
            }
            CollectionAssert.DoesNotContain(valid, "None");
            CollectionAssert.DoesNotContain(valid, "InstallInBuildFolder");
        }

        [Test]
        public void DryRun_ShowsCanonicalOptions_MaskBackendAndDevelopment()
        {
            var r = Build(("options", Opts("Development", "DetailedBuildReport")), ("dryRun", true));
            AssertOk(r);
            CollectionAssert.AreEqual(new object[] { "Development", "DetailedBuildReport" }, ListOf(r, "options"));
            var would = (string)r["would"];
            StringAssert.Contains("Development|DetailedBuildReport", would);
            foreach (var alias in new[] { "Il2CPP", "ShaderLivelinkSupport", "CompressTextures", "ForceOptimizeScriptCompilation", "StripDebugSymbols" })
            {
                StringAssert.DoesNotContain(alias, would);
                CollectionAssert.DoesNotContain(ListOf(r, "options"), alias);
            }
            Assert.AreEqual((long)(BuildOptions.Development | BuildOptions.DetailedBuildReport), Convert.ToInt64(r["optionsMask"]));
            Assert.AreEqual(true, r["development"]);
            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            Assert.AreEqual(PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(group)).ToString(), r["scriptingBackend"]);
        }

        [Test]
        public void DryRun_ObsoleteOption_IsInvalidArgs()
        {
            var r = Build(("options", Opts("Development", "Il2CPP")), ("dryRun", true));
            AssertError(r, "INVALID_ARGS");
            Assert.AreEqual("obsolete", Problem(r, "options")["kind"]);
            Assert.IsFalse(r.ContainsKey("valid"));
        }

        [Test]
        public void DryRun_ShaderLivelinkSupport_UsesTheEditorsFlagDefinition()
        {
            // Unity 2022.3 has a working flag, and Unity 6 makes it a no-op.
            const string name = "ShaderLivelinkSupport";
            var field = typeof(BuildOptions).GetField(name);
            Assert.IsNotNull(field);
            var flag = Convert.ToInt64(field.GetRawConstantValue());
            var r = Build(("options", Opts("Development", name)), ("dryRun", true));

            if (flag == 0 || field.GetCustomAttribute<ObsoleteAttribute>()?.IsError == true)
            {
                AssertError(r, "INVALID_ARGS");
                var problem = Problem(r, "options");
                Assert.AreEqual("obsolete", problem["kind"]);
                StringAssert.Contains(name, (string)problem["message"]);
                return;
            }

            AssertOk(r);
            CollectionAssert.AreEqual(new[] { "Development", name }, ListOf(r, "options"));
            Assert.AreEqual((long)BuildOptions.Development | flag, Convert.ToInt64(r["optionsMask"]));
        }

        [Test]
        public void DryRun_DeprecatedHeadlessOption_WarnsInsteadOfFailing()
        {
            var r = Build(("options", Opts("EnableHeadlessMode")), ("dryRun", true));
            AssertOk(r);
            Assert.AreEqual(true, r["valid"]);
            StringAssert.Contains("EnableHeadlessMode", (string)ListOf(r, "optionWarnings")[0]);
        }

        // ─── output directory ────────────────────────────────────

        private const string Root = "C:/Proj/Game";
        private const string Desktop = "C:/Users/me/Desktop";

        private static void IgnoreBackslashPathOffWindows(string path)
        {
            if (path.Contains("\\") && Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("A backslash separates folders on Windows only.");
        }

        [TestCase("C:/Proj/Game/Library/owner-notes-work/x/x.exe", "Library")]
        [TestCase("c:\\proj\\game\\library\\x.exe", "Library")]
        [TestCase("C:/Proj/Game/Assets/Builds/x.exe", "Assets")]
        [TestCase("C:/Proj/Game/ProjectSettings/x", "ProjectSettings")]
        [TestCase("C:/Proj/Game/Packages/x/", "Packages")]
        [TestCase("C:/Proj/Game/UserSettings/x", "UserSettings")]
        [TestCase("C:/Proj/Game/LibraryBuilds/x.exe", "Library")]
        [TestCase("C:/Proj/Game/Assets2/x.exe", "Assets")]
        public void PathRules_ReservedDirectories_AreRefused(string path, string dir)
        {
            IgnoreBackslashPathOffWindows(path);
            Assert.IsFalse(BuildPathRules.Check(path, Root, Desktop, out var message));
            StringAssert.Contains($"'{dir}'", message);
        }

        [TestCase("C:/Proj/Game")]
        [TestCase("C:/Proj/Game/")]
        [TestCase("C:\\Proj\\Game\\.")]
        public void PathRules_ProjectRootItself_IsRefused(string path)
        {
            IgnoreBackslashPathOffWindows(path);
            Assert.IsFalse(BuildPathRules.Check(path, Root, Desktop, out var message));
            StringAssert.Contains("project root", message);
        }

        [TestCase("C:/Users/me/Desktop")]
        [TestCase("C:/Users/me/Desktop/")]
        public void PathRules_DesktopFolderItself_IsRefused(string path)
        {
            Assert.IsFalse(BuildPathRules.Check(path, Root, Desktop, out var message));
            StringAssert.Contains("desktop", message);
        }

        [TestCase("C:/Proj/Game/Builds/Win/x.exe")]
        [TestCase("C:/Proj/Game/Temp/x/x.exe")]
        [TestCase("C:/Users/me/Desktop/x.exe")]
        [TestCase("D:/Elsewhere/Library/x.exe")]
        public void PathRules_OrdinaryOutputPaths_AreAccepted(string path)
        {
            Assert.IsTrue(BuildPathRules.Check(path, Root, Desktop, out var message), message);
        }

        [Test]
        public void PathRules_MirrorAgreesWithUnity()
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            var paths = new[] { "Library/x/x.exe", "Assets/x.exe", "Builds/Win/x.exe", "Temp/x/x.exe", "LibraryBuilds/x.exe", "" }
                .Select(p => p.Length == 0 ? root : Path.Combine(root, p)).ToList();
            paths.Add(desktop);
            paths.Add(Path.Combine(desktop, "x.exe"));
            foreach (var path in paths)
            {
                if (!BuildPathRules.TryUnityCheck(path, out var unity, out _)) Assert.Ignore("Unity's IsBuildPathValid is not reachable in this editor.");
                Assert.AreEqual(unity, BuildPathRules.Check(path, root, desktop, out _), path);
            }
        }

        [Test]
        public void DryRun_LibraryOutput_IsInvalidArgs_BeforeAnythingIsQueued()
        {
            var r = Build(("outputPath", "Library/owner-notes-work/mcp-player/Game.exe"), ("dryRun", true));
            AssertError(r, "INVALID_ARGS");
            var problem = Problem(r, "outputPath");
            Assert.AreEqual("reservedDirectory", problem["kind"]);
            StringAssert.Contains("Library", (string)problem["message"]);
            StringAssert.Contains("Builds", (string)problem["suggestedOutputPath"]);
            Assert.IsFalse(r.ContainsKey("valid"));
            Assert.IsNull(StatusFileStore.Read(BuildTools.BuildStatusFile), "nothing may be queued");
        }

        [Test]
        public void RealBuild_LibraryOutputFromTheTeamReport_IsRefusedBeforeBuildPlayer()
        {
            // The exact output path that used to finish as completed/Unknown, without dryRun.
            var called = false;
            BuildTools.BuildPlayerOverride = o => { called = true; return Report(); };
            var r = Build(("outputPath", "Library/SpaceGameBuildCandidates/Windows/candidate-r1/SpaceGame-Multiplayer/SpaceGame-Multiplayer.exe"),
                ("options", Opts("Development", "DetailedBuildReport")));
            AssertError(r, "INVALID_ARGS");
            var problem = Problem(r, "outputPath");
            Assert.AreEqual("reservedDirectory", problem["kind"]);
            StringAssert.Contains("SpaceGame-Multiplayer.exe", (string)problem["message"]);
            StringAssert.Contains("Unity refuses to build to", (string)problem["message"]);
            Assert.IsFalse(called, "BuildPlayer must not run for a refused path");
            Assert.IsNull(StatusFileStore.Read(BuildTools.BuildStatusFile), "no build record, so no completed/Unknown");
        }

        // ─── build runner ────────────────────────────────────────

        [Test]
        public void NoReport_IsAFailedBuild_CarryingTheConsoleErrorAndTheRequest()
        {
            BuildTools.BuildPlayerOverride = o => { Debug.LogException(new ArgumentException("x is an invalid build path")); return null; };
            LogAssert.Expect(LogType.Exception, new Regex("ArgumentException: x is an invalid build path"));

            var identity = new Dictionary<string, object> { { "options", Opts("Development") }, { "optionsMask", (long)BuildOptions.Development } };
            var record = BuildTools.RunBuild("build_t1", PlayerOptions("C:/Builds/Win/Game.exe"), false, identity);

            Assert.AreEqual("completed", record["status"]);
            Assert.AreEqual("Failed", record["result"]);
            Assert.AreEqual(false, record["succeeded"]);
            Assert.AreEqual("noReport", record["failureKind"]);
            Assert.GreaterOrEqual(Convert.ToInt64(record["errorCount"]), 1);
            var first = (Dictionary<string, object>)ListOf(record, "errors")[0];
            StringAssert.Contains("x is an invalid build path", (string)first["message"]);
            Assert.AreEqual("ArgumentException", first["exceptionType"]);
            Assert.AreEqual("console", first["source"]);
            Assert.AreEqual("C:/Builds/Win/Game.exe", record["outputPath"]);
            Assert.AreEqual("C:/Builds/Win/Game.exe", record["requestedOutputPath"]);
            Assert.AreEqual("StandaloneWindows64", record["target"]);
            Assert.AreEqual((long)BuildOptions.Development, Convert.ToInt64(record["optionsMask"]));

            var status = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status"), ("buildId", "build_t1")));
            Assert.AreEqual("Failed", status["result"]);
            Assert.AreEqual(false, status["succeeded"]);
            Assert.AreEqual("noReport", status["failureKind"]);
            Assert.AreEqual("C:/Builds/Win/Game.exe", status["requestedOutputPath"]);
            StringAssert.Contains("x is an invalid build path", (string)((Dictionary<string, object>)ListOf(status, "errors")[0])["message"]);
        }

        [Test]
        public void NoReport_WithNothingLogged_StillHasAnError()
        {
            BuildTools.BuildPlayerOverride = o => null;
            var record = BuildTools.RunBuild("build_t2", PlayerOptions(), false, null);
            Assert.AreEqual("Failed", record["result"]);
            Assert.AreEqual(1L, Convert.ToInt64(record["errorCount"]));
            StringAssert.Contains("no BuildReport", (string)((Dictionary<string, object>)ListOf(record, "errors")[0])["message"]);
        }

        [Test]
        public void SyncBuild_WithoutReport_ReturnsAFailureEnvelopeWithTheSummary()
        {
            BuildTools.BuildPlayerOverride = o => { Debug.LogException(new ArgumentException("rejected path")); return null; };
            LogAssert.Expect(LogType.Exception, new Regex("rejected path"));

            var r = Build(("options", Opts("Development")));
            AssertError(r, "TOOL_ERROR");
            Assert.AreEqual(false, r["retryable"]);
            Assert.AreEqual("noReport", r["failureKind"]);
            Assert.AreEqual(false, r["succeeded"]);
            Assert.AreEqual("summary", r["detail"]);
            StringAssert.Contains("rejected path", (string)r["error"]);
            StringAssert.Contains("rejected path", (string)((Dictionary<string, object>)ListOf(r, "errors")[0])["message"]);
            StringAssert.EndsWith("Game.exe", (string)r["requestedOutputPath"]);
            CollectionAssert.AreEqual(new object[] { "Development" }, ListOf(r, "options"));
        }

        [Test]
        public void ThrownBuild_KeepsItsMessageAndExceptionType()
        {
            BuildTools.BuildPlayerOverride = o => throw new InvalidOperationException("Cannot start a new build");
            var record = BuildTools.RunBuild("build_t3", PlayerOptions(), false, null);
            Assert.AreEqual("Failed", record["result"]);
            Assert.AreEqual("exception", record["failureKind"]);
            Assert.AreEqual("InvalidOperationException", record["exceptionType"]);
            StringAssert.Contains("Cannot start a new build", (string)((Dictionary<string, object>)ListOf(record, "errors")[0])["message"]);
            Assert.AreEqual(false, record["succeeded"]);
        }

        [Test]
        public void SuccessfulBuild_KeepsNoConsoleNoise()
        {
            BuildTools.BuildPlayerOverride = o => { Debug.LogError("unrelated noise"); return Report(); };
            LogAssert.Expect(LogType.Error, "unrelated noise");
            var record = BuildTools.RunBuild("build_t4", PlayerOptions(), false, null);
            Assert.AreEqual(true, record["succeeded"]);
            Assert.IsEmpty(ListOf(record, "errors"));
            Assert.IsFalse(record.ContainsKey("logErrors"));
            Assert.IsFalse(record.ContainsKey("failureKind"));
            Assert.AreEqual("abc", record["reportGuid"]);
        }

        [Test]
        public void FailedReportWithoutErrors_BorrowsTheConsoleErrors()
        {
            BuildTools.BuildPlayerOverride = o => { Debug.LogError("Shader compiler crashed"); return Report("Failed"); };
            LogAssert.Expect(LogType.Error, "Shader compiler crashed");
            var record = BuildTools.RunBuild("build_t5", PlayerOptions(), false, null);
            Assert.AreEqual(false, record["succeeded"]);
            var first = (Dictionary<string, object>)ListOf(record, "errors").Single();
            Assert.AreEqual("Shader compiler crashed", first["message"]);
            Assert.AreEqual("console", first["source"]);
        }

        [Test]
        public void UnknownResult_IsNotSucceeded()
        {
            BuildTools.BuildPlayerOverride = o => Report("Unknown");
            var record = BuildTools.RunBuild("build_t6", PlayerOptions(), false, null);
            Assert.AreEqual(false, record["succeeded"]);
            AssertError(BuildTools.BuildResponse(record, full: false), "TOOL_ERROR");
        }

        // ─── build_status detail ─────────────────────────────────

        [Test]
        public void NativeReportCache_RechecksEvenWhenReplacementPreservesFileTimestamp()
        {
            var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Assert.IsTrue(BuildTools.NativeReportNeedsRead(stamp, null, 0));
            Assert.IsTrue(BuildTools.NativeReportNeedsRead(stamp.AddSeconds(1), stamp, 1));
            Assert.IsFalse(BuildTools.NativeReportNeedsRead(stamp, stamp, 29));
            Assert.IsTrue(BuildTools.NativeReportNeedsRead(stamp, stamp, 30));
        }

        [Test]
        public void BuildStatus_ExternalReportIsIndependentOfToolOwnedStatus()
        {
            var field = typeof(BuildTools).GetField("s_NativeReport", BindingFlags.NonPublic | BindingFlags.Static);
            var before = field.GetValue(null);
            var native = D(("available", true), ("reportGuid", "external"), ("result", "Succeeded"),
                ("acceptanceClaimed", false), ("source", "BuildReport.GetLatestReport"));
            try
            {
                field.SetValue(null, native);
                var idle = Exec("manage_build", ("action", "build_status"));
                Assert.AreEqual("idle", idle["status"]);
                Assert.AreEqual("manage_build", idle["statusSource"]);
                Assert.AreSame(native, idle["latestNativeReport"]);
                StringAssert.Contains("manage_build", (string)idle["note"]);

                StatusFileStore.Write(BuildTools.BuildStatusFile, D(("buildId", "tool"), ("status", "completed")));
                var completed = Exec("manage_build", ("action", "build_status"));
                Assert.AreEqual("tool", completed["buildId"]);
                Assert.AreSame(native, completed["latestNativeReport"]);
                var mismatch = Exec("manage_build", ("action", "build_status"), ("buildId", "external"));
                Assert.AreEqual("idle", mismatch["status"]);
            }
            finally { field.SetValue(null, before); }
        }

        [Test]
        public void BuildStatus_SummaryByDefault_FullOnRequest()
        {
            BuildTools.BuildPlayerOverride = o => Report(contents: 30);
            var sync = BuildTools.BuildResponse(BuildTools.RunBuild("build_t7", PlayerOptions(options: BuildOptions.DetailedBuildReport), true, null), full: false);
            AssertOk(sync);
            Assert.IsFalse(sync.ContainsKey("steps"));

            var summary = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status")));
            Assert.AreEqual("summary", summary["detail"]);
            Assert.AreEqual(true, summary["succeeded"]);
            Assert.IsFalse(summary.ContainsKey("steps"));
            Assert.IsFalse(summary.ContainsKey("files"));
            var bundle = (Dictionary<string, object>)ListOf(summary, "packedAssets")[0];
            Assert.IsFalse(bundle.ContainsKey("contents"));
            Assert.AreEqual(32L, Convert.ToInt64(bundle["entryCount"]));
            StringAssert.Contains("build_report", (string)summary["hint"]);
            Assert.IsTrue(summary.ContainsKey("reportPath"));

            var full = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status"), ("detail", "full")));
            var steps = ListOf(full, "steps");
            Assert.AreEqual(1, steps.Count, "full keeps steps that have no messages");
            Assert.AreEqual("quiet step", ((Dictionary<string, object>)steps[0])["name"]);
            var fullBundle = (Dictionary<string, object>)ListOf(full, "packedAssets")[0];
            Assert.AreEqual(BuildReportSerializer.MaxPackedContents, ListOf(fullBundle, "contents").Count);
            Assert.AreEqual(true, fullBundle["contentsTruncated"]);
        }

        [Test]
        public void BuildStatus_WhileBuilding_IsUnchanged()
        {
            StatusFileStore.Write(BuildTools.BuildStatusFile, new Dictionary<string, object>
            {
                { "buildId", "build_q" }, { "status", "building" }, { "buildStartedAt", DateTime.UtcNow.ToString("o") }
            });
            var r = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status")));
            Assert.AreEqual("building", r["status"]);
            Assert.IsFalse(r.ContainsKey("detail"));
            Assert.IsTrue(r.ContainsKey("elapsedMs"));
        }

        // ─── build_report ────────────────────────────────────────

        private void DetailedBuild(string id, int contents = 30)
        {
            BuildTools.BuildPlayerOverride = o => Report(contents: contents);
            BuildTools.RunBuild(id, PlayerOptions(options: BuildOptions.DetailedBuildReport), true, null);
        }

        private static Dictionary<string, object> Query(params (string key, object value)[] args)
        {
            var d = D(("action", "build_report"));
            foreach (var (k, v) in args) d[k] = v;
            return (Dictionary<string, object>)ToolRegistry.Execute("manage_build", d);
        }

        [Test]
        public void BuildReport_FindsASmallAssetTheCappedListOmits()
        {
            DetailedBuild("build_r1");
            var r = Query(("assetPath", "tiny"));
            AssertOk(r);
            Assert.AreEqual("build_r1", r["buildId"]);
            Assert.AreEqual(2, Convert.ToInt32(r["total"]));
            var rows = ListOf(r, "rows").Cast<Dictionary<string, object>>().ToList();
            CollectionAssert.AreEquivalent(new[] { "sharedassets0.assets", "level0" }, rows.Select(x => (string)x["bundlePath"]));
            Assert.IsTrue(rows.All(x => (string)x["assetPath"] == "Assets/Anim/Tiny.anim"));
            Assert.IsTrue(File.Exists((string)r["reportPath"]));

            var grouped = Query(("assetPath", "Assets/Anim/*.anim"), ("groupBy", "asset"));
            var row = (Dictionary<string, object>)ListOf(grouped, "rows").Single();
            Assert.AreEqual(2L, Convert.ToInt64(row["entryCount"]));
            Assert.AreEqual(4L, Convert.ToInt64(row["sizeBytes"]));
            Assert.AreEqual(2, ListOf(row, "bundles").Count);
        }

        [Test]
        public void BuildReport_PagesAndFiltersByBundleAndType()
        {
            DetailedBuild("build_r2");
            var page = Query(("bundle", "sharedassets"), ("assetType", "texture2d"), ("limit", 10));
            Assert.AreEqual(30, Convert.ToInt32(page["total"]));
            Assert.AreEqual(10, Convert.ToInt32(page["returned"]));
            Assert.AreEqual(10, Convert.ToInt32(page["nextOffset"]));
            var last = Query(("bundle", "sharedassets"), ("assetType", "Texture2D"), ("offset", 20), ("limit", 10));
            Assert.AreEqual(10, Convert.ToInt32(last["returned"]));
            Assert.IsFalse(last.ContainsKey("nextOffset"));
        }

        [Test]
        public void BuildReport_StaleBuildId_AnswersIdle()
        {
            DetailedBuild("build_r3");
            var r = Query(("buildId", "build_gone"));
            Assert.AreEqual("idle", r["status"]);
            StringAssert.Contains("build_gone", (string)r["note"]);
        }

        [Test]
        public void BuildReport_WithoutDetailedReport_SaysWhy()
        {
            BuildTools.BuildPlayerOverride = o => Report();
            BuildTools.RunBuild("build_r4", PlayerOptions(), false, new Dictionary<string, object> { { "optionsMask", 0L } });
            var r = Query();
            Assert.AreEqual("idle", r["status"]);
            StringAssert.Contains("DetailedBuildReport", (string)r["note"]);
        }

        [Test]
        public void BuildReport_ExportCopiesTheWholeReport_ButNotIntoAssets()
        {
            DetailedBuild("build_r5");
            var dest = Path.Combine(_tempDir, "export.json");
            var r = Query(("exportPath", dest), ("limit", 1));
            AssertOk(r);
            Assert.AreEqual(Path.GetFullPath(dest), r["exportedTo"]);
            var copy = MiniJSON.Deserialize(File.ReadAllText(dest)) as Dictionary<string, object>;
            var contents = ListOf((Dictionary<string, object>)ListOf(copy, "packedAssets")[0], "contents");
            Assert.AreEqual(32, contents.Count, "the export is uncapped");

            var refused = Query(("exportPath", "Assets/report.json"));
            AssertError(refused, "INVALID_ARGS");
            Assert.AreEqual("exportPath", Problem(refused, "exportPath")["name"]);
        }

        [Test]
        public void RetainedReports_ArePrunedToTheLatestTwo()
        {
            DetailedBuild("build_p1");
            File.SetLastWriteTimeUtc(StatusFileStore.PathFor(BuildTools.ReportFilePrefix + "build_p1"), DateTime.UtcNow.AddMinutes(-2));
            DetailedBuild("build_p2");
            File.SetLastWriteTimeUtc(StatusFileStore.PathFor(BuildTools.ReportFilePrefix + "build_p2"), DateTime.UtcNow.AddMinutes(-1));
            DetailedBuild("build_p3");
            var left = Directory.GetFiles(_tempDir, BuildTools.ReportFilePrefix + "*.json").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n).ToList();
            CollectionAssert.AreEqual(new[] { "build_report_build_p2", "build_report_build_p3" }, left);
        }

        // ─── standalone subtarget ───────────────

        /// <summary>Records the requested options and simulates a standalone build changing the editor setting.</summary>
        private Func<BuildPlayerOptions, BuildReportDto> CapturingBuild(List<BuildPlayerOptions> calls, string reportedSubtarget = null) => o =>
        {
            calls.Add(o);
            if (BuildSupport.IsStandalone(o.target))
                EditorUserBuildSettings.standaloneBuildSubtarget = (StandaloneBuildSubtarget)o.subtarget;
            var dto = Report();
            dto.Subtarget = reportedSubtarget ?? (o.subtarget == (int)StandaloneBuildSubtarget.Server ? "server" : "player");
            return dto;
        };

        [Test]
        public void Subtarget_Absent_BuildsAPlayer_EvenWhenTheEditorSaysServer_AndLeavesTheEditorSetting()
        {
            // A dedicated-server build left the editor at Server.
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
            var calls = new List<BuildPlayerOptions>();
            BuildTools.BuildPlayerOverride = CapturingBuild(calls);

            var r = Build(("platform", "StandaloneWindows64"), ("options", Opts("Development", "DetailedBuildReport")));

            AssertOk(r);
            Assert.AreEqual((int)StandaloneBuildSubtarget.Player, calls.Single().subtarget, "The Player value is passed even when the editor is set to Server");
            Assert.AreEqual("player", r["subtarget"]);
            Assert.AreEqual("default", r["subtargetSource"]);
            Assert.AreEqual("player", r["reportedSubtarget"]);
            Assert.AreEqual("server", r["editorSubtarget"]);
            StringAssert.Contains("not inherited", (string)r["subtargetNote"]);
            StringAssert.Contains("subtarget:'server'", (string)r["subtargetNote"]);
            Assert.AreEqual("server", r["editorSubtargetRestored"]);
            Assert.IsFalse(r.ContainsKey("subtargetMismatch"));
            Assert.AreEqual(StandaloneBuildSubtarget.Server, EditorUserBuildSettings.standaloneBuildSubtarget, "the editor setting is left as it was");

            var status = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status")));
            Assert.AreEqual("summary", status["detail"]);
            Assert.AreEqual("player", status["subtarget"]);
            Assert.AreEqual("default", status["subtargetSource"]);
            Assert.AreEqual("server", status["editorSubtarget"]);
            var full = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status"), ("detail", "full")));
            Assert.AreEqual("player", full["subtarget"]);
            Assert.AreEqual("player", full["reportedSubtarget"]);
            Assert.AreEqual("player", Query()["subtarget"], "build_report names it too");
        }

        [Test]
        public void Subtarget_ExplicitServer_IsPassedPerBuild_AndReported()
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Player;
            var calls = new List<BuildPlayerOptions>();
            BuildTools.BuildPlayerOverride = CapturingBuild(calls);

            var r = Build(("platform", "StandaloneLinux64"), ("subtarget", "SERVER"), ("options", Opts("Development")));

            AssertOk(r);
            Assert.AreEqual((int)StandaloneBuildSubtarget.Server, calls.Single().subtarget);
            Assert.AreEqual(BuildTarget.StandaloneLinux64, calls.Single().target);
            Assert.AreEqual("server", r["subtarget"]);
            Assert.AreEqual("explicit", r["subtargetSource"]);
            Assert.AreEqual("server", r["reportedSubtarget"]);
            StringAssert.Contains("as requested", (string)r["subtargetNote"]);
            Assert.AreEqual(StandaloneBuildSubtarget.Player, EditorUserBuildSettings.standaloneBuildSubtarget, "BuildPlayer's change is undone");
            Assert.AreEqual("server", ((Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status"))))["subtarget"]);
        }

        [Test]
        public void Subtarget_MatchingTheEditor_CarriesNoNote()
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Player;
            BuildTools.BuildPlayerOverride = CapturingBuild(new List<BuildPlayerOptions>());
            var r = Build(("platform", "StandaloneWindows64"), ("subtarget", "player"));
            AssertOk(r);
            Assert.AreEqual("explicit", r["subtargetSource"]);
            Assert.IsFalse(r.ContainsKey("subtargetNote"));
            Assert.IsFalse(r.ContainsKey("editorSubtarget"));
            Assert.IsFalse(r.ContainsKey("editorSubtargetRestored"));
        }

        [Test]
        public void Subtarget_InvalidValue_IsInvalidArgs()
        {
            var called = false;
            BuildTools.BuildPlayerOverride = o => { called = true; return Report(); };
            var r = Build(("platform", "StandaloneWindows64"), ("subtarget", "headless"));
            AssertError(r, "INVALID_ARGS");
            var problem = Problem(r, "subtarget");
            Assert.AreEqual("invalidEnum", problem["kind"]);
            CollectionAssert.AreEquivalent(new object[] { "player", "server" }, (List<object>)problem["allowed"]);
            Assert.IsFalse(called);
        }

        [TestCase("Android")]
        [TestCase("WebGL")]
        public void Subtarget_OnANonStandalonePlatform_IsInvalidArgs(string platform)
        {
            var r = Build(("platform", platform), ("subtarget", "server"), ("dryRun", true));
            AssertError(r, "INVALID_ARGS");
            var problem = Problem(r, "subtarget");
            Assert.AreEqual("notApplicable", problem["kind"]);
            StringAssert.Contains("standalone", (string)problem["message"]);
        }

        [Test]
        public void NonStandaloneBuild_HasNoSubtarget()
        {
            var calls = new List<BuildPlayerOptions>();
            BuildTools.BuildPlayerOverride = CapturingBuild(calls);
            var r = Build(("platform", "Android"), ("dryRun", true));
            AssertOk(r);
            Assert.IsFalse(r.ContainsKey("subtarget"));
            Assert.IsFalse(r.ContainsKey("subtargetSource"));
        }

        [Test]
        public void DryRun_PreviewsTheEffectiveSubtarget()
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
            var r = Build(("platform", "StandaloneWindows64"), ("dryRun", true));
            AssertOk(r);
            Assert.AreEqual("player", r["subtarget"]);
            Assert.AreEqual("default", r["subtargetSource"]);
            Assert.AreEqual("server", r["editorSubtarget"]);
            Assert.AreEqual("variations", r["supportBasis"]);
            StringAssert.Contains("StandaloneWindows64 player", (string)r["would"]);
        }

        [Test]
        public void UnsupportedSubtarget_IsRefusedBeforeBuildPlayer_Fast()
        {
            // Windows Dedicated Server is not installed; the build used to run every preprocessor first.
            BuildSupport.ProbeOverride = WindowsPlayerLinuxServerMachine;
            var called = false;
            BuildTools.BuildPlayerOverride = o => { called = true; return Report(); };

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = Build(("platform", "StandaloneWindows64"), ("subtarget", "server"), ("options", Opts("Development", "DetailedBuildReport")));
            sw.Stop();

            AssertError(r, "BUILD_SUBTARGET_UNSUPPORTED");
            Assert.IsFalse(called, "BuildPlayer (and so every preprocessor) must not run");
            Assert.Less(sw.ElapsedMilliseconds, 5000, "admission is a directory listing, not a build");
            Assert.AreEqual(false, r["retryable"]);
            Assert.AreEqual(true, r["rejectedBeforeBuild"]);
            Assert.AreEqual("StandaloneWindows64", r["target"]);
            Assert.AreEqual("server", r["subtarget"]);
            Assert.AreEqual("explicit", r["subtargetSource"]);
            Assert.AreEqual("Windows Dedicated Server Build Support", r["missingModule"]);
            Assert.AreEqual("windows-server", r["moduleId"]);
            Assert.AreEqual("variations", r["supportBasis"]);
            CollectionAssert.AreEqual(new object[] { "player" }, ListOf(r, "installedSubtargets"));
            StringAssert.Contains("Dedicated Server", (string)r["error"]);
            StringAssert.Contains("Nothing was built", (string)r["error"]);
            StringAssert.Contains("Windows Dedicated Server Build Support", (string)r["suggestion"]);
            StringAssert.Contains("subtarget:'player'", (string)r["suggestion"]);
            var problem = Problem(r, "subtarget");
            Assert.AreEqual("subtargetNotInstalled", problem["kind"]);
            Assert.AreEqual("Windows Dedicated Server Build Support", problem["missingModule"]);
            Assert.IsNull(StatusFileStore.Read(BuildTools.BuildStatusFile), "nothing was queued or recorded");
        }

        [Test]
        public void UnsupportedSubtarget_IsRefusedForAsyncAndDryRunAlike()
        {
            BuildSupport.ProbeOverride = WindowsPlayerLinuxServerMachine;
            var called = false;
            BuildTools.BuildPlayerOverride = o => { called = true; return Report(); };

            AssertError(Build(("platform", "StandaloneWindows64"), ("subtarget", "server"), ("async", true)), "BUILD_SUBTARGET_UNSUPPORTED");
            AssertError(Build(("platform", "StandaloneWindows64"), ("subtarget", "server"), ("dryRun", true)), "BUILD_SUBTARGET_UNSUPPORTED");
            Assert.IsNull(StatusFileStore.Read(BuildTools.BuildStatusFile), "nothing was queued");
            Assert.IsFalse(called);
            // A new build is not blocked by a refused one.
            AssertOk(Build(("platform", "StandaloneWindows64"), ("dryRun", true)));
        }

        [Test]
        public void DefaultPlayer_WithoutAPlayerModule_IsRefused_AndPointsAtTheServer()
        {
            // Linux with the Dedicated Server module only: the default player cannot be built.
            BuildSupport.ProbeOverride = WindowsPlayerLinuxServerMachine;
            var called = false;
            BuildTools.BuildPlayerOverride = o => { called = true; return Report(); };

            var r = Build(("platform", "StandaloneLinux64"));

            AssertError(r, "BUILD_SUBTARGET_UNSUPPORTED");
            Assert.IsFalse(called);
            Assert.AreEqual("player", r["subtarget"]);
            Assert.AreEqual("default", r["subtargetSource"]);
            StringAssert.StartsWith("Linux Build Support (", (string)r["missingModule"]);
            StringAssert.Contains("subtarget:'server'", (string)r["suggestion"]);
            CollectionAssert.AreEqual(new object[] { "server" }, ListOf(r, "installedSubtargets"));
        }

        [Test]
        public void InstalledServer_PassesTheSameMachine()
        {
            BuildSupport.ProbeOverride = WindowsPlayerLinuxServerMachine;
            var calls = new List<BuildPlayerOptions>();
            BuildTools.BuildPlayerOverride = CapturingBuild(calls);
            AssertOk(Build(("platform", "StandaloneLinux64"), ("subtarget", "server"), ("options", Opts("Development"))));
            AssertOk(Build(("platform", "StandaloneWindows64"), ("options", Opts("Development"))));
            CollectionAssert.AreEqual(new[] { (int)StandaloneBuildSubtarget.Server, (int)StandaloneBuildSubtarget.Player }, calls.Select(c => c.subtarget));
        }

        [Test]
        public void ServerBuild_JudgesAndReportsTheDedicatedServersOwnScriptingBackend()
        {
            // Unity builds a Dedicated Server with the PlayerSettings of NamedBuildTarget.Server,
            // a setting of its own: admission and the reported scriptingBackend must not read the player's.
            var standaloneBackend = PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone);
            if (standaloneBackend != ScriptingImplementation.Mono2x && standaloneBackend != ScriptingImplementation.IL2CPP)
                Assert.Ignore($"The standalone scripting backend {standaloneBackend} has no Variations token.");
            var serverBackend = standaloneBackend == ScriptingImplementation.IL2CPP ? ScriptingImplementation.Mono2x : ScriptingImplementation.IL2CPP;
            string Token(ScriptingImplementation b) => b == ScriptingImplementation.IL2CPP ? "il2cpp" : "mono";
            IList<string> ServerOnly(ScriptingImplementation b) => new[] { $"linux64_server_development_{Token(b)}", $"linux64_server_nondevelopment_{Token(b)}" };

            // Only the Server setting is changed: the standalone one belongs to the active target.
            var originalServerBackend = PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Server);
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Player;
            IList<string> linuxVariations = null;
            BuildSupport.ProbeOverride = t => t == BuildTarget.StandaloneLinux64 ? (true, linuxVariations) : AllInstalled(t);
            var calls = new List<BuildPlayerOptions>();
            BuildTools.BuildPlayerOverride = CapturingBuild(calls);
            try
            {
                PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Server, serverBackend);

                // Only the Server's backend is installed: admitted, and reported as that backend.
                linuxVariations = ServerOnly(serverBackend);
                var preview = Build(("platform", "StandaloneLinux64"), ("subtarget", "server"), ("options", Opts("Development")), ("dryRun", true));
                AssertOk(preview);
                Assert.AreEqual(serverBackend.ToString(), preview["scriptingBackend"]);
                var built = Build(("platform", "StandaloneLinux64"), ("subtarget", "server"), ("options", Opts("Development")));
                AssertOk(built);
                Assert.AreEqual(serverBackend.ToString(), built["scriptingBackend"]);
                Assert.AreEqual(1, calls.Count);

                // Only the player's backend is installed for the server: refused before BuildPlayer.
                linuxVariations = ServerOnly(standaloneBackend);
                var refused = Build(("platform", "StandaloneLinux64"), ("subtarget", "server"), ("options", Opts("Development")));
                AssertError(refused, "BUILD_SUBTARGET_UNSUPPORTED");
                Assert.AreEqual(1, calls.Count, "refused before BuildPlayer");
                Assert.AreEqual("server", refused["subtarget"]);
                StringAssert.Contains($"the {serverBackend} scripting backend", (string)refused["error"]);
                StringAssert.Contains("NamedBuildTarget.Server", (string)refused["error"]);
                Assert.AreEqual("Linux Dedicated Server Build Support", refused["missingModule"]);

                // A player build keeps reading the standalone setting.
                var player = Build(("platform", "StandaloneWindows64"), ("dryRun", true));
                AssertOk(player);
                Assert.AreEqual(standaloneBackend.ToString(), player["scriptingBackend"]);
            }
            finally
            {
                PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Server, originalServerBackend);
            }
        }

        [Test]
        public void MissingPlatformModule_IsBuildTargetUnsupported()
        {
            BuildSupport.ProbeOverride = WindowsPlayerLinuxServerMachine;
            var called = false;
            BuildTools.BuildPlayerOverride = o => { called = true; return Report(); };

            var r = Build(("platform", "Android"));

            AssertError(r, "BUILD_TARGET_UNSUPPORTED");
            Assert.IsFalse(called);
            Assert.AreEqual("Android Build Support", r["missingModule"]);
            Assert.AreEqual("android", r["moduleId"]);
            Assert.AreEqual("notInstalled", Problem(r, "platform")["kind"]);
            Assert.IsFalse(r.ContainsKey("subtarget"));

            var mac = Build(("platform", "StandaloneOSX"), ("subtarget", "server"));
            AssertError(mac, "BUILD_TARGET_UNSUPPORTED");
            Assert.AreEqual("Mac Dedicated Server Build Support", mac["missingModule"]);
            Assert.AreEqual("server", mac["subtarget"]);
        }

        [Test]
        public void UnsupportedTarget_WithOtherArgProblems_IsInvalidArgs_ListingBoth()
        {
            BuildSupport.ProbeOverride = WindowsPlayerLinuxServerMachine;
            var r = Build(("platform", "StandaloneWindows64"), ("subtarget", "server"), ("outputPath", "Library/x/Game.exe"));
            AssertError(r, "INVALID_ARGS");
            Assert.AreEqual("reservedDirectory", Problem(r, "outputPath")["kind"]);
            Assert.AreEqual("subtargetNotInstalled", Problem(r, "subtarget")["kind"]);
        }

        [Test]
        public void EditorSubtarget_IsRestoredWhenTheBuildThrows()
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
            BuildTools.BuildPlayerOverride = o =>
            {
                EditorUserBuildSettings.standaloneBuildSubtarget = (StandaloneBuildSubtarget)o.subtarget;
                throw new InvalidOperationException("Cannot start a new build");
            };
            var r = Build(("platform", "StandaloneWindows64"), ("options", Opts("Development")));
            AssertError(r, "TOOL_ERROR");
            Assert.AreEqual("player", r["subtarget"]);
            Assert.AreEqual("server", r["editorSubtargetRestored"]);
            Assert.AreEqual(StandaloneBuildSubtarget.Server, EditorUserBuildSettings.standaloneBuildSubtarget);
        }

        [TestCase("queued")]
        [TestCase("building")]
        public void ReloadInAnotherProcessLeavesTheOwningEditorsBuildAlone(string status)
        {
            StatusFileStore.Write(BuildTools.BuildStatusFile, new Dictionary<string, object>
            {
                { "buildId", "other_editor" }, { "status", status }, { "ownerPid", -1 }
            });
            typeof(BuildTools).GetMethod("ReconcileAfterReload", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            var record = StatusFileStore.Read(BuildTools.BuildStatusFile);
            Assert.AreEqual(status, record["status"]);
            Assert.IsFalse(record.ContainsKey("interrupted"));
        }

        [Test]
        public void EditorSubtarget_IsRestoredAfterADomainReloadCutTheBuildOff()
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Player;
            StatusFileStore.Write(BuildTools.BuildStatusFile, new Dictionary<string, object>
            {
                { "buildId", "build_reload" }, { "status", "building" }, { "subtarget", "player" },
                { BuildTools.EditorSubtargetBeforeKey, "Server" }, { "buildStartedAt", DateTime.UtcNow.ToString("o") }
            });
            typeof(BuildTools).GetMethod("ReconcileAfterReload", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);

            Assert.AreEqual(StandaloneBuildSubtarget.Server, EditorUserBuildSettings.standaloneBuildSubtarget);
            var record = StatusFileStore.Read(BuildTools.BuildStatusFile);
            Assert.AreEqual("interrupted", record["failureKind"]);
            Assert.AreEqual("server", record["editorSubtargetRestored"]);
            Assert.AreEqual("player", record["subtarget"]);
        }

        [Test]
        public void ReportedSubtarget_DifferentFromTheRequest_IsFlagged()
        {
            BuildTools.BuildPlayerOverride = CapturingBuild(new List<BuildPlayerOptions>(), reportedSubtarget: "server");
            var r = Build(("platform", "StandaloneWindows64"));
            StringAssert.Contains("'player'", (string)r["subtargetMismatch"]);
            StringAssert.Contains("'server'", (string)r["subtargetMismatch"]);
        }

        [UnityTest]
        public IEnumerator AsyncBuild_QueuedAndCompletedRecords_CarryTheSubtarget()
        {
            var calls = new List<BuildPlayerOptions>();
            BuildTools.BuildPlayerOverride = CapturingBuild(calls);
            var queued = Build(("platform", "StandaloneLinux64"), ("subtarget", "server"), ("async", true));
            AssertOk(queued);
            Assert.AreEqual("queued", queued["status"]);
            Assert.AreEqual("server", queued["subtarget"]);
            Assert.AreEqual("explicit", queued["subtargetSource"]);
            typeof(BuildTools).GetMethod("ReconcileAfterReload", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            var status = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status")));
            Assert.AreEqual("queued", status["status"]);
            Assert.AreEqual("server", status["subtarget"], "build_status names it while queued");

            // The queued build runs on a later editor tick, with the seam still installed.
            for (var i = 0; i < 600 && calls.Count == 0; i++) yield return null;
            Assert.AreEqual(1, calls.Count, "the queued build ran");
            Assert.AreEqual((int)StandaloneBuildSubtarget.Server, calls[0].subtarget);
            var done = (Dictionary<string, object>)ToolRegistry.Execute("manage_build", D(("action", "build_status")));
            Assert.AreEqual("completed", done["status"]);
            Assert.AreEqual("server", done["subtarget"]);
            Assert.AreEqual("explicit", done["subtargetSource"]);
            Assert.AreEqual("server", done["reportedSubtarget"]);
        }

        [Test]
        public void GetSettings_ListsTheEditorSubtarget_AndTheInstalledOnes()
        {
            BuildSupport.ProbeOverride = WindowsPlayerLinuxServerMachine;
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
            var r = Exec("manage_build", ("action", "get_settings"));
            Assert.AreEqual("server", r["standaloneBuildSubtarget"]);
            var installed = (Dictionary<string, object>)r["installedStandaloneSubtargets"];
            CollectionAssert.AreEqual(new object[] { "player" }, (List<object>)installed["StandaloneWindows64"]);
            CollectionAssert.AreEqual(new object[] { "server" }, (List<object>)installed["StandaloneLinux64"]);
            Assert.IsFalse(installed.ContainsKey("StandaloneOSX"));
        }

        // ─── support check: the Variations layout ────────────────

        [Test]
        public void Variations_TheInstalledMatrixOf1129()
        {
            Assert.AreEqual(VariationVerdict.Ok, BuildSupport.Evaluate(WindowsPlayerOnly, false, true, "mono", out var winInstalled));
            CollectionAssert.AreEqual(new[] { "player" }, winInstalled);
            Assert.AreEqual(VariationVerdict.SubtargetMissing, BuildSupport.Evaluate(WindowsPlayerOnly, true, true, "mono", out _));
            Assert.AreEqual(VariationVerdict.SubtargetMissing, BuildSupport.Evaluate(LinuxServerOnly, false, true, "mono", out var linuxInstalled));
            CollectionAssert.AreEqual(new[] { "server" }, linuxInstalled);
            Assert.AreEqual(VariationVerdict.Ok, BuildSupport.Evaluate(LinuxServerOnly, true, true, "mono", out _));
            Assert.AreEqual(VariationVerdict.Ok, BuildSupport.Evaluate(LinuxServerOnly, true, false, "il2cpp", out _));
        }

        [Test]
        public void Variations_BackendAndDevelopment_AreCheckedWhenTheNamesCarryThem()
        {
            var monoOnly = new[] { "linux64_server_development_mono", "linux64_server_nondevelopment_mono" };
            Assert.AreEqual(VariationVerdict.BackendMissing, BuildSupport.Evaluate(monoOnly, true, true, "il2cpp", out _));
            Assert.AreEqual(VariationVerdict.Ok, BuildSupport.Evaluate(monoOnly, true, true, null, out _), "an unknown backend is not judged");
            var devOnly = new[] { "win64_player_development_mono" };
            Assert.AreEqual(VariationVerdict.DevelopmentMissing, BuildSupport.Evaluate(devOnly, false, false, "mono", out _), "'nondevelopment' is not 'development'");
            var releaseOnly = new[] { "win64_player_nondevelopment_mono" };
            Assert.AreEqual(VariationVerdict.DevelopmentMissing, BuildSupport.Evaluate(releaseOnly, false, true, "mono", out _));
            Assert.AreEqual(VariationVerdict.Ok, BuildSupport.Evaluate(new[] { "macos_player" }, false, true, "il2cpp", out _), "absent dimensions are not enforced");
        }

        [Test]
        public void Variations_AnUnknownLayout_IsNotJudged()
        {
            Assert.AreEqual(VariationVerdict.Unknown, BuildSupport.Evaluate(new[] { "mono", "il2cpp", "UnityPlayer" }, true, true, "mono", out var installed));
            Assert.IsNull(installed);
            Assert.AreEqual(VariationVerdict.Unknown, BuildSupport.Evaluate(null, false, false, null, out _));

            BuildSupport.ProbeOverride = t => (true, new List<string> { "mono" });
            var check = BuildSupport.Check(BuildTarget.StandaloneWindows64, StandaloneBuildSubtarget.Server, true, "Mono2x");
            Assert.IsTrue(check.Supported, "an unknown layout is left for Unity to judge");
            Assert.AreEqual("unverified", check.Basis);
        }

        [Test]
        public void RealEditor_CanBuildThePlayerOfItsActiveStandaloneTarget()
        {
            BuildSupport.ProbeOverride = null;
            var active = EditorUserBuildSettings.activeBuildTarget;
            if (!BuildSupport.IsStandalone(active)) Assert.Ignore($"Active target {active} has no standalone subtarget.");
            var installed = BuildSupport.InstalledSubtargets(active, out var loaded);
            Assert.IsTrue(loaded, $"{active} is the active target, so its module is loaded");
            if (installed == null) Assert.Ignore("This editor's Variations layout is not one the check knows.");
            if (!installed.Contains("player")) Assert.Ignore($"{active} has no player variations in this editor (server-only install).");
            var group = BuildPipeline.GetBuildTargetGroup(active);
            var backend = PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(group)).ToString();
            var check = BuildSupport.Check(active, StandaloneBuildSubtarget.Player, false, backend);
            Assert.IsTrue(check.Supported, check.Message);
            Assert.AreEqual("variations", check.Basis);
        }
    }
}

#endif
