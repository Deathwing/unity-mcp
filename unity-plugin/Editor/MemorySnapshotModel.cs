// MemorySnapshotModel — the plain, package-independent picture of a Memory
// Profiler snapshot (.snap) that analyze_memory works on, plus the pure
// ranking / aggregation / diff math over it.
//
// MemoryProfilerBridge fills a MemSnapModel from com.unity.memoryprofiler's
// internal CachedSnapshot (via reflection) and disposes the snapshot right
// away; everything here is ordinary managed data, so the analysis is unit-
// tested on synthetic models without the package.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

namespace UnityMCP
{
    /// <summary>One Unity object (native object + its managed shell + graphics), as the Memory Profiler's Unity Objects view shows it.</summary>
    internal sealed class MemSnapObject
    {
        /// <summary>Index into the snapshot's native-object table (stable for this .snap file).</summary>
        public long Index = -1;
        /// <summary>Instance id recorded in the snapshot (0 = unknown). Only meaningful against the live editor for same-session snapshots.</summary>
        public long InstanceId;
        public string Name;
        public string NativeType;
        /// <summary>Managed type for MonoBehaviour / ScriptableObject-derived objects (null otherwise).</summary>
        public string ManagedType;
        public long Native;
        public long Managed;
        public long Gpu;
        /// <summary>Persistent (asset) vs scene/runtime object, when the snapshot records object flags.</summary>
        public bool? Persistent;
        public string NativeRoot;

        public long Total => Native + Managed + Gpu;
        public string DisplayType => string.IsNullOrEmpty(ManagedType) ? NativeType : ManagedType;
        /// <summary>Grouping key: native type, refined by the managed type for scripts.</summary>
        public string TypeKey => string.IsNullOrEmpty(ManagedType) ? NativeType ?? "" : (NativeType ?? "") + ":" + ManagedType;
    }

    /// <summary>One managed (GC heap) object.</summary>
    internal sealed class MemSnapManagedObject
    {
        /// <summary>Index into the snapshot's crawled managed-object table.</summary>
        public long Index = -1;
        public string Type;
        public long Size;
        public ulong Address;
        /// <summary>Native object this is the managed shell of (-1 = pure managed object).</summary>
        public long NativeIndex = -1;
        public string NativeName;
    }

    internal sealed class MemSnapTypeAgg
    {
        public string Type;
        public long Count;
        public long Bytes;
    }

    internal sealed class MemSnapRow
    {
        public string Name;
        public long Committed;
        public long Resident;
        public long Count = -1;
        public bool ResidentUnavailable;
    }

    /// <summary>One table of the Memory Profiler Summary view (allocated memory, resident memory, managed heap, Unity objects).</summary>
    internal sealed class MemSnapSection
    {
        public string Key;
        public string Title;
        public long Total;
        public List<MemSnapRow> Rows = new List<MemSnapRow>();
    }

    internal sealed class MemSnapModel
    {
        public string Path;
        public DateTime FileTimeUtc;
        public long FileBytes;
        public long LoadMs;
        public string PackageVersion;

        public Dictionary<string, object> Meta = new Dictionary<string, object>();
        public uint SessionGuid;
        public bool IsEditorCapture;

        public List<MemSnapSection> Sections = new List<MemSnapSection>();
        public List<object> Issues = new List<object>();

        public List<MemSnapObject> Objects = new List<MemSnapObject>();
        /// <summary>Object sizes come from the raw native-object table (no managed shell / graphics split).</summary>
        public bool ObjectSizesNativeOnly;
        public bool ObjectsAvailable = true;

        public bool ManagedCrawled;
        public long ManagedCount;
        public long ManagedBytes;
        public List<MemSnapTypeAgg> ManagedTypes = new List<MemSnapTypeAgg>();
        /// <summary>The largest managed objects overall plus the largest few of every type (not every object).</summary>
        public List<MemSnapManagedObject> TopManaged = new List<MemSnapManagedObject>();

        public List<string> Warnings = new List<string>();

        public MemSnapSection Section(string key) => Sections.FirstOrDefault(s => s.Key == key);
    }

    /// <summary>Pure analysis over <see cref="MemSnapModel"/> (unit-tested).</summary>
    internal static class MemorySnapshotAnalysis
    {
        public const int DefaultLimit = 20;
        public const int MaxLimit = 500;
        /// <summary>Managed objects kept per snapshot: this many overall …</summary>
        public const int KeepTopManaged = 2000;
        /// <summary>… plus this many of every managed type.</summary>
        public const int KeepTopManagedPerType = 50;
        /// <summary>compare: objects whose size changed by less than this are not listed as resized (bookkeeping noise).</summary>
        public const long MinResizeBytes = 4096;
        /// <summary>Managed types of analyze_memory's own snapshot cache (the observer effect).</summary>
        public const string OwnTypePrefix = "UnityMCP.MemSnap";

        /// <summary>Resolves a snapshot object to a live-object description (null when it cannot / must not be resolved).</summary>
        public delegate Dictionary<string, object> LiveResolver(MemSnapObject obj);

        public static double MB(long bytes) => ProfilerStats.Round(ProfilerStats.BytesToMB(bytes), 2);

        public static bool Matches(string value, string filter) =>
            string.IsNullOrEmpty(filter) || (value != null && value.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);

        public static bool TypeMatches(MemSnapObject o, string filter) =>
            string.IsNullOrEmpty(filter) || Matches(o.NativeType, filter) || Matches(o.ManagedType, filter);

        /// <summary>Which managed objects to keep: indices (into the given arrays) of the largest <paramref name="keepTop"/> plus the largest <paramref name="perType"/> of each type, largest first.</summary>
        public static List<int> SelectManagedToKeep(IList<long> sizes, IList<int> types, int keepTop, int perType)
        {
            var order = Enumerable.Range(0, sizes.Count).ToArray();
            var keys = new long[sizes.Count];
            for (var i = 0; i < keys.Length; i++) keys[i] = -sizes[i];
            Array.Sort(keys, order);
            var perTypeCount = new Dictionary<int, int>();
            var keep = new List<int>();
            foreach (var i in order)
            {
                perTypeCount.TryGetValue(types[i], out var c);
                if (keep.Count < keepTop || c < perType)
                {
                    keep.Add(i);
                    perTypeCount[types[i]] = c + 1;
                }
            }
            return keep;
        }

        // Keep only the first (shortest) path to each owner. A field on a static
        // type identifies a distinct root. Dead ends and cycles never imply roots.
        internal delegate List<Dictionary<string, object>> Incoming(string kind, long index, int limit, out int total);

        internal static Dictionary<string, object> Retainers(string target, Incoming incoming, Func<long, string> nativeRoot,
            int limit, int depth = 10, int nodes = 256, int edges = 2048, int fanout = 64)
        {
            var queue = new Queue<(string key, List<object> hops)>();
            var visited = new HashSet<string> { target };
            var roots = new HashSet<string>();
            var paths = new List<object>();
            var cuts = new HashSet<string>();
            var gaps = new List<object>();
            int missing = 0, repeated = 0, examined = 0, read = 0, omitted = 0;
            void Gap(string key)
            {
                missing++;
                if (gaps.Count < 6) gaps.Add(key);
            }
            void Found(string key, string reason, List<object> hops)
            {
                if (roots.Add(key + "|" + reason))
                    paths.Add(new Dictionary<string, object> { { "root", reason }, { "ref", key }, { "depth", hops.Count }, { "hops", hops } });
            }
            queue.Enqueue((target, new List<object>()));
            while (queue.Count > 0)
            {
                if (paths.Count >= limit) { cuts.Add("paths"); break; }
                var (key, hops) = queue.Dequeue();
                if (hops.Count > 0 && hops[hops.Count - 1] is Dictionary<string, object> end && end.ContainsKey("root"))
                {
                    Found(key, MemoryAnalysisTools.DescribeRoot(end), hops);
                    continue;
                }
                if (!TryParseRef(key, out var kind, out var index)) { Gap(key); continue; }
                if (kind == "native" && nativeRoot(index) is string root)
                {
                    Found(key, root, hops);
                    continue;
                }
                if (hops.Count >= depth) { cuts.Add("depth"); continue; }
                if (read >= nodes) { cuts.Add("nodes"); break; }
                if (examined >= edges) { cuts.Add("edges"); break; }
                read++;
                var rows = incoming(kind, index, Math.Min(fanout, edges - examined), out var total);
                if (rows.Count < total)
                {
                    omitted += total - rows.Count;
                    cuts.Add(rows.Count == fanout ? "fanout" : "edges");
                }
                if (total == 0) Gap(key);
                foreach (var row in rows)
                {
                    examined++;
                    if (!row.TryGetValue("ref", out var value) || !(value is string owner)) { Gap(key); continue; }
                    var trail = new List<object>(hops) { row };
                    if (row.ContainsKey("root"))
                    {
                        // Defer all endpoints in the same FIFO order, including native roots.
                        queue.Enqueue((owner, trail));
                    }
                    else if (!TryParseRef(owner, out _, out _)) Gap(key);
                    else if (visited.Add(owner)) queue.Enqueue((owner, trail));
                    else repeated++;
                }
            }
            return new Dictionary<string, object> {
                { "paths", paths }, { "nodesRead", read }, { "edgesExamined", examined }, { "revisited", repeated },
                { "missing", missing }, { "unresolved", gaps }, { "omittedEdges", omitted },
                { "truncated", cuts.Count > 0 }, { "limitsReached", cuts.OrderBy(c => c).Cast<object>().ToList() },
                { "note", "Shortest observed paths from target to supported roots. A path alone cannot establish a leak. Compare growth after repeating the action and after cleanup." }
            };
        }

        // ─── summary ───────────────────────────────────────────────

        public static Dictionary<string, object> Summary(MemSnapModel m, int topTypes = 10)
        {
            var d = new Dictionary<string, object> { { "snapshot", Describe(m) } };
            var allocated = m.Section("allocated");
            if (allocated != null)
            {
                d["totalAllocatedBytes"] = allocated.Total;
                d["totalAllocatedMB"] = MB(allocated.Total);
            }
            d["sections"] = m.Sections.Select(s => (object)SectionDict(s)).ToList();
            if (m.ObjectsAvailable && m.Objects.Count > 0)
            {
                d["unityObjects"] = new Dictionary<string, object>
                {
                    { "count", m.Objects.Count },
                    { "bytes", m.Objects.Sum(o => o.Total) },
                    { "mb", MB(m.Objects.Sum(o => o.Total)) },
                    { "topTypes", UnityTypes(m, null).Take(topTypes).Select(t => (object)t.ToDict(false)).ToList() }
                };
            }
            if (m.ManagedCrawled)
            {
                d["managedObjects"] = new Dictionary<string, object>
                {
                    { "count", m.ManagedCount },
                    { "bytes", m.ManagedBytes },
                    { "mb", MB(m.ManagedBytes) },
                    { "topTypes", m.ManagedTypes.OrderByDescending(t => t.Bytes).Take(topTypes).Select(t => (object)TypeAggDict(t)).ToList() }
                };
            }
            if (m.Issues.Count > 0) d["issues"] = m.Issues;
            AddWarnings(d, m);
            return d;
        }

        public static Dictionary<string, object> Describe(MemSnapModel m, bool withDescription = true)
        {
            var d = new Dictionary<string, object> { { "path", m.Path } };
            foreach (var kv in m.Meta)
                if (withDescription || kv.Key != "description") d[kv.Key] = kv.Value;
            d["fileMB"] = MB(m.FileBytes);
            return d;
        }

        private static Dictionary<string, object> SectionDict(MemSnapSection s)
        {
            var rows = new List<object>();
            foreach (var r in s.Rows)
            {
                var row = new Dictionary<string, object>
                {
                    { "name", r.Name },
                    { "bytes", r.Committed },
                    { "mb", MB(r.Committed) }
                };
                if (s.Total > 0) row["pct"] = ProfilerStats.Round(100.0 * r.Committed / s.Total, 1);
                if (r.Resident > 0 && !r.ResidentUnavailable) row["residentMB"] = MB(r.Resident);
                if (r.Count >= 0) row["count"] = r.Count;
                rows.Add(row);
            }
            return new Dictionary<string, object>
            {
                { "key", s.Key },
                { "title", s.Title },
                { "totalBytes", s.Total },
                { "totalMB", MB(s.Total) },
                { "rows", rows }
            };
        }

        private static void AddWarnings(Dictionary<string, object> d, MemSnapModel m)
        {
            if (m.Warnings.Count > 0) d["warnings"] = m.Warnings.Cast<object>().ToList();
        }

        // ─── by type ───────────────────────────────────────────────

        internal sealed class UnityTypeAgg
        {
            public string Key, NativeType, ManagedType;
            public long Count, Native, Managed, Gpu;
            public long Total => Native + Managed + Gpu;

            public Dictionary<string, object> ToDict(bool detailed)
            {
                var d = new Dictionary<string, object>
                {
                    { "type", string.IsNullOrEmpty(ManagedType) ? NativeType : ManagedType },
                    { "count", Count },
                    { "bytes", Total },
                    { "mb", MB(Total) }
                };
                if (!string.IsNullOrEmpty(ManagedType)) d["nativeType"] = NativeType;
                if (detailed)
                {
                    d["nativeBytes"] = Native;
                    d["managedBytes"] = Managed;
                    d["gpuBytes"] = Gpu;
                }
                return d;
            }
        }

        public static List<UnityTypeAgg> UnityTypes(MemSnapModel m, string typeFilter)
        {
            var map = new Dictionary<string, UnityTypeAgg>(StringComparer.Ordinal);
            foreach (var o in m.Objects)
            {
                if (!TypeMatches(o, typeFilter)) continue;
                var key = o.TypeKey;
                if (!map.TryGetValue(key, out var agg))
                    map[key] = agg = new UnityTypeAgg { Key = key, NativeType = o.NativeType, ManagedType = o.ManagedType };
                agg.Count++;
                agg.Native += o.Native;
                agg.Managed += o.Managed;
                agg.Gpu += o.Gpu;
            }
            return map.Values.OrderByDescending(a => a.Total).ThenBy(a => a.Key, StringComparer.Ordinal).ToList();
        }

        private static Dictionary<string, object> TypeAggDict(MemSnapTypeAgg t) => new Dictionary<string, object>
        {
            { "type", t.Type },
            { "count", t.Count },
            { "bytes", t.Bytes },
            { "mb", MB(t.Bytes) }
        };

        public static Dictionary<string, object> ByType(MemSnapModel m, string kind, string typeFilter, int limit)
        {
            var d = new Dictionary<string, object> { { "snapshot", m.Path } };
            if (kind != "managed")
            {
                if (!m.ObjectsAvailable) d["unityObjectTypesUnavailable"] = true;
                else
                {
                    var types = UnityTypes(m, typeFilter);
                    d["unityObjectTypes"] = types.Take(limit).Select(t => (object)t.ToDict(true)).ToList();
                    d["unityObjectTypeCount"] = types.Count;
                    if (types.Count > limit) d["unityObjectTypesTruncated"] = true;
                }
            }
            if (kind != "native")
            {
                if (!m.ManagedCrawled) d["managedTypesUnavailable"] = "The snapshot has no crawled managed heap (taken without ManagedObjects, or the crawl failed).";
                else
                {
                    var types = m.ManagedTypes.Where(t => Matches(t.Type, typeFilter)).OrderByDescending(t => t.Bytes).ThenBy(t => t.Type, StringComparer.Ordinal).ToList();
                    d["managedTypes"] = types.Take(limit).Select(t => (object)TypeAggDict(t)).ToList();
                    d["managedTypeCount"] = types.Count;
                    if (types.Count > limit) d["managedTypesTruncated"] = true;
                }
            }
            if (kind == "all" && d.ContainsKey("unityObjectTypes") && d.ContainsKey("managedTypes"))
                d["note"] = "unityObjectTypes already include each object's managed shell (MonoBehaviour/ScriptableObject fields); managedTypes list every GC-heap object by its C# type — the two views overlap, do not add them up.";
            AddWarnings(d, m);
            return d;
        }

        // ─── top objects ───────────────────────────────────────────

        public static Dictionary<string, object> ObjectDict(MemSnapObject o, LiveResolver resolver)
        {
            var d = new Dictionary<string, object>
            {
                { "ref", "native:" + o.Index },
                { "name", string.IsNullOrEmpty(o.Name) ? "<No Name>" : o.Name },
                { "type", o.DisplayType },
                { "bytes", o.Total },
                { "mb", MB(o.Total) },
                { "nativeBytes", o.Native },
                { "managedBytes", o.Managed },
                { "gpuBytes", o.Gpu }
            };
            if (!string.IsNullOrEmpty(o.ManagedType)) d["nativeType"] = o.NativeType;
            if (o.InstanceId != 0) d["snapshotInstanceId"] = o.InstanceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (o.Persistent.HasValue) d["persistent"] = o.Persistent.Value;
            var live = resolver?.Invoke(o);
            if (live != null) d["object"] = live;
            return d;
        }

        public static Dictionary<string, object> ManagedDict(MemSnapManagedObject o)
        {
            var d = new Dictionary<string, object>
            {
                { "ref", "managed:" + o.Index },
                { "type", o.Type },
                { "bytes", o.Size },
                { "mb", MB(o.Size) },
                { "address", "0x" + o.Address.ToString("X") }
            };
            if (o.NativeIndex >= 0)
            {
                d["nativeRef"] = "native:" + o.NativeIndex;
                if (!string.IsNullOrEmpty(o.NativeName)) d["name"] = o.NativeName;
            }
            return d;
        }

        public static Dictionary<string, object> TopObjects(MemSnapModel m, string kind, string typeFilter, string nameFilter, int limit, LiveResolver resolver)
        {
            var d = new Dictionary<string, object> { { "snapshot", m.Path }, { "kind", kind } };
            if (kind == "native" || kind == "all")
            {
                if (!m.ObjectsAvailable) d["unityObjectsUnavailable"] = true;
                else
                {
                    var matching = m.Objects.Where(o => TypeMatches(o, typeFilter) && Matches(o.Name, nameFilter)).ToList();
                    d["unityObjects"] = matching.OrderByDescending(o => o.Total).ThenBy(o => o.Index).Take(limit)
                        .Select(o => (object)ObjectDict(o, resolver)).ToList();
                    d["unityObjectMatches"] = matching.Count;
                    d["unityObjectMatchBytes"] = matching.Sum(o => o.Total);
                }
            }
            if (kind == "managed" || kind == "all")
            {
                if (!m.ManagedCrawled) d["managedObjectsUnavailable"] = "The snapshot has no crawled managed heap.";
                else
                {
                    IEnumerable<MemSnapManagedObject> q = m.TopManaged.Where(o => Matches(o.Type, typeFilter));
                    // "all": Unity objects already carry their managed shells.
                    if (kind == "all") q = q.Where(o => o.NativeIndex < 0);
                    if (!string.IsNullOrEmpty(nameFilter)) q = q.Where(o => Matches(o.NativeName, nameFilter));
                    d["managedObjects"] = q.OrderByDescending(o => o.Size).ThenBy(o => o.Index).Take(limit).Select(o => (object)ManagedDict(o)).ToList();
                    d["managedNote"] = $"Managed rows come from the {KeepTopManaged} largest managed objects plus the {KeepTopManagedPerType} largest of each type; by_type has exact per-type totals.";
                }
            }
            AddWarnings(d, m);
            return d;
        }

        // ─── compare ───────────────────────────────────────────────

        public static bool SameSession(MemSnapModel a, MemSnapModel b) =>
            a.SessionGuid != 0 && a.SessionGuid == b.SessionGuid;

        private static Dictionary<string, object> Delta(long a, long b) => new Dictionary<string, object>
        {
            { "aBytes", a },
            { "bBytes", b },
            { "deltaBytes", b - a },
            { "deltaMB", MB(b - a) }
        };

        public static Dictionary<string, object> Compare(MemSnapModel a, MemSnapModel b, string typeFilter, int limit, LiveResolver resolver)
        {
            var d = new Dictionary<string, object>
            {
                { "a", Describe(a, false) },
                { "b", Describe(b, false) }
            };
            var sameSession = SameSession(a, b);
            d["sameSession"] = sameSession;

            // Summary sections, row by row (b − a).
            var sections = new List<object>();
            foreach (var sb in b.Sections)
            {
                var sa = a.Section(sb.Key);
                if (sa == null) continue;
                var rows = new List<object>();
                foreach (var name in sa.Rows.Select(r => r.Name).Union(sb.Rows.Select(r => r.Name)))
                {
                    var ra = sa.Rows.FirstOrDefault(r => r.Name == name)?.Committed ?? 0;
                    var rb = sb.Rows.FirstOrDefault(r => r.Name == name)?.Committed ?? 0;
                    var row = Delta(ra, rb);
                    row["name"] = name;
                    rows.Add(row);
                }
                var sec = Delta(sa.Total, sb.Total);
                sec["key"] = sb.Key;
                sec["title"] = sb.Title;
                sec["rows"] = rows;
                sections.Add(sec);
            }
            d["sections"] = sections;

            // Unity object types.
            if (a.ObjectsAvailable && b.ObjectsAvailable)
            {
                var ta = UnityTypes(a, typeFilter).ToDictionary(t => t.Key, StringComparer.Ordinal);
                var tb = UnityTypes(b, typeFilter).ToDictionary(t => t.Key, StringComparer.Ordinal);
                var rows = new List<(long abs, Dictionary<string, object> row)>();
                foreach (var key in ta.Keys.Union(tb.Keys))
                {
                    ta.TryGetValue(key, out var x);
                    tb.TryGetValue(key, out var y);
                    var any = y ?? x;
                    long ca = x?.Count ?? 0, cb = y?.Count ?? 0, za = x?.Total ?? 0, zb = y?.Total ?? 0;
                    if (ca == cb && za == zb) continue;
                    var row = new Dictionary<string, object>
                    {
                        { "type", string.IsNullOrEmpty(any.ManagedType) ? any.NativeType : any.ManagedType },
                        { "aCount", ca },
                        { "bCount", cb },
                        { "deltaCount", cb - ca }
                    };
                    if (!string.IsNullOrEmpty(any.ManagedType)) row["nativeType"] = any.NativeType;
                    foreach (var kv in Delta(za, zb)) row[kv.Key] = kv.Value;
                    row["deltaNativeBytes"] = (y?.Native ?? 0) - (x?.Native ?? 0);
                    row["deltaManagedBytes"] = (y?.Managed ?? 0) - (x?.Managed ?? 0);
                    row["deltaGpuBytes"] = (y?.Gpu ?? 0) - (x?.Gpu ?? 0);
                    rows.Add((Math.Abs(zb - za), row));
                }
                var ordered = rows.OrderByDescending(r => r.abs).ThenByDescending(r => Math.Abs((long)r.row["deltaCount"])).Select(r => (object)r.row).ToList();
                d["unityObjectTypes"] = ordered.Take(limit).ToList();
                d["unityObjectTypesChanged"] = ordered.Count;
                d["unityObjects"] = new Dictionary<string, object>
                {
                    { "aCount", a.Objects.Count },
                    { "bCount", b.Objects.Count },
                    { "deltaCount", b.Objects.Count - a.Objects.Count },
                    { "deltaBytes", b.Objects.Sum(o => o.Total) - a.Objects.Sum(o => o.Total) },
                    { "deltaMB", MB(b.Objects.Sum(o => o.Total) - a.Objects.Sum(o => o.Total)) }
                };

                if (sameSession)
                {
                    var byIdA = IndexById(a.Objects);
                    var byIdB = IndexById(b.Objects);
                    var added = b.Objects.Where(o => o.InstanceId != 0 && !byIdA.ContainsKey(o.InstanceId) && TypeMatches(o, typeFilter)).ToList();
                    var removed = a.Objects.Where(o => o.InstanceId != 0 && !byIdB.ContainsKey(o.InstanceId) && TypeMatches(o, typeFilter)).ToList();
                    var grown = new List<(MemSnapObject obj, long delta)>();
                    foreach (var o in b.Objects)
                    {
                        if (o.InstanceId == 0 || !TypeMatches(o, typeFilter) || !byIdA.TryGetValue(o.InstanceId, out var old)) continue;
                        var delta = o.Total - old.Total;
                        if (Math.Abs(delta) >= MinResizeBytes) grown.Add((o, delta));
                    }
                    d["newObjects"] = added.OrderByDescending(o => o.Total).Take(limit).Select(o => (object)ObjectDict(o, resolver)).ToList();
                    d["newObjectCount"] = added.Count;
                    d["newObjectBytes"] = added.Sum(o => o.Total);
                    d["removedObjects"] = removed.OrderByDescending(o => o.Total).Take(limit).Select(o => (object)ObjectDict(o, null)).ToList();
                    d["removedObjectCount"] = removed.Count;
                    d["removedObjectBytes"] = removed.Sum(o => o.Total);
                    d["resizedObjects"] = grown.OrderByDescending(g => Math.Abs(g.delta)).Take(limit).Select(g =>
                    {
                        var row = ObjectDict(g.obj, resolver);
                        row["deltaBytes"] = g.delta;
                        row["deltaMB"] = MB(g.delta);
                        return (object)row;
                    }).ToList();
                }
                else
                {
                    d["objectsNote"] = "The snapshots come from different editor/player sessions, so instance ids do not match: only per-type deltas are reported (take both snapshots in one session to list new/removed objects).";
                }
            }

            // Managed types.
            if (a.ManagedCrawled && b.ManagedCrawled)
            {
                var ma = a.ManagedTypes.Where(t => Matches(t.Type, typeFilter)).ToDictionary(t => t.Type, StringComparer.Ordinal);
                var mb = b.ManagedTypes.Where(t => Matches(t.Type, typeFilter)).ToDictionary(t => t.Type, StringComparer.Ordinal);
                var rows = new List<(long abs, Dictionary<string, object> row)>();
                foreach (var key in ma.Keys.Union(mb.Keys))
                {
                    ma.TryGetValue(key, out var x);
                    mb.TryGetValue(key, out var y);
                    long ca = x?.Count ?? 0, cb = y?.Count ?? 0, za = x?.Bytes ?? 0, zb = y?.Bytes ?? 0;
                    if (ca == cb && za == zb) continue;
                    var row = new Dictionary<string, object>
                    {
                        { "type", key },
                        { "aCount", ca },
                        { "bCount", cb },
                        { "deltaCount", cb - ca }
                    };
                    foreach (var kv in Delta(za, zb)) row[kv.Key] = kv.Value;
                    if (key.StartsWith(OwnTypePrefix, StringComparison.Ordinal)) row["note"] = "analyze_memory's own cached snapshot data (observer effect), not your project";
                    rows.Add((Math.Abs(zb - za), row));
                }
                var ordered = rows.OrderByDescending(r => r.abs).ThenByDescending(r => Math.Abs((long)r.row["deltaCount"])).Select(r => (object)r.row).ToList();
                d["managedTypes"] = ordered.Take(limit).ToList();
                d["managedTypesChanged"] = ordered.Count;
                d["managedObjects"] = new Dictionary<string, object>
                {
                    { "aCount", a.ManagedCount },
                    { "bCount", b.ManagedCount },
                    { "deltaCount", b.ManagedCount - a.ManagedCount },
                    { "deltaBytes", b.ManagedBytes - a.ManagedBytes },
                    { "deltaMB", MB(b.ManagedBytes - a.ManagedBytes) }
                };
            }

            if (a.FileTimeUtc > b.FileTimeUtc)
                d["orderNote"] = "'a' is newer than 'b': deltas are b − a, so growth since 'a' shows as negative. Swap them for 'what grew'.";
            var warnings = a.Warnings.Select(w => "a: " + w).Concat(b.Warnings.Select(w => "b: " + w)).Cast<object>().ToList();
            if (warnings.Count > 0) d["warnings"] = warnings;
            return d;
        }

        private static Dictionary<long, MemSnapObject> IndexById(List<MemSnapObject> objects)
        {
            var map = new Dictionary<long, MemSnapObject>();
            foreach (var o in objects)
                if (o.InstanceId != 0 && !map.ContainsKey(o.InstanceId)) map[o.InstanceId] = o;
            return map;
        }

        // ─── object references in requests ────────────────────────

        /// <summary>Parses "native:123" / "managed:45" snapshot-local refs. Pure.</summary>
        public static bool TryParseRef(string s, out string kind, out long index)
        {
            kind = null;
            index = -1;
            if (string.IsNullOrWhiteSpace(s)) return false;
            var t = s.Trim();
            var colon = t.IndexOf(':');
            if (colon <= 0) return false;
            var k = t.Substring(0, colon).Trim().ToLowerInvariant();
            if (k != "native" && k != "managed") return false;
            if (!long.TryParse(t.Substring(colon + 1).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out index) || index < 0)
            {
                index = -1;
                return false;
            }
            kind = k;
            return true;
        }
    }
}

#endif
