#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public sealed class MissionTraceTests
    {
        private static List<object> Entries(Map export) => (List<object>)export["entries"];

        [Test]
        public void WindowEvictsByCountAndTickAndReportsCoverage()
        {
            var trace = new MissionTrace("battery", 21, maxTicks: 3, maxEntries: 2);
            Assert.IsTrue(trace.Record(1, "input", "use"));
            Assert.IsTrue(trace.Record(1, "event", "pickup"));
            Assert.IsTrue(trace.Record(2, "state", "inventory"));
            var snapshot = trace.Export();
            Assert.AreEqual(1L, snapshot["dropped"]);
            Assert.AreEqual(1L, snapshot["droppedThroughTick"]);
            Assert.AreEqual(2, Entries(snapshot).Count);
            Assert.AreEqual(2L, ((Map)Entries(snapshot)[0])["sequence"]);

            Assert.IsTrue(trace.Record(5, "frame", "restore", new Dictionary<string, string> { ["ref"] = "run/frame-5.png" }));
            snapshot = trace.Export();
            Assert.AreEqual(3L, snapshot["dropped"]);
            Assert.AreEqual(2L, snapshot["droppedThroughTick"]);
            Assert.AreEqual(5L, ((Map)Entries(snapshot)[0])["tick"]);
        }

        [Test]
        public void WindowBoundsBytesAndRejectsOversizeOrOutOfOrderRecords()
        {
            var trace = new MissionTrace("battery", 0);
            var fields = new Dictionary<string, string> { ["value"] = new string('"', 256) };
            for (int tick = 0; tick < 40; tick++) Assert.IsTrue(trace.Record(tick, "state", "inventory", fields));
            Assert.Greater((long)trace.Export()["dropped"], 0L);
            Assert.Less(System.Text.Encoding.UTF8.GetByteCount(MiniJSON.Serialize(trace.Export())), 64 * 1024);
            Assert.IsFalse(trace.Record(1, "event", "past"));
            Assert.IsFalse(trace.Record(40, "unknown", "bad"));
            fields["extra"] = fields["value"];
            Assert.IsFalse(trace.Record(40, "state", "oversize", fields));
            Assert.AreEqual(3L, trace.Export()["rejected"]);
            Assert.IsTrue(trace.Record(40, "checkpoint", "restored"));
        }

        [Test]
        public void ExportAndInputMapsCannotMutateTheRecorder()
        {
            var trace = new MissionTrace("battery", 0);
            var input = new Dictionary<string, string> { ["battery"] = "carried" };
            Assert.IsTrue(trace.Record(0, "state", "inventory", input));
            input["battery"] = "missing";
            var first = Entries(trace.Export());
            var fields = (Map)((Map)first[0])["fields"];
            Assert.AreEqual("carried", fields["battery"]);
            fields["battery"] = "missing";
            first.Clear();
            Assert.AreEqual("carried", ((Map)((Map)Entries(trace.Export())[0])["fields"])["battery"]);
        }
    }
}
#endif
