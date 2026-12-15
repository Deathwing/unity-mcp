#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class TraceWriteTests
    {
        private sealed class Model
        {
            public int Points, Other;
            public static int Total;
            public void Direct(int value) => Points = value;
            public static void SetTotal(int value) => Total = value;
            public void ViaRef() => Increment(ref Points);
            private static void Increment(ref int value) => value++;
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Probed(int value) => TraceWrite.Set(this, nameof(Points), ref Points, value);
        }

        private sealed class ExternalWriter
        {
            public void Run(Model m) => m.Points = 12;
        }

        private static Map Call(params (string, object)[] args) =>
            (Map)TraceWriteTools.Trace(args.ToDictionary(x => x.Item1, x => x.Item2));

        [Test]
        public void CapturesTransientAndRepeatedAssignmentsWithTheirActualCaller()
        {
            var m = new Model();
            var started = Call(("action", "start"), ("member", "Points"), ("ownerType", typeof(Model).FullName), ("capacity", 3));
            Assert.IsFalse(started.ContainsKey("error"));
            string id = (string)started["traceId"];
            try
            {
                TraceWrite.Set(m, nameof(m.Other), ref m.Other, 11);
                m.Probed(5);
                m.Probed(0);
                m.Probed(0);
                m.Probed(17);
                var result = Call(("action", "read"), ("traceId", id), ("limit", 1));
                Assert.AreEqual("full", result["state"]);
                Assert.AreEqual(3, result["count"]);
                Assert.AreEqual(0, result["captureErrors"]);
                Assert.AreEqual(true, result["hasMore"]);
                var first = (Map)((List<object>)result["events"]).Single();
                Assert.AreEqual(0L, first["before"]);
                Assert.AreEqual(5L, first["after"]);
                Assert.AreEqual(Time.frameCount, first["frame"]);
                Assert.AreEqual("managedAssignment", first["evidence"]);
                var site = (Map)first["site"];
                Assert.AreEqual("Probed", site["member"]);
                StringAssert.EndsWith("TraceWriteTests.cs", (string)site["file"]);
                Assert.Greater((int)site["line"], 0);
                var top = (Map)((List<object>)first["stack"])[0];
                Assert.AreEqual("Probed", top["method"]);
                var tail = Call(("action", "read"), ("traceId", id), ("offset", 1));
                var rows = ((List<object>)tail["events"]).Cast<Map>().ToArray();
                Assert.AreEqual(5L, rows[0]["before"]);
                Assert.AreEqual(0L, rows[0]["after"]);
                Assert.AreEqual(rows[1]["before"], rows[1]["after"]);
                Assert.AreEqual(17, m.Points);
            }
            finally { Call(("action", "clear"), ("traceId", id)); }
        }

        [Test]
        public void SetterCapturesEffectiveValueAndUnreadableGetterPreservesAssignment()
        {
            var model = new Model();
            int reads = 0, writes = 0;
            Func<int> read = () => { reads++; return model.Points; };
            Action<int> write = v => { writes++; model.Points = Math.Min(7, v); };
            var id = Call(("action", "start"), ("member", "Score"), ("stackDepth", 0))["traceId"];
            try
            {
                TraceWrite.SetProperty(model, "Other", read, write, 3);
                Assert.AreEqual(0, reads);
                TraceWrite.SetProperty(model, "Score", read, write, 10);
                Assert.AreEqual(2, reads);
                TraceWrite.SetProperty<int>(model, "Score", () => throw new InvalidOperationException(), write, 2);
                Assert.AreEqual(3, writes);
                Assert.AreEqual(2, model.Points);
                var rows = ((List<object>)Call(("action", "read"), ("traceId", id))["events"]).Cast<Map>().ToArray();
                Assert.AreEqual(2, rows.Length);
                Assert.AreEqual("managedSetterCall", rows[0]["evidence"]);
                Assert.AreEqual(3L, rows[0]["before"]);
                Assert.AreEqual(7L, rows[0]["after"]);
                Assert.AreEqual(typeof(InvalidOperationException).FullName, ((Map)rows[1]["after"])["getterError"]);
            }
            finally { Call(("action", "clear"), ("traceId", id)); }
        }

        [Test]
        public void WorkerWritesCarryThreadAndSourceWhileUnityFrameIsUnavailable()
        {
            var m = new Model();
            var id = Call(("action", "start"), ("member", "Points"), ("stackDepth", 0))["traceId"];
            try
            {
                var worker = new Thread(() => m.Probed(42));
                worker.Start();
                Assert.IsTrue(worker.Join(5000));
                Call(("action", "stop"), ("traceId", id));
                m.Probed(54);
                var read = Call(("action", "read"), ("traceId", id));
                Assert.AreEqual("stopped", read["state"]);
                var row = (Map)((List<object>)read["events"]).Single();
                Assert.AreEqual(worker.ManagedThreadId, row["threadId"]);
                Assert.IsNull(row["frame"]);
                Assert.IsEmpty((List<object>)row["stack"]);
                Assert.AreEqual(42L, row["after"]);
                Assert.AreEqual(54, m.Points);
            }
            finally { Call(("action", "clear"), ("traceId", id)); }
        }

        [Test]
        public void CompiledSitesResolveExactFieldAndDistinguishAddressFromStore()
        {
            var result = Call(("action", "sites"), ("ownerType", typeof(Model).FullName), ("member", "Points"));
            var rows = ((List<object>)result["sites"]).Cast<Map>().ToList();
            Assert.AreEqual("compiledCandidates", result["evidence"]);
            Assert.AreEqual(false, result["truncated"]);
            Assert.AreEqual(0, result["unreadableMethods"]);
            Assert.IsTrue(rows.Any(r => (string)r["opcode"] == "stfld" && ((string)r["method"]).Contains("Direct(")));
            Assert.IsTrue(rows.Any(r => (string)r["kind"] == "fieldAddress" && ((string)r["method"]).Contains("ViaRef(")));
            Assert.IsFalse(rows.Any(r => ((string)r["method"]).Contains("SetTotal(")));
            var external = Call(("action", "sites"), ("ownerType", typeof(Model).FullName), ("member", "Points"),
                ("writerType", typeof(ExternalWriter).FullName));
            Assert.AreEqual("stfld", ((Map)((List<object>)external["sites"]).Single())["opcode"]);
            var statics = TraceWriteSites.Inspect(typeof(Model), "Total", typeof(Model));
            Assert.IsTrue(((List<object>)statics["sites"]).Cast<Map>().Any(r => (string)r["opcode"] == "stsfld"));
        }

        [Test]
        public void UndoRecordsOnlyMatchingTargetAndPathAndReturnsOriginalModifications()
        {
            var a = new GameObject("trace-write-a");
            var b = new GameObject("trace-write-b");
            try
            {
                const string member = "m_LocalPosition.x";
                var session = new TraceWriteSession(member, typeof(Transform), a.transform, 20, 2, 60, true);
                var updates = new[] { Change(a.transform, member), Change(b.transform, member), Change(a.transform, "m_LocalPosition.y") };
                Assert.AreSame(updates, session.OnModifications(updates));
                var result = session.Result(0, 10);
                var row = (Map)((List<object>)result["events"]).Single();
                Assert.AreEqual("undoModification", row["evidence"]);
                Assert.AreEqual(ToolRegistry.GetObjectId(a.transform), ((Map)row["owner"])["instanceId"]);
                Assert.AreEqual("2", row["before"]);
                Assert.AreEqual("4", row["after"]);
                Assert.IsFalse(row.ContainsKey("stack"));
                Assert.IsTrue(row.ContainsKey("notificationFrame"));
            }
            finally { UnityEngine.Object.DestroyImmediate(a); UnityEngine.Object.DestroyImmediate(b); }
        }

        private static UndoPropertyModification Change(Transform t, string path) => new UndoPropertyModification
        {
            previousValue = new PropertyModification { target = t, propertyPath = path, value = "2" },
            currentValue = new PropertyModification { target = t, propertyPath = path, value = "4" }
        };

        [Test]
        public void StaleIdsCannotClearTracesAndInvalidBoundsDoNotStartOne()
        {
            Assert.AreEqual("INVALID_ARGS", Call(("action", "start"), ("member", "x"), ("capacity", 1.5))["code"]);
            Assert.AreEqual("INVALID_ARGS", Call(("action", "start"), ("member", "x"), ("durationSeconds", 0))["code"]);
            var id = Call(("action", "start"), ("member", "x"))["traceId"];
            try
            {
                Assert.AreEqual("INVALID_ARGS", Call(("action", "clear"), ("traceId", "other"))["code"]);
                Assert.AreEqual("INVALID_ARGS", Call(("action", "start"), ("member", "y"))["code"]);
                Assert.AreEqual("INVALID_ARGS", Call(("action", "read"), ("traceId", id), ("limit", 33))["code"]);
                Assert.AreEqual(id, Call(("action", "status"))["traceId"]);
            }
            finally { Call(("action", "clear"), ("traceId", id)); }
            Assert.AreEqual("idle", Call(("action", "status"))["state"]);
        }
    }
}
#endif
