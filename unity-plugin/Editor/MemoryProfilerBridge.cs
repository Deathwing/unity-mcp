// MemoryProfilerBridge — reads Memory Profiler snapshots (.snap) through the
// com.unity.memoryprofiler package, which has no public API: every type used
// here (FileReader, CachedSnapshot, the Summary / Unity Objects model
// builders, ObjectConnection) is internal, so it is bound by reflection,
// defensively and by simple type name (namespaces have moved between package
// versions).
//
// Binding is split into features so one renamed member disables only what
// needs it: "core" (open + post-process a snapshot) is mandatory; "summary",
// "unityObjects", "managed" and "references" degrade independently (a
// missing feature becomes a warning, or NOT_SUPPORTED for the action that
// needs it). Verified against com.unity.memoryprofiler 1.1.12 on 6000.6.
//
// A loaded CachedSnapshot holds a lot of native memory, so it is converted
// into a plain MemSnapModel and disposed immediately; models are cached per
// file (path + mtime + size), so follow-up queries are instant.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using UnityEditor;

namespace UnityMCP
{
    /// <summary>A snapshot could not be opened / processed (corrupt file, unsupported format, package internals changed).</summary>
    internal sealed class MemorySnapshotException : Exception
    {
        public readonly string Code;
        public readonly string Suggestion;

        public MemorySnapshotException(string code, string message, string suggestion = null) : base(message)
        {
            Code = code;
            Suggestion = suggestion;
        }
    }

    [InitializeOnLoad]
    internal static class MemoryProfilerBridge
    {
        internal const string PackageName = "com.unity.memoryprofiler";
        private const string EditorAssemblyName = "Unity.MemoryProfiler.Editor";
        private const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags Stat = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        static MemoryProfilerBridge()
        {
            // A snapshot that is still open when scripts reload would leak its native memory.
            AssemblyReloadEvents.beforeAssemblyReload += DisposeAllOpen;
            EditorApplication.quitting += DisposeAllOpen;
            EditorApplication.update += ReleaseIdleKeptOpen;
        }

        // ─── binding ───────────────────────────────────────────────

        internal sealed class BindStatus
        {
            public bool AssemblyLoaded;
            public string Version;
            public bool Core;
            public bool Summary;
            public bool UnityObjects;
            public bool RawObjects;
            public bool Managed;
            public bool References;
            public readonly List<string> Missing = new List<string>();

            public Dictionary<string, object> ToDict() => new Dictionary<string, object>
            {
                { "package", PackageName },
                { "version", Version },
                { "core", Core },
                { "summary", Summary },
                { "unityObjects", UnityObjects || RawObjects },
                { "managed", Managed },
                { "references", References },
                { "missing", Missing.Cast<object>().ToList() }
            };
        }

        private static BindStatus s_Status;
        private static Assembly s_Asm;
        private static Dictionary<string, List<Type>> s_TypesByName;

        private static Type s_FileReader, s_CachedSnapshot, s_SourceIndex, s_SourceId, s_ObjectConnection, s_UnityObjectsBuilder;
        private static MethodInfo s_OpenMethod, s_PostProcess, s_SnapshotDispose, s_ReaderClose, s_GetReferencing, s_UnityObjectsBuild;
        private static ConstructorInfo s_SnapshotCtor, s_SourceIndexCtor;

        internal static Assembly FindAssembly()
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (a.GetName().Name == EditorAssemblyName) return a;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Probes (once per domain) which features the installed package version supports.</summary>
        internal static BindStatus Status
        {
            get
            {
                if (s_Status == null) s_Status = Bind();
                return s_Status;
            }
        }

        private static Type FindType(string name, string namespaceHint = null)
        {
            if (!s_TypesByName.TryGetValue(name, out var list) || list.Count == 0) return null;
            if (list.Count == 1 || namespaceHint == null) return list[0];
            return list.FirstOrDefault(t => (t.FullName ?? "").IndexOf(namespaceHint, StringComparison.Ordinal) >= 0) ?? list[0];
        }

        private static BindStatus Bind()
        {
            var st = new BindStatus();
            s_Asm = FindAssembly();
            if (s_Asm == null) return st;
            st.AssemblyLoaded = true;
            try
            {
                st.Version = UnityEditor.PackageManager.PackageInfo.FindForAssembly(s_Asm)?.version;
            }
            catch { }

            Type[] types;
            try { types = s_Asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            s_TypesByName = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
            foreach (var t in types)
            {
                if (!s_TypesByName.TryGetValue(t.Name, out var l)) s_TypesByName[t.Name] = l = new List<Type>();
                l.Add(t);
            }

            // core: FileReader.Open + CachedSnapshot(IFileReader) + PostProcess(bool) + Dispose
            s_FileReader = FindType("FileReader", "QueriedSnapshot");
            s_CachedSnapshot = FindType("CachedSnapshot");
            s_OpenMethod = s_FileReader?.GetMethod("Open", Inst, null, new[] { typeof(string) }, null);
            s_ReaderClose = s_FileReader?.GetMethod("Close", Inst, null, Type.EmptyTypes, null) ?? s_FileReader?.GetMethod("Dispose", Inst, null, Type.EmptyTypes, null);
            s_SnapshotCtor = s_CachedSnapshot?.GetConstructors(Inst).FirstOrDefault(c =>
            {
                var p = c.GetParameters();
                return p.Length == 1 && s_FileReader != null && p[0].ParameterType.IsAssignableFrom(s_FileReader);
            });
            s_PostProcess = s_CachedSnapshot?.GetMethods(Inst).FirstOrDefault(m => m.Name == "PostProcess" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(bool));
            s_SnapshotDispose = s_CachedSnapshot?.GetMethod("Dispose", Inst, null, Type.EmptyTypes, null);
            Require(st, s_FileReader, "FileReader");
            Require(st, s_CachedSnapshot, "CachedSnapshot");
            Require(st, s_OpenMethod, "FileReader.Open(string)");
            Require(st, s_ReaderClose, "FileReader.Close()");
            Require(st, s_SnapshotCtor, "CachedSnapshot(IFileReader)");
            Require(st, s_PostProcess, "CachedSnapshot.PostProcess(bool)");
            Require(st, s_SnapshotDispose, "CachedSnapshot.Dispose()");
            st.Core = s_FileReader != null && s_CachedSnapshot != null && s_OpenMethod != null && s_ReaderClose != null && s_SnapshotCtor != null && s_PostProcess != null && s_SnapshotDispose != null;
            if (!st.Core) return st;

            // summary: the Summary view's model builders (verified lazily per builder)
            st.Summary = SummaryBuilders.Any(b => FindType(b.type) != null);
            if (!st.Summary) st.Missing.Add("Summary model builders (AllMemorySummaryModelBuilder, …)");

            // Unity objects: the Unity Objects view's builder (sizes split native / managed / graphics)
            s_UnityObjectsBuilder = FindType("UnityObjectsModelBuilder");
            s_UnityObjectsBuild = s_UnityObjectsBuilder?.GetMethods(Inst).FirstOrDefault(m =>
            {
                if (m.Name != "Build") return false;
                var p = m.GetParameters();
                return p.Length == 2 && p[0].ParameterType == s_CachedSnapshot;
            });
            st.UnityObjects = s_UnityObjectsBuilder != null && s_UnityObjectsBuild != null && s_UnityObjectsBuilder.GetConstructor(Inst, null, Type.EmptyTypes, null) != null;
            if (!st.UnityObjects) st.Missing.Add("UnityObjectsModelBuilder.Build(CachedSnapshot, in BuildArgs) (falls back to native-only object sizes)");
            st.RawObjects = HasMember(s_CachedSnapshot, "NativeObjects") && HasMember(s_CachedSnapshot, "NativeTypes");
            if (!st.RawObjects) st.Missing.Add("CachedSnapshot.NativeObjects / NativeTypes");

            // managed heap: CrawledData.ManagedObjects + TypeDescriptions.TypeDescriptionName
            st.Managed = HasMember(s_CachedSnapshot, "CrawledData") && HasMember(s_CachedSnapshot, "TypeDescriptions");
            if (!st.Managed) st.Missing.Add("CachedSnapshot.CrawledData / TypeDescriptions");

            // references: ObjectConnection.GetAllReferencingObjects(snapshot, SourceIndex, List<ObjectData>, …)
            s_SourceIndex = s_CachedSnapshot.GetNestedType("SourceIndex", BindingFlags.Public | BindingFlags.NonPublic) ?? FindType("SourceIndex");
            s_SourceId = s_SourceIndex?.GetNestedType("SourceId", BindingFlags.Public | BindingFlags.NonPublic);
            s_SourceIndexCtor = s_SourceIndex != null && s_SourceId != null ? s_SourceIndex.GetConstructor(Inst, null, new[] { s_SourceId, typeof(long) }, null) : null;
            s_ObjectConnection = FindType("ObjectConnection");
            s_GetReferencing = s_ObjectConnection?.GetMethods(Stat).FirstOrDefault(m =>
            {
                if (m.Name != "GetAllReferencingObjects") return false;
                var p = m.GetParameters();
                return p.Length >= 3 && p[0].ParameterType == s_CachedSnapshot && p[1].ParameterType == s_SourceIndex && typeof(IList).IsAssignableFrom(p[2].ParameterType)
                       && p.Skip(3).All(x => x.HasDefaultValue);
            });
            st.References = s_SourceIndexCtor != null && s_GetReferencing != null;
            if (!st.References) st.Missing.Add("ObjectConnection.GetAllReferencingObjects / CachedSnapshot.SourceIndex");
            return st;
        }

        private static void Require(BindStatus st, object member, string name)
        {
            if (member == null) st.Missing.Add(name);
        }

        private static bool HasMember(Type t, string name) =>
            t != null && (t.GetField(name, Inst) != null || t.GetProperty(name, Inst) != null);

        internal static readonly (string key, string type)[] SummaryBuilders =
        {
            ("allocated", "AllMemorySummaryModelBuilder"),
            ("resident", "ResidentMemorySummaryModelBuilder"),
            ("managedHeap", "ManagedMemorySummaryModelBuilder"),
            ("unityObjects", "UnityObjectsMemorySummaryModelBuilder")
        };

        // ─── reflection helpers ────────────────────────────────────

        private static readonly Dictionary<(Type, string), Func<object, object>> s_Getters = new Dictionary<(Type, string), Func<object, object>>();

        /// <summary>
        /// Reads a field or (non-ref) property by name. A ref-returning property
        /// (e.g. ManagedData.ManagedObjects) cannot be invoked by reflection, so
        /// its backing field (m_Name, or the only field of that type) is read.
        /// </summary>
        internal static object Get(object target, string name)
        {
            if (target == null) throw new MemorySnapshotException(ToolErrorCodes.NotSupported, $"Cannot read '{name}' of null.");
            var t = target.GetType();
            if (!s_Getters.TryGetValue((t, name), out var getter))
            {
                getter = BuildGetter(t, name);
                s_Getters[(t, name)] = getter;
            }
            if (getter == null)
                throw new MemorySnapshotException(ToolErrorCodes.NotSupported, $"{t.Name}.{name} was not found in this Memory Profiler package version.");
            return getter(target);
        }

        internal static bool TryGet(object target, string name, out object value)
        {
            value = null;
            if (target == null) return false;
            try
            {
                value = Get(target, name);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Func<object, object> BuildGetter(Type t, string name)
        {
            for (var type = t; type != null; type = type.BaseType)
            {
                var p = type.GetProperty(name, Inst | BindingFlags.DeclaredOnly);
                if (p != null && p.GetIndexParameters().Length == 0)
                {
                    if (!p.PropertyType.IsByRef && p.GetGetMethod(true) != null) return o => p.GetValue(o);
                    var elem = p.PropertyType.GetElementType();
                    var fields = type.GetFields(Inst | BindingFlags.DeclaredOnly).Where(f => f.FieldType == elem).ToList();
                    var backing = fields.FirstOrDefault(f => string.Equals(f.Name, "m_" + name, StringComparison.Ordinal))
                                  ?? (fields.Count == 1 ? fields[0] : null);
                    if (backing != null) return o => backing.GetValue(o);
                }
                var f2 = type.GetField(name, Inst | BindingFlags.DeclaredOnly);
                if (f2 != null) return o => f2.GetValue(o);
            }
            return null;
        }

        internal static long ToLong(object v)
        {
            switch (v)
            {
                case null: return 0;
                case long l: return l;
                case int i: return i;
                case ulong ul: return unchecked((long)ul);
                case uint ui: return ui;
                case short s: return s;
                case ushort us: return us;
                case byte b: return b;
                case Enum e: return Convert.ToInt64(e);
                default: return Convert.ToInt64(v);
            }
        }

        private static readonly Dictionary<Type, Func<object, long>> s_IdConverters = new Dictionary<Type, Func<object, long>>();

        /// <summary>
        /// Snapshot instance id → long. The package stores ids as its own 8-byte
        /// EntityId whose low 4 bytes are the (signed) InstanceID, like its
        /// ToString(); values beyond 32 bits are kept as is.
        /// </summary>
        internal static long IdToLong(object v)
        {
            if (v == null) return 0;
            switch (v)
            {
                case int i: return i;
                case long l: return l;
                case uint ui: return unchecked((int)ui);
                case ulong ul: return NormalizeRawId(ul);
            }
            var t = v.GetType();
            if (!s_IdConverters.TryGetValue(t, out var conv))
            {
                conv = BuildIdConverter(t);
                s_IdConverters[t] = conv;
            }
            return conv(v);
        }

        internal static long NormalizeRawId(ulong raw) => raw <= uint.MaxValue ? unchecked((int)(uint)raw) : unchecked((long)raw);

        private static Func<object, long> BuildIdConverter(Type t)
        {
            var toULong = t.GetMethod("ToULong", Stat, null, new[] { t }, null);
            if (toULong != null && toULong.ReturnType == typeof(ulong)) return o => NormalizeRawId((ulong)toULong.Invoke(null, new[] { o }));
            var explicitOp = t.GetMethods(Stat).FirstOrDefault(m => (m.Name == "op_Explicit" || m.Name == "op_Implicit") && m.GetParameters().Length == 1
                && m.GetParameters()[0].ParameterType == t && (m.ReturnType == typeof(ulong) || m.ReturnType == typeof(long) || m.ReturnType == typeof(int)));
            if (explicitOp != null)
                return o =>
                {
                    var r = explicitOp.Invoke(null, new[] { o });
                    return r is ulong u ? NormalizeRawId(u) : ToLong(r);
                };
            var field = t.GetFields(Inst).FirstOrDefault(f => f.FieldType == typeof(ulong) || f.FieldType == typeof(long) || f.FieldType == typeof(int) || f.FieldType == typeof(uint));
            if (field != null)
                return o =>
                {
                    var r = field.GetValue(o);
                    return r is ulong u ? NormalizeRawId(u) : r is uint ui ? unchecked((int)ui) : ToLong(r);
                };
            return o => long.TryParse(o.ToString(), out var p) ? p : 0;
        }

        private static IEnumerable Enumerate(object container)
        {
            if (container is IEnumerable e) return e;
            throw new MemorySnapshotException(ToolErrorCodes.NotSupported, $"{container?.GetType().Name ?? "null"} is not enumerable in this Memory Profiler package version.");
        }

        private static string Unwrap(Exception e)
        {
            while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
            return e.GetType().Name + ": " + e.Message;
        }

        // ─── open / dispose ────────────────────────────────────────

        private static readonly HashSet<object> s_Open = new HashSet<object>();
        /// <summary>Snapshots still being post-processed → their PostProcess iterator.</summary>
        private static readonly Dictionary<object, IEnumerator> s_Processing = new Dictionary<object, IEnumerator>();

        /// <summary>Open CachedSnapshots (tests: every load path must release what it opened).</summary>
        internal static int OpenCount => s_Open.Count;

        private static void DisposeAllOpen()
        {
            s_Kept = null;
            s_KeptPath = null;
            foreach (var cs in s_Open.ToList()) DisposeSnapshot(cs);
            s_Open.Clear();
            s_Processing.Clear();
        }

        private static void DisposeSnapshot(object cs)
        {
            if (cs == null) return;
            s_Open.Remove(cs);
            if (s_Processing.TryGetValue(cs, out var it))
            {
                s_Processing.Remove(cs);
                AbandonPostProcess(it);
            }
            var failures = DisposeDefensively(cs);
            if (failures.Count > 0)
                UnityEngine.Debug.LogWarning("[UnityMCP] Disposing a memory snapshot failed: " + string.Join("; ", failures));
        }

        // CachedSnapshot.Dispose() (1.1.12) disposes these in this order and then
        // closes the file reader. RootAndImpactInfo only exists once
        // post-processing got past the managed crawl, so the package's Dispose
        // throws a NullReferenceException on a snapshot whose load was
        // cancelled / timed out mid-crawl — after marking itself disposed and
        // before releasing the rest (and the file). Such a snapshot is torn
        // down member by member here instead.
        internal static readonly string[] SnapshotDisposeOrder =
        {
            "m_MetricsCollector",
            "NativeAllocationSites", "TypeDescriptions", "NativeTypes", "NativeRootReferences", "NativeObjects", "NativeMemoryRegions",
            "NativeMemoryLabels", "NativeCallstackSymbols", "NativeAllocations", "ManagedStacks", "ManagedHeapSections", "GcHandles",
            "FieldDescriptions", "Connections", "SceneRoots", "NativeGfxResourceReferences", "NativeAllocators",
            "SystemMemoryRegions", "SystemMemoryResidentPages",
            "RootAndImpactInfo", "EntriesMemoryMap", "CrawledData", "TableEntryNames",
            "SortedNativeRegionsEntries", "SortedManagedObjects", "SortedNativeAllocations", "SortedNativeObjects",
            "ProcessedNativeRoots"
        };

        /// <summary>
        /// Releases a CachedSnapshot whatever state its load reached. Fully
        /// built: the package's own Dispose (and, should that still throw,
        /// the file reader is closed anyway). Partially built: every member
        /// that exists is disposed on its own (each failure isolated), then the
        /// reader is closed. Returns the failures (empty = clean).
        /// </summary>
        internal static List<string> DisposeDefensively(object cs)
        {
            var failures = new List<string>();
            if (cs == null) return failures;
            var t = cs.GetType();
            if (FindField(t, "m_Disposed")?.GetValue(cs) is bool disposed && disposed) return failures;

            if (IsFullyBuilt(cs))
            {
                try
                {
                    s_SnapshotDispose.Invoke(cs, null);
                    return failures;
                }
                catch (Exception e) { failures.Add("CachedSnapshot.Dispose: " + Unwrap(e)); }
                CloseSnapshotReader(cs, failures);
                return failures;
            }

            // Keep the package's Dispose from running (and throwing) later.
            try { FindField(t, "m_Disposed")?.SetValue(cs, true); } catch { }
            var done = new List<object>();
            foreach (var name in SnapshotDisposeOrder)
            {
                var f = FindField(t, name);
                if (f == null) continue;
                try
                {
                    var v = f.GetValue(cs);
                    if (!(v is IDisposable d) || done.Any(x => ReferenceEquals(x, v))) continue;
                    d.Dispose();
                    done.Add(v);
                    // A struct was disposed as a boxed copy: store the disposed state back.
                    if (f.FieldType.IsValueType) f.SetValue(cs, v);
                }
                catch (Exception e) { failures.Add(name + ": " + Unwrap(e)); }
            }
            CloseSnapshotReader(cs, failures);
            return failures;
        }

        /// <summary>Every member the package's Dispose touches unconditionally exists (post-processing completed).</summary>
        private static bool IsFullyBuilt(object cs)
        {
            var t = cs.GetType();
            foreach (var name in SnapshotDisposeOrder)
            {
                if (name == "TableEntryNames") continue; // disposed with ?. — may be null
                var f = FindField(t, name);
                if (f == null || f.FieldType.IsValueType) continue;
                try
                {
                    if (f.GetValue(cs) == null) return false;
                }
                catch { return false; }
            }
            return true;
        }

        private static void CloseSnapshotReader(object cs, List<string> failures)
        {
            try
            {
                var reader = FindField(cs.GetType(), "m_Reader")?.GetValue(cs);
                if (reader == null) { failures.Add("file reader not found (the snapshot file may stay open until the next domain reload)"); return; }
                var close = s_ReaderClose != null && s_ReaderClose.DeclaringType != null && s_ReaderClose.DeclaringType.IsInstanceOfType(reader)
                    ? s_ReaderClose
                    : reader.GetType().GetMethod("Close", Inst, null, Type.EmptyTypes, null) ?? reader.GetType().GetMethod("Dispose", Inst, null, Type.EmptyTypes, null);
                close?.Invoke(reader, null);
            }
            catch (Exception e) { failures.Add("closing the file reader: " + Unwrap(e)); }
        }

        /// <summary>
        /// Stops an unfinished PostProcess: its current sub-step (the managed
        /// crawler owns native scratch buffers in `using` scopes) is a local of
        /// the compiler-generated iterator, so it is disposed first, then the
        /// iterator itself.
        /// </summary>
        private static void AbandonPostProcess(IEnumerator it)
        {
            if (it == null) return;
            try
            {
                foreach (var f in it.GetType().GetFields(Inst))
                {
                    if (f.Name.StartsWith("<>", StringComparison.Ordinal)) continue; // state, current, this
                    if (!typeof(IEnumerator).IsAssignableFrom(f.FieldType) && !typeof(IDisposable).IsAssignableFrom(f.FieldType)) continue;
                    try
                    {
                        var inner = f.GetValue(it);
                        ReleaseCrawlHelpers(inner);
                        (inner as IDisposable)?.Dispose();
                    }
                    catch { }
                }
            }
            catch { }
            try { (it as IDisposable)?.Dispose(); } catch { }
        }

        /// <summary>
        /// The crawler's IntermediateCrawlData (a `using` local of the crawl
        /// iterator) normally frees its static-field helpers right after the
        /// statics step, and its Dispose asserts that happened ("…wasn't
        /// called"). Interrupted before that step, free them the same way
        /// first, so the abort neither leaks them nor logs the assert.
        /// </summary>
        private static void ReleaseCrawlHelpers(object crawlIterator)
        {
            if (crawlIterator == null) return;
            foreach (var f in crawlIterator.GetType().GetFields(Inst))
            {
                if (f.FieldType.IsValueType) continue;
                var early = f.FieldType.GetMethod("DisposeOfStaticFieldCrawlingHelpersEarly", Inst, null, Type.EmptyTypes, null);
                if (early == null) continue;
                try
                {
                    var data = f.GetValue(crawlIterator);
                    if (data != null) early.Invoke(data, null);
                }
                catch { }
            }
        }

        private static FieldInfo FindField(Type t, string name)
        {
            for (var type = t; type != null; type = type.BaseType)
            {
                var f = type.GetField(name, Inst | BindingFlags.DeclaredOnly) ?? type.GetField("<" + name + ">k__BackingField", Inst | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        /// <summary>
        /// Opens and post-processes (crawls) a snapshot, yielding to the editor
        /// between post-processing steps (progress + unity_cancel). The caller
        /// owns the returned CachedSnapshot and must pass it to <see cref="Close"/>.
        /// </summary>
        internal static async Task<object> OpenAsync(string fullPath, string displayPath, int timeoutSeconds)
        {
            var st = Status;
            if (!st.Core)
                throw new MemorySnapshotException(ToolErrorCodes.NotSupported,
                    $"This {PackageName} version ({st.Version ?? "unknown"}) cannot be read: missing {string.Join(", ", st.Missing)}.",
                    "Open the snapshot in Window > Analysis > Memory Profiler instead, or use analyze_memory live_memory.");

            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            McpProgress.Report("analyze_memory", $"opening {displayPath}");
            var reader = Activator.CreateInstance(s_FileReader, true);
            object err;
            try { err = s_OpenMethod.Invoke(reader, new object[] { fullPath }); }
            catch (Exception e)
            {
                CloseReader(reader);
                throw new MemorySnapshotException(ToolErrorCodes.ToolError, $"Opening '{displayPath}' failed: {Unwrap(e)}");
            }
            if (err == null || err.ToString() != "Success")
            {
                CloseReader(reader);
                throw new MemorySnapshotException(ToolErrorCodes.ToolError, $"'{displayPath}' is not a readable memory snapshot ({err}).",
                    "Check the file (manage_profiler list_snapshots); snapshots from much newer Unity versions may need a newer com.unity.memoryprofiler.");
            }

            object cs;
            try
            {
                cs = s_SnapshotCtor.Invoke(new[] { reader });
            }
            catch (Exception e)
            {
                CloseReader(reader);
                throw new MemorySnapshotException(ToolErrorCodes.ToolError, $"Reading '{displayPath}' failed: {Unwrap(e)}", "The file may be corrupt or truncated (a capture that did not finish).");
            }
            s_Open.Add(cs);

            try
            {
                var it = s_PostProcess.Invoke(cs, new object[] { true }) as IEnumerator;
                if (it != null)
                {
                    s_Processing[cs] = it;
                    var sw = Stopwatch.StartNew();
                    while (it.MoveNext())
                    {
                        if (McpCancellation.IsCancellationRequested) throw new OperationCanceledException();
                        if (DateTime.UtcNow > deadline) throw new TimeoutException();
                        if (sw.ElapsedMilliseconds > 50)
                        {
                            var status = it.Current;
                            TryGet(status, "CurrentStep", out var cur);
                            TryGet(status, "StepCount", out var total);
                            TryGet(status, "StepStatus", out var text);
                            McpProgress.Report("analyze_memory", $"processing {displayPath}: {text}", cur != null ? ToLong(cur) : (double?)null, total != null ? ToLong(total) : (double?)null);
                            EditorAutoTick.ArmAuto(2000);
                            await Task.Delay(1);
                            sw.Restart();
                        }
                    }
                    s_Processing.Remove(cs);
                }
                return cs;
            }
            catch (Exception e)
            {
                // Cancel / timeout / failure mid-crawl: DisposeSnapshot stops the
                // iterator and tears the partial snapshot down, file reader included.
                DisposeSnapshot(cs);
                if (e is OperationCanceledException || e is TimeoutException) throw;
                throw new MemorySnapshotException(ToolErrorCodes.ToolError, $"Processing '{displayPath}' failed: {Unwrap(e)}", "Try opening it in Window > Analysis > Memory Profiler; if that works, the package internals changed — report it.");
            }
        }

        internal static void Close(object cs) => DisposeSnapshot(cs);

        private static void CloseReader(object reader)
        {
            try { s_ReaderClose?.Invoke(reader, null); } catch { }
        }

        // ─── extraction ────────────────────────────────────────────

        /// <summary>Converts an open CachedSnapshot into a MemSnapModel. Every part degrades to a warning on its own.</summary>
        internal static MemSnapModel Extract(object cs, string displayPath)
        {
            var st = Status;
            var m = new MemSnapModel { Path = displayPath, PackageVersion = st.Version };

            try { ExtractMeta(cs, m); }
            catch (Exception e) { m.Warnings.Add("metadata: " + Unwrap(e)); }

            if (st.Summary)
            {
                foreach (var (key, typeName) in SummaryBuilders)
                {
                    try
                    {
                        var section = BuildSection(cs, key, typeName);
                        if (section != null) m.Sections.Add(section);
                    }
                    catch (Exception e) { m.Warnings.Add($"summary section '{key}': {Unwrap(e)}"); }
                }
                try { ExtractIssues(cs, m); }
                catch (Exception e) { m.Warnings.Add("issues: " + Unwrap(e)); }
            }
            else m.Warnings.Add("The Summary view's model builders are missing in this package version: no summary sections.");

            NativeTables native = null;
            try { native = ReadNativeTables(cs); }
            catch (Exception e) { m.Warnings.Add("native object table: " + Unwrap(e)); }

            var objectsDone = false;
            if (st.UnityObjects)
            {
                try
                {
                    ExtractUnityObjects(cs, m, native);
                    objectsDone = true;
                }
                catch (Exception e) { m.Warnings.Add("Unity Objects breakdown: " + Unwrap(e) + " — falling back to native-only sizes."); }
            }
            if (!objectsDone)
            {
                if (native != null && native.Sizes != null)
                {
                    ExtractRawObjects(m, native);
                    m.ObjectSizesNativeOnly = true;
                    m.Warnings.Add("Unity object sizes are native-only (no managed-shell / graphics split).");
                }
                else
                {
                    m.Objects.Clear();
                    m.ObjectsAvailable = false;
                }
            }

            if (st.Managed)
            {
                try { ExtractManaged(cs, m, native); }
                catch (Exception e) { m.Warnings.Add("managed heap: " + Unwrap(e)); }
            }
            return m;
        }

        private static void ExtractMeta(object cs, MemSnapModel m)
        {
            var meta = Get(cs, "MetaData");
            void Put(string from, string to)
            {
                if (TryGet(meta, from, out var v) && v != null && v.ToString().Length > 0) m.Meta[to] = v is bool || v is string ? v : v.ToString();
            }
            Put("ProductName", "productName");
            Put("UnityVersion", "unityVersion");
            Put("Platform", "platform");
            Put("IsEditorCapture", "editorCapture");
            Put("CaptureFlags", "captureFlags");
            Put("Description", "description");
            if (TryGet(meta, "IsEditorCapture", out var ed) && ed is bool b) m.IsEditorCapture = b;
            if (TryGet(meta, "SessionGUID", out var sg) && sg != null) m.SessionGuid = unchecked((uint)ToLong(sg));
            if (TryGet(cs, "TimeStamp", out var ts) && ts is DateTime dt) m.Meta["capturedAt"] = dt.ToString("yyyy-MM-ddTHH:mm:ss");
            if (m.SessionGuid != 0) m.Meta["sessionId"] = m.SessionGuid.ToString();
        }

        private static MemSnapSection BuildSection(object cs, string key, string typeName)
        {
            var t = FindType(typeName);
            if (t == null) return null;
            var ctor = t.GetConstructors(Inst).FirstOrDefault(c =>
            {
                var p = c.GetParameters();
                return p.Length == 2 && p[0].ParameterType == s_CachedSnapshot && p[1].ParameterType == s_CachedSnapshot;
            });
            var build = t.GetMethod("Build", Inst, null, Type.EmptyTypes, null);
            if (ctor == null || build == null) throw new MemorySnapshotException(ToolErrorCodes.NotSupported, $"{typeName} has no (CachedSnapshot, CachedSnapshot) constructor / Build().");
            var model = build.Invoke(ctor.Invoke(new[] { cs, null }), null);
            var s = new MemSnapSection
            {
                Key = key,
                Title = TryGet(model, "Title", out var title) ? title as string : typeName,
                Total = TryGet(model, "TotalA", out var total) ? ToLong(total) : 0
            };
            foreach (var row in Enumerate(Get(model, "Rows")))
            {
                var size = Get(row, "BaseSize");
                var r = new MemSnapRow
                {
                    Name = Get(row, "Name") as string,
                    Committed = ToLong(Get(size, "Committed")),
                    Resident = TryGet(size, "Resident", out var res) ? ToLong(res) : 0,
                    Count = TryGet(row, "BaseCount", out var count) ? ToLong(count) : -1,
                    ResidentUnavailable = TryGet(row, "ResidentSizeUnavailable", out var ru) && ru is bool rub && rub
                };
                s.Rows.Add(r);
            }
            if (s.Total == 0) s.Total = s.Rows.Sum(r => r.Committed);
            return s;
        }

        private static void ExtractIssues(object cs, MemSnapModel m)
        {
            var t = FindType("SnapshotIssuesModelBuilder");
            if (t == null) return;
            var ctor = t.GetConstructors(Inst).FirstOrDefault(c => c.GetParameters().Length == 2);
            var build = t.GetMethod("Build", Inst, null, Type.EmptyTypes, null);
            if (ctor == null || build == null) return;
            var model = build.Invoke(ctor.Invoke(new[] { cs, null }), null);
            foreach (var issue in Enumerate(Get(model, "Issues")))
            {
                var d = new Dictionary<string, object>();
                if (TryGet(issue, "IssueLevel", out var level) && level != null) d["level"] = level.ToString();
                if (TryGet(issue, "Summary", out var summary) && summary != null) d["summary"] = summary.ToString();
                if (TryGet(issue, "Details", out var details) && details is string ds && ds.Length > 0) d["details"] = ds;
                if (d.Count > 0) m.Issues.Add(d);
            }
        }

        private sealed class NativeTables
        {
            public string[] Names;
            public string[] TypeNames;
            public long[] InstanceIds;
            public bool[] Persistent;
            public readonly Dictionary<long, string> Roots = new Dictionary<long, string>();
            public long[] Sizes;
            public int[] TypeIndex;
            public long Count;
        }

        private static NativeTables ReadNativeTables(object cs)
        {
            var nos = Get(cs, "NativeObjects");
            var nt = new NativeTables
            {
                Count = ToLong(Get(nos, "Count")),
                Names = Get(nos, "ObjectName") as string[],
                TypeNames = TryGet(Get(cs, "NativeTypes"), "TypeName", out var tn) ? tn as string[] : null
            };
            if (TryGet(nos, "InstanceId", out var ids) && ids is IEnumerable idList)
            {
                var list = new List<long>((int)nt.Count);
                foreach (var id in idList) list.Add(IdToLong(id));
                nt.InstanceIds = list.ToArray();
            }
            if (TryGet(nos, "Flags", out var flags) && flags is IEnumerable flagList)
            {
                long persistentBit = 0x2; // ObjectFlags.IsPersistent in every format version so far
                long rootBit = 0, managerBit = 0, surviveBit = 0;
                var probed = false;
                var list = new List<bool>((int)nt.Count);
                foreach (var f in flagList)
                {
                    if (!probed)
                    {
                        probed = true;
                        if (f is Enum e)
                        {
                            try { persistentBit = Convert.ToInt64(Enum.Parse(e.GetType(), "IsPersistent")); } catch { }
                            long Bit(string name) => Enum.IsDefined(e.GetType(), name) ? Convert.ToInt64(Enum.Parse(e.GetType(), name)) : 0;
                            rootBit = Bit("IsRoot");
                            managerBit = Bit("IsManager");
                            surviveBit = Bit("IsDontDestroyOnLoad");
                        }
                    }
                    var bits = ToLong(f);
                    if ((bits & managerBit) != 0) nt.Roots[list.Count] = "native manager";
                    else if ((bits & surviveBit) != 0) nt.Roots[list.Count] = "native DontDestroyOnLoad";
                    else if ((bits & rootBit) != 0) nt.Roots[list.Count] = "native hierarchy root";
                    list.Add((bits & persistentBit) != 0);
                }
                nt.Persistent = list.ToArray();
            }
            if (TryGet(nos, "Size", out var sizes) && sizes is IEnumerable sizeList)
                nt.Sizes = sizeList.Cast<object>().Select(ToLong).ToArray();
            if (TryGet(nos, "NativeTypeArrayIndex", out var types) && types is IEnumerable typeList)
                nt.TypeIndex = typeList.Cast<object>().Select(x => (int)ToLong(x)).ToArray();
            return nt;
        }

        private static void ExtractUnityObjects(object cs, MemSnapModel m, NativeTables native)
        {
            var builder = Activator.CreateInstance(s_UnityObjectsBuilder, true);
            var argsType = s_UnityObjectsBuild.GetParameters()[1].ParameterType;
            if (argsType.IsByRef) argsType = argsType.GetElementType();
            // default(BuildArgs): no filters, grouped by type, not flattened — the Unity Objects table.
            var buildArgs = argsType.IsValueType ? Activator.CreateInstance(argsType) : null;
            var model = s_UnityObjectsBuild.Invoke(builder, new[] { cs, buildArgs });
            var roots = Get(model, "RootNodes");
            var objects = new List<MemSnapObject>();
            foreach (var node in Enumerate(roots)) Walk(node, null, null, objects, native);
            m.Objects = objects;
        }

        private static void Walk(object node, string nativeType, string managedType, List<MemSnapObject> into, NativeTables native)
        {
            var data = Get(node, "data");
            var source = Get(data, "Source");
            var sourceId = Get(source, "Id")?.ToString();
            var index = ToLong(Get(source, "Index"));
            var name = Get(data, "Name") as string;
            if (sourceId == "NativeObject")
            {
                var o = new MemSnapObject
                {
                    Index = index,
                    Name = name,
                    NativeType = nativeType,
                    ManagedType = managedType,
                    Native = ToLong(Get(Get(data, "NativeSize"), "Committed")),
                    Managed = ToLong(Get(Get(data, "ManagedSize"), "Committed")),
                    Gpu = ToLong(Get(Get(data, "GpuSize"), "Committed"))
                };
                if (native != null && index >= 0)
                {
                    if (native.InstanceIds != null && index < native.InstanceIds.Length) o.InstanceId = native.InstanceIds[index];
                    if (native.Persistent != null && index < native.Persistent.Length) o.Persistent = native.Persistent[index];
                    if (native.Roots.TryGetValue(index, out var root)) o.NativeRoot = root;
                    if (string.IsNullOrEmpty(o.NativeType) && native.TypeIndex != null && native.TypeNames != null && index < native.TypeIndex.Length)
                    {
                        var ti = native.TypeIndex[index];
                        if (ti >= 0 && ti < native.TypeNames.Length) o.NativeType = native.TypeNames[ti];
                    }
                }
                into.Add(o);
                return;
            }
            if (sourceId == "NativeType") nativeType = name;
            else if (sourceId == "ManagedType") managedType = name;
            if (!(Get(node, "hasChildren") is bool has) || !has) return;
            foreach (var child in Enumerate(Get(node, "children"))) Walk(child, nativeType, managedType, into, native);
        }

        private static void ExtractRawObjects(MemSnapModel m, NativeTables nt)
        {
            m.Objects = new List<MemSnapObject>((int)nt.Count);
            for (long i = 0; i < nt.Count && i < nt.Sizes.Length; i++)
            {
                var ti = nt.TypeIndex != null && i < nt.TypeIndex.Length ? nt.TypeIndex[i] : -1;
                m.Objects.Add(new MemSnapObject
                {
                    Index = i,
                    Name = nt.Names != null && i < nt.Names.Length ? nt.Names[i] : null,
                    NativeType = nt.TypeNames != null && ti >= 0 && ti < nt.TypeNames.Length ? nt.TypeNames[ti] : "<unknown type>",
                    Native = nt.Sizes[i],
                    InstanceId = nt.InstanceIds != null && i < nt.InstanceIds.Length ? nt.InstanceIds[i] : 0,
                    NativeRoot = nt.Roots.TryGetValue(i, out var root) ? root : null,
                    Persistent = nt.Persistent != null && i < nt.Persistent.Length ? nt.Persistent[i] : (bool?)null
                });
            }
        }

        private static void ExtractManaged(object cs, MemSnapModel m, NativeTables native)
        {
            var crawled = Get(cs, "CrawledData");
            if (crawled == null || (TryGet(crawled, "Crawled", out var c) && c is bool cb && !cb))
            {
                m.Warnings.Add("The managed heap was not crawled (snapshot taken without ManagedObjects?).");
                return;
            }
            var typeNames = Get(Get(cs, "TypeDescriptions"), "TypeDescriptionName") as string[] ?? new string[0];
            var objects = Get(crawled, "ManagedObjects");

            FieldInfo fSize = null, fType = null, fNative = null, fPtr = null;
            var sizes = new List<long>();
            var types = new List<int>();
            var natives = new List<long>();
            var ptrs = new List<ulong>();
            foreach (var mo in Enumerate(objects))
            {
                if (fSize == null)
                {
                    var t = mo.GetType();
                    fSize = t.GetField("Size", Inst);
                    fType = t.GetField("ITypeDescription", Inst);
                    fNative = t.GetField("NativeObjectIndex", Inst);
                    fPtr = t.GetField("PtrObject", Inst);
                    if (fSize == null || fType == null)
                        throw new MemorySnapshotException(ToolErrorCodes.NotSupported, "ManagedObjectInfo.Size / ITypeDescription not found in this package version.");
                }
                sizes.Add(ToLong(fSize.GetValue(mo)));
                types.Add((int)ToLong(fType.GetValue(mo)));
                natives.Add(fNative != null ? ToLong(fNative.GetValue(mo)) : -1);
                ptrs.Add(fPtr != null ? unchecked((ulong)ToLong(fPtr.GetValue(mo))) : 0);
            }

            string TypeName(int ti) => ti >= 0 && ti < typeNames.Length ? typeNames[ti] : "<unknown type>";
            var aggs = new Dictionary<int, MemSnapTypeAgg>();
            for (var i = 0; i < sizes.Count; i++)
            {
                if (!aggs.TryGetValue(types[i], out var agg)) aggs[types[i]] = agg = new MemSnapTypeAgg { Type = TypeName(types[i]) };
                agg.Count++;
                agg.Bytes += sizes[i];
            }
            m.ManagedCrawled = true;
            m.ManagedCount = sizes.Count;
            m.ManagedBytes = sizes.Sum();
            // Distinct type indices can share a name (generic instantiations across assemblies): merge by name.
            m.ManagedTypes = aggs.Values.GroupBy(a => a.Type, StringComparer.Ordinal)
                .Select(g => new MemSnapTypeAgg { Type = g.Key, Count = g.Sum(x => x.Count), Bytes = g.Sum(x => x.Bytes) }).ToList();
            foreach (var i in MemorySnapshotAnalysis.SelectManagedToKeep(sizes, types, MemorySnapshotAnalysis.KeepTopManaged, MemorySnapshotAnalysis.KeepTopManagedPerType))
            {
                var ni = natives[i];
                m.TopManaged.Add(new MemSnapManagedObject
                {
                    Index = i,
                    Type = TypeName(types[i]),
                    Size = sizes[i],
                    Address = ptrs[i],
                    NativeIndex = ni,
                    NativeName = ni >= 0 && native?.Names != null && ni < native.Names.Length ? native.Names[ni] : null
                });
            }
        }

        // ─── references ────────────────────────────────────────────

        /// <summary>Objects referencing the native/managed object <paramref name="kind"/>:<paramref name="index"/> in an open snapshot.</summary>
        internal static List<Dictionary<string, object>> References(object cs, string kind, long index, int limit, out int total)
        {
            total = 0;
            if (!Status.References)
                throw new MemorySnapshotException(ToolErrorCodes.NotSupported, "This Memory Profiler package version has no usable reference API (ObjectConnection.GetAllReferencingObjects).",
                    "Inspect references in Window > Analysis > Memory Profiler (select the object, References panel).");
            var sourceId = Enum.Parse(s_SourceId, kind == "managed" ? "ManagedObject" : "NativeObject");
            var source = s_SourceIndexCtor.Invoke(new[] { sourceId, (object)index });
            var p = s_GetReferencing.GetParameters();
            var list = (IList)Activator.CreateInstance(p[2].ParameterType);
            var args = new object[p.Length];
            args[0] = cs;
            args[1] = source;
            args[2] = list;
            for (var i = 3; i < p.Length; i++)
            {
                var dv = p[i].DefaultValue;
                args[i] = dv == null || dv == DBNull.Value ? (p[i].ParameterType.IsValueType ? Activator.CreateInstance(p[i].ParameterType) : null)
                    : p[i].ParameterType.IsEnum ? Enum.ToObject(p[i].ParameterType, dv) : dv;
            }
            s_GetReferencing.Invoke(null, args);

            total = list.Count;
            var rows = new List<Dictionary<string, object>>();
            foreach (var od in list)
            {
                if (rows.Count >= limit) break;
                rows.Add(DescribeReferrer(cs, od));
            }
            return rows;
        }

        /// <summary>
        /// One referrer. A reference held in a field / array element comes back
        /// as an ObjectData for that field (its source link is the TARGET), so
        /// the referrer is its displayObject — the owning object — and the
        /// field path is reported separately.
        /// </summary>
        private static Dictionary<string, object> DescribeReferrer(object cs, object od)
        {
            var row = new Dictionary<string, object>();
            var t = od.GetType();
            var owner = TryGet(od, "displayObject", out var disp) && disp != null ? disp : od;
            try
            {
                var link = t.GetMethod("GetSourceLink", Inst, null, new[] { s_CachedSnapshot }, null)?.Invoke(owner, new[] { cs });
                if (link != null)
                {
                    var id = Get(link, "Id")?.ToString();
                    var idx = ToLong(Get(link, "Index"));
                    switch (id)
                    {
                        case "None": break;
                        case "NativeObject": row["ref"] = "native:" + idx; break;
                        case "ManagedObject": row["ref"] = "managed:" + idx; break;
                        case "ManagedType": row["ref"] = "managedType:" + idx; row["root"] = "static field"; break;
                        case "GCHandleIndex": row["ref"] = "gcHandle:" + idx; row["root"] = "GC handle"; break;
                        default: row["ref"] = char.ToLowerInvariant(id[0]) + id.Substring(1) + ":" + idx; break;
                    }
                }
            }
            catch { }
            try
            {
                var name = (t.GetMethod("GenerateObjectName", Inst, null, new[] { s_CachedSnapshot }, null)?.Invoke(owner, new[] { cs }) as string)?.Trim();
                if (!string.IsNullOrEmpty(name)) row["name"] = name;
            }
            catch { }
            try { row["type"] = t.GetMethod("GenerateTypeName", Inst, null, new[] { s_CachedSnapshot, typeof(bool) }, null)?.Invoke(owner, new[] { cs, (object)false }); } catch { }
            try
            {
                // GetFieldName logs an error unless IsField() — ask first.
                if (t.GetMethod("IsField", Inst, null, Type.EmptyTypes, null)?.Invoke(od, null) is bool isField && isField)
                {
                    var field = t.GetMethod("GetFieldName", Inst, null, new[] { s_CachedSnapshot, typeof(bool) }, null)?.Invoke(od, new[] { cs, (object)false }) as string;
                    if (!string.IsNullOrEmpty(field)) row["field"] = field;
                }
                else if (t.GetMethod("IsArrayItem", Inst, null, Type.EmptyTypes, null)?.Invoke(od, null) is bool isItem && isItem)
                    row["field"] = TryGet(od, "Parent", out var parent) && TryGet(parent, "arrayIndex", out var ai) ? $"[{ToLong(ai)}]" : "[]";
            }
            catch { }
            if (TryGet(owner, "dataType", out var dt) && dt != null) row["kind"] = dt.ToString();
            return row;
        }

        // ─── session / live objects ────────────────────────────────

        private static MethodInfo s_GetLocalGuid;
        private static bool s_GuidProbed;

        /// <summary>This editor session's id as snapshots record it (null when the API is unavailable).</summary>
        internal static uint? CurrentSessionGuid()
        {
            if (!s_GuidProbed)
            {
                s_GuidProbed = true;
                try { s_GetLocalGuid = typeof(EditorGUIUtility).Assembly.GetType("UnityEditor.EditorConnectionInternal")?.GetMethod("GetLocalGuid", Stat, null, Type.EmptyTypes, null); }
                catch { }
            }
            if (s_GetLocalGuid == null) return null;
            try { return unchecked((uint)ToLong(s_GetLocalGuid.Invoke(null, null))); }
            catch { return null; }
        }

        /// <summary>
        /// Live object for a snapshot object of THIS session, verified by name
        /// and type (instance ids are reused after objects are destroyed, so an
        /// id alone could name a different object). Null when not alive.
        /// </summary>
        internal static UnityEngine.Object FindLive(MemSnapObject o)
        {
            if (o == null || o.InstanceId == 0) return null;
            var candidates = new List<long> { o.InstanceId };
            if (o.InstanceId < 0 && o.InstanceId >= int.MinValue) candidates.Add(unchecked((long)(uint)(int)o.InstanceId));
            foreach (var id in candidates)
            {
                UnityEngine.Object obj;
                try { obj = ToolRegistry.ObjectFromId(id); }
                catch { continue; }
                if (obj == null) continue;
                var snapName = o.Name ?? "";
                if (snapName == "<No Name>") snapName = "";
                if (!string.Equals(obj.name ?? "", snapName, StringComparison.Ordinal)) continue;
                if (!TypeMatches(obj.GetType(), o)) continue;
                return obj;
            }
            return null;
        }

        private static bool TypeMatches(Type t, MemSnapObject o)
        {
            if (!string.IsNullOrEmpty(o.ManagedType) && (t.FullName == o.ManagedType || t.Name == o.ManagedType)) return true;
            for (var x = t; x != null; x = x.BaseType)
                if (x.Name == o.NativeType) return true;
            return false;
        }

        // ─── model cache ───────────────────────────────────────────

        private sealed class CacheEntry
        {
            public MemSnapModel Model;
            public DateTime FileTimeUtc;
            public long FileBytes;
            public long LastUse;
        }

        private static readonly Dictionary<string, CacheEntry> s_Cache = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static long s_UseCounter;
        internal const int CacheSize = 4;

        internal static void ClearCache() => s_Cache.Clear();

        internal static MemSnapModel Cached(string fullPath)
        {
            if (!s_Cache.TryGetValue(fullPath, out var e)) return null;
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.LastWriteTimeUtc != e.FileTimeUtc || fi.Length != e.FileBytes)
            {
                s_Cache.Remove(fullPath);
                return null;
            }
            e.LastUse = ++s_UseCounter;
            return e.Model;
        }

        internal static void Remember(string fullPath, MemSnapModel model)
        {
            s_Cache[fullPath] = new CacheEntry { Model = model, FileTimeUtc = model.FileTimeUtc, FileBytes = model.FileBytes, LastUse = ++s_UseCounter };
            while (s_Cache.Count > CacheSize)
                s_Cache.Remove(s_Cache.OrderBy(kv => kv.Value.LastUse).First().Key);
        }

        /// <summary>Loads (or returns the cached) model of a snapshot file. <paramref name="keepOpen"/> hands back the open CachedSnapshot (caller closes it).</summary>
        internal static async Task<(MemSnapModel model, object open)> LoadAsync(string fullPath, string displayPath, int timeoutSeconds, bool keepOpen)
        {
            if (!keepOpen)
            {
                var hit = Cached(fullPath);
                if (hit != null) return (hit, null);
            }
            var fi = new FileInfo(fullPath);
            var sw = Stopwatch.StartNew();
            var cs = await OpenAsync(fullPath, displayPath, timeoutSeconds);
            try
            {
                var model = Cached(fullPath);
                if (model == null)
                {
                    McpProgress.Report("analyze_memory", $"extracting {displayPath}");
                    model = Extract(cs, displayPath);
                    model.FileTimeUtc = fi.LastWriteTimeUtc;
                    model.FileBytes = fi.Length;
                    model.LoadMs = sw.ElapsedMilliseconds;
                    Remember(fullPath, model);
                }
                if (keepOpen) return (model, cs);
                Close(cs);
                return (model, null);
            }
            catch
            {
                Close(cs);
                throw;
            }
        }

        // ─── kept-open snapshot (references) ───────────────────────

        // references needs the full CachedSnapshot. Following a chain of
        // referrers means several calls on one file, so the last one stays open
        // for KeepOpenSeconds of idle time (then, on another file, a script
        // reload or quit, it is disposed).
        internal const int KeepOpenSeconds = 120;
        private static object s_Kept;
        private static string s_KeptPath;
        private static DateTime s_KeptFileTime;
        private static long s_KeptFileBytes;
        private static DateTime s_KeptLastUse;

        internal static bool HasKeptOpen => s_Kept != null;

        internal static void ReleaseKeptOpen()
        {
            var cs = s_Kept;
            s_Kept = null;
            s_KeptPath = null;
            if (cs != null) Close(cs);
        }

        private static void ReleaseIdleKeptOpen()
        {
            if (s_Kept != null && (DateTime.UtcNow - s_KeptLastUse).TotalSeconds > KeepOpenSeconds) ReleaseKeptOpen();
        }

        /// <summary>Model + open CachedSnapshot for references. The bridge owns the snapshot — callers must NOT close it or hold it across an await.</summary>
        internal static async Task<(MemSnapModel model, object open)> LoadForReferencesAsync(string fullPath, string displayPath, int timeoutSeconds)
        {
            var fi = new FileInfo(fullPath);
            if (s_Kept != null && string.Equals(s_KeptPath, fullPath, StringComparison.OrdinalIgnoreCase) && fi.LastWriteTimeUtc == s_KeptFileTime && fi.Length == s_KeptFileBytes)
            {
                s_KeptLastUse = DateTime.UtcNow;
                var model = Cached(fullPath);
                if (model == null)
                {
                    model = Extract(s_Kept, displayPath);
                    model.FileTimeUtc = fi.LastWriteTimeUtc;
                    model.FileBytes = fi.Length;
                    Remember(fullPath, model);
                }
                return (model, s_Kept);
            }
            ReleaseKeptOpen();
            var (m, cs) = await LoadAsync(fullPath, displayPath, timeoutSeconds, true);
            ReleaseKeptOpen(); // another call may have kept one while this one loaded
            s_Kept = cs;
            s_KeptPath = fullPath;
            s_KeptFileTime = fi.LastWriteTimeUtc;
            s_KeptFileBytes = fi.Length;
            s_KeptLastUse = DateTime.UtcNow;
            return (m, cs);
        }
    }
}

#endif
