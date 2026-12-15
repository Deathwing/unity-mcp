#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class SceneSearchToolsTests
    {
        [Test]
        public void CountOnlyUsesTheSameSceneQueryAndIgnoresPagination()
        {
            var prefix = "McpSceneCount" + Guid.NewGuid().ToString("N");
            var root = new GameObject(prefix + "Root");
            try
            {
                var child = new GameObject(prefix + "Child");
                child.transform.SetParent(root.transform);
                child.AddComponent<BoxCollider>();
                foreach (var (query, expected) in new[] { (prefix, 2), (prefix + " t:BoxCollider", 1), (prefix + "Missing", 0) })
                {
                    var rows = Exec("find_scene_objects", ("query", query), ("pageSize", 1));
                    var count = Exec("find_scene_objects", ("query", query), ("pageSize", 1), ("page", 99), ("countOnly", true));
                    Assert.AreEqual(expected, rows["total"], query);
                    Assert.AreEqual(rows["total"], count["total"], query);
                    Assert.AreEqual(query, count["query"]);
                    CollectionAssert.AreEquivalent(new[] { "query", "total" }, count.Keys);
                    Assert.IsTrue(rows.ContainsKey("tree"));
                    Assert.AreEqual(Math.Min(1, expected), ((List<object>)rows["results"]).Count);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }
    }
}
#endif
