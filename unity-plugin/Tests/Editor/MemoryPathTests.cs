#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    internal sealed class MemoryPathTests
    {
        private readonly Dictionary<string, List<Map>> graph = new Dictionary<string, List<Map>>();
        private List<Map> Read(string kind, long index, int limit, out int total)
        {
            if (!graph.TryGetValue(kind + ":" + index, out var rows)) rows = new List<Map>();
            total = rows.Count;
            return rows.Take(limit).ToList();
        }

        [Test]
        public void ShortestRootPathsPreserveFieldsAndDistinguishGapsFromRoots()
        {
            graph.Clear();
            graph["native:4"] = new List<Map> { new Map { ["ref"] = "managed:1" }, new Map { ["ref"] = "managed:2" },
                new Map { ["ref"] = "native:3" }, new Map { ["ref"] = "managed:5" }, new Map() };
            graph["managed:1"] = new List<Map> { new Map { ["ref"] = "managed:2" }, new Map { ["ref"] = "native:4" } };
            graph["managed:2"] = new List<Map> { new Map { ["ref"] = "managedType:9", ["root"] = "static field", ["field"] = "Cache", ["type"] = "Menu" },
                new Map { ["ref"] = "gcHandle:10", ["root"] = "GC handle", ["type"] = "List" } };
            var result = MemorySnapshotAnalysis.Retainers("native:4", Read, i => i == 3 ? "native hierarchy root" : null, 8);
            var paths = ((List<object>)result["paths"]).Cast<Map>().ToArray();
            CollectionAssert.AreEqual(new[] { 1, 2, 2 }, paths.Select(p => (int)p["depth"]));
            Assert.AreEqual("static field Menu.Cache", paths[1]["root"]);
            Assert.AreEqual(2, result["missing"]);
            Assert.AreEqual(2, result["revisited"]);
            Assert.AreEqual(false, result["truncated"]);
        }

        [TestCase(1, 5, 5, 4, 3, "paths")]
        [TestCase(3, 5, 1, 4, 3, "nodes")]
        [TestCase(3, 1, 5, 4, 3, "depth")]
        [TestCase(3, 5, 5, 1, 3, "edges")]
        [TestCase(3, 5, 5, 4, 1, "fanout")]
        public void CapsAreExplicit(int count, int depth, int nodes, int edges, int fanout, string reason)
        {
            graph.Clear();
            graph["native:4"] = new List<Map> { new Map { ["ref"] = "managed:1" }, new Map { ["ref"] = "native:2" } };
            graph["managed:1"] = new List<Map> { new Map { ["ref"] = "gcHandle:3", ["root"] = "GC handle" } };
            var result = MemorySnapshotAnalysis.Retainers("native:4", Read, i => i == 2 ? "native manager" : null, count, depth, nodes, edges, fanout);
            Assert.AreEqual(true, result["truncated"]);
            CollectionAssert.Contains((List<object>)result["limitsReached"], reason);
        }
    }
}
#endif
