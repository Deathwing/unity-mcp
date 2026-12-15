// MemoryAnalysisTools — analyze_memory: reads Memory Profiler snapshots
// (.snap, taken with manage_profiler memory_snapshot) and answers what the
// package's window shows — Summary, Unity Objects / managed types, two-
// snapshot comparison, references — plus live_memory, a package-free view of
// the currently loaded objects. Read-only; snapshot reading lives in
// MemoryProfilerBridge.cs, the analysis math in MemorySnapshotModel.cs.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using UnityEngine;

namespace UnityMCP
{
    internal static class MemoryAnalysisTools
    {
        internal static readonly string[] Actions = { "summary", "top_objects", "by_type", "compare", "references", "retaining_paths", "live_memory" };
        internal static readonly string[] SnapshotActions = { "summary", "top_objects", "by_type", "compare", "references", "retaining_paths" };

        [MCPTool("analyze_memory", Description = "Inspect memory. Read .snap files with Memory Profiler or use live_memory without a package. Find growing objects with compare, then trace retaining_paths.", Details = "Snapshot actions read .snap files (take them with manage_profiler memory_snapshot; they need com.unity.memoryprofiler, otherwise NOT_SUPPORTED with an install hint): summary (the Memory Profiler Summary view — allocated memory by category: native, managed, executables & mapped, graphics, untracked; resident memory; managed heap utilisation; Unity objects by category; top types; snapshot issues), top_objects (largest Unity objects with native + managed-shell + graphics bytes, or largest managed objects; type/name filters; snapshots from this editor session also return live object handles), by_type (count + bytes per Unity object type and per managed C# type), compare {a, b} (b − a per category, per-type count/size deltas, and for same-session snapshots the new / removed / resized objects — the leak hunt: snapshot, do the suspect thing, snapshot, compare), retaining_paths {object} follows the shortest observed paths to static fields, GC handles and recorded native roots (up to 8 paths, 10 hops, 256 reads, 64 owners per read and 2048 edges). Inspect missing and truncated before drawing conclusions. references {object} (who references a native or managed object — owning object, field / array index, and any root reached such as a static field or GC handle; object = a 'native:N' / 'managed:N' ref from results, a snapshot instance id, or a live object handle; the snapshot stays open 2 min so following a chain is fast). Default snapshot: the newest in MemoryCaptures (compare: the two newest; 'latest' / 'previous' work too). The first read of a file loads it (seconds; progress + unity_cancel); later reads are cached. live_memory needs no package: loaded objects right now (Profiler.GetRuntimeMemorySizeLong) grouped by type and split into project assets / package assets / scene / runtime-created / editor internals / built-in resources.", ReadOnly = true, Tags = new[] { "observability/performance" })]
        [MCPParam("action", Required = true, EnumValues = new[] { "summary", "top_objects", "by_type", "compare", "references", "retaining_paths", "live_memory" }, Description = "Analysis to run")]
        [MCPParam("snapshot", Description = "summary/top_objects/by_type/references: .snap path (project-relative, or a file name inside MemoryCaptures), 'latest' (default) or 'previous'.")]
        [MCPParam("a", Description = "compare: the baseline (older) snapshot (default 'previous' = second newest).")]
        [MCPParam("b", Description = "compare: the later snapshot (default 'latest'). Deltas are b − a.")]
        [MCPParam("kind", EnumValues = new[] { "native", "managed", "all" }, Description = "top_objects (default native = Unity objects) / by_type (default all): Unity objects (native object + managed shell + graphics), managed GC-heap objects, or both.")]
        [MCPParam("type", Description = "top_objects/by_type/compare/live_memory: only types containing this text (case-insensitive; native type, script class or C# type, e.g. 'Texture2D', 'String', 'MyGame.Enemy').")]
        [MCPParam("name", Description = "top_objects: only objects whose name contains this text.")]
        [MCPParam("object", Description = "references/retaining_paths: 'native:N' / 'managed:N' (the ref field of top_objects/compare rows), a snapshot instance id, or a live object handle (instanceId, /hierarchy/path, asset path) for snapshots of this session.")]
        [MCPParam("category", EnumValues = new[] { "assets", "packages", "scene", "runtime", "editor", "builtin" }, Description = "live_memory: only objects of this origin.")]
        [MCPParam("limit", Type = "number", Description = "Rows per list (default 20; references 50, retaining_paths up to 8, max 500).")]
        [MCPParam("resolve", Type = "boolean", Description = "Attach live object handles to objects of snapshots taken in this editor session when still alive (default true).")]
        [MCPParam("timeoutSeconds", Type = "number", Description = "Give up loading a snapshot after this many seconds (default 300).")]
        internal static object AnalyzeMemory(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            var problems = ValidateArgs(action, args);
            if (problems.Count > 0) return ToolError.InvalidArgs(string.Join(" ", problems));
            var limit = Math.Max(1, Math.Min(MemorySnapshotAnalysis.MaxLimit, ProfilerArgs.OptInt(args, "limit") ?? (action == "references" ? 50 : MemorySnapshotAnalysis.DefaultLimit)));

            if (action == "live_memory")
            {
                var category = ToolRegistry.GetString(args, "category").Trim();
                return LiveMemory.Collect(ToolRegistry.GetString(args, "type").Trim(), category.Length > 0 ? category : null, limit);
            }

            var unavailable = PackageUnavailable();
            if (unavailable != null) return unavailable;
            var timeout = Math.Max(5, Math.Min(3600, ProfilerArgs.OptInt(args, "timeoutSeconds") ?? 300));
            return RunAsync(action, args, limit, timeout);
        }

        /// <summary>Pure per-action argument checks (unit-tested).</summary>
        internal static List<string> ValidateArgs(string action, Dictionary<string, object> args)
        {
            var problems = new List<string>();
            if (!Actions.Contains(action))
            {
                var s = StringSuggest.Closest(action, Actions);
                problems.Add($"Unknown action '{action}'{(s != null ? $" (did you mean '{s}'?)" : "")}; valid: {string.Join(", ", Actions)}.");
                return problems;
            }
            var limit = ProfilerArgs.OptInt(args, "limit");
            if (limit.HasValue && (limit.Value < 1 || limit.Value > MemorySnapshotAnalysis.MaxLimit))
                problems.Add($"'limit' must be between 1 and {MemorySnapshotAnalysis.MaxLimit} (got {limit.Value}).");
            var kind = ToolRegistry.GetString(args, "kind").Trim();
            if (kind.Length > 0 && kind != "native" && kind != "managed" && kind != "all")
                problems.Add($"'kind' must be native, managed or all (got '{kind}').");
            var category = ToolRegistry.GetString(args, "category").Trim();
            if (category.Length > 0 && !LiveMemory.Categories.Contains(category))
                problems.Add($"'category' must be one of {string.Join(", ", LiveMemory.Categories)} (got '{category}').");
            if ((action == "references" || action == "retaining_paths") && string.IsNullOrWhiteSpace(ToolRegistry.GetString(args, "object")))
                problems.Add($"'object' is required for {action}: a 'native:N' / 'managed:N' ref from top_objects, a snapshot instance id, or a live object handle.");
            if (action == "compare")
            {
                var a = ToolRegistry.GetString(args, "a", "previous").Trim();
                var b = ToolRegistry.GetString(args, "b", "latest").Trim();
                if (a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                    problems.Add("'a' and 'b' name the same snapshot.");
            }
            var t = ProfilerArgs.OptInt(args, "timeoutSeconds");
            if (t.HasValue && t.Value < 1) problems.Add("'timeoutSeconds' must be >= 1.");
            return problems;
        }

        internal static string InstallHint =>
            "Install it with manage_packages add {packageId:'com.unity.memoryprofiler'} (it ships with Unity 6 — no download), let the editor recompile, then retry. analyze_memory live_memory works without it.";

        private static Dictionary<string, object> PackageUnavailable()
        {
            var st = MemoryProfilerBridge.Status;
            if (!st.AssemblyLoaded)
            {
                var installed = ProfilerTools.MemoryProfilerPackageInstalled();
                return ToolError.NotSupported(
                    installed
                        ? "com.unity.memoryprofiler is installed but its editor assembly is not loaded (still compiling, or it failed to compile)."
                        : "Reading memory snapshots needs the Memory Profiler package (com.unity.memoryprofiler), which is not installed.",
                    installed ? "Wait for compilation to finish (manage_editor get_state), check the Console for package compile errors, then retry." : InstallHint);
            }
            if (!st.Core)
                return ToolError.Make(ToolErrorCodes.NotSupported,
                    $"This com.unity.memoryprofiler version ({st.Version ?? "unknown"}) has internals analyze_memory cannot bind: missing {string.Join(", ", st.Missing)}.",
                    "Open the snapshot in Window > Analysis > Memory Profiler, or use analyze_memory live_memory. Verified package version: 1.1.12.", false,
                    new Dictionary<string, object> { { "binding", st.ToDict() } });
            return null;
        }

        // ─── snapshot paths ────────────────────────────────────────

        internal static List<FileInfo> SnapshotFiles()
        {
            var dir = Path.Combine(ProfilerTools.ProjectRoot, ProfilerTools.SnapshotFolder);
            return Directory.Exists(dir)
                ? new DirectoryInfo(dir).GetFiles("*.snap", SearchOption.TopDirectoryOnly).OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal).ToList()
                : new List<FileInfo>();
        }

        /// <summary>Resolves a snapshot argument ('latest', 'previous', a project path or a bare MemoryCaptures file name) to an existing file.</summary>
        internal static Dictionary<string, object> ResolveSnapshot(string arg, string fallback, out string fullPath, out string displayPath)
        {
            fullPath = displayPath = null;
            var s = string.IsNullOrWhiteSpace(arg) ? fallback : arg.Trim();
            if (string.Equals(s, "latest", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "previous", StringComparison.OrdinalIgnoreCase))
            {
                var files = SnapshotFiles();
                var want = string.Equals(s, "latest", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                if (files.Count <= want)
                    return ToolError.Make(ToolErrorCodes.ObjectNotFound,
                        files.Count == 0 ? $"No .snap files in {ProfilerTools.SnapshotFolder}/." : $"'{s}' needs at least two snapshots in {ProfilerTools.SnapshotFolder}/ (found {files.Count}).",
                        "Take one with manage_profiler {action:'memory_snapshot'} (compare needs two), or pass an explicit path.", false);
                fullPath = files[want].FullName;
                displayPath = ProfilerTools.ToProjectRelative(fullPath);
                return null;
            }
            var err = ProfilerTools.ResolveCapturePath(s, ".snap", new[] { ".snap" }, out fullPath);
            if (err != null) return err;
            if (!File.Exists(fullPath) && s.IndexOf('/') < 0 && s.IndexOf('\\') < 0)
            {
                var inFolder = ProfilerTools.ResolveCapturePath(ProfilerTools.SnapshotFolder + "/" + s, ".snap", new[] { ".snap" }, out var alt);
                if (inFolder == null && File.Exists(alt)) fullPath = alt;
            }
            displayPath = ProfilerTools.ToProjectRelative(fullPath);
            if (!File.Exists(fullPath))
            {
                var names = SnapshotFiles().Select(f => ProfilerTools.ToProjectRelative(f.FullName)).ToList();
                var guess = StringSuggest.Closest(displayPath, names);
                return ToolError.NotFound($"Snapshot '{displayPath}'", null,
                    (guess != null ? $"Did you mean '{guess}'? " : "") + "manage_profiler list_snapshots lists the snapshots; memory_snapshot takes one.");
            }
            return null;
        }

        // ─── async dispatch ────────────────────────────────────────

        private static async Task<object> RunAsync(string action, Dictionary<string, object> args, int limit, int timeout)
        {
            try
            {
                switch (action)
                {
                    case "compare": return await CompareAsync(args, limit, timeout);
                    case "retaining_paths":
                    case "references": return await ReferencesAsync(args, limit, timeout);
                    default: return await SingleAsync(action, args, limit, timeout);
                }
            }
            catch (MemorySnapshotException e)
            {
                return ToolError.Make(e.Code, e.Message, e.Suggestion, false, new Dictionary<string, object> { { "binding", MemoryProfilerBridge.Status.ToDict() } });
            }
            catch (OperationCanceledException)
            {
                return new Dictionary<string, object> { { "canceled", true }, { "note", "Loading the snapshot was canceled; nothing is cached." } };
            }
            catch (TimeoutException)
            {
                return ToolError.Make(ToolErrorCodes.Timeout, $"Loading the snapshot did not finish within {timeout}s.", "Retry with a higher timeoutSeconds (editor snapshots of big projects take a while).", true);
            }
        }

        private static async Task<(MemSnapModel model, bool cached)> Load(string fullPath, string displayPath, int timeout)
        {
            var cached = MemoryProfilerBridge.Cached(fullPath) != null;
            var (model, _) = await MemoryProfilerBridge.LoadAsync(fullPath, displayPath, timeout, false);
            return (model, cached);
        }

        private static void Stamp(Dictionary<string, object> d, MemSnapModel m, bool cached)
        {
            d["cached"] = cached;
            if (!cached) d["loadMs"] = m.LoadMs;
        }

        private static async Task<object> SingleAsync(string action, Dictionary<string, object> args, int limit, int timeout)
        {
            var err = ResolveSnapshot(ToolRegistry.GetString(args, "snapshot"), "latest", out var full, out var display);
            if (err != null) return err;
            var (m, cached) = await Load(full, display, timeout);
            Dictionary<string, object> d;
            switch (action)
            {
                case "summary":
                    d = MemorySnapshotAnalysis.Summary(m);
                    d["next"] = "analyze_memory top_objects / by_type drill into objects and types; take a second snapshot after the suspect action and run compare.";
                    break;
                case "top_objects":
                    {
                        var kind = ToolRegistry.GetString(args, "kind", "native").Trim();
                        if (kind.Length == 0) kind = "native";
                        var resolver = Resolver(m, args, out var live);
                        d = MemorySnapshotAnalysis.TopObjects(m, kind, ToolRegistry.GetString(args, "type").Trim(), ToolRegistry.GetString(args, "name").Trim(), limit, resolver);
                        d["liveHandles"] = live;
                        break;
                    }
                default:
                    {
                        var kind = ToolRegistry.GetString(args, "kind", "all").Trim();
                        d = MemorySnapshotAnalysis.ByType(m, kind.Length == 0 ? "all" : kind, ToolRegistry.GetString(args, "type").Trim(), limit);
                        break;
                    }
            }
            Stamp(d, m, cached);
            return d;
        }

        private static async Task<object> CompareAsync(Dictionary<string, object> args, int limit, int timeout)
        {
            var errA = ResolveSnapshot(ToolRegistry.GetString(args, "a"), "previous", out var fullA, out var dispA);
            if (errA != null) return errA;
            var errB = ResolveSnapshot(ToolRegistry.GetString(args, "b"), "latest", out var fullB, out var dispB);
            if (errB != null) return errB;
            if (string.Equals(Path.GetFullPath(fullA), Path.GetFullPath(fullB), StringComparison.OrdinalIgnoreCase))
                return ToolError.InvalidArgs($"'a' and 'b' are the same file ({dispA}).", null, "Take a second snapshot (manage_profiler memory_snapshot) and compare the two.");
            var (a, cachedA) = await Load(fullA, dispA, timeout);
            var (b, cachedB) = await Load(fullB, dispB, timeout);
            var resolver = Resolver(b, args, out var live);
            var d = MemorySnapshotAnalysis.Compare(a, b, ToolRegistry.GetString(args, "type").Trim(), limit, resolver);
            d["liveHandles"] = live;
            d["cached"] = cachedA && cachedB;
            return d;
        }

        /// <summary>Live handles only for snapshots of this editor session (instance ids are per session).</summary>
        private static MemorySnapshotAnalysis.LiveResolver Resolver(MemSnapModel m, Dictionary<string, object> args, out string live)
        {
            if (!ToolRegistry.GetBool(args, "resolve", true)) { live = "off (resolve:false)"; return null; }
            var current = MemoryProfilerBridge.CurrentSessionGuid();
            if (current == null) { live = "unavailable in this Unity version"; return null; }
            if (m.SessionGuid == 0 || m.SessionGuid != current.Value)
            {
                live = "none: the snapshot is from another editor/player session";
                return null;
            }
            live = "objects still alive carry an 'object' handle";
            return o =>
            {
                var obj = MemoryProfilerBridge.FindLive(o);
                return obj != null ? LiveMemory.Handle(obj) : null;
            };
        }

        // ─── references ────────────────────────────────────────────

        private static async Task<object> ReferencesAsync(Dictionary<string, object> args, int limit, int timeout)
        {
            if (!MemoryProfilerBridge.Status.References)
                return ToolError.Make(ToolErrorCodes.NotSupported, "This com.unity.memoryprofiler version exposes no usable reference API.",
                    "Inspect references in Window > Analysis > Memory Profiler (select the object, References panel).", false,
                    new Dictionary<string, object> { { "binding", MemoryProfilerBridge.Status.ToDict() } });
            var err = ResolveSnapshot(ToolRegistry.GetString(args, "snapshot"), "latest", out var full, out var display);
            if (err != null) return err;
            var raw = args.TryGetValue("object", out var o) ? o : null;

            // The bridge owns the open snapshot (kept open for chained calls): use it synchronously, never across an await.
            var (m, cs) = await MemoryProfilerBridge.LoadForReferencesAsync(full, display, timeout);
            var targetError = ResolveTarget(m, raw, out var kind, out var index);
            if (targetError != null) return targetError;

            var byIndex = new Dictionary<long, MemSnapObject>();
            foreach (var x in m.Objects) byIndex[x.Index] = x;
            var resolver = Resolver(m, args, out var live);
            if (ToolRegistry.GetString(args, "action") == "retaining_paths")
            {
                var key = kind + ":" + index;
                var paths = MemorySnapshotAnalysis.Retainers(key,
                    (string k, long i, int max, out int count) => MemoryProfilerBridge.References(cs, k, i, max, out count),
                    i => byIndex.TryGetValue(i, out var native) ? native.NativeRoot : null, Math.Min(limit, 8));
                paths["snapshot"] = display;
                paths["target"] = key;
                if (m.Warnings.Count > 0) paths["warnings"] = m.Warnings.Cast<object>().ToList();
                return paths;
            }
            var rows = MemoryProfilerBridge.References(cs, kind, index, limit, out var total);
            foreach (var row in rows)
            {
                if (row.TryGetValue("ref", out var r) && MemorySnapshotAnalysis.TryParseRef(r as string, out var rk, out var ri) && rk == "native" && byIndex.TryGetValue(ri, out var no))
                {
                    row["bytes"] = no.Total;
                    var handle = resolver?.Invoke(no);
                    if (handle != null) row["object"] = handle;
                }
            }

            var d = new Dictionary<string, object> { { "snapshot", display } };
            if (kind == "native" && byIndex.TryGetValue(index, out var target))
                d["target"] = MemorySnapshotAnalysis.ObjectDict(target, resolver);
            else if (kind == "managed")
            {
                var mo = m.TopManaged.FirstOrDefault(x => x.Index == index);
                d["target"] = mo != null ? MemorySnapshotAnalysis.ManagedDict(mo) : new Dictionary<string, object> { { "ref", "managed:" + index } };
            }
            else d["target"] = new Dictionary<string, object> { { "ref", kind + ":" + index } };
            d["referencedBy"] = rows.Cast<object>().ToList();
            d["total"] = total;
            if (total > rows.Count) d["truncated"] = true;
            d["liveHandles"] = live;
            if (total == 0)
                d["note"] = kind == "native"
                    ? "Nothing in the snapshot references it: it is kept alive by a native root (a loaded scene, an asset load, DontDestroyOnLoad, a Unity subsystem) or is unreferenced and would be freed by Resources.UnloadUnusedAssets."
                    : "Nothing references it: it is a GC root (static field, GC handle, stack) or garbage awaiting collection.";
            else
            {
                var roots = rows.Where(x => x.ContainsKey("root")).Select(DescribeRoot).Distinct().ToList();
                if (roots.Count > 0) d["roots"] = roots.Cast<object>().ToList();
                d["next"] = roots.Count > 0
                    ? "Inspect the recorded roots and compare growth across repeated operations."
                    : "Use retaining_paths on the same snapshot and object for a bounded walk to roots.";
            }
            return d;
        }

        /// <summary>"static field Leaker.s_Textures" / "GC handle …" for a root referrer row. Pure.</summary>
        internal static string DescribeRoot(Dictionary<string, object> row)
        {
            var root = row.TryGetValue("root", out var r) ? r as string : null;
            var type = (row.TryGetValue("type", out var t) ? t as string : null) ?? "";
            if (type.StartsWith("Type ", StringComparison.Ordinal)) type = type.Substring(5);
            var field = row.TryGetValue("field", out var f) ? f as string : null;
            if (root == "static field") return $"static field {type}{(string.IsNullOrEmpty(field) ? "" : "." + field)}";
            return $"{root} ({type})";
        }

        /// <summary>'native:N' / 'managed:N', a snapshot instance id, or a live handle → snapshot object.</summary>
        private static Dictionary<string, object> ResolveTarget(MemSnapModel m, object raw, out string kind, out long index)
        {
            kind = null;
            index = -1;
            var s = raw is double dbl ? ((long)dbl).ToString() : raw?.ToString()?.Trim() ?? "";
            if (MemorySnapshotAnalysis.TryParseRef(s, out kind, out index))
            {
                if (kind == "native" && m.ObjectsAvailable && m.Objects.Count > 0 && index >= m.Objects.Max(x => x.Index) + 1)
                    return ToolError.NotFound($"native:{index} in {m.Path}", null, "Use a ref from top_objects / compare of this snapshot.");
                if (kind == "managed" && m.ManagedCrawled && index >= m.ManagedCount)
                    return ToolError.NotFound($"managed:{index} in {m.Path} (it has {m.ManagedCount} managed objects)", null, "Use a ref from top_objects {kind:'managed'} of this snapshot.");
                return null;
            }

            var ids = new List<long>();
            if (long.TryParse(s, out var direct)) ids.Add(direct);
            else
            {
                var handleArgs = new Dictionary<string, object> { { "target", raw } };
                if (!ObjectRefResolver.TryResolve(handleArgs, out var obj, out var error)) return error;
                var current = MemoryProfilerBridge.CurrentSessionGuid();
                if (current == null || m.SessionGuid != current.Value)
                    return ToolError.InvalidArgs($"'{s}' is a live object, but {m.Path} is from another session, where instance ids differ.", null,
                        "Pass a 'native:N' ref from top_objects of that snapshot, or take a new snapshot in this session.");
                if (ulong.TryParse(ToolRegistry.GetObjectId(obj), out var u)) ids.Add(MemoryProfilerBridge.NormalizeRawId(u));
            }
            // Live ids may be the unsigned form of a negative (runtime-created) InstanceID.
            foreach (var id in ids.ToList())
                if (id >= 0 && id <= uint.MaxValue) ids.Add(unchecked((int)(uint)id));
            var hit = m.Objects.FirstOrDefault(x => x.InstanceId != 0 && ids.Contains(x.InstanceId));
            if (hit == null)
                return ToolError.NotFound($"An object with instance id {s} in {m.Path}", null,
                    "The object may have been created after the snapshot (take a new one), or pass a 'native:N' ref from top_objects.");
            kind = "native";
            index = hit.Index;
            return null;
        }
    }
}

#endif
