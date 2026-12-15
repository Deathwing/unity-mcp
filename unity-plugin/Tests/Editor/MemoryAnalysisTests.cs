// MemoryAnalysisTests — analyze_memory: argument rules, the pure snapshot
// analysis on synthetic models (summary / by_type / top_objects / compare),
// the live_memory origin heuristic and a real live_memory read, the
// NOT_SUPPORTED path without com.unity.memoryprofiler, and — with the
// package — a real leak hunt: snapshot, allocate 8 known textures, snapshot,
// compare, references.

#if UNITY_EDITOR

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using UnityEditor;

using UnityEngine;
using UnityEngine.TestTools;

namespace UnityMCP.Tests
{
    public class MemoryAnalysisTests
    {
        private static Dictionary<string, object> A(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        private static string Code(object result)
        {
            Assert.IsTrue(ToolError.IsError(result, out var code), "expected an error, got: " + MiniJSON.Serialize(result));
            return code;
        }

        private static Dictionary<string, object> Ok(object result)
        {
            Assert.IsFalse(ToolError.IsError(result, out _), "unexpected error: " + MiniJSON.Serialize(result));
            return (Dictionary<string, object>)result;
        }

        private static List<Dictionary<string, object>> Rows(Dictionary<string, object> d, string key) =>
            ((List<object>)d[key]).Cast<Dictionary<string, object>>().ToList();

        // ─── validation ────────────────────────────────────────────

        [Test]
        public void Validation()
        {
            Assert.IsEmpty(MemoryAnalysisTools.ValidateArgs("summary", A()));
            Assert.IsEmpty(MemoryAnalysisTools.ValidateArgs("compare", A()), "a/b default to previous/latest");
            StringAssert.Contains("did you mean 'summary'", MemoryAnalysisTools.ValidateArgs("sumary", A()).Single());
            StringAssert.Contains("'object' is required", MemoryAnalysisTools.ValidateArgs("references", A()).Single());
            Assert.IsEmpty(MemoryAnalysisTools.ValidateArgs("references", A("object", "native:12")));
            Assert.IsNotEmpty(MemoryAnalysisTools.ValidateArgs("top_objects", A("kind", "gpu")));
            Assert.IsNotEmpty(MemoryAnalysisTools.ValidateArgs("top_objects", A("limit", 0.0)));
            Assert.IsNotEmpty(MemoryAnalysisTools.ValidateArgs("top_objects", A("limit", 501.0)));
            Assert.IsNotEmpty(MemoryAnalysisTools.ValidateArgs("live_memory", A("category", "assetz")));
            Assert.IsEmpty(MemoryAnalysisTools.ValidateArgs("live_memory", A("category", "runtime", "type", "Texture")));
            Assert.IsNotEmpty(MemoryAnalysisTools.ValidateArgs("compare", A("a", "x.snap", "b", "X.snap")));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("analyze_memory", A("action", "references"))));
            Assert.AreEqual(ToolErrorCodes.InvalidArgs, Code(ToolRegistry.Execute("analyze_memory", A("action", "top_objects", "kind", "everything"))));
        }

        [Test]
        public void ParseRef()
        {
            Assert.IsTrue(MemorySnapshotAnalysis.TryParseRef("native:42", out var k, out var i));
            Assert.AreEqual("native", k);
            Assert.AreEqual(42, i);
            Assert.IsTrue(MemorySnapshotAnalysis.TryParseRef(" Managed : 7 ", out k, out i));
            Assert.AreEqual("managed", k);
            Assert.AreEqual(7, i);
            Assert.IsFalse(MemorySnapshotAnalysis.TryParseRef("native:-1", out _, out _));
            Assert.IsFalse(MemorySnapshotAnalysis.TryParseRef("gpu:3", out _, out _));
            Assert.IsFalse(MemorySnapshotAnalysis.TryParseRef("12345", out _, out _));
            Assert.IsFalse(MemorySnapshotAnalysis.TryParseRef("", out _, out _));
        }

        [Test]
        public void InstanceIdNormalisation()
        {
            Assert.AreEqual(1234, MemoryProfilerBridge.NormalizeRawId(1234UL));
            Assert.AreEqual(-5, MemoryProfilerBridge.NormalizeRawId(unchecked((ulong)(uint)-5)), "low 4 bytes hold a signed InstanceID");
            Assert.AreEqual(unchecked((long)0x1_0000_0002UL), MemoryProfilerBridge.NormalizeRawId(0x1_0000_0002UL), "8-byte ids are kept");
            Assert.AreEqual(-5, MemoryProfilerBridge.IdToLong(-5));
            Assert.AreEqual(-5, MemoryProfilerBridge.IdToLong(unchecked((uint)-5)));
        }

        [Test]
        public void DescribeRoot()
        {
            Assert.AreEqual("static field Leaker.s_Textures", MemoryAnalysisTools.DescribeRoot(A("root", "static field", "type", "Type Leaker", "field", "s_Textures")));
            Assert.AreEqual("GC handle (System.Object)", MemoryAnalysisTools.DescribeRoot(A("root", "GC handle", "type", "System.Object")));
        }

        [Test]
        public void SelectManagedToKeep_TopOverallPlusPerType()
        {
            var sizes = new long[] { 10, 500, 20, 400, 30, 300, 1, 2 };
            var types = new[] { 0, 1, 0, 1, 0, 1, 2, 2 };
            var keep = MemorySnapshotAnalysis.SelectManagedToKeep(sizes, types, 2, 1);
            // top 2 overall: 500 (t1), 400 (t1); then the largest of t0 (30) and t2 (2).
            CollectionAssert.AreEqual(new[] { 1, 3, 4, 7 }, keep);
        }

        // ─── pure analysis on synthetic models ─────────────────────

        private static MemSnapModel Model(string path, uint session, params MemSnapObject[] objects)
        {
            var m = new MemSnapModel { Path = path, SessionGuid = session, FileTimeUtc = DateTime.UtcNow };
            m.Meta["productName"] = "Test";
            m.Objects = objects.ToList();
            m.Sections.Add(new MemSnapSection
            {
                Key = "allocated",
                Title = "Allocated Memory Distribution",
                Total = 1000,
                Rows = new List<MemSnapRow>
                {
                    new MemSnapRow { Name = "Native", Committed = 600 },
                    new MemSnapRow { Name = "Managed", Committed = 300 },
                    new MemSnapRow { Name = "Graphics (Estimated)", Committed = 100, ResidentUnavailable = true }
                }
            });
            m.ManagedCrawled = true;
            m.ManagedTypes = new List<MemSnapTypeAgg>
            {
                new MemSnapTypeAgg { Type = "System.String", Count = 100, Bytes = 5000 },
                new MemSnapTypeAgg { Type = "System.Byte[]", Count = 2, Bytes = 9000 }
            };
            m.ManagedCount = 102;
            m.ManagedBytes = 14000;
            m.TopManaged = new List<MemSnapManagedObject>
            {
                new MemSnapManagedObject { Index = 0, Type = "System.Byte[]", Size = 8000, Address = 0x1000 },
                new MemSnapManagedObject { Index = 1, Type = "UnityEngine.Texture2D", Size = 40, NativeIndex = 0, NativeName = "Tex0" },
                new MemSnapManagedObject { Index = 2, Type = "System.String", Size = 200 }
            };
            return m;
        }

        private static MemSnapObject Obj(long index, long id, string name, string type, long native, long gpu = 0, string managedType = null, long managed = 0) =>
            new MemSnapObject { Index = index, InstanceId = id, Name = name, NativeType = type, ManagedType = managedType, Native = native, Gpu = gpu, Managed = managed };

        [Test]
        public void Summary_ByType_TopObjects()
        {
            var m = Model("MemoryCaptures/a.snap", 7,
                Obj(0, 10, "Tex0", "Texture2D", 1000, 1000),
                Obj(1, 11, "Tex1", "Texture2D", 500),
                Obj(2, 12, "Mesh0", "Mesh", 800),
                Obj(3, 13, "Enemy", "MonoBehaviour", 100, 0, "MyGame.Enemy", 60),
                Obj(4, 14, "Enemy", "MonoBehaviour", 100, 0, "MyGame.Enemy", 60));

            var s = MemorySnapshotAnalysis.Summary(m);
            Assert.AreEqual(1000L, s["totalAllocatedBytes"]);
            var section = (Dictionary<string, object>)((List<object>)s["sections"])[0];
            Assert.AreEqual(60.0, Rows(section, "rows")[0]["pct"]);
            var uo = (Dictionary<string, object>)s["unityObjects"];
            Assert.AreEqual(5, uo["count"]);
            Assert.AreEqual("Texture2D", Rows(uo, "topTypes")[0]["type"]);
            Assert.AreEqual("System.Byte[]", Rows((Dictionary<string, object>)s["managedObjects"], "topTypes")[0]["type"]);

            var bt = MemorySnapshotAnalysis.ByType(m, "all", null, 10);
            var types = Rows(bt, "unityObjectTypes");
            Assert.AreEqual("Texture2D", types[0]["type"]);
            Assert.AreEqual(2L, types[0]["count"]);
            Assert.AreEqual(2500L, types[0]["bytes"]);
            Assert.AreEqual(1000L, types[0]["gpuBytes"]);
            var enemy = types.Single(t => (string)t["type"] == "MyGame.Enemy");
            Assert.AreEqual("MonoBehaviour", enemy["nativeType"]);
            Assert.AreEqual(320L, enemy["bytes"]);
            Assert.IsTrue(bt.ContainsKey("note"), "the overlap note is shown when both views are listed");
            var filtered = MemorySnapshotAnalysis.ByType(m, "native", "enemy", 10);
            Assert.AreEqual(1, Rows(filtered, "unityObjectTypes").Count);
            Assert.IsFalse(filtered.ContainsKey("managedTypes"));

            var top = MemorySnapshotAnalysis.TopObjects(m, "native", "texture", null, 1, o => new Dictionary<string, object> { { "instanceId", o.InstanceId.ToString() } });
            var rows = Rows(top, "unityObjects");
            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual("Tex0", rows[0]["name"]);
            Assert.AreEqual("native:0", rows[0]["ref"]);
            Assert.AreEqual(2000L, rows[0]["bytes"]);
            Assert.AreEqual("10", ((Dictionary<string, object>)rows[0]["object"])["instanceId"]);
            Assert.AreEqual(2, top["unityObjectMatches"]);

            var all = MemorySnapshotAnalysis.TopObjects(m, "all", null, null, 10, null);
            var managed = Rows(all, "managedObjects");
            Assert.IsFalse(managed.Any(r => r.ContainsKey("nativeRef")), "kind:all leaves managed shells to the Unity object rows");
            Assert.AreEqual("System.Byte[]", managed[0]["type"]);
            var managedOnly = MemorySnapshotAnalysis.TopObjects(m, "managed", "Texture2D", null, 10, null);
            Assert.AreEqual("native:0", Rows(managedOnly, "managedObjects").Single()["nativeRef"]);
        }

        [Test]
        public void Compare_SameSession_ListsNewRemovedResized()
        {
            var a = Model("a.snap", 7, Obj(0, 10, "Tex0", "Texture2D", 1000), Obj(1, 11, "Old", "Mesh", 300), Obj(2, 12, "Grow", "Mesh", 1000), Obj(3, 13, "Jitter", "Mesh", 5000));
            var b = Model("b.snap", 7, Obj(0, 10, "Tex0", "Texture2D", 1000), Obj(1, 12, "Grow", "Mesh", 10000), Obj(4, 13, "Jitter", "Mesh", 5100),
                Obj(2, 20, "Leak0", "Texture2D", 4000, 4000), Obj(3, 21, "Leak1", "Texture2D", 4000, 4000));
            b.ManagedTypes[0] = new MemSnapTypeAgg { Type = "System.String", Count = 150, Bytes = 7000 };
            b.ManagedCount = 152;
            b.ManagedBytes = 16000;
            b.Sections[0].Total = 1600;
            b.Sections[0].Rows[0].Committed = 1200;

            var d = MemorySnapshotAnalysis.Compare(a, b, null, 10, null);
            Assert.AreEqual(true, d["sameSession"]);
            var tex = Rows(d, "unityObjectTypes")[0];
            Assert.AreEqual("Texture2D", tex["type"]);
            Assert.AreEqual(2L, tex["deltaCount"]);
            Assert.AreEqual(16000L, tex["deltaBytes"]);
            Assert.AreEqual(8000L, tex["deltaGpuBytes"]);
            var mesh = Rows(d, "unityObjectTypes")[1];
            Assert.AreEqual(-1L, mesh["deltaCount"]);
            Assert.AreEqual(8800L, mesh["deltaBytes"], "Old (300) removed, Grow +9000, Jitter +100");

            Assert.AreEqual(2, d["newObjectCount"]);
            Assert.AreEqual(16000L, d["newObjectBytes"]);
            CollectionAssert.AreEquivalent(new[] { "Leak0", "Leak1" }, Rows(d, "newObjects").Select(r => (string)r["name"]));
            Assert.AreEqual("Old", Rows(d, "removedObjects").Single()["name"]);
            var resized = Rows(d, "resizedObjects").Single();
            Assert.AreEqual("Grow", resized["name"]);
            Assert.AreEqual(9000L, resized["deltaBytes"]);
            Assert.IsFalse(Rows(d, "resizedObjects").Any(r => (string)r["name"] == "Jitter"), "changes below MinResizeBytes are noise");

            var section = (Dictionary<string, object>)((List<object>)d["sections"])[0];
            Assert.AreEqual(600L, section["deltaBytes"]);
            Assert.AreEqual(600L, Rows(section, "rows").Single(r => (string)r["name"] == "Native")["deltaBytes"]);
            var str = Rows(d, "managedTypes").Single();
            Assert.AreEqual("System.String", str["type"]);
            Assert.AreEqual(50L, str["deltaCount"]);
            Assert.AreEqual(2000L, str["deltaBytes"]);

            var filtered = MemorySnapshotAnalysis.Compare(a, b, "Mesh", 10, null);
            Assert.AreEqual(0, filtered["newObjectCount"], "type filter applies to new objects");
            Assert.AreEqual(1, filtered["unityObjectTypesChanged"]);
        }

        [Test]
        public void Compare_DifferentSessions_OnlyTypeDeltas()
        {
            var a = Model("a.snap", 7, Obj(0, 10, "Tex0", "Texture2D", 1000));
            var b = Model("b.snap", 8, Obj(0, 10, "Tex0", "Texture2D", 1000), Obj(1, 11, "Tex1", "Texture2D", 1000));
            a.FileTimeUtc = DateTime.UtcNow.AddMinutes(5);
            var d = MemorySnapshotAnalysis.Compare(a, b, null, 10, null);
            Assert.AreEqual(false, d["sameSession"]);
            Assert.IsFalse(d.ContainsKey("newObjects"));
            Assert.IsTrue(d.ContainsKey("objectsNote"));
            Assert.IsTrue(d.ContainsKey("orderNote"), "a newer than b is flagged");
            Assert.AreEqual(1L, Rows(d, "unityObjectTypes")[0]["deltaCount"]);
        }

        // ─── live_memory ───────────────────────────────────────────

        [Test]
        public void LiveMemory_Classify()
        {
            Assert.AreEqual(LiveMemory.Assets, LiveMemory.Classify(true, "Assets/Tex.png", false, false, HideFlags.None, "UnityEngine.Texture2D", false));
            Assert.AreEqual(LiveMemory.Packages, LiveMemory.Classify(true, "Packages/com.x/Tex.png", false, false, HideFlags.None, "UnityEngine.Texture2D", false));
            Assert.AreEqual(LiveMemory.Builtin, LiveMemory.Classify(true, "Library/unity default resources", false, false, HideFlags.None, "UnityEngine.Font", false));
            Assert.AreEqual(LiveMemory.Builtin, LiveMemory.Classify(true, "Resources/unity_builtin_extra", false, false, HideFlags.None, "UnityEngine.Material", false));
            Assert.AreEqual(LiveMemory.Editor, LiveMemory.Classify(true, "Library/unity editor resources", false, false, HideFlags.None, "UnityEngine.Texture2D", false));
            Assert.AreEqual(LiveMemory.Scene, LiveMemory.Classify(false, null, true, false, HideFlags.None, "UnityEngine.GameObject", false));
            Assert.AreEqual(LiveMemory.Editor, LiveMemory.Classify(false, null, false, true, HideFlags.None, "UnityEngine.GameObject", false), "preview scenes are editor-owned");
            Assert.AreEqual(LiveMemory.Editor, LiveMemory.Classify(false, null, false, false, HideFlags.None, "UnityEditor.InspectorWindow", true));
            Assert.AreEqual(LiveMemory.Editor, LiveMemory.Classify(false, null, false, false, HideFlags.HideAndDontSave, "UnityEngine.Texture2D", false));
            Assert.AreEqual(LiveMemory.Runtime, LiveMemory.Classify(false, null, false, false, HideFlags.None, "UnityEngine.Texture2D", false));
            Assert.AreEqual(LiveMemory.Runtime, LiveMemory.Classify(false, null, false, false, HideFlags.DontSaveInBuild, "UnityEngine.Mesh", false));
        }

        [Test]
        public void LiveMemory_GroupsRuntimeAndSceneObjects()
        {
            var tex = new Texture2D(1024, 1024, TextureFormat.RGBA32, false) { name = "__McpLiveMemTex" };
            var go = new GameObject("__McpLiveMemGo");
            try
            {
                var d = Ok(ToolRegistry.Execute("analyze_memory", A("action", "live_memory", "type", "Texture2D", "category", "runtime", "limit", 500.0)));
                Assert.Greater((int)d["objects"], 0);
                var cats = Rows(d, "categories");
                CollectionAssert.AreEquivalent(LiveMemory.Categories, cats.Select(c => (string)c["category"]));
                Assert.Greater(cats.Sum(c => (long)c["bytes"]), 0L);
                var id = ToolRegistry.GetObjectId(tex);
                var row = Rows(d, "topObjects").FirstOrDefault(r => (string)((Dictionary<string, object>)r["object"])["instanceId"] == id);
                Assert.IsNotNull(row, "the runtime texture is listed");
                Assert.AreEqual("runtime", row["category"]);
                Assert.GreaterOrEqual((long)row["bytes"], 4L * 1024 * 1024, "1024² RGBA32 = 4 MB");
                Assert.AreEqual("Texture2D", Rows(d, "types")[0]["type"]);

                var scene = Ok(ToolRegistry.Execute("analyze_memory", A("action", "live_memory", "type", "GameObject", "category", "scene", "limit", 500.0)));
                Assert.IsTrue(Rows(scene, "topObjects").Any(r => (string)((Dictionary<string, object>)r["object"])["instanceId"] == ToolRegistry.GetObjectId(go)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(tex);
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // ─── package presence ──────────────────────────────────────

        [Test]
        public void WithoutPackage_SnapshotActionsAreNotSupported()
        {
            if (MemoryProfilerBridge.Status.AssemblyLoaded)
                Assert.Ignore("com.unity.memoryprofiler is installed in this project; the NOT_SUPPORTED path is covered by a project without it.");
            foreach (var action in new[] { "summary", "top_objects", "by_type", "compare" })
            {
                var r = (Dictionary<string, object>)ToolRegistry.Execute("analyze_memory", A("action", action));
                Assert.AreEqual(ToolErrorCodes.NotSupported, Code(r), action);
                StringAssert.Contains("manage_packages add", (string)r["suggestion"]);
            }
            Assert.AreEqual(ToolErrorCodes.NotSupported, Code(ToolRegistry.Execute("analyze_memory", A("action", "references", "object", "native:1"))));
            Ok(ToolRegistry.Execute("analyze_memory", A("action", "live_memory", "limit", 5.0)));
        }

        [Test]
        public void WithPackage_CoreBindingResolves()
        {
            var st = MemoryProfilerBridge.Status;
            if (!st.AssemblyLoaded) Assert.Ignore("com.unity.memoryprofiler is not installed.");
            Assert.IsTrue(st.Core, "core binding: " + string.Join(", ", st.Missing));
            Assert.IsTrue(st.Summary, "summary builders");
            Assert.IsTrue(st.UnityObjects, "Unity Objects builder");
            Assert.IsTrue(st.Managed, "managed heap");
            Assert.IsTrue(st.References, "references");
        }

        // ─── real snapshots (package) ──────────────────────────────

        private const string SnapA = "MemoryCaptures/__mcp_memtest_a.snap";
        private const string SnapB = "MemoryCaptures/__mcp_memtest_b.snap";
        private const string SnapCancel = "MemoryCaptures/__mcp_memtest_cancel.snap";
        private static readonly List<Texture2D> s_Leak = new List<Texture2D>();

        // com.unity.memoryprofiler 1.1.12 can log its own "[Assert] Page range is
        // outside of system region range" while building a snapshot's memory map
        // (a package issue, not ours). Tests that load snapshots tolerate exactly
        // that message: failing logs are ignored by the test runner while they run,
        // every error/assert/exception is recorded here instead, and TearDown fails
        // on anything else.
        internal const string KnownPackageAssert = "Page range is outside of system region range";
        private readonly List<string> m_UnexpectedLogs = new List<string>();
        private bool m_FilteringLogs;

        private void TolerateKnownPackageAssert()
        {
            if (m_FilteringLogs) return;
            m_FilteringLogs = true;
            Application.logMessageReceivedThreaded += OnLog;
            LogAssert.ignoreFailingMessages = true;
        }

        private void OnLog(string message, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Assert && type != LogType.Exception) return;
            if (IsToleratedLog(message)) return;
            lock (m_UnexpectedLogs) m_UnexpectedLogs.Add(type + ": " + message);
        }

        /// <summary>The package's own assert, or NUnit's control-flow exceptions (a failing / ignored test reports itself).</summary>
        internal static bool IsToleratedLog(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            if (message.IndexOf(KnownPackageAssert, StringComparison.Ordinal) >= 0) return true;
            foreach (var p in new[] { "AssertionException", "IgnoreException", "InconclusiveException", "SuccessException" })
                if (message.StartsWith(p, StringComparison.Ordinal)) return true;
            return false;
        }

        [TearDown]
        public void TearDown()
        {
            // Release whatever a test left open first: an open snapshot keeps its file locked.
            MemoryProfilerBridge.ReleaseKeptOpen();
            foreach (var t in s_Leak) if (t != null) UnityEngine.Object.DestroyImmediate(t);
            s_Leak.Clear();
            var undeletable = new List<string>();
            foreach (var p in new[] { SnapA, SnapB, SnapCancel })
            {
                var full = Path.Combine(ProfilerTools.ProjectRoot, p);
                try { if (File.Exists(full)) File.Delete(full); }
                catch (IOException e) { undeletable.Add(p + ": " + e.Message); }
            }
            MemoryProfilerBridge.ClearCache();

            if (!m_FilteringLogs) return;
            m_FilteringLogs = false;
            Application.logMessageReceivedThreaded -= OnLog;
            LogAssert.ignoreFailingMessages = false;
            List<string> unexpected;
            lock (m_UnexpectedLogs)
            {
                unexpected = m_UnexpectedLogs.ToList();
                m_UnexpectedLogs.Clear();
            }
            Assert.IsEmpty(undeletable, "snapshot files still locked (a snapshot was not released)");
            Assert.IsEmpty(unexpected, "unexpected errors were logged while loading snapshots");
        }

        [Test]
        public void KnownPackageAssert_IsTheOnlyToleratedLog()
        {
            Assert.IsTrue(IsToleratedLog("Page range is outside of system region range"));
            Assert.IsTrue(IsToleratedLog("[Assert] Page range is outside of system region range (0x1000)"));
            Assert.IsTrue(IsToleratedLog("AssertionException: expected 1"));
            Assert.IsFalse(IsToleratedLog("NullReferenceException: Object reference not set"));
            Assert.IsFalse(IsToleratedLog("[UnityMCP] Disposing a memory snapshot failed: x"));
            Assert.IsFalse(IsToleratedLog(""));
        }

        private static IEnumerator Run(object result, Action<Dictionary<string, object>> done, double timeoutSeconds = 600)
        {
            if (result is Task<object> task)
            {
                var sw = Stopwatch.StartNew();
                while (!task.IsCompleted && sw.Elapsed.TotalSeconds < timeoutSeconds) yield return null;
                Assert.IsTrue(task.IsCompleted, "the async call did not finish in time");
                done(task.Result as Dictionary<string, object>);
            }
            else done(result as Dictionary<string, object>);
        }

        [UnityTest]
        public IEnumerator Snapshots_SummaryTopByType_CompareFindsTheLeak_References()
        {
            if (!MemoryProfilerBridge.Status.AssemblyLoaded) Assert.Ignore("com.unity.memoryprofiler is not installed.");
            TolerateKnownPackageAssert();

            Dictionary<string, object> r = null;
            yield return Run(ToolRegistry.Execute("manage_profiler", A("action", "memory_snapshot", "path", SnapA, "overwrite", true)), x => r = x);
            Ok(r);

            // summary: plausible numbers, every Summary-view table
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "summary", "snapshot", SnapA)), x => r = x);
            var summary = Ok(r);
            Assert.AreEqual(false, summary["cached"]);
            Assert.Greater((long)summary["totalAllocatedBytes"], 50L * 1024 * 1024, "an editor allocates well over 50 MB");
            var keys = ((List<object>)summary["sections"]).Cast<Dictionary<string, object>>().Select(s => (string)s["key"]).ToList();
            CollectionAssert.IsSubsetOf(new[] { "allocated", "managedHeap", "unityObjects" }, keys);
            var allocated = ((List<object>)summary["sections"]).Cast<Dictionary<string, object>>().First(s => (string)s["key"] == "allocated");
            var rowNames = Rows(allocated, "rows").Select(x => (string)x["name"]).ToList();
            Assert.IsTrue(rowNames.Any(n => n.IndexOf("Native", StringComparison.OrdinalIgnoreCase) >= 0), string.Join(", ", rowNames));
            Assert.IsTrue(rowNames.Any(n => n.IndexOf("Managed", StringComparison.OrdinalIgnoreCase) >= 0), string.Join(", ", rowNames));
            var uo = (Dictionary<string, object>)summary["unityObjects"];
            Assert.Greater((int)uo["count"], 500);
            Assert.Greater((long)((Dictionary<string, object>)summary["managedObjects"])["count"], 1000L);

            // cached second read
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "by_type", "snapshot", SnapA, "limit", 500.0)), x => r = x);
            var byType = Ok(r);
            Assert.AreEqual(true, byType["cached"]);
            var t2d = Rows(byType, "unityObjectTypes").FirstOrDefault(t => (string)t["type"] == "Texture2D");
            Assert.IsNotNull(t2d, "Texture2D is a Unity object type of every editor");
            Assert.Greater((long)t2d["count"], 0L);
            Assert.IsTrue(Rows(byType, "managedTypes").Any(t => (string)t["type"] == "System.String"));

            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "top_objects", "snapshot", SnapA, "limit", 5.0)), x => r = x);
            var top = Rows(Ok(r), "unityObjects");
            Assert.AreEqual(5, top.Count);
            Assert.GreaterOrEqual((long)top[0]["bytes"], (long)top[4]["bytes"], "sorted largest first");

            // allocate a known amount: 8 × 1024² RGBA32 = 32 MB of pixel data (+ GPU copies)
            for (var i = 0; i < 8; i++)
            {
                var t = new Texture2D(1024, 1024, TextureFormat.RGBA32, false) { name = "__McpLeak" + i };
                t.Apply(false, false);
                s_Leak.Add(t);
            }
            yield return null;
            yield return Run(ToolRegistry.Execute("manage_profiler", A("action", "memory_snapshot", "path", SnapB, "overwrite", true)), x => r = x);
            Ok(r);

            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "compare", "a", SnapA, "b", SnapB, "limit", 50.0)), x => r = x);
            var cmp = Ok(r);
            Assert.AreEqual(true, cmp["sameSession"]);
            Assert.IsNotEmpty((List<object>)cmp["sections"]);
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "compare", "a", SnapA, "b", SnapB, "type", "Texture2D", "limit", 50.0)), x => r = x);
            var cmpTex = Ok(r);
            const long pixelBytes = 8L * 1024 * 1024 * 4;
            var texRow = Rows(cmpTex, "unityObjectTypes").FirstOrDefault(t => (string)t["type"] == "Texture2D");
            Assert.IsNotNull(texRow, "Texture2D changed");
            // The editor creates/frees its own textures between the snapshots too: the net
            // type delta is new − removed, and the leak is what the new objects add.
            Assert.AreEqual((long)(int)cmpTex["newObjectCount"] - (int)cmpTex["removedObjectCount"], (long)texRow["deltaCount"], "type delta = new − removed");
            Assert.GreaterOrEqual((int)cmpTex["newObjectCount"], 8);
            Assert.GreaterOrEqual((long)texRow["deltaBytes"], pixelBytes * 9 / 10 - (long)cmpTex["removedObjectBytes"], "Texture2D grew by at least the allocated pixel data, net of removed textures");
            var leaks = Rows(cmpTex, "newObjects").Where(o => ((string)o["name"]).StartsWith("__McpLeak", StringComparison.Ordinal)).ToList();
            Assert.AreEqual(8, leaks.Count, "all 8 textures are new objects");
            Assert.That(leaks.Sum(o => (long)o["bytes"]), Is.InRange(pixelBytes, pixelBytes * 5 / 2), "the 8 new textures hold their 32 MB of pixels (+ GPU copies)");
            foreach (var leak in leaks)
            {
                Assert.That((long)leak["bytes"], Is.InRange(4L * 1024 * 1024, 4L * 4 * 1024 * 1024));
                Assert.IsTrue(leak.ContainsKey("object"), "same-session snapshots carry live handles");
            }
            var liveId = ToolRegistry.GetObjectId(s_Leak[3]);
            Assert.IsTrue(leaks.Any(o => (string)((Dictionary<string, object>)o["object"])["instanceId"] == liveId), "the handle names the live texture");

            // top_objects with filters on b
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "top_objects", "snapshot", SnapB, "type", "Texture2D", "name", "__McpLeak", "limit", 20.0)), x => r = x);
            var leakTop = Ok(r);
            Assert.AreEqual(8, Rows(leakTop, "unityObjects").Count);

            // references: the textures are held by the static list (managed)
            var leakRef = (string)leaks[0]["ref"];
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "references", "snapshot", SnapB, "object", leakRef)), x => r = x);
            var refs = Ok(r);
            Assert.AreEqual(leakRef, ((Dictionary<string, object>)refs["target"])["ref"]);
            Assert.GreaterOrEqual((int)refs["total"], 1, "the List<Texture2D> holding it is a referrer: " + MiniJSON.Serialize(refs));

            // follow the chain: Texture2D[] (array element) → List<Texture2D>._items → static field s_Leak (a root)
            var hop = refs;
            string root = null;
            for (var i = 0; i < 5; i++)
            {
                if (hop.TryGetValue("roots", out var rs))
                {
                    root = string.Join(" | ", ((List<object>)rs).Cast<string>());
                    break;
                }
                var referrer = Rows(hop, "referencedBy").FirstOrDefault(x => x.TryGetValue("ref", out var rf) && ((string)rf).StartsWith("managed:", StringComparison.Ordinal));
                Assert.IsNotNull(referrer, "a managed referrer at hop " + i + ": " + MiniJSON.Serialize(hop));
                if (i == 0) StringAssert.EndsWith("[]", (string)referrer["type"], "the first referrer is the List's backing array (the owner, not the element)");
                yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "references", "snapshot", SnapB, "object", referrer["ref"])), x => r = x);
                hop = Ok(r);
            }
            Assert.IsNotNull(root, "the chain reaches a root");
            StringAssert.Contains("static field", root);
            StringAssert.Contains("s_Leak", root);

            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "retaining_paths", "snapshot", SnapB, "object", leakRef)), x => r = x);
            var retained = Ok(r);
            Assert.IsTrue(Rows(retained, "paths").Any(p => ((string)p["root"]).Contains("s_Leak")), MiniJSON.Serialize(retained));
            Assert.AreEqual(false, retained["truncated"]);

            // the same object via its live handle
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "references", "snapshot", SnapB, "object", liveId)), x => r = x);
            Assert.AreEqual("native:", ((string)((Dictionary<string, object>)Ok(r)["target"])["ref"]).Substring(0, 7));

            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "references", "snapshot", SnapB, "object", "native:999999999")), x => r = x);
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, Code(r));

            // Repeat the same cycle with explicit release. Compare the named
            // objects, since the Editor also creates unrelated textures.
            MemoryProfilerBridge.ReleaseKeptOpen();
            foreach (var t in s_Leak) UnityEngine.Object.DestroyImmediate(t);
            s_Leak.Clear();
            for (var i = 0; i < 8; i++)
            {
                var menu = new Texture2D(1024, 1024, TextureFormat.RGBA32, false) { name = "__McpLeak" + i };
                menu.Apply(false, false);
                UnityEngine.Object.DestroyImmediate(menu);
            }
            yield return null;
            yield return Run(ToolRegistry.Execute("manage_profiler", A("action", "memory_snapshot", "path", SnapA, "overwrite", true)), x => r = x);
            Ok(r);
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "top_objects", "snapshot", SnapA, "type", "Texture2D", "name", "__McpLeak")), x => r = x);
            Assert.AreEqual(0, Rows(Ok(r), "unityObjects").Count);
            yield return Run(ToolRegistry.Execute("analyze_memory", A("action", "summary", "snapshot", "MemoryCaptures/__no_such.snap")), x => r = x);
            Assert.AreEqual(ToolErrorCodes.ObjectNotFound, Code(r));
        }

        /// <summary>
        /// A load cancelled (or timed out) mid-crawl must release the partial
        /// snapshot and its file: the package's own Dispose throws there
        /// (RootAndImpactInfo does not exist yet) and used to leak the native
        /// caches and keep the .snap file open.
        /// </summary>
        [UnityTest]
        public IEnumerator Snapshots_LoadAbortedMidCrawl_ReleasesSnapshotAndFile()
        {
            if (!MemoryProfilerBridge.Status.AssemblyLoaded) Assert.Ignore("com.unity.memoryprofiler is not installed.");
            if (!MemoryProfilerBridge.Status.Core) Assert.Ignore("this com.unity.memoryprofiler version cannot be read: " + string.Join(", ", MemoryProfilerBridge.Status.Missing));
            TolerateKnownPackageAssert();

            Dictionary<string, object> r = null;
            yield return Run(ToolRegistry.Execute("manage_profiler", A("action", "memory_snapshot", "path", SnapCancel, "overwrite", true)), x => r = x);
            Ok(r);
            var full = Path.Combine(ProfilerTools.ProjectRoot, SnapCancel);
            var copy = full + ".bytes";

            var disposeWarnings = new List<string>();
            Application.LogCallback onLog = (m, s, t) =>
            {
                if (m != null && m.IndexOf("Disposing a memory snapshot failed", StringComparison.Ordinal) >= 0) lock (disposeWarnings) disposeWarnings.Add(m);
            };
            Application.logMessageReceivedThreaded += onLog;
            try
            {
                var openBefore = MemoryProfilerBridge.OpenCount;
                foreach (var mode in new[] { "cancel", "timeout" })
                {
                    File.Copy(full, copy, true);
                    Task<object> task;
                    if (mode == "cancel")
                    {
                        // Cancelled right after the load started: the first crawl step runs, then the cancel is seen.
                        var cts = new System.Threading.CancellationTokenSource();
                        cts.Cancel();
                        using (McpCancellation.Enter("memtest-cancel", cts))
                            task = MemoryProfilerBridge.OpenAsync(copy, "cancel-test", 600);
                    }
                    else
                    {
                        // A zero timeout expires after the first post-processing step (mid-crawl).
                        task = MemoryProfilerBridge.OpenAsync(copy, "timeout-test", 0);
                    }
                    var sw = Stopwatch.StartNew();
                    while (!task.IsCompleted && sw.Elapsed.TotalSeconds < 120) yield return null;
                    Assert.IsTrue(task.IsCompleted, mode + ": the aborted load did not finish");
                    Assert.IsTrue(task.IsFaulted || task.IsCanceled, mode + ": the load was expected to abort");
                    var ex = task.Exception?.GetBaseException();
                    if (mode == "cancel") Assert.IsTrue(task.IsCanceled || ex is OperationCanceledException, "cancel surfaces as OperationCanceledException, got " + ex);
                    else Assert.IsInstanceOf<TimeoutException>(ex, "timeout surfaces as TimeoutException");

                    Assert.AreEqual(openBefore, MemoryProfilerBridge.OpenCount, mode + ": the partial snapshot is no longer tracked as open");
                    lock (disposeWarnings) Assert.IsEmpty(disposeWarnings, mode + ": disposing the partial snapshot failed");
                    // The file reader was closed: the file can be deleted (Windows refuses while a handle is open).
                    Assert.DoesNotThrow(() => File.Delete(copy), mode + ": the snapshot file is still open");
                    Assert.IsFalse(File.Exists(copy));
                }
            }
            finally
            {
                Application.logMessageReceivedThreaded -= onLog;
                try { if (File.Exists(copy)) File.Delete(copy); } catch { }
            }
        }
    }
}

#endif
