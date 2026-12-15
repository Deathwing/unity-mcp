// AuthoringAssets — shared plumbing for tools that create NEW asset files
// (prefabs, variants, ScriptableObjects, materials): resolve the agent's path
// through the authoring root (bare paths are relative to it, explicit
// "Assets/…" paths must lie under it), enforce the extension, create missing
// parent folders, and refuse to replace an existing asset unless the caller
// passed overwrite:true (+ confirm:true, via MutationGate).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;

using UnityEditor;

namespace UnityMCP
{
    internal static class AuthoringAssets
    {
        /// <summary>
        /// Resolve <paramref name="raw"/> as a new asset path under the authoring
        /// root. A missing extension is appended; a different one is rejected.
        /// Yields the project-relative "Assets/…" form.
        /// </summary>
        public static bool TryResolveNewAssetPath(string raw, string extension, string argName, out string assetPath, out Dictionary<string, object> error)
        {
            assetPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = ToolError.InvalidArgs($"{argName} is required (e.g. 'Assets/Generated/Thing{extension}').");
                return false;
            }
            var p = raw.Trim().Replace('\\', '/');
            var ext = Path.GetExtension(p);
            if (string.IsNullOrEmpty(ext)) p += extension;
            else if (!string.Equals(ext, extension, StringComparison.OrdinalIgnoreCase))
            {
                error = ToolError.InvalidArgs($"{argName} must end with '{extension}' (got '{ext}').");
                return false;
            }
            if (!ProjectPathResolver.TryResolveAuthoringPath(p, false, out var full, out var pathError))
            {
                error = ToolError.Make(ToolErrorCodes.PathOutsideRoot, pathError,
                    "Use a path under the authoring root (manage_editor get_authoring_root), or widen it with set_authoring_root.");
                return false;
            }
            assetPath = ProjectPathResolver.ToAssetPath(full);
            return true;
        }

        /// <summary>True when an asset (or a stray file) already occupies <paramref name="assetPath"/>.</summary>
        public static bool Exists(string assetPath) =>
            AssetDatabase.LoadMainAssetAtPath(assetPath) != null || File.Exists(assetPath);

        /// <summary>The refusal for an existing target when overwrite was not requested.</summary>
        public static Dictionary<string, object> ExistsError(string assetPath, string argName, string guidNote)
        {
            return ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"An asset already exists at '{assetPath}' ({argName}).",
                $"Pick another path, or pass overwrite:true with confirm:true to replace it ({guidNote}).",
                false,
                new Dictionary<string, object> { { "exists", true }, { "assetPath", assetPath } });
        }

        /// <summary>
        /// Replace a text file without ever leaving it half-written: the content goes to a
        /// sibling temp file ("~" suffix, which Unity's importer ignores) that then replaces
        /// the target (File.Replace; a copy + delete where that is unavailable).
        /// </summary>
        public static bool TryWriteTextAtomic(string path, string content, out string error)
        {
            error = null;
            var tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp~";
            try
            {
                File.WriteAllText(tmp, content, new System.Text.UTF8Encoding(false));
                if (File.Exists(path))
                {
                    // File.Replace is atomic on .NET/Windows; older Mono (Unity 2022.3) rejects it
                    // for some paths, so fall back to an overwriting copy.
                    try { File.Replace(Path.GetFullPath(tmp), Path.GetFullPath(path), null); }
                    catch (Exception ex) when (ex is PlatformNotSupportedException || ex is IOException || ex is UnauthorizedAccessException)
                    {
                        File.Copy(tmp, path, true);
                        File.Delete(tmp);
                    }
                }
                else File.Move(tmp, path);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                return false;
            }
        }

        /// <summary>Creates any missing parent folders of an 'Assets/...' path via AssetDatabase.</summary>
        public static bool EnsureParentFolders(string assetPath, out string error)
        {
            error = null;
            var lastSlash = assetPath.LastIndexOf('/');
            if (lastSlash <= 0) return true;
            var folder = assetPath.Substring(0, lastSlash);
            if (AssetDatabase.IsValidFolder(folder))
                return true;

            var parts = folder.Split('/');
            var current = parts[0]; // "Assets"
            for (int i = 1; i < parts.Length; i++)
            {
                var next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    var guid = AssetDatabase.CreateFolder(current, parts[i]);
                    if (string.IsNullOrEmpty(guid))
                    {
                        error = $"Failed to create folder '{next}'";
                        return false;
                    }
                }
                current = next;
            }
            return true;
        }
    }
}

#endif
