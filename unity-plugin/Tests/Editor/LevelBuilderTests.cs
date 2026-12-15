#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    public class LevelBuilderTests
    {
        string name;
        [SetUp] public void SetUp() => name = "Test level " + Guid.NewGuid().ToString("N");
        [TearDown] public void Clean()
        {
            var root = GameObject.Find(name);
            if (root) Object.DestroyImmediate(root);
        }
        static Map Call(Map args) => (Map)ToolRegistry.Execute("level_builder", args);

        [TestCase("island")]
        [TestCase("road")]
        [TestCase("bridge")]
        [TestCase("interior")]
        [TestCase("cave")]
        [TestCase("grove")]
        public void PreviewApplyAndUndo(string recipe)
        {
            var args = D(("name", name), ("recipe", recipe), ("density", 3));
            var preview = Call(args);
            AssertOk(preview);
            Assert.AreEqual(preview["planHash"], Call(args)["planHash"]);
            Assert.IsNull(GameObject.Find(name));
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            args["height"] = 10;
            if (recipe != "road") AssertError(Call(args), "STALE_PLAN");
            args.Remove("height");
            var result = Call(args);
            AssertOk(result);
            var root = GameObject.Find(name);
            Assert.AreEqual(preview["createCount"], root.transform.childCount);
            Assert.IsNotNull(root.GetComponentInChildren<MeshRenderer>());
            Undo.PerformUndo();
            Assert.IsTrue(root == null);
        }

        [Test]
        public void RegeneratePreservesLocksAndUnownedChildren()
        {
            var args = D(("name", name), ("recipe", "road"), ("density", 3), ("width", 6), ("length", 12));
            args["expectedPlanHash"] = Call(args)["planHash"];
            args["action"] = "apply";
            var result = Call(args);
            AssertOk(result);
            args["rootId"] = result["rootId"];
            var root = GameObject.Find(name);
            var first = root.transform.Find("Deck-0");
            var replaced = root.transform.Find("Deck-2");
            var manual = new GameObject("Hand placed lamp");
            manual.transform.SetParent(root.transform, false);
            args["action"] = "preview";
            args["lockedAreas"] = L(D(("minX", -1), ("maxX", 1), ("minZ", -5), ("maxZ", -4)));
            var preview = Call(args);
            AssertOk(preview);
            Assert.AreEqual(1, preview["preserveCount"]);
            args["expectedPlanHash"] = preview["planHash"];
            args["action"] = "apply";
            AssertOk(Call(args));
            Assert.AreEqual(first, root.transform.Find("Deck-0"));
            Assert.IsTrue(replaced == null);
            Assert.AreSame(manual.transform, root.transform.Find(manual.name));
            Undo.PerformUndo();
            Assert.IsNotNull(root.transform.Find("Deck-2"));
            Assert.AreEqual(10, root.transform.childCount);
        }
    }
}
#endif
