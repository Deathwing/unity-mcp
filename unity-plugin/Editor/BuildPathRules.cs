// BuildPathRules — the output directories Unity refuses to build into.
//
// BuildPipeline.BuildPlayer runs DefaultBuildMethods.IsBuildPathValid inside
// its own try, logs the ArgumentException and returns a null report, so a
// rejected path never reaches the caller as an exception. manage_build checks
// the same rules up front (dryRun and the real build share the check) and
// answers INVALID_ARGS instead. Unity's internal method is called through
// reflection when present so the check follows the running editor; Check()
// mirrors Unity 6's rules as the fallback.

#if UNITY_EDITOR

using System;
using System.IO;
using System.Reflection;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class BuildPathRules
    {
        private static readonly string[] s_Reserved = { "Assets", "ProjectSettings", "Library", "Packages", "UserSettings" };
        private static MethodInfo s_UnityCheck;
        private static bool s_Resolved;

        /// <summary>Main thread (Application.dataPath). True when Unity would accept <paramref name="fullPath"/> as a build location.</summary>
        public static bool IsValid(string fullPath, out string message)
        {
            if (TryUnityCheck(fullPath, out var valid, out message)) return valid;
            var projectRoot = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));
            return Check(fullPath, projectRoot, Environment.GetFolderPath(Environment.SpecialFolder.Desktop), out message);
        }

        /// <summary>Unity's internal BuildPlayerWindow.DefaultBuildMethods.IsBuildPathValid; false when it is not available.</summary>
        internal static bool TryUnityCheck(string path, out bool valid, out string message)
        {
            valid = true;
            message = null;
            if (!s_Resolved)
            {
                s_Resolved = true;
                try
                {
                    s_UnityCheck = typeof(BuildPlayerWindow.DefaultBuildMethods).GetMethod("IsBuildPathValid",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
                        new[] { typeof(string), typeof(string).MakeByRefType() }, null);
                    if (s_UnityCheck != null && s_UnityCheck.ReturnType != typeof(bool)) s_UnityCheck = null;
                }
                catch { s_UnityCheck = null; }
            }
            if (s_UnityCheck == null) return false;
            try
            {
                var callArgs = new object[] { path, null };
                valid = (bool)s_UnityCheck.Invoke(null, callArgs);
                message = callArgs[1] as string;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Mirror of Unity 6's IsBuildPathValid: after the same normalization,
        /// a path containing &lt;root&gt;/Assets, /ProjectSettings, /Library,
        /// /Packages or /UserSettings (case-insensitive substring, so
        /// &lt;root&gt;/LibraryBuilds is refused too), or equal to the project
        /// root or the Desktop folder, is refused. Temp is allowed.
        /// </summary>
        internal static bool Check(string path, string projectRoot, string desktopPath, out string message)
        {
            message = null;
            var cleaned = Normalize(path);
            var basePath = Normalize(projectRoot);
            foreach (var dir in s_Reserved)
            {
                if (cleaned.IndexOf(Normalize(basePath + "/" + dir), StringComparison.OrdinalIgnoreCase) < 0) continue;
                message = $"The '{dir}' directory is an internal work directory of Unity and projects should not be built inside it. " +
                          "Please choose another directory for the build output.";
                return false;
            }
            if (cleaned.Equals(basePath, StringComparison.OrdinalIgnoreCase))
            {
                message = "The project root directory should not be used as a build output directory. Please create a subdirectory for the build output.";
                return false;
            }
            if (!string.IsNullOrEmpty(desktopPath) && cleaned.Equals(Normalize(desktopPath), StringComparison.OrdinalIgnoreCase))
            {
                message = "The desktop directory should not be used as a build output directory. Please create a subdirectory for the build output.";
                return false;
            }
            return true;
        }

        /// <summary>Unity's NormalizePath: drop one trailing '.' (not '..') and one trailing separator, then full path with '/'.</summary>
        internal static string Normalize(string path)
        {
            var full = path ?? "";
            if (full.Length > 1 && full[full.Length - 1] == '.' && full[full.Length - 2] != '.')
                full = full.Remove(full.Length - 1);
            if (full.EndsWith("/") || full.EndsWith("\\"))
                full = full.Remove(full.Length - 1);
            full = string.IsNullOrEmpty(full) ? string.Empty : Path.GetFullPath(full);
            return Path.DirectorySeparatorChar == '/' ? full : full.Replace(Path.DirectorySeparatorChar, '/');
        }
    }
}

#endif
