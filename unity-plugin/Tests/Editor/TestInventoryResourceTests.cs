#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class TestInventoryResourceTests
    {
        const string Edit = "unity://tests/editmode";
        const string Play = "unity://tests/playmode";

        static Map Row(string name) => new Map {
            ["fullName"] = "Example." + name, ["name"] = name, ["class"] = "Example", ["assembly"] = "EditorTests",
            ["isExplicit"] = true, ["categories"] = new List<object> { "UI" }
        };

        [Test]
        public void OnlyCanonicalUrisWithinThePageBudgetAreRecognized()
        {
            foreach (var uri in new[] { Edit, Play, Edit + "/0", Play + "/199" })
                Assert.IsTrue(TestInventoryResources.Matches(uri));
            foreach (var uri in new[] { null, "unity://tests/edit", Edit + "/", Play + "/00", Edit + "/+1",
                Play + "/200", Edit + "/1/2", Edit + "/1?mode=play", Play + "/-1", Play + "/2147483648" })
            {
                Assert.IsFalse(TestInventoryResources.Matches(uri));
                Assert.IsNull(TestInventoryResources.Version(uri));
                Assert.Throws<ArgumentException>(() => TestInventoryResources.Describe(uri));
            }
        }

        [Test]
        public void EmptySuiteIsDistinctFromMissingSnapshotAndOnlyItsModeChanges()
        {
            var cache = new TestInventoryResources.Cache();
            var empty = cache.Describe(Play);
            Assert.AreEqual(false, empty["available"]);
            Assert.IsNull(empty["publishedAt"]);
            var refresh = (Map)empty["refresh"];
            Assert.AreEqual("unity_run_tests", refresh["tool"]);
            Assert.AreEqual("play", ((Map)refresh["arguments"])["mode"]);
            Assert.AreEqual("list", ((Map)refresh["arguments"])["action"]);
            string before = cache.Version(Edit);
            cache.Publish("playmode", new List<object>());
            var page = cache.Describe(Play);
            Assert.AreEqual(true, page["available"]);
            Assert.NotNull(page["publishedAt"]);
            Assert.AreEqual(0, page["total"]);
            Assert.IsNull(page["next"]);
            Assert.AreEqual(before, cache.Version(Edit));
            Assert.AreNotEqual(before, cache.Version(Play));
        }

        [Test]
        public void PagesAreDetachedAndInvalidatedTogetherOnRefresh()
        {
            var cache = new TestInventoryResources.Cache();
            var tests = Enumerable.Range(0, 51).Select(i => (object)Row("Test" + i)).ToList();
            cache.Publish("editmode", tests);
            ((List<object>)((Map)tests[50])["categories"]).Clear();
            tests.Clear();
            var page = cache.Describe(Edit);
            Assert.AreEqual(50, ((List<object>)page["tests"]).Count);
            Assert.AreEqual(Edit + "/1", page["next"]);
            var last = cache.Describe((string)page["next"]);
            var row = (Map)((List<object>)last["tests"]).Single();
            Assert.AreEqual("Example.Test50", row["fullName"]);
            Assert.AreEqual(true, row["isExplicit"]);
            Assert.AreEqual("UI", ((List<object>)row["categories"]).Single());
            Assert.AreEqual(page["snapshotId"], last["snapshotId"]);
            Assert.AreEqual(cache.Version(Edit), cache.Version(Edit + "/1"));
            Assert.IsNull(last["next"]);
            cache.Publish("editmode", tests);
            Assert.AreNotEqual(last["snapshotId"], cache.Version(Edit + "/1"));
            Assert.IsEmpty((List<object>)cache.Describe(Edit + "/1")["tests"]);
        }

        [Test]
        public void OversizeRowsAreCountedAndNeverTruncatedToASelectableName()
        {
            var cache = new TestInventoryResources.Cache();
            var input = Enumerable.Repeat<object>(Row(new string('x', 5000)), 10001).ToList();
            input[1] = Row("Visible");
            input[10000] = Row("BeyondLimit");
            cache.Publish("playmode", input);
            var result = cache.Describe(Play);
            Assert.AreEqual(10001, result["total"]);
            Assert.AreEqual(1, result["cached"]);
            Assert.AreEqual(10000, result["omitted"]);
            Assert.AreEqual(true, result["truncated"]);
            Assert.AreEqual("Visible", ((Map)((List<object>)result["tests"]).Single())["name"]);
            Assert.Less(Encoding.UTF8.GetByteCount(MiniJSON.Serialize(result)), 256 * 1024);
        }
    }
}
#endif
