// AssetStoreTools — manage_asset_store: the Asset Store packages a user owns.
//
// Local (always works, no sign-in): list the .unitypackage files the editor has
// downloaded to its Asset Store cache, inspect one without importing it (asset
// paths, sizes, and how each entry would land in the open project), and import
// it — whole, a subset (onlyPaths), or without the entries that collide with
// existing assets (conflictPolicy:"skip").
//
// Account (reuses the editor's signed-in session, see AssetStoreAccount):
// search the "My Assets" library, product details with sizes/ownership, and
// download a product into the cache with pollable status. Credentials are
// never accepted or returned; signing in happens in the editor.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class AssetStoreTools
    {
        /// <summary>The account seam; tests swap in a fake.</summary>
        internal static IAssetStoreAccount Account = ReflectedAssetStoreAccount.Instance;
        /// <summary>The public catalog search (a seam: tests answer without the network).</summary>
        internal static Func<Dictionary<string, object>, System.Threading.CancellationToken, Task<StoreSearchPage>> CatalogSearch = AssetStoreCatalog.SearchAsync;
        /// <summary>The cache location provider; tests point it at a temp folder.</summary>
        internal static Func<AssetStoreCacheLocation> CacheLocation = AssetStoreLocal.CurrentLocation;

        private const string IncompleteNote = "the archive ends without the tar end marker (interrupted download or copy); importing it would bring in only part of the package.";
        // Signing in is the user's step: the agent asks, waits for their OK, checks status, retries.
        private const string SignInHint = "Ask the user to sign in to their Unity account (askUser has a message to pass on) and wait until they say they have; an agent cannot sign in for them and must never ask for or type their password. Then call manage_asset_store {action:'status'} and retry once isUserLoggedIn is true.";
        private const string AskUserToSignIn = "Please sign in to your Unity account in the Unity editor — the account button at the top of the editor toolbar, or Window > Package Manager > My Assets > Sign in (signing in to Unity Hub also signs the editor in). Tell me when you're signed in and I'll continue.";

        // An editor started without Unity Hub has no account at all (no account button):
        // signing in then means reopening the project through Hub.
        private const string AskUserToStartHub = "This Unity editor was started without Unity Hub, so it has no account to sign in with (there is no account button). Please make sure Unity Hub is running and signed in, and tell me when it is — I'll then reopen the project through Hub so the editor gets your account.";
        private const string ReopenThroughHubHint = "This editor was started without Unity Hub, so the user cannot sign in from it. Ask the user to have Unity Hub running and signed in (askUser), save and close this editor, then open the project again with unity_open_project (it starts the editor through Hub's sign-in) or from Hub. Never ask for or type their password.";

        /// <summary>Hub passes -useHub to the editors it starts; without it the editor never gets an account.</summary>
        internal static bool LaunchedThroughHub(string[] commandLine) =>
            commandLine != null && commandLine.Any(a => string.Equals(a, "-useHub", StringComparison.OrdinalIgnoreCase));

        // Settable for tests: the answer must not depend on how the test editor was started.
        internal static bool s_LaunchedThroughHub = LaunchedThroughHub(Environment.GetCommandLineArgs());

        private static void AddSignInRequest(Dictionary<string, object> d, bool launchedThroughHub)
        {
            d["launchedThroughHub"] = launchedThroughHub;
            d["userAction"] = launchedThroughHub ? "sign_in" : "start_unity_hub";
            d["askUser"] = launchedThroughHub ? AskUserToSignIn : AskUserToStartHub;
        }

        [MCPTool("manage_asset_store", Description = "Search and inspect Asset Store packages. Ask the user before download, import overwrite, or unsigned import on Unity 6.6+. Dry runs preview changes.", Details = "Asset Store packages: search the whole store and work with the ones you own. Actions: search_store (no sign-in; paid assets are never bought, free ones you do not own need the user's 'Add to My Assets' click first). Offline: list_cached, inspect (contents + conflict preview, no import), import (non-interactive, with outcome counts; dryRun previews). Account (the editor's signed-in session; never takes credentials): search_owned, details, download, download_status, download_cancel. status: sign-in and cache. confirm:true is required for download, for import with conflictPolicy:'overwrite' and for an unsigned package on Unity 6.6+ (ask the user first); a colliding import is refused until conflictPolicy is given. " + "search_store: every product with price, free flag, rating, minimum Unity version, and whether you own or already downloaded it. Offline (no sign-in): list_cached (packages already downloaded to the editor's Asset Store cache, honoring the cache-location preference / ASSETSTORE_CACHE_PATH), inspect (asset paths, sizes and a conflict preview against the open project, without importing), import (non-interactive AssetDatabase.ImportPackage with outcome: imported/skipped/overwritten counts, assets that landed elsewhere, errors; dryRun previews; collisions with existing assets refuse until conflictPolicy is given — 'skip' imports only new entries, 'overwrite' needs confirm:true; onlyPaths imports a subset; on Unity 6.6+ an unsigned package needs confirm:true — the user's OK, which the tool then gives to Unity's signature prompt for that package). Account (reuses the editor's signed-in session; never takes credentials): search_owned (My Assets library), details (version, per-Unity-version download size, ownership, cache state), download (into the cache; confirm:true; dryRun shows size), download_status, download_cancel. status reports sign-in, cache location and which internals this editor exposes.", Destructive = true, Tags = new[] { "packages/asset-store" },
            ResumableActions = new[] { "status", "list_cached", "inspect", "import", "search_owned", "search_store", "details", "download_status" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "status", "list_cached", "inspect", "import", "search_owned", "search_store", "details", "download", "download_status", "download_cancel" }, Description = "status | list_cached | inspect | import | search_owned | search_store | details | download | download_status | download_cancel")]
        [MCPParam("productId", Type = "number", Description = "Asset Store product id (from search_owned / list_cached). inspect/import: picks the cached package with this id; details/download*: the product.")]
        [MCPParam("packagePath", Description = "inspect/import: a .unitypackage — absolute (as list_cached shows it) or relative to the cache folder. Alternative to productId; any local .unitypackage works.")]
        [MCPParam("query", Description = "list_cached: case-insensitive filter over name, publisher and category. search_owned: search text for the My Assets library. search_store: search text for the whole Asset Store, e.g. 'fire particles'.")]
        [MCPParam("freeOnly", Type = "boolean", Description = "search_store: only free assets (default false).")]
        [MCPParam("maxPriceUsd", Type = "number", Description = "search_store: only assets at or below this price in USD.")]
        [MCPParam("category", Description = "search_store: store category, e.g. 'vfx', 'vfx/particles', '3d/characters', 'audio' (as in the store's URLs).")]
        [MCPParam("sort", EnumValues = new[] { "relevance", "rating", "price", "newest" }, Description = "search_store: result order (default relevance; price = cheapest first).")]
        [MCPParam("onlyPaths", Type = "array", ItemType = "string", Description = "inspect/import: only these package paths or folder prefixes (e.g. 'Assets/Pack/Prefabs'). Dependencies are NOT resolved: select whole folders.")]
        [MCPParam("conflictPolicy", EnumValues = new[] { "skip", "overwrite" }, Description = "import, when entries collide with existing assets: 'skip' imports only the new entries; 'overwrite' replaces the existing assets (requires confirm:true). Omitted: a colliding import is refused with the list.")]
        [MCPParam("conflictsOnly", Type = "boolean", Description = "inspect: list only the entries that collide with the project (default false).")]
        [MCPParam("limit", Type = "number", Description = "Max items to return: list_cached (default 50), inspect entries (default 100), search_owned / search_store (default 25, max 100).")]
        [MCPParam("offset", Type = "number", Description = "list_cached / search_owned / search_store paging offset (default 0).")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "import: how long to wait for the import to finish (default 600). search_owned / details: how long to wait for the Asset Store (default 30).")]
        [MCPParam("confirm", Type = "boolean", Description = "Required (true) for download, for import with conflictPolicy:'overwrite', and for importing an unsigned package on Unity 6.6+ (ask the user first: with confirm:true the tool accepts Unity's signature prompt for that package on their behalf).")]
        [MCPParam("dryRun", Type = "boolean", Description = "import / download: describe what would happen (conflicts, size) without changing anything.")]
        [MCPParam("detach", Type = "boolean", Description = "Run as a detached job: returns {jobId, state:'queued', terminal:false, next} immediately; wait for the result with unity_job {action:'wait', jobId}. For large imports.")]
        internal static object ManageAssetStore(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            switch (action)
            {
                case "status": return Status();
                case "list_cached": return ListCached(args);
                case "inspect": return InspectAsync(args);
                case "import": return ImportAsync(args);
                case "search_owned": return SearchOwnedAsync(args);
                case "search_store": return SearchStoreAsync(args);
                case "details": return DetailsAsync(args);
                case "download": return DownloadAsync(args);
                case "download_status": return DownloadStatus(args);
                case "download_cancel": return DownloadCancel(args);
                default: return ToolError.InvalidArgs($"Unknown action: {action}");
            }
        }

        // ─── status / cache listing ───────────────────────────────────

        private static object Status()
        {
            var loc = CacheLocation();
            var cached = loc.Exists ? AssetStoreLocal.Scan(loc.PackagesPath) : new List<CachedAssetStorePackage>();
            var result = new Dictionary<string, object>
            {
                { "unityVersion", Application.unityVersion },
                { "cache", WithCount(loc.ToDict(), cached) },
                { "account", AccountDict() }
            };
            var acct = Account;
            if (acct.CanDownload)
            {
                var downloads = acct.ListDownloads();
                if (downloads.Count > 0) result["downloads"] = downloads.Select(d => (object)DownloadDict(d)).ToList();
            }
            return result;
        }

        private static Dictionary<string, object> WithCount(Dictionary<string, object> d, List<CachedAssetStorePackage> cached)
        {
            d["packages"] = (long)cached.Count;
            d["bytes"] = cached.Sum(p => p.Size);
            d["bytesText"] = AssetStoreLocal.FormatBytes((long)d["bytes"]);
            return d;
        }

        private static Dictionary<string, object> AccountDict()
        {
            var acct = Account;
            var d = new Dictionary<string, object>();
            var reason = acct.UnavailableReason;
            d["available"] = reason == null;
            if (reason != null)
            {
                d["reason"] = reason;
                if (acct.MissingMembers.Count > 0) d["missing"] = acct.MissingMembers.Cast<object>().ToList();
                d["note"] = "Account actions (search_owned, details, download*) are NOT_SUPPORTED on this editor; list_cached / inspect / import still work.";
                return d;
            }
            d["isUserLoggedIn"] = acct.IsLoggedIn;
            d["isUserInfoReady"] = acct.IsUserInfoReady;
            d["canDownload"] = acct.CanDownload;
            if (!acct.IsLoggedIn)
            {
                d["note"] = s_LaunchedThroughHub ? SignInHint : ReopenThroughHubHint;
                AddSignInRequest(d, s_LaunchedThroughHub);
            }
            return d;
        }

        private static object ListCached(Dictionary<string, object> args)
        {
            var loc = CacheLocation();
            var query = ToolRegistry.GetString(args, "query", null);
            var limit = Math.Max(1, Math.Min(500, ToolRegistry.GetInt(args, "limit", 50)));
            var offset = Math.Max(0, ToolRegistry.GetInt(args, "offset", 0));
            var all = loc.Exists ? AssetStoreLocal.Scan(loc.PackagesPath) : new List<CachedAssetStorePackage>();
            var matches = all.Where(p => AssetStoreLocal.Matches(p, query)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var page = matches.Skip(offset).Take(limit).Select(p => (object)p.ToDict()).ToList();
            var result = new Dictionary<string, object>
            {
                { "cache", WithCount(loc.ToDict(), all) },
                { "total", (long)matches.Count },
                { "count", (long)page.Count },
                { "offset", (long)offset },
                { "packages", page }
            };
            if (offset + page.Count < matches.Count) result["nextOffset"] = (long)(offset + page.Count);
            if (!loc.Exists)
                result["note"] = "The Asset Store cache folder does not exist yet: nothing has been downloaded with this editor's cache settings. search_owned + download fetch packages into it.";
            else if (all.Count > 0)
                result["next"] = "inspect {productId} previews contents and conflicts; import {productId} imports.";
            return result;
        }

        // ─── package resolution ───────────────────────────────────────

        private sealed class ResolvedPackage
        {
            public string FullPath;
            public CachedAssetStorePackage Cached;
            public List<object> Alternatives;
        }

        private static bool TryResolvePackage(Dictionary<string, object> args, out ResolvedPackage resolved, out Dictionary<string, object> error)
        {
            resolved = null;
            error = null;
            var packagePath = ToolRegistry.GetString(args, "packagePath", null);
            var productId = ToolRegistry.GetLong(args, "productId", 0);
            if (string.IsNullOrWhiteSpace(packagePath) && productId <= 0)
            {
                error = ToolError.InvalidArgs("packagePath or productId is required.", null, "list_cached shows the cached packages with their productId and path.");
                return false;
            }
            var loc = CacheLocation();
            if (!string.IsNullOrWhiteSpace(packagePath))
            {
                var p = packagePath.Trim();
                string full = null;
                try
                {
                    if (Path.IsPathRooted(p)) full = Path.GetFullPath(p);
                    else
                    {
                        if (ProjectPathResolver.HasDotSegments(p)) { error = ToolError.InvalidArgs($"packagePath '{packagePath}' must not contain '.' or '..' segments."); return false; }
                        var candidates = new List<string>();
                        if (!string.IsNullOrEmpty(loc.PackagesPath)) candidates.Add(Path.Combine(loc.PackagesPath, p));
                        candidates.Add(Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? "", p));
                        full = candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                {
                    error = ToolError.InvalidArgs($"Invalid packagePath: {ex.Message}");
                    return false;
                }
                if (full == null || !File.Exists(full))
                {
                    error = ToolError.NotFound($"Package '{packagePath}'", null, "Pass the absolute path list_cached shows (or productId), or a path relative to the cache folder.");
                    return false;
                }
                if (!full.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase))
                {
                    error = ToolError.InvalidArgs($"'{packagePath}' is not a .unitypackage file.");
                    return false;
                }
                resolved = new ResolvedPackage { FullPath = full.Replace('\\', '/') };
                resolved.Cached = AssetStoreLocal.Describe(Path.GetDirectoryName(full), full);
                if (resolved.Cached != null && loc.Exists && full.Replace('\\', '/').StartsWith(loc.PackagesPath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
                    resolved.Cached = AssetStoreLocal.Describe(loc.PackagesPath, full);
                return true;
            }

            var cached = loc.Exists ? AssetStoreLocal.Scan(loc.PackagesPath) : new List<CachedAssetStorePackage>();
            var hits = cached.Where(c => c.ProductId == productId).OrderByDescending(c => c.ModifiedUtc).ToList();
            if (hits.Count == 0)
            {
                error = ToolError.Make(ToolErrorCodes.ObjectNotFound, $"Product {productId} is not in the Asset Store cache ({loc.PackagesPath}).",
                    "Download it first (manage_asset_store download {productId, confirm:true}, or Package Manager > My Assets), or pass packagePath.", false,
                    new Dictionary<string, object> { { "productId", productId }, { "cachedPackages", (long)cached.Count } });
                return false;
            }
            resolved = new ResolvedPackage { FullPath = hits[0].FullPath, Cached = hits[0] };
            if (hits.Count > 1) resolved.Alternatives = hits.Skip(1).Select(h => (object)h.ToDict()).ToList();
            return true;
        }

        private static Dictionary<string, object> PackageDict(ResolvedPackage r)
        {
            var d = r.Cached != null ? r.Cached.ToDict() : new Dictionary<string, object> { { "path", r.FullPath } };
            if (r.Alternatives != null) d["otherCachedVersions"] = r.Alternatives;
            return d;
        }

        // ─── inspect ──────────────────────────────────────────────────

        private sealed class Plan
        {
            public ResolvedPackage Package;
            public UnityPackageListing Listing;
            public List<EntryAssessment> Assessed;
            public HashSet<string> Selected;
            public List<string> UnmatchedPrefixes;
            public long ReadMs;
        }

        private static async Task<Plan> BuildPlanAsync(ResolvedPackage pkg, List<string> onlyPaths)
        {
            var ct = McpCancellation.Token;
            var path = pkg.FullPath;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var size = pkg.Cached?.Size ?? new FileInfo(path).Length;
            McpProgress.Report("manage_asset_store", "reading " + Path.GetFileName(path), 0, size);
            // Pure I/O on a worker: a multi-GB package keeps the editor responsive while it is listed.
            var listing = await Task.Run(() => UnityPackageArchive.Read(path, ct,
                (pos, total) => McpProgress.Report("manage_asset_store", "reading " + Path.GetFileName(path), pos, total)), ct);
            var root = ProjectPathResolver.AuthoringRoot;
            var assessed = AssetStoreLocal.Assess(listing.Entries, GuidToExistingPath, PathToExistingGuid, root);
            var selected = UnityPackageArchive.SelectGuids(listing.Entries, onlyPaths, out var unmatched);
            return new Plan { Package = pkg, Listing = listing, Assessed = assessed, Selected = selected, UnmatchedPrefixes = unmatched, ReadMs = sw.ElapsedMilliseconds };
        }

        private static string ProjectRoot => Path.GetDirectoryName(Path.GetFullPath(Application.dataPath));

        /// <summary>The project path holding a GUID — only when that asset still exists on disk (the database can remember deleted ones).</summary>
        private static string GuidToExistingPath(string guid)
        {
            var p = AssetDatabase.GUIDToAssetPath(guid);
            return !string.IsNullOrEmpty(p) && ExistsOnDisk(p) ? p : "";
        }

        private static string PathToExistingGuid(string path)
        {
            if (string.IsNullOrEmpty(path) || !ExistsOnDisk(path)) return "";
            return AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) ?? "";
        }

        private static bool ExistsOnDisk(string projectPath)
        {
            try
            {
                var full = Path.Combine(ProjectRoot, projectPath);
                return File.Exists(full) || Directory.Exists(full);
            }
            catch { return false; }
        }

        private static List<string> OnlyPaths(Dictionary<string, object> args)
        {
            if (!args.TryGetValue("onlyPaths", out var raw) || raw == null) return null;
            if (raw is string s) return new List<string> { s };
            if (raw is List<object> list) return list.Where(x => x != null).Select(x => x.ToString()).Where(x => x.Trim().Length > 0).ToList();
            return null;
        }

        private static async Task<object> InspectAsync(Dictionary<string, object> args)
        {
            if (!TryResolvePackage(args, out var pkg, out var err)) return err;
            var onlyPaths = OnlyPaths(args);
            Plan plan;
            try { plan = await BuildPlanAsync(pkg, onlyPaths); }
            catch (OperationCanceledException) { return new Dictionary<string, object> { { "canceled", true } }; }
            catch (Exception ex) when (ex is UnityPackageFormatException || ex is IOException || ex is InvalidDataException)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"Could not read '{pkg.FullPath}': {ex.Message}", "The file may be incomplete (download still running?) or not a .unitypackage.", false);
            }
            var limit = Math.Max(1, Math.Min(5000, ToolRegistry.GetInt(args, "limit", 100)));
            var conflictsOnly = ToolRegistry.GetBool(args, "conflictsOnly");
            var shown = plan.Assessed.Where(a => !conflictsOnly || ImportConflict.IsBlocking(a.Kind))
                .OrderBy(a => a.Entry.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var result = new Dictionary<string, object>
            {
                { "package", PackageDict(pkg) },
                { "summary", AssetStoreLocal.Summarize(plan.Assessed) },
                { "entries", shown.Take(limit).Select(a => (object)a.ToDict()).ToList() },
                { "entriesShown", (long)Math.Min(limit, shown.Count) },
                { "readMs", plan.ReadMs }
            };
            if (shown.Count > limit) result["truncated"] = true;
            AddListingFlags(result, plan);
            if (onlyPaths != null)
            {
                var sel = plan.Assessed.Where(a => plan.Selected.Contains(a.Entry.Guid)).ToList();
                var selection = AssetStoreLocal.Summarize(sel);
                selection["onlyPaths"] = onlyPaths.Cast<object>().ToList();
                if (plan.UnmatchedPrefixes.Count > 0) selection["unmatched"] = plan.UnmatchedPrefixes.Cast<object>().ToList();
                result["selection"] = selection;
            }
            result["importReadiness"] = Readiness(plan, onlyPaths);
            return result;
        }

        private static void AddListingFlags(Dictionary<string, object> result, Plan plan, bool partial = false)
        {
            if (plan.Listing.Header == null) result["assetStoreMetadata"] = false;
            if (!plan.Listing.Complete) result["incomplete"] = IncompleteNote;
            result["signed"] = plan.Listing.HasAttestation;
            var trust = TrustPromptDict(plan.Listing.HasAttestation && !partial, partial && plan.Listing.HasAttestation);
            if (trust != null) result["trustPrompt"] = trust;
            if (plan.Listing.HasPackageManagerManifest)
                result["packageManagerDependencies"] = "The package declares Package Manager dependencies; Unity may add them to Packages/manifest.json on import.";
            var extra = plan.Listing.ExtraEntries.Where(e => !e.StartsWith("packagemanagermanifest", StringComparison.OrdinalIgnoreCase) && e != ".icon.png").ToList();
            if (extra.Count > 0) result["extraEntries"] = extra.Take(20).Cast<object>().ToList();
        }

        // ─── Unity 6.6+ package trust prompt ──────────────────────────
        //
        // Unity 6.6 checks package signatures on every import: an unsigned package (every
        // Asset Store download that predates signing, every locally exported package) opens
        // the Unity-drawn "Missing signature" window (ActiveTrustWindow) even for a
        // non-interactive import. That window is modal: it blocks the main thread, so no
        // tool call can answer it. The consent is still the user's: the agent asks, and
        // confirm:true carries their OK; the tool then imports interactively, where Unity
        // shows the trust information in its regular (non-modal) Import window, and presses
        // Import there for that one package (PressImportAsync). Signature validation itself
        // is never switched off.

        /// <summary>Pure: "expected" (unsigned, the window will open), "possible" (signed; opens unless fully trusted) or "none".</summary>
        internal static string TrustPromptFor(bool trustWindowExists, bool batchMode, bool validationDisabled, bool signed)
        {
            if (!trustWindowExists || batchMode || validationDisabled) return "none";
            return signed ? "possible" : "expected";
        }

        private static string CurrentTrustPrompt(bool signed)
        {
            var asm = typeof(EditorWindow).Assembly;
            var window = asm.GetType("UnityEditor.PackageManager.UI.Internal.ActiveTrustWindow");
            var exists = window?.GetMethod("ShouldProceedAfterTrustCheck", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) != null;
            var disabled = false;
            try
            {
                // Read-only: whether the user turned the check off themselves.
                var p = typeof(Unsupported).GetProperty("IsPackageTrustValidationDisabled", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                disabled = p != null && p.GetValue(null) is bool b && b;
            }
            catch { }
            return TrustPromptFor(exists, Application.isBatchMode, disabled, signed);
        }

        private static Dictionary<string, object> TrustPromptDict(bool signed, bool signatureDroppedBySubset)
        {
            var prompt = CurrentTrustPrompt(signed);
            if (prompt == "none") return null;
            var d = new Dictionary<string, object> { { "prompt", prompt } };
            d["note"] = prompt == "expected"
                ? $"Unity {Application.unityVersion} asks before importing this unsigned package. import needs confirm:true — ask the user first; the tool then accepts that prompt for this package on their behalf."
                : "The package is signed; Unity opens its trust window only when the signature is not fully trusted.";
            if (signatureDroppedBySubset) d["subset"] = "A partial import is a filtered copy whose signature no longer applies, so Unity treats it as unsigned.";
            return d;
        }

        /// <summary>What an import of this plan would need (confirm, a conflict policy, a different authoring root).</summary>
        private static Dictionary<string, object> Readiness(Plan plan, List<string> onlyPaths)
        {
            var sel = plan.Assessed.Where(a => plan.Selected.Contains(a.Entry.Guid)).ToList();
            var blocking = sel.Count(a => ImportConflict.IsBlocking(a.Kind) && !a.Entry.IsFolder);
            var outsideRoot = sel.Count(a => a.OutsideAuthoringRoot);
            var d = new Dictionary<string, object> { { "blockingConflicts", (long)blocking } };
            var blockers = new List<object>();
            if (!plan.Listing.Complete) blockers.Add(IncompleteNote);
            if (outsideRoot > 0)
                blockers.Add($"{outsideRoot} entries lie outside the authoring root '{ProjectPathResolver.AuthoringRoot}' — narrow with onlyPaths or widen it (manage_editor set_authoring_root).");
            if (blocking > 0)
                blockers.Add($"{blocking} entries collide with existing assets — pass conflictPolicy:'skip' (import the rest) or conflictPolicy:'overwrite' with confirm:true.");
            if (onlyPaths != null && sel.Count == 0) blockers.Add("onlyPaths matched nothing.");
            d["ready"] = blockers.Count == 0;
            if (blockers.Count > 0) d["blockers"] = blockers;
            var scripts = sel.Count(a => !a.Entry.IsFolder && AssetStoreLocal.IsCodeAsset(a.Entry.Path));
            if (scripts > 0) d["note"] = $"{scripts} scripts/assemblies: importing triggers a compile and domain reload.";
            return d;
        }

        // ─── import ───────────────────────────────────────────────────

        private static async Task<object> ImportAsync(Dictionary<string, object> args)
        {
            // The re-send of an import whose scripts compiled and reloaded the domain before it
            // answered: Unity already imported it, so report what is in the project now. Checked
            // before the busy guards: that compile may still be running, and nothing is imported.
            var resumedNote = ExecutionLedger.Resumed != null ? ExecutionLedger.ParseNote(ExecutionLedger.Resumed.Note) : null;
            var resumedImport = resumedNote != null && resumedNote.ContainsKey("import");
            if (!resumedImport && EditorApplication.isPlayingOrWillChangePlaymode)
                return ToolError.NotSupported("Packages cannot be imported in play mode.", "Exit play mode (manage_editor stop) first.");
            if (!resumedImport && EditorApplication.isCompiling)
                return ToolError.Make(ToolErrorCodes.EditorBusy, "The editor is compiling scripts.", "Retry once compilation finished (manage_editor get_state).", true);
            if (!TryResolvePackage(args, out var pkg, out var err)) return err;
            var onlyPaths = OnlyPaths(args);
            var policy = ToolRegistry.GetString(args, "conflictPolicy", null);
            if (policy != null && policy != "skip" && policy != "overwrite")
                return ToolError.InvalidArgs($"conflictPolicy must be 'skip' or 'overwrite', got '{policy}'.");

            Plan plan;
            try { plan = await BuildPlanAsync(pkg, onlyPaths); }
            catch (OperationCanceledException) { return new Dictionary<string, object> { { "canceled", true } }; }
            catch (Exception ex) when (ex is UnityPackageFormatException || ex is IOException || ex is InvalidDataException)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"Could not read '{pkg.FullPath}': {ex.Message}", "The file may be incomplete (download still running?) or not a .unitypackage.", false);
            }

            if (!plan.Listing.Complete)
                return ToolError.Make(ToolErrorCodes.ToolError, $"'{Path.GetFileName(pkg.FullPath)}' is incomplete: {IncompleteNote}",
                    "Wait for a running download to finish (manage_asset_store {action:\"download_status\", productId}), or download the package again.", true);

            if (resumedImport) return ResumedImportOutcome(pkg, plan, resumedNote);

            var decision = DecideImport(plan.Assessed, plan.Selected, policy);
            if (onlyPaths != null && plan.Selected.Count == 0)
                return ToolError.InvalidArgs("onlyPaths matched no entry of the package.", null, "inspect lists the package paths.");

            var outsideRoot = decision.Import.Where(a => a.OutsideAuthoringRoot).ToList();
            if (outsideRoot.Count > 0)
                return ToolError.Make(ToolErrorCodes.PathOutsideRoot,
                    $"{outsideRoot.Count} entries would be written outside the authoring root '{ProjectPathResolver.AuthoringRoot}' (e.g. {outsideRoot[0].Entry.Path}).",
                    "Import a subset with onlyPaths (e.g. ['Assets/<Pack>']), or widen the root with manage_editor set_authoring_root {root:'Assets'}. Entries outside Assets/ (ProjectSettings, Packages) are never imported implicitly.",
                    false, new Dictionary<string, object> { { "outside", outsideRoot.Take(20).Select(a => (object)a.Entry.Path).ToList() } });

            var summary = AssetStoreLocal.Summarize(plan.Assessed.Where(a => plan.Selected.Contains(a.Entry.Guid)).ToList());
            var conflictList = decision.Conflicts.Take(50).Select(a => (object)a.ToDict()).ToList();
            var description = $"import {decision.Import.Count(a => !a.Entry.IsFolder)} assets from '{pkg.Cached?.Name ?? Path.GetFileNameWithoutExtension(pkg.FullPath)}' into the project"
                + (decision.Skipped.Count > 0 ? $", skipping {decision.Skipped.Count} colliding entries" : "")
                + (decision.Overwritten.Count > 0 ? $", replacing {decision.Overwritten.Count} existing assets" : "")
                + " (AssetDatabase writes; not undoable via Ctrl+Z)";

            if (decision.Conflicts.Count > 0 && policy == null && !MutationGate.IsDryRun(args))
                return ToolError.Make(ToolErrorCodes.ConfirmRequired,
                    $"{decision.Conflicts.Count} package entries collide with existing project assets.",
                    "Pass conflictPolicy:'skip' to import only the non-colliding entries, or conflictPolicy:'overwrite' with confirm:true to let Unity replace them. inspect {conflictsOnly:true} lists them all.",
                    false, new Dictionary<string, object> { { "conflicts", conflictList }, { "summary", summary } });

            if (decision.Import.Count == 0 && !MutationGate.IsDryRun(args))
                return new Dictionary<string, object>
                {
                    { "imported", false },
                    { "package", PackageDict(pkg) },
                    { "skippedConflicts", (long)decision.Skipped.Count },
                    { "note", "Nothing to import: every selected entry already exists in the project." }
                };

            // A filtered copy carries no valid signature, so only a whole signed package counts as signed.
            var trustPrompt = CurrentTrustPrompt(plan.Listing.HasAttestation && !decision.Partial);
            if (trustPrompt == "expected")
                description += $"; the package is unsigned, and Unity {Application.unityVersion}'s signature prompt for it is accepted on the user's behalf";
            var gate = MutationGate.Check(args, "import", description, requiresConfirm: decision.Overwritten.Count > 0 || trustPrompt == "expected", preview: () => new Dictionary<string, object>
            {
                { "package", PackageDict(pkg) },
                { "summary", summary },
                { "willImport", (long)decision.Import.Count(a => !a.Entry.IsFolder) },
                { "willSkip", (long)decision.Skipped.Count },
                { "willOverwrite", (long)decision.Overwritten.Count },
                { "conflicts", conflictList },
                { "partial", decision.Partial }
            });
            if (gate != null)
            {
                if (MutationGate.IsDryRun(args))
                {
                    AddListingFlags(gate, plan, decision.Partial);
                    if (decision.Conflicts.Count > 0 && policy == null)
                        gate["note"] = "Nothing was changed. The real import needs conflictPolicy ('skip' or 'overwrite' + confirm:true) because entries collide.";
                    else if (trustPrompt == "expected")
                        gate["note"] = "Nothing was changed. The package is unsigned: ask the user whether to import it anyway; with their OK, re-run with confirm:true and the tool accepts Unity's signature prompt for this package.";
                }
                else if (trustPrompt == "expected" && decision.Overwritten.Count == 0)
                {
                    gate["error"] = "This package is unsigned; importing it needs the user's OK.";
                    gate["suggestion"] = $"Ask the user whether to import this unsigned package. With their OK, re-run with confirm:true: the tool accepts Unity {Application.unityVersion}'s signature prompt for this package on their behalf (signature validation itself stays on).";
                    gate["trustPrompt"] = "expected";
                }
                return gate;
            }

            string importPath = pkg.FullPath;
            string tempPath = null;
            if (decision.Partial)
            {
                tempPath = SubsetPath(pkg.FullPath);
                var keep = decision.Import.Select(a => a.Entry.Guid).ToList();
                try { await Task.Run(() => UnityPackageArchive.WriteFiltered(pkg.FullPath, tempPath, keep, McpCancellation.Token)); }
                catch (OperationCanceledException) { TryDelete(tempPath); return new Dictionary<string, object> { { "canceled", true }, { "imported", false } }; }
                importPath = tempPath;
            }

            var timeout = Math.Max(5, ToolRegistry.GetInt(args, "timeoutSeconds", 600));
            // Before RunImportAsync writes the 'import=started' note (which is what makes a re-send
            // resume): after the import's own domain reload the project no longer shows which
            // entries were skipped or replaced, so the resumed answer rebuilds them from this plan.
            ExecutionLedger.Attach(ImportPlanRecord.From(decision, policy).Encode());
            ImportRun run;
            // confirm:true on an unsigned package is the user's OK: the tool answers Unity's
            // signature prompt for this package (and only this one) instead of making them click.
            try { run = await RunImportAsync(importPath, timeout, acceptUnsigned: trustPrompt == "expected"); }
            finally { if (tempPath != null) TryDelete(tempPath); }

            var result = BuildOutcome(pkg, decision, run);
            result["summary"] = summary;
            if (run.AcceptedUnsigned) result["trust"] = AcceptedTrust();
            return result;
        }

        private static Dictionary<string, object> ResumedImportOutcome(ResolvedPackage pkg, Plan plan, Dictionary<string, string> note)
        {
            // The plan is left in the ledger (pruned with the call's record): a second reload
            // before this answer is delivered must still find it.
            var stored = ImportPlanRecord.TryParse(ExecutionLedger.Attachment());
            var decision = RebuildResumedDecision(plan.Assessed, plan.Selected, stored);
            var run = new ImportRun { Outcome = "completed", AcceptedUnsigned = note.ContainsKey("acceptedUnsigned") };
            var result = BuildOutcome(pkg, decision, run);
            result["resumedAfterDomainReload"] = true;
            const string Resumed = "Unity imported the package, then its scripts compiled and reloaded the editor before this call could answer. It was not imported again. ";
            const string SelfRemoving = " A package script that removes itself after running (an upgrade check) shows as missing.";
            if (stored != null)
            {
                result["countsSource"] = "preflight-plan";
                result["note"] = Resumed + "skippedConflicts and overwritten are the plan decided before the import; importedAssets counts the planned imports now present in the project." + SelfRemoving;
            }
            else
            {
                // No plan (an import started by an older plugin): presence is all that is known, so
                // the decision counts are reported as unavailable instead of as zero.
                result["countsSource"] = "presence-only";
                result["selectedAssets"] = result["expectedAssets"];
                result["presentAssets"] = result["importedAssets"];
                result.Remove("expectedAssets");
                result.Remove("importedAssets");
                result["skippedConflicts"] = null;
                result["overwritten"] = null;
                result["countsUnavailable"] = new List<object> { "importedAssets", "skippedConflicts", "overwritten" };
                result["note"] = Resumed + "The import plan was not recorded, so which entries were newly imported, skipped or replaced is unknown: presentAssets counts the selected entries that exist in the project now (pre-existing ones included)." + SelfRemoving;
            }
            if (run.AcceptedUnsigned) result["trust"] = AcceptedTrust();
            result.Remove("elapsedMs");
            return result;
        }

        /// <summary>
        /// Pure: the decision of a resumed import. With the stored <paramref name="plan"/>, the
        /// planned import / skip / overwrite sets matched by GUID against the freshly assessed
        /// entries (overwritten entries keep their pre-import collision, which the import erased);
        /// without one, every selected entry counts as imported (presence only).
        /// </summary>
        internal static ImportDecision RebuildResumedDecision(List<EntryAssessment> assessed, HashSet<string> selected, ImportPlanRecord plan)
        {
            var d = new ImportDecision();
            if (plan == null)
            {
                d.Import.AddRange(assessed.Where(a => selected.Contains(a.Entry.Guid)));
                d.Partial = d.Import.Count != assessed.Count;
                return d;
            }
            foreach (var a in assessed)
            {
                var guid = a.Entry.Guid;
                if (plan.Import.Contains(guid)) d.Import.Add(a);
                if (plan.Skip.Contains(guid)) d.Skipped.Add(a);
                if (plan.Overwrite.TryGetValue(guid, out var before))
                    d.Overwritten.Add(new EntryAssessment
                    {
                        Entry = a.Entry, Kind = before.Kind, ExistingGuid = before.ExistingGuid, ExistingPath = before.ExistingPath,
                        OutsideAssets = a.OutsideAssets, OutsideAuthoringRoot = a.OutsideAuthoringRoot
                    });
            }
            d.Partial = plan.Partial;
            return d;
        }

        /// <summary>An import's preflight decision (GUID sets), kept in the ExecutionLedger across the import's domain reload.</summary>
        internal sealed class ImportPlanRecord
        {
            internal sealed class Prior { public string Kind = ""; public string ExistingGuid = ""; public string ExistingPath = ""; }

            public string Policy = "";
            public bool Partial;
            public readonly HashSet<string> Import = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, Prior> Overwrite = new Dictionary<string, Prior>(StringComparer.OrdinalIgnoreCase);

            public static ImportPlanRecord From(ImportDecision decision, string policy)
            {
                var r = new ImportPlanRecord { Policy = policy ?? "", Partial = decision.Partial };
                foreach (var a in decision.Import) r.Import.Add(a.Entry.Guid);
                foreach (var a in decision.Skipped) r.Skip.Add(a.Entry.Guid);
                foreach (var a in decision.Overwritten)
                    r.Overwrite[a.Entry.Guid] = new Prior { Kind = a.Kind ?? "", ExistingGuid = a.ExistingGuid ?? "", ExistingPath = a.ExistingPath ?? "" };
                return r;
            }

            public string Encode() => MiniJSON.Serialize(new Dictionary<string, object>
            {
                { "v", 1L },
                { "policy", Policy },
                { "partial", Partial },
                { "import", Import.Cast<object>().ToList() },
                { "skip", Skip.Cast<object>().ToList() },
                { "overwrite", Overwrite.Select(kv => (object)new Dictionary<string, object>
                    { { "guid", kv.Key }, { "kind", kv.Value.Kind }, { "existingGuid", kv.Value.ExistingGuid }, { "existingPath", kv.Value.ExistingPath } }).ToList() }
            });

            /// <summary>Null for missing or unreadable data.</summary>
            public static ImportPlanRecord TryParse(string raw)
            {
                if (string.IsNullOrEmpty(raw)) return null;
                try
                {
                    if (!(MiniJSON.Deserialize(raw) is Dictionary<string, object> d) || !(d.TryGetValue("import", out var imp) && imp is List<object> import)) return null;
                    string S(Dictionary<string, object> o, string k) => o.TryGetValue(k, out var v) && v != null ? v.ToString() : "";
                    var r = new ImportPlanRecord { Policy = S(d, "policy"), Partial = d.TryGetValue("partial", out var p) && p is bool b && b };
                    foreach (var g in import) if (g != null) r.Import.Add(g.ToString());
                    if (d.TryGetValue("skip", out var sk) && sk is List<object> skip) foreach (var g in skip) if (g != null) r.Skip.Add(g.ToString());
                    if (d.TryGetValue("overwrite", out var ow) && ow is List<object> overwrite)
                        foreach (var o in overwrite.OfType<Dictionary<string, object>>())
                            if (S(o, "guid").Length > 0) r.Overwrite[S(o, "guid")] = new Prior { Kind = S(o, "kind"), ExistingGuid = S(o, "existingGuid"), ExistingPath = S(o, "existingPath") };
                    return r;
                }
                catch { return null; }
            }
        }

        private static Dictionary<string, object> AcceptedTrust() => new Dictionary<string, object>
        {
            { "signed", false },
            { "acceptedForUser", true },
            { "note", "Unity's import window for this unsigned package was answered by this tool (confirm:true). Package signature validation itself was left on." }
        };

        internal sealed class ImportDecision
        {
            public List<EntryAssessment> Import = new List<EntryAssessment>();
            public List<EntryAssessment> Skipped = new List<EntryAssessment>();
            public List<EntryAssessment> Overwritten = new List<EntryAssessment>();
            /// <summary>Blocking collisions among the selected FILE entries.</summary>
            public List<EntryAssessment> Conflicts = new List<EntryAssessment>();
            /// <summary>True when not every package entry is imported (a filtered copy is needed).</summary>
            public bool Partial;
        }

        /// <summary>Pure: which selected entries are imported, skipped or replace an existing asset under <paramref name="policy"/> (null = undecided).</summary>
        internal static ImportDecision DecideImport(List<EntryAssessment> assessed, HashSet<string> selected, string policy)
        {
            var d = new ImportDecision();
            foreach (var a in assessed)
            {
                if (!selected.Contains(a.Entry.Guid)) continue;
                var blocking = ImportConflict.IsBlocking(a.Kind);
                if (blocking && !a.Entry.IsFolder) d.Conflicts.Add(a);
                if (policy == "skip" && (blocking || a.Kind == ImportConflict.FolderExists))
                {
                    // Existing folders stay as they are; colliding assets are left untouched.
                    if (!a.Entry.IsFolder) d.Skipped.Add(a);
                    continue;
                }
                if (blocking && !a.Entry.IsFolder) d.Overwritten.Add(a);
                d.Import.Add(a);
            }
            d.Partial = d.Import.Count != assessed.Count;
            return d;
        }

        private static string SubsetPath(string source)
        {
            var name = Regex.Replace(Path.GetFileNameWithoutExtension(source), @"[^A-Za-z0-9 _.-]", "_");
            var dir = Path.Combine(ProjectRoot, "Temp", "UnityMCP", "asset-store-import");
            return Path.Combine(dir, name + ".unitypackage");
        }

        private static void TryDelete(string path)
        {
            try { if (path != null && File.Exists(path)) File.Delete(path); } catch { }
        }

        private const int NotStartedGraceSeconds = 5;

        internal sealed class ImportRun
        {
            public readonly List<string> Events = new List<string>();
            public string Outcome;
            public string Error;
            public string[] Items;
            public long ElapsedMs;
            public bool AcceptedUnsigned;
        }

        private static async Task<ImportRun> RunImportAsync(string importPath, int timeoutSeconds, bool acceptUnsigned = false)
        {
            var run = new ImportRun();
            var packageName = Path.GetFileNameWithoutExtension(importPath);
            bool Mine(string n) => string.Equals(n, packageName, StringComparison.OrdinalIgnoreCase);
            AssetDatabase.ImportPackageCallback onCompleted = n => { run.Events.Add("completed:" + n); if (Mine(n) && run.Outcome == null) run.Outcome = "completed"; };
            AssetDatabase.ImportPackageCallback onCancelled = n => { run.Events.Add("cancelled:" + n); if (Mine(n) && run.Outcome == null) run.Outcome = "canceled"; };
            AssetDatabase.ImportPackageFailedCallback onFailed = (n, e) => { run.Events.Add("failed:" + n); if (Mine(n) && run.Outcome == null) { run.Outcome = "failed"; run.Error = e; } };
            Action<string[]> onItems = items => { run.Events.Add("items:" + (items?.Length ?? 0)); if (run.Items == null) run.Items = items ?? new string[0]; };
            AssetDatabase.ImportPackageCallback onStarted = n => run.Events.Add("started:" + n);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            AssetDatabase.importPackageStarted += onStarted;
            AssetDatabase.importPackageCompleted += onCompleted;
            AssetDatabase.importPackageCancelled += onCancelled;
            AssetDatabase.importPackageFailed += onFailed;
            AssetDatabase.onImportPackageItemsCompleted += onItems;
            try
            {
                McpProgress.Report("manage_asset_store", "importing " + packageName);
                LongOperations.Current = "asset_store_import";
                // Written before Unity imports anything: a re-send after the import's own domain
                // reload then reports the result instead of importing again.
                ExecutionLedger.Annotate(acceptUnsigned ? "import=started;acceptedUnsigned=1" : "import=started");
                LongOperations.BeginPackageImport();
                try
                {
#if UNITY_6000_6_OR_NEWER
                    // A non-interactive import of an unsigned package opens the MODAL "Missing
                    // signature" window, which blocks the main thread so no tool call can answer it.
                    // The interactive import shows the same trust information in the regular,
                    // non-modal Import window instead, whose Import button this tool can press.
                    UnityEditor.AssetPackage.Package.Import(importPath, acceptUnsigned);
#else
                    AssetDatabase.ImportPackage(importPath, false);
#endif
                }
                finally { LongOperations.Current = ""; LongOperations.EndPackageImport(); }
                if (acceptUnsigned)
                {
                    var pressError = await PressImportAsync(importPath, run);
                    if (pressError != null)
                    {
                        run.Outcome = "not_started";
                        run.Error = pressError;
                        run.ElapsedMs = sw.ElapsedMilliseconds;
                        return run;
                    }
                }
                var returnedAt = DateTime.UtcNow;
                var deadline = returnedAt.AddSeconds(timeoutSeconds);
                while (run.Outcome == null)
                {
                    // Unity reports the imported items at the end of every successful import, also
                    // when its named events are absent or carry another name.
                    if (run.Items != null) { run.Outcome = "completed"; break; }
                    if (McpCancellation.IsCancellationRequested) { run.Outcome = "stopped_waiting"; break; }
                    if (DateTime.UtcNow > deadline) { run.Outcome = "timeout"; break; }
                    // A non-interactive import runs inside the Import call; when that returns without any
                    // outcome and the asset database is idle, nothing was imported: the trust window was
                    // closed without Import (Unity 6.6 then raises no cancel event) or the package was rejected.
                    if ((DateTime.UtcNow - returnedAt).TotalSeconds > NotStartedGraceSeconds && !EditorApplication.isUpdating && !EditorApplication.isCompiling)
                    {
                        run.Outcome = "not_started";
                        break;
                    }
                    EditorAutoTick.ArmAuto(1000);
                    await Task.Delay(100);
                }
            }
            finally
            {
                AssetDatabase.importPackageStarted -= onStarted;
                AssetDatabase.importPackageCompleted -= onCompleted;
                AssetDatabase.importPackageCancelled -= onCancelled;
                AssetDatabase.importPackageFailed -= onFailed;
                AssetDatabase.onImportPackageItemsCompleted -= onItems;
            }
            run.ElapsedMs = sw.ElapsedMilliseconds;
            return run;
        }

        private const double ImportWindowWaitSeconds = 20;

        /// <summary>
        /// Presses Import in Unity's import window for <paramref name="importPath"/> (the wizard's
        /// own Import step, as the button does). Null on success, else why nothing was pressed.
        /// </summary>
        private static async Task<string> PressImportAsync(string importPath, ImportRun run)
        {
            const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
                                                       System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var wizardType = typeof(EditorWindow).Assembly.GetType("UnityEditor.PackageImportWizard");
            var instance = wizardType == null ? null : FindStaticProperty(wizardType, "instance", Any);
            var pathField = wizardType?.GetField("m_PackagePath", Any);
            var windowField = wizardType?.GetField("m_ImportWindow", Any);
            var multiStepField = wizardType?.GetField("m_IsMultiStepWizard", Any);
            var doImport = wizardType?.GetMethod("DoImportStep", Any);
            var cancel = wizardType?.GetMethod("CancelImport", Any);
            if (instance == null || pathField == null || windowField == null || doImport == null)
                return $"Unity {Application.unityVersion}'s import wizard does not expose the members this tool presses Import with; the user can finish the import in the open Import window.";

            var wanted = NormalizePath(importPath);
            var deadline = DateTime.UtcNow.AddSeconds(ImportWindowWaitSeconds);
            object wizard = null;
            UnityEngine.Object window = null;
            while (DateTime.UtcNow < deadline)
            {
                wizard = instance.GetValue(null);
                window = wizard == null ? null : windowField.GetValue(wizard) as UnityEngine.Object;
                if (window != null && string.Equals(NormalizePath(pathField.GetValue(wizard) as string), wanted, StringComparison.OrdinalIgnoreCase)) break;
                window = null;
                if (McpCancellation.IsCancellationRequested) return "Canceled before the Import window opened.";
                EditorAutoTick.ArmAuto(1000);
                await Task.Delay(100);
            }
            if (window == null)
                return $"Unity's Import window for '{Path.GetFileName(importPath)}' did not open within {ImportWindowWaitSeconds:0}s.";
            if (multiStepField != null && multiStepField.GetValue(wizard) is bool multi && multi)
            {
                try { cancel?.Invoke(wizard, null); } catch { }
                return "The package also changes Project Settings (a two-step import), which this tool does not accept on the user's behalf. Nothing was imported.";
            }

            var items = window.GetType().GetProperty("packageItems", Any)?.GetValue(window) as Array;
            if (items == null) return "Unity's Import window lists no items; nothing was imported.";
            run.Events.Add("import-window:pressed");
            run.AcceptedUnsigned = true;
            LongOperations.BeginPackageImport();
            try { doImport.Invoke(wizard, new object[] { items }); }
            catch (System.Reflection.TargetInvocationException ex)
            {
                // The import itself runs inside this call and the outcome callbacks still decide
                // success; an exception afterwards (e.g. while the window closes) is only reported.
                run.Events.Add("import-step-exception:" + (ex.InnerException?.GetType().Name ?? "?") + ": " + ex.InnerException?.Message);
            }
            finally { LongOperations.EndPackageImport(); }
            return null;
        }

        private static System.Reflection.PropertyInfo FindStaticProperty(Type type, string name, System.Reflection.BindingFlags flags)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                var p = t.GetProperty(name, flags | System.Reflection.BindingFlags.DeclaredOnly);
                if (p != null) return p;
            }
            return null;
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try { return Path.GetFullPath(path).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/'); }
            catch { return path.Replace(Path.DirectorySeparatorChar, '/'); }
        }

        private static Dictionary<string, object> BuildOutcome(ResolvedPackage pkg, ImportDecision decision, ImportRun run)
        {
            var landed = new List<object>();
            var missing = new List<object>();
            var present = 0;
            foreach (var a in decision.Import)
            {
                if (a.Entry.IsFolder) continue;
                var now = GuidToExistingPath(a.Entry.Guid);
                if (string.IsNullOrEmpty(now)) { missing.Add(a.Entry.Path); continue; }
                present++;
                if (!string.Equals(now, a.Entry.Path, StringComparison.OrdinalIgnoreCase))
                    landed.Add(new Dictionary<string, object> { { "packagePath", a.Entry.Path }, { "projectPath", now }, { "reason", a.Kind } });
            }
            var displaced = new List<object>();
            foreach (var a in decision.Overwritten.Where(o => o.Kind == ImportConflict.PathTaken))
            {
                var prevNow = GuidToExistingPath(a.ExistingGuid);
                displaced.Add(new Dictionary<string, object>
                {
                    { "path", a.Entry.Path },
                    { "previousGuid", a.ExistingGuid },
                    { "previousAssetNowAt", string.IsNullOrEmpty(prevNow) ? null : prevNow },
                    { "packageAssetNowAt", GuidToExistingPath(a.Entry.Guid) }
                });
            }
            var d = new Dictionary<string, object>
            {
                { "imported", run.Outcome == "completed" },
                { "outcome", run.Outcome },
                { "package", PackageDict(pkg) },
                { "partial", decision.Partial },
                { "expectedAssets", (long)decision.Import.Count(a => !a.Entry.IsFolder) },
                { "importedAssets", (long)present },
                { "skippedConflicts", (long)decision.Skipped.Count },
                { "overwritten", (long)decision.Overwritten.Count },
                { "elapsedMs", run.ElapsedMs }
            };
            if (run.Items != null) d["unityReportedItems"] = (long)run.Items.Length;
            if (run.Outcome != "completed" || !run.Events.Any(e => e.StartsWith("completed:", StringComparison.Ordinal)))
                d["unityEvents"] = run.Events.Take(20).Cast<object>().ToList();
            if (landed.Count > 0) d["landedElsewhere"] = landed.Take(50).ToList();
            // Only meaningful when Unity did import: otherwise every entry is "missing".
            if (missing.Count > 0 && (present > 0 || run.Outcome == "completed")) { d["missing"] = missing.Take(50).ToList(); d["missingCount"] = (long)missing.Count; }
            if (displaced.Count > 0) d["pathTakenOutcome"] = displaced.Take(50).ToList();
            if (decision.Skipped.Count > 0) d["skipped"] = decision.Skipped.Take(50).Select(a => (object)a.ToDict()).ToList();
            var errors = new List<object>();
            if (!string.IsNullOrEmpty(run.Error)) errors.Add(run.Error);
            if (errors.Count > 0) d["errors"] = errors;
            var scripts = decision.Import.Count(a => !a.Entry.IsFolder && AssetStoreLocal.IsCodeAsset(a.Entry.Path));
            if (scripts > 0) d["scriptsImported"] = (long)scripts;
            switch (run.Outcome)
            {
                case "completed":
                    if (scripts > 0) d["note"] = "Scripts were imported: the editor compiles and reloads its domain next — poll manage_editor {action:\"get_state\"}, then read_console {filter:'error'}.";
                    break;
                case "timeout":
                    d["note"] = "Stopped waiting; the import may still be running — check manage_editor {action:\"get_state\"} and inspect again.";
                    break;
                case "failed":
                    d["note"] = "Unity reported the import as failed — read_console {filter:'error'} has details.";
                    break;
                case "canceled":
                    d["note"] = "The import was canceled.";
                    break;
                case "not_started":
                    d["note"] = "Nothing was imported: Unity's package trust window was closed without Import, or Unity rejected the package — read_console has details.";
                    break;
                case "stopped_waiting":
                    d["note"] = "unity_cancel stopped the wait; Unity's import itself cannot be aborted and may still finish.";
                    break;
            }
            return d;
        }

        // ─── account: search / details ────────────────────────────────

        private static Dictionary<string, object> AccountGate()
        {
            var acct = Account;
            var reason = acct.UnavailableReason;
            if (reason != null)
                return ToolError.Make(ToolErrorCodes.NotSupported, reason,
                    "This editor version does not expose the Package Manager's Asset Store services this tool relies on. list_cached / inspect / import still work; download through Window > Package Manager > My Assets.",
                    false, acct.MissingMembers.Count > 0 ? new Dictionary<string, object> { { "missing", acct.MissingMembers.Cast<object>().ToList() } } : null);
            if (!acct.IsLoggedIn)
            {
                // Not retryable as-is: it can only succeed after the user has signed in.
                var notSignedIn = ToolError.Make("NOT_SIGNED_IN", "The editor is not signed in to a Unity account, so the Asset Store library is not reachable.", s_LaunchedThroughHub ? SignInHint : ReopenThroughHubHint, false,
                    new Dictionary<string, object> { { "isUserLoggedIn", false }, { "isUserInfoReady", acct.IsUserInfoReady } });
                AddSignInRequest(notSignedIn, s_LaunchedThroughHub);
                return notSignedIn;
            }
            return null;
        }

        /// <summary>Awaits a callback-style Asset Store request, keeping the editor ticking (its HTTP client is pumped by editor updates).</summary>
        internal static async Task<(T value, string error, bool timedOut)> AwaitCallback<T>(Action<Action<T>, Action<string>> start, int timeoutSeconds) where T : class
        {
            T value = null;
            string error = null;
            var done = false;
            try { start(v => { value = v; done = true; }, e => { error = e ?? "unknown error"; done = true; }); }
            catch (Exception ex) { return (null, (ex.InnerException ?? ex).Message, false); }
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (!done)
            {
                if (McpCancellation.IsCancellationRequested) return (null, "canceled", false);
                if (DateTime.UtcNow > deadline) return (null, null, true);
                EditorAutoTick.ArmAuto(1000);
                await Task.Delay(100);
            }
            return (value, error, false);
        }

        private static Dictionary<long, CachedAssetStorePackage> CacheIndex()
        {
            var loc = CacheLocation();
            var index = new Dictionary<long, CachedAssetStorePackage>();
            if (!loc.Exists) return index;
            foreach (var p in AssetStoreLocal.Scan(loc.PackagesPath).OrderBy(p => p.ModifiedUtc))
                if (p.ProductId > 0) index[p.ProductId] = p;
            return index;
        }

        private static async Task<object> SearchOwnedAsync(Dictionary<string, object> args)
        {
            var gate = AccountGate();
            if (gate != null) return gate;
            var query = ToolRegistry.GetString(args, "query", "");
            var limit = Math.Max(1, Math.Min(100, ToolRegistry.GetInt(args, "limit", 25)));
            var offset = Math.Max(0, ToolRegistry.GetInt(args, "offset", 0));
            var timeout = Math.Max(5, ToolRegistry.GetInt(args, "timeoutSeconds", 30));
            var (page, error, timedOut) = await AwaitCallback<OwnedAssetPage>((ok, fail) => Account.GetOwnedAssets(query, offset, limit, null, ok, fail), timeout);
            if (timedOut) return ToolError.Make(ToolErrorCodes.Timeout, $"The Asset Store did not answer within {timeout}s.", "Retry, or raise timeoutSeconds.", true);
            if (error != null) return ToolError.Make(ToolErrorCodes.ToolError, "Asset Store purchases request failed: " + error, "Check the editor's sign-in and network; Package Manager > My Assets shows the same list.", true);
            return OwnedPageDict(page, query, offset, CacheIndex());
        }

        internal static Dictionary<string, object> OwnedPageDict(OwnedAssetPage page, string query, int offset, Dictionary<long, CachedAssetStorePackage> cache)
        {
            var items = new List<object>();
            foreach (var it in page.Items)
            {
                var d = new Dictionary<string, object>
                {
                    { "productId", it.ProductId },
                    { "name", it.DisplayName },
                    { "purchased", it.PurchasedTime }
                };
                if (it.Tags.Count > 0) d["tags"] = it.Tags.Cast<object>().ToList();
                if (it.IsHidden) d["hidden"] = true;
                if (cache != null && cache.TryGetValue(it.ProductId, out var c))
                    d["cached"] = new Dictionary<string, object> { { "version", c.Header?.Version }, { "size", c.Size }, { "sizeText", AssetStoreLocal.FormatBytes(c.Size) }, { "path", c.FullPath } };
                else d["cached"] = null;
                items.Add(d);
            }
            var result = new Dictionary<string, object>
            {
                { "total", page.Total },
                { "count", (long)items.Count },
                { "offset", (long)offset },
                { "items", items }
            };
            if (!string.IsNullOrEmpty(query)) result["query"] = query;
            if (offset + items.Count < page.Total) result["nextOffset"] = (long)(offset + items.Count);
            if (page.Categories.Count > 0)
                result["categories"] = page.Categories.Select(kv => (object)new Dictionary<string, object> { { "name", kv.Key }, { "count", kv.Value } }).ToList();
            result["next"] = "details {productId} for size/version; cached packages: inspect/import {productId}; others: download {productId, confirm:true}.";
            return result;
        }

        private static async Task<object> DetailsAsync(Dictionary<string, object> args)
        {
            var productId = ToolRegistry.GetLong(args, "productId", 0);
            if (productId <= 0) return ToolError.InvalidArgs("productId is required.", null, "search_owned lists your products with their productId.");
            var gate = AccountGate();
            if (gate != null) return gate;
            var timeout = Math.Max(5, ToolRegistry.GetInt(args, "timeoutSeconds", 30));
            var (details, error, timedOut) = await AwaitCallback<AssetStoreProductDetails>((ok, fail) => Account.GetProductDetails(productId, ok, fail), timeout);
            if (timedOut) return ToolError.Make(ToolErrorCodes.Timeout, $"The Asset Store did not answer within {timeout}s.", "Retry, or raise timeoutSeconds.", true);
            if (error != null) return ToolError.Make(ToolErrorCodes.ToolError, $"Product {productId}: " + error, "Check the productId (search_owned) and the editor's sign-in.", true);

            // Entitlement: the purchases endpoint filtered to this product.
            bool? owned = null;
            var (ownedPage, ownedErr, _) = await AwaitCallback<OwnedAssetPage>((ok, fail) => Account.GetOwnedAssets("", 0, 1, new[] { productId }, ok, fail), timeout);
            if (ownedErr == null && ownedPage != null) owned = ownedPage.Items.Any(i => i.ProductId == productId);

            CacheIndex().TryGetValue(productId, out var cached);
            var result = DetailsDict(details, owned, cached, Application.unityVersion);
            var store = await StoreListingAsync(productId);
            if (store != null) result["store"] = store;
            return result;
        }

        /// <summary>Price, free flag, sale and rating from the public catalog (null when the catalog cannot be reached).</summary>
        private static async Task<Dictionary<string, object>> StoreListingAsync(long productId)
        {
            try
            {
                var page = await CatalogSearch(AssetStoreCatalog.BuildQuery("", false, null, null, null, 1, 0, productId), McpCancellation.Token);
                var hit = page.Hits.FirstOrDefault(h => h.ProductId == productId);
                if (hit == null) return new Dictionary<string, object> { { "listed", false }, { "note", "Not found in the public catalog (deprecated or unlisted)." } };
                return new Dictionary<string, object>
                {
                    { "listed", true },
                    { "priceUsd", hit.PriceUsd },
                    { "free", hit.PriceUsd <= 0 },
                    { "onSale", hit.OnSale },
                    { "rating", hit.Rating },
                    { "ratingCount", hit.RatingCount },
                    { "url", hit.Url }
                };
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                return new Dictionary<string, object> { { "listed", null }, { "error", ex.Message } };
            }
        }

        // ─── search_store: the whole catalog ──────────────────────────

        private static async Task<object> SearchStoreAsync(Dictionary<string, object> args)
        {
            var query = ToolRegistry.GetString(args, "query", "");
            var freeOnly = ToolRegistry.GetBool(args, "freeOnly");
            double? maxPrice = args.ContainsKey("maxPriceUsd") ? (double?)ToolRegistry.GetFloat(args, "maxPriceUsd", 0) : null;
            var category = ToolRegistry.GetString(args, "category", null);
            var sort = ToolRegistry.GetString(args, "sort", "relevance");
            var limit = Math.Max(1, Math.Min(100, ToolRegistry.GetInt(args, "limit", 25)));
            var offset = Math.Max(0, ToolRegistry.GetInt(args, "offset", 0));
            if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(category) && !freeOnly && maxPrice == null)
                return ToolError.InvalidArgs("search_store needs a query, a category or a price filter.", null, "e.g. {action:'search_store', query:'fire particles', freeOnly:true}");

            StoreSearchPage page;
            try { page = await CatalogSearch(AssetStoreCatalog.BuildQuery(query, freeOnly, maxPrice, category, sort, limit, offset), McpCancellation.Token); }
            catch (OperationCanceledException) { return new Dictionary<string, object> { { "canceled", true } }; }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, "Asset Store catalog search failed: " + ex.Message,
                    "Check the network. search_owned (your own library) does not depend on the public search.", true);
            }

            // Ownership in one purchases call when the editor is signed in; otherwise unknown.
            HashSet<long> owned = null;
            string ownedNote = null;
            var acct = Account;
            if (page.Hits.Count > 0 && acct.UnavailableReason == null && acct.IsLoggedIn)
            {
                var ids = page.Hits.Select(h => h.ProductId).Distinct().ToArray();
                var (ownedPage, ownedErr, timedOut) = await AwaitCallback<OwnedAssetPage>((ok, fail) => acct.GetOwnedAssets("", 0, ids.Length, ids, ok, fail), 30);
                if (ownedErr == null && !timedOut && ownedPage != null) owned = new HashSet<long>(ownedPage.Items.Select(i => i.ProductId));
                else ownedNote = "Ownership could not be checked: " + (ownedErr ?? "the Asset Store did not answer in time") + ".";
            }
            else if (page.Hits.Count > 0)
                ownedNote = "The editor is not signed in, so ownership is unknown (owned:null). manage_asset_store {action:'status'} explains how to sign in.";

            var cache = CacheIndex();
            var items = page.Hits.Select(h => (object)StoreHitDict(h, owned, cache, Application.unityVersion)).ToList();
            var result = new Dictionary<string, object>
            {
                { "total", page.Total },
                { "count", (long)items.Count },
                { "offset", (long)offset },
                { "query", query },
                { "items", items },
                { "next", "owned → details / download {productId, confirm:true} / import; free but not owned → ask the user to open its url and click 'Add to My Assets' (that accepts the asset's license), then download; paid → show the user, never buy." }
            };
            if (freeOnly) result["freeOnly"] = true;
            if (maxPrice != null) result["maxPriceUsd"] = maxPrice.Value;
            if (category != null) result["category"] = AssetStoreCatalog.NormalizeCategory(category);
            if (ownedNote != null) result["ownedNote"] = ownedNote;
            return result;
        }

        internal static Dictionary<string, object> StoreHitDict(StoreSearchHit h, HashSet<long> owned, Dictionary<long, CachedAssetStorePackage> cache, string unityVersion)
        {
            var isOwned = owned == null ? (bool?)null : owned.Contains(h.ProductId);
            var free = h.PriceUsd <= 0;
            var d = new Dictionary<string, object>
            {
                { "productId", h.ProductId },
                { "name", h.Name },
                { "publisher", h.Publisher },
                { "priceUsd", h.PriceUsd },
                { "free", free },
                { "owned", isOwned.HasValue ? (object)isOwned.Value : null },
                { "rating", h.Rating },
                { "ratingCount", h.RatingCount },
                { "url", h.Url }
            };
            if (h.OnSale) d["onSale"] = true;
            if (h.Category != null) d["category"] = h.Category;
            if (h.MinUnityVersion != null)
            {
                d["minUnityVersion"] = h.MinUnityVersion;
                var compatible = AssetStoreCatalog.IsCompatible(unityVersion, h.MinUnityVersion);
                if (compatible.HasValue) d["compatible"] = compatible.Value;
            }
            if (h.Image != null) d["image"] = h.Image;
            if (cache != null && cache.TryGetValue(h.ProductId, out var c)) d["cached"] = new Dictionary<string, object> { { "version", c.Header?.Version }, { "path", c.FullPath.Replace(System.IO.Path.DirectorySeparatorChar, '/') } };
            d["getIt"] = isOwned == true ? "owned: download / import"
                : free ? "free: the user clicks 'Add to My Assets' on the store page, then download"
                : "paid: only the user can buy it";
            return d;
        }

        internal static Dictionary<string, object> DetailsDict(AssetStoreProductDetails p, bool? owned, CachedAssetStorePackage cached, string unityVersion)
        {
            var d = new Dictionary<string, object>
            {
                { "productId", p.ProductId },
                { "name", p.DisplayName },
                { "publisher", p.PublisherName },
                { "category", p.Category },
                { "version", p.Version },
                { "versionId", p.VersionId },
                { "publishedDate", p.PublishedDate },
                { "owned", owned.HasValue ? (object)owned.Value : null }
            };
            if (!string.IsNullOrEmpty(p.PackageName)) d["packageName"] = p.PackageName;
            if (!string.IsNullOrEmpty(p.FirstPublishedDate)) d["firstPublishedDate"] = p.FirstPublishedDate;
            if (!string.IsNullOrEmpty(p.State)) d["state"] = p.State;
            if (p.SupportedVersions.Count > 0) d["supportedUnityVersions"] = p.SupportedVersions.Cast<object>().ToList();
            if (p.Sizes.Count > 0)
            {
                d["sizes"] = p.Sizes.Select(s => (object)new Dictionary<string, object>
                {
                    { "unityVersion", s.SupportedUnityVersion },
                    { "downloadSize", (long)s.DownloadSize },
                    { "downloadSizeText", AssetStoreLocal.FormatBytes((long)s.DownloadSize) },
                    { "assetCount", (long)s.AssetCount }
                }).ToList();
                var best = PickSize(p.Sizes, unityVersion);
                if (best != null)
                {
                    d["downloadSize"] = (long)best.DownloadSize;
                    d["downloadSizeText"] = AssetStoreLocal.FormatBytes((long)best.DownloadSize);
                    d["assetCount"] = (long)best.AssetCount;
                }
            }
            if (!string.IsNullOrEmpty(p.ProductUrl)) d["url"] = p.ProductUrl;
            if (!string.IsNullOrEmpty(p.Description)) d["description"] = Shorten(StripHtml(p.Description), 600);
            if (!string.IsNullOrEmpty(p.PublishNotes)) d["releaseNotes"] = Shorten(StripHtml(p.PublishNotes), 400);
            if (cached != null)
            {
                var cachedVersion = cached.Header?.Version;
                var cachedVersionId = cached.Header?.VersionId ?? 0;
                d["cached"] = new Dictionary<string, object> { { "version", cachedVersion }, { "versionId", cachedVersionId }, { "size", cached.Size }, { "path", cached.FullPath } };
                // Unity's version id identifies the upload; the version text is the publisher's
                // label, which a package can carry stale (a fresh download labelled one version back).
                if (cachedVersionId > 0 && p.VersionId > 0)
                    d["updateAvailable"] = cachedVersionId != p.VersionId;
                else if (!string.IsNullOrEmpty(cachedVersion) && !string.IsNullOrEmpty(p.Version))
                    d["updateAvailable"] = !string.Equals(cachedVersion, p.Version, StringComparison.OrdinalIgnoreCase);
            }
            else d["cached"] = null;
            return d;
        }

        /// <summary>The size entry built for the newest Unity version not above the running editor (else the newest).</summary>
        internal static AssetStoreSizeInfo PickSize(List<AssetStoreSizeInfo> sizes, string unityVersion)
        {
            if (sizes == null || sizes.Count == 0) return null;
            var editor = VersionKey(unityVersion);
            AssetStoreSizeInfo best = null, newest = null;
            foreach (var s in sizes)
            {
                var k = VersionKey(s.SupportedUnityVersion);
                if (newest == null || Compare(k, VersionKey(newest.SupportedUnityVersion)) > 0) newest = s;
                if (Compare(k, editor) <= 0 && (best == null || Compare(k, VersionKey(best.SupportedUnityVersion)) > 0)) best = s;
            }
            return best ?? newest;
        }

        private static int[] VersionKey(string v)
        {
            var m = Regex.Match(v ?? "", @"^(\d+)(?:\.(\d+))?(?:\.(\d+))?");
            if (!m.Success) return new[] { 0, 0, 0 };
            int G(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
            return new[] { G(1), G(2), G(3) };
        }

        private static int Compare(int[] a, int[] b)
        {
            for (var i = 0; i < 3; i++) if (a[i] != b[i]) return a[i].CompareTo(b[i]);
            return 0;
        }

        internal static string StripHtml(string html)
        {
            if (string.IsNullOrEmpty(html)) return html;
            var text = Regex.Replace(html, @"<\s*(br|/p|/li|/div)\s*/?>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, "<[^>]+>", "");
            text = System.Net.WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"[ \t]+", " ");
            text = Regex.Replace(text, @"\n\s*\n+", "\n");
            return text.Trim();
        }

        private static string Shorten(string s, int max) => s == null || s.Length <= max ? s : s.Substring(0, max).TrimEnd() + "…";

        // ─── account: downloads ───────────────────────────────────────

        private static async Task<object> DownloadAsync(Dictionary<string, object> args)
        {
            var productId = ToolRegistry.GetLong(args, "productId", 0);
            if (productId <= 0) return ToolError.InvalidArgs("productId is required.", null, "search_owned lists your products with their productId.");
            var gate = AccountGate();
            if (gate != null) return gate;
            if (!Account.CanDownload)
                return ToolError.NotSupported("This editor does not expose the Asset Store download manager.", "Download from Window > Package Manager > My Assets; list_cached / import then work.");

            var existing = Account.GetDownload(productId);
            if (existing != null && existing.InProgress)
                return new Dictionary<string, object> { { "started", false }, { "alreadyRunning", true }, { "status", DownloadDict(existing) }, { "next", "manage_asset_store {action:\"download_status\", productId}" } };

            var timeout = Math.Max(5, ToolRegistry.GetInt(args, "timeoutSeconds", 30));
            var (details, detailsErr, _) = await AwaitCallback<AssetStoreProductDetails>((ok, fail) => Account.GetProductDetails(productId, ok, fail), timeout);
            var best = details != null ? PickSize(details.Sizes, Application.unityVersion) : null;
            var name = details?.DisplayName ?? ("product " + productId);
            var sizeText = best != null ? AssetStoreLocal.FormatBytes((long)best.DownloadSize) : "unknown size";
            var loc = CacheLocation();
            CacheIndex().TryGetValue(productId, out var cached);
            var description = $"download '{name}' ({sizeText}) from the Asset Store into the cache at {loc.PackagesPath}" + (cached != null ? $", replacing the cached version {cached.Header?.Version}" : "");
            var check = MutationGate.Check(args, "download", description, requiresConfirm: true, preview: () =>
            {
                var p = new Dictionary<string, object> { { "productId", productId }, { "name", name }, { "cache", loc.PackagesPath } };
                if (best != null) { p["downloadSize"] = (long)best.DownloadSize; p["downloadSizeText"] = sizeText; p["assetCount"] = (long)best.AssetCount; }
                if (details != null) p["version"] = details.Version;
                if (detailsErr != null) p["detailsError"] = detailsErr;
                if (cached != null) p["cachedVersion"] = cached.Header?.Version;
                return p;
            });
            if (check != null) return check;

            if (!Account.StartDownload(productId, out var startErr))
                return ToolError.Make(ToolErrorCodes.ToolError, $"The download of {name} did not start: {startErr}",
                    "If the message mentions the Terms of Service, accept them once in Package Manager > My Assets; otherwise check read_console.", true);
            var snap = Account.GetDownload(productId);
            var result = new Dictionary<string, object>
            {
                { "started", true },
                { "productId", productId },
                { "name", name },
                { "next", "Poll manage_asset_store {action:\"download_status\", productId} until state is Completed (or Error); then manage_asset_store {action:\"inspect\"|\"import\", productId}." }
            };
            if (best != null) { result["downloadSize"] = (long)best.DownloadSize; result["downloadSizeText"] = sizeText; }
            if (snap != null) result["status"] = DownloadDict(snap);
            return result;
        }

        private static object DownloadStatus(Dictionary<string, object> args)
        {
            var reason = Account.UnavailableReason;
            var productId = ToolRegistry.GetLong(args, "productId", 0);
            if (productId <= 0)
            {
                if (reason != null) return ToolError.NotSupported(reason);
                return new Dictionary<string, object> { { "downloads", Account.ListDownloads().Select(d => (object)DownloadDict(d)).ToList() } };
            }
            return DownloadStatusFor(productId, reason == null ? Account.GetDownload(productId) : null, reason == null ? Account.LastDownloadError(productId) : null, CacheIndex());
        }

        /// <summary>Pure shaping: the live operation if any, else what the cache holds for the product.</summary>
        internal static Dictionary<string, object> DownloadStatusFor(long productId, AssetStoreDownloadSnapshot op, string lastError, Dictionary<long, CachedAssetStorePackage> cache)
        {
            var d = op != null ? DownloadDict(op) : new Dictionary<string, object> { { "productId", productId }, { "state", "None" } };
            cache.TryGetValue(productId, out var cached);
            if (cached != null)
                d["cached"] = new Dictionary<string, object> { { "version", cached.Header?.Version }, { "size", cached.Size }, { "sizeText", AssetStoreLocal.FormatBytes(cached.Size) }, { "path", cached.FullPath }, { "modified", cached.ModifiedUtc.ToString("o", CultureInfo.InvariantCulture) } };
            if (op == null)
            {
                d["note"] = cached != null
                    ? "No download is running; the package is in the cache — inspect/import {productId}."
                    : "No download is running and the product is not in the cache.";
                if (!string.IsNullOrEmpty(lastError)) d["lastError"] = lastError;
            }
            else if (!string.IsNullOrEmpty(lastError) && !d.ContainsKey("error")) d["lastError"] = lastError;
            return d;
        }

        internal static Dictionary<string, object> DownloadDict(AssetStoreDownloadSnapshot s)
        {
            var d = new Dictionary<string, object>
            {
                { "productId", s.ProductId },
                { "state", s.State ?? "None" },
                { "inProgress", s.InProgress },
                { "progress", Math.Round(Math.Max(0, Math.Min(1, s.Progress > 1 ? s.Progress / 100f : s.Progress)), 3) }
            };
            if (s.Paused) d["paused"] = true;
            if (s.TotalBytes > 0)
            {
                d["downloadedBytes"] = (long)s.DownloadedBytes;
                d["totalBytes"] = (long)s.TotalBytes;
                d["sizeText"] = AssetStoreLocal.FormatBytes((long)s.DownloadedBytes) + " / " + AssetStoreLocal.FormatBytes((long)s.TotalBytes);
            }
            if (!string.IsNullOrEmpty(s.PackagePath)) d["packagePath"] = s.PackagePath.Replace('\\', '/');
            if (!string.IsNullOrEmpty(s.ErrorMessage)) d["error"] = s.ErrorMessage;
            return d;
        }

        private static object DownloadCancel(Dictionary<string, object> args)
        {
            var productId = ToolRegistry.GetLong(args, "productId", 0);
            if (productId <= 0) return ToolError.InvalidArgs("productId is required.");
            var reason = Account.UnavailableReason;
            if (reason != null) return ToolError.NotSupported(reason);
            var op = Account.GetDownload(productId);
            if (op == null || !(op.InProgress || op.Paused))
                return new Dictionary<string, object> { { "aborted", false }, { "productId", productId }, { "note", "No download of this product is running." } };
            if (!Account.AbortDownload(productId, out var error))
                return ToolError.Make(ToolErrorCodes.ToolError, error);
            var after = Account.GetDownload(productId);
            var result = new Dictionary<string, object> { { "aborted", true }, { "productId", productId } };
            if (after != null) result["status"] = DownloadDict(after);
            return result;
        }
    }
}

#endif
