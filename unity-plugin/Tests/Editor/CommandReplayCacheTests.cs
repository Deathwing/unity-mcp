#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Text;

using NUnit.Framework;

namespace UnityMCP.Tests
{
    // The cache's in-memory dictionaries are the authoritative store within a
    // session; SessionState is only the durable copy written via
    // PersistScheduler. Tests swap in a collecting scheduler so no
    // SessionState writes happen, and use Guid-based request ids so leftovers
    // from earlier runs (Preload of persisted state) cannot cross-contaminate.
    public class CommandReplayCacheTests
    {
        // Mirrors of private consts in CommandReplayCache.
        private const int MaxEntries = 50;
        private const int MaxMemoryBytes = 8 * 1024 * 1024;

        private Action<Action> _originalScheduler;
        private List<Action> _pendingPersists;

        [SetUp]
        public void SetUp()
        {
            _originalScheduler = CommandReplayCache.PersistScheduler;
            _pendingPersists = new List<Action>();
            CommandReplayCache.PersistScheduler = action => _pendingPersists.Add(action);
        }

        [TearDown]
        public void TearDown()
        {
            CommandReplayCache.PersistScheduler = _originalScheduler;
        }

        private static string NewId()
        {
            return "test-" + Guid.NewGuid().ToString("N");
        }

        [Test]
        public void StoreThenTryGet_RoundTripsResponse()
        {
            var id = NewId();
            var response = "{\"id\":\"" + id + "\",\"result\":{\"ok\":true}}";

            CommandReplayCache.Store(id, "sig-" + id, response);

            Assert.AreEqual(response, CommandReplayCache.TryGet(id));
        }

        [Test]
        public void TryGet_UnknownId_ReturnsNull()
        {
            Assert.IsNull(CommandReplayCache.TryGet(NewId()));
        }

        [Test]
        public void Signature_RoundTrips()
        {
            var id = NewId();
            var signature = "tool:do_thing|args:{\"x\":1}";

            CommandReplayCache.Store(id, signature, "{\"result\":1}");

            Assert.AreEqual(signature, CommandReplayCache.TryGetSignature(id));
        }

        [Test]
        public void TryGetSignature_UnknownId_ReturnsNull()
        {
            Assert.IsNull(CommandReplayCache.TryGetSignature(NewId()));
        }

        [Test]
        public void StoreSameIdTwice_KeepsLatestResponse()
        {
            var id = NewId();

            CommandReplayCache.Store(id, "sig-1", "{\"result\":\"first\"}");
            CommandReplayCache.Store(id, "sig-2", "{\"result\":\"second\"}");

            Assert.AreEqual("{\"result\":\"second\"}", CommandReplayCache.TryGet(id));
            Assert.AreEqual("sig-2", CommandReplayCache.TryGetSignature(id));
        }

        [Test]
        public void EvictionBeyondMaxEntries_KeepsNewest()
        {
            // Store enough entries to fully cycle the FIFO regardless of what
            // other tests (or a prior session's Preload) left resident.
            var total = MaxEntries + 10;
            var ids = new string[total];
            for (var i = 0; i < total; i++)
            {
                ids[i] = NewId();
                CommandReplayCache.Store(ids[i], "sig-" + i, "{\"n\":" + i + "}");
            }

            for (var i = 0; i < total - MaxEntries; i++)
            {
                Assert.IsNull(CommandReplayCache.TryGet(ids[i]), "entry " + i + " should have been evicted");
                Assert.IsNull(CommandReplayCache.TryGetSignature(ids[i]), "signature " + i + " should have been evicted");
            }

            for (var i = total - MaxEntries; i < total; i++)
            {
                Assert.AreEqual("{\"n\":" + i + "}", CommandReplayCache.TryGet(ids[i]), "entry " + i + " should be resident");
            }
        }

        [Test]
        public void OversizedResponse_YieldsTombstoneContainingRequestId()
        {
            var id = NewId();
            var oversized = new string('x', MaxMemoryBytes + 1);

            CommandReplayCache.Store(id, "sig-" + id, oversized);

            var cached = CommandReplayCache.TryGet(id);
            Assert.IsNotNull(cached, "an oversized response should leave a tombstone, not nothing");
            Assert.AreNotEqual(oversized, cached);
            StringAssert.Contains(id, cached);
            StringAssert.Contains("error", cached);
        }

        [Test]
        public void MemoryBudgetEviction_DropsOldestLargeEntries()
        {
            var big = new string('y', 3 * 1024 * 1024); // 3 MiB each, 3 entries > 8 MiB budget
            var first = NewId();
            var second = NewId();
            var third = NewId();

            CommandReplayCache.Store(first, "sig-a", big);
            CommandReplayCache.Store(second, "sig-b", big);
            CommandReplayCache.Store(third, "sig-c", big);

            Assert.IsNull(CommandReplayCache.TryGet(first), "oldest large entry should be evicted by the memory budget");
            Assert.AreEqual(big, CommandReplayCache.TryGet(second));
            Assert.AreEqual(big, CommandReplayCache.TryGet(third));
        }

        [Test]
        public void Store_RoutesPersistenceThroughScheduler()
        {
            var before = _pendingPersists.Count;

            CommandReplayCache.Store(NewId(), "sig", "{\"result\":true}");

            Assert.AreEqual(before + 1, _pendingPersists.Count, "Store should schedule exactly one persist action");
        }
    }
}

#endif
