// BuildSupport — is a build target, and for the desktop standalone targets
// its Player / Dedicated Server subtarget, installed in the running editor?
//
// manage_build asks before BuildPipeline.BuildPlayer runs. Unity itself only
// notices a missing subtarget after the IPreprocessBuildWithReport callbacks
// ("Dedicated Server support for Win is not installed"), which in a large
// project is minutes into the build.
//
// Public APIs only. BuildPipeline.IsBuildTargetSupported says the platform
// module is loaded, but a Windows module with only player builds and a Linux
// module with only Dedicated Server builds both count as supported. The
// module's Variations folder (under BuildPipeline.GetPlaybackEngineDirectory)
// holds one directory per installed player binary, named
// <arch>_<player|server>_<development|nondevelopment>_<mono|il2cpp>
// (win64_player_development_mono, linux64_server_nondevelopment_il2cpp — the
// same scheme in 2022.3 and Unity 6). A folder without those tokens is an
// unknown layout: the server subtarget then falls back to Unity's internal
// BuildPipeline.IsServerBuildPlatformSupported when it exists, and anything
// else is let through for Unity to judge (basis "unverified").

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using UnityEditor;

namespace UnityMCP
{
    internal sealed class BuildSupportResult
    {
        public bool Supported = true;
        /// <summary>BUILD_TARGET_UNSUPPORTED or BUILD_SUBTARGET_UNSUPPORTED when not supported.</summary>
        public string Code;
        public string Message;
        /// <summary>Unity Hub's name for the module to add, e.g. "Windows Dedicated Server Build Support".</summary>
        public string MissingModule;
        /// <summary>Unity Hub module id, e.g. "windows-server"; null when not known.</summary>
        public string ModuleId;
        /// <summary>How the answer was reached: buildTargetSupported, variations, unityServerCheck or unverified.</summary>
        public string Basis;
        /// <summary>Standalone only: the subtargets this editor can build for the target ("player", "server"); null when unknown.</summary>
        public List<string> InstalledSubtargets;

        public static BuildSupportResult Ok(string basis, List<string> installed = null) =>
            new BuildSupportResult { Supported = true, Basis = basis, InstalledSubtargets = installed };
    }

    internal enum VariationVerdict
    {
        /// <summary>No variation carries a player/server token: the layout is not one this check knows.</summary>
        Unknown,
        Ok,
        /// <summary>Variations exist, none for the requested subtarget.</summary>
        SubtargetMissing,
        /// <summary>The subtarget exists, but not for the requested scripting backend.</summary>
        BackendMissing,
        /// <summary>The subtarget exists, but not as a development (or non-development) build.</summary>
        DevelopmentMissing
    }

    internal static class BuildSupport
    {
        internal const string Player = "player";
        internal const string Server = "server";

        /// <summary>
        /// Test seam for what the editor has installed: target → (platform
        /// module loaded, Variations directory names or null). Null = ask the
        /// running editor. While set, Unity's internal server check is skipped too.
        /// </summary>
        internal static Func<BuildTarget, (bool loaded, IList<string> variations)> ProbeOverride;

        /// <summary>The desktop targets that have a Player / Dedicated Server subtarget.</summary>
        internal static bool IsStandalone(BuildTarget target) =>
            target == BuildTarget.StandaloneWindows || target == BuildTarget.StandaloneWindows64 ||
            target == BuildTarget.StandaloneLinux64 || target == BuildTarget.StandaloneOSX;

        /// <summary>"player" / "server", case-insensitive → the Unity value.</summary>
        internal static bool TryParseSubtarget(string value, out StandaloneBuildSubtarget subtarget)
        {
            subtarget = StandaloneBuildSubtarget.Player;
            var v = (value ?? "").Trim();
            if (v.Equals(Player, StringComparison.OrdinalIgnoreCase)) return true;
            if (!v.Equals(Server, StringComparison.OrdinalIgnoreCase)) return false;
            subtarget = StandaloneBuildSubtarget.Server;
            return true;
        }

        /// <summary>"player" / "server"; Unity's Default (0) means the player.</summary>
        internal static string SubtargetName(StandaloneBuildSubtarget subtarget) =>
            subtarget == StandaloneBuildSubtarget.Server ? Server : Player;

        /// <summary>The variation token for a scripting backend name (Mono2x → mono, IL2CPP → il2cpp); null when there is none.</summary>
        internal static string BackendToken(string backend)
        {
            if (string.IsNullOrEmpty(backend)) return null;
            if (backend.StartsWith("Mono", StringComparison.OrdinalIgnoreCase)) return "mono";
            if (backend.Equals("IL2CPP", StringComparison.OrdinalIgnoreCase)) return "il2cpp";
            return null;
        }

        public static BuildSupportResult Check(BuildTarget target, StandaloneBuildSubtarget? subtarget, bool development, string backend)
        {
            var token = BackendToken(backend);
            var (loaded, names) = Probe(target);
            if (!loaded)
                return Unsupported(ToolErrorCodes.BuildTargetUnsupported, target, subtarget, token,
                    $"Build support for {target} is not installed in this editor (Unity {UnityEngine.Application.unityVersion}).",
                    "buildTargetSupported", null);
            if (!subtarget.HasValue) return BuildSupportResult.Ok("buildTargetSupported");

            var server = subtarget.Value == StandaloneBuildSubtarget.Server;
            var verdict = Evaluate(names, server, development, token, out var installed);
            var label = server ? "Dedicated Server" : "player";
            switch (verdict)
            {
                case VariationVerdict.Ok:
                    return BuildSupportResult.Ok("variations", installed);
                case VariationVerdict.SubtargetMissing:
                    return Unsupported(ToolErrorCodes.BuildSubtargetUnsupported, target, subtarget, token,
                        $"{PlatformLabel(target)} {label} build support is not installed in this editor (Unity {UnityEngine.Application.unityVersion}): " +
                        $"{target} can only build {Describe(installed)}.",
                        "variations", installed);
                case VariationVerdict.BackendMissing:
                    return Unsupported(ToolErrorCodes.BuildSubtargetUnsupported, target, subtarget, token,
                        $"{PlatformLabel(target)} {label} build support for the {backend} scripting backend is not installed in this editor (Unity {UnityEngine.Application.unityVersion}); " +
                        $"the backend is the Player setting of NamedBuildTarget.{(server ? "Server" : "Standalone")}.",
                        "variations", installed);
                case VariationVerdict.DevelopmentMissing:
                    return Unsupported(ToolErrorCodes.BuildSubtargetUnsupported, target, subtarget, token,
                        $"{PlatformLabel(target)} {label} build support has no {(development ? "development" : "non-development")} {backend} player in this editor (Unity {UnityEngine.Application.unityVersion}).",
                        "variations", installed);
            }

            // Unknown layout: only the server subtarget has a second opinion.
            if (server && ProbeOverride == null && TryUnityServerCheck(target, out var serverOk))
                return serverOk
                    ? BuildSupportResult.Ok("unityServerCheck")
                    : Unsupported(ToolErrorCodes.BuildSubtargetUnsupported, target, subtarget, token,
                        $"{PlatformLabel(target)} Dedicated Server build support is not installed in this editor (Unity {UnityEngine.Application.unityVersion}).",
                        "unityServerCheck", null);
            return BuildSupportResult.Ok("unverified");
        }

        /// <summary>
        /// Pure: judges the Variations folder's directory names. Tokens are
        /// '_'-separated segments, so "nondevelopment" never matches
        /// "development". A dimension (development, backend) is only enforced
        /// when the names carry it. <paramref name="installed"/> lists the
        /// subtargets seen ("player", "server"), or null for an unknown layout.
        /// </summary>
        internal static VariationVerdict Evaluate(IEnumerable<string> names, bool server, bool development, string backendToken, out List<string> installed)
        {
            installed = null;
            var wanted = server ? Server : Player;
            var tokenized = (names ?? Enumerable.Empty<string>())
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => n.ToLowerInvariant().Split('_'))
                .Where(s => s.Contains(Player) || s.Contains(Server))
                .ToList();
            if (tokenized.Count == 0) return VariationVerdict.Unknown;

            installed = new List<string>();
            if (tokenized.Any(s => s.Contains(Player))) installed.Add(Player);
            if (tokenized.Any(s => s.Contains(Server))) installed.Add(Server);

            var matching = tokenized.Where(s => s.Contains(wanted)).ToList();
            if (matching.Count == 0) return VariationVerdict.SubtargetMissing;

            if (backendToken != null && matching.Any(s => s.Contains("mono") || s.Contains("il2cpp")))
            {
                matching = matching.Where(s => s.Contains(backendToken)).ToList();
                if (matching.Count == 0) return VariationVerdict.BackendMissing;
            }
            if (matching.Any(s => s.Contains("development") || s.Contains("nondevelopment")))
            {
                var dev = development ? "development" : "nondevelopment";
                if (!matching.Any(s => s.Contains(dev))) return VariationVerdict.DevelopmentMissing;
            }
            return VariationVerdict.Ok;
        }

        /// <summary>
        /// The subtargets a standalone <paramref name="target"/> can build here
        /// ("player", "server"); null when its module is not loaded
        /// (<paramref name="loaded"/> false) or the Variations layout is unknown.
        /// </summary>
        internal static List<string> InstalledSubtargets(BuildTarget target, out bool loaded)
        {
            var probe = Probe(target);
            loaded = probe.loaded;
            if (!loaded || !IsStandalone(target)) return null;
            Evaluate(probe.variations, false, false, null, out var installed);
            return installed;
        }

        /// <summary>Whether the platform module is loaded, and (standalone only) its Variations directory names.</summary>
        private static (bool loaded, IList<string> variations) Probe(BuildTarget target)
        {
            if (ProbeOverride != null) return ProbeOverride(target);
            bool loaded;
            try { loaded = BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target); }
            catch { loaded = false; }
            return (loaded, loaded && IsStandalone(target) ? VariationNames(target) : null);
        }

        /// <summary>Directory names under the target's Variations folder; null when there is none. Call only for a loaded module (Unity logs an error otherwise).</summary>
        private static List<string> VariationNames(BuildTarget target)
        {
            try
            {
                var engine = BuildPipeline.GetPlaybackEngineDirectory(target, BuildOptions.None);
                if (string.IsNullOrEmpty(engine)) return null;
                var dir = Path.Combine(engine, "Variations");
                return Directory.Exists(dir) ? Directory.GetDirectories(dir).Select(Path.GetFileName).ToList() : null;
            }
            catch { return null; }
        }

        private static MethodInfo s_ServerCheck;
        private static bool s_ServerCheckResolved;

        /// <summary>Unity's internal BuildPipeline.IsServerBuildPlatformSupported(BuildTarget), what the Build Profiles window asks; false when it is not reachable.</summary>
        private static bool TryUnityServerCheck(BuildTarget target, out bool supported)
        {
            supported = true;
            if (!s_ServerCheckResolved)
            {
                s_ServerCheckResolved = true;
                try
                {
                    s_ServerCheck = typeof(BuildPipeline).GetMethod("IsServerBuildPlatformSupported",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(BuildTarget) }, null);
                    if (s_ServerCheck != null && s_ServerCheck.ReturnType != typeof(bool)) s_ServerCheck = null;
                }
                catch { s_ServerCheck = null; }
            }
            if (s_ServerCheck == null) return false;
            try
            {
                supported = (bool)s_ServerCheck.Invoke(null, new object[] { target });
                return true;
            }
            catch { return false; }
        }

        private static BuildSupportResult Unsupported(string code, BuildTarget target, StandaloneBuildSubtarget? subtarget, string backendToken,
            string message, string basis, List<string> installed)
        {
            var server = subtarget == StandaloneBuildSubtarget.Server;
            var (module, id) = ModuleFor(target, subtarget.HasValue ? server : (bool?)null, backendToken);
            return new BuildSupportResult
            {
                Supported = false,
                Code = code,
                Message = message,
                MissingModule = module,
                ModuleId = id,
                Basis = basis,
                InstalledSubtargets = installed
            };
        }

        private static string Describe(List<string> installed) =>
            installed == null || installed.Count == 0 ? "nothing"
                : string.Join(" and ", installed.Select(s => s == Server ? "Dedicated Server builds" : "player builds"));

        internal static string PlatformLabel(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64: return "Windows";
                case BuildTarget.StandaloneLinux64: return "Linux";
                case BuildTarget.StandaloneOSX: return "Mac";
                default: return target.ToString();
            }
        }

        /// <summary>
        /// Unity Hub's module name and id for what is missing: the Dedicated
        /// Server module for a server build, the Mono/IL2CPP player module for
        /// a standalone player, the platform module otherwise.
        /// </summary>
        internal static (string name, string id) ModuleFor(BuildTarget target, bool? server, string backendToken)
        {
            if (IsStandalone(target))
            {
                var label = PlatformLabel(target);
                var prefix = label == "Windows" ? "windows" : label == "Linux" ? "linux" : "mac";
                if (server == true) return ($"{label} Dedicated Server Build Support", prefix + "-server");
                return backendToken == "il2cpp"
                    ? ($"{label} Build Support (IL2CPP)", prefix + "-il2cpp")
                    : ($"{label} Build Support (Mono)", prefix + "-mono");
            }
            switch (target)
            {
                case BuildTarget.Android: return ("Android Build Support", "android");
                case BuildTarget.iOS: return ("iOS Build Support", "ios");
                case BuildTarget.tvOS: return ("tvOS Build Support", "appletv");
                case BuildTarget.WebGL: return ("Web Build Support", "webgl");
                case BuildTarget.WSAPlayer: return ("Universal Windows Platform Build Support", "universal-windows-platform");
                default: return ($"{target} Build Support", null);
            }
        }
    }
}

#endif
