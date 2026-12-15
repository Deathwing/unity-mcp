#if UNITY_EDITOR && UNITY_MCP_HAS_TILEMAP
using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Tilemaps;
using static UnityMCP.Tests.PrefabAuthoringTests;
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP.Tests
{
    [Category("WritesProjectAssets")]
    public class TilemapAuthoringToolsTests
    {
        string folder, path, gridName;
        Tile tile;
        [SetUp]
        public void SetUp()
        {
            var suffix = Guid.NewGuid().ToString("N");
            gridName = "Grid_" + suffix;
            folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", "__Tilemap" + suffix));
            path = folder + "/Ground.asset";
            tile = ScriptableObject.CreateInstance<Tile>();
            tile.colliderType = Tile.ColliderType.Grid;
            AssetDatabase.CreateAsset(tile, path);
        }
        [TearDown]
        public void Clean()
        {
            var root = GameObject.Find(gridName);
            if (root) Object.DestroyImmediate(root);
            if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
        }
        static Map Call(Map args) => (Map)ToolRegistry.Execute("tilemap_authoring", args);
        static Map Apply(Map args)
        {
            var preview = Call(args);
            AssertOk(preview);
            args["action"] = "apply";
            args["expectedPlanHash"] = preview["planHash"];
            var result = Call(args);
            AssertOk(result);
            return result;
        }
        Map Create(bool collider = false) => D(("create", D(("name", "Platforms"), ("gridName", gridName), ("collider", collider))),
            ("brushes", L(D(("tile", path), ("line", L(L(0, 0), L(4, 0)))), D(("tile", null), ("cells", L(L(2, 0)))))));
        [Test]
        public void OrderedBrushesCreateLayerAndPaintWithStaleGuardAndUndo()
        {
            var request = Create(true);
            var preview = Call(request);
            AssertOk(preview);
            Assert.AreEqual(5, preview["touched"]);
            Assert.AreEqual(4, preview["changed"]);
            Assert.IsNull(GameObject.Find(gridName));
            request["action"] = "apply"; request["dryRun"] = true;
            Assert.AreEqual(false, Call(request)["applied"]);
            Assert.IsNull(GameObject.Find(gridName));
            request.Remove("dryRun"); request["action"] = "preview";
            var created = Apply(request);
            var layer = GameObject.Find(gridName).GetComponentInChildren<Tilemap>();
            Assert.IsNotNull(layer.GetComponent<TilemapCollider2D>());
            Assert.IsNull(layer.GetTile(new Vector3Int(2, 0, 0)));
            var brush = D(("target", created["tilemapId"]), ("brushes", L(D(("tile", null),
                ("rect", D(("min", L(0, 0)), ("size", L(2, 1))))))));
            var clear = Call(brush);
            AssertOk(clear);
            brush["action"] = "apply"; brush["expectedPlanHash"] = clear["planHash"];
            layer.SetTile(Vector3Int.zero, null);
            AssertError(Call(brush), "STALE_PLAN");
            Assert.AreSame(tile, layer.GetTile(Vector3Int.right));
            brush["action"] = "preview";
            Apply(brush);
            Assert.IsNull(layer.GetTile(Vector3Int.right));
            Undo.PerformUndo();
            Assert.AreSame(tile, layer.GetTile(Vector3Int.right));
            Assert.IsNull(layer.GetTile(Vector3Int.zero));
        }
        [Test]
        public void AnalyzesMissingColliderAndJumpAcrossGap()
        {
            var receipt = Apply(Create());
            var args = D(("action", "analyze"), ("target", receipt["tilemapId"]),
                ("region", D(("min", L(-1, 0)), ("size", L(7, 7)))), ("start", L(0, 1)), ("goals", L(L(4, 1))));
            var result = Call(args);
            AssertOk(result);
            Assert.AreEqual(4, result["solidCells"]);
            CollectionAssert.Contains((List<string>)result["collisionDiagnostics"], "missing_tilemap_collider");
            var goal = ((List<Map>)result["routes"]).Single();
            Assert.AreEqual("reachable", goal["status"]);
            StringAssert.Contains("jump", MiniJSON.Serialize(goal["route"]));
            args["profile"] = D(("jumpSpeed", 0));
            result = Call(args);
            Assert.AreEqual("unreachable", ((List<Map>)result["routes"]).Single()["status"]);
        }
    }
}
#endif
