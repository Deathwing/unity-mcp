#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public class WorldAuthoringToolsTests
    {
        string folder, asset, name;
        GameObject floor, prefabSource;
        const int Layer = 29;
        [SetUp]
        public void SetUp()
        {
            var suffix = Guid.NewGuid().ToString("N");
            name = "Generated " + suffix;
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__World" + suffix));
            asset = folder + "/Shrub.prefab";
            prefabSource = new GameObject("Shrub");
            PrefabUtility.SaveAsPrefabAsset(prefabSource, asset);
            floor = new GameObject("Generation surface") { layer = Layer };
            floor.transform.position = new Vector3(220, 49.5f, -380);
            floor.AddComponent<BoxCollider>().size = new Vector3(20, 1, 20);
        }
        [TearDown]
        public void Clean()
        {
            var created = GameObject.Find(name);
            if (created) Object.DestroyImmediate(created);
            if (floor) Object.DestroyImmediate(floor);
            if (prefabSource) Object.DestroyImmediate(prefabSource);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
        }
        Map Args() => D(("name", name), ("groundMask", 1 << Layer), ("seed", 22), ("samples", 50), ("limit", 5),
            ("center", L(220, 50, -380)), ("size", L(12, 4, 12)),
            ("biomes", L(D(("name", "Meadow"), ("height", L(49, 51)), ("spacing", 1),
                ("assets", L(D(("path", asset), ("scale", L(.8, 1.2)))))))));
        static Map Call(Map args) => (Map)ToolRegistry.Execute("world_authoring", args);
        [Test]
        public void SeedIsRepeatableAndGroundChangesInvalidateApply()
        {
            var args = Args();
            var a = Call(args);
            AssertOk(a);
            Assert.AreEqual(a["planHash"], Call(args)["planHash"]);
            Assert.AreEqual(5, a["placedCount"]);
            Assert.IsNull(GameObject.Find(name));
            args["action"] = "apply"; args["expectedPlanHash"] = a["planHash"];
            args["dryRun"] = true;
            Assert.AreEqual(false, Call(args)["applied"]);
            Assert.IsNull(GameObject.Find(name));
            args.Remove("dryRun");
            floor.transform.position += Vector3.up * .5f;
            AssertError(Call(args), "STALE_PLAN");
            Assert.IsNull(GameObject.Find(name));
            args["action"] = "preview"; args["expectedPlanHash"] = Call(args)["planHash"];
            args["action"] = "apply";
            var receipt = Call(args);
            AssertOk(receipt);
            var root = GameObject.Find(name);
            var group = root.transform.Find("Meadow");
            Assert.AreEqual(5, group.childCount);
            foreach (Transform child in group)
            {
                Assert.That(child.position.y, Is.EqualTo(50.5f).Within(.001));
                Assert.AreEqual(asset, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(child.gameObject));
            }
            AssertError(Call(args), "NAME_IN_USE");
            Undo.PerformUndo();
            Assert.IsTrue(root == null);
        }
        [Test]
        public void BiomeAndSpacingRejectionsAreAccountedFor()
        {
            var args = Args();
            var biome = (Map)((List<object>)args["biomes"]).Single();
            biome["height"] = L(-5, 0);
            var none = Call(args);
            Assert.AreEqual(0, none["placedCount"]);
            Assert.AreEqual(50, ((Map)none["rejected"])["outsideBiomes"]);
            biome.Remove("height");
            biome["spacing"] = 100;
            var packed = Call(args);
            Assert.AreEqual(1, packed["placedCount"]);
            Assert.AreEqual(49, ((Map)packed["rejected"])["spacing"]);
        }
    }
}
#endif
