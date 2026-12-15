using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class FlightRecorderTests
    {
        static List<Map> Rows(Map response) => (List<Map>)response["events"];

        [Test]
        public void DiskSnapshotSurvivesWindowEvictionAndClearsOnRequest()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "flight-test-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            var w = new FlightWindow(1000, 0);
            var path = System.IO.Path.Combine(dir, "unity-mcp-flight." + w.Id + ".json");
            var spool = new FlightSpool(dir, w.Id, new string('b', 64), 100, "test", "guest");
            try
            {
                w.Append(1, 1, "marker", "first", 5);
                spool.Capture(w, 1);
                w.Advance(2000);
                Assert.IsTrue(System.Threading.SpinWait.SpinUntil(() => !(bool)spool.Status()["writing"], 5000));
                StringAssert.Contains("first", System.IO.File.ReadAllText(path));
                w.Append(2001, 2, "marker", "last", 4);
                w.Stop(2002, 2);
                spool.Capture(w, 2002);
                Assert.IsTrue(System.Threading.SpinWait.SpinUntil(() => !(bool)spool.Status()["writing"], 5000));
                Assert.IsNull(spool.Status()["error"]);
                var latest = System.IO.File.ReadAllText(path);
                StringAssert.Contains("frozen", latest);
                StringAssert.Contains("\"last\"", latest);
                StringAssert.DoesNotContain("\"first\"", latest);
                Assert.AreEqual(3L, spool.Status()["savedThrough"]);
            }
            finally { spool.Clear(); }
            Assert.IsFalse(System.IO.File.Exists(path));
            System.IO.Directory.Delete(dir);
        }

        [Test]
        public void TriggerPinsThePreWindowAndFreezesAtThePostBoundary()
        {
            var w = new FlightWindow(1000, 100);
            w.Append(0, 0, "marker", "old", 3);
            w.Append(1, 1, "marker", "boundary", 8);
            w.Trigger(1001, 12, "first");
            w.Trigger(1010, 13, "second");
            w.Append(1100, 18, "sample", null, 4);
            Assert.AreEqual(0, w.Append(1101, 19, "sample", null, 4));
            var page = w.Read(0,16);
            CollectionAssert.AreEqual(new object[] {"boundary","first",null},Rows(page).Select(r=>r["data"]));
            Assert.AreEqual("frozen", page["state"]);
            Assert.AreEqual(1,page["expired"]);
            Assert.AreEqual(0,page["evicted"]);
            Assert.AreEqual(1,page["missed"]);
            Assert.AreEqual("first",page["trigger"]);
        }

        [Test]
        public void CapacityEvictionAndPaginationPreserveSequence()
        {
            var w = new FlightWindow(1000,0,3);
            for (int i=0;i<5;i++) w.Append(i, i, "marker", i, 1);
            w.Stop(5, 5);
            var first = w.Read(0,2);
            var last = w.Read((long)first["nextSeq"],2);
            Assert.AreEqual(3,first["evicted"]);
            Assert.AreEqual(3,first["missed"]);
            CollectionAssert.AreEqual(new object[]{4L,5L,6L},Rows(first).Concat(Rows(last)).Select(x=>x["seq"]));
            Assert.AreEqual("trigger",Rows(last)[0]["kind"]);
            Assert.AreEqual(0,last["missed"]);
        }

        [Test]
        public void SizeLimitProducesAnExplicitGapAndDoesNotGrowTheWindow()
        {
            var w = new FlightWindow(1000,0,8,400);
            w.Append(0,1,"simulation","oversize",999);
            Assert.AreEqual("gap",Rows(w.Read(0,8))[0]["kind"]);
            for (int i=1;i<=5;i++) w.Append(i,i,"sample","value",120);
            Assert.AreEqual(1,Rows(w.Read(0,8)).Count);
            Assert.AreEqual(5,w.Status()["evicted"]);
        }

        [Test]
        public void DormantProjectInstrumentationDoesNotReadOrRunAnything()
        {
            Assert.DoesNotThrow(()=>PlayerFlightRecorder.SimulationTick(1,null));
            Assert.DoesNotThrow(()=>PlayerFlightRecorder.Mark(null));
            Assert.AreEqual(42, PlayerFlightRecorder.Input("player_input",new Map(),_=>42));
        }
    }
}
