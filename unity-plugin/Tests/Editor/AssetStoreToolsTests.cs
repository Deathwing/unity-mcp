// AssetStoreToolsTests — manage_asset_store's pure parts: .unitypackage
// listing/filtering, gzip-header metadata, cache location and scanning,
// conflict preview and import decisions, and the account/download plumbing
// against a fake (no network, no real downloads).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityMCP;

namespace UnityMCP.Tests
{
    public class AssetStoreToolsTests
    {
        private const string HeaderJson = "{\"link\":{\"id\":\"113006\",\"type\":\"content\"},\"unity_version\":\"2019.4.26f1\",\"pubdate\":\"01 Feb 2023\",\"version\":\"1.5.9\",\"upload_id\":\"559577\",\"version_id\":\"779021\",\"category\":{\"id\":\"111\",\"label\":\"Scripting/GUI\"},\"id\":\"113006\",\"title\":\"Runtime File Browser\",\"publisher\":{\"id\":\"22792\",\"label\":\"yasirkula\"}}";

        private const string G1 = "0123456789abcdef0123456789abcdef";
        private const string G2 = "11111111111111111111111111111111";
        private const string G3 = "22222222222222222222222222222222";
        private const string GFolder = "33333333333333333333333333333333";
        private const string GSub = "44444444444444444444444444444444";

        private string _dir;
        private IAssetStoreAccount _previousAccount;
        private System.Func<Dictionary<string, object>, System.Threading.CancellationToken, System.Threading.Tasks.Task<StoreSearchPage>> _previousCatalog;
        private Func<AssetStoreCacheLocation> _previousLocation;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(Path.GetTempPath(), "unity-mcp-assetstore-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _previousAccount = AssetStoreTools.Account;
            _previousLocation = AssetStoreTools.CacheLocation;
            _previousCatalog = AssetStoreTools.CatalogSearch;
            // No network in unit tests: the catalog answers at once with nothing listed.
            AssetStoreTools.CatalogSearch = (body, ct) => System.Threading.Tasks.Task.FromResult(new StoreSearchPage());
        }

        [TearDown]
        public void TearDown()
        {
            AssetStoreTools.Account = _previousAccount;
            AssetStoreTools.CacheLocation = _previousLocation;
            AssetStoreTools.CatalogSearch = _previousCatalog;
            CleanUpResumedImport();
            try { Directory.Delete(_dir, true); } catch { }
        }

        // ─── synthetic packages ───────────────────────────────────────

        private static void TarEntry(Stream s, string name, byte[] data, char type = '0')
        {
            var h = new byte[512];
            var nameBytes = Encoding.UTF8.GetBytes(name);
            Array.Copy(nameBytes, h, Math.Min(100, nameBytes.Length));
            void Octal(int offset, int len, long value)
            {
                var str = Convert.ToString(value, 8).PadLeft(len - 1, '0');
                var b = Encoding.ASCII.GetBytes(str);
                Array.Copy(b, 0, h, offset, b.Length);
            }
            Octal(100, 8, 420);
            Octal(108, 8, 0);
            Octal(116, 8, 0);
            Octal(124, 12, data?.Length ?? 0);
            Octal(136, 12, 0);
            h[156] = (byte)type;
            Encoding.ASCII.GetBytes("ustar").CopyTo(h, 257);
            h[263] = (byte)'0'; h[264] = (byte)'0';
            for (var i = 148; i < 156; i++) h[i] = (byte)' ';
            long sum = 0;
            foreach (var b in h) sum += b;
            var chk = Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0'));
            Array.Copy(chk, 0, h, 148, chk.Length);
            h[154] = 0; h[155] = (byte)' ';
            s.Write(h, 0, 512);
            if (data != null && data.Length > 0)
            {
                s.Write(data, 0, data.Length);
                var pad = (512 - data.Length % 512) % 512;
                s.Write(new byte[pad], 0, pad);
            }
        }

        private static void Asset(Stream s, string guid, string path, int size, bool folder = false)
        {
            TarEntry(s, guid + "/", null, '5');
            if (!folder) TarEntry(s, guid + "/asset", new byte[size]);
            TarEntry(s, guid + "/asset.meta", Encoding.UTF8.GetBytes("fileFormatVersion: 2\nguid: " + guid + "\n"));
            TarEntry(s, guid + "/pathname", Encoding.UTF8.GetBytes(path + "\n00"));
        }

        /// <summary>A package with a folder, two files, a nested folder + file, an orphan GUID folder and an attestation entry.</summary>
        private string WritePackage(string fileName, string headerJson = HeaderJson, bool attestation = true)
        {
            var path = Path.Combine(_dir, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            byte[] extra = null;
            if (headerJson != null)
            {
                var json = Encoding.UTF8.GetBytes(headerJson);
                extra = new byte[4 + json.Length];
                extra[0] = (byte)'A'; extra[1] = (byte)'$';
                extra[2] = (byte)(json.Length & 0xff); extra[3] = (byte)(json.Length >> 8);
                json.CopyTo(extra, 4);
            }
            using (var fs = new FileStream(path, FileMode.Create))
            using (var gz = new UnityPackageArchive.GzipWriter(fs, extra))
            {
                if (attestation) TarEntry(gz, ".attestation.json", Encoding.UTF8.GetBytes("{}"));
                Asset(gz, GFolder, "Assets/Pack", 0, folder: true);
                Asset(gz, G1, "Assets/Pack/a.png", 1000);
                Asset(gz, G2, "Assets/Pack/b.mat", 700);
                Asset(gz, GSub, "Assets/Pack/Sub", 0, folder: true);
                Asset(gz, G3, "Assets/Pack/Sub/c.cs", 1500);
                TarEntry(gz, "55555555555555555555555555555555/asset.meta", Encoding.UTF8.GetBytes("orphan"));
                gz.Write(new byte[1024], 0, 1024);
            }
            return path;
        }

        // ─── header metadata ──────────────────────────────────────────

        [Test]
        public void ParseHeaderJson_ReadsProductIdentity()
        {
            var info = UnityPackageArchive.ParseHeaderJson(HeaderJson);
            Assert.AreEqual(113006, info.ProductId);
            Assert.AreEqual("Runtime File Browser", info.Title);
            Assert.AreEqual("1.5.9", info.Version);
            Assert.AreEqual(559577, info.UploadId);
            Assert.AreEqual(779021, info.VersionId);
            Assert.AreEqual("yasirkula", info.PublisherName);
            Assert.AreEqual("Scripting/GUI", info.Category);
            Assert.AreEqual("2019.4.26f1", info.UnityVersion);
            Assert.IsNull(UnityPackageArchive.ParseHeaderJson("[1,2]"));
        }

        [Test]
        public void ParseHeaderJson_FallsBackToLinkId()
        {
            var info = UnityPackageArchive.ParseHeaderJson("{\"link\":{\"id\":\"42\"},\"title\":\"X\"}");
            Assert.AreEqual(42, info.ProductId);
        }

        [Test]
        public void ReadHeaderInfo_FromGzipExtraField_AndNullWithoutIt()
        {
            var withHeader = WritePackage("with.unitypackage");
            var info = UnityPackageArchive.ReadHeaderInfo(withHeader);
            Assert.IsNotNull(info);
            Assert.AreEqual(113006, info.ProductId);

            var plain = WritePackage("plain.unitypackage", headerJson: null);
            Assert.IsNull(UnityPackageArchive.ReadHeaderInfo(plain));

            var notGzip = Path.Combine(_dir, "text.unitypackage");
            File.WriteAllText(notGzip, "hello");
            Assert.IsNull(UnityPackageArchive.ReadHeaderInfo(notGzip));
        }

        // ─── listing ──────────────────────────────────────────────────

        [Test]
        public void Read_ListsEntriesFoldersSizesAndExtras()
        {
            var listing = UnityPackageArchive.Read(WritePackage("p.unitypackage"));
            Assert.AreEqual(5, listing.Entries.Count);
            var a = listing.Entries.Single(e => e.Guid == G1);
            Assert.AreEqual("Assets/Pack/a.png", a.Path, "the pathname's trailing '00' line is not part of the path");
            Assert.AreEqual(1000, a.Size);
            Assert.IsFalse(a.IsFolder);
            Assert.IsTrue(a.HasMeta);
            Assert.IsTrue(listing.Entries.Single(e => e.Guid == GFolder).IsFolder);
            Assert.AreEqual(1, listing.OrphanGuidFolders);
            CollectionAssert.Contains(listing.ExtraEntries, ".attestation.json");
            Assert.IsTrue(listing.HasAttestation);
            Assert.AreEqual(113006, listing.Header.ProductId);
        }

        [Test]
        public void Read_GarbageThrowsFormatOrDataError()
        {
            var bad = Path.Combine(_dir, "bad.unitypackage");
            File.WriteAllBytes(bad, new byte[] { 0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 0, 1, 2, 3 });
            Assert.That(() => UnityPackageArchive.Read(bad), Throws.InstanceOf<Exception>());
        }

        [Test]
        public void Read_MissingEndMarker_IsFlaggedIncomplete()
        {
            var complete = UnityPackageArchive.Read(WritePackage("full.unitypackage"));
            Assert.IsTrue(complete.Complete);

            var cut = Path.Combine(_dir, "cut.unitypackage");
            using (var fs = new FileStream(cut, FileMode.Create))
            using (var gz = new UnityPackageArchive.GzipWriter(fs, null))
                Asset(gz, G1, "Assets/Pack/a.png", 100);
            var listing = UnityPackageArchive.Read(cut);
            Assert.IsFalse(listing.Complete, "no end-of-archive blocks: an interrupted download");
            Assert.AreEqual(1, listing.Entries.Count);
        }

        [Test]
        public void SplitGuidMember_AcceptsGuidFoldersOnly()
        {
            Assert.IsTrue(UnityPackageArchive.SplitGuidMember(G1 + "/asset", out var g, out var leaf));
            Assert.AreEqual(G1, g);
            Assert.AreEqual("asset", leaf);
            Assert.IsTrue(UnityPackageArchive.SplitGuidMember("./" + G1 + "/pathname", out _, out leaf));
            Assert.AreEqual("pathname", leaf);
            Assert.IsFalse(UnityPackageArchive.SplitGuidMember("packagemanagermanifest/asset", out _, out _));
            Assert.IsFalse(UnityPackageArchive.SplitGuidMember(".attestation.json", out _, out _));
            Assert.IsFalse(UnityPackageArchive.SplitGuidMember(G1 + "/", out _, out _));
            Assert.IsFalse(UnityPackageArchive.SplitGuidMember("zz23456789abcdef0123456789abcdef/asset", out _, out _));
        }

        [Test]
        public void ParsePathname_TakesFirstLine()
        {
            Assert.AreEqual("Assets/x y.png", UnityPackageArchive.ParsePathname(Encoding.UTF8.GetBytes("Assets\\x y.png\r\n00")));
            Assert.IsNull(UnityPackageArchive.ParsePathname(Encoding.UTF8.GetBytes("  \n")));
        }

        [Test]
        public void ParseSize_OctalAndBase256()
        {
            var h = new byte[512];
            Encoding.ASCII.GetBytes("00000001750\0").CopyTo(h, 124);
            Assert.AreEqual(1000, UnityPackageArchive.ParseSize(h, 124));
            var b = new byte[512];
            b[124] = 0x80;
            b[131] = 0x02; b[132] = 0x00; b[133] = 0x00; b[134] = 0x00; b[135] = 0x00;
            Assert.AreEqual(0x0200000000L, UnityPackageArchive.ParseSize(b, 124));
            var spaced = new byte[512];
            Encoding.ASCII.GetBytes("     1750 \0").CopyTo(spaced, 124);
            Assert.AreEqual(1000, UnityPackageArchive.ParseSize(spaced, 124));
        }

        // ─── selection / filtered copy ────────────────────────────────

        [Test]
        public void SelectGuids_PrefixesPullInAncestorFolders()
        {
            var entries = UnityPackageArchive.Read(WritePackage("p.unitypackage")).Entries;
            var all = UnityPackageArchive.SelectGuids(entries, null, out var none);
            Assert.AreEqual(5, all.Count);
            Assert.IsEmpty(none);

            var sub = UnityPackageArchive.SelectGuids(entries, new[] { "Assets/Pack/Sub/", "Assets/Nope" }, out var unmatched);
            CollectionAssert.AreEquivalent(new[] { GSub, G3, GFolder }, sub);
            CollectionAssert.AreEqual(new[] { "Assets/Nope" }, unmatched);

            var one = UnityPackageArchive.SelectGuids(entries, new[] { "assets/pack/A.PNG" }, out _);
            CollectionAssert.AreEquivalent(new[] { G1, GFolder }, one, "matching is case-insensitive like asset paths");
        }

        [Test]
        public void PathMatchesPrefix_IsSegmentAware()
        {
            Assert.IsTrue(UnityPackageArchive.PathMatchesPrefix("Assets/Pack/x.png", "Assets/Pack"));
            Assert.IsTrue(UnityPackageArchive.PathMatchesPrefix("Assets/Pack", "Assets/Pack"));
            Assert.IsFalse(UnityPackageArchive.PathMatchesPrefix("Assets/Pack2/x.png", "Assets/Pack"));
            Assert.IsFalse(UnityPackageArchive.PathMatchesPrefix("Assets/Pack/x.png", ""));
        }

        [Test]
        public void WriteFiltered_KeepsSelectionAndHeader_DropsAttestation()
        {
            var src = WritePackage("p.unitypackage");
            var dst = Path.Combine(_dir, "out", "subset.unitypackage");
            var written = UnityPackageArchive.WriteFiltered(src, dst, new[] { G1, GFolder });
            Assert.AreEqual(2, written);
            var listing = UnityPackageArchive.Read(dst);
            CollectionAssert.AreEquivalent(new[] { G1, GFolder }, listing.Entries.Select(e => e.Guid));
            Assert.AreEqual(1000, listing.Entries.Single(e => e.Guid == G1).Size);
            Assert.IsEmpty(listing.ExtraEntries, "a signature attestation no longer matches a subset");
            Assert.IsNotNull(listing.Header);
            Assert.AreEqual(113006, listing.Header.ProductId, "the product metadata travels with the subset");

            // The copy is a valid gzip stream for any reader, too.
            using (var fs = File.OpenRead(dst))
            using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionMode.Decompress))
            using (var ms = new MemoryStream())
            {
                gz.CopyTo(ms);
                Assert.AreEqual(0, ms.Length % 512);
            }
        }

        // ─── cache location / scan ────────────────────────────────────

        [Test]
        public void ResolveLocation_PrefersEditorConfigThenEnvironmentThenDefault()
        {
            var editor = AssetStoreLocal.ResolveLocation("D:\\Cache", "User", "E:/Env", "C:/Users/u/AppData/Roaming/Unity", _ => true);
            Assert.AreEqual("D:/Cache/Asset Store-5.x", editor.PackagesPath);
            Assert.AreEqual("editorConfig", editor.Source);
            Assert.AreEqual("User", editor.EditorConfigSource);
            Assert.IsTrue(editor.Exists);

            var env = AssetStoreLocal.ResolveLocation(null, null, "E:/Env", "C:/Default", _ => false);
            Assert.AreEqual("E:/Env/Asset Store-5.x", env.PackagesPath);
            Assert.AreEqual("environment", env.Source);
            Assert.IsFalse(env.Exists);

            var def = AssetStoreLocal.ResolveLocation("", null, "  ", "C:/Default", _ => true);
            Assert.AreEqual("C:/Default/Asset Store-5.x", def.PackagesPath);
            Assert.AreEqual("platformDefault", def.Source);

            var already = AssetStoreLocal.ResolveLocation("F:/X/Asset Store-5.x/", null, null, null, _ => true);
            Assert.AreEqual("F:/X/Asset Store-5.x/", already.PackagesPath.EndsWith("/") ? already.PackagesPath : already.PackagesPath + "/");
        }

        [Test]
        public void PlatformDefaultRoot_PerOs()
        {
            Func<string, string> env = k => k == "APPDATA" ? "C:\\Users\\u\\AppData\\Roaming" : null;
            Assert.AreEqual(Path.Combine("C:\\Users\\u\\AppData\\Roaming", "Unity"), AssetStoreLocal.PlatformDefaultRoot("windows", env, "C:\\Users\\u"));
            Assert.AreEqual(Path.Combine("/Users/u", "Library", "Unity"), AssetStoreLocal.PlatformDefaultRoot("osx", _ => null, "/Users/u"));
            Assert.AreEqual(Path.Combine("/home/u", ".local", "share", "unity3d"), AssetStoreLocal.PlatformDefaultRoot("linux", _ => null, "/home/u"));
            Assert.AreEqual(Path.Combine("/data", "unity3d"), AssetStoreLocal.PlatformDefaultRoot("linux", k => k == "XDG_DATA_HOME" ? "/data" : null, "/home/u"));
        }

        [Test]
        public void SplitRelativePath_NestedAndLegacyCategories()
        {
            AssetStoreLocal.SplitRelativePath("Hovl Studio/Particle Systems/Magic/Orbs.unitypackage", out var pub, out var cat, out var name);
            Assert.AreEqual("Hovl Studio", pub);
            Assert.AreEqual("Particle Systems/Magic", cat);
            Assert.AreEqual("Orbs", name);
            AssetStoreLocal.SplitRelativePath("Hovl Studio/Particle SystemsMagic/Orbs.unitypackage", out _, out cat, out _);
            Assert.AreEqual("Particle SystemsMagic", cat);
            AssetStoreLocal.SplitRelativePath("Loose.unitypackage", out pub, out cat, out name);
            Assert.AreEqual("", pub);
            Assert.AreEqual("Loose", name);
        }

        [Test]
        public void Scan_UsesHeaderMetadataAndIgnoresPartialFiles()
        {
            var cache = Path.Combine(_dir, "Asset Store-5.x");
            var pkg = WritePackage(Path.Combine("Asset Store-5.x", "yasirkula", "ScriptingGUI", "Runtime File Browser.unitypackage"));
            WritePackage(Path.Combine("Asset Store-5.x", "Local Pub", "Tools", "NoMeta.unitypackage"), headerJson: null);
            File.WriteAllText(Path.Combine(cache, "Local Pub", "Tools", "Partial.unitypackage.tmp"), "x");
            var list = AssetStoreLocal.Scan(cache);
            Assert.AreEqual(2, list.Count);
            var withMeta = list.Single(p => p.ProductId == 113006);
            Assert.AreEqual("Runtime File Browser", withMeta.Name);
            Assert.AreEqual("Scripting/GUI", withMeta.Category, "header category beats the flattened folder name");
            Assert.AreEqual(new FileInfo(pkg).Length, withMeta.Size);
            var noMeta = list.Single(p => p.ProductId == 0);
            Assert.AreEqual("NoMeta", noMeta.Name);
            Assert.AreEqual("Local Pub", noMeta.Publisher);
            Assert.AreEqual("Tools", noMeta.Category);
            Assert.IsTrue(AssetStoreLocal.Matches(withMeta, "runtime yasir"));
            Assert.IsFalse(AssetStoreLocal.Matches(withMeta, "runtime nope"));
            Assert.IsEmpty(AssetStoreLocal.Scan(Path.Combine(_dir, "missing")));
        }

        [Test]
        public void ListCached_ReportsCacheAndPages()
        {
            WritePackage(Path.Combine("Asset Store-5.x", "Pub", "Cat", "A.unitypackage"), headerJson: null);
            WritePackage(Path.Combine("Asset Store-5.x", "Pub", "Cat", "B.unitypackage"), headerJson: null);
            PointCacheAt(Path.Combine(_dir, "Asset Store-5.x"));
            var r = (Dictionary<string, object>)AssetStoreTools.ManageAssetStore(new Dictionary<string, object> { { "action", "list_cached" }, { "limit", 1L } });
            Assert.AreEqual(2L, r["total"]);
            Assert.AreEqual(1L, r["count"]);
            Assert.AreEqual(1L, r["nextOffset"]);
            var cache = (Dictionary<string, object>)r["cache"];
            Assert.AreEqual(2L, cache["packages"]);
            Assert.AreEqual("A", ((Dictionary<string, object>)((List<object>)r["packages"])[0])["name"]);
        }

        // ─── conflict preview / import decision ───────────────────────

        private static List<EntryAssessment> AssessSample(string root = "Assets")
        {
            var entries = new List<UnityPackageEntry>
            {
                new UnityPackageEntry { Guid = GFolder, Path = "Assets/Pack" },
                new UnityPackageEntry { Guid = G1, Path = "Assets/Pack/a.png", HasAsset = true, Size = 10 },
                new UnityPackageEntry { Guid = G2, Path = "Assets/Pack/b.mat", HasAsset = true, Size = 20 },
                new UnityPackageEntry { Guid = G3, Path = "Assets/Pack/c.cs", HasAsset = true, Size = 30 },
                new UnityPackageEntry { Guid = GSub, Path = "Assets/Pack/new.png", HasAsset = true, Size = 40 },
                new UnityPackageEntry { Guid = "66666666666666666666666666666666", Path = "ProjectSettings/TagManager.asset", HasAsset = true, Size = 50 },
            };
            var guidToPath = new Dictionary<string, string>
            {
                { GFolder, "Assets/Pack" },
                { G1, "Assets/Pack/a.png" },     // same place → update
                { G2, "Assets/Elsewhere/b.mat" } // moved
            };
            var pathToGuid = new Dictionary<string, string>
            {
                { "Assets/Pack", GFolder },
                { "Assets/Pack/a.png", G1 },
                { "Assets/Pack/c.cs", "77777777777777777777777777777777" } // another asset sits there
            };
            return AssetStoreLocal.Assess(entries, g => guidToPath.TryGetValue(g, out var p) ? p : "", p => pathToGuid.TryGetValue(p, out var g) ? g : "", root);
        }

        [Test]
        public void Assess_ClassifiesEveryCollisionKind()
        {
            var a = AssessSample().ToDictionary(x => x.Entry.Path);
            Assert.AreEqual(ImportConflict.FolderExists, a["Assets/Pack"].Kind);
            Assert.AreEqual(ImportConflict.Update, a["Assets/Pack/a.png"].Kind);
            Assert.AreEqual(ImportConflict.Moved, a["Assets/Pack/b.mat"].Kind);
            Assert.AreEqual("Assets/Elsewhere/b.mat", a["Assets/Pack/b.mat"].ExistingPath);
            Assert.AreEqual(ImportConflict.PathTaken, a["Assets/Pack/c.cs"].Kind);
            Assert.AreEqual("77777777777777777777777777777777", a["Assets/Pack/c.cs"].ExistingGuid);
            Assert.AreEqual(ImportConflict.New, a["Assets/Pack/new.png"].Kind);
            Assert.IsTrue(a["ProjectSettings/TagManager.asset"].OutsideAssets);
            Assert.IsTrue(a["ProjectSettings/TagManager.asset"].OutsideAuthoringRoot);
            Assert.IsFalse(a["Assets/Pack/new.png"].OutsideAuthoringRoot);

            var summary = AssetStoreLocal.Summarize(AssessSample());
            Assert.AreEqual(5L, summary["assets"]);
            Assert.AreEqual(1L, summary["folders"]);
            Assert.AreEqual(3L, summary["blockingConflicts"]);
            Assert.AreEqual(1L, summary["scripts"]);
            Assert.AreEqual(1L, summary["outsideAssets"]);
            CollectionAssert.AreEqual(new object[] { "Assets/Pack", "ProjectSettings/TagManager.asset" }, (List<object>)summary["roots"]);
        }

        [Test]
        public void Assess_AuthoringRootAllowsAncestorFolders()
        {
            var a = AssessSample("Assets/Pack").ToDictionary(x => x.Entry.Path);
            Assert.IsFalse(a["Assets/Pack"].OutsideAuthoringRoot);
            Assert.IsFalse(a["Assets/Pack/a.png"].OutsideAuthoringRoot);
            var deeper = AssessSample("Assets/Pack/Deeper").ToDictionary(x => x.Entry.Path);
            Assert.IsFalse(deeper["Assets/Pack"].OutsideAuthoringRoot, "a folder above the root is needed to reach it");
            Assert.IsTrue(deeper["Assets/Pack/a.png"].OutsideAuthoringRoot);
        }

        [Test]
        public void DecideImport_PoliciesSplitImportSkipAndOverwrite()
        {
            var assessed = AssessSample().Where(x => !x.OutsideAssets).ToList();
            var all = new HashSet<string>(assessed.Select(x => x.Entry.Guid));

            var undecided = AssetStoreTools.DecideImport(assessed, all, null);
            Assert.AreEqual(3, undecided.Conflicts.Count);
            Assert.AreEqual(3, undecided.Overwritten.Count);
            Assert.IsFalse(undecided.Partial);

            var skip = AssetStoreTools.DecideImport(assessed, all, "skip");
            CollectionAssert.AreEquivalent(new[] { "Assets/Pack/new.png" }, skip.Import.Select(x => x.Entry.Path));
            Assert.AreEqual(3, skip.Skipped.Count);
            Assert.AreEqual(0, skip.Overwritten.Count);
            Assert.IsTrue(skip.Partial);

            var overwrite = AssetStoreTools.DecideImport(assessed, all, "overwrite");
            Assert.AreEqual(assessed.Count, overwrite.Import.Count);
            Assert.AreEqual(3, overwrite.Overwritten.Count);
            Assert.IsFalse(overwrite.Partial);

            var subset = AssetStoreTools.DecideImport(assessed, new HashSet<string> { GSub, GFolder }, null);
            Assert.IsEmpty(subset.Conflicts);
            Assert.IsTrue(subset.Partial);
        }

        // ─── resumed import (after the import's own domain reload) ────

        private static AssetStoreTools.ImportPlanRecord RoundTrip(AssetStoreTools.ImportPlanRecord r) =>
            AssetStoreTools.ImportPlanRecord.TryParse(r.Encode());

        [Test]
        public void RebuildResumedDecision_FromTheStoredPlan_KeepsSkippedAndOverwritten()
        {
            var before = AssessSample().Where(x => !x.OutsideAssets).ToList();
            var all = new HashSet<string>(before.Select(x => x.Entry.Guid));
            var skipPlan = RoundTrip(AssetStoreTools.ImportPlanRecord.From(AssetStoreTools.DecideImport(before, all, "skip"), "skip"));
            Assert.AreEqual("skip", skipPlan.Policy);

            // After the import every selected GUID sits at its package path, so the fresh assessment no longer shows the collisions.
            var after = AssessSample().Where(x => !x.OutsideAssets).ToList();
            foreach (var a in after) { a.Kind = a.Entry.IsFolder ? ImportConflict.FolderExists : ImportConflict.Update; a.ExistingGuid = null; }

            var skip = AssetStoreTools.RebuildResumedDecision(after, all, skipPlan);
            CollectionAssert.AreEquivalent(new[] { "Assets/Pack/new.png" }, skip.Import.Select(x => x.Entry.Path));
            Assert.AreEqual(3, skip.Skipped.Count, "the skip count comes from the plan, not from presence");
            Assert.IsEmpty(skip.Overwritten);
            Assert.IsTrue(skip.Partial);

            var overwritePlan = RoundTrip(AssetStoreTools.ImportPlanRecord.From(AssetStoreTools.DecideImport(before, all, "overwrite"), "overwrite"));
            var overwrite = AssetStoreTools.RebuildResumedDecision(after, all, overwritePlan);
            Assert.AreEqual(before.Count, overwrite.Import.Count);
            Assert.AreEqual(3, overwrite.Overwritten.Count);
            var taken = overwrite.Overwritten.Single(x => x.Entry.Path == "Assets/Pack/c.cs");
            Assert.AreEqual(ImportConflict.PathTaken, taken.Kind, "the pre-import collision is kept for pathTakenOutcome");
            Assert.AreEqual("77777777777777777777777777777777", taken.ExistingGuid);
        }

        [Test]
        public void RebuildResumedDecision_WithoutAPlan_IsPresenceOnly()
        {
            var assessed = AssessSample().Where(x => !x.OutsideAssets).ToList();
            var all = new HashSet<string>(assessed.Select(x => x.Entry.Guid));
            var d = AssetStoreTools.RebuildResumedDecision(assessed, all, null);
            Assert.AreEqual(assessed.Count, d.Import.Count);
            Assert.IsEmpty(d.Skipped);
            Assert.IsEmpty(d.Overwritten);
        }

        [Test]
        public void ImportPlanRecord_UnreadableData_IsNull()
        {
            Assert.IsNull(AssetStoreTools.ImportPlanRecord.TryParse(null));
            Assert.IsNull(AssetStoreTools.ImportPlanRecord.TryParse(""));
            Assert.IsNull(AssetStoreTools.ImportPlanRecord.TryParse("{}"));
            Assert.IsNull(AssetStoreTools.ImportPlanRecord.TryParse("not json"));
        }

        private const string ResumeRoot = "Assets/__UnityMcpTests/StoreResume";
        private static readonly string GResumeFolder = "5eed".PadRight(31, '0') + "1";
        private static readonly string GResumeNew = "5eed".PadRight(31, '0') + "2";
        private static readonly string GResumeUpdate = "5eed".PadRight(31, '0') + "3";
        private Func<string, string> _ledgerGet;
        private Action<string, string> _ledgerSet;
        private Action<string> _ledgerErase;
        private Dictionary<string, string> _ledger;

        /// <summary>
        /// The project as the resumed call finds it: 'b.txt' (the package's GUID at its path) existed
        /// before and was skipped, 'a.txt' is the entry the import just added. Returns the package.
        /// </summary>
        private string ArrangeResumedImport()
        {
            void WriteAsset(string path, string guid)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "x");
                File.WriteAllText(path + ".meta", "fileFormatVersion: 2\nguid: " + guid + "\n");
            }
            WriteAsset(ResumeRoot + "/a.txt", GResumeNew);
            WriteAsset(ResumeRoot + "/b.txt", GResumeUpdate);
            UnityEditor.AssetDatabase.Refresh(UnityEditor.ImportAssetOptions.ForceSynchronousImport);
            Assert.AreEqual(ResumeRoot + "/b.txt", UnityEditor.AssetDatabase.GUIDToAssetPath(GResumeUpdate));

            var pkg = Path.Combine(_dir, "resumed.unitypackage");
            using (var fs = new FileStream(pkg, FileMode.Create))
            using (var gz = new UnityPackageArchive.GzipWriter(fs, null))
            {
                Asset(gz, GResumeFolder, ResumeRoot, 0, folder: true);
                Asset(gz, GResumeNew, ResumeRoot + "/a.txt", 1);
                Asset(gz, GResumeUpdate, ResumeRoot + "/b.txt", 1);
                gz.Write(new byte[1024], 0, 1024);
            }

            _ledgerGet = ExecutionLedger.Get;
            _ledgerSet = ExecutionLedger.Set;
            _ledgerErase = ExecutionLedger.Erase;
            _ledger = new Dictionary<string, string>();
            ExecutionLedger.Get = k => _ledger.TryGetValue(k, out var v) ? v : null;
            ExecutionLedger.Set = (k, v) => _ledger[k] = v;
            ExecutionLedger.Erase = k => _ledger.Remove(k);
            return pkg;
        }

        private void CleanUpResumedImport()
        {
            if (_ledger == null) return;
            ExecutionLedger.Get = _ledgerGet;
            ExecutionLedger.Set = _ledgerSet;
            ExecutionLedger.Erase = _ledgerErase;
            _ledger = null;
            UnityEditor.AssetDatabase.DeleteAsset(ResumeRoot);
            if (UnityEditor.AssetDatabase.IsValidFolder("Assets/__UnityMcpTests") && UnityEditor.AssetDatabase.FindAssets("", new[] { "Assets/__UnityMcpTests" }).Length == 0)
                UnityEditor.AssetDatabase.DeleteAsset("Assets/__UnityMcpTests");
        }

        /// <summary>Runs import as the re-send of a call whose ledger says the import already started.</summary>
        private static Task<object> ResumedImport(string pkg)
        {
            var record = new ExecutionLedger.Record { StartedUtc = DateTime.UtcNow.AddSeconds(-30), Tool = "manage_asset_store", Signature = "sig", Note = "import=started" };
            using (ExecutionLedger.Enter("req-resume", record))
                return (Task<object>)AssetStoreTools.ManageAssetStore(new Dictionary<string, object> { { "action", "import" }, { "packagePath", pkg }, { "conflictPolicy", "skip" } });
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Import_ResumedAfterReload_ReportsThePlannedSkips()
        {
            var pkg = ArrangeResumedImport();
            var plan = new AssetStoreTools.ImportPlanRecord { Policy = "skip", Partial = true };
            plan.Import.Add(GResumeNew);
            plan.Skip.Add(GResumeUpdate);
            _ledger[ExecutionLedger.KeyPrefix + "req-resume" + ExecutionLedger.AttachmentSuffix] = plan.Encode();
            return Await(ResumedImport(pkg), r =>
            {
                Assert.IsFalse(r.ContainsKey("error"), r.ContainsKey("error") ? (string)r["error"] : "");
                Assert.AreEqual(true, r["resumedAfterDomainReload"]);
                Assert.AreEqual("preflight-plan", r["countsSource"]);
                Assert.AreEqual(1L, r["expectedAssets"]);
                Assert.AreEqual(1L, r["importedAssets"]);
                Assert.AreEqual(1L, r["skippedConflicts"], "the pre-existing entry was skipped, not imported");
                Assert.AreEqual(0L, r["overwritten"]);
                Assert.IsTrue(_ledger.ContainsKey(ExecutionLedger.KeyPrefix + "req-resume" + ExecutionLedger.AttachmentSuffix), "the plan stays for a second reload");
            });
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Import_ResumedWithoutAPlan_ReportsCountsAsUnavailable()
        {
            var pkg = ArrangeResumedImport();
            return Await(ResumedImport(pkg), r =>
            {
                Assert.IsFalse(r.ContainsKey("error"), r.ContainsKey("error") ? (string)r["error"] : "");
                Assert.AreEqual("presence-only", r["countsSource"]);
                Assert.IsNull(r["skippedConflicts"], "unknown, never 0");
                Assert.IsNull(r["overwritten"]);
                CollectionAssert.AreEquivalent(new object[] { "importedAssets", "skippedConflicts", "overwritten" }, (List<object>)r["countsUnavailable"]);
                Assert.AreEqual(2L, r["presentAssets"]);
                Assert.AreEqual(2L, r["selectedAssets"]);
                Assert.IsFalse(r.ContainsKey("importedAssets"));
            });
        }

        // ─── account / downloads (fake) ───────────────────────────────

        private sealed class FakeAccount : IAssetStoreAccount
        {
            public string Unavailable;
            public List<string> Missing = new List<string>();
            public bool LoggedIn = true;
            public bool Downloadable = true;
            public OwnedAssetPage Page = new OwnedAssetPage();
            public AssetStoreProductDetails Details;
            public AssetStoreDownloadSnapshot Op;
            public List<long> Started = new List<long>();
            public List<long> Aborted = new List<long>();
            public long[] LastProductIdFilter;
            public string StartError;

            public string UnavailableReason => Unavailable;
            public IReadOnlyList<string> MissingMembers => Missing;
            public bool CanDownload => Downloadable;
            public bool IsLoggedIn => LoggedIn;
            public bool IsUserInfoReady => LoggedIn;

            public void GetOwnedAssets(string search, int startIndex, int limit, long[] productIds, Action<OwnedAssetPage> ok, Action<string> fail)
            {
                LastProductIdFilter = productIds;
                if (productIds != null)
                {
                    var filtered = new OwnedAssetPage();
                    filtered.Items.AddRange(Page.Items.Where(i => productIds.Contains(i.ProductId)));
                    filtered.Total = filtered.Items.Count;
                    ok(filtered);
                    return;
                }
                ok(Page);
            }

            public void GetProductDetails(long productId, Action<AssetStoreProductDetails> ok, Action<string> fail)
            {
                if (Details == null || Details.ProductId != productId) fail("Product not found (AssetStoreRestApiError)");
                else ok(Details);
            }

            public bool StartDownload(long productId, out string error)
            {
                error = StartError;
                if (StartError != null) return false;
                Started.Add(productId);
                Op = new AssetStoreDownloadSnapshot { ProductId = productId, State = "Connecting", InProgress = true };
                return true;
            }

            public AssetStoreDownloadSnapshot GetDownload(long productId) => Op != null && Op.ProductId == productId ? Op : null;
            public List<AssetStoreDownloadSnapshot> ListDownloads() => Op == null ? new List<AssetStoreDownloadSnapshot>() : new List<AssetStoreDownloadSnapshot> { Op };
            public bool AbortDownload(long productId, out string error) { error = null; Aborted.Add(productId); Op.State = "Aborted"; Op.InProgress = false; return true; }
            public string LastDownloadError(long productId) => null;
        }

        private void PointCacheAt(string packagesPath)
        {
            AssetStoreTools.CacheLocation = () => AssetStoreLocal.ResolveLocation(packagesPath, "Default", null, null, Directory.Exists);
        }

        private static Dictionary<string, object> Call(Dictionary<string, object> args)
        {
            var r = AssetStoreTools.ManageAssetStore(args);
            if (r is Task<object> t)
            {
                Assert.IsTrue(t.IsCompleted, "with a synchronous fake the async action completes inline");
                r = t.Result;
            }
            return (Dictionary<string, object>)r;
        }

        // The fake store offers a 2020.3 build and a larger Unity 6 build.
#if UNITY_6000_0_OR_NEWER
        private const long ExpectedProductDownloadSize = 7_000_000L;
#else
        private const long ExpectedProductDownloadSize = 6_000_000L;
#endif

        private static AssetStoreProductDetails Product(long id) => new AssetStoreProductDetails
        {
            ProductId = id,
            DisplayName = "Glowing orbs pack",
            PublisherName = "Hovl Studio",
            Version = "4.1",
            Sizes = new List<AssetStoreSizeInfo>
            {
                new AssetStoreSizeInfo { SupportedUnityVersion = "2020.3.11", DownloadSize = 6_000_000, AssetCount = 100 },
                new AssetStoreSizeInfo { SupportedUnityVersion = "6000.0.0", DownloadSize = 7_000_000, AssetCount = 120 },
            }
        };

        [Test]
        public void AccountActions_NotSignedIn_AnswerNotSignedIn()
        {
            AssetStoreTools.Account = new FakeAccount { LoggedIn = false };
            var launchedThroughHub = AssetStoreTools.s_LaunchedThroughHub;
            AssetStoreTools.s_LaunchedThroughHub = true;
            try
            {
                foreach (var action in new[] { "search_owned", "details", "download" })
                {
                    var r = Call(new Dictionary<string, object> { { "action", action }, { "productId", 5L } });
                    Assert.AreEqual("NOT_SIGNED_IN", r["code"], action);
                    Assert.AreEqual(false, r["isUserLoggedIn"]);
                    StringAssert.Contains("Ask the user to sign in", (string)r["suggestion"]);
                    StringAssert.Contains("never ask for or type their password", (string)r["suggestion"]);
                    Assert.AreEqual("sign_in", r["userAction"]);
                    StringAssert.Contains("Please sign in to your Unity account", (string)r["askUser"]);
                    Assert.AreEqual(false, r["retryable"], "only the user can make it succeed");
                }
                var account = (Dictionary<string, object>)Call(new Dictionary<string, object> { { "action", "status" } })["account"];
                Assert.AreEqual(false, account["isUserLoggedIn"]);
                Assert.AreEqual("sign_in", account["userAction"]);
            }
            finally { AssetStoreTools.s_LaunchedThroughHub = launchedThroughHub; }
        }

        [Test]
        public void Import_ResumesAfterItsOwnReload_DownloadDoesNot()
        {
            // An import whose scripts compile reloads the domain before it answers; its re-send
            // reports the project state. A download re-sent after a reload must not start twice.
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("manage_asset_store", new Dictionary<string, object> { { "action", "import" } }));
            Assert.IsTrue(ToolRegistry.ResumesAfterReload("manage_asset_store", new Dictionary<string, object> { { "action", "inspect" } }));
            Assert.IsFalse(ToolRegistry.ResumesAfterReload("manage_asset_store", new Dictionary<string, object> { { "action", "download" } }));
            Assert.IsFalse(ToolRegistry.ResumesAfterReload("manage_asset_store", new Dictionary<string, object> { { "action", "download_cancel" } }));
        }

        [Test]
        public void AccountActions_EditorStartedWithoutHub_AsksToReopenThroughHub()
        {
            AssetStoreTools.Account = new FakeAccount { LoggedIn = false };
            var launchedThroughHub = AssetStoreTools.s_LaunchedThroughHub;
            AssetStoreTools.s_LaunchedThroughHub = false;
            try
            {
                var r = Call(new Dictionary<string, object> { { "action", "search_owned" } });
                Assert.AreEqual("NOT_SIGNED_IN", r["code"]);
                Assert.AreEqual("start_unity_hub", r["userAction"]);
                Assert.AreEqual(false, r["launchedThroughHub"]);
                StringAssert.Contains("started without Unity Hub", (string)r["askUser"]);
                StringAssert.Contains("unity_open_project", (string)r["suggestion"]);
            }
            finally { AssetStoreTools.s_LaunchedThroughHub = launchedThroughHub; }
            Assert.IsTrue(AssetStoreTools.LaunchedThroughHub(new[] { "Unity.exe", "-projectPath", "p", "-useHub", "-hubIPC" }));
            Assert.IsFalse(AssetStoreTools.LaunchedThroughHub(new[] { "Unity.exe", "-projectPath", "p" }));
        }

        [Test]
        public void AccountActions_MissingInternals_AnswerNotSupported_LocalStillWorks()
        {
            AssetStoreTools.Account = new FakeAccount { Unavailable = "missing internals", Missing = { "IAssetStoreRestAPI" } };
            var r = Call(new Dictionary<string, object> { { "action", "search_owned" } });
            Assert.AreEqual("NOT_SUPPORTED", r["code"]);
            CollectionAssert.Contains((List<object>)r["missing"], "IAssetStoreRestAPI");

            PointCacheAt(Path.Combine(_dir, "nothing-here"));
            var status = Call(new Dictionary<string, object> { { "action", "status" } });
            var account = (Dictionary<string, object>)status["account"];
            Assert.AreEqual(false, account["available"]);
            var local = Call(new Dictionary<string, object> { { "action", "list_cached" } });
            Assert.AreEqual(0L, local["total"]);
            Assert.IsTrue(local.ContainsKey("note"));
        }

        [Test]
        public void SearchOwned_MarksCachedProducts()
        {
            WritePackage(Path.Combine("Asset Store-5.x", "yasirkula", "Scripting", "GUI", "Runtime File Browser.unitypackage"));
            PointCacheAt(Path.Combine(_dir, "Asset Store-5.x"));
            var fake = new FakeAccount();
            fake.Page.Total = 3;
            fake.Page.Items.Add(new OwnedAssetInfo { ProductId = 113006, DisplayName = "Runtime File Browser", PurchasedTime = "2023-02-01" });
            fake.Page.Items.Add(new OwnedAssetInfo { ProductId = 87648, DisplayName = "Glowing orbs pack", Tags = { "vfx" } });
            AssetStoreTools.Account = fake;
            var r = Call(new Dictionary<string, object> { { "action", "search_owned" }, { "query", "orbs" } });
            Assert.AreEqual(3L, r["total"]);
            Assert.AreEqual(2L, r["nextOffset"]);
            var items = ((List<object>)r["items"]).Cast<Dictionary<string, object>>().ToList();
            Assert.IsNotNull(items[0]["cached"]);
            Assert.AreEqual("1.5.9", ((Dictionary<string, object>)items[0]["cached"])["version"]);
            Assert.IsNull(items[1]["cached"]);
            CollectionAssert.AreEqual(new object[] { "vfx" }, (List<object>)items[1]["tags"]);
        }

        [Test]
        public void Details_ReportsOwnershipSizeAndUpdate()
        {
            WritePackage(Path.Combine("Asset Store-5.x", "yasirkula", "Scripting", "GUI", "Runtime File Browser.unitypackage"));
            PointCacheAt(Path.Combine(_dir, "Asset Store-5.x"));
            var fake = new FakeAccount { Details = Product(113006) };
            fake.Page.Items.Add(new OwnedAssetInfo { ProductId = 113006 });
            AssetStoreTools.Account = fake;
            var r = Call(new Dictionary<string, object> { { "action", "details" }, { "productId", 113006L } });
            Assert.AreEqual(true, r["owned"]);
            CollectionAssert.AreEqual(new[] { 113006L }, fake.LastProductIdFilter);
            Assert.AreEqual(ExpectedProductDownloadSize, r["downloadSize"], "the size built for the newest Unity version not above this editor");
            Assert.AreEqual(true, r["updateAvailable"], "cached 1.5.9 vs store 4.1");

            fake.Page.Items.Clear();
            Assert.AreEqual(false, Call(new Dictionary<string, object> { { "action", "details" }, { "productId", 113006L } })["owned"]);

            var missing = Call(new Dictionary<string, object> { { "action", "details" }, { "productId", 9L } });
            Assert.AreEqual("TOOL_ERROR", missing["code"]);
            StringAssert.Contains("Product not found", (string)missing["error"]);
        }

        [Test]
        public void Download_RequiresConfirm_DryRunShowsSize_ThenStartsAndPolls()
        {
            PointCacheAt(Path.Combine(_dir, "Asset Store-5.x"));
            var fake = new FakeAccount { Details = Product(87648) };
            AssetStoreTools.Account = fake;

            var refused = Call(new Dictionary<string, object> { { "action", "download" }, { "productId", 87648L } });
            Assert.AreEqual("CONFIRM_REQUIRED", refused["code"]);
            Assert.IsEmpty(fake.Started);

            var dry = Call(new Dictionary<string, object> { { "action", "download" }, { "productId", 87648L }, { "dryRun", true }, { "confirm", true } });
            Assert.AreEqual(true, dry["dryRun"]);
            Assert.AreEqual(ExpectedProductDownloadSize, dry["downloadSize"]);
            StringAssert.Contains("Glowing orbs pack", (string)dry["would"]);
            Assert.IsEmpty(fake.Started);

            var started = Call(new Dictionary<string, object> { { "action", "download" }, { "productId", 87648L }, { "confirm", true } });
            Assert.AreEqual(true, started["started"]);
            Assert.AreEqual(ExpectedProductDownloadSize, started["downloadSize"]);
            CollectionAssert.AreEqual(new[] { 87648L }, fake.Started);
            Assert.AreEqual("Connecting", ((Dictionary<string, object>)started["status"])["state"]);

            var again = Call(new Dictionary<string, object> { { "action", "download" }, { "productId", 87648L }, { "confirm", true } });
            Assert.AreEqual(true, again["alreadyRunning"]);
            Assert.AreEqual(1, fake.Started.Count);

            fake.Op.State = "Downloading";
            fake.Op.Progress = 0.5f;
            fake.Op.DownloadedBytes = ExpectedProductDownloadSize / 2;
            fake.Op.TotalBytes = ExpectedProductDownloadSize;
            var status = Call(new Dictionary<string, object> { { "action", "download_status" }, { "productId", 87648L } });
            Assert.AreEqual("Downloading", status["state"]);
            Assert.AreEqual(0.5, (double)status["progress"], 1e-6);
            Assert.AreEqual(ExpectedProductDownloadSize, status["totalBytes"]);

            var all = Call(new Dictionary<string, object> { { "action", "download_status" } });
            Assert.AreEqual(1, ((List<object>)all["downloads"]).Count);

            var cancel = Call(new Dictionary<string, object> { { "action", "download_cancel" }, { "productId", 87648L } });
            Assert.AreEqual(true, cancel["aborted"]);
            CollectionAssert.AreEqual(new[] { 87648L }, fake.Aborted);
            var cancelAgain = Call(new Dictionary<string, object> { { "action", "download_cancel" }, { "productId", 87648L } });
            Assert.AreEqual(false, cancelAgain["aborted"]);
        }

        [Test]
        public void Download_StartRefusal_IsReported()
        {
            PointCacheAt(Path.Combine(_dir, "Asset Store-5.x"));
            AssetStoreTools.Account = new FakeAccount { Details = Product(1), StartError = "You need to accept Asset Store Terms of Service" };
            var r = Call(new Dictionary<string, object> { { "action", "download" }, { "productId", 1L }, { "confirm", true } });
            Assert.AreEqual("TOOL_ERROR", r["code"]);
            StringAssert.Contains("Terms of Service", (string)r["error"]);
        }

        [Test]
        public void DownloadStatus_WithoutOperation_FallsBackToCache()
        {
            var cache = new Dictionary<long, CachedAssetStorePackage>
            {
                { 5, new CachedAssetStorePackage { FullPath = "C:/c/x.unitypackage", Size = 2048, Header = new UnityPackageHeaderInfo { ProductId = 5, Version = "2.0" } } }
            };
            var cached = AssetStoreTools.DownloadStatusFor(5, null, null, cache);
            Assert.AreEqual("None", cached["state"]);
            Assert.AreEqual("2.0", ((Dictionary<string, object>)cached["cached"])["version"]);
            StringAssert.Contains("in the cache", (string)cached["note"]);

            var failed = AssetStoreTools.DownloadStatusFor(6, null, "Terms not accepted", cache);
            Assert.AreEqual("Terms not accepted", failed["lastError"]);
            Assert.IsFalse(failed.ContainsKey("cached"));

            var pct = AssetStoreTools.DownloadDict(new AssetStoreDownloadSnapshot { ProductId = 1, State = "Downloading", Progress = 40f, InProgress = true });
            Assert.AreEqual(0.4, (double)pct["progress"], 1e-6, "a 0–100 percentage is normalized");
        }

        [Test]
        public void PickSize_AndStripHtml()
        {
            var sizes = Product(1).Sizes;
            Assert.AreEqual(6_000_000UL, AssetStoreTools.PickSize(sizes, "2022.3.10f1").DownloadSize);
            Assert.AreEqual(7_000_000UL, AssetStoreTools.PickSize(sizes, "6000.6.4f1").DownloadSize);
            Assert.AreEqual(7_000_000UL, AssetStoreTools.PickSize(sizes, "2019.4.0f1").DownloadSize, "an editor older than every build → the newest build");
            Assert.IsNull(AssetStoreTools.PickSize(new List<AssetStoreSizeInfo>(), "6000.0.1f1"));
            Assert.AreEqual("A & B\nC", AssetStoreTools.StripHtml("<p><strong>A &amp; B</strong></p><p>C</p>"));
        }

        [Test]
        public void TrustPrompt_ExpectedOnlyForUnsignedImportsInAnInteractiveTrustCheckingEditor()
        {
            Assert.AreEqual("expected", AssetStoreTools.TrustPromptFor(trustWindowExists: true, batchMode: false, validationDisabled: false, signed: false));
            Assert.AreEqual("possible", AssetStoreTools.TrustPromptFor(true, false, false, signed: true));
            Assert.AreEqual("none", AssetStoreTools.TrustPromptFor(trustWindowExists: false, false, false, false), "Unity 6.0–6.5: no trust window");
            Assert.AreEqual("none", AssetStoreTools.TrustPromptFor(true, batchMode: true, false, false), "batch mode logs the signature status and proceeds");
            Assert.AreEqual("none", AssetStoreTools.TrustPromptFor(true, false, validationDisabled: true, false));
        }

        [Test]
        public void ImportAndInspect_RequireAPackage()
        {
            PointCacheAt(Path.Combine(_dir, "Asset Store-5.x"));
            var r = Call(new Dictionary<string, object> { { "action", "inspect" } });
            Assert.AreEqual("INVALID_ARGS", r["code"]);
            var notCached = Call(new Dictionary<string, object> { { "action", "import" }, { "productId", 999L } });
            Assert.AreEqual("OBJECT_NOT_FOUND", notCached["code"]);
            var notPkg = Path.Combine(_dir, "readme.txt");
            File.WriteAllText(notPkg, "x");
            Assert.AreEqual("INVALID_ARGS", Call(new Dictionary<string, object> { { "action", "inspect" }, { "packagePath", notPkg } })["code"]);
        }

        // ─── inspect / import through the tool (worker-thread read) ───

        private static IEnumerator<object> Await(Task<object> task, Action<Dictionary<string, object>> then)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!task.IsCompleted && DateTime.UtcNow < deadline) yield return null;
            Assert.IsTrue(task.IsCompleted, "the tool call did not finish");
            then((Dictionary<string, object>)task.Result);
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Inspect_SyntheticPackage_ListsEntriesAndSignature()
        {
            var pkg = WritePackage("inspect.unitypackage");
            var task = (Task<object>)AssetStoreTools.ManageAssetStore(new Dictionary<string, object> { { "action", "inspect" }, { "packagePath", pkg }, { "onlyPaths", new List<object> { "Assets/Pack/Sub" } } });
            return Await(task, r =>
            {
                Assert.IsFalse(r.ContainsKey("error"), r.ContainsKey("error") ? (string)r["error"] : "");
                var summary = (Dictionary<string, object>)r["summary"];
                Assert.AreEqual(3L, summary["assets"]);
                Assert.AreEqual(2L, summary["folders"]);
                Assert.AreEqual(true, r["signed"]);
                Assert.AreEqual(113006L, ((Dictionary<string, object>)r["package"])["productId"]);
                var paths = ((List<object>)r["entries"]).Cast<Dictionary<string, object>>().Select(e => (string)e["path"]).ToList();
                CollectionAssert.AreEqual(paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(), paths, "entries are sorted by path");
                var selection = (Dictionary<string, object>)r["selection"];
                Assert.AreEqual(1L, selection["assets"], "Sub holds one file");
                Assert.AreEqual(true, ((Dictionary<string, object>)r["importReadiness"])["ready"]);
            });
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator Import_UnsignedPackage_OnATrustCheckingEditor_AsksForConfirmFirst()
        {
            if (typeof(UnityEditor.EditorWindow).Assembly.GetType("UnityEditor.PackageManager.UI.Internal.ActiveTrustWindow") == null || UnityEngine.Application.isBatchMode)
                Assert.Ignore("This editor has no package trust window (Unity 6.0–6.5 or batch mode).");
            var pkg = WritePackage("unsigned.unitypackage", headerJson: null, attestation: false);
            var task = (Task<object>)AssetStoreTools.ManageAssetStore(new Dictionary<string, object> { { "action", "import" }, { "packagePath", pkg } });
            return Await(task, r =>
            {
                Assert.AreEqual("CONFIRM_REQUIRED", r["code"], "nothing may start before the user agreed to the unsigned package");
                Assert.AreEqual("expected", r["trustPrompt"]);
                StringAssert.Contains("Ask the user whether to import this unsigned package", (string)r["suggestion"]);
                Assert.IsFalse(System.IO.Directory.Exists("Assets/Pack"), "no import happened");
            });
        }

        // ─── installed Editor APIs (no network) ───────────────────────

        [Test]
        public void ReflectionProbe_ReportsAccountCapabilitiesOnThisEditor()
        {
            var account = ReflectedAssetStoreAccount.Instance;
#if !UNITY_6000_0_OR_NEWER
            // Legacy Package Manager versions can lack the interfaces used by the account adapter.
            if (account.UnavailableReason != null)
            {
                Assert.IsFalse(account.CanDownload);
                CollectionAssert.Contains(account.MissingMembers, "IAssetStoreRestAPI");
                StringAssert.Contains("IAssetStoreRestAPI", account.UnavailableReason);
                AssetStoreTools.Account = account;
                PointCacheAt(Path.Combine(_dir, "Asset Store-5.x"));
                var status = Call(new Dictionary<string, object> { { "action", "status" } });
                var capabilities = (Dictionary<string, object>)status["account"];
                Assert.AreEqual(false, capabilities["available"]);
                StringAssert.Contains("NOT_SUPPORTED", (string)capabilities["note"]);
                CollectionAssert.AreEquivalent(account.MissingMembers, (List<object>)capabilities["missing"]);
                return;
            }
#endif
            Assert.IsNull(account.UnavailableReason, "Package Manager internals changed: " + account.UnavailableReason);
            Assert.IsEmpty(account.MissingMembers);
            Assert.IsTrue(account.CanDownload);
        }

        [Test]
        public void ReflectionProbe_ResolvesOfflineCacheOnThisEditor()
        {
            Assert.IsTrue(AssetStoreLocal.TryReadEditorCacheConfig(out var root, out _, out var error), error);
            Assert.IsFalse(string.IsNullOrEmpty(root));
            var loc = AssetStoreLocal.CurrentLocation();
            StringAssert.EndsWith("/" + AssetStoreLocal.PackagesFolderName, loc.PackagesPath);
            Assert.AreEqual("editorConfig", loc.Source);
        }
    }
}
