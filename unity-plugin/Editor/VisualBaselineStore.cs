// VisualBaselineStore — where visual_baseline keeps its files and how they
// are named.
//
// Location: <project>/VisualBaselines/ by default — OUTSIDE Assets/ so the
// PNGs are never imported as textures, but inside the project so they can be
// committed. Override per call with `dir` or per editor with the
// UNITY_MCP_BASELINE_DIR environment variable; both are project-relative and
// confined to the project root and kept out of Unity-managed folders
// (Library/, Packages/, ProjectSettings/, UserSettings/, Logs/);
// PATH_OUTSIDE_ROOT otherwise.
//
// Per baseline `name` (letters, digits, _ - . and "/" for sub-folders):
//   <name>.png         the reference image
//   <name>.json        sidecar: schema marker, capture spec, environment, check defaults
//   <name>.actual.png  last failing capture   (written by check on failure)
//   <name>.diff.png    last failing diff      (written by check on failure)

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

using UnityEngine;

namespace UnityMCP
{
    internal static class VisualBaselineStore
    {
        public const string DefaultDir = "VisualBaselines";
        public const string EnvVar = "UNITY_MCP_BASELINE_DIR";
        public const int FormatVersion = 1;
        /// <summary>Marker every sidecar carries; *.json files without it (and without the legacy fields) are not baselines.</summary>
        public const string Schema = "unity-mcp/visual-baseline@1";

        private static readonly Regex SegmentPattern = new Regex(@"^[A-Za-z0-9_\-][A-Za-z0-9_\-\.]*$", RegexOptions.Compiled);
        private static readonly string[] ReservedSuffixes = { ".actual", ".diff", ".png", ".json" };

        /// <summary>Pure: is <paramref name="name"/> a safe baseline name ("ui/main_menu", "hero-v2")?</summary>
        public static bool IsValidName(string name, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(name)) { error = "name is required"; return false; }
            if (name.Length > 128) { error = "name must be at most 128 characters"; return false; }
            var parts = name.Split('/');
            foreach (var p in parts)
            {
                if (p.Length == 0) { error = "name must not contain empty path segments, or start/end with '/'"; return false; }
                if (p == "." || p == ".." || !SegmentPattern.IsMatch(p) || p.EndsWith(".", StringComparison.Ordinal))
                {
                    error = $"invalid name segment '{p}': use letters, digits, '_', '-', '.' (not leading/trailing '.'), and '/' between folders";
                    return false;
                }
            }
            foreach (var s in ReservedSuffixes)
            {
                if (name.EndsWith(s, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"name must not end with '{s}' (reserved for baseline files)";
                    return false;
                }
            }
            return true;
        }

        /// <summary>The configured baseline directory (project-relative, forward slashes).</summary>
        public static string ConfiguredDir(string dirArg)
        {
            if (!string.IsNullOrWhiteSpace(dirArg)) return dirArg.Trim();
            var env = System.Environment.GetEnvironmentVariable(EnvVar);
            return string.IsNullOrWhiteSpace(env) ? DefaultDir : env.Trim();
        }

        /// <summary>Resolve the baseline directory to an absolute path confined to the project root.</summary>
        public static bool TryResolveDir(string dirArg, out string fullDir, out string relDir, out Dictionary<string, object> error)
        {
            fullDir = null;
            error = null;
            relDir = ConfiguredDir(dirArg).Replace('\\', '/').TrimEnd('/');
            if (!ProjectPathResolver.TryResolveProjectPath(relDir, false, out fullDir, out var why))
            {
                fullDir = null;
                error = ToolError.Make(ToolErrorCodes.PathOutsideRoot, $"Baseline dir '{relDir}' is not usable: {why}.",
                    $"Use a project-relative folder such as \"{DefaultDir}\" (default) or \"Tests/Visual\".", false);
                return false;
            }
            // Confined under the project, but never inside a Unity-managed folder.
            var projectRel = ProjectPathResolver.ToProjectPath(fullDir) ?? relDir;
            if (IsReservedDir(projectRel, out var reserved))
            {
                fullDir = null;
                error = ToolError.Make(ToolErrorCodes.PathOutsideRoot,
                    $"Baseline dir '{relDir}' is inside the Unity-managed '{reserved}/' folder; baselines may not be stored there.",
                    $"Use a project-relative folder outside {string.Join("/, ", ReservedRoots)}/ — e.g. \"{DefaultDir}\" (default) or \"Tests/Visual\".", false);
                return false;
            }
            return true;
        }

        /// <summary>Top-level project folders a baseline dir may not live in (Unity owns or regenerates them).</summary>
        public static readonly string[] ReservedRoots = { "Library", "Packages", "ProjectSettings", "UserSettings", "Logs" };

        /// <summary>Pure: is the project-relative path inside (or equal to) a reserved top-level folder? Case-insensitive.</summary>
        public static bool IsReservedDir(string projectRelative, out string reservedRoot)
        {
            reservedRoot = null;
            if (string.IsNullOrEmpty(projectRelative)) return false;
            var first = projectRelative.Replace('\\', '/').TrimStart('/').Split('/')[0];
            foreach (var r in ReservedRoots)
            {
                if (string.Equals(first, r, StringComparison.OrdinalIgnoreCase)) { reservedRoot = r; return true; }
            }
            return false;
        }

        /// <summary>Absolute path of one baseline file (suffix: ".png", ".json", ".actual.png", ".diff.png").</summary>
        public static bool TryFile(string fullDir, string name, string suffix, out string fullPath, out string error)
        {
            return ProjectPathResolver.TryResolveUnderRoot(fullDir, name + suffix, false, out fullPath, out error);
        }

        /// <summary>
        /// Read a baseline sidecar. Null when the file is missing, unreadable,
        /// or is some other JSON file (see <see cref="IsBaselineSidecar"/>).
        /// </summary>
        public static Dictionary<string, object> ReadSidecar(string jsonPath)
        {
            try
            {
                if (!File.Exists(jsonPath)) return null;
                var d = MiniJSON.Deserialize(File.ReadAllText(jsonPath)) as Dictionary<string, object>;
                return IsBaselineSidecar(d) ? d : null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] unreadable baseline sidecar {jsonPath}: {ex.Message}");
                return null;
            }
        }

        private static Dictionary<string, object> ReadJsonQuiet(string jsonPath)
        {
            try { return MiniJSON.Deserialize(File.ReadAllText(jsonPath)) as Dictionary<string, object>; }
            catch { return null; }
        }

        /// <summary>
        /// Pure: does this parsed JSON look like a visual_baseline sidecar?
        /// Current sidecars carry "schema": "unity-mcp/visual-baseline@1";
        /// older ones (written before the marker existed) are accepted only
        /// when they have the required baseline fields: formatVersion,
        /// capture {…} and image {width, height}.
        /// </summary>
        public static bool IsBaselineSidecar(Dictionary<string, object> d)
        {
            if (d == null) return false;
            if (d.TryGetValue("schema", out var schema) && schema != null)
                return string.Equals(schema as string, Schema, StringComparison.Ordinal);
            if (!d.TryGetValue("formatVersion", out var fv) || fv == null) return false;
            if (!d.TryGetValue("capture", out var cap) || !(cap is Dictionary<string, object>)) return false;
            if (!d.TryGetValue("image", out var img) || !(img is Dictionary<string, object> im)) return false;
            return im.ContainsKey("width") && im.ContainsKey("height");
        }

        public static void WriteSidecar(string jsonPath, Dictionary<string, object> sidecar)
        {
            if (sidecar != null && !sidecar.ContainsKey("schema")) sidecar["schema"] = Schema;
            var dir = Path.GetDirectoryName(jsonPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(jsonPath, MiniJSON.Serialize(sidecar));
        }

        /// <summary>Every baseline name under the directory (one per sidecar), sorted.</summary>
        public static List<string> ListNames(string fullDir)
        {
            var names = new List<string>();
            if (!Directory.Exists(fullDir)) return names;
            var root = Path.GetFullPath(fullDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var file in ProjectPathResolver.GetFilesUnderRoot(root, "*.json"))
            {
                var rel = file.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
                if (!rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                var name = rel.Substring(0, rel.Length - ".json".Length);
                if (!IsValidName(name, out _)) continue;
                // Only real baseline sidecars count: any other *.json in the
                // folder (tool configs, fixtures) is not a baseline.
                if (!IsBaselineSidecar(ReadJsonQuiet(file))) continue;
                names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            return names;
        }
    }
}

#endif
