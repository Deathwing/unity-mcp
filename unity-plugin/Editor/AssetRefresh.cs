// AssetRefresh — manage_editor refresh_assets: bring the loaded assemblies in
// line with the script sources on disk, and say truthfully whether they are.
//
// AssetDatabase.Refresh() relies on the OS file watcher: an edit it missed (an
// unfocused editor, a write that landed during a running import) is never
// imported, so nothing compiles. After the Refresh, SourceFreshness therefore
// finds every source modified after its assembly's last compile (plus new
// scripts the asset database has not imported and scripts Unity left out of
// their compile), force-imports what the compile needs to cover them in one
// asset-editing batch (ImportTargets: one script per assembly suffices for
// the rest), waits for the compile they cause and checks again. `compiled` is
// only ever a compile that STARTED during this call (one another tool started
// meanwhile counts too), never one from before it.
//
// Imported scripts that Unity's compile list still leaves out after that
// import (see SourceFreshness) are re-registered by default: no import or
// compile adds them, a move does (repairOmitted:false only reports them).
//
// Resume guard: a successful compile reloads the domain and the bridge re-sends
// the call. The phase is written to the ExecutionLedger BEFORE anything is
// imported or a compile is requested, and a re-sent call in that phase only
// reports. Re-importing there would compile and reload again — forever,
// whenever something stays stale.
//
// Cancel: unity_cancel on a running refresh is checked before the imports and
// again before the moves, so a canceled refresh never starts moving scripts. A
// cancel that answers the re-send instead of the report (CancelMarkers) still
// names any script a failed move back left at its temporary name
// (LeftBehindRepairs).

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.Compilation;

namespace UnityMCP
{
    internal static class AssetRefresh
    {
        internal const string CompileRequestedPhase = "compile-requested";
        private const int MaxImports = 200;
        private const int MaxListed = 20;
        private const int MaxRepairs = 10;
        private const int CompileTimeoutSeconds = 120;

        // Test seams: record instead of touching the asset database / compiler.
        internal static Action RefreshOverride;
        internal static Action<IList<string>> ImportOverride;
        internal static Action RequestCompileOverride;
        internal static Func<bool, DateTime, Task<CompilationOutcome>> WaitOverride;
        internal static Func<string, string, string> MoveOverride;

        /// <summary>AssetDatabase.Refresh(), or <see cref="RefreshOverride"/> under test.</summary>
        private static void RefreshAssetDatabase()
        {
            if (RefreshOverride != null) { RefreshOverride(); return; }
            AssetDatabase.Refresh();
        }

        public static async Task<object> RunAsync(Dictionary<string, object> args)
        {
            var resumed = ExecutionLedger.Resumed;
            var since = resumed?.StartedUtc ?? DateTime.UtcNow;
            var note = ExecutionLedger.ParseNote(resumed?.Note);
            if (resumed != null && note.TryGetValue("phase", out var phase) && phase == CompileRequestedPhase)
                return await ReportAfterReloadAsync(since, note);

            var force = ToolRegistry.GetBool(args, "force");
            var repair = ToolRegistry.GetBool(args, "repairOmitted", true);
            if (!TryGetPaths(args, out var explicitPaths, out var pathError)) return pathError;

            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                var conflict = ConflictsBeforeRefresh(explicitPaths);
                if (conflict != null) return conflict;
                RefreshAssetDatabase();
                var current = SourceFreshness.Probe();
                return new Dictionary<string, object>
                {
                    { "refreshed", true },
                    { "compileRequested", false },
                    { "compiled", false },
                    { "fresh", current.Fresh },
                    { "freshness", new Dictionary<string, object> { { "stillStale", PendingList(current) }, { "stillStaleCount", current.PendingCount } } },
                    { "note", "Play mode: assets refreshed but scripts are not recompiled until play mode exits — manage_editor {action:'stop'}, then refresh_assets again." },
                };
            }

            // A compile already running started before this call: wait it out. If
            // it reloads the domain, the re-sent call starts over from here.
            if (EditorApplication.isCompiling) await CompilationWaiter.WaitWhileCompilingAsync(CompileTimeoutSeconds);
            // unity_cancel answers cancel_requested while this call runs: a canceled
            // refresh never starts importing or moving the user's scripts.
            if (McpCancellation.IsCancellationRequested) return Canceled(null);

            SourceFreshness.Report before;
            List<string> targets;
            int overflow;
            bool compileRequested;
            var repairs = new List<Dictionary<string, object>>();
            var reimported = new List<string>();
            // After that await this call is no longer in its synchronous section: the refresh and
            // imports below hold the main thread, so they are named as known work, never read as a stall.
            using (LongOperations.Scope("asset_refresh"))
            {
                var conflict = ConflictsBeforeRefresh(explicitPaths);
                if (conflict != null) return conflict;
                RefreshAssetDatabase();
                before = SourceFreshness.Probe();

                conflict = ConflictsBeforeImport(before.PendingPaths.Concat(before.Omitted.Select(o => o.Path)).Concat(explicitPaths));
                if (conflict != null) return conflict;
                targets = ImportTargets(before, explicitPaths);
                overflow = Math.Max(0, targets.Count - MaxImports);
                if (overflow > 0) targets = targets.Take(MaxImports).ToList();
                compileRequested = force || targets.Any(IsCompilationInput);
                if (McpCancellation.IsCancellationRequested) return Canceled(null);

                if (targets.Count > 0 || force)
                {
                    var ledgerNote = new Dictionary<string, string>
                    {
                        { "phase", CompileRequestedPhase },
                        { "staleBefore", before.PendingCount.ToString(CultureInfo.InvariantCulture) },
                        { "reimported", EncodeList(targets) },
                        { "reimportedCount", targets.Count.ToString(CultureInfo.InvariantCulture) },
                        { "repair", "" }
                    };
                    // The compile usually reloads the domain, and the re-send's answer must still say what this call left out.
                    if (overflow > 0) ledgerNote["notReimported"] = overflow.ToString(CultureInfo.InvariantCulture);
                    // A custom importer can trigger a reload even for ordinary assets.
                    // A replay must still skip the import and report our original intent.
                    if (!compileRequested) ledgerNote["assetOnly"] = "1";
                    if (!repair) ledgerNote["repairOff"] = "1";
                    ExecutionLedger.Annotate(ExecutionLedger.FormatNote(ledgerNote));
                    reimported = ImportSources(targets);
                    // The moves compile and reload the domain: never start them after a cancel.
                    if (McpCancellation.IsCancellationRequested) return Canceled(reimported, compileRequested);
                    if (repair && compileRequested)
                    {
                        // Unity updates its compile list when it imports a script, so a script
                        // still missing from it now is one no compile will build.
                        repairs = RepairMissingFromPipeline(reimported);
                        if (repairs.Count > 0)
                        {
                            // A move out compiles, so this call is nearly always answered by its
                            // re-send after the reload: everything it must say goes in the note.
                            ledgerNote["repair"] = EncodeList(repairs.Select(d => (string)d["path"]));
                            ledgerNote["repairFailed"] = EncodeList(repairs.Where(d => !(d["repaired"] is bool ok && ok)).Select(d => (string)d["path"]));
                            ledgerNote["repairErrors"] = EncodeList(repairs.Where(d => d.ContainsKey("error")).Select(EncodeRepairError));
                            ExecutionLedger.Annotate(ExecutionLedger.FormatNote(ledgerNote));
                        }
                    }
                    if (force) RequestCompile();
                }
            }

            var outcome = await WaitAsync(compileRequested, since);
            var after = SourceFreshness.Probe();
            return BuildResult(before, before.PendingCount, reimported, reimported.Count, overflow, repairs, repair, compileRequested, outcome, after, resumed: false);
        }

        // Refresh can reconcile changed metadata before ImportAsset observes it.
        private static Dictionary<string, object> ConflictsBeforeRefresh(IEnumerable<string> explicitPaths)
        {
            var pending = SourceFreshness.Probe();
            return ConflictsBeforeImport(explicitPaths.Concat(pending.PendingPaths).Concat(pending.Omitted.Select(o => o.Path)));
        }

        private static Dictionary<string, object> ConflictsBeforeImport(IEnumerable<string> paths)
        {
            var conflicts = paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(AssetTools.DetectGuidConflict)
                .Where(error => error != null).Take(MaxListed).ToList();
            if (conflicts.Count == 0) return null;
            return ToolError.Make("GUID_CONFLICT", "Conflicting asset metadata prevents import or repair.",
                "Inspect the registered and on-disk identities and their references.", false,
                new Dictionary<string, object> { { "conflicts", conflicts } });
        }

        internal static Dictionary<string, object> Canceled(IList<string> reimported, bool compileRequested = true)
        {
            var count = reimported?.Count ?? 0;
            var extra = new Dictionary<string, object> { { "canceled", true } };
            if (count > 0)
            {
                extra["reimported"] = reimported.Take(MaxListed).Cast<object>().ToList();
                extra["reimportedCount"] = count;
            }
            var message = count > 0
                ? $"Canceled by client request after refresh_assets force-imported {count} asset(s). " +
                  (compileRequested ? "Imports may have started compilation. " : "No script compilation was requested. ") +
                  "No script was moved. Freshness was not checked again."
                : "Canceled by client request before refresh_assets force-imported or moved any script (its AssetDatabase.Refresh may already have run).";
            return ToolError.Make(ToolErrorCodes.Canceled, message,
                "unity_get_status.staleSources (or refresh_assets again) tells whether the loaded code matches the sources.", false, extra);
        }

        /// <summary>
        /// The scripts a refresh_assets call left at their temporary repair name,
        /// from its ExecutionLedger note (compile-requested phase); empty for any
        /// other record. A cancel that answers the call's re-send instead of
        /// <see cref="ReportAfterReloadAsync"/> reports them through this.
        /// </summary>
        internal static List<Dictionary<string, object>> LeftBehindRepairs(ExecutionLedger.Record prior)
        {
            if (prior == null) return new List<Dictionary<string, object>>();
            var note = ExecutionLedger.ParseNote(prior.Note);
            if (!(note.TryGetValue("phase", out var phase) && phase == CompileRequestedPhase)) return new List<Dictionary<string, object>>();
            return DecodeList(note.TryGetValue("repairErrors", out var re) ? re : null).Select(DecodeRepairError)
                .Where(d => d != null && d.ContainsKey("leftAt"))
                .GroupBy(d => (string)d["path"], StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        }

        /// <summary>The re-send after the reload our compile caused: report, never import or compile again.</summary>
        private static async Task<object> ReportAfterReloadAsync(DateTime since, Dictionary<string, string> note)
        {
            var outcome = await WaitAsync(false, since);
            var after = SourceFreshness.Probe();
            int Count(string key) => note.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            var reimported = DecodeList(note.TryGetValue("reimported", out var r) ? r : null);
            var failed = new HashSet<string>(DecodeList(note.TryGetValue("repairFailed", out var rf) ? rf : null), StringComparer.OrdinalIgnoreCase);
            var errors = DecodeList(note.TryGetValue("repairErrors", out var re) ? re : null).Select(DecodeRepairError).Where(d => d != null)
                .GroupBy(d => (string)d["path"], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var repairs = DecodeList(note.TryGetValue("repair", out var rp) ? rp : null)
                .Select(p => errors.TryGetValue(p, out var e) ? e : new Dictionary<string, object> { { "path", p }, { "moved", true }, { "repaired", !failed.Contains(p) } }).ToList();
            var repairOn = !note.ContainsKey("repairOff");
            return BuildResult(null, Count("staleBefore"), reimported, Math.Max(reimported.Count, Count("reimportedCount")), Count("notReimported"), repairs, repairOn, !note.ContainsKey("assetOnly"), outcome, after, resumed: true);
        }

        internal static bool IsCompilationInput(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return true;
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".cs":
                case ".asmdef":
                case ".asmref":
                case ".dll":
                case ".winmd":
                case ".rsp":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// What to import for <paramref name="before"/>, most needed first (the caller
        /// applies any cap): <paramref name="explicitPaths"/>; scripts the asset
        /// database has not imported, that no compile included yet, or (with
        /// <paramref name="includeOmitted"/>) that Unity left out of its compile list;
        /// changed assembly definitions and references; scripts the timestamp proof
        /// below cannot cover (a future time, written after the check, no assembly);
        /// then ONE stale script of each assembly that has no other import here;
        /// deleted sources last (only their removal is left for the compile).
        ///
        /// Why one per assembly: a ForceUpdate import rewrites a script's file time
        /// (see <see cref="ImportSources"/>), so importing every stale script
        /// re-stamped hundreds of files whose content had not changed (an updated
        /// package copied over with new file times, a branch switch). One import
        /// into an assembly is enough: the compile it causes brings that assembly up
        /// to date and reads all of its inputs, so once that compile succeeds every
        /// script of the assembly written before the import counts as loaded
        /// (SourceFreshness.AssembliesCheckedAsOf), whether the compiler rebuilt it
        /// or found its content unchanged. This keeps an updated package or a branch
        /// switch to a few imports, well inside the cap, so one call ends fresh. The
        /// script picked is one Unity already imported in its current version, which
        /// most likely really changed, else the first. The other scripts keep their
        /// file times; paths:[...] still force-imports any of them.
        /// </summary>
        internal static List<string> ImportTargets(SourceFreshness.Report before, IEnumerable<string> explicitPaths, bool includeOmitted = true)
        {
            var requested = (explicitPaths ?? Enumerable.Empty<string>()).Where(p => !string.IsNullOrEmpty(p)).ToList();
            var ordered = new List<string>(requested);
            ordered.AddRange(before.NotImported);
            ordered.AddRange(before.NotCompiled);
            if (includeOmitted) ordered.AddRange(before.Omitted.Select(o => o.Path));
            var live = before.Stale.Where(f => f.Kind != SourceFreshness.Kind.Deleted).ToList();
            ordered.AddRange(live.Where(f => !IsScript(f.Path)).Select(f => f.Path));
            var scripts = live.Where(f => IsScript(f.Path)).ToList();
            var own = new HashSet<SourceFreshness.Finding>(scripts.Where(f => NeedsOwnImport(f, before.ScannedTicks)));
            ordered.AddRange(scripts.Where(own.Contains).Select(f => f.Path));
            var named = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
            var covered = new HashSet<string>(scripts.Where(f => own.Contains(f) || named.Contains(f.Path)).Select(f => f.Assembly)
                .Where(a => !string.IsNullOrEmpty(a)), StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in scripts.Where(f => !own.Contains(f)).GroupBy(f => f.Assembly, StringComparer.OrdinalIgnoreCase))
            {
                if (covered.Contains(assembly.Key)) continue;
                ordered.Add((assembly.FirstOrDefault(f => f.ImportedTicks > 0) ?? assembly.First()).Path);
            }
            ordered.AddRange(before.Stale.Where(f => f.Kind == SourceFreshness.Kind.Deleted).Select(f => f.Path));
            return ordered.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool IsScript(string path) => path != null && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A stale script that an import of another script of its assembly cannot
        /// cover: a future time or another finding than a plain timestamp, a write
        /// after the check (it may postdate that import), or no known assembly.
        /// </summary>
        private static bool NeedsOwnImport(SourceFreshness.Finding f, long checkedTicks) =>
            f.Kind != SourceFreshness.Kind.Stale || string.IsNullOrEmpty(f.Assembly) || f.ModifiedTicks > checkedTicks;

        private static Task<CompilationOutcome> WaitAsync(bool requestIfNoneStarts, DateTime since) =>
            WaitOverride != null
                ? WaitOverride(requestIfNoneStarts, since)
                : CompilationWaiter.WaitForCompilationAsync(CompileTimeoutSeconds, requestIfNoneStarts, since);

        /// <summary>
        /// Force-imports <paramref name="paths"/> in one asset-editing batch (one
        /// import and compile pass, not one per file) and records their timestamps,
        /// so a file whose timestamp misleads (future, or touched without a code
        /// change) counts as compiled once a later compile succeeds.
        /// </summary>
        internal static List<string> ImportSources(IList<string> paths)
        {
            if (paths == null || paths.Count == 0) return new List<string>();
            if (ImportOverride != null) { ImportOverride(paths); return paths.ToList(); }
            var imported = new List<string>();
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (var p in paths)
                {
                    try
                    {
                        AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceUpdate);
                        imported.Add(p);
                    }
                    catch { /* reported through the after-check */ }
                }
            }
            finally { AssetDatabase.StopAssetEditing(); }
            // Read after the batch: a ForceUpdate import of a script rewrites its
            // file time, and the version that counts is the one now on disk.
            var stamps = new List<KeyValuePair<string, long>>();
            foreach (var p in imported)
            {
                if (!p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var t = File.GetLastWriteTimeUtc(Path.GetFullPath(FileUtil.GetPhysicalPath(p)));
                    if (t.Year > 1601) stamps.Add(new KeyValuePair<string, long>(p, t.Ticks));
                }
                catch { }
            }
            CompileHistory.RecordImports(stamps, DateTime.UtcNow);
            return imported;
        }

        internal static void RequestCompile()
        {
            if (RequestCompileOverride != null) { RequestCompileOverride(); return; }
            CompilationPipeline.RequestScriptCompilation();
        }

        /// <summary>
        /// Re-registers scripts Unity imported but leaves out of its compile list:
        /// it adds a script there only when it first imports it, and a move adds it
        /// again. Each one is moved to a temporary name and straight back, two plain
        /// MoveAsset calls in the same main-thread turn: inside StartAssetEditing the
        /// second move fails and leaves the file at the temporary name. GUID and
        /// content are kept; the compile the moves request builds the script.
        /// repaired = Unity's compile list includes it now. Paths are taken in the
        /// asset database's own letter case: its lookups ignore case, but moving
        /// back to a miscased path would rename the user's file.
        /// </summary>
        internal static List<Dictionary<string, object>> RepairOmitted(IList<string> paths)
        {
            var results = new List<Dictionary<string, object>>();
            if (paths == null || paths.Count == 0) return results;
            var move = MoveOverride ?? new Func<string, string, string>(AssetDatabase.MoveAsset);
            foreach (var given in paths)
            {
                var p = SourceFreshness.CanonicalPath(given);
                var dir = Path.GetDirectoryName(p)?.Replace('\\', '/');
                var name = $"{dir}/{Path.GetFileNameWithoutExtension(p)}.mcp-repair{Path.GetExtension(p)}";
                var tmp = MoveOverride != null ? name : AssetDatabase.GenerateUniqueAssetPath(name);
                // Judge each move by where the asset is afterwards, not only by the
                // returned error (an AssetModificationProcessor can veto a move);
                // under the test seam only the error is known.
                var guid = MoveOverride != null ? "" : AssetDatabase.AssetPathToGUID(p, AssetPathToGUIDOptions.OnlyExistingAssets);
                string Now() => string.IsNullOrEmpty(guid) ? null : AssetDatabase.GUIDToAssetPath(guid);
                var moveOut = move(p, tmp);
                if (Now() is string outAt ? !string.Equals(outAt, tmp, StringComparison.OrdinalIgnoreCase) : !string.IsNullOrEmpty(moveOut))
                {
                    var at = Now();
                    results.Add(RepairFailure(p, string.IsNullOrEmpty(at) || at == p ? null : at, string.IsNullOrEmpty(moveOut) ? "Unity did not move it" : moveOut));
                    continue;
                }
                var moveBack = move(tmp, p);
                var backAt = Now();
                results.Add((backAt != null ? backAt == p : string.IsNullOrEmpty(moveBack))
                    ? new Dictionary<string, object> { { "path", p }, { "moved", true } }
                    : RepairFailure(p, string.IsNullOrEmpty(backAt) ? tmp : backAt, string.IsNullOrEmpty(moveBack) ? "Unity did not move it back" : moveBack));
            }
            var moved = results.Where(d => d["moved"] is bool m && m).ToList();
            var still = new HashSet<string>(SourceFreshness.MissingFromPipeline(moved.Select(d => (string)d["path"])).Select(o => o.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var d in moved) d["repaired"] = !still.Contains((string)d["path"]);
            return results;
        }

        /// <summary>A repair whose move failed; <paramref name="leftAt"/> = the temporary name the script is stuck at.</summary>
        internal static Dictionary<string, object> RepairFailure(string path, string leftAt, string error)
        {
            var d = new Dictionary<string, object> { { "path", path }, { "moved", false }, { "repaired", false } };
            if (string.IsNullOrEmpty(leftAt)) d["error"] = error ?? "";
            else
            {
                d["leftAt"] = leftAt;
                d["error"] = $"{error} — the script is now at {leftAt}: {MoveBackHint(path, leftAt)}";
            }
            return d;
        }

        internal static string MoveBackHint(string path, string leftAt) =>
            $"move it back with manage_asset {{action:'move', path:'{leftAt}', destination:'{path}'}} (keeps the GUID).";

        /// <summary>For a repair that left the script at its temporary name: what happened and the move back; otherwise null.</summary>
        internal static string LeftAtWarning(Dictionary<string, object> repair) =>
            repair != null && repair.TryGetValue("leftAt", out var l) && l is string leftAt && leftAt.Length > 0
                ? $"Moving {repair["path"]} back from its temporary name FAILED, so the script is now at {leftAt}: {MoveBackHint((string)repair["path"], leftAt)}"
                : null;

        /// <summary>One failed repair for the ledger note: path, leftAt and error, each escaped, joined by '|'.</summary>
        private static string EncodeRepairError(Dictionary<string, object> d) =>
            string.Join("|", new[] { d["path"] as string, d.TryGetValue("leftAt", out var l) ? l as string : "", d.TryGetValue("error", out var e) ? e as string : "" }
                .Select(s => Uri.EscapeDataString(s ?? "")));

        private static Dictionary<string, object> DecodeRepairError(string encoded)
        {
            var parts = encoded.Split('|').Select(Uri.UnescapeDataString).ToArray();
            if (parts.Length != 3 || parts[0].Length == 0) return null;
            var d = new Dictionary<string, object> { { "path", parts[0] }, { "moved", false }, { "repaired", false }, { "error", parts[2] } };
            if (parts[1].Length > 0) d["leftAt"] = parts[1];
            return d;
        }

        /// <summary>Repairs the imported scripts Unity's compile list still leaves out (at most <see cref="MaxRepairs"/>).</summary>
        internal static List<Dictionary<string, object>> RepairMissingFromPipeline(IEnumerable<string> imported) =>
            RepairOmitted(SourceFreshness.MissingFromPipeline(imported).Take(MaxRepairs).Select(o => o.Path).ToList());

        private static Dictionary<string, object> BuildResult(SourceFreshness.Report before, int staleBeforeCount, List<string> reimported, int reimportedCount, int overflow,
            List<Dictionary<string, object>> repairs, bool repairOn, bool compileRequested, CompilationOutcome outcome, SourceFreshness.Report after, bool resumed)
        {
            var r = new Dictionary<string, object> { { "refreshed", true }, { "compileRequested", compileRequested } };
            foreach (var kv in outcome.ToDict()) r[kv.Key] = kv.Value;
            r["fresh"] = after.Fresh;
            r["reloadPending"] = after.ReloadPending;

            var f = new Dictionary<string, object>();
            if (before != null) f["staleBefore"] = PendingList(before);
            f["staleBeforeCount"] = staleBeforeCount;
            f["reimported"] = reimported.Take(MaxListed).Cast<object>().ToList();
            f["reimportedCount"] = reimportedCount;
            if (overflow > 0) f["notReimported"] = overflow;
            f["stillStale"] = PendingList(after);
            f["stillStaleCount"] = after.PendingCount;
            if (after.Omitted.Count > 0) f["omittedFromCompilation"] = SourceFreshness.OmissionList(after.Omitted, MaxListed);
            foreach (var d in repairs)
                if (after.Omitted.Any(o => string.Equals(o.Path, d["path"] as string, StringComparison.OrdinalIgnoreCase))) d["repaired"] = false;
            if (repairs.Count > 0) f["repaired"] = repairs.Cast<object>().ToList();
            if (after.ExcludedByAsmdef > 0) f["excludedByAsmdef"] = after.ExcludedByAsmdef;
            if (after.ReloadPending) f["reloadPendingAssemblies"] = after.ReloadPendingAssemblies.Cast<object>().ToList();
            if (after.Truncated) f["truncated"] = true;
            r["freshness"] = f;
            if (resumed) r["resumedAfterDomainReload"] = true;
            r["note"] = Note(outcome, compileRequested, after, overflow, repairs, repairOn);
            return r;
        }

        private static string Note(CompilationOutcome outcome, bool compileRequested, SourceFreshness.Report after, int overflow,
            List<Dictionary<string, object>> repairs, bool repairOn)
        {
            var parts = new List<string>();
            // The temporary name compiles fine, so nothing below would notice the user's file is renamed.
            parts.AddRange(repairs.Select(LeftAtWarning).Where(w => w != null));
            if (outcome.Compiled && !outcome.Success)
                parts.Add("Compilation FAILED — Unity keeps the last successfully compiled assemblies loaded; fix the errors above.");
            if (after.PendingCount > 0)
            {
                parts.Add($"{after.PendingCount} script file(s) are still not in the loaded assemblies (freshness.stillStale), so run_command, menu items and tests run the OLD code for them.");
                if (!outcome.Compiled && outcome.Success) parts.Add("No compile ran: check read_console for import errors, or retry with force:true.");
                if (overflow > 0) parts.Add($"This call imported {MaxImports} of the {MaxImports + overflow} files that needed an import ({overflow} not: freshness.notReimported); call refresh_assets again for the rest.");
            }
            if (after.ReloadPending)
                parts.Add("The rebuilt assemblies are not loaded yet: the domain reload is pending (play mode or a locked reload defers it).");
            var fixedCount = repairs.Count(d => d["repaired"] is bool ok && ok);
            if (fixedCount > 0)
                parts.Add($"{fixedCount} script(s) Unity had imported but left out of its compile list (no import or compile adds them back) were re-registered by moving each to a temporary name and back, GUID and content unchanged (freshness.repaired).");
            if (after.Omitted.Count > 0)
            {
                var attempted = new HashSet<string>(repairs.Select(d => d["path"] as string), StringComparer.OrdinalIgnoreCase);
                var unattempted = after.Omitted.Count(o => !attempted.Contains(o.Path));
                parts.Add($"Unity has {after.Omitted.Count} script(s) imported but leaves them out of their assembly's compile (freshness.omittedFromCompilation), so their types are missing (often the cause of 'does not contain a definition' errors). " +
                          (!repairOn ? "repairOmitted:false left them as they are: call refresh_assets without it to re-register them (moved to a temporary name and back, GUID kept)."
                           : unattempted > 0 ? $"{unattempted} of them were not moved in this call (at most {MaxRepairs} per call): call refresh_assets again."
                           : "Moving them to a temporary name and back did not help (freshness.repaired has any move error): rename each with manage_asset {action:'move'} (keeps the GUID) and check read_console for import errors."));
            }
            if (parts.Count == 0)
                parts.Add(outcome.Compiled
                    ? (outcome.Assemblies.Count > 0
                        ? "Compiled; every script source is in the loaded assemblies."
                        : "A compile ran and found no assembly to rebuild; every script source is in the loaded assemblies.")
                    : compileRequested
                        ? "No new compile was needed; every script source is in the loaded assemblies."
                        : "Nothing to compile: every script source is already in the loaded assemblies. (Tools that keep old file timestamps — robocopy, unzip, cp -p — can hide an edit from this check; pass its path in paths:[...] to force-import it.)");
            return string.Join(" ", parts);
        }

        private static List<object> PendingList(SourceFreshness.Report report) =>
            report.Stale.Take(MaxListed).Select(x => (object)SourceFreshness.FindingDict(x))
                .Concat(report.NotImported.Take(MaxListed).Select(p => (object)new Dictionary<string, object> { { "path", p }, { "reason", "notImported" } }))
                .Concat(report.NotCompiled.Take(MaxListed).Select(p => (object)new Dictionary<string, object> { { "path", p }, { "reason", "notCompiledYet" } }))
                .Take(MaxListed).ToList();

        private static bool TryGetPaths(Dictionary<string, object> args, out List<string> paths, out Dictionary<string, object> error)
        {
            paths = new List<string>();
            error = null;
            if (!args.TryGetValue("paths", out var raw) || raw == null) return true;
            var items = raw is List<object> list ? list.Select(x => x?.ToString()) : new[] { raw.ToString() };
            var bad = new List<string>();
            foreach (var item in items)
            {
                var p = item?.Trim().Replace('\\', '/');
                if (string.IsNullOrEmpty(p)) continue;
                var ok = (p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)) && !p.Split('/').Contains("..");
                string physical = null;
                if (ok) { try { physical = Path.GetFullPath(FileUtil.GetPhysicalPath(p)); } catch { ok = false; } }
                if (ok && !File.Exists(physical) && !Directory.Exists(physical)) ok = false;
                if (ok) paths.Add(p); else bad.Add(item);
            }
            if (bad.Count == 0) return true;
            error = ToolError.InvalidArgs($"paths must be existing project files under Assets/ or Packages/ (not found or invalid: {string.Join(", ", bad)}).",
                suggestion: "Pass project-relative paths such as 'Assets/Scripts/Player.cs'.");
            return false;
        }

        internal static string EncodeList(IEnumerable<string> items) =>
            string.Join(",", items.Take(MaxListed).Select(Uri.EscapeDataString));

        internal static List<string> DecodeList(string encoded) =>
            string.IsNullOrEmpty(encoded) ? new List<string>() : encoded.Split(',').Where(s => s.Length > 0).Select(Uri.UnescapeDataString).ToList();
    }
}

#endif
