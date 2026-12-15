// BatchResultShaperTests — per-op truncation, aggregate cap and resultFields projection.

#if UNITY_EDITOR

using System.Collections.Generic;
using System.Linq;
using System.Text;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    public class BatchResultShaperTests
    {
        /// <summary>{"s":"xxx…"} whose serialized form is exactly <paramref name="jsonBytes"/> bytes (ASCII payload).</summary>
        private static Dictionary<string, object> OfSize(int jsonBytes)
        {
            const int overhead = 8; // {"s":""} → 6 chars before the payload, 2 after
            return new Dictionary<string, object> { { "s", new string('x', jsonBytes - overhead) } };
        }

        [Test]
        public void MeasureBytes_IsUtf8OfSerializedJson()
        {
            var d = new Dictionary<string, object> { { "k", "é" } };
            var json = BatchResultShaper.Serialize(d);
            Assert.AreEqual("{\"k\":\"é\"}", json);
            Assert.AreEqual(Encoding.UTF8.GetByteCount(json), BatchResultShaper.MeasureBytes(d));
            Assert.AreEqual(json.Length + 1, BatchResultShaper.MeasureBytes(d), "é is two UTF-8 bytes");
        }

        [Test]
        public void SmallResult_IsReportedAsIs()
        {
            long aggregate = 0;
            var full = new Dictionary<string, object> { { "instanceId", "1" } };
            var shaped = BatchResultShaper.Shape(full, null, ref aggregate);
            Assert.AreSame(full, shaped.Reported);
            Assert.IsFalse(shaped.Truncated);
            Assert.AreEqual(BatchResultShaper.MeasureBytes(full), shaped.Bytes);
            Assert.AreEqual(shaped.Bytes, aggregate);
        }

        [Test]
        public void ExactlyAtPerOpLimit_IsNotTruncated()
        {
            long aggregate = 0;
            var full = OfSize(BatchResultShaper.PerOpLimitBytes);
            Assert.AreEqual(BatchResultShaper.PerOpLimitBytes, BatchResultShaper.MeasureBytes(full));
            var shaped = BatchResultShaper.Shape(full, null, ref aggregate);
            Assert.IsFalse(shaped.Truncated);
            Assert.AreSame(full, shaped.Reported);
        }

        [Test]
        public void OverPerOpLimit_IsReplacedByMarker()
        {
            long aggregate = 0;
            var full = OfSize(BatchResultShaper.PerOpLimitBytes + 1);
            var shaped = BatchResultShaper.Shape(full, null, ref aggregate);
            Assert.IsTrue(shaped.Truncated);
            var marker = (Dictionary<string, object>)shaped.Reported;
            Assert.AreEqual(true, marker["resultTruncated"]);
            Assert.AreEqual(BatchResultShaper.PerOpLimitBytes + 1, marker["bytes"]);
            Assert.AreEqual("per_op_limit", marker["reason"]);
            var preview = (string)marker["preview"];
            Assert.AreEqual(BatchResultShaper.PreviewChars, preview.Length);
            StringAssert.StartsWith("{\"s\":\"xxx", preview);
            Assert.Less(shaped.Bytes, 1024, "the marker, not the payload, is what counts toward the aggregate");
            Assert.AreEqual(shaped.Bytes, aggregate);
        }

        [Test]
        public void AggregateCap_ElidesLaterResults_RealConstants()
        {
            long aggregate = 0;
            var chunk = OfSize(15 * 1024);
            var perOp = 15 * 1024;
            var fitting = BatchResultShaper.AggregateLimitBytes / perOp; // 17
            for (int i = 0; i < fitting; i++)
            {
                var s = BatchResultShaper.Shape(chunk, null, ref aggregate);
                Assert.IsFalse(s.Truncated, $"result {i} fits");
            }
            Assert.AreEqual(fitting * perOp, aggregate);
            var over = BatchResultShaper.Shape(chunk, null, ref aggregate);
            Assert.IsTrue(over.Truncated);
            var marker = (Dictionary<string, object>)over.Reported;
            Assert.AreEqual("aggregate_limit", marker["reason"]);
            Assert.AreEqual(perOp, marker["bytes"]);
            Assert.AreEqual(BatchResultShaper.PreviewChars, ((string)marker["preview"]).Length);
        }

        [Test]
        public void AggregateCap_WithCustomLimits()
        {
            long aggregate = 0;
            var r = OfSize(90);
            var a = BatchResultShaper.Shape(r, null, ref aggregate, perOpLimit: 100, aggregateLimit: 250);
            var b = BatchResultShaper.Shape(r, null, ref aggregate, perOpLimit: 100, aggregateLimit: 250);
            Assert.IsFalse(a.Truncated);
            Assert.IsFalse(b.Truncated);
            Assert.AreEqual(180, aggregate);
            var c = BatchResultShaper.Shape(r, null, ref aggregate, perOpLimit: 100, aggregateLimit: 250);
            Assert.IsTrue(c.Truncated);
            Assert.AreEqual("aggregate_limit", ((Dictionary<string, object>)c.Reported)["reason"]);
            Assert.AreEqual(180 + c.Bytes, aggregate);
        }

        [Test]
        public void PerOpTruncatedResult_OverAggregate_ReportsAggregateReason()
        {
            long aggregate = 0;
            var big = OfSize(500);
            var s = BatchResultShaper.Shape(big, null, ref aggregate, perOpLimit: 100, aggregateLimit: 50);
            Assert.IsTrue(s.Truncated);
            var marker = (Dictionary<string, object>)s.Reported;
            Assert.AreEqual("aggregate_limit", marker["reason"]);
            Assert.AreEqual(500, marker["bytes"]);
        }

        [Test]
        public void Projection_KeepsOnlyListedPaths()
        {
            var full = new Dictionary<string, object>
            {
                { "instanceId", "7" },
                { "path", "Root/Child" },
                { "components", new List<object> { new Dictionary<string, object> { { "type", "Rigidbody" }, { "enabled", true } } } }
            };
            var projection = BatchResultShaper.Project(full, new List<object> { "instanceId", "components[0].type" });
            Assert.AreEqual(2, projection.Count);
            Assert.AreEqual("7", projection["instanceId"]);
            Assert.AreEqual("Rigidbody", projection["components[0].type"]);
            Assert.IsFalse(projection.ContainsKey("path"));
            Assert.IsFalse(projection.ContainsKey("invalidResultFields"));
        }

        [Test]
        public void Projection_ReportsInvalidPaths_WithoutFailing()
        {
            var full = new Dictionary<string, object> { { "instanceId", "7" } };
            var projection = BatchResultShaper.Project(full, new List<object> { "instanceId", "nope", "a..b", 5L, "" });
            Assert.AreEqual("7", projection["instanceId"]);
            var invalid = (List<object>)projection["invalidResultFields"];
            CollectionAssert.AreEquivalent(new object[] { "nope", "a..b", "5", "" }, invalid);
        }

        [Test]
        public void Projection_OfNullResult_ListsEveryPathAsInvalid()
        {
            var projection = BatchResultShaper.Project(null, new List<object> { "x" });
            CollectionAssert.AreEqual(new object[] { "x" }, (List<object>)projection["invalidResultFields"]);
        }

        [Test]
        public void Projection_ValuesAreClones()
        {
            var inner = new Dictionary<string, object> { { "k", "v" } };
            var full = new Dictionary<string, object> { { "inner", inner } };
            var projection = BatchResultShaper.Project(full, new List<object> { "inner" });
            ((Dictionary<string, object>)projection["inner"])["k"] = "mutated";
            Assert.AreEqual("v", inner["k"]);
        }

        [Test]
        public void Shape_WithFields_ReportsTheProjection_AndShrinksBelowTheCap()
        {
            long aggregate = 0;
            var full = OfSize(BatchResultShaper.PerOpLimitBytes * 2);
            full["instanceId"] = "9";
            var shaped = BatchResultShaper.Shape(full, new List<object> { "instanceId" }, ref aggregate);
            Assert.IsFalse(shaped.Truncated, "projection happens before size bounds");
            var reported = (Dictionary<string, object>)shaped.Reported;
            Assert.AreEqual("9", reported["instanceId"]);
            Assert.AreEqual(1, reported.Count);
        }

        [Test]
        public void Shape_NonDictionaryResults()
        {
            long aggregate = 0;
            var list = Enumerable.Range(0, 3).Select(i => (object)(long)i).ToList();
            var s1 = BatchResultShaper.Shape(list, null, ref aggregate);
            Assert.AreSame(list, s1.Reported);
            var s2 = BatchResultShaper.Shape("plain string", null, ref aggregate);
            Assert.AreEqual("plain string", s2.Reported);
            var s3 = BatchResultShaper.Shape(list, new List<object> { "[1]" }, ref aggregate);
            Assert.AreEqual(1L, ((Dictionary<string, object>)s3.Reported)["[1]"]);
        }
    }
}

#endif
