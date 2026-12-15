#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;

using UnityEditor;
using UnityEngine;

namespace UnityMCP
{
    internal static class ProjectPathResolver
    {
        // ─── Authoring root (borrowed from Unity's pipeline package) ───
        //
        // Content-authoring writes (scripts, materials, textures, asset moves)
        // resolve bare paths against a configurable root under Assets/ and are
        // confined to it, so an agent can sandbox itself with
        // manage_editor set_authoring_root {root:"Assets/AgentWork"}. Defaults to
        // "Assets" (whole project). Session-scoped (SessionState) with an
        // UNITY_MCP_AUTHORING_ROOT environment default. Reads and edits of
        // existing files are deliberately NOT confined.

        private const string AuthoringRootKey = "UnityMCP.AuthoringRoot";
        private static string s_AuthoringRoot;

        /// <summary>Project-relative, forward-slashed, e.g. "Assets" or "Assets/AgentWork".</summary>
        internal static string AuthoringRoot
        {
            get
            {
                if (s_AuthoringRoot == null)
                {
                    string stored = null;
                    try { stored = SessionState.GetString(AuthoringRootKey, ""); } catch { }
                    var env = Environment.GetEnvironmentVariable("UNITY_MCP_AUTHORING_ROOT");
                    var candidate = !string.IsNullOrEmpty(stored) ? stored : !string.IsNullOrEmpty(env) ? env : "Assets";
                    s_AuthoringRoot = NormalizeAuthoringRoot(candidate, out _) ?? "Assets";
                }
                return s_AuthoringRoot;
            }
        }

        /// <summary>Absolute path of the authoring root.</summary>
        internal static string AuthoringRootFullPath => Path.GetFullPath(Path.Combine(ProjectRoot, AuthoringRoot.Replace('/', Path.DirectorySeparatorChar)));

        /// <summary>Change the authoring root for this editor session (main thread). Returns the normalized root or null with an error.</summary>
        internal static string TrySetAuthoringRoot(string root, out string error)
        {
            var normalized = NormalizeAuthoringRoot(root, out error);
            if (normalized == null) return null;
            s_AuthoringRoot = normalized;
            try { SessionState.SetString(AuthoringRootKey, normalized); } catch { }
            return normalized;
        }

        /// <summary>Pure: "Assets", "Assets/Sub/Dir" (any separators, optional trailing slash) → canonical form; null + error otherwise.</summary>
        internal static string NormalizeAuthoringRoot(string root, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(root)) { error = "root is required (use 'Assets' for the whole project)"; return null; }
            var r = root.Trim().Replace('\\', '/').TrimEnd('/');
            if (r.IndexOf('\0') >= 0 || Path.IsPathRooted(r)) { error = "root must be a project-relative path under Assets/"; return null; }
            var parts = r.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !string.Equals(parts[0], "Assets", StringComparison.Ordinal)) { error = "root must be 'Assets' or a folder under Assets/ (e.g. Assets/AgentWork)"; return null; }
            foreach (var p in parts)
                if (p == "." || p == "..") { error = "root must not contain '.' or '..' segments"; return null; }
            return string.Join("/", parts);
        }

        /// <summary>
        /// Resolve an agent-supplied authoring path: a bare path ("Materials/Stone.mat")
        /// is taken relative to the authoring root; an explicit "Assets/…" path is
        /// taken relative to the project root. Either way the result must lie under
        /// the authoring root (PATH_OUTSIDE_ROOT otherwise). Rooted paths and ".."
        /// escapes are rejected as before.
        /// </summary>
        internal static bool TryResolveAuthoringPath(string path, bool allowRoot, out string fullPath, out string error)
        {
            fullPath = null;
            error = null;
            if (path == null) { error = "path is required"; return false; }
            path = StripLeadingDotSlash(path);
            if (HasDotSegments(path)) { error = $"path '{path}' must not contain '.' or '..' segments"; return false; }
            var normalized = path.Replace('\\', '/');
            var explicitAssets = normalized.Equals("Assets", StringComparison.Ordinal) || normalized.StartsWith("Assets/", StringComparison.Ordinal);
            var root = explicitAssets ? ProjectRoot : AuthoringRootFullPath;
            if (!TryResolveUnderRoot(root, path, allowRoot, out var candidate, out error)) return false;
            if (!IsUnderRoot(AuthoringRootFullPath, candidate, allowRoot))
            {
                error = $"path '{path}' is outside the authoring root '{AuthoringRoot}' (change it with manage_editor set_authoring_root, or use a path under it)";
                return false;
            }
            fullPath = candidate;
            return true;
        }

        // ─── Write targets (files a tool writes or rewrites) ───────────
        //
        // Every tool that writes a file resolves it here:
        //   • '.' / '..' segments are refused outright (no "Assets/../ProjectSettings/x");
        //   • an absolute path is accepted only inside the project (converted to its
        //     project-relative form);
        //   • an EXISTING file may be rewritten when it lies inside Assets/ or an
        //     embedded package folder Packages/<name>/ (never ProjectSettings/,
        //     Library/, Packages/manifest.json or anything outside the project);
        //   • a NEW file must lie under the authoring root (bare paths are relative to it).

        /// <summary>"./Materials/X.mat" → "Materials/X.mat" (a harmless leading "./" is not an escape).</summary>
        internal static string StripLeadingDotSlash(string path)
        {
            if (path == null) return null;
            var p = path.TrimStart();
            while (p.StartsWith("./", StringComparison.Ordinal) || p.StartsWith(".\\", StringComparison.Ordinal)) p = p.Substring(2);
            return p;
        }

        /// <summary>"assets/X" → "Assets/X", "packages/x" → "Packages/x" (the first segment's case, as on case-insensitive file systems).</summary>
        internal static string CanonicalizeRootSegment(string projectPath)
        {
            foreach (var rootName in new[] { "Assets", "Packages" })
                if (projectPath.Length > rootName.Length && projectPath[rootName.Length] == '/' &&
                    string.Compare(projectPath, 0, rootName, 0, rootName.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    return rootName + projectPath.Substring(rootName.Length);
            return projectPath;
        }

        /// <summary>True when <paramref name="path"/> has a "." or ".." segment (either separator).</summary>
        internal static bool HasDotSegments(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            foreach (var seg in path.Replace('\\', '/').Split('/'))
                if (seg == "." || seg == "..") return true;
            return false;
        }

        /// <summary>Project-relative forward-slashed form ("Assets/…", "Packages/…") of a full path inside the project, else null.</summary>
        internal static string ToProjectPath(string fullPath)
        {
            try
            {
                var full = Path.GetFullPath(fullPath);
                var root = ProjectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(root, PathComparison)) return null;
                return full.Substring(root.Length).Replace('\\', '/');
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return null;
            }
        }

        /// <summary>"Assets/…" or "Packages/&lt;embedded package&gt;/…" (a real folder in the project's Packages/ directory).</summary>
        internal static bool IsEditableProjectPath(string projectPath)
        {
            if (string.IsNullOrEmpty(projectPath)) return false;
            var p = projectPath.Replace('\\', '/');
            if (p.StartsWith("Assets/", StringComparison.Ordinal)) return true;
            if (!p.StartsWith("Packages/", StringComparison.Ordinal)) return false;
            var parts = p.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) return false;
            try { return Directory.Exists(Path.Combine(ProjectRoot, "Packages", parts[1])); }
            catch { return false; }
        }

        /// <summary>
        /// Resolve an EXISTING file a tool rewrites in place. "Assets/…" / "Packages/…" are
        /// project-relative; a bare path is looked up under the authoring root, then Assets/;
        /// an absolute path must lie inside the project. <paramref name="notFound"/> is true
        /// when the path is acceptable but no file exists there.
        /// </summary>
        internal static bool TryResolveExistingFileForWrite(string path, out string fullPath, out string projectPath, out bool notFound, out string error)
        {
            fullPath = null;
            projectPath = null;
            notFound = false;
            if (!TryNormalizeWritePath(path, out var normalized, out error)) return false;

            var explicitRoot = normalized.StartsWith("Assets/", StringComparison.Ordinal) || normalized.StartsWith("Packages/", StringComparison.Ordinal);
            var candidates = explicitRoot
                ? new[] { normalized }
                : new[] { AuthoringRoot + "/" + normalized, "Assets/" + normalized };
            string firstError = null;
            foreach (var candidate in candidates)
            {
                if (!IsEditableProjectPath(candidate))
                {
                    firstError = firstError ?? $"'{path}' is outside Assets/ and the project's embedded packages (Packages/<name>/) — only files there can be written";
                    continue;
                }
                if (!TryResolveUnderRoot(ProjectRoot, candidate, false, out var full, out var why))
                {
                    firstError = firstError ?? why;
                    continue;
                }
                if (File.Exists(full))
                {
                    fullPath = full;
                    projectPath = candidate;
                    error = null;
                    return true;
                }
            }
            if (firstError != null && explicitRoot) { error = firstError; return false; }
            notFound = true;
            error = $"File not found: {path}";
            return false;
        }

        /// <summary>
        /// Resolve a file a tool is about to write: an existing file follows
        /// <see cref="TryResolveExistingFileForWrite"/>; a new one must lie under the
        /// authoring root (bare paths relative to it). <paramref name="exists"/> tells which.
        /// </summary>
        internal static bool TryResolveWriteTarget(string path, out string fullPath, out string projectPath, out bool exists, out string error)
        {
            exists = false;
            if (TryResolveExistingFileForWrite(path, out fullPath, out projectPath, out var notFound, out error))
            {
                exists = true;
                return true;
            }
            if (!notFound) return false;
            if (!TryNormalizeWritePath(path, out var normalized, out error)) return false;
            if (!TryResolveAuthoringPath(normalized, false, out var full, out error)) return false;
            fullPath = full;
            projectPath = ToProjectPath(full);
            return projectPath != null || Fail(out error, $"'{path}' is outside the project");
        }

        private static bool Fail(out string error, string message)
        {
            error = message;
            return false;
        }

        /// <summary>Trim, forward slashes, no NUL / dot segments; an absolute path becomes project-relative (or is refused).</summary>
        private static bool TryNormalizeWritePath(string path, out string normalized, out string error)
        {
            normalized = null;
            error = null;
            if (string.IsNullOrWhiteSpace(path)) { error = "path is required"; return false; }
            if (path.IndexOf('\0') >= 0) { error = "path must not contain NUL characters"; return false; }
            var p = StripLeadingDotSlash(path.Trim()).Replace('\\', '/');
            if (HasDotSegments(p)) { error = $"path '{path}' must not contain '.' or '..' segments"; return false; }
            var unslashed = p.TrimStart('/');
            if (unslashed.StartsWith("Assets/", StringComparison.Ordinal) || unslashed.StartsWith("Packages/", StringComparison.Ordinal)) p = unslashed;
            else if (Path.IsPathRooted(p))
            {
                var rel = ToProjectPath(p);
                if (rel == null) { error = $"path '{path}' is outside the project"; return false; }
                rel = CanonicalizeRootSegment(rel);
                // An absolute path names one exact place: never re-root it under the authoring root.
                if (!rel.StartsWith("Assets/", StringComparison.Ordinal) && !rel.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    error = $"path '{path}' is inside the project but outside Assets/ and Packages/ — only files there can be written";
                    return false;
                }
                p = rel;
            }
            p = p.TrimStart('/');
            if (p.Length == 0) { error = "path is required"; return false; }
            normalized = p;
            return true;
        }

        internal static bool TryResolveProjectPath(string path, bool allowRoot, out string fullPath, out string error)
        {
            return TryResolveUnderRoot(ProjectRoot, path, allowRoot, out fullPath, out error);
        }

        internal static bool TryResolveAssetsPath(string path, bool allowRoot, out string fullPath, out string error)
        {
            return TryResolveUnderRoot(Application.dataPath, path, allowRoot, out fullPath, out error);
        }

        internal static bool TryResolveUnderRoot(
            string root,
            string path,
            bool allowRoot,
            out string fullPath,
            out string error)
        {
            fullPath = null;
            error = null;

            if (path == null || (!allowRoot && path.Length == 0))
            {
                error = "path is required";
                return false;
            }

            if (path.IndexOf('\0') >= 0)
            {
                error = "path must not contain NUL characters";
                return false;
            }

            if (Path.IsPathRooted(path))
            {
                error = "path must be relative";
                return false;
            }

            try
            {
                var canonicalRoot = Path.GetFullPath(root);
                var candidate = Path.GetFullPath(Path.Combine(canonicalRoot, path));
                var comparison = PathComparison;

                if (string.Equals(candidate, canonicalRoot, comparison))
                {
                    if (!allowRoot)
                    {
                        error = "path must identify an item below the allowed root";
                        return false;
                    }

                    fullPath = candidate;
                    return true;
                }

                var rootBoundary = canonicalRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (!candidate.StartsWith(rootBoundary, comparison))
                {
                    error = "path escapes the allowed root";
                    return false;
                }

                if (!HasSafeExistingComponents(canonicalRoot, candidate, out error))
                    return false;

                fullPath = candidate;
                return true;
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is NotSupportedException ||
                ex is PathTooLongException)
            {
                error = $"invalid path: {ex.Message}";
                return false;
            }
        }

        private static bool HasSafeExistingComponents(string canonicalRoot, string candidate, out string error)
        {
            error = null;
            var relativePath = candidate.Substring(canonicalRoot.Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var components = relativePath.Split(new[]
            {
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar
            }, StringSplitOptions.RemoveEmptyEntries);
            var currentPath = canonicalRoot;

            foreach (var component in components)
            {
                currentPath = Path.Combine(currentPath, component);

                try
                {
                    var attributes = File.GetAttributes(currentPath);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        error = "path must not traverse symbolic links or reparse points";
                        return false;
                    }
                }
                catch (FileNotFoundException)
                {
                    return true;
                }
                catch (DirectoryNotFoundException)
                {
                    return true;
                }
                catch (IOException ex)
                {
                    error = $"unable to validate path: {ex.Message}";
                    return false;
                }
                catch (UnauthorizedAccessException ex)
                {
                    error = $"unable to validate path: {ex.Message}";
                    return false;
                }
            }

            return true;
        }

        internal static string ToAssetPath(string validatedFullPath)
        {
            var assetsRoot = Path.GetFullPath(Application.dataPath);
            var relativePath = validatedFullPath.Substring(assetsRoot.Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace(Path.DirectorySeparatorChar, '/');
            return relativePath.Length == 0 ? "Assets" : "Assets/" + relativePath;
        }

        internal static List<string> GetFilesUnderRoot(string trustedRoot, string searchPattern)
        {
            var files = new List<string>();
            var canonicalRoot = Path.GetFullPath(trustedRoot);
            var directories = new Stack<string>();

            if (!TryGetSafeAttributes(canonicalRoot, out var rootAttributes) ||
                (rootAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                return files;
            }

            directories.Push(canonicalRoot);
            while (directories.Count > 0)
            {
                var directory = directories.Pop();
                if (!IsUnderRoot(canonicalRoot, directory, true) ||
                    !TryGetSafeAttributes(directory, out var directoryAttributes) ||
                    (directoryAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                {
                    continue;
                }

                string[] childFiles;
                string[] childDirectories;
                try
                {
                    childFiles = Directory.GetFiles(directory, searchPattern, SearchOption.TopDirectoryOnly);
                    childDirectories = Directory.GetDirectories(directory, "*", SearchOption.TopDirectoryOnly);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (System.Security.SecurityException)
                {
                    continue;
                }

                foreach (var file in childFiles)
                {
                    if (IsUnderRoot(canonicalRoot, file, false) &&
                        TryGetSafeAttributes(file, out var attributes) &&
                        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                    {
                        files.Add(Path.GetFullPath(file));
                    }
                }

                foreach (var childDirectory in childDirectories)
                {
                    if (IsUnderRoot(canonicalRoot, childDirectory, false) &&
                        TryGetSafeAttributes(childDirectory, out var attributes) &&
                        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                    {
                        directories.Push(Path.GetFullPath(childDirectory));
                    }
                }
            }

            return files;
        }

        private static bool TryGetSafeAttributes(string path, out FileAttributes attributes)
        {
            try
            {
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (IOException)
            {
                attributes = default(FileAttributes);
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                attributes = default(FileAttributes);
                return false;
            }
            catch (System.Security.SecurityException)
            {
                attributes = default(FileAttributes);
                return false;
            }
        }

        private static bool IsUnderRoot(string canonicalRoot, string path, bool allowRoot)
        {
            try
            {
                var candidate = Path.GetFullPath(path);
                if (string.Equals(candidate, canonicalRoot, PathComparison))
                    return allowRoot;

                var rootBoundary = canonicalRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                return candidate.StartsWith(rootBoundary, PathComparison);
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is NotSupportedException ||
                ex is PathTooLongException)
            {
                return false;
            }
        }

        private static string ProjectRoot => Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));

        private static StringComparison PathComparison =>
            Application.platform == RuntimePlatform.WindowsEditor
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
    }
}

#endif
