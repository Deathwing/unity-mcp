// SourceFreshness — is every script source on disk in the assemblies the
// editor has loaded?
//
// ready / compilationFailed:false only describe the LAST compile. A script
// edited outside the editor (another agent, git, a shell) is not imported
// until the editor notices: an unfocused editor with Auto Refresh waits for
// focus, and AssetDatabase.Refresh() only rescans what the OS file watcher
// reported. Menu items, run_command and tests then keep running the previous
// assembly while every state flag reads healthy.
//
// A source is STALE when it was modified after the start of the last compile
// whose build of its assembly is loaded (CompileHistory), or after the
// session's first domain load when none did — unless that version of the file
// was imported before a later successful compile (the compiler skips an
// assembly whose sources did not really change), or the file is a script
// written before an import of any script of its assembly that a successful
// compile followed (AssembliesCheckedAsOf). That import makes the compile
// bring the assembly up to date, and the compiler reads every input of an
// assembly it checks from disk, so a script it found nothing to rebuild for
// is the one in the loaded build: a package update or a branch switch that
// rewrote every file but changed a few needs one import per assembly, not one
// per file. This rests on more than the per-file rule (which only needs the
// compiler to notice the file it was given), so assembly definitions and
// references keep the per-file rule. Also reported: sources
// deleted on disk, new scripts the asset database has not imported, future
// timestamps (clockSkew), and a rebuilt assembly that is not loaded yet
// (reloadPending). Scripts Unity imported but left out of their assembly's
// compile are reported apart (omittedFromCompilation): a compile cannot fix
// them, so they never make the editor read as stale. A script in an assembly
// that is not compiled at all (a define-constrained test asmdef) is
// excludedByAsmdef and fine.
//
// Why Unity omits a script (reproduced on 6000.6.4f1): its native code adds a
// script to the compilation pipeline's list only when the script is imported
// for the first time, and the list is updated at that import, before any
// compile. A new .cs imported while the domain is unloading
// (AssemblyReloadEvents.beforeAssemblyReload) gets a GUID but no MonoScript,
// and that add is lost: every later import, Refresh or clean compile leaves it
// out. Moving the asset re-adds it (AssetRefresh.RepairOmitted).
//
// The path → assembly map needs Unity APIs, so it is built on the main thread
// (after each compile and script import). The timestamp sweep needs only
// System.IO: while the MCP server runs, a background timer refreshes a
// published snapshot that get_state and the port file read while the main
// thread is busy.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
#if UNITY_6000_6_OR_NEWER
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
#endif
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.Compilation;

using UnityEngine;

namespace UnityMCP
{
    internal static class SourceFreshness
    {
        internal enum Kind { Fresh, Stale, Deleted, ClockSkew, ContentMismatch }

        internal sealed class Entry
        {
            public string Path;
            public string Physical;
            public string Assembly;
        }

        /// <summary>An imported script that no compiled assembly contains.</summary>
        internal sealed class Omission
        {
            public string Path;
            public string Guid;
            /// <summary>The assembly it belongs to (CompilationPipeline.GetAssemblyNameFromScriptPath).</summary>
            public string Assembly;
            /// <summary>Owned by an .asmdef (vs. a predefined Assembly-CSharp* assembly).</summary>
            public bool AsmdefOwned;
            /// <summary>Latest write of the script or its .meta (≈ when it was added).</summary>
            public long ModifiedTicks;
        }

        internal sealed class SourceMap
        {
            public string ProjectRoot = "";
            public List<Entry> Entries = new();
            /// <summary>Logical paths of every source a compiled assembly contains.</summary>
            public HashSet<string> Compiled = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>Imported scripts, assembly definitions and assembly references under the scanned roots.</summary>
            public HashSet<string> KnownScripts = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>Physical root → logical root ("Assets", "Packages/&lt;name&gt;").</summary>
            public List<KeyValuePair<string, string>> Roots = new();
            public List<Omission> Omitted = new();
            /// <summary>Imported scripts no compile has included yet (added after the last compile).</summary>
            public List<string> NotCompiled = new();
            public int ExcludedByAsmdef;
        }

        internal sealed class Finding
        {
            public string Path;
            public string Assembly;
            public Kind Kind;
            public long ModifiedTicks;
            public long CompiledAsOfTicks;
            public long ImportedTicks;
            public bool MissingPdbDocument;
            public bool CompileInputChecksum;
            public string ExpectedChecksum;
            public string ActualChecksum;
            internal Finding Copy() => (Finding)MemberwiseClone();
        }

        internal sealed class Report
        {
            /// <summary>Stale, deleted and clock-skewed sources.</summary>
            public List<Finding> Stale = new();
            /// <summary>Compilation inputs on disk the asset database has not imported.</summary>
            public List<string> NotImported = new();
            /// <summary>Imported scripts added after the last compile attempt, so not in any assembly yet.</summary>
            public List<string> NotCompiled = new();
            public List<Omission> Omitted = new();
            public int ExcludedByAsmdef;
            public List<string> ReloadPendingAssemblies = new();
            public bool Truncated;
            public bool InventoryPending;
            internal SourceMap InventoryMap;
            internal bool InventoryComplete;
            /// <summary>Compilation inputs in the map.</summary>
            public int Inputs;
            /// <summary>Inputs whose timestamp the sweep did not reach within its budget.</summary>
            public int Unchecked;
            /// <summary>The first few of them.</summary>
            public List<string> UncheckedSample = new();
            /// <summary>Logical folder where the walk for unimported scripts stopped (budget, file cap or read error).</summary>
            public string UnscannedFolder;
            public int Scanned;
            public long NewestSourceTicks;
            public long DomainLoadedTicks;
            public long ScannedTicks;

            public bool ReloadPending => ReloadPendingAssemblies.Count > 0;
            /// <summary>Changed, deleted, unimported or uncompiled sources, or a rebuild not loaded yet: the loaded code is not the code on disk.</summary>
            public bool Blocking => PendingCount > 0 || ReloadPending;
            /// <summary>Every source is in the loaded assemblies. Omissions are reported apart: no compile fixes them.</summary>
            public bool Fresh => !Blocking && !Truncated;
            public int PendingCount => Stale.Count + NotImported.Count + NotCompiled.Count;

            public IEnumerable<string> PendingPaths => Stale.Select(f => f.Path).Concat(NotImported).Concat(NotCompiled);

            internal Report ForChecksumCheck()
            {
                var copy = (Report)MemberwiseClone();
                copy.Stale = Stale.Select(f => f.Copy()).ToList();
                copy.ReloadPendingAssemblies = ReloadPendingAssemblies.ToList();
                return copy;
            }
        }

        private static readonly TimeSpan ClockSkewTolerance = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Time budget of one timestamp sweep: the background sweep behind get_state
        /// and the check before run_command, menu items and tests use the same one,
        /// so both reach the same verdict on the same inventory.
        /// </summary>
        internal static readonly TimeSpan SweepBudget = TimeSpan.FromSeconds(1.5);

        private const int UncheckedSampleSize = 5;

        // ─── Pure classification (unit-tested) ─────────────────────────────

        /// <summary>Freshness of one source given its timestamp (null = missing on disk).</summary>
        /// <param name="assemblyCheckedTicks">
        /// For a script: the latest import into its assembly that a successful compile
        /// followed (<see cref="AssembliesCheckedAsOf"/>); 0 = none, or not a script.
        /// </param>
        internal static Kind Classify(string path, string assembly, long? modifiedTicks, CompileHistory.Baseline baseline, long nowTicks,
            long assemblyCheckedTicks = 0)
        {
            if (modifiedTicks == null) return Kind.Deleted;
            var m = modifiedTicks.Value;
            if (baseline.IsAccounted(path, m)) return Kind.Fresh;
            if (m > nowTicks + ClockSkewTolerance.Ticks) return Kind.ClockSkew;
            var compiledAt = Math.Max(baseline.CompiledAsOf(assembly), assemblyCheckedTicks);
            var importedAt = baseline.ImportedAt(path, m);
            return m > compiledAt || importedAt > compiledAt ? Kind.Stale : Kind.Fresh;
        }

        private static bool IsCSharp(string path) => path != null && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Per assembly of <paramref name="map"/>, the latest recorded import of one of
        /// its scripts that a successful compile started after (with
        /// <paramref name="attempted"/>: any compile, also a failed one). The import
        /// made that compile bring the assembly up to date, and the compiler compares
        /// every input of an assembly it checks with the disk, so each script of the
        /// assembly written before that import is in the build it loaded (or, when
        /// only attempted, was read by a compile that failed) — also when the compiler
        /// found nothing to rebuild. Only .cs files count, on both sides: an assembly
        /// definition or reference changes the build only through its own import.
        /// </summary>
        internal static Dictionary<string, long> AssembliesCheckedAsOf(SourceMap map, CompileHistory.Baseline baseline, bool attempted = false)
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (map == null || baseline == null || baseline.Imported.Count == 0) return result;
            var limit = attempted ? baseline.LastAttemptTicks : baseline.LastSuccessTicks;
            foreach (var e in map.Entries)
            {
                if (string.IsNullOrEmpty(e.Assembly) || !IsCSharp(e.Path) || !baseline.Imported.TryGetValue(e.Path, out var row)) continue;
                var importedAt = row.Value;
                if (importedAt > limit) continue;
                if (!result.TryGetValue(e.Assembly, out var known) || importedAt > known) result[e.Assembly] = importedAt;
            }
            return result;
        }

        /// <summary>The time <see cref="AssembliesCheckedAsOf"/> credits <paramref name="path"/> with (0 for anything but a script).</summary>
        private static long CheckedAsOf(Dictionary<string, long> checkedAsOf, string path, string assembly) =>
            checkedAsOf != null && !string.IsNullOrEmpty(assembly) && IsCSharp(path) && checkedAsOf.TryGetValue(assembly, out var at) ? at : 0;

        /// <summary>
        /// Imported scripts that no compiled assembly contains:
        /// - excluded: their .asmdef assembly is not compiled at all (define
        ///   constraints, platforms) — by design, never reported;
        /// - not compiled yet: added (written or imported) after the last compile
        ///   attempt — the next compile includes them;
        /// - omitted: a compile ran after they were added, successful or not, and
        ///   Unity still leaves them out. Their missing members usually make
        ///   every later compile fail, so a successful rebuild never comes.
        /// </summary>
        internal static void ClassifyUncompiled(IEnumerable<Omission> candidates, ICollection<string> compiledAssemblies, CompileHistory.Baseline baseline,
            List<Omission> omitted, List<string> notCompiled, out int excluded)
        {
            excluded = 0;
            foreach (var c in candidates)
            {
                if (NeverCompiled(c, compiledAssemblies)) excluded++;
                else if (c.ModifiedTicks > Math.Max(baseline.CompiledAsOf(c.Assembly), baseline.LastAttemptTicks)) notCompiled.Add(c.Path);
                else omitted.Add(c);
            }
        }

        /// <summary>
        /// No assembly at all, an asmdef that is not compiled, or a package script
        /// outside any asmdef (packages compile only through asmdefs).
        /// </summary>
        internal static bool NeverCompiled(Omission c, ICollection<string> compiledAssemblies) =>
            string.IsNullOrEmpty(c.Assembly) ||
            (!compiledAssemblies.Contains(c.Assembly) && (c.AsmdefOwned || (c.Path ?? "").StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)));

        internal enum ScriptState { Compiled, NeverImported, NotAScript, Uncompiled }

        /// <summary>
        /// A .cs asset the asset database lists: in a compiled assembly; registered
        /// (it has a GUID) but its import produced nothing, so it needs an import like
        /// a file the asset database never saw; held as something else (e.g. under
        /// StreamingAssets), which never compiles; or a script no assembly contains.
        /// </summary>
        internal static ScriptState ClassifyScript(bool inPipeline, Type mainType) =>
            inPipeline ? ScriptState.Compiled
            : mainType == null ? ScriptState.NeverImported
            : mainType != typeof(MonoScript) ? ScriptState.NotAScript
            : ScriptState.Uncompiled;

        /// <summary>Names Unity's asset database ignores: hidden ('.x'), backup ('x~'), 'cvs', '*.tmp'.</summary>
        internal static bool IsIgnoredName(string name) =>
            string.IsNullOrEmpty(name) || name[0] == '.' || name.EndsWith("~", StringComparison.Ordinal) ||
            string.Equals(name, "cvs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

        internal static string NormalizeAssemblyName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
        }

        // ─── Timestamp sweep (System.IO only: any thread) ──────────────────

        /// <param name="lastWrite">Reads a source's last write time (default File.GetLastWriteTimeUtc; tests pass their own).</param>
        internal static Report Sweep(SourceMap map, CompileHistory.Baseline baseline, DateTime nowUtc, TimeSpan budget, bool walk,
            Func<string, DateTime> lastWrite = null)
        {
            var report = new Report
            {
                Omitted = map.Omitted.ToList(),
                NotCompiled = map.NotCompiled.ToList(),
                ExcludedByAsmdef = map.ExcludedByAsmdef,
                DomainLoadedTicks = baseline.DomainLoadedTicks,
                ScannedTicks = nowUtc.Ticks,
                Inputs = map.Entries.Count
            };
            var sw = Stopwatch.StartNew();
            var now = nowUtc.Ticks;
            lastWrite ??= File.GetLastWriteTimeUtc;
            var checkedAsOf = AssembliesCheckedAsOf(map, baseline);
            for (var i = 0; i < map.Entries.Count; i++)
            {
                if (sw.Elapsed > budget)
                {
                    report.Truncated = true;
                    report.Unchecked = map.Entries.Count - i;
                    report.UncheckedSample = map.Entries.Skip(i).Take(UncheckedSampleSize).Select(x => x.Path).ToList();
                    break;
                }
                var e = map.Entries[i];
                long? modified = null;
                try
                {
                    var t = lastWrite(e.Physical);
                    if (t.Year > 1601) modified = t.Ticks; // 1601 = the file does not exist
                }
                catch { continue; }
                report.Scanned++;
                if (modified is long mt && mt > report.NewestSourceTicks && mt <= now + ClockSkewTolerance.Ticks) report.NewestSourceTicks = mt;
                var covered = CheckedAsOf(checkedAsOf, e.Path, e.Assembly);
                var kind = Classify(e.Path, e.Assembly, modified, baseline, now, covered);
                if (kind == Kind.Fresh) continue;
                report.Stale.Add(new Finding { Path = e.Path, Assembly = e.Assembly, Kind = kind, ModifiedTicks = modified ?? 0,
                    CompiledAsOfTicks = Math.Max(baseline.CompiledAsOf(e.Assembly), covered), ImportedTicks = baseline.ImportedAt(e.Path, modified ?? 0) ?? 0 });
            }

            if (walk && !report.Truncated)
                WalkForUnimported(map, report, sw, budget);
            else if (walk && map.Roots.Count > 0)
                report.UnscannedFolder = map.Roots[0].Value; // the walk did not start
            if (walk)
            {
                report.InventoryMap = map;
                report.InventoryComplete = !report.Truncated;
            }

            foreach (var asm in baseline.RebuiltSinceLoad)
            {
                try
                {
                    var dll = Path.Combine(map.ProjectRoot, "Library", "ScriptAssemblies", asm + ".dll");
                    var t = File.GetLastWriteTimeUtc(dll);
                    if (t.Year > 1601 && t.Ticks > baseline.DomainLoadedTicks) report.ReloadPendingAssemblies.Add(asm);
                }
                catch { }
            }
            return report;
        }

        private static readonly string[] CompilationInputPatterns = { "*.cs", "*.asmdef", "*.asmref" };

        private static void WalkForUnimported(SourceMap map, Report report, Stopwatch sw, TimeSpan budget)
        {
            const int maxFiles = 50000;
            var seen = 0;
            foreach (var root in map.Roots)
            {
                var stack = new Stack<string>();
                stack.Push(root.Key);
                string Logical(string dir) => root.Value + (dir.Length > root.Key.Length ? dir.Substring(root.Key.Length).Replace('\\', '/') : "");
                void Stop(string dir)
                {
                    report.Truncated = true;
                    report.UnscannedFolder ??= Logical(dir);
                }
                while (stack.Count > 0)
                {
                    if (sw.Elapsed > budget || seen > maxFiles) { Stop(stack.Peek()); return; }
                    var dir = stack.Pop();
                    try
                    {
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                        {
                            if (sw.Elapsed > budget) { Stop(dir); return; }
                            if (!IsIgnoredName(Path.GetFileName(sub))) stack.Push(sub);
                        }
                        foreach (var pattern in CompilationInputPatterns)
                        foreach (var file in Directory.EnumerateFiles(dir, pattern))
                        {
                            if (++seen > maxFiles || sw.Elapsed > budget) { Stop(dir); return; }
                            var name = Path.GetFileName(file);
                            if (IsIgnoredName(name) || !CompileHistory.IsScriptSource(name)) continue;
                            var logical = root.Value + file.Substring(root.Key.Length).Replace('\\', '/');
                            if (map.Compiled.Contains(logical) || map.KnownScripts.Contains(logical)) continue;
                            report.NotImported.Add(logical);
                            var modified = File.GetLastWriteTimeUtc(file);
                            if (modified <= new DateTime(report.ScannedTicks, DateTimeKind.Utc) + ClockSkewTolerance)
                                report.NewestSourceTicks = Math.Max(report.NewestSourceTicks, modified.Ticks);
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        // A missing optional root can disappear during package removal. An
                        // inaccessible root cannot establish a complete input inventory.
                        if (!(ex is DirectoryNotFoundException)) Stop(dir);
                    }
                }
            }
        }

        // ─── Path → assembly map (main thread) ─────────────────────────────

        internal sealed class InventoryCache
        {
            private readonly object gate = new object();
            private long generation;
            private string summary;
            private volatile SourceMap map;
            private volatile Report published;

            internal long Generation { get { lock (gate) return generation; } }
            internal SourceMap Map => map;
            internal Report Published => published;

            internal static Report Pending() => new Report
            {
                InventoryPending = true, Truncated = true, ScannedTicks = DateTime.UtcNow.Ticks
            };

            internal bool Invalidate()
            {
                lock (gate)
                {
                    generation++;
                    bool changed = published == null || !published.InventoryPending || summary != null;
                    summary = null;
                    map = null;
                    published = Pending();
                    return changed;
                }
            }

            internal void Install(long startedGeneration, SourceMap candidate)
            {
                lock (gate)
                {
                    if (startedGeneration != generation) return;
                    map = candidate;
                    published = Pending();
                }
            }

            internal bool Publish(SourceMap examined, Report result, out bool changed)
            {
                lock (gate)
                {
                    changed = false;
                    if (examined == null || examined != map) return false;
                    published = result;
                    var next = $"{result.Fresh}|{result.PendingCount}|{result.ReloadPending}|{result.Omitted.Count}|{result.Truncated}";
                    changed = next != summary;
                    summary = next;
                    return true;
                }
            }

            internal Report QuickResult(SourceMap examined, Report result)
            {
                lock (gate) return examined != null && examined == map ? result : Pending();
            }
        }

        private static readonly InventoryCache s_Inventory = new InventoryCache();
        private static Timer s_Timer;
        private static int s_Sweeping;

        /// <summary>The project folder (main thread).</summary>
        private static string ProjectRoot() =>
            Path.GetDirectoryName(Path.GetFullPath(Application.dataPath)) ?? Directory.GetCurrentDirectory();

        /// <summary>
        /// Physical root → logical root of Assets/ and every embedded or local package
        /// (main thread). <paramref name="packagesKnown"/> is false when the package
        /// list was not available yet, so only Assets/ is listed.
        /// </summary>
        internal static List<KeyValuePair<string, string>> EditableRoots(string projectRoot, out bool packagesKnown)
        {
            var roots = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(Path.Combine(projectRoot, "Assets"), "Assets") };
            packagesKnown = false;
            try
            {
                var packages = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages();
                packagesKnown = packages.Length > 0;
                foreach (var p in packages)
                {
                    if (p == null || (p.source != UnityEditor.PackageManager.PackageSource.Embedded && p.source != UnityEditor.PackageManager.PackageSource.Local)) continue;
                    if (string.IsNullOrEmpty(p.resolvedPath) || string.IsNullOrEmpty(p.assetPath)) continue;
                    roots.Add(new KeyValuePair<string, string>(Path.GetFullPath(p.resolvedPath), p.assetPath.Replace('\\', '/')));
                }
            }
            catch { /* package list unavailable: Assets/ only */ }
            return roots;
        }

        internal static bool IsEditable(List<KeyValuePair<string, string>> roots, string logical) =>
            !string.IsNullOrEmpty(logical) && roots.Any(r => logical.StartsWith(r.Value + "/", StringComparison.OrdinalIgnoreCase));

        internal static string PhysicalPath(string projectRoot, List<KeyValuePair<string, string>> roots, string logical)
        {
            if (logical.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return Path.Combine(projectRoot, logical);
            foreach (var r in roots)
                if (logical.StartsWith(r.Value + "/", StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(r.Key, logical.Substring(r.Value.Length + 1));
            return Path.Combine(projectRoot, logical);
        }

        /// <summary>
        /// An imported .asmref, or an .asmdef that no editor assembly has. The source
        /// map tracks these with no assembly (<see cref="BuildMap"/>).
        /// </summary>
        private static bool IsUnownedDefinition(string path, List<KeyValuePair<string, string>> roots, ICollection<string> known, Func<string, bool> imported) =>
            CompileHistory.IsScriptSource(path) && !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
            IsEditable(roots, path) && !known.Contains(path) && imported(path);

        private static bool IsImported(string path) => AssetDatabase.GetMainAssetTypeAtPath(path) != null;

        /// <summary>The assembly whose build contains the scripts of this file's folder, or null.</summary>
        private static string AssemblyOfFolder(string definitionPath)
        {
            try
            {
                var folder = Path.GetDirectoryName(definitionPath)?.Replace('\\', '/');
                return string.IsNullOrEmpty(folder) ? null : NormalizeAssemblyName(CompilationPipeline.GetAssemblyNameFromScriptPath(folder + "/_.cs"));
            }
            catch { return null; }
        }

        /// <summary>
        /// The time and length of every editable compilation input the source map
        /// tracks (sources and assembly definitions of the editor assemblies, and
        /// imported .asmref files and other .asmdef files) written at or before
        /// <paramref name="anchorTicks"/>, except the paths in <paramref name="skip"/>
        /// (main thread). Stops at the budget: the inputs it did not reach are not
        /// in the result, and the capture is not Complete.
        /// </summary>
        internal static CompileHistory.InputCapture CaptureCompileInputs(long anchorTicks, ICollection<string> skip, TimeSpan budget)
        {
            var sw = Stopwatch.StartNew();
            var projectRoot = ProjectRoot();
            var roots = EditableRoots(projectRoot, out var packagesKnown);
            var assemblies = new List<KeyValuePair<string, List<string>>>();
            foreach (var asm in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                var files = asm.sourceFiles.Select(s => s.Replace('\\', '/')).ToList();
                string asmdef = null;
                try { asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(asm.name)?.Replace('\\', '/'); } catch { }
                if (!string.IsNullOrEmpty(asmdef)) files.Add(asmdef);
                assemblies.Add(new KeyValuePair<string, List<string>>(asm.name, files));
            }
            var listed = true;
            var definitions = new List<string>();
            try
            {
                foreach (var path in AssetDatabase.GetAllAssetPaths())
                    if (CompileHistory.IsScriptSource(path) && !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) definitions.Add(path);
            }
            catch { listed = false; /* asset database busy: a later domain load adds them */ }
            var capture = CaptureListedInputs(projectRoot, roots, assemblies, definitions, IsImported, AssemblyOfFolder, skip, anchorTicks, budget - sw.Elapsed);
            capture.Complete &= packagesKnown && listed;
            return capture;
        }

        /// <summary>
        /// <see cref="CaptureCompileInputs"/> without the Unity lookups: the editable
        /// files of each assembly (sources and its .asmdef) under its name, then each
        /// imported definition file no assembly lists, with no assembly and the
        /// owner <paramref name="ownerOf"/> gives it.
        /// </summary>
        internal static CompileHistory.InputCapture CaptureListedInputs(string projectRoot, List<KeyValuePair<string, string>> roots,
            IEnumerable<KeyValuePair<string, List<string>>> assemblies, IEnumerable<string> definitions, Func<string, bool> imported,
            Func<string, string> ownerOf, ICollection<string> skip, long anchorTicks, TimeSpan budget)
        {
            var sw = Stopwatch.StartNew();
            var entries = new List<Entry>();
            var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string logical, string assembly)
            {
                if (seen.Add(logical) && (skip == null || !skip.Contains(logical)))
                    entries.Add(new Entry { Path = logical, Physical = PhysicalPath(projectRoot, roots, logical), Assembly = assembly });
            }
            foreach (var asm in assemblies)
                foreach (var logical in asm.Value)
                    if (IsEditable(roots, logical)) Add(logical, asm.Key);
            foreach (var path in definitions)
            {
                if (!IsUnownedDefinition(path, roots, seen, imported)) continue;
                owners[path] = ownerOf(path);
                Add(path, null);
            }
            var capture = CaptureVersions(entries, anchorTicks, budget - sw.Elapsed);
            foreach (var kv in owners)
                if (capture.Versions.TryGetValue(kv.Key, out var v)) v.Owner = kv.Value;
            return capture;
        }

        /// <summary>
        /// Time and length of each entry written at or before the anchor, within the
        /// budget (System.IO only). Complete when every entry was reached.
        /// </summary>
        internal static CompileHistory.InputCapture CaptureVersions(IEnumerable<Entry> entries, long anchorTicks, TimeSpan budget)
        {
            var capture = new CompileHistory.InputCapture { Complete = true };
            var sw = Stopwatch.StartNew();
            foreach (var e in entries)
            {
                if (sw.Elapsed > budget) { capture.Complete = false; break; }
                try
                {
                    var file = new FileInfo(e.Physical);
                    if (!file.Exists) continue;
                    var ticks = file.LastWriteTimeUtc.Ticks;
                    if (ticks > anchorTicks) continue;
                    capture.Versions[e.Path] = new CompileHistory.AcceptedVersion { Ticks = ticks, Length = file.Length, Assembly = e.Assembly, Owner = e.Assembly };
                }
                catch { }
            }
            return capture;
        }

        /// <summary>Builds the map of every compiled, editable source (Assets/ and embedded or local packages) to its assembly.</summary>
        internal static SourceMap BuildMap()
        {
            var generation = s_Inventory.Generation;
            var projectRoot = ProjectRoot();
            var map = new SourceMap { ProjectRoot = projectRoot };
            map.Roots.AddRange(EditableRoots(projectRoot, out _));

            bool Editable(string logical) => IsEditable(map.Roots, logical);
            string Physical(string logical) => PhysicalPath(projectRoot, map.Roots, logical);

            var compiledNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asm in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                compiledNames.Add(asm.name);
                foreach (var src in asm.sourceFiles)
                {
                    var logical = src.Replace('\\', '/');
                    if (!Editable(logical) || !map.Compiled.Add(logical)) continue;
                    map.Entries.Add(new Entry { Path = logical, Physical = Physical(logical), Assembly = asm.name });
                }
                string asmdef = null;
                try { asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(asm.name)?.Replace('\\', '/'); } catch { }
                if (Editable(asmdef) && map.KnownScripts.Add(asmdef))
                    map.Entries.Add(new Entry { Path = asmdef, Physical = Physical(asmdef), Assembly = asm.name });
            }

            var uncompiled = new List<Omission>();
            var baseline = CompileHistory.Publish();
            try
            {
                foreach (var path in AssetDatabase.GetAllAssetPaths())
                {
                    if (!CompileHistory.IsScriptSource(path) || !Editable(path)) continue;
                    if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        // An imported asmref or a definition outside today's Editor assemblies
                        // also changes the compilation graph. Track it without guessing an owner.
                        if (IsUnownedDefinition(path, map.Roots, map.KnownScripts, IsImported))
                        {
                            map.KnownScripts.Add(path);
                            map.Entries.Add(new Entry { Path = path, Physical = Physical(path) });
                        }
                        continue;
                    }
                    var state = map.Compiled.Contains(path) ? ScriptState.Compiled : ClassifyScript(false, AssetDatabase.GetMainAssetTypeAtPath(path));
                    // Left out of KnownScripts, the walk reports it as notImported.
                    if (state == ScriptState.NeverImported) continue;
                    map.KnownScripts.Add(path);
                    if (state != ScriptState.Uncompiled) continue;
                    var c = new Omission { Path = path, Guid = AssetDatabase.AssetPathToGUID(path) };
                    try
                    {
                        c.Assembly = NormalizeAssemblyName(CompilationPipeline.GetAssemblyNameFromScriptPath(path));
                        c.AsmdefOwned = !string.IsNullOrEmpty(CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(path));
                        var physical = Physical(path);
                        c.ModifiedTicks = Math.Max(File.GetLastWriteTimeUtc(physical).Ticks, File.GetLastWriteTimeUtc(physical + ".meta").Ticks);
                        // A copy that kept an old file time arrived when it was imported.
                        if (baseline.Imported.TryGetValue(path, out var import)) c.ModifiedTicks = Math.Max(c.ModifiedTicks, import.Value);
                    }
                    catch { }
                    uncompiled.Add(c);
                }
            }
            catch { /* asset database busy: no omission check this time */ }
            ClassifyUncompiled(uncompiled, compiledNames, baseline, map.Omitted, map.NotCompiled, out map.ExcludedByAsmdef);

            s_Inventory.Install(generation, map);
            return map;
        }

        // ─── Lifecycle: map upkeep (main thread) + background sweep ────────

        // Walking the editable roots for scripts the asset database has not
        // imported costs a directory listing of the whole tree: done after the
        // map changes and otherwise every WalkInterval, while the per-source
        // timestamp sweep runs on every tick.
        private static readonly TimeSpan WalkInterval = TimeSpan.FromSeconds(45);
        private static SynchronizationContext s_MainContext;
        private static int s_BuildPosted;
        private static bool s_Hooked;
        private static SourceMap s_WalkedMap;
        private static DateTime s_LastWalkUtc;
        private static Action s_OnPublished;

        /// <summary>
        /// Starts the background sweep (main thread; MCPServer.Start): it runs only
        /// while the MCP server does. <paramref name="onChanged"/> runs (any thread)
        /// when the published summary changes, so the port file carries it at once.
        /// </summary>
        internal static void StartBackground(SynchronizationContext mainContext, Action onChanged)
        {
            s_MainContext = mainContext ?? SynchronizationContext.Current;
            s_OnPublished = onChanged;
            s_Inventory.Invalidate();
            if (!s_Hooked)
            {
                s_Hooked = true;
                CompilationPipeline.compilationStarted += _ => MarkMapDirty();
                CompilationPipeline.compilationFinished += _ => MarkMapDirty();
            }
            StopBackground();
            s_Timer = new Timer(_ => Tick(), null, 2000, 5000);
        }

        /// <summary>Stops the background sweep (MCPServer.Stop: domain reload, quit, server stop).</summary>
        internal static void StopBackground()
        {
            try { s_Timer?.Dispose(); } catch { }
            s_Timer = null;
#if UNITY_6000_6_OR_NEWER
            ResetChecksumScan();
#endif
        }

        /// <summary>A script was imported, moved or deleted: rebuild the map before the next sweep.</summary>
        internal static void MarkMapDirty()
        {
            if (s_Inventory.Invalidate())
            {
                try { s_OnPublished?.Invoke(); } catch { }
            }
#if UNITY_6000_6_OR_NEWER
            ResetChecksumScan();
#endif
        }

        private static void PublishReport(SourceMap map, Report report)
        {
            if (!s_Inventory.Publish(map, report, out var changed) || !changed) return;
            try { s_OnPublished?.Invoke(); } catch { }
        }

        // Timer thread. EditorApplication.update can stop ticking in an
        // unfocused editor — exactly when external edits pile up — so the map
        // rebuild is posted to the main thread and the message loop is woken,
        // like MainThreadPump does for tool calls.
        private static void Tick()
        {
            if (s_Inventory.Map != null) { BackgroundSweep(); return; }
            var ctx = s_MainContext;
            if (ctx == null) return;
            if (Interlocked.Exchange(ref s_BuildPosted, 1) == 0)
            {
                ctx.Post(_ =>
                {
                    Interlocked.Exchange(ref s_BuildPosted, 0);
                    if (s_Inventory.Map != null || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
                    try { BuildMap(); } catch { return; }
                    ThreadPool.QueueUserWorkItem(__ => BackgroundSweep());
                }, null);
            }
            EditorWaker.Wake();
        }

        private static void BackgroundSweep()
        {
            if (Interlocked.Exchange(ref s_Sweeping, 1) == 1) return;
            try
            {
                var map = s_Inventory.Map;
                // Mid-compile the answer is about to change anyway.
                var state = EditorStateSampler.Snapshot();
                if (map == null || state.IsCompiling || state.IsUpdating) return;
                var now = DateTime.UtcNow;
                var walk = !ReferenceEquals(map, s_WalkedMap) || now - s_LastWalkUtc >= WalkInterval;
                var report = Sweep(map, CompileHistory.Current, now, SweepBudget, walk);
                if (walk) { s_WalkedMap = map; s_LastWalkUtc = now; }
                else CarryInventory(map, report, s_Inventory.Published);
                PublishReport(map, report);
            }
            catch { }
            finally { Interlocked.Exchange(ref s_Sweeping, 0); }
        }

        /// <summary>Test seam: replaces <see cref="Probe"/> and <see cref="QuickCheck"/>.</summary>
        internal static Func<Report> ProbeOverride;

        /// <summary>
        /// Full check on the main thread: rebuilds the map, sweeps every source and
        /// walks the editable roots for scripts the asset database has not imported.
        /// </summary>
        public static Report Probe() => Probe(out _);

        private static Report Probe(out SourceMap map)
        {
            map = null;
            if (ProbeOverride != null) return ProbeOverride();
            map = BuildMap();
            var now = DateTime.UtcNow;
            var report = Sweep(map, CompileHistory.Publish(), now, TimeSpan.FromSeconds(5), walk: true);
            s_WalkedMap = map;
            s_LastWalkUtc = now;
            if (EditorApplication.isUpdating || EditorApplication.isCompiling || s_Inventory.Map != map)
            {
                // Keep actual findings for import/conflict diagnostics, but never attest to this inventory.
                report.InventoryPending = report.Truncated = true;
                MarkMapDirty();
            }
            else PublishReport(map, report);
            return report;
        }

        /// <summary>
        /// Check right before running user code (main thread): timestamps of the
        /// mapped sources, with the background sweep's budget; new unimported
        /// scripts come from the last background walk.
        /// </summary>
        public static Report QuickCheck()
        {
            if (ProbeOverride != null) return ProbeOverride();
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) return InventoryCache.Pending();
            return QuickCheck(s_Inventory, CompileHistory.Current, DateTime.UtcNow);
        }

        internal static Report QuickCheck(InventoryCache cache, CompileHistory.Baseline baseline, DateTime nowUtc, Func<string, DateTime> lastWrite = null)
        {
            var map = cache.Map;
            if (map == null) return InventoryCache.Pending();
            var cached = cache.Published;
            var report = Sweep(map, baseline, nowUtc, SweepBudget, walk: false, lastWrite);
            CarryInventory(map, report, cached);
            return cache.QuickResult(map, report);
        }

        /// <summary>
        /// Takes the walk for unimported scripts from the last report of the same
        /// map. When this map has not been walked yet, the inventory is pending.
        /// </summary>
        internal static void CarryInventory(SourceMap map, Report report, Report previous)
        {
            report.InventoryMap = map;
            if (previous != null && ReferenceEquals(map, previous.InventoryMap))
            {
                report.InventoryComplete = previous.InventoryComplete;
                report.NotImported.AddRange(previous.NotImported);
                report.UnscannedFolder ??= previous.UnscannedFolder;
            }
            else report.InventoryPending = true;
            if (!report.InventoryComplete) report.Truncated = true;
        }

        /// <summary>The latest background (or probe) result, any thread; null before the first sweep.</summary>
        public static Report Cached
        {
            get
            {
                if (ProbeOverride != null) return ProbeOverride();
                var state = EditorStateSampler.Snapshot();
                return state.IsCompiling || state.IsUpdating ? InventoryCache.Pending() : s_Inventory.Published;
            }
        }

        // ─── Client-facing shapes ──────────────────────────────────────────

        internal static string Iso(long ticks) =>
            ticks <= 0 ? null : new DateTime(ticks, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);

        internal static string Reason(Kind kind) =>
            kind == Kind.ContentMismatch ? "changedSinceCompile" : kind == Kind.Deleted ? "deleted" : kind == Kind.ClockSkew ? "clockSkew" : "modifiedAfterCompile";

        internal static Dictionary<string, object> FindingDict(Finding f)
        {
            var d = new Dictionary<string, object> { { "path", f.Path }, { "assembly", f.Assembly ?? "" }, { "reason", Reason(f.Kind) } };
            if (f.ModifiedTicks > 0) d["modifiedUtc"] = Iso(f.ModifiedTicks);
            if (f.CompiledAsOfTicks > 0) d["compiledAsOfUtc"] = Iso(f.CompiledAsOfTicks);
            if (f.ImportedTicks > 0) d["observedImportUtc"] = Iso(f.ImportedTicks);
            if (f.MissingPdbDocument)
                d["sourceVerification"] = "No document checksum in the paired PDB, and no verified compiler-input digest for this module.";
            if (f.Kind == Kind.Stale && f.ModifiedTicks <= f.CompiledAsOfTicks && f.ImportedTicks > f.CompiledAsOfTicks)
                d["reason"] = "importObservedAfterCompile";
            if (f.ExpectedChecksum != null)
            {
                d[f.CompileInputChecksum ? "compiledInputChecksum" : "pdbChecksum"] = f.ExpectedChecksum;
                d["sourceChecksum"] = f.ActualChecksum;
            }
            return d;
        }

        internal static List<object> OmissionList(IEnumerable<Omission> omitted, int max) =>
            omitted.Take(max).Select(o => (object)new Dictionary<string, object> { { "path", o.Path }, { "guid", o.Guid ?? "" }, { "assembly", o.Assembly ?? "" } }).ToList();

        /// <summary>
        /// Compact freshness summary for get_state, is_compiling, get_project_info,
        /// read_console and the port file (any thread). Null before the first sweep.
        /// <paramref name="fullCheck"/>: the report of an ensureFresh check, whose
        /// note does not point back to ensureFresh.
        /// </summary>
        public static Dictionary<string, object> Describe(Report r, int sample = 5, bool fullCheck = false)
        {
            if (r == null) return null;
            var d = new Dictionary<string, object>
            {
                { "fresh", r.Fresh },
                { "pending", r.PendingCount },
                { "reloadPending", r.ReloadPending }
            };
            var paths = r.PendingPaths.Take(sample).Cast<object>().ToList();
            if (paths.Count > 0) d["sample"] = paths;
            if (r.NewestSourceTicks > 0) d["newestSourceUtc"] = Iso(r.NewestSourceTicks);
            if (r.DomainLoadedTicks > 0) d["domainLoadedUtc"] = Iso(r.DomainLoadedTicks);
            if (r.Omitted.Count > 0) d["omittedFromCompilation"] = r.Omitted.Count;
            AddIncomplete(d, r, sample);
            d["checkedAgeMs"] = Math.Max(0, (long)(DateTime.UtcNow - new DateTime(r.ScannedTicks, DateTimeKind.Utc)).TotalMilliseconds);
            var notes = new List<string>();
            if (r.Truncated || r.InventoryPending) notes.Add(IncompleteNote(r, !fullCheck));
            if (r.PendingCount > 0)
                notes.Add($"{r.PendingCount} script file(s) changed after their assembly was last compiled (or are not imported yet), so run_command, menu items and tests may run the PREVIOUS code. Run manage_editor {{action:'refresh_assets'}} to import and compile them (with compilationFailed:true, fix the compile errors first).");
            else if (r.ReloadPending)
                notes.Add("A rebuilt assembly is not loaded yet (domain reload pending), so run_command, menu items and tests run the PREVIOUS code until it reloads.");
            if (r.Omitted.Count > 0)
                notes.Add("Unity imported some scripts but leaves them out of their assembly's compile (a compile does not fix that); manage_editor refresh_assets lists and repairs them (omittedFromCompilation).");
            if (notes.Count > 0) d["note"] = string.Join(" ", notes);
            return d;
        }

        /// <summary>The fields of an unfinished check: what was not checked, and where the walk stopped.</summary>
        private static void AddIncomplete(Dictionary<string, object> d, Report r, int sample)
        {
            if (r.Truncated) d["truncated"] = true;
            if (r.InventoryPending) d["inventoryPending"] = true;
            if ((r.Truncated || r.InventoryPending) && r.Inputs > 0) d["inputs"] = r.Inputs;
            if (r.Unchecked > 0)
            {
                d["unchecked"] = r.Unchecked;
                var paths = r.UncheckedSample.Take(sample).Cast<object>().ToList();
                if (paths.Count > 0) d["uncheckedSample"] = paths;
            }
            if (!string.IsNullOrEmpty(r.UnscannedFolder)) d["unscannedFolder"] = r.UnscannedFolder;
        }

        /// <summary>
        /// Why a check is incomplete and how to complete it. get_state and the
        /// staleSources warning on run_command, menu items and tests use this one wording.
        /// </summary>
        internal static string IncompleteNote(Report r, bool pointToEnsureFresh = true)
        {
            const string unknown = " so it is not known whether the loaded assemblies match the scripts on disk.";
            var check = pointToEnsureFresh
                ? " Pass ensureFresh:true to run_command, execute_menu_item or run_tests to check every input before running: the call then refuses when an input is stale or the check cannot finish."
                : "";
            if (r.InventoryPending)
                return "The script inventory is being rebuilt (after a domain reload, import or compile) and the scan for new, unimported scripts has not finished yet," + unknown + check;
            var parts = new List<string>();
            if (r.Unchecked > 0)
            {
                var example = r.UncheckedSample.Count > 0 ? $" (e.g. {r.UncheckedSample[0]})" : "";
                parts.Add($"{r.Unchecked} of {r.Inputs} script inputs were not checked within the scan budget{example}");
            }
            if (!string.IsNullOrEmpty(r.UnscannedFolder)) parts.Add($"the scan for new, unimported scripts stopped at {r.UnscannedFolder}");
            if (parts.Count == 0) parts.Add("the scan for new, unimported scripts did not finish");
            var text = string.Join(", and ", parts);
            return char.ToUpperInvariant(text[0]) + text.Substring(1) + "," + unknown + check;
        }

        /// <summary>Adds sourceFresh + sources (from the cached sweep) to a state dictionary.</summary>
        public static void AddTo(Dictionary<string, object> d)
        {
            var sources = Describe(Cached);
            if (sources == null) return;
            d["sourceFresh"] = sources["fresh"];
            d["sources"] = sources;
        }

        // ─── Guarding user code: staleSources warning / ensureFresh ────────

        internal const string StaleWarningNote = "These script files changed after their assembly was last compiled (or are not imported yet), so this may have run the PREVIOUS code. Run manage_editor {action:'refresh_assets'} and run it again, or pass ensureFresh:true to have the call refuse until the sources are loaded.";

        /// <summary>
        /// Runs user code (run_command, menu items, tests), adding a staleSources
        /// warning when its sources are not all loaded. With ensureFresh:true, a stale
        /// editor refuses the call with STALE_ASSEMBLIES and starts the import and
        /// compile instead — the call is NOT run, so re-sending it after the reload
        /// runs it exactly once.
        /// </summary>
        public static object Guard(Dictionary<string, object> args, Func<object> run, Dictionary<string, object> invocation = null)
        {
            // A dry run still binds project assembly references. Honor an explicit freshness
            // request before selecting them, just as for execution.
            if (ToolRegistry.GetBool(args, "dryRun") && !ToolRegistry.GetBool(args, "ensureFresh")) return run();
            // A re-send after a domain reload (a menu item that entered play
            // mode) already ran: refusing it would wrongly say "NOT run".
            if (ToolRegistry.GetBool(args, "ensureFresh") && ExecutionLedger.Resumed == null)
                return GuardStrict(EnsureFresh, run, McpCancellation.IsDetached, ToolRegistry.IsTrackedInvocation(args), VerificationBudgetMs(args));
            Report before = null;
            try { before = QuickCheck(); } catch { }
            // A queued test run persists its request before the async response is decorated.
            if (invocation != null && before != null && !before.Fresh) Attach(invocation, before);
            var result = run();
            if (before == null || before.Fresh) return result;
            if (result is Task<object> task) return AttachAsync(task, before);
            Attach(result as Dictionary<string, object>, before);
            return result;
        }

        /// <summary>
        /// How long a strict call that is not detached continues a retained
        /// verification checkpoint itself: an explicit verificationBudgetMs, the call's own timeoutMs (run_command),
        /// else this, cut by <see cref="VerificationBudgetMs"/> to fit the
        /// deadline. The bridge keeps waiting meanwhile (the call sends
        /// working heartbeats), and each slice lets the Editor run.
        /// </summary>
        internal const long DefaultVerificationBudgetMs = 30_000;
        /// <summary>The server's absolute deadline for one tool call (DEFAULT_REQUEST_DEADLINE_MS in src/unity-bridge.ts). Heartbeats never extend it.</summary>
        internal const long BridgeDeadlineMs = 600_000;
        /// <summary>
        /// The part of <see cref="BridgeDeadlineMs"/> that neither the verification
        /// nor the run's own wait may use: the slice that overruns the budget (5 s, a
        /// final validation 15 s), compiling the code, synchronous work and the answer.
        /// </summary>
        internal const long DeadlineMarginMs = 60_000;
        /// <summary>The longest default wait of a guarded call: run_tests and execute_menu_item wait 300 s, run_command 30 s.</summary>
        internal const long DefaultRunWaitMs = 300_000;

        /// <summary>
        /// The verification budget of a strict call: its verificationBudgetMs, else timeoutMs, else
        /// <see cref="DefaultVerificationBudgetMs"/>, cut so that the budget plus the
        /// call's own wait for its run (<see cref="RunWaitMs"/>) stays within
        /// <see cref="BridgeDeadlineMs"/> less <see cref="DeadlineMarginMs"/> (9 min),
        /// so the verification never pushes a call whose run fits past the deadline.
        /// 0 when the wait leaves no room: the call then checks one slice, as every
        /// strict call does, and refuses with the checkpoint.
        /// </summary>
        /// <param name="recordedTimeoutMs">Test seam for <see cref="RunWaitMs"/>.</param>
        internal static long VerificationBudgetMs(Dictionary<string, object> args, Func<string, long> recordedTimeoutMs = null)
        {
            var timeoutMs = args == null ? 0 : ToolRegistry.GetLong(args, "timeoutMs", 0);
            var budget = args == null ? 0 : ToolRegistry.GetLong(args, "verificationBudgetMs", 0);
            var requested = budget > 0 ? budget : timeoutMs > 0 ? timeoutMs : DefaultVerificationBudgetMs;
            return Math.Max(0, Math.Min(requested, BridgeDeadlineMs - DeadlineMarginMs - RunWaitMs(args, recordedTimeoutMs)));
        }

        /// <summary>
        /// How long a guarded call waits for its run once the check passed: its
        /// timeoutMs (run_command; a replay without one uses the recorded timeoutMs),
        /// else its timeoutSeconds (run_tests, execute_menu_item), else
        /// <see cref="DefaultRunWaitMs"/>.
        /// </summary>
        /// <param name="recordedTimeoutMs">The recorded timeoutMs of a run_command history id (0 = unknown); null reads the history.</param>
        internal static long RunWaitMs(Dictionary<string, object> args, Func<string, long> recordedTimeoutMs = null)
        {
            if (args == null) return DefaultRunWaitMs;
            var timeoutMs = ToolRegistry.GetLong(args, "timeoutMs", 0);
            if (timeoutMs > 0) return timeoutMs;
            if (ToolRegistry.GetString(args, "action") == "replay")
            {
                long recorded = 0;
                try
                {
                    var id = ToolRegistry.GetString(args, "id", null);
                    if (!string.IsNullOrWhiteSpace(id))
                        recorded = recordedTimeoutMs != null ? recordedTimeoutMs(id) : RecordedTimeoutMs(id);
                }
                catch { }
                if (recorded > 0) return recorded;
            }
            double timeoutSeconds = ToolRegistry.GetFloat(args, "timeoutSeconds", 0);
            if (timeoutSeconds > 0) return timeoutSeconds * 1000.0 >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(timeoutSeconds * 1000.0);
            return DefaultRunWaitMs;
        }

        private static long RecordedTimeoutMs(string id)
        {
            var entry = RunCommandHistoryStore.Default.Get(id);
            return entry == null ? 0 : ToolRegistry.GetLong(entry, "timeoutMs", 0);
        }

        /// <summary>
        /// ensureFresh: runs <paramref name="run"/> only once <paramref name="check"/>
        /// passes. On 6.6 and later the check verifies compiled sources in slices and
        /// keeps a checkpoint between them (FRESHNESS_CHECK_INCOMPLETE with
        /// checkpointRetained). A detached call continues it until it completes; any
        /// other call continues it for <paramref name="budgetMs"/> (measured by
        /// <paramref name="clockMs"/>, a test seam) and then refuses, naming
        /// detach:true. While it continues, the call's ledger record is held back
        /// (ExecutionLedger.DeferInvocation): a domain reload meanwhile makes the
        /// bridge's re-send a fresh call that checks again, never an INTERRUPTED one
        /// or a resumed one that skips the check.
        /// </summary>
        internal static object GuardStrict(Func<Dictionary<string, object>> check, Func<object> run, bool detached, bool trackedInvocation = false,
            long budgetMs = DefaultVerificationBudgetMs, Func<long> clockMs = null)
        {
            if (clockMs == null)
            {
                var watch = Stopwatch.StartNew();
                clockMs = () => watch.ElapsedMilliseconds;
            }
            var clock = clockMs;
            var started = clock();
            var refusal = check();
            if (refusal == null)
            {
                var result = run();
                return result is Task<object> task ? StrictReceiptAsync(task) : StrictReceipt(result);
            }
            refusal["invoked"] = false;
            if (!Retained(refusal)) return refusal;
            if (detached) return ContinueStrict(check, run, trackedInvocation ? ExecutionLedger.DeferInvocation() : null, null);

            Dictionary<string, object> OverBudget(Dictionary<string, object> pending)
            {
                var elapsed = clock() - started;
                return elapsed >= budgetMs ? RefuseUnverified(pending, elapsed, budgetMs, true) : null;
            }
            var spent = OverBudget(refusal);
            if (spent != null) return spent;
            Action recordInvocation = null;
            if (trackedInvocation)
            {
                try { recordInvocation = ExecutionLedger.DeferInvocation(); }
                catch (InvalidOperationException) { return RefuseUnverified(refusal, clock() - started, budgetMs, false); }
            }
            return ContinueStrict(check, run, recordInvocation, OverBudget);
        }

        /// <summary>A retained checkpoint this call will not continue: say so, and name the call that finishes it.</summary>
        private static Dictionary<string, object> RefuseUnverified(Dictionary<string, object> refusal, long elapsedMs, long budgetMs, bool budgetSpent)
        {
            refusal["invoked"] = false;
            refusal["verificationMs"] = Math.Max(0, elapsedMs);
            refusal["verificationBudgetMs"] = budgetMs;
            refusal["suggestion"] = (!budgetSpent ? "This call could not continue the verification itself. "
                    : budgetMs <= 0 ? "This call's own wait (timeoutMs or timeoutSeconds) leaves no time to continue the verification within the server's 10-minute deadline. "
                    : $"The verification did not finish within this call's {(budgetMs / 1000.0).ToString("0.#", CultureInfo.InvariantCulture)} s budget. ") +
                "Its checkpoint is kept for 60 s: send the same call again to continue from it, or send it with detach:true — a detached call finishes the verification itself and then runs once (unity_job wait returns its result).";
            return refusal;
        }

        private static bool Retained(Dictionary<string, object> refusal) =>
            Equals(refusal["code"], ToolErrorCodes.FreshnessCheckIncomplete) && ToolRegistry.GetBool(refusal, "checkpointRetained");

        /// <param name="overBudget">Null: continue until the check completes (a detached call). Otherwise the refusal to answer once the budget is spent, or null while it lasts.</param>
        private static async Task<object> ContinueStrict(Func<Dictionary<string, object>> check, Func<object> run, Action recordInvocation,
            Func<Dictionary<string, object>, Dictionary<string, object>> overBudget)
        {
            while (true)
            {
                await Task.Yield(); // Hand control back to the Editor between verification slices.
                McpCancellation.ThrowIfCancellationRequested();
                Dictionary<string, object> refusal;
                // Past its first await the call is out of its synchronous section: name
                // the slice as known work, so the main-thread pump never reads it as a stall.
                using (LongOperations.Scope("source_verification")) refusal = check();
                if (refusal == null) break;
                refusal["invoked"] = false;
                if (!Retained(refusal)) return refusal;
                var spent = overBudget?.Invoke(refusal);
                if (spent != null) return spent;
            }
            McpCancellation.ThrowIfCancellationRequested();
            recordInvocation?.Invoke();
            var result = run();
            return StrictReceipt(result is Task<object> task ? await task : result);
        }

        private static async Task<object> StrictReceiptAsync(Task<object> task) => StrictReceipt(await task);

        private static object StrictReceipt(object result)
        {
            if (result is Dictionary<string, object> d) d["sourceFreshAtInvocation"] = true;
            return result;
        }

        private static async Task<object> AttachAsync(Task<object> task, Report before)
        {
            var result = await task;
            Attach(result as Dictionary<string, object>, before);
            return result;
        }

        private static void Attach(Dictionary<string, object> result, Report r)
        {
            if (result == null || result.ContainsKey("staleSources")) return;
            var w = new Dictionary<string, object>
            {
                { "count", r.PendingCount },
                { "reloadPending", r.ReloadPending },
                { "note", r.Blocking ? StaleWarningNote : IncompleteNote(r) }
            };
            AddIncomplete(w, r, UncheckedSampleSize);
            var sample = r.PendingPaths.Take(5).Cast<object>().ToList();
            if (sample.Count > 0) w["sample"] = sample;
            result["staleSources"] = w;
        }

#if UNITY_6000_6_OR_NEWER
        // A checkpoint retains managed metadata and a cursor, never an open source,
        // symbol file or watcher. On the final call validate earlier slices against
        // the filesystem's synchronous change evidence before accepting their hashes.
        internal sealed class ChecksumScan : IDisposable
        {
            private readonly SourceMap map;
            private readonly Func<string, string> sourcePath;
            private readonly List<(string path, FileVersion version)> verifiedFiles = new();
            private readonly HashSet<string> missingSymbols = new();
            private readonly HashSet<(string assembly, string path)> verifiedDocuments = new();
            private readonly HashSet<string> pairedModules = new();
            private readonly HashSet<(string assembly, string path)> missingDocuments = new();
            private readonly IEnumerator<ChecksumDocument> cursor;
            private readonly Func<FileStream, Guid, byte[], FileVersion?> readEvidence;
            private readonly Func<long> clockMs;
            internal int Verified { get; private set; }
            internal int Visited { get; private set; }
            internal string LastVerified { get; private set; }
            private bool canResume = true;
            private bool resumed;
            private bool needsValidation;

            internal ChecksumScan(SourceMap map, Func<string, string> sourcePath = null,
                Func<FileStream, Guid, byte[], FileVersion?> readEvidence = null, Func<long> clockMs = null)
            {
                this.map = map;
                this.sourcePath = sourcePath;
                this.readEvidence = readEvidence ?? FileVersion.Read;
                var clock = Stopwatch.StartNew();
                this.clockMs = clockMs ?? (() => clock.ElapsedMilliseconds);
                cursor = Documents().GetEnumerator();
            }

            internal bool Matches(SourceMap other)
            {
                // BuildMap refreshes the editable assembly membership on every explicit
                // check. A changed membership invalidates the original PDB traversal.
                return map.ProjectRoot == other.ProjectRoot && map.Entries.Count == other.Entries.Count &&
                    !map.Entries.Where((e, i) => e.Physical != other.Entries[i].Physical ||
                        e.Path != other.Entries[i].Path || e.Assembly != other.Entries[i].Assembly).Any();
            }

            private void Remember(string path, FileStream file, Guid algorithm = default, byte[] checksum = null)
            {
                var version = readEvidence(file, algorithm, checksum);
                if (version.HasValue) verifiedFiles.Add((path, version.Value));
                else canResume = false;
            }

            private IEnumerable<ChecksumDocument> Documents()
            {
                var loaded = UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies().Where(a => !a.IsDynamic)
                    .ToLookup(a => a.GetName().Name, StringComparer.OrdinalIgnoreCase);
                var comparer = Application.platform == RuntimePlatform.WindowsEditor ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                foreach (var group in map.Entries.Where(e => e.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).GroupBy(e => e.Assembly))
                {
                    var dll = Path.Combine(map.ProjectRoot, "Library", "ScriptAssemblies", group.Key + ".dll");
                    var pdb = Path.ChangeExtension(dll, ".pdb");
                    if (!loaded.Contains(group.Key)) { yield return null; continue; }
                    if (!File.Exists(pdb)) { missingSymbols.Add(pdb); yield return null; continue; }
                    var paths = group.ToDictionary(e => Path.GetFullPath(e.Physical), comparer);
                    var represented = new HashSet<Entry>();
                    bool moduleLoaded;
                    Guid moduleId;
                    (uint stamp, Guid guid)[] symbolIds;
                    using (var file = File.OpenRead(dll))
                    using (var pe = new PEReader(file))
                    {
                        Remember(dll, file);
                        var module = pe.GetMetadataReader();
                        moduleId = module.GetGuid(module.GetModuleDefinition().Mvid);
                        moduleLoaded = loaded[group.Key].Any(a => a.ManifestModule.ModuleVersionId == moduleId);
                        symbolIds = moduleLoaded ? pe.ReadDebugDirectory().Where(e => e.Type == DebugDirectoryEntryType.CodeView)
                            .Select(e => (e.Stamp, pe.ReadCodeViewDebugDirectoryData(e).Guid)).ToArray() : null;
                    }
                    if (!moduleLoaded)
                    {
                        yield return new ChecksumDocument { Reload = group.Key };
                        continue;
                    }
                    MetadataReaderProvider provider;
                    using (var file = File.OpenRead(pdb))
                    {
                        Remember(pdb, file);
                        provider = MetadataReaderProvider.FromPortablePdbStream(file, MetadataStreamOptions.PrefetchMetadata);
                    }
                    using (provider)
                    {
                        var symbols = provider.GetMetadataReader();
                        var id = new BlobContentId(symbols.DebugMetadataHeader.Id);
                        if (!symbolIds.Any(s => s.stamp == id.Stamp && s.guid == id.Guid))
                            throw new InvalidDataException("The debug symbols do not match " + group.Key);
                        pairedModules.Add(group.Key);
                        foreach (var handle in symbols.Documents)
                        {
                            var document = symbols.GetDocument(handle);
                            var path = symbols.GetString(document.Name);
                            if (!Path.IsPathRooted(path)) path = Path.Combine(map.ProjectRoot, path);
                            string physical = Path.GetFullPath(path);
                            if (!paths.TryGetValue(physical, out var entry)) { yield return null; continue; }
                            represented.Add(entry);
                            yield return new ChecksumDocument { Entry = entry, Algorithm = symbols.GetGuid(document.HashAlgorithm),
                                Hash = symbols.GetBlobBytes(document.Hash) };
                        }
                    }
                    // Some interface/constant-only inputs have no executable sequence points.
                    // Only a digest captured across an actual clean compile of this module
                    // can replace the missing PDB document.
                    foreach (var entry in paths.Values.Where(e => !represented.Contains(e)))
                    {
                        var hash = CompiledInputDigest(entry, moduleId);
                        if (hash == null) { missingDocuments.Add((entry.Assembly, entry.Path)); yield return null; }
                        else yield return new ChecksumDocument { Entry = entry, Algorithm = Sha256Id, Hash = hash, CompileInput = true };
                    }
                }
            }

            internal Dictionary<string, object> Advance(Report report, int budgetMs, int recordLimit = int.MaxValue)
            {
                long started = clockMs();
                long Elapsed() => clockMs() - started;
                using var sha256 = SHA256.Create();
                using var sha1 = SHA1.Create();
                int records = 0;
                long bytes = 0;
                while (!needsValidation && cursor.MoveNext())
                {
                    records++;
                    Visited++;
                    var doc = cursor.Current;
                    if (doc?.Reload != null)
                    {
                        if (!report.ReloadPendingAssemblies.Contains(doc.Reload)) report.ReloadPendingAssemblies.Add(doc.Reload);
                        return null;
                    }
                    if (doc?.Entry != null)
                    {
                        var physical = sourcePath == null ? doc.Entry.Physical : sourcePath(doc.Entry.Physical);
                        HashAlgorithm hash = doc.Algorithm == Sha256Id ? sha256 : doc.Algorithm == Sha1Id ? sha1 : null;
                        if (hash == null) throw new InvalidDataException("Unknown source checksum for " + doc.Entry.Path);
                        using var file = File.OpenRead(physical);
                        if (file.Length > 16 * 1024 * 1024) throw new InvalidDataException("Source exceeds the 16 MiB checksum limit: " + doc.Entry.Path);
                        bytes += file.Length;
                        var actual = hash.ComputeHash(file);
                        if (!actual.SequenceEqual(doc.Hash))
                        {
                            report.Stale.RemoveAll(f => f.Kind == Kind.Stale && f.Path == doc.Entry.Path && f.Assembly == doc.Entry.Assembly);
                            report.Stale.Insert(0, new Finding { Path = doc.Entry.Path, Assembly = doc.Entry.Assembly, Kind = Kind.ContentMismatch,
                                ExpectedChecksum = BitConverter.ToString(doc.Hash).Replace("-", ""), ActualChecksum = BitConverter.ToString(actual).Replace("-", ""),
                                CompileInputChecksum = doc.CompileInput });
                            return null;
                        }
                        else
                        {
                            Remember(physical, file, doc.Algorithm, doc.Hash);
                            verifiedDocuments.Add((doc.Entry.Assembly, doc.Entry.Path));
                            Verified++;
                            LastVerified = physical;
                        }
                    }
                    if (Elapsed() >= budgetMs || bytes >= 256 * 1024 * 1024 || records >= recordLimit)
                    {
                        resumed = true;
                        return canResume ? Incomplete("Resend the same call to continue verification.", true) : MissingEvidence();
                    }
                }
                if (resumed)
                {
                    // No checksum or PDB prefix is repeated. A valid cross-call
                    // snapshot must still refer to the current files at execution.
                    // Cap this final validation too, including an oversized project.
                    if (!canResume) return MissingEvidence();
                    if (!needsValidation && Elapsed() > budgetMs / 2)
                    {
                        needsValidation = true;
                        return Incomplete("Resend the call to validate the completed checksum snapshot.", true);
                    }
                    bool dedicated = needsValidation;
                    needsValidation = true;
                    // A dedicated final pass may take three ordinary slices. Once it
                    // exhausts that allowance, do not offer another identical retry.
                    long validationBudget = dedicated ? (long)budgetMs * 3 : budgetMs;
                    Dictionary<string, object> Limit() => dedicated
                        ? Unavailable("The final source snapshot exceeded its validation budget. Use a faster local project volume or reduce the editable source set before running this command.")
                        : Incomplete("Resend the call for a dedicated final snapshot validation.", true);
                    foreach (var saved in verifiedFiles)
                    {
                        if (Elapsed() >= validationBudget) return Limit();
                        using var file = File.OpenRead(saved.path);
                        var current = readEvidence(file, saved.version.Algorithm, null);
                        if (!current.HasValue) return MissingEvidence();
                        if (!current.Value.Equals(saved.version))
                            return Incomplete("A checked file changed between calls. Resend the call to verify the new snapshot.", false);
                    }
                    foreach (string path in missingSymbols)
                    {
                        if (Elapsed() >= validationBudget) return Limit();
                        if (File.Exists(path)) return Incomplete("New symbols appeared. Resend the call to verify the new snapshot.", false);
                    }
                    if (Elapsed() >= validationBudget) return Limit();
                }
                report.Stale.RemoveAll(f => f.Kind == Kind.Stale && verifiedDocuments.Contains((f.Assembly, f.Path)));
                foreach (var finding in report.Stale.Where(f => missingDocuments.Contains((f.Assembly, f.Path))))
                    finding.MissingPdbDocument = true;
                report.ReloadPendingAssemblies.RemoveAll(pairedModules.Contains);
                return null;
            }

            private Dictionary<string, object> Incomplete(string suggestion, bool retained) =>
                ToolError.Make(ToolErrorCodes.FreshnessCheckIncomplete, "Compiled source verification is incomplete. The command did not run.",
                    suggestion, true, new Dictionary<string, object> { { "verifiedDocuments", Verified }, { "symbolRecordsVisited", Visited },
                        { "checkpointRetained", retained }, { "compileRequested", false } });

            private Dictionary<string, object> MissingEvidence() => Unavailable(
                "Reliable source or symbol evidence is unavailable. Check read access and portable symbols, or use a local project volume before running this command.");

            private Dictionary<string, object> Unavailable(string suggestion) =>
                ToolError.Make(ToolErrorCodes.FreshnessVerificationUnavailable, "Compiled source verification could not finish safely. The command did not run.",
                    suggestion, false, new Dictionary<string, object> { { "verifiedDocuments", Verified }, { "symbolRecordsVisited", Visited },
                        { "checkpointRetained", false }, { "compileRequested", false } });

            public void Dispose() => cursor.Dispose();
        }

        private sealed class ChecksumDocument
        {
            internal Entry Entry;
            internal string Reload;
            internal Guid Algorithm;
            internal byte[] Hash;
            internal bool CompileInput;
        }

        private static readonly Guid Sha256Id = new("8829d00f-11b8-4213-878b-770e8597ac16");
        private static readonly Guid Sha1Id = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");

        private sealed class CompilerInput
        {
            public Entry Entry;
            public FileVersion Version;
            public byte[] Hash;
        }

        private static List<CompilerInput> s_RequestedInputs, s_CompilingInputs;
        internal static string InputKey(Entry entry) => "UnityMCP.CompiledInput." + entry.Assembly + "|" + entry.Path;
        internal static string GenerationKey(string assembly) => "UnityMCP.CompiledInputGeneration." + assembly;

        internal static byte[] CompiledInputDigest(Entry entry, Guid moduleId)
        {
            string value = SessionState.GetString(InputKey(entry), "");
            if (value.Length == 0) return null;
            string prefix = moduleId.ToString("N") + "|" + SessionState.GetString(GenerationKey(entry.Assembly), "") + "|";
            if (!value.StartsWith(prefix, StringComparison.Ordinal)) return null;
            try { var bytes = Convert.FromBase64String(value.Substring(prefix.Length)); return bytes.Length == 32 ? bytes : null; }
            catch (FormatException) { return null; }
        }

        // Called before requesting a clean compile. Sampling inside the per-assembly
        // "started" callback would be too late on Bee: it may run after the compiler.
        internal static bool RequestCompilerInputProof(SourceMap map, IEnumerable<Finding> findings)
        {
            var targets = new HashSet<(string, string)>(findings.Where(f => f.MissingPdbDocument || f.CompileInputChecksum).Select(f => (f.Assembly, f.Path)));
            if (targets.Count == 0 || targets.Count > 64 || map == null || EditorApplication.isCompiling) return false;
            var inputs = new List<CompilerInput>();
            using var sha = SHA256.Create();
            foreach (var entry in map.Entries.Where(e => targets.Contains((e.Assembly, e.Path))))
            {
                try
                {
                    using var file = File.OpenRead(entry.Physical);
                    if (file.Length > 1024 * 1024 || !FileVersion.TryRead(file, out var version)) continue;
                    inputs.Add(new CompilerInput { Entry = entry, Version = version, Hash = sha.ComputeHash(file) });
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (inputs.Count == 0) return false;
            s_RequestedInputs = inputs;
            try { CompilationPipeline.RequestScriptCompilation(RequestScriptCompilationOptions.CleanBuildCache); }
            catch { s_RequestedInputs = null; throw; }
            return true;
        }

        internal static void CompilerInputProofStarted(bool player)
        {
            s_CompilingInputs = player ? null : s_RequestedInputs;
            s_RequestedInputs = null;
        }

        internal static void CompilerInputProofFinished(bool success, ICollection<string> compiledAssemblies)
        {
            var inputs = s_CompilingInputs;
            s_CompilingInputs = null;
            // A different input can produce byte-identical IL and the same MVID,
            // especially when it emits no sequence points. Retire the earlier digest.
            foreach (var name in compiledAssemblies) InvalidateCompiledInputs(name);
            if (!success || inputs == null) return;
            foreach (var assembly in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                if (!compiledAssemblies.Contains(assembly.name) || !inputs.Any(i => i.Entry.Assembly == assembly.name)) continue;
                try
                {
                    using var dll = File.OpenRead(assembly.outputPath);
                    using var pe = new PEReader(dll);
                    var metadata = pe.GetMetadataReader();
                    var moduleId = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
                    var members = new HashSet<string>(assembly.sourceFiles.Select(Path.GetFullPath),
                        Application.platform == RuntimePlatform.WindowsEditor ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    foreach (var input in inputs.Where(i => i.Entry.Assembly == assembly.name && members.Contains(Path.GetFullPath(i.Entry.Physical))))
                    {
                        using var current = File.OpenRead(input.Entry.Physical);
                        if (FileVersion.TryRead(current, out var version))
                            RecordCompiledInput(input.Entry, moduleId, input.Version, version, input.Hash);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is BadImageFormatException || ex is ArgumentException)
                { /* Unavailable evidence cannot clear a later finding. */ }
            }
        }

        internal static void RecordCompiledInput(Entry entry, Guid moduleId, FileVersion before, FileVersion after, byte[] hash)
        {
            if (!before.Equals(after)) return;
            var key = GenerationKey(entry.Assembly);
            var generation = SessionState.GetString(key, "");
            if (generation.Length == 0)
            {
                generation = Guid.NewGuid().ToString("N");
                SessionState.SetString(key, generation);
            }
            SessionState.SetString(InputKey(entry), moduleId.ToString("N") + "|" + generation + "|" + Convert.ToBase64String(hash));
        }

        internal static void InvalidateCompiledInputs(string assembly)
        {
            string key = GenerationKey(assembly);
            if (SessionState.GetString(key, "").Length != 0) SessionState.SetString(key, Guid.NewGuid().ToString("N"));
        }

        // NTFS records a new update sequence number when a writer closes, even
        // when it restored the file's size and timestamp. Elsewhere, the original
        // digest can be checked against current content during final validation.
        internal readonly struct FileVersion
        {
            private readonly long fileReference;
            private readonly long fileReferenceHigh;
            private readonly long usn;
            private readonly uint volume;
            internal readonly Guid Algorithm;
            private readonly byte[] digest;
            private FileVersion(long reference, long high, long sequence, uint volume) : this()
            { fileReference = reference; fileReferenceHigh = high; usn = sequence; this.volume = volume; }
            internal FileVersion(Guid algorithm, byte[] digest) : this() { Algorithm = algorithm; this.digest = digest; }
            internal bool Equals(FileVersion other) => digest == null ? other.digest == null && usn == other.usn &&
                fileReference == other.fileReference && fileReferenceHigh == other.fileReferenceHigh && volume == other.volume :
                other.digest != null && Algorithm == other.Algorithm && digest.SequenceEqual(other.digest);

            internal static FileVersion? Read(FileStream file, Guid algorithm, byte[] checksum)
            {
                // A nonempty algorithm with no supplied checksum requests a new
                // content digest for a previously recorded portable proof.
                if ((algorithm == Guid.Empty || checksum != null) && TryRead(file, out var native)) return native;
                return ReadContent(file, algorithm, checksum);
            }

            internal static FileVersion? ReadContent(FileStream file, Guid algorithm, byte[] checksum)
            {
                if (algorithm == Guid.Empty) algorithm = Sha256Id;
                if (checksum != null) return new FileVersion(algorithm, checksum);
                // Bound an indivisible binary read on filesystems without a journal.
                if (file.Length > 64 * 1024 * 1024) return null;
                using HashAlgorithm hash = algorithm == Sha1Id ? SHA1.Create() : SHA256.Create();
                file.Position = 0;
                var digest = hash.ComputeHash(file);
                file.Position = 0;
                return new FileVersion(algorithm, digest);
            }

#if UNITY_EDITOR_WIN
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
            private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint control,
                IntPtr input, int inputLength, [System.Runtime.InteropServices.Out] byte[] output, int outputLength, out int returned, IntPtr overlapped);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
            private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
                [System.Runtime.InteropServices.Out] byte[] info);
#endif
            internal static bool TryRead(FileStream file, out FileVersion version)
            {
                version = default;
#if UNITY_EDITOR_WIN
                var record = new byte[1024];
                var info = new byte[52]; // BY_HANDLE_FILE_INFORMATION, volume serial at offset 28
                const uint ReadFileUsnData = 0x000900eb;
                if (DeviceIoControl(file.SafeFileHandle, ReadFileUsnData, IntPtr.Zero, 0, record, record.Length, out int length, IntPtr.Zero)
                    && length >= 60
                    && GetFileInformationByHandle(file.SafeFileHandle, info))
                {
                    int major = BitConverter.ToUInt16(record, 4);
                    if (major != 2 && (major != 3 || length < 76)) return false;
                    long usn = BitConverter.ToInt64(record, major == 2 ? 24 : 40);
                    if (usn <= 0) return false;
                    version = new FileVersion(BitConverter.ToInt64(record, 8), major == 2 ? 0 : BitConverter.ToInt64(record, 16),
                        usn, BitConverter.ToUInt32(info, 28));
                    return true;
                }
#endif
                return false;
            }
        }

        private static ChecksumScan s_ChecksumScan;
        private static double s_ChecksumExpiry;

        private static void ExpireChecksumScan()
        {
            if (EditorApplication.timeSinceStartup >= s_ChecksumExpiry) ResetChecksumScan();
        }

        private static void ResetChecksumScan()
        {
            EditorApplication.update -= ExpireChecksumScan;
            s_ChecksumScan?.Dispose();
            s_ChecksumScan = null;
        }

        internal static Dictionary<string, object> CompareCompiledSources(SourceMap map, Report report, Func<string, string> testSourcePath = null)
        {
            using var scan = new ChecksumScan(map, testSourcePath);
            return scan.Advance(report, int.MaxValue);
        }
#endif

        internal static Dictionary<string, object> EnsureFresh() =>
            EnsureFresh(EditorApplication.isUpdating, EditorApplication.isCompiling);

        private static Dictionary<string, object> PendingRefresh(bool updating, Report report) =>
            ToolError.Make(ToolErrorCodes.StaleAssemblies,
                "The Editor is importing assets or compiling scripts. The requested operation was not invoked.",
                "Wait for the import, compile and domain reload to settle, then resend the unchanged request.", true,
                new Dictionary<string, object> { { "staleSources", Describe(report, fullCheck: true) }, { "compileRequested", false },
                    { "refreshState", updating ? "importing" : "compiling" } });

        internal static Dictionary<string, object> EnsureFresh(bool updating, bool compiling)
        {
            if (updating || compiling) return PendingRefresh(updating, InventoryCache.Pending());
            var r = Probe(out var map);
            if (EditorApplication.isUpdating || EditorApplication.isCompiling)
                return PendingRefresh(EditorApplication.isUpdating, r);
            if (r.Truncated && !r.Blocking)
                return ToolError.Make(ToolErrorCodes.FreshnessVerificationUnavailable,
                    "The editable compilation-input inventory could not be completed within its scan budget or access permissions. The requested operation was not invoked.",
                    "Inspect the editable source roots and their size before retrying.", false,
                    new Dictionary<string, object> { { "staleSources", Describe(r, fullCheck: true) }, { "compileRequested", false } });
#if UNITY_6000_6_OR_NEWER
            if (!r.Truncated && r.NotImported.Count == 0 && r.NotCompiled.Count == 0 &&
                r.Stale.All(f => f.Kind == Kind.Stale && f.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) && ProbeOverride == null)
            {
                r = r.ForChecksumCheck(); // The timestamp-only report is already published to background readers.
                try
                {
                    if (s_ChecksumScan == null || !s_ChecksumScan.Matches(map))
                    {
                        ResetChecksumScan();
                        s_ChecksumScan = new ChecksumScan(map);
                        EditorApplication.update += ExpireChecksumScan;
                    }
                    s_ChecksumExpiry = EditorApplication.timeSinceStartup + 60;
                    var incomplete = s_ChecksumScan.Advance(r, 5000);
                    if (incomplete != null)
                    {
                        if (!(bool)incomplete["checkpointRetained"]) ResetChecksumScan();
                        return incomplete;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is BadImageFormatException ||
                                           ex is InvalidDataException || ex is NotSupportedException || ex is ArgumentException)
                {
                    ResetChecksumScan();
                    return ToolError.Make(ToolErrorCodes.FreshnessCheckIncomplete, "Could not verify compiled source checksums: " + ex.Message,
                        "Check access to the editable sources, assembly and portable symbols, then resend the call. The command did not run.", false);
                }
            }
            ResetChecksumScan();
#endif
            if (!r.Blocking) return null;
            var extra = new Dictionary<string, object> { { "staleSources", Describe(r, fullCheck: true) } };
            if (r.Stale.Count > 0) extra["sourceComparisons"] = r.Stale.Take(5).Select(FindingDict).ToList();
            if (r.ReloadPending) extra["reloadPendingAssemblies"] = r.ReloadPendingAssemblies.ToList();
            const string retry = "Wait until manage_editor {action:'get_state'} reports state 'ready' and sourceFresh:true (the compile and domain reload), then send this call again. compilationFailed:true instead means the compile failed: fix the errors first.";
            // Every changed source was already imported and compiled, and the
            // compile failed: another compile cannot load them.
            var baseline = CompileHistory.Current;
            if (r.PendingCount > 0 && CompilationFailed() && !CompileCanHelp(r, baseline, map == null ? null : AssembliesCheckedAsOf(map, baseline, attempted: true)))
            {
                extra["compileRequested"] = false;
                extra["compilationFailed"] = true;
                return ToolError.Make(ToolErrorCodes.StaleAssemblies,
                    $"Scripts have compile errors, so the editor keeps the last successfully compiled assemblies and {r.PendingCount} changed script file(s) (e.g. {r.PendingPaths.FirstOrDefault()}) are not loaded: this would run the PREVIOUS code. It was NOT run.",
                    "Fix the compile errors (read_console {filter:'error'}), then send this call again — or send it without ensureFresh to run the previous code on purpose.", false, extra);
            }
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                extra["compileRequested"] = false;
                return ToolError.Make(ToolErrorCodes.StaleAssemblies, "Script sources changed after the last compile, and play mode defers compilation, so this may run the PREVIOUS code. It was NOT run.",
                    "Stop play mode (manage_editor {action:'stop'}), then run manage_editor {action:'refresh_assets'} and send this call again.", false, extra);
            }
            if (EditorApplication.isCompiling || r.PendingCount == 0)
            {
                extra["compileRequested"] = false;
                extra["refreshState"] = EditorApplication.isCompiling ? "compiling" : "reloadPending";
                return ToolError.Make(ToolErrorCodes.StaleAssemblies,
                    (EditorApplication.isCompiling ? "Scripts are compiling right now" : "A rebuilt assembly is not loaded yet (domain reload pending)") + ", so this would run the PREVIOUS code. It was NOT run.",
                    retry, true, extra);
            }
#if UNITY_6000_6_OR_NEWER
            // These sources are already imported members of the compilation input set.
            // Request the clean build before an import can schedule an incremental one.
            if (r.PendingCount == r.Stale.Count && r.Stale.All(f => f.MissingPdbDocument || f.CompileInputChecksum) && RequestCompilerInputProof(map, r.Stale))
            {
                extra["compileRequested"] = true;
                extra["cleanCompileForMissingDocumentProof"] = true;
                extra["refreshState"] = "compileRequested";
                return ToolError.Make(ToolErrorCodes.StaleAssemblies,
                    "The paired debug symbols omit a pending source. The tool did not run. A clean Editor compilation was requested to verify its input bytes.",
                    retry, true, extra);
            }
#endif
            // The same selection as refresh_assets (one script per stale assembly, see
            // AssetRefresh.ImportTargets), without its cap: the compile covers the rest.
            var imported = AssetRefresh.ImportSources(AssetRefresh.ImportTargets(r, null, includeOmitted: false));
            var repaired = AssetRefresh.RepairMissingFromPipeline(imported);
            AssetRefresh.RequestCompile();
            extra["compileRequested"] = true;
            extra["refreshState"] = "compileRequested";
            extra["reimported"] = imported.Count;
            if (repaired.Count > 0) extra["repaired"] = repaired.Cast<object>().ToList();
            var leftAt = repaired.Select(AssetRefresh.LeftAtWarning).Where(w => w != null).ToList();
            return ToolError.Make(ToolErrorCodes.StaleAssemblies,
                $"{r.PendingCount} script file(s) changed after their assembly was last compiled (e.g. {r.PendingPaths.First()}), so this may run the PREVIOUS code. It was NOT run; Unity is now importing and compiling them." +
                (leftAt.Count > 0 ? " " + string.Join(" ", leftAt) : ""),
                retry, true, extra);
        }

        /// <summary>Test seam for EditorUtility.scriptCompilationFailed.</summary>
        internal static Func<bool> CompilationFailedOverride;

        private static bool CompilationFailed()
        {
            if (CompilationFailedOverride != null) return CompilationFailedOverride();
            try { return EditorUtility.scriptCompilationFailed; } catch { return false; }
        }

        /// <summary>
        /// A new compile can change what is loaded only if a pending source is not
        /// imported, was deleted, or changed after the last compile attempt.
        /// <paramref name="attemptedAsOf"/> (<see cref="AssembliesCheckedAsOf"/> with
        /// attempted:true; null = none): a script written before an import into its
        /// assembly that a compile followed was read by that compile, imported itself
        /// or not.
        /// </summary>
        internal static bool CompileCanHelp(Report r, CompileHistory.Baseline baseline, Dictionary<string, long> attemptedAsOf = null) =>
            r.NotImported.Count > 0 || r.NotCompiled.Count > 0 ||
            r.Stale.Any(f => f.Kind == Kind.Deleted || !(baseline.WasAttempted(f.Path, f.ModifiedTicks) || ReadByAttempt(f, attemptedAsOf)));

        private static bool ReadByAttempt(Finding f, Dictionary<string, long> attemptedAsOf)
        {
            var at = CheckedAsOf(attemptedAsOf, f.Path, f.Assembly);
            return f.Kind == Kind.Stale && at > 0 && f.ModifiedTicks <= at;
        }

        // ─── Imported scripts missing from the compilation pipeline ────────

        /// <summary>Test seam for <see cref="MissingFromPipeline"/>.</summary>
        internal static Func<IEnumerable<string>, List<Omission>> MissingFromPipelineOverride;

        /// <summary>
        /// The imported scripts among <paramref name="paths"/> that Unity's
        /// compilation pipeline leaves out although their assembly is compiled
        /// (main thread). Unity updates that list when it imports a script, before
        /// any compile, so right after an import this is exact.
        /// </summary>
        internal static List<Omission> MissingFromPipeline(IEnumerable<string> paths)
        {
            if (MissingFromPipelineOverride != null) return MissingFromPipelineOverride(paths);
            var result = new List<Omission>();
            var scripts = (paths ?? Enumerable.Empty<string>()).Where(p => p != null && p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (scripts.Count == 0) return result;
            var assemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor);
            var names = new HashSet<string>(assemblies.Select(a => a.name), StringComparer.OrdinalIgnoreCase);
            var sources = new HashSet<string>(assemblies.SelectMany(a => a.sourceFiles).Select(s => s.Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
            foreach (var given in scripts)
            {
                var p = CanonicalPath(given);
                if (ClassifyScript(sources.Contains(p), AssetDatabase.GetMainAssetTypeAtPath(p)) != ScriptState.Uncompiled) continue;
                var o = new Omission { Path = p, Guid = AssetDatabase.AssetPathToGUID(p) };
                try
                {
                    o.Assembly = NormalizeAssemblyName(CompilationPipeline.GetAssemblyNameFromScriptPath(p));
                    o.AsmdefOwned = !string.IsNullOrEmpty(CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(p));
                }
                catch { }
                if (!NeverCompiled(o, names)) result.Add(o);
            }
            return result;
        }

        /// <summary>
        /// The asset database's own spelling of <paramref name="path"/> (its lookups
        /// ignore letter case, so a tool argument may not match the file), or the
        /// path unchanged when no asset is there.
        /// </summary>
        internal static string CanonicalPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            try
            {
                var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                var canonical = string.IsNullOrEmpty(guid) ? null : AssetDatabase.GUIDToAssetPath(guid);
                return string.IsNullOrEmpty(canonical) ? path : canonical;
            }
            catch { return path; }
        }

        // ─── manage_asset import of a script ───────────────────────────────

        /// <summary>Where Unity's compilation pipeline puts <paramref name="path"/> (main thread).</summary>
        public static Dictionary<string, object> DescribeScript(string path)
        {
            var d = new Dictionary<string, object>();
            try
            {
                var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                d["guid"] = guid ?? "";
                var expected = NormalizeAssemblyName(CompilationPipeline.GetAssemblyNameFromScriptPath(path));
                d["assembly"] = expected ?? "";
                var asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(path);
                if (!string.IsNullOrEmpty(asmdef)) d["asmdef"] = asmdef;
                var assemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor);
                var owner = assemblies.FirstOrDefault(a => string.Equals(a.name, expected, StringComparison.OrdinalIgnoreCase));
                var inCompilation = assemblies.Any(a => a.sourceFiles.Any(s => string.Equals(s.Replace('\\', '/'), path, StringComparison.OrdinalIgnoreCase)));
                d["inCompilation"] = inCompilation;
                var excluded = owner == null && !inCompilation && !string.IsNullOrEmpty(asmdef);
                if (excluded) d["excludedByAsmdef"] = true;
                var mainType = AssetDatabase.GetMainAssetTypeAtPath(path);
                d["note"] = excluded
                    ? $"Its assembly '{expected}' is not compiled in this editor (define constraints or platforms of {asmdef}), so the script is never compiled."
                    : ScriptNote(ClassifyScript(inCompilation, mainType), mainType);
            }
            catch (Exception ex) { d["note"] = "Could not query the compilation pipeline: " + ex.Message; }
            return d;
        }

        /// <summary>What <see cref="DescribeScript"/> says about a .cs whose asmdef does not exclude it.</summary>
        internal static string ScriptNote(ScriptState state, Type mainType)
        {
            switch (state)
            {
                case ScriptState.Compiled: return "Unity's compilation pipeline lists the script, so compiles include it.";
                case ScriptState.NeverImported: return "Unity has not imported the file as a script yet, so no compile builds it: run manage_editor {action:'refresh_assets'}.";
                case ScriptState.NotAScript: return $"Unity holds the file as {mainType?.Name ?? "a non-script asset"}, not as a script (e.g. under StreamingAssets), so it is never compiled.";
                default: return "Unity imported the script but its compilation pipeline leaves it out, so no compile builds it (omittedFromCompilation).";
            }
        }
    }
}

#endif
