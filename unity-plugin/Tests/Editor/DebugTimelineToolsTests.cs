#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class DebugTimelineToolsTests
    {
        [Test]
        public void TriggerRetainsOnlyTheWindowAndRecordsGapsAndEvents()
        {
            var go = new GameObject("TimelineWatch");
            try
            {
                var watch = D(("name", "y"), ("target", D(("instanceId", ToolRegistry.GetObjectId(go)))),
                    ("member", "transform.position.y"), ("op", "greaterThan"), ("value", 3L));
                var second = D(("name", "clock"), ("member", "UnityEngine.Time.frameCount"));
                var args = D(("watches", L(watch, second)), ("before", 2L), ("after", 1L));
                Assert.IsTrue(DebugTimelineTools.TryConfigure(args, out var trace, out var error), error);
                for (int i = 0; i < 8; i++)
                {
                    if (i == 4) trace.Event("mark", "crossing");
                    go.transform.position = Vector3.up * i;
                    trace.Sample(i == 0 ? 1 : i + 2, i / 60.0);
                }
                var answer = trace.Result(0, 60);
                Assert.AreEqual("triggered", answer["state"]);
                Assert.AreEqual(6, answer["triggerFrame"]);
                Assert.AreEqual(1, answer["skippedFrames"]);
                Assert.AreEqual(6, answer["observed"]);
                var samples = (List<object>)answer["samples"];
                Assert.AreEqual(4, samples.Count);
                var trigger = (Map)samples[2];
                Assert.AreEqual(true, trigger["triggered"]);
                Assert.IsTrue(((Map)trigger["values"]).ContainsKey("clock"));
                Assert.AreEqual("crossing", ((Map)((List<object>)trigger["events"])[0])["message"]);
                Assert.AreEqual(true, trace.Result(0, 2)["hasMore"]);
                Assert.AreEqual(false, trace.Result(2, 2)["hasMore"]);
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Test]
        public void UnknownMembersEndTraceAndInvalidInputsAreRejected()
        {
            var spec = D(("name", "clock"), ("member", "UnityEngine.Time.unknownClock"));
            Assert.IsFalse(DebugTimelineTools.TryConfigure(D(("watches", L(spec, spec))), out _, out _));
            Assert.IsFalse(DebugTimelineTools.TryConfigure(D(("watches", L(spec)), ("capture", "screen")), out _, out _));
            Assert.IsFalse(DebugTimelineTools.TryConfigure(D(("watches", L(spec)), ("before", 301L)), out _, out _));
            Assert.IsTrue(DebugTimelineTools.TryConfigure(D(("watches", L(spec))), out var trace, out _));
            trace.Sample(2, 0);
            Assert.AreEqual("failed", trace.Result()["state"]);
            StringAssert.Contains("unknownClock", (string)trace.Result()["failure"]);
        }

        [Test]
        public void ChangedStartsAtFirstReadingAndRepeatedFramesAreIgnored()
        {
            var watch = D(("name", "tick"), ("member", "UnityEngine.Time.frameCount"), ("op", "changed"));
            Assert.IsTrue(DebugTimelineTools.TryConfigure(D(("watches", L(watch))), out var trace, out _));
            trace.Sample(1, .1);
            trace.Sample(1, .2);
            Assert.AreEqual(1, trace.Result()["retained"]);
            Assert.IsNull(trace.Result()["triggerFrame"]);
            trace.Finish("stopped");
            Assert.AreEqual("stopped", trace.Result()["state"]);
        }
    }
}
#endif
