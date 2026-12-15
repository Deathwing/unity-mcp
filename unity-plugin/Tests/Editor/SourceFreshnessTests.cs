// SourceFreshnessTests — is the code on disk the code that is loaded?
// The stale/deleted/clock-skew classifier, excluded vs omitted vs not-yet-
// compiled scripts, the CompileHistory ring (request-correlated outcomes,
// player-build compiles ignored, failed compiles never advance the baseline
// but the assemblies they built load with the next successful pass, imports
// the compiler had nothing to rebuild for, an import that stands for its
// assembly, re-reports of the script versions a compile read), the on-disk
// sweep (one scan budget for get_state and the guard, and what an incomplete
// check names), refresh_assets (imports only after recording its phase, one
// script per stale assembly, a resumed call only reports, a canceled one never
// starts moving scripts, nothing stale → no compile, scripts the import leaves
// out of Unity's compile list re-registered by default), and the staleSources /
// ensureFresh guard on code-running tools (a retained checkpoint continued
// within the call's budget). Storage, the probe, the asset database refresh,
// imports, compile requests and compile waits go through seams (SetUp installs
// harmless defaults): no test compiles scripts or refreshes the project. The
// few tests that do write project assets (a temporary folder under Assets/,
// deleted in TearDown) are in the TestCategories.WritesProjectAssets category:
// leave them out with -testCategory "!WritesProjectAssets" (batchmode) or
// excludeCategories:["WritesProjectAssets"] (run_tests) in a shared project.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditor;

using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class SourceFreshnessTests
    {
        private const string MenuPath = "Tools/UnityMcpTests/Freshness Probe";
        private const string AssetRoot = "Assets/__UnityMcpTestsFreshness";
        private static bool s_MenuInvoked;

        [MenuItem(MenuPath)]
        private static void FreshnessProbeItem() => s_MenuInvoked = true;

        private Func<string, string> _historyGet;
        private Action<string, string> _historySet;
        private Func<string, string> _ledgerGet;
        private Action<string, string> _ledgerSet;
        private Action<string> _ledgerErase;
        private DateTime _domainLoaded;
        private Func<string, long> _assemblyWriteTicks;
        private Func<long, ICollection<string>, CompileHistory.InputCapture> _captureInputs;
        private Dictionary<string, string> _history;
        private Dictionary<string, string> _ledger;
        private string _temp;

#if UNITY_6000_6_OR_NEWER
        [Test]
        public void PdbOmittedInputRequiresUnchangedCompileObservationAndExactLoadedModule()
        {
            var compiledAssembly = typeof(SourceFreshness).Assembly;
            _temp = Path.Combine(Path.GetTempPath(), "mcp-input-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
            var entry = new SourceFreshness.Entry { Assembly = compiledAssembly.GetName().Name,
                Path = "Assets/" + Path.GetFileName(_temp) + "/Marker.cs", Physical = Path.Combine(_temp, "Marker.cs") };
            File.WriteAllText(entry.Physical, "interface Marker {}");
            var stamp = File.GetLastWriteTimeUtc(entry.Physical);
            var map = new SourceFreshness.SourceMap { ProjectRoot = Path.GetDirectoryName(UnityEngine.Application.dataPath) };
            map.Entries.Add(entry);
            var moduleId = compiledAssembly.ManifestModule.ModuleVersionId;
            string generationKey = SourceFreshness.GenerationKey(entry.Assembly);
            string previousGeneration = SessionState.GetString(generationKey, "");
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = sha.ComputeHash(File.ReadAllBytes(entry.Physical));
            var version = new SourceFreshness.FileVersion(Guid.Empty, new byte[] { 1 });
            var changed = new SourceFreshness.FileVersion(Guid.Empty, new byte[] { 2 });
            SourceFreshness.Report Check()
            {
                var report = new SourceFreshness.Report();
                report.Stale.Add(new SourceFreshness.Finding { Path = entry.Path, Assembly = entry.Assembly, Kind = SourceFreshness.Kind.Stale });
                Assert.That(SourceFreshness.CompareCompiledSources(map, report), Is.Null);
                return report;
            }
            try
            {
                Assert.That(Check().Stale.Single().MissingPdbDocument, Is.True);
                SourceFreshness.RecordCompiledInput(entry, moduleId, version, changed, hash);
                Assert.That(Check().Stale.Single().MissingPdbDocument, Is.True, "source changed during compile");
                SourceFreshness.RecordCompiledInput(entry, Guid.NewGuid(), version, version, hash);
                Assert.That(Check().Stale.Single().MissingPdbDocument, Is.True, "a different module was compiled");
                SourceFreshness.RecordCompiledInput(entry, moduleId, version, version, hash);
                Assert.That(Check().Stale, Is.Empty);
                SourceFreshness.InvalidateCompiledInputs(entry.Assembly);
                Assert.That(Check().Stale.Single().MissingPdbDocument, Is.True, "a later build can emit the same MVID");
                SourceFreshness.RecordCompiledInput(entry, moduleId, version, version, hash);
                File.WriteAllText(entry.Physical, "interface Marked {}");
                File.SetLastWriteTimeUtc(entry.Physical, stamp);
                var mismatch = Check().Stale.Single();
                Assert.That(mismatch.Kind, Is.EqualTo(SourceFreshness.Kind.ContentMismatch));
                Assert.That(mismatch.CompileInputChecksum, Is.True);
                Assert.That(mismatch.ExpectedChecksum, Is.Not.EqualTo(mismatch.ActualChecksum));
            }
            finally
            {
                SessionState.EraseString(SourceFreshness.InputKey(entry));
                if (previousGeneration.Length == 0) SessionState.EraseString(generationKey);
                else SessionState.SetString(generationKey, previousGeneration);
            }
        }

        [Test]
        public void CompiledBytesDetectAReplacementWithTheSameTimestamp()
        {
            var project = Path.GetDirectoryName(UnityEngine.Application.dataPath);
            var asm = typeof(SourceFreshness).Assembly.GetName().Name;
            const string logical = "Packages/com.mcp.unity-mcp/Editor/SourceFreshness.cs";
            var real = Path.Combine(UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(SourceFreshness).Assembly).resolvedPath, "Editor", "SourceFreshness.cs");
            _temp = Path.Combine(Path.GetTempPath(), "mcp-docs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
            var copy = Path.Combine(_temp, "SourceFreshness.cs");
            File.Copy(real, copy);
            var map = new SourceFreshness.SourceMap { ProjectRoot = project };
            var entry = new SourceFreshness.Entry { Assembly = asm, Path = logical, Physical = real };
            map.Entries.Add(entry);
            var report = new SourceFreshness.Report();
            SourceFreshness.CompareCompiledSources(map, report);
            Assert.That(report.Stale, Is.Empty);
            // Use the compiler's real document path for lookup and a disposable source for the changed bytes.
            var bytes = File.ReadAllBytes(copy);
            int where = Array.FindIndex(bytes, b => b == (byte)'/');
            Assert.GreaterOrEqual(where, 0);
            var timestamp = File.GetLastWriteTimeUtc(copy);
            bytes[where] = (byte)' ';
            File.WriteAllBytes(copy, bytes);
            File.SetLastWriteTimeUtc(copy, timestamp);
            SourceFreshness.CompareCompiledSources(map, report, _ => copy);
            Assert.That(report.Stale.Select(f => f.Kind), Is.EqualTo(new[] { SourceFreshness.Kind.ContentMismatch }));
        }

        private SourceFreshness.SourceMap ChecksumFixture(out Func<string, string> copy)
        {
            string package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(SourceFreshness).Assembly).resolvedPath;
            var map = new SourceFreshness.SourceMap { ProjectRoot = Path.GetDirectoryName(UnityEngine.Application.dataPath) };
            _temp = Path.Combine(Path.GetTempPath(), "mcp-checkpoint-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temp);
            map.Roots.Add(new KeyValuePair<string, string>(_temp, "Assets"));
            string Copy(string path) => Path.Combine(_temp, Path.GetFileName(path));
            copy = Copy;
            foreach (string file in new[] { "SourceFreshness.cs", "ToolError.cs" })
            {
                string real = Path.Combine(package, "Editor", file);
                File.Copy(real, Copy(real));
                map.Entries.Add(new SourceFreshness.Entry { Path = "Packages/com.mcp.unity-mcp/Editor/" + file,
                    Physical = real, Assembly = typeof(SourceFreshness).Assembly.GetName().Name });
            }
            return map;
        }

        [Test]
        public void LoadedModuleAndSymbolsResolveOnlyVerifiedTimestampFindingsAfterReload()
        {
            var map = ChecksumFixture(out var copy);
            var report = new SourceFreshness.Report();
            var source = map.Entries[0];
            report.ReloadPendingAssemblies.Add(source.Assembly);
            report.Stale.Add(new SourceFreshness.Finding { Path = source.Path, Assembly = source.Assembly, Kind = SourceFreshness.Kind.Stale });
            report.Stale.Add(new SourceFreshness.Finding { Path = "Assets/Unrepresented.cs", Assembly = source.Assembly, Kind = SourceFreshness.Kind.Stale });
            using var scan = new SourceFreshness.ChecksumScan(map, copy, SourceFreshness.FileVersion.ReadContent, () => 0L);
            Dictionary<string, object> pending;
            do
            {
                pending = scan.Advance(report, 5000, recordLimit: 10);
                if (pending != null) Assert.That(pending["checkpointRetained"], Is.True);
            } while (pending != null);
            Assert.That(report.Stale.Select(f => f.Path), Is.EqualTo(new[] { "Assets/Unrepresented.cs" }));
            Assert.That(report.ReloadPendingAssemblies, Is.Empty);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ChecksumRetryResumesAndExternalEditInvalidatesVerifiedDocuments(bool editSource, bool portable)
        {
            var map = ChecksumFixture(out var copy);
            var report = new SourceFreshness.Report();
            using var scan = new SourceFreshness.ChecksumScan(map, copy, portable ? SourceFreshness.FileVersion.ReadContent : SourceFreshness.FileVersion.Read, () => 0L);
            Dictionary<string, object> paused;
            do
            {
                var previous = scan.Visited;
                paused = scan.Advance(report, 5000, recordLimit: 1);
                Assert.That(scan.Visited, Is.EqualTo(previous + 1), "A slice must visit exactly one new symbol record.");
                Assert.That(paused["code"], Is.EqualTo(ToolErrorCodes.FreshnessCheckIncomplete));
                Assert.That(paused["checkpointRetained"], Is.True);
            } while (scan.Verified == 0);
            var first = scan.LastVerified;
            File.WriteAllText(Path.Combine(_temp, "other.txt"), "unrelated asset write");
            int before = scan.Visited;
            Assert.That(scan.Advance(report, 5000, recordLimit: 1)["checkpointRetained"], Is.True);
            Assert.That(scan.Visited, Is.EqualTo(before + 1));
            if (!editSource)
            {
                Assert.That(scan.Advance(report, 5000), Is.Null);
                Assert.That(scan.Verified, Is.EqualTo(2));
                return;
            }

            var stamp = File.GetLastWriteTimeUtc(first);
            var bytes = File.ReadAllBytes(first);
            bytes[0] ^= 1;
            File.WriteAllBytes(first, bytes);
            File.SetLastWriteTimeUtc(first, stamp);
            var invalidated = scan.Advance(report, 5000);
            Assert.That(invalidated["checkpointRetained"], Is.False, "An immediate retry must not approve the previous bytes.");
            using var restarted = new SourceFreshness.ChecksumScan(map, copy);
            Assert.That(restarted.Advance(report, 5000), Is.Null);
            Assert.That(report.Stale.Single().Kind, Is.EqualTo(SourceFreshness.Kind.ContentMismatch));
        }

        [TestCase("intermediate")]
        [TestCase("deferredFinal")]
        [TestCase("validationBudget")]
        public void ChecksumUnavailableOrOverBudgetStopsRetrying(string failure)
        {
            var map = ChecksumFixture(out var copy);
            var report = new SourceFreshness.Report();
            bool final = false, dedicated = false;
            long now = 0;
            SourceFreshness.FileVersion? Evidence(FileStream file, Guid algorithm, byte[] checksum)
            {
                if (failure == "intermediate") return null;
                if (final && checksum != null)
                {
                    now = 4; // More than half of the five-unit slice, below its limit.
                    if (failure == "deferredFinal") return null;
                }
                if (dedicated) now += 16;
                return SourceFreshness.FileVersion.ReadContent(file, algorithm, checksum);
            }
            using var scan = new SourceFreshness.ChecksumScan(map, copy, Evidence, () => now);
            var result = scan.Advance(report, 5, recordLimit: 1);
            if (failure != "intermediate")
            {
                while (scan.Verified == 0) result = scan.Advance(report, 5, recordLimit: 1);
                Assert.That(result["checkpointRetained"], Is.True);
                final = true;
                result = scan.Advance(report, 5);
                if (failure == "validationBudget")
                {
                    Assert.That(result["checkpointRetained"], Is.True);
                    dedicated = true;
                    result = scan.Advance(report, 5);
                }
            }
            Assert.That(result["code"], Is.EqualTo(ToolErrorCodes.FreshnessVerificationUnavailable));
            Assert.That(result["retryable"], Is.False);
            Assert.That(result["checkpointRetained"], Is.False);
            Assert.That(report.Blocking, Is.False);
        }
#endif

        [SetUp]
        public void SetUp()
        {
            _historyGet = CompileHistory.Get;
            _historySet = CompileHistory.Set;
            _ledgerGet = ExecutionLedger.Get;
            _ledgerSet = ExecutionLedger.Set;
            _ledgerErase = ExecutionLedger.Erase;
            _domainLoaded = CompileHistory.DomainLoadedUtc;
            _assemblyWriteTicks = CompileHistory.AssemblyWriteTicks;
            _captureInputs = CompileHistory.CaptureInputs;
            _history = new Dictionary<string, string>();
            _ledger = new Dictionary<string, string>();
            CompileHistory.Get = k => _history.TryGetValue(k, out var v) ? v : null;
            CompileHistory.Set = (k, v) => _history[k] = v;
            // A compile in a test reads no project files: tests that need accepted versions stub them.
            CompileHistory.CaptureInputs = (_, __) => null;
            CompileHistory.ResetAcceptedCache();
            ExecutionLedger.Get = k => _ledger.TryGetValue(k, out var v) ? v : null;
            ExecutionLedger.Set = (k, v) => _ledger[k] = v;
            ExecutionLedger.Erase = k => _ledger.Remove(k);
            s_MenuInvoked = false;
            // No test reaches the real asset database refresh, the compiler or a
            // compile wait unless it sets its own seam: in a shared project those
            // would import (and compile) other people's pending changes.
            _refreshes = 0;
            AssetRefresh.RefreshOverride = () => _refreshes++;
            AssetRefresh.RequestCompileOverride = () => { };
            AssetRefresh.WaitOverride = (request, since) => Task.FromResult(new CompilationOutcome());
        }

        private int _refreshes;

        [TearDown]
        public void TearDown()
        {
            CompileHistory.Get = _historyGet;
            CompileHistory.Set = _historySet;
            CompileHistory.DomainLoadedUtc = _domainLoaded;
            CompileHistory.AssemblyWriteTicks = _assemblyWriteTicks;
            CompileHistory.CaptureInputs = _captureInputs;
            CompileHistory.ResetAcceptedCache();
            SourceFreshness.CompilationFailedOverride = null;
            ExecutionLedger.Get = _ledgerGet;
            ExecutionLedger.Set = _ledgerSet;
            ExecutionLedger.Erase = _ledgerErase;
            SourceFreshness.ProbeOverride = null;
            AssetRefresh.RefreshOverride = null;
            AssetRefresh.ImportOverride = null;
            AssetRefresh.RequestCompileOverride = null;
            AssetRefresh.WaitOverride = null;
            AssetRefresh.MoveOverride = null;
            SourceFreshness.MissingFromPipelineOverride = null;
            CompileHistory.Publish();
            if (_temp != null) { try { Directory.Delete(_temp, true); } catch { } _temp = null; }
            if (AssetDatabase.IsValidFolder(AssetRoot)) AssetDatabase.DeleteAsset(AssetRoot);
        }

        private static readonly DateTime T0 = new DateTime(2026, 10, 16, 1, 45, 0, DateTimeKind.Utc);

        private static CompileHistory.Baseline Baseline(DateTime session, params (string asm, DateTime at)[] compiled)
        {
            var b = new CompileHistory.Baseline { SessionBaselineTicks = session.Ticks, DomainLoadedTicks = session.Ticks };
            foreach (var (asm, at) in compiled)
            {
                b.AsOf[asm] = at.Ticks;
                b.LastSuccessTicks = Math.Max(b.LastSuccessTicks, at.Ticks);
            }
            b.LastAttemptTicks = b.LastSuccessTicks;
            return b;
        }

        /// <summary>The editor session's first domain load (the stored baseline).</summary>
        private void SessionStarted(DateTime at) => _history[CompileHistory.BaselineKey] = at.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static SourceFreshness.Kind Classify(CompileHistory.Baseline b, string asm, DateTime? modified, DateTime? now = null, string path = "Assets/A.cs") =>
            SourceFreshness.Classify(path, asm, modified?.Ticks, b, (now ?? T0.AddMinutes(10)).Ticks);

        // ── Classifier ─────────────────────────────────────────────

        [Test]
        public void Classify_SourceEditedAfterItsAssemblysLastCompile_IsStale()
        {
            // The Editor DLL was from 01:38:47, the test source from 01:43:12.
            var b = Baseline(T0.AddHours(-1), ("Assembly-CSharp-Editor", T0.AddMinutes(-6)));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Assembly-CSharp-Editor", T0.AddMinutes(-2)));
        }

        [Test]
        public void Classify_EditCompiledAfterwards_IsFresh()
        {
            var b = Baseline(T0.AddHours(-1), ("Game", T0));
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Game", T0.AddMinutes(-1)));
        }

        [Test]
        public void Classify_ACompileOfAnotherAssembly_DoesNotMakeItFresh()
        {
            // A later runtime-only compile is not a rebuild of the editor assembly.
            var b = Baseline(T0.AddHours(-1), ("Game", T0.AddMinutes(5)), ("Game.Editor", T0.AddMinutes(-6)));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Game.Editor", T0));
        }

        [Test]
        public void Classify_WithoutACompileThisSession_UsesTheSessionStart()
        {
            var b = Baseline(T0);
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Game", T0.AddDays(-3)));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Game", T0.AddMinutes(1)));
        }

        [Test]
        public void Classify_MissingFile_IsDeleted()
        {
            Assert.AreEqual(SourceFreshness.Kind.Deleted, Classify(Baseline(T0), "Game", null));
        }

        [Test]
        public void Classify_FutureTimestamp_IsClockSkew_UntilForceImportedAndCompiled()
        {
            var now = T0;
            var future = T0.AddHours(2);
            var b = Baseline(T0.AddHours(-1), ("Game", T0.AddMinutes(-1)));
            Assert.AreEqual(SourceFreshness.Kind.ClockSkew, Classify(b, "Game", future, now));

            // refresh_assets force-imported it; a compile that started later succeeded.
            b.Imported["Assets/A.cs"] = new KeyValuePair<long, long>(future.Ticks, T0.AddSeconds(5).Ticks);
            b.LastSuccessTicks = T0.AddSeconds(6).Ticks;
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Game", future, now));

            // Changed again since the import: no longer accounted for.
            Assert.AreEqual(SourceFreshness.Kind.ClockSkew, Classify(b, "Game", future.AddSeconds(1), now));
        }

        [Test]
        public void Classify_ForceImportedButTheCompileFailed_StaysStale()
        {
            var b = Baseline(T0.AddHours(-1), ("Game", T0.AddMinutes(-10)));
            var touched = T0.AddMinutes(-1);
            b.Imported["Assets/A.cs"] = new KeyValuePair<long, long>(touched.Ticks, T0.Ticks);
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Game", touched), "no successful compile after the import");
            b.LastSuccessTicks = T0.AddSeconds(1).Ticks;
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Game", touched), "touched without a code change: the compiler had nothing to rebuild");
        }

        [Test]
        public void NewlyImportedOldTimestampStaysPendingUntilTheCompileSucceeds()
        {
            var b = Baseline(T0);
            var old = T0.AddDays(-2);
            b.Imported["Assets/A.cs"] = new KeyValuePair<long, long>(old.Ticks, T0.AddSeconds(1).Ticks);
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Game", old));
            b.LastSuccessTicks = T0.AddSeconds(2).Ticks;
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Game", old));
        }

        [Test]
        public void Classify_PreservedOldTimestamp_CannotBeSeen()
        {
            // Documented limit: robocopy / unzip / cp -p keep the old mtime.
            var b = Baseline(T0.AddHours(-1), ("Game", T0));
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Game", T0.AddDays(-30)));
        }

        [Test]
        public void ClassifyUncompiled_ExcludedAsmdefIsNotFlagged_OmittedAndPendingAre()
        {
            var b = Baseline(T0.AddHours(-1), ("Game", T0));
            var candidates = new[]
            {
                // A test asmdef gated on a define that is not set: never compiled, by design.
                new SourceFreshness.Omission { Path = "Assets/Tests/T.cs", Assembly = "Game.Tests", AsmdefOwned = true, ModifiedTicks = T0.AddDays(-1).Ticks },
                // Game was rebuilt after the partial was added, and still left it out.
                new SourceFreshness.Omission { Path = "Assets/Game/Popup.Leaderboards.cs", Guid = "abc", Assembly = "Game", AsmdefOwned = true, ModifiedTicks = T0.AddMinutes(-5).Ticks },
                // Added after Game's last compile: the next compile includes it.
                new SourceFreshness.Omission { Path = "Assets/Game/New.cs", Assembly = "Game", AsmdefOwned = true, ModifiedTicks = T0.AddMinutes(1).Ticks },
                // First script of Assembly-CSharp, added after the last compile: the next one creates the assembly.
                new SourceFreshness.Omission { Path = "Assets/First.cs", Assembly = "Assembly-CSharp", AsmdefOwned = false, ModifiedTicks = T0.AddMinutes(2).Ticks },
                // Package scripts compile only through an asmdef; one outside any is never compiled.
                new SourceFreshness.Omission { Path = "Packages/com.x/Loose.cs", Assembly = "Assembly-CSharp", AsmdefOwned = false, ModifiedTicks = T0.AddDays(-1).Ticks },
                new SourceFreshness.Omission { Path = "Assets/NoAssembly.cs", Assembly = null, ModifiedTicks = T0.AddDays(-1).Ticks },
            };
            var omitted = new List<SourceFreshness.Omission>();
            var notCompiled = new List<string>();
            SourceFreshness.ClassifyUncompiled(candidates, new HashSet<string> { "Game" }, b, omitted, notCompiled, out var excluded);
            Assert.AreEqual(3, excluded);
            CollectionAssert.AreEqual(new[] { "Assets/Game/Popup.Leaderboards.cs" }, omitted.Select(o => o.Path));
            CollectionAssert.AreEquivalent(new[] { "Assets/Game/New.cs", "Assets/First.cs" }, notCompiled);
        }

        [Test]
        public void ClassifyUncompiled_OnlyFailedCompilesSinceTheScriptWasAdded_IsOmitted_AndDoesNotBlock()
        {
            // The omitted partial's missing members fail every compile of
            // Game, so no successful rebuild ever follows its import.
            var t = DateTime.UtcNow.AddMinutes(-10);
            SessionStarted(t.AddHours(-1));
            Compile(t, false, ("Library/ScriptAssemblies/Game.dll", null));
            Compile(t.AddMinutes(2), false, ("Library/ScriptAssemblies/Game.dll", "CS1061: 'Popup' does not contain a definition for 'ShowLeaderboards'"));
            var b = CompileHistory.Publish();
            Assert.AreEqual(t.Ticks, b.CompiledAsOf("Game"), "no successful rebuild since");
            Assert.AreEqual(t.AddMinutes(2).Ticks, b.LastAttemptTicks);

            var candidates = new[]
            {
                new SourceFreshness.Omission { Path = "Assets/Game/Popup.Leaderboards.cs", Guid = "abc", Assembly = "Game", AsmdefOwned = true, ModifiedTicks = t.AddMinutes(1).Ticks },
                new SourceFreshness.Omission { Path = "Assets/Game/Newer.cs", Assembly = "Game", AsmdefOwned = true, ModifiedTicks = t.AddMinutes(3).Ticks },
            };
            var omitted = new List<SourceFreshness.Omission>();
            var notCompiled = new List<string>();
            SourceFreshness.ClassifyUncompiled(candidates, new HashSet<string> { "Game" }, b, omitted, notCompiled, out _);
            CollectionAssert.AreEqual(new[] { "Assets/Game/Popup.Leaderboards.cs" }, omitted.Select(o => o.Path), "a failed compile ran after it was added");
            CollectionAssert.AreEqual(new[] { "Assets/Game/Newer.cs" }, notCompiled, "added after the last attempt");

            // No compile fixes an omission: it never makes the editor read as stale.
            var report = new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            report.Omitted.AddRange(omitted);
            Assert.IsFalse(report.Blocking);
            Assert.IsTrue(report.Fresh);
            var d = SourceFreshness.Describe(report);
            Assert.AreEqual(true, d["fresh"]);
            Assert.AreEqual(1, d["omittedFromCompilation"]);
            StringAssert.Contains("omittedFromCompilation", (string)d["note"]);
        }

        [Test]
        public void ClassifyScript_ARegisteredScriptWithoutAnImportResult_NeedsAnImport()
        {
            // A .cs imported while the domain unloads gets a GUID but no MonoScript;
            // it must read as not imported, never as a fresh non-script.
            Assert.AreEqual(SourceFreshness.ScriptState.NeverImported, SourceFreshness.ClassifyScript(false, null));
            Assert.AreEqual(SourceFreshness.ScriptState.Uncompiled, SourceFreshness.ClassifyScript(false, typeof(MonoScript)));
            Assert.AreEqual(SourceFreshness.ScriptState.NotAScript, SourceFreshness.ClassifyScript(false, typeof(DefaultAsset)));
            Assert.AreEqual(SourceFreshness.ScriptState.Compiled, SourceFreshness.ClassifyScript(true, null));
        }

        [Test]
        public void IgnoredNames_MatchUnitysHiddenAssetRules()
        {
            Assert.IsTrue(SourceFreshness.IsIgnoredName(".git"));
            Assert.IsTrue(SourceFreshness.IsIgnoredName("Samples~"));
            Assert.IsTrue(SourceFreshness.IsIgnoredName("cvs"));
            Assert.IsTrue(SourceFreshness.IsIgnoredName("x.tmp"));
            Assert.IsFalse(SourceFreshness.IsIgnoredName("Scripts"));
            Assert.AreEqual("Game", SourceFreshness.NormalizeAssemblyName("Game.dll"));
        }

        // ── CompileHistory ─────────────────────────────────────────

        private static void Compile(DateTime start, bool playerBuild = false, params (string output, string error)[] assemblies)
        {
            CompileHistory.OnStarted(start, playerBuild);
            foreach (var (output, error) in assemblies)
                CompileHistory.OnAssemblyFinished(output, error == null
                    ? Enumerable.Empty<Dictionary<string, object>>()
                    : new[] { new Dictionary<string, object> { { "file", "Assets/X.cs" }, { "line", 3 }, { "message", error } } });
            CompileHistory.OnFinished(start.AddSeconds(2));
        }

        [Test]
        public void History_Since_IgnoresCompilesThatStartedBeforeTheRequest()
        {
            // An unrelated compile from minutes earlier was reported as this refresh's.
            var t = DateTime.UtcNow.AddMinutes(-2);
            Compile(t, false, ("Library/ScriptAssemblies/Game.dll", null));
            Assert.IsNull(CompileHistory.Since(t.AddSeconds(1)));
            var o = CompileHistory.Since(t.AddSeconds(-1));
            Assert.IsNotNull(o);
            Assert.IsTrue(o.Compiled);
            Assert.IsTrue(o.Success);
            CollectionAssert.AreEqual(new[] { "Game" }, o.Assemblies);
        }

        [Test]
        public void History_PlayerBuildCompiles_AreIgnored_ButEditorOutputsDuringABuildCount()
        {
            var t = DateTime.UtcNow.AddMinutes(-1);
            Compile(t, true);
            Compile(t.AddSeconds(10), false, ("Library/Bee/PlayerScriptAssemblies/Game.dll", null));
            Assert.IsNull(CompileHistory.Since(t.AddSeconds(-1)), "neither loads into the editor");
            var b = CompileHistory.Publish();
            Assert.IsFalse(b.AsOf.ContainsKey("Game"));
            Assert.AreEqual(0L, b.LastAttemptTicks);

            // The outputs decide: an editor compile that ran while a player build
            // was in progress still rebuilt the editor's assemblies.
            Compile(t.AddSeconds(20), true, ("Library/ScriptAssemblies/Game.dll", null));
            CollectionAssert.AreEqual(new[] { "Game" }, CompileHistory.Since(t.AddSeconds(-1)).Assemblies);
            Assert.AreEqual(t.AddSeconds(20).Ticks, CompileHistory.Publish().AsOf["Game"]);
        }

        [Test]
        public void History_Since_UnionsAssemblies_LatestPassDecidesSuccess()
        {
            var t = DateTime.UtcNow.AddMinutes(-1);
            Compile(t, false, ("Library/ScriptAssemblies/Game.dll", null));
            Compile(t.AddSeconds(10), false, ("Library/ScriptAssemblies/Game.Editor.dll", "CS1002: ; expected"));
            var o = CompileHistory.Since(t.AddSeconds(-1));
            CollectionAssert.AreEqual(new[] { "Game" }, o.Assemblies, "a failed assembly was not rebuilt");
            Assert.IsFalse(o.Success);
            Assert.AreEqual(1, o.Errors.Count);
            StringAssert.Contains("CS1002", (string)((Dictionary<string, object>)o.Errors[0])["message"]);
        }

        [Test]
        public void History_FailedCompile_DoesNotAdvanceTheBaseline()
        {
            var t = DateTime.UtcNow.AddMinutes(-1);
            Compile(t, false, ("Library/ScriptAssemblies/Game.dll", null));
            Compile(t.AddSeconds(10), false, ("Library/ScriptAssemblies/Game.dll", null), ("Library/ScriptAssemblies/Other.dll", "CS0103"));
            var b = CompileHistory.Publish();
            Assert.AreEqual(t.Ticks, b.AsOf["Game"], "the failed pass loaded nothing");
            Assert.AreEqual(t.Ticks, b.LastSuccessTicks);
        }

        [Test]
        public void History_WhatAFailedPassBuilt_LoadsWithTheNextSuccessfulPass()
        {
            // Edit, compile error, fix: the failed pass built Assembly-CSharp (its
            // DLL was rewritten) and failed on the editor assembly; the fix rebuilt
            // only Assembly-CSharp-Editor, and that reload loads both.
            var t = DateTime.UtcNow.AddMinutes(-5);
            SessionStarted(t.AddHours(-1));
            CompileHistory.DomainLoadedUtc = t.AddMinutes(-1);
            CompileHistory.AssemblyWriteTicks = name => name == "Assembly-CSharp" ? t.AddSeconds(1).Ticks : 0;
            var edited = t.AddSeconds(-30);
            var now = DateTime.UtcNow;
            Compile(t, false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null), ("Library/ScriptAssemblies/Assembly-CSharp-Editor.dll", "CS1002: ; expected"));
            var b = CompileHistory.Publish();
            Assert.IsFalse(b.AsOf.ContainsKey("Assembly-CSharp"), "not loaded while the compile fails");
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Assembly-CSharp", edited, now, "Assets/RtA.cs"));

            Compile(t.AddSeconds(30), false, ("Library/ScriptAssemblies/Assembly-CSharp-Editor.dll", null));
            b = CompileHistory.Publish();
            Assert.AreEqual(t.Ticks, b.AsOf["Assembly-CSharp"]);
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Assembly-CSharp", edited, now, "Assets/RtA.cs"));
            CollectionAssert.Contains(b.RebuiltSinceLoad, "Assembly-CSharp", "loaded by the reload that follows, not before");
            CollectionAssert.DoesNotContain(CompileHistory.Since(t.AddSeconds(29)).Assemblies, "Assembly-CSharp", "the fix's compile did not rebuild it");
        }

        [Test]
        public void History_AFailedPassWhoseDllWasNotRewritten_PromotesNothing()
        {
            var t = DateTime.UtcNow.AddMinutes(-5);
            SessionStarted(t.AddHours(-1));
            CompileHistory.AssemblyWriteTicks = _ => t.AddMinutes(-10).Ticks;
            Compile(t, false, ("Library/ScriptAssemblies/Game.dll", null), ("Library/ScriptAssemblies/Game.Editor.dll", "CS0103"));
            Compile(t.AddSeconds(30), false, ("Library/ScriptAssemblies/Game.Editor.dll", null));
            var b = CompileHistory.Publish();
            Assert.IsFalse(b.AsOf.ContainsKey("Game"));
            CollectionAssert.DoesNotContain(b.RebuiltSinceLoad, "Game");
        }

        [Test]
        public void History_TouchedSourceImported_ThenACompileThatRebuiltNothing_IsFresh()
        {
            // A touch or identical rewrite (git checkout, formatter, IDE save),
            // imported the normal way: the compiler finds nothing to rebuild.
            var t = DateTime.UtcNow.AddMinutes(-5);
            SessionStarted(t.AddHours(-1));
            Compile(t.AddMinutes(-2), false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            var touched = t;
            var now = DateTime.UtcNow;
            CompileHistory.RecordObservedImports(new[] { "Assets/Touch.cs" }, false, t.AddSeconds(1), _ => touched.Ticks);
            var b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Assembly-CSharp", touched, now, "Assets/Touch.cs"), "imported, no compile yet");

            Compile(t.AddSeconds(2), false);
            b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Assembly-CSharp", touched, now, "Assets/Touch.cs"));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, "Assembly-CSharp", touched.AddSeconds(1), now, "Assets/Touch.cs"), "changed again since the import");
        }

        [Test]
        public void History_ImportReportedAfterTheReload_DatesFromBeforeTheCompileThatCausedIt()
        {
            // Unity reports a refresh's imports only after the domain reload its
            // compile caused, so 'now' would be after that compile.
            var t = DateTime.UtcNow.AddMinutes(-5);
            SessionStarted(t.AddHours(-1));
            var edited = t.AddSeconds(-5);
            Compile(t, false);
            CompileHistory.DomainLoadedUtc = t.AddSeconds(5);
            CompileHistory.RecordObservedImports(new[] { "Assets/Touch.cs", "Assets/Later.cs" }, true, t.AddSeconds(6),
                p => p.EndsWith("Touch.cs") ? edited.Ticks : t.AddSeconds(3).Ticks);
            var b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, "Assembly-CSharp", edited, DateTime.UtcNow, "Assets/Touch.cs"));
            Assert.IsFalse(b.Imported.ContainsKey("Assets/Later.cs"), "written after that compile started: not proven loaded");
        }

        [Test]
        public void History_RebuildAfterTheDomainLoaded_IsPendingReload()
        {
            var t = DateTime.UtcNow.AddMinutes(-1);
            CompileHistory.DomainLoadedUtc = t.AddSeconds(-30);
            Compile(t.AddSeconds(-60), false, ("Library/ScriptAssemblies/Old.dll", null));
            Compile(t, false, ("Library/ScriptAssemblies/Game.dll", null));
            CollectionAssert.AreEqual(new[] { "Game" }, CompileHistory.Publish().RebuiltSinceLoad);
        }

        [Test]
        public void History_EditorOutputs_AreLibraryScriptAssemblies()
        {
            Assert.IsTrue(CompileHistory.IsEditorOutput("Library/ScriptAssemblies/Game.dll"));
            Assert.IsTrue(CompileHistory.IsEditorOutput(@"C:\Proj\Library\ScriptAssemblies\Game.dll"));
            Assert.IsFalse(CompileHistory.IsEditorOutput("Library/Bee/PlayerScriptAssemblies/Game.dll"));
            Assert.IsFalse(CompileHistory.IsEditorOutput(null));
        }

        // ── Accepted versions: Unity re-reporting unchanged scripts ──

        private const string Ship = "Assets/Scripts/ShipController.cs";
        private const string Csharp = "Assembly-CSharp";

        private static CompileHistory.InputCapture Versions(params (string path, DateTime modified, long length)[] files)
        {
            var c = new CompileHistory.InputCapture { Complete = true };
            foreach (var (path, modified, length) in files)
                c.Versions[path] = new CompileHistory.AcceptedVersion { Ticks = modified.Ticks, Length = length, Assembly = Csharp, Owner = Csharp };
            return c;
        }

        private static Func<string, CompileHistory.FileStamp?> Stamp(DateTime modified, long length) =>
            _ => new CompileHistory.FileStamp(modified.Ticks, length);

        /// <summary>The report Unity makes after the domain reload that enters play mode.</summary>
        private static bool PlayModeReport(IEnumerable<string> paths, DateTime now, Func<string, CompileHistory.FileStamp?> stamp) =>
            CompileHistory.RecordObservedImports(paths, true, true, now, stamp);

        /// <summary>A session whose compile read ShipController.cs as (12 days old, 2048 bytes); the domain then reloaded for play mode.</summary>
        private DateTime CompiledShip(out DateTime written)
        {
            var t = DateTime.UtcNow.AddMinutes(-10);
            var w = written = t.AddDays(-12);
            SessionStarted(t.AddHours(-1));
            CompileHistory.CaptureInputs = (_, __) => Versions((Ship, w, 2048));
            Compile(t, false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            CompileHistory.CaptureInputs = (_, __) => null;
            CompileHistory.DomainLoadedUtc = t.AddMinutes(2);
            return t;
        }

        [Test]
        public void PlayModeReportOfTheVersionTheLoadedCodeWasBuiltFromAddsNoRow()
        {
            // Entering play mode reloads the domain, and Unity then lists every
            // script again. Each one read as changed after its compile.
            var t = CompiledShip(out var written);
            Assert.IsTrue(PlayModeReport(new[] { Ship }, t.AddMinutes(2).AddSeconds(5), Stamp(written, 2048)));
            var b = CompileHistory.Publish();
            Assert.IsFalse(b.Imported.ContainsKey(Ship), "a report of the version the compile read adds no row");
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, Csharp, written, DateTime.UtcNow, Ship));
        }

        [TestCase(false, true, false)]  // a script imported during play mode
        [TestCase(false, false, false)] // an import in edit mode (refresh_assets paths:[...] forces one)
        [TestCase(true, false, true)]   // the report after the reload of a compile
        public void EveryOtherReportOfThatVersionKeepsTheOldRule(bool afterDomainReload, bool playing, bool accounted)
        {
            var t = CompiledShip(out var written);
            Assert.IsFalse(CompileHistory.RecordObservedImports(new[] { Ship }, afterDomainReload, playing, t.AddMinutes(2).AddSeconds(5), Stamp(written, 2048)));
            var b = CompileHistory.Publish();
            Assert.IsTrue(b.Imported.ContainsKey(Ship), "recorded like any import");
            Assert.AreEqual(accounted ? SourceFreshness.Kind.Fresh : SourceFreshness.Kind.Stale, Classify(b, Csharp, written, DateTime.UtcNow, Ship));
        }

        [Test]
        public void AnEditModeImportOfASameTimeSameLengthReplacementStaysPendingUntilACompile()
        {
            // A rewrite that keeps the length and restores the file time looks like
            // the version the compile read. Imported in edit mode (refresh_assets
            // paths:[...] or manage_asset import), it is pending until a compile
            // succeeds, failed passes included.
            var t = CompiledShip(out var written);
            Assert.IsFalse(CompileHistory.RecordObservedImports(new[] { Ship }, false, false, t.AddMinutes(2).AddSeconds(5), Stamp(written, 2048)));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(CompileHistory.Publish(), Csharp, written, DateTime.UtcNow, Ship));
            Compile(t.AddMinutes(3), false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", "CS1002: ; expected"));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(CompileHistory.Publish(), Csharp, written, DateTime.UtcNow, Ship), "a failed compile loads nothing");
            Compile(t.AddMinutes(4), false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(CompileHistory.Publish(), Csharp, written, DateTime.UtcNow, Ship));
        }

        [TestCase(2300, 0)]
        [TestCase(2048, 1)]
        public void AnOldTimestampReplacementImportedDuringPlayStaysPendingUntilACompile(long length, int daysNewer)
        {
            // A copy that kept an old file time (unzip, cp -p) differs in length or time.
            var t = CompiledShip(out var written);
            var replacement = written.AddDays(daysNewer);
            Assert.IsFalse(CompileHistory.RecordObservedImports(new[] { Ship }, false, true, t.AddMinutes(2).AddSeconds(5), Stamp(replacement, length)));
            var b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, Csharp, replacement, DateTime.UtcNow, Ship));

            Compile(t.AddMinutes(5), false);
            b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, Csharp, replacement, DateTime.UtcNow, Ship), "a compile after the import loads it");
        }

        [Test]
        public void AScriptEditedDuringPlayIsPendingWithOrWithoutAnImportReport()
        {
            var t = CompiledShip(out _);
            var edited = t.AddMinutes(3);
            var b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, Csharp, edited, DateTime.UtcNow, Ship));
            CompileHistory.RecordObservedImports(new[] { Ship }, false, true, edited.AddSeconds(5), Stamp(edited, 2100));
            b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, Csharp, edited, DateTime.UtcNow, Ship));
        }

        // playing: the reload after a compile during play mode ("Recompile And Continue
        // Playing") reports the compile's imports the way play-mode entry does.
        [TestCase(false)]
        [TestCase(true)]
        public void TouchedBeforeACompileThatRebuiltNothingIsAccountedWhenReportedAfterItsReload(bool playing)
        {
            const string touch = "Assets/Scripts/Touch.cs";
            var t = DateTime.UtcNow.AddMinutes(-5);
            SessionStarted(t.AddHours(-1));
            Compile(t.AddMinutes(-2), false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            var touched = t.AddSeconds(-30);
            CompileHistory.CaptureInputs = (_, __) => Versions((touch, touched, 10));
            Compile(t, false); // the compiler had nothing to rebuild
            CompileHistory.DomainLoadedUtc = t.AddSeconds(5);
            CompileHistory.RecordObservedImports(new[] { touch }, true, playing, t.AddSeconds(6), Stamp(touched, 10));
            var b = CompileHistory.Publish();
            Assert.AreEqual(t.Ticks - 1, b.Imported[touch].Value, "dated before the compile that read it");
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, Csharp, touched, DateTime.UtcNow, touch));
        }

        [Test]
        public void OnlyASuccessfulEditorCompileReplacesTheAcceptedVersions()
        {
            var t = CompiledShip(out var written);
            CompileHistory.CaptureInputs = (_, __) => Versions((Ship, t.AddMinutes(-1), 4096));
            Compile(t.AddMinutes(1), false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", "CS1002: ; expected"));
            Compile(t.AddMinutes(2), false, ("Library/Bee/PlayerScriptAssemblies/Assembly-CSharp.dll", null));
            Compile(t.AddMinutes(3), true);
            var s = CompileHistory.LoadAccepted();
            Assert.AreEqual(t.Ticks, s.Anchor, "failed passes and player builds load nothing");
            Assert.IsTrue(s.Complete);
            Assert.AreEqual(written.Ticks, s.Versions[Ship].Ticks);
            Assert.AreEqual(2048, s.Versions[Ship].Length);
            Assert.AreEqual(Csharp, s.Versions[Ship].Assembly);

            CompileHistory.CaptureInputs = (_, __) => null;
            Compile(t.AddMinutes(4), false);
            Assert.IsNull(CompileHistory.LoadAccepted(), "a successful pass without a capture leaves reports to the old rule");
        }

        [Test]
        public void VersionsWrittenAfterTheCompileStartedAreNotAccepted()
        {
            var t = DateTime.UtcNow.AddMinutes(-10);
            SessionStarted(t.AddHours(-1));
            var late = t.AddSeconds(1);
            CompileHistory.CaptureInputs = (_, __) => Versions((Ship, late, 300));
            Compile(t, false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            Assert.IsFalse(CompileHistory.LoadAccepted().Versions.ContainsKey(Ship));
            CompileHistory.DomainLoadedUtc = t.AddMinutes(2);
            Assert.IsFalse(PlayModeReport(new[] { Ship }, t.AddMinutes(2).AddSeconds(5), Stamp(late, 300)));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(CompileHistory.Publish(), Csharp, late, DateTime.UtcNow, Ship));
        }

        [Test]
        public void AReportOfUnchangedScriptsDoesNotEvictImportRows()
        {
            const string touch = "Assets/Scripts/Touch.cs";
            var t = DateTime.UtcNow.AddMinutes(-10);
            SessionStarted(t.AddHours(-1));
            Compile(t.AddMinutes(-2), false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            CompileHistory.RecordObservedImports(new[] { touch }, false, false, t.AddSeconds(1), Stamp(t, 5));
            var old = t.AddDays(-3);
            var parts = Enumerable.Range(0, 1200).Select(i => $"Assets/Scripts/Parts/ShipPart{i:D4}.cs").ToList();
            CompileHistory.CaptureInputs = (_, __) =>
            {
                var c = Versions((touch, t, 5));
                foreach (var p in parts) c.Versions[p] = new CompileHistory.AcceptedVersion { Ticks = old.Ticks, Length = 100, Assembly = Csharp };
                return c;
            };
            Compile(t.AddSeconds(2), false); // the touch rebuilt nothing
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(CompileHistory.Publish(), Csharp, t, DateTime.UtcNow, touch));

            CompileHistory.DomainLoadedUtc = t.AddMinutes(2);
            Assert.IsTrue(PlayModeReport(parts, t.AddMinutes(3), Stamp(old, 100)));
            var b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, Csharp, t, DateTime.UtcNow, touch), "its row survives");
            Assert.IsFalse(parts.Any(b.Imported.ContainsKey));
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, Csharp, old, DateTime.UtcNow, parts[0]));
        }

        [Test]
        public void ReportsOfImmutablePackageScriptsAreNotRecorded()
        {
            const string body = "Packages/com.example.physics/Runtime/Body.cs";
            var t = DateTime.UtcNow.AddMinutes(-1);
            SessionStarted(t.AddHours(-1));
            CompileHistory.RecordObservedImports(new[] { body, Ship }, false, false, t, Stamp(t.AddDays(-1), 10));
            var b = CompileHistory.Publish();
            Assert.IsFalse(b.Imported.ContainsKey(body));
            Assert.IsTrue(b.Imported.ContainsKey(Ship), "editable scripts are recorded as before");
            Assert.IsFalse(CompileHistory.IsEditablePath("Packages/com.unity.test-framework/UnityEditor.TestRunner/TestRunner/Api/TestRunnerApi.cs"));
            // This package is editable when the project embeds it or uses a local
            // folder, and immutable when it comes from a git URL or a tarball.
            var self = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(SourceFreshness).Assembly);
            var editable = self.source == UnityEditor.PackageManager.PackageSource.Embedded || self.source == UnityEditor.PackageManager.PackageSource.Local;
            Assert.AreEqual(editable, CompileHistory.IsEditablePath(self.assetPath + "/Editor/SourceFreshness.cs"), $"installed as {self.source}");
        }

        [Test]
        public void TheImportRecorderTakesNoCaptureOfTheScriptsItReports()
        {
            // A capture taken while Unity reports an import reads the reported file
            // itself, so it would vouch for an old-timestamp replacement.
            Assume.That(MCPServer.IsMainEditorProcess(), "the recorder runs in the main editor process only");
            SessionStarted(DateTime.UtcNow.AddMinutes(-10));
            var captures = 0;
            CompileHistory.CaptureInputs = (_, __) => { captures++; return Versions((Ship, DateTime.UtcNow.AddDays(-1), 10)); };
            var recorder = typeof(SourceImportRecorder).GetMethod("OnPostprocessAllAssets", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.IsNotNull(recorder);
            recorder.Invoke(null, new object[] { new[] { Ship }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), true });
            Assert.AreEqual(0, captures);
            Assert.IsNull(CompileHistory.LoadAccepted());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PlayReloadInASessionWithoutAnObservedCompileKeepsUnchangedScriptsFresh(bool domainLoadCaptured)
        {
            // The editor compiled at startup before these hooks ran, so no compile is
            // on record. Entering play mode later reloads the domain and re-reports
            // the unchanged ShipController.cs.
            var start = DateTime.UtcNow.AddMinutes(-10);
            var written = start.AddDays(-12);
            SessionStarted(start);
            CompileHistory.DomainLoadedUtc = start;
            CompileHistory.AssemblyWriteTicks = _ => start.AddMinutes(-1).Ticks;
            if (domainLoadCaptured) CompileHistory.CaptureInputs = (_, __) => Versions((Ship, written, 2048));
            CompileHistory.EnsureAccepted();
            CompileHistory.DomainLoadedUtc = start.AddMinutes(5);
            var unchanged = PlayModeReport(new[] { Ship }, start.AddMinutes(5).AddSeconds(2), Stamp(written, 2048));
            var kind = Classify(CompileHistory.Publish(), Csharp, written, DateTime.UtcNow, Ship);
            if (domainLoadCaptured)
            {
                Assert.IsTrue(unchanged);
                Assert.AreEqual(SourceFreshness.Kind.Fresh, kind);
            }
            else
            {
                // Without the versions the loaded code was built from, the report
                // cannot be told from a new import, so it stays pending until a compile.
                Assert.IsFalse(unchanged);
                Assert.AreEqual(SourceFreshness.Kind.Stale, kind);
            }
        }

        [Test]
        public void ACaptureAfterTheFactKeepsOnlyFilesOlderThanTheLoadedBuildOfTheirAssembly()
        {
            // No compile is on record, so the versions are read when the domain
            // loads. A file written after its assembly was built (edited while the
            // editor was closed, then a failed startup compile) is not in that build.
            var start = DateTime.UtcNow.AddMinutes(-10);
            SessionStarted(start);
            CompileHistory.DomainLoadedUtc = start;
            const string editor = "Assembly-CSharp-Editor", ship = "SpaceGame.Ship";
            const string thrusters = "Assets/Scripts/Thrusters.cs", tools = "Assets/Editor/ShipTools.cs", hull = "Assets/Scripts/Ship/Hull.cs",
                cargo = "Assets/Scripts/Cargo.cs", asmref = "Assets/Plugins/Ext/Ext.asmref", owned = "Assets/Scripts/Ship/Ship.asmref";
            var built = start.AddDays(-1);
            CompileHistory.AssemblyWriteTicks = name =>
                name == Csharp ? built.Ticks
                : name == ship ? start.AddMinutes(1).Ticks // rebuilt after this domain loaded: not the loaded build
                : 0;                                       // no build of it in Library/ScriptAssemblies
            CompileHistory.RecordImports(new[] { new KeyValuePair<string, long>(cargo, built.AddDays(-5).Ticks) }, built.AddHours(1));
            var old = built.AddDays(-5);
            CompileHistory.CaptureInputs = (_, __) =>
            {
                var c = Versions((Ship, old, 2048), (thrusters, built.AddHours(2), 900), (cargo, old, 300));
                c.Versions[tools] = new CompileHistory.AcceptedVersion { Ticks = old.Ticks, Length = 40, Assembly = editor, Owner = editor };
                c.Versions[hull] = new CompileHistory.AcceptedVersion { Ticks = old.Ticks, Length = 70, Assembly = ship, Owner = ship };
                c.Versions[asmref] = new CompileHistory.AcceptedVersion { Ticks = old.Ticks, Length = 30 };
                c.Versions[owned] = new CompileHistory.AcceptedVersion { Ticks = old.Ticks, Length = 30, Owner = Csharp };
                return c;
            };
            CompileHistory.EnsureAccepted();
            var s = CompileHistory.LoadAccepted();
            Assert.AreEqual(start.Ticks, s.Anchor);
            CollectionAssert.AreEquivalent(new[] { Ship, owned }, s.Versions.Keys,
                "kept: older than the loaded build; dropped: newer than it, no or a newer build, imported after it, no known assembly");
            Assert.IsNull(s.Versions[owned].Assembly, "an .asmref keeps the source map's assembly");

            CompileHistory.DomainLoadedUtc = start.AddMinutes(5);
            Assert.IsFalse(PlayModeReport(new[] { Ship, thrusters }, start.AddMinutes(5).AddSeconds(2),
                p => new CompileHistory.FileStamp(p == Ship ? old.Ticks : built.AddHours(2).Ticks, p == Ship ? 2048 : 900)));
            var b = CompileHistory.Publish();
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, Csharp, old, DateTime.UtcNow, Ship));
            Assert.AreEqual(SourceFreshness.Kind.Stale, Classify(b, Csharp, built.AddHours(2), DateTime.UtcNow, thrusters));
        }

        [Test]
        public void DomainLoadRebuildsAcceptedVersionsWhenNoCapturedCompileCoversTheLoadedCode()
        {
            var t = DateTime.UtcNow.AddMinutes(-10);
            var written = t.AddDays(-12);
            SessionStarted(t.AddHours(-1));
            CompileHistory.DomainLoadedUtc = t.AddHours(-1);
            CompileHistory.AssemblyWriteTicks = _ => t.AddHours(-2).Ticks;
            CompileHistory.CaptureInputs = (_, __) => Versions((Ship, written, 2048));
            CompileHistory.EnsureAccepted();
            Assert.AreEqual(t.AddHours(-1).Ticks, CompileHistory.AcceptedAnchor(), "the session's first domain: what loaded at startup");

            CompileHistory.CaptureInputs = (_, __) => null;
            Compile(t, false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            Assert.IsNull(CompileHistory.AcceptedAnchor());
            CompileHistory.DomainLoadedUtc = t.AddSeconds(5);
            CompileHistory.AssemblyWriteTicks = _ => t.AddSeconds(2).Ticks;
            long? capturedAt = null;
            CompileHistory.CaptureInputs = (anchor, __) => { capturedAt = anchor; return Versions((Ship, written, 2048)); };
            CompileHistory.EnsureAccepted();
            Assert.AreEqual(t.Ticks, capturedAt);
            Assert.AreEqual(t.Ticks, CompileHistory.AcceptedAnchor());

            capturedAt = null;
            CompileHistory.EnsureAccepted();
            Assert.IsNull(capturedAt, "a domain the complete snapshot covers captures nothing");
            CompileHistory.DomainLoadedUtc = t.AddMinutes(2);
            Assert.IsTrue(PlayModeReport(new[] { Ship }, t.AddMinutes(2).AddSeconds(5), Stamp(written, 2048)));
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(CompileHistory.Publish(), Csharp, written, DateTime.UtcNow, Ship));
        }

        // A project with more inputs than one capture budget reads, opened without a
        // compile on record: the domain-load capture continues over several rounds,
        // so the play-mode report finds every script and adds no row.
        [Test]
        public void ADomainLoadCaptureThatRunsOutOfTimeContinuesUntilItIsComplete()
        {
            const string thrusters = "Assets/Scripts/Thrusters.cs", cargo = "Assets/Scripts/Cargo.cs";
            var all = new[] { Ship, thrusters, cargo };
            var t = DateTime.UtcNow.AddMinutes(-10);
            var old = t.AddDays(-3);
            SessionStarted(t.AddHours(-1));
            CompileHistory.DomainLoadedUtc = t.AddHours(-1);
            CompileHistory.AssemblyWriteTicks = _ => t.AddHours(-2).Ticks;
            // Each capture's budget reaches one more file.
            CompileHistory.CaptureInputs = (_, skip) =>
            {
                var left = all.Where(p => !skip.Contains(p)).ToArray();
                var c = Versions(left.Take(1).Select(p => (p, old, 100L)).ToArray());
                c.Complete = left.Length <= 1;
                return c;
            };
            Assert.IsTrue(CompileHistory.TopUpRound(), "one file of three: another round");
            Assert.IsTrue(CompileHistory.TopUpRound(), "two of three");
            Assert.IsFalse(CompileHistory.TopUpRound(), "complete");
            Assert.IsTrue(CompileHistory.LoadAccepted().Complete);
            CollectionAssert.AreEquivalent(all, CompileHistory.LoadAccepted().Versions.Keys);

            CompileHistory.DomainLoadedUtc = t.AddMinutes(2);
            Assert.IsTrue(PlayModeReport(all, t.AddMinutes(2).AddSeconds(5), Stamp(old, 100)));
            var b = CompileHistory.Publish();
            foreach (var p in all)
            {
                Assert.IsFalse(b.Imported.ContainsKey(p), p);
                Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(b, Csharp, old, DateTime.UtcNow, p), p);
            }
        }

        [Test]
        public void ACaptureThatNeverCompletesStopsAfterTheMostRounds()
        {
            var t = DateTime.UtcNow.AddMinutes(-10);
            SessionStarted(t.AddHours(-1));
            CompileHistory.DomainLoadedUtc = t.AddHours(-1);
            CompileHistory.AssemblyWriteTicks = _ => t.AddHours(-2).Ticks;
            var calls = 0;
            // The package list is never known: every capture is incomplete.
            CompileHistory.CaptureInputs = (_, __) => { calls++; var c = Versions(); c.Complete = false; return c; };
            var rounds = 1;
            while (CompileHistory.TopUpRound()) Assert.Less(++rounds, 1000);
            Assert.AreEqual(CompileHistory.MaxTopUpRounds, rounds);
            Assert.AreEqual(CompileHistory.MaxTopUpRounds, calls);
        }

        [Test]
        public void ADomainLoadCompletesAnIncompleteCaptureWithVerifiedVersionsOnly()
        {
            // The capture at the compile start ran out of time after ShipController.cs.
            const string thrusters = "Assets/Scripts/Thrusters.cs", cargo = "Assets/Scripts/Cargo.cs";
            var t = DateTime.UtcNow.AddMinutes(-10);
            var old = t.AddDays(-12);
            SessionStarted(t.AddHours(-1));
            CompileHistory.CaptureInputs = (_, __) => { var c = Versions((Ship, old, 2048)); c.Complete = false; return c; };
            Compile(t, false, ("Library/ScriptAssemblies/Assembly-CSharp.dll", null));
            Assert.IsFalse(CompileHistory.LoadAccepted().Complete);

            CompileHistory.DomainLoadedUtc = t.AddSeconds(5);
            CompileHistory.AssemblyWriteTicks = _ => t.AddSeconds(2).Ticks;
            ICollection<string> skipped = null;
            CompileHistory.CaptureInputs = (anchor, skip) =>
            {
                skipped = skip.ToList();
                Assert.AreEqual(t.Ticks, anchor);
                // Cargo.cs was written during the compile, after the start: not accepted.
                return Versions((thrusters, old, 900), (cargo, t.AddSeconds(1), 300));
            };
            CompileHistory.EnsureAccepted();
            CollectionAssert.AreEquivalent(new[] { Ship }, skipped, "what the snapshot holds is not read again");
            var s = CompileHistory.LoadAccepted();
            Assert.AreEqual(t.Ticks, s.Anchor);
            Assert.IsTrue(s.Complete);
            CollectionAssert.AreEquivalent(new[] { Ship, thrusters }, s.Versions.Keys);

            skipped = null;
            CompileHistory.EnsureAccepted();
            Assert.IsNull(skipped, "a complete snapshot is not read again");
            CompileHistory.DomainLoadedUtc = t.AddMinutes(2);
            Assert.IsTrue(PlayModeReport(new[] { thrusters }, t.AddMinutes(2).AddSeconds(5), Stamp(old, 900)));
            Assert.AreEqual(SourceFreshness.Kind.Fresh, Classify(CompileHistory.Publish(), Csharp, old, DateTime.UtcNow, thrusters));
        }

        [Test]
        public void CaptureVersions_KeepsTimeAndLengthOfFilesWrittenBeforeTheAnchor()
        {
            _temp = Path.Combine(Path.GetTempPath(), "mcp-capture-" + Guid.NewGuid().ToString("N"));
            var anchor = DateTime.UtcNow;
            var old = Touch("Assets/Scripts/ShipController.cs", anchor.AddDays(-2));
            File.AppendAllText(old, "\n// thrusters");
            File.SetLastWriteTimeUtc(old, anchor.AddDays(-2));
            var newer = Touch("Assets/Scripts/Thrusters.cs", anchor.AddHours(1));
            var entries = new[]
            {
                new SourceFreshness.Entry { Path = Ship, Physical = old, Assembly = Csharp },
                new SourceFreshness.Entry { Path = "Assets/Scripts/Thrusters.cs", Physical = newer, Assembly = Csharp },
                new SourceFreshness.Entry { Path = "Assets/Scripts/Missing.cs", Physical = Path.Combine(_temp, "Assets", "Scripts", "Missing.cs"), Assembly = Csharp },
            };
            var captured = SourceFreshness.CaptureVersions(entries, anchor.Ticks, TimeSpan.FromSeconds(10));
            Assert.IsTrue(captured.Complete);
            CollectionAssert.AreEquivalent(new[] { Ship }, captured.Versions.Keys);
            Assert.AreEqual(anchor.AddDays(-2).Ticks, captured.Versions[Ship].Ticks);
            Assert.AreEqual(new FileInfo(old).Length, captured.Versions[Ship].Length);
            Assert.AreEqual(Csharp, captured.Versions[Ship].Assembly);
            Assert.AreEqual(Csharp, captured.Versions[Ship].Owner);

            var late = SourceFreshness.CaptureVersions(entries, anchor.Ticks, TimeSpan.FromTicks(-1));
            Assert.IsFalse(late.Complete, "out of time before the first entry");
            Assert.AreEqual(0, late.Versions.Count);
        }

        [Test]
        public void CaptureListedInputs_AddsImportedDefinitionFilesNoAssemblyLists()
        {
            // An .asmref and an .asmdef that is not compiled for the editor are in the
            // source map with no assembly, so the capture reads them too.
            _temp = Path.Combine(Path.GetTempPath(), "mcp-inputs-" + Guid.NewGuid().ToString("N"));
            var old = DateTime.UtcNow.AddDays(-2);
            const string hull = "Assets/Scripts/Ship/Hull.cs", shipAsmdef = "Assets/Scripts/Ship/SpaceGame.Ship.asmdef",
                ext = "Assets/Plugins/Ext/Ext.asmref", android = "Assets/Plugins/Android/AndroidOnly.asmdef", unimported = "Assets/Plugins/New/New.asmref";
            foreach (var f in new[] { Ship, hull, shipAsmdef, ext, android, unimported }) Touch(f, old);
            var roots = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(Path.Combine(_temp, "Assets"), "Assets") };
            var assemblies = new[]
            {
                new KeyValuePair<string, List<string>>(Csharp, new List<string> { Ship, "Packages/com.unity.ugui/Runtime/Text.cs" }),
                new KeyValuePair<string, List<string>>("SpaceGame.Ship", new List<string> { hull, shipAsmdef }),
            };
            var definitions = new[] { ext, android, shipAsmdef, unimported, "Packages/com.unity.ugui/Runtime/UnityEngine.UI.asmdef" };
            CompileHistory.InputCapture Capture(ICollection<string> skip) => SourceFreshness.CaptureListedInputs(_temp, roots, assemblies, definitions,
                p => p != unimported, p => p == ext ? "SpaceGame.Ship" : null, skip, DateTime.UtcNow.Ticks, TimeSpan.FromSeconds(10));
            var capture = Capture(Array.Empty<string>());
            Assert.IsTrue(capture.Complete);
            CollectionAssert.AreEquivalent(new[] { Ship, hull, shipAsmdef, ext, android }, capture.Versions.Keys);
            Assert.AreEqual("SpaceGame.Ship", capture.Versions[shipAsmdef].Assembly);
            Assert.IsNull(capture.Versions[ext].Assembly, "tracked with no assembly, like the source map");
            Assert.AreEqual("SpaceGame.Ship", capture.Versions[ext].Owner, "the assembly its folder compiles into");
            Assert.IsNull(capture.Versions[android].Owner);
            Assert.AreEqual(Csharp, capture.Versions[Ship].Owner);

            CollectionAssert.AreEquivalent(new[] { hull, shipAsmdef, android }, Capture(new[] { Ship, ext }).Versions.Keys, "what the snapshot holds is skipped");
        }

        [Test]
        public void CaptureCompileInputs_ReadsTheInputsTheSourceMapTracks()
        {
            // Sources and asmdefs of the editor assemblies, plus imported .asmref
            // files and other .asmdef files (tracked with no assembly).
            var map = SourceFreshness.BuildMap();
            var capture = SourceFreshness.CaptureCompileInputs(DateTime.UtcNow.AddDays(1).Ticks, Array.Empty<string>(), TimeSpan.FromSeconds(30));
            Assert.IsTrue(capture.Complete);
            var onDisk = map.Entries.Where(e => File.Exists(e.Physical)).ToList();
            Assert.Greater(onDisk.Count, 0);
            CollectionAssert.AreEquivalent(onDisk.Select(e => e.Path.ToLowerInvariant()), capture.Versions.Keys.Select(k => k.ToLowerInvariant()));
            foreach (var e in onDisk)
            {
                var v = capture.Versions[e.Path];
                Assert.AreEqual(e.Assembly, v.Assembly, e.Path);
                if (e.Assembly != null) Assert.AreEqual(e.Assembly, v.Owner, e.Path);
            }

            var skip = new HashSet<string>(onDisk.Skip(1).Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
            var rest = SourceFreshness.CaptureCompileInputs(DateTime.UtcNow.AddDays(1).Ticks, skip, TimeSpan.FromSeconds(30));
            CollectionAssert.AreEquivalent(new[] { onDisk[0].Path.ToLowerInvariant() }, rest.Versions.Keys.Select(k => k.ToLowerInvariant()));
        }

        [UnityTest]
        public IEnumerator Waiter_ACompileRunningBeforeTheRequest_IsNotReportedAsItsCompile()
        {
            var request = DateTime.UtcNow;
            CompileHistory.OnStarted(request.AddSeconds(-5), false);
            CompileHistory.OnAssemblyFinished("Library/ScriptAssemblies/Game.dll", Enumerable.Empty<Dictionary<string, object>>());
            CompileHistory.OnFinished(request.AddSeconds(1));

            var wait = CompilationWaiter.WaitForCompilationAsync(20, requestIfNoneStarts: false, notBeforeUtc: request);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!wait.IsCompleted && sw.Elapsed.TotalSeconds < 15) yield return null;
            Assert.IsTrue(wait.IsCompleted);
            Assert.IsFalse(wait.Result.Compiled, "it started before the request");
            Assert.IsFalse(wait.Result.ToDict().ContainsKey("compiledAssemblies"));

            CompileHistory.OnStarted(request.AddSeconds(2), false);
            CompileHistory.OnAssemblyFinished("Library/ScriptAssemblies/Game.dll", Enumerable.Empty<Dictionary<string, object>>());
            CompileHistory.OnFinished(request.AddSeconds(3));
            wait = CompilationWaiter.WaitForCompilationAsync(20, requestIfNoneStarts: false, notBeforeUtc: request);
            sw.Restart();
            while (!wait.IsCompleted && sw.Elapsed.TotalSeconds < 15) yield return null;
            Assert.IsTrue(wait.IsCompleted);
            Assert.IsTrue(wait.Result.Compiled);
            CollectionAssert.AreEqual(new[] { "Game" }, wait.Result.Assemblies);
        }

        [Test]
        public void Outcome_ListsCompiledAssemblies_AndTheNoCompileNotePointsAtForce()
        {
            var compiled = new CompilationOutcome { Compiled = true };
            compiled.Assemblies.Add("Game");
            CollectionAssert.AreEqual(new object[] { "Game" }, (List<object>)compiled.ToDict()["compiledAssemblies"]);
            var none = new CompilationOutcome().ToDict();
            Assert.IsFalse(none.ContainsKey("compiledAssemblies"));
            StringAssert.Contains("force:true", (string)none["note"]);
        }

        // ── On-disk sweep ──────────────────────────────────────────

        private string Touch(string relative, DateTime? modified)
        {
            var full = Path.Combine(_temp, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, "// test");
            if (modified != null) File.SetLastWriteTimeUtc(full, modified.Value);
            return full;
        }

        [Test]
        public void Sweep_FindsStaleDeletedAndUnimportedSources_SkippingIgnoredFolders()
        {
            _temp = Path.Combine(Path.GetTempPath(), "mcp-freshness-" + Guid.NewGuid().ToString("N"));
            var now = DateTime.UtcNow;
            var map = new SourceFreshness.SourceMap { ProjectRoot = _temp };
            var assets = Path.Combine(_temp, "Assets");
            map.Roots.Add(new KeyValuePair<string, string>(assets, "Assets"));
            void Mapped(string logical, DateTime? modified)
            {
                var physical = Path.Combine(_temp, logical);
                if (modified != null) Touch(logical, modified);
                map.Entries.Add(new SourceFreshness.Entry { Path = logical, Physical = physical, Assembly = "Game" });
                map.Compiled.Add(logical);
            }
            Mapped("Assets/Old.cs", now.AddMinutes(-20));
            Mapped("Assets/Edited.cs", now.AddMinutes(-1));
            Mapped("Assets/Gone.cs", null);
            Touch("Assets/Sub/New.cs", now);
            Touch("Assets/Sub/Runtime.asmdef", now);
            Touch("Assets/Sub/Target.asmref", now);
            Touch("Assets/Sub/Known.asmref", now);
            map.KnownScripts.Add("Assets/Sub/Known.asmref");
            Touch("Assets/Known.cs", now);
            map.KnownScripts.Add("Assets/Known.cs");
            Touch("Assets/Samples~/Ignored.cs", now);
            Touch("Assets/.hidden/Ignored.cs", now);

            var b = Baseline(now.AddHours(-1), ("Game", now.AddMinutes(-10)));
            var r = SourceFreshness.Sweep(map, b, now, TimeSpan.FromSeconds(10), walk: true);

            CollectionAssert.AreEquivalent(new[] { "Assets/Edited.cs", "Assets/Gone.cs" }, r.Stale.Select(f => f.Path));
            Assert.AreEqual(SourceFreshness.Kind.Deleted, r.Stale.Single(f => f.Path == "Assets/Gone.cs").Kind);
            CollectionAssert.AreEquivalent(new[] { "Assets/Sub/New.cs", "Assets/Sub/Runtime.asmdef", "Assets/Sub/Target.asmref" }, r.NotImported);
            Assert.IsFalse(r.Fresh);
            Assert.AreEqual(5, r.PendingCount);
            Assert.IsFalse(r.Truncated);

            var d = SourceFreshness.Describe(r);
            Assert.AreEqual(false, d["fresh"]);
            Assert.AreEqual(5, d["pending"]);
            StringAssert.Contains("refresh_assets", (string)d["note"]);
        }

        [Test]
        public void TimestampPollsRetainIncompleteInventoryUntilAnotherFullWalk()
        {
            var map = new SourceFreshness.SourceMap();
            map.Roots.Add(new KeyValuePair<string, string>(Path.GetTempPath(), "Assets"));
            var now = DateTime.UtcNow;
            var baseline = Baseline(now);
            var previous = SourceFreshness.Sweep(map, baseline, now, TimeSpan.FromTicks(-1), walk: true);
            for (int i = 0; i < 2; i++)
            {
                var poll = SourceFreshness.Sweep(map, baseline, now, TimeSpan.FromSeconds(1), walk: false);
                SourceFreshness.CarryInventory(map, poll, previous);
                Assert.IsTrue(poll.Truncated);
                Assert.IsFalse(poll.Fresh);
                previous = poll;
            }

            map.Roots.Clear();
            var full = SourceFreshness.Sweep(map, baseline, now, TimeSpan.FromSeconds(1), walk: true);
            var next = new SourceFreshness.Report();
            SourceFreshness.CarryInventory(map, next, full);
            Assert.IsTrue(next.Fresh);
            var changedMap = new SourceFreshness.Report();
            SourceFreshness.CarryInventory(new SourceFreshness.SourceMap(), changedMap, full);
            Assert.IsFalse(changedMap.Fresh);
        }

        [Test]
        public void InvalidatedInventoryRejectsLateMapBuildsQuickChecksAndSweepPublication()
        {
            var cache = new SourceFreshness.InventoryCache();
            var generation = cache.Generation;
            var old = new SourceFreshness.SourceMap();
            cache.Install(generation, old);
            Assert.IsTrue(cache.Publish(old, new SourceFreshness.Report(), out _));
            Assert.IsTrue(cache.Published.Fresh);

            Assert.IsTrue(cache.Invalidate());
            Assert.IsFalse(cache.Published.Fresh);
            Assert.IsTrue(cache.Published.InventoryPending);
            cache.Install(generation, old);
            Assert.IsNull(cache.Map, "a map build begun before invalidation cannot reinstate its inventory");
            Assert.IsFalse(cache.Publish(old, new SourceFreshness.Report(), out _));
            Assert.IsFalse(cache.QuickResult(old, new SourceFreshness.Report()).Fresh);

            var current = new SourceFreshness.SourceMap();
            cache.Install(cache.Generation, current);
            Assert.IsFalse(cache.Published.Fresh, "building the map alone did not complete its disk walk");
            Assert.IsFalse(cache.Publish(old, new SourceFreshness.Report(), out _));
            Assert.IsTrue(cache.Publish(current, new SourceFreshness.Report(), out var changed));
            Assert.IsTrue(changed, "the first result for the new generation must republish status");
            Assert.IsTrue(cache.Published.Fresh);
            Assert.IsFalse(cache.Publish(old, new SourceFreshness.Report { Truncated = true }, out _));
            Assert.IsTrue(cache.Published.Fresh);
        }

        [TestCase(true, false, "importing")]
        [TestCase(false, true, "compiling")]
        public void PendingRefreshRefusesBeforeStartingTheInventory(bool updating, bool compiling, string state)
        {
            SourceFreshness.ProbeOverride = () => throw new InvalidOperationException("Unexpected source inventory");
            var response = SourceFreshness.EnsureFresh(updating, compiling);
            Assert.AreEqual(ToolErrorCodes.StaleAssemblies, response["code"]);
            Assert.AreEqual(state, response["refreshState"]);
            Assert.AreEqual(false, response["compileRequested"]);
        }

        [Test]
        public void Sweep_ReloadPending_WhenARebuiltAssemblyIsNewerThanTheLoadedDomain()
        {
            _temp = Path.Combine(Path.GetTempPath(), "mcp-freshness-" + Guid.NewGuid().ToString("N"));
            var now = DateTime.UtcNow;
            Touch("Library/ScriptAssemblies/Game.dll", now.AddSeconds(-5));
            Touch("Library/ScriptAssemblies/Old.dll", now.AddMinutes(-5));
            var map = new SourceFreshness.SourceMap { ProjectRoot = _temp };
            var b = Baseline(now.AddHours(-1));
            b.DomainLoadedTicks = now.AddMinutes(-1).Ticks;
            b.RebuiltSinceLoad.AddRange(new[] { "Game", "Old" });
            var r = SourceFreshness.Sweep(map, b, now, TimeSpan.FromSeconds(10), walk: false);
            CollectionAssert.AreEqual(new[] { "Game" }, r.ReloadPendingAssemblies);
            Assert.IsTrue(r.Blocking);
            Assert.IsFalse(r.Fresh);
        }

        // ── An import stands for its assembly ──────────────────────

        private const string RuntimeAsm = "SpaceGame.Runtime", EditorAsm = "SpaceGame.Editor";
        private const string Hull = "Packages/com.example.space/Runtime/Hull.cs", Cargo = "Packages/com.example.space/Runtime/Cargo.cs",
            Radar = "Packages/com.example.space/Runtime/Radar.cs", RuntimeAsmdef = "Packages/com.example.space/Runtime/SpaceGame.Runtime.asmdef",
            Inspector = "Packages/com.example.space/Editor/HullInspector.cs";

        /// <summary>
        /// An updated package copied over with the new files' times: every file is newer than its
        /// assembly's last rebuild, though few changed. Radar.cs is <paramref name="radar"/>.
        /// </summary>
        private static SourceFreshness.Report SweepPackage(CompileHistory.Baseline b, DateTime written, DateTime radar, DateTime now)
        {
            var map = new SourceFreshness.SourceMap();
            foreach (var (path, asm) in new[] { (Hull, RuntimeAsm), (Cargo, RuntimeAsm), (Radar, RuntimeAsm), (RuntimeAsmdef, RuntimeAsm), (Inspector, EditorAsm) })
                map.Entries.Add(new SourceFreshness.Entry { Path = path, Physical = path, Assembly = asm });
            return SourceFreshness.Sweep(map, b, now, TimeSpan.FromSeconds(10), walk: false, p => p == Radar ? radar : written);
        }

        private static IEnumerable<string> StalePaths(SourceFreshness.Report r) => r.Stale.Select(f => f.Path);

        [Test]
        public void Sweep_AScriptImportAndALaterSuccessfulCompile_CoverTheOtherScriptsOfItsAssembly()
        {
            // The update rewrote SpaceGame.Runtime with unchanged content: one script
            // imported, the compile checked the assembly and had nothing to rebuild.
            var built = T0.AddMinutes(-10);
            var written = T0.AddMinutes(-5);
            var imported = T0.AddMinutes(-4);
            var b = Baseline(T0.AddHours(-1), (RuntimeAsm, built), (EditorAsm, built));
            var now = T0.AddMinutes(10);
            CollectionAssert.AreEquivalent(new[] { Hull, Cargo, Radar, RuntimeAsmdef, Inspector }, StalePaths(SweepPackage(b, written, written, now)));

            b.Imported[Hull] = new KeyValuePair<long, long>(written.Ticks, imported.Ticks);
            CollectionAssert.AreEquivalent(new[] { Hull, Cargo, Radar, RuntimeAsmdef, Inspector }, StalePaths(SweepPackage(b, written, written, now)),
                "no compile after the import yet");

            b.LastAttemptTicks = T0.AddMinutes(-3).Ticks;
            CollectionAssert.AreEquivalent(new[] { Hull, Cargo, Radar, RuntimeAsmdef, Inspector }, StalePaths(SweepPackage(b, written, written, now)),
                "a failed compile loads nothing");

            b.LastSuccessTicks = T0.AddMinutes(-3).Ticks;
            var r = SweepPackage(b, written, written, now);
            CollectionAssert.AreEquivalent(new[] { RuntimeAsmdef, Inspector }, StalePaths(r),
                "covered: every script of the assembly written before the import; not: its assembly definition, another assembly");
            Assert.AreEqual(built.Ticks, r.Stale.Single(f => f.Path == Inspector).CompiledAsOfTicks);

            // Written after the import: the compile may not have read it.
            r = SweepPackage(b, written, imported.AddSeconds(30), now);
            CollectionAssert.AreEquivalent(new[] { Radar, RuntimeAsmdef, Inspector }, StalePaths(r));
            Assert.AreEqual(imported.Ticks, r.Stale.Single(f => f.Path == Radar).CompiledAsOfTicks, "reported against the time the assembly is covered to");

            // A time in the future is never covered by an earlier import.
            r = SweepPackage(b, written, now.AddHours(1), now);
            Assert.AreEqual(SourceFreshness.Kind.ClockSkew, r.Stale.Single(f => f.Path == Radar).Kind);
        }

        [Test]
        public void AssembliesCheckedAsOf_CountsScriptImportsBeforeTheLastSuccessfulOrAttemptedCompile()
        {
            var map = new SourceFreshness.SourceMap();
            foreach (var (path, asm) in new[] { (Hull, RuntimeAsm), (Cargo, RuntimeAsm), (RuntimeAsmdef, RuntimeAsm), (Inspector, EditorAsm), ("Assets/Scripts/Loose.cs", "") })
                map.Entries.Add(new SourceFreshness.Entry { Path = path, Physical = path, Assembly = asm });
            var b = Baseline(T0.AddHours(-1));
            b.LastSuccessTicks = T0.Ticks;
            b.LastAttemptTicks = T0.AddMinutes(2).Ticks;
            b.Imported[Hull] = new KeyValuePair<long, long>(T0.AddDays(-1).Ticks, T0.AddMinutes(-3).Ticks);
            b.Imported[Cargo] = new KeyValuePair<long, long>(T0.AddDays(-1).Ticks, T0.AddMinutes(-1).Ticks);
            b.Imported[RuntimeAsmdef] = new KeyValuePair<long, long>(T0.AddDays(-1).Ticks, T0.AddSeconds(-30).Ticks);
            b.Imported[Inspector] = new KeyValuePair<long, long>(T0.AddDays(-1).Ticks, T0.AddMinutes(1).Ticks);
            b.Imported["Assets/Scripts/Loose.cs"] = new KeyValuePair<long, long>(T0.AddDays(-1).Ticks, T0.AddMinutes(-2).Ticks);
            b.Imported["Assets/Scripts/Gone.cs"] = new KeyValuePair<long, long>(T0.AddDays(-1).Ticks, T0.AddMinutes(-2).Ticks);

            var success = SourceFreshness.AssembliesCheckedAsOf(map, b);
            CollectionAssert.AreEquivalent(new[] { RuntimeAsm }, success.Keys, "an import after the last successful compile, an assembly definition, no assembly or no longer in the map: no credit");
            Assert.AreEqual(T0.AddMinutes(-1).Ticks, success["spacegame.runtime"], "the latest import, any letter case");

            var attempted = SourceFreshness.AssembliesCheckedAsOf(map, b, attempted: true);
            Assert.AreEqual(T0.AddMinutes(1).Ticks, attempted[EditorAsm], "a failed compile also read it");
        }

        [Test]
        public void History_OneImportPerAssemblyAndASuccessfulCompile_EndFresh()
        {
            // The recorded history, as refresh_assets leaves it: Hull force-imported
            // (Unity re-stamps it), then a compile that rebuilt only another assembly.
            var t = DateTime.UtcNow.AddMinutes(-10);
            SessionStarted(t.AddHours(-1));
            Compile(t, false, ("Library/ScriptAssemblies/" + RuntimeAsm + ".dll", null), ("Library/ScriptAssemblies/" + EditorAsm + ".dll", null));
            var written = t.AddMinutes(1);
            var restamped = t.AddMinutes(2);
            CompileHistory.RecordImports(new[] { new KeyValuePair<string, long>(Hull, restamped.Ticks) }, restamped.AddSeconds(1));
            var now = DateTime.UtcNow;
            var map = new SourceFreshness.SourceMap();
            foreach (var path in new[] { Hull, Cargo, Radar })
                map.Entries.Add(new SourceFreshness.Entry { Path = path, Physical = path, Assembly = RuntimeAsm });
            DateTime Read(string p) => p == Hull ? restamped : written;
            Assert.AreEqual(3, SourceFreshness.Sweep(map, CompileHistory.Publish(), now, TimeSpan.FromSeconds(10), walk: false, Read).Stale.Count);

            Compile(t.AddMinutes(3), false, ("Library/ScriptAssemblies/Other.dll", null));
            var r = SourceFreshness.Sweep(map, CompileHistory.Publish(), now, TimeSpan.FromSeconds(10), walk: false, Read);
            Assert.IsTrue(r.Fresh, MiniJSON.Serialize(SourceFreshness.Describe(r)));
        }

        // ── One scan budget for get_state and the guard ────────────

        private static SourceFreshness.SourceMap PartsMap(int count)
        {
            var map = new SourceFreshness.SourceMap();
            for (var i = 0; i < count; i++)
            {
                var path = $"Assets/Scripts/Parts/ShipPart{i:D3}.cs";
                map.Entries.Add(new SourceFreshness.Entry { Path = path, Physical = path, Assembly = "Assembly-CSharp" });
                map.Compiled.Add(path);
            }
            return map;
        }

        [Test]
        public void QuickCheckAgreesWithThePublishedSweepOnTheSameInventory()
        {
            // About 1650 inputs took 140-166 ms per pass: the check before run_command
            // stopped at 150 ms and called an inventory incomplete that get_state,
            // swept with a larger budget, called fresh.
            var now = DateTime.UtcNow;
            var written = now.AddDays(-3);
            // Passed to these calls only: the background sweep keeps reading the disk.
            DateTime SlowRead(string _)
            {
                var spin = System.Diagnostics.Stopwatch.StartNew();
                while (spin.Elapsed < TimeSpan.FromMilliseconds(1)) { }
                return written;
            }
            var map = PartsMap(400);
            var b = Baseline(now.AddHours(-1));
            var cache = new SourceFreshness.InventoryCache();
            cache.Install(cache.Generation, map);
            Assert.IsTrue(cache.Publish(map, SourceFreshness.Sweep(map, b, now, SourceFreshness.SweepBudget, walk: true, SlowRead), out _));
            Assert.IsTrue(cache.Published.Fresh, MiniJSON.Serialize(SourceFreshness.Describe(cache.Published)));

            var quick = SourceFreshness.QuickCheck(cache, b, now, SlowRead);
            Assert.IsTrue(quick.Fresh, MiniJSON.Serialize(SourceFreshness.Describe(quick)));
            Assert.AreEqual(400, quick.Inputs);
            Assert.AreEqual(0, quick.Unchecked);

            // A sweep given no reader reads the file system: these parts do not exist.
            var disk = SourceFreshness.Sweep(map, b, now, SourceFreshness.SweepBudget, walk: false);
            Assert.AreEqual(400, disk.Stale.Count(f => f.Kind == SourceFreshness.Kind.Deleted));
        }

        [Test]
        public void Sweep_BudgetExhausted_CountsAndSamplesTheUncheckedEntries()
        {
            var map = new SourceFreshness.SourceMap();
            for (var i = 0; i < 7; i++)
                map.Entries.Add(new SourceFreshness.Entry { Path = $"Assets/Scripts/Ship{i}.cs", Physical = $"Ship{i}.cs", Assembly = "Game" });
            var now = DateTime.UtcNow;
            var r = SourceFreshness.Sweep(map, Baseline(now), now, TimeSpan.FromTicks(-1), walk: false);
            Assert.IsTrue(r.Truncated);
            Assert.AreEqual(7, r.Inputs);
            Assert.AreEqual(7, r.Unchecked);
            CollectionAssert.AreEqual(map.Entries.Take(5).Select(e => e.Path), r.UncheckedSample);

            // A walk that cannot start names where it stopped.
            map.Roots.Add(new KeyValuePair<string, string>(Path.Combine(Path.GetTempPath(), "SpaceGame", "Assets"), "Assets"));
            r = SourceFreshness.Sweep(map, Baseline(now), now, TimeSpan.FromTicks(-1), walk: true);
            Assert.AreEqual("Assets", r.UnscannedFolder);
        }

        private static SourceFreshness.Report IncompleteReport()
        {
            var r = new SourceFreshness.Report { Truncated = true, Inputs = 1650, Unchecked = 120, InventoryComplete = true, ScannedTicks = DateTime.UtcNow.Ticks };
            r.UncheckedSample.AddRange(new[] { Ship, "Assets/Scripts/Thrusters.cs" });
            return r;
        }

        [Test]
        public void GuardOnAnIncompleteCheckNamesTheUncheckedInputsAndTheCallThatChecksThem()
        {
            SourceFreshness.ProbeOverride = IncompleteReport;
            var r = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object>(), () => new Dictionary<string, object> { { "success", true } });
            var w = (Dictionary<string, object>)r["staleSources"];
            Assert.AreEqual(0, w["count"]);
            Assert.AreEqual(true, w["truncated"]);
            Assert.AreEqual(1650, w["inputs"]);
            Assert.AreEqual(120, w["unchecked"]);
            CollectionAssert.Contains((List<object>)w["uncheckedSample"], Ship);
            Assert.IsFalse(w.ContainsKey("inventoryPending"));
            var note = (string)w["note"];
            StringAssert.Contains("120 of 1650", note);
            StringAssert.Contains("ensureFresh:true", note);
        }

        [Test]
        public void DescribeReportsAnIncompleteCheckLikeTheGuard()
        {
            var report = IncompleteReport();
            var d = SourceFreshness.Describe(report);
            Assert.AreEqual(false, d["fresh"]);
            Assert.AreEqual(true, d["truncated"]);
            Assert.AreEqual(1650, d["inputs"]);
            Assert.AreEqual(120, d["unchecked"]);
            CollectionAssert.Contains((List<object>)d["uncheckedSample"], Ship);
            SourceFreshness.ProbeOverride = IncompleteReport;
            var r = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object>(), () => new Dictionary<string, object>());
            Assert.AreEqual(((Dictionary<string, object>)r["staleSources"])["note"], d["note"], "get_state and run_command say the same");
            StringAssert.Contains("ensureFresh:true", (string)d["note"]);
        }

        [Test]
        public void QuickCheckBeforeTheNewMapIsWalkedIsPendingNotIncomplete()
        {
            var now = DateTime.UtcNow;
            DateTime Read(string _) => now.AddDays(-3);
            var b = Baseline(now.AddHours(-1));
            var cache = new SourceFreshness.InventoryCache();
            var map = PartsMap(3);
            cache.Install(cache.Generation, map);
            var quick = SourceFreshness.QuickCheck(cache, b, now, Read);
            Assert.IsTrue(quick.InventoryPending);
            Assert.IsFalse(quick.Fresh);
            Assert.AreEqual(0, quick.Unchecked, "every timestamp was checked");

            SourceFreshness.ProbeOverride = () => quick;
            var r = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object>(), () => new Dictionary<string, object>());
            var w = (Dictionary<string, object>)r["staleSources"];
            Assert.AreEqual(true, w["inventoryPending"]);
            StringAssert.Contains("has not finished yet", (string)w["note"]);
            StringAssert.DoesNotContain("within the scan budget", (string)w["note"]);

            cache.Publish(map, SourceFreshness.Sweep(map, b, now, SourceFreshness.SweepBudget, walk: true, Read), out _);
            Assert.IsTrue(SourceFreshness.QuickCheck(cache, b, now, Read).Fresh, "once the walk is published");
        }

        // ── refresh_assets ─────────────────────────────────────────

        private static SourceFreshness.Report StaleReport(params string[] paths)
        {
            var r = new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            foreach (var p in paths)
                r.Stale.Add(new SourceFreshness.Finding { Path = p, Assembly = "Game", Kind = SourceFreshness.Kind.Stale, ModifiedTicks = DateTime.UtcNow.Ticks });
            return r;
        }

        private static IEnumerator Await(object result, Action<Dictionary<string, object>> done, double timeoutSeconds = 30)
        {
            if (result is Task<object> task)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!task.IsCompleted && sw.Elapsed.TotalSeconds < timeoutSeconds) yield return null;
                Assert.IsTrue(task.IsCompleted, "the call did not finish in time");
                result = task.Result;
            }
            done((Dictionary<string, object>)result);
        }

        private static object Refresh(Dictionary<string, object> extra = null)
        {
            var args = new Dictionary<string, object> { { "action", "refresh_assets" } };
            if (extra != null) foreach (var kv in extra) args[kv.Key] = kv.Value;
            return ToolRegistry.Execute("manage_editor", args);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void StrictGuardPreservesAcceptedCheckForSynchronousAndAsyncResults(bool asynchronous)
        {
            int checks = 0;
            SourceFreshness.ProbeOverride = () => ++checks == 1 ? new SourceFreshness.Report() : new SourceFreshness.Report { Truncated = true };
            var receipt = new Dictionary<string, object>();
            var result = SourceFreshness.Guard(new Dictionary<string, object> { { "ensureFresh", true } },
                () => asynchronous ? (object)Task.FromResult<object>(receipt) : receipt);
            if (result is Task<object> task) result = task.GetAwaiter().GetResult();
            Assert.That(result, Is.SameAs(receipt));
            Assert.That(receipt["sourceFreshAtInvocation"], Is.True);
            Assert.That(receipt.ContainsKey("staleSources"), Is.False);
            Assert.That(checks, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator DetachedStrictGuardContinuesRetainedChecksBeforeInvokingOnce()
        {
            int checks = 0, calls = 0;
            var result = SourceFreshness.GuardStrict(() => ++checks < 3
                ? new Dictionary<string, object> { { "code", ToolErrorCodes.FreshnessCheckIncomplete }, { "checkpointRetained", true } }
                : null, () => { calls++; return Task.FromResult<object>(new Dictionary<string, object>()); }, true);
            Assert.That(calls, Is.Zero);
            yield return Await(result, receipt => Assert.That(receipt["sourceFreshAtInvocation"], Is.True));
            Assert.That(checks, Is.EqualTo(3));
            Assert.That(calls, Is.EqualTo(1));
        }

        private static Dictionary<string, object> RetainedCheckpoint() => new Dictionary<string, object>
        {
            { "code", ToolErrorCodes.FreshnessCheckIncomplete }, { "checkpointRetained", true }, { "suggestion", "Resend the same call to continue verification." }
        };

        [UnityTest]
        public IEnumerator SynchronousStrictGuardContinuesRetainedChecksWithinItsBudgetBeforeInvokingOnce()
        {
            int checks = 0, calls = 0;
            var result = SourceFreshness.GuardStrict(() => ++checks < 4 ? RetainedCheckpoint() : null,
                () => { calls++; return new Dictionary<string, object> { { "success", true } }; }, false);
            Assert.That(result, Is.InstanceOf<Task<object>>(), "the call continues the checkpoint itself");
            Assert.That(calls, Is.Zero);
            yield return Await(result, receipt => Assert.That(receipt["sourceFreshAtInvocation"], Is.True));
            Assert.That(checks, Is.EqualTo(4));
            Assert.That(calls, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator SynchronousStrictGuardRefusesOnceItsBudgetIsSpent_NamingDetach()
        {
            int checks = 0, calls = 0;
            long clock = 0;
            var result = SourceFreshness.GuardStrict(() => { checks++; clock += 4_000; return RetainedCheckpoint(); },
                () => { calls++; return new Dictionary<string, object>(); }, false, budgetMs: 10_000, clockMs: () => clock);
            Dictionary<string, object> refusal = null;
            yield return Await(result, r => refusal = r);
            Assert.That(calls, Is.Zero);
            Assert.That(checks, Is.EqualTo(3), "4 s, 8 s, then 12 s: past the 10 s budget");
            Assert.That(refusal["code"], Is.EqualTo(ToolErrorCodes.FreshnessCheckIncomplete));
            Assert.That(refusal["invoked"], Is.False);
            Assert.That(refusal["checkpointRetained"], Is.True, "the next call continues from it");
            Assert.That(refusal["verificationBudgetMs"], Is.EqualTo(10_000L));
            Assert.That(refusal["verificationMs"], Is.EqualTo(12_000L));
            StringAssert.Contains("detach:true", (string)refusal["suggestion"]);

            // A first slice that already spent the budget refuses at once.
            clock = 0;
            result = SourceFreshness.GuardStrict(() => { clock += 20_000; return RetainedCheckpoint(); }, () => { calls++; return null; }, false,
                budgetMs: 10_000, clockMs: () => clock);
            Assert.That(result, Is.InstanceOf<Dictionary<string, object>>());
            StringAssert.Contains("detach:true", (string)((Dictionary<string, object>)result)["suggestion"]);
            Assert.That(calls, Is.Zero);
        }

        [UnityTest]
        public IEnumerator SynchronousStrictGuardReturnsARefusalWithoutACheckpointAsItIs()
        {
            int checks = 0, calls = 0;
            var result = SourceFreshness.GuardStrict(() => ++checks == 1 ? RetainedCheckpoint()
                    : new Dictionary<string, object> { { "code", ToolErrorCodes.StaleAssemblies }, { "compileRequested", true } },
                () => { calls++; return new Dictionary<string, object>(); }, false);
            Dictionary<string, object> refusal = null;
            yield return Await(result, r => refusal = r);
            Assert.That(refusal["code"], Is.EqualTo(ToolErrorCodes.StaleAssemblies));
            Assert.That(refusal["invoked"], Is.False);
            Assert.That(refusal.ContainsKey("verificationBudgetMs"), Is.False);
            Assert.That(calls, Is.Zero);
        }

        [Test]
        public void VerificationBudget_IsTheCallsTimeout_Else30Seconds_AndLeavesTheRunItsWaitWithinTheBridgeDeadline()
        {
            long Budget(Dictionary<string, object> args) => SourceFreshness.VerificationBudgetMs(args, id => 0);
            var extended = new Dictionary<string, object> { ["verificationBudgetMs"] = 600_000L };
            Assert.AreEqual(240_000L, Budget(extended), "reserve the conservative default execution window");
            extended["timeoutMs"] = 10_000L;
            Assert.AreEqual(530_000L, Budget(extended));
            extended["verificationBudgetMs"] = 4_000L;
            Assert.AreEqual(4_000L, Budget(extended));
            extended["timeoutMs"] = 600_000L;
            Assert.AreEqual(0L, Budget(extended), "one verification slice when execution needs the whole deadline");
            extended.Remove("timeoutMs");
            extended["action"] = "replay";
            extended["id"] = "history";
            extended["verificationBudgetMs"] = 600_000L;
            Assert.AreEqual(20_000L, SourceFreshness.VerificationBudgetMs(extended, id => 520_000L));
            Assert.That(Budget(new Dictionary<string, object>()), Is.EqualTo(30_000L));
            Assert.That(Budget(null), Is.EqualTo(30_000L));
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", 90_000.0 } }), Is.EqualTo(90_000L));
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", 0L } }), Is.EqualTo(30_000L));

            // The verification and the run's own wait share the deadline less its margin (9 min).
            var shared = SourceFreshness.BridgeDeadlineMs - SourceFreshness.DeadlineMarginMs;
            Assert.That(shared, Is.EqualTo(540_000L));
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", 270_000L } }), Is.EqualTo(270_000L));
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", 300_000L } }), Is.EqualTo(240_000L));
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", 400_000.0 } }), Is.EqualTo(140_000L), "a 400 s run leaves 140 s");
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", 540_000L } }), Is.Zero, "no room: one slice, then the checkpoint");
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", 1_800_000L } }), Is.Zero);
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", long.MaxValue } }), Is.Zero);
            foreach (var ms in new long[] { 1, 30_000, 120_000, 269_999, 270_000, 270_001, 300_000, 400_000, 539_999 })
                Assert.That(Budget(new Dictionary<string, object> { { "timeoutMs", ms } }) + ms, Is.LessThanOrEqualTo(shared), ms + " ms");

            // run_tests and execute_menu_item wait timeoutSeconds for their run (default 300 s).
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutSeconds", 300 } }), Is.EqualTo(30_000L));
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutSeconds", 520.0 } }), Is.EqualTo(20_000L));
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutSeconds", 3600 } }), Is.Zero);
            Assert.That(Budget(new Dictionary<string, object> { { "timeoutSeconds", 1e30 } }), Is.Zero);
            Assert.That(SourceFreshness.RunWaitMs(new Dictionary<string, object>()), Is.EqualTo(SourceFreshness.DefaultRunWaitMs));
            Assert.That(SourceFreshness.DefaultVerificationBudgetMs + SourceFreshness.DefaultRunWaitMs, Is.LessThanOrEqualTo(shared),
                "a call with the default waits keeps the 30 s budget");
        }

        [Test]
        public void VerificationBudget_OfARunCommandReplay_CountsTheRecordedTimeout()
        {
            var asked = new List<string>();
            long Recorded(string id) { asked.Add(id); return id == "rc-3" ? 520_000L : 0L; }
            var replay = new Dictionary<string, object> { { "action", "replay" }, { "id", "rc-3" } };
            Assert.That(SourceFreshness.RunWaitMs(replay, Recorded), Is.EqualTo(520_000L));
            Assert.That(SourceFreshness.VerificationBudgetMs(replay, Recorded), Is.EqualTo(20_000L), "a recorded 520 s run leaves 20 s");

            // A timeoutMs override is the replay's wait; an unknown id falls back to the default wait.
            replay["timeoutMs"] = 60_000L;
            Assert.That(SourceFreshness.VerificationBudgetMs(replay, Recorded), Is.EqualTo(60_000L));
            var unknown = new Dictionary<string, object> { { "action", "replay" }, { "id", "rc-404" } };
            Assert.That(SourceFreshness.RunWaitMs(unknown, Recorded), Is.EqualTo(SourceFreshness.DefaultRunWaitMs));
            Assert.That(SourceFreshness.RunWaitMs(new Dictionary<string, object> { { "action", "replay" }, { "id", "rc-9" } }, id => throw new InvalidOperationException()),
                Is.EqualTo(SourceFreshness.DefaultRunWaitMs), "a failing lookup never fails the call");
            CollectionAssert.AreEqual(new[] { "rc-3", "rc-3", "rc-404" }, asked, "only a replay without timeoutMs reads the history");
            Assert.That(SourceFreshness.RunWaitMs(new Dictionary<string, object> { { "action", "run" }, { "id", "rc-3" } }, Recorded),
                Is.EqualTo(SourceFreshness.DefaultRunWaitMs));
            Assert.That(asked.Count, Is.EqualTo(3));
        }

        [Test]
        public void SynchronousStrictGuardWithNoBudgetLeft_ChecksOneSlice_AndRefusesAtOnce_NamingTheDeadline()
        {
            int checks = 0, calls = 0;
            var result = SourceFreshness.GuardStrict(() => { checks++; return RetainedCheckpoint(); }, () => { calls++; return null; }, false,
                budgetMs: SourceFreshness.VerificationBudgetMs(new Dictionary<string, object> { { "timeoutMs", 560_000L } }, id => 0), clockMs: () => 0);
            Assert.That(result, Is.InstanceOf<Dictionary<string, object>>(), "no continuation");
            var refusal = (Dictionary<string, object>)result;
            Assert.That(checks, Is.EqualTo(1));
            Assert.That(calls, Is.Zero);
            Assert.That(refusal["code"], Is.EqualTo(ToolErrorCodes.FreshnessCheckIncomplete));
            Assert.That(refusal["invoked"], Is.False);
            Assert.That(refusal["checkpointRetained"], Is.True);
            Assert.That(refusal["verificationBudgetMs"], Is.EqualTo(0L));
            StringAssert.Contains("10-minute deadline", (string)refusal["suggestion"]);
            StringAssert.Contains("detach:true", (string)refusal["suggestion"]);
        }

        [UnityTest]
        public IEnumerator Refresh_ImportsTheStaleSources_OnlyAfterRecordingThePhase()
        {
            var stale = true;
            SourceFreshness.ProbeOverride = () => stale ? StaleReport("Assets/Game/Validator.cs") : new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            string noteAtImport = null;
            IList<string> imported = null;
            AssetRefresh.ImportOverride = paths =>
            {
                noteAtImport = ExecutionLedger.TryGet("req-refresh")?.Note;
                imported = paths;
                stale = false;
            };
            bool? requested = null;
            AssetRefresh.WaitOverride = (request, since) =>
            {
                requested = request;
                var o = new CompilationOutcome { Compiled = true };
                o.Assemblies.Add("Game");
                return Task.FromResult(o);
            };

            ExecutionLedger.Begin("req-refresh", "manage_editor", "sig", DateTime.UtcNow);
            object call;
            using (ExecutionLedger.Enter("req-refresh", null)) call = Refresh();
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);

            CollectionAssert.AreEqual(new[] { "Assets/Game/Validator.cs" }, imported);
            StringAssert.Contains("phase=" + AssetRefresh.CompileRequestedPhase, noteAtImport, "the resume guard is in place before anything is imported");
            Assert.AreEqual(true, requested, "a compile is requested if none starts");
            Assert.AreEqual(true, r["compileRequested"]);
            Assert.AreEqual(true, r["compiled"]);
            CollectionAssert.AreEqual(new object[] { "Game" }, (List<object>)r["compiledAssemblies"]);
            Assert.AreEqual(true, r["fresh"]);
            var f = (Dictionary<string, object>)r["freshness"];
            Assert.AreEqual(1, f["staleBeforeCount"]);
            CollectionAssert.AreEqual(new object[] { "Assets/Game/Validator.cs" }, (List<object>)f["reimported"]);
            Assert.AreEqual(0, f["stillStaleCount"]);
        }

        [UnityTest]
        public IEnumerator Refresh_ResumedAfterItsCompile_OnlyReports_FromTheOriginalStart()
        {
            // The compile reloaded the domain; the bridge (or the detached-job
            // resume) re-sends the call. Something is still stale: re-importing
            // would compile and reload again, forever.
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/StillStale.cs");
            var imports = 0;
            var requests = 0;
            AssetRefresh.ImportOverride = _ => imports++;
            AssetRefresh.RequestCompileOverride = () => requests++;
            var waitedSince = DateTime.MinValue;
            bool? requested = null;
            AssetRefresh.WaitOverride = (request, since) =>
            {
                requested = request;
                waitedSince = since;
                var o = new CompilationOutcome { Compiled = true };
                o.Assemblies.Add("Game");
                return Task.FromResult(o);
            };

            var started = DateTime.UtcNow.AddSeconds(-40);
            var record = new ExecutionLedger.Record
            {
                StartedUtc = started, Tool = "manage_editor", Signature = "sig",
                Note = ExecutionLedger.FormatNote(new Dictionary<string, string>
                {
                    { "phase", AssetRefresh.CompileRequestedPhase }, { "staleBefore", "2" },
                    { "reimported", AssetRefresh.EncodeList(new[] { "Assets/Game/A.cs", "Assets/Game/B;=.cs" }) }, { "reimportedCount", "2" }, { "repair", "" }
                })
            };
            object call;
            using (ExecutionLedger.Enter("req-refresh-resume", record)) call = Refresh(new Dictionary<string, object> { { "force", true } });
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);

            Assert.AreEqual(0, imports, "a resumed refresh never imports again");
            Assert.AreEqual(0, requests, "nor requests another compile, even with force:true");
            Assert.AreEqual(false, requested);
            Assert.AreEqual(started, waitedSince, "only compiles since the ORIGINAL request count");
            Assert.AreEqual(true, r["resumedAfterDomainReload"]);
            Assert.AreEqual(false, r["fresh"]);
            var f = (Dictionary<string, object>)r["freshness"];
            Assert.AreEqual(2, f["staleBeforeCount"]);
            CollectionAssert.AreEqual(new object[] { "Assets/Game/A.cs", "Assets/Game/B;=.cs" }, (List<object>)f["reimported"]);
            Assert.AreEqual(1, f["stillStaleCount"]);
            StringAssert.Contains("OLD code", (string)r["note"]);
        }

        [UnityTest]
        [Category(TestCategories.WritesProjectAssets)]
        public IEnumerator Refresh_ExplicitStylesheetImportsWithoutRequestingCompilation()
        {
            if (!AssetDatabase.IsValidFolder(AssetRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsFreshness");
            var path = AssetRoot + "/Layout.uss";
            File.WriteAllText(path, ".label { color: red; }");
            SourceFreshness.ProbeOverride = () => new SourceFreshness.Report();
            bool? requestIfIdle = null;
            AssetRefresh.WaitOverride = (request, since) =>
            {
                requestIfIdle = request;
                return Task.FromResult(new CompilationOutcome());
            };
            AssetRefresh.RequestCompileOverride = () => Assert.Fail("stylesheet-only import requested compilation");
            Dictionary<string, object> result = null;
            yield return Await(Refresh(new Dictionary<string, object> { { "paths", new List<object> { path } } }), r => result = r);

            Assert.AreEqual(false, requestIfIdle, "the wait must not launch the compiler either");
            Assert.AreEqual(false, result["compileRequested"]);
            CollectionAssert.Contains((List<object>)((Dictionary<string, object>)result["freshness"])["reimported"], path);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<UnityEngine.UIElements.StyleSheet>(path));
        }

        [TestCase("Assets/Foo.cs")]
        [TestCase("Assets/Game.ASMDEF")]
        [TestCase("Assets/Shared.asmref")]
        [TestCase("Assets/Plugin.dll")]
        [TestCase("Assets/csc.rsp")]
        public void Refresh_CompilationInputsStillRequestCompilation(string path)
        {
            Assert.IsTrue(AssetRefresh.IsCompilationInput(path));
        }

        [UnityTest]
        public IEnumerator Refresh_NothingStale_RequestsNoCompile_AndSaysSo()
        {
            SourceFreshness.ProbeOverride = () => new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            var imports = 0;
            AssetRefresh.ImportOverride = _ => imports++;
            bool? requested = null;
            AssetRefresh.WaitOverride = (request, since) => { requested = request; return Task.FromResult(new CompilationOutcome()); };
            Dictionary<string, object> r = null;
            yield return Await(Refresh(), x => r = x);
            Assert.AreEqual(0, imports);
            Assert.AreEqual(false, requested);
            Assert.AreEqual(false, r["compileRequested"]);
            Assert.AreEqual(false, r["compiled"]);
            Assert.AreEqual(true, r["fresh"]);
            StringAssert.Contains("already in the loaded assemblies", (string)r["note"]);
        }

        [UnityTest]
        public IEnumerator Refresh_Force_RequestsACompileEvenWhenNothingIsStale()
        {
            SourceFreshness.ProbeOverride = () => new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            var requests = 0;
            AssetRefresh.RequestCompileOverride = () => requests++;
            AssetRefresh.WaitOverride = (request, since) => Task.FromResult(new CompilationOutcome());
            Dictionary<string, object> r = null;
            yield return Await(Refresh(new Dictionary<string, object> { { "force", true } }), x => r = x);
            Assert.AreEqual(1, requests);
            Assert.AreEqual(true, r["compileRequested"]);
        }

        private static SourceFreshness.Finding StaleScript(string path, string asm, DateTime modified, SourceFreshness.Kind kind = SourceFreshness.Kind.Stale, long imported = 0) =>
            new SourceFreshness.Finding { Path = path, Assembly = asm, Kind = kind, ModifiedTicks = modified.Ticks, ImportedTicks = imported };

        [Test]
        public void ImportTargets_OneScriptPerStaleAssembly_AfterEverythingThatNeedsItsOwnImport()
        {
            var scanned = DateTime.UtcNow;
            var written = scanned.AddMinutes(-5);
            const string thrusters = "Packages/com.example.space/Runtime/Thrusters.cs", tools = "Packages/com.example.space/Editor/ShipTools.cs";
            var r = new SourceFreshness.Report { ScannedTicks = scanned.Ticks };
            r.Stale.Add(StaleScript(Hull, RuntimeAsm, written));
            r.Stale.Add(StaleScript(thrusters, RuntimeAsm, written, imported: written.AddSeconds(1).Ticks)); // this version was imported: it really changed
            r.Stale.Add(StaleScript(Cargo, RuntimeAsm, written));
            r.Stale.Add(StaleScript(RuntimeAsmdef, RuntimeAsm, written));
            r.Stale.Add(StaleScript(Inspector, EditorAsm, written));
            r.Stale.Add(StaleScript(tools, EditorAsm, written));
            r.Stale.Add(StaleScript("Assets/Scripts/Player.cs", Csharp, scanned.AddHours(1), SourceFreshness.Kind.ClockSkew));
            r.Stale.Add(StaleScript("Assets/Scripts/Radar.cs", Csharp, scanned.AddSeconds(1))); // written after the check
            r.Stale.Add(StaleScript("Assets/Scripts/Old.cs", Csharp, DateTime.MinValue, SourceFreshness.Kind.Deleted));
            r.Stale.Add(StaleScript("Assets/Loose.cs", null, written));
            r.NotImported.Add("Assets/Scripts/New.cs");
            r.NotCompiled.Add("Assets/Scripts/Added.cs");
            r.Omitted.Add(new SourceFreshness.Omission { Path = "Assets/Scripts/Player.Partial.cs", Assembly = Csharp });

            CollectionAssert.AreEqual(new[]
            {
                "Assets/Scripts/Requested.cs",
                "Assets/Scripts/New.cs", "Assets/Scripts/Added.cs", "Assets/Scripts/Player.Partial.cs",
                RuntimeAsmdef,
                "Assets/Scripts/Player.cs", "Assets/Scripts/Radar.cs", "Assets/Loose.cs",
                thrusters, Inspector,
                "Assets/Scripts/Old.cs",
            }, AssetRefresh.ImportTargets(r, new[] { "Assets/Scripts/Requested.cs", "Assets/Scripts/New.cs" }));

            // A path the caller names covers its assembly; ensureFresh leaves omissions to the repair.
            CollectionAssert.AreEqual(new[]
            {
                tools, "Assets/Scripts/New.cs", "Assets/Scripts/Added.cs", RuntimeAsmdef,
                "Assets/Scripts/Player.cs", "Assets/Scripts/Radar.cs", "Assets/Loose.cs", thrusters, "Assets/Scripts/Old.cs",
            }, AssetRefresh.ImportTargets(r, new[] { tools }, includeOmitted: false));
        }

        [UnityTest]
        public IEnumerator Refresh_AnUpdatedPackage_ImportsOneScriptPerAssembly_WithinTheCap()
        {
            // 600 rewritten scripts in three assemblies: importing each re-stamped
            // them all, and the cap left most for later calls.
            var scanned = DateTime.UtcNow;
            var stale = new SourceFreshness.Report { ScannedTicks = scanned.Ticks };
            foreach (var asm in new[] { RuntimeAsm, EditorAsm, "SpaceGame.Tests" })
                for (var i = 0; i < 200; i++)
                    stale.Stale.Add(StaleScript($"Packages/com.example.space/{asm}/Part{i:D3}.cs", asm, scanned.AddMinutes(-5)));
            var imported = false;
            SourceFreshness.ProbeOverride = () => imported ? new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks } : stale;
            IList<string> paths = null;
            AssetRefresh.ImportOverride = p => { paths = p; imported = true; };
            AssetRefresh.WaitOverride = (request, since) => Task.FromResult(new CompilationOutcome { Compiled = true });
            Dictionary<string, object> r = null;
            yield return Await(Refresh(), x => r = x);

            CollectionAssert.AreEqual(new[] { "Packages/com.example.space/SpaceGame.Runtime/Part000.cs", "Packages/com.example.space/SpaceGame.Editor/Part000.cs",
                "Packages/com.example.space/SpaceGame.Tests/Part000.cs" }, paths);
            Assert.AreEqual(true, r["fresh"], MiniJSON.Serialize(r));
            var f = (Dictionary<string, object>)r["freshness"];
            Assert.AreEqual(600, f["staleBeforeCount"]);
            Assert.AreEqual(3, f["reimportedCount"]);
            Assert.IsFalse(f.ContainsKey("notReimported"));
            Assert.AreEqual(1, _refreshes, "the asset database refresh went through the seam");
        }

        [UnityTest]
        public IEnumerator Refresh_ResumedAfterACappedImport_StillReportsWhatItLeftOut()
        {
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/StillStale.cs");
            AssetRefresh.ImportOverride = _ => Assert.Fail("a resumed refresh never imports again");
            AssetRefresh.WaitOverride = (request, since) => Task.FromResult(new CompilationOutcome { Compiled = true });
            var record = new ExecutionLedger.Record
            {
                StartedUtc = DateTime.UtcNow.AddSeconds(-40), Tool = "manage_editor", Signature = "sig",
                Note = ExecutionLedger.FormatNote(new Dictionary<string, string>
                {
                    { "phase", AssetRefresh.CompileRequestedPhase }, { "staleBefore", "260" },
                    { "reimported", AssetRefresh.EncodeList(new[] { "Assets/Game/A.cs" }) }, { "reimportedCount", "200" }, { "repair", "" }, { "notReimported", "60" }
                })
            };
            object call;
            using (ExecutionLedger.Enter("req-refresh-capped", record)) call = Refresh();
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);

            var f = (Dictionary<string, object>)r["freshness"];
            Assert.AreEqual(60, f["notReimported"], MiniJSON.Serialize(r));
            StringAssert.Contains("call refresh_assets again for the rest", (string)r["note"]);
            Assert.AreEqual(0, _refreshes, "a resumed refresh does not refresh the asset database again");
        }

        [UnityTest]
        public IEnumerator Refresh_UnknownPath_IsRejected()
        {
            Dictionary<string, object> r = null;
            yield return Await(Refresh(new Dictionary<string, object> { { "paths", new List<object> { "Assets/__nope__/Missing.cs" } } }), x => r = x);
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, code);
        }

        /// <summary>
        /// Unity's compile list as the seams see it: the scripts in <paramref name="missing"/>
        /// are left out until a move brings them back; every step lands in <paramref name="log"/>.
        /// </summary>
        private static void FakePipeline(HashSet<string> missing, List<string> log, Func<string, string, string> moveResult = null)
        {
            SourceFreshness.MissingFromPipelineOverride = paths => paths
                .Where(missing.Contains)
                .Select(p => new SourceFreshness.Omission { Path = p, Guid = "g-" + Path.GetFileNameWithoutExtension(p), Assembly = "Game", AsmdefOwned = true })
                .ToList();
            AssetRefresh.ImportOverride = paths => log.Add("import " + string.Join(",", paths));
            AssetRefresh.MoveOverride = (from, to) =>
            {
                log.Add($"move {from} -> {to}");
                var error = moveResult?.Invoke(from, to) ?? "";
                if (error.Length == 0 && !to.Contains(".mcp-repair")) missing.Remove(to);
                return error;
            };
        }

        private static SourceFreshness.Report OmittedReport(params string[] paths)
        {
            var r = new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            foreach (var p in paths) r.Omitted.Add(new SourceFreshness.Omission { Path = p, Guid = "g", Assembly = "Game", AsmdefOwned = true });
            return r;
        }

        [UnityTest]
        public IEnumerator Refresh_ScriptsTheImportLeavesOutOfTheCompileList_AreReRegisteredByDefault()
        {
            // Imported during a domain unload, the partial
            // never enters Unity's compile list; reimports and clean compiles keep it
            // out, a move brings it back. Also a script the asset database registered
            // without an import result (notImported) ends up the same way.
            const string partial = "Assets/Game/ShopPopup.Leaderboards.cs";
            const string registered = "Assets/Game/Registered.cs";
            var missing = new HashSet<string> { partial, registered };
            var log = new List<string>();
            FakePipeline(missing, log);
            SourceFreshness.ProbeOverride = () =>
            {
                if (log.Count > 0) return new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
                var r = OmittedReport(partial);
                r.NotImported.Add(registered);
                return r;
            };
            AssetRefresh.WaitOverride = (request, since) => { var o = new CompilationOutcome { Compiled = true }; o.Assemblies.Add("Game"); return Task.FromResult(o); };

            ExecutionLedger.Begin("req-repair", "manage_editor", "sig", DateTime.UtcNow);
            object call;
            using (ExecutionLedger.Enter("req-repair", null)) call = Refresh();
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);

            CollectionAssert.AreEqual(new[]
            {
                $"import {registered},{partial}",
                $"move {registered} -> Assets/Game/Registered.mcp-repair.cs", $"move Assets/Game/Registered.mcp-repair.cs -> {registered}",
                $"move {partial} -> Assets/Game/ShopPopup.Leaderboards.mcp-repair.cs", $"move Assets/Game/ShopPopup.Leaderboards.mcp-repair.cs -> {partial}",
            }, log, "imported first, then each still-missing script moved away and straight back");
            var f = (Dictionary<string, object>)r["freshness"];
            var repaired = ((List<object>)f["repaired"]).Cast<Dictionary<string, object>>().ToList();
            CollectionAssert.AreEquivalent(new[] { partial, registered }, repaired.Select(d => (string)d["path"]));
            Assert.IsTrue(repaired.All(d => (bool)d["moved"] && (bool)d["repaired"]), MiniJSON.Serialize(repaired));
            Assert.IsFalse(f.ContainsKey("omittedFromCompilation"));
            StringAssert.Contains("re-registered", (string)r["note"]);
            StringAssert.Contains("repair=" + AssetRefresh.EncodeList(new[] { registered, partial }), ExecutionLedger.TryGet("req-repair").Note, "a resumed call can report the repair");
        }

        [UnityTest]
        public IEnumerator Refresh_RepairOmittedFalse_OnlyReports()
        {
            const string partial = "Assets/Game/ShopPopup.Leaderboards.cs";
            var log = new List<string>();
            FakePipeline(new HashSet<string> { partial }, log);
            SourceFreshness.ProbeOverride = () => OmittedReport(partial);
            AssetRefresh.WaitOverride = (request, since) => Task.FromResult(new CompilationOutcome { Compiled = true });
            Dictionary<string, object> r = null;
            yield return Await(Refresh(new Dictionary<string, object> { { "repairOmitted", false } }), x => r = x);
            CollectionAssert.AreEqual(new[] { "import " + partial }, log, "nothing is moved");
            var f = (Dictionary<string, object>)r["freshness"];
            Assert.IsFalse(f.ContainsKey("repaired"));
            Assert.AreEqual(1, ((List<object>)f["omittedFromCompilation"]).Count);
            StringAssert.Contains("repairOmitted:false", (string)r["note"]);
        }

        [UnityTest]
        public IEnumerator Refresh_ResumedAfterTheRepairsCompile_ReportsTheRepairs_WithoutMovingAgain()
        {
            const string ok = "Assets/Game/A.cs", stuck = "Assets/Game/B.cs";
            SourceFreshness.ProbeOverride = () => OmittedReport(stuck);
            AssetRefresh.ImportOverride = _ => Assert.Fail("a resumed refresh never imports again");
            AssetRefresh.MoveOverride = (_, __) => { Assert.Fail("nor moves again"); return ""; };
            AssetRefresh.WaitOverride = (request, since) => Task.FromResult(new CompilationOutcome { Compiled = true });
            var record = new ExecutionLedger.Record
            {
                StartedUtc = DateTime.UtcNow.AddSeconds(-20), Tool = "manage_editor", Signature = "sig",
                Note = ExecutionLedger.FormatNote(new Dictionary<string, string>
                {
                    { "phase", AssetRefresh.CompileRequestedPhase }, { "staleBefore", "0" },
                    { "reimported", AssetRefresh.EncodeList(new[] { ok, stuck }) }, { "reimportedCount", "2" },
                    { "repair", AssetRefresh.EncodeList(new[] { ok, stuck }) }, { "repairFailed", AssetRefresh.EncodeList(new[] { stuck }) }
                })
            };
            object call;
            using (ExecutionLedger.Enter("req-repair-resume", record)) call = Refresh();
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);
            var repaired = ((List<object>)((Dictionary<string, object>)r["freshness"])["repaired"]).Cast<Dictionary<string, object>>().ToDictionary(d => (string)d["path"], d => (bool)d["repaired"]);
            Assert.AreEqual(true, repaired[ok]);
            Assert.AreEqual(false, repaired[stuck]);
            StringAssert.Contains("did not help", (string)r["note"]);
        }

        [Test]
        public void RepairOmitted_ASecondMoveThatFails_SaysWhereTheFileWasLeft()
        {
            var log = new List<string>();
            FakePipeline(new HashSet<string> { "Assets/Game/P.cs" }, log, (from, to) => to.Contains(".mcp-repair") ? "" : "Destination path is invalid");
            var d = AssetRefresh.RepairOmitted(new[] { "Assets/Game/P.cs" }).Single();
            Assert.AreEqual(false, d["moved"]);
            Assert.AreEqual(false, d["repaired"]);
            Assert.AreEqual("Assets/Game/P.mcp-repair.cs", d["leftAt"]);
            StringAssert.Contains("manage_asset {action:'move', path:'Assets/Game/P.mcp-repair.cs', destination:'Assets/Game/P.cs'}", (string)d["error"]);
        }

        [UnityTest]
        public IEnumerator Refresh_AMoveBackThatFails_IsStillReportedByTheCallResumedAfterTheReload()
        {
            // The move out always compiles, so the re-send after the reload answers.
            // The temporary name compiles fine and the original path is gone, so
            // only the ledger can tell it the user's script is stuck renamed.
            const string stuck = "Assets/Game/P.cs", tmp = "Assets/Game/P.mcp-repair.cs";
            const string moveBack = "manage_asset {action:'move', path:'" + tmp + "', destination:'" + stuck + "'}";
            var log = new List<string>();
            FakePipeline(new HashSet<string> { stuck }, log, (from, to) => to.Contains(".mcp-repair") ? "" : "Destination path is in use");
            SourceFreshness.ProbeOverride = () => log.Count == 0 ? OmittedReport(stuck) : new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            AssetRefresh.WaitOverride = (request, since) => { var o = new CompilationOutcome { Compiled = true }; o.Assemblies.Add("Game"); return Task.FromResult(o); };

            ExecutionLedger.Begin("req-repair-left", "manage_editor", "sig", DateTime.UtcNow);
            object call;
            using (ExecutionLedger.Enter("req-repair-left", null)) call = Refresh();
            Dictionary<string, object> first = null;
            yield return Await(call, x => first = x);
            StringAssert.Contains(moveBack, (string)first["note"]);

            AssetRefresh.ImportOverride = _ => Assert.Fail("a resumed refresh never imports again");
            AssetRefresh.MoveOverride = (_, __) => { Assert.Fail("nor moves again"); return ""; };
            var record = ExecutionLedger.TryGet("req-repair-left");
            using (ExecutionLedger.Enter("req-repair-left", record)) call = Refresh();
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);

            Assert.AreEqual(true, r["resumedAfterDomainReload"]);
            var entry = ((List<object>)((Dictionary<string, object>)r["freshness"])["repaired"]).Cast<Dictionary<string, object>>().Single();
            Assert.AreEqual(stuck, entry["path"]);
            Assert.AreEqual(false, entry["repaired"]);
            Assert.AreEqual(tmp, entry["leftAt"]);
            StringAssert.Contains("Destination path is in use", (string)entry["error"]);
            StringAssert.Contains(moveBack, (string)entry["error"]);
            var note = (string)r["note"];
            StringAssert.Contains($"now at {tmp}", note);
            StringAssert.Contains(moveBack, note);
            StringAssert.DoesNotContain("every script source is in the loaded assemblies", note);
        }

        [UnityTest]
        public IEnumerator Refresh_CanceledBeforeItsImports_NeverImportsOrMovesAScript()
        {
            // unity_cancel answered cancel_requested while the refresh ran (here: during
            // its probe, as it would while it waits out a running compile).
            const string partial = "Assets/Game/ShopPopup.Leaderboards.cs";
            var log = new List<string>();
            FakePipeline(new HashSet<string> { partial }, log);
            var cts = new System.Threading.CancellationTokenSource();
            SourceFreshness.ProbeOverride = () => { cts.Cancel(); return OmittedReport(partial); };
            AssetRefresh.WaitOverride = (request, since) => { Assert.Fail("a canceled refresh waits for no compile"); return Task.FromResult(new CompilationOutcome()); };

            ExecutionLedger.Begin("req-cancel-early", "manage_editor", "sig", DateTime.UtcNow);
            object call;
            using (McpCancellation.Enter("req-cancel-early", cts))
            using (ExecutionLedger.Enter("req-cancel-early", null)) call = Refresh();
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);

            CollectionAssert.IsEmpty(log, "nothing imported, nothing moved");
            Assert.AreEqual(ToolErrorCodes.Canceled, r["code"]);
            Assert.AreEqual(true, r["canceled"]);
            StringAssert.Contains("before refresh_assets force-imported or moved any script", (string)r["error"]);
            StringAssert.DoesNotContain("phase=", ExecutionLedger.TryGet("req-cancel-early").Note ?? "", "no resume phase for work that never started");

            // Already canceled when it starts (a cancel during the wait for a running compile).
            log.Clear();
            using (McpCancellation.Enter("req-cancel-early-2", cts)) call = Refresh();
            yield return Await(call, x => r = x);
            CollectionAssert.IsEmpty(log);
            Assert.AreEqual(ToolErrorCodes.Canceled, r["code"]);
        }

        [UnityTest]
        public IEnumerator Refresh_CanceledDuringItsImports_NeverStartsTheMoves()
        {
            // The moves compile and reload the domain; a failed move back would leave
            // the user's script renamed after the cancel was already acknowledged.
            const string partial = "Assets/Game/ShopPopup.Leaderboards.cs";
            var log = new List<string>();
            FakePipeline(new HashSet<string> { partial }, log);
            var cts = new System.Threading.CancellationTokenSource();
            AssetRefresh.ImportOverride = paths => { log.Add("import " + string.Join(",", paths)); cts.Cancel(); };
            SourceFreshness.ProbeOverride = () => OmittedReport(partial);
            AssetRefresh.WaitOverride = (request, since) => Task.FromResult(new CompilationOutcome { Compiled = true });

            ExecutionLedger.Begin("req-cancel-import", "manage_editor", "sig", DateTime.UtcNow);
            object call;
            using (McpCancellation.Enter("req-cancel-import", cts))
            using (ExecutionLedger.Enter("req-cancel-import", null)) call = Refresh();
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);

            CollectionAssert.AreEqual(new[] { "import " + partial }, log, "imported, never moved");
            Assert.AreEqual(ToolErrorCodes.Canceled, r["code"]);
            Assert.AreEqual(1, r["reimportedCount"]);
            StringAssert.Contains("No script was moved", (string)r["error"]);
            StringAssert.DoesNotContain("repairFailed=", ExecutionLedger.TryGet("req-cancel-import").Note, "no repair was recorded");
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void RepairOmitted_AMiscasedPath_MovesBackToTheAssetsOwnName()
        {
            // Unity's lookups ignore letter case, so moving back to the caller's
            // spelling renamed the file (seen live: Popup.R4.cs became popup.r4.cs).
            if (!AssetDatabase.IsValidFolder(AssetRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsFreshness");
            var path = AssetRoot + "/Partial.txt";
            File.WriteAllText(path, "not a script, so no compile");
            AssetDatabase.ImportAsset(path);
            var miscased = AssetRoot + "/partial.txt";
            var log = new List<string>();
            AssetRefresh.MoveOverride = (from, to) => { log.Add($"{from} -> {to}"); return ""; };
            var d = AssetRefresh.RepairOmitted(new[] { miscased }).Single();
            CollectionAssert.AreEqual(new[] { $"{path} -> {AssetRoot}/Partial.mcp-repair.txt", $"{AssetRoot}/Partial.mcp-repair.txt -> {path}" }, log);
            Assert.AreEqual(path, d["path"]);

            // With Unity's own moves the file keeps its name on disk.
            AssetRefresh.MoveOverride = null;
            var guid = AssetDatabase.AssetPathToGUID(path);
            d = AssetRefresh.RepairOmitted(new[] { miscased }).Single();
            Assert.AreEqual(true, d["moved"], MiniJSON.Serialize(d));
            Assert.AreEqual("Partial.txt", Path.GetFileName(Directory.GetFiles(AssetRoot, "*.txt").Single()));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void MissingFromPipeline_FindsNothing_ForCompiledScriptsAndOtherPaths()
        {
            // The real check (no seam): it picks the user files refresh_assets and
            // manage_asset import move by default, so a false hit renames a healthy script.
            if (!AssetDatabase.IsValidFolder(AssetRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsFreshness");
            var data = AssetRoot + "/Data.txt";
            File.WriteAllText(data, "data");
            AssetDatabase.ImportAsset(data);
            const string compiled = "Packages/com.mcp.unity-mcp/Editor/SourceFreshness.cs";
            CollectionAssert.IsEmpty(SourceFreshness.MissingFromPipeline(new[] { compiled, "Packages/com.mcp.unity-mcp/Editor/sourceFreshness.cs", data, AssetRoot + "/Missing.cs", null }));
            CollectionAssert.IsEmpty(SourceFreshness.MissingFromPipeline(null));
        }

        [Test]
        public void ScriptNote_SaysWhyAScriptIsNotCompiled()
        {
            StringAssert.Contains("lists the script", SourceFreshness.ScriptNote(SourceFreshness.ScriptState.Compiled, typeof(MonoScript)));
            StringAssert.Contains("refresh_assets", SourceFreshness.ScriptNote(SourceFreshness.ScriptState.NeverImported, null));
            var held = SourceFreshness.ScriptNote(SourceFreshness.ScriptState.NotAScript, typeof(DefaultAsset));
            StringAssert.Contains("DefaultAsset", held);
            StringAssert.DoesNotContain("omittedFromCompilation", held);
            StringAssert.Contains("omittedFromCompilation", SourceFreshness.ScriptNote(SourceFreshness.ScriptState.Uncompiled, typeof(MonoScript)));
        }

        [Test]
        public void ManageAssetImport_AScriptLeftOutOfTheCompileList_IsReRegistered()
        {
            const string path = "Packages/com.mcp.unity-mcp/Editor/SourceFreshness.cs";
            var log = new List<string>();
            FakePipeline(new HashSet<string> { path }, log);
            var script = AssetTools.ImportedScript(path, repair: true);
            Assert.AreEqual(2, log.Count, string.Join("\n", log));
            var repair = (Dictionary<string, object>)script["repair"];
            Assert.AreEqual(true, repair["repaired"]);
            StringAssert.Contains("re-registered", (string)script["note"]);

            log.Clear();
            FakePipeline(new HashSet<string> { path }, log);
            script = AssetTools.ImportedScript(path, repair: false);
            Assert.AreEqual(0, log.Count, "repairOmitted:false moves nothing");
            Assert.IsFalse(script.ContainsKey("repair"));
        }

        // ── Guard on code-running tools ────────────────────────────

        [Test]
        public void Guard_StaleSources_AreReportedOnTheResult()
        {
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/Validator.cs");
            var r = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object>(), () => new Dictionary<string, object> { { "success", true } });
            var w = (Dictionary<string, object>)r["staleSources"];
            Assert.AreEqual(1, w["count"]);
            CollectionAssert.AreEqual(new object[] { "Assets/Game/Validator.cs" }, (List<object>)w["sample"]);
            StringAssert.Contains("PREVIOUS code", (string)w["note"]);
        }

        [Test]
        public void Guard_FreshSources_LeaveTheResultAlone()
        {
            SourceFreshness.ProbeOverride = () => new SourceFreshness.Report();
            var r = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object>(), () => new Dictionary<string, object> { { "success", true } });
            Assert.IsFalse(r.ContainsKey("staleSources"));
        }

        [UnityTest]
        public IEnumerator Guard_AsyncResult_GetsTheWarningToo()
        {
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/Validator.cs");
            var call = SourceFreshness.Guard(new Dictionary<string, object>(), () => Task.FromResult<object>(new Dictionary<string, object> { { "success", true } }));
            Dictionary<string, object> r = null;
            yield return Await(call, x => r = x);
            Assert.IsTrue(r.ContainsKey("staleSources"));
        }

        [Test]
        public void Guard_EnsureFresh_RefusesWithoutRunning_AndStartsTheCompile()
        {
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/Validator.cs");
            IList<string> imported = null;
            var requests = 0;
            AssetRefresh.ImportOverride = p => imported = p;
            AssetRefresh.RequestCompileOverride = () => requests++;
            var ran = false;
            var r = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object> { { "ensureFresh", true }, { "dryRun", true } }, () => { ran = true; return new Dictionary<string, object>(); });
            Assert.AreEqual(false, r["invoked"]);
            Assert.IsFalse(ran, "the code must not run against the previous assembly");
            Assert.IsTrue(ToolError.IsError(r, out var code));
            Assert.AreEqual(ToolErrorCodes.StaleAssemblies, code);
            Assert.AreEqual(true, r["retryable"]);
            Assert.AreEqual(true, r["compileRequested"]);
            CollectionAssert.AreEqual(new[] { "Assets/Game/Validator.cs" }, imported);
            Assert.AreEqual(1, requests);
        }

        [Test]
        public void Guard_EnsureFresh_ReRegistersAnImportedScriptLeftOutOfTheCompileList()
        {
            const string path = "Assets/Game/Registered.cs";
            var log = new List<string>();
            FakePipeline(new HashSet<string> { path }, log);
            var r = new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            r.NotImported.Add(path);
            SourceFreshness.ProbeOverride = () => r;
            AssetRefresh.RequestCompileOverride = () => log.Add("compile");
            var refused = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object> { { "ensureFresh", true } }, () => new Dictionary<string, object>());
            Assert.IsTrue(ToolError.IsError(refused, out _));
            CollectionAssert.AreEqual(new[] { "import " + path, $"move {path} -> Assets/Game/Registered.mcp-repair.cs", $"move Assets/Game/Registered.mcp-repair.cs -> {path}", "compile" }, log);
            Assert.AreEqual(true, ((Dictionary<string, object>)((List<object>)refused["repaired"]).Single())["repaired"]);
        }

        [Test]
        public void Guard_EnsureFresh_NeverRefusesAResumedCall()
        {
            // A menu item that entered play mode was invoked before the reload;
            // its re-send must keep waiting, not claim it was never run.
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/Validator.cs");
            AssetRefresh.ImportOverride = _ => Assert.Fail("a resumed call must not start imports");
            var ran = false;
            var record = new ExecutionLedger.Record { StartedUtc = DateTime.UtcNow.AddSeconds(-5), Tool = "execute_menu_item", Signature = "sig" };
            Dictionary<string, object> r;
            using (ExecutionLedger.Enter("req-refresh-menu", record))
                r = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object> { { "ensureFresh", true } }, () => { ran = true; return new Dictionary<string, object>(); });
            Assert.IsTrue(ran);
            Assert.IsFalse(ToolError.IsError(r, out _));
            Assert.IsTrue(r.ContainsKey("staleSources"));
        }

        [Test]
        public void Guard_EnsureFresh_OmissionsOnly_RunsTheCall()
        {
            var r = new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
            r.Omitted.Add(new SourceFreshness.Omission { Path = "Assets/Game/Popup.Leaderboards.cs", Assembly = "Game" });
            SourceFreshness.ProbeOverride = () => r;
            AssetRefresh.ImportOverride = _ => Assert.Fail("a compile cannot fix an omission");
            AssetRefresh.RequestCompileOverride = () => Assert.Fail("a compile cannot fix an omission");
            var ran = false;
            var result = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object> { { "ensureFresh", true } }, () => { ran = true; return new Dictionary<string, object>(); });
            Assert.IsTrue(ran);
            Assert.IsFalse(result.ContainsKey("staleSources"));
        }

        [Test]
        public void Guard_EnsureFresh_CompileFailedOnTheImportedEdit_RefusesWithoutAnotherCompile()
        {
            var t = DateTime.UtcNow.AddMinutes(-2);
            SessionStarted(t.AddHours(-1));
            var edited = t.AddSeconds(-10);
            CompileHistory.RecordImports(new[] { new KeyValuePair<string, long>("Assets/Game/Broken.cs", edited.Ticks) }, t.AddSeconds(-5));
            Compile(t, false, ("Library/ScriptAssemblies/Game.dll", "CS1002: ; expected"));
            SourceFreshness.CompilationFailedOverride = () => true;
            SourceFreshness.Report StaleAt(DateTime modified)
            {
                var r = new SourceFreshness.Report { ScannedTicks = DateTime.UtcNow.Ticks };
                r.Stale.Add(new SourceFreshness.Finding { Path = "Assets/Game/Broken.cs", Assembly = "Game", Kind = SourceFreshness.Kind.Stale, ModifiedTicks = modified.Ticks });
                return r;
            }
            SourceFreshness.ProbeOverride = () => StaleAt(edited);
            AssetRefresh.ImportOverride = _ => Assert.Fail("that version was already imported and compiled");
            AssetRefresh.RequestCompileOverride = () => Assert.Fail("another compile cannot load it");
            var ran = false;
            var refused = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object> { { "ensureFresh", true } }, () => { ran = true; return new Dictionary<string, object>(); });
            Assert.IsFalse(ran);
            Assert.IsTrue(ToolError.IsError(refused, out var code), MiniJSON.Serialize(refused));
            Assert.AreEqual(ToolErrorCodes.StaleAssemblies, code);
            Assert.AreEqual(false, refused["retryable"]);
            Assert.AreEqual(true, refused["compilationFailed"]);
            Assert.AreEqual(false, refused["compileRequested"]);

            // Edited again after that compile: a new compile can load it.
            SourceFreshness.ProbeOverride = () => StaleAt(t.AddSeconds(30));
            var requests = 0;
            AssetRefresh.ImportOverride = _ => { };
            AssetRefresh.RequestCompileOverride = () => requests++;
            refused = (Dictionary<string, object>)SourceFreshness.Guard(new Dictionary<string, object> { { "ensureFresh", true } }, () => { ran = true; return new Dictionary<string, object>(); });
            Assert.IsFalse(ran);
            Assert.AreEqual(true, refused["compileRequested"], MiniJSON.Serialize(refused));
            Assert.AreEqual(1, requests);
        }

        [Test]
        public void CompileCanHelp_NotForAScriptThatAFailedCompileReadThroughAnImportIntoItsAssembly()
        {
            var map = new SourceFreshness.SourceMap();
            foreach (var path in new[] { Hull, Cargo })
                map.Entries.Add(new SourceFreshness.Entry { Path = path, Physical = path, Assembly = RuntimeAsm });
            var written = T0.AddMinutes(-5);
            var b = Baseline(T0.AddHours(-1), (RuntimeAsm, T0.AddMinutes(-10)));
            b.Imported[Hull] = new KeyValuePair<long, long>(written.Ticks, T0.AddMinutes(-4).Ticks);
            b.LastAttemptTicks = T0.AddMinutes(-3).Ticks; // that compile failed
            var r = new SourceFreshness.Report();
            r.Stale.Add(StaleScript(Hull, RuntimeAsm, written));
            r.Stale.Add(StaleScript(Cargo, RuntimeAsm, written));
            Assert.IsTrue(SourceFreshness.CompileCanHelp(r, b), "file by file, Cargo was never imported");
            Assert.IsFalse(SourceFreshness.CompileCanHelp(r, b, SourceFreshness.AssembliesCheckedAsOf(map, b, attempted: true)),
                "the failed compile read Cargo too: another one cannot load it");
            r.Stale.Add(StaleScript(Radar, RuntimeAsm, T0.AddMinutes(-2)));
            Assert.IsTrue(SourceFreshness.CompileCanHelp(r, b, SourceFreshness.AssembliesCheckedAsOf(map, b, attempted: true)), "edited after that compile");
        }

        [Test]
        public void ExecuteMenuItem_EnsureFresh_DoesNotInvokeTheItem()
        {
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/Validator.cs");
            AssetRefresh.ImportOverride = _ => { };
            AssetRefresh.RequestCompileOverride = () => { };
            var refused = (Dictionary<string, object>)ToolRegistry.Execute("execute_menu_item", new Dictionary<string, object> { { "menuPath", MenuPath }, { "ensureFresh", true } });
            Assert.IsTrue(ToolError.IsError(refused, out var code), MiniJSON.Serialize(refused));
            Assert.AreEqual(ToolErrorCodes.StaleAssemblies, code);
            Assert.IsFalse(s_MenuInvoked);

            var ran = (Dictionary<string, object>)ToolRegistry.Execute("execute_menu_item", new Dictionary<string, object> { { "menuPath", MenuPath } });
            Assert.IsTrue(s_MenuInvoked);
            Assert.IsTrue(ran.ContainsKey("staleSources"), "it ran the previous code, and says so");
        }

        [UnityTest]
        public IEnumerator RunCommand_StaleSources_RunsButSaysSo_AndEnsureFreshRefuses()
        {
            SourceFreshness.ProbeOverride = () => StaleReport("Assets/Game/Validator.cs");
            AssetRefresh.ImportOverride = _ => { };
            AssetRefresh.RequestCompileOverride = () => { };
            var refused = ToolRegistry.Execute("run_command", new Dictionary<string, object> { { "code", "UnityEngine.Debug.Log(\"stale-code-must-not-run\"); return 1;" }, { "ensureFresh", true }, { "record", false } });
            Dictionary<string, object> r = null;
            yield return Await(refused, x => r = x);
            Assert.IsTrue(ToolError.IsError(r, out var code), MiniJSON.Serialize(r));
            Assert.AreEqual(ToolErrorCodes.StaleAssemblies, code);
            Assert.IsFalse(r.ContainsKey("logs"), "nothing was compiled or run");

            yield return Await(ToolRegistry.Execute("run_command", new Dictionary<string, object> { { "code", "return 41 + 1;" }, { "record", false } }), x => r = x);
            Assert.IsFalse(ToolError.IsError(r, out _), MiniJSON.Serialize(r));
            Assert.IsTrue(r.ContainsKey("staleSources"), MiniJSON.Serialize(r));

            // A dry run executes no project code: no warning.
            yield return Await(ToolRegistry.Execute("run_command", new Dictionary<string, object> { { "code", "return 1;" }, { "dryRun", true }, { "record", false } }), x => r = x);
            Assert.IsFalse(r.ContainsKey("staleSources"));
        }

        // ── Scripts and the compilation pipeline ───────────────────

        [Test]
        public void DescribeScript_NamesTheAssembly_AndWhetherItIsCompiled()
        {
            var d = SourceFreshness.DescribeScript("Packages/com.mcp.unity-mcp/Editor/SourceFreshness.cs");
            Assert.AreEqual("UnityMCP", d["assembly"]);
            Assert.AreEqual(true, d["inCompilation"]);
            Assert.IsFalse(string.IsNullOrEmpty((string)d["guid"]));
            Assert.IsFalse(d.ContainsKey("excludedByAsmdef"));
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void RepairOmitted_MovesAwayAndBack_KeepingTheGuid()
        {
            if (!AssetDatabase.IsValidFolder(AssetRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsFreshness");
            var path = AssetRoot + "/Partial.txt";
            File.WriteAllText(path, "not a script, so no compile");
            AssetDatabase.ImportAsset(path);
            var guid = AssetDatabase.AssetPathToGUID(path);
            var results = AssetRefresh.RepairOmitted(new[] { path });
            Assert.AreEqual(true, results.Single()["moved"], MiniJSON.Serialize(results));
            Assert.AreEqual(true, results.Single()["repaired"], "not a script: nothing for the compile list to miss");
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
            Assert.AreEqual(1, AssetDatabase.FindAssets("Partial", new[] { AssetRoot }).Length, "no temporary copy left behind");
        }

        [Test]
        [Category(TestCategories.WritesProjectAssets)]
        public void ManageAssetImport_OfANonScript_HasNoScriptInfo()
        {
            if (!AssetDatabase.IsValidFolder(AssetRoot)) AssetDatabase.CreateFolder("Assets", "__UnityMcpTestsFreshness");
            var path = AssetRoot + "/Data.txt";
            File.WriteAllText(path, "data");
            var r = (Dictionary<string, object>)ToolRegistry.Execute("manage_asset", new Dictionary<string, object> { { "action", "import" }, { "path", path } });
            Assert.AreEqual(path, r["imported"], MiniJSON.Serialize(r));
            Assert.IsFalse(r.ContainsKey("script"));
        }
    }
}

#endif
