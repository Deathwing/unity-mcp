// AssetStoreLocal — the offline half of manage_asset_store: where the editor
// keeps downloaded Asset Store packages, what is in that cache, and how a
// package's entries would land in the open project.
//
// Cache location, most specific first (the same order Unity applies):
//   1. the editor's own setting (Preferences > Package Manager > "My Assets"
//      cache location, or the ASSETSTORE_CACHE_PATH environment variable it
//      already folds in) via the internal AssetStoreCachePathManager.GetConfig();
//   2. ASSETSTORE_CACHE_PATH when that reflection is unavailable;
//   3. the platform default root (%APPDATA%\Unity, ~/Library/Unity,
//      ~/.local/share/unity3d).
// The configured value is the ROOT; packages live in "<root>/Asset Store-5.x".
// Unity 6 nests categories ("Particle Systems/Magic"), older editors flattened
// them ("Particle SystemsMagic") — the gzip-header metadata is authoritative.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

namespace UnityMCP
{
    internal sealed class AssetStoreCacheLocation
    {
        /// <summary>Folder holding the packages ("…/Asset Store-5.x").</summary>
        public string PackagesPath;
        /// <summary>The configured root the editor appends "Asset Store-5.x" to.</summary>
        public string RootPath;
        /// <summary>editorConfig | environment | platformDefault.</summary>
        public string Source;
        /// <summary>Unity's own ConfigSource (Default / User / Environment / …) when read from the editor.</summary>
        public string EditorConfigSource;
        public string DefaultRootPath;
        public bool Exists;

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>
            {
                { "path", PackagesPath },
                { "root", RootPath },
                { "source", Source },
                { "exists", Exists }
            };
            if (!string.IsNullOrEmpty(EditorConfigSource)) d["editorConfigSource"] = EditorConfigSource;
            if (!string.IsNullOrEmpty(DefaultRootPath) && !string.Equals(DefaultRootPath, RootPath, StringComparison.OrdinalIgnoreCase)) d["defaultRoot"] = DefaultRootPath;
            return d;
        }
    }

    internal sealed class CachedAssetStorePackage
    {
        public string FullPath;
        public string RelativePath;
        public string Publisher;
        public string Category;
        public string Name;
        public long Size;
        public DateTime ModifiedUtc;
        public UnityPackageHeaderInfo Header;

        public long ProductId => Header?.ProductId ?? 0;

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>
            {
                { "name", Name },
                { "publisher", Publisher },
                { "category", Category },
                { "size", Size },
                { "sizeText", AssetStoreLocal.FormatBytes(Size) },
                { "modified", ModifiedUtc.ToString("o", CultureInfo.InvariantCulture) },
                { "path", FullPath }
            };
            if (Header != null)
            {
                if (Header.ProductId > 0) d["productId"] = Header.ProductId;
                if (!string.IsNullOrEmpty(Header.Version)) d["version"] = Header.Version;
                if (Header.UploadId > 0) d["uploadId"] = Header.UploadId;
                if (!string.IsNullOrEmpty(Header.PublishedDate)) d["publishedDate"] = Header.PublishedDate;
                if (!string.IsNullOrEmpty(Header.UnityVersion)) d["unityVersion"] = Header.UnityVersion;
            }
            return d;
        }
    }

    /// <summary>How one package entry relates to the open project.</summary>
    internal static class ImportConflict
    {
        /// <summary>Nothing at the path and the GUID is unknown: a plain add.</summary>
        public const string New = "new";
        /// <summary>The same asset (GUID) already sits at the same path: Unity replaces it in place.</summary>
        public const string Update = "update";
        /// <summary>The GUID already exists at another path: Unity updates THAT asset where it is, not the package path.</summary>
        public const string Moved = "moved";
        /// <summary>A different asset (other GUID) occupies the package path.</summary>
        public const string PathTaken = "pathTaken";
        /// <summary>A folder entry whose folder already exists (harmless).</summary>
        public const string FolderExists = "folderExists";

        public static bool IsBlocking(string kind) => kind == Update || kind == Moved || kind == PathTaken;
    }

    internal sealed class EntryAssessment
    {
        public UnityPackageEntry Entry;
        public string Kind;
        public string ExistingPath;
        public string ExistingGuid;
        public bool OutsideAssets;
        public bool OutsideAuthoringRoot;

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object> { { "path", Entry.Path }, { "guid", Entry.Guid } };
            if (Entry.IsFolder) d["folder"] = true;
            else d["size"] = Entry.Size;
            d["status"] = Kind;
            if (!string.IsNullOrEmpty(ExistingPath)) d["existingPath"] = ExistingPath;
            if (!string.IsNullOrEmpty(ExistingGuid)) d["existingGuid"] = ExistingGuid;
            if (OutsideAssets) d["outsideAssets"] = true;
            if (OutsideAuthoringRoot) d["outsideAuthoringRoot"] = true;
            return d;
        }
    }

    internal static class AssetStoreLocal
    {
        public const string PackagesFolderName = "Asset Store-5.x";
        public const string CacheEnvVar = "ASSETSTORE_CACHE_PATH";
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // ─── cache location ───────────────────────────────────────────

        /// <summary>Platform default ROOT (without "Asset Store-5.x").</summary>
        internal static string PlatformDefaultRoot(string platform, Func<string, string> env, string home)
        {
            switch (platform)
            {
                case "windows":
                    {
                        var appData = env("APPDATA");
                        if (string.IsNullOrEmpty(appData) && !string.IsNullOrEmpty(home)) appData = Path.Combine(home, "AppData", "Roaming");
                        return string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "Unity");
                    }
                case "osx":
                    return string.IsNullOrEmpty(home) ? null : Path.Combine(home, "Library", "Unity");
                default:
                    {
                        var xdg = env("XDG_DATA_HOME");
                        if (!string.IsNullOrEmpty(xdg)) return Path.Combine(xdg, "unity3d");
                        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".local", "share", "unity3d");
                    }
            }
        }

        /// <summary>Pure: pick the cache root from the editor setting, the environment and the platform default.</summary>
        internal static AssetStoreCacheLocation ResolveLocation(string editorRoot, string editorSource, string envRoot, string defaultRoot, Func<string, bool> directoryExists)
        {
            var loc = new AssetStoreCacheLocation { DefaultRootPath = Normalize(defaultRoot) };
            if (!string.IsNullOrWhiteSpace(editorRoot))
            {
                loc.RootPath = Normalize(editorRoot);
                loc.Source = "editorConfig";
                loc.EditorConfigSource = editorSource;
            }
            else if (!string.IsNullOrWhiteSpace(envRoot))
            {
                loc.RootPath = Normalize(envRoot);
                loc.Source = "environment";
            }
            else
            {
                loc.RootPath = loc.DefaultRootPath;
                loc.Source = "platformDefault";
            }
            if (loc.RootPath != null)
            {
                // Tolerate a value that already names the packages folder itself.
                loc.PackagesPath = string.Equals(Path.GetFileName(loc.RootPath.TrimEnd('/')), PackagesFolderName, StringComparison.OrdinalIgnoreCase)
                    ? loc.RootPath
                    : loc.RootPath.TrimEnd('/') + "/" + PackagesFolderName;
                loc.Exists = directoryExists(loc.PackagesPath);
            }
            return loc;
        }

        private static string Normalize(string p) => string.IsNullOrWhiteSpace(p) ? null : p.Trim().Replace('\\', '/');

        /// <summary>Live: the editor's configured cache location (reflection on UnityEditorInternal.AssetStoreCachePathManager, with fallbacks).</summary>
        public static AssetStoreCacheLocation CurrentLocation()
        {
            string editorRoot = null, editorSource = null;
            TryReadEditorCacheConfig(out editorRoot, out editorSource, out _);
            var platform = UnityEngine.Application.platform == UnityEngine.RuntimePlatform.WindowsEditor ? "windows"
                : UnityEngine.Application.platform == UnityEngine.RuntimePlatform.OSXEditor ? "osx" : "linux";
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var def = PlatformDefaultRoot(platform, Environment.GetEnvironmentVariable, home);
            return ResolveLocation(editorRoot, editorSource, Environment.GetEnvironmentVariable(CacheEnvVar), def, Directory.Exists);
        }

        /// <summary>AssetStoreCachePathManager.GetConfig() → (path, source). False with a reason when the internal API is missing.</summary>
        internal static bool TryReadEditorCacheConfig(out string root, out string source, out string error)
        {
            root = null;
            source = null;
            error = null;
            try
            {
                var mgr = typeof(UnityEditor.EditorWindow).Assembly.GetType("UnityEditorInternal.AssetStoreCachePathManager");
                if (mgr == null) { error = "UnityEditorInternal.AssetStoreCachePathManager not found"; return false; }
                var getConfig = mgr.GetMethod("GetConfig", AnyStatic, null, Type.EmptyTypes, null);
                if (getConfig == null) { error = "AssetStoreCachePathManager.GetConfig() not found"; return false; }
                var cfg = getConfig.Invoke(null, null);
                if (cfg == null) { error = "GetConfig() returned null"; return false; }
                root = cfg.GetType().GetProperty("path", AnyInstance)?.GetValue(cfg) as string;
                source = cfg.GetType().GetProperty("source", AnyInstance)?.GetValue(cfg)?.ToString();
                if (string.IsNullOrEmpty(root)) { error = "GetConfig().path is empty"; return false; }
                return true;
            }
            catch (Exception ex)
            {
                error = (ex.InnerException ?? ex).Message;
                return false;
            }
        }

        // ─── cache listing ────────────────────────────────────────────

        /// <summary>Every *.unitypackage under the packages folder (publisher/category…/name layout), header metadata included.</summary>
        public static List<CachedAssetStorePackage> Scan(string packagesPath, int maxDepth = 6)
        {
            var result = new List<CachedAssetStorePackage>();
            if (string.IsNullOrEmpty(packagesPath) || !Directory.Exists(packagesPath)) return result;
            var root = Path.GetFullPath(packagesPath);
            var stack = new Stack<(string dir, int depth)>();
            stack.Push((root, 0));
            while (stack.Count > 0)
            {
                var (dir, depth) = stack.Pop();
                string[] files, dirs;
                try
                {
                    files = Directory.GetFiles(dir, "*.unitypackage", SearchOption.TopDirectoryOnly);
                    dirs = depth < maxDepth ? Directory.GetDirectories(dir) : new string[0];
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                {
                    continue;
                }
                foreach (var f in files)
                {
                    // Directory.GetFiles("*.unitypackage") also matches "*.unitypackage*" on Windows (8.3 quirk).
                    if (!f.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase)) continue;
                    var pkg = Describe(root, f);
                    if (pkg != null) result.Add(pkg);
                }
                foreach (var d in dirs) stack.Push((d, depth + 1));
            }
            result.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
            return result;
        }

        internal static CachedAssetStorePackage Describe(string root, string file)
        {
            FileInfo fi;
            try { fi = new FileInfo(file); if (!fi.Exists) return null; }
            catch { return null; }
            var rel = file.Substring(Math.Min(file.Length, root.Length)).TrimStart('\\', '/').Replace('\\', '/');
            var pkg = new CachedAssetStorePackage
            {
                FullPath = Path.GetFullPath(file).Replace('\\', '/'),
                RelativePath = rel,
                Size = fi.Length,
                ModifiedUtc = fi.LastWriteTimeUtc
            };
            SplitRelativePath(rel, out pkg.Publisher, out pkg.Category, out pkg.Name);
            try { pkg.Header = UnityPackageArchive.ReadHeaderInfo(file); }
            catch { pkg.Header = null; }
            if (pkg.Header != null)
            {
                if (!string.IsNullOrEmpty(pkg.Header.Title)) pkg.Name = pkg.Header.Title;
                if (!string.IsNullOrEmpty(pkg.Header.PublisherName)) pkg.Publisher = pkg.Header.PublisherName;
                if (!string.IsNullOrEmpty(pkg.Header.Category)) pkg.Category = pkg.Header.Category;
            }
            return pkg;
        }

        /// <summary>Pure: "Publisher/Cat/Sub/Name.unitypackage" → publisher, "Cat/Sub", "Name".</summary>
        internal static void SplitRelativePath(string rel, out string publisher, out string category, out string name)
        {
            var parts = (rel ?? "").Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            name = parts.Length > 0 ? Path.GetFileNameWithoutExtension(parts[parts.Length - 1]) : "";
            publisher = parts.Length > 1 ? parts[0] : "";
            category = parts.Length > 2 ? string.Join("/", parts, 1, parts.Length - 2) : "";
        }

        /// <summary>Case-insensitive substring match over name, publisher and category (all terms must match).</summary>
        internal static bool Matches(CachedAssetStorePackage p, string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            var hay = (p.Name + " " + p.Publisher + " " + p.Category + " " + p.RelativePath).ToLowerInvariant();
            foreach (var term in query.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (hay.IndexOf(term, StringComparison.Ordinal) < 0) return false;
            return true;
        }

        // ─── conflict preview ─────────────────────────────────────────

        /// <summary>
        /// Pure: classify every entry against the project. <paramref name="guidToPath"/> returns the
        /// project path currently holding a GUID ("" when unknown); <paramref name="pathToGuid"/> the
        /// GUID of the asset at a path ("" when none). <paramref name="authoringRoot"/> is the
        /// project-relative write root ("Assets" = whole project).
        /// </summary>
        internal static List<EntryAssessment> Assess(IEnumerable<UnityPackageEntry> entries, Func<string, string> guidToPath, Func<string, string> pathToGuid, string authoringRoot)
        {
            var list = new List<EntryAssessment>();
            var root = string.IsNullOrEmpty(authoringRoot) ? "Assets" : authoringRoot.TrimEnd('/');
            foreach (var e in entries)
            {
                var a = new EntryAssessment { Entry = e };
                var existingForGuid = guidToPath(e.Guid) ?? "";
                var existingAtPath = pathToGuid(e.Path) ?? "";
                var samePath = existingForGuid.Length > 0 && string.Equals(existingForGuid.TrimEnd('/'), e.Path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
                if (e.IsFolder)
                {
                    a.Kind = existingForGuid.Length > 0 || existingAtPath.Length > 0 ? ImportConflict.FolderExists : ImportConflict.New;
                    if (existingForGuid.Length > 0 && !samePath) { a.Kind = ImportConflict.Moved; a.ExistingPath = existingForGuid; }
                }
                else if (samePath) a.Kind = ImportConflict.Update;
                else if (existingForGuid.Length > 0) { a.Kind = ImportConflict.Moved; a.ExistingPath = existingForGuid; }
                else if (existingAtPath.Length > 0 && !string.Equals(existingAtPath, e.Guid, StringComparison.OrdinalIgnoreCase)) { a.Kind = ImportConflict.PathTaken; a.ExistingGuid = existingAtPath; }
                else a.Kind = ImportConflict.New;

                a.OutsideAssets = !(e.Path.StartsWith("Assets/", StringComparison.Ordinal) || e.Path == "Assets");
                a.OutsideAuthoringRoot = !IsUnderRoot(e.Path, root) && !(e.IsFolder && IsUnderRoot(root, e.Path));
                list.Add(a);
            }
            return list;
        }

        /// <summary>path == root or below it (Unity asset paths compare case-insensitively).</summary>
        internal static bool IsUnderRoot(string path, string root)
        {
            var p = (path ?? "").TrimEnd('/');
            var r = (root ?? "").TrimEnd('/');
            if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase)) return true;
            return p.Length > r.Length && p[r.Length] == '/' && p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Counts per status, plus the top-level destination folders and script/settings flags.</summary>
        internal static Dictionary<string, object> Summarize(List<EntryAssessment> assessed)
        {
            var counts = new Dictionary<string, object>();
            foreach (var g in assessed.GroupBy(a => a.Kind)) counts[g.Key] = (long)g.Count();
            var files = assessed.Where(a => !a.Entry.IsFolder).ToList();
            var d = new Dictionary<string, object>
            {
                { "assets", (long)files.Count },
                { "folders", (long)(assessed.Count - files.Count) },
                { "bytes", files.Sum(a => a.Entry.Size) },
                { "byStatus", counts },
                { "blockingConflicts", (long)assessed.Count(a => ImportConflict.IsBlocking(a.Kind) && !a.Entry.IsFolder) },
                { "roots", TopFolders(assessed.Select(a => a.Entry.Path)) }
            };
            d["bytesText"] = FormatBytes((long)d["bytes"]);
            var scripts = files.Count(a => IsCodeAsset(a.Entry.Path));
            if (scripts > 0) d["scripts"] = (long)scripts;
            var outside = assessed.Count(a => a.OutsideAssets);
            if (outside > 0) d["outsideAssets"] = (long)outside;
            var outsideRoot = assessed.Count(a => a.OutsideAuthoringRoot);
            if (outsideRoot > 0) d["outsideAuthoringRoot"] = (long)outsideRoot;
            return d;
        }

        /// <summary>Scripts, assemblies and asmdefs: importing them triggers a compile + domain reload.</summary>
        internal static bool IsCodeAsset(string path)
        {
            var ext = Path.GetExtension(path ?? "").ToLowerInvariant();
            return ext == ".cs" || ext == ".dll" || ext == ".asmdef" || ext == ".asmref" || ext == ".rsp";
        }

        /// <summary>First two path segments of every entry ("Assets/Pack", "ProjectSettings/…"), distinct, sorted.</summary>
        internal static List<object> TopFolders(IEnumerable<string> paths)
        {
            var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in paths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                var parts = p.Split('/');
                set.Add(parts.Length >= 2 ? parts[0] + "/" + parts[1] : parts[0]);
            }
            return set.Cast<object>().ToList();
        }

        public static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            var u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0 ? bytes + " B" : v.ToString(v >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture) + " " + units[u];
        }
    }
}

#endif
