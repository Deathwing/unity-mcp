// CompileHistory — which editor compiles ran this session, when, and what they
// rebuilt, so a tool can (a) answer with the compile that ran for ITS request
// and not any compile of the last few minutes, and (b) tell whether a source
// file's current content is in the loaded assemblies (SourceFreshness).
//
// Each compile pass is recorded (start, finish, the editor assemblies it
// rebuilt and its errors) in a small SessionState ring that survives the
// domain reload a successful compile causes. Only outputs under
// Library/ScriptAssemblies count: a player build compiles scripts too, but
// those never load into the editor, so a pass with only such outputs is marked
// and ignored. Per assembly, the start of the last pass whose build of it is
// loaded is kept: a source modified before that moment is in it.
//
// A rebuild is not the only proof. The compiler skips an assembly whose
// sources did not really change (a touch, an identical rewrite), so the
// script imports the asset database reports are recorded too: a source whose
// current version was imported before a successful compile started is loaded.
// An import also stands for its assembly (SourceFreshness.AssembliesCheckedAsOf):
// the compile after it brings that assembly up to date and reads all of its
// inputs from disk, so a script of the same assembly written before the import
// is loaded too, imported itself or not. That premise is stronger than the
// per-file one (the compiler noticing the file it was given), and it is what
// lets refresh_assets import one script per assembly instead of re-stamping
// every touched file. And a FAILED pass still writes the assemblies it built
// without errors; the reload after the next successful pass loads them.
//
// Unity also re-reports scripts it did not import: entering play mode with a
// domain reload lists every script again (didDomainReload true while
// isPlayingOrWillChangePlaymode). So the file time and length of every
// editable input are recorded when an editor compile starts. When no recorded
// compile covers the loaded code, they are recorded when the domain loads,
// keeping only files older than the loaded build of their assembly; a capture
// that ran out of time continues on later editor ticks. In a report after a
// domain reload during play mode (entering it, or a compile under Recompile
// And Continue Playing), a script adds no import row when its time and length
// match the recorded version and its time is covered by the last successful
// compile that rebuilt its assembly, or by the session start (an assembly not
// rebuilt this session, an .asmref or another definition file). Scripts of
// immutable packages are never recorded. Every other report, and every other
// version (a touched script in an assembly that compile did not rebuild
// included), is recorded as before.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using UnityEditor;
using UnityEditor.Compilation;

namespace UnityMCP
{
    internal static class CompileHistory
    {
        internal sealed class Record
        {
            public long StartTicks;
            public long FinishTicks;
            public bool Success = true;
            public bool PlayerBuild;
            /// <summary>BuildPipeline.isBuildingPlayer when the pass started (not persisted; outputs decide).</summary>
            public bool StartedDuringPlayerBuild;
            /// <summary>Editor assemblies this pass rebuilt without errors (names, no extension).</summary>
            public List<string> Assemblies = new();
            /// <summary>Assemblies an earlier failed pass built that this successful pass's reload loads.</summary>
            public List<string> Promoted = new();
            public List<Dictionary<string, object>> Errors = new();
            public int EditorOutputs;
            public int NonEditorOutputs;
            /// <summary>The editable inputs as they were when the pass started (not persisted; null = not captured).</summary>
            public InputCapture Inputs;
        }

        /// <summary>A file version: last write time and length (-1 = unknown, never matches).</summary>
        internal readonly struct FileStamp
        {
            public readonly long Ticks;
            public readonly long Length;

            public FileStamp(long ticks, long length)
            {
                Ticks = ticks;
                Length = length;
            }
        }

        /// <summary>The version of a source that the loaded code was built from.</summary>
        internal sealed class AcceptedVersion
        {
            public long Ticks;
            public long Length;
            /// <summary>The assembly the source map gives the file (null for an .asmref or an asmdef outside the editor assemblies).</summary>
            public string Assembly;
            /// <summary>
            /// The assembly whose build contains the file: for an .asmref, the assembly
            /// it adds its folder to. Null = unknown. Only read by a capture taken after
            /// the fact; not persisted.
            /// </summary>
            public string Owner;
        }

        /// <summary>The versions one capture read (an editor compile start or a domain load).</summary>
        internal sealed class InputCapture
        {
            public Dictionary<string, AcceptedVersion> Versions = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>Every input was reached within the budget and the package list was known.</summary>
            public bool Complete;
        }

        /// <summary>The accepted versions and the compile start (or session start) they were read before.</summary>
        internal sealed class AcceptedSnapshot
        {
            public long Anchor;
            /// <summary>The capture reached every input; when false, a domain load adds the missing ones.</summary>
            public bool Complete;
            public Dictionary<string, AcceptedVersion> Versions = new(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Compile-time facts for the freshness classifier; immutable, safe to read off the main thread.</summary>
        internal sealed class Baseline
        {
            public long SessionBaselineTicks;
            public long DomainLoadedTicks;
            public long LastSuccessTicks;
            /// <summary>Start of the last editor compile pass, successful or not.</summary>
            public long LastAttemptTicks;
            public Dictionary<string, long> AsOf = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>Script imports: path → (file time when imported, import time).</summary>
            public Dictionary<string, KeyValuePair<long, long>> Imported = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>Assemblies rebuilt by a successful compile that finished after this domain loaded.</summary>
            public List<string> RebuiltSinceLoad = new();

            /// <summary>Every source of <paramref name="assembly"/> modified at or before this is in it.</summary>
            public long CompiledAsOf(string assembly) =>
                Math.Max(SessionBaselineTicks, assembly != null && AsOf.TryGetValue(assembly, out var t) ? t : 0);

            /// <summary>When this version (same file time) of <paramref name="path"/> was imported, or null.</summary>
            public long? ImportedAt(string path, long modifiedTicks) =>
                path != null && Imported.TryGetValue(path, out var f) && f.Key == modifiedTicks ? f.Value : (long?)null;

            /// <summary>
            /// This version was imported and a later compile succeeded, so it is in the
            /// loaded code — even when its timestamp is in the future or the compiler
            /// found nothing to rebuild.
            /// </summary>
            public bool IsAccounted(string path, long modifiedTicks) => ImportedAt(path, modifiedTicks) is long at && LastSuccessTicks >= at;

            /// <summary>This version was imported and a compile (successful or not) started afterwards.</summary>
            public bool WasAttempted(string path, long modifiedTicks) => ImportedAt(path, modifiedTicks) is long at && LastAttemptTicks >= at;
        }

        internal const string RecordsKey = "UnityMCP.CompileHistory";
        internal const string AsOfKey = "UnityMCP.CompiledAsOf";
        internal const string BaselineKey = "UnityMCP.SessionBaselineUtc";
        internal const string ImportsKey = "UnityMCP.ImportedSources";
        internal const string PendingKey = "UnityMCP.FailedPassAssemblies";
        internal const string AttemptKey = "UnityMCP.LastCompileAttemptUtc";
        /// <summary>"anchor\tcomplete" (1 or 0) on the first line, then one "path\tticks\tlength\tassembly" line per source.</summary>
        internal const string AcceptedKey = "UnityMCP.AcceptedSourceVersions";
        private const string AnyAssembly = "*";
        private const int MaxRecords = 8;
        private const int MaxErrorsPerRecord = 50;
        private const int MaxImports = 1000;

        /// <summary>Storage seam (SessionState in production; a dictionary in tests).</summary>
        internal static Func<string, string> Get = key => SessionState.GetString(key, null);
        internal static Action<string, string> Set = (key, value) => SessionState.SetString(key, value);

        /// <summary>Last write of Library/ScriptAssemblies/&lt;name&gt;.dll (ticks, 0 = missing). Seam for tests.</summary>
        internal static Func<string, long> AssemblyWriteTicks = name =>
        {
            try
            {
                var t = File.GetLastWriteTimeUtc(Path.Combine("Library", "ScriptAssemblies", name + ".dll"));
                return t.Year > 1601 ? t.Ticks : 0;
            }
            catch { return 0; }
        };

        /// <summary>When this domain loaded: the code running now is what Library/ScriptAssemblies held then.</summary>
        internal static DateTime DomainLoadedUtc = DateTime.UtcNow;

        /// <summary>
        /// Reads the editable compile inputs written at or before the anchor, except
        /// the paths in the second argument (main thread). Seam for tests.
        /// </summary>
        internal static Func<long, ICollection<string>, InputCapture> CaptureInputs =
            (anchor, skip) => SourceFreshness.CaptureCompileInputs(anchor, skip, SourceFreshness.SweepBudget);

        private static Record s_Current;
        private static volatile Baseline s_Published;
        private static readonly char[] Separators = { '\t', '\n', '\r' };
        private static string s_AcceptedRaw;
        private static AcceptedSnapshot s_AcceptedParsed;
        private static readonly Dictionary<string, bool> s_PackageEditable = new(StringComparer.OrdinalIgnoreCase);

        [InitializeOnLoadMethod]
        private static void Hook()
        {
            DomainLoadedUtc = DateTime.UtcNow;
            // The first domain of the editor session: whatever Unity compiled at
            // startup is what loaded, so every older edit is in it.
            try { if (string.IsNullOrEmpty(Get(BaselineKey))) Set(BaselineKey, DomainLoadedUtc.Ticks.ToString(CultureInfo.InvariantCulture)); } catch { }
            // Make sure the versions of the loaded code are known: now when the
            // package list is (the domain after a compile, or the one play mode
            // loads), and again once the load settles. A capture that ran out of
            // time continues every few editor seconds until it is complete, so a
            // large project has its snapshot before play mode lists every script.
            // A report that arrives before a capture ran is recorded under the old rule.
            try
            {
                if (MCPServer.IsMainEditorProcess())
                {
                    if (PackagesRegistered()) EnsureAccepted();
                    EditorApplication.delayCall += ContinueAccepted;
                }
            }
            catch { }
            // Synchronous: the reload that follows a successful compile can run
            // before the next editor tick and would lose the record.
            CompilationPipeline.compilationStarted += _ => OnStarted(DateTime.UtcNow, IsBuildingPlayer());
            CompilationPipeline.assemblyCompilationFinished += (path, messages) =>
                OnAssemblyFinished(path, (messages ?? Array.Empty<CompilerMessage>())
                    .Where(m => m.type == CompilerMessageType.Error)
                    .Select(m => new Dictionary<string, object> { { "file", m.file }, { "line", m.line }, { "message", m.message } }));
            CompilationPipeline.compilationFinished += _ => OnFinished(DateTime.UtcNow);
            Publish();
        }

        private static bool IsBuildingPlayer()
        {
            try { return BuildPipeline.isBuildingPlayer; } catch { return false; }
        }

        /// <summary>The package list is known: a capture then covers embedded and local packages too.</summary>
        private static bool PackagesRegistered()
        {
            try { return UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages().Length > 0; }
            catch { return false; }
        }

        /// <summary>An editor compile writes its assemblies to Library/ScriptAssemblies; a player build elsewhere.</summary>
        internal static bool IsEditorOutput(string assemblyPath) =>
            !string.IsNullOrEmpty(assemblyPath) &&
            assemblyPath.Replace('\\', '/').IndexOf("Library/ScriptAssemblies/", StringComparison.OrdinalIgnoreCase) >= 0;

        internal static bool IsScriptSource(string path) =>
            !string.IsNullOrEmpty(path) &&
            (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase));

        internal static void OnStarted(DateTime nowUtc, bool playerBuild)
        {
#if UNITY_6000_6_OR_NEWER
            SourceFreshness.CompilerInputProofStarted(playerBuild);
#endif
            var r = new Record { StartTicks = nowUtc.Ticks, StartedDuringPlayerBuild = playerBuild };
            s_Current = r;
            // The compiler reads its inputs after this callback, so this is the
            // version a successful pass compiled (a file written later has a
            // newer time and is left out of the snapshot).
            if (!playerBuild)
            {
                try { r.Inputs = CaptureInputs?.Invoke(r.StartTicks, Array.Empty<string>()); }
                catch { r.Inputs = null; }
            }
        }

        internal static void OnAssemblyFinished(string assemblyPath, IEnumerable<Dictionary<string, object>> errors)
        {
            var r = s_Current ??= new Record { StartTicks = DateTime.UtcNow.Ticks };
            var errorList = errors?.ToList() ?? new List<Dictionary<string, object>>();
            foreach (var e in errorList)
                if (r.Errors.Count < MaxErrorsPerRecord) r.Errors.Add(e);
            if (!IsEditorOutput(assemblyPath)) { r.NonEditorOutputs++; return; }
            r.EditorOutputs++;
            if (errorList.Count > 0) return;
            var name = Path.GetFileNameWithoutExtension(assemblyPath);
            if (!r.Assemblies.Contains(name, StringComparer.OrdinalIgnoreCase)) r.Assemblies.Add(name);
        }

        internal static void OnFinished(DateTime nowUtc)
        {
            var r = s_Current ?? new Record { StartTicks = nowUtc.Ticks };
            s_Current = null;
            r.FinishTicks = nowUtc.Ticks;
            r.Success = r.Errors.Count == 0;
            // The outputs decide: an editor compile that runs while a player build
            // is in progress still writes Library/ScriptAssemblies.
            r.PlayerBuild = r.EditorOutputs == 0 && (r.NonEditorOutputs > 0 || r.StartedDuringPlayerBuild);
#if UNITY_6000_6_OR_NEWER
            try { SourceFreshness.CompilerInputProofFinished(r.Success && !r.PlayerBuild, r.Assemblies); }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[UnityMCP] Could not retain compiler-input proof: " + ex.Message); }
#endif
            try { Append(r); } catch { /* SessionState unavailable: no history */ }
        }

        internal static void Append(Record r)
        {
            if (!r.PlayerBuild)
            {
                var pending = LoadTicksMap(PendingKey);
                if (r.Success)
                {
                    var asOf = LoadTicksMap(AsOfKey);
                    foreach (var a in r.Assemblies) asOf[a] = r.StartTicks;
                    asOf[AnyAssembly] = r.StartTicks;
                    // Assemblies an earlier failed pass built (its DLL is still the
                    // one on disk) load with the reload that follows this pass.
                    foreach (var kv in pending)
                    {
                        if (r.Assemblies.Contains(kv.Key, StringComparer.OrdinalIgnoreCase) || AssemblyWriteTicks(kv.Key) < kv.Value) continue;
                        if (!asOf.TryGetValue(kv.Key, out var current) || current < kv.Value) asOf[kv.Key] = kv.Value;
                        r.Promoted.Add(kv.Key);
                    }
                    pending.Clear();
                    SaveTicksMap(AsOfKey, asOf);
                }
                else
                {
                    foreach (var a in r.Assemblies) pending[a] = r.StartTicks;
                }
                SaveTicksMap(PendingKey, pending);
                if (r.StartTicks > (ParseTicks(Get(AttemptKey)) ?? 0)) Set(AttemptKey, r.StartTicks.ToString(CultureInfo.InvariantCulture));
                // Failed passes and player builds load nothing: they keep the snapshot.
                if (r.Success) StoreAccepted(r.StartTicks, r.Inputs);
            }
            var records = LoadRecords();
            records.Add(r);
            while (records.Count > MaxRecords) records.RemoveAt(0);
            Set(RecordsKey, MiniJSON.Serialize(records.Select(ToJson).Cast<object>().ToList()));
            Publish();
        }

        /// <summary>
        /// The editor compiles that STARTED at or after <paramref name="notBeforeUtc"/>
        /// (player builds excluded), merged: compiled assemblies are the union, errors
        /// and success are the latest pass's (it re-reports what still fails). Null
        /// when none ran — never a compile from before the request.
        /// </summary>
        public static CompilationOutcome Since(DateTime notBeforeUtc)
        {
            List<Record> records;
            try { records = LoadRecords(); } catch { return null; }
            var window = records.Where(r => !r.PlayerBuild && r.StartTicks >= notBeforeUtc.Ticks).ToList();
            if (window.Count == 0) return null;
            var last = window[window.Count - 1];
            var outcome = new CompilationOutcome { Compiled = true, Success = last.Success };
            foreach (var e in last.Errors) outcome.Errors.Add(e);
            foreach (var r in window)
                foreach (var a in r.Assemblies)
                    if (!outcome.Assemblies.Contains(a, StringComparer.OrdinalIgnoreCase)) outcome.Assemblies.Add(a);
            return outcome;
        }

        /// <summary>Remembers that these sources (path → file time) were imported at <paramref name="importUtc"/> (see <see cref="Baseline.IsAccounted"/>).</summary>
        public static void RecordImports(IEnumerable<KeyValuePair<string, long>> files, DateTime importUtc)
        {
            try
            {
                var batch = files.GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).ToList();
                if (batch.Count == 0) return;
                var names = new HashSet<string>(batch.Select(f => f.Key), StringComparer.OrdinalIgnoreCase);
                var raw = MiniJSON.Deserialize(Get(ImportsKey) ?? "") as List<object> ?? new List<object>();
                var rows = raw.OfType<Dictionary<string, object>>()
                    .Where(d => !(d.TryGetValue("p", out var p) && p is string s && names.Contains(s)))
                    .ToList();
                foreach (var f in batch)
                    rows.Add(new Dictionary<string, object> { { "p", f.Key }, { "m", f.Value.ToString(CultureInfo.InvariantCulture) }, { "i", importUtc.Ticks.ToString(CultureInfo.InvariantCulture) } });
                if (rows.Count > MaxImports) rows.RemoveRange(0, rows.Count - MaxImports);
                Set(ImportsKey, MiniJSON.Serialize(rows.Cast<object>().ToList()));
            }
            catch { }
            Publish();
        }

        /// <summary>Same as the <see cref="FileStamp"/> overload outside play mode, with the file length unknown.</summary>
        internal static bool RecordObservedImports(IEnumerable<string> paths, bool afterDomainReload, DateTime nowUtc, Func<string, long?> modifiedTicks) =>
            RecordObservedImports(paths, afterDomainReload, false, nowUtc, p => modifiedTicks(p) is long m ? new FileStamp(m, -1) : (FileStamp?)null);

        /// <summary>
        /// Sources the asset database reports as imported (AssetPostprocessor). When
        /// the import caused a compile and domain reload, Unity reports it only after
        /// the reload, so the import happened before the compile that caused it.
        /// A file changed after that moment is left out: only a later import or
        /// compile can prove its new content is loaded.
        ///
        /// Entering play mode reloads the domain and Unity then lists every script
        /// again, imported or not (<paramref name="afterDomainReload"/> and
        /// <paramref name="playing"/>, which is isPlayingOrWillChangePlaymode). In
        /// such a report only, a script whose time and length match the version the
        /// loaded code was built from (<see cref="LoadAccepted"/>), and whose time
        /// is covered (<see cref="Baseline.CompiledAsOf"/>: the last successful
        /// compile that rebuilt its assembly, or the session start), adds no row, so
        /// the report changes nothing. The same holds for the report after a compile's
        /// domain reload during play mode (Recompile And Continue Playing); there a
        /// touched script in an assembly the compile did not rebuild has a newer
        /// time and gets its row as before. A script edited during play mode without
        /// a compile is imported without a domain reload and is recorded as before,
        /// like every other report. Scripts of immutable packages are never recorded.
        /// Returns true when every reported path was such an unchanged version.
        /// </summary>
        internal static bool RecordObservedImports(IEnumerable<string> paths, bool afterDomainReload, bool playing, DateTime nowUtc, Func<string, FileStamp?> stamp)
        {
            var at = nowUtc;
            if (afterDomainReload)
            {
                var cause = LoadRecords().LastOrDefault(r => !r.PlayerBuild && r.FinishTicks <= DomainLoadedUtc.Ticks);
                at = new DateTime((cause?.StartTicks ?? DomainLoadedUtc.Ticks) - 1, DateTimeKind.Utc);
            }
            AcceptedSnapshot accepted = null;
            Baseline baseline = null;
            if (afterDomainReload && playing)
                try { accepted = LoadAccepted(); } catch { }
            var rows = new List<KeyValuePair<string, long>>();
            var allUnchanged = true;
            var any = false;
            foreach (var p in paths)
            {
                any = true;
                if (!IsEditablePath(p)) { allUnchanged = false; continue; }
                if (!(stamp(p) is FileStamp s)) { allUnchanged = false; continue; }
                // The recorded version, and its time alone already proves it is in the
                // loaded build. A newer time (a touch or an identical rewrite reported
                // after a compile's reload during play mode) needs the row below.
                if (accepted != null && s.Length >= 0 && accepted.Versions.TryGetValue(p, out var v)
                    && v.Ticks == s.Ticks && v.Length == s.Length && s.Ticks <= (baseline ??= Publish()).CompiledAsOf(v.Assembly))
                    continue;
                allUnchanged = false;
                if (s.Ticks <= at.Ticks) rows.Add(new KeyValuePair<string, long>(p, s.Ticks));
            }
            RecordImports(rows, at);
            return any && allUnchanged;
        }

        /// <summary>
        /// Assets/ and embedded or local packages. Scripts of other packages cannot
        /// be edited, and reports of them never affect freshness.
        /// </summary>
        internal static bool IsEditablePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (!path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) return true;
            var slash = path.IndexOf('/', "Packages/".Length);
            if (slash < 0) return false;
            var package = path.Substring(0, slash);
            lock (s_PackageEditable)
                if (s_PackageEditable.TryGetValue(package, out var known)) return known;
            bool editable;
            try
            {
                var info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
                // No such package (yet): skip this report, look it up again next time.
                if (info == null) return false;
                editable = info.source == UnityEditor.PackageManager.PackageSource.Embedded || info.source == UnityEditor.PackageManager.PackageSource.Local;
            }
            catch { return true; /* package API unavailable: record it as before */ }
            lock (s_PackageEditable) s_PackageEditable[package] = editable;
            return editable;
        }

        // ─── Accepted versions (the inputs the loaded code was built from) ──

        /// <summary>
        /// Stores the versions read before <paramref name="anchor"/> as the loaded
        /// ones. Null erases the snapshot, so every report is recorded as before.
        /// </summary>
        internal static void StoreAccepted(long anchor, InputCapture inputs)
        {
            s_AcceptedRaw = null;
            s_AcceptedParsed = null;
            if (inputs?.Versions == null) { Set(AcceptedKey, ""); return; }
            var sb = new StringBuilder();
            sb.Append(anchor.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(inputs.Complete ? '1' : '0').Append('\n');
            foreach (var kv in inputs.Versions)
            {
                var v = kv.Value;
                if (v == null || v.Ticks > anchor || string.IsNullOrEmpty(kv.Key) || kv.Key.IndexOfAny(Separators) >= 0) continue;
                sb.Append(kv.Key).Append('\t')
                    .Append(v.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(v.Length.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(v.Assembly ?? "").Append('\n');
            }
            Set(AcceptedKey, sb.ToString());
        }

        /// <summary>The stored snapshot (parsed once per change), or null when none is stored.</summary>
        internal static AcceptedSnapshot LoadAccepted()
        {
            var raw = Get(AcceptedKey);
            if (string.IsNullOrEmpty(raw)) return null;
            if (s_AcceptedParsed != null && string.Equals(raw, s_AcceptedRaw, StringComparison.Ordinal)) return s_AcceptedParsed;
            var lines = raw.Split('\n');
            var header = lines[0].Split('\t');
            if (!(ParseTicks(header[0]) is long anchor)) return null;
            var snapshot = new AcceptedSnapshot { Anchor = anchor, Complete = header.Length > 1 && header[1] == "1" };
            for (var i = 1; i < lines.Length; i++)
            {
                var f = lines[i].Split('\t');
                if (f.Length < 4 || !(ParseTicks(f[1]) is long ticks) || !(ParseTicks(f[2]) is long length)) continue;
                snapshot.Versions[f[0]] = new AcceptedVersion { Ticks = ticks, Length = length, Assembly = f[3].Length > 0 ? f[3] : null };
            }
            s_AcceptedRaw = raw;
            s_AcceptedParsed = snapshot;
            return snapshot;
        }

        /// <summary>The anchor of the stored snapshot, or null.</summary>
        internal static long? AcceptedAnchor()
        {
            var raw = Get(AcceptedKey);
            if (string.IsNullOrEmpty(raw)) return null;
            var end = raw.IndexOfAny(Separators);
            return ParseTicks(end < 0 ? raw : raw.Substring(0, end));
        }

        /// <summary>
        /// Records the inputs of the loaded code when the domain loads and no
        /// recorded compile covers it: the session's first domain, a compile whose
        /// capture failed, or the first domain after a package update (an older
        /// package saw the compile). Completes a capture that ran out of time or
        /// did not know the package list. Either way the versions are read after
        /// the fact, so only those <see cref="VerifiedAfterTheFact"/> keeps are added.
        /// </summary>
        internal static void EnsureAccepted()
        {
            try
            {
                // A compile is running: its own capture replaces the snapshot.
                if (s_Current != null) return;
                var sessionBaseline = ParseTicks(Get(BaselineKey)) ?? DomainLoadedUtc.Ticks;
                var anchor = Math.Max(sessionBaseline, LoadTicksMap(AsOfKey).TryGetValue(AnyAssembly, out var lastSuccess) ? lastSuccess : 0);
                var stored = LoadAccepted();
                var topUp = stored != null && stored.Anchor == anchor;
                if (topUp && stored.Complete) return;
                var capture = CaptureInputs?.Invoke(anchor, topUp ? (ICollection<string>)stored.Versions.Keys : Array.Empty<string>());
                if (capture?.Versions == null)
                {
                    // A snapshot of other code must not vouch for this one.
                    if (!topUp) StoreAccepted(anchor, null);
                    return;
                }
                var result = new InputCapture { Versions = VerifiedAfterTheFact(capture.Versions, anchor), Complete = capture.Complete };
                if (topUp)
                    foreach (var kv in stored.Versions)
                        result.Versions[kv.Key] = kv.Value;
                StoreAccepted(anchor, result);
            }
            catch { }
        }

        /// <summary>Rounds of <see cref="TopUpRound"/> in this domain.</summary>
        private static int s_TopUpRounds;
        /// <summary>The most rounds one domain runs; past them, what is still missing keeps the old rule.</summary>
        internal const int MaxTopUpRounds = 20;
        /// <summary>Editor seconds between two rounds: each can hold the main thread for a whole capture budget.</summary>
        private const double TopUpIntervalSeconds = 3;

        /// <summary>
        /// One round of the domain-load capture: <see cref="EnsureAccepted"/>, then
        /// whether another round is wanted. It is while the stored snapshot is
        /// incomplete (a project with more inputs than one capture budget reads)
        /// and fewer than <see cref="MaxTopUpRounds"/> rounds ran in this domain.
        /// </summary>
        internal static bool TopUpRound()
        {
            EnsureAccepted();
            if (++s_TopUpRounds >= MaxTopUpRounds) return false;
            try { return LoadAccepted() is AcceptedSnapshot s && !s.Complete; }
            catch { return false; }
        }

        /// <summary>
        /// Runs <see cref="TopUpRound"/> once the domain load settles, then again
        /// <see cref="TopUpIntervalSeconds"/> apart while it wants another round,
        /// so a large project's snapshot is complete before play mode lists every
        /// script. A round waits while play mode or a compile runs; a domain that
        /// either one loads starts its own rounds.
        /// </summary>
        private static void ContinueAccepted()
        {
            if (!TopUpRound()) return;
            var due = EditorApplication.timeSinceStartup + TopUpIntervalSeconds;
            EditorApplication.CallbackFunction wait = null;
            wait = () =>
            {
                if (EditorApplication.timeSinceStartup < due || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling) return;
                EditorApplication.update -= wait;
                try { ContinueAccepted(); } catch { }
            };
            EditorApplication.update += wait;
        }

        /// <summary>
        /// The versions a capture taken after the fact may accept. A file is in the
        /// loaded build of its assembly only if it was written before that build:
        /// the assembly in Library/ScriptAssemblies must be known, written before
        /// this domain loaded and after the file, and no import of the file may be
        /// recorded after it (an import then could have brought a version with an
        /// old file time that the build does not contain).
        /// </summary>
        internal static Dictionary<string, AcceptedVersion> VerifiedAfterTheFact(Dictionary<string, AcceptedVersion> versions, long anchor)
        {
            var result = new Dictionary<string, AcceptedVersion>(StringComparer.OrdinalIgnoreCase);
            var imported = LoadImportTimes();
            var built = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in versions)
            {
                var v = kv.Value;
                if (v == null || v.Ticks > anchor || string.IsNullOrEmpty(v.Owner)) continue;
                if (!built.TryGetValue(v.Owner, out var dll)) built[v.Owner] = dll = AssemblyWriteTicks(v.Owner);
                if (dll <= 0 || dll > DomainLoadedUtc.Ticks || v.Ticks >= dll) continue;
                if (imported.TryGetValue(kv.Key, out var importedAt) && importedAt > dll) continue;
                result[kv.Key] = v;
            }
            return result;
        }

        /// <summary>Path → import time of the recorded import rows.</summary>
        private static Dictionary<string, long> LoadImportTimes()
        {
            var times = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (MiniJSON.Deserialize(Get(ImportsKey) ?? "") is List<object> rows)
                foreach (var d in rows.OfType<Dictionary<string, object>>())
                    if (d.TryGetValue("p", out var p) && p is string path && ParseTicks(d.TryGetValue("i", out var i) ? i as string : null) is long at)
                        times[path] = times.TryGetValue(path, out var known) ? Math.Max(known, at) : at;
            return times;
        }

        /// <summary>Forgets the parsed snapshot and the package lookups (tests).</summary>
        internal static void ResetAcceptedCache()
        {
            s_AcceptedRaw = null;
            s_AcceptedParsed = null;
            s_TopUpRounds = 0;
            lock (s_PackageEditable) s_PackageEditable.Clear();
        }

        /// <summary>The latest published baseline (any thread; storage is only read on the main thread, by <see cref="Publish"/>).</summary>
        public static Baseline Current => s_Published ?? new Baseline { SessionBaselineTicks = DomainLoadedUtc.Ticks, DomainLoadedTicks = DomainLoadedUtc.Ticks };

        /// <summary>Rebuilds the baseline from storage (main thread) and publishes it for off-thread readers.</summary>
        internal static Baseline Publish()
        {
            var b = new Baseline { DomainLoadedTicks = DomainLoadedUtc.Ticks };
            try
            {
                b.SessionBaselineTicks = ParseTicks(Get(BaselineKey)) ?? DomainLoadedUtc.Ticks;
                b.LastAttemptTicks = ParseTicks(Get(AttemptKey)) ?? 0;
                foreach (var kv in LoadTicksMap(AsOfKey))
                {
                    if (kv.Key == AnyAssembly) b.LastSuccessTicks = kv.Value;
                    else b.AsOf[kv.Key] = kv.Value;
                }
                if (MiniJSON.Deserialize(Get(ImportsKey) ?? "") is List<object> imports)
                    foreach (var d in imports.OfType<Dictionary<string, object>>())
                        if (d.TryGetValue("p", out var p) && p is string path && ParseTicks(d.TryGetValue("m", out var m) ? m as string : null) is long mt && ParseTicks(d.TryGetValue("i", out var i) ? i as string : null) is long it)
                            b.Imported[path] = new KeyValuePair<long, long>(mt, it);
                foreach (var r in LoadRecords())
                    if (r.Success && !r.PlayerBuild && r.FinishTicks > b.DomainLoadedTicks)
                        foreach (var a in r.Assemblies.Concat(r.Promoted))
                            if (!b.RebuiltSinceLoad.Contains(a, StringComparer.OrdinalIgnoreCase)) b.RebuiltSinceLoad.Add(a);
            }
            catch { b.SessionBaselineTicks = Math.Max(b.SessionBaselineTicks, 0); }
            s_Published = b;
            return b;
        }

        internal static List<Record> LoadRecords()
        {
            var list = new List<Record>();
            if (!(MiniJSON.Deserialize(Get(RecordsKey) ?? "") is List<object> raw)) return list;
            foreach (var d in raw.OfType<Dictionary<string, object>>())
            {
                var r = new Record
                {
                    StartTicks = ParseTicks(d.TryGetValue("s", out var s) ? s as string : null) ?? 0,
                    FinishTicks = ParseTicks(d.TryGetValue("f", out var f) ? f as string : null) ?? 0,
                    Success = d.TryGetValue("ok", out var ok) && ok is bool b && b,
                    PlayerBuild = d.TryGetValue("pb", out var pb) && pb is bool p && p
                };
                if (d.TryGetValue("a", out var a) && a is List<object> asms) r.Assemblies = asms.OfType<string>().ToList();
                if (d.TryGetValue("p", out var pr) && pr is List<object> promoted) r.Promoted = promoted.OfType<string>().ToList();
                if (d.TryGetValue("e", out var e) && e is List<object> errs) r.Errors = errs.OfType<Dictionary<string, object>>().ToList();
                list.Add(r);
            }
            return list;
        }

        private static Dictionary<string, object> ToJson(Record r)
        {
            var d = new Dictionary<string, object>
            {
                { "s", r.StartTicks.ToString(CultureInfo.InvariantCulture) },
                { "f", r.FinishTicks.ToString(CultureInfo.InvariantCulture) },
                { "ok", r.Success },
                { "pb", r.PlayerBuild },
                { "a", r.Assemblies.Cast<object>().ToList() },
                { "e", r.Errors.Cast<object>().ToList() }
            };
            if (r.Promoted.Count > 0) d["p"] = r.Promoted.Cast<object>().ToList();
            return d;
        }

        private static Dictionary<string, long> LoadTicksMap(string key)
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (MiniJSON.Deserialize(Get(key) ?? "") is Dictionary<string, object> raw)
                foreach (var kv in raw)
                    if (ParseTicks(kv.Value as string) is long t) map[kv.Key] = t;
            return map;
        }

        private static void SaveTicksMap(string key, Dictionary<string, long> map) =>
            Set(key, MiniJSON.Serialize(map.ToDictionary(kv => kv.Key, kv => (object)kv.Value.ToString(CultureInfo.InvariantCulture))));

        private static long? ParseTicks(string s) =>
            long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : (long?)null;
    }

    /// <summary>
    /// Records the script imports the asset database reports, however they were
    /// triggered (a focused editor's auto refresh, manage_asset import, an IDE
    /// save), so a touched or identically rewritten file counts as loaded once a
    /// later compile succeeds. Only OnPostprocessAllAssets: per-asset callbacks
    /// would become an import dependency and reimport the project.
    /// </summary>
    internal sealed class SourceImportRecorder : AssetPostprocessor
    {
        private static bool? s_MainProcess;

        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths, bool didDomainReload)
        {
            var scripts = (importedAssets ?? Array.Empty<string>()).Concat(movedAssets ?? Array.Empty<string>()).Where(CompileHistory.IsScriptSource).ToList();
            // A move or delete changes which scripts exist where.
            var structural = (movedAssets != null && movedAssets.Any(CompileHistory.IsScriptSource)) ||
                (deletedAssets != null && deletedAssets.Any(CompileHistory.IsScriptSource));
            if (scripts.Count == 0 && !structural) return;
            s_MainProcess ??= MCPServer.IsMainEditorProcess();
            if (s_MainProcess != true) return;
            var unchanged = false;
            try
            {
                // No capture here: one taken now would read the very files this
                // report lists and vouch for them. Without a snapshot the report is
                // recorded under the old rule.
                var playing = false;
                try { playing = EditorApplication.isPlayingOrWillChangePlaymode; } catch { }
                unchanged = scripts.Count > 0 && CompileHistory.RecordObservedImports(scripts, didDomainReload, playing, DateTime.UtcNow, p =>
                {
                    try
                    {
                        var file = new FileInfo(Path.GetFullPath(FileUtil.GetPhysicalPath(p)));
                        if (!file.Exists) return null;
                        var t = file.LastWriteTimeUtc;
                        return t.Year > 1601 ? new CompileHistory.FileStamp(t.Ticks, file.Length) : (CompileHistory.FileStamp?)null;
                    }
                    catch { return null; }
                });
            }
            finally
            {
                // Unity re-reporting, on entering play mode, the scripts the loaded
                // code was built from changes nothing the source map holds, so the
                // inventory is kept.
                if (structural || !unchanged) SourceFreshness.MarkMapDirty();
            }
        }
    }
}

#endif
