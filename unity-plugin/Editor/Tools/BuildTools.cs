// BuildTools — build pipeline and player settings operations.
//
// `build` and `switch_platform` hold the main thread for minutes. Both record
// their state in StatusFileStore before they start, so the main-thread-free
// `build_status` / `switch_status` actions keep answering from the request
// thread while the editor is busy, and both records survive the domain reload
// a platform switch causes — ReconcileAfterReload settles them on the next
// load. LongOperations.Current names the operation for the main-thread pump.
// A DetailedBuildReport build also keeps its uncapped report next to the
// record; the main-thread-free `build_report` action queries it.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

using UnityEditor;
using UnityEditor.Build.Reporting;

using UnityEngine;

namespace UnityMCP
{
    internal static class BuildTools
    {
        internal const string BuildStatusFile = "build_status";
        internal const string SwitchStatusFile = "switch_status";
        /// <summary>build_report_&lt;buildId&gt;: the uncapped report of a DetailedBuildReport build.</summary>
        internal const string ReportFilePrefix = "build_report_";
        private const int MaxConsoleErrors = 50;
        private const int MaxConsoleMessageChars = 2000;

        private static readonly object s_Lock = new object();
        private static bool s_BuildPending;
        private static bool s_Building;
        // Temp is shared with import workers. Only the Editor that queued a build can
        // decide after a reload whether it lost its pending delegate or blocking call.
        private static readonly int OwnerPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        // Captured on the main thread at load: build_report runs on a request thread.
        private static volatile string s_ProjectRoot;
        // Published as a complete immutable snapshot for request-thread polling.
        private static volatile Dictionary<string, object> s_NativeReport;
        private static double s_NextReportCheck;
        private static DateTime? s_ReportFileTime;
        private static double s_ReportReadAt;

        internal static bool NativeReportNeedsRead(DateTime stamp, DateTime? lastStamp, double ageSeconds)
            => stamp != lastStamp || ageSeconds >= 30;

        private static void RefreshNativeReport()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < s_NextReportCheck || BuildPipeline.isBuildingPlayer) return;
            s_NextReportCheck = now + 1;
            try
            {
                // Unity writes the latest report even when a project builder bypasses manage_build.
                // Also recheck periodically: a replacement can preserve the file timestamp.
                var stamp = File.GetLastWriteTimeUtc(Path.Combine(s_ProjectRoot, "Library", "LastBuild.buildreport"));
                if (!NativeReportNeedsRead(stamp, s_ReportFileTime, now - s_ReportReadAt)) return;
                var report = BuildReport.GetLatestReport();
                var snapshot = new Dictionary<string, object>
                {
                    { "source", "BuildReport.GetLatestReport" }, { "available", report != null },
                    { "observedAt", DateTime.UtcNow.ToString("o") }, { "acceptanceClaimed", false }
                };
                if (report != null)
                {
                    var summary = report.summary;
                    snapshot["reportGuid"] = summary.guid.ToString();
                    snapshot["result"] = summary.result.ToString();
                    snapshot["platform"] = summary.platform.ToString();
                    snapshot["outputPath"] = summary.outputPath;
                    snapshot["totalSizeBytes"] = (long)summary.totalSize;
                    snapshot["totalErrors"] = summary.totalErrors;
                    snapshot["totalWarnings"] = summary.totalWarnings;
                    snapshot["optionsMask"] = (long)summary.options;
                    if ((summary.options & BuildOptions.DetailedBuildReport) != 0)
                        snapshot["packedFileCount"] = report.packedAssets?.Length ?? 0;
                    snapshot["buildTimeMs"] = (long)summary.totalTime.TotalMilliseconds;
                    snapshot["buildStartedAt"] = summary.buildStartedAt.ToUniversalTime().ToString("o");
                }
                s_NativeReport = snapshot;
                s_ReportFileTime = stamp;
                s_ReportReadAt = now;
            }
            catch (Exception ex)
            {
                s_ReportFileTime = null;
                s_NativeReport = new Dictionary<string, object> { { "source", "BuildReport.GetLatestReport" }, { "error", ex.Message } };
            }
        }

        /// <summary>
        /// Test seam for the player build: returns the projected report, or null
        /// when Unity returned no BuildReport. Null = BuildPipeline.BuildPlayer.
        /// </summary>
        internal static Func<BuildPlayerOptions, BuildReportDto> BuildPlayerOverride;

        [MCPTool("manage_build",
            Description = "Inspect settings and build players. Preview with dryRun. Use async:true then build_status to avoid waiting. Switching targets requires confirm:true, triggers reimport and reload, then needs switch_status. Builds, target switches and scene list edits are outside Undo.",
            Details = "Inspect build settings, edit the scene list, switch platform, or build the player. " +
                          "A build is synchronous by default (the editor is blocked); async:true returns {status:'queued', buildId} at once: poll manage_build {action:\"build_status\"}. " +
                          "A finished build answers with a compact summary (detail:'full' adds every step and the largest files); build_report queries the uncapped DetailedBuildReport (inclusion audits). " +
                          "dryRun:true validates platform, scenes and outputPath and previews the options. Desktop standalone builds take subtarget player (default) or server. A target whose module is not installed is refused before building. " +
                          "switch_platform REQUIRES confirm:true (full reimport + domain reload: reconnect and poll manage_build {action:\"switch_status\"}). build, switch_platform and set_scenes are NOT undoable via Ctrl+Z." + "\n\n" +
                "build: synchronous by default (the editor is blocked for the whole build) " +
                          "or async:true to queue it and return {status:'queued', buildId} at once, then poll {action:'build_status'} (answers even while the build holds the main thread; the last record is retained until the next build). " +
                          "build_status.status tracks manage_build only. latestNativeReport separately summarizes Unity's most recently observed report, including project builds, without claiming candidate acceptance. " +
                          "A finished build answers with a compact summary (result, succeeded, size, duration, error/warning counts with the first 10 of each, per-bundle sizes); detail:'full' adds every step, the 50 largest files and the 25 largest packed entries per bundle (with omitted counts). " +
                          "A synchronous build that does not succeed returns an error envelope carrying the same fields. " +
                          "With DetailedBuildReport the uncapped report is kept on disk (reportPath; the latest two builds): build_report lists every packed entry, filtered by assetPath/bundle/assetType and paged — use it for inclusion audits, never the capped list. " +
                          "dryRun:true validates platform/scenes/outputPath (Unity refuses the project's Assets, Library, ProjectSettings, Packages and UserSettings folders, the project root and the Desktop folder itself) and previews the canonical options, optionsMask, development and the build's scriptingBackend (for subtarget 'server' the Dedicated Server's own Player setting). " +
                          "Desktop standalone builds take subtarget 'player' (default; the editor's standaloneBuildSubtarget / Build Profile is never inherited) or 'server' (Dedicated Server); every build answer and build_status report the effective subtarget and subtargetSource (explicit|default). " +
                          "A target or subtarget whose module is not installed is refused before any build step or preprocessor runs (BUILD_TARGET_UNSUPPORTED / BUILD_SUBTARGET_UNSUPPORTED, missingModule names the Unity Hub module; dryRun reports it too). " +
                          "switch_platform REQUIRES confirm:true (full asset reimport + domain reload; the connection drops, so reconnect and poll {action:'switch_status'}). " +
                          "build, switch_platform and set_scenes are NOT undoable via Ctrl+Z; set_scenes supports dryRun. " +
                          "subtarget is passed per build and the editor setting is left as it was. options: names that do nothing in this editor (obsolete aliases such as Il2CPP, CompressTextures, StripDebugSymbols, ForceOptimizeScriptCompilation, ShaderLivelinkSupport) are rejected; the scripting backend is a Player setting.",
            Destructive = true,
            Tags = new[] { "build" },
            MainThreadFreeActions = new[] { "build_status", "build_report", "switch_status" })]
        [MCPParam("detach", Type = "boolean", Description = "Run as a detached job: returns {jobId, state:'queued', terminal:false, next} immediately; wait for the result with unity_job {action:'wait', jobId}.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "get_settings", "get_scenes", "set_scenes", "switch_platform", "build", "build_status", "build_report", "switch_status", "get_player_settings" }, Description = "Action to perform")]
        [MCPParam("platform", Description = "BuildTarget name (e.g. StandaloneWindows64, StandaloneOSX, StandaloneLinux64, Android, iOS, WebGL). build defaults to the active target; get_settings lists installedBuildTargets and installedStandaloneSubtargets. `target` is accepted as an alias.")]
        [MCPParam("subtarget", EnumValues = new[] { "player", "server" }, Description = "build, desktop standalone only: player (default; the editor's own setting is never inherited) or server (Dedicated Server). Other platforms: INVALID_ARGS.")]
        [MCPParam("outputPath", Description = "build (required): absolute or project-relative (e.g. Builds/Win/Game.exe); an ancestor must exist; not inside Assets, Library, ProjectSettings, Packages or UserSettings.")]
        [MCPParam("scenes", Type = "array", ItemType = "string", Description = "set_scenes: the new Build Settings scene list (asset paths). build: optional scene override (defaults to the enabled Build Settings scenes).")]
        [MCPParam("options", Type = "array", ItemType = "string", Description = "build: BuildOptions names, case-insensitive (Development, AllowDebugging, ConnectWithProfiler, CleanBuildCache, DetailedBuildReport, …). Default: DetailedBuildReport alone; a list replaces it. Names that do nothing in this editor are rejected.")]
        [MCPParam("confirm", Type = "boolean", Description = "switch_platform: required (true) to actually switch. Ignored by other actions.")]
        [MCPParam("dryRun", Type = "boolean", Description = "build / set_scenes / switch_platform: validate and preview the change without applying it.")]
        [MCPParam("async", Type = "boolean", Description = "build: queue the build on the next editor tick and return immediately; poll manage_build {action:\"build_status\"}.")]
        [MCPParam("buildId", Description = "build_status: only report if the retained record is this build (otherwise status:'idle' with a note). build_report: the build to query (default: the retained one).")]
        [MCPParam("detail", EnumValues = new[] { "summary", "full" }, Description = "build / build_status: 'summary' (default) answers a finished build compactly; 'full' returns the retained record with every step, the 50 largest files and the largest packed entries per bundle.")]
        [MCPParam("bundle", Description = "build_report: bundlePath filter — case-insensitive substring, or a glob with * and ? (e.g. 'sharedassets2', 'level*').")]
        [MCPParam("assetPath", Description = "build_report: source asset path filter — case-insensitive substring, or a whole-path glob where * also spans folders (e.g. 'Hero', 'Assets/Art/*.png'). Entries without a source asset (built-in or generated objects) never match it.")]
        [MCPParam("assetType", Description = "build_report: object type name, case-insensitive (Texture2D, Mesh, AnimationClip, …).")]
        [MCPParam("groupBy", EnumValues = new[] { "entry", "asset" }, Description = "build_report: 'entry' (default; one row per packed object) or 'asset' (one row per source asset: entryCount, summed sizeBytes, types, bundles).")]
        [MCPParam("offset", Type = "number", Description = "build_report: first row to return (default 0); the answer carries nextOffset while more rows match.")]
        [MCPParam("limit", Type = "number", Description = "build_report: rows per page (default 100, max 1000).")]
        [MCPParam("exportPath", Description = "build_report: also copy the whole uncapped report JSON to this .json file (absolute, or relative to the project root; not under Assets/ or Packages/, its folder must exist).")]
        internal static object ManageBuild(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");

            switch (action)
            {
                case "get_settings":
                    {
                        return new Dictionary<string, object>
                        {
                            { "activeBuildTarget", EditorUserBuildSettings.activeBuildTarget.ToString() },
                            { "activeScriptingBackend", PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup)).ToString() },
                            { "buildTargetGroup", EditorUserBuildSettings.selectedBuildTargetGroup.ToString() },
                            { "development", EditorUserBuildSettings.development },
                            { "companyName", PlayerSettings.companyName },
                            { "productName", PlayerSettings.productName },
                            { "bundleVersion", PlayerSettings.bundleVersion },
                            { "applicationIdentifier", PlayerSettings.applicationIdentifier },
                            { "installedBuildTargets", InstalledTargetNames() },
                            // The editor's own setting; manage_build build never inherits it (subtarget defaults to player).
                            { "standaloneBuildSubtarget", BuildSupport.SubtargetName(EditorUserBuildSettings.standaloneBuildSubtarget) },
                            { "installedStandaloneSubtargets", InstalledStandaloneSubtargets() }
                        };
                    }

                case "get_scenes":
                    {
                        var scenes = EditorBuildSettings.scenes.Select((s, i) => new Dictionary<string, object>
                        {
                            { "index", i },
                            { "path", s.path },
                            { "enabled", s.enabled },
                            { "guid", s.guid.ToString() }
                        }).ToList();

                        return new Dictionary<string, object> { { "scenes", scenes }, { "count", scenes.Count } };
                    }

                case "set_scenes":
                    return SetScenes(args);

                case "switch_platform":
                    return SwitchPlatform(args);

                case "build":
                    return Build(args);

                case "build_status":
                    return BuildStatus(args);

                case "build_report":
                    return BuildReportAction(args);

                case "switch_status":
                    return SwitchStatus();

                case "get_player_settings":
                    {
                        var targetGroup = EditorUserBuildSettings.selectedBuildTargetGroup;
                        return new Dictionary<string, object>
                        {
                            { "companyName", PlayerSettings.companyName },
                            { "productName", PlayerSettings.productName },
                            { "bundleVersion", PlayerSettings.bundleVersion },
                            { "applicationIdentifier", PlayerSettings.applicationIdentifier },
                            { "defaultScreenWidth", PlayerSettings.defaultScreenWidth },
                            { "defaultScreenHeight", PlayerSettings.defaultScreenHeight },
                            { "fullscreenMode", PlayerSettings.fullScreenMode.ToString() },
                            { "colorSpace", PlayerSettings.colorSpace.ToString() },
                            { "graphicsAPIs", PlayerSettings.GetGraphicsAPIs(EditorUserBuildSettings.activeBuildTarget).Select(a => a.ToString()).ToList() },
                            { "scriptingBackend", PlayerSettings.GetScriptingBackend(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(targetGroup)).ToString() },
                            { "apiCompatibilityLevel", PlayerSettings.GetApiCompatibilityLevel(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(targetGroup)).ToString() },
                            { "targetGroup", targetGroup.ToString() }
                        };
                    }

                default:
                    return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        // ─── set_scenes ──────────────────────────────────────────

        private static object SetScenes(Dictionary<string, object> args)
        {
            if (!args.TryGetValue("scenes", out var raw) || raw is not List<object> scenePaths)
                return ToolError.InvalidArgs("scenes array is required",
                    new List<object> { Problem("missingRequired", "scenes", "Scene asset paths for the Build Settings list (e.g. Assets/Scenes/Main.unity).") });

            var paths = scenePaths.Select(p => p?.ToString() ?? "").Where(p => p.Length > 0).ToList();
            var missing = paths.Where(p => !SceneExists(p)).ToList();
            var previous = EditorBuildSettings.scenes.Select(s => (object)s.path).ToList();

            var gate = MutationGate.Check(args, "set_scenes",
                $"replace the Build Settings scene list ({previous.Count} scene(s)) with {paths.Count} scene(s); not undoable via Ctrl+Z",
                requiresConfirm: false,
                preview: () => new Dictionary<string, object>
                {
                    { "scenes", paths.Cast<object>().ToList() },
                    { "previous", previous },
                    { "missing", missing.Cast<object>().ToList() }
                });
            if (gate != null) return gate;

            var newScenes = paths.Select(p => new EditorBuildSettingsScene(p, true)).ToArray();
            EditorBuildSettings.scenes = newScenes;

            var result = new Dictionary<string, object>
            {
                { "set", true },
                { "count", newScenes.Length },
                { "scenes", paths.Cast<object>().ToList() },
                { "previous", previous }
            };
            if (missing.Count > 0)
            {
                result["missing"] = missing.Cast<object>().ToList();
                result["warning"] = $"{missing.Count} scene path(s) have no asset in the AssetDatabase; the build will fail until they exist.";
            }
            return result;
        }

        // ─── switch_platform / switch_status ─────────────────────

        private static object SwitchPlatform(Dictionary<string, object> args)
        {
            var targetArg = FirstString(args, "platform", "target");
            if (string.IsNullOrEmpty(targetArg))
                return ToolError.InvalidArgs("platform is required",
                    new List<object> { Problem("missingRequired", "platform", "BuildTarget name to switch to.", TargetNames()) });

            if (!TryParseTarget(targetArg, out var target))
                return ToolError.InvalidArgs($"Unknown BuildTarget '{targetArg}'.",
                    new List<object> { Problem("invalidEnum", "platform", $"Unknown BuildTarget '{targetArg}'.", TargetNames()) });

            var group = BuildPipeline.GetBuildTargetGroup(target);
            if (!IsInstalled(target))
                return ToolError.InvalidArgs($"Build support for '{target}' is not installed in this editor.",
                    new List<object> { Problem("notInstalled", "platform", $"Build support for '{target}' is not installed.", InstalledTargetNames()) },
                    "Install the platform module via Unity Hub, or pick one of validValues.");

            var from = EditorUserBuildSettings.activeBuildTarget;
            if (from == target)
                return new Dictionary<string, object>
                {
                    { "switched", false },
                    { "alreadyActive", true },
                    { "target", target.ToString() },
                    { "group", group.ToString() },
                    { "note", $"'{target}' is already the active build target; nothing to do." }
                };

            var gate = MutationGate.Check(args, "switch_platform",
                $"switch the active build target from {from} to {target} (full asset reimport + domain reload; the MCP connection drops; not undoable via Ctrl+Z)",
                requiresConfirm: true,
                preview: () => new Dictionary<string, object>
                {
                    { "from", from.ToString() },
                    { "to", target.ToString() },
                    { "group", group.ToString() },
                    { "installed", true }
                });
            if (gate != null) return gate;

            var existing = StatusFileStore.Read(SwitchStatusFile);
            if (existing != null && StatusOf(existing) == "switching")
                return ToolError.Make(ToolErrorCodes.EditorBusy, "A platform switch is already in progress.",
                    "Poll manage_build {action:'switch_status'} until it reports completed or failed.", retryable: true);

            var startedAt = DateTime.UtcNow;
            StatusFileStore.Write(SwitchStatusFile, new Dictionary<string, object>
            {
                { "status", "switching" },
                { "requested", target.ToString() },
                { "from", from.ToString() },
                { "group", group.ToString() },
                { "startedAt", startedAt.ToString("o") }
            });

            bool success;
            LongOperations.Current = "switch_platform";
            McpProgress.Report("manage_build", $"Switching build target {from} to {target}");
            try
            {
                success = EditorUserBuildSettings.SwitchActiveBuildTarget(group, target);
            }
            catch (Exception ex)
            {
                StatusFileStore.Update(SwitchStatusFile, new Dictionary<string, object>
                {
                    { "status", "failed" },
                    { "error", ex.Message },
                    { "activeBuildTarget", EditorUserBuildSettings.activeBuildTarget.ToString() },
                    { "finishedAt", DateTime.UtcNow.ToString("o") }
                });
                return ToolError.Make(ToolErrorCodes.ToolError, $"Switch to {target} threw: {ex.Message}", retryable: false);
            }
            finally
            {
                LongOperations.Current = "";
            }

            var active = EditorUserBuildSettings.activeBuildTarget;
            var status = success ? "completed" : "failed";
            StatusFileStore.Update(SwitchStatusFile, new Dictionary<string, object>
            {
                { "status", status },
                { "activeBuildTarget", active.ToString() },
                { "finishedAt", DateTime.UtcNow.ToString("o") },
                { "elapsedMs", (long)(DateTime.UtcNow - startedAt).TotalMilliseconds }
            });

            return new Dictionary<string, object>
            {
                { "switched", success },
                { "target", target.ToString() },
                { "group", group.ToString() },
                { "from", from.ToString() },
                { "activeBuildTarget", active.ToString() },
                { "status", status },
                { "note", success
                    ? "Switched. A domain reload follows; if the connection drops, reconnect and poll manage_build {action:'switch_status'}."
                    : "SwitchActiveBuildTarget returned false: the editor refused the switch (see the console). Poll manage_build {action:\"switch_status\"} or retry." }
            };
        }

        private static object SwitchStatus()
        {
            var file = StatusFileStore.Read(SwitchStatusFile);
            if (file == null)
                return new Dictionary<string, object> { { "status", "idle" }, { "note", "No platform switch has been requested in this editor session." } };
            if (StatusOf(file) == "switching")
            {
                AddElapsed(file, "startedAt");
                file["note"] = "The switch (reimport + domain reload) is in progress; main-thread tools will not answer until it finishes.";
            }
            return file;
        }

        // ─── build / build_status ────────────────────────────────

        private static object Build(Dictionary<string, object> args)
        {
            var problems = new List<object>();

            // target (whether its module is installed is the admission check below)
            var target = EditorUserBuildSettings.activeBuildTarget;
            var targetKnown = true;
            var targetArg = FirstString(args, "platform", "target");
            if (!string.IsNullOrEmpty(targetArg) && !TryParseTarget(targetArg, out target))
            {
                targetKnown = false;
                problems.Add(Problem("invalidEnum", "platform", $"Unknown BuildTarget '{targetArg}'.", TargetNames()));
            }

            // subtarget — standalone only; absent means Player, never the editor's setting
            StandaloneBuildSubtarget? subtarget = null;
            string subtargetSource = null;
            var subtargetArg = FirstString(args, "subtarget");
            var standalone = targetKnown && BuildSupport.IsStandalone(target);
            if (subtargetArg.Length > 0)
            {
                if (!BuildSupport.TryParseSubtarget(subtargetArg, out var parsedSubtarget))
                    problems.Add(Problem("invalidEnum", "subtarget", $"Unknown subtarget '{subtargetArg}': use 'player' or 'server'.",
                        new List<object> { BuildSupport.Player, BuildSupport.Server }));
                else if (targetKnown && !standalone)
                    problems.Add(Problem("notApplicable", "subtarget",
                        $"subtarget applies to the desktop standalone targets only (StandaloneWindows, StandaloneWindows64, StandaloneLinux64, StandaloneOSX); '{target}' has no Player/Server subtarget. Omit it."));
                else if (standalone)
                {
                    subtarget = parsedSubtarget;
                    subtargetSource = "explicit";
                }
            }
            else if (standalone)
            {
                subtarget = StandaloneBuildSubtarget.Player;
                subtargetSource = "default";
            }

            // options — names come from the parser, never from BuildOptions.ToString (see BuildOptionNames)
            ParsedBuildOptions parsed;
            if (args.TryGetValue("options", out var rawOptions) && rawOptions is List<object> optionList && optionList.Count > 0)
            {
                parsed = BuildOptionNames.Parse(optionList);
                problems.AddRange(parsed.Problems);
            }
            else
            {
                // Without it BuildReport.packedAssets is empty; Unity's pipeline package defaults the same way.
                parsed = BuildOptionNames.Parse(new List<object> { "DetailedBuildReport" });
            }
            var options = parsed.Options;
            var optionNames = parsed.Names.Cast<object>().ToList();
            var optionsText = optionNames.Count > 0 ? string.Join("|", optionNames) : "None";

            // scenes
            string[] scenes;
            var sceneSource = "buildSettings";
            if (args.TryGetValue("scenes", out var rawScenes) && rawScenes is List<object> sceneList && sceneList.Count > 0)
            {
                scenes = sceneList.Select(s => s?.ToString() ?? "").Where(s => s.Length > 0).ToArray();
                sceneSource = "args";
                foreach (var s in scenes)
                    if (!SceneExists(s))
                        problems.Add(Problem("notFound", "scenes", $"No scene asset at '{s}'."));
            }
            else
            {
                scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
                if (scenes.Length == 0)
                    problems.Add(Problem("missingRequired", "scenes", "No enabled scenes in Build Settings; pass scenes or run set_scenes first."));
            }

            // output path
            var outputArg = ToolRegistry.GetString(args, "outputPath");
            string outputPath = null;
            if (string.IsNullOrEmpty(outputArg))
            {
                problems.Add(Problem("missingRequired", "outputPath", "outputPath is required (absolute, or relative to the project root)."));
            }
            else
            {
                try
                {
                    outputPath = ResolveOutputPath(outputArg);
                    if (!BuildPathRules.IsValid(outputPath, out var refused))
                    {
                        var p = Problem("reservedDirectory", "outputPath", $"Unity refuses to build to '{outputPath}': {refused}");
                        p["suggestedOutputPath"] = Path.Combine(ProjectRoot, "Builds", target.ToString(), Path.GetFileName(outputPath.TrimEnd('/', '\\')));
                        problems.Add(p);
                    }
                    else if (!HasExistingAncestor(outputPath))
                        problems.Add(Problem("notFound", "outputPath", $"No existing parent directory for '{outputPath}'."));
                }
                catch (Exception ex)
                {
                    problems.Add(Problem("invalid", "outputPath", $"Output path is invalid: {ex.Message}"));
                }
            }

            var group = targetKnown ? BuildPipeline.GetBuildTargetGroup(target) : BuildTargetGroup.Unknown;
            var backend = targetKnown ? ScriptingBackendOf(group, subtarget) : null;

            // Admission: before MutationGate (so dryRun answers the same) and long
            // before BuildPipeline, whose preprocessors run ahead of Unity's own check.
            var support = targetKnown ? BuildSupport.Check(target, subtarget, parsed.Development, backend) : null;
            var unsupported = support != null && !support.Supported;
            if (unsupported) problems.Add(SupportProblem(support));

            // Other argument problems first (the support problem rides along); alone it gets its own code.
            if (problems.Count > (unsupported ? 1 : 0))
                return ToolError.InvalidArgs("Build configuration is invalid; nothing was built.", problems,
                    "Fix the listed argProblems and retry (dryRun:true re-validates without building).");
            if (unsupported)
                return SupportError(support, target, subtarget, subtargetSource, problems);

            var runAsync = ToolRegistry.GetBool(args, "async");
            var fullDetail = IsFullDetail(args);
            var detailed = (options & BuildOptions.DetailedBuildReport) != 0;
            var targetName = target.ToString();
            var sceneObjects = scenes.Cast<object>().ToList();

            // Stamped into the queued, building and completed records alike.
            var identity = new Dictionary<string, object>
            {
                { "target", targetName },
                { "options", optionNames },
                { "optionsMask", parsed.Mask }
            };
            if (backend != null) identity["scriptingBackend"] = backend;
            if (parsed.Warnings.Count > 0) identity["optionWarnings"] = parsed.Warnings.Cast<object>().ToList();
            AddSubtargetIdentity(identity, subtarget, subtargetSource);

            var subtargetText = subtarget.HasValue ? (subtarget.Value == StandaloneBuildSubtarget.Server ? " Dedicated Server" : " player") : " player";
            var gate = MutationGate.Check(args, "build",
                $"build the {targetName}{subtargetText} to {outputPath} ({scenes.Length} scene(s); options {optionsText}, optionsMask {parsed.Mask}); not undoable via Ctrl+Z",
                requiresConfirm: false,
                preview: () =>
                {
                    var preview = new Dictionary<string, object>
                    {
                        { "valid", true },
                        { "target", targetName },
                        { "targetGroup", group.ToString() },
                        { "outputPath", outputPath },
                        { "scenes", sceneObjects },
                        { "sceneSource", sceneSource },
                        { "options", optionNames },
                        { "optionsMask", parsed.Mask },
                        { "development", parsed.Development },
                        { "async", runAsync }
                    };
                    // PlayerSettings, not a build option, decides Mono vs IL2CPP.
                    if (backend != null) preview["scriptingBackend"] = backend;
                    if (parsed.Warnings.Count > 0) preview["optionWarnings"] = parsed.Warnings.Cast<object>().ToList();
                    AddSubtargetIdentity(preview, subtarget, subtargetSource);
                    if (support != null)
                    {
                        preview["supportBasis"] = support.Basis;
                        if (support.InstalledSubtargets != null) preview["installedSubtargets"] = support.InstalledSubtargets.Cast<object>().ToList();
                    }
                    return preview;
                });
            if (gate != null) return gate;

            lock (s_Lock)
            {
                if (s_Building || s_BuildPending)
                    return ToolError.Make(ToolErrorCodes.EditorBusy, "A build is already queued or in progress.",
                        "Poll manage_build {action:'build_status'} until it reports completed.", retryable: true);
                if (runAsync) s_BuildPending = true;
                else s_Building = true;
            }

            var buildId = "build_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            var playerOptions = new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = outputPath,
                target = target,
                targetGroup = group,
                // Pass the named subtarget: Player is 0 on Unity 2022.3 and nonzero on Unity 6.
                subtarget = subtarget.HasValue ? (int)subtarget.Value : 0,
                options = options
            };

            if (runAsync)
            {
                var queued = new Dictionary<string, object>
                {
                    { "buildId", buildId },
                    { "status", "queued" },
                    { "ownerPid", OwnerPid },
                    { "outputPath", outputPath },
                    { "queuedAt", DateTime.UtcNow.ToString("o") }
                };
                foreach (var kv in identity) queued[kv.Key] = kv.Value;
                StatusFileStore.Write(BuildStatusFile, queued);

                // One-shot: runs on the next editor tick and unhooks itself first.
                EditorApplication.CallbackFunction tick = null;
                tick = () =>
                {
                    EditorApplication.update -= tick;
                    lock (s_Lock) { s_BuildPending = false; s_Building = true; }
                    try { RunBuild(buildId, playerOptions, detailed, identity); }
                    finally { lock (s_Lock) s_Building = false; }
                };
                EditorApplication.update += tick;

                var answer = new Dictionary<string, object>
                {
                    { "status", "queued" },
                    { "buildId", buildId },
                    { "target", targetName },
                    { "outputPath", outputPath },
                    { "options", optionNames },
                    { "optionsMask", parsed.Mask },
                    { "note", "Build queued for the next editor tick. Poll manage_build {action:'build_status'} (it answers even while the build blocks the main thread) until status is 'completed'." }
                };
                AddSubtargetIdentity(answer, subtarget, subtargetSource);
                return answer;
            }

            try { return BuildResponse(RunBuild(buildId, playerOptions, detailed, identity), fullDetail); }
            finally { lock (s_Lock) s_Building = false; }
        }

        /// <summary>
        /// The synchronous answer: the summary (or the full record), wrapped in
        /// a TOOL_ERROR envelope when the build did not succeed so a failed or
        /// rejected build is never mistaken for success (a detached job then
        /// reads 'failed').
        /// </summary>
        internal static Dictionary<string, object> BuildResponse(Dictionary<string, object> record, bool full)
        {
            var shaped = full ? record : BuildReportSerializer.Summarize(record);
            if (record.TryGetValue("succeeded", out var ok) && ok is bool b && b) return shaped;

            var result = record.TryGetValue("result", out var r) ? r?.ToString() : "Unknown";
            var first = record.TryGetValue("errors", out var e) && e is List<object> errs && errs.Count > 0 && errs[0] is Dictionary<string, object> fe && fe.TryGetValue("message", out var fm)
                ? fm?.ToString() : null;
            if (first != null && first.Length > 300) first = first.Substring(0, 300) + "…";
            var message = result == "Cancelled" ? "The player build was cancelled."
                : record.TryGetValue("failureMessage", out var fmsg) && fmsg != null ? fmsg.ToString() + (first != null ? " First error: " + first : "")
                : $"The player build did not succeed (result {result})" + (first != null ? ": " + first : ".");
            var err = ToolError.Make(ToolErrorCodes.ToolError, message,
                "Read errors (and failureKind); fix the cause and build again. build_status keeps this record.", retryable: false);
            foreach (var kv in shaped) if (!err.ContainsKey(kv.Key)) err[kv.Key] = kv.Value;
            return err;
        }

        /// <summary>
        /// Blocking build; writes `building` before and `completed` after. The
        /// completed record always carries the requested target, outputPath and
        /// options, and `succeeded`. Console errors logged during the build are
        /// kept only when the build failed without errors of its own — Unity's
        /// BuildPlayer logs a rejected build (an invalid path, for one) and
        /// returns no report at all.
        /// </summary>
        internal static Dictionary<string, object> RunBuild(string buildId, BuildPlayerOptions playerOptions, bool detailed, Dictionary<string, object> identity)
        {
            var startedAt = DateTime.UtcNow;
            var targetName = playerOptions.target.ToString();
            var requestedPath = playerOptions.locationPathName ?? "";
            // BuildPlayer leaves the editor's standalone subtarget at the one it built; put it back afterwards.
            var editorSubtargetBefore = EditorUserBuildSettings.standaloneBuildSubtarget;
            PruneRetainedReports();
            var building = new Dictionary<string, object>
            {
                { "buildId", buildId },
                { "status", "building" },
                { "ownerPid", OwnerPid },
                { "target", targetName },
                { "outputPath", requestedPath },
                { "buildStartedAt", startedAt.ToString("o") }
            };
            if (identity != null) foreach (var kv in identity) building[kv.Key] = kv.Value;
            // Read by ReconcileAfterReload if a domain reload cuts the build off before the finally below.
            building[EditorSubtargetBeforeKey] = editorSubtargetBefore.ToString();
            StatusFileStore.Write(BuildStatusFile, building);

            var console = new List<object>();
            Application.LogCallback onLog = (message, stack, type) =>
            {
                if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
                lock (console) if (console.Count < MaxConsoleErrors) console.Add(ConsoleIssue(message, stack, type));
            };

            BuildReportDto dto = null;
            Exception thrown = null;
            var editorSubtargetRestored = false;
            var subtargetLabel = identity != null && identity.TryGetValue("subtarget", out var st) && st != null ? $" ({st})" : "";
            LongOperations.Current = "build";
            McpProgress.Report("manage_build", $"Building {targetName}{subtargetLabel} to {requestedPath}");
            Application.logMessageReceived += onLog;
            try { dto = BuildPlayerOverride != null ? BuildPlayerOverride(playerOptions) : BuildUnityPlayer(playerOptions); }
            catch (Exception ex) { thrown = ex; }
            finally
            {
                Application.logMessageReceived -= onLog;
                LongOperations.Current = "";
                editorSubtargetRestored = RestoreEditorSubtarget(editorSubtargetBefore);
            }

            List<object> consoleErrors;
            lock (console) consoleErrors = new List<object>(console);
            var elapsedMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds;

            Dictionary<string, object> result;
            if (thrown != null)
            {
                var errors = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        { "message", $"BuildPipeline.BuildPlayer threw {thrown.GetType().Name}: {thrown.Message}" },
                        { "exceptionType", thrown.GetType().Name },
                        { "source", "exception" }
                    }
                };
                errors.AddRange(consoleErrors);
                result = FailureRecord(targetName, requestedPath, elapsedMs, "exception",
                    $"BuildPipeline.BuildPlayer threw {thrown.GetType().Name}: {thrown.Message}", errors);
                result["exceptionType"] = thrown.GetType().Name;
            }
            else if (dto == null)
            {
                const string noReport = "BuildPipeline.BuildPlayer returned no BuildReport: Unity rejected the build before it started and logged the reason to the console.";
                var errors = consoleErrors.Count > 0
                    ? consoleErrors
                    : new List<object> { new Dictionary<string, object> { { "message", noReport + " Nothing was captured; read the console (read_console)." } } };
                result = FailureRecord(targetName, requestedPath, elapsedMs, "noReport", noReport, errors);
            }
            else
            {
                result = BuildReportSerializer.Serialize(dto, detailed);
                var reportErrors = result.TryGetValue("errors", out var re) && re is List<object> rl ? rl.Count : 0;
                if (!string.Equals(dto.Result, "Succeeded", StringComparison.Ordinal) && reportErrors == 0 && consoleErrors.Count > 0)
                {
                    result["errors"] = consoleErrors;
                    result["errorCount"] = consoleErrors.Count;
                }
                if (!string.IsNullOrEmpty(dto.ReportGuid)) result["reportGuid"] = dto.ReportGuid;
                if (detailed)
                {
                    var full = BuildReportSerializer.FullReport(dto);
                    full["buildId"] = buildId;
                    full["target"] = targetName;
                    if (identity != null && identity.TryGetValue("subtarget", out var fullSubtarget) && fullSubtarget != null) full["subtarget"] = fullSubtarget;
                    if (StatusFileStore.Write(ReportFilePrefix + buildId, full))
                        result["reportPath"] = StatusFileStore.PathFor(ReportFilePrefix + buildId);
                    else
                        result["reportNotRetained"] = "The uncapped report could not be written to Temp/UnityMCP (disk full or not writable); only the capped packedAssets are available.";
                }
            }

            result["status"] = "completed";
            result["buildId"] = buildId;
            if (identity != null) foreach (var kv in identity) result[kv.Key] = kv.Value;
            result["target"] = targetName;
            result["requestedOutputPath"] = requestedPath;
            if (!(result.TryGetValue("outputPath", out var op) && op is string ops && ops.Length > 0)) result["outputPath"] = requestedPath;
            result["succeeded"] = result.TryGetValue("result", out var rs) && string.Equals(rs?.ToString(), "Succeeded", StringComparison.Ordinal);
            if (editorSubtargetRestored) result["editorSubtargetRestored"] = BuildSupport.SubtargetName(editorSubtargetBefore);
            // The report's own subtarget should equal the requested one; say so loudly if Unity built another.
            if (result.TryGetValue("reportedSubtarget", out var reported) && reported != null &&
                identity != null && identity.TryGetValue("subtarget", out var requested) && requested != null &&
                !string.Equals(reported.ToString(), requested.ToString(), StringComparison.Ordinal))
                result["subtargetMismatch"] = $"Requested subtarget '{requested}', but Unity's BuildReport says '{reported}'.";
            if (!result.ContainsKey("buildStartedAt")) result["buildStartedAt"] = startedAt.ToString("o");
            result["finishedAt"] = DateTime.UtcNow.ToString("o");
            StatusFileStore.Write(BuildStatusFile, result);
            return result;
        }

        private static BuildReportDto BuildUnityPlayer(BuildPlayerOptions playerOptions)
        {
            var report = BuildPipeline.BuildPlayer(playerOptions);
            return report == null ? null : BuildReportSerializer.FromReport(report);
        }

        /// <summary>Same shape as a serialized report, for a build that produced none.</summary>
        private static Dictionary<string, object> FailureRecord(string targetName, string outputPath, long elapsedMs, string kind, string message, List<object> errors) =>
            new Dictionary<string, object>
            {
                { "result", "Failed" },
                { "failureKind", kind },
                { "failureMessage", message },
                { "platform", targetName },
                { "outputPath", outputPath },
                { "totalSizeBytes", 0L },
                { "buildTimeMs", elapsedMs },
                { "totalErrors", errors.Count },
                { "totalWarnings", 0 },
                { "errors", errors },
                { "errorCount", errors.Count },
                { "warnings", new List<object>() },
                { "warningCount", 0 },
                { "steps", new List<object>() },
                { "files", new List<object>() },
                { "fileCount", 0 }
            };

        /// <summary>{message, file?, line?, type, source:'console', exceptionType?, at?} for an error logged during the build.</summary>
        internal static Dictionary<string, object> ConsoleIssue(string message, string stack, LogType type)
        {
            var text = message ?? "";
            if (text.Length > MaxConsoleMessageChars) text = text.Substring(0, MaxConsoleMessageChars) + "… (truncated)";
            var d = BuildReportSerializer.Issue(text);
            d["type"] = type.ToString();
            d["source"] = "console";
            if (type == LogType.Exception)
            {
                // Debug.LogException formats "ExceptionType: message".
                var colon = text.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0)
                {
                    var head = text.Substring(0, colon);
                    if (head.EndsWith("Exception", StringComparison.Ordinal) && head.IndexOf(' ') < 0) d["exceptionType"] = head;
                }
                var top = (stack ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (top != null) d["at"] = top;
            }
            return d;
        }

        /// <summary>Keeps the newest retained report (the previous build's) so at most two exist once this build writes its own.</summary>
        private static void PruneRetainedReports()
        {
            try
            {
                var dir = new DirectoryInfo(StatusFileStore.Directory);
                if (!dir.Exists) return;
                foreach (var f in dir.GetFiles(ReportFilePrefix + "*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(1))
                    try { f.Delete(); } catch { /* best effort */ }
            }
            catch { /* best effort */ }
        }

        /// <summary>Main-thread-free: the native report is projected by the Editor update loop.</summary>
        private static object BuildStatus(Dictionary<string, object> args)
        {
            var result = ToolBuildStatus(args);
            result["statusSource"] = "manage_build";
            result["latestNativeReport"] = s_NativeReport ?? new Dictionary<string, object>
            {
                { "source", "BuildReport.GetLatestReport" }, { "note", "Waiting for the first Editor update." }
            };
            return result;
        }

        private static Dictionary<string, object> ToolBuildStatus(Dictionary<string, object> args)
        {
            var file = StatusFileStore.Read(BuildStatusFile);
            if (file == null)
                return new Dictionary<string, object> { { "status", "idle" }, { "note", "No manage_build build record is retained." } };

            var wanted = ToolRegistry.GetString(args, "buildId");
            var have = file.TryGetValue("buildId", out var haveRaw) ? haveRaw?.ToString() : null;
            if (!string.IsNullOrEmpty(wanted) && !string.Equals(wanted, have, StringComparison.Ordinal))
                return new Dictionary<string, object>
                {
                    { "status", "idle" },
                    { "buildId", wanted },
                    { "note", $"No record of build '{wanted}'; the retained record is '{have}' (records are kept until the next build or editor restart)." }
                };

            var status = StatusOf(file);
            if (status == "building" || status == "queued")
            {
                AddElapsed(file, status == "building" ? "buildStartedAt" : "queuedAt");
                file["note"] = "Keep polling manage_build {action:\"build_status\"}; other main-thread tools will not answer until the build finishes.";
                return file;
            }
            return status == "completed" && !IsFullDetail(args) ? BuildReportSerializer.Summarize(file) : file;
        }

        /// <summary>
        /// Main-thread-free: filters and pages the uncapped report a
        /// DetailedBuildReport build left on disk (see BuildReportQuery), and
        /// optionally copies it to exportPath.
        /// </summary>
        private static object BuildReportAction(Dictionary<string, object> args)
        {
            var record = StatusFileStore.Read(BuildStatusFile);
            var have = record != null && record.TryGetValue("buildId", out var h) ? h?.ToString() : null;
            var wanted = ToolRegistry.GetString(args, "buildId").Trim();
            var id = wanted.Length > 0 ? wanted : have;
            if (string.IsNullOrEmpty(id))
                return new Dictionary<string, object> { { "status", "idle" }, { "note", "No manage_build build record is retained." } };

            var isRetained = string.Equals(id, have, StringComparison.Ordinal);
            var status = isRetained ? StatusOf(record) : null;
            if (status == "queued" || status == "building")
                return new Dictionary<string, object>
                {
                    { "status", status },
                    { "buildId", id },
                    { "note", "The build has not finished; query build_report once build_status reports completed." }
                };

            var name = ReportFilePrefix + id;
            var report = StatusFileStore.Read(name);
            if (report == null)
                return new Dictionary<string, object> { { "status", "idle" }, { "buildId", id }, { "note", MissingReportNote(id, isRetained ? record : null) } };

            var filter = new BuildReportFilter
            {
                Bundle = ToolRegistry.GetString(args, "bundle"),
                AssetPath = ToolRegistry.GetString(args, "assetPath"),
                AssetType = ToolRegistry.GetString(args, "assetType"),
                GroupBy = ToolRegistry.GetString(args, "groupBy", "entry"),
                Offset = ToolRegistry.GetInt(args, "offset", 0),
                Limit = ToolRegistry.GetInt(args, "limit", BuildReportQuery.DefaultLimit)
            };
            var result = BuildReportQuery.Run(report, filter);
            result["buildId"] = id;
            result["reportPath"] = StatusFileStore.PathFor(name);
            foreach (var key in new[] { "result", "target", "subtarget", "platform", "outputPath" })
                if (report.TryGetValue(key, out var v) && v != null) result[key] = v;

            var exportArg = ToolRegistry.GetString(args, "exportPath").Trim();
            if (exportArg.Length > 0)
            {
                if (!TryExportReport(StatusFileStore.PathFor(name), exportArg, out var exported, out var problem))
                    return ToolError.InvalidArgs(problem, new List<object> { Problem("invalid", "exportPath", problem) });
                result["exportedTo"] = exported;
            }
            return result;
        }

        private static string MissingReportNote(string id, Dictionary<string, object> record)
        {
            if (record != null && record.TryGetValue("reportNotRetained", out var why) && why != null) return why.ToString();
            if (record != null && record.TryGetValue("failureKind", out var kind) && kind != null)
                return $"Build '{id}' produced no BuildReport (failureKind '{kind}'), so there is nothing to query; build_status shows its errors.";
            if (record != null && (BuildReportSerializer.Num(record, "optionsMask", (long)BuildOptions.DetailedBuildReport) & (long)BuildOptions.DetailedBuildReport) == 0)
                return $"Build '{id}' ran without DetailedBuildReport, so Unity recorded no packed assets. Build again with options including DetailedBuildReport.";
            return $"No retained report for build '{id}'. Only the latest two DetailedBuildReport builds are kept, and Temp/ is cleared when the editor restarts; " +
                   "BuildReport.GetLatestReport() (run_command) still reads Unity's own copy of the most recent build.";
        }

        /// <summary>Copies the retained report; refuses Assets/ and Packages/ (Unity would import it) and anything but a .json file.</summary>
        private static bool TryExportReport(string source, string exportArg, out string exported, out string problem)
        {
            exported = null;
            problem = null;
            var root = s_ProjectRoot;
            try
            {
                if (!Path.IsPathRooted(exportArg) && root == null)
                {
                    problem = "exportPath must be absolute (the project root is not known yet).";
                    return false;
                }
                var dest = Path.GetFullPath(Path.IsPathRooted(exportArg) ? exportArg : Path.Combine(root, exportArg));
                if (!dest.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    problem = "exportPath must name a .json file.";
                else if (root != null && (IsUnder(dest, Path.Combine(root, "Assets")) || IsUnder(dest, Path.Combine(root, "Packages"))))
                    problem = "exportPath must not be under Assets/ or Packages/: Unity would import the report as an asset. Use e.g. Builds/Reports/report.json.";
                else if (!Directory.Exists(Path.GetDirectoryName(dest)))
                    problem = $"The folder '{Path.GetDirectoryName(dest)}' does not exist; create it first or pick an existing one.";
                if (problem != null) return false;
                File.Copy(source, dest, overwrite: true);
                exported = dest;
                return true;
            }
            catch (Exception ex)
            {
                problem = $"Could not export the report: {ex.Message}";
                return false;
            }
        }

        private static bool IsUnder(string path, string dir)
        {
            var d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return path.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFullDetail(Dictionary<string, object> args) =>
            string.Equals(ToolRegistry.GetString(args, "detail"), "full", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The Player setting that decides Mono vs IL2CPP for this build; null
        /// when Unity cannot say. A Dedicated Server build uses the Server's own
        /// setting (NamedBuildTarget.Server), not the standalone player's.
        /// </summary>
        private static string ScriptingBackendOf(BuildTargetGroup group, StandaloneBuildSubtarget? subtarget)
        {
            try
            {
                var named = subtarget == StandaloneBuildSubtarget.Server
                    ? UnityEditor.Build.NamedBuildTarget.Server
                    : UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(group);
                return PlayerSettings.GetScriptingBackend(named).ToString();
            }
            catch { return null; }
        }

        // ─── standalone subtarget ───────────────

        /// <summary>Key of the building record that remembers the editor's subtarget for ReconcileAfterReload.</summary>
        internal const string EditorSubtargetBeforeKey = "editorSubtargetBefore";

        /// <summary>
        /// subtarget, subtargetSource, and — only when the editor's
        /// standaloneBuildSubtarget or the active Build Profile says otherwise —
        /// editorSubtarget / activeBuildProfile with a subtargetNote saying it was
        /// not used. Nothing for a target without a subtarget.
        /// </summary>
        private static void AddSubtargetIdentity(Dictionary<string, object> d, StandaloneBuildSubtarget? subtarget, string source)
        {
            if (!subtarget.HasValue) return;
            var effective = BuildSupport.SubtargetName(subtarget.Value);
            d["subtarget"] = effective;
            d["subtargetSource"] = source;

            string editor;
            try { editor = BuildSupport.SubtargetName(EditorUserBuildSettings.standaloneBuildSubtarget); }
            catch { return; }
            var profile = ActiveBuildProfile(out var profileSubtarget);
            var editorDiffers = editor != effective;
            var profileDiffers = profileSubtarget != null && profileSubtarget != effective;
            if (!editorDiffers && !profileDiffers) return;

            d["editorSubtarget"] = editor;
            var where = $"the editor's standaloneBuildSubtarget ('{editor}')";
            if (profile != null)
            {
                d["activeBuildProfile"] = profile;
                if (profileSubtarget != null) where += $" and the active Build Profile '{profile}' ('{profileSubtarget}')";
            }
            d["subtargetNote"] = source == "explicit"
                ? $"Subtarget '{effective}' as requested; {where}: not used, and left as it was."
                : $"No subtarget was given, so subtarget '{effective}' (the default); {where}: not inherited, manage_build never does. Pass subtarget:'server' for a Dedicated Server build.";
        }

        /// <summary>Unity 6: the active Build Profile's asset path (null for a platform profile) and, for a standalone profile, its subtarget.</summary>
        private static string ActiveBuildProfile(out string subtarget)
        {
            subtarget = null;
#if UNITY_6000_0_OR_NEWER
            try
            {
                var profile = UnityEditor.Build.Profile.BuildProfile.GetActiveBuildProfile();
                if (profile == null) return null;
                var path = AssetDatabase.GetAssetPath(profile);
                // buildTarget / subtarget are internal; best effort.
                const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var type = profile.GetType();
                if (type.GetProperty("buildTarget", any)?.GetValue(profile) is BuildTarget t && BuildSupport.IsStandalone(t) &&
                    type.GetProperty("subtarget", any)?.GetValue(profile) is StandaloneBuildSubtarget s)
                    subtarget = BuildSupport.SubtargetName(s);
                return string.IsNullOrEmpty(path) ? profile.name : path;
            }
            catch { return null; }
#else
            return null;
#endif
        }

        /// <summary>Puts the editor's standalone subtarget back when a build changed it; true when it did.</summary>
        private static bool RestoreEditorSubtarget(StandaloneBuildSubtarget before)
        {
            try
            {
                if (EditorUserBuildSettings.standaloneBuildSubtarget == before) return false;
                EditorUserBuildSettings.standaloneBuildSubtarget = before;
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] manage_build could not restore the editor's standalone subtarget ({before}): {ex.Message}");
                return false;
            }
        }

        /// <summary>The argProblem for a missing module: notInstalled (platform) or subtargetNotInstalled (subtarget).</summary>
        private static Dictionary<string, object> SupportProblem(BuildSupportResult s)
        {
            var subtargetLevel = s.Code == ToolErrorCodes.BuildSubtargetUnsupported;
            var p = subtargetLevel
                ? Problem("subtargetNotInstalled", "subtarget", s.Message, s.InstalledSubtargets?.Cast<object>().ToList())
                : Problem("notInstalled", "platform", s.Message, InstalledTargetNames());
            p["missingModule"] = s.MissingModule;
            if (s.ModuleId != null) p["moduleId"] = s.ModuleId;
            return p;
        }

        /// <summary>BUILD_TARGET_UNSUPPORTED / BUILD_SUBTARGET_UNSUPPORTED: refused before BuildPipeline (and every preprocessor) ran.</summary>
        private static Dictionary<string, object> SupportError(BuildSupportResult s, BuildTarget target, StandaloneBuildSubtarget? subtarget, string source, List<object> problems)
        {
            var requested = subtarget.HasValue ? BuildSupport.SubtargetName(subtarget.Value) : null;
            var other = s.InstalledSubtargets?.FirstOrDefault(x => x != requested);
            var suggestion = $"Add the '{s.MissingModule}' module{(s.ModuleId != null ? $" (Unity Hub module id '{s.ModuleId}')" : "")} to Unity {Application.unityVersion} " +
                             "with Unity Hub or unity_cli, then build again" +
                             (other != null ? $"; or pass subtarget:'{other}' if a {(other == BuildSupport.Server ? "Dedicated Server" : "player")} build is what you need." :
                              s.Code == ToolErrorCodes.BuildTargetUnsupported ? "; manage_build get_settings lists installedBuildTargets." : ".");
            var extra = new Dictionary<string, object>
            {
                { "target", target.ToString() },
                { "missingModule", s.MissingModule },
                { "supportBasis", s.Basis },
                { "rejectedBeforeBuild", true },
                { "argProblems", problems }
            };
            if (s.ModuleId != null) extra["moduleId"] = s.ModuleId;
            if (s.InstalledSubtargets != null) extra["installedSubtargets"] = s.InstalledSubtargets.Cast<object>().ToList();
            AddSubtargetIdentity(extra, subtarget, source);
            return ToolError.Make(s.Code, s.Message + " Nothing was built; no build step or preprocessor ran.", suggestion, retryable: false, extra);
        }

        /// <summary>get_settings: {target: ["player","server"] | "unknown"} for each standalone target whose module is loaded.</summary>
        private static Dictionary<string, object> InstalledStandaloneSubtargets()
        {
            var d = new Dictionary<string, object>();
            foreach (var t in new[] { BuildTarget.StandaloneWindows64, BuildTarget.StandaloneWindows, BuildTarget.StandaloneLinux64, BuildTarget.StandaloneOSX })
            {
                var list = BuildSupport.InstalledSubtargets(t, out var loaded);
                if (loaded) d[t.ToString()] = list != null ? (object)list.Cast<object>().ToList() : "unknown";
            }
            return d;
        }

        // ─── after a domain reload ───────────────────────────────

        /// <summary>
        /// Settle records a domain reload interrupted: a `switching` switch is
        /// completed when the active target now matches the request, otherwise
        /// failed; a `queued`/`building` build lost its report (the pending
        /// delegate / the blocking call did not survive the reload).
        /// </summary>
        [InitializeOnLoadMethod]
        private static void ReconcileAfterReload()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            try { s_ProjectRoot = ProjectRoot; } catch { /* resolved again on the next load */ }
            EditorApplication.update -= RefreshNativeReport;
            EditorApplication.update += RefreshNativeReport;
            try
            {
                var sw = StatusFileStore.Read(SwitchStatusFile);
                if (sw != null && StatusOf(sw) == "switching")
                {
                    var requested = sw.TryGetValue("requested", out var r) ? r?.ToString() : null;
                    var active = EditorUserBuildSettings.activeBuildTarget.ToString();
                    var ok = string.Equals(requested, active, StringComparison.Ordinal);
                    var fields = new Dictionary<string, object>
                    {
                        { "status", ok ? "completed" : "failed" },
                        { "activeBuildTarget", active },
                        { "finishedAt", DateTime.UtcNow.ToString("o") },
                        { "reconciledAfterReload", true }
                    };
                    if (!ok) fields["error"] = $"The switch did not take effect; the active build target is '{active}'.";
                    StatusFileStore.Update(SwitchStatusFile, fields);
                }

                var b = StatusFileStore.Read(BuildStatusFile);
                var bs = b != null ? StatusOf(b) : null;
                if (bs == "building" || bs == "queued")
                {
                    if (b.TryGetValue("ownerPid", out var pid) && pid?.ToString() != OwnerPid.ToString()) return;
                    lock (s_Lock) { if (s_BuildPending || s_Building) return; }
                    if (BuildPipeline.isBuildingPlayer) return;
                    var fields = new Dictionary<string, object>
                    {
                        { "status", "completed" },
                        { "result", "Unknown" },
                        { "succeeded", false },
                        { "failureKind", "interrupted" },
                        { "interrupted", true },
                        { "errors", new List<object> { new Dictionary<string, object> { { "message", bs == "queued"
                            ? "The editor reloaded its scripting domain before the queued build started; nothing was built."
                            : "The editor reloaded its scripting domain before the build finished; no BuildReport was captured." } } } },
                        { "errorCount", 1 },
                        { "finishedAt", DateTime.UtcNow.ToString("o") },
                        { "reconciledAfterReload", true }
                    };
                    // The interrupted build's finally never ran: put the editor's subtarget back here.
                    if (bs == "building" && b.TryGetValue(EditorSubtargetBeforeKey, out var before) &&
                        Enum.TryParse(before?.ToString(), out StandaloneBuildSubtarget previous) &&
                        RestoreEditorSubtarget(previous))
                        fields["editorSubtargetRestored"] = BuildSupport.SubtargetName(previous);
                    StatusFileStore.Update(BuildStatusFile, fields);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] manage_build status reconciliation failed: {ex.Message}");
            }
        }

        // ─── helpers ─────────────────────────────────────────────

        private static string StatusOf(Dictionary<string, object> file) =>
            file != null && file.TryGetValue("status", out var s) ? s?.ToString() : null;

        private static void AddElapsed(Dictionary<string, object> file, string startKey)
        {
            if (file.TryGetValue(startKey, out var raw) &&
                DateTime.TryParse(raw?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started))
                file["elapsedMs"] = (long)Math.Max(0, (DateTime.UtcNow - started.ToUniversalTime()).TotalMilliseconds);
        }

        private static string FirstString(Dictionary<string, object> args, params string[] keys)
        {
            foreach (var k in keys)
            {
                var v = ToolRegistry.GetString(args, k);
                if (!string.IsNullOrEmpty(v)) return v.Trim();
            }
            return "";
        }

        private static Dictionary<string, object> Problem(string kind, string name, string message, List<object> validValues = null)
        {
            var d = new Dictionary<string, object> { { "kind", kind }, { "name", name }, { "message", message } };
            if (validValues != null) d["validValues"] = validValues;
            return d;
        }

        private static bool TryParseTarget(string name, out BuildTarget target)
        {
            target = EditorUserBuildSettings.activeBuildTarget;
            if (string.IsNullOrEmpty(name) || char.IsDigit(name[0]) || name[0] == '-') return false;
            return Enum.TryParse(name.Trim(), true, out target) && Enum.IsDefined(typeof(BuildTarget), target);
        }

        private static bool IsInstalled(BuildTarget target)
        {
            try { return BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target); }
            catch { return false; }
        }

        /// <summary>Current (non-obsolete, non-sentinel) BuildTarget names.</summary>
        private static List<string> CurrentTargets()
        {
            var names = new List<string>();
            var seen = new HashSet<string>();
            foreach (BuildTarget value in Enum.GetValues(typeof(BuildTarget)))
            {
                if ((int)value <= 0) continue;
                var name = value.ToString();
                if (!seen.Add(name)) continue;
                var field = typeof(BuildTarget).GetField(name);
                if (field != null && field.GetCustomAttribute<ObsoleteAttribute>() != null) continue;
                names.Add(name);
            }
            return names;
        }

        private static List<object> TargetNames() => CurrentTargets().Cast<object>().ToList();

        private static List<object> InstalledTargetNames() =>
            CurrentTargets()
                .Where(n => Enum.TryParse(n, out BuildTarget t) && IsInstalled(t))
                .Cast<object>()
                .ToList();

        private static bool SceneExists(string path) =>
            !string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path));

        private static string ProjectRoot => Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));

        private static string ResolveOutputPath(string output) =>
            Path.IsPathRooted(output) ? Path.GetFullPath(output) : Path.GetFullPath(Path.Combine(ProjectRoot, output));

        /// <summary>Some ancestor directory exists; BuildPlayer creates the leaf itself, nothing is created here.</summary>
        private static bool HasExistingAncestor(string path)
        {
            var dir = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(dir)) return true;
                dir = Path.GetDirectoryName(dir);
            }
            return false;
        }
    }
}

#endif
